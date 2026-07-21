# PS2 internal HDD — partitioning & filesystem reference

Reference notes for how the disk is partitioned and how its filesystems are laid out.
All multi-byte fields are **little-endian**. Sector size is **512 bytes** everywhere.

This documents *what the code implements* and *why*, with the authoritative sources.
Keep it in sync with `PS2DFB/Core/Formats/**` when the parsers change.

For the binary file formats read *inside* these filesystems (PPAA header, `.icn`/`.ico`
icons, `icon.sys`), see [`FILE_FORMATS.md`](FILE_FORMATS.md).

---

## 0. Big picture — disk layout

A PS2 internal HDD is a stack of independent formats, outer to inner:

1. **APA partition table** (§1) — at LBA 0, a linked list of partition headers.
   Each partition has a `type` (PFS, HDL game, Linux, swap, MBR) and a start/length in sectors.
2. **PFS filesystem** (§2) — the actual filesystem: superblock, zones, inodes, directories.
3. **APA-Jail** (§3) — some disks additionally carry an MBR/GPT + **exFAT** partition
   alongside the APA table, for PC-side access. Optional, disk-dependent.

Each is implemented independently under `Core/Formats/<Apa|Pfs|Mbr|Exfat>/` and
documented in its own section below. (A partition also carries a **PPAA** header — a
fixed binary block separate from the filesystem — see [`FILE_FORMATS.md`](FILE_FORMATS.md).)

---

## 1. APA partition table

Doubly-linked list of 512-byte partition headers starting at LBA 0. Walk via the
`next` field until 0. Magic `0x00415041` ("APA\0") at offset `0x04`.

Key header fields (offsets valid for the common PASSMAX=8 layout):

| Off | Type | Field |
|-----|------|-------|
| 0x00 | u32 | checksum |
| 0x04 | u32 | magic `0x00415041` |
| 0x08 | u32 | next (LBA of next header, 0 = end) |
| 0x0C | u32 | prev |
| 0x10 | char[32] | id (partition name, e.g. `__system`, `PP.SLES-xxxxx.NAME`) |
| 0x40 | u32 | start (LBA) |
| 0x44 | u32 | length (sectors) |
| 0x48 | u16 | type (`0x0100`=PFS, `0x1337`=HDL game, `0x0083`=Linux, `0x0082`=swap, `0x0001`=MBR) |
| 0x4A | u16 | flags (`0x01` = sub-partition) |
| 0x4C | u32 | nsub (sub-partition count) |
| 0x0100 | entry[] | sub-partition table: 12 × {u32 start, u32 length} |

The partition ALWAYS starts at the sector its header lives at, so trust the LBA you
read from rather than the `start` field. HDL games store an `HdlGameHeader`
(magic `0xDEADFEED`) at byte `0x101000` inside the partition (title, startup path,
disc type).

Implemented in `Core/Formats/Apa/`.

---

## 2. PFS filesystem

Follows ps2sdk `libpfs`. Lives in the APA main partition (subpart 0) plus its APA
sub-partitions (subparts 1..n).

### Superblock
At the **fixed** sector `PFS_SUPER_SECTOR = 8192` of subpart 0 (magic `0x50465300`).

| Off | Field |
|-----|-------|
| 0x00 | magic `0x50465300` |
| 0x10 | zone_size (bytes, e.g. 8192) |
| 0x18 | log blockinfo |
| 0x20 | **root** blockinfo (number@0x20, subpart@0x24, count@0x26) |

### Zone → LBA mapping
`zoneSectors = zone_size / 512`.
`LBA(sub, zone) = subpartBase(sub) + zone * zoneSectors`, where
`subpartBase(0) = partition.StartLba` and `subpartBase(k) = APA sub-partition[k-1].start`.

### blockinfo (8 bytes)
`{ u32 number; u16 subpart; u16 count; }` — `count` = contiguous zones.

### inode / segment descriptor (1024 bytes, magic `"SEGD"` = `0x53454744` at 0x04)
| Off | Field |
|-----|-------|
| 0x04 | magic `SEGD` |
| 0x28 | `data[114]` blockinfo array (data[0] = self; real content from data[1]) |
| 0x3D0 | mtime (pfs_datetime, 8 B) |
| 0x3D8 | size (u64) |
| 0x3E4 | number_data (used entries in data[]) |

### directory entry (dentry)
Packed in the directory's data zones:
```
u32 inode; u8 sub; u8 pLen; u16 aLen; char name[pLen];
```
- Advance to next entry by `aLen & 0x0FFF` (allocated length).
- Type = `aLen & 0xF000`: `0x1000` = directory, `0x2000` = file (FIO_S_IFDIR/IFREG).
- Target inode is at blockinfo `{number = inode, subpart = sub}`.
- Skip `.` and `..`.

**Not implemented:** indirect segments (`next_segment`). Only the inline `data[]`
array is followed — fine for small partitions; huge files/dirs would truncate.

Implemented in `Core/Formats/Pfs/PfsVolume.cs`.

---

## 3. APA-Jail — MBR + exFAT coexisting with APA

Modern PSBBN Definitive Project disks use **APA-Jail**: the disk carries *both* the
APA partition table (so the PS2 sees its partitions) *and* a standard **MBR** (so a PC
sees an exFAT partition) — in the same sector 0. The two structures do not overlap:
APA uses bytes `0x00–0x160`, the MBR partition table lives at `0x1BE` and its signature
`0x55AA` at `0x1FE`. A signature string (e.g. `APAJ-A2` at byte `0xE0`) marks the variant.

**MBR partition table** — four 16-byte entries at byte `0x1BE` of LBA 0:

| Off | Type | Field |
|-----|------|-------|
| 0x04 | u8 | partition type (`0x07` = exFAT/NTFS/IFS, `0x17` = the same but *hidden*) |
| 0x08 | u32 | start LBA (absolute) |
| 0x0C | u32 | sector count |

The `0x17` (hidden) entries just fence off the APA region so Windows won't touch it;
their first sector is zeroed (no filesystem). The browsable data lives in the `0x07`
entry, whose first sector is the **exFAT VBR**. We therefore locate exFAT by reading the
MBR and probing each entry's first sector for the `EXFAT` signature, rather than trusting
the type byte. (Some APA-Jail variants use GPT instead of MBR; the same VBR probe applies.)

Implemented in `Core/Formats/Mbr/MbrReader.cs`.

### exFAT volume (read-only)

DiscUtils cannot read exFAT, so `Core/Formats/Exfat/ExfatVolume.cs` parses it directly.
The boot sector (VBR) at the partition's first sector — fields are **relative to the
partition start** (except `PartitionOffset`, which is the absolute start LBA):

| Off | Field |
|-----|-------|
| 0x03 | OEM name `"EXFAT   "` (8 bytes, the mount check) |
| 0x40 | PartitionOffset (u64, absolute LBA) |
| 0x48 | VolumeLength (u64, sectors) |
| 0x50 | FatOffset (u32, sectors) |
| 0x58 | ClusterHeapOffset (u32, sectors) |
| 0x5C | ClusterCount (u32) |
| 0x60 | RootDirFirstCluster (u32) |
| 0x6C | BytesPerSectorShift (u8) — `9` = 512 |
| 0x6D | SectorsPerClusterShift (u8) — e.g. `6` = 64 sectors = 32 KB clusters |

- **Cluster → LBA**: clusters are numbered from 2.
  `LBA(N) = partitionStart + ClusterHeapOffset + (N − 2) × sectorsPerCluster`.
- **FAT**: a u32-per-cluster table at `partitionStart + FatOffset`. Follow a chain until an
  entry `≥ 0xFFFFFFF8` (end of chain). The **root directory** is always FAT-chained.
- **NoFatChain**: when a file/dir's Stream-Extension flag bit `0x02` is set, its data is
  *contiguous* and the FAT is not maintained for it — read consecutive clusters instead.
  We carry this flag (`ExfatContiguous`) and the `DataLength` from the parent's entry.
- **Directory entries** (32 bytes each), a "set" per file/dir:
  - `0x85` **File**: `SecondaryCount@0x01`, `FileAttributes@0x04` (bit `0x10` = directory),
    `LastModifiedTimestamp@0x0C`.
  - `0xC0` **Stream-Extension**: `GeneralSecondaryFlags@0x01` (bit `0x02` = NoFatChain),
    `NameLength@0x03`, `FirstCluster@0x14` (u32), `DataLength@0x18` (u64).
  - `0xC1` **File-Name**: 15 UTF-16LE chars at `0x02`; concatenate across entries up to
    `NameLength`.
  - `0x83` **Volume Label** (used for the partition name); `0x00` ends the directory;
    high bit (`0x80`) clear = unused entry.
- **Timestamp** (u32): `sec/2` [0-4], `min` [5-10], `hour` [11-15], `day` [16-20],
  `month` [21-24], `year−1980` [25-31].

We reuse `Ps2FileEntry.InodeBlock` as the exFAT *first cluster* and set `IsExfatEntry`.
The app browses the whole exFAT tree and reads/extracts files (PS2/PS1 ISOs, `+OPL/ART`
covers, homebrew) exactly like PFS.

Implemented in `Core/Formats/Exfat/ExfatVolume.cs`.

---

## Sources

- **hdl-dump** — APA header (`apa.h`/`apa.c`): <https://github.com/ps2homebrew/hdl-dump>
- **ps2sdk libpfs** — PFS structs & constants (`iop/hdd/libpfs`, `PFS_SUPER_SECTOR=8192`,
  `PFS_SEGD_MAGIC`): <https://github.com/ps2dev/ps2sdk>
- **PSBBN Definitive Project / OSDMenu** — the PSBBN ecosystem context (exFAT vs APA,
  PS1-in-exFAT): <https://github.com/CosmicScale/PSBBN-Definitive-Project>,
  <https://github.com/pcm720/OSDMenu>
- **APA-Jail** — the hybrid APA + MBR/GPT + exFAT layout: PSX-Place "APA JAIL" thread and
  Open-PS2-Loader issue #519 (`"APA Jail", a hybrid APA/GPT disk`).
- **Microsoft exFAT file system specification** — VBR fields, cluster heap, FAT, directory
  entry types (`0x85`/`0xC0`/`0xC1`/`0x83`), NoFatChain, timestamps:
  <https://learn.microsoft.com/windows/win32/fileio/exfat-specification>
