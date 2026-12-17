using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace DualAudio.Core;

/// <summary>Converts raw captured bytes to interleaved 32-bit float samples.</summary>
public static class SampleConverter
{
    /// <summary>
    /// Converts <paramref name="source"/> (in <paramref name="format"/>) to floats, growing
    /// <paramref name="destination"/> if needed. Returns the number of whole frames converted.
    /// </summary>
    public static int ToFloat(ReadOnlySpan<byte> source, SampleFormat format, ref float[] destination)
    {
        if (!format.IsSupported) throw new NotSupportedException($"Unsupported sample format: {format}");

        int frames = source.Length / format.BytesPerFrame;
        int samples = frames * format.Channels;
        if (destination.Length < samples) destination = new float[Math.Max(samples, destination.Length * 2)];
        var dst = destination.AsSpan(0, samples);
        var src = source[..(samples * format.BytesPerSample)];

        switch (format.Kind)
        {
            case SampleKind.Float32:
                MemoryMarshal.Cast<byte, float>(src).CopyTo(dst);
                break;
            case SampleKind.Float64:
                var doubles = MemoryMarshal.Cast<byte, double>(src);
                for (int i = 0; i < samples; i++) dst[i] = (float)doubles[i];
                break;
            case SampleKind.Pcm16:
                for (int i = 0; i < samples; i++)
                    dst[i] = BinaryPrimitives.ReadInt16LittleEndian(src.Slice(i * 2, 2)) / 32768f;
                break;
            case SampleKind.Pcm24:
                for (int i = 0, b = 0; i < samples; i++, b += 3)
                {
                    int v = src[b] | (src[b + 1] << 8) | ((sbyte)src[b + 2] << 16);
                    dst[i] = v / 8388608f;
                }
                break;
            case SampleKind.Pcm32:
                for (int i = 0; i < samples; i++)
                    dst[i] = BinaryPrimitives.ReadInt32LittleEndian(src.Slice(i * 4, 4)) / 2147483648f;
                break;
        }

        return frames;
    }

    /// <summary>Largest absolute sample value, for level meters.</summary>
    public static float Peak(ReadOnlySpan<float> samples)
    {
        float peak = 0f;
        foreach (var s in samples)
        {
            float a = Math.Abs(s);
            if (a > peak) peak = a;
        }
        return peak;
    }
}
