# Developing QueueCache

How QueueCache works in detail, its command line, the verification runner and
the build. For what QueueCache is and how to use it, see the [README](../README.md).

## Project status and documents

QueueCache is a private-alpha product tested on recoverable VMs: volume caching
(Fast and Strict), RAM disks, disk images in RAM and VHDX files with a RAM cache.
Confirmed gaps are in [known issues](KNOWN_ISSUES.md); performance results and
keep/reject decisions in [performance](PERFORMANCE.md). The desktop app's
structure is [below](#desktop-app).

| Document | Contents |
|---|---|
| [TESTING.md](TESTING.md) | Host tests, the test VM, one-command verification runs, comparing performance, the README benchmark |
| [PERFORMANCE.md](PERFORMANCE.md) | Performance decisions first, then every result behind them: drain speed and TRIM (#15), read misses (#14), RAM disks, cached reads, scheduling |
| [KNOWN_ISSUES.md](KNOWN_ISSUES.md) | Stability and bugs: every known issue with its status, verification gaps, the correctness verification record and fixed issues. Ships with the installer |
| [COMPARISON.md](COMPARISON.md) | QueueCache against other RAM disks and RAM caches: scores, methods, power-cut evidence and how comparisons are run |
| [CACHE_POLICIES.md](CACHE_POLICIES.md) | How the cache works: the volume filter, Fast/Strict, admission, draining. Ships with the installer |
| [MANAGED_DISKS.md](MANAGED_DISKS.md) | RAM disks, images in RAM and cached VHDX files |
| [LICENSING_REVIEW.md](LICENSING_REVIEW.md) | Licensing and provenance |
| [history/](history/README.md) | Dated investigation reports, the former implementation tracker and design records; not maintained |

Product decisions that still hold: Fast mode is the default and the optimized
mode; Strict is supported for correctness but not tuned for speed. C: is a normal
target with the same activation path as other disks. Fast mode's volatility
(loss of acknowledged writes still in RAM) is accepted and must be explained.
With write ordering off (the default), filesystem damage after a crash remains
a risk. With ordering on, the VM passed the power-cut tests on
NTFS data volumes, which closed [#13](https://github.com/devedse/QueueCache/issues/13)
([scope](PERFORMANCE.md#release-206)). Windows-volume ordering requires a matching
V28 driver. All seven planned C: reset scenarios passed across several builds
in [#32](https://github.com/devedse/QueueCache/issues/32), including page-file
growth on 0.4.917.1. The early-churn control with ordering off damaged NTFS.
Whether to recommend ordering on C: remains open ([results](KNOWN_ISSUES.md#correctness-qualification)).
Silent corruption, stale reads and wrong
write ordering during normal operation are defects.

## Product model

QueueCache caches volumes. Installation registers the filter once as the topmost
volume filter (directly below the file system), which covers every volume after a
restart, including volumes created later. It starts inactive: installation does not
allocate RAM or enable caching. A task is explicitly created for one volume (NTFS, ReFS, FAT32 or exFAT; FAT32 and exFAT
have no journal, so a crash with Fast-mode data in RAM can damage them), and
each volume has its own cache, also when several volumes share a disk. Only a
saved profile whose volume (GUID), disk and size still match is restored at
startup. Commands that disk tools send to the physical disk (health/SMART queries,
SCSI/ATA pass-through) never reach the cache. See [volume filtering](CACHE_POLICIES.md).

Every attached volume has one request worker thread, which orders its requests and
handles QueueCache's controls. Since stabilization R5 its cache's other threads, sixteen
offloaded-request threads and eight drainers, exist only while the cache needs them
(`QcCacheNeedsWorkers`): from the configuration that gives it RAM, or the selection of
write ordering, until it is released (and ordering is off again) or the volume is
removed. A volume that was never configured, or was released, has only the request
worker, and attaching to a volume starts no other thread, so nothing in the cache's
attach can fail. The request worker owns the change: it starts them before the cache
gets RAM (Configure fails, leaving the cache as it was, if one cannot be created; those
already created are joined) and stops them after a release or a failed configuration,
each time on a system work item while it keeps serving page-ins, because creating and
joining threads runs pageable kernel code. They are published as running only once
all exist, and an active, paused or faulted cache keeps them for its drain, flush and
Retry. Lab faults 12, 13 and 14 (`qcache lab-fault`) fail the next start at its first
thread, after half the offloaded-request threads, or at its last thread.

The filter is a boot-start Volume-class upper filter, in every volume's stack including
the Windows volume's, so a failed load (`DriverEntry`) or attach (`QcAddDevice`) would
stop that volume, or Windows, from starting. Since stabilization R9 neither can fail.
The attachment policy comes first (`QcShouldAttach` in `cachepolicy.h`): `ClassCoverage`
1, which setup writes, attaches to every volume and never reads the legacy
`LabAllowedDriverKey`; without it only the volume whose driver key equals a valid
`LabAllowedDriverKey` is attached, and a missing or malformed value (or an unreadable
service key) attaches to none, so a bad value never widens coverage. Optional parts
degrade instead. The shared memory budget is in-memory state that cannot fail; if its
control device (`\Device\QueueCacheBudget`, through which the RAM-disk provider reserves
memory) cannot be created, the driver loads without it, the provider's requests are
refused, and volume caches keep the same budget. A volume that cannot get a device
object, an attachment or its request worker starts without the filter once everything
created for it is undone (management finds no filter there). A volume whose last-chance
shutdown notification cannot be registered stays attached and passes I/O through, but
Configure refuses a cache with `STATUS_DEVICE_NOT_READY` before any memory or thread
exists (`CacheControlFailure` explains ERROR_NOT_READY from Configure), because the
shutdown request that writes a cache to the disk would not reach it. Each case is
logged with `DbgPrintEx` and happens before a cache exists. `DiagnosticMode` 16, 32 and
64 simulate them in Lab builds ([lab switches](CACHE_POLICIES.md#volume-filter-lab-switches)).

New tasks default to:

- Fast write behavior, requiring explicit volatility acknowledgement in the CLI;
- Automatic RAM allocation with retained writes and read promotion;
- Eager background draining with 2048 KiB batches and parallelism 8 since plan 164,
  held to two outstanding writes while foreground disk reads wait; the 5,000 ms
  first-dirty trigger, 250 ms idle trigger and 40/80 watermarks apply when another
  algorithm is chosen. Idle with 1024 KiB × 4 was the default from plan 125 to 163
  (256 KiB and 2 before).

Strict remains available. Existing profiles retain their saved Fast/Strict and
drain settings. Background age starts scheduling and is not a durability deadline.
Explicit QueueCache flush, Pause, Remove and lifecycle boundaries still drain.
Capacity exhaustion still applies backpressure.

A device power-down drains first, like shutdown, but the filter never fails Windows'
device power request (stabilization R3): the request worker sends it down once whatever
the drain's result, and the lower drivers' status is the request's. A failed drain leaves
the cache disabled, faulted and suspended with its unwritten data in RAM; D0 resumes a
cache only after a complete drain, and explicit Retry recovers it. Diagnostics V33 counts
those failed drains and the device power requests sent down.

Paging requests are classified by the file they belong to (`RequestFileObject` in
`writecache.cpp`): ordinary file-cache and mapped-file traffic may use RAM, page-file
and unknown-origin requests may not. Below the file system that file is normally only in
the request's original file object, a field Windows reserves; the function states which
sources it reads and why each stays valid while QueueCache owns the request
(stabilization R11). Diagnostics V34 counts which source decided each paging request.
Keep that function free of allocations, locks, waits and file queries: page-file writes
pass through it under memory pressure.

While an explicit flush drains a healthy enabled Fast cache, independent reads
may pass queued application flushes. Those flushes remain queued and cannot finish
early. Read selection still checks every older write for overlap and stops at
controls or TRIM; Strict, disabled, faulted, suspended and removed states retain
their flush fences. The `paging-read-progress` lab regression holds a drain,
queues a file flush and requires a real mapped page-in plus exact read/write bytes.

See [cache policies](CACHE_POLICIES.md) for the complete contract.

## Managed disks

QueueCache can also create and manage disks of its own, through **New disk** on
the desktop app's Virtual disks page or `qcache disk`:

- `ram`: a temporary RAM disk whose contents are discarded when it stops;
- `cached-vhdx`: a VHDX file behind an ordinary QueueCache cache;
- `image-in-ram`: a VHDX loaded completely into RAM and saved back as verified,
  versioned checkpoints.

They share the cache's RAM budget. Image hosts must not have a Fast cache. See
[managed disks](MANAGED_DISKS.md).

The RAM disk provider (`qcramdisk`) is a Storport virtual miniport. Its StartIo
completes every request before it returns (large reads split across idle workers first)
except a write of 128 KiB or more that its adaptive policy hands to a worker, mostly
while other writes are in flight: that one waits in a per-processor worker's queue, with
its queue link in the SRB extension, and the worker that removes it copies and completes
it. Since stabilization R4 a Storport bus reset (`ResetBus`) removes the writes still
waiting under the same queue locks and completes them with `SRB_STATUS_BUS_RESET`, so
the class driver sends them again; removal from a queue is the only way to own a
request, so each completes exactly once and nothing in Storport's SRB extension stays
linked. A virtual miniport gets no StartIo lock: Storport calls StartIo at any IRQL up
to DISPATCH_LEVEL, possibly on several processors at once, and calls the reset below
DISPATCH_LEVEL too (PASSIVE_LEVEL for `IOCTL_STORAGE_RESET_BUS`), so the reset raises
itself to DISPATCH_LEVEL and relies only on the queue locks. A write a worker already
took completes normally after its copy: a reset never waits for a worker. Storport's
logical-unit and target resets still fail as unsupported, so its hierarchical reset ends
at the bus reset. `ram-reset` ([testing](TESTING.md#4-suites)) verifies it.

```powershell
qcache disk create --mode ram --size-mib 4096 --letter R
qcache disk list
qcache disk stop <id> --discard
```

## Operator commands

Run these from an elevated terminal on the test machine:

```powershell
qcache volume list
qcache policy apply Q: --budget-mib 4096 --accept-volatile-flush --save
qcache policy apply Q: --budget-mib 256 --preset Strict --save
qcache policy status Q: --json
qcache policy watch Q:
qcache policy flush Q:
qcache policy pause Q:
qcache policy resume Q:
qcache policy remove Q:
```

`qcache volume list` shows each lettered volume with its disk, whether the filter is
loaded, and its cache task; it exits 1 if the filter registration is not the
supported one. The app, the CLI and cache targets read disks and volumes natively (mount
manager, SetupAPI disk interfaces, storage IOCTLs, the SystemPartition setup value and the
kernel page file list), not through the Storage Management provider behind `Get-Disk` and
`Get-Volume`, which reports no disks on some machines, for example an iSCSI-booted Windows. `--save` writes an administrator-only machine profile for that volume
(named by the volume GUID, so it follows the volume, not the letter). Applying without `--save`
removes the saved profile unless `--runtime-only` is used. Pause drains while
preserving the task; Remove drains, releases RAM and removes its saved profile.
Files are never deleted by task removal.

The driver, not the saved profile, decides what is live. A saved profile changes only
after a change succeeded. When Apply, Pause or Resume fails, management reads the same
cache back under the same configuration lock and the error states whether the driver
confirms its settings **unchanged** or **restored**, reports them **changed** (with the
cache's state: enabled or not, fault code, bytes not yet on disk) or the state is
**unknown** (readback failed or another cache instance answered). Nothing is retried or
discarded to restore the earlier picture; a faulted cache keeps its writes in RAM until
Retry (`ConfigurationNotAppliedException`, [known issues](KNOWN_ISSUES.md#a-failed-settings-change-reports-what-the-driver-reads-back)).

The desktop uses the same management library and shows one card per volume,
grouped under its disk. Selecting Fast in its task editor is
the explicit volatility acknowledgement. Closing the desktop does not stop the
driver or change a task.

## Verification

`qcache developer verify` is the supported runner; one command runs a whole
campaign and restores the machine. How to prepare the test VM, which suite to run,
how to read results and how to judge a performance change are in
[TESTING.md](TESTING.md).

```powershell
qcache developer verify Q: --suite quick --output C:\QueueCache-Results
qcache developer verify Q: --campaign release-performance --lab-ntfs W: --budget-mib 2048 --repeats 3 --diskspd C:\Tools\DiskSpd\DiskSpd64.exe --pause-backing-cache --output C:\QueueCache-Results
```

## Build

Prerequisites are Windows x64, PowerShell 7, the .NET SDK selected by
`global.json`, Visual Studio 2026 Desktop development with C++, and the Windows
Driver Kit component. The driver project and build script have one current native
path; `qcachelab.sys` remains the binary/service name only for installed-upgrade
compatibility.

```powershell
./build/Build.ps1 -Configuration Release -Version 0.1.0.0
./build/Build.ps1 -Configuration Release -Variant Distribution -Version 0.1.0.0
./build/Build.ps1 -ManagedOnly
dotnet build QueueCache.Managed.slnx -c Release
dotnet run --project tests/QueueCache.Management.Tests -c Release
dotnet run --project tests/QueueCache.Desktop.Tests -c Release
dotnet run --project tests/QueueCache.Desktop.Tests -c Release -- --readme docs/images
```

The last command regenerates the README's app screenshots; see below.

The full build runs host-safe tests, publishes the CLI and desktop, builds the
two native drivers, checks package layout and creates a fresh unsigned package.
It never installs, registers, formats or enables anything. GitHub Actions supplies
release version numbers; do not bump them manually.

### Lab and Distribution builds

Every native build is one of two variants, independent of Debug and Release
(stabilization R12):

| Variant | Test controls | Used for |
|---|---|---|
| **Lab** (default) | All, including those marked refused in the table below | Local builds, the VM, the lab package, its signing and the installer |
| **Distribution** | Compiled out. Their control numbers stay reserved and are refused with `STATUS_NOT_SUPPORTED` before anything is read or changed | The unsigned attestation CAB, and the [production package](#production-packages-and-the-publisher-handoff) made from Microsoft's signed copies of it |

`./build/Build.ps1 -Variant Distribution` (default `Lab`) passes MSBuild's
`QueueCacheVariant` to both driver projects. They reject contradictory
`QueueCacheLabControls` overrides and define `QCACHE_LAB_CONTROLS` for C++ and RC
(1 for Lab, 0 for Distribution). The linker rejects mismatched variants among
objects using `driver/shared/buildvariant.h`. The projects build into
`artifacts/driver/current/<variant>/<configuration>` and
`artifacts/ramdisk/<variant>/<configuration>`, and record the variant in each driver's
version resource (*Comments*: `QueueCache variant Lab` or `QueueCache variant
Distribution`). A Distribution build makes only the two drivers, staged under
`artifacts/distribution`, and from Release the attestation CAB with a manifest beside
it; the lab package records `variant` in `build-info.json`. `build/Test-DriverVariant.ps1`
checks the comment and the C++ capability marker in each SYS's `.qcbuild` section
against the requested variant. Thus `Build-DriverPackages.ps1`, `Test-PackageLayout.ps1`
(lab signing and a lab installer require Lab, a production package Distribution) and
`Test-DriverCab.ps1` (Distribution only)
reject an unspecified, wrong or mixed set. `build/Test-BuildVariant.ps1` checks this,
also on Linux.

Lab packages also hold the Lab power device, `powerlab\qcpowerlab.{sys,inf,cat}`
(`driver/powerlab`, built only as Lab into `artifacts/powerlab/<configuration>`; stabilization
R3/R3a). It is not a product driver and setup does not install it. Only
`qcache developer verify --suite device-power` does: it creates a root device for it,
installs the package with the cache filter as the device's upper filter, and removes the
device, the staged package and the service after the run. `Test-PackageLayout.ps1` refuses
it in any package that is not Lab.

Clients tell the variant from the volume filter's state flag 8192
(`WriteCacheState.DistributionBuild`; every driver before R12 had the lab controls, so
none sets it) and, for both drivers, from `qcache developer driver loaded` (`Variant`:
`Lab`, `Distribution`, or null for a build before R12). The RAM disk reports nothing new,
because older management rejects an unknown capabilities flag: its refusal of the
allocation-failure simulation, which no earlier provider returns, is the signal. A refused
hook becomes `LabControlsUnavailableException` ("Lab controls are not available in this
Distribution build of the QueueCache driver…"): the `lab-*` commands print it, and a
verification case that needs a hook fails with it, never passes. Clearing a delay, fault
or gate (value 0) succeeds on a Distribution build, where none can be set.

**Control surface.** *any*: `FILE_ANY_ACCESS`, any local user who can open the volume
without data access. *RW*: read and write data access to the volume, which Windows grants
administrators. The RAM disk's controls need an administrator token and pass its device
ACL (SYSTEM and Administrators).

| Control | Used by | Class | Access | Distribution |
|---|---|---|---|---|
| Filter `STATE_V1/V2/V3`, `DIAGNOSTICS_V1`, `PERFORMANCE_V1`, `LAYOUT_MAP_V1`, `RAM_DIRECT_STATE_V1`, `GET_DEVICE_DATA` | App, service, CLI, runner | Observation | any | Kept |
| `OPTIONS_V1`, `RAM_DIRECT_BIND_V1` | App, service, saved profiles, RAM disks | Supported configuration | RW | Kept |
| Legacy `ON`, `OFF`, `FLUSH` | None | Reserved: always `STATUS_NOT_SUPPORTED` | RW | Kept |
| `SPECIAL_RANGES_V1` 3 SafePaging, 2 Reference, 1 ForceDirect | Ordering on C:; runner | Supported; observation; verification routing to the uncached path | RW | Kept |
| `SPECIAL_RANGES_V1` 4 LabPaging | Runner | Override: a write is treated as a page-file write | RW | **Refused** |
| `CONTROL_V1` 1–5, 8–12, 14: Configure, Enable, Flush, Disable, Retry, FlushPolicy (Fast/Strict), Release, DropClean, PerformanceTiming, EnablePaging, CallerPath | App, service, CLI | Supported configuration | RW | Kept |
| 24 `QcLabFlushOrder` 0 and 1 | App (**Write to disk in save order**), saved profiles | Supported configuration, despite its name | RW | Kept |
| 24 `QcLabFlushOrder` 2 (forced unit access, #31) | Runner | Override (experiment) | RW | **Refused** |
| 16 `QcLabMeasureLayout` | Runner | Observation (fills the V18 counters) | RW | Kept |
| 17 CopyFlags, 18 ReadRecall, 20 CallerBackoff, 22 ReadAware, 23 TrimMode bits 1 and 2 | Runner A/B, `lab-*` | Tuning: every value is a correct earlier algorithm | RW | Kept |
| 19 RamReadQueue, 21 DrainGather | None | Reserved: 0 no-op, others `STATUS_NOT_SUPPORTED` | RW | Kept |
| 6 `QcLabDelay`, 7 `QcLabFault` 1–14 (I/O errors and short transfers, allocation failures 6–9, paging faults 10–11, worker starts 12–14), 13 `QcLabGate` | Runner, `lab-delay`, `lab-fault` | Destructive test action | RW | **Refused** |
| 15 `QcLabResetFreeOrder`, 23 TrimMode bit 4 (2 s TRIM hold) | Runner | Override; artificial delay | RW | **Refused** |
| Service value `DiagnosticMode` 1, 2, 4, 8 (pass-through, no `DO_POWER_PAGABLE`, no paging classification, no geometry) and 16, 32, 64 (R9 setup faults) | Bisection, R9 checks | Override; destructive | Registry (administrators) | **Not read** |
| Service values `ClassCoverage`, `LabAllowedDriverKey` | Setup; legacy bring-up | Supported configuration | Registry | Kept |
| Budget device `KERNEL_BUDGET`, `KERNEL_RAM_VIEW` | RAM disk provider | Supported (kernel mode only) | Device ACL SYSTEM and Administrators | Kept |
| RAM disk Create, Query, Read, Write, Publish, Freeze, Thaw, Remove, SetReadOnly, StartupSession, SetTiming | Service, app | Supported configuration | Administrator | Kept |
| RAM disk Capabilities, Enumerate, Statistics, PhysicalMap, Coordination, AsyncReads; SetCoordination, SetAsyncReads | Service, app; runner | Observation; tuning | Administrator | Kept |
| RAM disk `DeveloperCreateAllocationFailure` (0x100) | Runner | Destructive test action (one request) | Administrator | **Refused** |
| RAM disk `DeveloperResetProbe` (0x107) | `ram-reset` | One bounded worker hold and inspection on a fresh isolated fixture, reset counts | Administrator | **Refused** |

Distribution omits the private hook state and injection branches in both drivers.
Reserved control numbers and diagnostic layouts remain compatible. The observation
IOCTLs keep `FILE_ANY_ACCESS`. Changing access would change the IOCTL code, an ABI
decision left to the maintainers
([open decisions](#maintainer-decisions-before-a-production-release)).

Every package records how its drivers are signed in `build-info.json` (`signing`, since
stabilization R13), always with the matching `variant`: `unsigned` (`build/Build.ps1`, Lab
drivers), `lab` (`build/Sign-Lab.ps1`, Lab drivers test-signed) or `production`
(`build/Assemble-ProductionPackage.ps1`, Distribution drivers signed by Microsoft).
`build/Test-PackageLayout.ps1` refuses any other value or pairing. `build/Sign-Lab.ps1`
test-signs an unsigned Release Lab package; `build/Build-Installer.ps1` builds the installer
for the trust path a signed package records (lab or production) and nothing else. The
`labWriteCache` manifest key is a compatibility surface of lab packages. The private signing
key stays outside packages. Every package with a `build-info.json` must carry `LICENSE`,
`THIRD_PARTY_NOTICES.md`, every file in `LICENSES/` (and no other) and
`docs/LICENSING_REVIEW.md`, byte for byte as the source tree has them.

The cache filter's primitive INF describes the service for signing only.
Do not install it manually. Setup still owns volume filter registration,
upgrade paths and rollback. The lab package carries only the RAM disk INF; lab signing
regenerates its catalog after signing the SYS. A production package keeps both drivers' INF
and catalog exactly as Microsoft returned them, so that setup can check each catalog.

Every lab build signs with a new self-signed test certificate. Setup does not add it to
Windows' trusted certificate lists: in test mode Windows loads the drivers without it, and
Windows asks once to confirm installing the RAM disk driver. An unattended install (the
test VM) cannot answer that question, so it runs setup with `/TRUSTTESTCERTIFICATE`, which
trusts this build's certificate in `LocalMachine\Root` and `TrustedPublisher` first. A
production build refuses `/TRUSTTESTCERTIFICATE` and never adds a certificate.

The installer stages an immutable version/hash-named driver and retains the
`qcachelab` service identity across upgrades. A reboot loads a changed driver.
Setup asks before it restarts (`/VERYSILENT` restarts unless `/NORESTART` is given)
and never silently configures a cache. Recovery and
registration backups live under `%ProgramData%\QueueCache`. Keep an external VM
snapshot and copy the matching backup, `setup\Recover-Registration.ps1` and
`setup\Registration.ps1` together before boot testing. Recovery needs neither the
driver nor CLI. Use `-BackupFile <path> -ConfirmRestore` with the driver stopped
or add `-OfflineSystemHive <path>` for an offline SYSTEM hive. One confirmation
covers both changes. `-WhatIf` skips even mounting the hive. Recovery never reboots.

**The installation folder.** Windows runs the service from it as SYSTEM, so only administrators
may change it. Program Files guarantees that. Setup gives any other folder the same protection
before it copies a file (`qcache --setup-folders`): administrators and SYSTEM own it, users may
only read and run. It refuses a folder with other programs' files, a link, and a folder whose
parent other accounts can rename, and names the way out. An empty folder that others can change
is replaced, not adopted, because its creator may still hold it open. An existing installation is
never refused, so that it keeps getting updates: setup protects it in place, leaves folders alone
that are already closed (disk images) and shows what it could not protect. Files that another
account had put there earlier stay.

**Uninstall.** Nothing is removed before the user confirms: `Install-Driver.ps1 -Uninstall` runs
in `CurUninstallStepChanged(usUninstall)`. When it fails, Setup keeps every file.

**Application-only upgrades.** After the usual managed disk preflight, checksums and signing
checks, setup can keep the running drivers. It requires the expected boot service and class
registration, a responding system volume filter, one healthy RAM adapter, both registered
paths matching the loaded module paths, the same variants and full SHA-256 file hashes,
and matching RAM provider INF and catalog in the Driver Store. These are hashes of the files
at the loaded paths. The old filter filename may contain an earlier application version.
A volatile HKLM\SOFTWARE\QueueCacheDriverRestartPending key created before provider
installation preserves the restart requirement across repeated installs until Windows restarts.

If the initial comparison fails or is inconclusive, setup follows the full driver path.
On a match, it leaves boot registration and the provider untouched, refreshes the service
and sign-in task, flushes the controller volume, checks the controller and driver state
again and waits for the broker to report Running. A failure during this sequence stops setup
before activation (101). Successful interactive setup offers **Open QueueCache** on
the Finish page when no restart is due. The checkbox starts checked. Silent installs
skip it, and setup never launches the app after failure or while a restart is pending.

Before driver changes, setup saves the Volume class filter list and seven service values in a v3 backup.
New backups distinguish an empty list from an absent value. Older v3 backups with
an empty list mean absent. Rollback and recovery refuse changes to other filters,
check registry types and verify the full list and service, including absent values.
An unverified removal blocks deletion or a change to demand start, including on
uninstall. Offline verification covers the selected current control set only.
Check the boot control set and referenced file on the target system before booting.

**Setup results.** Setup runs `setup\Install-Driver.ps1` as soon as every file is
copied (from the last `[Files]` entry), because Inno Setup decides whether to restart
(`NeedRestart`) during installation, before `ssPostInstall`. When driver setup
succeeds, Setup exits 0. Script exit 3010 requests a restart. Exit 0 means the running
drivers were reused and no driver restart is due. When it fails,
Setup shows why in a message box (suppressed by `/SUPPRESSMSGBOXES`) and on its last
page, neither offers nor performs a restart (also under `/VERYSILENT` without
`/NORESTART`), launches nothing, and exits with its own code:

| Code | Meaning |
|---|---|
| 0 | Installed. Restart if requested to load the drivers. `/NORESTART` suppresses a requested restart |
| 1–8 | Inno Setup's own codes: Setup stopped (1: also an [unsupported platform](#supported-platforms), refused before anything is copied; 2 and 5: cancelled; 7: the folder check or the update preflight refused, and Setup shows why; the virtual-disk service is started again) |
| 101 | Driver setup stopped before boot filter activation or verified rollback (script exit 41) |
| 105 | Rollback could not be verified (script exit 5). Do not restart. Inspect the log and matching backup before recovery |
| 109 | Driver setup could not start or ended unexpectedly, including generic PowerShell exit 1. Do not restart until registration is checked |

Look in `%ProgramData%\QueueCache\Logs\Setup-*.log`. An early failure may precede
logging or backup. Setup retains the installed files and any backup and logs.
`build/Test-SetupOutcome.ps1` and `build/Test-Registration.ps1` check this contract.

### Updates

Every pushed branch publishes a test-signed pre-release with the shared build counter
(`.github/workflows/githubactionsbuilds.yml`): master tagged `<version>-beta`, any other
branch `<version>-alpha-<branch slug>`. Each carries the build's unsigned driver submission
(`QueueCache-<version>-x64-attestation-unsigned.cab` and its manifest). Stable releases have
Microsoft-signed drivers and come only from the signed build, which a maintainer starts by hand
on master ([production packages](#production-packages-and-the-publisher-handoff)): tag
`<version>`, not a pre-release, published at once, with the build record
`QueueCache-<version>-x64-production.json`.

The desktop app owns updates. The per-user desktop settings store saves the channel
and **Automatic update checks**. Both the sign-in and windowed startup paths call
`UpdatesViewModel.StartAsync`. Checks default to on for new users and desktop settings
that predate this preference. An explicit off setting suppresses startup and hourly
requests. Opening **Updates** reads the local boot state without initiating a request.
A green dot beside **Updates** and the tray menu show when an update is available.
Enabling checks starts a check immediately and schedules hourly checks while running,
including in the tray. Disabling them stops the timer and cancels an active automatic
check. Manual checks remain available. Concurrent checks are skipped.

| Channel | GitHub metadata | Eligible builds |
|---|---|---|
| Stable (default) | One GET to `/repos/devedse/QueueCache/releases/latest` | Latest regular release with the production record |
| Beta | Paged `/releases` | Stable and master test builds |
| Alpha | Paged `/releases` | Stable, master and branch builds |

- A local background task queries the live code integrity test-signing bit and
  `UEFISecureBootEnabled`. Beta and Alpha require test signing on and Secure Boot off.
  If either check fails or is unknown, the app resets a saved test channel to Stable.
- Skip drafts, malformed tags and contradictory prerelease flags. A plain version
  without the production record counts as legacy Beta. Other prerelease suffixes
  count as Alpha. Compare four-part versions numerically, preferring Stable on a
  tie, then Beta, then Alpha and finally ordinal tag order. Read up to 20 pages
  of 100 releases. Incomplete results fail the check. Stable never falls back to
  the list. The running assembly version prevents downgrades. Equal versions qualify
  only for a move to Stable from a matching `signing: lab` in `build-info.json`.
- **Download and install** requires an explicit click. Check for busy operations
  and running or unavailable virtual disks before download and again before launch.
  Require one exact `QueueCache-<version>-setup.exe` asset at its GitHub release URL,
  verify the byte count and SHA-256 digest and hold the read lock through interactive
  launch. Setup repeats its own preflight, closes the desktop and reports its result.
  Remove interrupted downloads and retry cleanup of the staged installer at startup.
- The CMD and PowerShell updaters and their unattended checks are retired. Setup
  removes the old setup-folder scripts and matching public desktop copies on upgrade.
  `tests/QueueCache.Desktop.Tests/UpdateTests.cs` uses simulated GitHub responses
  and a launch callback. `build/Test-SetupOutcome.ps1` checks the installer cleanup.

The channel choice does not establish who built a release: a SHA-256 digest from the same
release only detects a damaged download. Before a production release the maintainers
still need to publish regular releases only from approved revisions, pin the release
workflow's dependencies, reduce its permissions, sign the installer and have the updater
verify the expected publisher before it launches anything (unsigned, wrong-publisher and
altered installers rejected). Updaters installed before R14 still pick the highest
version, beta builds included, until an update replaces them.

### Supported platforms

QueueCache supports native x64 Windows 11, version 24H2 (build 26100) or later, in its
client editions (Home, Pro, Enterprise, Education); stabilization R13 made setup enforce it.
The drivers are x64 and their catalogs are made for Windows 11 24H2 and 25H2 (Inf2Cat
`10_GE_X64,10_25H2_X64`); the test VM runs 26H1 (build 28000), and one PC ran build 26300.

| | Lab package (test-signed) | Production package (signed by Microsoft) |
|---|---|---|
| Native x64 Windows 11, build 26100 or later, client edition | Installs (test signing must be on) | Installs (test signing not needed) |
| Arm64 Windows (runs x64 programs in emulation, cannot load x64 drivers), x86, older Windows | Refused | Refused |
| Windows Server (any edition that is not a workstation, also Server 2025, build 26100) | Installs for testing only; logged. Not supported | Refused: Windows Server 2016 and later loads only HLK-tested, dashboard-signed drivers, and an upper volume filter that cannot load stops every volume |
| `/TRUSTTESTCERTIFICATE` | Trusts this build's test certificate | Refused |

Setup checks before it copies anything. `ArchitecturesAllowed=x64os` (`x64compatible`
would admit Arm64 Windows) and `MinVersion=10.0.26100` stop Setup with exit code 1 and a
message; a production build's `InitializeSetup` also refuses Windows Server and
`/TRUSTTESTCERTIFICATE`, also with exit code 1 and a message. `setup\Install-Driver.ps1`
repeats every check first (before the update preflight and before anything it changes),
from Windows itself: `RtlGetVersion` for the build and product type, `IsWow64Process2` for the
native machine. A refusal there exits 41 (Setup 101) before registration. The platform
check does not apply to removal. Stable offers the same cache and RAM disk features as Lab.
[Qualification and policy decisions](#maintainer-decisions-before-a-production-release) are tracked separately.

### Production packages and the publisher handoff

Signing, submission and publication stay with the publisher (the maintainers). CI holds no
production key and signs or submits nothing. Every build attaches its unsigned submission CAB
to its release. The publisher commits what Partner Center returned under
`signed-drivers/<driver version>/` ([signed-drivers/README.md](../signed-drivers/README.md));
pushes never release it. When a maintainer runs the workflow by hand on master with
*signed_release*, the signed job assembles the production package from the newest set and
master's applications (`build/Build-SignedRelease.ps1`, then
`build/Assemble-ProductionPackage.ps1`) and publishes it at once as the latest Stable release.
A publisher can run the same assembly by hand on a Windows PC. Setup selects its trust path
from the package's `signing`, never from the machine:

| Setup step | `lab` | `production` |
|---|---|---|
| Platform | Native x64, build 26100 or later | Same, and a client edition |
| Test signing | Must be active | Not checked; nothing changes it |
| Drivers | Both `QueueCache variant Lab`, the package version | Both `QueueCache variant Distribution`, at the package's `driverVersion` (the version they were submitted with) |
| Signatures | Filter SYS signed with the package's test certificate | Each SYS has an embedded signature, and each SYS and CAT is `Valid` on this PC, issued for Windows hardware drivers (EKU `1.3.6.1.4.1.311.10.3.5`, or `.1` for attestation) and chained to Microsoft Root Certificate Authority 2010; each CAT lists its SYS and INF |
| Certificates | `/TRUSTTESTCERTIFICATE` trusts the test certificate | None imported; `/TRUSTTESTCERTIFICATE` refused |

A failed check in the script exits 41 before setup backs up or changes the registration.
Assembly and setup use the packaged controller's Windows driver trust checks
(`DRIVER_ACTION_VERIFY`). Each SYS and CAT must pass as a file, then the exact
SYS and INF must pass as SHA-256 members of the supplied CAT. Windows evaluates
timestamps and revocation. When Windows cannot find out whether a certificate was
withdrawn (a PC that is offline, or with certificate updates switched off), setup asks
again without that question, prints a line about it and continues; a known revocation
stays refused (`DriverTrust`). The assembler requires the answer. Setup applies the
EKU and root rules to the signer from each verified transaction. A root rollover requires publisher review and
an explicit update to `Get-SignatureRefusal`. The unsigned CAB and Lab checks
only look up catalog member tags and compare image identity.

**Publisher procedure.** For one reviewed commit and version:

1. **Choose the candidate.** The maintainers agree on the commit, the
   [open decisions](#maintainer-decisions-before-a-production-release) and the evidence
   for it. A successful CI run is not qualification.
2. **Download its submission** from that master build's beta release (tag `<version>-beta`):
   `QueueCache-<version>-x64-attestation-unsigned.cab` and its manifest `.json` (variant,
   commit, SHA-256 of the CAB and of its eight files). The same files are the run's Actions
   artifact `QueueCache-attestation-<version>-unsigned` for 90 days. Compare the CAB's SHA-256
   with its manifest and with the run's step "Verify the unsigned driver submission CAB". The
   CAB holds `qcachelab` and `qcramdisk`, each with an unsigned Distribution SYS (no lab
   controls), its PDB, the stamped INF and an unsigned CAT; no lab certificate.
3. **Sign and submit the CAB** with the publisher's EV certificate in Partner Center
   ([attestation signing](https://learn.microsoft.com/windows-hardware/drivers/dashboard/code-signing-attestation)),
   test-signing options unchecked. Recheck Microsoft's
   [signing options](https://learn.microsoft.com/windows-hardware/drivers/dashboard/driver-signing-offerings)
   at submission: attestation signing covers Windows 10 and later desktop editions, is meant
   for testing scenarios and cannot be published to Windows Update for retail audiences;
   Windows Server needs HLK testing and dashboard signing, which this package does not have.
   Microsoft embeds its signature in each SYS and replaces each CAT with its own.
4. **Commit the signed files.** Put the zip Partner Center returned, unchanged, in
   `signed-drivers/<version>/` (that build's version) and push to master. The push builds
   only the usual beta release.
5. **Release it.** Run the workflow by hand on master with *signed_release* ticked (again
   later to release newer master commits with the same drivers); the run makes no beta
   release. In `signed_release`, **Verify signed driver compatibility** runs
   `build/Build-SignedRelease.ps1 -CheckCompatibilityFor <version>` before downloading the
   application package. It finds the newest signed set's original CAB and manifest in the
   release assets or Actions artifacts. Both this step and the final assembler use
   `build/DriverCompatibility.ps1` to validate the manifest and compare driver inputs.
   A mismatch fails the step with an error annotation. The run summary lists changed
   files and identifies the new CAB in this run's unsigned attestation artifact.
   On success, the build passes the checked submission and the Release application
   package to `build/Assemble-ProductionPackage.ps1`. By hand, on Windows with
   PowerShell 7, Inno Setup 6, the GitHub CLI and a clean full-history checkout of the
   application package's commit (the installer scripts come from it):

   ```powershell
   ./build/Build-SignedRelease.ps1 -ApplicationPackage <Release package ZIP or folder>
   # or directly:
   ./build/Assemble-ProductionPackage.ps1 -SubmissionCab <QueueCache-<version>-x64-attestation-unsigned.cab> `
       -SignedDrivers <folder with qcachelab and qcramdisk> -ApplicationPackage <Release package ZIP or folder>
   ```

   The assembler refuses, before it writes a package, unless the CAB is the one its manifest names
   (Release, Distribution, eight files) and extracts to exactly those files; the returned
   folders hold only each driver's SYS, INF, CAT and at most its PDB; the INF (and a returned
   PDB) are byte-identical to the submitted ones; each returned SYS is the submitted binary
   with an embedded signature added (the same Authenticode digest: nothing but the checksum
   and the certificate table may differ), matches the submitted PDB (CodeView GUID and age)
   and records the Distribution variant and the submitted version; the application package is
   an unsigned Release package CI built from a clean tree, as its `SHA256SUMS.txt` lists it;
   the checkout is clean and at the application package's commit, which is the submission's
   commit or a descendant with the same driver sources (`driver/qcache`, `driver/ramdisk`,
   `driver/shared`, `build/Build-DriverPackages.ps1`, `build/Drivers.ddf`,
   `build/packages.config`); the package passes `build/Test-PackageLayout.ps1` and setup's
   production checks on this PC. It copies the returned files unchanged and signs nothing.
   The package records its own version and commit, and the drivers' as `driverVersion` and
   `driverCommit`; setup checks the drivers against `driverVersion`. When the driver
   sources change, the signed build fails until that build's submission is signed.
6. **Check and archive the result.** CI publishes it at once as the latest Stable release
   `<version>`, not a draft, so the updater offers it right away (and keeps the artifact
   `QueueCache-production-<version>`); by hand it is in
   `artifacts/production/QueueCache-<version>-production-<id>/`:
   the package folder and ZIP, `QueueCache-<version>-setup.exe` and the build record
   `QueueCache-<version>-x64-production.json` (commit, variant, signing, the submission CAB
   and its files, the returned files as received, each signer with its key usages and chain,
   the application package, toolchain versions, and the SHA-256 of the package, the installer
   and every packaged file). Check `driverBuild` against the submission manifest
   and Actions log. Missing compiler versions are null and absent results are
   `notRecorded`. InfVerif success gives no C++ static analysis result.
   Archive the submission (CAB and manifest), the returned
   download and the build record separately.
7. **Test the exact installer** on native x64 Windows 11 24H2 or later with Secure Boot and
   Memory Integrity on and test signing off: clean install, upgrade from the previous
   installed build, a failed upgrade (stabilization R8), registration recovery and removal;
   `qcache developer driver loaded` must show `Distribution` and the returned files' hashes.
   Check that setup stops, with nothing changed, on Arm64 Windows, on Windows older than
   24H2 and on Windows Server, and refuses a package whose drivers or catalogs were altered.
   Repeat the agreed qualification on this payload. CI publishes before this step; to
   qualify first, assemble by hand on a Windows PC (step 5) and test that installer before
   running the workflow.
8. **Sign the installer** with the publisher's own certificate: still open (stable
   publication policy and publisher verification are open).

**Production package.** The applications (`controller`, `desktop`) from the Release
package; `driver\qcachelab.{sys,inf,cat}` and `ramdisk\qcramdisk.{sys,inf,cat}` as Microsoft
returned them, with the submitted PDBs; `LICENSE`, `THIRD_PARTY_NOTICES.md`, `README.md`,
`LICENSES\`, `docs\KNOWN_ISSUES.md`, `docs\LICENSING_REVIEW.md` and `docs\CACHE_POLICIES.md` from
the source tree; `build-info.json` (`signing: production`, `variant: Distribution`, the
version, commit and submission CAB); `SHA256SUMS.txt`. No test certificate.

<a id="maintainer-decisions-before-a-production-release"></a>

#### Release policy and remaining maintainer decisions

The first Stable packages shipped with the following scope. Publication alone does
not establish full client qualification.

- **Feature scope.** Every feature ships in both variants: caching C: (the Windows volume,
  paging, write ordering on C: in [#32](https://github.com/devedse/QueueCache/issues/32)),
  write ordering, Fast mode's defaults (stabilization R1 keeps them) and the RAM disk, which
  depends on the filter. Any narrower scope needs the same rule in the driver controls
  where appropriate, the service, the CLI, the app and saved-profile restore, with the
  Windows, boot, paging, dump and hibernation volumes recognised by identity.
- **Observation access.** The volume filter's observation IOCTLs use `FILE_ANY_ACCESS`: any
  local user who can open a volume can read its cache state, diagnostics, performance
  counters and layout map. Requiring read access changes the IOCTL codes, so old and new
  clients and drivers no longer match.
- **Signing route and editions.** Stable uses attestation-signed drivers for Windows 11
  client editions. Windows Server remains unsupported. Supporting Server or retail
  Windows Update delivery would require HLK testing and dashboard signing.
- **Service names** `qcachelab` and `qcramdisk` (kept for upgrades; the RAM disk INF depends
  on `qcachelab`).
- **Installer signing and updates.** Stable is the default channel. Installer signing and
  verifying its publisher before launch are still open.

## Desktop app

The desktop app (`src/QueueCache.Desktop`) is an Avalonia 12 app built from AXAML
views and view-models. It talks to the driver and the managed-disk service only
through `ICacheTaskService` and `IManagedDiskService`; closing it never stops a
cache or a disk.

### Structure

| Path | Contents |
|---|---|
| `App.axaml` | FluentAvalonia theme (follows Windows light/dark, teal accent `#087F8C`), notification-area icon |
| `Views/` | `MainWindow` (left navigation), one view per page, the selected item's details, and the dialogs |
| `ViewModels/` | `ShellViewModel` (navigation, timer, tray actions), `DashboardMonitor` (sampling and every action), one view-model per page, volume, virtual disk and dialog |
| `Controls/` | `StatusPill`, `VolatileBadge`, `SegmentBar`, `ActivityChart` |
| `Themes/` | `Colors.axaml` (light and dark values of every QueueCache color), `Icons.axaml` (Fluent UI System Icons, MIT), `Controls.axaml`, `Styles.axaml` |
| `Formatting/` | Sizes, rates and durations shown one way everywhere; value converters |
| `Services/` | Service interfaces, the dialog service and per-user desktop settings |

Views use compiled bindings (`x:DataType`), so a wrong binding fails the build.
View-models contain every state rule (which action applies when, status words,
units) and are tested without a window. Code-behind is limited to view concerns:
file pickers, closing dialogs, navigation selection, layout breakpoints.

Pages: **Overview** (health, RAM used, every item with its one figure that
matters, attention first), **Caches** (volumes grouped by physical disk, the
selected volume in detail), **Virtual disks**, and in the navigation footer
**Diagnostics**, **Updates** and **Settings** (theme, update interval, keep running in the
notification area, and an **Advanced** section with developer settings). Setup registers the `QueueCache-SignIn` scheduled task, which
starts QueueCache elevated and without its window (`--tray`) when an
administrator signs in; Windows' Run key would silently skip an app that needs
administrator rights. Settings → **Start QueueCache when you sign in** enables
or disables the task, an update keeps that choice, and uninstall removes it.
Closing the window keeps QueueCache in the notification area
(unless turned off); starting it again shows the running instance, as there is
one per Windows session. Windows fit the screen's working area, so title bars
and dialog buttons stay reachable on small screens. Desktop settings are stored in
`%LOCALAPPDATA%\QueueCache\desktop.json`; they never affect caches or disks.

**Dismiss** on a failed startup restore records the volume ID and the failed attempt's
UTC timestamp in the user's desktop settings. This leaves the machine's saved profile,
identity checks and broker diagnostics untouched. A later failed attempt appears again.
An active RAM retry has no dismissal action. Successful cache changes immediately
invalidate the desktop's cached startup result for that volume.

Settings → **Windows shutdown** and VHDX creation share the detailed Windows
status-message control. It reads and writes the machine's `VerboseStatus` policy,
reports `DisableStatusMessages` suppression and errors, and never saves a copy in
`desktop.json`. While the control is visible it rereads once per second and on
window activation. This affects Windows' messages across the machine; it does not
provide a live save percentage. See [saving at shutdown](MANAGED_DISKS.md#saving-at-shutdown).

### Live figures

A running RAM disk or image in RAM shows reads and writes per second (both access
paths together), requests per second, totals since it started, the share served
by Direct access, errors, and space used and free on its volume. An image in RAM
also shows its last save (duration, size, speed) and an upper bound of what was
written since. A disk image with a RAM cache shows its cache exactly as the
Caches page does. Counters start again when a disk is started again; the chart
then starts over instead of showing a negative rate.

### Memory views

- **Memory map (Caches).** The monitor reads the driver's layout map
  (`IOCTL_QCACHE_LAYOUT_MAP_V1`) while its details or pop-out are visible. The normal
  cadence is every 2 s; the 0.5 s and 0.1 s preferences also apply to visible maps. One square per 256 KiB
  chunk (grouped to at most 2,048 squares): colour = read cache / on disk, kept /
  not yet on disk / free, strength = how full, diagonal = out of disk order (at least 8
  used slots, under half of the neighbouring pairs in order). The header shows the
  in-disk-order share and free chunks. The driver releases the cache lock every 256
  chunks. Older drivers: no card. The shared legend says **Darker: fuller** and
  **Lighter: partly used**; strength measures all occupied space, rather than only
  the amount still waiting for disk.
- **Pop out.** Opens a separate live cache map, initially maximized, with **Full
  screen** / F11 and **Close** controls. Escape exits full screen. Squares fit the
  window; up to 32,768 squares show more individual chunks than the embedded map.
  The window keeps updating across page changes. Closing or minimizing it stops
  its map requests; volume replacement closes it. It shares samples with the
  details pane, so opening both never doubles polling.
- **Place in physical memory (RAM disk, image in RAM).** The provider's `PhysicalMap`
  action counts the disk's locked pages in 1,024 slices of physical memory (span:
  installed RAM, widened to the highest page). The service asks once per disk creation,
  since locked pages never move, and leaves it out if the provider is older or the
  query fails. The strip shows lowest to highest address; stronger colour = more of
  that slice is the disk's.

### Update interval

Settings → Live values offers 0.1, 0.5, 1, 2, 5 and 10 seconds, saved per user.
The 0.1-second option updates cache and disk values, charts, and visible cache maps
up to ten times per second. Discovery remains on its separate two-minute cadence;
physical RAM-disk placement is fixed while the disk runs and read once per creation.
Slow samples never overlap for one volume. State becomes unavailable after three
intervals, with a minimum of three seconds.

### Advanced settings

- **Detailed driver timing** turns on the timing of the cache driver
  (`PerformanceTiming`) and the RAM disk driver (`disk timing`) for every cache
  and running RAM disk. The drivers start with it off; while QueueCache runs, the
  monitor switches each driver whose state differs from the setting, once per
  cache instance or disk creation. Figures appear on the item and on Diagnostics.
  Measured cost (lab VM, CrystalDiskMark-style rows, best of 3 passes, medians
  of 2–3 rounds; noise about ±2%):

  | Workload | Timing on vs off |
  |---|---|
  | Cache, 4 KiB random writes into RAM, Q1 / Q32 | −7% to −8% / −10% to −12% |
  | Cache, 1 MiB sequential writes, Q1 / Q8 | −1% / −4% to −7% |
  | RAM disk (Direct or Standard), 4 KiB random reads | −5% to −8% |
  | RAM disk, 4 KiB random writes | −2% to −4% |
  | RAM disk, 1 MiB sequential reads and writes | −1.5% to +1% |

  With timing off, the new RAM disk driver measured within noise of the previous
  one (every row within −3.3% to +2.8%; the 4 KiB rows average about −1%).
- **Answer cache hits on the calling thread** (`CallerPath`, default on). The
  driver does not report it, so the monitor assumes the default for a new cache
  instance and sends the setting only when it differs.

The cache editor's **Advanced tuning** also offers **Write to disk in save order**
for an individual Fast cache. Its question-mark button opens
help on hover, keyboard focus or activation, including when ordering is
unavailable. The help explains the save boundaries, volatility, the tested
crash-safety scope, slower flush-heavy writing, volume restrictions and persistence.
This selects ordinary ordering; the forced-write variant from #31 remains a
developer-only experiment. See [cache policies](CACHE_POLICIES.md#fast-write-ordering-13).

Lab delay and fault hooks are deliberately not settings: they stall or fail real
writes and belong to `qcache developer verify`.

### Design rules

- Status is an icon plus a word (Active, Error, Running, Stopped…), never color
  alone. A volume without a fresh driver answer shows **State unavailable**,
  never zero.
- Fast caches, RAM disks and images in RAM carry a **Volatile** badge.
- One main action per item (accent button), the common ones beside it, the rest
  under **More**. Destructive items sit at the bottom of More, in red, and are
  confirmed in a content dialog whose buttons say what happens ("Erase and stop").
  When a choice loses data, Cancel is the default button.
- A confirmation that discards data carries the generation that was displayed, so
  the service refuses it if the disk changed meanwhile.
- Results and errors appear on the item the action ran on, as an info bar. A failed
  settings change shows what the driver read back (a warning when it confirms the
  settings unchanged or restored, an error otherwise), and the volume is sampled again
  at once. A paused cache that still holds writes reads **Paused, writes pending** (as in
  `qcache volume list`), and a faulted one with nothing in RAM **Disk error**, never
  "All writes on disk".
- Settings dialogs show the few choices most people make; tuning sits in a
  collapsed **Advanced** section. New caches default to Fast.
- Every color is a theme resource with a light and a dark value. The chart and
  occupancy colors (reads blue, not yet on disk orange, on disk green) were
  checked for color-vision deficiency separation; every series also has a
  labelled legend with its value.
- Sizes are binary (KiB, MiB, GiB) with at most three significant digits, live
  numbers use fixed-width digits, and every statistic names its time window.

### Tests

`dotnet run --project tests/QueueCache.Desktop.Tests -c Release [output]` runs
the view-model contracts against fixtures (no volume or disk is opened), then
renders every page and dialog headlessly in light and dark and writes
screenshots to the output folder (default `artifacts/ui-tests`). Review the
screenshots when changing a view.

Memory-map lifecycle (plans 98–99): while the Caches page and window are visible,
the selected volume gets maps at the cadence above. Other pages and hiding
the main window stop its map requests; a visible pop-out keeps its volume requested.
Returning gets a fresh map. A response is published only while the same volume is still requested
and its cache generation remains current. Partial replies (for example a resize
during collection) are hidden. Stale/unavailable state, removal and allocation
changes clear the prior map. The map tooltip describes within-chunk consecutive
block placement, rather than filesystem fragmentation. Headless tests cover late
selection replies, changed generations, partial maps, resize and stale state.
RAM disk physical maps also disappear when the disk's state is unavailable or
stopped, and return with a fresh running snapshot.
Headless map grouping checks cover 8 GiB and 32 GiB fixtures. This verifies the
rendering contract, not the driver's polling cost with a 32 GiB allocation.

Pop-out and 100 ms refresh tests cover page changes, duplicate opens, minimization,
closing during a pending sample, volume replacement, full-screen/F11/Escape controls,
shared shade legends and light/dark rendering. These are host-safe UI checks;
the earlier two-second map-cost measurements do not establish 100 ms polling cost.


## README screenshots

**App screenshots** (`overview`, `cache`, `cache-map`, `ram-disk`, `ram-disk-physical`, `cache-settings`,
`new-disk` in `docs/images`) are rendered headlessly from the real views with an
invented example setup (drives, disks, sizes and a minute of activity), defined
in `tests/QueueCache.Desktop.Tests/ReadmeImages.cs`. After a UI change, run:

```powershell
dotnet run --project tests/QueueCache.Desktop.Tests -c Release -- --readme docs/images
```

It works on any OS with the .NET SDK, in dark mode, at 1280×860 (the RAM disk
page 1280×960). Change the example in that file, not by editing images.

**CrystalDiskMark screenshots** (`cdm-cache.png`, `cdm-ram-disk.png`) are real
runs; the README's performance table copies their numbers. How to redo them is in
[TESTING.md](TESTING.md#7-readme-benchmark-crystaldiskmark).

## Repository layout

| Path | Purpose |
|---|---|
| `driver/qcache` | Current native dispatch, cache, policy and ABI code |
| `src/QueueCache.Management` | Versioned protocol and device access |
| `src/QueueCache.Operations` | Configuration, persistence and file workloads |
| `src/QueueCache.Cli` | Operator and developer command binding |
| `src/QueueCache.Desktop` | Avalonia desktop app: AXAML views, view-models, live telemetry ([structure](DEVELOPMENT.md)) |
| `src/QueueCache.Developer` | Maintained verification workers and scenarios |
| `tests` | Host-safe protocol, orchestration and UI contracts |
| `build`, `packaging` | Reproducible packaging, signing and installer workflow |
| `developer` | Distinct repository-only setup/recovery helpers |

Open `QueueCache.Managed.slnx` for managed development or `QueueCache.sln` for the
current native x64 driver. Protocol changes require matching native/C# size,
version and bounds checks. A successful build or driver load is not a storage
correctness result.

## Licensing

Current source is distributed under the [MIT License](../LICENSE). The repository
history contains removed Microsoft-sample-derived files that were distributed
under MS-LPL in those revisions; see [third-party notices](../THIRD_PARTY_NOTICES.md)
and the [licensing review](LICENSING_REVIEW.md).
