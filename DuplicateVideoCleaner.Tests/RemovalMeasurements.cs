using System.Diagnostics;
using System.Text.Json;
using DuplicateVideoCleaner;

// Measures the cost of content verification on large files: the scan-time check (samples, then
// full hashes) and the removal-time full comparison of each verified copy with its kept file.
// Synthetic random files only; the generated folder is deleted afterwards.
internal static class RemovalMeasurements
{
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 5 || !int.TryParse(args[2], out var sizeMiB) || !int.TryParse(args[3], out var pairs) || sizeMiB < 1 || pairs < 1)
            throw new ArgumentException("Usage: --measure-verified-removal <parent folder> <size MiB> <pairs> <output.json>");
        var root = Path.Combine(Path.GetFullPath(args[1]), "dvc-removal-measure-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var buffer = new byte[4 * 1024 * 1024];
            var write = Stopwatch.StartNew();
            for (var pair = 0; pair < pairs; pair++)
            {
                // Pairs are a day apart, so each pair is its own group.
                var keeper = Path.Combine(root, $"2026-08-{pair + 1:00} 10-00-00 keeper.mp4");
                using (var file = new FileStream(keeper, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.WriteThrough))
                {
                    var random = new Random(pair);
                    for (long written = 0; written < sizeMiB * 1024L * 1024; written += buffer.Length)
                    {
                        random.NextBytes(buffer);
                        file.Write(buffer, 0, (int)Math.Min(buffer.Length, sizeMiB * 1024L * 1024 - written));
                    }
                }
                File.Copy(keeper, Path.Combine(root, $"2026-08-{pair + 1:00} 10-00-05 copy.mp4"));
            }
            write.Stop();

            var activity = new ActivityLog();
            var workspace = new ReviewWorkspace(activity);
            var workflow = new ScanWorkflow(new MetadataProbe(Path.Combine(root, "missing-ffprobe.exe")), activity);
            var scan = Stopwatch.StartNew();
            workspace.Load(await workflow.RunAsync(new ScanContext(root, 60, KeepMode.Oldest, false, VerifyContent: true), new QuietProgress(), CancellationToken.None));
            scan.Stop();
            var selected = workspace.SelectedFiles();
            var identical = workspace.Reviewed.Values.Count(video => video.Content == ContentVerification.Identical);
            if (selected.Count != pairs || identical != pairs)
                throw new InvalidOperationException($"Expected {pairs} verified copies to be selected; selected {selected.Count}, identical {identical}.");

            var remove = Stopwatch.StartNew();
            var outcome = await workspace.RemoveAsync(selected, permanent: true);
            remove.Stop();
            if (outcome.Result.RemovedPaths.Count != pairs || outcome.Result.Failures.Count != 0)
                throw new InvalidOperationException("Verified removal failed: " + string.Join("; ", outcome.Result.Failures.Select(failure => failure.Error)));

            var compared = 2.0 * pairs * sizeMiB;
            var record = new
            {
                checkedAtUtc = DateTimeOffset.UtcNow,
                workload = $"Synthetic: {pairs} pairs of identical {sizeMiB} MiB random files in {Path.GetFullPath(args[1])}. No user media.",
                runtime = Environment.Version.ToString(),
                processors = Environment.ProcessorCount,
                writeSeconds = write.Elapsed.TotalSeconds,
                scanWithContentChecksSeconds = scan.Elapsed.TotalSeconds,
                removalSeconds = remove.Elapsed.TotalSeconds,
                removalMiBRead = compared,
                removalMiBPerSecond = compared / remove.Elapsed.TotalSeconds,
                removalSecondsPerGiBRemoved = remove.Elapsed.TotalSeconds / (pairs * sizeMiB / 1024.0),
                contentActivity = activity.Entries.Where(entry => entry.Title.Contains("ontent", StringComparison.Ordinal)).Select(entry => entry.Detail).ToArray()
            };
            var output = Path.GetFullPath(args[4]);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            File.WriteAllText(output, JsonSerializer.Serialize(record, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"Verified removal measurement saved: {output}");
            Console.WriteLine($"Scan with content checks {scan.Elapsed.TotalSeconds:F1} s; removal {remove.Elapsed.TotalSeconds:F1} s for {pairs} x {sizeMiB} MiB ({record.removalMiBPerSecond:F0} MiB/s compared).");
            return 0;
        }
        finally
        {
            // This exact generated directory contains only this measurement's files.
            Directory.Delete(root, true);
        }
    }

    private sealed class QuietProgress : IScanProgress
    {
        public void Status(string text) { }
        public void MetadataStarted(LatestMetadataProgress progress) { }
        public void MetadataFinished() { }
    }
}
