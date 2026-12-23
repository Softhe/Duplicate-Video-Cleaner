using System.Windows.Input;
using System.Windows.Media;
using DuplicateVideoCleaner.Mvvm;

namespace DuplicateVideoCleaner.ViewModels;

// One duplicate group in the Review list. File rows are created when the group is first shown and
// may be released again when the group has not been shown for a while (see ReviewViewModel).
internal sealed class GroupItemViewModel : ObservableObject
{
    private readonly ReviewViewModel _review;
    private readonly ReviewWorkspace _workspace;
    private IReadOnlyList<FileItemViewModel>? _files;

    internal GroupItemViewModel(ReviewViewModel review, ReviewWorkspace workspace, DuplicateGroup group)
    {
        _review = review;
        _workspace = workspace;
        Group = group;
        var reviewed = group.Files.Select(file => workspace.Reviewed[file.FullPath]).ToArray();
        Confidence = ConfidenceEvaluator.ForSuggestedRemovals(reviewed);
        ConfidenceBreakdown = string.Join(" · ", reviewed.Where(video => video.SuggestRemoval).GroupBy(video => video.Confidence)
            .OrderBy(level => level.Key).Select(level => $"{level.Count()} {DisplayText.Confidence(level.Key)}"));
        var first = group.Files.Min(file => file.Timestamp);
        var last = group.Files.Max(file => file.Timestamp);
        Title = $"Group {group.Number} · {DisplayText.ShortDateTime(first)}";
        RangeText = first.Date == last.Date
            ? $"{DisplayText.LongDate(first)} · {DisplayText.Time(first)} – {DisplayText.Time(last)} · {DisplayText.Files(group.Files.Count)}"
            : $"{DisplayText.LongDate(first)} {DisplayText.Time(first)} – {DisplayText.LongDate(last)} {DisplayText.Time(last)} · {DisplayText.Files(group.Files.Count)}";
        HasProtected = group.Files.Any(file => file.IsProtected);
        var threshold = workspace.Context?.ThresholdSeconds ?? int.MaxValue;
        var span = last - first;
        ExceedsWindow = span.TotalSeconds > threshold;
        if (ExceedsWindow)
            SpanWarning = $"Spans {DisplayText.Gap(span)}, longer than the {threshold} s window: " + (HasProtected
                ? "files with the same size as a protected clip joined it."
                : "neighbouring recordings linked these files. Check that they are copies of one recording.");
        SearchText = string.Join("\n", group.Files.Select(file => file.RelativePath).Prepend(Title).Append(DisplayText.LongDate(first)));
        SelectSuggestedCommand = new RelayCommand(() => SetSelection(true), () => !_review.IsBusy);
        ClearCommand = new RelayCommand(() => SetSelection(false), () => !_review.IsBusy);
    }

    internal DuplicateGroup Group { get; }
    public int Number => Group.Number;
    public string Title { get; }
    public string RangeText { get; }
    public bool HasProtected { get; }
    public DuplicateConfidence? Confidence { get; }
    public bool ExceedsWindow { get; }
    public string? SpanWarning { get; }
    public ICommand SelectSuggestedCommand { get; }
    public ICommand ClearCommand { get; }
    internal string SearchText { get; }

    // Chip tag (Identical | High | Medium | Unknown | Low | None) and text.
    public string ConfidenceKey => Confidence?.ToString() ?? "None";
    public string ConfidenceText => Confidence is { } level ? DisplayText.ConfidenceLabel(level) : "No removal suggested";
    public string ConfidenceTitle => Confidence is { } level ? DisplayText.ConfidenceTitle(level) : "No removal suggested";
    // Suggested removals per confidence, strongest first, e.g. "2 identical · 1 not compared".
    public string ConfidenceBreakdown { get; }

    public string ConfidenceExplanation => Confidence switch
    {
        DuplicateConfidence.Identical => "every suggested removal has byte-identical content",
        DuplicateConfidence.High => "duration, resolution and exact size match; content not verified",
        DuplicateConfidence.Medium => "two of duration, resolution and size match for the weakest suggestion",
        DuplicateConfidence.Unknown => "metadata could not be read for at least one suggestion, so it was not compared",
        DuplicateConfidence.Low => "duration, resolution or size differ for at least one suggestion; it may be a different recording",
        _ => HasProtected ? "protected clips and unmatched files are kept" : "every file is kept"
    };

    public int SelectedCount => _workspace.GroupSelection(Group.Number).Count;
    public long SelectedBytes => _workspace.GroupSelection(Group.Number).Bytes;
    public bool AllSelected => SelectedCount == Group.Files.Count;
    public string SizeText => SelectedCount == 0 ? "—" : DisplayText.Size(SelectedBytes);
    public bool LeavesNoCopy => SelectedCount > 0 && _workspace.LeavesNoCopy(Group);
    public bool IsReviewed => _workspace.IsVisited(Group);
    public bool NeedsAttention => Confidence is DuplicateConfidence.Unknown or DuplicateConfidence.Low || ExceedsWindow || LeavesNoCopy ||
        Group.Files.Any(file => _workspace.Reviewed[file.FullPath].ContentUnproven);
    // A suggested keeper is ticked for removal.
    public bool KeeperSelected => Group.Files.Any(file => _workspace.Reviewed[file.FullPath].SuggestedKeep && _workspace.IsSelected(file.FullPath));

    public string SelectionText => AllSelected
        ? $"All {Group.Files.Count} files selected"
        : $"{DisplayText.Files(Group.Files.Count)} · {SelectedCount} selected";

    public string SelectionDetail => $"{SelectedCount} of {Group.Files.Count} selected · {(SelectedCount == 0 ? "nothing to remove" : DisplayText.Size(SelectedBytes))}";

    public string AutomationName =>
        $"Duplicate group {Group.Number}; {Group.Files.Count} files; {SelectedCount} selected; {ConfidenceTitle}; suggested keep {Group.SuggestedKeep.RelativePath}" +
        (IsReviewed ? "; reviewed" : string.Empty) + (LeavesNoCopy ? "; no copy will remain" : string.Empty) + (ExceedsWindow ? "; longer than the time window" : string.Empty);

    public IReadOnlyList<FileItemViewModel> Files => _files ??= BuildFiles();

    internal bool FilesBuilt => _files is not null;

    // The group is no longer shown: release its rows' images and pending thumbnail requests.
    internal void ReleaseThumbnails()
    {
        if (_files is null) return;
        foreach (var file in _files) file.ReleaseThumbnail();
    }

    // Drops the file rows; they are built again from the workspace when the group is next shown.
    // Selection lives in the workspace, so nothing is lost.
    internal void ReleaseFiles()
    {
        if (_files is null) return;
        ReleaseThumbnails();
        _files = null;
        Raise(nameof(Files));
    }

    // Thumbnails were turned on or off: rows ask again (or show the placeholder).
    internal void ReloadThumbnails()
    {
        if (_files is null) return;
        foreach (var file in _files) file.ReleaseThumbnail();
    }

    internal bool Matches(string query) => SearchText.Contains(query, StringComparison.CurrentCultureIgnoreCase);

    private IReadOnlyList<FileItemViewModel> BuildFiles() =>
        Group.Files.Select(file => new FileItemViewModel(this, _workspace, Group, _workspace.Reviewed[file.FullPath])).ToArray();

    // Only this group changed.
    private void SetSelection(bool suggested)
    {
        _workspace.SelectGroup(Group, suggested);
        Refresh(includeFiles: true);
        _review.OnTotalsChanged();
    }

    // One file toggled: its row raised its own change; only this group's totals and the page totals change.
    internal void OnFileSelectionChanged()
    {
        Refresh(includeFiles: false);
        _review.OnTotalsChanged();
    }

    internal void OnVisited() => Raise(nameof(IsReviewed), nameof(AutomationName));

    internal void Refresh(bool includeFiles = true)
    {
        Raise(nameof(SelectedCount), nameof(SelectedBytes), nameof(AllSelected), nameof(SizeText), nameof(SelectionText),
            nameof(SelectionDetail), nameof(AutomationName), nameof(LeavesNoCopy), nameof(NeedsAttention));
        if (!includeFiles || _files is null) return;
        foreach (var file in _files) file.Refresh();
    }

    internal bool IsBusy => _review.IsBusy;
    internal bool ShowThumbnails => _review.ShowThumbnails;
    internal ImageSource? RequestThumbnail(VideoCandidate file, TimeSpan? duration, Action<ImageSource> loaded) =>
        _review.ShowThumbnails ? _review.Thumbnails?.Request(file, duration, loaded) : null;
}

// Supplies video thumbnails. Request returns a cached image or null, and calls loaded later
// (on the UI thread) when a frame becomes available. Rows only ask when they are on screen.
internal interface IThumbnailProvider
{
    ImageSource? Request(VideoCandidate file, TimeSpan? duration, Action<ImageSource> loaded);
    void CancelPending();
    // Paused while a scan or removal runs; disabled when the user turns thumbnails off.
    bool Paused { get; set; }
    bool Enabled { get; set; }
}

// One attribute on a file row (resolution, duration, size) and how it compares with the keeper.
internal sealed record AttributeViewModel(string Text, bool? Matches, string AutomationText)
{
    public bool IsMatch => Matches == true;
    public bool IsDifferent => Matches == false;

    // WPF names each item container after its data object, so screen readers read this.
    public override string ToString() => AutomationText;
}

internal sealed class FileItemViewModel : ObservableObject
{
    private readonly GroupItemViewModel _group;
    private readonly ReviewWorkspace _workspace;
    private ImageSource? _thumbnail;

    internal FileItemViewModel(GroupItemViewModel group, ReviewWorkspace workspace, DuplicateGroup duplicateGroup, ReviewedVideo reviewed)
    {
        _group = group;
        _workspace = workspace;
        Reviewed = reviewed;
        var file = reviewed.Candidate;
        var reference = reviewed.ComparisonReference ?? duplicateGroup.SuggestedKeep;
        var referenceVideo = workspace.Reviewed[reference.FullPath];
        IsReference = ReferenceEquals(file, reference) || string.Equals(file.FullPath, reference.FullPath, StringComparison.OrdinalIgnoreCase);
        // The suggestion, fixed for the scan. The badge shows the current action instead.
        Role = file.IsProtected ? "Protected" : reviewed.SuggestRemoval ? "Remove" : "Keep";
        RoleText = Role.ToUpperInvariant();
        if (IsReference)
            RoleNote = reviewed.SuggestedKeep ? $"{DuplicateScanner.KeeperRule(workspace.Context?.KeepMode ?? KeepMode.Oldest)} in group · reference" : "reference";
        else
        {
            var offset = file.Timestamp - reference.Timestamp;
            var relation = string.Equals(reference.FullPath, duplicateGroup.SuggestedKeep.FullPath, StringComparison.OrdinalIgnoreCase) ? "keeper" : "its match";
            RoleNote = offset >= TimeSpan.Zero ? $"{DisplayText.Gap(offset)} after {relation}" : $"{DisplayText.Gap(offset.Duration())} before {relation}";
        }
        Name = Path.GetFileName(file.RelativePath);
        Folder = DisplayText.Folder(file.RelativePath);
        TimeText = (file.Timestamp.Date == reference.Timestamp.Date ? DisplayText.Time(file.Timestamp) : $"{DisplayText.ShortDate(file.Timestamp)} {DisplayText.Time(file.Timestamp)}") +
            $" · {DisplayText.TimestampSource(file.TimestampSource)}";
        Attributes = BuildAttributes(reviewed, file, referenceVideo, IsReference);
        DurationBadge = reviewed.Metadata.Duration is { } duration ? DisplayText.Duration(duration) : null;
        Note = file.IsProtected || reviewed.InProtectedGroup || reviewed.RequiresProtectedMatch ? reviewed.RetentionText : null;
        // How strongly this file matches the file it is compared with; the reference has none.
        if (!IsReference && !file.IsProtected)
        {
            EvidenceKey = reviewed.Confidence.ToString();
            EvidenceLabel = reviewed.ContentLabel ?? DisplayText.ConfidenceLabel(reviewed.Confidence);
            EvidenceText = reviewed.EvidenceText;
        }
        AutomationName = $"Group {duplicateGroup.Number}, select {file.RelativePath} for removal";
    }

    internal ReviewedVideo Reviewed { get; }
    internal VideoCandidate Candidate => Reviewed.Candidate;
    public bool IsReference { get; }
    // The scan's suggestion: Keep | Remove | Protected.
    public string Role { get; }
    public string RoleText { get; }
    public string RoleNote { get; }
    public string Name { get; }
    public string Folder { get; }
    public string RelativePath => Candidate.RelativePath;
    public string TimeText { get; }
    public IReadOnlyList<AttributeViewModel> Attributes { get; }
    public string? DurationBadge { get; }
    public string? Note { get; }
    public bool HasNote => Note is not null;
    public string? EvidenceKey { get; }
    public string? EvidenceLabel { get; }
    public string? EvidenceText { get; }
    public bool HasEvidence => EvidenceText is not null;
    public string AutomationName { get; }
    public bool CanSelect => Reviewed.CanRemove;
    public bool CannotSelect => !CanSelect;
    public string CannotSelectText => Candidate.IsProtected ? "Protected" : Reviewed.ContentLabel ?? "Kept: no match";

    // What happens to the file when the user confirms: Keep | Remove | Protected.
    public string ActionKey => Candidate.IsProtected ? "Protected" : IsSelected ? "Remove" : "Keep";
    public string ActionText => ActionKey.ToUpperInvariant();
    public string ActionGlyph => ActionKey switch { "Protected" => "\uE72E", "Remove" => "\uE711", _ => "\uE73E" };

    // The current action differs from the suggestion.
    public bool IsOverride => !Candidate.IsProtected && CanSelect && IsSelected != Reviewed.SuggestRemoval;
    // Removing the suggested keeper is the risky override, so it is stated as a warning.
    public bool IsKeeperOverride => IsOverride && IsSelected;
    public string? OverrideText => !IsOverride ? null : IsSelected
        ? "You selected the suggested keeper for removal"
        : "Suggested for removal · you're keeping it";

    public bool IsSelected
    {
        get => _workspace.IsSelected(Candidate.FullPath);
        set
        {
            if (_group.IsBusy || value == IsSelected) return;
            if (!_workspace.SetSelected(Candidate, value)) { Raise(); return; }
            Refresh();
            _group.OnFileSelectionChanged();
        }
    }

    private bool _thumbnailRequested;
    private int _thumbnailGeneration;

    // Requested when a row is shown. Rows of groups that are not shown hold no image (see
    // ReleaseThumbnail), so only the provider's bounded cache keeps frames alive.
    public ImageSource? Thumbnail
    {
        get
        {
            if (_thumbnail is null && !_thumbnailRequested && _group.ShowThumbnails)
            {
                _thumbnailRequested = true;
                var generation = _thumbnailGeneration;
                _thumbnail = _group.RequestThumbnail(Candidate, Reviewed.Metadata.Duration, image =>
                {
                    // A result that arrives after the row was released must not bring the image back.
                    if (generation == _thumbnailGeneration) Thumbnail = image;
                });
            }
            return _thumbnail;
        }
        private set { if (Set(ref _thumbnail, value)) Raise(nameof(HasThumbnail)); }
    }
    public bool HasThumbnail => _thumbnail is not null;

    // Drops the image and any outstanding request; the next time the row is shown it asks again,
    // which also retries requests cancelled when the user moved to another group.
    internal void ReleaseThumbnail()
    {
        _thumbnailGeneration++;
        _thumbnailRequested = false;
        if (_thumbnail is null) Raise(nameof(Thumbnail));
        else Thumbnail = null;
    }

    public string Details =>
        $"{Candidate.RelativePath}\n{Candidate.Timestamp:yyyy-MM-dd HH:mm:ss} · {Candidate.TimestampSource}\n" +
        $"Duration {Reviewed.Metadata.DurationText} · Resolution {Reviewed.Metadata.ResolutionText} · {Candidate.Size:N0} bytes\n{Reviewed.RetentionText}" +
        (EvidenceText is null ? string.Empty : $"\n{EvidenceText}");

    internal void Refresh() => Raise(nameof(IsSelected), nameof(ActionKey), nameof(ActionText), nameof(ActionGlyph),
        nameof(IsOverride), nameof(IsKeeperOverride), nameof(OverrideText));

    private static IReadOnlyList<AttributeViewModel> BuildAttributes(ReviewedVideo video, VideoCandidate file, ReviewedVideo reference, bool isReference)
    {
        var metadata = video.Metadata;
        var other = reference.Metadata;
        bool? Compare(bool available, bool equal) => isReference || !available ? null : equal;

        var resolutionKnown = metadata.Width is not null && metadata.Height is not null && other.Width is not null && other.Height is not null;
        var resolution = new AttributeViewModel(
            metadata.Width is null ? "resolution unavailable" : metadata.ResolutionText,
            Compare(resolutionKnown, metadata.Width == other.Width && metadata.Height == other.Height),
            $"Resolution {metadata.ResolutionText}");

        var durationKnown = metadata.Duration is not null && other.Duration is not null;
        var duration = new AttributeViewModel(
            metadata.Duration is { } value ? DisplayText.Duration(value) : "duration unavailable",
            Compare(durationKnown, durationKnown && ConfidenceEvaluator.NormalizeMilliseconds(metadata.Duration!.Value) == ConfidenceEvaluator.NormalizeMilliseconds(other.Duration!.Value)),
            $"Duration {metadata.DurationText}");

        var sameSize = file.Size == reference.Candidate.Size;
        var size = new AttributeViewModel(
            isReference ? DisplayText.Size(file.Size) : $"{DisplayText.Size(file.Size)} {(sameSize ? "exact size" : "different size")}",
            isReference ? null : sameSize,
            $"Size {file.Size} bytes{(isReference ? string.Empty : sameSize ? ", exact match" : ", different")}");
        return [resolution, duration, size];
    }
}
