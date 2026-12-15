# Licensing and provenance

The current QueueCache source tree is MIT-licensed. `LICENSE` is the plain MIT
text with the copyright lines of Olof Lagerkvist (2015-2026) and Devedse (2026).
It no longer carries the earlier preamble that excepted Microsoft sample files,
because no current file needs that exception.

The A04 cleanup (commit `7979804`, 2026-09-21) removed the legacy driver,
diagnostic filter and log-reader sources that carried whole-file Microsoft
Limited Public License exceptions. No retained current source file was
identified as containing those compared DiskPerf or CLASSPNP implementations.

The repository history still contains those files. In revisions where they are
present, their restored copyright notices, that revision's `LICENSE` preamble and
`THIRD_PARTY_NOTICES.md` and the bundled `LICENSES/MS-LPL.txt` describe the
applicable MS-LPL terms. The license copy remains in the current tree to support
historical checkouts and source archaeology; it does not change the license of
current MIT files.

The prior comparison covered the old `mainwdm.cpp`/`qcache.h` lifecycle code,
`legacy/scsichk` DiskPerf-derived driver and `legacy/scsilog/debug.cpp`
CLASSPNP-derived diagnostic helpers. The removed `qcache.h` also kept the
original acknowledgment of Mayur Thigale's LoopBack Filter Driver as early
inspiration; no current file carries it. Git history is the archive for that
removed material; no replacement copy is kept in the product tree.

Current driver dispatch, cache, policy and verification sources were retained as
the product implementation. Ordinary use of Windows driver APIs and structures is
not treated as incorporation of the removed samples. If future provenance evidence
shows otherwise, update the notices before distribution.

The December 2026 recheck for stabilization item R15 found no MS-LPL, Microsoft
copyright, DiskPerf or CLASSPNP header or function name in the current tree
outside the licensing documents, `docs/history` and one comment naming Windows'
classpnp behaviour. Comparing the current driver and managed source lines of 30 or
more characters with the removed files matched only generic statements (status
returns, event initialization) and the unused `ACCESS_FROM_CTL_CODE` macro, which
`driver/qcache/qcstats.h` has carried since its own 2015 revision and which was
never listed as an exception. Every historical revision that contains the
removed files has the excepting `LICENSE` preamble and a notice listing each of
them.

External SDK/WDK headers, Visual Studio components, NuGet packages, .NET runtime,
Avalonia and installer tooling remain separately licensed dependencies. Review
their redistribution terms independently of this source license. The desktop app
also ships FluentAvaloniaUI and CommunityToolkit.Mvvm (both MIT) and embeds icon
paths from Fluent UI System Icons (MIT, see `THIRD_PARTY_NOTICES.md`).

Open before distribution: the package and installer ship the self-contained .NET
runtime and the applications' NuGet libraries without their license or notice
texts. Among them are Avalonia with SkiaSharp, HarfBuzzSharp and ANGLE native
assets, System.CommandLine, System.Management and
Microsoft.Windows.EventTracing.Processing with its native toolkit, whose license
is Microsoft's Trace Processing license rather than MIT. Decide which notices the
binary packages must carry.
