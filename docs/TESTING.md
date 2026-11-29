# Testing

## 2026-11-28 1.0.52 滚动前选中框基准确认

当前分支 `test/1.0.52` 已完成基准确认门、点击映射、用户日志回放和 DXGI 帧诊断代码。离线回归 **81/81 通过**，其中新增用例覆盖：

- 1920×1080、1600×900、1280×720 与非零客户区原点的点击反算；
- 选中框连续两帧确认、弱帧/错行中断和重确认；
- 用户 2026-11-28 第二次滚动日志：旧基准得到 `anchor_grid_movement_conflict`，按最后点击的第 3 行第 9 列得到 `anchor_1_row_confirmed`；
- 旧基准导致 `ConfirmedZeroMovement`、可能补发第二格的静默漏行路径。

本节目前只有本地构建和离线回放证据，尚未宣称 175% DPI 用户环境或各分辨率真机矩阵通过。下一步需运行 1.0.52 包的 DXGI/GDI 探针与用户环境复测，并回收 `WHEEL_ANCHOR_BASELINE_SAMPLE`、`anchor-baseline-mismatch-top-*.png` 和帧诊断字段。

### 2026-11-29 当前游戏窗口真机复测

当前机器只有 1920×1080、DPI 96 显示器；绝区零窗口客户区为 1920×1080。使用当前 1.0.52 Release 构建、`ZZZ背包驱动盘-16比9-fast`、`selection-anchor=verify`：

| 场景 | 结果 | 关键证据 |
| --- | --- | --- |
| DXGI raw 锚点探针 30 次 | **30/30** 一行 | 基准确认失败 0、最终冲突 0、歧义停止 0、回退 0 |
| GDI 锚点探针 30 次 | **30/30** 一行 | 基准确认失败 0、最终冲突 0、歧义停止 0、回退 0 |
| DXGI 普通短扫描 | **30/30** 完成 | 失败 0、重复 0、`no_false_scroll_advance=pass`、`wheel_anchor_no_conflict=pass` |
| GDI 普通短扫描 | **30/30** 完成 | 失败 0、重复 0、`no_false_scroll_advance=pass`、`wheel_anchor_no_conflict=pass` |

1600×900、1280×720 的 GDI/DXGI 历史真机采集夹具由 1.0.52 当前检测器离线复核：4 组共 287 个标注样本，失败 0。当前没有第二个非 96 DPI 显示器，因此 175% DPI 仍以用户夹具回放和后续用户环境复测为准。原始本地复测目录为 `Experiments/live-1.0.52-20261129/`，不提交库存截图。

## 2026-11-26 1.0.51 云绝区零快速实测

使用已发布构建 `1.0.51+c65402e80a3f9d9f632212167880beff29c46f63` 的原始 FDD 包，进程 `Zenless Zone Zero Cloud`，1920×1080、96 DPI、库存 990 件。三轮均为 DXGI raw，无 GDI 回退；显式指定云端 profile、strict 路由和锚点 verify。

| 模式 | 件数 | benchmark 退出码 | 与本地同库存基准逐项比较 | 总耗时 |
| --- | --- | --- | --- | --- |
| fast-mode，高速模板 assist | 30 | 0 | **1 件错误**，其余 29 件一致 | 12.747s |
| 普通 PP-OCR，采集影子 ROI | 30 | 0 | 全部一致 | 12.259s |
| 普通 PP-OCR | 200 | 0 | 全部一致，内容与顺序均一致 | 69.610s |

高速模式第 5 件的第二条副属性实际为 `异常精通 +9`，导出却为 `暴击伤害 9%`。assist 日志显示字段 `subStat2` 由 `cloud-1920x1080-current` 模板接受为“暴击伤害”，分数 `0.934570`，第二候选“穿透值”同分，margin 为 0 仍被接受；数值 PP-OCR 原文为 `9`。随后普通 OCR 的独立截图清楚显示“异常精通”，两轮普通导出均与已有本地基准一致。这是高速模板名称误识别，不是缺行或滚动错位。benchmark 缺少逐项真值对照，所以退出码 0 不代表本次高速识别准确。

200 件普通扫描约 2.873 件/s，20 次推进全部有锚点证据，锚点回退、冲突和未验证重复均为 0；两次向上输入后的锚点与轨道顶部联合确认通过。此次结果支持当前云端 1080p 环境下的普通模式短扫描，**云端高速模式不通过准确性验收**。未覆盖云端全量、其他分辨率或网络波动；不据此宣称所有云端环境通过。

本机证据：`Experiments/cloud-1.0.51-20261126/`，包含三轮扫描日志、benchmark、逐项摘要 `summary.json`、错误差异 `smoke-30-diff.json` 和普通 OCR 的原始 ROI。未修改已发布程序或公开更新清单。

## 2026-11-26 1.0.51 最终重复保护修订复验

恢复相邻同属性盘的邻格往返要求后，完成 1920×1080、96 DPI、本地 SDR 的最新代码真机复验：

| 样本 | 导出数 | benchmark | 与已有全量基准的内容及顺序 | 耗时 |
| --- | --- | --- | --- | --- |
| `release-1.0.51/scan-200-1` | 200 | 0 | 前 200 件完全一致，missing=extra=0 | 79.446s |
| `release-1.0.51/scan-200-2` | 200 | 0 | 前 200 件完全一致，missing=extra=0 | 74.614s |
| `release-1.0.51/scan-full` | 990 | 0 | 990 件逐项一致，missing=extra=0 | 366.417s |

三轮均请求 DXGI fast、使用 verify，实际均出现 DXGI→GDI 回退；扫描计时包含从当前列表位置回顶，因此不纳入固定起点、纯 DXGI 性能对照。每轮 `wheel_anchor_accepts_explained=pass`、未验证重复为 0；全量 `export_verified_position_duplicates=2`，原有两组同属性盘保留。对应原始日志、导出、benchmark 与逐项对账摘要位于本机 `Experiments/release-1.0.51/`，不上传个人库存。

本地独立代码复核通过；Scanner 与 Helper Release 构建均零警告、零错误。回归首轮 74/75（既有 `relative row probe overhead` 为 5.87%，超过 5% 门槛），独立复跑 75/75（该值为 -4.53%）；未放宽性能断言。相邻同属性的正反例由回归覆盖，本次未改变游戏排序来构造相邻实物场景。

本节为源码真机复验记录；正式 Actions 产物、Helper 安装启动链路与公开 manifest 的验收另行记录，不以本地扫描代替发布交付。

## 2026-11-25–26 1.0.51 selection anchor（本地候选验收）

基于 `scanner-1.0.49` / `ff90891`，工作分支 `test/1.0.51`；没有合并或 cherry-pick 1.0.50。Scanner 1.0.51、Helper 1.3.1、协议 v4。以下为本机真机及本地构建结果，不代表 GitHub CI 或正式发布。

跨版本速度结论、同日对照与历史样本边界见 [速度对比](PERFORMANCE.md)。

- 回归 **75/75**；Scanner、Helper Release 构建均 0 warning / 0 error。
- 实测库存 **990 件**、DPI 96。三档分辨率的全量导出内容及顺序逐项一致，missing=extra=0。
- 受控的最终 200 件矩阵：DXGI 请求 6 轮、GDI 2 轮，**8/8** 扫描与 benchmark correctness 通过，全部与全量基准的前 200 件一致；强制主动锚点另外 1/1 通过、20 次推进均主动建立锚点。

| 客户区 | GDI / DXGI verify 探针 | 全量 | 最新回顶确认补测 |
| --- | --- | --- | --- |
| 1920×1080 | 各 30/30；各 80 次连续推进通过 | DXGI 请求 3 轮、GDI 1 轮均 990/990 | 3/3 初始探针及最终受控矩阵的回顶均通过 |
| 1600×900 | 各 30/30；修正后 DXGI 连续 80/80 | DXGI 990/990 | GDI / DXGI 各 3/3，strict |
| 1280×720 | 各 30/30 | DXGI 990/990 | GDI / DXGI 各 3/3，strict |

这里的“DXGI 请求”不等于整轮一直使用 DXGI：部分运行出现既有的 DXGI→GDI 回退，日志明确保留，性能单独统计。最新回顶确认是在全量矩阵后增加，因此额外补了三档短探针与 200 件回归；没有将早期全量记录冒充为这一后续改动的全量复跑。

固定起点性能对照（每轮先独立回到已验证顶部，再启动计时扫描；对照是 `off` 下保留的 1.0.49 wheel 判定）：

| 实际截图路径 | 对照 / 候选有效样本 | 对照中位数 | 候选中位数 | 差异 |
| --- | --- | --- | --- | --- |
| 全程 DXGI | 2 / 4 | 60.047s | 60.426s | +0.63%，符合 +2% 目标 |
| 中途回退 GDI | 1 / 2 | 60.721s | 65.710s | +8.22%；回退时点不同，仅列实测，不作为同后端提速结论 |

另外两轮 GDI 普通模式为 83.864s、82.218s。强制主动锚点为 63.226s（只验证异常路径，不纳入常规性能目标）。指标以 `evidence-summary.json` / `bench-*.log` 的原始精度为准。

### 正确性与异常路径

- **同属性盘**：真实库存中 609/621 和 832/834 两组盘属性完全相同。通过锚点重新定位到不同格子并拍下详情，确认属于不同物品。保留同属性组计数；只有完整推进链、不同格子和目标切换证据共同成立，才归为 `export_verified_position_duplicates`。实时重复保护使用随截图传入 OCR 的不可变位置；同一格子重复读取即使 OCR 字段不同也拒绝。连续四行、36 张完全同属性盘的实时保护回归通过，首对事务的同属性 benchmark 用例也通过。
- **相邻同属性仍需往返证据（2026-11-26 复核修订）**：已验证位置只证明点击了哪一格，不证明详情面板已刷新到该格。因此相邻两件完全相同时，即使有位置证据，也必须是 `IdenticalNeighborRoundTrip`（邻格往返）才接受，否则仍按 1.0.49 规则停止；不相邻的同属性盘只要位置不同即可保留。运行时重复保护与 benchmark 统计同步修订，回归 75/75 通过；后续最新代码的三轮真机复验见本文首节，相邻实物路径仍仅回归覆盖。
- **回顶**：滑块顶部颜色/位置只完成粗判，第二行选中框在至少两次向上输入后未下移、内容及帧稳定、顶部标记成立才确认。若框下移则继续纠正；此时尚未入队 OCR，也未建立绝对位置。粗恢复最多两轮、总计 240 刻度，第二轮以 300ms 间隔减少吞输入；每次精确确认另限 6 次输入。单屏库存不滚动。
- **观察到底**：`--debug-inventory-count-delta 9` 将 990 人为改报为 999，最终保留 990/990，返回 `partial=True, inventory_count_mismatch_at_observed_bottom`。`wheel_anchor_bottom_confirmed_count=1`；普通全量门禁按预期失败、benchmark 退出码 1，没有豁免或伪装成完整扫描。零位移必须另有轨道末端双帧证据。
- **网页请求**：真实 WebSocket `scan_req`，携带旧 `native-edge-click`，正确记录覆盖为 wheel，使用 profile 默认 verify，流式输出 200 条，`partial=False`，benchmark 退出码 0。验证了 Scanner 的网页请求入口，未替换已安装的冻结 Helper。
- **环境变量回退**：`ZZZ_SCANNER_SELECTION_ANCHOR=off` 覆盖 profile verify，`SelectionAnchorSource=env`，200 件通过，无 `WHEEL_ANCHOR_*` 事件。
- **门禁落实**：缺失/重复推进证据、冲突、strict 回退、shadow 分歧均有退出码回归。相同属性的不同位置只有证据完整才通过，遗漏目标验证、重复格子、跳行或回退均不能借此放行。

### 实测驱动的修订与保留失败

- 旧 NativeEdgeClick 对照在 visited=38 时触发重复保护，只导出 35 件 partial；实际终止路径与最初设计的第一屏 Bottom 推断不同，以日志为准。
- 旧四等分行签名的约 171px 采样间距与实际 175px 行距不一致，会把真实一行位移判为强 NoMove。锚点事务改用真实行距和卡片内部区域，off/回退保留原签名。
- 900p 的分数行距又暴露 1px 栅格误差，增加 3×3 局部像素均值并纳入真实失败夹具回归。没有取消结构冲突保护。锚点路径的零位移也使用同一组行内容证据，避免旧稀疏网格的悬停差异使到底路径丢失末行。
- 检测初值 70 分在合成四分之一行位移时仍可能给出 Unique，校准为 85；真实稳定夹具仍为 100 分。14 种颜色变换、遮挡、邻框、品质条、动画帧和缩放回归通过。
- 1600×900 两组 shadow 对照各只有 15/30 次旧判定成功；另外各 15 次均有稳定锚点一行证据（wouldRescue=15），有效对照无分歧。verify 两组均 30/30。
- 深列表曾耗尽旧回顶输入预算且拖动无效，保留失败记录后引入有界慢速重试。导航失败现在额外保存列表截图。
- 11:29–11:30 的 `baseline-dxgi-2` / `candidate-dxgi-4` 标记为可能受外部输入干扰。用户确认可能操作了鼠标或滚轮；候选前 16 件与基准一致，第 17 件起发生未经程序滚轮触发的视口偏移。保留日志、partial 及截图，不纳入受控性能样本；`*-controlled` 复测均通过。

### 证据与复跑

原始证据在本机 `Experiments/selection-anchor/20261125/`（不入库）；代表性、仅含列表的裁剪图在 `Tests/Fixtures/SelectionAnchor/`。

- 全量：`verify-full-dxgi-1`、`verify-full-gdi`、`verify-full-1600-fixed`、`verify-full-1280`、`final-full-dxgi-1`、`final-full-dxgi-2`。
- 同属性定点复核：`duplicate-inspection/2026-11-25-23-54-13-502-p7b88-602a`；四张 `inventory-*.png` 同时包含选中格和详情。
- 最终矩阵：`final-matrix-results.json`、`evidence-summary.json`、`bench-*.log`；所有失败样本仍在各自目录。
- 到底异常：`debug-bottom-plus9-fixed/2026-11-26-10-28-50-016-p1c30-aec7`。
- 网页入口：`web-entry/2026-11-26-11-19-10-725-p305c-da0d`、`web-scan-result.json`、`web-stream-items.json`。
- 最新回顶：`top-anchor-initial`、`top-final-{1600,1280}-{gdi,dxgi}`。

```powershell
dotnet run --project Tests/ZZZ-Scanner.Next.RegressionTests.csproj -c Release -p:NuGetAudit=false
dotnet build ZZZ-Scanner.Next.csproj -c Release --no-restore -p:NuGetAudit=false
dotnet build Launcher/ZZZ-Scanner.Helper.csproj -c Release --no-restore -p:NuGetAudit=false
dotnet bin/Release/net8.0-windows/ZZZ-Scanner.Next.dll --wheel-anchor-probe --runs 30 --selection-anchor verify --capture-mode dxgi
dotnet bin/Release/net8.0-windows/ZZZ-Scanner.Next.dll --scan-once --max-items 0 --include-non15 --fast-mode --capture-mode dxgi
```

现场 HDR、云绝区零、非 96 DPI、1440p/4K 未专项验收。未触发发布流水线、未上传安装包、未更新生产 manifest。测试结束已恢复 1920×1080，关闭仅本次使用的 WebSocket 测试服务。


## 2026-08-01 1.0.49 NativeEdgeClick

实现门禁：

```powershell
dotnet run --project Tests\ZZZ-Scanner.Next.RegressionTests.csproj -c Release -p:NuGetAudit=false
dotnet build ZZZ-Scanner.Next.csproj -c Release -p:NuGetAudit=false
ZZZ-Scanner.Next.exe --edge-scroll-probe --runs 30 --capture-mode gdi
ZZZ-Scanner.Next.exe --edge-scroll-probe --runs 30 --capture-mode dxgi
```

- 自动测试覆盖稳定变化直接提交、稳定未变化进入行哈希、相同/不同详情哈希、ROI 外像素不影响哈希、列顺序稳定，以及缓冲截图提交和丢弃的所有权。筛选跳过品质只写格子结构 token，不进入详情捕获或 OCR 队列。
- 两个内置 16:9 profile 在 1.0.49 默认使用 `NativeEdgeClick`；`WheelVerified` 至少保留一个正式版本并可通过 CLI 显式回退，扫描中禁止混用。
- 真机门禁要求每个分辨率和截图后端 30/30 稳定变化或正确到底、无 `ROW_SCROLL_TICK`、无 `EDGE_CLICK_STOP`、无提前计数。当前机器只能验证实际打开的游戏分辨率，其余分辨率需在对应窗口尺寸复测。
- 完整扫描还需覆盖 S/A 分界：底行点击把 A 级物件带到新视觉第 3 行时，必须先记录 `EDGE_CLICK_SELECTION_ARMED`，随后按筛选跳过，不能因高亮品质误判进入详情捕获。

本机实测（`1920x1080`、库存 OCR `806`）：

- Release 回归 `66/66` 通过；Release 构建 `0 warning / 0 error`。
- GDI 探针目录：`bin/Release/net8.0-windows/Scans/2026-08-01-01-16-24-962-pbaf4-9d61`，首次底行点击重复 `30/30` 稳定变化，`ROW_SCROLL_TICK=0`、失败 `0`。
- DXGI 探针目录：`bin/Release/net8.0-windows/Scans/2026-08-01-01-17-55-985-pa5a4-2119`，首次底行点击重复 `30/30` 稳定变化，使用 `dxgi-raw` 且无 GDI fallback，`ROW_SCROLL_TICK=0`、失败 `0`。
- DXGI 完整扫描目录：`bin/Release/net8.0-windows/Scans/2026-08-01-01-47-20-384-p5784-6011`，`806/806` 访问，S 级 `766/766` 入队、完成并导出，A 级筛选跳过 `40`，逻辑行 `90/90`，缺失、重复、失败、partial、`EDGE_CLICK_STOP` 和 `ROW_SCROLL_TICK` 均为 `0`；86 次原生推进均记录列表稳定变化和选择态重置。

本机实测（`1280x720`、DPI 96、库存 OCR `806`）：

- GDI 探针目录：`bin/Release/net8.0-windows/Scans/2026-08-01-02-09-31-811-p834-9b57`，首次底行点击重复 `30/30` 稳定变化，失败、`ROW_SCROLL_TICK` 和 `EDGE_CLICK_STOP` 均为 `0`。
- DXGI 探针目录：`bin/Release/net8.0-windows/Scans/2026-08-01-02-11-03-537-p7364-e9cf`，首次底行点击重复 `30/30` 稳定变化，使用 `dxgi-raw` 且无 GDI fallback，失败、`ROW_SCROLL_TICK` 和 `EDGE_CLICK_STOP` 均为 `0`。
- DXGI 完整扫描目录：`bin/Release/net8.0-windows/Scans/2026-08-01-02-12-33-880-p4ae4-b41c`，访问 `806/806`，S 级 `766/766` 入队、完成并导出，A 级筛选跳过 `40`；最后逻辑行 `90` 位于视觉第 4 行且 5 格全部访问，逻辑行 `90/90`。缺失、重复、失败、partial、`EDGE_CLICK_STOP` 和 `ROW_SCROLL_TICK` 均为 `0`，correctness gate 通过；OCR 队列饱和只记录为性能 risk，不影响结果一致性。
- 1.0.49 的默认切换以 `1280x720` 与 `1920x1080` 的双后端 30 次探针及各一轮 806 件完整扫描为发布证据。`1600x900` 与 1800+ 件账号仍列为后续扩展验证项，不影响 `wheel` 显式回退可用性。

## 2026-07-30 1.0.48 UAC 提权回归修复

- 原生回归 63 项全部通过；新增断言确认权限异常经过 `ScanSessionDiagnosticException` 后仍保留 `elevation_required`，错误动作包含 `restart_elevated` 且不包含 `retry_scan`。
- Scanner 与 Helper Release 构建均为 0 warning / 0 error；Scanner 编译产物 `FileVersion=1.0.48.0`，Helper 保持 `FileVersion=1.3.1.0`。
- 本轮未修改 Helper、协议、扫描、OCR 或导出行为；真实 UAC 对话框需在游戏进程以管理员权限运行的交互环境中最终确认。

## 2026-07-30 1.0.47 安全单行与高速扫描候选

已执行：

```powershell
dotnet run --project Tests\ZZZ-Scanner.Next.RegressionTests.csproj -c Release -p:NuGetAudit=false
dotnet build ZZZ-Scanner.Next.csproj -c Release -p:NuGetAudit=false
dotnet publish ZZZ-Scanner.Next.csproj -c Release -r win-x64 --self-contained false
```

结果：

- 原生回归 63 项全部通过；覆盖问题账号证据回放、0/1/2 行合成图、动画歧义后无输入稳定、严格单行事务、强两行阻断、滚动条精确一行对弱结构冲突的覆盖、目标选中双帧、详情变化锁存、邻格往返、失败终态、Benchmark 退出码和 OCR 排空门禁。
- 问题证据 `moved=15 / noMove=8 / oneRow=40 / twoRows=60` 稳定判为 `NoMove`；旧自有账号证据 `77 / 75 / 69 / 61` 判为 `Ambiguous`，均不会提交一行位移。
- 最终本地候选为 iter29，Helper 1.3.1 与协议 v4 未修改。已知 `18:43` 与 `19:02` 坏日志均被拒绝并返回退出码 1，正确日志返回 0。
- Benchmark 新增非单行完成、未验证重复、目标验证、变量 ROI 和 OCR drain correctness 门禁；任何 correctness 失败返回 1，无效输入返回 2。
- 当前开发机缺少不低于 14.44.35211 的展开式 VC143 Redist layout，因此正式双 ZIP、manifest、大小和哈希由 Windows Release workflow 生成，本地未使用旧 VC runtime 冒充正式资产。
- 默认 raw 的三次 120 件扫描耗时 `46.262s`、`45.860s`、`45.845s`；最终滚动证据修正后的正常起点复验为 `46.101s / 2.603件每秒`、`46.729s / 2.568件每秒`，浏览器端到端为 `46.828s / 2.563件每秒`。
- 三份 120 件导出逐字节一致，SHA-256 为 `5d7f97614b8785ae5733f2785d36271a3eeb2fb09294000aa4d123bd04908102`；所有滚动均为单输入、单行推进，重复、未验证、回退和 OCR 错误均为 0。
- 当前库存验收遍历 770 件、86/86 个逻辑行；导出 755 件 S 级，15 件 A 级按过滤配置跳过。缺行、重复、未验证、非单行滚动、回退、错误文件和 OCR drain 残留均为 0，吞吐 `2.630件每秒`。
- 正式 FDD、自包含 ZIP、manifest、大小和 SHA 必须由两次 Windows Release workflow 生成并记录；本地 iter 候选不得作为正式发布资产。

## 2026-07-22 1.0.43 / Helper 1.3.1 正式发布归档

已执行：

```powershell
dotnet run --project Tests\ZZZ-Scanner.Next.RegressionTests.csproj -c Release -p:NuGetAudit=false
dotnet build ZZZ-Scanner.Next.csproj -c Release -p:NuGetAudit=false
dotnet build Launcher\ZZZ-Scanner.Helper.csproj -c Release -p:NuGetAudit=false
```

结果：

- 原生回归 49 项全部通过；Scanner 与 Helper Release 构建均为 0 warning / 0 error。
- Scanner 正式源码提交为 `38f38a228f03d060644ea7ba4287e71c7857705f`；Helper 1.3.1 冻结源码提交为 `7f88ad9c0e8fbcf4baf0f9f39d51af4fa85b13f1`。最终 Windows 发布流水线 `29861463758` 和 `29861470116` 均在 Scanner 正式提交上成功完成。
- FDD ZIP 为 `21804074` 字节、SHA-256 `a8ad3c7f914e843b2763de92c40ba981e6e29431ca6c483ad7177ab9d93b5633`；自包含 ZIP 为 `84822882` 字节、SHA-256 `03270b1e14c55980a37ee9ad2aad0f4b84a65f0ec5c59e22706c8be3ae18c531`；Helper 为 `8267264` 字节、SHA-256 `01f1b5abbe30ecae7668d6339f82eebe8d1c6f91a6dbbbaa8bba5582948ddd0d`。
- 扫描器仓库的 `scanner-1.0.43` 和 `helper-1.3.1` Release 使用既有正式资产逐字节镜像，没有重新构建或替换二进制。Calculator 中原有兼容 Release 继续保留。
- 整理前只读检查确认线上 Scanner/Helper manifest 均返回 HTTP 200，版本分别为 1.0.43 和 1.3.1；本机健康接口报告 Helper 1.3.1、协议 v4、Scanner 1.0.43。未执行服务器部署或本机运行时更新。

## 2026-07-21 1.0.42 可变副词条、流式恢复与 Helper 1.3.1

已执行：

```powershell
dotnet run --project Tests\ZZZ-Scanner.Next.RegressionTests.csproj -c Release
.\scripts\publish-slim.ps1 -Version 1.0.42
cd E:\yan1\zzz\zzz_calculator
npm test
npm --prefix webapp run build
cd webapp
npx playwright test e2e/scanner-browser-feedback.e2e.ts --project=desktop-1366
npx playwright test e2e/helper-upgrade.e2e.ts --project=desktop-1366
```

结果：

- 原生回归 45 项全部通过，覆盖 4/6/8/10/12 ROI 边界、半对缺失、中间断层、变量副词条清洗、短布局至少三帧稳定、12/12 ROI 单帧路径、截图协调与原子降级、Helper 8 MiB 边界、9999 条紧凑旧格式容量、消息泵/进程终态去重和协议 v4。
- Calculator 全量 `npm test` 通过，包括仓库导入、S 级范围同步删除、Helper/Scanner Bridge、后端 API、遥测、优化器与 Webapp 31 个测试文件 330 项；其中自动测试构造了前 549 件成功、最后一件失败，确认 549 件自动安全导入且重复终态不重复写入。生产 Webapp 构建通过，浏览器 Scanner 反馈 E2E 5 项、Helper 旧版升级 E2E 2 项全部通过。
- 第一轮关闭非 15 级停止的实机完整扫描发现后半段 30 件被瞬时 `4/12` ROI 帧误判为 0 副词条，核心 OCR 均为动画残影 `1`。根因是自适应模式将短布局稳定帧降为 1；最终候选将短布局独立限制为至少连续 3 帧，完整 12/12 ROI 仍保持单帧路径。
- 最终候选在当前本地游戏窗口完成 740 件全扫描：流式结果、`itemCount` 和 `completed` 均为 740，`failed=0`、`partial=false`。第 467 件 `云岿如我 S 12/15` 正常识别并继续；实机共识别 212 件三词条和 528 件四词条 S 盘。账号中没有 0-2 词条样本，因此这些数量只由自动测试覆盖。
- 开启非 15 级停止后，在第 467 件触发 `non_level_15_stop`；只发送并写入前 466 件，触发盘未进入结果。终态为 `scan_complete`、`partial=true`，`export.partial.json` 为 466 件并生成一份 `.non15.txt`。
- 约 30 件与 200 件主动停止均收到 `scan_stop_ack`，分别在 70ms 和 64ms 后返回唯一 `scan_cancelled` 终态；流式缓冲和 `export.partial.json` 分别严格为 30 与 200 件。一次遍历重复保护在 242 件安全结束并保留 242 件部分结果，未卡在扫描中或停止中。
- 扫描到 30 件后强制结束 Scanner PID，Helper 在 53ms 返回唯一 `scanner_transport_failed`；消息泵终态先赢得原子门禁，未追加 `scanner_process_exited` 或 `scan_stop_timeout`，此前 30 个 `scan_item` 已全部发送。
- 三次同口径 30 件扫描阶段为 `9.267s / 8.897s / 9.391s`，中位数 `9.267s`，相对 1.0.41 基线 `9.663s` 快约 4.1%。从第 467 件附近回顶的首次冷状态另有约 6 秒回顶成本，不计入相同起点的性能样本。
- 自 05:00 起没有新增相关 Application Error、.NET Runtime 或 Windows Error Reporting 事件，没有新 CrashDump，扫描日志未出现 `0xC0000005`、AccessViolation、未处理异常或 `scan_stop_timeout`。
- 本机健康接口最终报告 Helper `1.3.1`、协议 v4、Scanner `1.0.42`；安装 Scanner DLL SHA-256 `191785788de20efd75603986857d80699a5caf1c9c4cbb31cc7eb45d39126372` 与 manifest 一致，安装 Helper SHA-256 `b2ae9e201f33fd1710dcb9c8b9854037bc569ad679fef5f81b194cb7cb46cfc1` 与本地 Helper manifest 一致。
- 最终 FDD ZIP 为 `21830766` 字节、SHA-256 `c6bd84a7f5c0dfbaa11a41f217205c3f829310bfbd192f58f2b39f5afe69fb3a`；自包含 ZIP 为 `84880671` 字节、SHA-256 `92187d9e94a6229bc6e220062be076ff9c1d52d2c7efb91768341e8270eed3b0`。本机仍使用 `system32-fallback` VC runtime，仅适合本地验证，正式 Release 必须用 `-RequireVCRedistLayout` 重建。
- Windows Computer Use 内核仍以 `failed to write kernel assets` 初始化失败，因此没有执行人工按 Esc 离开仓库的 UI 输入阻断项；Scanner 自身输入守卫自动回归已通过。未推送 GitHub、未创建 Release、未更新服务器或线上 manifest。

## 2026-07-21 1.0.41 DXGI 协调、列表置顶与 Helper 终态

已执行：

```powershell
dotnet run --project Tests\ZZZ-Scanner.Next.RegressionTests.csproj -c Release --no-restore -p:NuGetAudit=false
.\scripts\publish-slim.ps1 -Version 1.0.41
cd E:\yan1\zzz\zzz_calculator\webapp
npm run test -- src/runtime/scanner-bridge.test.ts src/runtime/scanner-errors.test.ts
```

结果：

- 原生回归 41 项全部通过，覆盖截图串行化、捕获源切换/释放等待、原子 DXGI 到 GDI 降级、滚动条顶部探针、输入守卫静态区域隔离、强确认状态、Scanner 进程退出/WebSocket 异常/正常关闭、终态去重和取消后的进度转发。网页 Scanner Bridge 与错误目录定向测试 16 项全部通过，`scanner_process_exited` 会清除停止计时器，不再追加 `scan_stop_timeout`，`warehouse_context_lost` 使用中性提示语。
- 当前副屏本地游戏、`1920x1080`、DPI 120、DXGI、高速模式和 30 件上限下，1.0.40 三次成功扫描耗时为 `25.957s / 26.431s / 26.214s`，中位数 `26.214s`；修复版为 `10.031s / 10.596s / 10.486s`，中位数 `10.486s`，下降约 `60.0%`，满足“不得变慢超过 5%”门禁。两组三次成功样本均为 30 件、失败 0。
- 1.0.40 另一次对照扫描在第 2 件复现 `0xC0000005`。Windows Application 事件堆栈为 `MonitorBackpackAsync -> GameWindow.Capture -> DxgiDesktopCaptureSource.CaptureFromDesktop`，与并发访问 DXGI 的根因一致；修复版的三次 30 件扫描、停止测试和故障注入没有新增 AccessViolation 或 CrashDump。
- 修复版已在顶部时初始探针直接确认，置顶耗时 `2-4ms` 且滚轮为 0；列表略有偏移时只执行 4 个刻度并在约 `232ms` 确认顶部，不再出现 180 次重复滚动。置顶阶段停止在 `221ms` 返回 `scan_cancelled`，首件后停止在 `53ms` 返回 `scan_cancelled`。
- 主动结束 Scanner 进程后，Helper 在 `365ms` 返回 `scanner_process_exited` 和退出码，网页不会进入 15 秒停止超时。正常会话、主动停止和强制退出都只收到一个终态。
- 最终安装包的三次 30 件扫描为 `14.124s / 9.589s / 9.663s`，中位数 `9.663s`，比同机修改前 `10.486s` 快约 `7.8%`；三轮均为 30 件、失败 0，日志中的 `WAREHOUSE_CONTEXT_MONITOR` 为 0。
- 最终安装包的默认完整扫描目录 `2026-07-21-04-17-16-112-p3f38-459e` 成功通过此前误报的第 443 件，在第 467 件识别到非 15 级 `S 12/15` 后按规则停止；耗时 `122.8s`，导出 466 件、访问 468 件、失败 0，未出现 `warehouse_context_lost`，后台监控、快速失败和强确认事件均为 0。
- 本地 FDD ZIP 为 `21828718` 字节、SHA-256 `717d670e248dabebcc33d8552b361e761ed440db6b84f73eb5e0f17b52092880`；Scanner DLL SHA-256 `c54820e0cc012cea3f3639931769f8042bd29b97f4df354a7dc67b06bf5a8114`。Helper 保持 `8168448` 字节、SHA-256 `364d6b8cfa5a07c7f79270aded3da52e268f83d669f9b46b078ca9f0267ee8c6`。本机发布使用 `system32-fallback` VC runtime，仅用于本地测试，正式发布仍必须使用 `-RequireVCRedistLayout`。
- 当前 Windows 应用控制通道连续两次初始化失败，因此没有执行真实按 Esc 离开仓库的输入阻断实测；自动测试已覆盖连续强确认失败状态，但该项仍保留为本地发布前实机门禁，不以未验证状态标记通过。
- Scanner 1.0.41、Helper 1.3.0 和本地 manifest 只安装/更新到当前开发机；未推送 GitHub、未创建 Release、未修改服务器或线上 manifest。

## 2026-07-20 1.0.41 仓库语义与灰度结构预检

已执行：

```powershell
dotnet run --project Tests\ZZZ-Scanner.Next.RegressionTests.csproj -c Release --no-restore
dotnet build ZZZ-Scanner.Next.csproj -c Release --no-restore
```

结果：

- 原生回归 32 项全部通过；新增标题完全匹配/单字符容错/低置信度拒绝、数字不作为页面身份、数量范围校验、黑帧健康度、任意重着色、灰度结构和上下文签名测试。
- 新门禁只接受 `标题语义通过 &&（网格结构通过 || 布局结构通过）` 的连续两帧，不再读取拆解按钮或前三格品质颜色；数量必须在最多三个独立帧中出现两次一致结果后才安装输入守卫。
- 使用本次用户截图在仓库客户区做只读离线验证，捕获健康度得分 100、网格结构得分 100、布局得分 87；验证过程未把完整截图、UID 或 OCR 文本加入仓库。
- 计算器服务端遥测测试与网页 `scan-telemetry/scanner-errors` 11 项定向测试通过，新增字段仍限制为布尔值和 0-100 分数，实际仓库数量及 OCR 文本不会上传。
- 当前未运行真实游戏，因此扫描中退出页面、4K/200% 的 30 次实机预检和完整仓库一致性仍属于发布前人工验收，不能用离线分数替代。

## 2026-07-20 1.0.40 显示色彩兼容与 Windows 正式包

已执行：

```powershell
dotnet run --project Tests\ZZZ-Scanner.Next.RegressionTests.csproj -c Release -p:NuGetAudit=false
dotnet build ZZZ-Scanner.Next.csproj -c Release -p:NuGetAudit=false
gh workflow run windows-release.yml --ref codex/scanner-color-compat-1.0.40 `
  -f version=1.0.40 `
  -f model_url=https://github.com/ZztIsolation/ZZZ-Scanner.Next/releases/download/ocr-model-ppocrv5/PP-OCRv5_mobile_rec_infer.onnx `
  -f model_sha256=70ca955eba4729651da42e7cbcc69aaf41a601939ee5ffaa7a90efdfcd13db6d
```

结果：

- 原生回归 27 项全部通过。色彩矩阵覆盖 HDR 高光裁切、蓝光降低 15%/25%、红色增益 10%、饱和度 0.8/1.25、Gamma 0.85/1.15、对比度 0.9/1.1、亮度偏移 +/-8 及两种组合；真实隐私裁剪中的预检锚点、首行 S 级品质和详情属性行保持一致。
- 负向门禁覆盖黑白、反色、品质候选歧义和不足两信号/不足两稳定帧。预检失败在任何点击或滚动前返回 `visual_preflight_failed`。
- 坐标回归覆盖 `1280x720`、`1600x900`、`1920x1080`、`3840x2160` 与 96/120/144/192 DPI，确认客户区坐标不重复应用 DPI 缩放。相对属性行探针的本机额外开销中位数为 `0.51%`，低于 5% 门禁。
- Windows Actions run `29741156206` 在提交 `2d7917a989d37ab2e3bac4185854e167c9330bc9` 上成功，使用 `vc-redist-layout` 和固定 OCR 模型 SHA-256 `70ca955eba4729651da42e7cbcc69aaf41a601939ee5ffaa7a90efdfcd13db6d`。
- FDD 包为 `21775584` 字节，SHA-256 `d6bd86ebc37c457c3fd8c2cb263c4db0f63cdbecd468bf500904e10fba273f89`；self-contained x64 包为 `84794392` 字节，SHA-256 `efb8317ece48bc38b18a101e1fa9d3e9f961e5166fc20cf470aade124cbc4288`。
- 解压复验 FDD 33 个清单文件、自包含 281 个清单文件：缺失 0、SHA 不符 0、PDB/日志/扫描输出 0；两包 `FileVersion=1.0.40.0`、`ProductVersion=1.0.40+2d7917a989d37ab2e3bac4185854e167c9330bc9`。
- Helper 协议与公开版本保持 `1.2.1`；CI 的同版本 Helper 重建没有替换现有 Helper release 或 Calculator Helper manifest。
- 当前开发机实际输出为 `1920x1080`，且没有运行中的游戏窗口，因此没有执行 4K 200% 下 SDR/HDR/Auto HDR/夜间模式/显卡滤镜的 30/120 件实扫，也没有执行 SDR 与 4K HDR 默认有效全量逐字段一致性。按发布门禁，在这些人工验收完成前不得公开 GitHub Release、镜像或 manifest。

## 2026-07-14 1.0.37 Windows 双包、OCR 等价与自诊断发布

已执行：

```powershell
dotnet run --project Tests\ZZZ-Scanner.Next.RegressionTests.csproj -c Release -p:NuGetAudit=false
.\scripts\publish-slim.ps1 -Version 1.0.37
.\dist\publish-scanner-1.0.37-fdd\ZZZ-Scanner.Next.exe --scan-benchmark <existing-466-item-scan>
.\dist\publish-scanner-1.0.37-self-contained\ZZZ-Scanner.Next.exe --scan-benchmark <existing-466-item-scan>
```

结果：

- 12 项自动回归全部通过。除既有安全、manifest v1、路径、runtime 完整性、WebSocket、Fast Mode、profile 和版本测试外，新增 schema v2 双包选择、OpenCV 冻结张量基准和真实 ROI OCR 输出等价门禁。
- 托管 `Bitmap.LockBits` 预处理使用与 OpenCV 4.11 x64 优化路径相同的 11-bit 定点双线性系数和阶段舍入；固定张量最大误差不超过 `1e-5`。
- 6 个真实 ROI 覆盖名称、等级、主词条、主词条值、副词条和副词条值；新旧识别文本完全一致，置信度最大差约 `0.000285`，低于 `0.005` 门禁。
- 发布脚本成功生成 FDD `21785638` 字节（SHA-256 `6ead4f1401ea057c706b4ec94ab41d66499240f95c8d6a9051fe71027d9e5404`）、self-contained `84835543` 字节（SHA-256 `bdef1a3d3d0ecf9917b2618fb46cd04cea6443dbd8b399d9793c6f375a993129`）和 NativeAOT Helper `7823872` 字节（SHA-256 `8735147fb1d3061ad410ba162cebf841be815834699faa341aae342e422f2186`），均低于 25/90/10 MiB 门禁；连续两次完整发布的 ZIP SHA 完全一致。
- 发布包无 OpenCvSharp、PDB 和扫描输出，两个包的 PP-OCRv5 模型 SHA-256 一致。PE 导入表闭包检查扫描 FDD 23 个、自包含 271 个 PE 文件，所有非系统依赖均为 app-local；Helper 也使用同一门禁。
- 本机没有 Visual Studio VC Redist 布局，因此本地验证包明确记录 `system32-fallback` 和 VC 文件版本/SHA；正式 Windows workflow 使用 `-RequireVCRedistLayout`，缺少受控 VC143 布局会阻止发布。
- FDD 与自包含程序都成功回放同一份 466 件扫描：`export_items=466`、重复导出 0、`error_files=0`、`slot_safety_pass=true`、`profile_route=exact:7`、`overlap_hard_stop_count=0`。样本按既有规则在首个非 15 级盘停止，因此 `full_scan_complete=false` 是预期结果。
- 三个可执行文件的 Authenticode 状态均为 `NotSigned`，符合本期不签名的已知边界。
- 本轮未执行全套干净虚拟机矩阵和新的 30/120 件游戏实扫；这两项仍是正式公开发布前的人工验收门禁，不能由当前开发机的自动测试替代。

## 2026-07-14 fixing 分支安全与一致性回归

已执行：

```powershell
dotnet build ZZZ-Scanner.Next.csproj -c Release -p:NuGetAudit=false
dotnet build Launcher\ZZZ-Scanner.Helper.csproj -c Release -p:NuGetAudit=false
dotnet run --project Tests\ZZZ-Scanner.Next.RegressionTests.csproj -c Release -p:NuGetAudit=false
$env:ZZZ_SCANNER_TEST_PACKAGE = Join-Path $env:LOCALAPPDATA 'ZZZScannerNext\packages\scanner-1.0.36.zip'
$env:ZZZ_SCANNER_TEST_RUNTIME = Join-Path $env:LOCALAPPDATA 'ZZZScannerNext\runtime\1.0.36'
dotnet run --project Tests\ZZZ-Scanner.Next.RegressionTests.csproj -c Release -p:NuGetAudit=false
$env:VSCMD_SKIP_SENDTELEMETRY = '1'
dotnet publish Launcher\ZZZ-Scanner.Helper.csproj -c Release -r win-x64 --self-contained true -p:NuGetAudit=false -o artifacts\verify-helper-aot
.\scripts\publish-slim.ps1 -Version 9.8.7 -OutputRoot artifacts\publish-script-verification
dotnet run --project ZZZ-Scanner.Next.csproj -c Release --no-build -- --scan-benchmark "C:\Users\ZZT\AppData\Local\ZZZScannerNext\runtime\1.0.36\Scans\2026-07-09-18-19-25-040-p35e8-08b6"
```

结果：

- 主程序和 Helper Release build 均通过，0 warning / 0 error。
- 9 项可移植自动回归全部通过：HTTPS/loopback 下载限制、manifest 校验、runtime 路径包含、安装文件完整性、浏览器 Origin、实际 WebSocket Origin/token 握手、Fast Mode 默认值、profile 严格匹配、程序集版本。
- 设置可选的 package/runtime 环境变量后，第 10 项测试会逐文件校验本机现有 1.0.36 runtime；当前缓存 ZIP 与安装目录通过完整性检查，包括允许保留 `Scans` 输出目录。
- NativeAOT Helper 发布通过，验证新增校验代码和 source-generated JSON 在裁剪/AOT 下可用。
- 隔离发布生成 `ZZZ-Scanner.Next-win-x64-9.8.7.zip`，EXE `FileVersion=9.8.7.0`、`ProductVersion=9.8.7+<commit>`，证明脚本版本参数已进入程序集；非法版本 `..\evil` 在执行发布或目录清理前被拒绝。
- 既有 1.0.36 默认有效全量样本 benchmark 回放成功：`export_items=466`、重复导出 0、错误文件 0、`IncompleteRoi=0`、`slot_safety_pass=true`、`profile_route=exact:7`、`overlap_hard_stop_count=0`。该样本在第 467 个非 15 级驱动盘处停止，因此 `full_scan_complete=false` 和后续未扫行属于原有网页导入规则。
- 本轮未执行游戏实扫；扫描遍历、OCR 模型、清洗和导出算法未修改，仍需在正式发版前沿用 30/120/默认有效全量实机验收。

## 2026-07-09 1.0.36 槽位安全热修

已执行：

```powershell
dotnet build ZZZ-Scanner.Next.csproj -c Release -p:NuGetAudit=false
dotnet run --project ZZZ-Scanner.Next.csproj -c Release -- --scan-benchmark "C:\Users\ZZT\AppData\Local\ZZZScannerNext\runtime\1.0.34\Scans\2026-07-02-18-34-09-134-pf38-77d5"
dotnet run --project ZZZ-Scanner.Next.csproj -c Release -- --scan-benchmark ".\publish 1.0.32\Scans\2026-07-01-23-07-28-119-p8018-0736"
dotnet publish ZZZ-Scanner.Next.csproj -c Release -r win-x64 --self-contained false -p:NuGetAudit=false -o "publish 1.0.36"
.\scripts\publish-slim.ps1 -Version 1.0.36
.\publish 1.0.36\ZZZ-Scanner.Next.exe --scan-benchmark "C:\Users\ZZT\AppData\Local\ZZZScannerNext\runtime\1.0.34\Scans\2026-07-02-18-34-09-134-pf38-77d5"
.\publish 1.0.36\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.32\Scans\2026-07-01-23-07-28-119-p8018-0736"
.\publish 1.0.36\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.36\Scans\2026-07-09-16-07-11-507-p2784-e284"
Get-FileHash -Algorithm SHA256 ".\Data\ocr_fast_templates.json"
Get-FileHash -Algorithm SHA256 ".\dist\ZZZ-Scanner.Next-win-x64-1.0.36-web.zip"
```

结果：

- Release build 通过，0 warning / 0 error。
- 旧坏样本 `runtime\1.0.34\Scans\2026-07-02-18-34-09-134-pf38-77d5` 被新 benchmark 正确判定为 `slot_safety_pass=false`，`slot_mainstat_violation_count=18`、`slot_fixed_value_violation_count=19`。
- 干净对照样本 `publish 1.0.32\Scans\2026-07-01-23-07-28-119-p8018-0736` 为 `slot_safety_pass=true`，三类槽位违规计数均为 0。
- 本地 120 件实扫 `publish 1.0.36\Scans\2026-07-09-16-07-11-507-p2784-e284` 验收通过：`Completed=120`、`Failed=0`、重复导出 0、`IncompleteRoi=0`、`slot_safety_pass=true`、`profile_route=exact:7`。
- 发布目录与 zip 内置模板均确认 `name` assist policy 数量为 0；模板 SHA-256 `814e28114378756e7c541c0efe6cfa2469e1e723d0498ba8e73edea58266a076`。
- 已生成 `publish 1.0.36` 和网页分发包 `dist\ZZZ-Scanner.Next-win-x64-1.0.36-web.zip`；zip 不包含 `Scans`，大小 `47231570` 字节，SHA-256 `d885c0aef6da61cfcbf994ad2b4e712a31efe8bd87631260fe4f87ea8711c63d`。

## 2026-07-02 1.0.34 本地三挡 + 云绝区零大窗口/普通窗口/全屏 v6 模板内置

已执行：

```powershell
Copy-Item ".\tmp-fast-cloud-1592x896-current-v6-20260702-1550\ocr_fast_templates.local-1280-1600-1920-plus-cloud-1592x896.v6.json" ".\Data\ocr_fast_templates.json"
Get-FileHash -Algorithm SHA256 ".\Data\ocr_fast_templates.json"
dotnet build -c Release -p:NuGetAudit=false
dotnet publish -c Release -r win-x64 --self-contained false -p:NuGetAudit=false -o "publish 1.0.34"
.\scripts\publish-slim.ps1 -Version 1.0.34
.\publish 1.0.33\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.33\Scans\2026-07-02-15-41-16-411-p3044-8561"
.\publish 1.0.33\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.33\Scans\2026-07-02-15-49-26-567-p6f70-eaa3"
.\publish 1.0.33\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.33\Scans\2026-07-02-15-50-20-722-p40a8-f36c"
.\publish 1.0.33\ZZZ-Scanner.Next.exe --ocr-fast-calibrate-visual-profiles ".\tmp-fast-cloud-1592x896-current-v6-20260702-1550" --output ".\tmp-fast-cloud-1592x896-current-v6-20260702-1550\ocr_fast_templates.cloud-1592x896-current.v6.json" --feature v6
.\publish 1.0.33\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.33\Scans\2026-07-02-15-55-50-424-p64ec-f3d4"
.\publish 1.0.33\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.33\Scans\2026-07-02-16-00-24-632-p2bac-9906"
.\publish 1.0.34\ZZZ-Scanner.Next.exe --scan-once --process "Zenless Zone Zero Cloud" --profile "ZZZ背包驱动盘-16比9-fast" --capture-mode dxgi --max-items 0 --fast-mode --profile-routing strict --visual-profile-client cloud --visual-profile-quality current --overlap-conflict-mode recover
.\publish 1.0.34\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.34\Scans\2026-07-02-16-12-06-487-p4320-ff38"
.\publish 1.0.34\ZZZ-Scanner.Next.exe --ocr-fast-eval ".\Data\ocr_fast_templates.json" ".\tmp-fast-cloud-1592x896-current-v6-20260702-1550"
.\publish 1.0.34\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.34\Scans\2026-07-02-16-38-11-646-p4f84-835f"
.\publish 1.0.34\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.34\Scans\2026-07-02-16-39-37-937-p5428-181e"
.\publish 1.0.34\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.34\Scans\2026-07-02-16-40-24-782-p749c-214e"
.\publish 1.0.34\ZZZ-Scanner.Next.exe --ocr-fast-calibrate-visual-profiles ".\tmp-fast-cloud-1440x808-current-v6-20260702-1641" --output ".\tmp-fast-cloud-1440x808-current-v6-20260702-1641\ocr_fast_templates.cloud-1440x808-current.v6.json" --feature v6
.\publish 1.0.34\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.34\Scans\2026-07-02-16-44-59-913-p738-b64c"
.\publish 1.0.34\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.34\Scans\2026-07-02-16-48-24-860-p2d00-835f"
.\publish 1.0.34\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.34\Scans\2026-07-02-16-52-23-420-p5a6c-f391"
.\publish 1.0.34\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.34\Scans\2026-07-02-16-57-32-843-p3224-e657"
.\publish 1.0.34\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.34\Scans\2026-07-02-17-09-15-183-p858-caab"
.\publish 1.0.34\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.34\Scans\2026-07-02-17-10-07-407-p451c-6d71"
.\publish 1.0.34\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.34\Scans\2026-07-02-17-11-02-634-p2e88-933f"
.\publish 1.0.34\ZZZ-Scanner.Next.exe --ocr-fast-calibrate-visual-profiles ".\tmp-fast-cloud-1920x1080-current-v6-20260702-1712" --output ".\tmp-fast-cloud-1920x1080-current-v6-20260702-1712\ocr_fast_templates.cloud-1920x1080-current.v6.json" --feature v6
.\publish 1.0.34\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.34\Scans\2026-07-02-17-15-45-213-pd14-db93"
.\publish 1.0.34\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.34\Scans\2026-07-02-17-21-34-514-p6c68-5211"
.\publish 1.0.34\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.34\Scans\2026-07-02-17-22-33-432-pb00-a556"
```

结果：

- 正式模板文件已复制到 `Data\ocr_fast_templates.json`。模板 `Version=6`、`Feature=canonical-ahash-dhash-vhash-edge-16x16-v6`、`templates=8275`、`FieldPolicies=7`、`ProfileFieldPolicies=42`、`FamilyFieldPolicies=14`。正式模板已清空训练用 `SourceImage` 本机路径，SHA-256 `481a7d08e02c514bce3188f6cf04a6126404417e3c1788ed940df8f6ad12c26a`。
- 云绝区零大窗口实际客户区检测为 `1592x896`，DPI 96，profile 为 `cloud-1592x896-current`；不是本地 `1600x900` 模板的复用。
- 云大窗口 clean shadow 三轮：`2026-07-02-15-41-16-411-p3044-8561`、`2026-07-02-15-49-26-567-p6f70-eaa3`、`2026-07-02-15-50-20-722-p40a8-f36c`。三轮均 `Completed=120`、`Failed=0`、`export_duplicate_items=0`、`IncompleteRoi=0`、`overlap_hard_stop_count=0`、`row_scroll_overshot_count=0`，每轮 `ocr_shadow.csv` 为 1440 条 ROI 样本加表头。
- 云大窗口 v6 校准：`fast_eval.false_accepts=0`。`level/mainStat/subStat1/subStat2/subStat3/subStat4` 启用；`name` 因接受率 `85.556%` 保持禁用并回退 PP-OCR。
- 云大窗口单独 v6 index assist 120 件目录 `publish 1.0.33\Scans\2026-07-02-15-55-50-424-p64ec-f3d4`：`Completed=120`、`Failed=0`、`completed_per_sec=3.864`、重复导出 0、`IncompleteRoi=0`、`overlap_hard_stop_count=0`、`row_scroll_overshot_count=0`、`ocr_backlog_max=1`、`profile_route=exact:7`、`fast_accepted_per_item_avg=5.958`、`ppocr_roi_per_item_avg=6.042`。
- 合并模板云大窗口 30 件 smoke 目录 `publish 1.0.33\Scans\2026-07-02-16-00-24-632-p2bac-9906`：`Completed=30`、`Failed=0`、重复导出 0、`IncompleteRoi=0`、`profile_route=exact:7`、`fast_accepted_per_item_avg=6.000`、`ppocr_roi_per_item_avg=6.000`，确认合并模板在 strict 路由下不会误用本地 profile。
- 云绝区零普通窗口实际客户区检测为 `1440x808`，DPI 96，profile 为 `cloud-1440x808-current`；不是本地 `1280x720/1600x900/1920x1080` 模板的复用。
- 云普通窗口 clean shadow 三轮：`2026-07-02-16-38-11-646-p4f84-835f`、`2026-07-02-16-39-37-937-p5428-181e`、`2026-07-02-16-40-24-782-p749c-214e`。三轮均 `Completed=120`、`Failed=0`、`export_duplicate_items=0`、`IncompleteRoi=0`、`overlap_hard_stop_count=0`、`row_scroll_overshot_count=0`，每轮 `ocr_shadow.csv` 为 1440 条 ROI 样本加表头。
- 云普通窗口 v6 校准：`false_accepts=0`。`level/mainStat/subStat1/subStat2/subStat3/subStat4` 启用；`name` 因接受率 `82.778%` 保持禁用并回退 PP-OCR。
- 云普通窗口单独 v6 index assist 120 件目录 `publish 1.0.34\Scans\2026-07-02-16-44-59-913-p738-b64c`：`Completed=120`、`Failed=0`、`completed_per_sec=3.868`、重复导出 0、`IncompleteRoi=0`、`overlap_hard_stop_count=0`、`row_scroll_overshot_count=0`、`ocr_backlog_max=1`、`profile_route=exact:7`、`fast_accepted_per_item_avg=5.900`、`ppocr_roi_per_item_avg=6.100`。
- 云普通窗口合并模板内置 Data 120 件 smoke 目录 `publish 1.0.34\Scans\2026-07-02-16-48-24-860-p2d00-835f`：`Completed=120`、`Failed=0`、`completed_per_sec=3.646`、重复导出 0、`IncompleteRoi=0`、`overlap_hard_stop_count=0`、`row_scroll_overshot_count=0`、`ocr_backlog_max=1`、`profile_route=exact:7`、`fast_accepted_per_item_avg=5.917`、`ppocr_roi_per_item_avg=6.083`。
- 覆盖 `publish 1.0.34` 后再次跑发布目录内置模板 30 件 smoke：`publish 1.0.34\Scans\2026-07-02-16-52-23-420-p5a6c-f391`，`Completed=30`、`Failed=0`、重复导出 0、`IncompleteRoi=0`、`profile_route=exact:7`、`fast_accepted_per_item_avg=5.867`、`ppocr_roi_per_item_avg=6.133`。
- 云普通窗口默认有效全量验收：`publish 1.0.34\Scans\2026-07-02-16-57-32-843-p3224-e657`，命令未显式传入 `--ocr-fast-index`，使用发布目录内置模板；`Completed=466`、`Failed=0`、`completed_per_sec=4.036`、重复导出 0、`IncompleteRoi=0`、`overlap_hard_stop_count=0`、`row_scroll_overshot_count=0`、`ocr_backlog_max=1`、`profile_route=exact:7`、`fast_accepted_per_item_avg=5.906`、`ppocr_roi_per_item_avg=6.094`。第 467 个检测为非 15 级 `云岿如我 S 12/15` 并停止，符合网页正式导入路径。
- 云绝区零全屏实际客户区检测为 `1920x1080`，DPI 96，profile 为 `cloud-1920x1080-current`；不是本地 `local-1920x1080-current` 模板的复用。
- 云全屏 clean shadow 训练三轮：`2026-07-02-17-09-15-183-p858-caab`、`2026-07-02-17-10-07-407-p451c-6d71`、`2026-07-02-17-11-02-634-p2e88-933f`。三轮均 `Completed=120`、`Failed=0`、`export_duplicate_items=0`、`IncompleteRoi=0`、`overlap_hard_stop_count=0`、`row_scroll_overshot_count=0`，每轮 `ocr_shadow.csv` 为 1440 条 ROI 样本加表头。
- 云全屏 v6 校准：`false_accepts=0`。`level/mainStat/subStat1/subStat2/subStat3/subStat4` 启用；`name` 因接受率 `85.000%` 保持禁用并回退 PP-OCR。
- 云全屏单独 v6 index assist 120 件目录 `publish 1.0.34\Scans\2026-07-02-17-15-45-213-pd14-db93`：`Completed=120`、`Failed=0`、`completed_per_sec=3.780`、重复导出 0、`IncompleteRoi=0`、`overlap_hard_stop_count=0`、`row_scroll_overshot_count=0`、`ocr_backlog_max=1`、`profile_route=exact:7`、`fast_accepted_per_item_avg=5.992`、`ppocr_roi_per_item_avg=6.008`。
- 云全屏发布目录内置模板 120 件验收目录 `publish 1.0.34\Scans\2026-07-02-17-21-34-514-p6c68-5211`：`Completed=120`、`Failed=0`、`completed_per_sec=3.728`、重复导出 0、`IncompleteRoi=0`、`overlap_hard_stop_count=0`、`row_scroll_overshot_count=0`、`ocr_backlog_max=1`、`profile_route=exact:7`、`fast_accepted_per_item_avg=5.992`、`ppocr_roi_per_item_avg=6.008`。
- 云全屏默认有效全量验收：`publish 1.0.34\Scans\2026-07-02-17-22-33-432-pb00-a556`，命令未显式传入 `--ocr-fast-index`，使用发布目录内置模板；`Completed=466`、`Failed=0`、`completed_per_sec=4.048`、重复导出 0、`IncompleteRoi=0`、`overlap_hard_stop_count=0`、`row_scroll_overshot_count=0`、`ocr_backlog_max=1`、`profile_route=exact:7`、`fast_accepted_per_item_avg=5.961`、`ppocr_roi_per_item_avg=6.039`。第 467 个检测为非 15 级 `云岿如我 S 12/15` 并停止，符合网页正式导入路径。
- Release build 通过，0 warning / 0 error；按本轮要求覆盖发布到 `publish 1.0.34`。发布包内置模板 hash 与正式 Data 文件一致，exe `FileVersion=1.0.34.0`。
- 瘦身分发包已重新生成：`dist\ZZZ-Scanner.Next-win-x64-1.0.34.zip`，大小 `115521420` 字节，SHA-256 `7956191c3894b875851e27199545311703d0cc8a1a141568e9101929ab1db7c0`；zip 内包含清理后的 `Data/ocr_fast_templates.json` 和 `ZZZ-Scanner.Next.exe`。
- 1.0.34 云大窗口默认有效全量验收：`publish 1.0.34\Scans\2026-07-02-16-12-06-487-p4320-ff38`，命令未显式传入 `--ocr-fast-index`，日志确认使用 `publish 1.0.34\Data\ocr_fast_templates.json`；`Completed=466`、`Failed=0`、`completed_per_sec=3.963`、重复导出 0、`IncompleteRoi=0`、`overlap_hard_stop_count=0`、`row_scroll_overshot_count=0`、`quick_accept_count=0`、`profile_route=exact:7`、`fast_accepted_per_item_avg=5.726`、`ppocr_roi_per_item_avg=6.274`、`ocr_backlog_max=2`。第 467 个检测为非 15 级并停止，符合网页正式导入路径。
- 清理 `SourceImage` 本机路径并重新发布后，用正式 `Data\ocr_fast_templates.json` 对云大窗口三轮 shadow 数据做离线 eval：`fast_eval.rows=2520`、`accepted=2520`、`false_accepts=0`。该清理只影响溯源元数据，不影响匹配特征和 assist policy。

## 2026-07-02 1.0.33 三挡本地分辨率 v6 模板内置

已执行：

```powershell
Copy-Item ".\tmp-fast-1.0.32\ocr_fast_templates.local-1280-1600-1920.v6.json" ".\Data\ocr_fast_templates.json"
Get-FileHash -Algorithm SHA256 ".\Data\ocr_fast_templates.json"
dotnet build -c Release -p:NuGetAudit=false
dotnet publish -c Release -r win-x64 --self-contained false -p:NuGetAudit=false -o "publish 1.0.33"
.\publish 1.0.33\ZZZ-Scanner.Next.exe --scan-once --process ZenlessZoneZero --profile "ZZZ背包驱动盘-16比9-fast" --capture-mode dxgi --max-items 30 --fast-mode --profile-routing strict --overlap-conflict-mode recover
.\publish 1.0.33\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.33\Scans\2026-07-02-00-24-48-646-p6e68-944f"
.\publish 1.0.32\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.32\Scans\2026-07-01-23-30-10-351-p61cc-385f"
.\publish 1.0.32\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.32\Scans\2026-07-01-23-38-19-956-p8b9c-6a8e"
.\publish 1.0.32\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.32\Scans\2026-07-01-23-15-00-300-p3540-9b24"
.\publish 1.0.32\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.32\Scans\2026-07-02-00-07-29-895-p5420-0228"
.\publish 1.0.32\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.32\Scans\2026-07-01-23-41-50-841-p7a34-6e08"
.\publish 1.0.32\ZZZ-Scanner.Next.exe --scan-benchmark ".\publish 1.0.32\Scans\2026-07-02-00-02-19-833-p3f24-375f"
```

结果：

- 正式模板文件已复制到 `Data\ocr_fast_templates.json`。模板 `Version=6`、`Feature=canonical-ahash-dhash-vhash-edge-16x16-v6`、`templates=719`、`FieldPolicies=7`、`ProfileFieldPolicies=21`、`FamilyFieldPolicies=7`，SHA-256 `c5b18d4abcd612a4a406f10fc3214e9746f685f403b81c2303cb018b21890a0a`。
- Release build 通过，0 warning / 0 error；已发布到 `publish 1.0.33`，未覆盖 `publish 1.0.32`。发布包内置模板 hash 与正式 Data 文件一致，exe `FileVersion=1.0.33.0`。
- 1.0.33 内置模板 smoke：`publish 1.0.33\Scans\2026-07-02-00-24-48-646-p6e68-944f`，命令未显式传入 `--ocr-fast-index`，日志确认使用 `publish 1.0.33\Data\ocr_fast_templates.json`；`Completed=30`、`Failed=0`、重复导出 0、`IncompleteRoi=0`、`profile_route=exact:7`、`fast_accepted_per_item_avg=7.000`、`ppocr_roi_per_item_avg=5.000`、`quick_accept_count=0`。
- 120 件 assist 验收：
  - 1280x720：`publish 1.0.32\Scans\2026-07-01-23-30-10-351-p61cc-385f`，`completed_per_sec=4.217`、`profile_route=exact:7`、`fast_accepted_per_item_avg=6.983`、`ppocr_roi_per_item_avg=5.017`、失败 0、重复导出 0、`IncompleteRoi=0`、`overlap_hard_stop_count=0`。
  - 1600x900：`publish 1.0.32\Scans\2026-07-01-23-38-19-956-p8b9c-6a8e`，`completed_per_sec=3.983`、`profile_route=exact:7`、`fast_accepted_per_item_avg=5.958`、`ppocr_roi_per_item_avg=6.042`、失败 0、重复导出 0、`IncompleteRoi=0`、`overlap_hard_stop_count=0`。
  - 1920x1080：`publish 1.0.32\Scans\2026-07-01-23-15-00-300-p3540-9b24`，`completed_per_sec=3.788`、`profile_route=exact:7`、`fast_accepted_per_item_avg=6.850`、`ppocr_roi_per_item_avg=5.150`、失败 0、重复导出 0、`IncompleteRoi=0`、`overlap_hard_stop_count=0`。
- 默认有效全量验收。这里的“有效全量”保留 `StopAtNonLevel15=true`，遇到第一个非 15 级驱动盘停止，符合网页正式导入路径；因此 `full_scan_complete=false` 与 `missing_logical_rows_count>0` 是预期跳过的后续非 15 区域，不是导出漏扫。
  - 1280x720：`publish 1.0.32\Scans\2026-07-02-00-07-29-895-p5420-0228`，`Completed=466`、`Failed=0`、`completed_per_sec=4.096`、`export_duplicate_items=0`、`IncompleteRoi=0`、`overlap_hard_stop_count=0`、`row_scroll_overshot_count=0`、`quick_accept_count=0`、`profile_route=exact:7`。
  - 1600x900：`publish 1.0.32\Scans\2026-07-01-23-41-50-841-p7a34-6e08`，`Completed=451`、`Failed=0`、`completed_per_sec=4.201`、`export_duplicate_items=0`、`IncompleteRoi=0`、`overlap_hard_stop_count=0`、`row_scroll_overshot_count=0`、`quick_accept_count=0`、`profile_route=exact:7`。
  - 1920x1080：`publish 1.0.32\Scans\2026-07-02-00-02-19-833-p3f24-375f`，`Completed=466`、`Failed=0`、`completed_per_sec=4.052`、`export_duplicate_items=0`、`IncompleteRoi=0`、`overlap_hard_stop_count=0`、`row_scroll_overshot_count=0`、`quick_accept_count=0`、`profile_route=exact:7`。
- 额外探索：1600x900 使用 `--include-non15` 的真正全仓读取会在非 15 级盘处触发 `PanelCellCaptureException`，根因是非 15 面板天然不满 12 个 OCR ROI；该能力需要后续 partial ROI 路径，不纳入 1.0.33 默认模板验收。
- `.gitignore` 已从“忽略全部 `Data/ocr_fast_templates*.json`”调整为允许正式 `Data/ocr_fast_templates.json`，同时继续忽略其它实验模板。

## 2026-07-01 1.0.32 三挡本地分辨率 Fast OCR v6 稳定化

已执行：

```powershell
dotnet build -c Release -p:NuGetAudit=false
dotnet publish -c Release -r win-x64 --self-contained false -p:NuGetAudit=false -o "publish 1.0.32"
dotnet run -c Release --no-build -- --ocr-fast-merge-indexes ".\tmp-fast-1.0.32\ocr_fast_templates.1280-1600.v6.dotnetrun.json" "E:\yan1\zzz\ZZZ-Scanner.Next-artifacts\tmp-1.0.31-local-1280x720-current-3runs-v6\ocr_fast_templates.v6.json" "E:\yan1\zzz\ZZZ-Scanner.Next-artifacts\tmp-1.0.31-local-1600x900-current-3runs-v6\ocr_fast_templates.v6.json"
dotnet run -c Release --no-build -- --scan-benchmark "E:\yan1\zzz\ZZZ-Scanner.Next\publish 1.0.31\Scans\2026-07-01-21-42-57-562-p8d2c-1ef0"
dotnet run -c Release --no-build -- --ocr-fast-calibrate-visual-profiles ".\tmp-fast-1.0.32\local-1920x1080-current-clean-shadow-patched" --output ".\tmp-fast-1.0.32\local-1920x1080-current-v6\ocr_fast_templates.v6.json" --feature v6
dotnet run -c Release --no-build -- --ocr-fast-merge-indexes ".\tmp-fast-1.0.32\ocr_fast_templates.local-1280-1600-1920.v6.json" "E:\yan1\zzz\ZZZ-Scanner.Next-artifacts\tmp-1.0.31-local-1280x720-current-3runs-v6\ocr_fast_templates.v6.json" "E:\yan1\zzz\ZZZ-Scanner.Next-artifacts\tmp-1.0.31-local-1600x900-current-3runs-v6\ocr_fast_templates.v6.json" ".\tmp-fast-1.0.32\local-1920x1080-current-v6\ocr_fast_templates.v6.json"
```

结果：

- `NuGetAudit=false` 下 Release build 与 publish 均通过，0 warning / 0 error。普通 `dotnet build -c Release` 在当前网络受限环境会出现 NU1900 包漏洞审计源不可达警告，不是代码警告。
- 已发布到 `publish 1.0.32`，未覆盖 `publish 1.0.31`。
- `--ocr-fast-merge-indexes` 已验证可合并 1280x720 与 1600x900 的 v6 canonical index：`templates=555`、`field_policies=7`、`profile_policies=14`、`family_policies=7`。
- 1600x900 既有 assist 烟测目录 benchmark 可读取新指标：`profile_route=exact:7`、`fast_exact_profile_accept_count=180`、`selection_only_accept_count=0`、`post_scroll_selection_only_blocked_count=0`、重复导出 0、`IncompleteRoi=0`、`strict_one_way_scroll=pass`。
- 本轮代码已收紧 selection-only 兜底：滚动后首格、retry/fallback/recover 场景或 selection 变化时间无明确正值时会记录 `PANEL_SELECTION_ONLY_BLOCKED` 并触发 stale retry。
- 验证中发现同排相邻格可能出现 `changeMs=0` 的旧面板重复。1.0.32 已继续加入弱 panel change 与过早 panel change 保护：低于强阈值或点击后 25ms 内的变化不会开启接受门，会记录 `PANEL_WEAK_CHANGE_BLOCKED` 并进入 stale retry。
- `local-1920x1080-current` 使用修补后的 1.0.32 完成 3 轮 clean shadow：`2026-07-01-23-07-28-119-p8018-0736`、`2026-07-01-23-09-24-512-p5518-1a5c`、`2026-07-01-23-11-25-589-p5af0-def0`。三轮均 `Completed=120`、`Failed=0`、重复导出 0、`IncompleteRoi=0`、`overlap_hard_stop_count=0`、`strict_one_way_scroll=pass`；安全采集速度约 `2.08-2.16/s`。
- 1920x1080 v6 校准输出到 `tmp-fast-1.0.32\local-1920x1080-current-v6\ocr_fast_templates.v6.json`。校准评估 `false_accepts=0`；exact profile 策略启用 `level/mainStat/name/subStat1..4`。
- 1920x1080 单独 v6 index assist：30 件 smoke `2026-07-01-23-14-04-519-p6824-1d94` 全 pass；120 件 `2026-07-01-23-15-00-300-p3540-9b24` 全 pass，`completed_per_sec=3.788`、`capture_queued_per_sec=3.805`、`profile_route=exact:7`、`fast_accepted_per_item_avg=6.850`、`ppocr_roi_per_item_avg=5.150`、`ocr_backlog_max=1`、重复导出 0、`IncompleteRoi=0`。
- 三挡合并候选输出到 `tmp-fast-1.0.32\ocr_fast_templates.local-1280-1600-1920.v6.json`：`templates=719`、`field_policies=7`、`profile_policies=21`、`family_policies=7`。在当前 1920x1080 环境 30 件烟测 `2026-07-01-23-16-52-146-p20a8-4013` 全 pass，`profile_route=exact:7`、`fast_accepted_per_item_avg=6.933`、重复导出 0、`IncompleteRoi=0`。

后续：

- 1.0.33 已补齐三挡 120 件与默认有效全量验收，并将合并候选复制到 `Data/ocr_fast_templates.json`。

## 2026-07-01 1.0.31 Fast OCR v6 模板归一化与 Profile Family 路由

已执行：

```powershell
dotnet build -c Release
dotnet run -c Release -- --ocr-fast-calibrate-visual-profiles "E:\yan1\zzz\ZZZ-Scanner.Next-artifacts\2026-07-01-cleanup-20260701-191002\publish 1.0.30\Scans\2026-07-01-18-45-27-948-p82b0-a13b" --output "E:\yan1\zzz\ZZZ-Scanner.Next-artifacts\tmp-1.0.31-v6-smoke\ocr_fast_templates.v6.json" --feature v6
dotnet run -c Release -- --ocr-fast-eval "E:\yan1\zzz\ZZZ-Scanner.Next-artifacts\tmp-1.0.31-v6-smoke\ocr_fast_templates.v6.json" "E:\yan1\zzz\ZZZ-Scanner.Next-artifacts\2026-07-01-cleanup-20260701-191002\publish 1.0.30\Scans\2026-07-01-18-45-27-948-p82b0-a13b"
```

结果：

- `dotnet build -c Release` 通过，0 warning / 0 error。
- v6 smoke 生成 `Version=6`、`Feature=canonical-ahash-dhash-vhash-edge-16x16-v6` 的候选 index，模板记录 `ProfileFamilyId=local-1-33-dpi-current`，每条 v6 feature 为 16 个 64-bit word。
- 因本次 artifacts 只有 1 轮 shadow，`--ocr-fast-calibrate-visual-profiles` 按安全策略保持所有 `FieldPolicies/ProfileFieldPolicies/FamilyFieldPolicies` 的 `AssistEnabled=false`，原因均为 `needs_at_least_two_shadow_runs`。
- 单轮自测 eval 仅作为链路 smoke：`fast_eval.rows=840`、`accepted=840`、`false_accepts=0`；这不代表可以启用 assist，正式启用仍要求至少 3 轮 shadow 和跨轮/跨 profile `false_accepts=0`。
- 新报告已验证生成：`ocr_fast_eval.csv` 包含 `profile_family_id/source_family_id/canonical_crop_succeeded/canonical_crop_fallback/feature_ms`，`ocr_fast_family_calibration.csv` 可读取 family 级阈值和禁用原因。
- 未把 smoke 生成的 `ocr_fast_templates.v6.json` 复制到 `Data/ocr_fast_templates.json`。

仍需执行：

- 在你确认目标环境后采集 `local-1280x960-current` 三轮 `MaxItems=120 --collect-visual-profile` shadow，全 pass 后再跑 v6 cross validation。
- 对 `local-1280x720-current`、高分辨率清晰、本地最低画质、云绝区零当前环境重复采集与 family 校准。
- 每个通过 profile/family 跑 `MaxItems=30`、`MaxItems=120`、全量扫描；目标 `>=3.6/s`，失败、重复、`IncompleteRoi`、漏行均为 0。

## 2026-07-01 1.0.30 多环境自适配与稳定提速

已执行：

```powershell
dotnet build -c Release
dotnet publish -c Release -r win-x64 --self-contained true -o "publish 1.0.30"
dotnet run -c Release -- --scan-benchmark "publish 1.0.29\Scans\2026-07-01-17-45-01-001-p2408-079f"
dotnet run -c Release -- --ocr-fast-eval "Data\ocr_fast_templates.local-1280x720-current.json" "publish 1.0.29\Scans\2026-07-01-17-33-23-050-p467c-6340"
.\publish 1.0.30\ZZZ-Scanner.Next.exe --scan-benchmark "publish 1.0.29\Scans\2026-07-01-17-45-01-001-p2408-079f"
.\publish 1.0.30\ZZZ-Scanner.Next.exe --ocr-fast-eval "Data\ocr_fast_templates.local-1280x720-current.json" "publish 1.0.29\Scans\2026-07-01-17-33-23-050-p467c-6340"
```

结果：

- Release 编译通过，0 warning / 0 error。
- 已发布到 `publish 1.0.30`，旧发布目录未覆盖。
- 新 benchmark 字段可读取旧 1.0.29 scan；旧 v1 `visual_profile.json` 会显示 `profile_id`，新增 detected geometry 字段为空属兼容预期。
- `local-1280x720-current` v5 模板对 1.0.29 shadow 目录离线 eval：`fast_eval.rows=840`、`accepted=733`、`false_accepts=0`。
- 仍需在驱动盘页面打开后执行 1.0.30 的 `--collect-visual-profile`、fast-mode 120 件和全量扫描验收。

## 2026-07-01 1.0.28 全量扫描滚动冲突自愈

已执行：

```powershell
dotnet build -c Release
dotnet publish -c Release -r win-x64 --self-contained true -o "publish 1.0.28"
.\publish 1.0.28\ZZZ-Scanner.Next.exe --scan-benchmark "C:\Users\ZZT\AppData\Local\ZZZScannerNext\runtime\1.0.26\Scans\2026-07-01-00-22-11-662-p904c-c955"
.\publish 1.0.28\ZZZ-Scanner.Next.exe --scan-benchmark "C:\Users\ZZT\AppData\Local\ZZZScannerNext\runtime\1.0.27\Scans\2026-06-29-23-29-14-798-p8064-37b4"
.\publish 1.0.28\ZZZ-Scanner.Next.exe --scan-once --max-items 30
.\publish 1.0.28\ZZZ-Scanner.Next.exe --scan-benchmark "publish 1.0.28\Scans\2026-07-01-01-12-25-603-p643c-f748"
npm run test:scanner-bridge
npm run build:pages
```

结果：

- `publish 1.0.28` 已新建，旧 `publish 1.0.27` 未覆盖。
- `dotnet build -c Release` 与 self-contained publish 均为 0 warning / 0 error。
- 已生成 `ZZZ-Scanner.Next-win-x64-1.0.28.zip`，大小 `129864140`，SHA-256 `21cff1df6e080ac0796ebf4a9412d7839040ff91b6740275344bcde1af46aa75`。
- 旧 1.0.26 网页失败目录被识别为全量扫描失败：`overlap_conflict_count=1`、`full_scan_expected=true`、`full_scan_complete=false`、`missing_logical_rows_count=41`、`total_rows=82`。
- 旧 1.0.27 网页失败目录被识别为全量扫描失败：`overlap_conflict_count=1`、`full_scan_expected=true`、`full_scan_complete=false`、`missing_logical_rows_count=73`、`total_rows=78`。
- 普通模式 30 件目录 `publish 1.0.28\Scans\2026-07-01-01-12-25-603-p643c-f748`：`Completed=30`、`Failed=0`、重复导出 0、`IncompleteRoi=0`、`overlap_conflict_count=0`、`overlap_hard_stop_count=0`；`full_scan_expected=false`，因此全量覆盖验收项按预期跳过。
- `zzz_calculator` 的 `npm run test:scanner-bridge` 通过，验证 manifest 版本、hash/size 和 `scan_req.overlapConflictMode="recover"`。
- 实机 `MaxItems=0` 三轮全量验收仍需在驱动盘页面打开后执行；本轮代码与发布包已准备好。

## 2026-06-29 1.0.27 场景化面板下限与滚动 tick 矩阵

已执行：

```powershell
dotnet build -c Release
dotnet publish -c Release -r win-x64 --self-contained true -o "publish 1.0.27"
.\publish 1.0.27\ZZZ-Scanner.Next.exe --scan-once --max-items 30
.\publish 1.0.27\ZZZ-Scanner.Next.exe --capture-stability-suite dxgi --suite-profile speed-1.0.27 --max-items 30 --rounds 1
.\publish 1.0.27\ZZZ-Scanner.Next.exe --capture-stability-suite dxgi --suite-profile speed-1.0.27 --max-items 120 --rounds 5
.\publish 1.0.27\ZZZ-Scanner.Next.exe --scan-stability-suite "publish 1.0.27\StabilitySuites\capture-dxgi-20260629-213516\dxgi-default"
.\publish 1.0.27\ZZZ-Scanner.Next.exe --scan-stability-suite "publish 1.0.27\StabilitySuites\capture-dxgi-20260629-213516\dxgi-floor110-postscroll"
.\publish 1.0.27\ZZZ-Scanner.Next.exe --scan-stability-suite "publish 1.0.27\StabilitySuites\capture-dxgi-20260629-213516\dxgi-scene105-post110-scroll60"
.\publish 1.0.27\ZZZ-Scanner.Next.exe --scan-stability-suite "publish 1.0.27\StabilitySuites\capture-dxgi-20260629-213516\dxgi-scene100-post110-scroll60"
.\publish 1.0.27\ZZZ-Scanner.Next.exe --scan-stability-suite "publish 1.0.27\StabilitySuites\capture-dxgi-20260629-213516\dxgi-scene105-post110-scroll50"
.\publish 1.0.27\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --panel-floor-mode scene-adaptive --same-row-panel-min-accept-floor 105 --post-scroll-panel-min-accept-floor 110 --post-scroll-panel-accept-mode adaptive-after-scroll --scroll-tick-delay-ms 50 --max-items 120
.\publish 1.0.27\ZZZ-Scanner.Next.exe --scan-stability-suite "publish 1.0.27\StabilitySuites\dxgi-scene105-post110-scroll50-final10-20260629-215153"
.\publish 1.0.27\ZZZ-Scanner.Next.exe --scan-once --adaptive-timing --ocr-workers 1 --ocr-batch 1 --ocr-intra-op 1 --ocr-queue 4 --max-items 30
```

结果：

- Release 编译通过，0 warnings，0 errors。
- 已发布到 `publish 1.0.27`，未覆盖 `publish 1.0.26`。
- 普通模式 30 件目录 `publish 1.0.27\Scans\2026-06-29-21-30-56-768-p3474-58f7`：失败 0、重复 0、`IncompleteRoi=0`、`quick_accept_count=0`、`row_scroll_overshot_count=0`，全部 acceptance pass。
- 30 件 smoke suite `publish 1.0.27\StabilitySuites\capture-dxgi-20260629-213240`：5 个 speed-1.0.27 候选全部 correctness pass。
- 完整 5 轮 suite `publish 1.0.27\StabilitySuites\capture-dxgi-20260629-213516`，共 5 组、25 轮 120 件扫描；全部失败 0、重复 0、`IncompleteRoi=0`、`quick_accept_sum=0`、`row_scroll_overshot_sum=0`。
- DXGI 默认：5/5 轮 correctness pass，`completed_per_sec_min=3.178`、`p10=3.178`、`avg=3.472`，低于 1.0.26 参考。
- DXGI `--panel-min-accept-floor 110 --post-scroll-panel-accept-mode adaptive-after-scroll`：5/5 轮 pass，`completed_per_sec_min=3.605`、`p10=3.605`、`avg=3.628`，低于 1.0.26 同组合的 5 轮 `3.719/s`。
- DXGI `scene-adaptive same-row105 postscroll110 + scroll60`：5/5 轮 pass，`completed_per_sec_min=3.552`、`avg=3.600`。
- DXGI `scene-adaptive same-row100 postscroll110 + scroll60`：5/5 轮 pass，`completed_per_sec_min=3.575`、`avg=3.625`。
- DXGI `scene-adaptive same-row105 postscroll110 + scroll50`：5/5 轮 pass，`completed_per_sec_min=3.615`、`avg=3.641`，是 5 轮矩阵中的最佳新候选。
- 最佳候选 10 轮 suite `publish 1.0.27\StabilitySuites\dxgi-scene105-post110-scroll50-final10-20260629-215153`：10/10 轮 correctness pass，`completed_per_sec_min=3.574`、`p10=3.589`、`avg=3.624`、`p90=3.685`；未达到 `avg>=3.8`、`p10>=3.75`、最低轮 `>=3.70`。
- 最佳候选代表扫描显示 `floor_wait_limited_count=86`、`same_row_panel_floor_ms_avg=105`、`post_scroll_panel_floor_ms_avg=110`、`scroll_tick_delay_ms_avg=50`，说明新诊断能确认场景化下限确实生效，但总速没有提高。
- 慢 OCR 压力目录 `publish 1.0.27\Scans\2026-06-29-21-59-48-046-p7310-fe07`：`adaptiveThrottleMs_avg=194.167ms`、`adaptiveThrottleMs_max=300ms`、`ocr_backlog_max=5`，失败 0、重复 0、`IncompleteRoi=0`；小队列压力下 `backlog_not_saturated=risk` 符合预期。
- 互斥保护强烟测：先启动 120 件 fast DXGI 扫描，扫描中启动第二个 `--scan-once --max-items 1`，未创建第二个扫描目录；首个目录 `publish 1.0.27\Scans\2026-06-29-22-07-32-729-p1c2c-c8cf` 正常完成并全 pass。

结论：

- 1.0.27 的场景化面板下限、滚动 tick override、speed-1.0.27 suite 和 benchmark 诊断可用，稳定性通过。
- 新候选没有达到 3.8/s，也没有超过 1.0.26 最佳稳定候选；fast-mode 默认不升级到 `scene-adaptive`。
- 后续继续提速应转向降低每帧 capture/frame loop 成本或重新评估更安全的截图后端，而不是继续单纯压最低等待。

## 2026-06-29 1.0.26 后端复核与组合提速矩阵

已执行：

```powershell
dotnet build -c Release
dotnet publish -c Release -r win-x64 --self-contained true -o "publish 1.0.26"
.\publish 1.0.26\ZZZ-Scanner.Next.exe --scan-once --max-items 30
.\publish 1.0.26\ZZZ-Scanner.Next.exe --capture-stability-suite dxgi --max-items 5 --rounds 1
.\publish 1.0.26\ZZZ-Scanner.Next.exe --capture-stability-suite both --max-items 120 --rounds 5
.\publish 1.0.26\ZZZ-Scanner.Next.exe --scan-stability-suite "publish 1.0.26\StabilitySuites\capture-both-20260629-200949\dxgi-default"
.\publish 1.0.26\ZZZ-Scanner.Next.exe --scan-stability-suite "publish 1.0.26\StabilitySuites\capture-both-20260629-200949\dxgi-floor110"
.\publish 1.0.26\ZZZ-Scanner.Next.exe --scan-stability-suite "publish 1.0.26\StabilitySuites\capture-both-20260629-200949\dxgi-floor110-postscroll"
.\publish 1.0.26\ZZZ-Scanner.Next.exe --scan-stability-suite "publish 1.0.26\StabilitySuites\capture-both-20260629-200949\gdi-default"
.\publish 1.0.26\ZZZ-Scanner.Next.exe --scan-stability-suite "publish 1.0.26\StabilitySuites\capture-both-20260629-200949\gdi-postscroll"
.\publish 1.0.26\ZZZ-Scanner.Next.exe --scan-once --adaptive-timing --ocr-workers 1 --ocr-batch 1 --ocr-intra-op 1 --ocr-queue 4 --max-items 30
```

结果：

- Release 编译通过，0 warnings，0 errors。
- 已发布到 `publish 1.0.26`，未覆盖 `publish 1.0.25`。
- 普通模式 30 件目录 `publish 1.0.26\Scans\2026-06-29-20-08-20-763-p82f8-8577`：失败 0、重复 0、`IncompleteRoi=0`、`quick_accept_count=0`、滚动验收全 pass。
- `--capture-stability-suite dxgi --max-items 5 --rounds 1` 烟测通过，确认命令能自动生成 suite、复制扫描目录并输出 `recommended_candidate`/`reject_reason`。
- 完整 suite 根目录 `publish 1.0.26\StabilitySuites\capture-both-20260629-200949`，共 5 组、25 轮 120 件扫描。
- DXGI 默认：5/5 轮 correctness pass，`completed_per_sec_min=3.388`、`p10=3.388`、`avg=3.599`、失败 0、重复 0、`IncompleteRoi=0`；`recommended_candidate=false`，拒绝原因为 `p10_below_3_65,avg_gain_below_5_percent`。
- DXGI `--panel-min-accept-floor 110`：5/5 轮 correctness pass，`completed_per_sec_min=3.572`、`p10=3.572`、`avg=3.655`，拒绝原因为 `p10_below_3_65,avg_gain_below_5_percent`。
- DXGI `--panel-min-accept-floor 110 --post-scroll-panel-accept-mode adaptive-after-scroll`：5/5 轮 correctness pass，`completed_per_sec_min=3.669`、`p10=3.669`、`avg=3.719`、`p90=3.784`，`post_scroll_first_panel_wait_ms_avg_avg=165.427ms`；这是本轮最佳稳定组合，但平均增益 `3.504%` 未达到 5%，因此 `recommended_candidate=false`。
- GDI 默认：5 轮中 4 轮 pass、1 轮 fail，`export_duplicate_items_sum=2`，即使 `completed_per_sec_avg=3.671` 也拒绝推荐。
- GDI `--post-scroll-panel-accept-mode adaptive-after-scroll`：5/5 轮 correctness pass，`completed_per_sec_min=3.556`、`p10=3.556`、`avg=3.651`，拒绝原因为 `p10_below_3_65,avg_gain_below_5_percent`。
- 慢 OCR 压力目录 `publish 1.0.26\Scans\2026-06-29-20-30-22-188-p8774-eb9d`：`adaptiveThrottleMs_avg=185ms`、`adaptiveThrottleMs_max=300ms`、`ocr_backlog_max=5`，失败 0、重复 0、`IncompleteRoi=0`；小队列压力下 `backlog_not_saturated=risk` 符合预期。
- 互斥保护烟测：先启动 30 件扫描，再立即启动第二个 `--scan-once --max-items 1`，第二个实例未创建新扫描目录；首个目录 `publish 1.0.26\Scans\2026-06-29-20-31-25-162-p7694-cb77` 正常完成并全 pass。

结论：

- 1.0.26 没有把默认策略继续激进化；五轮矩阵没有任何组合同时满足 correctness、p10 和 5% 平均增益门槛。
- GDI 单轮高速在多轮中暴露重复导出风险，不能推荐为默认后端。
- 最有价值的显式提速参数是 DXGI `--panel-min-accept-floor 110 --post-scroll-panel-accept-mode adaptive-after-scroll`，平均 `3.719/s` 且 5/5 轮全 pass；但它仍只是实验候选，不替代默认安全路径。

## 2026-06-29 1.0.25 稳定性复核与滚动后首格实验

已执行：

```powershell
dotnet build -c Release
dotnet publish -c Release -r win-x64 --self-contained true -o "publish 1.0.25"
.\publish 1.0.25\ZZZ-Scanner.Next.exe --scan-once --max-items 30
.\publish 1.0.25\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --max-items 120
.\publish 1.0.25\ZZZ-Scanner.Next.exe --scan-stability-suite "publish 1.0.25\StabilitySuites\dxgi-default-20260629-193815"
.\publish 1.0.25\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode gdi --max-items 120
.\publish 1.0.25\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --post-scroll-panel-accept-mode adaptive-after-scroll --max-items 30
.\publish 1.0.25\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --post-scroll-panel-accept-mode adaptive-after-scroll --max-items 120
.\publish 1.0.25\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --panel-min-accept-floor 110 --max-items 30
.\publish 1.0.25\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --panel-min-accept-floor 110 --max-items 120
.\publish 1.0.25\ZZZ-Scanner.Next.exe --scan-stability-suite "publish 1.0.25\StabilitySuites\dxgi-floor110-20260629-194751"
.\publish 1.0.25\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --panel-min-accept-floor 100 --max-items 30
.\publish 1.0.25\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --panel-min-accept-floor 100 --max-items 120
.\publish 1.0.25\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --panel-min-accept-floor 90 --max-items 30
.\publish 1.0.25\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --panel-min-accept-floor 90 --max-items 120
.\publish 1.0.25\ZZZ-Scanner.Next.exe --scan-once --adaptive-timing --ocr-workers 1 --ocr-batch 1 --ocr-intra-op 1 --ocr-queue 4 --max-items 30
```

结果：

- Release 编译通过，0 warnings，0 errors。
- 已发布到 `publish 1.0.25`，未覆盖 `publish 1.0.24`。
- 普通模式 30 件目录 `publish 1.0.25\Scans\2026-06-29-19-32-02-961-p7c4c-395f`：失败 0、重复 0、`IncompleteRoi=0`、滚动验收全 pass。
- DXGI fast 默认三轮 suite `publish 1.0.25\StabilitySuites\dxgi-default-20260629-193815`：3/3 轮 correctness pass，`completed_per_sec_min=3.576`、`completed_per_sec_avg=3.593`、失败 0、重复 0、`IncompleteRoi=0`、`quick_accept_sum=0`、`row_scroll_overshot_sum=0`。
- DXGI fast 默认单轮最高目录 `publish 1.0.25\Scans\2026-06-29-19-38-15-939-p7598-42ef`：`completed_per_sec=3.625`，`panel_wait_ms_avg=159.063ms`，`post_scroll_first_panel_wait_ms_avg=218.873ms`。
- GDI fast 目录 `publish 1.0.25\Scans\2026-06-29-19-41-11-805-p143c-bdf2`：120 件全部 acceptance pass，`completed_per_sec=3.772`，`panel_wait_ms_avg=141.686ms`。
- DXGI `--post-scroll-panel-accept-mode adaptive-after-scroll` 120 件目录 `publish 1.0.25\Scans\2026-06-29-19-42-42-327-p84ec-3b1f`：120 件全部 acceptance pass，`post_scroll_adaptive_accept_count=9`，`post_scroll_first_panel_wait_ms_avg=172.064ms`，但总速 `completed_per_sec=3.634`。
- DXGI `--panel-min-accept-floor 110` suite `publish 1.0.25\StabilitySuites\dxgi-floor110-20260629-194751`：3/3 轮 correctness pass，`completed_per_sec_min=3.628`、`completed_per_sec_avg=3.675`、最快单轮 `3.704/s`，失败 0、重复 0、`IncompleteRoi=0`。
- DXGI `--panel-min-accept-floor 100` 单轮 120 件目录 `publish 1.0.25\Scans\2026-06-29-19-44-51-751-p3480-4e27`：全部 acceptance pass，`completed_per_sec=3.686`。
- DXGI `--panel-min-accept-floor 90` 30 件通过；120 件目录 `publish 1.0.25\Scans\2026-06-29-19-45-37-847-p5a5c-644f` 触发签名一致性保护停止，错误为 `signatureRows=2`，拒绝作为候选。
- 慢 OCR 压力目录 `publish 1.0.25\Scans\2026-06-29-19-49-35-812-p74b4-8766`：`adaptiveThrottleMs_avg=204.167ms`、`adaptiveThrottleMs_max=300ms`、失败 0、重复 0、`IncompleteRoi=0`；`backlog_not_saturated=risk` 符合小队列压力测试预期。
- 互斥保护烟测：先启动 30 件扫描，再立即启动第二个 `--scan-once --max-items 1`，第二个实例未创建新扫描目录，首个目录 `publish 1.0.25\Scans\2026-06-29-19-50-29-775-p304c-6792` 正常完成并全 pass。

结论：

- 1.0.25 默认 DXGI fast 多轮稳定性达标，最低轮 `3.576/s` 高于 `3.5/s`，但平均速度没有明显超过 1.0.24 单轮 `3.656/s`。
- `--panel-min-accept-floor 110` 是当前最有希望的显式提速参数，三轮平均 `3.675/s`，但最低轮未超过 1.0.24，因此不改默认。
- `--post-scroll-panel-accept-mode adaptive-after-scroll` 能明显降低滚动后首格面板等待，但总速收益不足，保留为实验开关。
- 90ms 下限会触发滚动签名保护，不纳入推荐。正式路径仍保持 quick accept 关闭、旧面板变化检查、12 ROI 完整和严格一行滚动验收。

## 2026-06-29 1.0.24 面板等待降帧

已执行：

```powershell
dotnet build -c Release
dotnet publish -c Release -r win-x64 --self-contained true -o "publish 1.0.24"
.\publish 1.0.24\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --panel-accept-mode safe --scroll-accept-mode safe --max-items 120
.\publish 1.0.24\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --panel-accept-mode adaptive-early-full-roi --scroll-accept-mode early-one-row --max-items 30
.\publish 1.0.24\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --panel-accept-mode adaptive-early-full-roi --scroll-accept-mode early-one-row --max-items 120
.\publish 1.0.24\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode gdi --panel-accept-mode adaptive-early-full-roi --scroll-accept-mode early-one-row --max-items 120
.\publish 1.0.24\ZZZ-Scanner.Next.exe --scan-once --adaptive-timing --ocr-workers 1 --ocr-batch 1 --ocr-intra-op 1 --ocr-queue 4 --max-items 30
.\publish 1.0.24\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --max-items 120
```

结果：

- Release 编译通过，0 warnings，0 errors。
- 已发布到 `publish 1.0.24`，未覆盖 `publish 1.0.23`。
- DXGI fast safe/safe 基线目录 `publish 1.0.24\Scans\2026-06-29-17-27-26-521-p11ec-44b0`：120 件全部 acceptance pass，但 `completed_per_sec=3.078`，`scroll_ms_avg=377.364ms`，`panel_wait_ms_avg=200.580ms`。
- DXGI fast 新组合早期 120 件目录 `publish 1.0.24\Scans\2026-06-29-17-39-30-366-p71b0-8414`：120 件全部 acceptance pass，`completed_per_sec=3.482`，但第二轮同配置曾落到 `3.360/s`，说明两帧 ROI 完整策略方差偏大。
- 调整为一帧 ROI 完整后，DXGI fast 新组合目录 `publish 1.0.24\Scans\2026-06-29-18-02-16-210-p3c6c-abec`：`Completed=120`、`Failed=0`、`IncompleteRoi=0`、重复导出 0、`quick_accept_count=0`、`row_scroll_overshot_count=0`、关键 acceptance 全 pass；`completed_per_sec=3.621`，`panel_wait_ms_avg=153.684ms`，`panel_frames_after_warmup_avg=8.361`，`scroll_ms_avg=94.636ms`。
- DXGI fast 默认命令最终目录 `publish 1.0.24\Scans\2026-06-29-18-06-52-713-p1c74-dd74`：未显式传入新策略，仅使用 `--fast-mode --capture-mode dxgi`；`Completed=120`、`Failed=0`、`IncompleteRoi=0`、重复导出 0、`quick_accept_count=0`、`row_scroll_overshot_count=0`、`strict_one_way_scroll=pass`、`overlap_rows_complete=pass`；`completed_per_sec=3.656`，`panel_wait_ms_avg=157.749ms`，`scroll_ms_avg=95.636ms`，`ocr_backlog_max=1`。
- GDI fast 新组合目录 `publish 1.0.24\Scans\2026-06-29-17-46-55-703-p2754-8021`：120 件全部 acceptance pass，`completed_per_sec=3.187`。
- 慢 OCR 压力目录 `publish 1.0.24\Scans\2026-06-29-17-48-12-529-p11ec-33a4`：`adaptiveThrottleMs_avg=194.167ms`、`adaptiveThrottleMs_max=300ms`、失败 0、重复 0、`IncompleteRoi=0`；`backlog_not_saturated=risk` 符合小队列压力测试预期。

结论：

- 1.0.24 达到本轮 `>=3.5/s` 目标，并超过 1.0.20 DXGI fast 的 `3.406/s` 稳定基线。
- `--fast-mode` 默认切到 `PanelAcceptMode=AdaptiveEarlyFullRoi` 与 `ScrollAcceptMode=EarlyOneRow`；仍可显式用 `--panel-accept-mode safe` 或 `--scroll-accept-mode safe` 回退。
- 正式路径仍不启用 quick accept，未放宽旧面板变化检查、12 ROI 完整、重复导出和一行滚动验收。

## 2026-06-29 1.0.23 中等冒险版采集端优化

已执行：

```powershell
dotnet build -c Release
dotnet publish -c Release -r win-x64 --self-contained true -o "publish 1.0.23"
.\publish 1.0.23\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --scroll-accept-mode safe --max-items 120
.\publish 1.0.23\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --scroll-accept-mode early-one-row --max-items 30
.\publish 1.0.23\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --scroll-accept-mode early-one-row --max-items 120
.\publish 1.0.23\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode gdi --scroll-accept-mode early-one-row --max-items 120
.\publish 1.0.23\ZZZ-Scanner.Next.exe --scan-once --adaptive-timing --ocr-workers 1 --ocr-batch 1 --ocr-intra-op 1 --ocr-queue 4 --max-items 30
```

结果：

- Release 编译通过，0 warnings，0 errors。
- 已发布到 `publish 1.0.23`，未覆盖 `publish 1.0.22`。
- DXGI fast safe 基线目录 `publish 1.0.23\Scans\2026-06-29-16-38-46-790-paa8-da59`：120 件全部 acceptance pass，`completed_per_sec=3.052`，`scroll_ms_avg=396.364ms`。
- DXGI fast early-one-row 小样本目录 `publish 1.0.23\Scans\2026-06-29-16-40-12-602-p8448-bf6c`：30 件失败 0、重复 0、`IncompleteRoi=0`、`row_scroll_overshot_count=0`。
- DXGI fast early-one-row 120 件目录 `publish 1.0.23\Scans\2026-06-29-16-41-38-252-p828-3b18`：`Completed=120`、`Failed=0`、`IncompleteRoi=0`、重复导出 0、`row_scroll_overshot_count=0`、关键 acceptance 全 pass；`completed_per_sec=3.119`，`scroll_ms_avg=101.636ms`，`after_scroll_click_ms_avg=724.455ms`，`same_row_panel_wait_ms_avg=211.044ms`，`post_scroll_first_panel_wait_ms_avg=219.845ms`。
- GDI fast early-one-row 目录 `publish 1.0.23\Scans\2026-06-29-16-43-08-726-p7210-f397`：120 件全部 acceptance pass，`completed_per_sec=2.810`。
- 慢 OCR 压力目录 `publish 1.0.23\Scans\2026-06-29-16-44-27-731-p10f0-3edf`：`adaptiveThrottleMs_avg=204.167ms`、`adaptiveThrottleMs_max=300ms`、`ocr_backlog_before_enqueue_max=4`，失败 0、重复 0、`IncompleteRoi=0`；`backlog_not_saturated=risk` 符合小队列压力测试预期。

结论：

- `early-one-row` 成功把滚动等待从 safe 的约 `396ms` 压到约 `102ms`，且本轮未出现 overshoot、重复导出或漏 ROI。
- 总体速度仍只有 `3.119/s`，低于 1.0.20 DXGI fast 的 `3.406/s`，因此 fast-mode 默认继续保持 `safe`；`early-one-row` 只作为显式实验开关保留。
- 新增分场景 benchmark 显示剩余慢点主要在同排/滚动后面板等待，下一轮应继续压面板接受链路，而不是继续压滚动签名等待。

## 2026-06-29 1.0.22 字段级稳定判定实验

已执行：

```powershell
dotnet build -c Release
dotnet publish -c Release -r win-x64 --self-contained true -o "publish 1.0.22"
.\publish 1.0.22\ZZZ-Scanner.Next.exe --scan-once --max-items 30
.\publish 1.0.22\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --max-items 30
.\publish 1.0.22\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --max-items 120
.\publish 1.0.22\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode gdi --max-items 120
.\publish 1.0.22\ZZZ-Scanner.Next.exe --scan-once --adaptive-timing --ocr-workers 1 --ocr-batch 1 --ocr-intra-op 1 --ocr-queue 4 --max-items 30
```

结果：

- Release 编译通过，0 warnings，0 errors。
- 已发布到 `publish 1.0.22`，未覆盖 `publish 1.0.21`。
- 普通模式 30 件目录 `publish 1.0.22\Scans\2026-06-29-15-40-57-729-p75c0-1e05`：`Completed=30`、`Failed=0`、`IncompleteRoi=0`、重复导出 0。
- DXGI fast auto 实验目录 `publish 1.0.22\Scans\2026-06-29-15-45-58-399-p5510-e445`：120 件全部 acceptance pass，但 `panel_stable_source_text_core_count=0`，`completed_per_sec=3.098`，低于 1.0.21/1.0.20。
- DXGI fast 默认 panel 最终目录 `publish 1.0.22\Scans\2026-06-29-15-53-48-089-p958-c953`：`Completed=120`、`Failed=0`、`IncompleteRoi=0`、重复导出 0、`quick_accept_count=0`、`panel_stable_source_text_core_count=0`、关键 acceptance 全 pass，`completed_per_sec=3.077`。
- GDI fast 目录 `publish 1.0.22\Scans\2026-06-29-15-55-34-816-p7700-9f03`：120 件全部 acceptance pass，`completed_per_sec=2.775`。
- 慢 OCR 压力目录 `publish 1.0.22\Scans\2026-06-29-15-57-00-519-p83c8-c37c`：`adaptiveThrottleMs_avg=167.5ms`、`adaptiveThrottleMs_max=300ms`、`ocr_backlog_max=4`，失败 0、重复 0、`IncompleteRoi=0`；`backlog_not_saturated=risk` 符合小队列压力测试预期。

结论：

- 1.0.22 的字段级稳定判定链路和诊断可用，但本机实测 text-core/auto 未带来速度收益。
- fast-mode 默认回退 `panel`，`text-core/auto` 只作为显式实验选项保留。
- 推荐稳定版本仍应优先参考 `publish 1.0.20`/`1.0.21` 的 DXGI fast 结果；1.0.22 主要价值是新增诊断与安全实验接口。

## 2026-05-19

环境：

- OS：Windows 10
- SDK：.NET SDK 8.0.319
- Runtime：Microsoft.WindowsDesktop.App 8.0.22

已执行：

```powershell
dotnet build ZZZ-Scanner.Next\ZZZ-Scanner.Next.csproj -c Release
dotnet build ZZZ-Scanner.sln -c Release
dotnet publish ZZZ-Scanner.Next\ZZZ-Scanner.Next.csproj -c Release -r win-x64 --self-contained false -o ZZZ-Scanner.Next\publish
```

结果：

- Release 编译通过。
- 0 errors。
- 0 warnings。
- 输出 EXE：`ZZZ-Scanner.Next/bin/Release/net8.0-windows/ZZZ-Scanner.Next.exe`。
- 发布目录：`ZZZ-Scanner.Next/publish`。
- 发布目录已包含 `Data/*.json`、OCR 模型、字符字典、ONNX Runtime 和 OpenCV native dll。
- 已用 `Get-Process ZenlessZoneZero` 验证测试机上存在游戏窗口，标题为 `绝区零`，可供后续人工点 GUI 扫描。

未自动执行完整游戏扫描：

- EXE 带 `requireAdministrator` manifest，直接运行会触发 UAC。
- 完整扫描会真实点击副屏游戏窗口；当前只完成编译验证和输出检查。

建议人工测试顺序：

1. 用 Release EXE 启动 GUI。
2. 点击“检测窗口”，确认能找到 `ZenlessZoneZero`。
3. 点击“预览详情区”，确认界面中的临时预览是右侧驱动盘详情面板。
4. 设置读取上限为 `3`，只勾选 `S`，执行一次小范围扫描。
5. 检查 `Scans/<time>/export.json` 和 GUI 表格结果。

## 2026-05-19 DPI 修正验证

问题现象：

- 预览图尺寸为 `360 x 414`，而 profile 详情区在 1920x1080 下应为 `450 x 517`。
- 二者比例为 `0.8`，说明副屏或系统缩放让窗口坐标被 DPI 虚拟化。

已执行：

```powershell
dotnet build ZZZ-Scanner.sln -c Release
dotnet publish ZZZ-Scanner.Next\ZZZ-Scanner.Next.csproj -c Release -r win-x64 --self-contained false -o ZZZ-Scanner.Next\publish-dpi-fix
```

结果：

- 编译通过，0 errors，0 warnings。
- 旧 `publish` 目录被正在运行的 `ZZZ-Scanner.Next` 进程锁定，未覆盖。
- 修正版发布到 `ZZZ-Scanner.Next/publish-dpi-fix`。
- 修正版包含 PerMonitorV2 DPI 感知和 DWM 物理边界校准。
- 随后关闭旧扫描器实例，已重新发布到 `publish` 和 `publish-dpi-fix` 两个目录。

## 2026-05-19 副属性检测修正验证

问题现象：

- 扫描结果主属性正常，但所有 `副属性` 均为空。

原因：

- 副属性条采样点颜色为 `RGB(22,22,22)`。
- 旧逻辑使用容差 26 判断“是否接近黑色背景”，导致深灰副属性条被当成空区域。

已执行：

```powershell
dotnet build ZZZ-Scanner.sln -c Release
dotnet publish ZZZ-Scanner.Next\ZZZ-Scanner.Next.csproj -c Release -r win-x64 --self-contained false -o ZZZ-Scanner.Next\publish
dotnet publish ZZZ-Scanner.Next\ZZZ-Scanner.Next.csproj -c Release -r win-x64 --self-contained false -o ZZZ-Scanner.Next\publish-dpi-fix
```

结果：

- 编译通过，0 errors，0 warnings。
- 用 `preview-detail-panel.png` 离线验证，ROI 计数为 `12`，包含 4 条副属性的名称和值。

## 2026-05-19 UI 与速度调整验证

已执行：

```powershell
dotnet build ZZZ-Scanner.sln -c Release
dotnet publish ZZZ-Scanner.Next\ZZZ-Scanner.Next.csproj -c Release -r win-x64 --self-contained false -o ZZZ-Scanner.Next\publish
dotnet publish ZZZ-Scanner.Next\ZZZ-Scanner.Next.csproj -c Release -r win-x64 --self-contained false -o ZZZ-Scanner.Next\publish-dpi-fix
```

结果：

- 编译通过，0 errors，0 warnings。
- `publish` 和 `publish-dpi-fix` 均已更新。
- 发布前关闭了正在运行的扫描器进程，未操作游戏进程。

## 2026-05-19 OCR 批处理提速验证

观察：

- 用户测试约 600 个驱动盘耗时过长，约 4 分钟级别。
- 同轮扫描中有 1 个错误：`0299.error.txt`，异常为 `IndexOutOfRangeException`，发生在 OCR 结果清洗阶段。

原因判断：

- 旧 OCR 解码在某个 ROI 识别为空时不会返回占位结果，导致后续字段下标错位或清洗阶段越界。
- 旧错误文件没有记录每个 ROI 的 OCR 文本，因此无法反推出第 299 个具体哪个字段识别为空。

已执行：

```powershell
dotnet build ZZZ-Scanner.sln -c Release
dotnet publish ZZZ-Scanner.Next\ZZZ-Scanner.Next.csproj -c Release -r win-x64 --self-contained false -o ZZZ-Scanner.Next\publish-dpi-fix
dotnet publish ZZZ-Scanner.Next\ZZZ-Scanner.Next.csproj -c Release -r win-x64 --self-contained false -o ZZZ-Scanner.Next\publish
```

结果：

- 编译通过，0 errors，0 warnings。
- `publish` 和 `publish-dpi-fix` 均已更新。
- 发布目录的 `scan_profiles.json` 已包含更快的 `clickDelayMs=35`、`loadPollMs=25`、`wheelDelayMs=260`。

## 2026-05-19 回顶与停止热键验证

已执行：

```powershell
dotnet build ZZZ-Scanner.sln -c Release
dotnet publish ZZZ-Scanner.Next\ZZZ-Scanner.Next.csproj -c Release -r win-x64 --self-contained false -o ZZZ-Scanner.Next\publish
dotnet publish ZZZ-Scanner.Next\ZZZ-Scanner.Next.csproj -c Release -r win-x64 --self-contained false -o ZZZ-Scanner.Next\publish-dpi-fix
```

结果：

- 编译通过，0 errors，0 warnings。
- 发布目录的 `scan_profiles.json` 已包含 `resetToTopWheelTicks=45` 和 `listWheelArea`。
- 未发现正在运行的扫描器进程，发布目录可正常覆盖。

## 2026-05-19 稳定读取修正验证

观察：

- 最新测试中 `export.json` 有 142 条结果，其中 29 条副属性为空。
- `0056.error.txt` 与 `0084.error.txt` 显示 `Rois: 4`，4 个 OCR 区域均低置信度识别为 `1`。

原因判断：

- 快速点击后详情面板尚未稳定，程序只截取了名称、等级、主属性名称和值 4 个区域。
- 副属性 ROI 数量仍依赖颜色检测，加载不稳定或采样误差时会丢失副属性。

已执行：

```powershell
dotnet build ZZZ-Scanner.sln -c Release
dotnet publish ZZZ-Scanner.Next\ZZZ-Scanner.Next.csproj -c Release -r win-x64 --self-contained false -o ZZZ-Scanner.Next\publish
dotnet publish ZZZ-Scanner.Next\ZZZ-Scanner.Next.csproj -c Release -r win-x64 --self-contained false -o ZZZ-Scanner.Next\publish-dpi-fix
```

结果：

- 编译通过，0 errors，0 warnings。
- `publish` 和 `publish-dpi-fix` 均已更新。
- 发布目录的 `scan_profiles.json` 已回调为 `clickDelayMs=60`，并保留批量 OCR 提速。

## 2026-05-19 遍历漏扫修正验证（已废弃方案）

观察：

- 最近两轮扫描无 error，但分别只输出 207、252 条。
- 最后一条分别停在套装的 3 号位附近，数量接近 9 的倍数，说明不是 OCR 中断，而是列表遍历过早结束。

原因判断：

- 当前游戏中一次滚轮不是移动 1 行，而是约 2-3 行。
- 旧算法假设滚轮只移动 1 行，因此只扫描第 3 行，导致每页只读到一部分新内容。

已执行：

```powershell
dotnet build ZZZ-Scanner.sln -c Release
dotnet publish ZZZ-Scanner.Next\ZZZ-Scanner.Next.csproj -c Release -r win-x64 --self-contained false -o ZZZ-Scanner.Next\publish
dotnet publish ZZZ-Scanner.Next\ZZZ-Scanner.Next.csproj -c Release -r win-x64 --self-contained false -o ZZZ-Scanner.Next\publish-dpi-fix
```

结果：

- 编译通过，0 errors，0 warnings。
- `publish` 和 `publish-dpi-fix` 均已更新。
- 遍历逻辑改为可视页行指纹重叠检测。

## 2026-05-19 稳定遍历二次修正验证（已废弃方案）

观察：

- 行指纹重叠检测在大量同套装、同槽位、同等级、同锁定状态的驱动盘上会误判重复行。
- 实测游戏滚轮事件不按 delta 比例移动，`-120` 和 `-15` 都可能按页滚动，不能作为逐行遍历依据。
- 回顶滚轮发得过快时会被游戏丢弃，列表会从中段或末段开始扫描。

已执行：

```powershell
dotnet build ZZZ-Scanner.Next\ZZZ-Scanner.Next.csproj -c Release
dotnet publish ZZZ-Scanner.Next\ZZZ-Scanner.Next.csproj -c Release -r win-x64 --self-contained false -o ZZZ-Scanner.Next\publish
```

直接 GUI 自动化测试：

- `读取上限=45`：导出 45 条，0 error。
- `scan.log` 记录 `Reset reached top`，并 OCR 到 `驱动仓库【614/3000】 => 614`。
- 前 5 条重新回到截图中的 `流光咏叹` 开头，确认回顶有效。
- `读取上限=270`：导出 270 条，0 error。
- 270 条测试越过原先常停的 207/252 区间，日志到达 `Batch 28` 后因读取上限正常结束。

## 2026-05-19 原项目遍历机制迁移验证

观察：

- 用户实测发现第 4 行之后滚动条拖拽会导致横向扫描过程中列表继续移动。
- 方向键和 WASD 不会移动驱动盘选中框，不能用键盘导航代替鼠标。
- 对照旧项目 `ZZZ-Scanner/Helpers/GameHelper.cs` 后确认，旧项目通过固定扫描可视第 3 行来翻页，滚动参数为 `MouseWheel(-120)`，等待 500ms。

已执行：

```powershell
dotnet build ZZZ-Scanner.Next\ZZZ-Scanner.Next.csproj -c Release
dotnet publish ZZZ-Scanner.Next\ZZZ-Scanner.Next.csproj -c Release -r win-x64 --self-contained false -o ZZZ-Scanner.Next\publish
```

直接 GUI 自动化测试：

- `读取上限=54`：导出 54 条，0 error。
- 日志显示 `Traversal: legacy third-row mode`。
- 实际顺序为可视第 1 行、可视第 2 行、可视第 3 行，然后多次继续扫描可视第 3 行；未再在滚动过程中扫描第 4 行。
- 日志包含 `Scroll: legacy third-row wheel after pass 3, delta=-120`。
- 测试输出目录：`publish\Scans\2026-05-20-00-05-27`。

## 2026-05-26 YAS 风格稳定扫描重构验证

已执行：

```powershell
dotnet build ZZZ-Scanner.Next\ZZZ-Scanner.Next.csproj -c Release
dotnet build ZZZ-Scanner.sln -c Release
dotnet publish ZZZ-Scanner.Next\ZZZ-Scanner.Next.csproj -c Release -r win-x64 --self-contained false -o ZZZ-Scanner.Next\publish
dotnet publish ZZZ-Scanner.Next\ZZZ-Scanner.Next.csproj -c Release -r win-x64 --self-contained false -o ZZZ-Scanner.Next\publish-dpi-fix
```

当前结果：

- 编译通过，0 errors，0 warnings。
- 解决方案编译通过，0 errors，0 warnings。
- `publish` 和 `publish-dpi-fix` 均已更新。
- 发布目录的 `scan_profiles.json` 已包含 `CalibratedPage`、`listGridRect`、`rowAlignProbeRect`、`panelChangeProbeRect` 和滚动校准参数。
- 初次静态验证时未检测到 `ZenlessZoneZero` 进程；随后游戏窗口恢复可用，实机结果见下一节。

## 2026-05-26 YAS 风格稳定扫描重构实机验证

已执行：

```powershell
dotnet build ZZZ-Scanner.Next\ZZZ-Scanner.Next.csproj -c Release
dotnet publish ZZZ-Scanner.Next\ZZZ-Scanner.Next.csproj -c Release -r win-x64 --self-contained false -o ZZZ-Scanner.Next\publish
dotnet publish ZZZ-Scanner.Next\ZZZ-Scanner.Next.csproj -c Release -r win-x64 --self-contained false -o ZZZ-Scanner.Next\publish-dpi-fix
```

直接 GUI 自动化测试：

- `读取上限=54`，遍历模式 `CalibratedPage`。
- 导出 54 条，0 error。
- `scan.log` 记录 `Traversal: calibrated-page`。
- 前两次翻页日志显示 `Scroll one row: ticks=1`，平均 tick 保持在 `1.00`。
- 详情面板 checksum 在部分条目上没有跨过阈值，因此走了 `accepted stable panel as fallback`，但没有影响导出结果。
- 首条和末条分别是 `流光咏叹`、`月光骑士颂`。
- 测试输出目录：`publish\Scans\2026-05-26-17-51-07`。

待游戏窗口可用后的实机验收：

- 从列表中部开始，程序必须先回顶；前几条结果应回到顶部驱动盘。
- `读取上限=54`：导出 54 条，0 error，`scan.log` 显示 `Traversal: safe-band viewport`、`VIEWPORT_STATE` 和 `ROW_SCROLL_*` 事件。
- `读取上限=270`：越过历史 200 多条提前停止区间，无乱行、无连续重复熔断。
- `读取上限=0` 且 S/A/B 全选：访问数量应到达仓库 OCR 数量或计算尾行末尾。
- 只选 S：`Visited` 仍遍历全仓库，导出只包含 S。
- 扫描中按 `Ctrl+Shift+C`：GUI 正常取消，队列收尾，写出已有结果。

## 2026-05-26 安全带扫描验收

重点验证绝区零边缘补位规则：

- 从列表中部启动，程序先回顶，首屏只允许点击视觉第 1、2、3 行，其中视觉第 2 行只允许出现在 `visibleTopLogicalRow=1` 且 `logicalRow=2` 的顶部边界。
- 中间状态的 `CELL_CLICK` 必须固定为视觉第 3 行，不得出现视觉第 1、2、4 行；若代码路径试图点击，必须先写 `EDGE_CLICK_BLOCKED` 并停止。
- 每次向下推进允许多个小 `ROW_SCROLL_TICK`，但只能在 `ROW_SCROLL_VERIFY` 确认推进一行后写 `ROW_SCROLL_DONE`。
- 到达底部后允许点击视觉第 4 行，以读取最后一行和尾行列数。
- `MaxItems=270` 或更高时，日志中的 `visibleTopLogicalRow` 应单调递增，不得出现前后反复跳动。

## 2026-05-26 OCR 并行提速验收

- GUI 中 `OCR线程（0=自动）` 默认为 0；日志首行应显示 `OcrWorkers`、`OcrBatchSize`、`OcrQueueCapacity`。
- `MaxItems=54`：导出 54 条，0 error，日志显示多个 `OCR worker ... started/stopped`。
- `MaxItems=270`：截图采集结束后 GUI 可显示“后台 OCR 正在收尾”，最终 `export.json` 序号仍连续递增。
- 将 OCR 线程手动设为 1：结果应与自动模式一致，用于排查多线程环境问题。

## 2026-05-26 点击节奏与 GUI 表格验收

- 扫描日志中 `Probe` 应出现在 `CELL_CLICK` 之前；过滤掉的品质不应出现对应 `CELL_CLICK`。
- 全品质扫描时应继续等待详情面板稳定，不应新增副属性缺失。
- GUI 表格新增结果后应自动滚到最后一行，当前选中行应为最新识别结果。

## 2026-06-25 1.0.2 提速验收

基准目录：

- baseline：`publish 1.0.1\Scans\2026-06-25-21-39-06`
- 新版本发布目录：`publish 1.0.2`

发布命令：

```powershell
dotnet publish -c Release -r win-x64 --self-contained true -o "publish 1.0.2"
```

固定实机测试：

- 使用同一背包位置，`读取上限=120`，品质保持与 baseline 一致，优先测试默认 OCR 参数：`OcrBatchSize=1`、`OCR线程=0` 自动 worker。
- 每轮保留 `scan.log`、`ocr_diagnostics.csv`、`resource.csv`、`export.json`。
- 自动实机测试可直接运行：

```powershell
.\publish 1.0.2\ZZZ-Scanner.Next.exe --scan-once --max-items 120
```

- `--scan-once` 结束后会写出 `scan-once-result.json`；若需要测试 OCR 矩阵，可追加 `--ocr-workers`、`--ocr-batch`、`--ocr-queue`、`--ocr-intra-op`。
- 对每轮结果运行：

```powershell
.\publish 1.0.2\ZZZ-Scanner.Next.exe --scan-benchmark "<new-scan-dir>" "publish 1.0.1\Scans\2026-06-25-21-39-06"
```

通过条件：

- `acceptance.no_incomplete_roi=pass`，`acceptance.no_error_files=pass`。
- `acceptance.export_consistency=pass`；如果扫描被手动取消且没有 `export.json`，只作为中途性能样本，不作为完整验收。
- `acceptance.no_unsafe_visual_row2=pass`；`unsafe_visual_row2_clicks` 必须为 0。
- `ocr_total_ms_per_item_avg` 不得高于 baseline；吞吐提升主要看 `queued_per_sec`、`completed_per_sec` 和 `acceptance.backlog_not_saturated`。
- `fallback_rate_percent` 不异常上升，`Probe fullScan=False` 应成为常态；若 `fullScan=True` 频繁出现，需要回查品质采样点。
- `ROW_SCROLL_VERIFY` 仍必须成功，不能用滚动错行换速度；默认单向严格模式下要求 `row_scroll_overshot_count=0`、`row_scroll_recovery_accepted_count=0`。若出现 `ROW_SCROLL_STRICT_STOP` 或 `ROW_SCROLL_OVERSHOT`，本轮只作为风险样本，不能作为默认参数通过依据。
- `CELL_CLICK` / `CELL_TIMING` 中 `visualRow=2` 只允许出现在顶部边界 `logicalRow=2, visibleTopLogicalRow=1, state=Top`；中途出现即判为重复读取风险。

## 2026-06-26 1.0.3 重叠签名扫描验收

发布目录：

- `publish 1.0.3`

发布命令：

```powershell
dotnet publish -c Release -r win-x64 --self-contained true -o "publish 1.0.3"
```

正式实机测试：

```powershell
.\publish 1.0.3\ZZZ-Scanner.Next.exe --scan-once --max-items 120
.\publish 1.0.3\ZZZ-Scanner.Next.exe --scan-benchmark "publish 1.0.3\Scans\2026-06-26-18-53-09" "publish 1.0.2\Scans\2026-06-26-17-52-45"
```

结果摘要：

- `Success=True`，`Visited=120`，`Queued=120`，`Completed=120`，`Failed=0`。
- `current.traversal=overlap-signature-page`。
- `queued_per_sec=2.682`，`completed_per_sec=2.682`，`duration_seconds=44.737`。
- `min_visible_rois=12`，`incomplete_roi=0`，`export_items=120`，`export_matches_completed=True`。
- `overlap_viewport_count=12`，`overlap_row_scanned_count=13`，`overlap_scroll_accepted_count=11`。
- `unsafe_visual_row2_clicks=0`，`row_scroll_overshot_count=0`，`row_scroll_recovery_accepted_count=0`，`row_scroll_strict_stop_count=0`。
- `acceptance.no_incomplete_roi=pass`，`acceptance.no_error_files=pass`，`acceptance.export_consistency=pass`，`acceptance.no_unsafe_visual_row2=pass`，`acceptance.overlap_rows_complete=pass`，`acceptance.strict_one_way_scroll=pass`。

额外压力样本：

- 使用临时目录 `publish 1.0.3-stress` 手动放大 `scrollTickDelta=-60` 和 `scrollTickDelta=-120` 各跑一次 `MaxItems=120`，两次均成功导出 120 条。
- 当前游戏状态下压力样本仍没有复现真实“两行越滚”，日志中的 `OVERLAP_SCROLL_ACCEPTED` 仍主要为 `rowsAdvanced=1`。因此 1.0.3 已验证正常单向路径和重叠页覆盖，但“两行越滚后视觉第 2 行补扫”仍需等实机偶发场景再次验证。

## 2026-06-27 1.0.14 Fast OCR 辅助识别验证

离线命令：

```powershell
.\publish 1.0.14\ZZZ-Scanner.Next.exe --ocr-shadow-analyze "<shadow-scan-dir>" --build-fast-index "<index.json>"
.\publish 1.0.14\ZZZ-Scanner.Next.exe --ocr-fast-eval "<index.json>" "<shadow-scan-dir>"
.\publish 1.0.14\ZZZ-Scanner.Next.exe --ocr-fast-cross-validate "<shadow-parent>"
```

实机命令：

```powershell
.\publish 1.0.14\ZZZ-Scanner.Next.exe --scan-once --max-items 30
.\publish 1.0.14\ZZZ-Scanner.Next.exe --scan-once --max-items 30 --ocr-fast-shadow --ocr-fast-index "<index.json>"
.\publish 1.0.14\ZZZ-Scanner.Next.exe --scan-once --max-items 120 --ocr-fast-assist --ocr-fast-index "<index.json>"
```

验收重点：

- `--ocr-fast-eval` 必须写出 `ocr_fast_eval.csv`，并逐字段输出 `false_accepts`、`accept_rate`、`match_rate`。
- `--ocr-fast-assist` 必须写出 `ocr_fast_assist.csv`；`source=fast` 的 ROI 直接进入清洗，`source=ppocr/fallback/rejected` 必须回退 PP-OCR。
- `ocr_diagnostics.csv` 中 `ppocr_roi_count` 应低于原固定 12 ROI；`fast_accepted_count + ppocr_roi_count` 应能解释每个盘的 12 个字段来源。
- 正式验收仍以 `scan-benchmark` 的 `acceptance.no_incomplete_roi`、`acceptance.no_error_files`、`acceptance.export_consistency`、`acceptance.no_export_duplicates` 为准。

## 2026-06-27 1.0.15 Fast OCR 自动校准与 v3 特征

离线命令：

```powershell
.\publish 1.0.15\ZZZ-Scanner.Next.exe --scan-once --max-items 120 --ocr-shadow-dataset
.\publish 1.0.15\ZZZ-Scanner.Next.exe --scan-once --max-items 120 --ocr-shadow-dataset
.\publish 1.0.15\ZZZ-Scanner.Next.exe --scan-once --max-items 120 --ocr-shadow-dataset
.\publish 1.0.15\ZZZ-Scanner.Next.exe --ocr-fast-calibrate "<shadow-parent>" --output "<index.json>"
.\publish 1.0.15\ZZZ-Scanner.Next.exe --ocr-fast-cross-validate "<shadow-parent>"
.\publish 1.0.15\ZZZ-Scanner.Next.exe --ocr-fast-eval "<index.json>" "<shadow-parent>"
```

实机命令：

```powershell
.\publish 1.0.15\ZZZ-Scanner.Next.exe --scan-once --max-items 30
.\publish 1.0.15\ZZZ-Scanner.Next.exe --scan-once --max-items 30 --ocr-fast-shadow --ocr-fast-index "<index.json>"
.\publish 1.0.15\ZZZ-Scanner.Next.exe --scan-once --max-items 120 --ocr-fast-assist --ocr-fast-index "<index.json>"
.\publish 1.0.15\ZZZ-Scanner.Next.exe --scan-benchmark "<assist-scan-dir>" "<default-scan-dir>"
```

验收重点：

- `ocr_fast_templates.json` 新索引应为 `Version=3`、`Feature=ahash-dhash-16x16-v3`；旧 v1/v2 index 必须仍可被 `--ocr-fast-eval` 读取。
- `--ocr-fast-calibrate` 必须输出 `ocr_fast_eval.csv`、`ocr_fast_confusion.csv`、`ocr_fast_calibration.csv`；少于两轮 shadow 数据时必须保持所有字段 `AssistEnabled=false`。
- 字段进入 assist 的门槛是 cross-run `false_accepts=0`；`name` 还需要 `accept_rate>=0.95`，否则保持禁用。
- `--scan-benchmark` 必须输出 `fast_accepted_per_item`、`fast_rejected_per_item`、`ppocr_roi_per_item`、`fast_match_ms_per_item`。
- 正式推荐 assist 前，`MaxItems=120` 需满足 `Failed=0`、`IncompleteRoi=0`、重复导出 0、导出数量与日志一致，并且 `ppocr_roi_per_item` 平均降到 5-6 左右或 OCR 单件耗时下降至少 30%。

已完成的工程烟测：

- `dotnet build -c Release`：0 warning / 0 error。
- 用 `publish 1.0.12\Scans\2026-06-27-19-36-56` 的 5 件 shadow 样本构建 v3 index：`templates=23`、`fields=7`、`labels=18`。
- 单轮 shadow 校准会生成安全禁用 index，所有字段 `calibrated_assist=false`，符合“少于两轮不启用”的规则。
- 复制同一小样本做双折烟测时，`--ocr-fast-cross-validate` 与 `--ocr-fast-calibrate` 均能完成并写出三类 CSV；该结果只证明命令链路可用，不作为真实准确率依据。

真实 120 件验证：

- 采集 3 轮 `MaxItems=120 --ocr-shadow-dataset`：`2026-06-27-21-42-55`、`2026-06-27-21-44-25`、`2026-06-27-21-45-53`，三轮均 `Completed=120`、`Failed=0`。
- 校准索引：`Version=3`、`Feature=ahash-dhash-16x16-v3`；启用 `level/mainStat/subStat1/subStat2/subStat3`，`name` 因 `accept_rate=0.275` 禁用，`subStat4` 因 `accept_rate=0.008333` 禁用。
- assist 实机验证目录：`publish 1.0.15\Scans\2026-06-27-21-53-23`，对比 baseline `2026-06-27-21-45-53`。
- assist 结果：`Completed=120`、`Failed=0`、`IncompleteRoi=0`、重复导出 0、`export_matches_completed=True`。
- 性能结果：`completed_per_sec` 从 `1.944` 升到 `2.828`；`ocr_total_ms_per_item_avg` 从 `926.617ms` 降到 `271.143ms`，下降 `70.738%`；`ppocr_roi_per_item_avg` 从 `12.000` 降到 `7.000`；`fast_accepted_per_item_avg=5.000`；OCR backlog max 从 `32` 降到 `2`。
- 普通默认验证目录：`publish 1.0.15\Scans\2026-06-27-21-55-11`，`MaxItems=30`，`Completed=30`、`Failed=0`、`ppocr_roi_per_item_avg=12.000`、关键 acceptance 均 pass。

## 2026-06-27 1.0.16 Fast Mode 与采集端拆解

离线命令：

```powershell
.\publish 1.0.16\ZZZ-Scanner.Next.exe --ocr-fast-calibrate "tmp-fast-1.0.15\real-shadow-120" --output "tmp-fast-1.0.16\calibrated\ocr_fast_templates.json"
.\publish 1.0.16\ZZZ-Scanner.Next.exe --ocr-fast-cross-validate "tmp-fast-1.0.15\real-shadow-120"
.\publish 1.0.16\ZZZ-Scanner.Next.exe --ocr-fast-feature-eval "tmp-fast-1.0.15\real-shadow-120"
.\publish 1.0.16\ZZZ-Scanner.Next.exe --ocr-fast-calibrate "tmp-fast-1.0.15\real-shadow-120" --output "tmp-fast-1.0.16\calibrated-v4\ocr_fast_templates.json" --feature v4
```

实机命令：

```powershell
.\publish 1.0.16\ZZZ-Scanner.Next.exe --scan-once --max-items 30
.\publish 1.0.16\ZZZ-Scanner.Next.exe --scan-once --max-items 30 --fast-mode
.\publish 1.0.16\ZZZ-Scanner.Next.exe --scan-once --max-items 120 --fast-mode
.\publish 1.0.16\ZZZ-Scanner.Next.exe --scan-benchmark "publish 1.0.16\Scans\2026-06-27-23-02-38" "publish 1.0.15\Scans\2026-06-27-21-53-23"
```

已完成验证：

- `dotnet build -c Release`：0 warning / 0 error。
- `publish 1.0.16` 已新建并包含 `ZZZ背包驱动盘-16比9-fast`，旧 `publish 1.0.15` 未覆盖。
- 普通默认验证目录：`publish 1.0.16\Scans\2026-06-27-22-43-27`，`MaxItems=30`，`Completed=30`、`Failed=0`、`IncompleteRoi=0`、重复导出 0。
- v3 fast profile 验证目录：`publish 1.0.16\Scans\2026-06-27-22-45-38`，`MaxItems=120 --fast-mode`，`Completed=120`、`Failed=0`、关键 acceptance 全 pass，`completed_per_sec=3.133`。
- v4 feature eval：`name` 为 `false_accepts=0`、`accept_rate=0.875`，低于 0.95，继续禁用；`subStat4` 为 `false_accepts=0`、`accept_rate=1.000`，允许进入 assist。
- 最终 v4 fast 验证目录：`publish 1.0.16\Scans\2026-06-27-23-02-38`，`Completed=120`、`Failed=0`、`IncompleteRoi=0`、重复导出 0、`strict_one_way_scroll=pass`、`overlap_rows_complete=pass`。
- 最终性能：`completed_per_sec=3.144`，相对 1.0.15 assist `2.828` 提升 `11.155%`；`ppocr_roi_per_item_avg=6.000`，`ocr_total_ms_per_item_avg=102.069ms`，`ocr_backlog_max=1`。
- 未达到 `3.3/s` 或 `+15%` 的目标；`capture_limited=true`，后续提速应优先做截图/面板探针优化，而不是继续压 OCR。

## 2026-06-28 1.0.17 DXGI 截图后端与采集端诊断

构建与离线命令：

```powershell
dotnet build -c Release
.\publish 1.0.17\ZZZ-Scanner.Next.exe --ocr-fast-cross-validate "tmp-fast-1.0.15\real-shadow-120"
.\publish 1.0.17\ZZZ-Scanner.Next.exe --ocr-fast-feature-eval "tmp-fast-1.0.15\real-shadow-120"
```

实机命令：

```powershell
.\publish 1.0.17\ZZZ-Scanner.Next.exe --scan-once --max-items 30
.\publish 1.0.17\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode gdi --max-items 120
.\publish 1.0.17\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --max-items 30
.\publish 1.0.17\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --max-items 120
.\publish 1.0.17\ZZZ-Scanner.Next.exe --scan-benchmark "publish 1.0.17\Scans\2026-06-28-01-28-45" "publish 1.0.16\Scans\2026-06-27-23-02-38"
```

已完成验证：

- `dotnet build -c Release`：0 warning / 0 error。
- `publish 1.0.17` 已新建；旧 `publish 1.0.16` 未覆盖。
- Fast OCR 离线复核：v4 `name` 为 `false_accepts=0`、`accept_rate=0.875`，继续禁用；`subStat4` 为 `false_accepts=0`、`accept_rate=1.000`，继续允许 assist。
- 普通默认验证目录：`publish 1.0.17\Scans\2026-06-28-01-16-36`，`MaxItems=30`，`Completed=30`、`Failed=0`、`IncompleteRoi=0`、重复导出 0。
- GDI fast 验证目录：`publish 1.0.17\Scans\2026-06-28-01-17-31`，`MaxItems=120 --fast-mode --capture-mode gdi`，`Completed=120`、`Failed=0`、`IncompleteRoi=0`、重复导出 0、关键 acceptance 全 pass。
- GDI fast 性能：`completed_per_sec=3.320`，相对 1.0.16 的 `3.144` 提升 `5.617%`；`after_scroll_click_ms_avg=811.545`，`scroll_ms_avg=424.364`，`capture_ms_avg=57.915`。
- DXGI 30 件验证目录：`publish 1.0.17\Scans\2026-06-28-01-24-23`，`Completed=30`、`Failed=0`、`IncompleteRoi=0`、重复导出 0，且未发生 GDI fallback。
- DXGI 最终 120 件验证目录：`publish 1.0.17\Scans\2026-06-28-01-28-45`，`Completed=120`、`Failed=0`、`IncompleteRoi=0`、重复导出 0、`strict_one_way_scroll=pass`、`overlap_rows_complete=pass`，且未发生 GDI fallback。
- DXGI 最终性能：`completed_per_sec=3.467`，相对 1.0.16 提升 `10.286%`；`capture_cell_timing_per_sec=3.483`，`panel_wait_ms_avg=158.184`，`after_scroll_click_ms_avg=771.455`，`scroll_ms_avg=430.909`。
- 采集端分解：`capture_ms_avg=21.177`、`frame_loop_ms_avg=23.492`、`scroll_list_stable_ms_avg=349.227`、`row_signature_ms_avg=11.082`；OCR 仍健康，`ocr_total_ms_per_item_avg=96.177`、`ocr_backlog_max=1`、`ppocr_roi_per_item_avg=6.000`。
- 一轮更激进的 DXGI 120 件扫描目录 `publish 1.0.17\Scans\2026-06-28-01-25-25` 达到 `completed_per_sec=4.213`，但出现重复导出，`acceptance.no_export_duplicates=fail`，因此不作为验收结果。最终版本给 DXGI 面板接受增加安全下限后重复消失。
- 本轮未达到 `completed_per_sec>=3.6` 或 `+15%` 接受目标；DXGI 保持显式实验选项，不默认绑定到 `--fast-mode`。

## 2026-06-28 1.0.18 本轮自适应面板状态机与 OCR 背压

构建与发布命令：

```powershell
dotnet build -c Release
dotnet publish -c Release -r win-x64 --self-contained true -o "publish 1.0.18"
```

实机命令：

```powershell
.\publish 1.0.18\ZZZ-Scanner.Next.exe --scan-once --max-items 30
.\publish 1.0.18\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode gdi --max-items 120
.\publish 1.0.18\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --max-items 30
.\publish 1.0.18\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --max-items 120
.\publish 1.0.18\ZZZ-Scanner.Next.exe --scan-once --adaptive-timing --capture-mode gdi --max-items 30 --ocr-workers 1 --ocr-batch 1 --ocr-intra-op 1 --ocr-queue 4
.\publish 1.0.18\ZZZ-Scanner.Next.exe --scan-benchmark "publish 1.0.18\Scans\2026-06-28-02-24-55" "publish 1.0.17\Scans\2026-06-28-01-28-45"
```

已完成验证：

- `dotnet build -c Release`：0 warning / 0 error。
- `publish 1.0.18` 已新建；旧 `publish 1.0.17` 和更早版本未覆盖。
- 普通默认验证目录：`publish 1.0.18\Scans\2026-06-28-02-21-18`，`MaxItems=30`，`Completed=30`、`Failed=0`、`IncompleteRoi=0`、重复导出 0、关键 acceptance 全 pass；`completed_per_sec=1.823`。
- GDI fast 验证目录：`publish 1.0.18\Scans\2026-06-28-02-22-28`，`MaxItems=120 --fast-mode --capture-mode gdi`，`Completed=120`、`Failed=0`、`IncompleteRoi=0`、重复导出 0、关键 acceptance 全 pass；`completed_per_sec=3.014`，低于 1.0.17 GDI 的 `3.320`。
- DXGI 30 件验证目录：`publish 1.0.18\Scans\2026-06-28-02-23-59`，`Completed=30`、`Failed=0`、`IncompleteRoi=0`、重复导出 0、关键 acceptance 全 pass，且未发生 GDI fallback；`completed_per_sec=2.587`。
- DXGI 120 件验证目录：`publish 1.0.18\Scans\2026-06-28-02-24-55`，`Completed=120`、`Failed=0`、`IncompleteRoi=0`、重复导出 0、`strict_one_way_scroll=pass`、`overlap_rows_complete=pass`，且未发生 GDI fallback。
- DXGI 120 件性能：`completed_per_sec=3.146`，低于 1.0.17 DXGI baseline `3.467`；`panel_wait_ms_avg=195.508`、`capture_ms_avg=26.088`、`ocr_backlog_max=1`、`adaptive_throttle_ms_avg=0`、`ocr_backlog_before_enqueue_avg=0`。
- 慢 OCR/小队列背压验证目录：`publish 1.0.18\Scans\2026-06-28-02-30-40`，命令追加 `--adaptive-timing --ocr-workers 1 --ocr-batch 1 --ocr-intra-op 1 --ocr-queue 4`，`Completed=30`、`Failed=0`、`IncompleteRoi=0`、重复导出 0。
- 背压验证结果：`ocr_backlog_before_enqueue_max=4`、`ocr_backlog_max=5`，日志出现 `ADAPTIVE_OCR_THROTTLE`，采集前延迟从 `25ms` 逐步升到 `300ms`；`adaptive_throttle_ms_avg=204.167`、`adaptive_throttle_ms_max=300`。在这个刻意压小队列的场景下 `backlog_not_saturated=risk` 属于预期压力信号，但扫描仍未崩溃、未漏 ROI、未重复导出。
- 1.0.18 是稳定性与跨设备适配性加固版：面板接受从“时间到/可读”收紧为“看到变化 + 至少稳定一帧或 DXGI 两帧 + 12 个 ROI 全部可见”，且未看到变化时不再 fallback 复用旧面板。这个安全边界会牺牲一部分极限速度，但能降低旧面板重复和慢机器抢跑风险。

## 2026-06-28 1.0.19 稳定边界内的采集端提速

构建与发布命令：

```powershell
dotnet build -c Release
dotnet publish -c Release -r win-x64 --self-contained true -o "publish 1.0.19"
```

实机命令：

```powershell
.\publish 1.0.19\ZZZ-Scanner.Next.exe --scan-once --max-items 30
.\publish 1.0.19\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode gdi --max-items 120
.\publish 1.0.19\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --max-items 120
.\publish 1.0.19\ZZZ-Scanner.Next.exe --scan-benchmark "publish 1.0.19\Scans\2026-06-28-03-02-41" "publish 1.0.18\Scans\2026-06-28-02-24-55"
```

已完成验证：

- `dotnet build -c Release`：0 warning / 0 error。
- `publish 1.0.19` 已新建；旧 `publish 1.0.18` 和更早版本未覆盖。
- 普通默认验证目录：`publish 1.0.19\Scans\2026-06-28-03-04-15`，`MaxItems=30`，`Completed=30`、`Failed=0`、`IncompleteRoi=0`、重复导出 0、关键 acceptance 全 pass；`completed_per_sec=1.821`。
- GDI fast 验证目录：`publish 1.0.19\Scans\2026-06-28-03-05-08`，`MaxItems=120 --fast-mode --capture-mode gdi`，`Completed=120`、`Failed=0`、`IncompleteRoi=0`、重复导出 0、关键 acceptance 全 pass；`completed_per_sec=3.054`，相对 1.0.18 GDI `3.014` 小幅提升。
- DXGI fast 最终验证目录：`publish 1.0.19\Scans\2026-06-28-03-02-41`，`MaxItems=120 --fast-mode --capture-mode dxgi`，`Completed=120`、`Failed=0`、`IncompleteRoi=0`、重复导出 0、`strict_one_way_scroll=pass`、`overlap_rows_complete=pass`，且未发生 GDI fallback。
- DXGI fast 最终性能：`completed_per_sec=3.410`，相对 1.0.18 DXGI `3.146` 提升约 `8.4%`；`panel_wait_ms_avg=162.678`、`scroll_ms_avg=339.182`、`after_scroll_click_ms_avg=686.455`、`ocr_backlog_max=1`。
- 对比 1.0.17 DXGI baseline `3.467/s`，1.0.19 仍略慢；原因是继续保留 1.0.18 的旧面板拒绝、12 ROI 完整和 OCR 背压策略。1.0.17 中曾出现 `4.213/s` 但重复导出的激进路径仍不可接受。
- 本轮尝试过两个回退实验：DXGI 取消 probe-only 后 30 件速度降到 `2.684/s`；warmup 后把固定 settle 从 30ms 降到 10ms 后 30 件速度降到 `2.758/s`。两者均未进入最终发布候选。

## 2026-06-28 1.0.20 DXGI Raw Frame 实验与并发目录修复

构建与发布命令：

```powershell
dotnet build -c Release
dotnet publish -c Release -r win-x64 --self-contained true -o "publish 1.0.20"
```

实机命令：

```powershell
.\publish 1.0.20\ZZZ-Scanner.Next.exe --scan-once --max-items 30
.\publish 1.0.20\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode gdi --max-items 120
.\publish 1.0.20\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --max-items 120
.\publish 1.0.20\ZZZ-Scanner.Next.exe --scan-once --capture-mode dxgi --adaptive-timing --low-speed-ocr --ocr-workers 1 --ocr-batch 1 --ocr-intra-op 1 --ocr-queue 4 --max-items 30
.\publish 1.0.20\ZZZ-Scanner.Next.exe --scan-benchmark "publish 1.0.20\Scans\2026-06-28-15-47-04-018-p75e8-c80c" "publish 1.0.19\Scans\2026-06-28-03-02-41"
```

已完成验证：

- `dotnet build -c Release`：0 warning / 0 error。
- `publish 1.0.20` 已新建；旧 `publish 1.0.19` 和更早版本未覆盖。
- 根目录 `publish 1.0.20\scan-once-result.json` 不存在；`scan-once-result.json` 只写入各自扫描目录。扫描目录名已包含毫秒、process id 和短随机后缀，例如 `2026-06-28-15-47-04-018-p75e8-c80c`。
- 普通默认验证目录：`publish 1.0.20\Scans\2026-06-28-15-57-06-340-p7444-74dc`，`MaxItems=30`，`Completed=30`、`Failed=0`、`IncompleteRoi=0`、重复导出 0、关键 acceptance 全 pass；`completed_per_sec=2.249`。
- GDI fast 验证目录：`publish 1.0.20\Scans\2026-06-28-15-48-51-387-p4d10-caf9`，`MaxItems=120 --fast-mode --capture-mode gdi`，`Completed=120`、`Failed=0`、`IncompleteRoi=0`、重复导出 0、关键 acceptance 全 pass；`completed_per_sec=3.081`，相对 1.0.19 GDI `3.054/s` 小幅提升。
- DXGI fast 最终验证目录：`publish 1.0.20\Scans\2026-06-28-15-47-04-018-p75e8-c80c`，`MaxItems=120 --fast-mode --capture-mode dxgi`，`Completed=120`、`Failed=0`、`IncompleteRoi=0`、重复导出 0、`strict_one_way_scroll=pass`、`overlap_rows_complete=pass`。
- DXGI fast 最终性能：`completed_per_sec=3.406`，基本持平 1.0.19 DXGI `3.410/s`；`frame_to_bitmap_ms_avg=0.002`、`bitmap_created_count_avg=1.000`、`ocr_total_ms_per_item_avg=86.273`、`ocr_backlog_max=1`。
- DXGI raw BGRA 路径已实现但未作为默认启用。本机 raw frame 验证曾触发 Desktop Duplication `ReleaseFrame/Unmap` 与 access lost 类异常，因此 1.0.20 默认 DXGI 记录为 `captureFrameBackend=bitmap-fallback`；raw 路径仅保留给后续显式实验。
- 慢 OCR 压力验证目录：`publish 1.0.20\Scans\2026-06-28-15-54-58-745-p67bc-f7a6`，命令关闭 Fast OCR 并使用 `--low-speed-ocr --ocr-workers 1 --ocr-batch 1 --ocr-intra-op 1 --ocr-queue 4`。结果 `Completed=30`、`Failed=0`、`IncompleteRoi=0`、重复导出 0。
- 背压验证结果：`ocr_backlog_before_enqueue_max=5`、`ocr_backlog_max=6`，`adaptiveThrottleMs_avg=205ms`、`adaptiveThrottleMs_max=300ms`，采集自动降速；`backlog_not_saturated=risk` 是刻意压小队列下的压力信号，正确性验收仍通过。

## 2026-06-28 1.0.21 采集捷径验证与安全收口

构建与发布命令：

```powershell
dotnet build -c Release
dotnet publish -c Release -r win-x64 --self-contained true -o "publish 1.0.21"
```

实机命令：

```powershell
.\publish 1.0.21\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --max-items 30
.\publish 1.0.21\ZZZ-Scanner.Next.exe --scan-once --fast-mode --capture-mode dxgi --max-items 120
.\publish 1.0.21\ZZZ-Scanner.Next.exe --scan-benchmark "publish 1.0.21\Scans\2026-06-28-20-16-04-105-p7a74-96e8" "publish 1.0.20\Scans\2026-06-28-15-47-04-018-p75e8-c80c"
```

已完成验证：

- `dotnet build -c Release`：0 warning / 0 error。
- `publish 1.0.21` 已新建；旧 `publish 1.0.20` 和更早版本未覆盖。
- 30 件 smoke 目录：`publish 1.0.21\Scans\2026-06-28-20-10-44-479-p515c-4cfc`，`Completed=30`、`Failed=0`、`IncompleteRoi=0`、重复导出 0，关键 acceptance 全 pass。
- 最终 120 件验收目录：`publish 1.0.21\Scans\2026-06-28-20-16-04-105-p7a74-96e8`，`Completed=120`、`Failed=0`、`IncompleteRoi=0`、重复导出 0，关键 acceptance 全 pass。
- 最终 120 件性能：`completed_per_sec=3.221`，低于 1.0.20 DXGI fast `3.406/s`；`panel_wait_ms_avg=187.946`、`scroll_ms_avg=244.727`、`ocr_total_ms_per_item_avg=94.097`、`quick_accept_count=0`。
- 验收日志记录 `captureFrameBackend=bitmap-fallback`，benchmark 记录 `quick_accept_count=0`，确认不安全实验未作为默认路径启用。

失败实验记录：

- 激进 quick panel accept：目录 `publish 1.0.21\Scans\2026-06-28-19-36-55-111-p6974-a56c`，`completed_per_sec=3.549`，但 `export_duplicate_groups=13`、`export_duplicate_items=26`，拒绝作为默认。
- 保守 quick panel accept：目录 `publish 1.0.21\Scans\2026-06-28-19-49-27-448-p54f4-659e`，重复为 0，但 `completed_per_sec=2.973`，低于 1.0.20 DXGI fast `3.406/s`，拒绝作为默认。
- DXGI raw frame 缓存复用：目录 `publish 1.0.21\Scans\2026-06-28-20-02-06-763-p3e48-ebeb`，30 件即出现重复导出 2 件，已撤回。
- 单点品质采样替代 73x73 小截图：目录 `publish 1.0.21\Scans\2026-06-28-20-08-46-723-p84c8-c519`，验收通过但速度退化，已撤回。

结论：

- 1.0.21 不作为速度提升发布，作为采集端诊断和安全边界收口发布。
- 下一波提速应优先做字段级稳定判定，避免用旧帧复用或跳过稳定帧来换速度。
