# Testing QueueCache

Everything needed to test QueueCache, in one place: host tests, VM verification
runs, comparing performance, and the README benchmark. Results and decisions go
in [performance findings](PERFORMANCE.md); confirmed gaps in
[known issues](KNOWN_ISSUES.md).

There are three levels:

| Level | Where | Proves |
|---|---|---|
| Host tests | Any OS with the .NET SDK, and CI | Protocol layouts, plans, parsing, orchestration and UI contracts. Never touches a driver. |
| Verification runs | The Windows test VM, installed build | Real driver behavior: bytes, policies, lifecycle and performance. |
| CrystalDiskMark | The Windows test VM | The README's numbers and screenshots. |

A successful build or host test is not driver verification, and a VM run is not
production certification.

## 1. Host tests

```powershell
dotnet run --project tests/QueueCache.Management.Tests -c Release
dotnet run --project tests/QueueCache.Desktop.Tests -c Release
```

The management suite simulates a resize failure after turning off Lab write
ordering mode 2 (R6b). Check that rollback requests mode 2 and that final
readback determines the outcome. Mode 2 confirms restoration, mode 1 proves
a change, and missing ordering leaves the outcome unknown unless another
difference proves a change. The flush-only case checks Retry advice when no
dirty writes remain. These cases use a fake driver.

**Device power-down (R3a).** Driver builds compile `PowerBarrierChecks` in
`driver/qcache/cachepolicy-check.h`. It steps the barrier decision through a
second drainer failing before the first sparse submission and between runs,
pending epoch and ordered flushes, a sending TRIM and snapshot preparation.
A forwarded original control may still be pending. These are bounded policy
checks. Plan 237 adds `qcache developer verify --suite device-power --output <folder>`
for live D3/D0 requests on the Lab RAM device. It holds a write before lower completion.
A successful Lab run does not establish that a real volume receives device power requests.

On a device-power-capable fixture follow the [R3 cases](KNOWN_ISSUES.md#a-failed-drain-no-longer-fails-a-device-power-request)
after the section 2 checks. Retain a lower-stack trace of healthy, failed-write
and failed-flush transitions. For the race, pause a selected batch before
submission and between sparse runs in separate trials with a bounded release,
fault a peer and request power-down. Also hold an ordered flush past its epoch
wait and fail it with zero dirty bytes. Require retirement before power dispatch,
no late submissions from that work, one barrier failure per failed transition,
the lower power status even on failure, and exact bytes after D0 and Retry.
Record unforced interleavings or absent device requests as gaps.

Desktop status-policy contracts cover read-back, external changes, suppression,
failed/overridden writes, unavailable state and VHDX creation guidance. On Windows,
the same host tests exercise the registry adapter against a unique temporary HKCU
key and remove it afterwards; they do not change machine policy. A manual Windows
UI check of the actual machine toggle records and restores both original policy
values. This desktop-only change does not require another driver benchmark matrix.

Windows CI also builds the drivers (warnings are errors), runs the CLI contract
checks in `build/Test-Cli.ps1`, test-signs the package and builds the installer.
`build/Test-Packaging.ps1` runs the following R8a and R17 checks in Windows PowerShell 5.1
and PowerShell 7. Both also run on Linux.

```powershell
pwsh -File build/Test-Registration.ps1
pwsh -File build/Test-SetupOutcome.ps1
```

The first uses an in-memory registry and fake service manager. Check activation,
failed flush with and without verified rollback, unreadable and mistyped values,
missing versus empty lists, filter ordering, pending service deletion, uninstall,
declined and dry-run recovery and offline hive unload failure. The second checks
Inno Setup as text, including restart suppression, silent messages and removal
of retired updater scripts. Windows CI separately exercises multi-string handling
in a disposable HKCU key with `build/Test-RegistryFilters.ps1`.

For R17, the registration fixture traces each filesystem flush, filter query,
explicit QueueCache flush and counter readback before the first boot service
change. It covers a fresh install, separate controller and backup drives,
corrupt staging files, ambiguous attachment and volume changes. Only
`cache-status` exit 4 with the driver absent or stopped in the service manager
allows skipping the explicit flush. After activation and rollback the fixture
checks that the SYSTEM hive flush succeeds before the system volume flushes.
Expect script exit 41 for failed staging or verified rollback and 5 if rollback
persistence cannot be verified.

On a disposable Windows fixture, repeat a fresh install and upgrade with Fast
active on the system drive during the upgrade. Check the setup transcript for
each staging drive and the final SYSTEM volume, including advancing QueueCache
flush counts wherever attached. Test interruption before and after the boot
reference changes separately. Inspect the offline hive, referenced image hash,
controller and backup after each interruption. Mock calls cannot prove recovery
after power loss.

For compiled Setup, use an isolated installer fixture with a stub driver script.
Check script exits 0, 3010, 41, 5 and 1 map to Setup 0, 0, 101, 105 and 109. Only
3010 should request a restart. Also check
a launch failure gives 109. Repeat interactively and with `/SILENT` and
`/VERYSILENT`, using `/SUPPRESSMSGBOXES` unattended. Check failures both with
and without `/NORESTART` for no restart, no prompt unattended and the correct
log and final page. Use `/NORESTART` for success. Rehearse recovery on a disposable
SYSTEM hive copy and check the complete typed registration after remounting.
Keep a real failed rollback and uninstall as separate Windows checks.

For application-only upgrades, install a different Lab build on the VM with the flags
in section 2. Expect script exit 3010. Reinstall before restarting and check it still
requests a restart. After the planned restart verify both loaded hashes. Reinstall
that same build and check script exit 0, no restart request in the Inno log, unchanged
loaded paths, hashes and class registration, and the managed service back in Running.
For an interactive upgrade without a restart, check **Open QueueCache** starts
checked on the Finish page. Verify it launches the app once when checked and leaves
it closed when cleared. Verify no launch after failure, a pending restart or silent setup.
Repeat with two Stable builds sharing signed drivers on a client with test signing off.
The memory fixture covers changed hashes, paths, variants, INF or catalog, incomplete
observations, pending restarts, registration changes and service startup failure.

For update channels (R14), run the desktop tests above. They simulate GitHub,
the boot flags and the installer launch. Check zero automatic requests when off,
one Stable request per check, enabled startup and hourly checks, cancellation,
channel eligibility, pagination, version ties, URL, size and digest failures.
The Updates page must default to automatic checks on, preserve a saved opt-out,
allow manual checks while off and show a green navigation badge only for an available
update. For startup restore warnings, dismiss one failure and reopen the app. A new
failure must be visible. Adding and removing a replacement cache must leave no stale
warning, and a pending RAM retry must remain visible.

On Windows, upgrade from a build with the old updater scripts. Check the setup
folder and public desktop for cleanup and confirm the QueueCache shortcut remains.
Check both boot indicators on a normal client and a test machine. Start normally
and at sign-in with automatic checks off, then on. Verify the tray notice, manually
check each eligible channel, cancel a download, then complete a verified download
and interactive setup with virtual disks stopped. Check setup's result, restart
decision and cleanup on the next launch. Never publish a Stable release for a test.

Run `pwsh build/Test-BuildVariant.ps1` with the .NET SDK on Linux or Windows (also
part of packaging). It substitutes empty VC imports and runs each project's MSBuild
validation in Debug and Release. Check that Lab is the default, output paths are
separate, C++ warnings are errors and C++ and RC receive the same flag. Distribution
with `QueueCacheLabControls=1` and Lab with `0` must both fail. Synthetic PE files
exercise missing and contradictory capability markers. Synthetic packages and CAB
manifests exercise missing, wrong and mixed variants.

Run `pwsh -File build/Test-ProductionPackage.ps1` on Linux or Windows for R13/R13a.
It checks platform refusals and setup ordering, PE identity against an independent
digest, signed and padded images, modified inputs, synthetic submissions and
returns, application provenance, license notices and missing build evidence.
The signed-release check runs in a temporary Git repository with a simulated GitHub CLI.
Application-only changes must pass the original CAB to assembly. Changed driver sources
must fail with an Actions error, the changed paths and the replacement CAB in the summary.
Missing history must fail separately without claiming a source change.
With a simulated controller it requires four separate trust results per driver
and rejects a failure or wrong publisher on any one, even when the certificate
table and digest bytes are present. Check malformed replies, mismatched paths,
a changed leaf, missing chains and unapproved roots.

On Windows, `build/Test-Packaging.ps1` passes the published `-Controller` to
the test in Windows PowerShell 5.1 and PowerShell 7. Both exercise Windows
rejections of unsigned and fake-signed images, digest-only catalog data,
explicit members of that catalog and ordinary code signing. Assembly tests need
PowerShell 7. `build/Test-SetupNative.ps1` separately checks platform queries.

For the actual publisher return, require the [handoff checks](DEVELOPMENT.md#production-packages-and-the-publisher-handoff)
at assembly and installation. Inspect all eight signer records, including the
SHA-256 tags for each supplied CAT's SYS and INF. On disposable copies check
an edited INF, swapped catalog, damaged embedded signature with an unchanged
image digest, and a catalog-only SYS. Exercise the trust checks directly so
earlier checksum failures cannot mask them. Require refusal on Windows trust
errors, including expiry without a valid timestamp and revocation. Without an answer
about revocation setup must continue and say so, and assembly must refuse. To test that,
cut name resolution (a temporary NRPT rule for `.`) and remove the values under
`HKLM\SOFTWARE\Microsoft\SystemCertificates\AuthRoot\AutoUpdate` after saving them: the
hosts file does not block these addresses, and a recent list hides the case. Keep untested
cases open. Record compiler and static
analysis results separately from InfVerif and verify the actual loaded hashes.

For each native driver, `build/Build-DriverPackages.ps1` checks the version, the build
variant against both the version resource and the compiled `.qcbuild` marker,
native x64 PE headers and CodeView GUID/age against the PDB,
stamps the UTC date and build version with StampInf, runs InfVerif /h and generates a catalog
with Inf2Cat for Windows 11 x64 24H2 and 25H2. Debug and Release CI build both Lab
and [Distribution](DEVELOPMENT.md#lab-and-distribution-builds). Only Release makes
the separate unsigned CAB. CI extracts it with 7-Zip and checks its manifest, both
drivers' variants and the SHA-256 hashes of all eight files against their validated
inputs. It checks that swapping PDBs fails and looks up each driver and INF in
the unsigned Inf2Cat catalog by member tag, rejecting the other driver.
This structural check cannot establish publisher trust. Lab signing
checks, on SignTool's real output, that each signed driver is its unsigned binary plus a
signature (the rule production assembly applies to Microsoft's) and that the regenerated RAM
disk catalog lists the signed driver and its INF. See the
[publisher handoff](DEVELOPMENT.md#production-packages-and-the-publisher-handoff) before
sharing a CAB.

Some runner contracts only run on Windows; the cross-platform subset runs on Linux.
That subset includes the settings-failure contracts: fake drivers that refuse, change
state and then fail, or stop answering, and the unchanged, restored, changed and
unknown outcome each must produce; the desktop tests check how the app shows each one.
To smoke-test the DiskSpd XML parser with a real binary, set `QCACHE_TEST_DISKSPD`
to either supported DiskSpd first; it creates and deletes one 16 MiB temp file.

## 2. The test VM

**Machine.** A recoverable 4-vCPU Windows 11 VM. `Q:` is a non-OS disk with a
2 GiB Fast cache; never test on the OS disk unless a `system-*` suite asks for it.
Volume-level suites run on a lab VHDX:

```powershell
qcache developer lab-disk create C:\QueueCache-Lab\VolumeLab.vhdx   # two 8 GiB NTFS volumes + one raw volume
qcache developer lab-disk attach C:\QueueCache-Lab\VolumeLab.vhdx   # Windows does not reattach it after a restart
qcache developer lab-disk detach C:\QueueCache-Lab\VolumeLab.vhdx
```

**Installing a build.** Run the CI installer (unattended on the VM:
`setup.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /TRUSTTESTCERTIFICATE`, because nobody
can answer Windows' question about the RAM disk driver there), check that it exited 0
(101, 105 or 109: driver setup failed, so do not restart before reading
`C:\ProgramData\QueueCache\Logs`; see [setup results](DEVELOPMENT.md)), restart, then confirm the loaded
drivers are the intended ones: `qcache developer driver loaded` lists their file
hashes and build variant. A version string or the registered path is not proof of what is loaded.
The VM runs **Lab** builds, the lab installer's only kind: both modules must show
`"Variant": "Lab"` (null: a build before stabilization R12, also Lab). A Distribution
build has no delays, faults, gates or other lab hooks
([variants](DEVELOPMENT.md#lab-and-distribution-builds)); on one, the runner logs that the
driver is a Distribution build, and every case that needs a hook fails with "Lab controls
are not available in this Distribution build of the QueueCache driver"; none passes
without its hook.

For R12a, inspect both Distribution binaries for absent injection paths in Debug
and Release. On a test installation with verified hashes, check each refused action
in the [control table](DEVELOPMENT.md#lab-and-distribution-builds), including faults
1–14, the TRIM hold combined with lookup and async, ordering mode 2, synthetic paging
and RAM-disk allocation failure. Expect `STATUS_NOT_SUPPORTED` and unchanged state
and counters for the hooks. Check that `DiagnosticMode` is ignored, ordering modes
0 and 1 and ordinary TRIM bits read back, and ordinary RAM-disk creation still works.

Run correctness checks of new driver code under Driver Verifier
(`verifier /flags 0x209bb /driver <filter>.sys qcramdisk.sys`, restart). For any
performance number, Verifier must be off (`verifier /reset`, restart): it slows
the drivers several times over.

**Before every run:**

- Elevated terminal; nothing else testing or benchmarking; close the QueueCache
  tray app if the run changes caches it shows.
- Use an ordinary disposable data volume for suites that capture and restore a
  volume cache, including `quick` and `shared-block-writes`. The runner refuses a
  volume whose cache belongs to a QueueCache-managed disk.
  Suites that create their own managed fixtures use the broker for those fixtures.
- Wait for the installed `QueueCache.ManagedDisks` service to reach Running before
  applying a temporary runtime profile, including for correctness runs. Its delayed
  startup initializes managed disks and reapplies saved profiles before reporting
  Running; starting a test earlier can overwrite its profile during a file oracle.
- Check that the VM keeps its memory. A host under memory pressure takes RAM back from a VM
  while Windows still reports the full amount. QueueCache leaves 25% of the RAM free, so a
  suite then fails with "Not enough currently available RAM". `release-performance` needs
  about 7 GB free on a 16 GB VM for its whole length, and a host that is not busy.
- Close background indexers and launchers, which start again at every sign-in:
  Steam (`steam.exe -shutdown`), Everything (`Everything.exe -exit`) and its
  `Everything` service (`Stop-Service Everything`). Their disk activity fails the
  runner's strict "no disk I/O" checks. Recheck after the post-restart wait:
  delayed startup apps can appear after an early closure. Start them again afterwards.
- For performance: Verifier off, at least 15 minutes after a restart, normal
  process priority, NTFS last-access updates off
  (`fsutil behavior set disablelastaccess 1`), and `qcache policy flush Q:` so the
  cache starts clean.
- Enough free space on `Q:`: preparation refuses below 3-5 times the cache budget.
- No delay or fault hooks armed; the runner cannot read their original values.

**Dedicated performance VM baseline (owner requested, 2026-10-15).** Microsoft
Defender Antivirus and Windows Search indexing are disabled between runs as well
as during them. Before measuring, verify that `WinDefend`, `WdNisSvc`, `MDCoreSvc`
and `WSearch` are stopped with Disabled startup, the Defender `WdFilter` is absent
from `fltmc filters`, and Defender's scheduled scan/maintenance tasks are disabled.
Record these effective states with the result; policy values alone did not stop
Defender on this Windows build. Do not restore these components to their former
enabled state after a run. Recheck after Windows updates and restarts.

This is a change to the test environment, not a measured QueueCache speedup.
Historical figures keep their original environment. For a new comparison, measure
every product/control under the same recorded Defender and indexing settings;
do not combine the new baseline with old results to claim a driver improvement.

## 3. Running tests: one command

`qcache developer verify` is the only supported runner. Pick a campaign (several
suites in a row with one combined report) or a single suite:

```powershell
qcache developer verify Q: --campaign release-performance --lab-ntfs W: --budget-mib 2048 --repeats 3 --duration-seconds 10 --diskspd C:\Tools\DiskSpd\DiskSpd64.exe --pause-backing-cache --output C:\QueueCache-Results
qcache developer verify Q: --campaign experiment --focus-suite ram-read-async --lab-ntfs W: --budget-mib 2048 --repeats 3 --diskspd C:\Tools\DiskSpd\DiskSpd64.exe --pause-backing-cache --output C:\QueueCache-Results
qcache developer verify Q: --suite quick --output C:\QueueCache-Results
```

| Campaign | Contains | Typical time |
|---|---|---:|
| `smoke` | `quick` and partial-read accounting on the lab NTFS volume | ~1 min |
| `experiment` | Exactly one narrow suite (`ram-read-async`, `ram-read-async-lifecycle`, `ram-read-coordination`, `ram-write-reference`, `cache-read-reference`, `cache-read-bookkeeping`, `cache-read-misses`, `stress-races`, `flush-order`, `flush-order-cost`, `checkpoint-reuse`) | 1-20 min |
| `focused` | One named suite plus the retained correctness checks (partial reads, paging, policies, pressure, ordering/faults) | 10-30 min |
| `performance` | Product-default regression: correctness checks, RAM reference, RAM lifecycle, recall, 2-minute sustained, map cost, ordering/faults | ~1 h |
| `release-performance` | `performance` plus the 72-case write matrix and a 30-minute sustained phase | ~2 h |

`--lab-ntfs` names the attached lab NTFS volume. `--pause-backing-cache` lets the
runner pause `Q:`'s cache while lab phases run (the lab VHDX lives on `Q:`) and
restores it afterwards. A freshly attached lab image keeps writing to `Q:` for a few
seconds, and so does the lab volume's file system after a lab phase. Since plan 169
the campaign preflight waits up to about 30 s, and since plan 171 every clean-cache
capture waits up to 15 s, for those writes to drain on their own; nothing is drained
for them, and a cache that stays dirty is still refused. There is no `--detach`: run the foreground command and let
it finish. Results go to a new folder under `--output`. Keep `--output` off the
measured volume (C: for a Q: campaign): a campaign that writes its own results to
Q: keeps Q:'s cache from going quiet, and the recall phase stops INCOMPLETE.

Use the smallest thing that answers the question: a single suite or `experiment`
while iterating, `focused` when a change touches the retained correctness paths,
and `release-performance` once on the final build.
Plan 215 adds the standalone `paging-read-progress` regression on the disposable
non-OS NTFS lab (`--budget-mib 256`, no DiskSpd). It holds an owned dirty block
inside an explicit cache flush, starts a newer application flush and witnesses
increased native queue depth/arrival count, then reads a fresh 64 KiB file mapping
behind it. Both flushes
must remain pending while a real page-in completes within two seconds with exact
bytes; the held write must also match after release. Native request/service counters,
queue evidence and the hold state are required. Detailed selection fields publish
only when cache state changes; they are not an arrival witness during a fully held
drain. Missing paging or queue witnesses
fail rather than crediting a resident read. The hold is cleared and all owned tasks
joined before restoration. It does not qualify C: power loss or change the retained matrix.
Plan 216 (case `flush-order-v216`) adds a fifteenth ordering check to standalone
`flush-order`, `flush-order/trim-completes-while-group-held`. With an Eager drain it
seals one owned block and holds that group's real lower write at the lab gate, then
TRIMs another block of the same file. The TRIM must return within one second while
the gate still holds, with Diagnostics V29 showing it queued, unsent and counted as
waiting; the explicit flush must then send it (sent +1, none pending or failed). The
held write, a rewrite of the trimmed block and an untouched neighbor must match after
release. `flush-order/trim-predecessor-and-rewrite` now requires the same queued state
behind a sealed predecessor still in RAM. Missing V29 evidence fails both checks.
Plan 217 adds a sixteenth,
`flush-order/flush-leaves-requests-moving`. With the same Eager drain and held group
it starts an explicit cache flush on its own handle; Diagnostics V30 must show that
flush waiting off the request worker (offloaded +1, one waiting, no fallback). A
write and read of another block must then complete within one second while the gate
still holds and the flush still waits; before plan 217 they queued behind it. The
flush must finish after the held group's lower flush with none left waiting, and
the held write, the later write and an untouched neighbor must match after release.
Missing V30 evidence fails it. With ordering on, the durable checkpoint used by cut
workloads also completes once the frontier reaches the group that was open when its
flush started (everything the filesystem flush sealed is then on the disk), so writes
admitted meanwhile on C: no longer force a retry. Plan 218 (case `flush-order-v218`)
follows from the same change: the first plan-217 run on 0.4.908.1 stopped because
NTFS queued another TRIM in a later group while the explicit flush waited, which a
flush holding every request had never allowed. Both TRIM checks now require the TRIM
queued before the flush to be sent, none dropped or failed, the counters to balance
and the frontier to have passed the group open when that TRIM was queued; a later
TRIM may still be pending. Plan 219 (case `flush-order-v219`, #32) adds two checks.
`flush-order/paging-preparation-not-drained` holds an earlier group at the lab gate
and leaves another block unwritten, then sends the volume Windows' page-file
preparation request (`0x56C04C`) and a page-file data-set notification. Both must
return within one second while the gate still holds, and Diagnostics V31 must show
them passed on with no other barrier. A data-set allocation query must still wait
behind a barrier that records its action, finishing only after the held write
retired. The lower stack may refuse these requests; their results are recorded. In
the paging-order set, `flush-order/paging-learn-leaves-requests-moving` writes to a new
page-file range while an earlier group is held: V31 must show it waiting off the
request worker (offloaded +1, one waiting, no fallback), and a write and read in
another file must complete within one second meanwhile (NTFS itself serialises a
non-cached write with a pending paging write to the same file). It must be submitted after
the held write retired and flushed, be learned (its next write bypasses), and every
block must match. Missing V31 evidence fails both. Plan 220 (case `flush-order-v220`)
removes only the overlapping part of the safe page-file set when a cached write, another
direct write or a TRIM touches it (a page-file shrink TRIMs the clusters it gives up),
instead of clearing the whole set. `paging-cached-overlap-removes-range` and
`paging-trim-overlap-removes-range` replace the two `-clears` checks: the touched range
must learn again on its next paging write, and a write to an untouched seeded range must
still skip the queue (bypasses +1, no learning). Plan 221 adds
`flush-order/copy-offload-refused`: every Explorer or robocopy copy job tries copy offload
(ODX) once, and its offload read wrote out every unwritten byte first (one per copy step
in cost window R11). With an earlier group held and another block unwritten, an offload
read and an offload write must both fail with ERROR_NOT_SUPPORTED within one second, with
no barrier and the gate still holding; every block must match after release. Plan 222
(case `flush-order-v222`) also fixes a flaky retained check:
`paging-coherence/observed-inflight-mapped-overlap` compares device-wide routed paging
counters, and right after a lab mount NTFS's own paging writes could still be held by
the 2 s lab delay when the mapped flush returned, so requests and completions differed
(three focused runs stopped there, all with ordering off). It now clears the delay and
waits up to 10 s until every routed write that started has completed before comparing;
the failure message lists the counters. Plan 223 (case `flush-order-v223`, Diagnostics
V32) adds `flush-order/snapshot-preparation-leaves-requests-moving`: after a flush-heavy
burst, a shadow copy of C: (restore points, backups, `chkdsk /scan`) froze C: for about six
minutes and then failed, because the file system holds the volume while flush-and-hold
writes out the whole backlog. Windows' prepare-for-snapshot, which comes earlier with
nothing held, now waits for the earlier groups off the request worker. With a 2 s lab
delay per lower write and 40 sealed groups, a real shadow copy of the lab volume must show
one preparation waiting off the worker (offloaded +1, none falling back, no barrier) while
a later write and read complete within one second; after the delay is cleared the
snapshot must be created, the frontier must have passed every earlier group, and the
snapshot must hold all 40 writes and the later one. The shadow copy is deleted. Plan 224
(case `flush-order-v224`) moves those blocks 256 KiB past the others: on 0.4.921.1 the
new check passed (preparation waiting with 40 groups unwritten, later write and read in
0.0004 s, snapshot created 4.1 s after the request), but it had overwritten a block that
the following TRIM step expects, which then failed its byte check. Plan 225 (case IDs
`flush-order-cost-v225-…`, `flush-order-sustained-v225-…` and their `-fua-` forms) fixes
the ordered end check of both experiments: since plan 217 the durable checkpoint completes
with ordering on once the frontier passes every group sealed before its flush, but both
experiments still required nothing pending afterwards, so every ordered case failed when
NTFS wrote again (12 KiB pending after the first ordered cost case on 0.4.922.1). They now
accept the checkpoint's own boundary (`DurabilityCheckpointEvidence.Durable`); ordering off
still needs a clean end. Plan 228 adds the standalone `shared-block-writes` suite
([suites](#4-suites)) and changes no existing case; plans 226 and 227 belong to the
unmerged cache-slot placement experiment. Plan 229 adds the standalone `ram-reset` suite
(case `ram-reset-v229`, stabilization R4) and changes no existing case. Plan 230 added V34
dispatch observations.
Plan 231 adds the standalone `disable-retry` suite (R6a) without changing the campaigns.
Plan 232 replaces the reset case with a controlled interruption and direct queue counts.
Plan 233 adds isolated Fast admission to `shared-block-writes` (R2d) and retains the three plan 228 race IDs.
Plan 234 (R11b) replaces the two plan 230 paging cases with
`app-write-profile-v234` and `system-paging-recognition-v234`. Diagnostics V35
(1,736 bytes) adds four counts for paging writes admitted to RAM, grouped by the
file-object source used at admission (own stack, original, master original or
master stack). A V34 caller still gets version 34 and 1,704 bytes. V34 dispatch
counts include requests that never reach admission. A driver without V35 leaves
admission sources unavailable (SKIP). Missing modes or checks, disappearing fields
and decreasing counters invalidate the evidence.
Plan 235 replaces only the R2d admission case to warm the open file handle before measurement.

Plan 236 (R18, `flush-order-v236`) first tries the held check's 4 KiB file-level
TRIM on the new initialized file with caching and ordering off. It rewrites and
flushes the block before measurement. If the probe fails, the run is incomplete.
Win32 errors 1, 50 and 326 identify a rejected operation. Use the NTFS lab VHDX
for this suite. General disk TRIM support alone is insufficient. The separate
`trim-file` suite probes a 1 MiB range and can report SKIP. The FUA suite has
no TRIM checks and does not run the probe.

Plan 236 adds failure evidence to both ordered TRIM checks. Diagnostics V36 (1,768 bytes) appends `LastOrderedTrimFailure` to the
unchanged V35 prefix (1,736 bytes). Inspect `*.trim-held-after.json` or
`*.trim-after.json` alongside the queued sample. When `OrderedTrims.Failures`
rises, the error shows the last failed lower TRIM's exact NTSTATUS and DSM
flags in hex, the merged range count and the first range length in bytes.
The raw fields are `NtStatus`, `Flags`, `RangeCount` and `FirstRangeBytes`.
Unsent drops and successful sends leave the last failure intact. The record
is null before any failure and on older drivers, where a new failure reports
status unavailable. All 31 ordering checks are mandatory (28 before plan 242).

Plan 242 changes what several checks can see, and adds two:

- The disk-image and RAM disk checks (`vhdx-backed`, `image-in-ram`, `ram-disk`, `managed-provider`)
  write a file in which no two 512-byte sectors are equal, and every rewrite changes every sector.
  Before, the content repeated every 256 bytes and a rewrite changed one byte, so a lost or
  misplaced sector could compare equal.
- `parallel-copies` no longer accepts a read that is one version old.
- `pressure` fails if a cache with 0% writes flushes the disk for its writes, or keeps a program's
  flush from the disk.
- `compare-drain-read` divides the disk's bytes by the time they cover, and the sustained 8 GiB
  rate ends with the last write. [Published rates were corrected](PERFORMANCE.md#read-window-rate-correction).
- `ordering-faults` gains `page-in-after-failed-drain`: with the cache faulted, file data must still
  load from the disk, whether the cache holds a clean copy or nothing of it.
- `flush-order` gains `first-flush-covers-earlier-writes`: the first file-system flush after enabling
  must end a group, although the cache accepted nothing.
- After a suite was stopped, the original settings are restored even if removing the suite's own
  RAM disks failed, and restoration also disarms a waiting lab fault, resets the TRIM mode and
  releases the second volume of `stress-races`. That suite may now start on a cached volume.

Plan 241 adds `backed-vhdx-failed-start-undone` to `vhdx-backed`, once per sector size. A
start whose cache does not fit in RAM must leave the image detached, the disk stopped and
no RAM reserved, and the next start must have every byte.

Plan 240 changes only `aggregates.json`: a median now combines repeats of exactly one
configuration. Earlier plans merged the stages of the `cache-layout` suites and the two
write-buffer variants of `sequential-resident`. Results per case were always correct.
Builds from 0.4.986.1 up to 0.4.995.1 cannot start a suite with measured cases, such as
`performance` and `write-performance`: storing the case list in the manifest failed. The
`release-performance` campaign then stops at its tenth phase.

Plan 239 changes two `ordering-faults` checks that failed for reasons outside the driver:

- After Retry, a check may wait up to 5 s for the cache to become clean, but only if
  the cache accepted a write since just before Retry (NTFS repeats its failed log
  write at that moment). Old data left without a newer write still fails at once.
- `cancel-capacity-blocked-write` repeats the cancellation until it reaches a write.
  NTFS splits a write that lies in two places on the disk into separate requests, and
  a cancellation of the original write does not reach those.

Plan 238 (`flush-order-v238`) adds two page-file checks with write ordering off, so
the suite has 30 mandatory checks. A page-file write is forwarded past the cache, so
it must not leave older cached data for its own sectors behind. `pagefile-overlap-discarded`
caches a block with a Deferred drain, writes the same sectors as a page file would,
writes everything out, frees the cache and requires the page-file data on the disk.
`pagefile-overlap-waits-for-issued` holds an older write that is already issued and
requires the page-file write to finish only after it retired. Both need Diagnostics
V37 (1,792 bytes), which appends `PageFileOverlap`: `Writes`, `DiscardedBytes` and
`Waited`. The Lab `LabPaging` ranges, which stand in for a page file, now also apply
to the forwarded path when ordering is off. An older driver fails these two checks.

Plan 237 adds the standalone `device-power` suite (stabilization R3/R3a, case
`device-power-v237`) and changes no existing case. It takes no volume argument:
`qcache developer verify --suite device-power --output <folder>`.

Plan 207 added eight paging-ordering checks to standalone `flush-order`. Plan 209 uses case `flush-order-v209`:
seed boundary, stale layout token refusal, safe bypass while an older write is held, new-range learning,
cached-write, disabled direct-write and TRIM invalidation, and zero safe overlaps. The explicit synthetic-paging
lab override keeps worker routing active while armed, including when the cache is disabled; normal inactive
pass-through is unchanged. Plan 207's last fixture had not kept routing active and failed before the new
case could complete. Invalidation snapshots are saved before assertions. Diagnostics V28 is append-only; V27 remains
the FUA layout. C: durability write/churn/verify are accepted only with the guarded system identity,
recoverable-VM opt-in, a QueueCache product label and evidence/oracles on another physical disk.
`--growth-markers` selects a distinct schema-6 C: durability workload: 2,000 markers reach an explicit
filesystem/cache checkpoint before they are deleted; their deletion-group range is recorded before cut readiness.
Post-cut verification accepts absent or exact markers only, and rejects changed or unreadable ones. This does
not force NTFS to reuse the marker clusters for page-file growth.
The retained release matrix is unchanged.
Plan 176 extended the standalone `flush-order` suite without expanding the retained matrix.
Plan 183 adds retained-version capacity, live mode-change refusal and
disable/release/reapply checks (nine total), plus the narrow `flush-order-cost`
screen. Its observer must complete the ready handshake before the worker starts,
cover the whole worker interval with no gap over two seconds, and retain all raw
samples. The retained matrix is unchanged.
Plan 184 includes the filesystem volume flush before the QueueCache lower flush
in the cost screen's durable tail, so deferred NTFS metadata is counted too.
Its power-cut writers also use fresh run-owned directories and refuse an existing
destination; later cuts preserve earlier oracles and independent durable guards.
Verification reads the directory recorded in its selected immutable oracle.
Plan 185 adds `--durable-checkpoint` to QueueCache's `compare-durability-write`:
after writing, flush the filesystem volume and then QueueCache before the durable
ready marker. The schema-3 oracle marks this stronger boundary. Post-cut
verification requires every sector of both files and all small files to match,
plus a clean scan; an old/missing/damaged byte or nonzero scan fails after the raw
classification is saved. Ordinary volatile cuts keep their classification-only
contract. The option is refused for other suites and campaigns.
Plan 186 excludes both durability writers from the general successful-run cleanup:
their fresh directories must remain for the post-cut oracle, including independent
durable guards. A plan-185 guard attempt exposed this cleanup error before any cut;
its removed data is not a prepared guard or crash result.
Plan 187 records state immediately before and after each explicit Flush. If a
healthy cache has new pending work and its accepted-write counter advanced, allow
at most three Flush calls to reach a clean observation. Pending work with no new
admission, an error or an identity change fails immediately; faults are never
retried. The cost screen includes every call in its durable tail. A plan-186
checkpoint attempt stopped with 8 KiB aged 1 ms pending and no driver error;
no cut was made and the incomplete attempt remains separate.
Plan 188 runs eleven `flush-order` checks for each of original mode 1 and
post-write-through mode 2 (22 total), including retained explicit predecessors
and held/failed successors. The equal-work cost screen compares these modes,
retains sequential and explicit-file-flush workloads, and replaces the unqualified
resident read timing control with 256 ordinary/write-through 4 KiB pairs in a
preallocated 2 MiB file. Persistent handles keep open/close work outside its timed
loop. Three order-balanced repetitions produce 18 immutable inner cases; the
runtime default stays off.
Plan 189 closes the workload's persistent writer handles after recording the
application time and before the filesystem/QueueCache durability checkpoint;
last-close metadata is therefore included in total durable time. Verification
uses a new read-only handle after cache release. A plan-188 cost attempt stopped
when fresh metadata kept arriving across its three allowed flushes. That attempt
remains incomplete; the three-attempt/error guards were not relaxed, and plan 189
uses new immutable case IDs.

For the Ceph-backed lab, retain UTC-aligned pool free space, client I/O, OSD
latency, the test VM's block counters, other guests' I/O and active/recent
backup/restore tasks. Check the actual task intervals, not just a schedule whose
timezone may differ. Keep unrelated intentionally offline pools separate from
the pool serving the VM. Flag competing work or recovery during scored windows;
do not attribute all cluster traffic to the test or silently mix affected arms.
Since plan 242, the retained correctness suites contain 95 subchecks: 22 partial
reads, 9 paging, 42 policies, 13 pressure and 9 ordering/faults. A focused
`stress-races` campaign adds its five checks, for 100 in total. Plan 173 (#19) turned
`paging-coherence/mapped-read-not-kept` into `mapped-read-kept` and added
`buffered-reread-from-ram`: a file read through Windows' file cache is kept, and after
Windows' standby memory is purged the next read comes from RAM.

**Long runs from an agent.** Start the foreground campaign command with the
harness's built-in background-task mechanism. Wait for completion, then read that
run's evidence and use `verify-completion`.

Plan 190 gives pressure runs the immutable `pressure-integrity-v190` case ID.
The existing high-watermark observations now retain dirty/in-flight, accepted and
completed bytes, lower drain/write/flush attempts, application flush/write-through
counts, errors and ordering mode before restoration. The three original failure
conditions remain strict and are reported separately. Additional accepted bytes
are distinguished from the planned file payload; missing/reset deltas stay unknown.
The workload, timing windows and trigger thresholds are unchanged.

Plan 191 gives `flush-order` the `flush-order-v191` case ID and thirteen checks per mode (26 total): an oversized
write over sealed history must exercise its quota/direct and lower flush path,
and an unmappable paging-marked write must exercise the direct fallback while
preserving its predecessor. Both verify latest bytes and an untouched neighbor
after release; unexpected faults are not retried.
The standalone QueueCache `compare-durability-write --write-through-generation2`
variant requests write-through for generation-2 unbuffered writes. It requires
ordered Fast mode, records the actual ordering mode and observed write-through
request delta, and refuses cut readiness unless at least one request per 1 MiB
write was observed. Its volatile/durable oracles use schemas 4/5; historical
ordinary-write schemas 1/3 remain distinct. Schema 5 requires the same exact-byte
and clean-scan checkpoint proof as schema 3. This option cannot be used with
campaigns, other suites or other products. It does not perform a power cut itself.

Plan 192 uses `flush-order-v192`. The new mapped fallback opens its mapping
through a stream that shares read/write/delete with the existing unbuffered
predecessor handle. The plan-191 attempt stopped on an incompatible sharing mode
before exercising this check; restoration succeeded, and that attempt stays
incomplete. Required ordering/attempt/byte assertions are unchanged.

Plan 193 changes only the `flush-order-cost` comparison arms to ordering off
(mode 0) versus the current on variant (mode 2), with `flush-order-cost-v193`
case IDs. The three equal-work workloads, three alternating repetitions,
telemetry, durable-tail timing and independent byte checks are unchanged.
This directly measures the toggle on one loaded native build; historical
release runs and the mode-1/mode-2 comparison do not substitute for it.

Plan 194 sizes that comparison to about a minute per case and uses a 2 GiB
cache. Each arm does the same work: a 4 GiB file written twice in 1 MiB writes,
25,600 new 4 KiB files each flushed, or 25,600 ordinary/write-through 4 KiB
pairs in a 200 MiB file. Each case's files are deleted after its byte check, so
the lab volume needs the sequential file plus 1 GiB free. Case IDs are
`flush-order-cost-v194`; the worker allows an hour.

Plan 195 adds lab ordering mode 3: mode 2's groups, but drain selection stops at
the frontier group and drainers wake only for work they may start. `flush-order`
(`flush-order-v195`) runs its thirteen checks for modes 1, 2 and 3 (39 total).
`flush-order-cost` (`flush-order-cost-v195`) compares mode 0, 2 and 3; each arm
takes each position once over the three repetitions (27 cases). The sequential
workload is one 1.5 GiB file in 1 MiB writes, which fits the 2 GiB cache: it
fails if any write waited for cache space, so its application time is RAM
admission. The other two workloads are unchanged. Every arm runs with
performance timing on and records lock, selection and wake-up counters at the
start, at the end of the application phase and after the durable tail. The
worker allows two hours.

Plan 196 keeps one ordering mode: value 1 is the former lab mode 3, and modes 2
and 3 are refused. `flush-order` (`flush-order-v196`) runs its thirteen checks
once, named `flush-order/<check>`; a write-through must now end its group exactly
once. `flush-order-cost` (`flush-order-cost-v225-r<repeat>-<workload>-off|on`; v196 then v203 before plan 225)
compares ordering off and on with the plan-195 workloads, alternating which arm
runs first (18 cases for three repetitions).

Plan 197 adds `flush-order-sustained` to ask whether ordering's slower write-out
matters in longer use. Each workload runs once with ordering off and once on per
repetition, alternating which goes first. `files-5min` creates 4 KiB files, each
flushed, nonstop for five minutes (time-bounded, so the arms may write different
counts); `tar-extract` and `robocopy-tree` run Windows' own `tar.exe` and
`robocopy.exe` on a prepared tree of 16,000 files (4/16/64/256 KiB, 1,328 MiB)
that the tools do not flush. Every second it records the application's progress,
unwritten bytes, waits for cache space, bookmarks and group flushes. Bytes are
checked unbuffered after cache release: every tree file, and every 64th flushed
file plus the last thousand. Case IDs are
`flush-order-sustained-v225-r<repeat>-<workload>-off|on` (v197 before plan 225); the worker allows
three hours. The file runs create up to about 840,000 files, which grows the lab
volume's NTFS file table by about 1 GiB for good. A failed run keeps its case
folder for inspection; record and remove it before the next run, or the 6 GiB
free-space check stops it. A complete two-repetition run took 2,739 s.

Plan 198 makes write ordering a per-cache setting and adds a fourteenth
`flush-order` check (`flush-order-v198`), `flush-order/per-cache-setting`: through
the same management code as the app and CLI it applies a Fast cache with ordering
on, pauses and resumes it, tries Strict with ordering (must be refused with nothing
changed), applies a configuration without an ordering choice (must keep it) and
turns it off, checking the driver's mode after each step. It never saves a
profile. Plan 199 (`flush-order-v199`) adds a last step: removing the cache must
also turn ordering off, so a later configuration without a choice does not
inherit it.

Plan 200 adds two suites for lab ordering mode 2 (#31): ordering where a sealed
group of at most 1 MiB is written with forced unit access (FUA) and needs no lower
flush. Both need a lab volume whose disk reports write-through support (the lab W:
VHDX does not; a temporary extra virtual disk does) and refuse otherwise before
measuring. `flush-order-fua` runs the driver checks in mode 2 as
`flush-order-fua/<check>`: the held predecessor must finish by forced writes, and
the two failure checks fail the forced write (lab fault 1) instead of a group
flush. Plan 201 (`flush-order-fua-v201`) leaves out the two TRIM checks (eleven
checks): they need file-level TRIM, which the lab VHDX supports but a plain virtual
SCSI disk (the only write-through-capable lab disk on the VM) refuses. Campaigns
accept only the lab-disk VHDX as lab role, so on such a disk run the suites as single
runs (`qcache developer verify T: --suite flush-order-fua`). `flush-order-fua-cost`
(`flush-order-fua-cost-v200-r<repeat>-<workload>-off|on|fua`) runs the
`flush-order-cost` workloads with off, on and mode 2, each arm once in every
position over three repetitions (27 cases). Diagnostics V27 add the groups
finished by forced writes, those writes, write-through availability and the time
in group flushes.

Plan 202 adds `flush-order-fua-sustained`: the plan-197 five-minute flushed-file,
`tar` and `robocopy` workloads with off, on and lab mode 2, rotating each arm
through each position over three repetitions (27 cases). Case IDs are
`flush-order-fua-sustained-v202-r<repeat>-<workload>-off|on|fua`.
It requires the same FUA-capable disposable disk as `flush-order-fua-cost`, a
2 GiB cache, Verifier off and the normal ordering-performance preflight. Run
it as a single suite on the temporary disk; campaign lab roles still require
a VHDX. Telemetry readiness, full coverage, durable checkpoints, post-release
byte checks and exact mode/timing restoration are unchanged.

Plan 203 flushes the filesystem before **each** bounded checkpoint attempt.
NTFS can generate more metadata during a long cache drain; flushing only before
the first attempt left the following two cache-only retries racing its lazy
writer. The three-attempt cap, refusal of faults or pending data without new
admission, telemetry and byte checks remain unchanged. Both ordering cost suites
and both sustained suites use new `v203` inner case IDs. Earlier `v200`/`v202`
and `v196`/`v197` run identities remain historical; never join their cases with
plan 203. The initial B cost run stopped at the final mode-1 checkpoint and
restored successfully; its 26 measurements are an incomplete matrix.

Plan 204 flushes the filesystem after the sustained suite's fresh resident-read
warm-up handles close, before the existing cache flush and two-second quiet wait.
A clean cache does not prove that NTFS has submitted all of its metadata. The
fresh Q1/Q8 windows still require zero lower read/write/flush attempts, misses and
drained bytes; no noisy window or fault is retried. Later churned rereads and the
six mixed workloads are unchanged. Sustained case IDs contain `sustained-v204`;
keep earlier attempts separate. This changes preparation, not driver behavior.

Plan 205 extends only the sustained fresh-read quiet observation to ten seconds.
The plan-204 focused regression still rejected 8 KiB of lower writes after its
filesystem flush; the traced repeat identified two 4 KiB System writes to Q:'s
NTFS `$LogFile` during the read window, about four seconds after preparation's
metadata writes. A cache that is clean at both ends is still refused if its
lower-I/O or drained-byte counters advanced. Every quiet attempt now records
`*-quietN-interval.json` with UTC boundaries, minimum/monotonic elapsed seconds
and its result. The five-attempt cap, strict score checks and other two-second
quiet observations are unchanged. Sustained case IDs contain `sustained-v205`;
plan-203/204 failures remain separate and do not qualify the release.

Plan 206 uses recorded system-wide Stopwatch ticks and frequency for coverage
of cache-exercise telemetry and map polls, including fresh/churned rereads.
The coordinator records `StartClock`/`EndClock` in each interval; every sample
retains its `Clock` alongside UTC. The same two-second telemetry gap limit and
map cadence plus two seconds apply. Missing/invalid clocks, unequal frequencies,
reversed samples and incomplete process coverage fail without a UTC fallback.
UTC is retained for backend correlation, including any observed clock changes.
Sustained IDs contain `sustained-v206`; other affected exercise IDs contain
`exercise-v206`. Recall and other suites keep their existing coverage contracts.
Do not reinterpret old incomplete runs using inferred monotonic boundaries.

## 4. Suites

`qcache developer verify --help` lists every suite with its requirements. The
ones in use:

| Suite | What it checks | Notes |
|---|---|---|
| `quick` | File integrity through the cache | Default; no DiskSpd |
| `policies`, `pressure` | Sector edge cases, each policy, drain/age/watermark/backpressure, disk bytes afterwards. Files whose requests must not cross an extent boundary (parallel copies, foreground-background) reserve their whole allocation first since plan 170, and are refused if they still split | No DiskSpd |
| `checkpoint-reuse` | Plan 177: two owned 128 MiB image-in-RAM fixtures (dynamic/512-byte sectors and fixed/4K sectors). Warm up two full checkpoints, save a small change into the older candidate, require fewer payload bytes and complete logical read-back, hash the protected current/original containers, corrupt fingerprints to require full fallback, then reload and check payload/guard bytes. Plan 179 adds dynamic growth (80 MiB) to require full fallback before mutation when a changed block is unallocated; unchanged sparse blocks remain eligible. Plan 180 commits a user export with an automatic-looking name and requires unchanged bytes after two later saves. Nine checks across the two fixtures. Since plan 181, `--budget-mib` sets each owned image's RAM size (128..2048 MiB); use 128 for a short correctness check or 1024 for a larger save observation. The chosen size is retained in the manifest and record. Plan 182 fills half of images at least 1024 MiB with deterministic nonzero existing data before the saves, hashes it and checks it after committed reload; plan 181 larger fixtures were mostly empty. A direct non-OS NTFS host with its cache paused can be used for the larger standalone suite; allow space for the retained source, checkpoints and exports. Plan 178 preserves transaction/I/O evidence in a separate `*.reply.json.trace.json`, alongside the worker's final checks. Records save times and I/O; Verifier times are correctness evidence, not a speed verdict | Narrow `experiment` on the NTFS lab role; preserves unrelated managed disks. Full source/candidate verification remains mandatory |
| `flush-order` | Plan 238 adds two page-file overlap checks with ordering off. Plan 236 probes file-level TRIM first and adds V36 evidence for failed lower TRIMs. Plan 223: nineteen ordering checks plus nine paging-ordering checks, adding a shadow copy whose preparation must wait for earlier groups off the request worker. Plans 221/222: eighteen, adding copy offload that an enabled cache must refuse at once without draining. Plan 219: seventeen ordering checks plus nine paging-ordering checks, adding page-file preparation and data-set notifications that must pass a held group without draining, and a first write into a new page-file range that must wait for it off the request worker. Plans 217/218: sixteen ordering checks plus the paging-ordering checks, adding an explicit flush that must leave a later write and read moving while it waits for a held group. Plan 216: fifteen, adding a TRIM that must complete while an earlier group is held. Plan 198: fourteen checks with ordering on, including the per-cache setting (plan 196 had thirteen; plan 195 ran them for modes 1/2/3, plan 188 had eleven per mode 1/2). Sealed overwrite versions with zero lower-I/O admission; two-drainer held predecessors; failed flush/Retry; isolated write-through, preserved explicit predecessor and held/failed post-write-through successor; queued TRIM behind a held group and a sealed predecessor, synchronous TRIM; 8 MiB retained-version capacity; live mode-change refusal; disable/release/reapply. Separate blocking handle, exact diagnostics and hook restoration; deliberate faults accounted for | Disposable non-OS NTFS with file-level TRIM (lab VHDX). Use at least a V29 (plan-216) driver for the TRIM checks (value 1 is the single ordering mode). Default ordering stays off. Correctness only; not power-cut qualification |
| `flush-order-cost` | Plan 196: ordering off (0) and on (1), alternating which runs first over three repeats. Fixed 2 GiB Fast/Eager, 1024 KiB x4: one 1.5 GiB file in 1 MiB writes that must fit the cache (no wait for cache space), 25,600 fresh 4 KiB files each explicitly flushed, and 25,600 ordinary/write-through 4 KiB pairs. Use `--budget-mib 2048 --repeats 3`; 18 unique inner cases, about 15 minutes (plan 195's 27 cases took 1,181 s; the on-disk tail depends on the storage backend). Records time into the cache (application) and total time until everything is on disk (writer close, volume flush, QueueCache checkpoint), UTC intervals, state/diagnostics, performance counters with timing on (start, end of application phase, end) and independent unbuffered read-only byte checks after release. Full plan order/count mandatory. Verifier off and Windows up 15 minutes. Fixed-work Q1 comparison, not peak throughput or a complete release verdict | Narrow `experiment` on NTFS lab role; pause backing Q: cache. Owns fresh files, deletes each case after its byte check, restores mode, timing and cache and rejects incomplete matrices. No DiskSpd |
| `flush-order-fua`, `flush-order-fua-cost` | Plan 201, lab mode 2 (#31): the eleven non-TRIM driver checks with forced-unit-access small groups; and the `flush-order-cost` workloads with off, on and mode 2 (27 cases for `--repeats 3`, `--budget-mib 2048`, Verifier off, warm boot) | Single run on a disposable non-OS NTFS volume whose disk reports write-through (FUA) support (campaigns require the lab VHDX, which does not); else the suite refuses before any case. No DiskSpd |
| `flush-order-fua-sustained` | Plan 202: off, on and lab mode 2, five-minute flushed files and Windows tar/robocopy; three rotated repetitions, 27 cases | Single run, disposable non-OS NTFS disk reporting FUA support; `--budget-mib 2048 --repeats 3`, Verifier off, warm boot; no DiskSpd |
| `flush-order-sustained` | Plan 197: ordering off and on, alternating which runs first. Fixed 2 GiB Fast/Eager, 1024 KiB x4: five minutes of new 4 KiB files each explicitly flushed, Windows `tar.exe` extracting and `robocopy.exe` copying a 16,000-file 1,328 MiB tree. Per-second progress and cache samples (unwritten bytes, waits for cache space, bookmarks, group flushes), time into the cache and until everything is on disk, lock/selection timing on, unbuffered byte checks after release (all tree files; every 64th flushed file and the last thousand). Use `--budget-mib 2048 --repeats 1` or `2` (about 25 minutes per repetition). Verifier off and Windows up 15 minutes. Time-bounded file run: compares behavior over time, not equal work | Narrow `experiment` on NTFS lab role; pause backing Q: cache. Needs 6 GiB free on the lab volume; deletes each case's files after its byte check, restores mode, timing and cache and rejects incomplete matrices. No DiskSpd |
| `disable-retry` | Plan 231, `disable-retry-v231-write` and `disable-retry-v231-flush`. Enabled Retry retains the seed writes. With both clean pools populated, fail Disable on a deferred drain write (lab fault 1) or the lower flush (3). Retry must persist pending bytes and empty the paused cache. Wait for direct routing, overwrite one sector while paused, issue plain Enable, read the block, change its neighbor and compare all 12 KiB after Disable. Inspect the worker's `.fault.json`, `.retry.json` and `.bytes.json` evidence. | Standalone on disposable non-OS NTFS with a Lab driver, 512-byte logical sectors and clusters in 4 KiB multiples. 4Kn reports SKIP. No DiskSpd or case filter. |
| `device-power` | Plan 237 (R3/R3a), case `device-power-v237`. The run creates a root-enumerated 1 MiB Lab RAM device (`ROOT\QueueCachePowerLab`), installs `qcpowerlab` on it with the cache filter as its upper filter, and asks the power manager for D3 and D0 on it while Windows stays awake. `healthy`: one 4 KiB write admitted to a Deferred Fast cache; the device must receive the drain write, then the flush, then D3; D0 enables the cache again. `failed-drain-outstanding-write`: two 512-byte runs of one block and a full block on a second drainer; the device holds the first run and fails the other block while it is held, keeps the run held 5 s, then releases it. D3 must arrive after the held run and the second run (512 bytes at 0x4400, the device's last write), with no write outstanding and no flush; the cache stays faulted with the failed block in RAM through D0, and Retry writes it. Both cases read the device's bytes back after release. The run then removes the device, its staged package and its service; restoration requires none to remain. Inspect `*.healthy.*.json`, `*.failed-drain.*.json` (`held.json` is the sample at the end of the hold) and `restored.json`. | **Lab package only**, installed with `/TRUSTTESTCERTIFICATE` so Windows installs the test-signed device package without a prompt. Supported registration (class coverage, no DiagnosticMode). No volume, DiskSpd or case filter; one run per PC. A device whose cache does not settle stays installed for inspection; the next run removes it once its cache is clean. |
| `paging-coherence`, `partial-read-accounting`, `ordering-faults` | Mapped/paging coherence, partly cached reads (plan 126: 16 simultaneous cold/partial readers with byte and pin-retirement checks), write ordering under injected lower failures | In every campaign; `ordering-faults` runs last |
| `parallel-copies` | Plan 165 diagnostic: the `policies` parallel-copies case alone (four 1 MiB rewriters with read-back, two concurrent readers, Eager, parallelism 2) for `--duration-seconds` per case, alternating 2048 KiB (the default since plan 164) and 1024 KiB batches over `--repeats`. A failing read names the pass each 4 KiB chunk matches, which tells torn, stale and zeroed reads apart. Since plan 166, `policies` and this suite write under the run's work directory (removed after a completed run, not the volume root), and `parallel-copies` and `foreground-background` recreate a file whose extent boundary would split one of their requests: a split request reaches the volume as several, which nothing makes atomic or keeps on the caller's thread. A file that stays split fails the case | Lab NTFS volume |
| `volumes`, `trim-cache` | Several volumes on one disk; since plan 172 `volume-detach`, a new 1 GiB VHDX of its own with 64 MiB of pending Fast writes, detached and attached again: the file must be intact and the removal logged as event 2, not 1 (#21); TRIM (plan 160 adds `trim-cache/eager-unrelated-not-awaited` and `eager-overlap-awaited`: with background Eager draining and a 2 s lab delay per batch, a TRIM outside the in-flight batches returns within 1 s with no write landing meanwhile, and one inside them returns only after a write landed. An explicit flush holds the ordered request path, so `during-drain` queues its TRIM behind the whole flush. Plan 162 runs those five checks with `lab-trim-mode` 0 and again with 3 (index lookup + asynchronous lower TRIM, suffix `-async`), then `async-request-path-free` (another file's rewrite and read finish within 1 s while a TRIM is held 2 s) and, since plan 163, `async-eager-ordering`. Under Eager with a TRIM held 2 s, another file's rewrite drains while the TRIM is outstanding, and a queued rewrite of the held range ends on the disk exactly. NTFS normally keeps that rewrite until the TRIM completes, so the check reports whether the fence path was reached; a rewrite completed during the TRIM must stay dirty. The plan-162 `async-fence` check assumed the rewrite reached the cache at once and failed against NTFS's ordering. 12 checks; the original mode is restored. Since plan 164 the Eager TRIM checks pin 1024 KiB × 4, so that only the file's first 4 MiB is in flight) | Lab VHDX volume |
| `stress-races` | Both lab NTFS volumes at once under concurrent writers of 4 KiB to 4 MiB, cancelled overlapped I/O, cache flush/resize/teardown/drop/delay/allocation faults, refused settings and RAM disk churn; then fault and Retry at drain parallelism 1, 2 and 4; every byte read back. Plan 128 flushes filesystem metadata before fault injection and after retry, and requires retained-byte drainage plus a clean result. Since plan 167, a churn RAM-disk creation that the RAM headroom guard refuses (on a 16 GiB VM the previous disk's 2 GiB may not have returned yet) is retried and counted; fewer than two completed cycles still fails | Lab VHDX; `--soak-seconds` (default 240); run under Driver Verifier and without |
| `managed-provider`, `ram-disk`, `vhdx-backed`, `image-in-ram`, `managed-cli`, `managed-broker-restart`, `managed-lifecycle-*` | Managed disk creation, checkpoints, broker restart and restart lifecycle. `managed-lifecycle-*` needs an empty virtual-disk list, a host volume off the Windows disk and an `--output` folder on another disk that only administrators can change (the [image folder rule](MANAGED_DISKS.md)) | Owned fixtures only |
| `disk-removal`, `disk-removal-windows` | Eject with pending writes, reconnect | Disposable disk identity required |
| `system-paging-ordering` | Plan 212 (`system-paging-ordering-v212`): guarded C:, 2 GiB ordered Fast cache, seeded paging extents, two-minute locked-memory + 4 GiB pager workload, writer capped at two flushed writes/s and heartbeat. The observer alone has a recorded/restored 64 MiB hard working set minimum; workload processes retain ordinary paging. Each writer pass changes its byte patterns; at least all 128 initial files must be replaced | Explicit system identity/VM opt-in and output on another physical disk; observe safe bypasses while earlier saves are pending, zero safe overlaps, heartbeat ≤2 s, and verify each file's last acknowledged generation on the lower disk after release. Independent restoration preserves original saved profiles. Plan 207's identical rewrite patterns could not prove the new writes persisted. Plan 208's unbounded writer saturated the artificial 100 ms drain delay and stalled during a new paging range's full boundary; it remains failed evidence. The bounded rate preserves pressure, duration, coverage, heartbeat and latest-byte criteria; it does not qualify paging under a saturated flush backlog. |
| `system-ordering-drain` | Plan 213 (`system-ordering-drain-v213`): focused guarded C: diagnosis, 2 GiB ordered Fast/Eager 2048 KiB × 8, five minutes of fresh flushed 4 KiB files, explicit cache flush and owned-payload deletion. Detailed queue timing is on. Separate 200 ms telemetry and 100 ms heartbeat workers both remain active through flush and cleanup | Explicit system identity/VM opt-in, off-disk results, NTFS with 6 GiB free, Verifier off, normal priority and 15 minutes uptime. Ready handshakes, full monotonic coverage and ≤2 s gaps apply to both observers; raw records and both coverage failures are retained. Original cache/options, saved profiles and timing restore independently. No reset, delay/fault hooks or off/on cost verdict; this diagnoses the final-write-out gap without changing the bounded paging workload. |
| `system-paging-ordering-drain` | Plan 214 (`system-paging-ordering-drain-v214`): the final-write-out diagnostic preceded by five minutes of locked available RAM minus 1 GiB and a 4 GiB active pager. Both independent monitors run through allocation, pressure, writing, cache flush and deletion, with recorded/restored 64 MiB working set minimums | Same guarded C: identity and performance conditions. Records readiness, requested/allocated memory, active pager walks, phase clocks and actual page-file writes before the flushed-file phase. Both observers retain the unchanged two-second full-interval limit. Diagnostic only; separate case identity and no change to the bounded `system-paging-ordering-v212` fixture. The generic owned heartbeat accepts a validated stop-controlled duration up to four hours; the diagnostic uses one hour and stops/joins it on completion. |
| `system-paging-recognition` | Plan 234, guarded C: with drop-clean, observe-only page-file extents, bounded memory pressure and ten process launches. Check sampled dispatch misses, unflagged split overlaps, bypass counts (or ordered routing), program hashes and process exits. Report live paging write admissions separately. Case limit 300 s | Explicit system identity and VM opt-in, output on another physical disk, Driver Verifier on |
| `app-write-profile` | Plan 234, fresh 1 GiB Fast cache (Idle 60 s, age 1 h). Write 256 MiB per mode (buffered close, buffered flush, mapped flush). Check the 90% aggregate RAM threshold per mode, paging admission counts by source, nonpaged pool and every file byte after release. Report settlement and lower writes separately | Non-OS NTFS lab volume (Q:), no DiskSpd. Verifier off for timing comparisons |
| `system-*` | Guarded checks on the OS disk | Explicit acknowledgement and off-disk output |
| `write-performance` | 72 fitting-file write cases: random 4K Q1/Q32, sequential 1M Q1/Q8, Off/Eager/Idle, timing off/on | `--budget-mib 2048`; ~35-55 min |
| `cache-recall`, `cache-sustained`, `cache-map-cost`, `cache-concurrency` | Read recall, long mixed use with byte oracles, map polling cost, concurrent streams. Plan 129 primes the write profile before RAM-only write counters start; the scored window still requires zero lower I/O | `cache-sustained` defaults to a 30-minute soak |
| `shared-block-writes` | The fourth case measures Deferred Fast admission (R2d, plan 235), described below. The three plan 228 races are `shared-block-writes-v228-fast`, `-strict` and `-ordered-fast` (ordering on, the large write write-through so it seals its group). Each owns four new one-extent 1 MiB files and, with product-default Eager draining, races a large unbuffered write against a 512-byte write up to 512 times (60 s cap, at least 128 pairs) per pattern: a whole-block 256 KiB control beside the next block; 256 KiB + 512 bytes whose last 4 KiB block (trailing edge) or first block (leading edge) it covers only partly, with the 512-byte write in another sector of that block; and the trailing edge after a third sector of the block was written (partly valid block). The 512-byte write starts 0–90 µs after the large one. Every byte of the file (including the untouched sectors of the shared block and the guards) is compared through the cache after each pair, again after an explicit cache flush and drop-clean (read from the disk) and after disable; final expected and disk bytes are kept. Counters per pattern: no partial-edge write copy may be offloaded (`CopyOffloadWrites` unchanged, checked after every pair, so an older driver stops at its first offloaded pair) while the control's are; the cache accepted every written byte; Fast admission forwarded no original write; ordered Fast sealed a group per large write. Reports how often both requests were outstanding together; that is submission overlap, not a proven kernel interleaving. About 1–5 minutes | Non-OS NTFS volume with 512-byte logical sectors and clusters of 4 KiB multiples (Q:); a 4Kn volume reports SKIP (not applicable), never PASS. No DiskSpd or case filter; standalone, not in a campaign. The flush is bounded at 120 s |
| `ram-read-reference` | RAM-disk Direct and Standard reads, 1M and 4K, one and four threads. Since plan 168 each owned 2 GiB disk waits up to 60 s for RAM headroom first, because the previous disk's memory can still be returning to Windows after its stop | Product default |
| `ram-read-async` | Same-build off/adaptive comparison of asynchronous split reads, 18 windows | Prints a screen verdict |
| `ram-read-async-lifecycle` | Verified overlapped reads, the in-flight cap, ending Direct access under load | Correctness only |
| `ram-write-reference` | RAM-disk 1M writes from one and four programs, plus copies into and out of cold memory without the driver | Tells the machine's copy limit from the driver's |
| `ram-reset` | Plan 232 (R4a), case `ram-reset-v232`. On an owned unpartitioned 96 MiB Standard RAM disk, `executing-write` holds a 128 KiB worker after 16 KiB, resets the bus and writes an overlapping 4 KiB. It checks the prefix, new bytes and unchanged tail after interruption but before completion. It then requires a separate full retry and balanced counts. The Lab hold expires after ten seconds. `control` compares admissions with 3 seconds of verified 1 MiB writes, four writers per processor up to 64. `resets-under-load` uses up to 16 bus resets then 16 break-reservation controls under the same load, checking every write. `queued-writes-reset` requires a positive count of writes taken off the queue by reset. Extra admissions alone cannot prove this. `after-reset` checks distinct patterns after 200 ms and Freeze/Thaw. `teardown` checks removal and exact reservation return. A writer still outstanding after 60 seconds or Freeze not done in 30 seconds stops teardown for inspection. | **Lab only. Dedicated, empty RAM disk adapter required.** Both controls can reset the whole bus. Keep other creators and automount jobs stopped throughout. The runner enumerates all provider slots before creation, after publication and immediately before each control. Even an unpublished second disk, a changed identity or an uncertain SCSI address stops the run. Enumeration cannot lock out concurrent creation. Standalone under Driver Verifier, no DiskSpd or case filter. Inspect `*.reset.json` for holds, admissions and detached counts. |
| `cache-read-reference` | Cached 1M reads from one and four programs, with lock and queue time per read | Attribution only |
| `cache-read-misses` | Same-build flags 7/15, cold 4K Q32 and 1M Q8 on a file twice the cache plus fully cached controls; three alternated repetitions (24 windows), plan 127 | Reports throughput, p99 and worst-read latency; restores original flags |
| `tree-decision` | Same-build 40,000-file / 1.2 GiB create-copy-read-hash-delete workload; cache-off and flags 7/15 at 256 KiB × 2 / 1024 KiB × 4, three rotated repetitions | Timing OFF, Idle draining, byte/hash oracle, disk-idle settles, per-phase system-cache memory and lower-I/O attempt snapshots; collection only, about 1–2 hours |
| `read-tail-decision` | Fixed 100,000-operation cold-random 4 KiB Q32, resident-random 4 KiB Q32, resident-sequential 1 MiB Q8 and fitting foreground-write 4 KiB Q32; flags 7/15 in three rotated repetitions (24 cases) | Timing OFF; per-operation p50/p99/p99.9/max and exact >50/100/250/500 ms counts, lower-I/O snapshots, resident warm-up and durable write-byte oracle after a stable clean-cache wait; collection only |
| `drain-flush-decision` | Explicit cache Flush of a deterministic 512 MiB dirty seed at 256 KiB × 2 and 1024 KiB × 4, three alternated pairs (6 cases) | Timing OFF; owned control worker ready/start handshake; duration starts immediately before the Flush call; drain batches/bytes, lower write/flush attempts and persisted-byte oracle; collection only |
| `cache-allocation` | Plan 152: 1/15/16/17/63/64/65 MiB caches, Fast and Strict, 2 MiB × 8 settings | Fourteen reservation-bound checks with live reads, explicit flushes and unbuffered bypassed byte oracles; correctness only. |
| `drain-lock-diagnostic` | Plan 151: cached 1 MiB Q8 and uncached random 4 KiB Q1 reads, alone/with an Eager sequential writer, 2 MiB batches with 4/8 drainers, timing off/on, three reversed-order repetitions (48 windows) | Exactly `--budget-mib 2048 --repeats 3 --duration-seconds 6 --diskspd <same binary>`; 4m48s scored reads plus setup/settling/drainage. Cached cases use Automatic 50% writes; disk-read cases use Fixed 100% writes (zero read admission). Pure hit/miss paths, >=75% loaded-window pending observations, telemetry readiness/coverage and original-state restoration required. Global lock timings cover the reader process envelope and all callers; summed drainer waits can exceed wall time. Timing-on is diagnostic; timing-off is the performance score. Plan 160: a standalone window that saw background writes (file-system metadata, TRIM) is never scored; it is kept as `<case>-noisy.json` and remeasured as `<case>-retry<n>`, at most three attempts, and the case's evidence lists those attempts. Any other failure, or noise in all three, stops the run. Collection only; no lock/default change or correctness qualification. |
| `cache-read-bookkeeping` | Same-build comparison of cached read bookkeeping (copy flags 11 and 15; 3 and 7 before plan 125) | Prints a screen verdict |
| `sequential-resident`, `drain-decision`, `flush-interference`, `performance`, `full` | Older focused performance matrices; `drain-decision` compares drain batch 256/1024 KiB x parallelism 1/2/4 (plan 125) | Use when the area changes |
| `cache-layout*`, `caller-backoff`, `priority-cost`, `priority-affinity`, `ram-read-scheduling`, `ram-read-coordination`, `ram-read-attribution` | Concluded comparisons and diagnostics | Results are in the findings; rerun only for a new question |
| `compare-ram`, `compare-cache`, `compare-cache-cold`, `compare-durability-write`/`-churn`/`-verify`, `compare-snapshot` | Other products against QueueCache: see below | `--product` required; no QueueCache controls |
| `compare-drain` | Two fixed new-file workloads through explicit product drain; three repeats, two median/range rows per provider | Explicit `--provider`, `--product`, `--budget-mib 2048 --repeats 3`; no DiskSpd. Not with write ordering on: its preflight needs zero pending bytes after an explicit flush, which an ordered flush does not wait for (plan 217); use `flush-order-cost` |
| `compare-drain-sustained` | Plan 158: one new 8 GiB file (four times the cache) through explicit product drain; three repeats | Same options as `compare-drain`; at least 12 GiB free |
| `compare-drain-read` | Plan 161: a 4 KiB random Q1 reader on an uncached 8 GiB file, alone and 12 s after a sequential 1 MiB Q8 writer began keeping the product's 2 GiB cache full; three alternating alone/loaded pairs | Same provider options as `compare-drain` plus `--diskspd`; at least 20 GiB free. Loaded windows need pending data at both reader boundaries and ≥64 MiB written to the disk; alone windows ≤16 MiB |

**Paging evidence (plan 234).** For each application mode compare volume-wide
accepted bytes with 241,591,911 bytes (90% rounded up). The separate 60 s
settlement target is 256 MiB of estimated arrivals (accepted plus paging write
bytes minus admitted paging bytes). A timeout can meet the RAM threshold.
Delayed writes and unrelated traffic can raise either total above the file size.
Check the recorded elapsed time, timeout and observed bytes even on PASS.
Diagnostics bracket each state read with unchanged paging byte and admission
counters. Retry unstable samples at 10 ms intervals within 5 s for the baseline
or the settlement deadline for polls. Require the four V35 source deltas to sum
to the paging admission count delta in each mode.

On C: verify the registered range count at both endpoints. The miss counter
samples only paging-flagged reads and writes with valid ranges, a usable file
object at or below APC_LEVEL and overlap with the registered snapshot.
Unflagged children of paging requests have a separate overlap check. Neither
check covers every unknown origin or a later change in extents. Outside-reference
recognitions cannot establish growth or its absence. System counters are read
individually under live traffic. Compare the reported admission and source
intervals descriptively, without assuming matching endpoints or per-file identity.

**Isolated Fast admission (R2d).** After the three Eager races,
`shared-block-writes-v235-fast-admission` uses one new single-extent file,
a 256 MiB Fast cache with ordering off and Deferred draining (one-hour age).
The worker keeps one unbuffered handle open and writes the bitwise inverse of
the measured pattern once over the exact 256 KiB + 512 byte trailing-edge range.
It flushes the file, volume and QueueCache in order, then drops clean blocks. Inspect
`*.fast-admission.setup.json` for the warm-up and post-drop baseline. Any
occupied slot, dirty byte or in-flight byte stops the case before submission.
Fresh state and diagnostics snapshots bracket one prepared overwrite without
retries. Inspect
`*.fast-admission.before-readback.json` for the same healthy, routed cache,
initially empty, with exactly 262,656 bytes newly accepted and dirty in 65
slots and none in flight. Lower read, write and flush attempts must stay
unchanged, as must every read and write source (including paging and generated
writes), allocation retries, TRIM requests and ordered submissions, throttle
waits and offloaded write copies. Missing or regressing counters and interfering
traffic fail the check. Only then does the worker compare all bytes through
the cache, after flush and drop-clean, and after disable. The Eager windows
include reads and background writes and cannot establish this result.

In `shared-block-writes`, the 60 s phase limit stops new pairs. Each started
pair joins both writers before releasing the barrier or native buffers, even
on failure. A stuck write is bounded by the existing worker process timeout.
For a timeout, check the recorded worker exit and restoration in the run log
before accepting recovery.

**Comparisons with other products** (plan 121). The `compare-*` suites measure any RAM
disk or cached volume the same way, without QueueCache's own controls, hooks or
telemetry. The opt-in QueueCache-only `--durable-checkpoint` variant additionally
flushes the filesystem and QueueCache; it is a durability check, not an identical
cross-product comparison. Their workloads, provider options and rules are in
[comparison: running a comparison](COMPARISON.md#running-a-comparison).

DiskSpd: Microsoft DiskSpd (`amd64\diskspd.exe`) or CrystalDiskMark's bundled
`CdmResource\DiskSpd\DiskSpd64.exe`, both in XML mode. Keep the same binary
(the manifest records its hash) when comparing.

### RAM disk worker ownership (R16)

On an isolated Debug VM under Driver Verifier, use a kernel debugger to check
three adapter starts. Let all workers start, then on separate starts take the
creation failure branch **before** the first and then the second
`PsCreateSystemThread` call in `StartWorkers`. Never skip accounting for a
created thread. Expect the requested count, zero and one respectively. Check
that each successful create has a matching kernel handle in the counted slots.

Run `ram-disk` for each case. After restoration with no disks left, observe
actual adapter removal in `FreeAdapter` (deleting a disk alone leaves the
workers running). Check that idle workers wake, every created handle is
waited on and closed once, and no handle remains before split storage is
released. Record any cases where the debugger could not force partial startup
or observe teardown as unverified. No driver fault control covers this path.

## 5. Reading results

Wait for `FINISHED.txt` (a missing marker means interrupted or still running),
then read the run folder:

| File | Meaning |
|---|---|
| `status.json` | `COMPLETED`, `INCOMPLETE`, `CANCELLED` or `RESTORATION_FAILED`, with the failure |
| `SUMMARY.md`, `results.json` | Per case: `PASS` is a correctness check; `MEASURED` means a score was collected, **not** that it is fast enough |
| `run.log` | The timestamped console progress |
| `manifest.json`, `recovery.json` | Plan, options, expected cases, identities; the settings to restore |
| `restoration.json` / `restored.json` | Independent restoration result |
| per-case `*-before/after.json`, `*.score.json`, `*-telemetry.jsonl`, `*-interval.json`, raw DiskSpd output | The evidence behind each number |

Current contracts (plan 149):

- **Telemetry (plans 130/131):** an owned thread samples every 200 ms, separately
  from persistence, with a bounded 256-sample buffer. The first persisted sample
  publishes readiness; completion waits for every sample to persist. Cover the
  full process interval with no gap over two seconds. Buffer overflow, a real
  coverage gap or missing counters fails collection; timestamps are never filled.
  Per-stage timings distinguish collection delay from serialization/persistence.
  Plan 211 moves stop-file polling to the persistence callback: metadata lookup
  can itself wait for disk under memory pressure. Sampling reads a published
  stop flag and still records a trailing sample. `StopFileMilliseconds` is zero
  for the sampling path; `PreviousStopFileMilliseconds` records the previous
  persister's actual poll (null before one completed). The cadence, bounded
  buffer, readiness, full coverage and two-second gap limit are unchanged.
  Plan 212 protects only the `system-paging-ordering` telemetry process with a
  64 MiB hard working set minimum before readiness. `*.residency.json` records
  original, applied and restored limits; missing or mismatched read-back fails.
  Existing hard maximums are preserved or refused, and original enforcement is
  restored on normal/error exits. This keeps the observer itself from being
  aggressively trimmed during the explicit RAM-pressure workload; it does not
  pin workload memory beyond the existing pressure allocation. Cadence, sample
  coverage, heartbeat and byte checks are unchanged. The distinct case ID keeps
  earlier failures separate. The bounded fixture passed on 0.4.900.1; it does
  not resolve paging latency behind a large flush backlog.
  A separate cost attempt on that package still lost 234 s of observation
  during final write-out. Validate coverage through cleanup; a healthy earlier
  heartbeat or completed workload cannot substitute for missing tail samples.
  Plan 214 queue timing records control input length in `LastSelectionLength`;
  for a storage dataset control with a complete buffered header,
  `LastSelectionOffset` holds its action instead of a data offset. Decode it
  only for that control and an adequate input length; the shared IOCTL also
  carries actions other than TRIM. This adds evidence, not a new bypass.
- **Drain completion (plan 132):** `drain-decision` allows 300 seconds for process
  completion because an explicit flush may hold the final I/O beyond the unchanged
  score window. Full-process telemetry and independent restoration still apply.
- **Copy flags (plan 133):** capture, restore and read back the exact original
  value, including zero. Legacy read-miss recovery may use its recorded
  `copy-flags-original.json` only when identity/generation/configuration match.
  Missing original evidence or wrong readback cannot produce RESTORED.
- **File tree (plan 134):** five arms, three rotated repetitions, exact file/byte
  counts and hashes, disk-idle settles, system-cache memory and lower-I/O attempts.
  A `--case-filter` selection is diagnostic, not a complete matrix. To attribute
  scanning costs, use Defender's performance recorder/report and process CPU;
  keep the documented environment fixed across arms. Findings belong in
  [performance findings](PERFORMANCE.md).
- **Equal-work tails (plans 135/140/141):** 100,000 operations per case, exact
  latency samples/threshold counts, cold and resident controls, and deterministic
  foreground-write content checks after flush/eviction. Before each start and
  write oracle, require two clean seconds with unchanged lower-I/O counters,
  allowing at most five recorded attempts. Timing OFF; no DiskSpd or case filter.
- **Explicit drain (plans 137/142/146):** three alternated pairs of 256 KiB × 2
  versus 1024 KiB × 4, each with a deterministic 512 MiB dirty seed. An owned
  worker is ready before release and times the Flush call itself. Timing stays
  OFF; require seed, lower-I/O, health, clean-end and byte-oracle evidence. The
  byte oracle follows cache Disable, an additional control that must remain
  visible when judging durability. Plan 146 removed the ineffective held-handle
  trial. The disabled-baseline repeat is incomplete; do not aggregate its samples.

```powershell
qcache developer verify Q: --suite tree-decision --budget-mib 2048 --repeats 3 --output C:\QCResults\tree-decision
qcache developer verify Q: --suite read-tail-decision --budget-mib 2048 --repeats 3 --preparation-flush-seconds 900 --output C:\QCResults\read-tail-decision
qcache developer verify Q: --suite drain-flush-decision --budget-mib 2048 --repeats 3 --preparation-flush-seconds 900 --output C:\QCResults\drain-flush-decision
```

These suites collect evidence, not a performance verdict or latency SLA. Compare
all paired repetitions, raw samples/counters and content checks. Read-tail's
scattered write oracle took 251–258 seconds on slow storage, hence the larger
preparation deadline above. `drain-flush-summary.md` requires all six cases;
partial runs cannot produce an accepted aggregate.

There is no maintained foreground-overlap or Strict-impact suite: both failed
their seed contracts and were removed. Reasons and run identities remain in
[performance findings](PERFORMANCE.md).

A campaign folder holds one child run per phase plus `completion.json`.
When copying a campaign from Windows, verify every file against a guest-side
SHA-256 manifest. A plain recursive SFTP copy omitted long case filenames in the
nested campaign output while returning success. Archive using Windows extended
paths (`\\?\`) and verify the archive entries/hashes after extraction; a
successful transfer exit alone does not prove that the evidence is complete.

`qcache developer verify-status <run>` and `verify-completion <campaign>` read a
run without touching the driver. Never combine incomplete repetitions into a
result. If restoration fails, stop: check the recorded owned processes have
exited, then run `qcache developer verify-recover <run>`, which refuses an
identity mismatch or a live owned process. The runner never formats, reboots or
deletes test data on its own.
Recovery preserves the original manifest's suite and budget: guarded suites that
temporarily change C:'s cache use ordinary cache restoration, including an originally
enabled profile; image-only suites use their disabled/released system baseline.
Missing or invalid recorded suite/budget fields are rejected instead of supplying
constructor defaults.
Restoring ordering waits up to five seconds only for ERROR_BUSY on the same healthy,
disabled, empty cache. Faults, changed identity/error counts and other errors stop
immediately. A successful recovery writes a separate recovery result; the failed
run's original completion and case records stay unchanged.

## 6. Deciding whether a change is faster

1. Add the change behind a runtime switch so old and new run on **the same
   build**; compare them in the smallest suite that covers the change.
2. Alternate old/new order across at least three repetitions, same DiskSpd binary,
   diagnostics and tracing off.
3. Accept when the target improves by at least 5%, every pair improves and the new
   range sits above the old one; investigate any repeatable loss of 3% or more in
   a control. One pre-declared fix is allowed; otherwise remove the change.
4. Check correctness of the new path (Driver Verifier, byte checks), then run
   `release-performance` once on the final build.

Do not judge a change by comparing with a different day's run: shared VM storage
and Windows background work move results. `ram-read-async` is the worked example
([findings](PERFORMANCE.md#ram-disk-asynchronous-split-reads-accepted-pr-9)).

## 7. README benchmark (CrystalDiskMark)

The README's performance table and the `cdm-cache.png` / `cdm-ram-disk.png`
screenshots come from real CrystalDiskMark 9.0.3 runs on the test VM.

**Current README figures.** Default test (1 GiB, 5 passes), the better of two clean
runs per column. Both Q: columns: QueueCache 0.4.687.1 (2026-10-15 UTC),
Defender/Search disabled, Fast with that release's Idle drain, 1024 KiB batches and
four drainers, measured in one session without a restart in between (the drive's
speed on this shared network storage varies). The paused column keeps QueueCache's
filter loaded. RAM disk: QueueCache 0.4.583.1 (2026-10-11), re-measured after RAM-disk
reads became asynchronous (SEQ1M Q8T1 read was 25,353 MB/s before). New caches now
default to Eager draining with 2 MiB batches and eight drainers; the cache columns
have not been re-measured with that default.

**Setup.** Installed release, Verifier off, the pre-run checklist above, Balanced
power plan. Cache column: `qcache policy apply Q: --budget-mib 2048
--accept-volatile-flush` and `qcache policy drop-clean Q:` before each run. RAM
disk column: `qcache disk create --mode ram --size-mib 4096 --letter T`, removed
afterwards with `qcache disk stop <id> --discard` and `qcache disk remove <id>`.
Without-cache column: `qcache policy pause Q:` (then `resume`). CrystalDiskMark
defaults (5 passes, 1 GiB, MB/s), Default theme, Theme → Zoom → 150%, a one-line
comment such as `QueueCache RAM disk T: (4 GiB)`. Run **All** twice per column and
keep the faster run; measure the columns you change in one session and note the
version in the README.

**Driving it remotely.** CrystalDiskMark must run in the signed-in user's session:
start it from a scheduled task for that user with `-RunLevel Highest` and
**`New-ScheduledTaskSettingsSet -Priority 4`** (normal priority; the default is
below normal). Settings live in `DiskMark64.ini` next to the program (back it up;
`TestCount=4` is 5 passes, `TestSize=6` is 1 GiB, `DriveLetter` is an index from A,
`ZoomType=150`). Press buttons with `SetCursorPos`/`mouse_event` from a helper in
the same session, read scores from the UI Automation tree (each score box's name
is its value), and capture the window's visible frame
(`DWMWA_EXTENDED_FRAME_BOUNDS`). Close it with its own close button so it saves
its settings. Lab helper scripts are kept outside the repository.

**Pitfalls measured on the test VM:**

| Pitfall | Effect | Avoid by |
|---|---|---|
| Below-normal priority (Task Scheduler's default) | Cached SEQ1M Q8 read 16-18 instead of 29-31 GB/s | Priority 4; check `Get-Process DiskMark64` shows Normal |
| Leftover data in the cache | Part of the test file read from disk: 5-20 GB/s | `qcache policy drop-clean Q:` before each run |
| Last-access timestamps | A few KiB of metadata writes inside score windows | `fsutil behavior set disablelastaccess 1` |
| Background indexers and launchers | Unrelated disk reads; failed strict checks | Close Everything (and its service) and Steam |
| Driver Verifier left on | SEQ1M Q8 about 15 → 6 GB/s | `verifier /reset` and restart |
| Right after a restart | Lower, noisier results | Wait 15 minutes |
| A notification over the window | Covers part of the screenshot | Dismiss it first |
| Shared network storage | Uncached numbers vary 2× within a day | Compare uncached numbers only within one session |

CrystalDiskMark runs DiskSpd per test with these options, useful to reproduce one
by hand (add `-Rxml` for parseable output):

```text
SEQ1M Q8T1 read   -b1024K -o8  -t1 -W0 -S -w0         -ag -d5 -L <file>
SEQ1M Q1T1 read   -b1024K -o1  -t1 -W0 -S -w0         -ag -d5 -L <file>
RND4K Q32T1 read  -b4K    -o32 -t1 -W0 -S -w0   -r    -ag -d5 -L <file>
RND4K Q1T1 read   -b4K    -o1  -t1 -W0 -S -w0   -r    -ag -d5 -L <file>
writes            the same with -w100 -Z1024K
```

## 8. Adding or changing a suite

Scenarios live in `src/QueueCache.Developer/Verification`; the CLI only binds
arguments. Add contract tests to `tests/QueueCache.Management.Tests`
(`VerificationRunnerTests.cs`, and `DiagnosticContracts.cs` for checks that must
also run on Linux). When a workload or measurement contract changes, bump
`VerificationPlan.Version`, keep every case ID unique and immutable, and update
the suite table above and `--help`. Keep the byte, identity, telemetry and
restoration guards: never turn a missing field into zero or a missing completion
into a pass. Detailed per-suite contracts up to plan 119 are kept as history in
[history/DEVELOPER_VERIFICATION.md](history/DEVELOPER_VERIFICATION.md); the code
and `--help` are authoritative.
