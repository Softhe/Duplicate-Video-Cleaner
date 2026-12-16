namespace DuplicateVideoCleaner;

internal sealed record ScanContext(string Root, int ThresholdSeconds, KeepMode KeepMode, bool IncludeSubfolders, bool ProtectUndated = false,
    GroupingMode Grouping = GroupingMode.Strict, AutoSelection AutoSelection = AutoSelection.Conservative, bool VerifyContent = false)
{
    internal string LogPath => Path.Combine(Root, "DuplicateCleanupLog.txt");
    internal string Description => $"{Root} · {ThresholdSeconds}s · Keep {KeepMode} · {(IncludeSubfolders ? "Including subfolders" : "Current folder only")}" +
        (ProtectUndated ? " · Protecting undated clips" : string.Empty);

    internal DryRunContext CreateDryRun(IReadOnlyList<DryRunRow> rows) =>
        new(Root, ThresholdSeconds, KeepMode, IncludeSubfolders, rows, ProtectUndated, Grouping, AutoSelection, VerifyContent);

    internal static string Describe(GroupingMode grouping) => grouping == GroupingMode.Chained ? "chained window" : "strict window";

    internal static string Describe(AutoSelection policy) => policy switch
    {
        AutoSelection.TimestampBased => "timestamp-based selection",
        AutoSelection.Balanced => "balanced selection",
        _ => "conservative selection"
    };
}
