namespace DuplicateVideoCleaner;

internal sealed record RemovalOutcome(RemovalResult Result, bool Successful, string Status, string Message);

// The current review: scan context, groups, metadata and selection, plus the operations a view
// performs on them. Views own presentation only (dialogs, navigation, rendering).
internal sealed class ReviewWorkspace(ActivityLog activity)
{
    internal const int MaxUndoSteps = 100;
    private readonly HashSet<string> _selected = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ReviewedVideo> _reviewed = new(StringComparer.OrdinalIgnoreCase);
    // Files of groups the user has opened, so "reviewed" survives regrouping after a removal.
    private readonly HashSet<string> _visited = new(StringComparer.OrdinalIgnoreCase);
    // Each step is the files whose selection one action changed, with their new state.
    private readonly LinkedList<(VideoCandidate File, bool Selected)[]> _undo = new();
    private readonly Stack<(VideoCandidate File, bool Selected)[]> _redo = new();
    private ReviewSession? _session;

    internal ActivityLog Activity => activity;
    internal IReadOnlyList<DuplicateGroup> Groups { get; private set; } = [];
    internal ScanContext? Context { get; private set; }
    internal IReadOnlyDictionary<string, ReviewedVideo> Reviewed => _reviewed;
    internal bool HasResults => Groups.Count > 0;

    // Rebuilt whenever the group list is replaced; the session indexes selection per group.
    internal ReviewSession Session => _session is not null && ReferenceEquals(_session.Groups, Groups)
        ? _session : _session = new ReviewSession(Groups, _selected, Context, _reviewed);

    internal int FileCount => Session.FileCount;
    internal int SelectedCount => Session.SelectedCount;
    internal long SelectedBytes => Session.SelectedBytes;
    internal int GroupsWithSelection => Session.GroupsWithSelection;
    internal AutoSelection Policy => Context?.AutoSelection ?? AutoSelection.Conservative;
    internal bool CanUndo => _undo.Count > 0;
    internal bool CanRedo => _redo.Count > 0;

    // The cleanup log follows the scanned folder; before a scan, the folder the user chose.
    internal string LogPath(string chosenFolder) => Context?.LogPath ?? CleanupLog.PathFor(chosenFolder.Trim());

    // A scan is starting: drop the previous review but keep its context for the scan's log.
    internal void Begin(ScanContext context)
    {
        Clear();
        Context = context;
    }

    internal void Load(ScanOutcome outcome) =>
        Load(outcome.Context, outcome.Groups, outcome.Reviewed, outcome.SuggestedSelection);

    internal void Load(ScanContext context, IReadOnlyList<DuplicateGroup> groups,
        IReadOnlyDictionary<string, ReviewedVideo> reviewed, IEnumerable<string> selected)
    {
        Clear();
        Context = context;
        Groups = groups;
        foreach (var (path, video) in reviewed) _reviewed[path] = video;
        _selected.UnionWith(selected);
        CountRetryableChecks();
    }

    internal void Clear()
    {
        Groups = [];
        Context = null;
        _reviewed.Clear();
        _retryableChecks = 0;
        _selected.Clear();
        _visited.Clear();
        _undo.Clear();
        _redo.Clear();
        _session = null;
    }

    internal bool IsSelected(string path) => _selected.Contains(path);
    internal (int Count, long Bytes) GroupSelection(int number) => Session.GroupSelection(number);

    // True when the selection changed.
    internal bool SetSelected(VideoCandidate file, bool selected)
    {
        if (!Session.SetSelected(file, selected)) return false;
        Record([(file, selected)]);
        return true;
    }

    // Ticks the suggestions the scan's automatic-selection policy accepts; clears the rest.
    internal void SelectSuggested() =>
        Change(Groups.SelectMany(group => group.Files), file => _reviewed[file.FullPath].AutoSelect(Policy));

    internal void SelectAll(bool selected) => Change(Groups.SelectMany(group => group.Files), _ => selected);

    // Suggested = every suggested removal of this group, whatever its confidence (the user is
    // looking at the group); otherwise clear the group.
    internal void SelectGroup(DuplicateGroup group, bool suggested) =>
        Change(group.Files, file => suggested && _reviewed[file.FullPath].SuggestRemoval);

    private void Change(IEnumerable<VideoCandidate> files, Func<VideoCandidate, bool> selected)
    {
        var changes = new List<(VideoCandidate, bool)>();
        foreach (var file in files)
        {
            var value = selected(file);
            if (Session.SetSelected(file, value)) changes.Add((file, value));
        }
        Record(changes.ToArray());
    }

    private void Record((VideoCandidate File, bool Selected)[] changes)
    {
        if (changes.Length == 0) return;
        _undo.AddLast(changes);
        if (_undo.Count > MaxUndoSteps) _undo.RemoveFirst();
        _redo.Clear();
    }

    // Undo and redo replay one recorded action. Returns false when there is nothing to replay.
    internal bool Undo()
    {
        if (_undo.Last is not { } last) return false;
        _undo.RemoveLast();
        foreach (var (file, selected) in last.Value) Session.SetSelected(file, !selected);
        _redo.Push(last.Value);
        return true;
    }

    internal bool Redo()
    {
        if (!_redo.TryPop(out var step)) return false;
        foreach (var (file, selected) in step) Session.SetSelected(file, selected);
        _undo.AddLast(step);
        return true;
    }

    internal void MarkVisited(DuplicateGroup group)
    {
        foreach (var file in group.Files) _visited.Add(file.FullPath);
    }

    internal bool IsVisited(DuplicateGroup group) => group.Files.All(file => _visited.Contains(file.FullPath));

    internal List<VideoCandidate> SelectedFiles() => Session.SelectedFiles();
    internal int GroupsWithoutSurvivors() => Session.GroupsWithoutSurvivors();
    internal bool LeavesNoCopy(DuplicateGroup group) => Session.LeavesNoCopy(group.Number);
    internal IReadOnlyList<(DuplicateConfidence Confidence, int Count)> SelectedByConfidence() => Session.SelectedByConfidence();
    internal DryRunContext CreateDryRun() => Session.CreateDryRun();

    // Drops removed files and regroups; selection of the remaining files is kept. Undo history
    // refers to removed files, so it is cleared.
    internal void Reconcile(RemovalResult result)
    {
        var session = Session.Reconcile(result);
        Groups = session.Groups;
        _reviewed.Clear();
        foreach (var (path, video) in session.Reviewed) _reviewed.Add(path, video);
        _session = session;
        CountRetryableChecks();
        _undo.Clear();
        _redo.Clear();
    }

    // Files whose metadata read failed or timed out, or whose requested content check failed or
    // has not run against the current keeper. "Retry checks" works on these.
    // Counted when results change, not on each selection change (WPF re-queries commands then).
    internal int RetryableChecks => _retryableChecks;
    private int _retryableChecks;

    private void CountRetryableChecks() => _retryableChecks = _reviewed.Values.Count(video =>
        video.Metadata.Status is MetadataProbeStatus.Failed or MetadataProbeStatus.TimedOut ||
        video.Content is ContentVerification.Pending or ContentVerification.Failed);

    // Reads failed metadata again and repeats failed or pending content checks, without a new
    // scan. Groups whose metadata changed are assessed again from scratch (keepers stay); the
    // selection is never changed, except that files which can no longer be removed drop out.
    // Returns the status line.
    internal async Task<string> RetryChecksAsync(MetadataProbe probe, Action<string>? status, CancellationToken cancellationToken)
    {
        var context = Context ?? throw new InvalidOperationException("No completed scan is available.");
        var failed = Groups.SelectMany(group => group.Files)
            .Where(file => _reviewed[file.FullPath].Metadata.Status is MetadataProbeStatus.Failed or MetadataProbeStatus.TimedOut).ToArray();
        var recovered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ContentCheckSummary? content = null;
        IReadOnlyList<DuplicateGroup> changed = [];
        try
        {
        if (failed.Length > 0 && probe.IsAvailable)
        {
            status?.Invoke($"Reading metadata again for {failed.Length} file(s)…");
            var results = await probe.ProbeManyAsync(failed, cancellationToken);
            foreach (var file in failed)
                if (results.TryGetValue(file.FullPath, out var metadata) && metadata.Status == MetadataProbeStatus.Available) recovered.Add(file.FullPath);
            var lookup = _reviewed.ToDictionary(entry => entry.Key, entry => results.TryGetValue(entry.Key, out var fresh) && recovered.Contains(entry.Key) ? fresh : entry.Value.Metadata, StringComparer.OrdinalIgnoreCase);
            changed = Groups.Where(group => group.Files.Any(file => recovered.Contains(file.FullPath))).ToArray();
            foreach (var group in changed) ScanWorkflow.AssessGroup(group, lookup, _reviewed, context.KeepMode);
            if (context.VerifyContent && changed.Count > 0) content = await ContentChecks.VerifyAsync(changed, _reviewed, status, cancellationToken);
        }
        if (context.VerifyContent)
        {
            // Groups assessed again above were compared in full already.
            var retried = await ContentChecks.VerifyAsync(Groups.Except(changed).ToArray(), _reviewed, status, cancellationToken, retryOnly: true);
            content = content is null ? retried : content.Add(retried);
        }
        }
        finally
        {
            // Results that finished before a cancellation are kept, so the session must match them.
            _session = new ReviewSession(Groups, _selected, Context, _reviewed);
            CountRetryableChecks();
        }
        var stillFailing = _reviewed.Values.Count(video => video.Metadata.Status is MetadataProbeStatus.Failed or MetadataProbeStatus.TimedOut);
        var result = $"Retried checks: metadata read for {recovered.Count} of {failed.Length} file(s)";
        if (content is not null) result += $"; content compared for {content.Compared} file(s): {content.Identical} identical, {content.Different} different, {content.Failed} failed, {content.Changed} changed";
        result += stillFailing > 0 ? $". {stillFailing} file(s) still have no metadata." : ".";
        if (recovered.Count > 0 || content is { Identical: > 0 }) result += " Selections were not changed; use Suggested to tick newly proven copies.";
        activity.Add("Checks retried", result, stillFailing == 0 && content is null or { Failed: 0, Changed: 0 });
        return result;
    }

    // False (with an activity entry) when the audit log cannot be written; removal must not start.
    internal bool TryStartRemoval(out string error)
    {
        if (Context is null) { error = "No completed scan is available."; return false; }
        if (CleanupLog.TryStartRemovalSession(Context.LogPath, out error)) return true;
        activity.Add("Removal blocked", "The cleanup log could not be written.", false);
        return false;
    }

    // Removes the given files (normally SelectedFiles()) and reconciles the review. Each file is
    // removed only while a copy it depends on still matches the scan (see ReviewSession.PlanRemoval).
    // Exceptions propagate: the caller must clear the review and ask for a rescan.
    internal async Task<RemovalOutcome> RemoveAsync(IReadOnlyList<VideoCandidate> files, bool permanent,
        Func<IReadOnlyList<RemovalPlanEntry>, bool, string, Task<RemovalResult>>? remove = null, IProgress<string>? progress = null)
    {
        var context = Context ?? throw new InvalidOperationException("No completed scan is available.");
        var plan = Session.PlanRemoval(files);
        var result = await (remove is null
            ? FileRemovalService.RemovePlannedAsync(plan, permanent, context.LogPath, progress)
            : remove(plan, permanent, context.LogPath));
        Reconcile(result);
        var successful = result.Failures.Count == 0 && result.AuditError is null;
        activity.Add(successful ? "Removal complete" : "Removal partially complete", $"Removed {result.RemovedPaths.Count}; failed {result.Failures.Count}. {result.AuditError}", successful);
        var status = $"Removed {result.RemovedPaths.Count} file(s); {result.Failures.Count} failed.";
        var message = successful
            ? $"Successfully removed {result.RemovedPaths.Count} file(s)."
            : $"Removed {result.RemovedPaths.Count} file(s); {result.Failures.Count} failed or skipped.\n{result.AuditError}\n" +
              string.Join(Environment.NewLine, result.Failures.Take(15).Select(failure => $"{failure.File.RelativePath}: {failure.Error}"));
        return new RemovalOutcome(result, successful, status, message);
    }

    // Returns the status line for the view. Failures are reported, not thrown.
    internal async Task<string> ExportDryRunAsync(string destination, CancellationToken cancellationToken,
        Func<string, DryRunContext, CancellationToken, ExportResult>? export = null)
    {
        var context = CreateDryRun();
        try
        {
            var result = await Task.Run(() => export is null
                ? DryRunExporter.Export(destination, context, cancellationToken: cancellationToken)
                : export(destination, context, cancellationToken));
            var completed = (result.CsvPath is null ? 0 : 1) + (result.TextPath is null ? 0 : 1);
            var errors = string.Join("; ", result.Errors);
            string title, status;
            if (cancellationToken.IsCancellationRequested)
            {
                title = "Export cancelled";
                status = completed == 0
                    ? "Export cancelled. No reports were written."
                    : $"Export cancelled. Completed reports: {completed}. Completed reports were retained in {destination}.";
            }
            else if (result.Errors.Count == 0 && completed == 2)
            {
                title = "Dry run exported";
                status = $"Dry run exported: {Path.GetFileName(result.CsvPath)} and {Path.GetFileName(result.TextPath)}";
            }
            else if (completed == 0)
            {
                title = "Export failed";
                status = $"Export failed. No reports were written. {errors}";
            }
            else
            {
                title = "Dry run partially exported";
                status = $"Dry run partially exported: {Path.GetFileName(result.CsvPath ?? result.TextPath)} was written. {errors}";
            }
            var success = title == "Dry run exported";
            activity.Add(title, success ? destination : errors.Length > 0 ? errors : destination, success);
            return status;
        }
        catch (Exception ex)
        {
            activity.Add("Export failed", ex.Message, false);
            return $"Export failed: {ex.Message}";
        }
    }
}
