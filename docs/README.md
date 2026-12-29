# ZZZ Scanner Next

ZZZ Scanner Next 是旧版命令行扫描器的独立重写版，目标是做成可视化、快速、非侵入式的驱动盘导出工具。

## 开发计划

- [2.0.2 仓库导航重构](design/2.0.2/README.md)（[本地候选验收](design/2.0.2/verification.md#close01)） · [调研与证据](design/2.0.2/research.md) · [架构](design/2.0.2/architecture.md) · [分阶段实施](design/2.0.2/plan.md) · [验收矩阵](design/2.0.2/verification.md) · [执行手册](design/2.0.2/runbook.md) · [问题与取舍](design/2.0.2/issues.md)
- [2.0.1 扫描提速计划](design/2.0.1/README.md) · [定点修复与交付计划](design/2.0.1/plan.md#s3) · [复测与验收](design/2.0.1/verification.md#matrix) · [待解决问题](design/2.0.1/issues.md#open) · [移交 2.0.2 的事项](design/2.0.2/issues.md#carry)

## 当前能力

- WinForms GUI：检测窗口、预览详情区、开始/停止扫描、查看实时结果和日志。
- 默认使用当前用户权限：`app.manifest` 使用 `asInvoker`；仅当游戏进程完整性级别更高时返回结构化的 `elevation_required`，由网页按需请求 Helper 通过 UAC 重启扫描器。
- 非侵入式扫描：只使用窗口前置、鼠标点击、滚轮和屏幕截图，不读取或注入游戏进程。
- 快速扫描：扫描线程负责点击和截图，多个 OCR worker 异步消费队列。
- 数据驱动：驱动盘名称、词条候选、词条数值、扫描点位都在 `Data/*.json`。
- 重叠签名稳定遍历：默认使用 `OverlapSignaturePage`，以逻辑行集合记录已扫行，首屏扫描 1/2/3 行；1.0.51 使用 `WheelVerified + verify`，每次滚轮后以选中框行号变化和稳定释放帧确认恰好一行。
- 同属性盘保留：不同的已验证格子可导出完全相同的属性；相邻两件完全相同时仍须邻格往返证据；同一格子重复读取仍然拦截。缺少可靠位置时保留既有目标验证保护。
- 回顶确认：滑块接近顶部只作粗判，随后至少两次向上输入均无锚点位移、行内容稳定且顶部标记成立，才开始采集。
- 可设置读取范围：支持只读前 N 个、`0=不限制`、S 级任意等级与 0-4 条连续副词条、临时显示调试截图。

## 入口

- 项目文件：`ZZZ-Scanner.Next.csproj`
- 可执行文件：`bin/Release/net8.0-windows/ZZZ-Scanner.Next.exe`
- GUI 主窗体：`Ui/MainForm.cs`
- 扫描主流程：`Scanning/ScanController.cs`
- OCR：`Ocr/PaddleOcrRecognizer.cs`
- wiki 资料清洗：`Cleaning/DriveDiscCleaner.cs`

## 命令行诊断

- 扫描日志基准：
  `ZZZ-Scanner.Next.exe --scan-benchmark <scan-dir> [baseline-scan-dir]`

`--scan-benchmark` 只读取扫描输出目录，不启动 GUI、不申请管理员权限、不操作游戏窗口。传入 baseline 目录时会额外输出关键速度指标的百分比变化。

- Fast OCR 校准：
  `ZZZ-Scanner.Next.exe --ocr-fast-calibrate <shadow-parent> --output <index.json> --feature v6`

`--ocr-fast-calibrate` 读取多轮 `--ocr-shadow-dataset` 输出，生成模板索引和字段级策略。1.0.31 推荐 `--feature v6`：先做文字核心 canonical crop，再生成灰度、横向差分、纵向差分和边缘梯度 hash。少于两轮 shadow 数据时会生成安全禁用的 index，不会自动启用 assist。

- Fast OCR 特征评估：
  `ZZZ-Scanner.Next.exe --ocr-fast-feature-eval <shadow-parent>`

- 多视觉 profile 校准：
  `ZZZ-Scanner.Next.exe --ocr-fast-calibrate-visual-profiles <shadow-parent> --output <index.json> --feature v6`

- 多 index 合并：
  `ZZZ-Scanner.Next.exe --ocr-fast-merge-indexes <output.json> <index1.json> <index2.json> [...]`

1.0.34 内置已验证的本地三挡分辨率与云绝区零大窗口/普通窗口/全屏 Fast OCR v6 模板：`local-1280x720-current`、`local-1600x900-current`、`local-1920x1080-current`、`cloud-1592x896-current`、`cloud-1440x808-current`、`cloud-1920x1080-current`。`--profile-routing strict` 是默认 assist 路由：只有 exact profile 模板会参与导出，未知分辨率或未训练 profile 自动回退 PP-OCR。`family`、`compatible`、`auto` 仍保留为显式实验，不作为默认全局 fallback。`--ocr-fast-merge-indexes` 只合并 v6 canonical index，保留 profile-specific policies，并对 global/family policy 采用更严格的阈值。1.0.35 起网页 WebSocket `scan_req` 可显式传入 `processName`；云绝区零应传 `Zenless Zone Zero Cloud` 并配合 `visualProfileClient=cloud`。1.0.36 起 `name` 不再参与正式 Fast OCR assist，槽位/主词条非法组合会被导出前校验和 benchmark 拦截。

1.0.32 收紧 `selection_changed_stable_full_roi`：滚动后首格、retry/fallback/recover 场景、以及 selection 变化时间没有明确正值时，不允许只凭选中态变化接受详情面板。同排相邻格的弱 panel change 或点击后 25ms 内的过早 panel change 也不会开启接受门，而是记录 `PANEL_WEAK_CHANGE_BLOCKED` 并触发 stale retry。benchmark 输出 `selection_only_accept_count`、`post_scroll_selection_only_blocked_count`、`weak_panel_change_blocked_count` 和 `fast_exact_profile_accept_count`。

1.0.47 为相似盘片增加组合证据：普通同排项必须同时满足目标选中变化稳定双帧和完整稳定详情 ROI；首件、滚动后首件与 retry 必须先完成一次悬停隔离的邻格往返。详情强变化可以锁存，但 TextCore 与选中稳定仍逐帧确认。滚动动画出现歧义后会停止输入并在 500ms 内等待稳定，不能消歧时安全停止并保留已经排空 OCR 的部分结果。

- 已验证高速模式：
  `ZZZ-Scanner.Next.exe --scan-once --max-items 120 --fast-mode`

`--fast-mode` 会启用 fast profile 和 Fast OCR assist；模板索引不是 v3+ 或没有启用字段时会自动回退普通模式并写日志。

- 默认全量扫描（1.0.51：滚轮 + 选中框锚点验证）：
  `ZZZ-Scanner.Next.exe --scan-once --max-items 0`

`--row-advance-mode` 支持 `wheel` 和 `native-edge-click`，优先级为命令行、配置文件、profile。1.0.51 两个内置 profile 默认 `wheel`；旧底行点击仅用于 CLI 对照，网页传入旧值时改用 wheel 并记录覆盖事件。

- 锚点验证：`--selection-anchor off|shadow|verify|strict`；环境变量 `ZZZ_SCANNER_SELECTION_ANCHOR` 优先级最高。
- 现场采图：`--selection-anchor-capture --capture-mode gdi|dxgi`。
- 离线评估：`--selection-anchor-eval <png-or-directory> [--manifest <json>]`，裁剪图需要几何 manifest，无标注图仅输出检测结果。
- 滚轮探针：`--wheel-anchor-probe --runs 30 --selection-anchor verify --capture-mode dxgi`；加 `--continuous` 验证连续深列表推进。
- 主动锚点与到底诊断：`--anchor-force-active`、`--debug-inventory-count-delta 9`。后者预期保留真实库存并返回数量不一致的 partial，不视作正常全量完成。

- 旧原生底行点击（仅历史对照，**当前游戏中不可用**）：
  `ZZZ-Scanner.Next.exe --scan-once --max-items 0 --row-advance-mode native-edge-click`
  `ZZZ-Scanner.Next.exe --edge-scroll-probe --runs 30 --capture-mode gdi`

2026-11 游戏更新后点击视觉第 4 行不再滚动列表。1.0.51 本机对照中，旧模式在 visited=38 时触发重复保护，只导出 35 件 partial。这两条命令只用于复现旧行为，不要用于实际扫描；启动时会记录 `EDGE_CLICK_GAME_BEHAVIOR_WARNING`。

- 截图后端实验：
  `ZZZ-Scanner.Next.exe --scan-once --max-items 120 --fast-mode --capture-mode dxgi`

`--capture-mode` 支持 `gdi` 和 `dxgi`。网页高速扫描默认使用 DXGI；初始化失败、取帧超时或尺寸异常时会自动回退 GDI，并在 `scan.log` 记录回退原因。
1.0.47 起 DXGI 默认直接读取 raw BGRA 帧。`ZZZ_SCANNER_DXGI_RAW=0` 强制 bitmap 路径，`1` 强制 raw，未设置时使用 `default-raw`；日志同时记录 `dxgiFramePolicy` 与 `captureFrameBackend`。

- 面板稳定判定实验：
  `ZZZ-Scanner.Next.exe --scan-once --max-items 120 --fast-mode --capture-mode dxgi --panel-stability-mode text-core`

`--panel-stability-mode` 支持 `panel`、`text-core` 和 `auto`。`text-core` 只把可见 OCR ROI 的文字核心区作为稳定探针，不改变“看到变化、稳定、ROI 完整”边界。1.0.47 的 fast mode 强制使用 `Safe + TextCore`、120ms 下限和两帧稳定；网页传入的旧宽松参数只能兼容解析，不能降低这些门槛。

- 滚动接受策略实验：
  `ZZZ-Scanner.Next.exe --scan-once --max-items 120 --fast-mode --capture-mode dxgi --scroll-accept-mode early-one-row`

`--scroll-accept-mode` 支持 `safe` 和 `early-one-row`。`early-one-row` 在行签名确认当前视口只前进一行时提前接受滚动结果，多行 overshoot 仍会阻断，不做回滚修正。1.0.24 起 fast-mode 默认使用 `early-one-row`；需要保守对照时可显式传入 `--scroll-accept-mode safe`。

- 面板接受策略：
  `ZZZ-Scanner.Next.exe --scan-once --max-items 120 --fast-mode --capture-mode dxgi --panel-accept-mode adaptive-early-full-roi`

`--panel-accept-mode` 支持 `safe` 和 `adaptive-early-full-roi`。`adaptive-early-full-roi` 只在 warmup 后、非滚动后首格中启用；仍必须看到详情变化、12 ROI 全可见、达到本轮自适应最低等待，并保持 `quick_accept_count=0`。1.0.24 起 fast-mode 默认使用该策略；需要保守对照时可显式传入 `--panel-accept-mode safe`。

- 滚动后首格实验：
  `ZZZ-Scanner.Next.exe --scan-once --max-items 120 --fast-mode --capture-mode dxgi --post-scroll-panel-accept-mode adaptive-after-scroll`

`--post-scroll-panel-accept-mode` 支持 `safe` 和 `adaptive-after-scroll`。默认仍为 `safe`；实验模式只在滚动后首格尝试使用本轮观测到的 ROI 完整时机提前接受，仍必须看到详情变化、12 ROI 全可见并满足最低等待。

- 面板最低等待实验：
  `ZZZ-Scanner.Next.exe --scan-once --max-items 120 --fast-mode --capture-mode dxgi --panel-min-accept-floor 110`

`--panel-min-accept-floor` 允许 `90..120`。1.0.25 默认仍为 `120ms`；本机三轮 110ms 全部通过且平均更快，但最低轮未超过 1.0.24，因此它只作为显式复测参数。90ms 曾触发滚动签名一致性保护，不建议使用。

- 场景化面板最低等待实验：
  `ZZZ-Scanner.Next.exe --scan-once --max-items 120 --fast-mode --capture-mode dxgi --panel-floor-mode scene-adaptive --same-row-panel-min-accept-floor 105 --post-scroll-panel-min-accept-floor 110 --post-scroll-panel-accept-mode adaptive-after-scroll --scroll-tick-delay-ms 50`

`--panel-floor-mode` 支持 `static` 和 `scene-adaptive`。`scene-adaptive` 只让同排普通点击使用更低的最低等待；warmup、滚动后首格、视觉第 2 行补扫和 retry/fallback 场景仍保持保守下限。1.0.27 实测最佳 10 轮候选为上面的 105/110/scroll50 组合，10/10 轮 correctness pass，但 `completed_per_sec_avg=3.624`，没有超过 1.0.26 的最佳稳定候选，因此保留为显式实验。

- 全量扫描滚动冲突自愈：
  `ZZZ-Scanner.Next.exe --scan-once --max-items 0 --fast-mode --capture-mode dxgi --overlap-conflict-mode recover`

`--overlap-conflict-mode` 支持 `strict`、`recheck` 和 `recover`。普通模式默认 `recheck`，`--fast-mode` 默认 `recover`。1.0.28 起滚动后若出现 `scrollRows=1` 但签名估计 `signatureRows=2` 的冲突，会先连续复核列表签名；弱二行证据按一行继续并记录诊断，强二行只有在已扫逻辑行集合证明不会漏中间行时才接受，否则安全停止。

- 稳定性汇总：
  `ZZZ-Scanner.Next.exe --scan-stability-suite "publish 1.0.25\StabilitySuites\dxgi-default-20260629-193815"`

`--scan-stability-suite` 会汇总多轮扫描的速度分布、正确性通过数、失败/重复/ROI/overshoot/fallback/quick accept 总数，适合判断一个参数是否足够稳定。

- 后端稳定性矩阵：
  `ZZZ-Scanner.Next.exe --capture-stability-suite both --max-items 120 --rounds 5`

`--capture-stability-suite` 会自动串行执行 DXGI/GDI 以及 110ms 下限、滚动后首格 adaptive 的候选组合，并把每组扫描目录复制到 `StabilitySuites\capture-*` 下，再输出稳定性汇总。1.0.26 起 `--scan-stability-suite` 同时输出 `recommended_candidate`、`reject_reason` 和 `speed_vs_baseline_percent`。

1.0.27 起可传入 `--suite-profile speed-1.0.27`，固定跑 DXGI 默认、floor110+postscroll、scene-adaptive 105/100 与 scroll 60/50 的候选矩阵。

- 本轮自适应：
  `ZZZ-Scanner.Next.exe --scan-once --max-items 120 --fast-mode --adaptive-timing`

`--adaptive-timing` 启用本次扫描内的面板状态机自适应和 OCR backlog 限速；`--fast-mode` 默认启用，`--no-adaptive-timing` 可关闭做对照。不会写入长期机器 profile。1.0.19 起 fast-mode 在不放宽旧面板拒绝和 12 ROI 完整检查的前提下，缩短 DXGI warmup 后稳定帧要求，并把逐行滚动改为一行匹配稳定后早接受。

1.0.20 的实机 DXGI fast 验收目录为 `publish 1.0.20\Scans\2026-06-28-15-47-04-018-p75e8-c80c`：`MaxItems=120`、重复导出 0、`IncompleteRoi=0`、关键滚动验收全 pass，`completed_per_sec=3.406`。1.0.24 默认 DXGI fast 目录 `publish 1.0.24\Scans\2026-06-29-18-06-52-713-p1c74-dd74`，120 件全部 acceptance pass，`quick_accept_count=0`，`completed_per_sec=3.656`。1.0.25 默认 DXGI fast 三轮 suite `publish 1.0.25\StabilitySuites\dxgi-default-20260629-193815`，3/3 轮 correctness pass，`completed_per_sec_min=3.576`、`completed_per_sec_avg=3.593`；`--panel-min-accept-floor 110` 三轮 suite `publish 1.0.25\StabilitySuites\dxgi-floor110-20260629-194751`，3/3 轮 pass，`completed_per_sec_avg=3.675`，但最低轮未超过 1.0.24，因此保持显式实验。1.0.26 五轮 suite `publish 1.0.26\StabilitySuites\capture-both-20260629-200949` 中，DXGI `--panel-min-accept-floor 110 --post-scroll-panel-accept-mode adaptive-after-scroll` 5/5 轮 pass，`completed_per_sec_min=3.669`、`completed_per_sec_avg=3.719`，是当前最稳的显式提速候选；GDI 默认 5 轮出现 `export_duplicate_items_sum=2`，拒绝作为推荐后端。1.0.27 的 scene-adaptive 最终 10 轮 suite `publish 1.0.27\StabilitySuites\dxgi-scene105-post110-scroll50-final10-20260629-215153`，10/10 轮 pass，`completed_per_sec_min=3.574`、`avg=3.624`，未达到 3.8/s 或超过 1.0.26 候选，因此不升级默认。

## 重要限制

本版已经把旧版绝对像素点改成了按游戏客户区比例缩放，并给颜色判断加入容差；OCR 输入也会统一缩放到模型高度。因此它比旧版更抗分辨率变化。

但它仍然依赖背包页面整体布局。若游戏 UI 比例、语言或详情面板布局大改，需要维护 `Data/scan_profiles.json` 中的点位和矩形。
