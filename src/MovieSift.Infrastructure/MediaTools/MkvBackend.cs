using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Xml.Linq;
using MovieSift.Application;
using MovieSift.Application.Inspection;
using MovieSift.Application.Ports;
using MovieSift.Core.Failures;
using MovieSift.Core.Media;
using MovieSift.Core.Planning;
using MovieSift.Infrastructure.Files;
using MovieSift.Infrastructure.Processes;

namespace MovieSift.Infrastructure.MediaTools;

public sealed record MkvBackendOptions(ISourceAccess SourceAccess, MkvToolPaths Tools,
    string? ScratchDirectory = null, Action<string>? Diagnostic = null)
{
    internal Action<int>? RemuxProcessStarted { get; init; }
}

/// <summary>Implements the pinned Matroska workflow with real MKVToolNix workers and structural verification.</summary>
public sealed class MkvBackend(MkvBackendOptions options) : IMediaBackend
{
    private const int MaximumDiagnosticsCharacters = 32768;
    private static readonly TimeSpan InspectionTimeout = TimeSpan.FromMinutes(2);
    private static readonly HashSet<string> PermittedChangedTrackProperties = new(StringComparer.Ordinal)
    {
        "uid", "number", "num_index_entries", "minimum_timestamp", "language_ietf",
        "default_track", "forced_track", "enabled_track", "language", "track_name", "_source_writing_application",
        DtsDefaultDurationPolicy.EvidenceKey,
    };
    private readonly OwnedProcessRunner processRunner = new();

    /// <summary>Requests a journal-owned input copy only when retained DTS lacks a source duration.</summary>
    public MediaWorkRequirements GetWorkRequirements(RemuxPlan plan)
    {
        ValidatePlanBackend(plan.Inspection);
        return new(MkvDtsInputProjection.RequiresProjection(plan));
    }

    /// <summary>Materializes only codec-proven missing duration headers in an independently owned input copy.</summary>
    public async Task PrepareInputAsync(PrepareInputRequest request)
    {
        ValidatePlanBackend(request.Plan.Inspection);
        await ValidateToolsAsync(request.CancellationToken).ConfigureAwait(false);
        var preparation = new MkvDtsInputProjection(new(options.SourceAccess, options.Tools.MkvPropEdit, RunAsync));
        await preparation.PrepareAsync(request).ConfigureAwait(false);
    }

    /// <summary>Inspects the detected container, required properties, and supported chapter/tag structures.</summary>
    public async Task<MediaInspection> InspectAsync(InspectRequest request)
    {
        request.Progress?.Report(InspectionStage.CheckingTools);
        var toolsStarted = Stopwatch.GetTimestamp();
        await ValidateToolsAsync(request.CancellationToken).ConfigureAwait(false);
        ReportInspectionTiming("tools", toolsStarted);
        var revision = await options.SourceAccess.ReadRevisionAsync(new SourceRequest(
            request.SourcePath, request.CancellationToken)).ConfigureAwait(false);
        request.Progress?.Report(InspectionStage.ReadingContainer);
        var inspection = await IdentifyAsync(new IdentifyRequest(revision, request.CancellationToken, request.Progress)).ConfigureAwait(false);
        var scratch = CreateScratchDirectory();
        var terminationConfirmed = true;

        try
        {
            request.Progress?.Report(InspectionStage.ReadingMetadata);
            var metadataStarted = Stopwatch.GetTimestamp();
            var metadata = await ExtractMetadataAsync(new MetadataExtraction(inspection, scratch, request.CancellationToken)).ConfigureAwait(false);
            ReportInspectionTiming("metadata", metadataStarted);
            return MkvReportedTrackSizes.Apply(inspection, metadata.Tags);
        }
        catch (OperationFailureException exception) when (exception.Failure.Code == ErrorCode.ProcessTerminationFailed)
        {
            terminationConfirmed = false;
            throw;
        }
        finally
        {

            if (terminationConfirmed)
            {
                DeleteScratchDirectory(scratch);
            }
        }
    }

    /// <summary>Runs only the approved retention command and reports documented machine progress.</summary>
    public async Task<ToolOutcome> RemuxAsync(RemuxRequest request)
    {
        ValidatePlanBackend(request.Plan.Inspection);
        await ValidateToolsAsync(request.CancellationToken).ConfigureAwait(false);
        var requiresProjection = MkvDtsInputProjection.RequiresProjection(request.Plan);

        if (requiresProjection != (request.InputProjection is not null))
        {
            throw Failure(new BackendFailure(ErrorCode.OwnershipInvalid, "The approved DTS plan requires its reserved input projection."));
        }

        if (request.InputProjection is { } projection)
        {

            if (projection.OriginalSource != request.Plan.Inspection.Source)
            {
                throw Failure(new BackendFailure(ErrorCode.OwnershipInvalid, "The input projection belongs to a different source revision."));
            }

            OwnedInputProjectionAccess.Validate(projection);
        }

        if (!Path.IsPathFullyQualified(request.CandidatePath) || Path.Exists(request.CandidatePath)
            || Path.GetFullPath(request.CandidatePath) == request.Plan.Inspection.Source.FullPath)
        {
            throw Failure(new(ErrorCode.OwnershipInvalid, "The remux candidate must be a new file distinct from the original."));
        }

        var result = await RunAsync(new ProcessRequest(options.Tools.MkvMerge, MkvArguments.BuildRemux(request),
            MaximumDiagnosticsCharacters, null,
            line => ReportProgress(new ProgressLine(line, request.Progress)), request.CancellationToken,
            ProcessStarted: options.RemuxProcessStarted)).ConfigureAwait(false);
        var disposition = result.ExitCode switch
        {
            0 => ToolDisposition.Success,
            1 => ToolDisposition.WarningReview,
            _ => ToolDisposition.Failure
        };
        if (disposition != ToolDisposition.Failure && request.Plan.RetainedTracks.Any(DtsDefaultDurationPolicy.IsDts))
        {
            await RestoreOpusDelayAsync(request).ConfigureAwait(false);
        }

        return new ToolOutcome(result.ExitCode, CombineDiagnostics(result), disposition);
    }

    /// <summary>The generic Matroska packetizer drops CodecDelay on Opus tracks when DTS passthrough is active.</summary>
    private async Task RestoreOpusDelayAsync(RemuxRequest request)
    {
        var edits = MkvArguments.OpusDelayEdits(request);

        if (edits.Count == 0)
        {
            return;
        }

        var token = request.CancellationToken;
        var created = await options.SourceAccess.ReadRevisionAsync(new(request.CandidatePath, token)).ConfigureAwait(false);
        var source = request.Plan.Inspection.Source;

        if (created.FileIdentity == source.FileIdentity || created.FileIdentity == request.InputProjection?.CreatedFile.FileIdentity)
        {
            throw Failure(new(ErrorCode.OwnershipInvalid, "Opus delay restoration requires a distinct candidate."));
        }

        FileSourceAccess.ValidateReplaceableSource(created);
        var edit = await RunAsync(new(options.Tools.MkvPropEdit, edits, MaximumDiagnosticsCharacters, null, null, token)).ConfigureAwait(false);

        if (edit.ExitCode != 0 || edit.OutputTruncated || edit.StandardErrorTruncated || edit.ProtocolLineTruncated)
        {
            throw Failure(new(ErrorCode.ToolFailed, $"Candidate Opus delay restoration failed: {CombineDiagnostics(edit)}"));
        }

        OwnedInputProjectionAccess.ValidateCreatedFile(created);
    }

    /// <summary>Verifies the approved stream mapping, exact supported metadata, and per-track frame timestamps.</summary>
    public async Task<VerificationOutcome> VerifyAsync(VerifyRequest request)
    {
        ValidatePlanBackend(request.Plan.Inspection);
        await ValidateToolsAsync(request.CancellationToken).ConfigureAwait(false);
        var sourceInspection = request.Plan.Inspection;
        var candidateRevision = await options.SourceAccess.ReadRevisionAsync(new SourceRequest(
            request.CandidatePath, request.CancellationToken)).ConfigureAwait(false);
        var candidate = await IdentifyAsync(new IdentifyRequest(candidateRevision, request.CancellationToken)).ConfigureAwait(false);
        var trackFailure = CompareTracks(new TrackComparison(request.Plan.RetainedTracks, candidate.Tracks));

        if (trackFailure is not null)
        {
            return new VerificationOutcome(false, trackFailure);
        }

        if (sourceInspection.Title != candidate.Title || sourceInspection.HasChapters != candidate.HasChapters)
        {
            return new VerificationOutcome(false, "The container title or chapter presence changed.");
        }

        if (!AttachmentsMatch(new AttachmentComparison(sourceInspection.Attachments, candidate.Attachments)))
        {
            return new VerificationOutcome(false, "Attachment metadata changed.");
        }

        var sourceScratch = CreateScratchDirectory();
        var outputScratch = CreateScratchDirectory();
        var terminationConfirmed = true;

        try
        {
            var sourceMetadata = await ExtractMetadataAsync(new MetadataExtraction(
                sourceInspection, sourceScratch, request.CancellationToken)).ConfigureAwait(false);
            var outputMetadata = await ExtractMetadataAsync(new MetadataExtraction(
                candidate, outputScratch, request.CancellationToken)).ConfigureAwait(false);

            var uidMapping = request.Plan.RetainedTracks.Select((track, index) =>
                KeyValuePair.Create(track.Uid!.Value, candidate.Tracks[index].Uid!.Value)).ToDictionary();
            var expectedTags = sourceMetadata.Tags is null ? new XDocument(new XElement("Tags"))
                : MkvMetadataXml.ExpectedTags(new MkvMetadataXml.TagExpectation(sourceMetadata.Tags, uidMapping));
            var actualTags = outputMetadata.Tags ?? new XDocument(new XElement("Tags"));

            if (sourceMetadata.Chapters is not null && outputMetadata.Chapters is not null
                && !MkvMetadataXml.MatchChapters(new(sourceMetadata.Chapters, outputMetadata.Chapters), expectedTags))
            {
                return new VerificationOutcome(false, "Chapter semantic content changed.");
            }

            if (!MkvMetadataXml.Equivalent(new MkvMetadataXml.XmlComparison(expectedTags, actualTags)))
            {
                return new VerificationOutcome(false, "Global or retained-track tag semantic content changed.");
            }

            await ExtractTimestampsAsync(new TimestampExtraction(sourceInspection.Source.FullPath,
                request.Plan.RetainedTracks, sourceScratch, request.CancellationToken)).ConfigureAwait(false);
            await ExtractTimestampsAsync(new TimestampExtraction(candidate.Source.FullPath,
                candidate.Tracks, outputScratch, request.CancellationToken)).ConfigureAwait(false);

            var audioTargets = new List<LacedAudioTrack>();
            var sourcePaths = new string[candidate.Tracks.Length];

            for (var index = 0; index < candidate.Tracks.Length; index++)
            {
                var sourceTrack = request.Plan.RetainedTracks[index];
                var path = TimestampPath(new TrackPath(sourceScratch, sourceTrack.Id));
                sourcePaths[index] = path;

                var comparison = new TrackSemanticComparison(sourceTrack, candidate.Tracks[index]);
                var dts = DtsDefaultDurationPolicy.PermitsAddition(comparison);

                if (dts || Ac3DefaultDurationPolicy.PermitsAddition(comparison))
                {
                    DtsCoreFrameHeader? header = null;

                    if (!ulong.TryParse(sourceTrack.Properties.GetValueOrDefault("number"), NumberStyles.None,
                            CultureInfo.InvariantCulture, out var number) || (dts && !DtsDefaultDurationPolicy.TryReadHeader(sourceTrack, out header)))
                    {
                        return new(false, $"Missing audio evidence for retained track {sourceTrack.Id}.");
                    }

                    var referencePath = Path.Combine(sourceScratch, $"audio-{sourceTrack.Id.ToString(CultureInfo.InvariantCulture)}.reference.txt");
                    var timestamps = new MkvTimestampPaths(path, referencePath);
                    audioTargets.Add(dts ? new(sourceTrack.Id, number, header!, timestamps)
                        : LacedAudioTrack.Ac3(sourceTrack.Id, number, timestamps));
                    sourcePaths[index] = referencePath;
                }
            }

            if (audioTargets.Count != 0)
            {
                var error = await MkvLacedTimestampEvidence.ValidateAsync(sourceInspection.Source.FullPath,
                    audioTargets, request.CancellationToken).ConfigureAwait(false);

                if (error is not null)
                {
                    return new VerificationOutcome(false, error);
                }
            }

            for (var trackIndex = 0; trackIndex < candidate.Tracks.Length; trackIndex++)
            {
                var sourceTrack = request.Plan.RetainedTracks[trackIndex];
                var outputTrack = candidate.Tracks[trackIndex];
                if (IsUtf8Subtitle(sourceTrack))
                {
                    var before = await SubtitleHashAsync(new(sourceScratch, sourceTrack.Id), request.CancellationToken).ConfigureAwait(false);
                    var after = await SubtitleHashAsync(new(outputScratch, outputTrack.Id), request.CancellationToken).ConfigureAwait(false);

                    if (!before.SequenceEqual(after))
                    {
                        return new VerificationOutcome(false, $"Retained track {sourceTrack.Id} extracted subtitle text or cue timing changed.");
                    }
                }

                var timestampsMatch = await MkvTimestampComparison.EquivalentAsync(new TrackTimestampComparison(
                    sourcePaths[trackIndex],
                    TimestampPath(new TrackPath(outputScratch, outputTrack.Id)), sourceTrack, outputTrack,
                    request.CancellationToken)).ConfigureAwait(false);

                if (!timestampsMatch)
                {
                    return new VerificationOutcome(false, $"Retained track {sourceTrack.Id} frame timestamps or frame count changed.");
                }
            }

            return new VerificationOutcome(true,
                "Structural verification passed: approved track order/mapping, codec properties, effective flags, title, semantic chapters/tags, attachment metadata, extracted UTF-8 subtitles, and frame timestamp count/values (1 ms tolerance). Other encoded payloads and attachment bytes are fixture-tested, not hashed per job.");
        }
        catch (OperationFailureException exception) when (exception.Failure.Code == ErrorCode.ProcessTerminationFailed)
        {
            terminationConfirmed = false;
            throw;
        }
        finally
        {

            if (terminationConfirmed)
            {
                DeleteScratchDirectory(sourceScratch);
                DeleteScratchDirectory(outputScratch);
            }
        }
    }

    /// <summary>Checks all Matroska executables against the same pinned distribution before using a plan.</summary>
    public async Task ValidateToolsAsync(CancellationToken cancellationToken = default)
    {
        var tools = new[]
        {
            new ToolVersionRequest(options.Tools.MkvMerge, "mkvmerge"),
            new ToolVersionRequest(options.Tools.MkvExtract, "mkvextract"),
            new ToolVersionRequest(options.Tools.MkvPropEdit, "mkvpropedit"),
        };

        foreach (var tool in tools)
        {

            if (!Path.IsPathFullyQualified(tool.Path) || !File.Exists(tool.Path))
            {
                throw Failure(new BackendFailure(ErrorCode.ToolUnavailable, $"Required bundled executable is missing: {tool.Path}"));
            }

            var result = await RunAsync(new ProcessRequest(tool.Path, ["--version"],
                MaximumDiagnosticsCharacters, InspectionTimeout, null, cancellationToken)).ConfigureAwait(false);
            var expectedPrefix = $"{tool.Name} v{MkvToolPaths.SupportedVersion} ";

            if (result.ExitCode != 0 || result.OutputTruncated || !result.StandardOutput.StartsWith(expectedPrefix, StringComparison.Ordinal))
            {
                throw Failure(new BackendFailure(ErrorCode.ToolVersionMismatch,
                    $"Expected {tool.Name} {MkvToolPaths.SupportedVersion} at {tool.Path}; received {result.StandardOutput.Trim()}."));
            }
        }
    }

    /// <summary>Rejects incomplete identification and snapshots the real probe properties.</summary>
    private async Task<MediaInspection> IdentifyAsync(IdentifyRequest request)
    {
        var identificationStarted = Stopwatch.GetTimestamp();
        // JSON field names and values are invariant without selecting a platform-specific tool UI locale.
        var result = await RunAsync(new ProcessRequest(options.Tools.MkvMerge,
            ["--output-charset", "UTF-8", "-J", request.Source.FullPath],
            MkvIdentification.MaximumJsonCharacters, InspectionTimeout, null, request.CancellationToken)).ConfigureAwait(false);

        if (result.ExitCode != 0 || result.OutputTruncated)
        {
            throw Failure(new BackendFailure(ErrorCode.InvalidToolOutput,
                $"Identification failed or exceeded its output bound. {CombineDiagnostics(result)}"));
        }

        var inspection = MkvIdentification.Parse(new MkvIdentification.IdentificationRequest(result.StandardOutput, request.Source));
        ReportInspectionTiming("identification", identificationStarted);
        request.Progress?.Report(InspectionStage.CheckingStructure);
        var structureStarted = Stopwatch.GetTimestamp();
        await MkvSegmentInfoReader.ValidateAsync(new(request.Source.FullPath, request.CancellationToken)).ConfigureAwait(false);
        ReportInspectionTiming("structure", structureStarted);
        return await DtsDefaultDurationPolicy.AnnotateAsync(inspection, request.CancellationToken).ConfigureAwait(false);
    }

    /// <summary>Records bounded stage timings without paths or media metadata to diagnose large-file latency honestly.</summary>
    private void ReportInspectionTiming(string stage, long started)
    {
        options.Diagnostic?.Invoke(FormattableString.Invariant(
            $"Inspection timing: {stage} {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms"));
    }

    /// <summary>Extracts complete XML into application-owned names and validates unsupported structures.</summary>
    private async Task<ExtractedMetadata> ExtractMetadataAsync(MetadataExtraction request)
    {
        var arguments = new List<string> { request.Inspection.Source.FullPath };
        var chaptersPath = Path.Combine(request.Directory, "chapters.xml");
        var tagsPath = Path.Combine(request.Directory, "tags.xml");

        if (request.Inspection.HasChapters)
        {
            arguments.AddRange(["chapters", chaptersPath]);
        }

        if (request.Inspection.HasTags)
        {
            arguments.AddRange(["tags", tagsPath]);
        }

        if (arguments.Count == 1)
        {
            return new ExtractedMetadata(null, null);
        }

        var result = await RunAsync(new ProcessRequest(options.Tools.MkvExtract, arguments,
            MaximumDiagnosticsCharacters, InspectionTimeout, null, request.CancellationToken)).ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            throw Failure(new BackendFailure(ErrorCode.InvalidToolOutput, $"Required metadata extraction failed: {CombineDiagnostics(result)}"));
        }

        var chapters = request.Inspection.HasChapters ? MkvMetadataXml.Read(chaptersPath) : null;
        var tags = request.Inspection.HasTags ? MkvMetadataXml.Read(tagsPath) : null;

        if (chapters is not null)
        {
            MkvMetadataXml.ValidateChapters(chapters);
        }

        if (tags is not null)
        {
            MkvMetadataXml.ValidateTags(tags);
            MkvMetadataXml.ValidateTrackTargets(new MkvMetadataXml.TrackTargetValidation(tags,
                request.Inspection.Tracks.Select(track => track.Uid!.Value).ToHashSet()));
        }

        return new ExtractedMetadata(chapters, tags);
    }

    private static bool IsUtf8Subtitle(MediaTrack track)
    {
        return track.Kind == TrackKind.Subtitles && track.Properties.GetValueOrDefault("codec_id") == "S_TEXT/UTF8";
    }

    private static string SubtitlePath(TrackPath track)
    {
        return Path.ChangeExtension(TimestampPath(track), ".srt");
    }

    private static async Task<byte[]> SubtitleHashAsync(TrackPath track, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(SubtitlePath(track));
        return await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Extracts frame timestamps and retained SubRip cues in one traversal of the file.</summary>
    private async Task ExtractTimestampsAsync(TimestampExtraction request)
    {
        var arguments = new List<string> { request.SourcePath, "timestamps_v2" };
        arguments.AddRange(request.Tracks.Select(track =>
            $"{track.Id.ToString(CultureInfo.InvariantCulture)}:{TimestampPath(new TrackPath(request.Directory, track.Id))}"));

        var subtitles = request.Tracks.Where(IsUtf8Subtitle).ToArray();

        if (subtitles.Length != 0)
        {
            arguments.Add("tracks");
            arguments.AddRange(subtitles.Select(track =>
                $"{track.Id.ToString(CultureInfo.InvariantCulture)}:{SubtitlePath(new(request.Directory, track.Id))}"));
        }

        var result = await RunAsync(new ProcessRequest(options.Tools.MkvExtract, arguments,
            MaximumDiagnosticsCharacters, null, null, request.CancellationToken)).ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            throw Failure(new BackendFailure(ErrorCode.VerificationFailed, $"Required timestamp extraction failed: {CombineDiagnostics(result)}"));
        }
    }

    /// <summary>Checks retained mapping by explicit order, UID map, all known properties, and effective flags.</summary>
    private static string? CompareTracks(TrackComparison request)
    {

        if (request.Expected.Count != request.Actual.Count)
        {
            return "The retained track count does not match the approved plan.";
        }

        for (var trackIndex = 0; trackIndex < request.Expected.Count; trackIndex++)
        {
            var expected = request.Expected[trackIndex];
            var actual = request.Actual[trackIndex];
            var permitsUidRemapping = expected.Properties.TryGetValue("_source_writing_application", out var writer)
                && writer.StartsWith("MakeMKV", StringComparison.OrdinalIgnoreCase);

            if (expected.Uid != actual.Uid && !permitsUidRemapping)
            {
                return $"Retained input track {expected.Id} lost its UID identity mapping.";
            }

            var commonMetadataMatches = expected.Kind == actual.Kind && expected.Codec == actual.Codec
                && LanguageAliasPolicy.Equivalent(new LanguageComparison(expected.Language, actual.Language)) && expected.Title == actual.Title
                && expected.Channels == actual.Channels && expected.IsDefault == actual.IsDefault
                && expected.IsForced == actual.IsForced && expected.IsEnabled == actual.IsEnabled;

            if (!commonMetadataMatches)
            {
                return $"The retained track mapping or effective metadata changed at output position {trackIndex}.";
            }

            var expectedProperties = expected.Properties.Where(property => !PermittedChangedTrackProperties.Contains(property.Key)).ToDictionary();
            var actualProperties = actual.Properties.Where(property => !PermittedChangedTrackProperties.Contains(property.Key)).ToDictionary();

            if (MkvTimestampComparison.PermitsDurationAddition(new(expected, actual)))
            {
                actualProperties.Remove("default_duration");
            }

            var propertiesMatch = expectedProperties.Count == actualProperties.Count
                && expectedProperties.All(property => actualProperties.TryGetValue(property.Key, out var value) && property.Value == value);

            if (!propertiesMatch || !LanguageIetfMatches(new TrackLanguageComparison(expected, actual)))
            {
                var changes = expectedProperties.Keys.Union(actualProperties.Keys).Order(StringComparer.Ordinal)
                    .Where(key => expectedProperties.GetValueOrDefault(key) != actualProperties.GetValueOrDefault(key));
                return $"Known codec, timing-header, disposition, or metadata properties changed for retained input track {expected.Id}. Differing properties: {string.Join(", ", changes)}; language_ietf: {expected.LanguageIetf ?? "absent"} -> {actual.LanguageIetf ?? "absent"}.";
            }
        }

        return null;
    }

    /// <summary>Allows an IETF language addition only when it is equivalent to the original legacy field.</summary>
    private static bool LanguageIetfMatches(TrackLanguageComparison request)
    {
        return LanguageAliasPolicy.MatchesIetf(new IetfLanguageComparison(request.Expected.Language,
            request.Expected.LanguageIetf, request.Actual.LanguageIetf));
    }

    /// <summary>Checks attachment order, UIDs, names, types, and sizes; fixture tests check their payloads.</summary>
    private static bool AttachmentsMatch(AttachmentComparison request)
    {
        return request.Expected.Count == request.Actual.Count && request.Expected.Zip(request.Actual).All(pair =>
            pair.First.Uid == pair.Second.Uid && pair.First.Name == pair.Second.Name
            && pair.First.ContentType == pair.Second.ContentType && pair.First.Size == pair.Second.Size
            && pair.First.Description == pair.Second.Description);
    }

    /// <summary>Translates process ownership failures into stable application outcomes.</summary>
    private async Task<ProcessResult> RunAsync(ProcessRequest request)
    {
        try
        {
            var environment = new Dictionary<string, string>(request.Environment ?? new Dictionary<string, string>());

            if (options.Tools.NativeLibraryDirectory is { } nativeLibraryDirectory)
            {
                environment["LD_LIBRARY_PATH"] = nativeLibraryDirectory;
            }

            if (OperatingSystem.IsLinux())
            {
                // MKVToolNix derives Unix argv encoding from LC_ALL/LANG; C.UTF-8 preserves Unicode paths on a minimal C-locale host.
                environment["LC_ALL"] = "C.UTF-8";
                environment["LANG"] = "C.UTF-8";
            }

            return await processRunner.RunAsync(request with { Environment = environment }).ConfigureAwait(false);
        }
        catch (ProcessTerminationException exception)
        {
            throw Failure(new BackendFailure(ErrorCode.ProcessTerminationFailed, exception.Message));
        }
        catch (TimeoutException exception)
        {
            throw Failure(new BackendFailure(ErrorCode.ToolFailed, exception.Message));
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw Failure(new BackendFailure(ErrorCode.ToolUnavailable, exception.Message));
        }
    }

    /// <summary>Parses the documented invariant GUI progress protocol, independently of translated UI labels.</summary>
    private static void ReportProgress(ProgressLine request)
    {
        const string prefix = "#GUI#progress ";

        if (!request.Line.StartsWith(prefix, StringComparison.Ordinal))
        {
            return;
        }

        var value = request.Line.AsSpan(prefix.Length).TrimEnd('%');

        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var percentage))
        {
            request.Progress?.Report(Math.Clamp(percentage, 0, 100));
        }
    }

    /// <summary>Allocates a uniquely owned metadata directory in portable application data.</summary>
    private string CreateScratchDirectory()
    {
        var root = options.ScratchDirectory ?? Path.Combine(
            PortableLayout.ApplicationRootFromBaseDirectory(AppContext.BaseDirectory), "data", "inspection");
        var directory = Path.Combine(root, Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(directory);
        return directory;
    }

    /// <summary>Removes only a directory created by this adapter after all workers have exited.</summary>
    private void DeleteScratchDirectory(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            options.Diagnostic?.Invoke($"Inspection metadata cleanup failed for {directory}: {exception.Message}");
        }
    }

    /// <summary>Rejects a plan approved against a different backend version or identification schema.</summary>
    private static void ValidatePlanBackend(MediaInspection inspection)
    {
        var expected = new BackendIdentity("MKVToolNix", MkvToolPaths.SupportedVersion,
            MkvIdentification.SupportedIdentificationFormat);

        if (inspection.Backend != expected || inspection.Container != MediaContainer.Matroska)
        {
            throw Failure(new BackendFailure(ErrorCode.StalePlan, "The approved backend identity no longer matches the pinned implementation."));
        }
    }

    /// <summary>Uses local track IDs only inside application-owned timestamp filenames.</summary>
    private static string TimestampPath(TrackPath request)
    {
        return Path.Combine(request.Directory, $"track-{request.TrackId.ToString(CultureInfo.InvariantCulture)}.timestamps.txt");
    }

    /// <summary>Combines bounded raw diagnostics without treating translated text as a machine API.</summary>
    private static string CombineDiagnostics(ProcessResult result)
    {
        var suffix = result.OutputTruncated ? "\n[Diagnostics truncated; both streams were fully drained.]" : string.Empty;
        return $"{result.StandardOutput}\n{result.StandardError}{suffix}".Trim();
    }

    /// <summary>Creates a stable expected backend failure.</summary>
    private static OperationFailureException Failure(BackendFailure failure)
    {
        return new OperationFailureException(new Failure(failure.Code, failure.Detail));
    }

    private sealed record IdentifyRequest(SourceRevision Source, CancellationToken CancellationToken,
        IProgress<InspectionStage>? Progress = null);
    private sealed record MetadataExtraction(MediaInspection Inspection, string Directory, CancellationToken CancellationToken);
    private sealed record ExtractedMetadata(XDocument? Chapters, XDocument? Tags);
    private sealed record TimestampExtraction(string SourcePath, IReadOnlyList<MediaTrack> Tracks, string Directory, CancellationToken CancellationToken);
    private sealed record TrackComparison(IReadOnlyList<MediaTrack> Expected, IReadOnlyList<MediaTrack> Actual);
    private sealed record AttachmentComparison(IReadOnlyList<Attachment> Expected, IReadOnlyList<Attachment> Actual);
    private sealed record TrackLanguageComparison(MediaTrack Expected, MediaTrack Actual);
    private sealed record TrackPath(string Directory, int TrackId);
    private sealed record ToolVersionRequest(string Path, string Name);
    private sealed record ProgressLine(string Line, IProgress<double>? Progress);
    private sealed record BackendFailure(ErrorCode Code, string Detail);
}
