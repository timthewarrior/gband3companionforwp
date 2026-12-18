using System;
using System.IO.IsolatedStorage;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Navigation;
using Microsoft.Phone.Controls;
using Microsoft.Phone.Shell;
using GBandBackgroundAgent;

namespace GBandSilverlight
{
    public partial class MainPage : PhoneApplicationPage
    {
        public static QRingBleService ActiveBle;
        private readonly QRingBleService _ble = new QRingBleService();
        private Pivot _pivot;
        private readonly TextBlock _statusText = new TextBlock { Text = "Connecting to G-Band 3...", TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Colors.Gray), Margin = new Thickness(12, 4, 12, 46) };
        private readonly TextBlock _batteryText = new TextBlock { Text = "-- %", FontSize = 36, FontWeight = FontWeights.SemiBold };
        private readonly TextBlock _stepsText = new TextBlock { Text = "0", FontSize = 54, FontWeight = FontWeights.Bold };
        private readonly TextBlock _distCalText = new TextBlock { Text = "0 m  |  0 kcal", Foreground = new SolidColorBrush(Colors.LightGray), FontSize = 20 };
        private readonly TextBlock _hrText = new TextBlock { Text = "-- BPM", FontSize = 36, FontWeight = FontWeights.SemiBold };
        private readonly TextBlock _spo2Text = new TextBlock { Text = "-- %", FontSize = 36, FontWeight = FontWeights.SemiBold };
        private readonly TextBlock _stressText = new TextBlock { Text = "--", FontSize = 36, FontWeight = FontWeights.SemiBold };
        private readonly TextBlock _sleepTotalText = new TextBlock { Text = "0h 0m", FontSize = 44, FontWeight = FontWeights.Bold };
        private readonly TextBlock _sleepBreakdownText = new TextBlock { Text = "Deep: 0 mins  |  Light: 0 mins", Foreground = new SolidColorBrush(Colors.LightGray), FontSize = 18 };

        public MainPage()
        {
            InitializeComponent(); ActiveBle = _ble; try { Windows.UI.Notifications.TileUpdateManager.CreateTileUpdaterForApplication().Clear(); } catch { }
            BuildMetroPivotUi();
            BuildMinimizedMenuBar();
            LoadCachedValues();

            _ble.StatusChanged += msg => Dispatcher.BeginInvoke(() => _statusText.Text = msg);
            _ble.BatteryReceived += pct => Dispatcher.BeginInvoke(() =>
            {
                _batteryText.Text = pct + " %";
                var settings = IsolatedStorageSettings.ApplicationSettings;
                settings["CachedBattery"] = pct; settings["CachedTodayUpdated"] = DateTime.Now.ToString("dd/MM HH:mm");
                settings.Save();
                ScheduledAgent.UpdatePrimaryTodayTile();
            });
            _ble.HeartRateReceived += bpm => Dispatcher.BeginInvoke(() =>
            {
                _hrText.Text = bpm + " BPM";
                SaveVitalsCache("CachedHr", bpm);
            });
            _ble.Spo2Received += pct => Dispatcher.BeginInvoke(() =>
            {
                _spo2Text.Text = pct + " %";
                SaveVitalsCache("CachedSpo2", pct);
            });
            _ble.StressReceived += val => Dispatcher.BeginInvoke(() =>
            {
                string lvl = val < 30 ? "Relaxed" : (val < 60 ? "Normal" : (val < 80 ? "Medium" : "High")); _stressText.Text = val + " (" + lvl + ")";
                SaveVitalsCache("CachedStress", val);
            });
            _ble.StepsReceived += (steps, dist, cal) => Dispatcher.BeginInvoke(() =>
            {
                _stepsText.Text = steps.ToString();
                _distCalText.Text = dist + " m  |  " + cal + " kcal";
                SharedStateStore.SetMany(new System.Collections.Generic.Dictionary<string, string>
                {
                    { "CachedSteps", steps.ToString() },
                    { "CachedMeters", dist.ToString() },
                    { "CachedDistance", dist.ToString() },
                    { "CachedCalories", cal.ToString() },
                    { "CachedKcal", cal.ToString() },
                    { "CachedTodayUpdated", DateTime.Now.ToString("dd/MM HH:mm") }
                });
                ScheduledAgent.UpdatePrimaryTodayTile();
            });
            _ble.SleepReceived += (deep, light, awake) => Dispatcher.BeginInvoke(() =>
            {
                int total = deep + light;
                _sleepTotalText.Text = (total / 60) + "h " + (total % 60) + "m";
                _sleepBreakdownText.Text = "Deep: " + deep + " mins  |  Light: " + light + " mins";
                var settings = IsolatedStorageSettings.ApplicationSettings;
                settings["CachedSleepDeep"] = deep;
                settings["CachedSleepLight"] = light;
                settings["CachedSleepAwake"] = awake;
                settings["CachedSleepUpdated"] = DateTime.Now.ToString("dd/MM HH:mm");
                settings.Save();
                SharedStateStore.SetMany(new System.Collections.Generic.Dictionary<string, string> { { "CachedSleepTotal", (total / 60) + "h " + (total % 60) + "m" }, { "CachedSleepStages", "D:" + deep + " mins L:" + light + " mins" }, { "CachedSleepUpdated", DateTime.Now.ToString("dd/MM HH:mm") } }); ScheduledAgent.UpdateSleepSecondaryTile();
            });

            Loaded += async (s, e) => await AutoConnectAndSyncAsync();
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            if (_pivot != null && NavigationContext.QueryString.ContainsKey("tile"))
            {
                string target = NavigationContext.QueryString["tile"];
                if (target == "vitals") _pivot.SelectedIndex = 1;
                else if (target == "sleep") _pivot.SelectedIndex = 2;
            }
        }

        private void BuildMinimizedMenuBar()
        {
            var appBar = new ApplicationBar
            {
                Mode = ApplicationBarMode.Minimized,
                IsVisible = true,
                Opacity = 0.95
            };
            var settingsMenuItem = new ApplicationBarMenuItem("settings");
            settingsMenuItem.Click += (s, e) => NavigationService.Navigate(new Uri("/SettingsPage.xaml", UriKind.Relative));
            appBar.MenuItems.Add(settingsMenuItem);
            ApplicationBar = appBar;
        }

        private void LoadCachedValues()
        {
            var settings = IsolatedStorageSettings.ApplicationSettings;
            if (settings.Contains("CachedBattery")) _batteryText.Text = settings["CachedBattery"] + " %";
            if (settings.Contains("CachedSteps"))
            {
                int s = (int)settings["CachedSteps"];
                int d = settings.Contains("CachedDist") ? (int)settings["CachedDist"] : 0;
                int k = settings.Contains("CachedKcal") ? (int)settings["CachedKcal"] : 0;
                _stepsText.Text = s.ToString();
                _distCalText.Text = d + " m  |  " + k + " kcal";
            }
            if (settings.Contains("CachedHr")) _hrText.Text = settings["CachedHr"] + " BPM";
            if (settings.Contains("CachedSpo2")) _spo2Text.Text = settings["CachedSpo2"] + " %";
            if (settings.Contains("CachedStress")) { int sv = Convert.ToInt32(settings["CachedStress"]); string slvl = sv < 30 ? "Relaxed" : (sv < 60 ? "Normal" : (sv < 80 ? "Medium" : "High")); _stressText.Text = sv + " (" + slvl + ")"; }
            if (settings.Contains("CachedSleepDeep") || settings.Contains("CachedSleepLight"))
            {
                int deep = settings.Contains("CachedSleepDeep") ? (int)settings["CachedSleepDeep"] : 0;
                int light = settings.Contains("CachedSleepLight") ? (int)settings["CachedSleepLight"] : 0;
                int awake = settings.Contains("CachedSleepAwake") ? (int)settings["CachedSleepAwake"] : 0;
                int total = deep + light;
                _sleepTotalText.Text = (total / 60) + "h " + (total % 60) + "m";
                _sleepBreakdownText.Text = "Deep: " + deep + " mins  |  Light: " + light + " mins";
            }

            if (!settings.Contains("BgSyncEnabled"))
            {
                settings["BgSyncEnabled"] = true;
                settings["BgSyncInterval"] = 30;
                settings.Save();
            }

            bool bgEnabled = (bool)settings["BgSyncEnabled"];
            SettingsPage.ConfigurePeriodicAgent(bgEnabled);
            try { ScheduledAgent.UpdateAllLiveTiles(); } catch { }
        }

        private void SaveVitalsCache(string key, int val)
        {
            var settings = IsolatedStorageSettings.ApplicationSettings;
            settings[key] = val;
            settings["CachedVitalsUpdated"] = DateTime.Now.ToString("dd/MM HH:mm");
            settings.Save();
            SharedStateStore.SetMany(new System.Collections.Generic.Dictionary<string, string> { { "CachedHr", _hrText.Text.Replace(" BPM", "") }, { "CachedSpo2", _spo2Text.Text.Replace(" %", "") }, { "CachedStress", _stressText.Text.Split(' ')[0] }, { "CachedVitalsUpdated", DateTime.Now.ToString("dd/MM HH:mm") } }); ScheduledAgent.UpdateVitalsSecondaryTile();
        }

        private void PinVitalsTile()
        {
            try
            {
                var existing = ShellTile.ActiveTiles.FirstOrDefault(t => t.NavigationUri.ToString() == ScheduledAgent.VitalsTileUri.ToString());
                if (existing != null)
                {
                    SharedStateStore.SetMany(new System.Collections.Generic.Dictionary<string, string> { { "CachedHr", _hrText.Text.Replace(" BPM", "") }, { "CachedSpo2", _spo2Text.Text.Replace(" %", "") }, { "CachedStress", _stressText.Text.Split(' ')[0] }, { "CachedVitalsUpdated", DateTime.Now.ToString("dd/MM HH:mm") } }); ScheduledAgent.UpdateVitalsSecondaryTile();
                    _statusText.Text = "Vitals tile already pinned (updated).";
                    return;
                }
                ShellTile.Create(new Uri(ScheduledAgent.VitalsTileUri.ToString(), UriKind.Relative), ScheduledAgent.CreateVitalsTileData());
            }
            catch (Exception ex)
            {
                _statusText.Text = "Pin error: " + ex.Message;
            }
        }

        private void PinSleepTile()
        {
            try
            {
                var existing = ShellTile.ActiveTiles.FirstOrDefault(t => t.NavigationUri.ToString() == ScheduledAgent.SleepTileUri.ToString());
                if (existing != null)
                {
                    ScheduledAgent.UpdateSleepSecondaryTile();
                    _statusText.Text = "Sleep tile already pinned (updated).";
                    return;
                }
                ShellTile.Create(new Uri(ScheduledAgent.SleepTileUri.ToString(), UriKind.Relative), ScheduledAgent.CreateSleepTileData());
            }
            catch (Exception ex)
            {
                _statusText.Text = "Pin error: " + ex.Message;
            }
        }

        private async Task AutoConnectAndSyncAsync()
        {
            if (await _ble.ConnectAsync())
            {
                await SyncTimeBatteryAndStepsAsync();
            }
        }

        private async Task SyncTimeBatteryAndStepsAsync()
        {
            await _ble.SyncTimeAsync();
            await Task.Delay(250);
            await _ble.RequestBatteryAsync();
            await Task.Delay(250);
            await _ble.RequestTodayStepsAsync();
        }

        private void BuildMetroPivotUi()
        {
            _pivot = new Pivot { Title = "G-BAND 3 Companion", Foreground = new SolidColorBrush(Colors.White) };

            var todayStack = new StackPanel { Margin = new Thickness(12, 8, 12, 12) };
            todayStack.Children.Add(new TextBlock { Text = "STEPS TODAY", Foreground = new SolidColorBrush(Colors.Gray), FontSize = 16 });
            todayStack.Children.Add(_stepsText);
            todayStack.Children.Add(_distCalText);

            var batPanel = new StackPanel { Margin = new Thickness(0, 20, 0, 24) };
            batPanel.Children.Add(new TextBlock { Text = "BATTERY", Foreground = new SolidColorBrush(Colors.Gray), FontSize = 16 });
            batPanel.Children.Add(_batteryText);
            todayStack.Children.Add(batPanel);

            todayStack.Children.Add(MakeButton("Sync Time, Battery & Steps", () => SyncTimeBatteryAndStepsAsync()));
            todayStack.Children.Add(MakeButton("Find Band", () => _ble.FindBandAsync()));
            _pivot.Items.Add(new PivotItem { Header = "today", Content = todayStack });

            var vitalsStack = new StackPanel { Margin = new Thickness(12, 8, 12, 12) };
            vitalsStack.Children.Add(new TextBlock { Text = "HEART RATE", Foreground = new SolidColorBrush(Colors.Gray), FontSize = 16 });
            vitalsStack.Children.Add(_hrText);
            vitalsStack.Children.Add(MakeButton("Measure Heart Rate", () => _ble.StartHeartRateAsync()));

            vitalsStack.Children.Add(new TextBlock { Text = "BLOOD OXYGEN (SpO2)", Foreground = new SolidColorBrush(Colors.Gray), FontSize = 16, Margin = new Thickness(0, 12, 0, 0) });
            vitalsStack.Children.Add(_spo2Text);
            vitalsStack.Children.Add(MakeButton("Measure SpO2", () => _ble.StartSpo2Async()));

            vitalsStack.Children.Add(new TextBlock { Text = "STRESS", Foreground = new SolidColorBrush(Colors.Gray), FontSize = 16, Margin = new Thickness(0, 12, 0, 0) });
            vitalsStack.Children.Add(_stressText);
            vitalsStack.Children.Add(MakeButton("Measure Stress", () => _ble.StartStressAsync()));
            vitalsStack.Children.Add(MakeSyncButton("Pin Vitals Tile", () => PinVitalsTile()));
            _pivot.Items.Add(new PivotItem { Header = "vitals", Content = vitalsStack });

            var sleepStack = new StackPanel { Margin = new Thickness(12, 8, 12, 12) };
            sleepStack.Children.Add(new TextBlock { Text = "LAST NIGHT'S SLEEP", Foreground = new SolidColorBrush(Colors.Gray), FontSize = 16 });
            sleepStack.Children.Add(_sleepTotalText);
            sleepStack.Children.Add(_sleepBreakdownText);
            sleepStack.Children.Add(MakeButton("Sync Sleep Log", () => _ble.RequestSleepAsync()));
            sleepStack.Children.Add(MakeSyncButton("Pin Sleep Tile", () => PinSleepTile()));
            _pivot.Items.Add(new PivotItem { Header = "sleep", Content = sleepStack });

            var rootGrid = new Grid { Background = new SolidColorBrush(Colors.Black) };
            rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(_pivot, 0);
            Grid.SetRow(_statusText, 1);
            rootGrid.Children.Add(_pivot);
            rootGrid.Children.Add(_statusText);

            Content = rootGrid;
        }

        private Button MakeButton(string label, Func<Task> action)
        {
            var btn = new Button { Content = label, Margin = new Thickness(0, 4, 0, 4) };
            btn.Click += async (s, e) => await action();
            return btn;
        }

        private Button MakeSyncButton(string label, Action action)
        {
            var btn = new Button { Content = label, Margin = new Thickness(0, 4, 0, 4) };
            btn.Click += (s, e) => action();
            return btn;
        }
    }
}


















