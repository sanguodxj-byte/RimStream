# 创意工坊 RimTalk 系列模组联机完全兼容专项架构与研发任务单

- **范围界定**：已排除全部本地私有开发/未发布模组（排除 `RimTalkWebMcpBridge`、`RimTalk_TransmogBridge` 及本地目录私有改版包），**严格聚焦 Steam 创意工坊 `294100` 已订阅的 RimTalk 系列模组**，实现双端 100% 完整联机兼容。
- **职责边界**：架构审查与静态字节码设计文档；代码开发前须在 [round2-allocation.md](round2-allocation.md) 登记写窗，双机实机验证统一交由测试专员执行。
- **核心协议载体**：复用 RimStream v2 现成双向命名通道 `PacketType.CustomModSync (40)`（`UniversalIntentRouter.RegisterCustomModHostHandler` / `RegisterCustomModClientHandler`，上限 `256 KiB`，自带 `HostEpoch` 隔离与 `256` 滑窗去重），零底层协议改动、零编译期第三方 DLL 引用。

## 一、创意工坊 RimTalk 系列模组反编译定性全表（排除本地模组后）

创意工坊 `294100` 中与 RimTalk 相关的全部模组共 **4 款工坊模组**（外加可选气泡联动模组 `1516158345` `Interaction Bubbles`），排除本地私有扩展后整体复杂度大幅收敛，仅需 **约 240 行软反射桥接代码**即可完整打通：

| 工坊 ID | 工坊模组名称 | 程序集 (`DLL`) | 反编译确认的核心交互与数据链路 | 联机适配方案 |
| :--- | :--- | :--- | :--- | :--- |
| **`3551203752`** | **RimTalk（核心本体）** | `RimTalk.dll` | `TickManagerPatch.Postfix` 驱动对话请求；`TalkService.GenerateTalk` 发起后台流式 LLM 请求；`TalkService.DisplayTalk` -> `CreateInteraction` -> `Find.PlayLog.Add(PlayLogEntry_RimTalkInteraction)` 弹出气泡；`CustomDialogueService.DispatchDialogue` 处理玩家打字/宣告/预设/走近对话；`PersonaEditorWindow` 编辑 `Hediff_Persona`（已实现 `ExposeData`）；`RimTalkWorldComponent`（已实现 `ExposeData`）；`Overlay` 读取 `ApiHistory` 绘制屏幕聊天记录 | **`RimTalkCompatBridge` 三大通道全接管**（`rimtalk.utterance` + `rimtalk.custom_dialogue` + `rimtalk.persona`） |
| **`3631632728`** | **RimTalk Dialogue Patch** | `RimTalkDialoguePatch.dll` | `CustomDialogueWindow_Patch.DoWindowContents_Prefix` 将单行文本框升级为多行自动换行 `GUI.TextArea`，点击发送仍反射调用 `CustomDialogueWindow.SendDialogue` -> `CustomDialogueService.DispatchDialogue`；`Patch_RitualChat.Postfix` 在 `Pawn.GetGizmos` 新增对话按钮打开 `CustomDialogueWindow`；`Patch_AnnouncementListenerPersona` 补充听众人设上下文 | **零额外协议自动兼容**：将 `Patch_RitualChat` 加入客机本地开窗白名单；发送动作直接落入 `DispatchDialogue` 服务层拦截器 |
| **`3612632140`** | **RimTalk Event+** | `RimTalkEventPlus.dll` | 监听 `IncidentWorker.TryExecute`、`Quest`、`LordMaker`，在 `ThreatTrackerComponent` / `QuestAffectsMapCacheComponent`（继承 `GameComponent` 并重写 `ExposeData`）记录战场态势，并通过 `PromptService.DecoratePrompt` 注入提示词 | **主机天然直通**：事件触发与提示词组装均在主机权威侧运行；其 `GameComponent` 已由 U6 `ModComponents`（1.5s 哈希同步）自动镜像 |
| **`3431511558`** | **DMS - Control Spine（内置 RimTalk 联动）** | `RKCS_RimTalkBridge.dll` | `HediffComp_MasterLink`（实现 `CompExposeData`、`CompGetGizmos`）与 `RimTalkMasterInject` / `RimTalkOriginMemoryInject` 提示词注入 | **天然直通**：`HediffComp` 随原版 `Hediff` Scribe 与 M4 Gizmo 漏斗同步；提示词注入在主机运行 |
| **`1516158345`** | **Interaction Bubbles（可选气泡联动）** | `Bubbles.dll` | `RimTalk.Compatibility.BubbleCompatibilityPatch` 动态挂钩 `Bubbles.Core.Bubbler.Add(LogEntry)` | **双模全兼容**：客机收到广播注入 `Find.PlayLog.Add` 后，主客机可各自独立选择 `Native` 原生缩放气泡或 `InteractionBubbles` 气泡 |

## 二、核心适配架构：主机单脑推理 + 客机零 Key 镜像

1. **主机独占 LLM 推理权**：
   - 全房间仅 **主机（Host）** 调用 `AIService.ChatStreaming` 请求外部/本地大模型接口。
   - **客机零配置体验**：客机无需填写 API Key、不会产生双份 Token 消耗，也不会因双端各自请求非确定性 LLM 导致主客机看到不同台词。
2. **客机双重静默护栏（`RT-GUARD-01` & `RT-GUARD-02`）**：
   - **`RT-GUARD-01`**：在 `MirrorWorldBootstrap.IsCurrentGameMirror` 下，对 `RimTalk.Service.TalkService.GenerateTalk` 与 `GenerateTalkDebug` 挂 Prefix 返回 `false`，确保客机应用远程战斗/受伤/心情变化时绝不触发后台 HTTP 请求。
   - **`RT-GUARD-02`**：在客机镜像态下对 `RimTalk.Service.TalkService.DisplayTalk` 挂 Prefix 返回 `false`，气泡弹出时机 100% 由主机 `ReplyInterval` 权威控速后通过 `rimtalk.utterance` 实时下发。

## 三、`RimTalkCompatBridge` 三大精简协议通道设计（`Source/Commands/RimTalkCompatBridge.cs`）

全部通过 `GenTypes.GetTypeInAnyAssembly` 与 `AccessTools` 软反射绑定，未安装 `RimTalk` 时 `ApplyAll` 在 1 微秒内空返回。

### 1. 通道 1：`rimtalk.utterance`（Host -> All Clients，实时气泡、`PlayLog` 与 `Overlay` 聊天窗同步）

- **小人开口广播（`Kind = 1`）**：
  - **主机捕获**：`PlayLog.Add(LogEntry entry)` Postfix（当 `RimStreamSession.IsHost` 且 `entry` 类型为 `RimTalk.PlayLogEntry_RimTalkInteraction` 时）。主机提取 `(InitiatorThingId, RecipientThingId, CachedString, ConversationId, (int)InteractionType, (int)TalkType, HasDirective, TicksAbs)`，立即预写主机 `RimTalkWorldComponent.SetTextFor(entry, CachedString)`（保证中途热加入客机在 M2 全图快照中完整保留历史对话日志），随后广播至所有已认证客机。
  - **客机还原（在 `MirrorSyncRuntime.EnterApplyRemoteScope()` 内）**：
    1. 按 `thingIDNumber` 解析 `initiator` 与 `recipient`，反射构造 `PlayLogEntry_RimTalkInteraction` 并写入 `_cachedString`、`ConversationId`、`InteractionType`、`TalkType`、`HasDirective`、`ticksAbs`；
    2. 写入客机 `RimTalkWorldComponent.SetTextFor(entry, CachedString)` 并调用 `Find.PlayLog.Add(entry)`（自动触发客机 `SpeechBubbleDrawer.AddBubble` 原生气泡或 `Interaction Bubbles` 气泡）；
    3. 向客机 `ApiHistory` 写入一条 `SpokenTick = TicksAbs` 的已发言 `ApiLog` 并调用 `RimTalk.UI.Overlay.NotifyLogUpdated()`，使客机屏幕 `Overlay` 聊天记录窗与主机实时逐行一致。
- **玩家发言行广播（`Kind = 2`）**：
  - **主机捕获**：`CustomDialogueService.ExecuteDialogue` Postfix（当 `PawnUtil.IsPlayer(initiator)` 为真时）。广播 `(PlayerLabel, RecipientThingId, Message, (int)TalkType, ConversationId, SpokenTick)`；客机调用 `ApiHistory.AddUserHistory` 设 `SpokenTick` 并刷新 `Overlay`，让全房间玩家实时看到任意玩家发出的金色对话/宣告台词。

### 2. 通道 2：`rimtalk.custom_dialogue`（Client -> Host，自由打字、多行输入、宣告、预设与附图对话）

- **本地开窗放行（防主机误弹窗）**：
  - 调用现成 `UniversalIntentPatches.RegisterLocalOnlyGizmoPredicate`：识别 `cmd is Command_Action ca && ca.action?.Method.DeclaringType?.Assembly.GetName().Name is "RimTalk" or "RimTalkDialoguePatch"`，使底部 `Chat`、`Announce` 与 `RimTalk Dialogue Patch` 的 `TalkToPawn` 按钮在**点击方客机本地弹出 `CustomDialogueWindow`**（主机零弹窗）。
  - 在 `UniversalIntentPatches` 对称补 6 行 `RegisterLocalOnlyFloatMenuPredicate`：放行 `RimTalk.Patch.FloatMenuPatch` 生成的右键对话项与快捷预设项在客机本地执行。
- **统一服务层上行**：
  - 客机 Prefix 拦截 `CustomDialogueService.DispatchDialogue(Pawn initiator, Pawn recipient, string message, bool isAnnouncement, string imageBase64)`：
    - 当 `PawnUtil.IsPlayer(initiator)` 为真时编码 `InitiatorIsPlayer = true`（主机端用本机 `Cache.GetPlayer()` 还原），否则传真实 `initiator.thingIDNumber`（Pawn->Pawn 对话）；
    - 若开启 `Ctrl+1` 视觉附图，`imageBase64` 限幅 `<= 180 KiB` 装入 `256 KiB` `CustomModSync` 帧；
    - 主机收到后权威调用 `CustomDialogueService.DispatchDialogue`（若 Pawn->Pawn 距离 `> 20f`，主机自动下发 `JobDefOf.Goto` 走近后触发对话）。

### 3. 通道 3：`rimtalk.persona` 与 `rimtalk.persona_smartgen`（Bidirectional，人设编辑器与无 Key 远程智能生成）

- **人设保存与记忆清理上行**：客机在本地角色卡/健康页打开 `PersonaEditorWindow` 后，点击 `Save`（`PersonaService.SetPersonality` / `SetTalkInitiationWeight`）或在 `Memories` 页签删除/清空原生记忆条目时，将 `(PawnThingId, HediffPersonaXml)` 发往主机原位更新 `Hediff_Persona` 并触发 `PawnInspectSync` 广播。
- **`SmartGen` 远程代生成**：客机拦截 `PersonaService.GeneratePersona(Pawn)`，返回 `TaskCompletionSource<PersonalityData>.Task` 并向主机发送 `rimtalk.persona_smartgen_req(PawnThingId)`；主机调用本机 LLM 生成 `(Persona, Chattiness)` 后单播回该 `peerId` 完成回填，使未配 API Key 的客机也能一键 AI 生成角色人设。

## 四、精简开发任务单（`RT-01` 至 `RT-03`，总计约 240 行）与测试验收标准

| 任务编号 | 独占锁定文件写窗 | 核心交付内容 | 代码量预估 | 测试专员 `rimui/*` 验收重点 |
| :--- | :--- | :--- | :--- | :--- |
| **RT-01** | `Source/Commands/UniversalIntentPatches.cs`、`ModCompatRelayBridge.cs` | 补齐 `RegisterLocalOnlyFloatMenuPredicate`（6 行）并在 `ModCompatRelayBridge.ApplyAll` 接入 `RimTalkCompatBridge.ApplyAll(harmony)` | ~20 行 | 客机点击底部对话 Gizmo 或右键小人“与其对话”，断言 `CustomDialogueWindow` 仅在客机弹出、主机 `WindowStack` 无新增 |
| **RT-02** | `Source/Commands/RimTalkCompatBridge.cs`（新建独占） | 实装 `RT-GUARD-01..02`、`rimtalk.utterance`（气泡/`PlayLog`/`Overlay`/`RimTalkWorldComponent`）与 `rimtalk.custom_dialogue`（通吃原版、`RimTalk Dialogue Patch` 多行框、预设、远距走近对话与附图） | ~160 行 | 清空客机 API Key，验证：（1）小人自动闲聊双端同屏弹气泡（`Native` 与 `Interaction Bubbles` 均通过）且 `Overlay` 一致；（2）客机多行输入中文台词与宣告，双端实时可见玩家行与 AI 回复 |
| **RT-03** | `Source/Commands/RimTalkCompatBridge.cs`、`Tests/`（离线编解码单测） | 实装 `rimtalk.persona` 保存/记忆清理同步、无 Key 客机 `SmartGen` 远程代生成，以及离线载荷编解码单测 | ~60 行（主代码）+ 单测 | 无 Key 客机在 `PersonaEditorWindow` 点击 `SmartGen` 成功回填人设，点击 `Save` 后 250ms 不闪回且主机侧人设一致 |
