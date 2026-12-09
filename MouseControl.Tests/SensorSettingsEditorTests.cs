using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MouseControl.Models;
using MouseControl.Services;
using Xunit;

namespace MouseControl.Tests
{
    public class SensorSettingsEditorTests
    {
        [Fact]
        public void EditingDoesNotLeakIntoSavedSettings()
        {
            var settings = new AppSettings();
            var editor = new SensorSettingsEditor(settings, () => { });
            editor.Draft.SensorDpiStages[1] = 2400;
            editor.Draft.SensorActiveDpiStage = 4;
            var saved = AppSettings.FromJson(JsonSerializer.Serialize(settings));
            Assert.Equal(800, saved.SensorDpiStages[1]);
            Assert.Equal(2, saved.SensorActiveDpiStage);
        }

        [Fact]
        public async Task FailedSend_PreservesConfirmedValuesAndDraft()
        {
            var settings = new AppSettings();
            int saves = 0;
            var editor = new SensorSettingsEditor(settings, () => saves++);
            editor.Draft.SensorDpiStages[1] = 2400;
            var result = await editor.ApplyAsync(4, _ => false);
            Assert.Null(result);
            Assert.Equal(800, settings.SensorDpiStages[1]);
            Assert.Equal(2, settings.SensorActiveDpiStage);
            Assert.Equal(2400, editor.Draft.SensorDpiStages[1]);
            Assert.Equal(0, saves);
        }

        [Fact]
        public async Task SuccessfulSend_PersistsExactlyTheSentSnapshot()
        {
            var settings = new AppSettings { ClickerCps = 47 };
            AppSettings? persisted = null;
            var editor = new SensorSettingsEditor(settings,
                () => persisted = AppSettings.FromJson(JsonSerializer.Serialize(settings)));
            editor.Draft.SensorDpiStages[1] = 2400;
            var result = await editor.ApplyAsync(4, snapshot =>
            {
                Assert.Equal(2400, snapshot.SensorDpiStages[1]);
                Assert.Equal(4, snapshot.SensorActiveDpiStage);
                return true;
            });
            Assert.NotNull(result);
            Assert.NotNull(persisted);
            Assert.Equal(2400, persisted!.SensorDpiStages[1]);
            Assert.Equal(4, persisted.SensorActiveDpiStage);
            Assert.Equal(47, settings.ClickerCps);
            editor.Draft.SensorDpiStages[1] = 3200;
            result!.SensorDpiColors[0] = "#123456";
            Assert.Equal(2400, settings.SensorDpiStages[1]);
            Assert.Equal("#FFFF00", settings.SensorDpiColors[0]);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Reset_OnlyChangesSettingsAfterSuccess(bool success)
        {
            var settings = new AppSettings { SensorActiveDpiStage = 4, ClickerCps = 47 };
            settings.SensorDpiStages[0] = 2400;
            int saves = 0;
            var editor = new SensorSettingsEditor(settings, () => saves++);
            var result = await editor.ResetAsync(_ => success);
            Assert.Equal(success, result != null);
            Assert.Equal(success ? 400 : 2400, settings.SensorDpiStages[0]);
            Assert.Equal(success ? 1 : 4, settings.SensorActiveDpiStage);
            Assert.Equal(47, settings.ClickerCps);
            Assert.Equal(success ? 1 : 0, saves);
        }

        [Fact]
        public async Task PartialApply_ReportsPartialWriteAndKeepsDraftAndSavedConfiguration()
        {
            var settings = new AppSettings();
            var editor = new SensorSettingsEditor(settings, () => throw new InvalidOperationException("Unexpected save"));
            editor.Draft.SensorDpiStages[1] = 2400;
            var result = await editor.ApplyDetailedAsync(3, _ => SensorApplyStatus.PartialFailure);

            Assert.Equal(SensorApplyStatus.PartialFailure, result.Status);
            Assert.Null(result.AppliedSettings);
            Assert.Equal(800, settings.SensorDpiStages[1]);
            Assert.Equal(2, settings.SensorActiveDpiStage);
            Assert.Equal(2400, editor.Draft.SensorDpiStages[1]);
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task HardwareDpiChangeDuringWriteWinsOverApplyOrReset(bool reset, bool publishDuringWrite)
        {
            using var entered = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            var settings = new AppSettings();
            AppSettings? persisted = null;
            var editor = new SensorSettingsEditor(settings, () => persisted = settings.CreateSensorSnapshot());
            editor.Draft.SensorDpiStages[1] = 2400;
            int sentStage = 0;
            SensorApplyStatus Send(AppSettings snapshot)
            {
                sentStage = snapshot.SensorActiveDpiStage;
                entered.Set();
                return resume.Wait(5000) ? SensorApplyStatus.Succeeded : SensorApplyStatus.FailedBeforeWrite;
            }

            var write = reset ? editor.ResetDetailedAsync(Send) : editor.ApplyDetailedAsync(4, Send);
            long version = 0;
            try
            {
                Assert.True(entered.Wait(3000));
                Assert.Equal(reset ? 1 : 4, sentStage);
                editor.ObserveHardwareDpiStage(3);
                version = editor.ObserveHardwareDpiStage(2);
                if (publishDuringWrite) Assert.True(editor.PublishHardwareDpiStage(version));
            }
            finally { resume.Set(); }

            var result = await write;
            Assert.Equal(SensorApplyStatus.Succeeded, result.Status);
            Assert.Equal(2, result.AppliedSettings!.SensorActiveDpiStage);
            Assert.Equal(2, persisted!.SensorActiveDpiStage);
            Assert.Equal(reset ? 800 : 2400, persisted.SensorDpiStages[1]);
            Assert.False(editor.PublishHardwareDpiStage(version - 1));
            if (!publishDuringWrite) Assert.True(editor.PublishHardwareDpiStage(version));
        }

        [Fact]
        public async Task QueuedDpiEventFromBeforeApplyCannotOverrideTheAppliedStage()
        {
            var settings = new AppSettings();
            var editor = new SensorSettingsEditor(settings, () => { });
            long version = editor.ObserveHardwareDpiStage(3);

            Assert.NotNull(await editor.ApplyAsync(4, _ => true));
            Assert.False(editor.PublishHardwareDpiStage(version));
            Assert.Equal(4, settings.SensorActiveDpiStage);
        }

        [Fact]
        public void SelectingTheSavedStageIsOnlyAnEditWhenTheDraftDiffers()
        {
            var settings = new AppSettings();
            var editor = new SensorSettingsEditor(settings, () => { });
            Assert.False(editor.HasEdits(2));
            Assert.True(editor.HasEdits(3));
            Assert.False(editor.HasEdits(2));
            editor.Draft.SensorDpiStages[1] = 2400;
            Assert.True(editor.HasEdits(2));
            editor.Draft.SensorDpiStages[1] = settings.SensorDpiStages[1];
            Assert.False(editor.HasEdits(2));
        }

        [Fact]
        public async Task TransportException_DoesNotCommitOrDiscardEdits()
        {
            var settings = new AppSettings();
            var editor = new SensorSettingsEditor(settings, () => throw new Exception("Must not save"));
            editor.Draft.SensorDpiStages[1] = 2400;
            Assert.Null(await editor.ApplyAsync(4, _ => throw new InvalidOperationException("Connection lost")));
            Assert.Equal(800, settings.SensorDpiStages[1]);
            Assert.Equal(2400, editor.Draft.SensorDpiStages[1]);
        }
    }
}
