using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DuplicateVideoCleaner;

internal sealed class MetadataProbe
{
    private readonly string? _ffprobePath;
    private readonly TimeSpan _timeout;
    internal MetadataBatchMetrics? LastBatchMetrics { get; private set; }
    private static readonly ConcurrentDictionary<string, int> ActiveProcesses = new(StringComparer.OrdinalIgnoreCase);
    internal static int? GetActiveProcessId(string path) => ActiveProcesses.TryGetValue(Path.GetFullPath(path), out var pid) ? pid : null;
    // Entries are a few hundred bytes; this covers repeated scans of large libraries.
    private readonly BoundedMetadataCache _cache = new(65536);

    internal MetadataProbe(string? ffprobePath = null, TimeSpan? timeout = null, TimeSpan? retryDelay = null)
    {
        _ffprobePath = ffprobePath ?? ResolveFfprobePath();
        _timeout = timeout ?? TimeSpan.FromSeconds(15);
        _retryDelay = retryDelay ?? TimeSpan.FromSeconds(1);
    }

    private readonly TimeSpan _retryDelay;

    // Transient failures (timeouts, sharing violations, a parser that could not start) are
    // probed once more after the batch, one at a time with twice the deadline, so a busy
    // machine gets a second chance without many parsers competing. The budget keeps a library
    // of broken or unreachable files from doubling the scan time.
    internal static int RetryBudget(int files) => Math.Clamp(files / 10, 8, 64);

    internal bool IsAvailable => !string.IsNullOrWhiteSpace(_ffprobePath) && File.Exists(_ffprobePath);

    internal async Task<IReadOnlyDictionary<string, MediaMetadata>> ProbeManyAsync(IEnumerable<VideoCandidate> files, CancellationToken cancellationToken = default, IProgress<MetadataProgress>? progress = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var candidates = files.ToArray();
        var clock = Stopwatch.StartNew();
        var results = new ConcurrentDictionary<string, MediaMetadata>(StringComparer.OrdinalIgnoreCase);
        var pending = new List<VideoCandidate>();
        var hits = 0;
        await Task.Run(() =>
        {
            foreach (var file in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var directories = FileSnapshot.PinDirectories(Path.GetDirectoryName(file.FullPath)!);
                    using var source = WindowsProbeSandbox.OpenReadOnlyMedia(file.FullPath, allowWriters: true);
                    FileSnapshot.ValidateReadHandle(source.SafeFileHandle, file);
                    if (_cache.TryGetValue(SnapshotCacheKey(file), out var cached)) { results[file.FullPath] = cached; hits++; }
                    else pending.Add(file);
                }
                catch (FileChangedException ex) { results[file.FullPath] = new(null, null, null, MetadataProbeStatus.Failed, ex.Message); }
                // A file another program holds for now goes on to the probe pass, which gets the
                // same transient failure and retries it once.
                catch (Exception ex) when (IsSharingViolation(ex)) { pending.Add(file); }
                catch (Exception ex) { results[file.FullPath] = new(null, null, null, MetadataProbeStatus.Failed, ex.Message); }
            }
        }, cancellationToken);
        long parsingTicks = 0;
        var parsed = 0;
        var completed = results.Count;
        progress?.Report(new("Preparing", null, completed, candidates.Length, clock.Elapsed));
        if (pending.Count == 0)
        {
            LastBatchMetrics = new(candidates.Length, hits, 0, TimeSpan.Zero, TimeSpan.Zero, clock.Elapsed);
            progress?.Report(new("Complete", null, completed, candidates.Length, clock.Elapsed));
            return results;
        }
        if (!IsAvailable)
        {
            foreach (var file in pending) results[file.FullPath] = new(null, null, null, MetadataProbeStatus.Unavailable, "ffprobe was not found");
            LastBatchMetrics = new(candidates.Length, hits, 0, TimeSpan.Zero, TimeSpan.Zero, clock.Elapsed);
            progress?.Report(new("Complete", null, results.Count, candidates.Length, clock.Elapsed));
            return results;
        }
        var setupClock = Stopwatch.StartNew();
        WindowsProbeSandbox sandbox;
        try { sandbox = await Task.Run(() => new WindowsProbeSandbox(_ffprobePath!, cancellationToken), cancellationToken); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var file in pending)
                results[file.FullPath] = new(null, null, null, MetadataProbeStatus.Failed, "Metadata isolation failed: " + ex.Message);
            LastBatchMetrics = new(candidates.Length, hits, 0, setupClock.Elapsed, TimeSpan.Zero, clock.Elapsed);
            progress?.Report(new("Complete", null, results.Count, candidates.Length, clock.Elapsed));
            return results;
        }
        var setup = setupClock.Elapsed;
        try
        {
            await Parallel.ForEachAsync(pending, new ParallelOptions
            {
                // No media is copied, so parsing is CPU and seek bound.
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 4),
                CancellationToken = cancellationToken
            }, async (file, token) =>
            {
                results[file.FullPath] = await ProbeCoreAsync(file.FullPath, sandbox, token, file, parser =>
                {
                    Interlocked.Add(ref parsingTicks, parser.Ticks);
                    Interlocked.Increment(ref parsed);
                });
                var done = Interlocked.Increment(ref completed);
                progress?.Report(new("Reading metadata", file.FullPath, done, candidates.Length, clock.Elapsed));
            });
        }
        catch { await Task.Run(sandbox.Dispose); throw; }
        var retried = 0;
        var recovered = 0;
        try
        {
            var retry = pending.Where(file => results[file.FullPath].Transient).Take(RetryBudget(pending.Count)).ToArray();
            if (retry.Length > 0)
            {
                progress?.Report(new("Retrying metadata", null, completed, candidates.Length, clock.Elapsed));
                await Task.Delay(_retryDelay, cancellationToken);
                foreach (var file in retry)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    retried++;
                    var second = await ProbeCoreAsync(file.FullPath, sandbox, cancellationToken, file, parser =>
                    {
                        Interlocked.Add(ref parsingTicks, parser.Ticks);
                        Interlocked.Increment(ref parsed);
                    }, _timeout * 2);
                    if (second.Status == MetadataProbeStatus.Available) recovered++;
                    // The second result stands either way and is not retried again.
                    results[file.FullPath] = second.Status == MetadataProbeStatus.Available ? second with { Transient = false } :
                        second with { Transient = false, Error = $"{second.Error} (after a retry)" };
                }
            }
        }
        finally { await Task.Run(sandbox.Dispose); }
        if (sandbox.CleanupWarnings.Count > 0)
            foreach (var path in results.Keys) results[path] = WithCleanupWarnings(results[path], sandbox.CleanupWarnings);
        LastBatchMetrics = new(candidates.Length, hits, parsed, setup, TimeSpan.FromTicks(parsingTicks), clock.Elapsed, retried, recovered);
        progress?.Report(new("Complete", null, completed, candidates.Length, clock.Elapsed));
        return results;
    }

    internal async Task<MediaMetadata> ProbeAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsAvailable) return new MediaMetadata(null, null, null, MetadataProbeStatus.Unavailable, "ffprobe was not found");
        try
        {
            var sandbox = await Task.Run(() => new WindowsProbeSandbox(_ffprobePath!, cancellationToken), cancellationToken);
            MediaMetadata result;
            try { result = await ProbeCoreAsync(path, sandbox, cancellationToken); }
            finally { await Task.Run(sandbox.Dispose); }
            return WithCleanupWarnings(result, sandbox.CleanupWarnings);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return new MediaMetadata(null, null, null, MetadataProbeStatus.Failed, "Metadata isolation failed: " + ex.Message); }
    }

    internal static MediaMetadata WithCleanupWarnings(MediaMetadata result, IReadOnlyList<string> warnings) =>
        warnings.Count == 0 ? result : result with
        {
            Error = string.Join("; ", new[] { result.Error }.Where(error => !string.IsNullOrWhiteSpace(error)).Concat(warnings))
        };

    private async Task<MediaMetadata> ProbeCoreAsync(string path, WindowsProbeSandbox sandbox, CancellationToken cancellationToken, VideoCandidate? scanSnapshot = null, Action<TimeSpan>? measured = null, TimeSpan? deadline = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsAvailable) return new MediaMetadata(null, null, null, MetadataProbeStatus.Unavailable, "ffprobe was not found");
        string key;
        FileStream? source = null;
        try
        {
            path = Path.GetFullPath(path);
            using var directories = FileSnapshot.PinDirectories(Path.GetDirectoryName(path)!);
            source = WindowsProbeSandbox.OpenReadOnlyMedia(path, allowWriters: true);
            // The parser reads this exact validated object, so a later path swap cannot
            // redirect it to other content.
            var expected = scanSnapshot ?? FileSnapshot.CaptureReadHandle(source.SafeFileHandle, path);
            FileSnapshot.ValidateReadHandle(source.SafeFileHandle, expected);
            key = SnapshotCacheKey(expected);
        }
        catch (FileChangedException ex)
        {
            source?.Dispose();
            return new MediaMetadata(null, null, null, MetadataProbeStatus.Failed, ex.Message);
        }
        catch (Exception ex)
        {
            source?.Dispose();
            return new MediaMetadata(null, null, null, MetadataProbeStatus.Failed, ex.Message, Transient: IsSharingViolation(ex));
        }
        using var input = source;
        if (_cache.TryGetValue(key, out var cached)) return cached;

        SandboxedProcess? isolated = null;
        Process? process = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var parsingClock = Stopwatch.StartNew();
        try
        {
            isolated = sandbox.Start(["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height:format=duration", "-of", "json", "-protocol_whitelist", "fd", "-i", "fd:"],
                input.SafeFileHandle);
            process = isolated.Process;
            ActiveProcesses[path] = process.Id;
            timeout.CancelAfter(deadline ?? _timeout);
            var outputTask = ReadBoundedAsync(isolated.StandardOutput, 1024 * 1024, timeout);
            var errorTask = ReadBoundedAsync(isolated.StandardError, 64 * 1024, timeout);
            await Task.WhenAll(process.WaitForExitAsync(timeout.Token), outputTask, errorTask);
            var output = await outputTask;
            var error = await errorTask;
            var result = process.ExitCode == 0 ? Parse(output) : new MediaMetadata(null, null, null, MetadataProbeStatus.Failed, error.Trim());
            parsingClock.Stop();
            isolated.Dispose();
            isolated = null;
            // Only successful results are cached: a failure says nothing lasting about an
            // unchanged file, and the next scan should try again.
            if (result.Status == MetadataProbeStatus.Available) _cache.Add(key, result);
            return result;
        }
        catch (OperationCanceledException)
        {
            if (process is not null) await StopProcessAsync(process);
            cancellationToken.ThrowIfCancellationRequested();
            return new MediaMetadata(null, null, null, MetadataProbeStatus.TimedOut, "ffprobe timed out", Transient: true);
        }
        catch (InvalidDataException ex)
        {
            timeout.Cancel();
            if (process is not null) await StopProcessAsync(process);
            return new MediaMetadata(null, null, null, MetadataProbeStatus.Failed, ex.Message);
        }
        catch (Exception ex)
        {
            timeout.Cancel();
            if (process is not null) await StopProcessAsync(process);
            // The parser could not be started: likely the machine, not the file.
            return new MediaMetadata(null, null, null, MetadataProbeStatus.Failed, ex.Message, Transient: process is null);
        }
        finally
        {
            parsingClock.Stop();
            measured?.Invoke(parsingClock.Elapsed);
            ActiveProcesses.TryRemove(path, out _);
            isolated?.Dispose();
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int limit, CancellationTokenSource cancellation)
    {
        var result = new StringBuilder();
        var buffer = new char[4096];
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(), cancellation.Token);
            if (count == 0) return result.ToString();
            if (result.Length + count > limit)
            {
                cancellation.Cancel();
                throw new InvalidDataException("ffprobe output exceeded the safety limit.");
            }
            result.Append(buffer, 0, count);
        }
    }

    private static async Task StopProcessAsync(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException) { }
    }

    // 32 = ERROR_SHARING_VIOLATION, 33 = ERROR_LOCK_VIOLATION: another program has the file for
    // now. The code is on the IOException itself or on the Win32Exception it wraps.
    internal static bool IsSharingViolation(Exception ex) => ex is IOException &&
        ((ex.HResult & 0xffff) is 32 or 33 || ex.InnerException is System.ComponentModel.Win32Exception { NativeErrorCode: 32 or 33 });

    internal static MediaMetadata Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            int? width = null, height = null;
            if (root.TryGetProperty("streams", out var streams) && streams.GetArrayLength() > 0)
            {
                var stream = streams[0];
                if (stream.TryGetProperty("width", out var widthElement)) width = widthElement.GetInt32();
                if (stream.TryGetProperty("height", out var heightElement)) height = heightElement.GetInt32();
            }
            TimeSpan? duration = null;
            if (root.TryGetProperty("format", out var format) && format.TryGetProperty("duration", out var durationElement) &&
                double.TryParse(durationElement.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
                duration = TimeSpan.FromMilliseconds(Math.Round(seconds * 1000, MidpointRounding.AwayFromZero));
            return duration >= TimeSpan.Zero && width > 0 && height > 0
                ? new MediaMetadata(duration, width, height, MetadataProbeStatus.Available)
                : new MediaMetadata(duration, width, height, MetadataProbeStatus.Failed, "Required metadata was missing");
        }
        catch (Exception ex) { return new MediaMetadata(null, null, null, MetadataProbeStatus.Failed, ex.Message); }
    }

    internal static string CreateCacheKey(FileInfo info)
    {
        using var directories = FileSnapshot.PinDirectories(info.DirectoryName!);
        using var source = WindowsProbeSandbox.OpenReadOnlyMedia(info.FullName);
        return SnapshotCacheKey(FileSnapshot.CaptureReadHandle(source.SafeFileHandle, info.FullName));
    }

    private static string SnapshotCacheKey(VideoCandidate snapshot) =>
        $"{snapshot.FullPath}|{snapshot.Size}|{snapshot.CreationTimeUtc!.Value.Ticks}|{snapshot.LastWriteTimeUtc!.Value.Ticks}|{snapshot.FileIdentity}";

    private static string? ResolveFfprobePath()
    {
        var overridePath = Environment.GetEnvironmentVariable("FFPROBE_PATH");
        if (!string.IsNullOrWhiteSpace(overridePath)) return overridePath;
        return Path.Combine(AppContext.BaseDirectory, "tools", "ffprobe.exe");
    }
}
