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

        private async Task SendCommandAsync(byte command, params byte[] payload)
        {
            if (_writeChar == null)
            {
                StatusChanged?.Invoke("Not connected.");
                return;
            }
            byte[] packet = BuildPacket(command, payload);
            var option = _writeChar.CharacteristicProperties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)
                ? GattWriteOption.WriteWithoutResponse
                : GattWriteOption.WriteWithResponse;
            await _writeChar.WriteValueAsync(packet.AsBuffer(), option);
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
            StatusChanged?.Invoke("Syncing sleep log...");
            await SendCommandAsync(0x44, 0x00, 0x0F, 0x00, 0x5F);
            await Task.Delay(350);
            await SendCommandAsync(0xBC, 0x27, 0x00, 0x01);
            await Task.Delay(600);
            StatusChanged?.Invoke("Done");
        }

        private void OnCharacteristicValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
        {
            byte[] data = args.CharacteristicValue.ToArray();
            if (data.Length < 16) return;

            byte cmd = data[0];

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
                if (data[1] == 0xF0)
                {
                    return;
                }

                int intervalIndex = data[4];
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
                int steps = (data[1] << 16) | (data[2] << 8) | data[3];
                int dist = (data[4] << 16) | (data[5] << 8) | data[6];
                int cal = (data[7] << 16) | (data[8] << 8) | data[9];
                StepsReceived?.Invoke(steps, dist, (int)Math.Round(cal / 1000.0));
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
            else if (cmd == 0x44 || cmd == 0xBC)
            {
                if (data[1] != 0xFF)
                {
                    SleepReceived?.Invoke(data[5], data[6], data[7]);
                }
                StatusChanged?.Invoke("Done");
            }
        }

        private static byte ToBcd(int val)
        {
            return (byte)(((val / 10) << 4) | (val % 10));
        }
    }
}
