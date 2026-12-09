using NAudio.Wave;
using SesKayit.Core;
using Xunit;

namespace SesKayit.WindowsTests;

public class RecordingStartTests
{
    private static readonly ObservedDevice[] Devices = [
        new("speakers", "Hoparlör", false, true, false),
        new("default-mic", "Dahili mikrofon", true, true, false),
        new("idle-usb-mic", "USB mikrofon", true, false, false)
    ];
    private static ActivitySnapshot EmptyActivity => new([], [], [], []);

    [Fact]
    public Task FirstClickIsKeptWhileInitialDevicesLoadEvenIfActivityScanNeverFinishes() => OnUiThread(async () =>
    {
        var catalog = new TaskCompletionSource<ObservedDevice[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var activity = new TaskCompletionSource<ActivitySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<RecordingRequest>();
        int reads = 0;
        string directory = Path.Combine(Path.GetTempPath(), "vocrec-start-" + Guid.NewGuid().ToString("N"));
        using var form = new MainForm(() => { reads++; return catalog.Task; }, () => activity.Task,
            request => { requests.Add(request); return new FakeSession(request); }, Path.Combine(directory, "settings.json"));
        try
        {
            var deviceRefresh = form.RefreshChannelsAsync();
            var activityRefresh = form.RefreshActivitiesAsync();
            var firstClick = form.StartAsync();
            Assert.False(firstClick.IsCompleted);
            catalog.SetResult(Devices);
            await Task.WhenAll(deviceRefresh, firstClick).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, reads); // Reuse the in-flight device read, rather than starting another scan.
            var request = Assert.Single(requests);
            Assert.True(request.Sources.Select(s => s.Id).ToHashSet().SetEquals(Devices.Select(d => d.Id)));
            Assert.False(activityRefresh.IsCompleted);
            await form.StopAsync();
            activity.SetResult(EmptyActivity);
            await activityRefresh;
        }
        finally { catalog.TrySetResult(Devices); activity.TrySetResult(EmptyActivity); if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    });

    [Fact]
    public Task ExistingSourcesStartImmediatelyDuringAnotherDeviceAndActivityRefresh() => OnUiThread(async () =>
    {
        int reads = 0;
        var nextDevices = new TaskCompletionSource<ObservedDevice[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var activity = new TaskCompletionSource<ActivitySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<RecordingRequest>();
        string directory = Path.Combine(Path.GetTempPath(), "vocrec-start-" + Guid.NewGuid().ToString("N"));
        using var form = new MainForm(() => ++reads == 1 ? Task.FromResult(Devices) : nextDevices.Task, () => activity.Task,
            request => { requests.Add(request); return new FakeSession(request); }, Path.Combine(directory, "settings.json"));
        try
        {
            await form.RefreshChannelsAsync();
            var refresh = form.RefreshChannelsAsync();
            Assert.False(refresh.IsCompleted);
            await form.StartAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Single(requests);
            Assert.False(nextDevices.Task.IsCompleted);
            Assert.False(activity.Task.IsCompleted);
            nextDevices.SetResult(Devices);
            await refresh;
            await form.StopAsync();
        }
        finally { nextDevices.TrySetResult(Devices); activity.TrySetResult(EmptyActivity); if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    });

    [Fact]
    public Task RepeatedClicksDuringStartupDoNotCreateDuplicateRecordings() => OnUiThread(async () =>
    {
        var catalog = new TaskCompletionSource<ObservedDevice[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<RecordingRequest>();
        string directory = Path.Combine(Path.GetTempPath(), "vocrec-start-" + Guid.NewGuid().ToString("N"));
        using var form = new MainForm(() => catalog.Task, () => Task.FromResult(EmptyActivity),
            request => { requests.Add(request); return new FakeSession(request); }, Path.Combine(directory, "settings.json"));
        try
        {
            var firstClick = form.StartAsync();
            await form.StartAsync();
            catalog.SetResult(Devices);
            await firstClick.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Single(requests);
            await form.StopAsync();
        }
        finally { catalog.TrySetResult(Devices); if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    });

    [Fact]
    public Task ElapsedCounterTracksMediaFramesFreezesAfterStopAndResetsOnRestart() => OnUiThread(async () =>
    {
        FakeSession? recording = null;
        string directory = Path.Combine(Path.GetTempPath(), "vocrec-clock-" + Guid.NewGuid().ToString("N"));
        using var form = new MainForm(() => Task.FromResult(Devices), () => Task.FromResult(EmptyActivity),
            request => recording = new FakeSession(request), Path.Combine(directory, "settings.json"));
        try
        {
            var clock = Assert.IsType<Label>(Descendants(form).Single(c => c.AccessibleName == "Kayıt süresi"));
            await form.StartAsync();
            Assert.Equal("00:00:00", clock.Text);
            var mixer = recording!.Mixer;
            await Task.Run(() => { var pcm = new byte[48000 * 4 * 2]; Assert.Equal(pcm.Length, mixer.Read(pcm, 0, pcm.Length)); });
            await form.RefreshRecordingStatusAsync();
            Assert.Equal("00:00:02", clock.Text);
            await form.StopAsync();
            await Task.Delay(1100);
            Assert.Equal("00:00:02", clock.Text);
            await form.StartAsync();
            Assert.Equal("00:00:00", clock.Text);
            await form.StopAsync();
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    });

    [Theory]
    [InlineData(1f)]
    [InlineData(1.25f)]
    [InlineData(1.5f)]
    [InlineData(2f)]
    public Task LargerClockAndHeaderFontsStayReadableAtMinimumWindowSize(float scale) => OnUiThread(() =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "vocrec-layout-" + Guid.NewGuid().ToString("N"));
        using var form = new MainForm(() => Task.FromResult(Devices), () => Task.FromResult(EmptyActivity),
            request => new FakeSession(request), Path.Combine(directory, "settings.json"));
        form.ShowInTaskbar = false;
        form.Show(); form.Size = form.MinimumSize;
        var controls = Descendants(form).ToArray();
        var clock = Assert.IsType<Label>(controls.Single(c => c.AccessibleName == "Kayıt süresi"));
        var title = Assert.IsType<Label>(controls.Single(c => c.AccessibleName == "Uygulama başlığı"));
        var tagline = Assert.IsType<Label>(controls.Single(c => c.AccessibleName == "Uygulama açıklaması"));
        using var clockFont = new Font(clock.Font.FontFamily, clock.Font.Size * scale, clock.Font.Style);
        using var titleFont = new Font(title.Font.FontFamily, title.Font.Size * scale, title.Font.Style);
        using var taglineFont = new Font(tagline.Font.FontFamily, tagline.Font.Size * scale, tagline.Font.Style);
        clock.Font = clockFont; title.Font = titleFont; tagline.Font = taglineFont;
        clock.Text = "123:45:56"; form.PerformLayout();
        foreach (var label in new[] { clock, title, tagline })
        {
            Assert.False(label.AutoEllipsis);
            Assert.True(label.ClientSize.Width >= label.PreferredSize.Width, $"Text width: {label.AccessibleName} ({scale}) actual={label.ClientSize} preferred={label.PreferredSize}");
            Assert.True(label.ClientSize.Height >= label.PreferredSize.Height, $"Text height: {label.AccessibleName} ({scale}) actual={label.ClientSize} preferred={label.PreferredSize}");
            Assert.True(form.ClientRectangle.Contains(form.RectangleToClient(label.RectangleToScreen(label.ClientRectangle))));
        }
        Assert.True(tagline.Top >= title.Bottom + 3);
        form.Close();
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
        return Task.CompletedTask;
    });

    [Fact]
    public Task StyledQualitySelectionControlsRecordingAndPersists() => OnUiThread(async () =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "vocrec-quality-" + Guid.NewGuid().ToString("N"));
        string settingsFile = Path.Combine(directory, "settings.json");
        var requests = new List<RecordingRequest>();
        try
        {
            using (var form = new MainForm(() => Task.FromResult(Devices), () => Task.FromResult(EmptyActivity),
                request => { requests.Add(request); return new FakeSession(request); }, settingsFile))
            {
                form.ShowInTaskbar = false; form.Show(); await form.RefreshChannelsAsync();
                var selector = Descendants(form).Single(c => c.AccessibleName == "Kayıt ses kalitesi");
                selector.AccessibilityObject.Value = "128 kb/sn · Konuşma";
                await form.StartAsync();
                Assert.Equal(128000, Assert.Single(requests).Bitrate);
                await form.StopAsync(); form.Close();
            }
            using var restored = new MainForm(() => Task.FromResult(Devices), () => Task.FromResult(EmptyActivity),
                request => new FakeSession(request), settingsFile);
            Assert.Equal("128 kb/sn · Konuşma", Descendants(restored).Single(c => c.AccessibleName == "Kayıt ses kalitesi").AccessibilityObject.Value);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    });

    [Fact]
    public Task OutputFoldersSurviveCloseWithIncompleteLlmSettings() => OnUiThread(() =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "vocrec-folders-" + Guid.NewGuid().ToString("N"));
        string file = Path.Combine(directory, "settings.json");
        try
        {
            using (var form = new MainForm(() => Task.FromResult(Devices), () => Task.FromResult(EmptyActivity), request => new FakeSession(request), file))
            {
                form.ShowInTaskbar = false; form.Show();
                Descendants(form).OfType<Button>().Single(c => c.Name == "ProcessingTab").PerformClick();
                var controls = Descendants(form).ToArray();
                ((TextBox)controls.Single(c => c.AccessibleName == "STT metin çıktı klasörü")).Text = Path.Combine(directory, "custom-text");
                ((TextBox)controls.Single(c => c.AccessibleName == "LLM özet çıktı klasörü")).Text = Path.Combine(directory, "custom-summary");
                ((TextBox)controls.Single(c => c.AccessibleName == "Servis URL")).Text = "incomplete-url";
                Assert.NotNull(form.Icon);
                form.Close(); // No explicit save click: this reproduced the reported bug.
            }
            using var restored = new MainForm(() => Task.FromResult(Devices), () => Task.FromResult(EmptyActivity), request => new FakeSession(request), file);
            var restoredControls = Descendants(restored).ToArray();
            Assert.Equal(Path.Combine(directory, "custom-text"), restoredControls.Single(c => c.AccessibleName == "STT metin çıktı klasörü").Text);
            Assert.Equal(Path.Combine(directory, "custom-summary"), restoredControls.Single(c => c.AccessibleName == "LLM özet çıktı klasörü").Text);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task MultipleLlmProfilesPersistSelectionAndSeparateEncryptedTokens() => OnUiThread(() =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "vocrec-profiles-" + Guid.NewGuid().ToString("N"));
        string file = Path.Combine(directory, "settings.json");
        try
        {
            using (var form = new MainForm(() => Task.FromResult(Devices), () => Task.FromResult(EmptyActivity), request => new FakeSession(request), file))
            {
                form.ShowInTaskbar = false; form.Show();
                Descendants(form).OfType<Button>().Single(c => c.Name == "ProcessingTab").PerformClick();
                void Set(string label, string value) => ((TextBox)Descendants(form).Single(c => c.AccessibleName == label)).Text = value;
                Set("STT metin çıktı klasörü", Path.Combine(directory, "text"));
                Set("LLM özet çıktı klasörü", Path.Combine(directory, "summary"));
                Set("Profil adı", "Yerel Qwen"); Set("Servis URL", "http://localhost:8000"); Set("Model", "qwen-a");
                Set("Bearer token · isteğe bağlı", "fake-token-a"); Set("Özet prompt", "Birinci prompt");
                Descendants(form).OfType<Button>().Single(c => c.Text == "Ayarları kaydet").PerformClick();
                Descendants(form).OfType<Button>().Single(c => c.Name == "AddLlmProfile").PerformClick();
                Set("Profil adı", "Uzak GLM"); Set("Servis URL", "https://example.test/v1"); Set("Model", "glm-b");
                Set("Bearer token · isteğe bağlı", "fake-token-b"); Set("Özet prompt", "İkinci prompt");
                Descendants(form).OfType<Button>().Single(c => c.Text == "Ayarları kaydet").PerformClick();
                var picker = Descendants(form).Single(c => c.AccessibleName == "Kayıtlı LLM profili");
                picker.AccessibilityObject.Value = "Yerel Qwen";
                Assert.Equal("qwen-a", Descendants(form).Single(c => c.AccessibleName == "Model").Text);
                Assert.Equal("fake-token-a", Descendants(form).Single(c => c.AccessibleName == "Bearer token · isteğe bağlı").Text);
                form.Close();
            }
            string json = File.ReadAllText(file);
            Assert.DoesNotContain("fake-token-a", json); Assert.DoesNotContain("fake-token-b", json);
            using var restored = new MainForm(() => Task.FromResult(Devices), () => Task.FromResult(EmptyActivity), request => new FakeSession(request), file);
            var controls = Descendants(restored).ToArray();
            var profiles = (StudioChoice)controls.Single(c => c.AccessibleName == "Kayıtlı LLM profili");
            Assert.Equal(2, profiles.Items.Count); Assert.Equal("Yerel Qwen", profiles.AccessibilityObject.Value);
            Assert.Equal("Birinci prompt", controls.Single(c => c.AccessibleName == "Özet prompt").Text);
            profiles.AccessibilityObject.Value = "Uzak GLM";
            Assert.Equal("glm-b", controls.Single(c => c.AccessibleName == "Model").Text);
            Assert.Equal("fake-token-b", controls.Single(c => c.AccessibleName == "Bearer token · isteğe bağlı").Text);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task LegacySingleLlmSettingsMigrateToDefaultProfile() => OnUiThread(() =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "vocrec-legacy-" + Guid.NewGuid().ToString("N"));
        string file = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);
        try
        {
            var legacy = new PostProcessingSettings { TranscriptFolder = Path.Combine(directory, "texts"), SummaryFolder = Path.Combine(directory, "summaries"), LlmUrl = "http://localhost", LlmModel = "legacy-model", LlmPrompt = "Eski prompt", ProtectedLlmBearerToken = LlmTokenProtection.Protect("legacy-fake-token") };
            File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(new { Processing = legacy }));
            using var form = new MainForm(() => Task.FromResult(Devices), () => Task.FromResult(EmptyActivity), request => new FakeSession(request), file);
            var controls = Descendants(form).ToArray();
            var picker = (StudioChoice)controls.Single(c => c.AccessibleName == "Kayıtlı LLM profili");
            Assert.Single(picker.Items); Assert.Equal("Varsayılan", picker.AccessibilityObject.Value);
            Assert.Equal("legacy-model", controls.Single(c => c.AccessibleName == "Model").Text);
            Assert.Equal("legacy-fake-token", controls.Single(c => c.AccessibleName == "Bearer token · isteğe bağlı").Text);
            Assert.Equal(legacy.TranscriptFolder, controls.Single(c => c.AccessibleName == "STT metin çıktı klasörü").Text);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData("Kayıtlı LLM profili")]
    [InlineData("Kayıt ses kalitesi")]
    public Task DropdownCanOpenCancelReopenSelectAndDisposeWithItsWindow(string label) => OnUiThread(() =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "vocrec-dropdown-" + Guid.NewGuid().ToString("N"));
        var nativeErrors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        ThreadExceptionEventHandler errors = (_, e) => nativeErrors.Enqueue(e.Exception);
        Application.ThreadException += errors;
        try
        {
            using var form = new MainForm(() => Task.FromResult(Devices), () => Task.FromResult(EmptyActivity),
                request => new FakeSession(request), Path.Combine(directory, "settings.json"));
            form.ShowInTaskbar = false; form.StartPosition = FormStartPosition.Manual; form.Location = Point.Empty; form.TopMost = true;
            form.Show(); form.Activate(); form.BringToFront(); Application.DoEvents();
            if (label == "Kayıtlı LLM profili")
            {
                Descendants(form).OfType<Button>().Single(c => c.Name == "ProcessingTab").PerformClick();
                Descendants(form).OfType<Button>().Single(c => c.Name == "AddLlmProfile").PerformClick();
            }
            var choice = (StudioChoice)Descendants(form).Single(c => c.AccessibleName == label);
            var popup = Assert.IsType<ContextMenuStrip>(choice.ContextMenuStrip);
            int selected = choice.SelectedIndex, opening = 0, opened = 0;
            var closes = new List<string>();
            popup.Opening += (_, _) => opening++;
            popup.Opened += (_, _) => opened++;
            popup.Closed += (_, e) => closes.Add(e.CloseReason.ToString());
            void OpenPopup()
            {
                choice.Focus();
                // UI Automation invokes the same opening action as the arrow click,
                // without relying on physical cursor input on a headless runner.
                choice.AccessibilityObject.DoDefaultAction();
                Application.DoEvents();
                Assert.Empty(nativeErrors);
                Assert.True(popup.Visible, $"Dropdown must open: opening={opening}, opened={opened}, closed={string.Join(",", closes)}, handle={choice.IsHandleCreated}, visible={choice.Visible}.");
            }
            for (int attempt = 0; attempt < 5; attempt++)
            {
                OpenPopup();
                popup.Close(attempt % 2 == 0 ? ToolStripDropDownCloseReason.Keyboard : ToolStripDropDownCloseReason.AppClicked);
                Application.DoEvents();
                Assert.False(popup.IsDisposed); Assert.Equal(selected, choice.SelectedIndex);
            }
            OpenPopup();
            ((ToolStripMenuItem)popup.Items[0]).PerformClick();
            popup.Close(ToolStripDropDownCloseReason.ItemClicked); Application.DoEvents();
            Assert.Equal(0, choice.SelectedIndex); Assert.False(popup.IsDisposed);
            OpenPopup();
            form.Close(); Application.DoEvents();
            Assert.True(popup.IsDisposed);
            Assert.Empty(nativeErrors);
        }
        finally
        {
            Application.ThreadException -= errors;
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LongPromptPasteCanReplaceExistingTextAndSurviveRestart(bool startWithSavedLongPrompt) => OnUiThread(() =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "vocrec-paste-" + Guid.NewGuid().ToString("N"));
        string file = Path.Combine(directory, "settings.json");
        string longLines = string.Concat(Enumerable.Repeat("Talimat: Türkçe özetle; tüm kararları, aksiyonları ve tarihleri koru.\r\n", 1200));
        string longSingleLine = string.Concat(Enumerable.Repeat("Yeni uzun prompt: çğışöü ve ayrıntılı proje notları korunmalı. ", 1400));
        string finalPrompt = longSingleLine + "\r\n" + longLines;
        var nativeErrors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        ThreadExceptionEventHandler errors = (_, e) => nativeErrors.Enqueue(e.Exception);
        IDataObject? previousClipboard = Clipboard.GetDataObject();
        Application.ThreadException += errors;
        Directory.CreateDirectory(directory);
        try
        {
            var initial = new PostProcessingSettings
            {
                TranscriptFolder = Path.Combine(directory, "texts"), SummaryFolder = Path.Combine(directory, "summaries"),
                LlmPrompt = startWithSavedLongPrompt ? longLines : ""
            };
            File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(new { Processing = initial }));
            using (var form = new MainForm(() => Task.FromResult(Devices), () => Task.FromResult(EmptyActivity),
                request => new FakeSession(request), file))
            {
                form.ShowInTaskbar = false; form.Show();
                Descendants(form).OfType<Button>().Single(c => c.Name == "ProcessingTab").PerformClick();
                Application.DoEvents();
                var prompt = (TextBox)Descendants(form).Single(c => c.AccessibleName == "Özet prompt");
                Assert.True(longLines.Length > 32767 && longSingleLine.Length > 32767);
                Assert.Equal(initial.LlmPrompt.Length, prompt.TextLength);
                IntPtr originalHandle = prompt.Handle;
                int destroyed = 0;
                prompt.HandleDestroyed += (_, _) => destroyed++;
                foreach (string payload in new[] { longLines, longSingleLine, "Kısa bir prompt.", "", finalPrompt })
                {
                    prompt.Focus(); prompt.SelectAll();
                    if (payload.Length == 0) prompt.Clear();
                    else
                    {
                        Clipboard.SetDataObject(payload, true, 10, 25);
                        prompt.Paste(); // Exercise the native WM_PASTE / EN_CHANGE path.
                    }
                    Application.DoEvents();
                    Assert.Empty(nativeErrors);
                    Assert.Equal(payload.Length, prompt.TextLength);
                    Assert.True(prompt.Text == payload, "Pasted prompt must remain intact.");
                    Assert.Equal(originalHandle, prompt.Handle);
                    Assert.Equal(0, destroyed);
                }
                form.Size = form.MinimumSize; Application.DoEvents();
                Assert.Equal(originalHandle, prompt.Handle);
                Assert.Equal(0, destroyed);
                form.Close();
            }
            using var restored = new MainForm(() => Task.FromResult(Devices), () => Task.FromResult(EmptyActivity),
                request => new FakeSession(request), file);
            restored.ShowInTaskbar = false; restored.Show();
            Descendants(restored).OfType<Button>().Single(c => c.Name == "ProcessingTab").PerformClick();
            Application.DoEvents();
            var reopenedPrompt = Descendants(restored).Single(c => c.AccessibleName == "Özet prompt");
            Assert.Equal(finalPrompt.Length, reopenedPrompt.Text.Length);
            Assert.True(reopenedPrompt.Text == finalPrompt, "Saved long prompt must survive restarting the form.");
            restored.Close(); Application.DoEvents();
            Assert.Empty(nativeErrors);
        }
        finally
        {
            Application.ThreadException -= errors;
            try
            {
                if (previousClipboard != null) Clipboard.SetDataObject(previousClipboard, true, 10, 25);
                else Clipboard.Clear();
            }
            catch (System.Runtime.InteropServices.ExternalException) { /* Best effort clipboard restoration. */ }
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task RecordingNameCanBeEditedDuringCaptureAndPersistsWithPendingJobs(bool enterDuringRecording, bool clearDuringRecording) => OnUiThread(async () =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "vocrec-record-name-" + Guid.NewGuid().ToString("N"));
        string settingsFile = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);
        var options = new PostProcessingSettings { TranscriptFolder = Path.Combine(directory, "text"), SummaryFolder = Path.Combine(directory, "summary") };
        File.WriteAllText(settingsFile, System.Text.Json.JsonSerializer.Serialize(new { Folder = directory, Processing = options }));
        const string title = "Haftalık Proje Toplantısı";
        string datedTitle = RecordingDates.WithPrefix(title, DateOnly.FromDateTime(DateTime.Now));
        FakeSession? recording = null;
        bool named = !clearDuringRecording;
        string? processedFile = null;
        try
        {
            // Existing content must survive; a new recording uses the next available name.
            File.WriteAllText(Path.Combine(directory, datedTitle + ".m4a"), "previous audio");
            using (var form = new MainForm(() => Task.FromResult(Devices), () => Task.FromResult(EmptyActivity),
                request => recording = new FakeSession(request), settingsFile,
                (file, _, _, useName) =>
                {
                    processedFile = file; Assert.Equal(named, useName);
                    return Task.FromException(new IOException("Simulated unavailable STT; leave the job pending."));
                }))
            {
                form.ShowInTaskbar = false; form.Show(); form.Size = form.MinimumSize;
                var input = Assert.IsType<TextBox>(Descendants(form).Single(c => c.AccessibleName == "Kayıt adı"));
                Assert.True(input.Visible);
                Assert.True(form.ClientRectangle.Contains(form.RectangleToClient(input.RectangleToScreen(input.ClientRectangle))));
                if (!enterDuringRecording) input.Text = title;
                await form.StartAsync(); Assert.True(input.Enabled);
                if (enterDuringRecording) input.Text = title;
                if (clearDuringRecording) input.Text = "   ";
                File.WriteAllText(recording!.OutputPath, "new audio");
                await form.StopAsync(); await form.ProcessingCompletion.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal("", input.Text); Assert.True(input.Enabled);
                Assert.Equal(named ? datedTitle + "_2.m4a" : RecordingDates.WithPrefix("test.m4a", DateOnly.FromDateTime(DateTime.Now)), Path.GetFileName(processedFile));
                Assert.Equal("new audio", File.ReadAllText(processedFile!));
                Assert.Equal("previous audio", File.ReadAllText(Path.Combine(directory, datedTitle + ".m4a")));
                using var pending = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(directory, "pending"), "*.json"))));
                Assert.Equal(named, pending.RootElement.GetProperty("UseRecordingName").GetBoolean());
                Assert.Equal(processedFile, pending.RootElement.GetProperty("Audio").GetString());
                form.Close();
            }
            var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var restored = new MainForm(() => Task.FromResult(Devices), () => Task.FromResult(EmptyActivity),
                request => new FakeSession(request), settingsFile,
                (file, _, _, useName) =>
                {
                    Assert.Equal(named, useName); Assert.Equal(processedFile, file);
                    resumed.SetResult(); return Task.CompletedTask;
                });
            restored.ShowInTaskbar = false; restored.Show();
            await resumed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await restored.ProcessingCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(Directory.GetFiles(Path.Combine(directory, "pending"), "*.json"));
            Assert.Equal("", Descendants(restored).Single(c => c.AccessibleName == "Kayıt adı").Text);
            restored.Close();
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SourcesAndAutomaticDiscoveryCanChangeWithoutRestartingTheRecording(bool startAutomatic) => OnUiThread(async () =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "vocrec-live-sources-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, "settings.json");
        File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(new { Folder = directory, Automatic = startAutomatic, Devices = Devices.Select(d => d.Id).ToArray() }));
        ObservedDevice[] available = Devices;
        FakeSession? recording = null; int starts = 0;
        using var form = new MainForm(() => Task.FromResult(available), () => Task.FromResult(EmptyActivity),
            request => { starts++; return recording = new FakeSession(request); }, file);
        try
        {
            await form.StartAsync();
            var controls = Descendants(form).ToArray();
            var mode = Assert.IsAssignableFrom<CheckBox>(controls.Single(c => c.AccessibleName == "Otomatik kaynak seçimi"));
            var mic = Assert.IsType<DevicePicker>(controls.Single(c => c.AccessibleName == "Mikrofonlar kaynakları"));
            var output = Assert.IsType<DevicePicker>(controls.Single(c => c.AccessibleName == "Bilgisayar sesi kaynakları"));
            Assert.True(mode.Enabled); Assert.True(mic.Enabled); Assert.True(output.Enabled);
            string audio = recording!.OutputPath;
            byte[] pcm = new byte[192]; recording.Mixer.Read(pcm, 0, pcm.Length);
            mic.SetItemChecked(1, false); // Remove the second microphone, including from automatic mode.
            Assert.False(mode.Checked); Assert.False(recording.Automatic);
            Assert.DoesNotContain("idle-usb-mic", recording.SourceHistory.Last());
            await form.RefreshChannelsAsync();
            Assert.DoesNotContain("idle-usb-mic", recording.SourceHistory.Last());
            mic.SetItemChecked(0, false); output.SetItemChecked(0, false);
            Assert.Empty(recording.Inputs);
            recording.Mixer.Read(pcm, 0, pcm.Length);
            Assert.All(pcm, b => Assert.Equal(0, b));
            Assert.False(recording.Completion.IsCompleted);
            mode.Checked = true;
            Assert.True(recording.Automatic); Assert.Equal(3, recording.Inputs.Length);
            mode.Checked = false;
            Assert.Equal(3, recording.Inputs.Length); // Disabling discovery preserves the current selection.
            mic.SetItemChecked(0, false);
            available = [.. Devices, new("new-mic", "Yeni mikrofon", true, false, false)];
            await form.RefreshChannelsAsync();
            Assert.DoesNotContain("new-mic", recording.SourceHistory.Last());
            Assert.DoesNotContain("default-mic", recording.SourceHistory.Last());
            mode.Checked = true;
            Assert.Contains("new-mic", recording.SourceHistory.Last());
            available = available.Where(d => d.Id != "idle-usb-mic").ToArray();
            await form.RefreshChannelsAsync();
            Assert.DoesNotContain("idle-usb-mic", recording.SourceHistory.Last());
            Assert.Equal(3, recording.Inputs.Length);
            recording.Mixer.Read(pcm, 0, pcm.Length);
            Assert.Equal(TimeSpan.FromMilliseconds(3), recording.Mixer.Duration);
            Assert.Equal(1, starts); Assert.Equal(audio, recording.OutputPath); Assert.False(recording.Completion.IsCompleted);
            await form.StopAsync();
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    });

    [Fact]
    public Task ASlowDiscoveryResultDoesNotRestoreAMicrophoneRemovedDuringRecording() => OnUiThread(async () =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "vocrec-source-race-" + Guid.NewGuid().ToString("N"));
        int reads = 0; FakeSession? recording = null;
        var nextScan = new TaskCompletionSource<ObservedDevice[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var form = new MainForm(() => ++reads == 1 ? Task.FromResult(Devices) : nextScan.Task, () => Task.FromResult(EmptyActivity),
            request => recording = new FakeSession(request), Path.Combine(directory, "settings.json"));
        try
        {
            await form.StartAsync();
            var mode = (CheckBox)Descendants(form).Single(c => c.AccessibleName == "Otomatik kaynak seçimi");
            var mic = (DevicePicker)Descendants(form).Single(c => c.AccessibleName == "Mikrofonlar kaynakları");
            var refresh = form.RefreshChannelsAsync(); Assert.False(refresh.IsCompleted);
            mode.Checked = false; mic.SetItemChecked(1, false);
            nextScan.SetResult(Devices); await refresh;
            Assert.False(mode.Checked); Assert.False(recording!.Automatic);
            Assert.DoesNotContain("idle-usb-mic", recording.SourceHistory.Last());
            Assert.False(recording.Completion.IsCompleted);
            await form.StopAsync();
        }
        finally { nextScan.TrySetResult(Devices); if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    });

    [Fact]
    public Task RapidRecordingsUseOneQueueWhileHistoryCanBeClosedAndReopenedDuringCapture() => OnUiThread(async () =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "vocrec-history-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        string settingsFile = Path.Combine(directory, "settings.json");
        File.WriteAllText(settingsFile, System.Text.Json.JsonSerializer.Serialize(new { Folder = directory }));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new System.Collections.Concurrent.ConcurrentQueue<string>();
        int number = 0, active = 0, maximum = 0; FakeSession? current = null;
        using var form = new MainForm(() => Task.FromResult(Devices), () => Task.FromResult(EmptyActivity),
            request => current = new FakeSession(request, $"part{++number}.m4a"), settingsFile,
            async (file, _, report, _) =>
            {
                int count = Interlocked.Increment(ref active); maximum = Math.Max(maximum, count); order.Enqueue(Path.GetFileName(file));
                try { report("STT başladı · " + file); if (file.Contains("part1", StringComparison.Ordinal)) { entered.TrySetResult(); await release.Task; } report("LLM özeti hazırlanıyor"); }
                finally { Interlocked.Decrement(ref active); }
            });
        try
        {
            form.ShowInTaskbar = false; form.Show();
            for (int i = 0; i < 3; i++)
            {
                await form.StartAsync(); File.WriteAllText(current!.OutputPath, "fake completed recording"); await form.StopAsync();
            }
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await form.StartAsync();
            Assert.Equal(2, form.ProcessingHistory.Count(j => j.Status == ProcessingStatus.Queued));
            Assert.Equal(1, form.ProcessingHistory.Count(j => j.Status == ProcessingStatus.Running));
            var popup = form.OpenProcessingHub(); Application.DoEvents();
            Assert.NotNull(popup.Owner); Assert.True(popup.Visible);
            var list = (ListView)Descendants(popup).Single(c => c.AccessibleName == "İşlem geçmişi");
            Assert.Equal(3, list.Items.Count);
            popup.Close();
            var reopened = form.OpenProcessingHub(); Application.DoEvents(); Assert.NotSame(popup, reopened);
            Assert.False(current!.Completion.IsCompleted);
            File.WriteAllText(current.OutputPath, "fourth completed recording"); await form.StopAsync();
            release.SetResult(); await form.ProcessingCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, maximum); Assert.Equal(4, order.Count);
            Assert.Equal(new[] { "part1", "part2", "part3", "part4" }, order.Select(name => name[7..^4]).ToArray());
            Assert.All(form.ProcessingHistory, j => Assert.Equal(ProcessingStatus.Completed, j.Status));
            reopened.Close(); form.Close();
            using var restored = new MainForm(() => Task.FromResult(Devices), () => Task.FromResult(EmptyActivity), request => new FakeSession(request), settingsFile);
            Assert.Equal(4, restored.ProcessingHistory.Length);
        }
        finally { release.TrySetResult(); await form.ProcessingCompletion; if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    });

    [Fact]
    public Task ArchiveSupportsOrderedCombinedAndIndividualJobsAndANewPromptWithoutBlockingCapture() => OnUiThread(async () =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "vocrec-archive-ui-" + Guid.NewGuid().ToString("N"));
        string input = Path.Combine(directory, "input"); Directory.CreateDirectory(input);
        string a = Path.Combine(input, "A.md"), b = Path.Combine(input, "B.md"); File.WriteAllText(a, "a"); File.WriteAllText(b, "b");
        var seen = new System.Collections.Concurrent.ConcurrentQueue<ProcessingJob>();
        string settingsFile = Path.Combine(directory, "settings.json");
        File.WriteAllText(settingsFile, System.Text.Json.JsonSerializer.Serialize(new { Folder = directory, Processing = new PostProcessingSettings
        { TranscriptFolder = input, SummaryFolder = Path.Combine(directory, "summary"), LlmUrl = "http://localhost", LlmModel = "qwen", LlmPrompt = "İlk prompt" } }));
        using var form = new MainForm(() => Task.FromResult(Devices), () => Task.FromResult(EmptyActivity), request => new FakeSession(request), settingsFile,
            processManual: (job, report) => { seen.Enqueue(job); report("LLM özeti hazırlanıyor"); return Task.CompletedTask; });
        try
        {
            form.ShowInTaskbar = false; form.Show();
            var popup = form.OpenProcessingHub(); popup.Size = popup.MinimumSize;
            await popup.LoadLibraryAsync(false, input);
            var controls = Descendants(popup).ToArray(); var list = (ListView)controls.Single(c => c.AccessibleName == "Arşiv dosyaları");
            Assert.Equal(2, list.Items.Count);
            foreach (ListViewItem item in list.Items) item.Checked = true;
            list.Items[1].Selected = true;
            controls.OfType<Button>().Single(c => c.Text == "↑ Yukarı").PerformClick();
            controls.OfType<TextBox>().Single(c => c.AccessibleName == "Yeni özet adı").Text = "Birleşik Toplantı";
            foreach (var button in controls.OfType<Button>().Where(c => c.Visible))
                Assert.True(popup.ClientRectangle.Contains(popup.RectangleToClient(button.RectangleToScreen(button.ClientRectangle))), button.Text);
            await form.StartAsync();
            controls.OfType<Button>().Single(c => c.Text == "Seçilenlerden tek özet").PerformClick();
            await form.ProcessingCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            var first = Assert.Single(seen); Assert.Equal(new[] { b, a }, first.Sources); Assert.Equal("İlk prompt", first.Settings.LlmPrompt);
            Assert.Equal(ProcessingKind.TextSummary, first.Kind);
            ((TextBox)Descendants(form).Single(c => c.AccessibleName == "Özet prompt")).Text = "Yeni prompt";
            var history = (ListView)Descendants(popup).Single(c => c.AccessibleName == "İşlem geçmişi");
            history.Items[0].Selected = true;
            controls.OfType<Button>().Single(c => c.Text == "Güncel promptla yeni özet").PerformClick();
            await form.ProcessingCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, seen.Count); Assert.Equal("Yeni prompt", seen.Last().Settings.LlmPrompt); Assert.NotEqual(first.Id, seen.Last().Id);
            await popup.LoadLibraryAsync(false, input); foreach (ListViewItem item in list.Items) item.Checked = true;
            controls.OfType<Button>().Single(c => c.Text == "Ayrı ayrı özetle").PerformClick();
            await form.ProcessingCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(4, seen.Count); Assert.All(seen.Skip(2), j => Assert.Single(j.Sources));
            await form.StopAsync(); popup.Close(); form.Close();
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SelectingOneMicDoesNotLosePlaybackWhenHeadphonesReplaceTheDefaultOutput(bool sameEndpointId) => OnUiThread(async () =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "vocrec-jack-" + Guid.NewGuid().ToString("N"));
        ObservedDevice[] available = [new("realtek", "Hoparlör", false, false, false, PlaybackDefault: true, FormatSignature: "48000-stereo"), .. Devices.Where(d => d.Microphone)];
        FakeSession? recording = null;
        using var form = new MainForm(() => Task.FromResult(available), () => Task.FromResult(EmptyActivity), request => recording = new FakeSession(request), Path.Combine(directory, "settings.json"));
        try
        {
            await form.StartAsync();
            var mic = (DevicePicker)Descendants(form).Single(c => c.AccessibleName == "Mikrofonlar kaynakları");
            mic.SetItemChecked(1, false);
            string headphoneId = sameEndpointId ? "realtek" : "headphones";
            available = [new(headphoneId, "Kulaklık", false, false, false, PlaybackDefault: true, PlaybackPeak: 0.5f, FormatSignature: "44100-stereo"), .. Devices.Where(d => d.Microphone)];
            await form.RefreshChannelsAsync();
            Assert.Contains(headphoneId, recording!.SourceHistory.Last());
            Assert.DoesNotContain("idle-usb-mic", recording.SourceHistory.Last());
            var output = recording.LastChoices.Single(c => !c.Microphone);
            Assert.Equal(0.5f, output.PlaybackPeak); Assert.Equal("44100-stereo", output.FormatSignature);
            Assert.False(recording.Completion.IsCompleted); await form.StopAsync();
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    });

    [Fact]
    public Task ExplicitOutputSelectionIsKeptAndAnAudibleUnselectedHeadphoneIsShownAsAWarning() => OnUiThread(async () =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "vocrec-explicit-output-" + Guid.NewGuid().ToString("N"));
        ObservedDevice[] available = [new("realtek", "Hoparlör", false, false, false, PlaybackDefault: true), new("hdmi", "HDMI", false, false, false)];
        FakeSession? recording = null;
        using var form = new MainForm(() => Task.FromResult(available), () => Task.FromResult(EmptyActivity), request => recording = new FakeSession(request), Path.Combine(directory, "settings.json"));
        try
        {
            await form.StartAsync();
            var outputs = (DevicePicker)Descendants(form).Single(c => c.AccessibleName == "Bilgisayar sesi kaynakları"); outputs.SetItemChecked(0, false);
            available = [new("headphones", "Kulaklık", false, false, false, PlaybackDefault: true, PlaybackPeak: 0.4f), new("hdmi", "HDMI", false, false, false)];
            await form.RefreshChannelsAsync();
            Assert.Equal(new[] { "hdmi" }, recording!.SourceHistory.Last());
            Assert.Contains(Descendants(form).OfType<Label>(), label => label.Text.Contains("Windows sesi Kulaklık", StringComparison.Ordinal));
            await form.StopAsync();
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    });

    [Fact]
    public Task ACompletelySilentRecordingIsPreservedAndReportedInsteadOfBeingSentToSttOrLlm() => OnUiThread(async () =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "vocrec-silent-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, "settings.json"); File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(new { Folder = directory }));
        FakeSession? recording = null; int processed = 0;
        using var form = new MainForm(() => Task.FromResult(Devices), () => Task.FromResult(EmptyActivity), request => recording = new FakeSession(request), file,
            processRecording: (_, _, _, _) => { processed++; return Task.CompletedTask; });
        try
        {
            await form.StartAsync();
            await Task.Run(() => { byte[] pcm = new byte[48000 * 4 * 5]; Assert.Equal(pcm.Length, recording!.Mixer.Read(pcm, 0, pcm.Length)); });
            File.WriteAllText(recording!.OutputPath, "fake audio file representing recorded digital silence");
            await form.StopAsync(); await form.ProcessingCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, processed); Assert.True(File.Exists(recording.OutputPath));
            var job = Assert.Single(form.ProcessingHistory); Assert.Equal(ProcessingStatus.Failed, job.Status); Assert.Contains("sessiz", job.Error);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task NativeAndTrayRestoreWorkRepeatedlyWithoutRestartingCapture(bool maximized) => OnUiThread(async () =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "vocrec-restore-" + Guid.NewGuid().ToString("N"));
        FakeSession? recording = null; int starts = 0;
        using var form = new MainForm(() => Task.FromResult(Devices), () => Task.FromResult(EmptyActivity),
            request => { starts++; return recording = new FakeSession(request); }, Path.Combine(directory, "settings.json"));
        try
        {
            form.ShowInTaskbar = false; form.Show(); await form.StartAsync();
            Assert.Equal(FormBorderStyle.Sizable, form.FormBorderStyle); Assert.True(form.MinimizeBox); Assert.True(form.MaximizeBox);
            Assert.True(form.TrayVisible); Assert.Contains("Kayıtta", form.TrayStatus);
            var original = recording; byte[] pcm = new byte[192]; recording!.Mixer.Read(pcm, 0, pcm.Length);
            var state = maximized ? FormWindowState.Maximized : FormWindowState.Normal;
            form.WindowState = state; Application.DoEvents();
            for (int i = 0; i < 8; i++)
            {
                WindowCommand(form.Handle, 0x0112, (IntPtr)0xF020, IntPtr.Zero); Application.DoEvents(); // SC_MINIMIZE
                Assert.Equal(FormWindowState.Minimized, form.WindowState);
                if (i % 2 == 0) { WindowCommand(form.Handle, 0x0112, (IntPtr)0xF120, IntPtr.Zero); Application.DoEvents(); } // SC_RESTORE
                else form.RestoreMainWindow();
                Assert.Equal(state, form.WindowState); Assert.True(form.Visible);
                Assert.Same(original, recording); Assert.False(recording.Completion.IsCompleted);
            }
            Assert.Equal(1, starts); Assert.Equal(TimeSpan.FromMilliseconds(1), recording.Mixer.Duration);
            form.WindowState = FormWindowState.Normal; form.Location = new Point(50000, 50000);
            form.WindowState = FormWindowState.Minimized; Application.DoEvents(); form.RestoreMainWindow();
            Assert.True(Screen.AllScreens.Any(screen => screen.WorkingArea.IntersectsWith(form.Bounds)));
            await form.StopAsync(); form.Close(); Assert.False(form.TrayVisible);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    });

    [Fact]
    public Task SlowSourceUpdateDoesNotBlockRestoreHistoryOrFinishingTheRecording() => OnUiThread(async () =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "vocrec-responsive-" + Guid.NewGuid().ToString("N"));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeSession? recording = null;
        using var form = new MainForm(() => Task.FromResult(Devices), () => Task.FromResult(EmptyActivity), request => recording = new FakeSession(request), Path.Combine(directory, "settings.json"));
        try
        {
            form.ShowInTaskbar = false; form.Show(); await form.StartAsync();
            recording!.AsyncUpdate = _ => release.Task;
            await form.RefreshChannelsAsync(); Assert.False(form.SourceSynchronization.IsCompleted);
            form.WindowState = FormWindowState.Minimized; Application.DoEvents(); form.RestoreMainWindow();
            Assert.NotEqual(FormWindowState.Minimized, form.WindowState);
            var popup = form.OpenProcessingHub(); Assert.True(popup.Visible); popup.Close();
            await form.StopAsync().WaitAsync(TimeSpan.FromSeconds(3)); Assert.True(recording.Completion.IsCompleted);
            release.SetResult(); await form.SourceSynchronization.WaitAsync(TimeSpan.FromSeconds(3));
            form.Close();
        }
        finally { release.TrySetResult(); if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    });

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr WindowCommand(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    private static IEnumerable<Control> Descendants(Control parent)
    {
        foreach (Control child in parent.Controls)
        {
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    private static Task OnUiThread(Func<Task> assertion)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                using var app = new ApplicationContext();
                using var kickoff = new System.Windows.Forms.Timer { Interval = 1 };
                SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
                kickoff.Tick += async (_, _) =>
                {
                    kickoff.Stop();
                    try { await assertion(); completed.TrySetResult(); }
                    catch (Exception ex) { completed.TrySetException(ex); }
                    finally { app.ExitThread(); }
                };
                kickoff.Start(); Application.Run(app);
            }
            catch (Exception ex) { completed.TrySetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        return completed.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private sealed class FakeSession : IRecordingSession
    {
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool disposed;
        public FakeSession(RecordingRequest request, string? outputName = null)
        {
            Automatic = request.Automatic;
            OutputPath = Path.Combine(request.Folder, RecordingDates.WithPrefix(outputName ?? "test.m4a", DateOnly.FromDateTime(DateTime.Now)));
            SyncSources(request.Sources);
        }
        public bool Automatic { get; set; }
        public AudioMixer Mixer { get; } = new([new(new Silence(), false)]);
        public MixerInput[] Inputs => Mixer.CurrentInputs;
        public Task Completion => completion.Task;
        public string OutputPath { get; }
        public string PartialPath => OutputPath + ".partial";
        public Exception? CaptureError => null;
        public string? Warning => null;
        public List<string[]> SourceHistory { get; } = [];
        public DeviceChoice[] LastChoices { get; private set; } = [];
        public Func<DeviceChoice[], Task>? AsyncUpdate { get; set; }
        public Task SyncSourcesAsync(IEnumerable<DeviceChoice> choices)
        {
            var selected = choices.ToArray();
            if (AsyncUpdate != null) return AsyncUpdate(selected);
            SyncSources(selected); return Task.CompletedTask;
        }
        public void SyncSources(IEnumerable<DeviceChoice> choices)
        {
            var selected = choices.ToArray(); LastChoices = selected; SourceHistory.Add(selected.Select(c => c.Id).ToArray());
            Mixer.SetInputs(selected.Select(c => new MixerInput(new Silence(), c.Microphone)));
        }
        public Task StopAsync() { Mixer.Finish(); completion.TrySetResult(); return Task.CompletedTask; }
        public void Dispose() { if (disposed) return; disposed = true; completion.TrySetResult(); Mixer.Dispose(); }
    }

    private sealed class Silence : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        public int Read(float[] buffer, int offset, int count) { Array.Clear(buffer, offset, count); return count; }
    }
}
