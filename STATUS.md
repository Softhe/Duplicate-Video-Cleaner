# Status

1.3.0 is released (2026-12-16, `main` at e8054c8).

## 1.3.1: audit fixes (2026-12-23, unreleased)

Branch `t3/codebase-bug-analysis-fixes`. Findings, fixes and limits: [docs/analysis/AUDIT-2026-12-23.md](docs/analysis/AUDIT-2026-12-23.md).

The VM round below tested these packages, built before the review fix for exclusively locked files. New packages are needed for the release:
setup A4ED179FE20DAE7E6AB9D430FD095D9DAFCFBF368485E3369370C8F5C7F69C79, portable 3B440A732A73B5ADE6A9AD53AB6A5034353AB0B42786A26E9B0A8F1224011463.

- Build PC, release build: core 121 passed and 2 skipped, UI 60 passed and 4 skipped. The skipped tests need volumes, ffprobe or a packaged app; the VM ran them.
- VM "TuneKit test LTSC2021 2026-11-30" (Win10 IoT Enterprise LTSC 2021), 2 vCPU / 4 GB:
  - core tests 123/123, with FAT32, exFAT and NTFS disks and real ffprobe;
  - UI tests 60/60, plus the 4 packaged-app tests in each qualification below;
  - portable qualification 4/4; setup qualification 7/7 and 4/4, including uninstall;
  - upgrade from the published 1.3.0 with non-default settings kept;
  - real drive-letter change on FAT32, exFAT and NTFS: 1.3.1 lists, restores and purges Recovery files. The 1.3.0 code lists none of them.
- The first VM run was lost: the guest slept after 30 idle minutes and VMware suspended it. Turn sleep off in this guest before a run (`powercfg /change standby-timeout-ac 0`).
- Review fix after the VM round: a file another program has locked against reading, or locked while verified copies are compared, is now also reported as in use. Unit test: `FileInUse`, 8 combinations. Not yet run in a VM.
- Evidence: `C:\Users\Administrator\TestEvidence\dvc-1.3.1-2026-12-23` (`evidence-full` is the complete run).
- Clean-up: the VM is reverted, powered off, and has only its original snapshot.
- Not tested: network shares, closing a minimised window, Windows 11 in a VM for this version.
- Pending: PR review, CI and release. The README links to v1.3.1 downloads, which work once the release is published.

## Done (version 1.3.0)

- Review safety and UX rework from the first analysis (see CHANGELOG, 1.3.0 section).
- Fixes from the review of the earlier VM testing:
  - Content verification has its own state (`ContentVerification`): Identical, Different, Failed, Changed, Pending, NotApplicable. Different, Failed, Changed and Pending are never auto-ticked under any policy. Changed files cannot be removed.
  - **Retry checks** in Review: reads failed or timed-out metadata again and repeats failed or pending content checks. The selection is kept.
  - Metadata: a timeout or sharing violation is retried once (bounded budget and deadline, cancellable). Failed results are not cached. Retries and recoveries are counted in the scan's performance entry. Content checks report bytes read, hashes and time.
  - Verified duplicates now require a full byte comparison with the actual surviving file before removal. Hashes are reused only within a single verification pass.
  - Freed space is shown as an estimate. Hard-linked files are counted as freeing nothing.
  - The dry-run CSV has ContentCheck, ContentComparedWith and ContentError columns, and the text report summarises the checks.
  - Self-contained sandbox fixture (`DuplicateVideoCleaner.SandboxFixture`), published into the Tests output as `sandbox-fixture\`. A readiness precondition runs before the timeout and cancellation checks.
  - UIA robustness in the packaged-app and window tests:
    - the folder picker is found by a targeted search;
    - UIA timeouts get a bounded retry;
    - a failure saves a screenshot and the visible state (`DVC_TEST_FAILURE_EVIDENCE`);
    - the window is brought to the foreground before keyboard shortcuts;
    - the main window has a 60 s cold-start limit.
  - The review-safety test runs under all three policies, and the evidence requires all three.
- Found in VM testing and fixed: the sandbox could lose the exit code of a parser that exited very quickly (`WindowsProbeSandbox.Start` now opens the process handle while the child is suspended).
- Found in the Win10 LTSC 2021 VM round (2026-12-15, afternoon) and fixed:
  - `dotnet build DuplicateVideoCleaner.slnx` built `SandboxFixture` twice in parallel (solution level and the Tests project's publish) and failed writing its `deps.json`. The solution no longer builds it (`<Build Project="false" />`); the Tests project publishes it.
  - Verified removal reads both files in full, which took minutes per 2 GiB file on the VM's shared HDD, with only a static status. Removal now reports "Removing file N of M…" and the comparison percentage (`FileRemovalService` status, `ReviewWorkspace.RemoveAsync(progress:)`).
- Test tool: `DuplicateVideoCleaner.Tests --measure-verified-removal <parent> <MiB> <pairs> <out.json>` times the scan-time content checks and the removal-time comparison on synthetic files.

## VM qualification of the current packages (Win10 LTSC 2021, 2026-12-16)

Packages (built from the current worktree, final CHANGELOG included; these are the release candidates):
setup C2B3FF0C5FD93E5D363C7B76A8DD1E143901929CB40176BD9CBF3648DA84C34D, portable 578FCAF5F8B90DD1399165D80897D7174EF8E9A44F3F9CF8BB0145652E3E51A8.
Build PC with these packages: core 109 passed and 1 skipped (volumes), UI 55 passed and 4 skipped (packaged-app tests, run in qualification).

VM "TuneKit test LTSC2021 2026-11-30" (Win10 IoT Enterprise LTSC 2021). At boot it installed a pending Windows update (19044.1288 to 19044.7725); the settings were not touched.
- 4 vCPU / 8 GB, on a quiet guest:
  - core tests 110/110, including FAT32/exFAT and real ffprobe;
  - UI tests 55/55;
  - portable qualification 4/4;
  - setup qualification 7/7 and 4/4;
  - verified removal of 2 × 1 GiB took 4.0 s.
- Upgrade from 1.2.0 with settings kept, and A/B 16/16 (published 1.2.0 and candidate, 8/8 each): passed in the same run, while update servicing was still running.
- 2 vCPU / 4 GB:
  - core tests 109 passed and 1 skipped (the volume test runs only in the full phase);
  - UI tests 55/55;
  - portable qualification 4/4;
  - setup qualification 7/7 and 4/4;
  - A/B 8/8.
- Diagnosis of the earlier failures:
  - On 2026-12-15 every UI step failed because the guest desktop was locked after the sleep and resume. SendInput was denied and the screenshots were black. The published 1.2.0 failed the same way.
  - The first run on 2026-12-16 overlapped post-update servicing (TiWorker, disk time up to 900%). UI Automation timed out, the installed app missed its 15 s ready limit, and the disk files left by the stopped run blocked the volume step.
  - None of these were app faults. The runner now records `desktopLocked` for each step, removes leftover disk files, and can rerun selected steps (`-Only`).
- Found and fixed: screen readers read the resolution, duration and size items as "AttributeViewModel { Text = … }". It was already in 1.2.0. `AttributeViewModel.ToString()` now returns the spoken text, and there's a test in `ReviewModelTests`.
- Evidence: `C:\Users\Administrator\TestEvidence\dvc-1.3-rebuilt-2026-12-15`. The run is in `evidence-full-attempt3`, its rerun on the quiet guest in `evidence-full-rerun`, and the 2 vCPU / 4 GB run in `evidence-low`. Earlier attempts and both build logs are there too.
- Clean-up: the VM is reverted to "Clean install + SSH + Tools" and powered off. My snapshot, the .vmx backup and the host temp scripts are deleted. The revert also undid the Windows update, so the guest will install it again at its next boot.

## Original VM qualification (2026-12-15, before full removal comparisons)

The VM evidence below covers the earlier 1.3.0 packages. The new comparison and hash lifetime changes need fresh VM qualification before release.

- Build PC: release build 1.3.0. Core tests 104/104 (2 integration skips) and UI tests 55/55 (4 packaged-app tests need DVC_TEST_APP_PATH).
- VM "TuneKit test LTSC2024" (Win11 IoT Enterprise LTSC 2024, 26100), 4 vCPU / 8 GB:
  - core tests 106/106 with FAT32/exFAT volumes and real ffprobe;
  - UI tests 55/55;
  - portable and setup qualification passed, with review safety under all three policies;
  - upgrade from the published 1.2.0 setup (checksum verified) passed, with settings preserved and the new defaults applied;
  - A/B 16/16.
- Same VM at 2 vCPU / 4 GB: core tests 105/105 (volume test not run in that phase); portable and setup qualification passed; A/B 8/8; UI tests 55/55 twice after the cold-start limit was raised.
- Evidence: `C:\Users\Administrator\TestEvidence\dvc-1.3-2026-12-15`.

## Not tested

- Windows consumer editions, network shares.

## Pending

- See the audit fixes above.
