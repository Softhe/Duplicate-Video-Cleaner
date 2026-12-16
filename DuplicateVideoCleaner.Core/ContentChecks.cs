using System.Diagnostics;

namespace DuplicateVideoCleaner;

internal sealed record ContentCheckSummary(int Compared, int Identical, int Different, int Failed, int Changed,
    ContentVerifierCounters Work, TimeSpan Elapsed)
{
    internal string Describe() =>
        $"{Identical} of {Compared} same-size suggestion(s) are identical; {Different} differ; {Failed} could not be read; {Changed} changed since the scan. " +
        $"Read {DisplayBytes(Work.BytesRead)}; {Work.HashesComputed} full hash(es), {Work.HashCacheHits} reused. {Elapsed.TotalSeconds:0.0}s.";

    internal ContentCheckSummary Add(ContentCheckSummary other) => new(Compared + other.Compared, Identical + other.Identical,
        Different + other.Different, Failed + other.Failed, Changed + other.Changed,
        new(Work.BytesRead + other.Work.BytesRead, Work.HashesComputed + other.Work.HashesComputed, Work.HashCacheHits + other.Work.HashCacheHits),
        Elapsed + other.Elapsed);

    private static string DisplayBytes(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" :
        bytes >= 1L << 20 ? $"{bytes / (double)(1L << 20):0.0} MB" : $"{bytes / 1024.0:0.0} KB";
}

// Compares the bytes of removal suggestions with the file they are compared with, when the user
// asked for verification. Every suggestion that could be an exact copy (same size as its
// reference) ends Identical, Different, Failed (unreadable; a retry may help) or Changed (no
// longer matches the scan). Others are NotApplicable.
internal static class ContentChecks
{
    internal static VideoCandidate ReferenceOf(ReviewedVideo video, DuplicateGroup group) => video.ComparisonReference ?? group.SuggestedKeep;

    // Marks what needs comparing, then compares it. With retryOnly, only Pending and Failed files are compared.
    internal static async Task<ContentCheckSummary> VerifyAsync(IReadOnlyList<DuplicateGroup> groups, IDictionary<string, ReviewedVideo> reviewed,
        Action<string>? status, CancellationToken cancellationToken, bool retryOnly = false)
    {
        var pairs = new List<(ReviewedVideo Video, VideoCandidate Reference)>();
        foreach (var group in groups)
            foreach (var file in group.Files)
            {
                var video = reviewed[file.FullPath];
                var reference = ReferenceOf(video, group);
                var expected = video.SuggestRemoval && reference.Size == file.Size && !ReferenceEquals(reference, file) &&
                    !string.Equals(reference.FullPath, file.FullPath, StringComparison.OrdinalIgnoreCase);
                if (retryOnly)
                {
                    if (expected && video.Content is ContentVerification.Pending or ContentVerification.Failed) pairs.Add((video, reference));
                    continue;
                }
                if (expected)
                {
                    // Pending until compared: a cancelled pass must not leave a file that looks unchecked
                    // (and could be ticked) or keep a result from an earlier comparison.
                    pairs.Add((video, reference));
                    reviewed[file.FullPath] = video with { Content = ContentVerification.Pending, ContentComparedWith = null, ContentError = null };
                }
                else reviewed[file.FullPath] = video with { Content = ContentVerification.NotApplicable, ContentComparedWith = null, ContentError = null };
            }
        int identical = 0, different = 0, failed = 0, changed = 0;
        var verifier = new ContentVerifier();
        var clock = Stopwatch.StartNew();
        for (var index = 0; index < pairs.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            status?.Invoke($"Verifying content: {index}/{pairs.Count} files…");
            var (video, reference) = pairs[index];
            ContentVerification outcome;
            string? error = null;
            try
            {
                var same = await Task.Run(() => verifier.AreIdentical(video.Candidate, reference, cancellationToken), cancellationToken);
                outcome = same ? ContentVerification.Identical : ContentVerification.Different;
            }
            catch (FileChangedException ex)
            {
                outcome = ContentVerification.Changed;
                error = ex.Path.Equals(video.Candidate.FullPath, StringComparison.OrdinalIgnoreCase) ? ex.Message : $"The file it is compared with changed: {reference.RelativePath}";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                outcome = ContentVerification.Failed;
                error = ex.Message;
            }
            switch (outcome)
            {
                case ContentVerification.Identical: identical++; break;
                case ContentVerification.Different: different++; break;
                case ContentVerification.Changed: changed++; break;
                default: failed++; break;
            }
            var compared = video with { Content = outcome, ContentComparedWith = reference.FullPath, ContentError = error };
            reviewed[video.Candidate.FullPath] = compared with
            {
                Confidence = ConfidenceEvaluator.Assess(compared, reference, reviewed[reference.FullPath].Metadata)
            };
        }
        return new ContentCheckSummary(pairs.Count, identical, different, failed, changed, verifier.Counters, clock.Elapsed);
    }
}
