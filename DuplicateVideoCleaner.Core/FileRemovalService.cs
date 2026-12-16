namespace DuplicateVideoCleaner;

internal sealed record RemovalFailure(VideoCandidate File, string Error);
internal sealed record RemovalResult(IReadOnlySet<string> RemovedPaths, IReadOnlyList<RemovalFailure> Failures, string? AuditError = null);

// What a removal depends on. Survivors null: nothing needs to remain (the user confirmed that
// every copy goes). Otherwise at least one survivor must still match its scan snapshot; it is
// pinned against change while the file is removed, and the file is kept when none qualifies.
// Verified duplicates need identical bytes even when another survivor replaces the keeper.
internal sealed record RemovalPlanEntry(VideoCandidate File, IReadOnlyList<VideoCandidate>? Survivors = null, bool ProtectedSurvivor = false,
    bool RequireIdentical = false);

internal static class FileRemovalService
{
    // status receives "Removing file N of M…" lines, with a percentage while a verified copy is
    // compared with the file being kept (that comparison reads both files in full).
    internal static Task<RemovalResult> RemovePlannedAsync(IReadOnlyList<RemovalPlanEntry> plan, bool permanent, string logPath,
        IProgress<string>? status = null) =>
        RemovePlannedAsync(plan, permanent, logPath, DeleteFile, AppendLog, status);

    // Protected-match requirements only (no ordinary survivors), for callers without a review session.
    internal static Task<RemovalResult> RemoveReviewedAsync(IReadOnlyList<ReviewedVideo> videos, bool permanent, string logPath) =>
        RemoveReviewedAsync(videos, permanent, logPath, DeleteFile, AppendLog);

    internal static Task<RemovalResult> RemoveReviewedAsync(IReadOnlyList<ReviewedVideo> videos, bool permanent, string logPath,
        Action<VideoCandidate, bool> deleteFile, Action<string, string> appendLog) =>
        RemovePlannedAsync(videos.Select(video => video.RequiresProtectedMatch
            ? new RemovalPlanEntry(video.Candidate, (video.ProtectedMatches ?? []).Where(match => match.IsProtected).ToArray(), ProtectedSurvivor: true,
                RequireIdentical: video.Content == ContentVerification.Identical)
            : new RemovalPlanEntry(video.Candidate)).ToArray(), permanent, logPath, deleteFile, appendLog);

    internal static Task<RemovalResult> RemoveAsync(IReadOnlyList<VideoCandidate> files, bool permanent, string logPath) =>
        RemoveAsync(files, permanent, logPath, DeleteFile, AppendLog);

    internal static Task<RemovalResult> RemoveAsync(IReadOnlyList<VideoCandidate> files, bool permanent, string logPath,
        Action<VideoCandidate, bool> deleteFile, Action<string, string> appendLog) =>
        RemovePlannedAsync(files.Select(file => new RemovalPlanEntry(file)).ToArray(), permanent, logPath, deleteFile, appendLog);

    internal static Task<RemovalResult> RemovePlannedAsync(IReadOnlyList<RemovalPlanEntry> plan, bool permanent, string logPath,
        Action<VideoCandidate, bool> deleteFile, Action<string, string> appendLog, IProgress<string>? status = null)
    {
        var entries = plan.ToArray();
        var selected = entries.Select(entry => entry.File).ToArray();
        return Task.Run(() =>
        {
            var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var failures = new List<RemovalFailure>();
            string? auditError = null;
            for (var index = 0; index < selected.Length; index++)
            {
                var file = selected[index];
                var position = $"Removing file {index + 1} of {selected.Length}";
                status?.Report(position + "…");
                if (!TryLog($"DELETE ATTEMPT | {Describe(file)}"))
                {
                    AddSkipped(index);
                    break;
                }
                Exception? deletionError = null;
                try
                {
                    ValidateSnapshot(file);
                    Action<PinnedSurvivor>? verify = entries[index].RequireIdentical
                        ? pinned => pinned.RequireSameContent(file, status is null ? null
                            : percent => status.Report($"{position}: comparing it with the kept copy ({percent}%)…"))
                        : null;
                    using var survivor = entries[index].Survivors is { } survivors
                        ? OpenSurvivor(survivors, entries[index].ProtectedSurvivor, verify) : null;
                    deleteFile(file, permanent);
                    removed.Add(file.FullPath);
                }
                catch (Exception ex)
                {
                    deletionError = ex;
                    failures.Add(new RemovalFailure(file, ex.Message));
                }
                // Logging must not turn a completed deletion into a removal failure.
                var outcome = deletionError == null
                    ? $"DELETE SUCCESS | {Describe(file)}"
                    : $"DELETE FAILED | {Describe(file)} | {deletionError.Message}";
                if (!TryLog(outcome))
                {
                    AddSkipped(index + 1);
                    break;
                }
            }
            return new RemovalResult(removed, failures, auditError);

            string Describe(VideoCandidate file) => $"Mode={(permanent ? "Permanent" : "Recovery")} | {file.FullPath}";
            bool TryLog(string message)
            {
                try { appendLog(logPath, message); return true; }
                catch (Exception ex)
                {
                    auditError = $"Cleanup stopped because the audit log could not be written: {ex.Message}";
                    return false;
                }
            }
            void AddSkipped(int first)
            {
                for (var remaining = first; remaining < selected.Length; remaining++)
                    failures.Add(new RemovalFailure(selected[remaining], "Not removed because the audit log failed. Scan again before retrying."));
            }
        });
    }

    // With verify, a survivor counts only once verify accepts it; a survivor whose content differs
    // is released and the next one is tried.
    private static PinnedSurvivor OpenSurvivor(IReadOnlyList<VideoCandidate> survivors, bool protectedMatch, Action<PinnedSurvivor>? verify = null)
    {
        IOException? contentMismatch = null;
        foreach (var survivor in survivors)
        {
            PinnedSurvivor pinned;
            try { pinned = new PinnedSurvivor(survivor); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            if (verify is null) return pinned;
            try
            {
                verify(pinned);
                return pinned;
            }
            catch (ContentMismatchException ex)
            {
                pinned.Dispose();
                contentMismatch = ex;
            }
            catch
            {
                pinned.Dispose();
                throw;
            }
        }
        if (contentMismatch is not null) throw contentMismatch;
        if (protectedMatch)
            throw new IOException("No unchanged matching protected clip is available. The original was kept. Scan again before retrying.");
        var kept = survivors.Count == 1 ? $" ({survivors[0].RelativePath})" : survivors.Count > 1 ? $" (any of {survivors.Count} files)" : string.Empty;
        throw new IOException($"The copy that was going to be kept{kept} is missing or changed since the scan, so this file was kept too. Scan again before retrying.");
    }

    // A file that must remain while another is removed: its directories are pinned and it is
    // open without write or delete sharing, so it cannot be changed, moved or deleted meanwhile.
    private sealed class PinnedSurvivor : IDisposable
    {
        private readonly FileSnapshot.PinnedDirectories _directories;
        private readonly FileStream _source;

        internal VideoCandidate File { get; }

        // A copy proven identical at scan time must still be: a keeper rewritten in place with
        // its size and times restored passes the snapshot check but not this one.
        internal void RequireSameContent(VideoCandidate removing, Action<int>? percent = null)
        {
            using var stream = WindowsProbeSandbox.OpenReadOnlyMedia(removing.FullPath, allowDelete: true);
            FileSnapshot.ValidateReadHandle(stream.SafeFileHandle, removing);
            if (!ContentVerifier.StillIdentical(stream, _source, removing.Size, percent))
                throw new ContentMismatchException($"The copy being kept ({File.RelativePath}) no longer has the same content as this file, so this file was kept. Scan again before retrying.");
        }

        internal PinnedSurvivor(VideoCandidate file)
        {
            File = file;
            _directories = FileSnapshot.PinDirectories(Path.GetDirectoryName(Path.GetFullPath(file.FullPath))!);
            try
            {
                _source = WindowsProbeSandbox.OpenReadOnlyMedia(file.FullPath);
                try { FileSnapshot.ValidateReadHandle(_source.SafeFileHandle, file); }
                catch { _source.Dispose(); throw; }
            }
            catch { _directories.Dispose(); throw; }
        }

        public void Dispose()
        {
            _source.Dispose();
            _directories.Dispose();
        }
    }

    private static void ValidateSnapshot(VideoCandidate file)
    {
        if (file.IsProtected)
            throw new IOException("Protected clips (no recording date in the file name) cannot be removed.");
        if (file.CreationTimeUtc == null || file.LastWriteTimeUtc == null || file.FileIdentity == null)
            throw new IOException("The file has no scan snapshot. Scan again before removing it.");
        var current = new FileInfo(file.FullPath);
        current.Refresh();
        if (!current.Exists) throw new FileNotFoundException("The file no longer exists.", file.FullPath);
        if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The file is a symbolic link or reparse point and cannot be removed.");
        if (current.Length != file.Size || current.CreationTimeUtc != file.CreationTimeUtc || current.LastWriteTimeUtc != file.LastWriteTimeUtc ||
            FileSnapshot.GetIdentity(file.FullPath) != file.FileIdentity)
            throw new IOException("The file changed since the scan. Scan again before removing it.");
    }

    private static void DeleteFile(VideoCandidate file, bool permanent)
    {
        if (permanent) FileSnapshot.DeleteValidated(file);
        else RecoveryStore.MoveToRecovery(file);
    }

    private static void AppendLog(string path, string message)
    {
        using var directories = FileSnapshot.PinDirectories(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var stream = FileSnapshot.OpenAppendLog(path);
        using var writer = new StreamWriter(stream);
        writer.WriteLine($"{DateTimeOffset.Now:O} | {message.Replace("\r", "\\r").Replace("\n", "\\n")}");
        writer.Flush();
        stream.Flush(flushToDisk: true);
    }
}
