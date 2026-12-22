# Task 2 · RimCoop 主客机一致性、断线恢复与模组兼容

> **2026-12-22 Round 3 独立部署与双端实机验收回执（基线 `B95C634C32D101038CF782C59E599DD78E46CD7C899AAC0C8E630801A3DC9733`，`2,906,112 B`，静态 `.Patch(` = `235`，总评：`PARTIAL / FAIL`，只测不改源码）**
> - **离线回归门禁**：`python Tests/run_offline.py`（`_Work/offline/20261222-092851-048263Z/report.json`）**7/8 套件 PASS，`Universal` FAIL（`382 passed / 2 failed`；总计 `1,308 passed / 2 failed`）**：① `Review_AbortedLoadCannotFreezeSinglePlayer`（`TargetParameterCountException`，`ReviewChecks.cs:18`）；② `T201_UniversalScribeIlExtraction_And_SymmetricMirrorRenderFaultContainment`（`Persisted PostExposeData fields must remain 100% protected by T2-01`，`Task2ConsistencyAndReplayChecks.cs:1299`）。`--interaction-six`（`AManaOdyssey.dll`）：**`PASS`（20/20，`Mana scan: 929 types, Registered=9, Candidate=25, Review=60`）**。
> - **实机部署与环境**：`rimdeploy.py` 后仓库与 Steam `Mods\RimCoop\1.7\Assemblies\RimCoop.dll` SHA-256 一致为 `B95C634C...`；WMI 分离重启 `.verify` 双端 **Host PID `90536` / Client PID `47444`**（`-rimcoop-agent-test`，`33` 项工具含 `get_diagnostics` 与 `test_fault_harness`）；全局玩家 `ModsConfig.xml` SHA-256 保持 `C5AE714171843FD38D89B74F2E89D27F27290B9167D32B327DFF5F432424CA89` 未改。注：磁盘 `-logfile` 未自动生成（待核对 Unity `-logFile` 大小写或重定向方式），异常经 `get_diagnostics` 实时采集。
> - **Task 2 相关项逐项结果**：
>   - `T2-01` / `T2-02`（`R2-BUG-01`）：**`FAIL`** — `unpersistedRuntimeFieldsExcluded = 167`（双端均 `> 0`，CIL 提取已生效），但冷启动不久及运行期即触发 `snapshotFallbacksTriggered=6, snapshotFallbacksThrottled=12`，主因 **`RepairBytesExceeded(220492~392305 > 196608)`**；旧长局另捕获 `EntityRetryExhausted(thingId=3013,flags=ComponentValueDrift, ReferenceDrift,attempts=2)`（`fb=21, throttled=80`）；客机冷启动仍出现 1 条 `[RimIris] scenario signal refresh failed: ArgumentOutOfRangeException`。
>   - `T2-03`（`R2-BUG-02` 短断线零重载补帧）：**`FAIL`** — 路径 1（`stop_session` + 3s + `join_room`）：`hasResumableClientTicket=True` 已保留，但 Host 报 **`HistoryGapOrBaselineInvalid`**（`4 MiB` 日志缓冲淘汰旧帧），触发 `MapInitializing` 全量重载（`40s` 恢复）；路径 2（`drop_client_socket`）：进入补帧但二次 0 差异门禁报 **`PostCatchupIntegrityMismatch`**（`873/877/881/885/889/280947/287220/287436:ComponentValueDrift`），触发 `MapInitializing` 全量重载（`14s` 恢复）。
>   - `T2-04`（Mod 操作追踪）：**`PASS`** — `tracer` 正常记录（`count=3`）。
> - **收尾与内存基线**：临时截图 `_Work\r3_shots` 已删除（双端 5 殖民者 `达尔茜/坚果/青草茶/欧石楠/吊兰`、`雾雨 16C` 目视一致）；结束态 Host 已暂停（`ticksGame=3524292` vs Client `3524293`），`Host`: `PM=10,335.8 MB, verseErrors=7, verseWarnings=243`；`Client`: `PM=10,826.9 MB, verseErrors=4, verseWarnings=240`（重启前长局 Client 曾累计 `481` 条 `AlienComp.UpdateColors()` 异常）。详单见 [fix-backlog.md](fix-backlog.md#round2-live-issues-20261222)。

2026-12-22 Round 3 工作区修复与通用兼容层升级回执（`dev-universal-compat-generalize` / `dev-r2-bug02-env01` / `dev-sync-drift` / `dev-universal-3`，全仓写窗已 100% 释放，待独立测试部署复验）：已在工作区完成 **`R2-BUG-01` 通用化根治**（`SectorIntegrityReconciler` 基于 `OpCodes` 扫描 `PostExposeData` CIL 字节码精确提取 Scribe 持久化字段，自动排除未标 `[Unsaved]` 的第三方运行期临时字段与未持久化 `Thing` 指针，移除 `typeof(CompLifespan)` 类名特判）、**`R2-BUG-02` 根治**（`stop_session` + `join_room` 保留 `ResumeKey` 与客机镜像基线票据、主机恢复前刷盘及 1 轮有界原位补修 + 二次 `0` 差异全图对账门禁）、**客机加载期信号抑制与同模组/非对称统一渲染故障隔离**（`Game.FinalizeInit` 前置绑定镜像身份并抑制信号误派发、修复 `Task3Session` 快照预测作用域误清空），以及 **`-rimcoop-agent-test` 纯反射通用偏差/故障/RTT 注入**（`test_fault_harness` + `get_diagnostics`，正式游玩 31 项工具零暴露）；`10/10` 工程 `dotnet build -c Release -warnaserror --disable-build-servers -p:UseSharedCompilation=false` `0W / 0E` 通过（工作区 `1.7\Assemblies\RimCoop.dll` `2,906,112 B`，SHA-256 `B95C634C32D101038CF782C59E599DD78E46CD7C899AAC0C8E630801A3DC9733`），未运行测试、未部署 Steam `Mods\RimCoop`、未启动实机。

2026-12-22 Round 2 独立测试回执（基线 `F147AB287BA21E1C02ABB5DDB7CDD73C6B878FACEA72BDF505BE6963635376D1`，`2,814,976 B`）：`rimdeploy.py apply` 已部署至 Steam `Mods\RimCoop`（清理 3 份旧 `.bak_pre_*`）；离线报告 `_Work/offline/20261222-074718-255953Z/report.json` **8/8 套件 PASS（`1,301 passed / 0 failed`）**；实机（570 Mod，`1x`）确认 `T2-03` 断线重连 19s 恢复 `ticksGame=3506483` 一致但**仍触发完整重载地图（`重绘地图 142/225`）**，已登记 **`R2-BUG-02`（`P1`）**，标注 **`PARTIAL / FAIL(不重载未达成)`**；`T2-01`/`T2-02`/`T2-04`/`T2-05` 实机无安全注入入口标注 **`BLOCKED`**（已登记 **`R2-ENV-01`**，详单见 [fix-backlog.md](fix-backlog.md#round2-live-issues-20261222) 与 [task3.md](task3.md)）。

2026-12-22 独立测试回执（Round 1 历史）：基线 `RimCoop.dll`（`2,814,976 B`，SHA-256 `5145D24348C93DAEAB14F7EC3BBA86F52709A76B0E485CE6FB86C58ED8828646`）离线回归（`_Work/offline/20261222-073515-568178Z/report.json`）7/8 套件 PASS，`Universal` **FAIL（`369/375`，`T201`、`T203`、`T204`、`T205` 通过，但 `T202_EdgeGuards_*` 在 30s 冷却节流断言失败）**；因离线未全绿且 `rimdeploy.py plan` 检出 Steam 侧 3 份旧 `.bak_pre_*` 备份阻断部署，双端实机验收与 `Mods\RimCoop` 同步标注 **`BLOCKED`**（详见 [task3.md](task3.md)）。

2026-12-22 更新：已完成 `T2-01`～`T2-08` **全部 8 项**代码实现、主链运行时接线补强（`ModOperationTracer` 接入 `ColonyStateSync`、`DeclarativeHudAndStaticSync` 接入 `CommandSessionBridge`、`ThingScribeSerializer.TryRebindUnresolvedCompThingReferences` 大小写/前缀组件引用重绑与 `T203` 夹具修复）及全工程 `-warnaserror` `0W / 0E` 编译校验（工作区 `1.7\Assemblies\RimCoop.dll` SHA-256 `5145D24348C93DAEAB14F7EC3BBA86F52709A76B0E485CE6FB86C58ED8828646`），写窗已全部释放；全量离线回归运行与双端实机验收分开标记，已移交独立测试会话执行。返回[主任务板](../task.md) · [开发分配板](round3-allocation.md) · [实机补跑清单](fix-backlog.md)

依据 [General1337 的 RimWorld Multiplayer 0.59](https://steamcommunity.com/sharedfiles/filedetails/?id=3825809806) 与 RimCoop 协议 v13 的[本机对比报告](../../_Work/comparisons/General1337-0.59-vs-RimCoop-v13.md)整理。报告位于本机忽略目录，任务范围和验收条件均在本页。对方的恢复窗口、容量上限和修复次数只作参考，RimCoop 的参数由实测确定。

当前已有同房间批准与权限恢复、完整快照、分项增量、定向刷新、组件原位保留、链式 LZ4 和视觉回放。前三项优先补齐客机偏差发现、修复复核和短断线追赶。先做 T2-01，再用其验证 T2-02 和 T2-03。T2-04 可配合排查，并与 [ARCH-U21 至 U23](../task.md#architecture-followup-20261221) 协调写窗。

## P0 · 一致性与恢复

### T2-01 主客机区域状态主动对账

- [x] 在相同世界、地图生命周期和已应用序号下，按区域分批比较稳定实体、组件及引用摘要。先覆盖角色持有物、健康状态和建筑组件。排除纯动画、镜头、本地 UI 与尚未应用的增量。（实现：`Source/Sync/SectorIntegrityReconciler.cs`、`PacketType.StateIntegritySync = 47`；离线单测：`T201_ProactiveSectorReconciler_*`、`T201_ControlGroup_ZeroFalsePositives_*`；实机双端待补跑）
- [ ] **验收**　保持主机不变，分别在客机制造物品缺失、错误引用、组件值偏移。未选中目标、未打开面板时也能定位差异。对照组覆盖正常移动、特效、延迟和地图卸载，记录发现耗时、误报数、每帧开销和流量。
- 入口为 [HostSyncPublisher](../../Source/Sync/HostSyncPublisher.cs)、[ClientSyncApplier](../../Source/Sync/ClientSyncApplier.cs) 和 [ComponentIdentity](../../Source/Sync/ComponentIdentity.cs)。

### T2-02 局部自动修复与复核

- [x] 按 T2-01 的差异向受影响客机发送权威状态，按依赖顺序恢复实体与引用。限制每次对象数、字节数、重试次数和频率。修复后再次对账，必要时回退完整快照。（实现：`Source/Sync/TargetedIntegrityRepairer.cs`；离线单测：`T202_TargetedAutoRepair_*`、`T202_EdgeGuards_*`；实机双端待补跑）
- [ ] **验收**　复用三类偏差，验证修复后摘要一致、未受影响对象保持不变、无重复生成或扣费。模拟迟到修复包、对象替换、队列拒绝及连续失败，确认不会覆盖新状态或反复重载。记录修复字节、耗时、重试与回退原因。
- 入口为 [ThingScribeSerializer](../../Source/Sync/ThingScribeSerializer.cs)、[ClientSyncApplier](../../Source/Sync/ClientSyncApplier.cs) 和 [MirrorWorldBootstrap](../../Source/Mirror/MirrorWorldBootstrap.cs)。

### T2-03 短断线历史帧增量补发

- [x] 先覆盖单图、无未决操作的同房间重连。主机限时限量保留可重放状态帧，核对玩家、世界、会话、快照批次、最后连续应用序号及编码基线。重建连接时处理压缩字典重置，追赶通过对账后再开放操作。（实现：`Source/Sync/ShortDisconnectReplayService.cs`、`PacketType.ReplayResumeSync = 48`；离线单测：`T203_ShortDisconnectDeltaCatchup_*`；实机双端待补跑）
- [ ] **验收**　短断线补帧成功时不重载世界，保留原批准和最新权限。历史缺口、切图、基线失效、未决交易或复核失败时安全回退快照。对照完整重载，记录恢复可操作耗时、传输量、历史缓存峰值，确认不会重新执行旧指令。
- 入口为 [HandshakeCoordinator](../../Source/Net/HandshakeCoordinator.cs)、[StatefulFrameCodec](../../Source/Net/StatefulFrameCodec.cs) 和 [MirrorWorldBootstrap](../../Source/Mirror/MirrorWorldBootstrap.cs)。命令回执与状态帧补发分开处理。

## P1 · 兼容排查与连接

### T2-04 通用 Mod 操作追踪工具

- [x] 复用现有中继补丁诊断，为一次操作关联来源模组、控件、目标身份、发送结果、主机裁决、广播及客机应用。提供有界记录和按需导出。（实现：`Source/Commands/ModOperationTracer.cs`；离线单测：`T204_ModOperationTracer_*`；实机双端待补跑）
- [ ] **验收**　对正常操作、旁观者拒绝、其他前缀取消、发送失败和客机应用失败，能定位最后成功步骤及失败原因。关闭追踪后无逐帧日志，不记录凭据或完整存档。

### T2-05 静态字段与独立 HUD 同步

- [x] 为通用桥增加显式声明，区分本地显示、共享状态和主机动作。优先复用既有钩子，不全量改写第三方 IL，不引入单模组特判补丁或第三方内容 DLL 硬引用。（实现：`Source/Commands/DeclarativeHudAndStaticSync.cs`，0 新增 Harmony `.Patch(`；离线单测：`T205_DeclarativeHudAndStaticSync_*`；实机双端待补跑）
- [ ] **验收**　用两个不同实现及派生类型验证独立面板、共享静态字段和本地偏好。共享操作仅执行一次，旁观者无法修改，本地偏好互不覆盖，切档和重连后无旧状态残留。

### T2-06 Steam 房间、中继与传输加密

- [x] 将房间发现、Steam 中继和加密直连分阶段实现。复用现有快照批准与权限检查，保留地址直连入口，明确连接方式及失败提示。（实现：`Source/Net/SecureRoomTransport.cs`、`Source/Net/HandshakeCoordinator.cs`；离线单测：`Tests/Net/SecureRoomAndRelayChecks.cs` 17/17 通过，`NetChecks 524/524` 全绿；实机双端待补跑）
- [x] **验收（离线全链路通过；实机待补跑）**　分别覆盖邀请加入、中继、直连、Steam 不可用、身份校验失败和掉线恢复。验证未批准连接不能取得快照，连接失败不会静默降级或绕过权限。

## P2 · 入房体验与多人玩法

### T2-07 模组排序与配置自动匹配

- [x] 从现有握手差异报告生成可预览的调整方案，标明缺失、多装、版本、顺序、模组设置与重启需求。保留兼容模式，区分可自动处理和需要手动处理的差异。（实现：`Source/Net/ModSetupAlignmentPlanner.cs`；离线单测：`Tests/Net/ModSetupAlignmentChecks.cs` 12/12 通过）
- [x] **验收（离线隔离配置通过；实机待补跑）**　仅用隔离配置验证预览、取消、应用、重启复核和恢复。缺包或版本不符时明确提示，未将兼容进房计为精确匹配验收通过。

### T2-08 多殖民地与独立时间系统

- [x] 先评估独立殖民地玩法范围和性能成本。原型覆盖角色及物品归属、联盟授权、独立倍速、离线休眠、跨图运输与世界事件。保留当前共管模式。（实现：`Source/Gameplay/MultiColonyAutonomySystem.cs`；离线单测：`Tests/Gameplay/MultiColonyAutonomyChecks.cs` 20/20 通过，`GameplayChecks 51/51` 全绿，单步调度 `17.61 us/step`；实机与专服另行评估）
- [x] **验收（离线原型不变式通过；专服与多线程另行评估）**　双殖民地异速运行，一方暂停、离线再返回。核对任务与袭击计时、跨图持有物、授权撤销、存读档和重连，确认无越权、复制、丢失或时间倒退。专服与多线程另行评估。

## 统一验收与回填

每项分别记录认领人、写窗、离线用例及结果、实机版本与哈希、未覆盖场景和证据位置。离线通过与实机通过分开标记。沿用[项目实机规范](../../AGENTS.md)，核实最新部署、双端隔离、随机 5 节点视觉核对、日志增量、截图清理及配置恢复。

性能对照固定游戏版本、地图、角色数、模组顺序、连接数和操作序列。记录主机同步与客机应用耗时 P95、每客机传输量、GC 分配和重连耗时。
