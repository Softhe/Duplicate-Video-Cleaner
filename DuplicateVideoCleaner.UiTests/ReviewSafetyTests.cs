using System.ComponentModel;
using DuplicateVideoCleaner.ViewModels;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static DuplicateVideoCleaner.UiTests.WpfTestHost;

namespace DuplicateVideoCleaner.UiTests;

// Review behaviour added in 1.3.0: selection policies, actions versus suggestions, stable group
// identity, incremental refreshes, bounded rows, filters, undo and the stronger confirmation.
[TestClass]
[DoNotParallelize]
public sealed class ReviewSafetyTests
{
    [TestMethod]
    public void ConservativeDefaultLeavesUncomparedSuggestionsUnticked()
    {
        RunWithWorkspace(async (main, root) =>
        {
            Assert.AreEqual(AutoSelection.Conservative, new AppSettings().AutoSelection, "Conservative must be the default.");
            await main.Scan.ScanAsync();
            Assert.AreEqual("Nothing selected", main.Review.SelectionTotal);
            StringAssert.Contains(main.Review.Status, "weaker suggestion(s) were not ticked");
            var group = main.Review.SelectedGroup!;
            var suggestion = group.Files.Single(file => file.Role == "Remove");
            Assert.AreEqual("Keep", suggestion.ActionKey, "An unticked suggestion is kept.");
            Assert.AreEqual("Not compared", suggestion.EvidenceLabel);
            StringAssert.Contains(suggestion.OverrideText!, "Suggested for removal");
            main.Review.SelectSuggestedCommand.Execute(null);
            Assert.AreEqual("Nothing selected", main.Review.SelectionTotal, "Global Suggested follows the policy.");
            group.SelectSuggestedCommand.Execute(null);
            Assert.AreEqual(1, group.SelectedCount, "The group's own Suggested ticks its weaker suggestions.");
            Assert.AreEqual("Remove", suggestion.ActionKey);
            Assert.IsFalse(suggestion.IsOverride);
        }, policy: AutoSelection.Conservative);
    }

    // Same size, different bytes: never ticked, labelled, and called out in the confirmation.
    [TestMethod]
    public void DifferentContentIsWarnedAboutUnderTheTimestampPolicy()
    {
        RunWithWorkspace(async (main, root) =>
        {
            main.Scan.VerifyContent = true;
            await main.Scan.ScanAsync();
            var second = Path.Combine(root, "2026-01-01 10-00-01 second.mp4");
            Assert.AreEqual(ContentVerification.Different, main.Workspace.Reviewed[second].Content);
            Assert.AreEqual("Nothing selected", main.Review.SelectionTotal, "Different content was ticked under the timestamp policy.");
            Assert.IsTrue(main.Review.SelectedGroup!.NeedsAttention);
            var row = main.Review.SelectedGroup.Files.Single(file => file.Role == "Remove");
            row.IsSelected = true;
            var dialog = main.Review.CreateRemovalConfirmation(main.Workspace.SelectedFiles());
            StringAssert.Contains(dialog.Warning!, "have different content from the file they were compared with");
            Assert.IsFalse(main.Review.HasRetryableChecks, "Nothing failed, so there is nothing to retry.");
        }, policy: AutoSelection.TimestampBased);
    }

    // A check that could not read a file is shown, warned about, and retried from Review.
    [TestMethod]
    public void FailedContentCheckCanBeRetriedFromReview()
    {
        RunWithWorkspace(async (main, root) =>
        {
            var second = Path.Combine(root, "2026-01-01 10-00-01 second.mp4");
            main.Scan.VerifyContent = true;
            using (var held = new FileStream(second, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            {
                held.Lock(0, held.Length);
                await main.Scan.ScanAsync();
            }
            Assert.AreEqual(ContentVerification.Failed, main.Workspace.Reviewed[second].Content);
            var row = main.Review.SelectedGroup!.Files.Single(file => file.Role == "Remove");
            Assert.AreEqual("Verification failed", row.EvidenceLabel);
            Assert.IsTrue(main.Review.HasRetryableChecks);
            Assert.AreEqual("Retry checks (1)", main.Review.RetryChecksText);
            Assert.IsTrue(main.Review.RetryChecksCommand.CanExecute(null));
            row.IsSelected = true;
            main.Review.PermanentDeletion = true;
            var dialog = main.Review.CreateRemovalConfirmation(main.Workspace.SelectedFiles());
            StringAssert.Contains(dialog.Warning!, "could not have their content verified");
            Assert.IsNotNull(dialog.Acknowledgement, "Permanent deletion with an unverified file needs acknowledgement.");
            StringAssert.Contains(dialog.Message, "will be freed (an estimate");
            await main.Review.RetryChecksAsync();
            StringAssert.Contains(main.Review.Status, "Retried checks");
            Assert.AreEqual(ContentVerification.Different, main.Workspace.Reviewed[second].Content);
            Assert.IsFalse(main.Review.HasRetryableChecks);
            Assert.AreEqual(1, main.Workspace.SelectedCount, "Retrying checks must not change the selection.");
            Assert.IsFalse(main.IsBusy);
        }, policy: AutoSelection.TimestampBased);
    }

    // Deleting one name of a hard-linked file frees nothing; the confirmation says so.
    [TestMethod]
    public void PermanentDeletionOfAHardLinkPromisesNoSpace()
    {
        RunWithWorkspace(async (main, root) =>
        {
            await main.Scan.ScanAsync();
            var second = Path.Combine(root, "2026-01-01 10-00-01 second.mp4");
            Assert.IsTrue(CreateHardLink(Path.Combine(root, "elsewhere.bin"), second, IntPtr.Zero), "Hard link could not be created.");
            main.Review.PermanentDeletion = true;
            var dialog = main.Review.CreateRemovalConfirmation(main.Workspace.SelectedFiles());
            StringAssert.Contains(dialog.Warning!, "other hard links");
            StringAssert.Contains(dialog.Warning!, "frees no space");
            StringAssert.Contains(main.Review.SpaceNote, "up to about");
        }, policy: AutoSelection.TimestampBased);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, EntryPoint = "CreateHardLinkW")]
    private static extern bool CreateHardLink(string link, string existing, IntPtr security);

    [TestMethod]
    public void BadgeShowsTheActionAndWarnsWhenTheKeeperIsSelected()
    {
        Run(() =>
        {
            var main = ReviewModelTests.CreateMain(out _);
            Populate(main, CreateGroups(1, 3));
            var rows = main.Review.SelectedGroup!.Files;
            var keeper = rows.Single(row => row.Role == "Keep");
            Assert.AreEqual("Keep", keeper.ActionKey);
            Assert.AreEqual("", keeper.ActionGlyph);
            keeper.IsSelected = true;
            Assert.AreEqual("Keep", keeper.Role, "The suggestion does not change with the selection.");
            Assert.AreEqual("Remove", keeper.ActionKey);
            Assert.AreEqual("REMOVE", keeper.ActionText);
            Assert.IsTrue(keeper.IsKeeperOverride);
            StringAssert.Contains(keeper.OverrideText!, "suggested keeper");
            Assert.IsTrue(main.Review.SelectedGroup.KeeperSelected);
            keeper.IsSelected = false;
            Assert.IsNull(keeper.OverrideText);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void RemovalKeepsShowingTheSameGroupAfterRenumbering()
    {
        Run(() =>
        {
            var main = ReviewModelTests.CreateMain(out _);
            var groups = CreateGroups(4, 2);
            Populate(main, groups);
            main.Review.SelectedGroup = main.Review.Groups[2];
            // Removing a file of group 1 dissolves it, so group 3 becomes group 2.
            main.Workspace.Reconcile(new RemovalResult(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { groups[0].Files[1].FullPath }, []));
            main.Review.Reload();
            Assert.AreEqual(2, main.Review.SelectedGroup!.Number);
            Assert.AreEqual(groups[2].Files[0].FullPath, main.Review.SelectedGroup.Group.Files[0].FullPath, "A different recording was shown after removal.");

            // When the shown group itself dissolves, the group now in its place is shown.
            main.Workspace.Reconcile(new RemovalResult(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { groups[2].Files[1].FullPath }, []));
            main.Review.Reload();
            Assert.AreEqual(groups[3].Files[0].FullPath, main.Review.SelectedGroup!.Group.Files[0].FullPath);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void TogglingOneFileNotifiesOnlyThatRowAndItsGroup()
    {
        Run(() =>
        {
            var main = ReviewModelTests.CreateMain(out _);
            Populate(main, CreateGroups(3, 500));
            var group = main.Review.SelectedGroup!;
            var rows = group.Files;
            var otherGroup = main.Review.Groups[1];
            var notifications = 0;
            PropertyChangedEventHandler count = (_, _) => notifications++;
            foreach (var row in rows.Skip(1)) row.PropertyChanged += count;
            otherGroup.PropertyChanged += count;
            var groupChanges = new List<string?>();
            group.PropertyChanged += (_, e) => groupChanges.Add(e.PropertyName);
            rows[0].IsSelected = true;
            Assert.AreEqual(0, notifications, "Other rows or groups were refreshed by a single toggle.");
            CollectionAssert.Contains(groupChanges, nameof(GroupItemViewModel.SelectedCount));
            Assert.AreEqual("selected across 1 group · 1 not compared", main.Review.SelectionDetail);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void OnlyRecentlyShownGroupsKeepTheirRows()
    {
        Run(() =>
        {
            var main = ReviewModelTests.CreateMain(out _);
            Populate(main, CreateGroups(30, 2));
            foreach (var group in main.Review.Groups)
            {
                main.Review.SelectedGroup = group;
                _ = group.Files;
            }
            var built = main.Review.Groups.Count(group => group.FilesBuilt);
            Assert.IsTrue(built <= ReviewViewModel.MaxGroupsWithRows, $"{built} groups kept their rows.");
            Assert.IsTrue(main.Review.SelectedGroup!.FilesBuilt, "The shown group lost its rows.");
            main.Review.SelectAllCommand.Execute(null);
            main.Review.SelectedGroup = main.Review.Groups[0];
            Assert.IsTrue(main.Review.Groups[0].Files.All(row => row.IsSelected), "Rebuilt rows lost the selection.");
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void ThumbnailSettingDoesNotRebuildTheReview()
    {
        Run(() =>
        {
            var provider = new CountingThumbnails();
            var main = ReviewModelTests.CreateMain(out _);
            main.Review.Thumbnails = provider;
            Populate(main, CreateGroups(3, 2));
            var group = main.Review.SelectedGroup!;
            var row = group.Files[0];
            _ = row.Thumbnail;
            Assert.AreEqual(1, provider.Requests);
            main.ShowThumbnails = false;
            Assert.AreSame(group, main.Review.SelectedGroup, "Turning thumbnails off rebuilt the review.");
            Assert.AreSame(row, group.Files[0]);
            Assert.IsFalse(main.Review.ShowThumbnails);
            Assert.IsNull(row.Thumbnail);
            Assert.AreEqual(1, provider.Requests, "A row asked for a thumbnail while they are off.");
            main.ShowThumbnails = true;
            _ = row.Thumbnail;
            Assert.AreEqual(2, provider.Requests, "Turning thumbnails on did not ask again.");
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void SearchFilterAndUnreviewedNavigation()
    {
        Run(() =>
        {
            var main = ReviewModelTests.CreateMain(out _);
            Populate(main, CreateGroups(5, 2));
            Assert.AreEqual("1 of 5 groups reviewed", main.Review.ListSummary);
            main.Review.SearchText = "group-4-file";
            Assert.AreEqual(4, main.Review.Groups.Single().Number);
            Assert.AreSame(main.Review.Groups[0], main.Review.SelectedGroup);
            Assert.AreEqual("Showing 1 of 5 groups", main.Review.ListSummary);
            main.Review.SearchText = "no such file";
            Assert.IsTrue(main.Review.HasNoMatches);
            Assert.IsNull(main.Review.SelectedGroup);
            main.Review.ClearFilterCommand.Execute(null);
            Assert.AreEqual(5, main.Review.Groups.Count);

            // Groups 1 and 4 have been shown, so they count as reviewed.
            main.Review.SelectedGroup = main.Review.Groups[0];
            main.Review.NextUnreviewedCommand.Execute(null);
            Assert.AreEqual(2, main.Review.SelectedGroup!.Number);
            main.Review.NextUnreviewedCommand.Execute(null);
            Assert.AreEqual(3, main.Review.SelectedGroup!.Number);
            main.Review.NextUnreviewedCommand.Execute(null);
            Assert.AreEqual(5, main.Review.SelectedGroup!.Number, "Reviewed group 4 was not skipped.");
            main.Review.NextUnreviewedCommand.Execute(null);
            StringAssert.Contains(main.Review.Status, "Every shown group has been reviewed");
            Assert.AreEqual(5, main.Review.SelectedGroup!.Number);

            // Every group is reviewed now, so the unreviewed filter is empty.
            main.Review.FilterIndex = (int)ReviewFilter.Unreviewed;
            Assert.IsTrue(main.Review.HasNoMatches);
            main.Review.FilterIndex = (int)ReviewFilter.All;

            main.Review.Groups[1].Files[1].IsSelected = true;
            main.Review.FilterIndex = (int)ReviewFilter.WithSelection;
            Assert.AreEqual(2, main.Review.Groups.Single().Number);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void UndoAndRedoRestoreSelectionsInTheView()
    {
        Run(() =>
        {
            var main = ReviewModelTests.CreateMain(out _);
            Populate(main, CreateGroups(2, 2));
            Assert.IsFalse(main.Review.UndoCommand.CanExecute(null));
            main.Review.SelectAllCommand.Execute(null);
            Assert.AreEqual("4 files · 4 B", main.Review.SelectionTotal);
            Assert.IsTrue(main.Review.UndoCommand.CanExecute(null));
            main.Review.UndoCommand.Execute(null);
            Assert.AreEqual("Nothing selected", main.Review.SelectionTotal);
            Assert.IsFalse(main.Review.SelectedGroup!.Files[0].IsSelected, "Rows were not refreshed after undo.");
            main.Review.RedoCommand.Execute(null);
            Assert.AreEqual("4 files · 4 B", main.Review.SelectionTotal);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void ConfirmationNeedsAcknowledgementWhenNoCopyRemains()
    {
        Run(() =>
        {
            var main = ReviewModelTests.CreateMain(out _);
            Populate(main, CreateGroups(2, 2));
            main.Review.Groups[0].Files[1].IsSelected = true;
            var dialog = main.Review.CreateRemovalConfirmation(main.Workspace.SelectedFiles());
            Assert.IsNull(dialog.Acknowledgement, "A recoverable removal with a remaining copy needs no acknowledgement.");
            Assert.IsTrue(dialog.PrimaryCommand.CanExecute(null));
            StringAssert.Contains(dialog.Warning!, "could not be compared");
            Assert.AreEqual("1 not compared", dialog.Facts.Single(fact => fact.Label == "Evidence").Value);

            main.Review.SelectAllCommand.Execute(null);
            Assert.AreEqual("2 groups will have no remaining copy", main.Review.SelectionWarning);
            dialog = main.Review.CreateRemovalConfirmation(main.Workspace.SelectedFiles());
            StringAssert.Contains(dialog.Warning!, "No file will remain");
            StringAssert.Contains(dialog.Warning!, "2 suggested keepers are selected");
            Assert.IsInstanceOfType<System.Collections.IList>(dialog.ListItems, "The list must be indexable for virtualisation.");
            Assert.AreEqual(4, dialog.ListItems.Count);
            Assert.IsFalse(dialog.PrimaryCommand.CanExecute(null), "Removing every copy must be acknowledged first.");
            dialog.IsAcknowledged = true;
            Assert.IsTrue(dialog.PrimaryCommand.CanExecute(null));

            main.Review.PermanentDeletion = true;
            Assert.AreEqual("Frees up to about 4 B on disk", main.Review.SpaceNote);
            main.Review.Groups[0].ClearCommand.Execute(null);
            main.Review.Groups[1].ClearCommand.Execute(null);
            main.Review.Groups[1].Files[1].IsSelected = true;
            dialog = main.Review.CreateRemovalConfirmation(main.Workspace.SelectedFiles());
            Assert.IsNotNull(dialog.Acknowledgement, "Permanent deletion with warnings needs an acknowledgement.");
            Assert.AreEqual(DialogTone.Critical, dialog.WarningTone);
            main.Review.PermanentDeletion = false;
            Assert.AreEqual("Recovery frees no disk space until it is emptied", main.Review.SpaceNote);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void ChainedGroupLongerThanTheWindowIsFlagged()
    {
        Run(() =>
        {
            var files = Enumerable.Range(0, 4).Select(index => new VideoCandidate(Path.Combine(Path.GetTempPath(), $"chain-{index}.mp4"), $"chain-{index}.mp4",
                new DateTime(2026, 1, 1, 10, 0, 0).AddSeconds(index * 50), TimestampSource.FileName, 1)).ToArray();
            var main = ReviewModelTests.CreateMain(out _);
            Populate(main, [new DuplicateGroup(1, files, files[0])], new ScanContext(Path.GetTempPath(), 60, KeepMode.Oldest, false, Grouping: GroupingMode.Chained));
            var group = main.Review.SelectedGroup!;
            Assert.IsTrue(group.ExceedsWindow);
            StringAssert.Contains(group.SpanWarning!, "Spans 2:30, longer than the 60 s window");
            Assert.IsTrue(group.NeedsAttention);
            StringAssert.Contains(main.Review.Summary, "chained window");
            main.Review.FilterIndex = (int)ReviewFilter.LongerThanWindow;
            Assert.AreEqual(1, main.Review.Groups.Count);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void ScanOptionsAreSavedAndUsedForTheNextScan()
    {
        RunWithWorkspace(async (main, root) =>
        {
            main.Scan.Grouping = GroupingMode.Chained;
            main.Scan.KeepMode = KeepMode.BestQuality;
            main.Scan.VerifyContent = true;
            main.Scan.AutoSelection = AutoSelection.Balanced;
            Assert.IsFalse(main.Scan.KeepNewest || main.Scan.KeepOldest);
            StringAssert.Contains(main.Scan.KeepModeHint, "Highest resolution");
            await main.Scan.ScanAsync();
            Assert.AreEqual(new ScanContext(root, 60, KeepMode.BestQuality, false, false, GroupingMode.Chained, AutoSelection.Balanced, true) with { Root = main.Workspace.Context!.Root },
                main.Workspace.Context);
            await WaitUntil(() => new SettingsService(Path.Combine(root, "settings.json")).Load() is
                { Grouping: GroupingMode.Chained, KeepMode: KeepMode.BestQuality, VerifyContent: true, AutoSelection: AutoSelection.Balanced },
                "The scan options were not saved.");
            StringAssert.Contains(main.Review.SelectedGroup!.Files.Single(file => file.IsReference).RoleNote, "best quality in group");
        });
    }

    private sealed class CountingThumbnails : IThumbnailProvider
    {
        internal int Requests { get; private set; }
        public bool Paused { get; set; }
        public bool Enabled { get; set; } = true;
        public System.Windows.Media.ImageSource? Request(VideoCandidate file, TimeSpan? duration, Action<System.Windows.Media.ImageSource> loaded)
        {
            Requests++;
            return null;
        }
        public void CancelPending() { }
    }

    private static IReadOnlyList<DuplicateGroup> CreateGroups(int count, int filesPerGroup) => Enumerable.Range(1, count).Select(number =>
    {
        var files = Enumerable.Range(0, filesPerGroup).Select(index => new VideoCandidate(
            Path.Combine(Path.GetTempPath(), $"group-{number}-file-{index}.mp4"), $"group-{number}-file-{index}.mp4",
            new DateTime(2026, 1, number).AddSeconds(index), TimestampSource.FileName, 1)).ToArray();
        return new DuplicateGroup(number, files, files[0]);
    }).ToArray();

    private static void Populate(MainViewModel main, IReadOnlyList<DuplicateGroup> groups, ScanContext? context = null)
    {
        var reviewed = new Dictionary<string, ReviewedVideo>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
            foreach (var file in group.Files)
                reviewed[file.FullPath] = new ReviewedVideo(file, new MediaMetadata(null, null, null, MetadataProbeStatus.Unavailable), DuplicateConfidence.Unknown, file == group.SuggestedKeep);
        main.Workspace.Load(context ?? new ScanContext(Path.GetTempPath(), 60, KeepMode.Oldest, false), groups, reviewed, []);
        main.Review.Reload();
        main.OnResultsChanged();
        main.Navigate(WorkspacePage.Review);
    }
}
