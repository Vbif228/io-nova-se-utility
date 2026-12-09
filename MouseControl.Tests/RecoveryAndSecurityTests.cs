using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using MouseControl.Models;
using MouseControl.Native;
using MouseControl.Services;
using Xunit;

namespace MouseControl.Tests
{
    public class RecoveryAndSecurityTests
    {
        private static void Report(MouseDriver driver, int percent) =>
            driver.WndProc(IntPtr.Zero, 0x4000, new IntPtr(0x4047), new IntPtr(percent << 8));

        [Fact]
        public void ChargingWithUnknownPercent_RearmsWarning()
        {
            int warnings = 0;
            var manager = new NotificationManager(new AppSettings(), (_, _, _) => warnings++, () => { });
            manager.ProcessBatteryUpdate(8, false, true);
            manager.ProcessBatteryUpdate(-1, true, true);
            manager.ProcessBatteryUpdate(8, false, true);
            Assert.Equal(2, warnings);
        }

        [Fact]
        public void UsbRefresh_PublishesConnectionBeforeBatteryResponse()
        {
            using var driver = new MouseDriver(() => 0, () => (false, true));
            var received = new List<int>();
            driver.BatteryUpdated += (p, _, _, _) => received.Add(p);
            Report(driver, 85);
            var native = new NativeStub { OnSetVidPid = () => Report(driver, 8) };
            native.Bind(driver);
            driver.RefreshHardwareState();
            Assert.Equal(new[] { 85, -1, 8 }, received);
            Assert.Equal(driver.CurrentBattery, received[received.Count - 1]);
        }

        [Fact]
        public void BatteryCallbacks_PreserveOrderWhenSubscriberReentersDriver()
        {
            using var driver = new MouseDriver();
            var received = new List<int>();
            driver.BatteryUpdated += (p, _, _, _) => { if (p == 85) Report(driver, 8); };
            driver.BatteryUpdated += (p, _, _, _) => received.Add(p);
            Report(driver, 85);
            Assert.Equal(new[] { 85, 8 }, received);
        }

        [Theory]
        [InlineData(101)]
        [InlineData(255)]
        public void InvalidBatteryPacket_DoesNotHideLastValidReading(int invalid)
        {
            using var driver = new MouseDriver();
            int events = 0;
            driver.BatteryUpdated += (_, _, _, _) => events++;
            Report(driver, 85);
            Report(driver, invalid);
            Assert.Equal(85, driver.CurrentBattery);
            Assert.True(driver.IsConnected);
            Assert.Equal(1, events);
        }

        [Theory]
        [InlineData(12, false)]
        [InlineData(4, false)]
        [InlineData(6, false)]
        [InlineData(12, true)]
        public void TransferFailure_ClosesDevice_AndDoesNotClaimSuccess(int failedReport, bool throws)
        {
            using var driver = new MouseDriver();
            var native = new NativeStub { FailedReport = failedReport, ThrowOnFailure = throws };
            native.Bind(driver);
            Assert.False(driver.SendFactoryReset());
            Assert.Equal(1, native.Closes);
            Assert.Equal(failedReport, native.Reports[native.Reports.Count - 1]);
        }

        [Fact]
        public void MissingSensorArrays_UseIndependentDefaults()
        {
            var settings = new AppSettings { SensorDpiStages = null!, SensorDpiColors = null! };
            var snapshot = settings.CreateSensorSnapshot();
            Assert.Equal(800, snapshot.SensorDpiStages[1]);
            Assert.Equal("#FF0000", snapshot.SensorDpiColors[1]);
            using var driver = new MouseDriver();
            Assert.False(driver.SendSensorConfiguration(settings));
        }

        [Fact]
        public void SettingsFromOlderOrDamagedJson_AreSafeForUi()
        {
            var settings = AppSettings.FromJson("{\"Theme\":null,\"ClickerCps\":0,\"DebounceMs\":1000,\"BatteryWarningThreshold1\":-1,\"BatteryWarningThreshold2\":999,\"SensorDpiStages\":null,\"SensorDpiColors\":null}");
            Assert.Equal("Dark", settings.Theme);
            Assert.Equal(1, settings.ClickerCps);
            Assert.Equal(40, settings.DebounceMs);
            Assert.Equal(20, settings.BatteryWarningThreshold2);
            Assert.Equal(25, settings.BatteryWarningThreshold1);
            Assert.Equal(6, settings.SensorDpiStages.Length);
            Assert.Equal(6, settings.SensorDpiColors.Length);
        }

        [Fact]
        public void DriverHash_RejectsChangedBytesEvenAtSameLength()
        {
            string path = Path.Combine(Path.GetTempPath(), "MouseControl-driver-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                byte[] trusted = { 1, 2, 3, 4 };
                File.WriteAllBytes(path, trusted);
                Assert.True(MouseDriver.IsTrustedDriver(path, trusted));
                File.WriteAllBytes(path, new byte[] { 1, 2, 3, 5 });
                Assert.False(MouseDriver.IsTrustedDriver(path, trusted));
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }

        [Fact]
        public void PackagedDriver_LoadsWithRestrictedLibrarySearch()
        {
            using var resource = typeof(MouseDriver).Assembly.GetManifestResourceStream("MouseControl.hiddriver_1.dll");
            Assert.NotNull(resource);
            using var bytes = new MemoryStream();
            resource!.CopyTo(bytes);
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "hiddriver_1.dll");
            Assert.True(MouseDriver.IsTrustedDriver(path, bytes.ToArray()));
            IntPtr library = WinApi.LoadLibraryEx(path, IntPtr.Zero, 0x00000100 | 0x00000800);
            Assert.True(library != IntPtr.Zero, $"LoadLibraryEx failed: {Marshal.GetLastWin32Error()}");
            try
            {
                Assert.NotEqual(IntPtr.Zero, WinApi.GetProcAddress(library, "SetFeature"));
                Assert.NotEqual(IntPtr.Zero, WinApi.GetProcAddress(library, "Open_DevMonitor"));
            }
            finally { WinApi.FreeLibrary(library); }
        }

        [Fact]
        public void Odometer_KeepsMouseHookWhenClickerAndDebounceAreDisabled()
        {
            var settings = new AppSettings { ClickerEnabled = false, DebounceEnabled = false };
            using var clicker = new AutoClicker(settings, () => { });
            clicker.Start();
            var field = typeof(AutoClicker).GetField("_mouseHook", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.True(SpinWait.SpinUntil(() => (IntPtr)field.GetValue(clicker)! != IntPtr.Zero, 3000));
            clicker.UpdateHookState();
            Assert.NotEqual(IntPtr.Zero, (IntPtr)field.GetValue(clicker)!);
        }

        [Fact]
        public void GeneratedClicks_DoNotIncreasePhysicalSwitchWear()
        {
            var settings = new AppSettings
            {
                ClickerMode = "Toggle", ClickerCps = 60,
                ClickerHumanizer = false, TotalLmbClicks = 7
            };
            var sent = new List<uint>();
            AutoClicker? clicker = null;
            using var worker = clicker = new AutoClicker(settings, () => { }, flags =>
            {
                sent.Add(flags);
                if (flags == WinApi.MOUSEEVENTF_LEFTUP)
                    SetField(clicker!, "_running", false);
            });
            SetField(worker, "_running", true);
            SetField(worker, "_toggleState", true);
            SetField(worker, "_physicalLmbDown", true);
            SetField(worker, "_isClicking", true);
            typeof(AutoClicker).GetMethod("ClickerLoop", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(worker, null);
            Assert.Equal(new[] { WinApi.MOUSEEVENTF_LEFTDOWN, WinApi.MOUSEEVENTF_LEFTUP }, sent);
            Assert.Equal(7, worker.TotalLmbClicks);
            Assert.Equal(0, worker.SessionLmbClicks);
        }

        private static void SetField(AutoClicker clicker, string name, object value) =>
            typeof(AutoClicker).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(clicker, value);

        private sealed class NativeStub
        {
            public Action? OnSetVidPid;
            public int FailedReport = -1;
            public bool ThrowOnFailure;
            public int Closes;
            public List<int> Reports = new();

            public void Bind(MouseDriver driver)
            {
                Bind(driver, "_setVidPid", nameof(SetVidPid));
                Bind(driver, "_openFeature", nameof(Open));
                Bind(driver, "_closeFeature", nameof(Close));
                Bind(driver, "_setFeature", nameof(Send));
            }

            private void Bind(MouseDriver driver, string name, string method)
            {
                var field = typeof(MouseDriver).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
                field.SetValue(driver, Delegate.CreateDelegate(field.FieldType, this,
                    GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!));
            }
            private int SetVidPid(int vid, int pid) { OnSetVidPid?.Invoke(); return 1; }
            private int Open() => 1;
            private int Close() { Closes++; return 1; }
            private int Send(IntPtr buffer, int length)
            {
                int report = Marshal.ReadByte(buffer);
                Reports.Add(report);
                if (report != FailedReport) return 1;
                if (ThrowOnFailure) throw new IOException("Simulated transport failure");
                return 0;
            }
        }
    }
}
