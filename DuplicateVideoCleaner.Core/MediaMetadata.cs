namespace DuplicateVideoCleaner;

internal enum MetadataProbeStatus { Available, Unavailable, Failed, TimedOut }

// Strongest evidence first: the group header shows the weakest (largest) value among its
// suggested removals. Unknown means the files could not be compared (metadata missing);
// Low means the metadata that was read differs.
internal enum DuplicateConfidence { Identical, High, Medium, Unknown, Low }

// Which suggested removals a scan (and the global "Suggested" button) ticks automatically.
// Every suggestion stays visible and can be ticked by hand whatever the policy.
internal enum AutoSelection
{
    // Verified identical content or matching duration, resolution and exact size.
    Conservative,
    // Also two of the three metadata attributes.
    Balanced,
    // Every timestamp suggestion, as in 1.2.0 and earlier.
    TimestampBased
}

// The outcome of comparing a file's bytes with the file it is compared with. Separate from
// metadata confidence: when the user asked for verification, its outcome decides whether a
// suggestion may be ticked automatically, whatever the metadata says.
internal enum ContentVerification
{
    // Verification was not requested for this scan.
    NotRequested,
    // Requested, but this file cannot be an exact copy (sizes differ) or is not a removal suggestion.
    NotApplicable,
    // Requested and expected, but not yet compared with the current reference (for example
    // after the keeper changed); a retry compares it.
    Pending,
    Identical,
    Different,
    // The bytes could not be read; a retry may succeed.
    Failed,
    // The file or its reference no longer matches the scan; only a new scan can help.
    Changed
}

internal sealed record MediaMetadata(
    TimeSpan? Duration,
    int? Width,
    int? Height,
    MetadataProbeStatus Status,
    string? Error = null,
    // A failure that may pass on a second try (a timeout, a sharing violation, a parser that
    // could not start). Such results are retried once and never cached.
    bool Transient = false)
{
    internal string DurationText => Duration is null ? "Unavailable" :
        FormattableString.Invariant($"{(long)Duration.Value.TotalHours:00}:{Duration.Value.Minutes:00}:{Duration.Value.Seconds:00}.{Duration.Value.Milliseconds:000}");
    internal string ResolutionText => Width is null || Height is null ? "Unavailable" : $"{Width}×{Height}";
    internal bool IsComplete => Status == MetadataProbeStatus.Available && Duration is not null && Width is not null && Height is not null;
    internal long Pixels => (long)(Width ?? 0) * (Height ?? 0);
}

internal sealed record ReviewedVideo(
    VideoCandidate Candidate,
    MediaMetadata Metadata,
    DuplicateConfidence Confidence,
    bool SuggestedKeep,
    bool RequiresProtectedMatch = false,
    IReadOnlyList<VideoCandidate>? ProtectedMatches = null,
    bool InProtectedGroup = false,
    VideoCandidate? OriginalKeeper = null,
    // Set by content verification: the outcome, and the path this file's bytes were compared
    // with. The outcome applies only while that file remains the reference.
    ContentVerification Content = ContentVerification.NotRequested,
    string? ContentComparedWith = null,
    string? ContentError = null)
{
    internal bool MatchesProtectedCopy => ProtectedMatches is { Count: > 0 };
    internal VideoCandidate? ProtectedReference => ProtectedMatches?.FirstOrDefault();
    // What Review compares this file with: its protected match, or the kept original
    // of its time window in a group with protected clips.
    internal VideoCandidate? ComparisonReference => ProtectedReference ?? OriginalKeeper;
    // A file that changed since the scan cannot be selected until a new scan.
    internal bool CanRemove => !Candidate.IsProtected && (!RequiresProtectedMatch || MatchesProtectedCopy) && Content != ContentVerification.Changed;
    internal bool SuggestRemoval => !SuggestedKeep && CanRemove;

    // True when verification was requested but did not prove this file identical: it was found
    // different, could not be read, changed, or still waits for a comparison.
    internal bool ContentUnproven => Content is ContentVerification.Different or ContentVerification.Failed
        or ContentVerification.Changed or ContentVerification.Pending;

    // A suggestion strong enough for the policy to tick it without the user. When verification
    // was requested, its outcome wins: proven copies are ticked, and files it found different
    // or could not check are left for the user under every policy.
    internal bool AutoSelect(AutoSelection policy) => SuggestRemoval && !ContentUnproven && (Content == ContentVerification.Identical || policy switch
    {
        AutoSelection.TimestampBased => true,
        AutoSelection.Balanced => Confidence <= DuplicateConfidence.Medium,
        _ => Confidence <= DuplicateConfidence.High
    });

    internal string RetentionText => Candidate.IsProtected ? "Protected clip (no recording date in its name)" :
        MatchesProtectedCopy ? $"Metadata match to protected clip: {ProtectedReference!.RelativePath}; duration, resolution and size match" :
        RequiresProtectedMatch ? "No metadata match to a protected clip and no other original in its time window; kept" :
        InProtectedGroup ? SuggestedKeep ? "Kept original of its time window" : $"Timestamp review against original: {OriginalKeeper?.RelativePath}" :
        "Standard timestamp review";

    // Short label for the content check, or null when no check applies.
    internal string? ContentLabel => Content switch
    {
        ContentVerification.Failed => "Verification failed",
        ContentVerification.Changed => "Changed since scan",
        ContentVerification.Pending => "Not verified",
        _ => null
    };

    // Plain-language evidence for this file against the file it is compared with.
    internal string EvidenceText => Content switch
    {
        ContentVerification.Failed => $"Content verification failed{(ContentError is { Length: > 0 } error ? $": {error.TrimEnd('.')}" : string.Empty)}. Not ticked automatically; retry the checks or review it yourself",
        ContentVerification.Changed => "This file or the file it is compared with changed since the scan. Scan again before removing it",
        ContentVerification.Pending => "Content not yet compared with the current keeper. Not ticked automatically; retry the checks to compare it",
        ContentVerification.Different => "Same size, but the content differs, so this may be a different recording. Not ticked automatically",
        _ => MetadataEvidenceText
    };

    private string MetadataEvidenceText => Confidence switch
    {
        DuplicateConfidence.Identical => "Identical content: every byte matches (SHA-256 verified)",
        DuplicateConfidence.High => "Duration, resolution and size match; content not verified",
        DuplicateConfidence.Medium => "Two of duration, resolution and size match",
        DuplicateConfidence.Unknown => Metadata.Status switch
        {
            MetadataProbeStatus.Unavailable => "Not compared: ffprobe was not found",
            MetadataProbeStatus.TimedOut => "Not compared: reading metadata timed out",
            _ when Metadata.Error is { Length: > 0 } error => $"Not compared: {error}",
            _ => "Not compared: metadata could not be read"
        },
        _ => "Duration, resolution or size differ; this may be a different recording"
    };
}

internal static class ConfidenceEvaluator
{
    internal static DuplicateConfidence? ForSuggestedRemovals(IEnumerable<ReviewedVideo> videos) =>
        videos.Where(video => video.SuggestRemoval).Select(video => (DuplicateConfidence?)video.Confidence).Max();

    internal static DuplicateConfidence Evaluate(VideoCandidate candidate, MediaMetadata metadata, VideoCandidate reference, MediaMetadata referenceMetadata)
    {
        if (!metadata.IsComplete || !referenceMetadata.IsComplete) return DuplicateConfidence.Unknown;

        var matches = 0;
        if (candidate.Size == reference.Size) matches++;
        if (metadata.Width == referenceMetadata.Width && metadata.Height == referenceMetadata.Height) matches++;
        if (NormalizeMilliseconds(metadata.Duration!.Value) == NormalizeMilliseconds(referenceMetadata.Duration!.Value)) matches++;
        return matches switch { 3 => DuplicateConfidence.High, 2 => DuplicateConfidence.Medium, _ => DuplicateConfidence.Low };
    }

    // Metadata confidence, refined by a content comparison against the same reference:
    // identical bytes are Identical and different bytes are Low (a different file), whatever
    // the metadata says. Other outcomes leave the metadata confidence.
    internal static DuplicateConfidence Assess(ReviewedVideo video, VideoCandidate reference, MediaMetadata referenceMetadata)
    {
        var confidence = Evaluate(video.Candidate, video.Metadata, reference, referenceMetadata);
        if (!string.Equals(video.ContentComparedWith, reference.FullPath, StringComparison.OrdinalIgnoreCase)) return confidence;
        return video.Content switch
        {
            ContentVerification.Identical => DuplicateConfidence.Identical,
            ContentVerification.Different => DuplicateConfidence.Low,
            _ => confidence
        };
    }

    // The content state after the file's reference may have changed (a new keeper after a
    // removal): a result for another file no longer applies. When verification was requested
    // and the new pair could be identical, the file waits for a comparison.
    internal static ReviewedVideo Rebase(ReviewedVideo video, VideoCandidate reference, bool verificationRequested)
    {
        if (!verificationRequested || video.Content == ContentVerification.Changed) return video;
        if (string.Equals(video.ContentComparedWith, reference.FullPath, StringComparison.OrdinalIgnoreCase)) return video;
        var expected = video.SuggestRemoval && video.Candidate.Size == reference.Size && !string.Equals(video.Candidate.FullPath, reference.FullPath, StringComparison.OrdinalIgnoreCase);
        return video with
        {
            Content = expected ? ContentVerification.Pending : ContentVerification.NotApplicable,
            ContentComparedWith = null,
            ContentError = null
        };
    }

    internal static long NormalizeMilliseconds(TimeSpan duration) => (long)Math.Round(duration.TotalMilliseconds, MidpointRounding.AwayFromZero);
}
