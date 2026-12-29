# ZZZ Scanner Next

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![Release](https://img.shields.io/badge/Release-v2.0.1-059669.svg)](https://github.com/ZztIsolation/ZZZ-Scanner.Next/releases/tag/scanner-2.0.1)
[![Platform](https://img.shields.io/badge/Windows-x64%201809%2B-2563eb.svg)](#supported-environment)
[![Web Calculator](https://img.shields.io/badge/Calculator-zzzcaculator.top-7c3aed.svg)](https://zzzcaculator.top)

Zero-injection Windows Drive Disc scanner and NativeAOT Helper for *Zenless Zone Zero*. It captures the visible inventory UI, runs PP-OCRv5 locally, and exports structured Drive Disc records directly to [ZZZ Calculator](https://zzzcaculator.top) or local JSON. It never reads game memory, injects code, installs a game plug-in, or hooks the game process.

**[简体中文](README.zh-CN.md)** · **[Latest Releases](https://github.com/ZztIsolation/ZZZ-Scanner.Next/releases)** · **[Online Calculator](https://zzzcaculator.top)** · **[Calculator Repo](https://github.com/ZztIsolation/zzz_calculator)**

## Highlights & 2.0.1 progress

- **Zero-injection & verifiable builds**: Local screenshot + bundled PP-OCRv5 ONNX inference only. Open-source CI builds publish exact manifests with per-file SHA-256 verification.
- **Faster 2.0.1 scanning without sacrificing accuracy**:
  - Reduces detail-panel wait time and switches to verified two-row scrolling where safe, cutting full-inventory scan time while keeping output byte-identical to the `1.0.54` baseline.
  - **Measured local 1080p / 100% scaling / DXGI performance** (fresh game session, 0 failures, 0 missing items):

    | Scenario | Items | Elapsed | Throughput |
    | --- | ---: | ---: | ---: |
    | Full Drive Disc warehouse | 986 | 195.9 s | **5.03 discs/s** |
    | Level-15 stop mode | 636 | 116.4 s | **5.47 discs/s** |

  - Actual throughput depends on hardware and system load. Non-1080p resolutions, custom DPI scaling, and Cloud *Zenless Zone Zero* automatically retain the conservative `1.0.54` scan path rather than trading accuracy for speed.
- **Built-in accuracy & safety guards**:
  - Tracks selection-anchor screen rows and fractional scrollbar pitch to detect missed or uneven scrolls.
  - Separates distinct Drive Discs with identical attributes and performs a neighbor round-trip verification when two adjacent items are identical.
  - Evaluates captured frames directly (resilient to normal HDR / Night light) and fails closed if the inventory is covered, unfocused, or changed mid-scan.
  - Partial or canceled scans retain verified items without triggering deletion of unscanned discs in the calculator.
- **Unified Helper 1.4.0 ecosystem**:
  - NativeAOT Windows helper (no .NET 8 required) speaking protocol v5 over loopback WebSocket (`127.0.0.1:22355`).
  - Bridges both **OCR scanning (`2.0.1`)** and **native Windows PktMon packet capture (`1.0.3`)** for [ZZZ Calculator](https://zzzcaculator.top).
  - Auto-detects .NET 8 Windows Desktop Runtime to pick the ~22 MB FDD package or ~85 MB self-contained package, supports resumable downloads, mirror fallback, and transactional upgrades/rollbacks.

## Current scope & 2.0.2 roadmap

The [local 2.0.2 candidate (Chinese)](docs/design/2.0.2/README.md) aims to reduce false stops in large inventories. It tracks the selected card and grid movement, then rechecks the position when the scrollbar barely moves or the game responds late. Public downloads remain at 2.0.1.

| Area | Current status (`2.0.1` / `Helper 1.4.0`) | Planned for `2.0.2` |
| --- | --- | --- |
| Local 1920×1080, 100% scaling, DXGI | Verified high-speed path (early panel capture + two-row scroll) | Verify scan order, recovery, and sustained performance for one- and two-row moves |
| Local 1280×720, 1600×900, 96 DPI | Verified conservative Fast OCR & anchor path | Verify continuous scanning with small scrollbar movements before evaluating high-speed support |
| Non-1080p / custom DPI / Cloud client | Conservative safe path with automatic fallback | Dedicated live validation for multi-DPI, 1440p/4K, and cloud |
| Native packet capture bridge | Supported via Helper `1.4.0` + capture engine `1.0.3` | Maintained alongside OCR path |

Detailed design and validation records live in [2.0.1 Design & Plan](docs/design/2.0.1/README.md), [Testing Evidence](docs/TESTING.md), and [Performance Notes](docs/PERFORMANCE.md).

## Project components

- **Desktop Scanner (`ZZZ-Scanner.Next.exe`)**: WinForms GUI and CLI scanner with bundled PP-OCRv5 ONNX model.
- **NativeAOT Helper (`ZZZ-Scanner-Helper.exe`)**: Local protocol bridge (`zzz-scanner://`) and package lifecycle manager used by [ZZZ Calculator](https://zzzcaculator.top).
- **Release Pipeline**: Reproducible Windows x64 builds producing both framework-dependent (`win-x64-fdd`) and self-contained (`win-x64-self-contained`) packages with schema-v3 manifests.

## Contents

- [Supported environment](#supported-environment)
- [Choose an installation method](#choose-an-installation-method)
- [Recommended: calculator and Helper](#recommended-calculator-and-helper)
- [Manual installation](#manual-installation)
- [Prepare the game](#prepare-the-game)
- [Use the desktop scanner](#use-the-desktop-scanner)
- [Output files](#output-files)
- [Permissions and UAC](#permissions-and-uac)
- [Troubleshooting](#troubleshooting)
- [Known limitations](#known-limitations)
- [Command-line use](#command-line-use)
- [Build from source](#build-from-source)
- [Security and privacy](#security-and-privacy)

## Supported environment

| Item | Supported |
| --- | --- |
| Operating system | Windows 10 1809 / Build 17763 or later, and Windows 11 |
| Architecture | x64 Windows and x64 packages |
| Windows editions | Normal, N, and LTSC editions are release targets |
| Game client | Local PC client and Cloud *Zenless Zone Zero* |
| Game language | Simplified Chinese UI |
| Primary layout | Current Simplified Chinese Drive Disc inventory, primarily 16:9 |
| OCR | Bundled PP-OCRv5 ONNX model; recognition runs locally |

Not currently supported:

- Windows 7, Windows 8/8.1, or Windows 10 older than Build 17763;
- 32-bit Windows, x86 processes, and ARM64 Windows;
- non-Chinese game UI languages;
- mobile or console clients, Wine/Proton, and unknown streaming layouts;
- inventory UI replacement mods or layouts changed by a future game update.

The Helper checks OS build and architecture before downloading. A manually extracted scanner bypasses that preflight, but it does not make an unsupported system compatible.

### Verified visual profiles

Strict Fast OCR profiles have been validated for:

- Local client: `1280x720`, `1600x900`, and `1920x1080` (2.0.1 high-speed path targets local `1920x1080`, 96 DPI, DXGI).
- Cloud client: `1440x808`, `1592x896`, and `1920x1080`.

Other 16:9 resolutions may work because coordinates are scaled relative to the game client area. Unknown visual profiles fall back to PP-OCR instead of reusing a nearby Fast OCR profile.

Warehouse readiness evaluates the captured image directly (semantic `驱动仓库` title plus grayscale grid/panel structure) rather than guessing Windows HDR or Night light state. The inventory count must agree across two independent frames before any input, and a normalized edge baseline guards later input if the page is closed or covered.

## Choose an installation method

### Method A: calculator + Helper (recommended)

Recommended for most users. The Helper (`1.4.0`):

- checks Windows build, architecture, write permission, and free space;
- detects the .NET 8 Windows Desktop Runtime and downloads only the matching package;
- verifies package size, SHA-256, ZIP paths, entry point, and every extracted file;
- resumes interrupted downloads, tries configured mirrors, and repairs corrupt caches;
- supports both OCR scanning (`2.0.1`) and native PktMon packet capture (`1.0.3`).

### Method B: manual package

Use this for the standalone GUI or command-line tools:

| Package | Choose it when | .NET requirement |
| --- | --- | --- |
| `ZZZ-Scanner.Next-win-x64-fdd.zip` | `Microsoft.WindowsDesktop.App 8.x` x64 is already installed | Must already exist |
| `ZZZ-Scanner.Next-win-x64-self-contained.zip` | .NET 8 is absent or you are unsure | None |

Both packages contain the same scanner, model, data, ONNX Runtime, and app-local Visual C++ runtime files. The self-contained package is larger because it also bundles the .NET desktop runtime.

## Recommended: calculator and Helper

### 1. Download and verify the Helper

Download `ZZZ-Scanner-Helper.exe` from the official [GitHub Releases](https://github.com/ZztIsolation/ZZZ-Scanner.Next/releases) or directly from the import drawer in [zzzcaculator.top](https://zzzcaculator.top). Keep it in a stable, writable location — do not run it from inside a ZIP or temporary preview folder.

The Helper is NativeAOT and does not require .NET 8. Because current binaries are unsigned, SmartScreen or antivirus may prompt before startup; always verify the file hash against the official release:

~~~powershell
Get-FileHash .\ZZZ-Scanner-Helper.exe -Algorithm SHA256
~~~

Run the Helper once. It installs into the managed per-user helper directory, registers `zzz-scanner://` for the current Windows account, and listens only on `127.0.0.1:22355`.

### 2. Start from the calculator

1. Start the game (Simplified Chinese UI) and open **Inventory → Drive Discs**.
2. Open **[zzzcaculator.top/discs](https://zzzcaculator.top/discs)** and choose **Import from game** (OCR scan or packet capture).
3. Select the local or cloud client and allow the browser to launch `zzz-scanner://`.
4. Keep the game window visible and avoid touching the mouse, scroll wheel, sort, or filters until scanning finishes.

The browser obtains a one-time token from the Helper and communicates over a token-protected loopback WebSocket. Arbitrary websites are rejected.

### 3. Automatic package choice, cache, and updates

The Helper checks registered .NET locations, standard installation directories, and `dotnet --list-runtimes`:

- Confirmed Desktop Runtime 8.x: downloads `win-x64-fdd` (~22 MB ZIP, ~160 MiB space check).
- Missing or uncertain runtime: downloads `win-x64-self-contained` (~85 MB ZIP, ~358 MiB space check).
- Runtime disappears before launch: falls back once to self-contained.

Managed files live under:

~~~text
%LOCALAPPDATA%\ZZZScannerNext\
  helper\        ZZZ-Scanner-Helper.exe
  packages\      temporary downloads only (deleted after verified extract)
  runtime\       <version>\<packageId>\
  outputs\       newest successful and failed sessions
  logs\          helper-YYYYMMDD.log
~~~

Manifest schema v3 lists the size and SHA-256 of every runtime file. A newly downloaded runtime only becomes active after its child WebSocket handshake succeeds; old and new runtimes coexist briefly during an update so a failed launch never breaks the working version.

## Manual installation

### 1. Extract the complete package

Extract the entire ZIP into a normal writable directory. Keep `ZZZ-Scanner.Next.exe`, `Data`, `Resources\models`, `onnxruntime.dll`, and the bundled Visual C++ runtime DLLs together. Do not mix files from different versions or replace bundled DLLs from third-party DLL sites.

### 2. Start the GUI

Run `ZZZ-Scanner.Next.exe`. It runs with normal user privileges (`asInvoker`) by default.

Standalone defaults:

- Process: `ZenlessZoneZero` (use `Zenless Zone Zero Cloud` for Cloud *Zenless Zone Zero*)
- Read limit: `0` (no explicit item limit)
- Rarity: `S`
- Only level-15 Drive Discs: enabled
- Bring game forward: enabled
- High-speed OCR: enabled
- Capture backend: GDI (switch to DXGI on local 1920×1080 100% scaling to use the 2.0.1 fast path)
- Verified Fast Mode: disabled until selected

## Prepare the game

Before every scan:

1. Use the Simplified Chinese UI.
2. Open the Drive Disc inventory.
3. Use a supported local/cloud window layout and keep Windows scaling and game resolution stable.
4. Remove overlays covering the inventory grid or detail panel.
5. Confirm sort and filters, and stop using the mouse and keyboard while scanning.
6. Run a 30-item smoke scan after a game update, driver change, resolution change, or switching between local and cloud.

## Use the desktop scanner

1. Click **检测窗口 / Detect Window** to confirm the game process and main window are detected.
2. Review basic settings:

| Setting | Meaning | Guidance |
| --- | --- | --- |
| Process name | Windows process to locate | `ZenlessZoneZero` locally; `Zenless Zone Zero Cloud` for cloud |
| Read limit | Maximum captured items; `0` has no limit | Use `30` for a smoke test, `120` for validation, `0` for full import |
| Rarity | Official scanning targets S-rank | Existing A/B inventory remains compatible in Calculator |
| Only level-15 | Stops at the first lower-level Drive Disc | Keep enabled for normal calculator import; disable to scan lower-level S-rank discs (0–4 substats) |
| Bring to foreground | Activates the game before input and capture | Normally keep enabled |

3. Leave advanced settings at defaults for your first scan. Click **开始扫描 / Start Scan**, and use **停止 / Stop** if you need to cancel early.

## Output files

Each standalone scan creates a unique directory next to the scanner executable (`Scans\YYYY-MM-DD-HH-mm-ss-fff-p<process>-<random>\`). In Helper mode, outputs live under `%LOCALAPPDATA%\ZZZScannerNext\outputs`.

| File | Purpose |
| --- | --- |
| `export.json` | Cleaned Drive Disc records used for import |
| `scan.log` | Version, options, progress, safety events, fallbacks, and errors |
| `ocr_diagnostics.csv` | Per-ROI timing and OCR diagnostics |
| `*.error.txt` | Failure details for an item |
| `*.non15.txt` | First lower-level item that caused a normal stop |

Review diagnostics before sharing — screenshots contain visible game UI, and logs may contain local paths.

## Permissions and UAC

The scanner uses `asInvoker` and does not require administrator rights during normal operation. If the game itself was started as administrator, Windows blocks normal-privilege input and the scanner reports `elevation_required`; the calculator can ask the Helper to elevate only the scanner process via UAC (`uac_cancelled` if declined).

Prefer running both the game and scanner at standard user privilege instead of running everything as administrator.

## Troubleshooting

- **Helper does not start**: Check SmartScreen, Windows Security protection history, antivirus quarantine, x64/OS requirements, and whether another process owns port `22355`. A healthy Helper responds at `http://127.0.0.1:22355/`.
- **Calculator says Helper is missing or outdated**: Click **Download and update Helper** in the calculator, run the latest `ZZZ-Scanner-Helper.exe` (`1.4.0+`), and confirm the one-time takeover while leaving the scan drawer open.
- **Download fails**: Click **Retry** (downloads resume and try configured mirrors). Persistent failures usually involve proxy/TLS issues, offline network, low disk space under `%LOCALAPPDATA%`, or antivirus removing the ZIP.
- **Package corrupt or native DLL missing (`0xC0000135`)**: Choose **Repair scanner** in the calculator. Confirm antivirus did not quarantine a bundled DLL and that the full x64 archive was extracted. Do not download individual DLLs from third-party sites.
- **Game not found**: Ensure the game (not the launcher) is running, the Drive Disc warehouse is open, and local/cloud process selection matches.
- **Data wrong or scan stops early**: Confirm Simplified Chinese UI, unobstructed visible window, no mouse/keyboard movement during scanning, and inspect `%LOCALAPPDATA%\ZZZScannerNext\logs` or `scan.log`.

## Known limitations

- Depends on visible UI coordinates, panel timing, and Simplified Chinese OCR dictionaries; a game UI update can break scanning without changing the process name.
- High-speed 2.0.1 scanning currently applies to local `1920x1080`, 96 DPI, DXGI; other layouts fall back conservatively.
- GDI requires a visible, uncovered desktop window; DXGI depends on GPU/driver/session support and falls back to GDI on failure.
- Strong color filters, extreme LUTs, overlays, or UI mods can trigger safety stops; there is no switch to bypass the visual safety gate.
- Unsigned binaries may trigger SmartScreen or antivirus prompts.
- A non-invasive implementation is not game-publisher approval. Users are responsible for applicable rules and account risk. This community project is not affiliated with or endorsed by HoYoverse.

## Command-line use

Command-line modes are intended for repeatable validation and development. A live scan controls the mouse and game window just like the GUI.

### One scan

~~~powershell
.\ZZZ-Scanner.Next.exe --scan-once --max-items 30
.\ZZZ-Scanner.Next.exe --scan-once --max-items 120 --fast-mode --capture-mode dxgi
~~~

| Option | Meaning |
| --- | --- |
| `--process <name>` | Local (`ZenlessZoneZero`) or cloud (`Zenless Zone Zero Cloud`) process |
| `--profile <name>` | Exact scan profile |
| `--max-items <n>` | `0` has no explicit limit |
| `--rarities S,A` | Comma-separated rarity filters |
| `--include-non15` | Continue scanning lower-level S-rank items |
| `--no-bring-to-front` | Do not activate the game window |
| `--capture-mode gdi\|dxgi` | Capture backend |
| `--fast-mode` | Validated fast profile and Fast OCR |
| `--selection-anchor verify\|strict\|off` | Selection-anchor verification mode |
| `--adaptive-timing` / `--no-adaptive-timing` | Force or disable per-run adaptive timing |
| `--ocr-workers 0..4` | `0` selects automatically |
| `--ocr-batch 1..16` | OCR batch size |
| `--ocr-queue 1..256` | Queue capacity |
| `--ocr-intra-op 1..8` | ONNX intra-op threads |
| `--config <json>` | Load a `ScanRunCommand` JSON file |

Exit codes: `0` = no failed items, `1` = failure, `73` = another scan owns the mutex, `130` = canceled.

### Offline benchmark & maintainer tools

~~~powershell
.\ZZZ-Scanner.Next.exe --scan-benchmark <scan-directory> [baseline-directory]
.\ZZZ-Scanner.Next.exe --capture-stability-suite both --max-items 120 --rounds 5
.\ZZZ-Scanner.Next.exe --scan-stability-suite <suite-directory>
.\ZZZ-Scanner.Next.exe --ocr-shadow-analyze <scan-or-parent> --build-fast-index <index.json>
.\ZZZ-Scanner.Next.exe --ocr-fast-eval <index.json> <shadow-parent>
.\ZZZ-Scanner.Next.exe --ocr-fast-cross-validate <shadow-parent>
.\ZZZ-Scanner.Next.exe --ocr-fast-calibrate <shadow-parent> --output <index.json> --feature v6
.\ZZZ-Scanner.Next.exe --ocr-fast-calibrate-visual-profiles <shadow-parent> --output <index.json> --feature v6
.\ZZZ-Scanner.Next.exe --ocr-fast-merge-indexes <output.json> <index1.json> <index2.json> [...]
~~~

See [architecture](docs/ARCHITECTURE.md) and [testing evidence](docs/TESTING.md) for benchmark and calibration gates.

## Build from source

Requirements: Windows x64, .NET 8 SDK, and `Resources\models\PP-OCRv5_mobile_rec_infer.onnx` (not tracked in Git; obtain and verify from an official release).

~~~powershell
dotnet restore
dotnet build ZZZ-Scanner.Next.csproj -c Release -p:NuGetAudit=false
dotnet build Launcher\ZZZ-Scanner.Helper.csproj -c Release -p:NuGetAudit=false
dotnet run --project Tests\ZZZ-Scanner.Next.RegressionTests.csproj -c Release -p:NuGetAudit=false
.\scripts\publish-slim.ps1
~~~

Outputs are generated under `dist\` (`win-x64-fdd.zip`, `win-x64-self-contained.zip`, `publish-helper\ZZZ-Scanner-Helper.exe`, `scanner-manifest-<version>.json`, `publish-report-<version>.json`). Official CI runs with `-RequireVCRedistLayout` and enforces size, PE dependency, model hash, and deterministic ZIP gates.

## Security and privacy

- OCR and screenshots run locally; normal scans never upload screenshots or Drive Disc contents to this repository.
- Web integration uses loopback HTTP/WebSocket (`127.0.0.1:22355`), an origin allowlist, and a one-time token.
- Optional privacy-limited scan telemetry (ROI completeness, timing, window size, DPI, backend — never Drive Disc contents, OCR text, screenshots, or local paths) is off by default and controllable in calculator settings.
- Remote manifests, packages, and redirects require HTTPS; ZIP extraction rejects path traversal and enforces per-file SHA-256 verification.
- WebSocket messages are size-limited and a named mutex enforces one active scan at a time.

## More documentation

- [2.0.1 Design, Plan & Verification](docs/design/2.0.1/README.md)
- [Architecture](docs/ARCHITECTURE.md)
- [Testing and release evidence](docs/TESTING.md)
- [Performance notes](docs/PERFORMANCE.md)
- [Data sources](docs/DATA_SOURCES.md)
- [Changelog](docs/CHANGELOG.md)
- [YAS study notes](docs/yas-study.md)

## License

[MIT](LICENSE)
