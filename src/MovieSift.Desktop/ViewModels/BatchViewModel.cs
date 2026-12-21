using System.Collections.Immutable;
using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MovieSift.Application;
using MovieSift.Application.Batches;
using MovieSift.Application.Inspection;
using MovieSift.Application.Jobs;
using MovieSift.Core.Failures;
using MovieSift.Core.Planning;
using Serilog.Events;

namespace MovieSift.Desktop.ViewModels;

/// <summary>Presents a bounded in-memory queue while Application owns every batch transition.</summary>
public sealed partial class BatchViewModel : ObservableObject
{
    private readonly BatchViewModelServices services;
    private readonly Dictionary<Guid, BatchItemViewModel> editors = [];
    private ImmutableArray<BatchItemFailure> reviewFailures = [];
    private CancellationTokenSource? activeCancellation;
    private Task activeOperation = Task.CompletedTask;
    private Failure? failure;
    private long operationRevision;
    private string outputFolder = string.Empty;
    private OutputMode outputMode;
    private bool includeSubfolders;
    private bool externalOperationActive;
    private bool writesBlocked;
    private bool warningCloseRequested;
    private Guid? lastProgressItem;
    private long? newBatchConfirmationRevision;

    [ObservableProperty]
    private bool isBusy;

    [ObservableProperty]
    private BatchItemViewModel? selectedItem;

    [ObservableProperty]
    private double progressValue;

    [ObservableProperty]
    private bool isProgressIndeterminate;

    private JobProgress? activeProgress;

    /// <summary>Connects one session to native input and stable per-item presentation.</summary>
    public BatchViewModel(BatchViewModelServices services)
    {
        this.services = services;
        OutputPreferences = new(services.OutputPreferences, services.Localization, () => CanRememberOutputChoice, () => EffectiveOutputMode, services.Log);
        OutputPreferences.PropertyChanged += (_, _) => Refresh();
        InspectionActivity = new(services.Localization);
        Snapshot = services.Session.Snapshot;
        LanguageRules = new(new(services.Session, services.Coordinator, services.Localization, () => CanEdit, OnEditorChanged));
        Presets = new(new(services.Presets, LanguageRules, services.Session, services.Localization,
            () => IsWorkspaceAvailable && !HasNewBatchConfirmation, () => !writesBlocked, Refresh));
        writesBlocked = !services.DataWritable;
        Recovery = new(new(services.Session, services.Coordinator, services.QueueLists, Localization,
            () => IsWorkspaceAvailable && !HasNewBatchConfirmation && !Presets.IsBusy, services.DataWritable, Refresh, services.Log));
        AggregateTracks = new(new(services.Session, Localization, () => CanEdit, OnAggregateSelectionEdited));
        AddFilesCommand = new AsyncRelayCommand(AddFilesAsync, () => CanEdit);
        AddFolderCommand = new AsyncRelayCommand(AddFolderAsync, () => CanEdit);
        ChooseOutputCommand = new AsyncRelayCommand(ChooseOutputAsync, () => CanEdit && IsCopyMode);
        UseSourceFoldersCommand = new RelayCommand(() => ApplyOutputFolder(string.Empty), () => CanEdit && IsCopyMode && HasCustomOutputFolder);
        SetOutputModeCommand = new RelayCommand<OutputMode>(mode => SelectedOutputModeIndex = (int)mode, _ => CanEdit);
        InspectPendingCommand = new AsyncRelayCommand(InspectPendingAsync, () => CanEdit && Items.Any(item => item.Snapshot.State == BatchItemState.PendingInspection));
        InspectSelectedCommand = new AsyncRelayCommand(InspectSelectedAsync, () => CanInspectSelected);
        RemoveSelectedCommand = new RelayCommand(RemoveSelected, () => CanRemoveSelected);
        RemoveItemCommand = new RelayCommand<BatchItemViewModel>(RemoveItem,
            item => CanEdit && item is { Snapshot.Result: null } && Items.Contains(item));
        CloseReviewCommand = new RelayCommand(CloseReview);
        OpenSelectedDetailsCommand = new RelayCommand(() => IsDetailsOpen = true, () => SelectedItem is not null);
        ReviewCommand = new AsyncRelayCommand(ReviewAsync, () => CanEdit && Items.Count != 0 && !HasMixedOutputModes);
        RunCommand = new AsyncRelayCommand(RunAsync, () => CanRun);
        CancelCommand = new RelayCommand(Cancel, () => IsBusy);
        PauseCommand = new RelayCommand(services.Coordinator.Pause, () => Snapshot.Phase == BatchPhase.Running && !Snapshot.PauseRequested);
        PublishWarningsCommand = new AsyncRelayCommand(PublishWarningsAsync, () => HasWarningCandidate && !IsBusy && !externalOperationActive);
        DiscardWarningsCommand = new AsyncRelayCommand(DiscardWarningsAsync, () => HasWarningCandidate && !IsBusy && !externalOperationActive);
        NewBatchCommand = new RelayCommand(RequestNewBatch, () => CanEdit);
        ConfirmNewBatchCommand = new RelayCommand(ConfirmNewBatch, () => HasNewBatchConfirmation && IsWorkspaceAvailable);
        KeepCurrentBatchCommand = new RelayCommand(KeepCurrentBatch, () => HasNewBatchConfirmation);
        services.Session.Changed += OnSessionChanged;
        services.Coordinator.InspectionProgressChanged += OnInspectionProgress;
        services.Localization.PropertyChanged += (_, _) => Refresh();
        Synchronize();
    }

    public Localization.LocalizationService Localization => services.Localization;
    public ObservableCollection<BatchItemViewModel> Items { get; } = [];
    public ObservableCollection<BatchReviewRowViewModel> ReviewRows { get; } = [];
    public BatchLanguageRulesViewModel LanguageRules { get; }
    public RulePresetsViewModel Presets { get; }
    public QueueRecoveryViewModel Recovery { get; }
    public AggregateTracksViewModel AggregateTracks { get; }
    public InspectionActivityViewModel InspectionActivity { get; }
    public OutputPreferencesViewModel OutputPreferences { get; }
    public BatchSnapshot Snapshot { get; private set; }
    public string OutputFolder => outputFolder;
    private IEnumerable<BatchItemViewModel> PendingOutputItems => Items.Where(item =>
        item.Included && item.Snapshot.State is not (BatchItemState.Completed or BatchItemState.NoChange));
    private OutputMode EffectiveOutputMode => PendingOutputItems.FirstOrDefault()?.Snapshot.OutputMode ?? outputMode;
    public bool HasMixedOutputModes => PendingOutputItems.Select(item => item.Snapshot.OutputMode).Distinct().Skip(1).Any();
    public bool IsCopyMode => !HasMixedOutputModes && EffectiveOutputMode == OutputMode.Copy;
    public bool IsReplaceMode => !HasMixedOutputModes && EffectiveOutputMode == OutputMode.ReplaceSource;
    public bool HasCustomOutputFolder => IsCopyMode && !string.IsNullOrEmpty(outputFolder);
    private bool UsesAdjacentCopies => !HasCustomOutputFolder && PendingOutputItems.All(item =>
        MovieSift.Core.Media.MediaContainerPolicy.FromExtension(item.SourcePath) is not null &&
        item.Snapshot.IntendedDestinationPath == Path.Combine(Path.GetDirectoryName(item.SourcePath)!,
            MovieSift.Core.Media.MediaContainerPolicy.TrimmedFileName(item.SourcePath)));
    public string OutputSafetyText => Localization[HasMixedOutputModes ? "OutputMixedHelp" :
        IsCopyMode ? UsesAdjacentCopies ? "OutputCopyBesideHelp" : "WorkspaceOriginalShort" : "OutputReplaceHelp"];
    public int SelectedOutputModeIndex
    {
        get => HasMixedOutputModes ? -1 : (int)EffectiveOutputMode;
        set
        {
            if (!CanEdit || !Enum.IsDefined((OutputMode)value))
            {
                OnPropertyChanged();
                return;
            }

            if (outputMode == (OutputMode)value && Items.All(item => item.Snapshot.OutputMode == outputMode))
            {
                return;
            }

            outputMode = (OutputMode)value;

            foreach (var editor in Items.ToArray())
            {
                editor.ApplyOutputMode(outputMode, outputFolder);
            }

            OutputPreferences.SaveCurrent();
            OnEditorChanged();
        }
    }
    public bool IncludeSubfolders
    {
        get => includeSubfolders;
        set
        {
            if (!CanEdit)
            {
                OnPropertyChanged();
                return;
            }

            SetProperty(ref includeSubfolders, value);
        }
    }
    public bool CanEdit => IsWorkspaceAvailable && !HasNewBatchConfirmation && !Presets.IsBusy && Recovery.CanEditBatch;
    public bool CanRememberOutputChoice => CanEdit && !HasMixedOutputModes;
    public bool CanRun => CanEdit && !writesBlocked && !HasMixedOutputModes && HasCurrentReview;
    public bool CanRemoveSelected => CanEdit && SelectedItem is { Snapshot.Result: null };
    public bool CanInspectSelected => CanEdit && SelectedItem is { } selected && selected.Snapshot.State is not (BatchItemState.Completed or BatchItemState.NoChange);
    public bool HasSafetyBlock => Snapshot.HasSafetyBlock;
    public bool HasWarningCandidate => WarningOwner is not null;
    public bool HasBlockingOperation => IsBusy || Presets.IsBusy || Recovery.IsBusy || OutputPreferences.IsSaving || HasWarningCandidate || HasSafetyBlock || HasNewBatchConfirmation;
    public bool HasNewBatchConfirmation => newBatchConfirmationRevision is not null;
    public bool HasCleanupIssue => Snapshot.Items.Any(item => item.Result is { CleanupIssues.IsDefaultOrEmpty: false });
    public bool HasWarningCloseDecision => warningCloseRequested && HasWarningCandidate;
    public bool RequiresTerminationDecision => Snapshot.PauseReason == BatchPauseReason.UnsafeOwnership ||
        Snapshot.Items.Any(item => item.Result?.Failure?.Code is ErrorCode.ProcessTerminationFailed or ErrorCode.PublicationUncertain ||
            item.Failure?.Code is ErrorCode.ProcessTerminationFailed or ErrorCode.PublicationUncertain);
    public bool HasReview => Snapshot.Review is not null;
    public bool HasError => EffectiveFailure is { Code: not ErrorCode.Cancelled } || !reviewFailures.IsEmpty;
    public bool WritesBlocked => writesBlocked;
    public string ErrorText => EffectiveFailure is { } current ? Localization[$"Error{current.Code}"] : string.Empty;
    public string ErrorReasonText => EffectiveFailure is { Reason: not ErrorReason.None } current ? Localization[$"ErrorReason{current.Reason}"] : string.Empty;
    public string StatusText => EffectiveFailure?.Code == ErrorCode.Cancelled ? Localization["Cancelled"] : Localization[$"Batch{Snapshot.Phase}"];
    public string PauseText => Snapshot.Phase == BatchPhase.Running && Snapshot.PauseRequested ? Localization["BatchPauseRequestedPending"] :
        Snapshot.PauseReason == BatchPauseReason.None ? string.Empty : Localization[$"BatchPause{Snapshot.PauseReason}"];
    public bool HasPauseNotice => PauseText.Length != 0;
    public string CurrentItemText => Snapshot.Items.FirstOrDefault(item => item.State is BatchItemState.Running or BatchItemState.Inspecting or BatchItemState.AwaitingWarningReview)?.SourcePath ?? string.Empty;
    public string StageText => activeProgress is { } progress ? Localization[PhaseKey(progress.Phase)] : string.Empty;
    public string SummaryText => Localization.Format(new("BatchSummary", [Items.Count, Items.Count(item => item.Included), Items.Count(item => item.Snapshot.State is BatchItemState.Completed or BatchItemState.NoChange)]));
    public string LimitsText => Localization.Format(new("BatchLimits", [BatchDiscoveryLimits.MaximumFiles, BatchDiscoveryLimits.MaximumExaminedEntries]));
    public string ExcludedText => string.Join(Environment.NewLine, Items.Where(item => !item.Included).Select(item => $"{item.SourcePath} — {item.StateText}"));
    public bool HasExcluded => Items.Any(item => !item.Included);
    public string ReviewIssuesText => string.Join(Environment.NewLine, reviewFailures.Select(issue =>
        $"{Snapshot.Items.FirstOrDefault(item => item.Id == issue.ItemId)?.SourcePath}: {Localization[$"Error{issue.Failure.Code}"]}"));
    public string Diagnostics => string.Join(Environment.NewLine, new[] { EffectiveFailure?.Detail }
        .Concat(Snapshot.Items.Select(item => item.Result is { CleanupIssues.IsDefaultOrEmpty: false } result
            ? string.Join(Environment.NewLine, result.CleanupIssues.Select(issue => $"{issue.Path}: {issue.Detail}")) : null))
        .Where(detail => !string.IsNullOrWhiteSpace(detail)));
    public bool HasDiagnostics => !string.IsNullOrWhiteSpace(Diagnostics);
    private Failure? EffectiveFailure => failure ?? Snapshot.Failure;
    private BatchItem? WarningOwner => Snapshot.Items.FirstOrDefault(item => item.State == BatchItemState.AwaitingWarningReview && item.Result?.Phase == JobPhase.AwaitingWarningReview);
    private bool IsWorkspaceAvailable => !IsBusy && !externalOperationActive && !HasWarningCandidate && !HasSafetyBlock &&
        Snapshot.Phase is not (BatchPhase.Inspecting or BatchPhase.Reviewing or BatchPhase.Running);

    public IAsyncRelayCommand AddFilesCommand { get; }
    public IAsyncRelayCommand AddFolderCommand { get; }
    public IAsyncRelayCommand ChooseOutputCommand { get; }
    public IRelayCommand UseSourceFoldersCommand { get; }
    public IRelayCommand<OutputMode> SetOutputModeCommand { get; }
    public IAsyncRelayCommand InspectPendingCommand { get; }
    public IAsyncRelayCommand InspectSelectedCommand { get; }
    public IRelayCommand RemoveSelectedCommand { get; }
    public IRelayCommand<BatchItemViewModel> RemoveItemCommand { get; }
    public IAsyncRelayCommand ReviewCommand { get; }
    public IAsyncRelayCommand RunCommand { get; }
    public IRelayCommand CancelCommand { get; }
    public IRelayCommand PauseCommand { get; }
    public IAsyncRelayCommand PublishWarningsCommand { get; }
    public IAsyncRelayCommand DiscardWarningsCommand { get; }
    public IRelayCommand NewBatchCommand { get; }
    public IRelayCommand ConfirmNewBatchCommand { get; }
    public IRelayCommand KeepCurrentBatchCommand { get; }
    public IRelayCommand CloseReviewCommand { get; }
    public IRelayCommand OpenSelectedDetailsCommand { get; }

    /// <summary>Restores only the default for later inputs; recovered rows keep their saved destination intent.</summary>
    public async Task InitializePreferencesAsync()
    {
        await OutputPreferences.InitializeAsync();

        if (Items.Count == 0)
        {
            outputMode = OutputPreferences.DefaultMode;
        }

        Refresh();
    }

    /// <summary>Requests explicit consent before clearing any existing list, plans or results.</summary>
    private void RequestNewBatch()
    {
        if (!CanEdit)
        {
            return;
        }

        if (Snapshot.Items.IsEmpty)
        {
            StartNewBatch(Snapshot.Revision);
            return;
        }

        newBatchConfirmationRevision = Snapshot.Revision;
        Refresh();
    }

    /// <summary>Clears only the exact reviewed session to which the user consented.</summary>
    private void ConfirmNewBatch()
    {
        var workspaceAvailable = IsWorkspaceAvailable && !Presets.IsBusy;

        if (newBatchConfirmationRevision is not { } revision || !workspaceAvailable)
        {
            return;
        }

        StartNewBatch(revision);
    }

    /// <summary>Declines a reset without clearing errors, progress, selections or approvals.</summary>
    private void KeepCurrentBatch()
    {
        newBatchConfirmationRevision = null;
        Refresh();
    }

    /// <summary>Resets presentation only after Application accepts an ownership-safe atomic reset.</summary>
    private void StartNewBatch(long revision)
    {
        var reset = services.Coordinator.StartNewBatch(revision);
        newBatchConfirmationRevision = null;

        if (!reset.Applied)
        {
            failure = reset.Failure;
            Refresh();
            return;
        }

        operationRevision++;
        outputMode = OutputPreferences.DefaultMode;
        IsReviewOpen = false;
        IsDetailsOpen = false;
        IsRulesOpen = false;
        isReviewCancelled = false;
        LanguageRules.ClearPreview();
        failure = null;
        reviewFailures = [];
        activeProgress = null;
        lastProgressItem = null;
        warningCloseRequested = false;
        ProgressValue = 0;
        IsProgressIndeterminate = false;
        Synchronize();
    }

    /// <summary>Shares only workspace ownership availability, never another item's media state.</summary>
    public void SetWorkspaceAccess(BatchWorkspaceAccess access)
    {
        if (externalOperationActive == access.ExternalOperationActive && writesBlocked == access.WritesBlocked)
        {
            return;
        }

        externalOperationActive = access.ExternalOperationActive;
        writesBlocked = access.WritesBlocked;
        Refresh();
    }

    /// <summary>Cancels and awaits the same active operation before window shutdown continues.</summary>
    public async Task ShutdownAsync()
    {
        Cancel();
        await activeOperation;
        await Presets.WhenIdleAsync();
        await Recovery.WhenIdleAsync();
        await OutputPreferences.WhenIdleAsync();
    }

    /// <summary>Asks about the frozen warning owner even when another row or tab is selected.</summary>
    public void RequestWarningCloseReview()
    {
        warningCloseRequested = HasWarningCandidate;
        Refresh();
    }

    /// <summary>Keeps the same warning candidate without starting remaining files.</summary>
    public void RemainInWarningReview()
    {
        warningCloseRequested = false;
        Refresh();
    }

    /// <summary>Closes only after the one owned warning candidate has been safely discarded.</summary>
    public async Task<bool> DiscardWarningsForCloseAsync()
    {
        if (!HasWarningCandidate || IsBusy)
        {
            return false;
        }

        await DiscardWarningsCommand.ExecuteAsync(null);
        return !HasWarningCandidate && !HasCleanupIssue && !HasSafetyBlock && !HasError;
    }

    /// <summary>Refreshes command predicates when the editor selection changes.</summary>
    partial void OnSelectedItemChanged(BatchItemViewModel? value) => Refresh();

    /// <summary>Updates edit and cancellation availability without changing per-file approvals.</summary>
    partial void OnIsBusyChanged(bool value) => Refresh();

    /// <summary>Adds explicit files without changing existing state when the picker is cancelled.</summary>
    private Task AddFilesAsync() => ExecuteOwnedAsync(async cancellationToken =>
    {
        var paths = await services.Dialogs.SelectSourcesAsync();

        if (paths.Count == 0)
        {
            return;
        }

        await DiscoverAsync(new(BatchInputKind.ExplicitFiles, paths, cancellationToken));
    });

    /// <summary>Captures the folder mode for this addition without reinterpreting previously accepted rows.</summary>
    private Task AddFolderAsync() => ExecuteOwnedAsync(async cancellationToken =>
    {
        var kind = IncludeSubfolders ? BatchInputKind.RecursiveFolder : BatchInputKind.TopLevelFolder;
        var useSourceDirectories = !IsCopyMode || string.IsNullOrEmpty(outputFolder);
        var outputRoot = IncludeSubfolders && !useSourceDirectories ? outputFolder : null;
        var folder = await services.Dialogs.SelectInputFolderAsync();

        if (folder is null)
        {
            return;
        }

        await DiscoverAsync(new(kind, [folder], cancellationToken, outputRoot, useSourceDirectories));
    });

    /// <summary>Accepts a bounded addition, then probes its real files serially by stable item ID.</summary>
    private async Task DiscoverAsync(BatchInputDiscoveryRequest request)
    {
        var selectedMode = EffectiveOutputMode;
        var discovered = await services.Discovery.DiscoverAsync(request);
        request.CancellationToken.ThrowIfCancellationRequested();
        var edit = services.Session.AddDiscoveryResult(discovered);
        failure = edit.Failure;

        if (!edit.Applied)
        {
            return;
        }

        foreach (var editor in Items.Where(editor => editor.Snapshot.IntendedDestinationPath is null).ToArray())
        {
            editor.ApplyOutputMode(selectedMode, outputFolder);
        }

        if (services.Session.Snapshot.Items.Any(item => item.State == BatchItemState.PendingInspection && item.Included))
        {
            await services.Coordinator.InspectPendingAsync(request.CancellationToken);
        }
    }

    /// <summary>Changes every affected destination and invalidates their existing approvals.</summary>
    private Task ChooseOutputAsync() => ExecuteOwnedAsync(async cancellationToken =>
    {
        var folder = await services.Dialogs.SelectOutputFolderAsync();
        cancellationToken.ThrowIfCancellationRequested();

        if (folder is null)
        {
            return;
        }

        ApplyOutputFolder(folder);
    });

    /// <summary>Continues explicitly requested inspection after a cancelled preparation.</summary>
    private Task InspectPendingAsync() => ExecuteOwnedAsync(async cancellationToken =>
        await services.Coordinator.InspectPendingAsync(cancellationToken));

    /// <summary>Requires a fresh per-file inspection and approval after a corrected source.</summary>
    private Task InspectSelectedAsync()
    {
        var itemId = SelectedItem?.Id;
        return ExecuteOwnedAsync(async cancellationToken =>
        {
            if (itemId is { } identifier)
            {
                await services.Coordinator.InspectItemAsync(new(identifier, cancellationToken));
            }
        });
    }

    /// <summary>Removes an unstarted row instead of silently omitting a failed inspection.</summary>
    private void RemoveSelected()
    {
        RemoveItem(SelectedItem);
    }

    /// <summary>Removes the explicitly targeted unfinished row without changing another row's selection or result.</summary>
    private void RemoveItem(BatchItemViewModel? selected)
    {
        if (selected is null)
        {
            return;
        }

        var canRemove = CanEdit && selected.Snapshot.Result is null && Items.Contains(selected);

        if (!canRemove)
        {
            return;
        }

        var removal = services.Session.Remove(selected.Id);

        if (!removal.Applied)
        {
            failure = removal.Failure;
            Refresh();
            return;
        }

        OnEditorChanged();
    }


    /// <summary>Captures displayed consent and creates every independent plan in one explicit Review.</summary>
    private async Task ReviewAsync()
    {
        if (!CanEdit || HasMixedOutputModes)
        {
            return;
        }

        var selectedMode = EffectiveOutputMode;

        // Legacy saved lists can omit destination intent; commit the displayed default before capturing Review's revision.
        foreach (var editor in Items.Where(item => item.Snapshot.IntendedDestinationPath is null).ToArray())
        {
            editor.ApplyOutputMode(selectedMode, outputFolder);
        }

        IsRulesOpen = false;
        isReviewCancelled = false;
        IsReviewPending = true;
        IsReviewOpen = true;
        Refresh();
        var request = new BatchSelectionReviewRequest(Snapshot.Revision,
            Items.Where(item => item.Included && item.ZeroAudioConfirmed).Select(item => item.Id).ToImmutableArray());
        await ExecuteOwnedAsync(async cancellationToken =>
        {
            var review = await services.Coordinator.ReviewSelectionsAsync(request with { CancellationToken = cancellationToken });
            reviewFailures = review.ItemFailures;
            failure = review.Failure;
        });
        isReviewCancelled = EffectiveFailure?.Code == ErrorCode.Cancelled;
        IsReviewPending = false;
        Refresh();
    }

    /// <summary>Runs one reviewed queue and rejects callbacks from another attempt, item or plan.</summary>
    private Task RunAsync()
    {
        if (!CanRun)
        {
            return Task.CompletedTask;
        }

        var review = Snapshot.Review;
        IsReviewOpen = false;
        return ExecuteOwnedAsync(async cancellationToken =>
        {
            if (review is null)
            {
                return;
            }

            var revision = operationRevision;
            Recovery.Checkpoint();
            await Recovery.WhenIdleAsync();
            var progress = new Progress<BatchProgress>(update => UpdateProgress(update, revision));
            var result = await services.Coordinator.RunAsync(new(review.Id, progress, cancellationToken));
            failure = result.Failure;
        });
    }

    /// <summary>Requests cancellation once; Application prevents dispatch of the next file.</summary>
    private void Cancel()
    {
        services.Coordinator.Cancel();
        activeCancellation?.Cancel();
    }

    /// <summary>Publishes the frozen warning candidate without implicitly resuming the queue.</summary>
    private Task PublishWarningsAsync() => ResolveWarningAsync(true);

    /// <summary>Discards the frozen warning candidate through the existing job owner.</summary>
    private Task DiscardWarningsAsync() => ResolveWarningAsync(false);

    /// <summary>Captures the warning's actual item ID before asynchronous review work begins.</summary>
    private Task ResolveWarningAsync(bool publish)
    {
        var owner = WarningOwner;
        return ExecuteOwnedAsync(async cancellationToken =>
        {
            if (owner is null)
            {
                return;
            }

            var request = new BatchWarningRequest(owner.Id, cancellationToken);
            var result = publish ? await services.Coordinator.PublishWarningsAsync(request) : await services.Coordinator.DiscardWarningsAsync(request);
            failure = result.Failure;
            warningCloseRequested = HasWarningCandidate && warningCloseRequested;
        });
    }

    /// <summary>Retains one awaitable command owner, including dialogs and preparation cancellation.</summary>
    private async Task ExecuteOwnedAsync(Func<CancellationToken, Task> operation)
    {
        if (IsBusy || externalOperationActive)
        {
            return;
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previousSnapshot = services.Session.Snapshot;
        activeOperation = completion.Task;
        activeCancellation = new();
        operationRevision++;
        failure = null;
        reviewFailures = [];
        preparationNoticeKey = string.Empty;
        activeProgress = null;
        IsProgressIndeterminate = true;
        ProgressValue = 0;
        IsBusy = true;

        try
        {
            await operation(activeCancellation.Token);
        }
        catch (OperationCanceledException)
        {
            failure = new(ErrorCode.Cancelled);
        }
        catch (OperationFailureException exception)
        {
            failure = exception.Failure;
        }
        catch (Exception exception)
        {
            services.Log.Error(exception, "A batch desktop operation failed");
            failure = new(ErrorCode.IoFailure, exception.Message);
        }
        finally
        {
            LogOperationFailures(previousSnapshot);
            InspectionActivity.End();
            activeCancellation.Dispose();
            activeCancellation = null;
            IsBusy = false;
            IsProgressIndeterminate = false;
            Synchronize();
            completion.TrySetResult();
        }
    }

    /// <summary>Records returned failures once at the operation boundary without replacing their authoritative outcomes.</summary>
    private void LogOperationFailures(BatchSnapshot previous)
    {
        try
        {
            var current = services.Session.Snapshot;
            var reported = new HashSet<(Guid? ItemId, Failure? Failure)>();

            foreach (var item in current.Items)
            {
                var former = previous.Items.FirstOrDefault(candidate => candidate.Id == item.Id);
                var changedOutcome = item.Failure != former?.Failure || item.Result != former?.Result;

                if (!changedOutcome)
                {
                    continue;
                }

                var itemFailure = item.Failure ?? item.Result?.Failure;

                var diagnosticOutcome = itemFailure is not null || item.Result is { CleanupIssues.IsDefaultOrEmpty: false }
                    || item.Result?.Phase == JobPhase.AwaitingWarningReview;

                if (diagnosticOutcome)
                {
                    Report(itemFailure, item.Id, item.Result?.Phase.ToString() ?? item.State.ToString(), item.Result);
                }
            }

            foreach (var issue in reviewFailures)
            {
                Report(issue.Failure, issue.ItemId, "Reviewing", null);
            }

            var operationFailure = failure ?? (current.Failure != previous.Failure ? current.Failure : null);

            if (operationFailure is not null && !reported.Any(entry => entry.Failure == operationFailure))
            {
                Report(operationFailure, null, current.Phase.ToString(), null);
            }

            /// <summary>Uses structured diagnostics while preserving distinct file-local failures.</summary>
            void Report(Failure? outcome, Guid? itemId, string stage, JobResult? result)
            {
                if (!reported.Add((itemId, outcome)))
                {
                    return;
                }

                var level = outcome?.Code == ErrorCode.Cancelled ? LogEventLevel.Information : LogEventLevel.Warning;
                services.Log.Write(level,
                    "Batch operation outcome: stage={Stage}, item={ItemId}, code={Code}, reason={Reason}, detail={Detail}; tool exit={ToolExitCode}, disposition={ToolDisposition}, diagnostics={ToolDiagnostics}; verification={VerificationDetails}; cleanup={@CleanupIssues}",
                    stage, itemId, outcome?.Code, outcome?.Reason, outcome?.Detail, result?.Tool?.ExitCode,
                    result?.Tool?.EffectiveDisposition, result?.Tool?.Diagnostics, result?.Verification?.Details,
                    result is { CleanupIssues.IsDefault: false } ? result.CleanupIssues : []);
            }
        }
        catch (Exception)
        {
            // Diagnostic sinks must never replace the actual media/ownership failure or prevent operation completion.
        }
    }

    /// <summary>Uses live ownership to reject delayed progress from a finished file or earlier run.</summary>
    private void UpdateProgress(BatchProgress update, long revision)
    {
        var owner = services.Session.Snapshot.Items.FirstOrDefault(item => item.Id == update.ItemId);
        var isCurrent = IsBusy && operationRevision == revision && owner?.State == BatchItemState.Running && owner.ApprovedPlan?.Id == update.PlanId;

        if (!isCurrent)
        {
            return;
        }

        lastProgressItem = update.ItemId;
        activeProgress = update.Job;
        ProgressValue = update.Job.Percent ?? 0;
        IsProgressIndeterminate = update.Job.Percent is null;
        Refresh();
    }

    /// <summary>Marshals immutable Application notifications without retaining a stale selected-row target.</summary>
    private void OnSessionChanged(BatchSnapshot snapshot)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            Synchronize();
            return;
        }

        Dispatcher.UIThread.Post(Synchronize);
    }

    /// <summary>Applies observed inspection stages only while the same desktop operation still owns the file.</summary>
    private void OnInspectionProgress(BatchInspectionProgress progress)
    {
        var revision = operationRevision;

        void ApplyCurrentStage()
        {
            var item = services.Session.Snapshot.Items.FirstOrDefault(item => item.Id == progress.ItemId);
            var isCurrent = IsBusy && revision == operationRevision && item?.State == BatchItemState.Inspecting;

            if (!isCurrent)
            {
                return;
            }

            InspectionActivity.Begin(progress.ItemId);
            InspectionActivity.Report(progress);
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyCurrentStage();
            return;
        }

        Dispatcher.UIThread.Post(ApplyCurrentStage);
    }

    /// <summary>Updates stable editor instances by ID and always reads the latest session snapshot.</summary>
    private void Synchronize()
    {
        Snapshot = services.Session.Snapshot;
        var inspectingItem = Snapshot.Items.FirstOrDefault(item => item.State == BatchItemState.Inspecting);

        if (IsBusy && inspectingItem is not null)
        {
            InspectionActivity.Begin(inspectingItem.Id);
        }
        else
        {
            InspectionActivity.End();
        }

        var liveIds = Snapshot.Items.Select(item => item.Id).ToHashSet();

        foreach (var removed in Items.Where(item => !liveIds.Contains(item.Id)).ToArray())
        {
            Items.Remove(removed);
            editors.Remove(removed.Id);
        }

        foreach (var item in Snapshot.Items)
        {
            if (!editors.TryGetValue(item.Id, out var editor))
            {
                editor = new(new(item, services.Session, Localization, outputFolder,
                    () => CanEditItem(item.Id), () => OnItemEdited(item.Id)));
                editors.Add(item.Id, editor);
                Items.Add(editor);
            }

            editor.ApplySnapshot(item);
        }

        var hasSelectedItem = SelectedItem is not null && liveIds.Contains(SelectedItem.Id);

        if (!hasSelectedItem)
        {
            SelectedItem = Items.FirstOrDefault();
        }

        if (lastProgressItem is { } identifier && !Snapshot.Items.Any(item => item.Id == identifier && item.State == BatchItemState.Running))
        {
            activeProgress = null;
        }

        Refresh();
        Recovery.Checkpoint();
    }

    /// <summary>Clears obsolete aggregate validation messages after a deliberate local edit.</summary>
    private void OnEditorChanged()
    {
        reviewFailures = [];
        failure = null;
        Refresh();
    }

    /// <summary>Reports a rejected stale aggregate action without hiding the current per-file evidence.</summary>
    private void OnAggregateSelectionEdited(Failure? editFailure)
    {
        if (editFailure is not null)
        {
            failure = editFailure;
            Refresh();
            return;
        }

        OnEditorChanged();
    }

    /// <summary>Rejects callbacks from editors whose item identity belongs to a previous list.</summary>
    private bool CanEditItem(Guid itemId) => CanEdit && services.Session.Snapshot.Items.Any(item => item.Id == itemId);

    /// <summary>Refreshes diagnostics only for an editor that still belongs to the current list.</summary>
    private void OnItemEdited(Guid itemId)
    {
        if (!services.Session.Snapshot.Items.Any(item => item.Id == itemId))
        {
            return;
        }

        OnEditorChanged();
    }

    /// <summary>Localizes all existing editors and updates queue commands without changing selections.</summary>
    private void Refresh()
    {
        foreach (var item in Items)
        {
            item.Refresh();
        }

        RefreshReviewRows();
        OnPropertyChanged(string.Empty);
        AggregateTracks?.Refresh();
        LanguageRules?.Refresh();
        Presets?.Refresh();
        Recovery?.Refresh();
        AddFilesCommand?.NotifyCanExecuteChanged();
        AddFolderCommand?.NotifyCanExecuteChanged();
        ChooseOutputCommand?.NotifyCanExecuteChanged();
        UseSourceFoldersCommand?.NotifyCanExecuteChanged();
        InspectPendingCommand?.NotifyCanExecuteChanged();
        SetOutputModeCommand?.NotifyCanExecuteChanged();
        InspectSelectedCommand?.NotifyCanExecuteChanged();
        RemoveSelectedCommand?.NotifyCanExecuteChanged();
        RemoveItemCommand?.NotifyCanExecuteChanged();
        ReviewCommand?.NotifyCanExecuteChanged();
        RunCommand?.NotifyCanExecuteChanged();
        CancelCommand?.NotifyCanExecuteChanged();
        PauseCommand?.NotifyCanExecuteChanged();
        PublishWarningsCommand?.NotifyCanExecuteChanged();
        DiscardWarningsCommand?.NotifyCanExecuteChanged();
        NewBatchCommand?.NotifyCanExecuteChanged();
        ConfirmNewBatchCommand?.NotifyCanExecuteChanged();
        KeepCurrentBatchCommand?.NotifyCanExecuteChanged();
        OpenSelectedDetailsCommand?.NotifyCanExecuteChanged();
    }

    /// <summary>Maps the existing single-job progress vocabulary to shared resources.</summary>
    private static string PhaseKey(JobPhase phase) => phase switch
    {
        JobPhase.Validating => "Checking",
        JobPhase.Completed => "Finishing",
        JobPhase.AwaitingWarningReview => "WarningReview",
        _ => phase.ToString()
    };
}
