<p align="center">
  <img src="assets/readme/frame-time.svg" width="560" alt="">
</p>

<h1 align="center">FpsTune</h1>

<p align="center">
  Track stutters in Windows games.<br>See if a change helped on the same route.
</p>

<p align="center">
  <strong><a href="https://github.com/jidekaixin2dian/fps-tune/releases/download/v2.0.1/FpsTune-Setup-2.0.1.exe">Download for Windows · v2.0.1</a></strong><br>
  Windows 10 / 11 x64 · .NET included
</p>

<p align="center">
  <a href="#downloads">Downloads</a> ·
  <a href="https://github.com/jidekaixin2dian/fps-tune/releases/tag/v2.0.1">What’s new</a> ·
  <a href="https://github.com/jidekaixin2dian/fps-tune/issues">Issues</a> ·
  <a href="README.md">简体中文</a>
</p>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/screenshots/v2/console-dark.png">
  <img src="assets/screenshots/v2/console-light.png" width="100%" alt="FpsTune console with game selection, hardware details, live CPU, GPU and memory usage, and match preparation">
</picture>

<p align="center"><sub>FpsTune v2.0.1 · Chinese UI with sample data.</sub></p>

## Downloads

For a first install, use the **[offline installer](https://github.com/jidekaixin2dian/fps-tune/releases/download/v2.0.1/FpsTune-Setup-2.0.1.exe)**. Open FpsTune, go to the game library (游戏库) and scan for installed games (扫描已安装游戏). If yours is missing, click 添加游戏 and select the game’s `.exe` manually.

- The **[Lite installer](https://github.com/jidekaixin2dian/fps-tune/releases/download/v2.0.1/FpsTune-Setup-Lite-2.0.1.exe)** downloads the runtime from Microsoft if it’s missing.
- The **[portable ZIP](https://github.com/jidekaixin2dian/fps-tune/releases/download/v2.0.1/FpsTune-Portable-2.0.1.zip)** needs the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) for x64, version 10.0.12 or a later 10.0 patch. Extract the ZIP and run `FpsTune.exe`.

The installers are unsigned, so Windows may show “Unknown publisher.” Download from the [project release page](https://github.com/jidekaixin2dian/fps-tune/releases/tag/v2.0.1) and check the [SHA256 hashes](https://github.com/jidekaixin2dian/fps-tune/releases/download/v2.0.1/SHA256SUMS-v2.0.1.txt) before running anything. A matching hash verifies file integrity. It doesn’t authenticate the publisher.

Upgrading? Finish or roll back pending changes first. The built-in updater checks the offline installer before running it. See the [changelog](CHANGELOG.md) for details.

## Why does a game stutter at high FPS?

An average can hide a few slow frames. In this CS2 example, the game averages **93 FPS**. The two red dots mark frames that took much longer to render than their neighbors.

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/screenshots/v2/hud-dark.png">
    <img src="assets/screenshots/v2/hud-light.png" width="300" alt="CS2 example. 93 FPS, 1% low of 43 FPS and two red spikes on the frame time graph">
  </picture>
</p>

Start the game, open the HUD (悬浮窗) from the title bar and choose the card layout (卡片). If you only see desktop FPS (上屏 FPS), use the prompt to restart FpsTune as administrator (以管理员重启). Wait for the game’s render FPS (渲染 FPS) and the frame time graph.

When you feel a hitch, click **Capture**. After the match, open the stutter history (卡顿记录) on the console to see frame times, GPU load, video memory use and background activity at that moment.

Use those readings to decide what to try next. If video memory was nearly full, lower texture quality one step and revisit the same spot.

## One game, two frame caps

Open the game library and select **Game tuning** (游戏调校). For supported games, FpsTune shows the game’s settings alongside the driver settings.

<p align="center">
<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/screenshots/v2/tuning-dark.png">
  <img src="assets/screenshots/v2/tuning-light.png" width="100%" alt="Delta Force game settings show a 144 FPS cap while the graphics driver shows 165 FPS">
</picture>
</p>

Here the driver allows **165 FPS**, but Delta Force caps the frame rate at **144 FPS**. If raising the driver limit still leaves you stuck at 144, check the in-game cap. Try leaving just one limit in place and repeat the run. FpsTune reads the game’s configuration. You change the in-game settings yourself.

## Did the change help?

1. Select a game in the library and run detection (检测此游戏). Launch the game and run a familiar route once to let the game load its assets.
2. Under system optimization (系统优化), open the full list of tweaks (全部优化项). Read the side effects, select one item and click **Compare**. Record your test conditions.
3. Follow the prompts and run the same route for 60 seconds before and after the change. You’ll review the change between runs. Keep the other settings and graphics quality the same.

<p align="center">
<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/screenshots/v2/verdict-dark.png">
  <img src="assets/screenshots/v2/verdict-light.png" width="100%" alt="The comparison suggests rolling back. Average FPS rose from 100 to 100.3, with little change in 1% low">
</picture>
</p>

Average FPS went from **100 to 100.3**. The slowest frames barely changed. FpsTune suggests rolling back here. Click **Roll back now** to restore the backup from this comparison.

If the result is inconclusive, try a route you can repeat more closely. You can also select two recordings in **Sessions** to compare average FPS, 1% low and P99 frame time, or export an HTML report.

<details>
<summary>How do I read the numbers? What if FPS is missing?</summary>

- **1% low** describes performance during the slowest frames. Higher is generally better. **P99 frame time** is the time in milliseconds within which 99% of frames finish. Lower is better.
- A standard comparison splits each 60-second run into six 10-second segments to estimate a 95% confidence interval for the change in average FPS. FpsTune won’t recommend keeping a change if P99 frame time gets more than 3% worse. One comparison only describes the run you measured.
- Test one reboot-dependent change at a time. After restarting Windows, resume the test or restore the backup. Other changes during the restart may also affect the result.
- FpsTune starts without elevation. The bundled PresentMon needs administrator rights to read Windows graphics events through ETW. Remote desktops, virtual displays and anti-cheat drivers can interfere with capture. When multiple rendering surfaces are active, FPS reporting pauses while hardware monitoring continues.

</details>

## More things you can do

- **Match prep** saves your display, filter and memory cleanup choices. Run it from the console before you play.
- **Automatic recording** is off by default. Enable it for a game in Sessions to record from the next launch.
- **Network tools** in the maintenance section let you check latency and port usage. Press `Ctrl+K` to find a tool.
- **Backup and restore** (备份与还原) in the same section lets you review changes and choose what to undo.

**Clearing the shader cache is irreversible.** The game may stutter while it rebuilds the cache.

<details>
<summary>What can I restore?</summary>

FpsTune doesn’t inject code into game processes or write to game files. It backs up supported system and driver settings before changing them. If it can’t read the original value, it skips that change. If restoration fails or the target or driver identity has changed, FpsTune keeps the record for review.

Imported backups preserve records. Don’t apply them directly on another PC, after reinstalling Windows or under another Windows account. You can re-enable hibernation, but the deleted file’s contents, original type and size can’t be restored.

Resolution changes affect the current desktop. Borderless games typically follow the desktop. Exclusive fullscreen uses the game’s settings. NVIDIA modes you confirm remain in the driver list. Only single-monitor use has been tested on hardware. Dual monitors and hot-plugging remain unverified. In one test, the driver ignored fullscreen stretching and FpsTune rolled back.

</details>

<details>
<summary>Where does my data go?</summary>

Detection results, game paths, backups, recordings and logs stay in `%LocalAppData%\FpsTune`. FpsTune doesn’t upload them automatically. Check exported diagnostics for device and activity details before sharing. Back up the folder before deleting local data or downgrading.

FpsTune checks GitHub Releases at startup by default. You can turn this off in Settings. GitHub receives your IP address and the `FpsTune` user agent. The request excludes hardware details, game lists and logs. GitHub and QQ handle visits and community data under their own policies.

</details>

<details>
<summary>Command line, checksums and local tests</summary>

In the download folder, run this PowerShell command and compare the output with the [release checksums](https://github.com/jidekaixin2dian/fps-tune/releases/download/v2.0.1/SHA256SUMS-v2.0.1.txt).

```powershell
Get-FileHash .\FpsTune-Setup-2.0.1.exe -Algorithm SHA256
```

Run these commands from the program folder. Replace the sample path with your game’s executable. Before running `-Capture`, start the game, make sure exactly one running process matches that path and open PowerShell as administrator.

```powershell
.\FpsTune.exe -Version
.\FpsTune.exe -Detect -Game "C:\Games\Game.exe" -Json
.\FpsTune.exe -ListRestore -Json
.\FpsTune.exe -Capture -Game "C:\Games\Game.exe" -Duration 60 -Json
.\FpsTune.exe -License
```

`-Apply` and `-Restore` take action immediately. Review the target, selected changes and backup scope before using them. See [SKILL.md](SKILL.md) for more examples.

To run the same checks as [CI](https://github.com/jidekaixin2dian/fps-tune/actions/workflows/build.yml), use PowerShell 7.2+ on Windows and the .NET SDK specified in [global.json](global.json). Run this from the repository root.

```powershell
pwsh -NoProfile -File ./tools/ci.ps1
```

Results go to `work/test-results/`. Add `-Fast` to skip slow tests during development. Run the full suite before merging. Packaging, installation and publishing are separate steps.

</details>

## Feedback and license

When reporting a problem on [GitHub Issues](https://github.com/jidekaixin2dian/fps-tune/issues) or in [QQ group 659528489](https://qm.qq.com/q/yIjLxOFGCG), include the game, FpsTune version and steps to reproduce it. Hide personal paths and account names. Report security vulnerabilities privately as described in [SECURITY.md](SECURITY.md).

FpsTune’s own code uses the [MIT License](LICENSE). Keep the license and original notice, `Copyright (c) 2026 delta-force-tune contributors`, when redistributing. [Third-party licenses](THIRD-PARTY-NOTICES.txt) are also available under Settings, About. Game and hardware names identify supported products without implying sponsorship or endorsement.
