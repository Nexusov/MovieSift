using MovieSift.Application.Batches;
using MovieSift.Core.Planning;

namespace MovieSift.Desktop.ViewModels;

/// <summary>Owns contextual workspace presentation without adding another plan or job lifecycle.</summary>
public sealed partial class BatchViewModel
{
    private readonly Dictionary<Guid, BatchReviewRowViewModel> reviewRows = [];
    private bool isReviewOpen;
    private bool isDetailsOpen;
    private bool isRulesOpen;
    private bool isReviewPending;
    private bool isReviewCancelled;
    private string preparationNoticeKey = string.Empty;

    public bool HasItems => Items.Count != 0;
    public bool IsSingleFile => Items.Count == 1;
    public BatchItemViewModel? SingleFileItem => IsSingleFile ? Items[0] : null;
    public string SelectedDetailsHeading => Localization[IsSingleFile ? "WorkspaceDetails" : "BatchSelectedFile"];
    public bool IsEmpty => !HasItems;
    public bool HasPendingInspections => Items.Any(item => item.Included && item.Snapshot.State == BatchItemState.PendingInspection);
    public bool CanPause => Snapshot.Phase == BatchPhase.Running && !Snapshot.PauseRequested;
    public bool CanCancel => IsBusy;
    public bool ShowNewQueue => HasItems;
    public bool IsEditingSurfaceVisible => !IsReviewOpen && !IsRulesOpen;
    public bool HasPreparationNotice => preparationNoticeKey.Length != 0;
    public string PreparationNoticeText => HasPreparationNotice ? Localization[preparationNoticeKey] : string.Empty;
    public int ReviewedCopyCount => Snapshot.Review?.Items.Count(item => !item.Plan.IsNoChange) ?? 0;
    public int ReviewedNoChangeCount => Snapshot.Review?.Items.Count(item => item.Plan.IsNoChange) ?? 0;
    public bool IsReviewPending
    {
        get => isReviewPending;
        private set => SetProperty(ref isReviewPending, value);
    }
    public bool IsReviewCancelled => isReviewCancelled;
    public bool HasCurrentReview => HasReview && !IsReviewPending && !IsReviewCancelled;
    public bool NeedsReview => !HasCurrentReview && !IsReviewPending;
    public string ReviewSummaryText => IsReviewPending ? Localization["ReviewValidating"] :
        IsReviewCancelled ? Localization["ReviewCancelled"] :
        HasCurrentReview ? Localization.Format(new("ReviewSummary",
            [FormatCount("ReviewChanged", ReviewedCopyCount), FormatCount("ReviewUnchanged", ReviewedNoChangeCount)])) :
        Localization[HasError ? "ReviewNeedsAttention" : "ReviewRequired"];
    public string RunActionText
    {
        get
        {
            if (Snapshot.Review is not { } review || ReviewedCopyCount == 0)
            {
                return Localization["RunNoChanges"];
            }

            var replacements = review.Items.Count(item => !item.Plan.IsNoChange && item.Plan.OutputMode == OutputMode.ReplaceSource);

            if (replacements > 0)
            {
                return FormatCount("RunReplacements", replacements);
            }

            return Snapshot.Items.Any(item => item.Result?.PublishedPath is not null)
                ? Localization["RunContinue"] : FormatCount("RunCopies", ReviewedCopyCount);
        }
    }

    public BatchItemViewModel? FailedJob => Snapshot.PauseReason == BatchPauseReason.ItemFailed
        ? Items.FirstOrDefault(item => item.Included && item.Snapshot is { State: BatchItemState.Failed, Result.Failure: not null })
        : null;
    public bool HasFailedJob => FailedJob is not null;

    public bool IsReviewOpen
    {
        get => isReviewOpen;
        private set
        {
            SetProperty(ref isReviewOpen, value);
            OnPropertyChanged(nameof(IsEditingSurfaceVisible));
        }
    }

    public bool IsDetailsOpen
    {
        get => isDetailsOpen;
        set => SetProperty(ref isDetailsOpen, value);
    }

    public bool IsRulesOpen
    {
        get => isRulesOpen;
        set
        {
            SetProperty(ref isRulesOpen, value);
            OnPropertyChanged(nameof(IsEditingSurfaceVisible));
        }
    }

    /// <summary>Accepts dropped local paths through the same gated discovery and inspection operation as the picker.</summary>
    public Task AddDroppedFilesAsync(IReadOnlyList<string> paths)
    {
        if (!CanEdit || paths.Count == 0)
        {
            return Task.CompletedTask;
        }

        var capturedPaths = paths.ToArray();
        return ExecuteOwnedAsync(cancellationToken => DiscoverAsync(new(
            BatchInputKind.ExplicitFiles, capturedPaths, cancellationToken)));
    }

    /// <summary>Closes only the review surface; existing immutable review authority is not rewritten.</summary>
    private void CloseReview() => IsReviewOpen = false;

    /// <summary>Re-derives editable destinations through the existing item path policy.</summary>
    private void ApplyOutputFolder(string folder)
    {
        outputFolder = folder;
        preparationNoticeKey = string.Empty;

        foreach (var editor in Items)
        {
            editor.ApplyOutputFolder(folder);
        }

        Refresh();
    }

    /// <summary>Reconciles per-file review rows without replacing stable editors or manufacturing plan authority.</summary>
    private void RefreshReviewRows()
    {
        var pending = PendingOutputItems.ToArray();
        var liveIds = pending.Select(item => item.Id).ToHashSet();

        foreach (var removed in ReviewRows.Where(row => !liveIds.Contains(row.Item.Id)).ToArray())
        {
            ReviewRows.Remove(removed);
            reviewRows.Remove(removed.Item.Id);
        }

        foreach (var item in pending)
        {
            var validationFailure = reviewFailures.FirstOrDefault(issue => issue.ItemId == item.Id)?.Failure;
            var plan = Snapshot.Review?.Items.FirstOrDefault(reviewed => reviewed.ItemId == item.Id)?.Plan
                ?? item.ApprovedPlan;

            if (!reviewRows.TryGetValue(item.Id, out var row))
            {
                row = new(item, plan, validationFailure);
                reviewRows.Add(item.Id, row);
                ReviewRows.Add(row);
            }

            row.Update(plan, validationFailure);
        }
    }

    /// <summary>Uses explicit English/Russian cardinal forms for counts without changing media culture.</summary>
    private string FormatCount(string key, int count)
    {
        var suffix = count == 1 ? "One" : "Other";

        if (Localization.Language == "ru")
        {
            var finalDigit = count % 10;
            var finalTwoDigits = count % 100;
            var singular = finalDigit == 1 && finalTwoDigits != 11;
            var few = finalDigit is >= 2 and <= 4 && finalTwoDigits is not (>= 12 and <= 14);
            suffix = singular ? "One" : few ? "Few" : "Many";
        }

        return Localization.Format(new(key + suffix, [count]));
    }
}
