# NullZip

**A clean-room, full-suite Windows archive manager with a true-black OLED interface.**

NullZip compresses, inspects, extracts, tests, hashes, and benchmarks archives on
Windows 10 and Windows 11 (x64 and ARM64). It is an independent .NET 10 / WPF
application written from scratch, with a pure `#000000` black interface in white
and grayscale, a built-in 7z engine, an out-of-process worker, a command-line
interface, a self-extracting archive builder, and a per-user installer.

Your files never leave your PC. There are no accounts and no telemetry. The only
network feature is the updater, which contacts GitHub Releases and can be turned off.

---

## Screenshots

| Home | Create |
| --- | --- |
| ![Home](docs/screenshots/01-home.png) | ![Create](docs/screenshots/02-create.png) |
| **Browse** | **Checksum Toolkit** |
| ![Browse](docs/screenshots/03-browse.png) | ![Checksum Toolkit](docs/screenshots/04-checksum-toolkit.png) |
| **Settings** | |
| ![Settings](docs/screenshots/05-settings.png) | |

---

## Highlights

- **Power Draw prompt before every archive job** - Eco, Balanced, High, or Unlimited.
  You decide how hard each job may push your PC, every time.
- **True-black OLED UI** - pure black surfaces, white and silver type, a white pill
  progress bar with a silver sheen, bundled Inter typography, and reduced-motion
  support.
- **Complete workspace** - Home dashboard, Create, Browse, Benchmark, Checksum
  Toolkit, Job Queue, Settings, and a Ctrl+K command palette.
- **Built-in 7z engine** - 7z creation and extraction with LZMA/LZMA2, Delta/BCJ
  filters, solid blocks, AES-256 encryption, encrypted headers, split volumes, and SFX
  building from public format specifications.
- **Native-speed LZMA decoding** - bundled liblzma 5.8.5 (0BSD) decodes LZMA/LZMA2,
  XZ, and LZip archives natively in the app, worker, CLI, and SFX runtime, with memory
  limits and an automatic managed fallback for maximum extraction speed on large
  archives.
- **Broad format coverage** - create 7z, ZIP, TAR, TAR.GZ, TAR.BZ2, TAR.ZST, TAR.LZ,
  GZip, BZip2, Zstandard, and LZip; read and extract XZ, TAR.XZ, RAR4/RAR5, and more.
- **Checksum toolkit** - nine algorithms computed in one streaming pass per file,
  with paste-to-verify hash matching.
- **Benchmark lab** - compare ratio against encode and decode speed on deterministic
  synthetic data, with every case extracted and SHA-256 verified.
- **Safe and resilient** - path traversal protection, atomic `.nzpart` temp files,
  per-job memory limits, pause/resume/cancel, and clear handling of damaged or
  truncated archives.
- **Windows integration** - a cascading **NullZip** submenu in Explorer for add,
  extract, quick 7z/ZIP, email, and CRC SHA actions, plus tray icon, taskbar progress,
  notifications, and file associations. No administrator rights needed.
- **In-app updates** - checks GitHub Releases automatically, downloads the installer
  for your architecture, verifies its SHA-256 digest and PE architecture, then updates
  and restarts when no archive jobs are running. Manual checks and an off switch live
  in Settings.

---

## Power Draw

Before every archive job - create, extract, test, and retry - NullZip shows the
Power Draw prompt. The prompt is never skipped.

| Mode | Thread ceiling | Priority | Efficiency throttling | Notes |
| --- | --- | --- | --- | --- |
| **Eco** | 25% of logical cores | Below Normal | On | Quiet background work |
| **Balanced** (default) | 50% of logical cores | Normal | Off | Everyday speed |
| **High** | 80% of logical cores | Above Normal | Off | Serious throughput |
| **Unlimited** | All logical cores | Above Normal | Off | No cap. Full hardware potential. |

- **Unlimited** uses every logical core, the largest safe memory budget, Above
  Normal priority, and no efficiency throttling. It never uses Realtime priority.
- Every mode keeps Windows responsive: NullZip reserves at least
  `max(2 GB, 20% of physical RAM)` for the operating system. The worker's memory
  budget is enforced with a Windows Job Object.
- **Remember my choice** only pre-selects a mode for future prompts. It never skips
  the prompt itself.
- The mode is applied to the `NullZip.Worker` process (priority class, core/thread
  plan, efficiency settings, and memory budget). The Archive Engine reports the
  active plan in the job details.
- In-process features that do not spawn archive workers - the Checksum Toolkit and
  the Benchmark lab - do not show the Power Draw prompt.

---

## Formats

### Create, inspect, extract, and test

| Format | Extension | Notes |
| --- | --- | --- |
| 7z | `.7z`, `.7z.001`... | Built-in engine: LZMA/LZMA2, Delta/BCJ filters, solid blocks, AES-256, encrypted headers, volumes, SFX |
| ZIP | `.zip` | Deflate with Zip64 support |
| TAR | `.tar` | Uncompressed POSIX archive |
| TAR.GZ | `.tar.gz`, `.tgz` | TAR with GZip compression |
| TAR.BZ2 | `.tar.bz2`, `.tbz2`, `.tbz` | TAR with BZip2 compression |
| TAR.ZST | `.tar.zst`, `.tzst` | TAR with fast Zstandard compression |
| TAR.LZ | `.tar.lz` | TAR with LZip (LZMA) compression |
| GZip | `.gz` | Single-file GZip stream |
| BZip2 | `.bz2` | Single-file BZip2 stream |
| Zstandard | `.zst` | Single-file Zstandard stream |
| LZip | `.lz` | Single-file LZip stream |

Single-file formats (`.gz`, `.bz2`, `.zst`, `.lz`) store one file. When a GZip stream
has no embedded file name, the archive's own name is used for the extracted file.

LZMA/LZMA2 decoding for 7z, XZ, TAR.XZ, LZip, and TAR.LZ uses the bundled native
liblzma 5.8.5 decoder by default. If the native library is unavailable or disabled
with `NULLZIP_DISABLE_NATIVE_LZMA=1`, NullZip falls back to the managed decoder.

### Read, inspect, extract, and test only

| Format | Extension | Notes |
| --- | --- | --- |
| XZ | `.xz` | Single-file XZ stream |
| TAR.XZ | `.tar.xz`, `.txz` | XZ-compressed TAR archive |
| RAR | `.rar` | RAR4 and RAR5 via SharpCompress |

### Additional recognized containers

NullZip also recognizes these for browsing and extraction where the underlying
decoder supports the archive's coder: ARJ, ARC, ACE, LZH/LHA, CAB, ISO, XAR, CPIO,
AR, JAR, APK, NUPKG, DOCX, XLSX, PPTX, and EPUB. ZIP-based packages such as JAR and
Office documents open like ordinary archives.

### Built-in 7z engine

The 7z reader, writer, volume handling, SFX builder, and crypto live in
`src/NullZip.Core/Engine/SevenZip` and were implemented clean-room from public 7z
format specifications.

- Creation with LZMA/LZMA2, solid or non-solid blocks, compression levels 1-9, and
  large archive support.
- Extraction with LZMA/LZMA2 accelerated by the bundled native liblzma 5.8.5 decoder,
  including Delta and BCJ post-filters (x86, PowerPC, IA64, ARM, ARM-Thumb, SPARC,
  ARM64, and RISC-V), with a managed fallback when native decoding is unavailable.
- AES-256 encryption of file data and optional encryption of file names and headers.
- Split volumes with `.7z.001`, `.7z.002`, ... naming.
- Unsupported coders (such as BCJ2 and PPMd) fall back to SharpCompress so archives
  from other tools still open in NullZip.
- Encrypted and header-encrypted archives created by NullZip interop with common
  7z tools; fixtures generated by `py7zr` and `bsdtar` are part of the test suite.

### Self-extracting archives (SFX)

SFX is created from the Create page or with the CLI (`create --sfx`, output must end
in `.exe`).

- NullZip writes the raw SFX stub as `name.exe` together with pure 7z payload
  volumes `name.7z.001` ... `name.7z.NNN`.
- When opening `name.exe`, NullZip maps it to the sibling `name.7z.001` payload; keep
  the stub and all payload volumes together.
- Standalone SFX files with the 7z payload appended directly to the `.exe` are also
  supported for browsing and extraction.
- The SFX runtime (`NullZipSfx.exe`, built from `src/NullZip.Sfx`) is a small
  self-contained console stub that extracts the archive without NullZip installed.
  On x64 it is NativeAOT-compiled for size; on ARM64 it is a trimmed, compressed
  single-file build. Run it with `--help` for usage, including multi-volume notes.
  The stub embeds the native liblzma decoder and uses the built-in 7z reader directly,
  so payloads that require SharpCompress fallback (for example BCJ2 or PPMd coders,
  or filtered chains when native decoding is disabled) are not supported by the
  standalone SFX runtime.

---

## The app

| Page | What it does |
| --- | --- |
| **Home** | Drop zone for archives, files, and folders; default Power Draw summary; quick actions; recent archives; pinned favorites. |
| **Create** | Add files/folders, pick a format, output path, compression level, 7z encryption, encrypted headers, solid mode, volume size, and SFX; save as any creatable format. |
| **Browse** | Open an archive by picker, drag-and-drop, or Explorer; inspect entries with size, packed size, ratio, and date; search and sort; pin favorites; test integrity; extract all or selected entries. |
| **Benchmark** | Pick formats, compression level, and payload size; watch live progress; compare ratio, encode speed, and decode speed; cancellable. |
| **Tools** | Checksum Toolkit: add files or folders, pick algorithms, compute in one pass, copy digests, and verify against a pasted expected hash. |
| **Queue** | Live job list with progress, speed, ETA, pause/resume, cancel, retry, remove, and clear finished. Retrying a job asks for Power Draw again. |
| **Settings** | Power Draw defaults and remember-choice behavior, new-archive defaults, I/O buffer size, Reduce motion, overwrite/timestamp/notification/tray behavior, Explorer integration, automatic updates with manual check, version and privacy info. |

### Command palette and keyboard shortcuts

| Shortcut | Action |
| --- | --- |
| `Ctrl+K` | Open or close the command palette |
| `Ctrl+O` | Open an archive in Browse |
| `Ctrl+N` | Go to Create |
| `Ctrl+,` | Open Settings |
| `Esc` | Close the palette or dismiss a dialog |
| `Enter` | Activate the highlighted palette command or open a selected folder in Browse |
| `Backspace` | Go up one folder in Browse when no entries are selected |

The palette searches navigation, actions, recent archives, and pinned favorites, and
supports arrow keys, Page Up/Down, Home/End, and Enter.

### Accessibility and motion

- Fully keyboard navigable, with visible focus rings and logical tab order.
- Screen-reader names on controls, live regions for status and progress text, and a
  high-contrast white-on-black palette.
- `Reduce motion` (and the Windows animation setting) disables sheen sweeps and page
  transitions.
- Animations are short and compositor-friendly for smooth 60/120 Hz displays.
- All UI colors are pure black, white, and grays - no color accents.
- The startup window clamps to the available work area, so the title bar and bottom
  edge stay visible on 1366x768 laptops and high-DPI displays.

---

## Checksum Toolkit

NullZip computes checksums locally, in-process, with no Power Draw prompt because no
archive worker is started. All selected algorithms run together in a single read of
each file.

| Algorithm | Id (CLI) | Category |
| --- | --- | --- |
| CRC-32 | `crc32` | Fast |
| CRC-64 | `crc64` | Fast |
| XXH64 | `xxh64` | Fast |
| BLAKE3 | `blake3` | Modern |
| BLAKE2sp | `blake2sp` | Modern |
| SHA-256 | `sha256` | Cryptographic |
| SHA-512 | `sha512` | Cryptographic |
| SHA-384 | `sha384` | Cryptographic |
| SHA-1 | `sha1` | Legacy |

- Default selection: CRC-32, SHA-256, and BLAKE3. Your selection is saved in
  `settings.json`.
- Paste an expected hash into the verify box; rows whose digest length matches the
  normalized input are flagged Match or Mismatch.
- One-click copy per digest and for the whole file.
- The same algorithms are available from the CLI with `NullZip.Cli hash`.

---

## Benchmark lab

Compare how formats trade compression ratio for speed without touching your files.

- **Deterministic synthetic payload** - 60% structured text, 20% repeating pattern,
  20% xorshift random bytes; identical on every run.
- **Size** - 4 MB default, adjustable from 64 KB to 128 MB.
- **Case matrix** - pick any creatable formats and a compression level (1-9). Default
  selection: 7z, ZIP, TAR.ZST, Zstandard.
- **Real pipeline** - every case is compressed with the actual Archive Engine, then
  extracted and SHA-256 verified before results are reported.
- **Metrics** - compressed/original ratio, encode and decode milliseconds, and
  MB/s throughput, with Best compression and Fastest encode callouts.
- **Safe** - runs in a unique temp folder under `%TEMP%\NullZipBench` and always
  cleans it up. Runs in-process with no Power Draw prompt. Cancellation is
  immediate and reports how many cases completed.
- Available on the Benchmark page and via `NullZip.Cli bench`.

---

## Windows integration

Everything is per-user and stored under `HKCU\Software\Classes`; no administrator
rights are required.

- **Installer** (`NullZipSetup-win-x64.exe` / `NullZipSetup-win-arm64.exe`):
  - Installs to `%LOCALAPPDATA%\Programs\NullZip` (customizable).
  - Bundles the app, worker, SFX stub, `NullZip.Cli.exe`, and the native
    `NullZip.Shell.dll` context-menu handler; the published app is self-contained, so
    no .NET runtime installation is required.
  - Creates Start menu shortcut, optional desktop shortcut, and an Apps & features
    entry (`HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\NullZip`).
  - Registers Explorer context menus and archive associations through the installed
    app's headless maintenance flags.
- **Explorer context menu**:
  - Right-click one or more files or folders: a cascading **NullZip** submenu with
    **Add to archive...**, **Compress and email...**, quick **Add to** / **Compress to**
    entries for 7z and ZIP named after the selection, and a **CRC SHA** submenu for
    CRC-32, CRC-64, XXH64, BLAKE3, BLAKE2sp, SHA-256, SHA-512, SHA-384, SHA-1, or all
    algorithms together.
  - Right-click one or more recognized archive files (or a split volume): the same
    submenu plus **Extract files...**, **Extract Here**, and **Extract to** (and
    **Open archive** for a single file). The three extract actions go straight to the
    Power Draw prompt and queue without opening archives in Browse:
    **Extract files...** uses one chosen destination folder for the whole selection,
    **Extract Here** extracts each archive into its own folder, and **Extract to**
    creates a separate sibling folder per archive (with ` (2)`, ` (3)`, ... suffixes
    when two archives share a name). For multi-archive jobs the Power Draw dialog can
    apply one choice to all archives or be shown separately for each archive.
  - Quick compress entries confirm before overwriting an existing archive. Checksum
    actions open the Checksum Toolkit and stay prompt-free; every action that creates
    or extracts an archive still shows the Power Draw prompt first.
  - Right-click folder background: **Create archive with NullZip**.
  - Archive files also keep **Open with NullZip** and **Extract with NullZip**.
  - On Windows 11 these classic entries appear under **Show more options**.
- **Tray, taskbar, notifications**:
  - Optional minimize-to-tray; the tray icon restores the window and offers quick
    actions while jobs keep running.
  - Taskbar progress mirrors active jobs and shows terminal states.
  - In-app toasts, mirrored as Windows notifications when NullZip is in the
    background.
- **In-app updates**:
  - On by default. Checks
    `https://api.github.com/repos/Spandan-0230/NullZip/releases/latest` at startup
    (after a short delay) and every six hours while NullZip is open.
  - Picks `NullZipSetup-win-arm64.exe` or `NullZipSetup-win-x64.exe` for the running
    architecture, downloads only from the official release URL, and verifies file
    size, the release asset's SHA-256 digest when GitHub provides one, and the PE
    machine type before running it.
  - When no archive job is active or queued, launches the installer silently with the
    current install folder, shortcut and Explorer choices preserved, waits for the old
    process to exit, installs, and reopens NullZip. If jobs are running, the update
    waits until the queue is empty.
  - Cached installers live in `%LOCALAPPDATA%\NullZip\updates` and are removed on the
    next launch or uninstall. A log is written to `%LOCALAPPDATA%\NullZip\logs\update.log`.
  - Settings has an **Install new releases automatically** switch, a **Check for
    updates** button, and live status text. Development or portable copies are not
    overwritten by automatic updates.
- **Uninstall**: `NullZip.exe --uninstall` (add `--silent` for unattended removal), or
  use Windows Settings > Apps. Uninstall removes the install folder, shortcuts, ARP
  entry, cached update installers, and NullZip's own registry entries.

### Setup options

```text
NullZipSetup-win-x64.exe [options]

--silent, /silent, /s     Unattended install (does not launch the app unless --launch)
--dir <folder>            Install folder (or --dir=<folder>)
--desktop                 Create a desktop shortcut
--no-desktop              Do not create a desktop shortcut (default)
--no-context-menus        Skip Explorer context menu registration
--context-menus           Register Explorer context menus (default)
--no-associations         Skip archive association registration
--associations            Register archive associations (default)
--launch                  Launch NullZip after install
--no-launch               Do not launch after install (default in silent mode)
--wait-for-pid <pid>      Wait for an existing NullZip process to exit before installing
```

`--wait-for-pid` is used by the in-app updater so the old app can close cleanly before
its files are replaced.

### App maintenance flags

```text
NullZip.exe --register-shell          Register Explorer context menus
NullZip.exe --unregister-shell        Remove Explorer context menus
NullZip.exe --register-associations   Offer or claim archive associations
NullZip.exe --unregister-associations Restore previous associations
NullZip.exe --uninstall [--silent]    Uninstall NullZip
```

---

## Command-line interface

`NullZip.Cli.exe` is a self-contained console archiver and does not require the GUI
or a separate .NET runtime. It shares the same engine as the app.

```text
NullZip.Cli <command> [options] <paths...>
```

| Command | Aliases | Purpose |
| --- | --- | --- |
| `create` | `c`, `a`, `add` | Compress files or folders into an archive |
| `extract` | `x`, `e` | Extract an archive to a folder |
| `test` | `t` | Verify archive integrity without writing files |
| `list` | `l`, `ls` | List archive contents |
| `hash` | `h`, `checksum` | Compute file checksums |
| `bench` | `benchmark` | Benchmark compression formats on synthetic data |
| `version` | `ver` | Show version information |
| `help` | `?` | Show help, optionally for one command |

### Global options

| Option | Meaning |
| --- | --- |
| `--json` | Emit machine-readable JSON on stdout |
| `--quiet` | Suppress progress and status messages |
| `-h`, `--help` | Show help for a command |

`--json` and `--quiet` may appear before or after the command. Progress is written to
stderr (deduplicated and throttled) and results go to stdout, so pipelines stay
clean. Parse errors emit JSON on stdout when `--json` is present and text on stderr
otherwise.

### Exit codes

| Code | Meaning |
| --- | --- |
| `0` | Success |
| `1` | Operational failure (damaged archive, wrong password, I/O error, test failure) |
| `2` | Usage error (unknown command, bad option, missing argument) |
| `130` | Cancelled with Ctrl+C; temporary `.nzpart` files are cleaned up |

### Power Draw in the CLI

The CLI never prompts. Use `--power eco|balanced|high|unlimited` on `create`,
`extract`, `test`, and `list`; the default is `balanced`. The same Power Draw runtime
is applied to the worker process.

### Examples

```powershell
# Create archives
NullZip.Cli create docs -t 7z -mx 7 -o docs.7z
NullZip.Cli create -t zip -o release.zip build\*
NullZip.Cli create docs -t tar.zst -mx 7 -o docs.tar.zst
NullZip.Cli create -t 7z -p secret --encrypt-headers app.exe
NullZip.Cli create -t 7z --sfx -p secret app.exe -o app-setup.exe
NullZip.Cli create big.bin -v 64M

# Inspect, verify, extract
NullZip.Cli list photos.7z
NullZip.Cli list photos.7z --json
NullZip.Cli test photos.7z --power high
NullZip.Cli extract photos.7z -o C:\Work\photos -y
NullZip.Cli extract secret.7z -p secret -o out --json

# Checksums
NullZip.Cli hash setup.exe
NullZip.Cli hash -a sha256,blake3 *.zip --json

# Benchmark
NullZip.Cli bench -t 7z,zip,tar.zst,zst --size 16M --power balanced
NullZip.Cli bench -t 7z -mx 9 --size 64M --json
```

Run `NullZip.Cli help <command>` for full option details. Highlights:

- `create`: `-t/--format`, `-mx/--level`, `-o/--output`, `-p/--password`,
  `--encrypt-headers`, `--solid`/`--no-solid`, `-v/--volume <size>`, `--sfx`,
  `--power`.
- `extract`: `-o/--output`, `-y/--overwrite` (without it, existing files are
  skipped), `-p/--password`, `--power`.
- `test` / `list`: `-p/--password`, `--power`.
- `hash`: `-a/--algorithm` (repeat or comma-separate), `--json`.
- `bench`: `-t/--format`, `-mx/--level`, `--size <64K-128M>`, `--json`.

---

## Safety and resilience

- **Safe extraction** - entry paths are normalized, invalid Windows characters are
  sanitized, reserved device names (CON, NUL, COM1, ...) are prefixed, and any entry
  with `..` or a path that resolves outside the destination root is rejected. Archive
  symlink/hardlink entries are skipped rather than recreated.
- **Atomic outputs** - archive writes, SFX stubs, split volumes, and extracted files
  are written to uniquely named `.nzpart` temporary files and moved into place only
  on success. Failed or cancelled jobs remove their temp files.
- **Process isolation** - archive jobs run in `NullZip.Worker.exe` over JSON-lines
  IPC. A worker crash or cancellation cannot take down the UI, and the job queue
  continues cleanly.
- **Memory safety** - each worker is assigned to a Job Object with a job-memory limit
  derived from the Power Draw plan and the machine's physical RAM.
- **Damaged archive detection** - truncated or corrupt inputs are rejected with a
  clear "damaged, incomplete, or unsupported" message instead of succeeding
  silently. This includes:
  - GZip trailer (CRC and size) validation for GZip-wrapped TAR files, and rejecting
    zero-byte `.zst` files that have no stream signature.
  - XZ and LZip footer/checksum validation, concatenated XZ streams, multi-member
    LZip, trailing-data and truncation rejection, and exact end-of-stream checks for
    raw LZMA/LZMA2 blocks.
  - Zstandard end-of-stream checking.
  - ZIP files whose central directory opens but whose local headers cannot yield
    entries, while still allowing legitimate empty archives.
  - Empty GZip creation produces a valid header, deflate block, CRC/ISIZE trailer,
    and round-trips through standard tools.
- **Bounded native decoding** - the native LZMA decoder verifies the bundled library
  by SHA-256 before loading, rejects dictionary sizes and container memory limits that
  exceed a safe share of physical RAM, and runs as a fully managed fallback if the
  library is missing or disabled.
- **Pause, resume, cancel** - every archive job responds to queue controls; pause
  holds the worker between chunks, and cancel unwinds safely.
- **Overwrite policy** - extract skips existing files unless overwrite is selected;
  single-stream extraction follows the same rule.

---

## Privacy

- No accounts, no telemetry, and no analytics. Archive data is never uploaded.
- Automatic updates are the only network feature. They contact GitHub's release API
  and release asset URL over HTTPS, can be turned off in Settings, and store only the
  downloaded installer and a local update log. Manual update checks work when
  automatic updates are off.
- Settings, favorites, recents, and checksum preferences live in
  `%APPDATA%\NullZip\settings.json`.
- The default benchmark generates its own synthetic data locally and always deletes
  its temp folder.
- Shell integration, installer data, update cache, and logs live in per-user locations
  (`HKCU\Software\Classes`, `%LOCALAPPDATA%\Programs\NullZip`, `%LOCALAPPDATA%\NullZip`).

---

## Build from source

### Requirements

- Windows 10 version 1607 or later, or Windows 11 (x64 or ARM64).
- .NET 10 SDK (builds are verified against `net10.0` / `net10.0-windows`).
- For the x64 SFX stub, NativeAOT requires MSVC C++ build tools and the Windows SDK.
  When ARM64 NativeAOT tools are not installed, the ARM64 SFX stub is built as a
  trimmed, compressed self-contained single file instead.
- Zig 0.13 or newer, MSVC `link.exe` (Visual Studio Build Tools with the C++ workload),
  and the Windows 10/11 SDK UM import libraries to build the native
  `NullZip.Shell.dll` Explorer handler (x64 and ARM64). Set `NULLZIP_ZIG` or pass
  `-ZigPath` / `-LinkPath` to `tools\build-shell.ps1` if the tools are not on `PATH`.
  Zig is also used by `tools\build-lzma.ps1` to rebuild the bundled native
  `NullZip.Lzma.dll`; prebuilt DLLs for `win-x64` and `win-arm64` are checked in.
- PowerShell 5.1 or later for the installer script.

### Commands

```powershell
# Build everything
dotnet build NullZip.slnx -v q

# Run the test suite
dotnet test tests\NullZip.Tests\NullZip.Tests.csproj -v q

# Build the native Explorer handler DLLs (x64 + ARM64)
powershell -ExecutionPolicy Bypass -File tools\build-shell.ps1

# Rebuild the bundled native liblzma decoder DLLs (x64 + ARM64)
powershell -ExecutionPolicy Bypass -File tools\build-lzma.ps1

# Build publish outputs and both installers (builds the handler DLLs first)
powershell -ExecutionPolicy Bypass -File tools\build-installer.ps1
```

Set `NULLZIP_DISABLE_NATIVE_LZMA=1` in the environment to force the managed LZMA
decoder (useful for diagnostics and tested by the suite).

`tools\build-installer.ps1` publishes:

| Output | Path |
| --- | --- |
| x64 installer | `artifacts\dist\NullZipSetup-win-x64.exe` |
| ARM64 installer | `artifacts\dist\NullZipSetup-win-arm64.exe` |
| Published app (+ `worker\`, `NullZipSfx.exe`, `NullZip.Cli.exe`, `NullZip.Shell.dll`) | `artifacts\publish\win-x64`, `artifacts\publish\win-arm64` |
| Standalone CLI | `artifacts\cli\win-x64\NullZip.Cli.exe`, `artifacts\cli\win-arm64\NullZip.Cli.exe` |
| SFX stubs | `artifacts\sfx\win-x64\NullZipSfx.exe`, `artifacts\sfx\win-arm64\NullZipSfx.exe` |
| Explorer handler | `artifacts\shell\win-x64\NullZip.Shell.dll`, `artifacts\shell\win-arm64\NullZip.Shell.dll` |

The app project copies the SFX stub and shell handler matching the target RID from
`artifacts\sfx\<rid>` and `artifacts\shell\<rid>` when present. The installer script
builds the shell handler for each RID first, publishes the SFX stub, and verifies that
the CLI, worker, SFX stub, and shell handler are present in the payload.

Published outputs are self-contained; the build outputs and installers are
gitignored.

### Tests

The xUnit suite in `tests\NullZip.Tests` covers:

- Format round-trips for every creatable format, single-stream and container edge
  cases (empty, one-byte, unicode names, empty directories, overwrite/skip).
- In-house 7z reader/writer, volumes, SFX, encryption and encrypted headers,
  including interop fixtures from `py7zr` and `bsdtar` (plain, LZMA2, BCJ, encrypted
  data, encrypted headers).
- Native liblzma decoder loader, raw LZMA1/LZMA2 byte-for-byte decoding, XZ/LZip
  checks and damaged-tail rejection, Delta/BCJ filter chains, large-dictionary
  limits, managed fallback, and worker `NULLZIP_DISABLE_NATIVE_LZMA` behavior.
- Damaged and truncated archive handling, zero-byte inputs, and corrupt ZIP headers.
- Checksum known-answer vectors and streaming multi-hash behavior.
- Power Draw planning invariants (threads, priority, memory reservation).
- Worker process protocol, corrupt-archive failure events, and IPC.
- Privacy/launch argument parsing, shell integration command templates, context-menu
  naming and attachment/mailto helpers, installer behavior, CLI parsing/help/exit
  codes/JSON output, and benchmark execution.
- GitHub release parsing, version comparison, trusted download URL checks, installer
  SHA-256/PE architecture validation, silent update arguments, and startup window
  sizing across 1366x768, 125%/150% high-DPI, and large displays.

---

## Architecture

```text
src/
  NullZip.Core/       Engines, formats, built-in 7z engine, native liblzma loader/streams, checksums,
                      Power Draw planner/runtime, benchmark runner, CLI parser/runner, shell integration
                      definitions, worker protocol
  NullZip.App/        WPF UI (hand-written MVVM, themes, controls, views, view models, tray, taskbar, dialogs, updater)
  NullZip.Worker/     Out-of-process archive worker (JSON-lines events; hosted by Job Objects)
  NullZip.Cli/        Self-contained console front end over NullZip.Core
  NullZip.Sfx/        Self-extracting archive stub runtime (NullZipSfx)
  NullZip.Setup/      Per-user WPF installer with embedded application payload
  NullZip.Shell/      Native C++ Explorer context-menu handler (clean-room COM DLL)
tests/
  NullZip.Tests/      xUnit test suite and archive interop fixtures
tools/
  build-shell.ps1     Compiles and links NullZip.Shell.dll for x64 and ARM64
  build-lzma.ps1      Builds NullZip.Lzma.dll from vendored liblzma 5.8.5 for x64 and ARM64
  build-installer.ps1 Publishes app/worker/SFX/CLI/handler for x64 and ARM64 and builds installers
```

Key design points:

- **Worker isolation** - the WPF app launches `worker\NullZip.Worker.exe` with a request
  JSON file and consumes JSON-lines progress/result events. Power Draw priority and
  memory limits are attached to the worker process. Pause/resume/cancel are commands
  sent over the worker's stdin/control channel.
- **Single engine** - the UI, CLI, worker, benchmark, and test suite all use
  `NullZip.Core.Engine.ArchiveEngine`.
- **In-house 7z + SharpCompress** - 7z goes through the built-in engine first, with
  fallback for unsupported coders. LZMA/LZMA2, XZ, and LZip decoding uses bundled
  native liblzma 5.8.5 first, with SharpCompress 0.50.12 as the managed fallback and
  the implementation for the remaining container formats. Dedicated single-stream
  paths cover GZip, BZip2, XZ, Zstandard, and LZip.
- **Self-contained builds** - published app, worker, CLI, SFX stub, and setup embed
  the .NET runtime as needed; no runtime install is required on the user's PC.

---

## Clean-room statement

NullZip is an independent application built from scratch. Its own archive code
contains no code, icons, strings, documentation, or build files copied from 7-Zip or
other archive managers. Format support is implemented from public specifications and
tested against archives produced by independent tools. The bundled native
`NullZip.Lzma.dll` is compiled from unmodified vendored XZ Utils liblzma 5.8.5
sources under 0BSD; liblzma is an independent upstream component and contains no
7-Zip code.

Third-party components and their licenses are recorded in
[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md):

- **liblzma 5.8.5 (XZ Utils)** (0BSD) - bundled native LZMA/LZMA2, XZ, and LZip
  decoder (`src/NullZip.Core/Native/liblzma`, prebuilt `NullZip.Lzma.dll` for x64
  and ARM64), with managed fallback.
- **SharpCompress** (MIT) - reading, extraction, and creation for non-7z formats and
  fallback decoding.
- **Inter** 4.1 (SIL Open Font License 1.1) - bundled UI typography.
- **.NET runtime and Windows desktop libraries** (MIT) - runtime, WPF, Windows Forms
  `NotifyIcon`, and `System.Drawing` overlay rendering.
- **Checksum algorithms** - clean-room implementations of public specifications
  (CRC-32/CRC-64, XXH64, BLAKE2sp, BLAKE3) and .NET cryptographic hashes
  (SHA-1/256/384/512). Upstream credits and license texts are in
  `THIRD_PARTY_NOTICES.md`.

## Scope

- **Platforms**: Windows 10 (1607+) and Windows 11, x64 and ARM64.
- **Out of scope by design**: legacy Windows CE/PDA targets and the FAR plugin.
- **Read-only formats**: XZ, TAR.XZ, and RAR are read/extract-only. RAR creation is
  not supported. Some extended container formats depend on coder support in the
  underlying decoder.

## License

NullZip is released under the [MIT License](LICENSE).

Copyright (c) 2026 Spandan Bole
