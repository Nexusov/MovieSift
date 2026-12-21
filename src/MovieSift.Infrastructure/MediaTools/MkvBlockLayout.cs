namespace MovieSift.Infrastructure.MediaTools;

/// <summary>Decodes bounded Matroska block lacing for both first-frame inspection and full DTS validation.</summary>
internal static class MkvBlockLayout
{
    internal const int MaximumHeaderBytes = 4096;
    internal const int MaximumFrames = byte.MaxValue + 1;

    /// <summary>Starts after TrackNumber and returns the first payload offset and the exact size of every frame.</summary>
    internal static bool TryRead(ReadOnlySpan<byte> prefix, long length, ref int cursor, Span<long> lengths, out int count)
    {
        count = 1;

        if (prefix.Length - cursor < 3)
        {
            return false;
        }

        var lacing = prefix[cursor + 2] & 6;
        cursor += 3;

        if (lacing != 0)
        {
            if (cursor >= prefix.Length || prefix[cursor] == 0)
            {
                return false;
            }

            count = prefix[cursor++] + 1;
        }

        if (lacing is 0 or 4)
        {
            var available = length - cursor;

            if (available <= 0 || available % count != 0)
            {
                return false;
            }

            lengths[..count].Fill(available / count);
            return true;
        }

        long remaining = length;

        for (var index = 0; index < count - 1; index++)
        {
            long size = 0;

            if (lacing == 2)
            {
                byte part;
                do
                {
                    if (cursor >= prefix.Length)
                    {
                        return false;
                    }

                    part = prefix[cursor++];
                    size += part;
                } while (part == byte.MaxValue);
            }
            else
            {
                var before = cursor;

                // These are numeric VINTs, not element sizes. All value bits set is a valid lace value.
                if (!Vint(prefix, ref cursor, false, out var encoded, out _))
                {
                    return false;
                }

                var width = cursor - before;
                var bias = (1L << (7 * width - 1)) - 1;
                size = index == 0 ? (long)encoded : lengths[index - 1] + (long)encoded - bias;
            }

            if (size <= 0 || size >= remaining - cursor)
            {
                return false;
            }

            lengths[index] = size;
            remaining -= size;
        }

        lengths[count - 1] = remaining - cursor;
        return lengths[count - 1] > 0;
    }

    /// <summary>Decodes bounded EBML identifiers/sizes without accepting malformed or truncated integers.</summary>
    internal static bool Vint(ReadOnlySpan<byte> bytes, ref int cursor, bool identifier, out ulong value, out bool unknown)
    {
        value = 0;
        unknown = false;

        if (cursor >= bytes.Length || bytes[cursor] == 0)
        {
            return false;
        }

        var mask = 0x80;
        var width = 1;

        while ((bytes[cursor] & mask) == 0)
        {
            mask >>= 1;
            width++;
        }

        if (width > (identifier ? 4 : 8) || bytes.Length - cursor < width)
        {
            return false;
        }

        value = identifier ? bytes[cursor] : (ulong)(bytes[cursor] & (mask - 1));
        cursor++;

        for (var index = 1; index < width; index++)
        {
            value = (value << 8) | bytes[cursor++];
        }

        unknown = !identifier && value == (1UL << (7 * width)) - 1;
        return true;
    }
}
