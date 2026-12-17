using System.Diagnostics;
using DualAudio.Core;
using Xunit;
using Xunit.Abstractions;

namespace DualAudio.Core.Tests;

public class SyncedOutputBufferTests
{
    private readonly ITestOutputHelper _out;
    public SyncedOutputBufferTests(ITestOutputHelper output) => _out = output;

    /// <summary>
    /// Discrete-event simulation of one capture device feeding one output device whose clock is
    /// off by <paramref name="driftPpm"/>. Capture delivers bursty packets, the output pulls
    /// fixed-size chunks, as WASAPI does.
    /// </summary>
    private sealed class Simulation
    {
        public readonly SyncedOutputBuffer Buffer;
        private readonly int _inRate, _outRate, _channels;
        private readonly double _captureInterval, _outputInterval;
        private readonly int _captureFrames, _outputFrames;
        private readonly double _frequency;
        private double _tCapture, _tOutput;
        private long _capturedFrames;
        private readonly float[] _captureBuf, _outputBuf;
        public readonly List<float> Output = new();
        public readonly List<double> FillSamples = new();
        public readonly List<double> AdjustSamples = new();
        private double _now;
        public bool CapturePaused;
        public bool RecordOutput = true;

        public Simulation(int inRate, int outRate, int channels, double targetMs, double driftPpm,
            double captureMs = 10, double outputMs = 10, double frequency = 1000)
        {
            _inRate = inRate; _outRate = outRate; _channels = channels; _frequency = frequency;
            Buffer = new SyncedOutputBuffer(inRate, outRate, channels, targetMs, clock: () => _now);
            _captureFrames = (int)(inRate * captureMs / 1000);
            _outputFrames = (int)(outRate * outputMs / 1000);
            _captureInterval = _captureFrames / (double)inRate;
            // The output clock runs fast by driftPpm, so its chunks come slightly more often.
            _outputInterval = _outputFrames / (outRate * (1 + driftPpm * 1e-6));
            _captureBuf = new float[_captureFrames * channels];
            _outputBuf = new float[_outputFrames * channels];
            _tOutput = 0.0123; // arbitrary phase offset between the two clocks
        }

        public double Time => Math.Min(_tCapture, _tOutput);

        public void RunUntil(double seconds)
        {
            while (Time < seconds)
            {
                if (_tCapture <= _tOutput)
                {
                    _now = _tCapture;
                    if (!CapturePaused)
                    {
                        for (int f = 0; f < _captureFrames; f++)
                        {
                            float v = 0.5f * (float)Math.Sin(2 * Math.PI * _frequency * (_capturedFrames + f) / _inRate);
                            for (int c = 0; c < _channels; c++) _captureBuf[f * _channels + c] = v;
                        }
                        Buffer.Write(_captureBuf, _captureFrames);
                    }
                    _capturedFrames += _captureFrames; // source time keeps running even when "silent"
                    _tCapture += _captureInterval;
                }
                else
                {
                    _now = _tOutput;
                    FillSamples.Add(Buffer.BufferedMs);
                    int n = Buffer.Read(_outputBuf, 0, _outputBuf.Length);
                    AdjustSamples.Add(Buffer.RateAdjustmentPpm);
                    Assert.Equal(_outputBuf.Length, n);
                    if (RecordOutput)
                        for (int i = 0; i < n; i += _channels) Output.Add(_outputBuf[i]);
                    _tOutput += _outputInterval;
                }
            }
        }
    }

    [Theory]
    [InlineData(48000, 48000, 0)]
    [InlineData(48000, 48000, 150)]
    [InlineData(48000, 48000, -250)]
    [InlineData(48000, 44100, 120)]
    [InlineData(44100, 48000, -80)]
    public void FillLevelConvergesToTargetDespiteClockDrift(int inRate, int outRate, double driftPpm)
    {
        const double target = 60;
        var sim = new Simulation(inRate, outRate, 2, target, driftPpm, captureMs: 25, outputMs: 10) { RecordOutput = false };
        sim.RunUntil(60);
        long underrunsAfterWarmup = sim.Buffer.Underruns;
        int start = sim.FillSamples.Count;
        sim.RunUntil(180);

        var tail = sim.FillSamples.Skip(start).ToArray();
        var adj = sim.AdjustSamples.Skip(start).ToArray();
        // The fill level is sampled just before each 10 ms read, i.e. about half a read above the
        // time-averaged level that the controller steers to the target.
        double avg = tail.Average();
        double firstHalf = tail.Take(tail.Length / 2).Average(), secondHalf = tail.Skip(tail.Length / 2).Average();
        _out.WriteLine($"{inRate}->{outRate} drift {driftPpm} ppm: avg fill {avg:F2} ms (target {target}), " +
                       $"halves {firstHalf:F2}/{secondHalf:F2}, min {tail.Min():F1} max {tail.Max():F1}, " +
                       $"correction avg {adj.Average():F0} ppm (range {adj.Min():F0}..{adj.Max():F0}), " +
                       $"underruns {sim.Buffer.Underruns}, resyncs {sim.Buffer.Resyncs}");

        Assert.InRange(avg, target + 3, target + 7);
        Assert.InRange(Math.Abs(firstHalf - secondHalf), 0, 1.0);
        Assert.Equal(underrunsAfterWarmup, sim.Buffer.Underruns);
        Assert.Equal(0, sim.Buffer.Overflows);
        Assert.InRange(adj.Average(), -driftPpm - 15, -driftPpm + 15);
        Assert.InRange(adj.Max() - adj.Min(), 0, 60);
    }

    [Fact]
    public void TwoOutputsWithDifferentClocksStayAligned()
    {
        var a = new Simulation(48000, 48000, 2, 60, +180) { RecordOutput = false };
        var b = new Simulation(48000, 44100, 2, 60, -220) { RecordOutput = false };
        a.RunUntil(30); b.RunUntil(30);
        int sa = a.FillSamples.Count, sb = b.FillSamples.Count;
        a.RunUntil(600); b.RunUntil(600); // ten minutes

        double avgA = a.FillSamples.Skip(sa).Average();
        double avgB = b.FillSamples.Skip(sb).Average();
        _out.WriteLine($"A {avgA:F2} ms, B {avgB:F2} ms, difference {Math.Abs(avgA - avgB):F2} ms");
        // Without correction 400 ppm of relative drift would be 240 ms apart after 10 minutes.
        Assert.True(Math.Abs(avgA - avgB) < 3, $"outputs drifted apart: {avgA:F2} vs {avgB:F2} ms");
    }

    [Fact]
    public void OutputIsCleanAndContinuous()
    {
        var sim = new Simulation(48000, 44100, 2, 50, 300, captureMs: 10, outputMs: 10, frequency: 1000);
        sim.RunUntil(20);

        // Skip start-up; analyse 10 s of steady state.
        var y = sim.Output.Skip(44100 * 8).Take(44100 * 10).ToArray();
        double rms = Math.Sqrt(y.Select(v => (double)v * v).Average());
        double maxStep = 0;
        for (int i = 1; i < y.Length; i++) maxStep = Math.Max(maxStep, Math.Abs(y[i] - y[i - 1]));

        // Ideal 1 kHz sine of amplitude 0.5 sampled at 44.1 kHz: rms 0.3536, max step 0.5*2*pi*1000/44100 = 0.0712
        _out.WriteLine($"rms {rms:F4}, max step {maxStep:F4}, underruns {sim.Buffer.Underruns}");
        Assert.InRange(rms, 0.3536 * 0.99, 0.3536 * 1.01);
        Assert.True(maxStep < 0.0712 * 1.05, $"discontinuity detected (max step {maxStep:F4})");
    }

    [Fact]
    public void DelayChangesApplyImmediately()
    {
        var sim = new Simulation(48000, 48000, 2, 60, 0) { RecordOutput = false };
        sim.RunUntil(5);
        sim.Buffer.SetTargetLatency(60 + 200);
        sim.RunUntil(5.6);
        int start = sim.FillSamples.Count;
        sim.RunUntil(8);
        double avgUp = sim.FillSamples.Skip(start).Average();

        sim.Buffer.SetTargetLatency(60);
        sim.RunUntil(8.2);
        start = sim.FillSamples.Count;
        sim.RunUntil(10);
        double avgDown = sim.FillSamples.Skip(start).Average();

        _out.WriteLine($"after +200 ms: {avgUp:F1} ms, after reset: {avgDown:F1} ms");
        Assert.InRange(avgUp, 255, 265);
        Assert.InRange(avgDown, 55, 65);
    }

    [Fact]
    public void RecoversAfterSourceGoesSilent()
    {
        var sim = new Simulation(48000, 48000, 2, 60, 50);
        sim.RunUntil(5);
        sim.CapturePaused = true;   // loopback capture delivers nothing while nothing plays
        sim.RunUntil(7);
        Assert.True(sim.Buffer.IsBuffering);
        Assert.True(sim.Buffer.Underruns >= 1);
        long underruns = sim.Buffer.Underruns;

        sim.CapturePaused = false;
        sim.RunUntil(12);
        int start = sim.FillSamples.Count;
        sim.RunUntil(30);
        double avg = sim.FillSamples.Skip(start).Average();
        _out.WriteLine($"after silence: avg fill {avg:F1} ms, underruns {sim.Buffer.Underruns}");
        Assert.False(sim.Buffer.IsBuffering);
        Assert.Equal(underruns, sim.Buffer.Underruns);
        Assert.InRange(avg, 60, 70); // pre-read samples sit ~5 ms above the 60 ms time-average
    }

    [Fact]
    public void VolumeIsApplied()
    {
        var buf = new SyncedOutputBuffer(48000, 48000, 1, 10);
        var input = Enumerable.Repeat(0.5f, 4800).ToArray();
        buf.Write(input, input.Length);
        buf.Volume = 0.5f;
        var output = new float[2400];
        buf.Read(output, 0, output.Length);
        // After the resampler's short start-up transient the level is 0.5 * 0.5.
        Assert.InRange(output[^1], 0.245f, 0.255f);
    }

    [Fact]
    public void OverflowKeepsNewestAudio()
    {
        var buf = new SyncedOutputBuffer(48000, 48000, 1, 50, capacitySeconds: 1);
        var chunk = new float[48000];
        buf.Write(chunk, chunk.Length);
        buf.Write(chunk, 4800);
        Assert.Equal(1, buf.Overflows);
        Assert.InRange(buf.BufferedMs, 999, 1001);
    }

    [Fact]
    public void ResamplingIsCheapEnough()
    {
        var buf = new SyncedOutputBuffer(48000, 44100, 2, 60);
        var input = new float[480 * 2];
        var output = new float[441 * 2];
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 6000; i++) // 60 s of audio
        {
            buf.Write(input, 480);
            buf.Read(output, 0, output.Length);
        }
        sw.Stop();
        _out.WriteLine($"60 s of stereo audio resampled in {sw.ElapsedMilliseconds} ms");
        Assert.True(sw.ElapsedMilliseconds < 3000);
    }
}
