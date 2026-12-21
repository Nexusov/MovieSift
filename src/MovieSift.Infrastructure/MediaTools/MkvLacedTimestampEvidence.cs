using System.Buffers.Binary;
using System.Globalization;
using MovieSift.Infrastructure.Files;

namespace MovieSift.Infrastructure.MediaTools;

/// <summary>Reconstructs only codec-proven audio SimpleBlock lace timestamps that the extractor cannot express without a default.</summary>
internal static class MkvLacedTimestampEvidence
{
    private const int MaximumElements = 10_000_000;
    private const int MaximumFrames = 10_000_000;
    private const int MaximumHeaderReadBytes = 128 * 1024 * 1024;
    private const int MaximumDepth = 4;
    private const int MaximumPendingFrames = 4096;
    private const int HeaderBytes = 16;
    private const decimal NanosecondsPerMillisecond = 1_000_000;
    private const decimal NanosecondsPerSecond = 1_000_000_000;
    private const decimal ExtractorRoundingNanoseconds = 1;
    private const ulong Segment = 0x18538067;
    private const ulong Info = 0x1549a966;
    private const ulong TimestampScale = 0x2ad7b1;
    private const ulong Cluster = 0x1f43b675;
    private const ulong ClusterTimestamp = 0xe7;
    private const ulong BlockGroup = 0xa0;
    private const ulong SimpleBlock = 0xa3;
    private const ulong Block = 0xa1;

    private const int ReadAheadBytes = 256 * 1024;
    private const int MaximumTracks = 64;
    private const string TimestampHeader = "# timestamp format v2";

    /// <summary>One read-only pass per stage. The regular-file handles are synchronous; never walk a movie on the UI thread.</summary>
    internal static Task<string?> ValidateAsync(string path, IReadOnlyList<LacedAudioTrack> tracks, CancellationToken cancellationToken) =>
        Task.Run(() => Validate(path, tracks, cancellationToken), cancellationToken);

    private static string? Validate(string path, IReadOnlyList<LacedAudioTrack> targets, CancellationToken cancellationToken)
    {
        if (targets.Count is 0 or > MaximumTracks)
        {
            return "Unsupported laced audio track count.";
        }

        using var source = FileSourceAccess.OpenRegularReadStream(path, FileOptions.SequentialScan);
        var tracks = new Dictionary<ulong, TrackClock>();

        try
        {
            foreach (var target in targets)
            {
                if (target.Number == 0 || target.SamplingFrequency <= 0 ||
                    !tracks.TryAdd(target.Number, new TrackClock(target)))
                {
                    return $"Invalid or ambiguous audio TrackNumber {target.Number}.";
                }

                tracks[target.Number].Open();
            }

            Traverse(source, tracks, cancellationToken);

            foreach (var track in tracks.Values)
            {
                track.Complete();
            }

            return null;
        }
        catch (InvalidDataException exception)
        {
            return exception.Message;
        }
        catch (OverflowException)
        {
            return "Audio timeline exceeds supported numeric bounds.";
        }
        finally
        {
            foreach (var track in tracks.Values)
            {
                track.Dispose();
            }
        }
    }

    private static void Traverse(FileStream source, Dictionary<ulong, TrackClock> tracks, CancellationToken cancellationToken)
    {
        var elements = 0;
        var readBytes = 0;
        var frames = 0;
        var scale = 1_000_000UL;
        var sawScale = false;
        var sourceLength = source.Length;
        var buffer = new byte[ReadAheadBytes];
        var windowOffset = -1L;
        var windowLength = 0;
        Visit(0, sourceLength, 0, null, 0);

        /// <summary>Visits only valid Matroska parent relationships, skipping encoded media payloads by their finite lengths.</summary>
        void Visit(long start, long end, ulong parent, ulong? clusterTime, int depth)
        {
            if (depth > MaximumDepth)
            {
                throw new InvalidDataException("Matroska nesting limit exceeded.");
            }

            var position = start;
            var currentClusterTime = clusterTime;

            while (position < end)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (++elements > MaximumElements)
                {
                    throw new InvalidDataException("Matroska element limit exceeded.");
                }

                var bytes = Read(position, HeaderBytes);
                var cursor = 0;

                if (!MkvBlockLayout.Vint(bytes, ref cursor, true, out var identifier, out _) ||
                    !MkvBlockLayout.Vint(bytes, ref cursor, false, out var size, out var unknown))
                {
                    throw new InvalidDataException("Malformed Matroska element header.");
                }

                var payload = position + cursor;

                if (payload > end || unknown && identifier != Segment || !unknown && size > (ulong)(end - payload))
                {
                    throw new InvalidDataException("Matroska element exceeds its enclosing structure.");
                }

                var elementEnd = unknown ? end : payload + (long)size;
                var nested = parent switch
                {
                    0 => identifier == Segment,
                    Segment => identifier is Info or Cluster,
                    Cluster => identifier == BlockGroup,
                    _ => false
                };

                if (nested)
                {
                    Visit(payload, elementEnd, identifier, identifier == BlockGroup ? currentClusterTime : null, depth + 1);
                }

                if (parent == Info && identifier == TimestampScale)
                {
                    if (sawScale || frames != 0)
                    {
                        throw new InvalidDataException("Duplicate or late Matroska timestamp scale.");
                    }

                    scale = ReadUnsigned(payload, elementEnd - payload);
                    sawScale = true;

                    if (scale == 0 || scale > 1_000_000_000)
                    {
                        throw new InvalidDataException("Invalid Matroska timestamp scale.");
                    }
                }

                if (parent == Cluster && identifier == ClusterTimestamp)
                {
                    if (currentClusterTime is not null)
                    {
                        throw new InvalidDataException("Duplicate cluster timestamp.");
                    }

                    currentClusterTime = ReadUnsigned(payload, elementEnd - payload);
                }

                var simple = parent == Cluster && identifier == SimpleBlock;
                var grouped = parent == BlockGroup && identifier == Block;

                if (simple || grouped)
                {
                    ReadBlock(payload, elementEnd - payload, simple, currentClusterTime);
                }

                position = elementEnd;
            }
        }

        void ReadBlock(long offset, long length, bool simple, ulong? clusterTime)
        {
            var bytes = Read(offset, (int)Math.Min(HeaderBytes, length));
            var cursor = 0;

            if (!MkvBlockLayout.Vint(bytes, ref cursor, false, out var number, out _))
            {
                throw new InvalidDataException("Invalid Matroska block TrackNumber.");
            }

            if (!tracks.TryGetValue(number, out var track))
            {
                return;
            }

            if (clusterTime is null || bytes.Length - cursor < 3)
            {
                throw track.Invalid("Missing cluster time or truncated block header.");
            }

            var relative = BinaryPrimitives.ReadInt16BigEndian(bytes[cursor..]);
            var anchor = ((decimal)clusterTime.Value + relative) * scale;
            track.BeginBlock(anchor);

            if (!simple)
            {
                throw track.Invalid("A BlockGroup cannot prove the missing audio duration.");
            }

            Span<long> lengths = stackalloc long[MkvBlockLayout.MaximumFrames];
            var prefix = Window(offset, (int)Math.Min(MkvBlockLayout.MaximumHeaderBytes, length));

            if (!MkvBlockLayout.TryRead(prefix, length, ref cursor, lengths, out var count))
            {
                throw track.Invalid("Invalid or oversized Matroska lace descriptor.");
            }

            Charge(Math.Max(0, cursor - HeaderBytes));
            var frameOffset = offset + cursor;

            for (var index = 0; index < count; index++)
            {
                if (++frames > MaximumFrames)
                {
                    throw track.Invalid("Audio frame limit exceeded.");
                }

                var lengthBytes = lengths[index];

                if (lengthBytes < HeaderBytes || !track.Request.MatchesFrame(Read(frameOffset, HeaderBytes), lengthBytes))
                {
                    throw track.Invalid($"Frame {index + 1} has an inconsistent header, length ({lengthBytes} bytes) or codec clock.");
                }

                track.AddFrame(index);
                frameOffset += lengthBytes;
            }
        }

        void Charge(int length)
        {
            if (length > MaximumHeaderReadBytes - readBytes)
            {
                throw new InvalidDataException("Audio header read limit exceeded.");
            }

            readBytes += length;
        }

        ReadOnlySpan<byte> Read(long offset, int length)
        {
            Charge(length);
            return Window(offset, length);
        }

        // Charge only inspected headers and frame prefixes. Nearby reads reuse one bounded read-ahead window.
        ReadOnlySpan<byte> Window(long offset, int length)
        {
            var count = (int)Math.Min(length, sourceLength - offset);

            if (offset < windowOffset || offset - windowOffset > windowLength - count)
            {
                windowOffset = offset;
                windowLength = (int)Math.Min(buffer.Length, sourceLength - offset);
                source.Position = offset;
                source.ReadExactly(buffer.AsSpan(0, windowLength));
            }

            return buffer.AsSpan((int)(offset - windowOffset), count);
        }

        ulong ReadUnsigned(long offset, long length)
        {
            if (length is < 1 or > 8)
            {
                throw new InvalidDataException("Invalid Matroska timestamp field length.");
            }

            ulong value = 0;

            foreach (var part in Read(offset, (int)length))
            {
                value = (value << 8) | part;
            }

            return value;
        }
    }

    /// <summary>Per-track state. Only verification opens timestamp files; preparation validates the same overlap bound.</summary>
    private sealed class TrackClock(LacedAudioTrack request) : IDisposable
    {
        private readonly PriorityQueue<decimal, decimal> pending = new();
        private StreamReader? extracted;
        private StreamWriter? reference;
        private decimal? anchor;
        private decimal lastWritten;
        private decimal frameDuration;

        internal LacedAudioTrack Request => request;

        internal void Open()
        {
            frameDuration = request.SamplesPerFrame * NanosecondsPerSecond / request.SamplingFrequency;

            if (request.Timestamps is not { } paths)
            {
                return;
            }

            extracted = File.OpenText(paths.Extracted);

            if (extracted.ReadLine() != TimestampHeader)
            {
                throw Invalid("Missing extractor timestamp header.");
            }

            reference = new StreamWriter(new FileStream(paths.Reference, FileMode.CreateNew, FileAccess.Write, FileShare.None));
            reference.WriteLine(TimestampHeader);
        }

        internal void BeginBlock(decimal timestamp)
        {
            var previous = anchor;
            anchor = timestamp;

            if (timestamp < previous)
            {
                throw Invalid("Block timestamps are out of order.");
            }

            FlushBefore(timestamp);
        }

        internal void AddFrame(int index)
        {
            if (pending.Count >= MaximumPendingFrames)
            {
                throw Invalid("Audio overlap limit exceeded.");
            }

            RequireAnchor();
            var time = anchor!.Value + index * frameDuration;
            pending.Enqueue(time, time);
        }

        internal void Complete()
        {
            if (anchor is null)
            {
                throw Invalid("No matching audio frames.");
            }

            if (reference is null)
            {
                return;
            }

            // The pinned extractor repeats the last anchor as its separate unknown-duration terminal.
            RequireAnchor();

            if (extracted!.ReadLine() is not null)
            {
                throw Invalid("Extra extractor timestamp.");
            }

            FlushBefore(decimal.MaxValue);
            Write(lastWritten);
        }

        private void RequireAnchor()
        {
            if (extracted is null)
            {
                return;
            }

            var valid = decimal.TryParse(extracted.ReadLine(), NumberStyles.Float, CultureInfo.InvariantCulture, out var milliseconds);

            if (!valid || Math.Abs(milliseconds * NanosecondsPerMillisecond - anchor!.Value) > ExtractorRoundingNanoseconds)
            {
                throw Invalid("Extractor timestamp disagrees with the source block anchor.");
            }
        }

        private void FlushBefore(decimal boundary)
        {
            while (pending.TryPeek(out var timestamp, out _) && timestamp <= boundary)
            {
                pending.Dequeue();

                if (reference is not null)
                {
                    Write(timestamp);
                }
            }
        }

        private void Write(decimal timestamp)
        {
            reference!.WriteLine((timestamp / NanosecondsPerMillisecond).ToString("0.######", CultureInfo.InvariantCulture));
            lastWritten = timestamp;
        }

        internal InvalidDataException Invalid(string reason)
        {
            var position = anchor is null ? "" : FormattableString.Invariant($" at {anchor / NanosecondsPerMillisecond:0.######} ms");
            return new($"{request.Codec} track {request.Id} (TrackNumber {request.Number}){position}: {reason}");
        }

        public void Dispose()
        {
            extracted?.Dispose();
            reference?.Dispose();
        }
    }
}

internal sealed class LacedAudioTrack
{
    internal int Id { get; }
    internal ulong Number { get; }
    internal MkvTimestampPaths? Timestamps { get; }
    private DtsCoreFrameHeader? DtsHeader { get; }

    internal LacedAudioTrack(int id, ulong number, DtsCoreFrameHeader header, MkvTimestampPaths? timestamps = null)
        : this(id, number, timestamps)
    {
        DtsHeader = header;
    }

    private LacedAudioTrack(int id, ulong number, MkvTimestampPaths? timestamps)
    {
        Id = id;
        Number = number;
        Timestamps = timestamps;
    }

    internal static LacedAudioTrack Ac3(int id, ulong number, MkvTimestampPaths timestamps) => new(id, number, timestamps);


    internal string Codec => DtsHeader is null ? "AC-3" : "DTS";
    internal int SamplesPerFrame => DtsHeader?.SamplesPerFrame ?? Ac3DefaultDurationPolicy.SamplesPerFrame;
    internal int SamplingFrequency => DtsHeader?.SamplingFrequency ?? Ac3DefaultDurationPolicy.SamplingFrequency;

    internal bool MatchesFrame(ReadOnlySpan<byte> prefix, long length)
    {
        if (DtsHeader is null)
        {
            return Ac3DefaultDurationPolicy.MatchesFrame(prefix, length);
        }

        var actual = DtsCoreHeaderEvidence.Parse(prefix);
        return actual is not null && actual.FrameBytes == length && actual.SamplingFrequency == SamplingFrequency
            && actual.SamplesPerFrame == SamplesPerFrame && actual.Channels == DtsHeader.Channels;
    }
}

internal sealed record MkvTimestampPaths(string Extracted, string Reference);
