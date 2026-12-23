using System.Runtime.InteropServices;
using System.Text;
using DuplicateVideoCleaner;
using Microsoft.Win32.SafeHandles;

// Regressions found in the 2026-12-23 audit (docs/analysis/AUDIT-2026-12-23.md).
internal static class AuditRegressionTests
{
    internal static IEnumerable<(string Name, Func<Task> Run)> Cases =>
    [
        ("one name of a hard-linked pair can be deleted while the other is kept", () => HardLinkedPair(permanent: true)),
        ("one name of a hard-linked pair can be moved to Recovery and restored", () => HardLinkedPair(permanent: false)),
        ("read-only files purge from Recovery and direct deletion explains the refusal", ReadOnlyFiles),
        ("a file another program is using is named as the reason", FileInUse),
        ("Recovery works after its folder was renamed", RenamedParent),
        ("Recovery works when the same folder is reached by another path", OtherPathToFolder),
        ("a manifest that disagrees with itself is rejected wherever the folder is", InconsistentManifest),
        ("a missing creation time falls back to the modified time", MissingCreationTime),
        ("one file with an unreadable timestamp does not stop the scan", UnreadableTimestamp),
        ("CSV reports are marked as UTF-8 for spreadsheet programs", CsvEncoding),
    ];

    private static Task HardLinkedPair(bool permanent) => WithFolder(async root =>
    {
        var keeper = Write(root, "2026-08-02 10-00-00 first.mp4");
        var copy = Path.Combine(root, "2026-08-02 10-00-30 second.mp4");
        Check(CreateHardLink(copy, keeper, IntPtr.Zero), "Hard link could not be created.");
        foreach (var verify in new[] { true, false })
        {
            var workspace = await Scan(root, verify);
            var outcome = await workspace.RemoveAsync(workspace.SelectedFiles(), permanent);
            Check(outcome.Successful && !File.Exists(copy), $"The hard-linked copy was not removed (verify {verify}): {outcome.Message}");
            Check(File.ReadAllBytes(keeper).Length == 4096, "The kept name lost its content.");
            if (permanent) Check(CreateHardLink(copy, keeper, IntPtr.Zero), "Hard link could not be recreated.");
            else
            {
                RecoveryStore.Restore(RecoveryStore.List(root).Single());
                Check(File.Exists(copy), "The hard-linked copy was not restored.");
            }
        }
    });

    private static Task ReadOnlyFiles() => WithFolder(async root =>
    {
        Write(root, "2026-08-02 10-00-00 first.mp4");
        var copy = Write(root, "2026-08-02 10-00-30 second.mp4");
        File.SetAttributes(copy, FileAttributes.ReadOnly);
        var workspace = await Scan(root, verify: false);
        var direct = await workspace.RemoveAsync(workspace.SelectedFiles(), permanent: true);
        Check(File.Exists(copy) && direct.Message.Contains("read-only", StringComparison.OrdinalIgnoreCase), "Direct deletion did not explain the refusal: " + direct.Message);
        var moved = await workspace.RemoveAsync(workspace.SelectedFiles(), permanent: false);
        Check(moved.Successful, moved.Message);
        var entry = RecoveryStore.List(root).Single();
        var otherName = Path.Combine(root, "other name.bin");
        Check(CreateHardLink(otherName, entry.StoredPath, IntPtr.Zero), "Hard link could not be created.");
        RecoveryStore.Purge(entry);
        Check((File.GetAttributes(otherName) & FileAttributes.ReadOnly) != 0, "Purging one name cleared the read-only attribute of another.");
        Check(!File.Exists(entry.StoredPath), "A read-only file could not be purged from Recovery.");
    });

    private static Task FileInUse() => WithFolder(async root =>
    {
        Write(root, "2026-08-02 10-00-00 first.mp4");
        var copy = Write(root, "2026-08-02 10-00-30 second.mp4");
        var wrong = new List<string>();
        foreach (var verify in new[] { false, true })
        foreach (var permanent in new[] { false, true })
        foreach (var share in new[] { FileShare.ReadWrite, FileShare.None })
        {
            var workspace = await Scan(root, verify);
            using var held = new FileStream(copy, FileMode.Open, FileAccess.ReadWrite, share);
            var outcome = await workspace.RemoveAsync(workspace.SelectedFiles(), permanent);
            if (!File.Exists(copy) || !outcome.Message.Contains("in use by another program"))
                wrong.Add($"verify {verify}, permanent {permanent}, share {share}: {outcome.Message}");
        }
        Check(wrong.Count == 0, string.Join(" | ", wrong));
    });

    private static Task RenamedParent() => WithFolder(async root =>
    {
        var before = Directory.CreateDirectory(Path.Combine(root, "before")).FullName;
        var after = Path.Combine(root, "after");
        await MoveCopyToRecovery(before);
        Directory.Move(before, after);
        var problems = new List<string>();
        var entry = RecoveryStore.List(after, problems.Add).SingleOrDefault() ?? throw new InvalidOperationException("The entry is not listed: " + string.Join("; ", problems));
        Check(entry.OriginalPath == Path.Combine(after, "2026-08-02 10-00-30 second.mp4"), entry.OriginalPath);
        RecoveryStore.Restore(entry);
        Check(File.Exists(entry.OriginalPath) && !Directory.Exists(before), "The file was not restored beside its Recovery folder.");
    });

    private static Task OtherPathToFolder() => WithFolder(async root =>
    {
        var real = Directory.CreateDirectory(Path.Combine(root, "real")).FullName;
        var link = Path.Combine(root, "link");
        await MoveCopyToRecovery(real);
        Directory.CreateSymbolicLink(link, real);
        try
        {
            var problems = new List<string>();
            var entry = RecoveryStore.List(link, problems.Add).SingleOrDefault() ?? throw new InvalidOperationException("The entry is not listed: " + string.Join("; ", problems));
            RecoveryStore.Purge(entry);
            Check(RecoveryStore.List(real).Count == 0, "The entry was not purged.");
        }
        finally { Directory.Delete(link); }
    });

    private static Task InconsistentManifest() => WithFolder(async root =>
    {
        var before = Directory.CreateDirectory(Path.Combine(root, "before")).FullName;
        var after = Path.Combine(root, "after");
        await MoveCopyToRecovery(before);
        var entry = RecoveryStore.List(before).Single();
        Directory.Move(before, after);
        var manifest = Path.Combine(after, Path.GetRelativePath(before, entry.ManifestPath));
        foreach (var forged in new[]
        {
            entry with { OriginalPath = Path.Combine(root, "elsewhere", "video.mp4") },
            entry with { StoredPath = Path.Combine(root, "elsewhere", "payload.dvc") },
            entry with { ManifestPath = Path.Combine(root, "elsewhere", "intent.json") },
        })
        {
            File.WriteAllText(manifest, System.Text.Json.JsonSerializer.Serialize(forged));
            var problems = new List<string>();
            Check(RecoveryStore.List(after, problems.Add).Count == 0 && problems.Count == 1, "An inconsistent manifest was accepted: " + forged);
        }
    });

    private static Task MissingCreationTime()
    {
        // FAT volumes and some network shares report FILETIME 0 when they do not record a creation time.
        var missing = DateTime.FromFileTimeUtc(0).ToLocalTime();
        var modified = new DateTime(2026, 5, 4, 3, 2, 1);
        Check(DuplicateScanner.GetEffectiveTimestamp("GOPR0001.MP4", missing, modified) == (modified, TimestampSource.LastWriteTime),
            "A missing creation time was used as the recording time.");
        return Task.CompletedTask;
    }

    private static Task UnreadableTimestamp() => WithFolder(async root =>
    {
        Write(root, "2026-08-02 10-00-00 first.mp4");
        Write(root, "2026-08-02 10-00-30 second.mp4");
        var broken = Write(root, "2026-08-02 10-00-40 broken.mp4");
        using (var handle = File.OpenHandle(broken, FileMode.Open, FileAccess.ReadWrite))
        {
            var beyondDateTime = DateTime.MaxValue.ToFileTimeUtc() + TimeSpan.FromDays(3650).Ticks;
            Check(SetFileTime(handle, in beyondDateTime, IntPtr.Zero, in beyondDateTime), "The timestamp fixture could not be written.");
        }
        var scan = DuplicateScanner.ScanDetailed(root, 60, false, KeepMode.Oldest);
        Check(scan.Groups.Single().Files.Count == 2 && scan.Diagnostics.Single().Path == broken, "The unreadable file was not skipped on its own.");
        await Task.CompletedTask;
    });

    private static Task CsvEncoding() => WithFolder(async root =>
    {
        Write(root, "2026-08-02 10-00-00 älgjakt.mp4");
        Write(root, "2026-08-02 10-00-30 älgjakt.mp4");
        var workspace = await Scan(root, verify: false);
        var result = DryRunExporter.Export(root, workspace.CreateDryRun());
        Check(File.ReadAllBytes(result.CsvPath!).AsSpan().StartsWith(Encoding.UTF8.Preamble), "Excel reads a CSV without a byte order mark as ANSI and garbles non-ASCII names.");
        Check(File.ReadAllText(result.CsvPath!).Contains("älgjakt"), "The file name was not written.");
    });

    private static async Task MoveCopyToRecovery(string folder)
    {
        Write(folder, "2026-08-02 10-00-00 first.mp4");
        Write(folder, "2026-08-02 10-00-30 second.mp4");
        var workspace = await Scan(folder, verify: false);
        var outcome = await workspace.RemoveAsync(workspace.SelectedFiles(), permanent: false);
        Check(outcome.Successful && outcome.Result.RemovedPaths.Count == 1, outcome.Message);
    }

    private static async Task<ReviewWorkspace> Scan(string root, bool verify)
    {
        var activity = new ActivityLog();
        var workspace = new ReviewWorkspace(activity);
        var workflow = new ScanWorkflow(new MetadataProbe(Path.Combine(root, "missing-ffprobe.exe")), activity);
        workspace.Load(await workflow.RunAsync(new ScanContext(root, 60, KeepMode.Oldest, false, AutoSelection: AutoSelection.TimestampBased, VerifyContent: verify),
            new Silent(), CancellationToken.None));
        return workspace;
    }

    private sealed class Silent : IScanProgress
    {
        public void Status(string text) { }
        public void MetadataStarted(LatestMetadataProgress progress) { }
        public void MetadataFinished() { }
    }

    private static string Write(string root, string name)
    {
        var path = Path.Combine(root, name);
        File.WriteAllBytes(path, new byte[4096]);
        return path;
    }

    private static async Task WithFolder(Func<string, Task> test)
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "dvc-audit-" + Guid.NewGuid().ToString("N"))).FullName;
        try { await test(root); }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(root, true);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateHardLinkW")]
    private static extern bool CreateHardLink(string link, string existing, IntPtr security);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileTime(SafeFileHandle file, in long creation, IntPtr access, in long write);
}
