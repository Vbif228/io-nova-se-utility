using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MouseControl.Models;
using MouseControl.Native;
using MouseControl.Services;

namespace MouseControl
{
    public partial class MainWindow : Window
    {
        private readonly AppSettings _settings;
        private readonly SensorSettingsEditor _sensorEditor;
        private bool _hasSensorEdits;
        private bool _isCapturingKey = false;
        private bool _isAdjustingThresh = false;
        private int _testClickCounter = 0;
        private Button _activeTabButton = null!;
        private int _selectedDpiStage = 2;
        private bool _isUpdatingDpiUi = false;

        private static void Log(string msg)
        {
            try
            {
                string logPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "MouseControl", "app.log");
                File.AppendAllText(logPath, $"[{DateTime.Now:HH:mm:ss.fff}] [MainWindow] {msg}\n");
            }
            catch { }
        }

        public MainWindow()
        {
            Log("Constructor start");
            try
            {
                InitializeComponent();
                Log("InitializeComponent done");
            }
            catch (Exception ex)
            {
                Log($"InitializeComponent failed: {ex}");
                throw;
            }

            _settings = ((App)Application.Current).Settings;
            _sensorEditor = new SensorSettingsEditor(_settings);
            _activeTabButton = TabBtnBattery;

            try
            {
                LoadSettingsIntoUi();
                Log("LoadSettingsIntoUi done");
            }
            catch (Exception ex)
            {
                Log($"LoadSettingsIntoUi failed: {ex}");
                throw;
            }

            UpdateTabButtonsVisual();
            Log("UpdateTabButtonsVisual done");

            var clicker = ((App)Application.Current).AutoClicker;
            clicker.StateChanged += isClicking =>
            {
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
                Dispatcher.BeginInvoke(() =>
                {
                    if (isClicking)
                    {
                        TxtClickerStatus.Text = "АКТИВЕН (СПАМ КЛИКОВ)";
                        TxtClickerStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
                    }
                    else
                    {
                        SyncClickerState();
                    }
                });
            };

            clicker.ClicksChanged += (totalL, totalR, sessL, sessR) =>
            {
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
                Dispatcher.BeginInvoke(() => UpdateClicksDisplay(totalL, totalR, sessL, sessR));
            };
            UpdateClicksDisplay(clicker.TotalLmbClicks, clicker.TotalRmbClicks, clicker.SessionLmbClicks, clicker.SessionRmbClicks);

            var driver = ((App)Application.Current).MouseDriver;
            UpdateBatteryDisplay(driver.CurrentBattery, driver.IsCharging, driver.IsConnected, driver.IsWired);
            if (!driver.IsConnected)
            {
                driver.RefreshHardwareState();
            }

            KeyDown += MainWindow_KeyDown;
            PreviewMouseDown += MainWindow_PreviewMouseDown;
        }

        private void LoadSettingsIntoUi()
        {
            if (_settings.BatteryWarningThreshold1 < _settings.BatteryWarningThreshold2 + 5)
            {
                _settings.BatteryWarningThreshold1 = Math.Clamp(_settings.BatteryWarningThreshold2 + 5, 10, 40);
            }

            SliderThresh1.Value = _settings.BatteryWarningThreshold1;
            TxtThresh1Val.Text = $"{_settings.BatteryWarningThreshold1}%";
            SliderThresh2.Value = _settings.BatteryWarningThreshold2;
            TxtThresh2Val.Text = $"{_settings.BatteryWarningThreshold2}%";

            ChkSoundAlert.IsChecked = _settings.BatterySoundAlert;
            ChkToastAlert.IsChecked = _settings.BatteryNotificationAlert;
            ChkFullChargeAlert.IsChecked = _settings.BatteryNotifyFullCharge;
            ChkDpiAlert.IsChecked = _settings.DpiNotificationAlert;

            ChkClickerMaster.IsChecked = _settings.ClickerEnabled;
            SliderCps.Value = _settings.ClickerCps;
            TxtCpsVal.Text = $"{_settings.ClickerCps} CPS ({(int)(1000.0 / _settings.ClickerCps)} мс)";
            ChkHumanizer.IsChecked = _settings.ClickerHumanizer;
            TxtKeyName.Text = _settings.ClickerTriggerKeyName;

            if (_settings.ClickerMode == "Toggle")
                RadioModeToggle.IsChecked = true;
            else
                RadioModeHold.IsChecked = true;

            // Load Sensor & DPI Settings
            _selectedDpiStage = _settings.SensorActiveDpiStage;
            UpdateDpiStagesDisplay();



            ChkDebounceMaster.IsChecked = _settings.DebounceEnabled;
            SliderDebounce.Value = _settings.DebounceMs;
            TxtDebounceVal.Text = $"{_settings.DebounceMs} мс{(_settings.DebounceMs == 10 ? " (рекомендуется)" : "")}";

            ChkStartup.IsChecked = StartupManager.IsStartupEnabled();
            ChkMinimizeOnClose.IsChecked = _settings.MinimizeToTrayOnClose;

            if (_settings.Theme.Equals("Light", StringComparison.OrdinalIgnoreCase))
            {
                RadioThemeLight.IsChecked = true;
                TxtThemeIcon.Text = "☀️";
            }
            else
            {
                RadioThemeDark.IsChecked = true;
                TxtThemeIcon.Text = "🌙";
            }

            SyncClickerState();
        }

        private int _currentDisplayPercent = 0;
        private Brush? _currentBatteryBrush = null;
        private double _currentLifespanPct = 0;

        private void ProgTrackGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateBatteryBarVisual();
            UpdateLifespanBarVisual();
        }

        private void LifespanTrackGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateLifespanBarVisual();
        }

        private void UpdateClicksDisplay(long totalLmb, long totalRmb, long sessionLmb, long sessionRmb)
        {
            long total = totalLmb + totalRmb;
            long session = sessionLmb + sessionRmb;

            TxtTotalClicksVal.Text = $"{total:N0} кликов".Replace(',', ' ');
            double pct = (total / 80_000_000.0) * 100.0;
            TxtLifespanUsedVal.Text = $"{pct:F3}% ресурса (80 млн)";

            TxtSessionClicksVal.Text = $"{session:N0} кликов".Replace(',', ' ');
            TxtSessionBreakdownVal.Text = $"ЛКМ: {sessionLmb:N0} · ПКМ: {sessionRmb:N0}".Replace(',', ' ');

            _currentLifespanPct = pct;
            UpdateLifespanBarVisual();
        }

        private void UpdateLifespanBarVisual()
        {
            if (LifespanTrackGrid == null || LifespanBarFill == null) return;
            double trackWidth = LifespanTrackGrid.ActualWidth;
            if (trackWidth <= 0) return;

            double fillWidth = Math.Clamp(trackWidth * (_currentLifespanPct / 100.0), (_currentLifespanPct > 0 ? 3 : 0), trackWidth);
            LifespanBarFill.Width = fillWidth;
        }

        private void BtnResetSessionClicks_Click(object sender, RoutedEventArgs e)
        {
            ((App)Application.Current).AutoClicker?.ResetSessionClicks();
        }

        private void SetBatteryFill(int percent, Brush brush)
        {
            _currentDisplayPercent = percent;
            _currentBatteryBrush = brush;
            UpdateBatteryBarVisual();
            UpdateLifespanBarVisual();
        }

        private void UpdateBatteryBarVisual()
        {
            if (ProgTrackGrid == null || BatteryBarFill == null) return;
            double trackWidth = ProgTrackGrid.ActualWidth - 2;
            if (trackWidth <= 0) return;

            double fillWidth = Math.Clamp(trackWidth * (_currentDisplayPercent / 100.0), 0, trackWidth);
            BatteryBarFill.Width = fillWidth;
            if (_currentBatteryBrush != null)
            {
                BatteryBarFill.Background = _currentBatteryBrush;
            }
        }

        public void UpdateBatteryDisplay(int percentage, bool isCharging, bool isConnected, bool isWired)
        {
            if (!isConnected)
            {
                TxtBatteryPercent.Text = "--%";
                TxtBatteryStatusSmall.Text = "В РЕЖИМЕ СНА";
                var mutedBrush = (Brush)FindResource("TextMutedBrush");
                TxtBatteryStatusSmall.Foreground = mutedBrush;
                IconBadgeCharging.Visibility = Visibility.Collapsed;
                IconBadgeDot.Visibility = Visibility.Visible;
                IconBadgeDot.Fill = mutedBrush;

                TxtConnectionTitle.Text = "Мышь отключена или находится в режиме сна";
                TxtBatteryModeDesc.Text = "Пошевелите мышь или проверьте подключение";
                SetBatteryFill(0, mutedBrush);
                return;
            }

            if (percentage == MouseDriver.StaleBattery)
            {
                var muted = (Brush)FindResource("TextMutedBrush");
                TxtBatteryPercent.Text = "--%";
                TxtBatteryStatusSmall.Text = isWired ? "КАБЕЛЬ USB • НЕТ ДАННЫХ" : "НЕТ СВЕЖИХ ДАННЫХ";
                TxtBatteryStatusSmall.Foreground = muted;
                IconBadgeCharging.Visibility = isWired ? Visibility.Visible : Visibility.Collapsed;
                IconBadgeCharging.Fill = muted;
                IconBadgeDot.Visibility = isWired ? Visibility.Collapsed : Visibility.Visible;
                IconBadgeDot.Fill = muted;
                TxtConnectionTitle.Text = isWired ? "Мышь подключена (кабель USB)" : "Мышь подключена (2.4G Wireless)";
                TxtBatteryModeDesc.Text = isWired
                    ? "Питание по USB есть. Свежий процент заряда неизвестен."
                    : "Мышь давно не сообщала заряд. Ждём нового показания.";
                SetBatteryFill(0, muted);
                return;
            }

            if (percentage < 0)
            {
                TxtBatteryPercent.Text = "...%";
                if (isWired || isCharging)
                {
                    TxtBatteryStatusSmall.Text = "ЗАРЯДКА ПО КАБЕЛЮ";
                    var greenBrush = (Brush)FindResource("AccentColorBrush");
                    TxtBatteryStatusSmall.Foreground = greenBrush;
                    IconBadgeCharging.Visibility = Visibility.Visible;
                    IconBadgeCharging.Fill = greenBrush;
                    IconBadgeDot.Visibility = Visibility.Collapsed;

                    TxtConnectionTitle.Text = isWired ? "Мышь подключена (кабель USB)" : "Мышь подключена (2.4G Wireless)";
                    TxtBatteryModeDesc.Text = isWired
                        ? "Режим: Проводной • Определение уровня заряда..."
                        : "Режим: 2.4G / Зарядка • Определение уровня...";
                    SetBatteryFill(0, greenBrush);
                }
                else
                {
                    TxtConnectionTitle.Text = "Мышь подключена (2.4G Wireless)";
                    TxtBatteryModeDesc.Text = "Определение уровня заряда...";
                    IconBadgeCharging.Visibility = Visibility.Collapsed;
                    IconBadgeDot.Visibility = Visibility.Visible;
                    var greenBrush = (Brush)FindResource("AccentColorBrush");
                    TxtBatteryStatusSmall.Text = "РАБОТАЕТ (2.4G)";
                    TxtBatteryStatusSmall.Foreground = greenBrush;
                    IconBadgeDot.Fill = greenBrush;
                    SetBatteryFill(0, greenBrush);
                }
                return;
            }

            int displayPercent = Math.Clamp(percentage, 0, 100);
            TxtBatteryPercent.Text = $"{displayPercent}%";

            if (isWired || isCharging)
            {
                TxtBatteryStatusSmall.Text = displayPercent == 100 ? "ПОЛНОСТЬЮ ЗАРЯЖЕНА" : "ЗАРЯДКА ПО КАБЕЛЮ";
                var greenBrush = (Brush)FindResource("AccentColorBrush");
                TxtBatteryStatusSmall.Foreground = greenBrush;
                IconBadgeCharging.Visibility = Visibility.Visible;
                IconBadgeCharging.Fill = greenBrush;
                IconBadgeDot.Visibility = Visibility.Collapsed;

                TxtConnectionTitle.Text = isWired ? "Мышь подключена (кабель USB)" : "Мышь подключена (2.4G Wireless)";
                TxtBatteryModeDesc.Text = isWired
                    ? "Режим: Проводной • Питание по USB"
                    : "Режим: 2.4G • Зарядка по кабелю";
                SetBatteryFill(displayPercent, greenBrush);
            }
            else
            {
                int hours = (int)Math.Round((displayPercent / 100.0) * 45.0);
                string hoursStr = FormatHours(hours);

                TxtConnectionTitle.Text = "Мышь подключена (2.4G Wireless)";
                TxtBatteryModeDesc.Text = $"Осталось примерно ~{hoursStr} работы (при 1000 Гц)";
                IconBadgeCharging.Visibility = Visibility.Collapsed;
                IconBadgeDot.Visibility = Visibility.Visible;

                if (displayPercent > 25)
                {
                    TxtBatteryStatusSmall.Text = "РАБОТАЕТ (2.4G)";
                    var greenBrush = (Brush)FindResource("AccentColorBrush");
                    TxtBatteryStatusSmall.Foreground = greenBrush;
                    IconBadgeDot.Fill = greenBrush;
                    SetBatteryFill(displayPercent, greenBrush);
                }
                else if (displayPercent > 10)
                {
                    TxtBatteryStatusSmall.Text = "СРЕДНИЙ ЗАРЯД";
                    var amberBrush = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
                    amberBrush.Freeze();
                    TxtBatteryStatusSmall.Foreground = amberBrush;
                    IconBadgeDot.Fill = amberBrush;
                    SetBatteryFill(displayPercent, amberBrush);
                }
                else
                {
                    TxtBatteryStatusSmall.Text = "НИЗКИЙ ЗАРЯД!";
                    var redBrush = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
                    redBrush.Freeze();
                    TxtBatteryStatusSmall.Foreground = redBrush;
                    IconBadgeDot.Fill = redBrush;
                    SetBatteryFill(displayPercent, redBrush);
                }
            }
        }

        private static string FormatHours(int hours)
        {
            int rem100 = hours % 100;
            int rem10 = hours % 10;
            if (rem100 >= 11 && rem100 <= 19) return $"{hours} часов";
            if (rem10 == 1) return $"{hours} час";
            if (rem10 >= 2 && rem10 <= 4) return $"{hours} часа";
            return $"{hours} часов";
        }

        public void SyncClickerState()
        {
            ChkClickerMaster.IsChecked = _settings.ClickerEnabled;
            TxtClickerStatus.Text = _settings.ClickerEnabled ? "Готов к работе (зажмите клавишу + ЛКМ)" : "Отключен";
            TxtClickerStatus.Foreground = (Brush)FindResource(_settings.ClickerEnabled ? "AccentColorBrush" : "TextMutedBrush");
        }

        // Title Bar Dragging & Window Controls
        private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left)
                DragMove();
        }

        private void BtnMinimize_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            if (((App)Application.Current).IsExiting)
            {
                base.OnClosing(e);
                return;
            }

            if (_settings.MinimizeToTrayOnClose)
            {
                e.Cancel = true;
                Hide();
            }
            else
            {
                base.OnClosing(e);
                ((App)Application.Current).ExitApplication();
            }
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            if (_settings.MinimizeToTrayOnClose)
            {
                Hide();
            }
            else
            {
                ((App)Application.Current).ExitApplication();
            }
        }

        private void TabBtnBattery_Click(object sender, RoutedEventArgs e)
        {
            SwitchTab(PanelBattery, TabBtnBattery);
        }

        private void TabBtnSensor_Click(object sender, RoutedEventArgs e)
        {
            SwitchTab(PanelSensor, TabBtnSensor);
        }

        private void TabBtnClicker_Click(object sender, RoutedEventArgs e)
        {
            SwitchTab(PanelClicker, TabBtnClicker);
        }

        private void TabBtnSettings_Click(object sender, RoutedEventArgs e)
        {
            SwitchTab(PanelSettings, TabBtnSettings);
        }

        private void SwitchTab(FrameworkElement panelToShow, Button tabBtn)
        {
            _activeTabButton = tabBtn;

            PanelBattery.Visibility = Visibility.Collapsed;
            PanelSensor.Visibility = Visibility.Collapsed;
            PanelClicker.Visibility = Visibility.Collapsed;
            PanelSettings.Visibility = Visibility.Collapsed;

            panelToShow.Visibility = Visibility.Visible;
            UpdateTabButtonsVisual();
        }

        private void UpdateTabButtonsVisual()
        {
            void ApplyTabStyle(Button btn, bool isSelected)
            {
                if (isSelected)
                {
                    btn.SetResourceReference(BackgroundProperty, "TabSelectedBrush");
                    btn.SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
                    btn.SetResourceReference(BorderBrushProperty, "CardBorderBrush");
                }
                else
                {
                    btn.SetResourceReference(BackgroundProperty, "TabUnselectedBrush");
                    btn.SetResourceReference(ForegroundProperty, "TextSecondaryBrush");
                    btn.SetResourceReference(BorderBrushProperty, "TabUnselectedBrush");
                }
            }

            ApplyTabStyle(TabBtnBattery, _activeTabButton == TabBtnBattery);
            ApplyTabStyle(TabBtnSensor, _activeTabButton == TabBtnSensor);
            ApplyTabStyle(TabBtnClicker, _activeTabButton == TabBtnClicker);
            ApplyTabStyle(TabBtnSettings, _activeTabButton == TabBtnSettings);
        }

        // Settings change handlers
        private void SliderThresh1_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!IsLoaded || _isAdjustingThresh) return;
            int val = (int)SliderThresh1.Value;
            TxtThresh1Val.Text = $"{val}%";
            _settings.BatteryWarningThreshold1 = val;

            if (val <= SliderThresh2.Value + 5)
            {
                _isAdjustingThresh = true;
                try
                {
                    int newVal2 = Math.Max((int)SliderThresh2.Minimum, val - 5);
                    SliderThresh2.Value = newVal2;
                    TxtThresh2Val.Text = $"{newVal2}%";
                    _settings.BatteryWarningThreshold2 = newVal2;
                }
                finally
                {
                    _isAdjustingThresh = false;
                }
            }

            _settings.Save();
        }

        private void SliderThresh2_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!IsLoaded || _isAdjustingThresh) return;
            int val = (int)SliderThresh2.Value;
            TxtThresh2Val.Text = $"{val}%";
            _settings.BatteryWarningThreshold2 = val;

            if (val >= SliderThresh1.Value - 5)
            {
                _isAdjustingThresh = true;
                try
                {
                    int newVal1 = Math.Min((int)SliderThresh1.Maximum, val + 5);
                    SliderThresh1.Value = newVal1;
                    TxtThresh1Val.Text = $"{newVal1}%";
                    _settings.BatteryWarningThreshold1 = newVal1;
                }
                finally
                {
                    _isAdjustingThresh = false;
                }
            }

            _settings.Save();
        }

        private void SliderCps_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!IsLoaded) return;
            int cps = (int)SliderCps.Value;
            int interval = (int)(1000.0 / cps);
            TxtCpsVal.Text = $"{cps} CPS ({interval} мс)";
            _settings.ClickerCps = cps;
            _settings.Save();
        }

        private void SettingChanged(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;
            _settings.BatterySoundAlert = ChkSoundAlert.IsChecked == true;
            _settings.BatteryNotificationAlert = ChkToastAlert.IsChecked == true;
            _settings.BatteryNotifyFullCharge = ChkFullChargeAlert.IsChecked == true;
            _settings.DpiNotificationAlert = ChkDpiAlert.IsChecked == true;
            _settings.ClickerHumanizer = ChkHumanizer.IsChecked == true;
            _settings.MinimizeToTrayOnClose = ChkMinimizeOnClose.IsChecked == true;
            _settings.Save();
        }

        private void ChkClickerMaster_Changed(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;
            _settings.ClickerEnabled = ChkClickerMaster.IsChecked == true;
            _settings.Save();
            ((App)Application.Current).AutoClicker?.UpdateHookState();
            ((App)Application.Current).TrayManager?.UpdateClickerMenuState(_settings.ClickerEnabled);
            SyncClickerState();
        }

        private void RadioMode_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;
            _settings.ClickerMode = RadioModeToggle.IsChecked == true ? "Toggle" : "Hold";
            _settings.Save();
            ((App)Application.Current).AutoClicker?.UpdateHookState();
        }

        private void ChkDebounceMaster_Changed(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;
            _settings.DebounceEnabled = ChkDebounceMaster.IsChecked == true;
            _settings.Save();
            ((App)Application.Current).AutoClicker?.UpdateHookState();
        }

        private void SliderDebounce_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!IsLoaded) return;
            int val = (int)SliderDebounce.Value;
            TxtDebounceVal.Text = $"{val} мс{(val == 10 ? " (рекомендуется)" : "")}";
            _settings.DebounceMs = val;
            _settings.Save();
        }

        private void BtnThemeToggle_Click(object sender, RoutedEventArgs e)
        {
            bool isDark = _settings.Theme.Equals("Dark", StringComparison.OrdinalIgnoreCase);
            string newTheme = isDark ? "Light" : "Dark";
            SetTheme(newTheme);
        }

        private void RadioTheme_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;
            string newTheme = RadioThemeLight.IsChecked == true ? "Light" : "Dark";
            SetTheme(newTheme);
        }

        private void SetTheme(string theme)
        {
            _settings.Theme = theme;
            _settings.Save();
            ThemeManager.ApplyTheme(theme);

            bool isLight = theme.Equals("Light", StringComparison.OrdinalIgnoreCase);
            TxtThemeIcon.Text = isLight ? "☀️" : "🌙";
            RadioThemeLight.IsChecked = isLight;
            RadioThemeDark.IsChecked = !isLight;

            UpdateTabButtonsVisual();
            UpdateDpiStagesDisplay();
            var d = ((App)Application.Current).MouseDriver;
            if (d != null)
            {
                UpdateBatteryDisplay(d.CurrentBattery, d.IsCharging, d.IsConnected, d.IsWired);
            }
            UpdateBatteryBarVisual();
            UpdateLifespanBarVisual();
        }

        private void ChkStartup_Changed(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;
            bool enable = ChkStartup.IsChecked == true;
            StartupManager.SetStartup(enable);
            _settings.StartWithWindows = enable;
            _settings.Save();
        }

        private void BtnChangeKey_Click(object sender, RoutedEventArgs e)
        {
            if (_isCapturingKey)
            {
                _isCapturingKey = false;
                TxtKeyName.Text = _settings.ClickerTriggerKeyName;
            }
            else
            {
                _isCapturingKey = true;
                TxtKeyName.Text = "Нажмите клавишу...";
            }
        }

        private void MainWindow_KeyDown(object sender, KeyEventArgs e)
        {
            if (_isCapturingKey)
            {
                _isCapturingKey = false;
                Key key = (e.Key == Key.System ? e.SystemKey : e.Key);

                if (key == Key.Escape)
                {
                    TxtKeyName.Text = _settings.ClickerTriggerKeyName;
                    return;
                }

                if (key == Key.Delete || key == Key.Back)
                {
                    // Сброс триггера к заводской клавише по умолчанию
                    _settings.ClickerTriggerVk = 0xC0;
                    _settings.ClickerTriggerKeyName = "Ё ( ~ )";
                    _settings.Save();
                    ((App)Application.Current).AutoClicker?.UpdateHookState();
                    TxtKeyName.Text = _settings.ClickerTriggerKeyName;
                    e.Handled = true;
                    return;
                }

                int vk = KeyInterop.VirtualKeyFromKey(key);
                string keyText = key.ToString();

                if (vk == 0xA0 || vk == 0xA1 || vk == 0x10)
                {
                    vk = 0x10;
                    keyText = "Shift";
                }
                else if (vk == 0xA2 || vk == 0xA3 || vk == 0x11)
                {
                    vk = 0x11;
                    keyText = "Ctrl";
                }
                else if (vk == 0xA4 || vk == 0xA5 || vk == 0x12)
                {
                    vk = 0x12;
                    keyText = "Alt";
                }
                else if (vk == 0xC0) keyText = "Ё ( ~ )";
                else if (vk == 0x14) keyText = "Caps Lock";

                _settings.ClickerTriggerVk = vk;
                _settings.ClickerTriggerKeyName = keyText;
                _settings.Save();
                ((App)Application.Current).AutoClicker?.UpdateHookState();

                TxtKeyName.Text = keyText;
                e.Handled = true;
            }
        }

        private void MainWindow_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (_isCapturingKey)
            {
                if (e.ChangedButton == MouseButton.XButton1)
                {
                    _isCapturingKey = false;
                    _settings.ClickerTriggerVk = WinApi.VK_XBUTTON1;
                    _settings.ClickerTriggerKeyName = "Mouse 4 (Боковая 1)";
                    _settings.Save();
                    ((App)Application.Current).AutoClicker?.UpdateHookState();
                    TxtKeyName.Text = _settings.ClickerTriggerKeyName;
                    e.Handled = true;
                }
                else if (e.ChangedButton == MouseButton.XButton2)
                {
                    _isCapturingKey = false;
                    _settings.ClickerTriggerVk = WinApi.VK_XBUTTON2;
                    _settings.ClickerTriggerKeyName = "Mouse 5 (Боковая 2)";
                    _settings.Save();
                    ((App)Application.Current).AutoClicker?.UpdateHookState();
                    TxtKeyName.Text = _settings.ClickerTriggerKeyName;
                    e.Handled = true;
                }
                else if (e.ChangedButton == MouseButton.Middle)
                {
                    _isCapturingKey = false;
                    _settings.ClickerTriggerVk = WinApi.VK_MBUTTON;
                    _settings.ClickerTriggerKeyName = "Mouse 3 (Колёсико)";
                    _settings.Save();
                    ((App)Application.Current).AutoClicker?.UpdateHookState();
                    TxtKeyName.Text = _settings.ClickerTriggerKeyName;
                    e.Handled = true;
                }
                else if (e.ChangedButton == MouseButton.Right)
                {
                    // Правый клик при захвате — сброс клавиши к дефолту
                    _isCapturingKey = false;
                    _settings.ClickerTriggerVk = 0xC0;
                    _settings.ClickerTriggerKeyName = "Ё ( ~ )";
                    _settings.Save();
                    ((App)Application.Current).AutoClicker?.UpdateHookState();
                    TxtKeyName.Text = _settings.ClickerTriggerKeyName;
                    e.Handled = true;
                }
                else
                {
                    // Любой другой клик (ЛКМ) отменяет захват и восстанавливает текущую клавишу
                    _isCapturingKey = false;
                    TxtKeyName.Text = _settings.ClickerTriggerKeyName;
                }
            }
        }

        private void BtnTestClick_Click(object sender, RoutedEventArgs e)
        {
            _testClickCounter++;
            TxtTestClickCount.Text = _testClickCounter.ToString();
        }

        private void BtnResetTestClick_Click(object sender, RoutedEventArgs e)
        {
            _testClickCounter = 0;
            TxtTestClickCount.Text = "0";
        }

        #region Sensor & DPI Implementation

        private void UpdateDpiStagesDisplay()
        {
            var draft = _sensorEditor.Draft;
            TxtStageDpi1.Text = draft.SensorDpiStages[0].ToString();
            TxtStageDpi2.Text = draft.SensorDpiStages[1].ToString();
            TxtStageDpi3.Text = draft.SensorDpiStages[2].ToString();
            TxtStageDpi4.Text = draft.SensorDpiStages[3].ToString();
            TxtStageDpi5.Text = draft.SensorDpiStages[4].ToString();
            TxtStageDpi6.Text = draft.SensorDpiStages[5].ToString();

            try
            {
                if (draft.SensorDpiColors != null && draft.SensorDpiColors.Length == 6)
                {
                    DotStage1.Fill = (Brush)new BrushConverter().ConvertFromString(draft.SensorDpiColors[0])!;
                    DotStage2.Fill = (Brush)new BrushConverter().ConvertFromString(draft.SensorDpiColors[1])!;
                    DotStage3.Fill = (Brush)new BrushConverter().ConvertFromString(draft.SensorDpiColors[2])!;
                    DotStage4.Fill = (Brush)new BrushConverter().ConvertFromString(draft.SensorDpiColors[3])!;
                    DotStage5.Fill = (Brush)new BrushConverter().ConvertFromString(draft.SensorDpiColors[4])!;
                    DotStage6.Fill = (Brush)new BrushConverter().ConvertFromString(draft.SensorDpiColors[5])!;
                }
            }
            catch { }

            void HighlightCard(Border card, int stageNum)
            {
                bool isActive = _settings.SensorActiveDpiStage == stageNum;
                bool isSelected = _selectedDpiStage == stageNum;

                if (isActive)
                {
                    card.SetResourceReference(Border.BackgroundProperty, "HeaderBackgroundBrush");
                    card.SetResourceReference(Border.BorderBrushProperty, "AccentColorBrush");
                    card.BorderThickness = new Thickness(2);
                }
                else if (isSelected)
                {
                    card.SetResourceReference(Border.BackgroundProperty, "CardHoverBrush");
                    card.SetResourceReference(Border.BorderBrushProperty, "TextSecondaryBrush");
                    card.BorderThickness = new Thickness(1);
                }
                else
                {
                    card.SetResourceReference(Border.BackgroundProperty, "CardBackgroundBrush");
                    card.SetResourceReference(Border.BorderBrushProperty, "CardBorderBrush");
                    card.BorderThickness = new Thickness(1);
                }
            }

            HighlightCard(CardStage1, 1);
            HighlightCard(CardStage2, 2);
            HighlightCard(CardStage3, 3);
            HighlightCard(CardStage4, 4);
            HighlightCard(CardStage5, 5);
            HighlightCard(CardStage6, 6);

            int activeStage = Math.Clamp(_settings.SensorActiveDpiStage, 1, 6);
            int activeDpi = _settings.SensorDpiStages[activeStage - 1];
            TxtActiveDpiSummary.Text = $"Ступень {activeStage}: {activeDpi} DPI";

            int selStage = Math.Clamp(_selectedDpiStage, 1, 6);
            int currentVal = draft.SensorDpiStages[selStage - 1];
            TxtSelectedStageTitle.Text = $"Настройка ступени {selStage}:";
            TxtCurrentStageDpiVal.Text = $"{currentVal} DPI";

            _isUpdatingDpiUi = true;
            SliderDpi.Value = currentVal;
            _isUpdatingDpiUi = false;
        }

        public void UpdateActiveDpiStage(int stage)
        {
            if (stage < 1 || stage > 6) return;

            _settings.SensorActiveDpiStage = stage;
            if (!_hasSensorEdits) _selectedDpiStage = stage;
            UpdateDpiStagesDisplay();

            int activeDpi = (_settings.SensorDpiStages != null && stage <= _settings.SensorDpiStages.Length)
                ? _settings.SensorDpiStages[stage - 1]
                : 800;

            TxtSensorApplyStatus.Text = _hasSensorEdits
                ? $"Мышь: ступень {stage} ({activeDpi} DPI). Есть несохранённые изменения."
                : $"✓ С мышки переключен DPI: Ступень {stage} ({activeDpi} DPI)";
            TxtSensorApplyStatus.SetResourceReference(TextBlock.ForegroundProperty, "AccentColorBrush");
        }

        private void DpiStageCard_Click(object sender, MouseButtonEventArgs e)
        {
            if (sender is Border border && border.Tag != null && int.TryParse(border.Tag.ToString(), out int stage))
            {
                _selectedDpiStage = stage;
                _hasSensorEdits = true;
                UpdateDpiStagesDisplay();
                TxtSensorApplyStatus.Text = "Есть несохранённые изменения — нажмите «Применить в мышь»";
                TxtSensorApplyStatus.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            }
        }

        private void SliderDpi_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isUpdatingDpiUi || !IsLoaded) return;

            int dpi = (int)(Math.Round(SliderDpi.Value / 50.0) * 50);
            dpi = Math.Clamp(dpi, 100, 12000);

            int stageIdx = Math.Clamp(_selectedDpiStage - 1, 0, 5);
            _sensorEditor.Draft.SensorDpiStages[stageIdx] = dpi;
            _hasSensorEdits = true;
            TxtCurrentStageDpiVal.Text = $"{dpi} DPI";

            switch (_selectedDpiStage)
            {
                case 1: TxtStageDpi1.Text = dpi.ToString(); break;
                case 2: TxtStageDpi2.Text = dpi.ToString(); break;
                case 3: TxtStageDpi3.Text = dpi.ToString(); break;
                case 4: TxtStageDpi4.Text = dpi.ToString(); break;
                case 5: TxtStageDpi5.Text = dpi.ToString(); break;
                case 6: TxtStageDpi6.Text = dpi.ToString(); break;
            }

            TxtSensorApplyStatus.Text = "Есть несохранённые изменения — нажмите «Применить в мышь»";
            TxtSensorApplyStatus.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        }

        private void BtnDpiPreset_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag != null && int.TryParse(btn.Tag.ToString(), out int presetDpi))
            {
                SliderDpi.Value = presetDpi;
            }
        }

        private async void BtnApplySensor_Click(object sender, RoutedEventArgs e)
        {
            PanelSensor.IsEnabled = false;
            BtnApplySensor.IsEnabled = false;
            BtnResetSensorDefaults.IsEnabled = false;
            try
            {
                var app = (App)Application.Current;
                var applied = await _sensorEditor.ApplyAsync(_selectedDpiStage, app.MouseDriver.SendSensorConfiguration);
                if (applied != null)
                {
                    _hasSensorEdits = false;
                    _selectedDpiStage = applied.SensorActiveDpiStage;
                    UpdateDpiStagesDisplay();
                    int dpi = applied.SensorDpiStages[applied.SensorActiveDpiStage - 1];
                    app.TrayManager.UpdateDpiDisplay(applied.SensorActiveDpiStage, dpi);
                    TxtSensorApplyStatus.Text = $"✓ Ступень {applied.SensorActiveDpiStage} ({dpi} DPI) и профили успешно применены!";
                    TxtSensorApplyStatus.SetResourceReference(TextBlock.ForegroundProperty, "AccentColorBrush");
                }
                else
                {
                    TxtSensorApplyStatus.Text = "Не удалось полностью применить настройки. Проверьте подключение и повторите.";
                    TxtSensorApplyStatus.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                }
            }
            finally
            {
                PanelSensor.IsEnabled = true;
                BtnApplySensor.IsEnabled = true;
                BtnResetSensorDefaults.IsEnabled = true;
            }
        }

        private async void BtnResetSensorDefaults_Click(object sender, RoutedEventArgs e)
        {
            var res = MessageBox.Show(
                @"Выполнить полный заводской сброс мыши IO Nova SE?

Все 6 ступеней DPI (400..12000) и заводские цвета будут отправлены в микроконтроллер мыши.",
                "Заводской сброс мыши",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes) return;

            PanelSensor.IsEnabled = false;
            BtnApplySensor.IsEnabled = false;
            BtnResetSensorDefaults.IsEnabled = false;
            try
            {
                var app = (App)Application.Current;
                var applied = await _sensorEditor.ResetAsync(settings => app.MouseDriver.SendFactoryReset(settings));
                if (applied != null)
                {
                    _hasSensorEdits = false;
                    _selectedDpiStage = applied.SensorActiveDpiStage;
                    UpdateDpiStagesDisplay();
                    app.TrayManager.UpdateDpiDisplay(applied.SensorActiveDpiStage, applied.SensorDpiStages[applied.SensorActiveDpiStage - 1]);
                    TxtSensorApplyStatus.Text = "✓ Заводские настройки мыши (400–12000 DPI) успешно восстановлены!";
                    TxtSensorApplyStatus.SetResourceReference(TextBlock.ForegroundProperty, "AccentColorBrush");
                }
                else
                {
                    TxtSensorApplyStatus.Text = "Не удалось полностью сбросить настройки. Проверьте подключение и повторите.";
                    TxtSensorApplyStatus.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                }
            }
            finally
            {
                PanelSensor.IsEnabled = true;
                BtnApplySensor.IsEnabled = true;
                BtnResetSensorDefaults.IsEnabled = true;
            }
        }

        #endregion
    }
}
