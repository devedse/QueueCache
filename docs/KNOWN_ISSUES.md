# Known issues and stability

The overview separates work still to do from design limits, missing tests and fixes.
A fix can have a remaining verification gap. The [verification record](#verification-record)
names the builds tested. Most results are from one recoverable 4-vCPU Windows 11 VM on
Ceph-backed storage. Physical PC results are identified separately. See also
[testing](TESTING.md) and [performance](PERFORMANCE.md).

## Overview

### GitHub issues reviewed on 16 December 2026

| Issue | Status | Remaining work |
|---|---|---|
| [#32 · Write ordering on C:](https://github.com/devedse/QueueCache/issues/32) | Implemented, planned VM qualification complete | Decide when to recommend it. All seven ordered NTFS reset scenarios passed across several builds. The unordered early-churn control damaged NTFS. Ordering stays off by default. [Scope and caveats](#fast-mode-without-write-ordering-can-damage-the-file-system-in-a-crash) · [Measured cost](PERFORMANCE.md#c-ordering-final-32) |
| [#30 · High-watermark check](https://github.com/devedse/QueueCache/issues/30) | [Closed as not reproduced](https://github.com/devedse/QueueCache/issues/30#issuecomment-7783344896) | Keep the strict counters. Reopen the investigation if it recurs. The [plan-189 failure](#high-watermark-pressure-check-stopped-the-plan-189-release-campaign) remains unexplained. |
| [#29 · Background saves for images in RAM](https://github.com/devedse/QueueCache/issues/29) | Optional feature, low priority | Full residency with continuous write-back is still a proposal. [#28](https://github.com/devedse/QueueCache/issues/28) optimized explicit saves. A cached VHDX does not guarantee full residency. |

### Open work

| Area | Status |
|---|---|
| [Paging recognition](#paging-recognition-reads-a-field-windows-reserves) | File-object lifetime and unflagged splits remain open. No reference misses in the guarded 0.4.955.1 sample. |
| [Installer trust](#the-driver-is-test-signed) | Stable drivers are Microsoft-signed. Installer signing, publisher verification and full client qualification remain open. |
| [Desktop telemetry](#desktop-telemetry-is-partial) | Stale volume state and lifetime counters are labelled. Detailed trigger and wait reasons remain in diagnostics. |

### Known limits and trade-offs

| Behavior | Reason |
|---|---|
| [Fast mode without write ordering: a crash can damage the file system](#fast-mode-without-write-ordering-can-damage-the-file-system-in-a-crash) | Ordering stays off by default because of the cost for flush-heavy workloads. See #13 for NTFS data drives and #32 for C:. |
| [Raw disk reads and writes bypass the cache](#raw-disk-reads-and-writes-bypass-the-cache-by-design) | By design |
| [Strict: scattered writes run at the disk's speed](#strict-scattered-writes-run-at-the-disks-speed-by-design) | By design since 0.4.825.1 ([#16](https://github.com/devedse/QueueCache/issues/16): a flush no longer stops writing for minutes) |
| [Low-priority programs read cached data up to 30% slower](#low-priority-programs-read-cached-data-slower-performance) | Not planned (Windows scheduling) |
| [ReFS: fewer requests take the fast caller-thread path](#refs-fewer-requests-take-the-fast-caller-thread-path-performance) | Not planned (measured trade-off) |
| [A re-read file briefly takes space from a random workload](#a-re-read-file-briefly-takes-space-from-a-random-workload-performance) | By design (most recent read wins) |
| [A request only partly in RAM is read entirely from disk](#a-request-only-partly-in-ram-is-read-entirely-from-disk-performance) | Not planned (under 1% of disk traffic) |
| [An older build may not install over a newer one](#an-older-build-may-not-install-over-a-newer-one) | By design (no migration) |
| [Found by review, not fixed](#found-by-review-not-fixed) | Unlikely, or no safe small fix known |

### Verification gaps

| Area | Scope still to cover |
|---|---|
| [Hibernate, Fast Startup and surprise removal](#not-yet-proven) | Not in the maintained matrix; sleep (S3) passed on one real PC; the test VM's firmware offers no hibernation |
| [Cached system disk (C:): full boot, paging and hibernation acceptance](#not-yet-proven) | Restart soaks and a crash dump on the VM (0.4.810.1); restart, sleep and start-with-Windows checks on one real PC |
| [Strict and foreground cost of the drain default](#not-yet-proven) | Not measured in isolation |
| [Asynchronous TRIM: the fence's holding path is unexercised](#trim-no-longer-waits-for-unrelated-drain-writes) | NTFS serialized the tested writes behind file-level TRIM |
| [Faults during the busy window, every fault point at every parallelism, Windows memory pressure](#not-yet-proven) | Open |
| [Recovery of interrupted suites beyond `read-tail-decision`](#not-yet-proven) | Shared restore path, host-tested |
| [Hard disks, SATA and NVMe SSDs](#not-yet-proven) | One Ceph-backed VM measured; one iSCSI-booted PC ran functional checks |
| [Test-VM fixture margins (RAM-disk headroom, fragmented lab volume)](#not-yet-proven) | Test harness only |

### Implemented fixes

The linked sections give test results and remaining gaps. Historical failures stay in
the record even when a later run passed.

| Issue | Fixed | Change and evidence |
|---|:-:|---|
| Windows or programs on a cached C: could crash after a disk error: page-ins of file data were refused while the failed write waited for Retry | ✅ | After 0.4.990.1; in Stable releases after 0.4.979.1. A regression of [#19](https://github.com/devedse/QueueCache/issues/19) (0.4.810.1). After a failed write such page-ins now go to the disk again, except for the data that only RAM still has. The same holds for data of which the cache has a clean copy. Reproduced and fixed with the driver code on a simulated disk; `ordering-faults` checks both. |
| With write ordering on, a power cut shortly after a cache was started or resumed could still damage NTFS | ✅ | After 0.4.990.1; in Stable releases after 0.4.979.1. Data written while the cache was off could still be in the disk's own memory, and the first flush after that did not store it. It does now. Reproduced and fixed with the driver code on a simulated disk; not tested with a power cut on Windows. |
| A flush that the disk refused at once was reported as done | ✅ | After 0.4.990.1; in Stable releases after 0.4.979.1. Affected Strict, an explicit flush, turning a cache off and write ordering. No writes were lost by it: failed writes were always noticed. |
| A cache with 0% writes (read-only) flushed the disk for every write | ✅ | After 0.4.990.1; in Stable releases after 0.4.979.1. On a simulated disk 200 writes made 200 flushes, now none. A program's own flush now reaches the disk also in Fast mode, because such a cache holds nothing in RAM. `pressure` checks both. With write ordering on, the disk is still flushed around every write. |
| With clusters smaller than 4 KiB, old data could still reach the page file | ✅ | After 0.4.990.1; in Stable releases after 0.4.979.1. The page-file fix below skipped clean cached copies. Reproduced on a simulated disk. NTFS uses 4 KiB clusters by default, where this cannot happen. |
| Other driver corrections | ✅ | After 0.4.990.1; in Stable releases after 0.4.979.1. A RAM disk now answers the verify command that `chkdsk /r` uses to look for bad sectors. Windows allows only a quick format of a RAM disk, because the disk is thin-provisioned. A RAM disk that is removed waits for its last queued requests. Loading a disk that is not removable no longer turns its cache off. Only administrators can send QueueCache's changing commands to a volume. A formatted RAM disk gets Direct access back at its next start, and the app says why it is off. |
| Uninstall removed the driver and caches before asking for confirmation | ✅ | After 0.4.990.1. Choosing No now changes nothing. |
| Setup could neither update, repair nor remove QueueCache when the RAM disk adapter was disabled, or when its service could not start and a virtual disk started with Windows | ✅ | After 0.4.990.1. Setup replaces an adapter that is proven to hold no RAM, and ignores what a disk was in an earlier Windows session. It also says which disk to stop, and how to go on when the service that should stop it does not run. |
| QueueCache installed outside Program Files let every user replace a program that Windows runs as SYSTEM | ✅ | After 0.4.990.1. Setup creates a protected folder, or refuses one it cannot protect. An existing installation is protected at its next update; if a folder above it can still be changed by others, setup says so and continues. An installation in Program Files was never affected. |
| Stable setup needed internet access | ✅ | After 0.4.998.1. Windows checks with a list from Microsoft whether a driver certificate was withdrawn. Setup refused when that list was a few days old and the PC was offline, or when certificate updates are switched off. It now continues and says so. A certificate known to be withdrawn, a changed file and any other signature problem are still refused. |
| Other setup corrections | ✅ | After 0.4.990.1. PATH entries of other programs keep their variables. A compressed system drive no longer stops driver setup halfway. Cancelling setup starts the virtual-disk service again. |
| A virtual disk with a failed start or a missing image file could not be started, forgotten or updated | ✅ | After 0.4.990.1. It is now Stopped and says why. A damaged operation record of one disk is written again instead of blocking that disk. |
| A program with an open file on an image-in-RAM disk could prevent its save at shutdown | ✅ | After 0.4.990.1. At shutdown, after 5 seconds of asking, the service dismounts the volume, as Windows does moments later. |
| A saved cache did not come back when Windows gave its volume another letter | ✅ | After 0.4.990.1. Saved settings follow the volume. |
| Problems with the cache of a disk image were not shown in the app | ✅ | After 0.4.990.1. Its page shows them with Retry, and **Flush all** includes these caches. The app no longer stops updating when one volume does not answer. |
| [Page-file data could be overwritten by a deleted file's old writes](#a-page-file-write-drops-older-cached-writes-of-its-clusters) | ✅ | After 0.4.980.1; in Stable releases after 0.4.979.1. Only with write ordering off, and mainly without TRIM. The same test crashed Windows on the Stable driver and passed on 0.4.982.1. |
| Rare hangs around TRIM and memory changes with write ordering | ✅ | After 0.4.980.1; in Stable releases after 0.4.979.1. TRIM and Release waited without a timeout on an event that other threads also clear. Configure could restart the save-point numbers while a flush for them was still running. Both were found by reading the code. Neither race has been forced in a test. |
| The app answered a Windows shutdown or sign-out like a click on the close button: it cancelled it and hid its window | ✅ | After 0.4.984.1. Only the user closing the window hides it now. No user impact was seen: with the window open, 0.4.984.1 did not delay an unforced restart on the VM (4 s until Windows was down). |
| Opening **Cache settings** of a virtual disk closed the whole app when Windows failed to list the volumes | ✅ | After 0.4.984.1. The disk shows the error instead. |
| A disk image whose start failed late, for example with too little free RAM for its cache, stayed attached and needed recovery | ✅ | After 0.4.986.1. The cleanup opened the volume it had just locked, which Windows refuses. It now uses the locking handle, so the image is detached and can start again. |
| `qcache disk cache` dropped a disk image's write ordering at its next start, without a message | ✅ | After 0.4.984.1. The stored choice is kept, and `--write-ordering` sets it. |
| A power loss while setup copied the driver could leave a damaged file, and setup then failed every time (exit 41) | ✅ | After 0.4.984.1. Setup replaces a copy whose hash is wrong. |
| A failed update left the virtual-disk service stopped until Windows restarted | ✅ | After 0.4.986.1. Setup starts it again if it failed before replacing the RAM disk driver. |
| A shadow copy of a RAM disk, taken while Direct writes were being turned on, could miss later writes | ✅ | After 0.4.984.1; in Stable releases after 0.4.979.1. Found by reading the code. A model of every order of the three operations showed the gap before the fix and none after it. The race was not forced on Windows. |
| One damaged file kept every saved cache and virtual disk from starting | ✅ | After 0.4.980.1. A crash or power loss could damage the small file that records a completed startup restore. The disk service then stopped at every start, so no saved cache came back. A damaged record is now logged and written again; a volume that already has a cache keeps it. One damaged virtual disk record or saved cache setting no longer hides the others, and a record with only its previous copy stays listed. Deleting an image refuses while any record is unreadable. Host tests cover empty, zero-filled, cut-short and missing files. On the VM (0.4.982.1) the saved cache came back after a restart with both copies damaged, and a cache with changed settings kept them. |
| [Setup always requested a restart](#setup-no-longer-restarts-or-reports-success-after-driver-setup-fails) | ✅ | 0.4.973.1 Lab reuses matching drivers and restarts the managed service. The VM requested a restart for changed or pending drivers and skipped it for unchanged drivers. |
| Activity chart only showed values on the lines | ✅ | 0.4.971.1 Beta and 0.4.972.1 Stable. A headless test checks a pointer between gridlines. |
| [The ordering test started on a disk that rejects file-level TRIM (R18)](#file-level-trim-on-the-test-disk-r18) | ✅ | 0.4.958.1 checks file-level TRIM before running and captures the lower error for queued requests. The VM's Q: disk still rejects this operation. Use the NTFS lab VHDX. |
| [Standalone verification could leave a broker-managed cache paused](#standalone-verification-can-leave-a-broker-managed-cache-paused) | ✅ | Observed on 0.4.959.1 Lab. 0.4.964.1 refused the managed volume before recording recovery data or changing the cache. An ordinary volume still passed. |
| A failed first length query could leave the volume worker or removal waiting forever | ✅ | Query state and completion now change under the same lock. Waiters see the outcome and a later request can retry. The exact race has no forced test. |
| [Large writes could lose sectors at a partial edge (R2)](#large-writes-no-longer-share-a-partly-covered-cache-block-with-an-offloaded-copy) | ✅ | Only whole cache blocks qualify for copy offload. Four shared-block checks passed on 0.4.959.1, including Deferred Fast admission (R2d). |
| [A direct write could release a block still in use by a reader (R2b)](#a-direct-write-no-longer-releases-a-cached-block-that-a-read-of-its-other-sectors-still-uses) | ✅ | Readers keep their reference. Host model covered, exact VM interleaving unforced. |
| [Setup could restart or report success after driver failure (R8, R8a, R17)](#setup-no-longer-restarts-or-reports-success-after-driver-setup-fails) | ✅ | Failure suppresses the restart. Setup checks staging and rollback, with separate failure codes. Real rollback and offline recovery still need testing. |
| [Settings rollback and retry after failed Disable (R6, R6a, R6b)](#a-failed-settings-change-reports-what-the-driver-reads-back) | ✅ | Reports the observed state. Both Retry cases passed on 0.4.954.1. Exact mode 2 rollback has host coverage only. |
| [Inactive volumes started 25 threads (R5)](#inactive-volumes-no-longer-start-cache-threads) | ✅ | One worker per inactive volume on 0.4.947.1. Ten configure and remove cycles showed no growth. |
| [Optional setup failures could prevent volume startup (R9)](#optional-setup-failures-no-longer-stop-a-volume-from-starting) | ✅ | The selector and optional devices no longer gate startup. Some failure modes remain untested. |
| [A power request could fail or overtake a drain (R3, R3a)](#a-failed-drain-no-longer-fails-a-device-power-request) | ✅ | Lab device passed healthy and failed-drain ordering under Verifier on 0.4.962.1. Real volume power delivery is still open (R10). |
| Found by review (R16): a failed thread reference could leave a RAM disk worker using a freed adapter. A worker entering sleep could also miss the shutdown signal and hang removal. | ✅ | Included in stage 2 (`6a1f7b0`). The adapter keeps each kernel handle through join and signals under the worker lock. Partial startup and adapter removal await VM verification. |
| [RAM disk reset left queued writes outstanding (R4, R4a, R4b)](#a-storport-bus-reset-completes-the-ram-disks-queued-writes) | ✅ | Fixed the Verifier crash in 0.4.948.1. All six reset cases passed on 0.4.954.1, including an interrupted write and retry on an isolated adapter. |
| [Nested volume requests could exhaust the kernel stack](#the-filter-no-longer-reserves-its-management-replies-on-every-requests-stack) | ✅ | 0.4.948.1 reduced the dispatch frame from 3.2 KiB to 304 bytes. All six volume cases passed under Verifier. |
| [Distribution drivers included Lab controls (R12, R12a)](#distribution-builds-leave-out-the-lab-controls) | ✅ | Distribution excludes injection. CI verified both signed drivers as Distribution. Installed control refusals still need testing. |
| [Platform and package trust checks were missing (R13, R13a)](#setup-checks-the-platform-and-has-a-production-trust-path) | ✅ | CI verified the signed 0.4.968.1 drivers and assembled two Stable releases. Platform refusals and end-to-end client qualification remain open. |
| [The updater could install test builds without asking (R14, R14a)](#update-queuecache-asks-whether-to-include-beta-builds) | ✅ | Stable is the default. Beta and Alpha are opt-in. Mock checks cover all channels. A live update to Stable 0.4.1002.1 through the app passed; one from Stable 0.4.979.1 is untested. |
| A saved cache stayed off after a restart when its volume had changed size. Seen on a PC booted from iSCSI: C: was 95 MiB smaller after a Windows update, and the recovery partition began exactly at its new end. The app showed “No cache” during the wait, then “Not restored” | ✅ | Stable 0.4.1005.1: only the volume and its disk must match. The cache is restored and the new size saved. Fixed in the app and the service; the driver is unchanged. Tested with simulated volumes. On that PC, C: showed Waiting and came back after a restart with 0.4.1005.1 |
| Saved caches and virtual disks came back about two minutes after Windows started, because the service was registered with a delayed start. A volume that was missing at that moment was not tried again | ✅ | The build after 0.4.1006.1: the service starts together with Windows. A volume, image or save drive that is not there yet is tried again for 10 minutes. An update changes the existing service. The decisions are tested with simulated volumes. Not yet tested on Windows: the early start itself, a disk that appears late, and a slow PC, where Windows gives a service 30 s to respond |
| Opening QueueCache early after sign-in showed “No cache” and offered Add cache while Windows was still starting the service | ✅ | Saved volumes show Starting until the driver or service reports the outcome. Add and startup retries recheck the cache under the same configuration lock. Tested with simulated service transitions and headless views in both themes. The wait and the restored cache were also seen on a PC with 0.4.1005.1 |
| The memory-map pop-out belonged to the main window: it always stayed in front of it, and Windows hid it whenever the main window was minimized, so OBS could neither list nor capture it then | ✅ | The build after 0.4.926.1: the pop-out is a window of its own with a taskbar button; it opens on the main window's screen and stays open while the main window is minimized or hidden in the notification area. In OBS, choose the "Windows 10 (1903 and up)" capture method: QueueCache windows have no image for the older BitBlt method, which gives a black capture. Checked in the headless UI tests, not yet on Windows |
| Builds up to 0.4.925.1 shipped .NET runtime 10.0.15, without the .NET security fixes of 8 December 2026. Most are in parts QueueCache does not use (ASP.NET Core, HTTP/3, sockets, TLS on Linux, ZIP, COSE, WinHttpHandler); two limit the cost of untrusted JSON, and the only JSON QueueCache receives from another process comes through a pipe that only administrators can open | ✅ | The build after 0.4.925.1: .NET 11.0.1 (SDK 11.0.101), with System.CommandLine 3.0.1, Avalonia 12.2.1, System.Management 11.0.1, WDK/SDK packages 10.0.28000.3231 and nuget.exe 8.0.1 for the driver toolchain. CLI help and errors and the desktop views are unchanged; the driver built with the newer WDK first ran on the VM as 0.4.947.1 (stabilization verification) |
| Driver setup failed with "A required privilege is not held by the client" on one PC (Windows 11 build 26300, built-in Administrator), only when the installer ran it: compiling setup's C# helper with `Add-Type` failed (Windows error 1314); the same script run from an elevated window worked. Nothing was changed on that PC | ✅ | The build after 0.4.924.1: setup declares its Windows calls in memory instead of compiling them, and its log records the failing statement, the Windows error code and the full exception. CI checks those calls in Windows PowerShell 5.1. Why the installer's process could not compile is unproven |
| A crash in Fast mode could damage NTFS, with no setting to prevent it ([#13](https://github.com/devedse/QueueCache/issues/13)) | ✅ | 0.4.882.1 with write ordering on (off by default; that release did not support C:): seven VM power cuts on an NTFS data volume left NTFS clean, while the same test with ordering off damaged it. Physical power loss and other file systems are not tested |
| Write ordering only: a TRIM arriving while ordering was selected on a disabled cache could leave drainer zero's group flush in flight across a cache release, which then reported the draining group past the open group (found by plan 197) | ✅ | 0.4.868.1 (release waits for the group flush; a finished group flush never moves past the open group). No lab hook forces the race; the sustained suite that hit it passed afterwards |
| Strict stopped all writing for 100 s or more after a burst of random writes: every flush (NTFS sends them on its own) waited for the whole backlog ([#16](https://github.com/devedse/QueueCache/issues/16)) | ✅ | 0.4.825.1 (backlog limited to about 2 s of write-out; 0.4.810.1 sent write-through writes direct) |
| Files read through Windows' file cache (Explorer copies, most programs) and mapped files never entered the read cache ([#19](https://github.com/devedse/QueueCache/issues/19)) | ✅ | 0.4.810.1 (page-ins of file data are kept from a driver-owned copy of the disk data; a 1 GiB re-read after Windows' standby memory is purged: 275 → 2,254 MiB/s) |
| Detaching a virtual disk (VHD/VHDX) lost a Fast cache's pending writes: Windows removes the volume without asking first ([#21](https://github.com/devedse/QueueCache/issues/21)) | ✅ | 0.4.803.1 (written out when the file system releases the volume; `volumes/volume-detach`, plan 172) |
| A failed startup restore warning could reappear after adding and removing a cache | ✅ | Cache changes clear the stale desktop result immediately. **Dismiss** acknowledges one failed attempt per user. Headless checks cover relaunch, later failures and active RAM retries. The live VM upgrade still needs checking. |
| A saved cache, or a RAM disk that starts with Windows, stayed off after a restart when RAM was briefly short ([#12](https://github.com/devedse/QueueCache/issues/12)) | ✅ | 0.4.803.1 (retried every 15 s for 10 minutes; the app and `qcache volume list` show a cache waiting for RAM or not restored) |
| A large image in RAM on a slow disk was not saved at shutdown: the service stopped trying after 110 s, without telling anyone ([#22](https://github.com/devedse/QueueCache/issues/22)) | ✅ | 0.4.803.1 (no time limit while the save makes progress; the app shows the expected time before and the outcome after the restart); 0.4.825.1: Windows waits at most 1 hour |
| Detailed Windows shutdown messages required a manual policy edit; VHDX creation did not recommend them ([#22](https://github.com/devedse/QueueCache/issues/22)) | ✅ | Settings and VHDX creation expose the actual Windows policy, refresh external edits, report suppression/errors and explain the limits. Dynamic percentages were investigated but are not a supported feature; faster saves moved to #28 |
| Saving a small change always copied the whole image to a new checkpoint ([#28](https://github.com/devedse/QueueCache/issues/28), split from #22) | ✅ | 0.4.840.1: eligible older checkpoints receive direct payload updates, with full verification, safe fallback and export protection. Nine Windows checks passed. Half-filled 1 GiB images saved 21–22% elapsed time in a short observation; mostly empty images had no consistent time gain. [Measured scope](PERFORMANCE.md#checkpoint-reuse-28). A live crash during commit remains untested |
| Every Windows shutdown waited for the virtual-disk service (Service Control Manager event 7043), and image-in-RAM saves at shutdown ran only in the short final phase: the service answered the wrong control code for Windows' early shutdown notice | ✅ | 0.4.796.1 ([#23](https://github.com/devedse/QueueCache/issues/23)) |
| QueueCache's System log entry for a removed volume (`qcachelab` event 157) had no text, and was written for every removed volume, cached or not | ✅ | 0.4.796.1: only cached volumes; event 1 (writes were pending, with the byte count) or 2 (nothing pending), with text |
| A refused image or evidence folder's error did not say how to fix it | ✅ | 0.4.796.1 (names the `icacls` command; never for a drive root) |
| Setup failed, and the app listed no volumes, on a PC whose Storage Management provider lists no disks (seen on an iSCSI-booted Windows 11) | ✅ | Setup 0.4.781.1; app, CLI and cache targets 0.4.784.1 (disks and volumes are read natively, without `Get-Disk`/`Get-Volume`) |
| A failed setup could leave the new boot-start filter registered without the rest of the installation | ✅ | 0.4.782.1 (the filter is registered last; one rollback succeeded on the VM with 0.4.788.1. See R8a for failure handling) |
| Every install rewrote the desktop update files and shortcut, moving their icons | ✅ | 0.4.782.1 (written only when missing or changed) |
| [Writing new files, including the drain to disk, was too slow (#15)](PERFORMANCE.md#drain-15-status) | ✅ | Native 0.4.776.1: Eager 2 MiB × 8, read-aware limit 2, asynchronous TRIM for new caches |
| [Each TRIM waited for every drain write in flight, stalling writes for seconds](#trim-no-longer-waits-for-unrelated-drain-writes) | ✅ | Native 0.4.766.1 (overlapping writes only); asynchronous since 0.4.771.1, default with 0.4.776.1 |
| Ordinary cache misses reached the disk one at a time, and requeued service reads could repeatedly delay older misses (#14) | ✅ | 0.4.687.1: bounded misses overlap and requeueing keeps arrival order |
| New cache tasks drained in small 256 KiB batches with two writes in flight | ✅ | 0.4.687.1 (1024 KiB × 4); 2 MiB × 8 Eager since native 0.4.776.1. Saved profiles keep their settings |
| With "keep written data" off, re-reading a large file (reads over 1 MiB) while it drained could return an older 256 KiB piece; the disk was always right | ✅ | 0.4.601.1 (found by `stress-races`) |
| One program reading a RAM disk topped out at about 26 GB/s whatever its queue depth | ✅ | 0.4.583.1: queued reads overlap, 47,583 MB/s ([findings](PERFORMANCE.md#ram-disk-asynchronous-split-reads-accepted-pr-9)) |
| Sequential cached reads up to 45% slower after drop-clean and refill | ✅ | 0.4.431.1 chunk allocator; 0.4.434.1 prefetch and coalesced copies |
| A read miss was kept from the application's own buffer, so a program changing its buffer mid-read changed what others read | ✅ | 0.4.169.1 (driver-owned miss buffer) |
| Programs on a cached C: crashed: page-in misses were kept from a buffer that can repeat a shared page (0.4.148.1–0.4.162.1) | ✅ | 0.4.166.1 |
| Random 4K Q32 writes fell from about 300,000/s to 35,000/s while write-back ran | ✅ | 0.4.154.1 |
| Restart with a C: profile hung: a paging read queued behind the worker forwarding a shutdown request (0.4.117.1–0.4.125.1) | ✅ | 0.4.128.1 |
| Bugcheck 0x7A restarting with dirty C: data: requests failed after the shutdown drain (0.4.111.1 and earlier) | ✅ | 0.4.117.1 |
| Bugcheck 0x7E (divide by zero) after a cache release (0.4.99.1–0.4.104.1) | ✅ | The build after 0.4.104.1 |
| Processes faulted after booting with a C: Fast profile and fixed pagefile (0.4.83.1) | ✅ | 0.4.87.1 (paging I/O bypasses RAM caching) |
| PC reset during boot with C:'s volume cached; volume extend failed; shadow copies froze the PC or timed out; a cache on a raw volume could not be removed; a test left Q: at 256 MiB | ✅ | Volume filter, 2026-09-28 |
| SMART and pass-through commands were refused or drained the cache | ✅ | Volume filter (commands no longer reach the cache) |
| One failed lower allocation during a drain faulted the cache | ✅ | Plan 48 (retried for about 5 s) |

<a id="open-issues"></a>

## Issues and limitations

### Fast mode without write ordering can damage the file system in a crash

In Fast mode a save can finish when the data is in RAM, including application
flushes and write-through requests; QueueCache writes it to disk later. A crash
can lose those writes; that is Fast mode's accepted volatility. With write
ordering off, the default, a crash can also damage the file system, because
pending writes reach the disk in any order. On 0.4.810.1, with the default drain, six power cuts (three
right after 10,000 new unflushed files, three during a churn's write-out) left NTFS
clean and every file older than about 10 seconds intact; up to 9,994 of the newest
unflushed files were lost or damaged. On 0.4.604.1 the same burst left NTFS needing
offline repair, and on 0.4.882.1 an early-churn cut damaged NTFS (below). Clean
cuts are therefore evidence, not a guarantee. Another write-back cache tested
the same way also damaged NTFS when cut during its write-out.
[Evidence and scope](COMPARISON.md#power-cut-while-the-cache-is-writing).

**Write ordering** prevents that damage; it closed
[#13](https://github.com/devedse/QueueCache/issues/13) on 2026-10-28 for NTFS data volumes. With it on, writes after a filesystem
flush or a write-through write stay in RAM until
everything before that point and a real lower flush have completed; old dirty
versions are kept across those boundaries, and TRIM is ordered with them (since
plan 216 a TRIM completes once queued instead of holding the file system, and since
plan 217 an explicit cache flush waits for the save points before it without
holding other requests). Since
plan 196 there is one mode (the former lab mode 3); the original mode 1, which also
sealed before each write-through, and mode 2, which woke every drain thread for each
write, were removed. It is an advanced per-cache setting, off by default, in the
app's Advanced tuning and as `qcache policy apply --write-ordering`; saved profiles
keep it ([details](CACHE_POLICIES.md#fast-write-ordering-13)). On the Windows
volume it needs a matching V28 driver; its qualification there ran in
[#32](https://github.com/devedse/QueueCache/issues/32) (results below; the scope
decision is still open). Older drivers refuse volumes registered for
paging, hibernation or dumps. Windows registered C: for paging even with page files
and crash dumps off; moving them to Q: was refused because the VM disks are hot-pluggable.

The new C: pressure workload uses plan 208: it replaces the initial file patterns
and checks the last acknowledged write in each file after releasing the cache.
Plan 207's identical rewrites could miss lost writes; that test gap was found and
fixed before any VM run was credited. The C: results are below.

The first plan-208 targeted run stopped in the disabled-cache lab fixture:
inactive pass-through prevented its synthetic page-file write from reaching the
worker, so it never learned the range the check expected to invalidate. Its run
was incomplete and restoration succeeded. Plan 209 keeps worker routing active
only while the explicit synthetic-paging lab override is armed and records
invalidation counters before asserting. Production inactive routing is unchanged.

The first guarded C: pressure run on 0.4.896.1 was INCOMPLETE: its unbounded
flushed-file writer accumulated about 2,400 pending save points under the artificial
100 ms drain delay. A new paging-file range needed the required full boundary,
and Windows stalled while it drained; pressure workers exceeded their deadlines.
The runner cleared the delay and restored the original C: cache without a reboot.
There were no cache errors or safe-range overlaps in the retained samples, but
missing telemetry and completion records prevent a correctness/latency pass.
Plan 210 caps the writer at two flushed writes/s with the original RAM pressure,
duration, heartbeat limit and final-byte requirements. **A growing paging file
could still pause Windows behind a large flush backlog** (fixed in plans 219/220,
below). The bounded test did not remove or qualify that limitation. C: reset
qualification remained pending.

On 0.4.897.1 under Driver Verifier, all 22 targeted ordering checks completed
and restored. The bounded plan-210 C: pressure check also completed and restored:
10.125 GiB locked RAM, a 4 GiB pager and 240 acknowledged flushed writes over
two minutes. All 128 files held their latest acknowledged bytes after release;
886 page-file bypasses occurred, including while earlier saves were held.
There were no unidentified barriers, safe-range overlaps or cache errors;
the longest heartbeat gap was 0.484 s and complete telemetry's largest gap
was 1.211 s. Ordered paging recognition had zero reference misses and exact
program-file reads; that short recognition window itself saw no page-file
writes. These are live correctness results, not C: crash qualification.

The cost comparison remains unqualified. Its first window had leaked browser
processes and missing telemetry. The corrected off control's heartbeat met the
limit, but the resident observer still missed coverage while checking its stop
file. Plan 211 moves that filesystem poll off the sampling thread and retains
the strict coverage requirements. The incomplete attempts are preserved;
original settings/apps were restored and no C: reset followed.
[Evidence and limits](PERFORMANCE.md#c-ordering-cost-observer-32).
The fresh 0.4.898.1 pressure run still missed coverage despite a healthy heartbeat;
it restored successfully but has no credited final-byte pass. A diagnostic trace
found runtime suspension and tracing-induced paging, without establishing the
untraced pause's root cause. Plan 212 protects a bounded observer working set and
requires applied/restored limits. On 0.4.900.1 the fresh untraced bounded run
passed and restored: all 128 latest-generation files exact, heartbeat maximum
0.209 s and complete telemetry's maximum gap 1.097 s. Applied observer limits
restored exactly, and all 22 ordering checks and recognition also passed.
The pressure workload and coverage gates are unchanged. This bounded pass does
not resolve saturated-backlog paging latency or qualify C: crashes.

The latest 0.4.900.1 cost attempt stopped after an ordering-on observer gap of
234.211 s during final write-out, after the four timed workloads. The first off
control completed; the final off control was not started, so there is still no
accepted cost comparison. The pressure heartbeat was below 0.27 s in both arms
but did not cover the later gap. Disk progress and zero retained I/O errors do
not prove responsiveness during that missing interval. Original settings/apps
were restored and evidence hash-verified; no C: power-cut test followed.
The maintained plan-213 `system-ordering-drain` diagnostic keeps a separate
heartbeat and queue telemetry through the final flush/cleanup. On 0.4.902.1 it
completed/restored with maximum telemetry/heartbeat gaps 0.242 / 0.127 s;
flush-only work did not reproduce the earlier gap. Plan 214 adds the preceding
memory-pressure condition as a separate diagnostic. The cause is still open.
On 0.4.903.1 the pressure-conditioned workload also completed with full monitoring
coverage (maximum heartbeat gap 0.522 s), but its overall run failed restoration:
an ordering-mode control returned ERROR_BUSY after the cache was disabled and
drained. Inspection found an empty paused cache with no recorded errors. The
recovery command then selected the image-only disabled/released restoration path
because it discarded the recorded suite. The candidate fix preserves that suite
and budget, and shares bounded, health-checked ordering selection with configuration
changes. Host contracts cover transient BUSY, faults, changed identity/errors and
recovery routing, including rejection of missing suite/budget fields. Official
recovery with the verified 0.4.904.1 controller against the unchanged 0.4.903.1
native drivers restored the original cache, policies and saved profiles without
a reboot. All 1,937 exported records were hash-verified. The original failed run
remains failed, and this result does not qualify the cost comparison or C: cuts.

The fresh 0.4.905.1 cost attempt again stopped before its final off control:
ordering-on telemetry remained complete, but the independent heartbeat lost
261.738 s during final write-out. A separate diagnostic trace reproduced long
page-in waits (143.895 s for the heartbeat's runtime page, then 29.181 s for
another page). The telemetry GC thread also waited on a page-in during its
81.252 s runtime suspension. The trace lost no events and restoration succeeded.
Detailed selection timing had been turned off by the workload's desktop launch;
its older read-size rejection is not evidence of the later blockage. The exact
read fence remains under investigation. A reduced official lab case on unchanged
0.4.905.1 reproduced a page-in waiting behind a queued application flush during
an explicit drain: the 64 KiB paging read arrived, both flushes stayed pending,
and no service read completed before the five-second hold ended. Published final
timing recorded 49 fence rejections with the last selection an application flush.
Restoration succeeded. The candidate allows independent reads across those
queued flushes in a healthy enabled Fast drain; it retains older-write overlap,
control/TRIM and Strict/lifecycle fences. At that point native validation, a fresh cost window, C: cuts and
release qualification were still pending. Later results follow.

On 0.4.906.1 under Driver Verifier that regression passed (the page-in completed
in 0.0009 s with both flushes held), and all 22 ordering checks, the bounded C:
pressure check (128 exact files, heartbeat maximum 0.239 s, telemetry 0.294 s) and
ordered paging recognition passed and restored. The next cost window (Verifier off)
first stopped in its off arm on a fixture fault: the app-launch fixture misread a
job's process list while Edge exited, and now retries that transient state for up
to two seconds. In the fresh repeat the first off arm passed (maximum telemetry /
heartbeat gaps 0.384 / 0.388 s), but the ordering-on arm's heartbeat again lost
262.529 s after the flush-heavy step, as on 0.4.905.1 (261.738 s): the read fix
alone did not remove the pause. Its telemetry shows the cause. The step left about
190,000 save points (1,958 MiB) in RAM, and with ordering on a TRIM completed only
after every earlier save point and its lower flush were on the disk. NTFS waited
on one TRIM for more than five minutes while the drain wrote about 640 save points
per second. No write reached the cache although free space rose from 13 to
1,387 MiB, and every page-in that reached the driver completed. Plan 216 completes
an ordered TRIM when it is queued, like a write; the drain sends its lower TRIM
after every earlier group and that group's flush, so crash ordering is unchanged
([TRIM](#trim-no-longer-waits-for-unrelated-drain-writes)). The final off arm was
not run; original settings were restored and 2,809 exported records verified.

On 0.4.907.1 (plan 216) under Driver Verifier all 23 ordering checks passed,
including a TRIM returning in 0.001 s while an earlier group's lower write was
held, as did `trim-cache` (12/12) and the bounded C: pressure check (128 exact
files, heartbeat maximum 0.307 s). In the fresh cost window (R9, Verifier off) the
first off arm passed, and the ordering-on arm's measured steps were not slower
(normal use 114.6 s against 120.3 s off; pressure heartbeat 1.443 s against
1.364 s; no unidentified page-file write). After its flush-heavy step, which again
left about 190,000 save points (1,967 MiB) in RAM, the arm's own
`qcache policy flush C:` held the driver's single request worker for 428 s while
the drain wrote them: up to 79 requests queued behind it and the heartbeat lost
385.9 s. TRIMs no longer waited (all 152 queued TRIMs were sent; 309 completed
without a lower TRIM because all 16 fence slots were in use). Plan 217: with
ordering on, an explicit flush seals the open group and waits on an offload
thread until the drain has written and flushed every group sealed before it, then
flushes the disk once more; the request worker keeps serving reads and writes
meanwhile, which land in later groups. The flush still takes as long as the
backlog. With ordering off, or when no offload entry is free (four flushes at
once), it remains a barrier. Diagnostics V30 count offloaded, fallback and waiting
flushes. The final off arm was not run; original settings were restored and 3,232
exported records verified.

On 0.4.909.1 (plans 217/218) under Driver Verifier all 24 ordering checks passed,
including a later write and read completing in 0.0009 s while an explicit flush
waited on a held group; the bounded C: pressure check also passed (128 exact files,
heartbeat maximum 0.255 s). Plan 218 only corrected the TRIM check: NTFS may queue
another TRIM while the flush no longer holds requests. In the fresh cost window
(R10, Verifier off, one off/on/off window) ordering on was within every limit:
normal use 120.9 s against an off mean of 119.5 s (+1.3%), memory pressure 312.0
s against 312.4 s, longest pressure pause 0.315 s, no unidentified page-file
write. After the flush-heavy step (2,058 MiB, about 190,000 groups) the arm's
explicit flush took the new path and waited 8 min 22 s while the drain wrote
the groups, but the heartbeat's longest pause stayed 0.206 s (R9: 385.9 s).

Power cuts under Driver Verifier with ordering on (0.4.910.1, a runner fix on the
same driver code; the two memory-pressure cuts were retried on 0.4.912.1): the
burst, write-through, early churn, page-file, late churn and explicit-checkpoint
cuts passed. In the page-file cut 4,236 page-file writes had skipped the queue under
memory pressure before the reset. The VM restarted each time, `chkdsk /scan` was clean, no
NTFS warning or error was logged, the untouched guard files were exact, no later
write reached the disk ahead of an earlier save point, and after the checkpoint
every byte was exact. The newest churn files were sometimes zero-filled (size
recorded, data not yet written), which NTFS allows. The page-file growth cut was not
made in five attempts: the request Windows sends before growing the page file
waited for the whole slowed write-out (see below), so no reset happened
and it qualifies nothing; after the fix it was made on 0.4.917.1. 0.4.912.1 also
retries a stale page-file layout when ordering is applied; one setup in eleven had lost that race and fallen back to
learning the ranges (slower, still safe). With Verifier off, the release regression
on 0.4.912.1 completed all 11 phases and 106 cases, and all 94 correctness checks
passed.

The unordered control, the same early-churn cut with ordering off, damaged NTFS on
C:. After the restart NTFS repaired itself online about ten times, `chkdsk /scan`
left 151 problems for offline repair (including Windows prefetch files and registry
transaction logs), the volume was marked dirty, and recent files held other files'
data. As planned, the two remaining controls were not run, and the VM was rolled
back to its snapshot with the owner's approval (scan clean and guard files exact
afterwards). On this VM, ordering prevented the C: damage that the default mode
caused. Whether to recommend it on C: is the owner's decision in #32; it stays off
by default. Not covered: hibernation and Fast Startup (the VM cannot hibernate),
physical power loss, other file systems, BitLocker, and drain settings other than
the two tested profiles. A crash during page-file growth has one passing cut
(0.4.917.1, below).

**Remaining limit (ordering on):** other full barriers still hold every request
until the whole backlog is on the disk: a media-changing control (including storage
data-set requests other than TRIM, notifications and copy offload, which an enabled
cache refuses since plan 221), removal, shutdown, and a page-file write outside the
learned safe ranges when all 32 learner slots are busy.
After a flush-heavy burst that backlog takes minutes at one lower flush per save point
(300 to 700 per second in these windows). The cost windows record no such barrier after
the burst, but they do not show it cannot happen. Since plan 219 a page-file write into
a new range no longer holds other requests, but that write itself still waits for the
backlog. Since plan 223 a shadow copy (restore points, backups, `chkdsk /scan`) also
waits for it without holding other requests (below).

**Windows operations with a backlog (2026-11-01, 0.4.920.1 and 0.4.922.1):** probes
on the VM with ordering on, right after 1 to 3 minutes of new 4 KiB files each flushed
(up to 2 GiB and 193,000 save points unwritten; the ordering-off arm of the same burst
leaves nothing unwritten):

| Operation | Before plan 223 (0.4.920.1) | Now (0.4.922.1) |
|---|---|---|
| Shadow copy of C: (what restore points and backups use) | Failed after 354 s ("unknown error"); C: held throughout | Created after 396 s; C: kept serving writes (longest pause 2.5 s, at the end) |
| `chkdsk C: /scan` (takes a shadow copy) | Failed after 360 s: "the shadow copy provider timed out while flushing data" | No problems found after 413 s; longest pause 3.1 s |
| Explorer or robocopy copy | Waited for the backlog before plan 221 | 0.4 s, nothing written out (copy offload refused) |
| `chkdsk W: /f` (dismounts) | Waited 3.4 min for the write-out, then no problems in 7 s | Unchanged |
| Optimize/defragment the lab VHDX | Allocation queries waited for the write-out (126,698 barriers); the fragmented file stayed intact | Unchanged |
| Restart | Took 378 s instead of 62 s: Windows waited for the write-out | Unchanged |

The snapshot failure: Windows' flush-and-hold request passes through the file system,
which holds the volume until it completes, and the cache wrote out the whole backlog
before passing it on. Plan 223 lets the snapshot's earlier preparation request, sent
while nothing is held, wait on an offload thread until every earlier save is on the
disk; flush-and-hold then finds only the writes made since. The snapshot still takes as
long as the write-out, and a program that keeps writing flushed files during that wait
grows a new backlog that flush-and-hold must write out while the volume is held.
`chkdsk /f`, defragmentation and a restart remain full barriers by design: they need
the disk to hold every earlier write. The defragmentation probe ran on a
thin-provisioned VHDX, whose allocation Windows queries; a physical disk was not tested.

**Page-file growth waited for the write-out (diagnosed 2026-10-31, fixed in plans
219/220):** before Windows extends the page file, NTFS sends a volume request
(control code 0x56C04C, volume function 19). It needs write access, so QueueCache
treated it as possibly changing the disk: it first wrote out everything unwritten
while holding its single request worker, so other C: requests queued behind it, and
then dropped the clean read cache. Until that finished the page file could not grow,
and Windows refused memory requests that needed it. With the 200 ms lab delay this
lasted 42 to 67 s in the growth cuts, and about 5 min 17 s (until the page file grew)
in a repeat without a reset; free commit stayed at 2 to 12 MiB, and a remote shell
and a monitoring process failed meanwhile. Once it ended the page file grew in 1 GiB
steps every 2 to 4 s. The one cut whose page file grew at once had no backlog left.
Storage data-set requests other than a plain TRIM (control 0x2D9404) took the same
path: 21 s in a cost window without the lab delay. Without the lab delay the hold
lasted as long as writing out the backlog: well under a second in the measured
steps, but minutes right after a flush-heavy burst (writing out 190,000 groups took
8 min 22 s in R10). With ordering off the same request also waited, but the
unordered write-out normally takes seconds; the ordering-off runs that grew the page
file at once had no lab delay, so they were not a like-for-like comparison.

**Fix (plans 219/220, 0.4.917.1):** the page-file preparation request and storage
data-set notifications, which change nothing on the disk, now pass straight down in
either mode (counted in diagnostics V31); other data-set actions still write out first
and record their action. With ordering on, the first write into a page-file range not
yet learned (a new extent) waits on an offload thread until every earlier save is on
the disk, is then written and flushed, and its range is learned; the request worker
keeps serving other requests meanwhile (up to 32 such writes, beyond that the old
barrier). A TRIM or write that overlaps a learned range now removes only the
overlapping part: a page-file shrink used to empty the whole set, so every later
page-out had to wait for the backlog. Under Verifier with the 200 ms lab delay the
memory limit rose about 2 s after pressure started (318 s before), a 12 GiB allocation
succeeded in about 12 s with no refusals (81.5 s and 56 refusals before), the request
worker's longest hold was 0.09 s (290 s before) and the heartbeat's longest pause
0.24 s, also while Windows shrank the page file.

Power cuts on 0.4.917.1 (Verifier on, ordering on, a fresh snapshot): the page-file
growth cut was made for the first time. The page file had grown from 1 to 2.5 GiB, a
write into the new extent was waiting for earlier saves and the deletion of 2,000
marker files was still in RAM. After the reset `chkdsk /scan` was clean, no NTFS
warning or error was logged, the guard was exact and all 2,000 markers were intact.
The page-file cut was repeated on the new code with 4,266 page-file writes past the
queue: the newest files were only missing or zero-filled, no file held other data,
the scan was clean and the guard exact. Each passed on its second attempt. The
first growth attempt did not reset because the page file grew without a write into
the new extent (an earlier warm-up had left room); the first page-file attempt did
not reset because the backlog had drained only to 41% at the deadline, so the second
used a 150 ms lab delay instead of 200 ms.

The cost comparison was repeated on 0.4.917.1 (R11, Verifier off, one off/on/off
window) and passed: normal use 113.4 s against an off mean of 113.6 s, memory pressure
311.3 s against 311.9 s, longest pressure pause 0.564 s, no unidentified page-file
write. After the flush-heavy step (1,305 MiB) the arm's explicit flush waited 3 min
35 s off the request worker while the heartbeat's longest pause stayed 0.206 s.
With Verifier off, `release-performance` on 0.4.917.1 completed and restored all 11
phases and 106 cases, and all 94 correctness checks passed. All seven ordered cut
kinds have now passed, the cost comparison passed and the release completed, which
is the outcome the qualification plan declared in advance as "allowed on C:, still
off by default". Five of the seven cuts (burst, write-through, early and late churn,
checkpoint) ran on driver code before plans 219/220 and were not repeated.


- **Checks:** 14/14 targeted live-driver checks passed under Driver Verifier on
  0.4.882.1 (plan 203), on a disposable non-OS NTFS volume; 13/13 passed on
  0.4.865.1 (plan 196). The earlier variants
  passed 9 (mode 1), 22 (plan 188), 26 (plans 191/192, Verifier off) and 39
  (plan 195, modes 1–3) checks.
- **Crash cuts:** six bounded cuts kept NTFS clean and untouched durable guards
  exact: three with mode 1 (a burst, a partial-drain boundary and a completed
  explicit checkpoint) and three with mode-2 write-through workloads (see the
  records below). On 2026-10-28, the current ordinary mode on 0.4.882.1 passed
  six NTFS data-volume VM-reset scenarios plus an extra middle-drain repeat:
  burst, write-through boundary, early/middle/late churn and explicit checkpoint.
  Every scan was clean and untouched durable guards matched exactly. The
  ordering-off early-churn control damaged NTFS; the two later controls stopped.
  Its preserved image is post-scan because the official scan repaired part of
  the bitmap online before still requiring offline index repair. This does not
  establish physical power-loss or Windows-volume safety.
- **Not covered:** physical power loss, other storage stacks, other file
  systems, every drain configuration, and system, paging, hibernation and dump
  volumes (the separate C: cuts for #32 are described above). Ordering stays off
  by default (see Cost); the warning above applies
  whenever it is off.
- **Cost:** with ordering on, writing new data into the cache takes the same time
  as with it off (plan 196: a 1.5 GiB file, 25,600 flushed files and 25,600
  write-through pairs, all ranges overlapping; the same on 0.4.923.1). Each bookmark
  needs its own disk flush, so reaching the disk took about 7× as long for the files
  and 54× for the pairs (57× on 0.4.923.1)
  ([single-mode result](PERFORMANCE.md#fast-ordering-13-single)). That matters
  only for nonstop flush-heavy writing: flushing every small file for five
  minutes filled the 2 GiB cache after about 1.5 minutes, after which the
  application ran at about 230 files/s instead of about 2,000 (720–744 against
  1,983–2,872 on 0.4.923.1). Windows' `tar` and
  `robocopy` on a 16,000-file tree showed no difference
  ([sustained result](PERFORMANCE.md#fast-ordering-13-sustained)). Overwriting
  data written before a file-system flush keeps the old version until it is on the
  disk, so a benchmark that rewrites one file, such as CrystalDiskMark, fills the
  cache with old versions and then waits for the ordered write-out: its writes were
  27% to 98% lower, its reads unchanged
  ([final comparison](PERFORMANCE.md#c-ordering-final-32)). Mode 2 had
  also slowed the application itself (2.5× and 43× in plan 194) because every
  write woke all drain threads, which searched the whole backlog under the cache
  lock ([cause and fix](PERFORMANCE.md#fast-ordering-13-fix)).
- **Lower path:** ordinary ordering uses explicit flushes. The lab W: VHDX
  reports no write-through support, although Q: and the temporary virtual SCSI
  disk T: report support. Lab mode 2 (#31) requires that report and uses forced
  writes for eligible small groups. Its complete plan-203 cost comparison
  shortened durable time 8.8% for files and 7.2% for write-through pairs, with
  every pair improved and separated ranges ([B result](PERFORMANCE.md#fast-ordering-31-fua)).
  Its complete three-repetition sustained comparison still filled the cache and
  throttled in every flushed-file run: five-minute application throughput changed
  −0.33%, +3.62% and +2.59% against ordinary ordering. The final drain shortened,
  but the file counts differ. Tree controls established no application benefit
  ([sustained B result](PERFORMANCE.md#fast-ordering-31-fua-sustained)).
  The [#31 investigation](https://github.com/devedse/QueueCache/issues/31) is
  complete: the forced-write variant remains a developer-only experiment; the
  app's checkbox selects ordinary ordering. Its question-mark help explains the
  behavior and limits. No default or crash-safety qualification changed.
  Reported support and live byte checks do not qualify crash persistence;
  shared bus type alone is insufficient to select the optimization.
- **Releases:** the plan-189 release attempt stopped at a mode-zero pressure
  check (see the separate issue below); the plan-192 release campaign then
  completed with ordering off
  ([exact cost and release results](PERFORMANCE.md#fast-ordering-13-write-through)).
  Older comparisons are under
  [direct toggle](PERFORMANCE.md#fast-ordering-13-toggle) and
  [minute scale](PERFORMANCE.md#fast-ordering-13-minute).
  Two plan-203 final-build attempts stopped at the sustained fresh-read
  RAM-only guard (8/16 KiB of lower writes), both with restoration complete.
  Short standalone probes did not reproduce them. Plan 204's filesystem flush
  was insufficient in a focused regression; its traced repeat identified two
  4 KiB System writes to NTFS `$LogFile` during the read. Plan 205 requires a
  longer recorded quiet observation without relaxing the score guard; its
  focused run passed all 11 cases and 94 retained checks. The full plan-205
  attempt restored INCOMPLETE after a 1.809-second Windows clock adjustment
  made a 0.207-second actual sample interval appear as 2.016 seconds in UTC.
  Plan 206 records common monotonic sample/process clocks for cache exercises,
  retaining UTC and the strict two-second coverage limit. Its final campaign
  `20261028-152119-c71f832ab68c4eca94fdc350401519bb` completed **11/11 phases,
  106/106 cases, all 94 retained checks and six persisted oracles, RESTORED**.
  Controller 0.4.885.1 (`033127a`) used the unchanged loaded 0.4.882.1 drivers;
  both Windows CI configurations and Linux host contracts passed. The raw
  score/telemetry audits passed. These are complete checks and collection,
  without a cross-day performance verdict
  ([attempts and contract](PERFORMANCE.md#release-203-read-preparation)).

The follow-up audit found that a new paging/hibernation/dump registration could
arrive after ordering was selected. Selection and registration were serialized under the routing lock and new
registrations refused for the data-volume-only scope. The #32 candidate now permits
ordinary ordered registrations, clears safe extents and runs the existing full
boundary before registration. Invalidation diagnostics are published even when
the cache was already disabled and needs no active-cache boundary. Lab FUA mode
remains data-volume-only. Compile-time contracts cover both reservation orders; a real new special-file registration
with ordering on has not yet been exercised on Windows.

**Decided 2026-10-25: no separate QueueCache journal.** A write-ahead journal on
the disk was considered as a way to speed up ordered write-out and rejected.
Every write would reach the disk twice; after a crash the volume would only be
consistent once QueueCache replayed it, so recovery tools, another PC or an
uninstalled QueueCache would see damage; and it cannot protect C:, because the
Windows boot loader reads C: before any QueueCache code runs.

**Also decided 2026-10-25: no reuse of NTFS's own journal.** Merging flush groups
by writing NTFS's journal (`$LogFile`) blocks first, then everything else, was
also rejected. It depends on undocumented NTFS internals, deliberately creates
an order NTFS never requested, works only for NTFS, and would mainly shorten
background write-out.

Strict mode and explicit QueueCache Flush/Pause/Remove keep their disk boundary;
an ordinary application flush in Fast mode does not provide that boundary.
FAT32/exFAT have no journal and cannot inherit an NTFS-specific safety claim.
A RAM disk is empty after a crash, and an image in RAM is back at its last save.

### High-watermark pressure check stopped the plan-189 release campaign

On native 0.4.851.1 with controller 0.4.852.1, plan 189's `release-performance`
campaign stopped at `trigger/high-watermark: lower I/O started below the configured
high watermark`. Experimental ordering was off. Partial-read accounting,
paging coherence and policies completed; deferred-age and idle triggers passed
inside pressure. The campaign completed 3/11 phases, and restoration succeeded.
It is not a release pass. No automatic retry, repair or rollback was used.

The old assertion combined three failures and did not record which one occurred.
The restoration trace starts too late to reconstruct the live state. Extra NTFS
metadata crossing the narrow margin and a driver trigger problem were both possible.

Plan 190 retains these exact checkpoint counters before restoration and reports
the three conditions separately without changing the workload or guard. Two
standalone pressure runs on the same loaded native pair passed all 13 checks,
including one after the policies suite. In the first, dirty/admitted file bytes
were exactly 9,764,864 below a 9,804,186-byte threshold, with zero additional
accepted bytes or lower drain attempts. This does not explain or fix the original
failure.

**Complete release campaign, plan 192 (2026-10-25).** Published controller
0.4.856.1 (`52ff318`) beside the same loaded native 0.4.851.1 pair (hashes
checked) ran `release-performance` in
`QueueCache-Campaign-20261025-163917-513dbdddc39a49798ef125787a8fb197`, with
experimental ordering and Verifier off. It **COMPLETED 11/11 phases and 106/106
outer cases in 1 h 46 min 25 s, every phase RESTORED**, and `verify-completion`
accepted its durable terminal event. All 94 retained correctness sub-checks
passed: partial-read accounting 22, paging coherence 9, policies 42, pressure 13
and ordering/faults 8. The high-watermark checkpoint was exact again: 9,764,864
dirty bytes below the 9,804,186-byte threshold, an accepted delta equal to the
file payload, and unchanged drain-write (19,176) and lower-write (19,648)
attempts. Crossing it produced one drain-write attempt and 262,144 drained bytes;
persisted bytes matched after Disable. Speed results are in
[performance](PERFORMANCE.md#release-192).

**[Closed as not reproduced](https://github.com/devedse/QueueCache/issues/30#issuecomment-7783344896) on 16 December 2026.** Later release regressions on 0.4.912.1, 0.4.917.1 and
0.4.923.1 also completed all 11 phases and 106 cases with restoration. The 0.4.947.1
focused campaign passed all 13 pressure checks. Those results meet the issue's
follow-up criterion. The cause of the original failure remains unknown. Keep
`PressureScenarios.RunWatermarkTrigger` and its separate checkpoint counters.
If it recurs, preserve the pre-restoration counters and reopen the investigation.

Campaign `QueueCache-Campaign-20261025-134513-8fabb9dbe61e44cbac42f6b0f6092ffe`,
pressure child `20261025-134703-32780205d17844d3b2acd79793fae664`;
failure at 13:47:06 UTC on October 25. The exact worker reply/error, status,
results, summary, log, restoration trace and fixture are retained separately from
the successful 22 ordering checks and 18-case cost matrix. No evidence establishes
that this failure was caused by the mode-2 change.

The exact Windows evidence archive contains 1,124 files, including the three
failed-pressure fixture files and restoration receipt; SHA-256
`D36B4AE59160B595FB578B9CA1FAD3B6A18621FAD2608810271F615CDD813D20`.
Every entry was independently hash-checked after export before deleting only
this run's fixtures and guest staging. External Ceph/guest observations remain
separate, with a host evidence hash manifest. Q: was restored to its original
2 GiB Fast/Idle 1024 KiB × 4 profile, W: unconfigured, ordering/Verifier off,
Everything/service, Steam and tray running, and the existing R: definition stopped.
No snapshot or crash test was made in this iteration. VM space after cleanup:
C: 59.3 GB, Q: 183.5 GB, V: 8.56 GB, W: 8.51 GB free (decimal).

The plan-192 release evidence archive contains 19,739 files; SHA-256
`6DD7C4CE9E91BAD6AFFD05798B9B555469CCC66DC2656E80076C9E188B08826A`. Every
entry was hash-verified on the host before the guest copy and this run's staging
were removed. Restoration matched the same state: the original Q: profile with an
unchanged saved profile, W: unconfigured, ordering mode 0, Verifier off,
Everything/service, Steam and tray running, the R: definition stopped and the
same loaded driver hashes. VM space afterwards: C: 59.3 GB, Q: 183.5 GB,
V: 8.56 GB, W: 8.51 GB free (decimal).

### Paging recognition reads a field Windows reserves

Found by review (stabilization R11); no failure has been observed. To keep page-file
data out of RAM while admitting ordinary buffered and mapped writes (T085), the driver
needs the file each paging request belongs to and asks Windows whether it is a paging
file (`FsRtlIsPagingFile`). Below the file system the documented place for it, the
filter's own stack location, is empty (plan-42 VM evidence; the WDK FastFAT sample
never fills it). `RequestFileObject` therefore reads, in order: its own stack location;
the request's `Tail.Overlay.OriginalFileObject`; and, for a request the file system
split with `IoMakeAssociatedIrp`, the master request's original file object and then
the master's current stack location, which is the file system's own. Microsoft's
[IRP reference](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/wdm/ns-wdm-_irp)
reserves `OriginalFileObject`, `CurrentLocation` and `StackCount` for the system;
`Flags`, `IRP_PAGING_IO`, `IRP_ASSOCIATED_IRP` and `AssociatedIrp.MasterIrp` are
documented.

The finding is partly confirmed. The reliance on reserved fields is real; the lifetime
risk is narrower:

- The master request stays allocated while QueueCache holds one of its associated
  requests: the I/O manager, or a file system that intercepts their completion,
  completes it only after all of them
  ([IoMakeAssociatedIrp](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/ntddk/nf-ntddk-iomakeassociatedirp)).
  Documented.
- The file object found is the one the file system uses for the same request. The
  memory or cache manager that issued the paging request keeps it until the request
  completes, which cannot happen while QueueCache owns it. That is how Windows' paging
  requests work, not a documented guarantee for these fields. A request another driver
  builds has the field zero, which counts as unknown origin.
- The master's stack location is read only when its position is within its stack
  (1 to `StackCount`); a master never sent to a driver points past its stack.

It stays because nothing documented replaces it. No documented field names the file of
an unsplit paging request below the file system, and a map of page-file extents cannot
stand in: page files grow while Windows runs (the C: ordering tests grew them), and the
only notice before growth is an undocumented volume control (plan 219). Without the
field, every buffered and mapped write would take the direct path (T085 measured 0 of
256 MiB admitted), so Fast mode would no longer keep ordinary writes in RAM. Unknown
origin keeps the safe direction: never admitted to RAM, ordered direct path.

| Request reaching the volume | Own stack location | Original file object | Split request's master | Decision |
|---|---|---|---|---|
| File-cache write-back or mapped-file flush, one run (the file system passes Windows' request down) | Empty (measured, plan 42) | The file (inferred: T085 admitted 256 of 256 MiB with the stack location empty) | — | Application paging: RAM admission |
| The same split into several runs, paging flag kept | Empty | Empty (a new request) | The file | Application paging: RAM admission |
| Page-file write or page-in, one run or split | Empty | The page file | The page file | Paging file: sent to the disk from dispatch (with ordering on, writes take the safe-range path) |
| File-cache or mapped-file page-in | Empty | The file | The file | Kept from a driver-owned copy (#19) |
| Split request without the paging flag (the FastFAT sample does this; NTFS is not known) | Not examined | | | Ordinary I/O: an active cache admits it, page-file data included |
| Paging request another driver built | Its own, or empty | Zero | — | Unknown origin: direct path |
| Request without the paging flag, not split | Not examined | | | Ordinary I/O |

The build after 0.4.932.1 keeps the paging classification rules. It reads the sources in that order, checks
the master's stack position at both ends and states the ownership argument at
`RequestFileObject`. Diagnostics V34 (`PagingClassification` in `qcache policy
diagnostics`) counts at dispatch, for every paging read and write, which field supplied
the file object; pointers that were not file objects; split paging requests; split
requests without the paging flag whose master is paging I/O, and those inside a
registered page-file extent; and page-file requests outside the registered extents. Each
is an interlocked increment on paging I/O only; the two extent checks take the range
lock as the existing miss check does.

Plan 234 (R11b) adds Diagnostics V35 counts by file-object source at actual
paging write admission. The application profile checks these against admission
deltas and reports settlement separately from its 90% aggregate threshold.
The system case reports independent live intervals. Its reference misses cover
only valid paging-flagged overlaps with a file object at or below APC_LEVEL.
Unflagged splits have a separate overlap counter. Classification policy is unchanged.
Windows Debug and Release builds passed on 0.4.955.1.

Under Driver Verifier on 0.4.955.1, the three Q: application intervals met
the 90% threshold and reached the volume-wide target before the deadline.
The driver attributed all 311, 267 and 2 paging write admissions respectively
to the original file object. All three files matched after release. These
are admission counts on this workload, not evidence that the reserved field
is safe to use. The guarded system case on C: with no active cache recognized
60 paging-file requests. The bypass count also rose by 60, with zero observed
reference misses. There were 342 requests without a file object and zero
paging write admissions. All 227 program files matched and ten launches
completed. The reference map cannot establish the identity of every request.

On the VM with 0.4.947.1, the first build with V34 (not repeated on 0.4.948.1):

- `system-paging-recognition` on the guarded C: under Driver Verifier (plan 230) passed:
  420 recognized page-file requests bypassed the request worker,
  with no miss against registered extents and no recognized page-file request outside
  them. That does not rule out page-file growth or unknown origins. The counters
  recorded 54 split requests and 190 requests without file objects.
  Paging reads took their file object 566 times from the original file object and 13
  times from the split request's master, paging writes 112 and 41 times.
- The three `app-write-profile` modes on Q: (Verifier off) recorded volume-wide totals
  of 237.2, 261.0 and 268.0 MiB for 256 MiB workloads, with no lower writes in the
  sampled intervals. The first met the 90% threshold but timed out waiting for all
  bytes after 60 seconds. Other traffic can contribute to these totals. Every observed
  paging write with a source used the original file object at dispatch.

Still open:

1. No unflagged split overlapped the registered reference. Classifying
   an associated request by its master is a policy change of its own: it would also move
   split application writes and reads onto the paging path.
2. Removing the reserved field needs a documented source, or an extent map the driver
   keeps current through growth. The registered snapshot can be incomplete or stale.
   Outside-reference counts alone cannot establish growth or its absence.

The Windows build (warnings as errors) compiled it in 0.4.947.1; host tests cover the V34
decoder and both checks.

<a id="the-driver-is-test-signed"></a>

### Driver signing and installer qualification

Stable releases use Microsoft-signed drivers. The installer itself is unsigned.
Beta and Alpha use test-signed drivers and need test signing on and Secure Boot off ([getting started](../README.md#getting-started)).
Release CI prepares a separate unsigned Windows 11 x64 attestation CAB for
external signing, from [Distribution drivers](#distribution-builds-leave-out-the-lab-controls)
without the lab controls; every build attaches it to its release. The publisher commits
the drivers Microsoft returns under `signed-drivers/<driver version>/`; when a maintainer
runs the workflow by hand on master with *signed_release*, the signed job turns the newest
set and master's applications into a production package and publishes it as the Stable
release, provided the driver sources did not change since the submission
([trust path](#setup-checks-the-platform-and-has-a-production-trust-path),
[signed-drivers/README.md](../signed-drivers/README.md)). If driver inputs changed,
**Verify signed driver compatibility** blocks assembly and lists the changed paths and
replacement CAB in the run summary. The assembler repeats the same source check.
The first returned package, for
0.4.949.1 (16 December 2026), was built from the last stage 1 commit `818b883`: it lacks the
R3a, R4a, R6a, R12a, R16 and R11b driver changes and the R12a variant marker the
packaging checks now require, so it is kept out of `signed-drivers/`. The second, for
0.4.968.1 (the merged stage 2 master `ce57462`, same day), is committed as
`signed-drivers/0.4.968.1/`: each SYS is the submitted binary with Microsoft's signature
added. Local package checks do not establish Partner Center acceptance, HLK
certification or Windows Server support. Setup never installs the submission-only cache
filter INF.

The first InfVerif /h run (unreleased build 0.4.928.1) rejected the RAM disk
INF for targeting systems older than its Driver Store layout (1199) and
writing a service-level Security registry value (1323). The corrected INF
requires build 16299 or later and uses the service Security directive with
the same SYSTEM/Administrators descriptor. The device ACL is unchanged.
Fresh install and upgrade with the revised INF still need Windows VM checks.

### Raw disk reads and writes bypass the cache (by design)

The cache sits on the volume. A program that reads the physical disk directly
(`\\.\PhysicalDriveN`, some imaging tools) while a Fast cache holds pending writes
sees the disk without them; one that writes there leaves the cache with stale
copies. Health and SMART tools are unaffected, and backups through shadow copies
are consistent. Flush or pause the cache before a tool reads the raw disk, and
never write raw to a disk under a cached volume.

### Strict: scattered writes run at the disk's speed (by design)

Strict answers a flush only once every write before it is on the disk, as a disk
with its own write cache does. A flush covers the whole volume, so it waits for all
unwritten data, and NTFS sends flushes on its own. Scattered small writes reach the
disk at a few MB/s, so until 0.4.825.1 a burst of them in RAM made the next flush stop
all writing for 100 s or more (#16). Since 0.4.825.1 Strict holds at most about two
seconds of that work: it counts separate pieces of unwritten data (a contiguous run
is one piece) against what the drain completes per second, and a write that would
add more waits. A flush now finds at most about two seconds of work. The cost, measured in
`compare-cache` (Strict, 2 GiB, same evening): random writes run at the disk's
speed (4K Q32 304 → 7 MB/s, where the old build then stopped completely), sequential
writes lost 20% (Q8) and 57% (Q1) and the mixed test 69%, while creating and
copying 40,000 files got faster (15.4/14.3 → 6.6/8.0 s). One run started 17 minutes
after a restart held writes, sequential ones included, for whole 10 s windows; it
was not explained. Use Fast for write speed. `policy diagnostics` shows the pieces,
the limit and the waits as `StrictBacklog` ([results](PERFORMANCE.md#strict-16)).

### Low-priority programs read cached data slower (performance)

A program started below normal priority (Task Scheduler's default) read 1 MiB Q8
cached data 30% slower than at normal priority on the test VM; with Windows free
to place its thread (unbound affinity) the loss was 3%. One processor stayed busy
while others idled, so it is a scheduling effect. Data is unaffected. Benchmark at
normal priority; a scheduling change would need a real-world case first.

### ReFS: fewer requests take the fast caller-thread path (performance)

ReFS often splits one program request into two at once; the fast path needs
exactly one in flight, so the second sends the next 256 requests through the
ordered worker (64% instead of about 99% on the fast path in a 64 KiB random test).
Data is unaffected. A selective caller policy was considered and not built: a
shorter cooldown gained at most 5.3% (NTFS) and 3.8% (ReFS) on mixed Q8 and lost
21% on large NTFS reads.

### A re-read file briefly takes space from a random workload (performance)

Read recall gives cache space to whatever was read most recently. A random
workload that resumes right after another file was re-read has about 7 percentage
points fewer RAM hits for roughly a minute. The re-read file gets RAM speed in
return (10-230 times faster). `qcache developer driver read-recall <volume> 0`
restores the earlier rule for comparison.

### A request only partly in RAM is read entirely from disk (performance)

If any 4 KiB block of a request is missing, the whole request is read from disk
and the cached blocks are copied over it. In measured churn this re-read less than
1% of the disk traffic, so reading only the missing parts is not worth its
complexity yet.

### An older build may not install over a newer one

Setup does not refuse an older version by itself, and settings are not converted back. When
the RAM-disk protocol differs (as before 0.4.441.1), an older installer's update check
cannot read the newer driver's state and refuses. That matches the no-migration
policy; old/new comparisons use a runtime switch in the current build instead of
downgrading. The `qcachelab` service name and `labWriteCache` package key are kept
for upgrades and do not mean a separate driver edition.

### Desktop telemetry is partial

The volume card labels lifetime counters **since start** and the chart gives its
time window. A volume without a fresh answer for three update intervals (at least
three seconds) shows **State unavailable** and hides its memory map. The chart
now accepts the pointer between gridlines. Detailed drain triggers and wait reasons
still require diagnostics. Closing the app leaves caches and disks running.

### Found by review, not fixed

The review of 23 December 2026 found these, all but one by reading the code. None was seen in normal use.

| Situation | What can happen |
|---|---|
| A worker waits for the disk while Windows needs a page of a file on the same volume to finish that very wait | Windows could hang. Needs C: cached, little RAM and exact timing. The known waits serve page-ins; a few short ones do not. |
| A shadow copy grows into space of a file deleted while its writes were still in RAM, without TRIM | The restore point or backup could contain old data. Live files are not affected. Unproven: how Windows writes this area. |
| The disk refuses TRIM for part of a file that stays (not a deletion) | That part can show older contents. Programs that use this do not rely on what remains there. |
| Power is lost within seconds after changing a virtual disk while C: uses a Fast cache without write ordering | The change itself can be lost, like any new file. The previous record is used. |
| A program without administrator rights creates QueueCache's lock name first | QueueCache's settings wait until that program ends. It gains nothing. |
| A program without administrator rights sends an unknown command to a RAM disk | Direct access of that disk turns off until its next start. The data stays right and Standard access continues. |
| `qcache disk stop --discard` or `disk format` in the same moment as Windows writes to that disk | The command is refused and changes nothing. Running it again works. Seen once in a test. |

## Not yet proven

- **Recovery coverage:** copy-flag recovery passed an interrupted
  `read-tail-decision` VM smoke, restoring flags 15 and the original profile.
  Other flag-mutating suites share the tested restore path and host contracts;
  they were not individually interrupted on the VM. Older recovery snapshots
  without original copy-flag evidence cannot be reported fully restored.
- **Foreground interference and Strict impact:** neither has a valid isolated
  comparison for the new drain defaults. The removed overlap fixture drained its
  large seed after the default dirty-age trigger; the removed Strict fixture saw
  unattributed application/write-through barriers drain its seed. The driver
  refuses option changes while enabled or dirty, so seeding under held-off
  settings and switching afterwards is not supported. The long Strict flush stall
  ([#16](https://github.com/devedse/QueueCache/issues/16)) was fixed in 0.4.825.1.
  Failed runs and counters remain in [findings](PERFORMANCE.md).
- **Power-loss evidence:** six cuts on 0.4.810.1 (three bursts, three churn cuts at
  and during the write-out) on one Ceph-backed VM, with the default drain only.
  [That series](COMPARISON.md#power-cut-while-the-cache-is-writing) excluded Strict,
  other drain settings, other file systems, cached C: writes and physical power loss.
  The later [C: tests](#correctness-qualification) have separate evidence.
- **Removal and power:** Windows eject with pending writes passes, and so does
  detaching a virtual disk since 0.4.803.1 (`volumes/volume-detach`); live reconnect
  failed in Proxmox hotplug and stays unqualified. Surprise removal under load,
  FAT32/ReFS removal, sleep, hibernate and Fast Startup have not passed the maintained
  matrix. The test VM cannot hibernate: its firmware hides S4 (Proxmox's default), and
  only the host's root account can change that. Sleep (S3) passed on one real PC (Windows 11
  booted from iSCSI, 0.4.784.1, 2026-10-22). Five `managed-lifecycle` fixtures kept
  their creations, states and bytes. A Fast cache holding 512 MiB of unwritten data
  kept it through 3 minutes of sleep, wrote it out on flush and read back correctly
  from the disk; so its volume probably got no device power-down, and which volumes get
  one is open (stabilization R10;
  [device power requests](#a-failed-drain-no-longer-fails-a-device-power-request)).
  Hibernate and Fast Startup could not run on that PC: its iSCSI boot has no crash-dump
  driver (`volmgr` 45/46), and hibernation writes through that driver.
- **System disk:** a saved C: profile with a fixed pagefile passed restart soaks
  (paging I/O bypasses the RAM cache). A bug check with a saved Fast 1 GiB C: profile
  (0.4.810.1, raised from user mode) wrote its kernel dump (3.9 GiB, through a
  dedicated dump file), restarted on its own with the profile restored, and kept 2,000
  files flushed beforehand; `chkdsk /scan C:` found no problems. Nothing unwritten was
  in C:'s cache at that moment. The later #32 tests cover seven VM reset
  scenarios with ordered writes on C:.
  Broader boot, paging, hibernation and physical power-loss coverage remains open. A pre-alpha large-image crash on the old engine left no dump
  and was never reproduced. On the iSCSI-booted PC above, a 2 GiB Fast cache on C:
  passed normal use (7.4 GB written and drained), a restart, a sleep and a saved
  profile across restarts that included Windows updates, with 2,000 hashed files
  unchanged throughout. A short Strict run had no errors. That PC cannot write a
  crash dump, so a crash there leaves no evidence.
- **Lab fixture margins (plans 165–171):** on the 16 GiB test VM, `stress-races`'
  2 GiB RAM-disk churn has about 200 MiB of headroom margin. It retries creations
  the headroom guard refuses (8 of 19 attempts in one run), and `ram-read-reference`
  waits up to 60 s for headroom before each disk (plan 168). The likely cause of the
  frequent refusals: on 2026-10-22 the Proxmox host auto-ballooned the VM to
  8.0–12.6 of its 16 GiB. Campaign preflight and every clean-cache capture wait,
  bounded, for a lab image's writes to drain on their own (plans 169/171).
  `parallel-copies` and `foreground-background` refuse a file whose extent
  boundary would split one of their requests, and since plan 170 reserve their whole
  allocation first. Before that, a run's own small files could leave a gap that
  split them on every attempt (release attempt 16).
- **Edge cases:** `stress-races` now covers flush, live resize, teardown,
  drop-clean, slowed and transiently failing lower writes, refused and rolled-back
  settings, Strict switches, cancelled requests, 4 MiB requests and RAM disks
  created and removed, all at once on two volumes under concurrent I/O, plus a
  failed lower write and Retry at drain parallelism 1, 2 and 4 (with and without
  Driver Verifier). Still open: faults injected during that busy window rather
  than after it, every fault-injection point at every parallelism, and memory
  pressure from Windows itself rather than from QueueCache's own reservation. A
  lower request that cannot be allocated is retried for about 5 s before the
  cache faults.
- **Managed disks:** sleep passed once on a real PC (above); hibernate, Fast
  Startup and a crash during a checkpoint commit are not covered. Shutdown saves of
  136–151 s (a 2 GiB image on a deliberately slowed host volume) committed on the VM
  (0.4.803.1 and 0.4.810.1). Throughout a 139 s save the VM's screen showed Windows' own
  "Restarting"; QueueCache adds no message there. With Windows' "Display highly detailed
  status messages" setting on (VerboseStatus 1), the screen said "Shutting down service:
  QueueCache managed disks." throughout a save. In the October 24 display-name probe
  on 0.4.825.1, Windows accepted a synthetic "80%" name during a 19 s save, but the
  console samples showed Microsoft Passport Container or a spinner. The first helper
  was interrupted during a separate 61 s save and provides no rename evidence. These
  were Windows UI/API probes, not maintained driver correctness or performance runs.
  Neither a live percentage nor consistent display of QueueCache's name is established;
  Windows chooses the message. A longer 4 GiB image / 3 GiB changed-file retest
  confirmed stale text: Passport Container was already Stopped with PID 0 while
  QueueCache was StopPending, copying at 20%, with its new name read back from
  Windows. The console still named Passport Container. That save committed in
  508 s; none of the 702 captured frames showed QueueCache progress despite copy
  and verification name changes held for at least 10 s. A helper interrupted by
  shutdown left its final name after reboot until cleanup restored it. These
  results establish stale Windows text in this run, not that a displayed QueueCache
  label can never refresh. An unchanged-name control subsequently displayed
  QueueCache in 477 of 500 frames and committed its save. In a further save,
  changing the name only after QueueCache was visibly selected still left the
  original QueueCache text on screen, despite an independent live service query
  reading back the accepted "copying 0%" name while Stop Pending. Thus the rename
  did not refresh an already displayed label in this VM; the cause of the earlier
  Passport-only selection remains unproven. The test restored the original name
  and removed its backing delay. The new #28 path updates already allocated payload
  in an older owned VHDX without a Windows read-write attachment and still verifies
  every logical sector read-only. Plan 178 found Windows left dynamic zero regions
  unallocated; the safe fallback completed but did not satisfy the reuse check.
  Plan 179 adds unchanged sparse-block eligibility and pre-mutation full fallback
  for changes needing allocation. Its dedicated qualification is separate
  from these shutdown-screen checks. Longer saves, the 1-hour shutdown limit and a
  real PC's shutdown are not covered by the screen experiment.
- **Event `partmgr` 58 while saving an image in RAM (explained, harmless):** "the
  disk signature of disk X is equal to the disk signature of disk Y". A checkpoint is
  verified by attaching the new image read-only while the RAM disk it was copied
  from, with the same GPT disk ID, is online. Windows keeps the copy offline and logs
  58; the verify then reads it back sector by sector, so a passing save proves the
  image unchanged.
- **Hardware:** everything above was measured on one Ceph-backed VM. Hard disks,
  SATA and NVMe SSDs were not measured. An iSCSI-booted PC ran the app, a RAM disk
  and the functional checks above, not a performance qualification. Performance
  rates on the VM also depend on host load: RAM-path rates on 2026-10-22 were 35–73%
  below October 14 on both the final build and 0.4.687.1
  ([findings](PERFORMANCE.md#final-164)).
- **Setup rollback:** forced once on the VM (0.4.788.1, 2026-10-22). With one
  injected failure after activation, setup exited 1 and restored the filter list,
  start type, driver path and group exactly. The steps before activation (RAM
  provider, broker, sign-in task, PATH) stay installed by design; rerunning setup
  completes them.

Do not use automatic reboot, driver deletion or discarding dirty data as failure
recovery: a faulted cache must be inspected and recovered explicitly.

<a id="fixed-with-a-remaining-verification-gap"></a>

## Fixes and remaining verification gaps

### A page-file write drops older cached writes of its clusters

With write ordering off, a page-file write goes straight to the disk. It did not
check whether older data for the same sectors was still waiting in RAM. That could
happen when a file was written, deleted before its data reached the disk, and the
page file then grew into the freed space. QueueCache later wrote the deleted file's
data over live page-file data. Windows can then crash, or a program can read wrong
memory.

Normally Windows sends a TRIM after a delete, which drops those writes. The problem
therefore needs a drive without TRIM, TRIM switched off, or a refused TRIM, plus a
page file that grows within the time data waits in RAM. The default drain writes data
out within seconds, so the window is short. A Deferred drain makes it long. Before
31 October 2026, page-file growth first wrote out the whole cache, which hid the
missing check. Removing that stall exposed it. Stable releases up to 0.4.979.1
(driver 0.4.968.1) are affected, in Fast and Strict mode. Write ordering is not affected, because it
checks for overlapping data.

A page-file write now drops older cached data for its own sectors, as a TRIM does.
It waits only for an overlapping write that is already on its way to the disk, or for
a read still using that data. When nothing is waiting to be written, it takes no lock.
Diagnostics V37 count these writes, the bytes dropped and the waits.

Both drivers ran the same test on the VM (22 December 2026), with TRIM and memory
compression off, a 4 GiB Fast cache on C: and a Deferred drain. It wrote a 3 GiB file,
deleted it, then used enough memory to grow the page file. In both runs all 64 sampled
clusters of the deleted file now belonged to `pagefile.sys`, and about 11 GiB of test
memory was correct before QueueCache wrote anything out.

- **Stable driver 0.4.968.1:** 3,083 MiB of old data was still waiting. Seconds after
  it was written out, Windows stopped with `MEMORY_MANAGEMENT` (0x1A, first parameter
  0x3F): a page read from the page file had the wrong checksum. The reported page was
  number 0x40000, the first page beyond the original 1 GiB page file.
- **0.4.982.1:** 770 page-file writes found old data and dropped exactly 3,221,225,472
  bytes, the whole deleted file. Two full memory checks after the write-out found no
  wrong page in 2,965,504, and Windows kept running.

Two checks in `flush-order` cover the drop and the wait (plan 238), and passed under
Driver Verifier. The wait was not reached in the real page-file run. Strict mode uses
the same code, but was not tested separately.

The `focused` campaign with `stress-races` also passed under Driver Verifier on the
final build (0.4.984.1, same driver code). An earlier campaign run stopped in
`ordering-faults`. That suite failed twice in 24 runs, in two checks that depended on
NTFS timing and on where a file lay on the disk. Probes gave the same results on the
driver without this change (0.4.981.1). Plan 239 corrects both checks.

### TRIM no longer waits for unrelated drain writes

Before native 0.4.766.1 a TRIM ran on the ordered request path and waited until
every lower write already issued had finished, whether or not it overlapped the
trimmed ranges; later writes waited behind it. Under Eager draining each TRIM cost
about one round trip of the whole drain window (up to 16 MiB at 2 MiB × 8). In
plan 158, 144 and 272 TRIMs stretched a new 1 GiB file's application time from
about 0.16 s to 6.7 s and 25.1 s, so fitting Fast writes waited for lower I/O,
contrary to the RAM-first goal ([evidence](PERFORMANCE.md#matched-158)).
0.4.687.1 and earlier keep that behavior.

- **0.4.766.1 (plans 159/160):** a TRIM waits only for in-flight writes that
  overlap it. Under Driver Verifier a TRIM outside the in-flight batches returned in
  2 ms while 3 MiB stayed in flight; an overlapping one waited 2,008 ms for its
  write ([evidence](PERFORMANCE.md#trim-160)).
- **0.4.771.1 (plans 162/163), TRIM mode 3:** small TRIMs use an index lookup, and
  an offload thread sends the lower TRIM while the ordered request path continues.
  A fence keeps newer versions of the trimmed ranges from draining before the lower
  TRIM completes, and forwarded writes to those ranges wait for it. Eager
  mass-delete cases fell from 2.52–2.58 to 2.01 s. Default for new caches since
  plan 164.
- **0.4.776.1:** the caller-thread path stays on while a slow lower TRIM is
  outstanding; before, the lab VHDX's TRIMs switched it off
  ([results](PERFORMANCE.md#final-164)).
- **Plan 216, write ordering on:** a TRIM no longer waits for earlier save points.
  Until then it completed only after every earlier group and its lower flush, which
  held NTFS, and so all of C:, for 262 s behind a 190,000-group backlog
  ([cost window](PERFORMANCE.md#c-ordering-cost-observer-32)). It now completes once
  queued; drainer zero sends the lower TRIM, with the caller's flags, after every
  earlier group is written and flushed, and then flushes the TRIM's own group. While
  it waits, reads of its sectors return their earlier contents, so a disk's
  read-zero-after-TRIM property does not hold in that window (NTFS does not read
  freed clusters). If all 16 fence slots are queued or memory is short, the TRIM
  completes with no lower TRIM, which is crash-safe; Windows' scheduled retrim
  returns the space. A lower TRIM that fails later is counted, not reported, and
  does not fault the cache. Diagnostics V29 count queued, sent, failed, dropped,
  skipped and pending TRIMs. A TRIM on a paused cache still completes after its lower
  TRIM; a paused cache has no earlier writes left to wait for.
  `flush-order/trim-completes-while-group-held` requires the TRIM to return within
  one second while an earlier group's lower write is held; before plan 216 it
  returned only after that hold.

Under Driver Verifier, `trim-cache` passed 12/12 and the focused campaign 98/98
with mode 3 on. **Verification gap:** the fence's holding path and the forwarded-write wait have
not been reached. NTFS keeps a file's writes behind that file's outstanding
file-level TRIM, so a rewrite always arrived after the TRIM. Reaching the fence
needs a writer outside that ordering, such as raw volume writes, which the
verifier never performs. `trim-cache/async-eager-ordering` reports which path
occurred. With write ordering on, the group frontier itself keeps newer versions
behind a queued TRIM; its fence is a second guard there.
[Evidence](PERFORMANCE.md#prio-162).

The test VM's disk accepts some kinds of TRIM. On 2026-10-18 the hypervisor
counted about 891,000 successful unmap operations on it, none failed, and
QueueCache's TRIM counter rose in 32 of 132 cases. That counter only counts
TRIMs the lower disk accepted. This did not establish support for TRIM within
a file that is still allocated. [R18](#file-level-trim-on-the-test-disk-r18)
covers that distinction. TRIM correctness
is verified on a VHDX (`trim-cache`): trimmed pending data is dropped, not
written, and everything else reads back exactly.

### Large writes no longer share a partly covered cache block with an offloaded copy

Found by code review (stabilization item R2), never observed on a run. The cache keeps
4 KiB blocks with one valid bit per 512-byte sector, but its "being filled" flag
(`Filling`) belongs to the whole block. Up to 0.4.932.1, a fitting non-paging write of
256 KiB or more that spans at most 256 blocks handed its payload copy to an
offloaded-request thread. That copy's entry protects its exact byte range: a later
write waits only if its bytes overlap (`QcCacheProcess`, `PagingReadsOverlap`), and a
caller-thread write declines only then. On a volume with 512-byte sectors a write of
256 KiB + 512 bytes at a block boundary covers only the first sector of its last block,
so a 512-byte write to the second sector of that block did not wait. Its admission
checked pins, in-flight drains and sealed groups but not `Filling`, reused the block the
copy was still filling, and its `FinishWrite` cleared `Filling` for the whole block. A
drainer could then write the block's valid sectors (only the second one) and mark it
clean or release it before the first copy published its sector:

- the first write's sector was never written to the disk (it was gone once its clean
  block was evicted), while its bytes still counted as unwritten, so every later flush,
  disable or shutdown drain waited for good;
- if the block had been released and reused, the late copy wrote into another block's
  buffer and its publication marked that block's sector valid and its fill finished;
- with write ordering on, a write-through large write seals its group when admitted,
  so the neighbour created a newer version without the copy's sectors; the copy then
  filled either that newer version (leaving the older one marked filling, so its group
  never drained) or the older one (hidden behind the newer one until written out).

The leading edge (a write starting one sector before a block boundary) and two
offloaded writes sharing a block behaved the same. Reads were safe: a read whose bytes
overlap waits, and one of other sectors copies only its own sectors.

**Fix (the build after 0.4.932.1):** only a write whose start and end are both on 4 KiB
block boundaries is offloaded (`QcWholeBlocks`); one with a partly covered edge block is
copied on the request worker, which takes nothing else until it has published it, as
for every write below 256 KiB. An offloaded copy then owns whole blocks, so every
request touching one of them overlaps its bytes and waits, and no admission meets
another request's `Filling` block (asserted in checked builds). Rounding every
byte-range check against an offloaded copy to 4 KiB blocks instead was rejected: the
worker's write and read waits, the caller-thread decline, read offload and page-in
progress would all have had to agree, and the measured workloads (DiskSpd,
CrystalDiskMark, NTFS cluster I/O) already write whole blocks. Unaligned large writes
lose only their parallel copy. No lower I/O, wait or drain was added to admission.

`shared-block-writes` (plan 228) races such writes against a 512-byte neighbour in Fast,
Strict and ordered Fast, compares every byte through the cache, after a flush and after
disable, and requires that no partial-edge copy is offloaded while a whole-block control
is. On the VM under Driver Verifier, on Q: (512-byte sectors), it passed 3/3 on 0.4.947.1
and again on 0.4.948.1: of 512 pairs per pattern, the partial-edge patterns offloaded no
copy and the aligned controls 511 or 512; on 0.4.948.1 both writes of a pair were in
flight together in 504 to 512 pairs; every final disk image equalled the expected one.

**Verification gap:** the race itself is timing-dependent: no lab hold exists for an
offloaded copy, so a pass cannot prove the interleaving. On an older driver the counter
check fails at the first offloaded partial-edge pair; that negative control has not run.

**RAM-first evidence (R2d).** The three Eager races include verification reads
and background drains. Their passes cannot establish zero lower I/O during
admission. On VM build 0.4.955.1 all three passed, but the separate Deferred
Fast sample included one extra 4 KiB paging write (266,752 bytes in 66 slots
with no lower attempts). Plan 235 warms the same open handle, flushes and
empties the cache before measuring. With the locally built plan 235 CLI and
the same 0.4.955.1 Lab drivers under Verifier, setup observed 266,752 bytes in
66 slots and returned to zero. The measured overwrite added exactly 262,656
dirty bytes in 65 slots with no lower reads, writes, flushes or discards.
All four cases passed and 13 saved disk images matched their expected bytes.

**Verification fix (R2c):** The old 30 s pair timeout could free native buffers
while a shared-block write was still running. The worker now waits for both
writers before cleanup. Recovery from a stuck native write remains unverified.

### A direct write no longer releases a cached block that a read of its other sectors still uses

Found by code review while tracing stabilization item R2 on the build after 0.4.932.1;
never observed. A read pins the cached version of each 4 KiB block it reads and then
copies from it without the cache lock; the pin is what keeps that version from being
released and reused. A write the driver sends straight to the disk (`DirectWrite`:
Strict write-through and paging writes kept off the cache; also a page-file learner's
write and the barrier fallback of a write larger than the cache's write share) dropped
the cached clean copy of every block it touched (`InvalidateCleanRange`) without
checking pins. The request worker waits only for offloaded reads whose bytes overlap
the write, so an offloaded read of other sectors of the same block (a partly cached
miss, or a RAM hit of 256 KiB or more) kept using a released copy. Once the slot was
reused for another block, the read returned that block's bytes, and its unpin then
underflowed the new owner's pin count (the slot was never released again) or, for a
copy already marked to go when unpinned, released the slot a second time and damaged
the cache's index and lists. With write ordering on, an ordered TRIM's completion,
which runs on an offload thread beside reads, dropped clean copies the same way.

The same trace found an older gap. A clean copy that a read pinned when a newer write
replaced it, or when its own write-out finished without being kept (keep written data
off, a disabled cache, or a newer version already waiting), was only marked to go when
unpinned and stayed in the block index behind the newer version. If that newer version
was released first (written out and not kept, evicted, or dropped by a direct write)
while the read still ran, lookups found the older copy again: reads of the replaced
sectors returned older data, and a write to another sector of the block copied the
older sectors into its new version, so the drain could write them back over newer data
on the disk.

NTFS with 4 KiB clusters never puts two files in one block, so both need a program that
reads and writes one file in 512-byte units at the same moment on a volume with 512-byte
sectors, with the second write, drain or eviction falling within the read.

**Fix (the build after 0.4.932.1):** a clean copy that is dropped or replaced while a
read pins it leaves the block index at once and keeps its buffer, valid sectors and
list place for the reads that pinned it; the last of them releases it (`RetireClean`;
the release then skips the index). A pinned copy is therefore never released or reused,
an indexed clean copy is always its block's newest version, and later lookups find the
newer version or nothing and read the disk. Unpinned copies are released at once, as
before. Dropping only the written sectors from a pinned copy's valid mask was rejected:
readers copy from a pinned copy without the lock and rely on its mask not changing,
the clean-byte counters would have needed adjusting, a copy left with no valid sectors
would have stayed in the index and blocked read fills of its block, and the older gap
would have stayed open. A drain pins only the dirty versions it writes and drops its
pin before a version turns clean, so a direct write never meets a drain's pin; eviction
already skipped pinned copies, and a TRIM on the request worker starts only after every
offloaded read has finished. No lock, wait, allocation or lower I/O was added; releasing
a slot tests one more flag.

**Verification gap:** only host checks target it. A randomized model of the block store (kept
outside the repository) ran the real `cacheblocks.inl` and `TrimSlot` with pinned reads,
cached and direct writes, drains with and without kept writes, read fills, evictions and
ordered TRIM completions. Without TRIMs the code before the fix failed 4,410 of 5,000
runs (a pinned copy released, or a lookup returning older sectors); without direct
writes or TRIMs it still failed 2,566 of 5,000 (the older gap). The fix passed
20,000 runs of 1,000 steps that reached every changed path, with the disk equal to the
last written data after draining. The Windows build compiled it in 0.4.947.1. On the VM
it ran only incidentally: `shared-block-writes` and `quick` passed on 0.4.947.1 and
0.4.948.1, and the focused campaign with `stress-races` on 0.4.947.1, but none of them
forces a direct write against a pinned read. `shared-block-writes` was not extended:
without a lab hold on an offloaded read, a run
cannot show that the read still pinned the block when the direct write dropped it, and
on the old driver the released slot is rarely reused before the read copies, so a pass
would not tell the builds apart.

### Setup no longer restarts or reports success after driver setup fails

**Application-only updates.** Setup used to request a restart even when both drivers
were unchanged. It now reuses a verified matching pair, keeps ordinary volume caches
active and waits for the updated managed service. Managed disks must still be stopped.
An unverified match or a pending driver restart keeps the full installation path.
See [setup results](DEVELOPMENT.md)
and the [installer checks](TESTING.md#1-host-tests).

**Windows 11 VM, 0.4.973.1 Lab (`7a09729`, 16 December 2026).** The CI installer
ran unattended with `/NORESTART`. All three installs exited 0. The Inno log recorded
the restart decision independently of the flag suppressing the actual restart.

| Install | Driver script exit | Inno requested restart |
|---|---:|---|
| Upgrade from 0.4.964.1 | 3010 | Yes |
| Repeat before restarting | 3010 | Yes, the previous change was pending |
| Repeat after restarting and verifying both loaded file hashes | 0 | No |

On the last run, both loaded paths and hashes were unchanged. The managed service
returned to Running, registration passed, and the count of boot registration backups
stayed the same. Both volume caches were disabled and there were no managed disks.
The **Open QueueCache** finish-page checkbox, an active Fast system cache and a Stable-to-Stable
upgrade with different application versions were checked on 23 December 2026
([below](#update-queuecache-asks-whether-to-include-beta-builds)).

Found by review (stabilization R8). Up to 0.4.932.1, Setup ran driver setup at
`ssPostInstall` and showed a message,
but `NeedRestart` always returned True: Setup still offered a restart, `/VERYSILENT`
without `/NORESTART` restarted without asking, and Setup exited 0, so **Update
QueueCache** and unattended installs reported success. Inno Setup calls `NeedRestart`
during installation, before `ssPostInstall`, so an outcome-dependent `NeedRestart`
alone would not have helped. The messages were plain `MsgBox` calls, which
`/SUPPRESSMSGBOXES` does not suppress: an unattended install whose driver setup failed
waited for a click, as did an unattended uninstall whose drain failed.

**Fix (the build after 0.4.932.1):** driver setup runs as soon as every file is copied
(from the last `[Files]` entry), before Setup decides on a restart, with Cancel
disabled. One outcome drives the message, the last page, `NeedRestart` and the exit
code. After a failure Setup neither offers nor performs a restart, restarts no
application it closed, and reports a failure code. Messages respect `/SUPPRESSMSGBOXES`.

**Follow-up (R8a).** A failed filter deletion could be ignored before deleting
the service. PowerShell exit 1 could also look like a verified rollback. Setup now
returns 101 only for script exit 41 (before activation or verified rollback),
105 for unverified rollback (5) and 109 for unknown results including exit 1.
For 105 or 109, do not restart until registration is checked.
Rollback, uninstall and recovery check the complete typed filter list before
removing or disabling the service and verify the resulting service values or
absence. Recovery confirms both changes together and waits for hive unload
before reporting success. See [setup results](DEVELOPMENT.md).

**Fast system-drive upgrades (R17).** Fast can defer a filesystem flush.
Before changing boot registration, setup now flushes each drive holding the
controller, backup or staged driver, then verifies the files. It checks the
SYSTEM hive flush and repeats the system drive flush after activation or
rollback. Each filesystem flush is followed by an explicit QueueCache flush
and counter check where attached. Ambiguous drive or filter state stops setup.
The VM upgrade from 0.4.948.1 to 0.4.954.1 exited 0. Setup logged filesystem
flushes on C: and QueueCache flush counts 0 to 1 before activation and 1 to 2
after it. Both Lab hashes matched after restart. The cache on C: was disabled.
An active Fast system cache and recovery after interrupted upgrades remain unverified.

PowerShell 7 host tests exercise these paths in memory and check the Inno Setup
source and driver setup outcomes.
On the VM the compiled 0.4.947.1 lab installer ran
unattended (`/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /TRUSTTESTCERTIFICATE`) with driver
setup succeeding: exit code 0; its log records `Install-Driver.ps1` exiting with 3010
(restart needed), the outcome "Setup exit code 0" and that Setup would not restart
Windows automatically; the loaded drivers matched the package's hashes.

**Verification gap.** Windows CI runs the R8a fixture in Windows PowerShell 5.1
and PowerShell 7. Compiled Setup failures (including silent failures and restart
suppression), actual rollback and uninstall failures, and offline SYSTEM hive
recovery remain unverified. The earlier success run did
not exercise those paths.

### A failed settings change reports what the driver reads back

Found by review (stabilization R6). Every settings change (`qcache policy apply`, pause
and resume, the app's Cache settings, a saved profile at startup, a disk image's cache)
first disables and drains the cache. Up to 0.4.932.1, when that Disable failed, the
error said "Its existing settings are unchanged" without asking the driver. The driver
clears Enabled before it drains (`QcCacheBarrier`) and returns the failure afterwards:
a failed drain write left the cache disabled and faulted with its writes still in RAM,
and a failed lower flush left it disabled and faulted with no dirty bytes. A failed
restore after a later step reported a reading without comparing it, and a successful
restore was not read back at all.

**Fix (the build after 0.4.932.1):** after any failure in the change, management reads
the same device back under the same configuration lock and compares it with the state
read before the change: identity (cache instance, volume size) first, then enabled,
RAM budget, preset, options, write ordering, fault, last error and the error count.
The error then says which of these holds:

- **unchanged**: the change failed before the driver changed anything, and the cache
  reports the same settings, health and configuration generation;
- **restored**: the previous settings were applied again and the readback confirms them;
- **changed**: what differs, and the cache's state now (enabled or not, status and fault
  code, bytes not yet on disk and in flight), with what to do: fix the disk, Retry
  (`qcache policy retry`), then apply again;
- **unknown**: the readback failed, another cache instance or volume size answered, the
  generation moved, or restoring reported an error; nothing is claimed and the error
  asks for a refresh.

R6b fixes a case where Lab write ordering mode 2 could be reported as
restored even if the driver returned mode 1. Rollback now requests and verifies the exact driver mode.
If ordering or options disappear from readback, the outcome is **unknown**
unless another difference proves **changed**. After a flush-only failure,
Retry reissues the flush without replaying writes that are no longer dirty.
The mode 2 rollback still needs verification on a Lab volume.

`ConfigurationNotAppliedException` carries the outcome, the readback and its
differences, and keeps the original, restore and readback errors separately; it
replaces the `PreviousSettingsRestored` flag. Nothing is retried, re-enabled or
discarded to bring the earlier picture back, and saved settings still change only after
a successful change. The CLI and the service report the message. The app shows it on
the volume, as a warning when unchanged or restored and as an error otherwise, reads the
driver again at once, and rediscovers volumes when the outcome is unknown. A paused cache
that still holds writes now reads **Paused, writes pending** in the app (needing
attention), `qcache volume list` and `qcache status` (it was **Paused**), and the app
shows a faulted cache with no dirty bytes as **Disk error** (it was **All writes on
disk**). The driver is unchanged: its state report was already right. A failed Disable
does not advance the configuration generation, so management compares the settings
themselves rather than the generation.

Host tests, on Linux, with fake drivers: a Disable refused before any change, a Disable
that cleared Enabled and then failed a drain write with 8 MiB kept, a lower flush failing
with no dirty bytes, a failed readback, another cache instance, a moved generation, a
changed volume size, a fault while the new settings start (the restore stops at the
driver's refusal and does not enable again), a failed restore with and without a
readback, and genuine restores; headless app checks for each outcome.

On the VM with 0.4.947.1, on a lab volume: with lab fault 1 (drain write error) armed,
`qcache policy apply` reported **changed**: disabled, faulted with 0xC0000185 and
8,445,952 bytes pending. The later JSON snapshot showed 8,437,760 dirty bytes and zero
in flight. Retry and Flush succeeded and both 8 MiB file hashes matched. When lab fault 3
failed the lower flush, no bytes were dirty, but 8 MiB of clean writes survived Retry
and Flush. The test resumed through settings, skipping the paused overwrite and plain
Enable sequence that can expose stale data (R6a). Lab fault 13 (a thread start
failing during the change) gave **restored**, as did `policies/settings-rollback` (lab
faults 6 and 7) in the focused campaign, where `stress-races` also passed.

**Verification gap:** the app's volume card was not compared with the CLI, and **Paused,
writes pending** did not appear in this run. Not repeated on 0.4.948.1.

**Retry after a failed Disable (R6a).** A failed drain or flush could leave clean
copies indexed while the cache was disabled. After a successful Retry, a direct
write could bypass those copies. Plain Enable could then return old data or a
later partial write could put it back on disk. Retry on a disabled cache now
finishes the disabling barrier. Only after a successful drain and flush does it
discard clean copies and advance the generation. Retry on an enabled cache keeps
its clean data. Plan 231 adds `disable-retry` for both failures, a paused overwrite,
plain Enable and neighboring-sector and disk readback. Both cases passed on
0.4.954.1 under Driver Verifier. Each failed Disable retained 4 KiB of read
and 8 KiB of write clean copies. The failed drain retained another 4 KiB dirty.
Both retries ended with zero occupied slots and both final disk images matched.

### Inactive volumes no longer start cache threads

Found by review (stabilization R5); counted from the code, not measured. The filter
attaches to every volume. Up to 0.4.932.1 attaching (`QcAddDevice`, `QcCacheInitialize`)
started, besides the volume's request worker, its cache's sixteen offloaded-request
threads and eight drainers, whether or not the volume ever got a cache: 25 kernel
threads per volume, each with its own kernel stack, so 40 attached volumes held 1,000.
With nothing to write, each drainer still woke every 100 ms (a timed wait), about 80
wake-ups a second per volume. If one of the 24 could not be created, the attach
failed, a risk for the boot volume (stabilization R9).

**Fix (the build after 0.4.932.1):** attaching sets up the cache's state only and starts
no thread, so nothing in it can fail; a volume without a cache has only its request
worker. The other 24 threads start when the cache is configured, before it gets RAM, or
when write ordering is selected (drainer zero flushes each ordered group, and a TRIM
seals one even on a cache without RAM). They stop when the cache is released with
ordering off (`qcache policy remove` turns ordering off after the release), when a
configuration fails and leaves no RAM, and when the volume is removed. A paused,
faulted or suspended cache keeps them for its drain, flush and Retry. The request
worker makes these changes on a system work item and serves page-ins meanwhile:
creating, waiting for and closing threads runs pageable kernel code, and a page fault on
the request worker would queue its own page-in behind itself. The set counts as running,
and requests are offloaded to it, only once all 24 exist. If one cannot be created,
those already created are joined, the stop flags and events are reset, and Configure (or
the ordering selection) fails with that error, leaving the cache as it was; a later
activation starts a fresh set. On a volume without them, a TRIM that reaches the request
worker goes down on that worker without a range fence, as with asynchronous TRIM off.
An active cache has the same threads, drain parallelism and offload decisions as
before. Lab faults 12, 13 and 14 (`qcache lab-fault <volume> 12`) fail the next start at
its first thread, after half the offloaded-request threads, or at its last thread.
After a second review, a volume whose work item could not be allocated at attach no
longer changes its threads on the request worker itself (where a page-in routed to that
worker would wait behind the change): its Configure or ordering selection fails with
insufficient resources and the cache stays without RAM or threads. And stopping the
threads no longer fails an explicit flush that write ordering had handed to one of them:
only a wait for ordered groups that the stop cut short (removal) fails; once ordering is
off (only after a barrier that drained and flushed everything) the flush still sends
its lower flush and succeeds.

Not changed: an active cache's idle drainers still wake every 100 ms (the Deferred, age
and idle triggers rely on those checks), as do drainers above the configured
parallelism. Each volume's cache state, including the offloaded-request threads' pin
scratch (16 KiB), stays in its device extension.

On the host, `writecache.h`, the policy checks and the new lifecycle functions compiled
with g++ against stub Windows headers with strict warnings.
A host model (kept outside the repository) ran those functions with simulated threads,
events, spin locks and work items: 20 activation and release cycles on the work item
and the inline path, since removed (24 threads each time, every handle waited for and
closed once, stop flags and events reset, unused drainers idle after a restart); threads kept with
RAM, with ordering and on a removed volume; lab faults 12 to 14 and simulated creation
failures at the 1st, 6th, 17th and 24th thread (nothing left running, the next
activation works); and teardown. Three deliberate bugs (an event, a handle or the stop
flag not reset) each failed it; the second review's two changes were checked by reading
only. The Windows build (warnings as errors) compiled it in 0.4.947.1.

On the VM with 0.4.947.1 (Driver Verifier off for this count), the System process's
threads in the filter: 6 at boot, one request worker per volume; attaching the lab VHDX
added 4, one per volume; each `qcache configure` added 24 (16 offloaded-request threads
and 8 drainers) and each `qcache policy remove` removed 24, over 10 cycles without
growth. Lab faults 12, 13 and 14, each armed before a configure, made it fail with the
cache left at budget 0 and no thread left over; the next configure worked. Selecting
write ordering on a volume without a cache added 24 and turning it off removed them;
detaching the lab VHDX without caches removed its 4.

**Verification gap:** removing a volume that has a cache, and a short active-cache
workload compared with the parent build, were not measured. The count was not repeated
on 0.4.948.1.

### Optional setup failures no longer stop a volume from starting

Found by review (stabilization R9); inferred from the code, never observed. The filter
is a boot-start Volume-class upper filter, so it is in every volume's stack, the
Windows volume's too. If its `DriverEntry` fails, or its `QcAddDevice` fails for a
volume, Windows does not start that volume's stack; for the Windows volume that is a
boot failure (INACCESSIBLE_BOOT_DEVICE). Up to 0.4.932.1:

- The load required `LabAllowedDriverKey`, the old one-volume selector, even with
  `ClassCoverage` 1: a missing value, one that was not a terminated string, or one
  longer than 511 characters failed it. Setup writes `unconfigured`, so only a value
  removed or damaged later did this.
- The load returned the result of creating `\Device\QueueCacheBudget`, the control
  device through which the RAM-disk provider reserves memory from the shared budget.
- `QcAddDevice` returned the failure when it could not create its device object,
  attach, register the last-chance shutdown notification, or start the volume's request
  worker. (Since R5 it no longer starts any cache thread.)

**Fix (the build after 0.4.932.1):** neither the load nor an attach fails any more.

- The attachment policy is decided first (`QcShouldAttach`). `ClassCoverage` 1 attaches
  to every volume and never reads `LabAllowedDriverKey`. Without it, only the volume
  whose driver key equals a valid `LabAllowedDriverKey` (a non-empty, terminated
  string without an embedded NUL) is attached; a missing or malformed value, or an
  unreadable service key, loads the driver attached to no volume. A bad value never
  widens coverage: the part before an embedded NUL is not used. `qcache volume list`
  and `qcache developer driver registration` then say that QueueCache attaches to no
  volume.
- The shared memory budget (its limit, reservations and startup epoch) is in-memory
  state that cannot fail. If only its control device cannot be created, the driver
  loads, volume caches keep the same budget and limit, and the RAM-disk provider can
  reach no budget, as when the filter is not loaded: it creates no RAM disk, and its
  startup session fails, so the managed-disk service (`QueueCache.ManagedDisks`) stops
  at startup with that error and does not restore saved caches until a restart with
  the device. The control device's pointer is now set only once the device exists.
- A volume that cannot get a device object, an attachment or its request worker
  starts without the filter: everything created for it is undone (shutdown
  notification if registered, cache state and work item, attachment, then the device
  object) and the attach reports success. QueueCache does not answer on that volume
  (`qcache volume list` shows no filter there).
- A volume whose shutdown notification cannot be registered is attached and passes
  I/O through, but configuring a cache on it is refused with `STATUS_DEVICE_NOT_READY`
  before any memory or thread exists, because the shutdown request that writes a
  cache's data to the disk would not reach it. Management turns that error from
  Configure into "QueueCache cannot cache this volume ... restart Windows (or reconnect
  the disk) to try again" (`CacheControlFailure`), which the failed settings change
  quotes in the app and in `qcache policy apply`. Removal unregisters the notification
  only if it was registered.
- Each case is logged with `DbgPrintEx` (no event log entry). All of them happen before
  a cache exists, so no written data is at stake. Lab faults: `DiagnosticMode` 16 (no
  budget control device), 32 (every volume attached as if its shutdown notification
  failed) and 64 (no volume attached, as if each request worker failed); any nonzero
  `DiagnosticMode` is reported as a registration problem and blocks the verification
  suites.

Not changed: setup still writes `LabAllowedDriverKey` `unconfigured`, which a driver
older than this build needs in order to load. Write ordering can still be selected on a
volume attached without its shutdown notification; without a cache it holds no data.
The managed-disk service still needs the provider's startup session, so without the
budget's control device it neither offers RAM disks nor restores saved caches.

On the host, the policy checks (`QcShouldAttach`) compile into every driver build, and
`writecache.h` with them compiled with g++ against stub Windows headers. A host model
(kept outside the repository) compiled the exact text of
`QcAddDevice`, `ReadServiceSettings` and `DriverEntry` with g++ against stub WDK calls
and ran 66 checks: class coverage with the selector missing, `unconfigured`, a DWORD,
unterminated, overlong and valid; without class coverage a valid selector (also in
another letter case), and a missing, DWORD, REG_EXPAND_SZ, empty, zero-length,
unterminated, odd-length, embedded-NUL and overlong one; `ClassCoverage` as a string or
2; an unreadable service key; a failed budget control device; each attach failure
(device object, attachment, shutdown notification, CSQ, request worker, notification
and worker together); an existing attachment; and `DiagnosticMode` 1, 16, 32 and 64.
Every load and attach reported success, nothing was left behind, and a notification was
unregistered only when registered and a device detached before its deletion. Nine
mutations (the old failing load or attach, an unconditional unregister, a missing
detach or cache teardown, a leaked device, an unrecorded notification failure, and
matching without the selector's validity) each failed it. The management tests cover
the messages. The Windows build (warnings as errors) compiled it in 0.4.947.1.

On the VM with 0.4.947.1, from a VM snapshot deleted afterwards:

- `ClassCoverage` 1 with `LabAllowedDriverKey` deleted: Windows started, the filter
  attached to every volume, and `quick` passed.
- `DiagnosticMode` 32: Windows started, and configuring a cache and `qcache policy apply`
  on W: and on Q: were refused with the message above, with no memory or thread
  allocated.

**Verification gap:** the rest has not run, and nothing of this on 0.4.948.1. Run each
case from a snapshot taken just before (each changes boot-start settings; keep the
offline-hive recovery of [the C: boot reset](#volume-filter-boot-reset-on-cs-volume-found-and-fixed-before-merge)
ready), restart after each change and check that Windows starts, that
`qcache developer driver loaded` shows this build, and that ordinary reads and writes
work on C: and on Q:. Then:

1. `ClassCoverage` 1 with `LabAllowedDriverKey` as a DWORD, then as a 600-character
   string: `qcache volume list` shows the filter on every volume, and a cache on Q:
   configures, enables and passes `quick`.
2. `ClassCoverage` 0 with `LabAllowedDriverKey` deleted, then as a DWORD, then as a
   string with an embedded NUL after Q:'s driver key: no volume shows the filter, and
   the registration check reports the lab restriction (with no key: attaches to no
   volume). Then a valid value naming Q:'s volume: only Q: shows it.
3. `DiagnosticMode` 16: volumes work and a cache applied by hand works; no RAM disk
   can be created and no memory is reserved for one; the managed-disk service stops at
   startup with the provider's error (record what the app and `qcache volume list` show
   for saved caches it did not restore).
4. `DiagnosticMode` 64: Windows starts with the filter on no volume; every volume
   works and `qcache volume list` shows no filter on any of them.
5. Remove `DiagnosticMode`, restart and confirm that the registration check is clean
   again. Separately, attach and detach the lab VHDX 20 times with Driver Verifier's
   low-resources simulation on `qcachelab` (it starts injecting about seven minutes
   after boot, so it reaches runtime attaches, not the boot volume): the system stays
   up, the VHDX volume mounts every time with or without the filter, and the driver's
   current pool allocations in `verifier /query` do not grow over the cycles.

### A failed drain no longer fails a device power request

Found by review (stabilization R3); inferred from the code, never observed. A volume's
power policy owner asks its device to change power state with `IRP_MN_SET_POWER`.
[Microsoft's contract](https://learn.microsoft.com/en-us/windows-hardware/drivers/kernel/irp-mn-set-power):
function and filter drivers above the bus driver must not fail a request to set a device
power state, and each driver passes every power request down. On a volume whose
requests go through the request worker (an active cache, or one that is faulted,
suspended or holds unwritten data), the worker first drains the cache before a
power-down (any state below D0): it disables the cache, writes out its data and flushes
the disk (`QcCacheBarrier`). Up to 0.4.932.1, if that failed (a drain write or the flush
failed, the cache was already faulted, which fails the drain at once, or the volume was
being removed), the worker completed the power request with the drain's error and never
sent it to the volume's lower drivers. Two smaller cases: while the volume was being
removed, a device power request the request queue refused was failed with
`STATUS_DELETE_PENDING`; and a second power-down before D0 (D2, then D3) recorded the
already disabled cache, so D0 did not re-enable a healthy one, while a D0 after a
power-down and then a shutdown request re-enabled the cache after shutdown.

**Fix (the build after 0.4.932.1):**

- The drain is still attempted before every power-down, and a successful one behaves
  as before: the cache is disabled, empty and suspended, the request goes down, and a
  successful D0 enables it again if it was enabled.
- The power request now always goes down, once, and completes with the lower drivers'
  status, whatever the drain's result. After a failed drain the cache stays disabled and
  faulted with its unwritten data in RAM. Each failed batch can increment Errors.
  Suspension blocks Retry and Enable until D0.
- **R3a follow-up (device trace on 0.4.962.1, below).** A fault could let power overtake a
  selected write, a later sparse run or an offloaded flush. The routed power barrier
  now waits for those owners and any TRIM being sent, even on failure, before
  reading the final cache status. Pending flushes keep the request worker in use
  even after Disable. A snapshot preparation releases its cache ownership before
  forwarding the original control. That control may reach the lower driver later.
  Waiting even for its dispatch to return could deadlock on an NTFS log write
  queued behind power. The boundary covers cache-generated work only.
- D0 does not enable it again: only a power-down whose drain completed lets D0 restore
  the cache. The fault stays until an explicit Retry (`qcache policy retry`, or Retry in
  the app); `qcache policy flush` then writes the data out and flushes the disk, and
  Enable resumes the cache. A failed write and a failed disk flush are both faults: after
  a failed flush nothing may be left to write, but the data is not known to be on the
  disk until a later flush succeeds.
- A further power-down before D0 keeps what the first one recorded, unless its own drain
  fails, and no D0 enables the cache again after a shutdown request.
- During removal, a device power request the request queue refuses is sent down; its
  own remove lock keeps the lower device attached until it completes.
- Diagnostics V33 (`PowerRequests` in `qcache policy diagnostics`): power-downs whose
  drain failed and that were still sent down, device power requests sent down by the
  request worker, the last one's state (1 = D0, 4 = D3) and lower status, and the last
  power-down's time from the start of its drain to its lower completion. Each failed
  drain also logs a kernel debug message (`DbgPrintEx`) with its status and the bytes
  kept in RAM.

Not changed: other power requests (system power, queries, wait-wake) were and are passed
straight down. A volume whose requests do not go through the request worker (no cache,
or a paused cache with no outstanding work) passes device power requests straight down
without a drain, as before, and they are not counted. A request that arrives after
removal has closed the remove lock is still completed with `STATUS_DELETE_PENDING`: the
filter is being deleted and its lower device may already be detached. `IRP_MJ_SHUTDOWN`
is not a power request; it reaches this device only because the filter registered for it
([Microsoft's contract](https://learn.microsoft.com/en-us/windows-hardware/drivers/kernel/irp-mj-shutdown)
neither requires passing it on nor forbids failing it), so after a failed shutdown drain
it is still completed with the drain's error and the cache is suspended.

**Verification gap:** host checks only. A host model (kept outside the repository)
compiled the exact text of `Process`'s shutdown and device power branches and of
`QueueRequest` with g++ against stub WDK calls. The power branch ran healthy D3 and D0;
a failed drain write, a failed flush, removal during the drain and a cache already
faulted before D3; D2 then D3, healthy and with a failed second drain; D3, shutdown and
D0, with and without another D3 before D0; a failed power-up; and a cache never enabled:
every request was sent down once and completed with the lower status, the fault and
unwritten bytes stayed, D0 resumed only after a complete drain, Retry's condition
refused it until D0, and the cache lock stayed balanced. The same model run on the
0.4.932.1 text sent none of the five failed-drain requests down and re-enabled the cache
at the D0 right after shutdown. `QueueRequest` ran a device power request queued,
refused by a closed remove lock and refused by the closing queue, and a read and a
shutdown request refused: one owner each, power requests sent down, remove locks
balanced; the 0.4.932.1 text failed both refused power requests. Four mutations of the
new code (resume after a failed drain, the second power-down's state, forwarding only a
healthy cache, keeping the resume at shutdown) each failed it. The management tests
check the V33 decoder. The Windows build (warnings as errors) compiled it in 0.4.947.1,
and the VM suites on 0.4.947.1 and 0.4.948.1 ran with it, but no device power request had
reached the filter on the VM or a PC until plan 237 (below).

No known trigger on the test VM: its firmware offers neither S3 nor S4 (Proxmox hides S4
by default, and only the host's root account can change that). Even sleep may not send a
device power request to a volume. In an S3 test on a real PC (0.4.784.1), a Fast
cache kept 512 MiB unwritten through sleep. On 0.4.959.1 Lab, a Fast cache over a
scratch NTFS VHDX kept a 64 MiB test file unwritten through 53 seconds of S3.
Windows resumed on the same boot. No device power requests, power barriers, or
lower writes or flushes were counted during sleep. The file hash matched after
wake and again after an explicit flush and reattachment. The volume's device
power path and failed-drain ordering remain unverified.

On the same PC and build, an existing NTFS volume on a Samsung T7 USB SSD
also resumed from S3 with a clean Strict cache still active on the same volume
instance. The device power request and barrier counters stayed at zero. An
8 MiB test file flushed before sleep matched after wake, including with the
cache removed. This setup also left the device power path unexercised.

Plan 237 adds `qcache developer verify --suite device-power` for the filter's device
power branch. The run creates a 1 MiB Lab RAM device (`qcpowerlab`, Lab packages only)
with the cache filter above it. It asks Windows' power manager for D3 and then D0 on
that device while Windows stays awake, and removes the device afterwards. The healthy
case requires the drain's write, then the flush, then D3 to reach the device. The
failure case holds the first lower run of a sparse block and fails another drainer's
write while that run is held (R3a). D3 must then reach the device only after the held
run completes and the block's second run arrives, with no write outstanding and no
flush. Retry after D0 must write the retained block.

On 0.4.962.1 Lab (`c2bbe0d`) the VM passed it 1/1 under Driver Verifier `0x209bb` on
the filter and `qcpowerlab.sys`, and restoration found nothing left. Healthy: the drain
wrote 4 KiB at offset 0 (device order 4) and flushed (5), then D3 arrived (6). D0
enabled the cache again. Failure: the other block's write arrived first (12) and
waited. The first sparse run was then held (13), and the waiting write failed (14).
Five seconds later D3 still had not arrived. After release (15), the second run
(512 bytes at 0x4400) arrived (16), then D3 (17), with no write outstanding and no
flush. The cache was faulted (`0xC0000185`, one error) and suspended, with the failed
4 KiB in RAM. The filter forwarded all four requests and counted one failed barrier.
D3 and D0 completed with status 0. D0 left the cache faulted, and Retry wrote the
block and flushed. The bytes read back from the device matched. This drives the
device power branch on a device the run owns, not on a volume stack below a file
system. There is no failing control: no build without the R3a wait has run it.

Whether a real volume receives device power requests stays an R10 question. Where
`powercfg /a` offers Standby (S3), on a disposable lab
volume with a Fast cache whose drain is Deferred with a long age limit, so written data
stays in RAM, and `qcache lab-fault <volume> 0` after each case:

1. Write a known pattern, read `qcache policy diagnostics` and the state, sleep
   (`pwrtest /sleep /c:1 /s:3`, or `rundll32 powrprof.dll,SetSuspendState 0,1,0` with
   hibernation off) and wake. If `PowerRequests.Forwarded` did not grow, the volume got no
   device power request: record that for R10; nothing below can run there. Otherwise
   (healthy control) Forwarded grew by two with `LastState` 1 and `LastStatus` 0,
   `PowerBarriers` by one, `BarrierFailures` by none, the data was written (lower write
   and flush attempts counted, nothing unwritten) and the cache is enabled again.
2. Failed write: write the pattern, `qcache lab-fault <volume> 1` (the next drain write
   fails without reaching the disk), sleep and wake. The machine sleeps and wakes without a
   hang; Forwarded grew by two with `LastStatus` 0, `BarrierFailures` by one, and the
   debug message (WinDbg, or DebugView capturing kernel output) names the bytes kept; the
   cache is faulted (0xC0000185), not enabled, with the unwritten bytes still in RAM.
   Retry, then `qcache policy flush`: the bytes are written and read back equal, also
   after `qcache policy disable`; then Enable works.
   Repeat with lab fault 4 (the write reaches the disk and is reported failed).
3. Failed flush: write the pattern, `qcache lab-fault <volume> 3` (the next barrier flush
   reports failure without being sent; a Fast cache's application flushes do not use the
   barrier, so nothing else takes it first), sleep and wake: as in 2, with nothing left
   unwritten; after Retry, `qcache policy flush` counts one more lower flush and succeeds.
4. Already faulted: arm lab fault 1 and let `qcache policy flush` fail before sleeping:
   the power-down counts a failed drain with no new lower write, and recovery is as in 2.

### A Storport bus reset completes the RAM disk's queued writes

Found by review (stabilization R4); inferred from the code, never observed. The RAM disk
provider (`qcramdisk`, a Storport virtual miniport) completes most requests inside StartIo,
but hands a write of 128 KiB or more to a per-processor worker thread when its adaptive
policy chooses one (mostly while other writes are in flight): StartIo returns, the request
waits in the worker's queue (linked through its SRB extension) and the worker copies and
completes it. [Microsoft's contract](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/storport/nc-storport-hw_reset_bus):
Storport pauses the adapter's queues and calls `HwStorResetBus`, and the miniport completes
the requests it received through StartIo during that routine, with `SRB_STATUS_BUS_RESET` if
necessary. That page says the call comes at DISPATCH_LEVEL holding the StartIo lock, but a
virtual miniport has no StartIo lock: Storport calls its
[`HwStorStartIo`](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/storport/nc-storport-hw_startio)
at any IRQL up to DISPATCH_LEVEL without one, and on 0.4.947.1 it called the provider's reset
routine at PASSIVE_LEVEL for `IOCTL_STORAGE_RESET_BUS` (see the verification below). Storport
resets the bus when a request times out and when a program asks (`IOCTL_STORAGE_RESET_BUS`,
`IOCTL_STORAGE_BREAK_RESERVATION`); its multi-tier reset first tries a logical-unit and a
target reset, which the provider does not support. Up to 0.4.932.1 the reset routine
returned success and did nothing, so writes waiting in a worker queue stayed outstanding
through the reset. They
were not lost and nothing was completed twice: the workers never wait, so they copied and
completed those writes, successfully, a moment later, and no request was handed back to
Storport while a worker could still use it.

**Fix (0.4.947.1, with its IRQL corrected in 0.4.948.1):**

- The reset removes every write still waiting in a worker queue, under that worker's queue
  lock, and completes it with `SRB_STATUS_BUS_RESET` without copying it; Windows' disk class
  driver sends it again. Its admission is undone as a worker's completion would: the write
  gate's count that Freeze and read-only wait for, the disk's outstanding-transfer count and
  its reference (removal waits for those) each drop once.
- Removal from a queue under its lock is the only way to own such a request, for a worker
  as for the reset, so each completes exactly once, and no queue link in Storport's SRB
  extension survives its completion. This version covered queue ownership only.
- The reset raises itself to DISPATCH_LEVEL for its whole run (0.4.948.1),
  takes the queue locks at that level and completes there, as a worker does; it works from any
  caller at or below DISPATCH_LEVEL. It needs no StartIo lock: StartIo fills a request before
  posting it under the queue lock and never touches it afterwards, so a write StartIo queues on
  another processor during the reset is either removed by it or, posted behind its scan,
  processed by the worker. Two resets at once would still complete each request once.
- On 0.4.948.1 a worker that had already taken a write could resume after reset
  returned and overwrite newer data. The queue lock did not cover executing copies
  or a StartIo posting behind the scan. The successful run below did not force
  this interleaving or establish a storage boundary (R4a).
- Large reads are never queued to a worker: StartIo copies them (also when idle workers
  help) and completes them before it returns. A read StartIo is copying on another processor
  during a reset is left alone and completes normally, and the reset
  skips the helper requests of a read being split. The helper requests of Direct access copies
  and asynchronous Direct reads are not Storport requests either: the reset leaves them
  queued.

Not changed: the logical-unit and target reset requests still fail as unsupported, so a
reset ends at the bus reset. `ScsiStopAdapter` and `ScsiRestartAdapter` only record a flag
that nothing reads; the workers run across them and finish what they hold, and
`FreeAdapter` still withdraws Direct access and stops the workers after they finish their
queues. The admitted-write counters (`WriteBytes`, and `WriteRequests` in `disk
statistics`) count a write each time StartIo admits it, so a write the reset completed
counts again when Windows resends it; the write generation also advances again. No new
counter: the RAM disk statistics reply has a fixed size without a version, so adding one
would break older management against a newer provider.

**VM result on 0.4.947.1 (Driver Verifier flags `0x209bb`):** the first
`IOCTL_STORAGE_RESET_BUS` of `ram-reset` bugchecked: 0xC4, parameter 1 `0x120015`,
"KeAcquireSpinLockAtDpcLevel should only be called at IRQL >= DISPATCH_LEVEL", in
`ResetTransfers` called by `ResetBus` from Storport's `RaidAdapterStorageResetBusIoctl` on the
requesting thread. Storport's code in that dump takes the "StartIo lock" of this adapter
through its interrupt lock, and a virtual adapter has no interrupt, so no lock is taken and
the IRQL stays where the IOCTL arrived. The 0.4.947.1 reset assumed DISPATCH_LEVEL and the
StartIo lock; without Verifier it could have held a queue lock at PASSIVE_LEVEL and been
preempted by that queue's worker on its processor, which would then spin on the lock
(inferred, not observed). Do not run `ram-reset` or other bus resets of a RAM disk on
0.4.947.1. 0.4.948.1 raises the IRQL in the reset itself (above).

**Executing writes across reset (R4a).** StartIo now
records the reset generation before lookup. Admission and each 16 KiB portion of
a SCSI write or UNMAP hold a shared lock while checking it. Reset changes the
generation exclusively before scanning queues. A worker cannot copy another
portion after that change. Overlapping resets keep admission closed until the
last one finishes. Each outstanding request keeps its owner, buffer and reference
through completion. Bytes already copied are not undone. A fresh Windows retry
can still overwrite concurrent writes. This adds synchronization per write and
per portion. The throughput cost has not been measured. Plan 232 separates these
two events with a Lab hold before completion and counts queue detachments directly.

**Reset fixture isolation (R4b).** Both reset controls can
affect other disks on the same bus. Earlier runners checked only the test disk.
The runner now requires an empty adapter before creation and rechecks the sole
published test disk's identity and SCSI address before each reset. Keep the adapter
dedicated throughout the run because enumeration and reset are separate operations.

**VM result on 0.4.954.1 (Driver Verifier flags `0x209bb`).** All six
`ram-reset` checks passed. The first 16 KiB, overlapping 4 KiB and unchanged
tail matched while the interrupted request still owned its buffer. The
provider had admitted 135,168 bytes in two writes then 266,240 in three,
confirming a separate 128 KiB retry. No worker or admitted write remained.
Both load phases accepted 16 of 16 resets. The provider counted six and seven
queued writes detached respectively. The disk was removed and the original
reservation restored. The fixture was alone on the adapter.

**VM result on 0.4.948.1 (Driver Verifier flags `0x209bb`):** `ram-reset` passed 5/5. Under
load Storport accepted 16 of 16 bus resets (longest 0.6 ms) and 16 of 16 break-reservation
resets (longest 8.4 ms). Surplus write admissions of 11 MiB and 3 MiB suggest 14
resubmitted 1 MiB writes. There was no per-request completion trace. All bytes
matched in the final readback.

On the host, a model (kept outside the repository) compiled the earlier queue-only
`ResetTransfers` with g++ against stub WDK calls and ran it under AddressSanitizer,
resetting repeatedly under a stand-in for the StartIo lock while
a StartIo thread queued writes under the same lock, one to four worker threads took and
finished them, and a Direct-access thread posted and withdrew help requests. In three runs
of 1,200,000 writes (about 40% completed by a reset) every write completed exactly once,
never while still linked or being copied, the write gate, outstanding count and disk
references balanced, and every help request was taken or withdrawn once; a sequential case
left help requests and a request on another bus linked, in order. Seven mutations (no kind
check, no bus check, completing before unlinking, scanning without the queue lock, a
missing write-gate end or reference release, a double outstanding decrement) each failed
it. After the VM bugcheck the model was changed to match Storport's virtual-miniport
behaviour: no StartIo lock, two StartIo threads queuing at PASSIVE_LEVEL, a reset caller at
PASSIVE_LEVEL and another at DISPATCH_LEVEL at the same time, and checks that every request
completes at DISPATCH_LEVEL and the caller's IRQL is restored. The corrected text passed three
runs of 4,000,000 writes (about 80% completed by a reset) and a ThreadSanitizer run; the
0.4.947.1 text, the corrected text without the raise, lowering the IRQL before completing and
never lowering it each failed, as did three of the earlier mutations (no kind check, scanning
without the queue lock, a missing reference release). The management tests check the `ram-reset` plan
(plan 229): its single case, slot layout, reset request layouts and IOCTL codes, the byte
oracle (a stale generation or another slot's data is found and named), the witness
arithmetic, every verdict and the check list, and on Windows that a missing check or an
unexercised reset fails the run. The Windows build of 0.4.947.1 compiled the reset routine
and that of 0.4.948.1 the IRQL correction. `IOCTL_STORAGE_RESET_BUS` reaches
`HwStorResetBus` directly (the 0.4.947.1 dump above);
`IOCTL_STORAGE_BREAK_RESERVATION` is documented to end at the bus reset when the logical-unit
and target resets fail, as they do here.

**Verification gap:**

1. Negative control, when 0.4.932.1's provider is installed for another reason: the same
   suite must fail `queued-writes-reset` (no write bytes above the written ones) with every
   other check passing. 0.4.948.1's surplus shows that the fixture reaches the reset routine
   while writes wait; the control would show that the check tells the builds apart.
2. A reset Storport starts itself after a request timeout has not been exercised; forcing
   one would need a lab hook that holds a worker.
3. Not covered by the suite: a reset during disk removal, stop/restart of the adapter
   (power transitions, R10), a second RAM disk on the same adapter during the resets, and
   Direct access (whose requests are not Storport requests).

### The filter no longer reserves its management replies on every request's stack

Found on the VM on 0.4.947.1 with Driver Verifier (flags `0x209bb` on the filter and the RAM
disk provider): `volumes` case `volume-detach` stopped Windows with a double fault (bugcheck
0x7F, parameter 1 `0x8`), a kernel stack overflow. Unwound frame by frame from the kernel
dump: a sector-size query NTFS sent from a work item while mounting the case's new 1 GiB VHDX
(on V:, itself a lab VHDX on Q:) went through two volume stacks, each with the filter, and
completed inline at the bottom, where Verifier's pool tracking checked whether enough stack
remained to capture a trace and faulted 16 bytes below the 24 KiB stack. The stack held
23,592 bytes: ntoskrnl 7,272 (20 driver calls at 224 bytes each under Verifier, the
completion and Verifier's pool tracking, the work item), QueueCache 6,496, Ntfs 2,512,
volsnap 1,696, CLASSPNP 1,632, vhdmp 1,456, partmgr 864, fvevol 640, volmgr 544, disk 288,
iorate and volume 96 each.

QueueCache's share is `QcDispatch`'s frame, 3,248 bytes on each pass and the largest frame on
that stack. The compiler gives the locals of the management-request branches inlined into
`QcDispatch` their own space in its single frame, which every request reserves, also one the
filter only passes down. `Forward` tail-calls the lower driver and adds nothing, and paging
classification (`QcCacheRecordPagingIo`, 112 bytes) returns before a request is sent down.
0.4.932.1's frame was 3,104 bytes; the 144 more are `QC_DIAGNOSTICS` growing from 1,560 to
1,704 bytes for the stabilization R3 (V33) and R11 (V34) counters. With 0.4.932.1's frames
this stack would have had 272 bytes left at the fault, enough for the check that faulted;
whether the rest of the request would have fit cannot be read from the dump. Either build
leaves this nesting at the edge of the stack under Verifier.

**Fix (0.4.948.1):** each management reply the filter completes itself is a
separate function that is never inlined, with the inline branch's text unchanged: diagnostics
(`QC_DIAGNOSTICS`, 1,704 bytes), performance (`QC_PERFORMANCE`, 616), the three state
versions (`QC_STATE_V3` 288, `QC_STATE_V2` 160, `QC_STATE` 128) and the device data
(`DEVICE_STATISTICS` 184 plus a `QC_STATE`). Each releases the remove lock and completes with
the same status, returned length and version negotiation as before, so the replies are
byte-identical; their structures are on the stack only while such a request runs, and none is
ever sent down. The functions that were already out of line and have large frames
(`EnsureDeviceGeometry` 1,152 bytes, `LogRemoval` 464, `RamDirectControl` 192) are now marked
never to inline, so a smaller `QcDispatch` cannot pull them back in. Reads, writes and
pass-through requests make no new call. What stays in `QcDispatch` is a `QC_STATE` for a
surprise removal's log entry (128 bytes), the start request's event (24) and scalars. The
request worker's frames (`RequestWorker`, `QcCacheProcess`) are unchanged.

**Verification (0.4.948.1):** the PDB and the disassembly of the built `qcachelab.sys` give
`QcDispatch` a frame of 304 bytes per pass: seven saved registers, `sub rsp,0xF0` (0xC70 on
0.4.947.1, 0xBE0 on 0.4.932.1) and the return address, instead of 3,248. The reply functions,
`EnsureDeviceGeometry`, `RamDirectControl` and `LogRemoval` are separate functions, none
inlined. On the stack that overflowed, the two passes now take 5,888 bytes less (computed
from these frames). Under Driver Verifier (flags `0x209bb` on the filter and the RAM disk
provider) `volumes` passed 6/6, `volume-detach` included: the new VHDX's cache held
64.1 MiB unwritten when the detach started, the System log showed only its removal with
nothing pending, and the file was intact after reattaching. `quick` and
`shared-block-writes` also passed.

**Verification gap:** no check covers stack depth through nested volume stacks; how much
stack remains on that path was not measured.

### Distribution builds leave out the lab controls

Found by review (stabilization R12). Every build of the volume filter, Release included,
contained the controls the verification runner uses to break things on purpose: injected
I/O and allocation faults (`QcLabFault` 1–14), an artificial delay before each drain write
(`QcLabDelay`), a gate that holds or fails a drain batch (`QcLabGate`), a 2 s hold of each
lower TRIM (TRIM mode bit 4), forced-unit-access ordering (#31, ordering mode 2), a reset of
the allocator's free order, special ranges that make an ordinary write count as a page-file
write, and the `DiagnosticMode` service value, whose bits turn the filter into a pure
pass-through, stop it mirroring `DO_POWER_PAGABLE`, skip paging classification or geometry
queries, or simulate setup failures. The RAM disk provider accepted an allocation-failure
simulation. Only administrators reach them (read/write access to a volume, the service's
registry key, or the RAM disk's administrator-only device), but the unsigned attestation CAB
for external signing was built from these same binaries. Some controls with lab names are
product settings: `QcLabFlushOrder` 0 and 1 is write ordering, which the app and saved
profiles select.

**Fix (the build after 0.4.932.1):**

- An explicit build variant, independent of Debug and Release: **Lab** (the default,
  unchanged) or **Distribution** (`build/Build.ps1 -Variant`, MSBuild `QueueCacheVariant`,
  `QCACHE_LAB_CONTROLS`). Each has its own output directories and records itself in both
  drivers' version resources; the lab package records it in `build-info.json` and the CAB in
  its manifest. Packaging, lab signing, the installer build and the CAB check reject an
  unspecified, wrong or mixed set ([variants](DEVELOPMENT.md#lab-and-distribution-builds)).
- A Distribution filter refuses the controls above with `STATUS_NOT_SUPPORTED` before it
  reads or changes the cache and never reads `DiagnosticMode`; its RAM disk refuses the
  allocation-failure simulation the same way. Their numbers stay reserved. Supported settings
  (write ordering 0 and 1, Fast and Strict, timing, caller path, policies, every RAM disk
  control), the A/B tuning switches whose every value is a correct algorithm, and all
  observation work the same in both variants.
- A Distribution filter sets state flag 8192; `qcache developer driver loaded` shows each
  module's variant. The `lab-*` commands and the verification runner report a refused hook as
  "Lab controls are not available in this Distribution build of the QueueCache driver"; a
  case that needs a hook fails with it and never passes. Clearing a hook (value 0) succeeds,
  so cleanup code works with both variants. A client from before R12 gets the refusal as
  ERROR_NOT_SUPPORTED, which its `lab-*` commands misreport as "No QueueCache filter answers
  on this device"; a new client takes every driver from before R12 (no flag) for Lab, as it is.
- CI builds both variants in Debug and Release. Only Release Distribution makes the
  submission CAB. The lab package, signing and lab installer stay Lab. Service names
  (`qcachelab`, `qcramdisk`), IOCTL codes and structure layouts are unchanged.

**R12a follow-up.** A global MSBuild override could label Lab code as Distribution.
Both projects now reject conflicting settings. Packaging checks the C++ capability
marker and version comment against the requested variant. Distribution also omits
the injection branches and private hook state previously left in both drivers.

The observation IOCTLs keep
`FILE_ANY_ACCESS`: any local user who can open a volume can read its cache state,
diagnostics, performance counters and layout map. Changing that changes the IOCTL codes, so
it is left to the maintainers ([open decisions](DEVELOPMENT.md#maintainer-decisions-before-a-production-release)). The RAM disk reports no capability flag for its
variant: every management version so far rejects an unknown capabilities flag (one missing
from the decoder once stopped the disk service at boot), so an older app or CLI could not use
a Distribution provider at all. Its refusal of the simulation, which no earlier provider
returns, tells the variant instead.

Host and script checks: the management tests check the control classification against
the driver's reserved numbers, the state flag, what a refused control
means (unavailable on a Distribution build, already done for a clear, an ordinary failure when
a Lab driver refuses for its own reason, and no extra state read otherwise) and the variant
in loaded-driver evidence; compile-time asserts in `writecache.h` pin the classification.
On Linux, `build/Test-BuildVariant.ps1` exercised both projects' validation with stub
VC imports and rejected contradictory settings, synthetic marker mismatches and invalid
package and CAB metadata. The 0.4.947.1 VM run below predates R12a.

On the VM with 0.4.947.1, installed from its lab package and installer:
`qcache developer driver loaded` shows `Lab` for both modules with the package's hashes, and
suites with hooks passed (`ordering-faults` and `policies/settings-rollback` in the focused
campaign, and the lab faults of R5 and R6).

Windows CI (Release) has built the Distribution drivers with warnings as errors since
0.4.943.1, recorded the variant in their version resources and passed
`Test-DriverCab.ps1` on the Distribution CAB.

**Verification gap:**

1. The Distribution binaries, inspected (map or disassembly): no delay, fault, gate or
   free-order handler and no `DiagnosticMode` registry read.
2. A Distribution build on a test machine. Only a production package installs one, from
   drivers Microsoft signed ([R13](#setup-checks-the-platform-and-has-a-production-trust-path));
   Stable packages now exist. Check that every refused control
   returns ERROR_NOT_SUPPORTED with the cache state unchanged, `qcache lab-fault` prints the
   Distribution message, supported settings and their readbacks work, clean install, upgrade
   and removal of both services, an ordinary suite without hooks passes, and an older client
   against the new drivers and the new client against older drivers behave as described above.

### Setup checks the platform and has a production trust path

Found by review (stabilization R13). Setup allowed `x64compatible` Windows, which includes
Arm64 Windows 11: it runs x64 programs, setup included, in emulation but cannot load x64
drivers, so setup would have registered a boot-start volume filter that cannot load. It
checked no Windows version or edition, although the driver catalogs are made for Windows 11
24H2 and 25H2 only and Windows Server 2016 and later loads only HLK-tested, dashboard-signed
drivers. Its only trust path required active test signing and the lab certificate, so a
Microsoft-signed build could not have been installed, and nothing turned the drivers
returned from signing into a package. The packages carried the license notices, but nothing
checked them (noted in R15).

**Change (the build after 0.4.932.1):**

- Setup requires native x64 Windows 11, version 24H2 (build 26100) or later, before it
  copies anything (`ArchitecturesAllowed=x64os`, `MinVersion=10.0.26100`; exit code 1 with a
  message). A production build also refuses Windows Server and `/TRUSTTESTCERTIFICATE`
  there. `Install-Driver.ps1` repeats the checks from Windows itself (`RtlGetVersion`,
  `IsWow64Process2`) before the update preflight and before anything it changes; its refusal
  is exit 41 (Setup 101) before registration. A lab build still installs on Windows
  Server, for testing only. This check does not apply to removal.
- Every package records its trust path in `build-info.json` (`signing`: `unsigned`, `lab` or
  `production`, with the matching variant); setup and the installer build take it from
  there and refuse anything else. The lab path is unchanged (test signing, the build's test
  certificate, `/TRUSTTESTCERTIFICATE`), and now also checks that both drivers record the Lab
  variant and the package version. The production path requires both drivers to record the
  Distribution variant and the submitted `driverVersion`, each SYS to carry an embedded signature, each SYS and
  CAT to be valid on this PC, issued for Windows hardware drivers and chained to Microsoft
  Root Certificate Authority 2010, and each CAT to list its SYS and INF; it does not need test
  signing, imports no certificate and changes no signed file.
- `build/Assemble-ProductionPackage.ps1` builds the production package and installer from
  the submission CAB, the drivers Partner Center returned and CI's Release package, in a
  clean checkout of the application commit. It verifies the returned SYS files against
  the submitted binaries, checks INF and PDB identity and runs setup's production
  checks. The application commit may be newer if it descends from the submission and
  the driver inputs are unchanged. The production record identifies both commits and
  versions, file hashes, signers and toolchain. A manual run on master with
  `signed_release` checked publishes Stable immediately. Pushes publish Beta or Alpha.
- `build/Test-PackageLayout.ps1` requires `LICENSE`, `THIRD_PARTY_NOTICES.md`, every file in
  `LICENSES/` and `docs/LICENSING_REVIEW.md`, byte for byte as the source tree has them, in
  every package. The [publisher procedure](DEVELOPMENT.md#production-packages-and-the-publisher-handoff)
  and the [supported platforms](DEVELOPMENT.md#supported-platforms) are in development.

Remaining decisions include observation IOCTL access, installer signing and
publisher verification ([open decisions](DEVELOPMENT.md#maintainer-decisions-before-a-production-release)).

**R13a.** Digest bytes in an arbitrary file could pass the old catalog check,
and a catalog signature could mask a bad embedded signature. Assembly and
setup now use Windows driver policy for each SYS and CAT signature and each
explicit SYS and INF membership. They check the verified signer's chain and
driver usages. The [packaging tests](TESTING.md#1-host-tests) cover synthetic
refusals.

On the VM, Windows 11 build 10.0.28000: the 0.4.947.1 lab installer, compiled by CI with the
new directives, installed with `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART
/TRUSTTESTCERTIFICATE` and exited 0. Its setup log names the platform ("Windows 10.0.28000,
native machine 0x8664, product type 1; lab package"), and both loaded drivers match the
package's hashes and record the Lab variant.

On Windows 11 build 28000, the R13a controller verified an existing
Microsoft-signed storage driver's embedded signature, its catalog, and both
the SYS and INF against that catalog. Checking a different driver against
the catalog failed. Requesting an embedded signature for the catalog-only
INF failed too. This exercised the Windows trust calls and signer data on a
fixture. The QueueCache production package still needs its own qualification.

The first returned QueueCache package (0.4.949.1, Partner Center attestation signing)
then passed the same setup checks on that VM with the 0.4.964.1 controller. Each
SYS and CAT was `Valid` on its own, and each SYS and INF as a member of its catalog,
eight checks in all. Every signer was Microsoft Windows Hardware Compatibility
Publisher, with the attestation usage `1.3.6.1.4.1.311.10.3.5.1`, chained to
Microsoft Root Certificate Authority 2010, and setup raised no refusal. So the
returned layout and signer match what the checks assume. This package is stage 1
code and was excluded from release.

**Verified in CI.** [Run 49877002000](https://github.com/devedse/QueueCache/actions/runs/49877002000)
checked the returned 0.4.968.1 driver set against the submission. Both SYS files
matched their original binaries apart from signing, with the expected PDBs, INFs
and Distribution markers. Windows accepted the signatures and catalog membership
without test signing. The production records for
[0.4.969.1](https://github.com/devedse/QueueCache/releases/tag/0.4.969.1) and
[0.4.972.1](https://github.com/devedse/QueueCache/releases/tag/0.4.972.1) both identify
the same driver commit `ce57462`. The latter was published by the [manual workflow](https://github.com/devedse/QueueCache/actions/runs/49883349616).
The Server runner checked package assembly. It did not load the drivers.

**Verification gap:**

1. Refusal before any change on Arm64 Windows 11, Windows 11 23H2 or older, and (production)
   Windows Server. Expect exit code 1 with no files or registration changes.
2. On a Windows 11 client with test signing off, Secure Boot and Memory Integrity on, check clean install,
   upgrade, failed upgrade, recovery, removal, and the loaded drivers' variant and hashes.

<a id="update-queuecache-asks-whether-to-include-beta-builds"></a>

### Update channels and installer verification

Found by review (stabilization R14). Every pushed branch publishes a test-signed
pre-release with the shared build counter, and **Update QueueCache** installed the highest
version among the newest 100 releases, pre-releases included: a test build from any
development branch replaced a regular master release as soon as its number was higher,
with no way to stay on regular releases. Only the first page was read, so a run of branch
builds could hide every regular release. It installed whatever was highest, even the
version already installed.

**Current behavior.** The Updates page defaults to Stable and checks only GitHub's latest
release for the production record. Beta includes Stable and master test builds.
Alpha also includes branch builds. Both test channels require Windows test signing
on and Secure Boot off. Both search the paged list and prefer Stable on a version
tie. Automatic checks at startup and hourly default to on and respect saved opt-outs.
Downloads and installation
always require user action. The script updaters and their unattended checks have
been retired. See [updater behavior](DEVELOPMENT.md#updates).

**Desktop verification.** Headless tests cover the automatic switch, eligibility,
request counts, channel selection, pagination, version ties, and rejection of
incorrect URLs, lengths and hashes. Cleanup of the previous scripts still needs a live
upgrade check.

**Windows 11 VM, Stable 0.4.1002.1 (23 December 2026).** With a hand-built production package
of 0.4.1000.1 installed and a 4 GiB Fast cache active on C:, the app offered the published
release. **Download and install** downloaded it, checked it and started setup. Setup verified the
Microsoft signatures, found the same drivers and asked for no restart. **Open QueueCache** on
the last page opened the new version, which reported that it is up to date. The cache on C: was
active, no download was left behind and no related errors were logged. Not tested: an update from
Stable 0.4.979.1, which has other drivers and needs a restart.

**Remaining release work.** Pin the release workflow's dependencies, reduce its permissions, sign
the installer and verify the expected publisher before the updater launches it
(rejecting unsigned, wrong-publisher and altered installers). The SHA-256 digest comes from
the same release, so it detects a damaged download but does not establish who published
it. Updaters installed before this change still pick the highest version, beta builds
included, until an update removes them.

**Historical two-channel checks.** For R14, `build/Test-Updater.ps1` ran on Linux in PowerShell 7.6 (each of 27 mutations of the
updater and its wrapper made it fail), and the real prompt, Cancel, `-Channel` and
non-interactive runs were checked there in a pseudo-terminal with the network blocked. On
the VM with branch build 0.4.947.1 installed, against the real release list:
`-Channel Stable` reported the installed build newer than the newest stable build,
0.4.932.1, downloaded nothing and exited 0; `-Channel IncludeBeta` reported the installed
build already the newest and exited 0.

**Historical R14a verification.** Mocked updater and setup outcome tests passed on Linux
with PowerShell 7.6.11. The earlier VM checks covered only R14 no-change outcomes.
On Windows PowerShell 5.1, the mock cases passed and the wrapper checked the
live list unattended. Stable kept 0.4.948.1 over 0.4.932.1 (exit 0). IncludeBeta
reported 0.4.953.1 and required an interactive session (exit 1). Neither check
downloaded the installer. Prompts, UAC, real downloads and reinstall through
the updater remain unverified. These checks predate the current three-channel
classification. The historical 0.4.932.1 release now counts as Beta.

## File-level TRIM on the test disk (R18)

On 0.4.954.1 under Driver Verifier, `flush-order` on the Q: test disk stopped
at the held-group TRIM check. The provider reported TRIM support. The queued
count stayed at two, sent advanced from one to two, pending fell from one
to zero, and failures rose from zero to one. No request was dropped. The
draining epoch advanced beyond the held group. This records a failed lower
completion. That driver did not retain the status code. The runner originally
reported that the request was never sent. It now distinguishes these failures
and reports both counter samples. The pass conditions are unchanged.

On the same build the lab VHDX volume W: passed 28/28 ordering checks,
including the shadow copy and TRIM checks. Both runs restored the test setup.

On 2026-12-16 both volumes reported TRIM support to Windows. With caching
disabled on 0.4.955.1 and Verifier off, `trim-file` issued a file-relative
TRIM of the middle 1 MiB of a new 3 MiB file. Q: returned Win32 326
(`ERROR_FILE_LEVEL_TRIM_NOT_SUPPORTED`), so the guard and rewrite checks were
skipped. W: accepted the request and both checks passed. The
[September detached comparison](history/RAM_FIRST_IMPLEMENTATION_TRACKER.md#authorized-detached-comparison-2026-09-19)
also recorded 326 with the filter absent from Q:.

Plan 236 first probes the actual 4 KiB file range with caching and ordering
disabled. A refusal stops the suite as incomplete before any ordering checks.
Use the lab NTFS VHDX for `flush-order`. The driver still queues ordered TRIM
the same way. Diagnostics V36 now retain the last failed lower completion
status, flags, range count and first range length. Unsent requests have no
lower completion and do not replace that record.

**Reproduction and fix verified on 0.4.958.1** (`4ad5a23`, 2026-12-16).
Both loaded Lab driver hashes matched the CI package. Driver Verifier
`0x209bb` covered both drivers. These were separate runs on the same boot.

- On Q: the earlier plan 234 runner reproduced the held-group failure. In
  the measured interval one request was sent and failed. A later one was
  still pending. After restoration the totals were two sent, one failed,
  none dropped and none pending. The V36 record from this boot identified
  the sole failure as one 4,096-byte range with flags 0 and
  [`STATUS_TRIM_READ_ZERO_NOT_SUPPORTED` (0xC0000472)](https://github.com/microsoft/win32metadata/blob/c10005dc7454743f0e66fc79ef6be7f511e36c4f/generation/WinSDK/RecompiledIdlHeaders/shared/ntstatus.h#L9679-L9686).
  This storage path cannot guarantee zero-filled reads after TRIM. The
  [request flags](https://github.com/microsoft/win32metadata/blob/c10005dc7454743f0e66fc79ef6be7f511e36c4f/generation/WinSDK/RecompiledIdlHeaders/shared/ntddstor.h#L3639-L3652)
  neither marked the range as free space nor waived that check. QueueCache
  preserves those flags.
- On Q: the packaged plan 236 runner stopped at the uncached 4 KiB probe
  with [Win32 326](https://learn.microsoft.com/en-us/windows/win32/debug/system-error-codes--0-499-).
  No ordering check ran. The run remained incomplete and the ordered TRIM
  counters were unchanged.
- On W: the same runner passed all 28 checks. The held-group TRIM returned
  while queued. The driver sent it after the earlier write. No lower TRIM failed
  or was dropped. The rewrite and untouched neighbor matched. This checks
  ordering and preserved bytes, without assuming the trimmed bytes read as
  zeros. All three runs restored the original cache settings.

## Verification record

Correctness checks and their evidence. Performance evidence is in [performance](PERFORMANCE.md).

<a id="standalone-verification-can-leave-a-broker-managed-cache-paused"></a>

### Standalone verification refuses broker-managed volumes

On 0.4.959.1 Lab, `quick` accepted an NTFS volume whose cache was owned by a
QueueCache-managed VHDX. Its file-integrity case passed, then restoration flushed
and disabled the cache. The settings API correctly refused to reapply a
configuration without the managed disk's owner ID. The run ended
`RESTORATION_FAILED`, with the cache paused and no dirty or in-flight bytes.
`verify-recover` encountered the same ownership check. An administrator can
manage the paused cache through the disk broker. In this disposable case the
broker stopped the clean image and removed its test definition. The same image
was then attached as an ordinary VHDX and `quick` passed with restoration.

**Fix (verified on 0.4.964.1):** preflight refuses a volume that a managed disk
owns, and names that disk. The check runs in the worker that captures the target,
which campaigns also use for their targets. It comes before the recovery snapshot and
before any cache change, so the run fails at preflight with nothing to restore. Use
an ordinary disposable volume for these suites. The managed suites create their own
managed disks.

On 0.4.964.1 Lab on the VM, `quick` on a new managed VHDX volume with a Strict cache
stopped at preflight. The error named the managed disk, the run recorded no recovery
snapshot and no restoration failure, and the cache kept the same instance and
generation, still enabled. `quick` on the ordinary Q: volume then completed 1/1 with
restoration.

### Correctness qualification

**VM, 0.4.994.1 and 0.4.995.1 Lab (2026-12-23).** Second full review. The driver source is
the same in both builds. With Driver Verifier `0x209bb` on both drivers and matching loaded
hashes, plan 242:

- On 0.4.994.1 `ram-disk`, `image-in-ram`, `vhdx-backed`, `ram-read-async-lifecycle`,
  `flush-order`, `trim-cache`, `volumes` (6/6), `partial-read-accounting`,
  `paging-coherence`, `policies`, `pressure` and `ordering-faults` passed. This includes the
  new checks for page-ins after a failed drain and for the first flush after enabling.
- `managed-cli` failed on 0.4.994.1: Windows wrote to the RAM disk between the command's look
  at the disk and its request, so `disk stop --discard` was refused, as intended, for another
  reason than the test expected. The test now repeats exactly that refusal, and passed on
  0.4.995.1.
- `stress-races` could not run on 0.4.994.1, because the VM had too little free RAM. It passed
  on 0.4.995.1.
- With the RAM disk adapter disabled in Windows, setup of 0.4.994.1 still refused the update
  (exit 7): the service depends on the driver, so it was loaded although the device was
  disabled. Setup of 0.4.995.1 replaced the adapter, which was healthy after the restart.
- `chkdsk /r` on a RAM disk completed without bad sectors. There is no control run on an older
  build. Windows refuses a full format of a RAM disk.
- A saved cache came back on W: after Windows had given that volume the letter G:.

On 0.4.995.1, without Driver Verifier:

- An unforced restart while a SYSTEM task kept a file open without sharing on an image-in-RAM
  disk saved the image in 5 s. The file that had been only in RAM was intact.
- Answering No to the uninstaller left the service, both drivers' registration, the running
  cache and the saved settings as they were.

On Beta 0.4.997.1, which has the same driver source, `release-performance` completed and restored
11/11 phases and 106/106 cases with Verifier off, without new errors in the Windows log or crash
dumps. [Measurements](PERFORMANCE.md#second-review-speed).

Not tested with a power cut on Windows: the first flush after enabling. Not exercised on
Windows: setup's folder protection in a real installation outside Program Files (a Windows
test in CI covers the folder rules).

**Setup's driver check without internet (2026-12-23).** On the VM with the drivers Microsoft
signed for 0.4.968.1, with name resolution cut off and Windows' revocation list aged or removed:

| PC | Before | Now |
|---|---|---|
| Offline, list of the same day | Accepted | Not measured |
| Offline, list 3, 6, 8, 12, 20 or 90 days old | Refused | Not measured; same path as the next row |
| Never online | Refused | All 8 checks accepted in 1 s, 25 s on a network that never answers |
| Certificate updates off by policy, revocation list unreachable | Refused | Accepted, 2 s per check, 10 s on a network that never answers |
| Offline, changed SYS or test-signed SYS | Not measured | Refused (`0x80096010`, `0x800B0109`) |

Online, revocation was checked for all 8. Not tested: a certificate that Microsoft really
withdrew; host tests cover that decision.

**Stable package with the signed 0.4.998.1 drivers (2026-12-23).** Assembled by hand on the VM
from the applications of 0.4.1000.1 (`280a729`) with `Build-SignedRelease.ps1`; not published.

- Without internet and without Windows' revocation list, setup updated 0.4.997.1 Lab with exit
  0 in 27 s. Its log says that revocation could not be checked.
- After a restart with test signing off, still offline, Windows had loaded both signed files
  (matching SHA-256), the RAM disk adapter was healthy and the 4 GiB Fast cache on C: was
  active again. No related errors or Code Integrity events were logged.
- On a RAM disk and on Q: with a Fast cache, 8 files of 12 MiB each read back identical.

The driver code is identical to 0.4.997.1, on which the suites and `release-performance` ran.

**VM, 0.4.986.1 and 0.4.988.1 Lab (2026-12-22).** The driver source is the same in both
builds. On 0.4.986.1, with Driver Verifier `0x209bb` on both drivers and matching loaded
hashes, `ram-disk`, `image-in-ram`, `vhdx-backed`, `managed-cli`,
`ram-read-async-lifecycle`, `flush-order`, `trim-cache` and `volumes` (6/6) passed. The
focused campaign with `stress-races` passed 6/6 phases with restoration. This round also
found the last two problems fixed in 0.4.988.1: the service that stayed stopped after a
failed setup, and the failed disk image start that stayed attached.

On 0.4.988.1, without Driver Verifier:

- Setup with a damaged staged driver file held open failed with exit code 101 and left the
  service running and the registration unchanged. With the file released, setup replaced
  it and finished.
- `vhdx-backed` (plan 241) passed, including the start refused for lack of RAM.
- A disk image kept write ordering on in the driver after a budget-only `disk cache` and
  after a stop and start.
- An unforced restart with the app's window open and 203 MiB of a disk image's writes only
  in RAM kept every byte, as on 0.4.984.1 ([how it works](MANAGED_DISKS.md#saving-at-shutdown)).

Not exercised on Windows: the shadow copy race itself, and a failing volume list in the
app (covered by a desktop test).

**VM, 0.4.962.1 Lab (2026-12-16).** Plan 237 `device-power` completed 1/1 (healthy and
failed-drain-outstanding-write) with Driver Verifier `0x209bb` on the staged filter and
`qcpowerlab.sys`, loaded hashes matching the package. Restoration removed the device,
its staged package and its service. Details under
[the R3 entry](#a-failed-drain-no-longer-fails-a-device-power-request). The VM was then
left on 0.4.962.1 with Verifier off.

**Physical PC, 0.4.959.1 Lab (2026-12-16).** Windows 11 build 26300.9974 on a
disposable network boot with Driver Verifier off. Both loaded driver hashes
matched the package. On an ordinary scratch NTFS VHDX, plan 236 completed
`quick` 1/1 and `shared-block-writes` 4/4 with settings restored. Fast, Strict,
and ordered Fast preserved exact bytes through the cache and after draining.
The Deferred Fast case admitted 262,656 bytes without a lower I/O attempt
during admission.

**Stabilization review R2–R14, 0.4.947.1 and 0.4.948.1 (2026-12-15/16):** 0.4.947.1
(`786d7bf`) carries the reviewed fixes; 0.4.948.1 (`b399e74`) adds the corrections for the
two failures found on 0.4.947.1 (`8a05782`, `b399e74`). Windows 11 build 10.0.28000, Driver Verifier
flags `0x209bb` on the filter and `qcramdisk.sys` unless noted. The 0.4.947.1 lab installer
ran unattended and exited 0; `qcache developer driver loaded` matched both drivers to the
package's hashes and showed the Lab variant. Details are in each fix's section above.

| Check | 0.4.947.1 | 0.4.948.1 |
|---|---|---|
| `quick` | 1/1 PASS | 1/1 PASS |
| `shared-block-writes` on Q: (R2) | 3/3 PASS | 3/3 PASS |
| Focused campaign with `stress-races` on W: | 6/6 phases, 99 checks PASS, restored | Not repeated |
| `flush-order` | 28/28 PASS | Not repeated |
| `system-paging-recognition` on guarded C: (R11, plan 230) | PASS | Not repeated |
| `app-write-profile` on Q: (R11, Verifier off) | PASS: 90% threshold met in aggregate, first settlement timed out | Not repeated |
| `ram-reset` (R4) | Bugcheck 0xC4 at the first bus reset | 5/5 PASS |
| `volumes` | Bugcheck 0x7F (kernel stack overflow) in `volume-detach` | 6/6 PASS |
| Thread count (R5, Verifier off) | One per volume, 24 more per cache, no growth over 10 cycles | Not repeated |
| Failed settings changes (R6) | Changed and restored outcomes match the driver | Not repeated |
| Boot-start settings (R9, from a snapshot) | Selector deleted and `DiagnosticMode` 32 as expected | Not repeated |
| Updater (R14) | `-Channel Stable` and `-Channel IncludeBeta` changed nothing, exit 0 | Not repeated |

The focused campaign's phases: partial reads 22, paging 9, policies 42 (settings rollback
with lab faults 6 and 7 reporting restored), pressure 13, `stress-races` 5 and ordering
faults 8. The two bugchecks and their fixes: [the RAM disk's bus reset](#a-storport-bus-reset-completes-the-ram-disks-queued-writes)
ran at PASSIVE_LEVEL, and [the filter's dispatch frame](#the-filter-no-longer-reserves-its-management-replies-on-every-requests-stack)
overflowed a nested VHDX stack. Each crash left files written in its last seconds filled
with zeros, and `verify-recover` refused both crashed runs.
Not covered: device power requests (R3; the VM offers neither S3 nor S4), Setup's failure
exits (R8), the race R2b guards (no lab hold), the other R9 settings, a Distribution build
(R12), the production path and the platform refusals (R13), the updater's interactive
prompt on Windows (R14), and sleep and hibernation (R10, deferred).

Follow-up review of those builds identified four additional failure paths. They
include stale data after Retry and plain Enable (R6a), delayed disk submissions at
power-down (R3a), an executing RAM disk write surviving reset (R4a), and setup
reporting a restored boot registration without verifying it (R8a). The original
tests did not reproduce their consequences.

**Issue #32, copies and shadow copies with a backlog (2026-11-01):** plans 221–225
on 0.4.919.1 to 0.4.923.1. Plan 221 refuses copy offload on an enabled cache and plan
223 lets a shadow copy's preparation wait off the request worker with ordering on.
Under Verifier `0x209bb` the targeted campaign completed and restored 6/6 phases on
0.4.920.1 (121/121 checks) and on 0.4.922.1 (28/28 ordering checks and the retained
phases), including a real shadow copy created 4.1 s after its request with 40 save
points still unwritten, every one of them in the shadow image, while a later write
and read finished at once. The first run on 0.4.921.1 stopped because the new check
overwrote a block that a later check expected (plan 224 moved it; the failure was in
the test, not the driver). With Verifier off and ordering on, a shadow copy and
`chkdsk /scan` after a 3-minute flushed-file burst succeeded after 396 and 413 s with
C: still serving writes (longest pause 2.5 and 3.1 s); on 0.4.920.1 both had failed
after about 6 minutes with C: held. Plan 225 lets the cost and sustained suites
finish an ordered case once the checkpoint has passed its save point, as plan 217
made it. `release-performance` on 0.4.923.1 completed and restored 11/11 phases and
106/106 cases, with 94/94 retained checks; `verify-completion` accepted it. Loaded
hashes were checked, every evidence export was independently hash-verified, and the
original settings, apps and services were restored. The seven power-cut kinds were
not repeated: plans 221–225 change copy offload, snapshot preparation and the runner,
not the order in which writes reach the disk.

**Issue #32, page-file fixes and their qualification (2026-10-31/11-01):** plans
219/220 on 0.4.917.1. Under Verifier `0x209bb` the targeted campaign completed and
restored 6/6 phases with all 94 retained checks and 26/26 ordering checks, including
page-file preparation passing a held group, a new-range page-file write leaving other
requests moving (0.002 s) and overlaps removing only the touched safe range; the
bounded C: pressure check passed (128 files exact, heartbeat 0.228 s). With ordering on
and a fresh snapshot, the page-file growth cut (made for the first time) and the
page-file cut passed: `chkdsk /scan` 0, no NTFS warning or error, guard exact, all
2,000 growth markers intact, recent files only missing or zero-filled. With Verifier
off the cost window R11 passed and `release-performance` completed and restored 11/11
phases, 106/106 cases and 94 retained checks; `verify-completion` accepted it. Loaded
hashes were checked; every evidence export was independently hash-verified. The
snapshot was deleted (no failure), and original settings, apps and services were
restored.

**Issue #32, C: power cuts and final regression (2026-10-31):** under Verifier
`0x209bb` with ordering on, six of the seven planned C: VM-reset cuts passed: burst,
write-through, early churn, late churn and explicit checkpoint on 0.4.910.1, and
page-file writes under memory pressure on 0.4.912.1. After every reset the VM reached the desktop,
`chkdsk /scan` returned 0, no NTFS warning or error was logged and the untouched
guard files matched exactly; recent files were only missing or zero-filled. The
page-file growth cut was not made in five attempts (no reset). The ordering-off
early-churn control on 0.4.912.1 damaged NTFS (151 problems queued for offline
repair, a Spot Fix error, a dirty volume, other files' data in recent files); its
series stopped, and the VM was rolled back with the owner's approval, after which
the scan was clean and the guard exact. With Verifier off, `release-performance`
on 0.4.912.1 completed and restored all 11 phases, 106 cases and 94 retained
checks; `verify-completion` accepted it. A first attempt wrote its own results to
the measured Q: volume and stopped in the recall phase; it is kept separate. Loaded
hashes were checked for each build, and every evidence export was independently
hash-verified. The scope decision is open in #32.

**Issue #32, bounded C: ordering (2026-10-29):** native/controller 0.4.897.1,
clean source `52d4af2`, passed all 22 targeted ordering checks under Verifier
`0x209bb`; completion validation accepted the experiment. Guarded C: pressure
case `system-paging-ordering-v210` completed/restored with all 128 latest-byte
files exact, 886 page-file bypasses, zero safe overlaps or errors and a
0.484 s maximum heartbeat gap. All 627 monotonic observations covered the
worker interval. Ordered recognition also completed with zero reference
misses, 217 program files exact and ten normal child processes. Actual loaded
native/controller hashes and finalized raw records were checked; evidence
exports were independently hash-verified. The earlier unbounded pressure run
remains incomplete, with its growth/backlog pause unresolved. No C: reset or
final release campaign is credited.

**Issue #13, current ordering and final regression (2026-10-28):** native
0.4.882.1 passed 14/14 targeted checks under Verifier `0x209bb`, six ordering-on
NTFS data-volume reset scenarios and an extra middle-drain repeat. The
ordering-off early-churn control damaged NTFS; later controls stopped. Every
completed cut retained the durable guard's exact bytes and file lengths.
After failed-image preservation and approved snapshot recovery, plan-206
`release-performance` campaign
`20261028-152119-c71f832ab68c4eca94fdc350401519bb` completed/restored all 11 phases,
106 cases and 94 retained checks with Verifier off. All six sustained file
oracles passed after cache release. `verify-completion`, exact loaded-module
hashes, raw score/sample audits and the final state were checked. Q:'s original
profile, the original stopped R: definition and apps/services were restored;
the healthy lab image detached normally. The failed post-scan image and recovery
snapshot were deleted after review. [Result, hashes and limits](PERFORMANCE.md#release-206).

**Issue #28, plan 182, populated images (2026-10-25):**
`QueueCache-Verify-20261025-000011-ed9d80275808461ab30bfab008f8d87b`
completed all nine checks on direct NTFS Q: with its cache paused. Controller
0.4.842.1 used the unchanged 0.4.840.1 save backend, loaded filter 0.4.839.1 and
RAM provider 0.4.840.1; actual hashes were checked against signed packages.
Both 1 GiB fixtures included 512 MiB of existing nonzero data, whose SHA-256 was
retained and matched after committed reload. Each small-change reuse wrote 9 MiB
plus 8192 header bytes and read the full logical image, with protected current,
original and user-export hashes unchanged. Sparse-growth and invalid-map fallbacks
passed. Worker 258.8 s; restoration completed, fixtures removed and the original
Q: cache resumed. Verifier off; timing findings are in
[performance](PERFORMANCE.md#checkpoint-reuse-28). Exact archive SHA-256:
`A217DAC0D691D888A2640208FA1B64817B393AA4B549CE1415019F9E6C785D84`.

**Issue #28, plan 180, final save backend 0.4.840.1 (2026-10-24):**
`QueueCache-Campaign-20261024-193633-267d9c1dcbe24a84b402ceb342e73c73`
passed all nine checks, restoration RESTORED, terminal event validated. This adds
committed-export protection to the seven checks below: an export with an
automatic-looking name remains byte-identical after pointer rotation and two
later automatic saves. Both 128 MiB fixtures wrote 11 MiB of reuse payload plus
8192 header bytes and read back the entire logical image. The loaded filter was
0.4.839.1 and RAM provider 0.4.840.1, with hashes matched to their signed packages;
the filter source was unchanged. Verifier was off. Campaign 48 s, worker 39.1 s.
Exact archive SHA-256:
`E773923E5111AB01974CD067B7F6BFD78C39BF335023594B7466FF89766EB8ED`.
The plan-181 1 GiB follow-up also passed all nine checks; its mostly empty fixtures
and times are recorded separately in [performance](PERFORMANCE.md#checkpoint-reuse-28).
Host tests cover interrupted candidate writes and recovery metadata, invalid
layouts and hints; a live VM crash during checkpoint commit has not been run.

**Issue #28, plan 179, 0.4.839.1 (2026-10-24):**
`QueueCache-Campaign-20261024-192341-fc96567ee45c40d18d5530321d8866d7`
completed all seven changed-region checkpoint checks on NTFS W:, restoration
RESTORED, terminal event validated. Both loaded hashes matched the signed package;
Q:'s backing cache was paused. The two owned 128 MiB fixtures were dynamic/512-byte
and fixed/4096-byte sector images. Each reuse wrote 11 MiB of logical payload and
8192 VHDX header bytes, then read the entire 128 MiB through Windows for verification.
The protected current and original containers retained their hashes. Dynamic growth
requiring allocation selected a new complete candidate before mutation, as did
corrupt fingerprints; committed reloads preserved payload and untouched guard bytes.
Campaign 37.9 s, worker 29.4 s. This run was shortly after restart: its times are
correctness evidence, not a performance verdict. Exact archive SHA-256:
`38D71E535667A5BFF06B3E6165EDE15A28A3C04B15841CACC1CD512AE0051AC8`.

The existing `image-in-ram` regression on 0.4.837.1 passed all 28 subchecks under
Verifier `0x209bb` in 108 s, restoring its state. It covered save/export, open-file
vetoes, destination collisions, source-unavailable RAM runtime and committed reload
for both sector sizes with Direct/Standard variants. Plan 178's first reuse probe
was INCOMPLETE: Windows left dynamic zero regions unallocated, so it safely used
a full save instead of the required reuse. That evidence remains separate. Plan
180 adds explicit automatic-checkpoint provenance: user-chosen committed exports
and older records without the marker cannot be consumed, even with a generated-looking
filename. General retention, background saving and a crash during commit remain
separate work.

**Issues #13/#31 forced-write lab variant and checkpoint metadata (2026-10-26):**
on native 0.4.875.1 (`88331c0`; loaded filter
`73281443FE5D00E5A0536D6F55C7CDFE3E34F012F364233D3E357196D049B4E0`, RAM driver
`06723ACB5DC9E2B7BC1F5FD04217951903A3B4068D2038A6F345D417327030F5`),
with the plan-201 controller from `e35eefc`, mode 1 passed 14/14 on the lab W:
VHDX and the new lab mode 2 passed 11/11 on a temporary 16 GiB virtual SCSI disk
T:, under Verifier `0x209bb`. Both restored. Mode 2 forces every write in an
eligible small sealed group to the lower device before advancing without a
separate flush; the disk must report write-through support. The T: suite omits
file-level TRIM, which this VM's virtual SCSI disk refused, and the per-cache
setting check. This is no power-cut or broader storage qualification.

The first three-arm cost run
`QueueCache-Verify-20261026-175505-1bf4e36e3fb44506b83945aa3787e8c6`
stopped at its final mode-1 checkpoint: Windows' System process admitted 56 KiB
of metadata during the long drain, then 4 KiB in each of two rapid retries.
The cache stayed healthy and restoration succeeded. Its 26 measurements remain
an incomplete matrix. Plan 203 flushes the filesystem before each of the same
three permitted cache flushes; previously only the first attempt did that.
Host contracts cover retry order, the unchanged cap, retained failure evidence
and immediate fault refusal. The ordering performance cases have new IDs;
the completed plan-203 cost and sustained runs each collected all 27 inner cases,
passed their prescribed post-release byte checks with no driver errors and
restored successfully. Their evidence and the incomplete attempts were archived;
all 966 files were independently hash-verified before the temporary disk was
detached and its backing volume deleted. Final guest and Proxmox checks confirmed
its absence, the original disks and cache settings, stopped managed RAM disk,
restored applications and matching tested driver hashes. This does not add TRIM
or power-cut coverage. Results and evidence identities are in
[performance](PERFORMANCE.md#fast-ordering-31-fua-sustained).

**Issue #13 per-cache write-ordering setting, plans 198/199 (2026-10-26):**
write ordering became an advanced per-cache setting (app, `qcache policy apply
--write-ordering`, saved profiles), with no driver change. On 0.4.871.1 (`6b78d8a`)
under Driver Verifier `0x209bb`, `flush-order` passed 14/14, including the new
`flush-order/per-cache-setting` (apply with ordering, pause/resume, Strict with
ordering refused unchanged, a configuration without a choice keeps it, off clears
it). A CLI check refused ordering on C: with nothing changed, refused Strict with
ordering, and turned it on for W:, but `qcache policy remove W:` left the driver's
mode on for a volume without a cache. 0.4.872.1 (`0afffea`; loaded filter
`A8C18E0A717787C45C88ECEDCCE9B30679572B476958228B53E3168699ACEC4E`, RAM driver
`0D142C8F371B16DA8832AF0F99F983DE8185688F1D5E40A7E02A4C039E3E5581`) turns ordering
off when a cache is removed; under Verifier
`QueueCache-Campaign-20261026-154902-951a86e3365b4019824e24f97d38711c` passed 14/14
with that extra step, restored and passed `verify-completion`, and the same CLI
check ended with mode 0 after removal. Saved-profile restore at startup was not
exercised on the VM; host tests cover the profile's JSON and Apply's rollback.

**Issue #13 group-flush race fix, plan 197 (2026-10-26):** the first
`flush-order-sustained` run on 0.4.865.1
(`QueueCache-Campaign-20261026-122516-3327e5c4920a4f229e9a23819720b6bf`) stopped
after three of twelve cases when the diagnostics decoder rejected a draining group
past the open group. Telemetry showed the cause: right after the tar case deleted
its 16,000-file source tree, ordering was selected on the disabled cache, a TRIM
sealed a group, drainer zero began its lower flush with the cache lock dropped,
and the following cache release reset both group counters underneath it.
Restoration succeeded. Release 0.4.868.1 (`be1ad24`; loaded filter
`94044F378A60F96E5178393CC362C05F001D6542FE9C4EA85585034A36FE9BE7`, RAM driver
`97BD8FFB0E650FBD97B02BCB537F188F5BA96544CBD93E0C9206CD4379BB5D92`) makes release
wait for the group flush and bounds the frontier by the open group. Under Driver
Verifier `0x209bb`, `QueueCache-Campaign-20261026-130618-1873a3d813454f61b4b59ee95eb778a8`
passed all 13 ordering checks in 26 s. A second attempt stopped before any case
because run 1's retained 1.3 GiB payload left 5.89 GiB free (6 GiB required); that
payload was recorded with its SHA-256 and removed. The complete rerun then passed
all twelve cases with Verifier off
([result](PERFORMANCE.md#fast-ordering-13-sustained)). **Gap:** no lab hook holds a
group flush, so the race is not forced deterministically.

**Issue #13 single ordering mode, plan 196 (2026-10-26):** published release
0.4.865.1 (`f9ce425`), with modes 1 and 2 removed, was installed and its loaded
filter `BFC1994800A773C703963D178FC5E22D693B0154E2A9D33DDCF5B27B781C8902` and RAM
driver `CD7128DDDF63EA9B0737C3184C1FC7486C2ED9011B01FF0025DF74123B443235` hashes
checked. Under Driver Verifier `0x209bb` on both drivers,
`QueueCache-Campaign-20261026-113739-c2f4c4d8c6af4a939a8c2b0076af5e19` ran all
**13 ordering checks** with ordering on; the campaign completed in 26 s,
restored and passed `verify-completion`. The isolated write-through sealed exactly
one group. This is targeted correctness evidence for the single mode, not crash
or power-loss qualification.

**Issue #13 lab mode 3, plan 195 (2026-10-26):** published release 0.4.862.1
(`b6ec0e1`) was installed and its loaded filter
`1A19AFBD7FF2399A8E30504D5E7CE2EEF6EEF8A05A2637C08D7E11282660CAF3` and RAM driver
`9DE0E2ABD088A7B86BF02A5E29FBFC4A8860F2EED88E841B7D62A312F5D821E7` hashes
checked. Under Driver Verifier `0x209bb` on both drivers,
`QueueCache-Campaign-20261026-030922-25102e15f9a14d688c852a62482b2ec2` ran all
**39 ordering checks**, thirteen for each of modes 1, 2 and 3, in 34 s; the
campaign completed, restored and passed `verify-completion`. Mode 3 passed the
same held-predecessor, failed-flush/retry, write-through, TRIM, capacity,
mode-change, disable/reapply and direct-write fallback checks as modes 1 and 2.
The first attempt
(`QueueCache-Campaign-20261026-030530-542dbcfbeb6c443dbb0f77bcd7af1e28`) ran all
three modes, but the scenario's own completeness check still expected two modes
(26 checks) and rejected the result; `b410142` derives the count from the mode
list, with a host test, and the passing run used a controller published from it.
The driver was unchanged between the attempts. This is targeted correctness
evidence for mode 3, not crash or power-loss qualification.

**Issue #13 mode-2 follow-up, plans 191/192 (2026-10-25):** the loaded native
pair remained 0.4.851.1, with the same signed-package hashes recorded in
[the cost comparison](PERFORMANCE.md#fast-ordering-13-write-through). Published
controller 0.4.856.1 (`52ff318`) ran all **26 ordering checks**, thirteen per mode,
in 20.3 s; the complete campaign took 25.7 s and restored successfully. The new
checks exercised an oversized 2 MiB direct write over a sealed predecessor in a
1 MiB cache, and a deliberately unmappable paging write falling back to the
ordered direct path. Both modes preserved the latest bytes and an untouched
neighbor after cache release; the map fallback stayed healthy. The first
plan-191 attempt stopped at a fixture handle-sharing violation. Plan 192 fixes
that sharing and adds a real Windows host regression; it does not change the
driver. These 26 checks ran with Verifier **off**; the earlier 22 checks under
Verifier remain separate evidence.

The three cuts used the official durability writer, a fresh owned directory per
cut, Fast/Deferred with a 1 GiB budget, 1 s dirty age, 1024 KiB × 4 drains and an
intentional 100 ms drain delay. Q:'s backing cache was paused. Each oracle recorded
mode 2 and at least 256 observed write-through requests (258, 258 and 257).
The first writer used controller 0.4.855.1; subsequent writers and independent
guard checks used 0.4.856.1, with unchanged native code. These are correctness
observations, not speed measurements.

Each large file contains 65,536 checked 4 KiB chunks. An application flush in
Fast mode only seals an ordering group; the first column below is not a completed
QueueCache durability checkpoint.

| Cut | Dirty / in-flight bytes at witness | Application-flushed file: new / old / other / missing chunks | Write-through file: new / old / other / missing chunks | New small files intact / damaged / missing | NTFS scan |
|---|---:|---:|---:|---:|---|
| Pending burst | 519,680,000 / 4,194,304 | 14,848 / 50,688 / 0 / 0 | 0 / 65,536 / 0 / 0 | 0 / 0 / 10,000 | Exit 0, no problems |
| Advancing partial-drain boundary | 316,805,120 / 1,048,576 | 65,536 / 0 / 0 / 0 | 1,024 / 64,512 / 0 / 0 | 0 / 0 / 10,000 | Exit 0, no problems |
| Completed filesystem + QueueCache checkpoint | 0 / 0 | 65,536 / 0 / 0 / 0 | 65,536 / 0 / 0 / 0 | 10,000 / 0 / 0 | Exit 0, no problems |

The independently prepared, untouched durable guard (two 256 MiB files and 10,000
small files) matched exactly after **every** cut, with clean scans. The boundary
observer saw completed group flushes advance from 44 to 47 while data remained
pending. Reset requests followed the final healthy witnesses by 0.81, 0.53 and
0.40 s. The first two witnesses retained exactly two and four lifetime errors
from the explicitly owned ordering-suite fault checks; LastError was zero and no
additional error was accepted. The third witness had zero errors. No offline
repair or snapshot rollback was used. A VM reset does not test loss of power to
the physical storage, nor prove atomicity of a pending file update.

Writer / post-cut verification IDs, respectively:
`20261025-155934-25aca6727695430e8190104a568099cd` /
`20261025-161604-6fe105984ef1438a880f522cccde88c6`;
`20261025-161822-e03fedb6a2964fa8bc1ceaf8d8ade3cc` /
`20261025-162052-edc39f0554914c32bfafd30c34955940`;
`20261025-162157-186435c5776040b8ae38f0c611ba9993` /
`20261025-162500-ab49224200af4a739049d72e643347da`.
The 26-check campaign was
`QueueCache-Campaign-20261025-161709-0f0e836b85724fe2826e1e0a37fad255`.
UTC-aligned backend observations covered all writer, verification and cut
intervals at the documented cadences: no backup, scrub, recovery/backfill or new
health warning was observed, and serving-pool free space stayed above 256.047 GB.
Shared guest traffic continued; unavailable/reset guest counters remained unknown.
Both ordering modes stay default off; #13 remains open for its broader scope.

The safety evidence archive contains 22,018 files, including the recovered
payloads and failed fixture attempt; SHA-256
`51CB85054D775C59B74D05E28842E50991A04A2F12A3B85C78C01A88B08B1B41`.
Every archive entry was independently hash-verified after export. Only then were
20,012 owned fixture files in five W: directories removed, restoring 8.512 GB
free on W: and leaving 183.514 GB free on Q:. The temporary snapshot was deleted
without rollback before performance testing.

**Issue #13 follow-up, plans 186/187 (2026-10-25):** native 0.4.847.1
included the late usage-registration guard; both loaded hashes matched its signed
package. Controller 0.4.848.1 ran the nine-check suite and the two volatile cuts;
controller 0.4.849.1 ran the completed explicit-checkpoint cut. Native source was
unchanged between these packages. Verifier `0x209bb` targeted both drivers, Q:'s
backing cache was paused, and W: was the disposable non-OS NTFS lab volume.

All nine checks passed in 8.5 s, about 18 s for the complete campaign, with
restoration RESTORED and its terminal event validated:
`QueueCache-Campaign-20261025-051540-3863f11229624760a86c7e19feb79046`.
In addition to the six original checks, retained versions forced capacity waits
in an 8 MiB allocation; live mode changes returned ERROR_BUSY without changing
state; and disable/release/reapply preserved the newest bytes and untouched
neighbor. The RAM-first admission windows still added zero lower-I/O attempts.
The one deliberate lower-flush fault was explicitly retried by its own check.

| Cut | Dirty / in-flight bytes at witness | Result after normal NTFS recovery |
|---|---:|---|
| Burst, Fast Deferred 10 s, 2 GiB, 1024 KiB × 4 | 564,465,664 / 0; 537,063,424 already drained | Both changed 256 MiB files reverted completely to generation 1; all 10,000 new small files missing. Scan exit 0. |
| Partial drain after another group flush, 512 MiB, 128 KiB × 2, controlled 40 ms drain delay | 54,738,944 / 262,144; 175,497,216 already drained | All 1,000 kept base files and all 3,500 kept churn files at least 20 s old intact. Of 1,751 aged 10–20 s, 1,324 intact, 237 zero-filled, 190 missing; all 1,874 newest files missing. Some deletions rolled back. No foreign-content or unreadable files; scan exit 0. |
| Completed filesystem + QueueCache checkpoint, Fast Deferred 10 s, 2 GiB | 0 / 0 | Both 256 MiB files entirely generation 2 and all 10,000 small files exact; scan exit 0. |

The independent, untouched guard (two 256 MiB files plus 10,000 small files,
prepared uncached with a completed explicit checkpoint) was exact after **each**
cut, with a clean scan. The boundary observer saw completed group flushes advance
while later data remained pending. Reset was requested approximately 0.48, 1.04
and 0.84 s after the respective healthy witnesses; these are observed cut windows,
not a claim to interrupt one exact kernel instruction. The final witness retained
exactly the one lifetime error deliberately injected by the completed nine-check
suite; LastError was zero and no additional error was accepted. No offline repair
or snapshot rollback was used.

Writer/oracle run IDs, respectively:
`20261025-050204-688c6c258a864d0dbcae4bf3c7d4f11e` /
`20261025-050415-1af7720576594cc185d8b95c811a8f97`;
`20261025-050604-8ff2e4d4caad4a939f4abf9eb278600d` /
`20261025-050900-7957c27970164ca8a6b82da576666db7`;
`20261025-052318-a4d4ddd8257043e7b1e87e0cf91a7e74` /
`20261025-052538-d21416ca27ae47ba9a3c3873a2d1490c`.

Two preparations were not cuts: plan 185's new durability directory was removed
by general cleanup (fixed in plan 186), and plan 186's checkpoint check stopped
with 8 KiB newly dirty and no driver error. Plan 187 records admission immediately
around Flush and permits at most three calls only if accepted writes advanced.
The successful checkpoint used two: the first observed a new 4 KiB admission;
the second drained the later tail, with no error increase. Existing pending work
without new admission, errors and identity changes still fail. All incomplete
attempts and their raw evidence remain separate.

UTC-aligned Ceph observations covered these runs without gaps beyond their 5 s
traffic / 15 s pool-and-task cadences. No backup, scrub, recovery or new health
warning overlapped them; ordinary other-guest I/O remained present. Minimum pool
free space across the cut intervals was 261.2 GB. The intentionally offline pools
were separate from the VM's pool. The same-build plan-187 short cost screen
completed all 12 cases but measured 4.9–5.0× total durable time for 256 flush-heavy
files. Sequential pairs disagreed, and metadata I/O left the resident read timing
control unqualified ([measurements and limits](PERFORMANCE.md#fast-ordering-13-cost)).
This bounded evidence supports keeping the prototype default off; it does not
close #13 or qualify system/special-file paths. Actual late usage registration
under mode 1 was not exercised live; compile-time contracts cover that guard.
Direct/oversized bypasses, special-file growth and storage-wide power loss still
need their own qualification if the supported scope expands.

The complete guest evidence archive contains 690 hash-verified files, including
all incomplete preparations and raw scans: `QC13Followup-20261025-evidence.zip`,
SHA-256 `822A4BFE58B52EA479254F595961B07E73BEC81DCDEDC9C7F4A62B4B3E115B63`.
The temporary snapshot was deleted without rollback; installed 0.4.849.1, ordering
off, Verifier off, the original Q: profile and applications were restored. After
export, five run-owned W: workload directories were removed. Free space at cleanup
was C: 55.24 GiB, Q: 170.91 GiB, V: 7.97 GiB and W: 7.93 GiB. The original stopped
1 GiB R: definition was preserved. The separately transferred cleanup receipt has
SHA-256 `7472143A1303746783B5F5449987CCC8356D6E0C1881CF62B2996B5EF925E432`.

**Issue #13 experimental ordering, plan 176 (2026-10-24):** controller 0.4.835.1
against native 0.4.834.1 (driver source unchanged) completed
`QueueCache-Campaign-20261024-173926-2160192872334652b812e53814703163`:
all six checks PASS, restoration RESTORED, durable completion event validated.
The test took 4.6 s; the complete one-phase campaign took about 16 s. Both loaded
module hashes were matched to the signed 0.4.834.1 package; Verifier `0x209bb`
targeted the filter and RAM provider. Q:'s backing cache was paused by the campaign.

The admission and write-through windows added zero lower read/write/flush
attempts while retaining an old dirty version. With two drainers and an older
write held after lower completion, the highest submitted group remained 1 while
the current writing group was 2. An injected group-flush failure retained the
newer 4096 dirty bytes and frontier 1; explicit Retry and post-release byte checks
passed. Asynchronous and synchronous TRIM/rewrite checks passed, including the
untouched neighbor. No power cut or performance comparison is claimed by this run.
The earlier plan-175 run was INCOMPLETE because its observer used the same
synchronous device handle as the blocking Flush; plan 176 uses a separate handle.
Both runs restored their original cache state. The prototype remains off by default.

**Issue #13 single churn cut, native/controller 0.4.837.1 (2026-10-24):**
`QueueCache-Verify-20261024-191159-6ff745d708354afdba06e682ef614397`
used the maintained `compare-durability-churn` workload on disposable NTFS W:,
experimental ordering enabled, Fast Deferred 10 s, 512 MiB, 1024 KiB × 2,
Verifier `0x209bb`; Q:'s backing cache was paused. Both loaded hashes matched
the published package. The external hypervisor observer reset VM109 immediately
after a completed write phase and a healthy observation of 12,165,120 dirty bytes,
475,004,928 drained bytes and no in-flight bytes. A sample 23 s earlier showed
372,363,264 drained bytes: write-out progressed while newer work remained pending.
Ordering showed current group 183, draining group 181, 180 completed group flushes
and zero flush failures. The first attempt drained before reset and is not a cut.

After normal Windows startup and lab reattachment, the exact oracle check
`20261024-191653-c33408231e4640729fe6af5a4ff35186` found all 1,000 kept base files
and all 5,251 churn files at least 10 s old intact. Of 1,874 newest kept files,
1,026 were intact, 271 contained zeros and 577 were missing. Some recent deletions
were lost. There were no unreadable files; `chkdsk /scan` returned 0. No manual
repair or snapshot rollback was used; normal NTFS recovery still applies.

An independent untouched guard was prepared with `compare-durability-write`
while W: was uncached, then an explicit QueueCache lower Flush, before enabling
the experimental cache. Post-cut run
`20261024-191706-9e2a9544c0c74985a4f8dcc9e3bbc7ab` found both 256 MiB files
100% generation-2 bytes and all 10,000 small files exact; its scan also returned 0.
The complete five-run evidence archive SHA-256 is
`E33A9EB0892F7DABAECBFCBA953E17E803008412E7DD9EA6C08DD1A1BDA2DBB3`.
This single cut is supporting evidence, not a guarantee, a Strict control or a
performance comparison. Default promotion, system/special-file paths and broader
crash/capacity/lifecycle qualification remain open in #13.

**Ordinary Fast smoke, 0.4.839.1 (2026-10-24):**
`20261024-192914-cc5b5f3b9fcc4ae9adc38ee29c366573` used the original enabled
2 GiB Fast Q: profile with experimental ordering off, Verifier off. The six
current-boot file checks passed: four 64 MiB write/overwrite passes with live reads,
2048 random 4 KiB overwrites, explicit flush/reopen, hashed copy/rename, owned
deletion and settings/health. State and error count were preserved. Four scope
checks were SKIP, including file-level TRIM (Windows refused it with error 326),
TRIM notification observation and the deliberately excluded crash/race/pressure
paths. An initial paused-cache run also passed but does not prove the Fast path.
Both exact-run records are retained; archive SHA-256
`8C018D1C4043BC7E845B01FAC5DBCAF198E17FD5E77A07B4B91A0E06953C0118`.


**Issues #14 / #15, plan 126:** signed 0.4.675.1 completed the focused Driver
Verifier campaign `QueueCache-Campaign-20261013-175418-7aa42644d0cc4a90912f7fb85199ff9c`:
six phases, 98 correctness checks, all PASS, restoration RESTORED. This includes
12 rounds of 16 overlapping cold/partial readers, exact byte checks and a
post-drain/drop-clean check for leaked pins. The 304-second stress window checked
168,502 reads on V: and 224,676 on W:, cancelled 185,091 and 243,829 overlapped
requests, exercised every chaos action at least seven times per volume, and
created and removed 23 RAM disks. Fault and Retry passed at drain parallelism
1, 2 and 4; the shared reservation returned exactly to its starting value.
The native filter hash was `4EA5DCACCFFC09DB362C6BB5361764676D5090300DFE0737777142812549F744`,
the RAM provider hash `A5510BEB87D3190739021A3A4D99BD931259831F795BED7DF86E2064415D2905`;
Verifier flags `0x209bb` targeted both. Final performance qualification on
0.4.687.1 was completed under plan 132; this paragraph records the older plan-126
campaign only.

The first non-Verifier stress attempt on 0.4.677.1 passed the 302-second busy
window but stopped at the first Retry check with 8 KiB dirty. Between the faulted
and retried snapshots, 16 KiB of new writes were admitted and 56 MiB plus 8 KiB
drained; the original dirty set was 56 MiB. The fixture had not flushed lazy
filesystem metadata around its closed handles. Plan 128 adds those filesystem
flushes and a retained-byte drainage check, while preserving the zero-dirty,
zero-in-flight and stable-identity requirements. The failed attempt is retained
as incomplete (`20261013-181833-229f91cc19354cee801dd03e63e11da1`); restoration
succeeded. The corrected plan-128 fixture completed on signed 0.4.679.1
(`QueueCache-Campaign-20261013-225440-cf15f15164264cbcb2b63c3886f8b2c8`), all five
checks PASS, restoration RESTORED. Its 307-second busy window checked 380,986
reads on V: and 603,948 on W:, exercised every chaos action at least three times
per volume and created and removed 13 RAM disks. At drain parallelism 1, 2 and 4,
each retry drained at least the original captured dirty bytes and left zero dirty
and in-flight bytes; every region then matched from disk after cache release.
The shared reservation returned exactly to 2 GiB. The loaded filter hash was
`71BB75DC99CBF6B138AC30F8448961CC17711C76138AC8D68F8E16623EAA2955`, provider
`5236851804D9A016017C7B4145865DB8271B7E2BDC038BEB82FEBCA924083A4A`.

**Plan 120 stress suite.** `stress-races` runs both lab NTFS volumes at once:
writers of 4 KiB, 64 KiB, 1 MiB and 4 MiB blocks and an overlapped writer/reader
whose requests are cancelled at random, every read checked per 4 KiB sector
against the versions written, while a chaos actor per volume flushes, resizes,
tears down, drops clean data, slows the disk, injects transient allocation
failures, applies refused and rolled-back settings and switches to Strict, and
owned 2 GiB RAM disks are created and removed against the same reservation. It
then faults each drain parallelism (1, 2, 4) with dirty data, requires reads to
fail rather than return data, retries, and reads every byte back from disk.

Its first long runs found one real driver bug and three of its own: (1) **stale
cached data after large partly cached reads** (fixed in plan 120, see
[known issues](KNOWN_ISSUES.md#fixed-issues)): with retained writes off, a read
over 1 MiB fetched the range from disk while the dirty version of some blocks
finished draining, and kept those blocks from the older disk bytes. Under Driver
Verifier this gave 38 stale reads in 90 s, always whole 256 KiB drain batches of
an older version in 4 MiB blocks, with no unwritten (poisoned) sectors and the
disk verified correct; it reproduced with copy flags 3, so it predates the
bookkeeping change. After the fix, two 300 s busy windows under Verifier checked
about 390,000 reads with no stale data. (2) A RAM churn disk was stopped with a
generation read before its oracle was written. (3) The "refused budget" request
was sized from the free reservation, which a concurrent RAM disk removal could
enlarge, so the driver correctly accepted it. (4) Weighted random actions left
rare ones out of slow Verifier windows; actions now run in shuffled rounds. Wiring
it into campaigns also exposed three runner gaps, now fixed: restoration accepted
deliberately raised lab-fault error counts only for `ordering-faults` (and
`verify-recover` never did); later phases compared against the preflight baseline
instead of the one updated after such errors; and the final capture of the backing
volume could catch the lab image's late writes right after its drain.

**Final Driver Verifier run:** the focused campaign with `stress-races`
(`QueueCache-Campaign-20261011-214930-07f2ed10a5cf42978fbf1cc002c0db35`, signed
0.4.601.1 drivers with the stale-read fix, runner from the final source) completed
**6/6 phases, restored**: partial reads, paging coherence, policies, pressure,
`stress-races` and ordering faults all PASS. Its busy window ran 312 s with
254,894 (W:) and 182,739 (V:) verified reads, 268,875 and 198,640 cancelled
overlapped requests, every chaos action at least three times per volume and 11
RAM disks created and removed; fault and Retry passed at drain parallelism 1, 2
and 4, and the shared reservation returned exactly to its start. Later builds
change only managed code. Without Verifier on the final signed 0.4.604.1
(`QueueCache-Campaign-20261011-221957-8b19fe05c36b4caabb02c12e5149f237`, COMPLETED,
restored) the 306 s window checked 431,437 (W:) and 342,337 (V:) reads, cancelled
362,277 and 308,174 overlapped requests, ran every chaos action at least seven
times per volume and churned 23 RAM disks, with every check passing.

Current: the final `release-performance` regression on 0.4.583.1 passed all 118
retained correctness sub-checks (see the accepted change above). Earlier, the
signed 0.4.514.1 native driver and managed `1788970` preview completed
these maintained plan-113 scenarios on the owned NTFS lab V:. Each is an
independent run with one outer scenario, not a combined performance matrix.
Every inner check is PASS; no check was skipped. Raw reports, worker replies,
native hashes, ownership/exits, control/restoration traces and exact original
settings were inspected. Each has four successful owned-process exit records.

| Suite | Inner checks | Exact run ID suffix | Runtime UTC |
|---|---:|---|---|
| `partial-read-accounting` | 10 | `20261010-081109-aad11964b4d8470e9573e64f19b7787a` | 08:11:09–08:11:15 |
| `paging-coherence` | 8 | `20261010-081454-87a8b7c777be4ea19ccdc2c653758b83` | 08:14:54–08:15:07 |
| `policies` | 42 | `20261010-081712-d0b3498f7f144372871f769fc7c0ec91` | 08:17:12–08:18:52 |
| `pressure` | 13 | `20261010-082056-811b8c23b4c4417088273d84fdf83686` | 08:20:56–08:21:42 |
| `ordering-faults` | 8 | `20261010-082430-0afa9979205a4ea6b2988c9ad7458685` | 08:24:30–08:24:54 |

Coverage includes partial sectors, mapped/cached coherence, observed and gated
old-write ordering, parallel pinned copies, zero-lower-I/O fitting admission,
retention/policy variants, capacity backpressure, failed/short drains, cancellation,
allocation retry/exhaustion, release under load and paging-write failures. The
fault suite deliberately increments the lab error counter by three; final state
is non-faulted, with last error zero. Other suites have zero errors. All restore
disabled/zero-budget state, original options, no pending bytes and backoff 256.
This qualifies retained behavior at default 256; it does not qualify a new
request-size policy or the removed queue's lifecycle paths.
Immutable five-run raw archive SHA-256:
`3E475F93750E588D0A172DF09F4F5C991384B77027D763AB9CA642E789900DFD`.

Final cleanup detached both owned lab VHDX files and resumed Q: runtime-only on
its original active 2 GiB Fast/Idle configuration, with no errors or pending bytes.
Saved profile text matches the before capture exactly; the installed tray is
running again. Private evidence and lab files remain preserved.

### Recorded verification time

These selected completed runs total approximately **8 hours 38 minutes**. This
is measured run time, not a reconstruction of all engineering work or every
earlier investigation. Installation/restarts, CI, coding, analysis, incomplete
attempts and inactive conversation gaps add time. The NTFS/ReFS gap from 04:54
to 06:55 was not two hours spent executing that benchmark.

| Completed run | Wall time |
|---|---:|
| PR #8 write matrix, 72 windows | 54 min 05 s |
| Original partial-read accounting | 7 s |
| RAM reference, 36 windows | 15 min 29 s |
| RAM queue comparison, 54 windows | 22 min 37 s |
| NTFS caller comparison, 24 windows | 19 min 31 s |
| ReFS caller comparison, 24 windows | 20 min 08 s |
| Complete priority retry, 36 windows | 19 min 03 s |
| Traced priority subset, four windows | 2 min 38 s |
| Focused churn, six episodes | 9 min 38 s |
| Five retained-driver scenarios | 3 min 09 s |
| Plan-114 campaign smoke, two phases | 59 s |
| Plan-114 focused campaign, 81 correctness checks + 30 RAM windows | 17 min 21 s |
| Controller/restoration retry smoke, two phases | 1 min 07 s |
| Plan-116 RAM attribution, 81 correctness checks + 3 traced windows | 7 min 38 s |
| Plan-116 cached priority/affinity, 81 correctness checks + 36 untraced windows | 25 min 02 s |
| Plan-117 coordination diagnostic, nine windows | 4 min 33 s |
| Plan-117 controller smoke, two phases | 1 min 18 s |
| Wake-up smoke, two phases | 1 min 03 s |
| Plan-118 asynchronous-read comparison, 18 windows | 8 min 50 s |
| Plan-119 revision comparison, 18 windows | 8 min 52 s |
| Plan-119 lifecycle checks, with / without Driver Verifier | 1 min 10 s / 55 s |
| Final `release-performance` regression, 11 phases / 106 cases | 1 h 56 min 23 s |
| Plan-120 cached-read attribution, 18 windows | 9 min 45 s |
| Plan-120 RAM write reference, 36 windows | 6 min 43 s |
| Plan-120 streaming-store comparison, 18 windows | 5 min 30 s |
| Plan-120 read-bookkeeping comparison, 18 windows | 9 min 57 s |
| Plan-120 Driver Verifier campaign with `stress-races`, 6 phases | 10 min 56 s |
| Plan-120 `stress-races` without Verifier | 5 min 55 s |
| Plan-120 final `release-performance` regression, 11 phases / 106 cases | 1 h 47 min 34 s |

The original priority run's main scores total about six minutes within its nineteen-minute
run. Preparation, residency proofs, warmup, worker/process ownership and
restoration account for the rest. The write matrix includes explicit 45–53
second drains between some ten-second scores. A single command removes repeated
agent orchestration; it does not remove required disk preparation or durability
checks. The [campaign plan](TESTING.md#3-running-tests-one-command) records phase times and
delivers terminal events so those costs become visible without periodic agent
polling.

The latest two plan-116 campaigns together take **32 min 40 s**. The cache
priority/affinity phase accounts for 20 min 29 s of its 25 min 02 s campaign;
the RAM trace phase takes 2 min 40 s of its 7 min 38 s campaign. The surrounding
policy/pressure checks, preparation and restoration explain much of the remaining
time. Tool/bootstrap failures and engineering/CI time remain separate from these
completed measurements.

Not counted above (preserved separately; none contributes a result): the Driver
Verifier run that bugchecked (0x3B, fixed before measurement), a Verifier run and
a lifecycle run stopped by over-strict activation checks, one comparison refused
at start because Q: still had unwritten data, and the first final regression,
which stopped after 33 minutes in the sustained phase: a 197 GB resident reread
saw six background metadata reads (4.5 KiB) on Q:, most likely the Everything
file indexer that had restarted at sign-in. Everything and Steam were closed and
the complete regression rerun passed. Plan 120 adds the first RAM write reference run
(stopped by its oracle rewrite bug), 13 stress, Verifier and stale-data diagnosis
runs that found and fixed the issues described under
[correctness qualification](#correctness-qualification), and their recoveries.

### Volume filter: boot reset on C:'s volume (found and fixed before merge)

0.4.183.1 booted with the filter on Q:'s volume only, but with it on C:'s volume
the VM reset silently a few seconds into boot (no stop screen, no dump, no event),
with or without Driver Verifier, until Automatic Repair gave up. Recovery each
time: the Windows recovery command prompt, loading the offline SYSTEM hive and
restricting the filter to Q:'s volume again (`ClassCoverage` 0 and
`LabAllowedDriverKey`).

Bisected with a lab `DiagnosticMode` service value (0.4.185.1) on C:'s volume:
pure pass-through booted; the full driver booted with the power-pageable mirror,
dispatch paging classification and the post-start queries all disabled, and with
each of the first two re-enabled; with only the post-start queries enabled it
reset again. The driver sent `IOCTL_DISK_GET_LENGTH_INFO` and
`IOCTL_DISK_GET_DRIVE_GEOMETRY` down the volume stack from its
`IRP_MN_START_DEVICE` handler. On the disk stack that was harmless; on the boot
volume (snapshots, BitLocker and the volume manager below) it resets the machine.

Fix (0.4.187.1, `e7150b7`): the length and sector size are queried once, on first
need, from a PASSIVE_LEVEL thread: the caller of the first QueueCache management
request or the request worker. With it the filter covers every volume and boots.

### Volume filter verification (2026-09-28)

Maintained checks: `qcache developer verify <volume> --suite volumes` (registration,
raw disk commands, shared disk, resize, snapshot) and `--suite trim-cache` on the lab
VHDX from `qcache developer lab-disk create`; the raw `write-tests` on its unformatted
volume; host contract tests and desktop fixture tests in CI. Results on 0.4.219.1
(`7a18a57`) under standard Driver Verifier, VM with 16 GB:

| Check | Result |
|---|---|
| `volumes` on V: (lab VHDX) | 5/5 PASS, including the shadow copy containing 32 MiB that were pending in RAM |
| `volumes` on Q: (VirtIO disk) | registration, raw disk commands and snapshot PASS; shared-disk and resize SKIP by design (no lab volume there) |
| `trim-cache` on V: | PASS (pending dropped, clean released, TRIM during a drain) |
| `quick`, `policies`, `paging-coherence`, `ordering-faults`, `app-write-profile`, `pressure` on V: | PASS |
| `policies` on Q: | PASS |
| `write-tests` on X: (base, concurrent, toggle, write-through, verify) and `developer test` on V: | PASS |
| Install over the disk filter, uninstall (drained Q:'s 2 GiB cache), restart without the filter, reinstall (profile restored at startup) | PASS (0.4.191.1 - 0.4.217.1) |
| `Recover-Registration.ps1` on copies of the SYSTEM hive | Restores the backed-up lists; live registry untouched |
| Desktop on the VM console | Volumes grouped by disk; live Q: card; unformatted X: shown without settings |
| FAT32 lab disk (0.4.229.1, Driver Verifier): `volumes`, `quick`, `policies`, `paging-coherence`, `ordering-faults`, `app-write-profile`, `pressure` | PASS; snapshot SKIP (Windows takes no shadow copies of FAT), resize SKIP (Windows cannot resize FAT), `trim-cache` SKIP (FAT takes no file-level TRIM) |
| ReFS Dev Drive lab disk (0.4.229.1, Driver Verifier): same suites plus `trim-cache` | PASS, including the snapshot and TRIM; resize SKIP (Windows cannot shrink ReFS); the caller-thread share is lower on ReFS (KNOWN_ISSUES) |
| Saved-C:-profile restart soak (10 cycles, 512 MiB C: profile) | 10/10 PASS; paging recognition unexercised in 2 cycles (16 GB: no page-file I/O under the applied pressure) |
| CrystalDiskMark on Q: (Verifier off, 3 runs) | SEQ1M Q8T1 36.6-37.2 / 20.6-21.4 GB/s; RND4K Q32T1 1,576-1,638 / 1,555-1,648 MB/s; RND4K Q1T1 1,230-1,328 / 1,023-1,073 MB/s: same as or faster than the disk filter |

Earlier branch results (0.4.187.1): every volume boots; the C: program-file check
passes 3/3; a 10-cycle saved-C:-profile restart soak passed 10/10 under Driver
Verifier. CrystalDiskMark on Q: (0.4.183.1): SEQ1M Q8T1 about 36/21.6 GB/s, RND4K
Q32T1 about 1,570/1,630 MB/s, RND4K Q1T1 about 1,340/1,030 MB/s (disk filter:
36.5/21.3 GB/s, 1,550/1,310, 1,010/855).

The volume suites found six defects that the disk-level suites could not (boot reset,
resize, two shadow-copy problems, removal of a cache on an unformatted volume, and a
restoration RAM wait); all are fixed and each has a maintained check
([known issues](KNOWN_ISSUES.md)).

## Fixed issues

Fixed issues are the ✅ rows of the [overview](#overview). Details of each fix are in
Git history and [the former tracker](history/RAM_FIRST_IMPLEMENTATION_TRACKER.md).
