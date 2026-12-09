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
        private const uint DeviceChangeMessage = 0x0219;
        private const uint ReopenMonitorMessage = 0x4002;

        private static void Report(MouseDriver driver, int percentage, int status = 2, uint? message = null) =>
            driver.WndProc(IntPtr.Zero, message ?? MonitorMessage(driver),
                new IntPtr(0x4047), new IntPtr((percentage << 8) | status));

        private static uint MonitorMessage(MouseDriver driver) => (uint)DriverField("_monitorMessage").GetValue(driver)!;
        private static IntPtr MonitorWindow(MouseDriver driver) => (IntPtr)DriverField("_hWnd").GetValue(driver)!;
        private static FieldInfo DriverField(string name) =>
            typeof(MouseDriver).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!;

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
            driver.BatteryUpdated += manager.ProcessBatteryUpdate;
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
            driver.BatteryUpdated += manager.ProcessBatteryUpdate;
            driver.RefreshHardwareState();
            Report(driver, 0);
            minutes = 30;
            driver.CheckBatteryFreshness();
            driver.CheckBatteryFreshness();
            Assert.Equal(MouseDriver.StaleBattery, driver.CurrentBattery);
            Assert.True(driver.IsWired);
            Assert.True(driver.IsConnected);
            Assert.True(driver.IsCharging);
            Assert.Empty(alerts);
            Report(driver, 100, 3);
            Assert.Equal(100, driver.CurrentBattery);
            Assert.Equal("Батарея полностью заряжена", Assert.Single(alerts));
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
            driver.BatteryUpdated += manager.ProcessBatteryUpdate;
            driver.RefreshHardwareState();
            Report(driver, 100, 3);
            Assert.False(driver.IsWired);
            Assert.True(driver.IsCharging);
            Assert.Equal(1, fullAlerts);
        }

        [Fact]
        public void ReceiverWithoutBatteryReports_StaysInWaitingState()
        {
            long now = 0;
            using var driver = new MouseDriver(() => now, () => (false, true));
            driver.RefreshHardwareState();
            now += 60 * 60 * 1000;
            driver.CheckBatteryFreshness();
            Assert.True(driver.IsConnected);
            Assert.Equal(-1, driver.CurrentBattery);

            driver.WndProc(IntPtr.Zero, MonitorMessage(driver), (IntPtr)0x1047, (IntPtr)3);
            now += 60 * 60 * 1000;
            driver.CheckBatteryFreshness();
            Assert.Equal(-1, driver.CurrentBattery);

            Report(driver, 60, 0);
            now += 30 * 60 * 1000;
            driver.CheckBatteryFreshness();
            Assert.Equal(MouseDriver.StaleBattery, driver.CurrentBattery);
        }

        [Fact]
        public void OldWirelessFullPacket_IsIgnoredBeforeMonitorReopensForCable()
        {
            bool usb = false;
            using var driver = new MouseDriver(() => 0, () => (usb, true));
            var alerts = new List<string>();
            var manager = new NotificationManager(new AppSettings(), (title, _, _) => alerts.Add(title), () => { });
            driver.BatteryUpdated += manager.ProcessBatteryUpdate;
            driver.RefreshHardwareState();

            var monitor = new MonitorStub();
            monitor.StartPump(driver);
            Assert.True(SpinWait.SpinUntil(() => monitor.OpenCount == 1, 5000));
            uint oldMessage = monitor.Message;
            Report(driver, 85, 0);
            int openCountWhenOldPacketArrives = 0;
            int batteryAfterOldPacket = 0;
            driver.BatteryUpdated += (p, _, _, wired) =>
            {
                if (!wired || p != -1) return;
                openCountWhenOldPacketArrives = monitor.OpenCount;
                Report(driver, 100, status: 0, message: oldMessage);
                batteryAfterOldPacket = driver.CurrentBattery;
            };

            usb = true;
            driver.RefreshHardwareState();
            Assert.Equal(1, openCountWhenOldPacketArrives);
            Assert.Equal(-1, batteryAfterOldPacket);
            Assert.Empty(alerts);
            Assert.True(SpinWait.SpinUntil(() => monitor.OpenCount == 2, 5000));
            Assert.NotEqual(oldMessage, monitor.Message);
            Report(driver, 100, 0, monitor.Message);
            Assert.Equal("Батарея полностью заряжена", Assert.Single(alerts));
        }

        [Theory]
        [InlineData(WinApi.PBT_APMRESUMEAUTOMATIC)]
        [InlineData(WinApi.PBT_APMRESUMESUSPEND)]
        [InlineData(WinApi.PBT_APMRESUMECRITICAL)]
        public void WindowsResume_RefreshesAgeAndReopensSameMonitor(int resumeEvent)
        {
            long now = 0;
            using var driver = new MouseDriver(() => Interlocked.Read(ref now), () => (false, true));
            driver.RefreshHardwareState();
            var monitor = new MonitorStub();
            monitor.StartPump(driver);
            Assert.True(SpinWait.SpinUntil(() => monitor.OpenCount == 1, 5000));
            uint originalMessage = monitor.Message;

            Report(driver, 65);
            PowerEvent(driver, WinApi.PBT_APMSUSPEND);
            Interlocked.Exchange(ref now, 8 * 60 * 60 * 1000);
            driver.CheckBatteryFreshness();
            Assert.Equal(65, driver.CurrentBattery);
            PowerEvent(driver, resumeEvent);
            driver.CheckBatteryFreshness();
            Assert.Equal(65, driver.CurrentBattery);
            Assert.True(SpinWait.SpinUntil(() => monitor.OpenCount == 2, 5000));
            Assert.Equal(0xFA60, monitor.Pid);
            Assert.NotEqual(originalMessage, monitor.Message);
            Report(driver, 100, status: 0, message: originalMessage);
            Assert.Equal(65, driver.CurrentBattery);

            Interlocked.Add(ref now, 30 * 60 * 1000);
            driver.CheckBatteryFreshness();
            Assert.Equal(MouseDriver.StaleBattery, driver.CurrentBattery);
            PowerEvent(driver, WinApi.PBT_APMSUSPEND);
            PowerEvent(driver, resumeEvent);
            Assert.Equal(-1, driver.CurrentBattery);
            Assert.True(SpinWait.SpinUntil(() => monitor.OpenCount == 3, 5000));
            Assert.Equal(0xFA60, monitor.Pid);
        }

        [Fact]
        public void PairedWindowsResumeEvents_ReopenMonitorOnlyOnce()
        {
            long now = 10_000;
            using var driver = new MouseDriver(() => Interlocked.Read(ref now), () => (false, true));
            driver.RefreshHardwareState();
            var monitor = new MonitorStub();
            monitor.StartPump(driver);
            Assert.True(SpinWait.SpinUntil(() => monitor.OpenCount == 1, 5000));

            PowerEvent(driver, WinApi.PBT_APMSUSPEND);
            PowerEvent(driver, WinApi.PBT_APMRESUMEAUTOMATIC);
            Assert.True(SpinWait.SpinUntil(() => monitor.OpenCount == 2, 5000));

            // Windows sends PBT_APMRESUMESUSPEND right after PBT_APMRESUMEAUTOMATIC on interactive wake.
            Interlocked.Add(ref now, 50);
            PowerEvent(driver, WinApi.PBT_APMRESUMESUSPEND);
            Thread.Sleep(150);
            Assert.Equal(2, monitor.OpenCount);
        }

        [Theory]
        [InlineData(0u)]
        [InlineData(DeviceChangeMessage)]
        [InlineData(WinApi.WM_TIMER)]
        public void FailedOpen_IsRetriedWithTheSameTransport(uint refreshMessage)
        {
            using var driver = new MouseDriver(() => 0, () => (true, true));
            driver.RefreshHardwareState();
            if (refreshMessage != 0) DriverField("_monitorRetryMs").SetValue(driver, 30_000);
            var monitor = new MonitorStub { FailFirstOpen = true };
            monitor.StartPump(driver);
            Assert.True(SpinWait.SpinUntil(() => monitor.OpenCount == 1, 5000));

            if (refreshMessage != 0)
            {
                IntPtr timerId = refreshMessage == WinApi.WM_TIMER ? (IntPtr)1 : IntPtr.Zero;
                Assert.True(WinApi.PostMessage(MonitorWindow(driver), refreshMessage, timerId, IntPtr.Zero));
            }
            Assert.True(SpinWait.SpinUntil(() => monitor.OpenCount == 2, 5000));
            Assert.True(driver.IsWired);
            Assert.Equal(0x2015, monitor.Pid);
            Report(driver, 42, message: monitor.Message);
            Assert.Equal(42, driver.CurrentBattery);
        }

        [Fact]
        public void PeriodicCheck_RescansBeforeMarkingBatteryStale()
        {
            long now = 0;
            int present = 1;
            using var driver = new MouseDriver(() => Interlocked.Read(ref now), () => (false, Volatile.Read(ref present) == 1));
            var stale = new List<int>();
            driver.BatteryUpdated += (p, _, _, _) => { if (p == MouseDriver.StaleBattery) stale.Add(p); };
            driver.RefreshHardwareState();
            var monitor = new MonitorStub();
            monitor.StartPump(driver);
            Assert.True(SpinWait.SpinUntil(() => monitor.OpenCount == 1, 5000));
            Report(driver, 80, 0);
            Volatile.Write(ref present, 0);
            Interlocked.Exchange(ref now, 30 * 60 * 1000);

            Assert.True(WinApi.PostMessage(MonitorWindow(driver), WinApi.WM_TIMER, (IntPtr)1, IntPtr.Zero));
            Assert.True(SpinWait.SpinUntil(() => monitor.CloseCount == 1, 5000));
            Assert.False(driver.IsConnected);
            Assert.Equal(-1, driver.CurrentBattery);
            Assert.Empty(stale);
        }

        [Fact]
        public void MessagePumpExit_ResetsRunningAndClosesMonitor()
        {
            using var driver = new MouseDriver(() => 0, () => (false, true));
            driver.RefreshHardwareState();
            var monitor = new MonitorStub();
            monitor.StartPump(driver);
            Assert.True(SpinWait.SpinUntil(() => monitor.OpenCount == 1, 5000));

            var thread = (Thread)DriverField("_pumpThread").GetValue(driver)!;
            Assert.True(WinApi.PostMessage(MonitorWindow(driver), WinApi.WM_QUIT, IntPtr.Zero, IntPtr.Zero));
            Assert.True(thread.Join(5000));
            Assert.False((bool)DriverField("_running").GetValue(driver)!);
            Assert.Equal(1, monitor.CloseCount);
        }

        private static void PowerEvent(MouseDriver driver, int powerEvent) =>
            driver.WndProc(IntPtr.Zero, WinApi.WM_POWERBROADCAST, (IntPtr)powerEvent, IntPtr.Zero);

        private sealed class MonitorStub
        {
            private int _opens;
            private int _closes;
            public int OpenCount => Volatile.Read(ref _opens);
            public int CloseCount => Volatile.Read(ref _closes);
            public bool FailFirstOpen { get; init; }
            public uint Message { get; private set; }
            public int Pid { get; private set; }

            public void StartPump(MouseDriver driver)
            {
                Bind(driver, "_openMonitor", nameof(Open));
                Bind(driver, "_closeMonitor", nameof(Close));
                Bind(driver, "_setVidPid", nameof(SetVidPid));
                var worker = typeof(MouseDriver).GetMethod("MessagePumpWorker", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var thread = new Thread(() => worker.Invoke(driver, null)) { IsBackground = true };
                DriverField("_running").SetValue(driver, true);
                DriverField("_pumpThread").SetValue(driver, thread);
                thread.Start();
            }

            private void Bind(MouseDriver driver, string name, string method)
            {
                var field = DriverField(name);
                field.SetValue(driver, Delegate.CreateDelegate(field.FieldType, this, GetType().GetMethod(method)!));
            }

            public int Open(IntPtr window, uint deviceMessage, uint buttonMessage)
            {
                Message = deviceMessage;
                return Interlocked.Increment(ref _opens) == 1 && FailFirstOpen ? 0 : 1;
            }

            public int Close() => Interlocked.Increment(ref _closes);

            public int SetVidPid(int vid, int pid)
            {
                Pid = pid;
                return 1;
            }
        }

        [Fact]
        public void OemMonitor_CanRestartRepeatedlyWithoutLosingItsWindow()
        {
            bool simulateWireless = false;
            using var driver = new MouseDriver(() => Environment.TickCount64,
                () => (false, Volatile.Read(ref simulateWireless)));
            Assert.True(driver.Initialize());
            var flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var module = (IntPtr)typeof(MouseDriver).GetField("_hDll", flags)!.GetValue(driver)!;
            var setVidPid = typeof(MouseDriver).GetField("_setVidPid", flags)!;
            var nativeSetVidPid = (Delegate)setVidPid.GetValue(driver)!;
            // Exercise the OEM window lifecycle with a VID/PID that cannot match the supported mouse.
            Func<int, int, int> selectTestDevice = (_, _) => (int)nativeSetVidPid.DynamicInvoke(0xFFFF, 0xFFFF)!;
            setVidPid.SetValue(driver,
                Delegate.CreateDelegate(setVidPid.FieldType, selectTestDevice.Target, selectTestDevice.Method));
            Volatile.Write(ref simulateWireless, true);
            driver.RefreshHardwareState();
            Assert.True(SpinWait.SpinUntil(() => FindMonitorThread(module) != 0, 5000));
            for (int i = 0; i < 3; i++)
            {
                uint oldThread = FindMonitorThread(module);
                var window = (IntPtr)typeof(MouseDriver).GetField("_hWnd", flags)!.GetValue(driver)!;
                Assert.True(WinApi.PostMessage(window, ReopenMonitorMessage, new IntPtr(0x1D57), new IntPtr(0xFA60)));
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
