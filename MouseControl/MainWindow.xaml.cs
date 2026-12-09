using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MouseControl.Models;
using MouseControl.Native;
using MouseControl.Services;

namespace MouseControl
{
    public partial class MainWindow : Window
    {
        private readonly AppSettings _settings;
        private readonly SensorSettingsEditor _sensorEditor;
        private readonly DispatcherTimer _sliderSaveTimer;
        private bool _hasSensorEdits;
        private bool _sensorPartiallyApplied;
        private bool _isSyncingClickerUi;
        private bool _isUpdatingThemeUi;
        private bool _isUpdatingStartupUi;
        private bool _batteryThresholdsChanged;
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

            var app = (App)Application.Current;
            _settings = app.Settings;
            _sensorEditor = app.SensorEditor;
            _sliderSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _sliderSaveTimer.Tick += (_, _) => FlushPendingSettingsSave();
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

            var clicker = app.AutoClicker;
            clicker.StateChanged += _ =>
            {
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
                Dispatcher.BeginInvoke(SyncClickerState);
            };

            clicker.ClicksChanged += (totalL, totalR, sessL, sessR) =>
            {
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
                Dispatcher.BeginInvoke(() => UpdateClicksDisplay(totalL, totalR, sessL, sessR));
            };
            UpdateClicksDisplay(clicker.TotalLmbClicks, clicker.TotalRmbClicks, clicker.SessionLmbClicks, clicker.SessionRmbClicks);

            var driver = app.MouseDriver;
            UpdateBatteryDisplay(driver.CurrentBattery, driver.IsCharging, driver.IsConnected, driver.IsWired);
            if (!driver.IsConnected)
            {
                driver.RefreshHardwareState();
            }

            PreviewKeyDown += MainWindow_PreviewKeyDown;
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
            var dpiTicks = new DoubleCollection();
            for (int dpi = 100; dpi <= 12000; dpi += dpi < 10000 ? 50 : 100)
                dpiTicks.Add(dpi);
            dpiTicks.Freeze();
            SliderDpi.Ticks = dpiTicks;
            _selectedDpiStage = _settings.SensorActiveDpiStage;
            UpdateDpiStagesDisplay();



            ChkDebounceMaster.IsChecked = _settings.DebounceEnabled;
            SliderDebounce.Value = _settings.DebounceMs;
            TxtDebounceVal.Text = $"{_settings.DebounceMs} мс{(_settings.DebounceMs == 10 ? " (рекомендуется)" : "")}";

            _settings.StartWithWindows = StartupManager.IsStartupEnabled();
            ChkStartup.IsChecked = _settings.StartWithWindows;
            ChkMinimizeOnClose.IsChecked = _settings.MinimizeToTrayOnClose;

            bool isLight = _settings.Theme.Equals("Light", StringComparison.OrdinalIgnoreCase);
            RadioThemeLight.IsChecked = isLight;
            RadioThemeDark.IsChecked = !isLight;
            UpdateThemeToggleIcon(isLight);

            SyncClickerState();
        }

        private int _currentDisplayPercent = 0;
        private Brush? _currentBatteryBrush = null;
        private double _currentLifespanPct = 0;
        private bool _isMouseConnected = false;
        private bool _isMouseCharging = false;
        private bool _isMouseWired = false;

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
            double trackWidth = ProgTrackGrid.ActualWidth;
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
            _isMouseConnected = isConnected;
            _isMouseCharging = isCharging;
            _isMouseWired = isWired;

            if (!isConnected)
            {
                TxtBatteryPercent.Text = "--%";
                TxtBatteryStatusSmall.Text = "Сон / отключена";
                var mutedBrush = (Brush)FindResource("TextMutedBrush");
                TxtBatteryStatusSmall.Foreground = mutedBrush;
                IconBadgeCharging.Visibility = Visibility.Collapsed;
                IconBadgeDot.Visibility = Visibility.Visible;
                IconBadgeDot.Fill = mutedBrush;

                TxtConnectionTitle.Text = "Мышь отключена или в режиме сна";
                TxtBatteryModeDesc.Text = "Пошевелите мышь или проверьте подключение";
                SetBatteryFill(0, mutedBrush);
                UpdateRailBatteryStatus("Сон / отключена", mutedBrush);
                UpdateMouseSilhouetteLed();
                return;
            }

            if (percentage == MouseDriver.StaleBattery)
            {
                var muted = (Brush)FindResource("TextMutedBrush");
                TxtBatteryPercent.Text = "--%";
                TxtBatteryStatusSmall.Text = isWired ? "USB · нет данных" : "Нет свежих данных";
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
                UpdateRailBatteryStatus(isWired ? "USB · нет данных" : "Нет данных", muted);
                UpdateMouseSilhouetteLed();
                return;
            }

            if (percentage < 0)
            {
                TxtBatteryPercent.Text = "...%";
                var statusBrush = (Brush)FindResource("StatusOkBrush");
                if (isWired || isCharging)
                {
                    TxtBatteryStatusSmall.Text = "Зарядка по кабелю";
                    TxtBatteryStatusSmall.Foreground = statusBrush;
                    IconBadgeCharging.Visibility = Visibility.Visible;
                    IconBadgeCharging.Fill = statusBrush;
                    IconBadgeDot.Visibility = Visibility.Collapsed;

                    TxtConnectionTitle.Text = isWired ? "Мышь подключена (кабель USB)" : "Мышь подключена (2.4G Wireless)";
                    TxtBatteryModeDesc.Text = isWired
                        ? "Проводной режим · Определение уровня заряда..."
                        : "2.4G / Зарядка · Определение уровня заряда...";
                    SetBatteryFill(0, statusBrush);
                    UpdateRailBatteryStatus(isWired ? "USB · опрос..." : "Зарядка · опрос...", statusBrush);
                }
                else
                {
                    TxtConnectionTitle.Text = "Мышь подключена (2.4G Wireless)";
                    TxtBatteryModeDesc.Text = "Определение уровня заряда...";
                    IconBadgeCharging.Visibility = Visibility.Collapsed;
                    IconBadgeDot.Visibility = Visibility.Visible;
                    TxtBatteryStatusSmall.Text = "Активна (2.4G)";
                    TxtBatteryStatusSmall.Foreground = statusBrush;
                    IconBadgeDot.Fill = statusBrush;
                    SetBatteryFill(0, statusBrush);
                    UpdateRailBatteryStatus("2.4G · опрос...", statusBrush);
                }
                UpdateMouseSilhouetteLed();
                return;
            }

            int displayPercent = Math.Clamp(percentage, 0, 100);
            TxtBatteryPercent.Text = $"{displayPercent}%";

            if (isWired || isCharging)
            {
                TxtBatteryStatusSmall.Text = displayPercent == 100 ? "Заряжена" : "Зарядка";
                var okBrush = (Brush)FindResource("StatusOkBrush");
                TxtBatteryStatusSmall.Foreground = okBrush;
                IconBadgeCharging.Visibility = Visibility.Visible;
                IconBadgeCharging.Fill = okBrush;
                IconBadgeDot.Visibility = Visibility.Collapsed;

                TxtConnectionTitle.Text = isWired ? "Мышь подключена (кабель USB)" : "Мышь подключена (2.4G Wireless)";
                TxtBatteryModeDesc.Text = isWired
                    ? "Проводной режим · Питание по USB"
                    : "Беспроводной 2.4G · Зарядка по кабелю";
                SetBatteryFill(displayPercent, okBrush);
                UpdateRailBatteryStatus($"{displayPercent}% · {(isWired ? "USB" : "Зарядка")}", okBrush);
            }
            else
            {
                int hours = (int)Math.Round((displayPercent / 100.0) * 45.0);
                string hoursStr = FormatHours(hours);

                TxtConnectionTitle.Text = "Мышь подключена (2.4G Wireless)";
                TxtBatteryModeDesc.Text = $"Осталось около {hoursStr} работы (при 1000 Гц)";
                IconBadgeCharging.Visibility = Visibility.Collapsed;
                IconBadgeDot.Visibility = Visibility.Visible;

                if (displayPercent > _settings.BatteryWarningThreshold1)
                {
                    TxtBatteryStatusSmall.Text = "Активна (2.4G)";
                    var okBrush = (Brush)FindResource("StatusOkBrush");
                    TxtBatteryStatusSmall.Foreground = okBrush;
                    IconBadgeDot.Fill = okBrush;
                    SetBatteryFill(displayPercent, okBrush);
                    UpdateRailBatteryStatus($"{displayPercent}% · 2.4G", okBrush);
                }
                else if (displayPercent > _settings.BatteryWarningThreshold2)
                {
                    TxtBatteryStatusSmall.Text = "Средний заряд";
                    var warnBrush = (Brush)FindResource("StatusWarnBrush");
                    TxtBatteryStatusSmall.Foreground = warnBrush;
                    IconBadgeDot.Fill = warnBrush;
                    SetBatteryFill(displayPercent, warnBrush);
                    UpdateRailBatteryStatus($"{displayPercent}% · 2.4G", warnBrush);
                }
                else
                {
                    TxtBatteryStatusSmall.Text = "Низкий заряд";
                    var errBrush = (Brush)FindResource("StatusErrBrush");
                    TxtBatteryStatusSmall.Foreground = errBrush;
                    IconBadgeDot.Fill = errBrush;
                    SetBatteryFill(displayPercent, errBrush);
                    UpdateRailBatteryStatus($"{displayPercent}% · 2.4G", errBrush);
                }
            }

            UpdateMouseSilhouetteLed();
        }

        private void UpdateRailBatteryStatus(string label, Brush dotBrush)
        {
            if (TxtRailBattery != null) TxtRailBattery.Text = label;
            if (IconRailDot != null) IconRailDot.Fill = dotBrush;
        }

        private void UpdateMouseSilhouetteLed()
        {
            if (MouseSilhouetteLed == null) return;
            if (!_isMouseConnected)
            {
                MouseSilhouetteLed.Fill = (Brush)FindResource("TextMutedBrush");
                MouseSilhouetteLed.Opacity = 0.4;
                return;
            }

            MouseSilhouetteLed.Opacity = 1.0;
            if (_isMouseCharging || _isMouseWired)
            {
                MouseSilhouetteLed.Fill = (Brush)FindResource("StatusOkBrush");
                return;
            }

            int activeStage = Math.Clamp(_settings.SensorActiveDpiStage, 1, 6);
            MouseSilhouetteLed.Fill = CreateStageBrush(_settings, activeStage - 1);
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
            _isSyncingClickerUi = true;
            try { ChkClickerMaster.IsChecked = _settings.ClickerEnabled; }
            finally { _isSyncingClickerUi = false; }

            bool toggle = _settings.ClickerMode == "Toggle";
            TxtClickerTriggerHelp.Text = toggle
                ? "Нажмите триггер один раз и удерживайте ЛКМ. Esc выключает режим."
                : "Удерживайте триггер и ЛКМ одновременно.";
            TxtClickerTestHelp.Text = toggle
                ? "Включите режим триггером и удерживайте ЛКМ на кнопке."
                : "Удерживайте триггер и ЛКМ на кнопке.";

            bool clicking = _settings.ClickerEnabled && ((App)Application.Current).AutoClicker.IsClicking;
            TxtClickerStatus.Text = !_settings.ClickerEnabled ? "Отключён"
                : clicking ? "Кликает"
                : "Готов к работе";
            TxtClickerStatus.Foreground = (Brush)FindResource(
                clicking ? "StatusErrBrush" : (_settings.ClickerEnabled ? "StatusOkBrush" : "TextMutedBrush"));
        }

        private void ScheduleSettingsSave()
        {
            _sliderSaveTimer.Stop();
            _sliderSaveTimer.Start();
        }

        internal void StopPendingSettingsSave() => _sliderSaveTimer.Stop();

        private void FlushPendingSettingsSave()
        {
            if (!_sliderSaveTimer.IsEnabled) return;
            StopPendingSettingsSave();
            _settings.Save();
            if (_batteryThresholdsChanged)
            {
                _batteryThresholdsChanged = false;
                var app = (App)Application.Current;
                var driver = app.MouseDriver;
                int percentage = driver.CurrentBattery;
                bool charging = driver.IsCharging;
                bool connected = driver.IsConnected;
                bool wired = driver.IsWired;
                UpdateBatteryDisplay(percentage, charging, connected, wired);
                app.TrayManager.UpdateIcon(percentage, charging, connected, wired);
            }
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
                FlushPendingSettingsSave();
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
                FlushPendingSettingsSave();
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
            if (TxtPageTitle != null)
            {
                TxtPageTitle.Text = tabBtn == TabBtnBattery ? "Батарея и ресурс"
                    : tabBtn == TabBtnSensor ? "Сенсор и DPI"
                    : tabBtn == TabBtnClicker ? "Автокликер"
                    : "Настройки";
            }
            UpdateTabButtonsVisual();
        }

        private void UpdateTabButtonsVisual()
        {
            TabBtnBattery.Tag = _activeTabButton == TabBtnBattery ? "Active" : "Inactive";
            TabBtnSensor.Tag = _activeTabButton == TabBtnSensor ? "Active" : "Inactive";
            TabBtnClicker.Tag = _activeTabButton == TabBtnClicker ? "Active" : "Inactive";
            TabBtnSettings.Tag = _activeTabButton == TabBtnSettings ? "Active" : "Inactive";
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

            _batteryThresholdsChanged = true;
            ScheduleSettingsSave();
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

            _batteryThresholdsChanged = true;
            ScheduleSettingsSave();
        }

        private void SliderCps_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!IsLoaded) return;
            int cps = (int)SliderCps.Value;
            int interval = (int)(1000.0 / cps);
            TxtCpsVal.Text = $"{cps} CPS ({interval} мс)";
            _settings.ClickerCps = cps;
            ScheduleSettingsSave();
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
            if (!IsLoaded || _isSyncingClickerUi) return;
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
            SyncClickerState();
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
            ScheduleSettingsSave();
        }

        private void BtnThemeToggle_Click(object sender, RoutedEventArgs e)
        {
            bool isDark = _settings.Theme.Equals("Dark", StringComparison.OrdinalIgnoreCase);
            string newTheme = isDark ? "Light" : "Dark";
            SetTheme(newTheme);
        }

        private void RadioTheme_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded || _isUpdatingThemeUi) return;
            SetTheme(sender == RadioThemeLight ? "Light" : "Dark");
        }

        private void UpdateThemeToggleIcon(bool isLight)
        {
            IconThemeSun.Visibility = isLight ? Visibility.Visible : Visibility.Collapsed;
            IconThemeMoon.Visibility = isLight ? Visibility.Collapsed : Visibility.Visible;
        }

        private void SetTheme(string theme)
        {
            _settings.Theme = theme;
            _settings.Save();
            ThemeManager.ApplyTheme(theme);

            bool isLight = theme.Equals("Light", StringComparison.OrdinalIgnoreCase);
            UpdateThemeToggleIcon(isLight);
            _isUpdatingThemeUi = true;
            try
            {
                RadioThemeLight.IsChecked = isLight;
                RadioThemeDark.IsChecked = !isLight;
            }
            finally { _isUpdatingThemeUi = false; }

            UpdateTabButtonsVisual();
            UpdateDpiStagesDisplay();
            SyncClickerState();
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
            if (!IsLoaded || _isUpdatingStartupUi) return;
            bool enable = ChkStartup.IsChecked == true;
            if (!StartupManager.SetStartup(enable))
            {
                _isUpdatingStartupUi = true;
                try { ChkStartup.IsChecked = !enable; }
                finally { _isUpdatingStartupUi = false; }
                return;
            }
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

        private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (_isCapturingKey)
            {
                e.Handled = true;
                Key key = (e.Key == Key.System ? e.SystemKey : e.Key);
                int vk = KeyInterop.VirtualKeyFromKey(key);
                if (vk == 0) return;

                _isCapturingKey = false;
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
                    return;
                }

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
                    if (e.ChangedButton == MouseButton.Left && BtnChangeKey.IsMouseOver)
                        e.Handled = true;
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

            DotStage1.Fill = CreateStageBrush(draft, 0);
            DotStage2.Fill = CreateStageBrush(draft, 1);
            DotStage3.Fill = CreateStageBrush(draft, 2);
            DotStage4.Fill = CreateStageBrush(draft, 3);
            DotStage5.Fill = CreateStageBrush(draft, 4);
            DotStage6.Fill = CreateStageBrush(draft, 5);

            void HighlightCard(Button card, int stageNum)
            {
                bool isActive = _settings.SensorActiveDpiStage == stageNum;
                bool isSelected = _selectedDpiStage == stageNum;

                if (isActive)
                {
                    card.SetResourceReference(BackgroundProperty, "HeaderBackgroundBrush");
                    card.SetResourceReference(BorderBrushProperty, "AccentHighlightBrush");
                    card.BorderThickness = new Thickness(1.5);
                }
                else if (isSelected)
                {
                    card.SetResourceReference(BackgroundProperty, "CardHoverBrush");
                    card.SetResourceReference(BorderBrushProperty, "ControlBorderBrush");
                    card.BorderThickness = new Thickness(1.5);
                }
                else
                {
                    card.SetResourceReference(BackgroundProperty, "CardBackgroundBrush");
                    card.SetResourceReference(BorderBrushProperty, "CardBorderBrush");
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
            TxtActiveDpiSummary.Text = $"Ступень {activeStage} · {activeDpi} DPI";
            if (DotActiveSummary != null) DotActiveSummary.Fill = CreateStageBrush(_settings, activeStage - 1);
            if (TxtRailDpi != null) TxtRailDpi.Text = $"{activeDpi} DPI · Ступень {activeStage}";
            UpdateMouseSilhouetteLed();

            int selStage = Math.Clamp(_selectedDpiStage, 1, 6);
            int currentVal = draft.SensorDpiStages[selStage - 1];
            TxtSelectedStageTitle.Text = $"Настройка ступени {selStage}";
            TxtCurrentStageDpiVal.Text = $"{currentVal} DPI";

            _isUpdatingDpiUi = true;
            SliderDpi.Value = currentVal;
            _isUpdatingDpiUi = false;

            UpdatePresetChipsVisual(currentVal);
        }

        private void UpdatePresetChipsVisual(int currentDpi)
        {
            if (GridDpiPresets == null) return;
            var normalStyle = (Style)FindResource("DpiPresetChipStyle");
            var activeStyle = (Style)FindResource("DpiPresetChipActiveStyle");
            foreach (var child in GridDpiPresets.Children)
            {
                if (child is Button btn && btn.Tag != null && int.TryParse(btn.Tag.ToString(), out int presetDpi))
                {
                    btn.Style = presetDpi == currentDpi ? activeStyle : normalStyle;
                }
            }
        }

        private static Brush CreateStageBrush(AppSettings draft, int index)
        {
            var (red, green, blue) = MouseDriver.GetStageColorRgb(draft, index);
            var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
            brush.Freeze();
            return brush;
        }

        public void UpdateActiveDpiStage(int stage)
        {
            if (stage < 1 || stage > 6) return;

            if (!_hasSensorEdits) _selectedDpiStage = stage;
            UpdateDpiStagesDisplay();

            UpdateSensorDraftStatus($"Мышь переключила ступень на {stage} ({_settings.SensorDpiStages[stage - 1]} DPI).");
        }

        private void DpiStageCard_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement element && element.Tag != null && int.TryParse(element.Tag.ToString(), out int stage))
            {
                _selectedDpiStage = stage;
                UpdateDpiStagesDisplay();
                UpdateSensorDraftStatus();
            }
        }

        private void SliderDpi_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isUpdatingDpiUi || !IsLoaded) return;

            int step = SliderDpi.Value <= 10000 ? 50 : 100;
            int dpi = (int)Math.Round(SliderDpi.Value / step, MidpointRounding.AwayFromZero) * step;
            dpi = Math.Clamp(dpi, 100, 12000);

            int stageIdx = Math.Clamp(_selectedDpiStage - 1, 0, 5);
            _sensorEditor.Draft.SensorDpiStages[stageIdx] = dpi;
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

            UpdatePresetChipsVisual(dpi);
            UpdateSensorDraftStatus();
        }

        private void UpdateSensorDraftStatus(string? confirmedStatus = null)
        {
            _hasSensorEdits = _sensorEditor.HasEdits(_selectedDpiStage);
            if (_sensorPartiallyApplied)
                TxtSensorApplyStatus.Text = "Настройки применены частично. Повторите «Применить» или выполните сброс.";
            else if (_hasSensorEdits)
                TxtSensorApplyStatus.Text = "Есть несохранённые изменения. Нажмите «Применить в мышь».";
            else
                TxtSensorApplyStatus.Text = confirmedStatus ?? "Все изменения сохранены.";
            TxtSensorApplyStatus.SetResourceReference(TextBlock.ForegroundProperty,
                _sensorPartiallyApplied ? "StatusWarnBrush" : (_hasSensorEdits ? "TextSecondaryBrush" : "StatusOkBrush"));
        }

        private void BtnDpiPreset_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag != null && int.TryParse(btn.Tag.ToString(), out int presetDpi))
            {
                SliderDpi.Value = presetDpi;
            }
        }

        private async void BtnApplySensor_Click(object sender, RoutedEventArgs e) =>
            await ApplySensorSettingsAsync(reset: false);

        private async void BtnResetSensorDefaults_Click(object sender, RoutedEventArgs e)
        {
            var res = MessageBox.Show(
                @"Выполнить полный заводской сброс мыши IO Nova SE?

Все 6 ступеней DPI (400..12000) и заводские цвета будут отправлены в микроконтроллер мыши.",
                "Заводской сброс мыши",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes) return;

            await ApplySensorSettingsAsync(reset: true);
        }

        private async Task ApplySensorSettingsAsync(bool reset)
        {
            PanelSensor.IsEnabled = false;
            BtnApplySensor.IsEnabled = false;
            BtnResetSensorDefaults.IsEnabled = false;
            try
            {
                var app = (App)Application.Current;
                var result = reset
                    ? await _sensorEditor.ResetDetailedAsync(app.MouseDriver.SendFactoryResetDetailed)
                    : await _sensorEditor.ApplyDetailedAsync(_selectedDpiStage, app.MouseDriver.SendSensorConfigurationDetailed);
                if (app.IsExiting) return;

                if (result.AppliedSettings is { } applied)
                {
                    _sensorPartiallyApplied = false;
                    _selectedDpiStage = applied.SensorActiveDpiStage;
                    UpdateDpiStagesDisplay();
                    int dpi = applied.SensorDpiStages[_selectedDpiStage - 1];
                    app.TrayManager.UpdateDpiDisplay(_selectedDpiStage, dpi);
                    UpdateSensorDraftStatus(reset
                        ? "Заводские настройки мыши восстановлены."
                        : $"Настройки применены. Ступень {_selectedDpiStage} ({dpi} DPI).");
                }
                else if (result.Status == SensorApplyStatus.PartialFailure || _sensorPartiallyApplied)
                {
                    _sensorPartiallyApplied = true;
                    UpdateSensorDraftStatus();
                }
                else
                {
                    TxtSensorApplyStatus.Text = "Мышь не приняла настройки. Проверьте подключение и повторите.";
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
