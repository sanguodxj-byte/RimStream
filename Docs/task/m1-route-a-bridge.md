# M1-A02｜Route-A 权威指令桥接与控制权隔离（私有候选）

- **任务 ID**：`M1-A02`
- **负责人**：M1-RouteA 桥接协作路（不占用既有六路子板或 `Source/` 写窗）
- **独占写入范围**：`Docs/task/m1-route-a-bridge.md`、`_Work/m1-route-a-bridge/`
- **只读引用**：`Source/Gameplay/ColonyOrderSession.cs`（SHA `30445203A5E381C1509618383A88F023E2DEAAE244A6D574C1C7212009152D25`）、`_Work/fullmap-walls-candidate/src/Source/Room/{RoomCodec.cs,HostRoomAdmission.cs,RoomBoot.cs,AoiModel.cs}`、`Docs/task/user-locked-full-map.md`（严守只读锁定规则，未修改、未规避）
- **前置依赖**：不阻塞当前 `fullmap-walls-candidate` 的正式殖民地全图只读实机验收；待全图只读视觉过关、进入主表第 5–8 项（M1 首个可玩实机：双人分别移动/建墙/取消）时，由集成按单写窗合入
- **当前状态**：**开发中 / Round 2 W4 已正式认领**（离线编译 0W/0E：基线 31+6、桥接 9/9、真实 `127.0.0.1` TCP 回环 2/2，共 48/48 通过；未改生产 `Source/Net|Room|MapView|UI`，未部署，未启动游戏）

## 背景与目标

当前六路蜂群已完成从旧 B 路向 **Route-A（`RoomV1` 签名席位 + `RAO1` 语义 AOI + 客机原生全屏 `Dialog_AdmittedMapView`）** 的切换，并正在攻克正式全图的 Core 墙体阻断；而既有 `M1-A01`（`Source/Gameplay/ColonyOrderAuthority.cs`、`ColonyOrderSession.cs`）仍停留在离线模块阶段，尚未与 Route-A 席位/场景代际对接。

本候选在不触碰任何共享文件的前提下，提前冻结并验证 **Route-A → `ColonyOrderSession` 的最小闭环桥接契约与原型实现**：

1. **严格区分只读席位与操控授权**：`RoomSeat` 保持只读，客机必须额外获得主机签发的 `ControlGrantId` 才允许入队指令；无有效 `ControlGrantId` 或未展示有效 `ViewRevision > 0` 时，客户端与主机双端拒绝。
2. **固定边界 HMAC-SHA256 线协议（`RSO1` v1）**：拟申请独立包号 `PacketType.ColonyOrder = 44`（不复用 `RoomAdmission = 42` 或 `SemanticState = 43`），每包强制绑定 `(ServerId, Port, HostEpoch, MapId, MapIncarnation, Seat, ControlGrantId)`，最大 224 字节，零 CLR 反序列化，仅承载 `MovePawn` / `PlaceWall` / `CancelWall` 三项 M1 动作及 `ControlGranted` / `ControlRevoked` / `Receipt` / `Ack`。
3. **主线程有界排空与公平预算**：`HostOrderBridge<TPeer>` 按精确 peer 对象引用隔离（`ReferenceEqualityComparer.Instance`），网络线程只写入有界队列（上限 128），主线程每 tick 最多处理 16 条且单客机上限 8 条，防止单客机刷包饿死另一客机。
4. **重发幂等与中断恢复边界**：`ClientOrderOutbox` 序号自 1 连续分配；未确认指令重发强制复用原序号；收到 `Recorded` / `Replayed` 推进连续水印并发送 `Ack` 释放主机 64 槽窗口；断线、撤权、切图代际或传输 gap 时，未决指令统一标为 `OutcomeUnknown`，绝不换新序号盲发，且单客机撤权/断线不影响其他在线客机。

## 跨路讨论与交接分工（供六路认领，不强占写窗）

| 对接路 | 拟议接口与协调点 | 写入边界 |
|---|---|---|
| **T2 会话/协议（`session.md`）** | 1) 评估并正式分配 `PacketType.ColonyOrder = 44` 及独立有界收件箱（复用现有 32B 会话密钥）；2) 在 `HostRoomAdmission` 退席/换 `MapIncarnation`/传输 `ReconciliationPending` 时同步通知 `HostOrderBridge` 关闭绑定；3) 后续在 `RAO1` 中补充已征召可受控小人的稳定 `ThingId` + `SpawnToken`（`EntityKind.Pawn`）。 | 仅 T2 拥有 `PacketType.cs`、`StreamTransport.cs`、`HostRoomAdmission.cs` |
| **T4 视口/渲染（`viewport.md`）** | 确认 `AoiNativeSurface` 实际绘制成功的 `ViewRevision` 只读出口，确保 `ClientOrderOutbox.TryEnqueue` 只消费已实显的 `ViewRevision > 0`（不把未绘制/迷雾/旧代帧当作可下令视图）。 | 仅 T4 拥有 `Source/MapView/AoiNativeSurface.cs` |
| **T5 原版输入/UI（`native-input.md`）** | 在全图只读过关后，将 `Dialog_AdmittedMapView` 中的原生选中/右键移动/建墙/取消意图接入 `ClientOrderOutbox.TryEnqueue`，并在窗口关闭/切图/断线时调用 `ResetBinding()`；保留 `OutcomeUnknown` 只读状态提示，不自动重发。 | 仅 T5 拥有 `Dialog_AdmittedMapView` 及输入适配 |
| **集成协调（`integration.md`）** | 将 `M1-A02` 登记至 `Docs/task/README.md` 索引（本路未直接编辑 `README.md` 以遵守单写规则）；待 `fullmap-walls-candidate` 正式全图实机过关后，排定 `Source/Gameplay` + `RoomAdmissionGameComponent` 的串行接线窗。 | 仅集成拥有 `Docs/task/README.md` 与冻结发布 |
| **独立 QA（`qa.md`）** | 可直接独立复跑下方 `OrderBridgeChecks.csproj` 核验离线 9 项桥接语义；实机阶段继续严守 `user-locked-full-map.md`，正式全图双进程 M1 验收须另获授权。 | 仅 QA 拥有 `qa/` 与独立放行判据 |

## 复跑命令与校验指纹

```powershell
dotnet build D:\rimmod\RimStream\_Work\m1-route-a-bridge\tests\OrderBridgeChecks.csproj -c Release --nologo
dotnet run --project D:\rimmod\RimStream\_Work\m1-route-a-bridge\tests\OrderBridgeChecks.csproj -c Release --no-build
dotnet build D:\rimmod\RimStream\_Work\m1-route-a-bridge\tests\TcpLoopbackChecks.csproj -c Release --nologo
dotnet run --project D:\rimmod\RimStream\_Work\m1-route-a-bridge\tests\TcpLoopbackChecks.csproj -c Release --no-build
```

- **真实 `127.0.0.1` TCP 回环验证（2/2 通过）**：[tcp-loopback-receipt.json](../../_Work/m1-route-a-bridge/tcp-loopback-receipt.json)（SHA `8F5556CF159CC9E9F15DB8D8A54CF45A6CE646B1E285CA977EFC786F46EEAE04`），源码 `TcpLoopbackChecks.cs`（SHA `FAE1D9EAFA466860ADD327571F8B11E9AEB283F4BB97C472DD8987DB85E4E760`）：
  - `tcp-loopback-dual-peer-and-fin-isolation`：独立模拟游戏主线程 + 网络线程收发，验证双客机经真实 `127.0.0.1` TCP 分片帧并发执行 `MovePawn` / `PlaceWall` / `CancelWall`，随后 A 客机发送新单并立即关闭 TCP（FIN），主机退役 A 绑定、A 标为 `OutcomeUnknown`，B 在原连接继续正常下单并确认。
  - `tcp-loopback-resend-and-reconnect-fresh-grant`：验证真实 TCP 上同序号重发返回 `Recorded` + `Replayed` 且仅执行 1 次；断开重连后分配新 `ControlGrantId`，旧 grant 包在新 socket 上被拒，新 grant `seq=1` 正常执行。

- **构建与测试环境**：Windows 本地，`.NET SDK 10.0.401`，`TreatWarningsAsErrors=true`，离线还原，**0 警告 / 0 错误**。
- **验证结果（9/9 通过）**：[check-receipt.json](../../_Work/m1-route-a-bridge/check-receipt.json) · [inputs.sha256](../../_Work/m1-route-a-bridge/inputs.sha256)
  - `wire-roundtrip-all-kinds`：全部 5 类消息与 3 类 M1 动作编解码一致
  - `wire-tamper-and-validation`：错密钥、篡改坐标、截断包、非法 `StuffDefName` 全部拒收
  - `readonly-seat-rejected`：无 `ControlGrantId` 的只读席位在客户端与主机双端拒收
  - `dual-peer-concurrent-m1-orders`：双客机同序号并发执行 `MovePawn` / `PlaceWall` / `CancelWall` 互不串线
  - `resend-idempotent-and-conflict-rejected`：同序号重发返回 `Replayed` 且仅执行一次；同序号异内容返回 `Conflict`
  - `window-saturation-and-ack-recovery`：64 槽满窗触发 `AwaitingAck`，回传 `Ack` 后第 65 条恢复执行
  - `per-peer-tick-budget-fairness`：A 客机突发 12 条时单 tick 限额 8 条，B 客机同 tick 2 条不被饿死
  - `peer-a-disconnect-isolated-from-peer-b`：A 断线后未决指令标为 `OutcomeUnknown` 且仅关 A 绑定，B 正常继续
  - `map-incarnation-and-transport-gap-isolation`：同 `MapId` 换 `MapIncarnation` 或传输 gap 立即关闭旧绑定并拒收迟到旧包
- **文件 SHA-256**：
  - `Source/Gameplay/ColonyOrderSession.cs`：`30445203A5E381C1509618383A88F023E2DEAAE244A6D574C1C7212009152D25`
  - `_Work/m1-route-a-bridge/src/OrderWireCodec.cs`：`4F86850774F2E739E93A5FDA4840B9F75BE58722D28EB8A80360C5298150FF82`
  - `_Work/m1-route-a-bridge/src/HostOrderBridge.cs`：`2031C2ECF295F5A764AA3F3697DC048C09944B55D8FEC86BD8CD6319E1F47AD5`
  - `_Work/m1-route-a-bridge/src/ClientOrderOutbox.cs`：`096CF7C7DA5F86223ED5936C3F743B74B365E5FA7BE5407D48A47784492BCB6C`
  - `_Work/m1-route-a-bridge/tests/OrderBridgeChecks.cs`：`22DFF721F78FFABE28C50B72B9581A527B45DD0B9F0BF90FF45AD474801200FF`
  - `_Work/m1-route-a-bridge/check-receipt.json`：`0D2D8D04220E4E3901596C3AE754B8D66939F2F24F4B71D07C69BCE44C7E9095`

## 边界声明

- 本结果仅为离线进程内桥接与 `ColonyOrderSession` 真实源码联测，**不构成**真实 TCP、真实 RimWorld 1.7 游戏世界、原生 UI 命中或正式全图实机验收证据。
- 后续实机验收必须遵守 `Docs/task/user-locked-full-map.md`，在获准的正式殖民地全图双进程环境中由独立 QA 验证。
