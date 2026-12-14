# Item 19（VPE 灵能扩展）& Item 22（涅瓦莲）1.7 深度预审与通用层收敛回执

> 本预审基于本地 RimWorld 1.7 实际程序集与源码完成，并将审出的共性缺口直接收敛为 `ARCH-U7`、`ARCH-U8`、`ARCH-U9` 三项引擎级通用层能力（零 VPE/涅瓦莲单点硬编码），同步补齐 `NivarianDialogueNarrator` 字幕广播软桥接。

---

## 一、Item 19：Vanilla Psycasts Expanded（VPE + VEF）1.7 深度审计

- **本地路径**：`D:\Steam\steamapps\workshop\content\294100\2842502659\1.7\Assemblies\VanillaPsycastsExpanded.dll`（依赖 `2023507013\1.7\Assemblies\VEF.dll`）
- **机制覆盖总览**：

| VPE 机制 | 实际 1.7 类型 / 方法 | 覆盖通道（通用层） | 状态 |
| :--- | :--- | :--- | :--- |
| **主动灵能施法（单点/双点/自身/范围）** | `VEF.Abilities.Command_Ability`（继承 `Command_Action`）→ `Find.Targeter` / `DestinationSelector` | **G2 + U1**（[RemotePromptBridge.cs](../../Source/Commands/RemotePromptBridge.cs) 多步捕获式 `Targeter` 延续桥） | 🔵 待实机（`UL-09`） |
| **冷却、灵能值与 `CompAbilities` 检视** | `VEF.Abilities.CompAbilities`、`Hediff_PsycastAbilities` | **U5**（`PawnInspectSync` 携带自定义 `ThingComp`、`abilities` 与 `psychicEntropy`） | 🔵 待实机（`UL-14`） |
| **灵能树解锁、升级加点与 PsySet 管理** | `VanillaPsycastsExpanded.UI.ITab_Pawn_Psycasts` 修改 `Hediff_PsycastAbilities` | **ARCH-U7**（[GenericITabCompSync.cs](../../Source/Commands/GenericITabCompSync.cs)：放行非核心程序集 `ITab_Pawn_*` + 非核心 `Hediff` 顶层 XML diff + `dirtyCache`；并新增 `RelayArgKind.Hediff`） | 🔵 待实机（本次落地） |
| **PsySet 改名弹窗** | `Dialog_RenamePsyset`（继承 `Dialog_Rename<PsySet>`） | `UniversalConfigDialogRelay` + `RenameAndAnimalSync` 通用改名弹窗族 | 🔵 待实机 |
| **持续 VFX / Mote / 弹道** | `FleckMaker` / `Projectile` / `CompAbilities` 视觉效果 | M3 `VisualEventBatch` + 通用生成/销毁同步 | 🔵 原生直通 |
| **技术系造戒弹窗（低频边缘）** | `Technomancer.Dialog_CreatePsyring.Create(AbilityDef)` | 独立 `Window` 按钮直调，若盲测发现客机需用，1 行 `UniversalActionRelay.Register` 即可覆盖 | ⚠ 已知边缘项 |

---

## 二、Item 22：涅瓦莲（Nivarian）全系列 1.7 深度审计

- **本地安装清单核查**：
  - **`NivarianStarryRoad`（主模组，含 `1.7\` 程序集与源码）**：`D:\Steam\steamapps\common\RimWorld\Mods\NivarianStarryRoad\1.7\Assemblies\NivarianStarryRoad.dll`（源码：`D:\rimmod\涅瓦莲：繁星之路\Source\NivarianStarryRoad\`）。
  - **`NivarianEventExpand` & `NivarianCanFly`（1.6 目录）**：仅挂载在 `1.6\Assemblies\`；若 1.7 测试列表未激活此二者，Item 22 以 `NivarianStarryRoad`（1.7）为准。
- **机制覆盖总览**：

| 涅瓦莲机制 | 实际 1.7 源码 | 覆盖通道 | 状态 |
| :--- | :--- | :--- | :--- |
| **门控技能与飞船/支援交互** | `Command_Action_Gated`（继承 `Command_Action`）、`CompBomberAirStrike`（双步 `Targeter`）、`CompEagleAirSupport`、`CompCruiserVortex`、`CompNivarianCryoDrop` | **G2 + U1** 多步递归 `Targeter` 延续桥 | 🔵 待实机（`UL-09`） |
| **太空电梯与终端菜单** | `Building_SpaceElevator`、`Building_SpaceElevatorTerminal` | **G2 + U1** 远程 `FloatMenu` / `Dialog_Slider` / `WorldTargeter` | 🔵 待实机（`UL-10`） |
| **时停技能（`CompNivarianTimeStop`）** | `NivarianTimeStopController`（`GameComponent` 实现 `ExposeData`）控制 `ShouldSkipMapTick` / `ShouldSkipThingTick` 与全屏冰霜滤镜 `NivarianTimeStopScreenEffect` | **U6 `MapSubstateKind.ModComponents`** 自动周期哈希同步 `NivarianTimeStopController`（含 `activeStates`），客机本地 `GameComponentUpdate()` 自动驱动相同冰霜滤镜，且不影响 Host/Client 权威模拟边界 | 🔵 待实机（`UL-14`） |
| **剧情悬浮字幕提示（S10）** | `NivarianDialogueNarrator.QueueDialogue(speaker, message, sound, durationTicks)` + `DrawOverlay`（独立 `UIRootOnGUI` Postfix） | [ModCompatRelayBridge.cs](../../Source/Commands/ModCompatRelayBridge.cs) 新增零依赖软注册 `HostAndBroadcast` | 🔵 待实机（本次新增） |
| **超级事件大弹窗** | `Window_SuperEvent : Window`（通过 `Find.WindowStack.Add` 弹出，纯确认/音频视觉展示） | Host 触发不阻塞，客机若遇全局事件弹窗由主机状态/故事队列驱动 | 🔵 预期无阻断 |
| **战术平板 & Ending C 全屏 UI** | `NivarianTabletController` & `NivarianEndingCUIPatch`（在 `UIRoot_Play.UIRootOnGUI` Prefix 按 `WantsVanillaUiHidden` / `UiHidden` 接管绘制） | 独立自定义全屏 HUD；盲测重点核实客机不误触发隐藏主 HUD 或可正常退出平板 | ⚠ 盲测重点项 |

---

## 三、本次一并落地的通用架构收敛（`ARCH-U7` / `U8` / `U9`）

1. **`ARCH-U7`**（[UniversalRelayProtocol.cs](../../Source/Commands/UniversalRelayProtocol.cs)、[UniversalActionRelay.cs](../../Source/Commands/UniversalActionRelay.cs)、[GenericITabCompSync.cs](../../Source/Commands/GenericITabCompSync.cs)、[ColonyStateProtocol.cs](../../Source/Commands/ColonyStateProtocol.cs)）：
   - 新增 `RelayArgKind.Hediff = 27` 与 `ColonyStateActionKind.PawnHediffScribe = 57`；
   - `GenericITabCompSync.IsExcludedITabType` 放行第三方非核心 `ITab_Pawn_*`，并在交互 `OnGUI` 帧自动对非核心 Mod `Hediff` 采集顶层 XML diff 双向增量刷新（`dirtyCache()`）。
2. **`ARCH-U8`**（[UniversalConfigDialogRelay.cs](../../Source/Commands/UniversalConfigDialogRelay.cs)、[ColonyStateSync.cs](../../Source/Commands/ColonyStateSync.cs)）：
   - 新增 `ColonyStateActionKind.PawnAppearanceWindowSync = 58`；
   - 统一拦截任意非核心 Mod 自定义 `Window` 的 `WindowStack.Add`/`TryRemove`：若窗口唯一绑定了单个已生成 `Pawn`，开窗拍外观与非核心组件快照、关窗仅当发生变更时发送增量同步，未改动 0 发包（覆盖 `Milira.Dialog_MilianHairStyleConfig`、`Vehicles.Dialog_GiveVehicleName`、`Vehicles.Dialog_VehiclePainter` 等）。
3. **`ARCH-U9`**（[UniversalTransferableRelay.cs](../../Source/Commands/UniversalTransferableRelay.cs)）：
   - 新增 `TryExtractWindowTransferables` / `TryPackWindowTransferables` 反射提取任意 `Window` 内的 `List<TransferableOneWay>` 字段（支撑 `Vehicles.Dialog_LoadCargo` 等非 `Dialog_LoadTransporters` 派生装载窗）。
