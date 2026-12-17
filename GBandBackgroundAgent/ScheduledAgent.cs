using System;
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
    public class ScheduledAgent : ScheduledTaskAgent
    {
        public const string TaskName = "GBandPeriodicSyncTask";
        public const string VitalsTileUri = "/MainPage.xaml?tab=vitals";
        public const string SleepTileUri = "/MainPage.xaml?tab=sleep";

        private static readonly Guid ServiceUuid = new Guid("6e40fff0-b5a3-f393-e0a9-e50e24dcca9e");
        private static readonly Guid WriteCharUuid = new Guid("6e400002-b5a3-f393-e0a9-e50e24dcca9e");
        private static readonly Guid NotifyCharUuid = new Guid("6e400003-b5a3-f393-e0a9-e50e24dcca9e");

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
                    var settings = IsolatedStorageSettings.ApplicationSettings;
                    bool enabled = true;
                    if (settings.Contains("BgSyncEnabled"))
                    {
                        enabled = Convert.ToBoolean(settings["BgSyncEnabled"]);
                    }

                    if (!enabled)
                    {
                        NotifyComplete();
                        return;
                    }

                    int intervalMinutes = 30;
                    if (settings.Contains("BgSyncIntervalMinutes"))
                    {
                        intervalMinutes = Convert.ToInt32(settings["BgSyncIntervalMinutes"]);
                    }

                    if (settings.Contains("LastBgSyncUtcTicks"))
                    {
                        long lastTicks = Convert.ToInt64(settings["LastBgSyncUtcTicks"]);
                        DateTime lastUtc = new DateTime(lastTicks, DateTimeKind.Utc);
                        if ((DateTime.UtcNow - lastUtc).TotalMinutes < (intervalMinutes - 5))
                        {
                            NotifyComplete();
                            return;
                        }
                    }

                    await SyncBandAndSaveAsync();
                    settings["LastBgSyncUtcTicks"] = DateTime.UtcNow.Ticks;
                    settings["LastBgSyncTime"] = DateTime.Now.ToString("dd/MM HH:mm");
                    settings["LastBgSyncText"] = DateTime.Now.ToString("dd/MM HH:mm");
                    settings.Save();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("BG Sync error: " + ex.Message);
                }
                finally
                {
                    Deployment.Current.Dispatcher.BeginInvoke(() =>
                    {
                        try
                        {
                            UpdateAllLiveTiles();
                        }
                        catch { }
                        NotifyComplete();
                    });
                }
            });
        }

        private async Task SyncBandAndSaveAsync()
        {
            string selector = GattDeviceService.GetDeviceSelectorFromUuid(ServiceUuid);
            var devices = await DeviceInformation.FindAllAsync(selector);
            if (devices == null || devices.Count == 0) return;

            using (var service = await GattDeviceService.FromIdAsync(devices[0].Id))
            {
                if (service == null) return;

                var writeChars = service.GetCharacteristics(WriteCharUuid);
                var notifyChars = service.GetCharacteristics(NotifyCharUuid);
                if (writeChars.Count == 0 || notifyChars.Count == 0) return;

                var writeChar = writeChars[0];
                var notifyChar = notifyChars[0];

                int battery = -1;
                int totalSteps = 0;
                int totalMeters = 0;
                int totalCalories = 0;
                int liveSteps = 0;
                int liveMeters = 0;
                int liveCalories = 0;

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
                        if (data[1] == 0xFF)
                        {
                            gotSteps.Set();
                        }
                        else if (data[1] != 0xF0)
                        {
                            int cal = data[7] | (data[8] << 8);
                            int stp = data[9] | (data[10] << 8);
                            int dst = data[11] | (data[12] << 8);
                            totalCalories += cal;
                            totalSteps += stp;
                            totalMeters += dst;
                            if (data[1] >= data[2] - 1) gotSteps.Set();
                        }
                    }
                    else if (cmd == 0x48)
                    {
                        if (data[1] != 0xF0 && data[1] != 0xFF)
                        {
                            int stp = data[1] | (data[2] << 8) | (data[3] << 16);
                            int cal = data[4] | (data[5] << 8) | (data[6] << 16);
                            int dst = data[7] | (data[8] << 8) | (data[9] << 16);
                            if (stp >= 0 && stp <= 200000)
                            {
                                liveSteps = stp;
                                liveCalories = cal;
                                liveMeters = dst;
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

                    DateTime now = DateTime.Now;
                    byte[] timePkt = BuildPacket(0x01, new byte[] {
                        ToBcd(now.Year % 100), ToBcd(now.Month), ToBcd(now.Day),
                        ToBcd(now.Hour), ToBcd(now.Minute), ToBcd(now.Second), 0x01
                    });
                    await writeChar.WriteValueAsync(timePkt.AsBuffer(), GattWriteOption.WriteWithoutResponse);
                    await Task.Delay(250);

                    byte[] batPkt = BuildPacket(0x03, new byte[0]);
                    await writeChar.WriteValueAsync(batPkt.AsBuffer(), GattWriteOption.WriteWithoutResponse);
                    gotBattery.Wait(2000);

                    byte[] stepPkt = BuildPacket(0x43, new byte[] { 0x00, 0x0F, 0x00, 0x5F });
                    await writeChar.WriteValueAsync(stepPkt.AsBuffer(), GattWriteOption.WriteWithoutResponse);
                    gotSteps.Wait(2500);

                    byte[] livePkt = BuildPacket(0x48, new byte[0]);
                    await writeChar.WriteValueAsync(livePkt.AsBuffer(), GattWriteOption.WriteWithoutResponse);
                    await Task.Delay(800);

                    int finalSteps = Math.Max(totalSteps, liveSteps);
                    int finalMeters = Math.Max(totalMeters, liveMeters);
                    int finalKcal = (int)Math.Round(Math.Max(totalCalories, liveCalories) / 1000.0);

                    var settings = IsolatedStorageSettings.ApplicationSettings;
                    if (battery >= 0) settings["CachedBattery"] = battery;
                    if (finalSteps >= 0 && finalSteps <= 200000)
                    {
                        settings["CachedSteps"] = finalSteps;
                        settings["CachedMeters"] = finalMeters;
                        settings["CachedDistance"] = finalMeters;
                        settings["CachedCalories"] = finalKcal;
                        settings["CachedKcal"] = finalKcal;
                    }
                    settings["CachedTodayUpdated"] = DateTime.Now.ToString("dd/MM HH:mm");
                    settings.Save();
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

        private static string GetSettingStr(IsolatedStorageSettings settings, string key, string fallback)
        {
            if (settings.Contains(key) && settings[key] != null)
            {
                string s = settings[key].ToString();
                if (!string.IsNullOrWhiteSpace(s)) return s;
            }
            return fallback;
        }

        public static void UpdatePrimaryTodayTile()
        {
            try
            {
                var settings = IsolatedStorageSettings.ApplicationSettings;
                string steps = GetSettingStr(settings, "CachedSteps", "0");
                int stepNum = 0;
                if (int.TryParse(steps, out stepNum) && stepNum > 200000)
                {
                    steps = "0";
                }
                string meters = GetSettingStr(settings, "CachedMeters", GetSettingStr(settings, "CachedDistance", "0"));
                string kcal = GetSettingStr(settings, "CachedCalories", GetSettingStr(settings, "CachedKcal", "0"));
                string bat = GetSettingStr(settings, "CachedBattery", "--");
                string updated = GetSettingStr(settings, "CachedTodayUpdated", "--");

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
            var settings = IsolatedStorageSettings.ApplicationSettings;
            string hr = GetSettingStr(settings, "CachedHr", "--");
            string spo2 = GetSettingStr(settings, "CachedSpo2", "--");
            string stress = GetSettingStr(settings, "CachedStress", "--");
            string updated = GetSettingStr(settings, "CachedVitalsUpdated", "--");

            string body = "HR: " + hr + " | SpO2: " + spo2 + "%\nStress: " + stress + "\n(" + updated + ")";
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
            var settings = IsolatedStorageSettings.ApplicationSettings;
            string total = GetSettingStr(settings, "CachedSleepTotal", "0h 0m");
            string stages = GetSettingStr(settings, "CachedSleepStages", "D:0m L:0m A:0m");
            string updated = GetSettingStr(settings, "CachedSleepUpdated", "--");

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
                if (tile != null)
                {
                    tile.Update(CreateVitalsTileData());
                }
            }
            catch { }
        }

        public static void UpdateSleepSecondaryTile()
        {
            try
            {
                ShellTile tile = ShellTile.ActiveTiles.FirstOrDefault(t => t.NavigationUri.ToString() == SleepTileUri);
                if (tile != null)
                {
                    tile.Update(CreateSleepTileData());
                }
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
