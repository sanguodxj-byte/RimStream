# Task 7 · 镜像一致性与联机质量

[任务总表](../task.md#task7) · [协同登记](round3-allocation.md#task7-allocation) · [现有故障记录](fix-backlog.md) · [回归场景](#acceptance)

<a id="dispatch"></a>
## 开发顺序

<a id="r5-fixes"></a>
### R5 · 当前修复顺序

[任务状态与优先级](../task.md#r5-fixes) · [实机测试与收尾要求](fix-backlog.md#coop-recovery-qa) · [协同登记](round3-allocation.md#task7-allocation)

基线为 2026-12-23 的 `7D3DD15A`，使用[现用整合包](../profiles/sandaguojiang_570_frozen/README.md)双端复测。先保留 R5-03 的可比样本，再改修复路径。R5-05、06 的计时可提前做。以下只改通用层，模组及对象名称用于复现，不写专属补丁。所有任务保留原有增量覆盖，仅按本轮实际执行的用例和双端证据销项。

<a id="r5-01"></a>
#### R5-01 · 普通远程工作误触发整档重载

**已离线复现。** 无未决客机命令时，同一玩家登记搬运或建造后短断 3 秒，续传被 `PendingOperationsAtDisconnect` 拒绝，诊断为 `hostInterruptedTrade=true`。无工作记录或其他玩家的搬运均能续传。R5 实机发生同类回退，缺少当次三个分支的明细，仍需对照。

- 从[右键菜单](../../Source/Commands/NativeUniversalExecutors.cs#L147)、[提示框](../../Source/Commands/RemotePromptBridge.cs#L1338)和[直接下令](../../Source/Commands/ColonyStateSync.Execution.cs#L644)追到[交易追踪](../../Source/Commands/TradeSync.cs#L20)。保留工作发起人信息供延迟弹窗路由。只有实际开启且结果未明的交易才作为交易阻断依据。处理工作被替换、取消、过期、交易结算和玩家离开。
- 在[断线采样](../../Source/Core/RimCoopSession.cs#L451)及[续传裁决](../../Source/Sync/ShortDisconnectReplayService.cs#L709)记录未确认命令、当前交易、断线时交易三项证据。不得绕开未决命令保护或盲重放交易。
- 验收覆盖无操作、同玩家搬运和建造、其他玩家工作、已结束交易、真实未决交易。走实际菜单及命令入口再短断。普通工作应免再次批准、无完整世界重载，交易弹窗仍回到正确玩家，账款只结算一次。

<a id="r5-02"></a>
#### R5-02 · 一次 Pawn 修复只加载一次健康状态

**源码确认。** [定向修复](../../Source/Sync/TargetedIntegrityRepairer.cs#L1338)在[原位刷新](../../Source/Sync/ThingScribeSerializer.ThingsAndComps.cs#L4262)已处理健康状态后，又解析 XML 并刷新一次伤病集合。统一健康、持有物和组件的处理结果，已完成部分不再重复执行。明确部分失败后哪些步骤可重试，保留必要的兼容回退。

验收统计每个对象的解析、伤病加载、缓存失效及初始化次数。单次成功修复只应用一次健康状态，缺失节点不清空现有值，失败不冒充成功。复测伤病、装备、外观与引用，确认旁观对象不受影响。

<a id="r5-03"></a>
#### R5-03 · 双端字段取证

**漂移已确认，字段待定位。** R5 两次暂停对账均为 tick `3524639`、序号 `15955`、双端各 3,528 个实体。仅 `Ratkin #873` 的组件值摘要不同。日志中的 `CompRunAndGun._isEnabled` 是[主机样本](../../Source/Sync/TargetedIntegrityRepairer.cs#L455)，不能据此认定故障组件。

在[组件摘要](../../Source/Sync/SectorIntegrityReconciler.cs#L1923)使用同一套组件身份、持久字段筛选和归一化规则。只对持续漂移对象按需采集双端字段差异，区分组件缺失、重复身份、默认值省略、引用未就绪与加载后改写。限制取证频率及输出大小。验收要求错误时点或单端数据只能标记待确认，已知差异能输出同一组件的字段路径、双端值和修复前后结果。

<a id="r5-04"></a>
#### R5-04 · 按组件定向修复

依赖 R5-02、03。复用[现有组件原位刷新](../../Source/Sync/ThingScribeSerializer.ThingsAndComps.cs#L3143)和[定向修复](../../Source/Sync/TargetedIntegrityRepairer.cs#L522)。身份唯一、依赖齐全且变化范围明确时只修目标组件。身份歧义不得猜测，引用未就绪先等待，超出组件能力再升级到实体修复。保留结构异常的安全回退。

验收注入单字段、多组件、同型重复组件、跨对象引用和持续变化字段。检查无关组件及健康集合未重载，正确对象连续两次可比复核一致后才确认恢复。未收敛时保留具体差异和重试次数，限流不能计为通过。

<a id="r5-05"></a>
#### R5-05 · Scribe 引用解析与批内复用

先在[通用 XML 加载](../../Source/Sync/ThingScribeSerializer.cs#L349)与[局部元素刷新](../../Source/Sync/ThingScribeSerializer.cs#L875)统计每批解析、引用目录构建、交叉引用、初始化与分配耗时。仅在重复构建确有开销时，复用同一世界和地图内仍有效的引用索引。对象替换、跨图、异常退出与换档均须失效。保留加载顺序和每次必要的引用解析与初始化。

验收同档对照冷加载、稳定游玩和重连追帧，记录引用目录构建次数、P95 与峰值。检查无跨档引用、旧对象残留和新增缺引用警告。与 COOP-QA-05 联查图形恢复，禁止为补贴图重跑完整初始化。

<a id="r5-06"></a>
#### R5-06 · Lords 长帧定位与局部刷新

**实机有尖峰，原因待证。** R5 的 54 条 Lords 慢日志中，载荷长度均为 3,621，中位数 12.6 ms，峰值 3,287.13 ms，发生于短断之前。该统计只覆盖限频慢日志。优先在[子状态入口](../../Source/Sync/ClientSyncApplier.SubstatesAndReconcile.cs#L346)和[管理器刷新](../../Source/Sync/ThingScribeSerializer.WorldAndSubstates.cs#L323)拆分计时，区分旧关系解绑、反序列化、任务图重建、重新绑定、GC 与线程暂停。

依据测量结果选择优化。若确认为重复重建，按稳定身份与实际变化集更新，保留顺序依赖、跨组成员迁移和失败回滚。若瓶颈在别处，记录证据并修正对应路径。验收同档同视角对照 UI 操作、正常游玩与追帧，报告双端 FPS 低分位、最长帧和队列积压，检查成员归属、任务及信号订阅无丢失或重复。

### 前轮实施顺序与证据

以[当前完整启用顺序](../profiles/sandaguojiang_570_frozen/README.md)复验。以下编号保持不变。证据取自 `7773021` 及工作区源码、现装工坊程序集和[上轮双端终报](fix-backlog.md#L1145)。终报来自旧运行环境，需用对应构建重新验证。不要根据日志出现的模组名直接归责。

1. **先恢复客机游玩。** 同步开发先做 [03a](#t7-03) 的外观刷新，再做 [T6-05a](task6.md#t6-05) 的字段还原和 [05a](#t7-05) 的真实差异定位。交互开发可并行排查 [T6-12a](task6.md#t6-12) 的菜单上下文，测试开发用 [06a](#t7-06) 固定失败用例。每条修复完成即可单独复验，不等其他卡整体验收。
2. **再解决错误确认和重载。** [01](#t7-01) 与 [05b](#t7-05) 串联验证缺实体、持有关系和修复重试。复验时只跑这几个失败场景，再扩至同类包和整包。以正常路径无丢失、无误确认、无重载和无刷屏为通过条件。
3. **其余按证据推进。** 02 的必要采样可随修复接入。04、07 优先解决能复现的重复结算或操作冲突。未证明影响现用整合包的 HUD 改版、时间选项、带宽优化和差量协议留到兼容回归后。
4. 遵守[协作规则](README.md)与 [AGENTS.md](../../AGENTS.md)。先核对 [Task 6 写窗](round3-allocation.md#task6-allocation)，按路径登记。每个目录同时一名写者，公共测试入口由集成者串行合入。保留并行会话修改。模组名称用于复现，优先修通用层，不加专属 Harmony 钩子或第三方硬依赖。

**分派模板**

> 领取 T7-XX，关联现用清单包名、用例或根因编号。核对最新源码、AGENTS.md、现有修复回执和写窗，登记精确文件。先定位首个分歧并补回归，再按本卡实现。保留并行修改，不擅自部署或占用实机。交还改动、实际命令与退出码、证据位置、未验范围和释放路径。

## P0 · 当前整合包阻断与错误确认

> **Side A 复审与合拢回执（2026-12-22，仅 Side A 卡：`T7-02 / T7-04 / T7-07 / T7-08 / T7-10`）**：① **`T7-04`**（`HostMutationPlanChecks` `T704a/b` `3/3 PASS`）；② **`T7-07`** 已在 `ColonyStateSync.Execution.cs` 补接 `TimeControlGuard.EvaluateHostRequest` 并在 `Tests/Universal/Program.cs` 注册 `T7_07Checks.Run(RunTest)`（`4/4 PASS`）；③ **`T7-10`** `NetChecks` 全绿 **`942/942 PASS`**（`0W/0E`，含 `T7-10a/b/d`），Side A 全部 `BlockingCollection` 旧反射测试辅助已迁移至 `Queue<StreamPeer.QueuedFrame>`（`OfflineSession`、`Program.cs`、`BehaviorContracts`、`OfflineMirrorLink`、`ReviewChecks`、`InteractionSixChecks`、`SyncSplitLifecycleChecks`、`Task4CompatibilityChecks`、`HostMutationPlanChecks`），未往生产 `StreamPeer` 添加死字段；④ **`Mirror_Round1FixesAndReflectionAudit` 已转绿**：核实 RimWorld 1.7 `TickManager.prePauseTimeSpeed` 为 `public` 字段，已修正 `ColonyStateSync.Registration.cs:484` `BindingFlags`。`UniversalChecks` 复跑 **`519 passed, 8 failed`**（Side A 范围 **0 failed**；剩余 8 项均属 Side B 独占：`WorldRelayChecks` 5 项、`Perf09`、`ArchRevFollowup02`、`EDGE22`）。未改 Side B 文件。
>
> **Side B 集成与收尾回执（2026-12-22，`dev-sideB-integrator` → Side B Final Cleanup）**：`RimCoop.csproj` Release `-warnaserror` **`0W/0E`**；`SyncChecks` **`276/276 PASS`**（`0` `<Compile Remove>`）；`UniversalChecks --contracts` **`97/97 PASS`**；`UniversalChecks` **`562/563 PASS`**（唯一残留 `EDGE22_GlobalDiff_FailedSendIsNotReportedAsEmitted` 属 Side A `Source/Commands/UniversalGizmoInteractionObserver.cs:825` `T6-12c` 守卫拦截 `Command_Action` 子类，未触碰 Side A）；`--interaction-six` **`19/20 PASS`**（残留 `Interactions_ManaForgeActualDefLifecycle: replacement failed`）；`python Tests/run_offline.py` **`7/8` 套件 100% PASS（`1904` passed）**。离线已验证 PASS：`T7-03`（`T703a/b/c` 3/3）、`T7-05`（`T7_05a/b/c` 3/3）、`T7-01`、`T7-09`、`T7-11`、`T7-12`（4/4）、`T7-06a/b`（3/3）、`T6-03`（4/4）、`T6-04`（`92g-1..92g-11`）、`T6-06`（1/1）、`ArchRevFollowup02`、`Perf09`、`SelfHealOpt03`、`Contract.World.*`（9/9）。实机待验。

<a id="t7-03"></a>
### T7-03 · 修复角色外观刷新，延迟绑定尚未到达的依赖

**现场**　[客机 R2](fix-backlog.md#L1090) 在 40 步后停止，两个错误簇共 63 次，调用栈经过 `AlienComp.UpdateColors`。这是复现依据，尚未证明每次异常都来自同一条刷新路径。

- [ ] **03a · 首修。** [原位刷新](../../Source/Sync/ThingScribeSerializer.ThingsAndComps.cs#L3985) 在 genes 刷新后、story 刷新前后将 `skinColorBase` 清空。原版 `Pawn_StoryTracker.SkinColorBase` 可能在无可恢复肤色时访问空值，还可能尝试添加基因。跟踪刷新前、加载后、组件恢复后和首次绘制前的值。保证渲染可见前已恢复权威外观，恢复失败时保留上一份有效表现并请求局部刷新。不得通过客机随机加基因、填白或跳过整个角色绘制掩盖错误。
- [ ] **03b · 校正类型和数据来源。** 核对工坊 `839005762/1.7/Assemblies/AlienRace.dll`。实际反射名为 `AlienRace.AlienPartGenerator+AlienComp`，[现有判断](../../Source/Sync/ThingScribeSerializer.ThingsAndComps.cs#L3097) 与 [省略字段分支](../../Source/Sync/ThingScribeSerializer.ThingsAndComps.cs#L1317) 使用 `AlienRace.AlienComp`。实际 `colorChannels` 是非可空双颜色，`addonColors` 才含可空值，不能互相替代。检查组件是否在字段筛选阶段已被跳过。用现有框架软反射入口处理确需的类型能力，通用加载路径保留合法的空值及初始化顺序。
- [ ] **03c · 跨批次引用。** [定向修复](../../Source/Sync/TargetedIntegrityRepairer.cs#L687) 已做同批二次绑定。只补跨批次尚未到达的依赖，按地图代次、对象和持有者区分等待、删除与缺包。限制等待、数量和字节，超限交给 05。与 [T6-01](task6.md#t6-01) 协调，避免把等待项提前置空。

**回归**　Ratkin、Kiiro 和原版人类分别覆盖无渲染器初载、已有渲染器原位刷新、无黑色素基因、仅刷新 story 或 genes、持有后释放、切图和局部修复。对比两端肤色、发色、变体与基因列表。首帧及连续绘制无空值异常、无颜色跳变、无新增基因。

<a id="t7-05"></a>
### T7-05 · 找出真实漂移字段，阻止无效修复升级为重载

**现场**　[双端终报](fix-backlog.md#L1154) 有 11 例非收敛漂移和 2 例重试耗尽。客户端 `world_resync_reset` 需按时序关联，不能直接归因为同一故障。

- [ ] **05a · 首个不同字段。** [当前日志](../../Source/Sync/TargetedIntegrityRepairer.cs#L208) 将 `DescribeCompDigestFields(d.HostThing, maxEntries: 1)` 的结果标成 `firstField`。它只展示房主样本。[TryDescribeFirstFieldDiff](../../Source/Sync/SectorIntegrityReconciler.cs#L235) 尚未接到这条路径。复用已有诊断，在同一修订、同一实体及组件身份下按需比较两端字段摘要。无客机证据时仅标为房主样本，禁止据此排除字段。先用首字段相同、末字段不同的样本验证。
- [ ] **05b · 区分重试原因。** 对 `53535 / MissingOnClient` 与 `873 / PawnHoldingDrift + ComponentValueDrift` 分别追踪生成、离图、持有者、待解析依赖、01 的实际应用结果和随后复核。旧 ID 只用于查日志，新档按同类场景重建。区分陈旧包跳过、操作失败、引用未就绪与真正修复后仍不一致。核对重试计数何时递增及清零。
- [ ] **05c · 限定升级范围。** [MirrorSyncPatches](../../Source/Sync/MirrorSyncPatches.cs#L130) 已接单客机快照回退，保留它。另查 [共享队列溢出](../../Source/Sync/HostSyncPublisher.cs#L880) 和 [子状态编码失败](../../Source/Sync/HostSyncPublisher.SubstatesAndWorld.cs#L2980) 的全房重载条件。能证明范围时只修受影响对象和客机，无法界定的共享缺口覆盖所有受影响者。

**回归**　Ratkin、MA_Gnaut、Kiiro 与 Sheep 对照。验证修复后的下一轮及抑制期结束后仍一致，不能以日志限频、跳过摘要或未再次重载作为收敛证据。正常客机不因另一端的局部失败失去控制。

<a id="t7-01"></a>
### T7-01 · 阻止失败生成和延迟刷新被提前确认

**入口**　[客机分发](../../Source/Sync/ClientSyncApplier.cs)、[实体应用](../../Source/Sync/ClientSyncApplier.EntitiesAndVisuals.cs)、[恢复水位](../../Source/Sync/ShortDisconnectReplayService.cs)、[预测](../../Source/Commands/Task3Session.cs)。

- [ ] **01a**　从 [生成后记序号](../../Source/Sync/ClientSyncApplier.cs#L419) 与 [延迟刷新](../../Source/Sync/ClientSyncApplier.EntitiesAndVisuals.cs#L738) 入手。当前内部可在缺地图、越界或延迟时返回，外层仍能记序号并返回成功。核对 [陈旧修复过滤](../../Source/Sync/TargetedIntegrityRepairer.cs#L668) 是否因此跳过必要修复。给常态和重放统一返回已应用、已是目标状态、延迟、缺依赖、合法降级或失败，覆盖子状态和世界事件。
- [ ] **01b**　先修常态与回放共用的应用结果，再查 [水位更新](../../Source/Sync/ShortDisconnectReplayService.cs#L908) 及 [重放内层](../../Source/Sync/ClientSyncApplier.cs#L637) 对殖民地动作和世界事件的直接成功返回。复用已有序号，区分已接收、已连续应用与已核验范围。把序号绑定到真实批次及接收方，处理仅发给其他客机的帧和丢失的水位通知。未决项不得被较大序号越过。合法占位仅确认对应投影，记录限制，摘要按范围和修订确认。

**回归**　缺包、乱序、重复包、延迟后完成和断线再接入。失败不能确认成功，无关地图的更新不能消除当前对象预测，修复后可继续推进。

<a id="t7-06"></a>
### T7-06 · 复现整包故障并补多人回归

**入口**　[离线镜像链路](../../Tests/Universal/OfflineMirrorLink.cs)、[调度测试](../../Tests/Universal/SchedulingChecks.cs)、[一致性与恢复回归](../../Tests/Universal/Task2ConsistencyAndReplayChecks.cs)。

- [ ] **06a**　先用 [KeepComps](../../Tests/Universal/Round4RepairAndKeepCompsChecks.cs)、[组件引用](../../Tests/Universal/ComponentReferenceChecks.cs) 和 [恢复用例](../../Tests/Universal/Round4RecoveryAndDigestChecks.cs) 复现 03 的首次绘制、T6-05 的非零默认值、01 的未应用推进、05 的重试耗尽和 T6-12 的菜单上下文。记录旧版本失败和修后通过。先校验状态隔离，避免静态对象共享造成假通过。保留可复现的输入顺序、种子和故障时间点。
- [ ] **06b**　用 [离线镜像链路](../../Tests/Universal/OfflineMirrorLink.cs) 做一主两客，A 正常，B 单独施加延迟、拒收或断链。组合救援中死亡、锻造中断线、两人争乘员、起飞切图、缺包仓库、高速连续建拆。记录第一个分歧对象和操作，断言合法消耗以外数量守恒、唯一持有、一次结算、删除不复活和拒绝无残留。

**回归**　同时输出两个客机的应用进度、操作结果、恢复次数与最终差异。先证明故意破坏的样本能失败，再验证正常对照。离线与实机结果分列。

## P1 · 操作确认及传输回归

<a id="t7-04"></a>
### T7-04 · 断线后找回事务结果

**入口**　[事务结果缓存](../../Source/Commands/HostMutationPlan.cs)、[房主交互](../../Source/Commands/HostInteractionBus.cs)、[窗口会话](../../Source/Commands/WindowSettlementSession.cs)、[断线票据](../../Source/Mirror/MirrorWorldBootstrap.cs)。

- [ ] **04a**　对照当前 PeerId 缓存、断线清理和待操作判定，纳入窗口、资源计划与延迟回调。以已认证的同房间玩家身份、房间代次和操作 ID 关联有界终态，连接编号仅作当前回信地址。
- [ ] **04b**　重新获准接入后先查询原结果。已完成返回原结果，未完成等待，拒绝说明原因，未知先对账。断线后迟到回调只能完成一次。不得把操作 ID 当成入房凭据或允许其他玩家查询。

**回归**　分别在扣料前、提交后回执前、回调中断线。更换 PeerId 仍可找回结果，重复确认不重复扣费或奖励，过期和跨房请求不能误用旧结果。

<a id="t7-07"></a>
### T7-07 · 并发操作的目标状态与冲突处理

**入口**　[时间请求](../../Source/Commands/ColonyStateSync.Registration.cs)、[房主执行](../../Source/Commands/ColonyStateSync.Execution.cs)、[命令协议](../../Source/Commands/ColonyStateProtocol.cs)、[配置合并](../../Source/Commands/ExposableDiffSession.cs)。

- [ ] **07a**　以两人同时按空格为首例，将切换请求转成期望的暂停状态，绑定请求序号与已见修订。房主校验权限、去重并确认结果，处理房主本地输入与远端输入相遇。
- [ ] **07b**　按操作明确并发规则。相同目标幂等完成，不同配置字段可合并，同字段过期时返回现值，争用物品由房主裁决，删除后迟到的修改失效。资源消耗仍走既有事务。

**回归**　两人同按暂停不会恢复运行，重复禁止或征召不反转。建造同格、双人改同字段、修改期间对象被删均有可解释结果。

<a id="t7-10"></a>
### T7-10 · 验证现有双队列的顺序、公平性与内存上限

[StreamPeer](../../Source/Net/StreamTransport.cs#L144) 已按 `dropIfFull` 选择高优先或普通队列，发送循环优先取高队列、取出后再编码。沿用现有实现，不再拆一套队列。

- [ ] **10a** 对照 [广播水位](../../Source/Sync/HostSyncPublisher.cs#L1305) 和 [位姿与检查信息](../../Source/Sync/HostSyncPublisher.PosesAndVitals.cs) 验证可靠状态与水位入队先后、控制回执在连续可靠大包中的等待、旧普通帧晚于新可靠状态到达的行为。构造队列仅剩一格、主包成功但水位入队失败的用例，关联 01，不能默认为两者已送达。
- [ ] **10b** 先测高队列持续繁忙时普通帧最大等待和过期数量。按实际症状补旧帧淘汰、字节上限或公平调度。区分原始载荷与编码后字节，维持 [有状态编码](../../Source/Net/StatefulFrameCodec.cs) 顺序，与 T6-07 协调恢复发送预算。

**回归**　[网络测试](../../Tests/Net/Program.cs) 覆盖突发生成与持续位姿并发、慢端恢复和关闭。可靠顺序无缺口、位置不回跳、普通队列能恢复服务。

<a id="t7-02"></a>
### T7-02 · 操作延迟与镜像积压监测

**入口**　[状态栏](../../Source/UI/RimCoopStatusHud.cs)、[操作追踪](../../Source/Commands/ModOperationTracer.cs)、[预测账本](../../Source/Commands/PredictionLedger.cs)。

- [ ] **02a**　沿用操作 ID 记录输入、发送、房主处理、回执、对应状态应用及首次可见。分段使用同端单调时钟，跨端用关联事件和往返时间，缺样本标未知。
- [ ] **02b**　分别报告 RTT、确认和可见延迟、最老待处理项年龄、状态落后量及修复次数。暂停时不能仅用游戏 Tick 差估算积压。状态栏正常时保持简洁，异常时说明追赶或局部降级。

**回归**　在低 RTT 下单独注入主机排队、客机应用延迟和暂停，诊断能区分三者。记录 P50、P95、样本量和采样开销。

## P2 · 兼容回归稳定后再排期

<a id="t7-08"></a>
### T7-08 · 协同暂停、开局就绪与掉线等待

**入口**　[时间控制](../../Source/Commands/ColonyStateSync.Execution.cs)、[玩家状态](../../Source/Sync/CoopPresenceManager.cs)、[就绪确认](../../Source/Mirror/MirrorWorldBootstrap.cs)、[房间界面](../../Source/UI/Dialog_Multiplayer.cs)。

- [ ] **08a**　在 07 基础上保留现有自由控制默认行为，可选暂停优先、协同暂停。区分玩家主动暂停、开局等人、意外掉线和引擎强制暂停，展示原因与尚未就绪成员。
- [ ] **08b**　仅对指定参与者等待。主动离房释放本人请求，掉线按房间选项保留有限等待，房主可解除。所有相关原因解除后仅恢复本功能暂停前的速度，尊重之后的人工调速和引擎约束。

**回归**　两人先后解除、旁观加入、成员加载失败、掉线回来、主动离开和强制暂停重叠时，无意外开跑或永久锁死。

<a id="t7-09"></a>
### T7-09 · 按运行负载调整同步预算

**入口**　[同步预算](../../Source/Sync/SyncPerfTuning.cs)、[主机发布](../../Source/Sync/HostSyncPublisher.cs)、[客机应用](../../Source/Sync/ClientSyncApplier.cs)。

- [ ] **09a**　先建立同清单空闲、战斗、高速、大量生成四组基线。按主线程耗时、实际 TPS、积压年龄和队列字节识别瓶颈，区分全局负载与单个客机落后。
- [ ] **09b**　忙时先降低非必要表现，空闲时补扫。限制预算变化速度，给可靠更新、局部修复与后台核验保留最低份额及最大等待时间。指标缺失回到固定预算，不擅自修改玩家速度。

**回归**　与固定预算对照 P95 操作可见延迟、最长积压、TPS 和分配。无反复升降、低优先级饿死或正常客机被同步降级。

<a id="t7-11"></a>
### T7-11 · 按客机视野调度表现数据

**入口**　[镜头与选择](../../Source/Sync/CoopPresenceManager.cs)、[位姿发送](../../Source/Sync/HostSyncPublisher.PosesAndVitals.cs)、[绘制流](../../Source/Sync/MapDrawStream.cs)、[表现提供者](../../Source/Sync/MapVisualRegistry.cs)。

- [ ] **11a**　复用镜头位置、地图、选中对象和数据时效，必要时补可见区域。选中与战斗对象优先，远处降低可替换表现频率。缺少新鲜视野时保守回退。不得裁掉实体生命周期、血量、任务、引用或可靠状态。
- [ ] **11b**　切图、镜头跳转、选中远处对象和拥塞解除后补当前表现基线。复用分组编码，统计每位客机节约的字节与房主额外计算量。频率由实测决定。

**回归**　两名客机分看不同区域、快速切换和战斗追踪时，不漏关键反馈、不残留旧姿态。可靠状态结果一致，记录带宽、帧耗时及视觉抽检。

<a id="t7-12"></a>
### T7-12 · 字段和组件差量同步

**入口**　[脏检测](../../Source/Sync/HostSyncPublisher.EntitiesAndGrids.cs)、[组件身份](../../Source/Sync/ComponentIdentity.cs)、[同步编码](../../Source/Sync/SyncWireCodec.cs)、[组件应用](../../Source/Sync/ThingScribeSerializer.ThingsAndComps.cs)。

- [ ] **12a**　先选清单内可证明安全的标量变化，比较紧凑字段、组件快照和完整 Scribe。复用 T6-05 的发现结果，另行验证是否能直接应用。含自定义初始化、集合或写入副作用的类型默认保留完整路径。
- [ ] **12b**　按对象代次、组件身份、模式版本、基线修订和目标修订校验。旧包幂等丢弃，缺基线或模式不匹配时请求局部快照，旧端保留原协议。禁止以此开放客机任意字段回写。

**回归**　单字段变化、同类多组件、版本不匹配、乱序、删除重建及缺包场景与完整 Scribe 结果对照。给出字节数、两端耗时和分配对比，不能证明等价的类型继续使用旧路径。

<a id="acceptance"></a>
## 验收与交接

**离线**　先运行改动所涉及的最小回归，再由集成者在受控构建窗口串行执行 `dotnet build Source/RimCoop.csproj -c Release -warnaserror`、`dotnet run --project Tests/Universal/UniversalChecks.csproj -c Release`、`python Tests/run_offline.py`，按需补 [T5 整合用例](task5.md#task5-live-acceptance)。与其他会话共用发布目录时使用隔离副本。记录基线、实际命令、退出码、失败位置、测试数和报告路径。

**实机**　由单独授权的 QA 认领，遵守 [AGENTS.md](../../AGENTS.md) 第 2～4 节。只用指定隔离环境，禁止访问个人存档与个人配置。按 `rimdeploy` 计划核对最新主程序集、测试桥、部署集合及哈希，不保留备份。同一对实例同时只有一名 QA 驱动。权威端生成并挂起，镜像端验证原生 UI 转发。每轮随机五节点双端截图逐对核对后立即清理，结束或异常均恢复原配置。现有双端环境只证明一主一客，第二客机实测须另有获准的隔离实例，不能占用并行会话或借用个人环境。

| 验收号 | 关联任务 | 验收与证据 | 状态 |
| --- | --- | --- | --- |
| T7-QA-01 | 03、05、06、T6-05、T6-12 | 先复验异种族首次绘制、组件非收敛、持有/缺实体回退和商人菜单，再复跑整包。任一端失败即停止配对流程，保留两端日志和首个分歧 | 待验 |
| T7-QA-02 | 01、03、12 | 延迟应用、引用先后、切图、缺包占位和差量回退。核对实际对象与应用进度 | 待验 |
| T7-QA-03 | 04、07、08 | 断线找回操作、双人重复提交、协同暂停、开局与掉线等待。核对资源、身份和时间 | 待验 |
| T7-QA-04 | 05、06 | 一主两客，一名慢或断线，另一名持续操作。单独验证共享故障恢复。离线、实机分开登记 | 待验 |
| T7-QA-05 | 02、09、10、11 | 同存档、速度、操作序列和采样窗口比较空闲与高负载。记录 P50/P95、样本量、队列、TPS、字节、视觉与最终一致性 | **遥测与视觉已实测**（`2026-12-23`, `n=10`/档）：空闲暂停 Host send P50=`0.44`/P95=`39.51` KB/s、Client scan P50=`1.04`/P95=`1.55` ms；1x Host send `38.64`/`84.16` KB/s、Client recv `29.06`/`104.24` KB/s、scan `1.20`/`1.95` ms；3x Host send `31.79`/`78.61` KB/s、Client recv `41.99`/`87.08` KB/s、scan `1.44`/`2.36` ms；5 节点 PIL 截图已验删 |
| T7-QA-06 | 全部 | 合并候选逐一复测新增故障与历史失败，核对清单、版本和覆盖缺口。未测及降级明确保留 | **Round-3 收敛证据已追加**（`_Work/live-qa-20261223/{report.json,summary.md,dual_roundtrip_receipt.json,final_paused_compare.json,g3_full_results.json,g5_missing_mod_results.json}`，`RimCoop.dll` `279BD380...` → **`2BD1E9E175E026FEC1C5AFC1565173C07DC40AD32FDB867ACE1DAE71DADC16E7`** `3,808,256 B`，`RimCompatBatchRunner.dll` **`9EE83678...`**）；**12 个常驻非结构漂移与 `HistoryGapOrBaselineInvalid` 已 100% 清零**：全图 `3,522/3,522`（哈希 `5D5EAC0599370761`, `CompValueDrift=0, FullInSync=true`）、短断线与断链双场景真零重载（`sawLoading=false, resumeSucceededCount=2`）、569 vs 570 `DefCatalogSync` 激活 `isClientCompatibilityActive=true`、5 节点 PIL 截图 0 残留、`launch.log` 7 类错误标记全 `0`；诚实保留 `dual_roundtrip` 首例 `QE_SubMap_Burrow` 孤立拆除报错与一主两客 `T7-QA-04` 待验 |

正常路径跑前跑后双端采集 `coop_integrity_snapshot` 并用 `coop_compare_integrity` 比较，要求 `structuralInSync=true` 且缺失、幽灵、Def、持有和引用偏差均为零。检查 `failed=0`、`syncFaultsFound=0` 以及 `snapshotFallbacksTriggered`、`resumeFallbackCount`、`activeIsolatedFaultCount`、`relayMismatchCount`、`queueRejections` 增量均为零。逐端记录 VerseErrors、VerseWarnings、引擎 WARN 重复次数、`launch.log` 增量、RimCoop.Status 与 RimCoop.ModCompat。故意断链和拒收等负例分开记录预期与实测，不能抵销正常路径异常。

**交还**　按 `任务号 | 影响的包和操作 | 基线版本 | 改动文件 | 回归命令与退出码 | 证据路径 | 降级及未验范围 | 释放写窗` 登记。集成者在[现有问题单](fix-backlog.md)按原根因回填，更新[主板](../task.md#task7)。编码与离线回归通过后勾选，实机结果独立记录。
