using System.Collections.Immutable;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MovieSift.Application.Ports;
using MovieSift.Application.QueueLists;
using MovieSift.Core.Planning;
using MovieSift.Desktop.Views;
using Xunit;

namespace MovieSift.Desktop.Tests;

/// <summary>Protects direct queue actions, cosmetic track tabs and explicit remembered output choices.</summary>
public sealed class WorkspaceQualityRegressionTests
{
    /// <summary>Protects the compact corner action from long titles, short-title metadata and list scrollbars.</summary>
    [AvaloniaTheory]
    [InlineData("en", 240, false)]
    [InlineData("ru", 240, false)]
    [InlineData("en", 320, false)]
    [InlineData("ru", 320, false)]
    [InlineData("en", 400, false)]
    [InlineData("ru", 400, false)]
    [InlineData("en", 240, true)]
    [InlineData("ru", 240, true)]
    public async Task CompactQueueCornerReservesTheTitleAndMetadata(string language, int width, bool shortName)
    {
        const double minimumTargetSize = 32;
        const double boundsTolerance = 1;
        var fixture = SoftWorkspaceRenderTests.CreateLongNameFixture();
        await fixture.LoadAsync();
        await fixture.Main.ChangeLanguageCommand.ExecuteAsync(language);
        var view = new BatchView { DataContext = fixture.Batch };
        var window = new Window { Content = view, Width = 1100, Height = 800 };
        window.Show();

        try
        {
            Dispatcher.UIThread.RunJobs();
            view.FindControl<Grid>("WorkspaceColumns")!.ColumnDefinitions = new($"{width},*");
            window.UpdateLayout();
            var first = fixture.Batch.Items[0];
            var second = fixture.Batch.Items[1];
            fixture.Batch.SelectedItem = second;
            var list = view.FindControl<ListBox>("BatchFileList")!;
            var remove = Assert.Single(list.GetVisualDescendants().OfType<Button>(), button =>
                button.Name == "RemoveQueueItemButton" && ReferenceEquals(button.DataContext, first));
            var name = Assert.Single(list.GetVisualDescendants().OfType<Button>(), button =>
                button.Name == "FileDetailsNameButton" && ReferenceEquals(button.DataContext, first));

            if (shortName)
            {
                Assert.IsType<TextBlock>(name.Content).Text = "Episode.mkv";
            }

            window.UpdateLayout();
            remove.BringIntoView();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            using var renderedFrame = window.CaptureRenderedFrame();
            var nameBounds = new Rect(name.TranslatePoint(default, window)!.Value, name.Bounds.Size);
            var removeBounds = new Rect(remove.TranslatePoint(default, window)!.Value, remove.Bounds.Size);
            Assert.Equal(minimumTargetSize, remove.Bounds.Width);
            Assert.Equal(minimumTargetSize, remove.Bounds.Height);
            Assert.True(nameBounds.Right < removeBounds.Left);
            Assert.InRange(removeBounds.Top - nameBounds.Top, -boundsTolerance, boundsTolerance);
            var content = Assert.IsType<StackPanel>(name.Parent);
            var metadata = content.Children.OfType<TextBlock>().First();
            var metadataBounds = new Rect(metadata.TranslatePoint(default, window)!.Value, metadata.Bounds.Size);
            Assert.True(metadataBounds.Top >= removeBounds.Bottom);
            var listBounds = new Rect(list.TranslatePoint(default, window)!.Value, list.Bounds.Size);
            Assert.True(removeBounds.Right <= listBounds.Right);
            var hit = window.InputHitTest(removeBounds.Center);
            Assert.True(ReferenceEquals(hit, remove) || hit is Visual visual && visual.GetVisualAncestors().Contains(remove),
                $"Remove bounds={removeBounds}; list={listBounds}; hit={hit}");
            Assert.Same(first, remove.CommandParameter);
            Assert.True(remove.Command!.CanExecute(remove.CommandParameter));
            remove.Command.Execute(remove.CommandParameter);
            Assert.DoesNotContain(first, fixture.Batch.Items);
            Assert.Same(second, Assert.Single(fixture.Batch.Items));
            Assert.Same(second, fixture.Batch.SelectedItem);
            Assert.Empty(fixture.Backend.RemuxRequests);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>Removing the targeted row cannot remove the currently selected different source.</summary>
    [AvaloniaFact]
    public async Task QueueRowRemoveTargetsItsOwnItemAndNewQueueActuallyConfirms()
    {
        var fixture = new BatchViewModelFixture();
        await fixture.LoadAsync();
        var first = fixture.Batch.Items[0];
        var second = fixture.Batch.Items[1];
        fixture.Batch.SelectedItem = second;
        fixture.Batch.RemoveItemCommand.Execute(first);
        Assert.DoesNotContain(first, fixture.Batch.Items);
        Assert.Same(second, Assert.Single(fixture.Batch.Items));
        Assert.Same(second, fixture.Batch.SelectedItem);
        var view = new BatchView { DataContext = fixture.Batch };
        var window = new Window { Content = view };
        window.Show();

        try
        {
            Dispatcher.UIThread.RunJobs();
            view.FindControl<Button>("NewBatchButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(fixture.Batch.HasNewBatchConfirmation);
            Assert.Single(fixture.Batch.Items);
            fixture.Batch.KeepCurrentBatchCommand.Execute(null);
            Assert.Single(fixture.Batch.Items);
            Assert.Empty(fixture.Backend.RemuxRequests);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>Changing the visible track category and language leaves authoritative selections and Review intact.</summary>
    [AvaloniaFact]
    public async Task TrackTabsAndEmptyPresetPickerArePresentationOnly()
    {
        var fixture = new BatchViewModelFixture();
        await fixture.PrepareAsync();
        var snapshot = fixture.Batch.Snapshot;
        var item = fixture.Batch.Items[0];
        var selection = item.Tracks.Select(track => track.Keep).ToArray();
        item.SelectedTrackTab = 1;
        fixture.Batch.AggregateTracks.SelectedTrackTab = 1;
        await fixture.Main.ChangeLanguageCommand.ExecuteAsync("ru");
        Assert.Equal(1, item.SelectedTrackTab);
        Assert.Equal(1, fixture.Batch.AggregateTracks.SelectedTrackTab);
        Assert.Equal(selection, item.Tracks.Select(track => track.Keep));
        Assert.Same(snapshot, fixture.Batch.Snapshot);
        await fixture.Batch.Presets.InitializeAsync();
        Assert.False(fixture.Batch.Presets.CanSelect);
        Assert.False(fixture.Batch.Presets.HasPresets);
        Assert.Empty(fixture.Backend.RemuxRequests);
    }

    /// <summary>Remembered replacement is a default only; later inputs and a new queue still need fresh Review.</summary>
    [AvaloniaFact]
    public async Task RememberedChoiceSurvivesNewQueueWithoutGrantingApproval()
    {
        var store = new MemoryOutputPreferences { Value = new(true, OutputMode.ReplaceSource) };
        var fixture = new BatchViewModelFixture(outputPreferences: store);
        await fixture.Batch.InitializePreferencesAsync();
        Assert.True(fixture.Batch.OutputPreferences.RememberChoice);
        Assert.True(fixture.Batch.IsReplaceMode);
        await fixture.Batch.AddFilesCommand.ExecuteAsync(null);
        Assert.All(fixture.Batch.Items, item =>
        {
            Assert.Equal(OutputMode.ReplaceSource, item.Snapshot.OutputMode);
            Assert.Null(item.ApprovedPlan);
        });
        fixture.Batch.NewBatchCommand.Execute(null);
        fixture.Batch.ConfirmNewBatchCommand.Execute(null);
        Assert.Empty(fixture.Batch.Items);
        Assert.True(fixture.Batch.IsReplaceMode);
        Assert.False(fixture.Batch.CanRun);
        fixture.Batch.SelectedOutputModeIndex = (int)OutputMode.Copy;
        await fixture.Batch.OutputPreferences.WhenIdleAsync();
        Assert.Equal(new(true, OutputMode.Copy), store.Value);
        Assert.Empty(fixture.Backend.RemuxRequests);
    }

    /// <summary>Remember stores the displayed restored mode, while a mixed queue offers no ambiguous preference.</summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RememberChoiceUsesRestoredModesAndRejectsMixedIntent(bool mixed)
    {
        var store = new MemoryOutputPreferences();
        var fixture = new BatchViewModelFixture(initializeQueue: false, outputPreferences: store);
        fixture.QueueStore.List = new(fixture.Backend.Inspections.Keys.Select((source, index) =>
        {
            var mode = mixed && index == 0 ? OutputMode.Copy : OutputMode.ReplaceSource;
            var destination = mode == OutputMode.Copy ? source + ".trimmed.mkv" : source;
            return new QueueListEntry(source, destination, OutputMode: mode);
        }).ToImmutableArray());
        await fixture.Batch.InitializePreferencesAsync();
        await fixture.Batch.Recovery.InitializeAsync();
        await fixture.Batch.Recovery.RestoreCommand.ExecuteAsync(null);
        Assert.Equal(mixed, fixture.Batch.HasMixedOutputModes);
        Assert.Equal(!mixed, fixture.Batch.CanRememberOutputChoice);
        fixture.Batch.OutputPreferences.RememberChoice = true;
        await fixture.Batch.OutputPreferences.WhenIdleAsync();
        Assert.Equal(!mixed, fixture.Batch.OutputPreferences.RememberChoice);
        Assert.Equal(mixed ? new(false, OutputMode.Copy) : new(true, OutputMode.ReplaceSource), store.Value);
        Assert.All(fixture.Batch.Items, item => Assert.Null(item.ApprovedPlan));
        Assert.Empty(fixture.Backend.RemuxRequests);

        fixture.Batch.SelectedOutputModeIndex = (int)OutputMode.Copy;
        await fixture.Batch.OutputPreferences.WhenIdleAsync();
        Assert.True(fixture.Batch.CanRememberOutputChoice);
        Assert.Equal(OutputMode.Copy, store.Value.Mode);
    }

    /// <summary>Expanding file details preserves both the existing shelf and the track viewport's user offset.</summary>
    [AvaloniaFact]
    public async Task ExpandingDetailsDoesNotMoveTheViewportOrCollapseTheFileList()
    {
        var fixture = new BatchViewModelFixture();
        await fixture.LoadAsync();
        var view = new BatchView { DataContext = fixture.Batch };
        var window = new Window { Content = view, Width = 640, Height = 480 };
        window.Show();

        try
        {
            Dispatcher.UIThread.RunJobs();
            var shelf = view.FindControl<Expander>("FileSidebar")!;
            shelf.IsExpanded = true;
            window.UpdateLayout();
            var scroll = view.FindControl<ScrollViewer>("WorkspaceScrollViewer")!;
            scroll.Offset = new Vector(0, 20);
            window.UpdateLayout();
            var offset = scroll.Offset;
            Assert.True(offset.Y > 0);
            fixture.Batch.IsDetailsOpen = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(shelf.IsExpanded);
            Assert.Equal(offset, scroll.Offset);
            Assert.Empty(fixture.Backend.RemuxRequests);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>The remembered output choice alone can require waiting on close.</summary>
    [AvaloniaFact]
    public async Task CloseWaitsForTheLastOutputPreferenceWrite()
    {
        var release = BatchViewModelFixture.Signal();
        var store = new MemoryOutputPreferences { SaveGate = release.Task };
        var fixture = new BatchViewModelFixture(outputPreferences: store);
        await fixture.QueueInitialization;
        var window = new MainWindow { DataContext = fixture.Main };
        var closed = BatchViewModelFixture.Signal();
        window.Closed += (_, _) => closed.TrySetResult();
        window.Show();

        try
        {
            fixture.Batch.OutputPreferences.RememberChoice = true;
            Assert.True(fixture.Batch.OutputPreferences.IsSaving);
            window.Close();
            Assert.True(window.IsVisible);
            Assert.False(fixture.Batch.CanRememberOutputChoice);
            release.TrySetResult();
            await BatchViewModelFixture.Await(closed.Task);
            Assert.True(store.Value.Remember);
            Assert.False(fixture.Batch.OutputPreferences.IsSaving);
        }
        finally
        {
            release.TrySetResult();
            window.Close();
        }
    }

    private sealed class MemoryOutputPreferences : IOutputPreferencesStore
    {
        public OutputPreference Value { get; set; } = new(false, OutputMode.Copy);
        public Task SaveGate { get; init; } = Task.CompletedTask;
        public Task<OutputPreference> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Value);
        public async Task SaveAsync(OutputPreference preference, CancellationToken cancellationToken = default)
        {
            await SaveGate.WaitAsync(cancellationToken);
            Value = preference;
        }
    }
}
