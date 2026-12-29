# FPS Tune · fps-tune

[简体中文](README.md) · [English](README.en.md) · [Official downloads](https://github.com/jidekaixin2dian/fps-tune/releases/tag/v2.0.1)

Windows system tuning and performance measurement: detect → review → apply → measure → restore.
Available through a desktop interface and command-line tools.

[![release](https://img.shields.io/github/v/release/jidekaixin2dian/fps-tune?style=flat)](https://github.com/jidekaixin2dian/fps-tune/releases/tag/v2.0.1)
![platform](https://img.shields.io/badge/Windows-10%2F11%20x64-blue?style=flat)
[![license](https://img.shields.io/github/license/jidekaixin2dian/fps-tune?style=flat)](LICENSE)
[![build](https://img.shields.io/github/actions/workflow/status/jidekaixin2dian/fps-tune/build.yml?branch=main&label=build&style=flat)](https://github.com/jidekaixin2dian/fps-tune/actions/workflows/build.yml)
[![QQ](https://img.shields.io/badge/QQ-659528489-12B7F5?style=flat)](https://qm.qq.com/q/yIjLxOFGCG)

## Versions and downloads

**[v2.0.1](https://github.com/jidekaixin2dian/fps-tune/releases/tag/v2.0.1)** runs on Windows 10/11 x64 versions that support .NET 10. Use the full offline installer for a first install. In-app updates use the same installer.

This release fixes false multiple-surface warnings, inconsistent 1% lows and interrupted session recovery. You can review other items before separately archiving imported power plan records without fingerprints. Finish or roll back pending operations before upgrading. See the [changelog](CHANGELOG.md).

| File | Purpose |
|---|---|
| [FpsTune-Setup-2.0.1.exe](https://github.com/jidekaixin2dian/fps-tune/releases/download/v2.0.1/FpsTune-Setup-2.0.1.exe) | **Full offline installer** with the .NET runtime included. |
| [FpsTune-Setup-Lite-2.0.1.exe](https://github.com/jidekaixin2dian/fps-tune/releases/download/v2.0.1/FpsTune-Setup-Lite-2.0.1.exe) | **Lite online installer** that downloads the runtime from Microsoft if needed. |
| [FpsTune-Portable-2.0.1.zip](https://github.com/jidekaixin2dian/fps-tune/releases/download/v2.0.1/FpsTune-Portable-2.0.1.zip) | **Portable ZIP**. Extract and run with the [.NET 10 Windows Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) installed (x64, 10.0.12 or a later .NET 10 patch). |
| [SHA256SUMS-v2.0.1.txt](https://github.com/jidekaixin2dian/fps-tune/releases/download/v2.0.1/SHA256SUMS-v2.0.1.txt) | Check each download with `Get-FileHash -Algorithm SHA256 <file>`. |

The application is currently unsigned, so Windows may show an unknown publisher. Verify the source and checksum before running. A checksum verifies matching content; it does not replace a publisher signature.
Portable and installer packages include complete LICENSE and third-party notices. Full texts are also available under Settings → About → Open-source licenses and CLI `-License`.

The branded installer lets you choose a destination, including during reinstallation; your existing directory remains the default. Update prompts support automatic download, checksum verification, installation and restart, with download and preparation progress. The official download page remains available.

## Interface preview

![Workspace · light theme with a demonstration game entry](assets/screenshots/v036/overview-light.png)

| Display and quality | Detection |
|---|---|
| ![Display settings](assets/screenshots/light/09-display.png) | ![Detection](assets/screenshots/light/02-detect.png) |

| Screen color controls | Audio equalizer |
|---|---|
| ![SDR filters and color controls](assets/screenshots/light/10-color.png) | ![Equalizer APO integration](assets/screenshots/light/11-equalizer.png) |

<details>
<summary>More: preparation, dark theme, optimization, recording and maintenance</summary>

![Preparation settings · light theme](assets/screenshots/light/08-preparation.png)
![Workspace · dark theme](assets/screenshots/01-overview.png)
![Optimization](assets/screenshots/03-optimize.png)
![Performance recording](assets/screenshots/04-session.png)
![Settings](assets/screenshots/06-settings.png)
![Maintenance](assets/screenshots/07-maintenance.png)

</details>

Compact, card and strip HUDs (interface examples with demonstration values):

![Compact transparent HUD · interface example](assets/screenshots/hud/compact-transparent.png)

![Card HUD · interface example](assets/screenshots/hud/card-light.png)

![Transparent strip · interface example](assets/screenshots/hud/strip-transparent.png)

## Current features

- **Studio and compact console layouts**, dark/light themes, subtle single outlines, concentric corners and filled controls. Dark themes use lighter emphasis weights, truncated filenames retain their extensions and metrics use tabular digits. Disclosure motion reverses smoothly, save actions have a short spring, and local images can be used as wallpaper. Low-spec mode or disabled Windows animations makes transitions immediate.
- **Detection and system tuning**: 53 catalog items with current state, privileges, restart requirements and side effects. Six built-in presets cover safe-only (3 items), balanced (4), competitive (17), visual (8), laptop (10) and streaming (11), and Custom lets you choose. Applying, one-click optimization and restoring automatically run detection again to update item status and home recommendations.
- **Pre-game preparation**: save a per-game routine or use a shared default, combining memory cleanup, SDR filters, vibrance and display choices. Optional full cleanup combines protected background working sets and all standby priorities, with progress, individual results and a stop action. Existing routines keep their previous scope.
- **Launch guard**: coordinates the game switch, saved filters, automatic recording and background yielding in one flow, with pause and restore on Home. Automatic recording and background yielding are off by default; background scheduling applies only to the processes you explicitly select.
- **Frame caps**: set NVIDIA foreground and background frame limits per game and restore those settings separately.
- **Game tuning**  Open the selected game from Home or the library. For Delta Force and VALORANT, review configuration files in read-only mode, check frame caps, graphics, driver settings, filters and audio, and compare 60-second runs. Investigate stutter in Delta Force or check CPU policies and DPC latency in VALORANT.
- **Game library**: a dedicated page to scan, add, search, rename, remove and undo removal, with shortcuts to detection, preparation, display and performance sessions for the selected game. Recognizes Delta Force, CS2, VALORANT, APEX, PUBG, Call of Duty, Fortnite, Warframe and other listed clients; scans shared libraries and accepts a manually chosen EXE. Path detection does not establish performance or anti-cheat compatibility for every title.
- **Display and quality**: per-game NVIDIA DRS / DLSS settings and NVIDIA digital vibrance; 11 SDR screen presets, brightness, contrast, gamma, shadow lift and RGB controls with per-display restoration. The Windows screen-curve path works with AMD, NVIDIA and Intel outputs that support the interface. ICC, screen controls and vibrance share one workspace and can be combined. Compare changes on the included redacted game screenshots or your own images by dragging the divider. Advanced ICC supports custom `.icc` / `.icm` files and association restoration.
- **Resolution**: choose a display under Display and quality → Resolution, select a 4:3 preset or edit dimensions with aspect-ratio lock. The current refresh rate is retained by default. Try existing driver modes or create NVIDIA custom modes, with a compact timed confirmation window, an independent rollback process and one-click restore. Scaling requests are verified and rolled back with a reason if the driver does not adopt them.
- **Power settings** — Search the active power plan in Optimize and edit plugged-in and battery values separately. FpsTune backs up original values before writing.
- **Crosshair and input** — Choose always visible, show while firing, or aim-triggered crosshair modes. Tools calculates a recommended input queue depth from the mouse polling rate.
- **Audio equalizer** — Adjust 10 frequency bands, preamp and presets under Tools → Audio equalizer. Pin an output or follow the system default while the page is open. If you do not know where to start, use Game listening: three knobs (wind noise cut, footsteps, blast taming) become one curve; check the preview, generate it, then keep tweaking by hand — the result is an ordinary 10-band curve. Set up Equalizer APO and its output device first, then restart when prompted.
- **Driver advice**: query NVIDIA's official catalog for the latest WHQL driver matching the GPU, OS and laptop/desktop type, with date and source. AMD and Intel link to their official driver pages.
- **GPU device names**: preview eight presets including GTX 750 Ti and GTX 1050 Ti, then restore the original description when needed. This changes the Windows device description while preserving hardware capabilities.
- **Organized settings**: appearance, wallpaper, startup and notifications, games and profiles, data and permissions, and About. Settings save automatically. Corner controls offer Classic and Large presets plus four custom radius groups; wallpaper has a rounded preview and compact opacity slider.
- **Everyday maintenance**: fixed-drive free space and the top 8 process working sets, refreshed on demand. Open Windows storage cleanup, installed apps, Task Manager, startup apps, reliability history, Resource Monitor, network and update settings. Snapshots stay in the current page and are not uploaded.
- **Network and ports**: inspect adapters, DNS and gateways in Maintenance; test a chosen host with ICMP or TCP and view latency, unanswered probes and variation. Stop or export results, and filter TCP/UDP, IPv4/IPv6 endpoint snapshots by process, address or port. Ctrl+K also provides shortcuts.
- **Memory cleanup**: one-click full cleanup trims eligible background working sets and clears all standby priorities. Run standby-only, selected-background or combined cleanup, with stages, counts, elapsed time, before/after readings and a stop action. Game, system and anti-cheat protections remain; low-memory automation stays off by default.
- **Cache maintenance**: preview the current user's DirectX / NVIDIA shader caches and confirm cleanup. Busy or changed files are skipped. Deleted cache files cannot be restored; regeneration may cause temporary stutter.
- **Performance sessions**: local CPU, RAM, GPU, VRAM and frame-time recording, per-game condition templates, searchable history and direct comparison of two recordings. Compare average FPS, 1% LOW and P99, then export a standalone HTML report. Frame-time capture ships with a bundled, officially signed PresentMon (2.5.1), so there is nothing to install; an already installed copy is recognized too. Capture uses system ETW and needs administrator rights. The session page's latency budget breaks the latest capture into input, frame generation and display, marking missing fields as not measurable. Recordings save on exit and have explicit capacity limits.
- **GPU readings**: NVIDIA readings prefer the read-only NVML interface and fall back to the driver query when it fails. AMD, Intel and multi-GPU systems where ownership cannot be verified show only verifiable system-wide readings.
- **Before/after comparison**: click "Compare" on the Optimize page. It samples 60 seconds before, applies the items you confirm in the review window, cools down and samples 60 seconds after, then shows a verdict card with average frame gain and a 95% confidence interval, sorted into keep, roll back, or not enough evidence. "Roll back now" restores this comparison's own backup; a failed apply or failed after-sample restores automatically and says why. Items that require a restart can enter an individual comparison: continue after a manual restart or roll back, with only the before/after difference reported and no direct attribution of the cause.
- **Gain archive**: the game library keeps every comparison per game and machine — count, best confirmed gain, most recent time and a gain trend — with export and import (import previews additions and duplicates and never overwrites existing data). Conclusions carried over from another machine or GPU are marked for reference only; when the app or driver version changes, the archive says so and offers a 60-second read-only retest.
- **Performance HUD and automatic recording**: open the HUD from the global title bar on any page. Choose compact, card or strip layout, 0–100% background transparency, position, pinning and click-through. The game preset uses a transparent 420×44 DIP strip with recovery access. The card layout draws the frame-time curve of the last 60 frames, marks frames above twice the median and counts stutters; "Capture this moment" writes the stuttering frames, current GPU load / VRAM / temperature / power, the top three background consumers and HAGS / MPO state to an evidence file. Open Stutter History from Home or Performance Sessions to review the latest 30 captures. Closing the HUD stops sampling immediately. Recent FPS and 1% LOW appear during recording; missing samples remain marked unavailable. Opt-in game bindings start a recording on the next launch and save it on exit, without taking over manual sessions.
- **Guidance and feedback**: step-by-step performance recording and comparison guides, separate QQ community and update prompts, and a persistent option to dismiss community reminders.
- **Backups and recovery**: one inventory covers system settings, game driver profiles, ICC, vibrance, screen controls, resolution and the equalizer. Review interrupted operations and export recovery data for import on the same PC and Windows account.

The application adjusts system or driver configuration without modifying game files or injecting into game processes. Results depend on hardware, drivers, games and scenes; compare on the same machine. Frame-time capture relies on system ETW: on preview builds of Windows, remote or virtual display sessions (streaming, remote desktop) and machines with anti-cheat kernel drivers it may read no frames. In that case the UI separates the three causes — missing administrator rights, graphics events blocked by the system or an anti-cheat driver (it reports how many events were dropped), and a target window that is not presenting — and gives the matching next step instead of substituting estimates.

## Quick start

Run `FpsTune.exe`, select a game and scan its current settings. Review the selected optimization items before applying them. Start with a small selection and measure whether to keep it.
The application starts as `asInvoker`; operations needing elevation offer a restart as administrator.

For daily use, select a game in Game library, save a per-game or shared routine in Overview → Preparation settings, then choose Prepare. To include full memory cleanup, select Memory cleanup → Full cleanup before saving. Recording templates describe measurement conditions; they do not change in-game quality or desktop resolution.

<details>
<summary>Command-line usage (advanced)</summary>

```powershell
.\FpsTune.exe -Detect -Json
.\FpsTune.exe -Detect -Game "C:\Games\Game.exe" -Json
.\FpsTune.exe -Apply -Preset balanced -Json       # review and agree first
.\FpsTune.exe -Apply -Items game-mode,gpu-pref -Game "C:\Games\Game.exe" -Json
.\FpsTune.exe -ListRestore -Json
.\FpsTune.exe -Restore -Json
.\FpsTune.exe -Capture -ProcessName game -Duration 60 -Out capture.json   # one capture, needs admin
.\FpsTune.exe -Capture -Game "C:\Games\Game.exe" -Duration 60 -Json
.\FpsTune.exe -Version
.\FpsTune.exe -License
```

The catalog marks 36 items for administrator privileges and 20 for restart.
CLI Apply / Restore begins work immediately and should be used within the agreed scope.
The AI-assistant procedure is in [SKILL.md](SKILL.md).

</details>

## Recovery and measurement boundaries

Supported setting writes save original values first. An unreadable original blocks that item.
Desktop resolution changes apply to the current login session. Borderless games usually follow the desktop; exclusive fullscreen games use their own settings. Confirmed NVIDIA custom modes remain in the driver list. Single-display behavior has been tested; physical multi-display and unplug/reconnect behavior remain untested. Full-screen stretching was not adopted by the tested driver and was rolled back.

Recovery targets the recorded setting, preserving backups and reporting conflicts when external changes, device/driver changes or insufficient legacy metadata prevent verification.
Import preserves records; it does not authorize applying another machine's or a previous Windows installation's backups.
Disabling hibernation can be reversed by re-enabling it, but deleted hibernation contents and the original file type/size are outside recovery scope. Cache deletion is also irreversible.

Frame-time capture uses the bundled PresentMon; if you already installed another copy it is found and its signature and publisher are checked before capture. Running the app as administrator is required for the ETW session.
Comparison requires the same hardware, game, graphics settings and route, samples 60 seconds before and after, and estimates a 95% confidence interval from six 10-second segments. Verdicts are keep, roll back, or not enough evidence; a P99 regression above 3% argues against keeping the change. Other thresholds appear in the recorded decision.
This is a rule-based decision, not proof of statistical significance. Failed rollback is reported and its recovery records remain available.

## Updates and privacy

Startup checks this repository's GitHub Releases by default. Disable it in Settings or check manually.
New-version prompts show the main changes and open the official download page. Choose the EXE installer first; updating remains optional.
A third-party file host is unnecessary. Downloads use official HTTPS release assets and the same release's SHA256 manifest.

Hardware readings, game paths, backups, sessions and logs stay under `%LocalAppData%\FpsTune` and are not automatically uploaded.
Update requests disclose the network connection's IP and a `FpsTune` User-Agent to GitHub, without hardware, game lists or logs. GitHub and QQ process visits and community information under their own service rules.
Diagnostic exports are manual and may contain device, setting and operation records; inspect them before sharing. Preserve needed backups before deleting local records.

Detailed version changes are in [CHANGELOG.md](CHANGELOG.md).

## Local verification

On Windows, run `pwsh -NoProfile -File ./tools/ci.ps1` from the repository root with PowerShell 7.2+ and the .NET SDK specified by `global.json`. This runs the same script checks, locked restore, Release build and full tests as the GitHub build. Add `-Fast` to skip slow tests during development. Run the full suite before merging. Each run saves its summary and raw test results under `work/test-results/`. Packaging, installation and publication are separate steps.

## Community and feedback

Join the **FPS 帧律 developer community** to discuss usage, report issues, suggest features and discuss the developer's other open-source projects.

- **QQ group: 659528489** · [Join the group](https://qm.qq.com/q/yIjLxOFGCG)
- **Bugs and feature requests:** [GitHub Issues](https://github.com/jidekaixin2dian/fps-tune/issues)

Use, learning and sharing are welcome. Follow the open-source license when redistributing and, where practical, credit the original project.
The group is for community discussion and does not promise real-time support. Do not post vulnerabilities or private information publicly.
Please report security vulnerabilities privately via the repository's private vulnerability reporting; see [SECURITY.md](SECURITY.md) for the process.

## License and redistribution

The project's own code uses the [MIT License](LICENSE). The historical `Copyright (c) 2026 delta-force-tune contributors` notice is retained; renaming the project does not replace it.
MIT permits use, modification, copying, redistribution, sublicensing and commercial use subject to preserving the copyright and license notice. Crediting the project source is a recommendation, not an added license condition. Modified distributions may use another name while clearly identifying their origin.
Third-party terms are listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt); the project's MIT license does not replace them.

Game and hardware brands identify supported targets, without implying vendor sponsorship or endorsement. The software is provided under the MIT text and promises no fixed FPS gain.
