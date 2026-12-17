using NAudio.Dsp;
using NAudio.Wave;

namespace DualAudio.Core;

/// <summary>
/// Feeds one output device from a shared capture stream.
/// <para>
/// The capture thread pushes interleaved float frames (already mapped to this output's channel
/// count, at the capture sample rate) with <see cref="Write"/>. The output device pulls frames
/// at its own sample rate through <see cref="Read"/>.
/// </para>
/// <para>
/// Every sound card / Bluetooth device runs on its own clock, so after a few minutes two outputs fed
/// from the same source drift apart. To prevent that, the buffer keeps its fill level at a fixed
/// target (base latency + per-device delay) by very slightly speeding up or slowing down the
/// resampler (at most ±0.5 %, which is inaudible). Large errors (stalls, delay changes) are
/// corrected immediately by dropping frames or inserting silence.
/// </para>
/// </summary>
public sealed class SyncedOutputBuffer : ISampleProvider
{
    /// <summary>Smoothing time constant for the fill-level measurement.</summary>
    public const double ControlTimeConstantSeconds = 1.0;

    /// <summary>Proportional gain: speed correction per second of fill error (1/s).</summary>
    public const double ControlGain = 0.1;

    /// <summary>Integral gain (1/s²); removes the steady-state offset caused by constant clock drift.</summary>
    public const double IntegralGain = 0.0025;

    /// <summary>Maximum speed correction (fraction). 0.005 = 0.5 % ≈ 8.6 cents, only reached transiently.</summary>
    public const double MaxRateAdjustment = 0.005;

    /// <summary>Fill errors larger than this are fixed at once instead of by speed correction.</summary>
    public const double ResyncThresholdSeconds = 0.08;

    private readonly object _lock = new();
    private readonly float[] _ring;
    private readonly int _capacityFrames;
    private readonly int _channels;
    private readonly int _inputRate;
    private readonly int _outputRate;
    private readonly WdlResampler _resampler;
    private readonly Func<double> _clock;

    private int _readFrame;
    private int _countFrames;
    private int _targetFrames;
    private bool _buffering = true;
    private bool _forceResync;
    private double _smoothedErrorSeconds;
    private double _integral;
    private double _rateAdjustment;
    private double _lastEventTime = double.NaN;
    private double _fillArea;
    private double _fillTime;
    private volatile float _volume = 1f;
    private long _underruns;
    private long _overflows;
    private long _resyncs;
    private long _framesWritten;

    /// <param name="clock">Monotonic time in seconds; defaults to a high-resolution stopwatch (tests inject simulated time).</param>
    public SyncedOutputBuffer(int inputSampleRate, int outputSampleRate, int channels, double targetLatencyMs,
        double capacitySeconds = 4.0, Func<double>? clock = null)
    {
        if (inputSampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(inputSampleRate));
        if (outputSampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(outputSampleRate));
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));

        _clock = clock ?? StopwatchSeconds;
        _inputRate = inputSampleRate;
        _outputRate = outputSampleRate;
        _channels = channels;
        _capacityFrames = Math.Max(1024, (int)(inputSampleRate * capacitySeconds));
        _ring = new float[_capacityFrames * channels];

        _resampler = new WdlResampler();
        _resampler.SetMode(true, 0, true, 64, 32); // windowed-sinc interpolation
        _resampler.SetFilterParms();
        _resampler.SetFeedMode(false);              // output driven: we ask for N output frames
        _resampler.SetRates(inputSampleRate, outputSampleRate);

        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(outputSampleRate, channels);
        _targetFrames = MsToFrames(targetLatencyMs);
    }

    public WaveFormat WaveFormat { get; }

    public int Channels => _channels;
    public int InputSampleRate => _inputRate;
    public int OutputSampleRate => _outputRate;

    /// <summary>Linear gain applied to the output (1 = unchanged).</summary>
    public float Volume
    {
        get => _volume;
        set => _volume = Math.Clamp(value, 0f, 4f);
    }

    /// <summary>Audio currently queued, in milliseconds.</summary>
    public double BufferedMs { get { lock (_lock) return _countFrames * 1000.0 / _inputRate; } }

    /// <summary>Fill level the buffer is steered towards, in milliseconds.</summary>
    public double TargetMs { get { lock (_lock) return _targetFrames * 1000.0 / _inputRate; } }

    /// <summary>True while waiting for enough audio to (re)start playback.</summary>
    public bool IsBuffering { get { lock (_lock) return _buffering; } }

    /// <summary>Current speed correction in parts per million.</summary>
    public double RateAdjustmentPpm { get { lock (_lock) return _rateAdjustment * 1e6; } }

    public long Underruns => Interlocked.Read(ref _underruns);
    public long Overflows => Interlocked.Read(ref _overflows);
    public long Resyncs => Interlocked.Read(ref _resyncs);
    public long FramesWritten => Interlocked.Read(ref _framesWritten);

    /// <summary>Changes the target latency (base buffer + per-device delay). Applied immediately.</summary>
    public void SetTargetLatency(double targetLatencyMs)
    {
        lock (_lock)
        {
            int frames = MsToFrames(targetLatencyMs);
            if (frames == _targetFrames) return;
            _targetFrames = frames;
            _forceResync = true;
        }
    }

    /// <summary>
    /// Queues <paramref name="frames"/> interleaved frames (this buffer's channel count, input sample rate).
    /// If the buffer is full the oldest audio is discarded.
    /// </summary>
    public void Write(ReadOnlySpan<float> interleaved, int frames)
    {
        if (frames <= 0) return;
        if (interleaved.Length < frames * _channels) throw new ArgumentException("Not enough samples for the frame count", nameof(interleaved));

        lock (_lock)
        {
            AccumulateFillLocked();
            if (frames > _capacityFrames)
            {
                // Keep only the newest audio.
                interleaved = interleaved.Slice((frames - _capacityFrames) * _channels);
                frames = _capacityFrames;
            }

            int free = _capacityFrames - _countFrames;
            if (frames > free)
            {
                DiscardLocked(frames - free);
                _overflows++;
            }

            int writeFrame = (_readFrame + _countFrames) % _capacityFrames;
            int first = Math.Min(frames, _capacityFrames - writeFrame);
            interleaved.Slice(0, first * _channels).CopyTo(_ring.AsSpan(writeFrame * _channels));
            if (frames > first)
                interleaved.Slice(first * _channels, (frames - first) * _channels).CopyTo(_ring.AsSpan(0));

            _countFrames += frames;
            _framesWritten += frames;
        }
    }

    /// <summary>Drops all queued audio and waits for the target fill level again.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _readFrame = 0;
            _countFrames = 0;
            _buffering = true;
            _integral = 0;
            ResetControlLocked();
        }
    }

    /// <summary>Called by the output device. Always fills the whole request (silence when starved).</summary>
    public int Read(float[] buffer, int offset, int count)
    {
        int frames = count / _channels;
        if (frames <= 0)
        {
            Array.Clear(buffer, offset, count);
            return count;
        }

        double adjustment;
        lock (_lock)
        {
            UpdateControlLocked(frames);
            adjustment = _rateAdjustment;
        }

        // Consuming input slightly faster (adjustment > 0) drains an over-full buffer and vice versa.
        _resampler.SetRates(_inputRate * (1.0 + adjustment), _outputRate);
        int needed = _resampler.ResamplePrepare(frames, _channels, out float[] inBuffer, out int inOffset);

        lock (_lock)
        {
            TakeLocked(inBuffer, inOffset, needed);
        }

        int produced = _resampler.ResampleOut(buffer, offset, needed, frames, _channels);
        int producedSamples = produced * _channels;

        float volume = _volume;
        if (volume != 1f)
        {
            var span = buffer.AsSpan(offset, producedSamples);
            for (int i = 0; i < span.Length; i++) span[i] *= volume;
        }

        if (producedSamples < count) Array.Clear(buffer, offset + producedSamples, count - producedSamples);
        return count;
    }

    private void UpdateControlLocked(int outputFrames)
    {
        AccumulateFillLocked();
        double averageFrames = _fillTime > 0 ? _fillArea / _fillTime : _countFrames;
        double elapsed = _fillTime;
        _fillArea = 0;
        _fillTime = 0;

        if (_forceResync && !_buffering)
        {
            _forceResync = false;
            int error = _countFrames - _targetFrames;
            if (error > 0) DiscardLocked(error);   // delay reduced: skip ahead
            else if (error < 0) _buffering = true; // delay increased: pause until refilled
            _resyncs++;
            ResetControlLocked();
            return;
        }

        if (_buffering)
        {
            _forceResync = false;
            ResetControlLocked();
            return;
        }

        double errorSeconds = (_countFrames - _targetFrames) / (double)_inputRate;

        if (errorSeconds > ResyncThresholdSeconds)
        {
            // Way too much queued (output stalled, or start-up backlog): jump to the target.
            DiscardLocked(_countFrames - _targetFrames);
            _resyncs++;
            ResetControlLocked();
            return;
        }

        if (errorSeconds < -ResyncThresholdSeconds)
        {
            // Far too little queued: refill to the target before continuing.
            _buffering = true;
            _resyncs++;
            ResetControlLocked();
            return;
        }

        // Control on the time-averaged fill level: sampling the level only when the device asks for
        // data would alias the saw-tooth caused by bursty capture packets into a slow wander.
        double dt = elapsed > 0 ? elapsed : outputFrames / (double)_outputRate;
        double averageError = (averageFrames - _targetFrames) / _inputRate;
        double alpha = dt / (ControlTimeConstantSeconds + dt);
        _smoothedErrorSeconds += alpha * (averageError - _smoothedErrorSeconds);

        double integralLimit = MaxRateAdjustment / IntegralGain;
        _integral = Math.Clamp(_integral + _smoothedErrorSeconds * dt, -integralLimit, integralLimit);

        _rateAdjustment = Math.Clamp(_smoothedErrorSeconds * ControlGain + _integral * IntegralGain,
            -MaxRateAdjustment, MaxRateAdjustment);
    }

    /// <summary>
    /// Resets the short-term state. The integral (the learned clock-drift compensation) is kept,
    /// because the devices' clocks don't change when we skip or pause.
    /// </summary>
    private void ResetControlLocked()
    {
        _smoothedErrorSeconds = 0;
        _rateAdjustment = Math.Clamp(_integral * IntegralGain, -MaxRateAdjustment, MaxRateAdjustment);
        _fillArea = 0;
        _fillTime = 0;
    }

    /// <summary>Integrates the fill level over time (call before the level changes).</summary>
    private void AccumulateFillLocked()
    {
        double now = _clock();
        if (!double.IsNaN(_lastEventTime))
        {
            double dt = now - _lastEventTime;
            if (dt > 0 && dt < 0.5 && !_buffering)
            {
                _fillArea += _countFrames * dt;
                _fillTime += dt;
            }
        }
        _lastEventTime = now;
    }

    private static readonly double TicksToSeconds = 1.0 / System.Diagnostics.Stopwatch.Frequency;
    private static double StopwatchSeconds() => System.Diagnostics.Stopwatch.GetTimestamp() * TicksToSeconds;

    private void TakeLocked(float[] destination, int offset, int frames)
    {
        if (frames <= 0) return;
        AccumulateFillLocked();

        if (_buffering)
        {
            if (_countFrames >= _targetFrames && _countFrames >= frames)
            {
                _buffering = false;
            }
            else
            {
                Array.Clear(destination, offset, frames * _channels);
                return;
            }
        }

        int take = Math.Min(frames, _countFrames);
        int first = Math.Min(take, _capacityFrames - _readFrame);
        Array.Copy(_ring, _readFrame * _channels, destination, offset, first * _channels);
        if (take > first)
            Array.Copy(_ring, 0, destination, offset + first * _channels, (take - first) * _channels);

        _readFrame = (_readFrame + take) % _capacityFrames;
        _countFrames -= take;

        if (take < frames)
        {
            Array.Clear(destination, offset + take * _channels, (frames - take) * _channels);
            _underruns++;
            _buffering = true;
        }
    }

    private void DiscardLocked(int frames)
    {
        frames = Math.Min(frames, _countFrames);
        if (frames <= 0) return;
        AccumulateFillLocked();
        _readFrame = (_readFrame + frames) % _capacityFrames;
        _countFrames -= frames;
    }

    private int MsToFrames(double ms)
    {
        double clamped = Math.Clamp(ms, 1.0, (_capacityFrames * 1000.0 / _inputRate) * 0.75);
        return Math.Max(1, (int)Math.Round(clamped * _inputRate / 1000.0));
    }
}
