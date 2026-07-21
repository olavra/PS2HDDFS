# Resources & references

External sources consulted while building PS2HDDFS, grouped by topic. The
format-specific ones are also cited inline in [`FILE_SYSTEM.md`](FILE_SYSTEM.md) and
[`FILE_FORMATS.md`](FILE_FORMATS.md).

## PS2 HDD formats & tooling (authoritative)

- **hdl-dump** — APA partition format and the PPAA "Partition Header" / icon area
  (`apa.h`/`apa.c`: `ppaa_partition_t`, `PPAA_MAGIC = "PS2ICON3D"`, `PPAA_START 0x1000`).
  <https://github.com/ps2homebrew/hdl-dump>
- **ps2sdk — libpfs** — PFS filesystem structures & constants
  (`iop/hdd/libpfs`: `pfs_super_block`, `pfs_inode` / `SEGD`, `pfs_dentry`,
  `PFS_SUPER_SECTOR = 8192`, `PFS_SEGD_MAGIC = 0x53454744`).
  <https://github.com/ps2dev/ps2sdk>
  - PFS dir iteration reference: `iop/hdd/libpfs/src/dir.c`
- **Martin Åkesson — "PS2 Icon Format v0.5" (2003)** — the `.icn` 3D-icon layout,
  vertex/animation segments, BGR555 texture and the RLE scheme.
  <https://www.ps2savetools.com/ps2icon-0.5.pdf>
- **ps2mc-browser** — a working PS2 save-icon renderer; reference for the `.icn`
  header, texel channel order and RLE decode. <https://github.com/caol64/ps2mc-browser>
- **"Parsing the PS2 Game Save 3D Icon"** — walkthrough of the `.icn` format.
  <https://babyno.top/en/posts/2023/10/parsing-ps2-3d-icon/>
- **icon.sys format notes** (memory-card vs HDD text variant).
  <https://www.ps2savetools.com/documents/iconsys-format/>

## PS2 HDD utilities (behaviour reference)

- **wLaunchELF_ISR_HDD** (israpps) — injects/extracts icons & data to the APA
  partition header; confirms the header-injection model.
  <https://github.com/israpps/wLaunchELF_ISR_HDD>
- **wLaunchELF / uLaunchELF** — the de-facto PS2 HDD file browser.
  <https://github.com/AKuHAK/uLaunchELF>
- **pfsshell** — PC-side PFS access (mkfs/ls/get/put). <https://github.com/ps2homebrew/pfsshell>
- **apascan** — Linux APA partition scanner. <https://github.com/chewi/apascan>
- **PFS BatchKit Manager** — PS2/PSX HDD manager (icons, headers).
  <https://github.com/GDX-X/PFS-BatchKit-Manager>

## PSBBN ecosystem (Alvaro's setup)

- **PSBBN Definitive Project** — the setup installed on Alvaro's PS2 HDD; APA vs exFAT
  layout, PS1-games-move-to-exFAT changelog, ATA BDM Assault, POPStarter.
  <https://github.com/CosmicScale/PSBBN-Definitive-Project>
- **ATA-Assault** (saildot4k) — ATA/DEV9 BDM drivers that let POPStarter read the
  internal HDD as if USB. <https://github.com/saildot4k/ATA-Assault>
- **OSDMenu** (pcm720) — OSDSYS / HDD-OSD (Browser 2.0) patches; confirms
  `icon.sys` / `list.icn` for the Browser. <https://github.com/pcm720/OSDMenu>
- **HDD-OSD Icon Database** (CosmicScale). <https://github.com/CosmicScale/HDD-OSD-Icon-Database>
- Forum background (Browser 2.0, "recover icon files from the HDD partition header",
  APA Partitionology) — PSX-Place and ps2-home threads.

## Development stack

- **WPF-UI** (lepoco/wpfui) — Fluent design for WPF. <https://github.com/lepoco/wpfui> ·
  docs <https://wpfui.lepo.co/>
- **CommunityToolkit.Mvvm**. <https://learn.microsoft.com/dotnet/communitytoolkit/mvvm/>
- **DiscUtils** (currently unused). <https://github.com/DiscUtils/DiscUtils>
