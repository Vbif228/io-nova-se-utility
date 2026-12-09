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
            _driver.BatteryUpdated += notifier.ProcessBatteryUpdate;
        }

        private void Report(int percent, int status = 0) =>
            _driver.WndProc(IntPtr.Zero, 0x4000, new IntPtr(0x4047), new IntPtr((percent << 8) | status));
        private void Sleep() => _driver.WndProc(IntPtr.Zero, 0x4000, IntPtr.Zero, IntPtr.Zero);
        public void Dispose() => _driver.Dispose();

        [Theory]
        [InlineData(15, ToolTipIcon.Warning)]
        [InlineData(8, ToolTipIcon.Error)]
        public void SuddenDrop_AlertsOnSecondLowReport(int percent, ToolTipIcon icon)
        {
            Report(90);
            Report(85);
            Report(percent);
            Assert.Equal(85, _driver.CurrentBattery);
            Assert.Empty(_alerts);
            Report(percent);
            Assert.Equal(percent, _driver.CurrentBattery);
            Assert.Equal(icon, Assert.Single(_alerts).Icon);
            Report(percent - 1);
            Sleep();
            Assert.Single(_alerts);
            Assert.Equal(1, _sounds);
        }

        [Fact]
        public void CustomThresholds_RearmWhenChargingHasRecoveredTheBattery()
        {
            _settings.BatteryWarningThreshold1 = 35;
            _settings.BatteryWarningThreshold2 = 15;
            Report(85);
            Report(35);
            Report(15);
            Report(10, status: 2);
            Report(10);
            Assert.Equal(2, _alerts.Count);
            Report(40, status: 2);
            Report(10);
            Report(10);
            Assert.Collection(_alerts, a => Assert.Equal(ToolTipIcon.Warning, a.Icon),
                a => Assert.Equal(ToolTipIcon.Error, a.Icon), a => Assert.Equal(ToolTipIcon.Error, a.Icon));
        }

        [Theory]
        [InlineData(8)]
        [InlineData(0)]
        public void SingleLowOutlier_DoesNotPublishOrAlert(int percent)
        {
            var displayed = new List<int>();
            _driver.BatteryUpdated += (p, _, _, _) => displayed.Add(p);
            Report(85);
            Report(percent);
            Report(85);
            Assert.Equal(85, Assert.Single(displayed));
            Assert.Empty(_alerts);
            Assert.Equal(0, _sounds);
        }

        [Theory]
        [InlineData(25, 15, ToolTipIcon.Warning)]
        [InlineData(15, 8, ToolTipIcon.Error)]
        [InlineData(12, 0, ToolTipIcon.Error)]
        [InlineData(-1, 8, ToolTipIcon.Error)]
        [InlineData(-1, 0, ToolTipIcon.Error)]
        public void GradualDropOrFirstReading_PublishesTheFirstLowPacket(int previous, int percent, ToolTipIcon icon)
        {
            if (previous >= 0) Report(previous);
            Report(percent);
            Assert.Equal(percent, _driver.CurrentBattery);
            Assert.Equal(icon, _alerts[_alerts.Count - 1].Icon);
            int alerts = _alerts.Count;
            Sleep();
            Assert.Equal(alerts, _alerts.Count);
            Assert.Equal(alerts, _sounds);
        }

        [Fact]
        public void WarningThreshold_DoesNotRearmUntilFivePointsAbove()
        {
            Report(20);
            Report(21);
            Report(20);
            Assert.Single(_alerts);
            Assert.Equal(1, _sounds);
            Report(25);
            Report(20);
            Assert.Equal(2, _alerts.Count);
        }

        [Fact]
        public void FreshEqualReportsExtendDeadline_AndStaleReadingIsSilent()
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
            Assert.Empty(_alerts);
            Assert.Equal(0, _sounds);
            Report(8);
            Assert.Equal(MouseDriver.StaleBattery, _driver.CurrentBattery);
            Report(8);
            Assert.Equal(8, _driver.CurrentBattery);
            Assert.Equal(ToolTipIcon.Error, Assert.Single(_alerts).Icon);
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
            Assert.Equal(-1, _driver.CurrentBattery);
            Assert.False(_driver.IsConnected);
            Assert.Empty(_alerts);
        }
    }
}
