# INT-01｜本地集成与冻结候选

- 负责人：集成协调路。仅写 `Docs/task/README.md`、本板和 `_Work/integration-m1/`。不改源码、共享项目配置、现有 `Docs/task.md`、模组发布目录或其他路的工作。
- 环境：Windows 本地，现用 RimWorld **1.7.5028 rev893**，SDK **10.0.401**。项目根当前不含 Git 仓库，冻结候选以逐文件 SHA-256 标识，不标注虚构的提交号。
- 状态：接入步骤已实际运行。T2 增量已冻结并复编；候选 A 已完成独立回环复核，候选 B 不沿用 A 的结果；T4/T5 与 M1 玩法端到端尚未集成。**本板自身的构建证据只证明离线编译；续连复核以独立 QA 结果为准，两者都不等于双端实机。**

## 冻结构建怎么跑

PowerShell 在本机运行 `& 'D:\rimmod\RimStream\_Work\integration-m1\verify-build.ps1'`。脚本每次在独占目录新建 `run-<UTC>-<后缀>`，对 `Source` 输入生成路径/哈希清单和核对过的快照（排除现有 bin、obj 和 .git），离线 restore 到空本地包源，再构建快照。SDK 缓存、临时文件、构建产物与日志指向同一运行目录，不把项目默认输出写到 `1.7/Assemblies`。现行项目只使用本机游戏及 Harmony 引用；若将来新增外部包，应登记依赖来源与哈希，不能无提示从网络拉取。并行改动会留在下一个候选，不回退公共源码。

| 运行 | 工件证据 | 结果 |
|---|---|---|
| T2 候选 A | [result.json](../../_Work/integration-m1/run-20261209T214656014Z-b6d36095/result.json) · [inputs.json](../../_Work/integration-m1/run-20261209T214656014Z-b6d36095/inputs.json) · [build.log](../../_Work/integration-m1/run-20261209T214656014Z-b6d36095/build.log) | 12 个现场源码输入，与快照相同；restore/build 0，0 警告、0 错误；DLL SHA-256 `1B4D9C8F0AC19301A85E13CFED3319E5CC7973604C2294DBF39FBFC42CF0227E` |
| T2 候选 B（同源码复编） | [result.json](../../_Work/integration-m1/run-20261209T214727146Z-c916f9de/result.json) · [inputs.json](../../_Work/integration-m1/run-20261209T214727146Z-c916f9de/inputs.json) · [build.log](../../_Work/integration-m1/run-20261209T214727146Z-c916f9de/build.log) | 12 个现场源码输入，与快照相同；restore/build 0；DLL SHA-256 `1DFA0283B5DF28C8A7BF1B50A0688C7A579E01E5F6637CBE07549C8EDAE7C2AF` |

两份输入清单 SHA-256 相同（`B8A0566F4785B91B8DEF575890E4CB2BAA6953E8EA2C4BCF4201A2ECF9943915`），冻结的 StreamTransport 均有 ActiveGeneration；A 和 B 源码相同，二进制须各自标识。两轮构建期间现场输入均未变化。冻结 DLL 位于各运行目录的 `build/RimStream.dll`；协议岗的 Release 构建是另一个候选，不能只凭文件名混用 QA 结果。

[QA-01](qa.md) 回执：冻结候选 A（`1B4D9C8F`）通过三个独立回环场景，覆盖两次重拨、旧帧归零及同 ID 新资产内容。旧安装 DLL（`5F3180DF`）前两项失败，是该测试使用的阴性对照。候选 B 只编译未复测；首帧完整性、指令重发与正式双客户端未证实。

## 冲突登记与下一项（可并行）

| 边界 | 避免冲突与推进步骤 | 复核入口 |
|---|---|---|
| T2 与 T4：ClientReplayPipeline、帧的新旧视口与连接代际 | T2 已拥有连接代际与旧资源清理；T4 先交视口序号、客户端路径和捕获接入清单。若需改同一文件，先在各自子板确认接口与顺序；不要两路并写。 | T2 QA 可直接运行；T4 使用冻结的接口候选另测不同区域与离场。 |
| T4 与 T5：已展示地图、视口、界面版本 | T4 提出只读快照标识供输入关联；T5 列出同帧输入契约、事件顺序与清理场景。输入不能从最新收到但尚未绘制的帧擅自推断归属。 | T4/T5 先用本地文档与夹具对接；确认最小接口前不占共享 Source。 |
| T2/T5/M1：线上包号、动作执行与回执 | 当前 T2 增量不改已有包号。需要新增包号时在 Session/T5/M1 三方子板先交接；不能用连接代际取代玩家身份或用同一帧表达两个权威对象。保留原 M1 现有源码范围。 | 交 QA 可识别的版本与负路径：失效会话、重发、错误地图、普通玩家操作。 |
| 兼容与 QA：基线/候选对照 | 兼容保留实测证据与版本，QA 钉死 DLL SHA-256、构建、modlist 和场景；同一次验收不得交换 DLL，未测不标通过。 | QA 可以开始独立受控回环，结果只归对应 DLL；双游戏需另获本项目许可，不运行部署脚本。 |

下一次冻结的触发点：T2 补件/可显示首帧或视口/输入契约有独立候选。只重建当期本地 Source 快照，更新本板证据；产物先交 QA，不从 `_Work` 手动复制到正式 Mods。

## HostCapturePipeline 精确写窗

- 已查源码：`OnMapFrameCaptured` 目前在入站处排空包，然后为每个 peer 调用当前 `SendFrameToPeer`。asset-02 的生产范围只有 `Source/Sync/HostAssetRegistry.cs` 和 `MaterialDeliveryBook.cs`，不含 HostCapturePipeline。
- T2、T4、T5 已逐路确认：本轮 T4 与 T5 无共享 Source 写入。asset-03 如获生产写窗，仅 T2 改 `Source/Render/HostCapturePipeline.cs::SendFrameToPeer` 的末端资源依赖门，不改 `OnMapFrameCaptured`、上行 pump、视口裁剪或输入。项目不是 Git 仓库，不依赖自动合并抵消并发写入。
- 次序：T2 冻结依赖门 → QA 独立验收可显示首帧与永久失败资源不全局饿死 → 归还共享文件写窗；T4 之后如确需以不同 per-peer 视口数据调用同方法，只领自己的串行接线窗；T5 本轮只交独立候选，拟有 `Source/Input/NativePointerBridge.cs`、`NativePointerAdapter.cs`，涉及启动/传输/上行挂点时另登记。其他各路继续并行，不等待该文件释放才写文档或独立代码。

## 双游戏只读前置（当前阻塞，未启动）

运行以下只读检查，输出 JSON 到终端，退出码 2 表示仍不具备启动授权。不会运行旧启动/部署脚本，不会创建存档目录、打开存档或结束当前进程：

```powershell
& 'D:\rimmod\RimStream\_Work\integration-m1\preflight-dual-game.ps1' -CandidateRun 'run-20261209T214656014Z-b6d36095' -TestId 'qa-m1-first'
```

实际观测：当前两个已运行的 RimWorld 是既有 GABS 专用槽——主机 `host-runtime`（含 `-quicktest`）、客机 `client-runtime`，不是普通存档。只对照必要启动参数与旧 GABS 配置，未接管或关闭。TCP 27480 当时在 0.0.0.0 监听，8095 为旧 GABS；27481 和 8096 当时未监听，仍须每次重测，不作占位。运行中的两个游戏都使用同一 Steam 安装；不同 `-savedatafolder` 只隔离游戏数据，不隔离 `Mods` 的安装物，不能在保留两个进程时偷偷更换共同 DLL。

[双实例候选配置（未接入任何启动器）](../../_Work/integration-m1/dual-slot-candidate.json) 固定新数据目录 `dual-game/qa-m1-first/{host,client}` 和各自 Player.log，预留 27481，加载顺序来自已获核对的专用旧配置。仅四项 Harmony/Core/RimBridgeServer/RimStream，已知 DLC 列表不等于 DLC 启用。新数据目录仍未创建，不能把旧测试档、普通存档或普通用户配置复制进来。现冻结 DLL 与正式安装旧 DLL 哈希不同，并且冻结主机监听任意接口；在证明主机本地模式只绑定回环、正式安装与测试另获本项目授权前，不使用草案里的启动参数。

### 以后可审的 RimDeploy 路线（本次不运行 apply）

1. 由发布负责人选定冻结候选、审计本地发布清单。当前未见项目根 `rimdeploy.json`；不得拿 `.verify/sync_mod.ps1` 或 `.verify/redeploy_and_verify.py` 补位。源候选应含实际 `About/About.xml`、`LoadFolders.xml` 和 `1.7/Assemblies` 发布文件；从目标冻结编译取 DLL 和对应运行元数据，PDB 若不发需明确分类，并核对现有安装独有文件，不能默认为可删除。任何准备中的发布候选源应放独占 `_Work`，不是游戏 Mods 下另建模组。
2. 清单审批后，仅用 `python -B D:\rimmod\RimDevTools\rimdeploy\rimdeploy.py plan --project <已核候选源> --manifest <审核清单> --game D:\Steam\steamapps\common\RimWorld`。核对 candidate SHA、packageId、完整覆盖及 unresolved；无源码为默认。候选来源与受验 DLL 必须吻合。若目前两实例需保持运行，共用安装无法执行候选部署；独立可用游戏安装需另确认，不能用旧直拷或绕过进程检查。
3. 只有用户另外批准这一候选部署、现存进程获授权正常退出、无阻塞、同计划 token 有效，才由发布人按正式流程运行 `apply --confirm <同一 token>` 并先核验安装哈希；随后另获本项目实机许可才准备仅含预期 modlist 的新双槽、重测回环和端口，按 QA-01 人工复核。当前步骤止于准备和只读检查。

## 追加：asset-03 帧尾记和客户读数单写窗

- 已逐路确认：T4/T5 本轮不写 `Source/Sync/StreamProtocol.cs` 与 `Source/Render/ClientReplayPipeline.cs`；T4 只写独立候选，T5 用 `_Work/viewport/Viewport.cs` 的接口与 T4 对接。三个生产共享文件（加上 `HostCapturePipeline.cs`）在 asset-03 窗口只归 T2 一人。
- 具体边界：`FrameSnapshot` 由 T2 处理其可选资产尾记的序列化/反序列化；`ClientReplayPipeline` 由 T2 处理接受和失效状态，必须保持连接代际语义。帧状态/降级理由不是 T4 的 ViewStamp，更不是 T5 的可交互权限。老格式兼容范围、尾记边界和缺件降级由独立 QA 按实测记载，未测项不能标通过。
- 等 asset-03 合入、冻结及 QA 复核再关闭该写窗；T4 如需生产帧携带标签必须使用确认的版本/尾记契约，不覆盖资产尾记；能在此前独立验证的视口与输入候选照常并行。T5 只从「实际显示」语义读图，不把收到／已解析当可交互。QA 自检不得变成写生产第三个入口。

## 已完成：候选发布清单的离线审计

- [只读清单](../../_Work/integration-m1/release-audit/asset-02-1b50951e/rimdeploy.audit.json) 与 [RimDeploy 计划回执](../../_Work/integration-m1/release-audit/asset-02-1b50951e/audit-plan.json) 都在独占 `_Work/integration-m1/release-audit/asset-02-1b50951e/`。asset-02 的协议岗 DLL 带固定 SHA-256 `1B50951EC3E0AD225251EBF8E2269EF6D180FF43B16A759799A72BB665028A8D`；该包 **仅验证发布形状，不是实际 M1 实机候选**。资产依赖真实性看独立 QA-02，不从发布计划推断。
- 用官方工具依次运行 `manifest`、`plan`；确认 `purpose:audit-only`、`auditOnly=true`、不含源码、四项发布文件（About、LoadFolders、DLL、对应 deps.json）。PDB 不纳入本次审计版本。包摘要 `61cedf3c7ad0f4e19d73155a12bb4133dc1cb256ad94d8cae00ad998d06dfe3f`。只读计划用独占的路径夹具，只有空 Mods 及零字节游戏标记，没有可运行游戏、没有创建目标模组，也没有正式目标的冲突检查。回执不保存批准 token；工具阻止对 audit-only 清单 apply。
- 同机边界：目前两个 QA 进程使用同一个 Steam 安装。RimDeploy 的 Windows 进程门会挡同机任何 RimWorld，无论正式候选选择哪个游戏目录；保持这两进程运行就不在本机 apply，也不修改工具。若以后允许正式验证，须先选定并证明独立 QA 合法安装已有正确候选，或请用户单独批准当前试验进程正常退出的维护窗口，再针对唯一选定目标与候选审核真实计划、申请安装授权、最后另获双实例实机授权。当前没有授权，也没有扫描/改动真实安装做本次审计。

### 复用审计命令（不能启动、部署或接触旧槽）

从本机 PowerShell 执行，例为真实冻结的 asset-03：

```powershell
& 'D:\rimmod\RimStream\_Work\integration-m1\audit-release-candidate.ps1' -CandidateName 'asset-03' -BuildRelativeDir 'asset-03/build' -ExpectedSha256 '8D0B0FBFF1A3B5B7617D4141D4E09B6403782F636F4E6AC4868B863EF565A970' -GameVersion '1.7.5028 rev893'
```

输入必须是 `_Work` 内成对冻结的正式 RimStream.dll 与 deps.json，精确 SHA 匹配；不接收真实游戏目录、目录链接、普通存档、旧槽或独立原型的 Check.dll。用相同候选名重跑不覆盖结果；若以后 T4/T5 合入冻结正式 mod DLL，改填其 candidate 名、build 相对路径及板上确认 SHA。输出只在 `_Work/integration-m1/release-audit/<名称>-<SHA前缀>`，运行的 RimDeploy 子命令仅 manifest 与 plan，目标是不能启动的私有路径夹具。

复验：asset-02 正确 SHA [可重用审计回执](../../_Work/integration-m1/release-audit/asset-02-reusable-1b50951e/audit-plan.json) 重现 4 件包摘要，故意传错 SHA 在创建输出前被拒。asset-03 已用确认 SHA [生成回执](../../_Work/integration-m1/release-audit/asset-03-8d0b0fbf/audit-plan.json)，包摘要 `fe401a3bab938744c78913db052c8d1bc5a8317f4484f62cd65877d6508af04e`，无源码、只读、无真实游戏。两份均不替代 QA 和授权。

### 最新试点依赖与版本

- asset-03 已冻结候选 `8D0B0FBF…`。协议组交接：旧帧无尾；新帧 Draws 之后为有界 RSX1/v1 TLV，tag 1=int32 的 deferred 数；无尾或未知字段绝不当作已就绪。T4 后续用独立 tag，不能重定义 1、不能再拼第二套不兼容标记；候选 QA 完成后再开启 T4 的共享文件接线窗口。
- T5 原 40/40 的 [lineage](../../_Work/native-input/lineage.json) 曾绑定 T4 SHA `3D5BC4EB6F73894EFA2A781FC595B7B23094F7E47A5374BCD6D5F3D862D2E712`。本机读回的 T4 当前文件是 `DE7C3C3579BD810104F69BF383662C3A8D14D11DD8944B82462A73C01924EE4A`，T4 已确认这是 1.7 正交 Y 方向修正后的新冻结值；已按新 T4 哈希冻结复跑 [frozen-02 lineage](../../_Work/native-input/frozen-02/native-input/lineage.json) 和 [40/40 夹具日志](../../_Work/native-input/frozen-02/native-input/checks.log)。复核人已重算该组合的 Viewport.cs 与 Check.dll；后者 SHA-256 `5432FF79A72B4C449F469F8A151D6D01D11C03974739245C00C26292E1D73DE3`，lineage SHA-256 `66BAD8E94C2411EF3A1A9E3B3EA9B4E4B83FF71EA5798AC1806D0DCFF59A8E42`。这是冻结测试夹具而非生产联机，正式接线与独立 QA 仍分别跟踪。
- 当前 M1 真实游戏试点还需要：T2 首帧与降级独立回归；T4/T5 的新冻结矩阵夹具已跑，待独立复核和实际展示标签生产接线；生产共享接入后冻结同一 mod；M1 权威玩法入口与原版 UI 落地图。历史 [双游戏阻塞](#双游戏只读前置当前阻塞未启动) 不会因静态审计自动解除。

## 首次 T2/T4/T5 生产合并前：冻结、所有权和回退审计

### 可运行的检查

```powershell
& 'D:\rimmod\RimStream\_Work\integration-m1\check-merge-readiness.ps1'
& 'D:\rimmod\RimStream\_Work\integration-m1\verify-reproducible-build.ps1'
```

- [当前合并输入清单](../../_Work/integration-m1/merge-inputs-current-gen.json) 区分 14 个实际生产输入、四件独立冻结工件和保留的未合入目录。正式目前只纳 T2；没有把 T4/T5 的 Check.dll、原型源码或未经登记的桥接拷进 Source。后续合法改动应重新冻结新清单，不能随意更新哈希来消灭未审差异。
- [所有权与哈希实跑回执](../../_Work/integration-m1/merge-readiness-checks.json)：现行精确快照通过，故意篡改 T2 冻结 DLL 哈希的副本在审核时退出 2，并报具体文件。通过只表示输入一致，不等于允许合并、发布或游戏可玩。
- [本机双份路径归一化构建回执](../../_Work/integration-m1/reproducibility-20261209T215617898Z-02032c46.json)：两轮不同输出目录、同 1.7.5028 rev893 和 SDK 10.0.401；输入摘要同为 `06BB3F8E94A23477EA72A9F38D012E0F7E29BF3386C27BB333CC07FDBB4A3516`，DLL SHA 同为 `484C09D1811C619D822937858480B09025DF60B9613AE8B216B923B67BB03143`，deps 和 PDB 亦逐件一致；不能把这个 Debug 复编 DLL 当作协议组独立 QA 的 Release 冻结产物。路径固定仅在 `-Reproducible` 构建下生效，所有快照与结果留在 _Work。
- [仅供审核的回退清单](../../_Work/integration-m1/merge-rollback-review-only.json) 给出合并前冻结指纹和停线条件（归属重叠、旧格式错误、部分帧误获权限、主机状态串线等）。若失败，先停候选提升、保留证据；只有在明确差异、核对现场当前哈希、征得原所有者且需授权时获批后，才可准备最小源差异逆转。无实际回退、无旧 QA 更改、无真实 Mods 备份或部署。

### 早于正式测试的接入缺口

1. 主机 `Source/Render/HostCapturePipeline.cs::OnMapFrameCaptured` 仍在第 67 行通过 `while (server.TryDequeue(out _))` 抛掉上行包；`Source/Net/PacketType.cs` 有 `ClientCamera=30` 但无生产受理。第一块可逆工作是身份绑定、限界且不修改主机镜头的 per-peer camera 路由，只接相机，不触碰 M1 世界动作。共享文件只能在 T2 确认归还后由一名写者接入。
2. `ClientReplayPipeline.BuildReplayFrame` 及 `MapRenderHooks.MapRenderFeature_CaptureFrame_Prefix` 只是重建并交还帧，未发布经过核实的实际呈现标识。T4 必须有每连接独立视口和真正实际呈现声明，才给 T5 消费；显示器未接收的最近帧、空帧、旧世代及降级帧不能获得输入资格。asset-03 的 deferred 读数不是 ViewStamp，也不是权限。
3. `Source/UI/RimStreamOverlay.HandleClientCameraControls` 当前只处理本机摄像数据。T5 保留已冻结原型，后续只消费可信 actual-presentation 和当前 UI 命中契约；不得从远程事件直接走主机窗口栈。M1 原权威动作执行和响应单独接入，不在前两条文件认领里。

### T4-04 首个上行接线窗口（已回签）

- T2 已确认放回 `HostCapturePipeline.cs`、`ClientReplayPipeline.cs`、`StreamProtocol.cs` 全部写窗；本轮 T2 只写独立 `_Work/multipeer-04` 与会话板。
- **唯一生产写者 T4**：新增 `Source/Viewports/Viewport.cs`、`CameraControl.cs`、`NativeCameraProjector.cs`；`Source/Render/HostCapturePipeline.cs::OnMapFrameCaptured` 受理同图 per-peer 的有界 `ClientCamera=30`，不触碰 `SendFrameToPeer` 及 asset-03 依赖门；`Source/Render/ClientReplayPipeline.cs::{PumpIncoming,ObserveGeneration,Disconnect}` 只做相机发包与代际清理，保持现有 deferred/HasFrame 语义。初项不改 `StreamProtocol.cs`、已有包号或 M1。正式实际呈现不是这次最小上行已获得的能力。
- T4 写窗期间允许 checker 报告旧生产基线已变化，**不可套用旧通过**。T4 应发布逐文件实际变更和冻结 mod DLL，下一轮由集成核准变更只限此窗口并重做路径归一化构建；QA 从受控真实进程入口复核相机受理、速率/同 peer 与重连边界。实际独立裁剪、同图画面或权限另证。
- T5 保持未接生产。已实核 [frozen-03 长拖夹具](../../_Work/native-input/frozen-03/native-input/checks.log) 51/51，且 T4 SHA 仍 `DE7C3C35…`，夹具 DLL `966598AE…`、[lineage](../../_Work/native-input/frozen-03/native-input/lineage.json) `98C3C945…` 均重新计算吻合；这是候选证据，待独立复核，不升级为 M1。T5 只在可验证的真实呈现且当前会话 UI 命中契约就绪后，才能申请生产输入挂点。

### T4 纯候选与本机全量分轨，M1 并行输入待确认

- 现场已出现 `Source/Gameplay/ColonyOrderSession.cs`，SHA-256 `C678D9747E80D39C84EFBF9500E0A4539EB565F26B80C052C33A4C4FE884BD55`（全量快照时）。归属按原 [M1 认领](../task.md) 处理，状态「在场、归属和调用边界待原负责人确认」。T4、T5、集成均不得改动或回退；不因其它路线并行编译而擅自纳入 T4。
- 实际 [当前全量独立诊断](../../_Work/integration-m1/run-20261209T215954515Z-3d4c9995/result.json)：18 个输入，包含该 M1 文件与当时三件新增 Viewports 源码，0 警告/0 错误，DLL `DAD99F79FCE02475ACBED6FAE6B0D4DD62488E000ABBE06872EA09DB28F048DF`。该点的两处上行挂点还未变化；此报告不是纯 T4 出包、上行受理或玩法复核。
- `check-t4-04-write-window.ps1` 读现场路径并与原 14 件基线比较。实跑确实为外窗 M1 退出 2，而 `SendFrameToPeer`、资产状态和重建帧段未变化。告警不能用于定性「M1 错误」，只是告诉集成不可整树取材；不把 M1 文件删掉来让检查变绿。
- 纯 T4 用 `freeze-t4-only.ps1`（已验证脚本语法，等待作者精确指纹时不编造结果）。它只接受已回签的 5 件路径及逐件 SHA，拿原 14 件 T2 基线替换两处现存文件、加入三个新文件，一次冻结 17 件，明确不读取并行 M1 源码作为编译输入；产物与全量诊断使用不同运行目录。清单需记 Owner=rimstream_viewport、Window=T4-04、BaseManifestSha256 和 5 行 Files；不能把现场其他文件或者 T5 夹具加入。
- QA 的独立 Loopback 票不进上述 5 件。T2 已明确归还 `Source/Net/StreamTransport.cs`（含 StreamHostServer）；T4 可独占准备最小显式 bindAddress 参数的独立 _Work 补丁/编译，保持原默认，不为本地验收开启外部监听。生产接入需要单列回签；不得混入原 5 件白名单，也不得在旧 QA 正在跑时替换其 DLL。

#### 实际冻结回执（三条不混用）

| 构建 | 已核对输入 | DLL SHA-256 | 边界 |
|---|---|---|---|
| [T4-04 纯候选](../../_Work/integration-m1/run-20261209T220141225Z-6f5ff163/result.json) · [选择回执](../../_Work/integration-m1/t4-only/t4-04-author-freeze/build-receipt.json) | 14 件 T2 基线替换 2 件共享入口、增加 3 件 T4 源，共 17 件；使用作者原清单与逐 SHA，未读入 M1、T5 | `7739AA2A3461589F87391F2655D55FCE9AA7D408C570721C210B67951A6F484C` | restore/build=0，仅编译。未启 HostCapturePipeline.Start，未做正式渲染/呈现。 |
| [当前全量诊断](../../_Work/integration-m1/run-20261209T220158117Z-c861f678/result.json) · [18 件早期诊断](../../_Work/integration-m1/run-20261209T215954515Z-3d4c9995/result.json) | T4 接点落后共 19 件，包括现场 M1 两件 `ColonyOrderSession.cs`、`ColonyOrderAuthority.cs`。早期 18 件只含其一、尚未含两处挂点变动 | `90FD2E37F98BD63DB07ADFE0F5984ABD314BEEF7237CA171800617A8BAA2A260`（19 件） | restore/build=0，全量可编译而非纯 T4；M1 两件留原作者/认领验证调用与玩法，未回退。 |
| [T4-04 + 独立 Loopback QA 构建](../../_Work/integration-m1/run-20261209T220240468Z-73ef95f0/result.json) · [选择证明](../../_Work/integration-m1/t4-only/t4-04-bind-qa/build-receipt.json) | 在纯 T4 的 17 件中只替换 `StreamTransport.cs`，原 SHA `1C691E09…` → bind-01 `0F302396…`。生产第六件未动。 | `F8064E2B9D654E87E0ACF4892D0ABA308013B4AA77169D4D1083204A6AE3ABA1` | restore/build=0。交 QA 仅三参构造显式 IPAddress.Loopback（端口 0 可查实际绑定）。旧两参/HostCapturePipeline.Start 默认 Any，不运行；测试进程入口注入仍待另行盖范围。 |

三条均由实际 Windows 本地沙盒构建，无部署、无游戏启动；后续独立结果仅能归各自 DLL。编译候选不会替代真实帧显示、正式原版输入或双端玩法。

纯 T4 `7739AA2A…` 的 [RimDeploy 离线审计](../../_Work/integration-m1/release-audit/t4-04-pure-7739aa2a/audit-plan.json) 已生成：四件无源码发布布局摘要 `ac772222e26a745ef899d1feae806c9052cbeaba581d6c0bc55dba5964e4109d`。只查人工构造路径夹具；暂未验证真实目标或获准安装。19 件全量诊断和 Loopback QA 构建均未作为发布输入。

**T4 Loopback 独立 QA 回执（绑定候选 `F8064E2B…`）**：QA-01 用真实 StreamHostServer + HostCameraControl.Pump + 两只真实 ClientReplayPipeline，显式 Loopback 随机端口， [第 1 轮](../../qa/CameraUplink/bind-host-1.json)、[第 2 轮](../../qa/CameraUplink/bind-host-2.json)、[第 3 轮](../../qa/CameraUplink/bind-host-3.json) 各 5 项均通过。验证有界摄像请求及不同 peer、过期和失效请求、重拨、换图和单客户端拖动不污染对方。未调用原 HostCapturePipeline.Start，Pump 的地图描述是夹具；两客机实测无地图帧，HasFrame 仍 false。下一接入必须证明从正式捕获到真实的窗口队列提交、独立画面和逐帧可交互门，不能以 camera request 更新当已呈现或 T5 权限。

## 下一冻版组合 DAG（等待同负载独立 QA 定点，不阻挡各自候选）

[机器可读 DAG 与逐方法白名单](../../_Work/integration-m1/joint-window-next-dag.json) 已验证引用与无环性。起点是 17 件的纯 T4-04 `7739AA2A…`，不是现场全量 DLL，也不是旧 QA 绑定构建。当前并行：QA 复测重载，T4 继续独占真实目标视口覆盖数据，T5 继续显式连接对象代际回归；这三项不必彼此等待。T5 frozen-04 已复核同一 T4 `DE7C3C35…` 和 [85/85 作者本地夹具](../../_Work/native-input/frozen-04/native-input/checks.log)，未安装 Harmony 或验证真实窗口 present。

| 接续 | 写者与方法 | 打开条件 |
|---|---|---|
| 1. T2 传输/资产 | 同一 T2 写者只改 `StreamTransport.cs::StreamPeer.CanEnqueue/TryEnqueue` 和 `HostAssetRegistry.cs::PeerAssetState.BeginAssetFrame/EnsureMeshSynced/EnsureTextureSynced/EnsureMaterialSynced`；不改构造监听、客户端、视口或逻辑 | 独立 QA 同真负载定点对照 `asset-03 8D0B0FBF…` 与重载候选 `1AA82B06…`；共同正式 Source 仍不开窗 |
| 2. T2 宿主发送作用域 | 仅 `HostCapturePipeline.cs::SendFrameToPeer` 开头一行每 peer 每发送的 `BeginAssetFrame` 作用域，不动 `OnMapFrameCaptured`；完成后一并冻结和复核 | 第 1 步合适并回签，单写时间窗。缺该一行的预检候选不能代验全部 |
| 3. T4 真实目标视口 | T4 成为 HostCapturePipeline 下一唯一写者，于 T2 冻结之上接 per-peer 真实覆盖/帧数据；实际生产方法与文件等 T4 回签，仍禁止并写。保持现有相机上行和资产作用域 | 纯 T4+新 T2 组合重新冻结与回归；独占覆盖候选可提前交 |
| 4. 真实呈现，再 T5 输入 | 由渲染所有者先交本地同包同窗有效 present 信号；只认实际 queue PresentKHR 路径，不认提前返回、提交或最近收到。T5 只认领消费者/输入回退，不占共享 Render，必须回签精确路径 | T4 已有实际目标视口数据和可验证呈现，T5 已验证显式重新连接、同旧对象重拨、撤销与窗口代际，UI 命中已确认。M1 权威动作仍由既有负责人 |

组合 QA 不允许默认限流让健康正常队列新增无故掉帧：固定并记录所有尝试/准入/发送/解码帧、冷/热、健康端和人工拥堵端各自状态，重载 1,024/4,096 draws 以相同工作负载对照可见结果、延迟和内存；释放拥堵后复核最新完整帧与健康端持续，不靠截短或只看 TCP 已连上。QA 如需显式回环，只在新候选上重放 bind-01 的 StreamHostServer 构造器差异，**不将旧 bind-01 的 StreamTransport.cs 整件覆盖生产新版**。正式不改变默认绑定，真实测试不启通配监听，不修改/启动现有游戏槽。

### T5 已回签其职责和拟正式路径（不是开放写窗）

- **T5 独占拟新增消费者**：`Source/Input/{NativePointerBridge,NativePointerAdapter,NativePointerOutbox,HostPointerResolver,LongDragLease,PresentationWitness,LocalMapFrameProbe,ConnectionLifetimeBridge}.cs`。无共享 Render 方法，无主机 UI 注入，M1 权威动作不归它。
- **另开渲染单写窗**：拟 `ClientReplayPipeline::{Connect,Disconnect,ObserveGeneration,BuildReplayFrame}` 的生命周期和渲染票据，`MapRenderHooks.ApplyAll` 仅注册，拟 `WindowPresentReceiptHooks.cs` 只关联同一 RenderThread.RenderFrame 的本地包、map feature 与同一窗口的真正 `WindowRenderContext.PresentFrame → queue.PresentKHR` 分支。不可把 skip/surface 重建的伪成功算成显示，不修改游戏 DLL。T4 对同一 ClientReplayPipeline 的断开、代际及视口接入须先冻结，T5 不与它并写。尚未识别可靠 production 观测点时只读。
- 下一局部回归：两个不同 TCP 对象均从 raw generation 1，当前对象内可自动到 raw2；必须验证前一个对象的窗口 token、旧输入队列、拖动结束和取消不能跨到新会话。加此测试仍在 T5 独占候选，不挡 T2 同负载与 T4 覆盖。

### T4-05 路径回签及 T5 输入生产门（均未授权写入）

- T4 的接续提案精确为新增 `Source/Viewports/PeerTerrainSource.cs`；`HostCapturePipeline::{OnMapFrameCaptured,SendFrameToPeer}` 选每 peer 真实目标视口及数据；新 T2 的每 peer/每帧 BeginAssetFrame → Ensure → FrameAdmission → 投递必须保留；不切主机地图/窗口。再拟 `StreamProtocol.FrameSnapshot` 的 RSX1 tag2 标来源/部分/不可用（暂预留、未确认线格式），保留 tag1 和旧格式；`ClientReplayPipeline::{PumpIncoming,BuildReplayFrame}` 只把实时来源正确绑定，不重复叠加本机相机平移。**T4-05 不写 MapRenderHooks**。先独立做 1.7 真原生分区/覆盖候选，正式只在 T2 同负载复核与组合冻结以后由唯一写者接。
- T4 与渲染实际呈现适配共同涉及 `ClientReplayPipeline.BuildReplayFrame`，生产顺序必须是 T4 冻结→渲染所有者单写并证明真实同窗 present→T5 独占消费者。来源/部分/不可用和 T2 的 deferred 数都不是输入授权，不能将 request、帧到达或部分场景当完整。
- T5 包括全部八件独占 `Source/Input` 文件也**不提前移入**：显式新连接/自动重拨冻件、独立 QA 回执、可运行构建证明未齐之前，只在 _Work。任何阶段不得据此提前改共享 Project/.csproj 或启动/Harmony 注册。将来的功能**默认禁用，不接管、吞掉或阻断原版输入**；未知画面、部分覆盖、不可信 present、失焦、过期会话、无当前原版 UI 命中，一律不注册/发送可执行地图意图。T4 接线优先，T5 独立候选照常推进。

### QA-07 结果和待补票（正式 T2 窗口仍关闭）

- [旧 QA 同载对照](../../qa/MultiPeerLoad/control-8D0B.json) 两档 30/30 被保护阈值截断；[独立新候选](../../qa/MultiPeerLoad/candidate-1AA8.json) 两档 0/30，完整遍历 1,024/4,096；健康端每版均 30/30、线上次序错误 0，独立 [逐帧重试基础票](../../qa/MultiPeerLoad/qa-scope-3.json) 与另两轮同为同帧不补发、下一帧正确一次。这是固定受控回环的真实分档证据，不是实机帧率或已合并结果；恢复新帧并非总变快。
- 生产开窗前还要独立常态/默认队列运输及下一帧重试直接票。现有阈值虽然没改，提前拒绝在「刚满随即清空」的竞态仍改变时点；不能反推常态无新增掉帧。作者 MULTIPEER-07 的正常 36/36 只作复跑入口；独立 QA 跑后按证据判。无论 T4/T5 候选是否交付，三件 T2 可先在独占 _Work 按当前纯 T4 基线逐方法锚定，列现有/最终精确 SHA 和范围；原 ASSET-03 上的整件文件绝不覆盖当前 T4 或听绑补丁。
- T5 [frozen-05 局部日志](../../_Work/native-input/frozen-05/native-input/checks.log) 作者 100/100 已读回，lineage `EA2F1EBD…`、Check.dll `C730C2C4…`、T4 `DE7C3C35…` 哈希吻合。不同 TCP 对象为夹具替身，不替代真实连接独立证据、可运行正式构建或无接管门，自身/共享生产窗口继续关闭。

### 当前窗更新：独立常态阈值票已齐，只开 T2 三处

- [独立阈值旧版](../../qa/MultiPeerLoad/threshold-baseline.json) / [候选](../../qa/MultiPeerLoad/threshold-candidate.json) 在两条真实回环 TCP 上：正常两版均 24/24/24/24（尝试、准入、收到完整报文、解码）；有界竞争后慢端 48/36/36/36，健康端 36/36/36/36；无序号重复/乱序，12 次暂拒后的下一帧 12/12 实收。加前面的两档高负载票，允许启动此窄源码窗；不外推至实机、所有网络或零掉帧。
- Root 已开 T2 唯一写窗，作者确认晚于当前源码哈希，按 Net 两个 StreamPeer 方法、Sync 作用域/Ensure 方法、Host SendFrameToPeer 入口一行写。现有 T4 相机上行、RSX1 线格式、客户端和 M1 都不动，无整件 bind 旧源改写。作者回退窗、交三件 before/after SHA 及构建；集成从 17 件纯 T4 选择，独立重开新 SHA 的组合 QA。未完之前仍不开放 T4-05 或共享 Render。

### T2 窗已退还，联合新 SHA 已独立编译（待组合 QA）

- T2 三项正式 source 已落：Net `E33D1387…`、Sync `5D3C97F0…` 的文件 SHA 都和独立 QA 的重载候选源码一致；Host `828FA0A1…` 与纯 T4 的整件差异恰为 `SendFrameToPeer` 入口单行资产作用域。T4 已有相机上行未动；T2 退窗，下一 T4-05 正式窗还没开。
- [本机联合构建](../../_Work/integration-m1/run-20261209T221029775Z-ff5decc5/result.json) 与 [严格选件回执](../../_Work/integration-m1/t4-only/t2-t4-06-joint/build-receipt.json)：以 17 件纯 T4-04 替换获批三件，仍 17 件，恢复/编译均 0；DLL `C7D966F5F32F1377DCBAB6A3F8460B76A51926F2E91DF8AA70988059E51CA223`，不包含 M1、T5、T4-05、旧 bind-01。作者的同时刻 19 件工作树 Release 快照 `44328E21…` 不用作本组合身份。
- [独立常态对照](../../qa/MultiPeerLoad/normal-independent-run-01.json) 在先前重载 SHA 上 36/36 实际解码、无正常误拒或重复暖定义；现 QA 必须对本次 **新 SHA** 重跑阈值/正常、下一帧重试与 T4 上行，不能直接转移通过。旧 HostCapturePipeline.Start 通配入口不得用于验收。
- T5-06 独立候选另报 119/119 的默认安全/出站复核。新增 `SafeRemoteInput.cs` 只是候选提案，不在当前八件暂列清单；以后需单独登记、授权与构建/QA 证明，不能悄悄作为第九件移入。

## M1-A → 原认领者：首次远程移动只读接线核对

原认领见 [现有 M1 板](../task.md)，只在本集成板投递，不改你的 Source/Gameplay、Tests/Gameplay 或原板；本轮未启动游戏或测试套件。 [可验证的最小调用契约、检查和源码指纹](../../_Work/integration-m1/m1-move-pilot-contract.json)。

- **防御性阻塞与时间点**：旧 `ColonyOrderAuthority.cs` SHA `C337D7E8…` 的 `stillAuthorized` 仅判空而未参与授权/撤销，已单独提供历史观察。当前读取的 Authority 新 SHA `718E6E688498E9FFC8F74D0D36ECA9DA176E9F56347FEDFC51146BA4AF1BB683` 已在 Open 前检查授权，并把 colony.IsLive 与 stillAuthorized 共同交给 Session；当前 Session `30445203A5E381C1509618383A88F023E2DEAAE244A6D574C1C7212009152D25` 在授权谓词为假或抛错时关闭。未把旧缺口误贴到新版本。 真实 transport 上层仍未接，须请原作者确认回执和当前生产身份绑定；历史测试不能替代新 SHA。不能开始远程试点或在未鉴权路执行。
- **目前已经落的生产**：T4 镜头请求按活 peer 收/发；T2 资源/重拨。M1 源的 `ColonyOrderAuthority.Open`、`ColonyOrderSession.Submit/Acknowledge/Close` 已有语义动作端点，Move 走 `Pawn_JobTracker.TryTakeOrderedJob`，只接受本图存活可指挥的已征召己方小人，目的格由主机按原版规则约束。命令的 `Applied`/目标格只能说明引擎接受工作，不表示小人已经到达。仅开启（入会）要求 `Current.Game.CurrentMap` 为同图，不能为远端切换主机地图。
- **还没接**：没有从生产源码找到 `ColonyOrderAuthority.Open` 调用，也没有发现游戏动作、回执、ACK 的包类型或生产挂点。`PacketType.Hello/Welcome` 是枚举占位，不能当现成鉴权。当前唯一宿主 inbox 消费是渲染阶段的 `HostCameraControl.Pump`，取出队列后只处理 ClientCamera；不能另加抢队列的独立消费者，也不把玩法执行挤在渲染帧中。T5 的 `HostPointerResolver` 仅在独立夹具把已展示/当前 UI 的指针映成 MapCell，它既不产可信 Pawn ID，也没有生产的原版选择/UI 路径。T4-05 部分地形不会使其获得操作权限。
- **最小试点的调用形状，不是线协议**：有单独资格的活 peer + 权威 map + 主机 epoch，在主线程 `Open(epoch,map,stillAuthorized)`。当前已展示的 UI 下由主机选择该玩家获准的小人稳定 ID，以核实的目的格生成一件 `MovePawn(MapId,X,Z,PawnId,Queue)`；只从单路调用 `Submit(epoch,sequence,order)`。分清手势、画面、命令序号；回执 `Recorded` 不等于 Applied，同主体/epoch/序号/内容重复只回同结果，冲突拒绝。对认证会话已收到且连续的回执才能确认，断线前 OutcomeUnknown 不盲目跨代重发。
- **宿主旧连接退役**：现有 PeerDisconnected 实际只移除渲染资源状态，T4 只以活 socket 集收相机；T5 夹具只撤回本端 present 和 outbox。新主机路须以当前服务器对象及 live peer 对象的生命周期作为真实成员关系，不能只信复用数字 PeerId 或客机 TCP generation。先标记/失效令任何积压旧消息在分派时不可达 Submit，再由拥有线程 Close 已退役绑定；迟到旧回调不能关闭替换的连接。用独立夹具验证已排队的撤权/旧 peer 消息不会进入执行，另一个健康 peer 不受影响；不测试未经授权的生产远程路。
- **请原 M1-A 负责人确认**：授予/撤销对象提供方、主线程合法入口、动作与回执/确认的边界和一次测试用的 try-order 观察点。若还在改，保留交叉核验指纹，不移交原源码。目前未找到命名为 M1 的同组 live agent，使用这个 docs/task 内部交接入口，不擅改原认领或私联其它对话。

### QA-09 后 T4-05 条件窗

[联合常态](../../qa/Integration-C7D9/normal.json) · [两档重载](../../qa/Integration-C7D9/heavy.json) · [阈值](../../qa/Integration-C7D9/threshold.json) · [逐帧重试](../../qa/Integration-C7D9/scope.json) · [上行示例](../../qa/Integration-C7D9/uplink-1.json)：七份 JSON（含三轮上行）核实皆绑定 `C7D966F5…`，独立报告正常 36/36、重载 0/30 触顶、两客机相机上行 3/3。没有进真实游戏或通配宿主。联合候选 [另目录复编](../../_Work/integration-m1/run-20261209T221114596Z-545420d8/result.json) 与首轮 inputs、DLL、deps、PDB 哈希均一致。

根已允许单独 T4-05 窗，但必须**先**冻结作者同一地图不同真实覆盖内容证明、tag2 新/旧互读及当前白名单 before SHA 再写；已通知对应作者。只写已登记 T4 路和方法，保留 T2 作用域、FrameAdmission、tag1、原 T4 上行；M1/T5 与 MapRenderHooks 不动，不部署。

### T4-05 兼容扩展先留候选；CAPTURE-09 顺延单写

- 作者的同图两区域证据 [回执](../../_Work/viewport/target-frame/wire-receipt-v1.json) SHA `EAD576A0…`、夹具 DLL `93DC847C…`，以及新 tag2 coder DLL `87D384D0…` 均已独立重算指纹。另提 `CameraControl.cs::{CameraWire,HostCameraSession.TryAccept,ClientCameraControl.TrySend}` 显式 kind3 选择才允许送部分目标帧；**正式扩围尚未授权**，只在作者 _Work 对照。通过后再请 root 回签生产窄窗。
- 必须实测：旧→新、新→旧；没有声明、对方不识别 kind3 或没有有效 tag2 时，仅保留既有相机/旧观看，不提升为可下令；主动协商后只标 `PartialTerrain`/`Unavailable`，不可操作；tag1 缺件计数和 tag2 覆盖/来源互不冒充。区分实际旧解析器结果、渲染回退和未证实的 GPU 屏幕。
- T2 [CAPTURE-09 候选窄差异](../../_Work/capture-completeness-09/candidate/narrow.patch) SHA `2C3058F9…`：在旧真实 SendFrameToPeer 的已捕获列表里，未登记持久 draw 可被跳过但 tag1 仍回 0、客机 HasFrame=true。因此 T4 **不能用 deferred=0 或 HasFrame 当完整/互动**；必须以已知覆盖与明确未知/部分回退。T4-05 **不改** 通用遗漏计数；T2 只在独占 _Work，独立 QA 可先跑，候补生产窗在 T4 退还后按新基线和旧标签交叉复验才开。后续处理要区分已枚举但未发、已见未登记对象、画面确实没有对象。

## H+A 先验收，B 为可选第三端：只读预检

[草案配置（不供启动器导入）](../../_Work/integration-m1/triad-slot-draft.json) 与 [三种预检真实回执](../../_Work/integration-m1/triad-preflight-observed.json)。本机命令只读、其固定退出码 2 明确表示本脚本**从不批准启动、部署或变更配置**：

```powershell
& 'D:\rimmod\RimStream\_Work\integration-m1\preflight-triad.ps1' -CandidateRun 'run-20261209T221029775Z-ff5decc5' -ExpectedSha256 'C7D966F5F32F1377DCBAB6A3F8460B76A51926F2E91DF8AA70988059E51CA223' -CaseId 'qa-rs-triad-preview' -Stage H-A
```

- 测了 H+A、仅核设计的 H+A+B、故意错 SHA 共三次。真实候选 C7D9 哈希/游戏构建匹配，错 SHA 拒绝；现 27481 被动查看无 TCP 监听但并未占位。两个旧 QA 进程仍在，既有 GABS 的 8095、原主机 27480 继续保持。没有触碰原 GABS、开启端口、部署或读取普通存档。
- 数据边界：每个独立测试使用新 CaseId，工作区内 `triad-runs/<CaseId>-h-a/{host,client-a}`，可选第三端用自己独立 `...-h-a-b/{host,client-a,client-b}`；各自 Config、Saves、Player.log，路径预检拒绝已有槽与重解析。不照抄旧 GABS/普通用户数据。候选草案不登记旧启动器；如曾批准使用采证工具，也必须单独重新确认本地端口、配置、运行权限，不同时接已有 GABS。
- 当前真正阻塞：正式安装 DLL 并不是 C7D9，未见已审真正发布清单，官方 RimDeploy 会拦截仍运行的 RimWorld，**不因需要测试擅自结束旧进程**。已安装的独立 QA 或放行维护窗口均须另有明确许可。运行时真实 `HostCapturePipeline.Start` 仍使用默认 `IPAddress.Any`，只让客户端填 `127.0.0.1`、或现有三参构造器夹具可测，均不使实际游戏监听变成回环。必须先验证候选游戏启动入口确实限定回环、重新核候选/安装哈希和端口、再单独获许可；没有合规入口就持续停在预检。
- **H+A** 只能验证一个客机：素材齐备/真实画面、原生输入及权威动作逐闸过；B 记 `NOT_RUN`，不能由 H 或夹具代替。若另获 **H+A+B** 范围，则 B 独立游戏实例、独立界面和操作，在 A 连接断开前/中/后都做对另一个实体的真实原生动作，分别记录 B 画面连续、输入命中、主机权威唯一结果和最长停顿。若 B 未运行或未能实际操作，不报真实连续性。上述当前均未执行。
- 宿主退役风险仍未进入生产： [HOST-LIFECYCLE-10 旧候选](../../_Work/host-lifecycle-10/baseline-full.json) 三轮出现「退→加」留下幽灵成员；[作者修订候选](../../_Work/host-lifecycle-10/candidate-full.json) 回环顺序与后续新 peer 路径恢复。T5 的主机旧绑定退役夹具同样不是生产权限。需要触达真实已鉴权 peer 的撤权后阻断、主线程 Close 和独立证据，才可进 M1。

### CAPTURE-09 已签独立票，下一窗排在 T4 退还之后

[独立 18 项](../../qa/CaptureCompleteness/candidate.json) 绑定 `7584807A27C9B4DD7B408C218E8AE73199985A4A256B5123DBCDEE2BE3F29BF1`，是旧组合模板上的实际回环摄取/重播数据，不是可迁移的新版生产票。**生产接续顺序：T4-05 正式 HostCapture 窗口退还 → T2 取当时 HostCapture 真实 before SHA → 仅登记未计数持久项的最小 diff → 重新冻结新组合 → 独立复跑**。不复制旧整个文件、不移除 T4 的覆盖判断或 T2 scope；不因 18/18 提前开生产。

### T4 opt-in 条件进度（仍未开 CameraControl 扩围）

- `87D384D0…` 编码候选：两冻结旧↔新 11/11 实际 writer/reader，独立新 reader 10/10；保留 tag1，旧 reader 不理解 tag2，部分/不可用非互动。此票不是实际 opt-in。
- `67EA71EE…` [独立本地状态票](../../_Work/compat-preflight/tag2-opt-in/opt-in-offline-67EA.json) 20/20，旧 F806 真 writer 的 kind2 不声明 Region，重连新 epoch 需重新声明，匹配部分不能操作。只在内存透过公开接口，模拟成功投递，不是实际 TCP 接入。
- `095AC38E…` [作者宿主方法级回环](../../_Work/viewport/target-route-qa/receipt.json)：真实 HostCapturePipeline.OnMapFrameCaptured 用 Verse/native 对象夹具与显式 127.0.0.1；旧 kind2 在 opt-in 前看不到目标帧，声明后 B/C 有不同网格与材质（4/10、3/9）及真实不同顶点，C 雾下为 0，B 能回旧观看，始终非互动。不是独立票/原版画面或真实 UI。等同 SHA 真独立 socket opt-in、撤回/换代与 root 复签；不拼贴三个 SHA 冒充正式确认。

## 实际游戏宿主显式回环候选（独立工作树，未执行宿主）

已向 T2/T4 确认不重叠：T4 不写 Start/CLI；T2 生命周期工作留私有 _Work，未使用本候选。现有参数自动宿主、HUD 和设置入口都经 `RimStreamRuntime.StartHost → HostCapturePipeline.Start`；候选守在共同 `Start` 入口，解析失败在该方法内 **先拒绝，后续 Stop/EnsureHooked/构造 listener 都不进入**。默认没有 QA 开关保持原 IPv4 Any 行为；开关是唯一无值 `-rimstream-qa-loopback`，固定 IPv4 Loopback，不能用配置地址覆盖，空值/赋值/重复和双横线类旗拒绝，普通客户端路由或 UI 不改。

只在 C7D9 17 件冻结副本上作三处 [窄差异](../../_Work/integration-m1/t4-only/qa-game-bind-11/narrow.patch)（SHA `CC9D947DA19A3E529C8C77B591BE4910A9BEA9C8FB4ECABBEFB6E38214F4F004`）：
- 新增 `HostStartupBinding` 纯选项策略；`HostCapturePipeline.Start` 用它决定固定地址；只将 bind-01 构造器小块重放进该版 StreamTransport，保留 StreamPeer 背压代码，未覆盖整个旧文件。
- [编译回执](../../_Work/integration-m1/t4-only/qa-game-bind-11/build-receipt.json)：18 件、restore/build 0，候选 DLL `DB1B9210E8B43A26BFECF1511ABAEC58331CCFBED3C93CFED3AC3D5716ACC68F`。不是 T4-05 新产物，也未带 CAPTURE-09/M1/T5；未来要合必须重锚真实 Start、传输构造器和当时范围，另核新 SHA。
- [实际 DLL 选项夹具回执](../../_Work/integration-m1/t4-only/qa-game-bind-11/options-test/options-receipt.json)：16/16，加载前校验候选 SHA，只调用纯判定，不进入 Host.Start、HostServer、游戏或 Socket；不声称已经实际开了或证明某真实进程绑定。 [不可启动的配置草案](../../_Work/integration-m1/t4-only/qa-game-bind-11/qa-config-draft.json) 只是未来精确该候选的参数意图。当前真实安装与既有 GABS/存档未动，实际三端预检仍关闭。

## T4-05 正式五件已冻结；CAPTURE-09 后一窗

T4 正式五件按作者 SHA 核对; [纯 T4-05 本地构建](../../_Work/integration-m1/run-20261209T222118416Z-5f540ed3/result.json) 与 [选件回执](../../_Work/integration-m1/t4-only/t4-05-author-freeze/build-receipt.json) 18 件、restore/build 0，DLL `E9ACB68FB09A4E0FE1A1AC8529A3B018CA548DE22A3869772111F5670B02A329`。规范化编码/换行后的 Start/Stop 及旧 SendFrameToPeer 未改；新目标私有发送 helper 自身一次资产 scope 与 FrameAdmission，旧非 opt-in 按原观看； tag1 与 read-only Region 均保留；相邻 Net/AssetRegistry/MapRenderHooks/UI 没改。作者现场合编含外部并行，不当纯候选。已交独立 QA 新 SHA，不借冻结 095AC 的票。

T4 退窗后 root 已授权 CAPTURE-09 下一唯一 T2 窗：以 Host `6BEB048E…` 精确重放 [已审窄差异](../../_Work/capture-completeness-09/rebase-t4-05/narrow.patch) SHA `362E16B2…`，**仅现成 SendFrameToPeer** 数确实存在但缺登记的非空持久项。不得改 SendTerrainToPeer、OnMapFrameCaptured、tag1 wire、其它生产文件或此 Loopback 候选；落盘另冻、真实新组合独立复验，不拿旧票代签。

### CAPTURE 独立冻版、游戏回环重放与真实测试许可

- [纯 CAPTURE-09 合并冻版](../../_Work/integration-m1/t4-only/t4-05-capture09/build-receipt.json) 18 件、DLL `385784D6448F83CB324FCA7421D8A30A6545CA99B51170D7F30D23356A3C144D`，只有已签 Host legacy SendFrameToPeer 漏计变化。独立 [新 SHA 捕获 18/18](../../qa/CaptureCompleteness/pure-3857.json)。另有 [新 SHA 双客户端](../../qa/RegionClientInterop/pure-3857-warm-transition.json) 负例：kind2 已发、首传统帧未回仍选旧区域 #106（HasFrame=true）；kind3 已发待回仍选旧传统 #102。不能把之后收到正确帧算覆盖过渡。T4-07 独占候选待独立复验和单写许可；这不开放真实玩法。
- [新版只测试用回环重放](../../_Work/integration-m1/t4-only/t4-05-capture09-qa-bind-r2/build-receipt.json) 在新目录以 3857 的每件指纹为底，仅重放 `HostCapturePipeline.Start` 方法、`StreamHostServer` 现构造器小块与不变的纯 `HostStartupBinding`。19 件新 DLL `27D4A25FE5104D0F3C822FC9FB3ABAD83532D7EAAD867B3549A35D91DC2CC5EE`。不带有界生命周期、T4-07、M1、T5，不覆盖正式 Mods，第一不完整 scratch 树保留、未接触原源和冻件。
- [16/16 参数回归](../../_Work/integration-m1/t4-only/t4-05-capture09-qa-bind-r2/options-test/options-receipt.json) 与旧独立候选逐项完全一致；未调用 Host.Start、未建立监听。 [新的两端预检](../../_Work/integration-m1/t4-only/t4-05-capture09-qa-bind-r2/preflight-HA.json) 仍退出 2，真实游戏绑定未验证、两旧 QA 游戏进程仍在和值守旧监听 untouched。 [参数草案](../../_Work/integration-m1/t4-only/t4-05-capture09-qa-bind-r2/qa-config-draft.json) 不可启动、无部署授权。

**前置技术**：过渡负例关闭并独立验证；真正完整视口、同窗 present、普通原版 UI 与主线程 M1 授权/撤回入口具备后才谈可玩。即使累计组件通过，也没有当前游戏绑定证据。  
**若要实际操作，最小分别授权**：其一是批准一份精确目标及候选 SHA 的 RimDeploy 正式计划（需要时另准现存旧 QA 在维护窗口由用户正常退出；否则不 apply、不动旧进程）；其二是单独批准 H+A 两个全新隔离 slot，以确切选项和只回环新端口启动指定候选并核实际本机绑定，绝不读普通存档，若发现通配即不继续测试；其三，仅在 H+A 通过并有需求时另准第三端 B。现未向用户发批准请求，单独测试结构方案不更改产品默认。

### HOST-LIFECYCLE-12 串行保持，不能绑进回环

[DD9F 有界独立证据](../../qa/BoundedLifecycle/dd9f.json) 只验有界通知与对账组件，不等于生产缓存/授权退役。排在 T4-07 后，另需在冻结同一个组合里成对验证 HostCapture 缓存真实 StreamPeer（不是裸 id）、T5 主机退役/重对账、旧回调不清新 peer，独立票后另定生产窄窗。回环候选无生命周期代码，不拿 DD9F 的票迁移，也不铺入游戏试点。

## T4-07 单件退窗：纯组合与 QA 回环分开

- 正式只签 ClientReplayPipeline.cs 849C9329… → 1EFCF8D6…。新请求确被本地发送队列接受才遮旧，未成功送或节流保留；真实换 Offer/代际按边界撤回旧凭据。同代资产、T2 清代、tag1、BuildReplayFrame、T5/M1 不变。本地队列接受不等于到达宿主。
- [纯冻结](../../_Work/integration-m1/t4-only/t4-07-capture09-final/build-receipt.json) CAPTURE 18件仅替换该文件，恢复/构建 0，DLL 2F6B69F7C59591FC0AD37AAA89AAABF81D81340AEB7875C359994738E4D9654A。已交同 SHA 独立双向切换、节流/未发、同代缓存和 CAPTURE 复验；ABA7 票不迁。
- [QA-only 真实宿主回环冻结](../../_Work/integration-m1/t4-only/t4-07-capture09-qa-bind/build-receipt.json) 19件，纯版再重放确切 Start、构造器与纯地址策略；DLL 7BEF19E57F406FC766B0EAFB81DD1035FE13D4AC6032DAAF6E03AB6BCEE7CA94。[16/16 实际 DLL 参数回执](../../_Work/integration-m1/t4-only/t4-07-capture09-qa-bind/options-test/options-receipt.json) 与旧地址策略完全一致，仍无宿主、游戏、Socket 或部署。[不可启动草案](../../_Work/integration-m1/t4-only/t4-07-capture09-qa-bind/qa-config-draft.json) 不授权安装；不用于纯行为验收。

### 生命周期/资产：下一轮只在各自候选

DD9F/BCC 的有界通知、CWT 对真实 StreamPeer 的资产、[T5 宿主退役/重对账](native-input.md) 已收到纯 2F6B 源的真实 before，接下来需一道精确冻版，保留已签背压，不用旧 Net 整件覆盖。独立双验：其一是同端口重启、旧回调不得删新缓存、健康 peer 继续；其二是 gap/撤权断掉积压旧意图、主线程退役，未重获授权不恢复。既有组件证据不代签，无任何正式写窗，不混到 QA 回环版。

[旧 3857 首帧作者回执](../../_Work/first-frame-14/result.json) 12轮，正常冷完整约48–68ms、人为逐项等20ms约230–233ms；非新版或公网证据。资产后继只在独占候选试未开始的同键画面替换，保可靠资产相对次序。T4-08 原生小人也只候选，不占正式 Host 窗。

**纯 2F6B 独立回执已齐**：[双向切换三轮](../../qa/Integration-2F6B/switch.json)、[同代纹理缓存 27/27](../../qa/Integration-2F6B/switch-with-cache.json)、[缺件/重登记 18/18](../../qa/Integration-2F6B/capture.json)、[旧 tag1 5/5](../../qa/Integration-2F6B/frame-tag1.json) 共四份均核绑定精确 2F6B。仅受控 TCP/CPU 候选行为；未用默认通配宿主、没有真实 GPU/原版输入或部署。7BEF 仍只测地址参数。

**生命周期/真实 peer 资产同冻候选（仍关闭生产）**：[源码指纹及范围](../../_Work/lifecycle-asset-t407/manifest.json) 已独立逐一核 18 件可读输入，除 StreamTransport（HostServer 窄法）、HostCapturePipeline（按真实 peer 为资产状态键）外，其余 16 件相对纯 2F6B 不变。实际 DLL SHA `5CFE084F1796646C376ABBCCF1D27E083ECB0C6F4E52C9EAC328F286C06F3AA5`，不捆绑 7BEF 游戏 Start、T5、M1 或新快照替换。已交 T5 同 SHA 真宿主退役/重对账，再独立双验；只读核了候选文件，不签行为或正式权限。兼容的真实旧端 C7D9／新端 H+A 同房、仅宿主有 DLC 正常与退出无误授仍待正式授权场景。

## 5CFE 组合生命周期/资源：输入审计、独立票和下一窄窗（待授权）

- [固定输入](../../_Work/integration-m1/lifecycle-5cfe-input.json)与[审计脚本](../../_Work/integration-m1/audit-lifecycle-5cfe.ps1)钉住 5CFE 原 DLL、两份来源与补丁、18 件源码、RimWorld 1.7.5028 rev893 直接引用和 Harmony、本机 .NET SDK 10.0.401。项目根运行 `& .\_Work\integration-m1\audit-lifecycle-5cfe.ps1` 只读审核；加 `-Compile` 在同工具所有者的 `lifecycle-5cfe-audits` 下新建只编译副本。错拿 2F6B 作 5CFE 的证据当场被拒。两次完全独立离线 Release 还原与编译均退出 0、0 警告 0 错误；两份[审计一](../../_Work/integration-m1/lifecycle-5cfe-audits/20261209T223345879Z-f2ce57e8/audit-receipt.json) / [审计二](../../_Work/integration-m1/lifecycle-5cfe-audits/20261209T223349673Z-81cf7301/audit-receipt.json)重复得 `13DA553ECFFEEC4780ADC20099812DBF8FE5A09AB1C9C5FD29B0CA0A220EFF09`；编译参数和路径归一与作者不同，不用该哈希冒充 5CFE 的运行票。未装、未运行任何模组/宿主。
- [同冻证据索引](../../_Work/integration-m1/lifecycle-5cfe-evidence.json)验清三类，不混证：作者三程序实际循环和资产；QA 独立 [生命周期](../../qa/Integration-5CFE/lifecycle.json)两轮（64 槽、35 短连接/轮、慢订阅者不阻断健康线、按当前在线 roster 对账、旧回调延迟→同端口新连接有效），[资产 1](../../qa/Integration-5CFE/assets-1.json) / [2](../../qa/Integration-5CFE/assets-2.json) / [3](../../qa/Integration-5CFE/assets-3.json) 三次真实回环 + 生产公开 OnMapFrameCaptured，先传统再区块或相反，每连接各一网格加一材质，新连接不偷继承，晚退役不令新资源重发。不是实际游戏/画面、无 GC SLA、无 WAN SLA。
- [T5 同冻作者 witness](../../_Work/native-input/host-lifecycle-5cfe-recheck/lineage.json)：真实 127.0.0.1 watcher、同端口同号新对象、33 轮/66 转移的缺口；A/B 在线的新授予真实 TCP 往返，旧意图 0，B 在慢订阅未松时额外约 200ms 仍能继续；UI/画面/投影及原动作尚是替身。新退役契约使用具体 listener、StreamPeer、T2 GapEpoch 与重新获得的 grant、新画面，须在真正宿主主线程提交前再核；过期意图不得移交。另同 5CFE 上游的 [M1 移动桥](../../_Work/native-input/m1-bridge-draft/actual-bridge.json) 真实观察 Event 类型和 TCP、真实原 Session 提交/ACK/关闭，世界/权限及呈现为替身，真 Authority.Open 仅编译不调用。两条 T5 证据不是正式操作或批准，独立 T5 固定同 SHA 才可另签。
- **消费者围栏**：静态 HookPeerDiagnostics 的三个正式订阅只写日志；旧通知延迟、重启复用端口和整数 id 可带来日志歧义，不构成身份、资源、镜头或动作更新。资源改用真实 StreamPeer 弱表，帧从实际在线对象按需取账本；两种发送方法不改。原 HostCameraControl 仍按实际 peer 弱表、当前 listener 的 inbox 和相机 epoch，仅负责视口，不订阅通知。不存在任何实际授权、M1/T5 注册、新动作或用户可见权限。生命周期改的是在线状态与诊断发布的分工，不是承诺守住每条诊断或更改单机权限。此版默认 Start 不变，实际游戏/日志线程安全未开机证明；7BEF 测试入口保持原样。
- **未开生产窗**。正式精确 before 与 after 已核，在 [索引](../../_Work/integration-m1/lifecycle-5cfe-evidence.json) 记录。若 root 签并指定唯一写者，先同时核两件 live SHA，在独占目录将 Net 的三个窄块和 Host 的五块预演，核两件 after 合格后始写；逻辑同一写窗 Net→Host，中途不开任何真实实例/不产组合；两件双核、输出新冻版再验。若任一 before 不匹配，不写任何一件；异常停止并如实报告，不盲改或回滚并行文件。latest-frame 基于同一 StreamTransport，严格另一个窗：本窗退还且新冻版独立 QA 后，才能对后来的实际 SHA 重锚，并按新的整合冻件独立复查队列/依赖顺序和恢复，A089 旧成绩不能搬票。M1、T5、UI 权限、7BEF 一律不进入。

**复跑补充**：[同冻可执行入口与指纹](../../_Work/integration-m1/lifecycle-5cfe-replay.md)。独立 CWT 真程序必须使用 5CFE 专属 AssetTest（旁置 DLL 亦固定 5CFE），不能执行旧 72BB 项目；作者同运输控制 F81B 仅保留旧资产策略，两路径每线从 2 网格+2 材质变为 5CFE 的 1+1，不代替独立结果。A089 明确与 lifecycle 同时竞争 Net **和** Host 两个物理文件，按先生命周期同冻→退窗→以两件真实新哈希重锚回归→待审排队。当前仅等 T5 independent，同窗未开。

## 5CFE 两件正式退窗：362F 双冻结，等待新 SHA QA

- root 同意后，T2 是唯一正式写者，仅 StreamTransport（E33D1387→BCC16240，三块）、HostCapturePipeline（E6EFB377→E316E81D，五块），两件同窗完成即退还。[作者落盘回执](../../_Work/lifecycle-asset-t407/applied.json) SHA `C1BA1C38262982C3A0BD98E3B5E869F034EE32371E3269A11BB14260DE571124`，[整合方独立原字节预演](../../_Work/integration-m1/lifecycle-5cfe-encoding-proof-20261209T223647904924Z-a49332f/receipt.json) SHA `BD82EA00349AFA86EA89295F135CCDC0E9C0B391B38F18180DA08BB53E8EB0B6`，保留 Net UTF-8 LF 与 Host UTF-8 BOM+CRLF；人审统一换行 diff 不直接贴 live。
- [正式 live 18 件快照与双 Release](../../_Work/integration-m1/t4-only/t4-07-lifecycle-live-20261209223730832-72264f/build-comparison.json) SHA `9E82FB410E9CD6F381D005323FD055FDB81A35BD7912D28D3CC60B24AA58E5AF`。两次独立还原/编译 0W/0E，均是 `362F6DA8834482A59DC611B4D5C5ABCA0910563B5D255E9CC845A4E7A41392E5`：[首次正式快照构建](../../_Work/integration-m1/run-20261209T223731067Z-61a1bf49/result.json)、[第二次](../../_Work/integration-m1/run-20261209T223736154Z-7d872f67/result.json)。两次构建前后核了 18 件当前指纹，M1/T5、A089、7BEF 启动参数变体均不进入。默认权限与正式游戏仍未启。安装/运行件未交换，开发模组 DLL 仍 5F3180DF。
- 5CFE 的 [另独立 43E7+5CFE 真 TCP](../../qa/M1Input/m1-5cfe.json) 三轮×三 peer，实际 Event/回执、A 在线撤权和 C 已读时真掉线晚包均拒，B 保持；世界效果、UI/真实呈现为替身。它只签 5CFE 联合 T5/M1 夹具，不签 362F，也不能代签独立在线通知缺口的新授予。独立 T5 gap 处另跟。
- **后续单独票**：发 362F 做真实回环生命周期/近阈值/资产两路线，以及 T4 同代、依赖顺序；不要用默认通配宿主。待这份 exact 又齐，A089 最小差异才在当时 BCC/E316 的两文件重锚，单独新 SHA、独立顺序和负载证据。T5 的私有单 inbox 提议 0AC1242F 另触及 Net（收包真实 peer）、Viewports（HostCameraControl.Pump），也不能争同一正式文件；T5/M1 都没有生产权限或 World 注册。

**T5 H+A 只读接线候选（未开始游戏）**：评审建议用 362F 精确 18 文件作为纯源码基线，保持 HostCameraControl.Pump 两参默认 null、没有输入 sink 或命令注册。既有 0AC 的附完整 peer、输入暂存/派发和旧 27D4 都不应随诊断进来；7BEF 的专用回环启动仍只可作为未来另审逐方法重放的来源。UI 及窗口观察必须不消费、无实际 Present 就不签、无任何动作权限。本轮只许独占 `_Work/native-input/ha-readonly-trace` 的契约与独立编译，无正式 Render、Net、Viewports 写窗；与 A089 同时存在候选、不得同时写正式物理文件。

## 362F 核心独立回执；A089 两件真实重锚（只候选）

- 362F 独立核心已过：[生命周期两轮](../../qa/Integration-362F/lifecycle.json)，同端口旧回调延迟、在线重对账及 64 槽；[公开捕获两路径 1](../../qa/Integration-362F/assets-1.json)/[2](../../qa/Integration-362F/assets-2.json)/[3](../../qa/Integration-362F/assets-3.json)，新旧真实对象号码相同但每线各一网格/材质，不洗掉新账本。各 JSON 内证明确为 362F；常态/阈值/其他回归继续单票，不是游戏启动。
- 原 5CFE × T5 现另有[独立重对账](../../qa/HostGap5CFE/independent.json)（SHA `6F621DFEED087AA05BF79A14A7737B95E22F1F886ED772498B103843F2AE5AA4`）：F30D 控制件 + 5CFE 真宿主，三轮 gap 0→1/峰值64；两在线端旧锚点、旧/未发布画面、跨端旧 nonce 都拒，TCP 新凭据后各只解析一次，有晚 hint 时 B 仍可。与 43E7→M1 TCP 夹具是不同私有证据，无真实窗口/世界权限，不能迁 362F。
- A089 从原本的 2F6B 以三方方法片段重锚到 362F：[来源与两个前后 SHA](../../_Work/integration-m1/t4-only/t4-07-latest-rebase-20261209224008454456-216b80/rebase.json)（18 件，仅 Net `BCC16240…→0FD35DDA…`、Host `E316E81D…→A212A718…`）和[人审核窄差异](../../_Work/integration-m1/t4-only/t4-07-latest-rebase-20261209224008454456-216b80/review-narrow.patch) SHA `8E507B346DDFA5C8E12F5094CC52BE95541D7258CD47324CBC2255320A634EBB`。净体三方无冲突；手工确认首部只 Net 加 Numerics、Host 复用既有 RuntimeCompilerServices。StreamHostServer/Client transport、StreamPeer receive/dispose、Host Start/Stop 块逐字保留，真实 StreamPeer 资产键与两处 BeginAssetFrame、CAPTURE 漏计、旧无可信图时 unkeyed wrapper 不变。
- [同源编译](../../_Work/integration-m1/t4-only/t4-07-latest-rebase-20261209224008454456-216b80/build-proof.json) 0W/0E，实际新 DLL `0D7B76F3E9DB867C681ACA1CEAF24830B8935BE244746DDB81CBE0A316FB5D04`，独立 30 项已派 QA；不移旧 A089 票，不声明实显或远网。正式 Net/Host 没改，无 T5、QAbind 或 RELIABLE-RESOURCE-16。若日后通过，仅 root 可签对应两件的唯一生产窗。
- [逐方法物理窗 DAG](../../_Work/integration-m1/write-windows-362f.json)：T2 latest 触 Net 的 StreamPeer 出队/尾替换与 Host 的 map/同路帧提交；T5 0AC 触 Net IncomingPacket、StreamPeer.RecvLoopAsync 和 HostServer_ACCEPT 的真实来源/缺口盖戳（同物理 Net），再触 Viewports 的 CameraControl.Pump 单收件 + 私有 Source/Input；T4 小人 08b 实头身/姿态是 Check.dll，08c 仍查原生节点实际产出，未来仅 target terrain 组装需要 Host send 口（不动传统分支），推广才需 CameraControl＋新 coverage 协议，旧 PartialTerrain 不能偷塞 Pawn，默认不互动。独立候选互不等待；实际写窗每相交物理文件单写，先 latest 取回同版票、获批并归还，再按现场 SHA 鉴别 T4/T5 的最小范围；不合 T5、H+A、或可靠资产预算。

## latest-frame 正式退窗：可复现落盘与独立实线复跑

- 私有 0D7B 的[新 SHA 真实 TCP 队尾 30/30](../../qa/FrameQueue/latest-0d7b.json) SHA `4A73781CAA3F31FB8F315560D0340AFF94ACBBA6A4C21960C5260D717F87DA9C`，三轮各 10 情形。只有同键相邻未送尾可替；已开始字节照原发，可靠定义是屏障，地图对象、视口 epoch/rev、矩阵、掩码或雾/普通/区域路径不同均不混。该 probe 使用真实 StreamPeer+typed trusted key+解码，实际玩法/地图/画面仍不在此票。
- root 授予同一两件独占正式窗，T2 经完整 18 before/after 守卫，落 Net `0FD35DDA…`（4 原字节锚）/Host `A212A718…`（5 原字节锚）后即退。 [作者回执](../../_Work/latest-frame-15/live-362f-pair/applied.json) SHA `7B31E11F6D25BB3AF1D6960E8F971043534B5E2304D233236BC51404261C1544`；其余16件不变，无资源预算/权限/T5/M1/QA入口。
- [实际 live 18 件新冻结与双 Release](../../_Work/integration-m1/t4-only/t4-07-latest-live-20261209224403252-65d1d7/build-comparison.json) SHA `26B0172E70FC84E036C2F8D8B6A9A1A4E2C9F8ABDE9117DA0BFED600C15AB3F4`，[第一独立构建](../../_Work/integration-m1/run-20261209T224403375Z-c5ce8b55/result.json) / [第二](../../_Work/integration-m1/run-20261209T224407445Z-31c7efde/result.json) 都 0W/0E，输出与私有 QA **逐字节同一 0D7B**，非新 SHA。仍请 QA 对正式冻路径映射实际验证的源路和顺序另留票。重连后做全18校验再恢复编译，未盲写任何 shared live file。现有 QA-only 7BEF 指纹不变，运行件仍 5F3180DF，未开游戏或部署。
- 362F 的[常态 36/36 实际解码及 0 误拒/额外热定义](../../qa/Integration-362F/normal.json)、[有界过后次帧重送](../../qa/Integration-362F/scope.json)、[阈值](../../qa/Integration-362F/threshold.json) 各钉 362F 独立，历史范围不挪到 0D7B。
- 并行候选不混最终验收：T4 08c 原生树按需抽取站姿身＋头 [作者 19/19](../../_Work/viewport/pawn-region-08c/checks.txt)，Check DLL 3B79B969…，并非模组或生产镜头覆盖，wire metadata 尚需作者纠正；T5 [C412 只读 H+A 候选](../../_Work/native-input/ha-readonly-trace/fixture/actual-readonly.json) 真 TCP 观察旧/部分源，但原版窗口提交和 Host.Play Update 仍 NOT_RUN，未含 Net/HostCapture 或游戏注册；T2 可靠纹理预算 4ED2 是 A089 独占追加，人工换源缩短但稳定首全帧反而慢 25–45ms，不进最新帧窗，不将组件表现宣称公网无断链。

**正式源重编后的独立 0D7B 回执齐**：[队尾 30/30](../../qa/Integration-0D7B/queue.json)，[公开 Capture 衔接 1](../../qa/Integration-0D7B/assets-1.json)/[2](../../qa/Integration-0D7B/assets-2.json)/[3](../../qa/Integration-0D7B/assets-3.json) 各走真 loopback，普通/区块相反次序，重启同号不同 peer、迟退不清新账本，每线一网格＋一材质且定义先于引用；[常态真素材36/36](../../qa/Integration-0D7B/normal.json)，没有误拒/额外热定义。原始五份均实核内嵌 0D7B，不以私有候选或362F代替；这不是游戏、真实屏幕、实玩权限、全负载或无断链保证。当前 latest 已完成本机源码级窗的功能核验，不开放游戏/安装。

## 0D7B → 1CD0 私有 H+A 审计（不可安装、未运行游戏）

- T5 141E 的 5 处只读/回环改动＋4 个私有诊断从 362F 重锚到正式 0D7B：[22 件来源与证据](../../_Work/integration-m1/t4-only/ha-readonly-audit-20261209224646619742-1adb43/ha-audit-source.json)，SHA 24929B62…，review diff E7EB2473…。Net 仍逐字 0FD35DDA…，Host 保全后段实际 latest/捕获原代码，不写正式。只有独立合法的回环旗才允许私有启动角色，观察旗另启相机/本次帧事实；没有 0AC/M1/T5 玩法权限、4ED2 预算、T4 小人或旧 7BEF 覆盖。
- [Release 构建](../../_Work/integration-m1/t4-only/ha-readonly-audit-20261209224646619742-1adb43/build-proof.json) .NET 10.0.401 / 1.7.5028 rev893，0W/0E，DLL 1CD0864CE2288E1F5A1B7228ACF102E1CF16F4CC060F6D5A90280AD284D06A19。[纯 CLI 直接核该 DLL 政策 16/16](../../_Work/integration-m1/t4-only/ha-readonly-audit-20261209224646619742-1adb43/options-policy/policy-receipt.json) SHA 7CD8437F…：缺旗/重复/赋值/非字面地址/非法端口都拒，合法 127.0.0.1 只是判定值；未调用 Host.Start、Socket、RimWorld 或观察采点。
- [实际目标纯只读 RimDeploy 审计](../../_Work/integration-m1/t4-only/ha-readonly-audit-20261209224646619742-1adb43/deploy-plan-inputs/actual-target-audit-plan.json) 退出0，四件 About、LoadFolders、DLL、deps。变化仅 DLL 和新增 deps；About/LoadFolders 字节不变，0 删除/未解决项，无源码。SHA 2DF09DBD353F810E57798A154110DEAF155F84E1F1D0987054CA89AD215E3DF5。清单强制 audit-only，不保存 confirm token，拒 apply；普通 Mods 只做影响核查，不是批准部署本候选到正常游戏；实装仍 5F3180DF…。
- [新 H+A 被动前置](../../_Work/integration-m1/t4-only/ha-readonly-audit-20261209224646619742-1adb43/ha-preflight-no-launch.json) SHA CAB348AB…；两旧游戏进程仍在且不动；旧 27480/8095 保留。新 127.0.0.1:27481 检查时无人监听，不是预约。任何 RimWorld 运行中 RimDeploy 会拒 apply。不退出旧实例，不创建新 H/A 数据目录，不读普通存档、不调用 GABS。
- [最小未来审批边界](../../_Work/integration-m1/t4-only/ha-readonly-audit-20261209224646619742-1adb43/ha-approval-boundary.json) SHA 767DECEE…。先补实际 native packet→正确 map slot/WindowRenderContext→真实 Queue.PresentKHR、Windows 观察导出、Play 与原版事件只听；现为 missing/NOT_RUN，绝不以 outer Success、fixture 或缓存最新造阳性。独立审核新精确 SHA 后另选专用真实 QA 安装，审 manifest + plan；若全局进程门仍挡住，另经授权由用户正常退出，不杀或绕过、不直接拷贝。部署许可和新 H/A 双开许可分开；只用新数据目录与测试档、没有第三端、没有世界动作。现在未请批准，不建议安装缺采点的诊断件。

## 1CD0 → 4D5C 原生只读链离线合成（无调用者、未注册、无实机）

- [来源指纹](../../_Work/integration-m1/t4-only/ha-native-audit-20261209225044579420-f259f3/native-audit-source.json) SHA E6AC1958…：1CD0 的 22 件私有源逐字保留，独加 OptionalNativePresentLink.cs（174259A5…）；原作者 2E4C 源 5A6EAD39… 不被改。 [窄对齐 diff](../../_Work/integration-m1/t4-only/ha-native-audit-20261209225044579420-f259f3/native-author-alignment.patch) SHA D0EF8D88…：统一使用已有两个显式开关，不增第三旗／默认无调用者；Windows 系统和 Waylith/RimWorld/Brutal.Vulkan 三个实际程序集 SHA 检查与 Harmony 已安装检查保留。限定真实 native slot/payload 及相同 WindowRenderContext，原生设备须等于该 Window 的 RenderContext.GraphicsDevice，错设备独立拒因，错窗/委托/表面代不得计阳。原 Queue/VkResult/异常照原样，Play、Event、M1、授权、World 无接线。
- [两个独立 Release](../../_Work/integration-m1/t4-only/ha-native-audit-20261209225044579420-f259f3/two-compile-proof.json) SHA 784B03D4…，均 23 件、0W/0E，同输出 SHA 4D5C0CA4DD3093429CB0509AE1BCEBF1D4C23C63B8F60B27479FCA620EC53202；一份 [_Work/integration-m1/run-20261209T225054841Z-1689538e](../../_Work/integration-m1/run-20261209T225054841Z-1689538e/result.json)，另一份 [_Work/integration-m1/run-20261209T225059049Z-b191fa88](../../_Work/integration-m1/run-20261209T225059049Z-b191fa88/result.json)。两遍都无注册、无启动、无部署。交独立 QA 该 exact 只读负查，不允许用双旗调用安装；双旗本身不能自动装 hook。
- 4D5C 仍没有所有者实际调用、真实 host FrameSnapshot/packet hash→同一 replay/native 帧的因果链、诊断导出、Play 正例或原版 Event 观察。现实窗口队列、主线程、双进程全部 NOT_RUN，不可把外层 Success、相似帧号或历史证据当作当前真图或验收。T5 私有 replay-payload-link 可并行，不自动被该 stage 引用。
- [未发送的最小审批草案](../../_Work/integration-m1/t4-only/ha-native-audit-20261209225044579420-f259f3/ha-runtime-approval-draft-NOT-SENT.md) SHA BF062164…：要等未来精确 native 关联/导出、已独立证据、确切新的包和 QA 真实目标。若进程门要求，正常退出另询；部署审批、实际两个进程与新档的运行审批分开。现 1CD0 实际目标 read-only 差异审计不是 4D5C 的 apply 输入，没有保留可 apply token，不向用户提前请求批准。

### 4D5C 独立负查＋H+A 启动前校验（只读、当前必拒）

- [独立缺旗](../../qa/HaReadOnly/Frozen4D5C/none.json)/[只有回环](../../qa/HaReadOnly/Frozen4D5C/loopback.json)/[只有观察](../../qa/HaReadOnly/Frozen4D5C/trace.json) 三种真实调用 TryInstall 均 false、未挂 hook；[双旗](../../qa/HaReadOnly/Frozen4D5C/both.json) 只调用策略，绝不执行安装。五个 VkResult 原样退回，不产生 queue receipt。[23件精确源码静态](../../qa/HaReadOnly/Frozen4D5C/static.json) SHA 65038DCE…，检查错设备/错窗口/缺队列与歧义拒阳；不是实际错 GPU/窗口的运行试验。
- [当前草案](../../_Work/integration-m1/ha-launch-audit-4d5c/draft.json) 与 [执行型只读校验器](../../_Work/integration-m1/ha-launch-audit-4d5c/validate-ha-launch.ps1) SHA EA84553B…。只核固定的 4D5C 源/二次编译和实 DLL，唯一专用批准 QA Mods 根（绝不使用普通 Steam Mods）、两个分离新数据/诊断目录、精确两角色两旗和字面 127.0.0.1:27481，拒引号劫持/额外参数/路径跳转、核真实计划+已成功 apply 事实且全四件哈希，不接受 audit-only。端口仅被动查不预约；不写、不扫描普通档、不创建测试档、不启动、关闭应用、绑定或部署。
- [15 个实际前置负用例](../../_Work/integration-m1/ha-launch-audit-4d5c/selftest-20261209225423216/results.json) SHA 3C32E81B…，退出码全部 2：例如同一路存档、越界导出、第三端、普通安装、额外/重复/错旗和自称已接线均拒。当前已核 exact DLL，27481 被动无冲突，两旧进程保留；没有专用安装、H/A 新数据、正式 manifest/部署回执。4D5C 还没有授权 runtime caller、host bytes 与实际 native 队列的因果关联和本地导出，硬性拒绝，修改草案真值不能解锁。批准、部署与实际双进程取证由未来新候选另做，运行前不要求或捏造未来的游戏回执；后验 judge 仍由独立 QA 负责。

## 4D5C + A3EE → 49A8：真实接收字节与真实 native 观察的私有逻辑连接

- [24 件来源冻结](../../_Work/integration-m1/t4-only/ha-native-payload-audit-20261209225545323826-21d1d2/native-payload-audit-source.json)，[窄差异](../../_Work/integration-m1/t4-only/ha-native-payload-audit-20261209225545323826-21d1d2/review-narrow.patch) SHA 34B02E78…：4D5C 只改私有 ClientReplay、HaPrivateSources、OptionalNativePresentLink，新增 A3EE 固定 ReplayPayloadLink；Host/Net/项目/正式 Source 没改。复用原本两个开关的本机有效连接守卫与原追踪，绝不启动或安装 observer；本地接收失败不能启原版事件、命令或 M1。
- 原 reader 真接纳设置 _latestFrame 后取实际内层字节 SHA，原 Build 实际返回 MeshDrawFrame 才建立弱对象。撤来源、代际变化、断开、替换观察器、重复/复用对象各拒；原生只接受同一个当期 RenderFrame 的唯一活跃原生 Map slot+同一实际 MeshDrawFrame+正确窗/GraphicsDevice/表面。进入原生与实际 Queue 返回后在 graphics 锁外再验；撤销/歧义/没真正 Queue/错窗不挂来源哈希，VkResult/原渲染分支不改。没有二次取最新/按模糊时序/本地数字拼接。
- 最小未来导出字段（现只限内存，未落盘）：客户端连接 stamp + raw generation + source boundary + acceptance/build ID、wire frame、来源 kind 与 payload 长度/内层 SHA、存在 Region 才带 host epoch/map/view/content；native 端带本地 frame/map slot/window/surface 代、原 queue outcome。记录准确叫本端接收和实际选中数据关联，不等于宿主实际写出、是否扫屏或适用权限；TrustedHostFrame 与 Interactive 永远 false。宿主真实送出关联、已授权 observer runtime caller 与只读导出未接；实机仍标 NOT_RUN，未问运行批准。
- [双离线 Release](../../_Work/integration-m1/t4-only/ha-native-payload-audit-20261209225545323826-21d1d2/build-comparison.json) 两次精确 24 件及输入 SHA 一致，同产 49A80160BE899FF3CBACF616C92812907E28BA0E9FE687105142EA2B24DAE663。首次 `run-20261209T225556580Z-bb88ae2c`，重连后用新 `run-20261209T225652922Z-02d95fb8` 做第二次，不覆盖旧的中断目录。新 SHA 已交独立 QA 只读/负测试，旧 4D5C 和 A3EE 行为不能代签。安装与旧应用均未动。

### 49A8 启动前与专用只读输出底线（一直拒至实际 caller/出口）

- [49A8 专用前置](../../_Work/integration-m1/ha-launch-audit-49a8/validate-ha-launch.ps1) SHA 4A10F57E…，不会启动/关闭/监听/写游戏目录或部署。核 exact 49A8 和各自双旗、专用真实安装及 four-file RimDeploy 实际提交、目标文件/哈希、两个分离新、空的 slot 和新端口。声明就绪或提供形似证据都不能解：49A8 源级未接授权 runtime caller、真实 Queue 与可审导出，预检硬拒。只读实际观测仍有两旧进程，27481 被动无占用并不预约，未准备新 slot/目标。
- [14 条实际负测](../../_Work/integration-m1/ha-launch-audit-49a8/rechecked-20261209225931781.json) SHA 2E30B05A…，全部 exit2：额外旗、异常远端、本/另一端 Saves、Config、普通 Mods、上溯、角色相同输出、假已就绪、假 host-send、普通路径假凭据均 fail closed。没有启动、写出或修改任何数据根。
- [独立输出规格（不是真正授权 marker）](../../_Work/integration-m1/ha-launch-audit-49a8/output-contract-NOT-A-MARKER.json) SHA D20BB4BE…：仅每角色新 DataRoot 的空 Receipts 目录、固定 host-readonly.jsonl / client-a-readonly.jsonl、CreateNew、不覆盖、不接受任意路径、全链无重解析。核真实 Verse 保存根与双旗/参数同一，拒旧 `.verify`、普通存档、Config、Player.log/Mods。角色待未来正式审 precise marker；本轮不生成 marker，不补文件假通。
- T5 正独立准备 claimant/runtime caller 和有界本地 sink，仅 client 真实本机连接后考虑挂私有观察；不往 49A8 夹带新件。Client local replay 真队列观察与 host actual WriteAsync 完成是不同见证，当前 host actual send 没接。首次只读 H+A 如未来批准，若只有客户端来源得据必须留宿主 NOT_WIRED，不能宣称真正两个端到端帧相互证明或输入权限。

**49A8 独立 exact 三档与 24 件源均已落**：[无旗](../../qa/HaReadOnly/Frozen49A8/default.json) 不建立连接，[仅回环](../../qa/HaReadOnly/Frozen49A8/without.json) 实收但不启观察，[双旗](../../qa/HaReadOnly/Frozen49A8/with.json) 真实 TCP 解出三个帧的原始 SHA；两个 wire ordinal 都是 460 的消息保留各自原 SHA、未知旧来源不发明 host scope，换源撤旧；实际新 TCP 仍 raw generation=1，却是不同观察器与身份。没有 native packet 只得拒绝。 [24 件静态签关](../../qa/HaReadOnly/Frozen49A8/static.json) SHA 93163CCD…保留原返回、无注册、无导出及毫无输入权限。实际 host 写出 NOT_OBSERVABLE、Vulkan present 未运行，勿挪进未来 caller/export 候选或实机签。

**下一窄 caller/export 待验协议**：[精确审查清单](../../_Work/integration-m1/ha-launch-audit-49a8/runtime-caller-export-review.json) SHA 4C8D0531…，仅可在私有副本现有 UIRoot GUI 后置加诊断 tick/boot（不消费、不改渲染或世界）和独占 sidecar；未经另审的其他既有文件不碰。核真实运行根、角色、同案 marker、字面回环端口、DLL、唯一新空 Receipts；主机不装客机呈现钩，独立校验错条件无文件/钩、字节/条数/时长上限、丢弃及拒因。作者未交 exact 时不读取/引用未冻结目录，49A8 始终不运行。


### QA 客机真实窗口首验前置：4372（2026-12-09，仍未运行）

- [25 件 exact 来源](../../_Work/integration-m1/t4-only/ha-native-payload-audit-export-202612092303579382031-768f74/local-export-source.json) `FEF89D61…`：49A8 的 20 件逐件保持，精确四改一新增，不使用正式工作树全量覆盖，不带 M1、T5 下令、Host actual write 或新 transport。两次独立确定性 Release 均为 `43722F3F7AA7C6D433F8E7C4374146BAB369C691857825F9BE7B20BE25FA1C9F`，[比较](../../_Work/integration-m1/t4-only/ha-native-payload-audit-export-202612092303579382031-768f74/build-comparison.json) `787DB78A…`。作者 `510A667A…` 不同 DLL 的票不迁移；现同 SHA 复验由 QA 认领。历史 49A8 仍缺 caller/export，不提升旧票。
- [正式 RimDeploy 只读审计](../../_Work/integration-m1/t4-only/ha-native-payload-audit-export-202612092303579382031-768f74/deploy-plan-inputs/ordinary-steam-target-AUDIT-ONLY-plan.json) `676EB4D0…`，普通 Steam 根只用于验证 plan 输出，绝非可写测试目标；正好四件，只有 DLL 内容不同、增 deps.json，无源码/无需退役/零 unresolved，未保留 apply token。标准 Mods 的实际 DLL `5F3180DF…` 前后一样。专用 QA 游戏根仍未选。
- 当前工具比历史单一「全局拒绝」更细：允许其他在运行实例时仍验证所有实例的 ModsConfig 没有目标 packageId。既有两个旧 RimStream QA PID 24264/29824 都启用 `sanguodxj.rimstream`，换专用 Mods 仍不能并存部署同 ID；当前保持两个进程不动，若需要 apply 必须先另取正常关闭授权，且专用计划已准备。实机 A/B 并存启动从未测试。27481 被动无监听、不作预约；旧 27480/8095 未接管。
- [两层可申请范围（未发送）](../../_Work/integration-m1/t4-only/ha-native-payload-audit-export-202612092303579382031-768f74/client-local-present-approval-draft-NOT-SENT.md) `13A38E7E…`，[阻塞清单](../../_Work/integration-m1/t4-only/ha-native-payload-audit-export-202612092303579382031-768f74/client-local-present-blocked-state.json) `E6E7AFD9…`。首验最多仅 H+A 新目录、IPv4 回环、固定双旗、A 本地真实 Queue.PresentKHR 准入，H 只作相机/观看搭档；部门真正发送、实际上屏、互动/M1/同房及完整玩法仍不可用这一票证明。授权/角色 marker 均不创建，仍未部署或启动。



### 4372 独立负向复验与多实例查明

- [QA-35 exact](../../qa/HaReadOnly/Frozen4372/static.json) `F8467BDA…`：两个编译目录各自真运行四档 ×18，双旗而不合规路径拒绝，Win 文件硬链接/符号链接、目录联接用私有夹具实际拒绝；未创建正式标记、未触发正向 hook 或 GPU。QA 的 `wrong-root` 不算对一个真实已批准 profile 的运行。
- 用户要求复用现成多实例能力，不复制第二套游戏：已停所有安装副本准备。实际本机 GABS 1.1.0，旧 H/A 两个 game id 是专用 profile，运行态记录 PID 24264 / 29824，**同一个可执行文件及同一个 Mods**（两个 `-savedatafolder` 仅隔离存档/配置/缓存，各可选启用不同 packageId）。GABS 官方本地帮助/source 文档支持每实例 args/env/working dir，并未提供 Mods 根替换；本机默认与旧 RimStream GABS config 均未配置 modsRoot 入口。RimBridge 只控制已加载模组/原版启用集合，非同 ID 两份 DLL 读取路径；RimMod 规定写入正式 Mods 唯一工具是 RimDeploy。
- 原生 1.7 的 `RimWorldWaylith.Bootstrap.ConfigureRuntime` 取 `Environment.ProcessPath`，`GenFilePaths.GetOrCreateModsFolder` 从其对应数据目录父级选择 Mods；GABS 改 cwd 不是重定向。常规同一 Mods 的两份同 ID 会被 ModLister 去重，RimDeploy 的官方允许其他实例策略也在运行实例启用精确同 packageId 时拒绝，即使改用另一个物理安装根。**多实例支持属实，但当前尚无可验证的已存在的「同 packageId 不同 DLL 并行」装载／正式 staging 入口**。不为规避检查改 ID、不动旧实例、无拷贝或盘写；若预配置方式已存在，只需拿到它的入口和每实例 resolved root/候选 SHA 证据，才复验可见的独立审批和配对动作。
- 原「另建专用安装」已撤，不是唯一技术路线。停办前只读盘点：Steam base depot 294104/2225664268872904678，1,685 文件中 1,684 匹配，唯一 `RimWorld.exe` SHA1 与官方记录不符（候选副本旁两个不同名称亦不符）；不拿本机其他可执行文件当干净发行件，不修复/下载 Steam。原定目标/独立数据目录均尚未创建。这里也没有动原装文件。
- 独立的 08i `60A4…` 五改两增与 live 0D7B 逐件核对（13 受保护文件原样、M1 外部且不碰、4372 不带 08i）。当前单写窗按 root 批准交 T4，仅 7 件实验小人区域，生产写完再单冻交 QA，不与 H+A 合并。

