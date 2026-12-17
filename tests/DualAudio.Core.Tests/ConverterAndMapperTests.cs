using DualAudio.Core;
using NAudio.Wave;
using Xunit;

namespace DualAudio.Core.Tests;

public class ConverterAndMapperTests
{
    [Fact]
    public void ConvertsPcm16()
    {
        var fmt = SampleFormat.FromWaveFormat(new WaveFormat(48000, 16, 2));
        Assert.Equal(SampleKind.Pcm16, fmt.Kind);
        byte[] bytes = [0x00, 0x40, 0x00, 0xC0, 0xFF, 0x7F, 0x00, 0x80]; // 0.5, -0.5, ~1, -1
        float[] dst = [];
        int frames = SampleConverter.ToFloat(bytes, fmt, ref dst);
        Assert.Equal(2, frames);
        Assert.Equal(0.5f, dst[0], 4);
        Assert.Equal(-0.5f, dst[1], 4);
        Assert.Equal(1f, dst[2], 3);
        Assert.Equal(-1f, dst[3], 4);
    }

    [Fact]
    public void ConvertsPcm24()
    {
        var fmt = new SampleFormat(SampleKind.Pcm24, 48000, 1);
        byte[] bytes = [0x00, 0x00, 0x40, 0x00, 0x00, 0xC0]; // 0.5, -0.5
        float[] dst = [];
        Assert.Equal(2, SampleConverter.ToFloat(bytes, fmt, ref dst));
        Assert.Equal(0.5f, dst[0], 5);
        Assert.Equal(-0.5f, dst[1], 5);
    }

    [Fact]
    public void ConvertsExtensibleFloat()
    {
        var wf = new WaveFormatExtensible(44100, 32, 2);
        var fmt = SampleFormat.FromWaveFormat(wf);
        Assert.Equal(SampleKind.Float32, fmt.Kind);
        var src = new float[] { 0.25f, -0.75f, 1f, 0f };
        var bytes = new byte[16];
        Buffer.BlockCopy(src, 0, bytes, 0, 16);
        float[] dst = [];
        Assert.Equal(2, SampleConverter.ToFloat(bytes, fmt, ref dst));
        Assert.Equal(src, dst.Take(4));
    }

    [Fact]
    public void IgnoresPartialTrailingFrame()
    {
        var fmt = new SampleFormat(SampleKind.Pcm16, 48000, 2);
        float[] dst = [];
        Assert.Equal(1, SampleConverter.ToFloat(new byte[6], fmt, ref dst));
    }

    [Fact]
    public void MapsStereoToMonoAndBack()
    {
        float[] stereo = [1f, 0f, 0.5f, 0.5f];
        var mono = new float[2];
        ChannelMapper.Map(stereo, 2, mono, 1, 2);
        Assert.Equal([0.5f, 0.5f], mono);

        var back = new float[4];
        ChannelMapper.Map(mono, 1, back, 2, 2);
        Assert.Equal([0.5f, 0.5f, 0.5f, 0.5f], back);
    }

    [Fact]
    public void Downmixes51ToStereoKeepingStereoContentAtFullLevel()
    {
        // FL, FR, FC, LFE, BL, BR — stereo music in a 5.1 mix format must not get quieter.
        float[] frame = [0.8f, -0.3f, 0f, 1f, 0f, 0f];
        var st = new float[2];
        ChannelMapper.Map(frame, 6, st, 2, 1);
        Assert.Equal(0.8f, st[0], 5);
        Assert.Equal(-0.3f, st[1], 5);

        // Centre goes to both sides at -3 dB.
        float[] centre = [0f, 0f, 0.5f, 0f, 0f, 0f];
        ChannelMapper.Map(centre, 6, st, 2, 1);
        Assert.Equal(0.3536f, st[0], 3);
        Assert.Equal(0.3536f, st[1], 3);

        // Everything loud: clamped, never beyond full scale.
        float[] all = [1f, 1f, 1f, 1f, 1f, 1f];
        ChannelMapper.Map(all, 6, st, 2, 1);
        Assert.Equal(1f, st[0], 4);
        Assert.Equal(1f, st[1], 4);
    }
}
