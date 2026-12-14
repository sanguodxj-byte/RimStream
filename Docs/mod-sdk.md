# RimStream Mod 兼容适配指南（SDK v1）

RimStream 采用 **Host-Authoritative Mirror World（主机权威镜像世界）** 架构。绝大多数第三方 Mod（含自定义建筑、工作台、技能、生物、载具、过滤器与右键菜单）**无需修改一行代码**即可自动工作；仅在 Mod 包含**自定义弹窗 UI 写入状态**或**绕过原生 Gizmo/Ability/Designator 的自定义命令**时，才需要通过本文档提供的轻量声明式 API 接入。

<a id="compat-v8"></a>
## 协议 v8 的兼容边界

v8 要求主客机同步更新，v7 无法加入。第三方 Mod 的程序集仍通过软反射发现，SDK 的公开注册方式不变。

- `DesignatorInvoke (35)` 的格子数量改为 32 位，允许一次发送最多 1,048,576 格。完整拖选只触发一次原生多格操作，超过限制会提示分次选择。
- `TradeExecuteRequest (39)` 包含原交易报价和商人短款金额。`TradeResult (44)` 回传交易结果。即使用户已确认短款，若主机重新计算出的报价或短款发生变化，也会拒绝整单。没有回执的交易不可自动重发。
- `MapSubstateChunk (45)` 用于大于 16 MiB 的子状态编码，单片 1 MiB，XML 上限 128 MiB。分片按连接有序重组，快照切换时清空旧分片。可靠数据缺失会让客机重新加入并重新获取快照。
- 兼容桥通过 `UniversalActionRelay` 注册通用观察、镜像隔离和输入捕获策略。窗口关闭与异步回包复用现有事件。软反射仍依赖目标模组的类型及方法签名，更新后应复测。
- 联机快照保存完整实体记录，以保留原始编号。大型殖民地应关注快照体积和加载耗时，当前快照上限仍为 128 MiB。

<a id="compat-v7"></a>
## 协议 v7 的兼容边界

RimStream 两端需使用相同的握手协议。v7 增加持有物引用、菜单操作标识和带版本检查的配置差分。旧端无法可靠解释这些数据，握手时会提示协议不匹配。协议版本与 RimWorld 游戏版本独立。

- 重复挂载同一类型的 `ThingComp` 时，建议实现 `ILoadReferenceable`，为每个实例返回稳定且唯一的加载 ID。无法消歧时通用转发会拒绝该操作。旧的状态或能力 ID 失效后也会拒绝操作。
- 菜单与按钮优先核对主机本地生成的回调及可识别的参数。不同语言下只有唯一可信匹配才允许跨文字执行。自定义操作如果仅靠翻译文字或不可见的闭包状态区分，请使用下文的声明式方法转发，显式传入目标和参数。
- 配置窗口尽量把可独立编辑的数据保存为具名字段。具名子字段可独立合并，重复节点、列表和字典按整体校验，遇到冲突会保留并回传主机值。
- 支持从地图或已生成持有者可追溯的 `IThingHolder` 链。持有者变更后应重新选取目标。未注册、循环、无法唯一验证的持有关系不可依赖通用转发。

---

## 1. 零代码自动穿透覆盖范围

只要 Mod 遵循 RimWorld 原生抽象，RimStream 会自动完成客机拦截、主机权威执行与状态镜像：

- **实体与组件状态**：
  - 所有 `Thing` / `ThingWithComps`（含任意自定义 `ThingDef`、`ThingComp`、`Hediff`、`Gene`、`IExposable`）通过内存 Scribe 增量同步与按需 `InspectRefresh` 同步。
  - 所有挂载在 `Pawn` 上的第三方 Mod 自定义 `ThingComp`（如 `VEF.Abilities.CompAbilities`、载具与巨兽自定义组件）及原版/DLC `Pawn_AbilityTracker`、`Pawn_PsychicEntropyTracker` 自动随 `PawnInspectSync` 哈希去重刷新，并支持自定义 Mod `ITab` 内增量编辑双向同步。
  - 所有重写了 `ExposeData()` 的有状态第三方 Mod `GameComponent`、`WorldComponent` 与 `MapComponent` 自动按 1.5s 周期哈希去重同步（未重写 `ExposeData()` 的纯渲染/缓存组件零开销跳过）。
  - 所有具有连续 `public float Angle { get; set; }` 属性的 `Pawn` 子类（如载具）自动在 30 Hz `PawnPoseBatch` 中同步平滑朝向角。
- **交互入口**：
  - 右键地图菜单：`FloatMenuMakerMap.GetOptions` -> `FloatMenuOption.Chosen`（含子级 `FloatMenu`、`Dialog_Slider`、`Targeter`、`WorldTargeter` 多步延续捕获）
  - 选中物品按钮：`Command_Action`、`Command_Toggle`、`Command_VerbTarget`、`Command_Target` 及其右键子选项；主机执行期间触发的 `FloatMenu`、`Dialog_Slider`、地图 `Targeter`（含 `ITargetingSource`、`DestinationSelector` 与多步 `Action<LocalTargetInfo>` 链式选点）及大世界 `WorldTargeter` 均由 `RemotePromptBridge` 自动捕获并转发至客机本地交互，无需逐 Mod 放行或打补丁
  - 滑条类 Gizmo：所有 `Verse.Gizmo_Slider` 子类（燃料上限、基因资源阈值、副燃料滑条等）在拖拽释放或点击修改后自动去重同步
  - 殖民地管理表自定义列：所有 `PawnColumnWorker_Checkbox` 子类、定义 `SetValue(Pawn, bool/int)` 的非核心 `PawnColumnWorker` 子类，以及表格行点击修改的非核心 `ThingComp` 自动双向同步
  - 玩家直接下发的有序任务：非殖民者受控单位（机械体、食尸鬼、载具、巨兽、受控动物）的征召移动以及本地 UI 按钮调用的 `Pawn_JobTracker.TryTakeOrderedJob` 自动深度 Scribe 转发至主机权威执行
  - 蓝图、区域与染色工具：所有 `Designator` 子类（含 `[HarmonyPriority(Priority.First)]` 客机抢占防吞、多格框选、单体点击、材质/颜色属性传播）及 `CompColorable.SetColor` 染色操作
  - 全部技能：原版 `RimWorld.Ability.QueueCastingJob`（单体、双点选区、自身施法、大世界目标）以及基于 `Command_Action` + `ITargetingSource` 的第三方技能框架（如 `VEF.Abilities` / VPE）全部自动穿透
  - 全部过滤器：`ThingFilterUI.DoThingFilterConfigWindow` 与底层 `Listing_TreeThingFilter.ListCategoryChildren` 由 `UniversalFilterRelay` 自动识别所属 `Thing` / `ThingComp` / `Zone` 并做 XML 哈希增量同步
  - 全部自定义配置/外观/装载/信件窗口：
    - 绑定单 `Pawn`、`ThingWithComps`、`ThingComp` 或非核心 `WorldObject` 的第三方 `Window` 关窗时自动按顶层 XML Diff 增量同步（含外观、非核心 `ThingComp`、非核心 `Hediff`）；
    - 非核心 `MainTabWindow` / 全局管理窗口关窗时自动比对有状态 `GameComponent` / `WorldComponent` / `MapComponent`、`ResearchManager` 与 `PlaySettings.useWorkPriorities` 增量上行；
    - 持有单 `Thing`/`ThingComp` 与 `List<TransferableOneWay>` 的非核心装载窗（如 `Vehicles.Dialog_LoadCargo`、`Dialog_LoadGiantProvisions`）确认装货自动转发多堆叠精确拆分清单；
    - 自定义剧情/立绘信件窗（跳过 `Dialog_NodeTree` 直接执行 `ChoiceLetter.Choices[i].action`）自动原位包装选项委托转发至主机结算；
    - `Zone_Growing` / `Building_PlantGrower.SetPlantDefToGrow`、`ITab_Bills` 行内编辑与 UI 栈 `TryDrop`/`TryDropEquipment` 数据层直通；
    - **内置 `0MultiplayerAPI` 零成本接管（`MultiplayerApiShim`）**：已携带 Zetrith `0MultiplayerAPI` 标注（`[SyncMethod]`、`[SyncField]`、`MP.RegisterSyncMethod`、`MP.RegisterSyncField`、`MP.Watch*`）的第三方模组无需安装外部联机前置即可由 RimStream 自动桥接至主机权威执行
  - 全部 `CompAssignableToPawn` 子类与重命名窗口（`Dialog_Rename<T>`）
---

## 2. 推荐方式一：`[RimStreamSync]` 声明式方法转发（`UniversalActionRelay`）

对于自定义弹窗点击"确认"后修改世界状态的方法，只需添加特性或在初始化时调用 `Register` 即可，无需手写协议或编解码器。

### 2.1 使用特性标注（强引用 RimStream.dll）

```csharp
using RimStream.Commands;
using Verse;

public static class MyModActions
{
    // HostOnly：客机拦截转发主机执行，副作用由正常镜像增量同步回客机（推荐用于生成物体/发任务/扣资源）
    [RimStreamSync(RelayMode.HostOnly)]
    public static void ActivateTurretOverdrive(Thing turret, int durationTicks, bool consumeFuel)
    {
        // 主机权威执行逻辑
    }

    // HostAndBroadcast：客机转发主机执行后，主机再向所有客机广播同一调用（适用于纯配置/无自动增量同步的 UI 状态）
    [RimStreamSync(RelayMode.HostAndBroadcast)]
    public static void SetCustomMachineMode(ThingComp comp, int modeIndex)
    {
        // 双端同步执行
    }
}
```

在 Mod 启动时（`StaticConstructorOnStartup`）调用一次扫描：

```csharp
UniversalActionRelay.RegisterAssemblyAttributes(typeof(MyModActions).Assembly);
```

### 2.2 动态注册（无需修改目标方法，或通过反射软依赖）

```csharp
var method = AccessTools.Method(typeof(MyCustomComp), nameof(MyCustomComp.ApplyConfig));
UniversalActionRelay.Register(method, RelayMode.HostAndBroadcast);
```

### 2.3 自动支持的调用目标与参数类型（33 种 `RelayArgKind`）

| 类别 | 支持类型 |
| --- | --- |
| 基础类型 | `null`、`bool`、`int`、`long`、`float`、`double`、`string`、任意 `Enum` |
| RimWorld 核心引用 | `Def`（任意子类）、`Thing` / `Pawn`（含大世界 `WorldPawns`）、`ThingComp`、`Hediff`、`Ability`、`Pawn_*Tracker`、`Bill`、`Zone`、`Area`、`WorldObject`、`Faction`、`GameComponent`、`WorldComponent`、`MapComponent` |
| 空间与目标类型 | `IntVec3`、`Rot4`、`Color`、`ColorInt`、`FloatRange`、`IntRange`、`PlanetTile`、`LocalTargetInfo`、`GlobalTargetInfo` |
| 复合与通用类型 | `List<T>`（支持嵌套，深度上限 3，单列表上限 256 项）、任意可 `Scribe` 的 `IExposable`（自动 XML 序列化） |

此外，对于在 `GameComponentUpdate` / `OnGUI` 中直接轮询 `Input.GetKeyDown` 并隐式读取 `Find.Selector.SingleSelectedThing as Pawn` 的帧级热键方法，可调用 `UniversalActionRelay.RegisterSelectedPawnSlotAction(method, injectHostTicksGameLastArg: true)` 一行接入，主机将在隔离的 `RemoteActionContext` 中绑定客机选中的 `Pawn` 并注入权威 `TicksGame` 执行。
安全与边界限制（协议层强制）：单次调用最多 **16 个参数**、单字符串上限 **256 KB**、主机**仅执行已注册白名单方法键**（`DeclaringType::Method(ParamTypes)`），未注册方法一律丢弃。

---

## 3. 自定义弹窗 / 本地选点 Gizmo 放行

如果 Mod 的 `Command_Action` 点击后不是直接改状态，而是**打开一个本地交互窗口或目标选择器**（真正的写入在窗口确认时经由 `UniversalActionRelay` 转发），需要将该 Gizmo 标记为本地打开：

```csharp
UniversalIntentPatches.RegisterLocalOnlyGizmoPredicate(cmd =>
    cmd is Command_Action ca && ca.defaultLabel == "MyMod_OpenConfigWindow".Translate());
```

---

## 4. 低层字节频道：`CustomModSync`（PacketType 40）

若 Mod 需要自定义高频二进制消息或完全自定义路由，可使用 `UniversalIntentProtocol.EncodeCustomMod` / `TryDecodeCustomMod`：

- 字段：`HostEpoch`（房间纪元）、`MapId`、`Sequence`、`Channel`（建议格式 `"author.modid.feature"`，上限 64 字节）、`Payload`（原始字节，上限 64 KB）。
- 安全边界：仅已认证且非观战模式的客机消息会被主机路由；断线/切档后旧 `HostEpoch` 自动丢弃。

---

## 5. 联机状态只读查询约定

- `RimStreamSession.IsHost`：当前为主机。
- `MirrorWorldBootstrap.IsCurrentGameMirror`：当前为客机镜像世界。
- `MirrorSyncRuntime.IsApplyingRemote`：当前正在应用远端权威同步（在自定义 Harmony Prefix 中应始终放行此状态，避免回环）。
