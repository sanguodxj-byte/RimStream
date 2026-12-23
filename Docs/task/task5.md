# Task 5 · 通用层架构与编码任务

[主任务板](../task.md#task5) · [协同分配板](round3-allocation.md) · [已实现接口](../mod-sdk.md#7-多对象事务和运行时状态) · [项目规范](../../AGENTS.md)

**T5-01～02 已完成代码与离线验证；T5-03～08 六路并行开发中。** 分支接口、生产接线与独立测试由各认领人交付，主线程统一注册、审查和完整门禁；双端实机验收另待测试会话执行。

**当前合拢纪律**：源码及独立能力测试以提交 `34f602733896` 为可核验基线，接口兼容补丁存档为 `8bd0da06fa07`。`Source/Sync/RuntimeStateProviders.cs` 曾在共享目录中整体缺失，现已按该提交精确恢复并验证 Git blob `c79c4133bcdd2598c9d729107e55e43cb857996a` 一致，不得再以中间状态覆盖。`T5-03～08` 当前在隔离候选 `.verify/t5-integration/` 继续做真实主套件适配与完整门禁，早期独立通过不代表全组通过。

| T5-01 阶段 | 状态 |
| --- | --- |
| 01a 可复用 IL 分析与有界缓存 | 已完成 |
| 01b Update / OnGUI 执行策略 | 已完成 |
| 01c 统一入口与能力报告 | 已完成 |
| 01d 隔离专项回归 | **5/5 通过**；完整八套离线门禁 **1318/1318** |
| 后续实机验收 | 未执行，独立测试会话待验收 |

## 1. 范围与决策依据

以[双端冻结清单](../profiles/sandaguojiang_570_frozen/README.md)的排序为准，570 项中有 561 个工坊包、6 个官方项和 3 个本地项。扫描使用本机 1.7.5041 和当时安装的文件，冻结档仅用于确定启用范围。277 包含代码，共 428 个 DLL，另外 284 包按定义、补丁、语言或资源依赖核查。22 个包的 About 已与冻结档不同。

本机证据目录为 `_Work/workshop-capabilities-01a29902/report/`。按工坊 ID 关联 `01-mods-561.csv`、`02-evidence.csv`、`03-modules.csv`。后续复测按程序集名、MVID 和文件哈希确认版本。没有本机报告时，可从本文列出的类型、方法和场景重新定位。

- 42 包存在从交互或更新入口到写操作的静态路径，其中 18 包的同一入口可达多类写入，5 包在组件 Update 内可达写入。两类可能重叠，互斥分支也可能被一起统计。
- 18 包调用动态 Def 增删，5 包有交互相关路径。47 包轮询输入，6 包关联写入。28 包涉及持续声源，37 包存在临时表现线索。扫描中的 84 包静态写入包含缓存和本地偏好。
- 静态路径用于确定复验顺序。不能据此自动授权、自动禁用模组或断定故障。相同 NewRatkin.dll 随多个包分发，按代码根因去重。已有魔法奥德赛、VEF、VPE、RimTalk 适配作为回归基线。

## 2. 总体架构

```text
本地类型与方法元数据 ──→ 能力报告、风险证据、待验证入口
                              ↓ 由已注册规则确定执行方式
客机窗口 / Gizmo / HUD / 选点 ──→ 只读展示、已有通用意图、主机事务、局部禁用
                                           ↓ 只传稳定标识和有界参数
主机校验会话和权限 → 解析对象 → 一次取得共享与独占资源 → 复核版本和条件
                                           ↓
                           一次提交 → 即时完成或等待实际完成
                                           ↓
                 定义与依赖 → 实体和容器 → 引用与组件 → 定向核对
                                           ↓
                           请求端回执、其他客机权威增量

主机临时状态 / 声源 ──→ 地图快照与有效期 ──→ 客机挂接、更新、解除
```

### 2.1 每次操作只有一个执行入口

| 行为 | 默认路径 | 不能确认时 |
| --- | --- | --- |
| 本地视角、筛选、拖动、提示 | 本地 UI | 保留显示，不广播本地偏好 |
| 已有原版命令、任务和多步选点 | [UniversalIntentPatches](../../Source/Commands/UniversalIntentPatches.cs)、[RemotePromptBridge](../../Source/Commands/RemotePromptBridge.cs) | 沿用原有校验，歧义时拒绝并刷新 |
| 单一可保存字段编辑 | [ExposableDiffSession](../../Source/Commands/ExposableDiffSession.cs) 与窗口基线合并 | 保留草稿，冲突时重新取权威基线 |
| 涉及扣费、移交、生成、销毁或最终结算 | 获得显式绑定后走 [HostTransactions](../../Source/Commands/HostTransactions.cs) | 已确认危险且无法安全接管时只禁用该动作，说明原因 |
| 临时表现与声音 | [RuntimeStateProviders](../../Source/Sync/RuntimeStateProviders.cs)、地图表现通道 | 缺资源仅停用该表现，不启动本地游戏模拟 |

同一点击被多个观察器捕获时，已声明的事务拥有对应的动作和字段。其余观察器仍可记录诊断，但不能再次调用原生方法、提交相同字段或发第二条指令。成功只推进该动作覆盖的基线，保留其他未提交编辑。主机本地操作和单机路径不得被客机规则吞掉。

### 2.2 复用现有协议与故障边界

- 复用 [HostInteractionBus](../../Source/Commands/HostInteractionBus.cs) 的请求、定向回执、身份校验和 [HostTransactionCoordinator](../../Source/Commands/HostTransactions.cs) 的资源占用。沿用每单最多 32 个资源、客机 32 个在途请求、主机 128 个延迟项的限制。网络层的序号去重和业务结算去重分别验证。
- 事务以主机生成的操作标识关联房间纪元、世界版本、发起人、动作键、对象和预期修订。连接代次只识别当前回执接收者。短断线重连使用既有同房间身份重新校验，不把旧 peerId 当成恢复凭据。跨档、跨纪元或身份不明拒绝恢复。
- 沿用 `CustomModSync` 和本地注册表。现有 v1 不能表达额外字段时，为扩展消息分配版本化频道并校验对端能力，不更改原有包的字段含义。未知版本只停用相关扩展，不能回退到客机本地扣费。消息不携带可执行代码、任意反射方法名或未经约束的对象图。
- 状态按「准备 → 已占用 → 已提交 → 等待完成 → 完成」推进。提交前可拒绝或取消。提交后如果抛错、回执丢失或结果无法确认，返回结果未知，通过权威状态复查，禁止自动重试。资源同时取得不保证第三方原生逻辑可以回滚。
- 发起端断线后已提交的原生计时器继续观察，暂停期间不能因现实时间超时提前释放占用。原生操作完成后刷新在线客机。回执和权威增量允许不同顺序到达，收到成功回执不表示本地已经应用结果。
- 对象判定复用 [ComponentIdentity](../../Source/Sync/ComponentIdentity.cs)、[EntityLookup](../../Source/Core/EntityLookup.cs)、[MirrorInteractionGuard](../../Source/Commands/MirrorInteractionGuard.cs) 和 [MirrorPartialStateGuard](../../Source/Commands/MirrorPartialStateGuard.cs)。同名、同槽位或多个匹配时禁止猜测。缺失定义、占位实体及裁剪集合不得被写回主机。
- 复用 [FeatureFaultRegistry](../../Source/Core/FeatureFaultRegistry.cs)、[ModOperationTracer](../../Source/Commands/ModOperationTracer.cs) 和 [SyncFaultTracker](../../Source/Sync/SyncFaultTracker.cs)。记录包名、能力、操作标识、阶段、拒绝原因与耗时，重复异常限频。不得记录密钥、聊天正文或完整存档 XML。

## 3. 编码任务与依赖

建议先完成 T5-01 的分析与隔离，再交付 T5-02 的窗口提交入口。T5-03 可先独立开发资源计划与验证，接入窗口后完成首个闭环。T5-04 复用前三项。第二批在首批接口稳定后推进。认领前在协同分配板登记精确文件，公共入口由同一写者串行合并。

<a id="t5-01"></a>
### T5-01 · U1　组件 Update 副作用分析与隔离　P0

**已有入口**　[MirrorClientPatches](../../Source/Core/MirrorClientPatches.cs) 在镜像保留组件 Update 和 OnGUI，对部分任务、生成、销毁和健康调用已有保护。[SectorIntegrityReconciler](../../Source/Sync/SectorIntegrityReconciler.cs) 已有持久化字段 CIL 分析。[ModCapabilityScanner](../../Source/Core/ModCapabilityScanner.cs) 目前主要报告结构与注册证据。

- [x] **01a 提取分析器。** 新增 `Core/ComponentEffectAnalysis.cs`，从 `ScanMethodIlForPersistedFields` 提取可复用的指令解码与解析能力，保留原有持久化字段规则。以程序集 MVID、方法元数据标识及实际泛型上下文缓存。追踪同模块辅助调用及可解析委托，首版最多 3 层、每入口 150 个方法。动态调用、循环、无法解析或预算耗尽标注未知，输出证据路径与不确定原因。
- [x] **01b 制定执行策略。** 新增 `Core/MirrorUpdatePolicy.cs`，分别判定 Update 与 OnGUI。区分显示、输入、可能写世界、混合和未知。只在绑定、配置变化或显式扫描时分析，逐帧只查缓存。扫描命中不直接跳过整个组件。已有安全渲染提供者可替代混合回调中的显示部分，无法拆分时保留既有保护并报告，明确危险的交互单独只读。
- [x] **01c 接入统一入口。** 在 `RunMirrorModComponentUpdateSafely`、`RunMirrorComponentOnGuiSafely` 和能力报告展示同一决策。区分本地表现和远端权威应用，禁止拦截正常读档或主机增量。重点覆盖容器 Remove/TryAdd、队列 Clear、成员集合变化和静态写入。不得为任意集合或第三方方法批量打补丁。
- [x] **01d 回归。** 新增 `Tests/Universal/ComponentEffectChecks.cs`。覆盖纯绘制、同一方法混合读写、辅助方法、继承、闭包、异常 IL、递归及同名不同程序集。连续调用 1,000 帧不新增类型扫描。对账字段集合与原用例一致。危险分支被隔离时仍可显示。

**双端验收**　Ocean Overhaul 的 `VentTracker.FrameUpdate → SettleOre`、Hive Creature Framework 的 `GameComponent_UnitGroup.GameComponentUpdate → AcceptUnit`、Custom Quest Framework 的 `CQFCrossMapCoordinator.Advance`。同时检查生成结果、持有者、待处理队列及角色任务。另测 Rigor Mortis 和米莉拉简陋中世纪补丁的更新回调。

<a id="t5-02"></a>
### T5-02 · U2　窗口生命周期与最终结算　P0

**依赖**　01b 的动作归属约定。复用 [WindowLifecycleHub](../../Source/Core/WindowLifecycleHub.cs)、[UniversalWindowSideEffectRelay](../../Source/Commands/UniversalWindowSideEffectRelay.cs)、[UniversalConfigDialogRelay](../../Source/Commands/UniversalConfigDialogRelay.cs) 和 [RemotePromptManager](../../Source/Commands/RemotePromptManager.cs)。

- [x] **02a 预先绑定。** 新增 `Commands/WindowSettlementSession.cs`。窗口打开时关联主机操作标识、来源实体、父子窗口和提交语义。主机发起的远程提示沿用原会话，客机打开的窗口先请求绑定。区分「确认才提交」「关闭也结算」「纯显示」，不得把所有关闭都当确认。
- [x] **02b 处理回调时序。** 1.7 的 `WindowStack.TryRemove` 依次调用 `OnCloseRequest`、`PreClose`、移出窗口、`PostClose`。现有移除后回调已经晚于原生结算。优先在 Add、输入或已知委托处接管。无法替换内部结算时使用只读展示或安全代理窗口，禁止先在客机执行再冲销。拒绝关闭时保留会话。
- [x] **02c 合并终止事件。** 动画完成、按键、按钮、提前关闭和父窗口销毁必须指向同一个业务标识。已领结果再次请求只返回已知状态或拒绝，不二次提交。清理过期会话、重连遗留回调和切档引用。仅在确实缺少通用时序入口时，单独论证引擎级钩子。
- [x] **02d 回归。** 新增 `Tests/Universal/WindowSettlementChecks.cs`。覆盖取消、关闭被拒、双击和回车同帧、未播放完关闭、先结束再关闭、发起人断线、换档后旧提示。断言每件奖品对应一次消耗，房主无多余窗口。

**双端验收**　ISEKAI DUNGEONS 的 `Window_TreasureReel.DoAward` 由动画和 `PostClose` 两处触发。对照宝箱 ID、堆叠数、奖品 ID 和领取人。同一堆叠合法开启下一次时必须分配新操作标识。Fortified 的 `Dialog_PaintConfig.PostClose` 先确认销毁对象是否仅为预览。

<a id="t5-03"></a>
### T5-03 · U3　跨对象资源消耗和结果提交　P0

**依赖**　复用现有事务协调器，和 02c 联调。当前资源锁已经存在，缺少业务级报价、版本复核、变更范围与结果核对的统一契约。

- [x] **03a 建立主机计划。** 新增 `Commands/HostMutationPlan.cs`。由本地提供者根据意图解析真实对象，生成输入堆栈、数量、目标、预期修订、共享与独占资源、结果断言和需刷新的对象集合。报价只读，客机不得指定最终奖励、费用或任意 XML。
- [x] **03b 提交。** 扩展 `HostTransactions.Register` 与 `InteractionLedger.Execute`。资源一起取得后重查所有权、距离、库存、价格、可放置性和能力，任一不符时保持零写入。原生提交仅调用一次。只有显式可逆且尚未对外提交的步骤可补偿。部分成功或异常转入核对，禁止无条件再扣一次。
- [x] **03c 结果对账。** 合并刷新源堆栈、目标物、持有者和关联组件，先下发动态定义，再刷新引用者。用 [TargetedIntegrityRepairer](../../Source/Sync/TargetedIntegrityRepairer.cs) 处理缺失或不一致对象，保留现有重试上限与快照回退。拒绝时返回可理解的原因，不覆盖无关本地草稿。结果缓存按会话限量并过期清理。
- [x] **03d 回归。** 新增 `Tests/Universal/HostMutationPlanChecks.cs`。合成两种独立业务，覆盖同一堆栈竞争、跨堆消耗、价格改变、已销毁目标、提交后异常、丢回执、旧序号、重复确认及回执先到。断言未触及旁观对象、资源守恒、事件只触发一次。

**双端验收**　ISEKAI RPG LEVELING 的 `RepairItem → ConsumeFromMap` 同时核对精华数量和耐久。Alpha Genes 的 `Dialog_ChooseAndRemoveGene` 同时核对基因与工具。用已有魔法奥德赛付款和锻造作为防回归样本。

<a id="t5-04"></a>
### T5-04 · U4　容器成员与跨地图转移　P0

**依赖**　01、02、03。复用 [ContainerOrder.Begin](../../Source/Commands/ContainerOrderWindow.cs)、[UniversalTransferableRelay](../../Source/Commands/UniversalTransferableRelay.cs) 与 [ComponentReferences](../../Source/Sync/ComponentReferences.cs)。

- [x] **04a 描述端点。** 新增 `Commands/ContainerTransferPlan.cs`。端点包括世界或地图、根持有者、组件稳定键和嵌套路径。成员用 Thing ID、预期归属、数量与修订标识，目的地可为另一容器或合法地图位置。区分全量移交、部分拆堆、放置和遣散。
- [x] **04b 统一入口。** 直接选点、右键、窗口行按钮和拖放映射到同一计划。已由装载清单处理的动作只走一次。成员独占，父容器只有在不改共享容量和计数时才可共享。最后一个席位、同一槽位或共享容量必须参与冲突判定。
- [x] **04c 跨图与延迟。** 从移出到落地使用同一主机标识，跟踪中转持有者。目标不可达时不先移出。中途换图、持有者转交或地图销毁时核对真实归属，再决定恢复或修复。不可见成员不允许由裁剪后的客机清单清空。
- [x] **04d 回归。** 新增 `Tests/Universal/ContainerTransferChecks.cs`。验证双端抢同一人、同容器不同成员、争抢末席、放置失败、跨图断线、装备更换、旧 ID 和嵌套容器。任意完成状态下每个成员恰有一个归属，计数与持有物一致。

**双端验收**　Ratkin Underground+ 乘员弹出要一起核对 Remove、Spawn 与 `enterPawns`。Fortified 副炮卸装要核对武器实体与炮塔槽位。Simple sidearms 需核对背包、装备、堆叠与任务。

<a id="t5-05"></a>
### T5-05 · U5　动态 Def 的识别、依赖与回收　P1

**依赖**　01a、03c。扩展 [DynamicDefinitionLifecycle](../../Source/Sync/DynamicDefinitionLifecycle.cs)、[UniversalConfigDialogRelay](../../Source/Commands/UniversalConfigDialogRelay.cs) 和 [ClientSyncApplier.SubstatesAndReconcile](../../Source/Sync/ClientSyncApplier.SubstatesAndReconcile.cs)。魔法奥德赛已有动态法术实现，保留其原生主机校验。

- [x] **05a 发现与声明。** 扫描 DefDatabase 的 Add、Remove、Clear 调用链，区分启动生成、设置变化、局内编辑与导出工具。新增 `Sync/DynamicDefinitionProvider.cs`，由提供者声明定义来源、稳定键、内容指纹、依赖、所有者和需要重建的缓存。扫描只给出候选，禁止全局拦截所有 DefDatabase 写入。
- [x] **05b 排序与延迟解析。** 主机分配身份并发布有版本的变更集。先注册依赖和定义，再应用引用它的作息、按钮、技能、排队动作等状态。依赖迟到时按版本限量等待，重名异物、循环依赖或超预算进入局部只读与定向重取。禁止用未知类型构造任意 Def。
- [x] **05c 替换与退役。** 窗口重载只在最外层比较前后状态。替换时迁移引用，删除时先解除引用再退役本会话拥有的定义。客机不执行退款、不重新触发创建效果。不要清空其他提供者或单机定义。
- [x] **05d 回归。** 新增 `Tests/Universal/DynamicDefinitionProviderChecks.cs`。两种提供者分别测试先引用后创建、同键替换、同价不同内容、开窗合并、删除后重建、重连与退回单机，核对引用、资源及注册数量。

**双端验收**　Progression: Education 的 `TimeAssignmentUtility` 动态作息从玩家 UI 进入，核对开课、排课、停课、删除和重连。已有 Agent 操作通过不能替代该场景。另测 Fortified 动态机械胶囊。启动期生成的普通定义不得误发运行时创建请求。

<a id="t5-06"></a>
### T5-06 · U6　自绘 HUD、快捷键与静态状态归属　P1

**依赖**　01、02，涉及资源结算时接 03。复用 [DeclarativeHudAndStaticSync](../../Source/Commands/DeclarativeHudAndStaticSync.cs)、[UniversalGizmoInteractionObserver](../../Source/Commands/UniversalGizmoInteractionObserver.cs)、[IntentIdentity](../../Source/Commands/IntentIdentity.cs) 和 [UniversalActionRelay](../../Source/Commands/UniversalActionRelay.cs)。

- [x] **06a 识别输入来源。** 新增 `Commands/ModInputBindings.cs`。按类型和稳定动作键声明自绘控件、选择槽、快捷键或 HUD 操作。区分按下、持续、释放和取消。优先复用已有按钮、选点与 `RegisterSelectedPawnSlotAction`，不广播原始按键、鼠标坐标或全部 Event。
- [x] **06b 决定数据归属。** 同一类型可以同时有本地显示偏好、共享静态字段和主机动作。按成员注册，检查取值范围和预期修订。缓存、拖动坐标、渲染时钟、调试开关和用户凭据不进入共享状态。模块失配时仅禁用对应写操作。
- [x] **06c 合并重复输入。** 以来源控件、动作键、对象集和本次手势标识关联 Gizmo、窗口与快捷键。处理 IMGUI 多遍绘制、长按、焦点被其他窗口占用、聊天输入、框选和松开时切图。主机复核实际可操作对象，不能依赖房主当前选择。
- [x] **06d 回归。** 新增 `Tests/Universal/ModInputBindingChecks.cs`。覆盖同名不同技能、不同语言、子类控件、同帧双路径、连续合法点击、拖动取消、观战以及窗口遮挡。输入一次只提交一次，房主镜头和选择不受影响。

**双端验收**　Hive Creature Framework 单位组快捷键、Fortified 副炮自绘按钮、Melee Animation 征召菜单。用 Dubs Mint Minimap 的本地地图显示开关作为反例，确认不会变成全房共享设置。

<a id="t5-07"></a>
### T5-07 · U7　持续声源生命周期　P1

**依赖**　可独立开发，和 08a 串行修改地图通道注册。保留 [MirrorSyncPatches](../../Source/Sync/MirrorSyncPatches.cs) 的 `SoundStarter_PlayOneShot_Postfix`。该入口明确排除 sustain 和镜头声音。1.7 原版 `SustainerManager.AllSustainers` 可枚举活跃实例，`Sustainer.Maintain` 区分每帧、每 tick 和稀疏 tick，`End` 可能触发淡出。

- [x] **07a 只读采样。** 新增 `Sync/SustainedSoundPublisher.cs`。先验证活跃列表的开销与可见性，按地图提取稳定声源 ID、SoundDef、附着实体或固定格、开始代次及维护方式。排除音乐、UI、测试、镜头、本地预览和已结束实例。主机音频裁剪导致无法获得的声源标记为未知，有需要时由框架显式提供。
- [x] **07b 通道与生命周期。** 复用 [MapVisualFrame](../../Source/Sync/MapVisualFrame.cs) 的纪元、地图、版本和序号，以及 [MapVisualRegistry](../../Source/Sync/MapVisualRegistry.cs) 的失效与重发机制。声源允许无实体，不伪造 Actor ID。为非 MapComponent 数据源增加独立采样入口，检查当前通道占用后分配编号。按活跃集合发送变化和保活，空集合结束旧实例。分片未收齐或超限时禁止把截断当成删除。
- [x] **07c 客机播放。** 新增 `Sync/SustainedSoundPlayback.cs`。按实例创建、维护、淡出和释放，避免与本地已接管的乐器等声源重复。相同 Def 的不同设备可同时存在。遵从本地音量和视角，缺失资源静默降级。暂停不误结束，删图、超时、换档及断线释放自建实例，不调用全局停止。
- [x] **07d 回归。** 新增 `Tests/Universal/SustainedSoundChecks.cs`。用假播放器记录创建、维护、结束次数，覆盖乱序、重复、漏结束帧、同格双声源、实体移动与替换、晚加入、切图和本地已有声源。记录空闲采样、峰值帧大小与活跃实例上限。

**双端验收**　中世纪大修风车、Dubs Bad Hygiene 洗衣机或洒水器、Fortified 导弹。记录起停时间与重复播放，额外检查停机、摧毁、暂停和重连后的残音，确认一次性地图声音无回归。

<a id="t5-08"></a>
### T5-08 · U8　临时表现提供者与异步服务　P2

**依赖**　01 的执行归属、03 的结果核对。表现与服务分开传输，服务结果若修改世界，仍通过主机事务提交。

- [x] **08a 扩展表现来源。** 扩展 [RuntimeStateProviders](../../Source/Sync/RuntimeStateProviders.cs) 和 [RuntimePresentation](../../Source/Sync/RuntimePresentation.cs)。在现有 MapComponent + Actor 之外支持纯格点、跨地图对象和全局 HUD。提供者声明作用域、稳定 ID、版本、有效期和清理函数。不能把全局对象挂在任意当前地图上。新增数据形状与老版本隔离。
- [x] **08b 控制生命周期。** 允许同一组件的多个提供者各自拥有表现，按提供者隔离故障、占用关系和清理。处理实体晚到、同 ID 替换、重复帧、分片不全及切换地图。控制按钮必须携带本次运行标识，经主机确认仍在运行才可执行。表现数据不得直接触发玩法。
- [x] **08c 服务调用归属。** 扩展 [HostServiceExchange](../../Source/Commands/HostServiceExchange.cs) 与 `UniversalActionRelay.RegisterAsyncHostService`。明确本地查询、主机只读服务、可能产生费用或世界副作用的服务。按业务标识合并重复提交，设置队列上限、取消和超时策略。后台只处理不可变数据，回主线程后复核世界、请求人、目标和权限。敏感配置保留在服务端。过期响应不能写入新世界。
- [x] **08d 回归。** 新增 `Tests/Universal/RuntimeScopeChecks.cs` 和 `AsyncServiceOwnershipChecks.cs`。使用两个提供者和假服务，验证一端失配时另一端正常、并发重复只执行一次、连接代次变化、取消后迟到、响应异常、回退单机。测试不调用付费外部服务。

**双端验收**　复测魔法奥德赛持续施法与感知，新增一个独立地图表现提供者。RimTalk 人格生成已有主机异步桥，记忆扩展的向量请求单独判定。蓝图下载、更新检查等本地访问不因网络调用特征被自动转为共享服务。

<a id="task5-acceptance"></a>
## 4. 集成与验收

| 批次 | 可交付结果 | 合并检查 |
| --- | --- | --- |
| A · 01～04 | 从风险识别到消耗、移交、异步完成、结果对账的完整路径 | 优先验下表十个包中的更新、结算、容器场景。重复提交零额外消耗，断线后无重复领取或成员丢失 |
| B · 05～07 | 动态定义、独立输入、持续音源 | 旧引用清零，输入不影响房主 UI，声源能停止，不新增全局逐帧反射扫描 |
| C · 08 与全量复扫 | 多作用域表现、异步服务、能力报告更新 | 比较相同程序集的证据变化，区分已注册、候选、待核查、离线通过、双端通过和未测 |

首轮实机样本按工坊 ID 认领，模组名称只用于定位和验收，通用层不得按这些 ID 分支。

| 工坊 ID | 模组 | 对应任务 | 核对结果 |
| --- | --- | --- | --- |
| 3837470494 | Ocean Overhaul | 01、08 | 矿物数量、待结算队列、海底地图表现 |
| 3610194164 | Hive Creature Framework | 01、04、06 | 转组后唯一成员、当前工作、快捷键 |
| 2978572782 | Custom Quest Framework | 01、04 | 跨图持有者、落地点、任务阶段 |
| 3498575851 | Fortified Features Framework | 02、04、05、06、07 | 卸装与失败恢复、武器槽、动态定义及声音 |
| 3657580708 | ISEKAI RPG LEVELING | 03 | 材料减少量与修复耐久一致 |
| 3813394602 | ISEKAI DUNGEONS | 02、03 | 正常播放、提前关闭、断线均只结算一次 |
| 3613814532 | Ratkin Underground+ | 04 | 乘员、载具计数和地图实体一致 |
| 2891845502 | Alpha Genes | 03 | 基因状态与工具消耗一致 |
| 3590863552 | Progression: Education | 05 | 课程、日程与动态 Def 同步 |
| 3852840657 | Simple sidearms | 04、06 | 武器唯一归属、切换和任务状态 |

<a id="task5-live-acceptance"></a>
## 5. 独立测试任务（待独立测试会话认领）

开发认领人与实机验收分开登记。每项按基础验收策略执行：使用本轮部署后的隔离双端配置，记录实际模组 MVID、操作者、前后对象与数量、日志增量；需要视觉时随机 5 节点逐对检查后立即清理截图。未实测项一律为待验，不能以离线测试替代。

| 编号 | 验收主题与通过标准 | 当前状态 |
| --- | --- | --- |
| T5-QA-01 | 组件 Update/OnGUI：Ocean Overhaul 的 VentTracker.FrameUpdate→SettleOre、Hive Creature Framework 的 AcceptUnit、Custom Quest Framework 跨图 Advance；正常显示与输入登记仍可运行，主机只发生一次世界写入。并检查 Rigor Mortis、米莉拉补丁的回调和错误限频。 | 待验；T5-01 专项 5/5 已离线通过，不代表实机通过 |
| T5-QA-02 | 窗口终局：ISEKAI DUNGEONS 的两次动画/PostClose 路径、同一物件新一次开启动画的新操作 ID、未播完提前关闭、回车与双击同帧、发起人断线；实际宝箱堆叠、奖品 ID、数量和领取人逐一对账。Fortified 的 PostClose 先确认是否仅预览。 | 待验；T5-02 当前专项 9/9 已离线通过（含 R4-08 窗口配额回归），执行 `.verify/task5-02/T502Checks.csproj`，实机未执行 |
**Side A 复审与合拢回执（2026-12-22，`dev-sideA-audit`）**：已完成 `T5-03..08` 逐卡审计与 `Tests/Universal/Program.cs` 接线核验（0 个 `<Compile Remove>`），实跑结果：`T5-03`（`HostMutationPlanChecks` `14/14`）、`T5-04`（`ContainerTransferChecks` `16/16`）、`T5-05`（`DynamicDefinitionProviderChecks` `11/11`）、`T5-06`（`ModInputBindingChecks` `7/7`）、`T5-07`（`SustainedSoundChecks` `7/7`）、`T5-08a`（`RuntimeScopeChecks` `6/6`）、`T5-08b`（`AsyncServiceOwnershipChecks` `11/11`）全部通过；实机 `T5-QA-01..09` 待独立测试会话部署双端验收。

| T5-QA-03 | 跨对象结算：ISEKAI RPG LEVELING 的修复同时核对精华数量和耐久；Alpha Genes 核对基因与工具；魔法奥德赛付款与锻造不重复扣费。 | 待验；`T5-03` 已在 `UniversalChecks` 整仓实跑 `14/14 PASS`，实机未执行 |
| T5-QA-04 | 容器与跨图：Ratkin Underground+ 乘员弹出核对 Remove、Spawn、enterPawns 归属；Simple sidearms 和 Fortified 的装备、槽位、同成员冲突、切换与任务保持一致。 | 待验；`T5-04` 已在 `UniversalChecks` 整仓实跑 `16/16 PASS`，实机未执行 |
| T5-QA-05 | 动态 Def：Progression: Education 从玩家 UI 开课/排课/停课/删除并重连；Fortified 动态机械胶囊校验引用与退役；启动期普通定义不得误发生成。 | 待验；`T5-05` 已在 `UniversalChecks` 整仓实跑 `11/11 PASS`，实机未执行 |
| T5-QA-06 | 自绘输入：Hive Creature Framework 快捷键、Fortified 自绘副炮按钮、Melee Animation 征召菜单不重复触发；Dubs Mint Minimap 本地显示偏好不得跨房传播。 | 待验；`T5-06` 已在 `UniversalChecks` 整仓实跑 `7/7 PASS`，实机未执行 |
| T5-QA-07 | 持续声源：风车、洗衣机/洒水器、导弹等支持对象，检查起停、暂停、摧毁、重连、切图、重复帧、一次播放不回归，不残留自建声源。 | 待验；`T5-07` 已在 `UniversalChecks` 整仓实跑 `7/7 PASS`，实机未执行 |
| T5-QA-08 | 临时表现 / 异步服务：魔法奥德赛持续施法与感知，新增独立地图表现提供者和多个同组件提供者；旧 ID、迟到响应、取消、重连、退回单机均不得写入新世界。付费服务不在测试内调用。 | 待验；`T5-08a`（`6/6`）与 `T5-08b`（`11/11`）已在 `UniversalChecks` 整仓实跑 `PASS`，实机未执行 |
| T5-QA-09 | 合并门禁：最新部署候选执行 `python Tests/run_offline.py` 和真实 AManaOdyssey DLL 的 --interaction-six；结果回填报告路径、退出码及关键日志。对可替代同一套 SDK 的通用桥补扫插件更新/输入/取消行为。 | **Round-3 离线 5 门禁全绿 + 全图基线零漂移已通 / `dual_roundtrip` 首例拆除边界诚实保留**（`2026-12-23`，`RimCoop.dll` **`2BD1E9E175E026FEC1C5AFC1565173C07DC40AD32FDB867ACE1DAE71DADC16E7`** `3,808,256 B`，`RimCompatBatchRunner.dll` **`9EE83678B7BDC3D49A86EE4348DF18BDCF04CDC351F05F7EA91E7DA6A9E1539B`**）：Release `-warnaserror` `0W/0E`、`run_offline.py` `8/8`（**`1,911 passed`**，`_Work/offline/20261223-101947-177586Z`）、`--contracts` `97/97`、`--interaction-six AManaOdyssey.dll` `20/20`（929 types）；实机 Preflight（Host `FPS 59.98 / TPS 60.0`）与**基线全图收敛等待已 100% 通过**（`3,522/3,522`, `CompValueDrift=0`, `FullInSync=true`，Round-2 的 12 个常驻漂移已彻底消除），`stagedRoundTrips[0]` `QE_SubMap_Burrow` 入图同步一致但在无子图孤立 `Destroy` 时报 `cleanupErrors=1` + 客机 `储存区 4` GABS 待确认告警致 `automatedPlatformPassed=false`（跑后全图仍 `3,537/3,537 FullInSync=true`，详见 `fix-backlog.md` 与 `_Work/live-qa-20261223/summary.md`） |

**每项提交条件**

1. 在 [Tests/Universal/Program.cs](../../Tests/Universal/Program.cs) 或其已调用的测试组接线，确保新用例实际被发现。每项提供正常、拒绝、重复、失效或清理用例。对复用机制至少用两种实现或继承变体，禁止只验证目标模组的字段存在。
2. 在隔离副本运行 `dotnet build Source/RimCoop.csproj -c Release -warnaserror` 和 `python Tests/run_offline.py --suite Universal`。涉及编解码补跑 Command、Sync、Net。涉及兼容模式补跑 Mirror。批次合并后执行 `python Tests/run_offline.py` 全套，并按 [SDK 专项命令](../mod-sdk.md#6-主机事务与临时表现内部适配接口)复核现有真实程序集绑定。
3. 核对单机、房主本地、客机、观战、缺模组、迟到、暂停、重连和切档。记录构建哈希、模组 MVID、命令退出码、前后对象 ID、数量、回执、拒绝原因、帧耗时与流量。既有 [UL-QA](../task.md#universal-three-qa) 和 [MO-QA](../task.md#mana-interaction-qa) 复用证据，勿重复计为新覆盖。
4. 实机由测试会话按 [AGENTS.md](../../AGENTS.md) 执行。使用 rimdeploy 计划和授权部署，核对最新构建与安装哈希，不保留部署备份。仅用隔离双端配置，随机 5 个节点逐对视觉抽检，验后立即清理截图。记录 VerseErrors、VerseWarnings、Waylith WARN、launch.log 增量及重复次数、RimCoop.Status 和 ModCompat，结束恢复配置。
5. 把代码完成、离线验证、双端实测分别回填。未实测项保持待验，发现缺陷登记到[修复清单](fix-backlog.md)。不得以扫描命中数下降代替兼容结论。
