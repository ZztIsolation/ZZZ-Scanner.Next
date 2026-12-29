# 2.0.2 开发与验证手册

[总览](README.md) · [工作分解](plan.md) · [验收矩阵](verification.md#cases) · [台账](verification.md#ledger) · [风险](issues.md)

本文区分已有脚本、开发观察入口和未来交付步骤。下面的命令供相应开发阶段使用。观察和试用均在本地隔离构建中运行，真机范围见[同仓实测](verification.md#live01)。正式版本仍为 2.0.1。

<a id="prepare"></a>
## 1. 进入工作树与清点

从 `ZZZ-Scanner.Next-202` 根目录打开 PowerShell 7。这里的 `HEAD` 是当前开发提交。`8b0f139` 是创建分支的起点，后续正常提交会改变 `HEAD`。旧目录中的实验数据按只读资料使用。

```powershell
$ErrorActionPreference = 'Stop'
$root = (git rev-parse --show-toplevel)
if ($LASTEXITCODE -ne 0) { throw '请进入 Scanner 仓库' }
Set-Location -LiteralPath $root
$parent = Split-Path -Parent $root
$archive = Join-Path $parent 'ZZZ-Scanner.Next/Experiments'
$prior = Join-Path $parent 'ZZZ-Scanner.Next-201'
$start = '8b0f1394f66e4029522fb89e824c9cdea752f995'
$releaseA = 'df58a950ed8a67adec1f5cb200286c78977fa01f'
git status --short --branch --untracked-files=all
git worktree list
git rev-parse HEAD
git diff --stat $releaseA $start
git merge-base --is-ancestor $start HEAD
if ($LASTEXITCODE -ne 0) { throw '核对分支起点后再选择对照' }
if ((git branch --show-current) -ne '2.0.2') { throw '当前工作树与规划分支不同' }
dotnet --list-sdks
$PSVersionTable.PSVersion
node --version
$group = Join-Path $root ('Experiments/2.0.2/' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0,8))
```

创建分支当日检查到 .NET SDK 8.0.319、PowerShell 7.6.11、Node 20.12.2。版本仅供定位环境，计算器联调还要按目标计算器提交核对其 Node 版本和依赖。`$group` 在这一步只生成路径。实际使用时为每轮留新目录，禁止覆盖先前的 `started.json`、`exit.json` 和回放输出。

### 模型与私有样本

`Resources/models/PP-OCRv5_mobile_rec_infer.onnx` 被 Git 忽略，新工作树默认缺失。创建分支时已核对旧 201 工作树的模型 SHA-256 与当前 [CI 固定值](../../../.github/workflows/ci.yml#L17) 一致。若路径改变，按同一个固定值核对项目发布的模型。不要把模型、私图、用户日志或浏览器配置提交到仓库。

在已进入开发准备阶段后，以下代码可将核对通过的模型补到新工作树，已有文件不覆盖。模型与字符表用于完整 OCR 回归，纯文档检查无需它们。

```powershell
$relativeModel = 'Resources/models/PP-OCRv5_mobile_rec_infer.onnx'
$model = Join-Path $root $relativeModel
$localModel = Join-Path $prior $relativeModel
$pin = Select-String -LiteralPath '.github/workflows/ci.yml' -Pattern '^\s*OCR_MODEL_SHA256:\s*([0-9a-f]{64})\s*$'
if (@($pin).Count -ne 1) { throw '不能唯一确定模型摘要' }
$expected = $pin.Matches[0].Groups[1].Value
if (-not (Test-Path -LiteralPath $model -PathType Leaf)) {
    if ((Get-FileHash -LiteralPath $localModel -Algorithm SHA256).Hash -ne $expected) { throw '来源模型不匹配' }
    [IO.File]::Copy($localModel, $model, $false)
}
if ((Get-FileHash -LiteralPath $model -Algorithm SHA256).Hash -ne $expected) { throw '开发模型不匹配' }
$fixtures = Join-Path $archive '1.0.54-rc3.2-e/baseline/fixtures'
$rc1 = Join-Path $fixtures 'rc1'
$tail = Join-Path $fixtures 'tail.png'
$anchors = Join-Path $archive 'selection-anchor/20261125'
foreach ($p in @('Resources/models/characterDict.txt', $tail, $anchors,
    (Join-Path $rc1 'click-test-before.png'), (Join-Path $rc1 'click-test-after.png'),
    (Join-Path $rc1 'preflight-1920.png'))) {
    [pscustomobject]@{ Name = (Split-Path -Leaf $p)
                       Present = Test-Path -LiteralPath $p }
}
```

本机资料缺失时，仍可先做仓库自带 [SelectionAnchor](../../../Tests/Fixtures/SelectionAnchor/manifest.json) 和合成对照。缺哪些样本就标出哪些路径未测。新的开发环境不应依赖某台机器的绝对路径。C0 记录输入文件摘要和来源，输出另放 `Experiments/2.0.2/`。

## 2. 已有离线与跨仓工具

**基本回归。** 选择普通或含私图的一种路径。完整路径需要上一节的 `$rc1`、`$tail`。现有脚本会构建并执行测试、合成场景和相应实拍 OCR 回放。缺失私图时普通路径会明确标出未跑项。

```powershell
pwsh -NoProfile -File ./scripts/test-rc-offline.ps1
if ($LASTEXITCODE -ne 0) { throw '基础离线回归未通过' }
```

```powershell
pwsh -NoProfile -File ./scripts/test-rc-offline.ps1 -Rc1Fixture $rc1 -Rc2Tail $tail -RequireFixtures
if ($LASTEXITCODE -ne 0) { throw '完整离线回归未通过' }
```

**既有导航故障探针。** 在前一步还原依赖后运行，保留完整输出。这个入口会构建隔离模拟副本，替换窗口、行特征和部分周边逻辑，无法单独证明真实图像或新生产路径。单项探针和整套故障验证分开处理。

```powershell
$tests = Join-Path $root 'Tests/bin/Release/net8.0-windows/ZZZ-Scanner.Next.RegressionTests.dll'
dotnet $tests --probe-rc-nav
if ($LASTEXITCODE -ne 0) { throw '历史导航探针未全部匹配，核对每例输出' }
```

**旧版观察与面板回放。** 回放 S12 时，B 组像素资料和 `trace-manifest.json` 不在同一个归档根。新工作树不会自动带入上版的 `Experiments`。在与脚本配套的源码上复查，核对同次导出与时间序列。S04 是专门的 2.0.1 观察构建，不能当成 2.0.2 的旁路实现。

```powershell
$obs = @(Get-ChildItem -Path (Join-Path $prior 'Experiments/2.0.1/R2-live-20261225-001/B-deep720-pixel-r1/scans/*/s04-observation.json') -File)
if ($obs.Count -ne 1) { throw '选择唯一的 B 组观察记录' }
$obsExport = Join-Path $obs[0].DirectoryName 'export.json'
$s12Out = Join-Path $group 's12'
pwsh -NoProfile -File ./Tests/Test-S12LayeredEval.ps1 -DevRoot $root -ObservationPath $obs[0].FullName -ExpectedExportPath $obsExport -SourceArchiveRoot $archive -OutputDirectory $s12Out
if ($LASTEXITCODE -ne 0) { throw '分层面板验证未通过' }
```

**其他入口与局限。**

| 入口 | 适用范围与判读 |
| --- | --- |
| [Test-S04Observe201.ps1](../../../Tests/Test-S04Observe201.ps1) | 旧版专用，参数 `-DevRoot`、`-SourceArchiveRoot`、`-OutputDirectory`。需要旧版试运行目录与未使用的输出路径。单独看已通过、已观察差距、未知差距 |
| [Probe-RcRound3.ps1](../../../Tests/Probe-RcRound3.ps1) | 指定 `-Calculator` 为隔离计算器工作树，先完成依赖还原。基线有 nav 33、cap 36、ocr 79、end 19、schedule 26、import 80 例。检查单项匹配以及是否齐全，退出 1 为有差异，2 为取证未完成。旧 END-03 两例仍须逐项核对 |
| [Probe-RcProcesses.ps1](../../../Tests/Probe-RcProcesses.ps1) | 隔离本地 Helper、浏览器和进程。`-DelayedFixture` 是模拟，`-LiveUpgradeDir` 会真的操作游戏。两种结果不得混用。启动前检查端口和已存在的服务，不结束无关进程 |
| [verify-rc-scan.ps1](../../../scripts/verify-rc-scan.ps1) | 使用同一 `-Candidate` DLL、`-EvidenceDirectory`、同序全仓 `-ReferenceExport`，按 `-Scenario` 校验。真实非标准任务不满足旧脚本参数时要先扩展验证器 |
| [Test-RcEvidence.ps1](../../../Tests/Test-RcEvidence.ps1) | 上述三个参数加新 `-OutputDirectory`。检验错误版本、缺证据、篡改和混用记录能否被拒绝。不得改动原始证据 |

旧导航探针依赖源码替换位置。移动类或方法时，先证明模拟仍在运行目标分支，按需改探针。不能只更新预期输出或删除失败例。历史脚本若直接写入 `Experiments/1.0.54-rc3.2-e`，在新台账记录其真实相对路径，不把本次结果记回旧版验收结论。

### C0～C2 当前离线批次

以下命令使用全新的输出目录。观察构建必须设置独立标记和独立产物路径，不能把它当作正式候选，也不能在观察构建中派发游戏输入。

```powershell
$dev = $group
$index = Join-Path $dev 'index2'
$anchors = (Resolve-Path (Join-Path $parent 'ZZZ-Scanner.Next/Experiments/selection-anchor/20261125')).Path
$release201 = (Resolve-Path (Join-Path $parent 'ZZZ-Scanner.Next-201/Experiments/2.0.1/S44-official-201')).Path
$incident = $env:SCANNER_202_INCIDENT_LOG
if (-not $incident -or -not (Test-Path -LiteralPath $incident -PathType Leaf)) { throw '请通过 SCANNER_202_INCIDENT_LOG 指向已授权的本地事件日志，不要把路径写入仓库' }

# C0：重新生成索引和脱敏事件清单
python -B ./Tests/navigation_202_index.py `
  --source $anchors `
  --release $release201 `
  --incident $incident `
  --output $index
if ($LASTEXITCODE -ne 0) { throw 'C0 索引失败' }

# C1：普通回归构建与离线导航回放
dotnet build ./Tests/ZZZ-Scanner.Next.RegressionTests.csproj -c Release --no-restore `
  -p:NuGetAudit=false -p:UseSharedCompilation=false -nodeReuse:false
$tests = Join-Path $root 'Tests/bin/Release/net8.0-windows/ZZZ-Scanner.Next.RegressionTests.dll'
dotnet $tests --navigation-replay-202 (Join-Path $dev 'replay-final')
if ($LASTEXITCODE -ne 0) { throw 'C1 回放失败' }

# C2：观察构建只写分析报告，不接入生产扫描
$observe = Join-Path $dev 'observe-final'
dotnet build ./Tests/ZZZ-Scanner.Next.RegressionTests.csproj -c Release `
  -p:Scanner202Observe=true -p:UseArtifactsOutput=true `
  "-p:ArtifactsPath=$observe" -p:NuGetAudit=false `
  -p:UseSharedCompilation=false -nodeReuse:false
if ($LASTEXITCODE -ne 0) { throw 'C2 构建失败' }
$visionDll = Get-ChildItem -Recurse -LiteralPath (Join-Path $observe 'bin') `
  -Filter ZZZ-Scanner.Next.RegressionTests.dll | Select-Object -First 1
if (-not $visionDll) { throw '找不到观察构建测试 DLL' }
dotnet $visionDll.FullName --navigation-vision-202 $anchors `
  (Join-Path $index 'frames.json') (Join-Path $dev 'vision-final.jsonl')
if ($LASTEXITCODE -ne 0) { throw 'C2 回放失败' }
python -S -X utf8 -B ./Tests/navigation_202_score.py $index `
  (Join-Path $dev 'vision-final.jsonl') (Join-Path $dev 'metrics-final.json')
if ($LASTEXITCODE -ne 0) { throw 'C2 观察评分失败' }
```

原始 C2 回放中，旧导航 33 例全部匹配，806 对和 1706 帧中底部色带拟合 1612/1612，运动组 5/6 明确、900p DXGI 1 组保持未知。原始轨迹与后加的运动补证分别计数。`metrics-final.json` 中的 `unknown` 不能改记为成功。评分脚本只依赖 Python 标准库，使用 `-S` 避免加载本机无关的启动脚本。本例使用绝对产物目录，各项目共用同一个根目录。C2 结果不能抵扣 C3～C9 或 V01～V50 的真机验收。

### C3 当前离线判断与恢复

C3 释放判断只接收新鲜度、代次、位移、稳定性和证据一致性。连续正向确认达到配置要求才可提交，冲突冻结，原位停止。只有滚动协调器可在响应窗口结束、独立响应和原位复查通过时重新派发。网格释放判断不接收滑块读数。

```powershell
$c3 = Join-Path $dev 'c3-decision-rerun'
$tests = Join-Path $root 'Tests/bin/Release/net8.0-windows/ZZZ-Scanner.Next.RegressionTests.dll'
dotnet $tests --navigation-decision-202 $c3
if ($LASTEXITCODE -ne 0) { throw 'C3 离线判断与恢复回放失败' }
```

输出 `navigation-202.c3-decision.json` 的 `ProductionInput` 必须为 `false`。C3 通过只说明判断器和恢复预算在离线场景下满足不变量，不代表 C4 旁路观察、C5 单行接管或真机恢复已经开放。

<a id="shadow"></a>
### C4 旁路回放

从仓库根目录运行。只使用仓库里的列表裁剪图和虚拟设备，不需要用户日志或游戏窗口。普通构建拒绝旁路命令并返回 2。每次使用独立的绝对路径。

```powershell
$root = (Resolve-Path .).Path
$c4 = Join-Path $root ('Experiments/2.0.2/c4-' + [Guid]::NewGuid().ToString('N'))
$out = Join-Path $c4 'build'
dotnet build Tests/ZZZ-Scanner.Next.RegressionTests.csproj -c Release `
  -p:Scanner202Observe=true -p:UseArtifactsOutput=true "-p:ArtifactsPath=$out" `
  -p:NuGetAudit=false -p:UseSharedCompilation=false -nodeReuse:false
if ($LASTEXITCODE -ne 0) { throw '观察构建失败' }
$tests = Join-Path $out 'bin/ZZZ-Scanner.Next.RegressionTests/release/ZZZ-Scanner.Next.RegressionTests.dll'
dotnet $tests --navigation-shadow-202 (Join-Path $c4 'replay')
if ($LASTEXITCODE -ne 0) { throw '同轨回放失败' }
```

回放自动切换三组并校验配置开关，另注入测量异常和超出字节预算的对照。对照每个场景的 `calls.txt` 和 `actions.json`，检查截图、等待、指针、滚轮、代次、交接和提交。汇总见 `navigation-202.c4-shadow.json`。按样本核对各组 `navigation-202-shadow.json`，不要把合成分类次数当作实图通过率。

| 观察构建进程内的 `ZZZ_SCANNER_C4_SHADOW` | 重叠滚轮路径行为 |
| --- | --- |
| 未设置或其他值 | 关闭 C4 和该扫描的对齐记录 |
| `legacy` | 只记旧路径的派发、帧序、代次、分数、释放与实际提交 |
| `1` | 在旧记录上增加同帧的 C2 测量，收尾时按顺序运行 C3，输出建议与差异 |

**读报告。** 先核对本轮标识 `2.0.2-c4-grid-observe`（上一批为 `2.0.2-c4-motion-observe`）、模式、记录完整性、丢弃和错误数。默认最多 512 次滚动，每次 384 条样本，后台同时最多 2 个截图测量任务，在途截图最多 46 份，按每像素 4 字节估算的在途数据不超过 160 MiB。进程内存还包括提取特征、运行库和其他扫描数据。输入线程不等测量，收尾最多等 5 秒，超时或写盘失败视为缺报告。核对 `droppedMeasurements`、`errors`、`peakBytes`。测量丢失或异常时整轮不出具新判断，仍保留旧记录。单列截图复制、后台测量累计耗时和收尾分析时间。后台工作会重叠，不能相加推算扫描速度。

**对照范围。** 先看滚动编号、实际刻度与起点，再看 `DecisionIndex` 对应的帧、代次和首个待扫行。根据滚前基准、释放前运动和最多 10 个新鲜释放样本做对照，时间预算 900 ms。GDI 序号为零时保留原值，独立抓取顺序只用于端点对照。默认几何偏差上限为行距的 4%，框位移误差上限为 8%，均为待校准的观察参数。滑块只记诊断。没有可靠内容或还需要额外观测记资料不足。新判断没有补发或点击权限。

**I19 运动补证。** 仅在影子判断组保存滚轮派发后、释放前已有的列表帧特征。旧路径负责抓帧和等待。每个动作最多跟踪 32 帧，超过上限、帧缺失、跨代次和后端切换时放弃这条证据。报告中 `Motion` 记录原始、平滑、左右两组的位移与失效原因。释放帧的 `Vision.RegionRows` 与 `MeanCosts` 按盘位、头像、锁定、盘面排列。只有实际走到补证分支才记录 `ObservationReason=motion_cross_check`。可对照 `tiny` 与 `motion-tiny`，前者没有动画中间帧，后者增加了真实动画截图并使用虚拟时钟。

按上方 C2 命令重跑历史图片时，只对自带时间记录的 6 段动画评估运动。比较 `metrics-final.json` 的 `motion` 数组中原始 `Pixels`、新 `witness` 和保留两张落点帧后的 `supported`。原始歧义保留。历史数据没有实际派发和交接时刻，不能计为扫描成功。

**首次分歧。** 若旧路径仍在等，新判断已提出前进，记 `shadow_only` 和 `shadow_ended_first`。它只说明当时的建议不同。旧路径发生额外补滚时停止配对。分叉后该动作不再生成新建议，后续动作记 `after_fork`。报告完整仅指记录可读且无已知缺失，不能证明真实物理落点。真机阶段在授权范围内按[真机矩阵](verification.md#live)做同仓 A/A、开关对照和人工复核。

### 隔离试用构建

从仓库根目录执行以下命令只会编译并运行虚拟设备。观察与试用不能混编。普通构建是 2.0.2 正式候选，观察和试用构建都禁止发布。

```powershell
$trial = Join-Path (Resolve-Path .).Path ('Experiments/2.0.2/trial-' + [Guid]::NewGuid().ToString('N'))
dotnet build Tests/ZZZ-Scanner.Next.RegressionTests.csproj -c Release -p:Scanner202Trial=true `
  -p:UseArtifactsOutput=true "-p:ArtifactsPath=$trial" -p:NuGetAudit=false -p:UseSharedCompilation=false -nodeReuse:false
if ($LASTEXITCODE) { throw '隔离试用构建失败' }
$tests = Join-Path $trial 'bin/ZZZ-Scanner.Next.RegressionTests/release/ZZZ-Scanner.Next.RegressionTests.dll'
$binary = Join-Path $trial 'bin/ZZZ-Scanner.Next/release/ZZZ-Scanner.Next.dll'
dotnet $tests --navigation-replay-202 (Join-Path $trial 'replay')
if ($LASTEXITCODE) { throw '试用路径回放失败' }
```

试用 DLL 的日志标记为 `2.0.2-grid-trial`。只用已验证的重叠遍历、滚轮和选中框验证入口。单行是默认模式。独立进程中设置 `ZZZ_SCANNER_202_DOUBLE=1` 才允许试用双行，核对启动行 `GRID_MODE` 和实际派发数。完整任务仍然禁止清理。每轮单独记录 DLL 摘要、退出状态、滚动决策和逐件结果。撤回时结束本次会话，在新进程里运行正式对照包。

有授权的实测使用 `scripts/test-rc-full.ps1`。按 `-Candidate $binary`、`-EvidenceDirectory` 全新子目录、`-MaxItems` 限量数、`-NoBringToFront` 和 `-TimeoutSeconds` 执行。使用 `-OnlyS -OnlyLevel15` 重现反馈设置，按 Filtered 场景核验。默认全品质且包含非满级。超时仅停止本轮创建的扫描器并将记录标为失败，保留现场。不要并发运行两次扫描。提前失焦或用户接手时停止后续轮次。

<a id="candidate"></a>
### 本机 close01 候选与回退

以下从仓库根目录用 PowerShell 7 执行。保留 `close01` 的开发机可以直接核对本机候选。主程序、压缩包和清单的摘要见[验收台账](verification.md#close01)。正式候选自动启用网格，双行资格由扫描器自行判定。

```powershell
$work = (Resolve-Path 'Experiments/2.0.2/close01').Path
$pack = Join-Path $work 'pack04'
$bin = Join-Path $pack 'publish-scanner-2.0.2-fdd'
$binary = Join-Path $bin 'ZZZ-Scanner.Next.dll'
$exe = Join-Path $bin 'ZZZ-Scanner.Next.exe'
if ((Get-FileHash $binary).Hash -ne '2A33108A5DBB0050E92A32EDB1DDCF85461DD2EDF6C7610C15A48362E6B5BD97') {
    throw '候选 DLL 校验不符'
}
```

手动使用时双击该目录内的 `ZZZ-Scanner.Next.exe`。自包含包的目录后缀为 `self-contained`。原始 t13 试用目录及 `final-normal`、`pack01`、`pack02`、`pack03` 只用于历史对照。回退时先结束任务，关闭候选，重新启动单独目录中的 2.0.1。回退程序不能撤销已导入的数据。

**实扫复跑。** 以下命令会控制鼠标。确认游戏前台、驱动盘仓库、排序和库存与本机 a2 相同，关闭其他扫描进程。库存变化时先重建同仓 2.0.1 对照。每次使用空的新目录，逐轮检查启动记录、进程退出、导出和恢复件。

```powershell
$reference = (Get-Item "$work/a2/scans/*/export.json").FullName
$ev = Join-Path $work ("repeat-" + [guid]::NewGuid().ToString('N'))
pwsh -NoProfile -File scripts/test-rc-full.ps1 -Candidate $exe -EvidenceDirectory $ev -MaxItems 37 -NoBringToFront
if ($LASTEXITCODE) { throw '扫描未正常结束，请检查本轮记录' }
pwsh -NoProfile -File scripts/verify-rc-scan.ps1 -Candidate $exe -EvidenceDirectory $ev -ReferenceExport $reference -RequireTiming
if ($LASTEXITCODE) { throw '验收不通过' }
```

- `-Candidate` 指向 EXE 时核对启动及退出记录、扫描进程号、实际启动路径和入口与 DLL 摘要。两个发布目录的 EXE、DLL 分别相同，须保留原目录复验。配对测速两端都传框架依赖 DLL，以相同的 dotnet 入口运行。全仓用 `-MaxItems 0`，全品质满级额外传 `-OnlyLevel15`。正常遇非满级停止用默认 `Success`，只有此前发生识别失败才用 `FailureThenLevel`。
- 仅 S 级满级同时传 `-OnlyS -OnlyLevel15`，验证用 `-Scenario Filtered`。标题遮蔽用 `-MaskInventoryCount`，GDI 用 `-CaptureMode gdi`。两类诊断轮独立验证，不计入配对测速。
- 中断时记录原始退出码和原因，按对应场景核验已保存的前缀。若尚未开始遍历，校验脚本会因缺少遍历证据拒绝。单独核对启动、失败终态、零访问、空导出和清理禁用，注明脚本未通过。成功重跑另存。

**隔离导入及回退。** 本地计算器对照为 `be31c6ac169322b2aef1d7584a62782d4c21119b`。第一段只检查内存会话和合成记录。第二段使用独立 Helper 目录、回环地址、临时浏览器存储和两个测试所有者，会实际操作前台游戏，须在其他实扫结束后单独执行。使用前确认本机 8787 端口空闲。

```powershell
node Tests/probe-rc-import.mjs ../zzz_calculator-scanner-201 --navigation-202
if ($LASTEXITCODE) { throw '隔离导入与清理验证失败' }
```

```powershell
$helper = Join-Path $work 'frozen/bin/ZZZ-Scanner.Helper/release/ZZZ-Scanner-Helper.dll'
$old = (Resolve-Path '../ZZZ-Scanner.Next-201/Experiments/2.0.1/S44-official-201').Path
pwsh -NoProfile -File Tests/Probe-RcProcesses.ps1 -Calculator ../zzz_calculator-scanner-201 -HelperDll $helper `
    -ReleaseDir $old -LiveUpgradeDir $pack -ExpectedExportPath $reference
if ($LASTEXITCODE) { throw '升级或回退验证失败' }
```

<a id="records"></a>
## 3. C1 回放和日志规范

下列是开发要求和当前实现边界。C1 已提供 `--navigation-replay-202` 只读回放入口，复用现有测试项目，离线运行时即使误传真实窗口参数也不能取得游戏输入权。C2 的 `--navigation-vision-202` 只在 `Scanner202Observe=true` 的观察构建中可用。

| 记录 | 必备内容 | 何时写出 |
| --- | --- | --- |
| 运行清单 | 不透明运行编号、代码和候选摘要、配置摘要、数据集编号、窗口尺寸和 DPI、请求和实际后端、测试范围、采集开关、时钟单位 | 开始时固定，停止时补出口、异常及丢记录数 |
| 输入 | 滚动编号、尝试号、目标、实际发送的每个刻度、拒发原因、前台与捕获代次、取消位置 | 每次派发或撤回 |
| 观测 | 帧序号、单调时间、同帧与新鲜性、测得行距、选中列及连续中心、峰宽、行边界残差、0/1/2 行原始分数、区分度、有效列、滑块可用性 | 仅详细诊断逐帧输出，普通日志保留关键转移和摘要 |
| 裁决 | 各候选支持、未知与冲突的原因，计数清零前后、剩余预算、选择的补证、最终结论、实际行数 | 每个状态变化及一次最终裁决 |
| 交接 | 旧/新视口编号、预期和确认锚点、首个未处理格、可达性、是否真正提交、额外等待 | 交接完成或拒绝 |
| 格子与终态 | 逻辑格、视口、过滤原因、入队与结果序号、缺口、失败、已验证前缀、任务和覆盖、实际授权 | 沿用现有按序日志，关联滚动记录，不重复写出物品明细 |

**回放规则。** 原始像素与真值清单分离。依次核验摘要、帧先后和代次、虚拟时间、输入轨迹、每次决策和覆盖。未知来源、混合轮次、帧缺口未标记、遗漏提交或重复终态均不能通过证据核验。对比报告必须定位第一处分歧，以及它影响的首个物理格。观察器声称“可补滚”只算拟议动作。未发生的后续游戏反应标为未知。

**数据留存。** 默认不开整屏持续录像。需要图像时优先保留列表裁剪区与必要的连续帧，屏蔽聊天、账号和 UID。诊断缓冲有固定上限，输出失败不拖住采集，报告缺失。原始数据只留在本地忽略目录。提交素材前检查授权、匿名化、大小与必要性。不得把网络令牌、用户目录、真实所有者或环境变量清单放入证据。

<a id="live"></a>
## 4. 真机操作与核验

仅在授权的游戏实测阶段使用。先锁定候选、库存与权限，确认用户可暂时让出鼠标。所有可能操作游戏的命令串行。检查已有扫描、Helper、浏览器会话与游戏窗口。记录排序、筛选、等级、库存和起点。先运行不接管输入的回放。

| 任务 | 实际入口 | 注意事项 |
| --- | --- | --- |
| 全品质限量 | [test-rc-full.ps1](../../../scripts/test-rc-full.ps1)，`-Candidate` 指向框架依赖 DLL，`-EvidenceDirectory` 是全新目录，`-MaxItems` 按 27、36、37、200 分别执行 | 已确认的长仓，27 件只查首屏，36 件才应跨首滚。记录实际触发数 |
| 全品质全仓 | 同脚本 `-MaxItems 0`，默认 `--rarities S,A,B --include-non15` | 不限量，自然判底。不能拿截断前缀作完整参考 |
| 全品质等级停止 | 同脚本加 `-OnlyLevel15` | 只改变遇非 15 停止条件，仍为 S、A、B，不能代表用户的 S 级任务 |
| 反馈模式 | 同脚本 `-OnlyS -OnlyLevel15 -MaxItems 0` | 检查启动行只选 S 且不包含非满级。用 `-Scenario Filtered` 核对有序前缀、触发件、退出证明和清理禁用 |
| 计数干扰 | 已有脚本 `-CountDelta` 或 `-MaskInventoryCount`，与正常实扫分开 | 诊断轮禁止用于真实清理和测速。验证纠正结果与无误标题对照 |
| 回退 | 按 `-CaptureMode gdi` 或单独的非高速启动 | 脚本默认强制高速请求，非高速任务需要独立封装和判定。后端切换后不得仍标纯 DXGI |
| 自包含包 | 启动与事后校验均传 `-Candidate` 指向同一个自包含包 EXE | 脚本直接启动 EXE，核对实际启动路径、进程号、退出码和 EXE、DLL 摘要。不能只用主 DLL 摘要区分两种包 |

**事后校验示例。** 适用于已完成的全品质标准任务，按实际摘要和同库存独立全仓参照传入路径。它不发游戏输入。观察构建去掉 `-RequireTiming`，诊断轮不可当作正式速度。

```powershell
function Test-ScannerRunEvidence {
    param(
        [Parameter(Mandatory)][string]$CandidatePath,
        [Parameter(Mandatory)][string]$RunDirectory,
        [Parameter(Mandatory)][string]$ReferenceExport
    )
    pwsh -NoProfile -File ./scripts/verify-rc-scan.ps1 -Candidate $CandidatePath -EvidenceDirectory $RunDirectory -ReferenceExport $ReferenceExport -Scenario Success -RequireTiming
    if ($LASTEXITCODE -ne 0) { throw '核对任务正确性和计时资格的首个分歧' }
}
```

`-RequireTiming` 仅用于正常可比轮。识别失败、筛选任务、取消和中断分别使用相应场景，`Interrupted` 还需传 `-ExpectedReason`。比较覆盖、停止位置、最终文件、扫描摘要、日志、入队与提交顺序、消息数及浏览器实际库存。只看脚本退出码不足以证明物理位置。

<a id="release"></a>
## 5. 版本适配与交付检查

### 当前已查到的兼容点

| 层次 | 需要联动核查的文件 | 本版要求 |
| --- | --- | --- |
| 身份 | [项目文件](../../../ZZZ-Scanner.Next.csproj)、[日志生产者](../../../Scanning/ScanController.cs#L194)、`NavigationObservation201.cs`、`PanelObservation201.cs` | 分支名不改变二进制。C1 先区分旧、观察、试用候选。正式切版时校验 2.0.2、程序集和文件版本 2.0.2.0、声明和包内实际 DLL 一致 |
| 证据识别 | [版本规则](../../../scripts/rc-evidence-versions.json)、[识别器](../../../scripts/rc-evidence.ps1)、[场景](../../../Tests/Test-RcScenarios.ps1)、`Tests/Rc32ETests.cs`、`ScanBenchmark*.cs` | 新增精确匹配的能力级，保留旧版按各自规则回放。观察候选不能通过正式规则，校验实际生产者标记与二进制绑定，缺少新证据不得自动降级 |
| 导航探针 | `Tests/Rc32ENavigation.cs`、`Tests/Rc32ENavigation.Entry.cs`、`Tests/S21NavObserve201.cs`、`Tests/S22TwoRowTests201.cs` | 明确旧版和新版运行入口，验首个分歧、交接、已发量和物理覆盖，保留历史反例 |
| Windows 交付 | [构建脚本](../../../scripts/publish-slim.ps1)、[发布工作流](../../../.github/workflows/windows-release.yml)、[CI](../../../.github/workflows/ci.yml) | 现有发布脚本只接受匹配项目的三段正式版本。冻结 Helper 1.4.0，验证单独的 Helper 资产、模型与运行库，精简和自包含包分别复测 |
| 联调 | [进程探针](../../../Tests/Probe-RcProcesses.ps1)、[升级演练](../../../Tests/probe-rc-upgrade-live.mjs)、[浏览器](../../../Tests/probe-rc-browser.mjs) | 旧版和候选目录各要求唯一清单。仅接受 1.0.54 → 2.0.1 或 2.0.1 → 2.0.2，按原清单回退并核对实际载入的 DLL。延迟模拟与真实升级分开 |
| 计算器 | 独立计算器工作树的 `scripts/switch-scanner-manifest.mjs`、`config/scanner-manifest.json`、`tests/scanner-bridge.test.js`、`webapp/src/stores/inventory*.ts` | 本机记录的计算器 `origin/main` 快照 `82d3266` 允许 1.0.54、2.0.1，目标 2.0.1，清单格式 3、最低 Helper 1.4.0。交付前重新核对目标提交。白名单、报告、包地址、源提交、桥接和旧版回退成对验证 |

### 先本地，再分别记录远端各环

1. 生成候选报告，核对源码、项目版本、DLL、双包和清单的对应关系。CI 与 [Windows 构建工作流](../../../.github/workflows/windows-release.yml) 分开记录。工作流上传构建产物不等同于已经创建正式发行版。
2. 在计算器隔离副本做 `--dry-run`。对每个方向显式传版本、40 位 Scanner 提交、包目录、发布报告和清单。错提交、版本、URL、SHA-256、大小、缺包和错误 Helper 版本各有拒绝例。旧版回退须使用旧版对应的提交与报告。
3. 使用独立浏览器存储和测试账号验证 2.0.1 → 2.0.2 → 2.0.1。核对包选择、更新、重连、重复消息、取消、导入与回退后实扫。仅合成测试数据参与删除断言。真实账号不执行清理实验。
4. 交付前记录每个环境的已测范围和缺口。发布说明仅包含已验证的行为和限制。若存在 P0、不能证明所宣称的支持范围或回退不可用，保留上版默认入口。
5. 远端交付按实际授权执行。分别记录 Scanner 的 PR、合入 SHA、CI、发行资产与哈希，计算器的清单提交、CI、受保护提升、源站、CDN、用户实际下载和运行版本。每一步都要有独立结果。

### 发现问题时

- **操作前**发现环境不支持，选用整轮旧版，记录模式及原因。**操作中**发生位置冲突，停止新增输入、排空可信结果，禁止中途猜测切换。
- **交付前**若任何错格、漏扫、错误清理或版本错配重现，停止扩大试用，记录首处差异。可撤回单独的提速策略，必须复测保留路径。
- **交付后**如需回退，保留旧双包、发布报告和清单，按获准的发布流程恢复2.0.1 清单。分别核对源站、CDN、冷缓存和已安装过新版的 Helper 能否实际选回 2.0.1。若缓存拒绝回退，标为阻塞并优先保留可信结果，不靠手工删用户数据绕过。已有导入结果单独核查，不自动回写库存。

交接时按[台账模板](verification.md#ledger)输出当前分支与提交、改动文件、已跑命令与结果、未跑项、已知风险及禁区。
