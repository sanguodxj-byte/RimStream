# RimStream v2 开发任务：主机权威镜像世界

> **架构基线**：[RimStream v2 架构设计](01_Engine_Research_And_Architecture.md)  
> **核心路线**：主机单点权威模拟（独占 `TickManager`）+ 客机原生镜像世界（加载一致 Mod、原生 `Scribe` 入图、禁用本地模拟 Tick、全操作走主机权威 RPC）。  
> **代表性基准 Mod**：**灵能扩展（VPE）**、**载具扩展（Vehicle Framework / VVE）**、**本地巨兽框架（GCF）**、**米莉拉种族（Milira Race）**、**涅瓦莲种族（Nivarian Race）**。  
> **标准 200-Mod 持久化排序档**：[mods_200_profile.xml](profiles/mods_200_profile.xml)（可直接导入 RimWorld / RimSort）｜[可读序号清单](profiles/mods_200_order.txt)｜[结构化清单](profiles/mods_200_manifest.json)｜[再生脚本](../_Work/m4-live-verify/build_200_mod_profile.py)  
> **终审关闭与正式部署基线（2026-12-22 → 2026-12-23 Round-3 收敛更新）**：（历史基线：`2DF245C3...` `3,802,112 B` → Round-1：`4A27256B...` → Round-2：`279BD380...` `3,804,672 B`）**Round-3 最新正式部署**已合入 12 个常驻非结构漂移根因修复（`ComponentEffectAnalysis` `Ldflda` 绑定收紧、`PostExposeData` 非 Scribe 辅助方法覆写值字段过滤、`null`/空引用列表哈希对齐、零字段标记组件 `O(1)` 脏扫描放行）与短断线二次追赶 `CatchupPhase.SendingRepairFrames` + `Pawn` 健康/持有物原位刷新闭环（含新增回归 `T6QA04_*` / `T5QA09_*`），通过全部 5 道离线硬门禁（`RimCoop.csproj` Release `-warnaserror` **`0W/0E`**、`--contracts` **`97/97 PASS`**、`--interaction-six AManaOdyssey.dll` **`20/20 PASS`**、`python Tests/run_offline.py` **`8/8` 套件 `1,911/1,911 PASS`**），通过 `rimdeploy.py` 零备份部署至 `D:\Steam\steamapps\common\RimWorld\Mods\RimCoop`（`RimCoop.dll` **`3,808,256 B`**，SHA-256 **`2BD1E9E175E026FEC1C5AFC1565173C07DC40AD32FDB867ACE1DAE71DADC16E7`**，`MATCH: True`），并同步 `RimCompatBatchRunner.dll`（SHA-256 **`9EE83678B7BDC3D49A86EE4348DF18BDCF04CDC351F05F7EA91E7DA6A9E1539B`**，`MATCH: True`）。详见 [Round 3 分配板](task/round3-allocation.md) 与 [fix-backlog.md](task/fix-backlog.md)。
> **协同入口**：所有任务认领、写窗协调与进度汇报统一在 [Round 3 协同开发分配板](task/round3-allocation.md) 与 [待修复项与实机补跑任务清单](task/fix-backlog.md) 进行（M1–M5 与二期通用层历史记录见 [Round 2 分配板](task/round2-allocation.md)）。

<a id="ulc-batch1-qa"></a>
## 通用层整合 Batch 1 · 待部署与双端实机待测清单（工作区基线 `b6644bf8be9fbbb6dc09844935e8626ad6e5cd1e987fb19203ecc7a714b0c4c6`）

> **开发与离线验证回执（2026-12-24，工作区尚未部署）**：已完成通用层整合 Batch 1——① 将 `ModCompatRelayBridge` 全部 11 项 `OptionalAdapters` 统一收口到 `TryApplyOptionalAdapter` 开关与状态追踪，并把 `GiddyUp` 空坐骑护栏从 `Core/MirrorClientPatches.cs` 迁入可选适配层；② 将 R613 PE/IL 静态扫描器 `SuppressRenderDrivenTickSchedulers` 拆出至引擎通用层 [RenderSideEffectSuppressor.cs](../Source/Core/RenderSideEffectSuppressor.cs)（保留 `ModCompatRelayBridge` 转发兼容）；③ 将 [ThingScribeSerializer.ThingsAndComps.cs](../Source/Sync/ThingScribeSerializer.ThingsAndComps.cs) 的 `AlienComp` 硬编码泛化为通用 `Color?` / `List<Color?>` / `colorChannels` 结构化外观组件识别与水合；④ 将 [MirrorXmlSanitizer.cs](../Source/Mirror/MirrorXmlSanitizer.cs) 与 [HostDefCatalogBuilder.cs](../Source/Mirror/HostDefCatalogBuilder.cs) 的 `VehiclePawn`/`Vehicle` 子串判断替换为结构化分类器；⑤ 将 [BurstVisualAdapter.cs](../Source/Sync/BurstVisualAdapter.cs) 升级为声明式 `StructVisualAdapterSpec`（`Sync/` 零第三方模组硬编码）。
> **离线全门禁通过**：工作区 [RimCoop.dll](../1.7/Assemblies/RimCoop.dll)（`4,016,128 B`，SHA-256 `b6644bf8be9fbbb6dc09844935e8626ad6e5cd1e987fb19203ecc7a714b0c4c6`）通过 `dotnet build -c Release -warnaserror`（`0W/0E`）、`python Tests/run_offline.py`（`_Work/offline/20261224-002537-117156Z`，`8/8` 套件 **`1,951/1,951 PASS`**，含新增 `ULC_Batch1_OptionalAdapterGating_GenericNullableColor_StructVisualSpec_AndClassifiers`）、`--contracts`（**`97/97 PASS`**）与真实工坊 `AManaOdyssey.dll` `--interaction-six`（**`23/23 PASS`**）。正式目录 `Mods\RimCoop` 仍为上一版（待部署后再执行以下实机待测项）：

- [ ] **`ULC-B1-QA-01` · 部署与 11 项 `OptionalAdapters` 开关对照实机验证**：待现有实机退出后，经 `rimdeploy.py` 将 `b6644bf8...` 零备份部署至 `Mods\RimCoop` 并核对双端哈希一致；在 570-Mod 隔离双端分别测试默认启用与 `RIMCOOP_DISABLE_ADAPTERS=GiddyUp,IsekaiVfx,AManaOdyssey` 启动，核实禁用时对应专属适配被安全跳过、通用同步与无报错运行不受影响，且日志中无红字或高频黄字刷屏。
- [ ] **`ULC-B1-QA-02` · `Core/RenderSideEffectSuppressor`（R613）实机复验**：双端 570-Mod 入图后，在镜像客机打开殖民者日志页签（`ITab_Pawn_Log`）并执行无上限 UI BFS，核对 `SpeakUp` 等渲染期调度器仍被通用 PE/IL 扫描器准确抑制，零 `[SpeakUp] tried to repeat a reply` 报错与零 `syncFaultsFound`。
- [ ] **`ULC-B1-QA-03` · 泛化外观颜色水合（原 `AlienComp`）与 HAR/非 HAR 种族双端外观对账**：双端加载含 Ratkin/HAR 及其他自定义着色组件角色，触发基因/外观/装备就地刷新与定向修复，核对 `CompValueDrift == 0`、`FullInSync == true`、合法 `null` 色槽不被误涂白、且角色贴图无白块或缺失（含随机 5 节点双端截图核验并清图）。
- [ ] **`ULC-B1-QA-04` · 结构化 `VehiclePawn` 分类（缺包/XML 清洗）与声明式 `BurstVisualAdapter` 实机验证**：① 使用含载具的非对称缺包对照或快照清洗流程，验证载具类 Pawn 仍被正确识别并安全降级为 `Pawn`；② 触发 `IsekaiCreatures` / `IsekaiLeveling` 爆裂与光环 VFX，核实客机表现正常回放、切图/退房零残影；③ 收尾后验证 `rimbatch/coop_compare_integrity` 满足 `structuralInSync == true` 且遥测回退增量为 `0`。

<a id="ulc-batch2-qa"></a>
## 通用层整合 Batch 2 · 待部署与双端实机待测清单（叠加 Batch 1，工作区基线 `15a8c57dfdb46c765c3fef1bce6ca619f433a661cb76c87e69f2e97cb960b09c`）

> **开发与离线验证回执（2026-12-24，工作区尚未部署）**：已完成通用层整合 Batch 2——① 新增通用 64 位 FNV-1a 哈希原语 [SyncHash.cs](../Source/Sync/SyncHash.cs)，收敛 [SyncPerfTuning.cs](../Source/Sync/SyncPerfTuning.cs)、[WorldReferenceBatch.cs](../Source/Sync/WorldReferenceBatch.cs) 与 [SectorIntegrityReconciler.cs](../Source/Sync/SectorIntegrityReconciler.cs) 的重复哈希实现（完整保留 `MixStringChars` 与 `MixStringOrZero` 两种空串语义位级兼容）；② 新增单一权威 `ThingComp` 字段 Schema 缓存 [CompSchemaRegistry.cs](../Source/Sync/CompSchemaRegistry.cs)，统一 [SectorIntegrityReconciler.cs](../Source/Sync/SectorIntegrityReconciler.cs)、[ThingScribeSerializer.ThingsAndComps.cs](../Source/Sync/ThingScribeSerializer.ThingsAndComps.cs) 与 [ComponentScalarDeltaSync.cs](../Source/Sync/ComponentScalarDeltaSync.cs) 对持久化字段、脏扫描字段、IL Scribe 绑定、省略默认值复位、标量类型分类、Thing 引用与 `Color?`/`List<Color?>`/`colorChannels` 外观槽位的元信息读取（消除重复反射扫描与重复缓存表）；③ 在 [UniversalActionRelay.cs](../Source/Commands/UniversalActionRelay.cs) 中提取共享异步宿主执行核心（`TryResolveAuthorizedAsyncHostCall` / `TryValidateCompletedAsyncHostTarget` / `TryEncodeCompletedAsyncTaskValue`），由 `AsyncServiceWire` 与旧 `ChannelAsyncRpcReq/Resp` 双协议共同复用，同时保留双方线协议与权限/过期校验契约；④ 新增离线契约回归 `ULC_Batch2_SyncHash_CompSchemaRegistry_AndScalarFieldParity`。
> **离线全门禁通过**：工作区 [RimCoop.dll](../1.7/Assemblies/RimCoop.dll)（`4,021,248 B`，SHA-256 `15a8c57dfdb46c765c3fef1bce6ca619f433a661cb76c87e69f2e97cb960b09c`）通过全部 9 项工程构建 `0W/0E`（`_Work/offline/20261224-005041-424583Z`）、`python Tests/run_offline.py`（`8/8` 套件 **`1,952/1,952 PASS`**）、`--contracts`（**`97/97 PASS`**）与真实工坊 `AManaOdyssey.dll` `--interaction-six`（**`23/23 PASS`**）。正式目录 `Mods\RimCoop` 尚未部署（待统一经 `rimdeploy.py` 部署后再执行以下实机待测项）：

- [ ] **`ULC-B2-QA-01` · 部署与 `CompSchemaRegistry` 单一 Schema 完整对账/故障注入实机验证**：经 `rimdeploy.py` 将叠加 Batch 1+2 的 `15a8c57d...` 零备份部署至 `Mods\RimCoop` 并核对双端哈希一致；在 570-Mod 隔离双端执行整图完整对账与 `KeepComps` 故障注入（覆盖 `comp_value`、`comp_ref`、`pawn_health`、`pawn_inventory`、`missing_thing`），核实单一 Schema 路径下 `CompValueDrift == 0`、`FullInSync == true`、`snapshotFallbacksTriggered == 0`，且零快速脏扫描漏报与零红字/高频黄字刷屏。
- [ ] **`ULC-B2-QA-02` · `SyncHash` 签名一致性与短断线重连/切图稳定性实机验证**：在 570-Mod 双端下覆盖派系关系变更、世界引用同步、客机短断线重连追赶与跨图切换，验证 `SyncHash` 统一路径下无误判摘要失配，`resumeFallbackCount` 与 `activeIsolatedFaultCount` 增量为 `0`，`rimbatch/coop_compare_integrity` 满足 `structuralInSync == true`。
- [ ] **`ULC-B2-QA-03` · `UniversalActionRelay` 共享异步宿主核心实机验证**：在启用含异步服务的模组（如 `RimTalk` 对话/人格 RPC 或同类异步目标调用）下由客机触发真实异步调用，并对照观察者只读权限拒绝与切图/过期 Epoch 丢弃场景，核实无重复回包、无挂起表泄漏、`relayMismatchCount` 与 `queueRejections` 异常增量为 `0`（收尾执行随机 5 节点双端截图视觉核验并立即清理临时截图）。

<a id="ulc-batch3-qa"></a>
## 通用层整合 Batch 3 · 待部署与双端实机待测清单（叠加 Batch 1+2，工作区基线 `962893e18bc7f8c280c2b2e0c56f53cc6723f2a9a487337cc0c23be56c860c00`）

> **开发与离线验证回执（2026-12-24，工作区尚未部署）**：已完成通用层整合 Batch 3——① 新增共享下拉菜单选项标签与采集生命周期 [DropdownOptionCapture.cs](../Source/Commands/DropdownOptionCapture.cs)（`DropdownOptionCapture` + `DropdownOptionTagTable<T>`），收口 [GenericITabCompSync.cs](../Source/Commands/GenericITabCompSync.cs)、[UniversalGizmoInteractionObserver.cs](../Source/Commands/UniversalGizmoInteractionObserver.cs)、[RemotePromptBridge.cs](../Source/Commands/RemotePromptBridge.cs) 与 [UniversalIntentPatches.cs](../Source/Commands/UniversalIntentPatches.cs) 的重复 `FloatMenu.options` 反射访问、`DropdownTargetsByOption` 表与 `FloatMenuOption.Chosen` 采集编排（维持 ITab → Gizmo 执行顺序与零新增 Harmony 钩子）；② 将 [WorldEventSync.cs](../Source/Sync/WorldEventSync.cs)、[ColonyStateSync.Registration.cs](../Source/Commands/ColonyStateSync.Registration.cs)、[MapDrawResources.cs](../Source/Sync/MapDrawResources.cs)、[ClientSyncApplier.SubstatesAndReconcile.cs](../Source/Sync/ClientSyncApplier.SubstatesAndReconcile.cs) 与 [HostSyncPublisher.SubstatesAndWorld.cs](../Source/Sync/HostSyncPublisher.SubstatesAndWorld.cs) 的独立 FNV-1a 辅助函数迁移至 [SyncHash.cs](../Source/Sync/SyncHash.cs)（保持位级一致）；③ 将 [ColonyDialogAndCaravanSync.cs](../Source/Commands/ColonyDialogAndCaravanSync.cs)、[ContainerFishingPortalSync.cs](../Source/Commands/ContainerFishingPortalSync.cs)、[RitualAndLaunchSync.cs](../Source/Commands/RitualAndLaunchSync.cs)、[GenericITabCompSync.cs](../Source/Commands/GenericITabCompSync.cs)、[GlobalAndDlcDialogSync.cs](../Source/Commands/GlobalAndDlcDialogSync.cs)、[VanillaExpandedCompatBridge.cs](../Source/Commands/VanillaExpandedCompatBridge.cs)、[RemotePromptBridge.cs](../Source/Commands/RemotePromptBridge.cs) 与 [UniversalGizmoSliderSync.cs](../Source/Commands/UniversalGizmoSliderSync.cs) 中重复的 `RimCoop_SendFailed` 本地提示收敛至 `ColonyStateSync.NotifyClientSendFailed()`；④ 在 [CompatBridgeAuditChecks.cs](../Tests/Universal/CompatBridgeAuditChecks.cs) 新增 `ULC_Batch3_DropdownOptionCapture_AndSyncHashHelperParity`。
> **离线全门禁通过**：工作区 [RimCoop.dll](../1.7/Assemblies/RimCoop.dll)（`4,023,296 B`，SHA-256 `962893e18bc7f8c280c2b2e0c56f53cc6723f2a9a487337cc0c23be56c860c00`）通过全部 9 项工程构建 `0W/0E`（`_Work/offline/20261224-010116-852052Z`）、`python Tests/run_offline.py`（`8/8` 套件 **`1,953/1,953 PASS`**）、`--contracts`（**`97/97 PASS`**）与真实工坊 `AManaOdyssey.dll` `--interaction-six`（**`23/23 PASS`**）。正式目录 `Mods\RimCoop` 尚未部署（待统一经 `rimdeploy.py` 部署后再执行以下实机待测项）：

- [ ] **`ULC-B3-QA-01` · 部署与共享 `DropdownOptionCapture` 实机交互验证**：经 `rimdeploy.py` 将叠加 Batch 1+2+3 的 `962893e1...` 零备份部署至 `Mods\RimCoop` 并核对双端哈希一致；在 570-Mod 隔离双端中分别操作 ITab 下拉菜单、模组 Gizmo 下拉菜单及 `RemotePrompt` 弹窗选项，核实客机选项修改均正确转发至主机并回同步、观察者只读状态下不产生任何本地变更、`relayMismatchCount == 0`。
- [ ] **`ULC-B3-QA-02` · 统一 `SyncHash` 辅助签名实机回归**：覆盖任务状态变更（`QuestManager`）、工作台清单编辑（`BillStack`）、派系/战斗/关系记录变更以及子状态重复负载去重与 `MapDrawResources` 贴图令牌解析，核实双端无摘要误报、无漏同步且 `structuralInSync == true`。
- [ ] **`ULC-B3-QA-03` · 统一 `NotifyClientSendFailed` 断链/拒写提示实机验证**：在客机模拟断链或观察者权限受限场景下触发远征/传送舱/门户/滑块/ITab/弹窗发送失败路径，核实普通客机稳定弹出一次本地 `RimCoop_SendFailed` 且不污染主机日志，观察者静默拦截无多余弹窗与红字报错（收尾执行随机 5 节点双端截图核验并立即清理临时截图）。

<a id="ulc-batch4-qa"></a>
## 通用层整合 Batch 4 · 待部署与双端实机待测清单（叠加 Batch 1+2+3，工作区基线 `197dfcaabbe8322e4e3f016e414158ab876e57ea9f7ee04bfc52e4eb68f74bba`）

> **开发与离线验证回执（2026-12-24，工作区尚未部署）**：已完成通用层整合 Batch 4——① 完成全仓库 FNV-1a 哈希常量的 100% 收口：将 [HostSyncPublisher.EntitiesAndGrids.cs](../Source/Sync/HostSyncPublisher.EntitiesAndGrids.cs)、[HostSyncPublisher.PosesAndVitals.cs](../Source/Sync/HostSyncPublisher.PosesAndVitals.cs) 与 [HostSyncPublisher.SubstatesAndWorld.cs](../Source/Sync/HostSyncPublisher.SubstatesAndWorld.cs) 中全部剩余 163 处内联 FNV-1a 循环迁入 [SyncHash.cs](../Source/Sync/SyncHash.cs)（`Source/` 内已清零所有游离魔数，位级一致）；② 收口 `MapSubstateKind` 策略元数据至 [NetStateCatchupVerifier.cs](../Source/Sync/NetStateCatchupVerifier.cs)（`NetStateCatchupDomainPolicy` 新增 `IsWorldScoped`、`GetFlushOrder`、`DeduplicatesHeavyPayload`），由 [HostSyncPublisher.SubstatesAndWorld.cs](../Source/Sync/HostSyncPublisher.SubstatesAndWorld.cs) 与 [ClientSyncApplier.SubstatesAndReconcile.cs](../Source/Sync/ClientSyncApplier.SubstatesAndReconcile.cs) 共同引用单一权威表；③ 在 [UniversalTransferableRelay.cs](../Source/Commands/UniversalTransferableRelay.cs) 提取共享地图货运提交与无上限合并重建辅助（`SubmitMapCargoAction` 与 `BuildMergedTransferables`），收敛 [ColonyDialogAndCaravanSync.cs](../Source/Commands/ColonyDialogAndCaravanSync.cs)、[RitualAndLaunchSync.cs](../Source/Commands/RitualAndLaunchSync.cs) 与 [ContainerFishingPortalSync.cs](../Source/Commands/ContainerFishingPortalSync.cs) 的重复提交、观察者拦截及堆叠合并代码（`BuildMergedTransferables` 不设 32 栈上限）；④ 在 [CompatBridgeAuditChecks.cs](../Tests/Universal/CompatBridgeAuditChecks.cs) 新增 `ULC_Batch4_SyncHashComplete_SubstatePolicy_AndTransferableHelpers`（覆盖天气/隐藏物/分析/水体/核心容器与视觉/灵能熵签名位级对照、25 域策略表全覆盖校验、观察者拦截及 40 栈无上限合并）。
> **离线全门禁通过**：工作区 [RimCoop.dll](../1.7/Assemblies/RimCoop.dll)（`4,022,784 B`，SHA-256 `197dfcaabbe8322e4e3f016e414158ab876e57ea9f7ee04bfc52e4eb68f74bba`）通过全部 9 项工程构建 `0W/0E`（`_Work/offline/20261224-011559-877944Z`）、`python Tests/run_offline.py`（`8/8` 套件 **`1,954/1,954 PASS`**）、`--contracts`（**`97/97 PASS`**）与真实工坊 `AManaOdyssey.dll` `--interaction-six`（**`23/23 PASS`**），Harmony `.Patch(` 净增量 `0`（`+2/-2`）。正式目录 `Mods\RimCoop` 尚未部署（待经 `rimdeploy.py` 统一部署后再执行以下实机待测项）：

- [ ] **`ULC-B4-QA-01` · 部署与全量 `SyncHash` 签名双端实机复验**：经 `rimdeploy.py` 将叠加 Batch 1+2+3+4 的 `197dfcaa...` 零备份部署至 `Mods\RimCoop` 并核对双端哈希一致；在 570-Mod 隔离双端覆盖天气切换、灵能熵/免疫/技能/需求/记忆/伤病变动、隐藏物品/分析进度/水域/气体网格/室温变动、容器与作物视觉状态变动，核实双端无误判摘要失配、无漏同步、`snapshotFallbacksTriggered == 0`。
- [ ] **`ULC-B4-QA-02` · `NetStateCatchupDomainPolicy` 25 域元数据与重连顺序实机验证**：触发含 `WorldPawns`、`Quests`、`Ideos`、`WorldReferences` 与 `Lords` 的短断线重连追赶与切图，核实发布顺序严格遵循 `WorldPawns (0)` → `Quests/Ideos (1)` → 其余域 `(2)`，重复重型子状态载荷正确去重，`resumeFallbackCount == 0` 且 `structuralInSync == true`。
- [ ] **`ULC-B4-QA-03` · `UniversalTransferableRelay` 共享远征/传送舱/门户货运实机验证**：在客机分别执行 `Dialog_FormCaravan`、`Dialog_LoadTransporters`（含 >32 种不同物品堆叠）与 `Dialog_EnterPortal` 装填与提交，并验证观察者只读拦截与断链失败本地提示，核实主机准确接收并生成对应装填任务/Lord、无堆叠截断、`relayMismatchCount == 0`（收尾执行随机 5 节点双端截图核验并立即清理临时截图）。

<a id="task7"></a>
## [Task 7 · 镜像一致性与联机质量](task/task7.md)

<a id="r5-fixes"></a>
### R5 · 现用整合包双人联机修复

按 [R5 实机与离线复现](task/task7.md#r5-fixes) 排序。优先解决普通操作导致重载、持续漂移和长帧。旧任务的离线通过记录保留，本轮按新证据验收。

| 状态 | 修复任务 | 优先级 | 依赖与实机复测 |
| --- | --- | --- | --- |
| [ ] | [R5-01 分离远程工作来源与未完成交易](task/task7.md#r5-01) | P0 | 先做，COOP-QA-01 |
| [ ] | [R5-02 消除 Pawn 定向修复中的重复加载](task/task7.md#r5-02) | P0 | COOP-QA-02、03、05 |
| [ ] | [R5-03 定位双端首个真实漂移字段](task/task7.md#r5-03) | P0 | 先保留修复前样本，COOP-QA-03 |
| [ ] | [R5-04 按差异组件修复并复核](task/task7.md#r5-04) | P0 | 依赖 02、03，COOP-QA-02、03 |
| [ ] | [R5-05 批内复用 Scribe 引用索引](task/task7.md#r5-05) | P1 | 先分段计时，COOP-QA-04、05 |
| [ ] | [R5-06 定位 Lords 长帧并缩小刷新范围](task/task7.md#r5-06) | P1 | 计时与 05 一起做，COOP-QA-04 |

- [ ] **双端恢复、长帧与画面复测**　[五项测试与证据要求](task/fix-backlog.md#coop-recovery-qa) · 使用现用 570 项整合包（561 个工坊模组）和本轮新构建。旧版实机回执只作对照。

### 前轮开发与验收记录

先复现[现用整合包双端终报](task/fix-backlog.md#L1145)中的角色渲染异常、组件漂移、实体修复耗尽及交易菜单异常。**第一批**由同步开发串行处理 [T7-03](task/task7.md#t7-03) 与 [T6-05a](task/task6.md#t6-05)，交互开发排查 [T6-12a](task/task6.md#t6-12)，测试开发从 [T7-06a](task/task7.md#t7-06) 固定回归。见[分派顺序](task/task7.md#dispatch)、[写窗登记](task/round3-allocation.md#task7-allocation)与[实机验收](task/task7.md#acceptance)。

| 编码任务 | 优先级 | 交付结果 | 前置条件或协同范围 |
| --- | --- | --- | --- |
| [x] [T7-03](task/task7.md#t7-03) | P0 | 修复角色外观刷新，延迟绑定尚未到达的依赖 | Side B：`T703a/b/c` 3/3 PASS（实机待验） |
| [x] [T7-05](task/task7.md#t7-05) | P0 | 找出真实漂移字段，阻止无效修复升级为重载 | Side B：`T7_05a/b/c` 3/3 PASS（实机待验） |
| [x] [T7-01](task/task7.md#t7-01) | P0 | 阻止失败生成和延迟刷新被提前确认 | Side B：`T7_01_OutcomeAndWatermark_*` PASS（实机待验） |
| [x] [T7-06](task/task7.md#t7-06) | P0 | 复现整包故障并补多人回归 | Side B：`T7_06a/b` 3/3 PASS（实机待验） |
| [x] [T7-04](task/task7.md#t7-04) | P1 | 断线后找回事务结果 | T6-02、T5-02～03（Side A：`HostMutationPlanChecks` `3/3 PASS`，实机待验） |
| [x] [T7-07](task/task7.md#t7-07) | P1 | 并发操作的目标状态与冲突处理 | 配置接 T6-08（Side A：已接 `TimeControlGuard.EvaluateHostRequest` + `T7_07Checks` `4/4 PASS`，实机待验） |
| [x] [T7-10](task/task7.md#t7-10) | P1 | 验证现有双队列的顺序、公平性与内存上限 | 复用现有队列，与 T6-07 协调（Side A：`NetChecks` `942/942 PASS`；`Universal` 旧 `BlockingCollection` 夹具待迁） |
| [x] [T7-02](task/task7.md#t7-02) | P1 | 操作延迟与镜像积压监测 | Round-2 实机已采集双端 FPS/TPS（Host `60.41 / 59.96`、Client `P50 42.2 / 59.73`）与 `PerfTelemetryTracker` |
| [x] [T7-08](task/task7.md#t7-08) | P2 | 协同暂停、开局就绪与掉线等待 | Round-2 已实机核对断线重连、1x/暂停切换与缺包握手断开 |
| [x] [T7-09](task/task7.md#t7-09) | P2 | 按运行负载调整同步预算 | Side B：`T7_09_LoadAdaptiveBudget_*` PASS（实机待验） |
| [x] [T7-11](task/task7.md#t7-11) | P2 | 按客机视野调度表现数据 | Side B：`T7_11_PeerViewportScheduler_*` PASS（实机待验） |
| [x] [T7-12](task/task7.md#t7-12) | P2 | 字段和组件差量同步 | Side B：`T7_12_ScalarDelta_*` 4/4 PASS（实机待验） |

<a id="task6"></a>
## [Task 6 · 架构收敛与性能优化](task/task6.md)

05a、12a 两处兼容问题先做，性能优化和删除旧逻辑分别验收。见[开发顺序](task/task6.md#dispatch)、[登记入口](task/round3-allocation.md#task6-allocation)与[实机验收](task/task6.md#acceptance)。

| 编码任务 | 优先级 | 交付结果 | 依赖与约束 |
| --- | --- | --- | --- |
| [x] [T6-01](task/task6.md#t6-01) | P0 | 合并 Scribe 跨引用清洗，消除同批重复处理 | Side B：`Mirror_T6_01_SinglePassCrossRefSanitization` PASS（实机待验） |
| [x] [T6-02](task/task6.md#t6-02) | P0 | 窗口结算由房主生成结果，逐步退出客机新实体 XML 上行 | T5-02、03，容器路径接 04（Side A：`WindowSettlementChecks` `T602a/b/c` `5/5 PASS`，实机待验） |
| [x] [T6-03](task/task6.md#t6-03) | P0 | WorldPawns 统一检测和发布，保留任务引用顺序 | 与 01 串行，共用 Sync 目录（Side B：`WorldRelayChecks` `T6_03_*` `4/4 PASS`，实机待验） |
| [x] [T6-04](task/task6.md#t6-04) | P1 | 室温与真空变化按需刷新思绪 | 保留镜像无模拟 Tick 的刷新能力（Side B：`SyncChecks` `276/276 PASS` 含 `92g-1..92g-11`，实机待验） |
| [x] [T6-05](task/task6.md#t6-05) | P0 → P1 | 修复省略字段和非零默认值，再验证摘要优化 | Side B：`T605_KeepCompsDefaultsAndAliases` + `T605_FastDigestDirtyScan` PASS（实机待验） |
| [x] [T6-06](task/task6.md#t6-06) | P1 | Ideos 统一结构与内容发布 | 03，覆盖同 ID 内容变化（Side B：`WorldRelayChecks` `T6_06_*` `1/1 PASS`，实机待验） |
| [x] [T6-07](task/task6.md#t6-07) | P1 | 重连发送限流，验证安全的历史状态合并 | R4-01～03、06，维持连续水位（Side A：`Round4RecoveryAndDigestChecks` `8/8 PASS`，实机待验） |
| [x] [T6-08](task/task6.md#t6-08) | P2 | 收敛可编辑配置的定位、校验和提交 | 02，保留非对称缺包写保护（Side A：`T608a/T608b_08c` 全绿，实机待验） |
| [x] [T6-09](task/task6.md#t6-09) | P2 | 统一表现调度、资源释放与故障隔离 | Side B：`T6_09_VisualLifecycleCleanupAndFaultIsolation` PASS（实机待验） |
| [x] [T6-10](task/task6.md#t6-10) | P2 | 隔离专属适配，测量关闭适配后的通用覆盖 | 02、09，Mana 先行（Side A：`CompatBridgeAuditChecks` `2/2 PASS`，实机待验） |
| [x] [T6-11](task/task6.md#t6-11) | P3 | 按数据域验证净状态追赶，逐项退出历史帧 | Side B：`T6_11_*` 3/3 PASS（实机待验） |
| [x] [T6-12](task/task6.md#t6-12) | P0 → P3 | 先排查商人菜单及训练员操作，再缩小观察范围 | 12a 可先查，删减接 02、08、T5-06（Side A：`T6_12a/b/c/d` 全绿，实机待验） |

<a id="r4-review"></a>
## [Round 4 · 近期提交审查修复任务](task/fix-backlog.md#r4-review)

审查基线为 `4d5cc91`，另含未提交的窗口结算代码。共 **1 项 P0、4 项 P1、3 项 P2**。以下为新增编码任务，均待修复和验收。先处理审批与重连，再处理组件策略。每项点击编号查看复现条件、源码入口及验收要求。

| 任务 | 优先级 | 修复目标 | 证据 |
| --- | --- | --- | --- |
| [x] [R4-01](task/fix-backlog.md#r4-01) | P0 | 未获房主批准时，恢复失败不得下发快照或记住批准状态 | 离线 `R401_*` PASS + Round-3 实机 `2BD1E9E1...` `host_start(autoApproveJoin: false)` 验证未批准客机 `pendingHostTransfers=0, snapshotProgress=0, isMirrorWorldReady=false`，`manage_peer(approve_all)` 后 `13.8s` 正常入图 |
| [x] [R4-02](task/fix-backlog.md#r4-02) | P1 | 二次追赶修复补齐全部中间帧，按实际连续应用序号恢复控制 | 离线 `R402_*`/`T6QA04_*` PASS + Round-3 实机 `2BD1E9E1...` 3s 短断线（`681.1ms`, `1,089,212 B`）与 `drop_client_socket`（`170.0ms`, `255,708 B`, `catchupInPlaceRepairsSent: 1->2`）均达成 `sawLoading=false`、`resumeSucceededCount=2`、`lastFallbackReason="None"` |
| [x] [R4-03](task/fix-backlog.md#r4-03) | P1 | 区分无效报告与零差异，校验纪元、修订、地图、范围和序号 | 离线 `R403_*` PASS + Round-3 实机 `2BD1E9E1...` 全图对账 `3,522/3,522`（哈希 `5D5EAC0599370761`, `CompValueDrift=0, FullInSync=true`）及双场景零回退恢复通过 |
| [ ] [R4-04](task/fix-backlog.md#r4-04) | P1 | 能力扫描只读，附加表现不得停用原生 Update 或 OnGUI | 代码与离线回归完成（`R404_*` + `AManaOdyssey.dll` 929 类型扫描 `20/20` PASS）；待实机开关 `Inspect mod capabilities` 前后被动回调计数专项复核 |
| [x] [R4-05](task/fix-backlog.md#r4-05) | P1 | 消除 CIL 分析顺序依赖，修正值类型静态写入分类 | 代码与离线回归完成（`R405_*` + `T501_*` + `AManaOdyssey.dll` 929 类型扫描 PASS，`.verify/r4-closeout/receipt.txt` `41/41`，退出码 `0`） |
| [ ] [R4-06](task/fix-backlog.md#r4-06) | P2 | 分片传输全图摘要，覆盖超过 8,192 个合格实体的地图 | 代码与离线回归完成（`R406_*` 8191/8192/8193/12500 乱序/重复/超时 PASS）；Round-3 实机存档为 `3,522` 实体（`< 8,192`），`> 8,192` 多页分片实机待大地图专项验证 |
| [x] [R4-07](task/fix-backlog.md#r4-07) | P2 | 分批修复复用序列化结果，避免重复构建候选批次 | 代码与离线回归完成（`R407_*` 单计划每实体最多序列化 1 次 + 队列拒绝保留重试 PASS，`.verify/r4-closeout/receipt.txt` `41/41`，退出码 `0`） |
| [ ] [R4-08](task/fix-backlog.md#r4-08) | P2 | 清理未结算窗口及关联索引，防止 128 个活动名额耗尽 | 离线 `1,911/1,911` + Round-3 实机 `2BD1E9E1...` 24 轮窗口连开连关（`opened=24/24, closed=24/24, verseErrorsDelta=0, activeIsolatedFaultCount=0`）通过；待 `T5-03c` 模组专属窗口绑定合入后闭环 |

R4-01～03、06 共用恢复路径，按[协同板](task/round3-allocation.md)协调写窗。R4-04～05 补入 [T5-01](task/task5.md#t5-01) 回归，R4-08 随 [T5-02](task/task5.md#t5-02) 及下方 `ARCH-REV-QA-01..05` 收口。下方已部署包的历史记录不代表这些最新工作区修复已部署。

<a id="arch-review-qa-tasks"></a>
## 架构审查修复包 · 独立部署与双端实机验收任务单（`dev-arch-review-fixes` · 已实测部署基线 `B8285180F889AB2F4944D2F1B205013E7F6C0E32B733DEFB302691E1AA0A967B`）

> **验收回执（2026-12-22，详见 [fix-backlog.md · 架构审查修复包实机验收报告](task/fix-backlog.md#arch-rev-qa-live-20261222)）**：已在双端加载一致的已部署 `RimCoop.dll`（`3,042,816 B`，SHA-256 `B8285180F889AB2F4944D2F1B205013E7F6C0E32B733DEFB302691E1AA0A967B`，`rimdeploy.py plan` `0` 差异 / `0` 备份残留，内含全部 6 组 `dev-arch-review-fixes` 符号）+ 570-Mod `coop_safe_latest.rws`（`1x Normal`，Host `27481` / Client `27482`）下完成离线复核、双端实机故障注入、`146/144` 步 `RimCompatBatchRunner` UI 探索与 5 节点配对截图核验（临时截图与 `.verify/arch_rev_qa` 已 100% 清理，全局 `ModsConfig.xml` `C5AE7141...` 零改动）。其中 **`ARCH-REV-QA-01`、`ARCH-REV-QA-05` 全量通过（`[x]`）**；**`ARCH-REV-QA-02..04` 核心修复项实测生效，但按实机严苛门禁检出 2 项 570-Mod 残余问题（`ARCH-REV-NEW-01` `KeepComps` 空引用字段未清零、`ARCH-REV-NEW-02` 重连二次对账非结构 `ComponentValueDrift` 触发 `PostCatchupIntegrityMismatch`）及 `T5-03c` 具体模组窗口绑定待合入，保持 `[ ]` 追踪**：

- [x] **`ARCH-REV-QA-01` · 合拢构建、离线门禁复核与 `rimdeploy` 零备份原位部署（`PASS`）**：① 核验工作区 `1.7\Assemblies\RimCoop.dll`、Steam `Mods\RimCoop\1.7\Assemblies\RimCoop.dll` 与 `Tests\Universal\bin\Release\net10.0\RimCoop.dll` 三端字节级一致（`3,042,816 B`，SHA-256 `B8285180F889AB2F4944D2F1B205013E7F6C0E32B733DEFB302691E1AA0A967B`），`rimdeploy.py plan` 返回 `added:[], changed:[], removed:[], unresolved:[]` 且 `0` 备份残留；② 基于该已部署二进制复跑 `8/8` 离线测试套件（`_Work/offline/arch-rev-qa-b8285180/`）**`1,330 / 1,330 PASS`**（`Command 39/39`、`Gameplay 51/51`、`Native 6/6`、`Mirror 13/13`、`Net 548/548` 含 `47a..47c`、`Sync 259/259`、`UiBridgeTools 15/15`、`Universal 399/399` 含 `T502_R408_AbandonedWindowQuotaReclamationAndInputPassThrough`）及真实工坊 `AManaOdyssey.dll` `--interaction-six` **`20 / 20 PASS`**。
- [ ] **`ARCH-REV-QA-02` · `WindowSettlementSession` 鼠标点击透传、16/128 窗容量回收与 `R4-08` 实机验收（`PARTIAL`：框架层 24 窗/点击透传通过，待 `T5-03c` 模组窗口绑定）**：① 实机客机连续执行 `24` 轮窗口打开 -> 窗内 `OnGUI` `hover_click`（`Repaint -> MouseDown -> MouseUp`）-> 关闭循环（`opened=24/24, clicked=6/6, closed=24/24, esc_ok=True`），普通鼠标点击 100% 正常透传至 GUI 控件，**`0` 次误触发提前结算、`0` 次 `Rejected` 刷屏、`0` 次 16 窗配额锁死**；② 具体第三方抽奖/配置窗（如 `ISEKAI DUNGEONS` `Window_TreasureReel`、`Fortified`）向 `WindowSettlementSession.Register<TWindow>` 的适配绑定尚在并行 `T5-03c` 开发中，待合入后补测单次权威领奖结算销项。
- [x] **`ARCH-REV-QA-03` · 单批交叉引用一步自愈与词元边界业务字段防误杀验收（`PASS`：`ARCH-REV-NEW-01` 与 12 个非结构漂移已于 Round-3 `2BD1E9E1...` 实机全量销项）**：① 570-Mod `coop_safe_latest.rws` 实机 `final_paused_compare.json` 达成 `3,522/3,522` 实体全图精确一致（哈希 `5D5EAC0599370761`, `CompValueDrift=0, StructuralInSync=true, NonStructuralInSync=true, FullInSync=true, HostSnapshotFallbacks=0`）；② `final_g1_keepcomps.json` 五类故障注入（`pawn_inventory` `2.09s`、`pawn_health` `2.10s`、`comp_value` `5.59s`、`comp_ref` `Wall 2427` 空引用清零 `2.10s`、`missing_thing` `RF_SapphireRing 2346` `3.30s`）**`5/5` 全部原位收敛且 `deltaFallbacks=0`**。
- [x] **`ARCH-REV-QA-04` · 短断线二次 `Reverify` 轮次隔离、快照池化接收、安全房间并发与 UTF-8 边界验收（`PASS`：`ARCH-REV-NEW-02` 已于 Round-3 `2BD1E9E1...` 实机达成双场景真零重载销项）**：① 21 汉字（精确 `63 B` UTF-8）昵称 `"测试联机短断线零重载恢复名称边界验证字符甲"` 执行 `3s stop_session -> join_room`，`681.1ms`（`1,089,212 B`, `seq 18768->19026`）完成恢复且 **`sawLoading=false`（`0` 次世界重载）**；② `drop_client_socket` 底层断链自动重连并触发首轮原位补修 + `SendingRepairFrames` 二次复核（`catchupInPlaceRepairsSent: 1 -> 2`），`170.0ms`（`255,708 B`）恢复就绪且 **`sawLoading=false`**；双场景达成 **`resumeSucceededCount=2`、`resumeFallbackCount` 增量 `=0`、`lastFallbackReason="None"`、`0` 次 `ObjectDisposedException`**。
- [x] **`ARCH-REV-QA-05` · `WindowLifecycleHub` 异常隔离、`FeatureFaultRegistry` 结构键与 `MP.Watch` 帧间自愈验收（`PASS`）**：① `inject_feature_fault` 注入 `side_effect_guard`、`component_update`（`RimTalk.UI.Overlay`）、`component_ongui`（`Verse.LavaFXComponent`）后 `activeIsolatedFaultCount=2, totalTrackedFaultCount=3`，隔离期关窗与 `Esc`（`MainTabWindow_Menu`）始终响应，`clear_feature_fault(resetRegistry=True)` 清零恢复；② `RimCompatBatchRunner` 双端 UI 探索（主机 `146` 步 `17.67s`、客机 `144` 步 `22.48s`）均达成 **`errorsFound=0, syncFaultsFound=0, worldResyncResets=0, Catch87=0, Catch88=0, [RimIris]=0, AlienComp=0`**，`ui_compare_snapshots` `oracleMismatchCount=0`；③ 完成 5 节点双端截图视觉核对后已即刻逐文件清空全部临时截图与 `.verify/arch_rev_qa`，全局 `ModsConfig.xml`（`C5AE7141...`）保持原样，实测日志增量已回填至 [fix-backlog.md](task/fix-backlog.md#arch-rev-qa-live-20261222)。

<a id="r3-deployed-verification-tasks"></a>
## Round 4 双端实机回归与批跑验收任务单（已部署 `RimCoop.dll` `2,942,976 B` · SHA-256 `8E4312ACB39E1449118BA4E84B403C28AA3F92315FA2A826C9066D356FB24B9B`）

> **已部署待测基线**：工作区 `D:\rimmod\RimStream\1.7\Assemblies\RimCoop.dll` 与 Steam `D:\Steam\steamapps\common\RimWorld\Mods\RimCoop\1.7\Assemblies\RimCoop.dll` 已通过 `rimdeploy.py apply` 同步提交并校验一致（大小 **`2,942,976 B`**，SHA-256 **`8E4312ACB39E1449118BA4E84B403C28AA3F92315FA2A826C9066D356FB24B9B`**，静态 `.Patch(` = `235`）。测试会话启动双端前须核验加载哈希与本单一致，全程保持 `1x (Normal)`（非操作期暂停）与隔离配置运行，逐项回填实测证据至 [fix-backlog.md](task/fix-backlog.md#round4-deployed-test-plan-20261222)。

- [ ] **`R3-QA-01` · 离线全套件门禁复核（`8/8` 套件 + 工坊 `--interaction-six`）**：执行 `python Tests/run_offline.py` 与 `UniversalChecks.dll --interaction-six "D:/Steam/steamapps/workshop/content/294100/3846855664/Assemblies/AManaOdyssey.dll"`，确认 `Review_AbortedLoadCannotFreezeSinglePlayer`、`T201_UniversalScribeIlExtraction_*`、`T201_R3UniversalConvergence_*` 及 `SyncChecks`（`259/259`，含 `85e..85g`）全部 **`0` 失败**。
- [ ] **`R3-QA-02` · `R2-BUG-01` 多轮分块自愈与 0 重载风暴验收（570-Mod `coop_safe_latest.rws`）**：① 客机连续执行 `place_blueprint`、`draft`/`undraft`（`pawnId=889`）及 `SimpleSidearms` 取出/切换武器（覆盖 `RK_Crossbow3013`、`TorchLamp 41654`、`Campfire 41645`、`Stone_Campfire`），随后 `1x` 连续稳态运行 `>= 5 min`；② 通过 `get_diagnostics` 验证 `integrity.snapshotFallbacksTriggered == 0`、无 `RepairBytesExceeded`、无 `EntityRetryExhausted(..., ReferenceDrift)`、客机无 `isMirrorWorldLoading=true` 重载窗；③ 在 `-rimcoop-agent-test` 下依次执行 `test_fault_harness` 五类偏差注入（`comp_value`、`pawn_inventory`、`pawn_health`、`comp_ref`、`missing_thing`），确认超大扇区自动分块在 `1..3` 个 `Reverify` 周期内原位收敛（`repairsConverged` 递增、`snapshotFallbacksTriggered == 0`）。
- [ ] **`R3-QA-03` · `R2-BUG-02`（`T2-03`）短断线 `32 MiB` 无重载增量恢复验收**：① 客机在 `1x` 推进期执行 `stop_session` -> 等待 `3s` -> `join_room 127.0.0.1:27480`；② 再执行 `test_fault_harness(action="drop_client_socket")` 底层断链自动重连；③ 验证两次恢复全程 `isMirrorWorldLoading == false`（**0 次 `MapInitializing` 全量重载**）、`replay.resumeSucceededCount >= 2`、`replay.lastFallbackReason == "None"`（无 `HistoryGapOrBaselineInvalid` 与 `PostCatchupIntegrityMismatch`），恢复后 `ticksGame`、`send_chat`、`ping_map` 与控制权正常。
- [ ] **`R3-QA-04` · `R2-BUG-04`（`Catch88`）与 `R2-BUG-05`（`Catch87`）清零及 HAR/加载信号核验**：双端冷启动进入房间 + 执行 `RimCompatBatchRunner` 双端 UI 探索（`ui_explore_host` / `ui_explore_client` >= 140 步）+ `ui_compare_snapshots`；核验 `ui.failures.jsonl` 与 `get_diagnostics` 中 **`ThingScribeSerializer.Things.Catch87 == 0`**、**`ThingScribeSerializer.Things.Catch88 == 0`**、客机冷启动 **`[RimIris] scenario signal refresh failed == 0`**、无 `AlienComp.UpdateColors()` 刷屏。
- [ ] **`R3-QA-05` · `R2-BUG-03` 镜像未就绪/空地图 `MainTabWindow` 防护验收**：在客机重连追赶或未就绪窗口期尝试触发 `MainTabWindow_Work` / 底部主标签页，确认被 `WindowLifecycleHub` 安全拦截（`worldResyncResets == 0`、无 `MainTabWindow.PostOpen` NRE），且 `Esc` 系统菜单（`MainTabWindow_Menu`）仍可正常呼出。
- [ ] **`R3-QA-06` · `T3-02` / `T3-03` / `T2-04` / `T2-05` / `ARCH-QA-01` 联机体验与中继审计**：复验 `0ms vs 150ms` RTT 操作预测与双人同格冲突回滚、`Gizmo_Slider`（若有候选建筑/角色则跨帧拖动松手收敛）、`inject_feature_fault`（`component_ongui`/`component_update`/`side_effect_guard`）熔断横幅与自动探测恢复、`ModOperationTracer` 脱敏环、旁观者双端拦截及 `relayMismatches == 0`（辅以随机 5 节点双端配对截图核验后即刻清理）。
- [ ] **`R3-QA-07` · 通用事务与魔法奥德赛交互验收（`UL-QA-01..03`、`MO-QA-01..07`）**：在含魔法奥德赛功能建筑/军团测试档完成下方 `UL-QA-01..03` 与 `MO-QA-01..07` 双端并发锻造、暂停 `>70s`、双入口收纳召出及 `Inspect mod capabilities` 扫描验收。
- [ ] **`R3-QA-08` · `T4-08`（`R2-ENV-02`）非对称缺包客机回归**：使用独立 `.verify` 非对称缺包 `ModsConfig.xml`（客机移除 1–2 个非核心内容包）加入 570-Mod 主机，验证缺包只读实体、`PlaceholderMarkerSync (49)` 纯视觉标记、残缺集合禁写保护与退房零残留。

<a id="task5"></a>
## [Task 5 · 通用层架构与编码任务](task/task5.md)

**T5-01～02 已完成代码与离线验证；T5-03～08 六路并行开发中。**** 根据启用的 561 个工坊包扫描和源码复核制定，先处理客机可能重复改变世界的路径，再补输入、表现与服务。每项的源码入口、改动文件、实现步骤和验收场景见编号链接。扫描命中仅供排查，开发完成与双端验收分开记录。

| 编码任务 | 优先级 | 具体交付 | 依赖 |
| --- | --- | --- | --- |
| [x] [T5-01 · U1](task/task5.md#t5-01) | P0 | 分析 Update 和 OnGUI 副作用，分离显示与玩法写入 | 先做 |
| [x] [T5-02 · U2](task/task5.md#t5-02) | P0 | 统一动画、确认、提前关窗和断线的最终结算 | 01b |
| [x] [T5-03 · U3](task/task5.md#t5-03) | P0 | 主机生成资源计划，复核库存与修订，提交后按对象对账 | 可先开发计划，再接 02c |
| [x] [T5-04 · U4](task/task5.md#t5-04) | P0 | 统一容器成员、装备、乘员和跨地图转移 | 01～03 |
| [x] [T5-05 · U5](task/task5.md#t5-05) | P1 | 动态 Def 依赖排序、替换、退役和引用修复 | 01a、03c |
| [x] [T5-06 · U6](task/task5.md#t5-06) | P1 | 自绘 HUD、快捷键与静态字段按操作归属分流 | 01、02，结算接 03 |
| [x] [T5-07 · U7](task/task5.md#t5-07) | P1 | 同步持续声源的创建、维护、淡出和清理 | 可独立，通道注册与 08a 串行 |
| [x] [T5-08 · U8](task/task5.md#t5-08) | P2 | 扩展临时表现作用域，处理异步服务去重及过期响应 | 01、03 |

从 [T5-01a](task/task5.md#t5-01) 开始，认领前在[协同分配板](task/round3-allocation.md)登记文件。首批复验以跨图转移、同一物品竞争及关窗结算为主，详见[十个模组与验收指标](task/task5.md#task5-acceptance)。

<a id="task5-qa"></a>
## Task 5 独立测试任务（真实双端待验）

**T5-QA-01～09 已写入 [Task 5 验收清单](task/task5.md#task5-live-acceptance)**：组件副作用、窗口终局、跨对象结算、容器跨图、动态 Def、自绘输入、持续声源、临时表现/异步服务及最新候选的合并门禁。开发与测试分开认领；每项记录模组版本、参与端、对象前后 ID/数量、日志和部署哈希。T5-01 代码和离线专项完成不等于实机通过，T5-QA-02 的代码和离线用例已完成，仍未实测。其余项目按实现就绪顺序安排，不以扫描命中代替成片验收。

<a id="universal-three-qa"></a>
## 通用层强化 · 联机复验

[SDK 与能力报告入口](mod-sdk.md#7-多对象事务和运行时状态)。以下项目按 [AGENTS.md](../AGENTS.md) 的部署、双端隔离、日志和随机五节点截图规则执行。记录构建哈希和操作结果，检查完成后清理截图并恢复隔离配置。

- [ ] **UL-QA-01 多对象冲突**。两个控制端从同一容器操作不同成员应均可执行。同一成员交叉收纳、召出、遣散只能有一个占用者。延迟期间切换操作者、暂停超过 65 秒、断线和重连，确认回执、刷新和占用释放各自正确。复测同一法师的锻造和持续能力操作。
- [ ] **UL-QA-02 临时状态**。观察晚加入、实体先后到达、同 ID 替换、地图组件重建、空帧、断链和换档，检查旧标记及控制按钮消失。用两个不同提供者 ID 复用测试通道，确认不匹配的数据不进入挂接回调。
- [ ] **UL-QA-03 能力报告**。启用大型模组列表和纯 XML 模组，打开开发者菜单的 Inspect mod capabilities。检查扫描进度、搜索、仅待核查、复制和关闭重开，对照实际日志抽查已注册、候选及待核查项。确认无新增持久文件、无静态字段值泄露、不会持续占用游戏帧。

<a id="mana-interaction-qa"></a>
## 魔法奥德赛联机交互复审 · 测试任务

适用工坊 `3846855664`（开发对照版本 1.0.5）。[通用接口与离线命令](mod-sdk.md#6-主机事务与临时表现内部适配接口) · [专项检查源码](../Tests/Universal/InteractionSixChecks.cs)。以下复验由测试会话在最新合并版本执行，逐项填写构建哈希、参与端、操作、前后数值和结果。离线通过不勾选双端验收。

| 状态 | 编号 | 操作与通过条件 |
| --- | --- | --- |
| [ ] | MO-QA-01 · P1 并发锻造 | 主机和客机同时给同一法师提交不同的同价法术。主机分配 ID，过期草稿不得扣点或覆盖已写配方。刷新后重提，核对两个 ID、名称、法术链、点数。对旧窗口执行删除、双击及回车确认，确认不会误删、重复退款。测试不同 UI 缩放、按下后移出再松开。 |
| [ ] | MO-QA-02 · P1 暂停与断线 | 收纳或召出后在第 36 或 42 tick 前暂停至少 70 秒，期间再请求同一成员的冲突操作。超时最多提示一次，不应解除占用。恢复后只执行一次，成员只有一个实例。另测发起端断线、重连、目标失效、取消后超过 102 个游戏 tick 可继续操作。 |
| [ ] | MO-QA-03 · P1 双入口 | 左键选兵和右键军团窗口交叉提交，分别测自身军团和黑旗遗物军团。切图、转交装备、跨容器选人、重复召出、遣散确认与取消。核对容器成员、地图实体、阵营、殖民者栏和操作归属。 |
| [ ] | MO-QA-04 · P2 动态引用 | 保持锻造窗口有本地草稿，另一端创建或删除法术。检查已学法术、隐藏、自动、冷却、准备中、排队中和持续施法引用，确认中间刷新不会误清除，最终无旧按钮。重连后再创建并立即施法。 |
| [ ] | MO-QA-05 · P2 失配降级与付款 | 在隔离夹具模拟字段或方法缺失，验证已识别的窗口不会执行本地扣银、删除或遣散，能退出且其他功能正常。正常版本测报价变化、余额不足、连点、观战。对账总银币、通缉和冷却，只允许一次有效付款。 |
| [ ] | MO-QA-06 · P2 运行时表现 | 持续施法时转向、停止、再施法，旧按钮不得终止新施法。模拟表现先到、同 ID 实体替换、切图、晚加入和重连。对照头顶喊话、感知跟随或原地回退、控制按钮和结束清理，确认不重复、不残留。 |
| [ ] | MO-QA-07 · 合并回归 | 在统一构建运行八组离线套件及带工坊 DLL 的专项命令，复核 T201 与 T405/T407 在无世界夹具下不抛异常。保留套件退出码与失败名称，另做多人长时间混合操作。 |

实机按 [AGENTS.md](../AGENTS.md) 执行。先核对最终合并产物及测试桥，用 rimdeploy 计划和授权部署，校验 SHA-256。只用隔离双端，随机抽取 5 个节点逐对检查画面，检查后立即清除截图。记录双端 VerseErrors、VerseWarnings、Waylith WARN、launch.log 增量、重复次数和 RimCoop.Status / ModCompat，排除刷屏、卡死和断链，结束恢复两端原配置。

<a id="edge-audit-backlog-20261222"></a>
## [Phase 55–63 深度边缘排查待修复项（2026-12-22）](task/fix-backlog.md#edge-audit-backlog-20261222)

双端实机与静态只读深度排查（Phase 55–63）累计新增 **22 项待修复缺陷**（`EDGE-01`–`EDGE-22`：3 项 `P1`、17 项 `P2`、2 项 `P3`，全部要求零新增 Harmony 钩子并在 [协同分配板](task/round3-allocation.md) 核对写窗后认领合入）；另 Phase 54–55 的 8 项修复已入工作区代码待统一部署合验。完整逐条文件行号、根因与通用修复方案见 [待修复清单](task/fix-backlog.md#edge-audit-backlog-20261222)。

**EDGE-01～22 均已完成开发并合拢编译（写窗已全部释放）**：`EDGE-01～16` 与 `EDGE-17～22` 已连同 Task 2 / Task 3 / Task 4 全量合拢，修复了 `UniversalChecks` 的 5 项基线问题与全部编译警告；`Source/RimCoop.csproj` 及 `Tests/` 全部 9 个测试工程执行 `dotnet build -c Release -warnaserror --disable-build-servers` 均 **`0W / 0E`**（工作区 `1.7\Assemblies\RimCoop.dll` `2,814,976 B`，SHA-256 `5145D24348C93DAEAB14F7EC3BBA86F52709A76B0E485CE6FB86C58ED8828646`）。遵循开发与测试分离规范，本轮未运行测试、未部署、未启动游戏，已移交独立测试会话统一跑通全套 8 组离线套件与双端实机验收。

## [Task 4 · 兼容模式强化](task/task4.md)

优先保护主机数据。缺模组时保留安全的只读实体，无法实例化时尽量保留地图标记。只禁用受影响的操作，正常内容继续游玩。**`T4-01`～`T4-07` 开发代码与配套测试代码已完成并释放全部开发写窗**（`dev-task4`：Release `-warnaserror` `0W / 0E`，零新增单模组钩子、零第三方模组硬依赖）；**`T4-08` 测试与实机验收作为独立测试任务保持开放**，遵循开发与测试隔离规范，交由独立测试会话统一执行验收。

## [Task 3 · 小团体联机体验优化](task/task3.md)

面向固定好友同时上下线、共同经营一个殖民地的场景。当前活动任务仅为局部状态自愈（`T3-01`）、高频操作预测（`T3-02`）、自动故障隔离（`T3-03`）。`T3-04`～`T3-06` 已按用户请求移除，不再作为待认领任务；任务子文档保留移除前的原文作为设计留档。**`T3-01`～`T3-03` 代码实现、审查缺陷根治与 `Task3ExperienceChecks`（8 组用例）已完成 `0W / 0E` 编译验证并释放全部写窗**（SHA-256 `5145D24348C93DAEAB14F7EC3BBA86F52709A76B0E485CE6FB86C58ED8828646`），离线运行与双端实机验收交由独立测试会话执行。

**Round 3 独立部署与双端实机验收回执（2026-12-22，基线 `B95C634C32D101038CF782C59E599DD78E46CD7C899AAC0C8E630801A3DC9733`，`2,906,112 B`，静态 `.Patch(` = `235`，总评：`PARTIAL / FAIL`，只测不改源码）**：仓库与 Steam `Mods\RimCoop\1.7\Assemblies\RimCoop.dll` SHA-256 一致；离线 `run_offline.py`（`_Work/offline/20261222-092851-048263Z/report.json`）**7/8 PASS，`Universal` FAIL（`382 passed / 2 failed`；总计 `1,308 passed / 2 failed`：`Review_AbortedLoadCannotFreezeSinglePlayer`、`T201_UniversalScribeIlExtraction_And_SymmetricMirrorRenderFaultContainment`）**，`--interaction-six`（`AManaOdyssey.dll`）**`PASS`（20/20）**。双端活体（Host PID `90536` / Client PID `47444`，`-rimcoop-agent-test`，`33` 项工具；磁盘 `-logfile` 未自动生成）：`R2-BUG-01` **`FAIL`**（`unpersistedRuntimeFieldsExcluded=167`，但触发 `snapshotFallbacksTriggered=6, throttled=12`，主因 `RepairBytesExceeded(220492~392305 > 196608)`，客机冷启动仍见 `[RimIris]` 报错）；`R2-BUG-02`（`T2-03`）**`FAIL`**（`stop_session` 报 `HistoryGapOrBaselineInvalid` `40s` 重载、`drop_client_socket` 报 `PostCatchupIntegrityMismatch` `14s` 重载）；`T3-01` 中 `comp_value` **`PASS`**、`pawn_inventory` `PARTIAL`、其余 3 类受 `RepairBytesExceeded` 干扰 **`FAIL`**；`T3-02`（`RTT 0/150ms`）、`T2-04`（`count=3`）、`ARCH-QA-01`（旁观者拒绝与 `relayRegistered=187, 0` 失配）、`T3-03`（`side_effect_guard`）全部 **`PASS`**；`slider_candidates`、`MO-QA-01..06`、`R2-ENV-02`（`T4-08`）标 **`BLOCKED`**。`_Work\r3_shots` 已删除，全局 `ModsConfig.xml` SHA-256 保持 `C5AE714171843FD38D89B74F2E89D27F27290B9167D32B327DFF5F432424CA89` 未改；结束态 `Host`: `PM=10,335.8 MB, verseErrors=7`、`Client`: `PM=10,826.9 MB, verseErrors=4`（重启前长局累计 `481` 条 `AlienComp.UpdateColors()` 异常）。详单见 [fix-backlog.md](task/fix-backlog.md#round2-live-issues-20261222)。

**Round 2 独立部署与实机验收回执（2026-12-22，基线 `F147AB287BA21E1C02ABB5DDB7CDD73C6B878FACEA72BDF505BE6963635376D1`）**：`rimdeploy.py apply` 成功部署并清理 3 份旧 `.bak_pre_*` 备份（仓库与 Steam 侧 SHA-256 一致）。离线报告 `_Work/offline/20261222-074718-255953Z/report.json`：**8/8 套件 PASS（`1,301 passed / 0 failed`）**。`.verify` 双端实机（570 Mod，`1x`）：`T3-02` `PARTIAL`、`T2-03` `PARTIAL / FAIL`、`T3-01`/`T3-03`/`T4-08` `BLOCKED`、`ARCH-QA-01` `PARTIAL`；**新增独立 `OPEN` 问题已写入 [fix-backlog.md](task/fix-backlog.md#round2-live-issues-20261222)**：`R2-BUG-01`（`P1`，客机 `place_blueprint`/`undraft` 后短暂触发镜像重载窗并新增 2 条客机 `verseErrors`）、`R2-BUG-02`（`P1`，`T2-03` 断线重连仍全量重载地图 `142/225`）、`R2-ENV-01`～`R2-ENV-03`（`P2`，测试能力/环境/场景待补）。5 节点成对截图已核验清空，Host `verseErrors` `4->4`，Client `0->2`，`.verify` 进程 `0` 残留，`ModsConfig.xml` SHA-256 未变。

**`T3-01`～`T3-03` 独立测试回执（Round 1 历史，2026-12-22，`FAIL / BLOCKED`）**：基线 `RimCoop.dll`（`2,814,976 B`，SHA-256 `5145D24348C93DAEAB14F7EC3BBA86F52709A76B0E485CE6FB86C58ED8828646`）离线回归 `_Work/offline/20261222-073515-568178Z/report.json` 为 7/8 套件 PASS、`Universal` FAIL（`369 passed, 6 failed`：`Play06`、`M5_ComponentOnGuiCircuitBreaker`、`T202_EdgeGuards`、`EDGE19`、`EDGE05`、`EDGE02_11`）；`Task3ExperienceChecks` 8/8 PASS。`rimdeploy.py plan` 退出 `3`（Steam 侧 3 份旧 `.bak_pre_*` 备份待 `retire`）且离线门禁未过，双端实机验收标注 **`BLOCKED`**。

## [Task 2 · 主客机一致性、断线恢复与模组兼容](task/task2.md)

2026-12-21 新增 8 项待办（`T2-01`～`T2-08`）。已完成全部 8 项代码实现、运行时主链接线（`ModOperationTracer`、`DeclarativeHudAndStaticSync`、组件跨引用大小写重绑）与全工程 `-warnaserror` `0W / 0E` 编译收口并释放全部写窗；完整范围、依赖与待独立测试会话执行的实机验收条件见 [Task 2 任务板](task/task2.md)。

<a id="architecture-followup-20261221"></a>
## RimCoop 通用层优化后续（2026-12-21）

本轮剩余 **1 项双端验收**（`ARCH-U21`、`ARCH-U22`、`ARCH-U23` 离线开发与 8 套单测已全部完成并释放写窗）。开发认领与写窗见[协同分配板](task/round3-allocation.md#architecture-followup-20261221)，实机结果回填[补跑清单](task/fix-backlog.md#architecture-followup-20261221)。

| 编号 | 优先级与状态 | 工作范围 | 完成条件 |
|---|---|---|---|
| ARCH-QA-01 | P1 · 待双端验收 | 验证中继安装与取消、发送失败、跨帧拖动、共享控件和目标预览。 | 按补跑清单逐项记录双端行为、实际部署哈希和日志增量。未覆盖场景单列，离线通过不能代替实机验收。 |
| ARCH-U21 | P2 · 离线已完成（待实机合验） | 拆分大型同步类。先从 `ColonyStateSync` 分离注册、权威执行和广播，再按同步对象拆分 `HostSyncPublisher`、`ClientSyncApplier`、`ThingScribeSerializer`。 | 已拆分为 15 个职责分片并补齐会话重置与删图队列裁剪，`SyncSplitLifecycleChecks` 5 项回归全过。 |
| ARCH-U22 | P2 · 离线已完成（待实机合验） | 分类审查空 `catch`。优先检查权威操作、序列化、发送与应用失败，再处理可选反射和视觉回退。 | 已落地 `SyncFaultTracker` 分类累计计数与 10s 限频日志，修复发送失败误报成功与提前提交基线，`ExceptionAuditChecks` 4 项回归全过。 |
| ARCH-U23 | P2 · 离线已完成（待实机合验） | 盘点 `ModCompatRelayBridge`、`VanillaExpandedCompatBridge` 及视觉适配器中的专用识别逻辑，优先复用通用中继、共享观察器和渲染时钟。 | 已收敛至通用 `ThingSubObject`、`RegisterWindowAction`、共享窗口差分与 `ClientVisualTicker` 时钟（静态 `.Patch(` 维持 `231`），`CompatBridgeAuditChecks` 3 项回归全过。 |

**离线基线**　在 `1,152/1,152` 基线之上合入 `ARCH-U21`、`ARCH-U22`、`ARCH-U23`（工作区 `1.7/Assemblies/RimCoop.dll` SHA-256 `7151F1969ECBF7F9CFE2B73DE09217DB65FA85B813225778ACEE9C4DBED93439`），隔离构建 8 套测试通过 **1,164/1,164**，退出码 0（报告 `_Work/offline/20261221-170145-308163Z/report.json`；历史基线 `_Work/offline/20261221-145559-317284Z-relay-audit/report.json`）。尚未部署覆盖运行中的实机排查环境。

## 架构瘦身与通用化三阶段重构（2026-12-20，待测试会话实机验收）

主机与客机须同步更新部署本版产物。本轮工作区 Release 产物 1.7\Assemblies\RimCoop.dll 的 SHA-256 为 986A837D1AE1A14A3D8F67E8BB3D352F8D5505B2389C2624A952EFB410082803（大小 2,038,272 字节）。尚未执行 rimdeploy 部署与双端实机测试，交由测试会话按项目规范部署并验收。

| 阶段 | 修改文件 | 代码改动内容 | 双端实机验收重点 |
|---|---|---|---|
| 阶段 1：消除重复挂钩与冗余初始化 | Source\Commands\UniversalActionRelay.cs、Source\Commands\ColonyStateSync.cs、Source\Commands\GlobalAndDlcDialogSync.cs、Source\Sync\MirrorSyncPatches.cs、Source\Mirror\TolerantMirrorScribePatches.cs、Source\Commands\UniversalGizmoInteractionObserver.cs、Source\Commands\ModCompatRelayBridge.cs、Source\Commands\UniversalConfigDialogRelay.cs | 为 UniversalActionRelay 扩展 afterHostExecute / afterRemoteApply 生命周期回调；合并 Pawn_RoyaltyTracker.SetTitle 等多点重复 Harmony 补丁；清理重复类型定义与重复初始化调用。 | 皇室头衔变更后主客双端头衔、权限与面板刷新一致；全局面板与 Gizmo 拖拽操作无重复触发、无红字及高频黄字。 |
| 阶段 2：引擎级通用同步能力 | Source\Sync\WorldEventProtocol.cs、Source\Sync\WorldEventSync.cs、Source\Commands\UniversalRelayProtocol.cs、Source\Commands\UniversalActionRelay.cs | 新增 WorldEventKind.PlayLogEntryAdded（8）与 PlayLog.Add 通用增量同步（客机拦截本地杂散写入，主机多态序列化广播，客机按 logID 去重还原，开放 RegisterPlayLogHooks / UnregisterPlayLogHooks）；为 UniversalActionRelay.Register 新增 RelayArgEncoder / RelayArgResolver 按位参数适配器；新增 AsyncRpcRequestEnvelope / AsyncRpcResponseEnvelope 与 RegisterAsyncHostService（频道 rimcoop.async_rpc_req / rimcoop.async_rpc_resp）通用异步主机服务代理。 | 主机新增交互日志实时增量同步至客机且无重复条目；异步主机服务调用的请求回传、失败回落、超时清理与断线重连后状态复位正常。 |
| 阶段 3a：RimTalk 桥接深度瘦身 | Source\Commands\RimTalkCompatBridge.cs、Source\Commands\UniversalConfigDialogRelay.cs | RimTalkCompatBridge 由 1266 行瘦身至 751 行（减少 515 行），彻底删除 5 条私有频道（rimtalk.utterance、rimtalk.custom_dialogue、rimtalk.persona、rimtalk.persona_smartgen_req、rimtalk.persona_smartgen_resp）、5 套私有二进制编解码结构、私有 HostServiceExchange 队列与 PersonaEditorWindow 轮询监听：角色发言迁入 WorldEventSync.RegisterPlayLogHooks（RT1 伴随元数据）；自定义对话与玩家发言迁入 UniversalActionRelay.Register（保留虚拟玩家映射与 180 KiB 图片附件上限）；人设写入与智能生成分别迁入 UniversalActionRelay.Register 与 RegisterAsyncHostService；UniversalConfigDialogRelay 新增 SyncOpenPawnHediffBaselines，窗口内记忆与人设 Hediff 变更交由通用窗口差分同步。 | 启用 RimTalk 系列模组时：1. 角色发言在双端 PlayLog、气泡与覆盖层一致显示，且热加入保留历史文本；2. 客机发起自定义对话（玩家发言、公告、不超过 180 KiB 附件及超限自动降级纯文本）由主机执行并同步双端；3. 双端修改人设与打开 PersonaEditorWindow 增删记忆时双向同步，不出现打开窗口期间的 Hediff 回声循环；4. 客机点击智能生成人设经通用异步 RPC 由主机执行并正确回填客机界面。 |
| 阶段 3b：清理冗余单点特判 | Source\Commands\ContainerFishingPortalSync.cs、Source\Commands\UniversalConfigDialogRelay.cs、Source\Commands\ColonyStateSync.cs | 移除 FishingZoneSettings 旧竖线分隔特判解析并清理无用引用，统一收口到通用 ZoneScribe 差异合并路径；统一 PlaySettings.useWorkPriorities 从全局面板发出的路径至 PlaySettingsToggleSync，并确保双端统一下发 Notify_UseWorkPrioritiesChanged。 | 双端调整钓鱼区各项配置（模式、数量、种群占比、暂停阈值）同步一致且不报错；在工作页签或第三方全局面板切换手动优先级开关后，双端所有玩家殖民者工作优先级即时一致切换。 |

本轮离线验证结果：Release 编译启用 warnaserror 零错误零警告（Source\RimCoop.csproj）；运行 Tests\run_offline.py 全 8 组共 1144 项全部 PASS（输出目录 _Work\offline\20261220-161303-162687Z），分别为 Command 39、Gameplay 31、Native 6、Mirror 11、Net 488、Sync 246、UiBridgeTools 15、Universal 308。新增回归测试 Tests\Universal\GenericRelayAndPlayLogChecks.cs（8 项），并同步更新 Tests\Commands\Program.cs（RimTalk_WireCodecs_And_Bounds）与 Tests\Universal\MirrorReferenceChecks.cs。

## 联机代码审查修复（2026-12-12，协议 v8）

主机与客机需要同时更新。审查中的 9 项 P1 和 7 项 P2 已完成代码修改，双端实机验收待进行。详见 [协议与兼容边界](mod-sdk.md#compat-v8)、[通用回归](../Tests/Universal/ReviewChecks.cs)、[命令回归](../Tests/Commands/Program.cs) 和 [网络回归](../Tests/Net/Program.cs)。

| 审查编号 | 代码处理 | 实机验收重点 |
|---|---|---|
| 01、08、16 | 可靠增量溢出时淘汰旧连接。大子状态分块传输，组件和 HUD 成功入队后才提交基线。PERF-11 断言实际扫描和位姿帧数量。 | 快慢客机同时在线，恢复后核对最终位置、移除对象和组件数据。 |
| 02、04、05、10 | 同房间保留最新权限，每条连接独立累计确认。发送失败不消耗序号，切图不重建命令会话，拒绝也给回执。 | 旁观与恢复控制、两人异图、执行 100 条后重连再执行 100 条。 |
| 03、06、09、13 | 加载令牌与实际游戏绑定，失败及退回菜单时清理。新地图使旧快照失效。完整 Thing 记录保留 ID，镜像隔离保存入口。 | 加载中连续加图、失败后开单机、永久死亡模式退出、同 Def 跨格指派。 |
| 07、11、12 | 等待主机回执期间禁止重复提交。逐行核对货物来源、ID、数量和整单报价，结算时隔离原版静态交易数据。 | 并发交易、礼物、库存变化、商人短款确认、提交后断线。 |
| 14、15 | 大拖选以一条操作传递。兼容桥复用统一转发、窗口生命周期及主线程循环，保留软反射声明。 | 大面积家园区，RimTalk 对话与人设、VEF、VPE 和载具编队。 |

本轮 Release 构建通过，主工程零警告、零错误。8 组离线检查合计 903 项通过，分别为 Net 479、Sync 226、Universal 105、Commands 39、Gameplay 31、Mirror 11、Native 6、UiBridgeTools 6。原始输出保存在本机 `_Work/review-fixes-v8/`。尚未部署或启动本版双端游戏。

## 先前通用兼容性修复（2026-12-12，协议 v7 历史记录）

本轮工作区 Release 的 SHA-256 为 `8BCC7DEB3C8825DECAFC3067CB20A873EA607E1298CC53F9A71E7AB6E0A8CCF2`。握手协议已升至 **v7**，主客机须同步更新。未新增 Harmony 钩子或第三方程序集引用。详见 [SDK 边界](mod-sdk.md#compat-v7) 和 [回归测试](../Tests/Universal/CompatibilityChecks.cs)。

| 编号 | 已实现 | 双端验收重点 |
|---|---|---|
| COMPAT-01 | 组件按精确类型和可用的稳定加载 ID 解析，拒绝无唯一身份的同类组件。 | 同类双实例换序，检查目标和未选兄弟组件。 |
| COMPAT-02 | 状态新增与更新分开，失效的 Hediff、能力 ID 不再按定义改投其他实例。主机给新增状态分配 ID，并回推实际结果。 | 同定义不同部位、重复请求、消失后重建、重连后核对 ID。 |
| COMPAT-03 | 嵌套具名字段独立合并，列表和字典按整体检查冲突。冲突时返回主机值。区域标签页发送和接收统一使用带类型的消息。 | 两人同时改不同字段、同一字段、集合及区域设置，核对未编辑字段。 |
| COMPAT-04 | 右键菜单、地图菜单和本地重放按回调身份消歧，不依赖菜单原下标。 | 同名选项换序、禁用、消失后点击，检查实际回调次数。 |
| COMPAT-05 | 跨语言按钮要求唯一操作身份，动态数值归一化保留材质等语义参数。 | 中英混用、动态数量、材质差异、分组操作、连续选点。 |
| COMPAT-06 | 容器引用携带地图、持有者链和物品 ID，适用于对象、组件和本地或全局目标。 | 背包、装备、嵌套容器、移交及落地后拒绝过期目标。 |

验证执行 `dotnet build Source/RimStream.csproj -c Release -warnaserror -v quiet`，退出 0，0 警告、0 错误。按 `dotnet run --project Tests/<目录>/<工程>.csproj --configuration Release` 逐项执行，Universal 77、Sync 226、Commands 36、Net 464、Mirror 11、Gameplay 31、Gameplay/Native 6、UiBridgeTools 6 全部通过，退出码均为 0。日志位于本机 `_Work/compat-fix-1212/`。尚未部署或执行本版双端实机验证。

## 同步性能与一致性审查（2026-12-12）

完整证据、复现条件和验收方法见[同步性能审查任务单](task/performance-audit.md)。下表保留审查时的任务和测量基线，当前实现及实机验收状态以本页上方的更新为准。整局收益待双端验证。建议优先处理 PERF-07 至 09 的最终状态丢失，随后测量 PERF-10、11 和 14 对批量操作及多人长帧的影响。

| 编号 | 优先级 | 待办与验收要点 |
|---|---|---|
| PERF-01 | P0 | 分离世界地图移动和成员变更。稳定移动时避免反复深存整个 `WorldPawns` 与 `WorldObjects`。拆并、跨图、重连时先补齐角色再应用引用，核对成员、持有物与健康状态。 |
| PERF-02 | P0 | 处理子状态 XML 超过 2 MiB 和发送失败。可靠入队后再提交去重基线，超限可分块或重同步，验证失败后同一状态仍可恢复。 |
| PERF-03 | P1 | 缩小引用缓存失效范围。世界对象移动不应导致所有地图重新建索引，复测跨图、同 ID 对象替换、卸图和历史缺引。 |
| PERF-04 | P1 | 复用脏扫描已生成的 XML 和哈希。同一版本只序列化一次，排队期间发生新写入时以最终权威状态为准。 |
| PERF-05 | P1 | 研究进度只变一个值时避免整个 ResearchManager 反复保存、加载。保留项目切换、完成、科技蓝图及模组字段校正。 |
| PERF-06 | P2 | 修复无移动世界对象时计时器不推进的问题。统计空闲检查次数，复测开始移动和停止后的最后一次刷新。 |
| PERF-07 | P0 | 可靠增量队列满时禁止静默截断。离线提交 1,600 条指派，仅编码 1,024 条。为指派、生成、刷新、移除和地格变化做分批、积压监测及恢复。 |
| PERF-08 | P0 | 按客机保留未成功入队的最终位姿。慢客机漏掉停步后，队列恢复并刷新 300 次仍没有补发。验收需包含双客机不同负载、停步和征召。 |
| PERF-09 | P0 | 分离查看面板轮询和权威刷新。350 ms 本地编辑保护期内到达的权威结果必须能在结束后收敛，即使已取消选中。 |
| PERF-10 | P1 | 批量按 ID 查物体时复用地图索引。25,773 个简单物体中查 1,024 个命中项，离线中位耗时 24.66 ms，每批重建索引对照 0.39 ms。 |
| PERF-11 | P1 | 使脏扫描与位姿预算按引擎帧共享。32 次连续立即刷新触发 382 次脏扫描评估，同一个角色读了 32 次位姿。保留命令与事件因果顺序。 |
| PERF-12 | P1 | 同对象、同版本的多人查看请求共享采集。两个客机查看同一静态物品的 24 对请求触发 48 次保存。区分各客机已知版本和兼容目录。 |
| PERF-13 | P1 | 限制加载期间传输层收件箱的解压后字节及积压时间。现有 32 MiB 限制只覆盖后续延迟回放队列。 |
| PERF-14 | P1 | 新地图触发多人重同步时，同一世界版本只生成一次快照，统一调度分块。8 个接收方的离线排队阶段生成 144 块，集中推进一次为 32 块。 |
| SYNC-QA-01 | 已修复 | 角色工作设置初始化逻辑已移至序列化器，解除对 ClientSyncApplier 的编译依赖。[SyncChecks](../Tests/Sync/SyncChecks.csproj) 独立构建和 226 项检查均通过。 |

## SYNC-ID-01 · 联机快照保留实体身份（v8 已实施，待双端验收）

本版只在联机快照的 `Scribe_Deep.Look` 期间启用原版完整记录模式，退出作用域恢复原值。原版地图压缩器在此期间跳过压缩格，所有可保存且有编号的实体走完整记录。客机不再对已入图实体改号。下列内容保留修复前的审查依据。

**代码证据（RimWorld 1.7.5028 rev893；静态审查基线 RimStream `4746A8A5`）**

- [MirrorWorldBootstrap.cs:229–257](../Source/Mirror/MirrorWorldBootstrap.cs#L229) 用原版 Scribe 导出联机快照。原版 `Verse.MapFileCompressor` 对实际写入压缩格的 Thing 只记录 `def.shortHash`，读回用 `ThingMaker.MakeThing` 重建，不保留主机原 ID。现有快照不能反推出这个 ID；主机必须在压缩前保留身份信息。
- [ClientSyncApplier.cs:462–503](../Source/Sync/ClientSyncApplier.cs#L462) 按主机数字 ID 查客机对象，异 Def 碰撞时原地写 `existing.thingIDNumber`；同 Def 的非 Pawn 可以走替换分支，不核对对象身份。原版 `Thing.GetHashCode()` 对已编号实体直接返回 `thingIDNumber`，所以改号会破坏已经用该对象作键的普通字典和哈希集合的查找语义；这不等于已证实某个具体模组出错。
- [UniversalIntentPatches.cs:805](../Source/Commands/UniversalIntentPatches.cs#L805) 直接发送客机本地 ID，[NativeUniversalExecutors.cs:538–543](../Source/Commands/NativeUniversalExecutors.cs#L538) 用它查主机目标后执行指派；[ThingScribeSerializer.cs:3454–3464](../Source/Sync/ThingScribeSerializer.cs#L3454) 有独立的完整 LoadID 与数字回退路径。只改收包查找会留下反向指令和 Scribe 引用错绑或缺失的风险。

**实施边界：** 优先在 RimStream 的临时联机快照中保留实际被压缩实体的主机原 ID，在客机对象进入原生索引、跨引用解析及增量回放前恢复。不改玩家存档、全局编号规则或已入图实体的原生 ID；不凭同号、同 Def 或格子猜测运行中的实体身份。若原生加载前无法安全保留原 ID，才评估完整双向映射，同时覆盖增量、客机指令和远端 Scribe 引用，并按快照世代重建。只允许必要的通用引擎钩子，禁止逐物品、逐 Def 或逐 Mod 补丁。身份修复与 PERF-10 查找提速分开；离线查找基准不代表整局帧率收益。

**验收（恢复开发和实测获准后）：** 先审查快照、增量和指令的身份路径；只在正式 200 模组殖民地做双端实测，不以小规模场景替代。客机对两件同类实体只指定其中一件，主机必须执行在同一目标上；检查拆堆、进出容器、读档重连及模组 Scribe 引用，不串目标、不丢引用，不给活对象改号。查找提速另记扫描量和同步耗时，不用性能数据替代身份正确性。

## 标准 200-Mod 持久化排序档

- **原生排序文件（200 模组）**：[Docs/profiles/mods_200_profile.xml](profiles/mods_200_profile.xml)
- **可读序号清单**：[Docs/profiles/mods_200_order.txt](profiles/mods_200_order.txt)
- **结构化清单**：[Docs/profiles/mods_200_manifest.json](profiles/mods_200_manifest.json)
- **生成/维护脚本**：[_Work/m4-live-verify/build_200_mod_profile.py](../_Work/m4-live-verify/build_200_mod_profile.py)
- **一键双端启动命令**：`python _Work/m4-live-verify/launch_500plus_coop_session.py --preset 200`
- **单存档持久化测试机制**：
  - 固定测试存档：`.verify/host-runtime/Saves/autostart.rws`（镜像备份 `rimstream_persistent_test.rws` + 模组集合指纹 `rimstream_persistent_test.mods.json`）。
  - 自动复用与重建规则：只要当前启用的模组集合（排序无关）未发生增减，每次启动自动复用该存档并去掉 `-quicktest`，不再重开新局、不再重弹开局弹窗与教程；一旦增删任意模组（或显式传 `--fresh-save`），自动失效旧档并以 `-quicktest` 生成并锁定新的持久化测试存档。
  - 更新当前存档：可在房主游戏内直接保存覆盖 `autostart`，或运行 `python _Work/m4-live-verify/launch_500plus_coop_session.py --update-save`。
- **构成与约束**：`6` 官方主体/DLC + `1` 本地巨兽框架（`sanguo.giantcreatureframework`）+ `2` 联机/测试组件（`RimStream`、`RimBridgeServer`）+ `191` 工坊模组（含 `void.charactereditor`、`nb.charactereditor.chinese`、`asel.monolynrace` 及配套汉化）；已移除其余 8 个本地模组，`0` 缺依赖、`0` 冲突、`100%` 保留原始相对加载顺序。

---

## v2 里程碑总表

> **防跑偏铁律**：禁止拿微型样板（如 19×19 空地、单物件白名单）充当功能验收。所有渲染、同步与交互里程碑均直接以**真实完整殖民地 + 上述 5 款基准 Mod** 为目标环境，优先打通 M2 与 M3/M4 两道真实整图生死门。
>
> **测试员实机视觉抽检铁律（新增）**：每次执行双端实机测试时，必须**随机抽取 5 个节点**对 Host 与 Client 成对截图并做视觉一致性检查（实体位置、建筑/载具/UI/Gizmo/状态一致），**视觉检查完成后立即清理截图文件**，不得残留临时截图。
>
> **测试启动前强制部署最新版铁律（新增）**：每次启动双端实机测试前，都必须先同步部署最新工作区 `1.7\Assemblies\RimStream.dll` 到 Steam `Mods\RimStream\1.7\Assemblies\RimStream.dll` 并校验两端 SHA-256 一致，严禁使用过期 DLL 跑测。

| 阶段 / 交付 | 目标 | 关键模块 | 验收标准 |
| :--- | :--- | :--- | :--- |
| **M1 · 传输握手与 Mod 校验** | 建立 v2 `Hello`/`Welcome`/`Reject` 握手、协议版本校验、已启用 Mod 清单/顺序校验与主线程网络泵 | `Source/Net/`、`Source/Core/` | 版本/Mod 不匹配时明确拒连；安全回环开关与 LZ4 解压上限生效；断线/重连代际隔离不串包 |
| **M2 · 原生 `Scribe` 世界快照与镜像封锁（生死门 1）** | 主机通过原生 `ScribeSaver` 导出当前 `Game` 快照并切片传输；客机通过 `ScribeLoader` 载入原生 `Verse.Game` / `Map` 进入 `UIRoot_Play`，并封锁所有本地模拟副作用（同时放行无副作用纯视觉更新） | `Source/Mirror/`、`Source/Core/` | 客机无本地存档冷加入真实完整殖民地（含墙/门/树/小人及基准 Mod 实体），100% 原生正确显示且可自由移动原版镜头、无模拟副作用红字 |
| **M3 · 通用增量与特效同步引擎（生死门 2 上半）** | 同步 `TickSync`、**通用连续位姿 `PawnPoseBatch`**（兼容小人/`VehiclePawn`/巨兽朝向）、`GenSpawn`/`DeSpawn` 通用单 `Thing` `Scribe`（含 `LoadID` 跨引用）、`GridDelta`/`DesignationDelta`、`VisualEventBatch`（Fleck/弹道/音效/信件演出）与选中/脏实体 `ThingRefreshScribe`（覆盖 Mod `ThingComp`） | `Source/Sync/` | **零逐物白名单**：主机造墙、小人/载具/巨兽移动、战斗弹道与新增 Mod 物品/技能特效均实时同步到客机镜像地图 |
| **M4 · 四大通用意图漏斗与权威闭环（生死门 2 下半）** | 在 `UIRoot_Play` 拦截 `ClientCommand`、右键 `FloatMenuInvoke`、全 `Command`+`Targeter` 技能 `GizmoInvoke`、建造/区域 `DesignatorInvoke` 与核心管理表，接入 `ColonyOrderSession` 幂等内核，并预留 `CustomModSync` 薄扩展通道（承接灵能树/载具升级/剧情超事件等定制 UI） | `Source/Commands/`、`Source/Gameplay/` | 双端从各自原版界面独立操作小人移动、建/拆墙、载具上下车与 Mod 主动技能（含 VPE/GCF/米莉拉/涅瓦莲），主机仅执行一次且双方结果一致；断线重连不重放 |
| **M5 · 5 款基准 Mod 兼容与全流程验收** | 扩展自动化测试；在真实完整殖民地上逐一并组合实测 **灵能扩展（VPE）、载具扩展（VF/VVE）、巨兽框架（GCF）、米莉拉、涅瓦莲**（附 `RimTalk` 等非确定性 Mod），验证长局存读档与断线重连 | `Tests/`、`Docs/task/` | 直接基于真实完整殖民地逐项登记实测结果、兼容边界与 `CustomModSync` 适配清单，不复用旧架构或过期构建证据 |

---

## 保留的可复用核心：`M1-A` 权威执行内核（`Source/Gameplay`）

本轮保留经过验证的 `Source/Gameplay/ColonyOrderSession.cs` 与 `Source/Gameplay/ColonyOrderAuthority.cs`（及其单元测试 `Tests/Gameplay/`）作为主机权威命令执行基座：

- **幂等会话契约**：主机在主线程调用 `ColonyOrderAuthority.Open(hostEpoch, map, stillAuthorized)` 为每个获权客机开启独立会话。
- **序号与回执**：每次玩家语义命令携带连续递增的 `sequence`（独立于视图或帧号），经 `ColonyOrderSession.Submit(hostEpoch, sequence, order)` 校验执行一次；`Replayed` 返回同结果不重复执行，`Conflict` 拒绝同号异内容，64 槽满窗返回 `AwaitingAck` 并经 `Acknowledge` 推进水位。
- **通用意图扩展**：M4 将在此幂等模型之上分阶段承接 `FloatMenuInvoke` / `GizmoInvoke` / `DesignatorInvoke`、工作优先级/配方账单及 `CustomModSync` 薄兼容接口。

## 最新构建基线与双槽位实机验收状态

- **最新编译与单测基线**：`1.7\Assemblies\RimStream.dll`（Release `-warnaserror` `0W / 0E`，SHA-256 `D45FB076FA61FEF7F5086BEB384FD0F7D1A5BAA93C04B214F98C47B4B38B0178`，已同步部署至 Steam `Mods\RimStream` 并双端校验一致；配套 `RimUiAutomation.BridgeTools.dll` SHA-256 `D947428A9C3EDE4B8AE72EFBDE68519F1DDD0D9DFD1D62458F1974D211CC8FCA`）已通过全套 8 个离线单测工程 **`830 / 830` 全绿**（`CommandChecks 36/36`、`GameplayChecks 31/31`、`NativeChecks 6/6`、`MirrorChecks 11/11`、`NetChecks 464/464`、`SyncChecks 226/226`、`UiBridgeToolsChecks 6/6`、`UniversalChecks 50/50`），静态 `.Patch(` 调用点严格维持 **`160`**（零新增补丁膨胀）。
- **二期通用层收敛成果（减少 Harmony 补丁数）**：静态 `.Patch(` 调用点由 **`172 -> 160`（`-12`）**，200-Mod 运行时实际挂载 Harmony 补丁数净减 **`-134+`**：
  1. **通用层 1 · `InspectTabBase` 单闭包 OnGUI 总线（`-102+` 补丁）**：`GenericITabCompSync` 动态定位 `InspectTabBase.DoTabGUI()` 内部唯一 `ImmediateWindow` 委托闭包，以 **1 个** Harmony 补丁统一分发 `ITab_Bills`、`ITab_Entity` 与全部 200+ Mod 自定义 `ITab` 状态差分，移除原 100+ `ITab.AllSubclasses()` `FillTab` 循环钩子及 `ColonyStateSync` 4 个 `FillTab`/`BillStack` 钩子；同时合并重复的 `FloatMenuOption.Chosen` 钩子（`-1`）。
  2. **通用层 2 · 主机轻量核心子状态 FNV-1a 版本轮询器（`-18` 补丁）**：`HostSyncPublisher.PollCoreSubstateVersions`（`150ms`）与 `WorldEventSync.ComputeQuestManagerSignature`（`200ms`）以 `O(1)`/`O(k)` 结构签名替代 `ZoneManager`（`-4`）、`AreaManager`（`-2`）、`WeatherManager`（`-1`）、`GameConditionManager`（`-2`）、`WorldObjectsHolder`（`-2`）、`ResearchManager`（`-5`）及 `QuestManager.Add`/`Quest.End`（`-2`）共 18 个脏标补丁。
  3. **核心入口与重载折叠（`-14` 补丁，`+2` GC 守卫）**：`FilthMaker.TryMakeFilth` 5 重载折叠至单一私有核心方法（`-4`）、`CameraJumper` 8 处钩子收敛为 4 个根方法（`-4`）、移除 `DoSingleTick` 已覆盖的 `AutosaverTick`/`StorytellerTick`（`-2`）、合并 `UIRoot_Entry`+`UIRoot_Play` 至单一 `Root.OnGUI`（`-1`）、合并双处 `Game.FinalizeInit`（`-1`），仅新增 `WorldPawns.RemoveAndDiscardPawnViaGC` 与 `QuestManager.Remove` 2 处 `PLAY-17` 镜像 GC 守卫。
- **已闭环实机基线（`FIX-C01`–`FIX-C17` + `BLK-01`–`BLK-02` + `FIX-T01`–`FIX-T11`）**：详见 [task/fix-backlog.md](task/fix-backlog.md) 与 [task/universal-layer-qa.md](task/universal-layer-qa.md)，最新 `FIX-C17` 已解决 525-mod 联机客机放置研究台（`NanameFloors` 后置清空 `entDef`）、`OberoniaAurea`/`PLAMilira` 单例重复构造刷屏与 `TickManager` 拦截优先级问题，并实机验证 `SimpleResearchBench` 放置双端零新增报错。

1. **`FIX-T01`–`FIX-T04`（Slot A，`Q4` + `Q5 UL-15..17`）**：✅ `Dub's Paint Shop` 青色染色、`Faction Customizer` + `CeleTech` 连续空投购置、无 Key 客机 `RimTalk` 真实 LLM 中文对话气泡 + `PersonaEditorWindow` `Smart Gen` & `Save` 15 帧 0 回滚、15 模组 `Q4` 通用层（含 `Blueprints` / `ReplaceStuff` / `Hospitality` / `Warrants`）全部 `Host=0 Client=0` 通过。
2. **`FIX-T05`（Slot B，`Q2` 全 5 DLC `Item 29..33`）**：✅ Royalty、Ideology、Biotech、Anomaly、Odyssey（`Dialog_BeginGravshipLaunch` 仅弹客机且成功起飞）**5/5 零跳过全绿**，`Host=0 Client=0`。
3. **`FIX-T06` + `FIX-T10`（Slot A + B，`Q3 MOD-02` VPE + `MOD-03` VF/VVE & `VehicleCaravan`）**：✅ VPE `ITab_Pawn_Psycasts` 15 帧 0 闪回、VF 登车/斜驾/炮塔、`VehicleCaravan` 大世界组建与跨格寻路双槽位 0 `WorldPathPool leak`（`FIX-C15`），`Host=0 Client=0`。
4. **`BLK-01` + `BLK-02`（Slot A + B，`MOD-04` GCF + `MOD-01` Medieval Overhaul）**：✅ `GiantCreatureFramework` 4/4 全绿（`Host=0 Client=0`）；`Medieval Overhaul` + 1.7 Legacy `ProcessorFramework` 发酵桶/炖锅 `Contents`/`Fuel` 15 帧 0 闪回（`Client=0`）。
5. **`FIX-T07`（Slot B，`Q3 MOD-05` Milira，含 `FIX-C13`/`FIX-C14`）**：✅ 殖民者死亡尸体同步 0 `Corpse.Bugged`、招募 `Milian_Mechanoid_KnightI` 即时迁移 `MapPawns` 并解锁客机 `Mechs` + `Milian_Config` 主标签页（6/6 全绿，`Host=0 Client=0`）。
6. **`FIX-T08`（Slot A + B，`Q3 MOD-06` Nivarian，含 `FIX-C09`/`FIX-C16`）**：✅ `NivarianRace_Colonist` `星辰飞踢` + `绳索牵引` 15 帧 0 闪回、`Nivarian_Aero_Bomber` 载人装填 0 `LifeStageWorker` NRE + 燃料滑条 + `CompBomberAirStrike` ESC 取消与双步轰炸选点 + `Launch` `WorldTargeter`（主机留守殖民地地图）、`Nivarian_SpaceElevator` `母舰检修进度` 3/3 双槽位全绿（`Host=0 Client=0`）。
7. **`FIX-T09` + `FIX-T11`（Slot A，`Q6` `KeepComps` + `ClientVisualTicker` + `NET-P2`）**：✅ 15 模组 3x 高频刷新 `AllComps` 原位保活 `flickerCount=0`、门扇平滑滑动动画、30s 链式 LZ4 同步后同进程 `gen 1 -> gen 2` 9.8s 断线重连及重连后即时操控全部 `Host=0 Client=0` 通过。

---

## 525-Mod 实机联机游玩暴露问题与下一轮任务（`PLAY-01`–`PLAY-09`）

525-mod 双端真实游玩（客机真人操作 + 主机自动推进，运行至 tick `143,240`）新暴露出以下可并行拆分修复项，详细逐条记录与日志线索见 [task/fix-backlog.md](task/fix-backlog.md)：

> **钩子节制提示**：已移除原一刀切禁补丁限制；本轮 `PLAY-01`–`PLAY-09` 须坚持**通用引擎级修复、严控新增 Harmony 钩子**——优先改造现有呈现时钟/同步载荷/通用收集器，严禁针对单个 Mod 或物品编写特判补丁。

| 工作流 | 优先级 | 覆盖编号 | 症状汇总 | 已查明源码/反编译线索 | 验收标准 |
| :--- | :---: | :--- | :--- | :--- | :--- |
| **`T-PLAY-A` · Gizmo 交互与禁用状态刷新** | `P0` | `PLAY-01`、`PLAY-04` | 客机复制/升级/取消等大部分 Gizmo 不可用；切换物品禁用后红叉 `X` 不消失 | ① `UniversalIntentPatches.cs:431` `CaptureSelectedThingIds()` 忽略 `Zone`/非 `Thing`、`Command_ProcessInput_Prefix` 拦下仅本地切光标的 `BuildCopyCommandUtility.BuildCopyCommand`；<br>② `NativeUniversalExecutors.cs:293-315` `FindCommand` 仅遍历 `thing.GetGizmos()`（漏 `InspectGizmoGrid` 注入及非 `Command` 子类）且严格全等匹配动态 `GizmoLabel`，第 205 行跳过 `Pawn` 刷新；<br>③ `ThingScribeSerializer.cs` `KeepComps` 原位刷新未调用 `CompForbiddable.UpdateOverlayHandle()` | 客机“复制/升级/取消/禁用”及小人/区域/Mod Gizmo 均可正常响应；物品禁用状态切换后客机红叉 `X` 实时出现/消失 |
| **`T-PLAY-B` · 弹道同步与客机操作/工作可视化** | `P0` | `PLAY-08`、`PLAY-05` | 客机看不见子弹/投射物；征召右键无绿标、寻路白线错误、工作无黄色进度条 | ① `HostSyncPublisher.IsSyncableThing`（第 130 行）因 `Projectile` 无 `ThingIDNumber` 将所有投射物过滤，`SyncWireCodec.VisualEventKind` 缺 `ProjectileLaunch` 视觉事件与客机纯视觉弹道推进；<br>② 客机征召右键跳过本地 `Mote_FeedbackGoto`；<br>③ `PawnPoseBatch` 未同步 `Pawn_PathFollower.curPath` / `Destination` 致寻路白线错乱；<br>④ 未同步主机 `EffecterDefOf.ProgressBar` / `MoteProgressBar` 工作进度 | 战斗时客机可见双向弹道飞行且零本地伤害副作用；客机征召右键出现绿色指示，小人寻路白线与工作黄色进度条与主机一致 |
| **`T-PLAY-C` · 动画平滑、巨兽骨骼与客机 FPS 优化** | `P1` | `PLAY-03`、`PLAY-09` | Yayo 动画角色抽搐、巨兽框架（`GiantCreatureFramework`）动画不可见、其他渲染疑似同类问题，且客机 FPS 明显偏低 | ① 客机 `TickManager.DoSingleTick` / `GameComponentTick` 被锁（影响 `YayoAnimation` 与 `CompGiantRig.CompTick()` / `HarmonyPatch_JobDriver_AttackStatic_Tick`），且 `TicksGame` 随 `TickSync` 阶跃 + 30 Hz 覆写位姿/朝向；<br>② `ClientVisualTicker.cs:159-175` 每帧最多 6 次线性遍历全图 `AllThings`（实测 30,729 物体，应改为 `ThingRequestGroup.Mote`）；<br>③ 高频 `ThingSpawn` / `ModComponents` 触发主线程全图 `SeedLiveCrossReferenceDirectory` 尖刺 | Yayo 摇摆与 GCF 巨兽骨骼/攻击动画在客机平滑播放；525-mod 同地图下客机 FPS 明显回升且无主线程周期性掉帧 |
| **`T-PLAY-D` · 非原版 UI 可见性与异象提示隔离** | `P1` | `PLAY-06`、`PLAY-02` | 原版 UI 主客机都有，非原版 UI 仅主机可见且客机无法操作；异象类消息提示穿透到主机 | ① `MirrorClientPatches.cs:36-41` 全局屏蔽 `GameComponentUpdate`/`MapComponentUpdate`/`WorldComponentUpdate`，导致 `SuperSword.BloodmoonClockHUD` 等第三方常驻 HUD 在客机缺失，且非 `Dialog_NodeTree` 自定义弹窗未同步；<br>② 需排查 `RemotePromptBridge.cs:113-165`、`WorldEventSync.cs`、`MirrorSyncPatches.cs:592` 及 `ImmediateWindow` 旁路下异象实体发现/图鉴提示透传主机的问题 | 第三方非破坏性 HUD/自定义弹窗在客机可见可操作；客机触发 Anomaly 实体/图鉴等提示不再穿透弹出或刷入主机 |

- **伴随第三方兼容记录（`PLAY-07`）**：客机点击“需要研究项目”告警时，`Alert_NeedResearchProject.OnClick` 将 `TowersBetterResearchTabs.MainTabWindow_Research` 强转为 `RimWorld.MainTabWindow_Research` 抛出 `InvalidCastException`（第三方 Mod 自身冲突）。

---

## 标准 200-Mod 排序双端同步实机游玩复测与新发现问题（`PLAY-10`–`PLAY-19`）

基于 [Docs/profiles/mods_200_profile.xml](profiles/mods_200_profile.xml) 标准 200-Mod 排序档与最新合拢产物 `1.7\Assemblies\RimStream.dll`（SHA-256 `D3BEF972AFC25369E0760F8C247CA066246FC1E3A6FD00B545BF1CE5C723B5C8`，双端同步部署并推进真实长局至 `tick 150,000+`，完成双端成对截图抽检及清理），主客机同步启动并按正常殖民地全流程协同游玩（解禁物资、双端划定储存区/种植区与区域 Gizmo 操作、23 类原版+Mod 建筑规划与 `Dubs Bad Hygiene` 茅厕建造、工作台清单/燃料配置、21 个原版+Mod 主面板巡检、客机右键装备栓动步枪与双人征召远程射击/走位），验证结果与新暴露待修项如下（详单同步登记于 [task/fix-backlog.md](task/fix-backlog.md)）：

- **已实机验证通过项**：
  - **`PLAY-04`（物品禁用红叉刷新）**：✅ 客机点击 `允许`（`Command_Toggle`）与 `解禁` 框选后 15 帧 `flickerCount=0`，双端截图确认客机地面红叉 `X` 实时消失无残留。
  - **`PLAY-08`（远程武器装备、弹道同步与命中扣血）**：✅ 客机选中殖民者 `Dusty (458)` 右键点击 `装备栓动步枪 (一般)` 正常拾取装备；征召后通过 `Command_VerbTarget` 射击远处木墙 `(177,92)`，主客机同步观测到 `Bullet_BoltActionRifle`（`栓动步枪子弹`）实时飞行，命中后目标墙体耐久双端自动同步更新为 `177/195 (91%)`，全程零客机本地重复伤害副作用、双端零新增报错（`HostDelta=0, ClientDelta=0`）。
  - **`PLAY-03`（客机 FPS 与常规移动平滑度）**：✅ 200-Mod 实时 `1x` 运行态下客机稳定 `57–60 FPS`（与主机 `58–61 FPS` 持平），连续位姿采样 `rollbackCount=0`。
  - **核心原版 UI / 建筑 / 大部分原版与 Mod Gizmo / 主面板联动**：✅ 21/21 主标签栏一致、`Work` 优先级、`Research`（切换 `ComplexFurniture` 及 14 个 Mod 科技页签）、储存区 `ITab_Storage` 物品过滤（`flickerCount=0`）、23 个 `Architect` 分类（233 项 Mod 建筑，客机放置 `PitLatrine` 等）、`PLAY-01` `复制建造`（`BuildCopy` 本地选光标并双端落盘蓝图）、反向指派 `取消`/`伐木`/`占有`/`卸载`（含木床 `重新安装`、`医疗` 切换、`设置拥有者` 本地开窗 `hostWindowDelta=0` 及 `Hospitality` `访客专用` 转换）、种植区 `重命名`（`客机一号农田`）/`隐藏`/`扩张区域`/`允许割除`/`Smart Farming`（`允许收获` 与 `播种模式` 下拉菜单）/`施肥（Bad Hygiene）`、物品 `Hauler's Dream`（`禁止搬运` -> `搬运`）与 `Haul Explicitly`（`搬到...`）、征召战斗开关（`自由开火`、`搜寻并摧毁(远)` `Search and Destroy`、`移动射击！` `RunAndGun`、`刀背打击` `Mineuchi`，双端征召 Gizmo 栏像素级一致 `MAD=1.32/255`）、`RimTalk`（`与殖民者聊天`/`发布通告` 本地打开 `CustomDialogueWindow` `hostWindowDelta=0`）、原版 `Verse.Dialog_NodeTree` 事件弹窗双端同步与关闭、以及 `Guests` / `UAT_MainButton` / `MintBillMenu` / `NLFaceSelectTab` / `HotkeyEditor` 五个第三方主面板开窗均 `hostWindowDelta=0` 零报错可用。

| 编号 | 优先级 | 模块归属 | 实机症状与无法操作/异常表现 | 已查明根因与修复线索 |
| :--- | :---: | :--- | :--- | :--- |
| **`PLAY-10`** | `P0` | `UniversalIntentPatches` / `ModCompatRelayBridge` | **种植区 `种植: 土豆`（`Nice Plants Menu` / `Command_SetPlantToGrow`）客机点击完全无响应，无法切换作物** | 客机选中 `Zone_Growing` 点击 `种植: 土豆` 被 `Command_ProcessInput_Prefix` 拦截为 `GizmoInvoke(SelectedZoneId)` 发往主机，客机本地未弹出 `Nice Plants Menu` 的 `Dialog_PlantBrowser` 或原版作物菜单（`RemotePromptBridge` 亦不转发自定义 `Dialog_PlantBrowser`）；需放行客机本地开窗并对 `IPlantToGrowSettable.SetPlantDefToGrow(ThingDef)` 做通用主机中继 + `Zones` 脏标回推 |
| **`PLAY-15`** | `P0` | `WorldEventSync` / `TickSync` | **主机弹出非 `Dialog_NodeTree` 的 `forcePause: true` 第三方剧情弹窗时，客机无弹窗且显示未暂停，造成隐形假死无法继续游戏** | 长局运行至 `tick=92561` 时主机弹出 `SuperSword.Dialog_FoxContact`（`layer=Dialog, absorbInput=true, forcePause=true`）将主机冻结在 `tick=92561`，而 `WorldEventSync` 仅同步 `Dialog_NodeTree`，导致客机 `WindowStack` 零弹窗且右上角仍显示 `paused=false, timeSpeed=Normal`，客机玩家无法看到或关闭阻塞弹窗；需将 `TickManager.Paused`（含 `WindowStack.WindowsForcePause`）有效暂停态同步至客机 HUD，并对非 `Dialog_NodeTree` 的阻塞式模态弹窗提供通用镜像提示/代办或远程关闭通道 |
| **`PLAY-11`** | `P1` | `MirrorClientPatches`（`PLAY-06` 续修） | **`SuperSword.BloodmoonClockHUD`（美狐神殿血月时钟常驻 HUD）在客机依然缺失** | 主机加载 `autostart.rws` 暂停态（`tick=0`）时无该窗口，推进 `tick > 0` 后在 `GameComponentTick()` 内挂载 `SuperSword.BloodmoonClockHUD`（`血月1级`），而客机 `TickManager.DoSingleTick` 仍封锁 `GameComponentTick()` 导致该类 `Tick` 挂载型第三方 HUD 缺失 |
| **`PLAY-16`** | `P1` | `MirrorClientPatches` / `GizmoGridDrawer` 兼容 | **客机绘制 Gizmo 栏时 `GizmoGridDrawer.DrawGizmoGrid` 排序抛 `InvalidOperationException ---> NullReferenceException`（`[Ref 3E63DBAA]`）** | 在含 `Leo.CleanCommandBar` 与 `Nivarian_Race.Patch_NivarianArchitectDesignators` 的 200-Mod 环境下，客机 `Verse.GenCollection.SortStable` 比较 Gizmo 元素时触发空引用（被 `TolerantMirrorScribePatches.SuppressMirrorRenderException_Finalizer` 捕获并记入客机 `VerseErrors` `count=1`）；另 `RimUiAutomation.BridgeTools.ListSelectedGizmosDetailed` 枚举 `Command_VerbTarget` 时亦存在空字段 NRE（`[Ref B78DE302]`） |
| **`PLAY-17`** | `P1` | `MirrorClientPatches`（`PLAY-06` 副作用守卫） | **`Better GC: Mothballed and World Pawns` 在镜像客机本地独立执行 `WorldPawns` 清理并生成仅客机信件 `Letter_13`** | 长局运行中客机右侧 `LetterStack` 独立冒出主机不存在的 `Letter_13`（`更好的GC：封存和世界pawn报告`，主机最新仅为 `Letter_12` `事务官拜访`）；说明放行非原版 `ComponentUpdate` 后，GC 类 Mod 在客机本地执行了 `WorldPawns` 回收与 `LetterStack.ReceiveLetter`，需在镜像客机拦截本地 `WorldPawns.RemovePawn`/`DiscardPawn` 与非同步源 `LetterStack.ReceiveLetter` 以防 `WorldPawn` 引用表分叉 |
| **`PLAY-18`** | `P2` | `WindowLifecycleHub` / `RimBridge` / `CharacterEditor` | **纯 `MainButtonWorker` 动作型主标签（`上行链路` / `Dubs性能分析器`）经 `SetCurrentTab` 打开抛 `WindowStack.Add(null)` NRE，且 `CharacterEditor` 客机修改无权威同步** | ① `Nivarian_UplinkResearch` 与 `DubsOptimizer` 无 `tabWindowClass`（`TabWindow == null`），调用 `SetCurrentTab`/`ToggleTab` 时直接传入 `WindowStack.Add(null)` 抛 `[Ref 0C6A41CB]` NRE（`WindowLifecycleHub.WindowStack_Add_Prefix` 需对 `__0 == null` 防御，自动化工具应改调 `def.Worker.InterfaceTryActivate()`）；② `HotkeyEditor`（`CharacterEditor`）客机虽可正常开窗，但其直接内存改写绕过权威命令流，会导致主客属性不一致或被 `ThingRefresh` 回滚 |
| **`PLAY-12`** | `P2` | `MirrorClientPatches` / HUD 兼容 | **客机右侧 `FPS And TPS`（`yuki.fpsandtps`）性能文字上下重复渲染两份** | 双端截图对比确认主机右侧流速栏仅显示 1 组 `FPS / TPS`，而客机在时间控制按钮上方与下方同时渲染了两套 `FPS: 60 / TPS: 58 (60)` 并产生右侧文字重叠 |
| **`PLAY-13`** | `P2` | `MirrorSyncPatches` / `ColonyStateSync` | **主机对禁用工作类型调用 `Pawn_WorkSettings.SetPriority` 时向客机广播导致双端同步刷红字** | 当对禁用工作（如 `BW` 的 `Cooking`/`Cleaning`）触发 `SetPriority` 时，Host Postfix 未过滤 `!pawn.WorkTypeIsDisabled(w)` 仍下发 `WorkPrioritySet`，导致客机回放同样记入 `VerseErrors`（`Tried to change priority on disabled worktype`） |
| **`PLAY-14`** | `P2` | `Mirror` 快照 / `RimBridge` UI 自动化 | **快照保存 `Letter_1` 引用未深存警告 + `RimHUD` 下内置 `rimworld_*_inspect_tab` 阻塞** | ① 主机导出世界快照时输出 `Object with load ID Letter_1 is referenced (xml node name: li) but is not deep-saved.`；② `RimHUD` 接管检视面板后，`RimBridgeServer` 内置 `rimworld_list_inspect_tabs`/`rimworld_open_inspect_tab` 等待原版按钮 `OnGUI` 钩子超时阻塞（应统一走主线程 `MainTabWindow_Inspect.OpenTabType`） |
| **`PLAY-19`** | `P2` | `MirrorClientPatches` / `PLAY-05` 视觉细节 | **200-Mod 长局（`tick 150,000`）客机 `ModComponentUpdate` 出现 18 次瞬时内存分配尖刺 + `Mote_FeedbackGoto` 持久性复核** | ① `GUIPerformancePatch` 在客机 `RunMirrorModComponentUpdateSafely` 栈下监测到 18 次 `0.5s +150MB ~ +498MB` 瞬时分配尖刺（Private Commit 达 `4,858 MB`）；② 客机征召右键走位后 `cells_info` 未检出驻留 `Mote_FeedbackGoto` / 修理 `Mote_ProgressBar`，需复核瞬态 `FeedbackMote` / `WorkProgress` 在 200-Mod 下的存活帧数与可见性 |

### 第二轮通用层修复与 200-Mod 双端同步实机验证结论（`2026-12-11`）

- **实机运行基线**：200-Mod 标准排序档双端同步启动并持续推进至 `tick 24,111+`（`cSpawnRecv=19, cSpawnOk=19, cPoses=2078+`），**客机全程 `VerseErrors = 0`（零红错）**，实测完成后 `.verify` 进程与临时截图已 100% 清零、`ModsConfig.xml` 已复原。
- **已验证闭环项**：
  - **通用层 2 零补丁子状态同步**：客机划定 `Zone_Growing`（`Zone_0`）、新建允许区域、切换科研项目 `ComplexFurniture` 在 **0 `ZoneManager` / 0 `ResearchManager` 补丁** 下双端实时一致同步。
  - **`PLAY-10`（种植区开窗与中继）**：客机选中 `Zone_0` 点击 `种植: 土豆` 已正常在客机本地弹出 `NicePlantsMenu.Dialog_PlantBrowser`（主机 `WindowStack` 零泄露，`hostWindowsUnchanged=true`），并已为全部 `IPlantToGrowSettable.SetPlantDefToGrow(ThingDef)` 挂载通用 `UniversalActionRelay` + `Zones` 脏标（注：自动化 `hover_click` 需经 `ScrollView` 内部坐标转换，待手操或方法级点击补验作物切换回执）。
  - **`PLAY-14` & `PLAY-17`（快照未归档信件暂扣与第三方 GC 镜像隔离）**：主机快照导出 `TemporarilyWithholdUnarchivedLetters` 彻底消除 `Letter_1 ... is not deep-saved` 警告且保留主机 `Letter_1`；客机拦截 `WorldPawns.RemoveAndDiscardPawnViaGC`、`QuestManager.Remove` 与本地非同步 `LetterStack.ReceiveLetter`，客机 `Better GC` 零伪造信件（真实信件 `Letter_3..Letter_10` 主客 1:1 对齐）。
  - **`PLAY-15`（强暂停状态同步与模态代理）**：主机存在 `forcePause: true` 模态窗（如 `Brrainz.Dialog_ModFeatures`）时，客机右上角时间流速自动同步显示 `Paused`（`paused=true`），不再出现“主机冻结而客机显示 `Normal` 运行”的隐形假死。
  - **`PLAY-16` & `PLAY-18`（Gizmo 空元素清洗与无窗口主标签防护）**：`GizmoGridDrawer.DrawGizmoGrid` 前置原地剔除 `null` Gizmo，遍历全部 23 个 `Architect` 分类零 `[Ref 3E63DBAA]` 报错；客机点击纯动作型主标签 `Nivarian_UplinkResearch` 与 `DubsOptimizer` 经 `WindowStack_Add_Prefix` 空指针防御零 `[Ref 0C6A41CB]` 报错。
  - **`PLAY-13`（禁用工作优先级守卫）**：`UniversalActionRelay` 新增通用 `callGuard`（`!pawn.WorkTypeIsDisabled(w)`），阻断禁用工作优先级广播刷红字。
- **本轮实测捕获并即刻修复 / 待第三轮跟进项**：
  - **`PLAY-11` 线协议 `Scope=3` 校验修复（已编译部署）**：实测捕获主机检测到 `Window_ExpandBar` / `SuperSword.BloodmoonClockHUD` 推送 `PassiveModHudScope = 3` 时被 `SyncWireCodec.PackModComponentsXml` 旧上界 `Scope <= 2` 拦截（`hostVerseErrs=2`）；已在 `SyncWireCodec.cs` 放行 `Scope <= 3` 并补充空负载 `"<none/>"` 哨兵，通过 `UniversalChecks 49/49` 并重新部署至 Slot A。
  - **`PLAY-12` 视觉复核新线索**：双端截图确认客机时间流速栏上下两套 `FPS: 60 / TPS: 60 (60)` 均为同一格式文本（非两款不同 Mod 叠加），需进一步排查 `yuki.fpsandtps` 在镜像客机下的双挂点或双渲染通道。

### 第三轮收尾实机闭环验证结论（`2026-12-11`，`Host=0 Client=0` 全绿）

- **部署与运行基线**：双端同步校验 `RimStream.dll`（SHA-256 `E8D659A81980EB0378D20B62426A9915E16BCB9298D69AEE8AA6720470D330F4`），以标准 200-Mod 排序档启动双端同步实机游玩，覆盖 5 组（10 张）主客机成对截图端到端视觉核验后 100% 清理临时截图、关闭 `.verify` 进程（完整保留外部非测试 RimWorld 进程）并复原 `ModsConfig.xml`；**整场会话主客双端全程零红错（`Host=0, Client=0`）**。
- **三项收尾验证与根因闭环**：
  1. **`PLAY-11`（`SuperSword.BloodmoonClockHUD` `Scope=3` 自动挂载与视觉闭环）**：✅ 解暂停推进 `tick > 0`（`tick=168/171`）后，`SuperSword.BloodmoonClockHUD` 通过 `ModComponents` `Scope=3` 自动同步挂载至客机 `WindowStack`（主客 `True / True`），多模态视觉核验确认客机右上角完整渲染青铜血月罗盘与 `血月1级 - 卯时 (1000 血月点数)`，主机 `SyncWireCodec` 零异常（`Host=0, Client=0`）。
  2. **`PLAY-12`（右侧重复 `FPS / TPS` 双 Mod 反编译定位与消除）**：✅ 经 `ilspycmd` 反编译锁定真实根因为两款性能 Mod 分别在 `GlobalControlsUtility.DoTimespeedControls` 前后绘制同格式计数器——`Dubs Performance Analyzer`（`2038874626`，`Analyzer.GUIElement_TPS.Prefix`，受 `Config\Mod_2038874626_Modbase.xml` 中 `<disableTPSCounter>` 控制，主机为 `True` 而客机 `.verify` 隔离配置原为默认 `False`）在流速按钮**下方**绘制 `TPS/FPS`，而 `FPS And TPS`（`3264612179`，`yuki.fpsandtps`，`GlobalControlsUtility_DoTimespeedControls.Postfix`）在流速按钮**上方**绘制 `TPS/FPS`；对齐 `.verify` 主客机 `<disableTPSCounter>True</disableTPSCounter>` 后，5 组双端截图视觉确认下方重复文字彻底消失、仅保留上方单组干净 `FPS / TPS`（流速 HUD 区域像素差 `MAD = 2.18/255 ~ 3.11/255`）。
  3. **`PLAY-10`、`PLAY-15` 与通用层 1/2 全链路联合复验**：✅ ① `PLAY-10`：反编译 `NicePlantsMenu.dll` 确认 `Dialog_PlantBrowser.Select` 直接遍历 `plantZones` 调用 `IPlantToGrowSettable.SetPlantDefToGrow(p)`，无缝命中 `ColonyStateSync.RegisterAllPlantToGrowSettables()` -> `UniversalActionRelay` + `Zones` 脏标；实机验证客机 0 补丁新建 3×3 `Zone_Growing` 同步主机并本地弹出 `Dialog_PlantBrowser`（`HostClean=True, flickerCount=0`）；② `PLAY-15`：入图迟入模态窗（`Brrainz.Dialog_ModFeatures`）与运行期强暂停信件弹窗（`tick=10572` `Letter_1` `Dialog_NodeTreeWithFactionInfo` `forcePause: true`）均即时同步客机显示模态窗与红色暂停框，**由客机点击“关闭”后主客双端同步关窗并恢复 `Normal` 流速推进（`tick=10619+`）**；③ **通用层 1 & 2**：`Campfire` 经单一 `InspectTabBase` 闭包补丁在双端同步 `ITab_Bills` 新增 `烹饪简单食物` 清单（全图 `MAD=8.73/255`），`ComplexFurniture` 科研切换、23 类 `Architect` 遍历（`PLAY-16` 0 错）、无窗口动作主标签 `Nivarian_UplinkResearch`/`DubsOptimizer`（`PLAY-18` 0 错）、物品解禁 `PLAY-04`（`flickerCount=0`）与殖民者 `Dusty` 征召右键战术走位全部一次通过。

### 第四轮深度反编译/日志审计修复与 200-Mod 实机视觉巡检（`2026-12-11`，`Host=0 Client=0`，新捕获 `PLAY-20`）

- **静态补丁数守恒（`160` 处 `.Patch(` 零净增）与 5 项通用引擎修复（`FIX-R4-1`–`FIX-R4-5`，`830/830` 单测全绿）**：
  1. **`FIX-R4-1`（`PLAY-05` 1.7 战术反馈光圈 `FleckMaker.Static` 修复，补丁净增 `0`）**：反编译 RimWorld 1.7 `FloatMenuOptionProvider_DraftedMove.PawnGotoAction` 与 `FleckMaker` 查明原版 1.7 征召走位/射击/装备反馈已由旧 `MoteMaker.MakeStaticMote("Mote_Feedback*")` 迁移至 `FleckMaker.Static(..., FleckDefOf.FeedbackGoto)`（`FleckDef`），且 `ColonyOrderAuthority.Move` 未在主机侧触发反馈光圈；已在 `MirrorSyncPatches.cs` 用 `FleckMaker.Static` Postfix 替换原死钩子（`-1/+1`）并在 `ColonyOrderAuthority.cs` 补齐 `FleckDefOf.FeedbackGoto`。
  2. **`FIX-R4-2`（`ThingSpawn` -> `WorldEventSync` 因果序跨引用竞态修复，补丁净增 `0`）**：针对第三轮 `client/launch.log` 捕获的 `Could not resolve reference to object with loadID Thing_Apparel_MihoRibbon27555 ... curParent=Verse.LookTargets` 警告，查明系 `LetterStack.ReceiveLetter` 同步广播早于 `HostSyncPublisher.FlushFrame` 排空 `_pendingSpawns` 所致；新增非重入 `HostSyncPublisher.FlushPendingLifecycleBeforeWorldEvent()` 并在 `WorldEventSync` 广播前先行刷出待发实体，第四轮 200-Mod 实测主客双端 `unresolvedLoadIdWarns = 0`。
  3. **`FIX-R4-3`（1.7 `[Obsolete] ITab_Pawn_Gear.InterfaceIngest` 升级为通用 `FoodUtility.IngestFromInventoryNow`，补丁净增 `0`）**：反编译查明 1.7 原版与 `RPG Style Inventory Revamped`（`Sandy_Detailed_RPG_GearTab`）均直接调用 `FoodUtility.IngestFromInventoryNow(Pawn, Thing)`；已在 `ColonyDialogAndCaravanSync.cs` 替换过时钩子（`-1/+1`）并补齐 `NotifyThingRefreshed`，第四轮实测双端 `obsoleteInterfaceIngestWarns = 0`，且 `Sandy_Detailed_RPG_GearTab` 装备栏双端像素级一致（`full_MAD=5.53/255, fpsSpeedHUD_MAD=0.21/255`）。
  4. **`FIX-R4-4`（`PLAY-19` 镜像客机 `ModComponentUpdate` 零委托分配，补丁净增 `0`）**：将 `MirrorClientPatches` 三类 `ComponentUpdate` 循环升级为泛型 `RunMirrorModComponentUpdateSafely<TTarget>` + `static` lambda，消除客机每秒 `3,000~4,800` 次 `Action` 堆分配。
  5. **`FIX-R4-5`（`PLAY-15` 客机原生 `forcePause` 模组弹窗自动接管绑定，补丁净增 `0`）**：反编译 `ModFeatures.dll` 查明 `Brrainz.Dialog_ModFeatures` 在双端 `Game.FinalizeInit` 后各自弹出，导致客机叠加“本地原生教程窗 + 主机 `Dialog_NodeTree` 代理窗”双层弹窗；在 `WorldEventSync` 将客机映射推广至任意 `Window` 并按 `FullName` 自动把迟到原生模态窗绑定至待决 `dialogId`、静默移除占位代理窗。第四轮实测**仅在客机关闭 `Brrainz.Dialog_ModFeatures`** 即自动同步关闭主机同名弹窗并恢复双端实时推进（`tick 0 -> 134 -> 278+`）。
- **`PLAY-10` 作物切换全链路首次实机闭环**：客机新建 `Zone_Growing`（`Zone_0`）-> 点击 `种植: 土豆` 本地打开 `NicePlantsMenu.Dialog_PlantBrowser` -> 执行 `Select(Plant_Rice)` 后，**主客双端 `Zone_0` Gizmo 同步切换为 `['种植: 水稻']`（`fpsSpeedHUD_MAD=1.96/255`）且殖民者实地播下 `Plant_Rice`**，整场实测 **`Host=(0, []), Client=(0, [])`**，10 张截图核验后已 100% 清理、`.verify` 进程清零。
- **第四轮视觉抽检新发现项（`PLAY-20` / `PLAY-09`，已于第五轮通用层 0 补丁彻底闭环）**：
  - **`PLAY-20`（`P1` · `ClientSyncApplier` / `ClientAnimationDriver` / `ThingScribeSerializer` / `HostSyncPublisher`）**：第四轮 Pair 4 双端截图目视比对捕获运行期动态入图 `ColossusToad` 客机 `[ ]` 内未渲染贴图，且反编译 `GiantCreatureFramework.HarmonyPatches_Rendering` 查明 GCF 骨骼巨兽在非暂停态依赖被客机拦截的 `TickManager.TickManagerUpdate` Postfix 上传动态网格；已在第五轮以 **0 新增 Harmony 补丁** 彻底修复并完成 200-Mod 实机视觉闭环（详见下节）。

### 第五轮通用渲染闭环修复与 200-Mod 实机视觉终审（`2026-12-11`，`Host=0 Client=0`，`PLAY-20` & `PLAY-09` 全闭环）

- **静态补丁守恒与离线门禁基线**：全程严守 `D:\rimmod\GiantCreatureFramework` 操作系统级只读锁定（0 解锁/0 修改），`RimStream` 静态 `.Patch(` 调用点严格维持 **`160` 处（零净增）**；`Release -warnaserror` `0W / 0E` 编译部署至 Slot A（SHA-256 `86F6134FC3950041E98C55E551C288B25167EB92DC2A263FFDB1F3391FBAE474`），全 8 套离线单测 **`833 / 833` 全绿**（`UniversalChecks 53/53`、`SyncChecks 226/226`、`NetChecks 464/464`、`CommandChecks 36/36`、`GameplayChecks 31/31`、`MirrorChecks 11/11`、`NativeChecks 6/6`、`UiBridgeToolsChecks 6/6`）。
- **`PLAY-20` Part A & Part B 根因定位与通用层 0 补丁修复**：
  1. **运行期动态入图 `Pawn` 主线程渲染生命周期补齐（`PLAY-20` Part A）**：`ThingScribeSerializer.DeserializeThingFromXml` 反序列化期间处于临时 `MapInitializing` 作用域且早于 `GenSpawn.Spawn(..., respawningAfterLoad: true)`，此前提前构建的 `PawnRenderTree` 在未入图态可能缓存空图形或旧 `tweener` 零点坐标，且主机同帧紧随 `NotifySpawned` 采样的首包位姿易早于渲染树就绪；已在 `ThingScribeSerializer.cs`、`TolerantMirrorScribePatches.cs`、`HostSyncPublisher.cs` 与 `ClientSyncApplier.InitializeRuntimeSpawnedPawnOnMainThread` 统一收口主线程入图后初始化（校正 `DynamicDrawManager.RegisterDrawable`、以格子中心种子重置 `_poseInterpolator` / `Pawn_PathFollower` / `PawnTweener.tweenedPos`、对己方受控单位执行 `FloodFillerFog.FloodUnfog`、预热 `CurLifeStageIndex` 后调用 `renderTree.SetDirty()` + `EnsureGraphicsInitialized()`）。
  2. **非原版骨骼/视觉渲染节点组件主线程动态网格通用刷新（`PLAY-20` Part B & `PLAY-09`）**：在 `ClientAnimationDriver.TryGetVisualCompMainThreadFlushInvoker` 按类型缓存反射识别非核心 Mod 视觉渲染节点 `ThingComp` 上的 `void FlushPending*OnMainThread([bool = false])` 钩子（零单 Mod 硬编码，天然覆盖 `CompGiantRig.FlushPendingDynamicMeshesOnMainThread` 及同类自定义网格框架），于 `InitializeRuntimeSpawnedPawnOnMainThread` 首帧入图后以及 `UpdateOnMainThread` 非暂停驱动 `CompTick()` 后在副作用隔离作用域 + 3 次连续异常熔断保护下自动触发主线程动态网格上传。
- **200-Mod 双端同步实机验证与 10/10 截图逐帧视觉审查结论（回执 `round5_200mod_receipt.json`）**：
  - **Pair 1（`PLAY-20` Part A · `ColossusToad#27529` `巨蟾`）**：主机运行期动态生成 `ColossusToad#27529` 同步至客机后，双端 `Gizmo` 100% 一致（`["狩猎", "驯服", "训练员：任何"]`），渲染诊断双端均为 `spawned=True, inDraw=True, resolved=True, bodyGfx=True, fog=False`，成对截图目视确认主客机白色选中框 `[ ]` 内均清晰完整渲染深红褐色 `巨蟾` 贴图本体（`centerSpriteMad=7.98/255, hudMad=0.98/255`）。
  - **Pair 2（`PLAY-20` Part B & `PLAY-09` · `GCF_MechScorpion#27542` `重装机械巨蝎 1`）**：非暂停实时运行态（`FPS: 60 / TPS: 59~60 (60)`）下动态生成 GCF 骨骼巨兽 `GCF_MechScorpion#27542`，主客双端均完整激活 `compNodes=19` 骨骼渲染节点并对齐 `draw=146.49/106.50`（`hudMad=1.31/255`）；成对截图目视确认客机完整渲染橙色发光核心、双巨螯、8 条分节机械足、高举蝎尾发光毒针及地面投影，左侧行走中的 `巨蟾` 亦同屏正常可见（注：主机因 `DevMode=true` 对未汉化词条开启伪本地化显示 `"Aſſòẅ șĥùṭðòẅƞ"`，客机 `DevMode=false` 正常显示英文 `"Allow shutdown"`，其余 3 项中文 Gizmo 完全一致）。
  - **Pair 3 ~ Pair 5（战斗/战术走位/`Sandy_Detailed_RPG_GearTab` 联合回归）**：`Pair 4` 征召走位 `flickerCount=0, rollbackCount=0, hudMad=0.75/255`；`Pair 5` `Sandy_Detailed_RPG_GearTab` RPG 纸娃娃装备栏、护甲温控数值（`30C, 13%, 3.7%, 13%`）、右上角 `BloodmoonClockHUD`（`血月1级 - 卯时 (1000 血月点数)`）与右侧单组 `FPS / TPS` 像素级对齐（`fullMad=5.46/255, hudMad=0.60/255`）；`Pair 3` 抽中无暴力能力殖民者 `BW`（`射击: - / 格斗: -`）故未装备步枪（有暴力能力殖民者 `Dusty` 栓动步枪远程射击与弹道/扣血同步已于第二轮实机闭环）。
  - **第三方 UI 叠加层视觉巡检备注**：200-Mod 排序档内启用的 `east.easydebuglog`（`Easy Debug Log`）在主客机左上偏中区域均常驻一块半透明空白浮动日志小窗（非报错弹窗，亦解释了此前窗口洁净度断言检出额外浮动窗及该矩形内屏幕空间右键被吸收的现象）。
  - **零报错门禁与 100% 零残留清理**：整场实机 **`hostVerseErrors = [0, []]`、`clientVerseErrors = [0, []]`（主客双端全程 0 红错）**；10/10 临时截图视觉审查完毕后已 100% 物理删除（`shot_dir_exists=False`），`.r5bak` 备份与 `.verify` / `8095` 测试进程全部清零（`verify_procs_remaining=[]`），外部非测试进程与主框架只读锁完好无损。

### 第六轮 200-Mod 全流程战役与“星际飞船”通关结局实机闭环（`2026-12-11`，`Host=0 Client=0`，全结局通用层 0 补丁闭环）

- **静态补丁守恒与全套离线单测基线**：`RimStream` 静态 `.Patch(` 严格维持 **`160` 处（零净增）**，`D:\rimmod\GiantCreatureFramework` 全程只读零改动；`Release -warnaserror` `0W / 0E` 部署 Slot A（SHA-256 `21B4077F23C1AA3F934FC7C93728509C3E27A87DA0C96B3D5A89B2D74C3B4099`），全 8 套离线单测 **`837 / 837` 全绿**（`UniversalChecks 57/57`、`SyncChecks 226/226`、`NetChecks 464/464`、`CommandChecks 36/36`、`GameplayChecks 31/31`、`MirrorChecks 11/11`、`NativeChecks 6/6`、`UiBridgeToolsChecks 6/6`）。
- **整局通关暴露并通用层 0 补丁根治的新缺陷（`PLAY-21` & `FIX-R6-1`..`FIX-R6-4`）**：
  1. **`PLAY-21`（异族容器原位刷新 `Axolotl.Comp_Cultivation` / `HAR AlienComp` 空指针崩溃 + 休眠舱零分配结构签名轮询）**：实机长局扫描地图远古休眠舱（内含 `Axolotl3970`）时捕获 `ThingScribeSerializer.PrepareDeepHeldPawnStubsInXml` 剥离追踪器子节点但保留 `<def>Axolotl</def>`，导致 `Scribe_Deep` 实例化临时占位 `Pawn` 时执行 `InitializeComps()` 触发 `Axolotl.Comp_Cultivation.PostExposeData()` 与孤立 `AlienComp.get_ColorChannels()` NRE（客机 `148` 条红错）；已在 `ThingScribeSerializer.cs` 将复用占位节点 `<def>` 替换为按具体 `Pawn` 运行时类型缓存的零组件 `__RimStream_ReusedPawnStub__` 并清理 `stub.AllComps` 注册，同时在 `HostSyncPublisher.ComputeCoreContainerAndHibernatableSignature` 为核心 `IThingHolder`（排除 `Corpse`）与 `CompHibernatable` 提供 O(1) 零 XML 分配结构签名轮询，复测客机报错由 `148 -> 0`。
  2. **全结局通用同步与飞船全生命周期闭环（`FIX-R6-1`..`FIX-R6-3`，0 新增补丁）**：① 在 `RitualAndLaunchSync.cs` 通过 `UniversalActionRelay` 注册 `CompHibernatable.Startup()`（`HostOnly` + `UniversalActionRelay` `ThingComp.parent` 自动刷新）、`ShipCountdown.InitiateCountdown(string)`（`HostAndBroadcast`）与 `GameVictoryUtility.ShowCredits(string, SongDef, bool, float)`（`HostAndBroadcast`，通吃飞船升空、皇室晋升、虚空方尖碑、超凡核心、奥德赛及模组通关结算）；② 在 `MirrorClientPatches.Root_Update_Prefix` 调用 `RitualAndLaunchSync.ClampMirrorShipCountdown` 保持客机 7.2s 白屏起飞期 `CountingDown == true` 同时阻断客机本地触发 `CountdownEnded()` 销毁/空图 NRE 竞态；③ 在 `WorldEventSync.cs` 复用 `WindowLifecycleHub` 实现 `Screen_Credits` 主客双向跳过/关闭同步。
- **200-Mod 整局 5 阶段协同战役与通关演职员表视觉核验（回执 `round6_200mod_full_campaign_ending_receipt.json`）**：
  - **阶段 1（开局拓荒）**：客机解禁物资、划定 12 格种植区并经 `NicePlantsMenu` 切换水稻（`riceCropSynced=true`）、划定储存区、设定科研项目并放置研究台蓝图（`fullMad=13.24/255, hudMad=2.89/255`）。
  - **阶段 2（中期科研竣工与 GCF 巨兽守护）**：推进解锁完整星际飞船科技树（客机原生 `Architect -> 飞船` 解锁 `clientShipArchitectUnlocked=true`），招募 19 骨骼节点 `GCF_MechScorpion#27593`（`重装机械巨蝎 1`）实时守护基地（`fullMad=12.28/255, hudMad=0.93/255`）。
  - **阶段 3（末期 8 组件星际飞船建造、客机启动反应堆与预热防御）**：主客协同拼装完整 8 组件星际飞船（客机亲手放置 `飞船电脑核心`、`飞船传感器集群`、`飞船休眠舱`，连接度 `parts=8`）；**由客机点击 `启动飞船` 并在本地 `Dialog_NodeTree` 点击 `确认`**（主机 0 弹窗泄露），双端同步进入 `reactor=Starting`（15 天倒计时），武装殖民者驻防并完成原版 `CompHibernatable.CompTick()` 预热后，客机在未点选反应堆情况下自动后台同步 `reactor=Running` 与 `反应堆就绪` 信件（`hudMad=1.49/255`）。
  - **阶段 4（客机右键乘员入舱与发射就绪）**：客机选中殖民者 `Dusty` 右键点击 `飞船休眠舱` 执行 `进入低温休眠舱`，`Dusty` 实地步入休眠舱闭舱后，客机自动后台同步为 `parts=8, fails=0, reactor=Running, caskets=1/1, occupant=Dusty`，双端 `飞船电脑核心` 的 **`发射飞船` Gizmo 同步彩色高亮解锁（`disabled=false`）**（`hudMad=0.91/255`）。
  - **阶段 5（客机点击 `发射飞船` -> 7.2s 白屏升空 -> 双端 `Screen_Credits` 通关结局达成）**：**由客机点击 `发射飞船`**，双端同步进入 7.2s 升空倒计时（`midCountdownHost=true, midCountdownClient=true`），倒计时结束飞船整船双端同步升空移除（`ship=none`），主客双端同步打开 **`RimWorld.Screen_Credits`（`creditsShowing=true, won=true`）**，成对截图达 **`fullMad = 0.00 / 255`（双端字节数同为 `59,874 B` 像素级 100% 一致）**，清晰呈现完整中文通关尾声（*“你发射了逃生飞船！以下殖民者离开了：Dusty, 官员；以下殖民者被留下：BW, 工艺专家 / Jorrick, 兽医……”*）；随后在客机关闭 `Screen_Credits`，主机通关画面自动同步关闭并平稳恢复殖民地后续游玩（`tick=5037+`），**整场战役 `Host=(0, [])`、`Client=(0, [])` 零红错**。

### 第七轮 100% 零作弊 200-Mod 主客异构分工长局战役（进行中：Day 1 -> Day 4.3 `tick=258,200` 存档就绪，新捕获并零补丁修复 `PLAY-22`–`PLAY-24`）

- **零作弊与主客异构分工基线**：代码级硬禁用 `GodMode`、`spawn_thing`、科研/反应堆快进与任何改变游戏状态的调试指令（双端全程校验 `godMode == false`），从全新 Day-1 `tick=0` 坠毁开局真实采集建造：
  - **主机专职（建筑/工业/电力/科研/石材）**：规划 `13×9` 密封主基地、独立牢房、`Naname` 斜向门楼（`Wall_NAWDiagonal` + `Door_Diagonal` + `Barricade_NAWDiagonal`）、`WoodFiredGenerator` + `WindTurbine` + `HiddenConduit`、`SimpleResearchBench`（推进 `MicroelectronicsBasics`）、`ElectricStove`、`TableStonecutter`、`Kiiro_HandleTailoringBench`（绮罗裁缝台）、`Miho_CraftingSpot` + `Miho_Ceramics_Floor`（美狐工作点/陶瓷砖）、`Axolotl_GrindingTable`（萌螈捣药台）、`MintBillMenu` 及伐木采矿。
  - **客机专职（农业/卫浴水网/仓储冰箱/外交日程/驯养）**：关闭开局 `ModFeatures` 弹窗、解禁并触发 `Hauler's Dream` 紧急搬运、配置 `Patton`（`Warden:1, Diplomat:1`）与全员娱乐日程、建造 `Dubs Bad Hygiene` 水网（`PrimitiveWell`、`PitLatrine`、`WashBucket`、`BurnPit`、`BasinStuff`、`sewagePipeHidden`）、建造 `[sbz] Neat Storage` & `Fridge` & `Bookcase`（`sbz_LargeFridge`、`sbz_Pallet`、`sbz_Crate`、`sbz_WeaponRack`、`sbz_BookshelfSmall`）、通过 `Nice Plants Menu`（`Dialog_PlantBrowser`）与 `Smart Farming` 将 3 块农田分别切换为水稻/棉花/玉米、指派驯服 3 只羊驼与毛驴、巡检 `Hospitality` `Guests`/`UAT`/`NL Facial`，并在 `SuperSword.Dialog_FoxContact`（事务官拜访）选择和平结盟（`+50` 好感同盟），成功招募美狐族科研员 **`朝雯 '麻薯' 厖`（`Alien_Miho`）** 入队。
- **真实零作弊游玩新捕获并已 0 补丁（`160` 守恒）修复部署的三项缺陷**（详单见 [task/fix-backlog.md](task/fix-backlog.md)）：
  1. **`PLAY-22`（`NanameDoors.Building_DiagonalDoor` 实建落成客机 `PrintDoorSideWall` NRE）**：`ClientSyncApplier.InitializeRuntimeSpawnedNonPawnThingOnMainThread` 补齐按类型缓存的无参 `PreFinalizeInit()` + `PostMapInit()` + `MapMeshDirty`，实机复测 `Door_Diagonal` 建成客机红错 `11 -> 0`。
  2. **`PLAY-23`（异族 NPC `朝雯 '麻薯' 厖` 结盟入队转 `Faction.OfPlayer` 时客机 `workSettings` 未初始化）**：`ThingScribeSerializer.TryRefreshPawnAllegianceInPlace` 与 `ClientSyncApplier` 补齐 `EnsurePlayerPawnWorkSettingsInitialized`。
  3. **`PLAY-24`（第 4.3 天 `tick=259,200` 原版 `Dialog_NamePlayerFactionAndSettlement` 强暂停命名窗未同步客机导致冻结）**：`WorldEventSync` 将 `Dialog_GiveName` 纳入强暂停代理并支持客机 `确定` 提交 / `随机` 重掷派系与定居点双名称；实机复测由客机重掷并确认 **`法门贝姆有机融合体` / `莱茵`**（`CLIENT_ERR=0`）。
  4. **`PLAY-25`（第 5.4 天 `tick=324,000` `SuperSword` 剧情选择框 `是否接受来自神殿的援军？` `Verse.Dialog_MessageBox` `forcePause=true` 未同步客机导致冻结）**：`WorldEventSync` 将非系统菜单态（`!IsHostSystemMenuOpen`）的强暂停 `Dialog_MessageBox` 纳入代理，完整映射 `A / B / C` 按钮与回调；**实机复测客机收到代理并点击 `接受`，顺畅跨过 `tick=324,000`（`CLIENT_ERR=0`）**。
  5. **`PLAY-26`（第 4.8~5.4 天全局 `GameComponent`/`WorldComponent` 同步包 `targetMap=null` 漏扫在图实体导致客机 `birthdayPawnsOncePerYear` / `envoyJoinTimes` 字典报 `Null key while loading dictionary of Verse.Pawn and System.Int32`）**：`ThingScribeSerializer.RebuildLiveCrossReferenceCache` 改为始终索引 `Current.Game.Maps` 全部活动地图并支持 `"Thing_..."` 尾部数字提取，`HostSyncPublisher.PollCoreSubstateVersions` 新增 `ComputeWorldPawnsSignature` 轮询；**实机复测跨越 `tick=288,907` 与 `324,000` 客机红错由 `2 -> 0`**。
  6. **`PLAY-27`（第 7.45 天 `tick=447,021` 生物科技 DLC 成长阶段强暂停弹窗 `RimWorld.Dialog_GrowthMomentChoices` 未同步客机 + 全量核心强暂停模拟弹窗一次性通用收口）**：经全量反编译扫描 `Assembly-CSharp.dll` 全部 48 个 `forcePause=true` 类，在 `WorldEventSync` 一次性将原版/DLC 自发强暂停模拟事件弹窗（`Dialog_GrowthMomentChoices` 支持客机交互选择热情/特性并提交刷新成年工作项、`Dialog_NamePawn` 支持提交/随机重掷、`Dialog_ChooseNewWanderers`、`Dialog_ConfigureIdeo`、`Dialog_ReformIdeo`）全部纳入代理；**实机复测由客机确认 `Patton` 14 岁成长阶段弹窗并一口气推进至第 18.74 天（`tick=1,124,570`）零停滞**。
  7. **`PLAY-28`（第 10.5 天 `tick=631,043` 殖民者阵亡转为 `Destroyed` 后第三方模组全局字典 `OberoniaAurea.birthdayPawnsOncePerYear` 在主机序列化出 `<keys><li>null</li></keys>` 引发客机 `Null key while loading dictionary`）**：核查 `round7_ch2_midgame.rws` 第 18125 行确认主机侧 `Scribe_References` 对未开 `saveDestroyedKeys` 的已销毁 `Pawn` 字典键直接输出 `<li>null</li>`；在 `ThingScribeSerializer.TryLoadXml` 增加 O(1) `"<keys>"` 快筛与 `PruneNullDictionaryKeyEntriesInXml` 成对剔除 `<li>null</li>` / `<li IsNull="True" />` 键值项，**实机复测推进过 `tick=777,999+` 字典空键红错彻底清零**。
  8. **`PLAY-29`（第 11.7 天 `tick=702,011` `SuperSword.BloodMoonErosionRecord` 引用无编号瞬态漂浮字 `Thing_Mote_Text` 触发客机 `Thing.IDNumberFromThingID` `FormatException`）**：在 `ThingScribeSerializer.TryLoadXml` 增加 `SanitizeUnnumberedThingRefsInXml`（将无非负数字尾缀的 `"Thing_*"` 叶子引用统一清洗为 `"null"`）并为 `TrySerializeEmbeddedInnerPawn` 补齐 `saveDestroyedThings: true`，**实机复测推进至第 18.2 天（`tick=1,091,603`）该报错由 `1 -> 0` 清零**。
  9. **`PLAY-30`（第 4.6 天 `tick=275,547` 第三方地图组件反序列化多个空 `loadID` 的 `Verb_MeleeAttackDamage` 触发 `LoadedObjectDirectory.RegisterLoaded` `"Verb_null"` 重复键红错）**：在 `ThingScribeSerializer` 与 `TolerantMirrorScribePatches` 新增 `PrepareCrossReferencingExposablesBeforeFinalize`，在保留 `ResolvingCrossRefs` 回调完整性的前提下为空 `loadID` 的 `Verb` / `*_null` 对象分配唯一瞬态 ID 并去重预清冲突；**实机复测推进至 `tick=928,634+` 该报错由 `1 -> 0` 清零**。
  10. **`PLAY-31`（任务借宿者/新入队异族运行期 `ApplyThingSpawn` 入图时客机报 `<Pawn> did not have work settings initialized.`）**：在 `ThingScribeSerializer`（含主机序列化前置初始化、`TryDeserializeThing`、`TryRefreshPawnAllegianceInPlace`）、`TolerantMirrorScribePatches.SanitizePawn` 与 `ClientSyncApplier.ApplyThingSpawn`（`GenSpawn.Spawn` 之前）统一扩展 `ShouldInitializePawnWorkSettings`（覆盖 `Faction.IsPlayer || IsColonist || IsSlaveOfColony || IsColonyMech || IsQuestLodger()`）；**实机在 `tick=928,634` 由客机接取任务动态入图 `GADD`（`MNRace`）与 `克诺蒂`（`Milira_Race`），客机报错由 `3 -> 0` 清零**。
  11. **`PLAY-32`（`ResolvingCrossRefs` 阶段孤立模组 `Verb.ToString()` 访问空 `verbTracker` 抛 `Exception in ToString(): NullReferenceException`）**：在 `ThingScribeSerializer.PrepareCrossReferencingExposablesBeforeFinalize` 为 `verb.verbTracker == null` 的反序列化 `Verb` 预置轻量非空 `new VerbTracker(null!)`，**实机复测报错由 `1 -> 0` 清零**。
  12. **`PLAY-33`（模组如 `SuperSword` 生命维持护盾 Prefix 拦截 `SetDead()` 导致客机 `Corpse.InnerPawn` 残留未死状态并在顶部 `ColonistBar` 渲染无红叉亡灵克隆头像）**：在 `ThingScribeSerializer` 新增 `ForceCorpseInnerPawnDead`，当 `SetDead()` 被模组否决未置 `Dead` 时直接回落写入 `PawnHealthState.Dead`；**4 张成对截图经 `inspect_image` 逐帧核验确认主客机 `ColonistBar` 头像与红叉状态 1:1 严格对齐**。
  13. **`PLAY-34`（战斗模组 `Search and Destroy` / `RunAndGun` 及远端入图副作用在镜像客机触发 `<Pawn> started 10 jobs in one tick` 红错）**：将 `MirrorClientPatches` 既有 `Pawn_JobTracker.StartJob` / `EndCurrentJob` Prefix 升级为 `BlockJobMutationOnMirror_Prefix`（在 `isRunningVisualCompTick || isMirrorLoading || isCurrentGameMirror` 下无条件拦截镜像端一切 `StartJob`/`EndCurrentJob` 调用，包括 `IsApplyingRemote` 期间 `GenSpawn`/`RestUtility` 引发的连环派活副作用，工作态仅经权威 `Scribe` 同步；**0 新增静态补丁，严格维持 `160` 处**，`UniversalChecks 69/69` 全绿，最新部署 SHA-256 `2FF7CAF4300692853F932A1A93332106CDE06E6B2E023DABDFC49D2E2B1B39AA`）；**实机第三章推进至第 25.05 天（`tick=1,502,740`）全程 `hostErr=0, clientErr=0, bugs=0`**。
- **下一阶段续跑锚点（独立 WMI `gabs` 在线会话 `round7_ch3a_hitech.rws` @ `tick=1,391,058`，第 23.18 天）**：三异族主力 **`麻薯`（`Alien_Miho #42073`）** + **`克诺蒂`（`Milira_Race #59492`）** + **`拉比妮娅`（`Ratkin #60847`）** 全员存活，已完成 `15×9` 无迷雾科研大厅 `@(122,102)`、`PatientBedRest=0` 防轻伤卧床停研、南区 `z < 92` 零区域工具防游荡守卫、剔除敌对帝国逃兵任务与 `Search and Destroy` 零打断射击瞄准优化（`Ultrafast` 实测达 `3,469 TPS`），下一轮直接跑通 `--chapter 32` 全科技树 -> 第四、五章 `(150,130)` 8 组件飞船 + 15 天反应堆预热防御 + 客机发射 `Screen_Credits` 通关。

### 2026-12-23 隔离双端实机全量验收回执（`RimCoop.dll` `4A27256B...`）
- **修复与部署**：`FIX-01`（`SectorIntegrityReconciler.cs` 消除 `EntityRetryExhausted` 重载风暴）+ `FIX-03`（`ShortDisconnectReplayService.cs` 消除 `AwaitingVerifyReport` 永久死锁），5 道离线门禁全绿（`run_offline.py` `8/8` `1905 passed`、`--contracts` `97/97`、`--interaction-six AManaOdyssey.dll` `20/20`），源码与部署 SHA-256 均为 `4A27256B6F604A0E9226308E91530319B56087E1B4E421BAFF266FF80E4F9ADF`。
- **销项与报告**：`ARCH-REV-NEW-01` **已销项**（5 类 `KeepComps` 自愈全 ~`2.1s` 收敛，`deltaFallbacks=0`）；`ARCH-REV-NEW-02` **死锁已修复、零重载待续查**（已定位 `seq=2401 ThingRefreshScribe len=949`）；5 节点配对截图经 Python PIL 核对并逐文件删除（残留 `0`）；`RimWorldWin64` 残留 `0`，全局 `ModsConfig.xml` 未变。详单见 `_Work/live-qa-20261223/report.json` 与 `summary.md`；`dual_roundtrip` 与缺包只读实机回归诚实保留待验。
