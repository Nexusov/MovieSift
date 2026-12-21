using MovieSift.Core.Media;

namespace MovieSift.Infrastructure.MediaTools;

/// <summary>Admits only 48 kHz AC-3. Verification must additionally prove every original syncframe and lace timestamp.</summary>
internal static class Ac3DefaultDurationPolicy
{
    internal const int SamplesPerFrame = 1536;
    internal const int SamplingFrequency = 48000;

    internal static bool PermitsAddition(TrackSemanticComparison comparison)
    {
        return IsAc3(comparison.Expected) && IsAc3(comparison.Actual)
            && !comparison.Expected.Properties.ContainsKey("default_duration")
            && comparison.Actual.Properties.GetValueOrDefault("default_duration") == "32000000";
    }

    private static bool IsAc3(MediaTrack track)
    {
        return track.Kind == TrackKind.Audio && track.Properties.GetValueOrDefault("codec_id") == "A_AC3"
            && track.Properties.GetValueOrDefault("audio_sampling_frequency") == "48000";
    }

    internal static bool MatchesFrame(ReadOnlySpan<byte> header, long length)
    {
        // At 48 kHz both frmsizecod parities have the same size. Reject E-AC-3 and reduced-rate bitstreams.
        ReadOnlySpan<int> ratesKbps = [32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384, 448, 512, 576, 640];

        if (header.Length < 6 || header[0] != 0x0b || header[1] != 0x77 || header[4] >= 38 || header[5] >> 3 != 8)
        {
            return false;
        }

        var rate = ratesKbps[header[4] >> 1];
        return length == rate * 1000 * SamplesPerFrame / (8 * SamplingFrequency);
    }
}
