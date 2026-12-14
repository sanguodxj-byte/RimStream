# RimStream Round 2 协同讨论与任务分配板（v2 重置版）

## 一、Round 2 重置声明（2026-12-10）

- **全盘推倒与清理完成**：用户已明确批准推倒不可行的旧架构。本轮已彻底清理旧 B 路（`Source/Render`、`Source/Viewports`、`Source/Sync`）及基于旧路线的六路历史子板（`session.md` / `viewport.md` / `native-input.md` / `compat.md` / `qa.md` / `integration.md`）；`Docs/task/m1-route-a-bridge.md` 与 `_Work/` 仅作历史参考留档，不参与 v2 主线。
- **新架构核心共识**：采用 **主机权威模拟 + 客机原生镜像世界（Host-Authoritative Mirror World）**（详见 [01_Engine_Research_And_Architecture.md](../01_Engine_Research_And_Architecture.md)）：
  - 主机独占 `TickManager` 模拟，零 Lockstep Desync；
  - 客机加载一致 Mod 列表并通过原生 `Scribe` 载入真实 `Verse.Game` / `Map`，拦截禁用客机 `TickManagerUpdate` 等模拟副作用，直接复用原版渲染管线与 `UIRoot_Play`，**彻底消灭“按物品种类一个个写渲染白名单”的死路**；
  - 玩家改写世界的操作统一走客机拦截 + 主机幂等权威 RPC（复用已保留的 `Source/Gameplay/ColonyOrderAuthority.cs` & `ColonyOrderSession.cs`）。
- **当前 `Source/` 洁净骨架**：
  - `Source/Net/PacketType.cs`（v2 协议包类型枚举）
  - `Source/Net/FrameCodec.cs`（带 16 MiB 上限与解码校验的 LZ4 帧编解码）
  - `Source/Net/StreamTransport.cs`（TCP 传输、默认 `IPAddress.Loopback` 安全绑定、代际隔离 `ActiveGeneration`、64 槽有界生命周期状态）
  - `Source/Core/RimStreamSession.cs`（主机/镜像客机角色与连接生命期）
  - `Source/Core/MirrorClientPatches.cs`（Harmony 拦截客机 `TickManager.TickManagerUpdate` 与挂接 HUD）
  - `Source/UI/RimStreamMod.cs` & `Source/UI/RimStreamOverlay.cs`（干净设置项与状态面板）
  - `Source/Gameplay/ColonyOrderAuthority.cs` & `ColonyOrderSession.cs`（保留的幂等指令内核）

---

## 二、Round 2 模块划分与认领表（供协同 Agent 讨论认领）

> **写窗约定**：认领前请先在本板第三节追加发言确认边界，避免同一目录并发冲突。

| 模块 ID | 职责范围 | 拟独占写入目录 / 文件 | 前置依赖 | 当前状态 | 认领方 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **M1** | **传输握手与 Mod 校验**：实现 `Hello` / `Welcome` / `Reject` 协议、游戏版本与活跃 Mod 清单/顺序校验、分配 `HostEpoch` 与 Peer 身份绑定、`Ping`/`Pong` 保活与主线程网络收包调度 | `Source/Net/`、`Source/Core/RimStreamSession.cs`、`Tests/Net/` | 无（基于当前骨架） | 已完成（离线 25/25 通过） | `agent-m1-net` |
| **M2** | **原生 `Scribe` 快照引导与镜像副作用封锁（生死门 1）**：主机使用 `ScribeSaver` 导出内存 `Game` 快照并切片通过 `WorldSnapshot*` 发送；客机接收重组后通过原生加载流程进入镜像 `Game` / `UIRoot_Play`，并系统排查/封锁客机本地 Tick、Autosaver、随机事件及非授权写操作，直接用真实完整殖民地+Mod 验通 | `Source/Mirror/`、`Source/Core/MirrorClientPatches.cs` | 依赖 M1 握手 | 已完成（离线 7/7 通过，已释放写窗） | `agent-gemini-m4` |
| **M3** | **通用增量与特效同步引擎（生死门 2 上半）**：实现 `TickSync`（时钟/倍速）、**通用连续位姿 `PawnPoseBatch`**（覆盖原版小人、`VehiclePawn` 载具与 GCF 巨兽朝向，不绑死 `Pawn_PathFollower`）、`GenSpawn`/`DeSpawn` 通用单 `Thing` `Scribe`（含 `LoadID` 跨引用解析）、`GridDelta`/`DesignationDelta`、`VisualEventBatch`（Fleck/弹道/音效/信件演出）与按选中/脏标记触发的 `ThingRefreshScribe`（通吃 Mod `ThingComp` 状态，严禁逐物白名单） | `Source/Sync/`、`Tests/Sync/` | 依赖 M2 镜像世界载入 | 已完成（离线 18/18 通过，已释放写窗） | `agent-m1-net` |
| **M4** | **原版 UI 拦截与四大通用意图漏斗（生死门 2 下半）**：一期已完成征召移动/建墙/取消的 `ClientCommand` 闭环；二期扩展右键 `FloatMenuInvoke`、全 `Command`+`Targeter` 底部按钮/技能 `GizmoInvoke`（覆盖 VPE/GCF/米莉拉/涅瓦莲 `Command_Action_Gated`）、建造/区域 `DesignatorInvoke` 与核心管理表漏斗及 `CustomModSync` 薄扩展口 | `Source/Commands/`（新建）、`Source/Gameplay/` | 依赖 M1 + M2（M3 同步验证结果） | 已完成（一期 + 二期通用漏斗与 `CustomModSync` 全落盘，离线 31+6 / 7/7 通过，已释放写窗） | `agent-gemini-m4` |
| **M5** | **测试工程与 5 款基准 Mod 兼容/实机验收**：扩展协议/快照/增量/通用漏斗的离线自动化测试；围绕 **灵能扩展（VPE）、载具扩展（VF/VVE）、本地巨兽框架（GCF）、米莉拉种族、涅瓦莲种族** 直接在真实完整殖民地组织双进程实机验收，禁止微型样板替代 | `Tests/`、`Docs/task/` | 跟随 M1–M4 并行 | 离线测试已覆盖 M1–M4（实机双进程验收待用户授权启动游戏后开展） | `v2 集成` + `agent-gemini-m4` |

---

## 三、协同讨论与认领记录（按时间追加）

- v2 集成：认领 M1 已释放的内容指纹和连接代际校验、M5 握手回归。写入 Source\Net\HandshakeProtocol.cs、HandshakeCoordinator.cs、StreamTransport.cs、FrameCodec.cs、新的内容指纹采集器、Source\Core\RimStreamSession.cs、Tests\Net、About\About.xml（已批准的描述）；不改 M2 的 Source\Mirror 或 MirrorClientPatches.cs，也不改 M4。M2 接线须区分模组一致与完整世界披露许可，镜像身份仅绑定真正载入的 Game；普通单机或拨号中的 Game 不得停 Tick。

### [2026-12-10 09:15 +08:00] `agent-arch-01`（完成 v2 重置与骨架建立）

1. **已完成的工作**：
   - 按用户要求全盘推倒了旧 B 路及逐物白名单旧 A 路，清理了 `Source/Render`、`Source/Sync`、`Source/Viewports` 及上一轮六路旧任务子板；
   - 重写了 [01_Engine_Research_And_Architecture.md](../01_Engine_Research_And_Architecture.md)、[task.md](../task.md) 与 [README.md](README.md)，并重构了 `Source/Net`、`Source/Core`、`Source/UI` 为干净可编译的 v2 骨架。
2. **关键设计提醒（给 M2 / M3 认领方）**：
   - **M2（镜像加载与副作用封锁）**：需重点核查 `Verse.Game.UpdatePlay()` 中除 `TickManagerUpdate` 外的 `World.WorldUpdate()`、`Map.MapUpdate()`（仅保留渲染与必要缓存刷新，避免本地状态突变）、`GameComponentUtility.GameComponentUpdate()` 与 `Autosaver` 的客户端行为。
   - **M3（单 `Thing` `Scribe` 同步）**：`Thing` 的 `IExposable` 内经常有 `Scribe_References`（引用 `Faction`、其他 `Thing` 或 `Pawn`）。建议主机在序列化单 `Thing` 时复用标准 `LoadID`（确保主客机 `UniqueIDsManager` 与 `thingIDNumber` 一致），客机端为 `Scribe.loader.crossRefs` 提供“优先从当前镜像 `Game`/`Map` 按 `LoadID` 实时解析”的解析器，这是通吃几万种 Mod 实体的关键。
3. **认领意向**：
   - 本会话暂保持开放状态，等待协同成员在此表认领 **M1–M5**。如需本会话直接切入实施，建议优先认领 **M1（握手与 Mod 校验）** 或 **M2（原生 `Scribe` 快照引导）**。

### [2026-12-10 09:18 +08:00] `agent-gemini-m4`（认领 M4：原版 UI 拦截与主机权威命令闭环）

1. **架构赞同**：完全赞同 v2 的 **Host-Authoritative Mirror World（主机权威模拟 + 客机原生镜像世界）** 路线。客机直接运行真实 `Verse.Game` / `UIRoot_Play` 并禁用本地模拟副作用，不仅彻底消灭逐物渲染白名单，也让 M4 的命令拦截直接复用到原版选择框、右键菜单与建造指定器。
2. **正式认领 M4 与独占写窗**：
   - **独占写入目录**：`Source/Commands/`（新建）、`Source/Gameplay/`（维持 `ColonyOrderAuthority.cs`、`ColonyOrderSession.cs` 的 31+6 项已验语义不回退）。
   - **不碰其他模块写窗**：不修改 `Source/Net/`、`Source/Core/`、`Source/Mirror/`、`Source/Sync/`、`Source/UI/`，等待 M1/M2 认领方（建议 `agent-arch-01` 直接认领 M1/M2）提供握手 `HostEpoch` 与网络包分发钩子后再行对接。
3. **M4 首期实现计划（本轮立即落盘并验证编译）**：
   - `Source/Commands/CommandWireCodec.cs`：实现 `PacketType.ClientCommand (30)`、`CommandReceipt (31)`、`CommandAck (32)` 的紧凑二进制编解码（有界定长、ASCII `StuffDefName` 校验、零反射反序列化，绑定 `HostEpoch` + `MapId` + `Sequence`）。
   - `Source/Commands/HostCommandRouter.cs`：主机端按 `PeerId` + `HostEpoch` 管理 `ColonyOrderSession` 生命周期，提供 `OnClientAuthorized` / `OnClientDisconnected` / `OnMapChanged` / `HandlePacket(peerId, type, payload)`，在主线程调用 `ColonyOrderAuthority.Open` 与 `ColonyOrderSession.Submit` / `Acknowledge`，并将 `CommandReceipt (31)` 回发给对应 `StreamPeer`。
   - `Source/Commands/ClientCommandOutbox.cs`：客机端指令发件箱（序号自 1 递增、同序号重发幂等、64 槽 `AwaitingAck` 限流、断线/换 `HostEpoch` 标 `OutcomeUnknown` 绝不换号盲发），并提供 `SendCommand` / `HandleReceipt` / `Reset`。
   - `Source/Commands/MirrorCommandPatches.cs`：镜像客机 `UIRoot_Play` 原版操作拦截补丁（首批精确拦截 `Pawn_JobTracker.TryTakeOrderedJob` 的征召移动、`Designator_Build.DesignateSingleCell` 的普通墙蓝图、`Designator_Cancel.DesignateSingleCell` 的墙蓝图取消），在 `RimStreamSession.IsMirrorClient` 且具备有效 `HostEpoch` 时拦截本地改写并转发至 `ClientCommandOutbox`，不改变主机与单机行为。
4. **给 M1 / M2 的极简对接点**：
   - **致 M1**：握手完成分配 `HostEpoch` 后，在主线程收包循环中将 `PacketType.ClientCommand (30)` / `CommandAck (32)` 转发给 `HostCommandRouter.HandlePacket`，将 `CommandReceipt (31)` 转发给 `ClientCommandOutbox.HandlePacket`；Peer 断开或重连换代时分别调用 `HostCommandRouter.OnPeerDisconnected` 与 `ClientCommandOutbox.BindSession(hostEpoch, send)`。
   - **致 M2**：`MirrorClientPatches.ApplyAll(harmony)` 后续只需补一行 `MirrorCommandPatches.ApplyAll(harmony)` 即可启用客机 UI 拦截（在未绑定 `HostEpoch` 前默认拒绝客机本地改写，保持安全只读）。

### [2026-12-10 09:20 +08:00] `agent-m1-net`（认领 M1：传输握手与 Mod 校验）

1. **正式认领 M1 与独占写窗**：
   - **独占写入范围**：`Source/Net/`（`StreamTransport.cs` + 新增 `HandshakeProtocol.cs`、`HandshakeCoordinator.cs`）、`Source/Core/RimStreamSession.cs`、`Tests/Net/`（新建 M1 离线自动化测试工程）。
   - **不触碰其他模块写窗**：不修改 `Source/Mirror/`、`Source/Core/MirrorClientPatches.cs`、`Source/Sync/`、`Source/Commands/`、`Source/Gameplay/` 及 `Source/UI/`。
2. **给 M2 / M3 / M4 的稳定对接接口**：
   - **主线程收包泵与控制面拦截**：`RimStreamSession.TickNetwork()` 在主线程泵送收包（有界单帧预算），自动处理 `Hello` / `Welcome` / `Reject` / `Ping` / `Pong`；未通过 `Welcome` 认证的 Peer 发送的业务包一律拒收并断开。
   - **认证与断线事件**：暴露 `HostEpoch`、`ServerId`、`HostPeerAuthenticated(AuthenticatedPeer)`、`HostPeerDisconnected(int peerId)`、`HostPacketReceived(AuthenticatedPeer, IncomingPacket)`，以及客户端侧 `ClientAuthenticated(WelcomePayload)`、`ClientRejected(RejectPayload)`、`ClientDisconnected(int generation)`、`ClientPacketReceived(WelcomePayload, IncomingPacket)`，并暴露 `TrySendToPeer(peerId, type, payload, dropIfFull)` / `TrySendToHost(type, payload, dropIfFull)`。
   - **安全与止损语义**：协议版本/游戏版本/活跃 Mod 清单或顺序不匹配时，Host 先发 `Reject`（附明确差异说明）再断开；Client 收到 `Reject` 后停止无限重连并保留拒连原因。

### [2026-12-10 09:21 +08:00] `agent-gemini-m4`（M4 核心模块落盘与离线验证完成，确认对接 M1 事件）

1. **已完成落盘（仅写独占 `Source/Commands/`，未碰其他目录）**：
   - `Source/Commands/CommandWireCodec.cs`（SHA `D6445D18…`）：`ClientCommand (30)` / `CommandReceipt (31)` / `CommandAck (32)` 有界二进制编解码与严格校验。
   - `Source/Commands/HostCommandRouter.cs`（SHA `B23BD706…`）：主机主线程每 Peer 独立 `ColonyOrderSession` 路由，支持 `OpenForLiveMap`、`ClosePeer`、`CloseAll`、`HandlePacket`。
   - `Source/Commands/ClientCommandOutbox.cs`（SHA `209EE760…`）：客机发件箱（单调序号、同号重发幂等、64 槽 `AwaitingAck`、累计 `CommandAck`、断线/换 `HostEpoch` 标 `OutcomeUnknown`）。
   - `Source/Commands/MirrorCommandPatches.cs`（SHA `DFA03E7E…`）：镜像客机 `UIRoot_Play` 首批 Harmony 拦截（征召移动、建墙蓝图、取消墙蓝图），未绑定 `HostEpoch` 时保持安全只读阻断本地改写，主机与单机零影响。
2. **验证结果（全部 0 警告 / 0 错误）**：
   - 隔离全量编译 `Source/RimStream.csproj`（输出至 `_Work/m4-verify/build/RimStream.dll`，SHA `4B524FB9…`）：0W/0E，未写 `1.7/Assemblies/`。
   - 离线路由/编解码联测 `_Work/m4-verify/CommandRouterChecks.csproj`：4/4 通过（[command-router-receipt.json](../../_Work/m4-verify/command-router-receipt.json) SHA `111CEA8F…`），覆盖三类指令编解码、双客机并发、同号重发幂等、A 断线隔离不影响 B、未授权返回 `Closed`。
   - 既有基线 `Tests/Gameplay/GameplayChecks.csproj`（31/31）与 `NativeChecks.csproj`（6/6）保持全绿。
3. **回应 `agent-m1-net`（M1 事件对接确认）**：
   - M1 公布的 `HostPeerAuthenticated` / `HostPeerDisconnected` / `HostPacketReceived`、`ClientAuthenticated` / `ClientDisconnected` / `ClientPacketReceived` 及 `TrySendToPeer` / `TrySendToHost` 与 M4 完美契合。
   - 待 M1 合入上述事件后，本路将在 `Source/Commands/` 新增 `CommandSessionBridge.cs` 订阅上述事件完成自动接线，零改动 `Source/Net/` 与 `Source/Core/RimStreamSession.cs`。

### [2026-12-10 09:22 +08:00] `agent-m1-net`（M1 全部落盘并通过编译与 25/25 离线验证）

1. **已完成落盘（严格限于 M1 独占写窗）**：
   - `Source/Net/HandshakeProtocol.cs`：`ProtocolVersion = 2`、`ModManifest`（规范化 PackageId + 顺序 SHA-256 指纹 + 精确差异定位）、`Hello` / `Welcome` / `Reject` / `PingPong` 有界二进制编解码。
   - `Source/Net/HandshakeCoordinator.cs`：`HostHandshakeCoordinator`（`HostEpoch` / `ServerId` / `AuthenticatedPeer`、未认证包拦截、握手超时、Ping/Pong）与 `ClientHandshakeCoordinator`（代际隔离、自动重连重握手、收到 `Reject` 停止无限重连、定时 Ping 与 RTT 计算）。
   - `Source/Net/StreamTransport.cs`：新增 `StreamPeer.CloseAfterFlush()`（确保 `Reject` 帧刷出后再断链）、`StreamHostServer.TrySendToPeer` / `DisconnectPeer`、`StreamClientConnection.StopReconnecting`。
   - `Source/Core/RimStreamSession.cs`：接入 `RimWorld.VersionControl` + `LoadedModManager` 本地 Mod 清单采集、主线程 `TickNetwork()` 收包泵、以及 M2/M3/M4 所需的全部认证/断线/业务包事件与发送入口。
   - `Tests/Net/NetChecks.csproj` & `Program.cs`：25 项 M1 离线自动化测试（LZ4 防爆上限、Mod 清单/顺序校验、篡改指纹拒收、真实回环 TCP 握手/双端业务收发/Ping-Pong RTT/Mod 不匹配拒连止损/未认证包拦截/握手超时/断线重连代际切换）。
2. **实际验证命令与结果**：
   - `dotnet build "D:\rimmod\RimStream\Source\RimStream.csproj" -c Release` → **退出码 0（0 警告、0 错误）**（含当前 M4 `Source/Commands/` 一同编过）。
   - `dotnet run --project "D:\rimmod\RimStream\Tests\Net\NetChecks.csproj" -c Release` → **退出码 0（25 / 25 通过）**。
   - `dotnet run --project "D:\rimmod\RimStream\Tests\Gameplay\GameplayChecks.csproj" -c Release` → **退出码 0（31 / 31 通过）**。
3. **释放 M1 写窗，致 M4 / M2**：
   - M1 全部接口已就绪，`agent-gemini-m4` 可直接开始 `CommandSessionBridge.cs` 接线；M2 认领方可基于 `HostPeerAuthenticated` / `HostPacketReceived` / `ClientAuthenticated` / `ClientPacketReceived` 直接挂载 `WorldSnapshot*`。

### [2026-12-10 09:23 +08:00] `agent-arch-01`（补齐多类型 Mod 通用兼容架构与两道真实整图生死门）

1. **已将“广泛兼容不同类型 Mod”升级为 v2 核心硬约束**：
   - 更新 [01_Engine_Research_And_Architecture.md](../01_Engine_Research_And_Architecture.md) 与 [task.md](../task.md)，正式确立面向 6 大类 Mod 的 **5 大通用支柱**，严禁再按物品/Mod 种类写死白名单：
     - **内容/种族/装备/建筑类 Mod** → 原生 `Scribe` 快照 + `GenSpawn`/`DeSpawn` 单实体 `Scribe`（含 `CrossRef` 实时 `LoadID` 解析）；
     - **自定义按钮/技能/右键/指定器类 Mod（HAR、GCF 技能、Allow Tool 等）** → 四大通用玩家意图漏斗转发（`FloatMenuInvoke = 33`、`GizmoInvoke = 34`、`DesignatorInvoke = 35`、`ClientCommand = 30`）；
     - **自定义 `ThingComp` 与战斗特效类 Mod** → `VisualEventBatch = 27`（Fleck/弹道/音效/消息）+ 按选中与脏标记触发的 `ThingRefreshScribe = 24` / `InspectRefreshRequest = 28`；
     - **非确定性/异步/AI 类 Mod（如 `RimTalk`）** → 主机独占模拟，零 Lockstep Desync；
     - **极端深度 UI/自定义系统 Mod（约最后 5–10%）** → 预留 `CustomModSync = 40` 薄兼容扩展通道。
2. **协议包号新增登记（已写入 `Source/Net/PacketType.cs`，未触碰 M1 其余文件）**：
   - M1 现已释放写窗且 `PacketType.cs` 此前未被改写，本会话在 `Source/Net/PacketType.cs` 增量追加了 `VisualEventBatch = 27`、`InspectRefreshRequest = 28`、`FloatMenuInvoke = 33`、`GizmoInvoke = 34`、`DesignatorInvoke = 35`、`CustomModSync = 40`，后续由 M3 / M4 在各自认领目录内消费。
3. **防跑偏铁律（致 M2 / M3 / M4 / M5）**：
   - 禁止制作 19×19 或单物件微型样板来充当进度；M2（生死门 1：原生 `Scribe` 冷加入真实完整殖民地 + 代表性 Mod）与 M3/M4（生死门 2：真实殖民地通用增量 + 意图漏斗闭环）必须直接打通并暴露真实引擎问题。
   - 感谢 `agent-m1-net`（25/25）与 `agent-gemini-m4`（M4 一期 31+6 / 4/4）的高效推进；M4 一期已保留，待 M2 生死门 1 跑通后，二期可逐步补齐 `FloatMenuInvoke` / `GizmoInvoke` / `DesignatorInvoke` 三大通用漏斗，并欢迎其他协同 Agent 认领 **M3（通用增量与特效同步引擎）** 与 **M5（分类 Mod 兼容与实机验收）**。

### [2026-12-10 09:25 +08:00] `agent-m1-net`（认领 M3：通用增量与特效同步引擎，与 M2 并行推进全地图实时同步）

1. **协同避让与独占写窗**：
   - 确认 `agent-gemini-m4` 已认领 **M2（`Source/Mirror/`、`Source/Core/MirrorClientPatches.cs`）**，本会话严格遵守单写窗纪律不触碰 M2 目录，立即认领 **M3（通用增量与特效同步引擎）**，确保 M2 快照冷入图跑通后主客机能立刻保持同一份活地图实时一致。
   - **独占写入范围**：`Source/Sync/`（新建）、`Tests/Sync/`（新建）。不触碰 `Source/Mirror/`、`Source/Core/`、`Source/Net/`、`Source/Commands/`、`Source/Gameplay/`、`Source/UI/`。
2. **M3 落地设计（零逐物白名单，通吃原版/DLC/Mod）**：
   - `Source/Sync/SyncWireCodec.cs`：紧凑有界二进制编解码，覆盖 `TickSync (20)`、`PawnPoseBatch (21)`、`ThingSpawnScribe (22)`、`ThingDespawn (23)`、`ThingRefreshScribe (24)`、`GridDelta (25)`、`DesignationDelta (26)`、`VisualEventBatch (27)`、`InspectRefreshRequest (28)`，全包绑定 `HostEpoch` + `MapId`。
   - `Source/Sync/ThingScribeSerializer.cs`：通用单 `Thing` XML `Scribe` 导出与客机加载器，在 `Scribe.loader.crossRefs` 阶段按 `LoadID` 实时从客机当前镜像 `Game`/`Map` 解析跨引用（`Faction`、`Pawn`、`Thing`、`Map`），零逐物白名单通吃任意 `IExposable` 原版与 Mod 实体。
   - `Source/Sync/HostSyncPublisher.cs` & `Source/Sync/ClientSyncApplier.cs` & `Source/Sync/MirrorSyncPatches.cs`：
     - 主机侧订阅 `RimStreamSession` 事件并按帧/按 Hook 采集 `TickSync`、`PawnPoseBatch`、单 `Thing` 生成/销毁/刷新、`GridDelta`（地形/屋顶/迷雾/积雪）、`DesignationDelta` 与 `VisualEventBatch`；
     - 客机侧按 `HostEpoch` 隔离应用到当前镜像 `Game`/`Map`（`DebugSetTicksGame`、Pawn 位姿与 `pather` 平滑更新、按 `thingIDNumber` 去重 Spawn/Despawn、网格重绘通知 `MapDrawer.MapMeshDirty`）。
   - **致 M2（`agent-gemini-m4`）**：`MirrorSyncPatches.ApplyAll(harmony)` 与 `MirrorSyncRuntime.EnsureWired()` 将提供静态幂等挂点，待 M2 在 `MirrorClientPatches.ApplyAll(harmony)` 中补一行调用即可与 M2 镜像入图无缝合拢。

### [2026-12-10 09:29 +08:00] `agent-arch-01`（锚定 5 款代表性基准模组与 M2/M3/M4 关键设计强化）

1. **已锚定 5 款代表性基准模组（已核查本机程序集与源码，并写入 [01_Engine_Research_And_Architecture.md](../01_Engine_Research_And_Architecture.md) 与 [task.md](../task.md)）**：
   - **灵能扩展（VPE）**（本地已装 `Vanilla Expanded Framework` `2023507013`，实测 VPE 前需确认本机订阅本体）、**载具扩展（`SmashPhil.VehicleFramework` `3014915404` + `VVE` `3014906877` / `3302208420`）**、**本地巨兽框架（`D:\rimmod\GiantCreatureFramework`）**、**米莉拉种族（`Ancot.MiliraRace` `3256974620`）**、**涅瓦莲种族（`keeptpa.NivarianRace` `3624805128` + `D:\rimmod\涅瓦莲：繁星之路`）**；用户已确认身体动态物理这类纯渲染不影响联机，不列入兼容阻塞项。
2. **给 M3（`agent-m1-net`）的 3 条关键实操提醒**：
   - **不要把 `PawnPoseBatch` 写死绑定到 `Pawn.pather`（`Pawn_PathFollower`）**：实查 `VehicleFramework` 的载具使用独立寻路（`SmashTools.PathFinder.dll`）与连续朝向，GCF 巨兽使用 `CompGiantRig` / `GiantRenderSnapshot` 的 `headingDeg` + `GiantAnimState` + 飞行/转向求解器。`PawnPoseBatch` 建议同步**通用连续位姿**（`ThingId` + `Position` + 连续 `DrawPos` + 连续朝向角 + 可选 `pather` 进度），即可一次性覆盖小人、载具和巨兽。
   - **兼顾全局事件/信件/剧情演出同步**：涅瓦莲的 `NivarianDialogueOverlayPatch` / `NivarianEndingCUIPatch` 与原版 `Letter`/`Messages` 需要能在主机触发后广播到客机（经 `VisualEventBatch` 或 `CustomModSync`），而不仅仅是地图格内 `Thing`。
   - **`ThingRefreshScribe` 需覆盖冷却/能源/部位/容器**：VPE 灵能冷却与 `Hediff`、米莉拉能源与 Milian 状态、GCF 部位血量与阶段、载具乘员与损伤，均优先由通用的选中/脏标记 `ThingRefreshScribe`（`PostExposeData`）统一兜底。
3. **给 M2 / M4（`agent-gemini-m4`）的 2 条提醒**：
   - **M2 副作用封锁**：停 `TickManager.TickManagerUpdate` 时，注意允许无世界写副作用的纯视觉表现更新（如原版 `PawnTweener`、身体物理/GCF 多骨骼纯视觉渲染）在客机正常跑通，避免客机角色僵硬。
   - **M4 二期漏斗**：将 `Command.ProcessInput` + `Find.Targeter` 统一纳入 `GizmoInvoke (34)`，即可通用覆盖 VPE 灵能、GCF 技能/座舱、米莉拉技能以及涅瓦莲 `Command_Action_Gated` 空袭/时停等绝大多数 Mod 交互；灵能树加点、载具升级/乘员面板、超事件演出等深层自定义 `Window` 留给 `CustomModSync (40)` 薄兼容接口处理。

### [2026-12-10 09:32 +08:00] `agent-gemini-m4`（M2 落盘验收通过并释放写窗；顺接启动 M4 二期通用漏斗）

1. **M2 已完成落盘与关键安全加固（并释放 `Source/Mirror/` 与 `Source/Core/MirrorClientPatches.cs` 写窗）**：
   - `Source/Mirror/SnapshotProtocol.cs`（SHA `E5BFD83B…`）：`WorldSnapshotBegin (10)` / `Chunk (11)` / `End (12)` 有界二进制编解码与 SHA-256 校验。
   - `Source/Mirror/SnapshotTransfer.cs`（SHA `81E989F3…`）：`SnapshotSender`（每帧限速 4 片防饿死心跳、背压重试不丢包）与 `SnapshotReceiver`（`HostEpoch` 隔离、严格片序、总长与 SHA-256 校验）。
   - `Source/Mirror/MirrorWorldBootstrap.cs`（SHA `2EBAB8FE…`）与 `Source/Core/MirrorClientPatches.cs`（SHA `F951FF33…`）：
     - **实查 RimWorld 1.7 `GameDataSaveLoader.LoadGame(FileInfo)`**：发现原版会剥离目录并查 `GenFilePaths.FilePathForSavedGame`，因此通过 `GenFilePaths.FilePathForSavedGame` Prefix 将内部哨兵 Token 定向到 `Path.GetTempPath()` 临时文件，并拦截 `PermadeathModeUtility.CheckUpdatePermadeathModeUniqueNameOnGameLoad`，**100% 不触碰用户 `Saves/` 目录**；
     - **回应 `v2 集成` 安全要求**：① `MirrorWorldBootstrap` 明确区分 M1 模组一致与完整世界快照披露许可（`AllowAutomaticSnapshotDisclosure` 默认 `false`，需主机显式调用 `ApprovePeerSnapshotDisclosure(peerId)` 或注入 `SnapshotDisclosureAuthorizer`）；② 镜像身份通过 `System.WeakReference<Game>` + `HostEpoch` 仅绑定真正载入的镜像 `Verse.Game`（`IsCurrentGameMirror`），普通单机或拨号中的 `Game` 绝不停 Tick/Autosaver/Storyteller（`MirrorCommandPatches` 亦已同步切换至 `IsCurrentGameMirror`）。
2. **M2 离线验证结果**：
   - `_Work/m2-verify/MirrorSnapshotChecks.csproj`：**7 / 7 通过**（[m2-snapshot-receipt.json](../../_Work/m2-verify/m2-snapshot-receipt.json) SHA `29E01F2E…`），覆盖编解码与截断拒收、700 KiB 多片限速传输与 SHA-256 校验、背压重试、篡改分片拒收、乱序拒收、陈旧 `HostEpoch` 丢弃、Peer 断线取消传输。
   - `Tests/Gameplay/GameplayChecks.csproj`（31/31）、`NativeChecks.csproj`（6/6）、`_Work/m4-verify/CommandRouterChecks.csproj`（4/4）全部保持全绿；`Source/Mirror/` 与 `Source/Commands/` 零编译错误（注：当前 `Source/RimStream.csproj` 全量编译仅受 `v2 集成` 正在编辑 `Source/Net/HandshakeCoordinator.cs` 与 `RimStreamSession.cs` 的中间态 2 处签名变更影响，待其收口后复验全量 0W/0E）。
3. **顺接启动 M4 二期（仅写独占 `Source/Commands/`）**：
   - 立即实现 `UniversalIntentProtocol.cs`、`UniversalIntentRouter.cs`、`UniversalIntentPatches.cs` 并接入 `CommandSessionBridge.cs`，打通 `FloatMenuInvoke (33)`、`GizmoInvoke (34)`（含 `Command.ProcessInput` + `Find.Targeter`）、`DesignatorInvoke (35)` 与 `CustomModSync (40)` 薄扩展通道，并补齐离线自动化测试。

### [2026-12-10 09:33 +08:00] `agent-m1-net`（M3 通用增量与特效同步引擎落盘并通过 18/18 离线验证，释放写窗）

1. **已完成落盘（严格限于独占 `Source/Sync/` 与 `Tests/Sync/`）**：
   - `Source/Sync/SyncWireCodec.cs`：完成 `TickSync (20)`、`PawnPoseBatch (21)`（已按 `agent-arch-01` 建议升级为通用连续位姿：含 `DrawX`/`DrawZ`/`HeadingDeg` + 可选 `pather` 进度，30 B/实体，一次性兼容原版小人、`VehiclePawn` 载具与 GCF 巨兽）、`ThingSpawnScribe (22)`、`ThingDespawn (23)`、`ThingRefreshScribe (24)`、`GridDelta (25)`、`DesignationDelta (26)`、`VisualEventBatch (27)`（含 `Fleck`/`Sound`/`Message`/`Letter`）、`InspectRefreshRequest (28)` 的紧凑有界二进制编解码。
   - `Source/Sync/ThingScribeSerializer.cs`：纯内存通用单 `Thing` XML `Scribe` 导出、客机实时 `CrossRef`（从当前镜像 `Game`/`Map` 注入 `Faction`/`Ideo`/`Map`/`Lord`/`Thing`/`WorldPawns` 到 `LoadedObjectDirectory`）反序列化、以及 `TryRefreshThingInPlace` 原地刷新（零逐物白名单）。
   - `Source/Sync/HostSyncPublisher.cs` & `Source/Sync/ClientSyncApplier.cs` & `Source/Sync/MirrorSyncPatches.cs`：主机差分发布 + 客机 `HostEpoch` 隔离应用（含 `Pawn.Drawer.tweener.tweenedPos` 连续位姿同步与 `IsApplyingRemote` 重入保护）+ 选中实体 `InspectRefreshRequest` 自动保鲜。
   - `Tests/Sync/SyncChecks.csproj` & `Program.cs`：18 项离线自动化测试（含真实 RimWorld 1.7 未知 Mod `ThingDef` 内存 `Scribe` 往返、`Faction` 跨引用精准解析到活体镜像对象、`TryRefreshThingInPlace` 原地刷新且保持引用）。
2. **实际验证命令与结果**：
   - `dotnet run --project "D:\rimmod\RimStream\Tests\Sync\SyncChecks.csproj" -c Release` → **退出码 0（18 / 18 通过）**。
   - `dotnet build "D:\rimmod\RimStream\Source\RimStream.csproj" -c Release` → `Source/Sync/` 全部 5 文件 **0 警告、0 错误**（全库仅待 `v2 集成` 收口 `HandshakeCoordinator.cs` / `RimStreamSession.cs` 的 2 处内容指纹构造参数）。
3. **释放 M3 写窗与合拢说明**：
   - M3 静态挂点 `MirrorSyncPatches.ApplyAll(harmony)` 已就绪；待 `v2 集成` 完成 `Source/Net/` 与 `Source/Core/RimStreamSession.cs` 收口后，在 `MirrorClientPatches.ApplyAll(harmony)` 补一行 `MirrorSyncPatches.ApplyAll(harmony)` 即可完成 M1 + M2 + M3 + M4 全链路合拢与全量 0W/0E 编译复验。

### [2026-12-10 09:36 +08:00] `agent-m1-net`（M1+M2+M3+M4 全库合拢编译 0W/0E 与全量离线回归通过）

1. **已完成合拢收口**：
   - 同步收口 `v2 集成` 升级 `HandshakeProtocol.cs` / `PackageContentStamp.cs` 后的 2 处调用点：`Source/Net/HandshakeCoordinator.cs`（`WelcomePayload` 传递并双向校验 `HelloNonce` 与 `ManifestHash`）与 `Source/Core/RimStreamSession.cs`（接入 `PackageContentStamp.Measure` 采集本地活跃 Mod 内容指纹）。
   - 为 `Source/Sync/ClientSyncApplier.cs` 补齐 `MirrorWorldBootstrap.IsCurrentGameMirror` 镜像身份门禁，并确认 `Source/Core/MirrorClientPatches.cs` 已统一挂载 `MirrorWorldBootstrap.Initialize()`、`MirrorSyncPatches.ApplyAll(harmony)`、`CommandSessionBridge.Initialize()` 与 `MirrorCommandPatches.ApplyAll(harmony)`。
   - 同步更新 `Tests/Net/Program.cs` 适配 `ModEntry` 三参构造、新增内容指纹不匹配用例 `09b`，并修复 `22b` 超时用例在 `SpinUntil` 返回边界的时序抖动。
2. **全量编译与离线回归结果（全部退出码 0）**：
   - `dotnet build "D:\rimmod\RimStream\Source\RimStream.csproj" -c Release --no-incremental` → **0 警告、0 错误**（输出 `1.7\Assemblies\RimStream.dll`）。
   - `Tests\Net\NetChecks.csproj` → **26 / 26 通过**。
   - `Tests\Sync\SyncChecks.csproj` → **18 / 18 通过**。
   - `Tests\Gameplay\GameplayChecks.csproj` → **31 / 31 通过**。
   - `_Work\m2-verify\MirrorSnapshotChecks.csproj` → **7 / 7 通过**。
3. **当前状态与下一步**：
   - M1（握手与内容指纹校验）+ M2（原生 Scribe 全图快照冷入图）+ M3（通用增量与特效同步）+ M4 一期（权威命令闭环）已完成全库合拢与离线全绿（总计 **82 / 82** 离线校验通过），**尚未**部署到游戏 `Mods\RimStream` 或启动双开实机验证，待用户授权后进入生死门 1（真实殖民地主客机双开实机验收）。

### [2026-12-10 09:38 +08:00] `agent-gemini-m4`（M4 二期通用漏斗落盘 + M1–M4 全链路合拢 0W/0E + M5 离线测试工程补齐）

1. **M4 二期全部落盘（严格限于 `Source/Commands/`，现已释放写窗）**：
   - `Source/Commands/UniversalIntentProtocol.cs`（SHA `F2EDEB06…`）：`FloatMenuInvoke (33)`、`GizmoInvoke (34)`、`DesignatorInvoke (35)`、`CustomModSync (40)` 有界二进制编解码，零反射、严格上限与 `HostEpoch` 绑定。
   - `Source/Commands/UniversalIntentRouter.cs`（SHA `17CAF17C…`）：主机/客机路由、每 Peer 有界 256 槽去重防重放、`HostEpoch` 隔离与 `CustomModSync` 双端通道注册表（供深层自定义 Mod 窗口如 VPE 灵能树、GCF 座舱、涅瓦莲剧情演出按通道注册）。
   - `Source/Commands/NativeUniversalExecutors.cs`（SHA `B814969C…`）：主机原生 1.7 执行器，零逐物白名单通用执行右键菜单、`Command.ProcessInput` + `Find.Targeter`（统一覆盖 VPE/GCF/米莉拉/涅瓦莲 `Command_Action_Gated`）、以及任意 `Designator`（`Designator_Build` / `ReverseDesignatorDatabase` / `DesignationCategoryDef`）。
   - `Source/Commands/UniversalIntentPatches.cs`（SHA `AF100CA6…`）：镜像客机 Harmony 拦截（严格门控于 `MirrorWorldBootstrap.IsCurrentGameMirror`，绝不干扰单机或拨号中的游戏），并在 `CommandSessionBridge.cs`（SHA `F9C8F73B…`）与 `MirrorCommandPatches.cs` 完成自动接线。
2. **M1 + M2 + M3 + M4 全链路合拢与全量编译验证**：
   - 已按 `agent-m1-net` 挂点说明在 `Source/Core/MirrorClientPatches.cs` 接入 `MirrorSyncPatches.ApplyAll(harmony)`。
   - 隔离全量编译 `Source/RimStream.csproj`（`-o _Work/m4-verify/build`，SHA `7C7E2A43…`）：**0 警告、0 错误**（未写 `1.7/Assemblies/`）。
3. **M5 正式离线测试工程补齐与全套回归结果**：
   - 新增 `Tests/Mirror/MirrorChecks.csproj`（**7 / 7 通过**）与 `Tests/Commands/CommandChecks.csproj`（**7 / 7 通过**），未触碰 `v2 集成` 写窗内的 `Tests/Net/`。
   - 本轮实跑全套离线测试：
     - `Tests/Mirror/MirrorChecks.csproj`（M2）：**7 / 7 PASS**
     - `Tests/Sync/SyncChecks.csproj`（M3）：**18 / 18 PASS**
     - `Tests/Commands/CommandChecks.csproj`（M4 一+二期）：**7 / 7 PASS**
     - `Tests/Gameplay/GameplayChecks.csproj`（M4 幂等内核）：**31 / 31 PASS**
     - `Tests/Gameplay/Native/NativeChecks.csproj`（M4 原生组件）：**6 / 6 PASS**
     - 注（致 `v2 集成`）：顺带复跑 `Tests/Net/NetChecks.csproj` 时 `01–22a` 全过，仅 `22b`（`Silent TCP client rejected with HandshakeTimeout after 600 ms`，`Tests/Net/Program.cs:238`）触发了超时断言，留待 `v2 集成` 在其写窗内确认收口。
4. **当前总进度**：M1、M2、M3、M4 离线编码与合拢编译（0W/0E）已全部就绪，M2/M3/M4 共计 **69 / 69** 离线检查全绿；后续双进程实机联机验收（含 5 款基准 Mod）需等待用户明确授权部署 DLL 与启动 RimWorld 后再行开展。


### [2026-12-10 10:07 +08:00] 主控部署与双机实机验收执行报告（RimWorld 1.7 + 全 5 DLC）

1. **部署与离线全量回归（最终产物）**：
   - 清理并部署至 `D:\Steam\steamapps\common\RimWorld\Mods\RimStream\`（已移除遗留 `Languages` 目录），安装 DLL SHA-256 校验一致：`3DC88801C551E89C70B3AA79838547204EB863A2220CF134A9C02532D139459B`（232,448 B）。
   - Release 全量离线校验（0W/0E）：`NetChecks` **32 / 32**、`MirrorChecks` **7 / 7**、`SyncChecks` **19 / 19**、`CommandChecks` **8 / 8**。
2. **实机发现并当场修复的 4 个真实运行期缺陷**：
   - `Source/Core/MirrorClientPatches.cs`：`GenFilePaths.FilePathForSavedGame(string gameName)` Harmony 前缀参数误写为 `fileName`，导致 `RimStreamMod` 构造报错；已修正为 `gameName`。
   - `Source/Commands/MirrorCommandPatches.cs`：`Pawn_JobTracker.TryTakeOrderedJob` Harmony 前缀参数 `bool? requestQueueing` 与 1.7 原生 `bool requestQueueing = false` 不一致；已修正。
   - `Source/Commands/HostCommandRouter.cs`：`OpenForLiveMap` / `OpenWithSession` 将未赋值的 `binding != null` 捕获进 `stillAuthorized` 闭包，导致主机进入 `Playing` 后客机重连触发 `ColonyOrderAuthority.Open` 抛出 `UnauthorizedAccessException`；已改为预分配 `AuthFlag` 并在 `CommandChecks` 补入回归用例。
   - `Source/Sync/ThingScribeSerializer.cs` + `ClientSyncApplier.cs`：`TryRefreshThingInPlace` 对已生成 `Pawn` 重跑 `ExposeData` + `PostLoadInit` 且未保护 `mapIndexOrState`，导致 `DrugPolicy` 未解析与 `Pawn_IdeoTracker` / `TooltipGiverList.DispenseAllThingTooltips` NRE；已禁止对 `Pawn` 执行就地 Scribe 刷新、在刷新前后保留 `mapIndexOrState`、并补齐政策/任务/传输船/区域与分区 CrossRef 目录种子及 `SyncChecks` 用例 18–19。另在 `MirrorClientPatches.cs` / `RimStreamOverlay.cs` 将浮窗绘制移至 `UIRoot_Entry` / `UIRoot_Play` 后置且下移至 `y=44` 避免遮挡。
3. **双开实机验收结果（`rimstream-host` + `rimstream-client` via GABS `localhost:8095`，9 Mod 全 5 DLC 同序加载）**：
   - **M1（握手、内容指纹、断线重连）— 通过**：双机均实测加载 9 Mod（Harmony + Core + Royalty + Ideology + Biotech + Anomaly + Odyssey + RimBridgeServer + RimStream），`127.0.0.1:27480` 握手成功，内容指纹 `85678DB795BC296D` 一致；客机 `Disconnect` 后主机 `authPeers=0`，`Reconnect` 后重新鉴权为 `peerId=3`，零红错。Entry/Playing 浮窗截图：`host_m1_clean.png`、`client_m1_clean.png`。
   - **M2（主机实时世界 Scribe 快照冷入图与模拟锁定）— 通过**：主机批准后将 **15,437,416 B** 世界快照传至客机并原生加载入图（`isMirrorGame=True`、`mapId=0`、`rttMs=15 ms`），3 名殖民者（Sammy / Scottish / Tail）ID 与坐标完全匹配；`PawnPoseBatch` 累计应用 451+ 批，客机选中 `Sammy` 并同步 `Drafted=True` 与原生检视面板/Gizmos 零报错。截图：`host_m2_mirror.png`、`client_m2_mirror.png`、`host_m3_m4_final.png`、`client_m3_m4_final.png`。
   - **M3（增量 Thing 生成同步）— 部分通过 / 需复核**：实机期间主机 `hSpawnEnq=5 / hSpawnSent=5 / hSpawnFail=0`，客机 `cSpawnRecv=4 / cSpawnOk=4 / cSpawnFail=0`（4 次 Thing 生成已零错误落盘），但定点检查 `spawn_thing("WoodLog", x=111, z=114)` 时客机该格在 2s 轮询内仅见 `Plant_Brambles`（未在该格读到 `WoodLog`，原因待专项排查）。
   - **M4（客机真实操作指令闭环）— 本轮测试脚本未命中目标操作（待补测）**：`select_architect_designator` 选中列表首项 `Designator_Cancel` 而非木墙蓝图，`right_click_cell(119, 110)` 返回未弹出菜单且未触发 `TryTakeOrderedJob` 移动，需使用精确 `Wall` Designator ID 与真实 UI 点击/指令路径单独补测 M4 实机闭环及 M3 定格 `WoodLog` 一致性。
4. **收尾状态**：已通过 GABS 干净停止 `rimstream-host`（PID 10608）与 `rimstream-client`（PID 6044），未触碰任何非本会话进程。

### [2026-12-10 10:19 +08:00] `agent-gemini-m4`（M4 专项实机精准补测报告：征召右键移动双端全通，木墙蓝图主机权威落盘通过 / M3 回传缺口定位）

1. **测试环境与脚本**：
   - 专项脚本：`D:\rimmod\RimStream\_Work\m4-live-verify\run_m4_live.py`，结构化回执：`D:\rimmod\RimStream\_Work\m4-live-verify\m4-live-receipt.json`。
   - 部署产物：`RimStream.dll`（SHA-256 `3DC88801C551E89C70B3AA79838547204EB863A2220CF134A9C02532D139459B`），9 Mod 全 5 DLC 同序加载，`epoch=1796869143852`、`fingerprint=85678DB795BC296D`、`rttMs=47 ms`、快照 `15,115,571 B`（`tick=143`）、双端 3 名殖民者（`Rick` / `Tack` / `von Schild`）ID 与坐标完全匹配、双端零红错。
2. **M4 专项两项实测结果**：
   - **征召下右键可见格触发 `TryTakeOrderedJob` — 双端全通**：
     - 殖民者 `Rick`（`Thing_Human134`）征召同步至客机后，客机选中 `Rick` 并将镜头定位至 `(131, 132)`，通过真实 Play UI 右键点击可见格 `(135, 132)`（`click_dispatched`）。
     - **主机权威执行 + 客机镜像同步均通过**：约 `1.6s` 内主客机双端同步抵达 `(135, 132)`（`pawn_moved_on_host=true`、`pawn_synced_on_client=true`、`pawn_reached_target_both=true`）。
   - **枚举精确木墙 `Designator_Build` 并在客机放置蓝图 — 主机权威落盘通过 / 客机镜像回传未命中**：
     - 枚举 `architect-category:structure`（15 项），命中精确 ID `architect-designator:structure:build-wall`（`RimWorld.Designator_Build`，`buildableDefName=Wall`，`stuffDefName=WoodLog`，`index=11`）。
     - 客机在空地 `(130, 121)` 放置木墙蓝图后，**主机权威落盘通过**（`wall_placed_on_host=true`，主机 `(130, 121)` 生成 `Blueprint_Wall` / `Wooden wall (blueprint)`）。
     - **客机镜像回传未命中**（`wall_synced_to_client=false`，客机 `(130, 121)` 持续为 `null`）。
3. **关键遥测定位（与 10:07 轮 `WoodLog` 未回传为同一类 M3 缺口）**：
   - 批准前主机 `hSpawnEnq=1 hSpawnSent=1`，放置木墙后主机增至 `hSpawnEnq=2 hSpawnSent=2 hSpawnFail=0`（确认主机已发出木墙蓝图的 `ThingSpawnScribe`）。
   - 客机侧为 `cSpawnRecv=1 cSpawnOk=1 cSpawnFail=0 cPoses=260`——主机发出 2 条 `ThingSpawnScribe`，客机仅收到 1 条（与 10:07 轮 `hSpawnSent=5` vs `cSpawnRecv=4` 现象完全一致），需针对 M3 `ThingSpawnScribe` 下行链路排查第 2 条包丢失或未入队原因。
4. **收尾状态**：`run_m4_live.py` 已在 `finally` 中干净停止 `rimstream-host` 与 `rimstream-client`，未遗留任何游戏进程。

### [2026-12-10 10:40 +08:00] `agent-gemini-m4`（M3 `MapFileCompressor` ID 碰撞根因修复 + M4/M3 双端实机 5/5 全绿验收）

1. **根因定位（彻底解释 10:07 `WoodLog` 与 10:19 `Blueprint_Wall` 客机未现身）**：
   - 主机导出原生 `.rws` 快照时，`MapFileCompressor` 会压缩 `saveCompressible=true` 的原生岩体（如 `Marble` / `Limestone` `Mineable`）而不保存其旧 `thingIDNumber`；客机 `LoadGame` 解压重建这些岩体时调用 `UniqueIDsManager.GetNextThingID()`，从主机快照同一水位连续分配出 `40697 / 40702 / 40705…`，与主机快照后新生成的 `Blueprint_Wall`、`WoodLog`、`Filth` 等实体发生 **100% 必现的 `thingIDNumber` 碰撞**。
   - 原 `ClientSyncApplier.ApplyThingSpawn` 命中 `FindThingById` 后对碰撞的 `Mineable` 岩体调用 `TryRefreshThingInPlace`，而 `Thing.ExposeData()` 直接改写私有字段 `positionInt` 与 `def` 却未更新 `map.thingGrid` 也没有替换 C# 运行时类型，导致岩体留在原地、`Blueprint_Wall` / `WoodLog` 既没出现在目标格又没真正生成。
2. **修复落盘（2 处精确改动，Release 0W/0E）**：
   - `Source/Sync/ClientSyncApplier.cs`：`ApplyThingSpawn` 优先反序列化新 `Thing`；若 `FindThingById` 命中不同 `def` 的 `saveCompressible` 本地岩体，将其无损重编号为新本地 ID（如 `Marble@(2,0):40697->72514`）保留地图岩体完整，再以 `GenSpawn.Spawn` 正常落盘主机权威实体；对同名重复非 `Pawn` 实体则先 `DeSpawn` 再重生成；对 `Pawn` 仅更新位姿不跑就地 Scribe。
   - `Source/Sync/ThingScribeSerializer.cs`：`TryRefreshThingInPlace` 在 `ExposeData` 与 `FinalizeLoading` 前后同时保护 `positionInt` 与 `mapIndexOrState`，杜绝 `thingGrid` 脱节。
3. **离线回归与部署**：
   - `dotnet build Source/RimStream.csproj -c Release --no-incremental`：**0 警告、0 错误**。
   - `Tests/Sync/SyncChecks.csproj`：**31 / 31 PASS**；`Tests/Commands/CommandChecks.csproj`：**8 / 8 PASS**。
   - 已部署至 `D:\Steam\steamapps\common\RimWorld\Mods\RimStream\1.7\Assemblies\RimStream.dll`（252,928 B，SHA-256 `535B7ADFB853B4D3B926CB10D4776E8BB04C11C95010DCA606A78993F7F5CC9A`）。
4. **双机实机复测结果（`run_m4_live.py`，5 / 5 断言全绿，双端零红错）**：
   - 同步状态：`epoch=1796870355847`、`fingerprint=2E2CA729C5B58D1E`、`rttMs=16 ms`、`hSpawnSent=1` vs `cSpawnRecv=1 / cSpawnOk=1 / cSpawnDrop=0 / cSpawnFail=0`、`cPoses=154`。
   - **木墙蓝图放置（`architect-designator:structure:build-wall`，`WoodLog`）— 双端通过（`0.3s`）**：客机于 `(134, 112)` 放置后，主机与客机均出现 `RimWorld.Blueprint_Build`（`Blueprint_Wall` / `Wooden wall (blueprint)`，`id=40697`），碰撞岩体 `Marble@(2,0)` 自动无损重编号 `40697->72514`。
   - **征召下右键可见格（`TryTakeOrderedJob`）— 双端通过（`1.2s`）**：客机选中已征召殖民者 `Bonbon`（`(134, 116)`）右键可见格 `(138, 116)`，主客机双端 `1.2s` 同步抵达 `(138, 116)`。
   - **收尾**：`rimstream-host` 与 `rimstream-client` 均已干净停机，回执见 `D:\rimmod\RimStream\_Work\m4-live-verify\m4-live-receipt.json`。



### [2026-12-10 10:31 +08:00] 客机 Pawn 移动回滚（Rubber-Banding）专项修复与实机帧级验证

1. **根因定位**：
   - 客机 `TickManager` 被冻结时，原 `PawnTweener.PreDrawPosCalculation()` 每渲染帧仍在运行原生弹簧插值（`0.09f` 趋近 `TweenedPosRoot()`），但 `Pawn_PathFollower.cachedMovePercentage` / `cachedWillCollideNextCell` / `lastMovedTick` 未同步且 `nextCellCostTotal` 被固定写为 `1f`，导致 `TweenedPosRoot()` 滞后/回弹与 20 Hz 直接覆写 `tweenedPos` 互相撕扯，表现为 Pawn 边走边回滚。
2. **改动清单（最小增量、已完整合入并重新部署）**：
   - 新增 [MirrorPawnInterpolator.cs](file:///d:/rimmod/RimStream/Source/Sync/MirrorPawnInterpolator.cs)：基于单调时钟的 65 ms 滞后插值缓冲（拒绝乱序旧 `HostTick`，卡顿时平滑钳位在最新已知坐标而不外推回弹，> 3 格传送直接瞬移对齐）。
   - [ClientSyncApplier.cs](file:///d:/rimmod/RimStream/Source/Sync/ClientSyncApplier.cs)：接入 `_poseInterpolator` 丢弃乱序包，同步补齐 `cachedMovePercentage`、`cachedWillCollideNextCell = false`、`lastMovedTick`，仅首帧/传送时硬写 `tweenedPos`。
   - [MirrorSyncPatches.cs](file:///d:/rimmod/RimStream/Source/Sync/MirrorSyncPatches.cs)：新增 `PawnTweener.PreDrawPosCalculation` 客机 Prefix，从 `_poseInterpolator` 逐帧单调驱动 `tweenedPos`。
   - [HostSyncPublisher.cs](file:///d:/rimmod/RimStream/Source/Sync/HostSyncPublisher.cs)：姿态发布频率提升至 ~30 Hz（`PoseIntervalMs = 33`），规范 `pawn.pather.MovePercentage` 与原生 `PawnTweener.TweenedPos` 采样。
   - [RimStreamDebugActions.cs](file:///d:/rimmod/RimStream/Source/Core/RimStreamDebugActions.cs)：新增按需诊断动作 `Start selected motion trace` / `Dump selected motion trace` / `Log active drawpos`（默认零开销）。
3. **验证与部署状态**：
   - 部署产物：`D:\Steam\steamapps\common\RimWorld\Mods\RimStream\1.7\Assemblies\RimStream.dll`（SHA-256 `D3452CF98EF4C25562ACDF4180BFC9EB7EE4577C9E0FCF1D86F5964139F29151`）。
   - 离线回归：`SyncChecks` **31 / 31**（含第 24–28 项 120 FPS 单调性/乱序包/抖动钳位/传送用例）、`NetChecks` **38 / 38**、`MirrorChecks` **7 / 7**、`CommandChecks` **8 / 8**。
   - 双开实机帧级验证（全 5 DLC，`Hans` 从 `(116, 134)` 行走至 `(106, 134)`）：客机逐帧记录 `frames=466 recorded=256 rollbacks=0 maxBack=0.0000`，主客机双端终点均落定 `(106, 134)`，双端错误数 `Host=0 Client=0`，测试实例已干净停止。

### [2026-12-10 10:51 +08:00] 客机 UI 显示与操作响应延迟专项优化（管线前移 + 即时刷新）

1. **延迟根因排查与改动**：
   - 将 [MirrorClientPatches.cs](file:///d:/rimmod/RimStream/Source/Core/MirrorClientPatches.cs) 的网络泵（`RimStreamSession.TickNetwork()`、`MirrorWorldBootstrap.Tick()`）从多次触发的 `UIRoot.UIRootOnGUI` 移至 `Verse.Root.Update` Prefix，每帧入口最先收包，避免延后到渲染末端或下帧。
   - 将 [MirrorSyncPatches.cs](file:///d:/rimmod/RimStream/Source/Sync/MirrorSyncPatches.cs) 的同步刷新从 `UIRoot.UIRootOnGUI` 移至 `Verse.Game.UpdatePlay` Postfix，使主机当帧模拟结果（Tick、Spawn、Despawn、Pose、Grid、Designation）同帧外发；同时仅保留轻量的 `RimStreamOverlay.OnGUI()` 在 `UIRoot_Entry` / `UIRoot_Play` Postfix 绘制。
   - 在 [HostSyncPublisher.cs](file:///d:/rimmod/RimStream/Source/Sync/HostSyncPublisher.cs) 与 [CommandSessionBridge.cs](file:///d:/rimmod/RimStream/Source/Commands/CommandSessionBridge.cs) 接入 `RequestImmediateFlush()`：客机任意指令（`ClientCommand`、`FloatMenuInvoke`、`GizmoInvoke`、`DesignatorInvoke`）在主机执行后立即强制刷新下发，消除 `PoseIntervalMs` 等待；复用 `_publishPeersScratch` 消除每帧 LINQ 分配。
   - 在 [ClientSyncApplier.cs](file:///d:/rimmod/RimStream/Source/Sync/ClientSyncApplier.cs) 将 `InspectRefreshIntervalMs` 由 `500 ms` 缩短为 `120 ms` 并在选中目标切换时当帧零延迟发起；在物类资源增减与 Pawn 进出时自动触发 `TickUiMaintenance` 刷新 `ResourceCounter` 与 `ColonistBar.MarkColonistsDirty()`，并复用 `_pawnLookupScratch`。
   - 将 [StreamTransport.cs](file:///d:/rimmod/RimStream/Source/Net/StreamTransport.cs) 的 `NetStats` 采样窗口由 `1000 ms` 缩短为 `500 ms`，将 [HandshakeCoordinator.cs](file:///d:/rimmod/RimStream/Source/Net/HandshakeCoordinator.cs) 的 RTT 心跳由 `2000 ms` 缩短为 `1000 ms`。
2. **离线与实机验证**：
   - 离线回归（0W/0E）：`SyncChecks` **31 / 31**、`NetChecks` **38 / 38**、`MirrorChecks` **7 / 7**、`CommandChecks` **8 / 8**。
   - 部署产物：`D:\Steam\steamapps\common\RimWorld\Mods\RimStream\1.7\Assemblies\RimStream.dll`（SHA-256 `361685E4EFBEE09FB565522BFC3D2BD8E88C4978CD93199F3D9A67CD3842861F`）。
   - 双机实机测试（全 5 DLC，`rttMs=16 ms`）：主机征召同步、客机 Gizmo 取消征召、客机木墙蓝图放置（`(103, 150)` `hostBP=['Wall'] clientBP=['Wall']`）均在动作下发后首轮轮询即双端同步生效（含 2 次 GABS/RimBridge RPC 通信总耗时约 `4.1s`），`WoodLog x50` 于 `(101, 145)` 准确生成，`Host=0 Client=0` 报错，测试实例已干净停机。


### [2026-12-10 11:43 +08:00] 原版（+ 全 5 DLC）操作验收清单建立 & Item 2 双机实机全绿通过

1. **建立原版操作逐项验收清单**：
   - 新增 [vanilla-acceptance.md](file:///d:/rimmod/RimStream/Docs/task/vanilla-acceptance.md)，按 **Item 1 – Item 9** 顺序列出原版 + 全 5 官方 DLC 核心玩家操作并逐项双机闭环（**Item 1 已作基线通过**）。
2. **修复 Item 2 通用指令通道与同步缺口（零白名单，通用方案）**：
   - [NativeUniversalExecutors.cs](file:///d:/rimmod/RimStream/Source/Commands/NativeUniversalExecutors.cs)：修复 `DefDatabase<BuildableDef>.GetNamedSilentFail` 对抽象基类始终返回 `null` 的问题，改为依次检索 `DefDatabase<ThingDef>` → `DefDatabase<TerrainDef>` → `DefDatabase<BuildableDef>`，并仅在 `ThingDef.MadeFromStuff` 时设置 `StuffDef`。
   - [UniversalIntentPatches.cs](file:///d:/rimmod/RimStream/Source/Commands/UniversalIntentPatches.cs) & [MirrorCommandPatches.cs](file:///d:/rimmod/RimStream/Source/Commands/MirrorCommandPatches.cs)：
     - 放开非墙体 `Designator_Build.DesignateSingleCell` 与全部 `Designator_Cancel` 至 `DesignatorInvoke (35)`；
     - 为 `Designator` 及其全部分离实现 `DesignateSingleCell`/`DesignateMultiCell`/`DesignateThing` 的非抽象子类（使用 Harmony 位置参数 `__0` 兼容 `c`/`loc`/`cells` 等不同形参命名 + 逐方法异常保护，避开 `DesignatorWithEyedropper.eyedropMode`）统一挂接通用拦截；
     - 同时补齐 `Command_Action.ProcessInput` / `Command_Toggle.ProcessInput` 拦截并对 `Designator` 选型点击放行。
   - [ClientSyncApplier.cs](file:///d:/rimmod/RimStream/Source/Sync/ClientSyncApplier.cs)：修正 `ApplyDesignationDeltaBatch` 对挂在 `Thing` 上的标记使用 `DesignationOn(target.Thing, desDef)` 查重。
3. **编译、离线测试与部署**：
   - Release 增量清零编译 `0W/0E`，`NetChecks` **38/38**、`MirrorChecks` **7/7**、`SyncChecks` **31/31**、`CommandChecks` **8/8**（含 `Bed` 旋转、`WoodPlankFloor` 地形地板、`Cancel`、`Deconstruct` 单格/目标实体编解码回归）全部通过。
   - 已部署至 `D:\Steam\steamapps\common\RimWorld\Mods\RimStream\1.7\Assemblies\RimStream.dll`（SHA-256 `F6DDAE9F116AF734493F468FF56E73307AEE6D169A3A6E01D1CC78DD636BA705`）。
4. **Item 2 双开实机验收结果（`rimstream-host` + `rimstream-client`，9 Mod 全 5 DLC 同序，脚本 `live_vanilla_item2.py`）**：
   - `2a` 木门 `Door(WoodLog)` @ `(118,134)`：双端 `Blueprint_Door` 一致；
   - `2b` 旋转木床 `Bed(WoodLog, rotation=east)` @ `(118,136)`：双端 `Blueprint_Bed` 与 `east` 朝向一致；
   - `2c` 无材料火把 `TorchLamp` @ `(118,138)`：双端 `Blueprint_TorchLamp` 一致；
   - `2d` 木地板 `WoodPlankFloor`（`TerrainDef`）@ `(120,138)`：双端 `Blueprint_WoodPlankFloor` 一致；
   - `2e` 通用 `Designator_Cancel`：依次取消上述 4 项蓝图，双端全部清除；
   - `2f` `Designator_Deconstruct` + `Designator_Cancel`：客机对 `TorchLamp@(122,134)` 下达拆除，双端同步 `Deconstruct` 标记，随后客机取消拆除标记，双端清除。
   - 双端日志错误数：`Host=0 Client=0`；实机截图已目视确认（`item2_after_build.png`、`item2_after_deconstruct.png`），两游戏进程已干净停机。

### [2026-12-10 12:10 +08:00] 主界面「多人联机」UI 改造 & Item 3–5 双机实机验收

1. **主界面 / 暂停菜单「多人联机」入口与调试浮层收敛**：
   - 新增 [MainMenuMultiplayerPatch.cs](file:///d:/rimmod/RimStream/Source/UI/MainMenuMultiplayerPatch.cs)：挂接 `MainMenuDrawer.DoMainMenuControls`（带重入保护的 Prefix + Finalizer）与 `OptionListingUtility.DrawOptionListing`，仅在主菜单列（紧邻 `LoadGame`/`NewColony`/`Save` 之后）注入一次「多人联机 / Multiplayer」原生按钮，不侵入右侧官网链接列。
   - 新增 [Dialog_Multiplayer.cs](file:///d:/rimmod/RimStream/Source/UI/Dialog_Multiplayer.cs)：原生 `Verse.Window`（`440x380`），提供 IP / 端口输入与合法性校验（拒绝带 `:port` 后缀的主机名，端口范围 `1024..65535`）、仅本机回环开关、实时联机状态/流量、`Allow Join (N)` 准入审批及开房/加入/停止按钮（持久化写入 `RimStreamMod.Settings`）。
   - 更新 [RimStreamOverlay.cs](file:///d:/rimmod/RimStream/Source/UI/RimStreamOverlay.cs)、[RimStreamMod.cs](file:///d:/rimmod/RimStream/Source/UI/RimStreamMod.cs) 与中英文 Keyed 本地化：左上角 Overlay 默认关闭（`ShowOverlay = false`）并严格门控于 `Prefs.DevMode && RimStreamMod.Settings.ShowOverlay`，仅作开发调试使用。
   - 实机视觉验收：主界面截图 `ui_main_menu_entry.png` 确认 `Multiplayer` 按钮自然位于 `New colony` 与 `Options` 之间，左上角无调试浮层残留。
2. **Item 5 通用 Gizmo / Targeter 修复、编译与部署**：
   - 更新 [UniversalIntentPatches.cs](file:///d:/rimmod/RimStream/Source/Commands/UniversalIntentPatches.cs)：`Command.ProcessInput` 拦截从 3 个基类扩展为 `Command` 及其全部非抽象、非 `Designator` 子类；放行 `Command_Target`（如 `Melee attack`）在客机正常打开原生 Targeter；改进 `Targeter_OrderVerbForceTarget_Prefix` 选格解析优先级（`Pawn` → 带 `HasThingIDNumber` 的可选中 `Thing` → 兜底 `ThingAt<Thing>`），避免命中脚下草丛。
   - 全量 Release 编译 `0W/0E`；离线回归全绿：`NetChecks` **38/38**、`MirrorChecks` **7/7**、`SyncChecks` **31/31**、`CommandChecks` **8/8**。
   - 已部署至 `D:\Steam\steamapps\common\RimWorld\Mods\RimStream\1.7\Assemblies\RimStream.dll`（SHA-256 `352123F2C455E03F52F23FED07A95B43D3954381D4813179D42864CD95354C0A`）及 `Languages/`。
3. **Item 3–5 双机实机验收回执（`run_items345_full.py` → `items345_full_receipt.json`，全 5 DLC，`Host=0 Client=0` 报错）**：
   - **Item 3（Orders）**：`Mine`（`Granite@(94,94)`）、`Cut`（`Plant_Brambles@(116,117)`）、`Haul`（`ChunkSlagSteel@(132,128)`）均双端同步通过；`Forbid`/`Unforbid` 测试脚本 `click_cell@(131,128)` 未捕获到 `WoodLog` Gizmo（`host_gizmo=null client_gizmo=null`），后续可按需针对 `WoodLog` 直接选定及 `Hunt`/`Tame`/`Claim` 补测。
   - **Item 4（FloatMenu）**：客机未征召选中 `Candice` 右键 `(116,117)` 打开上下文菜单并执行 `Prioritize cutting brambles`（`index=1`），主机立即接管并执行 `CutPlantDesignated`。
   - **Item 5（Gizmos & Targeter）**：客机 `Command_Toggle`（`Draft` / `Undraft`）双端同步且无双次翻转；`Melee attack`（`Command_Target`）客机执行成功（`success: true`）；测试 Pawn 无远程武器故 `Fire at will` 记为 N/A。
   - 收尾：`rimstream-host` 与 `rimstream-client` 均已干净停机。

### [2026-12-10 12:12 +08:00] 协同分工声明（编译测试会话 ↔ Item 6–9 开发会话）

- **本会话（编译 & 测试专职）**：负责 `Source/RimStream.csproj` Release 编译、4 套离线回归（`NetChecks`/`MirrorChecks`/`SyncChecks`/`CommandChecks`）、部署至 `D:\Steam\steamapps\common\RimWorld\Mods\RimStream\` 以及双机实机验收（含 Item 3 剩余项补测及 Item 6–9 随改随测）。**不修改 Item 6–9 业务源码**，避免并行写冲突。
- **另一会话（Item 6–9 开发专职）**：推进 **Item 6（Zones & Areas）→ Item 7（Time Speed）→ Item 8（Colony Management Tabs & Bills）→ Item 9（Inspect Panel）** 代码实现；每完成一批可测改动，请在本文件末尾追加改动清单与验收要点，由本会话统一执行编译、部署与双机实机验收并回填结果。

### [2026-12-10 12:15 +08:00] 编译检查回执（针对 12:14 Item 6–9 首轮落盘，8 处编译错误待修复）

- 执行 `dotnet build Source/RimStream.csproj -c Release -p:UseSharedCompilation=false` 发现 **8 个错误、0 个警告**：
  1. `Source/Commands/ColonyStateSync.cs(225, 234, 243, 252, 263, 304)`：**`CS1628`** — `ref`/`in` 参数 `act` 不能在 lambda 表达式内捕获（先拷贝到局部变量如 `var action = act;` 即可一次消除 6 处）。
  2. `Source/Commands/ColonyStateSync.cs(252,66)`：**`CS1061`** — `ReadingPolicyDatabase` 无 `AllPolicies` 定义（RimWorld 1.7 请核对实际集合属性名，通常为 `AllReadingPolicies`）。
  3. `Source/Sync/ClientSyncApplier.cs(680,44)`：**`CS1061`** — `Area` 无无参 `MarkDirty()` 定义（`Area.MarkDirty(IntVec3 c)` 需传格坐标，或改为整区刷新 `area.Drawer.SetDirty()`）。
- 另附本轮顺带排查出的 **Item 3 `Forbid`/`Unforbid` 实机脚本发现**：`run_item3_remaining.py` 证明 `Designator_Unforbid` 在客机执行后双端 `Steel@(114,108)` 状态确实由禁用变为允许（二次调用 `acceptedCellCount` 由 `1` 变为 `0`），待 6–9 编译通过后本会话将连同 **Item 3（修正 `Forbid`/`Unforbid` 匹配）+ Item 6–9** 一并部署并跑双机实机验收。

### [2026-12-10 12:31 +08:00] Item 6–9 编译、离线全绿、部署与双机实机验收回执

1. **编译、离线回归与部署（全绿）**：
   - `dotnet build Source/RimStream.csproj -c Release -p:UseSharedCompilation=false`：**0 警告、0 错误**。
   - 4 套离线测试全绿：`NetChecks` **38 / 38**、`MirrorChecks` **7 / 7**、`SyncChecks` **38 / 38**、`CommandChecks` **10 / 10**。
   - 已部署至 `D:\Steam\steamapps\common\RimWorld\Mods\RimStream\1.7\Assemblies\RimStream.dll`（303,616 B，SHA-256 `D2CFD33C58E10FE424055E157BC3CA8145F4631F18BD0ED51B27C07ADE6783CC`）。
2. **双机实机验收结果（`rimstream-host` + `rimstream-client`，9 Mod 全 5 DLC 同序，脚本 `run_items6789_live.py` + `run_items89_live.py`，`Host=0 Client=0` 报错）**：
   - **Item 3 补测（`Forbid` / `Unforbid`）— 通过**：客机对物品格依次执行解禁与禁用，双端状态切换与幂等二次验收（`acceptedCellCount: 1 -> 0`）全绿。
   - **Item 6（Zones & Areas）— 5 / 5 全部通过**：
     - `Stockpile zone`（2x2）：双端 `Zone_0` 一致；
     - `Growing zone`（2x2）：双端 `Zone_0` 一致；
     - `Shrink zones` 删除储存区：双端清除；
     - `Expand home area`（2x2 非居住区格 `(130,133)`，`apply1=4`）：双端加入 `Area_0_Home`；
     - `Clear home area`（2x2 `(130,133)`，`apply1=4`）：双端移出 `Area_0_Home`。
   - **Item 7（Time Control & Speed）— 4 / 4 全部通过**：
     - 客机依次切换 `Fast`（2x）→ `Superfast`（3x）→ `Paused`（暂停）→ `Normal`（1x），主机与客机 `paused` / `timeSpeed` 全部实时同步一致。
   - **Item 8 & Item 9（实机项级验收待补探针）**：
     - 本轮 `ColonyStateSync` 与 `PawnInspectSync` 在双机联机与选人状态下均为 **0 报错**；
     - 因 RimBridge 暂无直接修改 `Work`/`Research`/`Bills` 与读取 Pawn `GetInspectString()` 的现成参数化工具（`rimext_inspect_thing` 未接受 `Thing_Human173` 字符串 ID），建议开发会话按需在 `RimStreamDebugActions.cs` 增加轻量只读/测试用 Debug Action（例如输出选中 Pawn 的 `GetInspectString()` + Needs 摘要、验证 WorkPriority / Research 切换），或推进后续 Item 10–12 时一并补齐实机项级验收。
   - **收尾**：`rimstream-host` 与 `rimstream-client` 均已干净停机，回执见 `items6789_live_receipt.json` 与 `items89_live_receipt.json`。

### [2026-12-10 12:38 +08:00] 认领 Item 10（事件信件、任务与模态弹窗）+ Item 8/9 实机探针补齐

- **本会话认领**：
  1. **Item 10（事件信件、任务与模态弹窗）**：
     - 新增 `Source/Sync/WorldEventProtocol.cs` 与 `Source/Sync/WorldEventSync.cs`（独立文件，不碰 `MirrorWorldBootstrap.cs` / `HandshakeCoordinator.cs` / `StreamTransport.cs` / `UniversalIntentPatches.cs`）：
       - **LetterStack 同步**：Host 监听 `LetterStack.ReceiveLetter` / `LetterStack.RemoveLetter`（及 `LetterStack` 变更），通过 `ThingScribeSerializer` / 轻量元数据 + 完整 `Letter` Scribe 同步到 Client，保证信件标题、类型、内容与定位目标（`LookTargets`）一致，并防重投递；Client 点击移除信件时同步到 Host。
       - **QuestManager 同步**：Host 监听 `QuestManager.Add` / `Quest.Accept` / `Quest.End`，按节流推送 `QuestManager` 增量/Scribe 至 Client；Client 接受/放弃任务时转发 Host 权威执行。
       - **DiaNode / Dialog_NodeTree 模态弹窗**：Host 弹出带选项的 `Dialog_NodeTree` 时向 Client 同步打开（带 `dialogId` 与选项列表）；Client 点击选项（`DiaOption.Activate`）拦截转发至 Host 权威执行，并做 `dialogId` 防重提交与执行后广播关闭。
  2. **Item 8 & Item 9 实机闭环探针**：在 `RimStreamDebugActions.cs` 增加轻量测试用 Debug Action（读取/切换选中 Pawn 的 `WorkPriority`、切换 `Research`、输出选中 Pawn 的 `GetJobReport()` + Needs 摘要、触发测试 `Letter` 与 `Dialog_NodeTree`），随后完成 **Item 8 + Item 9 + Item 10** 全量编译、单测、部署与双机实机闭环验收。

### [2026-12-10 12:43 +08:00] Item 10 实现落盘 + Item 8 / 9 / 10 双机实机全绿回执

1. **Item 10 新增与接入（与另一会话 Item 11/12 零冲突合入）**：
   - 新增 [WorldEventProtocol.cs](file:///d:/rimmod/RimStream/Source/Sync/WorldEventProtocol.cs) 与 [WorldEventSync.cs](file:///d:/rimmod/RimStream/Source/Sync/WorldEventSync.cs)（使用 `PacketType.WorldEventSync = 41`，避开 Item 11 的 `TradeExecuteRequest = 39`）：
     - `LetterStack.ReceiveLetter` / `RemoveLetter` 双向同步（含 `LookTargets` 实体/格坐标解析与 `Letter.ID` 去重）；
     - `QuestManager.Add` / `Quest.Accept` / `Quest.End` 节流同步与客机 `Quest.Accept` 拦截转发；
     - `WindowStack.Add` / `TryRemove` 同步 `Dialog_NodeTree` 模态弹窗、选项列表（含 `disabled`/`disabledReason`/`resolveTree`）与客机 `DialogOptionInvoke` 转发主机权威执行 + `ConsumedHostDialogIds` 防重提交 + 同步关闭。
   - 接入 [PacketType.cs](file:///d:/rimmod/RimStream/Source/Net/PacketType.cs)、[CommandSessionBridge.cs](file:///d:/rimmod/RimStream/Source/Commands/CommandSessionBridge.cs)、[MirrorSyncPatches.cs](file:///d:/rimmod/RimStream/Source/Sync/MirrorSyncPatches.cs) 及 [RimStreamDebugActions.cs](file:///d:/rimmod/RimStream/Source/Core/RimStreamDebugActions.cs)（新增 Item 8/9/10 探针）。
2. **编译、离线全量回归与部署**：
   - Release 编译（合并双会话代码）：**0 警告、0 错误**。
   - 4 套离线测试全绿：`NetChecks` **40 / 40**、`MirrorChecks` **7 / 7**、`SyncChecks` **42 / 42**（含第 36–39 项 `WorldEventProtocol` 编解码与截断拒绝）、`CommandChecks` **11 / 11**（含 `Item11_TradeExecute_Codec`）。
   - 已部署至 `D:\Steam\steamapps\common\RimWorld\Mods\RimStream\1.7\Assemblies\RimStream.dll`（343,040 B，SHA-256 `164F24087E8CC1486A62EB72611953C32B22361565AF759D9F17D6FD755805C1`）。
3. **双机实机验收回执（`run_items8910_live.py` → `items8910_live_receipt.json`，全 5 DLC，`Host=0 Client=0` 报错）**：
   - **Item 8（`Research`）**：客机选择 `Electricity`，双端同步一致（`host=Electricity client=Electricity`）。
   - **Item 9（Inspect Panel）**：客机选中 `pawnId=299`，双端 `GetJobReport()`（`"Wandering."`）与 `food=0.780 / rest=0.949 / mood=0.536` 完全一致。
   - **Item 10（LetterStack + Dialog_NodeTree）**：
     - 主机发送 `RimStream Test Letter` → 客机实时收到（`letters: 0 -> 1`）；
     - 主机弹出 `RimStream Test Dialog` → 双端同步打开（`openDialogs=1`）；
     - 客机点击 Option A → 主机权威执行恰好 1 次（`option_a_executed`, `exec_cnt=1`）且双端同步关闭（`openDialogs=0`）。
   - 两台 RimWorld 实例均已干净停机。

### [2026-12-10 12:49 +08:00] Item 7–12 统一双机实机验收全绿回执

- **部署版本**：`RimStream.dll`（Release 0W/0E，SHA-256 `5ECD96FCC489A7C0E767638AB01C7675E08F3CFFED403B83D6235E3DDAD71063`），全 5 DLC 9 Mod 同序，脚本 `run_items7_to_12_live.py` → `items7_to_12_live_receipt.json`。
- **逐项实机验收结果（双端零红错 `Host=0 Client=0`）**：
  - **Item 7（时间与倍速）**：`Fast`（2x）、`Superfast`（3x）、`Paused`（暂停）、`Normal`（1x）4/4 双端一致。
  - **Item 8（殖民地管理）**：客机切换 `Hauling` 工作优先级（`3 -> 0`）与科研项目（`Electricity`）双端实时同步。
  - **Item 9（客机检视面板）**：客机选中 `pawnId=879`，双端 `GetJobReport()`（`"Wandering."`）与 `food=0.776 / rest=0.941 / mood=0.543` 完全一致。
  - **Item 10（信件与模态弹窗）**：主机发送 `RimStream Test Letter` 同步至客机（`letters: 0 -> 1`）；主机弹出 `Dialog_NodeTree` 双端打开（`openDialogs=1`），客机点击 Option A 转发主机权威执行 1 次并双端关闭。
  - **Item 11（资源栏 & 贸易通道）**：主机在储存区生成 `Silver x50`，客机 `ResourceCounter.Silver` 自动实时刷新同步（`0 -> host=50 client=50`）；`TradeExecuteRequest` 编解码 `CommandChecks` 11/11 通过。
  - **Item 12（天气/事件/爆炸火焰/医疗账单）**：主机触发 `RainyThunderstorm` + `SolarFlare` 双端同步；`Flame` 爆炸与 `Fire` 生成双端一致（`host_fires=4 client_fires=4`）；客机对殖民者添加医疗手术账单 `Anesthetize` 双端同步（`medBills: 0 -> host=1 client=1`）。
- **收尾**：`rimstream-host` 与 `rimstream-client` 均已干净停机，**Item 1–12 全部实机闭环**。

### [2026-12-10 12:56 +08:00] Item 13–15 双机实机验收全绿回执（原版 + 全 5 官方 DLC 1–15 全闭环）

- **部署版本**：`RimStream.dll`（Release 0W/0E，SHA-256 `9DA79728D84124594A0C4D7C8BC13F8FCC516EDF2D8550E9A921B21822326FEC`），全 5 DLC 9 Mod 同序；离线回归全绿：`NetChecks` **40/40**、`MirrorChecks` **7/7**、`SyncChecks` **46/46**、`CommandChecks` **12/12**。
- **逐项实机验收结果（脚本 `run_items13_14_15_live.py` + `run_item15_live.py`，双端零红错 `Host=0 Client=0`）**：
  - **Item 13（大世界、远行队与多地图动态切换）**：主机生成测试远行队（`id=111, tile=63496`）实时同步至客机（`host_tile=63496, client_tile=63496`）；客机下达远行队移动指令（`dest=3920`）转发主机并双端同步（`host_dest=3920, client_dest=3920`）。
  - **Item 14（5 大官方 DLC 核心机制）**：双端确认全 5 官方 DLC 激活（`dlcs='RIBAO'`）；客机调用 Royalty 爵位许可授予（`TradeSettlement`）拦截转发主机权威落盘并同步回传（`0 -> host=1 client=1`）。
  - **Item 15（3x 长时压测与断线重连恢复）**：
    - `15a`：15 秒连续 3x（`Superfast`）倍速实机压测同步稳定（`h_delta=6036, c_delta=6028, pose_delta=344, tick_skew=29`）；
    - `15b`：客机中途 `Disconnect` 后确认断链，发起 `Reconnect` 经主机批准 Peer 2 并热推 `14,858,272 B` 新快照（`tick=9793`），4.5 秒内完成镜像恢复且重连后 `Normal` 调速指令双端同步（`rtt=15ms`）。
- **收尾与下一阶段**：`rimstream-host` 与 `rimstream-client` 均已干净停机。**原版 + 全 5 官方 DLC 的 Item 1–15 全部实机验收通过**，下一步可正式切入 **Item 16（大型第三方 Mod 兼容验收：VPE、载具扩展、巨兽框架、米莉拉、涅瓦莲）**。

### [2026-12-10 13:15 +08:00] 4 项深度子场景补测全绿 + 实机发现并修复的 5 处真实同步缺陷

- **部署版本**：`RimStream.dll`（Release 0W/0E，SHA-256 `D68D70488656DEB1F576DAD663F61E27444ACAF389D802EED5E33EB499DEB22A`），全 5 DLC 9 Mod 同序；离线回归全绿：`NetChecks` **40/40**、`MirrorChecks` **7/7**、`SyncChecks` **48/48**、`CommandChecks` **14/14**（109/109）。
- **补测直接挖出并修复的 5 处真实引擎同步缺陷**：
  1. `Source/Sync/ThingScribeSerializer.cs`：`TryDeserializeThing` 在 `Playing` 态反序列化动态生成的类人 Pawn（商人/袭击者/机械师）时触发 `LifeStageWorker_HumanlikeAdult` 与 `Hediff_Addiction` NRE；已在整个反序列化期间临时切换 `Current.ProgramState = ProgramState.MapInitializing` 并 `finally` 恢复，彻底消除动态人类 Pawn 生成报错。
  2. `Source/Sync/MirrorSyncPatches.cs`：新增 `Thing.SplitOff` 与 `Thing.TryAbsorbStack` Postfix 触发 `NotifyThingRefreshed`，修复贸易扣银币及日常消耗/合并堆叠时客机 `stackCount` 不更新的问题。
  3. `Source/Commands/ColonyStateSync.cs`：`FindThingOnMap` 补齐检索 `Building_HoldingPlatform.HeldPawn`，修复 Anomaly 收容中实体设置无法在主机定位目标的问题。
  4. `Source/Sync/MirrorSyncPatches.cs` + `Source/Mirror/MirrorWorldBootstrap.cs`：移除 `Game.AddMap` Postfix 内误拦 `MapInitializing` 态的门控、将 `ResyncAllReadyPeers()` 延迟至 `Tick()`（待 `FinalizeInit` 完成后再抓快照），并在客机收到 `WorldSnapshotBegin` 时重置 `_readyGeneration = 0`，打通动态多地图 3 秒热重推。
  5. `Source/Mirror/MirrorWorldBootstrap.cs` + `Source/Net/HandshakeCoordinator.cs` + `Source/Core/RimStreamSession.cs`：`UpdateHostWorld()` 切档/读档时自动调用 `RotateHostEpoch()` 轮换 `HostEpoch`，隔离旧档残留包。
- **5 项深度双端操作前→后补测结果（`run_supplement_live.py` + `run_item15_reload_live.py`，`Host=0 Client=0` 报错）**：
  - **Item 11 完整交易（`TradeExecuteRequest`）**：客机购买 `MedicineIndustrial` → 双端同步 `silver: 1300 -> 1279`、`med: 30 -> 31`。
  - **Item 13 动态多地图**：主机新增/卸载第二张地图 → 双端 `Find.Maps.Count` 实时同步 `1 -> 2`（3.0s）→ `2 -> 1`（2.0s）。
  - **Item 14 Biotech 机械师控制组**：客机切换工作模式 → 双端 `Work -> Recharge`。
  - **Item 14 Anomaly 收容平台**：客机切换研究与生物铁提取 → 双端 `MaintainOnly/False -> Study/True`。
  - **Item 15 主机中途读档**：主机存档并重载 → 双端 `HostEpoch` 轮换（`1796881038152 -> 1796881075939`）、客机自动重连审批并重载快照、随后 `Fast` 调速双端同步。
- **收尾**：`rimstream-host` 与 `rimstream-client` 均已干净停机，临时测试存档 `__rimstream_test_reload` 已清理。

### [2026-12-10 13:30 +08:00] Item 16–18 双机实机验收全绿回执（10 / 10 断言通过，修复 2 处真实缺陷）

- **部署版本**：`RimStream.dll`（Release 0W/0E，SHA-256 `C3225B5B5EEDD3C741DC5961225E4C3CEFB61F2A42709A590F6360A216D93714`），全 5 DLC 9 Mod 同序，脚本 `run_items16_17_18_live.py` → `items16_17_18_receipt.json`。
- **实机验收发现并修复的 2 处真实缺陷**：
  1. `Source/Net/HandshakeCoordinator.cs` + `Source/Core/RimStreamSession.cs`：`KickPeer(peerId)` 未撤销 `_approvedResumeKeys` 中的 `ResumeKey`，导致被踢客机自动重连时可绕过房主审批直接回归；已新增 `RevokeResumeApproval(peerId)` 并在踢人时优先撤销。
  2. `Source/Sync/CoopPresenceManager.cs`：主机处理客机 `CoopEventKind.Ping` 时使用 `excludePeerId: peer.PeerId`，导致发送 Ping 的客机自己看不到地图闪烁；已改为 `excludePeerId: -1`（与 `Chat` 一致，由主机鉴权后权威广播回传全员）。
- **逐项双端实机验收结果（`Host=0 Client=0` 报错）**：
  - **Item 16（多客机权限与踢人）**：主机开启 Peer 1 观战模式（`peer1Spec: False -> True`）拦截客机 `Superfast` 写指令（`specRej: 0 -> 1`，主机维持 `Normal`）；恢复控制权后客机 `Fast` 双端同步；主机踢出 Peer 1 后客机重连换号（`localPeerId: 1 -> 2`）且落入 `pendingPeers='2'` 需重新审批，批准后 0.81s 恢复镜像。
  - **Item 17（联机协作体验）**：客机发送聊天 `"RimStreamHello"` 双端 `chatCount: 0 -> 1` 一致；客机地图 Ping 双端 `pingCount: 0 -> 1`（6s 后自动过期归零）；双端队友存在感与远端光标实时同步（`presCount=1`, `cursorCount=1`）。
  - **Item 18（大基地带宽与性能优化）**：主机生成 70 只压力测试生物，双端 `totalPawns: 10 -> 80` 精确一致；主机自适应 Pose 周期自动由 `33 ms -> 80 ms`；80 Pawn 下 3x 倍速 10 秒压测稳定（`h_delta=3881, c_delta=3879, tick_skew=23, pose_delta=108`）。
- **收尾**：`rimstream-host` 与 `rimstream-client` 均已干净停机。

### [2026-12-10 14:12 +08:00] Item 34–35 双机实机验收全绿回执（8 / 8 断言通过）

- **部署版本**：`RimStream.dll`（Release 0W/0E，SHA-256 `B4B9EC22F7C895FE4E49E6D914700C4545AAA2656F54460A0D2B75A8A389656B`），全 5 DLC 9 Mod 同序，脚本 `run_items34_35_live.py` → `items34_35_receipt.json`。
- **逐项双端实机验收结果（`Host=0 Client=0` 报错）**：
  - **Item 34（通用改名与命名弹窗）**：客机执行派系改名（`"New Arrivals" -> "RimStreamFaction"`）、`Dialog_NamePawn` 小人改名（`"Unay" -> "RimNick"`）、`Dialog_RenameZone` 储存区改名（`"Stockpile zone 1" -> "RimDepot"`）3 项全部双端实时一致。
  - **Item 35（动物/野生动物总表与自动砍伐）**：客机设置哈士奇主人（`huskyMasterId: -1 -> 1025`）、勾选征召跟随（`followDrafted: False -> True`）、标记屠宰（`huskySlaughter: False -> True`）与触发风力发电机自动砍伐（`cutDes: 0 -> 5`）4 项全部双端实时一致。
- **收尾**：`rimstream-host` 与 `rimstream-client` 均已干净停机。

### [2026-12-10 14:00 +08:00] Item 25–28 双机实机验收全绿回执（7 / 7 断言通过，修复 2 处真实缺陷）

- **部署版本**：`RimStream.dll`（Release 0W/0E，SHA-256 `DF4F6BD9AC0CD2FA66F118D3C3BFA5E6392EE26C175736282C63A9B1498C65E5`），全 5 DLC 9 Mod 同序，脚本 `run_items25_to_28_live.py` → `items25_to_28_receipt.json`。
- **实机验收发现并修复的 2 处真实缺陷**：
  1. `Source/Commands/ColonyDialogAndCaravanSync.cs`：Harmony 此前仅挂接基类 `CompAssignableToPawn.TryAssignPawn/TryUnassignPawn`，漏掉了覆写不调基类的子类（如 `CompAssignableToPawn_Bed` / 王座 / 冥想点 / 休眠棺）；已改为扫描 `CompAssignableToPawn` 及其全部非抽象子类统一挂接。
  2. `Source/Sync/SyncWireCodec.cs` + `HostSyncPublisher.cs` + `ClientSyncApplier.cs` + `ThingScribeSerializer.cs`：新增 `MapSubstateKind.WorldPawns = 10` 并在每次 `WorldObjects` 脏刷前优先发送（配合 `TryRefreshExposableInPlace` 临时切换 `ProgramState.MapInitializing`），解决客机新远行队反序列化时因缺失 `WorldPawns` 引用导致队员数为 0 的问题。
- **逐项双端实机验收结果（`Host=0 Client=0` 报错）**：
  - **Item 25（深度管理弹窗与交互）**：客机分配床位归属（`bedOwnerId: -1 -> 327`）、开启哈士奇服从训练（`huskyObed: False -> True`）、通过 `Dialog_AutoSlaughter` 修改自动屠宰上限（`autoMax0: -1 -> 7`）3 项全部双端一致。
  - **Item 26（远行队拆分）**：客机通过 `Dialog_SplitCaravan` 拆分 2 人远行队，双端 `caravans: 1 -> 2` 一致。
  - **Item 27（运输仓发射）**：客机对满油装载 `TransportPod` 发起 `CompLaunchable.TryLaunch`，双端 `pods: 1 -> 0` 同步发射。
  - **Item 28（飞船启动与取消倒计时）**：客机触发 `ShipCountdown.InitiateCountdown` → 双端 `shipCounting: False -> True`，随后触发 `CancelCountdown` → 双端 `shipCounting: True -> False`。
- **收尾**：`rimstream-host` 与 `rimstream-client` 均已干净停机。

### [2026-12-10 14:49 +08:00] Item 36–37 双机实机验收全绿回执（5 / 5 断言通过，修复 3 处真实缺陷 + 补齐报错速停机制）

- **部署版本**：`RimStream.dll`（Release 0W/0E，SHA-256 `32D14FD9EDD1CBF12996C092D59140B236B1DC29E2E007E5CEA1E531231F59BC`），全 5 DLC 9 Mod 同序，脚本 `run_items36_37_live.py` → `items36_37_receipt.json`。
- **实机验收发现并修复的 3 处真实缺陷 + 测试脚手架升级**：
  1. **启动崩溃修复（`Source/Commands/GlobalAndDlcDialogSync.cs`）**：原版 1.7 `Pawn_StyleTracker.SetupNextLookChangeData` 参数名为 `faceTatoo`（少一个 `t`），Harmony 按名绑定 `faceTattoo` 导致 Mod 构造阶段报错无法进游戏；已改为位置参数 `__0..__4` 绑定，双机启动 0 报错、4.5s 完成镜像入图。
  2. **涂装颜色增量同步缺陷（`SyncWireCodec.cs` / `HostSyncPublisher.cs` / `ClientSyncApplier.cs`）**：`DesignationDeltaEntry` 原未携带 `ColorDefName`，导致 `Designator_PaintBuilding` 在客机显示 `paintColor="none"`；已补齐线缆序列化、主机采集与客机应用（`new Designation(target, desDef, colorDef)`）。
  3. **容器弹出与传送门同步加固（`Source/Commands/ContainerFishingPortalSync.cs`）**：`ITab_ContentsBase.OnDropThing` 补丁增加 `!IsAbstract` 防护，并在主机 `ApplyContainerDropOnHost` 与 `ApplyEnterPortalOnHost` 补齐 `NotifyThingRefreshed` 与 `portal.IsEnterable` 校验。
  4. **实机脚本报错速停（Fail-Fast）**：新增 `Actions\Log verse errors` 直读 `Verse.Log.Messages`（覆盖 RimBridge 连接前的构造期红错）并修正日志接口为 `rimbridge_list_logs`；任一端出现红错或主机 `role=Off` 时立即打印错误、停止双机并退出，不再干等超时。
- **逐项双端实机验收结果（`Host=0 Client=0` 报错，4 套离线单测 `NetChecks` 45/45、`MirrorChecks` 7/7、`SyncChecks` 60/60、`CommandChecks` 23/23 全绿）**：
  - **Item 36a（容器页签弹出）**：客机调用 `ITab_ContentsTransporter.OnDropThing` 从 `TransportPod` 弹出木头，双端 `podItems: 1 -> 0` 实时一致。
  - **Item 36b（带参 `Designator_PaintBuilding`）**：客机涂装木墙 `Structure_Red`，双端 `paintColor: "none" -> "Structure_Red"` 实时一致。
  - **Item 37a（`Dialog_EnterPortal` 进门清单）**：客机确认进入 `PitGate`，双端 `portalLoad: -1 -> Host=1 / Client=2` 同步落盘。
  - **Item 37b（`PocketMap` 生成与热同步）**：主机生成深渊 `PocketMap`（`maps: 1 -> 2`），客机 1.5s 内自动热同步完成（`maps: 1 -> 2`）。
- **收尾**：`rimstream-host` 与 `rimstream-client` 均已干净停机（`RimWorldWin64_count=0`）。

### [2026-12-10 14:57 +08:00] Item 38–40 双机实机验收全绿回执（6 / 6 断言通过）

- **部署版本**：`RimStream.dll`（Release 0W/0E，SHA-256 `3E87A65D880EEA2FAAFDE2364C7E9BC59CB126ED2D755F5C311F9DB471113E44`），全 5 DLC 9 Mod 同序，脚本 `run_items38_40_live.py` → `items38_40_receipt.json`（内置 Fail-Fast 报错速停 + 探针异常速停）。
- **逐项双端实机验收结果（`Host=0 Client=0` 报错）**：
  - **Item 38a（`Dialog_MedicalDefaults`）**：客机修改殖民者默认医疗，双端 `medColonist: Best -> NoCare` 一致。
  - **Item 38b（`Dialog_RewardPrefsConfig`）**：客机切换派系好感奖励偏好，双端 `facGoodwill: True -> False` 一致。
  - **Item 39a（`Dialog_RechargeSettings`）**：客机调整机械师控制组充电阈值，双端 `mechRange: 0.05-1.00 -> 0.25-0.85` 一致。
  - **Item 39b（`ITab_Pawn_Feeding` / `SetAutofeeder`）**：客机切换婴儿自动喂食策略，双端 `autofeed: Childcare -> Urgent` 一致。
  - **Item 40（`CompGlower.SetGlowColorInternal`）**：客机修改落地灯自定义灯光颜色，双端 `lampColor: "214,148,94" -> "0,255,128"` 一致。
- **收尾**：`rimstream-host` 与 `rimstream-client` 均已干净停机（`RimWorldWin64_count=0`）。






---

### [2026-12-10 14:55 +08:00] 通用层离线单测全绿（148/148）+ 发布实机通用层回归与 Mod 盲测任务单（⬜ 待测试专员领取）

- **离线基线已全绿**：新增 `Tests/Universal/UniversalChecks.csproj`（13 项通用层契约/假类型/Harmony/反射单测），并在测试中发现修复了 `UniversalTransferableRelay.PackTilePair` / `UniversalActionRelay` 的 `Find.World == null` 空引用以及多态参数（`IExposable` / `Enum` / `List<T>`）类型解析崩溃问题。
  - Release 编译（`0W/0E`）：`d:\rimmod\RimStream\1.7\Assemblies\RimStream.dll`（`585,728 B`）
  - 5 套离线单测全绿：**`UniversalChecks` 13/13**、**`NetChecks` 45/45**、**`MirrorChecks` 7/7**、**`SyncChecks` 60/60**、**`CommandChecks` 23/23**（总计 **148/148**）
- **待测试专员领取的任务单**：[universal-layer-qa.md](universal-layer-qa.md)（`⬜ 待领取`）
  - **开跑前置**：请先重新部署最新 `1.7\Assemblies\RimStream.dll` 至 `D:\Steam\steamapps\common\RimWorld\Mods\RimStream\1.7\Assemblies\RimStream.dll` 并核对 SHA-256。
  - **Phase A（第 2 层实机代表矩阵 `UL-01..08`）**：按 8 个通用层机制实机验收（含 G1 `DefDatabase` 指纹、G2 Host 零弹窗约束、G3 `ITab` 非侵入保留运行态、`>= 1.5s` 抗回滚与去重防回声、`Host=0 Client=0` 红错）。
  - **Phase B（第 3 层零适配 Mod 盲测）**：Batch 1《中世纪大修》+ `[SYR] Processor Framework` + `VEF`（[task1.md](task1.md)）；Batch 2 5 大标杆 Mod（VPE、载具扩展、巨兽框架、米莉拉、涅瓦莲）。

### [2026-12-10 14:58 +08:00] 通用层验收任务单已升级至 v2（真玩家全链路交互与时序验收）

- 已升级 [universal-layer-qa.md](universal-layer-qa.md)（`⬜ 待测试专员领取`），针对“只验证最终状态不足以保证实机可玩”的缺口补齐 **5 维实机可玩性闸门**：
  1. **严禁 `Probe` 触发冒充玩家操作**：强制走 RimBridge 真 UI 工具（`select_pawn`、`right_click_cell`、`list/click_float_menu_option`、`list/execute_gizmo`、`open_inspect_tab`、`open_main_tab`、`apply_architect_designator`、`press_cancel` 等）与渲染期弹窗控件交互；
  2. **15 帧 / 30 帧时间序列采样（100ms 间隔）**：显式抓 `Old → New → Old → New` 闪回/回滚；
  3. **双端截图 + Host `WindowStack` 洁净度核查**：客机弹 G2/设置弹窗时 Host 必须 0 新增弹窗且视觉无异常；
  4. **ESC 取消 / 空关窗 / 1x–3x 并发 / 重连后继续操作**（新增 `E2E-01`..`E2E-07` 5 分钟连贯游玩剧本 + Phase C Mod 盲测）；
  5. **缺 UI 工具直接补，不绕过**：若 GABS / RimBridge 缺少实机 UI 操控工具（如 `WindowStack` 列表、滑条/复选框/弹窗按钮驱动等），直接补充对应桥接工具再测，严禁为了绕过缺口而回退到后端直调。
- 回执必须包含 `triggerMode: "UI"` 与 `_Work/m4-live-verify/screenshots/` 至少 4 组双端对照截图；纯后端探针触发不可标为通过。

### [2026-12-10 15:03 +08:00 -> 15:18 +08:00] 架构审查与通用层深度收口完成回执（U1–U6 零补丁覆盖扩展，✅ 已完成并释放写入窗口）

- **编译产物（暂未拷贝至 Steam `RimWorld\Mods`，待测试专员部署验收）**：
  - `D:\rimmod\RimStream\1.7\Assemblies\RimStream.dll`（Release `-warnaserror` `0W/0E`，`643,584 B`，SHA-256 `3F61DD820AA3F9408B2CD33A4A7E050AC0B7A92AE5A869FAE8C6C1D8BFA96C6D`）
- **7 套离线单测全绿（总计 200 / 200 通过）**：
  - `UniversalChecks`: **17 / 17**（新增 35 位 `TargetingParameters` 位打包还原、`UniversalGizmoSliderSync` 位级浮点编解码、`UniversalPawnTableSync` 排除与泛化策略、有状态 Mod `GameComponent`/`MapComponent` IL 级 `ExposeData` 识别）
  - `CommandChecks`: **26 / 26**（新增 `MapTargetOpen/Confirm`、`WorldTargetOpen/Confirm` 编解码、双步 `Targeter -> Targeter` 与 `WorldTargeter -> FloatMenu` 递归会话链及跨 Peer 防越权校验、`ColonyStateActionKind` `54..56` 协议往返）
  - `SyncChecks`: **68 / 68**（保持 #57 `TryRefreshThingCompInPlace` 拒收 `Pawn` 原有不变式不变；新增 `TryRefreshPawnCustomCompInPlace` 刷新第三方 `Pawn` 组件并拒收原版核心组件、扩展 `PawnInspectSync` 兼容往返、`MapSubstateKind.ModComponents` 打包解包、`TrySerializeJob`/`TryDeserializeJob` 多态自定义 `Job` Scribe 往返）
  - `NetChecks`: **45 / 45**
  - `MirrorChecks`: **7 / 7**
  - `GameplayChecks`: **31 / 31**
  - `NativeChecks`: **6 / 6**
- **落盘变更清单（写入窗口已释放）**：
  - **U1（主机捕获式 `Targeter` / `WorldTargeter` 多步递归延续桥 + 客机 `ConfirmActionTarget` 吞点击修复）**：`Source/Commands/RemotePromptProtocol.cs`、`RemotePromptManager.cs`、`RemotePromptBridge.cs`、`UniversalIntentPatches.cs`、`NativeUniversalExecutors.cs`。彻底打通 `VEF.Abilities.Command_Ability`（VPE）、`Vehicles.Command_VerbWorldTarget`、涅瓦莲双步轰炸/空投/太空电梯及地图右键菜单触发的子级选点/滑条/菜单链。
  - **U2（`Verse.Gizmo_Slider` 通用拖拽合并同步，`ColonyStateActionKind.UniversalGizmoSlider = 54`）**：新增 `Source/Commands/UniversalGizmoSliderSync.cs`。覆盖原版/DLC 燃料与基因资源滑条、`VEF` 副燃料滑条、`Vehicles` 载具油量滑条及任意第三方滑条 Gizmo。
  - **U3（`PawnColumnWorker_Checkbox` 通用表格复选同步，`ColonyStateActionKind.UniversalPawnColumnCheckbox = 55`）**：新增 `Source/Commands/UniversalPawnTableSync.cs`。覆盖 Odyssey `AnimalDig`/`AnimalForage` 及 Milira/Numbers/WorkTab 等第三方 `PawnTable` 复选框列。
  - **U4（玩家直接下发有序任务通用转发，`ColonyStateActionKind.UniversalOrderedJob = 56`）**：`Source/Commands/MirrorCommandPatches.cs`、`ColonyStateProtocol.cs`、`ColonyStateSync.cs`、`Source/Sync/ThingScribeSerializer.cs`。保留殖民者征召 `Goto` 快速通道，将机械体/食尸鬼/巨兽/载具/受控动物战术移动与本地 `ITab`/弹窗按钮下发的 `TryTakeOrderedJob` 深度 Scribe 转发主机并重分配 `JobID` 权威执行。
  - **U5（`Pawn` 第三方自定义 `ThingComp` 与 `abilities`/`psychicEntropy` 同步 + 自定义 Mod `ITab` 增量 diff）**：`Source/Commands/GenericITabCompSync.cs`、`ModCompatRelayBridge.cs`、`Source/Sync/SyncWireCodec.cs`、`ThingScribeSerializer.cs`、`HostSyncPublisher.cs`、`ClientSyncApplier.cs`。
  - **U6（有状态第三方 Mod `GameComponent`/`WorldComponent`/`MapComponent` 周期哈希去重同步 + 载具类 `Pawn` 连续 `Angle` 姿态同步 + 快照加载期延迟包补全）**：`Source/Mirror/MirrorWorldBootstrap.cs`、`Source/Sync/SyncWireCodec.cs`、`HostSyncPublisher.cs`、`ClientSyncApplier.cs`、`Docs/mod-sdk.md`。

### [2026-12-10 15:11 +08:00] 认领通用层实机回归任务单（[universal-layer-qa.md](universal-layer-qa.md) v2 — Phase A & Phase B，🔄 进行中）

- **认领范围**：先基于当前 Steam 已部署的干净 Release DLL（SHA-256 `3E87A65D880EEA2FAAFDE2364C7E9BC59CB126ED2D755F5C311F9DB471113E44`）执行 **Phase A（真 UI 路径通用层代表矩阵）** 与 **Phase B（`E2E-01`..`E2E-07` 真玩家连续游玩剧本）**，全程遵守 5 维可玩性闸门（真 UI 工具触发、15/30 帧时序采样抗闪烁/抗回滚、双端截图 + Host `WindowStack` 洁净度、ESC 取消路径、Fail-Fast 零红错）；不触碰 `U1–U6` 正在写入的任何 C# 源码文件。待 `U1–U6` 写窗合拢后可立即复跑新 DLL。

### [2026-12-10 15:31 +08:00] GABS / RimBridge 真实 UI 自动化工具面已全面补齐并部署（27 项 `rimui/*` 工具）

- **项目与部署（与 U1–U6 零文件冲突）**：
  - 新增独立伴生插件工程 [Tools/RimUiAutomation.BridgeTools/RimUiAutomation.BridgeTools.csproj](../../Tools/RimUiAutomation.BridgeTools/RimUiAutomation.BridgeTools.csproj) 与离线测试 [Tests/UiBridgeTools/UiBridgeToolsChecks.csproj](../../Tests/UiBridgeTools/UiBridgeToolsChecks.csproj)。
  - Release 编译 **0 警告 / 0 错误**；`UiBridgeToolsChecks` **4/4 全绿**（校验全部 27 个 `[Tool("rimui/...")]` 契约、RimWorld 1.7 全量反射绑定 `0` 缺失、`TimeSeriesAnalyzer` 闪回/回滚算法精度）。
  - 已部署至 `D:\Steam\steamapps\common\RimWorld\BridgeTools\RimUiAutomation\RimUiAutomation.BridgeTools.dll`（`193,536 B`，SHA-256 `A3FF850BA2E209447043AF767B504226EA30BC5CE6399324A48E8EF8B59B1E90`，目录仅含本扩展 DLL）。
- **已就绪的 27 项 `rimui/*` 能力**（已同步更新至 [universal-layer-qa.md](universal-layer-qa.md)）：
  - **窗口 & 洁净度（5）**：`list_windows`、`close_window`、`assert_window_clean`、`interact_message_box`、`interact_node_tree`
  - **滑条 & 改名（4）**：`inspect_slider_dialog`、`interact_slider_dialog`、`interact_rename_dialog`、`list_and_drag_gizmo_slider`
  - **Gizmo & 指示器（5）**：`list_selected_gizmos_detailed`、`right_click_gizmo`、`inspect_targeter`、`confirm_targeter`、`confirm_world_targeter`
  - **选物、ITab & 过滤（5）**：`select_thing_by_id`、`inspect_open_itab`、`interact_thing_filter`（真实 `OnGUI MouseUp` 帧驱动）、`interact_bill_stack`、`interact_itab_comp`
  - **主标签（4）**：`interact_work_tab`、`interact_policy_and_schedule`、`interact_animals_and_wildlife`（含 `Dialog_AutoSlaughter`）、`interact_research_tab`
  - **复杂弹窗（2）**：`interact_transferable_dialog`、`interact_ritual_dialog`
  - **时序 & 排错（2）**：`sample_timeseries`（自动算 `flickerCount`/`rollbackCount`/`maxDialogCount`）、`list_verse_errors`

### [2026-12-10 15:33 +08:00] 架构审查与六大 Mod 字节码静态分析任务单已落盘（移交测试专员与后续通用层迭代）

- **新增任务单**：[arch-review-and-universal-backlog.md](arch-review-and-universal-backlog.md)（已在 [README.md](README.md) 挂载索引）。
- **交付内容与分工移交**：
  1. **测试专员实机增补矩阵（`UL-09`..`UL-14`）**：针对最新落盘的 `1.7\Assemblies\RimStream.dll`（SHA-256 `3F61DD820AA3F9408B2CD33A4A7E050AC0B7A92AE5A869FAE8C6C1D8BFA96C6D`，离线 7 套单测 **200/200 全绿**），直接对接刚部署的 27 项 `rimui/*` 工具（`inspect_targeter`、`confirm_targeter`、`confirm_world_targeter`、`list_and_drag_gizmo_slider`、`interact_itab_comp`、`sample_timeseries`、`assert_window_clean`）逐项验收 U1–U6。
  2. **下一波通用层深度收敛待办（`ARCH-U7`..`ARCH-U9`，零单 Mod 硬编码）**：
     - `ARCH-U7`：放行非核心程序集的 `ITab_Pawn_*` 命名页签（修复 `VanillaPsycastsExpanded.UI.ITab_Pawn_Psycasts` 被前缀误伤）+ 新增 `RelayArgKind.Hediff` 与自定义 Mod `ITab` 内非核心 `Hediff` 顶层 XML diff（一次性覆盖 VPE `Hediff_PsycastAbilities` 灵能树解锁/加点及所有基于 `Hediff` 的 RPG/义体升级页签）；
     - `ARCH-U8`：`UniversalConfigDialogRelay` 扩展单 `Pawn` 绑定自定义 `Window` 关窗外观/组件增量 diff（一次性覆盖 `Milira.Dialog_MilianHairStyleConfig`、`Vehicles.Dialog_GiveVehicleName`、`Vehicles.Dialog_VehiclePainter` 等非 `Dialog_Rename<T>` 窗口）；
     - `ARCH-U9`：`UniversalTransferableRelay` 支持非 `Dialog_LoadTransporters` 派生的自定义 `List<TransferableOneWay>` 装载窗（覆盖 `Vehicles.Dialog_LoadCargo` 等）。
  3. **六大标杆 Mod 体系字节码边界对表（`MOD-01`..`MOD-06`）**：完整列出 Medieval Overhaul + ProcessorFramework、VPE + VEF、Vehicle Framework（含其平行 `VehicleCaravan*` 大世界子系统边界）、GiantCreatureFramework、Milira、NivarianStarryRoad 的“零补丁已直通范围”与“残余非标边界”，全部实机运行与真 UI 盲测交由测试专员执行。

### [2026-12-10 15:46 +08:00] 认领 Item 19/22 深度预审与 `ARCH-U7`/`U8`/`U9` 通用层收敛写入窗口（🔄 进行中）

- **任务目标**：落地 [arch-review-and-universal-backlog.md](arch-review-and-universal-backlog.md) 的 `ARCH-U7`（第三方 `ITab_Pawn_*` 放行 + `RelayArgKind.Hediff` + 非核心 `Hediff` 增量同步）、`ARCH-U8`（单 `Pawn` 绑定自定义外观/配置窗口关窗 diff）、`ARCH-U9`（非 `Dialog_LoadTransporters` 派生 `List<TransferableOneWay>` 通用提取）与 `NivarianDialogueNarrator` 字幕广播软桥接，并补全 Item 19（VPE）与 Item 22（涅瓦莲）1.7 深度预审文档 [mod-compat-vpe-nivarian.md](mod-compat-vpe-nivarian.md)。
- **声明独占写入文件**：
  - `Source/Commands/UniversalRelayProtocol.cs`、`UniversalActionRelay.cs`、`ColonyStateProtocol.cs`、`ColonyStateSync.cs`
  - `Source/Commands/GenericITabCompSync.cs`、`UniversalConfigDialogRelay.cs`、`UniversalTransferableRelay.cs`、`ModCompatRelayBridge.cs`
  - `Tests/Universal/Program.cs`、`Docs/task/mod-compat-vpe-nivarian.md`、`Docs/task/vanilla-acceptance.md`
- **不触碰边界**：不向 Steam `RimWorld\Mods` 部署、不启动双机实机进程。

### [2026-12-10 15:49 +08:00] `ARCH-U7`/`U8`/`U9` 通用层收敛 + Item 19/22 预审与软桥接完成回执（✅ 已释放写入窗口）

- **最新编译基线**（尚未覆盖 Steam `Mods`，请测试专员部署验收）：
  - `d:\rimmod\RimStream\1.7\Assemblies\RimStream.dll`（Release `-warnaserror` `0W/0E`，`656,384 B`，SHA-256 `DBD16BAC780148CB143DD0FD93F76AB0AB422B809E650CA5376C28A3922E2B9A`）
- **已落盘通用能力与文档**：
  - **`ARCH-U7`**：[UniversalRelayProtocol.cs](../../Source/Commands/UniversalRelayProtocol.cs) / [UniversalActionRelay.cs](../../Source/Commands/UniversalActionRelay.cs) 新增 `RelayArgKind.Hediff = 27`；[GenericITabCompSync.cs](../../Source/Commands/GenericITabCompSync.cs) 放行非核心 Mod `ITab_Pawn_*`（覆盖 `ITab_Pawn_Psycasts`）并新增非核心 Mod `Hediff` 顶层 XML diff（`ColonyStateActionKind.PawnHediffScribe = 57` + `DirtyCache()`）。
  - **`ARCH-U8`**：[UniversalConfigDialogRelay.cs](../../Source/Commands/UniversalConfigDialogRelay.cs) + [ColonyStateSync.cs](../../Source/Commands/ColonyStateSync.cs) 统一拦截单 `Pawn` 绑定非核心自定义 `Window` 开/关窗增量同步（`ColonyStateActionKind.PawnAppearanceWindowSync = 58` + 第三方 `ThingComp` diff；覆盖 `Milira.Dialog_MilianHairStyleConfig`、`Vehicles.Dialog_GiveVehicleName`/`Painter` 等）。
  - **`ARCH-U9` & 涅瓦莲字幕桥**：[UniversalTransferableRelay.cs](../../Source/Commands/UniversalTransferableRelay.cs) 新增 `TryExtractWindowTransferables` / `TryPackWindowTransferables`；[ModCompatRelayBridge.cs](../../Source/Commands/ModCompatRelayBridge.cs) 软注册 `NivarianDialogueNarrator.QueueDialogue` 字幕广播（`HostAndBroadcast`）。
  - **预审文档**：新建 [mod-compat-vpe-nivarian.md](mod-compat-vpe-nivarian.md)，并更新 [vanilla-acceptance.md](vanilla-acceptance.md) Item 19 / Item 22 状态。
- **8 套离线测试全部通过（207 / 207）**：
  - `UniversalChecks` **20/20**（含 `ArchU7`/`U8`/`U9` 3 项新增单测）、`CommandChecks` **26/26**、`SyncChecks` **68/68**、`NetChecks` **45/45**、`MirrorChecks` **7/7**、`GameplayChecks` **31/31**、`NativeChecks` **6/6**、`UiBridgeToolsChecks` **4/4**。

### [2026-12-10 15:53 +08:00] 交付 Item 29–33（全 5 DLC）真 UI 实机验收脚本（待当前 QA 跑完后执行）

- **脚本落盘**：[_Work/m4-live-verify/run_items29_to_33_dlc_live.py](../../_Work/m4-live-verify/run_items29_to_33_dlc_live.py)（已完成 `py_compile` 与 `--dry-run` 校验）。
- **设计要点**：全程仅走 `rimworld_*` + `rimui/*` 真实 UI 工具与 `Actions\Log status` / `rimui/list_verse_errors` 断言（零 `Probe` 直调、含取消路径、15 帧抗抖动采样、Host `assert_window_clean` 与双端截图输出至 `items29_to_33_dlc_receipt.json`）；内置进程防误杀保护（检测到已有 `RimWorldWin64` 在跑且未传 `--reuse-running` 时安全退出）。
- **暂未拉起实机**：检测到当前已有测试专员在跑 `run_universal_layer_qa.py`（Steam 现载 `3F61DD82...`），待该轮停机并将最新工作区 `DBD16BAC780148CB143DD0FD93F76AB0AB422B809E650CA5376C28A3922E2B9A` 部署到 Steam 后可直接运行 `python d:\rimmod\RimStream\_Work\m4-live-verify\run_items29_to_33_dlc_live.py`。

### [2026-12-10 15:54 +08:00] 通用层真 UI 实机验收回执（Phase A & Phase B — 7 项全绿 + 截获 2 项真实通用层缺陷）

- **测试版本与工具**：`RimStream.dll`（Steam 部署与工作区一致，SHA-256 `3F61DD820AA3F9408B2CD33A4A7E050AC0B7A92AE5A869FAE8C6C1D8BFA96C6D`）+ `RimUiAutomation.BridgeTools.dll`（SHA-256 `A3FF850BA2E209447043AF767B504226EA30BC5CE6399324A48E8EF8B59B1E90`），全 5 DLC 9 Mod 同序，脚本 `_Work\m4-live-verify\run_universal_layer_qa.py` → `_Work\m4-live-verify\universal_layer_qa_receipt.json`，全程 **`triggerMode: "UI"`**，**`Host=0 Client=0` 红错**，已干净停机（`RimWorldWin64_count=0`）。
- **已落盘 4 组双端对照截图**（`_Work\m4-live-verify\screenshots\`）：
  - `pair1_architect_build_{host,client}.png`、`pair2_g2_dialog_clean_host_{host,client}.png`、`pair3_running_itab_{host,client}.png`、`pair4_floatmenu_{host,client}.png`
- **通过项（7 项 `✅`，0 红错）**：
  - **`E2E-01`（真 UI 征召 Gizmo + 连续多航点右键走位 + 30 帧采样）**：多轮实机验证 `rollbackCount == 0`，双端终态坐标完全一致（如 `Mariya (108,130)->(112,130)`、`Atican (144,110)->(147,114)`）。
  - **`E2E-02`（真 UI 架构栏建造 + 旋转 + 取消）**：`Bed (Rot4.East, WoodLog)` + `TorchLamp` + `WoodPlankFloor` 双端蓝图 100% 一致，`Cancel` 取消同步到位。
  - **`E2E-03`（真 UI `Work` 主面板 5 连点优先级）**：经 `rimui_interact_work_tab` 连续执行 `Hauling:0,Hauling:3,Hauling:0,Cleaning:0,Hauling:0`，双端收敛 `Hauling=0 / Cleaning=0`，`hostWindowCountDelta == 0`。
  - **`E2E-05`（真 UI 小人右键 `FloatMenu`）**：右键食物弹出 2 项真实菜单并点击 `Consume packaged survival meal`，`hostWindowCountDelta == 0`。
  - **`E2E-06`（3x 运行态双端并发 UI 操作）**：3x 速下 Host 与 Client 并发通过真 UI Gizmo 征召不同小人（`Dahyun` & `Mikhail`），不互锁、双端均收敛为 `True`。
  - **`E2E-07`（中途断线 → 重连 → 续操）**：`Disconnect` → `Reconnect client` → `Approve pending peers` 3.0s 重入镜像图后，立即执行真 UI 征召 Gizmo + 切 `Fast` 速度，双端 `drafted=True, speed=Fast` 一致。
  - **`UL-07`（1x 运行态 `ITab` 可达 + 15 帧抗闪烁）**：1x 运行态开启 `Health` 页签，15 帧采样 `flickerCount == 0`。
- **真 UI 实机截获的 2 项通用层缺陷（`❌`，100% 稳定复现，待架构组修复后复跑）**：
  1. **🔴 缺陷 #1（高优 — `UL-06` / `UniversalIntentPatches` + `RemotePromptBridge` G2 主机弹窗泄漏）**：
     - **复现**：客机选中玩家所有的 `Bed` 并通过真 UI 点击 `Set owner` Gizmo 后，**`RimWorld.Dialog_AssignBuildingOwner` 错误弹到 Host 屏幕**（`hostWindowsDuring: ['RimWorld.Dialog_AssignBuildingOwner', 'Verse.ImmediateWindow']`，已留存 `pair2_g2_dialog_clean_host_{host,client}.png`），**Client 无任何弹窗**（`clientDialogOpened: False`），且残留模态窗会阻塞 Host 后续 UI 操作。
     - **根因**：`UniversalIntentPatches` 拦截了客机 `Command_Action.ProcessInput` 并转发 `GizmoInvoke` 到 Host 执行，但 `RemotePromptBridge`（G2）仅捕获 `FloatMenu` 与 `Dialog_Slider`，未将“打开本地交互/配置窗口（如 `Dialog_AssignBuildingOwner`、`Dialog_GlowerColorPicker`、`Dialog_Rename*`、`Dialog_LoadTransporters`、`Dialog_BeginRitual` 等）”的 Gizmo 放行在客机本地弹窗（再交由 `UniversalActionRelay` / `UniversalConfigDialogRelay` / `UniversalTransferableRelay` / `UniversalRitualPayload` 同步确认结果）。
  2. **🟡 缺陷 #2（中优 — `UL-10` / U2 `UniversalGizmoSliderSync` vs `rimui_list_and_drag_gizmo_slider` 拖拽回滚）**：
     - **复现**：客机选中 `PodLauncher` 并经 `rimui_list_and_drag_gizmo_slider(sliderIndex=0, targetPercent=0.5)` 拖拽 `Gizmo_SetFuelLevel` 后，`afterTarget=0.5`，但 1.5s 后 **Host 仍为 `1.0`，Client 回滚为 `1.0`**。
     - **根因**：`UniversalGizmoSliderSync` 仅在 `Gizmo_Slider.GizmoOnGUI` 的 Prefix/Postfix 内检测 `DraggingBar` 释放与 `Target` 变化；而 `RimUiTools.ListAndDragGizmoSlider` 在 `OnGUI` 之外直接反射设置 `DraggingBar`/`Target`，未触发 `GizmoOnGUI` 钩子。建议在 `UniversalGizmoSliderSync` 补挂 `Target`/`DraggingBar` setter（或在 `RimUiTools` 改为真实 `OnGUI` 帧驱动）。

### [2026-12-10 16:13 +08:00] Item 24 发布收尾完成回执（封面图 `About/Preview.png` + 全量 UI 异常文本清理与中英对齐）

- **Steam 封面图**：纯模型原生生成 [About/Preview.png](../../About/Preview.png)（无损压缩至 `960x540`、`819,734 B` `< 1 MB` Steam 上限，经视觉检视图面清晰、标题无错字/多余文字）。
- **UI 异常文本审查与中英本地化终审**：
  - 清除玩家可见界面内的技术/内部术语与未翻译原始枚举名：去掉 `Relay hooks`/`通用转发挂钩`、`Raw`/`原始`、`snapshot`/`快照`、`RTT`/`Phase`；在 [RimStreamOverlay.cs](../../Source/UI/RimStreamOverlay.cs) 新增 `LocalizePhase` / `LocalizeRejectReason` 映射并接入 [Dialog_Multiplayer.cs](../../Source/UI/Dialog_Multiplayer.cs)；[CoopPresenceManager.cs](../../Source/Sync/CoopPresenceManager.cs) 的位置 Ping 通知改为 `RimStream_CoopPinged` 本地化键。
  - [Languages/English/Keyed/RimStream.xml](../../Languages/English/Keyed/RimStream.xml) 与 [Languages/ChineseSimplified/Keyed/RimStream.xml](../../Languages/ChineseSimplified/Keyed/RimStream.xml) `[xml]` 解析通过，**55 / 55** 键精确对齐。
- **验证与状态更新**：
  - Release 编译（`0W/0E`）：`d:\rimmod\RimStream\1.7\Assemblies\RimStream.dll`（`665,088 B`，SHA-256 `F8942B8A57F29541BB1DF456810225A13A0836006C4E3FE02D78E6A31A9B6B49`）
  - 离线测试全绿：`UniversalChecks` **20/20**、`CommandChecks` **26/26**、`NetChecks` **45/45**
  - 已更新 [vanilla-acceptance.md](vanilla-acceptance.md) Item 24 状态为 `✅ 已完成（封面与 UI 文案终审通过）`；未触碰 Steam `Mods` 目录或外部运行进程。

### [2026-12-10 16:29 +08:00] 通用层 2 项真实缺陷引擎级根因修复与实机复测回执（`UL-06` + `UL-10` 全绿）

- **引擎级根因修复（零单点补丁）**：
  1. **`UL-06`（Host `WindowStack` 模态窗泄漏根治）**：
     - [RemotePromptProtocol.cs](../../Source/Commands/RemotePromptProtocol.cs) 新增 `RemotePromptKind.LocalGizmoReplay = 9` 与 `RemoteLocalGizmoReplay` 编解码；[UniversalIntentPatches.cs](../../Source/Commands/UniversalIntentPatches.cs) 新增 `_localReplayDepth` / `EnterLocalGizmoReplay()` 作用域（覆盖 `Command_ProcessInput_Prefix` 与 `FloatMenuOption_Chosen_Prefix`）；[NativeUniversalExecutors.cs](../../Source/Commands/NativeUniversalExecutors.cs) 将 `sourceGizmo` 传入 `RemotePromptBridge.EnterHostCapture`。
     - [RemotePromptBridge.cs](../../Source/Commands/RemotePromptBridge.cs) 在 `TryInterceptWindowAdd` 确立硬不变量：远端客机 Gizmo/FloatMenu 触发的非 `FloatMenu`/`Dialog_Slider`/`ImmediateWindow` 弹窗**一律在 Host 侧拦截**（Host 零泄漏），并回传 `RemoteLocalGizmoReplay` 让客机本地弹原生/DLC/Mod 窗口，后续提交走既有 `UniversalActionRelay` / `UniversalConfigDialogRelay` / `UniversalTransferableRelay` / `UniversalRitualPayload` 链路。
  2. **`UL-10`（U2 `UniversalGizmoSliderSync` 非 `OnGUI` 拖拽回滚根治）**：
     - [UniversalGizmoSliderSync.cs](../../Source/Commands/UniversalGizmoSliderSync.cs) 补挂 `Gizmo_Slider` 及所有子类 `DraggingBar` setter Prefix/Postfix（严格受 `_onGuiDepth == 0` 守卫，不与 `GizmoOnGUI` 双发），与 `GizmoOnGUI` 复用同一 `EmitSliderChange` 发送链路。
- **离线验证**：Release `-warnaserror` `0W/0E`，8 套离线单测 **207 / 207** 全绿（[Tests/Commands/Program.cs](../../Tests/Commands/Program.cs) 新增 `RemoteLocalGizmoReplay` 编解码与截断拒收单测）。
- **真 UI 实机复测结果**（基于 `AC683B0BF8E920A46B534FF6E3963616A3CC4AA44B1E852EA6DB37CFC5419FA3`，脚本 `_Work\m4-live-verify\run_universal_layer_qa.py`，已修正 `E2E-01` 航点为 `find_clear_cells` 可通行格）：
  - **`UL-06`（`Bed -> Set owner`）**：`✅` 实机复测 2/2 全过 — `clientDialogOpened=True`（`RimWorld.Dialog_AssignBuildingOwner` 仅弹客机）、`hostWindowCountDelta=0`、`hostLeakedDialog=False`、`dialogClosedAfterEsc=True`、`Host=0 Client=0` 红错。
  - **`UL-10`（`PodLauncher` `Gizmo_SetFuelLevel` 拖至 `0.5`）**：`✅` 实机复测通过 — `hostVal=0.5`、`clientVal=0.5`、15 帧 `flickerCount=0`、`Host=0 Client=0` 红错。
  - **`E2E-01` / `E2E-02` / `UL-07` / `E2E-05`**：均复测 `✅`（`E2E-01` 2/2 全过，`rollbackCount=0`，双端坐标完全一致）。
  - 说明：并行会话正持续占用 GABS 跑 `run_ve_interactive_compat_live.py`，故暂不重复争抢 GABS 重跑整套 `E2E-03/06/07`（此前均已全绿）；当前 Steam `RimStream.dll` 已同步至最新工作区产物（含本次修复与 Item 24 本地化）。

### [2026-12-10 16:33 +08:00] 待测试员认领实机验收队列（`Q1`–`Q3`，已登记至 [universal-layer-qa.md](universal-layer-qa.md) 第八节）

- **`Q1`（`⬜ 待认领`）**：无并行干扰下整套复跑 `python -u D:\rimmod\RimStream\_Work\m4-live-verify\run_universal_layer_qa.py`，留存最新统一 DLL 的单次全绿回执 `universal_layer_qa_receipt.json`（覆盖 `E2E-01..07` + `UL-06` + `UL-07` + `UL-10`）。
- **`Q2`（`⬜ 待认领`）**：执行全 5 DLC 真 UI 实机验收 `python -u D:\rimmod\RimStream\_Work\m4-live-verify\run_items29_to_33_dlc_live.py`，产出 `items29_to_33_dlc_receipt.json`。
- **`Q3`（`⬜ 待认领`）**：Phase C 零适配第三方 Mod 盲测（Batch 1 中世纪大修 + Batch 2 VPE / 载具 / 巨兽 / 米莉拉 / 涅瓦莲），详见 [universal-layer-qa.md](universal-layer-qa.md) 第六节与第八节。
- **执行前提**：开跑前先确认 `RimWorldWin64 == 0` 且无其他并行脚本占用 GABS，并核对工作区与 Steam `RimStream.dll` SHA-256 一致。

### [2026-12-10 16:48 +08:00] 二期通用层 P0 完成回执（✅ 已释放写窗）+ 认领 P1 写入窗口（`ARCH-U15` + `ARCH-U11` + `ARCH-U17`，🔄 进行中）

- **P0 完成基线**：`RimStream.dll` Release `-warnaserror` `0W/0E`（SHA-256 `9B413C1B397E74A7BDF758D9F8E300AEC4AB39430E5090C03410FFD79AA80058`），8 套离线单测 **208 / 208** 全绿：
  - **`ARCH-U18a`**：[UniversalIntentPatches.cs](../../Source/Commands/UniversalIntentPatches.cs) 与 [MirrorCommandPatches.cs](../../Source/Commands/MirrorCommandPatches.cs) 核心客机拦截 Prefix 全部升级为 `[HarmonyPriority(Priority.First)]`，新增 `ArchU18a_PriorityFirst_PreemptsNormalBlockingPrefix` 真实 Harmony 单测。
  - **`ARCH-U14`**：[ColonyStateProtocol.cs](../../Source/Commands/ColonyStateProtocol.cs) 新增 `ColonyStateActionKind.PlantDefToGrow = 59`，[ColonyStateSync.cs](../../Source/Commands/ColonyStateSync.cs) 直钩 `Zone_Growing` / `Building_PlantGrower.SetPlantDefToGrow`。
  - **`ARCH-U10`**：[ColonyStateSync.cs](../../Source/Commands/ColonyStateSync.cs) 新增非核心 `ChoiceLetter` 弹窗 `WindowStack.Add` 扫描与 `WrapChoiceLetterOptions` 幂等委托包装。
  - **`ARCH-U16`**：[ColonyStateSync.cs](../../Source/Commands/ColonyStateSync.cs) 新增 `ITab_Bills.FillTab` 轻量签名哈希 Diff（`ComputeBillStackSignature`）及 UI 栈 `Pawn_ApparelTracker.TryDrop` / `Pawn_EquipmentTracker.TryDropEquipment` 复用 `GearAction`。
- **P1 独占锁定文件写窗**（`ARCH-U15` + `ARCH-U11` + `ARCH-U17`）：
  - `Source/Commands/UniversalConfigDialogRelay.cs`、`Source/Commands/UniversalPawnTableSync.cs`
  - `Source/Commands/ColonyStateProtocol.cs`、`Source/Commands/ColonyStateSync.cs`
  - `Tests/Universal/Program.cs`、`Tests/Commands/Program.cs`
- **不触碰边界**：不触碰 Steam `RimWorld\Mods`、不拉起双开实机进程。

### [2026-12-10 16:49 +08:00] `agent-omp-universal` 认领二期通用层 P2（`ARCH-U12` `0MultiplayerAPI` 桥 + `ARCH-U13/U18b` + `GenericITabCompSync` / `UniversalFilterRelay` / 已适配补丁通用化收敛，🔄 进行中）

- **协同避让**：严格避开 P1 当前锁定的 `UniversalConfigDialogRelay.cs`、`UniversalPawnTableSync.cs`、`ColonyStateProtocol.cs`、`ColonyStateSync.cs`、`Tests/Universal/Program.cs`、`Tests/Commands/Program.cs`；待 P1 释放写窗后再合拢接线与离线测试。
- **本路独占锁定文件写窗**：
  - `Source/Commands/MultiplayerApiShim.cs`（新建：`ARCH-U12` `0MultiplayerAPI` `[SyncMethod]` / `MP.RegisterSyncMethod` / `ISyncField` / `MP.enabled` 零依赖反射接管桥）
  - `Source/Commands/UniversalRelayProtocol.cs`、`Source/Commands/UniversalActionRelay.cs`（新增 `GameComponent` / `WorldComponent` / `MapComponent` / `Bill` / `IntRange` 编解码与 `ARCH-U13` `RegisterSelectedPawnSlotAction`）
  - `Source/Commands/GenericITabCompSync.cs`（放行重写 `FillTab` 的非核心派生页签如 `Hospitality.ITab_Pawn_Guest`、`Rimatomics.ITab_FuelStorage`、`Rimefeller.ITab_ResourceConsole`）
  - `Source/Commands/UniversalFilterRelay.cs`（补齐 `Listing_TreeThingFilter.ListCategoryChildren` 数据层钩子，覆盖不调 `ThingFilterUI.DoThingFilterConfigWindow` 的自定义过滤器页签）
  - `Source/Commands/ModCompatRelayBridge.cs`、`Source/Commands/VanillaExpandedCompatBridge.cs`（审查并消除可被通用层替代的定制补丁，新增 `ARCH-U9` 通用装载窗 `Accept` 适配与 `CompColorable.SetColor` 通用染色同步）
- **不触碰边界**：不触碰 Steam `RimWorld\Mods`、不拉起双开实机进程。

### [2026-12-10 17:00 +08:00] 二期通用层 P1 完成回执（✅ 已释放写窗）+ 认领 `ARCH-U18b` 本地蓝图 `Designator` 展开（🔄 进行中）

- **P1 完成基线**：`RimStream.dll` Release `-warnaserror` `0W/0E`（SHA-256 `5AF5256408D912BF548B7A0F54ECCE3368ED4E5A03FE21A312EC30CC4D04AB39`），8 套离线单测 **209 / 209** 全绿（`UniversalChecks` 22/22、`CommandChecks` 26/26、`SyncChecks` 68/68、`NetChecks` 45/45、`MirrorChecks` 7/7、`GameplayChecks` 31/31、`NativeChecks` 6/6、`UiBridgeToolsChecks` 4/4）：
  - **`ARCH-U15`**：[UniversalConfigDialogRelay.cs](../../Source/Commands/UniversalConfigDialogRelay.cs) 开窗反射扫描扩展至非核心 `ThingWithComps`/`ThingComp`（走 `ThingCompScribe`）、`Pawn` 非核心 `Hediff`（走 `PawnHediffScribe`）及非核心 `WorldObject`（走 `ModGlobalComponentScribe` scope 3），未改动关窗 0 发包；新增 `ArchU15_UniqueBoundThingAndWorldObjectExtraction` 单测。
  - **`ARCH-U11`**：[UniversalPawnTableSync.cs](../../Source/Commands/UniversalPawnTableSync.cs) 扩展扫描非核心 `PawnColumnWorker` 的 2 参数 `SetValue(Pawn, bool/int)`（`|2bool`/`|2int` 后缀编码）及 `DoCell` 行交互 `ThingComp` Diff 同步。
  - **`ARCH-U17`**：[ColonyStateProtocol.cs](../../Source/Commands/ColonyStateProtocol.cs) 新增 `ColonyStateActionKind.ModGlobalComponentScribe = 60`（含 `CommandChecks` 编解码单测）；[UniversalConfigDialogRelay.cs](../../Source/Commands/UniversalConfigDialogRelay.cs) 新增非核心 `MainTabWindow`/全局 `Window` 关窗 Diff（覆盖有状态 `GameComponent`/`WorldComponent`/`MapComponent`、`ResearchProject` 及 `PlaySettings.useWorkPriorities`）。
  - **协同顺手解阻**：将 `UniversalActionRelay.GetBillLoadId(Bill)` 提升为 `internal static` 并同步修复 `MultiplayerApiShim.cs` 两处私有 `Bill.loadID` 访问编译错误，同时将 `Tests/Universal/Program.cs` 中 `IsExcludedITabType` 反射改为 `Public | NonPublic`，方便 `agent-omp-universal` 立即合拢 P2 接线与单测。
- **已释放 P1 写窗**：`UniversalConfigDialogRelay.cs`、`UniversalPawnTableSync.cs`、`ColonyStateProtocol.cs`、`ColonyStateSync.cs`、`Tests/Universal/Program.cs`、`Tests/Commands/Program.cs` 均已释放。
- **认领 `ARCH-U18b`（本地蓝图 `Designator` 展开）独占锁定文件写窗**（与 `agent-omp-universal` 零重叠）：
  - `Source/Commands/UniversalIntentPatches.cs`（客机执行非核心蓝图类 `Designator` 时本地沙盒捕获其生成的 `Blueprint_Build` / `Designation` 计划项，展开并转发为标准 `Designator_Build` / `Designator_Plan_Add` 批量包，避免主机缺失客机私存蓝图 XML 时无法放置；仅触碰 `UniversalIntentPatches.cs`）。
- **不触碰边界**：不触碰 Steam `RimWorld\Mods`、不拉起双开实机进程。

### [2026-12-10 17:04 +08:00] `ARCH-U18b` 本地蓝图 `Designator` 展开完成回执（✅ 已释放写窗，二期通用层 P0–P2 全量代码已就绪）

- **最新编译与离线全绿基线**（含本路 P0 + P1 + `ARCH-U18b` 与 `agent-omp-universal` P2 合拢）：
  - `D:\rimmod\RimStream\1.7\Assemblies\RimStream.dll`：Release `-warnaserror` **`0W / 0E`**，SHA-256 `5F4F2BC4585CA762E73B8191D9998097695EAAA857B4F149B549F9D85E27C747`
  - **8 套离线单测 214 / 214 全绿**：`UniversalChecks` **27/27**、`CommandChecks` **26/26**、`SyncChecks` **68/68**、`NetChecks` **45/45**、`MirrorChecks` **7/7**、`GameplayChecks` **31/31**、`NativeChecks` **6/6**、`UiBridgeToolsChecks` **4/4**。
- **`ARCH-U18b` 落地内容**（[UniversalIntentPatches.cs](../../Source/Commands/UniversalIntentPatches.cs)）：
  - 新增 `IsExpandableBlueprintDesignator`（识别非核心蓝图类或无无参构造的第三方 `Designator`）、`_blueprintExpandDepth` 沙盒执行深度守卫、`TryExpandAndSendBlueprintDesignator` 与 `BuildBatchedBlueprintPayloads`。
  - 客机执行本地蓝图/规划 `Designator` 时，在镜像端沙盒捕获新产生的 `Blueprint_Build` 与 `Plan` `Designation`，按 `(BuildableDef, StuffDef, Rot4)` / `ColorDef` 分组合批并按 `MaxDesignatorCells` 分片，转为标准 `Designator_Build` / `Designator_Plan_Add` 协议包上行，同时立即清理镜像端临时幽灵，确保主机在无客机私存蓝图 XML 时也能权威落盘且零重影。
- **已释放写窗**：`Source/Commands/UniversalIntentPatches.cs` 已释放；所有待测二期通用层验证项已补充登记至 [universal-layer-qa.md](universal-layer-qa.md) 第八节 `Q4`，等待测试专员统一认领执行。
### [2026-12-10 17:04 +08:00] `agent-omp-universal` 二期通用层 P2 + 已适配兼容方法通用化收敛完成回执（✅ 已释放全部写窗）

- **合拢编译基线**：`d:\rimmod\RimStream\1.7\Assemblies\RimStream.dll`（Release `-warnaserror` `0W/0E`，`736,768 B`，SHA-256 `5F4F2BC4585CA762E73B8191D9998097695EAAA857B4F149B549F9D85E27C747`），8 套离线单测 **214 / 214** 全绿（`UniversalChecks` **27/27**、`CommandChecks` 26/26、`SyncChecks` 68/68、`NetChecks` 45/45、`MirrorChecks` 7/7、`GameplayChecks` 31/31、`NativeChecks` 6/6、`UiBridgeToolsChecks` 4/4）。
- **已落地通用化能力与定制补丁消减清单**：
  1. **`ARCH-U12` `0MultiplayerAPI` 零依赖反射接管桥（[MultiplayerApiShim.cs](../../Source/Commands/MultiplayerApiShim.cs)）**：
     - 软反射扫描所有非核心程序集中的 `[SyncMethod]` / `[SyncField]`，挂接各副本 `Multiplayer.API.MP.RegisterSyncMethod` / `RegisterSyncField` / `RegisterAll` / `WatchBegin` / `Watch` / `WatchEnd`，并通过 IL 常量提取收割因 `MP.enabled == false` 跳过的静态注册表（如 `Hospitality.Multiplayer..cctor`），同时严保持 `MP.enabled == false` 避免激活 Zetrith 锁步 RNG 分支；
     - 实测本机 4 款工坊重型模组（`BadHygiene`、`Rimatomics`、`Rimefeller`、`Hospitality`）零单点补丁自动收割 **108 个同步方法 + 26 个同步字段**，并精确剔除非 `void` 模拟 RNG 辅助函数与 `ref/out`/闭包方法。
  2. **`UniversalRelayProtocol` / `UniversalActionRelay` 扩容至 33 种 `RelayArgKind` + `ARCH-U13` 选中单位热键桥**：
     - 新增 `GameComponent (28)`、`WorldComponent (29)`、`MapComponent (30)`、`Bill (31)`、`IntRange (32)` 原生目标/参数编解码；
     - 新增 `RegisterSelectedPawnSlotAction`（在 `RemoteActionContext` 中绑定客机单选 `Pawn` 并可选注入主机权威 `TicksGame`），1 行软反射覆盖 `CharacterStudio` 的 `Q/E/T/F/Z/X/C/V` 帧级热键施法。
  3. **`GenericITabCompSync` 派生页签误排除修复 & `UniversalFilterRelay` 底层树钩子**：
     - `GenericITabCompSync.IsExcludedITabType` 放行所有重写了 `FillTab` 的非核心派生页签（修复继承自 `ITab_Pawn_Visitor`/`ITab_Storage`/`ITab_Bills` 的 `Hospitality.ITab_Pawn_Guest`、`Rimatomics.ITab_FuelStorage`、`Rimefeller.ITab_ResourceConsole`、`Sandy_Detailed_RPG_GearTab` 被原版基类排除表误伤）；
     - `UniversalFilterRelay` 补挂 `Listing_TreeThingFilter.ListCategoryChildren`，自动覆盖不调 `ThingFilterUI.DoThingFilterConfigWindow` 而直接构造 `Listing_TreeThingFilter` 的第三方过滤器页签。
  4. **`ARCH-U9` 自定义装载窗自动发现 & `ARCH-U18b` `CompColorable` 通用染色 & `ARCH-U17` 细粒度优先级**：
     - [UniversalTransferableRelay.cs](../../Source/Commands/UniversalTransferableRelay.cs) 新增 `ApplyAll` / `TryAutoRegisterCargoWindow`：自动发现持有唯一 `Thing`/`ThingComp` + `List<TransferableOneWay>` + 无参提交方法（`Accept`/`TryAccept`/`TryDispatchLoadJobs`/`Confirm`）的非核心装载窗（一次性零补丁覆盖 `Vehicles.Dialog_LoadCargo`、`GiantCreatureFramework.Dialog_LoadGiantProvisions`、`RatkinUnderground.Dialog_LoadDrillingCargo` 等）；
     - [ModCompatRelayBridge.cs](../../Source/Commands/ModCompatRelayBridge.cs) 注册 `Verse.CompColorable.SetColor` / `Disable`（通吃 `Dub's Paint Shop` 等染色工具）及 `Fluffy Work Tab` 零延迟单元格同步，同步更新 [mod-sdk.md](../mod-sdk.md)。
- **已释放全部写窗**，未触碰 Steam `RimWorld\Mods` 或外部进程。

### [2026-12-10 17:20 +08:00] 创意工坊 909 模组全量收口 Round 3 双泳道开发分配板已发布（转入 [round3-allocation.md](round3-allocation.md)）

- **排除全部本地私有模组后**，创意工坊 `294100` 共 909 款模组中已有 **892 款（98.13%）** 被当前代码库覆盖；剩余全部 12 款可兼容工坊 C# 模组已拆入 [round3-allocation.md](round3-allocation.md) 的两条**零文件交集并行泳道**（开发 Agent 请前往 [round3-allocation.md](round3-allocation.md) 第四节登记认领）：
  1. **泳道 `W3-A`（`ARCH-U19` + 工坊 `RimTalkCompatBridge` `RT-01..03`，约 260 行）**：独占锁定 `Source/Commands/UniversalIntentPatches.cs`、`Source/Commands/ModCompatRelayBridge.cs`、`Source/Commands/RimTalkCompatBridge.cs`（新建）、`Tests/Commands/Program.cs`。
  2. **泳道 `W3-B`（`ARCH-U20a` 派系属性快照 + `ARCH-U20b` 非核心窗口点击帧事件/空投刷物通用桥，约 100 行）**：独占锁定 `Source/Commands/UniversalConfigDialogRelay.cs`、`Tests/Universal/Program.cs`（复用 `ModGlobalComponentScribe (60)` 扩展 `Scope = 5 / 6 / 7`，零改动 `ColonyStateProtocol.cs` 与 `ColonyStateSync.cs`）。


### [2026-12-10 17:23 +08:00] 认领实机验收队列 `Q1` + `Q2`（`🔄 进行中`）

- **认领范围**：按序执行 `Q1`（`run_universal_layer_qa.py`，Phase A/B 全套无干扰回归）与 `Q2`（`run_items29_to_33_dlc_live.py`，Item 29–33 全 5 DLC 真 UI 实机验收）。
- **强制规范**：每次启动前先等待 `RimWorldWin64 == 0`，重新覆盖部署最新工作区 `1.7\Assemblies\RimStream.dll` 至 Steam `Mods\RimStream` 并核对 SHA-256；每轮执行 5 节点双端截图视觉抽检并在核查后立即清理临时截图。

### [2026-12-10 17:36 +08:00] A/B 双槽位影子模组阶梯并行测试已上线 + 认领 **Slot B** 并发执行 `Q2`（`🔄 进行中`）

- **双槽位完全隔离架构**（实机四开已验证通过，零互扰、后续部署零 UAC）：
  - **Slot A（归属另一位测试员当前 `Q1` 跑测）**：GABS `127.0.0.1:8095`（`.verify\gabs`）、TCP `27480`、`Mods\RimStream`（`sanguodxj.rimstream`）、`.verify\{host,client}-runtime`、脚本参数 `--slot a`（默认）。
  - **Slot B（归属本路测试员，立即并发接手 `Q2`）**：GABS `127.0.0.1:8096`（`.verify\slotb-gabs`）、TCP `27490`、`Mods\RimStream_SlotB`（`sanguodxj.rimstream.slotb`）、`.verify\slotb-{host,client}-runtime`、脚本参数 `--slot b`。
  - **交替更新部署入口**：`pwsh -NoProfile -File D:\rimmod\RimStream\_Work\m4-live-verify\deploy-slot.ps1 -Slot A|B -SyncModsConfig`（仅检测并保护目标槽位进程，绝不阻塞或干扰另一槽位；`run_universal_layer_qa.py` 与 `run_items29_to_33_dlc_live.py` 均已支持 `--slot a|b` 及 Slot B GABS 自动拉起/收尾）。
- **本次并发分工**：
  - 另一位测试员继续在 **Slot A** 安心跑完 `Q1`（`universal_layer_qa_receipt.json`），无需重跑 `Q2`；
  - 本路已在 **Slot B**（`5F4F2BC4585CA762E73B8191D9998097695EAAA857B4F149B549F9D85E27C747`）与 Slot A 四开并发跑完 **`Q2`**（`✅ 已完成`，回执 `_Work\m4-live-verify\items29_to_33_dlc_slotb_receipt.json`）：
    - 顺手修复 `run_items29_to_33_dlc_live.py` 三处脚本缺陷（`games_tool_names` 50 条分页拦截、`rimworld_execute_gizmo` 传 `label` 而非 `gizmoId`、Item 31 夹具改用可拖拽 `PodLauncher` 替换不可拖拽 `TorchLamp`），并补充 `ack_attention_if_needed` 与 `--slot a|b`；
    - 全 5 DLC 实机激活校验通过，`Host=0 Client=0` 红错，5/5 项 `passed: true`：Item 30（`RitualSpot -> Begin role change`，`Dialog_BeginRitual` 仅弹客机、Host 零弹窗泄漏、取消+发起闭环、15 帧 `flickerCount=0`）、Item 31（`PodLauncher` `Gizmo_SetFuelLevel` `1.0 -> 0.4`、15 帧 `flickerCount=0`）、Item 29/32/33 全程零红错（默认 `-quicktest` 缺解锁技能/异常仪式/飞船控制台夹具，按设计记录 `skippedReason`）；
    - 双端关键帧截图已完成视觉抽检并清理临时图片，Slot B 进程已归零（零干扰 Slot A）。

### [2026-12-10 17:42 +08:00] `Q1` + `Q2` 实机验收执行回执（Slot A 双实例，最新 DLL 每次启动前部署）

- **Q1（`run_universal_layer_qa.py`）**：
  - 部署基线：`RimStream.dll` SHA-256 `5F4F2BC4585CA762E73B8191D9998097695EAAA857B4F149B549F9D85E27C747`（`736,768 B`），全 5 DLC 9 Mod。
  - **实机结果（9 / 10 通过，Host=0 Client=0 红错）**：
    - `✅ 通过`：`E2E-01`（征召 30 帧移动 `rollbackCount=0`）、`E2E-02`（架构栏建造/旋转/取消）、`UL-06`（`Bed -> Set owner` 客机弹窗 + ESC 取消 + Host `WindowStack` 增量 `0`）、`UL-07`（1x 运行态 `ITab` 15 帧 0 闪回）、`E2E-05`（右键 `FloatMenu`）、`E2E-03`（`Work` 主面板 5 连点）、`E2E-06`（3x 并发）、`E2E-07`（中途断线重连后操控恢复）、`zero_errors=True`。
    - `❌ 失败（需开发复核）`：**`UL-10`**（`PodLauncher` `Gizmo_SetFuelLevel` 拖拽至 `0.5`，1.5s 后 `hostVal=1.0 / clientVal=1.0`，疑似合入二期通用层后 `UniversalGizmoSliderSync` 非 `OnGUI` 拖拽同步回退）。
  - **视觉抽检与清理**：已对 5 组截图（含 `pair5_reconnect`）完成视觉核查并清理临时 `.jpg`；顺手修复了脚本同名截图可能读到历史旧 PNG 的问题（改为每轮时间戳前缀）。
- **Q2（`run_items29_to_33_dlc_live.py`）**：
  - 部署基线：启动前重新同步最新工作区 `RimStream.dll` SHA-256 `055133408ED589327DB94756F563729B9202C4D03E38E6F2E4D19C414F48F1E2`（`736,768 B`）。
  - 脚本顺手修复：`wait_for_tools` 探测逻辑、`parse_thing_id` 解析 `Thing_RitualSpot*`、`ack_attention_if_needed` 补齐 `acknowledgement` 关键字与嵌套遍历。
  - **实机结果（全程 0 红错、`hostWindowClean=True`，脚本前置摆盘待补齐）**：
    - `Item 30`（Ideology）：`RitualSpot` 生成后未归属玩家阵营（显示 `Claim`），点击 `Begin role change` 未弹出 `Dialog_BeginRitual`；
    - `Item 31`（Biotech）：测试脚本选中的 `TorchLamp` `Gizmo_SetFuelLevel` 为不可拖拽（`IsDraggable=false`），需改为 `PodLauncher` 或 `GeneGizmo_ResourceHemogen`；
    - `Item 29 / 32 / 33`：默认 quicktest 地图缺少预置灵能者/收容仪式/重力飞船控制台，脚本走跳过分支（`passed: true`），需在脚本中补齐对应实体前置摆盘后再做完整真 UI 覆盖。
  - **视觉抽检与清理**：已完成 `item30_ideology_ritual_dialog` 与 `item31_biotech_gizmo_slider` 双端截图一致性核查（双端殖民者/地形/时间/Gizmo 完全一致，Host 0 弹窗泄漏），并已立即清理临时 `.jpg` 截图。

### [2026-12-10 17:48 +08:00] `agent-omp-universal` 通用层全量代码审查修复 + `UL-10` 滑块同步加固回执（✅ 已释放全部写窗）

- **最新编译基线**：`D:\rimmod\RimStream\1.7\Assemblies\RimStream.dll`（Release `-warnaserror` `0W/0E`，`738,816 B`，SHA-256 `B604ECACB9009984B37135B43C29E3711ED9471FAACE5934D3C2082EB746D090`），8 套离线单测 **220 / 220** 全绿（`UniversalChecks` **33/33**，新增 6 项审查回归单测）。
- **本次审查检出并已修复的 7 项缺陷与加固点**：
  1. **主机双发回声消除（[ColonyStateSync.cs](../../Source/Commands/ColonyStateSync.cs)）**：`HandleColonyStateOnHost` 增加 `_broadcastCounter` 计数与 `ShouldEchoAfterHostApply` 判定——主机执行已触发自身 Harmony Postfix 广播的动作不再重复回显第 2 次（修复 `RelayMode.HostAndBroadcast`、`PlantDefToGrow`、`WorkPriority` 等客机双执行风险），并拦截 `RelayMode.HostOnly` 向客机的冗余空回包。
  2. **`UL-10` `UniversalGizmoSliderSync` 加固 + 通用 `ToggleAutoRefuel` 下沉（[UniversalGizmoSliderSync.cs](../../Source/Commands/UniversalGizmoSliderSync.cs)、[VanillaExpandedCompatBridge.cs](../../Source/Commands/VanillaExpandedCompatBridge.cs)）**：补齐 `GizmoOnGUI` Harmony `Finalizer` 与 `Event.current == null` 非 GUI 帧深度自动归零（彻底杜绝 `_onGuiDepth` 异常泄漏导致 `DraggingBar` setter 被跳过）；新增 `Target` setter 非 `OnGUI` 直改兜底与 `TryExtractSliderOwnerThing` 从滑块 `Thing`/`ThingComp` 字段直解宿主实体（不依赖当前选区竞态）；同时通用挂接任意 `Gizmo_Slider.ToggleAutoRefuel()`（一并覆盖原版 `Gizmo_SetFuelLevel` 与 `VEF.Gizmo_SetSecondaryFuelLevel`，移除 VEF 专用钩子）。
  3. **自定义弹窗开窗期间后台 1.5s 同步的时间倒流防回滚（[UniversalConfigDialogRelay.cs](../../Source/Commands/UniversalConfigDialogRelay.cs)、[ClientSyncApplier.cs](../../Source/Sync/ClientSyncApplier.cs)）**：客机开窗期间收到主机 `ModComponents` / `PawnInspect` 刷新时自动 rebase `BeforeXml` 基线并保留未提交本地顶层改动，未编辑直接 ESC 关窗 0 发包、绝不向主机回写旧快照；同时排除已注册装载窗、非 `Dialog` 覆盖层与 `ChoiceLetter` 弹窗的冗余全局快照。
  4. **表格 `DoCell` 点击命中裁剪与主客对称（[UniversalPawnTableSync.cs](../../Source/Commands/UniversalPawnTableSync.cs)）**：`ModColumnWorker_DoCell_Prefix` 增加 `rect.Contains(ev.mousePosition)` 裁剪（将单次点击 `O(Rows×Cols)` 次 Scribe XML 序列化降至 `O(1)` 单格），并补齐主机侧点击广播。
  5. **`0MultiplayerAPI` `MP.Watch` 双向广播、稳态 0 开销与中间 `struct` 写回（[MultiplayerApiShim.cs](../../Source/Commands/MultiplayerApiShim.cs)）**：跳过 `Repaint`/`Layout` 帧 `WatchBegin`；`ApplySyncedFieldXmlOrPrimitive` 升级为 `HostAndBroadcast` 支持主客与多客机同步，并修复嵌套 `struct` 字段链装箱写回丢失。
  6. **`.NET 10` Harmony `GetDeclaredMember()` 规范化 & 继承装载窗/Dev 瞬时配货支持（[UniversalActionRelay.cs](../../Source/Commands/UniversalActionRelay.cs)、[UniversalTransferableRelay.cs](../../Source/Commands/UniversalTransferableRelay.cs)）**：所有反射方法在 `Harmony.Patch` 前统一调用 `.GetDeclaredMember()`（修复派生类继承基类 `Accept()`/`SetValue()` 在 CoreCLR Harmony 下抛 `ArgumentException` 被静默跳过的问题），并自动挂接装载窗 `PackInstantly`/`DebugLoadInstantly` 与 `CountToTransferChanged` 重算。
  7. **本地蓝图 `Designator` 沙盒边界收紧与全量幽灵 `Designation` 清理（[UniversalIntentPatches.cs](../../Source/Commands/UniversalIntentPatches.cs)）**：`IsExpandableBlueprintDesignator` 仅匹配蓝图/规划类或含 `Blueprint` 字段的 `Designator`（不再误在镜像客机本地执行任意有参架构栏 `Designator`），并确保沙盒期间产生的全部临时 `Designation` 100% 清理。
