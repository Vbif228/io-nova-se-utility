using System;
using System.Media;
using System.Windows.Forms;
using MouseControl.Models;
using MouseControl.Native;

namespace MouseControl.Services
{
    /// <summary>
    /// Handles user notifications for battery thresholds and charging status.
    /// Defensively handles audio playback and Windows Shell balloon tip limitations.
    /// </summary>
    public class NotificationManager
    {
        private readonly AppSettings _settings;
        private NotifyIcon? _notifyIcon;

        private bool _warnedThreshold1 = false;
        private bool _warnedThreshold2 = false;
        private bool _warnedFullCharge = false;
        private bool _warnedStale;
        private readonly Action<string, string, ToolTipIcon> _showAlert;
        private readonly Action _playSound;

        public NotificationManager(AppSettings settings)
            : this(settings, null, () => SystemSounds.Exclamation.Play())
        {
        }

        internal NotificationManager(AppSettings settings, Action<string, string, ToolTipIcon>? showAlert,
            Action playSound)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _showAlert = showAlert ?? ShowNotification;
            _playSound = playSound;
        }

        public void SetNotifyIcon(NotifyIcon notifyIcon)
        {
            _notifyIcon = notifyIcon;
        }

        public void ProcessDpiUpdate(int stage, int dpi)
        {
            if (_settings.DpiNotificationAlert)
            {
                ShowNotification(
                    "DPI переключен",
                    $"Ступень {stage}: {dpi} DPI",
                    ToolTipIcon.Info
                );
            }
        }

        public void ProcessBatteryUpdate(int percentage, bool isCharging, bool isConnected)
        {
            if (isConnected && percentage == MouseDriver.StaleBattery)
            {
                if (!_warnedStale)
                {
                    _warnedStale = true;
                    TriggerBatteryAlert("Нет свежих данных о заряде", "Мышь давно не сообщала уровень заряда. Остаток заряда неизвестен.", ToolTipIcon.Warning);
                }
                return;
            }
            _warnedStale = false;
            if (!isConnected)
            {
                _warnedFullCharge = false;
                return;
            }

            if (isCharging)
            {
                // Reset low warnings when connected to cable
                _warnedThreshold1 = false;
                _warnedThreshold2 = false;

                if (percentage != 100)
                {
                    _warnedFullCharge = false;
                }

                if (percentage == 100 && !_warnedFullCharge)
                {
                    _warnedFullCharge = true;
                    if (_settings.BatteryNotifyFullCharge)
                    {
                        _showAlert(
                            "Батарея полностью заряжена",
                            "Мышь заряжена на 100%. Можно отключить кабель зарядки.",
                            ToolTipIcon.Info
                        );
                    }
                }
            }
            else
            {
                if (percentage < 0 || percentage > 100) return;
                ProcessDischarge(percentage);
            }
        }

        private void ProcessDischarge(int percentage)
        {
            _warnedFullCharge = false;
            // Threshold 2 (Critical, e.g. <= 10%)
            if (percentage <= _settings.BatteryWarningThreshold2)
            {
                if (!_warnedThreshold2)
                {
                    _warnedThreshold2 = true;
                    _warnedThreshold1 = true; // also mark threshold 1 as triggered

                    TriggerBatteryAlert(
                        "Критический разряд мышки!",
                        $"Осталось всего {percentage}%! Мышь скоро отключится, срочно подключите кабель.",
                        ToolTipIcon.Error
                    );
                }
            }
            // Threshold 1 (Warning, e.g. <= 20%)
            else if (percentage <= _settings.BatteryWarningThreshold1)
            {
                if (!_warnedThreshold1)
                {
                    _warnedThreshold1 = true;

                    TriggerBatteryAlert(
                        "Низкий заряд батареи мышки",
                        $"Осталось {percentage}%. Рекомендуется подключить кабель для зарядки.",
                        ToolTipIcon.Warning
                    );
                }
            }
            else
            {
                // Battery is healthy above thresholds
                _warnedThreshold1 = false;
                _warnedThreshold2 = false;
            }
        }

        private void TriggerBatteryAlert(string title, string text, ToolTipIcon icon)
        {
            if (_settings.BatterySoundAlert)
            {
                try
                {
                    _playSound();
                }
                catch
                {
                    // Audio service or sound playback failure ignored safely
                }
            }

            if (_settings.BatteryNotificationAlert)
            {
                _showAlert(title, text, icon);
            }
        }

        public void ShowNotification(string title, string text, ToolTipIcon icon = ToolTipIcon.Info)
        {
            try
            {
                if (_notifyIcon != null && _notifyIcon.Visible)
                {
                    string safeTitle = string.IsNullOrWhiteSpace(title) ? "Mouse Control" : title;
                    string safeText = text ?? string.Empty;

                    // Shell balloon tip limits
                    if (safeTitle.Length > 63) safeTitle = safeTitle.Substring(0, 63);
                    if (safeText.Length > 255) safeText = safeText.Substring(0, 255);

                    _notifyIcon.ShowBalloonTip(4000, safeTitle, safeText, icon);
                }
            }
            catch
            {
                // System notification / balloon tip service failure ignored safely
            }
        }
    }
}
