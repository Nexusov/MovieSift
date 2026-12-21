using System.Collections.Immutable;
using MovieSift.Core.Failures;
using MovieSift.Core.Media;

namespace MovieSift.Application.Batches;

/// <summary>Applies aggregate edits at the same revision-bound boundary as individual selections.</summary>
public sealed partial class BatchSession
{
    /// <summary>Returns every actual occurrence in the included inspection union without mutating the session.</summary>
    public BatchTrackProjection CreateTrackProjection() => BatchTrackProjectionBuilder.Build(Snapshot);

    /// <summary>Atomically edits explicitly represented members after validating all captured identities.</summary>
    public BatchEditResult SetTrackSelection(BatchTrackSelectionRequest request)
    {
        BatchSnapshot updated;

        lock (synchronization)
        {
            var failure = EditFailure();

            if (failure is not null)
            {
                return new(false, DescribeResetFailure(failure));
            }

            if (request.Projection.Revision != snapshot.Revision || request.Members.IsDefaultOrEmpty)
            {
                return new(false, new(ErrorCode.StalePlan));
            }

            var represented = request.Projection.Groups.SelectMany(group => group.Members)
                .ToHashSet<BatchTrackMember>(ReferenceEqualityComparer.Instance);
            var positions = snapshot.Items.Select((item, index) => (item.Id, index))
                .ToDictionary(pair => pair.Id, pair => pair.index);
            var items = snapshot.Items.ToBuilder();
            var changed = false;

            foreach (var edits in request.Members.GroupBy(member => member.ItemId))
            {
                if (!positions.TryGetValue(edits.Key, out var position))
                {
                    return new(false, new(ErrorCode.StalePlan));
                }

                var item = items[position];

                if (!item.Included || item.Inspection is null)
                {
                    return new(false, new(ErrorCode.StalePlan));
                }

                var tracks = item.Inspection.Tracks.ToHashSet<MediaTrack>(ReferenceEqualityComparer.Instance);
                var current = item.CurrentRetainedTrackIds;
                var retained = current.ToHashSet();
                var identifiers = new HashSet<int>();

                foreach (var member in edits)
                {
                    var stale = !represented.Contains(member) || !ReferenceEquals(item.Inspection, member.Inspection) ||
                        !tracks.Contains(member.Track) || !identifiers.Add(member.Track.Id) ||
                        retained.Contains(member.Track.Id) != member.Keep;

                    if (stale)
                    {
                        return new(false, new(ErrorCode.StalePlan));
                    }

                    if (!member.IsEditable || member.Track.Kind == TrackKind.Video ||
                        item.State is BatchItemState.Completed or BatchItemState.NoChange)
                    {
                        return new(false, new(ErrorCode.InvalidSelection));
                    }
                }

                if (request.Keep)
                {
                    retained.UnionWith(identifiers);
                }
                else
                {
                    retained.ExceptWith(identifiers);
                }

                var normalized = item.Inspection.Tracks.Where(track => retained.Contains(track.Id))
                    .Select(track => track.Id).ToImmutableArray();

                if (normalized.SequenceEqual(current))
                {
                    continue;
                }

                changed = true;
                items[position] = item with
                {
                    RetainedTrackIds = normalized,
                    ApprovedPlan = null,
                    State = BatchItemState.NeedsReview,
                    Failure = null
                };
            }

            if (!changed)
            {
                return new(true);
            }

            updated = Edited(items.MoveToImmutable());
        }

        Changed?.Invoke(updated);
        return new(true);
    }
}
