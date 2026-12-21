using System.Text.Json.Nodes;
using System.Xml.Linq;
using MovieSift.Application;
using MovieSift.Core.Failures;
using MovieSift.Core.Media;
using MovieSift.Infrastructure.MediaTools;
using Xunit;

namespace MovieSift.Infrastructure.Tests;

/// <summary>Checks malformed structured output and semantic metadata policies independently of worker timing.</summary>
public sealed class MkvStructuredOutputTests
{
    [Theory]
    [InlineData(12, "Start", true)]
    [InlineData(11, "Start", false)]
    [InlineData(12, "Changed", false)]
    public void RegeneratedChapterIdsRequireUnambiguousTargetsAndUnchangedContent(int secondUid, string title, bool valid)
    {
        var source = XDocument.Parse("""
            <Chapters><EditionEntry><EditionUID>9</EditionUID>
            <ChapterAtom><ChapterUID>1</ChapterUID><ChapterDisplay><ChapterString>Start</ChapterString></ChapterDisplay></ChapterAtom>
            <ChapterAtom><ChapterUID>2</ChapterUID></ChapterAtom></EditionEntry></Chapters>
            """);
        var candidate = new XDocument(source);
        candidate.Descendants("EditionUID").Single().Value = "10";
        candidate.Descendants("ChapterUID").First().Value = "11";
        candidate.Descendants("ChapterUID").Last().SetValue(secondUid);
        candidate.Descendants("ChapterString").Single().Value = title;
        var tags = XDocument.Parse("<Tags><Tag><Targets><EditionUID>9</EditionUID><ChapterUID>2</ChapterUID></Targets></Tag></Tags>");
        Assert.Equal(valid, MkvMetadataXml.MatchChapters(new(source, candidate), tags));

        if (valid)
        {
            Assert.Equal("10", tags.Descendants("EditionUID").Single().Value);
            Assert.Equal("12", tags.Descendants("ChapterUID").Single().Value);
            Assert.Equal("2", source.Descendants("ChapterUID").Last().Value);
        }
    }

    private const string MinimalIdentification = """
        {"identification_format_version":20,"attachments":[],"chapters":[],"global_tags":[],"track_tags":[],
        "container":{"recognized":true,"supported":true,"type":"Matroska","properties":{}},
        "tracks":[{"id":4,"type":"video","codec":"VP8","properties":{"uid":123,"codec_id":"V_VP8"}}],
        "errors":[],"warnings":[]}
        """;

    /// <summary>Parses complete text fixtures captured from the actual pinned tools.</summary>
    [Fact]
    public void ParsesActualPinnedToolJsonAndCompleteChapterTagXml()
    {
        var directory = Path.Combine(MediaTestEnvironment.RepositoryDirectory, "tests", "MovieSift.Infrastructure.Tests", "Fixtures");
        var inspection = Parse(File.ReadAllText(Path.Combine(directory, "ordinary.identification.json")));
        Assert.Equal(4, inspection.Tracks.Length);
        Assert.True(inspection.HasChapters);
        Assert.True(inspection.HasTags);
        Assert.Contains(TrackDisposition.Commentary, inspection.Tracks.Single(track => track.Id == 2).Dispositions);
        MkvMetadataXml.ValidateChapters(MkvMetadataXml.Read(Path.Combine(directory, "ordinary.chapters.xml")));
        MkvMetadataXml.ValidateTags(MkvMetadataXml.Read(Path.Combine(directory, "ordinary.tags.xml")));
    }

    /// <summary>Rejects incomplete or malformed structured identification rather than guessing defaults.</summary>
    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("[]")]
    public void RejectsMalformedOrIncompleteJson(string json)
    {
        var exception = Assert.Throws<OperationFailureException>(() => Parse(json));
        Assert.Equal(ErrorCode.InvalidToolOutput, exception.Failure.Code);
    }

    /// <summary>Enforces the output bound and the exact identification schema version.</summary>
    [Fact]
    public void RejectsExcessiveJsonAndUnsupportedFormat()
    {
        Assert.Throws<OperationFailureException>(() => Parse(new string(' ', MkvIdentification.MaximumJsonCharacters + 1)));
        var root = JsonNode.Parse(MinimalIdentification)!;
        root["identification_format_version"] = 19;
        var exception = Assert.Throws<OperationFailureException>(() => Parse(root.ToJsonString()));
        Assert.Equal(ErrorCode.InvalidToolOutput, exception.Failure.Code);
    }

    /// <summary>Retains raw field absence separately from documented Matroska defaults.</summary>
    [Fact]
    public void KeepsLocalIdSeparateFromUidAndAppliesDocumentedFlagDefaults()
    {
        var inspection = Parse(MinimalIdentification);
        var track = Assert.Single(inspection.Tracks);
        Assert.Equal(4, track.Id);
        Assert.Equal(123UL, track.Uid);
        Assert.True(track.IsDefault);
        Assert.True(track.IsEnabled);
        Assert.False(track.IsForced);
        Assert.DoesNotContain("default_track", track.Properties.Keys);
        Assert.Equal("eng", track.Language);
    }

    /// <summary>Rejects concrete advanced transfer characteristics and linked-segment metadata.</summary>
    [Fact]
    public void RejectsDetectedHdrAndLinkedSegments()
    {
        var root = JsonNode.Parse(MinimalIdentification)!;
        root["tracks"]![0]!["properties"]!["color_transfer_characteristics"] = 16;
        var exception = Assert.Throws<OperationFailureException>(() => Parse(root.ToJsonString()));
        Assert.Equal(ErrorCode.UnsupportedFeature, exception.Failure.Code);
        Assert.Equal(ErrorReason.HdrMetadata, exception.Failure.Reason);
        root = JsonNode.Parse(MinimalIdentification)!;
        root["container"]!["properties"]!["next_segment_uid"] = "linked";
        var linkedFailure = Assert.Throws<OperationFailureException>(() => Parse(root.ToJsonString())).Failure;
        Assert.Equal(ErrorCode.UnsupportedFeature, linkedFailure.Code);
        Assert.Equal(ErrorReason.LinkedSegments, linkedFailure.Reason);
    }

    /// <summary>Rejects both known HDR light-level properties exposed by the pinned schema.</summary>
    [Theory]
    [InlineData("max_content_light")]
    [InlineData("max_frame_light")]
    public void RejectsDetectedHdrLightLevelProperties(string propertyName)
    {
        var root = JsonNode.Parse(MinimalIdentification)!;
        root["tracks"]![0]!["properties"]![propertyName] = 1000;
        var exception = Assert.Throws<OperationFailureException>(() => Parse(root.ToJsonString()));
        Assert.Equal(ErrorCode.UnsupportedFeature, exception.Failure.Code);
        Assert.Equal(ErrorReason.HdrMetadata, exception.Failure.Reason);
    }

    /// <summary>Disables external XML resolution and rejects excessive nesting before loading a tree.</summary>
    [Fact]
    public void XmlDisablesExternalEntityResolutionAndRejectsExcessiveDepth()
    {
        using var workspace = new TestWorkspace();
        var secretPath = Path.Combine(workspace.Path, "secret.txt");
        File.WriteAllText(secretPath, "must never be resolved");
        var xmlPath = Path.Combine(workspace.Path, "metadata.xml");
        File.WriteAllText(xmlPath, $"<!DOCTYPE Tags [<!ENTITY external SYSTEM '{new Uri(secretPath).AbsoluteUri}'>]><Tags>&external;</Tags>");
        Assert.Throws<OperationFailureException>(() => MkvMetadataXml.Read(xmlPath));
        File.WriteAllText(xmlPath, string.Concat(Enumerable.Repeat("<nested>", 40))
            + string.Concat(Enumerable.Repeat("</nested>", 40)));
        Assert.Throws<OperationFailureException>(() => MkvMetadataXml.Read(xmlPath));
    }

    /// <summary>Preserves global/retained targets and detects real semantic or attribute changes.</summary>
    [Fact]
    public void XmlRetainsSemanticTagsAndRemovesOnlyDeletedTrackTargets()
    {
        var source = XDocument.Parse("<Tags><Tag><Targets/><Simple><Name>COMMENT</Name><String>global</String></Simple></Tag>"
            + "<Tag><Targets><TrackUID>12</TrackUID></Targets><Simple><Name>COMMENT</Name><String>retained</String></Simple></Tag>"
            + "<Tag><Targets><TrackUID>13</TrackUID></Targets><Simple><Name>COMMENT</Name><String>removed</String></Simple></Tag></Tags>");
        var expected = MkvMetadataXml.ExpectedTags(new MkvMetadataXml.TagExpectation(source,
            new Dictionary<ulong, ulong> { [12] = 112 }));
        Assert.Equal(2, expected.Descendants("Tag").Count());
        Assert.Equal("112", Assert.Single(expected.Descendants("TrackUID")).Value);
        var changed = new XDocument(expected);
        changed.Descendants("String").First().Value = "different";
        Assert.False(MkvMetadataXml.Equivalent(new MkvMetadataXml.XmlComparison(expected, changed)));
        changed = new XDocument(expected);
        changed.Root!.SetAttributeValue("extra", "changed");
        Assert.False(MkvMetadataXml.Equivalent(new MkvMetadataXml.XmlComparison(expected, changed)));
    }

    /// <summary>Accepts the exact ISO bibliographic-to-alpha-two addition produced for German and French.</summary>
    [Theory]
    [InlineData("ger", "de")]
    [InlineData("fre", "fr")]
    public void XmlAcceptsBibliographicLanguageIetfAddition(string legacy, string ietf)
    {
        var source = XDocument.Parse($"<Chapters><EditionEntry><ChapterAtom><ChapterDisplay><ChapterString>Original</ChapterString><ChapterLanguage>{legacy}</ChapterLanguage></ChapterDisplay></ChapterAtom></EditionEntry></Chapters>");
        var candidate = new XDocument(source);
        candidate.Descendants("ChapterDisplay").Single().Add(new XElement("ChapLanguageIETF", ietf));
        Assert.True(MkvMetadataXml.Equivalent(new MkvMetadataXml.XmlComparison(source, candidate)));
    }

    /// <summary>Rejects mixed and dangling references that need a separate post-removal semantics policy.</summary>
    [Fact]
    public void RejectsMixedAndDanglingTagTargets()
    {
        var mixedTargets = XDocument.Parse("<Tags><Tag><Targets><TrackUID>12</TrackUID><AttachmentUID>13</AttachmentUID></Targets></Tag></Tags>");
        var mixedFailure = Assert.Throws<OperationFailureException>(() => MkvMetadataXml.ValidateTags(mixedTargets)).Failure;
        Assert.Equal(ErrorCode.UnsupportedFeature, mixedFailure.Code);
        Assert.Equal(ErrorReason.TagTargets, mixedFailure.Reason);
        var danglingTarget = XDocument.Parse("<Tags><Tag><Targets><TrackUID>99</TrackUID></Targets></Tag></Tags>");
        var danglingFailure = Assert.Throws<OperationFailureException>(() =>
            MkvMetadataXml.ValidateTrackTargets(new MkvMetadataXml.TrackTargetValidation(danglingTarget,
                new HashSet<ulong> { 12 }))).Failure;
        Assert.Equal(ErrorCode.UnsupportedFeature, danglingFailure.Code);
        Assert.Equal(ErrorReason.DanglingTrackTags, danglingFailure.Reason);
    }

    /// <summary>Rejects chapter semantics that the current remux policy cannot preserve safely.</summary>
    [Theory]
    [InlineData("<ChapterSegmentUID>123</ChapterSegmentUID>")]
    [InlineData("<EditionFlagOrdered>1</EditionFlagOrdered>")]
    [InlineData("<ChapterTrack><ChapterTrackNumber>1</ChapterTrackNumber></ChapterTrack>")]
    public void RejectsUnsupportedChapterReferences(string element)
    {
        var chapters = XDocument.Parse($"<Chapters><EditionEntry>{element}</EditionEntry></Chapters>");
        var failure = Assert.Throws<OperationFailureException>(() => MkvMetadataXml.ValidateChapters(chapters)).Failure;
        var expectedReason = element.Contains("EditionFlagOrdered", StringComparison.Ordinal)
            ? ErrorReason.OrderedChapters : ErrorReason.ChapterReferences;
        Assert.Equal(ErrorCode.UnsupportedFeature, failure.Code);
        Assert.Equal(expectedReason, failure.Reason);
    }

    /// <summary>Parses an isolated identification fixture with no filesystem access.</summary>
    private static MediaInspection Parse(string json)
    {
        return MkvIdentification.Parse(new MkvIdentification.IdentificationRequest(json,
            new SourceRevision("synthetic.mkv", "fixture", 1, 1)));
    }
}
