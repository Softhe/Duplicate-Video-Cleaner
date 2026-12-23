# Changelog

## 1.3.1 - 2026-12-23

- Recovery works after its folder was renamed, got another drive letter, or is opened through a mapped drive or link. Before, its files could not be restored or deleted in the app.
- Files without a creation time (some FAT drives and network shares) use their modified time. Before, those without a date in the name were all grouped as one recording.
- A file with an invalid timestamp is skipped and reported instead of stopping the scan.
- Read-only files can be permanently deleted from Recovery. Deleting one directly is still refused, and the message now says why.
- A file that another program is using is named as the reason when it cannot be removed.
- CSV reports open in Excel with å, ä, ö and other non-ASCII letters intact.
- An unexpected error during **Retry checks** is reported instead of closing the app.
- The scan accepts a path pasted with quotes, and `D:` means the root of that drive.
- The progress bar no longer stays at 100% while content is verified, files changed since the scan are labelled as such, page shortcuts wait for an open confirmation, and a window closed while minimised reopens maximised if it was.

## 1.3.0 - 2026-12-16

### Safer removal

- Every removal now needs a surviving copy. Before a file is removed, the copy kept for it (the keeper, or another unselected file of its group or time window) is validated against the scan and held open until the removal finishes. If it is missing or changed, the file is kept and the failure asks for a rescan. Files are removed without a surviving copy only when every copy was selected and that was acknowledged.
- The confirmation now shows the evidence behind the selection and the space freed, warns when suggested keepers are selected or files differ or could not be compared, and needs an acknowledgement before removing every copy of a recording or permanently deleting files with warnings. Permanent deletion with warnings uses a critical tone.
- Missing metadata now shows **Not compared** instead of Low confidence.
- Verified duplicates are compared in full with the surviving file before removal, including fallback and protected copies. Rescans and retries compute fresh hashes.
- Removal shows which file it is on ("Removing file 2 of 5…") and, while a verified copy is compared with the kept file, how far the comparison has got. On slow storage that comparison can take minutes per large file.
- Space freed by permanent deletion is shown as an estimate. Hard-linked files are counted as freeing nothing, and the confirmation says so.

### Better suggestions

- **Strict window** is the new default grouping: every file of a group starts within the window of its first file. **Chain neighbours** keeps the earlier behaviour, and chained groups longer than the window are flagged.
- **Tick automatically** chooses which suggestions are ticked after a scan: **Strong matches** (the default), **Likely**, or **All by time** as before.
- **Best quality** keeps the file with the highest resolution, then longest duration, then largest size.
- **Verify identical content** compares same-size suggestions with their keeper by sampled bytes and then a full SHA-256 hash, and marks them **Identical** or **Different**. A file it could not read is marked **Verification failed**, and a file that changed since the scan **Changed since scan**. Under every tick policy, only files proven identical or plain metadata matches are ticked: different, failed, changed or not yet verified files are left for you, and a changed file cannot be removed until you scan again.
- **Retry checks** in Review reads failed or timed-out metadata again and repeats content checks that failed, without a new scan. The selection is kept.
- A metadata read that times out or meets a file locked by another program is retried once, with a time limit, before it is reported. Failed reads are no longer cached, so a later scan or retry reads the file again. The scan's performance entry counts retries and recoveries, and the content-check entry reports bytes read, hashes computed and reused, and time taken.
- Dry-run reports include the evidence for each file, the grouping, selection and verification settings, and each content check (state, the file compared with, and any error), with a warning when selected files were not proven identical.

### Review

- Each file's badge shows what will happen to it. When the choice differs from the suggestion, the file says so; selecting the suggested keeper is highlighted.
- Search by file name, folder or date (Ctrl+F) and filter groups: not yet reviewed, needs attention, identical or high confidence, with selected files, keeper selected, no copy will remain, longer than the window, or with protected clips. **Next unreviewed** (F8, Shift+F8 for the previous) steps through groups not yet opened, and the list shows how many have been reviewed.
- Undo and redo for selection changes (Ctrl+Z, Ctrl+Y), up to 100 steps.
- After a removal, Review stays on the same recording instead of the group with the same number.
- Group headers show the confidence breakdown and warn when no copy will remain.
- **Needs attention** also lists groups with a file whose content was different, could not be verified, or changed.

### Fixes and performance

- Ticking one file refreshes only that file and its group instead of every row. Selection counts are kept incrementally.
- Only the eight most recently shown groups keep their file rows, so browsing large results no longer grows memory.
- Turning thumbnails off or on no longer rebuilds the review, and rows stop requesting thumbnails while they are off.
- The confirmation list is created on demand for large selections.
- Best quality keeps the oldest file when no file in a group has metadata (for example without ffprobe), instead of the largest.
- A verified copy whose kept file is gone can still be removed when another remaining copy is byte-identical; a survivor with different content is skipped instead of failing the removal.
- Content checks mark files as pending before comparing them, so cancelling a retry never leaves a file looking unchecked or ticks one that differed. A reused hash or hard-link match is accepted only while the file still matches the scan. The retry summary includes every comparison it ran.
- Screen readers no longer read the resolution, duration and size items in a file row as internal type names ("AttributeViewModel { Text = … }").
- Export reports that were cancelled or failed now say whether any report was written.
- A metadata or thumbnail parser that finished very quickly could lose its exit code, and the file was then reported as failed ("Process was not started by this object"). The sandbox now holds the parser's process handle from before it starts running.
- The test runner reports skipped integration tests separately and can require them with `--require-integration`. UI tests run in Debug as well as Release.
- Release qualification now also drives the packaged app through content verification and keeper revalidation under all three tick policies (`VerifiedContentSelectionAndKeeperRevalidation`), and requires evidence for each.
- The solution build no longer builds the sandbox stand-in a second time beside the Tests project's publish of it. On a 4-core Windows 10 machine the two builds wrote the same output file at once and the build failed.
- Sandboxed tests use a self-contained stand-in for ffprobe and ffmpeg (`DuplicateVideoCleaner.SandboxFixture`), so they no longer depend on how .NET is installed on the test machine, and check that it starts before relying on it for timeout and cancellation checks.
- Packaged-app UI tests find the folder picker directly, retry UI Automation calls that time out (at most three times), and on failure save a screenshot, the visible control names and per-phase timings.

## 1.2.0 - 2026-11-24

### Redesigned interface

- Replaced the whole interface with a Windows 11 style design: a navigation pane, and Scan, Review and Activity & Recovery pages. Scanning, protection, removal and Recovery rules are unchanged.
- Dark theme by default, a light theme, and a **System** option that follows the Windows app mode. Settings files from earlier versions open in the dark theme.
- Scan: a drop area with a path box that remembers the last five folders, the grouping rules in one card, and a progress bar with the current file while metadata is read.
- Review: a group list beside the selected group's files. Each file shows its role (KEEP, REMOVE or PROTECTED), its timestamp and source, and its resolution, duration and size, with ✓ for a match and ≠ for a difference from the file it is compared with. Lists are virtualised instead of paged.
- Confirmation is an in-window dialog. Cancel is the focused default; Enter and Esc never confirm. It lists every selected file, names the Recovery folder and warns when every copy of a recording is selected.
- Recovery moved from a separate window into the Activity & Recovery page, next to the session activity. Permanent deletion asks first, and restores and deletions appear in the activity log.
- New monochrome app icon: viewfinder corners around a play mark with a faded duplicate. The title-bar icon follows the app theme and the taskbar icon follows the Windows light or dark mode, both live; the EXE, Start menu and installer use a white version on a dark tile that reads on any background.

### Video thumbnails

- Review shows one frame per file. ffmpeg runs in the same AppContainer sandbox as ffprobe, reads only the validated read-only handle, and returns a fixed-size raw frame, so the app parses no media or image format itself. Changed files, failed decodes and timeouts keep a placeholder.
- Thumbnails load only for files on screen, pause during scans and removals, and are cached in `%LOCALAPPDATA%\DuplicateVideoCleaner\Thumbnails` (up to 96 MB). Uninstall removes the cache. Settings can turn thumbnails off.
- Both packages now include `ffmpeg.exe` from the same pinned LGPL build (about 0.5 MB, as it shares ffprobe's libraries).

### Internal

- Moved scanning, review, removal, Recovery and settings into `DuplicateVideoCleaner.Core` with new workflow tests, and rebuilt the app on WPF without third-party UI libraries. The self-contained app is about 24 MB larger than 1.1.3 because it includes the WPF runtime.
- UI tests now cover the view models on a WPF dispatcher and drive the packaged app through UI Automation. Release qualification upgrades from the published 1.1.3 setup.

## 1.1.3 - 2026-11-23

### Fixes for regressions in 1.1.2

- Made protection of clips without a recording date in the name an opt-in scan setting, off by default, so camera, phone and recorder files are reviewed and removable again as in 1.1.1.
- Recognised more recording dates in file names: `2026-10-15_14-30-00`, `2026-10-15 14.30.00`, NVIDIA ShadowPlay `2026.10.15 - 14.30.00`, and phone/camera `VID_20261015_143000`, `20261015_143000` and `PXL_20261015_143000123`.
- With protection on, a protected clip no longer blocks originals it does not match. Originals in the same time window keep ordinary timestamp suggestions among themselves, and originals joined from other dates by a protected size match are never compared with each other. Without ffprobe, these originals still get timestamp review.
- Stopped copying every video to `%TEMP%` for metadata. The sandboxed ffprobe now reads the validated original through a read-only handle, which removes the copy time, the temporary disk space requirement and the 30-minute copy deadline. Raised the metadata cache to 65,536 entries and parser concurrency to up to four.
- Fixed Recovery restore and permanent deletion on FAT32 and exFAT drives, where file IDs change when a file moves between folders and timestamps shift by an hour after a daylight saving change. Recovery records the file's identity after the move and still rejects a replaced payload with the same size and timestamps.
- Allowed scanning and removal when the chosen folder or a folder above it is a junction, directory symbolic link or mounted volume. Both the link and the folders it resolves to stay pinned during each operation. Links inside the scanned folder are still skipped, and cloud-sync folders with data reparse points are scanned.
- Scanned and probed files that another program has open for writing instead of skipping them; removal still rejects active writers.
- Reported video paths that differ only by letter case instead of failing the whole scan. Dates in file names must use ASCII digits; other digits fall back to file times instead of failing the scan.
- Warned when every original of a time window is selected, even if an unrelated protected clip remains in the group.
- Listed, removed and logged selected files in review order.
- Replaced the misleading "renamed clip" wording for files that were never renamed.

### Other fixes

- Directory pins now actually prevent deletion, rename and link retargeting. They were opened with attribute-only access, which Windows excludes from sharing checks.
- Recovery can restore or permanently delete several selected entries at once, with **Select all**, a size column, the total size and one confirmation. Closing the dialog during restore or deletion now closes it after the current file instead of being ignored.
- Re-pinned FFmpeg to n8.1.3-39 because BtbN removed the pinned 2026-10-15 build, which broke fresh release builds, and added optional verified mirrors to `build/FFmpeg.json`.
- Corrected the FFmpeg licence statement to LGPL version 3 or later (the bundled build uses `--enable-version3`) and noted that both packages include ffprobe.

## 1.1.2 - 2026-10-29

### Recording dates, protected clips, and release packages

- Protect clips without recording dates in their filenames, retain every protected clip, and suggest original-name copies only when duration, resolution, and exact byte size match.
- Discover potential copies of protected clips across different timestamps and validate an unchanged protected survivor through removal of a matching original.
- Prefer the earlier creation/modification time when a filename has no recording date. Name actual protected matches in Review and exports, summarize the weakest suggested removal's confidence, and clear protected-only groups after cleanup.
- Publish both a setup EXE and portable ZIP with checksums. Qualify each exact package in a hosted Windows VM, including the extracted portable app's sandboxed video-review and export flow.

### Review fixes - 2026-10-20

- Preserved timestamp-based review and validated cached metadata when batch sandbox initialization fails, without an unrestricted parser fallback.
- Required independent evidence that both installed versions rewrite their settings fixture during upgrade qualification.
- Kept detail pagination controls alive across page changes and preserved keyboard focus, including transfers at page boundaries.
- Added file/byte/elapsed metadata progress, per-phase measurements and a separate 30-minute staging deadline. Fully cached batches validate snapshots without initializing a sandbox.
- Added ownership-checked startup cleanup of abandoned staging after 24 hours, protecting live processes, leased markers, unowned directories and reparse points.
- Added confirmed archival of verified completed Recovery history older than 30 days, with opt-in archived-payload inspection and preservation of active/incomplete/unexpected entries. Archival deletes no media or metadata.
- Extracted completed-review selection, export and reconciliation into an indexed session model with incremental file/group totals. Background preference saves coalesce and flush asynchronously on close.
- Added repeatable synthetic performance measurements and responsiveness regressions for delayed diagnostics and settings writes.
- Bound scan fields to one read handle and metadata probes to the original scan snapshot, including cache hits.
- Replaced whole-cache invalidation with bounded incremental eviction and serialized media copies so concurrent probes do not independently budget the same temporary disk space.
- Preserved successful metadata when staging cleanup is delayed or fails, and surfaced cleanup warnings without blocking the UI during owner cleanup.
- Moved scan diagnostic logging and streaming report export off the UI thread. Export cancellation retains completed reports and removes incomplete temporary files.
- Isolated recovery discovery errors per child, added cancellation when closing the dialog, virtualized its rows, preserved refresh warnings, and recorded handled mutation failures.
- Corrected bulk-selection accessibility, restored windows on monitors with negative coordinates, and reused sidebar fonts.
- Listed every selected path in confirmation and warned when a group has no unselected survivor.
- Added a synthetic video fixture and required the exact installed application to return bundled sandboxed video metadata and complete a UI export during release qualification.
- Required previous-version settings round trips during upgrade acceptance, retained CI qualification evidence, enabled pull-request validation, and selected the .NET SDK through global.json.

### Candidate foundation

- Migrated the application, tests, and screenshot tooling to .NET 10 LTS.
- Replaced path-based Recycle Bin removal with explicit app Recovery. Durable original-location records support validated restoration without overwriting existing files and explicit permanent purge.
- Excluded Recovery directories from scans, isolated corrupt entries during listing, and hardened removal, restoration, purge, and scan audit logs against redirected paths.
- Isolated metadata parsing in a zero-capability Windows AppContainer with a one-process job, CPU and memory limits, private media staging, clean environment, and fail-closed startup.
- Paged review groups and expanded files, retained selections across all pages, and bounded Activity controls for large libraries.
- Added exact-installer upgrade, settings, installed-UI, uninstall, and VM qualification checks. Public release requires evidence matching the setup SHA256.
- Pinned GitHub Actions to reviewed commit IDs and verified checksums for release delivery.

- Bound permanent deletion to a validated Windows file handle and rejected active writers.
- Restricted metadata probes to the file protocol, bounded output and subprocess lifetime, and included file identity in cache keys.
- Neutralized spreadsheet formula prefixes in CSV escaping.
- Kept review actions and metadata within the window when scan context is long.
- Preserved total hours when displaying recordings longer than one day.
- Routed GitHub release builds through pinned dependency verification, validated tag versions, and qualified release assets before publication.

## 1.1.1 — 2026-10-15

- Serialized settings writes so concurrent saves retain a readable preferences file.
- Recomputed group keepers and suggestions after removal.

- Stopped removal when scanned file metadata or Windows file identity changes, snapshots are missing, or files are reparse points.
- Recorded audit intent and outcome per file, stopped batches on audit failure, and preserved accurate completed-removal results.
- Bound cleanup logs and dry-run reports to the original scan folder and rules.
- Reported skipped scan entries, discarded canceled scans, and stopped canceled metadata probes.
- Prevented repeated dry-run exports from overwriting earlier reports and surfaced invalid export destinations.

- Added a per-user Windows EXE installer with Start menu integration and uninstall support, plus a portable ZIP from the same verified payload.
- Included screenshot documentation in both packages and published download checksums.
- Pinned the FFmpeg dependency to a dated release and expected SHA256; corrupted downloads and cache entries fail before extraction.

- Reworked every workspace and the removal confirmation dialog with a dark navy palette, mint accents, brighter text, and larger Segoe UI typography.
- Added compact review summaries, selection markers, consistent action styling, and dark dropdowns.
- Corrected theme application to preserve semantic status colors and selected file backgrounds.
- Added UI checks for summary density, multiple groups, action bounds, and expansion state, with optional screenshot evidence.
- Fixed the main window and the confirmation dialog showing the default icon on the title bar and taskbar instead of the application icon.

## 1.1.0 — 2026-08-02

- Added persistent scan and window preferences.
- Added FFprobe duration/resolution metadata and advisory confidence.
- Added accessible metadata columns and exact size comparison.
- Added CSV and text dry-run exports.
- Added automated service, deletion-integration, and UIA3 workflow tests.
- Added a reproducible icon and documented portable release package.
- Replaced the wizard/table interface with a dark sidebar workspace, expandable duplicate-group cards, a persistent safety dock, and current-session activity view.

## 1.0.0

- Initial guided dark-mode C# replacement for `DuplicateVideoClear.ps1`.
