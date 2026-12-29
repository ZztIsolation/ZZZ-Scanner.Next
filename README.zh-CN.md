# ZZZ Scanner Next

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![最新版本](https://img.shields.io/badge/%E6%9C%80%E6%96%B0%E7%89%88%E6%9C%AC-v2.0.1-059669.svg)](https://github.com/ZztIsolation/ZZZ-Scanner.Next/releases/tag/scanner-2.0.1)
[![支持平台](https://img.shields.io/badge/Windows-x64%201809%2B-2563eb.svg)](#支持环境)
[![在线计算器](https://img.shields.io/badge/%E5%9C%A8%E7%BA%BF%E8%AE%A1%E7%AE%97%E5%99%A8-zzzcaculator.top-7c3aed.svg)](https://zzzcaculator.top)

面向《绝区零》的 Windows 零注入驱动盘扫描器与 NativeAOT 计算器助手（Helper）。它仅截取可见的游戏仓库界面并在本机运行 PP-OCRv5 识别，将驱动盘数据直接导入 [ZZZ 计算器](https://zzzcaculator.top) 或导出本地 JSON——**不读取游戏内存、不注入代码、不安装游戏插件、也不 Hook 游戏进程**。

**[English](README.md)** · **[正式版本下载](https://github.com/ZztIsolation/ZZZ-Scanner.Next/releases)** · **[在线计算器](https://zzzcaculator.top)** · **[计算器仓库](https://github.com/ZztIsolation/zzz_calculator)**

## 核心优势与 2.0.1 进展

- **零内存接触、构建公开可核验**：全部截图与 PP-OCRv5 ONNX 识别均在本机完成；官方 CI 流水线公开发布清单，并支持逐文件 SHA-256 校验。
- **`2.0.1` 显著提速且坚持零错读保护**：
  - 通过详情面板提前采集与经校验的双行滚动，大幅减少等待与翻页次数，导出结果与 `1.0.54` 基准逐字节一致。
  - **真机实测表现**（本地 PC 客户端、1920×1080、100% 缩放、DXGI，重启游戏后的干净环境，零失败、零缺件）：

    | 测试场景 | 扫描件数 | 总耗时 | 平均速度 |
    | --- | ---: | ---: | ---: |
    | 全仓驱动盘扫描 | 986 | 195.9 秒 | **5.03 盘/秒** |
    | 遇到未满级停止 | 636 | 116.4 秒 | **5.47 盘/秒** |

  - 实际速度受设备性能与后台负载影响；非 1080p、异 DPI 或云·绝区零会自动保持 `1.0.54` 保守扫描策略，不拿准确率换速度。
- **完备的防错与防误删机制**：
  - 通过选中框行号锚点与滚动条步距实时校验，及时发现漏滚或异常偏移。
  - 区分不同格子中属性完全相同的驱动盘，相邻两件完全相同时自动执行邻格往返复核，确认详情面板已刷新。
  - 直接评估截取画面（兼容常见 HDR / 夜间模式），窗口被遮挡、失焦或切换页面时立即安全停机。
  - 扫描取消或中断时保留已确认结果，不会触发计算器误删未扫到的旧盘。
- **一体化 Helper 1.4.0 生态**：
  - NativeAOT 独立助手（无需预装 .NET 8），通过仅监听本机的 `127.0.0.1:22355` 协议 v5 桥接网页计算器。
  - 同时承接 **屏幕扫描 OCR（`2.0.1`）** 与 **Windows 原生 PktMon 抓包读取（`1.0.3`）** 两种导入方式。
  - 自动检测本机 .NET 8 桌面运行时，智能下载精简包（约 22 MB）或自包含包（约 85 MB），支持镜像回退、断点续传与事务化无感升级/回退。

## 当前支持边界与 2.0.2 路线图

[2.0.2 本地候选](docs/design/2.0.2/README.md) 优先减少大仓库翻行时的误停。扫描器根据选中框和卡片的实际移动确认位置，在滚动条变化很小或画面延迟时自动复核。公开下载仍为 2.0.1。

| 方向 | 当前正式状态（`2.0.1` / `Helper 1.4.0`） | `2.0.2` 规划方向 |
| --- | --- | --- |
| 本地 1920×1080、100% 缩放、DXGI | 已验收高速路径（提前采集 + 双行滚动） | 验证单行和双行的扫描顺序、异常恢复与长时性能 |
| 本地 1280×720、1600×900、96 DPI | 已验收保守 Fast OCR 与锚点路径 | 优先验证小位移下的连续扫描，再评估高速模式 |
| 非 1080p / 异 DPI / 云·绝区零 | 自动走保守安全路径与回退保护 | 开展多分辨率、异 DPI 与云端专项真机验收 |
| 原生抓包导入桥接 | 已由 Helper `1.4.0` + 抓包引擎 `1.0.3` 支持 | 与 OCR 路径并行维护 |

完整设计与验收账本见 [2.0.1 专题文档](docs/design/2.0.1/README.md)、[测试记录](docs/TESTING.md) 与 [性能说明](docs/PERFORMANCE.md)。

## 项目组成

- **桌面扫描器（`ZZZ-Scanner.Next.exe`）**：WinForms 界面与命令行扫描器，内置 PP-OCRv5 ONNX 模型。
- **NativeAOT 助手（`ZZZ-Scanner-Helper.exe`）**：供 [ZZZ 计算器](https://zzzcaculator.top) 调用的 `zzz-scanner://` 协议桥接与包生命周期管理器。
- **发布流水线**：从同一份源码同步构建框架依赖包（`win-x64-fdd`）和自包含包（`win-x64-self-contained`），输出 schema-v3 校验清单。

## 目录

- [支持环境](#支持环境)
- [选择安装方式](#选择安装方式)
- [推荐方式：计算器和 Helper](#推荐方式计算器和-helper)
- [手动安装](#手动安装)
- [扫描前准备游戏](#扫描前准备游戏)
- [使用桌面扫描器](#使用桌面扫描器)
- [输出文件](#输出文件)
- [权限与 UAC](#权限与-uac)
- [故障排查](#故障排查)
- [已知限制](#已知限制)
- [命令行用法](#命令行用法)
- [从源码构建](#从源码构建)
- [安全与隐私](#安全与隐私)

## 支持环境

| 项目 | 正式支持范围 |
| --- | --- |
| 操作系统 | Windows 10 1809 / Build 17763 及以上，Windows 11 |
| 系统架构 | x64 Windows 和 x64 程序包 |
| Windows 版本 | 普通版、N 版和 LTSC 均属于发布测试目标 |
| 游戏客户端 | 本地 PC 客户端、云·绝区零 |
| 游戏语言 | 简体中文界面 |
| 主要布局 | 当前简体中文驱动盘仓库界面，主要面向 16:9 |
| OCR | 程序内置 PP-OCRv5 ONNX 模型，识别在本机完成 |

当前不支持：

- Windows 7、Windows 8/8.1，以及 Build 17763 以前的 Windows 10；
- 32 位 Windows、x86 进程和 ARM64 Windows；
- 非简体中文的游戏界面；
- 手机端、主机端、Wine/Proton，以及未适配的串流画面布局；
- 替换仓库 UI 的模组，或未来游戏更新后尚未适配的新界面。

通过 Helper 启动时，Helper 会在下载前检查 Windows Build 和系统架构；手动解压运行会绕过预检，但不会让不支持的系统变得兼容。

### 已验证的视觉配置

严格 Fast OCR 配置目前验证过以下分辨率：

- 本地客户端：`1280x720`、`1600x900`、`1920x1080`（`2.0.1` 高速路径面向本地 `1920x1080`、96 DPI、DXGI）。
- 云·绝区零：`1440x808`、`1592x896`、`1920x1080`。

其他 16:9 分辨率按游戏客户区等比例缩放，未知视觉配置会自动回退到 PP-OCR，不会强行套用邻近配置。仓库就绪检测直接基于捕获画面（“驱动仓库”标题语义 + 灰度网格/面板结构），需连续两帧库存数一致后才允许输入，并在扫描期间用边缘基线持续守护页面状态。

## 选择安装方式

### 方式 A：在线计算器 + Helper（推荐）

适合绝大多数玩家。Helper `1.4.0` 会自动完成：

- 检测 Windows 版本、系统架构、目录写权限与磁盘剩余空间；
- 检测 .NET 8 桌面运行时并只下载最适合本机的程序包；
- 校验包体大小、SHA-256、ZIP 路径、入口文件以及解压后的全部文件；
- 支持下载断点续传、多镜像回退与缓存一键修复；
- 统一承接 OCR 扫盘（`2.0.1`）与原生抓包（`1.0.3`）。

### 方式 B：手动下载独立包

适合需要独立运行桌面界面或命令行工具的用户：

| 程序包 | 适用场景 | .NET 要求 |
| --- | --- | --- |
| `ZZZ-Scanner.Next-win-x64-fdd.zip` | 本机已安装 `Microsoft.WindowsDesktop.App 8.x` x64 | 需已安装 |
| `ZZZ-Scanner.Next-win-x64-self-contained.zip` | 未安装 .NET 8 或不确定本机环境 | 无需安装 |

两个程序包包含完全相同的扫描器、OCR 模型、数据文件、ONNX Runtime 和应用内 Visual C++ 运行库；自包含包体积更大是因为额外内置了 .NET 桌面运行时。

## 推荐方式：计算器和 Helper

### 1. 下载并核验 Helper

从官方 [GitHub Releases](https://github.com/ZztIsolation/ZZZ-Scanner.Next/releases) 或直接在 [zzzcaculator.top](https://zzzcaculator.top) 的导入弹窗下载 `ZZZ-Scanner-Helper.exe`。请放在固定且可写的目录，不要在压缩包或临时预览目录内直接运行。

Helper 采用 NativeAOT 构建，不依赖 .NET 8。由于当前二进制未购买商业代码签名，SmartScreen 或杀毒软件可能会提示拦截；请仅放行来自官方发布页的文件，并可按如下命令核对哈希：

~~~powershell
Get-FileHash .\ZZZ-Scanner-Helper.exe -Algorithm SHA256
~~~

双击运行一次 Helper，它会将自身安装到当前用户的受管目录、注册 `zzz-scanner://` 协议并仅在 `127.0.0.1:22355` 监听。

### 2. 从计算器一键启动

1. 启动《绝区零》（简体中文界面）并打开 **仓库 → 驱动盘**。
2. 在浏览器打开 **[zzzcaculator.top/discs](https://zzzcaculator.top/discs)**，点击 **从游戏导入**（可选抓包读取或屏幕扫描 OCR）。
3. 选择本地客户端或云·绝区零，允许浏览器打开 `zzz-scanner://`。
4. 保持游戏窗口可见，扫描结束前请勿操作鼠标、滚轮、排序或筛选条件。

网页会向 Helper 申请一次性令牌，再通过受令牌保护的本机回环 WebSocket 通信，任意第三方网站无法接入。

### 3. 自动选包、缓存与更新行为

Helper 会综合检查注册表、标准安装目录和 `dotnet --list-runtimes`：

- 确认存在 .NET 8 桌面运行时：下载 `win-x64-fdd`（压缩包约 22 MB，预检空间约 160 MiB）。
- 未检测到或不确定：下载 `win-x64-self-contained`（压缩包约 85 MB，预检空间约 358 MiB）。
- 启动前若运行时不可用：自动回退一次自包含包，且永不静默安装系统级 .NET。

受管文件统一位于：

~~~text
%LOCALAPPDATA%\ZZZScannerNext\
  helper\        ZZZ-Scanner-Helper.exe
  packages\      临时下载目录（校验解压完成后自动清理 ZIP）
  runtime\       <版本号>\<包标识>\
  outputs\       最近一次成功与最近一次失败的扫描产物
  logs\          helper-YYYYMMDD.log
~~~

Schema v3 清单记录了运行目录中每个文件的大小和 SHA-256。新版本只有在子进程 WebSocket 握手成功后才会正式切换激活，旧版本在切换瞬间短暂共存，避免新包启动失败破坏原有可用版本。

## 手动安装

### 1. 完整解压

将整个 ZIP 解压到普通可写目录，确保 `ZZZ-Scanner.Next.exe`、`Data`、`Resources\models`、`onnxruntime.dll` 与随包附带的 VC 运行库处于同一目录结构下。切勿混用不同版本的文件，也不要从第三方 DLL 网站单独替换文件。

### 2. 启动桌面界面

运行 `ZZZ-Scanner.Next.exe`。程序默认以当前普通用户权限（`asInvoker`）启动。

独立版默认参数：

- 进程名：`ZenlessZoneZero`（云·绝区零请改为 `Zenless Zone Zero Cloud`）
- 读取上限：`0`（不限件数）
- 品质：`S`
- 仅扫描 15 级驱动盘：开启
- 自动置顶游戏窗口：开启
- 高速 OCR：开启
- 截图后端：GDI（本地 1920×1080、100% 缩放可切换为 DXGI 以启用 2.0.1 高速路径）
- 经验证高速模式：默认关闭，按需勾选

## 扫描前准备游戏

每次扫描前请确认：

1. 游戏界面为简体中文，且已停留在驱动盘仓库界面。
2. 使用受支持的本地/云端窗口布局，保持系统缩放与分辨率稳定。
3. 关闭遮挡网格或详情面板的悬浮窗、录屏浮标等覆盖层。
4. 确认排序与筛选条件，扫描期间不要触碰鼠标和键盘。
5. 游戏版本更新、驱动升级、切换分辨率或本地/云端切换后，先跑一次 30 件冒烟扫描确认无异常。

## 使用桌面扫描器

1. 点击 **检测窗口 / Detect Window**，确认能正确识别游戏进程和主窗口。
2. 按需确认基础设置：

| 设置项 | 含义 | 建议 |
| --- | --- | --- |
| 进程名 | 需要定位的 Windows 进程 | 本地填 `ZenlessZoneZero`；云端填 `Zenless Zone Zero Cloud` |
| 读取上限 | 最多读取件数，`0` 为不限 | 冒烟测试填 `30`，回归验证填 `120`，正常导入填 `0` |
| 品质 | 正式扫描固定为 S 级 | 计算器内已有的 A/B 级库存保持兼容 |
| 仅 15 级 | 遇到首个未满级驱动盘即停止 | 正常导入建议开启；关闭后可继续识别 0～4 条副词条的低等级 S 盘 |
| 置顶游戏窗口 | 输入与截图前激活游戏窗口 | 常规保持开启 |

3. 首次使用建议保持高级设置默认。点击 **开始扫描 / Start Scan** 启动；如需中途终止，点击 **停止 / Stop**。

## 输出文件

独立版每次扫描都会在可执行文件同级创建独立目录（`Scans\YYYY-MM-DD-HH-mm-ss-fff-p<进程>-<随机码>\`）；Helper 模式统一保存在 `%LOCALAPPDATA%\ZZZScannerNext\outputs`。

| 文件 | 用途 |
| --- | --- |
| `export.json` | 清洗后的驱动盘导出结果，可直接导入计算器 |
| `scan.log` | 版本、参数、进度、安全事件、回退与报错记录 |
| `ocr_diagnostics.csv` | 各区域耗时与 OCR 诊断数据 |
| `*.error.txt` | 单件识别失败的详细原因 |
| `*.non15.txt` | 触发正常停机的首个未满级驱动盘信息 |

对外分享日志或截图前请先检查内容——截图包含游戏界面，日志可能含本机路径信息。

## 权限与 UAC

扫描器声明为 `asInvoker`，正常情况下不需要管理员权限。如果游戏本身是以管理员身份启动的，Windows 会阻止普通权限进程向高权限窗口发送输入，此时扫描器会返回 `elevation_required`，网页计算器会提示通过 Helper 单独为扫描器请求一次 UAC 提权（拒绝则返回 `uac_cancelled`）。

建议平时游戏与扫描器均以普通用户权限运行，不必长期以管理员身份运行全部程序。

## 故障排查

- **Helper 无法启动**：检查 SmartScreen、Windows 安全中心保护历史、杀毒软件隔离区、x64/系统版本要求，以及 `22355` 端口是否被其他进程占用。正常的 Helper 可通过 `http://127.0.0.1:22355/` 查看状态。
- **计算器提示 Helper 缺失或版本过旧**：在计算器中点击 **下载并更新助手**，运行最新 `ZZZ-Scanner-Helper.exe`（`1.4.0+`）并确认一次性接管，保持网页导入抽屉打开即可自动重连。
- **下载失败**：直接点击 **重试**（支持断点续传与多镜像回退）。若持续失败，通常与代理/TLS 拦截、断网、`%LOCALAPPDATA%` 空间或权限不足、或安全软件删除 ZIP 有关。
- **包损坏或提示缺少原生 DLL（`0xC0000135`）**：在计算器中点击 **修复扫描器**；检查杀毒软件是否误删随包 DLL，并确认完整解压了 x64 程序包，切勿从第三方网站单下 DLL。
- **找不到游戏窗口**：确认已启动游戏本体（而非启动器）、停留在驱动盘仓库页面，且本地/云端客户端选项与当前进程一致。
- **识别异常或提前停机**：确认简体中文界面、窗口无遮挡、扫描期间未移动鼠标或按键，并查看 `%LOCALAPPDATA%\ZZZScannerNext\logs` 或 `scan.log`。

## 已知限制

- 强依赖可见 UI 坐标、面板刷新节奏与简体中文 OCR 词典，游戏版本改版界面可能导致失效。
- `2.0.1` 高速路径目前面向本地 `1920x1080`、96 DPI、DXGI；其他分辨率、缩放或云端会自动回退保守路径。
- GDI 需要可见且未被遮挡的桌面窗口；DXGI 依赖显卡、驱动与会话状态，异常时自动回退 GDI。
- 极端色彩滤镜、强烈 LUT、悬浮层或 UI 模组会触发安全停机，程序不提供绕过视觉安全门禁的强制开关。
- 未签名二进制文件可能触发 SmartScreen 或安全软件拦截。
- 非侵入式实现不代表获得游戏官方授权，使用者需自行承担相关规则与账号风险。本社区项目与 HoYoverse / 米哈游无官方隶属或背书关系。

## 命令行用法

命令行模式主要用于可复现回归验证与开发调试；实机扫描同样会接管鼠标和游戏窗口。

### 单次扫描

~~~powershell
.\ZZZ-Scanner.Next.exe --scan-once --max-items 30
.\ZZZ-Scanner.Next.exe --scan-once --max-items 120 --fast-mode --capture-mode dxgi
~~~

| 参数 | 说明 |
| --- | --- |
| `--process <name>` | 本地（`ZenlessZoneZero`）或云端（`Zenless Zone Zero Cloud`）进程名 |
| `--profile <name>` | 指定扫描配置档 |
| `--max-items <n>` | 读取上限，`0` 表示不限 |
| `--rarities S,A` | 逗号分隔的品质过滤 |
| `--include-non15` | 继续扫描未满级 S 级驱动盘 |
| `--no-bring-to-front` | 不自动置顶游戏窗口 |
| `--capture-mode gdi\|dxgi` | 指定截图后端 |
| `--fast-mode` | 启用已验证高速配置与 Fast OCR |
| `--selection-anchor verify\|strict\|off` | 选中框锚点验证模式 |
| `--adaptive-timing` / `--no-adaptive-timing` | 强制开启或关闭自适应等待 |
| `--ocr-workers 0..4` | OCR 并发工作线程，`0` 为自动 |
| `--ocr-batch 1..16` | OCR 批大小 |
| `--ocr-queue 1..256` | 队列容量 |
| `--ocr-intra-op 1..8` | ONNX 内部线程数 |
| `--config <json>` | 加载 `ScanRunCommand` JSON 配置 |

退出码：`0` = 零失败完成，`1` = 出现失败，`73` = 已有另一个扫描任务占用互斥锁，`130` = 用户取消。

### 离线评测与维护工具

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

校准与发布门禁详见 [架构说明](docs/ARCHITECTURE.md) 与 [测试记录](docs/TESTING.md)。

## 从源码构建

环境要求：Windows x64、.NET 8 SDK，以及 `Resources\models\PP-OCRv5_mobile_rec_infer.onnx`（大体积模型不纳入 Git 跟踪，请从官方 Release 获取并校验哈希）。

~~~powershell
dotnet restore
dotnet build ZZZ-Scanner.Next.csproj -c Release -p:NuGetAudit=false
dotnet build Launcher\ZZZ-Scanner.Helper.csproj -c Release -p:NuGetAudit=false
dotnet run --project Tests\ZZZ-Scanner.Next.RegressionTests.csproj -c Release -p:NuGetAudit=false
.\scripts\publish-slim.ps1
~~~

构建产物输出在 `dist\`（`win-x64-fdd.zip`、`win-x64-self-contained.zip`、`publish-helper\ZZZ-Scanner-Helper.exe`、`scanner-manifest-<version>.json`、`publish-report-<version>.json`）。官方 CI 使用 `-RequireVCRedistLayout` 并校验包体大小、PE 依赖、模型哈希与确定性 ZIP 结构。

## 安全与隐私

- 截图与 OCR 全部在本地执行，正常扫描不会向本仓库上传截图或驱动盘内容。
- 网页联动仅走本机回环 HTTP/WebSocket（`127.0.0.1:22355`），并受来源白名单与一次性令牌保护。
- 可选的匿名诊断汇总（仅含区域完整度、耗时、窗口尺寸、DPI、后端等结构化指标，绝不含驱动盘属性、OCR 文本、截图或本机路径）默认关闭，可在计算器设置中随时开关。
- 远端清单、安装包和重定向强制 HTTPS；ZIP 解压拒绝路径穿越并强制逐文件 SHA-256 校验。
- WebSocket 消息有严格大小上限，命名互斥锁确保同一时间只运行一个扫描任务。

## 更多文档

- [2.0.1 设计、规划与验收账本](docs/design/2.0.1/README.md)
- [架构说明](docs/ARCHITECTURE.md)
- [测试与发布证据](docs/TESTING.md)
- [性能说明](docs/PERFORMANCE.md)
- [数据来源](docs/DATA_SOURCES.md)
- [变更日志](docs/CHANGELOG.md)
- [YAS 调研笔记](docs/yas-study.md)

## 许可证

[MIT](LICENSE)
