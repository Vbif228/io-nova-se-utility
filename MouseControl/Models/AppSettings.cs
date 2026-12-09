using System;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace MouseControl.Models
{
    /// <summary>
    /// User settings model with thread-safe atomic serialization to LocalApplicationData.
    /// Resilient against corrupted JSON files and concurrent write collisions.
    /// </summary>
    public class AppSettings
    {
        public string Theme { get; set; } = "Dark"; // "Dark" or "Light"
        public bool StartWithWindows { get; set; } = false;
        public bool MinimizeToTrayOnClose { get; set; } = true;

        // Auto Clicker
        public bool ClickerEnabled { get; set; } = true;
        public int ClickerCps { get; set; } = 25;
        public bool ClickerHumanizer { get; set; } = true;
        public string ClickerMode { get; set; } = "Hold"; // "Hold" or "Toggle"
        public int ClickerTriggerVk { get; set; } = 0xC0; // VK_OEM_3 = ~ / Ё
        public string ClickerTriggerKeyName { get; set; } = "Ё ( ~ )";
        public bool ClickerAudioFeedback { get; set; } = false;

        // Sensor & DPI Configuration (PixArt PAW3311 up to 12 000 DPI)
        public int SensorActiveDpiStage { get; set; } = 2; // 1 to 6 (default stage 2: 800 DPI)
        public int[] SensorDpiStages { get; set; } = new int[] { 400, 800, 1600, 3200, 6400, 12000 };
        public string[] SensorDpiColors { get; set; } = new string[] { "#FFFF00", "#FF0000", "#00FF00", "#0000FF", "#00FFFF", "#FF00FF" };
        public int SensorPollingRate { get; set; } = 1000; // 125, 250, 500, 1000 Hz
        public string SensorLod { get; set; } = "1mm"; // "1mm" or "2mm"
        public int SensorKeyDebounceMs { get; set; } = 4; // 2 to 20 ms hardware debounce
        public bool SensorAngleSnapping { get; set; } = false;
        public bool SensorRippleControl { get; set; } = false;
        public bool SensorMotionSync { get; set; } = true;

        // Debounce Filter (Anti-Double-Click)
        public bool DebounceEnabled { get; set; } = false;
        public int DebounceMs { get; set; } = 10; // 5 to 40 ms, 10 ms recommended for Huano switches

        // Switch Lifespan & Odometer (Huano 80M rating)
        public long TotalLmbClicks { get; set; } = 0;
        public long TotalRmbClicks { get; set; } = 0;

        // Battery & DPI Notifications
        public int BatteryWarningThreshold1 { get; set; } = 20;
        public int BatteryWarningThreshold2 { get; set; } = 10;
        public bool BatterySoundAlert { get; set; } = true;
        public bool BatteryNotificationAlert { get; set; } = true;
        public bool BatteryNotifyFullCharge { get; set; } = true;
        public bool DpiNotificationAlert { get; set; } = false;

        private static readonly object _fileLock = new();
        private static readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };

        private static readonly string SettingsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MouseControl"
        );
        private static readonly string SettingsPath = Path.Combine(SettingsDir, "settings.json");

        public AppSettings CreateSensorSnapshot()
        {
            return new AppSettings
            {
                SensorActiveDpiStage = SensorActiveDpiStage,
                SensorDpiStages = SensorDpiStages == null ? new AppSettings().SensorDpiStages : (int[])SensorDpiStages.Clone(),
                SensorDpiColors = SensorDpiColors == null ? new AppSettings().SensorDpiColors : (string[])SensorDpiColors.Clone(),
                SensorPollingRate = SensorPollingRate,
                SensorLod = SensorLod,
                SensorKeyDebounceMs = SensorKeyDebounceMs,
                SensorAngleSnapping = SensorAngleSnapping,
                SensorRippleControl = SensorRippleControl,
                SensorMotionSync = SensorMotionSync
            };
        }

        public static AppSettings Load()
        {
            lock (_fileLock)
            {
                try
                {
                    if (File.Exists(SettingsPath))
                    {
                        string json = File.ReadAllText(SettingsPath);
                        return FromJson(json);
                    }
                }
                catch
                {
                    // Fallback to fresh defaults if file is corrupt or unreadable
                }
                return new AppSettings();
            }
        }

        internal static AppSettings FromJson(string json)
        {
            var defaults = new AppSettings();
            var settings = JsonSerializer.Deserialize<AppSettings>(json, _jsonOptions) ?? defaults;
            settings.Theme = string.Equals(settings.Theme, "Light", StringComparison.OrdinalIgnoreCase) ? "Light" : "Dark";
            settings.ClickerMode = string.Equals(settings.ClickerMode, "Toggle", StringComparison.OrdinalIgnoreCase) ? "Toggle" : "Hold";
            settings.ClickerCps = Math.Clamp(settings.ClickerCps, 1, 60);
            if (settings.ClickerTriggerVk <= 0 || string.IsNullOrWhiteSpace(settings.ClickerTriggerKeyName))
            {
                settings.ClickerTriggerVk = defaults.ClickerTriggerVk;
                settings.ClickerTriggerKeyName = defaults.ClickerTriggerKeyName;
            }
            settings.DebounceMs = Math.Clamp(settings.DebounceMs, 5, 40);
            settings.BatteryWarningThreshold2 = Math.Clamp(settings.BatteryWarningThreshold2, 5, 20);
            settings.BatteryWarningThreshold1 = Math.Clamp(settings.BatteryWarningThreshold1,
                settings.BatteryWarningThreshold2 + 5, 40);
            if (settings.SensorDpiStages == null || settings.SensorDpiStages.Length != 6)
                settings.SensorDpiStages = defaults.SensorDpiStages;
            for (int i = 0; i < settings.SensorDpiStages.Length; i++)
                settings.SensorDpiStages[i] = Math.Clamp(settings.SensorDpiStages[i], 100, 12000);
            if (settings.SensorDpiColors == null || settings.SensorDpiColors.Length != 6)
                settings.SensorDpiColors = defaults.SensorDpiColors;
            for (int i = 0; i < settings.SensorDpiColors.Length; i++)
            {
                string? hex = settings.SensorDpiColors[i];
                if (hex?.StartsWith('#') == true) hex = hex[1..];
                settings.SensorDpiColors[i] = hex?.Length == 6 &&
                    int.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _)
                    ? $"#{hex}" : defaults.SensorDpiColors[i];
            }
            if (settings.SensorActiveDpiStage < 1 || settings.SensorActiveDpiStage > 6)
                settings.SensorActiveDpiStage = 2;
            if (settings.SensorPollingRate != 125 && settings.SensorPollingRate != 250 &&
                settings.SensorPollingRate != 500 && settings.SensorPollingRate != 1000)
                settings.SensorPollingRate = 1000;
            settings.SensorLod = settings.SensorLod == "2mm" ? "2mm" : "1mm";
            settings.SensorKeyDebounceMs = Math.Clamp(settings.SensorKeyDebounceMs, 2, 20);
            settings.TotalLmbClicks = Math.Max(0, settings.TotalLmbClicks);
            settings.TotalRmbClicks = Math.Max(0, settings.TotalRmbClicks);
            return settings;
        }

        public void Save()
        {
            lock (_fileLock)
            {
                try
                {
                    if (!Directory.Exists(SettingsDir))
                    {
                        Directory.CreateDirectory(SettingsDir);
                    }

                    string tempPath = SettingsPath + ".tmp";
                    string json = JsonSerializer.Serialize(this, _jsonOptions);
                    File.WriteAllText(tempPath, json);
                    File.Move(tempPath, SettingsPath, overwrite: true);
                }
                catch
                {
                    // Defensively handle concurrent file IO or disk full errors
                }
            }
        }
    }
}
