# RimStream 同步性能与一致性审查

[返回主任务表](../task.md) · 2026-12-12 · RimWorld 1.7.5028 rev893

PERF-01 至 PERF-14 全部 14 项均已完成代码实现与离线验证（待双端实机验收）；SYNC-QA-01 已恢复独立编译。优先保护主机权威状态、对象身份、跨图依赖和同房间重连。复用已有通用入口，不为单个实体或 Mod 加补丁。按项目 [AGENTS.md](../../AGENTS.md) 执行实机部署、隔离、日志和截图核验。

## 第一轮 · 世界状态和常驻同步

### PERF-01 · P0 · 分开处理移动与结构变化 · 已实施（离线验绿，待双端实机验收）

- [移动检查](../../Source/Sync/HostSyncPublisher.cs#L1150) 在持续移动时每秒标脏一次，停下后再补一次。[核心状态轮询](../../Source/Sync/HostSyncPublisher.cs#L1278) 每 150 ms 还会检查世界对象的 ID 和地块。两条入口原先都会经 [NotifyMapSubstateDirty](../../Source/Sync/HostSyncPublisher.cs#L338) 连带标脏整个世界角色表。
- **2026-12-12 实施回执（`dev-perf-batch3`，DLL SHA-256 `0ACB19F02732E3D9123CD0630B3A24A43DE96BD676751E5C4BC1657D2BB0F453`）**：
  - 在 `HostSyncPublisher` 中拆分结构签名 `ComputeWorldObjectsStructureSignature`（对象总数、ID、defName、Faction、远行队成员列表）与移动签名 `ComputeWorldObjectsMovementSignature`（地块、移动态、寻路目标/下一格/剩余耗费、`traveledPct`）；
  - 持续移动且结构未变时，通过复用 `MapSubstateKind.WorldObjects` 通道发送紧凑前缀包 `WORLDMOVE:`（`TryBuildWorldObjectMovePayload`，去重哈希 `_lastWorldObjectsMovePayloadHash`），不再标脏 `WorldPawns`、不再全量 Scribe `WorldObjectsHolder`；停下到达、结构变化、强制重同步或遇到未识别的第三方自定义寻路器时自动回退至完整 `WorldPawns + WorldObjects` Scribe 校正；
  - 客机 `ClientSyncApplier.TryApplyWorldObjectMovePayload` 按对象 ID 原地更新地块与寻路器/运输舱进度，不替换容器且不触发活体跨引用缓存失效。离线单测 `PERF-01` 通过；待双端实机同档对照静止/移动/停下/拆并/跨图/重连验收。

### PERF-02 · P0 · 子状态超限与发送失败恢复 · 已实施（离线验绿，待双端实机验收）

[编码器](../../Source/Sync/SyncWireCodec.cs#L563) 在压缩前限制 XML 为 2 MiB。[发布器](../../Source/Sync/HostSyncPublisher.cs#L1550) 在编码前删除待发项，并提前写入去重哈希和发送时间。单个超限包可能中断本帧发布，后续相同内容也可能被去重。应在可靠入队后提交相应基线，失败保留重试或明确转入分块、重同步。覆盖上限前后 1 字节、同内容重试、慢客机与正常客机并存、重连和后续消息继续送达。

- **2026-12-12 实施回执（`dev-perf-p0`，DLL SHA-256 `AF7B1E6F1A91D7D8A19C7FED6D1E317419986A1899E667838A75ACF870841117`）**：在 `HostSyncPublisher` 新增 `BroadcastCount(...)` 返回成功入队客机数；`FlushMapSubstates` 与 `FlushThingRefreshes` 改为编码并确认 `sent > 0` 后才提交 `_lastSubstateHash` / `_lastSubstateSentMs` / `_lastRefreshHash`；若全部客机拒收（`sent == 0`），自动回填 `_pendingMapSubstates` 以便下帧重试且不污染去重哈希与冷却；若编码超限抛异常，递增 `SubstatesEncodeFailed`、仅记录冷却时间不污染哈希并继续发布其余子状态。离线单测 `Perf02_SubstateCommitAfterSend_DoesNotPoisonHashOnSendFailure` 通过。

### PERF-03 · P1 · 减少跨地图引用索引重建 · 已实施（离线验绿，待双端实机验收）

[刷新成功后](../../Source/Sync/ThingScribeSerializer.cs#L2725)，WorldPawns、WorldObjectsHolder 及各管理容器原先会让整个活体引用缓存失效，下次确有引用需求时会重扫所有地图和持有物。

- **2026-12-12 实施回执（`dev-perf-batch3`，DLL SHA-256 `0ACB19F02732E3D9123CD0630B3A24A43DE96BD676751E5C4BC1657D2BB0F453`）**：
  - 结合 `PERF-01` 消除纯移动时的 `WorldObjectsHolder` 替换；
  - 在 `ThingScribeSerializer` 新增按域索引记录 `CachedLiveDomainKeys` 与增量分域刷新 `TryRefreshLiveCrossRefDomainInPlace`（覆盖 `WorldPawns`、`WorldObjectsHolder`、`ZoneManager`、`AreaManager`、`FactionManager`、`IdeoManager`、`QuestManager`、`LetterStack`、`LordManager`、`TransportShipManager`、`PassingShipManager`），仅剔除该域旧键（保护已生成在地图上的 `Thing`）并原地重索引该域新对象与持有物树，避免重扫全部地图 `listerThings.AllThings`；
  - 新增 `LiveCrossRefDomainRefreshCount` 独立计数，保留零需求快速返回与缺失时全量重建兜底。离线单测 `PERF-03` 与 `_Work/world-substate-probe/Probe.csproj cache` 复测通过（热命中中位 `0.004 ms`、`0` 重建；主动失效重建 `3.011 ms`）。

### 第一轮离线基线

初测 DLL SHA-256 为 `DA6364E11CCF41B71284D66A635CB41A8F9F56C2D741D577DA88C33A0E3F9683`。从项目隔离环境的三份 200 Mod 测试档提取世界角色表 XML，去排版空白并换成 RimStreamExposable 根节点。用该版本的 SyncWireCodec 和 StatefulFrameCodec 做冷启动编解码，核对字符串回读一致。

| 测试档 tick | 世界角色数 | XML 字节 | 压缩帧字节 |
|---:|---:|---:|---:|
| 258,200 | 41 | 636,544 | 81,976 |
| 1,104,910 | 65 | 1,023,166 | 143,947 |
| 1,478,000 | 69 | 1,093,065 | 153,299 |

最后一档模拟一名角色年龄增加 1 tick，整表哈希改变。预热 6 次后测 40 次，整表与单角色样本的 DOM 加载和清洗中位分别为 32.927 / 0.307 ms，分配 6.43 / 0.19 MB。整表占编码上限 52.1%，人工重复内容到 2,186,089 字节时复现编码异常。另以单图 25,773 个简单 Thing 做真实 Scribe 引用恢复，热缓存中位 0.006 ms，主动失效后 3.498 ms，每次校验目标身份。

单角色样本仅用于比较工作量。以上数据不含完整游戏对象加载、模组回调和网络排队，不能直接外推 FPS。原始输出及探针保存在本机忽略目录 `_Work/world-substate-probe/`，可从仓库根目录运行 `dotnet run --project _Work/world-substate-probe/Probe.csproj -c Release`，初测退出码为 0。复测须记录当次 DLL 哈希及测试档 tick。

### PERF-04 至 PERF-06 · 主机重复工作

| 编号 | 证据与改进 | 验收 |
|---|---|---|
| PERF-04 · P1（已实施，离线验绿） | [扫描器](../../Source/Sync/HostSyncPublisher.cs#L1750) 在检测到变更后缓存同 tick / 同位姿 / 同堆叠的 XML 与哈希，[刷新器](../../Source/Sync/HostSyncPublisher.cs#L1041) 校验版本一致后直接复用（`DirtyScanXmlReused`）；外部 `NotifyThingRefreshed` / `NotifyThingDespawned` 立即失效缓存。 | 探针复测（`543DAA2C...`）：单次变更 `dirty scan saves=1, subsequent refresh saves=0, sent=1/1`（整改前为 `1 + 1`）；单测 `Perf04_Perf12_DirtyScanXmlReuse_AndInspectSerializeCache` 通过。 |
| PERF-05 · P1（已实施，离线验绿） | [研究同步](../../Source/Sync/HostSyncPublisher.cs#L1415) 拆分结构签名 `ComputeResearchStructuralSignature`（引力引擎勘察、完成态跃迁、科技蓝图、异常知识）与浮点进度增量 `TryBuildResearchDeltaPayload`（复用 `MapSubstateKind.Research` 发送紧凑 `RESDELTA:` 按位精确负载），并配合 15 s 低频全量 Scribe 校正；客机 `ClientSyncApplier.TryApplyResearchDeltaPayload` 原地写入 `currentProj` 与变更项进度，项目完成/结构变动/超时/强制同步时自动走全量 Scribe 保留模组扩展字段。 | 离线单测 `PERF-05` 验证单项目进度位精确回传与项目完成触发结构签名变化全通过；待双端实机测持续研究/切换/完成/蓝图/异常知识。 |
| PERF-06 · P2（已实施，离线验绿） | [空闲移动检查](../../Source/Sync/HostSyncPublisher.cs#L996) 拆分 `_lastWorldObjectsCheckMs` 与 `_lastWorldObjectsPulseMs`，并增加 `WorldObjectMoveChecks` 计数与 `Find.World?.worldObjects` 空保护，空闲无移动时稳定节流为 1 Hz。 | 离线单测 `Perf06_CheckMovingWorldObjects_ThrottlesIdleScanToOneHz` 通过；待双端实机核验移动开始/结束与最终状态。 |

## 第二轮 · 批量操作、多人负载与重同步

本轮依据工作区和部署目录 SHA-256 均为 `D40E2973EC2FA5B5BDCA475BAAE12D84ADADA20EDEA0DF3398510674D3326B0F` 的 DLL。探针启动时核对实际加载的 DLL 与工作区一致。内存中构造 Game、Map、简单实体和发送队列，调用该 DLL 的发布、编解码及应用方法。未连接真实客户端，未测双端帧率。时间对照采用同一进程，预热 4 次后测 25 次。压力输入用于暴露边界，不能据此判断实局发生频率。

| 本机复现命令（仓库根目录） | 退出码 | 结果文件 |
|---|---:|---|
| `dotnet run --project _Work/sync-audit-1212/Probe.csproj -c Release` | 0 | `_Work/sync-audit-1212/results.txt` |
| `dotnet run --project _Work/world-substate-probe/Probe.csproj -c Release` | 0 | `_Work/sync-audit-1212/world-recheck.txt` |

两个探针均位于本机 Git 忽略目录。第一轮同档复测仍为 1,093,065 字节 XML、153,299 字节压缩帧。新版整表与单角色样本的 DOM 加载和清洗中位分别为 29.887 / 0.282 ms，引用热命中与失效重建为 0.007 / 3.349 ms。PERF-04 另用一个自定义 Thing 验证，一次变更在扫描和随后刷新阶段各调用一次保存。

### PERF-07 · P0 · 可靠增量在编码前被截断 · 已实施（离线验绿，待双端实机验收）

[指令协议](../../Source/Commands/UniversalIntentProtocol.cs#L69) 允许 2,048 格，[主机执行器](../../Source/Commands/NativeUniversalExecutors.cs#L565) 可一次执行多格操作。[发布队列](../../Source/Sync/HostSyncPublisher.cs#L185) 用批大小或固定容量拒收后续记录，[指派发送](../../Source/Sync/HostSyncPublisher.cs#L1721) 只排空已有项。TCP 可靠发送无法恢复入队前丢失的记录。

| 独立输入，期间无发布 | 整改前（`D40E2973...`） | 整改后（`AF7B1E6F...`） |
|---|---|---|
| 40×40 共 1,600 条逐格指派 | 连续排空两次并解码，仅 1 帧、1,024 条，少 576 条 | 2 帧（`1024 + 576`），序列化 1,600 条，缺失 **0** |
| 生成、刷新、移除各 1,600 个不同 ID | 各队列分别保留 512、512、1,024 项，`SpawnsSkipped=0` | 各保留 **1,600 / 1,600 / 1,600** 项，`SpawnsSkipped=0` |
| 300×300 共 90,000 个不同格的雾变化 | 排队 65,536 项 | 保留 **90,000** 项 |
| 1,024 个格的积雪各写 64 次，再写一个屋顶 | 65,536 项只有 1,024 个不同键，后到的屋顶未入队 | 合并为 **1,025** 项（1,024 积雪末值 + 1 屋顶），屋顶完整保留 |

将单包上限和待发容量分开（`MaxPendingSpawns/Refreshes=8192`、`MaxPendingDespawns/DesignationsPerMap=16384`、`MaxPendingGridDeltasPerMap=131072`）；对可覆盖网格类（`Snow`/`Fog`/`Roof`）按 `(X, Z, Kind)` 原地合并为末值，`Terrain`/`Foundation` 严格保序；`FlushDesignationDeltas` 按 `SyncWireCodec.MaxDesignationsPerBatch` 分片发送；补充 `ReliableQueueOverflows` 与各队列丢弃计数及限频告警。离线单测 `Perf07_ReliableQueues_GridCoalescing_AndDesignationSlicing` 与 `_Work/sync-audit-1212` 探针复测全通过。

### PERF-08 · P0 · 慢客机错过最后一次状态变化 · 已实施（离线验绿，待双端实机验收）

[位姿发布](../../Source/Sync/HostSyncPublisher.cs#L554) 保留共享采集结果 `_lastPawnPoses`，新增按客机/地图维度追踪 `_peerMissedPosePawns` 及 `PoseSendSucceeded` / `PoseSendDropped` 计数：某客机低优先级队列满导致拒收时记录其漏发角色 ID（且本帧不再重复编码发给同一拥塞客机），离线角色或断线客机自动清理；队列排空后即便角色完全静止，下次位姿周期自动向该客机补发最新末态，不向正常客机重复广播。

- **探针复测对比（`AF7B1E6F...`）**：慢客机队列积压 32 帧时 `peer1 accepted=1, peer2 accepted=0`；排空后连续 300 次静止位姿发布：`peer1 frames=0, peer2 frames=1`（整改前为 `0`，末态永久丢失）。离线单测 `Perf08_FlushPawnPoses_SlowPeerRecoversFinalStationaryPose` 通过。

### PERF-09 · P0 · 本地编辑保护期吞掉主机更新 · 已实施（离线验绿，待双端实机验收）

[客机应用入口](../../Source/Sync/ClientSyncApplier.cs#L812) 在 350 ms 保护期内不再直接丢弃 `ThingRefreshScribe`，而是按 `ThingId` 合并缓存最新权威消息及目标引用身份（`_deferredSuppressedRefreshes`），新增 `RefreshesDeferred` / `RefreshesDeferredApplied` / `RefreshesDeferredDiscarded` 计数；保护期结束或主动 `ClearInspectSuppression` 时，由 `TickUiMaintenance`（即使 `_resourceCounterDirty == false` 且已取消选择）与 `TickInspectRefresh` 校验对象仍存活且 `ReferenceEquals` 身份一致后自动补刷；若期间收到 `ApplyThingDespawn` 或 `ApplyThingSpawn` 则立即丢弃旧缓存，避免旧包覆盖新状态。

- **探针复测对比（`AF7B1E6F...`）**：本地值 11、权威值 97，保护期内保持 11，等待 385 ms 并执行 `TickUiMaintenance` 后自动更新为 **97**（整改前仍为 11）。离线单测 `Perf09_ClientSyncApplier_DefersSuppressedRefreshAndAppliesOnExpiry` 通过。

### PERF-10 · P1 · 批量物体查找重复扫描地图 · 已实施（离线验绿，待双端实机验收）

[EntityLookup.PopulateThingIndex](../../Source/Core/EntityLookup.cs#L53) 新增可复用的单图索引填充接口（含 `Building_HoldingPlatform.HeldPawn` 回退）；[ClientSyncApplier.ApplyDesignationDeltaBatch](../../Source/Sync/ClientSyncApplier.cs#L953) 在批次包含 `>= 4` 个物体目标指派时复用一次 `DesignationThingIndexScratch` 字典做 O(1) 查找并在 `finally` 清空，小批次保持单次查找不建整表。离线单测 `Perf10_EntityLookup_PopulateThingIndex_MatchesLinearLookup` 通过。

### PERF-11 · P1 · 单次调用预算被当作整帧预算 · 已实施（离线验绿，待双端实机验收）

[RequestImmediateFlush](../../Source/Sync/HostSyncPublisher.cs#L511) 与 [ScanModThingsForDirtyState](../../Source/Sync/HostSyncPublisher.cs#L1750) 改为共享 16 ms 单帧窗口内的 12 实体与 1 ms 时间预算（`_dirtyScanFrameWindowMs` / `_dirtyScanFrameEvaluated` / `_dirtyScanFrameElapsedMs`），并对连续同 tick 立即刷新节流强制位姿采集（`_lastImmediatePoseHostTick` / `_lastImmediatePoseFlushMs`），同时保持生命周期事件按序立即发出。

- **探针复测对比（`543DAA2C...`）**：连续 32 次 `RequestImmediateFlush`：`evaluated=12, saves=12, pose reads=1, elapsed_ms=0.365`（整改前 `evaluated=384, saves=384, pose reads=32, elapsed_ms=7.205`）。单测 `Perf11_RequestImmediateFlush_SharesSingleFrameBudgetAndPoseThrottle` 通过。

### PERF-12 · P1 · 多人查看同一对象重复保存 · 已实施（离线验绿，待双端实机验收）

[HandleInspectRefreshRequest](../../Source/Sync/HostSyncPublisher.cs#L440) 为非角色实体增加按 `(MapId, ThingId)` 索引的同 tick / 50 ms 序列化缓存（校验位置、朝向与堆叠数一致，`NotifyThingRefreshed` / `NotifyThingDespawned` 自动失效），命中时复用 XML（`InspectSerializeCacheHits`）同时按客机独立发送增量 Def 目录与回复。

- **探针复测对比（`543DAA2C...`）**：24 对并发请求 `ExposeData(Saving) calls=1, peer response counts=24/24`（整改前 `48` 次）。单测 `Perf04_Perf12_DirtyScanXmlReuse_AndInspectSerializeCache` 通过。

### PERF-13 · P1 · 快照加载时积压位于回放限额之前 · 已实施（离线验绿，待双端实机验收）

[StreamClientConnection.Receive](../../Source/Net/StreamTransport.cs#L535) 新增客户端接收队列有界限制（`MaxClientInboxPackets=4096`、`MaxClientInboxBytes=32 MiB`）与字节计数（`InboxBytes` / `InboxDroppedLowPriority` / `InboxOverflowed`）：控制帧与快照帧始终放行；达上限后可丢弃包（`TickSync` / `PawnPoseBatch` / `VisualEventBatch`）直接丢弃，可靠增量置位 `InboxOverflowed` 停止无界增长，`TryDequeue` 与重连新代次同步归还/清零计数。

- **探针复测对比（`543DAA2C...`）**：4,352 × 8 KiB 未消费输入 `retained=4096, payload_MiB=32.00`（整改前 `4352 / 34.00 MiB`）。单测 `Perf13_ClientTransportInbox_BoundsUnpumpedBackpressure` 通过。

### PERF-14 · P1 · 同时重同步时重复生成快照、重复推进所有连接 · 已实施（离线验绿，待双端实机验收）

[SnapshotSender.QueueSnapshot](../../Source/Mirror/SnapshotTransfer.cs#L51) 新增预计算 SHA-256 重载避免多客机重复哈希；[MirrorWorldBootstrap.QueueSharedSnapshotForPeers](../../Source/Mirror/MirrorWorldBootstrap.cs#L366) 让 `ExecuteResyncAllReadyPeers` 与 `ApproveAllPendingPeers` 共享一次主机状态刷出、一次全量快照导出与一次 SHA-256 计算，全部客机独立完成兼容目录与排队后再统一调用一次 `PumpTransfers()`（4/8 客机入队阶段分块均匀为每端 4 块）。单测 `Perf14_SnapshotSender_ReusesPrecomputedSha256AndPumpsOnce` 通过。

## SYNC-QA-01 · 已修复 · 恢复独立同步测试编译

2026-12-12 通用兼容性修复后，SyncChecks 226 项和 UniversalChecks 77 项通过，详见[主任务表](../task.md)。以下保留修复前的复现记录。

使用仅含源码与工程配置的本机隔离副本，在 `_Work/sync-audit-1212/snapshot` 对各工程执行 `dotnet build <工程路径> -c Release -v quiet -p:NuGetAudit=false`。主项目、RimUiAutomation.BridgeTools 和 7 个检查工程退出 0。SyncChecks 退出 1。原工作区执行 `dotnet build Tests/Sync/SyncChecks.csproj -c Release --artifacts-path _Work/sync-audit-1212/builds -v quiet` 同样退出 1。以上为构建结果，未执行这些工程内的测试用例。

[SyncChecks.csproj](../../Tests/Sync/SyncChecks.csproj#L13) 直接编入序列化器，未引入 ClientSyncApplier。[ThingScribeSerializer](../../Source/Sync/ThingScribeSerializer.cs#L916) 第 916、1047、2923、2937 行调用 ClientSyncApplier.EnsurePlayerPawnWorkSettingsInitialized，触发 4 个 CS0103。建议将无网络依赖的角色初始化逻辑抽到两侧可用的共享位置，避免测试桩掩盖生产行为。验收重新构建并执行 SyncChecks、UniversalChecks，保留转派系和新生角色工作设置的回归测试。
