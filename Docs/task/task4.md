# Task 4 · 兼容模式强化：缺模组时保留占位，隔离不支持的操作

2026-12-22 更新：`T4-01`～`T4-07` 开发实现已完成并释放全部开发写窗（`dev-task4`，Release `-warnaserror` `0W / 0E`，静态 `.Patch(` = `231` 零新增）；`T4-08` 测试与实机验收作为独立任务保持开放，交由独立测试会话统一执行 · [主任务板](../task.md) · [Task 3](task3.md) · [开发分配板](round3-allocation.md) · [实机补跑清单](fix-backlog.md)

> **2026-12-22 Round 3 独立验收回执（基线 `B95C634C32D101038CF782C59E599DD78E46CD7C899AAC0C8E630801A3DC9733`，`2,906,112 B`，总评：`PARTIAL / FAIL`）**：离线 `run_offline.py`（`_Work/offline/20261222-092851-048263Z/report.json`）**7/8 套件 PASS**，`Universal` FAIL（`382 passed / 2 failed`：`Review_AbortedLoadCannotFreezeSinglePlayer`、`T201_UniversalScribeIlExtraction_And_SymmetricMirrorRenderFaultContainment`）；`--interaction-six` **`PASS`（20/20）**。双端实机（Host PID `90536` / Client PID `47444`，`.verify` 同模组 570 Mod，`1x`）：`R2-BUG-01` / `R2-BUG-02` 仍 **`FAIL`**；**`T4-08`（`R2-ENV-02` 非对称缺包客机）保持 `OPEN / BLOCKED`**（本轮未改全局及默认 `.verify` `ModsConfig.xml`，全局 SHA-256 保持 `C5AE714171843FD38D89B74F2E89D27F27290B9167D32B327DFF5F432424CA89`，待单独切换隔离非对称 `ModsConfig.xml` 轮次补测）。详单见 [fix-backlog.md](fix-backlog.md#round2-live-issues-20261222)。

**目标体验**　客机缺少某个模组时，仍能看到受影响对象在哪里、占多少格、为何暂不可用。不能安全执行的操作在点击前置灰或隐藏。玩家继续管理其他角色、建筑和区域，房主与模组齐全的客机不受影响。普通缺包不弹回主菜单，不循环重连，不每帧报错。

**范围**　先保护主机数据与客机可玩性。本轮不订阅、下载、热加载或分发模组，不传输第三方贴图或 DLL，不要求复刻专属界面。[T3-05](task3.md#task3-5) 的远程代理另行评估。`T4-01`～`T4-07` 代码与测试代码已落地，开发与测试执行严格隔离，`T4-08` 验收由独立测试任务执行。

## 一、任务顺序

| 编号 | 优先级 | 任务 | 依赖与首个可验收结果 |
|---|---|---|---|
| [T4-01](#t4-01) | P0 | 按客机记录缺失内容和受影响范围 | 能区分同一建筑的完整数据与残缺账单 |
| [T4-02](#t4-02) | P0 | 阻止残缺数据回写主机 | 依赖 01。主机独有配方不会因客机编辑而消失 |
| [T4-03](#t4-03) | P0 | 统一禁用操作与主机复核 | 依赖 01、02。按钮、快捷键、混选和延迟确认遵守同一规则 |
| [T4-04](#t4-04) | P0 | 修复目录与实体增量的发送顺序 | 可与 02 并行。目录入队失败后能重试，不连累其他客机 |
| [T4-05](#t4-05) | P1 | 保留安全的只读实体 | 依赖 01、03、04。缺失建筑显示正确占地、名称和原因 |
| [T4-06](#t4-06) | P1 | 无法实例化时保留纯视觉标记 | 依赖 04、05。对象不会凭空消失或成为可操作的假实体 |
| [T4-07](#t4-07) | P1 | 隔离局部故障并清理会话状态 | 贯穿 01–06。普通缺包不触发整房重载或无限重试 |
| [T4-08](#t4-08) | 验收 | 非对称模组环境回归 | 逐项记录离线、双端与多客机证据，未验证项保持开放 |

## 二、现有源码与风险依据

| 当前路径 | 已有能力 | 需要补齐 |
|---|---|---|
| [清单比较](../../Source/Net/HandshakeProtocol.cs#L166) → [主机目录](../../Source/Mirror/HostDefCatalogBuilder.cs#L53) | 能区分缺包、内容差异、顺序差异等情况。主机按客机生成目录。 | [缺包集合](../../Source/Mirror/HostDefCatalogBuilder.cs#L397) 同时包含缺失和内容不一致的包。[目录项](../../Source/Mirror/DefCatalogProtocol.cs#L44) 未逐项标明来源包和降级原因。同名 Def 已存在时 [不会注册替代定义](../../Source/Mirror/MirrorSurrogateDefRegistry.cs#L684)，仅查 `IsSurrogate` 会漏判。 |
| [快照清理](../../Source/Mirror/MirrorWorldBootstrap.cs#L1045) 与 [增量清理](../../Source/Mirror/TolerantMirrorScribePatches.cs#L54) | 可查找本地祖先类、替换缺失类型、裁剪不安全列表项。 | [移除无法解析的对象](../../Source/Mirror/MirrorXmlSanitizer.cs#L386) 和 [裁剪缺失配方](../../Source/Mirror/MirrorXmlSanitizer.cs#L456) 后，统计数不足以定位哪张地图、哪个工作台、哪个字段不完整。 |
| [构造替代实体](../../Source/Mirror/MirrorSurrogateDefRegistry.cs#L696) → [检视提示](../../Source/Mirror/TolerantMirrorScribePatches.cs#L385) | 已保留名称、尺寸、通行性等元数据，并使用原版占位图。 | 占位建筑仍可能继承原版操作。替代种族还可能继承检视页签。显示提示不能阻止不安全写入。 |
| [新增实体](../../Source/Sync/ClientSyncApplier.EntitiesAndVisuals.cs#L196) → [刷新实体](../../Source/Sync/ClientSyncApplier.EntitiesAndVisuals.cs#L646) | 已处理缺图、越界、重复生成、延迟刷新和身份冲突。 | 反序列化失败会记录警告后返回，刷新找不到实例还会尝试生成。需区分已知缺包、等待目录、真正的数据损坏。 |

**已有证据。** 使用当前 `MirrorXmlSanitizer` 与合成类型、定义查询做过内存验证。存在可用替代类时，测试建筑保留了 ID、坐标和朝向。被列为省略项或找不到替代类时，该建筑节点被移除。包含两条配方的工作台在客机只保留可解析的一条，缺失任务和驱动被置空。尚未用真实双端证明账单已被覆写，也未证明所有替代类型均可安全渲染。

## 三、架构与数据保护规则

```text
主机清单差异 → 每位客机的目录与可用范围 → 快照 / 后续增量
                       ↓
客机 XML 清理前记录对象身份 → 清理后记录缺失字段 → 决定展示方式
                       ├─ 完整实体：沿用原有同步与操作
                       ├─ 只读实体：保留安全实例和检视信息
                       └─ 视觉标记：只画轮廓和名称，不创建游戏实体

交互 → 客机先判断能否操作 → 主机按连接和真实目标复核 → 原权威执行路径
           └─ 不支持：原地提示原因，不执行、不预测、不发送
```

**展示方式与写入权限分开。** 原版工作台可能完整可见，但账单列表不完整。此时只锁生产清单，不锁整座建筑、整张地图或整名玩家。缺少纯装饰效果也不应禁止角色行走。不能保证无副作用的界面不打开，改用简短的只读摘要。

| 拟增模块 | 职责与数据边界 |
|---|---|
| `Mirror/MirrorCompatibilityRegistry.cs` | 主机按认证连接保存可下发内容和写入约束，客机保存当前镜像的展示级别、缺失范围与原因。以会话、快照批次、地图生命周期、实体 ID 和生成代次区分实例，复用 [Task 3](task3.md) 的作用域设计。 |
| `Commands/MirrorPartialStateGuard.cs` | 按持有者、数据域、操作类型与基线版本判断能否整包替换、只提交明确差异或只能读取。区分缺失、未加载、显式删除与合法空列表。 |
| `Commands/MirrorInteractionGuard.cs` | 统一返回允许、仅查看或禁用及本地化原因。客机负责预防误操作，主机独立复核。客机报告只能收紧权限，不能授予权限。 |
| `UI/MirrorPlaceholderRenderer.cs` | 保存受限的地图标记，按可见范围绘制。只读展示和命中提示不注册到游戏实体、寻路、交易或存档系统。 |

**协议边界。** 当前 [协议 v13](../../Source/Net/HandshakeProtocol.cs#L304) 的 [ThingScribeMessage](../../Source/Sync/SyncWireCodec.cs#L81) 有地图、ID、位置、朝向及 XML，没有独立的完整外观、来源包或实体代次。首批本地保护复用现有数据。需要扩展目录、更新包或单独下发标记时，与 Task 3 统一升级协议，登记 [PacketType](../../Source/Net/PacketType.cs) 和 [PacketDescriptor](../../Source/Net/PacketDescriptor.cs#L10)。限定方向、数量、字节、坐标、加载期顺序及就绪条件。协议版本不兼容仍明确拒绝，不能按普通缺包处理。

## 四、第一批：先防止损坏与误操作

<a id="t4-01"></a>
### T4-01 · 记录降级原因与数据完整性

- [x] 在 [BuildInitialCatalogForPeer](../../Source/Mirror/HostDefCatalogBuilder.cs#L53) 和增量目录生成时区分缺包、版本差异、缺失类型、目录尚未到达及目录截断。以包 ID、Def 类型和 Def 名称组成定义键，保留原始名称和可显示标签。只有加载顺序差异时不一律锁定全部对象。（实现：`DefCatalogProtocol.cs` v3、`HostDefCatalogBuilder.cs`、`MirrorCompatibilityRegistry.cs`、`MirrorSurrogateDefRegistry.IsDegradedOrSurrogate`）
- [x] 扩展 [MirrorXmlSanitizerContext](../../Source/Mirror/MirrorXmlSanitizer.cs#L8)，在改写、删除或置空前产生结构化记录，至少包含持有者、字段路径、缺失项身份和原因。全量与增量共用同一记录格式。清理期间只生成数据，主线程在对应快照或增量成功绑定后提交。拒绝旧批次，不持有旧 Game 对象。（实现：`SanitizeReport` / `SanitizeDiagnosticRecord` / `StageClientSnapshotReport` / `TryCommitStagedSnapshotReport` / `CommitIncrementalSanitizeReport`）
- [x] 识别原版 Def 上由缺失模组附加的组件、配方和页签。无法证明内容完整时标记受影响数据域为只读。不能仅靠包名、标签或类型名称猜测兼容性。（实现：`AffectedDefExtensionRecord`、`CollectAffectedVanillaDefExtensions`、`EvaluateClientHolderDomain`）
- **验收**　同一台原版工作台，在完整客机上账单可编辑，在缺配方客机上仅账单只读。另一个未受影响的工作台正常使用。目录未到时先等待，不永久判缺失。

<a id="t4-02"></a>
### T4-02 · 阻断残缺集合回写

**首个回归场景。** 房主工作台依次有原版 A、缺失配方 B、原版 C。客机只能看到 A 和 C。[账单变更回调](../../Source/Commands/ColonyStateSync.Broadcast.cs#L71) 会序列化整个列表，[主机处理分支](../../Source/Commands/ColonyStateSync.Execution.cs#L207) 会原位应用收到的 XML。必须在写入之前拦截。变更回调属于 Postfix，此时本地列表已经改变。首道保护应在打开编辑界面或提交编辑前生效；若后置检查才发现违规，禁止发送并恢复该端的已确认状态。

- [x] 首版对不完整列表禁止新增、删除、拖动、排序、复制粘贴及整包提交。客机显示不可编辑的缺失项摘要，不创建缺少 RecipeDef 的真实 Bill。若位置或数量无法确定，只提示“部分配方不可用”，不伪造明细。（实现：`MirrorPartialStateGuard.cs`、`ColonyStateSync.Broadcast.cs`、`MirrorInteractionGuard.ShouldAllowWindowOpen`）
- [x] 主机从 `sourcePeerId` 获取自身维护的可见范围，在 [ApplyActionLocallyCore](../../Source/Commands/ColonyStateSync.Execution.cs#L104) 修改对象前校验。客机缺失标记丢失、基线过期、直接发送残缺或空 XML 时也必须拒绝危险替换。拒绝后只校正发起端，不向其他玩家广播残缺内容。主机自己的编辑、主机下发和完整客机的合法编辑仍可执行。（实现：`ValidateHostBillStackWrite` + 单播权威校正）
- [x] 扩展审查至 [仓储设置](../../Source/Commands/ColonyStateSync.Execution.cs#L231)、过滤器、装备和容器、健康列表、[组件差异合并](../../Source/Commands/GenericITabCompSync.cs#L205) 及 [全局组件](../../Source/Commands/UniversalConfigDialogRelay.cs#L593)。仅当能以稳定键及版本确定编辑范围时允许局部改动，禁止按客机列表下标覆盖或把缺项推断为删除。（实现：`ValidateHostStorageSettingsWrite`、`ValidateHostFullExposableWrite`、`ValidateHostGearAction`、`GenericITabCompSync`、`UniversalConfigDialogRelay`）
- **验收**　确认房主 A、B、C 的身份、顺序、数量和参数在拒绝前后保持一致。覆盖重复同配方、房主并发调整、窗口打开时收到刷新、重连、保存再载入。另测完整客机有意清空列表仍有效。

<a id="t4-03"></a>
### T4-03 · 禁用不支持的操作

- [x] 在 [Gizmo 网格入口](../../Source/Commands/UniversalGizmoInteractionObserver.cs#L546) 绘制前过滤危险控件。安全的标准命令显示灰态和原因；自绘按钮可能在绘制时直接改状态，应跳过原绘制并替换为只读说明。不要永久改变共享命令对象。混选时仅在能可靠分组且明确提示跳过项时拆分，否则禁用该次批量写入。（实现：`FilterClientGizmoGridBeforeDraw`、`ReadOnlyCommandProxy`、`ReadOnlyCustomGizmoCard`）
- [x] 复用 [右键菜单](../../Source/Commands/UniversalIntentPatches.cs#L838)、[Command 输入](../../Source/Commands/UniversalIntentPatches.cs#L921)、[指派发送](../../Source/Commands/UniversalIntentPatches.cs#L1480)、[窗口分发](../../Source/Core/WindowLifecycleHub.cs)、[任务下令](../../Source/Commands/MirrorCommandPatches.cs#L97) 和 [远程确认](../../Source/Commands/RemotePromptBridge.cs#L1159)。校验必须早于本地执行、预测及网络发送。已打开的窗口、快捷键、第二次选点和延迟回调重新判定。
- [x] 在 [主机分派](../../Source/Commands/CommandSessionBridge.cs#L101) 和目标解析后的执行边界二次校验，包括 [交易](../../Source/Commands/TradeSync.cs#L570)、[通用方法](../../Source/Commands/UniversalActionRelay.cs#L958)、[Gizmo](../../Source/Commands/NativeUniversalExecutors.cs#L162)、[指派](../../Source/Commands/NativeUniversalExecutors.cs#L744) 与其他可写入口。校验操作者、真实目标、目标格及关联容器，保留旁观者规则。拒绝沿用原通道回执或单发原因，不弹回主菜单。
- **验收**　鼠标、快捷键、右键、批量、框选、过期确认均无法绕过。被拒绝操作零世界副作用，零资源消耗。镜头、选择、取消、聊天和其他正常目标的操作不受影响。

<a id="t4-04"></a>
### T4-04 · 保证目录先于依赖数据可用

- [x] [目录构建](../../Source/Mirror/HostDefCatalogBuilder.cs#L175) 当前会提前写入 `sent`，[增量发送](../../Source/Sync/HostSyncPublisher.EntitiesAndGrids.cs#L1396) 没有检查 `TrySendToPeer` 的结果。拆成准备、入队和提交三步。只有入队成功才提交该连接的已发送键。入队成功不等于客机已应用。（实现：`PreparedCatalogBatch`、`PrepareInitialCatalogForPeer`、`TryPrepareIncrementalForThing`、`TryPrepareIncrementalForGridChanges`、`CommitPreparedCatalog`）
- [x] [实体生成](../../Source/Sync/HostSyncPublisher.EntitiesAndGrids.cs#L297)、刷新、角色状态和格网变化按客机维持依赖顺序。目录发送失败时只推迟该客机的相关更新，重试成功后补发最新状态。等待期间发生移除则取消旧生成。限制待处理数量、字节和时间，超限后转局部降级或单客机恢复。（实现：`PeerCatalogHoldQueue` `512 项 / 4 MiB / 15 s`、`PublishCatalogOrderedThingPacket`、`PublishCatalogOrderedGridPacket`、`CancelHeldPeerUpdatesOnDespawn`）
- [x] 对照 [初始目录与快照](../../Source/Mirror/MirrorWorldBootstrap.cs#L692) 和 [加载期增量队列](../../Source/Mirror/MirrorWorldBootstrap.cs#L895)，保证目录先应用，再释放依赖数据。目录缺项不能无限尝试反序列化。
- **验收**　模拟首次目录发送失败、重试、重复包、实体先于目录、地图卸载及队列积压。完整客机连续收到正常更新，缺包端不重复生成、不丢最终移除、不刷屏。

## 五、第二批：保留位置与可读信息

<a id="t4-05"></a>
### T4-05 · 安全实例只读展示

- [x] 复用 [BuildSurrogateThingDef](../../Source/Mirror/MirrorSurrogateDefRegistry.cs#L696) 和 [缺失类解析](../../Source/Mirror/MirrorSurrogateDefRegistry.cs#L304)。验证替代类与实际定义、构造条件和必要引用相符。保留主机 ID、原始名称、位置、朝向、占地、可验证的通行属性与数量。找得到祖先类不代表可安全实例化。信息不足则降为 T4-06。（实现：`IsSafeSurrogateTargetClass`、剥离可写 `inspectorTabs`/`claimable`/`repairable`）
- [x] 采用游戏内可用的中性占位图或轮廓，避免错误贴图。检视栏显示“未安装对应模组”或“版本不同”，来源包可确定时显示具体名称。只显示真实可得的数据，未知值显示“暂不可用”。原因以悬停说明为主，不在每次点击时弹窗。（实现：`Thing_GetInspectString_Postfix`、`SafeTranslateFormat`）
- [x] 在主体进入游戏列表或绘制前验证依赖。实体已经部分注册后出现异常时，先检查索引、引用和占地，确认可以恢复再降级。不能直接生成同 ID 的第二个对象。（实现：`UnwindFailedSpawnThing`）

| 内容 | 优先保留 | 需要限制 |
|---|---|---|
| 建筑、蓝图、框架 | 朝向、真实占地、建造状态或轮廓 | 不打开缺失的生产界面，不推断水电网络或施工能力 |
| 普通物品、武器、服装 | 数量、所在容器、持有者与装备关系 | 不把持有物生成到地面，不提供缺失的装备、使用或交易逻辑 |
| 角色、动物、载具 | 名称、位置、选择信息，安全时使用原版模板 | 禁用依赖缺失类型的技能、座位、炮塔和页签。角色关键引用不能安全恢复时单独评估入图条件 |
| 地形、屋顶 | 网格哈希映射、可验证的地表属性 | 未知地块不得暗示一定能建造或通行，主机最终裁决 |
| 健康、任务、技能、配方 | 宿主和只读摘要，保留未受影响的项目 | 不创建无定义的真实条目，不运行缺失驱动，不回写残缺集合 |
| 音效、粒子、装饰动画 | 能用的本地表现 | 仅跳过失败表现，不能因此禁用无关操作 |

**验收**　检查旋转后的非方形建筑、堆叠物、容器内物品、被搬运角色及已装备物品。选中、缩放、切换页签、打开其他对象时，不出现错误贴图、空白整页或持续抛错。

<a id="t4-06"></a>
### T4-06 · 纯视觉标记与生命周期

- [x] 在 XML 删除节点前提取最小描述。若节点缺少可靠身份或位置，改由主机针对该客机提供有界描述。包含地图与实例标识、修订号、标签、朝向、占地及原因。只对已授权且可见的地图对象显示标记。对雾区、隐藏内容和容器内部项目不额外暴露位置。（实现：`RemovedEntityMarkerSeed`、`PlaceholderMarkerProtocol.cs` `PacketType.PlaceholderMarkerSync = 49`、`TryBuildAuthorizedMarkerForPeer`）
- [x] 在 [MapInterface_BeforeMainTabs_Postfix](../../Source/Sync/MirrorSyncPatches.cs#L1254) 复用现有覆盖层绘制入口，按当前地图和可见区域裁剪。用边框、类别图标及悬停信息标出占地。标记不进入 `ThingGrid`、寻路、工作扫描、存档或真实选择列表。点击仅打开本地说明，指派预览提示占用未知。（实现：`UI/MirrorPlaceholderRenderer.cs`）
- [x] 将 [生成](../../Source/Sync/ClientSyncApplier.EntitiesAndVisuals.cs#L196)、[移除](../../Source/Sync/ClientSyncApplier.EntitiesAndVisuals.cs#L574)、[刷新](../../Source/Sync/ClientSyncApplier.EntitiesAndVisuals.cs#L646) 和位置更新接入同一索引。已判定只能显示标记的对象直接更新描述，不再逐帧尝试构造。记录删除版本，拒绝迟到的旧生成或刷新。对象从地图进入容器时移除地面标记。（实现：`RecordDespawn` 墓碑、`ApplyPawnPoseBatch` 与 `ApplyThingRefresh` `O(1)` 更新）
- [x] 同一实例只能有一种显示方式。目录迟到后，只有本地已具备安全类型和完整基线时才允许切换，成功后移除旧标记。仅下载文件不能解除本局的运行时限制。（实现：`RemoveOnLiveSpawn`、`CanAttemptPlaceholderUpgrade`）
- **验收**　依次检查生成、位移、旋转、装载、卸载、销毁、同 ID 新实例、切图和重连。每一步最多一份显示，旧包不能复活已移除对象。不能安全保留的世界结构不得用屏幕标记伪装成有效地图。

<a id="t4-07"></a>
### T4-07 · 故障分级、恢复与清理

| 判定 | 处理 | 禁止行为 |
|---|---|---|
| 已知缺少可选内容 | 显示只读实例、标记或略过单个特效。按会话汇总数量与原因 | 因单一已知缺包反复重连、反复弹窗或每帧打堆栈 |
| 目录或引用暂未就绪 | 有界等待、重查身份，按需补发。只影响相应对象 | 把暂时缺项当作主机删除，或将空列表回传 |
| 未知代码异常或局部应用失败 | 记录调用点和上下文，限频并转 [T3-03 故障隔离](task3.md#task3-3)。能证明安全时按 [T3-01](task3.md#task3-1) 定向修复 | 全局吞异常、重复执行已可能生效的操作 |
| 身份冲突、快照损坏、关键引用无法成立 | 停止受影响的写入，保留完整性检查。优先单客机恢复，失败次数受限，最后一次性列出原因和所缺依赖 | 无条件删除 [身份冲突重连保护](../../Source/Sync/ClientSyncApplier.EntitiesAndVisuals.cs#L716)，或向其他玩家传播损坏状态 |

- [x] 复用 [SyncFaultTracker](../../Source/Sync/SyncFaultTracker.cs#L25) 和 [现有渲染异常边界](../../Source/Mirror/TolerantMirrorScribePatches.cs#L454)。新增按会话的只读对象数、纯视觉数、裁剪数、拒绝写入数、目录重试数及恢复结果。区分预期降级与真实异常。日志键按有限类别和调用点聚合，避免按实体 ID 无限增长。（实现：`SessionCompatMetrics`、`TryRequestSinglePeerSnapshotResync` 单客机上限 `3` 次、保留 `saveCompressible` 真实身份冲突保护）
- [x] 在 [联机面板](../../Source/UI/Dialog_Multiplayer.cs#L282) 和 [状态诊断](../../Source/Core/RimCoopDebugActions.cs#L14) 展示具体原因、影响范围及建议。正常降级仅给一次非阻塞摘要。补装后以重启并重新握手的实际清单为准。（实现：`Dialog_Multiplayer`、`RimCoopDebugActions` `[RimCoop.ModCompat]`、`TryEmitOneTimeCompatJoinSummary`）
- [x] 断线、重载、移除地图或 [ClearMirrorGameBinding](../../Source/Mirror/MirrorWorldBootstrap.cs#L1185) 时清除对应记录、缓存、选择、预览、等待队列和旧回调。主机仅移除断开连接的状态。对账只比较双方均能表达的字段，排除预期裁剪，防止反复修复同一缺包。（实现：`SectorIntegrityReconciler.EvaluateReport(..., peerId)`、`TargetedIntegrityRepairer`、全生命周期会话清理）
- **验收**　持续重复故障时无高频黄字、无卡死。补装后重新进房恢复完整能力，退出联机返回单机后没有替代定义或灰态污染。人工注入真实身份冲突时仍能检测并拒绝错误应用。

## 六、验证与交付

<a id="t4-08"></a>
### T4-08 · 验证矩阵

| 编号 | 用例与入口 | 必须验证的结果 |
|---|---|---|
| A | [MirrorChecks](../../Tests/Mirror/Program.cs#L432) 扩展缺类、缺配方、同名不同版本、目录截断 | 保留 [原有不安全 XML 节点移除断言](../../Tests/Mirror/Program.cs#L524)，另断言删除前生成可追溯描述，能区分暂缺、只读和纯视觉 |
| B | [UniversalChecks](../../Tests/Universal/Program.cs)、[ReviewChecks](../../Tests/Universal/ReviewChecks.cs) 增加 A/B/C 账单、仓储过滤、混选和绕过界面直接提交 | 主机拒绝残缺整包，隐藏项及其 ID 完整，正常玩家仍可编辑，失败不残留本地预测 |
| C | [NetChecks](../../Tests/Net/Program.cs)、[OfflineMirrorLink](../../Tests/Universal/OfflineMirrorLink.cs) 扩展双客机队列及失败注入 | 目录失败可重试，过期包不能覆盖新对象，未受影响连接不重载。验证新包边界、方向、版本和重复投递 |
| D | [SyncChecks](../../Tests/Sync/Program.cs)、[生命周期测试](../../Tests/Universal/SyncSplitLifecycleChecks.cs) 增加实体和标记切换 | 同 ID 不双显，清理后无残留。已知缺包不会引发反复重建，真正损坏仍进入保护分支 |
| E | 隔离实机。先跑主客同包基线，再分别缺少纯内容包、含 DLL 的内容包、同 ID 不同版本。双端与完整客机加缺包客机同房分开记录 | 能进房、可持续操作正常内容、禁用原因明确。房主保存再载入后原有物品、账单、引用和数量不变。不可降级案例单列，不计作通过 |

- [ ] **第一批交付**　01–04 先跑 A、B、C。用 [统一离线运行器](../../Tests/run_offline.py) 的 `--suite Mirror --suite Universal --suite Net --suite Sync --suite Command` 执行重点回归，记录源文件清单、DLL 哈希、命令、退出码与失败项。
- [ ] **第二批交付**　05–07 补齐 D，跑完整离线套件后再做 E。进程内模拟不能证明客机完全没有对应 DLL 时仍可正常入图。每次实机按 [AGENTS.md](../../AGENTS.md) 使用最新构建、测试桥和 `rimdeploy` 部署并核验哈希。使用隔离运行环境，随机抽取 5 个节点同步截图，按预期差异逐对核对位置、占地、标签和交互状态，核验后立即清理截图。记录 VerseErrors、VerseWarnings、引擎与 Waylith WARN 重复次数、`launch.log` 增量、RimCoop.Status 和 RimCoop.ModCompat，恢复配置并清理临时文件。
- [ ] **回填**　每项登记认领人、写窗、实际构建与模组版本、离线结果、实机结果、未覆盖场景和证据路径。沿用项目通用钩子和零第三方硬依赖约束。`dev-task4` 已完成 `T4-01`～`T4-07` 开发及 `A/B/C/D` 配套离线测试代码（`Tests/Mirror/Program.cs`、`Tests/Net/Task4PlaceholderMarkerChecks.cs`、`Tests/Sync/Program.cs`、`Tests/Universal/{Task4CompatibilityChecks,OfflineMirrorLink,ReviewChecks,SyncSplitLifecycleChecks}.cs`）并释放全部开发写窗；`T4-08` 测试执行与实机验收保持开放，由独立测试会话认领执行并回填。
