# 2.0.2 调研与证据底稿

[总览](README.md) · [架构](architecture.md) · [验收方法](verification.md#truth)

2026-12-27 汇总。以下四组材料分别支持故障定位、历史边界、设计候选和可观测性判断。它们没有提供新版本的正确率或提速结论。

<a id="incident"></a>
## E01　用户在第 27 件之后停机

用户报告一个账号可扫、另一个中断。仅收到失败号的一次扫描日志。下表按原附件的行号提取，已去除路径、进程标识及其他无关字段。

| 日志行 | 可复查的观测 | 能说明什么 |
| --- | --- | --- |
| 1–10 | Scanner 2.0.1，1600×900，DPI 144，本地 DXGI 原始帧，锚点 Verify，滚动 Safe，S 级，遇到非 15 级停止，快速模式请求开启 | 不满足 2.0.1 的 1080p / DPI 96 新提速条件。首滚只发了一个刻度 |
| 11–27、49–54 | 先看到音擎仓库，输入前已确认驱动仓库，计数 1533/3000，9 列，回顶成功 | 初始过渡没有触发本次中止。数量是标题估计值 |
| 199–208 | 第三行第九列，已验证位置 1～27，基准框两次命中。向下发送一次 `-120` | 未进入第 28 件。需要检查滚动到新屏的交接 |
| 209–250 | 锚点由第 3 行经过弱、缺失状态进入第 2 行。第 222 行得分已到 100，画面仍在变。第 250 行暂定一行 | 选中框达到满分早于整屏静止。单帧满分不能证明对齐 |
| 251–253、254–441 | 释放悬停后，95 个新样本同列第 2 行、最佳 100、次佳 0，帧差均为 0，滑块中心 532→533，显示连中 1/2。第 253 行进入等对齐 | 列表采样稳定。95 次相同读数无法独立证明绝对位置 |
| 442–446、450–462 | 释放阶段约 1.63 s，总滚动约 2.06 s。锚点稳定数 95，放行稳定数 0。`scan_navigation_failed`，27 件完成，OCR 失败 0，部分导出 | 确认导航拒绝。不能把 27 件无 OCR 失败扩展为属性全部正确或任务完成 |

**由代码解释。** [释放复核](../../../Scanning/ScanController.Navigation.cs#L671)先算整格图像分数，再以锚点合并后的证据记录日志。每帧先累计并打印计数，随后在[第 762～780 行](../../../Scanning/ScanController.Navigation.cs#L762)检查行对齐和第二个条件。第二个条件需要新鲜滑块位移至少 2 像素，或旧整格算法的一行差异值加 6 后仍严格优于原地和两行。未通过就清零。进入等待后采样上限扩至 96 次循环和 2 秒，日志仍打印初始分母 24。最终的 `still_settling_after_release` 混合了画面没有停稳与证据不足两种情形。

**解读限制。** 日志 `scores` 来自合并后的锚点行内采样，不能拿它直接代入旧整格分支。最后两次暂定采样分别报告行内歧义和旧算法原地。释放阶段完整旧分数未在普通日志打印。没有正常账号日志、成对原图、输入过程录像。日志显示保存过 `navigation-failure-top-1.png`，本次未取得。即使补到单张末帧，也只能帮助检查落点。不能断言发生过真实漏扫、用户误操作或一定误拦。

**重建要求。** 建两个物理真值相反的同日志近似样本。一个真的滚完一行，另一个保持原位但锚点误亮。再加中间停顿后继续、回弹、移动两行。屏蔽原始像素后等价的观测都应给出未知。只有额外画面能区分时，才要求正确恢复。原始失败日志只能作事件顺序和计数回归。

<a id="history"></a>
## E02　历史证据与盲区

- 2.0.1 的 `S42-fdd-full-1` 与 `S42-fdd-full-2` 都是 1920×1080、DPI 96、986 件。各自单行成功 20 和 12 次，合计位移分布为 4 像素 2 次、5 像素 12 次、6 像素 18 次。首滚都是 4 像素，暂定阶段同样出现行内歧义和旧算法原地。两轮均未覆盖 0～1 像素单行条件。见[原验收记录第 14.3 节](../2.0.1/verification.md#s43-closeout)。
- 按[布局](../../../Data/scan_profiles.json#L79)的纵坐标 242～862 等比缩放并取整，720p、900p、1080p 轨道长度约为 414、516、620 像素。假定 3000 件全部可见、9 列、4 行，单行走完需 `ceil(3000/9) − 4 = 330` 次。即使不扣滑块高度，单行平均上限也只有 1.25、1.56、1.88 像素。单调移动下，至少 123、72、20 次增量不足 2 像素。这个上界说明小位移必须覆盖，无法推算真实用户比例，也不能推导 1533 件的首次位移。
- [NAV-02 原始对照](../../../Tests/Rc32ENavigation.Entry.cs#L293)让物理真前进、所有行同形且滑块不动的样本以拒绝通过。旧回放中 `real` 和 `false` 都拒绝，滑块动 6 像素的 `thumb` 放行。保留这个不可区分对照，增加可从过程帧恢复的新对照。禁止只改期望值。
- [NAV-03、05 第 3 轮历史故障](../1.0.54-rc3.2-e/issues.md)中，模拟末端差 1 像素又吞轮，曾出现 45→36 和 5400→5391 仍被认作完整。修复后较近样本安全中断，末端恰好量化重合仍需验证。5400 是压力构造值。无真实用户误删证据。
- [旧相位实验第 1.4 节](../1.0.51-selection-anchor.md)证明重新对齐不能独立数行。[历史键盘实验](../../TESTING.md#2026-05-19-原项目遍历机制迁移验证)记录方向键与 WASD 当时不能完成驱动盘切换。不要假定其他游戏的输入方式可直接迁移。

<a id="references"></a>
## E03　跨项目参考

链接固定在调研时所读的公开提交。仅借鉴方法和检验思路，未运行第三方程序，未复制其代码或资源。未做同机同仓对测，不能据此排名。下表的“采用”均指拟在本项目独立验证。

| 游戏与来源 | 可采用的设计 | 需要补足或避开的假设 |
| --- | --- | --- |
| 绝区零 [zzz-ddtool 实测布局](https://github.com/tim883/zzz-ddtool/blob/2a792fb7e067dc9563ba7b6cadff69d4b9971e0a/src/zzz_ddtool/navigation.py#L382-L423)、[锚点推进](https://github.com/tim883/zzz-ddtool/blob/2a792fb7e067dc9563ba7b6cadff69d4b9971e0a/src/zzz_ddtool/runner.py#L2684-L2755) | 从等级标签的行中心测行距，区分请求量、已发量、实际量。正常短距按同列选中框位移判断 | 可复用的是几何思想。无需每次滚动全屏 OCR。超时或框消失时不能把未知直接填成原位 |
| 绝区零 [zzz-ddtool 末尾](https://github.com/tim883/zzz-ddtool/blob/2a792fb7e067dc9563ba7b6cadff69d4b9971e0a/src/zzz_ddtool/traversal.py#L415-L456)、[进度](https://github.com/tim883/zzz-ddtool/blob/2a792fb7e067dc9563ba7b6cadff69d4b9971e0a/src/zzz_ddtool/traversal.py#L685-L720) | 校验末尾连续空位，已解决前缀遇缺口停住 | 满四行时空位集合可能为空，缺乏区分力。确认端点仍需其他证据 |
| 绝区零 [一条龙插件网格](https://github.com/idk500/zzzod-plugin-inventory-scan/blob/920f48ac0523c0e4c75700b43be540e9266f63ec/inventory_scan/operations/drive_disk_scan_op.py#L48-L134)、[公共翻页](https://github.com/idk500/zzzod-plugin-inventory-scan/blob/920f48ac0523c0e4c75700b43be540e9266f63ec/inventory_scan/operations/grid_scan_op.py#L256-L300) | 轮廓中心按纵向聚类，按横向排格，留重叠区 | 不硬编码拖拽后跳过一行。无新增、帧差小均不能单独判底 |
| 星铁 [GGScanner 实验模块](https://github.com/samwjc/GGScanner/blob/4274dfffffe1dc19a5738c1c2450766c08d3024b/experimental/hsr/src/vision.rs#L285-L343)、[实际使用位置](https://github.com/samwjc/GGScanner/blob/4274dfffffe1dc19a5738c1c2450766c08d3024b/experimental/hsr/src/scanner.rs#L1089-L1143) | 选中框左右边界沿整列找峰，输出连续纵坐标，交叉淡入时重取新帧 | 实验分支的白框、键盘和颜色阈值依赖游戏。另有仅供测试的滚轮实现，不能当成生产验证 |
| 星铁 [HSR-Scanner 输入](https://github.com/kel-z/HSR-Scanner/blob/e443960df41d6cd08aee187f9e5779e1e22d9616/src/services/scanner/scanner.py#L318-L365)、[重复画面恢复](https://github.com/kel-z/HSR-Scanner/blob/e443960df41d6cd08aee187f9e5779e1e22d9616/src/utils/duplicate_capture.py#L22-L77) | 同一个目标已发移动后优先重采画面，排除延迟再决定是否重试 | 网格像素变化还可能来自动画。继续保留同内容邻格往返与已确认部分导出 |
| 原神 [AdeptiScanner](https://github.com/D1firehail/AdeptiScanner-GI/blob/8c3ad7fd849faf5d2ac9c42cb844cdc7905d8039/AdeptiScanner%20GI/Form1.cs#L486-L525)、[yas](https://github.com/wormtql/yas/blob/757689f062d0f3c2dc0bd48e16544f5f6e8e78d1/yas-genshin/src/scanner_controller/repository_layout/controller.rs#L291-L343) | 重新定位格子，记录视觉标记离开和回归，用实测节奏安排采样 | 卡片仍在相同格位不能单独证明未滚。对齐不能证明行数，历史刻度不能证明本次输入到达 |
| 鸣潮 [Wuthering Waves Optimizer](https://github.com/ryanbenson/wuthering-waves-optimizer/blob/b81e369a8afa52b2b4d21ef4c887b151c6db496d/docs/scanner.md#L62-L106) | 区分整块与局部特征、稳定和变化判断，回放与实时共用分析入口 | 这里处理的是详情帧，应用到绝区零盘位角标是本次提出的假设。不能直接套用其内容去重 |
| 明日方舟 [MAA](https://github.com/MaaAssistantArknights/MaaAssistantArknights/blob/a85c4a6d2fc9784069cdf799bc4142b16915cf1b/src/MaaCore/Task/Miscellaneous/DepotRecognitionTask.cpp#L71-L104) | 重叠滑动和识别并行，保留上屏参考 | 材料 ID 可合并，实体盘可能同属性。异步结果必须带采集时的位置 |
| 原神 [Inventory Kamera](https://github.com/Andrewthe13th/Inventory_Kamera/blob/01e08c0527149ef40083608f50f16a2963293285/InventoryKamera/scraping/ArtifactScraper.cs#L84-L146)、鸣潮 [WuWaOpt](https://github.com/EMCJava/WuWaOpt/blob/29ed4304d3ccd6b9ab92a79a32b2948c639977e5/Scan/BackpackEchoScanner.cpp#L212-L241) | 固定滚动量和周期补偿适合作对照 | 输入丢失和回弹时累计误差，拒绝直接按刻度提交覆盖 |
| 绝区零 [samsaq/ZZZ-Scanner](https://github.com/samsaq/ZZZ-Scanner/blob/ed260460ea84a749ae835ad7e835b72fea9217f3/Python_Scanner/getImages.py#L138-L177) | 分区逐行、末屏单独处理 | 界面与行列数不同，固定坐标及末尾图标不能直接替代驱动仓库验证 |

<a id="measure"></a>
## E04　已有截图的探索性测量

**资料位置。** 历史归档根下 `selection-anchor/20261125/`。六组动作录像帧位于 `capture-1280-{dxgi,gdi}`、`capture-1600-{dxgi,gdi}`、`dxgi`、`gdi`。连续组为 `probe-1080-continuous-dxgi`、`probe-1080-continuous-gdi`、`probe-1600-continuous-fixed`。重复首滚组为 `probe-1280-dxgi-verify` 与 `probe-1280-gdi-verify`。按各自的清单和子目录配对，勿按文件系统遍历顺序混组。仓库带有[小型样本清单](../../../Tests/Fixtures/SelectionAnchor/manifest.json)，完整归档不随代码分发。

**纵坐标。** 只读选中列，按项目现有框色色相和饱和度范围取两侧边界。左右各在距列中心 54～70 个设计像素的窄带取每一行命中，按约 126 个设计像素高的窗口累加两侧命中数，在最大值平台取中位位置，比较首末坐标。使用 1920×1080 作为设计坐标，扣除裁剪原点。这里知道第 9 列，尚未检验任意列、多峰、缺边和遮盖。126 是探索窗口，不能写成所有环境的放行阈值。

| 高度 | 理论一行 `175 × 高度 / 1080` | DXGI / GDI 实测上移 | 两组中间帧数 |
| --- | ---: | ---: | ---: |
| 720 | 116.67 px | 116.5 / 116.5 px | 17 + 17 |
| 900 | 145.83 px | 145.5 / 145.5 px | 18 + 15 |
| 1080 | 175.00 px | 174.0 / 174.0 px | 14 + 13 |

六段共 94 张中间帧。900p DXGI 其中一次位移约为 `0 → 30 → 86 → 125.5 → 135.5 → 144 → 145.5` 像素。只取最长连续色段曾将 900p 的一组一行位移测为 138 像素，边框缺口会截短色段。连续窗口对该样本有改善。应同时报告峰宽、第二候选、左右一致性及可见比例。

**盘位角标。** 不读出数字。按现有布局在设计坐标前 8 列截取小块，排除选中列。中心为 `(166 + 135c − 43, 267 + 175r − 35)`，此处 c、r 从 0 起。半径约 10 个设计像素。三通道均值得灰度，在实际图上容许横纵各偏移 ±2 像素。比较新屏前两行和旧屏从第 1、2、3 行起的两行。对每个小块取最小平均绝对差，再对行列求均值。记录 0/1/2 行候选排序及最优与次优之差，平局记未知。该测量未使用滑块，没有拟合生产阈值，尚无独立拒绝器。

| 数据组 | 组数与结果 | 参照的性质 |
| --- | --- | --- |
| 三组连续滚动 | 1080p DXGI、1080p GDI、900p DXGI 各 80 组，全部首选一行 | 同一份 990 件库存，历史探针成功记录，不能独立证明物理行 |
| 720p 重复首滚 | DXGI 和 GDI 各 30 组，全部首选一行 | 重复同一起点。与前项合计 300 组 |
| 相邻操作之间 | 3 × 79 组，全部首选原地 | 上次之后对下次之前，预期同屏 |
| 跨两次操作 | 3 × 79 组，全部首选两行 | 上次之前对下次之后。拼出的端点，未测一次双行的动画 |
| 单独的双行素材 | 720p 两组，均首选两行，边框上移约 232 像素 | 有文件和期望行号，历史清单 `labelsVerified=false`，不能当成已独立标注 |
| 只点不同格 | 6 × 4 组，全部首选原地 | 旧界面的静止对照，不能泛化到所有边缘点击 |

**反证。** 在 900p 连续组第 32 次，只有 2 列把一行排第一，三种均差约为 20.1、15.5、44.8。直接按列数投票会错。合成重复四行相同角标的对照，三个分数完全相同。对两组已核对单行的[回归图片](../../../Tests/Fixtures/SelectionAnchor/manifest.json)直接做主体灰度滑动匹配，多数列反而偏向原地。图案、角标和选中框都有失效条件。

**进入开发前。** 上述统计来源是一次性只读分析。C0 固化输入清单、摘要、坐标和分组，C1 建可重复运行的回放，C2 在未见库存重新验证。以上全部样本进入开发集，不做独立留出。输出各信号缺失、误判与耗时，不能把上述一致数换算为新版可靠性。
