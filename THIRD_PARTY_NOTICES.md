# Third-party notices

The current QueueCache source tree is distributed under the
[MIT License](LICENSE). No file in this revision is under the Microsoft Limited
Public License (MS-LPL) or another whole-file license exception.

## Fluent UI System Icons

The desktop app embeds vector path data for a few icons from
[Fluent UI System Icons](https://github.com/microsoft/fluentui-system-icons)
(`src/QueueCache.Desktop/Themes/Icons.axaml`), Copyright (c) 2020 Microsoft
Corporation, used under the MIT License; its text is at
[LICENSES/FluentUI-System-Icons-MIT.txt](LICENSES/FluentUI-System-Icons-MIT.txt).

## Dependencies

External SDK/WDK headers, Visual Studio components, .NET packages and installer
tools are separate dependencies governed by their own terms. They are not covered
by the repository's MIT grant merely because the build references them. The
self-contained .NET runtime and the NuGet libraries that the package and the
installer carry with the applications remain under their own licenses.

## Microsoft sample files in earlier revisions

Earlier revisions contained modified Microsoft DiskPerf and CLASSPNP sample
files: `mainwdm.cpp` and `qcache.h` of the old driver, the `scsichk` driver
(`scsichk.c`, `scsichk.inf`, `scsichk.rc`) and `scsilog/debug.cpp` (under
`qcache/`, `scsichk/` and `scsilog/`, later `driver/qcache/` and `legacy/`).
In every revision where they are present, that revision's
`THIRD_PARTY_NOTICES.md` lists them as whole-file exceptions distributed under
MS-LPL, and its `LICENSE` states that they are not offered under MIT. Commit
`7979804` (2026-09-21) removed them; the
[licensing review](docs/LICENSING_REVIEW.md) records that cleanup. The license
text remains at [LICENSES/MS-LPL.txt](LICENSES/MS-LPL.txt) so a historical
checkout retains an adjacent copy of the referenced terms.
