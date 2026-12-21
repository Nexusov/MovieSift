using System.Collections.Immutable;
using MovieSift.Core.Media;

namespace MovieSift.Application.Batches;

/// <summary>Builds the union from immutable snapshots without probing media or storing a second selection.</summary>
internal static class BatchTrackProjectionBuilder
{
    /// <summary>Retains every duplicate and keeps uncertain language occurrences independently editable.</summary>
    internal static BatchTrackProjection Build(BatchSnapshot snapshot)
    {
        var groups = new List<(TrackGroupingDescription Description, List<BatchTrackMember> Members)>();
        var knownGroups = new Dictionary<TrackGroupingKey, List<BatchTrackMember>>();
        var included = snapshot.Items.Where(item => item.Included).ToArray();

        foreach (var item in included.Where(item => item.Inspection is not null))
        {
            var retained = item.CurrentRetainedTrackIds.ToHashSet();
            var editable = item.State is not (BatchItemState.Completed or BatchItemState.NoChange);

            foreach (var track in item.Inspection!.Tracks)
            {
                var description = TrackGroupingPolicy.Describe(track);
                var member = new BatchTrackMember(item.Id, item.Inspection, track, retained.Contains(track.Id),
                    editable && track.Kind != TrackKind.Video, item.State);

                if (description.LanguageIssue is null && knownGroups.TryGetValue(description.Key, out var members))
                {
                    members.Add(member);
                    continue;
                }

                members = [member];
                groups.Add((description, members));

                if (description.LanguageIssue is null)
                {
                    knownGroups.Add(description.Key, members);
                }
            }
        }

        var frozen = groups.Select(group => new BatchTrackGroup(group.Description.Key,
            group.Members.ToImmutableArray(), group.Description.LanguageIssue)).ToImmutableArray();
        return new(snapshot.Revision, frozen, included.Length, included.Count(item => item.Inspection is null));
    }
}
