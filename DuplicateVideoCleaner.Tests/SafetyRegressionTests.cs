using DuplicateVideoCleaner;

// Survivor revalidation, automatic-selection policies, keeper rules, content verification and
// the incremental review state added in 1.3.0.
internal static partial class SafetyRegressionTests
{
    internal static IEnumerable<(string Name, Func<Task> Run)> Cases =>
    [
        ("removal keeps a file whose kept copy was deleted after the scan", KeeperDeletedAfterScan),
        ("removal keeps a file whose kept copy changed after the scan", KeeperChangedAfterScan),
        ("removing every copy needs no survivor once confirmed", EveryCopySelected),
        ("kept copy is pinned while its duplicate is removed", KeeperPinnedDuringRemoval),
        ("removal plan uses the time window in protected groups", PlanUsesProtectedWindows),
        ("automatic selection policies", Sync(AutoSelectionPolicies)),
        ("best quality keeper prefers resolution, duration, size, then age", Sync(BestQualityKeeper)),
        ("content verification compares samples and full hashes", ContentVerifierSamplesAndHashes),
        ("verified identical content is ticked without metadata and survives regrouping", VerifiedScanSelection),
        ("export status distinguishes failed, partial and complete", ExportStatuses),
        ("selection undo and redo", UndoRedo),
        ("selection counters update incrementally", SelectionCounters),
        ("settings default to strict grouping and conservative selection", Sync(SettingsDefaults)),
        .. ContentCases,
    ];

    private static async Task<(ReviewWorkspace Workspace, string Keeper, string Copy)> ScanPair(string root, AutoSelection policy = AutoSelection.TimestampBased)
    {
        var keeper = Write(root, "2026-08-02 10-00-00 first.mp4", 1);
        var copy = Write(root, "2026-08-02 10-00-30 second.mkv", 2);
        var workspace = await Scan(root, new ScanContext(root, 60, KeepMode.Oldest, false, AutoSelection: policy));
        return (workspace, keeper, copy);
    }

    private static async Task<ReviewWorkspace> Scan(string root, ScanContext context)
    {
        var activity = new ActivityLog();
        var workspace = new ReviewWorkspace(activity);
        var workflow = new ScanWorkflow(new MetadataProbe(Path.Combine(root, "missing-ffprobe.exe")), activity);
        workspace.Load(await workflow.RunAsync(context, new NoProgress(), CancellationToken.None));
        return workspace;
    }

    private static async Task KeeperDeletedAfterScan() => await WithFolderAsync(async root =>
    {
        var (workspace, keeper, copy) = await ScanPair(root);
        True(workspace.IsSelected(copy), "The copy should be selected.");
        File.Delete(keeper);
        var outcome = await workspace.RemoveAsync(workspace.SelectedFiles(), permanent: true);
        True(File.Exists(copy), "The last remaining recording was deleted.");
        Equal(0, outcome.Result.RemovedPaths.Count);
        True(outcome.Result.Failures.Single().Error.Contains("going to be kept"), outcome.Result.Failures.Single().Error);
        True(outcome.Result.Failures.Single().Error.Contains("first.mp4"), "The failure must name the kept copy.");
    });

    private static async Task KeeperChangedAfterScan() => await WithFolderAsync(async root =>
    {
        var (workspace, keeper, copy) = await ScanPair(root);
        File.WriteAllText(keeper, "replaced with something else");
        var outcome = await workspace.RemoveAsync(workspace.SelectedFiles(), permanent: false);
        True(File.Exists(copy), "A file was moved although its kept copy had been replaced.");
        Equal(1, outcome.Result.Failures.Count);
    });

    private static async Task EveryCopySelected() => await WithFolderAsync(async root =>
    {
        var (workspace, keeper, copy) = await ScanPair(root);
        workspace.SelectAll(true);
        Equal(1, workspace.GroupsWithoutSurvivors());
        True(workspace.Session.PlanRemoval(workspace.SelectedFiles()).All(entry => entry.Survivors is null), "Nothing is left to depend on.");
        var outcome = await workspace.RemoveAsync(workspace.SelectedFiles(), permanent: false);
        True(outcome.Successful, outcome.Message);
        False(File.Exists(keeper) || File.Exists(copy), "Both files should have moved to Recovery.");
    });

    private static async Task KeeperPinnedDuringRemoval() => await WithFolderAsync(async root =>
    {
        var (workspace, keeper, copy) = await ScanPair(root);
        var plan = workspace.Session.PlanRemoval(workspace.SelectedFiles());
        Equal(keeper, plan.Single().Survivors!.Single().FullPath);
        var attempted = false;
        var result = await FileRemovalService.RemovePlannedAsync(plan, true, Path.Combine(root, "audit.txt"), (_, _) =>
        {
            attempted = true;
            try { File.Delete(keeper); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
            throw new InvalidOperationException("The kept copy could be deleted while its duplicate was removed.");
        }, (_, _) => { });
        True(attempted && result.Failures.Count == 0 && File.Exists(keeper), "The kept copy was not pinned.");
        True(File.Exists(copy), "The fake delete must not remove anything.");
    });

    private static async Task PlanUsesProtectedWindows() => await WithFolderAsync(async root =>
    {
        // Two originals in one window beside an unrelated protected clip of another size.
        var first = Write(root, "2026-08-02 10-00-00 first.mp4", 1);
        var second = Write(root, "2026-08-02 10-00-20 second.mp4", 2);
        Write(root, "favourite.mp4", 3);
        File.SetCreationTime(Path.Combine(root, "favourite.mp4"), new DateTime(2026, 8, 2, 10, 0, 10));
        File.SetLastWriteTime(Path.Combine(root, "favourite.mp4"), new DateTime(2026, 8, 2, 10, 0, 10));
        var workspace = await Scan(root, new ScanContext(root, 60, KeepMode.Oldest, false, ProtectUndated: true, AutoSelection: AutoSelection.TimestampBased));
        True(workspace.IsSelected(second), "The second original should be suggested.");
        var entry = workspace.Session.PlanRemoval(workspace.SelectedFiles()).Single();
        Equal(first, entry.Survivors!.Single().FullPath);
        False(entry.ProtectedSurvivor, "An unrelated protected clip must not stand in as the survivor.");
    });

    private static void AutoSelectionPolicies()
    {
        var file = new VideoCandidate("C:\\v\\a.mp4", "a.mp4", DateTime.Today, TimestampSource.FileName, 1);
        var metadata = new MediaMetadata(null, null, null, MetadataProbeStatus.Unavailable);
        ReviewedVideo Video(DuplicateConfidence confidence, bool keep = false) => new(file, metadata, confidence, keep);
        foreach (var (confidence, conservative, balanced) in new[]
        {
            (DuplicateConfidence.Identical, true, true), (DuplicateConfidence.High, true, true), (DuplicateConfidence.Medium, false, true),
            (DuplicateConfidence.Unknown, false, false), (DuplicateConfidence.Low, false, false)
        })
        {
            Equal(conservative, Video(confidence).AutoSelect(AutoSelection.Conservative));
            Equal(balanced, Video(confidence).AutoSelect(AutoSelection.Balanced));
            True(Video(confidence).AutoSelect(AutoSelection.TimestampBased), $"Timestamp-based selection skipped {confidence}.");
            False(Video(confidence, keep: true).AutoSelect(AutoSelection.TimestampBased), "A keeper was auto-selected.");
        }
        var protectedFile = Video(DuplicateConfidence.Identical) with { Candidate = file with { IsProtected = true } };
        False(protectedFile.AutoSelect(AutoSelection.TimestampBased), "A protected clip was auto-selected.");
        Equal(DuplicateConfidence.Low, ConfidenceEvaluator.ForSuggestedRemovals([Video(DuplicateConfidence.Unknown), Video(DuplicateConfidence.Low)]));
        Equal(DuplicateConfidence.Unknown, ConfidenceEvaluator.ForSuggestedRemovals([Video(DuplicateConfidence.Identical), Video(DuplicateConfidence.Unknown)]));
    }

    private static void BestQualityKeeper()
    {
        VideoCandidate File(string name, long size, int second) => new($"C:\\v\\{name}", name, new DateTime(2026, 1, 1, 10, 0, second), TimestampSource.FileName, size);
        var low = File("720p.mp4", 900, 0);
        var high = File("1080p.mp4", 500, 1);
        var longer = File("1080p-long.mp4", 400, 2);
        var unknown = File("unknown.mp4", 5000, 3);
        var metadata = new Dictionary<VideoCandidate, MediaMetadata>
        {
            [low] = new(TimeSpan.FromSeconds(10), 1280, 720, MetadataProbeStatus.Available),
            [high] = new(TimeSpan.FromSeconds(10), 1920, 1080, MetadataProbeStatus.Available),
            [longer] = new(TimeSpan.FromSeconds(11), 1920, 1080, MetadataProbeStatus.Available),
            [unknown] = new(null, null, null, MetadataProbeStatus.Failed),
        };
        Equal(longer, DuplicateScanner.ChooseKeeper([low, high, longer, unknown], KeepMode.BestQuality, file => metadata[file]));
        Equal(high, DuplicateScanner.ChooseKeeper([low, high], KeepMode.BestQuality, file => metadata[file]));
        Equal(low, DuplicateScanner.ChooseKeeper([low, high], KeepMode.BestQuality), "Without metadata the oldest is kept.");
        var missing = new MediaMetadata(null, null, null, MetadataProbeStatus.Unavailable, "ffprobe was not found");
        Equal(low, DuplicateScanner.ChooseKeeper([low, unknown], KeepMode.BestQuality, _ => missing),
            "With ffprobe missing the oldest is kept, not the largest.");
        var twin = File("twin.mp4", 500, 4);
        metadata[twin] = metadata[high];
        Equal(high, DuplicateScanner.ChooseKeeper([high, twin], KeepMode.BestQuality, file => metadata[file]), "The oldest wins a tie.");
        Equal("best quality", DuplicateScanner.KeeperRule(KeepMode.BestQuality));
    }

    private static async Task ContentVerifierSamplesAndHashes() => await WithFolderAsync(async root =>
    {
        var verifier = new ContentVerifier();
        var size = 3 * ContentVerifier.SampleBytes + 12345;
        var bytes = Enumerable.Range(0, size).Select(index => (byte)(index * 31 % 251)).ToArray();
        void WriteBytes(string name, Action<byte[]>? change = null)
        {
            var copy = (byte[])bytes.Clone();
            change?.Invoke(copy);
            File.WriteAllBytes(Path.Combine(root, name), copy);
        }
        WriteBytes("2026-01-01 10-00-00 original.mp4");
        WriteBytes("2026-01-01 10-00-01 copy.mp4");
        WriteBytes("2026-01-01 10-00-02 end differs.mp4", copy => copy[^1] ^= 1);
        WriteBytes("2026-01-01 10-00-03 unsampled byte differs.mp4", copy => copy[ContentVerifier.SampleBytes + 7] ^= 1);
        var files = DuplicateScanner.Scan(root, 60, false, KeepMode.Oldest).Single().Files;
        VideoCandidate Named(string part) => files.Single(file => file.RelativePath.Contains(part));
        True(verifier.AreIdentical(Named("copy"), Named("original")), "Identical files were reported different.");
        False(verifier.AreIdentical(Named("end differs"), Named("original")), "A sampled difference was missed.");
        False(verifier.AreIdentical(Named("unsampled"), Named("original")), "A difference outside the samples was missed.");
        File.AppendAllText(Named("copy").FullPath, "grown");
        try
        {
            verifier.AreIdentical(Named("copy") with { Size = size }, Named("original"));
            throw new InvalidOperationException("A file changed after the scan was compared.");
        }
        catch (IOException) { }
        await Task.CompletedTask;
    });

    private static async Task VerifiedScanSelection() => await WithFolderAsync(async root =>
    {
        Write(root, "2026-08-02 10-00-00 first.mp4", 50);
        var copy = Write(root, "2026-08-02 10-00-10 copy.mp4", 50);
        var other = Path.Combine(root, "2026-08-02 10-00-20 other.mp4");
        File.WriteAllBytes(other, Enumerable.Repeat((byte)8, 50).ToArray());
        var workspace = await Scan(root, new ScanContext(root, 60, KeepMode.Oldest, false, VerifyContent: true));
        Equal(DuplicateConfidence.Identical, workspace.Reviewed[copy].Confidence);
        Equal(DuplicateConfidence.Low, workspace.Reviewed[other].Confidence);
        True(workspace.IsSelected(copy), "A verified identical copy should be ticked by the conservative policy.");
        False(workspace.IsSelected(other), "Same-size different content must not be ticked.");
        True(workspace.Reviewed[other].EvidenceText.Contains("content differs"), workspace.Reviewed[other].EvidenceText);
        // Removing the other file regroups; the copy keeps its verified status against the same keeper.
        workspace.Reconcile(new RemovalResult(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { other }, []));
        Equal(DuplicateConfidence.Identical, workspace.Reviewed[copy].Confidence);
        True(DryRunExporter.BuildText(workspace.CreateDryRun()).Contains("content verified for same-size files"), "The dry run must state verification.");
    });

    private static async Task ExportStatuses() => await WithFolderAsync(async root =>
    {
        var (workspace, _, _) = await ScanPair(root);
        var status = await workspace.ExportDryRunAsync(root, CancellationToken.None, (_, _, _) => new ExportResult(null, null, ["CSV: denied", "Text: denied"]));
        True(status.StartsWith("Export failed. No reports were written."), status);
        Equal("Export failed", workspace.Activity.Entries[0].Title);
        status = await workspace.ExportDryRunAsync(root, CancellationToken.None, (_, _, _) => new ExportResult(Path.Combine(root, "a.csv"), null, ["Text: denied"]));
        True(status.StartsWith("Dry run partially exported: a.csv was written."), status);
        status = await workspace.ExportDryRunAsync(root, CancellationToken.None, (_, _, _) => new ExportResult(Path.Combine(root, "a.csv"), Path.Combine(root, "a.txt"), []));
        Equal("Dry run exported: a.csv and a.txt", status);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        status = await workspace.ExportDryRunAsync(root, cancelled.Token, (_, _, _) => new ExportResult(null, null, ["CSV: cancelled"]));
        Equal("Export cancelled. No reports were written.", status);
    });

    private static async Task UndoRedo() => await WithFolderAsync(async root =>
    {
        var (workspace, keeper, copy) = await ScanPair(root);
        False(workspace.CanUndo, "Loading a scan is not an undoable step.");
        workspace.SelectAll(true);
        workspace.SetSelected(workspace.Groups[0].Files.Single(file => file.FullPath == copy), false);
        True(workspace.IsSelected(keeper) && !workspace.IsSelected(copy), "Setup failed.");
        True(workspace.Undo(), "Undo did nothing.");
        True(workspace.IsSelected(keeper) && workspace.IsSelected(copy), "Undo did not restore the single change.");
        True(workspace.Undo(), "Second undo did nothing.");
        True(!workspace.IsSelected(keeper) && workspace.IsSelected(copy), "Undo did not restore the scan's selection.");
        False(workspace.Undo(), "There is nothing left to undo.");
        True(workspace.Redo() && workspace.IsSelected(keeper), "Redo did not reapply Select all.");
        workspace.SelectAll(false);
        False(workspace.CanRedo, "A new change must clear redo.");
        Equal(0L, workspace.SelectedBytes);
        workspace.SelectAll(false);
        True(workspace.Undo() && workspace.SelectedCount == 2, "An action that changed nothing must not be recorded.");
    });

    private static async Task SelectionCounters() => await WithFolderAsync(async root =>
    {
        Write(root, "2026-08-02 10-00-00 a.mp4", 1);
        Write(root, "2026-08-02 10-00-10 b.mp4", 2);
        Write(root, "2026-08-02 12-00-00 c.mp4", 3);
        Write(root, "2026-08-02 12-00-10 d.mp4", 4);
        var workspace = await Scan(root, new ScanContext(root, 60, KeepMode.Oldest, false));
        Equal(2, workspace.Groups.Count);
        Equal(0, workspace.GroupsWithSelection);
        var b = workspace.Groups[0].Files[1];
        var a = workspace.Groups[0].Files[0];
        workspace.SetSelected(b, true);
        Equal(1, workspace.GroupsWithSelection);
        Equal(DuplicateConfidence.Unknown, workspace.SelectedByConfidence().Single().Confidence);
        Equal(0, workspace.GroupsWithoutSurvivors());
        workspace.SetSelected(a, true);
        Equal(1, workspace.GroupsWithoutSurvivors());
        True(workspace.LeavesNoCopy(workspace.Groups[0]), "Group 1 has no remaining copy.");
        workspace.SelectAll(true);
        Equal(2, workspace.GroupsWithSelection);
        Equal(2, workspace.GroupsWithoutSurvivors());
        Equal(4, workspace.SelectedByConfidence().Sum(entry => entry.Count));
        workspace.SetSelected(a, false);
        Equal(1, workspace.GroupsWithoutSurvivors());
        workspace.SelectAll(false);
        Equal(0, workspace.GroupsWithSelection);
        Equal(0, workspace.SelectedByConfidence().Count);
    });

    private static void SettingsDefaults()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "dvc-settings-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var path = Path.Combine(root, "settings.json");
            var service = new SettingsService(path);
            File.WriteAllText(path, """{"SchemaVersion":1,"ThresholdSeconds":30,"KeepMode":1}""");
            var loaded = service.Load();
            Equal(GroupingMode.Strict, loaded.Grouping);
            Equal(AutoSelection.Conservative, loaded.AutoSelection);
            False(loaded.VerifyContent, "Content verification is opt-in.");
            File.WriteAllText(path, """{"Grouping":9,"AutoSelection":-1,"KeepMode":7}""");
            loaded = service.Load();
            Equal(GroupingMode.Strict, loaded.Grouping);
            Equal(AutoSelection.Conservative, loaded.AutoSelection);
            Equal(KeepMode.Oldest, loaded.KeepMode);
            service.Save(new AppSettings { Grouping = GroupingMode.Chained, AutoSelection = AutoSelection.Balanced, VerifyContent = true, KeepMode = KeepMode.BestQuality });
            loaded = service.Load();
            True(loaded is { Grouping: GroupingMode.Chained, AutoSelection: AutoSelection.Balanced, VerifyContent: true, KeepMode: KeepMode.BestQuality }, "Settings did not round-trip.");
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class NoProgress : IScanProgress
    {
        public void Status(string text) { }
        public void MetadataStarted(LatestMetadataProgress progress) { }
        public void MetadataFinished() { }
    }

    private static string Write(string root, string name, int length)
    {
        var path = Path.Combine(root, name);
        File.WriteAllBytes(path, Enumerable.Repeat((byte)7, length).ToArray());
        return path;
    }

    private static async Task WithFolderAsync(Func<string, Task> test)
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "dvc-safety-" + Guid.NewGuid().ToString("N"))).FullName;
        try { await test(root); }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private static Func<Task> Sync(Action action) => () => { action(); return Task.CompletedTask; };
    private static void True(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void False(bool condition, string message) => True(!condition, message);
    private static void Equal<T>(T expected, T actual, string? message = null) =>
        True(EqualityComparer<T>.Default.Equals(expected, actual), message ?? $"Expected {expected}, got {actual}.");
}
