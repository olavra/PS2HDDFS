# PS2HDDFS — architecture

A Windows desktop app (WPF / .NET 8) that browses a PlayStation 2 internal hard
drive (APA-formatted) from the PC. **Requires administrator** (to open
`\\.\PhysicalDriveN`). Mostly **read-only**: PFS partitions additionally support
**uploading, renaming and deleting files** (no folder create/delete/rename) — see
"PFS write path" below. exFAT and the PPAA header area stay strictly read-only.

For the on-disk formats it parses, see [`FILE_SYSTEM.md`](FILE_SYSTEM.md) (partitioning
& filesystems) and [`FILE_FORMATS.md`](FILE_FORMATS.md) (specific file formats).
For external references, see [`RESOURCES.md`](RESOURCES.md).

---

## Stack

- **.NET 8**, `net8.0-windows`, WPF (`UseWPF`).
- **WPF-UI 4.3.0** (lepoco/wpfui) — Fluent/Windows 11 theme, `FluentWindow`, Mica.
- **SkiaSharp / SkiaSharp.Views.WPF 4.150.1** — animated shader background (`UI/ShaderBackground.cs`).
  Older 2.88.x crashes natively when a `SKRuntimeEffect` shader is drawn on a raster
  surface — 4.150.1 is required, not just "a version that compiles".
- **CommunityToolkit.Mvvm** — `ObservableObject`, `[ObservableProperty]`, `[RelayCommand]`.
- **DiscUtils.Core/Ext/Fat** — referenced but currently **unused** (ext2 browsing not
  implemented; candidates for removal). Note `DiscUtils.Fat` does **not** support exFAT —
  that is why the APA-Jail exFAT reader (`Core/Formats/Exfat`) is hand-written.
- `AssemblyName = PS2HDDFS`, `RootNamespace = PS2DFB` (namespaces stay `PS2DFB.*`).
- Manifest requests `requireAdministrator`. App icon: `ico.png` → `app.ico`.

## Project layout

```
PS2DFB/                         (the csproj lives here; repo root is one level up)
├─ App.xaml(.cs)                WPF-UI theme dictionaries + shared colour brushes
├─ MainWindow.xaml(.cs)         FluentWindow: tree + content list + detail; preview window (code-built)
├─ app.manifest                 requireAdministrator
├─ ico.png / app.ico            application icon
├─ Core/
│  ├─ DiskAccess/
│  │  ├─ DiskEnumerator.cs      lists PhysicalDriveN via Win32 IOCTL (no WMI)
│  │  ├─ IDiskReader.cs         read-abstraction (ReadSectors / ReadBytes)
│  │  ├─ IDiskWriter.cs         write-abstraction (WriteSectors) — separate interface so
│  │  │                         read-only consumers (exFAT, PPAA, most of PFS) are unaffected
│  │  └─ RawDiskReader.cs       CreateFile/ReadFile/WriteFile, GENERIC_READ|GENERIC_WRITE
│  ├─ Formats/
│  │  ├─ Apa/                   ApaConstants, ApaStructs, ApaReader (partition table + HDL headers)
│  │  ├─ Mbr/MbrReader.cs       DOS/MBR partition table (APA-Jail exFAT location)
│  │  ├─ Exfat/ExfatVolume.cs   read-only exFAT mount + directory walk + file read
│  │  ├─ Pfs/PfsVolume.cs       PFS mount + inode-based directory walk + file read
│  │  ├─ Pfs/Pfs{Structs,Codec,Layout}.cs  on-disk struct definitions/codecs/address math
│  │  │                         ported from ps2sdk's libpfs (see "PFS write path" below)
│  │  ├─ Pfs/PfsBitmap.cs       free-zone bitmap allocator (stages changes, doesn't write directly)
│  │  ├─ Pfs/PfsJournal.cs      write-ahead metadata journal (crash-safe commit + mount-time replay)
│  │  ├─ Pfs/PfsWriter.cs       TryCreateFile — the bounded PFS write path (drag-drop upload)
│  │  └─ Ppaa/                  PpaaReader (icon area), IconSys (HDD icon.sys), Ps2Icon (.icn texture)
│  └─ Models/Ps2Models.cs       Ps2Disk, Ps2Partition, Ps2FileEntry, SubPartitionEntry, enums
└─ UI/
   ├─ AppSettings.cs            window layout persistence (JSON in %AppData%\PS2HDDFS)
   ├─ Converters/               BoolToSymbolConverter (folder/document Fluent icon)
   ├─ Icon3DView.cs             Viewport3D control: .icn mesh + texture + icon.sys lighting; orbit camera (drag), wheel zoom, transparent background
   ├─ ShaderBackground.cs       AnimatedShaderBackground (SKElement): 3-pass ShaderToy port with feedback, drawn transparently over Mica
   ├─ ShaderSources.cs          SkSL source for the 3 passes (ported from the original GLSL)
   └─ ViewModels/               MainViewModel, TreeNodeViewModel
```

## Layering

`UI` → `Core.Models` → `Core.Formats` → `Core.DiskAccess`. The Core layer has **no
WPF dependency** (formats return plain data / byte buffers); the UI layer builds
`BitmapSource` etc. from those.

## Data flow

1. **Enumerate** — `DiskEnumerator.GetPhysicalDisks()` probes `PhysicalDrive0..15`.
2. **Open disk** — `MainViewModel.OpenDiskAsync` → `RawDiskReader.Open` →
   `ApaReader.ReadPartitionTable()` walks the APA linked list; HDL game headers read
   for `0x1337` partitions. On **APA-Jail** disks, `MbrReader` + `ExfatVolume` also surface
   the exFAT partition (`DetectExfatPartitions`, matched by the `EXFAT` boot signature) as
   an extra `Ps2Partition` (`IsExfat`). A tree (`TreeNodeViewModel`) is built as
   **disk → group (`APA` / `exFAT`, `NodeKind.Group`) → partitions**, mirroring the two
   coexisting partition tables of an APA-Jail disk. Partition nodes are labelled
   `<name> (<format>)`.
3. **Select partition** — `ShowPartitionContentAsync`:
   - reads the **PPAA** ("Partition Header") via `PpaaReader` (independent of the FS),
   - mounts **PFS** via `PfsVolume.Mount()` if present,
   - `RenderCurrentViewAsync()` fills `ContentItems`, grouped into section headers
     ("Partition Header (PPAA)" and "File system (PFS)") via `Ps2FileEntry.Group`
     + a WPF `CollectionView` group description.
4. **Navigate PFS** — double-click a folder → `EnterDirectoryAsync` (push
   `_navStack`), `..` → `NavigateUpAsync`. Both then call `SyncTreeToCurrentAsync`,
   which lazily expands the left tree along the path and selects the matching node
   (guarded by `_syncingTree` so the programmatic selection doesn't re-trigger
   navigation). Tree nodes are sorted by name; directory nodes lazy-load their
   sub-folders via `LoadTreeChildrenAsync` (works for partition and directory nodes).
   The tree can also drive navigation (`OpenDirectoryFromTreeAsync`).
5. **Preview / extract** — `ReadEntryData` returns bytes for a PPAA resource
   (`Ps2FileEntry.ResourceData`) or a PFS file (`PfsVolume.ReadFile`). The preview
   window (built in code) renders PNG/JPG images, `.icn` textures (`Ps2Icon`),
   `icon.sys`/text, or a hex dump. Extraction reports success/failure in the
   **footer notification area** (right side, auto-clears) — no modal dialogs.
6. **Detail panel** — follows the content-list selection (`ShowEntryDetail`): shows
   the selected file/folder's metadata, or restores the partition/disk detail
   (`_partitionDetailText`) when nothing selectable is selected. A **square inline
   preview** (`PreviewHost`, height bound to its width) sits at the top: a live 3D
   icon (`Icon3DView`) or an image, so previewing needs no popup (`UpdateInlinePreview`).
7. **Upload** — while browsing a mounted PFS directory (`MainViewModel.CanUploadHere`),
   files can be added via the toolbar's **"Upload file(s)…" button** (a normal
   `OpenFileDialog`) — the reliable path — or by dragging files from Explorer onto the
   content list (`ContentList_Drop`), which **only works when the app isn't running
   elevated**: Windows (UIPI) blocks OLE drag-drop from a non-elevated source (Explorer)
   into an elevated window, and this app requires admin for raw disk access, so in
   practice the drop handler is usually a no-op and the button is what people actually
   use. Both paths funnel into the same confirmation (target folder, size, an explicit
   "writes to the real PS2 hard drive, cannot be undone" warning — shown on **every**
   upload, not just the first) and then `PfsVolume.TryCreateFile` per file. See "PFS
   write path" below.
8. **Rename / delete** — the content list's context menu offers "Rename…" and "Delete"
   for PFS **files** (not folders); each confirms (same irreversible-write warning) then
   calls `PfsVolume.TryRenameFile` / `TryDeleteFile`.

## PFS write path

`Core/Formats/Pfs/PfsWriter.cs` implements a deliberately **bounded** subset of PFS
writes — ps2sdk's `libpfs` write algorithms (`bitmap.c`, `dir.c`, `inode.c`, `journal.c`)
ported to C#, verified against the fetched driver source rather than reverse-engineered
from disk dumps. Three operations, all files-only (no folder create/delete/rename):

- **`TryCreateFile`** — new files only; a name collision is rejected (`AlreadyExists`),
  never silently replaced.
- **`TryDeleteFile`** — frees the file's zones (its own inode zone + all content runs) in
  the bitmap and removes its directory entry. The freed bytes are left on disk untouched
  (only the bitmap/dentry change) — same as any real filesystem delete.
- **`TryRenameFile`** — removes the old directory entry and inserts a new one with the
  new name pointing at the *same* inode; the file's own content/inode is never touched.
- **No indirect segment (SEGI) chaining**, for any of the three. If a file's content or a
  directory's growth would need more than the 114 inline `data[]` block-info slots
  (extreme fragmentation, a directory already full of entries, or — for delete/rename —
  a pre-existing file that already uses indirect segments), the operation is rejected
  (`TooFragmented` / `DirectoryFull`) instead of extending the format support this app
  doesn't otherwise implement for reads either (see `docs/FILE_SYSTEM.md`'s "Not
  implemented" note).
- **Crash-safe.** `PfsBitmap` never writes to disk directly — every touched bitmap
  chunk, inode, and dentry block (plus the parent directory's inode, if its size/`data[]`
  changed) are staged in memory and committed together as one `PfsJournal` transaction:
  block contents are written to the journal area first, then the checksummed journal
  header (the "this log is complete and valid" marker) is written last, then the real
  destinations are overwritten, then the journal is cleared. `PfsVolume.Mount()` always
  replays a pending journal (`PfsJournal.Restore`) before anything else, so an
  interrupted operation (crash, USB unplug, PC sleep) either finishes on next mount or
  never happened — it can't leave the filesystem torn. Only a new file's raw content
  zones are written directly, unjournaled: unreferenced content from an interrupted
  write is just leaked space, never corruption, since nothing points to it until the
  (journalled) inode write commits.
- `RawDiskReader` opens `GENERIC_READ | GENERIC_WRITE` (the app already requires
  administrator either way); only an explicit upload/rename/delete ever calls `WriteSectors`.

## UI notes

- `MainWindow` derives from `Wpf.Ui.Controls.FluentWindow` (Mica, `ui:TitleBar`,
  `ExtendsContentIntoTitleBar`).
- `AnimatedShaderBackground` sits behind everything else in the root `Grid`, drawn with
  a transparent clear color so Mica's blur shows through everywhere except near the
  animated glowing circles (a 3-pass ShaderToy port: circles -> feedback bloom trail ->
  composite + vignette, rendered at a downscaled internal resolution and upscaled).
- Three cards (tree / content / detail) split by `GridSplitter`s.
- Content list is a `ListView`+`GridView`; a **custom `ListViewItem` template** gives
  a readable gray selection (white text) instead of WPF-UI's default; a custom
  `GridViewColumnHeader` style removes the classic 3-D look.
- Colours use WPF-UI **dynamic theme brushes** (`CardBackgroundFillColorDefaultBrush`,
  `TextFillColorPrimary/SecondaryBrush`, `DividerStrokeColorDefaultBrush`, …), not
  hardcoded values.

## Threading

All disk I/O runs on `Task.Run`; the VM raises `PropertyChanged`/updates
`ObservableCollection`s marshalled back to the UI thread. `IsBusy` toggles a
`ProgressRing`.

## Build & run

- **`build.bat`** (repo root): self-elevates, kills any running instance, `dotnet
  build -c Release`, offers to relaunch. Use this — it avoids the "exe is locked"
  problem when iterating.
- Manual: `dotnet build -c Release` in `PS2DFB/`; run `bin/Release/net8.0-windows/
  PS2HDDFS.exe` **as administrator**.
- Synthetic parser tests live in a scratch project (not in the repo); they build
  in-memory APA/PPAA/PFS/.icn images and assert the readers against them.

## Known limitations / TODO

- PFS **indirect segments** (`next_segment`) not followed — only inline `data[]`
  (fine for small icon partitions; large files/dirs would truncate).
- **exFAT** (APA-Jail) is browsable read-only; the reader assumes **512-byte sectors** and
  computes absolute LBAs as `uint` (fine to ~2 TB). exFAT files/dirs listing follows the
  FAT or contiguous clusters (NoFatChain); indirect/large reads are chunked.

- **Disk-image** open (`.img/.raw`) is partial: `RawDiskReader` uses a device IOCTL
  for size that returns 0 for a regular file; would need a `FileStream` path.
- Icons: the **3D mesh** (shape 0) is rendered with texture + `icon.sys` lighting via an
  orbit camera (`Icon3DView`). Orientation was solved by negating X **and** Y in the mesh
  (a proper rotation, not a mirror) + a 180° camera azimuth to face the front. Animation
  frames aren't played; only shape 0 is shown.
- Unused **DiscUtils** package references.
- Write support is **PFS-only, files-only** (upload/rename/delete — see "PFS write path"
  above) — exFAT and the PPAA header area stay read-only; no folder create/delete/rename
  anywhere.
- Drag-and-drop upload silently does nothing while the app runs elevated (the normal
  case) — Windows (UIPI) blocks OLE drag-drop from non-elevated Explorer into an elevated
  window. Use the "Upload file(s)…" toolbar button instead.
