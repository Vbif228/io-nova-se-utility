using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using MouseControl.Models;
using MouseControl.Native;
using MouseControl.Services;
using Xunit;

namespace MouseControl.Tests
{
    public class CableConnectionTests
    {
        private static void Report(MouseDriver driver, int percentage, int status = 2, uint message = 0x4000) =>
            driver.WndProc(IntPtr.Zero, message, new IntPtr(0x4047), new IntPtr((percentage << 8) | status));

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void CableTakesPriority_AndStartsWithUnknownPercentage(bool receiverPresent)
        {
            using var driver = new MouseDriver(() => 0, () => (true, receiverPresent));
            driver.RefreshHardwareState();
            Assert.True(driver.IsWired);
            Assert.True(driver.IsConnected);
            Assert.True(driver.IsCharging);
            Assert.Equal(-1, driver.CurrentBattery);
            Report(driver, 100, 3);
            Assert.Equal(100, driver.CurrentBattery);
        }

        [Fact]
        public void CableChargingUpdatesPercentage_AndNotifiesAtFullCharge()
        {
            using var driver = new MouseDriver(() => 0, () => (true, true));
            var alerts = new List<(string title, ToolTipIcon icon)>();
            var manager = new NotificationManager(new AppSettings(), (title, _, icon) => alerts.Add((title, icon)), () => { });
            driver.BatteryUpdated += (p, c, online, _) => manager.ProcessBatteryUpdate(p, c, online);
            driver.RefreshHardwareState();
            Report(driver, 0);
            Report(driver, 20);
            Assert.Empty(alerts);
            Report(driver, 100, 3);
            Report(driver, 100, 3);
            Assert.Equal("Батарея полностью заряжена", Assert.Single(alerts).title);
        }

        [Fact]
        public void StaleCableZeroBecomesUnknown_WhileUsbPowerRemainsConnected()
        {
            long minutes = 0;
            using var driver = new MouseDriver(() => minutes * 60_000, () => (true, true));
            var alerts = new List<string>();
            var manager = new NotificationManager(new AppSettings(), (title, _, _) => alerts.Add(title), () => { });
            driver.BatteryUpdated += (p, c, online, _) => manager.ProcessBatteryUpdate(p, c, online);
            driver.RefreshHardwareState();
            Report(driver, 0);
            minutes = 30;
            driver.CheckBatteryFreshness();
            driver.CheckBatteryFreshness();
            Assert.Equal(MouseDriver.StaleBattery, driver.CurrentBattery);
            Assert.True(driver.IsWired);
            Assert.True(driver.IsConnected);
            Assert.True(driver.IsCharging);
            Assert.Equal("Нет свежих данных о заряде", Assert.Single(alerts));
            Report(driver, 100, 3);
            Assert.Equal(100, driver.CurrentBattery);
            Assert.Equal(2, alerts.Count);
        }

        [Fact]
        public void UsbAndReceiverTransitions_DiscardReadingsFromPreviousConnection()
        {
            var devices = (wired: false, wireless: true);
            using var driver = new MouseDriver(() => 0, () => devices);
            driver.RefreshHardwareState();
            Report(driver, 0, 0);
            devices = (true, true);
            driver.RefreshHardwareState();
            Assert.True(driver.IsWired);
            Assert.Equal(-1, driver.CurrentBattery);
            Report(driver, 100, 3);
            devices = (false, true);
            driver.RefreshHardwareState();
            Assert.False(driver.IsWired);
            Assert.False(driver.IsCharging);
            Assert.Equal(-1, driver.CurrentBattery);
            Report(driver, 95, 0);
            Assert.Equal(95, driver.CurrentBattery);
            devices = (false, false);
            driver.RefreshHardwareState();
            Assert.False(driver.IsConnected);
        }

        [Fact]
        public void FullChargePacketOverReceiver_PreservesWirelessConnection()
        {
            using var driver = new MouseDriver(() => 0, () => (false, true));
            int fullAlerts = 0;
            var manager = new NotificationManager(new AppSettings(), (_, _, _) => fullAlerts++, () => { });
            driver.BatteryUpdated += (p, c, online, _) => manager.ProcessBatteryUpdate(p, c, online);
            driver.RefreshHardwareState();
            Report(driver, 100, 3);
            Assert.False(driver.IsWired);
            Assert.True(driver.IsCharging);
            Assert.Equal(1, fullAlerts);
        }

        [Fact]
        public void OldMonitorPacket_IsIgnoredAfterCableSwitch()
        {
            var devices = (wired: false, wireless: true);
            using var driver = new MouseDriver(() => 0, () => devices);
            driver.RefreshHardwareState();
            Report(driver, 0, 0);
            devices = (true, true);
            driver.RefreshHardwareState();
            var stub = new MonitorStub();
            var field = typeof(MouseDriver).GetField("_hWnd", BindingFlags.NonPublic | BindingFlags.Instance)!;
            stub.Bind(driver);
            field.SetValue(driver, new IntPtr(123));
            try
            {
                driver.WndProc(IntPtr.Zero, 0x4002, new IntPtr(0x1D57), new IntPtr(0x2015));
                Assert.NotEqual((uint)0x4000, stub.Message);
                Report(driver, 0, 0, message: 0x4000);
                Assert.Equal(-1, driver.CurrentBattery);
                Report(driver, 100, 3, message: stub.Message);
                Assert.Equal(100, driver.CurrentBattery);
            }
            finally { field.SetValue(driver, IntPtr.Zero); }
        }

        private sealed class MonitorStub
        {
            public uint Message;
            public void Bind(MouseDriver driver)
            {
                var field = typeof(MouseDriver).GetField("_openMonitor", BindingFlags.NonPublic | BindingFlags.Instance)!;
                field.SetValue(driver, Delegate.CreateDelegate(field.FieldType, this, GetType().GetMethod(nameof(Open))!));
            }
            public int Open(IntPtr window, uint deviceMessage, uint buttonMessage)
            {
                Message = deviceMessage;
                return 1;
            }
        }

        [Fact]
        public void OemMonitor_CanRestartRepeatedlyWithoutLosingItsWindow()
        {
            using var driver = new MouseDriver(() => Environment.TickCount64, () => (false, false));
            Assert.True(driver.Initialize());
            var flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var module = (IntPtr)typeof(MouseDriver).GetField("_hDll", flags)!.GetValue(driver)!;
            Assert.True(SpinWait.SpinUntil(() => FindMonitorThread(module) != 0, 5000));
            for (int i = 0; i < 3; i++)
            {
                uint oldThread = FindMonitorThread(module);
                var window = (IntPtr)typeof(MouseDriver).GetField("_hWnd", flags)!.GetValue(driver)!;
                Assert.True(WinApi.PostMessage(window, 0x4002, new IntPtr(0x1D57), new IntPtr(0xFA60)));
                Assert.True(SpinWait.SpinUntil(() =>
                {
                    uint thread = FindMonitorThread(module);
                    return thread != 0 && thread != oldThread;
                }, 5000), $"OEM monitor failed to restart on attempt {i + 1}");
            }
        }

        private static uint FindMonitorThread(IntPtr module)
        {
            uint result = 0;
            WinApi.EnumWindows((window, _) =>
            {
                uint thread = WinApi.GetWindowThreadProcessId(window, out uint process);
                if (process == Environment.ProcessId &&
                    WinApi.GetClassModule(window, -16) == unchecked((uint)module.ToInt32()))
                {
                    result = thread;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return result;
        }
    }
}
