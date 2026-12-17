using System.Runtime.InteropServices;
using DualAudio.Core;
using DualAudio.Interop;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace DualAudio.Audio;

internal enum OutputState
{
    Waiting,
    Starting,
    Playing,
    Error,
}

internal sealed record OutputConfig(string DeviceId, string Name, float Volume, int DelayMs);

internal sealed record OutputStatus(
    string DeviceId,
    OutputState State,
    string Message,
    double BufferedMs,
    bool IsBuffering,
    long Underruns,
    double CorrectionPpm);

internal sealed record EngineStatus(
    bool Running,
    bool SourceActive,
    bool SourceSilent,
    string SourceMessage,
    float Peak,
    IReadOnlyList<OutputStatus> Outputs);

/// <summary>
/// Captures one source (a playback device via loopback, or a recording device) and plays it on any
/// number of output devices at the same time, each kept in sync by its own
/// <see cref="SyncedOutputBuffer"/>. Devices that are missing or drop out (Bluetooth!) are retried
/// automatically.
/// <para>
/// Threading: all device setup/teardown happens on a maintenance timer thread under <c>_sync</c>;
/// the capture thread only touches the per-output buffers (which are thread-safe).
/// </para>
/// </summary>
internal sealed class MirrorEngine : IDisposable
{
    private const int CaptureBufferMs = 50;
    private const int OutputLatencyMs = 40;
    private const int MaintenanceIntervalMs = 1000;

    private readonly object _sync = new();
    private System.Threading.Timer? _timer;
    private volatile bool _running;

    private string _sourceId = "";
    private bool _sourceIsLoopback;
    private volatile int _bufferMs = 60;

    private WasapiCapture? _capture;
    private volatile int _captureGeneration;
    private volatile bool _captureFaulted;
    private volatile string? _captureFault;
    private long _captureRetryAt;
    private SampleFormat _sourceFormat;
    private float[] _convertBuffer = [];
    private volatile Slot[] _slots = [];

    private volatile string _sourceMessage = "Stopped";
    private volatile bool _sourceActive;
    private float _peak;
    private long _lastDataTicks;
    private bool _timerResolutionRaised;

    private sealed class Slot
    {
        public Slot(OutputConfig config)
        {
            DeviceId = config.DeviceId;
            Name = config.Name;
            Volume = config.Volume;
            DelayMs = config.DelayMs;
        }

        public readonly string DeviceId;
        public volatile string Name;
        public volatile float Volume;
        public volatile int DelayMs;
        public volatile SyncedOutputBuffer? Buffer;
        public WasapiOut? Player;
        public float[] MapBuffer = [];
        public volatile int Generation;
        public volatile bool Faulted;
        public volatile string? FaultMessage;
        public long RetryAt;
        public volatile OutputState State = OutputState.Waiting;
        public volatile string Message = "Waiting…";
    }

    public bool IsRunning => _running;

    /// <summary>Starts (or restarts) mirroring. Returns quickly; devices are opened in the background.</summary>
    public void Start(string sourceId, bool sourceIsLoopback, IEnumerable<OutputConfig> outputs, int bufferMs)
    {
        lock (_sync)
        {
            StopLocked();
            _sourceId = sourceId;
            _sourceIsLoopback = sourceIsLoopback;
            _bufferMs = bufferMs;
            _sourceFormat = default;
            _slots = outputs
                .Where(o => !IsSource(o.DeviceId))
                .GroupBy(o => o.DeviceId, StringComparer.OrdinalIgnoreCase)
                .Select(g => new Slot(g.First()))
                .ToArray();
            _sourceMessage = "Starting…";
            _captureRetryAt = 0;
            _running = true;
            RaiseTimerResolution();
            _timer = new System.Threading.Timer(_ => Maintain(), null, 0, MaintenanceIntervalMs);
            Log.Write($"Mirroring started: source {sourceId} (loopback={sourceIsLoopback}), {_slots.Length} output(s), buffer {bufferMs} ms");
        }
    }

    public void Stop()
    {
        lock (_sync) StopLocked();
    }

    /// <summary>Adds an output while running (or updates its settings if already present).</summary>
    public void AddOrUpdateOutput(OutputConfig config)
    {
        lock (_sync)
        {
            if (!_running || IsSource(config.DeviceId)) return;
            var existing = FindSlot(config.DeviceId);
            if (existing != null)
            {
                SetVolume(config.DeviceId, config.Volume);
                SetDelay(config.DeviceId, config.DelayMs);
                return;
            }
            _slots = [.. _slots, new Slot(config)];
        }
        Kick();
    }

    public void RemoveOutput(string deviceId)
    {
        lock (_sync)
        {
            var slot = FindSlot(deviceId);
            if (slot == null) return;
            _slots = _slots.Where(s => s != slot).ToArray();
            TeardownOutput(slot, "Stopped");
        }
    }

    public void SetVolume(string deviceId, float volume)
    {
        var slot = FindSlot(deviceId);
        if (slot == null) return;
        slot.Volume = volume;
        var buffer = slot.Buffer;
        if (buffer != null) buffer.Volume = volume;
    }

    public void SetDelay(string deviceId, int delayMs)
    {
        var slot = FindSlot(deviceId);
        if (slot == null) return;
        slot.DelayMs = delayMs;
        slot.Buffer?.SetTargetLatency(_bufferMs + delayMs);
    }

    public void SetBufferMs(int bufferMs)
    {
        _bufferMs = bufferMs;
        foreach (var slot in _slots) slot.Buffer?.SetTargetLatency(bufferMs + slot.DelayMs);
    }

    public EngineStatus GetStatus()
    {
        float peak = _peak;
        _peak = 0;
        bool silent = _running && _sourceActive && Environment.TickCount64 - Interlocked.Read(ref _lastDataTicks) > 1500;

        var outputs = _slots.Select(slot =>
        {
            var buffer = slot.Buffer;
            return new OutputStatus(
                slot.DeviceId,
                slot.State,
                slot.Message,
                buffer?.BufferedMs ?? 0,
                buffer?.IsBuffering ?? false,
                buffer?.Underruns ?? 0,
                buffer?.RateAdjustmentPpm ?? 0);
        }).ToList();

        return new EngineStatus(_running, _sourceActive, silent, _sourceMessage, peak, outputs);
    }

    public void Dispose() => Stop();

    // ------------------------------------------------------------------ internals

    private bool IsSource(string deviceId) =>
        _sourceIsLoopback && string.Equals(deviceId, _sourceId, StringComparison.OrdinalIgnoreCase);

    private Slot? FindSlot(string deviceId) =>
        _slots.FirstOrDefault(s => string.Equals(s.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));

    private void Kick()
    {
        try { _timer?.Change(0, MaintenanceIntervalMs); }
        catch (ObjectDisposedException) { }
    }

    private void StopLocked()
    {
        if (!_running && _capture == null && _slots.Length == 0) return;
        _running = false;
        _timer?.Dispose();
        _timer = null;
        TeardownCapture();
        foreach (var slot in _slots) TeardownOutput(slot, "Stopped");
        _slots = [];
        _sourceActive = false;
        _sourceMessage = "Stopped";
        LowerTimerResolution();
        Log.Write("Mirroring stopped");
    }

    private void Maintain()
    {
        if (!Monitor.TryEnter(_sync)) return; // a previous pass is still opening devices
        try
        {
            if (!_running) return;

            EnsureCapture();
            if (_capture == null)
            {
                foreach (var slot in _slots)
                {
                    if (slot.Player != null) continue;
                    slot.State = OutputState.Waiting;
                    slot.Message = "Waiting for the source…";
                }
                return;
            }

            foreach (var slot in _slots) EnsureOutput(slot);
        }
        catch (Exception ex)
        {
            Log.Write("Maintenance pass failed", ex);
        }
        finally
        {
            Monitor.Exit(_sync);
        }
    }

    private void EnsureCapture()
    {
        long now = Environment.TickCount64;
        if (_captureFaulted)
        {
            TeardownCapture();
            _captureFaulted = false;
            _sourceActive = false;
            _sourceMessage = $"Source stopped ({_captureFault}) – reconnecting…";
            _captureRetryAt = now + 1500;
        }

        if (_capture != null || now < _captureRetryAt) return;

        string sourceName = "the source";
        try
        {
            MMDevice device;
            using (var enumerator = new MMDeviceEnumerator())
                device = enumerator.GetDevice(_sourceId);
            sourceName = SafeName(device) ?? sourceName;

            if (device.State != DeviceState.Active)
            {
                _sourceActive = false;
                _sourceMessage = $"Waiting for \"{sourceName}\" to connect…";
                _captureRetryAt = now + 2000;
                return;
            }

            WasapiCapture capture = _sourceIsLoopback
                ? new LoopbackCapture(device, CaptureBufferMs)
                : new WasapiCapture(device, true, CaptureBufferMs);

            var format = SampleFormat.FromWaveFormat(capture.WaveFormat);
            if (!format.IsSupported)
            {
                capture.Dispose();
                throw new NotSupportedException($"the source uses an unsupported format ({capture.WaveFormat})");
            }

            if (format != _sourceFormat)
            {
                // Output pipelines are built for one source rate/channel layout: rebuild them.
                foreach (var slot in _slots) TeardownOutput(slot, "Restarting…");
                _sourceFormat = format;
            }

            int generation = ++_captureGeneration;
            capture.DataAvailable += OnDataAvailable;
            capture.RecordingStopped += (_, e) => OnCaptureStopped(generation, e.Exception);
            _capture = capture;
            Interlocked.Exchange(ref _lastDataTicks, Environment.TickCount64);
            capture.StartRecording();

            _sourceActive = true;
            _sourceMessage = $"Copying sound from \"{sourceName}\" ({format.SampleRate / 1000.0:0.#} kHz, {format.Channels} ch)";
            Log.Write($"Capture started: {sourceName}, {format}");
        }
        catch (Exception ex)
        {
            TeardownCapture();
            _sourceActive = false;
            _sourceMessage = $"Can't capture \"{sourceName}\": {Describe(ex)} – retrying…";
            _captureRetryAt = now + 3000;
            Log.Write("Starting capture failed", ex);
        }
    }

    private void TeardownCapture()
    {
        var capture = _capture;
        _capture = null;
        _captureGeneration++;
        if (capture == null) return;

        capture.DataAvailable -= OnDataAvailable;
        try
        {
            capture.StopRecording();
            capture.Dispose();
        }
        catch (Exception ex)
        {
            Log.Write("Stopping capture failed", ex);
        }
    }

    private void OnCaptureStopped(int generation, Exception? error)
    {
        if (generation != _captureGeneration || !_running) return;
        _captureFault = error != null ? Describe(error) : "stopped";
        _captureFaulted = true;
        if (error != null) Log.Write("Capture stopped", error);
        Kick();
    }

    /// <summary>Capture thread: convert once, then hand the audio to every output.</summary>
    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0) return;

        var format = _sourceFormat;
        int frames;
        try
        {
            frames = SampleConverter.ToFloat(e.Buffer.AsSpan(0, e.BytesRecorded), format, ref _convertBuffer);
        }
        catch
        {
            return;
        }
        if (frames == 0) return;

        int sourceChannels = format.Channels;
        var samples = _convertBuffer.AsSpan(0, frames * sourceChannels);
        float peak = SampleConverter.Peak(samples);
        if (peak > _peak) _peak = peak;
        Interlocked.Exchange(ref _lastDataTicks, Environment.TickCount64);

        foreach (var slot in _slots)
        {
            var buffer = slot.Buffer;
            if (buffer == null) continue;
            try
            {
                if (buffer.Channels == sourceChannels)
                {
                    buffer.Write(samples, frames);
                }
                else
                {
                    int needed = frames * buffer.Channels;
                    if (slot.MapBuffer.Length < needed) slot.MapBuffer = new float[needed];
                    ChannelMapper.Map(samples, sourceChannels, slot.MapBuffer, buffer.Channels, frames);
                    buffer.Write(slot.MapBuffer.AsSpan(0, needed), frames);
                }
            }
            catch (Exception ex)
            {
                Log.Write("Feeding an output failed", ex);
            }
        }
    }

    private void EnsureOutput(Slot slot)
    {
        long now = Environment.TickCount64;
        if (slot.Faulted)
        {
            TeardownOutput(slot, null);
            slot.Faulted = false;
            slot.State = OutputState.Waiting;
            slot.Message = $"Reconnecting… ({slot.FaultMessage})";
            slot.RetryAt = now + 1500;
        }

        if (slot.Player != null || now < slot.RetryAt) return;

        MMDevice device;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            device = enumerator.GetDevice(slot.DeviceId);
        }
        catch
        {
            slot.State = OutputState.Waiting;
            slot.Message = "Device not found";
            slot.RetryAt = now + 3000;
            return;
        }

        if (device.State != DeviceState.Active)
        {
            slot.State = OutputState.Waiting;
            slot.Message = device.State == DeviceState.Unplugged ? "Disconnected – starts when connected" : "Not available";
            slot.RetryAt = now + 2000;
            return;
        }

        WasapiOut? player = null;
        try
        {
            slot.State = OutputState.Starting;
            slot.Message = "Starting…";
            slot.Name = SafeName(device) ?? slot.Name;

            WaveFormat mix;
            using (var client = device.AudioClient) mix = client.MixFormat;
            int channels = Math.Clamp(mix.Channels, 1, 2); // Windows maps stereo onto surround layouts itself

            var buffer = new SyncedOutputBuffer(_sourceFormat.SampleRate, mix.SampleRate, channels, _bufferMs + slot.DelayMs)
            {
                Volume = slot.Volume,
            };

            player = new WasapiOut(device, AudioClientShareMode.Shared, true, OutputLatencyMs);
            int generation = ++slot.Generation;
            player.PlaybackStopped += (_, e) => OnPlaybackStopped(slot, generation, e.Exception);
            player.Init(new SampleToWaveProvider(buffer));

            slot.Buffer = buffer; // start receiving audio
            slot.Player = player;
            player.Play();

            slot.State = OutputState.Playing;
            slot.Message = $"Playing ({mix.SampleRate / 1000.0:0.#} kHz)";
            Log.Write($"Output started: {slot.Name}, {mix.SampleRate} Hz, {channels} ch");
        }
        catch (Exception ex)
        {
            slot.Buffer = null;
            slot.Player = null;
            try { player?.Dispose(); } catch { /* ignore */ }
            slot.State = OutputState.Error;
            slot.Message = Describe(ex) + " – retrying…";
            slot.RetryAt = now + 4000;
            Log.Write($"Starting output {slot.Name} failed", ex);
        }
    }

    private void OnPlaybackStopped(Slot slot, int generation, Exception? error)
    {
        // Runs on the playback thread: only flag the problem, the maintenance pass cleans up.
        if (generation != slot.Generation || !_running) return;
        slot.FaultMessage = error != null ? Describe(error) : "playback stopped";
        slot.Faulted = true;
        slot.State = OutputState.Waiting;
        slot.Message = "Reconnecting…";
        if (error != null) Log.Write($"Output {slot.Name} stopped", error);
        Kick();
    }

    private static void TeardownOutput(Slot slot, string? message)
    {
        slot.Generation++;
        var player = slot.Player;
        slot.Player = null;
        slot.Buffer = null;
        if (player != null)
        {
            try { player.Stop(); } catch { /* device already gone */ }
            try { player.Dispose(); } catch { /* device already gone */ }
        }
        if (message != null)
        {
            slot.State = OutputState.Waiting;
            slot.Message = message;
        }
    }

    private void RaiseTimerResolution()
    {
        if (_timerResolutionRaised) return;
        try
        {
            NativeMethods.timeBeginPeriod(1);
            _timerResolutionRaised = true;
        }
        catch
        {
            // not essential
        }
    }

    private void LowerTimerResolution()
    {
        if (!_timerResolutionRaised) return;
        try { NativeMethods.timeEndPeriod(1); } catch { /* ignore */ }
        _timerResolutionRaised = false;
    }

    private static string? SafeName(MMDevice device)
    {
        try { return device.FriendlyName; }
        catch { return null; }
    }

    internal static string Describe(Exception ex)
    {
        int hr = ex is COMException com ? com.ErrorCode : ex.HResult;
        return unchecked((uint)hr) switch
        {
            0x88890004 => "device disconnected",                                   // AUDCLNT_E_DEVICE_INVALIDATED
            0x8889000A => "device is used exclusively by another app",             // AUDCLNT_E_DEVICE_IN_USE
            0x88890008 => "format not supported by the device",                    // AUDCLNT_E_UNSUPPORTED_FORMAT
            0x88890010 => "the Windows Audio service is not running",              // AUDCLNT_E_SERVICE_NOT_RUNNING
            0x88890026 => "device is being reset by Windows",                      // AUDCLNT_E_RESOURCES_INVALIDATED
            0x80070490 => "device not found",                                      // E_NOTFOUND
            0x8007001F => "device is not working (driver error)",                  // ERROR_GEN_FAILURE
            _ => ex.Message,
        };
    }

    /// <summary>WASAPI loopback capture with a short polling interval (NAudio's default is 50 ms).</summary>
    private sealed class LoopbackCapture : WasapiCapture
    {
        public LoopbackCapture(MMDevice device, int bufferMs) : base(device, false, bufferMs) { }

        protected override AudioClientStreamFlags GetAudioClientStreamFlags() =>
            AudioClientStreamFlags.Loopback | base.GetAudioClientStreamFlags();
    }
}
