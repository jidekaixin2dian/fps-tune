<p align="center">
  <img src="assets/readme/frame-time.svg" width="560" alt="">
</p>

<h1 align="center">FPS 帧律</h1>

<p align="center">
  游戏卡了，看看当时电脑在忙什么。<br>改完设置，跑同一段路比一比。
</p>

<p align="center">
  <strong><a href="https://github.com/jidekaixin2dian/fps-tune/releases/download/v2.0.1/FpsTune-Setup-2.0.1.exe">下载离线完整版 · v2.0.1</a></strong><br>
  Windows 10 / 11 x64 · 自带 .NET 运行库
</p>

<p align="center">
  <a href="#下载与安装">其他下载</a> ·
  <a href="https://github.com/jidekaixin2dian/fps-tune/releases/tag/v2.0.1">更新说明</a> ·
  <a href="https://github.com/jidekaixin2dian/fps-tune/issues">反馈问题</a> ·
  <a href="README.en.md">English</a>
</p>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/screenshots/v2/console-dark.png">
  <img src="assets/screenshots/v2/console-light.png" width="100%" alt="帧律运行控制台。中间选择游戏和开局方案，两侧查看硬件配置和实时负载">
</picture>

<p align="center"><sub>帧律 v2.0.1 实际界面 · 截图数据仅作演示</sub></p>

## 下载与安装

第一次用，选[离线完整版](https://github.com/jidekaixin2dian/fps-tune/releases/download/v2.0.1/FpsTune-Setup-2.0.1.exe)就行。安装后打开帧律，到「游戏库」里点「扫描已安装游戏」。没找到的话，点「添加游戏」，选游戏本身的 `.exe` 文件。

- **[轻量在线版](https://github.com/jidekaixin2dian/fps-tune/releases/download/v2.0.1/FpsTune-Setup-Lite-2.0.1.exe)** 安装包更小。电脑缺少运行库时，安装程序会从微软下载。
- **[便携版](https://github.com/jidekaixin2dian/fps-tune/releases/download/v2.0.1/FpsTune-Portable-2.0.1.zip)** 解压后运行 `FpsTune.exe`。需要先装 [.NET 10 桌面运行库](https://dotnet.microsoft.com/download/dotnet/10.0)（x64，10.0.12 或同系列更新补丁）。

安装包还没做代码签名，Windows 可能会提示「未知发布者」。请从[项目发布页](https://github.com/jidekaixin2dian/fps-tune/releases/tag/v2.0.1)下载，运行前核对 [SHA256 校验值](https://github.com/jidekaixin2dian/fps-tune/releases/download/v2.0.1/SHA256SUMS-v2.0.1.txt)。校验值能帮你确认文件是否完整，不能代替发布者签名。

已有旧版？先完成或还原上次没做完的操作。应用内更新使用离线完整版，会在安装前校验文件。[查看更新日志](CHANGELOG.md)

## 帧率挺高，为什么还会卡？

平均帧率会把偶尔的卡顿藏起来。比如下面这段，平均有 **93 FPS**，但其中两帧明显比旁边的帧慢。折线上的两个红点，标的就是这两帧。

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/screenshots/v2/hud-dark.png">
    <img src="assets/screenshots/v2/hud-light.png" width="300" alt="CS2 悬浮窗示例。渲染帧率 93 FPS，1% Low 为 43 FPS，帧时间曲线上有两个红点">
  </picture>
</p>

先启动游戏，点帧律右上角的「悬浮窗」，选「卡片」。如果只看到「上屏 FPS」，按提示点「以管理员重启」。等卡片显示「**渲染 FPS**」和折线，才有游戏逐帧数据。

感觉卡顿时，点「**拍下现场**」。打完这局，回控制台打开「卡顿记录」，就能查看当时的帧时间、显卡负载、显存和后台占用。

这些读数能帮你缩小排查范围。比如显存快满了，可以先把纹理质量降一档，回到同一个地方再试。

## 调了限帧，怎么还卡在 144？

在「游戏库」里打开「**游戏调校**」。对已适配的游戏，帧律会把游戏配置和驱动设置摆在一起。

<p align="center">
<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/screenshots/v2/tuning-dark.png">
  <img src="assets/screenshots/v2/tuning-light.png" width="100%" alt="三角洲行动的游戏调校页。游戏文件限帧 144 FPS，显卡驱动限帧 165 FPS">
</picture>
</p>

图里《三角洲行动》的驱动上限是 **165 FPS**，游戏里却限了 **144 FPS**。这时只调高驱动上限，游戏里那道限制还在。试着只留一处限帧，再跑一遍。帧律只读取游戏配置，游戏内的选项由你自己改。

## 改了设置，怎么知道有没有用？

1. 在「游戏库」里选好游戏，点「检测此游戏」。进游戏后，先跑一遍熟悉的路线，让游戏把资源加载完。
2. 打开「系统优化」里的「全部优化项」，看清副作用，先只勾一项。点「**对照一下**」，填好测试条件。
3. 跟着提示走同一段路，改前和改后各测 60 秒。中途会让你确认改动，其他设置和画质都保持不变。

<p align="center">
<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/screenshots/v2/verdict-dark.png">
  <img src="assets/screenshots/v2/verdict-light.png" width="100%" alt="前后对照建议回滚。平均帧率从 100 变为 100.3，1% Low 只提高了 0.1%">
</picture>
</p>

图里的平均帧率只从 **100 变成 100.3**，慢的那部分帧也几乎没变。帧律建议回滚。点「立即回滚」，就能用这次对照的备份撤销改动。

如果结果是「证据不足」，换一条更容易重复的路线再测。想自己比较两局，也可以在「性能会话」里选两条记录，查看平均帧率、1% Low 和 P99 帧时间，或导出 HTML 报告。

<details>
<summary>怎么看 1% Low 和 P99？没读到帧怎么办？</summary>

- **1% Low** 反映最慢那部分帧的表现，通常越高越好。**P99 帧时间**越低越好。比如 P99 是 20 毫秒，就表示 99% 的帧能在 20 毫秒内完成。
- 常规对照把改前、改后各 60 秒分成六段，每段 10 秒，用这些片段估计平均帧率变化的 95% 置信区间。P99 帧时间恶化超过 3% 时，不建议保留改动。一次对照只能说明这次测试的表现。
- 需要重启的项目一次只能测一项。手动重启后可以接着测或还原，其他随重启变化的因素也会影响结果。
- 日常打开帧律不需要管理员权限。采集帧时间时，内置的 PresentMon 需要管理员权限才能读取 Windows 图形事件（ETW）。远程桌面、虚拟显示器或反作弊驱动都可能影响采样。检测到多个活跃画面来源时，帧律会暂停统计 FPS，继续记录硬件负载。

</details>

## 还有哪些常用功能？

- **开局准备**　到控制台的「准备设置」选好滤镜、显示器和内存整理选项，保存后点「开局准备」。
- **自动录制**　在「性能会话」里勾选要记录的游戏。默认关闭，开启后下次启动游戏时生效。
- **网络排查**　到「维护备份」查看延迟和端口占用。找不到入口时，按 `Ctrl+K` 搜索。
- **撤销改动**　打开「维护备份」里的「备份与还原」，核对改动记录，再选要恢复的项目。

**删掉的着色器缓存无法还原。** 游戏下次重建缓存时，可能会暂时更卡。

<details>
<summary>哪些改动能还原？</summary>

帧律不往游戏进程里注入代码，也不改写游戏文件。对支持还原的系统或驱动设置，帧律先备份原值，读不到原值就停止写入该项。还原失败、目标已被其他程序修改或驱动身份变化时，保留记录供核对。

导入备份用于保留记录。换了机器、重装系统或换了 Windows 用户后，旧记录不能直接拿来还原。关闭休眠后可以重新开启，但恢复不了已删除的休眠文件内容、原类型和大小。

分辨率调整作用于当前桌面。无边框游戏通常跟随桌面，独占全屏以游戏内设置为准。确认创建的 NVIDIA 模式会留在驱动列表里。目前只实测过单屏，双屏和热插拔还没实测。单屏测试中有一次驱动没有采用全屏拉伸，帧律检测到后已回退。

</details>

<details>
<summary>数据存在哪？会上传吗？</summary>

检测结果、游戏路径、备份、会话和日志保存在 `%LocalAppData%\FpsTune`，不会自动上传。诊断包由你手动导出，可能含有设备和操作记录，分享前请检查。清除本地数据或降级前，先备份整个目录。

帧律默认在启动时检查 GitHub Releases，可以在设置里关闭。检查更新时 GitHub 会收到连接所需的 IP 地址和 `FpsTune` 客户端标识，不会收到硬件信息、游戏列表或日志。GitHub 和 QQ 分别按各自的服务规则处理访问和社区资料。

</details>

<details>
<summary>命令行、文件校验和本地测试</summary>

在下载目录打开 PowerShell，把下面命令输出的哈希与[发布页的校验清单](https://github.com/jidekaixin2dian/fps-tune/releases/download/v2.0.1/SHA256SUMS-v2.0.1.txt)对照。

```powershell
Get-FileHash .\FpsTune-Setup-2.0.1.exe -Algorithm SHA256
```

在程序目录里运行以下命令。把示例路径换成你的游戏路径。执行 `-Capture` 前，请先启动游戏，确保只有一个进程匹配这个路径，再用管理员权限打开 PowerShell。

```powershell
.\FpsTune.exe -Version
.\FpsTune.exe -Detect -Game "C:\Games\Game.exe" -Json
.\FpsTune.exe -ListRestore -Json
.\FpsTune.exe -Capture -Game "C:\Games\Game.exe" -Duration 60 -Json
.\FpsTune.exe -License
```

`-Apply` 和 `-Restore` 会直接执行操作。先核对目标、选项和备份范围。更多用法见 [SKILL.md](SKILL.md)。

开发者可在 Windows 上使用 PowerShell 7.2+ 和 [global.json](global.json) 指定的 .NET SDK，在仓库根目录运行与 [CI](https://github.com/jidekaixin2dian/fps-tune/actions/workflows/build.yml) 相同的检查。

```powershell
pwsh -NoProfile -File ./tools/ci.ps1
```

测试结果在 `work/test-results/`。日常开发可加 `-Fast` 跳过慢测，合并前请跑全量。打包、安装与发布是独立步骤。

</details>

## 反馈与许可

遇到卡顿或读不到帧率，可以在 [GitHub Issues](https://github.com/jidekaixin2dian/fps-tune/issues) 写下游戏名、帧律版本和复现步骤，也可以加入 [QQ 交流群 659528489](https://qm.qq.com/q/yIjLxOFGCG)。请先遮住个人路径和账号。安全漏洞请按 [SECURITY.md](SECURITY.md) 私下报告。

帧律自身代码采用 [MIT 许可](LICENSE)。再分发时请保留许可和原版权声明 `Copyright (c) 2026 delta-force-tune contributors`。第三方组件适用[各自的许可](THIRD-PARTY-NOTICES.txt)，也可在「设置」的「关于」中查看。文中提到的游戏和硬件品牌用于说明适配情况，与厂商无赞助或背书关系。
