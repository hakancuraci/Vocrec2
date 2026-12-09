using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SesKayit.Core;

namespace SesKayit;

public sealed record DeviceChoice(string Id, string Name, bool Microphone, float PlaybackPeak = 0, string FormatSignature = "")
{
    public override string ToString() => Name;
}

public sealed class RecordingSession : IRecordingSession
{
    private sealed record OpenedSource(IRecordingSource Source, DeviceChoice Choice, long Revision);
    private readonly Dictionary<string, OpenedSource> sources = [];
    private readonly MMDeviceEnumerator? enumerator;
    private readonly AudioEndpointNotifications? notifications;
    private readonly EndpointChanges changes;
    private readonly Func<DeviceChoice, IRecordingSource> createSource;
    private readonly object sourceGate = new(), workerGate = new();
    private IRecordingSource[] activeSources = [];
    private DeviceChoice[]? pendingChoices;
    private Task sourceWorker = Task.CompletedTask;
    private bool workerRunning;
    private bool notificationsRegistered;
    private volatile bool stopping;
    private int disposed;
    private readonly bool enhanceMicrophone;
    public bool Automatic { get; set; }
    public AudioMixer Mixer { get; private set; } = null!;
    public MixerInput[] Inputs => Mixer.CurrentInputs;
    public Task Completion { get; private set; } = Task.CompletedTask;
    public string OutputPath { get; }
    public string PartialPath { get; }
    public Exception? CaptureError => Volatile.Read(ref activeSources).Select(s => s.Error).FirstOrDefault(e => e != null);
    public string? Warning { get; private set; }

    public RecordingSession(IEnumerable<DeviceChoice> choices, string folder, int bitrate, float systemGain, float micGain, bool automatic = false, bool enhanceMicrophone = true)
        : this(choices, folder, bitrate, systemGain, micGain, automatic, enhanceMicrophone, null, null, null)
    { }

    internal RecordingSession(IEnumerable<DeviceChoice> choices, string folder, int bitrate, float systemGain, float micGain,
        bool automatic, bool enhanceMicrophone, Func<DeviceChoice, IRecordingSource>? sourceFactory,
        Func<AudioMixer, string, int, Task>? encoder, EndpointChanges? changes)
    {
        Automatic = automatic;
        this.enhanceMicrophone = enhanceMicrophone;
        this.changes = changes ?? new EndpointChanges();
        if (sourceFactory == null)
        {
            enumerator = new MMDeviceEnumerator(); notifications = new AudioEndpointNotifications(this.changes);
            createSource = choice => new SourceCapture(enumerator.GetDevice(choice.Id), choice, this.enhanceMicrophone);
        }
        else createSource = sourceFactory;
        Directory.CreateDirectory(folder);
        var startedAt = DateTime.Now;
        string name = RecordingDates.WithPrefix($"Kayit_{startedAt:HH-mm-ss}_{Guid.NewGuid().ToString("N")[..6]}", DateOnly.FromDateTime(startedAt));
        OutputPath = Path.Combine(folder, name + ".m4a");
        PartialPath = Path.Combine(folder, name + ".partial.m4a");
        try
        {
            if (encoder == null)
            {
                var rates = MediaFoundationEncoder.GetEncodeBitrates(NAudio.MediaFoundation.AudioSubtypes.MFAudioFormat_AAC, 48000, 2);
                if (!rates.Contains(bitrate)) throw new InvalidOperationException("Bu AAC kalitesi sistemde desteklenmiyor. Başka kalite seçin. Windows N için Media Feature Pack gerekebilir.");
            }
            if (notifications != null)
                try { notificationsRegistered = enumerator!.RegisterEndpointNotificationCallback(notifications) == 0; }
                catch { /* Enumeration, format comparison and playback health remain available. */ }
            AddSources(choices);
            if (sources.Count == 0) throw new IOException(Warning ?? "Kaydedilebilen ses kaynağı bulunamadı.");
            Mixer = new AudioMixer(sources.Values.Select(s => s.Source.Input)) { SystemGain = systemGain, MicrophoneGain = micGain };
            Completion = encoder != null ? encoder(Mixer, PartialPath, bitrate) : Task.Run(() => MediaFoundationEncoder.EncodeToAac(Mixer, PartialPath, bitrate));
        }
        catch { Dispose(); throw; }
    }

    private void AddSources(IEnumerable<DeviceChoice> choices, bool tolerateFailures = false)
    {
        var warnings = new List<string>();
        foreach (var choice in choices.DistinctBy(c => c.Id))
        {
            if (stopping) break;
            if (sources.ContainsKey(choice.Id)) continue;
            try
            {
                long revision = changes.Revision(choice.Id, choice.Microphone);
                var source = createSource(choice);
                if (stopping) { source.Dispose(); break; }
                sources.Add(choice.Id, new OpenedSource(source, choice, revision));
            }
            catch (Exception ex)
            {
                if (!Automatic && !tolerateFailures) throw;
                warnings.Add($"Kaynak açılamadı: {choice.Name}: {ex.Message}");
            }
        }
        Warning = warnings.Count == 0 ? null : string.Join("; ", warnings);
        PublishSources();
    }

    // Native device operations are serialized off the UI thread. Only the latest pending
    // selection is retained while a driver is busy, rather than building a stale backlog.
    public Task SyncSourcesAsync(IEnumerable<DeviceChoice> choices)
    {
        lock (workerGate)
        {
            if (stopping) return Task.CompletedTask;
            pendingChoices = choices.ToArray();
            if (!workerRunning)
            {
                workerRunning = true;
                sourceWorker = Task.Run(() =>
                {
                    while (true)
                    {
                        DeviceChoice[] next;
                        lock (workerGate)
                        {
                            if (pendingChoices == null || stopping) { workerRunning = false; pendingChoices = null; return; }
                            next = pendingChoices; pendingChoices = null;
                        }
                        try { SyncSources(next); }
                        catch { lock (workerGate) { workerRunning = false; pendingChoices = null; } throw; }
                    }
                });
            }
            return sourceWorker;
        }
    }

    public void SyncSources(IEnumerable<DeviceChoice> choices)
    {
        lock (sourceGate) { if (!stopping) SyncSourcesCore(choices); }
    }

    private void PublishSources() => Volatile.Write(ref activeSources, sources.Values.Select(s => s.Source).ToArray());

    private void SyncSourcesCore(IEnumerable<DeviceChoice> choices)
    {
        var desired = choices.DistinctBy(c => c.Id).ToArray();
        var wanted = desired.Select(c => c.Id).ToHashSet();
        var byId = desired.ToDictionary(c => c.Id);
        bool Restart(OpenedSource opened)
        {
            var choice = byId[opened.Choice.Id];
            bool changed = opened.Revision != changes.Revision(choice.Id, choice.Microphone) ||
                (choice.FormatSignature.Length > 0 && opened.Choice.FormatSignature.Length > 0 && choice.FormatSignature != opened.Choice.FormatSignature);
            return (changed && opened.Source.Health.CanRefresh) || (!choice.Microphone && opened.Source.Health.PlaybackWithoutCapture(choice.PlaybackPeak));
        }
        var removed = sources.Where(p => !wanted.Contains(p.Key) || p.Value.Source.Error != null || Restart(p.Value)).ToArray();
        foreach (var pair in removed) sources.Remove(pair.Key);
        Mixer.SetInputs(sources.Values.Select(s => s.Source.Input));
        PublishSources();
        foreach (var pair in removed) pair.Value.Source.Dispose();
        // Reopen failed devices only after their previous capture is detached and disposed.
        // A failing new device must not interrupt the remaining sources or the encoder.
        AddSources(desired, tolerateFailures: true);
        Mixer.SetInputs(sources.Values.Select(s => s.Source.Input));
        if (removed.Any(p => wanted.Contains(p.Key))) Warning = string.Join("; ", new[] { Warning, "Ses yönlendirmesi yenilendi: " + string.Join(", ", removed.Where(p => wanted.Contains(p.Key)).Select(p => p.Value.Choice.Name)) }.Where(s => !string.IsNullOrEmpty(s)));
    }

    public async Task StopAsync()
    {
        stopping = true;
        Exception? stopError = null;
        var snapshot = Volatile.Read(ref activeSources);
        var stoppingSources = Task.Run(() =>
        {
            foreach (var source in snapshot)
                try { source.Stop(); } catch (Exception ex) { stopError ??= ex; }
        });
        // Finalizing the independent encoder must not wait indefinitely for a wedged driver.
        await Task.WhenAny(stoppingSources, Task.Delay(500));
        int drainMs = (int)Math.Ceiling(snapshot.Select(s => s.BufferedDuration.TotalMilliseconds).DefaultIfEmpty().Max()) + 100;
        await Task.WhenAny(Completion, Task.Delay(drainMs));
        Mixer.Finish();
        await Completion;
        await Task.Run(() => File.Move(PartialPath, OutputPath));
        var error = CaptureError ?? Volatile.Read(ref stopError);
        if (error != null) throw new IOException($"Kayıt erken durdu. Tamamlanan bölüm kaydedildi:\n{OutputPath}", error);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stopping = true;
        Mixer?.Finish();
        var cleanup = Task.Run(() =>
        {
            lock (sourceGate)
            {
                Mixer?.SetInputs([]);
                foreach (var source in sources.Values) { try { source.Source.Dispose(); } catch { /* Release other devices even if one driver fails cleanup. */ } }
                sources.Clear(); PublishSources();
                if (notificationsRegistered) { try { enumerator!.UnregisterEndpointNotificationCallback(notifications!); } catch { } notificationsRegistered = false; }
                try { enumerator?.Dispose(); } catch { /* Recording has already been finalized independently. */ }
            }
        });
        _ = cleanup.ContinueWith(completed => { _ = completed.Exception; }, TaskScheduler.Default);
        if (Completion.IsCompleted) Mixer?.Dispose();
        else _ = Completion.ContinueWith(completed => { _ = completed.Exception; Mixer?.Dispose(); }, TaskScheduler.Default);
    }

    private sealed class SourceCapture : IRecordingSource
    {
        private readonly MMDevice device;
        private WasapiCapture? capture;
        private volatile bool stopped;
        private Exception? error;
        public Exception? Error => Volatile.Read(ref error);
        public BufferedWaveProvider Buffer { get; } = null!;
        public MixerInput Input { get; } = null!;
        public LoopbackHealth Health { get; } = new();
        public TimeSpan BufferedDuration => Buffer.BufferedDuration;

        public SourceCapture(MMDevice device, DeviceChoice choice, bool enhanceMicrophone)
        {
            this.device = device;
            try
            {
                capture = choice.Microphone ? new WasapiCapture(device) : new WasapiLoopbackCapture(device);
                Buffer = new BufferedWaveProvider(capture.WaveFormat)
                {
                    BufferDuration = TimeSpan.FromSeconds(3), ReadFully = true, DiscardOnBufferOverflow = false
                };
                capture.DataAvailable += (_, e) =>
                {
                    try { Buffer.AddSamples(e.Buffer, 0, e.BytesRecorded); }
                    catch (Exception ex) { Interlocked.CompareExchange(ref error,
                        new IOException($"Ses tamponu işlenemedi: {choice.Name}", ex), null); }
                };
                capture.RecordingStopped += (_, e) =>
                {
                    if (!stopped) Interlocked.CompareExchange(ref error,
                        e.Exception ?? new IOException($"Ses kaynağı durdu: {choice.Name}"), null);
                };
                ISampleProvider samples = new StereoSource(Buffer.ToSampleProvider());
                if (samples.WaveFormat.SampleRate != AudioMixer.Rate)
                    samples = new WdlResamplingSampleProvider(samples, AudioMixer.Rate);
                if (choice.Microphone && enhanceMicrophone) samples = new MicrophoneEnhancer(samples);
                samples = new SignalProbe(samples, Health);
                Input = new MixerInput(samples, choice.Microphone);
                capture.StartRecording();
            }
            catch { Dispose(); throw; }
        }
        public void Stop() { stopped = true; capture?.StopRecording(); }
        public void Dispose()
        {
            stopped = true;
            try { capture?.Dispose(); } catch { /* Release other endpoints too. */ }
            device.Dispose();
        }
    }
}

internal interface IRecordingSource : IDisposable
{
    MixerInput Input { get; }
    Exception? Error { get; }
    LoopbackHealth Health { get; }
    TimeSpan BufferedDuration { get; }
    void Stop();
}
