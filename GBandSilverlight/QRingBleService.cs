using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;

namespace GBandSilverlight
{
    public class QRingBleService
    {
        private static readonly Guid ServiceUuid = new Guid("6E40FFF0-B5A3-F393-E0A9-E50E24DCCA9E");
        private static readonly Guid WriteCharUuid = new Guid("6E400002-B5A3-F393-E0A9-E50E24DCCA9E");
        private static readonly Guid NotifyCharUuid = new Guid("6E400003-B5A3-F393-E0A9-E50E24DCCA9E");

        private GattDeviceService _service;
        private GattCharacteristic _writeChar;
        private GattCharacteristic _notifyChar;

        private int _accumSteps = 0;
        private int _accumDist = 0;
        private int _accumCal = 0;
        private int _packetCount = 0;
        private readonly HashSet<int> _seenIntervals = new HashSet<int>();

        private int _sleepDeep = 0;
        private int _sleepLight = 0;
        private int _sleepAwake = 0;
        private bool _gotSleepData = false;
        private string _lastSleepRx = "";
        private bool _isScanningSleep = false;
        private int _sleepQueryDay = 0;
        private readonly int[] _day0Slots = new int[96];
        private readonly int[] _day1Slots = new int[96];
        private readonly bool[] _day0Seen = new bool[96];
        private readonly bool[] _day1Seen = new bool[96];

        public event Action<string> StatusChanged;
        public event Action<int> BatteryReceived;
        public event Action<int, int, int> StepsReceived;
        public event Action<int> HeartRateReceived;
        public event Action<int> Spo2Received;
        public event Action<int> StressReceived;
        public event Action<int, int, int> SleepReceived;

        public async Task<bool> ConnectAsync()
        {
            try
            {
                Disconnect();
                StatusChanged?.Invoke("Connecting to G-Band 3...");
                string selector = GattDeviceService.GetDeviceSelectorFromUuid(ServiceUuid);
                var devices = await DeviceInformation.FindAllAsync(selector);
                if (devices.Count == 0)
                {
                    StatusChanged?.Invoke("G-Band 3 not found. Pair in Bluetooth Settings.");
                    return false;
                }
                _service = await GattDeviceService.FromIdAsync(devices[0].Id);
                if (_service == null)
                {
                    StatusChanged?.Invoke("Access denied opening GATT service.");
                    return false;
                }
                _writeChar = _service.GetCharacteristics(WriteCharUuid).FirstOrDefault();
                _notifyChar = _service.GetCharacteristics(NotifyCharUuid).FirstOrDefault();
                if (_writeChar == null || _notifyChar == null)
                {
                    StatusChanged?.Invoke("UART characteristics missing.");
                    return false;
                }
                _notifyChar.ValueChanged += OnCharacteristicValueChanged;
                await _notifyChar.WriteClientCharacteristicConfigurationDescriptorAsync(
                    GattClientCharacteristicConfigurationDescriptorValue.Notify);

                StatusChanged?.Invoke("Connected to " + devices[0].Name);
                return true;
            }
            catch (Exception ex)
            {
                StatusChanged?.Invoke("Connect error: " + ex.Message);
                return false;
            }
        }

        public void Disconnect()
        {
            try
            {
                if (_notifyChar != null) _notifyChar.ValueChanged -= OnCharacteristicValueChanged;
            }
            catch { }
            // Never call _service.Dispose() on WP8.1: disposing the WinRT singleton causes 0x80000013 (RO_E_CLOSED) on reconnect
            _service = null;
            _writeChar = null;
            _notifyChar = null;
        }

        private byte[] BuildPacket(byte command, params byte[] payload)
        {
            byte[] packet = new byte[16];
            packet[0] = command;
            for (int i = 0; i < payload.Length && i < 14; i++)
            {
                packet[i + 1] = payload[i];
            }
            int sum = 0;
            for (int i = 0; i < 15; i++) sum += packet[i];
            packet[15] = (byte)(sum % 255);
            return packet;
        }

        private static ushort CalcCrc16(byte[] data, int offset, int length)
        {
            ushort crc = 0xFFFF;
            for (int i = offset; i < offset + length; i++)
            {
                crc ^= (ushort)(data[i] << 8);
                for (int bit = 0; bit < 8; bit++)
                {
                    if ((crc & 0x8000) != 0)
                        crc = (ushort)((crc << 1) ^ 0x1021);
                    else
                        crc <<= 1;
                }
            }
            return crc;
        }

        private byte[] BuildBigDataPacket(byte subType, byte[] payload)
        {
            int len = payload != null ? payload.Length : 0;
            ushort crc = len > 0 ? CalcCrc16(payload, 0, len) : (ushort)0xFFFF;
            byte[] pkt = new byte[6 + len];
            pkt[0] = 0xBC;
            pkt[1] = subType;
            pkt[2] = (byte)(len & 0xFF);
            pkt[3] = (byte)((len >> 8) & 0xFF);
            pkt[4] = (byte)(crc & 0xFF);
            pkt[5] = (byte)((crc >> 8) & 0xFF);
            if (len > 0)
            {
                Array.Copy(payload, 0, pkt, 6, len);
            }
            return pkt;
        }

        private async Task SendRawAsync(byte[] packet)
        {
            if (_writeChar == null)
            {
                if (!await ConnectAsync()) return;
            }
            var option = _writeChar.CharacteristicProperties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)
                ? GattWriteOption.WriteWithoutResponse
                : GattWriteOption.WriteWithResponse;
            try
            {
                await _writeChar.WriteValueAsync(packet.AsBuffer(), option);
            }
            catch
            {
                if (await ConnectAsync() && _writeChar != null)
                {
                    await _writeChar.WriteValueAsync(packet.AsBuffer(), option);
                }
            }
        }

        private Task SendCommandAsync(byte command, params byte[] payload)
        {
            return SendRawAsync(BuildPacket(command, payload));
        }

        public Task SyncTimeAsync()
        {
            DateTime now = DateTime.Now;
            StatusChanged?.Invoke("Syncing time...");
            return SendCommandAsync(0x01,
                ToBcd(now.Year % 100), ToBcd(now.Month), ToBcd(now.Day),
                ToBcd(now.Hour), ToBcd(now.Minute), ToBcd(now.Second), 0x01);
        }

        public Task RequestBatteryAsync()
        {
            StatusChanged?.Invoke("Requesting battery...");
            return SendCommandAsync(0x03);
        }

        public async Task RequestTodayStepsAsync()
        {
            _accumSteps = 0;
            _accumDist = 0;
            _accumCal = 0;
            _packetCount = 0;
            _seenIntervals.Clear();
            StatusChanged?.Invoke("Syncing steps...");
            await SendCommandAsync(0x43, 0x00, 0x0F, 0x00, 0x5F);
            await Task.Delay(350);
            if (_packetCount == 0)
            {
                await SendCommandAsync(0x48, 0x00);
            }
            await Task.Delay(600);
            StatusChanged?.Invoke("Done");
        }

        public Task StartHeartRateAsync()
        {
            StatusChanged?.Invoke("Measuring HR (hold still ~30-45s)...");
            return SendCommandAsync(0x69, 0x01, 0x00);
        }

        public Task StartSpo2Async()
        {
            StatusChanged?.Invoke("Measuring SpO2 (hold still ~30-45s)...");
            return SendCommandAsync(0x69, 0x03, 0x00);
        }

        public Task StartStressAsync()
        {
            StatusChanged?.Invoke("Measuring stress (hold still ~30-45s)...");
            return SendCommandAsync(0x69, 0x02, 0x00);
        }

        public async Task FindBandAsync()
        {
            StatusChanged?.Invoke("Finding band...");
            await SendCommandAsync(0x50, 0x55, 0xAA);
            await Task.Delay(500);
            StatusChanged?.Invoke("Done");
        }

        public async Task RequestSleepAsync()
        {
            _sleepDeep = 0;
            _sleepLight = 0;
            _sleepAwake = 0;
            _gotSleepData = false;
            _isScanningSleep = true;
            Array.Clear(_day0Slots, 0, 96);
            Array.Clear(_day1Slots, 0, 96);
            Array.Clear(_day0Seen, 0, 96);
            Array.Clear(_day1Seen, 0, 96);

            StatusChanged?.Invoke("Reading overnight 15-min intervals...");

            // Fetch yesterday (dayOffset=1) and today (dayOffset=0) 0x43 96-slot logs
            _sleepQueryDay = 1;
            await SendCommandAsync(0x43, 0x01, 0x0F, 0x00, 0x5F);
            await Task.Delay(950);

            _sleepQueryDay = 0;
            await SendCommandAsync(0x43, 0x00, 0x0F, 0x00, 0x5F);
            await Task.Delay(950);

            _isScanningSleep = false;
            EstimateSleepFromIntervals();

            if (_gotSleepData)
            {
                SleepReceived?.Invoke(_sleepDeep, _sleepLight, _sleepAwake);
                StatusChanged?.Invoke("Sleep estimated from overnight intervals!");
            }
            else
            {
                StatusChanged?.Invoke("No overnight rest window detected.");
            }
        }

        private void EstimateSleepFromIntervals()
        {
            // Build combined overnight timeline: Yesterday 21:00 (slot 84..95) + Today 00:00..11:00 (slot 0..44) = 57 slots
            int[] stepsWin = new int[57];
            bool[] validWin = new bool[57];
            for (int i = 0; i < 12; i++)
            {
                stepsWin[i] = _day1Slots[84 + i];
                validWin[i] = _day1Seen[84 + i] || _day0Seen[0];
            }
            for (int i = 0; i < 45; i++)
            {
                stepsWin[12 + i] = _day0Slots[i];
                validWin[12 + i] = _day0Seen[i] || _day0Seen[0];
            }

            // Find first sustained stillness (3+ consecutive slots with 0 steps = 45m+)
            int sleepStart = -1;
            for (int i = 0; i <= 54; i++)
            {
                if (validWin[i] && stepsWin[i] == 0 && stepsWin[i + 1] == 0 && stepsWin[i + 2] == 0)
                {
                    sleepStart = i;
                    break;
                }
            }
            if (sleepStart < 0) return;

            // Find morning wake-up: first slot >= 15 steps (or 2 consecutive slots > 0) after sleepStart + 4
            int sleepEnd = -1;
            int nowSlotOffset = 12 + Math.Min(44, (DateTime.Now.Hour * 4) + (DateTime.Now.Minute / 15));
            int searchLimit = Math.Min(56, nowSlotOffset);

            for (int i = sleepStart + 4; i <= searchLimit; i++)
            {
                if (stepsWin[i] >= 15 || (i + 1 <= searchLimit && stepsWin[i] > 0 && stepsWin[i + 1] > 0))
                {
                    sleepEnd = i - 1;
                    break;
                }
            }
            if (sleepEnd < sleepStart + 3) sleepEnd = searchLimit;

            // Classify each 15-min slot between sleepStart and sleepEnd
            int zeroStreak = 0;
            for (int i = sleepStart; i <= sleepEnd; i++)
            {
                if (stepsWin[i] == 0)
                {
                    zeroStreak++;
                    // Sustained motionless streak (4+ slots = 60m+) counts middle slots as Deep, edges as Light
                    if (zeroStreak >= 4)
                        _sleepDeep += 15;
                    else
                        _sleepLight += 15;
                }
                else
                {
                    zeroStreak = 0;
                    _sleepAwake += 15;
                }
            }

            if (_sleepDeep + _sleepLight >= 45)
            {
                _gotSleepData = true;
            }
        }

        private void OnCharacteristicValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
        {
            byte[] data = args.CharacteristicValue.ToArray();
            if (data == null || data.Length == 0) return;

            byte cmd = data[0];

            if (cmd != 0x01 && cmd != 0x03 && cmd != 0x43 && cmd != 0x48 && cmd != 0x50 && cmd != 0x69 && data[1] != 0xEE) { _lastSleepRx = BitConverter.ToString(data, 0, 12); }
            if (cmd == 0xBC && data.Length >= 6)
            {
                _lastSleepRx = BitConverter.ToString(data, 0, Math.Min(16, data.Length));
                byte subType = data[1];
                if (subType == 0x27 && data.Length > 6)
                {
                    int startIdx = (data.Length >= 14) ? 12 : 6;
                    for (int i = startIdx; i + 1 < data.Length; i += 2)
                    {
                        byte stage = data[i];
                        int mins = data[i + 1];
                        if (mins == 0 || mins == 0xFF) continue;
                        if (stage == 0x01) { _sleepDeep += mins; _gotSleepData = true; }
                        else if (stage == 0x02) { _sleepLight += mins; _gotSleepData = true; }
                        else if (stage == 0x03 || stage == 0x04) { _sleepAwake += mins; _gotSleepData = true; }
                    }
                    if (_gotSleepData)
                    {
                        SleepReceived?.Invoke(_sleepDeep, _sleepLight, _sleepAwake);
                    }
                }
                return;
            }

            if (data.Length < 16) return;

            if (cmd == 0x01)
            {
                StatusChanged?.Invoke("Done");
            }
            else if (cmd == 0x03)
            {
                BatteryReceived?.Invoke(data[1]);
                StatusChanged?.Invoke("Done");
            }
            else if (cmd == 0x43)
            {
                _packetCount++;
                if (data[1] == 0xFF)
                {
                    StepsReceived?.Invoke(0, 0, 0);
                    StatusChanged?.Invoke("Done");
                    return;
                }
                if (data[1] != 0xFF && data[1] != 0xF0 && string.IsNullOrEmpty(_lastSleepRx)) { _lastSleepRx = BitConverter.ToString(data, 0, 14); }
                if (data[1] == 0xF0)
                {
                    return;
                }

                int intervalIndex = data[4];
                if (_isScanningSleep && intervalIndex >= 0 && intervalIndex < 96)
                {
                    int slotSteps = data[9] | (data[10] << 8);
                    if (_sleepQueryDay == 1) { _day1Slots[intervalIndex] = slotSteps; _day1Seen[intervalIndex] = true; }
                    else { _day0Slots[intervalIndex] = slotSteps; _day0Seen[intervalIndex] = true; }
                    return;
                }
                if (!_seenIntervals.Contains(intervalIndex))
                {
                    _seenIntervals.Add(intervalIndex);
                    int cal = data[7] | (data[8] << 8);
                    int steps = data[9] | (data[10] << 8);
                    int dist = data[11] | (data[12] << 8);
                    _accumCal += cal;
                    _accumSteps += steps;
                    _accumDist += dist;
                }
                StepsReceived?.Invoke(_accumSteps, _accumDist, (int)Math.Round(_accumCal / 1000.0));
                StatusChanged?.Invoke("Done");
            }
            else if (cmd == 0x48)
            {
                if (data[1] == 0xF0 || data[1] == 0xFF) return;
                int steps = data[1] | (data[2] << 8) | (data[3] << 16);
                int dist = data[4] | (data[5] << 8) | (data[6] << 16);
                int cal = data[7] | (data[8] << 8) | (data[9] << 16);
                if (steps <= 200000)
                {
                    StepsReceived?.Invoke(steps, dist, (int)Math.Round(cal / 1000.0));
                }
                StatusChanged?.Invoke("Done");
            }
            else if (cmd == 0x69)
            {
                byte subType = data[1];
                byte err = data[2];
                byte val = data[3];
                if (err != 0)
                {
                    StatusChanged?.Invoke("Wear band snugly on skin.");
                }
                else if (val > 0)
                {
                    if (subType == 0x01) HeartRateReceived?.Invoke(val);
                    else if (subType == 0x02) StressReceived?.Invoke(val);
                    else if (subType == 0x03) Spo2Received?.Invoke(val);
                    StatusChanged?.Invoke("Done");
                }
            }
            else if (cmd == 0x50)
            {
                StatusChanged?.Invoke("Done");
            }
        }

        private static byte ToBcd(int val)
        {
            return (byte)(((val / 10) << 4) | (val % 10));
        }
    }
}




