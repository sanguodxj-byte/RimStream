# RimStream 架构审查、字节码静态分析与通用层/实机任务单

- 文档定位：架构审查与字节码静态分析交付物；明确区分“已落盘待测试专员实机验收项（U1-U6）”、“下一波通用层深度收敛项（ARCH-U7 至 ARCH-U9）”与“六大标杆 Mod 体系字节码边界对表（MOD-01 至 MOD-06）”。
- 职责边界：架构审查与静态代码分析不启动双开游戏实例、不触碰 Steam `RimWorld\Mods` 部署目录；全部双机实机回归与 Mod 盲测统一交由测试专员通过真 UI 工具（`rimworld_*` + `rimui/*`）执行。
- 当前终审全闭环基线：`D:\rimmod\RimStream\1.7\Assemblies\RimStream.dll`（Release `-warnaserror` 0 警告 / 0 错误，`1,033,216 B`，SHA-256 `F9C102402170FD8DD656D9C71E3EBCF76AF01CC3D40382D176D33AAA7E3FA6BF`；全 8 套离线单测 **778 / 778 全绿**，含 `SyncChecks 197/197`、`UniversalChecks 43/43`、`CommandChecks 32/32`、`NetChecks 452/452`、`GameplayChecks 31/31`、`MirrorChecks 11/11`、`NativeChecks 6/6`、`UiBridgeToolsChecks 6/6`；双槽位实机验收 `Q1`–`Q6`、`FIX-C01`–`FIX-C16`、`FIX-T01`–`FIX-T11`、`BLK-01`–`BLK-02` 已全部 `Host=0 Client=0` 闭环）。

## 一、测试专员实机验收任务：U1-U6 新增通用层真 UI 矩阵（UL-09 至 UL-14）

测试专员在完成当前基线阶段后，请先将工作区 `1.7\Assemblies\RimStream.dll`（SHA-256 `3F61DD820AA3F9408B2CD33A4A7E050AC0B7A92AE5A869FAE8C6C1D8BFA96C6D`）同步至 `D:\Steam\steamapps\common\RimWorld\Mods\RimStream\1.7\Assemblies\RimStream.dll`，并严格使用 `rimui/*` 与 `rimworld_*` 真实 UI 链路（禁止 `Probe` 直调）补测以下 6 项新增通用层能力：

| 任务编号 | 对应通用层模块 | 核心源码落点 | 真 UI 触发步骤（`rimworld_*` + `rimui/*`） | 必过断言（5 维可玩性闸门） |
| :--- | :--- | :--- | :--- | :--- |
| **UL-09** | U1 主机捕获式地图 `Targeter` 与多步选点链 | `Source/Commands/RemotePromptBridge.cs`、`UniversalIntentPatches.cs` | 客机选中带 `Command_Action -> Find.Targeter.BeginTargeting` 的单位或建筑（如 VPE 技能、载具炮塔、涅瓦莲双步轰炸或地图右键菜单触发选点），执行 `rimworld_execute_gizmo` -> `rimui/inspect_targeter` -> 先按 `rimworld_press_cancel` 测取消 -> 再次触发并调用 `rimui/confirm_targeter`（双步技能连续确认第 1 点与第 2 点） | 客机本地准星正常开启；Host `Find.Targeter.IsTargeting == false` 且 `rimui/assert_window_clean` 通过；取消后无残留会话；确认后技能/动作在 Host 精确执行 1 次，双端 0 红错 |
| **UL-10** | U1 主机捕获式大世界 `WorldTargeter` 与到达菜单链 | `Source/Commands/RemotePromptBridge.cs`、`RemotePromptProtocol.cs` | 客机选中非本地白名单的大世界选点 Gizmo（如载具空投/远征、涅瓦莲太空电梯或 Mod 发射台），执行 `rimworld_execute_gizmo` -> 验证客机切入世界地图且 Host 仍停留在殖民地地图 -> `rimui/confirm_world_targeter` 点击世界格（若弹出到达方式 `FloatMenu` 则继续用 `rimworld_click_float_menu_option` 选择） | **Host 严禁被切到大世界视角（`CameraJumper.TryShowWorld` 已被捕获拦截）** 且 Host `WindowStack` 新增为 0；超出燃料/射程点击时客机保持世界选点不丢失；有效点击后 `WorldTargeter -> FloatMenu` 二级链完整闭合 |
| **UL-11** | U2 `Verse.Gizmo_Slider` 全子类拖拽合并同步 | `Source/Commands/UniversalGizmoSliderSync.cs` | 客机选中带 `Gizmo_Slider` 的对象（如 Biotech 血原基因携带者 `GeneGizmo_ResourceHemogen`、Anomaly 实体 `ActivityGizmo`、化合燃料建筑、`VEF` 副燃料或 `Vehicles` 油量滑条），调用 `rimui/list_and_drag_gizmo_slider` 拖拽修改目标阈值，并在 1x 运行态调用 `rimui/sample_timeseries` 采样 15 帧 | 拖拽过程不刷屏发包、释放后单次落盘；客机 15 帧采样 `flickerCount == 0`（不被 120ms/250ms `InspectRefresh` 冲回）；双端 `Target` 浮点阈值一致 |
| **UL-12** | U3 `PawnColumnWorker_Checkbox` 通用表格复选同步 | `Source/Commands/UniversalPawnTableSync.cs` | 客机打开 `Animals` 主面板或第三方 `MainTabWindow_PawnTable`（如 `Milira.MainTabWindow_MilianConfig`），通过 `rimui/interact_animals_and_wildlife` 或真实表格点击切换非 Designator 复选列（如 Odyssey `AnimalDig`、`AnimalForage` 或 Mod 自定义复选列） | 勾选后 15 帧 `sample_timeseries` 0 闪回；Host 与 Client 对应列状态实时一致；不干扰既有 `FollowDrafted` / `Slaughter` 通道 |
| **UL-13** | U4 非殖民者受控单位战术移动与 UI 有序 `Job` 转发 | `Source/Commands/MirrorCommandPatches.cs`、`ThingScribeSerializer.cs` | 1x 运行态下，客机选中玩家阵营非殖民者受控单位（机械师机械体 `ColonyMech`、Anomaly 食尸鬼 `Ghoul`、`VehiclePawn` 或巨兽 `SelGiant`）征召并 `rimworld_right_click_cell` 移动；另在自定义 `ITab`（如 `ITab_GiantCockpit` 指派按钮）点击直接触发 `TryTakeOrderedJob` 的 UI 按钮 | 30 帧 `DrawPos` 采样 `rollbackCount == 0` 且终态落位一致；UI 下发的自定义 `Job` 在主机获得新 `JobID` 并真实驱动小人执行；原版殖民者征召 `Goto` 快通道零退化 |
| **UL-14** | U5/U6 `Pawn` 第三方组件同步、有状态全局组件同步与连续 `Angle` 姿态 | `Source/Sync/HostSyncPublisher.cs`、`ClientSyncApplier.cs`、`GenericITabCompSync.cs` | 1x 运行态下：（1）客机单选挂载第三方 `ThingComp` 的 `Pawn`（VPE 灵能者、巨兽、载具），观察冷却/燃料/乘员状态随 `PawnInspectSync` 实时刷新，并在自定义 Mod `ITab` 内用 `rimui/interact_itab_comp` 修改组件配置；（2）驱动 `VehiclePawn` 斜向行驶采样连续 `Angle`；（3）触发修改有状态 Mod `GameComponent`/`MapComponent` 的事件并等待 `>= 1.6s` | 客机 `Pawn` 第三方组件状态实时更新且 `ITab` 改配 15 帧 0 回滚；原版核心 `Pawn` 组件零误刷；`VehiclePawn` 斜向朝向平滑一致；有状态 Mod 全局/地图组件在 1.5s 周期内自动哈希同步 |

## 二、字节码静态分析发现的下一波通用层收敛任务（开发待办，优先于任何单 Mod 补丁）

通过对 `VanillaPsycastsExpanded.dll`、`VEF.dll`、`Vehicles.dll`、`Milira.dll` 与 `NivarianStarryRoad` 全部 `Verse.Window` / `RimWorld.ITab` 子类的字节码静态扫描，定位到以下 **3 项可继续在通用层一次性吃掉整类 Mod 需求的架构收敛项**（开发认领前须在 `round2-allocation.md` 登记写窗）：

### ARCH-U7 · 第三方 `ITab_Pawn_*` 命名放行与非核心 Mod `Hediff` 通用动作/增量同步

- **静态审计根因**：
  1. `Source/Commands/GenericITabCompSync.cs:356` 当前使用 `tabType.Name.StartsWith("ITab_Pawn_", StringComparison.Ordinal)` 排除原版小人页签，误伤了第三方 Mod 按原版命名习惯编写的页签（典型如 `VanillaPsycastsExpanded.UI.ITab_Pawn_Psycasts : RimWorld.ITab`）。
  2. VPE 的灵能等级、已解锁学派、属性强化与冥想焦点并非存在 `ThingComp` 中，而是存储在 `Pawn.health.hediffSet` 下的自定义 `Hediff` 子类 `VanillaPsycastsExpanded.Hediff_PsycastAbilities`（方法包括 `UnlockPath(PsycasterPathDef)`、`ImproveStats(int)`、`SpentPoints(int)`、`UnlockMeditationFocus(MeditationFocusDef)`、`Reset()`、`RemovePsySet(PsySet)`），同时配合 `VEF.Abilities.CompAbilities.GiveAbility(VEF.Abilities.AbilityDef)` 解锁技能。客机本地直接改写 `Hediff` 会在 250ms 后被主机的 `PawnInspectSync`（`HediffSetXml`）冲回。
- **通用层收敛方案（零单 Mod 硬编码，同时覆盖所有基于 `Hediff` 做 RPG 升级/义体配置/血统树的 Mod）**：
  1. **收紧排除条件**：将 `GenericITabCompSync.IsExcludedITabType(Type tabType)` 中的前缀排除改为 `!ThingScribeSerializer.IsNonCoreModType(tabType) && tabType.Name.StartsWith("ITab_Pawn_", StringComparison.Ordinal)`，仅排除 `Assembly-CSharp` 核心程序集内的原版 `ITab_Pawn_*`。
  2. **支持 `RelayArgKind.Hediff` 目标编解码**：在 `UniversalRelayProtocol.cs` / `UniversalActionRelay.cs` 新增 `RelayArgKind.Hediff`（编码 `(PawnThingId, HediffLoadId)`，主机通过 `Pawn.health.hediffSet.hediffs` 按 `loadID` 唯一定位 `Hediff` 实例），使任意 `Hediff` 实例方法均可一行 `UniversalActionRelay.Register` 声明式转发。
  3. **自定义 Mod `ITab` 内非核心 `Hediff` 顶层 XML Diff 同步**：在 `GenericITabCompSync` 对选中 `Pawn` 采集快照时，除扫描非核心 Mod `ThingComp` 外，同步扫描 `pawn.health?.hediffSet?.hediffs` 中满足 `ThingScribeSerializer.IsNonCoreModType(h.GetType())` 的第三方 `Hediff`（按 `h.loadID` + `h.GetType().FullName` 定位，调用 `TryBuildExposableTopLevelDiff` / `TryMergeExposableTopLevelDiff` + `TryRefreshExposableInPlace` + `hediffSet.DirtyCache()`）。完成后，VPE 灵能树开锁、属性加点、PsySet 增删以及社区所有 `Hediff` 技能树页签无需任何单方法补丁即可自动双向同步。

### ARCH-U8 · 绑定单 `Pawn` 的第三方自定义外观/配置 `Window` 关闭增量同步

- **静态审计根因**：
  - `Milira.Dialog_MilianHairStyleConfig : Verse.Window`（字段 `Pawn milian`、`Color color`）、`Vehicles.Dialog_GiveVehicleName : Verse.Window`、`Vehicles.Dialog_VehiclePainter : Verse.Window` 等窗口直接继承 `Verse.Window`（未继承 `Dialog_Rename<T>` 或 `ITab`），在窗口内改写 `Pawn.story`（发型/发色）、`Name` 或自定义非核心 `ThingComp` 配色字段。
- **通用层收敛方案**：
  - 扩展 `UniversalConfigDialogRelay`：当非核心 Mod `Window`（`ThingScribeSerializer.IsNonCoreModType(win.GetType())`）打开（`WindowStack.Add`）且实例字段中持有唯一 `Pawn`（或 `ThingWithComps`）引用时，在开窗时记录该实体的轻量签名快照（`Name.ToStringFull`、`story.hairDef`、`story.HairColor` 及非核心 Mod `ThingComp` Scribe XML）；关窗（`WindowStack.TryRemove`）时仅对实际发生变化的子项发送增量更新（未改动直接关窗发包数为 `0`）。

### ARCH-U9 · 自定义 `TransferableOneWay` 装载窗通用提取支持

- **静态审计根因**：
  - `Vehicles.Dialog_LoadCargo : Verse.Window` 未继承原版 `Dialog_LoadTransporters`，但内部同样维护 `List<TransferableOneWay> transferables` 并在 `Accept()` 时提交装货。
- **通用层收敛方案**：
  - 在 `UniversalTransferableRelay` 中提供面向任意持有 `List<TransferableOneWay>` 窗口的反射提取辅助器，使非原版派生装载窗仅需注册 `Accept` 钩子即可复用现成的多堆叠精确拆分编解码管线。

## 三、六大标杆 Mod 体系字节码静态审计对表与测试专员盲测清单（MOD-01 至 MOD-06）

以下为全部 6 套目标模组的字节码静态审查结论，供测试专员在 **Phase C 真 UI 盲测** 时逐项核对“预期零补丁直通项”与“已知独立框架边界项”：

| 编号 | 模组体系 | 已由通用层（G1-G3 + U1-U6）零补丁直通范围 | 字节码审计识别的非标自定义 UI / 独立子系统边界 | 测试专员真 UI 盲测重点 |
| :--- | :--- | :--- | :--- | :--- |
| **MOD-01** | **Medieval Overhaul + ProcessorFramework + VEF** | G1 `DefDatabase` 设置差异拒连；G2 `Command_SetTargetFuelLevelCustom` / `Command_Quality` / `CompQuestFinder` 远程菜单与滑条；G3 `ITab_ProcessSelection` / `ITab_ProcessorContents` / `ITab_Fuel` / `ITab_StewPot` 多选与下拉菜单单组件原位 diff；U2 `VEF.Buildings.Gizmo_SetSecondaryFuelLevel` 副燃料滑条 | 无剩余已知阻断项（全部走标准 `Command`、`FloatMenu`、`Dialog_Slider`、`Gizmo_Slider`、`ThingFilterUI` 与 `ThingComp` `ITab`） | 重点核验 1x 运行态下改工序/品质时 `CompProcessor.activeProcesses` 加工进度不归零、多选建筑批量生效、Host 0 弹窗 |
| **MOD-02** | **Vanilla Psycasts Expanded（VPE + VEF）** | **全部灵能主动施法已由 U1 直通**：`VEF.Abilities.Command_Ability`（继承 `Command_Action`）触发的单点、双点 `DestinationSelector`、自身施法与大世界目标均经 `RemotePromptBridge` 自动代弹准星；`CompAbilities` 冷却/能量经 U5 `PawnInspectSync` 同步；`Dialog_RenamePsyset` 继承 `Dialog_Rename<T>` 已覆盖 | 1. `VanillaPsycastsExpanded.UI.ITab_Pawn_Psycasts`（灵能树解锁/加点，写 `Hediff_PsycastAbilities` + `CompAbilities.GiveAbility`，由 **ARCH-U7** 通用收口）；2. `Technomancer.Dialog_CreatePsyring.Create(VEF.Abilities.AbilityDef)`（独立造戒弹窗，若实机需支持仅需 1 行 `UniversalActionRelay.Register`） | 先盲测已学会灵能的单点/双点/范围施法与 Host 洁净度；再测 `Psycasts` 页签加点并验证 ARCH-U7 落地前后的 250ms 抗回滚表现 |
| **MOD-03** | **Vehicle Framework（`Vehicles.dll` + `SmashTools`）** | 载具蓝图建造；`VehiclePawn` 30 Hz 平滑移动与连续斜向 `Angle`（U6）；`Gizmo_RefuelableFuelTravel` 油量滑条（U2）；征召移动与右键登车 `Job`（U4）；乘员上下车与炮塔部署/瞄准/自动开火（`ModCompatRelayBridge`）；`CompFueledTravel` / `CompUpgradeTree` 状态检视与 `ITab_Vehicle_Upgrades` 组件同步（U5） | `Vehicles` 自建了一套独立于原版 `Caravan` 的平行大世界车队框架：`Vehicles.Dialog_LoadCargo.Accept`、`Vehicles.World.Dialog_VehicleSelector`、`VehicleCaravanFormingUtility.StartFormingCaravan`、`VehicleCaravan_PathFollower.StartPath` 及 `SmashTools.Targeting.ITargeterSource` 世界选点器；外加 `Dialog_VehiclePainter` / `Dialog_GiveVehicleName`（归入 **ARCH-U8 / ARCH-U9** + 薄软反射桥） | 分两阶段测：（1）殖民地地图内建造、加油滑条、上下车、斜向行驶、炮塔瞄准开火、升级页签；（2）大世界组建载具远行队与跨格行进（记录平行框架边界表现） |
| **MOD-04** | **GiantCreatureFramework（本地巨兽框架）** | 巨兽渲染与单调插值；`Verb_CastGiantAbility` 全系原版 `Ability` 技能；`CompGiantCockpit` 状态同步与 `ITab_GiantCockpit` 模式开关（U5）；`ITab_GiantCockpit` 指派登舱 `Job`（U4 `UniversalOrderedJob`）；`EjectAll(bool)` 与 `EjectSeat(int, bool)` 软反射 `HostOnly` 同步（`ModCompatRelayBridge`）；非殖民者巨兽征召右键移动（U4） | `D:\rimmod\GiantCreatureFramework` 受系统只读锁保护，严禁改动其任何文件；若大世界独立出发按钮存在自定义窗口，仅在 RimStream 侧通过通用层或 `ModCompatRelayBridge` 软反射承接 | 重点测 1x/3x 下 `ITab_GiantCockpit` 指派小人登舱、单座弹出/全员弹出、双模式切换、巨兽征召走位与专属技能施放 |
| **MOD-05** | **Milira Race（米莉拉种族）** | 飞行/突进等原版 `RimWorld.Ability` 技能；`MainTabWindow_MilianWork`（`Pawn_WorkSettings`）；`MainTabWindow_MilianConfig`（继承 `MainTabWindow_PawnTable`，复选列已由 U3 `UniversalPawnTableSync` 覆盖，策略列由既有 Policy 钩子覆盖）；`MiliraGameComponent_OverallControl` 与 `MapComponent_SunLightFuel` 已由 U6 `ModComponents` 1.5s 哈希同步覆盖 | `Milira.Dialog_MilianHairStyleConfig : Verse.Window`（米莉安独立发型与 RGB 调色轮弹窗，归入 **ARCH-U8** 单 `Pawn` 外观窗口通用关闭 diff） | 重点测米莉拉/米莉安技能施放、`MainTabWindow_MilianWork` 与 `MainTabWindow_MilianConfig` 表格操作 15 帧抗回滚、日照燃料地图组件同步 |
| **MOD-06** | **NivarianStarryRoad（涅瓦莲：繁星之路）** | `Command_Action_Gated` 门控按钮；`CompBomberAirStrike` 双步链式地图选点轰炸、`CompEagleAirSupport`、`CompCruiserVortex`、`CompNivarianCryoDrop`（全部已由 U1 多步 `Targeter` 延续桥直通）；`Building_SpaceElevator` 菜单/滑条/世界选点（G2 + U1）；`NivarianStarryRoadGameComponent` 全局剧情状态（U6 `ModComponents`） | 1. `CompNivarianTimeStop` 时停期间客机本地视觉滤镜与 `TickSync` 暂停表现需实机确认；2. `NivarianDialogueOverlayPatch`（非 `WindowStack` 的直接 `OnGUI` 剧情覆盖层，若含推进剧情状态的点击分支需核查是否经由主机触发） | 重点测双步轰炸准星串联（第 1 点起点 -> 第 2 点终点 + ESC 中途取消）、空投支援、太空电梯交互以及时停技能双端表现 |

## 四、后续研发与测试流转约定

1. **测试专员先行盲测**：测试专员按 [universal-layer-qa.md](universal-layer-qa.md) 与本文件第 一、三 节，部署最新 `RimStream.dll`（SHA-256 `3F61DD820AA3F9408B2CD33A4A7E050AC0B7A92AE5A869FAE8C6C1D8BFA96C6D`）跑完 `UL-01..UL-14`、`E2E-01..07` 与 `MOD-01..06` 真 UI 盲测，输出结构化回执与双端对照截图。
2. **问题归因铁律**：实机盲测暴露的任何不一致，优先归因至通用层（如 `RemotePromptBridge`、`GenericITabCompSync`、`ARCH-U7`、`ARCH-U8`、`ARCH-U9`）；仅当第三方 Mod 明确自建了平行于 RimWorld 原生抽象的封闭子系统（如 `Vehicles.World.VehicleCaravan*`）时，才在 `ModCompatRelayBridge.cs` 内以零硬依赖反射注册 `UniversalActionRelay` 钩子。

## 五、全量本地+工坊 909 模组反编译二期通用层拆解单（`ARCH-U10` 至 `ARCH-U18`）

基于 [arch-full-mod-decompile-audit.md](../arch-full-mod-decompile-audit.md) 对本地全部程序集与创意工坊 485 个 C# 模组的反编译结论，检出的全部 50 个非标交互模组均可由以下 **P0–P2 三个批次（共 9 个通用层组件）** 一次性收口，无需编写单 Mod 定制网络协议包。开发认领前须在 [round2-allocation.md](round2-allocation.md) 登记对应文件写窗：

| 批次与任务编号 | 对应组件 | 独占锁定文件写窗 | 核心拦截签名与协议载荷 | 预估改动量 | 离线单测与测试专员 `rimui/*` 验收门禁 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **P0-1 [已完成]** | **`ARCH-U18a`**（M4 客机漏斗 `Priority.First` 抢占） | `Source/Commands/MirrorCommandPatches.cs`、`UniversalIntentPatches.cs` | 客机 `Command.ProcessInput`、`Designator.DesignateSingleCell/MultiCell/Thing`、`FloatMenuOption.Chosen` Prefix 显式标记 `[HarmonyPriority(Priority.First)]`（`800`） | 已合入 | `ArchU18a_PriorityFirst_PreemptsNormalBlockingPrefix` 已绿；待测试员实机复核 `Replace Stuff`、`Raven Race`、`Clean Command Bar` |
| **P0-2 [已完成]** | **`ARCH-U14`**（`SetPlantDefToGrow` 数据层直钩） | `Source/Commands/ColonyStateSync.cs` | 钩住 `Zone_Growing.SetPlantDefToGrow(ThingDef)` 与 `Building_PlantGrower.SetPlantDefToGrow(ThingDef)`，上行 `PlantDefToGrow (59)` | 已合入 | 待测试员挂载 `Dubs Mint Menus` / `Nice Plants Menu` 核验 15 帧 `flickerCount == 0` |
| **P0-3 [已完成]** | **`ARCH-U10`**（`ChoiceLetter.Choices` 委托原位包装） | `Source/Commands/ColonyStateSync.cs` | 在 `ChoiceLetter.OpenLetter` 及 `WindowStack.Add`（扫描持有 `ChoiceLetter` 字段的非核心 `Window`）中原位幂等包装 `Choices[i].action` | 已合入 | 通用信件委托兜底已就绪 |
| **P0-4 [已完成]** | **`ARCH-U16`**（清单页签行内哈希与装备直丢钩子） | `Source/Commands/ColonyStateSync.cs` | `ITab_Bills.FillTab` 交互帧计算 `ComputeBillStackSignature` 变动即上行；UI 栈拦截 `Pawn_ApparelTracker.TryDrop` / `Pawn_EquipmentTracker.TryDropEquipment` | 已合入 | 待测试员挂载 `Nice Bill Tab`、`Dubs Mint Menus`、`Nice Inventory Tab` 核验 |
| **P1-1 [已完成]** | **`ARCH-U15`**（非 `Pawn` 建筑/Hediff/驻地弹窗关闭 Diff） | `Source/Commands/UniversalConfigDialogRelay.cs` | 开窗反射扫描扩展至单一 `ThingWithComps`/`ThingComp`、`Pawn` 非核心 `Hediff` 及非核心 `WorldObject`，未改动关窗 0 发包 | 已合入 | `ArchU15_UniqueBoundThingAndWorldObjectExtraction` 已绿；待测试员实机盲测 |
| **P1-2 [已完成]** | **`ARCH-U11` + `ARCH-U17`**（广义表格列与全局组件/研究/优先级面板 Diff） | `Source/Commands/UniversalPawnTableSync.cs`、`UniversalConfigDialogRelay.cs` | 扫描非核心 `PawnColumnWorker` 2 参数 `SetValue(Pawn, bool/int)` 与 `DoCell` 行 `ThingComp` Diff；非核心 `MainTabWindow`/全局 `Window` 关窗走 `ModGlobalComponentScribe (60)` | 已合入 | 待测试员挂载 `Fluffy Work Tab`、`Dubs Mint Menus`、`Simple Warrants`、`Hospitality` 核验 |
| **P2-1 [已完成]** | **`ARCH-U12`**（`0MultiplayerAPI` 零依赖反射接管桥） | `Source/Commands/MultiplayerApiShim.cs`、`UniversalActionRelay.cs`、`UniversalRelayProtocol.cs` | 软反射扫描 `[SyncMethod]`/`[SyncField]` + `MP.Register*`/`Watch*` + IL 静态注册收割，扩容 `GameComponent`/`WorldComponent`/`MapComponent`/`Bill`/`IntRange` 编解码 | 已合入 | `ArchU12` 单测实扫 4 款 1.7 工坊 Mod 自动桥接 **108 方法 + 26 字段** 全绿 |
| **P2-2 [已完成]** | **`ARCH-U9` 自动装载窗 + `ARCH-U13` + `ARCH-U18b`** | `UniversalTransferableRelay.cs`、`GenericITabCompSync.cs`、`UniversalFilterRelay.cs`、`ModCompatRelayBridge.cs`、`UniversalIntentPatches.cs` | 自动发现单宿主 `List<TransferableOneWay>` 装载窗；放行非核心重写 `FillTab` 的派生页签；补挂 `Listing_TreeThingFilter`；新增 `RegisterSelectedPawnSlotAction`、`CompColorable.SetColor` 与本地蓝图展开 | 已合入 | `UniversalChecks` **27/27** 全绿 |
| **P3-1 [已完成]** | **`ARCH-U19`**（喷漆 `Designator` 客机静态颜色捕获补口） | `Source/Commands/UniversalIntentPatches.cs` | 修复 `Designator_DesignateThing_Prefix` 提前返回 `false` 导致 `DubRoss.Designator_PaintTool` 未在客机触发 `CompColorable.SetColor` 而丢失客机调色板 RGB 颜色的问题（详见 [round3-allocation.md](round3-allocation.md) `W3-A1`） | 已合入 | `ArchU19_ColorRelayDesignator_ClassificationAndCapture` 已绿；`Q5` `UL-15`（`Dialog_BobRoss` + `Paint Tool`）实机 `Host=0 Client=0` 通过 |
| **P3-2 [已完成]** | **`ARCH-U20`**（`Faction` 属性快照 + 终端窗口点击即时空投/刷物桥） | `Source/Commands/UniversalConfigDialogRelay.cs` | 复用 `ModGlobalComponentScribe (60)` 扩展 `Scope = 5 / 6 / 7`：补 `Faction` 名称/颜色 Diff（`Scope = 5`）；拦截非核心 `Window` 点击帧内的 `IncidentWorker.TryExecute`（`Scope = 6`）与 `DropPodUtility.DropThingsNear` / `GenSpawn.Spawn`（`Scope = 7`）并执行双阶段 `advanceBaseline` 积分刷新（详见 [round3-allocation.md](round3-allocation.md) `W3-B`） | 已合入 | `ArchU20a`/`ArchU20b` 单测已绿；M3 `ThingScribeSerializer.CleanupOldCompPowerBeforeRefresh` 修复已合入（`SyncChecks 66a..66i`、`77/77`），Slot A 终版 `3204BDFA...` 实机复测 `UL-16`（`TradeInfoConsole` + `VanometricPowerCell`）`PowerNet` 0 报错闭环通过（`Host=0 Client=0`） |

### 二期通用层防回退红线

1. **只合并变更顶层节点，禁覆盖运行态进度**：`ARCH-U11` 与 `ARCH-U15` 在主机合并 `GameComponent` / `WorldComponent` / `MapComponent` / `ThingComp` / `Hediff` Scribe XML 时，必须复用 `GenericITabCompSync.TryBuildExposableTopLevelDiff` 与 `TryMergeExposableTopLevelDiff`，仅回写客机真正修改过的顶层 XML 节点，严禁把客机开窗瞬间的旧运行态计数器覆盖回主机。
2. **保护 `SyncChecks` #57 既有契约**：`ClientSyncApplier.TryRefreshThingCompInPlace` 对 `Pawn` 的拒绝语义保持不动；`Pawn` 组件与 `Hediff` 刷新继续走 `TryRefreshPawnCustomCompInPlace` 与 `PawnHediffScribe` 并触发 `hediffSet.DirtyCache()`。
3. **写窗合并建议**：`P3-1`、`P3-2` 与下文工坊 `RimTalk` 专桥 `RT-01..03` 完成后，创意工坊 909 款模组的联机兼容率将达到 **`904 / 909 = 99.45%`**。

## 六、创意工坊 RimTalk 系列单独完全兼容研发任务（`RT-01` 至 `RT-03`，[已完成]：`UL-17` 实机 `Host=0 Client=0` 通过，注：`.verify` 环境未配在线 LLM API Key）

排除本地未发布私有扩展后，创意工坊 RimTalk 系列仅包含 **`3551203752` `RimTalk` 核心**、**`3631632728` `RimTalk Dialogue Patch`**、**`3612632140` `RimTalk Event+`** 与 **`3431511558` 内置的 `RKCS_RimTalkBridge.dll`**（配合 `1516158345` `Interaction Bubbles`）。已并入 [round3-allocation.md](round3-allocation.md) 泳道 **`W3-A`**（`W3-A2` + `W3-A3`），精简三通道软反射架构单见 [rimtalk-full-compat-spec.md](rimtalk-full-compat-spec.md)：

- **RT-01（客机本地开窗放行，`~20 行`）**：`Source/Commands/UniversalIntentPatches.cs` 新增 6 行 `RegisterLocalOnlyFloatMenuPredicate`（配合现成 `RegisterLocalOnlyGizmoPredicate` 确保 `CustomDialogueWindow` 仅在点击方客机弹出），并在 `ModCompatRelayBridge.ApplyAll` 接入 `RimTalkCompatBridge.ApplyAll(harmony)`。
- **RT-02（双模气泡、`Overlay` 聊天窗广播与自由打字/多行输入上行，`~160 行`）**：新建独占 `Source/Commands/RimTalkCompatBridge.cs`，实装客机 `GenerateTalk`/`DisplayTalk` 静默护栏、`rimtalk.utterance`（气泡/`PlayLog`/`Overlay`/`RimTalkWorldComponent` 同步）及 `rimtalk.custom_dialogue`（通吃原版、`RimTalk Dialogue Patch` 多行框、预设、远距走近对话与视觉截图）。
- **RT-03（人设编辑器与无 Key 远程 `SmartGen` + 离线单测，`~60 行 + 单测`）**：实装 `rimtalk.persona` 保存/记忆清理同步与无 Key 客机 `SmartGen` 远程代推理回填，并补齐离线载荷单测。
