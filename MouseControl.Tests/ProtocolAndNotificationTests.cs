using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using MouseControl.Models;
using MouseControl.Native;
using MouseControl.Services;
using Xunit;

namespace MouseControl.Tests
{
    public class ProtocolAndNotificationTests
    {
        private const uint WM_APP_DEVICE = 0x4000;
        private const uint WM_APP_BUTTON = 0x4001;

        [Fact]
        public void DpiPacket_DecodesStage_And_DoesNotUpdateBattery()
        {
            using var driver = new MouseDriver();

            int receivedStage = -1;
            bool batteryUpdatedCalled = false;

            driver.DpiStageChanged += stage => receivedStage = stage;
            driver.BatteryUpdated += (pct, charging, conn, wired) => batteryUpdatedCalled = true;

            // Packet: header 0x47, packetType 0x10 (DPI switch), stage 3
            IntPtr wParam = new IntPtr((0x10 << 8) | 0x47);
            IntPtr lParam = new IntPtr(3);

            driver.WndProc(IntPtr.Zero, WM_APP_DEVICE, wParam, lParam);

            Assert.Equal(3, receivedStage);
            Assert.False(batteryUpdatedCalled, "DPI switch packet must NOT be treated as a battery update!");
            Assert.NotEqual(0, driver.CurrentBattery);
            Assert.True(driver.IsConnected);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        [InlineData(6)]
        public void DpiPacket_AllStages1To6_DecodeCorrectly(int expectedStage)
        {
            using var driver = new MouseDriver();

            int receivedStage = -1;
            bool batteryReported = false;

            driver.DpiStageChanged += stage => receivedStage = stage;
            driver.BatteryUpdated += (pct, charging, conn, wired) => batteryReported = true;

            IntPtr wParam = new IntPtr((0x10 << 8) | 0x47);
            IntPtr lParam = new IntPtr(expectedStage);

            driver.WndProc(IntPtr.Zero, WM_APP_DEVICE, wParam, lParam);

            Assert.Equal(expectedStage, receivedStage);
            Assert.False(batteryReported);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(7)]
        [InlineData(255)]
        public void DpiPacket_OutOufBoundsStage_Ignored(int invalidStage)
        {
            using var driver = new MouseDriver();

            int receivedStage = -1;
            driver.DpiStageChanged += stage => receivedStage = stage;

            IntPtr wParam = new IntPtr((0x10 << 8) | 0x47);
            IntPtr lParam = new IntPtr(invalidStage);

            driver.WndProc(IntPtr.Zero, WM_APP_DEVICE, wParam, lParam);

            Assert.Equal(-1, receivedStage);
        }

        [Fact]
        public void BatteryPacket_DecodesBatteryAndChargingCorrectly()
        {
            using var driver = new MouseDriver();

            int reportedPct = -1;
            bool reportedCharging = false;
            bool reportedConn = false;

            driver.BatteryUpdated += (pct, charging, conn, wired) =>
            {
                reportedPct = pct;
                reportedCharging = charging;
                reportedConn = conn;
            };

            // Packet: header 0x47, packetType 0x40 (Battery report)
            // status = 2 (charging), battery = 90%
            IntPtr wParam = new IntPtr((0x40 << 8) | 0x47);
            IntPtr lParam = new IntPtr((90 << 8) | 2);

            driver.WndProc(IntPtr.Zero, WM_APP_DEVICE, wParam, lParam);

            Assert.Equal(90, reportedPct);
            Assert.True(reportedCharging);
            Assert.True(reportedConn);
            Assert.Equal(90, driver.CurrentBattery);
            Assert.True(driver.IsCharging);
        }

        [Fact]
        public void ProfileAndPollingRatePackets_DoNotTriggerBatteryUpdate()
        {
            using var driver = new MouseDriver();

            bool batteryReported = false;
            driver.BatteryUpdated += (pct, charging, conn, wired) => batteryReported = true;

            // Profile packet: type 0x20, payload 1
            driver.WndProc(IntPtr.Zero, WM_APP_DEVICE, new IntPtr((0x20 << 8) | 0x47), new IntPtr(1));
            // Power packet: type 0x50, payload 0
            driver.WndProc(IntPtr.Zero, WM_APP_DEVICE, new IntPtr((0x50 << 8) | 0x47), new IntPtr(0));
            // Polling rate packet: type 0x60, payload 3
            driver.WndProc(IntPtr.Zero, WM_APP_DEVICE, new IntPtr((0x60 << 8) | 0x47), new IntPtr(3));

            Assert.False(batteryReported, "Non-battery packets must never trigger battery update events!");
            Assert.True(driver.IsConnected);
        }

        [Fact]
        public void NotificationManager_NegativeBattery_IgnoredSafely()
        {
            var settings = new AppSettings
            {
                BatteryWarningThreshold1 = 20,
                BatteryWarningThreshold2 = 10,
                BatteryNotificationAlert = true
            };

            var notifier = new NotificationManager(settings);

            // Sentinel -1 indicates offline/disconnected state and must be ignored without alerts
            notifier.ProcessBatteryUpdate(-1, isCharging: false, isConnected: true);
            notifier.ProcessBatteryUpdate(-1, isCharging: false, isConnected: false);
        }


        [Fact]
        public void BatteryPacket_ZeroPercent_UpdatesStateCorrectly()
        {
            using var driver = new MouseDriver();

            int reportedPct = -1;
            bool batteryUpdated = false;

            driver.BatteryUpdated += (pct, chg, conn, wired) =>
            {
                reportedPct = pct;
                batteryUpdated = true;
            };

            // Legitimate 0% battery packet: header 0x47, packetType 0x40, battery 0%, status 0
            IntPtr wParam = new IntPtr((0x40 << 8) | 0x47);
            IntPtr lParam = new IntPtr((0 << 8) | 0);

            driver.WndProc(IntPtr.Zero, WM_APP_DEVICE, wParam, lParam);

            Assert.True(batteryUpdated);
            Assert.Equal(0, reportedPct);
            Assert.Equal(0, driver.CurrentBattery);
            Assert.True(driver.IsConnected);
        }

        [Fact]
        public void Non0x47Header_PacketsAreIgnored()
        {
            using var driver = new MouseDriver();

            int stageReceived = -1;
            bool batteryReported = false;

            driver.DpiStageChanged += stage => stageReceived = stage;
            driver.BatteryUpdated += (pct, chg, conn, wired) => batteryReported = true;

            // Packet with wrong header (0x12 instead of 0x47), even if packetType looks like 0x10 or 0x40
            IntPtr wParamDpi = new IntPtr((0x10 << 8) | 0x12);
            IntPtr lParamDpi = new IntPtr(3);
            driver.WndProc(IntPtr.Zero, WM_APP_DEVICE, wParamDpi, lParamDpi);

            IntPtr wParamBat = new IntPtr((0x40 << 8) | 0x12);
            IntPtr lParamBat = new IntPtr((80 << 8) | 0);
            driver.WndProc(IntPtr.Zero, WM_APP_DEVICE, wParamBat, lParamBat);

            Assert.Equal(-1, stageReceived);
            Assert.False(batteryReported);
        }

        [Fact]
        public void ExtendedPacketTypes_AcknowledgedWithoutBatteryCorruption()
        {
            using var driver = new MouseDriver();

            bool batteryReported = false;
            driver.BatteryUpdated += (pct, chg, conn, wired) => batteryReported = true;

            // Extended packets 0x70, 0x80
            driver.WndProc(IntPtr.Zero, WM_APP_DEVICE, new IntPtr((0x70 << 8) | 0x47), new IntPtr(1));
            driver.WndProc(IntPtr.Zero, WM_APP_DEVICE, new IntPtr((0x80 << 8) | 0x47), new IntPtr(2));

            Assert.False(batteryReported);
            Assert.True(driver.IsConnected);
        }

        [Fact]
        public void AppSettings_DpiNotificationAlert_DefaultsToFalse_AndPersists()
        {
            var settings = new AppSettings();
            Assert.False(settings.DpiNotificationAlert, "DPI notification alert must be disabled by default to eliminate toast spam!");

            settings.DpiNotificationAlert = true;
            Assert.True(settings.DpiNotificationAlert);
        }

        [Fact]
        public void BuildSensorReport_ValidatesDpiCalibrationTable_AndRegisters()
        {
            var settings = new AppSettings
            {
                SensorActiveDpiStage = 2,
                SensorDpiStages = new int[] { 400, 800, 1600, 3200, 6400, 12000 },
                SensorDpiColors = new string[] { "#EF4444", "#10B981", "#3B82F6", "#EAB308", "#06B6D4", "#A855F7" }
            };

            byte[] report = MouseDriver.BuildSensorReport(settings);

            Assert.Equal(56, report.Length);
            Assert.Equal(0x04, report[0]); // Report ID
            Assert.Equal(0x38, report[1]); // Length 56
            Assert.Equal(0x01, report[2]);
            Assert.Equal(0, report[3]); // Angle Snapping (0 = Off per Mouse.exe 0x4141d5)
            Assert.Equal(0, report[4]); // Ripple Control (0 = Off per Mouse.exe 0x4141df)
            Assert.Equal(0x3F, report[5]); // Mask for stages 1..6

            // PAW3311 register calibrations from Mouse.exe lookup table:
            // 400 DPI (step 8) -> table[7] = 0x09
            Assert.Equal(0x09, report[8]);
            Assert.Equal(0x00, report[16]); // Low DPI flag

            // 800 DPI (step 16) -> table[15] = 0x12
            Assert.Equal(0x12, report[9]);
            Assert.Equal(0x00, report[17]);

            // 1600 DPI (step 32) -> table[31] = 0x25
            Assert.Equal(0x25, report[10]);
            Assert.Equal(0x00, report[18]);

            // 3200 DPI (step 64) -> table[63] = 0x4B
            Assert.Equal(0x4B, report[11]);
            Assert.Equal(0x00, report[19]);

            // 6400 DPI (step 128) -> table[127] = 0x96
            Assert.Equal(0x96, report[12]);
            Assert.Equal(0x00, report[20]);

            // 12000 DPI (step 220) -> table[219] = 0x8D, High-DPI flag = 1
            Assert.Equal(0x8D, report[13]);
            Assert.Equal(0x01, report[21]);

            // Active DPI stage in byte 24 (Stage 2 = 0x02 per Mouse.exe at 0x4142c8):
            Assert.Equal(2, report[24]);

            // Stage colors in bytes 25..48 (Stage 1: #EF4444 -> 0xEF, 0x44, 0x44)
            Assert.Equal(0xEF, report[25]);
            Assert.Equal(0x44, report[26]);
            Assert.Equal(0x44, report[27]);

            // Stage 2: #10B981 -> 0x10, 0xB9, 0x81
            Assert.Equal(0x10, report[28]);
            Assert.Equal(0xB9, report[29]);
            Assert.Equal(0x81, report[30]);

            // Byte 49 is 0x01
            Assert.Equal(0x01, report[49]);

            // Verify checksum matches word sum over bytes 3..49
            ushort expectedSum = 0;
            for (int i = 3; i < 50; i++) expectedSum += report[i];
            Assert.Equal((byte)(expectedSum >> 8), report[50]);
            Assert.Equal((byte)(expectedSum & 0xFF), report[51]);
        }

        [Theory]
        [InlineData(400, 0x09, 0)]    // step 8
        [InlineData(800, 0x12, 0)]    // step 16
        [InlineData(1600, 0x25, 0)]   // step 32
        [InlineData(3200, 0x4B, 0)]   // step 64
        [InlineData(6400, 0x96, 0)]   // step 128
        [InlineData(10000, 0xEB, 0)]  // step 200 (boundary of standard range)
        [InlineData(10500, 0x7B, 1)]  // step 205 (200 + 5)
        [InlineData(11000, 0x81, 1)]  // step 210 (200 + 10)
        [InlineData(12000, 0x8D, 1)]  // step 220 (200 + 20)
        public void BuildSensorReport_ValidatesPaw3311RegisterAndHighDpiFlag_AcrossFullRange(int dpi, byte expectedRegister, byte expectedHighDpiFlag)
        {
            var settings = new AppSettings
            {
                SensorActiveDpiStage = 1,
                SensorDpiStages = new int[] { dpi, 800, 1600, 3200, 6400, 12000 }
            };

            byte[] report = MouseDriver.BuildSensorReport(settings);

            Assert.Equal(expectedRegister, report[8]);
            Assert.Equal(expectedHighDpiFlag, report[16]);
        }

        [Theory]
        [InlineData(125, 8)]
        [InlineData(250, 4)]
        [InlineData(500, 2)]
        [InlineData(1000, 1)]
        public void BuildPollingRateReport_EncodesExpectedIntervalAndComplement(int hz, byte expectedInterval)
        {
            byte[] report = MouseDriver.BuildPollingRateReport(hz);
            Assert.Equal(9, report.Length);
            Assert.Equal(0x06, report[0]); // Report ID 6
            Assert.Equal(0x09, report[1]); // Length 9
            Assert.Equal(0x01, report[2]);
            Assert.Equal(expectedInterval, report[3]);
            Assert.Equal((byte)(~expectedInterval), report[4]);
        }

        [Fact]
        public void RapidDpiSwitching_CycledProperly_WithoutBatteryInterference()
        {
            using var driver = new MouseDriver();

            int lastStage = -1;
            int changeCount = 0;
            bool batteryTriggered = false;

            driver.DpiStageChanged += stage =>
            {
                lastStage = stage;
                changeCount++;
            };
            driver.BatteryUpdated += (p, c, conn, w) => batteryTriggered = true;

            // Simulate pressing the bottom button 12 times cycling 1..6 twice
            for (int i = 0; i < 12; i++)
            {
                int stage = (i % 6) + 1;
                driver.WndProc(IntPtr.Zero, WM_APP_DEVICE, new IntPtr((0x10 << 8) | 0x47), new IntPtr(stage));
            }

            Assert.Equal(12, changeCount);
            Assert.Equal(6, lastStage);
            Assert.False(batteryTriggered);
        }

        [Fact]
        public void ZeroWParam_TransitionsMouseToOffline()
        {
            using var driver = new MouseDriver();

            // First send online battery packet
            driver.WndProc(IntPtr.Zero, WM_APP_DEVICE, new IntPtr((0x40 << 8) | 0x47), new IntPtr((75 << 8) | 0));
            Assert.True(driver.IsConnected);
            Assert.Equal(75, driver.CurrentBattery);

            // Now send sleep packet (wp == 0)
            int reportedBattery = 0;
            bool reportedConnected = true;
            driver.BatteryUpdated += (pct, chg, conn, wired) =>
            {
                reportedBattery = pct;
                reportedConnected = conn;
            };

            driver.WndProc(IntPtr.Zero, WM_APP_DEVICE, IntPtr.Zero, IntPtr.Zero);

            Assert.False(driver.IsConnected);
            Assert.Equal(-1, reportedBattery);
            Assert.False(reportedConnected);
        }

        [Fact]
        public void NotificationManager_ProcessDpiUpdate_InvokesWithoutCrashing()
        {
            var settings = new AppSettings { DpiNotificationAlert = true };
            var notifier = new NotificationManager(settings);

            // Should safely execute without NullReferenceException even when notifyIcon is null
            notifier.ProcessDpiUpdate(2, 800);
            notifier.ProcessDpiUpdate(3, 1600);

            settings.DpiNotificationAlert = false;
            notifier.ProcessDpiUpdate(4, 2400);
        }

        [Theory]
        [InlineData(0, false)]
        [InlineData(1, false)] // No hardware connected in unit test environment, safely returns false
        [InlineData(6, false)]
        [InlineData(7, false)]
        [InlineData(-1, false)]
        public void SendActiveDpiStage_ValidatesRangeAndGracefullyHandlesHeadless(int stage, bool expected)
        {
            using var driver = new MouseDriver();
            bool result = driver.SendActiveDpiStage(stage);
            Assert.Equal(expected, result);
        }

        [Fact]
        public void SendSensorConfiguration_NullSettings_ReturnsFalse()
        {
            using var driver = new MouseDriver();
            bool result = driver.SendSensorConfiguration(null!);
            Assert.False(result);
        }

        [Fact]
        public void SendSensorConfiguration_ValidSettings_GracefullyExecutesInHeadless()
        {
            using var driver = new MouseDriver();
            var settings = new AppSettings
            {
                SensorActiveDpiStage = 2,
                SensorDpiStages = new int[] { 400, 800, 1600, 2400, 3200, 6400 },
                SensorPollingRate = 1000,
                SensorLod = "1mm"
            };
            bool result = driver.SendSensorConfiguration(settings);
            // Returns false cleanly in headless environment without crashing
            Assert.False(result);
        }

        [Theory]
        [InlineData(1, 1)]
        [InlineData(2, 2)]
        [InlineData(3, 3)]
        [InlineData(4, 4)]
        [InlineData(5, 5)]
        [InlineData(6, 6)]
        [InlineData(0, 1)] // Clamped to 1
        [InlineData(7, 6)] // Clamped to 6
        public void BuildSensorReport_PreservesActiveDpiStage_WithoutResettingToStage1(int configuredStage, int expectedByte24)
        {
            var settings = new AppSettings
            {
                SensorActiveDpiStage = configuredStage,
                SensorDpiStages = new int[] { 400, 800, 1600, 3200, 6400, 12000 },
                SensorDpiColors = new string[] { "#FFFF00", "#FF0000", "#00FF00", "#0000FF", "#00FFFF", "#FF00FF" }
            };

            byte[] report = MouseDriver.BuildSensorReport(settings);
            Assert.Equal(expectedByte24, report[24]);
        }

        [Fact]
        public void DpiPacket_WhenSleeping_WakesUpMouseAndTriggersBatteryUpdated()
        {
            using var driver = new MouseDriver();

            // Transition to sleep (wp == 0)
            driver.WndProc(IntPtr.Zero, WM_APP_DEVICE, IntPtr.Zero, IntPtr.Zero);
            Assert.False(driver.IsConnected);

            bool wakeUpBatteryReported = false;
            bool wakeUpConnected = false;
            int receivedStage = -1;

            driver.BatteryUpdated += (pct, chg, conn, wired) =>
            {
                wakeUpBatteryReported = true;
                wakeUpConnected = conn;
            };
            driver.DpiStageChanged += stage => receivedStage = stage;

            // Packet 0x10 DPI (stage 3) arrives while asleep
            IntPtr wParam = new IntPtr((0x10 << 8) | 0x47);
            IntPtr lParam = new IntPtr(3);
            driver.WndProc(IntPtr.Zero, WM_APP_DEVICE, wParam, lParam);

            Assert.True(driver.IsConnected);
            Assert.True(wakeUpBatteryReported, "Waking up on 0x47 packet must call RaiseBatteryUpdated to exit sleep in UI!");
            Assert.True(wakeUpConnected);
            Assert.Equal(3, receivedStage);
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public void NotificationManager_FullChargeRearmsOnlyAfterDischargingBelow95(bool charging, bool wired)
        {
            int alerts = 0;
            var notifier = new NotificationManager(new AppSettings(), (_, _, _) => alerts++, () => { });
            notifier.ProcessBatteryUpdate(100, false, true);
            Assert.Equal(0, alerts);

            notifier.ProcessBatteryUpdate(100, charging, true, wired);
            notifier.ProcessBatteryUpdate(99, charging, true, wired);
            notifier.ProcessBatteryUpdate(100, charging, true, wired);
            notifier.ProcessBatteryUpdate(94, charging, true, wired);
            notifier.ProcessBatteryUpdate(100, charging, true, wired);
            notifier.ProcessBatteryUpdate(-1, false, false);
            notifier.ProcessBatteryUpdate(95, false, true);
            notifier.ProcessBatteryUpdate(100, charging, true, wired);
            Assert.Equal(1, alerts);

            notifier.ProcessBatteryUpdate(94, false, true);
            notifier.ProcessBatteryUpdate(100, charging, true, wired);
            Assert.Equal(2, alerts);
        }

        [Theory]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void NotificationManager_FullChargeRequiresBothNotificationSettings(bool balloons, bool fullCharge)
        {
            int alerts = 0;
            int sounds = 0;
            var settings = new AppSettings { BatteryNotificationAlert = balloons, BatteryNotifyFullCharge = fullCharge };
            var notifier = new NotificationManager(settings, (_, _, _) => alerts++, () => sounds++);

            notifier.ProcessBatteryUpdate(100, true, true);

            Assert.Equal(balloons && fullCharge ? 1 : 0, alerts);
            Assert.Equal(0, sounds);
        }

        [Fact]
        public void NotificationManager_ProcessDpiUpdate_ExecutesWithoutError()
        {
            var settings = new AppSettings
            {
                DpiNotificationAlert = true
            };
            var notifier = new NotificationManager(settings);

            // Should safely execute without throwing even without a visible NotifyIcon
            notifier.ProcessDpiUpdate(2, 800);

            settings.DpiNotificationAlert = false;
            notifier.ProcessDpiUpdate(3, 1600);
        }

        [Theory]
        [InlineData(0x10, 0x10, true)]   // VK_SHIFT matches generic Shift
        [InlineData(0x10, 0xA0, true)]   // VK_SHIFT matches VK_LSHIFT
        [InlineData(0x10, 0xA1, true)]   // VK_SHIFT matches VK_RSHIFT
        [InlineData(0x10, 0xA2, false)]  // VK_SHIFT does not match Ctrl
        [InlineData(0x11, 0x11, true)]   // VK_CONTROL matches generic Ctrl
        [InlineData(0x11, 0xA2, true)]   // VK_CONTROL matches VK_LCONTROL
        [InlineData(0x11, 0xA3, true)]   // VK_CONTROL matches VK_RCONTROL
        [InlineData(0x12, 0x12, true)]   // VK_MENU matches generic Alt
        [InlineData(0x12, 0xA4, true)]   // VK_MENU matches VK_LMENU
        [InlineData(0x12, 0xA5, true)]   // VK_MENU matches VK_RMENU
        [InlineData(0xC0, 0xC0, true)]   // Tilde matches Tilde
        [InlineData(0xC0, 0x10, false)]  // Tilde does not match Shift
        public void AutoClicker_IsTriggerKeyMatch_CorrectlyMapsModifiers(int targetVk, uint hookVk, bool expected)
        {
            var settings = new AppSettings
            {
                ClickerTriggerVk = targetVk
            };
            using var clicker = new AutoClicker(settings, () => { });

            Assert.Equal(expected, clicker.IsTriggerKeyMatch(hookVk));
        }

        [Fact]
        public void AppSettings_Defaults_SafeForHooksAndDebounce()
        {
            var settings = new AppSettings();

            Assert.True(settings.ClickerEnabled);
            Assert.False(settings.DebounceEnabled, "Debounce filter must be disabled by default to prevent input latency");
            Assert.Equal(10, settings.DebounceMs);
        }

        [Fact]
        public void BuildPollingRateReport_1000Hz_ExactReport6Match()
        {
            byte[] report = MouseDriver.BuildPollingRateReport(1000);
            byte[] expected = new byte[] { 0x06, 0x09, 0x01, 0x01, 0xFE, 0x00, 0x00, 0x00, 0x00 };

            Assert.Equal(expected, report);
        }

        [Fact]
        public void SendFactoryReset_GracefullyExecutesInHeadless()
        {
            using var driver = new MouseDriver();
            bool result = driver.SendFactoryReset();
            Assert.False(result);
        }

        [Fact]
        public void AutoClicker_UpdateHookState_ResetsTriggerAndToggle()
        {
            var settings = new AppSettings();
            using var clicker = new AutoClicker(settings, () => { });

            var t = typeof(AutoClicker);
            var fTrigger = t.GetField("_physicalTriggerDown", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var fToggle = t.GetField("_toggleState", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

            fTrigger.SetValue(clicker, true);
            fToggle.SetValue(clicker, true);

            clicker.UpdateHookState();

            Assert.False((bool)fTrigger.GetValue(clicker)!);
            Assert.False((bool)fToggle.GetValue(clicker)!);
        }

        [Fact]
        public void AutoClicker_Debounce_AllowsContactRecoveryAfterLongDrag()
        {
            var settings = new AppSettings
            {
                DebounceEnabled = true,
                DebounceMs = 10
            };
            long now = StopwatchTicks(1000);
            using var clicker = new AutoClicker(settings, () => { }, timestamp: () => now);

            var t = typeof(AutoClicker);
            var fLastDown = t.GetField("_lastPhysicalLmbDownTick", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var fLastUp = t.GetField("_lastPhysicalLmbUpTick", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var method = t.GetMethod("MouseHookCallback", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

            // Allocate MSLLHOOKSTRUCT (at least 16 bytes, flags at offset 12 = 0)
            IntPtr pStruct = System.Runtime.InteropServices.Marshal.AllocHGlobal(32);
            try
            {
                byte[] zero = new byte[32];
                System.Runtime.InteropServices.Marshal.Copy(zero, 0, pStruct, 32);

                // Case 1: Long hold (150ms > 80ms) followed by quick chatter 2ms later

                fLastDown.SetValue(clicker, now - StopwatchTicks(152));
                fLastUp.SetValue(clicker, now - StopwatchTicks(2)); // diffUp = 2ms, lastHoldDuration = 150ms

                IntPtr result = (IntPtr)method.Invoke(clicker, new object[] { 0, (IntPtr)WinApi.WM_LBUTTONDOWN, pStruct })!;
                Assert.Equal(IntPtr.Zero, result); // Must NOT be suppressed (return 0 / CallNextHookEx)

                // Case 2: Short click (20ms < 80ms) followed by quick chatter 2ms later (< 10ms threshold)

                fLastDown.SetValue(clicker, now - StopwatchTicks(22));
                fLastUp.SetValue(clicker, now - StopwatchTicks(2)); // diffUp = 2ms, lastHoldDuration = 20ms

                // Reset _physicalLmbDown to false so debounce check activates
                var fPhysDown = t.GetField("_physicalLmbDown", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
                fPhysDown.SetValue(clicker, false);

                result = (IntPtr)method.Invoke(clicker, new object[] { 0, (IntPtr)WinApi.WM_LBUTTONDOWN, pStruct })!;
                Assert.Equal((IntPtr)1, result); // Must be suppressed
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.FreeHGlobal(pStruct);
            }
        }

        [Fact]
        public void AutoClicker_Debounce_PairedPhantomUpSuppressed_FinalUpAllowed()
        {
            var settings = new AppSettings
            {
                DebounceEnabled = true,
                DebounceMs = 10
            };
            long now = StopwatchTicks(1000);
            using var clicker = new AutoClicker(settings, () => { }, timestamp: () => now);

            var t = typeof(AutoClicker);
            var fSuppressed = t.GetField("_lmbDownSuppressed", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var fSuppressedTick = t.GetField("_lastLmbSuppressedTick", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var fPhysDown = t.GetField("_physicalLmbDown", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var method = t.GetMethod("MouseHookCallback", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

            IntPtr pStruct = System.Runtime.InteropServices.Marshal.AllocHGlobal(32);
            try
            {
                byte[] zero = new byte[32];
                System.Runtime.InteropServices.Marshal.Copy(zero, 0, pStruct, 32);

                // Scenario 1: Quick paired phantom UP (e.g. 3ms after suppressed phantom DOWN)

                fSuppressed.SetValue(clicker, true);
                fSuppressedTick.SetValue(clicker, now - StopwatchTicks(3));
                fPhysDown.SetValue(clicker, false);

                IntPtr resPaired = (IntPtr)method.Invoke(clicker, new object[] { 0, (IntPtr)WinApi.WM_LBUTTONUP, pStruct })!;
                Assert.Equal((IntPtr)1, resPaired); // Paired phantom UP must be suppressed!
                Assert.False((bool)fSuppressed.GetValue(clicker)!);

                // Scenario 2: Final real UP after button was held down (e.g. 150ms after contact recovery DOWN)

                fSuppressed.SetValue(clicker, true);
                fSuppressedTick.SetValue(clicker, now - StopwatchTicks(150));
                fPhysDown.SetValue(clicker, true);

                IntPtr resFinal = (IntPtr)method.Invoke(clicker, new object[] { 0, (IntPtr)WinApi.WM_LBUTTONUP, pStruct })!;
                Assert.Equal(IntPtr.Zero, resFinal); // Final UP must NOT be suppressed (sent to Windows)!
                Assert.False((bool)fSuppressed.GetValue(clicker)!);
                Assert.False((bool)fPhysDown.GetValue(clicker)!);
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.FreeHGlobal(pStruct);
            }
        }

        [Fact]
        public void AutoClicker_Rmb_Debounce_PairedPhantomUpSuppressed_FinalUpAllowed()
        {
            var settings = new AppSettings
            {
                DebounceEnabled = true,
                DebounceMs = 10
            };
            long now = StopwatchTicks(1000);
            using var clicker = new AutoClicker(settings, () => { }, timestamp: () => now);

            var t = typeof(AutoClicker);
            var fSuppressed = t.GetField("_rmbDownSuppressed", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var fSuppressedTick = t.GetField("_lastRmbSuppressedTick", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var fPhysDown = t.GetField("_physicalRmbDown", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var method = t.GetMethod("MouseHookCallback", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

            IntPtr pStruct = System.Runtime.InteropServices.Marshal.AllocHGlobal(32);
            try
            {
                byte[] zero = new byte[32];
                System.Runtime.InteropServices.Marshal.Copy(zero, 0, pStruct, 32);

                // Quick paired phantom UP on RMB

                fSuppressed.SetValue(clicker, true);
                fSuppressedTick.SetValue(clicker, now - StopwatchTicks(4));
                fPhysDown.SetValue(clicker, false);

                IntPtr resPaired = (IntPtr)method.Invoke(clicker, new object[] { 0, (IntPtr)WinApi.WM_RBUTTONUP, pStruct })!;
                Assert.Equal((IntPtr)1, resPaired);
                Assert.False((bool)fSuppressed.GetValue(clicker)!);

                // Final real UP on RMB

                fSuppressed.SetValue(clicker, true);
                fSuppressedTick.SetValue(clicker, now - StopwatchTicks(120));
                fPhysDown.SetValue(clicker, true);

                IntPtr resFinal = (IntPtr)method.Invoke(clicker, new object[] { 0, (IntPtr)WinApi.WM_RBUTTONUP, pStruct })!;
                Assert.Equal(IntPtr.Zero, resFinal);
                Assert.False((bool)fSuppressed.GetValue(clicker)!);
                Assert.False((bool)fPhysDown.GetValue(clicker)!);
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.FreeHGlobal(pStruct);
            }
        }

        [Fact]
        public void ReceiverScan_PreservesSleepAndDpiWakeDoesNotRestoreCharging()
        {
            using var driver = new MouseDriver(() => 0, () => (false, true));
            driver.RefreshHardwareState();
            uint message = (uint)typeof(MouseDriver).GetField("_monitorMessage",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(driver)!;
            driver.WndProc(IntPtr.Zero, message, (IntPtr)0x4047, (IntPtr)((50 << 8) | 2));
            Assert.True(driver.IsCharging);

            driver.WndProc(IntPtr.Zero, message, IntPtr.Zero, IntPtr.Zero);
            driver.RefreshHardwareState();
            Assert.False(driver.IsConnected);
            Assert.False(driver.IsCharging);
            Assert.Equal(-1, driver.CurrentBattery);

            (int percent, bool charging, bool connected)? wake = null;
            driver.BatteryUpdated += (p, c, online, _) => wake = (p, c, online);
            driver.WndProc(IntPtr.Zero, message, (IntPtr)0x1047, (IntPtr)3);
            Assert.Equal((-1, false, true), wake);
        }

        [Fact]
        public void Hook_SetWindowsHookEx_Check()
        {
            WinApi.LowLevelProc proc = (code, wp, lp) => WinApi.CallNextHookEx(IntPtr.Zero, code, wp, lp);
            IntPtr hMod = WinApi.GetModuleHandle(null);
            IntPtr hook = WinApi.SetWindowsHookEx(WinApi.WH_MOUSE_LL, proc, hMod, 0);
            int err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            if (hook != IntPtr.Zero) WinApi.UnhookWindowsHookEx(hook);
            Assert.True(hook != IntPtr.Zero, $"SetWindowsHookEx failed: error {err}, hMod was {hMod}");
        }

        [Theory]
        [InlineData(0xC0, 0u, 0)]
        [InlineData(WinApi.VK_MBUTTON, WinApi.WM_MBUTTONDOWN, 0)]
        [InlineData(WinApi.VK_XBUTTON1, WinApi.WM_XBUTTONDOWN, 1)]
        [InlineData(WinApi.VK_XBUTTON2, WinApi.WM_XBUTTONDOWN, 2)]
        public void AutoClicker_EscapeKey_CancelsToggleState(int vk, uint mouseDown, int button)
        {
            var settings = new AppSettings { ClickerMode = "Toggle", ClickerTriggerVk = vk };
            using var clicker = new AutoClicker(settings, () => { });
            Assert.True(clicker.NeedsKeyboardHook);

            void PressTrigger()
            {
                if (mouseDown == 0) SendKeyboardHook(clicker, WinApi.WM_KEYDOWN, vk);
                else SendMouseHook(clicker, mouseDown, button: button);
            }

            PressTrigger();
            Assert.True(GetClickerField<bool>(clicker, "_toggleState"));
            SendKeyboardHook(clicker, WinApi.WM_KEYUP, WinApi.VK_ESCAPE);
            SendKeyboardHook(clicker, WinApi.WM_KEYDOWN, WinApi.VK_ESCAPE, WinApi.LLKHF_INJECTED);
            Assert.True(GetClickerField<bool>(clicker, "_toggleState"));

            SendKeyboardHook(clicker, WinApi.WM_SYSKEYDOWN, WinApi.VK_ESCAPE);
            Assert.False(GetClickerField<bool>(clicker, "_toggleState"));
            Assert.True(GetClickerField<bool>(clicker, "_physicalTriggerDown"));
            PressTrigger();
            Assert.False(GetClickerField<bool>(clicker, "_toggleState"));

            if (mouseDown == 0) SendKeyboardHook(clicker, WinApi.WM_KEYUP, vk);
            else SendMouseHook(clicker, mouseDown + 1, button: button);
            PressTrigger();
            Assert.True(GetClickerField<bool>(clicker, "_toggleState"));
        }

        [Fact]
        public void AutoClicker_TriggerKey_TogglesStateCorrectly()
        {
            var settings = new AppSettings
            {
                ClickerEnabled = true,
                ClickerMode = "Toggle",
                ClickerTriggerVk = 0xC0 // ~ / Ё
            };
            using var clicker = new AutoClicker(settings, () => { });

            var t = typeof(AutoClicker);
            var fToggle = t.GetField("_toggleState", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var fPhys = t.GetField("_physicalTriggerDown", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var methodKbd = t.GetMethod("KeyboardHookCallback", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

            IntPtr pStruct = System.Runtime.InteropServices.Marshal.AllocHGlobal(32);
            try
            {
                byte[] kbdData = new byte[32];
                kbdData[0] = 0xC0; // VK_OEM_3
                System.Runtime.InteropServices.Marshal.Copy(kbdData, 0, pStruct, 32);

                // Press 1: toggle ON
                methodKbd.Invoke(clicker, new object[] { 0, (IntPtr)WinApi.WM_KEYDOWN, pStruct });
                Assert.True((bool)fToggle.GetValue(clicker)!);
                Assert.True((bool)fPhys.GetValue(clicker)!);

                // Release key
                methodKbd.Invoke(clicker, new object[] { 0, (IntPtr)WinApi.WM_KEYUP, pStruct });
                Assert.True((bool)fToggle.GetValue(clicker)!, "Toggle state must remain ON after key release");
                Assert.False((bool)fPhys.GetValue(clicker)!, "Physical key is released");

                // Press 2: toggle OFF
                methodKbd.Invoke(clicker, new object[] { 0, (IntPtr)WinApi.WM_KEYDOWN, pStruct });
                Assert.False((bool)fToggle.GetValue(clicker)!, "Toggle state must flip to OFF on 2nd press");
                Assert.True((bool)fPhys.GetValue(clicker)!);

                // Release key
                methodKbd.Invoke(clicker, new object[] { 0, (IntPtr)WinApi.WM_KEYUP, pStruct });
                Assert.False((bool)fToggle.GetValue(clicker)!);
                Assert.False((bool)fPhys.GetValue(clicker)!);
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.FreeHGlobal(pStruct);
            }
        }

        [Theory]
        [InlineData("Hold")]
        [InlineData("Toggle")]
        public void AutoClicker_HoldAndToggle_RequiresPhysicalLmbToShoot(string mode)
        {
            var settings = new AppSettings { ClickerMode = mode };
            using var clicker = new AutoClicker(settings, () => { }, _ => { }, _ => true);
            SetClickerField(clicker, "_running", true);

            SendMouseHook(clicker, WinApi.WM_LBUTTONDOWN);
            Assert.False(clicker.ShouldClick());
            SendMouseHook(clicker, WinApi.WM_LBUTTONUP);

            SendKeyboardHook(clicker, WinApi.WM_KEYDOWN, settings.ClickerTriggerVk);
            Assert.False(clicker.ShouldClick());
            SendMouseHook(clicker, WinApi.WM_LBUTTONDOWN, WinApi.LLMHF_INJECTED);
            Assert.False(clicker.ShouldClick());

            SendMouseHook(clicker, WinApi.WM_LBUTTONDOWN);
            Assert.True(clicker.ShouldClick());
            SendKeyboardHook(clicker, WinApi.WM_KEYUP, settings.ClickerTriggerVk);
            Assert.Equal(mode == "Toggle", clicker.ShouldClick());
            SendMouseHook(clicker, WinApi.WM_LBUTTONUP);
            Assert.False(clicker.ShouldClick());
        }

        [Fact]
        public void AutoClicker_MiddleButton_TriggersCorrectly()
        {
            var settings = new AppSettings
            {
                ClickerEnabled = true,
                ClickerMode = "Toggle",
                ClickerTriggerVk = WinApi.VK_MBUTTON
            };
            using var clicker = new AutoClicker(settings, () => { });

            var t = typeof(AutoClicker);
            var fToggle = t.GetField("_toggleState", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var fPhys = t.GetField("_physicalTriggerDown", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var method = t.GetMethod("MouseHookCallback", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

            IntPtr pStruct = System.Runtime.InteropServices.Marshal.AllocHGlobal(32);
            try
            {
                byte[] data = new byte[32]; // flags at offset 12 = 0 (isPhysical)
                System.Runtime.InteropServices.Marshal.Copy(data, 0, pStruct, 32);

                // MButton Down -> toggles ON, sets physical trigger
                method.Invoke(clicker, new object[] { 0, (IntPtr)WinApi.WM_MBUTTONDOWN, pStruct });
                Assert.True((bool)fToggle.GetValue(clicker)!);
                Assert.True((bool)fPhys.GetValue(clicker)!);

                // MButton Up -> releases physical trigger, toggle remains ON
                method.Invoke(clicker, new object[] { 0, (IntPtr)WinApi.WM_MBUTTONUP, pStruct });
                Assert.True((bool)fToggle.GetValue(clicker)!);
                Assert.False((bool)fPhys.GetValue(clicker)!);

                // MButton Down 2nd time -> toggles OFF
                method.Invoke(clicker, new object[] { 0, (IntPtr)WinApi.WM_MBUTTONDOWN, pStruct });
                Assert.False((bool)fToggle.GetValue(clicker)!);
                Assert.True((bool)fPhys.GetValue(clicker)!);

                // MButton Up -> releases physical trigger
                method.Invoke(clicker, new object[] { 0, (IntPtr)WinApi.WM_MBUTTONUP, pStruct });
                Assert.False((bool)fToggle.GetValue(clicker)!);
                Assert.False((bool)fPhys.GetValue(clicker)!);
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.FreeHGlobal(pStruct);
            }
        }

        [Fact]
        public void AutoClicker_RaceCondition_PreservesPhysicalLmbDownWithin80ms()
        {
            var settings = new AppSettings { ClickerMode = "Toggle" };
            long now = StopwatchTicks(1000);
            using var clicker = new AutoClicker(settings, () => { }, _ => { }, _ => false, () => now);
            SetClickerField(clicker, "_running", true);

            SendKeyboardHook(clicker, WinApi.WM_KEYDOWN, settings.ClickerTriggerVk);
            SendMouseHook(clicker, WinApi.WM_LBUTTONDOWN);
            now += StopwatchTicks(80);
            Assert.True(clicker.ShouldClick());

            now += StopwatchTicks(1);
            Assert.False(clicker.ShouldClick());
            Assert.False(GetClickerField<bool>(clicker, "_physicalLmbDown"));
        }

        [Theory]
        [InlineData(WinApi.VK_MBUTTON, WinApi.WM_MBUTTONDOWN, 0)]
        [InlineData(WinApi.VK_XBUTTON1, WinApi.WM_XBUTTONDOWN, 1)]
        [InlineData(WinApi.VK_XBUTTON2, WinApi.WM_XBUTTONDOWN, 2)]
        public void AutoClicker_RecoversMouseTriggerAfterLostUp(int vk, uint down, int button)
        {
            long now = StopwatchTicks(1000);
            var settings = new AppSettings { ClickerTriggerVk = vk };
            using var clicker = new AutoClicker(settings, () => { }, _ => { },
                key => key == WinApi.VK_LBUTTON, () => now);
            SetClickerField(clicker, "_running", true);
            SendMouseHook(clicker, WinApi.WM_LBUTTONDOWN);
            SendMouseHook(clicker, down, button: button);

            now += StopwatchTicks(79);
            Assert.True(clicker.ShouldClick());
            now += StopwatchTicks(2);
            Assert.False(clicker.ShouldClick());
            Assert.False(GetClickerField<bool>(clicker, "_physicalTriggerDown"));
        }

        [Fact]
        public void AutoClicker_PhysicalExtendedKeyIsAcceptedAndInjectedKeyIsIgnored()
        {
            Assert.Equal(0x10u, WinApi.LLKHF_INJECTED);
            var settings = new AppSettings { ClickerMode = "Toggle", ClickerTriggerVk = 0xA3 };
            using var clicker = new AutoClicker(settings, () => { });

            SendKeyboardHook(clicker, WinApi.WM_KEYDOWN, settings.ClickerTriggerVk, 0x11);
            Assert.False(GetClickerField<bool>(clicker, "_toggleState"));
            SendKeyboardHook(clicker, WinApi.WM_KEYDOWN, settings.ClickerTriggerVk, 0x01);
            Assert.True(GetClickerField<bool>(clicker, "_toggleState"));
            SendKeyboardHook(clicker, WinApi.WM_KEYUP, settings.ClickerTriggerVk, 0x11);
            Assert.True(GetClickerField<bool>(clicker, "_physicalTriggerDown"));
            SendKeyboardHook(clicker, WinApi.WM_KEYUP, settings.ClickerTriggerVk, 0x01);
            Assert.False(GetClickerField<bool>(clicker, "_physicalTriggerDown"));
        }

        [Fact]
        public void AutoClicker_FiveClicksWithoutInjectedEventsStopsAndRequestsHookReset()
        {
            var settings = new AppSettings { ClickerMode = "Toggle" };
            var sent = new List<uint>();
            using var clicker = new AutoClicker(settings, () => { }, sent.Add, _ => true);
            SetClickerField(clicker, "_running", true);
            SetClickerField(clicker, "_isClicking", true);
            SendKeyboardHook(clicker, WinApi.WM_KEYDOWN, settings.ClickerTriggerVk);
            SendMouseHook(clicker, WinApi.WM_LBUTTONDOWN);

            for (int i = 0; i < 4; i++) clicker.CheckMouseHookDelivery();
            SendMouseHook(clicker, WinApi.WM_LBUTTONUP, WinApi.LLMHF_INJECTED);
            clicker.CheckMouseHookDelivery();
            Assert.True(clicker.ShouldClick());

            for (int i = 0; i < 4; i++) clicker.CheckMouseHookDelivery();
            Assert.True(clicker.IsClicking);
            Assert.False(GetClickerField<bool>(clicker, "_mouseHookNeedsReset"));
            SetClickerField(clicker, "_isButtonDown", true);

            clicker.CheckMouseHookDelivery();
            Assert.False(clicker.IsClicking);
            Assert.False(GetClickerField<bool>(clicker, "_physicalLmbDown"));
            Assert.False(GetClickerField<bool>(clicker, "_toggleState"));
            Assert.True(GetClickerField<bool>(clicker, "_mouseHookNeedsReset"));
            Assert.Equal(new[] { WinApi.MOUSEEVENTF_LEFTUP }, sent);
        }

        [Fact]
        public void AutoClicker_RejectsClicksWhenNativeMouseHookIsMissing()
        {
            var settings = new AppSettings { ClickerMode = "Toggle" };
            using var clicker = new AutoClicker(settings, () => { }, isKeyDown: _ => true);
            SetClickerField(clicker, "_running", true);
            SendKeyboardHook(clicker, WinApi.WM_KEYDOWN, settings.ClickerTriggerVk);
            SendMouseHook(clicker, WinApi.WM_LBUTTONDOWN);
            Assert.False(clicker.ShouldClick());
        }

        [Theory]
        [InlineData(WinApi.WM_LBUTTONDOWN, WinApi.WM_LBUTTONUP)]
        [InlineData(WinApi.WM_RBUTTONDOWN, WinApi.WM_RBUTTONUP)]
        public void AutoClicker_DebounceUsesStopwatchTicksAndPreservesFinalUp(uint down, uint up)
        {
            long now = StopwatchTicks(1000);
            var settings = new AppSettings { DebounceEnabled = true, DebounceMs = 5 };
            using var clicker = new AutoClicker(settings, () => { }, timestamp: () => now);

            Assert.Equal(IntPtr.Zero, SendMouseHook(clicker, down));
            now += StopwatchTicks(20);
            Assert.Equal(IntPtr.Zero, SendMouseHook(clicker, up));
            now += StopwatchTicks(4.5);
            Assert.Equal(new IntPtr(1), SendMouseHook(clicker, down));
            now += StopwatchTicks(9);
            Assert.Equal(new IntPtr(1), SendMouseHook(clicker, up));

            now += StopwatchTicks(1);
            Assert.Equal(IntPtr.Zero, SendMouseHook(clicker, down));
            now += StopwatchTicks(20);
            Assert.Equal(IntPtr.Zero, SendMouseHook(clicker, up));
            now += StopwatchTicks(4.5);
            Assert.Equal(new IntPtr(1), SendMouseHook(clicker, down));
            now += StopwatchTicks(120);
            Assert.Equal(IntPtr.Zero, SendMouseHook(clicker, up));
        }

        [Theory]
        [InlineData(false, 2L, 2L)]
        [InlineData(true, 1L, 0L)]
        public async Task AutoClicker_PublishesChangesThatArriveDuringDispatch(bool reset, long total, long session)
        {
            using var firstDispatch = new ManualResetEventSlim();
            using var resumeDispatch = new ManualResetEventSlim();
            var latest = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var clicker = new AutoClicker(new AppSettings(), () => { });
            int calls = 0;

            clicker.ClicksChanged += (totalLmb, _, sessionLmb, _) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    firstDispatch.Set();
                    resumeDispatch.Wait(5000);
                }
                if (totalLmb == total && sessionLmb == session)
                    latest.TrySetResult(true);
            };

            SendMouseHook(clicker, WinApi.WM_LBUTTONDOWN);
            try
            {
                Assert.True(firstDispatch.Wait(3000));
                if (reset) clicker.ResetSessionClicks();
                else
                {
                    SendMouseHook(clicker, WinApi.WM_LBUTTONUP);
                    SendMouseHook(clicker, WinApi.WM_LBUTTONDOWN);
                }
                Assert.Equal(1, Volatile.Read(ref calls));
            }
            finally { resumeDispatch.Set(); }

            Assert.True(await latest.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(2, Volatile.Read(ref calls));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AutoClicker_AtOneCpsStopsDuringUpInterval(bool releaseTrigger)
        {
            using var clickSent = new ManualResetEventSlim();
            using var stopped = new ManualResetEventSlim();
            var settings = new AppSettings { ClickerCps = 1 };
            using var clicker = new AutoClicker(settings, () => { }, _ => { }, _ => true);
            clicker.ClickPerformed += () => clickSent.Set();
            clicker.StateChanged += active => { if (!active) stopped.Set(); };
            clicker.Start();

            SendKeyboardHook(clicker, WinApi.WM_KEYDOWN, settings.ClickerTriggerVk);
            SendMouseHook(clicker, WinApi.WM_LBUTTONDOWN);
            Assert.True(clickSent.Wait(3000));
            Assert.True(clicker.IsClicking);
            if (releaseTrigger) SendKeyboardHook(clicker, WinApi.WM_KEYUP, settings.ClickerTriggerVk);
            else SendMouseHook(clicker, WinApi.WM_LBUTTONUP);

            Assert.True(stopped.Wait(450));
            Assert.False(clicker.IsClicking);
        }

        [Fact]
        public void AutoClicker_SyntheticUpDoesNotEndPhysicalHold()
        {
            long now = StopwatchTicks(1000);
            using var secondClick = new ManualResetEventSlim();
            int releases = 0;
            var settings = new AppSettings { ClickerMode = "Toggle", ClickerCps = 60 };
            using var clicker = new AutoClicker(settings, () => { }, flags =>
            {
                if (flags != WinApi.MOUSEEVENTF_LEFTUP) return;
                Interlocked.Add(ref now, StopwatchTicks(150));
                if (Interlocked.Increment(ref releases) == 2) secondClick.Set();
            }, _ => false, () => Interlocked.Read(ref now));
            clicker.Start();

            SendKeyboardHook(clicker, WinApi.WM_KEYDOWN, settings.ClickerTriggerVk);
            SendMouseHook(clicker, WinApi.WM_LBUTTONDOWN);
            Assert.True(secondClick.Wait(3000));
            SendMouseHook(clicker, WinApi.WM_LBUTTONUP);
            Assert.True(SpinWait.SpinUntil(() => !clicker.IsClicking, 450));
        }

        [Fact]
        public async Task AutoClicker_DisposeReturnsWhenClickThreadIsBlocked()
        {
            using var entered = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            using var released = new ManualResetEventSlim();
            var settings = new AppSettings();
            using var clicker = new AutoClicker(settings, () => { }, flags =>
            {
                if (flags == WinApi.MOUSEEVENTF_LEFTDOWN)
                {
                    entered.Set();
                    resume.Wait(5000);
                }
                else released.Set();
            }, _ => true);
            clicker.Start();

            SendKeyboardHook(clicker, WinApi.WM_KEYDOWN, settings.ClickerTriggerVk);
            SendMouseHook(clicker, WinApi.WM_LBUTTONDOWN);
            try
            {
                Assert.True(entered.Wait(3000));
                await Task.Run(clicker.Dispose).WaitAsync(TimeSpan.FromSeconds(4));
                Assert.True(GetClickerField<Thread>(clicker, "_clickThread").IsAlive);
            }
            finally { resume.Set(); }
            Assert.True(released.Wait(3000));
            Assert.True(GetClickerField<Thread>(clicker, "_clickThread").Join(3000));
        }

        private static long StopwatchTicks(double milliseconds) =>
            (long)(milliseconds * Stopwatch.Frequency / 1000);

        private static T GetClickerField<T>(AutoClicker clicker, string name) =>
            (T)typeof(AutoClicker).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(clicker)!;

        private static void SetClickerField(AutoClicker clicker, string name, object value) =>
            typeof(AutoClicker).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(clicker, value);

        private static IntPtr SendMouseHook(AutoClicker clicker, uint message, uint flags = 0, int button = 0) =>
            SendHook(clicker, "MouseHookCallback", message, 0, button << 16, (int)flags);

        private static void SendKeyboardHook(AutoClicker clicker, uint message, int vk, uint flags = 0) =>
            SendHook(clicker, "KeyboardHookCallback", message, vk, (int)flags, 0);

        private static IntPtr SendHook(AutoClicker clicker, string name, uint message, int vk, int data, int mouseFlags)
        {
            IntPtr payload = Marshal.AllocHGlobal(32);
            try
            {
                Marshal.Copy(new byte[32], 0, payload, 32);
                Marshal.WriteInt32(payload, 0, vk);
                Marshal.WriteInt32(payload, 8, data);
                Marshal.WriteInt32(payload, 12, mouseFlags);
                var callback = typeof(AutoClicker).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!;
                return (IntPtr)callback.Invoke(clicker, new object[] { 0, (IntPtr)message, payload })!;
            }
            finally
            {
                Marshal.FreeHGlobal(payload);
            }
        }
    }
}
