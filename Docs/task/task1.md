# Task 1：通用兼容底座强化与《中世纪大修》联机适配

## 目标模组与本地路径

- 本体：Medieval Overhaul（D:\Steam\steamapps\workshop\content\294100\3219596926，含 1.7\Source 完整源码）
- 前置依赖 1：[SYR] Processor Framework - Legacy Edition（D:\Steam\steamapps\workshop\content\294100\3818640415）
- 前置依赖 2：Vanilla Expanded Framework（D:\Steam\steamapps\workshop\content\2023507013）

---

## 一、已由现有架构原生覆盖（无需额外改动）

1. **主机独占 Tick 模拟**：风车/水车转速加成（`ActiveProcess_CurrentWindFactor` / `ActiveProcess_CalcSpeedFactor`）、皮革与屠宰产物（`CompProcessor_TakeOutProduct`）、冰雪融化（`CompMeltable`）、巨魔再生（`Comp_TrollRegen`）、矿井虫巢（`StorytellerComp_MineshaftInfestation`）、中世纪攻城 AI（`LordJob_MedievalSiege`）、怪物分裂掉落（`DeathActionWorker_MonsterSplit`）均只在主机执行，生成物经 `ThingSpawnScribe` 同步。
2. **组件存档与单选状态刷新**：`CompProcessor`、`CompRefuelableCustom`、`CompRefuelableStat`、`CompStoreFuelThing`、`CompSlop`、`CompQuestFinder` 均实现 `PostExposeData()`，客机单选建筑时通过 120ms `InspectRefreshRequest` 更新进度、燃料与锅内食材。
3. **直接生效按钮、右键与账单**：杂烩锅取餐按钮（`Command_RetrieveSlop` 1/5/10 份）、清空锅按钮、加工台立即清空按钮（`emptyNowGizmo`）、自动加燃料开关（`Command_Toggle`）、右键取餐、右键抄写台联络（`Building_ScribeTable`）及普通工作台 `BillStack` 均走现有通用意图漏斗。

---

## 二、通用底座改造项（3 项，一次性覆盖同类 Mod）

将原版与《中世纪大修》中的共性问题合并收敛为 RimStream 的三项通用能力，避免按单个 Gizmo 或单个 `ITab` 编写特判补丁。

### G1 · M1 握手增加已解析 `DefDatabase` 指纹校验

- **对应问题**：`MedievalOverhaul_Settings`（`leatherChain`、`woodChain`、`clothChain`、`metalChain`、`slopDispenser` 等）在启动期决定 `DefGenerator_GenerateImpliedDefs_PreResolve` 是否生成衍生皮革/木材 Def 以及 `PatchOperation_ToggleSettings` 是否生效；现有 `PackageContentStamp`（Source\Net\PackageContentStamp.cs:10）只校验安装目录文件与程序集 MVID，不校验配置引起的 `DefDatabase` 差异。
- **修改落点**：Source\Net\HandshakeProtocol.cs、Source\Core\RimStreamSession.cs、Source\Net\HandshakeCoordinator.cs（同步更新 Tests\Net）。
- **实现方案**：
  1. 在 `ModManifest`（或握手扩展校验字段）中增加运行期核心 `DefDatabase` 排序后的 `defName` 集合摘要（至少覆盖 `ThingDef`、`RecipeDef`、`HediffDef`、`JobDef`）。
  2. 双端 `ModManifest.Compare` 在模组列表一致后继续比对 Def 集合指纹；不一致时在拒绝详情中明确指出 Def 表差异（提示检查双端 ModSettings 开关），阻断进图避免 `Scribe` 反序列化报错。

---

### G2 · 通用 `Gizmo -> FloatMenu / Dialog_Slider` 主机捕获与客机代弹桥

- **对应问题**：`Command_ProcessInput_Prefix`（Source\Commands\UniversalIntentPatches.cs:197）拦截除 `Designator` 和 `Targeter` 外的所有 `Command` 并交由主机直接运行 `primaryCmd.ProcessInput()`（Source\Commands\NativeUniversalExecutors.cs:131）。凡在 `ProcessInput` 内弹出二级交互窗的按钮，窗口均会错误弹在主机屏幕，影响：
  - 原版 `RimWorld.Command_SetTargetFuelLevel`（燃料上限滑条）
  - 中世纪大修 `Command_SetTargetFuelLevelCustom` / `Command_SetTargetNutritionLevel`（D:\Steam\steamapps\workshop\content\294100\3219596926\1.7\Source\MedievalOverhaul\Medieval Overhaul\Gizmo\Command_SetTargetFuelLevelCustom.cs:12）
  - 中世纪大修 `CompQuestFinder` 选任务与选矿物 `FloatMenu`（同目录 ThingComps\CompQuestFinder.cs:143）
  - 加工框架 `ProcessorFramework.Command_Quality` 左键目标品质菜单（D:\Steam\steamapps\workshop\content\294100\3818640415\1.7\Assemblies\ProcessorFramework.dll）
- **修改落点**：Source\Net\PacketType.cs、Source\Commands\UniversalIntentProtocol.cs、Source\Commands\CommandSessionBridge.cs、Source\Commands\RemoteActionContext.cs、Source\Commands\NativeUniversalExecutors.cs、Source\Commands\UniversalIntentPatches.cs（同步更新 Tests\Commands）。
- **实现方案**：
  1. **主机弹窗捕获上下文**：在 `ExecuteGizmo` 调用 `primaryCmd.ProcessInput()` 期间激活临时捕获标记，Hook `WindowStack.Add(Window)`：
     - **分支 A（弹出 `FloatMenu`）**：阻止在主机入栈，按 `(peerId, sessionId)` 缓存该 `FloatMenu` 与选项列表，向发起请求的客机下发各选项的 `(Index, Label, Disabled, Tooltip)`；客机在本地弹出原生 `FloatMenu`，点击第 `i` 项后回报 `(sessionId, i)`，主机校验归属与未过期后执行 `options[i].action()` 并触发目标实体刷新。
     - **分支 B（弹出 `Dialog_Slider`）**：阻止在主机入栈，提取 `from`、`to`、`curValue`、`roundTo`、步进展示文本及 `confirmAction` 绑定为会话，下发给客机弹出原生 `Dialog_Slider`；客机点确定回传整数值，主机调用 `confirmAction(value)` 并刷新对应多选实体。
     - **分支 C（无弹窗命令 / `Targeter` 命令）**：保持现有立即执行与 `NotifyThingRefreshed` 行为。
  2. **超时与清理**：主机侧按 `peerId` 限制待确认菜单/滑条会话数量与过期时间；Peer 断线或切换 Epoch 时清理残留委托，防止内存持有过期地图引用。
  3. **纯本地自定义窗按钮预留入口**：保留显式本地放行判定接口，供后续只弹自由输入窗口（非 `FloatMenu`/`Dialog_Slider`）的第三方 Gizmo 走客户端本地开窗 + `CustomModSync` 提交，避免弹出到主机屏幕。

---

### G3 · 非 Pawn 建筑 `ITab` 通用 Scribe 脏同步与单组件原位刷新

- **对应问题**：当前仅对 `ITab_Entity`（Source\Commands\ColonyStateSync.cs:218）和畜栏/风力机页签（Source\Commands\RenameAndAnimalSync.cs:115）逐个挂载同步钩子。下列建筑页签均直接修改 `ThingComp` 字段且未走 `StorageSettings`/`BillStack`，在客机操作会被主机状态回滚：
  - `ProcessorFramework.ITab_ProcessSelection`（18 座加工建筑、71 条工序的启停、`ClearAll`/`AllowAll` 与原料过滤勾选）
  - `ProcessorFramework.ITab_ProcessorContents`（工序行内 `Widgets.Dropdown` 切换 `ActiveProcess.TargetQuality`）
  - 中世纪大修 `ITab_Fuel`（鸟桩、蜂箱、25 种灯具的 `CompRefuelableCustom` / `AllowedFuelFilter`）
  - 中世纪大修 `ITab_StewPot`（3 种杂烩锅的 `CompRefuelableStat` / `AllowedFuelFilter`）
- **修改落点**：Source\Sync\ThingScribeSerializer.cs、Source\Sync\HostSyncPublisher.cs、Source\Sync\ClientSyncApplier.cs、Source\Commands\ColonyStateSync.cs、Source\Commands\RenameAndAnimalSync.cs。
- **实现方案**：
  1. **单组件原位刷新能力**：补充针对目标 `ThingComp` 的安全原位刷新路径（`TryRefreshExposableInPlace` 刷新特定下标/类型 `ThingComp`，再视 `drawerType` 标脏网格）。**禁止对带运行中状态（如 `CompProcessor.activeProcesses`）的建筑整实体执行 `TryRefreshThingInPlace`**，避免重走 `PostDeSpawn`/`PostSpawnSetup` 导致 `speedFactor` 等运行时缓存被清零。
  2. **通用 `ITab` 脏检测钩子**：在 `InspectTabBase.DoTabGUI()` 统一拦截非 `Pawn` 的选中 `Thing`（排除已由专用通道接管的 `ITab_Storage`、`ITab_Bills` 等原版页签）：
     - 以选中对象集（支持 `ITab_ProcessSelection` / `ITab_Fuel` / `ITab_StewPot` 对多选同类建筑批量修改的场景）各实体的 `ThingComp` Scribe 序列作为基线。
     - 当玩家在交互窗口内产生更改（包括 `FillTab` 内直接勾选/按钮点击，以及由 `Widgets.Dropdown` 弹出的 `FloatMenu` 回调在下一帧改写 `ActiveProcess.TargetQuality` 的场景），客机对比最近一次远端基线哈希发现差异时，将变更的 `(MapId, ThingId, CompIndex, CompTypeFullName, Xml)` 上行主机。
     - 同步窗口保护：客机待确认或刚上行组件修改的短窗口内，暂缓 `InspectRefresh` 覆盖同一组件的旧状态，防止 120ms 轮询提前回滚用户操作。
  3. **主机校验与广播**：主机校验权限、地图与目标实体存活及组件类型匹配后，通过 `TryRefreshExposableInPlace` 原位应用并触发广播刷新（需同步处理 `CompProcessor` 这类依赖 `PostLoadInit` 恢复图形/速度缓存的边界校验）。

---

## 三、《中世纪大修 + 加工框架》专项核查点（随 G1–G3 一并验收）

1. **多选批量过滤行为**：`ITab_Fuel` 与 `ITab_StewPot` 在选中多个同类建筑时会通过 `_cachedFuelBuildings` 同步修改多座建筑的 `AllowedFuelFilter`，`ITab_ProcessSelection` 同样基于 `Find.Selector.SelectedObjects` 批量改写多台 `CompProcessor`。G3 上行收集范围必须覆盖当前 `AllSelObjects` 中所有受影响的同类建筑，而非只取 `SingleSelectedThing`。
2. **`CompProcessor` 下拉框与热更新安全**：在 `ITab_ProcessorContents` 中切换某条 `ActiveProcess` 的目标品质、或在 `ITab_ProcessSelection` 点击 `ClearAll`/`AllowAll` 时，确认主机未丢弃 `innerContainer` 与 `activeProcesses` 的进行中进度且画面悬浮品质图标实时同步。
3. **`CompQuestFinder` 与 `Building_QuestScanner`**：通过 G2 弹窗选定任务目标或目标矿物后，验证主机触发的扫描任务与生成的 `Quest` 通过 `WorldEventSync` / `MapSubstateKind.Quests` 正常落到客机。
4. **范围边界**：本任务单聚焦通用底座（G1–G3）与《中世纪大修》体系闭环；`RimTalk` 的运行时 `PlayLog`/气泡同步与独立输入窗（`CustomDialogueWindow`、`PersonaEditorWindow`）另立独立适配任务处理。

---

## 四、验收清单

1. **单元测试**：
   - `Tests\Net` 新增双端 `DefDatabase` 指纹不一致拒连用例。
   - `Tests\Commands` 新增 `FloatMenu` 会话回传、`Dialog_Slider` 回传校验与过期会话清理用例。
   - `Tests\Sync` 新增单 `ThingComp` 原位刷新（非整 `Thing` 重建）编解码与幂等测试用例。
2. **实机双端验收（主机 + 镜像客机）**：
   - **回归检查**：原版需燃料建筑的 `Command_SetTargetFuelLevel` 滑条、畜栏/风力机过滤页签工作正常且主机无多余弹窗。
   - **中世纪大修检查**：
     - 两端 `MedievalOverhaul_Settings`（如 `leatherChain`）故意设不同时，M1 握手明确拒绝并提示差异；一致时成功入图。
     - 客机操作 `ITab_ProcessSelection`（启停工序、全清/全选、原料勾选）、`Command_Quality` 与 `ITab_ProcessorContents` 目标品质选择，主机立即生效且客机 120ms 轮询后不回滚。
     - 客机操作鸟桩/蜂箱 `ITab_Fuel`、杂烩锅 `ITab_StewPot` 与 `Command_SetTargetFuelLevelCustom` / `Command_SetTargetNutritionLevel` 滑条，主机屏幕不弹任何窗、目标值与过滤列表正确落盘并在双端同步显示。
     - 客机点击探索工作台（`DankPyon_QuestFinder`）选任务/矿物菜单，主机不弹窗且能成功切换 `currentQuest`/`targetMineable`。
