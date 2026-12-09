using System;
using System.Linq;
using System.Threading.Tasks;
using MouseControl.Models;

namespace MouseControl.Services
{
    public readonly record struct SensorApplyResult(SensorApplyStatus Status, AppSettings? AppliedSettings);

    public sealed class SensorSettingsEditor
    {
        private readonly AppSettings _settings;
        private readonly Action _save;
        private readonly object _hardwareStageLock = new();
        private long _hardwareStageVersion;
        private long _publishedHardwareStageVersion;
        private int _hardwareStage;
        public AppSettings Draft { get; private set; }

        public SensorSettingsEditor(AppSettings settings) : this(settings, () => settings.Save()) { }

        internal SensorSettingsEditor(AppSettings settings, Action save)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _save = save ?? throw new ArgumentNullException(nameof(save));
            Draft = _settings.CreateSensorSnapshot();
        }

        public async Task<AppSettings?> ApplyAsync(int stage, Func<AppSettings, bool> send) =>
            (await ApplyDetailedAsync(stage, settings => send(settings)
                ? SensorApplyStatus.Succeeded : SensorApplyStatus.FailedBeforeWrite)).AppliedSettings;

        public async Task<AppSettings?> ResetAsync(Func<AppSettings, bool> send) =>
            (await ResetDetailedAsync(settings => send(settings)
                ? SensorApplyStatus.Succeeded : SensorApplyStatus.FailedBeforeWrite)).AppliedSettings;

        public Task<SensorApplyResult> ApplyDetailedAsync(int stage, Func<AppSettings, SensorApplyStatus> send)
        {
            var snapshot = Draft.CreateSensorSnapshot();
            snapshot.SensorActiveDpiStage = Math.Clamp(stage, 1, 6);
            return SendAndCommitAsync(snapshot, send);
        }

        public Task<SensorApplyResult> ResetDetailedAsync(Func<AppSettings, SensorApplyStatus> send)
        {
            var defaults = new AppSettings { SensorActiveDpiStage = 1 };
            return SendAndCommitAsync(defaults, send);
        }

        internal bool HasEdits(int selectedStage) =>
            selectedStage != _settings.SensorActiveDpiStage ||
            !Draft.SensorDpiStages.SequenceEqual(_settings.SensorDpiStages) ||
            !Draft.SensorDpiColors.SequenceEqual(_settings.SensorDpiColors) ||
            Draft.SensorPollingRate != _settings.SensorPollingRate ||
            Draft.SensorLod != _settings.SensorLod ||
            Draft.SensorKeyDebounceMs != _settings.SensorKeyDebounceMs ||
            Draft.SensorAngleSnapping != _settings.SensorAngleSnapping ||
            Draft.SensorRippleControl != _settings.SensorRippleControl ||
            Draft.SensorMotionSync != _settings.SensorMotionSync;

        internal long ObserveHardwareDpiStage(int stage)
        {
            lock (_hardwareStageLock)
            {
                _hardwareStage = stage;
                return ++_hardwareStageVersion;
            }
        }

        internal bool PublishHardwareDpiStage(long version)
        {
            lock (_hardwareStageLock)
            {
                if (version != _hardwareStageVersion || version <= _publishedHardwareStageVersion)
                    return false;

                _publishedHardwareStageVersion = version;
                _settings.SensorActiveDpiStage = _hardwareStage;
            }
            _save();
            return true;
        }

        private async Task<SensorApplyResult> SendAndCommitAsync(AppSettings snapshot,
            Func<AppSettings, SensorApplyStatus> send)
        {
            long stageVersion;
            lock (_hardwareStageLock) stageVersion = _hardwareStageVersion;

            SensorApplyStatus status;
            try { status = await Task.Run(() => send(snapshot)); }
            catch { status = SensorApplyStatus.FailedBeforeWrite; }
            if (status != SensorApplyStatus.Succeeded) return new SensorApplyResult(status, null);

            var applied = snapshot.CreateSensorSnapshot();
            lock (_hardwareStageLock)
            {
                if (stageVersion != _hardwareStageVersion)
                    applied.SensorActiveDpiStage = _hardwareStage;
                else
                    _publishedHardwareStageVersion = stageVersion;

                _settings.SensorActiveDpiStage = applied.SensorActiveDpiStage;
                _settings.SensorDpiStages = (int[])applied.SensorDpiStages.Clone();
                _settings.SensorDpiColors = (string[])applied.SensorDpiColors.Clone();
                _settings.SensorPollingRate = applied.SensorPollingRate;
                _settings.SensorLod = applied.SensorLod;
                _settings.SensorKeyDebounceMs = applied.SensorKeyDebounceMs;
                _settings.SensorAngleSnapping = applied.SensorAngleSnapping;
                _settings.SensorRippleControl = applied.SensorRippleControl;
                _settings.SensorMotionSync = applied.SensorMotionSync;
                Draft = applied.CreateSensorSnapshot();
            }
            _save();
            return new SensorApplyResult(status, applied);
        }
    }
}
