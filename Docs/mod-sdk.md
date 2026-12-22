# RimCoop Mod 兼容适配指南（SDK v1）

RimCoop 采用主机权威镜像世界架构。原版操作、常见组件与检查面板优先复用通用同步层。自定义命令、窗口和动画可以通过下列接口接入。

<a id="compat-v13"></a>
## 协议 v13 与地图特效

主客机需一起升级。地图级视觉状态通过 `MapVisualFrame (46)` 从主机单向传到客机。每帧限定在同一会话、地图、通道和版本内。客机只调用本地绑定的播放器，未知通道或版本直接跳过。断开、切换会话及地图移除时清理播放器拥有的实例。

| 通道 | 播放内容 | 时钟 |
|---|---|---|
| 1 | 魔力奥德赛的施法阵、飞行、光束、跟随、染色、领域裁切和淡出 | 主机起始游戏刻、播放倍率与时间偏移 |
| 2 | 异世界生物的范围攻击预警、烟雾和爆发序列帧 | 主机起始游戏刻 |
| 3 | 异世界等级的威压冲击波 | 已播放的实际秒数 |
| 4 | 第三方地图组件在 `MapComponentUpdate` 中提交的常规网格特效 | 主机采样的绘制帧 |
| 5 | 第三方地图组件在 `MapComponentDraw` 中提交的常规网格特效 | 主机采样的绘制帧 |

- 通道 1–3 最多每 50 毫秒采样一次，内容变化时发送当前通道的完整实例列表。活动通道每 500 毫秒补发一次，停止时发空帧并重发两次。超过 3 秒未收到状态时客机释放镜像实例。开始新快照时主机强制刷新。单帧限制为 256 个实例、128 KiB 内容，单个领域最多携带 16 个裁切区域。
- 适配器通过 `ModCompatRelayBridge` 按程序集和类型名注册。新增框架可继承 `MapVisualAdapter` 和 `MapVisualPlayback<T>`，分配稳定的非零编号与版本。先验证整帧，再根据实例编号匹配、创建、更新和移除。兼容桥只读写渲染字段，不同步委托、伤害、任务或施法模拟。
- 魔力奥德赛的本地选点预览与已生效的施法分开处理。远程选点提示可附加法术标识和线段起点，实际目标的校验与施法仍留在主机。预览不可用时保留常规选点。实体生成时已有的同位置、同目标、同定义效果优先复用，避免火墙和召唤物重复显示。
- 非附着的常见烟雾、尘雾、灵能粒子、闪光及飘字使用原有 `VisualEventBatch`。每张地图每批合计最多 64 条，其中普通粒子最多占前 48 条。仅同步主机实际产生的粒子，离屏时被原模组裁掉的粒子不会补发。音效沿用单次声音事件，循环音由播放器维护。

### 通用绘制兜底

通道 4 和 5 是 v13 的可选扩展，版本号均为 1。旧客机跳过未知通道。两端应安装相同版本的内容模组。组件标识由运行时程序集短名与类型全名计算，不预置第三方类型或私有字段名。已有状态适配器接管的组件优先使用通道 1–3。绑定失败时自动使用通用绘制。主机采样抛错时清空旧状态，本次世界内该类型改走通用绘制。

- 仅处理主机当前地图、主线程、地图组件回调作用域内经过 `UnityEngine.Graphics.DrawMeshCore` 的第 0 层、第 0 子网格。屏幕空间、自定义着色器、原生 Waylith 提交、实例化、存储缓冲及离屏未提交的效果不在覆盖范围内。
- 客机优先保留本地绘制。相同组件、网格类别、纹理、着色器及队列的近邻提交逐条抵消，水平各轴容差 0.25 格，高度容差 0.05。其余提交用原始仿射矩阵、颜色和 UV 在同一回调阶段补画。快速移动或本地使用另一序列帧时，近邻匹配可能失效。
- 每个通道每 50 毫秒最多发送 48 条，活动期间每 500 毫秒发送完整帧。增量只引用最近一次完整帧，缺基准时丢弃并等下一次完整帧。空帧重试两次，1250 毫秒后停止回放，3 秒后清理状态。
- 支持常规平面、翻转平面、背部抬高平面、圆形及符合标准顶点顺序的矩形图集网格。着色器限 `Transparent`、`TransparentPostLight`、`Mote`、`MoteGlow` 和 `Cutout`。属性块仅允许 `_Color`、`_MainTex` 和 `_MainTex_ST`。
- 常规贴图使用已加载的模组资源目录和稳定资源键，不接收网络文件路径。自行加载的图集可在两端主线程调用 `RimCoop.Sync.MapDrawRegistry.RegisterTexture("包名/图集标识", texture)`，释放时调用 `UnregisterTexture(texture)`。只在两端都能解析资源时补画。未注册的动态贴图仍需状态适配器。

<a id="compat-v12"></a>
## 协议 v12 与生物动画

主客机需同时升级，v11 无法加入 v12 房间。基础位姿每个实体仍占 30 字节。移动方向、连续朝向 `Angle`、静止倒地角度和骨骼朝向分别同步。原版动画使用主机的 `AnimationDef` 名称与起始游戏刻，保留真实睡眠姿态。客机不会因组件重写了 `CompRenderNodes` 和 `CompTick` 就执行其模拟逻辑。

第三方框架可在两端主线程初始化时调用 `RimCoop.Sync.PawnVisualRegistry`。每个具体组件类型只能注册一次，注册跨联机会话保留。只依赖原版动画时无需注册。

- `RegisterHostDriven(id, version, componentType, capture, apply)` 适合骨骼朝向、片段和播放进度。两端约定相同的非零 `ushort` 编号与非零 `byte` 版本。编号 1 已用于 GCF。主机采样函数返回 1 至 512 字节，返回 `null` 时省略本次采样。每个实体最多携带 8 个通道。同一具体类型有多个实例时跳过该通道。未知编号或版本不影响其他通道。
- `apply(component, payload, deltaTicks)` 先校验完整数据，再还原视觉状态。成功返回 `true`。首帧和同刻修正的增量为 0，跨帧增量最多为 6。丢帧后应能用最新样本恢复姿态。GCF 的软反射实现见 [RigPoseBridge](../Source/Sync/RigPoseBridge.cs)。
- `RegisterVisualUpdate(componentType, update)` 适合只需要游戏时钟的局部动画。回调接收组件和 1 至 6 个游戏刻的增量。暂停或游戏刻未前进时不调用。回调只更新视觉状态，禁止调用完整 `CompTick`、修改任务或推进世界模拟。连续抛出异常 3 次后，本次会话停用该类型的视觉回调。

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

RimCoop 两端需使用相同的握手协议。v7 增加持有物引用、菜单操作标识和带版本检查的配置差分。旧端无法可靠解释这些数据，握手时会提示协议不匹配。协议版本与 RimWorld 游戏版本独立。

- 重复挂载同一类型的 `ThingComp` 时，建议实现 `ILoadReferenceable`，为每个实例返回稳定且唯一的加载 ID。无法消歧时通用转发会拒绝该操作。旧的状态或能力 ID 失效后也会拒绝操作。
- 菜单与按钮优先核对主机本地生成的回调及可识别的参数。不同语言下只有唯一可信匹配才允许跨文字执行。自定义操作如果仅靠翻译文字或不可见的闭包状态区分，请使用下文的声明式方法转发，显式传入目标和参数。
- 配置窗口尽量把可独立编辑的数据保存为具名字段。具名子字段可独立合并，重复节点、列表和字典按整体校验，遇到冲突会保留并回传主机值。
- 支持从地图或已生成持有者可追溯的 `IThingHolder` 链。持有者变更后应重新选取目标。未注册、循环、无法唯一验证的持有关系不可依赖通用转发。

---

## 1. 零代码自动穿透覆盖范围

只要 Mod 遵循 RimWorld 原生抽象，RimCoop 会自动完成客机拦截、主机权威执行与状态镜像：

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
    - **内置 `0MultiplayerAPI` 零成本接管（`MultiplayerApiShim`）**：已携带 Zetrith `0MultiplayerAPI` 标注（`[SyncMethod]`、`[SyncField]`、`MP.RegisterSyncMethod`、`MP.RegisterSyncField`、`MP.Watch*`）的第三方模组无需安装外部联机前置即可由 RimCoop 自动桥接至主机权威执行
  - 全部 `CompAssignableToPawn` 子类与重命名窗口（`Dialog_Rename<T>`）
---

## 2. 推荐方式一：`[RimCoopSync]` 声明式方法转发（`UniversalActionRelay`）

对于自定义弹窗点击"确认"后修改世界状态的方法，只需添加特性或在初始化时调用 `Register` 即可，无需手写协议或编解码器。

### 注册与排查

- 在 `UniversalActionRelay.Initialize` 之前注册的方法会排队等待安装。初始化完成后，`Register` 和 `RegisterAsyncHostService` 会立即尝试安装。安装异常时会移除两个索引中的条目，修复冲突后可以重试。
- 客机拦截返回 `bool` 的方法时，`true` 只表示当前连接已接受发送请求。观察者、镜像未就绪、发送队列拒绝请求时返回 `false`。主机执行结果仍以权威状态为准。若其他 Harmony 前缀跳过原方法，通用中继会跳过该方法的执行后回调及广播。
- 在开发者菜单执行 `RimCoop → Log status` 可按需检查同步和异步中继。`relayRegistered` 为当前注册数，`relayMismatches` 为实际前缀或后缀数量与预期不符的条目数，`relayFailedAttempts` 为本次进程内累计安装失败次数，重试成功后仍保留。若有不匹配，`RimCoop.ModCompat` 会列出前 8 个方法键。该检查仅覆盖通用中继注册表。

### 2.1 使用特性标注（强引用 RimCoop.dll）

```csharp
using RimCoop.Commands;
using Verse;

public static class MyModActions
{
    // HostOnly：客机拦截转发主机执行，副作用由正常镜像增量同步回客机（推荐用于生成物体/发任务/扣资源）
    [RimCoopSync(RelayMode.HostOnly)]
    public static void ActivateTurretOverdrive(Thing turret, int durationTicks, bool consumeFuel)
    {
        // 主机权威执行逻辑
    }

    // HostAndBroadcast：客机转发主机执行后，主机再向所有客机广播同一调用（适用于纯配置/无自动增量同步的 UI 状态）
    [RimCoopSync(RelayMode.HostAndBroadcast)]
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

### 2.3 自动支持的调用目标与参数类型

| 类别 | 支持类型 |
| --- | --- |
| 基础类型 | `bool`、`int`、`long`、`float`、`double`、`string`、枚举（含 `ulong` 标志位）。引用类型和可空值类型可传 `null` |
| RimWorld 核心引用 | `Def` 及子类、`Thing` / `Pawn`（含大世界 `WorldPawns` 和受支持的容器物品）、`ThingComp`、`Gene`、`Hediff`、`HediffComp`、`Ability`、`AbilityComp`、`Bill`、`Zone`、`Area`、`WorldObject`、`WorldObjectComp`、`Faction`、`GameComponent`、`WorldComponent`、`MapComponent` |
| 空间与目标类型 | `IntVec3`、`Rot4`、`Color`、`ColorInt`、`FloatRange`、`IntRange`、`PlanetTile`、`LocalTargetInfo`、`GlobalTargetInfo` |
| 复合与通用类型 | `List<T>` 和一维数组 `T[]` 可嵌套至 3 层，每层每个集合最多 256 项。支持可通过 `Scribe` 重建的 `IExposable` 值参数 |

**实例归属与参数传递**

- 实例方法和受监视字段必须定位到主机上的对象。角色或世界对象持有的跟踪器按实际类型和双向引用匹配，支持私有基类字段和派生实例。仅引用目的地的远行队抵达动作按值传输，加载时重新绑定主机的世界对象。
- `Thing` 或 `ThingComp` 字段、列表中的子对象可通过宿主定位。同一宿主有多个同类组件时，需要唯一、稳定的 `ILoadReferenceable.GetUniqueLoadID()`。列表元素也可提供稳定 ID 以支持重排。无 ID 的元素依赖列表位置和类型，模组应保持双端顺序一致。
- 同一游戏、世界或地图内的多个同类 `GameComponent`、`WorldComponent` 或 `MapComponent` 也需要稳定 ID。周期同步、配置窗口、Gizmo 和 Agent 会分别记录每个实例的状态。无法唯一定位的组件会跳过同步，避免把修改写到另一个实例。
- 配置窗口打开期间，主机更新会先合并到窗口记录的基线，再尝试重放尚未提交的本地修改。收到相同内容的确认时，窗口更新基线，避免重复执行组件加载回调。如果同一批本地修改中有字段发生冲突，则整批修改不重放，保留主机状态。
- 已分配 ID 的账单按 ID 查找。主机找不到该 ID、匹配到多个对象或参数类型不兼容时会拒绝请求。
- 参数可声明为实现 `IExposable` 的抽象类或继承该接口的模组接口，包括列表元素。XML 值的实际类型必须符合声明且可重建，引用类型需有无参构造函数。通过宿主查找的实例无需无参构造函数。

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

- `RimCoopSession.IsHost`：当前为主机。
- `MirrorWorldBootstrap.IsCurrentGameMirror`：当前为客机镜像世界。
- `MirrorSyncRuntime.IsApplyingRemote`：当前正在应用远端权威同步（在自定义 Harmony Prefix 中应始终放行此状态，避免回环）。

## 6. 主机事务与临时表现（内部适配接口）

以下入口供 RimCoop 的框架适配层使用。第三方程序集缺失时跳过绑定。接入示例见 [ManaInteractionBridge](../Source/Commands/ManaInteractionBridge.cs) 和 [ManaPresentationAdapter](../Source/Sync/ManaPresentationAdapter.cs)。这两处通过反射读取框架类型，复用窗口、Gizmo、组件刷新和地图视觉入口。

| 场景 | 接入入口 | 魔法奥德赛中的使用方式 |
| --- | --- | --- |
| 窗口确认 | `HostInteractionBus.RegisterConfirmation`、`Register` | 议会行贿和锻造删除在确认时提交请求。主机重新核对报价或配方，调用原生方法，成功回执才关闭父窗口。罚款仍走已有信件路径。 |
| 延迟完成 | `Outcome.Settled`、`ReleaseTick`、`Invalidated` | 现实时间超时或断线后，原生动作继续占用目标。动作完成时刷新其他客机，不向旧连接发回执。地图销毁或到达游戏 tick 上限时清理。 |
| 持续能力 | `RuntimePresentation.Playback.SetControls` | 客机给选中施法者补充停止和转向按钮。主机核验施法者、法术名、开始 tick、作业 ID 和目标，过期指令失效。 |
| 动态定义 | `DynamicDefinitionLifecycle.Register`、`Rebase` | 窗口重载和本地编辑合并完毕后统一迁移或清理已学、排队、准备、持续施法、冷却和按钮引用。注册后的定义组件拒绝客机直接回写整表。 |
| 临时表现 | `RuntimePresentation.Collect`、`Playback.Reconcile` | 地图视觉通道 7、版本 1 同时采集持续状态、头顶喊话和感知标记。镜像只维护自己创建的表现对象，不运行施法作业。 |
| 容器操作 | `RegisterTargetCommand`、`ContainerOrderWindow`、`ContainerOrder.Begin` | 左键选人和窗口共用按施法者、能力来源和成员 ID 校验的容器指令。收纳、召出、遣散按目标互斥，取消兜底上限为 102 个游戏 tick。 |

锻造创建用 `definition.create` 提交受限的配方草稿和预期编号。主机核对可用元素、外观、参数、费用及编号，调用原生 Inscribe 分配最终 ID。并发草稿过期后需刷新重提。删除用 `definition.retire` 核对所有者、ID、费用和配方内容指纹。创建成功后关闭客机锻造窗口，重新打开可查看主机确认的法术。普通动作键值最多 160 字节，注册为草稿的动作最多 4096 字节。已识别的高风险入口在反射失效时禁用，保留 Esc 退出。详见[实机测试任务](task.md#mana-interaction-qa)。

请求复用 `CustomModSync` 的 `rimcoop.interaction.v1`，定向回执使用 `rimcoop.interaction.result.v1`。只传已注册动作键、请求序号、地图、实体标识和有限参数。主机在执行前验证房间纪元和控制权限，并按连接拒绝重复或倒序请求。每个客机最多等待 32 项，主机最多跟踪 128 项延迟动作。主机等待 60 秒，客机等待 65 秒，按实际时间计时。超时或原生调用异常仅表示结果未知，不能据此自动重试，原生计时器仍可能完成。去重记录不跨房间持久化。

基础用例随 Universal 运行。已构建 Release 后，可在隔离副本执行以下命令，额外检查本机工坊 DLL 的反射绑定、动态定义替换和原生延迟队列。

```powershell
$data = Join-Path (Get-Location) '_Work/interaction-test-data'
New-Item -ItemType Directory -Force -Path $data | Out-Null
dotnet Tests/Universal/bin/Release/net10.0/UniversalChecks.dll "-savedatafolder=$data" --interaction-six "D:/Steam/steamapps/workshop/content/294100/3846855664/Assemblies/AManaOdyssey.dll"
```

离线用例不包含双端窗口点击、实际扣银及退款、地图切换后的画面核对或断线重连后的状态收敛。验收时还需要在隔离双端检查这些路径。

## 7. 多对象事务和运行时状态

两端在初始化时用相同的动作键或通道注册。只通过本地可信代码注册方法，网络中不传回调、程序集路径或任意对象图。

### 主机事务

[HostTransactions.Register](../Source/Commands/HostTransactions.cs) 通过既有交互通道处理请求。以下示例中的四个本地函数由接入方提供。

```csharp
HostTransactions.Register("author.mod.release",
    resources: (_, _, order) => [
        TransactionResource.Entity(order.OwnerId, shared: true),
        TransactionResource.Entity(order.MemberId)
    ],
    validate: CanRelease, commit: StartRelease, refresh: PublishChanges,
    settled: HasReleased, maxGameTicks: 120);

HostTransactions.Submit(new InteractionOrder("author.mod.release", map.uniqueID,
    owner.thingIDNumber, MemberId: member.thingIDNumber));
```

- `resources` 只解析身份，不写世界。每次声明 1～32 个资源，跨动作使用相同的域和 ID。共享依赖可以并存，同一键同时声明共享与独占时按独占处理。任何冲突均在执行前拒绝，不排队、不部分占用。
- `validate` 在主机复核权限、实时归属、库存或报价。只有通过后才调用一次 `commit`。返回 false 表示确定没有执行。若原生方法可能已产生副作用，应让异常上报为结果未知，不能自动重试。协调器保证资源一起取得，不能回滚第三方已经写入的游戏状态。
- 同步事务省略 `settled` 和 `maxGameTicks`。延迟事务设置 1～60000 游戏 tick 的有效期，`settled` 只读判断完成，`refresh` 向仍在线的玩家发布结果。断线后不向复用连接发回执。不要依赖已断线玩家的 UI 对象。

### 临时状态

[RuntimeStateProviders.Register<T>](../Source/Sync/RuntimeStateProviders.cs) 适用于一个具体的 MapComponent 类型，不要求持有列表字段。传入稳定的提供者 ID、通道（1024～65535）、非零版本、只读采样函数、两端校验函数和客机挂接函数。一个组件类型只能注册一个地图适配器。新提供者保留原有绘制兜底。

采样函数返回 `IEnumerable<RuntimeSignal>`，每帧取前 256 条。Actor 使用正实体 ID，Key 和提供者 ID 各不超过 128 个 UTF-8 字节。记录代表当前仍然存在的表现，相同记录去重。挂接函数收到组件、记录和当前实体，返回清理动作。实体尚未到达可返回 null 等待，或先按坐标展示。组件、实体或定义替换、空帧、过期、离图和重置都会触发相应清理。清理只处理本提供者创建的对象。短于采样周期的事件可能丢失，不用于结算或控制权判定。

### 兼容能力报告

游戏开发者动作菜单选择 `RimCoop → Inspect mod capabilities`。窗口按当前已加载的模组分批扫描，可以按包名、类型、字段或操作键过滤，勾选仅待核查，复制当前筛选结果。等标题进度完成后再复制完整报告。关闭窗口停止后续扫描，重新打开刷新注册信息。

- **已注册**来自实际注册表，方法中继还核对了 Harmony 的安装情况。
- **候选**表示检测到 Command、Designator、ITab、Window 或 Scribe 等结构。不能据此推断具体按钮的全部副作用可同步。
- **待核查**包括可变静态字段、自绘 Gizmo、临时 UI、加载不完整、已禁用入口或补丁不匹配。字段只显示名称，不读取值。没有程序集的纯 XML 模组不按不兼容处理。

扫描仅检查本机加载的程序集元数据，不启动玩法逻辑，不比较另一端的安装内容。复验见[主任务板](task.md#universal-three-qa)。
