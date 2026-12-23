# Duplicate Video Cleaner

Find videos recorded close together, review the suggestions, and choose what to remove.

Duplicate Video Cleaner groups `.mp4` and `.mkv` files by their timestamps. It can optionally protect clips without recording dates in their names. Duration, resolution, and file size help you compare each group and identify potential copies of protected clips. By default it does **not** compare video content, so a suggested duplicate may be a different recording; turn on **Verify identical content** to compare same-size files byte for byte. Review each selection before removing it.

![Scan workspace](docs/screenshots/scan.png)

## Download

Windows x64. Both 1.3.1 packages include .NET, ffprobe and ffmpeg.

| Download | How to use it |
| --- | --- |
| [Setup EXE](https://github.com/Softhe/Duplicate-Video-Cleaner/releases/download/v1.3.1/DuplicateVideoCleaner-1.3.1-win-x64-setup.exe) | Run setup, then open the app from the Start menu. Installs for your Windows account without administrator rights. |
| [Portable ZIP](https://github.com/Softhe/Duplicate-Video-Cleaner/releases/download/v1.3.1/DuplicateVideoCleaner-1.3.1-win-x64-portable.zip) | Extract the entire archive, then run `DuplicateVideoCleaner.exe` from the extracted folder. Keep the bundled `tools` folder beside it. No installation is required. |

[Download checksums](https://github.com/Softhe/Duplicate-Video-Cleaner/releases/download/v1.3.1/SHA256SUMS.txt) · [Release notes](https://github.com/Softhe/Duplicate-Video-Cleaner/releases/tag/v1.3.1)

The published setup is unsigned. Preferences are saved in your Windows user profile. Uninstall through Windows Installed apps; it removes the thumbnail cache but keeps preferences. Recovery media stays with its source folder and is not removed by uninstall.

## Review your videos

1. In **Scan**, drop a folder on the drop area, paste a path, pick a recent folder, or press **Browse…**. Set the time window, how groups are formed (**Strict window** or **Chain neighbours**), which file to keep (**Oldest**, **Newest** or **Best quality**), and what to tick automatically (**Strong matches**, **Likely** or **All by time**). Include subfolders if needed, turn on **Protect clips without a date in the name** if you keep renamed favourites beside their originals, and turn on **Verify identical content** to compare same-size suggestions byte for byte. Then press **Scan videos**.
2. In **Review**, pick a group in the list to compare its files side by side. Each file shows a thumbnail, what will happen to it (**KEEP**, **REMOVE** or **PROTECTED**), the evidence for the match, its timestamp and source, and its resolution, duration and size. On files compared with a keeper, ✓ marks a match and ≠ a difference. When your choice differs from the suggestion, the file says so, and selecting the suggested keeper is highlighted. Use **Suggested**, **All** or **None** for every group, or the buttons above the files for one group, and tick **Remove this file** to change single files. Search by file name, folder or date, filter the list (for example **Needs attention** or **No copy will remain**), and press **Next unreviewed** to step through the groups you haven't opened yet. Undo and redo cover every selection change.
3. Use **Export dry run…** to save CSV and text reports before making changes.
4. Choose the removal method, press **Move selected…**, and review the confirmation. It lists every selected file, shows how much space is freed and the evidence behind the selection, and warns when every copy of a recording is selected, when suggested keepers are selected, or when files differ or could not be compared. Removing every copy of a recording, or permanently deleting files with warnings, must be acknowledged first. Recovery is the default; permanent deletion is also available. Cancel is the default button, so Enter and Esc never confirm.

![Review workspace](docs/screenshots/review.png)

<details>
<summary>See the light theme and the confirmation dialog</summary>

![Review in the light theme](docs/screenshots/review-light.png)

![Removal confirmation](docs/screenshots/confirmation.png)

</details>

The app starts in the dark theme. Open **Settings** at the bottom of the navigation pane to switch to **Light**, or **System** to follow the Windows app mode. Settings also turns video thumbnails off. Keyboard shortcuts: Ctrl+1, Ctrl+2 and Ctrl+3 switch pages; in Review, Alt+S, Alt+A and Alt+N select suggested, all or no files, Ctrl+Z and Ctrl+Y undo and redo a selection change, Ctrl+F searches, Esc returns to the group list, and F8 and Shift+F8 move to the next or previous group you haven't reviewed.

## What the suggestions mean

The app first looks for a recording date and time in the filename. It recognises OBS-style names such as `2026-10-15 14-30-00.mp4`, `2026-10-15_14-30-00.mp4` and `2026-10-15 14.30.00.mp4`, NVIDIA ShadowPlay names such as `Desktop 2026.10.15 - 14.30.00.01.mp4`, and phone and camera names such as `VID_20261015_143000.mp4`, `20261015_143000.mp4` and `PXL_20261015_143000123.mp4`. If it cannot find a valid timestamp, it uses the earlier of the file's creation and modification times. This avoids grouping unrelated clips by a new creation time after a copy or cross-volume move when the original modification time survives. Review shows which timestamp source was used. Filesystem dates can also change during editing or transfers, so they do not prove when a video was recorded. It sorts the files and groups neighboring timestamps within your chosen window, which defaults to 60 seconds.

With **Strict window**, the default, every file in a group starts within the window of the group's first file, so a group never spans longer than the window. **Chain neighbours** groups each file with its neighbour instead, so with a 60-second window, recordings at 12:00:00, 12:00:50, and 12:01:40 belong to the same group because each neighbouring pair is within 60 seconds. Chained groups longer than the window are flagged in Review. Protected-clip matches can also join groups across dates, as described below.

### Automatic selection and the keeper

Each group suggests one file to keep: the oldest, the newest, or with **Best quality**, the file with the highest resolution, then the longest duration, then the largest size (the oldest when metadata is missing). **Tick automatically** decides which of the other files are ticked after a scan and by **Suggested**:

- **Strong matches**, the default: only identical or high-confidence files.
- **Likely**: also files where two of duration, resolution and size match.
- **All by time**: every timestamp suggestion, as in earlier versions.

Unticked suggestions still show as suggested, and the status line says how many were left for you to review. A group's own **Suggested** button ticks every suggestion in that group.

### Optional protection for clips without a date in the name

Protection is off by default, and every file can then be reviewed and removed as described above. Turn on **Protect clips without a date in the name** when you rename favourite clips and keep them beside the original recordings. Files without a valid recording date in the filename are then protected from removal. Windows does not provide a reliable rename history, so this also protects files that never had a date in their names, such as `GOPR0001.MP4`. A renamed file that still contains a valid recording date is treated as an original-name clip.

Protected clips remain available for duplicate comparison. The scanner also considers original-name files with the same byte size as a protected clip, even outside the time window. This can join time groups and increase their displayed time span. Groups containing only protected clips are skipped. All protected clips are kept, and the keep preference chooses the displayed keeper among them. In a group with protected clips, an original-name file can be removed in one of two ways:

- Its duration, resolution, and exact byte size match a protected clip, which survives as its copy. Duration is compared to the nearest millisecond.
- Other originals from its own time window remain. The usual keep rule then applies among those originals only. A protected clip never counts as the surviving copy of an original it does not match, and originals joined from different dates are never compared with each other.

An original that matches no protected clip and has no other original in its time window is kept, and its checkbox is disabled. This also applies when metadata is missing.

Review marks protected clips as **PROTECTED**, disables their removal checkboxes, and names the protected clip establishing each metadata match or the original kept in each time window. **Suggested** selects eligible originals; **All** also respects protection. Dry-run exports include each file's retention reason and the protected match path. Metadata matches are advisory and do not verify identical video content. Groups without protected clips continue to use the timestamp suggestions described above.

Before removing an original because it matches a protected clip, the app validates a matching protected clip against its scan snapshot and holds that clip and its parent directories open through removal. If that match is missing or changed, the app tries another matching protected clip. If none remains unchanged and available, the original is kept and the failure asks for a rescan. Other independent removals can continue. Originals removed under the time-window rule are never checked against a protected clip; like ordinary duplicates, they rely on an original left unselected in their own window, which is checked as described under Safety. The confirmation warns when every original of a time window is selected.

Confidence compares ordinary files with the suggested keeper. Eligible copies of protected clips are compared with their actual named protected match, which can differ from the group's displayed keeper. The group badge shows the weakest suggested removal's confidence, excluding keeper self-comparisons. Groups without removal suggestions display **No removal suggested**.

| Confidence | Comparison |
| --- | --- |
| Identical | **Verify identical content** found the same bytes. |
| High | Duration, resolution, and byte size match. |
| Possible | Two of those three match. |
| Not compared | Metadata is missing for one of the files. |
| Different | One or none match, or content verification found different bytes. |

Confidence is advisory. Even a High match does not establish that two files contain the same video; only **Identical** does.

With **Verify identical content** on, a file whose content check did not prove it identical shows why instead:

| Label | Meaning |
| --- | --- |
| Verification failed | The file or its keeper could not be read, for example because another program locked it. Press **Retry checks** in Review to try again without a new scan. |
| Changed since scan | The file or its keeper changed after the scan. It cannot be removed until you scan again. |
| Not verified | The keeper changed after a removal, so the file has not been compared with its new keeper yet. **Retry checks** compares it. |

These files, and files found **Different**, are never ticked automatically, whatever **Tick automatically** is set to. They appear under **Needs attention**, the confirmation warns about them, and dry-run reports list each check. **Retry checks** also reads metadata again for files whose read failed or timed out; it never changes the selection.

<details>
<summary>See a review with several groups</summary>

![Review with six groups](docs/screenshots/review-six-groups.png)

</details>

## Safety and activity

Before removing a file, the app checks its size, creation time, last-write time, and Windows file identity against the scan. Changed files, missing scan snapshots, and files that are symbolic links or reparse points are rejected. Both removal modes validate the same open file object and reject active writers. Links found inside the scanned folder are never followed. The chosen folder, or a folder above it, may be a junction, directory symbolic link, or mounted volume. The app then holds both the link and the folders it resolves to open, so neither can be replaced during an operation. Recovery performs a same-volume move into .DuplicateVideoCleaner-Recovery beside each source file, with a durable record of its original location. Open **Activity & Recovery** to restore files without overwriting existing paths, or permanently delete them. Select several entries, or use **Select all**, to restore or delete them together; the list shows each file's size and the total. Recovery does not free storage until permanent deletion. Keep each recovery folder beside its videos: the parent folder may be renamed or get another drive letter, but files copied to another drive cannot be restored by the app. On FAT32 and exFAT drives, such as SD cards and many USB sticks, Windows file IDs change when a file moves between folders. The app therefore records each file's new identity once it is in Recovery, and restore and permanent deletion require that identity on every drive. On FAT drives they also allow the one-hour timestamp shift that FAT shows after a daylight saving change.

Metadata probes run in a zero-capability Windows AppContainer with a one-process job, memory and CPU limits, bounded output, and a timeout. The broker opens each video read-only, validates it against the scan, and passes only that open handle to ffprobe, which reads it through its seekable `fd:` input. The AppContainer cannot open the original path or any other user file, and original media ACLs are unchanged. No media is copied, so scans need no temporary disk space for videos. Sandbox setup failures stop metadata probing without an unrestricted fallback. CSV exports neutralize formula prefixes before spreadsheet programs open them.

Thumbnails use the same sandbox. ffmpeg receives the validated read-only handle and writes one 320×180 frame of raw pixels to standard output; the app accepts exactly that many bytes and parses no media or image format itself. Files that changed since the scan, failed decodes, oversized output and timeouts leave a placeholder. Only files on screen are read, two at a time, and thumbnail work pauses during scans and removals. Frames are cached in `%LOCALAPPDATA%\DuplicateVideoCleaner\Thumbnails`, keyed by each file's scan snapshot and limited to 96 MB.

Every removal also needs a surviving copy. Before a file is removed, the copy being kept for it (the suggested keeper, or another unselected file of its group or time window) is checked against the scan and held open until the removal finishes. If that copy is missing or changed, the file is kept and the failure asks for a rescan. Files are removed without a surviving copy only when you selected every copy of a recording and acknowledged it in the confirmation. With **Verify identical content**, the app first compares three 64 KB samples of each same-size suggestion with its keeper, then hashes both files in full when the samples agree; files that cannot be read are marked **Verification failed** and files that change while they are read **Changed since scan**. Hash reuse is limited to one verification pass. Before removing a verified duplicate, the app reads both files in full again and compares every byte, including when a different surviving copy takes the original keeper’s place. This adds disk reads. If the comparison fails, the file is kept.

The space shown for permanent deletion is an estimate: compressed, sparse and hard-linked files free less than their size. A file with other hard links frees nothing, and the confirmation says so.

Removal intent and outcome are recorded for each file in `DuplicateCleanupLog.txt` in the scanned folder. If the audit log cannot be written, the app stops further removals and keeps the results of completed removals accurate. After removal, the remaining groups recompute their suggested keeper and confidence.

Results retain the folder and rules used for the scan. Editing the Scan controls does not redirect cleanup logs or change an existing dry-run report's settings. Each export gets distinct filenames. Canceling a scan discards its partial result and stops active metadata probes.

Metadata is validated against the original scan snapshot before probing or using cached results. Changed files require a rescan. Fully cached batches skip sandbox setup. Up to four parser processes run concurrently, depending on the processor count, and each has a 15-second deadline. The cache keeps up to 65,536 results for repeat scans. Scan shows processed files and elapsed time. Activity records enumeration, setup, parsing and cache measurements. Scanning and metadata reading accept files that another program still has open for writing, such as a recording in progress; removal still rejects them. Individual blocked filesystem calls may delay cancellation. Cleanup problems appear in Activity while successful metadata remains available.

Scan diagnostics, report writes and queued preference saves run in the background. Pending preference snapshots coalesce, and closing waits asynchronously for the latest save. Cancel export keeps any completed reports and removes incomplete temporary files. Closing the app while Recovery is being read cancels the discovery. During restore or permanent deletion, the app closes after the file in progress finishes. Individual filesystem calls on slow storage may take time to return before cancellation completes. Recovery rows are created on demand. **Archive completed history** moves verified completed records older than 30 days into `.completed-history` after confirmation. It deletes neither metadata nor media. Incomplete, active, unreadable and unexpected entries stay in place. Normal discovery skips archived history; **Inspect archived payloads** explicitly searches for unexpected archived media.

Startup checks for abandoned sandbox folders (staged ffprobe or ffmpeg tools) at least 24 hours old. Only marked directories owned by the current Windows account, with no live owner or marker lease, qualify. Directory names, AppContainer profile names and ownership markers must agree. Unmarked, malformed, recent, contested and linked locations remain untouched. Cleanup warnings appear in Activity. The app does not broadly delete temporary folders or unrelated AppContainer profiles.

The **Activity & Recovery** page lists the files in Recovery for the scanned folder beside this session's activity, including scan entries that could not be read.

![Activity workspace](docs/screenshots/activity.png)

<details>
<summary>Build and test from source</summary>

You need the .NET 10 SDK on Windows. The SDK version and patch roll-forward policy are in `global.json`. Release packaging also requires PowerShell 7 and Inno Setup 6.

```powershell
dotnet run --project DuplicateVideoCleaner.Tests/DuplicateVideoCleaner.Tests.csproj -c Release
dotnet test DuplicateVideoCleaner.UiTests/DuplicateVideoCleaner.UiTests.csproj -c Release
./build/BuildRelease.ps1
```

`BuildRelease.ps1` runs the tests, publishes the self-contained app, verifies FFmpeg, and builds the setup EXE and portable ZIP from the same payload. Outputs are under `release`; `release/SHA256SUMS.txt` covers both packages. Use `-Force` to replace generated outputs, or `-InnoSetupCompiler <path>` if `ISCC.exe` is not on PATH. The portable directory is also the source for the installer payload.

The reviewed FFmpeg version, dated asset, expected SHA256, source revision, and build-system revision are in `build/FFmpeg.json`. Downloads and cached archives must match the expected hash before extraction. Upstream retires dated assets after a few weeks; retain the verified cache for rebuilds, or list HTTPS copies of the same archive under `mirrors`. Every source must match the expected hash. If no source provides the archive, the build stops and asks for a re-pin.

```powershell
./build/Test-BuildScripts.ps1 -VerifyDependency
./build/Test-InstalledSetup.ps1 -SetupPath ./release/DuplicateVideoCleaner-1.3.1-win-x64-setup.exe -PreviousSetupPath C:/path/to/1.1.3-setup.exe -RequireVirtualMachine -RunUiTests -EvidencePath ./release/installer-acceptance.json
./build/Test-PortablePackage.ps1 -ArchivePath ./release/DuplicateVideoCleaner-1.3.1-win-x64-portable.zip -RequireVirtualMachine -RunUiTests -EvidencePath ./release/portable-acceptance.json
```

The setup check refuses to run if this app is already installed. It uses a temporary install directory and isolated preferences, verifies the payload, bundled ffprobe and ffmpeg, launches the app, and checks uninstall cleanup. Acceptance preserves its evidence. Public release requires VM acceptance of the exact setup checksum, upgrade, preferences, installed UI, and uninstall.

Portable qualification extracts the exact ZIP into a temporary directory, verifies its payload checksums and bundled documentation, launches ffprobe, ffmpeg and the application with isolated preferences, and exercises the extracted application's sandboxed video-review and export flow. Release publication requires both packages to pass qualification. The manual `replace_release` workflow option is restricted to `main`; after successful qualification it replaces the existing release and updates its version tag to the qualified source commit.

Qualification also launches the previous installed application to save non-default settings before upgrading. It independently checks that both applications rewrite the settings fixture and that the expected values remain intact. It checks installed versions and requires the exact candidate app to scan the synthetic video fixture with its bundled ffprobe inside the production sandbox, show duration/resolution and High advisory confidence, and export CSV and text through the UI. The installed-video test requires `DVC_TEST_APP_PATH`; normal source-only test runs report it as skipped. Release qualification supplies that path and requires a fresh success record. Pull requests run the release validation workflow without publishing. CI retains qualification logs, test results and acceptance records separately from the public setup EXE, portable ZIP, and checksum.

To test real video metadata through the UI, use a valid MP4 fixture. Run this in a separate PowerShell session so test overrides end with that session:

```powershell
$env:DVC_TEST_FFPROBE = (Resolve-Path release/DuplicateVideoCleaner-1.3.1-win-x64-portable/tools/ffprobe.exe).Path
$env:DVC_TEST_MEDIA = (Resolve-Path C:/path/to/sample.mp4).Path
dotnet test DuplicateVideoCleaner.UiTests/DuplicateVideoCleaner.UiTests.csproj -c Release --filter MetadataSuccessReachesReviewConfidenceAndExport
Remove-Item Env:DVC_TEST_FFPROBE, Env:DVC_TEST_MEDIA
```

To refresh the README screenshots, run the capture tool in an interactive Windows session with a packaged app and a valid MP4 fixture:

```powershell
dotnet run --project build/ReadmeScreenshots -c Release -- <packaged-app.exe> <sample.mp4> docs/screenshots
```

The tool captures the app with PrintWindow, without including the desktop background.

The core checks cover scanning, settings, sandbox isolation, metadata, confidence, export, object-bound removal and Recovery. Review lists every group and file in virtualised lists, and builds file rows only for the group on screen. Activity keeps the latest 200 entries. The UI checks cover navigation, selection, scan cancellation, confirmation defaults, and review/export behavior.

Selection uses indexed per-file and per-group totals, so toggling one file does not traverse the entire library. Reproduce the synthetic metadata cache and selection measurements with `./build/Measure-Performance.ps1 -FfprobePath ./release/DuplicateVideoCleaner-1.3.1-win-x64-portable/tools/ffprobe.exe`. See [performance measurements and their limits](docs/PERFORMANCE.md). The measurements use generated video and in-memory records, not private recordings or a claim about real-library throughput.

</details>

## Licenses

Duplicate Video Cleaner is available under the [MIT license](LICENSE.txt).

The setup EXE and portable ZIP include FFmpeg's `ffprobe`, `ffmpeg` and shared libraries under LGPL version 3 or later (the build is configured with `--enable-version3`). The app runs them as separate processes and does not modify them. See [FFmpeg notice and corresponding source](FFMPEG-NOTICE.md).
