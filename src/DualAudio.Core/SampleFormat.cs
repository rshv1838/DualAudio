using NAudio.Wave;

namespace DualAudio.Core;

/// <summary>Sample encodings the engine understands.</summary>
public enum SampleKind
{
    Unsupported,
    Float32,
    Float64,
    Pcm16,
    Pcm24,
    Pcm32,
}

/// <summary>A minimal description of an interleaved PCM/float stream.</summary>
public readonly record struct SampleFormat(SampleKind Kind, int SampleRate, int Channels)
{
    private static readonly Guid SubtypePcm = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid SubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");

    public bool IsSupported => Kind != SampleKind.Unsupported && SampleRate > 0 && Channels > 0;

    public int BytesPerSample => Kind switch
    {
        SampleKind.Float32 => 4,
        SampleKind.Float64 => 8,
        SampleKind.Pcm16 => 2,
        SampleKind.Pcm24 => 3,
        SampleKind.Pcm32 => 4,
        _ => 0,
    };

    public int BytesPerFrame => BytesPerSample * Channels;

    public static SampleFormat FromWaveFormat(WaveFormat format)
    {
        bool isFloat;
        switch (format.Encoding)
        {
            case WaveFormatEncoding.IeeeFloat:
                isFloat = true;
                break;
            case WaveFormatEncoding.Pcm:
                isFloat = false;
                break;
            case WaveFormatEncoding.Extensible when format is WaveFormatExtensible ext:
                if (ext.SubFormat == SubtypeIeeeFloat) isFloat = true;
                else if (ext.SubFormat == SubtypePcm) isFloat = false;
                else return new SampleFormat(SampleKind.Unsupported, format.SampleRate, format.Channels);
                break;
            default:
                return new SampleFormat(SampleKind.Unsupported, format.SampleRate, format.Channels);
        }

        var kind = (isFloat, format.BitsPerSample) switch
        {
            (true, 32) => SampleKind.Float32,
            (true, 64) => SampleKind.Float64,
            (false, 16) => SampleKind.Pcm16,
            (false, 24) => SampleKind.Pcm24,
            (false, 32) => SampleKind.Pcm32,
            _ => SampleKind.Unsupported,
        };
        return new SampleFormat(kind, format.SampleRate, format.Channels);
    }

    public override string ToString() => $"{SampleRate} Hz, {Channels} ch, {Kind}";
}
