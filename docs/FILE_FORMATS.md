# PS2 internal HDD — file format reference

Reference notes for the specific binary/text file formats PS2HDDFS decodes, as opposed
to the partitioning/filesystem layers they live inside (see [`FILE_SYSTEM.md`](FILE_SYSTEM.md)
for APA, PFS, and exFAT). All multi-byte fields are **little-endian**. Sector size is
**512 bytes** everywhere.

This documents *what the code implements* and *why*, with the authoritative sources.
Keep it in sync with `PS2DFB/Core/Formats/**` when the parsers change.

---

## 1. PPAA — "Parent Partition Attribute Area" (the partition header / icon area)

A fixed binary block at byte `0x1000` (sector 8) of a PFS partition, **not** part of
the filesystem itself (see [`FILE_SYSTEM.md`](FILE_SYSTEM.md) §2 for PFS). Holds Sony
HDD-OSD / Browser 2.0's 3D icon (`icon.sys`, `list.ico`, `del.ico`), `system.cnf`, and
an optional boot KELF/KIRX. 512-byte header, then the files it indexes. Magic
`"PS2ICON3D"`.

```c
#define PPAA_START 0x1000          // byte offset within the partition (= sector 8)
typedef struct {
    char magic[9];   // "PS2ICON3D"
    char reserved[3];
    int  version;    // 0
    struct { u32 offset; u32 size; } file[62];   // header total = 512 bytes
} ppaa_t;
```

- Entry table starts at byte `0x10`; each entry is 8 bytes.
- `file[i].offset` is relative to the PPAA base (sector 8), a multiple of 512.
- Absolute location of a file: `partitionStartLba + 8 + offset/512`.
- Fixed index → name: `0 system.cnf`, `1 icon.sys`, `2 list.ico`, `3 del.ico`,
  `4 boot.kelf`, `5 boot.kirx`.

Implemented in `Core/Formats/Ppaa/PpaaReader.cs`.

---

## 2. PS2 3D icon (`.icn` / `.ico`)

Both the mesh (shape 0) and the 128×128 texture are decoded (`Ps2Icon.DecodeMesh` /
`Ps2Icon.Decode`) and rendered in a WPF `Viewport3D` (`UI/Icon3DView.cs`) with the
`icon.sys` lighting.

Header (20 bytes, `<5I`):
| Off | Field |
|-----|-------|
| 0x00 | magic `0x00010000` |
| 0x04 | animation_shapes |
| 0x08 | tex_type (bit `0x08` = RLE-compressed) |
| 0x0C | fixed `0x3F800000` (1.0f) |
| 0x10 | vertex_count |

- Vertex segment: `vertex_count * (8*animation_shapes + 16)` bytes, then an animation
  segment, then the texture at the **end of the file**. Per vertex, in order:
  `animation_shapes ×` coord `<3h,H>` (8 B each) · normal `<3h,H>` (8 B) · UV `<2h>` (4 B) ·
  colour `<4B>` (4 B). Coords/normals/UVs are `/4096` fixed-point; triangle list
  (every 3 vertices = 1 triangle). We render shape 0 with Y flipped (PS2 is Y-down).
- **`icon.sys` lighting fields** (HDD text): `lightdir0..2` (x,y,z), `lightcol0..2`
  (r,g,b), `lightcolamb` (ambient r,g,b), `bgcol0..3` (background gradient corners).
- **Texture = 128×128 × 16bpp.** Uncompressed = the last `32768` bytes.
  Compressed = an RLE `u16` stream (self-describing `u32` size prefix at the tail).
- RLE (Martin Akesson scheme): read `u16 code`; if `code < 0xFF00` the next `u16` value
  repeats `code` times; if `code >= 0xFF00` the next `0x10000 - code` values appear once.
- **Texel = 5-5-5 with RED in the low bits**: `bits 0-4 = R, 5-9 = G, 10-14 = B`
  (each ×8 to 8-bit). *We had R/B swapped at first — this order is confirmed against a
  real disk (Clock Tower cover rendered correctly).*

Implemented in `Core/Formats/Ppaa/Ps2Icon.cs`.

---

## 3. HDD `icon.sys`

Unlike the **binary** memory-card `icon.sys`, the HDD-OSD flavour is a **plain UTF-8
text** file beginning with `PS2X` (or `PS2D`), made of `key=value` lines
(`title0`, `title1` — max 16 chars each — background colours, lighting).

Implemented in `Core/Formats/Ppaa/IconSys.cs`.

---

## Sources

- **hdl-dump** — PPAA (`apa.h`/`apa.c`, `ppaa_partition_t`, `PPAA_MAGIC`):
  <https://github.com/ps2homebrew/hdl-dump>
- **Martin Akesson, "PS2 Icon Format v0.5"** — `.icn` layout & RLE:
  <https://www.ps2savetools.com/ps2icon-0.5.pdf>
- **ps2mc-browser** — reference `.icn` parser (texel order, RLE):
  <https://github.com/caol64/ps2mc-browser>
- **wLaunchELF_ISR_HDD** (israpps) — header/attribute injection:
  <https://github.com/israpps/wLaunchELF_ISR_HDD>
