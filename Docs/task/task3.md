# Task 3 · 小团体联机体验优化

2026-12-21 登记 · 当前仅 T3-01～T3-03，T3-04～T3-06 已移除 · [主任务板](../task.md) · [Task 2](task2.md) · [协同分配板](round3-allocation.md)

> **2026-12-22 Round 3 独立部署与双端实机验收回执（基线 `B95C634C32D101038CF782C59E599DD78E46CD7C899AAC0C8E630801A3DC9733`，`2,906,112 B`，静态 `.Patch(` = `235`，总评：`PARTIAL / FAIL`，只测不改源码）**
> - **离线门禁**：`python Tests/run_offline.py`（`_Work/offline/20261222-092851-048263Z/report.json`）**7/8 PASS，`Universal` FAIL（`382 passed / 2 failed`；总计 `1,308 passed / 2 failed`：`Review_AbortedLoadCannotFreezeSinglePlayer`、`T201_UniversalScribeIlExtraction_And_SymmetricMirrorRenderFaultContainment`）**；`--interaction-six`（`AManaOdyssey.dll`）：**`PASS`（20/20，`Mana scan: 929 types, Registered=9, Candidate=25, Review=60`）**。
> - **实机部署与隔离**：WMI 分离重启 `.verify` 双端 **Host PID `90536` / Client PID `47444`**（`-rimcoop-agent-test`，`33` 项工具含 `get_diagnostics` 与 `test_fault_harness`）；全局 `ModsConfig.xml` SHA-256 保持 `C5AE714171843FD38D89B74F2E89D27F27290B9167D32B327DFF5F432424CA89` 未变；磁盘 `-logfile` 未自动生成（待核对 Unity `-logFile` 大小写或重定向方式），异常经 `get_diagnostics` 采集。
> - **逐项实测结果**：
>   - `R2-BUG-01`：**`FAIL`** — `unpersistedRuntimeFieldsExcluded = 167` 已生效，但触发 `snapshotFallbacksTriggered=6, throttled=12`，主因 `RepairBytesExceeded(220492~392305 > 196608)`；旧长局另捕获 `EntityRetryExhausted(thingId=3013,flags=ComponentValueDrift, ReferenceDrift,attempts=2)`；客机冷启动仍出现 1 条 `[RimIris] scenario signal refresh failed: ArgumentOutOfRangeException`。
>   - `R2-BUG-02`（`T2-03`）：**`FAIL`** — 路径 1（`stop_session` + 3s + `join_room`）：`HistoryGapOrBaselineInvalid`（`4 MiB` 缓冲淘汰旧帧，`40s` 重载）；路径 2（`drop_client_socket`）：`PostCatchupIntegrityMismatch`（`873/877/881/885/889/280947/287220/287436:ComponentValueDrift`，`14s` 重载）。
>   - `T3-01`（5 类客机偏差注入）：**5/5 均完成注入与检测** — `comp_value`（`VoidMonolith 39501`）**`PASS`**（`mismatches+=3, repairs+=1, converged+=1, fb+=0`）；`pawn_inventory` **`PARTIAL`**；`pawn_health` / `comp_ref` / `missing_thing` **`FAIL`**（受全局 `RepairBytesExceeded` 干扰伴随全量回退）。
>   - `T3-02` / `T2-04` / `ARCH-QA-01`：`RTT=0ms`（`2.37s`）与 `RTT=150ms`（`1.27s`）下 `work_and_policy`/`draft`/`move`（含 `queue=True`）/`undraft` 全部 **`PASS`**；`tracer` **`PASS`**（`count=3`）；旁观者权限拦截 **`PASS`**（`Denied by host room permissions`）；双端 `relayRegistered=187, relayMismatchCount=0, relayFailedAttempts=0` **`PASS`**；`slider_candidates` 当前地图 `0` 项（**`BLOCKED`**）。
>   - `T3-03`：`side_effect_guard` **`PASS`**（单次执行不重放、`activeIsolatedFaultCount=1`、`clear_feature_fault` 恢复）；`component_ongui`/`component_update` 钩子可安全布防与解除。
>   - `MO-QA-01..06` / `R2-ENV-02`（`T4-08`）：**`BLOCKED`**（当前存档无 `MO_` 功能建筑；非对称缺包客机待切换隔离 `ModsConfig.xml` 补测）。
> - **视觉、内存与清理**：`_Work\r3_shots` 已物理删除（5 殖民者 `达尔茜/坚果/青草茶/欧石楠/吊兰`、`雾雨 16C` 目视一致）；结束态 Host 已暂停（`3524292` vs `3524293`），`Host`: `PM=10,335.8 MB, verseErrors=7, verseWarnings=243`；`Client`: `PM=10,826.9 MB, verseErrors=4, verseWarnings=240`（重启前长局 Client 累计 `481` 条 `AlienComp.UpdateColors()` 异常）。详单见 [fix-backlog.md](fix-backlog.md#round2-live-issues-20261222)。

> **2026-12-22 Round 2 独立验收回执（基线 `F147AB287BA21E1C02ABB5DDB7CDD73C6B878FACEA72BDF505BE6963635376D1`，`2,814,976 B`）**
> - **部署与离线门禁**：`rimdeploy.py apply` 退出 `0`（`committed`, `files=12`，已清理 3 份旧 `.bak_pre_*`）；仓库与 Steam `Mods\RimCoop\1.7\Assemblies\RimCoop.dll` SHA-256 一致。离线报告 `_Work/offline/20261222-074718-255953Z/report.json`：**8/8 套件 PASS（`1,301 passed / 0 failed`）**，`Task301`～`Task303` 8 项全绿。
> - **双端实机（`.verify`，570 Mod，`coop_safe_latest.rws`，全程仅 `1x (Normal)`）**：
>   - `T3-02`（高频操作预测）：**`PARTIAL`** — 客机 `plan`、`place_blueprint`（`Wall` `[124,116]`）、`create_stockpile`（`zoneId=11`）、`work_and_policy`（`881 Construction=1`）、`draft + move + Shift queue`（1x 3s 双端同步至 `[122,114]`）与旁观者拒绝（`spectatorRejectedCount=8`）均生效；**发现真实缺陷**：客机 `place_blueprint`/`undraft` 后短暂触发镜像重载（`isMirrorWorldLoading=true` / `加载地图`），紧随操作报 `No active game.`/`No active map.`。未覆盖 150ms 延迟对照、双人抢格与 `Gizmo_Slider`（当前殖民者无滑条 gizmo）。
>   - `T3-01`（复用 `T2-01`/`T2-02`）：**`BLOCKED`** — 实机无安全故障注入入口制造客机持有物/组件/引用偏移（离线全绿）。
>   - `T3-03`（自动故障隔离）：**`BLOCKED`** — 实机无异常注入入口验证熔断/试恢复；5 节点截图均无 `!N` 故障角标（离线全绿）。
>   - `T2-03`（短断线增量补帧）：**`PARTIAL / FAIL(不重载未达成)`** — `stop_session` + `join_room` 约 19s 恢复且 `ticksGame=3506483` 双端 1:1，但 `node3_client.jpg` 确认仍执行了完整重载地图（`重绘地图 142/225`）；重连后 `chat`/`ping_map`/`presence` 均同步成功。
>   - `T4-08`：**`BLOCKED`**（当前为同模组 570 Mod 环境）；`ARCH-QA-01`：**`PARTIAL`**（中继与旁观者拒绝通过，跨帧拖动与 `Log status` 待补）。
> - **独立跟踪问题与工作区通用层升级进展（详见 [fix-backlog.md](fix-backlog.md#round2-live-issues-20261222)）**：`R2-BUG-01`（`FIXED_IN_WORKSPACE`，已升级为 `PostExposeData` CIL 持久化字段提取并移除 `CompLifespan` 类名特判）、`R2-BUG-02`（`FIXED_IN_WORKSPACE`，修复 `stop_session` + `join_room` 保留 `ResumeKey`/客机镜像票据，并同时修复 Host `TryGetPredictionScope` `Revision` 校验与 Client `Game_FinalizeInit_Postfix` 误擦除 `Task3Session` 已确认预测作用域两处实机预测闭环缺陷）、`R2-ENV-01`（`FIXED_IN_WORKSPACE`，`-rimcoop-agent-test` 下 `test_fault_harness` 纯反射通用偏差/故障/RTT 注入与 `get_diagnostics` 全量指标）、`R2-ENV-03`（`TOOLING_READY_IN_WORKSPACE`）、`R2-ENV-02`（`OPEN`，待建非对称缺包 `.verify` 客机档）。全仓写窗已 100% 释放，最新工作区 `1.7\Assemblies\RimCoop.dll`（`2,906,112 B`，SHA-256 `B95C634C32D101038CF782C59E599DD78E46CD7C899AAC0C8E630801A3DC9733`）已通过 `10/10` 工程 `-warnaserror` `0W/0E` 编译，待独立测试会话统一部署验收。
> - **视觉、诊断与清理**：5/5 节点成对抓图核验完毕，`.verify\qa_tmp` 已删除（`QA_TMP_EXISTS=False`）；Host `verseErrors` `4->4`（存量 `MO_Grimoire`），Client `verseErrors` `0->2`（`MO_Grimoire_Vertical` + `[RimIris] scenario signal refresh failed`）；无 `-logfile` 启动参数故无磁盘 `launch.log`；`.verify` 进程已停（`0` 残留），双端 `ModsConfig.xml` SHA-256 保持 `91027AA38E02B18E674EDF7F01515CC0326709B7A3C7DB2EA01EDF887ED950FE`。

面向固定好友同时上线、共同经营同一殖民地、同时下线的场景。先解决一局游戏中最影响体验的三个问题，再降低整合包准备成本和下次开档的等待时间。房主迁移、常驻专服和独立殖民地不在本轮范围内。

| 顺序 | 编号 | 玩家可感知的结果 | 与 Task 2 的关系 |
|---|---|---|---|
| 1 | [T3-01 局部状态自愈](#task3-1) | 客机状态出错后自动恢复，尽量不中断联机 | 复用 T2-01、T2-02 的对账与修复，实现和证据只维护一份 |
| 2 | [T3-02 高频操作预测](#task3-2) | 点击或拖动后立即看到反馈，主机裁决后准确收敛 | 依赖 T3-01 的状态校验和纠正 |
| 3 | [T3-03 自动故障隔离](#task3-3) | 单个模组功能出错时，其他功能仍能继续使用 | 结合 T2-04 操作追踪与 T3-01 修复结果 |
| 4 | [T3-04 独立联机模组环境（已移除）](#task3-4) | 不改个人单机配置即可切换固定好友的整合包 | 复用 T2-07 的差异清单与配置匹配 |
| 5 | [T3-05 主机托管模组（已移除）](#task3-5) | 客机未安装部分内容模组时，仍能使用受支持的操作 | 扩展兼容模式，复用 T2-05 的显式声明 |
| 6 | [T3-06 跨会话增量存档（已移除）](#task3-6) | 全员正常退出后，下次开档可复用已验证的数据 | 与 T2-03 短断线补帧分开验收 |

## 共用架构与源码基线

以下保留原始设计对照。当前活动范围仅为 T3-01～T3-03，握手版本为 v14；`IntentResult` 已按 50 注册。`T3-04`～`T3-06` 已移除，不再分配包号。下文的“拟增”属于原设计提案的活历史描述，不代表当前均已实现。

### 现有链路与扩展位置

```text
进房    T3-04 选择环境 → 握手与快照授权 → T3-06 可选块复用 → 原生加载与就绪确认

操作    客机输入 → 本地临时预览 T3-02
               └→ 操作请求（含 T3-05 代理操作） → 主机按权限分派
                  ├ ClientCommand    → HostCommandRouter
                  ├ DesignatorInvoke → UniversalIntentRouter → NativeUniversalExecutors
                  └ ColonyStateAction → ColonyStateSync

回传    主机裁决 → 操作者结清预览或等待权威数据
        世界状态 → HostSyncPublisher.FlushFrame → 各客机队列 → 客机应用器
        抽样检查 → T3-01 比较现场状态 → 定向修复 → 复核
        持续异常 → T3-03 仅隔离故障功能 → 受控试恢复
```

| 边界 | 源码现状 | 设计约束 |
|---|---|---|
| 入房与权限 | [MirrorWorldBootstrap](../../Source/Mirror/MirrorWorldBootstrap.cs#L108) 区分可以发布增量、快照就绪与连接代次。[CommandSessionBridge](../../Source/Commands/CommandSessionBridge.cs#L101) 另查玩家操作权限。 | `CanPublish` 允许加载中积压增量。对账等到 `WorldSnapshotReady` 通过。旁观者可响应主机发出的只读检查，不能据此取得操作权。 |
| 发送与应用 | [RimCoopSession](../../Source/Core/RimCoopSession.cs#L391) 按连接转交消息。[MirrorSyncRuntime](../../Source/Sync/MirrorSyncPatches.cs#L63) 驱动主线程发布与接收。[ClientSyncApplier](../../Source/Sync/ClientSyncApplier.cs#L353) 按包型分派。 | 网络线程只处理有界字节和不可变数据。涉及 Verse 对象、Scribe、窗口和地图的读取与写入均在主线程进行。入队、解码、实际应用、复核通过分别记账。 |
| 作用域与清理 | [CommandSessionBridge.SessionReset](../../Source/Commands/CommandSessionBridge.cs#L61)、[镜像断线与重新认证](../../Source/Sync/MirrorSyncPatches.cs#L110)、[地图和世界切换](../../Source/Mirror/MirrorWorldBootstrap.cs#L733) 有不同生命周期。 | 主机按连接维护进度，身份取自已认证连接。客机用本地连接代次拒绝旧回调。重载同一地图也要废弃旧对象引用。只允许 T3-04 的环境清单和 T3-06 经授权的数据跨局持久化。 |

[CommandSessionBridge](../../Source/Commands/CommandSessionBridge.cs#L115) 分别转交命令、状态和通用意图。上图仅列 T3-02 涉及的三条路径。客机收到世界增量时先走 [TryDeferWorldUpdate](../../Source/Core/RimCoopSession.cs#L418)，加载期间按包型延迟，追赶时由 [ReplayWorldUpdate](../../Source/Core/RimCoopSession.cs#L424) 重新分派。任何新处理器都应只有一个应用入口，不能在接收和重放时各执行一次。

**拟增协议约定。** 当前 [握手版本](../../Source/Net/HandshakeProtocol.cs#L304) 为 v14。首个新增线上消息的发行版统一升级协议并同步更新两端，未协商的旧端按既有版本拒绝流程提示升级。新包同时登记 [PacketType](../../Source/Net/PacketType.cs) 和 [PacketDescriptor](../../Source/Net/PacketDescriptor.cs#L10)，补齐方向、加载期处理、就绪要求、长度上限和异常输入测试。后续在同版能力协商中关闭某项功能时回退原路径。禁止把加载前协商塞进需要镜像就绪的 `CustomModSync`。

| 拟增消息组 | 方向和时机 | 处理规则 |
|---|---|---|
| `StateFence / StateProbe / StateReport / StateRepair / RepairResult` | 主机发检查与校正，客机回报。仅限已就绪连接。 | 每个请求绑定一个客机及检查范围。过期、重复、超预算或跨地图回复丢弃。客机不得指定要主机下发的任意对象。 |
| `IntentResult` | 主机只回发给原操作者。 | 补足指派和设置缺少的裁决信息。已有 `CommandReceipt` 的命令沿用原回执。 |
| `ProxyControls / ProxyInvoke` | 主机按需提供控件，客机提交选择。 | 描述只对当前选择有效。确认前再次检查权限和目标，后续菜单、选点沿用现有远程提示。 |
| `CacheManifest / CacheNeed` | 快照批准且本次传输开始后、镜像就绪前。 | [主机收包入口](../../Source/Core/RimCoopSession.cs#L391) 需在就绪判断前单独接收 `CacheNeed`，仅允许已批准且有当前传输记录的连接。超时或验证失败转完整传输，不能提前开放操作。 |

拟增运行时标识 `Scope = (HostEpoch, SnapshotId, MapId, MapGeneration)`。前两项来自已确认的快照，`MapGeneration` 由主机在地图新建或替换时分配，随地图基线下发。实体再绑定稳定 ID 与本次生成代次，移动不换代，替换、销毁重建必须换代。尚未建立映射或身份不唯一时不修复、不复用旧预览。持久缓存另用世界标识，不能把一次会话的 `HostEpoch` 当作长期房间 ID。

## 第一批 · 局内稳定性与操作响应

<a id="task3-1"></a>
### T3-01 局部状态自愈

**接入位置。** 在 [HostSyncPublisher.FlushFrame](../../Source/Sync/HostSyncPublisher.cs#L944) 的常规发布批次末尾接入拟增 `Sync/RegionAudit.cs`。保留 [引用发布](../../Source/Sync/HostSyncPublisher.SubstatesAndWorld.cs#L72)、实体生成、刷新和子状态的原顺序。生命周期强制排空、加载和切图期间暂停新检查。由 [ClientSyncApplier.HandlePacket](../../Source/Sync/ClientSyncApplier.cs#L353) 分派检查，由拟增 `Sync/TargetedRepair.cs` 复用现有应用器。

**按批次对齐。** v13 没有覆盖所有包的统一应用序号。首版仅在可对账的可靠状态包中携带每客机连续的 `BatchSeq`，每批结束在同一发送队列中放入 `StateFence`，抽样时再附 `StateProbe`，排除允许丢弃的姿态和特效。发送队列拒绝任一相关增量时保留脏标记，不推进该批完成点。重新组装子状态、解析跨对象引用、延迟刷新全部完成后，客机才能推进连续应用序号。首批只纳入能报告实际完成的应用路径。拟将这些路径的应用结果归为 `Applied`、`Deferred`、`Stale`、`Failed`。延迟项完成后再确认，过期项取消对应检查，失败项记录对象键并请求修复。检查包若早于对应批次完成则短暂挂起，若已被更新批次覆盖则返回过期并重新抽样。不得把 `TicksGame`、网络收包序号或 `HandlePacket == true` 当作应用完成。某批无法补齐时放弃该次比较，转定向重建基线。

1. **抽样。** 主机按地图区域轮转，在时间、对象数和字节预算内选取稳定对象。给每个客机发送 `Scope + BatchSeq + ProbeId + 对象键集合 + 投影版本 + 摘要`。客机按同一组键读取实际对象，避免移动跨区造成虚假缺失。没有共同字段的替代对象报告“不适用”，不计为一致。
2. **定位。** 拟增 `Sync/StateProjection.cs`，两端共用确定顺序与编码。对字段名、组件键、持有链和有效引用 ID 排序或按原有语义保序，过滤 [本地 UI 字段](../../Source/Sync/LocalUiScribeFilter.cs#L146)。不直接比较整个存档、进程内哈希或上次收到的 XML。仅对不一致的对象请求分项摘要。
3. **校正。** 主机收到差异后重读受影响对象。若版本已前进，废弃旧检查并重排。否则只向报告差异的客机发送包含 `RepairId`、期望版本和权威内容的校正包。客机先验证全部依赖，再在 `RunAsRemoteApply` 中按下表处理。版本已过期、用户仍在编辑或引用未齐时返回明确状态，不强行覆盖。
4. **复核。** `RepairResult` 只表示应用结果。下一次按实际对象重新计算摘要，匹配才关闭问题。重复 `RepairId` 只回复已记录结果。失败按对象退避，达到预算后请求单客机快照。现有 `ResyncAllReadyPeers` 会影响整房，拟在 [MirrorWorldBootstrap](../../Source/Mirror/MirrorWorldBootstrap.cs#L605) 增加只重置目标连接的入口，复用审批、快照队列、版本校验和就绪流程。连续失败时停止自动重载并提示。

| 首批对象 | 投影内容 | 可复用路径与必须补齐的行为 |
|---|---|---|
| 背包、装备、搬运物 | 持有者链、槽位、物品 ID、Def 与堆叠数 | [库存轮询](../../Source/Sync/HostSyncPublisher.PosesAndVitals.cs#L1030) 走持有者刷新。[PawnInspectSyncMessage](../../Source/Sync/SyncWireCodec.cs#L228) 不含通用背包字段。按持有者定向刷新，先检查物品是否已转移，禁止把缺失持有物直接生成到地面。 |
| 健康与伤员 | Pawn ID、载体、Hediff 加载 ID、部位、双方可稳定复现的状态 | [PublishPawnCorrection](../../Source/Sync/HostSyncPublisher.PosesAndVitals.cs#L1613) 支持 `onlyPeer`，但当前不返回应用结果。[ApplyPawnInspectSync](../../Source/Sync/ClientSyncApplier.EntitiesAndVisuals.cs#L1377) 会跳过缓存相同的 XML。已确认偏差时仅绕过该分项去重，保留窗口基线重算、载体定位和编辑保护，成功后再更新缓存。 |
| 建筑与模组组件 | 建筑 ID、[唯一组件键](../../Source/Sync/ComponentIdentity.cs#L34)、持久字段及深层引用 | 优先 [TryRefreshThingCompInPlace](../../Source/Sync/ThingScribeSerializer.ThingsAndComps.cs#L2332)。需要完整对象时复用 [延迟刷新与实例重查](../../Source/Sync/ClientSyncApplier.EntitiesAndVisuals.cs#L645)。常规刷新找不到对象会尝试生成，旧校正包不得直接走该分支。 |

- [x] 按 [T2-01、T2-02](task2.md#p0--一致性与恢复) 先做区域对账，再针对受影响客机修复并复核。优先覆盖角色持有物、健康状态、建筑组件及其引用。排除纯视觉、本地界面和未应用完的增量。（复用 `SectorIntegrityReconciler` + `TargetedIntegrityRepairer` + `ThingScribeSerializer.TryRebindUnresolvedCompThingReferences`；编译门禁已过，离线运行与双端实机待独立测试会话验收）
- [ ] **验收**　主机保持不变，仅在一台客机制造物品缺失、引用错位和组件值偏移。无需选中目标或手动刷新即可发现并恢复。核对另一台正常客机及无关对象不受影响。记录发现耗时、恢复耗时、流量和误报。连续失败时限频并明确提示回退原因，避免反复重载。

<a id="task3-2"></a>
### T3-02 高频操作预测

**拟增 `Commands/PredictionLedger.cs` 与 `UI/PredictionOverlay.cs`。** 前者只保存请求键、目标、预期显示值、过期时间和裁决状态。后者由 [现有地图界面回调](../../Source/Sync/MirrorSyncPatches.cs#L1254) 绘制地图预览，表格和滑条在各自 UI 读取临时值。禁止把预测对象添加到 `ThingGrid`、区域管理器、任务队列、真实组件或存档。没有安全绘制入口的控件先保留原行为。

| 操作 | 客机入口 | 主机确认方式 |
|---|---|---|
| 建造、挖掘、砍伐、区域 | [EmitDesignatorPayload](../../Source/Commands/UniversalIntentPatches.cs#L1480) 在发送成功后登记原请求序号与目标格。 | [UniversalIntentRouter](../../Source/Commands/UniversalIntentRouter.cs#L151) 的 `Executed` 只说明已分派。[ExecuteDesignator](../../Source/Commands/NativeUniversalExecutors.cs#L742) 会过滤目标且可能提前返回。拟将其内部结果改为拒绝、已提交或部分接受，回传原格索引的紧凑掩码。格子最终效果由蓝图、指派或区域增量确认。 |
| 工作优先级、滑条 | [SendClientStateAction](../../Source/Commands/ColonyStateSync.Broadcast.cs#L324) 拟增加返回已分配序号的重载。[EmitSliderChange](../../Source/Commands/UniversalGizmoSliderSync.cs#L653) 保持拖动合并。 | [HandleColonyStateOnHost](../../Source/Commands/ColonyStateSync.Execution.cs#L46) 的广播可能把序号置零，不能用它关联原请求。主机单发裁决与实际接受值，客户端以权威值替换显示，不能把执行成功后的反向切换当作补偿。 |
| 征召移动 | [MirrorCommandPatches](../../Source/Commands/MirrorCommandPatches.cs#L97) 保留 `TrySend` 返回的序号，只绘制目的地和排队标识。 | 复用 [ClientCommandOutbox.HandlePacket](../../Source/Commands/ClientCommandOutbox.cs#L125) 的最终回执及执行状态。`AwaitingAck` 不是成功。普通下令分支需先检查发送结果，不能沿用无条件 `__result = true`。 |

**状态机。** 请求键为 `Scope + PacketType + 原通道序号`，主机再按认证连接隔离。每个目标和字段只展示最新请求，旧回执只结清自己的记录。`已入队 → 等待裁决 → 等待权威数据 → 移除预览`。若权威数据先到，暂存其版本，收到裁决后一并核对。拒绝只移除被拒项。超时表示结果未知，仅查询或刷新，禁止另发一次操作。撤权、重连或换图立即清除相应预览。主机按请求键短期缓存裁决，重复请求只重发已有裁决。缓存过期后仍须拒绝过旧序号，不能把缓存未命中视作首次调用。

- [x] 按顺序覆盖建筑蓝图预览、挖掘与砍伐指派、区域绘制、工作优先级与滑条、征召移动指示。客机先显示临时反馈，按会话、地图、目标和请求序号关联主机结果。待确认的预览不参与权威对账。（实现：`PredictionLedger`、`HostPredictedIntentLedger`、`Task3Session`、`PredictionOverlay`、`UniversalGizmoSliderSync`、`MirrorCommandPatches`、`RimCoopSettings.EnableActionPrediction`；测试：`Tests/Universal/Task3ExperienceChecks.cs` 8 组回归编译就绪）
- [x] 主机接受后替换预览，拒绝、超时、权限变化、切图或断线时清理对应预览。旧回执不得撤销后续操作。客机不提前生成真实实体、启动任务、扣除物品、结算交易或伤害。（已绑定 `ShortDisconnectReplayService.CurrentHostStateSeq` 与 `ClientSyncApplier` 权威状态回执水位，修复单实体 `TargetThingId >= 0` `Accepted` 空掩码、Shift 排队路点与过期后高水位防重放）
- [ ] **验收**　在低延迟和模拟 150 ms 往返延迟下对照开关前后表现。记录首次可见反馈与最终确认耗时。覆盖两人抢同一格、连续拖动、乱序回执、发送失败和旁观者操作，确认无重复执行、残留蓝图或错误回滚。

<a id="task3-3"></a>
### T3-03 自动故障隔离

**拟增 `Core/FeatureFaultRegistry.cs`。** 由现有边界上报失败，不全局拦截异常。键为 `会话 + 主客角色 + 来源包 + 运行时类型 + 能力 + 操作阶段`，必要时细分到实例。保存首次与最近发生时间、连续次数、累计次数、最近原因、退避截止和恢复结果。容量有界，仅在状态变化或汇总周期打印日志。来源不明确记为未知，拒绝、超时与代码异常分别统计。

| 现有边界 | 拟接入行为 |
|---|---|
| [MirrorClientPatches](../../Source/Core/MirrorClientPatches.cs#L420) 的 Update 与 OnGUI、[ClientAnimationDriver](../../Source/Sync/ClientAnimationDriver.cs#L336) 的视觉回调 | 沿用现有连续 3 次异常阈值作为这几条路径的初值。合并计数来源，不重复累加。各能力独立暂停，冷却后只放行一次无副作用试运行，成功恢复，失败延长退避。 |
| [MapVisualPublisher.Sample](../../Source/Sync/MapVisualRegistry.cs#L253) 与 [MapDrawRelay](../../Source/Sync/MapDrawRelay.cs#L30) | 采样异常已有清空和交还绘制路径。恢复时先发布完整视觉基线再切回，避免原生绘制与回放叠加。不能解析本地资源时显示降级原因。 |
| [UniversalActionRelay](../../Source/Commands/UniversalActionRelay.cs#L912) 与 [主机状态路由](../../Source/Commands/ColonyStateSync.Execution.cs#L46) | 区分调用前失败、进入执行后失败、返回或广播失败。只有确定未执行且语义相同才可换通道。其余冻结该请求并触发 T3-01 复核。交易、物品转移与伤害不得用于自动试运行。 |

[RimCoopStatusHud](../../Source/UI/RimCoopStatusHud.cs#L95) 只展示影响玩家的异常与修复结果，详情由 [LogStatus](../../Source/Core/RimCoopDebugActions.cs#L14) 和 T2-04 按请求键关联。补丁数量匹配与运行成功分别记录。新世界清空会话故障状态，单个玩家掉线只移除该玩家的待处理项。

- [x] 关联来源模组、组件类型、操作和异常次数。复用现有视觉熔断与中继诊断，按受影响功能分别限频、暂停和试恢复。无法确定来源时记录上下文，避免误停整个模组。（实现：`FeatureFaultRegistry` 统一接入 `MirrorClientPatches` Update/OnGUI、`ClientAnimationDriver` 视觉节点 Tick、`MapVisualPublisher.Sample` 完整基线恢复、`ColonyStateSync` `MayHaveExecuted` 防重放及 `RimCoopSettings.EnableFeatureFaultIsolation`）
- [x] 优先尝试局部修复。仅在已有等价通用通道时切换到备用同步或主机执行。无法证明操作是否已生效时禁止自动重放。健康面板展示受影响功能、降级原因、修复次数和恢复结果。（`FeatureFaultOverlay`、`RimCoopStatusHud` `· !N` 指示与 `RimCoopDebugActions.LogStatus` `[RimCoop.Fault]` 诊断输出已接通，消除正常帧 `_changeVersion++` 抖动）
- [ ] **验收**　注入一次性异常、连续渲染异常和主机执行后回执失败。确认无高频堆栈、无二次扣费，其他模组及同模组无关功能继续工作。故障解除后能恢复，切档后不沿用旧隔离状态。

## 第二批（已移除） · 入房与长期存档（以下仅留档，不再认领或执行）

用户请求 `6cf7a3b8-46b1-4459-9699-23d6a868b9fa` 已移除本节 `T3-04`～`T3-06`；旧的 `RoomProfile`、托管代理和缓存协议草稿保留本节原文作为设计留档，不属于当前活动任务。相关未完成代码与运行时接入已从共享源码撤回。

<a id="task3-4"></a>
### T3-04（已移除） 独立联机模组环境

**启动边界。** [ManifestScan](../../Source/Net/ManifestScan.cs#L13) 要求主线程且 `PlayDataLoader.Loaded`，读取已加载程序集的模块标识和实际 Def 摘要。[PackageContentStamp.Measure](../../Source/Net/PackageContentStamp.cs#L12) 还会使用生效的加载目录和包内容。因此在游戏内切换清单无法替换本次进程已经加载的 DLL。采用启动前准备、启动后复核两步设计。

1. **导出与预检。** 拟增 `Net/RoomProfile.cs`，从房主已加载清单生成可分享的版本化数据，包含房间标识、游戏版本、包 ID 与顺序、可选工坊 ID、内容摘要和允许共享的设置。首版用房主导出的清单文件引导第一次启动，后续记住上次选择。没有可信清单时提供普通启动，不假设未运行的游戏已能取得握手数据。
2. **隔离启动。** 拟增独立工具 `Tools/RimCoop.Launcher`，只读核对本地包。以本机生成的配置 ID 定位独立目录，拒绝远端路径和任意启动参数。先把允许的配置写入暂存目录，复核后原子切换当前版本，支持取消和异常退出后恢复。通过独立 `-savedatafolder` 及 [rimcoop-client 启动入口](../../Source/UI/RimCoopMod.cs#L187) 进入游戏。首版隔离配置和排序，Steam 共享包仍会更新，清单记录版本不等于锁定二进制。不得覆盖个人配置或自动执行远端代码。
3. **复核与分流。** 启动后用 [ModManifest.EvaluateCompatibility](../../Source/Net/HandshakeProtocol.cs#L166) 复核实际清单。缺少关键依赖时列出包和版本差异，提示安装或重启。允许代理的差异交给 T3-05。若用户选择退出，恢复启动器自己的上一次有效配置，不修改已安装内容。

测试沿用 [离线运行器的隔离数据目录](../../Tests/run_offline.py#L108) 方式。另测相同包名不同内容、同一工坊包在两次启动间更新、配置暂存中断。只验证配置隔离和差异识别，不将共享 DLL 宣称为多版本共存。

- [ ] 为固定房间保留独立模组清单、顺序、配置及版本信息。入房前展示与房主的差异、缺失项和重启需求，支持从启动入口直接选择目标环境。
- [ ] **验收**　以两个模组顺序和配置不同的房间往返切换，覆盖缺包、取消和异常退出。确认房间之间不串配置，个人单机环境不受影响。测试仅使用项目隔离配置。

<a id="task3-5"></a>
### T3-05（已移除） 主机托管模组

**能力边界。** [HostDefCatalogBuilder](../../Source/Mirror/HostDefCatalogBuilder.cs#L53) 与 [MirrorSurrogateDefRegistry](../../Source/Mirror/MirrorSurrogateDefRegistry.cs#L60) 负责缺失定义的替代。[MirrorXmlSanitizer](../../Source/Mirror/MirrorXmlSanitizer.cs) 清理不安全的缺失引用。这些路径无法为客机创建缺失模组的原始 C# 回调。首版仅代理能稳定识别、可在主机重建并验证的操作。

1. **判定。** 拟增 `Commands/ProxyControlRegistry.cs`。主机基于每位玩家的清单差异、目标、权限和已注册能力，分别标记“本地原生、可代理、只读、需安装”。预览和执行分开判定。相同包版本不符时不默认调用同名方法。原生和代理入口择一显示，禁止重复提交。
2. **描述。** 客机选中已有替代对象时请求描述。主机只返回控件类型、显示文本、禁用原因、合法取值、目标约束和短期 `ControlId`。拟增 `UI/ProxyControlPanel.cs`，只渲染固定控件集合。首版使用本地资源或通用占位图。限长、限数量，按选择和版本失效。
3. **调用。** 客机只回传 `ControlId + 描述版本 + 请求序号 + 类型化输入`。主机将标识绑定到已认证玩家、Scope、目标身份和操作，重新检查可见性、权限、费用及可用性。使用 [RemoteActionContext.Enter](../../Source/Commands/RemoteActionContext.cs#L80) 恢复操作上下文，再走现有 [Gizmo 执行器](../../Source/Commands/NativeUniversalExecutors.cs#L162) 或明确注册的主机动作。不接收客机指定的任意类型、反射方法名或回调。
4. **续接。** [RemotePromptBridge.EnterHostCapture](../../Source/Commands/RemotePromptBridge.cs#L417) 捕获后续菜单、滑条和目标选择，交给 [RemotePromptManager](../../Source/Commands/RemotePromptManager.cs#L261) 按玩家和会话消费。双点选取由主机保存首点并签发下一步，取消或超时释放上下文。只有最终确认可以扣费。已消费请求只返回已知结果，不重新调用。
5. **展示与失效。** [TargetVisualBridge](../../Source/Commands/TargetVisualBridge.cs#L24) 依赖本地提供器，[地图绘制回放](../../Source/Sync/MapDrawRelay.cs#L30) 也依赖客机组件回调和本地资源。缺少程序集时不能保证这两条路径可用。能表达的范围圈、连线等用基础图元展示；无法表达且影响决策的目标选择应禁用，提示需要安装。目标消失、切图、撤权或断线时撤销所有相关令牌。

- [ ] 基于替代 Def、远程提示与视觉回放，为缺少对应模组的客机分别声明可查看、可操作和必须本地安装的能力。先做通用按钮、菜单、滑条与单点或双点目标选择。
- [ ] 客机只接收受支持的界面描述及获准传输的视觉数据。真实回调、权限、目标有效性、费用和结果由主机处理。无法代理的自定义 UI 或资源明确提示依赖，不向客机分发或执行第三方 DLL。
- [ ] **验收**　使用相同模组、客机缺包、版本不符三组对照。验证禁用原因、目标失效、取消、一次性消耗与效果同步。分别记录显示、交互、存读档恢复的覆盖范围。

<a id="task3-6"></a>
### T3-06（已移除） 跨会话增量存档

**缓存层放在快照字节传输与重组之间。** [TryCaptureHostGameSnapshot](../../Source/Mirror/MirrorWorldBootstrap.cs#L390) 仍由主机生成当前权威快照。客机不得对本地镜像重新执行普通存档来制造基线。首版只复用此前已经获准、接收完整并通过校验的原始快照块，正常退出时提交已验证的缓存索引。没有额外的离场快照时，索引只代表上一次已验证快照，不代表最后一刻的游戏状态。

| 阶段 | 现有入口与拟增行为 |
|---|---|
| 授权与目录 | [StartApprovedSnapshot](../../Source/Mirror/MirrorWorldBootstrap.cs#L605) 之后才允许协商。拟增 `Mirror/SnapshotCacheIndex.cs`。以本机信任的房间配置、持久世界标识、存档分支、格式版本和环境指纹分区。首版无法确认世界身份、分支或回滚时禁用复用。主机允许且客机明确启用才落盘，禁止跨房间探测缓存。 |
| 生成清单 | 复用 [SnapshotProtocol](../../Source/Mirror/SnapshotProtocol.cs#L31) 的总长和分块限制，首版使用默认 256 KiB 定长块。主机对本次原始快照生成有序的 `块序号、长度、内容摘要`，携带全量摘要。先按现有顺序发送必要的 Def 目录和 `WorldSnapshotBegin`，再发有界清单。 |
| 请求缺块 | 拟增 `Mirror/CachedSnapshotTransfer.cs`。客机逐块验证本地数据，只返回当前清单内的缺块位图。主机按连接、批次和清单长度验证，继续使用 [SnapshotSender.PumpPaced](../../Source/Mirror/SnapshotTransfer.cs#L77) 的发送预算。协商等待有时限，积压增量继续受 [TryDeferWorldUpdate](../../Source/Mirror/MirrorWorldBootstrap.cs#L895) 的容量限制。 |
| 重组与加载 | [SnapshotReceiver.HandleChunk](../../Source/Mirror/SnapshotTransfer.cs#L211) 要求连续索引，不能直接跳过命中块。拟在接收器前增加顺序合并器，按索引依次交付缓存块或网络块。用原 [HandleEnd](../../Source/Mirror/SnapshotTransfer.cs#L240) 复核总长、块数和整包 SHA-256，再按本次目录清理 XML、加载镜像、重放积压增量、[发送并核验 Ready](../../Source/Mirror/MirrorWorldBootstrap.cs#L1149)。 |
| 失效与回退 | 首次进入或缓存不存在时直接完整传输。损坏、摘要不符、缓存协商超时或版本失效时，废弃暂存和旧传输 ID，重新生成完整快照及对应增量起点。同次加入只尝试一次缓存，防止循环。缓存采用本机用户隔离、容量配额、过期清理及先临时写入再原子提交。缺少安全存储条件时仅走内存路径。 |

本设计首先减少传输字节。主机序列化、客机原生加载和完整性校验仍有成本。定长块若因 XML 插入导致后续块整体错位，先测命中率与主线程开销，再决定是否改分块方式。不得缓存连接密钥、授权结论、命令队列、延迟回调或连接级压缩字典。

- [ ] 经房主授权，在正常结束联机后缓存可复用的镜像数据。下次全员重新启动游戏时核对世界、存档版本、模组环境和内容摘要，再传输变化部分。新会话仍需完成身份、权限和快照授权检查。
- [ ] 缓存缺失、损坏、回滚旧档、切换世界或配置不兼容时回退完整快照。提供缓存大小上限、清理入口和禁用选项。缓存不得作为主机权威存档使用。
- [ ] **验收**　同一长期存档分别执行首次加入、正常退出后再加入、缓存损坏和旧档回滚。对比完整快照的传输量、启动到可操作耗时、磁盘开销和最终一致性，分别报告带宽与加载时间收益。

## 源码回归与交付顺序

首个开发批次先跑只读对账，确认正常镜像没有持续误报，再开放定向修复。预测和故障隔离各有独立开关，关闭后恢复当前权威执行路径。所有新通道优先复用已有引擎钩子和软反射能力，不为特定物品、实体或内容模组新增 Harmony 补丁。

| 任务 | 现有测试入口 | 需要补充的断言 |
|---|---|---|
| T3-01 | [OfflineMirrorLink](../../Tests/Universal/OfflineMirrorLink.cs#L10)、[SyncSplitLifecycleChecks](../../Tests/Universal/SyncSplitLifecycleChecks.cs#L24)、[ComponentReferenceChecks](../../Tests/Universal/ComponentReferenceChecks.cs) | 现有模拟链路主要验证地图子状态，需扩展到两个独立客机队列及角色、建筑包。只破坏一端的现场对象，保留旧 XML 缓存，断言未选中也能发现且只修复该端。 |
| T3-02 | [ReviewChecks](../../Tests/Universal/ReviewChecks.cs#L21)、[CompatM1ToM5Checks](../../Tests/Universal/CompatM1ToM5Checks.cs)、[命令测试](../../Tests/Commands/Program.cs) | 对同一目标连续发 A、B，先收到 B 的状态、再收到 A 的拒绝。还要测多格部分接受和同一请求重复到达。预览不得写入镜像存档。 |
| T3-03 | [MapDrawChecks](../../Tests/Universal/MapDrawChecks.cs)、[MapVisualChecks](../../Tests/Universal/MapVisualChecks.cs)、[通用行为契约](../../Tests/Universal/BehaviorContracts.cs) | 同类型不同能力分别失败和恢复。统计停用前后调用次数、警告频率和恢复后是否重复绘制。模拟执行后抛错，副作用总次数仍为一。 |
| T3-04 | [ContentChecks](../../Tests/Net/ContentChecks.cs)、[握手测试](../../Tests/Net/Program.cs) | 加载前包预检与进程内最终指纹分开断言。模拟两个隔离环境交替启动，确认取消及失败后仍指向原有效配置。 |
| T3-05 | [RelayIdentityChecks](../../Tests/Universal/RelayIdentityChecks.cs)、[CompatBridgeAuditChecks](../../Tests/Universal/CompatBridgeAuditChecks.cs)、[镜像测试](../../Tests/Mirror/Program.cs) | 对象换序或替换、旁观者、过期令牌、双点选取取消、重复确认。真实缺包需用不同进程加载不同程序集验证。 |
| T3-06 | [快照测试](../../Tests/Mirror/Program.cs)、[传输测试](../../Tests/Net/Program.cs) | 全命中、零命中、块交替命中、错误长度、过期批次、加载中积压和损坏回退。对照完整传输逐字节校验重组结果，未完成就绪确认时操作必须被拒绝。 |

新增通用用例在 [Tests/Universal/Program.cs](../../Tests/Universal/Program.cs#L5312) 注册，通过 [Tests/run_offline.py](../../Tests/run_offline.py) 运行相关套件。进程内夹具只能证明所测逻辑，不能代替不同模组环境、真实延迟或跨进程重新启动的验收。每项保留相同存档、相同版本、相同操作序列下的开关对照，分别记录主机与客机耗时和传输量。

## 执行与验收记录

认领时在协同分配板登记文件范围。每项分别记录离线验证、双端实机结果、未覆盖场景及证据位置。共用项引用 Task 2 的记录，避免重复开发。按 [AGENTS.md](../../AGENTS.md) 执行通用钩子约束、部署与哈希核验、双端隔离、随机 5 节点视觉抽检、日志检查及清理。

- **2026-12-22 独立测试与实机验收回执（`qa-independent`，`FAIL / BLOCKED`）**：
  - **基线核验通过**：工作区 `1.7\Assemblies\RimCoop.dll`（`2,814,976 B`，SHA-256 `5145D24348C93DAEAB14F7EC3BBA86F52709A76B0E485CE6FB86C58ED8828646`），离线构建前后一致。
  - **阶段 1 离线回归（`FAIL`，报告 `_Work/offline/20261222-073515-568178Z/report.json`）**：`Command (39)`、`Gameplay (51)`、`Native (6)`、`Mirror (13)`、`Net (545)`、`Sync (257)`、`UiBridgeTools (15)` 共 7 套 `PASS`；`Universal` **FAIL（`369 passed, 6 failed`）**，总计 `1295 passed, 6 failed`。
  - **重点专项结果**：`Task3ExperienceChecks` **`8/8 PASS`**（`Task301`、`Task302_*`、`Task303_*`）、`T201` **`2/2 PASS`**、`T203` `PASS`、`T204` `PASS`、`T205` `PASS`、`Task4CompatibilityChecks` **`6/6 PASS`**；但 `Universal` 存在 6 项失败：`Play06_MirrorModComponentUpdate_FilterFaultCircuitBreakerAndSideEffectGuard`（`Program.cs:2289` 连续 3 次异常未熔断）、`M5_ComponentOnGuiCircuitBreaker_ThreeFaultTripAndReset`（`CompatM1ToM5Checks.cs:743` 连续 3 次异常未熔断）、`T202_EdgeGuards_*`（`Task2ConsistencyAndReplayChecks.cs:678` 30s 冷却内未节流回退）、`EDGE19_GizmoControls_*`（`Edge17To22Checks.cs:134` `SliderGuiState` 构造函数签名缺失）、`EDGE05_DesignationCleanup_*`（`Edge01To16Checks.cs:254` 夹具前置条件失败）、`EDGE02_11_ConfirmDialogs_*`（`Edge01To16Checks.cs:425` `NullReferenceException`）。
  - **阶段 2 部署与双端实机（`BLOCKED`）**：`rimdeploy.py plan` 退出码 `3`（`unresolved`），Steam `Mods\RimCoop\1.7\Assemblies\` 存在 3 份旧备份（`RimCoop.dll.bak_pre_draft_sync`、`RimCoop.dll.bak_pre_giddyup_fix`、`RimCoop.dll.bak_pre_v4_perf_fix`）待核实加入 `retire`，且 Steam 侧 `RimCoop.dll` 仍为旧版（`2,802,688 B`，SHA-256 `0BE1492097438DBC6755B641562F0CC397493DABD9788115240777E0CABFD508`）；另 `.verify` 双端进程（`90956`/`82616`，由 `gabs.exe` `46360` 托管，启动于 `14:30`/`14:31`）仍运行旧 DLL。因离线门禁未全绿且部署计划被阻断，**`T3-01`、`T3-02`、`T3-03`、`T2-01..05`、`T4-08`、`ARCH-QA-01` 双端实机验收、5 节点截图抽检与新版本 `launch.log` 审计均标注 `BLOCKED`**。未修改 `ModsConfig.xml`，未产生临时截图，未触碰 `D:\rimmod\GiantCreatureFramework`。

- **2026-12-22 开发落地与编译门禁回执（`dev-task3`，写窗已全部释放）**：已完成 `T3-01`（复用 `T2-01/T2-02` 并修复组件跨引用重绑）、`T3-02` 高频操作预测、`T3-03` 自动故障隔离及 `Tests/Universal/Task3ExperienceChecks.cs`（8 组回归）的全部代码实现与审查缺陷收口。`Source/RimCoop.csproj` 及 `Tests/` 下全部 9 个测试工程以 `-c Release -warnaserror --disable-build-servers` 编译 **`0W / 0E`**，产物 `1.7\Assemblies\RimCoop.dll`（`2,814,976 B`，SHA-256 `5145D24348C93DAEAB14F7EC3BBA86F52709A76B0E485CE6FB86C58ED8828646`），本轮 0 新增 Harmony `.Patch(`、0 第三方模组 DLL 硬引用。严格遵循开发与测试分离规范，未执行测试套件、未部署 Steam `Mods\RimCoop`、未启动 `RimWorldWin64`；全量离线套件运行与双端实机验收已推送至独立测试 Agent 执行。
