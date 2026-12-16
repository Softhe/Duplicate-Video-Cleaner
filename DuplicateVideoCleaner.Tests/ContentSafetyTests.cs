using System.Runtime.InteropServices;
using DuplicateVideoCleaner;

// Content-verification states, retrying failed checks, keeper changes caught at removal time,
// hard links and interrupted Recovery moves.
internal static partial class SafetyRegressionTests
{
    private static IEnumerable<(string Name, Func<Task> Run)> ContentCases =>
    [
        ("unproven content is never auto-selected and a changed file cannot be removed", Sync(ContentStatePolicyMatrix)),
        ("a content check that cannot read a file is reported and can be retried", VerificationFailureAndRetry),
        ("a file changed before its retried check is blocked until a rescan", ChangedBeforeRetry),
        ("a file compared with a removed keeper is checked again against the new keeper", RebaseAfterKeeperRemoved),
        ("removal keeps a file whose verified keeper was rewritten with its times restored", KeeperRewrittenTimesRestored),
        ("a verified removal cannot fall back to unrelated footage", VerifiedFallback),
        ("a verified removal skips a different survivor and uses an identical one", VerifiedFallbackSkipsDifferent),
        ("a cancelled content pass leaves files pending, not unchecked", CancelledPassLeavesPending),
        ("a reused hash or hard link is rejected once the file changed", ShortcutsRevalidate),
        ("removal catches changes outside all three samples", () => UnsampledChange(false)),
        ("rescanning discards stale hashes after a timestamp-preserving edit", () => UnsampledChange(true)),
        ("removal keeps a file whose kept copy was moved or locked", KeeperMovedOrLocked),
        ("verified removal reports the file and comparison progress", VerifiedRemovalProgress),
        ("hard links are counted so their space is not promised", Sync(HardLinkCount)),
        ("dry run reports each content check", DryRunContentColumn),
        ("an interrupted restore or identity update leaves Recovery consistent", InterruptedRecovery),
    ];

    private static void ContentStatePolicyMatrix()
    {
        var file = new VideoCandidate("C:\\v\\a.mp4", "a.mp4", DateTime.Today, TimestampSource.FileName, 1);
        var metadata = new MediaMetadata(TimeSpan.FromSeconds(1), 640, 480, MetadataProbeStatus.Available);
        foreach (var policy in Enum.GetValues<AutoSelection>())
            foreach (var confidence in Enum.GetValues<DuplicateConfidence>())
            {
                ReviewedVideo Video(ContentVerification content) => new(file, metadata, confidence, false) { Content = content };
                foreach (var unproven in new[] { ContentVerification.Different, ContentVerification.Failed, ContentVerification.Pending, ContentVerification.Changed })
                {
                    False(Video(unproven).AutoSelect(policy), $"{unproven} content was auto-selected under {policy} at {confidence}.");
                    True(Video(unproven).ContentUnproven, $"{unproven} is not unproven.");
                }
                True(Video(ContentVerification.Identical).AutoSelect(policy), $"Identical content was not auto-selected under {policy} at {confidence}.");
                Equal(Video(ContentVerification.NotRequested).AutoSelect(policy), Video(ContentVerification.NotApplicable).AutoSelect(policy),
                    "A file that needed no content check must follow the metadata policy.");
            }
        var changed = new ReviewedVideo(file, metadata, DuplicateConfidence.High, false) { Content = ContentVerification.Changed };
        False(changed.CanRemove, "A file changed since the scan must not be removable.");
        Equal("Changed since scan", changed.ContentLabel);
        Equal("Verification failed", (changed with { Content = ContentVerification.Failed }).ContentLabel);
        True((changed with { Content = ContentVerification.Failed }).CanRemove, "A failed check leaves the decision to the user.");
    }

    private static async Task<(ReviewWorkspace Workspace, string Keeper, string Copy)> ScanVerifiedPair(string root, Func<string, IDisposable?>? duringScan = null)
    {
        var keeper = Write(root, "2026-08-02 10-00-00 first.mp4", 4096);
        var copy = Write(root, "2026-08-02 10-00-30 second.mp4", 4096);
        using var held = duringScan?.Invoke(copy);
        var workspace = await Scan(root, new ScanContext(root, 60, KeepMode.Oldest, false, AutoSelection: AutoSelection.TimestampBased, VerifyContent: true));
        return (workspace, keeper, copy);
    }

    private static IDisposable Lock(string path) => new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    // Lets the scan open the file but makes reading its bytes fail, as another program's
    // byte-range lock does.
    private static IDisposable LockBytes(string path)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        stream.Lock(0, stream.Length);
        return stream;
    }

    private static MetadataProbe NoProbe(string root) => new(Path.Combine(root, "missing-ffprobe.exe"));

    private static async Task VerificationFailureAndRetry() => await WithFolderAsync(async root =>
    {
        var (workspace, keeper, copy) = await ScanVerifiedPair(root, LockBytes);
        var video = workspace.Reviewed[copy];
        Equal(ContentVerification.Failed, video.Content);
        Equal(keeper, video.ContentComparedWith);
        False(workspace.IsSelected(copy), "A file whose check failed was ticked under the timestamp policy.");
        True(video.EvidenceText.Contains("verification failed", StringComparison.OrdinalIgnoreCase) && !video.EvidenceText.Contains(".."), video.EvidenceText);
        Equal(1, workspace.RetryableChecks);
        True(DryRunExporter.BuildText(workspace.CreateDryRun()).Contains("Failed 1"), "The dry run must count the failed check.");
        var status = await workspace.RetryChecksAsync(NoProbe(root), null, CancellationToken.None);
        Equal(ContentVerification.Identical, workspace.Reviewed[copy].Content);
        Equal(DuplicateConfidence.Identical, workspace.Reviewed[copy].Confidence);
        False(workspace.IsSelected(copy), "Retrying checks must not change the selection.");
        True(status.Contains("Suggested"), status);
        Equal(0, workspace.RetryableChecks);
        Equal("Checks retried", workspace.Activity.Entries[0].Title);
    });

    private static async Task ChangedBeforeRetry() => await WithFolderAsync(async root =>
    {
        var (workspace, _, copy) = await ScanVerifiedPair(root, LockBytes);
        Equal(ContentVerification.Failed, workspace.Reviewed[copy].Content);
        workspace.SetSelected(workspace.Groups[0].Files.Single(file => file.FullPath == copy), true);
        File.AppendAllText(copy, "grown after the scan");
        await workspace.RetryChecksAsync(NoProbe(root), null, CancellationToken.None);
        Equal(ContentVerification.Changed, workspace.Reviewed[copy].Content);
        False(workspace.Reviewed[copy].CanRemove, "A changed file stayed removable.");
        False(workspace.IsSelected(copy), "A changed file stayed selected.");
        Equal(0, workspace.RetryableChecks);
    });

    private static async Task RebaseAfterKeeperRemoved() => await WithFolderAsync(async root =>
    {
        var first = Write(root, "2026-08-02 10-00-00 a.mp4", 4096);
        var second = Write(root, "2026-08-02 10-00-10 b.mp4", 4096);
        var third = Write(root, "2026-08-02 10-00-20 c.mp4", 4096);
        var workspace = await Scan(root, new ScanContext(root, 60, KeepMode.Oldest, false, VerifyContent: true));
        Equal(first, workspace.Reviewed[third].ContentComparedWith);
        File.Delete(first);
        workspace.Reconcile(new RemovalResult(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { first }, []));
        var rebased = workspace.Reviewed[third];
        True(workspace.Reviewed[second].SuggestedKeep, "The next oldest file should be the keeper.");
        Equal(ContentVerification.Pending, rebased.Content);
        False(rebased.AutoSelect(AutoSelection.TimestampBased), "A file not yet compared with its new keeper must not be auto-selected.");
        await workspace.RetryChecksAsync(NoProbe(root), null, CancellationToken.None);
        Equal(ContentVerification.Identical, workspace.Reviewed[third].Content);
        Equal(second, workspace.Reviewed[third].ContentComparedWith);
    });

    private static async Task KeeperRewrittenTimesRestored() => await WithFolderAsync(async root =>
    {
        var (workspace, keeper, copy) = await ScanVerifiedPair(root);
        Equal(ContentVerification.Identical, workspace.Reviewed[copy].Content);
        True(workspace.IsSelected(copy), "A verified copy should be ticked.");
        var created = File.GetCreationTimeUtc(keeper);
        var written = File.GetLastWriteTimeUtc(keeper);
        using (var stream = new FileStream(keeper, FileMode.Open, FileAccess.Write, FileShare.None))
            stream.Write(Enumerable.Repeat((byte)9, 4096).ToArray());
        File.SetCreationTimeUtc(keeper, created);
        File.SetLastWriteTimeUtc(keeper, written);
        var outcome = await workspace.RemoveAsync(workspace.SelectedFiles(), permanent: true);
        True(File.Exists(copy), "The only copy with the original content was deleted.");
        Equal(0, outcome.Result.RemovedPaths.Count);
        True(outcome.Result.Failures.Single().Error.Contains("no longer has the same content"), outcome.Result.Failures.Single().Error);
    });

    private static async Task VerifiedFallback() => await WithFolderAsync(async root =>
    {
        Write(root, "2026-08-02 10-00-40 other.mp4", 4095);
        var (workspace, keeper, copy) = await ScanVerifiedPair(root);
        workspace.SelectAll(false);
        workspace.SetSelected(workspace.Reviewed[copy].Candidate, true);
        File.Move(keeper, keeper + ".away");
        var outcome = await workspace.RemoveAsync(workspace.SelectedFiles(), permanent: true);
        True(File.Exists(copy), "An unrelated recording authorized removal.");
        Equal(1, outcome.Result.Failures.Count);
    });

    private static async Task VerifiedFallbackSkipsDifferent() => await WithFolderAsync(async root =>
    {
        var keeper = Write(root, "2026-08-02 10-00-00 first.mp4", 4096);
        File.WriteAllBytes(Path.Combine(root, "2026-08-02 10-00-10 other.mp4"), Enumerable.Repeat((byte)8, 4096).ToArray());
        var copy = Write(root, "2026-08-02 10-00-30 second.mp4", 4096);
        Write(root, "2026-08-02 10-00-50 third.mp4", 4096);
        var workspace = await Scan(root, new ScanContext(root, 60, KeepMode.Oldest, false, VerifyContent: true));
        Equal(ContentVerification.Identical, workspace.Reviewed[copy].Content);
        workspace.SelectAll(false);
        workspace.SetSelected(workspace.Reviewed[copy].Candidate, true);
        File.Move(keeper, keeper + ".away");
        var outcome = await workspace.RemoveAsync(workspace.SelectedFiles(), permanent: true);
        Equal(0, outcome.Result.Failures.Count, string.Join("; ", outcome.Result.Failures.Select(failure => failure.Error)));
        False(File.Exists(copy), "The identical third copy should have allowed the removal.");
    });

    private static async Task CancelledPassLeavesPending() => await WithFolderAsync(async root =>
    {
        var (workspace, _, copy) = await ScanVerifiedPair(root);
        var reviewed = workspace.Reviewed.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.OrdinalIgnoreCase);
        reviewed[copy] = reviewed[copy] with { Content = ContentVerification.Different };
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try { await ContentChecks.VerifyAsync(workspace.Groups, reviewed, null, cancelled.Token); }
        catch (OperationCanceledException) { }
        Equal(ContentVerification.Pending, reviewed[copy].Content);
        False(reviewed[copy].AutoSelect(AutoSelection.TimestampBased), "A file whose check was cancelled was ticked.");
    });

    private static async Task ShortcutsRevalidate() => await WithFolderAsync(async root =>
    {
        var keeper = Write(root, "2026-08-02 10-00-00 first.mp4", 4096);
        var copy = Write(root, "2026-08-02 10-00-30 second.mp4", 4096);
        var third = Write(root, "2026-08-02 10-00-40 third.mp4", 4096);
        var workspace = await Scan(root, new ScanContext(root, 60, KeepMode.Oldest, false));
        VideoCandidate Candidate(string path) => workspace.Reviewed[path].Candidate;
        var verifier = new ContentVerifier();
        True(verifier.AreIdentical(Candidate(copy), Candidate(keeper)), "The copies should match.");
        File.SetLastWriteTimeUtc(keeper, File.GetLastWriteTimeUtc(keeper).AddMinutes(1));
        try
        {
            verifier.AreIdentical(Candidate(third), Candidate(keeper));
            True(false, "A cached hash was used for a file that changed.");
        }
        catch (FileChangedException) { }
        var link = Candidate(copy) with { FullPath = keeper, FileIdentity = Candidate(copy).FileIdentity };
        try
        {
            verifier.AreIdentical(Candidate(copy), link);
            True(false, "A hard-link shortcut was taken for a path that no longer matches the scan.");
        }
        catch (FileChangedException) { }
    });

    private static async Task UnsampledChange(bool rescan) => await WithFolderAsync(async root =>
    {
        var keeper = Write(root, "2026-08-02 10-00-00 first.mp4", 1024 * 1024);
        var copy = Write(root, "2026-08-02 10-00-01 second.mp4", 1024 * 1024);
        var context = new ScanContext(root, 60, KeepMode.Oldest, false, VerifyContent: true);
        var workspace = await Scan(root, context);
        Equal(ContentVerification.Identical, workspace.Reviewed[copy].Content);
        var written = File.GetLastWriteTimeUtc(keeper);
        using (var stream = File.OpenWrite(keeper))
        {
            stream.Position = ContentVerifier.SampleBytes + 7;
            stream.WriteByte(9);
        }
        File.SetLastWriteTimeUtc(keeper, written);
        if (rescan)
        {
            Equal(ContentVerification.Different, (await Scan(root, context)).Reviewed[copy].Content);
            return;
        }
        var outcome = await workspace.RemoveAsync(workspace.SelectedFiles(), permanent: true);
        True(File.Exists(copy), "An edit outside the samples was missed.");
        Equal(1, outcome.Result.Failures.Count);
    });

    private static async Task VerifiedRemovalProgress() => await WithFolderAsync(async root =>
    {
        var (workspace, _, copy) = await ScanVerifiedPair(root);
        var reports = new Collected();
        var outcome = await workspace.RemoveAsync(workspace.SelectedFiles(), permanent: true, progress: reports);
        True(outcome.Successful && !File.Exists(copy), "The verified copy was not removed.");
        Equal("Removing file 1 of 1…", reports.Items[0]);
        True(reports.Items.Contains("Removing file 1 of 1: comparing it with the kept copy (0%)…"), string.Join(" | ", reports.Items));
        True(reports.Items.Count <= 102, $"Progress was reported {reports.Items.Count} times.");
    });

    // Records reports synchronously, unlike Progress<T>, which posts them.
    private sealed class Collected : IProgress<string>
    {
        internal List<string> Items { get; } = [];
        public void Report(string value) { lock (Items) Items.Add(value); }
    }

    private static async Task KeeperMovedOrLocked() => await WithFolderAsync(async root =>
    {
        var (workspace, keeper, copy) = await ScanVerifiedPair(root);
        using (Lock(keeper))
        {
            var locked = await workspace.RemoveAsync(workspace.SelectedFiles(), permanent: true);
            True(File.Exists(copy) && locked.Result.Failures.Count == 1, "A file was removed while its kept copy could not be pinned.");
        }
        (workspace, keeper, copy) = await ScanVerifiedPair(Directory.CreateDirectory(Path.Combine(root, "moved")).FullName);
        File.Move(keeper, keeper + ".elsewhere");
        var moved = await workspace.RemoveAsync(workspace.SelectedFiles(), permanent: false);
        True(File.Exists(copy) && moved.Result.Failures.Count == 1, "A file was moved to Recovery although its kept copy had been moved away.");
    });

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateHardLinkW")]
    private static extern bool CreateHardLink(string link, string existing, IntPtr security);

    private static void HardLinkCount()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "dvc-links-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var file = Write(root, "clip.mp4", 10);
            Equal(1, FileSnapshot.LinkCount(file));
            if (!CreateHardLink(Path.Combine(root, "link.mp4"), file, IntPtr.Zero))
                throw new InvalidOperationException("Hard link could not be created: " + Marshal.GetLastWin32Error());
            Equal(2, FileSnapshot.LinkCount(file));
            Equal(1, FileSnapshot.LinkCount(Path.Combine(root, "missing.mp4")), "An unreadable file counts as one link.");
        }
        finally { Directory.Delete(root, true); }
    }

    private static async Task DryRunContentColumn() => await WithFolderAsync(async root =>
    {
        var (workspace, keeper, copy) = await ScanVerifiedPair(root);
        var csv = DryRunExporter.BuildCsv(workspace.CreateDryRun()).Split('\n');
        True(csv[0].TrimEnd().EndsWith("ContentCheck,ContentComparedWith,ContentError"), csv[0]);
        True(csv.Any(line => line.Contains(copy) && line.Contains("Identical") && line.Contains(keeper)), "The CSV must name the check and what it compared with.");
        var text = DryRunExporter.BuildText(workspace.CreateDryRun());
        True(text.Contains("Content checks: Identical 1"), text);
    });

    private static Task InterruptedRecovery() => WithFolderAsync(async root =>
    {
        var first = Write(root, "first.mp4", 10);
        var second = Write(root, "second.mp4", 20);
        VideoCandidate Snapshot(string path)
        {
            using var source = WindowsProbeSandbox.OpenReadOnlyMedia(path);
            return FileSnapshot.CaptureReadHandle(source.SafeFileHandle, path);
        }
        // A restore that moved the payload back but stopped before finishing its journal: the
        // intent stays as a record and the entry is no longer listed. The file can be moved again.
        RecoveryStore.MoveToRecovery(Snapshot(first));
        var entry = RecoveryStore.List(root).Single();
        File.Move(entry.StoredPath, first);
        Equal(0, RecoveryStore.List(root).Count);
        RecoveryStore.MoveToRecovery(Snapshot(first));
        Equal(1, RecoveryStore.List(root).Count);
        // A move that stopped while rewriting the intent leaves intent.tmp beside a valid intent.
        RecoveryStore.MoveToRecovery(Snapshot(second));
        var moved = RecoveryStore.List(root).Single(item => item.OriginalPath == second);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(moved.ManifestPath)!, "intent.tmp"), "{ partial");
        moved = RecoveryStore.List(root).Single(item => item.OriginalPath == second);
        RecoveryStore.Restore(moved);
        True(File.Exists(second) && new FileInfo(second).Length == 20, "The entry with a leftover intent.tmp did not restore.");
        await Task.CompletedTask;
    });
}
