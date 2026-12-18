using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.IsolatedStorage;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Phone.Scheduler;
using Microsoft.Phone.Shell;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;

namespace GBandBackgroundAgent
{
    public static class SharedStateStore
    {
        private const string MutexName = "GBand3SharedStateMutex";
        private const string FileName = "gband_shared_state.txt";

        private static Dictionary<string, string> ReadAllInternal()
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var iso = IsolatedStorageFile.GetUserStoreForApplication())
                {
                    if (!iso.FileExists(FileName)) return dict;
                    using (var fs = iso.OpenFile(FileName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (var sr = new StreamReader(fs))
                    {
                        string line;
                        while ((line = sr.ReadLine()) != null)
                        {
                            int eq = line.IndexOf('=');
                            if (eq > 0)
                            {
                                string k = line.Substring(0, eq);
                                string v = line.Substring(eq + 1).Replace("\\n", "\n");
                                dict[k] = v;
                            }
                        }
                    }
                }
            }
            catch { }
            return dict;
        }

        private static void WriteAllInternal(Dictionary<string, string> dict)
        {
            try
            {
                using (var iso = IsolatedStorageFile.GetUserStoreForApplication())
                {
                    using (var fs = iso.OpenFile(FileName, FileMode.Create, FileAccess.Write, FileShare.Read))
                    using (var sw = new StreamWriter(fs))
                    {
                        foreach (var kv in dict)
                        {
                            string safeVal = (kv.Value ?? "").Replace("\r", "").Replace("\n", "\\n");
                            sw.WriteLine(kv.Key + "=" + safeVal);
                        }
                    }
                }
            }
            catch { }
        }

        public static string Get(string key, string fallback = "")
        {
            try
            {
                using (var mutex = new Mutex(false, MutexName))
                {
                    bool acquired = false;
                    try
                    {
                        acquired = mutex.WaitOne(1000);
                        var dict = ReadAllInternal();
                        string val;
                        if (dict.TryGetValue(key, out val) && !string.IsNullOrEmpty(val))
                            return val;
                    }
                    finally
                    {
                        if (acquired) { try { mutex.ReleaseMutex(); } catch { } }
                    }
                }
            }
            catch
            {
                var dict = ReadAllInternal();
                string val;
                if (dict.TryGetValue(key, out val) && !string.IsNullOrEmpty(val))
                    return val;
            }
            return fallback;
        }

        public static void SetMany(Dictionary<string, string> updates)
        {
            try
            {
                using (var mutex = new Mutex(false, MutexName))
                {
                    bool acquired = false;
                    try
                    {
                        acquired = mutex.WaitOne(1000);
                        var dict = ReadAllInternal();
                        foreach (var kv in updates)
                        {
                            if (kv.Value == null) dict.Remove(kv.Key);
                            else dict[kv.Key] = kv.Value;
                        }
                        WriteAllInternal(dict);
                    }
                    finally
                    {
                        if (acquired) { try { mutex.ReleaseMutex(); } catch { } }
                    }
                }
            }
            catch
            {
                var dict = ReadAllInternal();
                foreach (var kv in updates)
                {
                    if (kv.Value == null) dict.Remove(kv.Key);
                    else dict[kv.Key] = kv.Value;
                }
                WriteAllInternal(dict);
            }
        }

        public static void Set(string key, string value)
        {
            SetMany(new Dictionary<string, string> { { key, value } });
        }
    }

    public class ScheduledAgent : ScheduledTaskAgent
    {
        public const string TaskName = "GBandPeriodicSyncTask";
        public const string VitalsTileUri = "/MainPage.xaml?tab=vitals";
        public const string SleepTileUri = "/MainPage.xaml?tab=sleep";

        private static readonly Guid ServiceUuid = new Guid("6E40FFF0-B5A3-F393-E0A9-E50E24DCCA9E");
        private static readonly Guid WriteCharUuid = new Guid("6E400002-B5A3-F393-E0A9-E50E24DCCA9E");
        private static readonly Guid NotifyCharUuid = new Guid("6E400003-B5A3-F393-E0A9-E50E24DCCA9E");

        private static volatile bool _classInitialized;

        public ScheduledAgent()
        {
            if (!_classInitialized)
            {
                _classInitialized = true;
                Deployment.Current.Dispatcher.BeginInvoke(delegate
                {
                    Application.Current.UnhandledException += ScheduledAgent_UnhandledException;
                });
            }
        }

        private void ScheduledAgent_UnhandledException(object sender, ApplicationUnhandledExceptionEventArgs e)
        {
            if (Debugger.IsAttached)
            {
                Debugger.Break();
            }
        }

        protected override void OnInvoke(ScheduledTask task)
        {
            Task.Run(async () =>
            {
                try
                {
                    bool enabled = SharedStateStore.Get("BgSyncEnabled", "True") == "True";
                    if (!enabled)
                    {
                        NotifyComplete();
                        return;
                    }

                    int intervalMinutes = 30;
                    int.TryParse(SharedStateStore.Get("BgSyncIntervalMinutes", "30"), out intervalMinutes);

                    long lastTicks = 0;
                    if (long.TryParse(SharedStateStore.Get("LastBgSyncUtcTicks", "0"), out lastTicks) && lastTicks > 0)
                    {
                        DateTime lastUtc = new DateTime(lastTicks, DateTimeKind.Utc);
                        if ((DateTime.UtcNow - lastUtc).TotalMinutes < (intervalMinutes - 5))
                        {
                            NotifyComplete();
                            return;
                        }
                    }

                    string status = await SyncBandAndSaveAsync();
                    string nowStr = DateTime.Now.ToString("dd/MM HH:mm");
                    SharedStateStore.SetMany(new Dictionary<string, string>
                    {
                        { "LastBgSyncUtcTicks", DateTime.UtcNow.Ticks.ToString() },
                        { "LastBgSyncTime", nowStr + " (" + status + ")" }
                    });
                }
                catch (Exception ex)
                {
                    SharedStateStore.Set("LastBgSyncTime", DateTime.Now.ToString("dd/MM HH:mm") + " (Err: " + ex.Message + ")");
                }
                finally
                {
                    Deployment.Current.Dispatcher.BeginInvoke(() =>
                    {
                        try
                        {
                            UpdatePrimaryTodayTile();
                        }
                        catch { }
                        NotifyComplete();
                    });
                }
            });
        }

        private async Task<string> SyncBandAndSaveAsync()
        {
            string selector = GattDeviceService.GetDeviceSelectorFromUuid(ServiceUuid);
            var devices = await DeviceInformation.FindAllAsync(selector);
            if (devices == null || devices.Count == 0) return "No band found";

            var service = await GattDeviceService.FromIdAsync(devices[0].Id);
            {
                if (service == null) return "GATT null";

                var writeChars = service.GetCharacteristics(WriteCharUuid);
                var notifyChars = service.GetCharacteristics(NotifyCharUuid);
                if (writeChars.Count == 0 || notifyChars.Count == 0) return "No UART";

                var writeChar = writeChars[0];
                var notifyChar = notifyChars[0];

                int battery = -1;
                int totalSteps = 0;
                int totalMeters = 0;
                int totalCalories = 0;
                int liveSteps = 0;
                int liveMeters = 0;
                int liveCalories = 0;
                int packetCount = 0;
                var seenIntervals = new HashSet<int>();

                var gotBattery = new ManualResetEventSlim(false);
                var gotSteps = new ManualResetEventSlim(false);

                Windows.Foundation.TypedEventHandler<GattCharacteristic, GattValueChangedEventArgs> handler = (senderChar, args) =>
                {
                    byte[] data = args.CharacteristicValue.ToArray();
                    if (data.Length < 16) return;

                    byte cmd = data[0];
                    if (cmd == 0x03)
                    {
                        battery = data[1];
                        gotBattery.Set();
                    }
                    else if (cmd == 0x43)
                    {
                        packetCount++;
                        if (data[1] == 0xFF)
                        {
                            gotSteps.Set();
                        }
                        else if (data[1] != 0xF0)
                        {
                            int intervalIndex = data[4];
                            if (!seenIntervals.Contains(intervalIndex))
                            {
                                seenIntervals.Add(intervalIndex);
                                int cal = data[7] | (data[8] << 8);
                                int stp = data[9] | (data[10] << 8);
                                int dst = data[11] | (data[12] << 8);
                                totalCalories += cal;
                                totalSteps += stp;
                                totalMeters += dst;
                            }
                            if (data[1] >= data[2] - 1) gotSteps.Set();
                        }
                    }
                    else if (cmd == 0x48)
                    {
                        if (data[1] != 0xF0 && data[1] != 0xFF)
                        {
                            int stp = data[1] | (data[2] << 8) | (data[3] << 16);
                            int dst = (data[4] << 16) | (data[5] << 8) | (data[6]);
                            int cal = (data[7] << 16) | (data[8] << 8) | (data[9]);
                            if (stp <= 200000)
                            {
                                liveSteps = stp;
                                liveMeters = dst;
                                liveCalories = cal;
                            }
                        }
                        gotSteps.Set();
                    }
                };

                notifyChar.ValueChanged += handler;
                try
                {
                    await notifyChar.WriteClientCharacteristicConfigurationDescriptorAsync(
                        GattClientCharacteristicConfigurationDescriptorValue.Notify);

                    var writeOpt = writeChar.CharacteristicProperties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)
                        ? GattWriteOption.WriteWithoutResponse
                        : GattWriteOption.WriteWithResponse;

                    DateTime now = DateTime.Now;
                    byte[] timePkt = BuildPacket(0x01, new byte[] {
                        ToBcd(now.Year % 100), ToBcd(now.Month), ToBcd(now.Day),
                        ToBcd(now.Hour), ToBcd(now.Minute), ToBcd(now.Second), 0x01
                    });
                    await writeChar.WriteValueAsync(timePkt.AsBuffer(), writeOpt);
                    await Task.Delay(250);

                    byte[] batPkt = BuildPacket(0x03, new byte[0]);
                    await writeChar.WriteValueAsync(batPkt.AsBuffer(), writeOpt);
                    gotBattery.Wait(1800);

                    byte[] stepPkt = BuildPacket(0x43, new byte[] { 0x00, 0x0F, 0x00, 0x5F });
                    await writeChar.WriteValueAsync(stepPkt.AsBuffer(), writeOpt);
                    gotSteps.Wait(1800);

                    if (packetCount == 0 || (totalSteps == 0 && liveSteps == 0))
                    {
                        byte[] livePkt = BuildPacket(0x48, new byte[] { 0x00 });
                        await writeChar.WriteValueAsync(livePkt.AsBuffer(), writeOpt);
                        await Task.Delay(800);
                    }

                    int finalSteps = Math.Max(totalSteps, liveSteps);
                    int finalMeters = Math.Max(totalMeters, liveMeters);
                    int finalKcal = (int)Math.Round(Math.Max(totalCalories, liveCalories) / 1000.0);

                    var updates = new Dictionary<string, string>
                    {
                        { "CachedSteps", finalSteps.ToString() },
                        { "CachedMeters", finalMeters.ToString() },
                        { "CachedDistance", finalMeters.ToString() },
                        { "CachedCalories", finalKcal.ToString() },
                        { "CachedKcal", finalKcal.ToString() },
                        { "CachedTodayUpdated", DateTime.Now.ToString("dd/MM HH:mm") }
                    };
                    if (battery >= 0) updates["CachedBattery"] = battery.ToString();
                    SharedStateStore.SetMany(updates);

                    return "OK: " + finalSteps + " stp";
                }
                finally
                {
                    notifyChar.ValueChanged -= handler;
                }
            }
        }

        private static byte ToBcd(int val)
        {
            return (byte)(((val / 10) << 4) | (val % 10));
        }

        private static byte[] BuildPacket(byte cmd, byte[] payload)
        {
            byte[] pkt = new byte[16];
            pkt[0] = cmd;
            if (payload != null)
            {
                Array.Copy(payload, 0, pkt, 1, Math.Min(payload.Length, 14));
            }
            int sum = 0;
            for (int i = 0; i < 15; i++) sum += pkt[i];
            pkt[15] = (byte)(sum % 255);
            return pkt;
        }

        public static void UpdatePrimaryTodayTile()
        {
            try
            {
                string steps = SharedStateStore.Get("CachedSteps", "0");
                string meters = SharedStateStore.Get("CachedMeters", SharedStateStore.Get("CachedDistance", "0"));
                string kcal = SharedStateStore.Get("CachedCalories", SharedStateStore.Get("CachedKcal", "0"));
                string bat = SharedStateStore.Get("CachedBattery", "--");
                string updated = SharedStateStore.Get("CachedTodayUpdated", "--");

                string batSuffix = (bat == "--") ? "" : " (" + bat + "%)";
                string bodyText = steps + " steps\n" + meters + "m | " + kcal + " kcal\n(" + updated + ")";

                ShellTile primary = ShellTile.ActiveTiles.FirstOrDefault();
                if (primary != null)
                {
                    FlipTileData flip = new FlipTileData
                    {
                        Title = "G-BAND 3",
                        BackTitle = "G-BAND 3" + batSuffix,
                        BackContent = bodyText,
                        WideBackContent = bodyText,
                        SmallBackgroundImage = new Uri("Assets/Tiles/FlipCycleTileSmall.png", UriKind.Relative),
                        BackgroundImage = new Uri("Assets/Tiles/FlipCycleTileMedium.png", UriKind.Relative),
                        WideBackgroundImage = new Uri("Assets/Tiles/FlipCycleTileLarge.png", UriKind.Relative),
                        BackBackgroundImage = new Uri("Assets/Tiles/TransparentTile.png", UriKind.Relative),
                        WideBackBackgroundImage = new Uri("Assets/Tiles/TransparentTile.png", UriKind.Relative)
                    };
                    primary.Update(flip);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Primary tile update error: " + ex.Message);
            }
        }

        public static StandardTileData CreateVitalsTileData()
        {
            string hr = SharedStateStore.Get("CachedHr", "--");
            string spo2 = SharedStateStore.Get("CachedSpo2", "--");
            string stress = SharedStateStore.Get("CachedStress", "--");
            string updated = SharedStateStore.Get("CachedVitalsUpdated", "--");

            int sv = 0; string sDisp = stress; if (int.TryParse(stress, out sv) && sv > 0) { string slvl = sv < 30 ? "Relaxed" : (sv < 60 ? "Normal" : (sv < 80 ? "Medium" : "High")); sDisp = sv + " (" + slvl + ")"; } string body = "HR: " + hr + " | SpO2: " + spo2 + "\nStress: " + sDisp + "\n(" + updated + ")";
            return new StandardTileData
            {
                Title = "Vitals",
                BackTitle = "Vitals",
                BackContent = body,
                BackgroundImage = new Uri("Assets/Tiles/TransparentTile.png", UriKind.Relative),
                BackBackgroundImage = new Uri("Assets/Tiles/TransparentTile.png", UriKind.Relative)
            };
        }

        public static StandardTileData CreateSleepTileData()
        {
            string total = SharedStateStore.Get("CachedSleepTotal", "0h 0m");
            string stages = SharedStateStore.Get("CachedSleepStages", "D:0 mins L:0 mins");
            string updated = SharedStateStore.Get("CachedSleepUpdated", "--");

            string body = total + "\n" + stages + "\n(" + updated + ")";
            return new StandardTileData
            {
                Title = "Sleep",
                BackTitle = "Sleep",
                BackContent = body,
                BackgroundImage = new Uri("Assets/Tiles/TransparentTile.png", UriKind.Relative),
                BackBackgroundImage = new Uri("Assets/Tiles/TransparentTile.png", UriKind.Relative)
            };
        }

        public static void UpdateVitalsSecondaryTile()
        {
            try
            {
                ShellTile tile = ShellTile.ActiveTiles.FirstOrDefault(t => t.NavigationUri.ToString() == VitalsTileUri);
                if (tile != null) tile.Update(CreateVitalsTileData());
            }
            catch { }
        }

        public static void UpdateSleepSecondaryTile()
        {
            try
            {
                ShellTile tile = ShellTile.ActiveTiles.FirstOrDefault(t => t.NavigationUri.ToString() == SleepTileUri);
                if (tile != null) tile.Update(CreateSleepTileData());
            }
            catch { }
        }

        public static void UpdateAllLiveTiles()
        {
            UpdatePrimaryTodayTile();
            UpdateVitalsSecondaryTile();
            UpdateSleepSecondaryTile();
        }
    }
}





