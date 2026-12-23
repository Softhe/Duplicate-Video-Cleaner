using DuplicateVideoCleaner.ViewModels;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static DuplicateVideoCleaner.UiTests.WpfTestHost;

namespace DuplicateVideoCleaner.UiTests;

// Regressions found in the 2026-12-23 audit (docs/analysis/AUDIT-2026-12-23.md).
[TestClass]
[DoNotParallelize]
public sealed class AuditRegressionTests
{
    // An exception in an async command reaches the dispatcher and ends the app.
    [TestMethod]
    public void AnUnexpectedErrorWhileRetryingChecksIsReported()
    {
        RunWithWorkspace(async (main, root) =>
        {
            // Path APIs throw ArgumentException, not IOException, for this name.
            Load(main, root, "unreadable\0.mp4", ContentVerification.Failed);
            await main.Review.RetryChecksAsync();
            StringAssert.Contains(main.Review.Status, "stopped");
            Assert.IsFalse(main.IsBusy);
            Assert.IsTrue(main.Workspace.HasResults, "The review must survive a failed retry.");
        });
    }

    [TestMethod]
    public void AChangedFileIsNotLabelledAsUnmatched()
    {
        RunWithWorkspace((main, root) =>
        {
            Load(main, root, "copy.mp4", ContentVerification.Changed);
            var row = main.Review.SelectedGroup!.Files.Single(file => file.Name == "copy.mp4");
            Assert.IsFalse(row.CanSelect);
            Assert.AreEqual("Changed since scan", row.CannotSelectText);
            return Task.CompletedTask;
        });
    }

    // The metadata bar must not stay at 100 % while content is verified.
    [TestMethod]
    public void ProgressIsIndeterminateAgainAfterMetadata()
    {
        RunWithWorkspace(async (main, _) =>
        {
            IScanProgress progress = main.Scan;
            var latest = new LatestMetadataProgress();
            latest.Report(new MetadataProgress("Complete", "clip.mp4", 2, 2, TimeSpan.Zero));
            progress.MetadataStarted(latest);
            await WaitUntil(() => !main.Scan.ProgressIndeterminate, "Metadata progress was not shown.");
            progress.MetadataFinished();
            Assert.IsTrue(main.Scan.ProgressIndeterminate);
            Assert.AreEqual(string.Empty, main.Scan.CurrentFile);
        });
    }

    // The window's Ctrl+1–3 shortcuts are outside the area a dialog disables.
    [TestMethod]
    public void NavigationWaitsForAnOpenDialog()
    {
        RunWithWorkspace(async (main, _) =>
        {
            var dialog = new DialogViewModel("Title", "Message");
            var shown = main.ShowDialogAsync(dialog);
            Assert.IsFalse(main.NavigateCommand.CanExecute("Activity"));
            dialog.Complete(false);
            await shown;
            Assert.IsTrue(main.NavigateCommand.CanExecute("Activity"));
        });
    }

    // "C:" alone means the current directory of that drive, not its root.
    [TestMethod]
    public void ABareDriveLetterMeansTheDriveRoot()
    {
        Assert.AreEqual(@"Q:\", ScanViewModel.NormalizeFolder(" Q: "));
        Assert.AreEqual(@"Q:\Clips", ScanViewModel.NormalizeFolder("\"Q:\\Clips\""), "Explorer's Copy as path adds quotes.");
        Assert.AreEqual(@"\\server\share", ScanViewModel.NormalizeFolder(@"\\server\share"));
        Assert.AreEqual(string.Empty, ScanViewModel.NormalizeFolder("  "));
    }

    private static void Load(MainViewModel main, string root, string copyName, ContentVerification content)
    {
        var time = new DateTime(2026, 1, 1, 10, 0, 0);
        var keeper = new VideoCandidate(Path.Combine(root, "2026-01-01 10-00-00 first.mp4"), "2026-01-01 10-00-00 first.mp4", time, TimestampSource.FileName, 3);
        var copy = new VideoCandidate(root + "\\" + copyName, copyName, time.AddSeconds(1), TimestampSource.FileName, 3);
        var metadata = new MediaMetadata(null, null, null, MetadataProbeStatus.Unavailable);
        var group = new DuplicateGroup(1, [keeper, copy], keeper);
        main.Workspace.Load(new ScanContext(root, 60, KeepMode.Oldest, false, VerifyContent: true), [group],
            new Dictionary<string, ReviewedVideo>(StringComparer.OrdinalIgnoreCase)
            {
                [keeper.FullPath] = new(keeper, metadata, DuplicateConfidence.Unknown, true),
                [copy.FullPath] = new(copy, metadata, DuplicateConfidence.Unknown, false) { Content = content, ContentComparedWith = keeper.FullPath }
            }, []);
        main.Review.Reload();
    }
}
