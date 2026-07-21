# Build & run

- Preferred: run **`build.bat`** (repo root). It self-elevates, closes any running
  instance (which otherwise locks the `.exe`), builds Release, and offers to relaunch.
- Manual: `dotnet build -c Release` in `PS2DFB/`, then run
  `bin/Release/net8.0-windows/PS2HDDFS.exe` **as administrator**.
- The app needs admin + a real PS2 HDD to exercise end-to-end; parser logic is best
  validated with synthetic in-memory images (see ARCHITECTURE.md → Build & run).


