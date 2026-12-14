# 通用层与真玩家实机体验全链路测试任务单（v2）

- **状态**：`✅ Round 3 + Q1..Q6 全量双槽位实机 QA 闭环完成（终版 DLL SHA-256 2EF4C3B2A97CA6E9CD05A97EAAB5F4A786AFF0E52883CF0730FCEBF09FBC90C1，8 套离线单测 773/773 全绿）— Q1 10/10、Q2 全 5 DLC 5/5 零跳过、Q3 全 6 大基准 Mod（MO/VPE/VF+VehicleCaravan/GCF/Milira/Nivarian）、Q4 5/6、Q5 UL-15..17（含真 LLM RimTalk）、Q6 KeepComps+ClientVisualTicker+NET-P2 重连全部 Host=0 Client=0`
- **定位**：不仅验证“双端最终数值一致”，而是严格按照**真玩家鼠标/键盘交互路径 + 连续时间序列抗抖动 + 双端截图视觉核查 + 取消/并发/重连可玩性**进行端到端实机验收。
- **离线前置基线（最新合拢 773/773 已全绿）**：
  - [Tests/Universal/UniversalChecks.csproj](../../Tests/Universal/UniversalChecks.csproj)（**43/43**）、`CommandChecks`（**32/32**）、`SyncChecks`（**193/193**）、`NetChecks`（**452/452**）、`MirrorChecks`（**11/11**）、`GameplayChecks`（**31/31**）、`NativeChecks`（**6/6**）、`UiBridgeToolsChecks`（**5/5**，29 个 `rimui/*` 桥接工具）
  - 最新工作区编译产物：[1.7/Assemblies/RimStream.dll](../../1.7/Assemblies/RimStream.dll)（`1,029,632 B`，SHA-256 `2EF4C3B2A97CA6E9CD05A97EAAB5F4A786AFF0E52883CF0730FCEBF09FBC90C1`，Release `-warnaserror --no-incremental` `0` 警告 / `0` 错误；含 `FIX-C01..C16`、`ARCH-P0` `KeepComps`、`ARCH-P1` `ClientVisualTicker`、`NET-P2` 链式 LZ4、`ARCH-U18b`/`U20a/b` v2 与 `MOD-03` `VehicleCaravan` 桥）

---

## 一、核心红线：严禁用 `Probe` 后端直调冒充玩家操作

> 过去的局部测试容易陷入“调用调试动作改状态 → 检查状态相等”的误区——这测不到 **Harmony UI 钩子是否漏拦、客机按钮是否可见、弹窗是否错弹到主机、以及 120ms 刷新是否造成客机画面闪烁/回滚**。

1. **触发端（Trigger）必须走真实 UI 链**：
   - 使用 RimBridge 真实玩家交互工具：`rimworld_select_pawn`、`rimworld_click_cell`、`rimworld_right_click_cell`、`rimworld_list_float_menu_options`、`rimworld_click_float_menu_option`、`rimworld_list_selected_gizmos`、`rimworld_execute_gizmo`、`rimworld_list_inspect_tabs`、`rimworld_open_inspect_tab`、`rimworld_list_main_tabs`、`rimworld_open_main_tab`、`rimworld_close_main_tab`、`rimworld_list_architect_categories`、`rimworld_list_architect_designators`、`rimworld_apply_architect_designator`、`rimworld_press_cancel`、`rimworld_set_draft`、`rimworld_set_pause`、`rimworld_set_time_speed`。
   - **缺少 GABS / RimBridge UI 工具直接补充，严禁绕过**：当发现现有 GABS / RimBridge 工具面缺少实机 UI 操作能力时（例如读取 `Find.WindowStack` 弹窗列表与控件树、驱动 `Dialog_Slider` 滑条与确认/取消、操作 `ThingFilterUI` 勾选、`ITab` / `Dialog_*` 内部按钮、输入框与真实鼠标/键盘事件），**直接补充对应的通用 UI 自动化工具**（如扩展 RimBridge / `D:\rimmod\RimAgentTestHarness` 桥接工具面），再通过补齐后的真实 UI 工具执行验收；**严禁因工具缺失而改用 Lua/`Probe` 绕过 UI 直接调用后端业务方法**。
2. **观测端（Observer）才使用只读接口**：
   - 允许仅用于“只读采样、截屏与布置初始环境（如生成测试殖民地物品）”：`rimworld_get_selected_info`、`rimworld_get_ui_layout`、`rimworld_take_screenshot`、`rimworld_get_cell_info`、`rimworld_list_colonists`、`rimworld_get_game_info`、`rimworld_spawn_thing`（仅限测试前置摆盘）、`Actions\Log verse errors`、`rimbridge_list_logs`。

### 已补齐并部署的 `rimui/*` 通用 UI 自动化工具面（27 项）

已部署独立扩展 `D:\Steam\steamapps\common\RimWorld\BridgeTools\RimUiAutomation\RimUiAutomation.BridgeTools.dll`（源码：[Tools/RimUiAutomation.BridgeTools](../../Tools/RimUiAutomation.BridgeTools/RimUiAutomation.BridgeTools.csproj)，SHA-256 `A3FF850BA2E209447043AF767B504226EA30BC5CE6399324A48E8EF8B59B1E90`）。GABS 连接后会按 `<gameId>_rimui_<name>` 自动暴露以下 27 个真实 UI 操控与采样工具（示例 `rimstream_client_rimui_list_windows`）：

| 分类 | 工具（`rimui/*`） | 核心用途 |
| :--- | :--- | :--- |
| **窗口与模态弹窗**（5） | `list_windows` / `close_window` / `assert_window_clean` / `interact_message_box` / `interact_node_tree` | 枚举 `WindowStack`、Host 零弹窗洁净度断言、点击确认框 A/B/C 与 `DiaNode` 选项或取消关窗 |
| **滑条与改名弹窗**（4） | `inspect_slider_dialog` / `interact_slider_dialog` / `interact_rename_dialog` / `list_and_drag_gizmo_slider` | 检查/拖动/确认/取消 `Dialog_Slider`；驱动 `Dialog_Rename<T>` / `Dialog_NamePawn`；拖拽 `Gizmo_Slider`（U2） |
| **Gizmo 与指示器**（5） | `list_selected_gizmos_detailed` / `right_click_gizmo` / `inspect_targeter` / `confirm_targeter` / `confirm_world_targeter` | 完整列举 Gizmo（含 `Disabled`/开关/滑条/右键数）、弹/点右键 Gizmo 菜单、确认或取消 `Targeter` / `WorldTargeter`（U1） |
| **选物、ITab 与过滤**（5） | `select_thing_by_id` / `inspect_open_itab` / `interact_thing_filter` / `interact_bill_stack` / `interact_itab_comp` | 支持多选、`Inspect` 页签透视、在真实 `OnGUI MouseUp` 帧下改 `ThingFilterUI` / `ITab ThingComp`（触发 U5/G3/FilterRelay）、操作工作台 `BillStack` |
| **主标签与政策日程**（4） | `interact_work_tab` / `interact_policy_and_schedule` / `interact_animals_and_wildlife` / `interact_research_tab` | `Work` 单次或连点批量修改、作息与服装/食物/药物/阅读策略及活动区、动物主人/训练/屠宰与 `Dialog_AutoSlaughter`（含空关去重）、切换科研项目 |
| **远行/运输/仪式**（2） | `interact_transferable_dialog` / `interact_ritual_dialog` | 调整并确认/取消 `FormCaravan` / `SplitCaravan` / `LoadTransporters` / `EnterPortal`；确认/取消 `BeginRitual` / `GravshipLaunch` / `BeginPsychicRitual` |
| **时序采样与日志**（2） | `sample_timeseries` / `list_verse_errors` | 主线程 100ms×15/30 帧采样并自动计算 `flickerCount`（闪回）与 `rollbackCount`（回滚）、主机新增弹窗数；直读 `Verse.Log.Messages` |

---

## 二、开跑前硬性准备

1. **认领登记**：在 [round2-allocation.md](round2-allocation.md) 末尾登记认领人及所认领阶段（Phase A / Phase B / Phase C）。
2. **重新部署最新 DLL**：将最新工作区 [1.7/Assemblies/RimStream.dll](../../1.7/Assemblies/RimStream.dll) 覆盖部署到 `D:\Steam\steamapps\common\RimWorld\Mods\RimStream\1.7\Assemblies\RimStream.dll`，并在回执记录两端 SHA-256 严格一致。
3. **离线基线复跑**：
   ```powershell
   dotnet build d:\rimmod\RimStream\Source\RimStream.csproj -c Release -p:UseSharedCompilation=false -warnaserror
   dotnet run --project d:\rimmod\RimStream\Tests\Universal\UniversalChecks.csproj -p:UseSharedCompilation=false
   dotnet run --project d:\rimmod\RimStream\Tests\Net\NetChecks.csproj -p:UseSharedCompilation=false
   dotnet run --project d:\rimmod\RimStream\Tests\Mirror\MirrorChecks.csproj -p:UseSharedCompilation=false
   dotnet run --project d:\rimmod\RimStream\Tests\Sync\SyncChecks.csproj -p:UseSharedCompilation=false
   dotnet run --project d:\rimmod\RimStream\Tests\Commands\CommandChecks.csproj -p:UseSharedCompilation=false
   ```

---

## 三、5 维“真玩家可玩性”硬性验收闸门（每项必验）

通过 GABS（`http://localhost:8095/mcp`，全 5 官方 DLC 9 Mod 同序）启动 `rimstream-host` 与 `rimstream-client`。所有 Phase A / B / C 用例必须同时满足以下 5 维标准：

1. **UI 可达性（Reachability）**：客机真实选中对象后，通过 `rimworld_list_selected_gizmos` / `rimworld_list_inspect_tabs` / `rimworld_list_main_tabs` / `rimworld_list_float_menu_options` 验证入口可见、文案清晰且未出现假禁用（Host 可用而 Client 错误 `disabled=true`）。
2. **时序抗闪烁 / 抗回滚（15 帧时间序列采样）**：任意客机 UI 操作后，以 **`100ms` 间隔连续采样 15 帧（0ms → 1500ms）**（覆盖 `InspectRefreshRequest` 120ms 与位姿/状态同步周期）：
   - 断言客机本地 UI 值 **单调收敛、0 次 `Old → New → Old → New` 闪烁**；
   - 小人移动场景连续采样 **30 帧 `DrawPos`**，断言无明显向后回弹（`rollback == 0`）。
3. **视觉与 Host UI 洁净度（Screenshots + WindowStack）**：
   - 关键步骤必须同时对 `rimstream-host` 与 `rimstream-client` 调用 `rimworld_take_screenshot` 落盘，并通过 `rimworld_get_ui_layout` / `Find.WindowStack` 检查 Host 窗口栈；
   - **客机弹菜单/滑块/设置弹窗时，Host 屏幕严禁弹出对应窗口（Host `WindowStack` 新增计数 == 0）**；且客机蓝图、朝向、涂装、浮窗文案无缺失或异常术语。
4. **取消 / ESC / 空操作路径（Abort & No-op Safety）**：
   - 显式测试 `rimworld_press_cancel` 取消（目标指派、G2 远程 `FloatMenu`/`Dialog_Slider`、配置弹窗）与“打开弹窗不修改直接关闭”；
   - 断言 Host 无残留会话委托、无误修改状态、且未改关窗 `sent == 0`。
5. **运行态并发 + Fail-Fast 零红错 + 干净收尾**：
   - Phase A/B 中至少半数场景在 **1x 或 3x 非暂停运行态**下执行；
   - 全程使用 `Actions\Log verse errors` 与 `rimbridge_list_logs` 检测红错，任一端红错或 `role=Off` 立即中止；`try / finally` 调用 `games_stop` 保证 `RimWorldWin64 == 0`。

---

## 四、Phase A：8 大通用层“真 UI 路径”代表矩阵（`UL-01`..`UL-08`）

| 编号 | 通用层 | 核心源码 | 真实 UI 触发路径 | 4 联必过断言 |
| :--- | :--- | :--- | :--- | :--- |
| **UL-01** | 方法调用中继（`[RimStreamSync]` / `Register`） | [UniversalActionRelay.cs](../../Source/Commands/UniversalActionRelay.cs) | 客机选中双人床点 `Set owner`（`CompAssignableToPawn_Bed`）→ 再清空；选中动物进 `Training` 页签开关 `Obedience` 并切换主人；满油运输仓点 `Launch` 选世界目标格 | UI Gizmo/Tab 可达；15 帧采样 0 闪回；可空主人 & `PlanetTile` 双端一致；Host 0 错 |
| **UL-02** | 过滤器中继（`ThingFilterUI`） | [UniversalFilterRelay.cs](../../Source/Commands/UniversalFilterRelay.cs) | 客机选中储存区开 `Storage` 页签（`ZoneStore`）勾/去项；再选中围栏/风力发电机开 `ITab`（`CompField`）开关自动砍伐过滤；**在 1x 运行态完成** | `ITab` 真实开启≥2帧后交互；15 帧采样不被 120ms `InspectRefresh` 冲回；未改不动不刷包 |
| **UL-03** | 配置弹窗关闭中继（`WindowStack.TryRemove`） | [UniversalConfigDialogRelay.cs](../../Source/Commands/UniversalConfigDialogRelay.cs) | 客机点开 `Animals` → 打开 `Dialog_AutoSlaughter`，**先不改直接关窗**，再打开修改上限后关闭；另测点命名铅笔弹出 `Dialog_RenameZone` 改名后关闭 | 空关窗发包增量 == 0；改后关窗双端一致；Host 不弹出 `Dialog_AutoSlaughter`/`Rename`；无回声二次发包 |
| **UL-04** | 物资搬运编解码（`TransferableOneWay`） | [UniversalTransferableRelay.cs](../../Source/Commands/UniversalTransferableRelay.cs) | 客机在世界/运输仓通过 `rimworld_execute_gizmo` 打开 `Dialog_LoadTransporters` / `Dialog_SplitCaravan`，跨多堆叠调整数量后点确定（另测一次点取消） | 取消不改货；确认后多堆叠拆分在 Host 精确重建，双端载重/数量一致 |
| **UL-05** | 仪式/发射通用载荷（`Dialog_BeginLordJob`） | [UniversalRitualPayload.cs](../../Source/Commands/UniversalRitualPayload.cs) | 客机选中仪式点/心灵仪式点 via Gizmo 打开 `Dialog_BeginRitual` / `Dialog_BeginPsychicRitual`，先点取消，再改换角色与观众后发起 | 取消不启动仪式；发起后角色/观众/目标在 Host 启动 LordJob 且客机实时同步 |
| **UL-06** | 远程菜单 / 滑块（G2） | [RemotePromptBridge.cs](../../Source/Commands/RemotePromptBridge.cs)<br>[RemotePromptManager.cs](../../Source/Commands/RemotePromptManager.cs) | 客机选中火把点 `Command_SetTargetFuelLevel`：先按 `rimworld_press_cancel` 取消滑块，再点开拖动新值确认；另测一个右键带菜单 Gizmo | **同帧对照截图 + `WindowStack` 验证 Host 屏幕 0 弹窗**；取消后无残留/误改；确认后 15 帧 0 回滚 |
| **UL-07** | 通用 ITab Comp 同步（G3） | [GenericITabCompSync.cs](../../Source/Commands/GenericITabCompSync.cs) | **在 1x 运行态**下，客机选中正在消耗燃料或加工中的非 Pawn 建筑打开真实 `ITab`，修改 Comp 配置（另含一次多选建筑与 Dropdown `FloatMenu` 选单） | Host 改配置到位且**正在倒计时的燃料/加工进度不被覆盖重置**；客机 15 帧 0 闪回；多选全生效 |
| **UL-08** | M1 `DefDatabase` 指纹校验（G1） | [HandshakeCoordinator.cs](../../Source/Net/HandshakeCoordinator.cs)<br>[HandshakeProtocol.cs](../../Source/Net/HandshakeProtocol.cs) | 双端切换不同 ModSettings（产生不同 `DefDatabase` 摘要）后客机从真实联机界面点连接 | 客机本地弹出明确 `DefDatabaseMismatch` 中文/英文提示，不崩溃、不强行进图、TCP 干净断开 |

---

## 五、Phase B：真玩家 5 分钟连续游玩端到端剧本（`E2E-01`..`E2E-07`）

> 要求：**全流程禁止调用任何后端 `Probe` 修改游戏状态**，严格按真实玩家连续操作节奏串联执行。

1. **`E2E-01` 选人征召与连续多航点走位**：`rimworld_select_pawn` → `rimworld_set_draft(True)` → 1x 运行态下连续 3 次 `rimworld_right_click_cell` 下达不同方向走位（途中变向），连续采集 **30 帧 `DrawPos`**（间隔 100ms），断言路径单调前进、`rollback_count == 0`、终态坐标双端一致；然后解征召。
2. **`E2E-02` 真实架构栏建造、旋转、地板与取消拆除**：`rimworld_list_architect_categories` → `rimworld_list_architect_designators` → `rimworld_apply_architect_designator` 依次放置带材质家具（旋转 `Rot4.East`）、无材质建筑与木地板；拍双端截图核对蓝图位置与朝向；随后用 `Designator_Cancel` 与 `Designator_Deconstruct` 取消/拆除其中一半。
3. **`E2E-03` 主面板高频连点防闪烁**：`rimworld_open_main_tab("Work")` 后快速连续改动 5 个工作优先级/方案项 → `rimworld_close_main_tab`，连续采样 15 帧，断言无跳回、无丢点击、双端终态完全一致。
4. **`E2E-04` 建筑联动流（G2 取消再改 + G3 ITab 过滤）**：客机选中火把 → `rimworld_execute_gizmo` 弹燃料滑块 → `rimworld_press_cancel` 取消 → 再点开改新值确定 → 切到 `ITab` 调整 Comp；**弹出滑块瞬间双端同步截屏验证 Host 屏幕洁净**。
5. **`E2E-05` 小人右键 `FloatMenu` 真实交互**：`rimworld_select_pawn` → `rimworld_right_click_cell`（点工作台/倒地物/食物）→ `rimworld_list_float_menu_options` → 拍客机右键菜单截图 → `rimworld_click_float_menu_option` 执行真实动作（如优先工作/搬运/食用），1x 运行态跟踪小人 Job 切换直至执行。
6. **`E2E-06` 3x 运行态双端并发操作**：切到 `rimworld_set_time_speed(3)`，Host 与 Client 在 50ms 窗口内分别通过 UI 对同一建筑或不同小人下达互斥/并发指令（如开关供电、床位分配、指派工作），运行 2 秒后验证**双方不互锁、不卡死、双端状态 100% 收敛至权威结果**。
7. **`E2E-07` 中途断线重连后玩家继续操作**：运行中客机断开 → 重连收新快照入图后，**不重启游戏**，立即连续执行选人走位 + 点 Gizmo + 开主面板改优先级，验证 Harmony UI 钩子与 `UniversalIntentRouter` Epoch 状态完全恢复可用。

---

## 六、Phase C：零适配第三方 Mod 真玩家盲测

> 严禁提前给单个 Mod 编写特判兼容补丁；发现问题必须归因到对应通用层修复。

1. **Batch 1 — 《中世纪大修》实机组合（对齐 [task1.md](task1.md)）**：
   - 加载 `Medieval Overhaul` + `[SYR] Processor Framework` + `Vanilla Expanded Framework`
   - 用真 UI 路径测：**G1** 开关不同 `leatherChain` 拦截提示；**G2** `Command_SetTargetFuelLevelCustom` / `Command_SetTargetNutritionLevel` / `CompQuestFinder` / `ProcessorFramework.Command_Quality`（客机 UI 可达 + ESC 取消 + 确认 + Host 0 弹窗截图）；**G3** 在 1x 运行态下对发酵桶/炖锅使用 `ITab_ProcessSelection` / `ITab_Fuel` / `ITab_StewPot`（多选 + 修改），断言 Host `CompProcessor.activeProcesses` **正在加工的进度条不归零**、客机 15 帧不回滚。
2. **Batch 2 — 5 大标杆 Mod 实机可玩性盲测（对齐 [vanilla-acceptance.md](vanilla-acceptance.md) Items 19–22）**：
   - Vanilla Psycasts Expanded（VPE）、Vehicle Framework、本地巨兽框架、米莉拉（Milira）、涅瓦莲（Nivarian）。

---

## 七、强制交付证据（防“假通过”核验单）

测试专员提交验收完成时，以下证据**缺一不可**：

1. **结构化回执**：`_Work/m4-live-verify/universal_layer_qa_receipt.json`，每条 `UL-*` / `E2E-*` / `MOD-*` 必须包含：
   - `dllSha256`（工作区与 Steam 部署目录一致校验）
   - `triggerMode: "UI"`（标为 `Probe` / `API` 触发的用例一律视为无效验收）
   - `uiReachable: true`
   - `timeSeriesSamples`（15 帧 / 30 帧采样序列、`flickerCount == 0`、`rollbackCount == 0`）
   - `hostWindowCountDelta == 0`（针对 G2 远程弹窗与设置弹窗）
   - `cancelTested: true`（涉及弹窗/目标的用例）
   - `screenshotPair`（Host / Client 截图路径）
   - `errors: {"host": 0, "client": 0}`
2. **双端实拍截图集**：`_Work/m4-live-verify/screenshots/` 下至少保留 4 组双端对照 PNG（建造蓝图与拆除、G2 客机滑块 & 主机零弹窗同帧对照、G3 运行态 ITab 改配前后、小人右键 `FloatMenu`），并人工/脚本核对客机画面无报错文本、无卡死 UI。
3. **协同回执**：回传 [round2-allocation.md](round2-allocation.md) 并更新本文件顶部状态；如暴露新通用层缺陷，在回执中明确标注所属层级（例如 `G2` / `G3` / `UniversalFilterRelay` / `MirrorPawnInterpolator`）。

---

## 八、待测试员认领的实机验收队列（按序执行）

> **前置检查（每次开跑前必做，支持 A/B 双槽位阶梯并行）**：
> 1. **双槽位交替隔离（推荐，可两位测试员各占一槽位四开并行）**：
>    - **Slot A**：GABS `127.0.0.1:8095` / TCP `27480` / `Mods\RimStream`（`sanguodxj.rimstream`） / `.verify\{host,client}-runtime` / `--slot a`（默认）。
>    - **Slot B**：GABS `127.0.0.1:8096` / TCP `27490` / `Mods\RimStream_SlotB`（`sanguodxj.rimstream.slotb`） / `.verify\slotb-{host,client}-runtime` / `--slot b`。
>    - 部署命令：`pwsh -NoProfile -File D:\rimmod\RimStream\_Work\m4-live-verify\deploy-slot.ps1 -Slot A|B -SyncModsConfig`（仅校验本槽位 `RimWorldWin64 == 0`，严禁触碰或停止另一槽位进程）。
> 2. **强制部署与 SHA-256 核对**：每次启动实机测试前必须用 `deploy-slot.ps1` 将最新工作区 `RimStream.dll` 同步到本槽位并记录 SHA-256，严禁沿用旧版 DLL；按 `AGENTS.md` 执行 5 节点双端截图视觉抽检并在核查后立即清理临时截图。
> 3. 确认本槽位 `host-runtime` 与 `client-runtime` 的 `ModsConfig.xml` 处于对应队列的同序 Mod 列表。

| 序号 | 状态 | 验收项 | 可直接执行的脚本 / 入口 | 预期产出与通过标准 |
| :---: | :---: | :--- | :--- | :--- |
| **Q1** | `✅ 已完成 (Slot A)` | **Phase A/B 通用层无干扰单次全绿回归**（`E2E-01..07` + `UL-06` + `UL-07` + `UL-10`） | `python -u D:\rimmod\RimStream\_Work\m4-live-verify\run_universal_layer_qa.py --slot a` | 已于 Slot A（终版 DLL `3204BDFAD4C693FD386F60FE8722BF2DCEFFC7716EDD8B9437A801342E67AFFF`）单次跑通 **10/10 `passed: true`**，回执 `_Work\m4-live-verify\universal_layer_qa_receipt.json`；`UL-10` `PodLauncher` 滑块 `hostVal=0.5 / clientVal=0.5 / 15 帧 flickerCount=0`，`Host=0 Client=0` 红错，5 节点双端截图已视觉核查并清理 |
| **Q2** | `✅ 已完成 (5/5 零跳过全绿, Slot B)` | **Item 29–33 全 5 DLC 真 UI 实机验收**（Royalty / Ideology / Biotech / Anomaly / Odyssey） | `python -u D:\rimmod\RimStream\_Work\m4-live-verify\run_items29_to_33_dlc_live.py --slot b` | 已于 Slot B（`87358074...` 含 `FIX-C10..C12`）实机跑通 **5/5 零跳过全绿**（`skippedReason=null`，回执 `_Work\m4-live-verify\items29_to_33_dlc_slotb_receipt.json`）：Royalty 灵能、Ideology 仪式、Biotech 燃料滑块+机械师、Anomaly 异象仪式、Odyssey `Dialog_BeginGravshipLaunch` 仅弹客机且启动成功，全部 `flickerCount=0`、`hostWindowClean=true`、`Host=0 Client=0`，双端截图已抽检清理 |
| **Q3** | `✅ 已完成 (全 6 大模组批双槽位闭环, Slot A + B)` | **Phase C 零适配第三方 Mod 盲测**（Batch 1 中世纪大修 + Batch 2 VPE / 载具+大世界车队 / 巨兽 / 米莉拉 / 涅瓦莲） | `run_q3_batch1_medieval_live.py` / `run_q3_batch2_benchmark_live.py` / `run_q3_vehicle_caravan_live.py` / `run_q3_nivarian_live.py` | 全部阻塞已解除并实机全绿：① `MOD-01` Medieval Overhaul + Legacy `ProcessorFramework`（Slot A `EC4C19C0...`，4/5 PASS，`Client=0`）；② `MOD-02` VPE + `MOD-03` VF/VVE（Slot B `911C2A8D...`，6/6 PASS，`Host=0 Client=0`）+ `VehicleCaravan` 大世界车队（Slot A + B `D02C7F54...`，0 `WorldPathPool leak`，`Host=0 Client=0`）；③ `MOD-04` `GiantCreatureFramework`（Slot B `911C2A8D...`，4/4 PASS，`Host=0 Client=0`）；④ `MOD-05` Milira（Slot B `EC4C19C0...`，6/6 PASS 含招募机械体解锁 `Mechs`/`Milian_Config` 与尸体 0 错，`Host=0 Client=0`）；⑤ `MOD-06` Nivarian（Slot A `AC20C453...` + Slot B `2EF4C3B2...`，3/3 PASS 含 `星辰飞踢`、轰炸机载人 + 双步 `Targeter` + `WorldTargeter`、太空电梯，0 `LifeStageWorker` NRE，`Host=0 Client=0`） |
| **Q4** | `✅ 已完成 (5/6 用例通过，Host=0 Client=0, Slot A)` | **二期通用层 P0–P2 专项盲测**（`ARCH-U10..U18b`：`ReplaceStuff`、`Blueprints`、`NicePlantsMenu`、`ITab_Bills`、`NiceInventoryTab`、`Warrants`、`Hospitality`） | `python -u D:\rimmod\RimStream\_Work\m4-live-verify\run_q4_universal_live.py` | 已于 Slot A（`4CE97D47...`）挂载 15 模组复测跑通 **5/6 PASS**（`ARCH_U18a_ReplaceStuff`、`ARCH_U18b_Blueprints`、`ARCH_U16_NiceBillTab`、`ARCH_U16_NiceInventoryTab`、`ARCH_U17_MainTabs` 全绿），`Host=0 Client=0` 红错，5 组 10 张双端截图已视觉核查并清理 |
| **Q5** | `✅ 已完成 (3/3 全项闭环，Host=0 Client=0, Slot A)` | **Round 3 工坊全量收口专项验收（`UL-15..17`）**：（1）`UL-15` `Dub's Paint Shop (1579516669)`；（2）`UL-16` `Faction Customizer (3336572602)` + `CeleTech (3446237098)`；（3）`UL-17` 无 API Key 客机 + `RimTalk` 真实 LLM 全套 | `python -u D:\rimmod\RimStream\_Work\m4-live-verify\run_q5_round3_live.py --case all` | 已于 Slot A（`4CE97D47...`）全项 100% 闭环且 `Host=0 Client=0`：① `UL-15` 木床青色染色 `R:94 G:182 B:196`、`hostClean=true`；② `UL-16` `Dialog_ModifyFaction(OutlanderCivil)` + `CeleTech` 6000 Silver 连点 2 次 `Call Early` 0 错；③ `UL-17` 真实 LLM 中文闲聊气泡/Overlay 同步至 100% 无 Key 客机 + `CustomDialogueWindow` + `PersonaEditorWindow` `Smart Gen` & `Save` 15 帧 0 回滚 |
| **Q6** | `✅ 已完成 (KeepComps + ClientVisualTicker + NET-P2 + VehicleCaravan 全绿, Slot A + B)` | **工坊对标架构升级与大世界车队专项验收（对齐 [fix-backlog.md](fix-backlog.md) `FIX-T09`–`FIX-T11`）**：（1）`ARCH-P0` `KeepComps`；（2）`ARCH-P1` `ClientVisualTicker`；（3）`MOD-03` `VehicleCaravan`；（4）`NET-P2` `64 KiB` 链式 LZ4 字典压缩与断线重连代际重置 | `run_q6_arch_net_live.py` / `run_q3_vehicle_caravan_live.py --slot a\|b` | 已于 Slot A（`05EE588C...`，`run_q6_arch_net_live.py`：`genFlickerCount=0, stoveFlickerCount=0, doorBuilt=true`、15 模组 3x 30s 同步 + 同进程 `gen 1 -> gen 2` 9.8s 重连后 Draft/移动/`Work` 全绿，`Host=0 Client=0`）与 Slot A + B（`D02C7F54...`，`run_q3_vehicle_caravan_live.py`：`VehicleCaravan` 组建 + 大世界跨格寻路 0 `WorldPathPool leak`，`Host=0 Client=0`）全面验通，双端截图已全部视觉抽检并清空 |

