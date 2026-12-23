# Task 6 · 架构收敛与性能优化

[编码总表](../task.md#task6) · [登记写窗](round3-allocation.md#task6-allocation) · [T5 交付与依赖](task5.md) · [R4 回归](fix-backlog.md#r4-review) · [双端验收](#acceptance)

原始审查基线为 `34f6027`。本轮按 `7773021` 及工作区源码调整 05 和 12，优先修复[整包实测故障](fix-backlog.md#L1145)。旧版报错需要在实际候选构建上复验。

## 设计边界

| 职责 | 保留的权威入口 | 本轮要消除的重复 |
| --- | --- | --- |
| 会话与传输 | 房主审批、同房间恢复身份、可靠状态水位、可丢弃表现帧 | 重连突发发送与同一最终状态的重复传输 |
| 状态镜像 | 每个数据域由一个发布者决定增量、全量与重试，客机按依赖应用 | 多处独立判断脏位、重复序列化与重复清洗 |
| 输入与结算 | 原生意图、受限配置编辑共用身份、权限和事务，房主决定业务结果 | 一次操作同时走意图、观察器和生成物回传 |
| 表现 | 瞬时事件、本地动画、持续投影、绘制流保留各自数据格式 | 重复调度、重复绘制、遗漏清理 |

复用现有 `ComponentIdentity`、`EntityLookup`、`HostInteractionBus`、`HostTransactions` 和故障记录。按 [AGENTS.md](../../AGENTS.md) 保持第三方零硬依赖，不为单个模组或物品新增 Harmony 特判。优先改现有入口。改变线格式时说明版本协商、旧端行为和回退条件，保留已退役编号。对照验证只能重复计算，不能重复执行业务、发包或应用状态。

<a id="dispatch"></a>
## 开发子代理分派

1. 调度者先核对 [协作规则](README.md) 与 [现有写窗](round3-allocation.md)。每个子代理只领取一个编号，登记具体文件后再写。下文列的是候选文件和只读参考，实际占用以登记为准。保留并行会话修改，不重置工作树。
2. **先做兼容修复。** Sync 写者在 [T7-03](task7.md#t7-03) 和 [05a](#t6-05) 间串行修改同一序列化文件，Commands 写者先做 [12a](#t6-12)，配合 [T7-06](task7.md#t7-06) 复现。兼容回归前暂停字段快路径切换与观察器删减。后续再按原优先级推进 01～04、06～11 和本轮留存的优化。
3. 同目录同一时段一名写者。额外涉及 `Source/Core`、`Source/Mirror`、`Source/Net` 先协调。回归文件下文以 `Tests/Universal/` 为默认根目录。同一测试目录、`Program.cs`、项目文件、共享构建输出和总板由集成人员串行写入。开发者可在独立临时目录验证自己的改动，不覆盖其他会话正在使用的发布产物。
4. 每项先补能暴露旧问题的用例，再改实现并记录旧路径退出条件。按[离线与交接要求](#handoff)回填。未验证的能力保留明确兜底或只读降级，附上触发条件与计数。禁止用吞异常、跳过对账或静默重载换取通过。

**可直接复制的分派指令**

> 领取 `T6-XX`。先读项目 AGENTS.md、Docs/task/README.md、当前协同板和本卡关联的 T5/R4 回执。核对依赖与写窗，登记精确修改路径，仅实现本卡并补回归。其他会话也在开发，保留其修改。报告旧路径退出条件、测试命令与退出码、未测边界和待合入文件，最后释放写窗。开发任务不包含部署或占用双端实例。

## P0 · 权威边界和重复工作

> **Side A 复审回执（2026-12-22，仅 Side A 卡：`T6-02 / T6-07 / T6-08 / T6-10 / T6-12`）**：`UniversalChecks.csproj` 保持 `0` 个 `<Compile Remove>`；`T6-02`（`WindowSettlementChecks` `5/5`）、`T6-07`（`Round4RecoveryAndDigestChecks` `8/8`）、`T6-08`（`T608a/T608b_08c` 全绿，已修复测试夹具 `OutfitDatabase` 无 Defs 初始化 NRE）、`T6-10`（`CompatBridgeAuditChecks` `2/2`）、`T6-12`（`T6_12a/b/c/d` 全绿，已在 `UniversalGizmoInteractionObserver.CapturePawnGearSlots` 对空 `equipment`/`inventory`/`apparel` 返回空字典防御，未弱化断言）全部 **PASS**。未改 Side B 文件。
>
> **Side B 集成与收尾回执（2026-12-22，`dev-sideB-integrator` → Side B Final Cleanup）**：`RimCoop.csproj` Release `-warnaserror` **`0W/0E`**（`.verify/sideB-bin/RimCoop.dll`）；`SyncChecks` **`276/276 PASS`**（`0` `<Compile Remove>`，含 `92a..92f` 与 `92g-1..92g-11`）；`UniversalChecks --contracts` **`97/97 PASS`**；`UniversalChecks` **`562/563 PASS`**（唯一残留 `EDGE22_GlobalDiff_FailedSendIsNotReportedAsEmitted` 属 Side A `Source/Commands/UniversalGizmoInteractionObserver.cs:825` `T6-12c` 守卫拦截 `Command_Action` 子类，未触碰 Side A）；`--interaction-six` **`19/20 PASS`**（残留 `Interactions_ManaForgeActualDefLifecycle: replacement failed`）；`python Tests/run_offline.py` **`7/8` 套件 100% PASS（`1904` passed）**。Side B 全部 14/14 卡离线门禁 PASS：`T6-01`、`T6-03`（`4/4`）、`T6-04`（无 Tick 懒失效/读时刷新 `92g-1..92g-11`）、`T6-05`、`T6-06`（`1/1`）、`T6-09`、`T6-11`（`3/3`），以及 `ArchRevFollowup02`、`Perf09`、`SelfHealOpt03`、`Contract.World.*`（`9/9`）。实机待验。

<a id="t6-01"></a>
### T6-01 · 同一 Scribe 加载批次只清洗一次

**入口**　[TryLoadXml](../../Source/Sync/ThingScribeSerializer.cs) → [跨引用处理](../../Source/Sync/ThingScribeSerializer.CrossReferences.cs) → [ResolveAllCrossReferences 前缀](../../Source/Mirror/TolerantMirrorScribePatches.cs)。保留已经实现的目录直接查询和惰性索引。

- [ ] **01a** 记录每批加载的清洗次数、单引用与列表访问量、分配量。区分普通加载、镜像增量、独立容错加载和嵌套异常退出。
- [ ] **01b** 在引用播种、批次准备与 `beforeFinalize` 完成后共享一次索引。分别遍历 `idsRead`、`idListsRead`，收集修改后统一提交。保留日志条目、亲属、社交记忆、Job/Lord 以及待解析对象的不同处理策略。
- [ ] **01c** 同一批次已处理且集合未变时前缀跳过重复工作。未经过包装器的加载仍能独立清洗，失败或新批次不能复用旧标记。

**通过条件**　扩展 [MirrorReferenceChecks](../../Tests/Universal/MirrorReferenceChecks.cs) 和 [GenericRelayAndPlayLogChecks](../../Tests/Universal/GenericRelayAndPlayLogChecks.cs)。验证同批前向引用不被误删、悬空关系按原语义移除、普通引用置空、列表次序稳定、异常后下一批正常。给出相同输入下的访问次数和分配对比。

<a id="t6-02"></a>
### T6-02 · 窗口结算由房主计算结果

**依赖与入口**　先核对 [T5-02](task5.md#t5-02)、[T5-03](task5.md#t5-03) 和 [R4-08](fix-backlog.md#r4-08)，涉及既有成员时接 [T5-04](task5.md#t5-04)。从 [窗口副作用](../../Source/Commands/UniversalWindowSideEffectRelay.cs) 和 [配置分发](../../Source/Commands/UniversalConfigDialogRelay.cs) 的作用域 6～8 追至 [结算会话](../../Source/Commands/WindowSettlementSession.cs)、[交互总线](../../Source/Commands/HostInteractionBus.cs) 与 [资源计划](../../Source/Commands/HostMutationPlan.cs)。

- [ ] **02a** 列出事件、空投、新实体生成、既有实体移出容器、贸易发射的捕获点和提交点。区分客机拦截原方法与客机已经构造结果，明确每条路径唯一提交者。
- [ ] **02b** 针对可重建操作，仅提交稳定对象标识、选择参数、预期修订和操作 ID。房主复核可见性、权限、库存与资源占用，由房主执行原逻辑、随机选择、分配 ID 和发布结果。既有实体复用原身份，禁止克隆。
- [ ] **02c** 已迁移的操作关闭旧回传入口，房主拒绝绕过结算的对应旧载荷。无法安全还原的操作在本地执行前禁用并说明原因，保留预览、占位和关窗。失败或结果不确定时先对账，不重复扣费或发奖。

**通过条件**　扩展 [WindowSettlementChecks](../../Tests/Universal/WindowSettlementChecks.cs)、[HostMutationPlanChecks](../../Tests/Universal/HostMutationPlanChecks.cs)。双击、回车加关窗、动画回调、重连重试、两人争用、缺资源与缺包分别验证。成功仅扣一次且只生成一份，拒绝时双方无残留。记录还未迁移的路径及安全行为。

<a id="t6-03"></a>
### T6-03 · WorldPawns 统一检测与发布

**入口**　[PublishReferences、PollCoreSubstateVersions、PublishQuests](../../Source/Sync/HostSyncPublisher.SubstatesAndWorld.cs)、[发布顺序](../../Source/Sync/HostSyncPublisher.cs)、[WorldReferenceBatch](../../Source/Sync/WorldReferenceBatch.cs)。当前已有最多 16 个新增或状态转换的增量路径，先验证复用。

- [ ] **03a** 画出生命周期通知、轮询、任务快照、世界事件与强制刷新对同一签名、待发键和基线的读写顺序。每个有效发布周期共享一次检测结果，期间有新变更须重新判脏。
- [ ] **03b** 由一个发布入口选择新增、删除、死亡转换或完整快照。任务引用先于依赖对象解析完成，或纳入同一原子快照。发送失败的接收方保留重试或追赶资格，不能因其他人成功而丢失更新。
- [ ] **03c** 验证后移除重复轮询、跨路径清队列和多余序列化。保留初始基线、超限和索引失效时的全量恢复，记录原因及字节数。

**通过条件**　扩展 [WorldRelayChecks](../../Tests/Universal/WorldRelayChecks.cs) 与 [ArchRevLiveFollowupChecks](../../Tests/Universal/ArchRevLiveFollowupChecks.cs)。覆盖 0/1/16/17 人、死亡与移除、进入地图、同帧任务和角色变化、单个接收方拒收。稳态无重复包，单人正常进出不触发全量，任务引用与角色 ID 一致。

## P1 · 热点与恢复（05a 按 P0 先行）

<a id="t6-04"></a>
### T6-04 · 室温与真空变化按需刷新思绪

**入口**　[ApplyRoomTemperaturesPayload](../../Source/Sync/ClientSyncApplier.SubstatesAndReconcile.cs)、[RefreshSituationalThoughts](../../Source/Sync/ThingScribeSerializer.ThingsAndComps.cs)。[镜像限制](../../Source/Core/MirrorClientPatches.cs) 阻止模拟 Tick，不能依赖原版周期自行刷新。

- [ ] **04a** 分别统计扫描人数、失效人数和实际重算人数。先用受影响房间标记失效，复用现有显示查询或刷新路径，避免每个温度包都反射强制重算。保留温度绘层、真空组件更新和首次激活逻辑。
- [ ] **04b** 覆盖非选中角色、切换需求页、心情提示、暂停、换房和房间重建。冷暖与真空跨界后第一次读取就要正确。验证后才移除冗余阈值与弱表，避免仅刷新当前选中角色。

**通过条件**　沿用 [SyncChecks](../../Tests/Sync/Program.cs) 的室温用例，补镜像无 Tick 场景。稳定小幅波动不触发批量重算，跨界显示与房主一致，记录相同包序列下重算次数和耗时。

<a id="t6-05"></a>
### T6-05 · 先修组件省略值还原，再用字段摘要减少 XML 脏扫描

**入口**　[ScanModThingsForDirtyState](../../Source/Sync/HostSyncPublisher.EntitiesAndGrids.cs)、[字段与缓存](../../Source/Sync/HostSyncPublisher.cs)、[GetPersistedDigestFields](../../Source/Sync/SectorIntegrityReconciler.cs)、[CIL 分析](../../Source/Core/ComponentEffectAnalysis.cs)。复用 [R4-05](fix-backlog.md#r4-05) 的分析顺序回归。

- [ ] **05a · P0**　[KeepComps 重绑](../../Source/Sync/ThingScribeSerializer.ThingsAndComps.cs#L1336) 按 CLR 字段名找 XML 节点，缺失时使用 [CLR 零值](../../Source/Sync/ThingScribeSerializer.ThingsAndComps.cs#L1660)。现装 HAR 的 `headVariant`、`bodyVariant` 等 Scribe 默认值为 `-1`，`fixGenderPostSpawn` 的标签是 `fixAlienGenderPostSpawn`。这些是回归样本，先验证真实类型是否进入字段集。禁止把未发、改名、嵌套、未解析和声明默认值混为一类。优先复用原 `PostExposeData` 的加载语义，只有已知完整快照且能确认默认值时才复位。无法确认则保留已知值并请求完整刷新。
- [ ] **05b · P1**　共用字段发现和缓存，分开定义脏检测与自愈的字段集合。核对实体自身字段、继承、嵌套集合、容器、引用与顺序。自愈排除的 Tick 累加器或只读集合可能仍需发布。逐项标明原版反射字段用途。
- [ ] **05c** 在受控样本上同时计算快速摘要与原 XML，记录漏报、误报、未知类型、序列化次数、分配和扫描耗时。加入一次只变一个字段的用例。避免诊断双算进入默认热路径。
- [ ] **05d** 仅对已证明可覆盖的对象使用摘要。变化后复用当次有效序列化结果，未知类型、分析失败或缓存失效走有预算的 XML 检查。保留事件通知、主动对账与既有时间预算。逐个移除已无独立用途的字段反射。

**通过条件**　先把 [KeepComps 的引用测试](../../Tests/Universal/Round4RepairAndKeepCompsChecks.cs#L292) 扩到非零默认值、别名、有意省略、差量缺字段和显式空值。对照原生完整加载及连续两次原位刷新，验证字段值、外观和 [T7-05](task7.md#t7-05) 的双端差异。原有运行时缓存保留。再扩展 [ComponentEffectChecks](../../Tests/Universal/ComponentEffectChecks.cs) 和 [SelfHealingOptimizationChecks](../../Tests/Universal/SelfHealingOptimizationChecks.cs)。启用快速路径的回归样本有效变化零漏报，未变化样本的 XML 调用量下降。报告分配、耗时分位数及仍走慢路径的类型，不能把未知类型记为无变化。

<a id="t6-06"></a>
### T6-06 · Ideos 统一成员和内容变更

**依赖与入口**　复用 [03](#t6-03) 的发布和失败重试规则。对照 [ComputeIdeosListSignature 与 ComputeIdeosSignature](../../Source/Sync/HostSyncPublisher.SubstatesAndWorld.cs)、[新增信仰处理](../../Source/Sync/WorldReferenceBatch.cs)、[客机原位刷新](../../Source/Sync/ClientSyncApplier.SubstatesAndReconcile.cs)。

- [ ] **06a** 一个发布者同时判断 ID 集合与同 ID 内容修订，区分新增、移除、修改及管理器全局设置。追踪配置提交和常规同步的基线，避免重复发送。
- [ ] **06b** 保留现有完整内容刷新直到增量覆盖得到证明。先确保引用可解析，再原位更新已有信仰及依赖缓存。核对重复内容、失败重试及相同 ID 的连续改革后，再退出重复轮询。

**通过条件**　扩展 [WorldRelayChecks](../../Tests/Universal/WorldRelayChecks.cs)。同一 ID 下修改名称、图标、模因、发展点和改革次数均能回流。混合新增与修改时，小人与派系引用有效，下一周期无重复全量包。

<a id="t6-07"></a>
### T6-07 · 重连发送背压与历史帧合并

**入口**　[恢复服务](../../Source/Sync/ShortDisconnectReplayService.cs)、[发送队列](../../Source/Net/StreamTransport.cs)、[恢复接入](../../Source/Mirror/MirrorWorldBootstrap.cs)。先回归 R4-01～03、06。30 秒、8192 帧、32 MiB 为历史保留上限，发送队列另有限制。位姿包不在重放列表内。

- [ ] **07a** 分别记录历史缺口、淘汰、发送队列深度与字节、拒收、断链、验证失败及恢复耗时。先复现原因，不能把 `TransportSendFailed` 一律归因于历史容量。
- [ ] **07b** 将连续突发发送改成按接收方、帧和字节预算推进。队列暂满时保留游标，恢复后继续。处理超时、离房、房主仍在发布的新尾帧与其他在线客机公平性。
- [ ] **07c** 只合并已证明可替换的同一对象最终状态。生成、删除、容器转移、跨对象依赖、事务和世界事件作为顺序边界。若协议无法证明连续覆盖区间，保留原帧，禁止直接跳号或提前确认。

**通过条件**　扩展 [恢复回归](../../Tests/Universal/Round4RecoveryAndDigestChecks.cs)、[网络队列回归](../../Tests/Net/Program.cs)。覆盖慢发送、队列暂满、重复重连、验证期间有新增帧、历史过期、未批准加入和已批准同房间重连。无漏帧、重复执行或误放行，给出同负载前后峰值及耗时。正常短断线不得重新审批或静默重载。

## P2 · 共享能力和适配边界

<a id="t6-08"></a>
### T6-08 · 受限配置编辑共用定位、校验与提交

**依赖与入口**　接 [02](#t6-02)。从 [动作编号](../../Source/Commands/ColonyStateProtocol.cs)、[执行分发](../../Source/Commands/ColonyStateSync.Execution.cs)、[配置桥](../../Source/Commands/UniversalConfigDialogRelay.cs)、[残缺状态保护](../../Source/Commands/MirrorPartialStateGuard.cs) 梳理带 Scribe 的 12 项。

- [ ] **08a** 逐项标明目标身份、可编辑字段、领域前置条件、全量或差量、冲突策略及副作用。把 `ModGlobalComponentScribe` 内的非配置操作拆出分类。保留领域校验与旧编号。
- [ ] **08b** 先迁移两类纯配置，复用现有身份与事务。房主校验权限、修订、可见字段和载荷范围后合并。未知字段、身份歧义、不可见条目丢失时拒绝写入并恢复已确认值。禁止开放任意对象 XML 覆盖。
- [ ] **08c** 对照旧路径验证后按域切换。执行、广播、确认各一次。把仍需专用业务语义的条目列为保留项。

**通过条件**　扩展 [Task4CompatibilityChecks](../../Tests/Universal/Task4CompatibilityChecks.cs)、[RelayIdentityChecks](../../Tests/Universal/RelayIdentityChecks.cs)。覆盖并发编辑、过期基线、两份同类组件、缺包过滤器与清单、旧端读写。隐藏条目不丢失，失败没有部分写入。

<a id="t6-09"></a>
### T6-09 · 表现调度和生命周期统一

**依赖与入口**　复核 [T5-07](task5.md#t5-07) 与 [T5-08](task5.md#t5-08)。从 [ClientVisualTicker](../../Source/Sync/ClientVisualTicker.cs)、[MapVisualRegistry](../../Source/Sync/MapVisualRegistry.cs)、[RuntimePresentation](../../Source/Sync/RuntimePresentation.cs) 追踪动画、投影、绘制流和持续声源。

- [ ] **09a** 列出每种表现的时钟、所有者、注册键、原生绘制是否保留、故障隔离及销毁入口。区分瞬时事件、持续状态和本地动画，保留 `VisualEventBatch` 与 `MapVisualFrame` 的不同语义。
- [ ] **09b** 复用已有调度与重置入口。切图、地图卸载、断线、房间切换时幂等释放。附加表现不得误停原生绘制，单个提供者故障不得影响其他通道。

**通过条件**　回归 [MultiProviderChecks](../../Tests/Universal/MultiProviderChecks.cs)、[MapDrawChecks](../../Tests/Universal/MapDrawChecks.cs)、[SustainedSoundChecks](../../Tests/Universal/SustainedSoundChecks.cs)。暂停、切图、重连后无双绘、残音或旧房间引用，表现回调不写权威状态。

<a id="t6-10"></a>
### T6-10 · 隔离专属适配并测量通用覆盖

**依赖与入口**　接 [02](#t6-02)、[09](#t6-09)，确认 T5 合并者已释放相关文件。核对 [软反射装配入口](../../Source/Commands/ModCompatRelayBridge.cs)、[能力扫描器](../../Source/Core/ModCapabilityScanner.cs) 和 [魔法奥德赛验收](../task.md#mana-interaction-qa)。

- [ ] **10a** 将 `ManaInteractionBridge`、`ManaRecipeCodec`、`ManaTargetPreview`、`ManaPresentationAdapter`、`ManaVisualAdapter` 的专属知识隔离到可选适配目录。第一步保持同程序集和现有装配入口，避免硬依赖、专属 Harmony 钩子和反向依赖。检查测试工程的显式源码引用。
- [ ] **10b** 提供可验证的禁用路径，分别测试无目标模组、存在但关闭适配、启用适配。保留通用功能，不支持的操作给出明确降级。登记其余专属桥的依赖和后续迁移条件。
- [ ] **10c** 固定同一启用清单与版本，核实是否仍为 561 个工坊包。按交互、状态和表现分别报告通用通过、依赖适配、降级、失败、未测及样本分母。静态扫描只列候选，未运行的操作不得计入通过。

**通过条件**　回归 [CompatBridgeAuditChecks](../../Tests/Universal/CompatBridgeAuditChecks.cs)、[InteractionSixChecks](../../Tests/Universal/InteractionSixChecks.cs)。启用时付款、锻造、动态定义、容器和预览不回归，关闭时通用层可独立运行。给出两组差异清单。

## P3 · 有条件退出旧路径（12a 按 P0 先行）

<a id="t6-11"></a>
### T6-11 · 按域验证净状态追赶

**依赖与入口**　接 [03](#t6-03)、[05](#t6-05)、[06](#t6-06)、[07](#t6-07)。对照 [子状态枚举](../../Source/Sync/SyncWireCodec.cs)、[重放白名单](../../Source/Sync/ShortDisconnectReplayService.cs)、[摘要](../../Source/Sync/SectorIntegrityReconciler.cs) 和 [定向补修](../../Source/Sync/TargetedIntegrityRepairer.cs)。

- [ ] **11a** 为现有 25 类子状态、实体生命周期、跨图持有和世界事件逐项列出摘要范围、恢复办法、依赖、删除语义及无法替代的历史。区分单图恢复和多图稳态巡检。当前分页全图摘要不等于完整世界状态。
- [ ] **11b** 先选一个可完整恢复的域，对同一断线前状态分别执行历史恢复与净状态恢复，比较最终结果。固定世界修订和目标水位，处理分片缺失、乱序、恢复中新增尾帧及二次复核，全部应用后才开放控制。
- [ ] **11c** 仅在对应域一致性通过、资源开销有收益、旧端可回退后减少该域历史。其他域保留有界日志，事件保持原序。证据不足时交付覆盖矩阵与试验结果，明确保留项，不整体删除恢复服务。

**通过条件**　扩展 [Task2ConsistencyAndReplayChecks](../../Tests/Universal/Task2ConsistencyAndReplayChecks.cs) 和 [恢复回归](../../Tests/Universal/Round4RecoveryAndDigestChecks.cs)。覆盖超过 8192 实体、同对象多次变化、删除后重建、任务引用、跨图转移及重复恢复。对比字节、内存峰值、恢复时间、控制恢复位置和事件次数。无资格恢复的场景必须拒绝或按已授权路径明确回退。

<a id="t6-12"></a>
### T6-12 · 先查交易菜单与训练员控件，再缩小 Gizmo 观察范围

**依赖与入口**　12a 可立即排查。后续删减接 [02](#t6-02)、[08](#t6-08)、[T5-06](task5.md#t5-06)。核对 [输入分流](../../Source/Commands/UniversalIntentPatches.cs)、[意图路由](../../Source/Commands/UniversalIntentRouter.cs)、[观察器](../../Source/Commands/UniversalGizmoInteractionObserver.cs)。

- [ ] **12a · P0**　[终报](fix-backlog.md#L1153) 同时有客机交易菜单异常与房主 AnimalTab 训练员异常，分别复现。`TryReadMirrorCommandMetadata` 只防护镜像 Command 读取，未覆盖选项生成。[客机菜单后置捕获](../../Source/Commands/UniversalIntentPatches.cs#L712) 与 [房主重建](../../Source/Commands/NativeUniversalExecutors.cs#L71) 分别记录选中者、目标、技能、商人身份、mindState 和 Lord 所属。核对 [Lords 刷新](../../Source/Sync/ClientSyncApplier.SubstatesAndReconcile.cs#L332) 及生成顺序，确定缺失对象后在通用路径修复。训练员控件对照原生、批跑器和远程调用，若原生已失败则保留上游归因，不改第三方行为。
- [ ] **12b · P3**　分类标准命令、直接在 `GizmoOnGUI` 写入的控件、依赖局部状态的多按钮命令、滑条拖动与纯本地显示。记录捕获次数、XML 开销与实际接管路径。
- [ ] **12c** 房主可重建的控件走稳定意图并跳过同次观察。可安全合并的配置复用 08。保留无法用标准意图表达的受限观察，无法安全转发的世界写入提前禁用，不得同时发送意图和差量。
- [ ] **12d** 按控件族证明子控件选择、拖动最终值、右键和快捷键行为等价后，才删除相应观察分支。保留必要的装备和容器身份检查。

**通过条件**　商人刚入图、离场、解散及重连时，缺上下文仅限制相关动作，完整后恢复，其他菜单可用。正常交易和训练员选择均需核对实际结果。后续删减前扩展 [Universal 的 Gizmo 滑条回归](../../Tests/Universal/Program.cs) 和 [CompatM1ToM5Checks](../../Tests/Universal/CompatM1ToM5Checks.cs)。验证多选、同名按钮、自绘子按钮、拖动取消、窗口覆盖、旁观者和缺包。一次操作只有一次提交，静止重绘无额外 XML 捕获。

<a id="handoff"></a>
## 离线与交接要求

- 记录实际基线提交、并行修改范围、关联测试名及运行次数。对比性能时固定对象数量、输入序列和采样窗口，报告原始计数、分配字节、耗时中位数和 P95，注明样本量。未取得基线时不宣称性能收益。
- 按卡片选择相关工程。在隔离的源码副本或已协调的构建窗口使用 .NET 10，主项目默认写入发布目录。集成者在仓库根目录串行执行下列命令，结合 [T5 验收](task5.md#task5-live-acceptance) 补真实模组离线用例。遇到并行编译失败记录首个错误、所属文件、已完成范围和待重跑项目。

```powershell
dotnet build Source/RimCoop.csproj -c Release -warnaserror
dotnet run --project Tests/Universal/UniversalChecks.csproj -c Release
python Tests/run_offline.py
```

- 交还格式为 `任务号 | 基线 | 变更文件 | 旧路径删除或保留原因 | 实际命令及退出码 | 测试数和证据路径 | 未验范围 | 已释放写窗`。仅在实现与离线回归都通过后勾选[总表](../task.md#task6)。部分迁移明确注明覆盖范围。集成者复核合并后的版本，独立 QA 另填下表。

<a id="acceptance"></a>
## 独立双端验收

由单独授权的 QA 会话认领。只允许一名 QA 驱动同一对实例。按 [AGENTS.md](../../AGENTS.md) 第 2～4 节和 `D:\rimmod\rimdevtools\bridge-tools\RimCompatBatchRunner\README.md` 执行。核对最新主程序集与测试桥、只读部署计划、授权部署和完整哈希。使用隔离配置，禁止读取个人存档或个人配置。每轮随机五个节点双端截图对照，检查后立即清理，结束或异常时恢复原配置。

| 编号 | 关联任务 | 验收重点 | 状态与证据 |
| --- | --- | --- | --- |
| T6-QA-01 | 01、03、06 | 批次引用、世界角色进出与任务同步、同 ID 信仰改革后重进，核对身份和引用 | 待验 |
| T6-QA-02 | 02、08、12 | 交易菜单上下文、训练员选择、客机自绘 UI、两人竞争、断线重试、缺包只读，核对实际库存、奖励 ID、提交次数 | 待验 |
| T6-QA-03 | 04、05 | 先对照原生加载与 KeepComps 的省略值，再测同档升降温、真空、暂停、组件及深层容器变化，对照思绪和主机开销 | **部分通过（`T6-05` / `ARCH-REV-NEW-01` 与 12 常驻漂移已于 Round-3 `2BD1E9E1...` 销项）**：`final_g1_keepcomps.json` 5 类漂移（`pawn_inventory`/`pawn_health`/`comp_value`/`comp_ref`/`missing_thing`）`2.09–5.59s` 全部收敛、`deltaFallbacks=0`，全图 `3,522/3,522 CompValueDrift=0 FullInSync=true`；同档升降温/真空/思绪（`T6-04`）专项待独立复测 |
| T6-QA-04 | 07、11 | 退出后 3 秒重新加入与断链恢复各跑一次，另测发送受限、变更尾帧和历史缺口 | **Round-3 双场景真零重载实机通过**（`2BD1E9E1...`，`_Work/live-qa-20261223/g3_full_results.json`）：`3s stop_session -> join_room`（21 汉字 `63 B` UTF-8，`681.1ms`, `1,089,212 B`）与 `drop_client_socket`（`170.0ms`, `255,708 B`, `catchupInPlaceRepairsSent: 1->2`）均达成 **`sawLoading=false`、`resumeSucceededCount=2`、`resumeFallbackCount` 增量 `=0`、`lastFallbackReason="None"`**（发送限流与缺口回退由离线 `T607a/b/c` + `T6QA04_*` 覆盖） |
| T6-QA-05 | 09、10 | 适配开启和关闭分别核对表现、持续音、地图切换、重连、魔法奥德赛交互 | **部分实测**（离线 `AManaOdyssey.dll --interaction-six` `20/20`；Round-3 实机 569 vs 570 缺包测试中房主成功下发 `DefCatalogSync (77,705 B, missingMods=1, entries=72)`、客机应用目录并激活 `modCompat.isClientCompatibilityActive=true, missingModCount=1`，因 569-Mod 启动 `LongEvent` 尚未结束在 `121.7s` 窗口未入图测只读拒写，测后已恢复 `ModsConfig.xml` 至 `91027AA3...`；`RIMCOOP_DISABLE_ADAPTERS=AManaOdyssey` 重启对照与持续声源实机待补） |
| T6-QA-06 | 全部 | 合并版本复测，附模组清单与程序集哈希、离线报告、两端日志增量、未测项及回退原因 | **Round-3 已落盘**（`_Work/live-qa-20261223/{report.json,summary.md}`，`RimCoop.dll` **`2BD1E9E175E026FEC1C5AFC1565173C07DC40AD32FDB867ACE1DAE71DADC16E7`** `3,808,256 B`，`RimCompatBatchRunner.dll` **`9EE83678...`**；5 道离线 `1,911 passed`、全图 `3,522/3,522 FullInSync=true CompValueDrift=0`、短断线零重载 `2/2`、Host `FPS 59.98 / TPS 60.0`、PIL 5 节点截图 0 残留、`launch.log` `Catch87/88=0, AlienComp=0, EntityRetryExhausted=0`；`dual_roundtrip` 首例 `QE_SubMap_Burrow` 孤立拆除报错边界已诚实登记） |

正常路径跑前跑后采集双端完整性快照并比较。要求 `structuralInSync=true`，缺失、幽灵、Def、持有和引用偏差均为零，`failed` 和 `syncFaultsFound` 为零。核对 `snapshotFallbacksTriggered`、`resumeFallbackCount`、`activeIsolatedFaultCount`、`relayMismatchCount`、`queueRejections` 增量均为零。故意制造拒绝、过期或缺口的负例独立统计，不能冲抵正常路径失败。记录双端 Verse 错误、警告、引擎 WARN 重复次数、`launch.log` 增量及 RimCoop 状态与兼容日志，禁止以单端快扫代替跨端通过。
