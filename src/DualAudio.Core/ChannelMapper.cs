namespace DualAudio.Core;

/// <summary>Up/down-mixes interleaved float frames between channel counts.</summary>
public static class ChannelMapper
{
    private const float Minus3dB = 0.70710678f;

    /// <summary>
    /// Maps <paramref name="frames"/> frames from <paramref name="source"/> (<paramref name="sourceChannels"/>
    /// channels) into <paramref name="destination"/> (<paramref name="destinationChannels"/> channels).
    /// Channel order is assumed to follow the Windows convention (FL, FR, FC, LFE, BL, BR, SL, SR).
    /// </summary>
    public static void Map(ReadOnlySpan<float> source, int sourceChannels, Span<float> destination, int destinationChannels, int frames)
    {
        if (sourceChannels <= 0 || destinationChannels <= 0) throw new ArgumentOutOfRangeException(nameof(sourceChannels));
        if (source.Length < frames * sourceChannels) throw new ArgumentException("Source too short", nameof(source));
        if (destination.Length < frames * destinationChannels) throw new ArgumentException("Destination too short", nameof(destination));

        if (sourceChannels == destinationChannels)
        {
            source[..(frames * sourceChannels)].CopyTo(destination);
            return;
        }

        if (sourceChannels == 1)
        {
            // Mono -> everything: duplicate into the front pair (or all channels if fewer than 3).
            int fill = destinationChannels <= 2 ? destinationChannels : 2;
            for (int f = 0; f < frames; f++)
            {
                float v = source[f];
                int o = f * destinationChannels;
                for (int c = 0; c < destinationChannels; c++) destination[o + c] = c < fill ? v : 0f;
            }
            return;
        }

        if (destinationChannels == 1)
        {
            if (sourceChannels == 2)
            {
                for (int f = 0; f < frames; f++) destination[f] = 0.5f * (source[2 * f] + source[2 * f + 1]);
                return;
            }

            // Multichannel -> mono: fold to stereo first (without LFE), then average.
            for (int f = 0; f < frames; f++)
            {
                DownmixToStereo(source.Slice(f * sourceChannels, sourceChannels), out float l, out float r);
                destination[f] = 0.5f * (l + r);
            }
            return;
        }

        if (destinationChannels == 2)
        {
            for (int f = 0; f < frames; f++)
            {
                DownmixToStereo(source.Slice(f * sourceChannels, sourceChannels), out float l, out float r);
                destination[2 * f] = l;
                destination[2 * f + 1] = r;
            }
            return;
        }

        // Generic: copy matching channels, silence the rest.
        for (int f = 0; f < frames; f++)
        {
            int si = f * sourceChannels, di = f * destinationChannels;
            for (int c = 0; c < destinationChannels; c++)
                destination[di + c] = c < sourceChannels ? source[si + c] : 0f;
        }
    }

    private static void DownmixToStereo(ReadOnlySpan<float> frame, out float left, out float right)
    {
        int n = frame.Length;
        if (n == 1) { left = right = frame[0]; return; }

        float l = frame[0], r = frame[1];
        if (n >= 3) { l += Minus3dB * frame[2]; r += Minus3dB * frame[2]; } // centre
        // frame[3] is LFE: dropped (headphones/BT speakers reproduce bass from the mains).
        if (n >= 6) { l += Minus3dB * frame[4]; r += Minus3dB * frame[5]; } // back pair
        if (n >= 8) { l += Minus3dB * frame[6]; r += Minus3dB * frame[7]; } // side pair

        // No fixed attenuation (that would make ordinary stereo content much quieter);
        // just keep the rare all-channels-loud case from wrapping.
        left = Math.Clamp(l, -1f, 1f);
        right = Math.Clamp(r, -1f, 1f);
    }
}
