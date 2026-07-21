# PS2HDDFS

Windows desktop app (WPF / .NET 8) to **browse a PlayStation 2 internal hard drive**
(APA-formatted) from the PC. Requires administrator. Mostly read-only: PFS partitions
additionally support **uploading, renaming and deleting files** (no folder operations) —
see `docs/ARCHITECTURE.md`'s "PFS write path" section before touching `Core/Formats/Pfs`.

The C# project is in `PS2DFB/` (`AssemblyName = PS2HDDFS`, namespaces stay `PS2DFB.*`).

## Documentation

- [`docs/CODE.md`](docs/CODE.md) — code guidelines

- [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) — app structure, layers, data flow, build/run, limitations.

- [`docs/FILE_SYSTEM.md`](docs/FILE_SYSTEM.md) — partitioning & filesystem reference (APA, PFS, APA-Jail/exFAT) with byte offsets and sources. **Read this before touching `Core/Formats/{Apa,Pfs,Mbr,Exfat}`.**

- [`docs/FILE_FORMATS.md`](docs/FILE_FORMATS.md) — file format reference (PPAA header, `.icn`, `icon.sys`) with byte offsets and sources. **Read this before touching `Core/Formats/Ppaa`.**

- [`docs/RESOURCES.md`](docs/RESOURCES.md) — all external links/sources, grouped.

- [`docs/BUILD.md`](docs/BUILD.md) — all related to build the application.