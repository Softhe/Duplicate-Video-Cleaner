using System.Windows.Input;
using DuplicateVideoCleaner.Mvvm;

namespace DuplicateVideoCleaner.ViewModels;

// Which groups the Review list shows. Bulk selection always applies to every group.
internal enum ReviewFilter { All, Unreviewed, NeedsAttention, StrongMatches, WithSelection, KeeperSelected, NoCopyLeft, LongerThanWindow, Protected }

internal sealed class ReviewViewModel : ObservableObject
{
    // File rows kept for recently shown groups; older groups rebuild their rows when shown again.
    internal const int MaxGroupsWithRows = 8;
    private readonly MainViewModel _main;
    private IReadOnlyList<GroupItemViewModel> _allGroups = [];
    private IReadOnlyList<GroupItemViewModel> _groups = [];
    private readonly LinkedList<GroupItemViewModel> _recentGroups = new();
    private GroupItemViewModel? _selectedGroup;
    private string _status = string.Empty;
    private string _searchText = string.Empty;
    private ReviewFilter _filter;
    private bool _permanentDeletion;
    private CancellationTokenSource? _exportCancellation;
    private CancellationTokenSource? _checksCancellation;

    internal ReviewViewModel(MainViewModel main)
    {
        _main = main;
        _permanentDeletion = main.Settings.PermanentDeletion;
        SelectSuggestedCommand = new RelayCommand(SelectSuggested, () => CanAct);
        SelectAllCommand = new RelayCommand(() => SelectAll(true), () => CanAct);
        SelectNoneCommand = new RelayCommand(() => SelectAll(false), () => CanAct);
        UndoCommand = new RelayCommand(Undo, () => CanAct && Workspace.CanUndo);
        RedoCommand = new RelayCommand(Redo, () => CanAct && Workspace.CanRedo);
        NextUnreviewedCommand = new RelayCommand(() => MoveToUnreviewed(1), () => Groups.Count > 0);
        PreviousUnreviewedCommand = new RelayCommand(() => MoveToUnreviewed(-1), () => Groups.Count > 0);
        ClearFilterCommand = new RelayCommand(ClearFilter, () => HasFilter);
        RescanCommand = new AsyncCommand(() => _main.Scan.ScanAsync(), () => !IsBusy);
        ClearResultsCommand = new RelayCommand(ClearResults, () => !IsBusy && _main.Workspace.Context is not null);
        ExportCommand = new AsyncCommand(ExportAsync, () => CanAct);
        CancelExportCommand = new RelayCommand(CancelExport, () => _exportCancellation is not null);
        MoveCommand = new AsyncCommand(RemoveSelectedAsync, () => CanAct && _main.Workspace.SelectedCount > 0);
        OpenLogCommand = new RelayCommand(_main.OpenCleanupLog);
        RetryChecksCommand = new AsyncCommand(RetryChecksAsync, () => CanAct && Workspace.RetryableChecks > 0);
        CancelChecksCommand = new RelayCommand(CancelChecks, () => _checksCancellation is not null);
    }

    internal ReviewWorkspace Workspace => _main.Workspace;
    internal IThumbnailProvider? Thumbnails { get; set; }
    internal bool IsBusy => _main.IsBusy;
    private bool CanAct => !IsBusy && Workspace.HasResults;
    public bool ShowThumbnails => _main.ShowThumbnails;

    public ICommand SelectSuggestedCommand { get; }
    public ICommand SelectAllCommand { get; }
    public ICommand SelectNoneCommand { get; }
    public ICommand UndoCommand { get; }
    public ICommand RedoCommand { get; }
    public ICommand NextUnreviewedCommand { get; }
    public ICommand PreviousUnreviewedCommand { get; }
    public ICommand ClearFilterCommand { get; }
    public ICommand RescanCommand { get; }
    public ICommand ClearResultsCommand { get; }
    public ICommand ExportCommand { get; }
    public ICommand CancelExportCommand { get; }
    public ICommand MoveCommand { get; }
    public ICommand OpenLogCommand { get; }
    public ICommand RetryChecksCommand { get; }
    public ICommand CancelChecksCommand { get; }

    // Files whose metadata or content check failed, timed out or is still due.
    public string RetryChecksText => Workspace.HasResults && Workspace.RetryableChecks is var count and > 0
        ? $"Retry checks ({count})" : "Retry checks";
    public bool HasRetryableChecks => Workspace.HasResults && Workspace.RetryableChecks > 0;
    public bool IsCheckingAgain => _checksCancellation is not null;

    // The groups the list shows (after search and filter).
    public IReadOnlyList<GroupItemViewModel> Groups
    {
        get => _groups;
        private set => Set(ref _groups, value);
    }

    // Every group of the review, whatever the filter.
    internal IReadOnlyList<GroupItemViewModel> AllGroups => _allGroups;

    public GroupItemViewModel? SelectedGroup
    {
        get => _selectedGroup;
        set
        {
            var previous = _selectedGroup;
            if (!Set(ref _selectedGroup, value)) return;
            Thumbnails?.CancelPending();
            previous?.ReleaseThumbnails();
            if (value is not null)
            {
                Workspace.MarkVisited(value.Group);
                value.OnVisited();
                KeepRows(value);
            }
            Raise(nameof(HasSelectedGroup), nameof(ListSummary));
        }
    }
    public bool HasSelectedGroup => SelectedGroup is not null;

    // Bounds memory over a long review: only the most recently shown groups keep their rows.
    private void KeepRows(GroupItemViewModel group)
    {
        _recentGroups.Remove(group);
        _recentGroups.AddFirst(group);
        while (_recentGroups.Count > MaxGroupsWithRows)
        {
            var oldest = _recentGroups.Last!.Value;
            _recentGroups.RemoveLast();
            if (!ReferenceEquals(oldest, _selectedGroup)) oldest.ReleaseFiles();
        }
    }

    public string SearchText
    {
        get => _searchText;
        set { if (Set(ref _searchText, value ?? string.Empty)) ApplyFilter(); }
    }

    public IReadOnlyList<string> FilterNames { get; } =
    [
        "All groups", "Not yet reviewed", "Needs attention", "Identical or high confidence", "With selected files",
        "Suggested keeper selected", "No copy will remain", "Longer than the time window", "With protected clips"
    ];

    public int FilterIndex
    {
        get => (int)_filter;
        set
        {
            var filter = Enum.IsDefined(typeof(ReviewFilter), value) ? (ReviewFilter)value : ReviewFilter.All;
            if (filter == _filter) return;
            _filter = filter;
            Raise();
            ApplyFilter();
        }
    }

    public bool HasFilter => _filter != ReviewFilter.All || SearchText.Trim().Length > 0;
    public bool HasNoMatches => _allGroups.Count > 0 && Groups.Count == 0;

    // "Showing 3 of 140 groups" with a filter, otherwise how many groups have been opened.
    public string ListSummary
    {
        get
        {
            if (_allGroups.Count == 0) return string.Empty;
            var reviewed = _allGroups.Count(group => group.IsReviewed);
            return HasFilter
                ? $"Showing {Groups.Count} of {_allGroups.Count} groups"
                : $"{reviewed} of {_allGroups.Count} groups reviewed";
        }
    }

    private static bool Include(GroupItemViewModel group, ReviewFilter filter) => filter switch
    {
        ReviewFilter.Unreviewed => !group.IsReviewed,
        ReviewFilter.NeedsAttention => group.NeedsAttention,
        ReviewFilter.StrongMatches => group.Confidence is DuplicateConfidence.Identical or DuplicateConfidence.High,
        ReviewFilter.WithSelection => group.SelectedCount > 0,
        ReviewFilter.KeeperSelected => group.KeeperSelected,
        ReviewFilter.NoCopyLeft => group.LeavesNoCopy,
        ReviewFilter.LongerThanWindow => group.ExceedsWindow,
        ReviewFilter.Protected => group.HasProtected,
        _ => true
    };

    // Filters are applied when the search or filter changes (and after a rescan or removal), not on
    // every tick, so a group the user is working in does not vanish from under the pointer.
    private void ApplyFilter()
    {
        var query = SearchText.Trim();
        Groups = _allGroups.Where(group => (query.Length == 0 || group.Matches(query)) && Include(group, _filter)).ToArray();
        if (SelectedGroup is null || !Groups.Contains(SelectedGroup)) SelectedGroup = Groups.FirstOrDefault();
        Raise(nameof(HasFilter), nameof(HasNoMatches), nameof(ListSummary));
        CommandManager.InvalidateRequerySuggested();
    }

    private void ClearFilter()
    {
        _filter = ReviewFilter.All;
        _searchText = string.Empty;
        Raise(nameof(FilterIndex), nameof(SearchText));
        ApplyFilter();
    }

    // Wraps around the shown list; does nothing when every shown group has been reviewed.
    internal void MoveToUnreviewed(int direction)
    {
        if (Groups.Count == 0) return;
        var start = SelectedGroup is null ? -1 : IndexOf(Groups, SelectedGroup);
        for (var step = 1; step <= Groups.Count; step++)
        {
            var index = ((start + direction * step) % Groups.Count + Groups.Count) % Groups.Count;
            if (Groups[index].IsReviewed) continue;
            SelectedGroup = Groups[index];
            return;
        }
        Status = "Every shown group has been reviewed.";
    }

    private static int IndexOf(IReadOnlyList<GroupItemViewModel> groups, GroupItemViewModel group)
    {
        for (var index = 0; index < groups.Count; index++)
            if (ReferenceEquals(groups[index], group)) return index;
        return -1;
    }

    // Scan settings as one muted line, e.g. "14 groups · 41 files in D:\Recordings · 60 s strict window · keep oldest · subfolders included".
    public string Summary
    {
        get
        {
            if (Workspace.Context is not { } context) return string.Empty;
            return $"{(Workspace.Groups.Count == 1 ? "1 group" : $"{Workspace.Groups.Count} groups")} · {DisplayText.Files(Workspace.FileCount)} in {context.Root} · " +
                $"{context.ThresholdSeconds} s window · keep {DuplicateScanner.KeeperRule(context.KeepMode)} · " +
                $"{(context.IncludeSubfolders ? "subfolders included" : "this folder only")}" +
                (context.ProtectUndated ? " · undated clips protected" : string.Empty) +
                (context.Grouping == GroupingMode.Chained ? " · chained window" : string.Empty) +
                $" · {ScanContext.Describe(context.AutoSelection)}" +
                (context.VerifyContent ? " · content verified" : string.Empty);
        }
    }

    // Warnings from the scan, or the outcome of the last removal or export.
    public string Status
    {
        get => _status;
        internal set { if (Set(ref _status, value)) Raise(nameof(HasStatus)); }
    }
    public bool HasStatus => !string.IsNullOrWhiteSpace(Status);

    public string SelectionTotal => Workspace.SelectedCount == 0
        ? "Nothing selected"
        : $"{DisplayText.Files(Workspace.SelectedCount)} · {DisplayText.Size(Workspace.SelectedBytes)}";

    // Where the selection is and how strong it is, e.g. "selected across 3 groups · 2 identical · 1 not compared".
    public string SelectionDetail
    {
        get
        {
            if (Workspace.SelectedCount == 0) return "Tick files to remove them";
            var groups = Workspace.GroupsWithSelection;
            var confidence = string.Join(" · ", Workspace.SelectedByConfidence().Select(entry => $"{entry.Count} {DisplayText.Confidence(entry.Confidence)}"));
            return $"selected across {(groups == 1 ? "1 group" : $"{groups} groups")}" + (confidence.Length == 0 ? string.Empty : $" · {confidence}");
        }
    }

    public string? SelectionWarning
    {
        get
        {
            if (Workspace.SelectedCount == 0) return null;
            var withoutCopy = Workspace.GroupsWithoutSurvivors();
            return withoutCopy == 0 ? null : withoutCopy == 1
                ? "1 group will have no remaining copy"
                : $"{withoutCopy} groups will have no remaining copy";
        }
    }
    public bool HasSelectionWarning => SelectionWarning is not null;

    // Recovery moves files beside their folder on the same volume, so it frees nothing yet.
    public string SpaceNote => Workspace.SelectedCount == 0 ? string.Empty : PermanentDeletion
        ? $"Frees up to about {DisplayText.Size(Workspace.SelectedBytes)} on disk"
        : "Recovery frees no disk space until it is emptied";

    public string SelectionAutomationName => Workspace.SelectedCount == 0
        ? "Nothing selected"
        : $"{Workspace.SelectedCount} files selected, {DisplayText.Size(Workspace.SelectedBytes)}";

    public bool PermanentDeletion
    {
        get => _permanentDeletion;
        set
        {
            if (!Set(ref _permanentDeletion, value)) return;
            Raise(nameof(RemovalMethodIndex), nameof(MoveGlyph), nameof(MoveText), nameof(MoveAutomationName), nameof(SpaceNote));
            _main.SaveSettings();
        }
    }

    // 0 = Recovery, 1 = permanent deletion (the removal method combo box).
    public int RemovalMethodIndex
    {
        get => PermanentDeletion ? 1 : 0;
        set => PermanentDeletion = value == 1;
    }

    public string MoveGlyph => PermanentDeletion ? "\uE74D" : "\uE7B8";
    public string MoveText => PermanentDeletion ? "Delete permanently…" : "Move selected…";
    public string MoveAutomationName => PermanentDeletion ? "Delete selected files permanently" : "Move selected files to Recovery";
    public bool IsExporting => _exportCancellation is not null;
    public bool IsWorking => _main.Busy is BusyOperation.Export or BusyOperation.Removal or BusyOperation.Checks;

    internal void OnBusyChanged()
    {
        Raise(nameof(IsWorking), nameof(IsExporting), nameof(IsCheckingAgain), nameof(HasRetryableChecks), nameof(RetryChecksText));
        if (Thumbnails is { } thumbnails) thumbnails.Paused = _main.Busy is BusyOperation.Scan or BusyOperation.Removal or BusyOperation.Checks;
    }

    // Thumbnails were turned on or off: shown rows ask again or drop their images; the review stays as it is.
    internal void OnThumbnailsChanged()
    {
        Thumbnails?.CancelPending();
        Raise(nameof(ShowThumbnails));
        foreach (var group in _recentGroups) group.ReloadThumbnails();
        SelectedGroup?.ReloadThumbnails();
    }

    // Rebuilds the group list from the workspace (after a scan, removal or clear). The shown group
    // stays shown when any of its files remain; otherwise the group now in its place is shown.
    internal void Reload(string? scanStatus = null)
    {
        var previousFiles = SelectedGroup?.Group.Files.Select(file => file.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var previousIndex = SelectedGroup is null ? -1 : IndexOf(Groups, SelectedGroup);
        Thumbnails?.CancelPending();
        _recentGroups.Clear();
        _allGroups = Workspace.Groups.Select(group => new GroupItemViewModel(this, Workspace, group)).ToArray();
        var query = SearchText.Trim();
        Groups = _allGroups.Where(group => (query.Length == 0 || group.Matches(query)) && Include(group, _filter)).ToArray();
        SelectedGroup = (previousFiles is null ? null : Groups.FirstOrDefault(group => group.Group.Files.Any(file => previousFiles.Contains(file.FullPath))))
            ?? (previousIndex >= 0 && Groups.Count > 0 ? Groups[Math.Min(previousIndex, Groups.Count - 1)] : null)
            ?? Groups.FirstOrDefault();
        if (scanStatus is not null) Status = ScanWarnings(scanStatus);
        RaiseTotals();
        Raise(nameof(Summary), nameof(HasFilter), nameof(HasNoMatches), nameof(ListSummary), nameof(HasRetryableChecks), nameof(RetryChecksText));
    }

    // The scan status repeats the scan settings already shown in Summary; keep only the warnings.
    private string ScanWarnings(string status)
    {
        var description = Workspace.Context?.Description;
        if (description is not null && status.StartsWith(description, StringComparison.Ordinal))
            status = status[description.Length..];
        return status.Trim().TrimStart('·').Trim();
    }

    // Bulk changes refresh every group header and the rows that exist; a single toggle refreshes
    // only its row and group (see GroupItemViewModel.OnFileSelectionChanged).
    internal void OnSelectionChanged()
    {
        foreach (var group in _allGroups) group.Refresh();
        RaiseTotals();
    }

    internal void OnTotalsChanged() => RaiseTotals();

    private void RaiseTotals()
    {
        Raise(nameof(SelectionTotal), nameof(SelectionDetail), nameof(SelectionAutomationName), nameof(SelectionWarning),
            nameof(HasSelectionWarning), nameof(SpaceNote));
        CommandManager.InvalidateRequerySuggested();
    }

    internal void SelectSuggested()
    {
        if (!CanAct) return;
        Workspace.SelectSuggested();
        OnSelectionChanged();
    }

    internal void SelectAll(bool selected)
    {
        if (!CanAct) return;
        Workspace.SelectAll(selected);
        OnSelectionChanged();
    }

    internal void Undo()
    {
        if (CanAct && Workspace.Undo()) OnSelectionChanged();
    }

    internal void Redo()
    {
        if (CanAct && Workspace.Redo()) OnSelectionChanged();
    }

    internal void ClearResults()
    {
        if (IsBusy) return;
        Workspace.Clear();
        Reload();
        Status = string.Empty;
        _main.OnResultsChanged();
        _main.Scan.SetStatus("Results cleared. Choose a folder or adjust the rules for another scan.");
        _main.Activity.Add("Results cleared", "The in-memory review was cleared; no video files were changed.", true);
        _main.Navigate(WorkspacePage.Scan);
    }

    internal void CancelExport() => _exportCancellation?.Cancel();
    internal void CancelChecks() => _checksCancellation?.Cancel();

    // Reads failed metadata again and repeats failed content checks. The selection is kept.
    internal async Task RetryChecksAsync()
    {
        if (!CanAct || Workspace.RetryableChecks == 0 || !_main.TryBeginBusy(BusyOperation.Checks)) return;
        using var cancellation = new CancellationTokenSource();
        _checksCancellation = cancellation;
        Raise(nameof(IsCheckingAgain));
        Status = "Retrying checks…";
        try
        {
            IProgress<string> progress = new Progress<string>(text => { if (_checksCancellation is not null) Status = text; });
            var result = await Workspace.RetryChecksAsync(_main.Probe, progress.Report, cancellation.Token);
            Reload();
            Status = result;
        }
        catch (OperationCanceledException)
        {
            Reload();
            Status = "Retrying checks was cancelled. Results that finished were kept.";
        }
        catch (Exception ex)
        {
            Reload();
            Status = $"Retrying checks stopped: {ex.Message} Results that finished were kept.";
            _main.Activity.Add("Retrying checks stopped", ex.Message, false);
        }
        finally
        {
            _checksCancellation = null;
            Raise(nameof(IsCheckingAgain), nameof(HasRetryableChecks), nameof(RetryChecksText));
            _main.EndBusy();
        }
    }

    private async Task ExportAsync()
    {
        if (!CanAct || Workspace.Context is not { } context) return;
        var destination = _main.FolderPicker.PickFolder("Choose a folder for the CSV and text dry-run reports", Directory.Exists(context.Root) ? context.Root : null);
        if (destination is null) return;
        await ExportToAsync(destination);
    }

    internal async Task ExportToAsync(string destination, Func<string, DryRunContext, CancellationToken, ExportResult>? export = null)
    {
        if (!CanAct || !_main.TryBeginBusy(BusyOperation.Export)) return;
        using var cancellation = new CancellationTokenSource();
        _exportCancellation = cancellation;
        Raise(nameof(IsExporting));
        Status = "Exporting dry run…";
        try { Status = await Workspace.ExportDryRunAsync(destination, cancellation.Token, export); }
        finally
        {
            _exportCancellation = null;
            Raise(nameof(IsExporting));
            _main.EndBusy();
        }
    }

    internal DialogViewModel CreateRemovalConfirmation(IReadOnlyList<VideoCandidate> selected)
    {
        var permanent = PermanentDeletion;
        var bytes = selected.Sum(file => file.Size);
        var groups = selected.Select(file => Workspace.Session.GroupNumberOf(file.FullPath)).Distinct().Count();
        var withoutSurvivors = Workspace.GroupsWithoutSurvivors();
        var videos = selected.Select(file => Workspace.Reviewed[file.FullPath]).ToArray();
        var confidence = string.Join(" · ", videos.GroupBy(video => video.Confidence).OrderBy(level => level.Key)
            .Select(level => $"{level.Count()} {DisplayText.Confidence(level.Key)}"));
        var recoveryFolders = selected.Select(file => Path.Combine(Path.GetDirectoryName(file.FullPath)!, RecoveryStore.DirectoryName))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        var warnings = new List<string>();
        if (withoutSurvivors > 0)
            warnings.Add($"Every copy of a recording is selected in {(withoutSurvivors == 1 ? "1 group" : $"{withoutSurvivors} groups")}. No file will remain of those recordings.");
        var keepers = videos.Count(video => video.SuggestedKeep);
        if (keepers > 0) warnings.Add($"{(keepers == 1 ? "1 suggested keeper is" : $"{keepers} suggested keepers are")} selected for removal.");
        var differentContent = videos.Count(video => video.Content == ContentVerification.Different);
        if (differentContent > 0) warnings.Add($"{DisplayText.Files(differentContent)} have different content from the file they were compared with.");
        var different = videos.Count(video => video.Content != ContentVerification.Different && video.Confidence == DuplicateConfidence.Low);
        if (different > 0) warnings.Add($"{DisplayText.Files(different)} differ in duration, resolution or size from the file they were compared with.");
        var unverified = videos.Count(video => video.Content is ContentVerification.Failed or ContentVerification.Pending);
        if (unverified > 0) warnings.Add($"{DisplayText.Files(unverified)} could not have their content verified. Use Retry checks to try again.");
        var unknown = videos.Count(video => video.Confidence == DuplicateConfidence.Unknown);
        if (unknown > 0) warnings.Add($"{DisplayText.Files(unknown)} could not be compared because metadata was unavailable.");
        var linked = permanent ? selected.Where(file => FileSnapshot.LinkCount(file.FullPath) > 1).ToArray() : [];
        if (linked.Length > 0)
        {
            bytes -= linked.Sum(file => file.Size);
            warnings.Add($"{DisplayText.Files(linked.Length)} {(linked.Length == 1 ? "has" : "have")} other hard links, so deleting {(linked.Length == 1 ? "it" : "them")} frees no space.");
        }

        var title = permanent
            ? $"Permanently delete {DisplayText.Files(selected.Count)}?"
            : $"Move {DisplayText.Files(selected.Count)} to Recovery?";
        var message = (permanent
            ? $"This cannot be undone. The files will not go to Recovery. About {DisplayText.Size(bytes)} will be freed (an estimate: compressed, sparse or hard-linked files free less)."
            : "They'll be moved, not deleted. You can restore them from Activity & Recovery. Storage is freed only after permanent deletion.") +
            " Each file is removed only while the copy you're keeping still matches the scan.";
        var acknowledgement = withoutSurvivors > 0
            ? $"I understand that no copy of {(withoutSurvivors == 1 ? "1 recording" : $"{withoutSurvivors} recordings")} will remain"
            : permanent && warnings.Count > 0 ? "I've reviewed these warnings and want to delete these files permanently" : null;
        return new DialogViewModel(title, message, "Cancel", permanent ? "Delete permanently" : "Confirm move", primaryIsDestructive: true)
        {
            Facts =
            [
                new("Files", $"{DisplayText.Files(selected.Count)} from {(groups == 1 ? "1 group" : $"{groups} groups")}"),
                new("Size", DisplayText.Size(selected.Sum(file => file.Size))),
                new("Evidence", confidence),
                permanent
                    ? new("Method", "Permanent deletion")
                    : new("Method", "Recovery, same-volume move", recoveryFolders.Length == 1 ? recoveryFolders[0] : $"{RecoveryStore.DirectoryName} beside each file's folder ({recoveryFolders.Length} folders)")
            ],
            Warning = warnings.Count == 0 ? null : string.Join(Environment.NewLine, warnings),
            WarningTone = permanent ? DialogTone.Critical : DialogTone.Caution,
            Acknowledgement = acknowledgement,
            ListHeading = "Selected files",
            ListItems = new ProjectedList<VideoCandidate, DialogListItem>(selected, file => new DialogListItem(file.RelativePath, file.FullPath)),
            ListAutomationName = "All files selected for removal"
        };
    }

    internal async Task RemoveSelectedAsync()
    {
        if (!CanAct || Workspace.Context is null) return;
        var selected = Workspace.SelectedFiles();
        if (selected.Count == 0) return;
        var permanent = PermanentDeletion;
        if (!await _main.ShowDialogAsync(CreateRemovalConfirmation(selected))) return;
        if (!Workspace.TryStartRemoval(out var logError))
        {
            await _main.ShowMessageAsync("Log unavailable", $"Removal was not started because the cleanup log cannot be written:\n\n{logError}");
            return;
        }
        if (!_main.TryBeginBusy(BusyOperation.Removal)) return;
        Status = "Removing selected files…";
        try
        {
            // Progress posts to this thread and can arrive after removal returns; stop applying
            // it before the final status is shown.
            var reporting = true;
            var progress = new Progress<string>(text => { if (reporting) Status = text; });
            RemovalOutcome outcome;
            try { outcome = await Workspace.RemoveAsync(selected, permanent, progress: progress); }
            finally { reporting = false; }
            Reload();
            Status = outcome.Status;
            _main.OnResultsChanged();
            if (!Workspace.HasResults) _main.Navigate(WorkspacePage.Scan);
            _main.ActivityPage.MarkRecoveryStale();
            _ = _main.ShowMessageAsync(outcome.Successful ? "Removal complete" : "Removal needs attention", outcome.Message);
        }
        catch (Exception ex)
        {
            Workspace.Clear();
            Reload();
            _main.OnResultsChanged();
            _main.Scan.SetStatus("Results cleared. Choose a folder or adjust the rules for another scan.");
            _main.Activity.Add("Removal interrupted", $"Rescan before continuing. {ex.Message}", false);
            _main.Navigate(WorkspacePage.Scan);
            _ = _main.ShowMessageAsync("Removal interrupted", $"Removal was interrupted. Some files may already have been removed. Rescan before continuing.\n\n{ex.Message}");
        }
        finally { _main.EndBusy(); }
    }
}
