# AdTrim

A Windows desktop editor for trimming commercials out of recorded TV - designed for the kind of MPEG-2 + AC3 broadcast captures that come out of Plex DVR, NextPVR, MythTV, and similar over-the-air recording stacks.

AdTrim is a *manual* editor: you mark the cut points, review transitions, and export. **Analyze ad breaks** can suggest where the breaks are, but its suggestions are experimental markers for you to review. By default each suggested break starts out excluded (**Edit > Settings > Editing**); exclusion only changes what is exported, never the recording itself. It's the tool you reach for when you want frame-accurate control over the output, or when an automatic tool got it 95% right and you want to clean up the last 5%.

> **Status:** usable but rough. Built primarily for one person's workflow (mine). Released publicly because others may find it useful.

> **Repository:** [github.com/adtrim/adtrim](https://github.com/adtrim/adtrim). File issues and pull requests there.

---

## What it does

- **Loads** `.mp4` and single-program MPEG transport stream (`.ts`) recordings without re-muxing the source. TS files containing multiple programs are rejected rather than selecting an unrelated audio track. Recordings with damaged packets still open and export; the damage is carried into the output.
- **Imports chapters** from MP4 files that already have `Commercial X` / `Part X` chapter atoms (e.g. Plex DVR post-processed output) and uses them as starting cut points.
- **Separate recording windows** - use File > New window (Ctrl+N), or launch AdTrim again. Each window edits one recording. Opening a file from Explorer reuses an empty window or opens another; opening the same recording again activates its existing window.
- **Timeline editing** - drop split markers, drag them to refine, toggle segments as kept/excluded, undo/redo freely.
- **Chapter names** - right-click a segment and choose **Rename segment**. Names are saved with the project and become chapter names in the exported MP4. Renaming supports undo/redo.
- **Hardware export** - choose Automatic, a detected NVIDIA/Intel/AMD adapter, or Software. Opening the window only lists devices; there is no startup benchmark. Explicit GPU and Software choices export directly. Automatic uses valid cached results or evaluates options as the first export step. Evaluate options tests every option and shows results beside the export controls, including the fastest successful result, without changing your selection. Measured test times also appear in the encoder dropdown. A missing GPU or hardware encoder failure evaluates alternatives and asks which option to use to restart the entire export. Input, disk and permission errors do not trigger GPU evaluation. Results expire after seven days or when FFmpeg, adapters, or driver details change; unknown driver versions are not cached. Hardware exports can differ in size and quality. Decoding and deinterlacing use the CPU.
- **Collapse excluded scenes** - press **P** or use the visible toggle button to switch between editing the full recording and playing only the kept scenes. Click the eye icon at a join to play from two seconds before that cut and review the transition. Tab keeps its normal focus-navigation role.
- **Timeline navigation** - **Home** jumps to the start, **End** to the end, and **0-9** to percentage stops. These use the kept timeline when excluded scenes are collapsed. Drag anywhere on the timeline except a marker to scrub; both panes follow, and releasing lands on the exact frame.
- **Review workflow** - imported chapter titles remain visible. **Shift+C** confirms the current split and selects the next unconfirmed split; **N** moves to the next unconfirmed split without confirming.
- **Frame-accurate refinement** - for each split, runs a local ffprobe pass to find the precise frame boundary, snapping the cut to a real keyframe / scene change.
- **mpv-based preview** - fast scrubbing on MPEG-2 sources (50-150 ms per seek, vs. ~1 s with the LibVLC backend it replaced).
- **Export** - produces MP4 or TS with H.264 video, CPU bwdif deinterlacing, and the probe-selected primary audio stream copied from the source. MP4 is the initial default; AdTrim remembers the last format you selected, including after restart. **Delete project sidecar** starts off and also remembers your last selection; deletion happens only after a successful export. MP4 exports include named chapters. TS exports do not include chapter markers or chapter names; a notice appears when TS is selected. Unsupported audio/container combinations fail clearly without automatic audio conversion.
- **Recorded video and audio are preserved.** Edits live in a `.adt.json` sidecar next to the recording. After a successful export, AdTrim records the export in the existing project sidecar. For MP4 sources, AdTrim also adds its version and the local export date to Windows Comments, preserving existing comment text and unrelated metadata. TS sources remain byte-for-byte unchanged and use the sidecar record only. Deleting the TS project sidecar loses its export status. Turn this off in **Edit > Settings > Export**; the setting is remembered. Unsupported or locked files are left unchanged with a warning, and the exported video is kept.
- **Find recordings to export.** Use **File > View Unexported Files** to choose a folder. The folder tree opens with the root selected and expanded. Selecting any folder shows unexported files in that folder and all its subfolders; leading-dot folders are skipped. Double-click a file row or choose Open to edit it. Refresh rescans the selected folder and its subfolders, preserving the selection. Shows, seasons, and episode filenames use Windows natural ordering. MP4 Comments take precedence; only empty Comments fall back to the project sidecar's export record. TS files use their project sidecar export record and can be opened for editing. Files that could not be checked show an explanation. Missing markers do not prove a recording was never exported. No scan catalog or hidden metadata is added to the video.

Exports default to the source folder with ` [AdTrim]` appended to the recording's
name. If that name already exists, AdTrim uses ` [AdTrim 2]`, ` [AdTrim 3]`, and
so on. You can choose a different filename or folder before exporting.

Collapsed playback uses mpv's virtual timeline and bounded read-ahead, without rendering a preview file. It uses the existing hardware-decoding preference where supported. Transitions can still depend on the codec, disk, and decoder; this is a preview of the kept material, not a promise of gapless playback or an exact encoded-export preview. Exported audio still uses packet boundaries.

Moving or refining a split preserves the adjacent exclusion decisions. Splitting an excluded scene leaves both pieces excluded. Deleting a boundary between a kept and excluded scene keeps the merged scene; Undo restores the original decision.

Project saves run in the background. The status changes to **Saved** only after writing succeeds; opening another file, closing a project, and exiting flush pending edits. If the recording's folder cannot be written, saves use `%LOCALAPPDATA%\AdTrim\projects`. Reopening uses the newest valid matching save, including that fallback. Corrupt and newer-version projects are preserved. To reset a project completely, remove its fallback save as well as its adjacent sidecar.

Successful exports also save a structured `last_export` record in the existing project sidecar, containing the application, version, UTC export time, and source fingerprint. This happens even when source commenting is off; later project saves retain the record. Project schema 4 protects it from being overwritten by older AdTrim versions, and older projects remain readable. The scanner accepts records only when their size and modification time still match the source. Deleting the sidecar removes this record; if commenting is also off, no export marker remains for later scans.

Waveform/thumbnail visibility, export acceleration, window bounds, and recent playback positions are stored separately in `%LOCALAPPDATA%\AdTrim\preferences.json`. Viewing and playback changes do not create project edits. The thumbnail strip and waveform are on for a fresh setup and can be turned off in the View menu.

Export setup and progress replace the editor inside the recording window. The editor's position, zoom, and selection are retained when you return. During export, that window's editing commands are disabled; other recording windows remain available. Closing an exporting window asks whether to cancel its export, waits for cleanup, then closes only that window. Completed exports offer Open video, Open folder, and Back to editing. Multiple windows cannot export to the same destination or overwrite another open recording.

Exports are staged and validated before replacing an existing output. Replacement requires confirmation (or `--overwrite` in the export CLI). The source cannot be selected as the output, including through a Windows hard link.

Export temporary files are tracked and removed after success, failure, or cancellation, with three cleanup attempts. If removal fails, the export window shows a warning and keeps a recovery record. Five seconds after startup, background recovery checks up to 100 recorded exports, skipping active exports and deleting only recognized temporary files. Untracked leftovers from older versions are not removed automatically. Export checks free space in the temporary and output locations before encoding and every two seconds, stopping if available space falls below a 512 MiB reserve. The reserve is a safeguard, not a prediction of the final file size or a guarantee against other programs filling the disk between checks.

## What it doesn't do

- No automatic cutting. Ad break suggestions only add markers and exclusions, and can miss or misplace breaks. Turn off **Automatically exclude suggested ad breaks** in **Edit > Settings > Editing** to keep them included until you exclude them. Chapters from a separate tool like [Comskip](https://www.kaashoek.com/comskip/) can also be imported as starting points.
- No batch mode. One file at a time.
- No frame-accurate audio cuts. Audio is stream-copied (AC3), which is packet-accurate, so cut boundaries can slip by up to ~32 ms. This is fine for commercial-trimming; not appropriate for music-video editing.
- No `.mkv` or other containers. MP4 and single-program TS only.
- No support for non-Windows platforms. WPF + Windows-only video stack.

---

## Install

Download the latest installer from the [Releases](https://github.com/adtrim/adtrim/releases) page and run it.

The installer is unsigned (no code-signing certificate yet), so Windows SmartScreen will warn you the first time you run it. Click "More info" → "Run anyway" to proceed. The bundled binaries (ffmpeg, ffprobe, libmpv) are built from source - see [Bundled components](#bundled-components) below.

New installations default to `%LOCALAPPDATA%\Programs\AdTrim`. Updates retain the existing installation folder, including the old `%LOCALAPPDATA%\AdTrim` location, so existing shortcuts keep working. Available updates offer Download update, then Restart AdTrim and update: AdTrim verifies the installer, saves open projects, backs up the current version, updates and reopens the recordings. If the update fails, the update window offers Retry or Cancel update, which restores the previous version. Finish exports first. You can also close AdTrim and run the newer installer; no separate uninstall is needed. Older clients need one manual upgrade to gain in-app installation. Settings, saved projects, and caches remain under `%LOCALAPPDATA%\AdTrim`. The uninstaller removes installation-owned files. It leaves settings, caches and fallback project saves in place unless you tick "Also delete AdTrim's settings, caches and saved projects" (or pass `/REMOVEDATA` to a silent uninstall). Projects saved beside recordings are never removed. Upgrades do not run the legacy recursive uninstaller. See [update verification](docs/update-notifications.md).

**System requirements:**
- Windows 10 21H2 or newer / Windows 11
- ~400 MB disk for the install (most of which is ffmpeg + libmpv)
- A recorded TV file to edit

---

## Build from source

### Prerequisites (one-time)

- **.NET 10 SDK** - `dotnet --version` should report `10.x`.
- **NSIS** (only needed to build the installer) - install from https://nsis.sourceforge.io/Download, or point `%ADTRIM_NSIS_DIR%` at the folder containing `makensis.exe`.
- **The native media binaries** (`ffmpeg.exe`, `ffprobe.exe`, `libmpv-2.dll`) are gitignored. Use the matching release installer's binaries or build its separate media-source archive. See [binaries/README.md](binaries/README.md) for placement, source access and update instructions.

### Run from source (dev)

```pwsh
dotnet build src/AdTrim/AdTrim.csproj
dotnet run --project src/AdTrim/AdTrim.csproj
```

### Build the installer EXE

From the repo root:

```pwsh
.\publish.cmd      # self-contained single-file build -> src\AdTrim\bin\Release\net10.0-windows\win-x64\publish\
.\installer.cmd    # wraps that in the NSIS installer
```

(or `.\publish.cmd && .\installer.cmd` to chain them). The result is:

```
.installers\AdTrim-Setup-v<version>.exe
```

`<version>` comes from `AppVersion.Numeric` in [src/AdTrim/AppVersion.cs](src/AdTrim/AppVersion.cs). **When cutting a new release, bump that constant first** - it drives the in-app version and the installer filename. Keep the version properties in [src/AdTrim/AdTrim.csproj](src/AdTrim/AdTrim.csproj) and the identity in [src/AdTrim/app.manifest](src/AdTrim/app.manifest) in sync. The installer folder is ignored by Git; upload installers as release assets, not source files.

### Troubleshooting

- **`makensis.exe not found`** - NSIS isn't installed or isn't on the auto-detected path. Install it, or set `%ADTRIM_NSIS_DIR%` to the folder with `makensis.exe`.
- **Native payload or FFmpeg version gate fails** - use the matching release binaries or follow the native rebuild process in [binaries/README.md](binaries/README.md).
- **Gate fails: "last security-reviewed ... days ago"** - the version gate nags for a security re-review every ~90 days, so an old checkout *will* hit this. Re-check the advisories the message links, then set `ReviewedDate` in [check-ffmpeg-version.ps1](check-ffmpeg-version.ps1) to today after following the native rebuild process if an update is needed.
- **`publish folder not found`** - run `.\publish.cmd` before `.\installer.cmd`.

### Packages

`packages.lock.json` in each project records every NuGet package, including indirect ones, with its content hash. GitHub builds and `publish.cmd` restore in locked mode and fail if anything differs. To change a package on purpose, edit the project, run `dotnet restore AdTrim.sln` and `dotnet restore tools/AdTrim.Smoke`, and review the lock file changes in the same commit. Wait about a week before taking a routine package update, so a bad release has time to be found and withdrawn. Take security fixes right away.

### Validation

```pwsh
dotnet build AdTrim.sln -m:1
dotnet test AdTrim.sln --no-build
```

Some integration tests require local recording fixtures and report a skip when absent. See [Testing](docs/TESTING.md) for the application smoke check and fixture setup.

---

## Marker sources

See [Marker sources and experimental suggestions](docs/marker-sources.md) for switching original markers, clearing the timeline, and choosing the default for new files.

## Bundled components

The installer redistributes the following third-party binaries:

| Component | License | Source |
|---|---|---|
| FFmpeg and ffprobe (with libx264) | GPL v3 | Built from source; see [binaries/README.md](binaries/README.md) |
| libmpv | GPL v3 | Built from source with one patch; see [binaries/README.md](binaries/README.md) |

License notices for redistributed binaries are installed under the app's `licenses` folder.

Because both bundled binaries are GPL, the installer as a whole is GPL-licensed for redistribution purposes. The AdTrim source code itself is also GPLv3 (see below) - the bundled-deps choice and the source-license choice are aligned.

---

## License

AdTrim is licensed under the **GNU General Public License, version 3**. See [LICENSE](LICENSE) for the full text.

Copyright © 2026 Mark Hewitt.

In short: you can use, modify, and redistribute it, including for commercial purposes - but any distributed derivative must also be released under GPLv3 with source available. The original copyright notice must be preserved.

---

## Issues and contributions

Bug reports and pull requests are welcome at [github.com/adtrim/adtrim](https://github.com/adtrim/adtrim). This is a hobby project - response times will vary.
