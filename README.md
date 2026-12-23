<p align="center">
  <img src="assets/branding/queuecache.png" width="128" alt="QueueCache logo">
</p>

<h1 align="center">QueueCache</h1>

<p align="center">
  <b>RAM caching and RAM disks for Windows.</b><br>
  Make slow drives feel fast, or create disks that live entirely in memory.
</p>

<p align="center">
  <a href="https://github.com/devedse/QueueCache/releases">Download</a> ·
  <a href="#caching-a-drive">Caching</a> ·
  <a href="#ram-disks">RAM disks</a> ·
  <a href="#performance">Performance</a> ·
  <a href="#before-you-use-it">Before you use it</a>
</p>

![QueueCache overview: caches and RAM disks with their status and the RAM they use](docs/images/overview.png)

## What it does

QueueCache puts spare RAM to work in two ways:

- **Cache a drive.** Recently used files and new writes are kept in RAM in front
  of any drive: a hard disk, an SSD or a network disk. Reads come from RAM, and
  saving a file can finish at RAM speed while QueueCache writes it to the disk
  in the background.
- **Create disks in RAM.** A RAM disk for scratch files, a disk image loaded
  completely into RAM, or a disk image file with a RAM cache in front.

One app shows everything: what is in RAM, what is not yet on disk, and live
activity. It sits in the notification area and starts when you sign in.

## Caching a drive

Choose a drive, how much RAM it may use, and how saving a file should behave:

| Mode | When a program saves a file | Good for |
|---|---|---|
| **Fast** | The save finishes in RAM; QueueCache writes it to the disk moments later. | Games, build output, downloads: anything you can get back |
| **Strict** | The save waits until the data is on the disk. Reads still come from RAM. | Documents and anything you cannot lose |

Each drive letter gets its own cache (NTFS, ReFS, FAT32 and exFAT). With
**Start with Windows**, the cache comes back after every restart.

![A drive's cache: what is in RAM, how much is not yet on disk, and live activity](docs/images/cache.png)

The **memory map** shows how the cache's RAM is used, like a disk defragmenter.
Squares show 256 KiB chunks, grouped for larger caches, coloured by what they
hold. Marks show scattered disk blocks within a chunk. Sequential data fills new
chunks in ascending order for faster RAM reads.

![Memory map: usage and block placement across the cache's RAM](docs/images/cache-map.png)

## RAM disks

Create one from **Virtual disks → New disk**:

| Kind | What it is | When it stops |
|---|---|---|
| **RAM disk** | An empty disk in RAM. The fastest option. | Everything on it is erased. |
| **Image in RAM** | A `.vhdx` disk image loaded completely into RAM. **Save** copies it back. | It saves first (you can choose to discard instead). |
| **Disk image with RAM cache** | A `.vhdx` file that stays on disk, with a RAM cache in front. | Pending writes go to the file first; the data stays in the file. |

Any of them can start with Windows. After a crash or power cut, a RAM disk is
empty and an image in RAM is back at its last save.

![A RAM disk: space used, totals since start and live activity](docs/images/ram-disk.png)

A running RAM disk or image in RAM also shows where its memory sits in the
machine's physical RAM.

## Performance

[CrystalDiskMark](https://crystalmark.info/en/software/crystaldiskmark/) 9.0.3,
default test (1 GiB, 5 passes), on the test machine below. The cache columns were
measured with QueueCache 0.4.687.1, the RAM disk with 0.4.583.1.

| Test machine | |
|---|---|
| Host | AMD Ryzen 9 9955HX (16 cores), Proxmox VE 9.2 |
| Virtual machine | Windows 11 Pro, 4 vCPUs, 16 GB RAM |
| Drive Q: | 200 GB virtual SSD on Ceph network storage |

<p align="center">
  <img src="docs/images/cdm-cache.png" width="49%" alt="CrystalDiskMark on Q: with a 2 GiB Fast cache">
  <img src="docs/images/cdm-ram-disk.png" width="49%" alt="CrystalDiskMark on a 4 GiB RAM disk">
</p>

| MB/s | Q: cache paused | Q: with 2 GiB Fast cache | 4 GiB RAM disk |
|---|---:|---:|---:|
| Sequential read (SEQ1M Q8T1) | 662 | 40,591 | 47,583 |
| Sequential write (SEQ1M Q8T1) | 266 | 20,908 | 24,434 |
| Random 4K read (RND4K Q1T1) | 19.4 | 1,306 | 1,657 |
| Random 4K write (RND4K Q1T1) | 5.1 | 1,095 | 1,310 |

The test file fits in RAM, so this shows what QueueCache does for data that is
already in its cache: reads come from RAM, and in Fast mode writes finish before
they reach the disk. "Cache paused" is the same drive with QueueCache installed
but not caching. How much of this you see depends on your disk and your programs:
data that is not in RAM yet still comes from the disk, and once a long write has
filled the cache it continues at the disk's own speed. New caches write their data
to the disk while programs are still writing, so large copies and many small files
reach the disk sooner.

Every other measurement, and the reasons behind the defaults, are in
[performance](docs/PERFORMANCE.md). How QueueCache compares with other RAM disks
and RAM caches, including where it is slower: [comparison](docs/COMPARISON.md).

## Getting started

QueueCache needs Windows 11, version 24H2 or later, on an x64 PC. Setup stops on older
Windows and on Arm PCs before it changes anything. Windows Server is not supported.

Stable releases use Microsoft-signed drivers. Leave Secure Boot on and test mode off.
Beta and Alpha use test-signed drivers. They require Secure Boot off and Windows test
signing on (`bcdedit /set testsigning on` from an administrator terminal, then restart).
On these builds, Windows may ask you to confirm installation of the RAM disk driver.

1. Download the installer from the [latest Stable release](https://github.com/devedse/QueueCache/releases/latest)
   and run it while the PC is online: Windows checks that the driver certificates are still valid.
2. Restart Windows when prompted. If no restart is needed, leave **Open QueueCache** checked to open the app when you finish.
3. Open QueueCache from the notification area if needed, then:
   - **Caches** → choose a drive → **Add cache**, or
   - **Virtual disks** → **New disk**.

<p align="center">
  <img src="docs/images/cache-settings.png" width="48%" alt="Cache settings: RAM size, Fast or Strict, start with Windows">
  <img src="docs/images/new-disk.png" width="48%" alt="New disk: RAM disk, image in RAM or disk image with RAM cache">
</p>

### Updates

Open **Updates** to choose a channel or **Check for updates**. A green dot next to
**Updates** and a notice in the tray menu tell you when an update is available.
**Automatic update checks** is on by default. QueueCache checks at startup, including
when it starts in the notification area, and hourly while running. Turn it off to
check only when you click the button. QueueCache remembers your choice.

**Stable** uses Microsoft-signed drivers and is the default. **Beta** adds test
builds from master. **Alpha** also includes development branches. These test builds
are for lab machines only. The Updates page shows the current boot state and enables both
test channels only with test signing on and Secure Boot off.

Stop any running virtual disks, select **Download and install**, then follow setup.
QueueCache never downloads an installer automatically or downgrades your version.
When both drivers are unchanged and verified, setup updates the applications
without asking for a restart. In-app updates replace the old desktop scripts and
their unattended checks.

You can also manage caches and disks from an administrator terminal:

```powershell
qcache volume list
qcache policy apply D: --budget-mib 4096 --accept-volatile-flush --save   # Fast cache, 4 GiB
qcache disk create --mode ram --size-mib 8192 --letter R                  # 8 GiB RAM disk
```

## Before you use it

QueueCache is young and not battle-tested. It runs as a driver in Windows'
storage stack, so a bug can crash Windows or damage data. In Fast mode and on
RAM disks, data that is only in RAM is lost when Windows crashes or the power
fails. Keep backups, start with data you can afford to lose, and use it at your
own risk. What is known to be limited or not yet tested is listed in
[known issues](docs/KNOWN_ISSUES.md).

## For developers

Building, the command line in full, the verification runner and the design
documents: see [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md).

QueueCache is released under the [MIT License](LICENSE). The
[third-party notices](THIRD_PARTY_NOTICES.md) cover the embedded icons and the
Microsoft sample files that earlier revisions contained.
