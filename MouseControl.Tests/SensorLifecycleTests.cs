using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using MouseControl.Models;
using MouseControl.Native;
using Xunit;

namespace MouseControl.Tests
{
    public class SensorLifecycleTests
    {
        [Fact]
        public void SensorSnapshot_IsIndependentOfLaterEdits()
        {
            var settings = new AppSettings();
            var snapshot = settings.CreateSensorSnapshot();
            settings.SensorDpiStages[1] = 1600;
            settings.SensorDpiColors[1] = "#123456";
            settings.SensorActiveDpiStage = 4;
            settings.SensorPollingRate = 125;

            Assert.Equal(800, snapshot.SensorDpiStages[1]);
            Assert.Equal("#FF0000", snapshot.SensorDpiColors[1]);
            Assert.Equal(2, snapshot.SensorActiveDpiStage);
            Assert.Equal(1000, snapshot.SensorPollingRate);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Configuration_UsesOneSnapshotForAllReports(bool factoryReset)
        {
            using var transport = new FakeTransport();
            using var driver = transport.CreateDriver();
            var settings = new AppSettings();
            byte[] expectedSensor = MouseDriver.BuildSensorReport(settings);
            byte[] expectedPolling = MouseDriver.BuildPollingRateReport(1000);
            var send = Task.Run(() => factoryReset
                ? driver.SendFactoryReset(settings)
                : driver.SendSensorConfiguration(settings));
            try
            {
                Assert.True(transport.Entered.Wait(3000));
                settings.SensorDpiStages[1] = 1600;
                settings.SensorDpiColors[1] = "#123456";
                settings.SensorActiveDpiStage = 4;
                settings.SensorPollingRate = 125;
            }
            finally { transport.Release.Set(); }

            Assert.True(await send);
            Assert.Equal(expectedSensor, transport.Reports.Find(r => r[0] == 4));
            Assert.Equal(expectedPolling, transport.Reports.Find(r => r[0] == 6));
        }

        [Fact]
        public async Task Dispose_WaitsForSend_ClosesOnce_AndRejectsNewWork()
        {
            using var transport = new FakeTransport();
            var driver = transport.CreateDriver();
            var send = Task.Run(() => driver.SendSensorConfiguration(new AppSettings()));
            Task? disposal = null;
            try
            {
                Assert.True(transport.Entered.Wait(3000));
                disposal = Task.Run(driver.Dispose);
                Assert.True(SpinWait.SpinUntil(() => IsDisposed(driver), 3000));
                Assert.False(disposal.IsCompleted);
                Assert.Equal(0, Volatile.Read(ref transport.Closes));
            }
            finally
            {
                transport.Release.Set();
                await send;
                if (disposal != null) await disposal;
                driver.Dispose();
            }

            Assert.True(await send);
            Assert.Equal(1, transport.Closes);
            int reportCount = transport.Reports.Count;
            Assert.False(driver.SendSensorConfiguration(new AppSettings()));
            Assert.False(driver.SendFactoryReset());
            Assert.False(driver.SendActiveDpiStage(2));
            Assert.False(driver.Initialize());
            driver.RefreshHardwareState();
            Assert.Equal(reportCount, transport.Reports.Count);
        }

        [Fact]
        public async Task Dispose_WaitsForMonitorThreadBeyondOldTimeout()
        {
            using var release = new ManualResetEventSlim(false);
            using var transport = new FakeTransport();
            var driver = transport.CreateDriver();
            var pump = new Thread(() => release.Wait()) { IsBackground = true };
            typeof(MouseDriver).GetField("_pumpThread", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(driver, pump);
            pump.Start();
            var disposal = Task.Run(driver.Dispose);
            try
            {
                Assert.True(SpinWait.SpinUntil(() => IsDisposed(driver), 3000));
                Assert.False(disposal.Wait(600));
                Assert.True(pump.IsAlive);
            }
            finally
            {
                release.Set();
                await disposal;
                pump.Join();
            }
            Assert.False(pump.IsAlive);
        }

        private static bool IsDisposed(MouseDriver driver) =>
            (bool)typeof(MouseDriver).GetField("_disposed", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(driver)!;

        private sealed class FakeTransport : IDisposable
        {
            public readonly ManualResetEventSlim Entered = new(false);
            public readonly ManualResetEventSlim Release = new(false);
            public readonly List<byte[]> Reports = new();
            public int Closes;

            public MouseDriver CreateDriver()
            {
                var driver = new MouseDriver();
                Bind(driver, "_setVidPid", nameof(SetVidPid));
                Bind(driver, "_openFeature", nameof(Open));
                Bind(driver, "_closeFeature", nameof(Close));
                Bind(driver, "_setFeature", nameof(Send));
                return driver;
            }

            private void Bind(MouseDriver driver, string fieldName, string methodName)
            {
                var field = typeof(MouseDriver).GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)!;
                var method = GetType().GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Instance)!;
                field.SetValue(driver, Delegate.CreateDelegate(field.FieldType, this, method));
            }

            private int SetVidPid(int vid, int pid) => 1;
            private int Open() => 1;
            private int Close() { Interlocked.Increment(ref Closes); return 1; }
            private int Send(IntPtr buffer, int length)
            {
                var report = new byte[length];
                Marshal.Copy(buffer, report, 0, length);
                Reports.Add(report);
                if (Reports.Count == 1)
                {
                    Entered.Set();
                    if (!Release.Wait(5000)) throw new TimeoutException();
                }
                return 1;
            }

            public void Dispose()
            {
                Entered.Dispose();
                Release.Dispose();
            }
        }
    }
}
