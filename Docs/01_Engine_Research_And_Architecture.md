# RimStream v2：主机权威模拟 + 客机原生镜像世界架构

> 目标版本：`RimWorld 1.7.5028 rev893` / `.NET 10.0`  
> 核心路线：**主机单点权威模拟 + 客机原生镜像世界（Host-Authoritative Mirror World）**  
> 目标：零锁步 Desync、零逐物渲染白名单、**面向大量不同类型 Mod 的通用兼容架构**。

---

## 一、为什么推倒上一轮架构

上一轮探索过两条路线，均已被工程实测证伪或遇到无法扩展的根本瓶颈：

1. **旧 B 路（Waylith 底层渲染指令流 + ImGui 快照流）**：
   - **引擎单例墙**：`RimWorld 1.7` 的 `Game.CurrentMap`、`CameraDriver.CurrentViewRect`、`MapInterface`、`WindowStack` 与 IMGUI 全局状态深度耦合为全局单例，主机无法无副作用地为多客机独立捕获原生画面。
   - **主线程与传输瓶颈**：每帧为每名客机全量搬运 `FinalDrawItem`、`Marshal.Copy` NativeBuffer 并同步 LZ4 压缩，且资产包与实时帧共用单条 TCP FIFO 队列，引发严重队头阻塞。
   - **视觉与交互缺陷**：图集/着色器绑定极易失真（出现白地、棋桌成方块），且瘦客户端无 `Thing`/`Def` 实体数据，原生右键菜单与管理面板无法本地响应。
2. **旧 A 路半成品（`Entry` 界面自建地图窗口 + 逐物白名单 DTO）**：
   - 将实体压缩为手工 DTO 并用 `IsStaticCandidate` / `TryAdd` / `DrawFromDef` 逐类放行（仅限 Core `Graphic_Single`/`Graphic_Multi`），把链接墙、门、树、小人全部拦在门外。
   - 面对创意工坊几万种包含自定义 `Graphic_*`、`ThingComp.PostDraw`、风格与动态状态的 Mod 物品，靠手写白名单逐个扩展是绝对死路。

---

## 二、RimStream v2 核心架构：主机权威镜像世界

### 核心原则

1. **单一模拟权威（主机独占 Tick）**：
   - 只有主机运行 `Verse.TickManager.TickManagerUpdate()` → `DoSingleTick()`。
   - 所有 AI 决策、寻路、战斗伤害、随机数（`Rand`）、天气/事件、故事讲述者以及全部 Mod 的 `Tick()` / `TickRare()` / `TickLong()` **仅在主机执行一次**，从根本上杜绝传统帧同步（Lockstep）的 Desync 问题。
2. **客机原生镜像世界（零逐物白名单，通吃 Mod）**：
   - 客机加载与主机一致的 Mod 列表（握手强校验），接收主机下发的原生世界快照后，直接通过 RimWorld 1.7 原生 `Verse.Game` / `Verse.Map` 实例化并进入正常的 `ProgramState.Playing` 与 `UIRoot_Play`。
   - 客机**拦截并跳过 `TickManager.TickManagerUpdate()`**（以及本地自动存档等模拟写操作），但让 `Game.UpdatePlay()` 中的 `Map.MapUpdate()`（`MapDrawer.DrawMapMesh()`、`DynamicDrawManager.DrawDynamicThings()`、`OverlayDrawer`、`FleckManager`）、`CameraDriver`、`WorldRenderer` 以及 `UIRoot_Play` **100% 原生运行**。
3. **操作全走主机权威 RPC**：
   - 客机在原生 `UIRoot_Play` 中拦截会改写游戏世界的玩家操作入口，将其封装为带 `(HostEpoch, Sequence)` 的语义/通用上下文指令发往主机；主机在主线程验证授权与游戏状态后执行并回传回执，变化经通用增量流广播给所有客机。

---

## 三、多类型 Mod 通用兼容架构（5 大通用支柱，非逐 Mod 适配）

RimStream 必须面对海量不同类型 Mod（武器/装备/建筑/种族/灵能/载具/巨兽/AI/特效/派系/工具），绝不能按 Mod 名称或物品种类逐一硬编码。按架构层分为以下 **5 大通用支柱** 覆盖主流 Mod 形态：

| Mod 类型 | 代表特征 | RimStream v2 通用解决支柱 | 是否需要按 Mod 特判 |
| :--- | :--- | :--- | :--- |
| **1. 内容 / 装备 / 种族 / 建筑 / 植物类** | 新增 `Def`、`Graphic_*`、HAR 种族、服装、家具、多格建筑、链接墙 | **支柱 1（原生 `Scribe` 快照 + `GenSpawn` 通用实体流）**：冷启动与新生成直接走 `IExposable` 序列化 + `CrossRefHandler` 实时 `LoadID` 解析；客机用引擎原生 `MapDrawer`/`PawnRenderer` 渲染 | **零特判** |
| **2. 自定义按钮 / 技能 / 右键 / 指定器类** | 灵能/巨兽/种族技能、载具上下车、Allow Tool、自定义右键菜单与建造工具 | **支柱 2（四大通用玩家意图漏斗转发）**：在 `FloatMenuOption` / `Command` + `Targeter` / `Designator` / 核心管理表基类层拦截，传上下文标识由主机重算并校验执行 | **零特判** |
| **3. 自定义组件状态与战斗特效类** | `ThingComp` 冷却/充能/状态、弹道 `Projectile`、`Fleck`/`Mote`、自定义音效与战斗 | **支柱 3（通用瞬态视觉流 + 焦点/脏标记单实体 `Scribe` 自愈刷新）**：主机捕获 `Fleck`/弹道/`SoundDef` 下发 `VisualEventBatch`；选中或标脏的实体走 `ThingRefreshScribe` 同步全部 `ThingComp` 的 `PostExposeData()` | **零特判**（仅纯内存不存盘动画字段例外） |
| **4. 非确定性 / 异步 / AI / LLM 类** | 如 `RimTalk`、多线程计算、异步外部调用、随机故事生成 | **支柱 4（主机独占模拟）**：异步与非确定性逻辑仅在主机运行，零 Lockstep Desync；结果通过 `PlayLog`/`Thought`/`Letter`/`Mote` 通用流同步至客机 | **零特判** |
| **5. 纯视觉表现组件类** | 身体动态物理（纯渲染）、面部动画、局部平滑插值（如 `PawnTweener`）、骨骼/飘带求解 | **客机纯视觉更新放行**：无世界写副作用的纯绘制/物理表现组件在客机渲染流程正常更新；不改变模拟确定性 | 仅保证不修改世界状态 |
| **6. 深度魔改 UI / 自定义独立系统类** | 约 5–10% 绕过标准漏斗直接改内存的独立 `Window`（如灵能树加点、载具升级/乘员面板、剧情超事件演出） | **支柱 5（薄兼容扩展 API）**：提供 `CustomModSync`（包号 `40`）通道、全局事件/演出广播口与声明式 RPC 注册，允许极小兼容包接入而不改核心 | 仅针对极端深度 UI/系统 |

### 五款代表性基准模组架构对标矩阵（基于本机程序集与源码核查）

Round 2 以以下 5 款高复杂度代表模组作为设计基准与验收试金石：

| 基准模组 | 本机位置 / 依赖基座 | 实查关键机制 | RimStream v2 通用承载与必须满足的架构强化 |
| :--- | :--- | :--- | :--- |
| **1. 灵能扩展（Vanilla Psycasts Expanded）** | 依赖本地已装 `Vanilla Expanded Framework`（`2023507013`，含 `VEF.dll`/`PipeSystem.dll`/`MVCF.dll`；注：VPE 本体需在实测前确认安装） | 基于 VEF 技能框架的主动技能 Gizmo + 目标拾取、持续 `Hediff` 与冷却、独立灵能树/加点界面 | 1. 主动灵能施放通过通用 **`Command` + `Find.Targeter` 的 `GizmoInvoke (34)`** 拦截转发；<br>2. 冷却/`Hediff`/灵能等级状态通过 `ThingRefreshScribe (24)` 同步；<br>3. 灵能树加点/流派解锁这类自定义 `Window` 通过 **`CustomModSync (40)`** 薄扩展口拦截上行 |
| **2. 载具扩展（Vehicle Framework + VVE）** | `3014915404`（`Vehicles.dll`、`AnimationKit.dll`、`SmashTools.PathFinder.dll`）+ `3014906877` / `3302208420` | 载具使用专属 `VehicleDefs`/`SmashTools.PathFinder`（非原版 `Pawn_PathFollower`）、连续坐标与浮点朝向、炮塔旋转、乘员容器与上下车右键、升级界面、`Things_Skyfallers` | **架构强化 A**：高频位姿流（`PawnPoseBatch`）绝不能写死绑定 `Pawn.pather`（`Pawn_PathFollower`），必须改为**通用连续位姿模型**（`ThingId` + `Position` + 连续 `DrawPos` + 连续朝向角 + 可选移动进度），从而原生兼容原版小人、载具与飞行体；上下车走 `FloatMenuInvoke` + `ThingRefreshScribe`，升级面板走 `CustomModSync` |
| **3. 本地巨兽框架（GiantCreatureFramework）** | `D:\rimmod\GiantCreatureFramework`（含 `CompGiantRig`、`GiantRenderSnapshot`、`CompGiantPhaseTransform`、`CompGiantCockpit`、`FlightVehicleLocomotionSystem`、`GiantBossHealthBarHUD`、`GiantVfxSystem`） | 多骨骼/软体鞭运动学（`SkeletalKinematics` / `SoftBodyWhipSolver` / `PawnRenderNode_GiantSkinnedMesh`）、`headingDeg` + `GiantAnimState` 驱动的不可变渲染快照、阶段变身与部位断肢、座舱控制与全屏 Boss 血条 HUD | 1. 通用连续位姿同步 `DrawPos` + `headingDeg`，关键动画态/阶段/部位血量通过 `ThingRefreshScribe` + `VisualEventBatch` 同步；<br>2. **架构强化 B（客机纯视觉更新）**：巨兽多骨骼运动学与纯视觉物理效果在客机渲染端放行更新，不依赖主机逐帧下发骨骼矩阵；<br>3. 巨兽主动技能、变身与座舱控制走 `GizmoInvoke` / `FloatMenuInvoke` |
| **4. 米莉拉种族（Milira Race）** | `3256974620`（`Milira.dll`，含 `AlienRaceSettings`、`AbilityDefs`、`Apparel_Milian`、`MechWeightClassDefs`、`PawnRenderTreeDefs`、`ShaderDefs`） | 自定义外星种族（翼/发/装/基因）、Milian 机械体与浮游单位、太阳结晶能源网络与专属建筑、专属主动技能与派系/事件 | 1. 外观、装备、Milian 机械体与特殊建筑 100% 由 `Scribe` 快照 + `GenSpawn` + 原生 `PawnRenderTree`/`ShaderDefs` 自动还原，零特判；<br>2. 主动技能与机械体编队按钮走 `GizmoInvoke` / `FloatMenuInvoke`；能源与组件状态走 `ThingRefreshScribe` |
| **5. 涅瓦莲种族（Nivarian Race）** | `3624805128` + 本地 `D:\rimmod\涅瓦莲：繁星之路`（含 `Command_Action_Gated`、`CompNivarianTimeStop`、`CompBomberAirStrike`、`Building_SpaceElevator`、`NivarianDialogueOverlayPatch`、`NivarianEndingCUIPatch`、`LumiParticle`、`MoteFlyingItem`） | 门控 `Command_Action_Gated` 技能、空袭/传送/太空电梯跨图交互、局部时停组件、自定义 `LumiParticle` 着色器与 `Mote`、全屏剧情对话与超事件演出界面 | 1. `Command_Action_Gated` 继承 `Command_Action`，直接纳入通用 `GizmoInvoke` + `Targeter`；<br>2. 自定义 `Mote` 与粒子特效走 `GenSpawn` + `VisualEventBatch`；<br>3. **架构强化 C（全局事件/剧情演出广播）**：补齐 `Letter`/`Dialogue`/自定义全屏演出事件的主机到客机广播机制（走 `VisualEventBatch` 或 `CustomModSync`），确保客机能同步看到超事件与剧情演出；时停/空袭状态由主机权威模拟后经 `ThingRefreshScribe` 同步 |

### 支柱 2 详细机制：四大通用玩家意图漏斗（经 1.7 源码核验）

1. **`FloatMenuInvoke`（右键菜单漏斗，包号 `33`）**：
   - 核验 `Verse.FloatMenuOption`（`FloatMenuOption.cs:11-27`）：菜单项的核心回调是 `Action action` 及校验目标 `revalidateClickTarget`。
   - 客机仍由本地镜像 `Map` 原生生成右键菜单供玩家浏览；当玩家点击某项时，拦截其 `action()`，将 `(SelectedPawn/ThingIds, TargetCell, OptionIndex, OptionLabelHash)` 打包为 `FloatMenuInvoke` 发往主机；主机在主线程临时为该玩家生成 `FloatMenuMakerMap.GetOptions`，按语义匹配并校验合法性后执行真实的 `option.action()`。
2. **`GizmoInvoke`（底部按钮与全技能漏斗，包号 `34`）**：
   - 核验 `Verse.Command_Action`（`Command_Action.cs:6-34`）与 `RimWorld.Command_Ability`（`Command_Ability.cs:10-140`）：所有原版与 Mod 的底部按钮和主动技能（含 VEF 技能、载具操作、巨兽技能、米莉拉技能、涅瓦莲 `Command_Action_Gated`）均暴露为 `Command` 实例，交互走 `ProcessInput(Event)` 或启动 `Find.Targeter` 选点。
   - 客机统一拦截 `Command.ProcessInput`（若进入 `Targeter`，则等待玩家选定最终目标格/目标实体后再打包），将 `(SelectedEntityIds, GizmoSignature/Index, TargetCell/TargetThingId)` 发往主机；主机从对应权威实体的 `GetGizmos()` 找到匹配 `Command` 并核验 `!Disabled`，再在主线程执行一次。
3. **`DesignatorInvoke`（建造/区域/指定器漏斗，包号 `35`）**：
   - 核验 `Verse.Designator`（`Designator.cs`）：所有建造、拆除、采矿、砍伐、区域划定与 Mod 自定义工具均继承 `Designator` 并走 `DesignateSingleCell(IntVec3)` / `DesignateMultiCell(IEnumerable<IntVec3>)` / `DesignateThing(Thing)`（以及 `RightClickFloatMenuOptions` 批量指定）。
   - 在 `Designator` 基类统一拦截并转发 `(DesignatorTypeFullName, DefName, StuffDefName, Rot4, Cells/ThingIds)`，主机直接复用对应 `Designator` 校验并生效。
4. **核心管理表漏斗（包号 `30` 扩展）**：
   - 工作优先级、配方账单（`BillStack`）、储存过滤、研究切换、时间暂停/倍速等有限原版全局入口统一走 `ClientCommand` 幂等通道。

---

## 四、协议通道分层（与 `PacketType.cs` 对齐）

| 通道 / 包型 | 传输特性 | 职责说明 |
| :--- | :--- | :--- |
| **Handshake & Keepalive**<br>`Hello (1)` / `Welcome (2)` / `Reject (3)` / `Ping (4)` / `Pong (5)` | 可靠控制面 | 协议版本、游戏版本、活跃 `ModManifest`（包 ID/顺序/指纹）强校验，分配 `HostEpoch` 与 `PeerId`，RTT 探活 |
| **Cold Snapshot**<br>`WorldSnapshotBegin (10)` / `Chunk (11)` / `End (12)` / `Ready (13)` / `DefCatalogSync (14)` | 可靠流 + LZ4 分片 | 复用 `ScribeSaver`/`ScribeLoader` 传输完整初始 `Game`/`Map` 状态 |
| **Generic State & Visual Sync**<br>`TickSync (20)` / `PawnPoseBatch (21)` / `ThingSpawnScribe (22)` / `ThingDespawn (23)` / `ThingRefreshScribe (24)` / `GridDelta (25)` / `DesignationDelta (26)` / `VisualEventBatch (27)` / `InspectRefreshRequest (28)` / `MapSubstateScribe (29)` / `PawnInspectSync (38)` / `MapSubstateChunk (45)` | 有序增量 + 批处理 | 时钟同步、**通用连续位姿**（兼容原版小人/`VehiclePawn`/巨兽）、通用单实体 `Scribe`（含 `LoadID` 跨引用解析）、网格差分、`Fleck`/弹道/音效/信件提示事件与选中实体状态刷新 |
| **Authoritative Actions & Extensions**<br>`ClientCommand (30)` / `CommandReceipt (31)` / `CommandAck (32)` / `FloatMenuInvoke (33)` / `GizmoInvoke (34)` / `DesignatorInvoke (35)` / `TimeControlRequest (36)` / `ColonyStateAction (37)` / `CustomModSync (40)` | 可靠 RPC | `ClientCommand` 使用按连接隔离的累计回执，按操作的地图 ID 执行。通用意图和扩展通道使用独立路由。 |
| **交易与交互**<br>`TradeExecuteRequest (39)` / `WorldEventSync (41)` / `CoopEvent (42)` / `RemotePromptSync (43)` / `TradeResult (44)` | 按通道处理 | 交易按连接和请求序号去重，主机返回结算结果。 |

---

## 五、基于 RimWorld 1.7 源码核验的关键技术约束

1. **客机镜像模式副作用封锁（`Game.cs:660-681`、`Map.cs:1148-1203`）**：
   - `Game.UpdatePlay()` 除 `tickManager.TickManagerUpdate()` 外，还会调用 `World.WorldUpdate()`、`maps[i].MapUpdate()`、`GameComponentUtility.GameComponentUpdate()` 与 `MapComponentUtility.MapComponentUpdate()`。
   - 客机必须跳过 `TickManagerUpdate()`、禁用 `Autosaver`，并确保不触发本地状态写副作用；同时保持 `Map.MapUpdate()` 中的渲染分支（`MapDrawer`、`DynamicDrawManager`、`OverlayDrawer`、`FleckManager`）及无副作用纯视觉组件更新原生运行。
2. **单 `Thing` `Scribe` 的跨引用解析（`CrossRefHandler.cs:75-103`、`Scribe_References.cs`）**：
   - 同步单实体 `Scribe` 片段时，必须保持主客机 `UniqueIDsManager` 与 `thingIDNumber` 一致，并在客机 `CrossRefHandler` 中接入当前镜像世界的实时 `LoadID` 目录，确保 `Faction`、`Pawn`、`Ideo` 等引用准确落地。
3. **战争迷雾（`FogGrid`）与信息边界**：
   - 处于未探索迷雾中的格子在序列化或增量下发时按策略遮罩/过滤，防止未探索内容提前泄露至客机内存。
4. **传输安全上限与大包分流**：
   - `FrameCodec` 压缩载荷前置 `rawLen` 并强制 `MaxRawPayloadBytes = 16 MiB` 上界校验；`StreamHostServer` 默认提供 `IPAddress.Loopback` 安全绑定开关；大快照切片入队不阻塞 `Ping`/`Pong` 与控制包。

---

## 六、防跑偏验证原则（两道真实整图生死门）

吸取上一轮“拿微型夹具和 19×19 样板空转”的教训，Round 2 立下铁律：**禁止面向极小规模样板做全量开发；架构可行性必须直接由真实完整殖民地 + 五款基准模组验证**：

1. **生死门 1（M2 垂直切片 — 真实殖民地 + 基准 Mod 冷加入）**：
   - 使用包含墙、门、家具、植物、小人及基准 Mod（首批至少带米莉拉/涅瓦莲/GCF 或 VEF/载具实体）的真实完整殖民地存档；
   - 主机原生 `Scribe` 快照下发客机，客机载入镜像 `Game` 并停 `TickManagerUpdate`；
   - 验收：无红字报错进图，全图自由移动原版镜头，所有原版与 Mod 建筑/装备/种族/载具/巨兽原生正确显示。
2. **生死门 2（M3 + M4 垂直切片 — 通用连续位姿 + 通用增量与意图漏斗）**：
   - 在同一真实完整殖民地内，主机推进运行让小人/载具/巨兽移动、生成新蓝图/墙/物品并触发技能或特效；
   - 验收：客机通过通用连续位姿流 + `ThingSpawnScribe`（含跨引用）+ `VisualEventBatch` 实时同步且不写任何物品白名单；客机通过 `FloatMenuInvoke` / `GizmoInvoke` / `DesignatorInvoke` 或 `ClientCommand` 操作小人与 Mod 技能/载具，主机权威执行一次且双端结果一致。
