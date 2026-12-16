namespace DuplicateVideoCleaner;

// A completed review's indexed selection state. Toggling one file never scans the library:
// totals per group, per confidence and the number of groups with a selection are kept up to
// date incrementally, and "no copy remains" is rechecked only for groups whose selection changed.
internal sealed class ReviewSession
{
    private readonly Dictionary<string, VideoCandidate> _files;
    private readonly HashSet<string> _selection;
    private readonly Dictionary<string, int> _groupForPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, DuplicateGroup> _groupsByNumber = new();
    private readonly Dictionary<int, (int Count, long Bytes)> _groupTotals = new();
    private readonly int[] _confidenceCounts = new int[Enum.GetValues<DuplicateConfidence>().Length];
    private readonly HashSet<int> _withoutSurvivors = new();
    private readonly HashSet<int> _dirtySurvivorChecks = new();
    internal IReadOnlyList<DuplicateGroup> Groups { get; }
    internal ScanContext? Context { get; }
    internal IReadOnlyDictionary<string, ReviewedVideo> Reviewed { get; }
    internal int FileCount => _files.Count;
    internal int SelectedCount => _selection.Count;
    internal long SelectedBytes { get; private set; }
    internal int GroupsWithSelection { get; private set; }

    internal ReviewSession(IReadOnlyList<DuplicateGroup> groups, HashSet<string> selection, ScanContext? context, IReadOnlyDictionary<string, ReviewedVideo> reviewed)
    {
        Groups = groups;
        Context = context;
        Reviewed = reviewed;
        _selection = selection;
        _files = groups.SelectMany(group => group.Files).ToDictionary(file => file.FullPath, StringComparer.OrdinalIgnoreCase);
        _selection.IntersectWith(_files.Keys);
        _selection.RemoveWhere(path => _files[path].IsProtected ||
            reviewed.TryGetValue(path, out var video) && !video.CanRemove);
        SelectedBytes = _selection.Sum(path => _files[path].Size);
        foreach (var group in groups)
        {
            var count = 0; long bytes = 0;
            foreach (var file in group.Files)
            {
                _groupForPath.Add(file.FullPath, group.Number);
                if (!_selection.Contains(file.FullPath)) continue;
                count++;
                bytes += file.Size;
                CountConfidence(file.FullPath, 1);
            }
            _groupsByNumber.Add(group.Number, group);
            _groupTotals.Add(group.Number, (count, bytes));
            if (count > 0)
            {
                GroupsWithSelection++;
                _dirtySurvivorChecks.Add(group.Number);
            }
        }
    }

    // True when the selection changed.
    internal bool SetSelected(VideoCandidate file, bool selected)
    {
        if (!_files.TryGetValue(file.FullPath, out var canonical)) return false;
        if (selected && (canonical.IsProtected || Reviewed.TryGetValue(file.FullPath, out var video) && !video.CanRemove)) return false;
        if (!(selected ? _selection.Add(file.FullPath) : _selection.Remove(file.FullPath))) return false;
        var delta = selected ? canonical.Size : -canonical.Size;
        SelectedBytes += delta;
        var number = _groupForPath[file.FullPath];
        var totals = _groupTotals[number];
        var count = totals.Count + (selected ? 1 : -1);
        _groupTotals[number] = (count, totals.Bytes + delta);
        if (selected && count == 1) GroupsWithSelection++;
        else if (!selected && count == 0) GroupsWithSelection--;
        CountConfidence(file.FullPath, selected ? 1 : -1);
        _dirtySurvivorChecks.Add(number);
        return true;
    }

    private void CountConfidence(string path, int delta)
    {
        if (Reviewed.TryGetValue(path, out var video)) _confidenceCounts[(int)video.Confidence] += delta;
    }

    internal (int Count, long Bytes) GroupSelection(int number) => _groupTotals[number];

    // Selected files per confidence level, strongest first.
    internal IReadOnlyList<(DuplicateConfidence Confidence, int Count)> SelectedByConfidence() =>
        Enum.GetValues<DuplicateConfidence>().Select(level => (level, _confidenceCounts[(int)level])).Where(entry => entry.Item2 > 0).ToArray();

    internal int GroupNumberOf(string path) => _groupForPath.TryGetValue(path, out var number) ? number : 0;

    internal ReviewSession Reconcile(RemovalResult result)
    {
        var context = Context ?? throw new InvalidOperationException("No completed scan is available.");
        var rebuilt = new List<DuplicateGroup>();
        var reviewed = new Dictionary<string, ReviewedVideo>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in Groups)
        {
            var remaining = group.Files.Where(file => !result.RemovedPaths.Contains(file.FullPath)).ToArray();
            if (remaining.Length < 2 || remaining.All(file => file.IsProtected)) continue;
            var keep = remaining.Contains(group.SuggestedKeep) ? group.SuggestedKeep :
                DuplicateScanner.ChooseKeeper(remaining, context.KeepMode, file => Reviewed[file.FullPath].Metadata);
            var reference = Reviewed[keep.FullPath].Metadata;
            foreach (var file in remaining)
            {
                var video = Reviewed[file.FullPath];
                reviewed.Add(file.FullPath, video with
                {
                    SuggestedKeep = ReferenceEquals(file, keep),
                    Confidence = ConfidenceEvaluator.Assess(video, keep, reference)
                });
            }
            var rebuiltGroup = new DuplicateGroup(rebuilt.Count + 1, remaining, keep);
            RenamedFilePolicy.Apply(rebuiltGroup, reviewed, context.KeepMode);
            // A content result against a file that is no longer the reference does not carry over.
            foreach (var file in remaining)
            {
                var video = reviewed[file.FullPath];
                var compareWith = ContentChecks.ReferenceOf(video, rebuiltGroup);
                var rebased = ConfidenceEvaluator.Rebase(video, compareWith, context.VerifyContent);
                if (!ReferenceEquals(rebased, video))
                    reviewed[file.FullPath] = rebased with { Confidence = ConfidenceEvaluator.Assess(rebased, compareWith, reviewed[compareWith.FullPath].Metadata) };
            }
            rebuilt.Add(rebuiltGroup);
        }
        return new ReviewSession(rebuilt, _selection, context, reviewed);
    }

    internal DryRunContext CreateDryRun()
    {
        var context = Context ?? throw new InvalidOperationException("Complete a scan before exporting results.");
        return context.CreateDryRun(Groups.SelectMany(group => group.Files.Select(file =>
            new DryRunRow(group.Number, Reviewed[file.FullPath], _selection.Contains(file.FullPath)))).ToArray());
    }

    // Groups where removal would leave no copy: every file is selected, or, in a group with
    // protected clips, every original of one time window is selected. An unrelated
    // protected clip that remains must not hide the warning.
    internal int GroupsWithoutSurvivors()
    {
        foreach (var number in _dirtySurvivorChecks)
        {
            if (LeavesNoCopy(_groupsByNumber[number])) _withoutSurvivors.Add(number);
            else _withoutSurvivors.Remove(number);
        }
        _dirtySurvivorChecks.Clear();
        return _withoutSurvivors.Count;
    }

    internal bool LeavesNoCopy(int number)
    {
        GroupsWithoutSurvivors();
        return _withoutSurvivors.Contains(number);
    }

    private bool LeavesNoCopy(DuplicateGroup group)
    {
        if (_groupTotals[group.Number].Count == 0) return false;
        if (_groupTotals[group.Number].Count == group.Files.Count) return true;
        return group.Files.Where(file => Reviewed.TryGetValue(file.FullPath, out var video) && video.OriginalKeeper is not null)
            .GroupBy(file => Reviewed[file.FullPath].OriginalKeeper!.FullPath, StringComparer.OrdinalIgnoreCase)
            .Any(window => window.All(file => _selection.Contains(file.FullPath)));
    }

    // Group order, so confirmation, removal and audit log follow what Review shows.
    internal List<VideoCandidate> SelectedFiles() =>
        Groups.SelectMany(group => group.Files).Where(file => _selection.Contains(file.FullPath)).ToList();

    // For each file to remove, the files that must still be there when it goes:
    //  - a protected match, for originals that may only go as a copy of a protected clip;
    //  - the unselected originals of its time window, in a group with protected clips;
    //  - otherwise any unselected file of its group, its comparison reference first.
    // When nothing in the group is left unselected the user chose to remove every copy (the
    // confirmation says so) and the removal does not depend on another file.
    internal IReadOnlyList<RemovalPlanEntry> PlanRemoval(IReadOnlyList<VideoCandidate> files)
    {
        var removing = new HashSet<string>(files.Select(file => file.FullPath), StringComparer.OrdinalIgnoreCase);
        // Remaining files per group (key: number) or per protected-group time window (key: number and keeper).
        var remaining = new Dictionary<(int Number, string? Window), VideoCandidate[]>();
        var plan = new List<RemovalPlanEntry>(files.Count);
        foreach (var file in files)
        {
            if (!Reviewed.TryGetValue(file.FullPath, out var video) || !_groupForPath.TryGetValue(file.FullPath, out var number))
            {
                plan.Add(new RemovalPlanEntry(file));
                continue;
            }
            if (video.RequiresProtectedMatch)
            {
                plan.Add(new RemovalPlanEntry(file, (video.ProtectedMatches ?? []).Where(match => match.IsProtected).ToArray(), ProtectedSurvivor: true,
                    RequireIdentical: video.Content == ContentVerification.Identical));
                continue;
            }
            var group = _groupsByNumber[number];
            var window = video.OriginalKeeper?.FullPath;
            if (!remaining.TryGetValue((number, window), out var survivors))
            {
                survivors = group.Files.Where(other => !_selection.Contains(other.FullPath) && !removing.Contains(other.FullPath) &&
                    (window is null || Reviewed.TryGetValue(other.FullPath, out var otherVideo) &&
                        string.Equals(otherVideo.OriginalKeeper?.FullPath, window, StringComparison.OrdinalIgnoreCase))).ToArray();
                remaining[(number, window)] = survivors;
            }
            if (survivors.Length == 0)
            {
                plan.Add(new RemovalPlanEntry(file));
                continue;
            }
            // Try the file it was compared with first.
            var reference = (video.ComparisonReference ?? group.SuggestedKeep).FullPath;
            var first = Array.FindIndex(survivors, other => string.Equals(other.FullPath, reference, StringComparison.OrdinalIgnoreCase));
            plan.Add(new RemovalPlanEntry(file, first <= 0 ? survivors : [survivors[first], .. survivors.Where((_, index) => index != first)],
                RequireIdentical: video.Content == ContentVerification.Identical));
        }
        return plan;
    }
}
