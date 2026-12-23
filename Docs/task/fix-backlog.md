# RimStream 待修复项与实机补跑任务清单

<a id="coop-recovery-qa"></a>
## 双端实机补跑 · 指令回放、局部恢复、长帧与可见性

**R5 部分实机结果**　`7D3DD15A` 已部署，8 套 1,913 项检查和 97 项契约通过。初始对账一致，短断出现完整重载，暂停后仍有单个 Pawn 组件漂移，客机出现 Lords 长帧及图形初始化异常。五项验收尚未全部完成，按 [R5 六项修复](../task.md#r5-fixes)补测。

[主任务板](../task.md#task7) · [自动化回归](../../Tests/Universal/RecoveryBoundaryChecks.cs) · [整合包冻结清单](../profiles/sandaguojiang_570_frozen/README.md)

**统一准备**　仅由一名测试员驱动隔离主客机。按仓库 AGENTS.md 构建主程序集和测试桥，用 rimdeploy 核对 plan、退出游戏后原位部署并复核集合与 SHA-256。使用隔离配置和同一存档，确认 570 项顺序及双方实际加载的 DLL。回执写明版本、运行标签、故障注入点、恢复时间和未恢复项。工作台沿用历史增量覆盖，本轮只统计实际执行的结果。未执行、上下文不可达、无后续采样均单列。

| 状态 | 编号与优先级 | 双端步骤 | 通过条件 |
| --- | --- | --- | --- |
| [ ] | COOP-QA-01 · P0 | 正常游玩时修改工作优先级、菜单命令与任务状态。分别在无未决操作、目标暂缺、命令发出未确认时短断 3 秒。补测交易中断。 | 记录断开来源、是否重载、断前和恢复的序号、重新可操作耗时。回放失败不越过缺口，目标可用后双方最终值相同。无重复执行、扣款或弹窗。普通短断无需再次批准。涉及未决交易的安全回退单独记为降级，不能算无重载通过。 |
| [ ] | COOP-QA-02 · P0 | 客机编辑检查面板或 Gizmo 滑条，在 350 ms 抑制窗内让主机移除、替换、搬运对象，再测其他对象仍有失败的场景。 | 等待超时及后续同步，核对延迟记录、已接收与连续应用序号。权威移除只清对应对象，旧值不复活，不同地图、不同对象的真实缺口仍保留。验证正常选择、移动及后续操作回显。 |
| [ ] | COOP-QA-03 · P0 | 在两个分区制造不同实体漂移，先复核无关分区，再测迟到、被抑制、同目标成功及重复报告。检查实际殖民地命令失败后的隔离和恢复。 | 无关报告、仅发出摘要、局部重试尚未确认均不能宣告恢复。只结清对应实体和序号。确认后再次核对两次，不重复累计，不影响另一对象或玩家。 |
| [ ] | COOP-QA-04 · P0 | 同档同视角分别采集正常 1 倍速、稀疏与密集烟气扩散和消散、重连追帧。覆盖网格边界与跨区块，主客机同时记录原版帧率。 | 对照 P10、中位数、最长低帧段与慢调用峰值，列出 GasGrid 反序列化和网格更新耗时、WorldReferences、Lords 与待处理队列。核对气体增删及时可见、无残影。旧版 944 ms 单次异常仅作定位线索，需同场景复验。 |
| [ ] | COOP-QA-05 · P0 | 完整整合包首次入图、切图、重连后检查曾在后台加载图形失败的物品、角色装备和特效。对比主机及单机同档表现。 | 检查贴图、颜色、选中信息、Gizmo 与实际操作。无重复初始化副作用、无旧世界对象刷新、无反复刷堆栈。仅捕获异常或跳过初始化不能算视觉恢复。 |

**统一收尾**　按 AGENTS.md 在全流程随机抽取 5 个节点配对检查画面并立即清理临时截图。跑前跑后采集双方完整性快照、比较结构和字段，运动中的对象按 ID 跟踪，必要时短暂停稳复核后恢复原速度。记录 VerseErrors、VerseWarnings、引擎 WARN 重复和 launch.log 增量，核查 RimCoop.Status、ModCompat 及全部回退、隔离、转发、拒绝计数。明确区分主动注入、自然异常及严格验收结果，不用“已恢复”替代零异常门禁。结束或中断后恢复隔离配置并清理临时文件。

<a id="r4-review"></a>
## Round 4 · 提交审查新增修复清单

[主任务板](../task.md#r4-review) · [协同分配板](round3-allocation.md) · [Task 5 验收矩阵](task5.md#task5-live-acceptance)

**状态**　R4-01～07 来自提交 `4d5cc91`，R4-08 来自审查时未提交的 T5-02 代码。`R4-01`～`R4-08` 全部代码修复与隔离离线回归已完成（`dev-r4-parallel-closeout`，`.verify/r4-closeout/receipt.txt` `41/41 PASS`，Release `-warnaserror` `0W/0E`，隔离验证二进制 SHA-256 `BB0DE6103D16F1CA13414205DFA188CE7EC4B141D9521FCBF223946F5F8CEE73`）；其中纯静态分析与批次序列化项 `R4-05`、`R4-07` 已完成离线闭环，涉及双端审批、重连、显示与窗口的 `R4-01`～`R4-04`、`R4-06`、`R4-08` 保留待统一部署双端实测销项。

**证据**　本机 `_Work/review-4d5cc91-01a29902/` 中的 `review.log` 为原始回归，`probe.log` 为附加观察，探针位于该隔离副本的 `Tests/Universal/{RecentReviewProbe,Task2ConsistencyAndReplayChecks}.cs`。修复时应把相应观察改为正式失败断言，保留正常路径和负例。下列复现说明可独立于本机临时文件使用。

<a id="r4-01"></a>
### R4-01 · P0　快照回退必须保留房主审批

- **依据**　[恢复请求处理](../../Source/Sync/ShortDisconnectReplayService.cs#L438) 将未批准分支交给 `RejectAndFallback`，后者调用 [FallbackToFullSnapshotForPeer](../../Source/Mirror/MirrorWorldBootstrap.cs#L862)，最终进入 [StartApprovedSnapshot](../../Source/Mirror/MirrorWorldBootstrap.cs#L641) 并记住批准状态。
- **编码**　分离等待审批、已批准可增量恢复和已批准需全量恢复。拒绝或尚未授权时不允许进入快照队列、记录许可或提升控制权。所有恢复失败分支在排队前共用最终授权检查，保留同一房间已批准成员的无感重连。
- **验收**　关闭自动批准，覆盖未批准、明确拒绝、等待中、授权后、已有有效批准、切档后旧许可。未授权时快照发送量为零，批准记录及 Ready 集合均不增加。有效批准时增量与全量两条路径均可完成。
- **代码与离线回执（`dev-r4-parallel-closeout`）**　在 `ShortDisconnectReplayService.HandlePacketOnHost` 未批准分支返回显式 `ResumeRejectedFallback(NotApproved)` 且不调用快照回退，并在 `MirrorWorldBootstrap` 新增 `IsPeerAuthorizedForSnapshotDisclosure` 统一门控 `FallbackToFullSnapshotForPeer`、`StartApprovedSnapshot` 与 `PromoteResumedPeerReady`（仅 `ApprovePeerSnapshotDisclosure` 与显式有效授权路径写入 `RememberApproval`）；新增 `R401_SnapshotFallbackAndPromotion_StrictlyEnforceHostApproval`，隔离构建运行退出 `0`（`.verify/r4-closeout/receipt.txt` `41/41 PASS`）。待统一部署后补双端实测。

<a id="r4-02"></a>
### R4-02 · P1　二次追赶不得跳过中间状态

- **复现**　第一次复核期间追加序号 4 的普通状态帧，再触发一次原位补修。探针观察到该帧送达 0 次，但主机已放行、客机已报告完成。见 [补修分支](../../Source/Sync/ShortDisconnectReplayService.cs#L536)、[定向发送](../../Source/Sync/HostSyncPublisher.cs#L962) 和 [客机应用](../../Source/Sync/ShortDisconnectReplayService.cs#L645)。
- **编码**　以已确认连续应用的序号为起点，把复核期间产生的普通帧与补修帧按序送达。分开记录已发送、已连续应用和待验证的序号。遇到跳号、历史被淘汰、应用失败或发送失败时停止推进，禁止用目标序号直接填平缺口。已批准玩家才可进入全量回退。
- **验收**　分别插入实体、网格和地图子状态增量，模拟重复、缺帧、补修中再变化及发送队列拒绝。中间帧恰好应用一次，补修对象与无关对象都收敛，未确认连续前不可控制。另核对同房其他在线客机不丢正常更新。
- **代码与离线回执（`dev-r4-parallel-closeout`）**　在 `_catchingUpPeers` 独立维护 `LastSentSeq`，首轮复核期间追加的普通状态帧（含实体增删与刷新）通过 `TrySendContiguousTailFrames` 严格先于补修帧按连续序号送达并进入二次复核；`ClientSyncApplier.ApplyReplayedInnerPacket` 与 `ShortDisconnectReplayService.HandlePacketOnClient` 改为布尔应用回执，内部包解码/应用失败或异常时立即停止推进 `_clientLastContiguousSeq` 并置位缺口；`HostSyncPublisher.TrySendOnePassCatchupRepairs` 不再改写全局 `_lastRefreshHash`，保护同房其他在线客机后续增量发布；新增 `R402_MidVerifyOrdinaryFrames_ContiguousOrder_ApplyFailureHalt_AndMultiPeerHashIsolation`（退出码 `0`，`41/41 PASS`）。待统一部署后补双端实测。

<a id="r4-03"></a>
### R4-03 · P1　无效摘要不能当作零差异

- **复现**　主机世界修订为 0，报告修订为 1，仍然批准恢复。[EvaluateReport](../../Source/Sync/SectorIntegrityReconciler.cs#L245) 对不匹配返回空列表，[恢复复核入口](../../Source/Sync/ShortDisconnectReplayService.cs#L508) 将空列表解释为一致。
- **编码**　显式区分无效、不可比较、有效有差异、有效一致。将报告与当前待复核会话绑定，校验纪元、世界修订、地图、全图范围和预期连续序号。无效报告不得清空重试计数、记作收敛或提前恢复控制。复核超时走有界恢复。
- **验收**　逐一替换上述字段，另测迟到的第一轮报告、重复第二轮报告、合法空图与正确零差异。只有匹配当前轮次的完整有效报告可放行，且仅放行一次。
- **代码与离线回执（`dev-r4-parallel-closeout`）**　`SectorIntegrityReconciler.EvaluateReportDetailed` 显式区分 `InvalidReport`、`IncomparableContext`、`ValidMatch`、`ValidWithDiffs` 并强制核对 `hostEpoch`、`worldRevision`、`mapId`、`expectedSectorIndex` 与 `expectedAppliedStateSeq`（合法零实体空图返回 `ValidMatch`）；`EvaluateCompletedVerifyReportOnHost` 拒绝未进入补修轮却伪造 `IsReverify=true` 的报告、迟到旧轮报告与已放行后的重复报告；新增 `R403_TypedDigestEvaluation_RejectsInvalidEpochRevisionMapScopeRound_AllowsValidEmptyMap`（退出码 `0`，`41/41 PASS`）。待统一部署后补双端实测。

<a id="r4-04"></a>
### R4-04 · P1　诊断扫描不得改变执行策略

- **复现**　注册 `OwnsDraws=false` 的被动提供者。扫描前为 `ExistingProtection`，扫描后变成 `RegisteredVisualProvider` 且回调被阻止。见 [ModCapabilityScanner](../../Source/Core/ModCapabilityScanner.cs#L127)、[MirrorUpdatePolicy](../../Source/Core/MirrorUpdatePolicy.cs#L37) 和 [MapVisualRegistry](../../Source/Sync/MapVisualRegistry.cs#L16)。
- **编码**　拆分纯分析与正式策略安装，报告读取已绑定策略或临时计算，不移除或写入线上决策。按 Update 和 OnGUI 分别声明替代范围，注册存在不等于拥有渲染权。
- **验收**　覆盖无提供者、被动附加、完整替代、继承组件及提供者失效。扫描前后比较策略、实际回调次数和显示结果。反复打开、筛选和关闭报告不改变游戏行为。
- **代码与离线回执（`dev-r4-parallel-closeout`）**　`ModCapabilityScanner` 改用纯只读 `MirrorUpdatePolicy.PreviewDecision` 绝不写入或淘汰线上策略缓存；`MapVisualAdapter` 区分 `OwnsDraws`/`OwnsUpdate`/`OwnsOnGui`（被动附加 `OwnsDraws=false` 不停用原生回调），`MapVisualRegistry` 与 `MapVisualPublisher` 联动维护 `Faulted`/`Unregister` 状态，使提供者故障或注销时 `MirrorUpdatePolicy.ShouldExecute` 自动回退至原生保护执行而不黑洞吞没显示；新增 `R404_ReadOnlyCapabilityScan_PassiveProvider_And_PhaseScopedFallback` 及 `AManaOdyssey.dll` 929 类型实扫通过（退出码 `0`，`41/41 PASS`）。待统一部署后补双端实测。

<a id="r4-05"></a>
### R4-05 · P1　CIL 分析缓存与字段分类

- **复现 A**　单独分析间接写入的辅助方法得到 `WorldMutation`，先分析包含两条同类写入路径的调用者，再分析该方法得到 `None`。见 [Visit / Commit](../../Source/Core/ComponentEffectAnalysis.cs#L144)。
- **复现 B**　读取输入后递增静态整数，只得到 `InputRead, Display`。见 [字段处理](../../Source/Core/ComponentEffectAnalysis.cs#L258) 和 [IsPresentationType](../../Source/Core/ComponentEffectAnalysis.cs#L325)。
- **编码**　缓存方法自身的直接证据，按调用上下文组合间接效果，避免从共享标志差集反推子方法结果。区分直接递归、共享子图和分析预算耗尽，截断结果不得覆盖完整摘要。静态写入独立记录，按归属区分本地表现、共享状态和未知，不把全部值类型归为显示。
- **验收**　对冷缓存、热缓存、反向扫描、共享辅助方法、不同深度及泛型实例运行同一组断言。检查整数、布尔、枚举、结构体、渲染缓存与本地偏好正反例。保留原持久化字段测试和连续 1,000 帧无重复扫描约束。
- **代码与离线回执（`dev-r4-parallel-closeout`）**　`ComponentEffectAnalysis` 按无上下文方法自身与有界子图独立汇总（仅完整未截断、无活跃祖先环路的子摘要写入 `MethodCache`，彻底消除菱形共享辅助方法的扫描顺序依赖与深度截断污染），补齐 `Ldvirtftn` 虚委托目标追踪、`Ldsflda` 静态结构体地址写入与 `ResetForTests` `CacheOrder.Clear()`，并将 `int`/`bool`/`enum`/结构体等值类型静态写入收敛为非显示状态变更（保留 `Texture2D`/`Material`/`GUIStyle` 等已知渲染缓存与 `Prefs` 为 `Display`）；新增 `R405_OrderIndependentHelpers_DiamondCycles_And_StaticValueWrites` 并复跑 `T501_*` 全绿（退出码 `0`，`.verify/r4-closeout/receipt.txt` `41/41 PASS`）。

<a id="r4-06"></a>
### R4-06 · P2　全图摘要分片与完整性验证

- **复现**　同一编码器产生的 8,192 条摘要为 344,106 字节，可解码。8,193 条为 344,148 字节，解码失败。见 [全图采集入口](../../Source/Sync/ShortDisconnectReplayService.cs#L674) 和 [摘要数量限制](../../Source/Sync/SectorIntegrityReconciler.cs#L1315)。此处限制为实体条数，与重连日志帧数独立。
- **编码**　按条数和字节双预算分页，携带复核轮次、地图、修订、连续序号、页号和总页数。按会话限制重组内存及等待时间。所有页齐全且验证通过才比较，丢页不得解释为实体缺失。版本不兼容时使用已授权的兼容回退。
- **验收**　覆盖 8,191、8,192、8,193 及多页大图、长 Def 名、乱序、重复、丢页、超时和切档。验证不截断、不误删、不因单页上限反复整图重载。
- **代码与离线回执（`dev-r4-parallel-closeout`）**　实现 `SectorDigestReportChunk` 双预算分页（单页条数与字节上限）与 `DigestReportReassembler` 会话级有界重组（支持乱序到达、重复页幂等忽略、丢页不误判删除），在 `MirrorWorldBootstrap` 补齐 `ResumeVerifyReportChunk` 入站刷盘与 `CollectExpiredDigestChunkPeers` 超时回收；新增 `R406_PagedFullMapDigest_8191_8192_8193_LargeMultiPage_OutOfOrder_Duplicate_AndTimeout`（退出码 `0`，`41/41 PASS`）。待统一部署后补双端实测。

<a id="r4-07"></a>
### R4-07 · P2　分批纠偏避免重复序列化

- **依据**　[候选批次构建循环](../../Source/Sync/TargetedIntegrityRepairer.cs#L251) 每次增加候选都会重新构建当前子集。逐个装入 16 个根对象时，累加可达 136 次根对象处理。这是复杂度估算，尚无实机耗时结论。
- **编码**　按本次权威状态和本次计划缓存根对象、依赖及编码长度，增量计算容量，最终只编码选定批次。保持依赖先于引用者、普通批次 16 操作及 192 KiB 限制、单大根 2 MiB 兜底，发送失败不消耗重试次数。缓存不可跨轮次复用旧状态。
- **验收**　增加序列化次数、分配字节及耗时统计。覆盖共享依赖、超大实体、不可装入候选和队列拒绝。相同计划内同一对象同一版本只序列化一次，批次顺序、最终状态和重试计数与预期一致。
- **代码与离线回执（`dev-r4-parallel-closeout`）**　`TargetedIntegrityRepairer` 使用单计划内 `serializedXmlCache` 与增量字节预算评估，移除未缓存旧辅助方法并在所有早退分支归零 `LastPlanEstimatedBytes`，确保快慢路径切换及跨扇区共享依赖下每个候选实体最多序列化 1 次，且发送队列拒绝（`QueueRejections`）不消耗扇区冷却或实体重试次数；新增 `R407_CachedRepairBatchPlanning_SerializesEachEntityAtMostOnce_AndSendFailurePreservesRetries`（退出码 `0`，`.verify/r4-closeout/receipt.txt` `41/41 PASS`）。

<a id="r4-08"></a>
### R4-08 · P2　未结算窗口会话和关联索引回收

- **依据**　T5-02 工作区预审，未包含在 `4d5cc91`。[HostWindowSettlementStore](../../Source/Commands/WindowSettlementSession.cs#L33) 限制 128 个活动绑定，审查时 `Prune` 只处理终态，`Disconnect` 移除 Bound 会话后未同步清除对应 correlation 索引。合入前重新核对并行实现。
- **编码**　为尚未提交的绑定记录活动时间，统一处理正常关闭、异常退出、父窗口销毁、断线、切档和过期回收。同步清理会话、correlations、Assignments 和客机引用。合法长开窗口允许续期。已提交的原生动作继续按事务生命周期核对，不得因回收而重放。
- **验收**　连续创建并遗弃超过 128 个窗口，回收后仍可新建。检查三类索引恢复到基线、活动窗口不误过期、旧回执不影响新连接、已提交奖励只结算一次。接入 [T5-02](task5.md#t5-02) 正式测试入口。
- **代码与离线回执（`dev-arch-review-fixes`）**　已在 `WindowSettlementSession.cs` 落地 `LastActivityAt` / `window.touch` 续期、`Disconnect(peer)` 未提交 `correlations` 同步清除、`Prune` 与 `TryBind` 过期 `Bound` 自动回收、`Assignments` 关联清扫、`WindowSettlementClient.ReleaseWindow`（消除客机 16 窗上限耗尽）及 `BeforeInput` 普通鼠标点击透传修复；新增 `T502_R408_AbandonedWindowQuotaReclamationAndInputPassThrough`，`python Tests/run_offline.py` 退出 `0`（`_Work/offline/20261222-141824-136584Z/report.json` 及 `_Work/offline/arch-rev-qa-b8285180/`，`1,330/1,330 PASS`）。
- **双端实机回执（2026-12-22，已部署 `B8285180F889AB2F4944D2F1B205013E7F6C0E32B733DEFB302691E1AA0A967B`）**　在 570-Mod 实机客机连续执行 `24` 轮窗口打开 + 窗内 `hover_click`（`6/6` 正常送达 GUI 控件）+ 关窗回收（`opened=24/24, closed=24/24, esc_ok=True`），`0` 次误触发结算、`0` 次 `Rejected` 刷屏、`0` 次 16 窗容量锁死；待 `T5-03c` 具体第三方抽奖/配置窗 `WindowSettlementSession.Register<TWindow>` 绑定合入后补测单次权威领奖结算并正式勾选 `[x]`。

**关闭条件**　每项回填负责会话、修复提交、复现用例、离线命令及退出码。涉及审批、重连、窗口及显示的项目按 [AGENTS.md](../../AGENTS.md) 另记双端实测、部署哈希与日志增量。未实测的项目保留待验状态，不能沿用下方旧包的部署记录销项。

<a id="arch-rev-qa-live-20261222"></a>
## 架构审查修复包（`ARCH-REV-QA-01..05`）双端实机验收报告与新增问题单（2026-12-22，基线 `B8285180F889AB2F4944D2F1B205013E7F6C0E32B733DEFB302691E1AA0A967B`）

- **部署与二进制一致性**：
  - 工作区 `D:\rimmod\RimStream\1.7\Assemblies\RimCoop.dll`、Steam `D:\Steam\steamapps\common\RimWorld\Mods\RimCoop\1.7\Assemblies\RimCoop.dll` 与 `Tests\Universal\bin\Release\net10.0\RimCoop.dll` 三端大小均为 **`3,042,816 B`**，SHA-256 均为 **`B8285180F889AB2F4944D2F1B205013E7F6C0E32B733DEFB302691E1AA0A967B`**（内含 `HasExcludedVisualOrLocalUiToken`、`RegisterAssignmentResolver`、`ReleaseWindow`、`PeerSession`、`_rentedChunks`、`ResetLeakedWatchScope` 全部 6 组架构审查修复符号）。
  - `rimdeploy.py plan`：`manifestSHA256=5484faaf...`，`candidateSHA256=88bcfbbc...`，`added:[], changed:[], removed:[], unresolved:[]`（12 项追踪产物原位一致，`0` 备份残留）。
  - 全局玩家 `ModsConfig.xml`（`C:\Users\Administrator\AppData\LocalLow\Ludeon Studios\RimWorld by Ludeon Studios\Config\ModsConfig.xml`）：测试前后 SHA-256 恒为 **`C5AE714171843FD38D89B74F2E89D27F27290B9167D32B327DFF5F432424CA89`**（`0` 改动）。
- **离线门禁复核（`_Work/offline/arch-rev-qa-b8285180/`）**：
  - `8/8` 套件 **`1,330 / 1,330 PASS`（`0` 失败）**：`Command 39/39`、`Gameplay 51/51`、`Native 6/6`、`Mirror 13/13`、`Net 548/548`（`47a..47c` PASS）、`Sync 259/259`、`UiBridgeTools 15/15`、`Universal 399/399`（`T502_R408_AbandonedWindowQuotaReclamationAndInputPassThrough` PASS）；真实工坊 `AManaOdyssey.dll` `--interaction-six` **`20 / 20 PASS`**。
- **双端实机遥测与日志增量（`.verify` 隔离环境，`activeModCount=570`，`fingerprintHex=B01F3857...`，`hostEpoch=1797950746659`，Host `PID 63848` port `27481` / Client `PID 87388` port `27482`，活跃期 `1x Normal` / 收尾 `Paused`）**：
  - **一致性与同步指标**：Host `probesSent: 1524 -> 2253`、`reportsEvaluated: 1611 -> 2361`、`unpersistedRuntimeFieldsExcluded: 164`（Client `165`）、`repairBatchesSent: 86 -> 114`、`repairsConverged: 16`、`queueRejections: 0`、`snapshotFallbacksThrottled: 0`；Client `repairOpsApplied: 214 -> 273`、`clientLastContiguousStateSeq=135208`（与 Host `currentHostStateSeq=135208` 1:1 对齐）、`relayRegistered=187`、`relayMismatchCount=0`。
  - **窗口、UTF-8、快照与 UI 批跑**：客机 24 轮开关窗与 6 次窗内点击 `opened=24/24, clicked=6/6, closed=24/24, esc_ok=True`；21 汉字（`63 B` UTF-8）昵称 `"甲乙丙丁戊己庚辛壬癸子丑寅卯辰巳午未申酉戌"` 双端名册（`peerId=4`）与聊天（`seq=2`）末尾 `'戌'` 字完整；2 次完整快照接收（`16.35s`、`13.69s`）`SnapshotReceiver` 池化校验 `0` 异常；`inject_feature_fault` 3 类故障注入（`activeIsolatedFaultCount=2`）期间 `Esc` 菜单正常响应且 `clear_feature_fault` 归零；`RimCompatBatchRunner` 主机 `146` 步（`17.67s`）/ 客机 `144` 步（`22.48s`）**`errorsFound=0, syncFaultsFound=0, worldResyncResets=0, Catch87=0, Catch88=0, [RimIris]=0, AlienComp=0, oracleMismatchCount=0`**。
  - **日志增量（GABS 会话未挂载 `-logfile`，通过进程内 `get_diagnostics` + `rimbridge/list_logs` 全量审计）**：
    - 主机 `verseErrors: 4 -> 8`（新增 4 条均发生在 `tick=3615052` UI/深探批跑期间的原版/第三方区域与事件日志：2x `Couldn't find any cell in region Region(id=514/515)`、1x `Tried to queue null region.`、1x `Mechhive assembler failed to get threat points from site`；**RimCoop 自身错误 = `0`**）；`verseWarnings: 257 -> 286`（单次 UI 探针告警，Waylith 每帧 `WARN` 刷屏 = `0`）。
    - 客机 `verseErrors: 2 -> 1`（仅 1 条 `[SpeakUp]` 文本日志，**RimCoop / `ObjectDisposedException` 错误 = `0`**）；`verseWarnings: 25 -> 6`（仅 1 条预期拦截告警 `Blocked host-only editor/Def-mutating window 'CharacterEditor.MainTabWindow_CharacterEditor' on Mirror Client`，`RepeatCount=1`，Waylith 每帧 `WARN` 刷屏 = `0`）。
  - **5 节点双端截图视觉核对与清理**：已完成节点 1（`1x` 稳态殖民地与征召角色 `萱草茶`）、节点 2（5 类漂移收敛后建筑与地形）、节点 3（短断线恢复与 `63 B` UTF-8 会话睡眠 `Zzz`/经验飘字同步）、节点 4（模组能力窗口/叠层检查）、节点 5（`146/144` 步 UI 探索后白昼 `1392` 白银、5 名鼠族殖民者站位、小地图蓝/红/紫点位与主标签栏 1:1 对齐，零粉紫缺贴图；注：节点 2–4 客机与节点 5 主机存在一处未绘制文字的半透明 IMGUI 浮层底框，不影响地图渲染与交互）视觉审查，随后已逐文件删除 `_Work/tmp_arch_qa_shots`（10 张 PNG）与 `.verify/arch_rev_qa`（6 个临时结果文件）并移除空目录（残留 = `0`）。
- **实机新检出待修问题（阻断 `ARCH-REV-QA-03` / `ARCH-REV-QA-04` 完全销项）**：
  1. **`ARCH-REV-NEW-01`（`P1` · `KeepComps` 原位刷新未清零被主机省略的 `null` 引用字段 — 已在工作区修复并通过离线回归 `ArchRevNew01_*`）**：`test_fault_harness(driftKind="comp_ref")` 将客机 `Wall (2427)` 的 `CompMeditationFocus.lastUser` 由 `null` 篡改为 `Pawn 2204`。由于主机侧 `lastUser == null` 时 `Scribe_References.Look` 默认省略 `<lastUser>` XML 节点，客机 `ThingScribeSerializer.TryRefreshThingInPlace` 在复用既有 `ThingComp` 实例（`KeepComps`）反序列化时未将缺失标签对应的引用字段重置回默认值 `null`，导致 2 次原位修复后仍报 `ReferenceDrift` 并触发 `EntityRetryExhausted(thingId=2427,flags=ReferenceDrift,attempts=2)` 整图回退。**修复回执（`dev-r4-parallel-closeout`）**：在 `ThingScribeSerializer.ThingsAndComps.cs` 的 `TryRebindUnresolvedCompThingReferences`（`clearOmittedNullPersistedRefs: keepComps`）对照 `SectorIntegrityReconciler.GetPersistedDigestFields` 与组件 XML 元素集，将缺失标签或显式 `"null"`/`IsNull="True"` 的持久化 `Thing` 引用字段重置为 `null`，同时完整保留 `[Unsaved]` 与非持久化运行期缓存引用；离线回归 `ArchRevNew01_KeepCompsInPlaceRefresh_ClearsOmittedAndExplicitNullPersistedThingRefs_PreservesRuntimeCache` 验证 `Wall 2427` 1 轮原位刷新即 `0` `ReferenceDrift` 收敛（`41/41 PASS`）；`dev-arch-rev-new-rootfix` 进一步以结构化字段节点匹配消除同实体兄弟引用/列表碰撞漏清、补齐省略空 `List<TThing>` 清零与非床类建筑 `CompAffectedByFacilities` 原位重链（`.verify/arch-rev-rootfix/receipt.txt` `44/44 PASS`，SHA-256 `412385FAACF508E5C3E8AD5183CCE9DC93ECF30B15EB6D3D2F3C20FB8D0C23A3`）。
  2. **`ARCH-REV-NEW-02`（`P1` · 短断线恢复二次 `isRepairReverify` 对账未豁免非结构 `ComponentValueDrift` — 已在工作区修复并通过离线回归 `ArchRevNew02_*`）**：`stop_session + 3s + join_room` 与 `drop_client_socket` 均已命中 `32 MiB` 环形缓冲并成功执行首轮原位补修（`catchupInPlaceRepairsSent: 0 -> 2`）及 `isRepairReverify` 轮次隔离，但 `ShortDisconnectReplayService.EvaluateCompletedVerifyReportOnHost` 对 `Ratkin` 殖民者（`873, 877, 881, 885, 889` 上的 `CompRunAndGun`、`CompTaoist`、`CompPawnOriginalMap`）与尸体（`280947, 287220, 287436` 上的 `CompForbiddable`、`CompHandlerSettings`）残余的非结构 `ComponentValueDrift` 直接判为 `PostCatchupIntegrityMismatch` 触发全量快照回退（`16.35s` / `13.69s`），未与稳态 `TargetedIntegrityRepairer` 的 `NonStructuralDriftSuppressMs` 非结构容忍策略对齐。**修复回执（`dev-r4-parallel-closeout`）**：在 `ShortDisconnectReplayService.EvaluateCompletedVerifyReportOnHost` 二次复核（`pending.RepairAttempted == true`）时，若残余差异全部属于纯非结构 `(ComponentValueDrift | PawnHealthDrift)` 且目标实体在图存活，则放行恢复控制权并通过 `MirrorWorldBootstrap` 回调 `NotifyThingRefreshed` 安排恢复后定向刷新，而任何结构性差异（`MissingOnClient`/`ExtraGhostOnClient`/`DefMismatch`/`ReferenceDrift`/`PawnHoldingDrift`）严格保持 fail-closed 整图回退，同时补齐 `PendingOperationsAtDisconnect` 子标志明细日志；离线回归 `ArchRevNew02_PostPass2PureNonStructuralDrift_PromotesWithTargetedRefresh_WhileStructuralFailsClosed` 验证通过（`41/41 PASS`）；`dev-arch-rev-new-rootfix` 同步补齐 `RefreshSyncablePawnCompsFromThingElement` 接入 `TryRefreshPawnAllegianceInPlace` 与 `TargetedIntegrityRepairer.RefreshExistingEntityInPlace`（含空 `mindState`、`RaceProps?.body` 与无头 `Pawn.Drawer` 空安全守卫），从源头支持 `Pawn` 第三方 `ThingComp` 数值与省略空引用的原位一步收敛（`ArchRevFollowup01` PASS，`44/44 PASS`，SHA-256 `412385FAACF508E5C3E8AD5183CCE9DC93ECF30B15EB6D3D2F3C20FB8D0C23A3`）。

  3. **`SELF-HEAL-OPT-01..06`（自愈合体系六项完备化升级 — 已在工作区落地并通过离线回归 `50/50` + `SyncChecks 259/259 PASS`，写窗已释放）**：针对自愈合全栈审计检出的 6 处边界盲区完成通用层闭环：① 稳态 `StateIntegritySync` 与修后 `Reverify` 全面接通 `DigestReportChunk` 双预算分页重组及 `EvaluateReportDetailed` 状态门控（阻断 `> 8,192` 实体单扇区丢包与跨 `WorldRevision` 过期报告误清重试）；② `TickHostProbes` 升级为多地图公平轮转巡检，覆盖后台远征与地底副图；③ 纳入无 `ThingComp` 的 `ThingCategory.Item` 裸堆叠物与非 `Pawn` 静态实体坐标/朝向/堆叠数/耐久哈希，并支持同扇区及跨扇区 `ThingGrid` 原位重定位；④ `MixThingList` 递归安全展开背包/装备/建筑 `IThingHolder` 容器内子物品耐久与 `ThingComp` 哈希，同时补齐 `List<TThing>` 跨扇区依赖前置拉取与 `TryRebindUnresolvedCompThingReferences` `<li>Thing_...</li>` 列表逐项重绑；⑤ 新增 `StateIntegrityWireKind.SubstateDigestReport` 支持扇区 `4x4` 微瓦片级 `TerrainGrid`/`RoofGrid` 及 `Zones`/`Areas`/`GameConditions` 摘要对账与定点修复；⑥ `FeatureFaultRegistry` 支持 `MayHaveExecuted` 故障在冷却结束且权威对账收敛后自动解封，`TargetedIntegrityRepairer.PruneStaleEntries` 定期清扫陈旧已销毁 `ThingId`（隔离构建 SHA-256 `3B8E9416D39F30F6E40DF551BB01BCF3DECA71CC506A3983868D8BDDB86213C1`，`0W / 0E`，`0` 新增 Harmony `.Patch(`）。

<a id="round4-deployed-test-plan-20261222"></a>
## Round 4 已部署通用层修复包与待执行实机验收任务（2026-12-22，Steam Mods 已同步 `8E4312ACB39E1449118BA4E84B403C28AA3F92315FA2A826C9066D356FB24B9B`）

- **当前已部署待测基线**：`D:\rimmod\RimStream\1.7\Assemblies\RimCoop.dll` 与 `D:\Steam\steamapps\common\RimWorld\Mods\RimCoop\1.7\Assemblies\RimCoop.dll` 均已通过 `rimdeploy.py apply`（`state: committed`，令牌 `965b95a36a2e5023ff06b0609e61d7eade65e4b1ccdf873d45f7670d9ed15c7c`）更新并校验一致（**`2,942,976 B`**，SHA-256 **`8E4312ACB39E1449118BA4E84B403C28AA3F92315FA2A826C9066D356FB24B9B`**，静态 `.Patch(` = **`235`**，10/10 工程 `0W/0E`，`SyncChecks 259/259 PASS`）。旧 `.verify` 进程已干净退出（`0` 残留）。
- **本版已通用层闭环并部署待实机划勾项**：
  1. **`R2-BUG-01`（`DEPLOYED_TO_STEAM_MODS`）**：`TargetedIntegrityRepairer` 多轮 `<=192 KiB` 分块修复（单超大实体 `<=2 MiB`）+ `SectorIntegrityReconciler` 非 `def.comps` 懒注入组件跳过（`RK_Crossbow3013`）+ `hasVal`/`hasRef` 严格分离 + `CompRefuelable` 整数桶对齐 + `CompTick*` CIL 连续数值累加器自动排除。
  2. **`R2-BUG-02`（`DEPLOYED_TO_STEAM_MODS`）**：`ShortDisconnectReplayService` 扩容至 `32 MiB / 8,192 帧` + `StateSeqWatermark` 可靠下发（`dropIfFull: false`）+ 1 轮原位追赶补修扩容至 `64 实体 / 4 MiB`。
  3. **`R2-BUG-03` / `R2-BUG-04`（`Catch88`）/ `R2-BUG-05`（`Catch87`）/ `[RimIris]`（`DEPLOYED_TO_STEAM_MODS`）**：`WindowLifecycleHub` 未就绪/空地图 `MainTabWindow` 门控 + `WarmUpDeserializedPawnLifeStages` 内置 `ProgramState.MapInitializing` 及无副作用预填 `cachedLifeStageIndex < 0`（避开未入图 `pawn.Drawer == null` NRE 与 HAR `AlienComp.UpdateColors()` 刷屏）+ `InvokeCompUpdateOverlaysIfPresent` `CompAutoPowered.Flickable` 空保护与 `Spawned`/`overlayDrawer`/`props` 前置门控 + `SuppressMirrorSignals_Prefix` 全加载期信号抑制与单参 `Game_FinalizeInit_Postfix`。
- **执行入口**：请测试会话按 [Docs/task.md · R3-QA-01..08](../task.md#r3-deployed-verification-tasks) 逐项启动双端实机与 `RimCompatBatchRunner` UI 回归并在此回填结果。

<a id="round2-live-issues-20261222"></a>
## Round 2 实机验收问题跟踪（2026-12-22，基线 `F147AB287BA21E1C02ABB5DDB7CDD73C6B878FACEA72BDF505BE6963635376D1`）

> 离线门禁：`_Work/offline/20261222-074718-255953Z/report.json`（8/8 PASS，`1,301 passed / 0 failed`）。双端实机：`.verify` 570 Mod，`coop_safe_latest.rws`，全程 `1x (Normal)`。以下条目均为独立可追踪 `OPEN` 问题与待补测试能力/环境项。

| 编号 | 类别 / 严重级 | 状态 | 影响用例 | 复现步骤与实测证据 | 初步定位方向 |
| :---: | :---: | :---: | :---: | :--- | :--- |
| **`R2-BUG-01`** | 缺陷 / `P1` | `DEPLOYED_TO_STEAM_MODS`（已部署 `2,942,976 B`，SHA-256 `8E4312AC...`，待 `R3-QA-02` 复验） | `T3-02`、`node4`、`v14_deep_host` | **现象**：客机执行 `place_blueprint`（`Wall` `[124,116]`）或 `undraft`（`881`）后短暂触发镜像世界重载窗（`isMirrorWorldLoading=true` / `node4_client.jpg` 显示 `加载地图 00:02`），紧随指令返回 `No active game.` / `No active map.`。<br>**证据**：① `15:58:03` -> `15:58:43` -> `16:01:00` 恰按 `MinSnapshotFallbackIntervalMs = 30s` 周期重入重载；② `RimCompatBatchRunner` `v14_deep_host` 直接抓获现场日志 `[RimCoop.Mirror] Peer 1 falling back to full world snapshot (EntityRetryExhausted(thingId=52504,flags=PawnHealthDrift,attempts=2))` 及 `Corpse_Human`/`GlowPod`/`Human` 的 `non-converging ComponentValueDrift`。 | **已定位并完成通用兼容层根治（写窗已释放）**：① `SectorIntegrityReconciler` 升级为 `OpCodes` 扫描 `PostExposeData` 字节码精确提取 Scribe 持久化字段（自动排除所有未标 `[Unsaved]` 的第三方运行期临时字段与未持久化 `Thing` 缓存指针，并移除 `typeof(CompLifespan)` 原版类名特判）；② 后台非殖民地 `Pawn` 按结构健康 + `CurStageIndex` 对账，非结构 `ComponentValueDrift \| PawnHealthDrift` 统一有界抑制；③ `Game.FinalizeInit` 前置绑定镜像身份并抑制加载期信号派发、修复 `Task3Session` 快照预测作用域误清空并将同模组/非对称渲染异常统一接入 `FeatureFaultRegistry`。终版 `10/10` 工程 `-warnaserror` `0W/0E` 编译通过（`RimCoop.dll` `2,906,112 B`，SHA-256 `B95C634C32D101038CF782C59E599DD78E46CD7C899AAC0C8E630801A3DC9733`），待独立测试会话部署复验。 |
| **`R2-BUG-02`** | 缺陷 / `P1` | `DEPLOYED_TO_STEAM_MODS`（已部署 `2,942,976 B`，SHA-256 `8E4312AC...`，待 `R3-QA-03` 复验） | `T2-03`、`node3` | **现象**：客机短断线重连仍执行全量地图重载，未实现无重载纯增量补帧。<br>**复现与证据**：客机执行 `stop_session` 后等待 2s 再调用 `join_room`（`127.0.0.1:27480`）；约 19s 后恢复 `isMirrorWorldReady=true` 且双端 `ticksGame=3506483`、`colonists=5`、`hostiles=10` 1:1 一致，重连后 `send_chat`、`ping_map` 与 `presence` 均同步成功；但 `node3_client.jpg` 明确捕获客机处于 `加载游戏 / 重新生成渲染器... / 重绘地图 (第 142 块，共 225 块)`。 | **已定位并完成代码修复（`dev-r2-bug02-env01`，写窗已释放）**：① `ClientHandshakeCoordinator` 每次 `StartClient` 重新生成随机 `_resumeKey` 导致主机 `HasResumeApproval` 失配；② `RimCoopSession.StopAllLocked()` 主动断开及 `StartClient` 重入时未先捕获断线票据且调用 `ResetAll()` 清空了客机 `ShortDisconnectReplayService` 基线、`ClientApplier`、`MirrorCompatibilityRegistry` 与 `Task3Session` 快照作用域；③ 主机 `HandleReplayResumeOnHost` 现补齐恢复前脏态刷盘与 1 轮有界非结构原位补修 + 二次 `0` 差异全图对账门禁，并修正 `MirrorWorldBootstrap.TryGetPredictionScope` `Revision`/`HostEpoch` 校验与 `ResumeKey` 继承。合拢编译 `RimCoop.dll` SHA-256 `B95C634C32D101038CF782C59E599DD78E46CD7C899AAC0C8E630801A3DC9733`，待独立测试会话部署复验。 |
| **`R2-ENV-01`** | 测试能力 / `P2` | `FIXED_IN_WORKSPACE`（已升级纯反射通用注入，SHA-256 `B95C634C...`） | `T3-01`、`T3-03`、`T2-01`/`T2-02`/`T2-04`/`T2-05` | **缺口**：当前 `.verify` Agent MCP 仅暴露正常游玩操作，缺少安全的运行时故障/异常注入入口，实机无法构造客机持有物缺失、组件/引用偏移及连续渲染异常以验证自愈与熔断试恢复。 | **已在 `-rimcoop-agent-test` 严格隔离落地并完成纯反射通用化（写窗已释放）**：`test_fault_harness`（`RequiresTestMode = true`，正式游玩 31 项工具完全隐藏且硬拒绝调用）直接复用 `SectorIntegrityReconciler.GetPersistedDigestFields` 反射任意模组/原版 `ThingComp` 持久化数值与 `Thing` 引用字段注入 `comp_value` / `comp_ref` / `pawn_inventory` / `pawn_health` / `missing_thing`，并支持 `inject_feature_fault`、`clear_feature_fault`、`drop_client_socket` 及 `get_diagnostics` 全量指标输出。 |
| **`R2-ENV-02`** | 测试环境 / `P2` | `OPEN` | `T4-08` | **缺口**：当前 `.verify` 双端均为同模组 570 Mod 环境，未搭建非对称缺包客机，实机暂无法验证缺包只读实体与 `PlaceholderMarkerSync`。 | 另建独立 `.verify` 非对称缺包 `ModsConfig.xml` 测试档进行双端/多客机验收。 |
| **`R2-ENV-03`** | 测试场景 / `P2` | `TOOLING_READY_IN_WORKSPACE`（待实机补跑） | `T3-02`、`ARCH-QA-01` | **缺口**：`T3-02` 待补低延迟 vs 150ms RTT 对照、双人抢格竞争及 `Gizmo_Slider` 拖动预测与松手权威收敛（当前 5 名殖民者 `use_gizmo list` 均无滑条 gizmo）；`ARCH-QA-01` 待补跨帧拖动与双端 `RimCoop -> Log status` 指标采集。 | **工具侧已就绪（`dev-r2-bug02-env01`）**：`test_fault_harness` 已支持 `configure(simulatedRttMs=150)` 与 `slider_candidates` 扫描，`get_diagnostics` 已直接输出 `relayRegistered`/`relayMismatches`/`relayFailedAttempts` 等 `ARCH-QA-01` 指标；待独立测试会话部署最新工作区 DLL（`070EA49E...`）后执行双端实机复测。 |

### 持续测试排查第 1 轮实测证据（2026-12-22，未改源码，未杀进程供下轮复用）

- **实测 DLL 基线差异（按测试职责未自行覆盖）**：
  - Steam 实际加载：`D:\Steam\steamapps\common\RimWorld\Mods\RimCoop\1.7\Assemblies\RimCoop.dll` | `2,814,976 B` | `2026-12-22 15:49:32` | SHA-256 `F147AB287BA21E1C02ABB5DDB7CDD73C6B878FACEA72BDF505BE6963635376D1`（仍为修复前版本）。
  - 工作区最新产物：`D:\rimmod\RimStream\1.7\Assemblies\RimCoop.dll` | `2,815,488 B` | `2026-12-22 16:14:15` | SHA-256 `763416E22F4EC19BCDAD2F7D8EE410CFFA5B3D964C9B08E7CEF50041F0920846`（含 `R2-BUG-01` 修复，尚未部署到 Steam Mods）。
  - 测试桥：`D:\Steam\steamapps\common\RimWorld\BridgeTools\RimCompatBatchRunner\RimCompatBatchRunner.dll` | `261,632 B` | `2026-12-22 16:11:56` | SHA-256 `5D3BB96127089EB0F58B102E79D1A62DFCB609FBFA861C44E4EF5D711428F9FC`。
  - 环境说明：双端 `coop_safe_latest.rws`（570 Mod，`fp=A145396BC7CFDB15...`，`epoch=1797928085102`，`1x (Normal)`，Host PID `71944` / Client PID `75888`，Agent MCP `27481`/`27482`）；注意 GABS 当前启动参数未挂 `-logfile`，`launch_stdout.log` 仍为旧会话（`17:52`，`fp=896C8130267F`），实时异常已通过 Agent MCP 与 `RimCompatBatchRunner` 进程内监听抓获。
- **A. `R2-BUG-01` 定向复现（基线 `F147AB28...`，已 100% 复现并抓到新 Drift 实体）**：
  - `16:29:08.767` 客机执行 `place_blueprint Wall (124,116)` -> `ok=true, placedCells=1`；
  - `16:29:13.653`（`+3.0s`）仍为 `Playing` -> `16:29:14.165`（`+3.5s`）突入 `MapInitializing` -> 持续至 `16:29:21.465`（`+7.0s`）-> `16:29:22.020`（`+7.5s`）恢复 `Playing`（约 **7.8s** 瞬时镜像重载窗）；
  - 随后的 `v14_ui_host`（`peer 2`）进程内日志直接抓获 **18 次 `deltaSyncFaults`**（`rc_749A1080D187A76B`，`ComponentValueDrift` 600s 抑制）：
    - `Campfire` (`thingId=41645`)
    - `Stone_Campfire` (`thingId=304950`, `268986`)
    - `Corpse_Human` (`thingId=287436`, `740349`, `740675`)
    - 注：待开发侧/部署侧将 `763416E2...` 同步至 Steam Mods 后，需重点复验上述 `Campfire`/`Stone_Campfire`/`Corpse_Human` 与 `place_blueprint` 是否不再触发重载。
- **B. `R2-BUG-02` 定向复现（`stop_session` + `2s` + `join_room`，已抓获关键根因证据）**：
  - `16:29:39.048` 客机 `stop_session` -> `{"ok":true,"role":"Off"}`；
  - `16:29:41.112`（`+2.06s`）客机状态 **`hostEpoch=0`、`localPeerId=0`、`isConnectedToRoom=false`、`clientHandshakePhase="Disconnected"`**（**`stop_session` 直接清空了客机 `hostEpoch` 与 `localPeerId` 基线，导致后续 `join_room` 无法凭旧代次命中 `ReplayResumeSync (48)` 增量补帧**）；
  - `16:29:41.156` 客机 `join_room 127.0.0.1:27480` -> `16:29:42.234`（`+1.0s`）`isMirrorWorldLoading=true` -> `16:29:42.745`（`+1.5s`）进入 `MapInitializing` 全量重载 -> `16:29:49.942`（`+8.8s`）回 `Playing (ready=false)` -> `16:29:57.238`（`+16.1s`）`isMirrorWorldReady=true`。
- **C. UI 探索与台账状态（`v14_ui_host` / `v14_ui_client`）**：
  - `v14_ui_host` 完成：`146 steps`，`37.55s`（`mainTabs=32, windows=64, itabs=19, gizmos=29, floatMenus=2, fieldDrift=35, delayedDiff=72, syncFaultsFound=18, harnessGapFaults=2`）。
  - `v14_ui_client` 在 `step_0` 命中 `world_resync_reset(gameChanged=False, prevMapId=0, newMapId=-1)`（客机恰好处于重载窗 `MapInitializing`），随后打开 `Work` 标签页触发 `RimWorld.MainTabWindow.PostOpen()` NRE（`ui|maintab|ludeon.rimworld|Work|uisig_A67E65881E1DBBE2`）。
  - `ui_compare_snapshots`：`symmetric=false`，`hostOnlyButtons=["与 吊兰 聊天","发布通告"]`，`clientOnlyButtons=["Command_VerbTarget"]`。
  - 台账（`compat_ledger_summary.md` `2026-12-22T08:31:37Z`）：总计 **`24,633`** | `defEntries=24,488`（Host/Client/Dual-End **100% 对齐**）| **`uiEntries=142`** | `desyncEntries=3` | Host `24,630` / Client `24,491` / Dual-End `24,488` | `pass=23,831` / `skip=634` / `fail=109` / `error=55` / `sync_fault=3` / `world_resync_reset=1`。
- **新发现待跟进**：
  - **`R2-BUG-03`（`P2`）**：`ui_explore_client` 在 `isMirrorWorldLoading=true` / `newMapId=-1` 期间执行 `MainTabWindow_Work.PostOpen()` 抛 `NullReferenceException`（`[Ref 9D39FB44]`）；另 `HOST diag` 在 `coop_safe_latest` 读档期出现第三方 `ManaOdyssey.Grimoires.GrimoireBook.Recolour()` `PostLoadInit` NRE（`MO_Grimoire247396`，`[Ref 419F1D9C]`），双端各 1 条 `Attempted to load a graphic off the main thread: Things/Item/Special/MO_Grimoire_Vertical`。
  - **`R2-ENV-04`（`P2`）**：GABS 拉起 `rimstream-host`/`rimstream-client` 时未传 `-logfile`，导致无法从实时日志文件抓取 `launch_stdout.log` 增量（建议在 GABS 启动配置追加 `-logfile`）。

### 持续测试排查第 2 轮实测证据（2026-12-22，未改源码，未覆盖 Steam DLL，未杀进程）

- **活体与 DLL 状态（只读校验）**：
  - Host `PID 71944`（`5.30 GB`）/ Client `PID 75888`（`6.75 GB`），启动测试前双端 `Playing`、`connected=True`、客机 `isMirrorWorldReady=True`、`isMirrorWorldLoading=False`。
  - Steam Mods 实际加载仍为 `F147AB287BA21E1C02ABB5DDB7CDD73C6B878FACEA72BDF505BE6963635376D1`（`2,814,976 B`）；工作区最新产物仍为 `763416E22F4EC19BCDAD2F7D8EE410CFFA5B3D964C9B08E7CEF50041F0920846`（`2,815,488 B`），尚未部署。
- **干净客机 UI 探索（`v14r2_ui_client`）**：
  - 执行 **`110 steps`**（`13.38s`）：`mainTabs=32`、`windows=41`、`itabs=19`、`gizmos=15`、`floatMenus=3`、`fieldDrift=53`、`tier0=62`、`tier1=24`、`tier2=24`、`syncFaultsFound=6`、`harnessGapFaults=2`、`worldResyncResets=1`。
  - `step_108`（`window:Assembly-CSharp:LudeonTK.EditWindow_Log`）再次命中 `world_resync_reset(gameChanged=False, prevMapId=0, newMapId=-1)` 并触发 fatal NRE 终止；跑完后客机暂回 `Playing (ready=false)`。
  - `ui_compare_snapshots`（`v14_ui_host` vs `v14r2_ui_client`）：`clientOnlyButtons=[]`（**R1 中的 `Command_VerbTarget` 差异已消除**，确认属 R1 客机未就绪假差异）；仅剩 `hostOnlyButtons=["gizmo:Command_Action:与 吊兰 聊天", "gizmo:Command_Action:发布通告"]`（均为 `RimTalk` 社交/通告 Gizmo）。
- **台账与错误聚类（`compat_ledger_summary.md` `2026-12-22T08:33:39Z`）**：
  - 总计 **`24,746`** | `defEntries=24,488`（100% 双端对齐）| **`uiEntries=252`**（R1 `142` -> **`252`**）| `desyncEntries=6` | Host `24,630` / Client `24,604` / Dual-End `24,488`。
  - 状态分布：`pass=23,941` | `skip=634` | `fail=109` | `error=55` | `sync_fault=5` | `world_resync_reset=2`。
  - `failingEntries=171` 分类分布：`hediffs=120`、`buildings=40`、`ui:harness_gap=4`、`items=2`、`ui:world_resync_reset=2`、`apparel=1`、`ui:gizmo=1`、`ui:maintab=1`。
- **新发现关键 RimCoop 缺陷**：
  - **`R2-BUG-04`（`P1` · `[RimCoop.Fault/Serialization/RECOVERABLE]`）**：客机 `v14r2_ui_client` 期间捕获 **`rc_E721F8D2ED593954`**（已累计触发 **`#56`、`#57`**，至少 57 次）：
    - 报错：`ThingScribeSerializer.Things.Catch88 (#56/#57): NullReferenceException: Object reference not set to an instance of an object.`
    - 堆栈：`RimCoop.Sync.ThingScribeSerializer.<WarmUpDeserializedPawnLifeStages>g__WarmSingle|270_0(Pawn pawn) [0x3B]` -> `WarmUpDeserializedPawnLifeStages(Object root) [0xE]` -> `TryRefreshPawnAllegianceInPlace(Pawn existingPawn, String xml, Map targetMap) [0x1152]` -> `ClientSyncApplier.ApplyThingRefreshImmediate` -> `MirrorSyncRuntime.RunWithoutRelay` -> `ClientSyncApplier.ApplyThingRefresh`。
    - 定位方向：建议开发侧在 `WarmUpDeserializedPawnLifeStages` 局部函数 `WarmSingle`（`[0x3B]`）检查 `pawn?.ageTracker` / `CurLifeStageIndex` 前置空引用保护，避免每次 `TryRefreshPawnAllegianceInPlace` 高频抛异常走 `Catch88` 兜底。

### 持续测试排查第 3 轮实测证据（2026-12-22，未改源码，未覆盖 Steam DLL，未杀进程）

- **活体恢复与 DLL 状态**：
  - 本轮初查发现客机 `PID 75888` 停留在 `Playing, isMirrorWorldReady=False, loading=False, conn=True, rtt=141ms`（源于 R2 尾端 `world_resync_reset`）；执行 `stop_session` + `2s` + `join_room` 后 **`+7s` 恢复 `isMirrorWorldReady=True, rtt=16ms`**。
  - Steam Mods 仍加载 `F147AB28...`（`2,814,976 B`），仓库最新 `763416E2...`（`2,815,488 B`）仍待部署。
- **`RimTalk` 两个 `hostOnlyButtons` 差异彻底结案（假差异，双端完全一致）**：
  - 对比 `吊兰`（`thingId=889`，双端 `pos=[138,167]`, `drafted=True`, `healthPct=100`, `moodPct=30`, `foodPct=52.5`, `restPct=66.5`）：
    - **Host `use_gizmo list`（共 `11` 项）**：含 `'与 吊兰 聊天' (disabled=False)`、`'发布通告' (disabled=False)`、`'征召狩猎' (disabled=False)`；
    - **Client `use_gizmo list`（共 `11` 项）**：同样含 **`'与 吊兰 聊天' (disabled=False)`**、**`'发布通告' (disabled=False)`**、**`'征召狩猎' (disabled=False)`**。
  - **结论**：非 `RimStream` 同步缺口，亦非 `RimTalk` Host-only 门控；R2 差异仅因 `v14r2_ui_client` 在 `step_108` 遭遇 `world_resync_reset` 中断（仅探索 `15` 个 Gizmo vs 主机 `29` 个），尚未扫到 `吊兰`。
- **`hediffs`（120）与 `buildings`（40）失败聚类 Top 5（零 RimStream 缺陷）**：
  - `hediffs`（120 条，Top 5 占 99 条）：① `rc_A6C5CB25664E67FA`（`59`，`Axolotl`/`VPE`/`VWE`/`MythicAges` `TickList.Tick` NRE）；② `rc_9068891ECF84CB1D`（`19`，`MythicAges`/`OberoniaAurea`/`AncientThreat` `DankPyon_Plant_PoppyWild` NRE）；③ `rc_AA1E7460B4CB086E`（`9`，`VPE_Hurricane` `TaleFactory.MakeRawTale` 空参数）；④ `rc_E34B12C894148B57`（`7`，`PsychicAmplifier` `Hediff_Level.PostAdd` `null Part`）；⑤ `rc_9214DAB5D7FB4C63`（`5`，`VFEI_ToBeCocooned` `Pawn_HealthTracker.HealthTick`）。
  - `buildings`（40 条，Top 5 占 38 条）：① `rc_56D00100215A088C`（`16`，`HaulExplicitly.GetManager` NRE）；② `rc_EFB97E13EFDDD4A8`（`14`，`VFEProps.Building_SubstractsSilver.GetSilverCost` 空序列）；③ `rc_F00052A35A3C45D7`（`5`，`MedievalOverhaul.Building_Lootable.LootGeneration` NRE）；④ `rc_A5E316BD62CCB133`（`1`，`RatkinUnderground.RKU_DrillingVehicleInEnemyMap.GetGizmos` NRE）；⑤ `rc_EB0ABE64B339BF16`（`1`，`CompMechhiveAssembler.PostSpawnSetup` 缺 Site 前置）。
- **客机诊断增量（`R2-BUG-04` 与新增）**：
  - `CLIENT diag` 当前 `verseErrors=2`（`MO_Grimoire_Vertical` 主线程外贴图加载 + **`[RimIris] scenario signal refresh failed: ArgumentOutOfRangeException`**），`verseWarnings=227`；重连后尚未观测到新的 `Catch88` 报错上浮至 `recentErrors`（因 `[RimCoop.Fault/` 仅在 `RimCompatBatchRunner` 进程内监听中记录 `verse-sync`/`engine-sync`，未开启 `-logfile` 无法在会话外直接计次）。

### 持续测试排查第 4 轮（活体巡检哨兵提前唤醒，2026-12-22 16:36:43–16:41:47）

- **提前唤醒触发**：第 5 分钟采样（`16:41:47`）检测到**仓库 `RimCoop.dll` 更新**（按只测原则未自行覆盖 Steam Mods）：
  - 新仓库包：`D:\rimmod\RimStream\1.7\Assemblies\RimCoop.dll` | **`2,867,200 B`** | `2026-12-22 16:41:26` | SHA-256 **`0D7F2E6AF94F2B7C9E7F473D6D09F164C2B7DB4E7161FFE8BA47119175D50A46`**（较 `763416E2...` 增长 `+51,712 B`）。
  - Steam Mods 仍为旧基线：`2,814,976 B` | `F147AB287BA21E1C02ABB5DDB7CDD73C6B878FACEA72BDF505BE6963635376D1`。
- **5 分钟稳态采样汇总（全程 0 新增红错，0 重载）**：
  - Host `PID 71944`：WS `5,328 -> 4,790 MB`，PM `10,285 -> 10,295 MB`（`+10 MB` 极稳），CPU `1138.4s -> 1415.0s`，`verseErrors=4 -> 4`，`verseWarnings=251 -> 271`。
  - Client `PID 75888`：WS `7,548 -> 6,758 MB`，**PM `11,207 -> 11,513 MB`（5 分钟净增 `+306 MB`，需在后续长局持续观察是否泄漏）**，CPU `1051.6s -> 1367.0s`，`verseErrors=2 -> 2`，`verseWarnings=230 -> 156`，`isMirrorWorldReady` 全程 `True`、`rtt=15~93ms`、`prog=Playing`。

### 持续测试排查第 5 轮部署与复测回执（2026-12-22，新包 `0D7F2E6A...`，未改源码、双端保持在线）

- **部署与校验（`rimdeploy.py` 退出码 `0`，`state: committed`）**：
  - `D:\rimmod\RimStream\1.7\Assemblies\RimCoop.dll` 与 `D:\Steam\steamapps\common\RimWorld\Mods\RimCoop\1.7\Assemblies\RimCoop.dll` 均已校验为 **`2,867,200 B`** | `2026-12-22 16:41:26` | SHA-256 **`0D7F2E6AF94F2B7C9E7F473D6D09F164C2B7DB4E7161FFE8BA47119175D50A46`**（确认令牌 `32eb52ef5e4a6d047e6d033cf60a681450ea18fa9dca785eb98c29ae235e665e`，12 个文件）。
  - 测试桥：`RimCompatBatchRunner.dll` `261,632 B` | `5D3BB96127089EB0F58B102E79D1A62DFCB609FBFA861C44E4EF5D711428F9FC`。
  - 重启双端 `PID 85856`（Host，`27481`，GABP `59440`）/ `PID 88168`（Client，`27482`，GABP `64797`），加载 `coop_safe_latest.rws`（`570` Mod，`epoch=1797929340427`，`fp=F42DB47D35A19293...`，`1x (Normal)`），`+48s` 双端就绪。
- **4 项 `OPEN` 缺陷逐项复测结论**：
  - **`R2-BUG-01` -> `PASS`（本轮无重载复现）**：客机执行 `place_blueprint`（`Wall`, `placedCells=1`）及 `draft`/`undraft`（`pawnId=889`），全程 **`bp_reloads=0, ud_reloads=0`**，未再触发 `MapInitializing` 重载窗或 `No active game.`/`No active map.`。（注：客机 `draft`/`undraft` 返回 `requestedDrafted:true/false, drafted:false, relayed:true`，系中继回包瞬时态。）
  - **`R2-BUG-02` -> `FAIL`（仍复现，未合并 `070EA49E...` 或未根治）**：客机 `stop_session` 后 `+2.06s` 仍清空为 **`role=Off, epoch=0, peerId=0`**；随后 `join_room` 在 `+0.53s` 鉴权为 `peerId=2`，`+8.37s` 置 `isMirrorWorldLoading=True`，**`+8.88s` 进入 `MapInitializing` 全量重载**，`+14.91s` 回 `Playing`（`isMirrorWorldReady` 在 `+39s` 时仍为 `False`，至 `17:01:18` 才稳态恢复 `ready=True, rtt=16ms`）。
  - **`R2-BUG-03` -> `PASS（UI 探索无重载）`**：干净双端 UI 探索 `v14r5_ui_host`（`steps=1, skippedDedup=62, 0.84s`）与 `v14r5_ui_client`（**`steps=142, 17.63s, mainTabs=32, itabs=19, gizmos=64, floatMenus=3`**）均 **`worldResyncResets=0`**、`errorsFound=0/4`（无 `MainTabWindow_Work.PostOpen` 重载 NRE）。另 `ui_compare_snapshots` 为 **`symmetric=true`**（`hostOnlyButtonCount=0, clientOnlyButtonCount=0, oracleMismatchCount=0, defCountDiffs=[]`）。
  - **`R2-BUG-04` -> `FAIL`（仍高频复现）**：`v14r5_ui_client.ui.failures.jsonl` 再次抓获 **`rc_E721F8D2ED593954`**（**已飙升至 `#161`、`#162` `[+1 suppressed]`**，较 R2 的 `#56/#57` 翻了近 3 倍）：`ThingScribeSerializer.Things.Catch88` -> `WarmUpDeserializedPawnLifeStages(Object root) [0xE]`（`NullReferenceException`，触发于 `ui|gizmo|Assembly-CSharp|Command_Toggle` 与 `before_step_64`）。
- **新增捕获 `RimCoop` 高频缺陷（`R2-BUG-05`）与台账进度**：
  - **`R2-BUG-05`（`P1` · `[RimCoop.Fault/Serialization/RECOVERABLE]`）**：`v14r5_ui_client.ui.failures.jsonl` 抓获 **`rc_66016E19B13FC6C9`**（**已累计触发 `#572`、`#573` `[+6 suppressed]`**）：`ThingScribeSerializer.Things.Catch87` -> `RimCoop.Sync.ThingScribeSerializer+CompLifecycleRefreshHook.AfterLoad(Thing existing, Map spawnedMap, Boolean keepComps) [0x599]`（`NullReferenceException`，触发于 `ui|maintab|nals.facialanimation|NLFaceSelectTab|uisig_A8420BB423E0A7B5` 与 `before_step_15`）。
  - **GABS 阻塞事件记录（已 ack 放行）**：Host `attn_47`（`PawnGenerator.GeneratePawn` NRE，10 条）、Client `attn_49`（`[RimIris] scenario signal refresh failed: ArgumentOutOfRangeException`，2 条）。
  - **台账（`compat_ledger_summary.md` `2026-12-22T09:03:13Z`）**：总计 **`24,885`** | `defEntries=24,488`（100% 双端对齐）| **`uiEntries=389`**（R2 `252` -> `389`, **`+137`**）| `desyncEntries=8`（R2 `6` -> `8`）| `failingEntries=175`（`sync_fault=9`, `world_resync_reset=2`）。
- **内存走势观察（承接 R4 旧基线客机 `+306 MB / 5min`）**：
  - 新包 `0D7F2E6A...` 约 13 分钟内（含 `R2-BUG-01`/`02` 重连与 `142` 步 UI 探索）：
    - Client `PID 88168` PM：`10,470 MB` (`16:50:17`) -> `10,284 MB` (`16:51:25`) -> `10,301 MB` (`17:01:17`) -> `10,561 MB` (`17:02:15`) -> `10,671 MB` (`17:03:23`)（净增 `+201 MB / 13min`，较旧基线 `306 MB / 5min` 明显放缓，建议后续长局继续哨兵观察）。
    - Host `PID 85856` PM：`10,737 MB` (`16:50:17`) -> `10,752 MB` (`16:51:25`) -> `11,120 MB` (`17:01:29`) -> `11,139 MB` (`17:02:15`) -> `11,294 MB` (`17:03:23`)（净增 `+557 MB / 13min`）。

### 持续测试排查第 6 轮（15 分钟活体巡检哨兵 · T=0 提前唤醒，2026-12-22 17:06:13–17:06:54）

- **唤醒原因（命中提前唤醒条件）**：检测到仓库 `D:\rimmod\RimStream\1.7\Assemblies\RimCoop.dll` 已更新为新构建，且与 Steam Mods 在跑包 SHA-256 不一致（按测试纪律只测不改、不覆盖 Steam Mods DLL，立即记录并提前唤醒）。
- **DLL SHA-256 对比**：
  - **仓库最新包**（`D:\rimmod\RimStream\1.7\Assemblies\RimCoop.dll`）：**`2,880,000 B`**（`+12,800 B`）| `2026-12-22 16:46:25` | SHA-256 **`070EA49E4C0E19535895D298151DCB5FB8FC75BF0D539A27C2E4F52DA4CEFF42`**（对应 `R2-BUG-02` `dev-r2-bug02-env01` `FIXED_IN_WORKSPACE` 修复包）。
  - **Steam Mods 在跑包**（`D:\steam\steamapps\common\RimWorld\Mods\RimCoop\1.7\Assemblies\RimCoop.dll`）：**`2,867,200 B`** | `2026-12-22 16:44:02` | SHA-256 **`0D7F2E6AF94F2B7C9E7F473D6D09F164C2B7DB4E7161FFE8BA47119175D50A46`**（未覆盖）。
- **双端活体进程与内存快照（GC 回落）**：
  - `PID 85856`（监听 `127.0.0.1:27482` / `64797`）：存活，PM **`11,132.8 MB`** (`17:06:13`) -> **`11,174.7 MB`** (`17:06:54`)（较 R5 `17:03:23` 的 `11,294 MB` 回落 **`-119.3 ~ -161.2 MB`**），WS `5,413.6 -> 5,319.8 MB`，CPU `1,411.48s -> 1,445.89s`。
  - `PID 88168`（监听 `0.0.0.0:27480` / `127.0.0.1:27481` / `59440`）：存活，PM **`10,313.5 MB`** (`17:06:13`) -> **`10,320.6 MB`** (`17:06:54`)（较 R5 `17:03:23` 的 `10,671 MB` 回落 **`-350.4 ~ -357.5 MB`**），WS `4,329.3 -> 4,181.8 MB`，CPU `1,239.25s -> 1,258.28s`。
  - **注（桥接端口核对）**：直接 HTTP `GET /status` 与 `POST /rpc` 到 `27481/27482` 均返回 `404`（GABP 端口 `59440/64797` 非 HTTP），本轮提前唤醒未取得 `isMirrorWorldReady` / `rtt` / `verseErrors` / `verseWarnings` RPC 字段；下轮部署复测 `070EA49E...` 时请改用 `GABP` / `RimCompatBatchRunner` 对应通道读取。
- **建议下一步**：经 `rimdeploy.py` 部署并双端重启验证 **`070EA49E...`**（重点复验 `R2-BUG-02` 无重载短断线重连，并继续观测 `R2-BUG-04` / `R2-BUG-05` 是否已修复或仍复现）。

### 持续测试排查第 7 轮部署与复测回执（2026-12-22，实际部署开发侧最新包 `B95C634C...`，双端保持在线）

- **部署说明（开发侧在 `plan` 前已滚动超越 `070EA49E...`）**：
  - `rimdeploy.py plan` 退出码 `0`（确认令牌 `3a88f8e1e8ee1956ad8b152d700912f4f04d999becd4066675095797ce5ca8e1`，`changed`: `1.7/Assemblies/RimCoop.dll`、`Languages/{ChineseSimplified,English}/Keyed/RimCoop.xml`）。
  - `rimdeploy.py apply` 退出码 `0`（`state: committed`，`12` 个文件，`candidateSHA256: f70fe237a5dba135e941f55659e1e1d98e3c0ec2ffd36c5b8546bf0e39023087`）。
  - **两处 DLL SHA-256 校验一致**：`D:\rimmod\RimStream\1.7\Assemblies\RimCoop.dll` 与 `D:\Steam\steamapps\common\RimWorld\Mods\RimCoop\1.7\Assemblies\RimCoop.dll` 均为 **`2,906,112 B`** | `2026-12-22 17:06:25` | SHA-256 **`B95C634C32D101038CF782C59E599DD78E46CD7C899AAC0C8E630801A3DC9733`**（较 `070EA49E...` 再增 `+26,112 B`）。
  - GABS 重启双端（`coop_safe_latest.rws`，`570` Mod，`epoch=1797931006071`，`fp=EF72341A84AC1293...`，`1x (Normal)`）：Host `PID 87820`（`27480/27481`）/ Client `PID 83684`（`27482`），冷加入 `23.07s` 就绪（`rtt=16ms`）。
- **逐项复测结论**：
  - **`R2-BUG-02` -> `PARTIAL / FAIL`（重大进展：票据已保留，但命中 4 MiB 日志环形缓冲缺口导致回退全量重载）**：
    - 客机 `stop_session` 后 `+2.0s`：**`hasResumableClientTicket=true`**、`isMirrorWorld=true`、`clientLastContiguousStateSeq=1911`（虽 `role=Off, localPeerId=0, hostEpoch=0`）。
    - 客机 `join_room` 后：**Host 确实评估了恢复提议**（`resumeOffersEvaluated=1, resumeSucceededCount=0, resumeFallbackCount=1`），但 **`lastFallbackReason="HistoryGapOrBaselineInvalid"`**：断线前 Host `currentHostStateSeq=2576`、`bufferedJournalFrames=664`、`peakBufferedBytes=4,194,301`（触及 `4 MiB` 缓冲上限），刚好把 `seq=1911` 挤出（`2576-1911=665` 差 1 帧）！
    - 结果 `+1.57s` 仍进入 `MapInitializing`（`isMirrorWorldLoading=true`），**`+13.4s`** 恢复 `isMirrorWorldReady=true, rtt=31ms`；恢复后 `ticksGame`（Host `3,509,902` / Client `3,509,900`）、`send_chat`（`R7_B95C_RESUME_OK` 主机收到 `seq=1`）与 `ping_map`（`R7_PING`）均正常。
  - **`R2-BUG-01` -> `FAIL（回归：触发 RepairBytesExceeded 重载）`**：
    - `place_blueprint` 返回 `{"ok": false, "error": "No active map."}`（0 重载）；`draft` (`pawnId=889`) `0` 重载；**`undraft` (`pawnId=889`) 后 `+4.5s` 触发 `MapInitializing` 全量重载（`4` 个采样点）**。
    - Host `integrity` 直接抓获现场：`probesSent=91, reportsEvaluated=102, mismatchesDetected=106, repairBatchesSent=12, repairsConverged=0, snapshotFallbacksTriggered=3, snapshotFallbacksThrottled=3, lastFallbackReason="RepairBytesExceeded(231591>196608)"`（更早一次为 **`327778>196608`**，单批修复超 `192 KiB` 上限）。
  - **`R2-BUG-03` -> `PASS（UI 探索 0 重载）`**：`v14r7_ui_host`（`steps=146, 22.43s, errorsFound=1, syncFaultsFound=3`）与 `v14r7_ui_client`（`steps=144, 26.65s, errorsFound=9, syncFaultsFound=27`）均 **`worldResyncResets=0`**。`ui_compare_snapshots` 为 `symmetric=false`（`clientOnlyButtonCount=0`, **`hostOnlyButtonCount=2`**：`gizmo:Command_Action:与 吊兰 聊天`、`gizmo:Command_Action:发布通告`；`oracleMismatchCount=0`, `defCountDiffs=[]`）。
  - **`R2-BUG-04` -> `FAIL`（仍高频复现）**：`v14r7_ui_client.ui.failures.jsonl` `9` 条失败中 **`4` 条**为 `Catch88` → `WarmUpDeserializedPawnLifeStages(Object root) [0xE]`（`#3 before_step_23`, `#4 UAT_MainButton`, `#8 before_step_109`, `#9 MainTabWindow_Mechs`）。
  - **`R2-BUG-05` -> `FAIL`（仍高频复现）**：`v14r7_ui_client.ui.failures.jsonl` `9` 条失败中 **`5` 条**为 `Catch87` → `CompLifecycleRefreshHook.AfterLoad(...) [0x599]`（`#1 before_step_17`, `#2 before_step_22`, `#5 before_step_30`, `#6 before_step_105`, `#7 before_step_106`）。
  - **额外发现（Host 侧）**：`v14r7_ui_host.ui.failures.jsonl` 1 条 `rc_749A1080D187A76B`：`Suppressing repeated full-snapshot fallback for peer 4 on non-converging ComponentValueDrift (thingId=41654, def=TorchLamp, comps=CompStoreFuelThing,...)`（触发于 `SimpleSidearms|Gizmo_SidearmsList:取出`）。
- **台账与在线状态（`2026-12-22T09:20:56Z`）**：
  - `totalEntries=25,029`（R5 `24,885` -> `+144`）| `defEntries=24,488` | `uiEntries=526`（R5 `389` -> **`+137`**）| `desyncEntries=15`（R5 `8` -> **`+7`**）| `failingEntries=184`（R5 `175` -> `+9`）。
  - **双端保持在线**：Host `PID 87820`（PM `10,818.4 MB`, WS `6,615.7 MB`, CPU `1,050.61s`）/ Client `PID 83684`（PM `10,139.4 MB`, WS `4,766.7 MB`, CPU `1,057.36s`）；`verseErrors` Host `4` / Client `5`。

### Round 3 全量独立部署与双端实机验收回执（2026-12-22，`B95C634C...`，只测不改源码）

- **1. 构建产物与部署基线核验**：`D:\rimmod\RimStream\1.7\Assemblies\RimCoop.dll` 与 `D:\Steam\steamapps\common\RimWorld\Mods\RimCoop\1.7\Assemblies\RimCoop.dll` 一致，均为 `2,906,112 B`、SHA-256 `B95C634C32D101038CF782C59E599DD78E46CD7C899AAC0C8E630801A3DC9733`，静态 `.Patch(` = `235`。
- **2. 离线回归门禁（`MO-QA-07` & 8 组套件）**：
  - `python Tests/run_offline.py`（`_Work/offline/20261222-092851-048263Z/report.json`）：**7/8 PASS，`Universal` FAIL（`382 passed / 2 failed`；总计 `1,308 passed / 2 failed`）**。
    - 失败 1：`Review_AbortedLoadCannotFreezeSinglePlayer` — `TargetParameterCountException`（`ReviewChecks.cs:18`）
    - 失败 2：`T201_UniversalScribeIlExtraction_And_SymmetricMirrorRenderFaultContainment` — `Persisted PostExposeData fields must remain 100% protected by T2-01`（`Task2ConsistencyAndReplayChecks.cs:1299`）
  - `--interaction-six`（工坊 `AManaOdyssey.dll`）：**`PASS`（20/20，`Mana scan: 929 types, Registered=9, Candidate=25, Review=60`）**。
- **3. 实机环境与测试模式隔离门禁（`R2-ENV-04`）**：已清理旧 `.verify` 进程（`83684`/`87820`）并用 WMI 分离重启双端（Host PID `90536` / Client PID `47444`，携带 `-rimcoop-agent-test` 与显式 `-logfile`）；工具列表确认暴露 `33` 项（含 `get_diagnostics` 与 `test_fault_harness`）。注：当前 RimWorld/Unity 参数下磁盘 `-logfile` 文件未自动生成（需进一步核对 Unity `-logFile` 大小写或重定向方式），异常数据通过 Agent MCP `get_diagnostics` 实时采集。全局玩家 `ModsConfig.xml` SHA-256 保持 `C5AE714171843FD38D89B74F2E89D27F27290B9167D32B327DFF5F432424CA89` 未改动。
- **4. `R2-BUG-01` & CIL 持久化字段提取**：`unpersistedRuntimeFieldsExcluded = 167`（双端均 `> 0`，已生效）；但 **`R2-BUG-01` 仍为 `FAIL`**：冷启动不久及运行期即触发 `snapshotFallbacksTriggered=6, snapshotFallbacksThrottled=12`，主因 `RepairBytesExceeded(220492~392305 > 196608)`，且旧长局运行期捕获 `EntityRetryExhausted(thingId=3013,flags=ComponentValueDrift, ReferenceDrift,attempts=2)`（`fb=21, throttled=80`）。另客机冷启动仍出现 1 条 `[RimIris] scenario signal refresh failed: ArgumentOutOfRangeException`。
- **5. `R2-BUG-02`（`T2-03` 短断线零重载补帧）**：**`FAIL`**（两路均实测复现重载）：
  - 路径 1（`stop_session` + 3s + `join_room`）：`hasResumableClientTicket=True` 已保留，但 Host 报 `HistoryGapOrBaselineInvalid`（`4 MiB` 日志缓冲淘汰旧帧），触发 `MapInitializing` 全量重载（`40s` 恢复）。
  - 路径 2（`test_fault_harness drop_client_socket`）：**成功进入补帧但未通过二次 0 差异门禁**，Host 报 `PostCatchupIntegrityMismatch`（`Detected: 873/877/881/885/889:ComponentValueDrift, 280947/287220/287436:ComponentValueDrift`），触发 `MapInitializing` 全量重载（`14s` 恢复）。
- **6. `T3-01` / `T3-02` / `T3-03` / `T2-04` / `ARCH-QA-01`**：
  - `T3-01`（5 类客机偏差注入）：**5/5 均完成注入与检测**——`comp_value`（`VoidMonolith 39501`）实现 `mismatches+=3, repairs+=1, converged+=1, fb+=0` 原位收敛；其余 4 类（`pawn_inventory`/`pawn_health`/`comp_ref`/`missing_thing`）均被及时检出，但受当前全局 `RepairBytesExceeded` 干扰伴随全量回退。
  - `T3-02` / `T2-04` / `ARCH-QA-01`：`RTT=0ms`（`2.37s`）与 `RTT=150ms`（`1.27s`）下 `work_and_policy`、`draft`、`move`（含 `queue=True`）、`undraft` 全部成功；`tracer` 正常记录（`count=3`）；`slider_candidates` 当前地图 `0` 项；旁观者权限拦截实测通过（`Denied by host room permissions`）；双端 `relay` 指标均为 `relayRegistered=187, relayMismatchCount=0, relayFailedAttempts=0`。
  - `T3-03`：`side_effect_guard` 实测 **PASS**（单次执行不重放、`activeIsolatedFaultCount=1`、`clear_feature_fault` 恢复）；`component_ongui`/`component_update` 钩子可安全布防与解除。
- **7. `MO-QA-01..06` / `UL-QA-01..03` / `R2-ENV-02`（`T4-08`）**：当前 `coop_safe_latest.rws` 核心区域无 `MO_` 魔法奥德赛功能建筑（仅 `Isekai_*ManaCore` 物品），故 `MO-QA-01..06` 实机交互项标记 **`BLOCKED`**；`R2-ENV-02`（非对称缺包客机 `T4-08`）待单独切换隔离 `ModsConfig.xml` 轮次补测（本轮未改全局及默认 `.verify` 配置）。
- **8. 视觉抽检、内存与收尾**：双端截图已完成 `inspect_image` 目视核验（5 殖民者 `达尔茜/坚果/青草茶/欧石楠/吊兰`、`雾雨 16C` 一致、无严重 UI 崩溃），临时截图目录 `_Work\r3_shots` 已物理删除。结束态 Host 已暂停（`ticksGame=3524292` vs Client `3524293`），`Host`: `PM=10,335.8 MB, verseErrors=7, verseWarnings=243`；`Client`: `PM=10,826.9 MB, verseErrors=4, verseWarnings=240`（注：重启前长局 Client 曾累计 `481` 条 `AlienComp.UpdateColors()` `Nullable object must have a value` 异常）。

### 持续测试排查第 8 轮（15 分钟活体巡检哨兵 · S1 `+75s` 提前唤醒，2026-12-22 17:25:51–17:27:07）

- **唤醒原因（3 项同时命中）**：
  1. **`CLIENT_RELOAD(loading=True, prog=Playing)`**：`isMirrorWorldReady` 从 `True` 跌落为 `False`。
  2. **`SNAPSHOT_FALLBACK_JUMP(12 -> 15)`（`+3 / 75s`，`R2-BUG-01` 持续重载风暴）**：Host `integrity` 累计 **`probesSent=1,220`、`mismatchesDetected=1,259`、`repairBatchesSent=55`（`2,108,989 B`）、`repairsConverged=14`、`snapshotFallbacksTriggered=15`、`snapshotFallbacksThrottled=55`**；当前主因：**`EntityRetryExhausted(thingId=3013, flags=ComponentValueDrift, ReferenceDrift, attempts=2)`**（较 R7 末 `fb=3` 飙升 `+12`，约每 `25–30s` 触发一次全量快照回退）。
  3. **`CLIENT_ERR_JUMP(5 -> 6)`**：新增 `[RimIris] map uniform update skipped: System.NullReferenceException [Ref 5A319E60] at RimIris.DarknessData.Update(Map map, Boolean enabled, Boolean glowTexNeeded)`（伴随客机重载期触发）。
- **采样明细与版本核对**：
  - `S0 (17:25:51)`：Host `PID 87820`（PM `10,635.0 MB`, WS `6,116.6 MB`, CPU `1,120.58s`, `Err=4`, `Warn=248`, `fb=12`）/ Client `PID 83684`（PM `10,155.2 MB`, WS `4,373.9 MB`, CPU `1,102.66s`, `Err=5`, `Warn=246`, `ready=True`, `rtt=16ms`）。
  - `S1 (17:27:07)`：Host `PID 87820`（PM `10,717.7 MB`, WS `5,573.3 MB`, CPU `1,179.34s`, `Err=4`, `Warn=251`, `fb=15`）/ Client `PID 83684`（PM `10,156.5 MB`, WS `4,170.2 MB`, CPU `1,142.88s`, `Err=6`, `Warn=207`, `ready=False`, `load=True`, `rtt=15ms`）。
  - **DLL 一致未更新**：仓库与 Steam Mods 均保持 **`B95C634C...`（`2,906,112 B`）**。
- **建议开发优先级**：优先修复 **`B95C634C...` 上新爆发的 `snapshotFallbacksTriggered=15` 重载风暴**（`thingId=3013` 的 `ComponentValueDrift | ReferenceDrift` 与 `RepairBytesExceeded > 192 KiB`），并收口 `R2-BUG-02`（`4 MiB` 日志缓冲缺口 `HistoryGapOrBaselineInvalid`）、`R2-BUG-04`（`Catch88`）与 `R2-BUG-05`（`Catch87`）。

### 持续测试排查第 9 轮（15 分钟活体巡检哨兵 · S7 `18:02:11` 提前唤醒，2026-12-22 17:53:08–18:02:11）

- **提前唤醒原因**：第 8 个采样点（`S7`，距 `S0` 约 **`9m 03s`**）检测到仓库 **`D:\rimmod\RimStream\1.7\Assemblies\RimCoop.dll` 消失（`MISSING`）**——目录内当前仅余旧 `RimCoop.pdb`（`821,024 B`, `2026-12-20 20:13:23`），且无活跃 `dotnet`/`MSBuild`/`VBCSCompiler` 进程（疑似开发侧刚执行清理/重编前删除，按只测原则未干预）。
- **Steam Mods 在跑包未受影响**：`D:\Steam\steamapps\common\RimWorld\Mods\RimCoop\1.7\Assemblies\RimCoop.dll` 仍保持 **`2,906,112 B`** | `2026-12-22 17:08:57` | SHA-256 **`B95C634C32D101038CF782C59E599DD78E46CD7C899AAC0C8E630801A3DC9733`**。
- **活体双端 9 分钟稳态采样汇总（全程双端存活、无崩溃/重启、PM 无爬升超 1,000 MB）**：
  - `S0 (17:53:08)`：Host `PID 90536` PM `10,332.9 MB` (`Δ-2.9`) / WS `5,093.9 MB` / CPU `1,067.5s` | Client `PID 47444` PM `10,646.1 MB` (`Δ-180.8`) / WS `5,103.5 MB` / CPU `1,074.22s` | RepoDLL `B95C634C`。
  - `S6 (18:00:38)`：Host `PID 90536` PM `10,332.9 MB` (`Δ-2.9`) / WS `4,263.3 MB` / CPU `1,232.41s` | Client `PID 47444` PM `10,648.7 MB` (`Δ-178.2`) / WS `4,862.0 MB` / CPU `1,245.25s` | RepoDLL `B95C634C`。
  - `S7 (18:02:11)`：Host `PID 90536` PM `10,332.9 MB` (`Δ-2.9`) / WS `4,383.5 MB` / CPU `1,268.83s` | Client `PID 47444` PM `10,648.7 MB` (`Δ-178.2`) / WS `5,029.1 MB` / CPU `1,281.03s` | **RepoDLL `MISSING`**。
  - **结论**：9 分钟内 Host PM 波动 `±0.1 MB`（极稳）、Client PM 净增 `+2.6 MB`（较基准 `-178.2 MB`）；待仓库重新产出新 `RimCoop.dll` 后即可开展下一轮部署与复测。

### 持续测试排查第 10 轮（15 分钟活体巡检哨兵 · S8 `18:13:50` 新构建落地提前唤醒，2026-12-22 18:03:36–18:13:50）

- **提前唤醒原因（命中 `REPO_DLL_NEW_BUILD`）**：第 9 个采样点（`S8 [18:13:50]`，距 `S0` 约 **`10m 14s`**）检测到仓库 **`D:\rimmod\RimStream\1.7\Assemblies\RimCoop.dll` 已重新生成落地**（按只测原则未覆盖 Steam Mods DLL）：
  - **仓库新构建**：**`2,940,928 B`**（较 `B95C634C...` 增长 **`+34,816 B`**）| `2026-12-22 18:13:40` | SHA-256 **`E11CE5A3A586C796D68E14D1D71998C64AD708F0B522BA77D4FDCFF68B762EC7`**。
  - **Steam Mods 在跑包**：仍保持 **`B95C634C32D101038CF782C59E599DD78E46CD7C899AAC0C8E630801A3DC9733`**（`2,906,112 B`，未覆盖）。
- **活体双端 10 分钟稳态采样汇总（全程双端存活、无崩溃/重启、PM 均未超 `+1,000 MB` 阈值）**：
  - `S0 (18:03:36)`：Host `PID 90536` PM `10,332.9 MB` (`Δ0`) / WS `3,951.1 MB` / CPU `1,301.33s` | Client `PID 47444` PM `10,648.8 MB` (`Δ+0.1`) / WS `4,606.4 MB` / CPU `1,314.83s` | RepoDLL `MISSING`。
  - `S6 (18:11:06)`：Host `PID 90536` PM `9,616.8 MB` (`Δ-716.1`) / WS `3,792.1 MB` / CPU `1,467.42s` | Client `PID 47444` PM `10,195.5 MB` (`Δ-453.2`) / WS `3,963.3 MB` / CPU `1,661.72s` | RepoDLL `MISSING`。
  - `S7 (18:12:35)`：Host `PID 90536` PM `10,824.0 MB` (`Δ+491.1`) / WS `3,944.3 MB` / CPU `1,540.72s` | Client `PID 47444` PM `10,407.9 MB` (`Δ-240.8`) / WS `3,898.2 MB` / CPU `1,756.75s` | RepoDLL `MISSING`。
  - `S8 (18:13:50)`：Host `PID 90536` PM `10,220.6 MB` (`Δ-112.3`) / WS `3,366.3 MB` / CPU `1,624.44s` | Client `PID 47444` PM `10,392.0 MB` (`Δ-256.7`) / WS `3,986.1 MB` / CPU `1,838.23s` | **RepoDLL `E11CE5A3` (`2,940,928 B`)**。
- **建议下一步**：经 `rimdeploy.py` 核对计划、部署 **`E11CE5A3...`** 并重启 `.verify` 双端，开展 Round 4 全量回归复测（重点验证离线 2 项 `UniversalChecks` 失败、`R2-BUG-01` `RepairBytesExceeded`、`R2-BUG-02` `HistoryGapOrBaselineInvalid` / `PostCatchupIntegrityMismatch`、`R2-BUG-04`/`05` 及 `[RimIris]` / `AlienComp.UpdateColors()`）。

### 持续测试排查第 11 轮（部署切换 `8E4312AC...` 与 Round 3 失败项定向复测回执，2026-12-22，只测不改源码，双端保持在线）

- **构建与部署时间线**（严守只测不改源码、未越权改 `rimdeploy.json`、未擅自覆盖 Steam Mods）：
  - **`E11CE5A3...`**（`2,940,928 B`，`18:13:40`，SHA-256 `E11CE5A3A586C796D68E14D1D71998C64AD708F0B522BA77D4FDCFF68B762EC7`）：初轮经 `rimdeploy.py` 同步后，离线回归 `20261222-101519-935494Z` 出现 `SyncChecks`/`UniversalChecks` 编译失败，随后被开发侧新包覆盖。
  - **`8E4312AC...`**（**当前 Steam Mods 部署与实机在跑包**，`2,942,976 B`，repo `18:25:26` / Steam `18:26:36`，SHA-256 `8E4312ACB39E1449118BA4E84B403C28AA3F92315FA2A826C9066D356FB24B9B`）：由开发侧直接部署至 Steam Mods 并触发本轮全部离线与双端定向实机复测。
  - **`1D1E52BA...`**（**仓库新构建，尚未部署至 Steam Mods**，`2,944,000 B`，`18:35:10`，SHA-256 `1D1E52BA9F4C7B37073541ACC99E5BB042F541FD0C9C97F9404239107D6CCDE6`）：已登记，按只测不擅自覆盖原则未同步至 Steam Mods。
- **离线回归核验**：
  - **`E11CE5A3...`（`20261222-101519-935494Z`）**：`FAIL`（`passed=669, failed=0, notRun=["Sync", "Universal"]`）；`build-SyncChecks.log` 6 处 `CS0117`（`SyncFaultTracker.GetCount` 不存在，位于 `Tests\Sync\Program.cs:2238/2240/2265/2267/2300/2305`），`build-UniversalChecks.log` 1 处 `CS7036`（`ComponentEffectChecks.cs(183,124)` `CollectionExtensions.TryAdd`）。
  - **开发侧迭代（`20261222-102938-372379Z`，`dllSha256: e17b284a39cf487b3698e54b6f61ea6d2a5594e1c4c860b3bc4b4100bbe0c0b5`）**：`FAIL`（`passed=1315, failed=2, notRun=[]`，提示 `sources changed during run`）；**7/8 套件通过**（`Command 39`、`Gameplay 51`、`Native 6`、`Mirror 13`、`Net 545`、**`Sync 259`** 含 `85e/85f/85g`、`UiBridgeTools 15`）。
    - Round 3 两条 `UniversalChecks` 失败**均转绿**：`Review_AbortedLoadCannotFreezeSinglePlayer` -> **`PASS`**、`T201_UniversalScribeIlExtraction_And_SymmetricMirrorRenderFaultContainment` -> **`PASS`**。
    - **新增 2 条 `UniversalChecks` 失败**（`387 passed, 2 failed`）：
      - `T501_EffectClassification_DisplayMixedHelperInheritanceClosureCollection`（`ComponentEffectChecks.cs:131` / `:39`：`base/override chain must be traced`）。
      - `T501_BudgetCache_GenericContext_And_FieldEquivalence`（`ComponentEffectChecks.cs:131` / `:73`：`entry point budget path=Unresolved: following same-module helper` 重复耗尽）。
- **双端 `.verify` 实机定向复测（`8E4312AC...`，`coop_safe_latest.rws`，`570` mods，`1.7.5041 rev1065`，`1x`）**：
  - 环境快照：Host **PID `65028`**（`PM=9,751.2 MB`, `WS=4,200.7 MB`, `CPU=875.72s`, `verseErrors=4`）/ Client **PID `3484`**（`PM=10,917.6 MB`, `WS=5,333.6 MB`, `CPU=983.61s`, `verseErrors=2`）；冷启动加入 `36s`（`rtt=15ms`），`relayRegistered=187`, `relayMismatchCount=0`, `relayFailedAttempts=0`, `fingerprintHex=85CEAF0DB2A6DEA3FDB7911FFB8DA8F02AD227A26A155FDB5B8C07328AD72E04`。
  - **`R2-BUG-01`（`PASS`）**：`unpersistedRuntimeFieldsExcluded=164`，`place_blueprint`（`Wall`, `placedCells=1`）+ `draft(889)` + `undraft(889)` 后 30s **`RELOADS_30S: 0`**，`snapshotFallbacksTriggered=0`，`snapshotFallbacksThrottled=0`，**`0 RepairBytesExceeded`**，`repairBatchesSent=37`（`1,392,378 B`），`repairOpsApplied=41`，`repairsConverged=9`。冷启动 **`[RimIris] scenario signal refresh failed` 已消除**（冷启动客机仅 `MO_Grimoire_Vertical` 1 条；重载期间另见 1 条 `[RimIris] map uniform update skipped [Ref 5A319E60]`）。**性能观察**：高强度探测期间（`probesSent: 93->276`，客机 `totalProbeWireBytes=2,026,093 B`），`clientRttMs` 飙升至 `1,641–11,375 ms`（`+30s` 仍为 `10,109 ms`）。
  - **`R2-BUG-02`（双路径 `PARTIAL / FAIL`）**：主机缓冲扩至 `peakBufferedBytes=12,999,927`（`peakBufferedFrames=2,866`），**`HistoryGapOrBaselineInvalid` 已修复**，双路径均成功进入增量追赶（`resumeOffersEvaluated=2, catchupInPlaceRepairsSent=2`），但追赶后校验仍失败：
    - `stop_session` + `3s` + `join_room`：`hasResumableClientTicket=true`（`clientLastContiguousStateSeq=6127`），`lastFallbackReason="PostCatchupIntegrityMismatch"`（`280947/750180:ComponentValueDrift`，`28.8s`，5 次 loading 采样）。
    - `drop_client_socket`（`resumeKey=1fa9038b1933434eab6315f051beaf6f`）：`lastFallbackReason="PostCatchupIntegrityMismatch"`（仍命中 Round 3 同款 8 实体 `873/877/881/885/889/280947/287220/287436:ComponentValueDrift`，`12.1s`，2 次 loading 采样）。
  - **`T3-01` 此前失败 3 类（`0 RepairBytesExceeded`）**：
    - `comp_ref`（`AT_ErodedRuinBig 41095`）：**`PASS`**（`+2.5s`, `dmm=7, drep=1, dconv=1, dfb=0`）。
    - `pawn_health`（`Ratkin 873`, `Bruise severity=1.5`）：**`PARTIAL`**（检出 `dmm=52, drep=0, dconv=0, dfb=0`，15s 内未收敛）。
    - `missing_thing`（`RF_SapphireRing 2346` `[70,137]`）：**`PARTIAL`**（检出 `dmm=62, drep=2, dconv=0, dfb=0`，15s 内未收敛）。
    - 终态 Host `integrity`：`probesSent=800, reportsEvaluated=832, mismatchesDetected=681, skippedInFlightEntities=1584, repairBatchesSent=70, repairsConverged=11, totalRepairBytesSent=3,872,014, snapshotFallbacksTriggered=1, snapshotFallbacksThrottled=0, lastFallbackReason="EntityRetryExhausted(thingId=728907,flags=MissingOnClient,attempts=2)"`（重连窗口触发的后台回退，全程 **`0 RepairBytesExceeded`**）。
  - **`R2-BUG-04` (`Catch88`) / `R2-BUG-05` (`Catch87`) & `RimCompatBatchRunner`（`v14r11_ui_client`）**：
    - `ui_explore_start`（`skipAlreadyTested=true, detectSyncFaults=true`）：`completed`（`3.48s`, `stepsExecuted=23, skippedDedup=55, mainTabsVisited=1, windowsVisited=5, gizmosVisited=14, floatMenusVisited=3, errorsFound=0, syncFaultsFound=0, worldResyncResets=0, topRootCauses=[]`）；`D:\Temp\rimbatch\v14r11_ui_client.ui.failures.jsonl` = **`0 B`**（`0 Catch87` / `0 Catch88`）。
    - `ledger_status`（`tick=3,544,690`, `Normal`）：`totalEntries=25,045` | `defEntries=24,488` | `uiEntries=542` | `desyncEntries=15` | `failingEntries=183` | `hostCovered=24,631` | `clientCovered=25,042` | `dualCovered=24,628`。
    - `AlienComp.UpdateColors()`：本轮双端 **`0`** 条。
- **双端状态与下一步建议**：Host `PID 65028` / Client `PID 3484` 保持在线（`1x`, `Playing`, `8E4312AC...`）；下轮可针对仓库已就绪的 **`1D1E52BA...`**（`2,944,000 B`）复核 `T501_*` 两条离线失败、`R2-BUG-02` `PostCatchupIntegrityMismatch`（8 实体 `ComponentValueDrift`）、`pawn_health`/`missing_thing` 15s 收敛及探测期 RTT 尖刺。

### 持续测试排查第 12 轮（部署 `8A0ABD5A...`、定向复测与 `T4-08` 非对称缺包实测回执，2026-12-22，只测不改源码）

- **构建与部署时间线**（严格只测不改源码、未碰 `GiantCreatureFramework`、未碰全局玩家 `ModsConfig.xml`）：
  - **`8A0ABD5A...`**（**本轮实际部署与实机测试包**，`2,944,000 B`，repo `18:42:16` / Steam `18:54:29`，SHA-256 `8A0ABD5AF358B14AF9B695206FC52BE56BE884C3A19AFB268DAD032ADB022109`）：检查仓库最新已滚动过 `1D1E52BA...`，经 `rimdeploy.py plan`（`exitCode=0`）确认仅变更 `RimCoop.dll` 后安全停旧双端 `65028`/`3484` 并 `apply --confirm` 提交，双端 SHA-256 校验一致。
  - **`E6A71D07...`**（**仓库最新新构建，尚未部署至 Steam Mods**，`2,964,992 B`，`19:02:57`，`+20,992 B`，SHA-256 `E6A71D07FB48C32951F3BDB645DA0D5AB3AA998A865D281731BAC8A8673A1170`）：测尾检测落地，供第 13 轮部署复测。
- **离线回归（`20261222-105440-154900Z`）**：
  - `FAIL`（`0 passed`, `build-RimCoop exited 1`）：当时开发侧并行修改源码引入编译错误 `D:\rimmod\RimStream\Source\Commands\WindowSettlementSession.cs(152,18): error CS0169: The field 'WindowSettlementClient.highWaterKeys' is never used`，导致未进入 `UniversalChecks`（未能核验 `T501_*` 两条失败是否转绿）。
- **双端 `.verify` 实机定向复测（`8A0ABD5A...`，`coop_safe_latest.rws`，`570` mods，`1x`）**：
  - 启动基线：Host **PID `64248`**（`27481`）/ Client **PID `47192`**（`27482`），`Entry` 态双端 `verseErrors=0`, `fingerprintHex=1C66F311BA001337E86374E443708C441105686AE6E16805C10C582749ED46FC`, `relayRegistered=187`, `relayMismatchCount=0`；进局后 `Playing`/`Normal`, `ready=True`, `rtt=46ms`, `HOST_ERR=5`（含 `RimBridge` 端口占用 + 4 条 `MO_Grimoire`）/ `CLIENT_ERR=1`（`MO_Grimoire_Vertical`）。
  - **`R2-BUG-02`（双路径 `PARTIAL / FAIL`）**：
    - Path 1（`stop_session` + `3s` + `join_room`）：`21.1s`, `load_samples=3`, `max_rtt=141ms`（收尾 `15ms`），`lastFallbackReason="PostCatchupIntegrityMismatch"`（`resumeOffersEvaluated=1, catchupInPlaceRepairsSent=1, resumeSucceededCount=0, resumeFallbackCount=1`），命中同款 8 实体 `873/877/881/885/889/280947/287220/287436:ComponentValueDrift`。
    - Path 2（`drop_client_socket`，`resumeKey=fa5f5c54bd564d02b03d3e2e1f945bfd`）：`19.3s`, `load_samples=3`, `max_rtt=156ms`（收尾 `15ms`），`lastFallbackReason="PostCatchupIntegrityMismatch"`（`resumeOffersEvaluated=2, catchupInPlaceRepairsSent=2, resumeSucceededCount=0, resumeFallbackCount=2`），仍命中同款 8 实体 `ComponentValueDrift`。
    - `peakBufferedBytes=13,823,573`, `peakBufferedFrames=2,659`。
  - **`T3-01` 30s 收敛复查（均已 `PASS`，全程 `0 RepairBytesExceeded` / `0` 回退）**：
    - `pawn_health`（`Ratkin 873`, `Bruise severity=1.5`）：**`PASS`**（`+10.4s` 收敛，`dmm=12, drep=1, dconv=1, dfb=0`）。
    - `missing_thing`（`RF_SapphireRing 2346` `[70,137]`）：**`PASS`**（`+8.7s` 收敛，`dmm=10, drep=3, dconv=2, dfb=0`）。
    - **RTT 观察**：重连阶段 `max_rtt` 降至 `141–156ms`（显著优于 `8E4312AC...`），稳态背景探测仅偶发 `625ms`；但在高强度 `T3-01` 修复探测窗口内，`clientRttMs` 仍出现 **`2,656–5,110 ms`** 尖刺。
- **`T4-08`（`R2-ENV-02`）非对称缺包客机隔离实测（`kcb.pottingdeco`，`570 -> 569`）**：
  - 备份校验：`.verify\client-runtime\Config\ModsConfig.xml` 基线 SHA-256 `91027AA38E02B18E674EDF7F01515CC0326709B7A3C7DB2EA01EDF887ED950FE` -> `.bak_pre_t408`；仅停客机 `47192` 并移除 `kcb.pottingdeco`（`570 -> 569`），客机 `PID 76388` 启动 `fp=E939E467827A`, `err=0`。
  - **连接与兼容态**：客机在 `123s` 达成 `Authenticated`，双端准确上报 **`missingModCount=1`**，客机激活 **`isClientCompatibilityActive=True`**；镜像进局（`Playing`）后客机仅 `1` 条既有报错（`MO_Grimoire_Vertical`），无缺包崩溃。
  - **待查缺口（`PARTIAL`）**：`coop_safe_latest.rws` 存档含 3 处 `KCB_Potting` 文本匹配，但进局后客机长期停留在 `isMirrorWorldReady=False, isMirrorWorldLoading=False`，且 `readOnlyEntityCount=0, visualPlaceholderCount=0, sanitizedPrunedItemCount=0`（未观测到 `PlaceholderMarkerSync` 占位计数非零）。
  - **退房清理**：执行 `stop_session` 后双端 `modCompat` 全部归零（`isClientCompatibilityActive=False, missingModCount=0, readOnlyEntityCount=0, visualPlaceholderCount=0`）。
  - **配置恢复校验**：已停用 `569` 客机 `PID 76388`，从 `.bak_pre_t408` 恢复 `.verify\client-runtime\Config\ModsConfig.xml`，实测 SHA-256 **`91027AA38E02B18E674EDF7F01515CC0326709B7A3C7DB2EA01EDF887ED950FE`**（严格匹配基线）。
- **当前状态与下一步**：Host **`PID 64248`** 在线（`8A0ABD5A...`），`569` 临时客机已停且 `ModsConfig.xml` 已严格还原；下轮（第 13 轮）可直接部署仓库新构建 **`E6A71D07...`**（`2,964,992 B`）重跑离线 `8/8`（含 `T501_*`），并复测 `R2-BUG-02` `PostCatchupIntegrityMismatch`、修复期 RTT 尖刺与 `T4-08` `isMirrorWorldReady`/占位标记非零场景。

### 持续测试排查第 13 轮（部署 `E6A71D07...`、定向复测 `R2-BUG-02` 与 `T4-08` 真蓝图实测回执，2026-12-22，只测不改源码）

- **构建与部署时间线**（严格只测不改源码、未碰 `GiantCreatureFramework`、未碰全局玩家 `ModsConfig.xml`）：
  - **`E6A71D07...`**（**本轮实际部署与实机测试包**，`2,964,992 B`，repo `19:02:57` / Steam `19:25:33`，SHA-256 `E6A71D07FB48C32951F3BDB645DA0D5AB3AA998A865D281731BAC8A8673A1170`）：`rimdeploy.py plan`（`exitCode=0`）仅变更 `RimCoop.dll`，停旧 Host `64248` 后 `apply --confirm` 提交，双端 SHA-256 校验一致。
  - **`AFFE889C...`**（**测尾最新仓库新构建，尚未部署至 Steam Mods**，`2,985,984 B`，`19:41:23`，`+20,992 B`，SHA-256 `AFFE889C85A3FD60CE0AD105A82744F317E956C611E674A7DAE4CB1D1F23C170`）：供第 14 轮部署复测。
- **离线回归（`20261222-112541-502715Z`）**：
  - R12 的 `WindowSettlementSession.cs(152,18): error CS0169` **已消失**；但当时开发侧仍在编辑同文件，触发新语法错误 `WindowSettlementSession.cs(591,102): error CS1026: ) expected`（`FAIL 0 passed, build-RimCoop exited 1`），未能进入 `UniversalChecks` 复核 2 条 `T501_*`。
- **双端 `.verify` 定向实测（`E6A71D07...`，`coop_safe_latest.rws`，`570` mods，`1x`）**：
  - 启动基线：Host **PID `82380`**（`27481`）/ Client **PID `89372`**（`27482`），`Entry` 态双端 `verseErrors=0`, `fingerprintHex=E708A5B6AFA158D3AFF9191623206C255EA1F958B80DD5CED54881EB26D884B9`, `relayRegistered=187`, `relayMismatchCount=0`；进局后 `Playing`/`Normal`, `ready=True`, `H_ERR=4` / `C_ERR=2`（仅既有 `RimBridge` 端口占用 + `MO_Grimoire`），零新包回归报错。
  - **`R2-BUG-02`（双路径 `PARTIAL / FAIL`）**：
    - Path 1（`stop_session` + `3s` + `join_room`）：`46.0s`, `load_samples=2`, `max_rtt=547ms`（收尾 `15ms`），`lastFallbackReason="TransportSendFailed"`（`resumeOffersEvaluated=1, catchupInPlaceRepairsSent=0, resumeFallbackCount=1`）。
    - Path 2（`drop_client_socket`，`resumeKey=91c81a4b67c146be9fdfe215188b3aa2`）：`16.5s`, `load_samples=2`, `max_rtt=78ms`（收尾 `31ms`），`lastFallbackReason="PostCatchupIntegrityMismatch"`（`resumeOffersEvaluated=2, catchupInPlaceRepairsSent=1, resumeFallbackCount=2`），仍命中同款 8 实体 `873/877/881/885/889/280947/287220/287436:ComponentValueDrift`。
    - 缓冲峰值 `peakBufferedBytes=18,303,102`（后升至 `19,145,585`），`peakBufferedFrames=2,523`；稳态 10s `clientRttMs = [0, 31, 31, 15, 32] ms`（重载期新增 2 条既有瞬态 `[RimIris]` `5A319E60` / `47601544`）。
- **`T4-08` 缺口根因查明与真蓝图复测（`kcb.pottingdeco`，`570 -> 569`，`PARTIAL`）**：
  - **R12 `ro=0` 根因确认**：核查 `coop_safe_latest.rws` 内 `<def>KCB_Potting*` = **`0`**、`<def>KCB_TablePot*` = **`0`**（R12 命中仅为 `<li>KCB_Potting_A</li>` 等清单/过滤项）。
  - **真蓝图实测**：在 Host Map 0 `(125, 120)` 放置 `KCB_Potting_A` 蓝图（`placedCells=1`，未覆盖存档），停用 `570` 客机 `89372`、移除 `kcb.pottingdeco` 后以 `569` 客机 `PID 62308`（`fp=179E9D84453E`）连房。
  - **实测结果**：
    - `129s` 达成 `Authenticated`，`289s` 进局 `Playing`：双端上报 **`missingModCount=1, versionMismatchModCount=1`**，客机 **`isClientCompatibilityActive=True, readOnlyEntityCount=1`**（**首次证实缺包只读实体链路生效**），客机无缺包崩溃（仅 `RimBridge` + `MO_Grimoire_Vertical` 2 条既有错误）。
    - **剩余缺口**：客机 **`visualPlaceholderCount=0`**, `sanitizedPrunedItemCount=0`, 且 **`isMirrorWorldReady` 持续为 `False`**（`LOAD: False, RTT: 31`）。
    - **退房清理**：`stop_session` 后双端 `modCompat` 全部归零。
  - **配置还原校验**：已停用 `569` 客机 `PID 62308`，从 `.bak_pre_t408` 恢复 `.verify\client-runtime\Config\ModsConfig.xml`，实测 SHA-256 **`91027AA38E02B18E674EDF7F01515CC0326709B7A3C7DB2EA01EDF887ED950FE`**（严格匹配基线）。
- **当前状态与下一步**：Host **`PID 82380`** 在线（`E6A71D07...`），临时 `569` 客机已停且 `ModsConfig.xml` 已还原；下轮（第 14 轮）可部署仓库新构建 **`AFFE889C...`**（`2,985,984 B`）复核离线 `8/8`、`R2-BUG-02`（`TransportSendFailed` / `PostCatchupIntegrityMismatch`）以及 `T4-08` `visualPlaceholderCount` / `isMirrorWorldReady`。

### 持续测试排查第 14 轮（部署 `AFFE889C...`、离线 `8/8` 全绿与 `R2-BUG-02` 双路径复测回执，2026-12-22，只测不改源码，双端保持在线）

- **构建与部署**（严格只测不改源码、未碰 `GiantCreatureFramework`、未碰全局玩家 `ModsConfig.xml`）：
  - **`AFFE889C...`**（**当前 Steam Mods 部署与实机在跑包**，`2,985,984 B`，repo `19:41:23` / Steam `19:42:59`，SHA-256 `AFFE889C85A3FD60CE0AD105A82744F317E956C611E674A7DAE4CB1D1F23C170`）：`rimdeploy.py plan`（`exitCode=0`）仅变更 `RimCoop.dll`，停旧 Host `82380` 后执行 `apply --confirm` 提交，仓库与 Steam Mods SHA-256 校验一致。
- **离线回归（`20261222-114307-834816Z`，`dllSha256: d02ca58e479d998ebd9f68e1e6601a37392c2e57cb1a4065287eefdfffe6afd2`）**：
  - **`PASS 8/8`（`1,318 passed, 0 failed, 0 notRun, errors=[]`）**：R13 的 `WindowSettlementSession.cs(591,102): error CS1026` 与 R11 新增 2 条 `T501_*` 失败**全部转绿**：`Command 39`、`Gameplay 51`、`Native 6`、`Mirror 13`、`Net 545`、`Sync 259`、`UiBridgeTools 15`、**`Universal 390`**（无 `sources changed during run`）。
- **双端 `.verify` 常规健康检查与 `R2-BUG-02` 复测（`AFFE889C...`，`coop_safe_latest.rws`，`570` mods，`1x`）**：
  - **常规健康检查（`PASS`）**：Host **PID `73352`**（`27481`）/ Client **PID `57336`**（`27482`），冷启动进局 `42s`（`ready=True, rtt=32ms`），`relayRegistered=187, relayMismatchCount=0, relayFailedAttempts=0`；**双端全程 `H_ERR=4` / `C_ERR=2`**（仅既有 `RimBridge` 端口占用 + `MO_Grimoire`），零新包回归报错、零 `[RimIris]` 重载瞬态报错。
  - **`R2-BUG-02`（双路径 `PARTIAL / FAIL`）**：
    - Path 1（`stop_session` + `3s` + `join_room`）：`73.6s`（30 采样内未置 `ready=True`），`load_samples=3`, `max_rtt=282ms`；R13 的 `TransportSendFailed` **未复现**，回退原因为 **`PostCatchupIntegrityMismatch`**（`resumeOffersEvaluated=1, catchupInPlaceRepairsSent=1, resumeFallbackCount=1`），命中同款 8 实体（其中 `885` 新增显示 `PawnHoldingDrift, ComponentValueDrift`）。
    - Path 2（`drop_client_socket`，`resumeKey=e198ac957ae14988b9b57aef6a2cb3b9`）：`33.4s`（`ready=True`），`load_samples=3`, `max_rtt=1,125ms`（收尾 `94ms`），回退原因为 **`HistoryGapOrBaselineInvalid`**（`resumeOffersEvaluated=2, catchupInPlaceRepairsSent=1, resumeFallbackCount=2`，`peakBufferedBytes=15,227,988, peakBufferedFrames=2,412`）。
    - 稳态 10s `clientRttMs = [188, 329, 47, 16, 31] ms`。
  - **`T4-08`**：本轮按计划跳过 569 重启（缺口 `visualPlaceholderCount=0` / `isMirrorWorldReady=False` 已于 R13 真蓝图实测确认并入账）。
- **双端状态与下一步**：Host **`PID 73352`** / Client **`PID 57336`** 保持在线（`AFFE889C...`, `570` mods, `1x`, `ready=True`）；当前离线回归已 **`8/8` 全绿（`1,318 passed`）**，实机主要剩余阻塞为 `R2-BUG-02`（`PostCatchupIntegrityMismatch` 8 实体 `ComponentValueDrift`/`PawnHoldingDrift` 与 Path 2 `HistoryGapOrBaselineInvalid`）及 `T4-08` `visualPlaceholderCount=0` / `isMirrorWorldReady=False`。

### 持续测试排查第 15 轮（部署 `06E02846...`、离线 `8/8` 全绿与 `R2-BUG-02` 双路径复测回执，2026-12-22，只部署与实测，双端保持在线）

- **部署**（严格只部署与测试，未运行 `dotnet build`、未改源码、未碰 `GiantCreatureFramework`、未碰全局玩家 `ModsConfig.xml`）：
  - **`06E02846...`**（**当前 Steam Mods 部署与实机在跑包**，`3,013,120 B`，repo `19:57:05` / Steam `20:00:07`，SHA-256 `06E028460A46CCFC3C0C6B349D4D53572552054ED590DC18F004FC2D6BFF6D81`）：停旧双端 Host `73352` / Client `57336` 后，`rimdeploy.py plan`（`exitCode=0`，token `d198da8027e5d28619aeffdc8c6d283aecbd3914b77bdd657e4491181d37f666`）仅变更 `RimCoop.dll`，`apply --confirm` 提交（`state: "committed"`），仓库与 Steam Mods SHA-256 校验一致。
- **离线回归（`20261222-120015-409057Z`）**：
  - **`PASS 8/8`（`1,326 passed, 0 failed, 0 notRun, errors=[]`）**：较 R14（`1,318 passed`）**新增 `8` 条 `T502_*` 用例全绿**：`Command 39`、`Gameplay 51`、`Native 6`、`Mirror 13`、`Net 545`、`Sync 259`（含 `91d–91k`）、`UiBridgeTools 15`、**`Universal 398`**（含 `T502_HostAssignedCorrelation_EpochAndSingleFinalization`、`T502_AnimationButtonEnterAndClose_EachPrizeOnce`、`T502_CloseRefusal_CancelAndEarlyClose`、`T502_ParentEpochDisconnectAndLateCallbacks`、`T502_PostCommitUnknownDoesNotRetryOrRollback`、`T502_PendingReservationAndTerminalHistoryBounds`、`T502_AssignmentReplyCodecAndUncertainReceiptClassification`、`T502_ReadOnlyProxyAndSingleSafeUiCompletion`）。
- **双端 `.verify` 常规健康检查与 `R2-BUG-02` 复测（`06E02846...`，`coop_safe_latest.rws`，`570` mods，`1x`）**：
  - **常规健康检查 & `R4-04` / `c4b2ced` 冒烟（`PASS`）**：Host **PID `79180`**（`27481`）/ Client **PID `55556`**（`27482`），冷启动进局 **`39.7s`**（`ready=True, rtt=31ms`），`relayRegistered=187, relayMismatchCount=0, relayFailedAttempts=0`，`unpersistedRuntimeFieldsExcluded=164`；`verseErrors`：Host `4`（既有 `MO_Grimoire_Vertical` + 3× `MO_Grimoire*` `PostLoadInit`）、Client `5`（既有 `TabulaRasa` IO 锁、`Outland_Eyes` / `AFU_BodyAttachment` 配置、`RimBridge` 10048 端口、`MO_Grimoire_Vertical`）。**`Dialog_Multiplayer`/`RimCoopOverlay`/`RimCoopTabOverlay` 与 `[RimIris]` 全程 `0` 报错**；`get_policy` 执行策略正常（`mode="coop_player"`），当前 33 个在线 MCP 工具未暴露独立只读能力扫描工具。
  - **`R2-BUG-02`（双路径 `PARTIAL / FAIL`，但恢复速度显著加快、`HistoryGapOrBaselineInvalid` 未复现）**：
    - Path 1（`stop_session` + `3s` + `join_room`）：**`27.8s`** 恢复 `ready=True`（较 R14 `73.6s` 未就绪显著改善），`load_samples=2`, `max_rtt=891ms`（收尾 `16ms`），`lastFallbackReason="PostCatchupIntegrityMismatch"`（`resumeOffersEvaluated=1, catchupInPlaceRepairsSent=1, resumeFallbackCount=1`），命中 `873:PawnHealthDrift, ComponentValueDrift, 877/881/885/889/280947/287220/750174:ComponentValueDrift`（`885` 本轮无 `PawnHoldingDrift`）。
    - Path 2（`drop_client_socket`，`resumeKey=bce1e5bb37474c9bbb5d1e1a40145b0e`）：**`10.4s`** 恢复 `ready=True`（较 R14 `33.4s` 提速），`load_samples=2`, `max_rtt=438ms`（收尾 `47ms`）；R14 的 `HistoryGapOrBaselineInvalid` **未复现**，回退原因仍为 **`PostCatchupIntegrityMismatch`**（`resumeOffersEvaluated=2, catchupInPlaceRepairsSent=2, resumeFallbackCount=2`），仍命中 `873/877/881/885/889/280947/287220/287436:ComponentValueDrift`。
    - 缓冲峰值 `peakBufferedBytes=20,954,528`, `peakBufferedFrames=2,821`；稳态 10s `clientRttMs = [391, 16, 78, 0, 15] ms`（基线期单次尖刺 `1,797ms`）。
- **双端状态与下一步**：Host **`PID 79180`** / Client **`PID 55556`** 保持在线（`06E02846...`, `570` mods, `1x`, `ready=True`）；当前离线 **`8/8` 全绿（`1,326 passed`）**，实机剩余阻塞为 `R2-BUG-02`（`PostCatchupIntegrityMismatch` 8 实体 `ComponentValueDrift` / `873:PawnHealthDrift`）及 `T4-08`（`visualPlaceholderCount=0` / `isMirrorWorldReady=False`）。

---

<a id="edge-audit-backlog-20261222"></a>
## Phase 55–63 深度边缘排查待修复清单（2026-12-22，共 22 项；EDGE-17～22 已实现并通过专项回归）

[主任务板](../task.md#edge-audit-backlog-20261222) · [协同写窗分配板](round3-allocation.md)

- **基线说明**：
  - 当前实机已部署基线：Phase 1–53 已完成双端 3/3 验收（`Mods\RimCoop\1.7\Assemblies\RimCoop.dll` SHA-256 `84F6461AFA43FF6238AD1CFC7DC739AB277C9BFBF2D83F78DDBB6185319FC6CD`）。
  - **Round 2 独立测试与部署回执（2026-12-22，基线 `F147AB287BA21E1C02ABB5DDB7CDD73C6B878FACEA72BDF505BE6963635376D1`）**：`rimdeploy.py apply` 成功部署并清理 3 份旧备份（Steam 侧 SHA-256 一致）；`_Work/offline/20261222-074718-255953Z/report.json` **8/8 套件 PASS（`1,301 passed / 0 failed`）**；570 Mod 双端实机（`1x`）：`T3-02` `PARTIAL`（建蓝图/建储存区/改工作优先级/征召移动+Shift 排队与旁观者拒绝生效，但捕获 `place_blueprint`/`undraft` 后短暂触发镜像重载导致紧随指令报 `No active game.`）、`T2-03` `PARTIAL / FAIL`（19s 恢复且 tick 1:1，但仍执行完整重载地图 `142/225`）、`T3-01`/`T3-03`/`T4-08` `BLOCKED`、`ARCH-QA-01` `PARTIAL`；5 节点截图已核验并清空（`QA_TMP_EXISTS=False`）；Host `verseErrors` `4->4`，Client `verseErrors` `0->2`（新增 `[RimIris] scenario signal refresh failed`）；`.verify` 已停、`ModsConfig.xml` SHA-256 未变。
  - **独立测试回执（Round 1 历史，2026-12-22，`FAIL / BLOCKED`）**：针对 `RimCoop.dll`（`2,814,976 B`，SHA-256 `5145D24348C93DAEAB14F7EC3BBA86F52709A76B0E485CE6FB86C58ED8828646`）运行 `Tests/run_offline.py`（`_Work/offline/20261222-073515-568178Z/report.json`）：7/8 套件 PASS，`Universal` **FAIL（`369/375`）**，失败项为 `Play06`、`M5_ComponentOnGuiCircuitBreaker`、`T202_EdgeGuards`、`EDGE19`（`SliderGuiState` ctor 缺失）、`EDGE05`（前置条件失败）、`EDGE02_11`（`NRE`）。`rimdeploy.py plan` 因 Steam `Mods\RimCoop\1.7\Assemblies\` 3 份旧 `.bak_pre_*` 备份阻断（exit `3`），故实机部署与双端验收 **`BLOCKED`**。
  - **已入工作区、待统一部署（8 项，Phase 54–55）**：`#545-U1`（拦截镜像客机修改类 LudeonTK 调试窗并清 `DebugSettings.devPalette`）、`#545-U2`（`UniversalIntentPatches` 与 `TradeDeal_TryExecute_Prefix` 客机观察者前置早退）、`#545-R1`（`Stance_Warmup.drawAimPie` `is int` -> `is true` 修复瞄准扇形位恒假）、`#545-R2`（穿戴服装 `CompColorable` 哈希）、`#545-R3`（`Fire.fireSize` 与 `CompFireOverlayBase.startedGrowingAtTick` 哈希）、`#556-U1`（`Dialog_FormCaravan` / `Dialog_SplitCaravan` / `Dialog_LoadTransporters` 校验发送成功再关窗）、`#556-U2`（`MainTabWindow_Quests` 隐藏/忽略按钮在观察者或发送失败时回滚）、`#556-R2`（`WorkReservationSync` `WORK4:` 镜像 `Pawn_JobTracker.jobQueue`）。
  - **写窗协调提醒**：下表各项均要求**零新增 Harmony 钩子、通用层修复**；由于当前 `dev-task2-p0` 与 `dev-task4` 仍在部分分片文件上施工，认领下表项前须先在 [round3-allocation.md](round3-allocation.md) 核对文件写窗后再合入。
  - **已核实无需重复处理**：`#580-R1`（`GasGrid` 刷新补 `MapMeshFlagDefOf.Gas`）已在 `Source/Sync/ClientSyncApplier.SubstatesAndReconcile.cs:278` 落地。

| 编号 | 优先级 | 来源 ID | 涉及文件与行号 | 缺陷现象与根因 | 零新增钩子通用修复方案 | 状态 |
| :---: | :---: | :---: | :--- | :--- | :--- | :---: |
| **`EDGE-01`** | `P1` | `#574-R1` | `Source/Sync/HostSyncPublisher.EntitiesAndGrids.cs:680,714-725` | **主机自动推进的 `Bill_Production` 状态（`repeatCount--`、`paused` 自动暂停/恢复）永不同步客机**：现有仅钩 `BillStack` 结构增删改与 UI 关窗，主机 `Notify_IterationCompleted` / `ShouldDoNow` 自动变更无脏标，客机工作台清单次数与暂停态永久陈旧。 | 在 `HostSyncPublisher.EntitiesAndGrids.cs` 脏扫与签名中纳入 `IBillGiver.BillStack`（`Count`、`loadID`、`suspended`，及 `Bill_Production` 的 `repeatCount`/`paused`），变化时复用既有 `BillStackScribe` / `NotifyBillStackMutated` 或触发 `IBillGiver` 刷新。 | 已完成离线修复与单测（待双端实机合验） |
| **`EDGE-02`** | `P1` | `#576-U1` | `Source/Commands/GlobalAndDlcDialogSync.cs:328-336,362-370`、`Source/Commands/RitualAndLaunchSync.cs:286-293,310-325,598-607` | **4 类 DLC/仪式确认弹窗忽略 `SendClientStateAction` 返回值并无条件关闭**：`Dialog_CreateXenogerm`、`Dialog_ChangeDryadCaste`、`Dialog_BeginRitual` / `Dialog_BeginGravshipLaunch` / 授勋仪式、`Dialog_BeginPsychicRitual` 在观察者或发包失败时仍执行 `postStartConfirm()` 并关窗，静默丢弃玩家配置。 | 捕获 `bool sent = ColonyStateSync.SendClientStateAction(...)`；仅 `sent == true` 时执行 `postStartConfirm()` 与 `Close()`，否则保持弹窗打开并弹出既有本地化 `RimCoop_SendFailed`。 | 已完成离线修复与单测（待双端实机合验） |
| **`EDGE-03`** | `P2` | `#571-R1` | `Source/Sync/HostSyncPublisher.EntitiesAndGrids.cs:680,845-1062` | **`CompFlickable` 与 `CompPowerTrader` 缺失主机脏扫哈希**：停电、太阳耀斑、电池耗尽、重新连网或小人完成拉闸（`DoFlick` 翻转 `SwitchIsOn`）不会触发刷包，客机 `_Off` 贴图、断电覆盖层与通电音效持续失步。 | 将 `CompFlickable`（`SwitchIsOn`、`wantSwitchOn`）与 `CompPowerTrader`（`PowerOn`、量化 `powerOutputInt`）纳入 `:680` 脏扫门控及 `MixCoreStatefulBuildingAndCompSignature`（`:845-1062`）。 | 已完成离线修复与单测（待双端实机合验） |
| **`EDGE-04`** | `P2` | `#564-R1` | `Source/Sync/HostSyncPublisher.PosesAndVitals.cs:1262-1270` | **`Pawn_GuestTracker` 签名遗漏非 UI 变更字段**：仅哈希了 `resistance`/`will`/`recruitable`/`GuestStatus`，遗漏 `ExclusiveInteractionMode`、`slaveInteractionMode`、`ideoForConversion`、`Released`、`HostFaction`、`SlaveFaction` 与 `enabledNonExclusiveInteractions`，主机事件/脚本变更后客机访客页签失步。 | 在 `p.guest` 哈希段混入上述全部字段（`enabledNonExclusiveInteractions` 沿用私有缓存 `FieldInfo`）。 | 已完成离线修复与单测（待双端实机合验） |
| **`EDGE-05`** | `P2` | `#564-R2` | `Source/Sync/ClientSyncApplier.EntitiesAndVisuals.cs:272,610,917-923` | **物体移除/替换后针对 `Thing` 的 `Designation` 删除包被静默丢弃**：`FlushDesignationDeltas` 晚于 `Despawn` 执行，客机先 `DeSpawn` 后 `FindThingById` 返回 `null` 直接 `continue`，导致 `map.designationManager` 永久残留已销毁实体引用。 | 在 `ApplyThingDespawn`（`:610`）与 `ApplyThingSpawn` 替换分支（`:272`）调用 `map.designationManager?.RemoveAllDesignationsOn(existing)`（并可在 `!d.IsAdd && t == null` 时按 `thingIDNumber` 兜底清理）。 | 已完成离线修复与单测（待双端实机合验） |
| **`EDGE-06`** | `P2` | `#556-R1` | `Source/Sync/HostSyncPublisher.SubstatesAndWorld.cs:974-1038` | **`ComputeLordsSignature` 遗漏 `lord.ownedCorpses` 与 `lord.ticksInToil`**：客机 `Lord` 尸体归属及围攻/仪式/袭击阶段计时读数陈旧。 | 在 `ComputeLordsSignature` 混入 `lord.ownedCorpses` 计数及 `thingIDNumber`，并按粗粒度混入 `lord.ticksInToil / 250`。 | 已完成离线修复与单测（待双端实机合验） |
| **`EDGE-07`** | `P2` | `#571-R2` | `Source/Sync/HostSyncPublisher.PosesAndVitals.cs:669,967`、`Source/Sync/ClientSyncApplier.EntitiesAndVisuals.cs:1385-1399` | **`Pawn_HealthTracker.immunity` 参与脏哈希却未序列化与回放**：`immunityList` 独立于 `HediffSet`，导致主机每次免疫度推进都白白重发未变的 `HediffSetXml`，而客机疾病免疫进度条停留在初始快照值。 | 在现有 `PawnInspectSyncMessage`（或健康增量刷新）携带 `pawn.health.immunity` XML，客机通过 `TryRefreshExposableInPlace(pawn.health.immunity, xml, map)` 原位应用。 | 已完成离线修复与单测（待双端实机合验） |
| **`EDGE-08`** | `P2` | `#574-R2` | `Source/Sync/HostSyncPublisher.PosesAndVitals.cs:1208-1237,1501-1545` | **装备/服装哈希遗漏尸污、锁定、风格与非 UI 强制穿戴**：`WornByCorpse`、`p.apparel.IsLocked`、`StyleDef` 及非 UI `OutfitForcedHandler.SetForced` 变化不会触发刷新。 | 在 `:1208-1237` 混入 `item.StyleDef?.shortHash ?? 0`、`apparel.WornByCorpse`、`p.apparel.IsLocked(apparel)` 及 `p.outfits?.forcedHandler?.ForcedApparel` 计数与 ID。 | 已完成离线修复与单测（待双端实机合验） |
| **`EDGE-09`** | `P2` | `#578-R1` | `Source/Sync/HostSyncPublisher.EntitiesAndGrids.cs:680,845-1062` | **`CompGlower` 非 UI 改色/改半径缺少主机脏扫**：现有钩子仅监听 `Glows` 布尔翻转，主机脚本或模组变更 `GlowColor`/`GlowRadius` 时客机灯光不变（客机 `ReconcileSpawnedCompGlower` 已就绪）。 | 在 `MixCoreStatefulBuildingAndCompSignature` 中连同 `EDGE-03` 混入 `CompGlower`（`Glows`、`GlowColor`、量化 `GlowRadius`）。 | 已完成离线修复与单测（待双端实机合验） |
| **`EDGE-10`** | `P2` | `#578-R2` | `Source/Sync/HostSyncPublisher.EntitiesAndGrids.cs:680,689-1112` | **`Building_PlantGrower.GetPlantDefToGrow()` 未参与主机脏扫**：水培槽/花盆经非 UI 途径切换作物时客机失步。 | 在 `:680` 与 `MixCoreStatefulBuildingAndCompSignature` 混入 `grower.GetPlantDefToGrow()?.shortHash ?? 0`。 | 已完成离线修复与单测（待双端实机合验） |
| **`EDGE-11`** | `P2` | `#571-U1` | `Source/Commands/ContainerFishingPortalSync.cs:504-526` | **`Dialog_EnterPortal.TryAccept` 忽略发送结果并直接关闭**：观察者或发包失败时仍返回 `__result = true`，静默丢弃入界选择。 | 校验 `!CoopPresenceManager.IsLocalSpectator` 且捕获 `SendClientStateAction` 返回值；仅成功时 `__result = true`，否则保留窗口并提示 `RimCoop_SendFailed`。 | 已完成离线修复与单测（待双端实机合验） |
| **`EDGE-12`** | `P2` | `#574-U1` | `Source/Commands/ColonyStateSync.Registration.cs:1383-1399` | **`PawnColumnWorker_AutoRepair` 观察者点击本地改写无回滚**：Postfix 直接发出 `EmitStateAction`，观察者被拦截后本地 `comp.autoRepair` 保持错乱状态。 | 在 `AutoRepairColumn_DoCell_Postfix`（`:1395`）检测到 `isClient && CoopPresenceManager.IsLocalSpectator` 时还原 `comp.autoRepair = __state == 1;` 并早退。 | 已完成离线修复与单测（待双端实机合验） |
| **`EDGE-13`** | `P2` | `#576-U2` | `Source/Commands/ColonyStateSync.Registration.cs:620-641,875-884,1164-1180,1285-1329,1360-1381`、`Source/Commands/ExposableDiffSession.cs:201-210,263-272,295-304` | **5 类 Postfix/捕获型 UI 变更缺少观察者/发包失败回滚**：涵盖 `ITab_Entity`（收容/抽生物铁）、`PlaySettings`（自动家园区/重建/手动优先级）、`ITab_Pawn_Visitor`（含转化信仰与奴隶模式弹窗）、`ITab_Bills` 页签编辑，以及 `ExposableDiffSession`（覆盖 `UniversalPawnTableSync` 全部模组列表列）。 | 对齐既有 `EndStudyNotesCapture` / `ApplyOverviewTabCarePostfix` 模式：观察者或 `EmitStateAction` 返回 `false` 时立即还原捕获前状态/`BeforeXml`。 | 已完成离线修复与单测（待双端实机合验） |
| **`EDGE-14`** | `P2` | `#582-U1` | `Source/Commands/RemotePromptBridge.cs:1766-1874` | **客机远端提示回包缺少观察者守卫且忽略 `TrySendToHost` 返回值**：`ShowClientMessageBox`、`SendFloatMenuSelect`、`SendSliderConfirm`、`SendMapTargetConfirm`、`SendWorldTargetConfirm` 无条件置 `responded = true` / 清选中抑制并吞掉发送失败。 | 入口对 `IsLocalSpectator` 早退；仅在 `TrySendToHost(...) == true` 时置 `responded = true` 与清抑制，失败则提示 `RimCoop_SendFailed`。 | 已完成离线修复与单测（待双端实机合验） |
| **`EDGE-15`** | `P2` | `#582-U2` | `Source/Commands/UniversalIntentPatches.cs:1226-1412`、`Source/Commands/RitualAndLaunchSync.cs:780-790` | **4 处 `Designator` Prefix 缺少观察者守卫并无条件取消选工具**：`Designator_DesignateSingleCell/MultiCell/Thing` 与 `MoveGravship_DesignateSingleCell` 在观察者或发包失败时仍执行蓝图展开/颜色捕获/`Deselect()` 及修改 `deselectedRotation`。 | 4 处 Prefix 顶部增加 `IsLocalSpectator` 返回 `false` 早退；仅在发送成功时调用 `Deselect()`。 | 已完成离线修复与单测（待双端实机合验） |
| **`EDGE-16`** | `P3` | `#582-U3`、`#584-R1` | `Source/Commands/VanillaExpandedCompatBridge.cs:51-56,91-96`、`Source/Sync/ClientSyncApplier.EntitiesAndVisuals.cs:990` | **两项低危边缘打磨**：① VEF 技能/管道桥在 `submit()` 前无条件清空 `currentTargetingIndex` 或提前推进窗口基线，未守卫观察者/发包失败；② `VisualEventKind.Sound` 越界回落 `SoundInfo.OnCamera()` 未校验 `Find.CurrentMap == map`，多地图时可能跨图播音。 | ① 仅在 `!IsLocalSpectator` 且发送成功时推进基线/重置状态；② `:990` 回落播音增加 `Find.CurrentMap == map` 判断。 | 已完成离线修复与单测（待双端实机合验） |
| **`EDGE-17`** | `P1` | `#589-R1` | `Source/Sync/HostSyncPublisher.EntitiesAndGrids.cs:680,845-1062`、`Source/Sync/MirrorSyncPatches.cs:585-591` | **`CompBreakdownable.DoBreakdown()` 主机故障从未检测同步**：仅钩了 `Notify_Repaired()`，主机机器/空调/发电机/炮塔故障时不发刷包，客机无故障覆盖层且供电/故障态失步（客机 `ThingScribeSerializer.ThingsAndComps.cs:244-257` 已就绪）。 | 将 `CompBreakdownable`（`BrokenDown`）纳入 `:680` 脏扫门控及 `MixCoreStatefulBuildingAndCompSignature`（`:845-1062`）。 | ✅ 离线已实现及专项回归通过（dev-edge17-22） |
| **`EDGE-18`** | `P2` | `#592-R1` | `Source/Sync/HostSyncPublisher.EntitiesAndGrids.cs:680,845-1062` | **7 类原版/DLC 有状态 `ThingComp` 缺失主机脏扫哈希**：`CompMaintainable`（`ticksSinceMaintain`）、`CompPollutionPump`（`ticksUntilPump`/`currentIntervalPumps`/`disabledByArtificialBuildings`）、`CompDissolution`（`dissolveTicks`）、`CompStudyUnlocks`（`nextIndex`/`studyProgress`）、`CompDryadHolder`（`tickComplete`/`tree`）、`CompVoidStructure`（`activated`）、`CompFleshmassHeart`（`threatPoints`/`fleshbeastPoints`/`nextFleshbeast`/`lastGrowthCycle`/`nerveBundlesThisGrowthCycle`/`spittersThisGrowthCycle`）。 | 连同 `EDGE-03`/`EDGE-09`/`EDGE-10`/`EDGE-17` 一并纳入 `:680` 门控与 `MixCoreStatefulBuildingAndCompSignature`（或抽统一量化哈希辅助）。 | ✅ 离线已实现及专项回归通过（dev-edge17-22） |
| **`EDGE-19`** | `P2` | `#589-U1` | `Source/Commands/UniversalGizmoSliderSync.cs:303-311,625-627,676-682` | **非 `Command` 自定义 Gizmo 缺少发包失败回滚**：`PsychicEntropyGizmo`、`MechCarrierGizmo`、`Gizmo_Slider` 及其表头开关仅对观察者回滚，普通客机发包失败时忽略 `EmitStateAction`/`SendClientStateAction` 返回值导致本地值飘移。 | `EmitSliderChange` 与 `EmitSliderHeaderToggleChange` 改返回 `bool`；`isClient && !sent` 时还原 `before` 值（`limitEntropyAmount`/`maxToFill`/`TrySetTarget`/`RestoreSliderHeaderToggle`）并提示 `RimCoop_SendFailed`。 | ✅ 离线已实现及专项回归通过（dev-edge17-22） |
| **`EDGE-20`** | `P2` | `#593-U1` | `Source/Commands/UniversalActionRelay.cs:625-668` | **`AsyncRpc` 客机入口缺少 `IsLocalSpectator` 守卫致 60 秒假死**：观察者调用异步主机服务（如 `RimTalk` 智能生成）时 Host 按 `CanControl` 静默丢弃，客机调用方 `Task` 一直阻塞 60s 到 `AsyncRpcTimeoutMs` 才超时。 | 在 `AsyncExchange.Begin` 前判断 `if (CoopPresenceManager.IsLocalSpectator)` 并立即 `CompleteAsyncTcs(entry, tcs, entry.DefaultResult)`。 | ✅ 离线已实现及专项回归通过（dev-edge17-22） |
| **`EDGE-21`** | `P2` | `#593-U2` | `Source/Commands/GenericITabCompSync.cs:570-590,605-617,630-647,665-677,703-719` | **5 处 `ITab` 捕获辅助缺少发包失败回滚**：`EndForcedApparelCapture`、`EndStudyNotesCapture`、`EndTrainingFlagsCapture`、`EndCharacterGuiltCapture`、`EndCaravanHealthCapture` 仅回滚观察者，忽略普通客机 `EmitStateAction` 返回 `false`。 | 捕获 `bool sent = ColonyStateSync.EmitStateAction(...)`；`state.IsClient && !sent` 时复用既有回滚分支。 | ✅ 离线已实现及专项回归通过（dev-edge17-22） |
| **`EDGE-22`** | `P3` | `#593-U3`、`#589-R2` | `Source/Commands/UniversalGizmoInteractionObserver.cs:881-889`、`Source/Commands/GenericITabCompSync.cs:942,959,982`、`Source/Sync/WorldReferenceBatch.cs:34-51,91` | **两项低危打磨**：① `UniversalGizmoInteractionObserver` 与 `GenericITabCompSync`（`ZoneScribe`/`ModGlobalComponentScribe`/`WorldObject`）忽略 `EmitStateAction` 返回值并无条件置 `anyEmitted = true`；② `ComputeFactionRelationsSignature` 遗漏 `Faction.Name` 与 `Faction.color`（非 UI/任务触发的 NPC 派系改名/改色不同步）。 | ① 仅在 `EmitStateAction` 返回 `true` 时标记 `anyEmitted`；② 在 `ComputeFactionRelationsSignature` 混入 `f.Name` 与 `f.color`。 | ✅ 离线已实现及专项回归通过（dev-edge17-22） |

- **`EDGE-01～22` 与 `Task 2 / Task 3 / Task 4` 合拢编译回执（2026-12-22，全部写窗已释放）**：`Source/RimCoop.csproj` 及 `Tests/` 下全部 9 个测试工程（含 `UniversalChecks.csproj`）执行 `dotnet build -c Release -warnaserror --disable-build-servers` 已全部 **`0W / 0E`** 通过；工作区 `1.7\Assemblies\RimCoop.dll`（`2,814,976 B`）终版 SHA-256 为 `5145D24348C93DAEAB14F7EC3BBA86F52709A76B0E485CE6FB86C58ED8828646`，本轮零新增 Harmony 钩子、零第三方内容模组 DLL 硬引用。遵循开发与测试分离规范，本轮未执行测试、未部署、未启动游戏；全套 8 组离线套件运行（`python Tests/run_offline.py`）与隔离双端实机验收（`T3-01..03`、`T2-01..05`、`T4-08`、`ARCH-QA-01`、`EDGE-01..22`）已移交独立测试 Agent 会话统一执行。


---

<a id="architecture-followup-20261221"></a>
## ARCH-QA-01 · 通用层优化双端回归（2026-12-21，P1，待验收）

[主任务板](../task.md#architecture-followup-20261221) · [中继诊断说明](../mod-sdk.md#注册与排查)。可并入现有测试流程，须核实所测 DLL 包含本轮修改。

- [ ] **部署与隔离**　按 [AGENTS.md](../../AGENTS.md) 构建最新主程序集与测试桥，用 `rimdeploy` 核对计划、执行授权部署并校验文件集与 SHA-256。仅使用两端隔离配置，记录实测版本、模组档和哈希。
- [ ] **中继与权限**　双端执行 `RimCoop → Log status`，记录 `relayRegistered`、`relayMismatches`、`relayFailedAttempts` 并解释异常。核对观察者、发送被拒、其他前缀取消原方法时无误报或错误回显，恢复后有效操作只执行一次。
- [ ] **交互与视觉**　在角色移动和特效持续播放时拖动，松手只提交一次最终值。主机同期修改不能被旧值覆盖。核对灵能熵限制、机械体补充上限、观察者回滚及双点目标预览，检查重连后无残留交互。
- [ ] **证据与清理**　随机抽取 5 个节点同步截图，逐对视觉核验后立即清理。记录双端 VerseErrors、VerseWarnings、引擎及 Waylith WARN 重复次数、`launch.log` 增量与 RimCoop.Status、RimCoop.ModCompat 日志，确认无卡死、断链或刷屏。恢复两端原始配置并清理临时文件。

回填实测日期、版本与哈希、各场景结果、未覆盖项和证据位置。下方旧版检查点仅作历史记录。

### 2026-12-11 历史检查点

- **最近检查点**：`2026-12-11 19:22 +08:00`（已完成第六轮 200-Mod 整局战役与“星际飞船”通关结局实机闭环——静态 `.Patch(` 严格维持 **`160`** 零膨胀、`D:\rimmod\GiantCreatureFramework` 全程只读零改动、全 8 套离线单测 **`837 / 837` 全绿**，并在最新 DLL `21B4077F23C1AA3F934FC7C93728509C3E27A87DA0C96B3D5A89B2D74C3B4099` 捕获并零补丁根治异族容器原位刷新崩溃 **`PLAY-21`**（客机红错 `148 -> 0`）与全结局 `GameVictoryUtility.ShowCredits` / `ShipCountdown` / `CompHibernatable.Startup` 同步闭环：主客协同完成 **开局农田科研 -> 中期科技竣工与 GCF 机械巨蝎驻防 -> 8 组件星际飞船拼装 -> 客机点击“启动飞船”并完成反应堆预热 -> 客机右键指派 `Dusty` 进入低温休眠舱自动解锁“发射飞船” -> 客机点击“发射飞船”历经 7.2s 升空同步进入 `RimWorld.Screen_Credits` 通关结局（双端截图 `fullMad=0.00/255` 像素级一致）-> 客机跳过演职员表联动主机恢复游玩**，**整局 `Host=(0, []), Client=(0, [])` 零红错**）
- **当前编译与单测基线**：[1.7/Assemblies/RimStream.dll](../../1.7/Assemblies/RimStream.dll)（Release `-warnaserror` `0W / 0E`，SHA-256 `21B4077F23C1AA3F934FC7C93728509C3E27A87DA0C96B3D5A89B2D74C3B4099`，静态 `.Patch(` = `160`；`RimUiAutomation.BridgeTools.dll` SHA-256 `D947428A9C3EDE4B8AE72EFBDE68519F1DDD0D9DFD1D62458F1974D211CC8FCA`；全 8 套离线单测 **`837 / 837` 全绿**：`SyncChecks 226/226`、`UniversalChecks 57/57`、`CommandChecks 36/36`、`NetChecks 464/464`、`GameplayChecks 31/31`、`MirrorChecks 11/11`、`NativeChecks 6/6`、`UiBridgeToolsChecks 6/6`）
- **运行态清理确认**：`.verify` / `8095` 进程 `verify_procs_remaining == []`；`_Work\m4-live-verify\_round6_ending_shots` 临时截图 10/10 视觉核验后已 100% 删除（`shot_dir_exists=False`）；`.r6bak` 配置备份 `r6bak_remaining == []`；双端 `.verify` `ModsConfig.xml` 已完整复原。

---

## 一、已开发修复并实机闭环的新增缺陷（`FIX-C10`–`FIX-C17`）

| 编号 | 暴露来源 | 缺陷现象与根因 | 完整修改落点与单测方案 | 状态 |
| :---: | :--- | :--- | :--- | :---: |
| **`FIX-C10`** | `Q2` Item 33 Odyssey（#76 / #78） | **客机 `CompPilotConsole` 始终显示 `Not connected to grav engine`**（含 4 个叠加根因：`listerBuildings` 未随 `TryRefreshThingInPlace` 迁移阵营、`Building_GravEngine.affectedByFacilities` 仍缓存旧死组件、暂停态同 `TicksGame` 下 `CompGravshipFacility.lastGotEnginesTick` 未失效、主机 `Thing.SetFaction` 未主动触发 `NotifyThingRefreshed`） | 已在 `ThingScribeSerializer.cs`（`MigrateSpawnedThingFactionIfChanged` + `RebindCachedThingCompFields` + `RefreshMapGravshipFacilities`）、`ClientSyncApplier.cs`（`ApplyGridDeltaBatch`）与 `MirrorSyncPatches.cs`（`Thing_SetFaction_Postfix`）完整落地，并通过 `Tests/Sync/Program.cs` Check `73`（`73a..73e` 共 14 项断言，`SyncChecks 127/127`），锁定新产物 SHA-256 `911C2A8D531ABBAEAA6FACA5409703716D1B292A598F4A3D24539C295DB6C116` | ✅ 实机已验过（Slot B `Not connected` 消除） |
| **`FIX-C11`** | `Q2` Item 33 Odyssey（Slot B `911C2A8D...` 复测暴露） | **主机暂停态/非客机选中态下 `CompRefuelable` 燃料变更未推客机**：主机对 `ChemfuelTank` 执行 `DEV: Set fuel to max`（`CompRefuelable.Refuel`）后，主机 `PilotConsole` `Launch...` 已变为 `disabled=False`，但客机未选中油罐时收不到燃料增量，客机 `PilotConsole` 仍卡在 `disabled=True ('Not enough fuel')` | 已随 DLL `11E5E107...` 落地，Slot B 复测确认客机 `PilotConsole` `Launch...` 已变为 `disabled=False` 可点击 | ✅ 实机已验过（Slot B `11E5E107...`） |
| **`FIX-C12`** | `Q2` Item 33 Odyssey（Slot B `11E5E107...` 复测暴露） | **客机点击 Odyssey `PilotConsole` `Launch...` 后主机弹窗泄露 `Verse.Dialog_NodeTree`**：客机执行 `Launch...` gizmo 后，`assert_host_window_clean("Item33-LaunchGizmo")` 抓出 Host `WindowStack` 弹出 `Verse.Dialog_NodeTree`（`dialogCount=1, absorbInput=true, forcePause=true`），说明客机触发的 `CompPilotConsole` 起飞流程中 `Dialog_NodeTree` 确认/选点前置弹窗未被沙箱隔离或仍回发主机执行 | 已随 DLL `87358074...`（`UniversalIntentPatches.cs`）落地；Slot B 复测确认 `Dialog_BeginGravshipLaunch` 仅弹客机、Host `WindowStack` 全程干净（视觉抽检双端确认）且 `Begin` 启动成功，`Host=0 Client=0` | ✅ 实机已验过（Slot B `87358074...`） |
| **`FIX-C13`** | `Q3` `B2B_MILIRA`（Slot B `C0F17D10...` / `21B0FDCB...` 复测暴露） | **主机殖民者死亡生成尸体同步到客机时报 `Corpse_Human<id> spawned in bugged state.` 红错**：主机 `Pawn.Kill` 先发 `ThingDespawn(pawnId)` 再发 `ThingSpawnScribe(corpseId)`，而 `Corpse.innerContainer` 采用 `LookMode.Reference` 序列化，客机 `ApplyThingDespawn` 先将 `Pawn` 移出 `listerThings`（且不在 `WorldPawns`），导致紧随其后的 `Corpse` 反序列化找不到 `InnerPawn` 引用使 `Corpse.Bugged == true` | 已在 `ClientSyncApplier.cs`（`ApplyThingDespawn` 记录刚离图 `Pawn`）与 `ThingScribeSerializer.cs`（有界 256 项 `RecentlyDespawnedPawns` 交叉引用注入、客机现存 `Pawn` 原对象保活置死绑定、`TryRefreshThingInPlace` 原位刷新 `Corpse` 保活及未曾入图尸体的 `<rimStreamInnerPawn>` 深度嵌入回退）完整落地，并通过 `SyncChecks` Check `76`（`76a..76f`），锁定终版 SHA-256 `4CE97D47CBFAA7E67006D84652932DF813D35EDFE12BCA1DA950C43FF6F32BFA`；Slot B 复测用 `Actions\T: Kill` 击杀殖民者 `Jody`/`Torres` 实机验证尸体同步 `clientErrBefore=0 -> clientErrAfter=0`、`Host=0 Client=0` | ✅ 实机已验过（Slot B `4CE97D47...`） |
| **`FIX-C14`** | `Q3` `B2B_MILIRA`（Slot B `4CE97D47...` 实机暴露） | **主机 `Pawn` 阵营变更（`SetFaction` / `T: Recruit`）同步到客机后，`map.mapPawns` 未迁移阵营索引导致原版 `Mechs` 与模组 `Milian_Config` 主标签页均未在客机解锁**：含 3 个叠加根因：（1）`MirrorSyncPatches.Thing_SetFaction_Postfix` 此前跳过了 `__instance is Pawn`；（2）`ClientSyncApplier.ApplyThingRefresh` 未对现存 `Pawn` 原位更新阵营/动态组件/`MapPawns` 注册表；（3）原版 `MainButtonWorker_ToggleMechTab` 缓存 `lastDisabled = true` 达 180 ticks（3.0s，暂停态永不过期），故放行 2.5s（150 ticks）仍未重算 | 已在 `MirrorSyncPatches.cs`（放开 `Thing_SetFaction_Postfix` 对 `Pawn` 的刷新推送，并补挂 `Pawn_GuestTracker.SetGuestStatus` 与 `Pawn_RelationsTracker.AddDirectRelation`/`RemoveDirectRelation` 钩子）、`ClientSyncApplier.cs`（`ApplyThingRefresh` 分发 `Pawn`）与 `ThingScribeSerializer.cs`（`TryRefreshPawnAllegianceInPlace` 原位保留位姿插值、更新 `factionInt`/`kindDef`/`Name`、调用 `AddAndRemoveDynamicComponents`、同步 `guest`/`playerSettings`/`workSettings`/`relations`/`mechanitor`、`map.mapPawns.UpdateRegistryForPawn` 并调用 `InvalidateAllMainButtonCaches` 立即重置 `lastDisabledCheckTick = -10000000L`）完整落地，通过 `SyncChecks` Check `77`（`77a..77h`），锁定新产物 SHA-256 `EC4C19C04249428FCF254A996DCE7DF09B1A2D9A227A8925982E5A61D287BF34`；Slot B 复测确认招募 `Milian_Mechanoid_KnightI`（`id=10575`）后双端主标签页 15/15 完全一致（客机同步解锁 `Mechs` 与 `Milian_Config` 并双端视觉抽检确认），`Host=0 Client=0` | ✅ 实机已验过（Slot B `EC4C19C0...`） |
| **`FIX-C15`** | `Q3` `FIX-T10` `VehicleCaravan`（Slot B `3FEF9B05...` 实机暴露） | **`VehicleCaravan` 同步到客机并下达大世界寻路后客机报 `WorldPathPool leak: more paths than caravans. Force-recovering.` 红错，且 `cDest` 未更新至目标格**：客机在 `Dialog_FormCaravan` 勾选 `VVE_Bunsen` -> `Dialog_AssignSeats` (`Autofill` + `Confirm`) -> `DebugTryFormCaravanInstantly` 后，1s 内双端成功生成并同步 `VehicleCaravan`（`wos=111, caravans=1, cTile=24025`，Host 0 红错、0 弹窗泄露）；但客机执行 `Probe move first caravan`（`id=110 dest=50661`）后客机抛出 `WorldPathPool leak: more paths than caravans. Force-recovering.`（`Client=1`），且 `cDest` 停留在 `0` 而非 `50661` | 已在 `ThingScribeSerializer.TryRefreshWorldObjectsInPlace`（`ReleasePooledWorldPaths` 回收 `Caravan.pather` 与非核心 `WorldObject` 子寻路器如 `VehicleCaravan.vehiclePather` 持有的 `WorldPathPool` 路径并静默重绑 `WorldSelector`）、`ClientSyncApplier.cs`、`HostSyncPublisher.IsWorldObjectMoving`、`ModCompatRelayBridge.VanillaCaravanPather_RedirectVehicle_Prefix`、`ColonyStateSync.cs` 与 `RimStreamDebugActions.cs` 完整落地，通过 `SyncChecks` Check `78`（`78a..78c`）与 `CommandChecks` Test `32`（`677 / 677` 全绿），锁定终版 SHA-256 `D02C7F54C26C422E1DDB74350F2EC7BD602F7A2B8857D2884A025A2B261453CD`；Slot A（`cId=105, cTile=5214, cDest=71261`）与 Slot B（`cId=115, cTile=100935, cDest=45657`）双槽位实机复测均一次全绿通过，3.5s 多次刷新零 `WorldPathPool leak`，`Host=0 Client=0` | ✅ 实机已验过（Slot A + B `D02C7F54...`） |
| **`FIX-C16`** | `Q3` `FIX-T08` `MOD-06` Nivarian（Slot A / B `F90998A4...` 实机暴露） | **`Nivarian_Aero_Bomber` 装填殖民者入舱（`CompTransporter.innerContainer`）后触发 `ThingRefresh` 同步到客机时，客机狂刷 665~666 条 `NullReferenceException` 红错**：主栈为 `PostLoadIniter.DoAllPostLoadInits` -> `Pawn_IdeoTracker.ExposeData` / `Pawn_NeedsTracker.AddOrRemoveNeedsAsAppropriate` -> `Pawn_AgeTracker.RecalculateLifeStageIndex` -> `LifeStageWorker_HumanlikeAdult.Notify_LifeStageStarted(Pawn)`（叠加 HAR `AdultLifeStageStartedPostfix`）；根因为 `ThingScribeSerializer.TryRefreshThingInPlace` 执行 `ExposeData` + `Scribe.loader.FinalizeLoading()` 时处于 `Current.ProgramState == ProgramState.Playing`，且 `Pawn_AgeTracker.ExposeData(PostLoadInit)` 会重置 `cachedLifeStageIndex = -1`，若恢复 `Playing` 前未预热生命阶段索引，首次 `CurLifeStageIndex` 查询将传入 `previousLifeStage: null` 触发 HAR 生命周期回调 NRE | 已在 `Source/Sync/ThingScribeSerializer.cs`（`TryRefreshThingInPlace` 包裹 `ProgramState.MapInitializing` + `WarmUpDeserializedPawnLifeStages` 递归预热嵌套 `IThingHolder` 内 `Pawn` 的 `CurLifeStageIndex`）与 `Tests/Sync/Program.cs` Check `83`（`83a..83d`）完整落地，锁定终版 SHA-256 `2EF4C3B2A97CA6E9CD05A97EAAB5F4A786AFF0E52883CF0730FCEBF09FBC90C1`；Slot A（`AC20C453...`）与 Slot B（`2EF4C3B2...`）双槽位实机复测 `run_q3_nivarian_live.py` 客机报错均由 `665~666` 彻底清零至 `0`（`Host=0 Client=0`），3/3 全绿 | ✅ 实机已验过（Slot A + B `2EF4C3B2...`） |
| **`FIX-C17`** | 525-Mod 实机联机（客机放置研究台崩溃 + 日志排障） | **525-Mod 客机放置研究台后 UI 消失并刷爆 `OnGUI`/`UIRootUpdate` NRE；另 `OberoniaAurea`/`PLAMilira` 单例构造报错引发主机 6,329+ NRE 与客机 `LoadedObjectDirectory` 重复键**：① `UniversalIntentPatches` 对 `Designator_Build` 以 `Priority.First` 返回 `false` 后，`NanameFloors` 的 Postfix 使用未初始化 `__state=null` 覆盖 `Designator_Build.entDef`；② `TryRefreshExposableInPlace` 反序列化已存在单例子对象（`OAInteractHandler`、`SpecialGlobalEventManager`、`PLAMilira_*`）时重调构造抛 `Instance is not null`；③ `IsDirtyScanCandidate` 未排除 `Pawn` 且 `TickManager.DoSingleTick` 未高优锁定 | 已在 `UniversalIntentPatches.cs`（`DesignatorStateSnapshot` + `Priority.Last` Postfix 恢复字段）、`ThingScribeSerializer.cs` + `TolerantMirrorScribePatches.cs`（`IsInPlaceExposableRefreshActive` + `TryResolveLiveSingletonExposable` + `ScribeExtractor_CreateInstance_Prefix`）、`UniversalConfigDialogRelay.cs`（`IsMirrorWorldReady` 门控）、`HostSyncPublisher.cs`（排除 `Pawn`）与 `MirrorClientPatches.cs`（`TickManager` `Priority.First`）落地；新增 `CommandChecks` `FixC17` 与 `SyncChecks` `81d`/`85a..f` 通过（`786/786`），锁定 SHA-256 `8B7252F2...`；525-Mod 双端实机放置双 `SimpleResearchBench`（`bench1/2=True`、`OnGUI/OberoniaAurea/SaveableFromNode=0`、`hostGppDelta=0`、`clientGppDelta=0`）并完成双端截图抽检清理 | ✅ 实机已验过（525-Mod Slot A `8B7252F2...`） |

---

## 二、全部实机补跑与新增架构实机验收项（`FIX-T01`–`FIX-T11`）

| 编号 | 归属批次 / 用例 | 验收槽位 | 终审实机结果与回执 | 修复与验收通过标准 | 状态 |
| :---: | :--- | :--- | :--- | :--- | :---: |
| **`FIX-T01`** | `Q5` `UL-15`（`Dub's Paint Shop`） | Slot A | 已于 Slot A 终版 DLL `4CE97D47...` 实跑 `run_q5_round3_live.py --case ul15`：**`passed=true, Host=0 Client=0, hostClean=true, bobRossOpened=true, paintSynced=true`**；GodMode 建造木墙 + 木床（`CompColorable` 夹具）后客机在 `Dialog_BobRoss` 选青色（`R:94 G:182 B:196`）并经 `Designator_PaintFixtures` 染色，视觉确认 `Dialog_BobRoss` 仅弹客机且木床呈现青色染色（Host 0 弹窗泄露、0 红错，截图已抽检清理） | 验证 `run_q5_round3_live.py` 中夹具，客机在 `Dialog_BobRoss` 选自定义 RGB 并用 `Paint Tool` 涂色，`Host=0 Client=0` 且 `hostClean=true` | ✅ 已完成 (Slot A, `4CE97D47...`, 0 红错) |
| **`FIX-T02`** | `Q5` `UL-16`（`Faction Customizer` + `CeleTech` `ARCH-U20a/b` v2） | Slot A | 已于 Slot A 终版 DLL `4CE97D47...` 复跑 `run_q5_round3_live.py --case ul16` 并完成双端视觉抽检与清理（`REMAINING_Q5: 0`）：**`passed=true, Host=0 Client=0, hostClean=true, factionNoopOk=true, doubleClickKeptOpen=true, celetechBuyClicked=true`**；① `Faction Customizer`：经 `rimui/open_bound_window` 成功绑定 NPC 派系 `OutlanderCivil` 打开 `Dialog_ModifyFaction(Faction)`，空关 0 变更与 `Accept` 均 0 错；② `CeleTech`：4x3 仓库投放 `6000 Silver` 后 `Window_TradeInfo -> Window_PointsShop` 连续 `+` 不关窗，切换 `Window_TradeShuttle` 激活并连点 2 次 `Call Early (2500 Silver)`，Host 0 弹窗泄露、0 红错 | 实测 `Faction Customizer` 空关 0 变更 + NPC 派系改名/改色/首领改名/双向好感关系同步及大地图 `Settlement.cachedMat` 据点染色刷新（`Scope=5` v2）；注入积分与白银后实测 `CeleTech` 不关窗连买 2 次，`Host=0 Client=0` | ✅ 已完成 (Slot A, `4CE97D47...`, 0 红错，`celetechBuyClicked=true`) |
| **`FIX-T03`** | `Q5` `UL-17`（`RimTalk` 实 Key 真 LLM 端到端） | Slot A | 已于 Slot A 最新合拢 DLL `4CE97D47...` + 新版 `RimUiAutomation.BridgeTools.dll`（`2ae934b0f74e`）实机全项闭环并完成双端视觉抽检与清理（`HOST_CFG_LEFT=False, CLIENT_CFG_LEFT=False, REMAINING_Q5=0`）：① **真实 LLM 自动闲聊同步**：Host 经环境变量瞬态注入生成中文对话，100% 无 Key 客机（`clientKeyless=true, clientLlmCallLogs=[]`）自动收到并在左上角 RimTalk Overlay 与角色头顶渲染同步中文气泡；② **`CustomDialogueWindow`**：仅弹客机、`hostCleanDuringChat=true`、`sendClicked=true`；③ **`PersonaEditorWindow(Pawn)`**：经 `rimui/open_bound_window` 成功打开 -> `Smart Gen` -> `Save`（`personaSaved=true, personaNoRollback=true` 15 帧 0 回滚）；全程 **`Host=0 Client=0`（0 红错）** | 仅向隔离 `.verify\host-runtime\Config\` 瞬态注入可用云端 Key（客机 100% 无 Key、`finally` 清理）；验真 LLM 自动闲聊同步、客机自定义对话触发 Host 回复、`SmartGen` + `Save` 15 帧无回滚 | ✅ 已完成 (Slot A, `4CE97D47...`, 全项闭环 0 红错) |
| **`FIX-T04`** | `Q4` `ARCH_U14_NicePlantsMenu` | Slot A | 已于 Slot A 终版 DLL `4CE97D47...` + 新版 `RimUiAutomation.BridgeTools.dll`（`2ae934b0f74e`）复跑 15 模组 Q4 全套并完成双端视觉抽检与清理（`REMAINING_Q4: 0`）：**5/6 PASS** 且 **`Host=0 Client=0`（0 红错）**，`ARCH_U18a_ReplaceStuff`、`ARCH_U18b_Blueprints`、`ARCH_U16_NiceBillTab`、`ARCH_U16_NiceInventoryTab`、`ARCH_U17_MainTabs` 全过 | `Q4` 15 模组在终版 DLL 下 0 红错与 5/6 核心用例回归 | ✅ 终版 0 红错验过 (Slot A, `4CE97D47...`, 5/6 PASS) |
| **`FIX-T05`** | `Q2` 全 5 DLC 零跳过复测（`Item 29–33`） | Slot B | 已于 Slot B 最新 DLL `87358074...` 实机跑通 `run_items29_to_33_dlc_live.py --slot b`：**`Item 29`（Royalty 灵能）、`Item 30`（Ideology 仪式）、`Item 31`（Biotech 燃料滑块+机械师）、`Item 32`（Anomaly 异象仪式）、`Item 33`（Odyssey 飞船发射 `Dialog_BeginGravshipLaunch`）5/5 零跳过全绿**，`flickerCount=0`、`hostWindowClean=true`、`Host=0 Client=0`；`FIX-C02/C03/C04/C08/C10/C11/C12` 全部闭环验过，双端截图已抽检清理 | 开发修复 `FIX-C12` 后在 Slot B 重跑 `run_items29_to_33_dlc_live.py --slot b`，完成 `Item 29..33` **5/5 `skippedReason=null` 且 `Host=0 Client=0`** | ✅ 已完成 (Slot B, 5/5 零跳过全绿) |
| **`FIX-T06`** | `Q3` `MOD-02` VPE + `MOD-03` 炮塔补验 | Slot B | 已于 Slot B（`911C2A8D...`）修复 `run_q3_batch2_benchmark_live.py` `MOD02_VPE_Psycasts` 从 `grantLog` 解析被授能殖民者后复测 **6/6 PASS**（回执 `q3_batch2_b2a_slotb_receipt.json`）：`MOD02_VPE_Psycasts`（`psyTabFound=true, hostWindowClean=true, flickerCount=0`）、`MOD03_Vehicle_Framework`（`VVE_Bunsen` 油量滑块 0 闪回、登车、斜驾 0 回滚、`Dialog_LoadCargo` 仅弹客机）、`Host=0 Client=0` 红错，截图已抽检清理 | 跑通更新后的 `--batch b2a`：确认 `ITab_Pawn_Psycasts`（`ARCH-U7`）15 帧无回滚、VPE `Command_Ability` + `Targeter`（`UL-09`）、`MOD-03` 载具炮塔与 3x 下车后 `FloatMenu`，`Host=0 Client=0` | ✅ 已完成 (Slot B, 6/6 PASS) |
| **`FIX-T07`** | `Q3` `MOD-05` Milira 专属机制 | Slot B | 已于 Slot B 最新 DLL `EC4C19C0...` 实机跑通 `--batch b2b_milira --slot b`：**6/6 全绿**（回执 `q3_batch2_b2b_milira_slotb_receipt.json`）：`MOD_Baseline`、`MOD_MainTab`、`MOD_Bench_ITab`（`Milira_DropBeacon`）、`MOD_Architect_Sync`、`MOD05_Milira_Specific`（招募 `Milian_Mechanoid_KnightI` `id=10575` 后客机同步解锁 `Mechs` + `Milian_Config` 15/15 主标签页、`milianConfigHostClean=true`、`milianConfigFlicker=0`、`FIX-C13` 尸体同步 `clientErrBefore=0 -> clientErrAfter=0`）、`MOD_3x_FloatMenu` 全过；**`Host=0 Client=0`**，双端截图已视觉抽检确认并清空 | 开发修复 `FIX-C14` 后重跑 `--batch b2b_milira --slot b`：确认客机解锁 `Milian_Config`、`MainTabWindow_MilianConfig`（`UL-12` 15 帧 0 闪回）、`Dialog_MilianHairStyleConfig`（`ARCH-U8`）及技能施放，`Host=0 Client=0` | ✅ 已完成 (Slot B, `EC4C19C0...`, 6/6 PASS) |
| **`FIX-T08`** | `Q3` `MOD-06` Nivarian 专属交互与双步选点 | Slot A / B | 已于 Slot A（`AC20C453...`）与 **Slot B（终版 DLL `2EF4C3B2...`，回执 `q3_nivarian_slotb_receipt.json`）** 双槽位实机跑通 `run_q3_nivarian_live.py` 并完成 5 组 10 张双端视觉抽检与清理（`DELETED: 10, REMAINING_TMP: []`）：**3/3 全绿且 `Host=0 Client=0`（0 红错）**；Slot B 实测：① **`MOD06_CommandActionGated`**：`pawnId=44983`，`星辰飞踢` + `绳索牵引` `flickerCount=0, hostClean=true, passed=true`；② **`MOD06_Bomber_TwoPoint_UL09_UL10`**：`Nivarian_Aero_Bomber`（`bomberId=44986`）装填飞行员 `Fugly` 后双端解锁全部 Gizmo，`fuelSliderOk=true, cancelOk=true, step1Ok=true (160,106), step2Ok=true (166,110), cooldownSynced=true, worldTargeterTested=true, hostStayedOnMap=true, passed=true`，双端视觉确认弹坑与地毯式轰炸消息同步且客机 `WorldTargeter` 切大地图时主机留守殖民地；③ **`MOD06_SpaceElevator_ModComponents_UL14`**：`elevatorId=44990` 独立空地生成，`搭乘电梯上行 (前往小行星母港)` + `母舰检修进度` `gameCompDockedSynced=true, hostClean=true, passed=true` | 修复 `FIX-C16` 并重跑 `run_q3_nivarian_live.py`，验证 `Nivarian_Aero_Bomber` 装填飞行员 + `Launch` `WorldTargeter`（`UL-10`）+ `CompBomberAirStrike` 双步 `Targeter` + ESC 取消（`UL-09`）+ `SpaceElevator`，`Host=0 Client=0` | ✅ 已完成 (Slot A + B, `2EF4C3B2...`, 3/3 全绿 0 红错) |
| **`FIX-T09`** | `Q6` `ARCH-P0` `KeepComps` + `ARCH-P1` `ClientVisualTicker` | Slot A | 已于 Slot A 最新合拢 DLL `05EE588C...` 实机跑通 `run_q6_arch_net_live.py` 并完成 5 组 10 张双端截图视觉抽检与清理（`REMAINING_Q6: 0`）：**`passed=true, Host=0 Client=0`**；① `ARCH-P0 KeepComps`：15 模组 3x 运行态下 `WoodFiredGenerator` + `ElectricStove` + `VanometricPowerCell` 15 帧高频刷新采样 `genFlickerCount=0, stoveFlickerCount=0, rollbackCount=0, errorDelta=0`（视觉确认双端建筑、燃料条与能量核心状态稳定零闪断）；② `ARCH-P1 ClientVisualTicker`：建造木门（`doorBuilt=true, cell=(138,111)`）并征召殖民者穿行，视觉确认双端门扇渲染与路径同步自然无撕裂，`Host=0 Client=0` | 1x/3x 运行态下：（1）客机持续选中联网耗电/耗油工作台接受高频 `ThingRefresh`，断言 `AllComps` 组件实例原位保活零重建、`PowerNet` 零重复入网红错、UI 15 帧采样 `flickerCount=0`；（2）小人穿行 `Building_Door` 时客机门扇 `ticksSinceOpen` 连续平滑滑动开合而非瞬移跳变，水面/植物风摆 `GameSeconds` 与本地 `Mote`/`Fleck` 正常推进老化，`Host=0 Client=0` | ✅ 已完成 (Slot A, `05EE588C...`, 0 红错) |
| **`FIX-T10`** | `Q3` `MOD-03` `VehicleCaravan` 大世界车队全链路 | Slot A / B | 已于 Slot A（回执 `q3_vcaravan_receipt.json`：`cId=105, cTile=5214, cDest=71261`）与 **Slot B（回执 `q3_vcaravan_slotb_receipt.json`：`vehicleId=45911, wos=116, caravans=1, vCaravans=1, cId=115, cTile=100935, cDest=45657, moving=True`）** 双槽位在 DLL `D02C7F54...` 实机跑通 `run_q3_vehicle_caravan_live.py` 并完成各 5 组 10 张双端视觉抽检与清理：**`passed=true, Host=0 Client=0`**；客机 `Dialog_FormCaravan` -> 勾选 `VVE_Bunsen` -> `Dialog_AssignSeats`（`Autofill` + `Confirm`）-> `DebugTryFormCaravanInstantly`，Host 全程 0 弹窗泄露（`hostCleanDialog=true, hostCleanEnd=true`），1s 内双端完全一致同步 `VehicleCaravan`，且 3.5s 多次 `WorldObjects` 刷新零 `WorldPathPool leak`，`FIX-C15` 双槽位彻底闭环 | 在 `Vehicle Framework` + `VVE` 下：客机切大地图点殖民地打开 `Dialog_FormVehicleCaravan`（断言 Host `WindowStack` 零弹窗泄露）-> 选定载具与乘员出发 -> 验证大世界生成 `VehicleCaravan` 且客机右键下达跨格寻路移动后双端路线与到达状态一致，`Host=0 Client=0` | ✅ 已完成 (Slot A + B, `D02C7F54...`, 0 红错) |
| **`FIX-T11`** | `Q6` `NET-P2` 链式 LZ4 字典压缩与断线重连代际重置 | Slot A / B | 已于 Slot A 最新合拢 DLL `05EE588C...` 实机跑通 `run_q6_arch_net_live.py` 并完成 5 组 10 张双端截图视觉抽检与清理（`REMAINING_Q6: 0`）：**`passed=true, Host=0 Client=0`**；15 模组 3x 持续 30s 同步期间 `cPoses` 单调稳定推进（`365 -> 475 -> 585 -> 610`），随后执行同进程 `Actions\Disconnect`（`disconnectedCleanly=true, role=Off`）-> `Actions\Reconnect client`（`Approve gen2` `peer 2`, `15,494,133 B`, `tick=17072`）9.8s 完成 `gen2` 镜像就绪（`gen2Ready=true, cPoses=57`），重连后立即验证 Draft（`True`）+ 移动 `(171,116)->(174,116)`（`ok=True`）+ `Work` 主面板零泄露（`postReconnectWorkTabHostClean=true`）+ `Probe toggle hauling work`（`pawnId=911 prev=3 req=0`）全绿，双端视觉确认世界渲染完整且 `Work` 面板仅弹客机 | 在 15+ 模组殖民地 3x 运行态持续同步 30s 后执行客机断线重连（gen 1 -> gen 2，不重启客户端进程），断言新代际链式 LZ4 字典干净重置、0 帧解码异常，且重连入图后立即执行选人走位 + 点 Gizmo + 主面板改优先级全部生效，`Host=0 Client=0` | ✅ 已完成 (Slot A, `05EE588C...`, 0 红错) |

---

## 三、已排查并解除的模组与外部环境阻塞项（`BLK-01`–`BLK-02`）

| 编号 | 目标模组 | 归因类别 | 已查明根因 | 解除阻塞 / 终审状态 |
| :---: | :--- | :--- | :--- | :--- |
| **`BLK-01`** | `MOD-04` `GiantCreatureFramework`（`sanguo.giantcreatureframework`） | ✅ 启动阻塞已解除（Slot B 4/4 PASS） | Slot B 最新 DLL `911C2A8D...` 单开 `--batch b2b_gcf`（10 Mod）：**13.0s 正常进入 Playing**、12.2s 完成镜像同步（`cPoses=170`），`MOD_Baseline`/`MOD_MainTab`/`MOD_Bench_ITab`/`MOD_Architect_Sync` **4/4 全绿**，`Host=0 Client=0` 红错，5 节点截图已抽检清理 | 阻塞已彻底解除并完成实机回归 |
| **`BLK-02`** | `MOD-01` `Medieval Overhaul` + `[SYR] Processor Framework` | ✅ 阻塞已解除并实机验通（Slot A, `EC4C19C0...`, `Client=0` 红错） | 已通过本机 Steamworks 命令行确认旧版 `3210544395` 已退订并将残留目录移出备份至 `_Work\backup_3210544395`，同时调用 `SteamUGC.SubscribeItem(3818640415)` 订阅 1.7 Legacy 版（`state=0x5`）；随后在 Slot A 最新 DLL `EC4C19C0...` 成功启动 12 模组并跑通 `run_q3_batch1_medieval_live.py`（Host 28.8s Playing、Mirror READY 23.1s `cPoses=387`）：**4/5 PASS**，`Client=0` 红错，5 组 10 张双端截图已视觉抽检并清空 | 阻塞已彻底解除并完成实机回归 |

---

## 四、前序补跑已合入代码并实机闭环的缺陷留档（`FIX-C01`–`FIX-C09`）

| 编号 | 暴露来源 | 缺陷现象与根因 | 修改文件与单测 | 实机验证状态 |
| :---: | :--- | :--- | :--- | :--- |
| **`FIX-C01`** | `UL-02`（#47） | `Storage` `ThingFilter` 改动同步 `ZoneManager` 时报 `overwriting slot group square` 红错 | `ThingScribeSerializer.TryRefreshZoneManagerInPlace` + `ClientSyncApplier.cs`；`SyncChecks` Check `67` | ✅ 已于 Slot A 实机复测全绿（`ul_remaining_receipt.json` `Host=0 Client=0`） |
| **`FIX-C02`** | `Q2` Item 29（#49） | 客机 `Pawn_AbilityTracker.ExposeData` 后 `allAbilitiesCachedDirty` 未清脏，新得灵能/技能不可见 | `ClientSyncApplier.cs` 补 `Notify_TemporaryAbilitiesChanged()`；`SyncChecks` Check `68` | ✅ 已随 Slot B `FIX-T05`（`Item 29..33` 5/5 零跳过全绿，`Host=0 Client=0`）实机闭环 |
| **`FIX-C03`** | `Q2` Item 32/33（#51） | `ResearchManager` 完成科研与 `Building_GravEngine.Inspect` 缺 Host 脏标导致解锁仪式不可见 | `MirrorSyncPatches.cs` 补挂 6 项 Host Postfix；`SyncChecks` Check `69` + `UniversalChecks` | ✅ 已随 Slot B `FIX-T05`（`Item 29..33` 5/5 零跳过全绿，`Host=0 Client=0`）实机闭环 |
| **`FIX-C04`** | `Q2` Item 30（#55） | `RitualAndLaunchSync.ApplyBeginRitualOnHost` 缺殖民地动物且受 `Setup` 自动预占影响 | `RitualAndLaunchSync.cs` + `UniversalChecks` `Item30_RitualRoleAssignments_AnimalAndPreassignOverride` | ✅ 已随 Slot B `FIX-T05`（`Item 29..33` 5/5 零跳过全绿，`Host=0 Client=0`）实机闭环 |
| **`FIX-C05`** | `Q4` `ARCH-U18b`（#57） | `Blueprints.Designator_CreateBlueprint` 客机开本地命名窗后误回落发送 Host 同名弹窗 | `UniversalIntentPatches.ShouldTreatEmptyBlueprintSandboxAsHandled`；`CommandChecks` | ✅ 已于 Slot A 实机复测通过（`q4_universal_receipt.json` `hostCleanOnCreate=true, expandedOnHost=true`） |
| **`FIX-C06`** | `Q2` Item 33（#62） | 地基地形（`Substructure`）缺 `SetFoundation`/`RemoveFoundation` 同步且 `CompFacility` 残链致 `engine==null` | `SyncWireCodec.GridDeltaKind.Foundation=5` + `MirrorSyncPatches` + `ClientSyncApplier` + `ThingScribeSerializer.CleanupOldCompFacilityBeforeRefresh`；`SyncChecks` `09`/`70` | ✅ 已叠加 `FIX-C10`/`C11`/`C12` 于 Slot B `FIX-T05` 实机全绿闭环 |
| **`FIX-C07`** | `Q3` `MOD-03`（#63） | `Vehicles.VehicleRoleHandler` 未入交叉引用表导致 `handlerClaimants` `Null key` 红错 | `ThingScribeSerializer.SeedHolderTree` 通用递归 `IThingHolder`/`ILoadReferenceable`；`SyncChecks` Check `71` | ✅ 已于 Slot B `FIX-T06`（6/6 PASS）与 `FIX-T10`（`VehicleCaravan` 0 红错）实机闭环 |
| **`FIX-C08`** | `Q2` Item 31（#68） | `saveCompressible` 碎石本地 ID 碰撞宿主新生成 `Pawn` 引发 `InvalidCastException` | `ThingScribeSerializer.TrySeed` 对 `saveCompressible` 跳过 `byThingId` 回退键；`SyncChecks` Check `72` | ✅ 已于 Slot B `FIX-T05`（`Item 29..33` 5/5 零跳过全绿）实机闭环 |
| **`FIX-C09`** | `Q3` `MOD-06`（#72） | `NivarianRace` 解包 `RimUnity` 注入包外路径致 `PackageContentStamp` 抛 `InvalidDataException` | `PackageContentStamp.cs` 忽略包外外部路径并保持主客一致；`NetChecks` 46/46 | ✅ 已随 Slot A + Slot B `FIX-T08`（`q3_nivarian_slotb_receipt.json` 3/3 全绿 `Host=0 Client=0`）彻底闭环 |

---

## 五、终审文档与仓库收尾待办（`DOC-01`–`REPO-01`）

- **`DOC-01`（文档闭环同步）**：✅ 已完成——`FIX-C01..C16`、`FIX-T01..T11` 与 `BLK-01..02` 双槽位实机回执均已收齐，已同步更新 [universal-layer-qa.md](universal-layer-qa.md)、[round3-allocation.md](round3-allocation.md)、[task.md](../task.md) 与本清单。
- **`REPO-01`（环境与仓库清理）**：Slot B `RimWorldWin64 == 0`、0 残留截图（`REMAINING_TMP: []`）、0 残留隔离 API 配置、双端 `ModsConfig.xml` 已复原。

---

## 六、525-Mod 双端实玩新暴露问题登记（持续收集）

| 编号 | 暴露来源 | 问题现象与初步定位线索 | 状态 |
| :---: | :--- | :--- | :---: |
| **`PLAY-01`** | 525-Mod 双端实玩（`T-PLAY-A` · `P0`） | **客机大部分 Gizmo 不可用（含复制、升级、取消等）**：已完成通用引擎级修复（`dev-play-a`）：① [UniversalIntentPatches.cs](../../Source/Commands/UniversalIntentPatches.cs) `IsDirectLocalClientCommand` 新增 `IsBuildCopyCommand`（零语言依赖识别 `BuildCopyCommandUtility.BuildCopyCommand`/`BuildCommand` 闭包的 `Command_Action`），让复制类选工具 Gizmo 留在客机本地选择光标，后续放置走 `DesignatorInvoke`；② [UniversalIntentProtocol.cs](../../Source/Commands/UniversalIntentProtocol.cs) + [UniversalIntentPatches.cs](../../Source/Commands/UniversalIntentPatches.cs) + [NativeUniversalExecutors.cs](../../Source/Commands/NativeUniversalExecutors.cs) 为 `GizmoInvokePayload` 扩展向后兼容 `SelectedZoneId` 字段，补齐选中 `Zone`（种植区/存储区等）左右键及带目标 Gizmo 的客机拦截与主机执行（含 `MapSubstateKind.Zones` 脏标推送）；③ [NativeUniversalExecutors.cs](../../Source/Commands/NativeUniversalExecutors.cs) `EnumerateThingGizmos` 完整对齐 `GizmoGridDrawer.DrawGizmoGridFor`，除 `thing.GetGizmos()` 外补齐 `Find.ReverseDesignatorDatabase.AllDesignators` 反向指派 Gizmo（取消/拆除/卸载/认领/狩猎/收割/砍伐及 Mod 升级/搬运等），`MatchCommand` 升级为三层无歧义匹配（精确匹配 -> 动态计数/冷却/百分比归一化匹配 -> 唯一自定义 `Command` 子类同 Order 回退），并取消 `ExecuteGizmo` 对 `Pawn` 刷新回推的跳过限制；离线单测 `CommandChecks` `36/36` 全绿 | ✅ 代码与单测已合入（待双端实机复测） |
| **`PLAY-02`** | 525-Mod 双端实玩（`T-PLAY-D` · `P1`） | **异象（Anomaly）类消息提示穿透到主机**：已完成通用引擎级修复（`dev-play-d`）：① [RemotePromptBridge.cs](../../Source/Commands/RemotePromptBridge.cs) 移除 `ImmediateWindow` 旁路并新增 `ApplyHostIsolationPatches`（拦截 Host 侧 `CameraJumper.TryJump`/`TryJumpAndSelect`/`TryHideWorld`）与 `TryRouteHostMessageToPromptPeer` 单播回推；② [ColonyStateSync.cs](../../Source/Commands/ColonyStateSync.cs) `ChoiceLetterOption` 与 [WorldEventSync.cs](../../Source/Sync/WorldEventSync.cs) `DialogOptionInvoke` 在 Host 执行时统一包裹 `EnterHostCapture`/`FinishCaptureScope`，彻底阻断异象信件/图鉴/弹窗与镜头跳变穿透主机；③ [MirrorSyncPatches.cs](../../Source/Sync/MirrorSyncPatches.cs) 为 `Messages.Message(Message, bool)` 增补 Prefix（Host 捕获期静默阻断并单播给发起客机，且 Postfix 跳过广播）；离线单测 `UniversalChecks` #45 绿灯 | ✅ 代码与单测已合入（待双端实机复测） |
| **`PLAY-03`** | 525-Mod 双端实玩（`T-PLAY-C` · `P1`） | **Yayo 动画角色抽搐（正常应为平滑左右摇摆）、其他渲染可能存在同类问题，且客机 FPS 明显偏低**：已完成通用引擎级修复（`dev-play-c`）：① **动画平滑**（[ClientAnimationDriver.cs](../../Source/Sync/ClientAnimationDriver.cs) + [MirrorClientPatches.cs](../../Source/Core/MirrorClientPatches.cs)）：`NormalizeMovingPawnPatherForAnimation` 每帧将移动中 `Pawn` 归一化 `nextCellCostTotal <= 1.01f` 等比例还原为原生每格移速 Tick（保留 `MovedPercent` 零跳变）并在非暂停态同步刷新 `Pawn_PathFollower.lastMovedTick`，消除动画 Mod 误判停步/极速引发的抽搐；② **FPS 卡顿消除**（[ThingScribeSerializer.cs](../../Source/Sync/ThingScribeSerializer.cs) + [ClientVisualTicker.cs](../../Source/Sync/ClientVisualTicker.cs)）：`SeedLiveCrossReferenceDirectory` 升级为 `LoadingVars` 零需求 O(1) 快速退出 + 按 `(Game, Map)` 缓存活体引用快照并按 `LoadIDsWantedBank` 仅注入 O(K) 目标 ID（`250ms` 冷却防历史缺引重扫 + 增量注册 `RegisterLiveCrossRefObject`），同时 `ClientVisualTicker.StepMapVisuals` 改经 `ListerThings.listsByDef` 仅枚举 `realTime == false` 的 `Mote` 桶（每帧单次收集，彻底消除 30k+ 物体 `AllThings` 每帧最多 6 次线性扫描）；离线单测 `SyncChecks` Check `86a..86f`、`87a..87b` 绿灯（`225/225`） | ✅ 代码与单测已合入（待双端实机复测） |
| **`PLAY-04`** | 525-Mod 双端实玩（`T-PLAY-A` · `P0`） | **切换物品禁用状态后红叉 `X` 图标不消失**：已完成通用引擎级修复（`dev-play-a`）：[ThingScribeSerializer.cs](../../Source/Sync/ThingScribeSerializer.cs) `InvokeCompUpdateOverlaysIfPresent` 升级为同时扫描并缓存 `ThingComp` 继承链上的无参 `UpdateOverlays()` 与 `UpdateOverlayHandle()`（覆盖原版 `CompForbiddable.UpdateOverlayHandle()` 及同类 Mod 组件），在 `KeepComps` 原位刷新后即时调用以清理/重建 `map.overlayDrawer` 红叉句柄；离线单测 `SyncChecks` Check `85`（`85a..85e`）`209/209` 全绿 | ✅ 代码与单测已合入（待双端实机复测） |
| **`PLAY-05`** | 525-Mod 双端实玩（`T-PLAY-B` · `P0`） | **征召右键无绿色目标指示、寻路白线错误、工作黄色进度条缺失（同类客机可视化反馈缺失）**：已完成通用引擎级修复（`dev-play-b`）：① **征召绿标**：[MirrorSyncPatches.cs](../../Source/Sync/MirrorSyncPatches.cs) 拦截 `MoteMaker.MakeStaticMote(Vector3, Map, ThingDef, float, bool, float)` 对所有 `Mote_Feedback*` 无视 Host 镜头视野广播 `VisualEventKind.FeedbackMote`，客机以 `makeOffscreen: true` 渲染；② **寻路白线**：[HostSyncPublisher.cs](../../Source/Sync/HostSyncPublisher.cs) `TrackAndEmitPawnPathDest` 仅在目标格/移动状态/`PathEndMode` 变化时推送 `VisualEventKind.PawnPathDest`，[ClientSyncApplier.cs](../../Source/Sync/ClientSyncApplier.cs) 用 `map.pathFinder.FindPathNow` 生成真实 `curPath` 并在 `ApplyPawnPoseBatch` 随位移逐节点 `ConsumeNextNode()`、停步回收；③ **工作黄色进度条**：[HostSyncPublisher.cs](../../Source/Sync/HostSyncPublisher.cs) `PollWorkProgressBars` 以 `~5Hz` + `2%` 量化差分扫描 `ThingsOfDef(Mote_ProgressBar)` 推送 `VisualEventKind.WorkProgress`（消失发 `Scale=-1f` 清除），[ClientVisualTicker.cs](../../Source/Sync/ClientVisualTicker.cs) 原位维护 `MoteProgressBar`；离线单测 `UniversalChecks` #47 绿灯 | ✅ 代码与单测已合入（待双端实机复测） |
| **`PLAY-06`** | 525-Mod 双端实玩（`T-PLAY-D` · `P1`） | **原版类型 UI 主客机都有，非原版 UI 仅主机有，客机基本无法操作也看不到**：已完成通用引擎级修复（`dev-play-d`）：① [MirrorClientPatches.cs](../../Source/Core/MirrorClientPatches.cs) 将 `GameComponentUpdate`/`MapComponentUpdate`/`WorldComponentUpdate` 的一刀切拦截升级为就绪 Mirror Client 下的选择性非原版 Mod 组件执行器（`ThingScribeSerializer.IsNonCoreModType` 过滤、连续 3 次异常熔断与重载重置、`IsRunningMirrorModComponentUpdate` 主线程守卫）；② [UniversalWindowSideEffectRelay.cs](../../Source/Commands/UniversalWindowSideEffectRelay.cs) 在 `IsRunningMirrorModComponentUpdate` 期间本地静默抑制意外的 `IncidentWorker.TryExecute`/`DropPodUtility.DropThingsNear`/`GenSpawn.Spawn`/`TradeUtility.LaunchThingsOfType` 世界副作用且不重复转发 Host；离线单测 `UniversalChecks` #44 绿灯（非原版 Gizmo 交互协同由 `PLAY-01` 收口） | ✅ 代码与单测已合入（待双端实机复测） |
| **`PLAY-07`** | 525-Mod 伴随第三方发现 | 客机点击右上角“需要研究项目”提示时，`Alert_NeedResearchProject.OnClick` 将 `TowersBetterResearchTabs.MainTabWindow_Research` 强转为原版 `RimWorld.MainTabWindow_Research` 抛 `InvalidCastException`（第三方 Mod 自身兼容冲突）；已通过 Steamworks 退订并移出备份 `Better Research Tabs`（`3236847079` -> `_Work\backup_3236847079`），改订并安装官方支持 1.7 的 `Yet Another Research Tree (YART)`（`3745434121`，`seohyeon.yart`），同步更新桌面 `.rml` 排序清单 | ✅ 已替换第三方 Mod（`seohyeon.yart`） |
| **`PLAY-08`** | 525-Mod 双端实玩（`T-PLAY-B` · `P0`） | **子弹/投射物在客机完全不可见**：已完成通用引擎级修复（`dev-play-b`）：[SyncWireCodec.cs](../../Source/Sync/SyncWireCodec.cs) 新增 `VisualEventKind.ProjectileLaunch = 6` 与 `PackProjectileLaunch`/`TryUnpackProjectileLaunch`；[MirrorSyncPatches.cs](../../Source/Sync/MirrorSyncPatches.cs) Host `Projectile.Launch` Postfix 广播起止点与 `ticksToImpact`；[ClientSyncApplier.cs](../../Source/Sync/ClientSyncApplier.cs) 与 [ClientVisualTicker.cs](../../Source/Sync/ClientVisualTicker.cs) 生成并追踪纯视觉 `Projectile`（上限 256），在 `StepMapVisuals` 仅递减 `ticksToImpact` 推进弹道并于到达时 `Destroy(DestroyMode.Vanish)`，全程零 `Launch`/`TickInterval`/`Impact` 伤害副作用；离线单测 `UniversalChecks` #46 绿灯 | ✅ 代码与单测已合入（待双端实机复测） |
| **`PLAY-09`** | 525-Mod 双端实玩（`T-PLAY-C` · `P1`） | **巨兽框架（`GiantCreatureFramework`）动画在客机不可见**：已完成通用引擎级修复并于第五轮实机视觉闭环：① [ClientAnimationDriver.cs](../../Source/Sync/ClientAnimationDriver.cs) `IsVisualRenderNodeTickCompType` 通用缓存识别同时覆写 `ThingComp.CompRenderNodes()` 与 `ThingComp.CompTick()` 的非原版组件（零单 Mod 硬编码），`UpdateOnMainThread` 在非暂停态按 `TickRateMultiplier` 驱动 `CompTick()` 后通过 `TryGetVisualCompMainThreadFlushInvoker` 自动调用 `FlushPending*OnMainThread([bool=false])` 上传主线程动态蒙皮/软鞭/履带网格，叠加 3 次连续异常熔断；② [MirrorClientPatches.cs](../../Source/Core/MirrorClientPatches.cs) `ApplyVisualCompTickSideEffectGuards` 在 `IsRunningMirrorVisualCompTick` 期间静默拦截伤害/销毁/污物/工作副作用；第五轮 200-Mod 非暂停实测 `GCF_MechScorpion#27542`（`重装机械巨蝎 1`）双端 `compNodes=19` 完整动态渲染（`Host=0 Client=0`） | ✅ 第五轮通用层修复并 200-Mod 实机视觉闭环 |

---

## 七、标准 200-Mod 排序双端同步实玩复测结论与新暴露问题（`PLAY-10`–`PLAY-19`）

- **测试基线**：`2026-12-11` 标准 200-Mod 排序档（[mods_200_profile.xml](../profiles/mods_200_profile.xml)）+ 最新编译部署 `1.7\Assemblies\RimStream.dll`（SHA-256 `D3BEF972AFC25369E0760F8C247CA066246FC1E3A6FD00B545BF1CE5C723B5C8`）；双端同步长局游玩推进至 `tick 150,000+`，完成成对截图一致性核验并 100% 清理临时截图与恢复 `.verify` `ModsConfig.xml`。
- **前序待复测项实机确认**：
  - **`PLAY-04`**：✅ **实机复测通过**——客机操作物品 `允许`（`Command_Toggle`）及 `解禁` 框选后 15 帧采样 `flickerCount=0`，双端截图确认客机红叉 `X` 覆盖层实时清除无残留。
  - **`PLAY-08`**：✅ **实机复测通过**——客机选中具备暴力能力的殖民者 `Dusty (458)` 右键点击 `装备栓动步枪 (一般)` 拾取装备，征召后通过 `Command_VerbTarget` 射击远处木墙 `(177,92)`，主客机同步观测到 `Bullet_BoltActionRifle`（`栓动步枪子弹`）飞行，命中后目标墙体耐久双端自动同步为 `177/195 (91%)`，零客机本地重复伤害副作用、双端零新增报错。
  - **`PLAY-03`**：✅ **FPS 回升与常规位移平滑实机确认**——200-Mod 实时 `1x` 游玩下客机稳定 `57–60 FPS`（主机 `58–61 FPS`），连续位姿采样 `rollbackCount=0`（长局 `tick 150,000` 期间 `ModComponentUpdate` 瞬时分配浪涌归入 `PLAY-19`）。
  - **`PLAY-01`**：⚠️ **大部分通过，仅余种植区切作物缺口（归入 `PLAY-10`）**——客机 `复制建造`（`BuildCopy` 本地选光标并落盘蓝图同步双端）、反向指派 `取消`/`伐木`/`占有`/`卸载`（含木床 `重新安装`、`医疗` 切换、`设置拥有者`、`Hospitality` `访客专用`）、种植区 `重命名`/`隐藏`/`扩张区域`/`允许割除`/`Smart Farming`（`允许收获`、`播种模式`）/`施肥（Bad Hygiene）`、`Hauler's Dream`（`禁止搬运` -> `搬运`）、`Haul Explicitly`（`搬到...`）、征召战斗开关（`自由开火`、`搜寻并摧毁(远)`、`移动射击！` `RunAndGun`、`刀背打击` `Mineuchi`，双端征召 Gizmo 栏 `MAD=1.32/255`）、`RimTalk` 对话/通告按钮、`Dubs Bad Hygiene` 建筑放置、`Campfire` 清单增改、`ITab_Storage` 过滤均正常可用；仅种植区切作物 Gizmo 仍无法在客机操作。
  - **`PLAY-06`**：⚠️ **部分通过，暴露非 `Dialog_NodeTree` 强暂停弹窗、`Tick` 挂载型 HUD 与 GC 副作用三项缺口（归入 `PLAY-15`/`PLAY-11`/`PLAY-17`）**——21/21 主标签栏（含 14 个 Mod 科技分类页、`Guests`/`UAT_MainButton`/`MintBillMenu`/`NLFaceSelectTab`/`HotkeyEditor` 五大模组面板、`Dubs Mint Minimap`、`RimHUD`、`Window_ExpandBar`）及原版 `Verse.Dialog_NodeTree` 在客机正常显示可交互，但 `SuperSword.Dialog_FoxContact` 强暂停自定义弹窗与 `SuperSword.BloodmoonClockHUD` 仍在客机缺失，且 `Better GC` 在客机本地触发了独立 GC 信件。

| 编号 | 暴露来源 | 问题现象与定位线索 | 状态 |
| :---: | :--- | :--- | :---: |
| **`PLAY-10`** | 200-Mod 双端实玩（`P0`） | **客机选中种植区点击 `种植: 土豆`（`Nice Plants Menu` / `Command_SetPlantToGrow`）无响应**：已在 `UniversalIntentPatches.IsDirectLocalClientCommand` 放行 `Command_SetPlantToGrow` 本地开窗，并在 `ColonyStateSync.RegisterAllPlantToGrowSettables` + `UniversalActionRelay` 为全部 `IPlantToGrowSettable.SetPlantDefToGrow(ThingDef)` 注册主机中继与 `Zone` 脏标；**第四轮部署新版 `BridgeTools` 后完成首次端到端作物切换实机闭环**：客机新建 `Zone_0` -> 打开 `NicePlantsMenu.Dialog_PlantBrowser` -> 执行 `Select(Plant_Rice)` -> 主客双端 `Zone_0` 实时同步切换为 `['种植: 水稻']`（`fpsSpeedHUD_MAD=1.96/255`）并由殖民者实地播下 `Plant_Rice`，`Host=0 Client=0` | ✅ 第四轮端到端实机切作物彻底闭环 |
| **`PLAY-15`** | 200-Mod 双端实玩（`P0`） | **主机 `forcePause: true` 第三方弹窗冻结模拟时客机显示未暂停陷入假死，或双端同开 `Brrainz.Dialog_ModFeatures` 叠加双层弹窗**：已在 `HostSyncPublisher` 同步有效暂停态，并在第四轮 `FIX-R4-5` 将 `WorldEventSync` 客机弹窗表扩展为通用 `Window` 绑定（自动将客机 `FinalizeInit` 后弹出的同类型原生 `Brrainz.Dialog_ModFeatures` 绑定至主机 `dialogId` 并静默关闭占位 `Dialog_NodeTree`）；第四轮 200-Mod 实测**仅在客机关闭原生 `Dialog_ModFeatures`** 即自动关闭主机弹窗并解锁双端实时推进（`tick 0 -> 134 -> 278+`），`Host=0 Client=0` | ✅ 第四轮原生模态绑定实机闭环（`Host=0 Client=0`） |
| **`PLAY-11`** | 200-Mod 双端实玩（`P1`） | **`SuperSword.BloodmoonClockHUD` 血月时钟常驻 HUD 客机缺失**：已在 `HostSyncPublisher` 自动检测非核心被动 `GameUI` HUD 并经 `ModComponents` `Scope=3`（`SyncWireCodec` `Scope <= 3` + `"<none/>"` 哨兵）同步到 `ClientSyncApplier.ReconcilePassiveModHudWindows`；第三轮 200-Mod 实测推进 `tick > 0` 后主客 `WindowStack` 均确认挂载 `SuperSword.BloodmoonClockHUD`（`True / True`），5 组双端截图视觉核验确认客机右上角完整显示青铜血月罗盘与 `血月1级 - 卯时 (1000 血月点数)`，全程 `Host=0 Client=0` | ✅ 第三轮实机视觉已验过（`Host=0 Client=0`） |
| **`PLAY-16`** | 200-Mod 双端实玩（`P1`） | **客机 `GizmoGridDrawer.DrawGizmoGrid` 排序抛 `[Ref 3E63DBAA]` NRE**：已将 `TolerantMirrorScribePatches` 升级为 `GizmoGridDrawer.DrawGizmoGrid` Prefix（`ScrubNullGizmosInPlace` 排序前原地剔除 `null` Gizmo）+ Finalizer；第二、三轮 200-Mod 实测遍历全部 23 个 `Architect` 分类与区域/殖民者 Gizmo **零报错（`Host=0 Client=0`）** | ✅ 第二、三轮实机已验过 |
| **`PLAY-17`** | 200-Mod 双端实玩（`P1`） | **`Better GC` 在镜像客机本地清理 `WorldPawns` 并伪造 `Letter_13`**：已在 `MirrorClientPatches` 增加 `WorldPawns.RemoveAndDiscardPawnViaGC` 与 `QuestManager.Remove` `Priority.First` 镜像拦截，并在 `WorldEventSync` 拦截客机非同步 `LetterStack.ReceiveLetter`；第二、三轮 200-Mod 实测确认客机 `0` 伪造 GC 信件，真实信件主客 1:1 一致 | ✅ 第二、三轮实机已验过 |
| **`PLAY-18`** | 200-Mod 双端实玩（`P2`） | **无 `tabWindowClass` 的动作型模组主标签（`上行链路` / `Dubs性能分析器`）抛 `WindowStack.Add(null)` NRE**：已在 `WindowLifecycleHub.WindowStack_Add_Prefix` 增加 `if (__0 == null) return false;` 通用防御；第二、三轮 200-Mod 实测客机依次激活 `Nivarian_UplinkResearch` 与 `DubsOptimizer` **零报错（`Host=0 Client=0`）** | ✅ 第二、三轮实机已验过 |
| **`PLAY-12`** | 200-Mod 双端实玩（`P2`） | **客机右侧 `FPS And TPS` 文字上下重复渲染两份**：经 `ilspycmd` 反编译查明系 `Dubs Performance Analyzer`（`2038874626`，`Analyzer.GUIElement_TPS.Prefix`，当 `Mod_2038874626_Modbase.xml` 中 `disableTPSCounter == false` 时在流速栏**下方**绘制 `TPS/FPS`）与 `FPS And TPS`（`3264612179`，`yuki.fpsandtps`，`GlobalControlsUtility_DoTimespeedControls.Postfix`，在流速栏**上方**绘制 `TPS/FPS`）在客机默认隔离配置下同时开启所致；统一 `.verify/{host,client}-runtime/Config/Mod_2038874626_Modbase.xml` `<disableTPSCounter>True</disableTPSCounter>` 后，第三轮 5 组双端截图视觉核验确认下方重复计数器彻底消除，流速 HUD 像素差 `MAD = 2.18/255` | ✅ 已查明双 Mod 叠加根因并实机闭环 |
| **`PLAY-13`** | 200-Mod 双端实玩（`P2`） | **禁用工作类型触发 `Pawn_WorkSettings.SetPriority` 引发双端红字**：已为 `UniversalActionRelay.Register` 增加通用 `callGuard` 并注册 `ColonyStateSync.CanRelayPawnWorkPriority`（`!pawn.WorkTypeIsDisabled(w)`）；离线单测 `UniversalChecks 49/49` 与第二轮实机 `ClientErrs=0` 通过 | ✅ 已修复并验过 |
| **`PLAY-14`** | 200-Mod 双端实玩（`P2`） | **快照导出 `Letter_1` 引用未深存警告 + `RimHUD` 检视栏自动化兼容**：已在 `MirrorWorldBootstrap.TryCaptureHostGameSnapshot` 包裹 `TemporarilyWithholdUnarchivedLetters` / `RestoreWithheldLetters`（0 补丁）；第二轮 200-Mod 实测快照导出 **0 `Letter_1` 警告** 且主机 `Letter_1` 原位保留 | ✅ 第二轮实机已验过 |
| **`PLAY-19`** | 200-Mod 双端实玩（`P2`） | **200-Mod 长局客机 `ModComponentUpdate` 瞬时分配尖刺与 `FeedbackGoto` 瞬态特效复核**：第四轮已落地两项根治修复：① `FIX-R4-4` 将 `MirrorClientPatches` 三类 `ComponentUpdate` 循环改为泛型 `RunMirrorModComponentUpdateSafely<TTarget>` + `static` lambda，消除每秒 `3,000~4,800` 次 `Action` 委托分配；② `FIX-R4-1` 反编译 1.7 查明 `FeedbackGoto` 已改为 `FleckMaker.Static`（`FleckDef`），已替换旧 `MoteMaker` 死钩子并在 `ColonyOrderAuthority.Move` 补齐主机侧 `FleckDefOf.FeedbackGoto`（`UniversalChecks 50/50` 绿灯） | ✅ 第四轮已根治优化（长局持续观察） |
| **`PLAY-20`** | 第四轮 200-Mod 视觉抽检新发现（`P1`） | **运行期动态 `ThingSpawnScribe` 入图生物（如 `ColossusToad`）客机选中框内贴图不可见 + GCF 骨骼巨兽（`GCF_MechScorpion`）非暂停态动态网格刷新被 `TickManagerUpdate` 拦截**：已在第五轮以 **0 新增补丁** 完成通用根治：① [ClientSyncApplier.cs](../../Source/Sync/ClientSyncApplier.cs) `InitializeRuntimeSpawnedPawnOnMainThread`（配合 `ThingScribeSerializer.cs` / `TolerantMirrorScribePatches.cs` / `HostSyncPublisher.cs`）在 `GenSpawn.Spawn(..., respawningAfterLoad: true)` 入图后统一完成 `DynamicDrawManager` 校验注册、格子中心 `_poseInterpolator` / `pather` / `tweener` 复位、己方单位战争迷雾揭开、`CurLifeStageIndex` 预热及 `renderTree.SetDirty()` + `EnsureGraphicsInitialized()`；② [ClientAnimationDriver.cs](../../Source/Sync/ClientAnimationDriver.cs) `TryGetVisualCompMainThreadFlushInvoker` 按签名通用缓存并调用非核心视觉节点组件的 `FlushPending*OnMainThread([bool=false])`；离线单测 `UniversalChecks 53/53`（总 `833/833`）全绿，第五轮 200-Mod 实测 `ColossusToad#27529`（双端 `resolved=True, bodyGfx=True, centerSpriteMad=7.98/255`）与非暂停 `GCF_MechScorpion#27542`（双端 `compNodes=19, draw=146.49/106.50, hudMad=1.31/255`）双端贴图与 19 节点骨骼网格 100% 可见对齐，`Host=(0, []) Client=(0, [])`（另视觉巡检确认左上偏中半透明空框来自 200-Mod 档内第三方 `east.easydebuglog` 常驻 HUD 小窗，非异常弹窗） | ✅ 第五轮通用层修复并 200-Mod 实机视觉闭环 |
| **`PLAY-21`** | 第六轮 200-Mod 整局通关实测新捕获（`P0`） | **含异族乘员（如 `Axolotl` / HAR）的 `IThingHolder` 容器原位刷新触发 `Comp_Cultivation.PostExposeData()` + `AlienComp.get_ColorChannels()` NRE（148 条红错）及飞船通关结局全链路同步缺口**：已在第六轮以 **0 新增静态补丁（`160` 守恒）** 彻底根治并实机通关验证：① `ThingScribeSerializer.PrepareDeepHeldPawnStubsInXml` 按具体 `Pawn` 运行时类型将临时占位节点 `<def>` 替换为零组件 `__RimStream_ReusedPawnStub_*__` 并清理 `stub.AllComps`，`HostSyncPublisher.ComputeCoreContainerAndHibernatableSignature` 为核心 `IThingHolder`/`CompHibernatable` 提供 O(1) 零 XML 分配结构签名轮询；② `RitualAndLaunchSync` + `UniversalActionRelay` + `MirrorClientPatches` + `WorldEventSync` 补齐 `CompHibernatable.Startup`（`HostOnly` + 父建筑自动刷新）、`ShipCountdown.InitiateCountdown(string)`、客机 7.2s `ClampMirrorShipCountdown` 防本地 `CountdownEnded()` 空图 NRE/误删、`GameVictoryUtility.ShowCredits` 全结局广播及 `Screen_Credits` 主客双向关闭；第六轮 200-Mod 整局实测由客机启动反应堆、右键指派 `Dusty` 入舱、点击 `发射飞船` 升空达成双端 `Screen_Credits` 像素级一致（`fullMad=0.00/255`）并同步关闭恢复游玩，`Host=(0, []) Client=(0, [])` | ✅ 第六轮通用层修复并整局通关实机闭环 |
| **`PLAY-22`** | 第七轮零作弊 200-Mod 实玩新捕获（`P1`） | **殖民者实地建成模组斜向门（`NanameDoors.Building_DiagonalDoor` `Door_Diagonal`）动态同步到客机时，客机刷出 `Exception printing Door_Diagonal... at PrintDoorSideWall` `NullReferenceException`（11 条红错）**：经反编译 `NanameDoors.dll`（1.7）与原版 `Verse.Map.FinalizeInit()` 定位通用根因——`ClientSyncApplier.ApplyThingSpawn` 对运行期反序列化实体以 `GenSpawn.Spawn(..., respawningAfterLoad: true)` 入图时，`SpawnSetup(map, respawningAfterLoad: true)` 因 `respawningAfterLoad == true` 跳过 `Init()`（留待读档收尾 `Map.FinalizeInit` 前置钩子 `PreFinalizeInit()` 与原版 `Thing.PostMapInit()` 初始化 `doorSideWallGraphic` 贴图缓存及电网/房间/组件状态），而运行期单实体入图不再经过 `Map.FinalizeInit()`，导致下一帧 `SectionLayer_ThingsGeneral.TakePrintFrom` 访问空 `doorSideWallGraphic` 崩溃；已在 [ClientSyncApplier.cs](../../Source/Sync/ClientSyncApplier.cs) 新增 **0 补丁** 通用收口 `InitializeRuntimeSpawnedNonPawnThingOnMainThread`（按具体类型缓存反射调用非核心 `Thing`/`ThingComp` 无参 `PreFinalizeInit()` -> 调用标准 `spawned.PostMapInit()` -> 重标 `MapMeshDirty(Things)`），并新增 `UniversalChecks` `Play22_RuntimeSpawnedNonPawnThing_InvokesPreFinalizeInitBeforePostMapInit` 单测；**第七轮零作弊实机建造 `Door_Diagonal` 复测确认客机该类报错由 `11 -> 0`** | ✅ 第七轮通用层 0 补丁修复并零作弊实机闭环 |
| **`PLAY-23`** | 第七轮零作弊 200-Mod 实玩新捕获（`P1`） | **异族 NPC（如 `SuperSword`/`Miho` 美狐族事务官 `朝雯 '麻薯' 厖` `Thing_Alien_Miho42073`）通过真实剧情结盟入队转入 `Faction.OfPlayer` 时，客机报 `麻薯 did not have work settings initialized.` 红错**：根因为主机 `SetFaction` 早期触发 `ThingRefreshScribe`（或运行期直接入图新队员）时 XML 内 `<workSettings><priorities IsNull="True" /></workSettings>` 在 `TryRefreshPawnAllegianceInPlace` 中调用 `TryRefreshExposableElementInPlace` 覆盖了前置初始化的 `workSettings`（且 `InitializeRuntimeSpawnedPawnOnMainThread` 未兜底初始化己方殖民者 `workSettings`）；已在 [ThingScribeSerializer.cs](../../Source/Sync/ThingScribeSerializer.cs) 与 [ClientSyncApplier.cs](../../Source/Sync/ClientSyncApplier.cs) 以 **0 新增补丁** 在 `workSettings` 反序列化后及新 `Pawn` 入图后统一调用 `EnsurePlayerPawnWorkSettingsInitialized`（`EnableAndInitializeIfNotAlreadyInitialized()`） | ✅ 第七轮通用层 0 补丁修复并零作弊实机闭环 |
| **`PLAY-24`** | 第七轮零作弊 200-Mod 实玩新捕获（`P0`） | **零作弊生存推进至第 4.3 天（`tick=259,200`）主机自动弹出原版 `RimWorld.Dialog_NamePlayerFactionAndSettlement`（`forcePause: true` 派系与定居点强制命名窗）时，客机未收到弹窗代理、仅显示 `Paused` 无法确认命名继续游戏**：根因为 `WorldEventSync.IsSyncableHostForcePauseModal` 此前仅放行 `Dialog_NodeTree` 与 `IsNonCoreModType` 模组强暂停窗，漏掉了原版核心 `Assembly-CSharp` 在第 4 天必弹的非 `Dialog_NodeTree` 强暂停命名窗 `Dialog_GiveName`（含 `Dialog_NamePlayerFactionAndSettlement` / `Dialog_NamePlayerFaction` / `Dialog_NamePlayerSettlement`），且 `Dialog_GiveName` 设置 `closeOnCancel = false` 必须执行 `Named`/`NamedSecond` 提交合法名称否则会被 `TickManager` 反复重弹；已在 [WorldEventSync.cs](../../Source/Sync/WorldEventSync.cs) 以 **0 新增补丁** 将全部 `Dialog_GiveName` 纳入强暂停代理同步（展示建议双名称并提供 `确定` 提交 / `随机` 重掷双按钮，联动 `RenameAndAnimalSync` 现有 `UniversalActionRelay` 自动向客机广播新派系名与定居点名），并通过 `UniversalChecks` `Play23_And_Play24_DialogGiveNameForcePauseSync_And_CommitHandler` 单测；**实机复测客机点击 `随机` -> `确定` 成功命名为 `法门贝姆有机融合体` / `莱茵` 并双端同步关闭（`CLIENT_ERR=0`）** | ✅ 第七轮通用层 0 补丁修复并零作弊实机闭环 |
| **`PLAY-25`** | 第七轮零作弊 200-Mod 第二章实玩新捕获（`P0`） | **第 5.4 天（`tick=324,000`）主机触发 `SuperSword` 剧情事件弹出核心 `Verse.Dialog_MessageBox`（`forcePause=true`，正文 `是否接受来自神殿的援军？`，按钮 `A='接受'` / `B='拒绝'`）时，客机未收到弹窗代理、双端停滞于 `Paused`（`fullMad=26.31`）**：根因为第三方模组与原版世界事件经常直接实例化核心 `Verse.Dialog_MessageBox`（`!IsNonCoreModType`）呈现强暂停二选一剧情确认；已在 [WorldEventSync.cs](../../Source/Sync/WorldEventSync.cs) 以 **0 新增补丁** 将非系统菜单态（`!IsHostSystemMenuOpen`，排除 `Menu` / `Dialog_Options` / `Dialog_FileList` / `Dialog_ModSettings` / `Page`）的强暂停 `Dialog_MessageBox` 纳入代理（`BuildDialogMessageBoxOptions` + `TryHandleHostDialogMessageBoxAction` 完整支持 `A / B / C` 回调及 `buttonCClose`），新增 `Play25` 单测通过；**实机复测客机收到代理并点击 `接受` 顺畅跨过 `tick=324,000`（`CLIENT_ERR=0`）** | ✅ 第七轮通用层 0 补丁修复并零作弊实机闭环 |
| **`PLAY-26`** | 第七轮零作弊 200-Mod 第二章实玩新捕获（`P1`） | **第 4.8~5.4 天（`tick=288,907`、`324,000`）客机加载全局模组组件包时出现 2 条 `Null key while loading dictionary of Verse.Pawn and System.Int32`（`birthdayPawnsOncePerYear`、`envoyJoinTimes`）红错**：核查存档 XML 确认两个字典键均为已在图己方殖民者 `Thing_Alien_Miho42073`（另含世界池 `Thing_Alien_Miho877`），根因为全局 `GameComponent` / `WorldComponent` 同步包 `MapId = -1`（`targetMap = null`）调用 `ThingScribeSerializer.RebuildLiveCrossReferenceCache(null)` 时跳过索引 `Current.Game.Maps`（且在 `map <-> null` 间反复抖动失效），`TryExtractThingIdNumber` 亦未支持 `"Thing_..."` 尾部连续数字提取，且 `HostSyncPublisher.PollCoreSubstateVersions` 未独立轮询 `Find.WorldPawns`；已在 [ThingScribeSerializer.cs](../../Source/Sync/ThingScribeSerializer.cs) 与 [HostSyncPublisher.cs](../../Source/Sync/HostSyncPublisher.cs) 以 **0 新增补丁** 改为始终索引 `Current.Game.Maps` 全图实体、修复 `"Thing_..."` 尾部 ID 解析并新增 `ComputeWorldPawnsSignature` 轮询，新增 `Play26` 单测通过；**实机复测推进至 `tick=447,021` 全程 `hostErr=0, clientErr=0`** | ✅ 第七轮通用层 0 补丁修复并零作弊实机闭环 |
| **`PLAY-27`** | 第七轮零作弊 200-Mod 第二章实玩新捕获（`P0`） | **第 7.45 天（`tick=447,021`）殖民者 `Makoto Patton` 满 14 岁触发 Biotech 成长阶段强暂停弹窗 `RimWorld.Dialog_GrowthMomentChoices`（`forcePause=true`）停留在主机未同步客机**：为彻底杜绝逐个修补核心强暂停弹窗，反编译全量审计 `Assembly-CSharp.dll` 全部 48 个 `forcePause=true` 类型，在 [WorldEventSync.cs](../../Source/Sync/WorldEventSync.cs) 以 **0 新增补丁** 一次性收口全部自发模拟事件强暂停弹窗（`Dialog_GrowthMomentChoices` 支持客机交互勾选技能热情与特性、提交 `letter.MakeChoices` 并刷新成年 `workSettings` 同步；`Dialog_NamePawn` 支持婴儿/动物命名提交与随机重掷；以及 `Dialog_ChooseNewWanderers`、`Dialog_ConfigureIdeo`、`Dialog_ReformIdeo`），新增 `Play27` 单测通过；**实机复测客机确认 `Patton` 14 岁成长阶段弹窗顺畅推进至第 18.74 天（`tick=1,124,570`）零停滞** | ✅ 第七轮通用层 0 补丁修复并零作弊实机闭环 |
| **`PLAY-28`** | 第七轮零作弊 200-Mod 第二章实玩新捕获（`P2`） | **第 10.5 天（`tick=631,043`）殖民者阵亡转为 `Destroyed` 后，客机同步 `OberoniaAurea` 全局组件时出现 1 条 `Null key while loading dictionary of Verse.Pawn and System.Int32. label=birthdayPawnsOncePerYear`**：核查主机存档 `round7_ch2_midgame.rws:18125` 确认模组 `birthdayPawnsOncePerYear` 未清理已销毁 `Pawn` 且未传 `saveDestroyedKeys: true`，导致原版 `Scribe_References` 在主机序列化时直接写出 `<keys><li>Thing_Alien_Miho42073</li><li>null</li></keys><values><li>240000</li><li>300000</li></values>`；已在 [ThingScribeSerializer.cs](../../Source/Sync/ThingScribeSerializer.cs) `TryLoadXml` 以 **0 新增补丁** 增加 O(1) `"<keys>"` 子串快筛与 `PruneNullDictionaryKeyEntriesInXml` 成对剔除 `<li>null</li>` / `<li IsNull="True" />` 字典项（保留全部合法键值），新增 `Play28` 单测通过；**实机复测推进过 `tick=777,999+` 该类报错由 `1 -> 0` 彻底清零** | ✅ 第七轮通用层 0 补丁修复并零作弊实机闭环 |
| **`PLAY-29`** | 第七轮零作弊 200-Mod 第二章血月长局实玩新捕获（`P1`） | **第 11.7 天（`tick=702,011`）`SuperSword` 血月侵蚀组件（`SuperSword.BloodMoonErosionRecord.ExposeData`）同步至客机时，客机出现 1 条 `Could not convert id number from thingID=Thing_Mote_Text, numString= Exception=System.FormatException` 红错（另伴随 `Corpse` 内嵌已死 `InnerPawn` 深存 `saveDestroyedThings==false` 警告）**：抓栈查明模组通过 `Scribe_References.Look` 引用了 `def.HasThingIDNumber == false` 的无编号瞬态漂浮字 `Mote_Text`（`GetUniqueLoadID() == "Thing_Mote_Text"` 无尾部数字 ID），客机 `LoadedObjectDirectory.ObjectWithLoadID("Thing_Mote_Text")` 未命中目录后回落至原版 `Thing.IDNumberFromThingID("Thing_Mote_Text")` 解析空数字串抛 `FormatException`；已在 [ThingScribeSerializer.cs](../../Source/Sync/ThingScribeSerializer.cs) 以 **0 新增补丁** 新增 `SanitizeUnnumberedThingRefsInXml`（在 `LoadingVars` 与 `PruneNullDictionaryKeyEntriesInXml` 之前将无非负数字尾缀的 `"Thing_*"` 叶子引用统一清洗为 `"null"`）并为 `TrySerializeEmbeddedInnerPawn` 传入 `saveDestroyedThings: true`，新增 `UniversalChecks` `Play29` 单测通过；**实机复测推进至 `tick=1,091,603`（第 18.2 天）该报错由 `1 -> 0` 彻底清零** | ✅ 第七轮通用层 0 补丁修复并零作弊实机闭环 |
| **`PLAY-30`** | 第七轮零作弊 200-Mod 第二章实玩新捕获（`P1`） | **第 4.6 天（`tick=275,547`）客机增量同步地图模组组件时出现 1 条 `Exception registering RimWorld.Verb_MeleeAttackDamage ... in loaded object directory with unique load ID Verb_null: System.ArgumentException: An item with the same key has already been added. Key: Verb_null` 红错**：抓栈查明第三方组件反序列化多个未赋 `loadID`（`loadID == null`）的 `Verb` 子对象，在 `ScribeLoader.FinalizeLoading() -> CrossRefHandler.ResolveAllCrossReferences()` 阶段均返回 `"Verb_null"` 引发 `LoadedObjectDirectory.RegisterLoaded` 字典键冲突；已在 [ThingScribeSerializer.cs](../../Source/Sync/ThingScribeSerializer.cs) 与 [TolerantMirrorScribePatches.cs](../../Source/Mirror/TolerantMirrorScribePatches.cs) 以 **0 新增补丁** 新增 `PrepareCrossReferencingExposablesBeforeFinalize`（为 `loadID` 为空的 `Verb` / `*_null` 引用对象分配唯一瞬态合成 ID 以同时保全 `ResolvingCrossRefs` 阶段解引，去重重复实例注册并预清理已占键），新增 `UniversalChecks` `Play30_DuplicateNullVerbLoadIds_DeduplicatedWithoutLoadedObjectDirectoryCollision` 单测通过；**实机复测推进至第 15.5 天（`tick=928,634+`）该报错由 `1 -> 0` 清零** | ✅ 第七轮通用层 0 补丁修复并零作弊实机闭环 |
| **`PLAY-31`** | 第七轮零作弊 200-Mod 异族任务入队新捕获（`P1`） | **客机通过 `MainTabWindow_Quests` 接取借宿/旅行者任务（如 `伊芙琳`、`秘银之护`、`约安娜`、`克诺蒂`、`GADD`）动态生成入图时，客机报 `<Pawn> did not have work settings initialized.`（3 条红错）**：根因为 `ClientSyncApplier.ApplyThingSpawn` 先执行 `GenSpawn.Spawn(..., respawningAfterLoad: true)`（内部触发殖民者栏/工作检查）后才调用 `InitializeRuntimeSpawnedPawnOnMainThread`，且 `IsQuestLodger()`（`HostFaction == Faction.OfPlayer` 的非玩家派系借宿队员）此前未被纳入 `workSettings` 预初始化范围；已在 [ThingScribeSerializer.cs](../../Source/Sync/ThingScribeSerializer.cs)、[TolerantMirrorScribePatches.cs](../../Source/Mirror/TolerantMirrorScribePatches.cs) 与 [ClientSyncApplier.cs](../../Source/Sync/ClientSyncApplier.cs) 以 **0 新增补丁** 新增 `ShouldInitializePawnWorkSettings` 并在主机序列化前、反序列化收尾及 `GenSpawn.Spawn` 之前全链路初始化，新增 `Play31` 单测通过；**实机在 `tick=928,634` 动态接取入图 `GADD`（`MNRace`）与 `克诺蒂`（`Milira_Race`）客机 `0` 红错** | ✅ 第七轮通用层 0 补丁修复并零作弊实机闭环 |
| **`PLAY-32`** | 第七轮零作弊 200-Mod 长局新捕获（`P2`） | **客机在 `ResolvingCrossRefs` 阶段偶发 1 条 `Exception in ToString(): System.NullReferenceException`（位于 `Verse.Verb.ToString()`）**：根因为 `Scribe_References` 记录缺失引用日志调用 `curParent.ToStringSafe()` 时，孤立模组 `Verb` 的 `verbTracker` 尚未经外层 `VerbTracker.ExposeData -> InitVerbs` 赋值，导致 `Verb.DirectOwner -> verbTracker.directOwner` 空引用；已在 [ThingScribeSerializer.cs](../../Source/Sync/ThingScribeSerializer.cs) `PrepareCrossReferencingExposablesBeforeFinalize` 以 **0 新增补丁** 为 `verb.verbTracker == null` 预置 `new VerbTracker(null!)`，新增 `Play32` 单测通过并实机复测 `0` 报错 | ✅ 第七轮通用层 0 补丁修复并零作弊实机闭环 |
| **`PLAY-33`** | 第七轮零作弊 200-Mod 视觉审查新捕获（`P1`） | **殖民者阵亡转为 `Corpse` 后，客机顶部 `ColonistBar` 偶发出现无红叉亡灵克隆头像**：根因为 `SuperSword` 等模组在 `Pawn_HealthTracker.SetDead()` 挂载生命维持护盾 Prefix，在客机反序列化权威 `Corpse` 调用 `SetDead()` 时否决了死亡状态置位，导致 `InnerPawn.Dead == false` 被 `ColonistBar` 当作存活单位重复渲染；已在 [ThingScribeSerializer.cs](../../Source/Sync/ThingScribeSerializer.cs) 以 **0 新增补丁** 新增 `ForceCorpseInnerPawnDead`（`SetDead()` 未置 `Dead` 时直接写入 `PawnHealthState.Dead`），新增 `Play33` 单测并通过 4 张主客成对截图 `inspect_image` 视觉确认 `ColonistBar` 1:1 严格对齐 | ✅ 第七轮通用层 0 补丁修复并视觉闭环 |
| **`PLAY-34`** | 第七轮零作弊 200-Mod 战斗与长局实测新捕获（`P1`） | **开启 `Search and Destroy` / `RunAndGun` 征召战斗或 `IsApplyingRemote` 刷新床位/状态时，镜像客机出现 `<Pawn> started 10 jobs in one tick` 红错**：根因为镜像端工作状态仅应通过权威 `Scribe` `ExposeData` 同步，任何本地或 `IsApplyingRemote` 期间连带触发的 `Pawn_JobTracker.StartJob` / `EndCurrentJob` 在客机静止 `TicksGame` 下均可能连环重派 10 次工作；已在 [MirrorClientPatches.cs](../../Source/Core/MirrorClientPatches.cs) 以 **0 新增补丁（`160` 守恒）** 将 `ShouldBlockMirrorJobMutation` 收口为 `isRunningVisualCompTick \|\| isMirrorLoading \|\| isCurrentGameMirror` 全程无条件拦截，更新 `Play34` 单测（`UniversalChecks 69/69` 全绿，SHA-256 `2FF7CAF4300692853F932A1A93332106CDE06E6B2E023DABDFC49D2E2B1B39AA`），**实机复测推进至第 25.05 天（`tick=1,502,740`）全程 `hostErr=0, clientErr=0, bugs=0`** | ✅ 第七轮通用层 0 补丁修复并零作弊实机闭环 |
| **`PLAY-35`** | 第七轮零作弊 200-Mod 超长局第 43.3 天实测新捕获（`P0`） | **200-Mod 长局推进至第 43.3 天（`tick=2,594,940`）时，主机 `Root.Update()` 抛出未捕获异常 `System.IO.InvalidDataException: MapSubstate XML exceeds limit (2356554 > 2097152)` 并最终导致 `TickManager` 在 `tick=2,814,999` 停摆**：根因为长局 40+ 天积累的 `WorldPawns` / `ModComponents` / `QuestManager` Scribe XML 超过原 `2 MiB`（`SyncWireCodec.MaxXmlBytes` / `WorldEventProtocol.MaxStringBytes`）硬上限，而底层 `FrameCodec` 本就自带 LZ4 块压缩（>10:1 压缩率）；已在 [FrameCodec.cs](../../Source/Net/FrameCodec.cs)（`32 MiB`）、[SyncWireCodec.cs](../../Source/Sync/SyncWireCodec.cs)（`16 MiB`）、[WorldEventProtocol.cs](../../Source/Sync/WorldEventProtocol.cs)（`16 MiB`）、[ColonyStateProtocol.cs](../../Source/Commands/ColonyStateProtocol.cs)（`4 MiB`）及 [HostSyncPublisher.cs](../../Source/Sync/HostSyncPublisher.cs) / [WorldEventSync.cs](../../Source/Sync/WorldEventSync.cs)（`FlushMapSubstates` 与 `FlushTick` 异常隔离保护，**0 新增补丁，`160` 守恒**）完成通用根治，新增 `Play35` 单测（`UniversalChecks 79/79`、`SyncChecks 226/226`、`NetChecks 464/464`、`CommandChecks 36/36` 全绿，SHA-256 `4746A8A594F48A37C0285A2DC8704D9D5AD7416B9066DF991126C6E5B959E6DC`）；**实机复测从第 42.6 天顺畅跨过 `tick=2,594,940` 持续推进至第 55.4 天（`tick=3,324,999`）该异常 `100%` 清零且 `clientErr=0`** | ✅ 第七轮通用层 0 补丁修复并 55 天超长局实机闭环 |
| **`PLAY-36`** | 第七轮零作弊 200-Mod 多选奖励任务接取新捕获（`P2`） | **客机在 `MainTabWindow_Quests` 选择多档奖励任务（含 `QuestPart_Choice`）并接取时，主机报 `Tried to accept a quest but QuestPart_Choice still has a choice unresolved. Auto-choosing the first option.` 红错**：根因为客机本地 `QuestPart_Choice.Choose` 先将 `choices` 收缩为所选奖励后再触发 `Quest_Accept_Prefix`，而此前 `WorldEventKind.QuestAction` 仅转发 `quest.id` 与 `accepter` 未同步所选奖励项；已在 [WorldEventSync.cs](../../Source/Sync/WorldEventSync.cs) 以 **0 新增补丁** 新增 `CaptureChosenQuestChoiceSignature` 与 `ResolvePendingQuestChoicesBeforeAccept` 在主机 `quest.Accept` 前精确匹配收缩 `QuestPart_Choice.choices`，新增 `Play36` 单测通过并在第 42.6~55.4 天实机复测 `0` 报错 | ✅ 第七轮通用层 0 补丁修复并实机闭环 |

## 八、`R3-QA-06` 主动实机验收记录（`2026-12-22`，DLL `06E02846...`，Host PID `79180` / Client PID `55556`）

- **测试基线**：`coop_safe_latest.rws`、`570` mods、`1x`、双端 `.verify` 在线（`27481` Host `peerId=0` / `27482` Client `peerId=3`，`hostEpoch=1797941502132`）；未修改源码、未触碰 `D:\rimmod\GiantCreatureFramework` 与全局 `ModsConfig.xml`。
- **新发现关键阻塞（实机状态异常）**：基线采样期间 Host 已触发 `snapshotFallbacksTriggered=4`（`lastFallbackReason="EntityRetryExhausted(thingId=751288,flags=MissingOnClient,attempts=2)"`）。客机重载完成后**画面已恢复 `Playing` 且网络保持连通**（`isMirrorWorld=true, recvKBps=87.1, rtt=31..110ms`，截图胶囊条显示 `"联机 2人 (78 ms 高)"`），但 `get_session_status` / `get_diagnostics` 中 **`isMirrorWorldReady` 持续卡在 `false`**（`isMirrorWorldLoading=false`），疑似快照回退重载收尾未正确置位/同步就绪标志。

| 验收项 | 实机结论 | 关键证据与数据 |
| :--- | :---: | :--- |
| **1. `T3-03` 副作用熔断与恢复** | ⚠️ **`BLOCKED`**（待 `isMirrorWorldReady` 恢复后重测） | `test_fault_harness` 在客机分别武装 `component_ongui`（`targetTypeName="Verse.LavaFXComponent"`, `throwCount=3, persistent=true`）与 `component_update`（`targetTypeName="RimTalk.UI.Overlay"`, `throwCount=3, persistent=true`），等待 `3s` 后两者均 `triggeredCount=0`、`activeIsolatedFaultCount=0`、`faultEntries=[]`；执行 `clear_feature_fault` 与 `reset(resetFaultRegistry=true, restoreDefaultSettings=true)` 后均已干净归零（`armedFaultHooks=[]`, `client verseErrors=2`）。受 `isMirrorWorldReady=false`（且 `component_ongui` 自动选中 `Verse.LavaFXComponent`）影响，未触发实际熔断角标与冷却试恢复。 |
| **2. `T2-04` / `ARCH-QA-01` 剩余项** | ✅ **`PASS`**（附计数口径备注） | Host `manage_peer(set_spectator, peerId=3, spectator=true)` 后 `2s` 内客机 `isLocalSpectator=True`；客机执行 `control_time(set_speed, Fast)` 被准确拒绝（`"Denied by host room permissions: connected peer is currently a read-only spectator."`），客机执行 `manage_peer(approve_all)` 被拒绝（`"Only the Host can manage peers."`），全程零新增错误；恢复 `spectator=false` 后 `isLocalSpectator=False`。双端 `relay` 严格一致：**Host `187/0/0` == Client `187/0/0`**（`relayMismatchCount=0, relayFailedAttempts=0`）。备注：因拒绝发生在客机本地权限门控前，双端 `spectatorRejectedCount` 仍为 `0`。 |
| **3. `T3-01` / `R4-07` 顺带抽查** | ⚠️ **`PARTIAL / BLOCKED`** | 当前包 `06E02846...` 下未见 `RepairBytesExceeded`（Host `repairBatchesSent=129, repairsConverged=16, totalRepairBytesSent=6,484,971, snapshotFallbacksTriggered=4, lastFallbackReason="EntityRetryExhausted(thingId=751288,flags=MissingOnClient,attempts=2)"`；Client `repairOpsApplied=218, lastRepairApplyDurationMs=8.835ms, unpersistedRuntimeFieldsExcluded=164`）。稳态 RTT 采样：`[47, 32, 78, 93, 47] ms`（快照重载瞬时峰值 `7,218 -> 10,422 ms`，随后回落至 `31..110 ms`）。尝试 `inject_client_drift(comp_value)` 被安全拒绝（`"inject_client_drift is restricted to a ready Mirror Client"`），因客机 `isMirrorWorldReady=false` 未能完成本轮主动单次定向修复复测。 |
| **4. `Dialog_Multiplayer` / `RimCoopOverlay` / `RimCoopTabOverlay`（`c4b2ced` 移植）** | ✅ **`PASS`** | 双端后台窗口截图视觉核验（`r3qa06_host_sm.jpg` / `r3qa06_client_sm.jpg`，阅后已清理）确认：Host 右上角显示 `"联机 2人，房主 [高]"`（FPS `44` / TPS `59 (60)`），Client 右上角显示 `"联机 2人 (78 ms 高)"`（FPS `15` / TPS `85 (60)`）；双端均无 `{0}`、`NaN`、`null` 或乱码字符，诊断错误中零 `Dialog_Multiplayer` / `RimCoopOverlay` / `RimCoopTabOverlay` 格式化或空引用异常。基线错误保持不变：Host `verseErrors=4`（`MO_Grimoire` 离线程贴图与 `PostLoadInit` NRE）、Client `verseErrors=2`（`birthdayPawnsOncePerYear` `Null key`，另有启动时 `RimBridge` 端口 `10048` 占用提示已随重载轮出）。 |

## 九、R17 部署与双端实机复测（`2026-12-22`，新包 `0F7195B6...`，Host PID `80688` / Client PID `69724`）

- **部署校验**：`D:\rimmod\RimStream\1.7\Assemblies\RimCoop.dll` 与 `D:\Steam\steamapps\common\RimWorld\Mods\RimCoop\1.7\Assemblies\RimCoop.dll` 均经 `rimdeploy.py`（`state: committed`，令牌 `69794282db433e22768d201e44077993c01468986f26c6c3d2f86919b0488521`）同步并核验一致：**`3,015,680 B`**，`2026-12-22 20:57:42`，SHA-256 **`0F7195B6ABABB4182731C3D1A0E5559308F47CCA9DC636EB27E874457B131702`**（旧 Host `79180` / Client `55556` 已干净退出；新进程 Host PID **`80688`** / Client PID **`69724`** 保持在线 `1x`）。
- **未越界确认**：未运行手动 `dotnet build`、未修改任何源码、未触碰 `D:\rimmod\GiantCreatureFramework` 与全局玩家 `ModsConfig.xml`。
- **离线回归（`20261222-125932-731636Z`）**：**`8/8 PASS`（`1,326 passed, 0 failed`）** — `Command 39`、`Gameplay 51`、`Native 6`、`Mirror 13`、`Net 545`、`Sync 259`、`UiBridgeTools 15`、`Universal 398`（`dllSha256=0f7195b6...`，`gameVersion=1.7.5041 rev1065`；注：网关外层超时退出码 `124`，但 `report.json` 全量 `PASS` 落盘且无残留进程）。
- **双端基线（`coop_safe_latest.rws`、`570` mods、`1x`）**：`42.0s` 双端就绪（`isMirrorWorldReady=True, isMirrorWorldLoading=False`），`relay=187/0/0` 双端一致，`unpersistedRuntimeFieldsExcluded=164`，Host `verseErrors=5`（`RimBridge 10048` + `MO_Grimoire` 贴图/NRE）、Client `verseErrors=2`（`MO_Grimoire` 离线程贴图 + 1 条 `[RimIris] map uniform update skipped`）；**`isMirrorWorldReady` 未再卡在 `false`（初始与两次重连后均正常恢复 `True`）**。

| 验收项 | 实机结论 | 关键证据与数据 |
| :--- | :---: | :--- |
| **1. `R2-BUG-02` 路径 1（`stop_session` + `3s` + `join_room`）** | ⚠️ **`FAIL`**（仍触发全量重载） | `45.6s` 恢复 `isMirrorWorldReady=True`，`load_samples=8`，`max_rtt=375ms`（稳态回落 `15..47ms`），`resumeOffersEvaluated=1`，`resumeSucceededCount=0`，`resumeFallbackCount=1`，`catchupInPlaceRepairsSent=1`，`lastFallbackReason="PostCatchupIntegrityMismatch"`；`peakBufferedBytes=13,167,336`（`bufferedJournalFrames=2333, bufferedJournalBytes=10,993,584`）。**未再出现 `PawnHealthDrift` 或 `PawnHoldingDrift`**，仅剩固定 **8 个实体 `ComponentValueDrift`**：5 名殖民者 `873/877/881/885/889`（47 个同组组件）与 3 个实体 `280947/287220/287436`（8 个组件：`CompHandlerSettings,CompAbilities,CompSpellPreserve,CompManaCast,CompDevMagic,CompManaCore,CompDeathMagic,CompAC_WetWeapon`）。 |
| **2. `R2-BUG-02` 路径 2（`drop_client_socket`）** | ⚠️ **`FAIL`**（耗时缩短，仍触发重载） | **`7.0s`** 恢复 `isMirrorWorldReady=True`（较 R15 `10.4s` 缩短），`load_samples=5`，`max_rtt=4203ms`（稳态回落 `15..32ms`），`resumeOffersEvaluated=2`，`resumeSucceededCount=0`，`resumeFallbackCount=2`，`catchupInPlaceRepairsSent=2`，`lastFallbackReason="PostCatchupIntegrityMismatch"`，报错实体与组件列表与路径 1 完全一致（`873/877/881/885/889` + `280947/287220/287436`）。 |
| **3. `T3-03` 副作用熔断与恢复** | ✅ **`PASS`（`component_update`）** / ⚠️ `PARTIAL`（`component_ongui`） | `isMirrorWorldReady=True` 下：`component_update`（`RimTalk.UI.Overlay`, `throwCount=3, persistent=true`）`3.5s` 后成功触发熔断并进入冷却试探（**`triggeredCount=4, activeIsolatedFaultCount=1, totalTrackedFaultCount=1`**）；`component_ongui`（自动选中 `Verse.LavaFXComponent`）`3.5s` 后 `triggeredCount=0`（该组件当前视图未触发 `OnGUI`）。执行 `clear_feature_fault(resetRegistry=True)` 与 `reset` 后 **`disarmedCount=2, activeIsolatedFaultCount=0, armedFaultHooks=[]`** 干净归零。 |
| **4. `T3-01` 主动 `inject_client_drift(comp_value)`** | ✅ **`PASS`** | 成功对 `Wall (2427)` 注入 `CompColorable.active (False->True)`（`digestChangedOnClient=true`）；客机 `repairOpsApplied` 由基线 `62` 增至 **`63`**（`+1`，`lastRepairApplyDurationMs=0.853ms`），全程零新增错误、零触发快照回退（`snapshotFallbacksTriggered=0`）。 |

### R17 下一批主动实机测试（`2026-12-22`，保持在线 Host `80688` / Client `69724`，未重启）

| 测试项 | 结论 | 关键证据与数据 |
| :--- | :---: | :--- |
| **1. `RimCompatBatchRunner` `ui_explore_start`** | ⚠️ **`BLOCKED`**（当前非 GABS 会话） | 当前在线进程 `80688`/`69724` 为直接 `Win32_Process.Create` 拉起（未由 GABS 托管），GABS `localhost:8095/mcp` `games_status` 均显示 `stopped`；Client `69724` 虽监听 `127.0.0.1:5174`（GABP），但无认证令牌直连返回 `{"code":-31000,"message":"Invalid authentication token"}`（Host `80688` 启动时端口 `5174` 冲突 `10048`）。严禁重启/杀进程下无法调用 `ui_explore_start`。附最新磁盘台账基线（`compat_ledger_summary.md`，`2026-12-22T10:51:03Z`）：总计 **`25,045`**（Host `24,631` / Client `25,042` / Dual-End `24,628`），`pass=24,228` / `skip=634` / `fail=109` / `error=54` / `sync_fault=18` / `world_resync_reset=2`。 |
| **2. `T3-03` `component_ongui` 补测** | ⚠️ **`PARTIAL`**（未命中活跃 `OnGUI` 组件） | 在线 `isMirrorWorldReady=True` 下先后对 `Verse.LavaFXComponent`（自动选中）与 `RimTalk.UI.Overlay`（手动指定）武装 `component_ongui`（`throwCount=3, persistent=true`），等待 `3.5s` 后两者均 `triggeredCount=0`、`activeIsolatedFaultCount=0`（证实 `RimTalk.UI.Overlay` 仅走 `component_update`，未走 `component_ongui`）。已执行 `clear_feature_fault(resetRegistry=True)` 与 `reset(resetFaultRegistry=True, restoreDefaultSettings=true)`，`armedFaultHooks=[]`、`activeIsolatedFaultCount=0` 干净归零。 |
| **3. 双端健康与稳态核查** | ✅ **`PASS`** | 双端持续在线（`1x`、`isMirrorWorldReady=True`、`isMirrorWorldLoading=False`）；`clientRttMs` 5s 连续采样：**`[15, 47, 31, 16, 15] ms`**；`verseErrors` 增量均为 **`0`**（Host 保持 `5`，Client 保持 `2`）；双端 `relay=187/0/0` 严格一致。 |

## 十、R18 部署、GABS 托管双端与字段级漂移抓包（`2026-12-22`，新包 `E9B0932B...`，Host PID `87048` / Client PID `79288`）

- **部署校验**：`D:\rimmod\RimStream\1.7\Assemblies\RimCoop.dll` 与 `D:\Steam\steamapps\common\RimWorld\Mods\RimCoop\1.7\Assemblies\RimCoop.dll` 均经 `rimdeploy.py`（`state: committed`，令牌 `0651f4e19cabca99bb53ddf5a8bd8a955f057289f989f1207d6db21f905f3883`）同步并核验一致：**`3,017,216 B`**，`2026-12-22 21:28:24`，SHA-256 **`E9B0932B3DE4D3CB1EE8C38039B15232D5879889A106DA380EADD6930FF7B0B5`**（旧 Host `80688` / Client `69724` 已干净退出；新进程均由 GABS 托管拉起，独立动态 GABP 端口规避 `5174` 冲突：Host PID **`87048`** `27481` / GABP `59440`，Client PID **`79288`** `27482` / GABP `64797`）。
- **未越界确认**：未手动运行 `dotnet build`、未修改任何源码、未触碰 `D:\rimmod\GiantCreatureFramework` 与全局玩家 `ModsConfig.xml`。
- **离线回归（`20261222-134124-659236Z`）**：**`8/8 PASS`（`1,326 passed, 0 failed`）** — `Command 39`、`Gameplay 51`、`Native 6`、`Mirror 13`、`Net 545`、`Sync 259`、`UiBridgeTools 15`、`Universal 398`（注：`run_offline.py` 内部自带构建步骤，报告内 `dllSha256=c2b8de9c2dae1c9f41041b08b2e3e1aad815698a248c3c5a5d769365e3b4c359`，`gameVersion=1.7.5041 rev1065`；网关外层超时退出码 `124`，无残留进程）。
- **双端基线（`coop_safe_latest.rws`、`570` mods、`1x`）**：GABS `games_connect` 均发现 `256` 工具（`rimbatch: True`），Client **`25.1s`** 就绪（`isMirrorWorldReady=True, isMirrorWorldLoading=False, rtt=16ms`），双端 `relay=187/0/0` 一致，Host `verseErrors=4`（`MO_Grimoire` 贴图/NRE）、Client `verseErrors=1`（`MO_Grimoire` 离线程贴图），`epoch=1797946783129`。

| 验收项 | 实机结论 | 关键证据与数据 |
| :--- | :---: | :--- |
| **1. `R2-BUG-02` 路径 1（`stop_session` + `3s` + `join_room`）** | ⚠️ **`FAIL`**（已精确抓取 `fields=` 根因） | **`11.9s`** 恢复 `isMirrorWorldReady=True`，`load_samples=6`，`max_rtt=109ms`（稳态 `16ms`），`resumeOffersEvaluated=1`，`resumeSucceededCount=0`，`resumeFallbackCount=1`，`catchupInPlaceRepairsSent=1`，`lastFallbackReason="PostCatchupIntegrityMismatch"`，`peakBufferedBytes=3,517,106`（`bufferedJournalFrames=39`），`unpersistedRuntimeFieldsExcluded=164`。 |
| **2. `R2-BUG-02` 路径 2（`drop_client_socket`）** | ⚠️ **`FAIL`**（已精确抓取 `fields=` 根因） | **`12.8s`** 恢复 `isMirrorWorldReady=True`，`load_samples=7`，`max_rtt=94ms`（稳态 `15..31ms`），`resumeOffersEvaluated=2`，`resumeSucceededCount=0`，`resumeFallbackCount=2`，`catchupInPlaceRepairsSent=2`，`lastFallbackReason="PostCatchupIntegrityMismatch"`，`fields=` 与路径 1 完全一致。 |
| **3. `RimCompatBatchRunner` `ui_explore_start`** | ✅ **`PASS`**（零错误/零同步故障） | 确认 GABS attention `attn_81`（`MO_Grimoire_Vertical`）后成功跑完 **`ui_20261222_134752_client`**（`2.46s`、`skipAlreadyTested=true`、`detectSyncFaults=true`）：`stepsExecuted=29`（`skippedDedup=56`, `gizmosVisited=24`, `floatMenusVisited=4`, `windowsVisited=1`, `novelWindowTypesSeen=1`, `tier0Count=23`, `tier2Count=6`），**`errorsFound=0, syncFaultsFound=0, worldResyncResets=0, harnessGapFaults=0, uniqueRootCauses=0`**。台账变化：`totalEntries` `25,045 -> 25,074`（**`+29`**），`clientCoveredEntries` `25,042 -> 25,071`（**`+29`**），`uiEntries` `542 -> 571`（**`+29`**），`failingEntries` 保持 **`183`**（`+0`），`desyncEntries` 保持 **`15`**（`+0`），`updatedAtUtc=2026-12-22T13:47:54.8882111Z`。 |

### `R2-BUG-02` 新 `fields=` 漂移诊断日志摘录（双路径 100% 一致）

- **5 名殖民者 `873/877/881/885`（`CompRunAndGun._disabled=T`）与 `889`（`CompRunAndGun._disabled=F`）**：
  `fields=CompRunAndGun._disabled=T/F,CompRunAndGun._isEnabled=T,CompTaoist.chickenUseCount=10,CompTaoist.insectUseCount=20,CompTaoist.roll=0,CompPawnOriginalMap.OriginMap=null`
- **3 个实体 `280947`（`forbiddenInt=F`）、`287220`（`forbiddenInt=T`）、`287436`（`forbiddenInt=F`）**：
  `fields=CompForbiddable.forbiddenInt=F/T,CompRottable.disabled=F,CompHandlerSettings._handler=null,CompHandlerSettings._level=IntRange,CompHandlerSettings._mode=Any,CompAbilities.currentlyCasting=null`

## 十一、R19 部署、Top 1～4 客机性能优化 FPS/TPS 实测对比与回归核验（`2026-12-22`，新包 `163F662A...`，Host PID `88636` / Client PID `49600`）

- **部署校验**：`D:\rimmod\RimStream\1.7\Assemblies\RimCoop.dll` 与 `D:\Steam\steamapps\common\RimWorld\Mods\RimCoop\1.7\Assemblies\RimCoop.dll` 均经 `rimdeploy.py`（`state: committed`，令牌 `bd6752ca2692a424cf7a46ff84614eb335aa6d44608b213bece8cd782ecd536a`，`candidateSHA256: b721b37a85954cde6bd98f0a081cb6cb3ee7447cb60d491aa00b9a0671c13865`，`12` 文件）同步并核验一致：**`3,022,848 B`**，`2026-12-22 21:45:25`，SHA-256 **`163F662A391C622F02EE5D089B5CD025B7F3407A7AFABB2B888540E2E9FCE9D2`**（旧 Host `87048` / Client `79288` 已干净停止；新进程均由 GABS 托管拉起：Host PID **`88636`** `27481`、Client PID **`49600`** `27482`，均在线 `1x`、`rimbatch: True`、`256` 工具）。
- **未越界确认**：未手动运行 `dotnet build`、未修改任何源码、未触碰 `D:\rimmod\GiantCreatureFramework` 与全局玩家 `ModsConfig.xml`；所有临时后台窗口截图（`tmp_r19_*`，共 `12` 个）在核验后已立即删除。
- **双端启动与稳态指标（`coop_safe_latest.rws`、`570` mods、`1x`）**：
  - Host `8.5s` 进局 `Playing`（`mapCount=1`），Client `18.0s` 达成 `isMirrorWorldReady=True, isMirrorWorldLoading=False`；双端 `relay=187/0/0` 严格一致，`unpersistedRuntimeFieldsExcluded=164`，`hostEpoch=1797947741616`。
  - **优化前后 FPS / TPS 实测对比**（后台 `PrintWindowFull` 窗口截图读取右侧 FPS/TPS 覆盖层核验）：

| 端别 | 优化前基线（R16 `06E02846...`） | R19 新包实测（`163F662A...`） | 变化说明 |
| :--- | :---: | :---: | :--- |
| **Host (`88636`)** | `44 FPS / 59 TPS` | **`31 FPS / 53 (60) TPS`** | 采样瞬间叠加 `replay` 队列与全图同步负载；后稳态回落正常 |
| **Client (`49600`)** | `15 FPS / 85 TPS` | **`19 FPS / 53 (60) TPS`** | **客机 FPS `+4`（`+26.7%`）**；采样时前台仍叠有 `Debug log` 与 `欢迎使用Achtung!` 弹窗 |

  - **30s 稳态采样（`16` 帧，每 `2s`）与异常观测**：
    - `clientRttMs`：在 30s 持续运行期内由 `3,000 ms` 攀升至 `13,813 ms`（收尾诊断峰值 **`14,625 ms`**，均 **`8,401.6 ms`**）；Host `currentHostStateSeq=4,585` vs Client `clientLastContiguousStateSeq=3,454`（客机落后 `1,131` 帧），Host 触发 `mismatchesDetected=48, repairBatchesSent=17, totalRepairBytesSent=906,376, repairsConverged=4, snapshotFallbacksTriggered=0`；**随后在空闲收尾核查时客机 `clientRttMs` 已自行回落至 `31 ms`**。
    - 内存（工作集）：30s 采样峰值 Host **`6,700.2 MB`** / Client **`7,096.9 MB`**；收尾空闲核查回落至 Host **`4,170.5 MB`** / Client **`4,734.1 MB`**。
    - 报错核验：Host `verseErrors=4`（仅既有 `MO_Grimoire_Vertical` 离线程贴图与 3× `MO_Grimoire*` `PostLoadInit` NRE）、Client `verseErrors=1`（仅既有 `MO_Grimoire_Vertical`）；**`Root_OnGUI_Prefix` 节流、`ComponentFaultKey` 缓存、`SectorIntegrityReconciler` 1Hz 降频与 `GUIContent` 缓存均未产生任何空引用或 UI 显示异常**。
- **离线回归（`20261222-140346-344819Z`）**：
  - **`8/8 PASS`（`1,326 passed, 0 failed`）** — `Command 39`、`Gameplay 51`、`Native 6`、`Mirror 13`、`Net 545`、`Sync 259`、`UiBridgeTools 15`、`Universal 398`（注：网关外层 `320s` 超时退出码 `124`，但 `PASS 1326 passed` 全量落盘并已完成工作台审查）。
- **快速功能抽查（`RimCompatBatchRunner` `ui_explore_start`）**：
  - ⚠️ **`BLOCKED / TIMEOUT`**：`rimbatch/ui_explore_status` 与 `rimbatch/ledger_status` 响应正常（台账保持 `totalEntries=25,074`、`uiEntries=571`、`failingEntries=183`、`desyncEntries=15`、`updatedAtUtc=2026-12-22T13:47:54.8882111Z`），但两次调用 `rimbatch/ui_explore_start`（`skipAlreadyTested=true, detectSyncFaults=true`）均未在 `60s`/`180s` 内返回（客机前台当时叠有 `Debug log` 与 `欢迎使用Achtung!` 弹窗，且未清 GABS attention）；`ui_explore_status` 保持 `idle`、`stepsExecuted=0`、`errorsFound=0`、`syncFaultsFound=0`。
- **双端收尾状态**：Host PID **`88636`**（`Playing`, `4,170.5 MB`）与 Client PID **`49600`**（`Playing`, `isMirrorWorldReady=True`, `rtt=31ms`, `4,734.1 MB`）均稳定在线（`1x`, `163F662A...`）。

### R19 无弹窗纯稳态 FPS 复测与 `ui_explore_start` 批跑补跑（`2026-12-22`，保持在线 `88636` / `49600`，未重启）

- **弹窗清理与 GABS Attention 解除**：
  - 查明上轮 `rimbatch/ui_explore_start` 超时根因为 GABS 挂起未确认的 error attention 项（Host `attn_64` / Client `attn_66`，均为既有 `MO_Grimoire*` 日志），已分别 `games_ack_attention` 解除。
  - **Client `49600`**：前台 `Debug log` 与 `欢迎使用Achtung!` 已关闭，仅保留正常 HUD 组件（`ImmediateWindow` / `Window_ExpandBar` / `MainTabWindow_MiniMap` / `TutorialSkipWindow`）。
  - **Host `88636`**：已通过 `rimui/close_window` 依次关闭 `Dialog_ModFeaturesDismissHelp`、`Dialog_ModFeatures`、`EditWindow_Log`，关闭后仅保留正常 HUD 组件（`ImmediateWindow` / `Window_ExpandBar` / `MainTabWindow_MiniMap`），零遮挡弹窗。
- **25s 纯稳态采样（`13` 帧 / `2s`，`lag=0` 追平态）**：
  - 序列号：`Hseq 76,556 -> 78,500` vs `Cseq 76,556 -> 78,500`（收尾检查 `Hseq=79,410 / Cseq=79,399`，仅差 `11` 帧；采样中 `11/13` 帧 **`lag <= 0`**）。
  - **`clientRttMs`**：稳态 **`15–32 ms`**（全样本 `[141, 63, 15, 32, 31, 31, 15, 15, 93, 1781, 16, 16, 16]`，均值 **`174.2 ms`**，收尾实时 **`16 ms`**，仅单次瞬态尖刺 `1,781 ms` 后立即回落至 `16 ms`）。
  - **工作集内存**：Host **`3,837.3 MB`**（较上轮 `6,700.2 MB` 大幅回落），Client **`4,074.3 MB`**（较上轮 `7,096.9 MB` 大幅回落）。
  - **报错与中继**：双端 `relay=187/0/0` 严格一致；`verseErrors` 零增量（Host 保持 `4`，Client 保持 `1`）。
- **无弹窗纯稳态 FPS / TPS 复测对比**（后台 `PrintWindowFull` 窗口截图核验，全部临时截图 `tmp_r19b_*` / `tmp_r19c_*` / `tmp_r19d_*` 已立即删除）：

| 端别 | 优化前基线（R16 `06E02846...`） | R19 首次实测（含弹窗/追帧） | R19 无弹窗纯稳态（`lag=0`） |
| :--- | :---: | :---: | :---: |
| **Host (`88636`)** | `44 FPS / 59 TPS` | `31 FPS / 53 (60) TPS` | **`61 FPS / 62 (60) TPS`**（`inspect_image` + WinRT OCR 双重确认，较基线 **`+17 FPS / +38.6%`**） |
| **Client (`49600`)** | `15 FPS / 85 TPS` | `19 FPS / 53 (60) TPS` | **`FPS: 2x`（`20–29` 档）/ `TPS: 5x (60)`**（WinRT OCR 仅稳定识别出十位数字 `2` 与 `5`，OpenAI Vision 返回空文本未逐字核出个位，暂未捏造精确个位；距离 `50+ FPS` 目标仍有差距） |

- **`RimCompatBatchRunner` `ui_explore_start` 补跑结果**：
  - ✅ **`PASS`（`ui_20261222_141709_client`，`1.26s`）**：`skipAlreadyTested=true, detectSyncFaults=true`，`stepsExecuted=7`（`skippedDedup=56`, `mainTabsVisited=1`, `windowsVisited=3`, `gizmosVisited=3`, `novelWindowTypesSeen=5`, `tier0Count=1`, `tier2Count=6`），**`errorsFound=0, syncFaultsFound=0, worldResyncResets=0, harnessGapFaults=0, uniqueRootCauses=0`**（`fieldDriftCount=1`, `filteredNoSideEffectCount=3`）。
  - **`ledger_status` 增量**：`totalEntries` `25,074 -> 25,080`（**`+6`**），`clientCoveredEntries` `25,071 -> 25,077`（**`+6`**），`uiEntries` `571 -> 577`（**`+6`**），**`failingEntries` `183 -> 182`（`-1`）**，`desyncEntries` 保持 `15`（`+0`），`updatedAtUtc=2026-12-22T14:17:10.9618482Z`。
- **当前在线状态**：Host PID **`88636`**（`Playing`, 无弹窗, `3,837.3 MB`）与 Client PID **`49600`**（`Playing`, 无弹窗, `isMirrorWorldReady=True`, `rtt=16ms`, `4,074.3 MB`）均稳定在线（`1x`, `163F662A...`）。

## 十二、R20 收尾验证、双组件统一部署、自动清弹窗与低分辨率对比实测（`2026-12-22`，`B8285180...` + `6831E001...`，Host PID `63848` / Client PID `87388`）

- **1. 测试契约修复与 `Universal` 全绿**：
  - 核查 `D:\rimmod\RimStream\Source\Sync\MapDrawRelay.cs` 按需 lazy-patch 逻辑（`Install` 不挂 `Graphics.DrawMeshCore`、`EnsureDrawPatched` 在活跃 `scope.Owner != 0` 挂载、`UnpatchDrawIfIdle` 超 2000ms 卸载、`ResetResources` 主线程清理），**未发现代码缺陷，零改动 `Source/`**（未触碰 `GiantCreatureFramework` 与全局玩家 `ModsConfig.xml` / `Prefs.xml`）。
  - 更新 `D:\rimmod\RimStream\Tests\Universal\MapDrawChecks.cs` 的 `MapDraw_Real17HooksAndNativePassthrough`（精确校验 `Observe` 前缀而非同 `harmony.Id` 的 `CountSubmission` 测试前缀）。
  - 重跑 `UniversalChecks.csproj`（`Release`）：**`399 passed, 0 failed`**（含 `MapDraw_Real17HooksAndNativePassthrough` PASS）。
- **2. 统一部署窗口（双组件同批部署并校验一致）**：
  - 旧进程 `rimstream-host (88636)` / `rimstream-client (49600)` 已通过 GABS 干净停止（`0` 残留）。
  - **`RimCoop.dll`**：经 `rimdeploy.py plan` + `apply --confirm 59993402439a47f3236b97ea4516edc4a12ac1536aa0902a923458b1fde1095b` 提交（`state: committed`, `candidateSHA256: 88bcfbbca62ab1a31991ed9f556a10bcfedd12ff67ac198e45e14cd68be2738a`, `12` 文件），仓库 `1.7\Assemblies\RimCoop.dll` 与 Steam Mods 独立副本 SHA-256 严格一致：**`3,042,816 B`** / **`B8285180F889AB2F4944D2F1B205013E7F6C0E32B733DEFB302691E1AA0A967B`**。
  - **`RimCompatBatchRunner.dll`**：`dotnet build -c Release --disable-build-servers -warnaserror`（`0W/0E`, `2.94s`），构建输出与 Steam `BridgeTools\RimCompatBatchRunner\RimCompatBatchRunner.dll` 严格一致：**`280,576 B`** / **`6831E001690AD36F9796E9E7A9DA27E534397466140E822FBC1D337563FCF300`**；`state\popup_whitelist.json` 已就位。
- **3. 重启双端 + 新组件自动清弹窗**：
  - 通过 GABS 拉起 **Host PID `63848`**（`27481` / GABP `59440`）与 **Client PID `87388`**（`27482` / GABP `64797`），双端均发现 **`258` 工具**（较 R19 新增 `rimbatch/popup_status` 与 `rimbatch/dismiss_popups`），载入 `coop_safe_latest.rws`（`570` mods, `hostEpoch=1797950746659`）后客机立即达成 `isMirrorWorldReady=True, rtt=16ms`。
  - 确认 GABS attention（Host `attn_61` / Client `attn_66`，均为既有 `MO_Grimoire*`）后调用 **`rimbatch/dismiss_popups`**：
    - **Host**：`63ms` 关闭 3 个阻塞窗（`Dialog_ModFeatures` `欢迎使用Achtung!`、`Dialog_ModFeaturesDismissHelp`、`EditWindow_Log` `Debug log`），`SkippedProtectedCount=2`。
    - **Client**：`44ms` 关闭同款 3 个阻塞窗，`SkippedProtectedCount=2`。
  - 所有临时截图（`tmp_r20_*.png`）已于核验后立即删除。
- **4. R16 → R19 → R20 同口径无弹窗稳态 `1x` FPS/TPS 对比（`.verify` `Prefs.xml` `1265×720` / 150% DPI 物理 `1920×1136`）**：

| 版本 / 状态 | Host FPS / TPS | Client FPS / TPS | 客机较 R16 变化 | 距 `50+ FPS` 目标差距 |
| :--- | :---: | :---: | :---: | :---: |
| **R16 基线**（`06E02846...`） | `44 FPS / 59 TPS` | **`15 FPS / 85 TPS`** | — | `-35 FPS` |
| **R19 首次（含弹窗）**（`163F662A...`） | `31 FPS / 53 (60) TPS` | `19 FPS / 53 (60) TPS` | `+4 FPS (+26.7%)` | `-31 FPS` |
| **R19 无弹窗稳态（`lag=0`）**（`163F662A...`） | `61 FPS / 62 (60) TPS` | `20–29 FPS / 5x (60) TPS` | `+5..14 FPS` | `-21..-30 FPS` |
| **R20 无弹窗稳态（`1280×720` 逻辑）**（`B8285180...`） | **`60 FPS / 60 (60) TPS`** | **`33 FPS / 69 (60) TPS`** | **`+18 FPS (+120.0%)`** | **`-17 FPS`** |

  - **R20 `1280×720` 24s 稳态明细（`11` 帧 / `2s`）**：`RTT` min `16ms` / avg **`71.1ms`** / max `282ms` / last **`31ms`**；`lag` `10/11` 帧 `<=0`（min `-4`, max `79`, last **`-3`**）；`relay=187/0/0` 双端一致；`verseErrors` 零增量（Host `4` / Client `1`）；Host WS `6,154.0 MB` / PM `10,520.6 MB` / CPU `808.33s`（`+25.92s`, `~108%` 1-core）；Client WS `6,727.5 MB` / PM `10,451.2 MB` / CPU `743.39s`（`+28.36s`, `~118%` 1-core）；GPU **`37%`** / VRAM **`7,455 / 8,188 MiB`**（`8 GB` 显存占 `91.0%`）。
- **5. 低分辨率对比实测（Win32 `SetWindowPos` 热缩放，未改 `Prefs.xml` 或存档，测后已恢复 `1280×720`）**：

| 窗口配置 | Host WS / PM / dCPU | Client WS / PM / dCPU | GPU 占用 / VRAM | RTT | 关键观察 |
| :--- | :---: | :---: | :---: | :---: | :--- |
| **基线：双端 `1920×1136` 物理（`1280×720` 逻辑）** | `6,154.0 MB` / `10,520.6 MB` / `108%` 1-core | `6,727.5 MB` / `10,451.2 MB` / `118%` 1-core | **`37%`** / `7,455 MiB` | avg `71.1ms` (`16–282`, last `31`) | Client `33 FPS / 69 (60) TPS`；Host `60 FPS / 60 (60) TPS` |
| **仅降客机：`960×540` 逻辑（`1440×810` 物理）** | `6,238.2 MB` / `10,558.9 MB` / `91%` 1-core | `6,714.9 MB` / `10,419.1 MB` / `102%` 1-core | **`37%`** / `7,372 MiB`（`-83 MiB`） | avg `221.7ms` (`16–1204`, last `16`) | GPU 占用未降；因 `Prefs.xml` 仍为 `1265×720`，右侧 UI/FPS 覆盖层被裁切 |
| **双端同降：双端 `960×540` 逻辑** | **`3,714.6 MB`**（`-39.6%`） / `10,563.7 MB` / **`53%`** 1-core | **`3,798.0 MB`**（`-43.5%`） / `10,397.0 MB` / **`76%`** 1-core | **`5%`**（`-32 pp`） / `7,533 MiB` | `860 -> 16ms` | 双端 WS 合计释放 **`~5.37 GB`**，GPU 占用骤降至 `5%`，单核 CPU 明显下降；VRAM 仍由 570 Mod 贴图图集主导（`~7.5 GB`） |

- **当前收尾状态**：双端窗口已恢复 `1280×720` 逻辑（`1920×1136` 物理）并保持在线（Host PID **`63848`** / Client PID **`87388`**, `isMirrorWorldReady=True`, `1x`, `B8285180...`）。

## 十三、R21 `Docs\task\` 新增/待补测项在线实机补跑回执（`2026-12-22`，`B8285180...` + `6831E001...`，Host PID `63848` / Client PID `87388`）

- **约束核验**：纯测试与文档回填；未改源码、未重启/杀进程、未触碰 `D:\rimmod\GiantCreatureFramework` 与全局玩家 `ModsConfig.xml`；双端 DLL 哈希复核一致（`RimCoop.dll` `B8285180...`、`RimCompatBatchRunner.dll` `6831E001...`）；双端 `258` GABS 工具 + `33` RimCoop Agent MCP 工具在线。
- **运行态发现（阻塞根因）**：测试期间 Host（`63848`, `tick=3566308`）处于 **`paused=true, pausedReason="long_event"`**（`blockingDialogs=[]`、`bufferedJournalFrames=0`），导致 `control_time(set_speed, Normal)` 后仍无法推进常规完整性探测与重连快照收尾；严禁重启约束下未强杀恢复。

| 用例 / 项目 | 结论 | 关键实测证据 |
| :--- | :---: | :--- |
| **`R2-ENV-03` (`Gizmo_Slider` 候选)** | **`BLOCKED`** | Client `test_fault_harness(slider_candidates)` 返回 `mapId=0, count=0, candidates=[]`（当前地图无滑条候选）。 |
| **`ARCH-REV-QA-05` (`dismiss_popups` + `ui_explore_start`)** | **`PASS`** | `dismiss_popups`: Host `45ms`（`ClosedCount=0, SkippedProtectedCount=3`）/ Client `40ms`（`ClosedCount=0, SkippedProtectedCount=3`）。`r21_ui_client` `completed`（`1.74s`, `stepsExecuted=8, skippedDedup=58, windowsVisited=3, gizmosVisited=3, floatMenusVisited=2, errorsFound=0, syncFaultsFound=0, worldResyncResets=0`）。台账：`totalEntries 25,080 -> 25,088 (+8)`、`uiEntries 577 -> 585 (+8)`、`clientCoveredEntries 25,077 -> 25,085 (+8)`、`failingEntries=182 (+0)`、`desyncEntries=15 (+0)`。 |
| **`UL-QA-03` (`Inspect mod capabilities`)** | **`PARTIAL`** | Client 执行 `Actions\Inspect mod capabilities` 成功打开只读窗 `RimCoop.UI.Dialog_ModCapabilities`（`0` 新增错误、`0` 故障、Host `WindowStack` 干净，`42ms` 正常关闭）；窗内搜索/筛选/复制控件因 `rimui/interact_custom_window_gui` 等待 `GuiActionDriverWindow` OnGUI 超时（6s）且 Vision 后端返回空文本，交互细项暂未实证。 |
| **`T3-01` (`pawn_inventory` 偏差注入收敛)** | **`PARTIAL / BLOCKED`** | 成功注入 Client `Ratkin 881` 移除 `MealSimple (746169)`（`digestChangedOnClient=true`）；重连追赶日志中 Host 已精确检出 **`881:PawnHoldingDrift`**，但因 Host 停在 `long_event` 暂停态，30s 观察窗内 `probes+=0, dconv=0, dfb=0` 未能完成在线收敛计次。 |
| **`T3-03` (`component_ongui` 熔断补测)** | **`PARTIAL`** | 依次武装 `<AUTO>/Verse.LavaFXComponent`、`RimTalk.UI.Overlay`、`RimIris.RimIris_MapComponent`、`Axolotl.EventExpand.Window_ExpandBar`、`DubsMintMinimap.MainTabWindow_MiniMap`（`throwCount=3, persistent=true`），均安全挂载并清零（`armedFaultHooks=[]`, `activeIsolatedFaultCount=0`），但当前视图下 2.5s 内均 `triggeredCount=0`（未命中每帧实际走 `ComponentOnGUI` 的组件）。 |
| **`ARCH-REV-QA-03` (`missing_thing` + `comp_ref`)** | **`PARTIAL / BLOCKED`** | 成功同批注入 `RF_SapphireRing 2346`（`missing_thing`）与 `Wall 2427`（`comp_ref`, `CompMeditationFocus.lastUser -> 2204`）；Host 重连追赶日志已精确检出 **`2346:MissingOnClient`** 与 **`2427:ReferenceDrift`**，但受 Host `long_event` 暂停态影响，`probes+=0, dconv=0, dfb=0` 未完成在线一步自愈计次。 |
| **`ARCH-REV-QA-02` (连续开关窗口 / `WindowSettlementSession`)** | **`PARTIAL`** | Client 连续开关 `Dialog_ModCapabilities` **`20/20` 打开、`20/20` 关闭**（`83.54s`，未卡死 16 窗上限）；当前地图无已注册 `WindowSettlementSession` 抽奖/结算受管窗口，故普通 `MouseDown` 透传与 `ActiveHostSessionCount` 回落待有受管窗口场景补测。 |
| **`R2-BUG-02` (`T2-03` 双路径重连)** | **`FAIL`** | Path 1（`stop_session` + `3s` + `join_room`）：票据保留（`hasResumableClientTicket=true, seq=80636`），`resumeOffersEvaluated=1, resumeFallbackCount=1, lastFallbackReason="PendingOperationsAtDisconnect"`（`62.7s` 未置 `ready=True`）。Path 2（`drop_client_socket`, `resumeKey=35b594b694834a24894f2ffae29b5e4e`）：`resumeOffersEvaluated=2, resumeFallbackCount=2, lastFallbackReason="PostCatchupIntegrityMismatch"`，仍命中与 R18 完全一致的 **`873/877/881/885/889`**（`CompRunAndGun._disabled=T/F, _isEnabled=T, CompTaoist.*, CompPawnOriginalMap.OriginMap=null`）及 **`280947`**（`CompForbiddable.forbiddenInt=F, CompRottable.disabled=F, CompHandlerSettings.*, CompAbilities.currentlyCasting=null`），另精确检出本轮注入的 `881:PawnHoldingDrift`、`2346:MissingOnClient`、`2427:ReferenceDrift`。 |
| **`R3-QA-05` (未就绪态 `MainTabWindow` 防护)** | **`PASS`** | 在 Client `isMirrorWorldReady=False` 期间尝试打开 `RimWorld.MainTabWindow_Work`，防护生效（`mainTabOpen=false, anyWindowAbsorbingAllInput=false, currentWindowGetsInput=true`），**`0` 新增 `PostOpen` NRE**，无输入锁死。 |
| **`ARCH-REV-QA-04` (UTF-8 中文昵称 63B 边界 & 二次 `Reverify`)** | **`PASS` (UTF-8)** / **`BLOCKED` (二次 `Reverify`)** | 使用 21 个汉字（精确 `63 B` UTF-8）`"一二三四五六七八九十甲乙丙丁戊己庚辛壬癸子"` 进房，Host 与 Client 双端名册均完整显示无截断；二次 `Reverify` 轮次隔离因 Host `long_event` 与 `PostCatchupIntegrityMismatch` 回退未走完整无重载二次对账。 |

- **收尾核查**：临时截图已 100% 清理（`LEFTOVER tmp_r21 files: []`）；双端 `dismiss_popups` 已清理收尾弹窗（Client 关闭 `EditWindow_Log` `closed=1, skipped=3`）；双端 **`relay=187/0/0`**、**`task3Faults=0`**、`Host verseErrors=4 / verseWarnings=248`、`Client verseErrors=2 / verseWarnings=90`、`snapshotFallbacksTriggered=0`；**注**：受 Host `long_event` 暂停态影响，收尾时 Client 停留在 `isMirrorWorldReady=False, isMirrorWorldLoading=False, clientRttMs=16ms`（未越权重启/杀进程）。




## 十四、R22 告警闭环恢复与 `RimCompatBatchRunner` 离主线程缺陷记录（`2026-12-22`，Host PID `63848` / Client PID `87388`）

- **约束核验**：纯测试、恢复与文档回填；未改源码、未重启/杀进程、未触碰 `D:\rimmod\GiantCreatureFramework` 与全局玩家 `ModsConfig.xml`。
- **缺陷记录 — `BATCH-OFFTHREAD-01`（`RimCompatBatchRunner` `useRuntimeSandbox=true` 秒挂）**：
  - **复现批次**：`runId="batch_20261222_154211_host"`（参数：`skipAlreadyTested=true`, `detectSyncFaults=true`, `autoClosePopups=true`, 默认 `useRuntimeSandbox=true`）
  - **现象**：启动返回 `state="running"`（`queuedToExecute=47`, `skippedAlreadyTested=18077`, `totalPlanned=18124`）后，**`0.17s`** 内转为 **`state="failed"`**（`executed=0`）。
  - **精确报错**：`fatalError: "Exception: Accessing map pawns off main thread - this is never allowed due to list pooling and will result in modification exceptions elsewhere in code."`
  - **日志/快照路径**：`D:\Temp\rimbatch\batch_20261222_154211_host.failures.jsonl` / `D:\Temp\rimbatch\batch_20261222_154211_host.snapshot.json`
  - **临时规避（未改源码）**：显式传入 `useRuntimeSandbox=false` 后可正常运行并推进（`batch_20261222_154411_host` `1.91s` 完成 47 条历史失败重跑；`batch_20261222_154649_host` 启动全量 `18,124` 用例持续运行态）。
- **闭环恢复执行记录**：
  1. 确认并清除 Host `63848` 挂起的 GABS attention `attn_239`（`Mechhive assembler failed to get threat points from site`）。
  2. 恢复 Host 到 **`1x (Normal)`**（`paused=false`, `timeSpeed="Normal"`, `longEventPending=false`）。
  3. 双端调用 `rimbatch/dismiss_popups`（Host 关闭 `LudeonTK.EditWindow_Log` ×1；Client `ClosedCount=0`）。
  4. 启动 `rimbatch/start`（`useRuntimeSandbox=false`, `skipAlreadyTested=false`, `detectSyncFaults=true`, `autoClosePopups=true`, `resetLedger=false`），`runId="batch_20261222_154649_host"`，持续运行验证通过（`+5s`: `2,592 / 18,124`；`+18s`: `4,576 / 18,124`）。

- **`batch_20261222_154649_host` 收尾摘要（`100%`，`18,124 / 18,124`）**：
  - `passed=16,571` | `failed=1,318` | `skipped=644` | **`syncFaultsFound=30`** | `harnessGapFaults=409` | `timeouts=0`
  - 日志：`D:\Temp\rimbatch\batch_20261222_154649_host.failures.jsonl`（`1,331` 行）；`compat_ledger.json` 中 `desyncEntries: 15 -> 424`、`failingEntries: 182 -> 1,471`、`hostCoveredEntries: 24,631 -> 25,040`。
  - **`deltaSyncFaults>0` 记录**：`9` 条（`sum(deltaSyncFaults)=30`）；按 `culpritFrame` Top 根因：
    - `24` × `RimWorldWaylith.Bootstrap+<>c__DisplayClass22_0.<Initialize>b__5() [0x0]`（样本 `batch:harness_gap:slice_3520`）
    - `3` × `Verse.CompColorable.Initialize(CompProperties props) [0x0]`（样本 `buildings:ludeon.rimworld.odyssey:AncientSealedCrate`）
    - `3` × `HaulExplicitly.Patch.Thing_GetGizmos_Patch.AddHaulExplicitlyGizmos(IEnumerable`1 gizmos, Thing __instance)+MoveNext()`（样本 `buildings:rka.ratkinalchemy:RKA_SummonNecromancyBook`）
  - Top `syncFaultMessages`：
    - `2` × `[verse-sync] [RimCoop.Mirror] Peer 8 falling back to full world snapshot (TransportSendFailed).`
    - `2` × `[verse-sync] [RimCoop.Mirror] Peer 9 falling back to full world snapshot (HistoryGapOrBaselineInvalid).`
    - `2` × `[verse-sync] [RimCoop.Mirror] Peer 10 falling back to full world snapshot (HistoryGapOrBaselineInvalid).`
    - `1` × `[verse-sync] [RimCoop.Mirror] Peer 6 falling back to full world snapshot (TransportSendFailed).`
    - `1` × `[engine-sync] [RimCoop.Mirror] Peer 6 falling back to full world snapshot (TransportSendFailed).`
- **后续持续运行接续**：
  - Host `63848` 因 `OverlayDrawer.DrawAllOverlays()` 每帧抛 NRE 触发 GABS attention 高频积压（已 ack `attn_256..attn_4907` 仍持续新增）；已清理 Client `87388` 弹窗并在 Client 端拉起 **`rimbatch/ui_explore_start`**（`runId="ui_20261222_154957_client"`, `skipAlreadyTested=false`, `detectSyncFaults=true`, `autoClosePopups=true`）。

### `batch_20261222_161516_client` 中断缺陷记录 — `BATCH-AVE-01`（`hailuan.fleshhive` / `RuntimeSandboxBuilder.IsCellSafe`）
- **中断位置**：`executed=10,848 / 18,124`（`59.85%`, `elapsedSeconds=35.05`, `passed=10,574`, `failed=57`, `skipped=218`, `syncFaultsFound=0`, `harnessGapFaults=1`）
- **最终状态**：`state="failed"`，`fatalError="NullReferenceException: Object reference not set to an instance of an object."`，`currentCaseId="items:hailuan.fleshhive:FH_FleshSymbiosisSerum"`，`snapshotPath` 未落盘（`MISSING`）。
- **中断前连续 3 条 `AccessViolationException`（`idx=10845..10847`，均属 `hailuan.fleshhive`）**：
  - `idx=10845`: `items:hailuan.fleshhive:FH_FleshCarapace`
  - `idx=10846`: `items:hailuan.fleshhive:FH_FleshSymbiosisModule`
  - `idx=10847`: `items:hailuan.fleshhive:FH_FleshSymbiosisSerum`
  - 精确堆栈：
    ```text
System.AccessViolationException: Attempted to read or write protected memory. This is often an indication that other memory is corrupt.
[Ref 8459F9BC]
   at RimCompatBatchRunner.RuntimeSandboxBuilder.IsCellSafe(Map map, IntVec3 cell, IntVec2 size, ThingDef def) in RimCompatBatchRunner.dll:token 0x600043c+0x9
   at RimCompatBatchRunner.RuntimeSandboxBuilder.FindOpenRectCell(Map map, IntVec2 size, Int32 maxRadius, ThingDef def) in RimCompatBatchRunner.dll:token 0x600043b+0xbf
   at RimCompatBatchRunner.RuntimeSandboxBuilder.FindSafeCellForDef(Map map, ThingDef def, Boolean useSandbox) in RimCompatBatchRunner.dll:token 0x6000435+0x89
   at RimCompatBatchRunner.CompatCaseExecutor.ExerciseThingDef(BatchCaseDescriptor item, Map map, Boolean allowSpawn, Boolean useSandbox, Thing& trackedThing, Boolean& trackedSpawned) in RimCompatBatchRunner.dll:token 0x6000167+0x8f
   at RimCompatBatchRunner.CompatCaseExecutor.Execute(BatchCaseDescriptor item, BatchRunConfig config) in RimCompatBatchRun
    ```
- **日志路径**：`D:\Temp\rimbatch\batch_20261222_161516_client.failures.jsonl`（`57` 行）
- **`BATCH-OFFTHREAD-01` 与 `BATCH-AVE-01` 源码修复与编译回执（`2026-12-23`，`D:\rimmod\rimdevtools\bridge-tools\RimCompatBatchRunner`）**：
  1. **`BATCH-OFFTHREAD-01`**：移除 `CompatBatchEngine.RunBatchAsync` 在 `ctx.MainThread.InvokeAsync` 之前于后台线程直接调用 `EnsureStandardRoom(map)` 的离线程初始化，改为在主线程切片内按 `Verse.UnityData.IsInMainThread` 门控惰性预热沙盒。
  2. **`BATCH-AVE-01`**：新增 `RuntimeSandboxBuilder.IsMapLiveAndGridSafe(map)`（统一核验 `!map.Disposed`、`IsInMainThread`、`!LongEventHandler.AnyEventNowOrWaiting`、`Scribe.mode == LoadSaveMode.Inactive`、`ProgramState.Playing` 及 `fogGrid`/`pathGrid`/`thingGrid`/`terrainGrid` 存活），防止客机镜像重载释放 `FogGrid`/`PathGrid` 非托管 `NativeArray` 期间访问已释放内存触发 `AccessViolationException`；切片中途若检测到 `LongEvent`/地图销毁立即安全截断并按实际已完成条数推进 `idx += slicePack.Results.Count`，同时为 `TryCleanup` 增加异常保护并在 `catch (Exception)` 补齐 `ExportSnapshot` 落盘。
  3. **编译产物**：`dotnet build -c Release -warnaserror --disable-build-servers -p:UseSharedCompilation=false -p:SkipDeployToRimWorld=true` **`0W / 0E`**，产物 `bin\Release\RimCompatBatchRunner.dll` SHA-256 **`8B158D29286EEDC366B8BD69702042CFAA965086C815B2E57DD6EA6F1159CB98`**（待当前在线实机 `RimWorldWin64` 会话退出释放文件锁后自动覆盖部署至 `BridgeTools\RimCompatBatchRunner\`）。

### `batch_20261222_173037_host` 全量批跑完成与新增 `sync_fault`（`16 → 18`）记录（`2026-12-23`）
- **部署校验**：`D:\Steam\steamapps\common\RimWorld\BridgeTools\RimCompatBatchRunner\RimCompatBatchRunner.dll`（`281,600 B`，SHA-256 `8B158D29286EEDC366B8BD69702042CFAA965086C815B2E57DD6EA6F1159CB98`）；Host PID `89612` / Client PID `77020`。
- **增量验证（`batch_20261222_172902_host`，`skipAlreadyTested=true`）**：`922` 例 / `16.07s`（`57.4 cases/s`），`passed=876`、`failed=46`、`harnessGapFaults=0`、`syncFaultsFound=0`、`timeouts=0`。
- **全量摘要（`batch_20261222_173037_host`，`skipAlreadyTested=false`，刷盘 `2026-12-22T17:31:55.6389357Z`）**：
  - `snapshot.json`：`executed=18,124 / 18,124`、`passed=17,445`、`failed=51`（`error=46`, `fail=2`, `sync_fault=3`）、`skipped=630`、`timeouts=0`、`uniqueRootCauses=17`、`checkpoints=231`、`finalState.combinedHash=94DBD9A2293C0C02`（`tick=3506309`）。
  - 台账（`compat_ledger_summary.md`）：Total **`25,668`**（Host `25,040` / Client `25,256` / Dual-End `24,628`）；`pass=24,444`、`skip=630`、`fail=518`、`error=56`、**`sync_fault=18`**（`+2`）、`world_resync_reset=2`。
  - 日志：`D:\Temp\rimbatch\batch_20261222_173037_host.failures.jsonl`、`D:\Temp\rimbatch\batch_20261222_173037_host.snapshot.json`。
- **新增 `sync_fault`（`16 → 18`）精确条目与根因**：
  1. `buildings:ludeon.rimworld.odyssey:AncientGravReactor`（`index=4422`，`fingerprint=rc_D65B69AD771B0B32`，`deltaSyncFaults=6`，`deltaWarnings=4`，`hostHash=451FB402AF674CD2` / `clientHash=E40B7EAE6535C6E9`）
     - `culpritFrame`: `RimCoop.Sync.WorldEventSync.Broadcast(WorldEventMessage& msg) [0xF]`
     - 消息：`[RimCoop.Fault/TransportSend/CRITICAL] HostSyncPublisher.FlushThingSpawns.Send (#1): fault (id=755304,map=0,peers=1)` / `(#2): fault (id=755305,map=0,peers=1)`
     - 堆栈链路：`SafeCleanupThing -> Verse.Building.Destroy -> CompHackable.PostDestroy -> LetterStack.ReceiveLetter -> WorldEventSync.LetterStack_ReceiveLetter_Postfix -> Broadcast -> HostSyncPublisher.FlushPendingLifecycleBeforeWorldEvent`
  2. `buildings:ludeon.rimworld.odyssey:AncientSealedContainer`（`index=4441`，`fingerprint=rc_589D83AE987E04B`，`deltaSyncFaults=6`，`deltaWarnings=10`，`hostHash=AFB68459E6CDA170` / `clientHash=DC77F9F1FEA14DC3`）
     - `culpritFrame`: `Verse.CompColorable.Initialize(CompProperties props) [0x0]`
     - 消息：`[RimCoop.Fault/TransportSend/CRITICAL] ColonyStateSync.BroadcastColonyState.UniversalMethodRelay (#1): fault (TrySendToPeer=false,peer=1,map=0)` / `(#2): fault (TrySendToPeer=false,peer=1,map=0)`
     - 堆栈链路：`PawnRelationWorker_Sibling.GenerateParent -> PawnGenerator.GeneratePawn -> PawnApparelGenerator.GenerateStartingApparelFor -> ThingMaker.MakeThing -> CompColorable.Initialize -> SetColor -> ColonyStateSync.BroadcastColonyState.UniversalMethodRelay`
  3. 伴生切片间 `sync_fault`：`batch:harness_gap:slice_4448`（`index=4448`，`fingerprint=rc_5FF8F583F07F8CB5`，`deltaSyncFaults=3`，`deltaWarnings=39`）
     - 消息：`[RimCoop.Mirror] Peer 2 falling back to full world snapshot (TransportSendFailed).`
     - `culpritFrame`: `RimCoop.Sync.ShortDisconnectReplayService.HandlePacketOnHost(...) [0x378]` -> `RejectAndFallback`
- **其他 `harness_gap`**：`batch:harness_gap:slice_4256`（`index=4256`，`fingerprint=rc_40F628F7A9BA29BA`，`Trying to get duration of a permanent condition.`，`HostSyncPublisher.ComputeConditionsSignature`）。

### `ui_20261222_175327_client`（新版 BFS P0+P1，`2404B34D`）完成汇总与新增 `sync_fault`（`16 → 21`）（`2026-12-23`）
- **部署校验**：`RimCompatBatchRunner.dll`（`294,912 B`，SHA-256 `2404B34D80CB34C80C2D6C89F476323070166F51DBF375845A19E527AF9392D4`）；Host PID `67820` / Client PID `82844`。
- **UI BFS 最终摘要（`D:\Temp\rimbatch\ui_20261222_175327_client.ui.snapshot.json`，`2026-12-22T17:54:08.7398477Z`）**：
  - `stepsExecuted=250`（`tier0=166` / `tier1=60` / `tier2=24`）、`novelWindowTypesSeen=40`、`filteredNoSideEffectCount=17`
  - 新增分类覆盖：`ui:bill=28`（`1` fail）、`ui:designator=39`（`1` fail）、`ui:floatmenu=28`、`ui:gizmo=354`、`ui:itab=99`、`ui:maintab=192`、`ui:window=249`、`ui:harness_gap=16`
  - 计数：`errorsFound=5`、`syncFaultsFound=27`、`harnessGapFaults=3`、`worldResyncResets=0`、`delayedDiffCount=62`、`fieldDriftCount=42`、`defCountDiffEvents=0`
- **台账刷新（`compat_ledger_summary.md`，UTC `2026-12-22T17:54:14.9954959Z`）**：
  - Total **`37,666`**（较 `37,428` **`+238`**）；Host `36,800` / Client `25,494` / Dual-End `24,628`
  - `pass=35,869`、`skip=1,245`、`fail=430`、`error=99`、**`sync_fault=21`（`+5`）**、`world_resync_reset=2`
- **新增 5 条 `sync_fault`（全部同根因指纹 `rc_749A1080D187A76B`：`RimCoop.Sync.MirrorSyncRuntime.OnHostPacketReceived [0x51]` → `HandleStateIntegrityOnHost [0xBD]`，`ComponentValueDrift` 非收敛抑制 600s）**：
  1. `desync|client|ui:harness_gap:before_step_125`（`ui:harness_gap`，`deltaSyncFaults=6`）：`thingId=873`/`877`（`def=Ratkin`，含 `CompRunAndGun`/`CompTaoist`/`CompSidearmMemory`/`FacialAnimationControllerComp` 等）
  2. `ui|designator|Assembly-CSharp|Security:Designator_Deconstruct:拆除|uistruct_9A63FCFEB40051F9`（`ui:designator`，`deltaSyncFaults=12`）：`thingId=881`/`885`（`def=Ratkin`）及 `thingId=287436`/`740349`（`def=Corpse_Human`，`CompHandlerSettings`/`CompAbilities`/`CompManaCast`/`CompAC_WetWeapon` 等）
  3. `desync|client|ui:harness_gap:before_step_129`（`ui:harness_gap`，`deltaSyncFaults=3`）：`thingId=740675`（`def=Corpse_Human`）
  4. `ui|bill|vanillaexpanded.vfecore|Stone_Campfire:existing:Make_Pemmican|uisig_4BA228741A7B0373`（`ui:bill`，`deltaSyncFaults=3`，触发对象 `bill:Stone_Campfire@Stone_Campfire268986#existing:Bill_Make_Pemmican_68284`）：`thingId=280947`（`def=Corpse_Human`）
  5. `desync|client|ui:harness_gap:before_step_210`（`ui:harness_gap`，`deltaSyncFaults=3`）：`thingId=740438`（`def=Corpse_Human`）
  - 共同堆栈：
    ```text
at RimCoop.Sync.MirrorSyncRuntime.HandleStateIntegrityOnHost(AuthenticatedPeer peer, ReadOnlySpan`1 payload) [0xBD]
at RimCoop.Sync.MirrorSyncRuntime.OnHostPacketReceived(AuthenticatedPeer peer, IncomingPacket packet) [0x51]
at RimCoop.Core.RimCoopSession.OnHostPacketReceived(AuthenticatedPeer peer, IncomingPacket packet) [0x80]
at RimCoop.Net.HostHandshakeCoordinator.HandlePacket(StreamHostServer server, IncomingPacket packet, Int64 nowMs) [0x139]
at RimCoop.Net.HostHandshakeCoordinator.Pump(StreamHostServer server, Int64 nowMs, Int32 maxPackets) [0x47]
    ```
  - 日志：`D:\Temp\rimbatch\ui_20261222_175327_client.ui.failures.jsonl`。

### `batch_20261222_181252_host` 紧急排查 — **`TransportShip.Tick()` NRE 风暴**（`pass -2,050`, `sync_fault 21→26`）（`2026-12-23`）
- **摘要**（`D:\Temp\rimbatch\batch_20261222_181252_host.snapshot.json`，UTC `2026-12-22T18:15:19.2215741Z`）：
  - `deepProbe=true`、`executed=18,124 / 18,124`、`passed=15,374`、**`failed=2,133`**（`fail=2,080`, `error=48`, `sync_fault=5`）、`skipped=631`、`timeouts=0`、`uniqueRootCauses=25`
  - 台账（`compat_ledger_summary.md`）：Total **`38,189`**（`pass=34,339`, `fail=2,477`, `skip=1,245`, `error=100`, **`sync_fault=26`**, `world_resync_reset=2`）；`hediffs` 失败暴增至 **`2,075`**。
- **Top 5 根因聚合（非 `OverlayDrawer` 风暴）**：
  1. **`rc_BA24AFC94DDE7AA8`（`1,759` 例，`fail`）**：`RimWorld.TransportShip.Tick() [token 0x6009502+0x42]` ← `Verse.TickManager.DoSingleTick() [0x2ea]`（样本 `idx=8064`, `hediffs:hentailoliteam.axolotl:Axolotl_BodyRepair`）— 脏 `TransportShip` 残留导致每个 tick 抛 NRE。
  2. **`rc_20D341E471D65AAF`（`300` 例，`fail`）**：`RimWorld.TransportShip.Dispose() [token 0x600950e+0xd]` ← `TransportShip.Tick()` ← `DoSingleTick()`（样本 `idx=7757`, `hediffs:amegakull.amertknmid:RatkinMedieval_Aksor_Ame`）— 同源脏 `TransportShip` 风暴（两者合计 **`2,059`** 例，直接造成 `pass -2,050`）。
  3. **`rc_5652DEA040975CB4`（`19` 例，`error`）**：`HaulExplicitly.Patch.Thing_GetGizmos_Patch.AddHaulExplicitlyGizmos` NRE（已知 mod）。
  4. **`rc_EFB97E13EFDDD4A8`（`14` 例，`error`）**：`VFEProps.Building_SubstractsSilver.GetSilverCost()` InvalidOperationException（已知 mod）。
  5. **`rc_746FDC20BD937C60`（`11` 例，`fail`）**：`Verse.Scribe_Collections.Look`（`Using Scribe_Values with a Thing reference implanter`）。
- **新增 5 条 `sync_fault`（`21 → 26`）精确条目与堆栈**：
  1. `batch:harness_gap:slice_3424`（`idx=3424`, `rc_749A1080D187A76B`, `deltaSyncFaults=3`）：`MirrorSyncRuntime.OnHostPacketReceived -> HandleStateIntegrityOnHost`，`peer 1` `ComponentValueDrift`（`thingId=750550`, `def=Ratkin`）抑制 600s。
  2. `buildings:ludeon.rimworld.odyssey:AncientGravReactor`（`idx=4422`, `deep_probe`, `rc_D65B69AD771B0B32`, `deltaSyncFaults=6`）：`WorldEventSync.Broadcast` → `HostSyncPublisher.FlushThingSpawns.Send` fault（`id=757174/757175, map=0, peers=1`）。
  3. `buildings:ludeon.rimworld.odyssey:AncientSealedContainer`（`idx=4441`, `deep_probe`, `rc_589D83AE987E04B`, `deltaSyncFaults=6`）：`CompColorable.Initialize -> SetColor -> ColonyStateSync.BroadcastColonyState.UniversalMethodRelay`（`TrySendToPeer=false, peer=1, map=0`）。
  4. `batch:harness_gap:slice_4480`（`idx=4480`, `rc_19D06E500AC3C462`, `deltaSyncFaults=3`）：`ShortDisconnectReplayService.HandlePacketOnHost [0x1B0] -> RejectAndFallback`，`Peer 2 falling back to full world snapshot (PendingOperationsAtDisconnect).`。
  5. `batch:harness_gap:slice_10944`（`idx=10944`, `rc_749A1080D187A76B`, `deltaSyncFaults=3`）：`MirrorSyncRuntime.OnHostPacketReceived -> HandleStateIntegrityOnHost`，`peer 3` `ComponentValueDrift`（`thingId=762182`, `def=Ratkin`）抑制 600s。
- **日志**：`D:\Temp\rimbatch\batch_20261222_181252_host.failures.jsonl`。

### `batch_20261222_181700_host` 闭环复盘与新增 `sync_fault`（`26 → 27`）及 `err=1,763` Top 2 根因（`2026-12-23`）
- **摘要**（`D:\Temp\rimbatch\batch_20261222_181700_host.snapshot.json`）：
  - `deepProbe=false`、`executed=18,124 / 18,124`、`passed=17,440`、`failed=74`（`error=45`, `fail=27`, `sync_fault=2`, `deltaSyncFaults` 合计 `24`）、`skipped=630`、`timeouts=0`、`uniqueRootCauses=16`、`finalState.errorCount=1,763`、`warningCount=1,169`、`combinedHash=B5D10ABC2126DC77`（`tick=3523923`）。
  - 台账基线：`38,195` / `sync_fault=27`（`26 → 27`）；日志：`D:\Temp\rimbatch\batch_20261222_181700_host.failures.jsonl`。
- **本次新增 `sync_fault`（`26 → 27`）与伴生 `deltaSyncFaults=24` 明细**：
  1. **新增 Case**：`buildings:ludeon.rimworld.odyssey:AncientSealedCrate`（`index=4443`，`fingerprint=rc_589D83AE987E04B`，`deltaSyncFaults=6`，`deltaWarnings=4`）— 与既有 `AncientSealedContainer` 同源指纹：`Verse.CompColorable.Initialize(CompProperties props) [0x0]` → `SetColor` → `ColonyStateSync.BroadcastColonyState.UniversalMethodRelay (#6/#7): fault (TrySendToPeer=false,peer=3,map=0)`（触发路径：`ThingSetMaker_StackCount.Generate` / `PawnRelationWorker_Sibling.GenerateParent` → `PawnGenerator.GeneratePawn` → `GenerateStartingApparelFor` → `ThingMaker.MakeThing`）。
  2. **既有复现**：`buildings:ludeon.rimworld.odyssey:AncientGravReactor`（`index=4422`，`fingerprint=rc_D65B69AD771B0B32`，`deltaSyncFaults=6`，`deltaWarnings=4`）— `RimCoop.Sync.WorldEventSync.Broadcast` → `HostSyncPublisher.FlushThingSpawns.Send (#781/#782) [+778 suppressed]: fault (id=770667/770668,map=0,peers=1)`。
  3. **伴生 `deltaSyncFaults`（合计 `12`）**：`batch:harness_gap:slice_4448`（`dSF=3, dErr=36`）、`buildings:vanillaexpanded.vee:VEE_Shuttle_Heavy`（`idx=6325, dSF=6, dErr=12`）、`batch:harness_gap:slice_6368`（`dSF=3, dErr=24`），均挂在 `rc_746FDC20BD937C60`。
- **`err=1,763`（`failures.jsonl` 累计 `deltaErrors=474`）Top 2 根因**：
  1. **`rc_746FDC20BD937C60`（`25` 例 `fail`，`deltaErr=372`，占 `failures.jsonl` 错误 `78.5%`）**：`Verse.Scribe_Collections.Look(List\`1& list, Boolean saveDestroyedThings, String label, LookMode lookMode, Object[] ctorArgs) [0x19A]` — `[verse] Using Scribe_Values with a Thing reference implanter. Use Scribe_References or Scribe_Deep instead.`（样本 `batch:harness_gap:slice_2208`, `idx=2208`）。
  2. **`rc_EAB4A4CB1EB4E606`（`1` 例 `fail`，`deltaErr=99`，占 `20.9%`）**：`RatkinAlchemy.GameCondition_RKA_EveBeforeDescent.SendWildAnimalsOffMap(Map map) [0x79]` — `[verse] Tried to add pawn MA_Plastemmoth425861 to lord with lord job but this pawn is already a member of lord with lord jobVerse.AI.Group.LordJob_ExitMapBest.`（样本 `buildings:rka.ratkinalchemy:RKA_BloodPool`, `idx=5574`）。
  - *注*：按失败用例数计，无 `deltaErr` 的 `error` 异常前二为已知 Mod：`rc_5652DEA040975CB4`（`HaulExplicitly`，`18` 例）与 `rc_EFB97E13EFDDD4A8`（`VFEProps`，`14` 例）。
- **处置**：因 `H=67820` 怀疑残留脏状态，按闭环恢复指令执行 GABS `games_stop` 干净重启双端（`67820`/`82844`），重连 `coop_safe_latest.rws` 并拉起干净基线 `rimbatch/start`（未改源码，未碰 `RimCoop.dll` / `AB458060` / `GiantCreatureFramework` / 全局 `ModsConfig.xml` / `Prefs.xml`）。

### `batch_20261222_183245_host` 干净基线完成汇总（`H=81176` / `C=69792`，`2026-12-23`）
- **终态快照**（`D:\Temp\rimbatch\batch_20261222_183245_host.snapshot.json`）：
  - `deepProbe=false`、`executed=18,124 / 18,124`、`passed=17,444`、`failed=51`（`error=46`, `sync_fault=3`, `fail=2`）、`skipped=631`、`timeouts=0`、`uniqueRootCauses=16`。
  - **脏状态清除验证**：`finalState.errorCount` 从上轮 **`1,763` → `12`**（`failures.jsonl` 累计 `deltaErrors`: `474` → **`6`**）；`warningCount=867`、`combinedHash=CC0F9124A58A7A87`（`tick=3506309`）。
- **台账**（`2026-12-22T18:34:26Z`）：Total **`38,195`**（Host `36,807` / Client `26,016` / Dual-End `24,628`）；`pass=34,339`、`fail=2,483`、`skip=1,245`、`error=99`、**`sync_fault=27`（零新增）**、`world_resync_reset=2`。
- **已知复现 `sync_fault`（`dSF` 合计 `15`）**：`AncientGravReactor`（`idx=4422, dSF=6, rc_D65B69AD771B0B32`）、`AncientSealedCrate`（`idx=4443, dSF=6, rc_589D83AE987E04B`）、`batch:harness_gap:slice_4480`（`idx=4480, dSF=3, rc_5FF8F583F07F8CB5`）。
- **后续动作**：保持 `H=81176` / `C=69792` 在线，双端执行 `rimbatch/dismiss_popups` 后在 Client 拉起新一轮 `ui_explore_start`（`maxTotalSteps=500, skipAlreadyTested=true, autoClosePopups=true, detectSyncFaults=true`）。

### `batch_20261222_184006_client` 完成汇总（`H=81176` / `C=69792`，`2026-12-23`）
- **终态快照**（`D:\Temp\rimbatch\batch_20261222_184006_client.snapshot.json`）：
  - `deepProbe=false`、`executed=18,124 / 18,124`、`passed=17,445`、`failed=48`（`error=46`, `fail=2`, **`sync_fault=0`**）、`skipped=631`、`timeouts=0`、`uniqueRootCauses=14`。
  - `finalState.errorCount=110`（`failures.jsonl` 累计 `deltaErrors=135`、`deltaSyncFaults=0`）、`warningCount=787`、`combinedHash=5249ADC3CF1BC02D`（`tick=3506309`）。
- **台账**（`2026-12-22T18:41:02Z`）：Total **`38,412`**（`+217`；Host `36,807` / Client `26,233` / Dual-End `24,628`）；`pass=34,554`（`+215`）、`fail=2,484`、`skip=1,244`、`error=101`、**`sync_fault=27`（零新增）**、`world_resync_reset=2`。
- **主要失败来源**：均为已知 Mod NRE（`HaulExplicitly` `18`、`VFEProps` `14`、`MedievalOverhaul` `5`）。
- **后续动作**：保持 `H=81176` / `C=69792` 在线，双端 `dismiss_popups` 后在 Host 拉起 `ui_explore_start`（`maxTotalSteps=500, skipAlreadyTested=true, autoClosePopups=true, detectSyncFaults=true`）。

### `ui_20261222_184541_client`（Host 端执行）复现 `TransportShip.Dispose()` NRE 风暴（`rc_20D341E471D65AAF`，`2026-12-23`）
- **运行态**：查询时已自动结束（`state=completed`, `stepsExecuted=70`, `errorsFound=57`, `TransportShip` 命中 `19` 条；Host 当前 `tick=3509670`，较存档基线 `3506309` 前进了 `3,361` tick）。
- **存档基线核验**：`D:\rimmod\RimStream\.verify\host-runtime\Saves\coop_safe_latest.rws` 中 `<transportShipManager><ships /></transportShipManager>` **为空**——确认脏 `TransportShip` **非存档自带**，而是在运行态（此前 `batch_20261222_183245_host` 或本轮推进 tick 后）产生。
  - *注*：当前 GABS/RimBridge 无 C# eval 工具，无法直接读取内存 `Find.TransportShipManager.AllTransportShips` 的 `loadID`；`rimext/list_things` 仅支持精确 `defName`/`className`。
- **最早触发的前 3 条记录**（`D:\Temp\rimbatch\ui_20261222_184541_client.ui.failures.jsonl`，全部为 `ui:gizmo` / `Assembly-CSharp` / `rc_20D341E471D65AAF`）：
  1. `stepIndex=14` | `caseId=ui|gizmo|Assembly-CSharp|Command_Toggle:征召|uisig_4BA228741A7B0373` | `defName=Command_Toggle:征召` | `probeNote=toggled:False->True` | `deltaErrors=121`
  2. `stepIndex=15` | `caseId=ui|gizmo|Assembly-CSharp|Command_VerbTarget:Command_VerbTarget|uisig_4BA228741A7B0373` | `defName=Command_VerbTarget:Command_VerbTarget` | `probeNote=inspected_gizmo:Command_VerbTarget` | `deltaErrors=99`
  3. `stepIndex=16` | `caseId=ui|gizmo|Assembly-CSharp|Command_SelectStorage:选择稻米 ...|uisig_4BA228741A7B0373` | `defName=Command_SelectStorage:选择稻米 ...` | `probeNote=invoked_action:选择稻米 ...` | `deltaErrors=60`
- **共同异常与前 8 行堆栈**：
  ```text
System.NullReferenceException: Object reference not set to an instance of an object.
[Ref F6B8B879]
   at RimWorld.TransportShip.Dispose() in Assembly-CSharp.dll:token 0x600950e+0xd
   at RimWorld.TransportShip.Tick() in Assembly-CSharp.dll:token 0x6009502+0x42
   at RimWorld.TransportShipManager.ShipObjectsTick() in Assembly-CSharp.dll:token 0x6009517+0x10
   at Verse.TickManager.DoSingleTick() in Assembly-CSharp.dll:token 0x6000e9c+0x2ea
  ```
  Engine 调用链前 8 行：`Verse.Log.Error` → `Verse.TickManager.DoSingleTick() [0x2EA]` → `RimCompatBatchRunner.RuntimeUiExplorer+<>c__DisplayClass65_0.<ExecuteStepWithOraclesAsync>b__1() [0x1DA]` → `RimBridgeMainThread.ExecuteIfPending` → `Pump` → `Root_Update_Patch.Postfix` → `Verse.Root.Update` → `Verse.Root_Play.Update`。

### `TransportShip.Dispose()` NRE 静态根因定位（纯只读，`2026-12-23`）
- **核心结论（100% 源码与日志证据链）**：`RimCompatBatchRunner` 全仓库**零处引用** `TransportShip` / `CompShuttle` / `TransportShipManager`，存在三处清理盲区：
  1. `RuntimeSandboxBuilder.ClassifySpecialThingDef`（`RuntimeSandboxBuilder.cs:103-118`）仅隔离 `null_thing_class`、`PocketMapExit`、`MinifiedThing`、`IsCorpse`，**未隔离**穿梭机/关联 `TransportShip` 的 `ThingDef`。
  2. `RuntimeSandboxBuilder.SafeCleanupThing`（`RuntimeSandboxBuilder.cs:695-739`）仅执行 `Destroy(Vanish)` 或 `DeSpawn + Discard(silentlyRemoveReferences: true)`，**未注销** `Find.TransportShipManager` 中关联的 `TransportShip`。
  3. `RuntimeSandboxBuilder.ScrubDanglingMapComponentEntries`（`RuntimeSandboxBuilder.cs:146-225`）显式跳过核心程序集（`if (ct.Assembly == CoreAssembly) continue;`），**无法清理**原版 `RimWorld.TransportShipManager` 中的悬空 `TransportShip`。
- **触发时序与嫌疑病例**：
  - `batch_20261222_181700_host.failures.jsonl` 在 `buildings` 段命中 `vanillaexpanded.vee:VEE_Shuttle`（`idx=6323, dErr=36`）、`VEE_Shuttle_Combat`（`idx=6324, dErr=12`）、`VEE_Shuttle_Heavy`（`idx=6325, dErr=12, dSF=6`）及 `VFEPD_ShipPart_Shuttle_Bay`（`idx=7423`）；`batch_20261222_181252_host` 中 `TransportShip.Dispose()` NRE 风暴紧接 `buildings` 之后在 `idx=7757`（`hediffs` 起点）爆发（`2,059` 例）。
  - `batch_20261222_183245_host` 全程暂停在 `tick=3506309`，故脏 `TransportShip` 在 `buildings` 段入队后静默潜伏（`finalState.errorCount=12`）；直到 `ui_20261222_184541_client` 推进 tick（`3506309 → 3509670`），`ShipObjectsTick()` → `TransportShip.Tick()` → `Dispose()` 立即在 `stepIndex=14`（`Command_Toggle:征召`）引爆。
  - `batch_20261222_183245_host.failures.jsonl` 仅记录 `VFEPD_ShipPart_Shuttle_Bay`（`idx=7423, VFEProps` 既有 `error`），说明产生脏 `TransportShip` 的用例本身在该轮未抛即时异常（属静默遗留）。
- **给开发侧的修复建议（本轮未改源码）**：在 `ClassifySpecialThingDef` 隔离 `CompShuttle`/穿梭机相关 `ThingDef`，或在 `TryCleanup` / `SafeCleanupThing` 清理时同步扫描并移除 `Find.TransportShipManager` 中 `shipThing` 等于被清理对象或已 `Destroyed`/`null` 的 `TransportShip`。

### `81E5E38D` 部署后首轮验证：`batch_20261222_193524_host` + `ui_20261222_193643_host`（`H=77356` / `C=30296`，`2026-12-23`）
- **部署校验**：`RimCompatBatchRunner.dll` SHA-256 `81E5E38DF9B2D95C8D39B15F3B96868E1CC7A72BBAA2707DCF37628234549300`（`366,080 B`，备份 `.bak_20261223_032813`），GABP **`262 / 262`** tools 就绪。
- **`batch_20261222_193524_host`（`skipAlreadyTested=true`，`totalPlanned=21,409`, `skippedAlreadyTested=18,074`, `queuedToExecute=3,335`）**：
  - 注：查询时 `batch_20261222_193524_host.snapshot.json` 尚未落盘；`failures.jsonl` 共 `58` 行（`error=47`, `fail=10`, `sync_fault=1`），**`TransportShip.Dispose` 计数 `0`**。
  - **`syncFaultsFound=6` & `harnessGapFaults=1`（同一条目）**：
    - `caseId=batch:harness_gap:slice_64`（`idx=64`, `status=sync_fault`, `deltaSyncFaults=6`, `deltaErrors=0`, `fingerprint=rc_749A1080D187A76B`）
    - `culpritFrame`: `RimCoop.Sync.MirrorSyncRuntime.OnHostPacketReceived(AuthenticatedPeer peer, IncomingPacket packet) [0x51]`
    - 详情：既有非收敛 `ComponentValueDrift` 抑制 600s（`peer 1`, `thingId=740438` / `287220`, `def=Corpse_Human`, `comps=CompHandlerSettings,CompAbilities,CompSpellPreserve,CompManaCast,CompDevMagic,CompManaCore,CompDeathMagic,CompAC_WetWeapon, attempts=2`）。
- **`ui_20261222_193643_host`（Host `77356`, `maxTotalSteps=500, skipAlreadyTested=true, detectSyncFaults=true`）**：
  - `40s` 状态：`state=running`, `stepsExecuted=31`, `skippedDedup=54`, `errorsFound=5`, **`syncFaultsFound=0`**, `harnessGapFaults=3`, `delayedDiffCount=0`。
  - **`TransportShip.Dispose` 计数**：**`0`**（注：此时 Host 仍处于 `paused=true, tick=3506309`，尚未推进 tick 验证潜伏状态）。

### `batch_20261222_194304_client` `pass -1,112` 根因定性与 `TransportShip.Dispose()==0` 闭环确认（`2026-12-23`）
- **Host BFS 闭环确认（`ui_20261222_193643_host`）**：已完成 `207` 步，期间 Host `tick` 从 `3506309` 推进至 `3509909`（`+3,600` tick），**`TransportShip.Dispose()` 全程为 `0`**（修复已验证）。
- **Client 增量批跑终态（`batch_20261222_194304_client`, `skipAlreadyTested=true`）**：
  - `executed=3,332`、`totalPlanned=21,409`、`skipped=18,077`、`passed=2,144`、`failed=1,188`（`error=1,186`, `fail=2`, **`sync_fault=0`**）、`timeouts=0`、`uniqueRootCauses=11`、`TransportShip.Dispose()=0`。
  - 台账（`2026-12-22T19:45:19Z`）：Total **`41,846`**（Host `40,365` / Client `29,765` / Dual-End `28,284`）；`pass=36,747`（较 `37,859` **`-1,112`**）、`fail=2,586`、`skip=1,244`、`error=1,242`、**`sync_fault=25`**、`world_resync_reset=2`。
  - **分类**：`pawns=1,139 / 1,140` 失败（`buildings=43`, `quests=2`, `apparel=1`, `hediffs=1`, `incidents=1`, `items=1`）。
- **`pass -1,112` Top 3 根因（非 RimCoop 回归）**：
  1. **`rc_56D00100215A088C`（`1,168` 例，`error`，占 `98.3%`）**：`HaulExplicitly.GameComponent_HaulExplicitly.GetManager(Thing t)` NRE — 已知第三方 Mod `HaulExplicitly` 在 Client 镜像世界/无对应 manager 条件下击中新增 `pawns` 类别（样本：`buildings:accurex.medievalempireoverhaul:Lootable_RusticBarrelBigClosed`, `idx=1`）。
  2. **`rc_64370B4A49182646`（`10` 例，`error`）**：`Verse.PawnGenerator.GeneratePawn(PawnGenerationRequest request)` — `Attempted to generate creepjoiner kindDef (Blindhealer) when request didn't enable creepjoiners`（样本：`pawns:ludeon.rimworld.anomaly:Blindhealer`, `idx=2401`）。
  3. **`rc_B9206C72C725FE52`（`2` 例，`error`）**：`VFEInsectoids.CompSpawnSwarmlings.CompInspectStringExtra()` NRE（样本：`pawns:oskarpotocki.vfe.insectoid2:VFEI2_Empress`, `idx=2638`）。

### BFS 覆盖漏扫纯只读审计：`RuntimeUiExplorer.cs` / `CompatStateHasher.cs` / `CompatLedger.cs` 及 `05CF258E` 对比（`2026-12-23`）
- **核心结论**：570 模组下 Client BFS 仅跑出 `dedup=190 + steps=5 = 195`（Host `207+62=269`），根因是**采样入口全靠当前活体地图少数抽样对象 + 多层硬上限 + 极小动态扩展预算（`60+24=84`）+ `ITab` 扩展前已关闭**；刚编出的 `05CF258E` **未修改**这些 BFS 漏斗与预算上限。
- **1. 入口与采样硬上限（`RuntimeUiExplorer.cs`）**：
  - 注：无独立 `DiscoverInitialWork`/`DiscoverGizmos`/`DiscoverITabs`/`DiscoverMainTabs` 方法，均内联在 `DiscoverLiveSteps()` (`1145-1399`) 与 `CollectThingUi()` (`1213-1301`)。
  - `MainTabs` (`1160-1174`)：遍历可见 `MainButtonDef`（无 cap）。
  - `Windows` (`1177-1208`)：**只扫 `Find.WindowStack.Windows` 当前已打开窗口**，不枚举 Mod 弹窗/Settings；`DiscoverWindowTabLabels` (`1700-1724`) 仅反射 `IEnumerable<TabRecord>` 字段，硬上限 **`32`** (`1718`)。
  - 活体对象采样总上限 **`68` 个**：`colonists=6` (`1310`)、`animals=8` 且 **`onlyAnimalTabs=true`** 丢弃非 Animal/Training ITab (`1319-1321, 1225`)、`mechs=6` (`1326`)、`prisoners=6` (`1333`)、`vehiclePawns=6` (`1342`)、`workbenches=12` (`1359`)、`turrets=6` (`1365`)、`containers=8` (`1376`)、`otherBuildings=12` (`1386`)。未建造建筑、地面物品/尸体/植物/野生动物/敌对 Pawn/`WorldObject`/Mod 设置页全漏。
  - `Gizmos` (`1241-1293`)：每对象硬上限 **`24`** (`1291`)；右键 `#rc:` 菜单每命令最多 **`3`** (`1284`)。
  - `FloatMenus` (`1443-1569`)：仅前 **`2`** 个殖民者 (`1312`)，约 **`9`** 个采样格（自身 1 + 建筑 3 + `HaulableEver` 2 + 他人 2 + 邻格 1），每格 **`12`** 项、每 Pawn **`48`** 项 (`1454, 1465`)。
  - `Designators` (`1571-1619`)：每分类 **`6`** 个、全局 **`48`** 个 (`1579, 1590`)。
  - `BillStacks` (`1621-1698`)：仅 `allBuildingsColonist` 前 **`12`** 个 `IBillGiver` (`1630`)，每台现有 `Bills` **`4`** 个 (`1645`)、可用配方 **`4`** 个 (`1671`)，全局 **`40`** 个 (`1633, 1645, 1671`)。
  - `BlockedDangerousLabels`/`NoSideEffectLabels` (`36-47, 3203-3225`)：用子串 `Contains` 匹配（如 `"load"`, `"save"`, `"info"`, `"about"`, `"cancel"`），会误杀正常按钮。
- **2. 过度折叠与误去重**：
  - `AddStep` (`1152-1157`)：`localKey = $"{Kind}|{Owner}|{Name}"` **不含 `Detail`**，同轮内不同物体/工作台/格子上的同名控件被直接折叠。
  - `CompatLedger.NormalizeUiName` (`CompatLedger.cs:125-138`)：把时长/百分比/比率/乘数/独立数字替换为 `<dur>/<pct>/<num>/<n>`，仅靠数字区分的 Mod 控件会被折叠成同一 key。
  - `CompatStateHasher.CaptureUiContextSignature` (`CompatStateHasher.cs:330-380`)：`baseSig` (`uisig_*`) 在 `DiscoverLiveSteps()` 入口只算一次，用的是**当时** `Find.Selector.SingleSelectedThing.defName` 而非各采样对象 `defName`（跨轮易分裂、同轮全共享）；`uistruct_*` 依赖当前 `MainTab` + 窗口栈集合。
  - `CompatLedger.MakeUiKey` (`CompatLedger.cs:140-141`)：Mod 若复用原版 `Command_Action`/`FloatMenuOption`（`owner=Assembly-CSharp`）且名称被归一化抹平数字，会产生跨 Mod 碰撞误跳过。
  - `alreadyVisitedAnySig` (`RuntimeUiExplorer.cs:644-648`)：仅限 `maintab`，按 `ui|maintab|{owner}|{nextNormName}|` 前缀跳过（仅数字不同的同 Mod `MainButtonDef` 会误跳过，且用 `visitedThisRun.Any` 线性扫描）。
- **3. 动态展开断裂**：
  - 单步 follow-up 硬上限 **`added < 16`** (`630`)。
  - 全局扩展预算（`CompatModels.cs:214-217`, `CompatBatchTools.cs:242-245`）：**`Tier1Budget=60`、`Tier2Budget=24`**（全轮动态新节点上限仅 **`84`**），`Tier1MaxDepth=3`、`Tier2MaxDepth=6`。
  - `EndProbeITabRestore` (`2059`) 在 `DiscoverLiveSteps()` follow-up (`616`) **之前**就关闭并恢复了 `ITab` 与选中状态，导致 `ITab` 子控件在 BFS 扩展时已消失。
  - `RenderSettleMs=25ms` (`1844-1858`) 在 Client 低帧率时可能早于 `DoWindowContents`/`FillTab` 完成；`TrimExtraWindows(..., maxExtra: 6)` (`674`) 会强制关闭超额弹窗；大量空 `catch {}` 静默吞掉异常。
- **4. `05CF258E` vs live `81E5E38D`**：
  - live `81E5E38D`（`366,080 B`, `2026-12-22T18:50:16Z`） vs `bin\Release` `05CF258E`（`490,496 B`, `+124,416 B`, `2026-12-22T19:50:10Z`）。
  - `CompatLedger.cs` (`18:24:06Z`) 与 `CompatStateHasher.cs` (`18:24:10Z`) 未改动；`05CF258E` 新增 793 个标识符主要为 `CoopPlanRoundtripProbe`、`IntentResult` 观察器、`coop_inspect_entity_state`/`coop_plan_probe`/`coop_runtime_check`、`TransportShipManager` 清理等。`RuntimeUiExplorer.cs` (`19:46:53Z`) 仅在 `TryExecuteReversibleSandboxDesignation` (`3080-3083`) 跳过 Mirror Client（转交 `CoopPlanRoundtripProbe`），**未修改 BFS 采样/预算/去重逻辑**。
- **修复优先级（只读审计，尚未改源码）**：
  - **P0**：(1) 移除/大幅放开 `DiscoverDesignators (6/48)`、`DiscoverBillStacks (12/4/4/40)`、`Gizmos (24)`、`FloatMenus (2×48)`、`added < 16` 及 `Tier1Budget=60 / Tier2Budget=24` 硬上限（支持 `0=uncapped`）；(2) `EndProbeITabRestore` 延后到 `DiscoverLiveSteps()` follow-up 完成后再执行；(3) `AddStep` 去重与 `baseSig` 改用被采样 `subject.def.defName` + `owner=modId/assembly` 隔离，避免 `localKey` 无 `Detail` 导致漏扫与跨轮 key 分裂。
  - **P1**：(1) `NormalizeUiName` 仅在明确动态文本（如倒计时/纯 HUD 计数）上折叠，保留区分功能的编号/百分比；(2) 增加未建造 Mod 建筑/`RecipeDef`/Mod Settings/世界物体枚举入口并去掉 `onlyAnimalTabs` 限制；(3) `NoSideEffectLabels`/`BlockedDangerousLabels` 改词边界匹配并给空 `catch {}` 增加异常计数器；(4) `RenderSettleMs` 改为等待至少 1~2 个真实 `OnGUI` 帧计数而非固定 `25ms`。

### `HaulExplicitly` (`rc_56D00100215A088C`) 根因专项排查（2026-12-22，只读）
- **Mod 元数据**（`D:\Steam\steamapps\workshop\content\294100\3556245703\About\About.xml`）：
  - 名称 / 作者：`Haul Explicitly Reborn` / `likeafox`, `Keahuy`
  - `packageId`：`likeafox.haulexplicitly` | `modVersion`：`1.0.5` | `supportedVersions`：`1.6`, `1.7`
  - 仓库：`https://github.com/Keahuy/HaulExplicitlyReborn` | 依赖：`brrainz.harmony`
  - DLL：`1.6\Assemblies\net48\HaulExplicitly.dll`（`69,632 B`）、`1.7\Assemblies\net10.0\HaulExplicitly.dll`（`69,632 B`）
- **触发钩子与堆栈**（`D:\Temp\rimbatch\batch_20261222_194304_client.failures.jsonl`，共 `1,168` 例）：
  - **非** `SpawnSetup` / `DeSpawn` / `Discard` / `Tick`，全部由 `CompatCaseExecutor.ProbeThingSurface(Thing thing, Boolean didSpawn)` 调用 **`GetGizmos()`** 触发。
  - `buildings` 样本（`index=1`, `buildings:accurex.medievalempireoverhaul:Lootable_RusticBarrelBigClosed`, `[Ref 910E608E]`）：`HaulExplicitly.GameComponent_HaulExplicitly.GetManager(Thing t) (...GameComponent_HaulExplicitly.cs:line 83)` ← `Command_Cancel_HaulExplicitly.RelevantToThing(Thing t) (...Command_Cancel_HaulExplicitly.cs:line 47)` ← `Thing_GetGizmos_Patch.AddHaulExplicitlyGizmos(...)+MoveNext() (...RegisterGizmoToDraw.cs:line 91)` ← `Verse.ThingWithComps.GetGizmos()` ← `MedievalOverhaulFixes.ThingWithComps_GetGizmos_Patch.Postfix` ← `Verse.Building.GetGizmos()` ← `RimWorld.Building_Casket.GetGizmos()` ← `CompatCaseExecutor.ProbeThingSurface` ← `ExerciseThingDef`。
  - `pawns` 样本（`index=1875`, `pawns:accurex.medievalempireoverhaul:Accurex_Medieval_Empire_Crusader`, `[Ref 152EEB16]`）：顶层三帧完全一致（`GetManager:line 83` ← `RelevantToThing:line 47` ← `AddHaulExplicitlyGizmos:line 91`）← `Verse.ThingWithComps.GetGizmos()` ← `Verse.Pawn.GetGizmos()` ← `CompatCaseExecutor.ProbeThingSurface` ← `ExercisePawnKindDef`。
- **反编译定位（1.7 DLL）**：
  - `GameComponent_HaulExplicitly.GetManager(Thing t)` 在 `t.Map == null` 时直接执行 `IThingHolder owner = t.holdingOwner.Owner;`（`line 83`），未判空 `t.holdingOwner`；当对象处于未生成/游离状态（`t.Map == null && t.holdingOwner == null`）时必然抛出 `NullReferenceException`（不是 `_instance` 或 `Find.CurrentMap` 为空，`_instance` 为空时会抛出显式提示 `"HaulExplicitly: GameComponent_HaulExplicitly is not instantiated yet."`）。
  - `Thing_GetGizmos_Patch` 是 `[HarmonyPatch(typeof(Thing), "GetGizmos")]` Postfix，未校验 `__instance.Map != null || __instance.holdingOwner != null` 即无条件调用 `Command_Cancel_HaulExplicitly.RelevantToThing(__instance)`。
- **定性与处置建议**：
  - **主因**：第三方 Mod（`Haul Explicitly Reborn` v1.0.5）缺失判空（应为 `t.holdingOwner?.Owner` 并在 `owner == null` 时兜底）。
  - **放大器**：沙盒探针 `CompatCaseExecutor.ProbeThingSurface` 对未成功 spawn 的 `Thing`/`Pawn`（`t.Map == null && t.holdingOwner == null`）调用了 `GetGizmos()`。
  - **非 `RimCoop` 镜像世界兼容性缺口**（与联机同步无关）。
  - **后续建议**：在 `RimCompatBatchRunner` 中跳过对未 spawn/无 `Map` 且无 `holdingOwner` 对象的 `GetGizmos()` 探测（或在上游 `HaulExplicitly` 提 PR/补丁加判空）。

### `skipAlreadyTested` 参数彻底移除与双端无上限 BFS 实跑（2026-12-23，运行中）
- **源码改动**（`D:\rimmod\rimdevtools\bridge-tools\RimCompatBatchRunner\`）：
  - 移除 `CompatModels.cs`、`CompatBatchTools.cs` 对外暴露的 `skipAlreadyTested` 参数与属性，以及 `run_live_sweep.py` 中两处 `"skipAlreadyTested": False`；在 `CompatBatchEngine.cs` 与 `RuntimeUiExplorer.cs` 内部硬编码固定为 `true`（始终跳过台账已测项，保留 `retestFailures=true` 语义及此前 `4373DB90` 的全部无上限 BFS / P0 修复）。
  - 纯净 Release 编译（`dotnet build -c Release -warnaserror --disable-build-servers -p:UseSharedCompilation=false -p:SkipDeployToRimWorld=true`）：**0 警告 / 0 错误**。
- **备份与部署**：
  - 旧 live DLL：`81E5E38DF9B2D95C8D39B15F3B96868E1CC7A72BBAA2707DCF37628234549300`（`366,080 B`），已备份为 `RimCompatBatchRunner.dll.bak_20261223_041913`。
  - 新 live DLL：**`6B526FEAECAC6FC0AEC6E0E8C4E7D02C02F17F1EB9BD85F569430B3333248EF7`**（`490,496 B`），部署校验一致；`RimCoop.dll`（`b8285180...`）与 `RimStream\Source\` / `ModsConfig.xml` / `Prefs.xml` / `GiantCreatureFramework` 均未触碰。
- **重启与无上限 BFS（运行中快照，`~362s`）**：
  - Host PID `90752`（port `27481`, GABP `59440`, `265` tools, `runId=ui_uncapped_20261223_043006_host`）：`state=running`, `steps=392`, `dedup=72`, `skipped=15542`, `err=11`, `syncF=0`, `harnessGapFaults=0`, `TransportShip.Dispose=0`, `HaulExplicitly=0`。
  - Client PID `71516`（port `27482`, GABP `64797`, `265` tools, `runId=ui_uncapped_20261223_043006_client`）：`state=running`, `steps=376`, `dedup=34`, `skipped=13728`, `err=0`, `syncF=0`, `harnessGapFaults=0`, `TransportShip.Dispose=0`, `HaulExplicitly=0`。
  - 台账基线（运行前 / 未 flush）：`totalEntries=41,851`（`def=39,533`, `ui=1,875`, `desync=443`, `host=40,365`, `client=29,770`, `dual=28,284`, `failing=3,855`）。
- **新发现根因（Host，`rc_4A060C31FB6AF5A4`，11 例）**：
  - `AnimalTab` `Command_HandlerSettings:训练员：任何` 在 `Verse.Command_Action.ProcessInput(Event ev)` 抛 `NullReferenceException`（调用栈经过 `RimCoop.Commands.UniversalIntentPatches:Command_ProcessInput_Prefix` 与 `Leo.CleanCommandBar.VPE.Patch_VPE:Prefix_ProcessInput`）。Client 端暂为 `0 err`。待双端自然收敛后补充最终 `steps/dedup/err/syncF/gap` 与台账差值。

### 双端无上限 BFS 持续推进快照（`t≈1,543s`，运行中）与新增 `sync_fault`
- **Host**（PID `90752`, `4,037 MB`, `R=True`）：`state=running`, `steps=2,824`, `dedup=111`, `skip=55,622`, `err=38`, `syncF=21`, `gap=2`, `t=1,543.43s`。
- **Client**（PID `71516`, `3,883 MB`, `R=True`）：`state=running`, `steps=2,046`, `dedup=73`, `skip=47,841`, `err=0`, `syncF=0`, `gap=0`, `t=1,542.98s`。
- **专项回归核查**：`TransportShip.Dispose()` = `0`，`HaulExplicitly` NRE = `0`。
- **新增根因（Host `sync_fault`, `rc_749A1080D187A76B`, `ui:harness_gap:before_step_2363`, `deltaSyncFaults=3` → 后续累计 `syncF=21, gap=2`）**：
  - `RimCoop.Sync.MirrorSyncRuntime.OnHostPacketReceived(AuthenticatedPeer peer, IncomingPacket packet) [0x51]`
  - 日志：`[RimCoop.Mirror] Suppressing repeated full-snapshot fallback for peer 1 on non-converging ComponentValueDrift (thingId=750288, def=Ratkin, comps=CompRunAndGun,CompTaoist,CompRangeAttackDodge,CompPawnOriginalMap,CompGetGizmo,RKK_CompGetWeaponGizmos,IdleControllerComp,CompSidearmMemory,UniteComp,DrawFaceGraphicsComp,HeadControllerComp,EyeballControllerComp,LidControllerComp,BrowControllerComp,MouthControllerComp,SkinControllerComp,FacialAnimationControllerComp,CompPawnPreApplyDamageHandler,CompPawnGeneDamageModified,CompEditHeraldic,LidOptionControllerComp,EmotionControllerComp,...)`。
- **`rc_4A060C31FB6AF5A4`（`AnimalTab` `Command_HandlerSettings:训练员：任何` NRE）**：累计 `36` 例（无新增根因簇）。

### 编译阻断清理、`sync_fault` 针对性修复与 `2026-12-22T20:59:19Z` 台账排查回执（2026-12-23，未覆盖 Live DLL）

- **约束核验**：未触碰 `D:\rimmod\GiantCreatureFramework`、全局 `ModsConfig.xml` / `Prefs.xml`；未覆盖 live `D:\Steam\steamapps\common\RimWorld\Mods\RimCoop\1.7\Assemblies\RimCoop.dll`（仍为 `3,042,816 B`，SHA-256 `B8285180F889AB2F4944D2F1B205013E7F6C0E32B733DEFB302691E1AA0A967B`）；双端无上限 BFS 进程 `90752` / `71516` 持续正常运行未中断。
- **1. 编译阻断修复（实测 8 个错误，全部清零）**：
  - `Source/Core/CompatibilityBootstrap.cs`（未追踪）：`ModCompatRelayBridge.BindTransport(harmony, types)` → `ModCompatRelayBridge.ApplyAll(harmony)`；移除不存在的 `PresentationCapabilities.Bind(types)` 调用。
  - `Source/Sync/EffectCapabilities.cs`（未追踪）：对齐 `BurstVisualAdapter(type, pressure)`、`ManaVisualAdapter(type)`、`RigPoseBridge.Binding(type)` 的真实签名与类型判断，消除 `IsBurstComponent` / `IsStatefulVfxComponent` / `IsRigComp` / `channel` 重载错误。
- **2. `sync_fault` 与已知缺口修复**：
  - **`OriginMap` 非 `Thing` `ILoadReferenceable` 缺口**（`Source/Sync/ThingScribeSerializer.ThingsAndComps.cs`）：`TryRebindUnresolvedCompThingReferences` 的 `persistedRefFields`、`isNonThingLoadRefField` 与 `node == null` 清零分支由仅匹配 `Thing` 扩展为同时覆盖非 `Thing` / 非 `Def` 的 `ILoadReferenceable`（如 `CompPawnOriginalMap.OriginMap`），解决主机为 `null` 省略 XML 节点时客机残留旧引用导致的 `ComponentValueDrift`。
  - **`IntRange` 哈希与诊断描述缺口**（`Source/Sync/SectorIntegrityReconciler.cs`）：`MixFieldValueOrRef` 新增 `case IntRange range:`（混入 `min`、`max`），`DescribeCompDigestFields` 新增 `IntRange` (`min~max`) 与 `IntVec3` (`(x,z)`) 格式化，解决 `CompHandlerSettings._level` 未参与摘要与日志仅打印类型名的问题。
  - **`AncientSealedCrate` / `AncientSealedContainer` `CompColorable.SetColor` 广播风暴**（`Source/Commands/ColonyStateSync.Registration.cs`）：为 `CompColorable.SetColor`、`Disable`、`DesiredColor` setter 注册增加 `callGuard: IsLiveColorableTarget`（仅允许 `parent.Spawned` 或 `Apparel.Wearer.Spawned`），阻断 `PawnGenerator.GeneratePawn -> ThingMaker.MakeThing -> CompColorable.Initialize -> SetColor` 在未入图对象上洪泛 `UniversalMethodRelay` 导致 `TrySendToPeer=false`。
  - **`StreamPeer._sendQueue` 背压确认**（`Source/Net/StreamTransport.cs:84`）：已合入 `new BlockingCollection<byte[]>(boundedCapacity: 256)`，无需重复修改。
- **3. 纯净 Release 编译产物**：
  - 命令：`dotnet build D:\rimmod\RimStream\Source\RimCoop.csproj -c Release --no-incremental --disable-build-servers -p:UseSharedCompilation=false -p:SkipDeployToRimWorld=true`
  - 结果：**`0 警告 / 0 错误`**（`14.45s`）
  - 产物：`D:\rimmod\RimStream\1.7\Assemblies\RimCoop.dll` | **`3,543,040 B`** | `2026-12-23T05:00:49.6443290+08:00` | SHA-256 **`E4EF928802D61221B929BA8850C3051AEBCE6A03360C79CFB4D3F96A888C7937`**
- **4. `compat_ledger.json` 只读解析（`2026-12-22T20:59:19Z` flush 告警）**：
  - **新增 4 条 `sync_fault`（`25 → 29`）**：均发生于同一 `deep_probe_hold` 切片（`2026-12-22T20:44:34.578–.583Z`，`hSF=3, dErr=0`），属运行期背景 `sync_fault` 切片连带归因：`abilities|hailuan.fleshhive|{FH_SpikeLaunch_Toughspike, FH_SpikeLaunch_Synbulb, FH_SpikeLaunch_Shatterspike, FH_SpikeLaunch_Paraspike}|deep_probe_hold`。
  - **新增 4 条 `timeout`（`0 → 4`）**：均发生于同一 `deep_probe_hold` 切片（`2026-12-22T20:44:03.819–.834Z`，`dErr=0, dSF=0`）：`abilities|darkkai.ratkinextensionframework|AbilityRKKBullet_RKRangedWeaponEX|deep_probe_hold`、`abilities|bbb.ratkinweapon.morefailure|PlaceHeliographAbility|deep_probe_hold`、`abilities|ariandel.ariandellibrary|{AL_ShroudPower_Skip, AL_ShroudPower_Refinement}|deep_probe_hold`。
  - **新增 8 条 `abilities` 失败（`40 → 48`）**：即上述 `4` 条 `sync_fault` + `4` 条 `timeout`，无新增独立异常根因。
  - **新增 1 条 `world_resync_reset`（`2 → 3`）**：`desync|client|ui:world_resync_reset:rc_E1AACEE82A2DE041`（`2026-12-22T20:59:11.4625101Z`，`gameChanged=False, prevMapId=0, newMapId=-1`），对应 Client R1 `step_2153`（`SV_MakeMossMushx10`），系 Host `rc_749A1080D187A76B`（`syncF=148`，命中 `Ratkin 750288`、`MA_Gnaut 750487`、`Kiiro_Race 751146/751224`、`Sheep 751162` 等）非收敛 `ComponentValueDrift` 触发重载窗口伴随 `NullReferenceException` 与 `[RimIris] scenario signal refresh failed`。
- **5. 待部署与双端实机验证项**：
  1. 待当前双端无上限 BFS（`90752` / `71516`）收尾后，经 `rimdeploy.py` 部署 `E4EF9288...` 并复验：
  2. `R2-BUG-02` 短断线重连（确认 `OriginMap` 省略清零与 `IntRange` 哈希后 `PostCatchupIntegrityMismatch` 收敛情况，以及 `Ratkin`/`MA_Gnaut`/`Kiiro_Race`/`Sheep` 是否仍触发 `rc_749A1080D187A76B`）；
  3. `AncientSealedCrate` / `AncientSealedContainer`（确认 `IsLiveColorableTarget` 守卫后不再出现 `CompColorable.Initialize -> SetColor -> TrySendToPeer=false`）；
  4. `RimWorld` 实机 `world_resync_reset`（`rc_E1AACEE82A2DE041`）与 `deep_probe_hold` `abilities` 切片回归（确认主因随 `rc_749A1080D187A76B` 消退）。

### 剩余 3 簇报错排查与 `RimCompatBatchRunner` 离图守卫修复回执（2026-12-23，未覆盖 Live DLL）

- **1. `rc_4A060C31FB6AF5A4`（Host 36+ 例，`AnimalTab` `Command_HandlerSettings:训练员：任何` NRE）→ 非 `RimCoop` 缺陷**：
  - 源码核验：`Source/Commands/UniversalIntentPatches.cs:934` `Command_ProcessInput_Prefix` 入口第 3 行即判断 `if (!MirrorWorldBootstrap.IsCurrentGameMirror) return true;`。在 **Host** 上该值为 `false`，`UniversalIntentPatches` 未读取或修改任何字段即直接放行，出现在堆栈中仅因挂载了 `Priority.First` 的 Harmony Prefix。
  - 结论：属第三方 Mod（`AnimalTab` `Command_HandlerSettings` / `Leo.CleanCommandBar.VPE.Patch_VPE` 链）在 `Command_Action.ProcessInput(Event ev)` 内的空引用，无需改动 `UniversalIntentPatches.cs`。
- **2. `rc_A12E8A03B501C353`（Client 6 例，`FloatMenuOptionProvider_Trade.GetOptionsFor` NRE）→ 非 `RimCoop` 补丁缺陷**：
  - 台账精确堆栈（`desync|client|ui:harness_gap:rc_A12E8A03B501C353`，`2026-12-22T20:57:35.5534895Z`）：`RimWorld.FloatMenuOptionProvider_Trade.GetOptionsFor(Pawn clickedPawn, FloatMenuContext context)+MoveNext() [token 0x600c1f1+0x358]` ← `ProgressionEducation.FloatMenuOptionProvider_Trade_GetOptionsFor_Patch.Postfix`。
  - 源码核验：`RimStream\Source\` 中对 `FloatMenuOptionProvider_Trade` / `GetProviderOptions` 引用数为 `0`，无 `RimCoop` 帧参与该异常链；待部署 `E4EF9288` 后观察是否随镜像同步状态改善自然消失，暂不对原版/第三方交易菜单打补丁。
- **3. `rc_56D00100215A088C`（`HaulExplicitly` v1.0.5，Client 1,168 例）→ 已在 `RimCompatBatchRunner` 添加离图守卫**：
  - 改动文件：`D:\rimmod\rimdevtools\bridge-tools\RimCompatBatchRunner\CompatCaseExecutor.cs`（`ProbeThingSurface`，保留全部无上限 BFS / 移除 `skipAlreadyTested` / P0 修复）。
  - 修改内容：增加 `if (thing.Map != null || thing.holdingOwner != null)` 守卫，离图/游离对象跳过 `Find.Selector` 与 `thing.GetGizmos()`，避免触发 `HaulExplicitly` line 83 的 `t.holdingOwner.Owner` 空引用。
- **4. 待统一部署的双组件纯净 Release 产物（未覆盖 Live DLL / 未杀运行中进程）**：
  - **`RimCoop.dll`**：`D:\rimmod\RimStream\1.7\Assemblies\RimCoop.dll` | `3,543,040 B` | **`0W / 0E`** | SHA-256 **`E4EF928802D61221B929BA8850C3051AEBCE6A03360C79CFB4D3F96A888C7937`**（本轮未改 `RimStream\Source\`，沿用上一步纯净构建）。
  - **`RimCompatBatchRunner.dll`**：`D:\rimmod\rimdevtools\bridge-tools\RimCompatBatchRunner\bin\Release\RimCompatBatchRunner.dll` | `491,008 B` | **`0W / 0E`**（`6.11s`） | SHA-256 **`80FB2975B92937BACEAB0AD9CD58F91F367C7A0A129CC99666C57367F085178A`**。

### Client R1 异常停止根因与自动恢复 + 台账首波落盘（2026-12-23，R2 运行中）
- **Client R1（`ui_uncapped_20261223_043006_client`，已结束 `state=failed`）**：
  - 指标：`steps=2,154`, `dedup=73`, `skip=52,131`, `err=7`, `syncF=0`, `gap=6`, `t=1,748.9s`；进程 `71516` 存活（`3,955 MB`, `Responding=True`），未崩溃。
  - **停止根因**：`step_2153` 发生 `world_resync_reset(gameChanged=False, prevMapId=0, newMapId=-1)`（`rc_E1AACEE82A2DE041`），伴随 `fatalError: NullReferenceException`（当时位于 `bill:van.foodfamine:Campfire:recipe:SV_MakeMossMushx10`）及 GABS attention `attn_578`（`[RimIris] scenario signal refresh failed: ArgumentOutOfRangeException`）。
  - **新增根因簇 `rc_A12E8A03B501C353`（`6` 例，`before_step_2090..2095`，`dErr=10~11`）**：`RimWorld.FloatMenuMakerMap.GetProviderOptions(FloatMenuContext context, List`1 options) [0x1C5]` ← `FloatMenuOptionProvider_Trade.GetOptionsFor(Pawn clickedPawn, ...)` `NullReferenceException`。
  - **已自动恢复**：确认 Client 回到 `Playing` / `mapId=0` / `mapLiveAndSafe=True`，已确认 `attn_578`、关闭弹窗并立即重启无上限 BFS **`ui_uncapped_20261223_050058_client_r2`**（`maxTotalSteps=0`，内部固定跳过已测项）。
- **Host R1（`ui_uncapped_20261223_043006_host`，持续运行中）**：
  - 快照（`t=1,864.65s`）：`steps=2,933`, `dedup=111`, `skip=62,026`, `err=47`, **`syncF=148`**, **`gap=10`**；`TransportShip.Dispose()=0`, `HaulExplicitly=0`。
  - `rc_749A1080D187A76B`（`RimCoop.Sync.MirrorSyncRuntime.OnHostPacketReceived [0x51]` 非收敛 `ComponentValueDrift`）扩展至 `Ratkin 750288`、`MA_Gnaut 750487`、`Kiiro_Race 751146 / 751224`、`Sheep 751162` 等对象。
- **台账前后对比（Client R1 落盘后）**：
  - `totalEntries`: `41,851` → **`44,153`**（**`+2,302`**）
  - `uiEntries`: `1,875` → **`3,907`**（**`+2,032`**）
  - `defEntries`: `39,533` → **`39,801`**（**`+268`**）
  - `desyncEntries`: `443` → **`445`**（**`+2`**）
  - `clientCoveredEntries`: `29,770` → **`31,804`**（**`+2,034`**）
  - `hostCoveredEntries`: `40,365` → **`40,633`**（**`+268`**）
  - `failingEntries`: `3,855` → **`3,865`**（**`+10`**）

### Client R2 异常停止根因：`AlienComp.UpdateColors` 逐帧异常风暴（2026-12-23，待净载入存档恢复）
- **Client R2（`ui_uncapped_20261223_050058_client_r2`，已结束 `state=failed`）**：
  - 指标：`steps=40`, **`dedup=80,082`**, `skip=82,670`, `err=63`, `syncF=0`, `gap=32`, `t=120.09s`；进程 `71516` 存活（`3,962 MB`, `Responding=True`）。
  - **新增阻断根因簇（`rc_38B80A9AC0C7B990` `57` 例 + `rc_1DC8B6F410B852E1` `6` 例，`attn_737/5912/6397` 累计 `2,847+` 阻断事件）**：
    - `Root level exception in Update(): System.InvalidOperationException: Nullable object must have a value. [Ref 73818931]`
    - `at AlienRace.AlienPartGenerator.AlienComp.UpdateColors() (AlienPartGenerator.cs:line 1087)` ← `AlienRace.AlienRenderTreePatches.TrySetupGraphIfNeededPrefix (AlienRenderTree.cs:line 122)` ← `Verse.PawnRenderTree.TrySetupGraphIfNeeded()`。
    - Client 当前内存地图存在颜色字段缺失的 AlienRace Pawn 导致逐帧刷屏并阻断 GABS RPC；**未盲目重拉 Client R3 进入报错风暴**，建议等 Host R1 完成后重读干净存档 `coop_safe_latest.rws` 再续跑。
- **台账累计变化（相对部署前基线 `41,851`）**：
  - `totalEntries`: `41,851` → **`44,191`**（**`+2,340`**）
  - `uiEntries`: `1,875` → **`3,943`**（**`+2,068`**）
  - `defEntries`: `39,533` → **`39,801`**（**`+268`**）
  - `desyncEntries`: `443` → **`447`**（**`+4`**）
  - `clientCoveredEntries`: `29,770` → **`31,842`**（**`+2,072`**）
  - `hostCoveredEntries`: `40,365` → **`40,633`**（**`+268`**）
  - `failingEntries`: `3,855` → **`3,898`**（**`+43`**）

### 架构审查 包 B + 包 C 源码修复（2026-12-23，待恢复缺失 `RuntimeStateProviders.cs` 后重编）
- **约束核验**：严格保留 `E4EF9288` 全部修复（`CompatibilityBootstrap.cs`、`EffectCapabilities.cs`、`OriginMap`、`IntRange`、`IsLiveColorableTarget`、`StreamTransport` 256 队列）；未覆盖 live `RimCoop.dll`、未杀进程 `90752` / `71516`、未触碰 `GiantCreatureFramework` / 全局配置。
- **包 B（序列化对称性、HAR `AlienComp` 根因与非收敛降级日志）**：
  1. `Source/Sync/ThingScribeSerializer.ThingsAndComps.cs`：在 `TryRebindUnresolvedCompThingReferences` (`clearOmittedNullPersistedRefs=true`) 中新增通用省略值默认复位（标量原语、`Enum`、`IntRange`、`FloatRange`、`string`/`Def` -> `null`，跳过 `Nullable<T>` 与 `AlienRace.AlienComp`），保留原 `Thing` / 非 `Thing` `ILoadReferenceable` (`OriginMap`) / `List<Thing>` 逻辑。
  2. `Source/Sync/ThingScribeSerializer.ThingsAndComps.cs`：`RefreshSyncablePawnCompsFromThingElement` 不再对 `!hasLiveRenderer` 的 `AlienRace.AlienComp` 直接 `continue`，改为调用 `EnsureAlienCompCoreStateFromXml` + `EnsureAlienCompNullableColorsInitialized`（从 XML 补齐核心字段并保证 `Nullable<Color>` 及其 `ColorChannels` 字典项非空，阻断 `rc_38B80A9AC0C7B990`）。
  3. `Source/Sync/SectorIntegrityReconciler.cs` & `Source/Sync/TargetedIntegrityRepairer.cs`：`EntityIntegrityDiff` 追加可选 `HostCompValueHash` / `ClientCompValueHash`；新增 `TryDescribeFirstFieldDiff` 双端字段差异格式化；非收敛 `ComponentValueDrift` 降级日志补充 `firstField`、`hostHash`、`clientHash` 与 `comps`。
- **包 C（背压流控与 Mirror 态命令统一边界）**：
  4. `Source/Net/StreamTransport.cs` & `Source/Sync/HostSyncPublisher.cs`：将 `StreamPeer._sendQueue` 拆分为 `_highPriorityQueue`（256）与 `_normalQueue`（256，`dropIfFull` 上限 32），改为入队原始 `(PacketType, byte[])` 并在 `SendLoopAsync` 单线程优先排空高优先级队列后再做 chained-LZ4 编码（保证字典序严格一致）；`FlushPendingLifecycleBeforeWorldEvent` 改为有界分片（`64` despawns / `16` spawns / `32` refreshes + 时间预算）并新增 `CoalescePendingRefreshesForWorldEvent` 同帧去重合并。
  5. `Source/Commands/UniversalIntentPatches.cs`：保留 Host 快速放行；在 Mirror 态 `Command_ProcessInput_Prefix` 入口增加 `Current.Game != null` 校验、`TryReadMirrorCommandMetadata`（安全读取 `Disabled` / `Label` / `defaultLabel` / `Order`）及单 Gizmo `try/catch` 隔离边界。
- **纯净 Release 编译验证（阻断说明）**：
  - 命令：`dotnet build D:\rimmod\RimStream\Source\RimCoop.csproj -c Release --no-incremental --disable-build-servers -p:UseSharedCompilation=false -p:SkipDeployToRimWorld=true`
  - 结果：**上述 6 个改动文件本身 0 警告 / 0 错误**；但工作区在本次修改前已存在未提交删除 `D Source/Sync/RuntimeStateProviders.cs`（连带 `RuntimePresentation.cs` 报 28 个 `CS0246` / `CS8338`：`RuntimePresentationScope` / `RuntimePresentationSnapshot` / `RuntimePresentationControlView` / `RuntimePresentationBatch` / `IRuntimePresentationPlayback` 缺失），且 `git checkout --` 被删除守卫暂停。
  - 当前 `D:\rimmod\RimStream\1.7\Assemblies\RimCoop.dll` 仍为上一版构建产物：`3,543,040 B` | SHA-256 `E4EF928802D61221B929BA8850C3051AEBCE6A03360C79CFB4D3F96A888C7937`。
  - **待确认**：确认恢复 `Source/Sync/RuntimeStateProviders.cs` 后重跑 Release 编译以生成新 `RimCoop.dll` 大小与 SHA-256。

### 架构审查包 A：`RimCompatBatchRunner` 归因隔离与台账去噪（2026-12-23，暂未覆盖 Live DLL）
- **改动范围（共性通用层，零单 Mod 补丁；完整保留 `80FB2975` 的 `HaulExplicitly` 离图守卫、无上限 BFS、`skipAlreadyTested` 硬编码 `true`、P0 修复、`PopupAutoCloser.cs`；未覆盖 Live DLL / 未杀进程 `90752`、`71516`）**：
  1. `CompatLogCapture.cs`：新增全局背景异常指纹集合 `KnownBackgroundNoiseSentinels`（`OverlayDrawer`、`AlienComp.UpdateColors`、`non-converging ComponentValueDrift`、`[RimIris]`/`RimIris`、`InvokeCompUpdateOverlaysIfPresent`），以及 `IsKnownBackgroundNoise`、`ComputeMessageFingerprint`、`StripBackgroundNoise`。
  2. `CompatBatchEngine.cs`：
     - 启动时增加短基线空跑采样（`50ms`），自动收集全局背景异常指纹到 `_baselineBackgroundFingerprints` 并初始化去重计数 `_backgroundNoiseCounts`；切片间反复出现的 `batch:harness_gap` 指纹亦动态纳入基线。
     - 切片间 `GapDelta` 与切片内无直接 C# 异常的用例均通过 `StripBackgroundNoise` 剥离背景噪声：剥离项仅按去重计数记入 `batch:background_noise`，不再污染同切片的 `hediffs` / `abilities` / `buildings` 具体 `def` 条目。
     - `GetStatus()` 与快照导出新增 `backgroundNoiseCount`、`backgroundNoiseUnique`、`topBackgroundNoise`。
  3. `CompatModels.cs`：`BatchSnapshotFile` 新增 `BackgroundNoiseCount` 与 `BackgroundNoiseUnique`。
  4. `CompatLedger.cs`：
     - `LedgerEntry` 新增 `SymmetryBucket`（`dual_pass` / `dual_fail` / `sync_fault` / `host_only_noise` / `mod_def_error` / `client_only_fail` / `background_noise`）。
     - `RecomputeAggregate` 区分 `Host=fail / Client=pass` 的单端背景噪声与 Mod 自身 Def/代码错误（`host_only_noise` / `mod_def_error`），不与 `RimCoop` `sync_fault` 混桶；`batch:background_noise` 归入 `desync` 类别且不计入 `failingEntries`。
     - `compat_ledger_summary.md` 新增 `## By Symmetry Bucket` 汇总表。
  5. `CompatCaseExecutor.cs`：在 `ExerciseThingDef` 为 `buildings` 补充通用前置守卫（缺实时地图 `isolated:building_missing_live_map`、缺默认材料 `isolated:building_missing_default_stuff`、无合法生成格 `isolated:building_no_valid_spawn_cell`、以及 `GenSpawn.Spawn` 抛出 `InvalidOperationException("Sequence contains no elements")` 时安全清理并降级为 `skip`：`isolated:building_missing_prerequisite_context(...)`）。
- **构建与校验**：
  - 命令：`dotnet build -c Release -warnaserror --disable-build-servers -p:UseSharedCompilation=false -p:SkipDeployToRimWorld=true`（`exitCode=0`，**`0` 警告 / `0` 错误**，`4.40s`）
  - 产物：`D:\rimmod\rimdevtools\bridge-tools\RimCompatBatchRunner\bin\Release\RimCompatBatchRunner.dll`
  - 大小：**`501,760` B**
  - SHA-256：**`C2708A1CDCB1D5EA2C076DFCF6FD42B5298535EC88B25AD428871BFA69333249`**

### Host R1 43.6 分钟持续运行快照（`t=2,614.9s`，`designator` 深扫中）
- **Host R1（`ui_uncapped_20261223_043006_host`）**：`state=running`, `steps=3,339`, `dedup=111`, `skip=83,410`, `err=49`, `syncF=156`, `gap=12`, 内存稳定 `4,011 MB`（`Responding=True`）。
- **专项回归核查**：`TransportShip.Dispose()` = `0`，`HaulExplicitly` NRE = `0`。
- **根因分布**：仅 `2` 个根因簇（`rc_4A060C31FB6AF5A4` `AnimalTab` 与 `rc_749A1080D187A76B` 非收敛 `ComponentValueDrift`），过去 8.3 分钟仅新增 `1` 例 `gap`/`4` `syncF`。

### Host R1 优雅停止与本轮双端无上限 BFS 最终台账对比（2026-12-23，双端已停跑）
- **规则执行**：按用户最新强指令“任意一端停就全停，不要单跑”，已通过 `rimbatch/ui_explore_stop` 优雅停止 **Host R1 (`ui_uncapped_20261223_043006_host`)**，台账已正常 flush 落盘；RimWorld 进程 `90752` / `71516` 均保持存活，未强杀、未触发修复或重启。
- **双端最终汇总**：
  - **Host R1**（`state=stopped`）：`steps=3,517`, `dedup=111`, `skip=93,262`, `err=49`（`error=36`, `sync_fault=13`）, `syncF=156`, `gap=12`, 耗时 **`2,997.26s`**（~50.0 min）。
  - **Client R1**（`state=failed`）：`steps=2,154`, `dedup=73`, `skip=52,131`, `err=7`, `syncF=0`, `gap=6`, 耗时 `1,748.9s`（`world_resync_reset` + `RimIris`）。
  - **Client R2**（`state=failed`）：`steps=40`, `dedup=80,082`, `skip=82,670`, `err=63`, `syncF=0`, `gap=32`, 耗时 `120.09s`（`AlienComp.UpdateColors` 逐帧异常风暴）。
  - 回归专项：双端 `TransportShip.Dispose()` = **`0`**，`HaulExplicitly` NRE = **`0`**。
- **最终根因指纹全集（共 `6` 个，Host `3` + Client `3`）**：
  - Host `rc_4A060C31FB6AF5A4`（`36` 例）：`AnimalTab` `Command_HandlerSettings:训练员：任何` NRE（`Command_Action.ProcessInput`）。
  - Host `rc_749A1080D187A76B`（`11` 例 `sync_fault`）：`RimCoop.Sync.MirrorSyncRuntime.OnHostPacketReceived [0x51]` 非收敛 `ComponentValueDrift`（`Ratkin 750288`, `MA_Gnaut 750487`, `Kiiro_Race 751146/751224`, `Sheep 751162/751167` 等）。
  - Host `rc_DC769BA2D78C5B90`（`2` 例 `sync_fault`）：`EntityRetryExhausted` 全量世界快照回退（`thingId=53535 MissingOnClient`, `thingId=873 PawnHoldingDrift/ComponentValueDrift`）。
  - Client `rc_A12E8A03B501C353`（`6` 例）：`FloatMenuOptionProvider_Trade.GetOptionsFor` NRE（`FloatMenuMakerMap.GetProviderOptions [0x1C5]`）。
  - Client `rc_E1AACEE82A2DE041`（`1` 例）：`world_resync_reset(gameChanged=False, prevMapId=0, newMapId=-1)`。
  - Client `rc_38B80A9AC0C7B990`（`57` 例）+ `rc_1DC8B6F410B852E1`（`6` 例）：`AlienRace.AlienPartGenerator.AlienComp.UpdateColors()` `InvalidOperationException` 逐帧异常风暴（`[Ref 73818931]`）。
- **最终台账前后对比**（`updatedAtUtc=2026-12-22T21:20:05.5941435Z`）：
  - `totalEntries`: `41,851` → **`47,520`**（**`+5,669`**）
  - `uiEntries`: `1,875` → **`7,270`**（**`+5,395`**，约 **3.9×**）
  - `defEntries`: `39,533` → **`39,801`**（**`+268`**）
  - `desyncEntries`: `443` → **`449`**（**`+6`**）
  - `hostCoveredEntries`: `40,365` → **`44,023`**（**`+3,658`**）
  - `clientCoveredEntries`: `29,770` → **`31,842`**（**`+2,072`**）
  - `dualCoveredEntries`: `28,284` → **`28,345`**（**`+61`**）
  - `failingEntries`: `3,855` → **`3,937`**（**`+82`**）

### 2026-12-23 双端实机验收与销项回填（`RimCoop.dll` SHA-256 `4A27256B6F604A0E9226308E91530319B56087E1B4E421BAFF266FF80E4F9ADF`）
- **证据路径**：`_Work/live-qa-20261223/report.json` 与 `_Work/live-qa-20261223/summary.md`（收尾 `RimWorldWin64=0`、临时截图 `0`、全局 `ModsConfig.xml` `C5AE7141...` 未变）。
- **`ARCH-REV-NEW-01`（`KeepComps` 五类自愈）**：**实机通过 / 已销项**。配合 `FIX-01`（`Source/Sync/SectorIntegrityReconciler.cs` `MixThingList` 新增 `includeChildComps=false`，引用边内 Pawn 仅哈希结构字段，消除 `EntityRetryExhausted` 全量重载风暴，`snapshotFallbacksTriggered=0`），实机注入 `pawn_inventory`（`889/Ratkin`）、`pawn_health`（`889/Ratkin`）、`comp_value`（`2427/Wall`）、`comp_ref`（`41099/AT_ErodedRuin`）、`missing_thing`（`2346/RF_SapphireRing`）均在 ~`2.1s` 收敛且 `deltaFallbacks=0`。
- **`ARCH-REV-NEW-02`（短断线 3s 与 `drop_client_socket` 恢复）**：**死锁已修复并实机验证 / 零重载仍待追查**。新增 `FIX-03`（`Source/Sync/ShortDisconnectReplayService.cs` `EvaluateCompletedVerifyReportOnHost` 对当前验证轮 `reportSeq < targetSeq` 改为干净回退 `HistoryGapOrBaselineInvalid` 并补充客机 replay 失败帧日志）后，3s `stop_session -> join_room`（21 字符/63B UTF-8 名）与 `drop_client_socket`（10.8s 自动恢复 `ready=True`）均不再永久卡死在 `AwaitingVerifyReport` 并追平 `seq=3083` / `3658`。已捕获客机 replay 中止帧：`seq=2401 innerType=ThingRefreshScribe len=949` 在 `ClientSyncApplier.HandlePacketCoreWithOutcome` 返回 `false`。
- **5 道离线门禁（终版）**：Release `-warnaserror` `0W/0E`、`run_offline.py` `8/8`（`1905 passed`，`_Work/offline/20261223-070738-039628Z`）、`UniversalChecks --contracts` `97/97`、`--interaction-six AManaOdyssey.dll` `20/20`（929 types, Registered=9, Candidate=55, Review=62）。
- **未验/受阻项**：`RimCompatBatchRunner dual_roundtrip`（13 类 + 80 步）因本轮 GABS 桥未注册 `rimbatch/*` 工具（`missing_required_tools`, `residuals=0`）诚实保留待验；客机缺包只读回归与 `AManaOdyssey` 开关实机重启对照未在本轮执行。

### 2026-12-23 Round-2 独占实机闭环与修改历史留痕（`RimCoop.dll` `4A27256B...` → `279BD3801BE46F92A76A8D931C4CF66CAD5C21AB033D4B3CFAD1D3D09BDEC36C`）
- **保留说明**：以上 Round-1 记录完整保留不删除；以下按条增量追加 Round-2 根因定位、修复摘要、单测与实机前后对比证据。
- **二进制与配置基线**：
  - `RimCoop.dll`：旧 `4A27256B6F604A0E9226308E91530319B56087E1B4E421BAFF266FF80E4F9ADF` → 新 **`279BD3801BE46F92A76A8D931C4CF66CAD5C21AB033D4B3CFAD1D3D09BDEC36C`**（`3,804,672 B`，`rimdeploy.py` `MATCH=True`，`0` 备份）。
  - `RimCompatBatchRunner.dll`：新 **`DD7BE2263E2E5DEA736CE071C6CDC5C00FC99B08BFB0AFFD742E111C706A652C`**（`bin\Release` == `BridgeTools`，`MATCH=True`，`0` `.old.dll`）。
  - `ModsConfig.xml`：隔离 Host/Client 均为 `91027AA38E02B18E674EDF7F01515CC0326709B7A3C7DB2EA01EDF887ED950FE`；全局 `C5AE714171843FD38D89B74F2E89D27F27290B9167D32B327DFF5F432424CA89` 未变。
- **代码修复与离线单测（`ARCH-REV-NEW-02` Root Cause A + B）**：
  1. **Root Cause A（`seq=2401 ThingRefreshScribe` 首帧中止）**：
     - `Source/Sync/ThingScribeSerializer.ThingsAndComps.cs`（`lines 1294-1699`）：保留原 4 参与 5 参 `TryRebindUnresolvedCompThingReferences` 签名与契约（含 `T6-05` 断言 `!complete && diag.Contains("unprovableOmitted=")`），新增 6 参重载输出 `out int unresolvedReferenceCount`（`thingNode == null` 时置 `1`，正常返回置 `rejected`）。
     - `Source/Sync/TargetedIntegrityRepairer.cs`（`TryRebindUnresolvedThingReferences`, `lines 1034-1047`）：改调 6 参重载并返回 `unresolvedReferenceCount == 0`，避免 `unprovableOmitted > 0` 的动态 Scribe 默认值误判为 `MissingDependency` 中止重放。
     - `Source/Sync/ClientSyncApplier.EntitiesAndVisuals.cs`（`ApplyThingRefresh`, `line 755`）：`IsClientCatchingUp` 期间跳过 `IsInspectSuppressed` 延迟。
  2. **Root Cause B（`Plant`/`Filth` 零字段标记组件淹没扇区摘要）**：
     - `Source/Sync/SectorIntegrityReconciler.cs`（`IsEligibleIntegrityEntity`, `lines 1201-1235`）：无条件排除 `Plant` / `Filth`（按类型及 `ThingCategory`）；对非 `Building`/`Pawn` 的 `saveCompressible` `ThingWithComps` 新增 `HasDigestRelevantComponent(twc)`，要求至少含 `IThingHolder`/`CompAffectedByFacilities`/`CompAssignableToPawn` 或 `GetDigestFields(comp.GetType()).Length > 0` 的组件。
  3. **测试工具修复（`D:\rimmod\rimdevtools\bridge-tools\RimCompatBatchRunner\run_live_sweep.py`）**：
     - `verify_preflight_gates` 调用 `games_tool_names` 补传 `"query": "rimbatch"`（修复超过 50 个工具截断导致 `missing_required_tools`）。
     - `parse_tool_names` 增加 `_rimbatch_` → `rimbatch/` 归一化。
     - `call_checked_game_tool` 增加 `_normalize_camel`（修复 `RimCompatBatchRunner` 返回 PascalCase 键导致 `digest_binding_invalid` / `invalid_integrity_comparison`）。
  4. **新增离线单测**：`Tests/Universal/Round4RepairAndKeepCompsChecks.cs` 新增 `ArchRevNew02_UnprovableOmittedAndEligibility`（验证 5 参契约保留、`TargetedIntegrityRepairer` 放行 `unprovableOmitted` 且对真实缺失 `Thing_` 引用仍返回 `false`，以及 `Plant`/`Filth`/`saveCompressible` 零字段标记组件被排除）。
- **5 道离线硬门禁（`0` 个 `RimWorldWin64`）**：Release `-warnaserror` **`0W/0E`**；`run_offline.py` **`8/8`（`1,907` passed：`Command 39`, `Gameplay 51`, `Native 6`, `Mirror 13`, `Net 942`, `Sync 276`, `UiBridgeTools 15`, `Universal 565`）**；`--contracts` **`97/97 PASS`**；`--interaction-six AManaOdyssey.dll` **`20/20 PASS`**（`929 types, Registered=9, Candidate=55, Review=62`）。
- **Round-2 实机复测前后对比（570 Mod，`coop_safe_latest.rws`，`1x`）**：
  - **Group 3 (`g3_full.py`)**：修复前 `catchupInPlaceRepairsSent=0`（帧 1 中止 + 野生植物洪水）；修复后两项均推进至 `catchupInPlaceRepairsSent=1`！但**零重载仍未完全闭环**（`resumeSucceededCount=0`, `resumeFallbackCount=2`, `sawLoading=true`）：
    - `short_disconnect_3s`（21 字/63B UTF-8 中文名）：`lastFallbackReason=HistoryGapOrBaselineInvalid`（`reportSeq=3370, isReverify=True, targetSeq=3386, repairAttempted=True`）。
    - `drop_client_socket`：`lastFallbackReason=PostCatchupIntegrityMismatch`，残留已从万级植物收敛至 5 个 `Ratkin` Pawn（`873, 877, 881, 885, 889`）+ 3 个空字段 `CompManaWarded`（`2828, 2829, 2841`）。
  - **Group 2 (`RimCompatBatchRunner dual_roundtrip 5 80 ""`)**：Preflight **全过**（双端 `22/22` `rimbatch/*` 工具、内存==磁盘哈希、Host **FPS `60.41` (P50 `58.72`, P95 `60.04`) / TPS `59.96`**、Client **FPS `12.11` 尖峰 (P50 `42.2`, P95 `51.09`) / TPS `58.51` (P50 `59.73`, P95 `59.97`)**、`activeIsolatedFaultCount=0`、`totalTrackedFaultCount=0`、`snapshotFallbacksTriggered=0`）。基线收敛等待 3 probes（`20.05s`）超时（`automatedPlatformPassed=false`）。独立 `coop_compare_integrity`（`_Work/live-qa-20261223/r2_final_integrity_compare.json`）：**`HostEntityCount=3515`, `ClientEntityCount=3515`, `StructuralInSync=true`（`0` 结构差异、`Missing=0`/`ExtraGhost=0`/`DefMismatch=0`/`HoldingDrift=0`/`ReferenceDrift=0`/`PawnHealthDrift=0`），仅 `12` 个非结构 `ComponentValueDrift`（5 `Ratkin` + 6 `Corpse_Human` + 1 `RawBerries`）**。
  - **Group 4 & 5 节点 Python PIL 截图**：`pil_shots.py` 捕获 5 节点 10 张配对 PNG（Host `1280×757 std 64.05–65.1`、Client `960×541 std 72.23–73.69`、`meanAbsDiff 19.97–21.64`、`pctDiffGt15 18.21–18.59%`），**未调用 `inspect_image`**，逐张立即删除（磁盘残留 `0`）。
  - **Group 5 隔离客机缺包测试**：仅在 `.verify\client-runtime\Config\ModsConfig.xml` 临时移除 `visiblewealth.1trickpwnyta`（569 vs 570），Host 日志确认 `peer=6 handshake=missing=1, orderDiff, defsDiff hostFp=90F2... clientFp=5821...`，客机 +3s 鉴权、+9s 干净断开（双端 0 崩溃，Host 保持 `Playing`；同时记录副发现：`TianTi.ch.visiblewealth` 未同步移除触发版本不兼容提示）；测后已立即恢复客机 `ModsConfig.xml` 至 SHA-256 `91027AA38E02B18E674EDF7F01515CC0326709B7A3C7DB2EA01EDF887ED950FE`（`MATCH=True`）。
  - **磁盘原始 `launch.log` 审计**：`rimstream-host` `685,785 B / 8,027 行`（`rimCoopExc=0, harErr=0`），`rimstream-client` `595,486 B / 7,188 行`（`rimCoopExc=0, harErr=0`）；双端进程 `0` 残留。
- **遗留新发现（保留待后续收口）**：
  - `ARCH-REV-NEW-02` 虽已推进 `catchupInPlaceRepairsSent: 0 -> 1` 且 `StructuralInSync=true`，但需继续解决：（1）`short_disconnect_3s` 二次复核 `reportSeq < targetSeq`（16 帧窗口差）；（2）5 名 `Ratkin` Pawn + 3 个 `CompManaWarded` + 6 个腐烂 `Corpse_Human` + 1 `RawBerries` 的非结构漂移，方能达成 `resumeSucceededCount >= 2` 零重载与 `dual_roundtrip automatedPlatformPassed=true`。
  - `rimcoop/status` 与 `rimcoop/set_compat_adapter` GABP 工具名在当前桥中不存在（实际暴露 4 个 `rimcoop_*` 工具），`AManaOdyssey` 开关实机热切换待补对应工具入口。

### 2026-12-23 Round-3 全图零漂移与短断线真零重载收敛回执（`RimCoop.dll` `279BD380...` → `2BD1E9E175E026FEC1C5AFC1565173C07DC40AD32FDB867ACE1DAE71DADC16E7`）
- **二进制与配置基线**：
  - `RimCoop.dll`：**`3,808,256 B`**，SHA-256 **`2BD1E9E175E026FEC1C5AFC1565173C07DC40AD32FDB867ACE1DAE71DADC16E7`**（`rimdeploy.py` `overwrite-in-place-no-backup` `MATCH=True`，`changed=[]`，`0` 备份）。
  - `RimCompatBatchRunner.dll`：SHA-256 **`9EE83678B7BDC3D49A86EE4348DF18BDCF04CDC351F05F7EA91E7DA6A9E1539B`**（`MATCH=True`）。
  - `ModsConfig.xml`：隔离 Host/Client 均为 `91027AA38E02B18E674EDF7F01515CC0326709B7A3C7DB2EA01EDF887ED950FE`；全局 `C5AE714171843FD38D89B74F2E89D27F27290B9167D32B327DFF5F432424CA89` 未变。
- **代码修复与 5 道离线门禁（`1,911 / 1,911 PASS`）**：
  1. **12 个常驻非结构漂移通用根因清零（零单 Mod 硬编码）**：`ComponentEffectAnalysis.TryCollectPersistedFields` 收紧至 `IlOpCodes.Ldflda`；`SectorIntegrityReconciler.CollectPostLoadHelperOverwrittenValueFields` 排除 `PostExposeData` 非 Scribe 辅助方法覆写的值字段（如 `CompRunAndGun._disabled`、`MobRankComponent` 迁移标记），并统一 `null` 与空引用 `IList`（`Count == 0`）哈希；`HostSyncPublisher.IsCoreVisualScanCandidate` 放开零字段标记组件（如 `CompManaWarded`）实体的 `O(1)` 耐久/腐烂快速脏扫描。
  2. **短断线追赶与 `Pawn` 原位补修闭环（`ARCH-REV-NEW-02` / `R4-02` / `R4-03`）**：`ShortDisconnectReplayService` 新增 `CatchupPhase.SendingRepairFrames = 7` 按预算/背压连续排空补修日志帧后再发 `isRepairReverify: true` 请求，并在 `EvaluateCompletedVerifyReportOnHost` 对在图 `Pawn` 将 `PawnHoldingDrift` 纳入 `PawnCatchupRepairableMask`；`ThingScribeSerializer.TryRefreshPawnAllegianceInPlace` 补齐 `healthTracker`（`healthState` + `hediffSet` + `DirtyCache()`）原位刷新并在 `ThingListMatchesInnerListXml` 比对堆叠物品 `stackCount`。
  3. **5 道离线硬门禁全绿**：Release `-warnaserror` **`0W/0E`**；`Tests/run_offline.py` **`8/8`（`1,911 passed`：`Command 39`, `Gameplay 51`, `Native 6`, `Mirror 13`, `Net 942`, `Sync 276`, `UiBridgeTools 15`, `Universal 569`，`_Work/offline/20261223-101947-177586Z`）**；`--contracts` **`97/97 PASS`**；`--interaction-six AManaOdyssey.dll` **`20/20 PASS`**。
- **Round-3 570-Mod `coop_safe_latest.rws` 实机收敛结果（严格 `1x` Normal）**：
  - **`R4-01`（已销项 `[x]`）**：`host_start(autoApproveJoin: false)` 下未批准客机 `pendingHostTransfers=0, snapshotProgress=0, isMirrorWorldReady=false, isMirrorWorldLoading=false`；`manage_peer(approve_all)` 后 `13.8s` 就绪入图。
  - **全图零漂移对账（`final_paused_compare.json`）**：**`HostEntityCount=3,522, ClientEntityCount=3,522, HostStateSeq=ClientContiguousStateSeq=1052, HostIntegrityHash=ClientIntegrityHash="5D5EAC0599370761", CompValueDrift=0, StructuralInSync=true, NonStructuralInSync=true, FullInSync=true, Diffs=[]`**。
  - **`ARCH-REV-NEW-02` / `R4-02` / `R4-03` / `T6-QA-04`（已销项 `[x]`，`g3_full_results.json`）**：`3s stop_session -> join_room`（21 汉字 `63 B` UTF-8，`681.134 ms`, `1,089,212 B`, `seq 18768->19026`）与 `drop_client_socket`（`170.035 ms`, `255,708 B`, `catchupInPlaceRepairsSent: 1->2`）**双场景均达成 `sawLoading=false`（0 次世界重载）、`resumeSucceededCount=2`、`resumeFallbackCount` 增量 `=0`、`lastFallbackReason="None"`**。
  - **`ARCH-REV-NEW-01` / `ARCH-REV-QA-03`（已销项 `[x]`，`final_g1_keepcomps.json`）**：`pawn_inventory`（`2.09s`）、`pawn_health`（`2.10s`）、`comp_value`（`5.59s`）、`comp_ref`（`2.10s`）、`missing_thing`（`3.30s`）**`5/5` 全部原位收敛且 `deltaFallbacks=0`**。
  - **`R4-08` & `1x`/暂停遥测 & 5 节点 PIL 截图**：客机连续 `24/24` 轮窗口开关 `verseErrorsDelta=0, activeIsolatedFaultCount=0`；`1x` Host send `P50 60.98 / P95 97.90 KB/s`、Client scan `P50 0.925 / P95 1.499 ms`；5 节点 10 张 PrintWindow 截图（Host `1280×757 std 63.19–63.84`、Client `960×541 std 74.82–76.21`）全部非空白并即刻逐张删除（残留 `0`）。
  - **磁盘原始 `launch.log` 审计**：Host（`619,040 B / 7,509 行`）与 Client（570-Mod `527,597 B / 7,711 行`；569-Mod `148,670 B / 1,603 行`）中 `Catch87=0, Catch88=0, AlienComp.UpdateColors=0, scenario signal refresh failed=0, ObjectDisposedException=0, EntityRetryExhausted=0`；收尾 `RimWorldWin64=0`。
- **诚实保留边界**：
  1. `dual_roundtrip 5 80 ""`（`dual_roundtrip_receipt_final.json`）：Preflight（Host `FPS 59.98 / TPS 60.0`、Client `FPS 53.72 / P50 56.7`）及基线全图收敛（`0` 漂移）已通过，跑后全图亦保持 `3,537/3,537`（哈希 `07884E3D280BE0A5`, `fullInSync=true`），但首例 `buildings:hailuan.customquestframework:QE_SubMap_Burrow` 在无关联子图沙盒孤立 `Destroy` 时报 `cleanupErrors=1`（`cleanupConfirmed=true, unconfirmedResiduals=[]`）及客机 `Removing haul destination that isn't registered 储存区 4` GABS 待确认拦截，故 `automatedPlatformPassed=false`（待批跑器排除需子图上下文的 `SubMap` 传送洞或自动确认 GABS 注意力项后复跑全套 7 类 roundtrip）。
  2. `569`-Mod vs `570`-Mod 缺包测试（`g5_missing_mod_results.json`）：房主下发 `DefCatalogSync (77,705 B, missingMods=1, entries=72)` 与世界快照（`15,897,057 B`）、客机应用目录并置 `modCompat.isClientCompatibilityActive=true, missingModCount=1` 均已实机验通，但因客机 569-Mod 启动 `LongEvent` 尚未结束（日志 `Deferring native mirror load ... until active LongEvent completes`）在 `121.7s` 窗口到达时未完成入图，入图后降级实体只读拒写计数（`rejectedWriteCount > 0`）仍保留待验。
  3. `R4-06`（`> 8,192` 实体实机大地图）、`R4-08`（`T5-03c` 模组抽奖窗绑定）、`T7-QA-04`（一主两客第 3 实例）及 `T5-QA-01..08` 特定 Mod 专属存档项保持 `[ ]` 待验。
