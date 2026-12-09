using System;
using System.Collections.Generic;
using System.Windows.Forms;
using MouseControl.Models;
using MouseControl.Native;
using MouseControl.Services;
using Xunit;

namespace MouseControl.Tests
{
    public class BatteryDischargeTests : IDisposable
    {
        private long _minutes;
        private readonly MouseDriver _driver;
        private readonly AppSettings _settings = new();
        private readonly List<(string Title, ToolTipIcon Icon)> _alerts = new();
        private int _sounds;

        public BatteryDischargeTests()
        {
            _driver = new MouseDriver(() => _minutes * 60_000);
            var notifier = new NotificationManager(_settings, (title, _, icon) => _alerts.Add((title, icon)),
                () => _sounds++);
            _driver.BatteryUpdated += (p, c, online, _) => notifier.ProcessBatteryUpdate(p, c, online);
        }

        private void Report(int percent, int status = 0) =>
            _driver.WndProc(IntPtr.Zero, 0x4000, new IntPtr(0x4047), new IntPtr((percent << 8) | status));
        private void Sleep() => _driver.WndProc(IntPtr.Zero, 0x4000, IntPtr.Zero, IntPtr.Zero);
        public void Dispose() => _driver.Dispose();

        [Theory]
        [InlineData(15, ToolTipIcon.Warning)]
        [InlineData(8, ToolTipIcon.Error)]
        public void SuddenDrop_AlertsOnFirstLowReport(int percent, ToolTipIcon icon)
        {
            Report(90);
            Report(85);
            Report(percent);
            Assert.Equal(icon, Assert.Single(_alerts).Icon);
            Report(percent);
            Report(percent - 1);
            Sleep();
            Assert.Single(_alerts);
            Assert.Equal(1, _sounds);
        }

        [Fact]
        public void CustomThresholds_RearmAfterCharging()
        {
            _settings.BatteryWarningThreshold1 = 35;
            _settings.BatteryWarningThreshold2 = 15;
            Report(85);
            Report(35);
            Report(15);
            Report(10, status: 2);
            Report(10);
            Assert.Collection(_alerts, a => Assert.Equal(ToolTipIcon.Warning, a.Icon),
                a => Assert.Equal(ToolTipIcon.Error, a.Icon), a => Assert.Equal(ToolTipIcon.Error, a.Icon));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Zero_WarnsOnce_EvenWhenMouseTurnsOffImmediately(bool sleep)
        {
            Report(85);
            Report(0);
            Report(0);
            if (sleep) Sleep();
            Assert.Equal(1, _sounds);
            Assert.Single(_alerts);
        }

        [Fact]
        public void FreshEqualReportsExtendDeadline_AndLowReportAfterSilenceAlerts()
        {
            Report(85);
            _minutes = 25;
            Report(85);
            _minutes = 54;
            _driver.CheckBatteryFreshness();
            Assert.Equal(85, _driver.CurrentBattery);
            Assert.Empty(_alerts);
            _minutes = 55;
            _driver.CheckBatteryFreshness();
            _driver.CheckBatteryFreshness();
            Assert.Equal(MouseDriver.StaleBattery, _driver.CurrentBattery);
            Assert.Equal("Нет свежих данных о заряде", Assert.Single(_alerts).Title);
            Report(8);
            Assert.Equal(8, _driver.CurrentBattery);
            Assert.Equal(2, _alerts.Count);
            Assert.Equal(ToolTipIcon.Error, _alerts[1].Icon);
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public void DeliveryRespectsSelectedChannels(bool sound, bool balloon)
        {
            _settings.BatterySoundAlert = sound;
            _settings.BatteryNotificationAlert = balloon;
            Report(85);
            Report(9);
            Assert.Equal(sound ? 1 : 0, _sounds);
            Assert.Equal(balloon ? 1 : 0, _alerts.Count);
        }

        [Fact]
        public void SleepingMouseDoesNotGenerateStaleReadingWarning()
        {
            Report(85);
            Sleep();
            _minutes = 60;
            _driver.CheckBatteryFreshness();
            Assert.Empty(_alerts);
        }
    }
}
