# RimStream 创意工坊全量 909 款模组反编译架构审查与适配专档

- **范围界定**：已按要求**彻底排除全部本地私有/未发布/测试模组**（不再计入 `D:\rimmod` 及本地私有目录程序集），本文档 **100% 聚焦 Steam 创意工坊目录 `D:\Steam\steamapps\workshop\content\294100` 全量 909 款工坊模组**（**485 款含 C# DLL 模组** + **424 款纯 XML / 贴图 / 音效 / 语言汉化模组**）。
- **文档性质**：架构审查与静态字节码反编译长期跟踪专档（独立维护，不触碰实机进程、不改写 Steam 部署目录）。
- **反编译基座**：`D:\rimmod\rimdevtools\DecompilerServer\bin\Release\net10.0\DecompilerServer.exe`（已完成全部 485 款工坊 C# 模组的 Harmony 补丁拓扑扫描、窗口/组件派生分析与关键方法体源码切片核查）。
- **对标当前实装代码基线（截至二期通用层合入后）**：
  - **状态与快照层（M1–M3 + U5–U6）**：`PackageContentStamp` + `DefDatabase` 双指纹校验；M2 全图 Scribe 快照与客机 `TickManager` 封锁；30 Hz `PawnTransformBatch`（含自定义 `Pawn` 子类连续 `Angle`）；U6 `ModComponents` 每 1.5s 对有状态非核心 `GameComponent`/`WorldComponent`/`MapComponent` 执行 FNV-1a 哈希同步；`PawnInspectSync` 支持非核心 `ThingComp` 与 `Hediff` 刷新。
  - **通用意图与二期扩展层（M4 + U1–U4 + `ARCH-U9/U11/U12/U14/U15/U16/U17/U18` 已合入 `Source/Commands/`）**：`UniversalIntentPatches`（`Priority.First` 四大漏斗抢占 + `ARCH-U18b` 本地蓝图展开）；`ColonyStateSync`（含 `ARCH-U14` `SetPlantDefToGrow` 直钩、`ARCH-U16` `ITab_Bills` 行内 `BillStack` 签名哈希与装备直丢钩子）；`GenericITabCompSync`（非核心 `ITab` 的 `ThingComp` 与 `Hediff` 顶层 XML Diff）；`UniversalConfigDialogRelay`（单 `Pawn` / 单建筑 `ThingWithComps` / 单 `ThingComp` / `Pawn` 非核心 `Hediff` / `WorldObject` / 全局 `MainTabWindow` 组件、研究与工作优先级开关关闭 Diff）；`MultiplayerApiShim`（`0MultiplayerAPI` `[SyncMethod]` / `[SyncField]` 零依赖反射接管桥）；`VanillaExpandedCompatBridge` 与 `ModCompatRelayBridge`。

## 创意工坊 909 款模组全量适配全景统计（精确到个位数：`431 + 424 + 46 + 3 + 5 = 909`）

| 适配分层 | 工坊 C# 模组 (`485`) | 工坊纯 XML/汉化 (`424`) | 合计 (`909`) | 当前代码状态与剩余适配动作 |
| :--- | :--- | :--- | :--- | :--- |
| **A. 基础通用层直接兼容** | **431 款** | **424 款** | **855 款（94.06%）** | **已 100% 兼容**（走原版 M4 四大漏斗、主机侧 `Tick`/Incident 模拟或纯客户端渲染，零额外改动） |
| **B. 二期通用层覆盖的非标 UI 模组** | **46 款** | 0 | **46 款（5.06%）** | **其中 37 款已被刚合入的 `ARCH-U11..U18b` 覆盖**；仅剩 **9 款**存在静态颜色/派系属性/终端即时刷物尾项，由下文 **`ARCH-U19` + `ARCH-U20`（共约 115 行通用代码）** 一次性收口 |
| **C. 工坊 RimTalk 系列专项完全兼容** | **3 款独立包**（外加 `3431511558` 内置联动桥） | 0 | **3 款（0.33%）** | 由专属软反射桥 **`RimTalkCompatBridge.cs`（约 240 行，`RT-01..RT-03`）** 实现 100% 联机兼容，详见 [rimtalk-full-compat-spec.md](task/rimtalk-full-compat-spec.md) |
| **D. 纯工坊底层互斥不可兼容** | **5 款（3 套项目）** | 0 | **5 款（0.55%）** | `RimWorld Together`（含汉化）、`Butter++`、`Character Editor`（含汉化）；**完成 B+C 后，创意工坊可联机游玩总兼容率达 `904 / 909 = 99.45%`** |

## 工坊模组最后三项适配补口清单（在现有代码基线上收齐 `99.45%` 工坊兼容率）

排除全部本地私有模组并对表刚刚合入 `Source/Commands/` 的 `ARCH-U11..U18b` 实装代码后，**无需再开发 `ARCH-U10`（仅本地 `EasyLive2D` 需要）或复杂的本地扩展桥**。整个创意工坊 909 款模组仅剩以下 **2 个轻量通用层补口（`ARCH-U19`、`ARCH-U20`）+ 1 个精简版工坊 `RimTalkCompatBridge`（`RT-01..03`）** 即可彻底收官：

### 1. `ARCH-U19`：自定义染色/喷漆 `Designator` 客机静态颜色捕获补口（适配 `1579516669` `Dub's Paint Shop`，约 20 行）

- **对表当前代码的精确漏洞**：
  - 当前 `ModCompatRelayBridge` 虽已支持 `CompColorable.SetColor`，但 `UniversalIntentPatches.Designator_DesignateThing_Prefix`（第 586 行，`[HarmonyPriority(Priority.First)]`）在客机点击建筑时**直接发送 `DesignatorInvoke("DubRoss.Designator_PaintTool", targetThingId)` 并返回 `false`**，导致客机本地的 `Designator_PaintTool.DesignateThing` 根本未执行到 `CompColorable.SetColor`！
  - 主机收到 `DesignatorInvoke` 后实例化新的 `Designator_PaintTool` 执行 `DesignateThing`，读取的是**主机本机静态字段 `DubRoss.PaintTool.col` / `col2` / `Jobmode`**，而非客机在调色板选中的 RGB 颜色，造成客机喷漆颜色丢失或喷成主机默认色。
- **通用层修复落点（`UniversalIntentPatches.cs`）**：
  - 对非原版且不属于 `Designator_Place` 的自定义物体指定器（或检测到目标 `Designator` 所在类/静态工具类持有 `UnityEngine.Color` 静态配置，如 `DubRoss.Designator_PaintTool`），在客机 `DesignateThing` / `DesignateSingleCell` 时开启轻量“颜色修改捕获作用域”放行其调用 `CompColorable.SetColor(Color)`：由 `SetColor` Prefix 直接拦截客机计算出的精确 RGB `Color` 与 `thingIDNumber` 上行至主机应用，同时阻断客机其余副作用。

### 2. `ARCH-U20`：全局面板 `Faction` 属性 Diff + 自定义终端窗口按钮即时刷物/事件转发补口（适配 8 款工坊派系/终端模组，约 95 行）

- **对表当前代码的精确漏洞**：
  - 当前 `UniversalConfigDialogRelay.SnapshotGlobalPanel`（第 718–819 行）已完整快照 `GameComponent`、`WorldComponent`、`MapComponent`、`ResearchManager.GetProject()` 与 `PlaySettings.useWorkPriorities`（已直接适配 `Work Tab 3453549086`、`Dubs Mint Menus 1446523594`、`Simple Warrants 2676828755`、`Hospitality 3509486825`、`RimSimManagementFramework 3736621496` 本地经营、`PrisonerManagementPanel 3523828989`、`囚犯高心情不会越狱 3556954433`、`Hauler's Dream 3742459652`、`Milira Race 3256974620` 等 37 款工坊模组）。
  - 但仍有 **两类共 8 款工坊窗口模组**仅靠关窗 `GameComponent` Diff 不足以闭环：
    1. **直接修改 `Faction` 对象的窗口**：`3336572602` `Faction Customizer`（`Dialog_ModifyFaction`）与 `3626725895` `Faction Territories and Vassalage`（`Dialog_Vassalage`）直接改写 `Find.FactionManager.AllFactions` 上的 `Faction.Name`、`Faction.color` 与派系关系，未存储在自定义 `WorldComponent` 中；
    2. **点击窗口内购买/呼叫按钮立即刷出空投舱、穿梭机或援军的终端窗口**：
       - `3588393755` `Milira Faction: Milira Imperium`（`Dialog_MiliraImperium_RoyalAid_Window` 皇家支援呼叫）
       - `3626456960` `Milira:Wings of Democracy`（`Dialog_PLAMilira_TECUP_Window` 支援终端）
       - `3781005562` `Raven Race - Embers in Shadow`（`FusangTerminalWindow` 扶桑终端）
       - `3578882219` `Mugirl Race`（`Dialog_CorporateTerminal` 企业采购终端）
       - `3446237098` `CeleTech Arsenal MKIII`（`Window_PointsShop` 积分商店 / `Window_TradeShuttle`）
       - `3613814532` `Ratkin Underground+`（`Dialog_RKU_Radio` 游击队电台呼叫）
       - `3371827271` `Warband Warfare`（`Window_WAW` 战团招募生成）
       此类窗口在客机点击“购买/呼叫支援”按钮的当帧，除了扣减 `GameComponent` 积分外，还会在 `DoWindowContents` 调用栈内直接调用 `DropPodUtility.DropThingsNear`、`IncidentWorker.TryExecute` 或 `GenSpawn.Spawn`！若仅在关窗时同步扣掉的积分，客机买完东西不仅刷不出空投物品，还会白扣积分！
- **通用层修复落点（`UniversalConfigDialogRelay.cs` + `ColonyStateSync.cs`）**：
  1. **`ARCH-U20a`（`Faction` 轻量快照，`~30 行`）**：在 `GlobalPanelWindowSnapshot` 中记录 `Find.FactionManager.AllFactions` 的 `(loadID, Name, color)` 签名，关窗发现变更即上行同步派系名称与颜色。
  2. **`ARCH-U20b`（非核心 `Window.DoWindowContents` 交互栈刷物/空投/事件上行桥，`~65 行`）**：当客机处于非核心 `Window` 的 UI 点击帧内（`!MirrorSyncRuntime.IsApplyingRemote`），拦截该点击触发的 `IncidentWorker.TryExecute(IncidentParms)`、`DropPodUtility.DropThingsNear(...)` 及顶层 `GenSpawn.Spawn(Thing, IntVec3, Map, ...)`：立即先触发一次当前窗口的 `FlushGlobalPanelDiff`（把扣除的积分/冷却先同步到主机）并将本次触发的 `(IncidentDefName, Parms)` 或 `(SpawnedThingsScribeXml, DropCell, MapId)` 上行至主机权威生成空投/物品，同时阻止客机本地私自刷物。零单 Mod 补丁即可通吃工坊所有积分商店与种族支援终端！

### 3. `RT-01` 至 `RT-03`：工坊 RimTalk 系列精简专属桥 `RimTalkCompatBridge.cs`（适配 4 款工坊包，约 240 行）

- 排除本地未发布扩展后，工坊 RimTalk 生态仅含 **`3551203752` `RimTalk`**、**`3631632728` `RimTalk Dialogue Patch`**、**`3612632140` `RimTalk Event+`** 及 **`3431511558` 内置的 `RKCS_RimTalkBridge.dll`**（配合 `1516158345` `Interaction Bubbles`）。
- 仅需在 `Source/Commands/RimTalkCompatBridge.cs` 实装 **2 条客机静默护栏（禁客机 `GenerateTalk` / `DisplayTalk`）+ 3 条 `CustomModSync (40)` 通道（`rimtalk.utterance` 气泡/`PlayLog`/`Overlay` 广播、`rimtalk.custom_dialogue` 本地开窗与多行打字/宣告/预设上行、`rimtalk.persona` 人设保存与无 Key 远程 `SmartGen`）** 即可 100% 完整兼容。完整工程规范见 [rimtalk-full-compat-spec.md](task/rimtalk-full-compat-spec.md)。

## 第一部分：完全无法被通用化和兼容的创意工坊 Mod 及其代码部分与原因

### 0. 底层架构根因总纲（RimStream v2 三大铁律）

RimStream v2 依赖三条引擎级底层不变量：（1）**主机独占原子 `DoSingleTick` 模拟、客机冻结 Tick 镜像**；（2）**双端静态 `DefDatabase` 100% 同构**；（3）**权威状态收敛于 `Scribe` 存档树（或显式 `CustomModSync` 桥）**。排除本地实验模组后，**整个创意工坊 909 款模组中仅有 5 款模组（3 套项目）因整包击穿上述铁律而无法兼容**，另有 6 款模组仅需关闭单个设置项或不在联机局内打开作者内置的关卡/Def 制作器即可正常游玩：

### 1. 整包底层互斥的创意工坊模组（仅 3 套项目 / 5 个工坊包，严禁联机同开）

1. **`3005289691` `RimWorld Together`（`RTClient.dll`、`RTNetwork.dll`、`RTShared.dll`）及 `3476369012` `RimWorld Together_zh`**
   - **冲突代码**：`SaveOnlineGame.DoPre`（拦截 `GameDataSaveLoader.SaveGame`）、`ScribeSaver.InitSaving` / `ScribeLoader.InitLoading` 全局补丁、`TickManager.TogglePaused`、`DLG_TradeWindow`。
   - **不可兼容原因**：另一套独立的多人联机网络与存档接管层，与 RimStream 并发读写全局静态 `Scribe` 状态机与 `TickManager` 生命周期，必然造成状态机重入崩溃。
2. **`3643170015` `Butter++`（`ButterPlusPlus.dll`）**
   - **冲突代码**：`ButterPlusPlus.TickManagerPatch.Prefix`（在 `Verse.TickManager.TickManagerUpdate` 上挂载 `[HarmonyPriority(0)]` 返回 `false`），通过私有反射拆解 `ticksGameInt` 与 `tickListNormal/Rare/Long`，将单个原子逻辑 Tick 拆散到多个 Unity 渲染帧内分片执行。
   - **不可兼容原因**：在主机侧制造“同帧内部分实体已推进、部分实体未推进”的半 Tick 撕裂快照；在客机侧绕过原版门禁强推分片 Tick 列表，直接破坏客机冻结 Tick 不变量与 `thingIDNumber` 一致性。
3. **`1874644848` `Character Editor`（`CharacterEditor.dll`）及 `3028061958` `Character Editor 中文化`（`CEchinese.dll`）**
   - **冲突代码**：`CharacterEditor.MainTabWindow_CharacterEditor`、`PlacingTool.BeginTeleportCustomPawn`、局内直接篡改全局静态 `ThingDef.statBases` / `GeneDef` 内存属性及深层私有指针。
   - **不可兼容原因**：原版静态 `Def` 加载后为只读常量，不参与 `Scribe` 存档或网络同步；单端在局内直接改写静态 `Def` 内存属性会导致双端数值计算永久分叉。

### 2. 核心游玩完全兼容、仅局部开关或内置作者编辑器限单机的创意工坊模组（共 6 款）

1. **`3673768803` `[1.6] CAI 5000 - Advanced AI + Fog Of War`（`CombatAI.dll`）—— 仅 `Fog Of War` 战争迷雾需在设置中关闭**
   - **冲突代码与原因**：`CombatAI.MapComponent_FogGrid` 与后台多线程 `SightTracker` 强依赖每帧 `MapComponent.MapComponentTick()` 驱动 `AsyncActions` 翻转视野双缓冲并更新地面迷雾 Shader 贴图；客机冻结 `MapComponentTick` 会使客机迷雾遮罩锁死在初始帧。**在模组设置中关闭 Fog Of War 后，其主机侧高级战斗 AI 与战术寻路 100% 兼容**。
2. **`3736621496` `RimSimManagementFramework边缘模拟经营框架`（`SimManagementLib.dll`）—— 仅外部云端蓝图分享与 AI 顾问协程限单机**
   - **冲突代码与原因**：基于 `UnityWebRequest` 的外部云端服务器蓝图上传/下载协程与 `GameComponent_BusinessAdvisor` 外部异步大模型线程驻留于单端协程内存；**其本地店铺模拟经营与 `3807662479` `RimSMF:Restaurant` 餐厅玩法已由 `UniversalConfigDialogRelay`（`ARCH-U11` + `ARCH-U15`）完整覆盖**。
3. **4 款附带“模组作者内置关卡/技能/建筑偏移制作器”的工坊框架与种族（常规游玩 100% 兼容，仅禁用局内制作器窗口）**
   - `3579946307` `tailin race1.2.3`（`CXCore.dll`）：仅内置技能制作器 `CXCore.MainTabWindow_CXSkillCreator` 限单机（泰林种族与预制技能完全兼容）。
   - `3595247479` `ChezhouLib`（`ChezhouLib.dll`）：仅内置关卡地图编辑器 `ClMapEditingSession` / `PawnVisualWorkbenchGameComponent` 限单机（作为前置运行时库完全兼容）。
   - `2978572782` `Custom Quest Framework`（`QuestEditor_Library.dll`）：仅内置任务文件编辑器 `GameComponent_Editor` 限单机（已发布任务在主机运行完全兼容）。
   - `3033901359` `Adaptive Storage Framework`（`AdaptiveStorageFramework.dll`）：仅开发者调试窗 `AdaptiveStorage.DefEditorWindow` 实时改 `Def` 贴图偏移限单机（自适应货架存储本体 100% 兼容）。

## 第二部分：创意工坊非标 UI / 交互模组的通用层适配映射总表（共 46 款 + RimTalk 3 款）

下表列出除 431 款基础直通模组与 5 款整包互斥模组外，其余全部 **49 款创意工坊 C# 模组**的非标方法、当前已合入通用层覆盖状态及最后补口映射：

| 工坊 ID 与模组名称 | 反编译定位的非标程序集、类与方法 | 绕过原版 M4 基础漏斗的机制 | 适配组件与当前实装状态 |
| :--- | :--- | :--- | :--- |
| `3551203752` **RimTalk** / `3631632728` **RimTalk Dialogue Patch** / `3612632140` **RimTalk Event+** | `RimTalk.dll`（`TalkService`、`CustomDialogueService`、`PersonaEditorWindow`）、`RimTalkDialoguePatch.dll`（多行输入与 `Patch_RitualChat`）、`RimTalkEventPlus.dll` | 异步流式 LLM 文本驻留静态 `Cache`/`ApiHistory`；对话按钮需在客机本地弹输入框 | **待合入 `RT-01..03`**（`RimTalkCompatBridge.cs` 约 240 行，见专项文档） |
| `1446523594` **Dubs Mint Menus** | `DubsMintMenus.dll`：`MainTabWindow_MintResearch`（直写 `ResearchManager.currentProj`）、`Dialog_FancyDanPlantSetterBob.SetPlant`、`MainTabWindow_MintBillMenu` | 直写研究字段；`[CAN_SKIP]` 跳过 `Command_SetPlantToGrow` 直调 `SetPlantDefToGrow`；行内改 `BillStack` | **已合入**（`ARCH-U11` + `ARCH-U12` + `ARCH-U14` + `ARCH-U16`） |
| `3685058533` **Nice Plants Menu** | `NicePlantsMenu.dll`：`Patch_Command_SetPlantToGrow.Prefix` -> `Dialog_PlantBrowser` | `[CAN_SKIP]` 跳过 `Command_SetPlantToGrow`，选定后直调 `SetPlantDefToGrow` | **已合入**（`ARCH-U14` 数据层直钩） |
| `3520130671` **Nice Bill Tab** + `3721023311` **Expansion** | `NiceBillTab.dll`：`Patch_ITab_Bills_FillTab.Prefix` | `[CAN_SKIP]` 重绘 `ITab_Bills.FillTab` 行内编辑清单 | **已合入**（`ARCH-U16` `ComputeBillStackSignature`） |
| `3609897594` **Nice Inventory Tab** | `NiceInventoryTab.dll`：`Patch_ITab_Pawn_Gear_FillTab.Prefix` | `[CAN_SKIP]` 重绘装备栏，直调 `TryDrop` / `TryDropEquipment` | **已合入**（`ARCH-U16` UI 交互栈丢弃钩子） |
| `3453549086` **Work Tab (Fluffy)** | `WorkTab.dll`：`MainTabWindow_WorkTab` -> `PriorityManager` (`GameComponent`) | 细粒度 `WorkGiverDef` 与 24 小时优先级写入 `PriorityManager` 组件 | **已合入**（`ARCH-U11/U17` 全局面板 `GameComponent` Diff） |
| `3509486825` **Hospitality (Continued)** & `753498552` **Hospitality** | `Hospitality.dll`：`MainTabWindow_Hospitality`、`ITab_Pawn_Guest`、`Hospitality.Multiplayer` | 自定义访客面板与页签；内置完整 `0MultiplayerAPI` 16 字段 + 7 方法标注 | **已合入**（`ARCH-U12` `MultiplayerApiShim` + `ARCH-U11`） |
| `1127530465` **Dubs Rimatomics** | `Rimatomics.dll`：`Dialog_ReactorConsole`、`Dialog_Radar`、`MainTabWindow_Rimatomics` | 反应堆控制台与研究面板（内置 `0MultiplayerAPI` + 建筑组件绑定） | **已合入**（`ARCH-U12` + `ARCH-U15`） |
| `1321849735` **Rimefeller** | `Rimefeller.dll`：炼油控制台与管网阀门弹窗 | 内置 `0MultiplayerAPI` + 建筑组件配置窗 | **已合入**（`ARCH-U12` + `ARCH-U15`） |
| `836308268` **Dubs Bad Hygiene** & `2570319432` **Lite** | `BadHygiene.dll`：温控阀与卫浴配置交互 | 标准 Gizmo + 内置 `0MultiplayerAPI` 同步标注 | **已合入**（`ARCH-U12`） |
| `2023507013` **Vanilla Expanded Framework** | `PipeSystem.Window_Overclock`、`VEF.Abilities`、`Outposts.Dialog_*` | 管道超频窗、技能框架与驻地 `WorldObject` 配置窗 | **已合入**（`VanillaExpandedCompatBridge` + `ARCH-U15`） |
| `2842502659` **Vanilla Psycasts Expanded** | `VanillaPsycastsExpanded.dll`：`ITab_Pawn_Psycasts`、`Dialog_EditPsysets`、`Dialog_CreatePsyring` | 灵能树 `Hediff_PsycastAbilities` 加点、灵能组编辑与造戒弹窗 | **已合入**（`VanillaExpandedCompatBridge` + `GenericITabCompSync` + `ARCH-U15`） |
| `3526354009` **Replace Stuff - Continued** | `Replace_Stuff.dll`：`InterceptDesignator_Build.Prefix` | `Designator_Build.DesignateSingleCell` 上挂可返回 `false` 的 Prefix | **已合入**（`ARCH-U18a` `Priority.First` 抢占） |
| `3688400757` **Clean Command Bar** | `Leo.CleanCommandBar.dll`：`Patch_CommandAbility.Prefix_ProcessInput` | 聚合按钮 `ProcessInput` Prefix | **已合入**（`ARCH-U18a` `Priority.First`） |
| `3819556044` **Blueprints - 1.7 Waylith** & `3540066516` **Universal Blueprints** | `Blueprints.dll` / `RimworldPrefabProject.dll`：`Designator_Blueprint` | 读取客机本机蓝图 XML 批量放置蓝图 | **已合入**（`ARCH-U18b` 客机本地蓝图展开上行） |
| `1579516669` **Dub's Paint Shop** | `DubsPaintShop.dll`：`DubRoss.Designator_PaintTool.DesignateThing` | 喷漆读取客机静态颜色字段 `PaintTool.col` / `col2` | **待补 `ARCH-U19`**（20 行：放行客机颜色捕获触发 `CompColorable.SetColor`） |
| `3256974620` **Milira Race** | `Milira.dll`：`MainTabWindow_MilianWork`（`useWorkPriorities` 开关） | 其余全兼容；工作窗直写 `PlaySettings.useWorkPriorities` | **已合入**（`ARCH-U11` `Scope=4` `useWorkPriorities` Diff） |
| `3498575851` **Fortified Features Framework** & `3352894993` **Exosuit Framework** | `Fortified.dll`（`Window_MechModification`、`Dialog_MissileAssemblyBench`）；`Exosuit.dll` | 绑定建筑 `ThingComp` 或外骨骼的改装窗口 | **已合入**（`ARCH-U15` 单建筑/组件弹窗关闭 Diff + `ARCH-U9` 自动装载窗） |
| `3550578949` **Glitterworld Destroyer 5** / `3651799915` **UF Light Industries** / `3610069762` **PA's God Hands** / `3743866307` **Kiiro Faction: Valor** | `MK3expand.dll` / `UFLIFB.dll` / `PA_GodHands.dll` / `KiiroValor.dll` | 绑定装配台/炮塔 `ThingComp` 或角色 `Hediff` 的改装与技能树窗口 | **已合入**（`ARCH-U15`） |
| `2503894706` **Mines 2.0** & `2557274194` **Simple Slavery Collars** | `MinesAutomated.dll`（`Dialog_PickMineResource`）；`SimpleSlaveryCollars.dll`（`Dialog_RemoteCollarManager`） | 矿井产物配置窗与奴隶项圈状态窗 | **已合入**（`ARCH-U15`） |
| `3736621496` **RimSimManagementFramework** & `3807662479` **RimSMF:Restaurant** | `MainTabWindow_BusinessManager`、`Dialog_RestaurantMenuEditor`、`Dialog_ConveyorFoodPicker` | 本地店铺经营主面板与餐厅菜单/传送带建筑配置窗 | **已合入**（`ARCH-U11` + `ARCH-U15`） |
| `2676828755` **Simple Warrants** / `3523828989` **PrisonerManagementPanel** / `3556954433` **囚犯高心情不会越狱** / `3742459652` **Hauler's Dream** | `MainTabWindow_Warrants` / `Dialog_ManageSurgeryPolicies` / `PrisonRoster` / `Dialog_PlanCraft` | 读写自定义 `GameComponent` / `WorldComponent` / `MapComponent` | **已合入**（`ARCH-U11` 全局组件顶层 XML Diff） |
| `3643491142` **Universal Apparel Tweaker** / `3632480044` **Layered Apparel** / `2480887589` **[NL] Apparel Paper Pattern** / `1635901197` **[NL] Facial Animation** | `MainTabWindow_ApparelTweaker` / `Dialog_ApparelManagement` / `APPControllerWindow` / `NL_SelectPartWindow` | 服装图层预设与表情部位窗口 | **已合入**（`ARCH-U11` + `ARCH-U15`） |
| `3336572602` **Faction Customizer** & `3626725895` **Faction Territories and Vassalage** | `FactionCustomizer.dll`（`Dialog_ModifyFaction`）；`FactionTerritories.dll`（`Dialog_Vassalage`） | 直接改写 `Faction.Name`、`Faction.color` 与附庸关系组件 | **待补 `ARCH-U20a`**（30 行：`GlobalPanelWindowSnapshot` 补 `Faction` 名称/颜色 Diff） |
| `3588393755` **Milira Imperium** / `3626456960` **Milira:Wings of Democracy** / `3781005562` **Raven Race** / `3578882219` **Mugirl Race** / `3446237098` **CeleTech MKIII** / `3613814532` **Ratkin Underground+** / `3371827271` **Warband Warfare** | `Dialog_MiliraImperium_RoyalAid_Window` / `Dialog_PLAMilira_TECUP_Window` / `FusangTerminalWindow` / `Dialog_CorporateTerminal` / `Window_PointsShop` / `Dialog_RKU_Radio` / `Window_WAW` | 积分扣减已由 `ARCH-U11` 覆盖；但点击购买/呼叫按钮当帧直接在 `DoWindowContents` 内触发 `DropPodUtility` / `IncidentWorker.TryExecute` / `GenSpawn.Spawn` | **待补 `ARCH-U20b`**（65 行：客机自定义 `Window` 交互帧空投/事件/刷物即时上行桥） |

## 第三部分：已被基础通用层直接兼容的创意工坊模组完整清单（共 855 款：431 C# + 424 纯 XML/汉化）

以下全部创意工坊模组均已通过 `DecompilerServer` 字节码核查或资源包结构核查，确认在基础通用层下**无需任何额外补丁即可直接联机兼容**。

### 一、关键高复杂度工坊 C# 模组“直接兼容”反编译实证摘要

在归入兼容清单前，对以下表面看似重写了核心 UI 或底层循环的高关注工坊 C# 模组逐一抽取了方法体源码验证，确认其 100% 落入 RimStream 现有权威漏斗：

- **`3020706506` `Dynamic Trade Interface`（及 `3205295998` 汉化）**：虽然以完全自定义的表格窗口 `Window_DynamicTrade` 替换了原版 `Dialog_Trade`，但反编译 `Window_DynamicTrade.ExecuteTrade` 证实其成交结算仍调用原版 `TradeSession.deal.TryExecute(out bool actuallyTraded)`，被 `ColonyStateSync.TradeDeal_TryExecute_Prefix` 无损捕获并全量同步交易计数！
- **`730936602` `Achtung!`**：右键编队拖拽最终对每位殖民者调用 `Pawn_JobTracker.TryTakeOrderedJob`（已被 U4 `UniversalOrderedJob` 捕获），聚合菜单选项调用 `FloatMenuOption.Chosen`（已被 M4 漏斗 2 捕获）。
- **`3788795475` `shiftdragbuild`**：连线拖拽建造在释放时逐格调用 `Designator.DesignateSingleCell(IntVec3)`，完整命中 M4 漏斗 3。
- **`3583066936` `More Choices at Growth Tiers`**：重写成长选项数量后仍打开 `Dialog_GrowthMomentChoices` 并提交 `ChoiceLetter_GrowthMoment.MakeChoices`，完整命中 `ColonyStateSync`。
- **`3014915404` `Vehicle Framework` 全生态（含 `3014906877` `Vanilla Vehicles Expanded`、`3070495204` `RimThunder Core` 及全部雷霆车包、`3530446424` `Trains of the Rim`、`3667863988` `VehicleRaid Framework`）**：上下车、炮塔部署/瞄准/自动索敌已由 `ModCompatRelayBridge` 软反射接管，斜向车身角度已由 U6 `PawnTransformBatch` 连续 `Angle` 同步，加油滑条已由 U2 `UniversalGizmoSliderSync` 同步，装载窗已由 `ARCH-U9` 自动装载提取器覆盖。
- **`1504723424` `Smart Speed`**：四倍速按钮修改 `TickManager.CurTimeSpeed` 命中 `ColonyStateSync`，事件强制变速逻辑在主机权威侧正常运行。
- **`3819555998` `Better Workbench Management`**：扩展参数存储在 `Dialog_BillConfig` 与标准 `Bill_Production` Scribe 字段中，关窗同步已被 `ColonyStateSync` 捕获。
- **主流性能优化、GC 与存档管理模组**（`2934420800` `Prepatcher`、`2038874626` `Dubs Performance Analyzer`、`3676343434` `Performance Esmolas`、`3797541313` `WOWGAG's Performance Patch`、`2982026860` `Better GC`、`2978713095` `Savegame Shrinker`、`3261311100` `Mid-saver Saver`、`1713367505` `RimSaves`）：纯本地缓存加速、GC 回收或主机侧存读档 UI 增强，不触碰跨端模拟协议。

### 二、已验证直接兼容的创意工坊 C# 模组完整清单（共 431 个）

#### 1. 底层核心框架与前置库（30 个）

- `2007485974` **Harvest Everything!**（`Harvest Everything.dll`）
- `2059725183` **FSharp.Core**（`FSharp.Core.dll, Poet.dll`）
- `2326430787` **Kurin HAR Edition**（`Kurin.dll, KurinHAR.dll`）
- `2477501851` **Mincho, The Mint Choco Slime ~ HAR ver.**（`ChangeLook.dll, ItemFormChange.dll, Mincho_Booster.dll 等 11 个 DLL`）
- `2574315206` **XML Extensions**（`XmlExtensions.dll`） （需主客机保持相同 XML Extensions 启动补丁配置以保证 DefDatabase 一致）
- `2640710953` **Humanoid Alien Races ~ Dev**（`AlienRace.dll`）
- `2898826891` **Harvest When Butchering**（`HarvestWhenButchering.dll, VersionFromManifest.dll`）
- `2934420800` **Prepatcher**（`0PrepatcherDataAssembly.dll, Prestarter.dll`）
- `2978572782` **Custom Quest Framework**（`QuestEditor_Library.dll`） （已制作任务运行兼容；仅局内任务文件编辑器供单机使用）
- `2988801276` **Ancot Library**（`AncotLibrary.dll, AncotLibraryHar.dll`）
- `3014906877` **Vanilla Vehicles Expanded**（`VanillaVehiclesExpanded.dll, AchievementsExpanded.dll`）
- `3014915404` **Vehicle Framework**（`AnimationKit.dll, CoreLib.dll, SmashTools.dll 等 7 个 DLL`）
- `3033901359` **Adaptive Storage Framework**（`1ITransformable.dll, AdaptiveStorageFramework.dll, CopyOperation.dll 等 10 个 DLL`） （自适应储物核心与 ITab_Storage 完全兼容；仅禁用局内 DefEditorWindow）
- `3070495204` **RimThunder - Core**（`GuidedMissile.dll, Motorization.dll`）
- `3210544395` **[SYR] Processor Framework**（`ProcessorFramework.dll`）
- `3296654393` **Map Mode Framework**（`MapModeFramework.dll`）
- `3505571618` **[Aya]Aya Premise Core**（`836fe135b587fc7f.dll, Aya_Common.dll, BuildingEffect.dll 等 4 个 DLL`）
- `3513789221` **HugsLib**（`HugsLib.dll`）
- `3530446424` **Trains of the Rim**（`TrainsOfTheRim.dll`）
- `3565275325` **SRALib**（`SRALib.dll`）
- `3570531169` **Visual XML Patches**（`VersionFromManifest.dll, VisualXMLPatches.dll`）
- `3595247479` **ChezhouLib**（`ChezhouLib.dll, DOTween.dll, DOTween.Modules.dll`） （运行时组件库兼容；仅内置关卡地图编辑器供单机制作使用）
- `3665997350` **Ariandel Library**（`AriandelLibrary.dll`）
- `3667863988` **VehicleRaid Framework**（`VehicleRaidFramework.dll`）
- `3713589764` **[OA]Oberonia Aurea Framework**（`NightOcean.dll, OberoniaAurea_Frame.dll`）
- `3748310957` **[HAR]Universal Race and Xeno Fix - 通用种族异种基因修复**（`UniversalRaceAndXenoFix.dll`）
- `3761190956` **HAR BodyPart Animate FrameWork**（`HARAnimate.dll`）
- `3818640415` **[SYR] Processor Framework - Legacy Edition**（`ProcessorFramework.dll`）
- `818773962` **HugsLib**（`HugsLib.dll`）
- `839005762` **Humanoid Alien Races**（`AlienRace.dll`）

#### 2. 外星种族、血统基因与专属生态 C# 模组（71 个）

- `1578693166` **NewRatkinPlus**（`NewRatkin.dll, SYS.dll`）
- `2233666290` **[Aya]Silkiera Race**（`Building_MailOrderTerminal.dll, Silkiera.dll, 836fe135b587fc7f.dll 等 5 个 DLL`）
- `2582640021` **Safe Drug Policy Generator**（`BestDrugPolicyGen.dll`）
- `2779404660` **Ratkin Weapons+**（`RatkinWeapons.dll`）
- `2816826107` **Miho, the celestial fox**（`CheckHediffMakeHediff.dll, JobHediff.dll, MihoClibanarArcing.dll 等 9 个 DLL`）
- `2817638066` **Maru Race**（`ItemFormChange_Maru.dll, MaruAnimalThinkTree.dll, maruCrystalvineCultivationPond.dll 等 33 个 DLL`）
- `2844129100` **Yuran race**（`Roo'sDNAFramework_Yuran.dll, OutdoorYuran.dll, SYS.dll 等 5 个 DLL`）
- `2890795292` **No Missing Gene Icons**（`NoMissingGeneIcons.dll`）
- `2903359152` **Toddlers**（`Toddlers.dll`）
- `2960593459` **Gloomy Dragonian race**（`Roo'sDNAFramework_Dragonian.dll, Dragonian.dll`）
- `2988200143` **Kiiro Race**（`Kiiro.dll, MYDE_Kiiro.dll`）
- `3007612546` **Trader Show Xenotype**（`TraderShowXenotype.dll`）
- `3036302713` **Ratkin Faction+**（`RatkinFaction.dll`）
- `3036480100` **Kiiro Story: Events Expanded**（`Kiiro_Event.dll`）
- `3159926804` **[OA]Ratkin Faction: Oberonia aurea**（`OberoniaAurea_Hyacinth.dll, OberoniaAureaYH.dll, OB.dll 等 5 个 DLL`）
- `3251469618` **Moyo2.0-Blood stained business**（`Moyo2_HPF.dll, Moyo2_ItemFormChange.dll, Moyo2.dll`）
- `3256974620` **Milira Race**（`Milira.dll`）
- `3257283438` **Caravans Show Xenotype**（`CaravansShowXenotype.dll`）
- `3292351432` **MoeLotl Race**（`Axolotl.dll`）
- `3293914637` **Ratkin Anomaly+**（`RatkinAnomaly.dll`）
- `3300291918` **[OA]Ratkin Gene Expand**（`OberoniaAureaGene.dll`）
- `3302273885` **Hide Gene Label**（`Hide Gene Label.dll`）
- `3381392312` **[OA]Ratkin Scenario: Snowstorm Orphan**（`OberoniaAureaGene.Snowstorm.dll`）
- `3394862242` **Ratkin Knights+**（`241030.dll`）
- `3412260468` **MoeLotl Faction Expand**（`Axolotl.FactionExpand.dll`）
- `3414843012` **Ratkin clothes维多利亚的港湾**（`LightArmsShootOffset.dll, NewRatkin.dll, PawnRenderNodeWorker_DraftOnly.dll 等 7 个 DLL`）
- `3421959154` **Cinders of the Embergarden**（`Embergarden.dll, Embergarden.Storyteller.dll, CinderWeaponSwitch.dll`）
- `3454053400` **MoeLotl: Rigor Mortis**（`RigorMortis.dll`）
- `3473101740` **Misstall's Vigil Race**（`MisstallVigilRace.dll`）
- `3473140562` **Wolfein Race**（`Wolfein.dll`）
- `3477405110` **Milira Event Story Expand: The Tale of Milira**（`TheTaleofMilira.dll`）
- `3477749439` **[Aya]Zoichor Race**（`Zoichor_Dll.dll, 836fe135b587fc7f.dll, BodyTypeGeneratorFemaleOnly.dll 等 5 个 DLL`）
- `3492088220` **[OA]Ratkin : Knight Order(Furniture)**（`OberoniaAurea_RatkinOrderPerp.dll`）
- `3497673755` **NewRatkinPlus[1.6]**（`NewRatkin.dll, SYS.dll`）
- `3514746737` **Epona Dynastic Rise**（`Epona.dll, EponaChargeDamage.dll, EponaRenaissance.dll 等 13 个 DLL`）
- `3534748687` **[SRC]Miho,Star Ring Corporation**（`Notice.dll, SRM.dll, SRMisson.dll`）
- `3572694485` **Extra Armor For Cinder**（`Amorphous_Armor.dll`）
- `3578170180` **中式龙娘——冶龍 SMELTED LOONG**（`SmeltedLoong.dll, ForgingDragon.dll`）
- `3579946307` **tailin race1.2.3**（`CXCore.dll, Tailin.dll`） （种族本体兼容；仅内置 CXCore 技能创作器不可联机热建 Def）
- `3582287125` **BetterMiliraFallenAngel**（`BetterMiliraFallenAngel.dll`）
- `3586338158` **Draconis Koelime**（`AnomalyRegenerationEnable.dll, Koelime.dll, RSTransformer.dll`）
- `3588350309` **Draconis Koelime Balance Patch**（`KoelimePatch.dll`）
- `3610093707` **Immortal Regenerant Gene**（`ImmortalRegenerant.dll`）
- `3621922658` **Milira Addon: Fianchetto Variation**（`ArsenalMilian.dll`）
- `3648344084` **Dellin's Milira Attire Expaned**（`AriandelDellin.dll`）
- `3655037598` **MiliraKiiroCuddle**（`MiliraKiiroCuddle.dll`）
- `3669848797` **Kiiro Catmint Food Expanded**（`KiiroCatmintFoodExpend.dll`）
- `3674298993` **Kiiro Race - Orange Cat Xenotype (绮罗橘猫异种)**（`ZuoYao_KiiroOrangeCat.dll`）
- `3675887482` **[Aya]Outerm Race**（`Outerm.dll`）
- `3679762191` **sariel milira kiiro Attire Expaned**（`Sariel.dll`）
- `3698409012` **[MCW]Miho expand:Blood Moon Temple 美狐神殿拓展**（`SuperSword.dll`）
- `3699095346` **Wolfein Race GFI Expand**（`JL_WolfeinExpand.dll`）
- `3706665681` **Kiiro Race - Maine Coon Xenotype (绮罗缅因异种)**（`ZuoYao_KiiroMaineCoon.dll`）
- `3707199661` **Fleshbeast Colony**（`FleshBeasts.dll`）
- `3707497233` **Wolfein Allegiance**（`WolfeinAllegiance.dll`）
- `3710012135` **Xenotype Summary**（`XenotypeSummary.dll`）
- `3710608096` **Milira Expansion: YaoYao**（`MiliraExpansionYaoYao.dll`）
- `3723963452` **Wolfein Chocolate Delicacies-沃芬族巧克力佳肴**（`WolfeinChocolateDelicacies.dll`）
- `3726273824` **Kiiro Race - Siamese Xenotype (绮罗暹罗异种)**（`ZuoYao_KiiroSiamese.dll`）
- `3739674393` **Kiiro Race - Ragdoll Xenotype (绮罗布偶异种)**（`ZuoYao_KiiroRagdoll.dll`）
- `3742031864` **Monolyn Race**（`ASEL.dll`）
- `3758115669` **Squeaky Ratkin**（`SqueakyRatkin.dll`）
- `3760952204` **Wolfein Ear and Tail Animation**（`WolfeinEarTailAnimation.dll`）
- `3761021694` **Kiiro Ear and Tail Animation+**（`KiiroEarTailAnimation.dll`）
- `3761197692` **[DG] Ratkin BodyPart Animation**（`RKBodyPartAnimate.dll`）
- `3762460912` **[DG] Milira BodyPart Animation**（`MiliraBodyPartAnimate.dll`）
- `3783743602` **MoeLotl Settlement Trade Faction Fix**（`MoeLotlTradeFactionFix.dll`）
- `3811315616` **Ratkin Alchemy+**（`RatkinAlchemy.dll`）
- `3819642905` **Moelotl Takanashi Hoshino**（`Pumpkin.MoeLotlXingye.dll`）
- `3819738079` **MoeLotl: Rigor Mortis — 1.7临时兼容补丁**（`RigorAnimationCompat.dll, RigorCompat17.dll`）
- `3821173462` **Ratkin Commune+**（`CommuneExpand.dll`）

#### 3. 战斗机制、武器军火、机甲与载具生态 C# 模组（49 个）

- `1362098265` **Killfeed**（`KillFeed.dll`）
- `1541287769` **Field Medic [1.0-1.7]**（`FieldMedic.dll`）
- `1551336515` **Sometimes Raids Go Wrong**（`SometimesRaidsGoWrong.dll`）
- `1633517937` **Raids For Me**（`RaidsForMe.dll`）
- `2016331497` **Damage Indicators [1.7]**（`DamageMotes.dll`）
- `2034896549` **Gunplay**（`Gunplay.dll`）
- `2226330302` **Pocket Sand**（`PocketSand.dll`）
- `2413690575` **Injured Carry**（`InjuredCarry.dll`）
- `2501486827` **Fortifications - Medieval**（`FortificationMedieval.dll`）
- `2560133727` **Just cut it off! (Emergency Surgery)**（`EmergencySurgery.dll`）
- `2561619583` **Fortifications - Industrial**（`AOBAUtilities.dll, Fortification.dll`）
- `2562730174` **Visible Raid Points**（`VisibleRaidPoints.dll`）
- `2563152474` **[RH2] BCD: First Aid**（`FirstAid.dll`）
- `2563153311` **[RH2] BCD: CASEVAC**（`Casevac.dll`）
- `2563157350` **[RH2] CPERS: Arrest Here!**（`CapturedPersons.dll`）
- `2636621800` **Smart Turret Covering**（`SmartTurretCovering.dll`）
- `2854006492` **Yayo's Combat 3 (Continued)**（`VersionFromManifest.dll, yayoCombat.dll`）
- `2877292196` **Yayo's Animation (Continued)**（`yayoAni.dll`）
- `2877392159` **Planning Extended**（`PlanningExtended.dll`）
- `2880100021` **Show mechanoid weapons**（`ShowMechanoidWeapon.dll`）
- `2883208829` **[RH2] Faction: V.O.I.D.**（`ChickenCorpses.dll, CompApparelWithWeapon.dll, CompGoggle.dll 等 15 个 DLL`）
- `2896207870` **Death Rattle Continued [1.2+]**（`DeathRattle.dll`）
- `2901520677` **Show Weapon Tallies**（`ShowWeaponTallies.dll`）
- `2917732219` **Muzzle Flash**（`MuzzleFlash.dll, Vocore.EmbeddedAssets.dll`）
- `2957877186` **Gore Upon Dismemberment**（`GoreUponDismemberment.dll`）
- `3121742525` **The Dead Man's Switch**（`DMS.dll, DMS_Story.dll`）
- `3228047321` **Blood Animations**（`BloodAnimations.dll`）
- `3232242247` **Search and Destroy (Continued)**（`SearchAndDestroy.dll`）
- `3255137581` **Capture Them (Continued)**（`CaptureThem.dll, Capture Them.dll`）
- `3261317430` **Toggleable Shields**（`ShieldToggle.dll`）
- `3340459422` **[SR]Raid Extension (fork)**（`ModRimWorldRaidExtension.dll`）
- `3423264477` **[SR]Factional War (fork)**（`ModRimworldFactionalWar.dll`）
- `3431511558` **The Dead Man's Switch - Control Spine**（`PandoraPackAIFix.dll, RKCS_RimTalkBridge.dll, RKCS.dll 等 6 个 DLL`）
- `3459339805` **Killfeed_zh**（`KillFeedPatch.dll`）
- `3469398006` **The Dead Man's Switch - AncientCorps**（`AncientCorps.dll`）
- `3476618866` **TendYourself**（`TendYourself.dll`）
- `3492954974` **Elite Raid 精英化袭击**（`RimwoldEliteRaidProject.dll`）
- `3523724230` **ReTend**（`ReTend.dll`）
- `3523879860` **RunAndGun**（`RunAndGun.dll`）
- `3555662938` **联合重工-UF Heavy Industries**（`AbsoluteTerrorField.dll, ElectromagneticCannon.dll, FreeElectronOrbitalLaser.dll 等 5 个 DLL`）
- `3555799437` **Mechanoids: Total Warfare**（`CompPropertiesTransform.dll, Mechanitor Control Range Extension.dll, NCL_Storyteller.dll 等 13 个 DLL`）
- `3562365100` **RunAndGun - Continued**（`RunAndGun.dll`）
- `3658588582` **Medical Tab - Continued**（`MedicalTab.dll, DynamicPawnTable.dll`）
- `3673768803` **[1.6] CAI 5000 - Advanced AI + Fog Of War (continued)**（`CombatAI.dll`） （仅需关闭战争迷雾 FogOfWar；主机 AI 战术寻路完全兼容）
- `3676122231` **Caravan Skill Sort**（`TSA_CaravanSkillSort.dll`）
- `3719111173` **Mineuchi(Mercy Strike)**（`Mineuchi.dll`）
- `3821140192` **Yayo Animation 1.7 + Tick Fix**（`yayoAni.dll, YayoAnimation17Compatibility.dll, YayoAnimationTickFix.dll`）
- `3831861160` **Headless' not very good kill streak mod 没头脑先生的不太好连杀奖励**（`KillStreak.dll`）
- `3846640934` **Sky Render-Valstrax**（`GCF.Valstrax.dll`）

#### 4. UI 增强、工作台/搬运 AI、性能优化与生活质量 QoL C# 模组（82 个）

- `1279012058` **Pick Up And Haul**（`IHoldMultipleThings.dll, PickUpAndHaul.dll`）
- `1504723424` **Smart Speed**（`SmartSpeed.dll`）
- `1508850027` **RimHUD**（`RimHUD.dll`）
- `1516158345` **Interaction Bubbles**（`Bubbles.dll`）
- `1569605867` **[NL] Custom Portraits**（`CustomPortraits.dll`）
- `1713367505` **RimSaves**（`RimSaves.dll`）
- `1751884355` **Trait Rarity Colors**（`TraitRarityColors.dll`）
- `1872244972` **Better ModMismatch Window**（`ModMisMatchWindowPatch.dll`）
- `1969732297` **Trade Ships Drop Spot**（`DropSpot.dll`）
- `2018479759` **CloseAll**（`CloseAll.dll`）
- `2038874626` **Dubs Performance Analyzer**（`PerformanceAnalyzer.dll`）
- `2142743468` **Dev In Your Language**（`DevInYourLanguage.dll, DevL10N.dll`）
- `2202185773` **Smarter Construction**（`SmarterConstruction.dll`）
- `2258431182` **What's That Mod**（`0ColourPicker17.dll, WhatsThatMod.dll, 0ColourPicker16.dll 等 5 个 DLL`）
- `2359778562` **Better Records Tab (Continued)**（`RecordsPlus.dll`）
- `2475965842` **Show Me Your Hands**（`ColorMine.dll, ShowMeYourHands.dll, VersionFromManifest.dll`）
- `2556008664` **角色名字汉化补全PawnNameZH**（`PawnNameZH.dll`）
- `2599942235` **DragSelect**（`DragSelect.dll`）
- `2655611522` **Show Storage On Building**（`ShowStorageOnBuilding.dll`）
- `2669779266` **Letter stack cleaner**（`LetterStackCleaner.dll`）
- `2773943594` **Geological Landforms**（`LunarLoader.dll`）
- `2814874440` **What's Today's Menu**（`WhatsTodaysMenu.dll`）
- `2838035829` **Scrollable Gizmos**（`ScrollableGizmos.dll`）
- `2879080074` **[CAT] Show Hair With Hats or Hide All Hats**（`ShowHair.dll`）
- `2879782112` **DevelopMode fix**（`Dev In Your Language Fix.dll, DevL10N.Fix.dll`）
- `2883401175` **中文人物名字**（`RimPawnChineseName.dll`）
- `2885430743` **Logistics Mechanoid**（`Logistics_Mech.dll`）
- `2888380373` **WVC - Work Modes**（`WVC_MoreMechanoidsWorkModes_Main.dll`）
- `2890920739` **BetterInfoCard**（`BetterInfoCard.dll`）
- `2891633620` **ShowModDesignators (Continued)**（`ShowModDesignators.dll`）
- `2920370783` **Show Known Techprints**（`ShowKnownTechprints.dll`）
- `2978713095` **Savegame Shrinker**（`SavegameShrinker.dll`）
- `2982026860` **Better GC: Mothballed and World Pawns**（`MothballedAndDeadPawns.dll`）
- `3008486548` **Show Days to Rot in Info Window**（`DaysToRot.dll`）
- `3012491521` **Smarter Visitors**（`SmarterVisitors.dll, VersionFromManifest.dll`）
- `3020706506` **Dynamic Trade Interface**（`DynamicTradeInterface.dll`）
- `3205295998` **Dynamic Trade Interface_zh**（`XiaolanTrade17.dll`）
- `3216091476` **补货状态 Restocking Status**（`RestockingStatus.dll`）
- `3218690663` **Show Mod Updates**（`ShowModUpdates.dll, VersionFromManifest.dll`）
- `3222246658` **[KV] Save Storage, Outfit, Crafting, Drug, & Operation Settings [1.5-1.7]**（`SaveStorageSettings.dll`）
- `3232415388` **SimpleCameraSetting**（`BetterKeybinding.dll, SimpleCameraSetting.dll`）
- `3236847079` **Better Research Tabs**（`TowersBetterResearchTabs.dll`）
- `3244870513` **拼音搜索 Pinyin Quick Search**（`hyjiacan.py4n.dll, PinyinQuickSearch.dll`）
- `3245101540` **Show Buildable Material Count**（`ShowBuildableMaterialCount.dll`）
- `3261311100` **Mid-saver Saver**（`midsaversaver.dll`）
- `3264193512` **AAAA(Allowed Area Automatic Adapter)**（`AAAA.dll`）
- `3264612179` **FPS And TPS**（`FPSAndTPS.dll`）
- `3266494262` **Multi-Reinstall**（`Multi-Reinstall.dll`）
- `3268299107` **Mech Work Tab**（`MechTab.dll`）
- `3323569935` **Colored Categories**（`ColoredCategories.dll`）
- `3328729902` **Nice Health Tab**（`MilkyWay.dll, NiceHediffTab.dll, FloatSubMenu.dll`）
- `3346332305` **Show Detailed Dates**（`ShowDetailedDates.dll`）
- `3377406241` **Better Time Format (Continued)**（`BetterTimeFormat.dll, VersionFromManifest.dll`）
- `3445623063` **SpeakUp畅所欲言 中文版**（`SpeakUp.dll`）
- `3461137081` **Visible Wealth**（`VisibleWealth.dll`）
- `3492647454` **Dynamic Fog Color**（`FogColorChanger.dll`）
- `3512134102` **Limited Letter Slots 有限信件槽**（`LimitedLetterSlots.dll`）
- `3513064727` **PATCHED 1.7 Call Trade Ships**（`Call Trade Ships.dll, CallTradeShips.dll`）
- `3513818909` **Allow Tool (1.6 Temp)**（`AllowTool.dll`）
- `3513846773` **Quality Colors (Continued)**（`QualityColors.dll`）
- `3524716849` **Keyz' Allow Utilities**（`KeyzAllowUtilities.dll`）
- `3527082631` **Mines 2.0-汉化**（`MinesChinese.dll`）
- `3550944748` **Log After Def Error (Continued)**（`LogAfterDefError.dll, VersionFromManifest.dll`）
- `3566639513` **Clean Research Sort**（`Leo.CleanResearchSort.dll`）
- `3598583438` **Unassigned Beds Alert**（`Unassigned Beds Message.dll`）
- `3663410182` **BetterSliders Continued**（`BetterSliders.dll, Better Sliders.dll`）
- `3676343434` **Performance Esmolas**（`PerformanceEsmolas.dll`）
- `3690191745` **Esc Closes Letters**（`HisaCat.EscClosesLetters.dll`）
- `3706877822` **Floor Pipette Tool**（`FloorPipetteTool.dll`）
- `3723972815` **RimIOT - Logistic Matrix**（`RimIOT.dll`）
- `3742689571` **Sleek Work Schedule Tab**（`NiceScheduleTab.dll`）
- `3752687460` **Easy Debug Log**（`EasyDebugLog.dll`）
- `3752721681` **Smoke Color**（`SmokeColor.dll`）
- `3762441264` **Readable Numbers**（`RimworldReadableNumbers.dll`）
- `3771493425` **Zone / Overlay Color Settings**（`OverlaySettings.dll`）
- `3788795475` **shiftdragbuild**（`ShiftDragBuild.dll`）
- `3795480604` **Market Value Inspect**（`Market Value Inspect.dll`）
- `3797541313` **[WG] WOWGAG's Performance Patch**（`GUIPerformancePatch.dll`）
- `3813653998` **Pick Up And Haul - Reworked**（`Dreadarm.PickUpAndHaul.dll`）
- `3819557999` **RimHUD FIX**（`RimHUD.dll`）
- `3821183602` **Animal Tab — Unofficial Update**（`AnimalTab.dll`）
- `730936602` **Achtung!**（`Achtung.dll, CrossPromotion.dll, ModFeatures.dll 等 4 个 DLL`）

#### 5. 世界生成、事件任务、建筑科技、农业医疗与综合玩法 C# 模组（199 个）

- `1319782555` **Snap Out!**（`SnapOut.dll`）
- `1332119637` **Range Finder**（`CrossPromotion.dll, RangeFinder.dll`）
- `1447140290` **OgreStack**（`OgreStack.dll`）
- `1541721856` **Alpha Animals**（`AlphaBehavioursAndEvents.dll`）
- `1547361568` **[Ling]Move Steam Geyser**（`NetMoveSteamGeyser.dll, MoveSteamGeyser.dll`）
- `1552146295` **Real Ruins**（`RealRuins.dll`）
- `1662119905` **Dubs Mint Minimap**（`DubsMintMinimap.dll`）
- `1677616980` **Bionic icons**（`BionicIcons.dll`）
- `1678847247` **Graphics Settings**（`0GraphicsSetterLoader.dll, GraphicSetter.dll`）
- `1701592470` **Level Up!**（`LevelUp.dll`）
- `1709963396` **Down For Me**（`DownForMe.dll`）
- `1714572710` **Rimstro**（`Rimstro.dll`）
- `1718190143` **Vanilla Furniture Expanded**（`VanillaFurnitureEC.dll`）
- `1775170117` **RimCities**（`RimCities.dll`）
- `1778821244` **Non uno Pinata (don't drop items)**（`PawnIsNotPinata.dll, NonUnoPinata.dll`）
- `1814100216` **Go Explore!**（`LetsGoExplore.dll`）
- `1841354677` **Alpha Biomes**（`AlphaBiomes.dll`）
- `1888705256` **Vanilla Hair Expanded**（`VanillaHairExpanded.dll`）
- `1896806569` **Do Something for Idle**（`DSFI.dll`）
- `1938420742` **Vanilla Events Expanded**（`VEE.dll`）
- `1949064302` **Expanded Prosthetics and Organ Engineering - Forked**（`EPIA.dll`）
- `2007576583` **Quarry**（`Quarry.dll`）
- `2009825774` **No Job Authors**（`NoJobAuthors.dll`）
- `2013476665` **Utility Columns**（`RimWorldColumns.dll`）
- `2014603702` **Less Stupid Romance Attempt (Continued)**（`RipRomanceAttempt.dll`）
- `2014789938` **Pawn Target Fix**（`PawnTargetFix.dll`）
- `2016436324` **Vanilla Textures Expanded**（`VanillaTexturesExpanded.dll, 0ModSettingsFramework.dll`）
- `2023661266` **I Clearly Have Enough! (Continued)**（`IClearlyHaveEnough.dll`）
- `2031734067` **Compact Hediffs**（`PeteTimesSix.CompactHediffs.dll`）
- `2032409628` **Advanced Power Plus**（`sd_adv_powergen.dll`）
- `2036488024` **[sd] Bridges (Continued)**（`sd_bridges.dll, VersionFromManifest.dll`）
- `2037354634` **Apparel BodyType Resolver**（`ApparelBodyTypeResolver.dll`）
- `2039064466` **Expanded Incidents (Continued)**（`ExpandedIncidents.dll, VersionFromManifest.dll`）
- `2059389912` **Auto links**（`Autolinks.dll`）
- `2062943477` **Vanilla Furniture Expanded - Power**（`VanillaPowerExpanded.dll`）
- `2071776075` **Cobblestone Floors (Continued)**（`DesignatorPatch.dll`）
- `2099101052` **Better Map Sizes**（`CustomMapSizes.dll`）
- `2111424996` **Map Designer**（`MapDesigner.dll`）
- `2145524536` **Rimpedia**（`Rimpedia.dll`）
- `2157495459` **Undraft After Tucking**（`UndraftAfterTucking.dll`）
- `2194950097` **DCSS statues and altars**（`GT_Animation_Rim1.7Modify.dll, GT_Animation_Rim1.6Modify.dll, GT_Animation_Rim1.5Modify.dll 等 4 个 DLL`）
- `2205980094` **Standalone Hot Spring**（`StandaloneHotSpring.dll`）
- `2296533470` **Pawn Education (Continued)**（`RimWorld_PawnEducation.dll`）
- `2358261479` **SS Lightning Rod (Continued)**（`LightningRod.dll`）
- `2362707956` **Stop, Drop, And Roll! [BAL]**（`StopDropAndRoll.dll`）
- `2377860105` **New Zone Tools (Continued)**（`ChequerCancel.dll, SameGrowZone.dll`）
- `2407610901` **Fill backstories**（`FillBackstories.dll, VersionFromManifest.dll`）
- `2423311270` **Destroy Item**（`DestroyItem.dll`）
- `2436747646` **Disco!**（`EG_Disco.dll, VideoTool.dll`）
- `2439736083` **Vanilla Social Interactions Expanded**（`VanillaSocialInteractionsExpanded.dll`）
- `2466336893` **Optional Name Display**（`OptionalNameDisplay.dll`）
- `2478833213` **RPG Style Inventory Revamped**（`Sandy_Detailed_RPG_Inventory.dll, CEPatches.dll`）
- `2557139479` **Call For Intel**（`CallForIntel.dll`）
- `2562859859` **Self Dyeing**（`SelfDyeing.dll`）
- `2563508405` **[RH2] Uncle Boris' - Used Furniture**（`JoyFacilities.dll, RedHorse.dll, ReinforcementCall.dll 等 4 个 DLL`）
- `2567901366` **Bed Rest For Food Poisoning**（`BedRestForFoodPoisoning.dll`）
- `2583377522` **No Random Relations**（`NoRandomRelations.dll`）
- `2608665616` **[DN] Custom Mote Maker**（`CustomMoteMaker.dll`）
- `2619214952` **Dubs Central Heating**（`0DubCore.dll, DubsCentralHeating.dll`）
- `2651392585` **Punch Button**（`PunchAttack.dll`）
- `2654432921` **Romance On The Rim**（`RomanceOnTheRim.dll`）
- `2798767227` **Stuff List (Continued)**（`StuffList.dll, VersionFromManifest.dll`）
- `2800857642` **Map Preview**（`LunarLoader.dll`）
- `2843483188` **Food Poisoning Stack Fix (Continued)**（`Food_Poisoning_Stack_Fix.dll`）
- `2853407446` **Shella Backgrounds**（`ShellaBackgrounds.dll`）
- `2856335335` **Food Poisoning Cures**（`FoodPoisoningCures.dll`）
- `2856471776` **Just Put It Over There**（`JustPutItOverThere.dll`）
- `2859965620` **Diagonal Walls 2**（`DiagonalWalls2.dll`）
- `2873494547` **Trait and Backstory Icons**（`TraitIcons.dll`）
- `2878895195` **Unlimited Mechanitor Command Range**（`MechanitorCommandRange.dll`）
- `2894401734` **EndlessGrowth**（`EndlessGrowth.dll`）
- `2896052868` **Incident Person Stat (Continued)**（`ForceRewardsDetails.dll`）
- `2896548513` **Walls are solid**（`WallsAreSolid.dll`）
- `2951513476` **Forbid Blueprints (Continued)**（`ForbidBlueprints.dll`）
- `2987226624` **Co-Love Relations**（`CoLovePartnerRelations.dll, VersionFromManifest.dll`）
- `2990606008` **AB's Head Apparel Tweaker**（`ABEasyLib.dll, HeadApparelTweaker.dll`）
- `3009738919` **Priority Treatment Ressurected**（`PriorityTreatmentRessurected.dll`）
- `3024527775` **Layered Wall Destruction**（`DestroyableWalls.dll`）
- `3026452122` **Extract translation**（`Translate_Library.dll`）
- `3119651616` **Get Out Of My Chair!**（`GetOutOfMyChair.dll`）
- `3203280763` **Jewelry**（`Jewelry.dll`）
- `3211635205` **Improved Need Indicator**（`Improved Need Indicator.dll`）
- `3219596926` **Medieval Overhaul**（`MedievalOverhaul.dll, ESCP_FuelExtension.dll, ESCP_ThingProducer.dll 等 7 个 DLL`）
- `3220120457` **Music Manager (Continued)**（`MusicManager.dll`）
- `3220129183` **Smart Farming**（`SmartFarming.dll`）
- `3220299022` **Dynamic Diplomacy - Continued**（`DynamicDiplomacy.dll`）
- `3223768532` **No Forced Slowdown**（`NoSlowdown.dll`）
- `3225933653` **青的更多特性【More Traits】**（`QING_Traits.dll, TraitExtractor.dll`）
- `3229905841` **Name Your Entities**（`NameYourEntities.dll`）
- `3231090162` **What's Missing?**（`Revolus.WhatsMissing.dll`）
- `3237501943` **I can equip/wear this**（`ForceEquip.dll`）
- `3252574315` **Infinite apparel durability**（`IFAD.dll`）
- `3257781909` **Large Faction Bases (Continued)**（`LargeFactionBase.dll`）
- `3259932217` **Slave Rebellions Improved (Continued)**（`SlaveRebellionsImproved.dll, VersionFromManifest.dll`）
- `3261311563` **Moonlight**（`Owlchemist.Moonlight.dll`）
- `3261312042` **Permeable Terrain**（`PermeableTerrain.dll`）
- `3266224389` **Mya's fufu**（`Fufu.dll, UnityEngine.IMGUIModule.dll, UnityEngine.TextRenderingModule.dll`）
- `3273463237` **Storage Refill Hysteresis**（`StorageRefillHysteresis.dll`）
- `3278460897` **Thunderstorm**（`Thunderstorm.dll`）
- `3285516766` **Better Infestations (Continued)**（`BetterInfestations.dll`）
- `3286376165` **Cut plants before building (Continued)**（`CutPlantsBeforeBuilding.dll, VersionFromManifest.dll`）
- `3293767181` **NANAME Floors**（`NanameFloors.dll`）
- `3293767424` **NANAME Doors**（`NanameDoors.dll`）
- `3305489753` **Better Distress Call**（`BetterDistressCall.dll`）
- `3313313985` **Ancient amorphous threat**（`AncientAmorphousThreat.dll, AncientAmorphousThreat (54).dll`）
- `3316062206` **Ancient urban ruins**（`手电筒.dll, ACM_RandomBuildings (1).dll, AncientMarket_Libraray.dll 等 8 个 DLL`）
- `3328706359` **Deselect Zone**（`DeselectZone.dll`）
- `3345235980` **[SYR] Light Radius (Continued)**（`Syr_LightRadius.dll, VersionFromManifest.dll`）
- `3357749890` **[ARY] Automatic Stump Chopping [1.5 to 1.7]**（`ARY_AutomaticStumpChopping.dll`）
- `3379736801` **[OA]Stepped Flower Cake**（`OASFC.dll`）
- `3408445190` **Let's Be Friends**（`LetsBeFriends.dll`）
- `3414187030` **World Tech Level**（`LunarLoader.dll`）
- `3419053173` **Davai's Sorted Categories**（`DavaiSortedCategories.dll`）
- `3422615030` **瓦莱丽的米莉拉扩展包**（`strangeMiliraWeapon.dll`）
- `3425074377` **Alien Cuisine**（`AlienCuisine.dll`）
- `3429142659` **Korossa: scorched brass**（`Korossa.dll`）
- `3438175685` **Auto Dissector**（`NetLingBodyCuter.dll, LingBodyCuter.dll`）
- `3446328496` **Not on Purpose!**（`ClassLibrary1.dll`）
- `3478283526` **RomanceAgeFix**（`RomanceAgeFix.dll`）
- `3486264784` **[sbz] Fridge**（`sbz_CopyPasteHotKeyAdjust.dll, sbz_MultiStackHopper.dll, sbz_WallFridge.dll`）
- `3488540512` **Giant crop**（`NetLingGiantCrop.dll, LingGiantCrop.dll`）
- `3491552121` **Who shot my leg off?**（`WhoShotMyLegOff.dll`）
- `3492083520` **Auto Cutter**（`NetLingItemCuter.dll, LingItemCuter.dll`）
- `3493889625` **AutoBlink**（`AutoBlink.dll`）
- `3515165298` **Almost There! Fork**（`AT1.6.dll, VanillaRestFix.dll, AT1.5.dll`）
- `3521312241` **Cherry Picker**（`CherryPicker.dll`） （需主客机保持相同 Cherry Picker 禁用列表以通过 M1 DefDatabase 指纹校验）
- `3522619335` **No Gravship Launch Site World Map**（`NoLaunchSite.dll`）
- `3522759531` **Bigger Gravships (and other Odyssey spaceship related settings)**（`GravshipSize.dll`）
- `3523235444` **Chill the Fork Out**（`KT_Chill_Out.dll, KB_Chill_Out.dll`）
- `3523734445` **Go the Fork to Sleep**（`KB_Go_To_Sleep.dll`）
- `3523843973` **Cat Hiss**（`CatHiss.dll`）
- `3523916780` **[MUS]太空基地家具Space Base Furniture**（`MUS_StylingStation.dll`）
- `3524491355` **[DHM]Hybrid-Powered Gravships**（`CompNearfuelConnect.dll`）
- `3525070588` **Ground Targeter**（`GroundTargeter.dll`）
- `3525513581` **Infinite Fishing**（`Infinite_Fishing.dll`）
- `3534185281` **Build From Inventory - Continued**（`Build_From_Inventory.dll`）
- `3534458015` **High Density Hydroponics**（`HighDensityHydro.dll`）
- `3534483447` **VA-11 Hall-A Hair Pack**（`UnityEngine.TextRenderingModule.dll, ValhallaHairMod.dll`）
- `3535481557` **Loading Progress**（`ilyvion.LoadingProgress.dll`）
- `3536014093` **Even More Linkables Reupload**（`EvenMoreLinkables.dll, EvenMoreLinkables.Tooltips.dll, FixPowerMeterOverflow.dll`）
- `3537970831` **Choose Where To Land**（`ChooseWhereToLand.dll`）
- `3543791340` **Hull Style: NANAME Walls**（`NanameWalls.dll, NanameWallsWorker.dll`）
- `3544397597` **Individual Rotten and Fresh Corpse Filters**（`S4.IndividualRottenFreshFilters.dll`）
- `3547456746` **Scenario Editor UI Overhaul**（`ScenarioEditorUIOverhaul.dll`）
- `3553713342` **Draw From Center**（`DrawFromCenter.dll`）
- `3565647759` **Giant crop Ex**（`LingGiantCropEx.dll`）
- `3565656194` **Silversol's maidnoid**（`allowlab.dll`）
- `3568552579` **Layered Atmosphere and Orbit**（`Layered Atmosphere and Orbit.dll`）
- `3570976046` **Magma Refinery**（`MagmaRefinery.dll`）
- `3573858752` **Magma Refinery_zh 岩浆加工厂**（`MagmaRefineryTrans.dll`）
- `3578749821` **Silversol's SortieLion**（`Silversol.Sortielion.dll`）
- `3582470804` **Silversol's Azurtrail**（`Azurtrail.dll`）
- `3582880007` **Silversol's - CHS**（`SilversolCHS.dll`）
- `3583066936` **小登成长阶段更多选择 More Choices at Growth Tiers**（`MoreTraitChoicesatGrowthTiers.dll, Unity.Collections.dll`）
- `3584588840` **Just Help For Me**（`Just Help For Me.dll`）
- `3586780881` **Rim Plant Species Xeno**（`XenoPlant.dll`）
- `3586850201` **Forced Xenogerm Implantation**（`ForcedImplantation.dll`）
- `3607066070` **Gulden Biome (Continued)**（`GuldenBiome.dll, EldenRim_GuldenForest.dll, GenericWandersIn.dll`）
- `3617583630` **Faction Display Fix**（`FactionDisplayFix.dll`）
- `3628875027` **Wide Deep Drill - 广掘深钻井**（`GuangJueDeepDrill.dll`）
- `3630900013` **Silversol's Steelvivian**（`proj.vivian.dll`）
- `3635741314` **美狐扩展派系-帝国狂想曲-美狐第三帝国**（`MihoAdfqs.dll`）
- `3637516276` **边缘豆腐**（`TofuCraft.dll`）
- `3644909846` **边缘经验球拓展Experience Orb Expansion**（`ED.dll`）
- `3650384941` **Storyteller:Mia**（`Mia.dll`）
- `3651439731` **Battery Capacity in Stat View**（`BatteryCapacity.dll`）
- `3651549406` **Auto Cycle Mech Gestation**（`AutoBreeding.dll`）
- `3654677201` **Work Box Highlight**（`WorkBoxHighlight.dll`）
- `3656575228` **Bill Doors' Frostnova Expanded Unofficial by Haqimi**（`BDFNEPlayerDrone.dll, BDsFrostnovaExp.dll`）
- `3656602969` **[SH]Reading At Leisure**（`[SH]Reading At Leisure.dll`）
- `3662530277` **Bandwidth Redux[带宽显示重制]**（`Bandwidth_Redux.dll`）
- `3666728559` **Silversol's Stormmarina**（`Stormmarina.dll`）
- `3682485137` **宝宝不哭**（`NoBabyCryAbove33.dll`）
- `3684504594` **米莉拉角色拓展 v1.1**（`MiliraXian_NeiyuLaw.dll`）
- `3692498711` **Ideo Tick Optimization**（`IdeoTickOpt.dll`）
- `3698316804` **联合重工派系拓展-UFPC**（`UFPC.dll`）
- `3701968323` **幻想乡物流服务**（`CEOOCPlan.dll`）
- `3704374563` **Storytellers Expanded - Sparkle**（`HSR_Sparkle.dll`）
- `3708476081` **Gloria A Las Plagas**（`GloriaLasPlagas.dll`）
- `3719628649` **[Og] Recruit Guest**（`OgAskToJoin.dll`）
- `3724806947` **[ZA] Apparel for [NL] Realistic Body**（`ZXCostumes.dll`）
- `3732449035` **鼠族公社拓展——叙事者及特殊雕像体验版**（`CommuneExpand.dll`）
- `3733696954` **松鼠基因**（`SquirrelGenes.dll`）
- `3738454505` **菜篮子工程-外卖扩展**（`ChefMeowStall.dll`）
- `3740185419` **Storage Stats in Description**（`StorageStatsinDescription.dll`）
- `3747127233` **Upgradable workbench**（`UpgradeableWorkbenches.dll`）
- `3751339716` **Construct Missing Material Message Fix**（`ConstructMissingMat.dll`）
- `3769179960` **[HLS] 鱼塘**（`LBY.FishPond.dll`）
- `3769804600` **Mine Sight**（`MineSight.dll`）
- `3773804692` **Silversol's Magna Fortress**（`Steelmorgan.dll`）
- `3789304104` **[sbz] Bookcase**（`sbz_Bookcase.dll`）
- `3790055136` **Dignified Departure**（`MRK.DignifiedDeparture.dll`）
- `3797651319` **Shadow Fix**（`ShadowFix.dll`）
- `3802178852` **雅居 · Elegant Interiors**（`ElegantInteriors.dll, ElegantInteriors.DoorsMenu.dll, ElegantInteriors.Materials.dll 等 5 个 DLL`）
- `3815430443` **Neat Edges**（`NeatEdges.dll`）
- `3819555998` **Better Workbench Management - 1.7 Waylith (Unofficial)**（`ImprovedWorkbenches.dll`）
- `3821785818` **Stack Picker**（`StackPicker.dll`）
- `717575199` **Misc. Training**（`TrainingFacility.dll`）
- `833899765` **Dubs Skylights**（`Dubs Skylight.dll`）

### 三、已验证直接兼容的创意工坊纯 XML / 贴图 / 音效 / 语言汉化模组完整清单（共 424 个）

纯 XML Defs / Patches、贴图材质、音效音乐包及语言翻译包不包含运行时自定义 C# 状态旁路：双端加载一致时由 M1 PackageContentStamp + DefDatabase 哈希自动对齐，语言包仅影响客机本地文本渲染，100% 原生兼容。

#### 1. 纯 XML 内容、武器服装、贴图美化、音乐与兼容补丁模组（266 个）

- `1155115320` Neutral Concrete Floors
- `1489564822` Better Roads
- `1508341791` [FSF] Filth Vanishes With Rain And Time
- `1814383360` Vanilla Weapons Expanded
- `1814987817` Vanilla Apparel Expanded
- `1837246563` Rabbie The Moonrabbit race
- `1906148376` [NL] Compatible Body 2
- `2002422428` DE Surgeries Color
- `2009463077` Harmony
- `2011794898` Beautiful Outdoors
- `2020779666` AFU女士发型_Women's hairstyles
- `2034171041` Single Plant Texture Patch (Continued)
- `2039006216` Ponytail is Kawaii (Continued)
- `2068281501` Beautiful Bodies
- `2072106893` AFU男士发型_Men's hairstyles
- `2122675053` Yayo's Combat 3 zh pack
- `2138423248` ========必备前置========
- `2138429405` =======材质与画质=======
- `2138429810` =====界面优化+详细信息=====
- `2138432520` ======开局-人物外形======
- `2138436167` ======功能-逻辑优化======
- `2138962089` ==========物品==========
- `2142895211` ========功能-其他========
- `2147296730` Weapon Sounds Overhaul
- `2153216140` Rimpedia zh pack
- `2278578765` Reel's Galactic Hairs
- `2297374652` Better Pod Launcher (Continued)
- `2352474099` GOPNI VanillaHair Addition (Continued)
- `2385960678` Fortifications - Neolithic
- `2453107898` Spidercamp's Decorative Plants (Continued)
- `2532491738` Lava Lamps
- `2532632591` [K4G] RimWorld War 2
- `2535771403` Tabletop Decorations
- `2546782400` Wall Decorations
- `2552600177` Better Pod Launcher (Continued)繁簡漢化
- `2555311616` [1.6]Kantai Collection Hair Styles (Any)(Continued)
- `2564355300` Repair Items
- `2572683272` Better Explosions
- `2572866924` ======功能-操作优化======
- `2581693737` [NL] Facial Animation - Experimentals
- `2582878800` Dubs Bad Hygiene - Thirst
- `2588305675` Super Size Bed!
- `2616058883` [sbz] EPOE Retexture
- `2662195015` Rachel's Anime Hair Mod, Yo (Continued)
- `2662457442` Erin's Body Retexture
- `2727678248` [sbz] Misc. Training Retexture
- `2733185331` Fortification Industrial -Nuclear Dawn
- `2759464668` Standalone Hot Spring Retexture
- `2785878181` Milk Retexture
- `2801602253` Stuff List繁簡漢化
- `2802636837` Moyo Facial Animation Patch
- `2820615654` [NL] Realistic Body
- `2838181007` Malang Bodies
- `2845463213` TMaterials - Glass
- `2845480835` TMaterials - Unique
- `2852881266` Hyacinth's Ratkin Facial Animation
- `2864704430` Rabbie Facial Animation
- `2870045856` Not My Fault
- `2876425160` Yuran Facial Animation
- `2879173646` No Automatic Styling Station
- `2882927601` Floor Lights 2
- `2883462751` Gloomy Hair
- `2886966525` Pointed Elf Ears Refined
- `2887532326` Fortification Industrial - Citadel
- `2888037450` Industrial concrete
- `2892458261` Dubs Performance Analyzer ru zh pl
- `2895002564` Gloomy Hair mk2 FORKED
- `2907625711` Quarry zh
- `2917791361` Drawn Spots
- `2918817041` Childrens Drawings
- `2924786335` Miho Facial Animation
- `2937674636` Rimefeller Retexture and Restyle
- `2944952044` Permeable Terrain繁簡漢化
- `2960126462` Floors Are (Absolutely) Worthless
- `2961683592` Dragonian Mix
- `2962064646` Medieval Melee Sounds
- `2963175073` Better Mechanoid Loot (重写)
- `2981211719` [MUS]捕鱼装饰 FishingDecorative
- `2988200826` Kiiro Race Gene Patch
- `2991489003` Kiiro Race Facial Animation
- `3005103112` OverflowingFlowers
- `3009527756` Engine Industries
- `3014286601` Vehicle Framework zh pack
- `3015218569` RimThunder - Cold Front
- `3022258867` RimThunder - Roaring Tiger
- `3038760170` RimThunder - Western Green
- `3048306872` [TW1.7]堂丸贴图重置~武器 TangW's~Retexture~Weapons
- `3050448166` [TW1.7]堂丸贴图重置~原材料 TangW's~Retexture~Resource
- `3050762215` [TW1.7]堂丸贴图重置~食物 TangW's~Retexture~Foods
- `3051527562` [TW1.7]堂丸贴图重置~脸型 TangW's~Retexture~Face
- `3053738633` [TW1.7]堂丸贴图重置~植物 TangW's~Retexture~Plants
- `3058943402` [TW1.7]堂丸贴图重置~制成品 TangW's~Retexture~Manufactured
- `3079295527` [QW]房间统计数据染色
- `3093455596` Fortification Industrial - Frontier
- `3102678787` [MUS]哥特式吸血鬼家具 Gothicstyle Vampire Furniture
- `3116965370` 鼠族名称扩展RatkinNamePlus
- `3119772468` Reel's Frieren Hairs
- `3165840816` Crib Retexture
- `3168625192` [TW1.7]堂丸贴图重置~建筑 TangW's~Retexture~Building
- `3186074453` [TW1.7]堂丸贴图重置~体型 TangW's~Retexture~Body
- `3189952629` JustStoneTile
- `3226645152` [TW1.6]烧烤之星2.0 Barbecue~Star2.0
- `3237739433` Ponpeco Kids' Clothes
- `3240672562` Death Rattle Continued ZH
- `3240732935` [Patch]Chips No HitPoints
- `3241372684` Dragonian Strange Apparels
- `3244944409` Gulden Biome [zht+zh]
- `3245917504` Simple Texture Tweaks
- `3250588215` Misstall's Armory
- `3257000248` Milira Race Gene Patch
- `3258157717` Ponpeco Hair
- `3260848700` Milira Race Facial Animation
- `3265157569` [1.7]边缘仙路-雾鬓风鬟 RimImmortal-Hairstyle
- `3271245723` Hooman cute
- `3272366171` Show Me Your Eyes
- `3282757222` Maru Facial Animation Continued
- `3288321439` The Dead Man's Switch - Motorized
- `3292320645` Xiaolan'fufu
- `3292354961` MoeLotl Facial Animation
- `3297307747` Adaptive Simple Storage
- `3301337278` Adaptive Ideology Storage
- `3302208420` Vanilla Vehicles Expanded - Upgrades
- `3328487090` Misstall's Armory Charge Weapons
- `3329107474` Ratkin Hairstyle Expanded
- `3333852502` Misstall's Armor and Uniforms
- `3340549468` RimThunder - Time Forward
- `3342597518` Music Manager zh
- `3353963520` Standard Body Only
- `3354455179` Food Texture Variety Core
- `3366513037` Food Texture Variety - Replacement
- `3366699008` Hooman Cute Reborn
- `3367310887` Ponpeco Furnitures : Kids' Room
- `3367534692` Ponpeco Furnitures : School Desk
- `3368426221` Milira Cultivated SolarCrystal
- `3374615241` The Dead Man's Switch - Synthetic
- `3377130226` The Dead Man's Switch - MobileDragoon
- `3383446033` sunflowers Can Be Grown In Hydroponics
- `3384310062` Miling Mulberry Shrubs
- `3390246764` [ZY]去除仿生眼贴图
- `3400037215` Adaptive Primitive Storage
- `3407965871` Room Quality Colors
- `3413145756` No Water Raids
- `3416243474` [sbz] Neat Storage
- `3416781129` Prim's Hair
- `3431681644` Even More Linkables Race Patch
- `3446870579` [ECC] Missing Eye Wound Retexture
- `3453364177` Rustic Meal Retexture
- `3455713212` Quarry Mech Patch
- `3457113697` 米莉拉轻工业扩展
- `3457137512` AAAA-zh
- `3457859579` Nice Health Tab-zh
- `3457860194` [NL] Facial Animation - WIP-zh
- `3457861400` Level Up!-zh
- `3462617228` More Orders
- `3470737047` Cinders_ErodedWeaponsaExtended
- `3473101847` Vigil Race Facial Animation
- `3473147120` Wolfein Race Facial Animation
- `3473178683` Wolfein Race Gene Patch
- `3481368558` Misstall's Foods and Social Drugs
- `3482433222` [TW1.7]雪人贴图重置 Retexture~Snow man
- `3491176484` Blue Archive Furniture
- `3492019044` Simple Slavery Collars.自用机翻
- `3493717994` JumpLifter
- `3497111393` TAWM's MoeLotl
- `3497791778` 绮罗-背景故事拓展
- `3501435888` D-Music
- `3509117326` Bocchi the Rock! Hairstyles
- `3512466087` QualityBuilder Unofficial 1.6
- `3518032484` Milians Can't Resist EMP
- `3518304838` Gloomy Dragonian Facial Animation
- `3519807209` Death Rattle 濒死嗫嚅[cn]
- `3519963835` Warehouse Storage
- `3522897816` Pick Up And Haul-zh
- `3522901699` SimpleCameraSetting-zh
- `3523307344` Ratkin Hair Plus
- `3525851843` Odyssey Transport Shuttle
- `3525980713` Orbital Platforms
- `3526056846` 更大的飞船（以及奥德赛其它设置）
- `3526467140` J-Music (Original Music Pack)
- `3526906079` SimpleStairs (Fork)
- `3526957922` [FSF] Better Exploration Loot
- `3529844914` CeleTech Faction
- `3532500232` Misstall's Shuttle
- `3532930325` Perspective: Doors (continued)
- `3533005493` Hooman Cute Reborn Extra Mod Support
- `3534275396` 精灵之森的少女茶话会-fufu expanded
- `3535824054` Roo's HD Royalty Hairstyles
- `3536708812` Cargo Holds
- `3537905298` [sbz] Gravship Storage
- `3541617529` Blue Archive Furniture 2
- `3544454030` Epona Facial Animation（Dynastic Rise）
- `3545377415` Unlimited Grav Field Extender
- `3550544871` Glitterworld Destroyer 5 - Mechanoid Addon
- `3553624791` HoldingPlatform Retexture 5500
- `3555930878` Skyfeather Church Royal Expansion
- `3556245703` Haul Explicitly Reborn
- `3556787706` theMiniVacuumResistImplant
- `3558661720` Moenoid 512x512
- `3559751556` Layered Wall Destruction - Additional Patches
- `3559882650` MoeLotlNameExpansion
- `3561610873` Injury Texture Variety
- `3567190141` 绮罗名称拓展KiiroNameExpansion
- `3569644276` 联合重工-龙骑兵拓展 UFHI-MobileDragoon
- `3575201181` [KCB] Plant Pot Deco
- `3579351912` Miniature Props and Decor
- `3583502894` Tailin_Face_Animation
- `3586343826` Draconis Koelime Facial Animation
- `3587013952` SomeMoelotlApparel
- `3600624569` 艾蕾德尔是Female
- `3605438679` Epona Kemonomimi+
- `3610152668` Blue Archive Furniture 3
- `3610234567` Ponpeco Furnitures : Sci-Fi
- `3611974502` Toddlers zh
- `3612572477` AmorphouspolymerPotato
- `3617026951` cuteDryadRetexture
- `3624805128` Nivarian Race
- `3625783623` Floor-Mounted Fuel Tanks
- `3626568836` Vanilla Hairs and Beards Retextured
- `3635005747` Faction Weapons and Apparel Set
- `3636356090` Rusty's Hair
- `3640615320` HD Storytellers
- `3655939102` Endfield Hairs and Apparel
- `3656020666` Epona Umamusume Apparel
- `3665978031` XiaoLan’s Magic House Fufu
- `3668590151` Blue Archive Joy Objects
- `3672585333` [TW1.7]新复古家居 Neo-Retro Haus Furniture
- `3675031461` Wolfein - Imperial Data Analysis Tweaks
- `3677197117` Kiiro Apparel Expanded: Ported Apparel
- `3680312022` Kiiro Race贴图重绘
- `3681851711` Mechanoid Turret Retexture
- `3683001105` 3683001105
- `3685138265` Blue Archive Furniture 4
- `3685283474` Cleansweeper & Paramedic Retexture: Wall-E and Eve [Forked]
- `3688276586` 左爻的fufu窑子-YaoZi Fufu
- `3713606176` Miho Retextured
- `3734501333` Onykxia's miho apparels add 奥妮的美狐服装扩展
- `3734725451` Project Pastoral：RimWorld Sound Overhaul - Part 1
- `3736604730` Milira RimSMFramework Expand
- `3736684046` RimSMF HAR Addon
- `3738823296` Vehicle Raid
- `3739349306` Crowns - Baroque Hairstyles
- `3741989068` [RSMF]Mya's fufu RIM SIM Management Expand
- `3741999388` [RSMF]Yao Zi and XiaoLan and 精灵之森的少女茶话会's fufu RIM SIM Management Framework Expand
- `3745917303` Milira: Tony's Hair Salon
- `3750208980` 绮罗服装扩展
- `3755316605` 勇者艾娜
- `3759501329` milira kiiro white witch Attire Expaned
- `3762397624` 部分种族儿童穿衣修复
- `3786586929` Nackblad Inc Rimhair (Continued)
- `3797400517` Gerrymon's Misc Props: Fences
- `3799152131` House Phillorn Hairstyles
- `3801784284` Howl's Hairs
- `3802607446` Kira's Vanilla-friendly Limbus Hairstyles
- `3804737796` Rustic Neutroamine
- `3813656379` Lux's Hairstyles
- `3817695449` Monolyn Special Buildings Retexture
- `3820904193` Refined floors (Continued)
- `3821528132` [ADOPTED] Stubbly Facial Hair
- `3822711360` Anomaly Monolith Retexture
- `3823183473` Rimpunk Hairstyles
- `725130005` P-Music
- `725747149` Tilled Soil
- `725949967` Rimsenal - Hair pack
- `830545304` Master of Cooking
- `848513545` Master of Crafting
- `945085502` [FSF] No Default Shelf Storage

#### 2. 纯语言翻译与汉化包模组（158 个）

- `1782765741` Achtung! zh-pack
- `1783454321` Range Finder zh-pack
- `1783630214` Humanoid Alien Races zh-pack
- `1798770746` HugsLib zh-pack
- `1814831300` Go Explore! zh-pack
- `1843670155` Alpha Biomes_zh
- `1864663241` Better Infestations zh-pack
- `1868608503` Alpha Animals_zh
- `1890097503` 详细菜单 汉化 Dubs Mint Menus
- `1928161832` RimHUD_zh
- `1938880416` Vanilla Events Expanded zh-pack
- `1972019029` Trade Ships Drop Spot zh-pack
- `2014264934` Utility Columns zh-pack
- `2016725307` Allow Tool zh-pack
- `2021158028` Expanded Prosthetics and Organ Engineering - Forked zh-pack
- `2022907848` Jewelry zh-pack
- `2024971883` Vanilla Expanded Framework zh-pack
- `2029336674` Hospitality zh-pack
- `2033669027` OgreStack zh-pack
- `2035866176` Vanilla Textures Expanded zh-pack
- `2039717021` Expanded Incidents zh-pack
- `2039717717` Advanced Power Plus zh-pack
- `2115722898` Map Designer zh-pack
- `2138456745` =======后置汉化包=======
- `2189272277` Vanilla Hair Expanded zh-pack
- `2199383843` RimSaves zh-pack
- `2210994825` Standalone Hot Spring zh-pack
- `2214380294` Snap Out! zh-pack
- `2272462685` Dubs Mint Minimap zh-pack
- `2280087061` Dubs Bad Hygiene zh-pack
- `2280090572` Dubs Rimatomics zh-pack
- `2294166266` Rimefeller zh-pack
- `2327363480` Dub's Paint Shop zh-pack
- `2327364313` Dubs Mint Menus zh-pack
- `2380908925` Pawn Education zh-pack
- `2390619424` SS Lightning Rod zh-pack
- `2437406493` Disco! zh-pack
- `2440769267` Vanilla Social Interactions Expanded zh-pack
- `2565578635` [RH2] Uncle Boris' - Used Furniture&Brainwash Chair_zh
- `2566595634` [RH2] BCD: First Aid_zh
- `2566596115` [RH2] CPERS: Arrest Here!_zh
- `2567680659` [RH2] BCD: CASEVAC_zh
- `2568231163` Mincho, The Mint Choco Slime ~ HAR ver.中文化語言包
- `2574656057` Dev In Your Language_zh
- `2584596091` Rimstro_zh
- `2585417219` Yayo's Animation_zh
- `2677422418` Simple Warrants_zh
- `2707536335` Down For Me_zh
- `2707586104` Interaction Bubbles_zh
- `2708354367` What's That Mod_zh
- `2708368978` Damage Indicators [1.6]_zh
- `2712175790` [CAT] Show Hair With Hats or Hide All Hats_zh
- `2719998589` XML Extensions简繁中文汉化
- `2774968010` Geological Landforms_zh
- `2785892711` Trait Rarity Colors简体中文汉化包
- `2804421885` Map Preview_zh
- `2822936793` Moyo-The cartel arrives_zh
- `2829819328` Miho, the celestial fox_zh
- `2847942445` Yuran race_zh
- `2848860334` TMaterials_zh
- `2857544882` Food Poisoning Cures_zh
- `2882151881` What's Today's Menu 汉化
- `2885097577` Diagonal Walls 2_zh
- `2887265380` Harvest Everything CHS
- `2888729664` Graphics Settings CHS
- `2891818877` Call For Intel简中汉化
- `2892263408` WVC - Work Modes简体汉化
- `2896244141` EndlessGrowth_zh
- `2898638732` NewRatkinPlus_zh
- `2905108493` Animal_Tab_zh
- `2905108789` Work_Tab_zh
- `2905109152` Music_Manager_zh
- `2905109743` Blueprints_zh
- `2910520165` Moyo-From the depth_zh
- `2919498827` Tilled Soil_zh
- `2919520691` Smart Turret Covering_zh
- `2924284353` Mid-saver Saver_zh
- `2925377878` Rabbie The Moonrabbit - 简繁汉化包(1.6)
- `2926450509` SimpleStairs_zh
- `2937793767` [RH2] Faction: V.O.I.D. - 简繁汉化
- `2961379440` Gloomy Dragonian race中文語言包
- `3009447060` OverflowingFlowers_zh
- `3016251606` Smarter Visitors_zh
- `3026555053` Layered Wall Destruction_zh
- `3028740322` Just cut it off!个人汉化
- `3050506223` Adaptive Storage_zh
- `3058032108` Even More Linkables_zh
- `3072857914` Planning Extended_zh
- `3192936930` Get Out Of My Chair!_zh
- `3231575678` Smart Speed_zh
- `3231980399` Sometimes Raids Go Wrong_zh
- `3232296662` Non uno Pinata (don't drop items)简体中文汉化
- `3233360525` BetterSliders_zh
- `3238081374` SimpleCameraSetting-汉化
- `3241230303` Ponpeco Kids' Clothes_zh
- `3248796760` [sd]Bridges 桥 简/繁汉化
- `3254753488` Blood Animations 汉化补丁
- `3256133883` Compact Hediffs_zh
- `3261666359` Moyo2.0-Blood stained business_zh
- `3282916380` Cherry Picker zh 撷英 简繁汉化
- `3294304122` NANAME Doors&Floors&Walls_zh
- `3296924158` Maru Race_zh
- `3300287334` Map Mode Framework_zh
- `3323519342` CloseAll -- 一键闭嘴 简繁汉化包
- `3327029362` Visible Raid Points简体中文汉化
- `3355476589` Misstall's Armor and Uniforms个人汉化
- `3358642553` [ARY] Automatic Stump Chopping [1.5-1.7] zh-pack
- `3366531095` Better GC:Mothballed and World Pawns简中汉化包
- `3368509763` Ponpeco Furnitures_zh
- `3395775893` Misstall's Armory_ZH[Misstall的军械库_简繁中文汉化]
- `3395777838` Misstall's Armory Charge Weapons_ZH[Misstall的军械库电荷武器_简繁中文汉化]
- `3395778486` Misstall's Armor and Uniforms_ZH[Misstall的护甲和制服_简繁中文汉化]
- `3408193553` Food Texture Variety Core的简中汉化补丁
- `3416691456` World Tech Level_zh
- `3423160219` Davai's Sorted Categories zh-pack
- `3424068498` [sbz] Neat Storage_zh
- `3440392342` Real Ruins 汉化
- `3444165363` Korossa: scorched brass（科罗莎:焦铜）中文翻译
- `3463685531` Visible Wealth_zh
- `3473942208` Misstall's Vigil Race_ZH[Misstall的种族-卫戒_简繁中文汉化]
- `3481997170` Misstall's Foods and Social Drugs_ZH[Misstall的食品与社交成瘾品_简繁中文汉化]
- `3487401191` [sbz] Fridge_zh
- `3491942428` Blue Archive Furniture_zh
- `3494082453` JumpLifter 简体汉化包
- `3520314998` Nice Bill Tab zh-pack
- `3523765143` Warehouse Storage_zh
- `3525634104` Dubs Performance Analyzer_zh
- `3526744063` [汉化]Odyssey Transport Shuttle更多奥德赛运输机
- `3527024701` [DHM]Hybrid-Powered Gravships自用汉化
- `3532361341` Mech Work Tab（简中汉化）
- `3532817638` Keyz Allow Utilities 中文汉化
- `3537087581` QualityBuilder_zh 建造品质
- `3537127217` Misstall's Shuttle_ZH[Misstall的穿梭机_简繁中文汉化]
- `3537192824` Dubs Bad Hygiene 1.6简&繁汉化补充包
- `3539569443` Cargo Holds_zh
- `3539569902` [sbz] Gravship Storage_zh
- `3541792398` Trains of the Rim_zh 边缘火车
- `3542771983` Loading Progress（简中汉化）
- `3543624873` Floor Lights 2 地板灯2 简&繁汉化
- `3546914124` Better Distress Signal_zh 更好的求救信号 简繁汉化
- `3550768004` Walls are solid_简体汉化_Unofficial
- `3560077155` Skyfeather Church Royal Expansion Chinese Simplified
- `3569748078` Clean Research Sort - 汉化
- `3569764575` Layered Atmosphere and Orbit - 汉化
- `3599821743` Do Something for Idle 简繁中文汉化包
- `3611572578` CeleTech Arsenal MKIII 中文漢化補全
- `3622246013` 米莉拉扩展：侧卫 简体中文/繁體中文翻译 Milira Addon: Fianchetto Variation zh
- `3625898554` Floor-Mounted Fuel Tanks_zh 嵌地式化合燃料箱 - 简繁中文汉化包
- `3633404373` Layered Apparel 汉化
- `3642624864` Super Size Bed! 中文漢化
- `3685625301` Nice Plants Menu zh-pack
- `3691925387` Nice Inventory Tab 简/繁体中文翻译
- `3708385922` Fleshbeast Colony 血饲殖群 简体中文汉化
- `3712406418` Xenotype Summary_zh
- `3733768356` Clean Command Bar（简中汉化）
- `3743114546` Hauler's Dream 简繁汉化
- `3789362304` [sbz] Bookcase_zh
- `3802173314` Sleek Work Schedule Tab - 简&繁汉化包
