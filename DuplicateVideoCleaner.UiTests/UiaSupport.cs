using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DuplicateVideoCleaner.UiTests;

// Helpers for driving the installed app through UI Automation on slow or busy machines:
// UIA calls that time out are retried a bounded number of times, dialogs are found by a
// targeted search, and a failure leaves a screenshot, the visible names and phase timings.
internal sealed class UiaSession(Window window, UIA3Automation automation, int processId, string testName)
{
    private readonly Stopwatch _total = Stopwatch.StartNew();
    private readonly Stopwatch _phase = Stopwatch.StartNew();
    private string _current = "start";
    internal List<KeyValuePair<string, double>> Phases { get; } = [];

    // Marks the end of the current phase and the start of the next.
    internal void Phase(string name)
    {
        Phases.Add(new(_current, Math.Round(_phase.Elapsed.TotalSeconds, 2)));
        Console.WriteLine($"[{testName}] {_current}: {_phase.Elapsed.TotalSeconds:0.00}s");
        _current = name;
        _phase.Restart();
    }

    internal Dictionary<string, double> FinishPhases()
    {
        Phase("done");
        return Phases.ToDictionary(entry => entry.Key, entry => entry.Value);
    }

    // A UIA call that throws UIA_E_TIMEOUT (0x80131505), "element not available" (0x80040201) or a
    // TimeoutException while the target is busy is tried again, at most three times.
    internal static T Retry<T>(Func<T> call, int attempts = 3)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return call(); }
            catch (Exception ex) when (attempt < attempts && IsTransient(ex))
            {
                Console.WriteLine($"UIA call failed ({ex.GetType().Name} 0x{ex.HResult:X8}); attempt {attempt + 1} of {attempts}.");
                Thread.Sleep(500 * attempt);
            }
        }
    }

    private static bool IsTransient(Exception ex) => ex is TimeoutException ||
        ex is COMException { HResult: unchecked((int)0x80131505) or unchecked((int)0x80040201) } ||
        ex.InnerException is not null && IsTransient(ex.InnerException);

    // The visible names, for failure messages. Elements that vanish while the tree is read have none.
    internal string Names()
    {
        try
        {
            return string.Join(" | ", Retry(() => window.FindAllDescendants()).Select(element => element.Properties.Name.ValueOrDefault)
                .Where(name => !string.IsNullOrWhiteSpace(name)).Distinct());
        }
        catch (Exception ex) { return $"(names could not be read: {ex.Message})"; }
    }

    // The common folder picker this app opened: an owned top-level #32770 window of this
    // process, looked up directly instead of walking every modal window of the main window.
    internal Window FindFolderPicker(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var dialog = Retry(() =>
                window.FindFirstChild(cf => cf.ByControlType(ControlType.Window).And(cf.ByClassName("#32770"))) ??
                automation.GetDesktop().FindFirstChild(cf => cf.ByProcessId(processId).And(cf.ByClassName("#32770"))));
            if (dialog is not null) return dialog.AsWindow();
            Thread.Sleep(200);
        }
        throw new AssertFailedException($"The folder picker did not open within {timeout.TotalSeconds:0}s. Visible: {Names()}");
    }

    // Saves a screenshot, the visible names and the phase timings beside the evidence, or in
    // the temp folder, and returns where they went.
    internal string CaptureFailure(Exception failure)
    {
        var directory = Environment.GetEnvironmentVariable("DVC_TEST_FAILURE_EVIDENCE");
        if (string.IsNullOrWhiteSpace(directory)) directory = Path.Combine(Path.GetTempPath(), "dvc-ui-failures");
        Directory.CreateDirectory(directory);
        var stem = Path.Combine(directory, $"{testName}-{DateTime.UtcNow:yyyyMMdd-HHmmss}");
        try { Retry(() => { window.CaptureToFile(stem + ".png"); return true; }); } catch { }
        try
        {
            File.WriteAllText(stem + ".json", JsonSerializer.Serialize(new
            {
                test = testName, failure = failure.ToString(), phase = _current, elapsedSeconds = _total.Elapsed.TotalSeconds,
                phases = Phases, visible = Names()
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
        return stem;
    }
}
