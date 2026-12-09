using System;
using System.Threading.Tasks;
using MouseControl.Models;

namespace MouseControl.Services
{
    public sealed class SensorSettingsEditor
    {
        private readonly AppSettings _settings;
        private readonly Action _save;
        public AppSettings Draft { get; private set; }

        public SensorSettingsEditor(AppSettings settings) : this(settings, () => settings.Save()) { }

        internal SensorSettingsEditor(AppSettings settings, Action save)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _save = save ?? throw new ArgumentNullException(nameof(save));
            Draft = _settings.CreateSensorSnapshot();
        }

        public Task<AppSettings?> ApplyAsync(int stage, Func<AppSettings, bool> send)
        {
            var snapshot = Draft.CreateSensorSnapshot();
            snapshot.SensorActiveDpiStage = Math.Clamp(stage, 1, 6);
            return SendAndCommitAsync(snapshot, send);
        }

        public Task<AppSettings?> ResetAsync(Func<AppSettings, bool> send)
        {
            var defaults = new AppSettings { SensorActiveDpiStage = 1 };
            return SendAndCommitAsync(defaults, send);
        }

        private async Task<AppSettings?> SendAndCommitAsync(AppSettings snapshot, Func<AppSettings, bool> send)
        {
            bool applied;
            try { applied = await Task.Run(() => send(snapshot)); }
            catch { return null; }
            if (!applied) return null;

            _settings.SensorDpiStages = (int[])snapshot.SensorDpiStages.Clone();
            _settings.SensorDpiColors = (string[])snapshot.SensorDpiColors.Clone();
            _settings.SensorActiveDpiStage = snapshot.SensorActiveDpiStage;
            _settings.SensorPollingRate = snapshot.SensorPollingRate;
            _settings.SensorLod = snapshot.SensorLod;
            _settings.SensorKeyDebounceMs = snapshot.SensorKeyDebounceMs;
            _settings.SensorAngleSnapping = snapshot.SensorAngleSnapping;
            _settings.SensorRippleControl = snapshot.SensorRippleControl;
            _settings.SensorMotionSync = snapshot.SensorMotionSync;
            Draft = snapshot.CreateSensorSnapshot();
            _save();
            return snapshot;
        }
    }
}
