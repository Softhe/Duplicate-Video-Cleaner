using System.Text.Json;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.Tools;
using FlaUI.Core.WindowsAPI;
using FlaUI.UIA3;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using AutomationApplication = FlaUI.Core.Application;

namespace DuplicateVideoCleaner.UiTests;

[TestClass]
[DoNotParallelize]
public sealed class InstalledVideoWorkflowTests
{
    [TestMethod]
    [Timeout(120000)]
    public void BundledVideoMetadataReachesReviewAndExport()
    {
        var executable = Environment.GetEnvironmentVariable("DVC_TEST_APP_PATH");
        if (string.IsNullOrWhiteSpace(executable))
            Assert.Inconclusive("Exact-payload acceptance requires DVC_TEST_APP_PATH. Release qualification must run this test explicitly.");
        var root = Path.Combine(Path.GetTempPath(), "dvc-installed-video-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var originalSettings = Environment.GetEnvironmentVariable("DVC_SETTINGS_PATH");
        var originalProbe = Environment.GetEnvironmentVariable("FFPROBE_PATH");
        AutomationApplication? application = null;
        try
        {
            Assert.IsTrue(File.Exists(Path.Combine(Path.GetDirectoryName(executable)!, "tools", "ffprobe.exe")), "Candidate must include bundled ffprobe.");
            var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "one-second.mp4");
            foreach (var name in new[] { "2026-01-01 10-00-00 first.mp4", "2026-01-01 10-00-01 second.mp4" })
                File.Copy(fixture, Path.Combine(root, name));
            Environment.SetEnvironmentVariable("DVC_SETTINGS_PATH", Path.Combine(root, "settings.json"));
            Environment.SetEnvironmentVariable("FFPROBE_PATH", null);
            application = AutomationApplication.Launch(executable);
            using var automation = new UIA3Automation();
            var window = application.GetMainWindow(automation, TimeSpan.FromSeconds(15)) ?? throw new AssertFailedException("Candidate window did not appear.");
            var session = new UiaSession(window, automation, application.ProcessId, nameof(BundledVideoMetadataReachesReviewAndExport));
            try
            {
            AutomationElement Find(string name) => UiaSession.Retry(() => window.FindFirstDescendant(cf => cf.ByName(name))) ?? throw new AssertFailedException($"Missing control: {name}. Visible: {session.Names()}");
            session.Phase("scan");
            Find("Video folder").Patterns.Value.Pattern.SetValue(root);
            Find("Scan videos").AsButton().Invoke();
            var group = Retry.WhileNull(() => UiaSession.Retry(() => window.FindFirstDescendant(cf => cf.ByName("Duplicate group 1"))), TimeSpan.FromSeconds(45)).Result;
            Assert.IsNotNull(group, "Candidate did not produce a review group with native probing enabled. Visible: " + session.Names());
            session.Phase("review");
            Assert.IsNotNull(UiaSession.Retry(() => window.FindFirstDescendant(cf => cf.ByName("Confidence: High confidence"))), "Matching files must be High confidence. Visible: " + session.Names());
            // One file row (list item) per video; attribute text inside a row carries its own name.
            var metadata = Retry.WhileEmpty(() => UiaSession.Retry(() => window.FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem)))
                    .Where(element => element.Name?.Contains("Duration 00:00:01.000", StringComparison.Ordinal) == true).ToArray(),
                TimeSpan.FromSeconds(10)).Result!;
            Assert.AreEqual(2, metadata.Length);
            foreach (var row in metadata) StringAssert.Contains(row.Name!, "Resolution 64×48");

            // Exercise the actual export action and standard Windows folder picker.
            session.Phase("export picker");
            Find("Export dry run").AsButton().Click();
            var picker = session.FindFolderPicker(TimeSpan.FromSeconds(20));
            UiaSession.Retry(() => { picker.Focus(); return true; });
            Keyboard.Press(VirtualKeyShort.CONTROL);
            try { Keyboard.Type(VirtualKeyShort.KEY_L); }
            finally { Keyboard.Release(VirtualKeyShort.CONTROL); }
            Keyboard.Type(root);
            Keyboard.Type(VirtualKeyShort.RETURN);
            var select = UiaSession.Retry(() => picker.FindFirstDescendant(cf => cf.ByControlType(ControlType.Button).And(cf.ByAutomationId("1")))
                ?? picker.FindFirstDescendant(cf => cf.ByControlType(ControlType.Button).And(cf.ByName("Select Folder"))));
            Assert.IsNotNull(select, "Folder picker confirmation button did not appear.");
            UiaSession.Retry(() => { select.AsButton().Invoke(); return true; });
            session.Phase("export files");
            var csv = Retry.WhileNull(() => Directory.EnumerateFiles(root, "DuplicateVideoDryRun-*.csv").FirstOrDefault(), TimeSpan.FromSeconds(15)).Result;
            Assert.IsNotNull(csv, "Actual export did not produce CSV.");
            Assert.IsTrue(Retry.WhileTrue(() => !Directory.EnumerateFiles(root, "DuplicateVideoDryRun-*.txt").Any(), TimeSpan.FromSeconds(10)).Success);
            var contents = File.ReadAllText(csv);
            Assert.AreEqual(3, contents.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
            StringAssert.Contains(contents, ",High,");
            StringAssert.Contains(contents, "64×48");
            Assert.AreEqual(2, Directory.EnumerateFiles(root, "*.mp4").Count(), "Acceptance must preserve its source videos.");
            var evidence = Environment.GetEnvironmentVariable("DVC_TEST_VIDEO_EVIDENCE");
            var phases = session.FinishPhases();
            if (!string.IsNullOrWhiteSpace(evidence))
                File.WriteAllText(evidence, JsonSerializer.Serialize(new { status = "passed", executable = Path.GetFullPath(executable), metadata = "64x48, 1 second, High", export = "CSV and text", sourceFilesPreserved = true, phases }));
            }
            catch (Exception ex) when (ex is not AssertInconclusiveException)
            {
                var saved = session.CaptureFailure(ex);
                throw new AssertFailedException($"{ex.Message} (screenshot and state: {saved}.png/.json)", ex);
            }
        }
        finally
        {
            if (application is not null)
            {
                try { application.Close(); }
                finally { if (!application.HasExited) application.Kill(); application.Dispose(); }
            }
            Environment.SetEnvironmentVariable("DVC_SETTINGS_PATH", originalSettings);
            Environment.SetEnvironmentVariable("FFPROBE_PATH", originalProbe);
            // The root is generated here and contains only this test's synthetic media.
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    // The exact payload verifies content, ticks only identical copies by default, and keeps a
    // selected copy when the file it was kept for changed after the scan.
    // Every auto-selection policy must leave a same-size file with different content unticked.
    [TestMethod]
    [Timeout(180000)]
    [DataRow(0, DisplayName = "Conservative")]
    [DataRow(1, DisplayName = "Balanced")]
    [DataRow(2, DisplayName = "TimestampBased")]
    public void VerifiedContentSelectionAndKeeperRevalidation(int policy)
    {
        var executable = Environment.GetEnvironmentVariable("DVC_TEST_APP_PATH");
        if (string.IsNullOrWhiteSpace(executable))
            Assert.Inconclusive("Exact-payload acceptance requires DVC_TEST_APP_PATH. Release qualification must run this test explicitly.");
        var root = Path.Combine(Path.GetTempPath(), "dvc-installed-safety-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var originalSettings = Environment.GetEnvironmentVariable("DVC_SETTINGS_PATH");
        var originalProbe = Environment.GetEnvironmentVariable("FFPROBE_PATH");
        AutomationApplication? application = null;
        try
        {
            var fixture = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "one-second.mp4"));
            // Same size and metadata, one media byte different: only content verification tells them apart.
            var different = (byte[])fixture.Clone();
            var mdat = IndexOf(fixture, "mdat"u8.ToArray());
            Assert.IsTrue(mdat > 0 && mdat + 24 < fixture.Length, "Fixture has no media data to change.");
            different[mdat + 20] ^= 0xFF;
            string Write(string name, byte[] bytes)
            {
                var path = Path.Combine(root, name);
                File.WriteAllBytes(path, bytes);
                return path;
            }
            var keeper = Write("2026-01-01 10-00-00 keeper.mp4", fixture);
            var copy = Write("2026-01-01 10-00-01 copy.mp4", fixture);
            var similar = Write("2026-01-01 10-00-02 similar.mp4", different);
            var laterKeeper = Write("2026-01-01 11-00-00 later keeper.mp4", fixture);
            var laterCopy = Write("2026-01-01 11-00-01 later copy.mp4", fixture);
            File.WriteAllText(Path.Combine(root, "settings.json"), $"{{\"VerifyContent\":true,\"AutoSelection\":{policy}}}");
            Environment.SetEnvironmentVariable("DVC_SETTINGS_PATH", Path.Combine(root, "settings.json"));
            Environment.SetEnvironmentVariable("FFPROBE_PATH", null);
            application = AutomationApplication.Launch(executable);
            using var automation = new UIA3Automation();
            var window = application.GetMainWindow(automation, TimeSpan.FromSeconds(15)) ?? throw new AssertFailedException("Candidate window did not appear.");
            var session = new UiaSession(window, automation, application.ProcessId, $"{nameof(VerifiedContentSelectionAndKeeperRevalidation)}-{policy}");
            try
            {
            string Names() => session.Names();
            AutomationElement Find(string name) => Retry.WhileNull(() => UiaSession.Retry(() => window.FindFirstDescendant(cf => cf.ByName(name))), TimeSpan.FromSeconds(15)).Result
                ?? throw new AssertFailedException($"Missing control: {name}. Visible: {Names()}");
            AutomationElement Containing(string text, int seconds = 15) => Retry.WhileNull(() => UiaSession.Retry(() => window.FindAllDescendants())
                    .FirstOrDefault(element => SafeName(element)?.Contains(text, StringComparison.Ordinal) == true), TimeSpan.FromSeconds(seconds)).Result
                ?? throw new AssertFailedException($"Nothing contained '{text}'. Visible: {Names()}");
            AutomationElement Toggle(string name) => Retry.WhileNull(() => UiaSession.Retry(() => window.FindFirstDescendant(cf => cf.ByName(name).And(cf.ByControlType(ControlType.CheckBox)))), TimeSpan.FromSeconds(15)).Result
                ?? throw new AssertFailedException($"Missing check box: {name}. Visible: {Names()}");
            bool Ticked(int group, string name) => Toggle($"Group {group}, select {name} for removal").Patterns.Toggle.Pattern.ToggleState.Value == ToggleState.On;

            Assert.AreEqual(ToggleState.On, Toggle("Verify identical content").Patterns.Toggle.Pattern.ToggleState.Value, "The saved setting was not loaded.");
            session.Phase("scan");
            Find("Video folder").Patterns.Value.Pattern.SetValue(root);
            Find("Scan videos").AsButton().Invoke();
            // Group 1: the identical copy is ticked; the same-size file with different content is not.
            Assert.IsNotNull(Containing("Duplicate group 1; 3 files; 1 selected", 60));
            Assert.IsNotNull(Containing("Duplicate group 2; 2 files; 1 selected"));
            session.Phase("review");
            Assert.IsNotNull(Containing("weaker suggestion(s) were not ticked"));
            Assert.IsTrue(Ticked(1, "2026-01-01 10-00-01 copy.mp4"), "The identical copy was not ticked.");
            Assert.IsFalse(Ticked(1, "2026-01-01 10-00-02 similar.mp4"), "A file with different content was ticked automatically.");
            Assert.IsNotNull(Containing("Evidence: Identical content: every byte matches (SHA-256 verified)"));
            Assert.IsNotNull(Containing("Evidence: Same size, but the content differs"));
            Assert.IsNotNull(Containing("Duplicate group 1; 3 files; 1 selected"), "The selection changed while the review was read.");

            // The later group's keeper is edited after the scan.
            Retry.WhileException(() => File.AppendAllText(laterKeeper, "edited"), TimeSpan.FromSeconds(10));
            session.Phase("removal");
            Find("Move selected files to Recovery").AsButton().Invoke();
            Assert.IsNotNull(Find("Move 2 files to Recovery?"));
            Assert.IsNotNull(Containing("2 identical"), "The confirmation does not show the evidence.");
            Find("Confirm move").AsButton().Invoke();
            Assert.IsNotNull(Containing("Removal needs attention", 30));
            Assert.IsNotNull(Containing("is missing or changed since the scan, so this file was kept too"));
            Assert.IsFalse(File.Exists(copy), "The verified copy whose keeper is unchanged was not moved.");
            Assert.IsTrue(File.Exists(laterCopy), "A copy was removed although the file kept for it changed after the scan.");
            Assert.IsTrue(File.Exists(keeper) && File.Exists(similar) && File.Exists(laterKeeper), "An unselected file was touched.");
            var payloads = Directory.EnumerateFiles(Path.Combine(root, ".DuplicateVideoCleaner-Recovery"), "payload.dvc", SearchOption.AllDirectories).ToArray();
            Assert.AreEqual(1, payloads.Length, "Exactly the verified copy must be in Recovery.");
            CollectionAssert.AreEqual(fixture, File.ReadAllBytes(payloads[0]), "Recovery does not hold the moved copy.");
            var log = File.ReadAllText(Path.Combine(root, "DuplicateCleanupLog.txt"));
            StringAssert.Contains(log, "DELETE FAILED");
            StringAssert.Contains(log, "later copy.mp4");
            var phases = session.FinishPhases();
            var evidence = Environment.GetEnvironmentVariable("DVC_TEST_SAFETY_EVIDENCE");
            if (!string.IsNullOrWhiteSpace(evidence)) RecordSafetyEvidence(evidence, Path.GetFullPath(executable), policy, phases);
            }
            catch (Exception ex) when (ex is not AssertInconclusiveException)
            {
                var saved = session.CaptureFailure(ex);
                throw new AssertFailedException($"{ex.Message} (screenshot and state: {saved}.png/.json)", ex);
            }
        }
        finally
        {
            if (application is not null)
            {
                try { application.Close(); }
                finally { if (!application.HasExited) application.Kill(); application.Dispose(); }
            }
            Environment.SetEnvironmentVariable("DVC_SETTINGS_PATH", originalSettings);
            Environment.SetEnvironmentVariable("FFPROBE_PATH", originalProbe);
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static readonly string[] PolicyNames = ["Conservative", "Balanced", "TimestampBased"];

    // One evidence file for every policy run against the same executable; status is "passed"
    // only once all three policies have passed.
    private static void RecordSafetyEvidence(string path, string executable, int policy, Dictionary<string, double> phases)
    {
        var passed = new SortedSet<string>(StringComparer.Ordinal);
        if (File.Exists(path))
        {
            using var existing = JsonDocument.Parse(File.ReadAllText(path));
            if (existing.RootElement.TryGetProperty("executable", out var previous) && previous.GetString() == executable &&
                existing.RootElement.TryGetProperty("policies", out var list))
                foreach (var item in list.EnumerateArray()) passed.Add(item.GetString()!);
        }
        passed.Add(PolicyNames[policy]);
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            status = passed.Count == PolicyNames.Length ? "passed" : "partial", executable, policies = passed.ToArray(),
            verifiedCopyTicked = true, differentContentUnticked = true, keeperChangedCopyKept = true, verifiedCopyMovedToRecovery = true,
            lastPhases = phases
        }));
    }

    // Elements can disappear while the tree is read; they then have no name.
    private static string? SafeName(AutomationElement element) => element.Properties.Name.ValueOrDefault;

    private static int IndexOf(byte[] data, byte[] pattern)
    {
        for (var index = 0; index <= data.Length - pattern.Length; index++)
            if (data.AsSpan(index, pattern.Length).SequenceEqual(pattern)) return index;
        return -1;
    }
}
