using System;
using System.IO.IsolatedStorage;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Navigation;
using System.Windows.Threading;
using Microsoft.Phone.Controls;
using Microsoft.Phone.Scheduler;
using GBandBackgroundAgent;

namespace GBandSilverlight
{
    public partial class SettingsPage : PhoneApplicationPage
    {
        private Border _toggleTrack;
        private Border _toggleThumb;
        private TextBlock _toggleLabel;
        private StackPanel _intervalPanel;
        private Border[] _intervalCards;
        private TextBlock _statusInfoText;
        private TextBlock _lastSyncInfoText;
        private DispatcherTimer _pollTimer;

        private readonly int[] _intervals = new int[] { 30, 60, 120 };
        private readonly string[] _intervalNames = new string[]
        {
            "Every 30 minutes",
            "Every 1 hour",
            "Every 2 hours"
        };

        public SettingsPage()
        {
            InitializeComponent();
            BuildSettingsUi();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e) { base.OnNavigatedFrom(e); if (_pollTimer != null) _pollTimer.Stop(); }
        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            RefreshUiState();
            if (_pollTimer == null) { _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) }; _pollTimer.Tick += (ts, te) => RefreshUiState(); } _pollTimer.Start();
        }

        private void BuildSettingsUi()
        {
            var root = new Grid
            {
                Background = new SolidColorBrush(Colors.Black)
            };

            var scroll = new ScrollViewer
            {
                Margin = new Thickness(24, 16, 24, 24)
            };

            var stack = new StackPanel();

            var appTitle = new TextBlock
            {
                Text = "G-BAND 3 COMPANION",
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Colors.White),
                Margin = new Thickness(0, 0, 0, 4)
            };
            stack.Children.Add(appTitle);

            var pageTitle = new TextBlock
            {
                Text = "settings",
                FontSize = 54,
                FontWeight = FontWeights.Light,
                Foreground = new SolidColorBrush(Colors.White),
                Margin = new Thickness(0, 0, 0, 24)
            };
            stack.Children.Add(pageTitle);

            var sectionHeader = new TextBlock
            {
                Text = "Background sync",
                FontSize = 28,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Colors.White),
                Margin = new Thickness(0, 0, 0, 6)
            };
            stack.Children.Add(sectionHeader);

            var sectionDesc = new TextBlock
            {
                Text = "Automatically sync time, battery, and steps while the app is closed. Vitals and sleep remain manual.",
                FontSize = 19,
                Foreground = new SolidColorBrush(Colors.LightGray),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 16)
            };
            stack.Children.Add(sectionDesc);

            var toggleRow = new Grid
            {
                Margin = new Thickness(0, 0, 0, 18)
            };
            toggleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            toggleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _toggleLabel = new TextBlock
            {
                Text = "On",
                FontSize = 24,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new SolidColorBrush(Colors.White)
            };
            Grid.SetColumn(_toggleLabel, 0);
            toggleRow.Children.Add(_toggleLabel);

            _toggleTrack = new Border
            {
                Width = 76,
                Height = 34,
                BorderThickness = new Thickness(2),
                BorderBrush = new SolidColorBrush(Colors.White),
                Background = new SolidColorBrush(Color.FromArgb(255, 27, 161, 226)),
                Padding = new Thickness(2)
            };

            _toggleThumb = new Border
            {
                Width = 22,
                Height = 26,
                Background = new SolidColorBrush(Colors.White),
                HorizontalAlignment = HorizontalAlignment.Right
            };
            _toggleTrack.Child = _toggleThumb;
            _toggleTrack.Tap += (s, e) =>
            {
                bool current = GetBgSyncEnabled();
                bool next = !current;
                SharedStateStore.Set("BgSyncEnabled", next.ToString());
                IsolatedStorageSettings.ApplicationSettings["BgSyncEnabled"] = next;
                IsolatedStorageSettings.ApplicationSettings.Save();
                ConfigurePeriodicAgent(next);
                RefreshUiState();
            if (_pollTimer == null) { _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) }; _pollTimer.Tick += (ts, te) => RefreshUiState(); } _pollTimer.Start();
            };

            Grid.SetColumn(_toggleTrack, 1);
            toggleRow.Children.Add(_toggleTrack);
            stack.Children.Add(toggleRow);

            _intervalPanel = new StackPanel
            {
                Margin = new Thickness(0, 0, 0, 20)
            };

            var intervalTitle = new TextBlock
            {
                Text = "Sync interval",
                FontSize = 22,
                Foreground = new SolidColorBrush(Colors.LightGray),
                Margin = new Thickness(0, 0, 0, 10)
            };
            _intervalPanel.Children.Add(intervalTitle);

            _intervalCards = new Border[_intervals.Length];
            for (int i = 0; i < _intervals.Length; i++)
            {
                int idx = i;
                var card = new Border
                {
                    BorderThickness = new Thickness(2),
                    BorderBrush = new SolidColorBrush(Colors.DarkGray),
                    Background = new SolidColorBrush(Color.FromArgb(255, 28, 28, 28)),
                    Padding = new Thickness(14, 12, 14, 12),
                    Margin = new Thickness(0, 0, 0, 10)
                };

                var txt = new TextBlock
                {
                    Text = _intervalNames[idx],
                    FontSize = 22,
                    Foreground = new SolidColorBrush(Colors.White)
                };
                card.Child = txt;

                card.Tap += (s, e) =>
                {
                    SharedStateStore.Set("BgSyncIntervalMinutes", _intervals[idx].ToString());
                    IsolatedStorageSettings.ApplicationSettings["BgSyncIntervalMinutes"] = _intervals[idx];
                    IsolatedStorageSettings.ApplicationSettings.Save();
                    ConfigurePeriodicAgent(true);
                    RefreshUiState();
            if (_pollTimer == null) { _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) }; _pollTimer.Tick += (ts, te) => RefreshUiState(); } _pollTimer.Start();
                };

                _intervalCards[idx] = card;
                _intervalPanel.Children.Add(card);
            }

            stack.Children.Add(_intervalPanel);

            _statusInfoText = new TextBlock
            {
                Text = "OS Task Registered: Checking...",
                FontSize = 18,
                Foreground = new SolidColorBrush(Colors.LightGray),
                Margin = new Thickness(0, 4, 0, 4)
            };
            stack.Children.Add(_statusInfoText);

            _lastSyncInfoText = new TextBlock
            {
                Text = "Last background sync: --",
                FontSize = 18,
                Foreground = new SolidColorBrush(Colors.LightGray),
                Margin = new Thickness(0, 0, 0, 14)
            };
            stack.Children.Add(_lastSyncInfoText);

            var testBtn = new Button
            {
                Content = "Test Background Task Now",
                FontSize = 20
            };
            testBtn.Click += async (s, e) =>
            {
                try
                {
                    _lastSyncInfoText.Text = "Last background sync: Launching...";
                    SharedStateStore.Set("LastBgSyncUtcTicks", "0");
                    SharedStateStore.Set("LastBgSyncTime", "Launching...");
                    if (MainPage.ActiveBle != null) MainPage.ActiveBle.Disconnect();
                    ConfigurePeriodicAgent(true);
                    ScheduledActionService.LaunchForTest(ScheduledAgent.TaskName, TimeSpan.FromSeconds(1));
                    await Task.Delay(3500);
                    RefreshUiState();
            if (_pollTimer == null) { _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) }; _pollTimer.Tick += (ts, te) => RefreshUiState(); } _pollTimer.Start();
                }
                catch (Exception ex)
                {
                    _lastSyncInfoText.Text = "Last background sync: Err - " + ex.Message;
                }
            };
            stack.Children.Add(testBtn);

            scroll.Content = stack;
            root.Children.Add(scroll);
            this.Content = root;
        }

        private void RefreshUiState()
        {
            bool enabled = GetBgSyncEnabled();
            int selectedMinutes = GetBgSyncInterval();

            _toggleLabel.Text = enabled ? "On" : "Off";
            _toggleThumb.HorizontalAlignment = enabled ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            _toggleTrack.Background = new SolidColorBrush(enabled
                ? Color.FromArgb(255, 27, 161, 226)
                : Color.FromArgb(255, 60, 60, 60));

            _intervalPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;

            for (int i = 0; i < _intervals.Length; i++)
            {
                bool isSel = (_intervals[i] == selectedMinutes);
                _intervalCards[i].BorderBrush = new SolidColorBrush(isSel
                    ? Color.FromArgb(255, 27, 161, 226)
                    : Colors.DarkGray);
                _intervalCards[i].Background = new SolidColorBrush(isSel
                    ? Color.FromArgb(255, 20, 55, 75)
                    : Color.FromArgb(255, 28, 28, 28));
            }

            try
            {
                var task = ScheduledActionService.Find(ScheduledAgent.TaskName) as PeriodicTask;
                _statusInfoText.Text = "OS Task Registered: " + (task != null ? "Yes" : "No");
            }
            catch
            {
                _statusInfoText.Text = "OS Task Registered: Unknown";
            }

            string lastBg = SharedStateStore.Get("LastBgSyncTime", "--");
            _lastSyncInfoText.Text = "Last background sync: " + lastBg;
        }

        public static bool GetBgSyncEnabled()
        {
            string val = SharedStateStore.Get("BgSyncEnabled", "");
            if (!string.IsNullOrEmpty(val)) return val == "True";
            var settings = IsolatedStorageSettings.ApplicationSettings;
            if (!settings.Contains("BgSyncEnabled"))
            {
                settings["BgSyncEnabled"] = true;
                settings.Save();
            }
            bool b = (bool)settings["BgSyncEnabled"];
            SharedStateStore.Set("BgSyncEnabled", b.ToString());
            return b;
        }

        public static int GetBgSyncInterval()
        {
            string val = SharedStateStore.Get("BgSyncIntervalMinutes", "");
            int parsed;
            if (int.TryParse(val, out parsed) && parsed > 0) return parsed;
            var settings = IsolatedStorageSettings.ApplicationSettings;
            if (!settings.Contains("BgSyncIntervalMinutes"))
            {
                settings["BgSyncIntervalMinutes"] = 30;
                settings.Save();
            }
            int m = (int)settings["BgSyncIntervalMinutes"];
            SharedStateStore.Set("BgSyncIntervalMinutes", m.ToString());
            return m;
        }

        public static void ConfigurePeriodicAgent(bool enable)
        {
            try
            {
                var existing = ScheduledActionService.Find(ScheduledAgent.TaskName);
                if (existing != null)
                {
                    ScheduledActionService.Remove(ScheduledAgent.TaskName);
                }

                if (enable)
                {
                    var task = new PeriodicTask(ScheduledAgent.TaskName)
                    {
                        Description = "Syncs G-Band 3 time, battery, and steps and updates Live Tile."
                    };
                    ScheduledActionService.Add(task);
                }
            }
            catch
            {
            }
        }
    }
}

