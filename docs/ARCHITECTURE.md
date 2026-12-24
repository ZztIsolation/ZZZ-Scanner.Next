# Architecture

## Pipeline

1. GUI、命令行或网页请求创建 `ScanOptions`。
2. `ScanController` 先申请当前 Windows 会话的输入使用权，再找到游戏主窗口。1.0.54 的扫描任务与三种输入诊断共用命名对象 `Local\ZZZScannerNext.ActiveInput`。持有它的任务结束前，其他新版进程（包括普通权限进程遇到高权限进程持有该对象时的拒绝访问）均返回忙碌。旧版本和用户鼠标不受这个标记约束。
3. `GameWindow` 将窗口置前，校准截图。控制器先确认仓库页面，再按当前列表状态回顶。短仓单独确认首尾。有滚动条时，最终回顶复核要求滑块精确抵达轨道起点，并有至少 5 个连续像素。
4. 扫描线程 OCR 仓库数量，默认使用 `OverlapSignaturePage`：按固定 `4 x 9` 页面模型维护当前可视顶部逻辑行，并用已扫逻辑行集合做去重；首屏扫描视觉第 1、2、3 行，中途优先扫描未读的新行，底部补扫视觉第 4 行。
5. 扫描线程按 profile 中的相对坐标逐格点击。
6. 点击后用小区域色相/RGB 混合判断格子品质，官方扫描只接受 S 级。
7. 截取右侧详情面板，按 profile 中的 ROI 裁剪名称、等级、主属性，以及 0-4 组连续副词条。
8. 采集线程在分配序号前取得一个名额，首对、普通格和缓冲行共用同一上限。图片成功加入输入队列后由识别线程或收尾逻辑释放。
9. 各识别线程持有独立的 ONNX Runtime 会话。识别后用 `DriveDiscCleaner` 核对属性、槽位和数值，再发送成功、单件失败或等级停止结果。
10. 消费线程按序提交。首件迟到时继续接收后续结果，只有采集线程等待名额。连续提交成功或失败的条目后归还相应名额。用户取消、工作线程或消费线程异常会解除采集等待。
11. 采集结束先关闭输入，等待工作线程退出，释放剩余截图，再关闭结果队列并等待按序提交结束。最后写出导出文件并补一次资源采样。资源记录不包含网页收到通知的时间。
12. 重复保护器检查有位置证据的格子是否已使用。相邻详情完全一致时仍需验证目标切换。没有位置证据的旧路径还会统计连续重复次数。
13. 正常任务写入 `export.json`。部分结果写入 `export.partial.json`。限量成功时单独报告未覆盖全仓，接收端按任务状态、覆盖范围、消息完整性和发起账号的清理授权决定如何导入。

## Non-Invasive Boundary

本系统不读取内存、不挂钩、不注入 DLL。窗口交互仅限 Win32 API：

- `SetForegroundWindow`
- `SetCursorPos`
- `mouse_event`
- `Graphics.CopyFromScreen`

## Helper Trust Boundary

网页先向 `ZZZ-Scanner-Helper` 的 loopback HTTP 服务申请一次性令牌，再通过带令牌的 WebSocket 连接 Helper。
旧版直连 scanner WebSocket 只接受项目白名单中的浏览器 `Origin`。扫描器接收单条消息的上限为 256 KiB。单个服务进程限制并发任务，跨进程输入保护由控制器负责。

Helper 只允许通过 HTTPS 下载远程 manifest/扫描器包，本地开发可使用 loopback HTTP。
schema v2 manifest 同时描述 framework-dependent 和 self-contained 包；Helper 检查 OS build、x64 架构、
目录写权限、磁盘空间与 `Microsoft.WindowsDesktop.App 8.x`，确定存在桌面运行库时选择 FDD，缺失或不确定时
选择 self-contained。schema v1 继续兼容一个发布周期。manifest 在参与文件系统操作前必须通过 schema、
最低 Helper 版本、scanner 版本、SHA-256、压缩/展开大小和单文件 EXE 入口校验；
所有安装、临时目录和入口路径都必须位于 `%LOCALAPPDATA%\ZZZScannerNext` 对应根目录内。

当前 schema v3 清单包含各文件的路径、大小和 SHA-256，Helper 据此核对已安装的运行文件。旧格式使用经过校验的缓存包逐项比较。
`Scans` 和 `StabilitySuites` 作为运行时输出目录不参与“额外文件”拒绝规则；其它缺失、篡改或额外文件会触发重新安装。
浏览器会话结束时，Helper 会关闭内部 WebSocket 并终止本次会话创建的 scanner 子进程。

Helper 协议 v2 用固定错误码和结构化 `scan_error` 返回阶段、用户可读说明、补救建议、可重试标记、动作和
诊断编号。网页可调用 `repair_scanner`、`restart_scanner_elevated`、`open_log_folder` 和 `get_diagnostics`；
端口占用或协议注册失败等尚未建立浏览器连接的错误由原生 Windows 对话框显示错误码和日志位置。

Helper 1.4.0 起将协议升级至 v5，在原有 OCR 扫描编排之外新增受管抓包能力（`capabilities` 声明 `packet-capture`）：
- 按 `capture-manifest.json`（schema v1）校验 `launcherMinVersion`、`status`（`ready` / `updating` / `disabled`）、Windows 系统版本、SHA-256、压缩/展开体积与单文件入口 `zzz-capture-engine.exe`，仅在受管数据目录内安装与更新抓包引擎。
- 抓包任务由 Helper 触发一次性 UAC 提权启动引擎，将引擎的状态事件（`waiting_login` / `capturing` / `packetCount`）、快照结果与摘要转发给网页，并与 OCR 扫描共享全局互斥锁（同一时刻只允许运行其一）；会话结束、取消或异常退出时负责终止引擎子进程并确保不遗留后台捕获。
- 在无 .NET Desktop Runtime 的干净 Windows 机器上冷启动 self-contained OCR 子进程时，内部 WebSocket 握手采用 45 秒墙钟预算（`Stopwatch`），避免首次解压/加载慢触发误超时。

## Resolution Strategy

1.0.51 的默认下行事务为 `WheelVerified + SelectionAnchorMode.Verify`：以标准 `-120` 滚轮输入推进，追踪同一选中盘从屏幕行 r0 到 r1 的变化，在光标移开后至少两帧一致且网格稳定才提交一行。两行越界与可靠结构冲突均停止。选中框通过左右竖边几何与唯一性识别，复用同一张外扩网格帧。结构复核使用真实行距的卡片内部区域；旧四等分行签名保留给 off/回退。有可靠锚点时不以滑块微小位移决定行数，缺失锚点的 verify 事务才使用旧判定；strict 禁止回退。旧 `NativeEdgeClick` 仅保留为 CLI 对照路径，下面关于旧版本自动补位的描述属于历史行为，不代表当前游戏。

回顶分粗判和独立确认：先用有界滚轮与滑块顶部线索接近顶部，重试时放慢刻度发送以减少吞输入；再选定视觉第二行的锚点，至少两次向上输入后仍在原行、内容与帧稳定且顶部标记成立才确认。若锚点下移，继续纠正；确认前不建立绝对格子位置或启动 OCR 入队。确认后，位置随每张截图以不可变值传入异步 OCR，重复保护检查同一格子被读两次，不以同属性作为物品身份；相邻两件完全相同时仍要求邻格往返证据，因为位置证据不能证明详情面板已刷新。

`scan_profiles.json` 中保留 1920x1080 点位，但运行时会转换成比例坐标，再乘以当前游戏客户区尺寸。这样同一 UI 比例下可跨分辨率运行。

为了减少颜色波动导致的误判，profile 中有 `colorTolerance`。如果用户显示器、HDR 或游戏滤镜导致颜色变化，优先调整这个值。

`OverlapSignaturePage` 和 `SafeBandViewport` 依赖 `listGridRect` 和 `panelChangeProbeRect`。游戏在列表中部点击视觉第 1 行会自动向上补位，点击视觉第 4 行会自动向下补位，所以中间状态仍不主动点击这两行。重叠签名模式与旧安全带模式的关键差异是：如果一次滚动被游戏结算为两行，下一屏未读的缺口会落到视觉第 2 行；此时它会按逻辑行集合补扫该行，而不是反向上翻恢复。`CalibratedPage` 保留为高级兼容模式，它还依赖 `rowAlignProbeRect`。

逐行滚动（1.0.46 起）每个事务发送标准 `-120` 滚轮刻度，最多 2 个；1.0.51 默认由选中框锚点决定前进行数，下述行签名与滚动条判定仅在 `off` 或锚点不可用的回退事务中生效。早期版本使用较小的滚轮 delta 分步推进；每个小 tick 后会轮询行签名，看到一行位移并且该一行匹配稳定后立即接受，不再先等待整块列表达到固定稳定窗口。`SafeBandViewport` 在默认 `allowScrollRecovery=false` 时如果发现一次推进两行会停止并写出 `ROW_SCROLL_STRICT_STOP`。`OverlapSignaturePage` 会接受已验证的前进距离，保持可视顶部单调递增，并依靠下一屏重叠候选补扫漏出的逻辑行。1.0.23 增加 `ScrollAcceptMode=safe|early-one-row`：`safe` 保持原有确认路径；`early-one-row` 在行签名确认只前进一行时提前接受，多行 overshoot 仍阻断且不回滚。1.0.24 实测该策略与面板 early full ROI 接受组合后超过 1.0.20 DXGI fast 基线，因此 fast-mode 默认使用 `early-one-row`，但仍可显式回退 `safe`。

## OCR Strategy

详情面板文字位置是已知的，所以本系统不跑文字检测模型，只跑识别模型。每个 ROI 通过
`Bitmap.LockBits` 直接裁剪、双线性缩放并按 BGR/NCHW 写入归一化 tensor，再一次送入
`PP-OCRv5_mobile_rec_infer.onnx`。该托管预处理路径不再依赖 OpenCV。

这比全屏 OCR 快很多，也避免扫描游戏内无关文字。

点击新驱动盘前会记录详情多探针签名；截图前必须看到面板/文本探针变化、连续稳定，以及 12 个 OCR ROI 全部可见，避免把上一张详情面板重复入队。GDI 等待变化阶段会先截 `panelChangeProbeRect`，但签名仍按 12 个 ROI 的相对位置采样，避免整块稀疏采样漏掉文字变化；DXGI 在 warmup 后允许 1 帧稳定，但仍保留变化签名、ROI 完整和最低接受时间。未看到变化时只重试点击，不复用旧面板。1.0.32 起，`selection_changed_stable_full_roi` 不再作为直接接受旧面板的路径；滚动后首格、retry/fallback/recover 场景或 selection 变化时间无明确正值时会记录 `PANEL_SELECTION_ONLY_BLOCKED`，并继续走 stale retry。同排相邻格的弱 panel change 和点击后 25ms 内的过早 change 也会记录 `PANEL_WEAK_CHANGE_BLOCKED`，只有后续可靠面板变化或 retry 成功后才入队。

1.0.22 增加 `PanelStabilityMode=panel|text-core|auto`。`panel` 是默认稳定判定；`text-core` 只用 12 个 OCR ROI 的文字核心区计算稳定帧，核心框为左右各裁 6%、上下各裁 18%；`auto` 会在前 12 件 warmup 中同时记录 panel/text-core 稳定耗时，只有 text-core 明显更快且没有 stale/retry 风险时才选择。无论选择哪种模式，接受条件都仍然是“看到变化、12 ROI 全可见、达到最低等待、稳定帧满足”。本机 1.0.22 实测 text-core 没有提速，因此 fast-mode 默认仍回到 `panel`，text-core/auto 作为显式实验保留。

1.0.24 增加 `PanelAcceptMode=safe|adaptive-early-full-roi`。`safe` 保持原面板接受路径；`adaptive-early-full-roi` 只在 warmup 后、非滚动后首格中启用，接受条件仍是“看到详情变化、12 ROI 全可见、达到自适应最低等待”，并且不启用 quick accept。它用 ROI 完整帧作为早接受信号，避免等待整面板动画完全稳定；滚动后首格继续走保守路径。若机器上出现 UI 波动，可显式回退 `--panel-accept-mode safe`。

1.0.25 增加 `PostScrollPanelAcceptMode=safe|adaptive-after-scroll` 和 `--panel-min-accept-floor`，用于显式复测滚动后首格和最低等待下限；1.0.26 用多轮 suite 复核后，DXGI `110ms + adaptive-after-scroll` 是当前最稳的显式提速候选，但平均增益未达到默认升级门槛。GDI 单轮可能更快，但 1.0.26 五轮中出现重复导出，因此不作为推荐后端。

默认 OCR 使用自动 worker 并行、`OcrBatchSize=1`、`OcrQueueCapacity=48` 和 `OcrIntraOpThreads=3`；自动模式最多启用 2 个 worker。实机日志表明 batch 合大后单件耗时会退化，3 worker 虽能缩短收尾但更容易诱发滚动/面板等待波动，所以不作为默认。GUI 中仍可手动调整 worker、batch、队列容量和 IntraOp 线程；多 worker 只影响截图后的识别，不改变点击、等待、滚动逻辑。

Fast OCR 是字段名类 ROI 的可回退快路径。`--ocr-shadow-dataset` 保存经 PP-OCR 清洗后的 ROI 样本，`--ocr-fast-calibrate` 用多轮 shadow 数据生成模板索引：v3 包含 16x16 灰度 aHash 和横向差分 hash，v4 追加纵向差分 hash，v6 会先对 ROI 文字核心做 canonical crop，再生成灰度、横向差分、纵向差分和边缘梯度 hash。字段策略记录 `AssistEnabled`、`MinScore` 和 `MinMargin`。Assist 模式只替换通过字段策略的 `level/mainStat/subStat1..4`，数值字段和 `name` 仍交给 PP-OCR；未启用、未达阈值或不支持的 ROI 必须回退 PP-OCR。1.0.36 起 `name` 即使在模板策略中残留启用也会被运行时强制禁用，避免套装名模板误接受污染槽位。

1.0.31 起 Fast OCR 增加 profile family 路由。`visual_profile.json` 会记录 `ProfileFamilyId`，由 `client + aspect bucket + dpi bucket + quality` 组成。1.0.32 起默认 `--profile-routing strict` 只允许 exact profile 模板参与 assist 导出；`family`、`compatible` 和 `auto` 仍可用于离线评估或显式实验，但不会作为默认 assist 路径。1.0.34 将完成本地三挡分辨率与云绝区零大窗口/普通窗口/全屏验收的 v6 模板内置到 `Data/ocr_fast_templates.json`，覆盖 `local-1280x720-current`、`local-1600x900-current`、`local-1920x1080-current`、`cloud-1592x896-current`、`cloud-1440x808-current` 和 `cloud-1920x1080-current`。`--ocr-fast-calibrate-visual-profiles --feature v6` 会写出 `ProfileFieldPolicies` 与 `FamilyFieldPolicies`，任一字段只有跨轮/跨 profile `false_accepts=0` 并达到接受率门槛才启用。`--ocr-fast-merge-indexes` 可合并多个 v6 canonical index，保留 profile-specific policies，并对 global/family policy 采用更严格阈值。`--fast-mode` 会在索引通过 v3+ 与启用字段校验后启用 fast profile 和 assist，否则回退普通模式。

1.0.18 起，`--fast-mode` 默认启用本轮自适应等待。它只在内存中记录当前扫描的面板变化、稳定帧、ROI 完整和 OCR backlog，不写长期机器 profile。面板接受必须满足“看到变化、稳定、12 个 ROI 全部可见”；OCR backlog 高时通过 bounded queue 和小幅点击前延迟降速。1.0.19 在这个边界内优化采集等待，主要减少 DXGI warmup 后稳定帧和滚动稳定等待，不把未验证的固定短延迟写成默认。1.0.20 增加内部 frame API 和 `captureFrameBackend` 诊断；DXGI raw BGRA 只保留为显式实验路径，默认 DXGI 发布候选仍使用稳定的 bitmap fallback。1.0.21 记录 quick accept 诊断，但默认关闭：实测跳过完整稳定等待会导致重复导出或速度退化。1.0.22 记录字段级稳定诊断，但 text-core/auto 未达默认推荐门槛。1.0.23 记录滚动后首格诊断并加入 `early-one-row`，但默认仍保持 `safe`。1.0.24 在面板接受中加入 `adaptive-early-full-roi`，并把 fast-mode 默认切到 `adaptive-early-full-roi + early-one-row`；最终 DXGI 120 件为 `3.656/s` 且全部 correctness acceptance pass。1.0.26 没有进一步放宽默认安全边界，而是增加 `--capture-stability-suite` 证明候选是否足够稳定。

## Performance Benchmark

命令行 `--scan-benchmark <scan-dir> [baseline-scan-dir]` 会汇总点击间隔、面板等待、滚动、OCR、资源占用和验收风险。1.0.26 起 `--scan-stability-suite` 输出 `recommended_candidate`、`reject_reason` 和 `speed_vs_baseline_percent`，`--capture-stability-suite` 会自动串行跑 GDI/DXGI 候选并汇总；1.0.24 起输出 `roi_complete_frames`、`selected_stable_frames`、`panel_frames_after_warmup` 和 `accept_gate_reason_*_count`，用于判断面板接受卡在变化、ROI 完整、稳定帧还是最低等待；1.0.23 起输出 `same_row_panel_wait_ms`、`post_scroll_first_panel_wait_ms` 和 `post_scroll_first_cell_total_ms`，用于拆分同排普通点击与滚动后首格等待；1.0.22 起输出 `panel_text_stable_ms`、`panel_stable_source_*`、`rarity_probe_ms` 和 `selection_probe_ms`，用于判断字段级稳定是否真的减少等待，以及新增探针成本是否抵消收益；1.0.21 起输出 `quick_accept_count`、`quick_accept_rate_percent`、`panel_frames` 和 `selection_change_ms`，用于评估快速面板接受实验是否真的减少等待且不引入重复；1.0.18 起输出 `adaptive_throttle_ms`、`ocr_backlog_before_enqueue` 和 `adaptive_panel_min_ms`，用于判断本轮自适应是否介入；1.0.16 起输出 `panel_change_ms`、`panel_roi_ms`、`panel_stable_ms`、`after_scroll_extra_ms` 和 `capture_limited`，用于判断瓶颈在采集端还是 OCR 端。1.0.15 起输出 `fast_accepted_per_item`、`fast_rejected_per_item`、`ppocr_roi_per_item` 和 `fast_match_ms_per_item`，用于判断 assist 是否真的减少 PP-OCR ROI。1.0.3 起输出 `overlap_viewport_count`、`overlap_row_scanned_count`、`overlap_scroll_accepted_count` 和 `acceptance.overlap_rows_complete`，用于判断重叠页扫描是否覆盖全部导出。`unsafe_visual_row2_clicks` 仍会排除重叠模式下合理的缺口补扫，继续用于发现非预期的视觉第 2 行点击。
