# FPS 帧律 · fps-tune

[简体中文](README.md) · [English](README.en.md) · [官方下载](https://github.com/jidekaixin2dian/fps-tune/releases/tag/v2.0.1)

面向 Windows 玩家的系统设置调校与性能测量工具：检测 → 审阅 → 应用 → 实测 → 还原。
提供桌面界面和命令行两种使用方式。

[![release](https://img.shields.io/github/v/release/jidekaixin2dian/fps-tune?style=flat)](https://github.com/jidekaixin2dian/fps-tune/releases/tag/v2.0.1)
![platform](https://img.shields.io/badge/Windows-10%2F11%20x64-blue?style=flat)
[![license](https://img.shields.io/github/license/jidekaixin2dian/fps-tune?style=flat)](LICENSE)
[![build](https://img.shields.io/github/actions/workflow/status/jidekaixin2dian/fps-tune/build.yml?branch=main&label=build&style=flat)](https://github.com/jidekaixin2dian/fps-tune/actions/workflows/build.yml)
[![QQ](https://img.shields.io/badge/QQ-659528489-12B7F5?style=flat)](https://qm.qq.com/q/yIjLxOFGCG)

## 版本与下载

**[v2.0.1](https://github.com/jidekaixin2dian/fps-tune/releases/tag/v2.0.1)** 适用于支持 .NET 10 的 Windows 10/11 x64。首次安装推荐离线完整版，应用内更新也使用这份安装包。

本次修复了单画面录制误报、1% Low 计算不一致和中断会话恢复问题。导入的旧电源计划记录缺少指纹时，可先核验其他项目，再单独确认归档。升级前请完成或还原未决操作。详见[更新日志](CHANGELOG.md)。

| 文件 | 用途 |
|---|---|
| [FpsTune-Setup-2.0.1.exe](https://github.com/jidekaixin2dian/fps-tune/releases/download/v2.0.1/FpsTune-Setup-2.0.1.exe) | **离线完整版**，自带 .NET 运行库，安装时可断网。 |
| [FpsTune-Setup-Lite-2.0.1.exe](https://github.com/jidekaixin2dian/fps-tune/releases/download/v2.0.1/FpsTune-Setup-Lite-2.0.1.exe) | **轻量在线版**，缺少运行库时从微软下载。 |
| [FpsTune-Portable-2.0.1.zip](https://github.com/jidekaixin2dian/fps-tune/releases/download/v2.0.1/FpsTune-Portable-2.0.1.zip) | **便携版**，解压后运行。需预装 [.NET 10 Windows Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)（x64，10.0.12 或同系列更新补丁）。 |
| [SHA256SUMS-v2.0.1.txt](https://github.com/jidekaixin2dian/fps-tune/releases/download/v2.0.1/SHA256SUMS-v2.0.1.txt) | 用 `Get-FileHash -Algorithm SHA256 <文件>` 核对下载文件。 |

当前程序未做代码签名，Windows 可能提示未知发布者。运行前核对来源及校验值；校验值用于检查内容一致性，不能替代发布者签名。
便携包和安装包均包含完整 LICENSE 与第三方声明；软件「设置 → 关于 → 开源许可」和 CLI `-License` 也可查看全文。

安装版提供帧律品牌安装向导，可选择安装目录；再次安装时保留原目录作为默认值，也可自行调整。更新提示展示主要变化，支持自动下载、校验、安装与重启，并显示下载和准备进度；也可打开官方下载页。

## 界面预览

![工作台 · 亮色主题，演示游戏条目](assets/screenshots/v036/overview-light.png)

| 显示与画质 | 系统检测 |
|---|---|
| ![DLSS 与显示设置](assets/screenshots/light/09-display.png) | ![系统检测](assets/screenshots/light/02-detect.png) |

| 画面滤镜与参数 | 声音均衡器 |
|---|---|
| ![SDR 画面滤镜与参数](assets/screenshots/light/10-color.png) | ![Equalizer APO 声音均衡器](assets/screenshots/light/11-equalizer.png) |

<details>
<summary>更多界面：开局准备、深色主题、优化、性能记录与维护</summary>

![开局准备配置 · 亮色主题](assets/screenshots/light/08-preparation.png)
![工作台 · 深色主题](assets/screenshots/01-overview.png)
![优化与审阅](assets/screenshots/03-optimize.png)
![性能记录](assets/screenshots/04-session.png)
![设置](assets/screenshots/06-settings.png)
![维护工具](assets/screenshots/07-maintenance.png)

</details>

悬浮窗支持精简、卡片与长条（界面示例，数值为演示数据）：

![精简无底色悬浮窗 · 界面示例](assets/screenshots/hud/compact-transparent.png)

![悬浮窗卡片 · 界面示例](assets/screenshots/hud/card-light.png)

![透明长条 · 界面示例](assets/screenshots/hud/strip-transparent.png)

## 当前功能

- **工作台与紧凑控制台**：首页顶部显示实时资源占用和优化达标数，下面是开局准备、一键优化和常用入口。支持深浅主题和主题切换过渡，单层微对比边框、同心圆角与底色按钮；暗色强调字重自动减一档，文件名截断保留扩展名，指标使用等宽数字。展开与收起平滑反转，保存操作短回弹；可使用本地图片作为背景。低配模式或 Windows 关闭动画时直接切换。
- **检测与系统调校**：目录共 53 项，逐项展示当前状态、权限、重启要求和副作用。内置 6 档预设（保守 3 项、均衡 4 项、竞技 17 项、画面 8 项、笔记本 10 项、直播 11 项），也可自定义选择。应用、一键优化或还原后自动重新检测，同步项目状态与首页建议。
- **开局准备**：为当前游戏保存专属方案，或使用通用默认；组合内存整理、SDR 画面滤镜、数字振动和目标显示器，开局前一键执行。可选完整整理（受保护后台工作集 + 全部待机缓存），显示阶段与结果，可停止后续步骤；旧方案保持原范围。
- **开局护航**：把游戏切换、已保存的滤镜、自动录制和后台让路统一到一条流程，可在首页暂停并还原。自动录制与后台让路默认关闭，后台调度只作用于明确选中的进程。
- **游戏限帧**：按游戏设置 NVIDIA 前台、后台帧率上限，并可单独还原。
- **游戏调校**  从首页或游戏库进入，选中游戏后即可查看专项建议。三角洲行动和无畏契约支持只读配置体检，可查看限帧、画质、驱动、滤镜和听声设置，做 60 秒同条件对比。三角洲可排查掉帧，无畏契约可检查 CPU 策略和 DPC 延迟。
- **游戏库**：独立页面扫描、添加、搜索和重命名游戏，支持移除与撤销，直达所选游戏的检测、准备方案、显示与性能会话。识别三角洲行动、CS2、VALORANT、APEX、PUBG、使命召唤、Fortnite、Warframe 等客户端，支持共享游戏库与手动选择 EXE。识别路径不等于已完成每款游戏的性能或反作弊兼容性验证。
- **显示与画质**：按游戏调整 NVIDIA DRS / DLSS 配置和 N 卡数字振动；整屏 SDR 支持 11 种画面预设、亮度、对比度、Gamma、暗部提亮及 RGB 调节，逐屏保存原值并可还原。通用屏幕曲线路径适用于支持该接口的 AMD、NVIDIA、Intel 输出；ICC、画面参数与数字振动集中在同一工作区，可叠加调整；用内置已打码实机截图或自己的图片即时对比，直接拖动图中分界查看效果。高级 ICC 支持自选 `.icc` / `.icm` 和关联还原。
- **分辨率**：在“显示与画质 → 分辨率”选择屏幕，点选 4:3 预设或编辑宽高、锁定比例，默认沿用当前刷新率。支持试用驱动已有模式与创建 NVIDIA 自定义模式；限时确认、小型确认窗口、独立守护回退和一键还原。缩放由驱动验证，未采用请求时说明原因并回退。
- **电源细项**：在“优化 → 打开电源细项”搜索当前方案，分别调整插电和电池取值，查看隐藏项。改动前会备份原值。
- **外置准星与输入**：准星支持一直显示、开火时显示和战术据枪模式。在“常用工具 → 键鼠缓冲区深度”可按鼠标报告率计算推荐值。
- **声音均衡器**：在“常用工具 → 声音均衡器”调整 10 段频率、前级增益和音效预设，可固定设备或在页面打开时跟随默认输出。不知道从哪调时用「游戏听声」：风噪抵消、脚步增强、防炸耳三个旋钮换出一条曲线，先看曲线预览再生成，生成后仍是普通的十段，可以继续手改。首次需安装 Equalizer APO、配置输出设备，并按提示重启。
- **驱动版本建议**：按具体 NVIDIA 型号、系统和笔记本/台式机查询官方最新 WHQL 正式驱动，显示日期和来源；AMD、Intel 提供对应官方入口。
- **更改显卡名称**：提供 GTX 750 Ti、GTX 1050 Ti 等 8 个预设，应用前预览，可还原原名称。修改 Windows 设备描述，显卡能力保持原样。
- **设置分类**：外观、壁纸、启动与通知、游戏与方案、数据与权限、关于；设置自动保存。圆角提供上版经典、当前大圆角两个预设及四组自定义调节，壁纸提供圆角预览与短滑条。
- **日常维护**：查看固定磁盘空间和内存工作集前 8 项，按需刷新；打开 Windows 存储清理、已安装应用、任务管理器、启动应用、可靠性历史、资源监视器、网络和更新页面。快照保留在当前页面，不自动上传。
- **网络与端口**：在维护工具查看网卡、DNS 与网关，对指定主机进行 ICMP / TCP 测试，查看延迟、未响应与波动；支持停止和导出。按进程、地址或端口筛选 TCP/UDP、IPv4/IPv6 占用快照，也可通过 Ctrl+K 搜索入口。
- **内存整理**：一键完整整理可收缩可整理后台的工作集并整理全部待机缓存；也可仅整理待机、仅处理所选后台或组合执行。显示阶段、数量、耗时与前后读数，可停止后续步骤。保留游戏、系统与反作弊保护；低内存自动整理仍默认关闭。
- **缓存维护**：先预览当前用户的 DirectX / NVIDIA 着色器缓存，再确认清理；跳过占用或预览后变化的文件。删除的缓存不能还原，下次运行会重建，可能短暂卡顿。
- **性能会话**：本机记录 CPU、内存、GPU、显存和帧时间，按游戏保存录制条件模板，搜索和筛选历史，双选两次记录直接比较平均 FPS、1% LOW 与 P99，并导出独立 HTML 报告。帧时间采样内置官方签名版 PresentMon（2.5.1），装好即可测，机器上已安装的版本也会被识别；采样走系统 ETW，需要管理员权限。性能会话页的「延迟预算」按最近一次采样给出输入、帧生成、显示三段数值，缺字段如实标「不可测」并给下一步。退出时自动保存录制；长时间记录有容量边界，达到上限明确提示。
- **显卡读数**：NVIDIA 优先通过只读 NVML 接口采样，调用失败时回退驱动查询；AMD、Intel 或无法核实归属的多卡环境只显示可验证的整机读数。
- **前后对照**：在“优化”页点「对照一下」，改前自动采 60 秒 → 在审阅窗确认要应用的项 → 冷却 → 改后采 60 秒，结论卡给出平均帧增益与 95% 置信区间，按「值得保留 / 建议回滚 / 证据不足」三档判定；不值时「立即回滚」按本次对照自己的备份还原，应用失败或改后采样失败会自动还原并说明原因。需重启的项目可单项进入对照：手动重启后续测或还原，仅报告前后差异，不直接推断原因。
- **收益档案**：在“游戏库 → 收益档案”查看每个游戏或每台机器的对照次数、最佳确认收益、最近时间与增益趋势，可导出与导入（导入先预演新增与重复条数，不覆盖已有数据）；换机器或换显卡后旧结论如实标注“只作参考”，程序或驱动版本变化时会提示并支持 60 秒只读复测。
- **性能悬浮窗与自动记录**：标题栏“悬浮窗”在任意页面打开，支持精简/卡片/长条、0–100% 底色透明度、位置保存、置顶和点击穿透；“游戏精简”使用 420×44 DIP 无底色穿透条，保留找回。卡片布局显示最近 60 帧的帧时间折线，超过 2 倍中位数的帧标红并给卡顿计数；「拍下现场」把卡顿帧、当时显卡利用率 / 显存 / 温度 / 功耗、后台占用前 3 名与 HAGS / MPO 状态写成取证文件，可从首页或性能会话的「卡顿记录」回看最近 30 条。关掉悬浮窗立即停止采集，不占开销。录制时显示近期 FPS 与 1% LOW，未采到时显示缺失状态。性能会话可勾选游戏，启用从下次启动到退出的自动录制与保存，默认关闭，不接管手动会话。
- **引导与反馈**：性能记录与「对照一下」提供入门步骤；QQ 加群反馈与更新提醒独立显示，加群提示可选择不再提醒。
- **备份与恢复**：统一列出系统、游戏驱动配置、ICC、数字振动、画面参数、分辨率及均衡器的备份；可核验中断操作，导出完整恢复资料，并在同机同 Windows 用户下导入。

这些功能调整系统或驱动配置，不修改游戏文件、不注入游戏进程。效果取决于硬件、驱动、游戏和场景，以同机对照测量为准。帧时间采样依赖系统 ETW：Windows 预览版系统、远程或虚拟显示会话（串流、远控桌面）、带反作弊内核驱动的机器上可能读不到帧。这时界面会分清是哪一类原因——没有管理员权限、图形事件被系统或反作弊拦下（会写出丢掉的图形事件条数）、目标窗口没在渲染——并给出对应做法，不会用估算值充数。

## 快速开始

运行 `FpsTune.exe`，选择游戏并做一次检测，在优化页审阅所选项目后应用。
先测试少量项目；通过性能会话或「优化 → 对照一下」判断是否保留。
需要管理员的操作会提示重启为管理员；应用以 `asInvoker` 启动，不在启动时要求管理员权限。

日常开局：在“游戏库”选游戏，进入“概览 → 准备设置”保存专属或通用方案，再点“开局准备”。要加入完整内存整理，在其中选择“开局内存整理 → 完整整理”后保存。记录条件模板只描述实测条件，不代替游戏内画质或桌面分辨率设置。

<details>
<summary>命令行用法（进阶使用）</summary>

```powershell
.\FpsTune.exe -Detect -Json                       # 只读检测
.\FpsTune.exe -Detect -Game "C:\Games\Game.exe" -Json
.\FpsTune.exe -Apply -Preset balanced -Json       # 应用前审阅并同意所选项目
.\FpsTune.exe -Apply -Items game-mode,gpu-pref -Game "C:\Games\Game.exe" -Json
.\FpsTune.exe -ListRestore -Json                  # 查看备份范围
.\FpsTune.exe -Restore -Json                      # 还原支持的备份
.\FpsTune.exe -Capture -ProcessName game -Duration 60 -Out capture.json   # 采一次帧时间（需管理员）
.\FpsTune.exe -Capture -Game "C:\Games\Game.exe" -Duration 60 -Json
.\FpsTune.exe -Version                           # 版本与构建提交
.\FpsTune.exe -License                           # 完整许可证与第三方声明
```

目录标记 36 项需要管理员、20 项需要重启。CLI 执行 Apply / Restore 即开始操作，需在已同意的范围内使用。
AI 助手操作流程见 [SKILL.md](SKILL.md)。

</details>

## 备份与实测的边界

每次受支持的系统或驱动设置写入前保存原值，读取原值失败时停止该项写入。恢复仅处理本工具记录的目标；外部修改、设备或驱动身份变化、旧备份信息不足时，会保留备份并报告需要核对的项目。
分辨率调整作用于当前登录会话的桌面，无边框游戏通常跟随桌面，独占全屏仍以游戏内设置为准；确认创建的 NVIDIA 模式保留在驱动列表。目前已完成单屏实测，双屏与拔插尚未实测；本机全屏拉伸请求未被驱动采用，已检测并回退。

备份导入用于保存记录，不把其他机器或重装前的备份当成本机可直接执行的恢复指令。
关闭休眠可重新启用，但删除的休眠文件内容和原文件类型、大小不属于恢复范围；缓存清理同样不属于可逆设置。

帧时间采样使用内置的官方签名版 PresentMon；机器上已装过其他版本时会识别并复用，调用前检查签名与发布者。ETW 会话需要以管理员身份运行。
「对照一下」要求同一硬件、游戏、画质与路线，改前改后各采 60 秒，结论按 6 段 10 秒样本估计 95% 置信区间；判定分「值得保留 / 建议回滚 / 证据不足」三档，P99 恶化超过 3% 时不建议保留。其余收益阈值见程序判定记录。
这些是规则判定，不是统计显著性证明。回滚失败会报告并保留恢复记录。

## 更新与隐私

默认启动检查本仓库 GitHub Releases，可在设置中关闭，也可手动检查。
发现新版本时展示主要变化；点击「打开下载页面」前往对应版本，优先选择 EXE 安装包。更新由你决定。
下载使用官方 HTTPS 发布资产，并核验同一 Release 的 SHA256 清单。GitHub 直连不稳时，更新弹窗会给出一个蓝奏云备用链接（与安装包内容一致，同样用 SHA256SUMS 核对）。

硬件检测、游戏路径、设置备份、会话和日志保存在 `%LocalAppData%\FpsTune`，不自动上传。
更新请求会向 GitHub 提供网络连接所需的 IP 和 `FpsTune` User-Agent，不发送硬件、游戏清单或日志。GitHub 与 QQ 各自按其服务规则处理访问和社区资料。
诊断包由你手动导出，可能包含设备、设置与操作记录；分享前检查内容。移除本地记录前，先保留需要的备份。

详细版本变化见 [CHANGELOG.md](CHANGELOG.md)。

## 本地验证

在 Windows 的仓库根目录用 PowerShell 7.2+ 和 `global.json` 指定的 .NET SDK 运行 `pwsh -NoProfile -File ./tools/ci.ps1`。这与 GitHub 构建共用脚本检查、锁定依赖还原、Release 编译和全量测试。平时可加 `-Fast` 跳过慢测，合并前跑全量。每次测试的摘要和原始结果保存在 `work/test-results/`。打包、安装和发布另行执行。

## 社区交流与反馈

欢迎加入 **FPS 帧律开发者交流群**，交流软件使用经验、反馈问题、提出功能建议，也可以讨论开发者的其他开源软件项目。

- **QQ 交流群：659528489** · [一键加群](https://qm.qq.com/q/yIjLxOFGCG)
- **问题反馈与功能建议：** [GitHub Issues](https://github.com/jidekaixin2dian/fps-tune/issues)

项目欢迎正常使用、学习和分享。转载或分发时，请遵守项目的开源许可，并尽可能注明原项目来源。

**说明：** QQ 群主要用于社区交流，不保证实时技术支持。涉及安全漏洞或隐私信息的问题，请勿直接在群内公开。
安全漏洞请通过仓库的私密漏洞报告私下提交，流程见 [SECURITY.md](SECURITY.md)。

## 许可与分发

项目自身代码使用 [MIT License](LICENSE)，保留原有 `Copyright (c) 2026 delta-force-tune contributors` 声明；项目更名没有改变历史声明。
MIT 允许使用、修改、复制、分发、再许可和商业使用，条件是保留版权与许可声明。注明项目来源是建议，不是新增的许可限制；修改版可另行命名并清楚说明其来源。
第三方组件的许可范围见 [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt)，不能用本项目 MIT 替代第三方许可。

项目名称用于识别本项目，提及游戏或硬件品牌用于说明适配对象，不表示相关厂商赞助或背书。软件按 MIT 原文提供，不承诺固定帧数收益。
