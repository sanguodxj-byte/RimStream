# T5 客机原版输入桥接
- 负责人：rimstream_native_input。状态：开发中；排他写入仅本板与 `_Work/native-input`。无新 HUD、不改网络包号、不触碰正式模组或存档。
- 首个交付：从实际 1.7 UnityEngine.Event 拷贝有效鼠标事件，关联本机实际展示的地图、视口与 UI 快照；按会话和手势隔离。拒绝 Layout/Repaint/Used、非活动视图、未适配窗口、失焦及断线后的旧事件。抓取结果是操作输入，不等于 M1 世界变化。
- 依赖：T2 提供连接变更；T4 回显“实际展示”的 map/view/frame；原版 UI 层需提供当前 hit target 和布局标识。M1（原认领）负责把经验证的动作交游戏本体，避免远程鼠标进入主机 WindowStack。
- 当前生产代码核查：Source/Render/MapRenderHooks.cs 的 UIRootOnGUI postfix 仅调用 RimStreamOverlay；其滚轮与按键只做本地平移缩放。FrameSnapshotPacket 没有可用于实体选择的稳定标识、Map、viewport revision 或 UI snapshot，故本轮不能证明原版操作已端到端接通。
- 拟集成新文件（需协调）：`Source/Input/NativePointerBridge.cs`、`Source/Input/NativePointerAdapter.cs`。共用入口的生产挂钩仅在 T4 和会话 UI 命中契约齐备并和所有者协调后再做。本阶段不修改 Source/Net、Source/Render、Source/Gameplay、Tests/Gameplay。

## T4 → T5 已签收：viewport-v1（候选）
直接编译 T4 的 `_Work/viewport/Viewport.cs`（拥有 `RimStream.Viewports.ViewStamp`）；不复制定义。T5 在同一 GUI 坐标空间扣除显示内容区偏移，输出左上原点半开归一化坐标，传下起点及终点各自的实际显示标签 + UI 修订。地图格只由 T4 的显示矩阵转换，正式主机按该连接保留的标签自行重算。ClientGeneration 是本地 TCP 生命期，不能当作 host SessionEpoch。T2 的 HostCapturePipeline.SendFrameToPeer 与上行泵不属于 T5，本轮不争用；生产输入、命中路由和 M1 发送/执行尚未接线。

## 第一个可执行交接（T4 + T5，等待独立复核）
- Windows 本地 SDK 和真实 1.7.5028 rev893 `UnityStubs.Event`。命令：`dotnet run --project _Work/native-input/Check.csproj -c Release`；退出 0，40/40。日志 `_Work/native-input/checks.log`，输入/产物摘要 `lineage.json`。其中 T4 仅自编译链接同一个 Viewport.cs，不复制其类型。
- 客机 27 项：在两个独立会话中拖选／右击，读真实 Event.type（禁止 rawType 绕过 Used），Layout/Repaint 不生成操作，失焦／视口变化／已被消费的事件／UI 修订／断线取消捕获。帧可推进，拖动起终各绑其实际显示帧。未消费或模拟主机 OS/窗口事件。
- 主机 13 项：用同一 T4 ViewChannel.TryMapCell 验证“该连接实际签发、仍保留”的起终凭据 + 当前原版 UI 命中策略；未知弹窗、别的会话、过期标签或旧 UI 被拒，A 断开不动 B。世界格只来自 T4 实际矩阵，测试矩阵、窗口命中策略是夹具。不可把本机 TCP generation 当成对端身份；主机解析只从连接自己的 ViewChannel 取 epoch。仅解析意图，重发执行结果/权威玩法由 M1 负责。
- 当前未涵盖：把真实的会话 UI/选择器、显示完成回调、可靠命令与授权世界操作连接起来；无游戏画面、无双进程、无正式安装。每连接仅保存近 32 张签发画面，过长拖选（超过保留窗）明确拒绝，不得假装成功；需要测/补长拖交互。T5 为防错误点击，尚未添加任意未适配窗口或通用原生输入注入。
- 写入仍仅本板与 _Work/native-input；T2 的 StreamProtocol、ClientReplayPipeline 与 HostCapturePipeline 上行/出帧均未写。下一候选的主机端新增文件是工作目录中的 HostPointerResolver.cs，不占 Source 的任何文件。

## 冻结构建及待验证挂点（Windows，本轮）
- 旧依赖 3D5BC4… 的 40/40 不外推。T4 根据本机 1.7 正交投影修正负 Y 后收到冻结 SHA-256 DE7C3C3579BD810104F69BF383662C3A8D14D11DD8944B82462A73C01924EE4A。用它重新独立冻结并运行：`dotnet run --project _Work/native-input/frozen-02/native-input/Check.csproj -c Release` 40/40，lineage.json SHA 66BAD8E94C2411EF3A1A9E3B3EA9B4E4B83FF71EA5798AC1806D0DCFF59A8E42。
- `_Work/native-input/frozen-03/native-input/` 是继续使用完全同一 T4 的长拖候选：`dotnet run --project _Work/native-input/frozen-03/native-input/Check.csproj -c Release` 51/51、exit 0；同目录 checks.log；lineage.json SHA 98C3C9453ACAACCF919EFE5436288C90C8ED1029F1F79A613F02A4DFE47EF374，Check.dll SHA 966598AE3790FD7C3C2F900AA77F35C62F3407680E7C247D90FF8EFB0497556E。作者运行；尚非独立 QA 或双游戏进程。
- 用例：同一普通框选按住不动/移动，期间视口 1 发出 360 张更新（30 fps 对应约 12 秒的工作量，测试无真实时钟等待）。旧路径已重现首帧确实被 T4 驱逐、不能完成；新路径按下时消费已展示、仍有效的输入凭据，在对应已认证 peer 内保留**一个由主机求得的起始格**；松开时再查最新实际展示凭据，得 (72,64) → (88,56)。重复松开、另一地图、UI 切换、变投影、断线重连与已取消的旧松开不触发动作。操作期间不多保存 360 张帧，不接收客机自报世界格。
- 方案比较：单纯加大 32 帧环形表只推迟失败且增加每人开销；以松开时新画面重算按下位置会选错格；start 阶段拿主机核算值后只保留单个活跃锚点，可跨帧且不会复活旧会话。接线必须让 PointerStart、Cancel、Release 在本连接可靠有序；若按下包延迟到对应帧已过期，应告知操作未受理并重选，而非静默重算。玩法的最终结果幂等、权限与世界变更仍属 M1。
- 挂点（本机构建 ILSpy `--disable-updatecheck -t` 验证）：`RimWorldWaylith.Imgui.ImguiDispatch.RunInputPass` 先 Layout 后输入；Draw 则 Layout → Repaint。`RimWorld.UIRoot_Play.UIRootOnGUI` 按 base.UIRootOnGUI → 窗口与主标签 → WindowStackOnGUI → MapInterface.HandleMapClicks（designator、targeter）→ HandleLowPriorityInput（selector）执行。原 overlay 补丁是 base UIRootOnGUI postfix，早于这些地图／窗口处理，不能据此宣称“未消费的地图输入”。`RimWorld.Selector` 左键按下建 dragBox，松开选取；右键有小人时在**按下**就查询 FloatMenuMakerMap、可能添加窗口。此桥首版不冒称完整菜单；不得把 release 统一当原版右键入口，或把远程事件注入主机窗口。瘦端尚需来自实际生成、独立的 UI 命中/选择数据，不能在主机无/UI共享时启用。没有实际启动游戏或改动正式 Source。

## 1.7 真窗口提交门证据（只读核查，未装钩）
**结论：当前生产代码没有“本次地图确实进入窗口 present”的事件；有可关联的字段，不等于已接通。**
- `ClientReplayPipeline.BuildReplayFrame(int frameNumber,...)` 取当前 `snap = _latestFrame`，`ApplyLocalCameraOffset(snap.View)` 后返回 `MeshDrawFrame.Rent(frameNumber,...)`；此处的 `frameNumber` 是本端 FrameTiming.FrameNumber，与主机发来的 snap.FrameNumber 不同。创建时可复制 (本地连接代际, 主机会话 epoch, 主机签发 ViewStamp, 本地 FrameNumber, 本地窗口/表面代数, GUI revision, 最终 content rect, 资产/覆盖/矩阵/命中策略状态) 对照关联。禁止只存“最近一次收到/构建”或跨帧引用会回池的 MeshDrawFrame。
- `FrameRenderer.CaptureFrame` 按 feature 索引存 payload/active；`RenderFrame` 暴露 Timing、Present、GetFeaturePayload(index)、GetFeatureActive(index)；该 map feature 下的 `MeshDrawFrame.FrameNumber` 也能核对本端 FrameNumber。必须是本窗口、同一渲染目标生命周期、同一 capture、map feature 确实 active 且 payload 与该次候选相符；多帧在途和重复回放同一 host frame 均不能挪用别帧回执。目标断开或重建后失效；不把业务回执与渲染帧号合并。
- 真值陷阱 1：`RenderThread.RenderFrame(RenderFrame packet)` 在 `TrySubmitFrame()` 返回 NeedsResize/SurfaceLost 后请求重建，仍可向下 RetainSubmittedFrame 并 return true；出队、完成或 bool 不是显示结果。真值陷阱 2：`Waylith.Graphics.WindowRenderContext.PresentFrame` 的 SkipPresent=true 或 `PresentingWindow.BeginPresent(...).CanPresent==false` 两支都**直接返回 VkResult.Success，不执行 queue.PresentKHR**；因此 TrySubmitFrame.Success 或 PresentFrame 的 postfix Success 仍是假阳性。Windows 窗口路径中只有同一 packet 的这一条队列 present 操作真实发生且返回正常，才是当前最接近可观测的“提交到窗口呈现队列”；这**不是屏幕扫描完成，也不是证明用户看见**。未核出可靠的对应分支钩点时保持只读。
- T5 拟独占的是输入消费者及不可交互回退契约，不认领 RenderThread/主机/客户端共享接线。观察到窗口切换或失焦、窗口/尺寸/交换链重建、首帧不完整、SenderDeferredDraws 为 -1 或 >0、本帧缺图/回退、不支持的视坐标/本地相机偏移与主机签发图像不符、未取得成对原版 UI 布局/命中、没有实际 queue present、旧代/旧 UI/旧目标，均不发地图操作。FallbackTextureCount 等累计数不能代表特定帧是否完整，需逐帧证据。既有签发、可解码、已 submit、已呈现给用户必须独立表述。
- 瘦客户端无存档时的 `Verse.UIRoot_Entry.UIRootOnGUI` 调 DoMainMenu / windows.WindowStackOnGUI，并不调用 Play 的 MapInterface；即便本机 UI 能收到鼠标，也不能就此宣称已呈现原版殖民地界面。T4/渲染及原生 UI/选择须先提供上述正式数据，才允许生产接线；目前仅作者夹具，不开实机、不占正式 Source。

## T5-04：取消分发与呈现凭据适配（只在候选）
- 冻结于 `_Work/native-input/frozen-04/native-input`，依旧使用 T4 DE7C3C35…。运行 `dotnet run --project _Work/native-input/frozen-04/native-input/Check.csproj -c Release`，85/85、exit 0；checks.log 同目录；lineage.json `38C585F1B87C1A2D13AC09FA3CF48B1E965254783F23335AAC50143E98F27500`，Check.dll `41D7FEEC7A63FBA1E2AA9742C971CB3FB37874CA087E2D9F6AA64FC0ED90D96C`。frozen-03 不变。作者测试，非独立 QA。
- `NativePointerOutbox.OnGUI/FocusChanged/WithdrawDisplay/Presented/TryTake` 让实际 1.7 Event.Use 或夹具通知失焦触发 Cancel，而非测试直接调用主机取消。Start→Cancel→延迟旧 Up 无操作，下一次 Start→Release 仅产一条可执行意图；64 项排队上限不静默吞半个手势：退役连接并要求新代际，正式网络须执行这一退役信号。没有真实操作系统焦点切换，没有使用裸鼠标控制主机或进行网络发送。
- `PresentationWitness.Prepare/Complete/Withdraw/Bind` 联合 `PresentationInputConsumer.Sync`。准备本地帧 401 可对应主机 11289，先构造/排队不发证；同一已核准窗口中的实际 present 分支成功才可开放地图操作。输入线程采样前核同代际窗口，短暂断显又恢复也会保留一次撤销轨迹，防 UI 两帧之间复活旧手势。换窗/重建/表面丢失须绑定新窗口代际；连接退役清全部；未知完整性、缺图、白色回退、矩阵/布局不符、未有完整覆盖均不开放。测试中的 present 成败信号是**模拟**，未打开 Vulkan 交换链，不声称游戏窗口已经显示或人已看见。
- `LocalMapFrameProbe.Matches(RenderFrame, mapFeatureSlot, expectedLocalFrame)` 直接依赖真实 Waylith 的 Timing.FrameNumber、RenderFrame.Present、RequestRenderContextRebuild、GetFeatureActive/GetFeaturePayload 及 MeshDrawFrame.FrameNumber；原生类型已编译，没有安装 Harmony 补丁。正式生产候选必须由渲染所有者在自己的写窗核准：在本地 map payload 冻结时提供唯一绑定；在 RenderThread.RenderFrame(packet) 的同包同窗口范围内，仅在 WindowRenderContext.PresentFrame() 内实际走入 Queue.PresentKHR 且结果正常的分支提供 signal。不能补丁整个队列后将任意交换链当作当前客户的地图；证据不足必须继续只读。
- 正式接线的额外注意：如显式重新 Connect 创建新 StreamClientConnection，TCP ActiveGeneration 可从 1 重新开始；应以【连接对象生命周期 + 其内部代数】转成本消费实例的单调 LocalConnection，或为新运输对象新建整个输入上下文。不得跨两次显式连接把同值复用。对接 M1 的命令去重要求/可靠投递未改变；没有修改正式 Source、安装、读取存档或打开游戏。

## T5-05：显式重连的连接身份隔离（冻结，待独立 QA）
- 执行 `dotnet run --project _Work/native-input/frozen-05/native-input/Check.csproj -c Release`，作者 Windows 本地 100/100、exit 0。该目录 checks.log；lineage.json `EA2F1EBD9956FEA5BDCD2C5079738877B420496E89C392F390C5E74C0ED45175`；Check.dll `C730C2C4D97F9AD96519C6B3C739E5E7E10685A6888DA742CB55567C2B5954CE`。之前 frozen-03/04 不覆盖，无正式网络／GPU／双游戏进程。
- `ConnectionLifetimeBridge.Replace/Handshake/Lost/Remove` 用本地 transport 对象生命周期票据 + 该对象的内部 raw generation 接收回调，每次有效连接分配进程内单调 LocalConnection。夹具两个显式连接都是 raw=1、window=1、本端 FrameNumber=17，连主机的数值标签都可复用；旧 present、旧断线、旧 Start/Cancel、已按住未松开、过时握手不能影响新连接。新对象的本次 present 才能恢复；同一对象自动重拨 raw 1→2、迟到 Lost(1) 与窗口 1→2 单测。传输对象在此是替身，两次真实 TCP 建连接另交 QA。
- 对总板的精确生产分工提案，尚未授权，**仍无正式 Source 写入，默认不注册亦不拦截任何原版输入**：
  - T5 将来只拟新增 `Source/Input/NativePointerBridge.cs`、`NativePointerAdapter.cs`、`NativePointerOutbox.cs`（候选文件名 PointerOutbox.cs）、`HostPointerResolver.cs`、`LongDragLease.cs`、`PresentationWitness.cs`、`LocalMapFrameProbe.cs`、`ConnectionLifetimeBridge.cs`；要求 T4 可验证原生呈现、隔离原版 UI、授权、独立 QA 以及新的单写窗。以上任何一个未就绪均不启用功能。
  - 共享渲染交渲染所有者：`Source/Render/ClientReplayPipeline.cs::Connect/Disconnect/ObserveGeneration/BuildReplayFrame` 复制实际连接和本端地图帧绑定/失效；`Source/Render/MapRenderHooks.cs::ApplyAll` 可仅负责注册；拟新建 `Source/Render/WindowPresentReceiptHooks.cs` 在 `Waylith.Rendering.RenderThread.RenderFrame(RenderFrame packet)` 范围里核该 packet 的本地 frame、map feature 与同一窗口，在 `Waylith.Graphics.WindowRenderContext.PresentFrame()` **仅实际进入该窗口 Queue.PresentKHR 且结果正常的那一支**发布回执，不改游戏 DLL，不把其他窗口的成功映到本次拍屏上。正式方法若无法可靠配对，保持只读，不通过另一条全局 hook 兜底。

## T5-06：默认关闭、非游戏场景和出站前再次核验
- `dotnet run --project _Work/native-input/frozen-06/native-input/Check.csproj -c Release` 作者本地 119/119（含前述组合100，新增19项），exit 0。lineage.json `70E03AE8889940BCE6A2019A8CA539A6AD9AFDD30E0A06F2DBE5C770331C6208`；产物 Check.dll `A212C6030CE7CD38ED3F7CE84FC32C4364A33B0695CBE5B9A037F4CC3CAF235E`。同 T4 DE7C…；旧冻结不动。使用真实 1.7 Event 对象，角色、原版窗口、帧与授权由夹具驱动；并非真单机或双实例 UI 验收。
- `SafeRemoteInput`（另一个候选文件，现无正式注册）默认关闭。即使已有完成帧也不能发指令，直到本地明确启用、对端权限和可信帧均具备。单机/主机/普通菜单/世界地图/仍运行本地模拟/无会话 UI/原版菜单而非地图命中/无窗口呈现不能产生远程操作，且真实传入 Event.type 保持原值，没有 Event.Use。只有正式映射的远程殖民地图面可获地图输入；入口枚举不能把“联网时菜单场景”冒充原版殖民地 UI。
- `TryTakeForTransport` 是拟对接的唯一路线，不直接抽原始 outbox。按键释放后若尚未交给传输，失焦/换图/禁用会清掉积存的释放，只对本连接已交出去的按下发一次 Cancel。即使此后没有再次发生 OnGUI，发送前也重核窗口、地图、界面修订、呈现撤销次数；不会把早先排队的释放送到新地图。它不撤销在有效上下文中已正式接受的世界操作，最终结果由 M1 权威层管理。若将来启用，需要一个独立的 `Source/Input/SafeRemoteInput.cs`，与以前八件一起候选；仍不提前写入，仍不抢正式连接/渲染文件。

## 真双实例只读准备（此处没有实机运行）
`_Work/native-input/present-trace-draft/integration-delta.md` 记录待渲染所有者评审的三个插点（成功返回的地图 payload、同一个 RenderFrame、同一 WindowRenderContext.PresentFrame 的唯一实际 Queue.PresentKHR 语句之后）。观察器独立编译 0 警告/错误 SHA DA8AAC07…。未在任何正式文件或游戏注册，绝不捕获原版输入。后续只允许有界诊断，开发/模拟与实机窗口证据必须分开。

## T5-HOST-RETIRE：真实宿主锚点退役微型纵切
- 前置独立证据 `qa/ConnectionLifetime/frozen-05.json`：3 次真实 TCP、客机显式对象 A/B/自动重拨 raw 1/1/2 已隔离；但房主已收到按下后，仅换客机对象，旧宿主 lease 仍可解析。这个负对照是真缺口，不是原 100 或 119 个测试覆盖的功能。
- 专属候选 `_Work/native-input/host-retirement-01/{HostInputRetirement.cs,HostLife.csproj,Program.cs}`：使用同一个 T4 HostCameraControl.TryInspect(StreamPeer) 返回的 HostCameraSession，不信入包自报身份，不额外生成或签发 T4 ViewChannel。TCP PeerDisconnected 在 IO 线程只设提示；独立主机主线程 Sweep 用同个 StreamHostServer.GetPeersSnapshot + IsConnected、当前会话/epoch 与实际地图对象复核。不等下一张相机帧，即使漏了断线事件，所有 Start/Finish 都重新核对。明确移除、关联丢失或换图只 Close T5 resolver 和 Reset T5 lease，不擅自关闭 T4 渲染。若换存档后的地图 ID/尺寸碰巧相同但宿主地图对象换了，旧 offer 不再有效并等待 T4 旋转 epoch。
- 执行：`dotnet run --project _Work/native-input/host-retirement-01/HostLife.csproj -c Release`。严格限定显式 127.0.0.1 的 T4 bind-QA 版本 F8064E2B…（绝不 fallback 通配监听），两条真实 TCP / 9 个交叉检查：实际出现“裸旧 lease 仍能结算”的负对照；修正后即使不订阅断线事件，旧 release 必拒并销毁所属锚点；新 peer 可继续，地图同 ID 替换、过时退役消息不会误伤新 T4 会话。这里解析的是意图/格子，无游戏世界命令、无 Pawn 选择或实机授权。T4 正式 channel 仍私有；仅**测试**以反射取出同一个真实对象，候选库不反射、无受信绑定则默认拒绝。正式若采用，渲染/会话所有者先提供受限只读接口；生产还需把授权撤销与 M1 世界动作 Close 交原所有者。
- 运行日志 run-local.log，lineage `14DE9316E946D6B3CA3F437A9A4690CAC84ED142C1D28D2F6E8F0DE15FE0E5BD`；QA loopback 产物 `1D7B92CB4B3AA30610EB63205F1C3F9713A216BDE94D761F7FDC7B92BB817BC5`。另在**正式** C7D966F5… 联合 DLL 引用上只编译不启动，0 警告/错误，产物 `C97DA4133B3F70513F62027247215021D6B452B54B858E65AE2A2AEC6687C0B6`。作者实跑，待独立 QA，不与 06 的模拟数字相加。

- 双实例最小待接补丁已单列在 `_Work/native-input/present-trace-draft/local-window-trace.proposed.patch`，校验散列、4 件差异及入口见同目录 integration-delta.md/patch-stat.txt。完整 C7D9 私有源副本编译零警告/错误，候选 91510943…，未应用到生产。显式诊断开关和 T4 真实绑定器二者缺任一，均不装钩、不读取原版输入；目前没有可用真实 T4 binder 或双实例呈现票。
- T2 HOST-LIFECYCLE-10 × T5 HOST-RETIRE 真实联跑：`_Work/native-input/host-retirement-02/actual-loopback.log`。T2 frozen 434163FC…，同一回环端口 Stop A / Start B，两边都实际分配 peerId=1；在 B 的 host anchor 已有效时才释放 A 卡住的真实断链通知，A 的凭据无效、B 的 (72,64)→(88,56) 正确。实现仍是具体 server 实例 + StreamPeer 引用 + 真实 HostCameraSession 三重身份，裸 peerId 从未授予权限；当实际生产组合更换必须重跑。T2 的 LIFECYCLE-12 若引入显式 GapEpoch，需把 epoch 切换作为撤销全部未决输入并对账的门，不以通知重播旧手势。尚待该候选实际接口/验证，不声称完成。

## T4/T5 packet→window 诊断唯一最小契约
与 T4 书面对齐，T4-05 唯一来源是 `FrameSnapshotPacket.Region: RegionSource?` 原类型，不定义第二套 tag。未标记 = LegacyUnknown，不知道覆盖；已标的 Kind 只能 PartialTerrain / Unavailable，保留原 Considered/Hidden/Pending/Unsupported 和本帧 DeferredDraws，但无论是零缺件、全部已知分区或成功发到窗口，都永远 Interactive=false。真实窗口上下文、局部 RenderFrame 与 map payload 必须由实际渲染所有者一同交给诊断，任何 unknown 都不造替代窗口或猜 source stamp。
单一候选 `_Work/native-input/packet-window-contract/DiagnosticPacketBinder.cs`：TryRecord(确定的 RenderFrame, 已验证的 map feature slot, 完全相同的 MeshDrawFrame, 真实 WindowRenderContext, surface generation, 本次 FrameSnapshotPacket)，TryMatch 只签同一对象、同窗/代、本地帧，TryJoin 仅合并**独立** window observation；三层事实是“收到什么源→覆盖知多少→本物理窗口是否实际执行过队列提交”。无实际队列回执时不写已呈现，T4 的任何现存源都不能通过该诊断变成可操作。超过有界记录数时撤销本诊断而不是猜后继窗口，不保留 MeshDrawFrame 的强引用、渲染数组或纹理。实际双实例/夹具的 RunKind 由运行清单记录，不从源码/帧显示意图推导。
`dotnet build _Work/native-input/packet-window-contract/Binder.csproj -c Release` 对 T4 frozen route 67EA71EE… 与本机 Waylith 编译，0 警告/错误，Binder.dll SHA-256 9C6808052FB28F6160A9B445A99D5200D88B9650F611C3760EE9DD7C59E3A07B。没有实际引擎所有者发布 exactWindow+payload，也没有调用 TryAttachForQa，故没有实时窗口样本，更无输入权限。没有重复加合成断言或改变正式 Source。

## T2 HOST-LIFECYCLE-12 通知缺口与仍在线的长拖（T5 私有 HOST-GAP-03）
实际 T2 候选 DD9FD43F… 于同一显式 IPv4 回环监听，保持 A 的真实 TCP 会话，暂停慢订阅者，33 个正常短连接使 66 条成员转移合并并触发实际 GapEpoch 0→1。没有等订阅者回来：房主按该监听器同步 GetPeerLifecycleStatus / GetPeerLifecycleSnapshot，对仍在线的 A 撤销先前按下的 anchor；旧 Start、旧 grant、旧源帧不能越缺口。重新对账后只在当前 peer + T4 session + 新授予值 + 新发布 T4 帧上开启全新手势，放开得到新意图，未执行世界动作。公开聊天不可误报为“游戏中拖拽已可用”。
- 命令 `dotnet run --project _Work/native-input/host-gap-03/Gap.csproj -c Release`；实际复跑证据 `_Work/native-input/host-gap-03/actual-gap.log`（127.0.0.1:53683、33轮、66条）；产物 SHA-256 `4A617486206DE3A16FCBACB5DD84355630CDAEE904A45470DA8DFBB177FD974A`，完整 lineage.json 同目录。T2 跨进程/socket 生命周期与缺口是实测；T5 新 grant nonce、按下/释放与 UI 策略是本机内存接口，不是已经在线传输的玩法协议。未重新派发、改动 01/02/05/06 冻件或正式 Source。
- pending grant 绑定**这个** listener/真实 StreamPeer/HostCameraSession，不能靠裸 player/peer 数字；帧下限同一 T4 相机会话才可比较，别把旧地图的 1000 帧对新地图的第 1 帧。断开后的条目在名册修订时清理。现行图层未合并 LIFECYCLE-12，实际 M1 执行仍须在同一授权主线程上再次校验。未来若正式接入，先协商短命 grant 交付/确认并同时在 UI、权威层联测，不能由对端自行挑 nonce。 

## 短 notification gap 的在线手势恢复时长（HOST-GAP-04）
T2 DD9FD43F… + 原 HOST-GAP-03 实现不变；`_Work/native-input/gap-availability-04/RecoveryTiming.csproj` 仅用于受控回环。两位正常在线玩家 A/B 都早已真正建连，另一个连接的慢订阅判定被明确卡住，触发短缺口；在旧订阅仍未释放时，用**实际 TCP**给 A/B 各发一份特有新 grant nonce，再由对应客机通过现有 Ping 作为测试承载回显，核准确实由该物理 peer 回来。未添加生产包号；这不代表 T5 玩法传输已接通。
- 3 轮每轮两份旧锚点均取消，旧意图通过=0；每端新 nonce+新目标帧的新手势均只解析一次，重发同松开不生第二次；B 在额外约 200ms 后仍能再作新手势；两位一直在线，无长期锁死。
- 从主机同步观察到 gap 到两份旧锚点都被拒：2.148/0.138/0.084 ms。到新手势可解析：A 15.939/16.139/15.100 ms，B 15.871/16.097/15.072 ms。A/B 两份授予每轮确实过 TCP；坐标/UI/手势本身仍是内存夹具。不把这些本机数字称实际输入延迟、远网 SLA、游戏画面、世界动作或“零断联”。运行记录含 grant 入队、回显和解析独立时点。
- 证据 `actual-timing.json` SHA 514ED657B6861911063727E9F83532C1A718611A5DD6FBFF3485E484E0FF890B；RecoveryTiming.dll SHA 15FCFB1F7537D5262AEB4304159126347BCEA6DF04B383276880AB91C4756CCE；仅作者实测，供独立 QA 用新输出路径复核。

## T5 × T2/T4 联合冻结复跑（5CFE084F，作者 loopback）
- 输入固定 `_Work/lifecycle-asset-t407/build/RimStream.dll` SHA-256 `5CFE084F1796646C376ABBCCF1D27E083ECB0C6F4E52C9EAC328F286C06F3AA5`。是 T4-07 + T2 生命周期/精确 peer 资产候选（带显式 127.0.0.1 binder），不是已安装 RimWorld DLL；旧 DD9F/4341 证据均未覆盖。运行项目是 `_Work/native-input/host-lifecycle-5cfe-recheck/{retire,gap,availability}/Recheck.csproj`，只换被测 DLL，三个原夹具程序和 T5 实现原封不动。三项目 exit 0。同目录 lineage.json SHA-256 `429EC280C03F11E87BA25EDA92E0E9081DE68CA2FAA01168996EF6A599F8D7B6` 带每路输入/产物哈希。
- retire: 同端口 A 停止/B 重启，双方真实 PeerId 均为 1；A 的物理断线回调被拖到 B 按下后到达，仍只退役旧 A，新 B 解析 (72,64)→(88,56)。gap: 33 次正常回环进退使 66 次转移合并，在线 A 的旧锚点、旧授予、旧源帧全部拒；按 live roster 重发新授予和新帧才恢复。
- availability: A/B 全程在线，3 轮旧意图通过=0，两位都要从各自实际 TCP 新授予回显才能解析新意图。主机同步观察 gap 至新 A/B 意图：16.155/16.202、14.856/14.876、15.212/15.226 ms；B 追加约 200 ms 后继续，慢订阅仍堵塞。客机输入、显示凭据与地图投影是夹具，宿主生命周期/套接字/回显是实测；不证明 WAN、真实动作、其他资产测试或没有断链。

## T5 私有 M1 移动纵切（待独立复核；未集成）
- 路径 `_Work/native-input/m1-bridge-draft`；宿主真实 socket 接受的 **StreamHostServer 具体实例 + StreamPeer 引用 + T2 GapEpoch**，与 T5 的授予、当前地图对象、窗口代际、明确权限均另核一次。正常右键按下/松开只能使用同窗可信呈现和独立玩家选择：经现有 T4 MapCell 投影、从宿主按 peer 所持有的已准备选择取 PawnId，以宿主递增序号调用 M1。客户端点击包只含两段手势/呈现引用，不能直接给小人 ID、世界格、M1 序号；选择、目标格或授权变化前的旧 release 不补发。初始默认关闭，未提供视觉凭据/授权/同一 host+peer 不开宿主动作会话。实际 `NativeAuthorityLink.OpenNative` 只类型校验，未注册也没进游戏。
- 依赖：同一 5CFE084F…；原 `ColonyOrderSession.cs` `30445203A5E381C1509618383A88F023E2DEAAE244A6D574C1C7212009152D25` 与 `ColonyOrderAuthority.cs` `C3EA06675F6FD44FFF8F2414908A1BD53C71EB15F53674450DD05E398FE6526D` 内容只读复制，不动 M1 的 Source/Tests。使用实际 `ColonyOrderSession.Submit/Acknowledge/Close`；只替换世界动作端（无 Pawn、无存档），使用 UnityStubs.dll 的真实 Event 类型、不消费输入，窗口接受与加载完毕来自人工夹具（不是实际 Vulkan）。
- 一个普通右键动作跨两张**同一视口版本**的帧，A 的目标 (88,56)/Pawn 101 只触发一次；A 通常回执和 ACK 都真正走 TCP；重发 release 无新作用。A socket 仍在线但主机撤权，止于 `binding-not-live`；队列中握有原真实 C peer 的 release，C 物理断开后同样止于该门，世界会话打开 0 次。B 正常执行两次自身 Pawn 202、接收自己的回执，自己的选择没因 A/C 改变。默认不启、其他 listener/peer、仅提交未呈现、零交互的部分覆盖都拒。有界桥接用一个未确认回执挡下一次输入；确认不跨会话，未实现掉线后回执恢复、真实授权颁发/正式注册和原版 UI/渲染凭据提供者。
- 构建作者 Windows 本机 0 警告 / 0 错误，实跑 exit 0：`M1Bridge.dll` SHA-256 `43E7DAEC7BE12E2665612910301DD3E563050AFD29CC3CAFFAB5D0C8E5383AC6`；`actual-bridge.json` `4753AD6FBE3988CBB72F6D5FE4263803B81FABAC01B34C12D6126566465955B3`；`lineage.json` `F8E0CAFA30CAD3F2E54590A48F7F28D28414C80B2A2CEB399EC266A370CABC4F`，完整已测证据与复核命令见 `RUN-BOUNDARY.md`。无需也不申请本项目实机，原 T4 PartialTerrain / Unavailable / LegacyUnknown 始终不能互动；没有新增正式包或写入 Source。

## T5 单收件→独立更新阶段（0AC1242F 私有候选）
- 完整路径 `_Work/native-input/single-ingress-draft`，父冻件为 5CFE084F… 的私有复制。候选 `build/RimStream.dll` `0AC1242F81133397ECABF29F26154A948D6BC0467EBDCACD846E8CE651A4C901`，构建 0/0；夹具 `IngressChecks.dll` `920123B2676B126D6B04147CE52C2B463C19E670C5E9B1014F72E881E965D0FB`，`fixture/actual-ingress.json` `3CE09E18EFFC077879D13E68C09D28FBDA090A23237F07929591C71EC92D5967`，exit 0/7 组。旧冻件不动。
- 精确读写边界（全部是私有副本）：`Source/Net/StreamTransport.cs::{IncomingPacket,StreamPeer.RecvLoopAsync,StreamHostServer.AcceptLoopAsync}` 仅进程内附真实入站对象与该 listener 的入队 GapEpoch；不改线包或默认 bind。`Source/Viewports/CameraControl.cs::HostCameraControl.Pump` 保留唯一宿主 TryDequeue 循环和 ClientCamera 原路径，新增仅暂存端口（现有两参数入口传 null，维持原行为）。新增独占 `Source/Input/HostIntentDispatch.cs` 只暂存，不从渲染执行世界。**不动 HostCapturePipeline/共享 Render/生产 Source/原 M1 或实机**。
- 真实 127.0.0.1 的 A/B 相机在默认关闭、正常、单人/整体堆积及换地图后都继续；队列 8/人、32/host、最多 8/合法更新。最后 44 次夹具消费只发生在模拟 gameplay update，渲染 0；第五个正常在线连接即使移动事件被限额，镜头仍推进。在线权限撤销、源视口不匹配、真实旧 peer 断线，都不能提交，B 可继续。33 个正常进退形成实际 Gap 0→1，已暂存与仍停留于原 TCP Inbox 的两个旧动作皆确认拒绝，更新步骤只有新的 B 可交。栈移交不等于 T5/M1 授权，尚无生产拒收发送/重放、未重新限制原始 TCP Inbox。
- 真实本机 1.7 ASM 2C732907… 静态确认 `Root_Play.Update→Game.UpdatePlay→GameComponentUtility.GameComponentUpdate`；Entry 也调通用组件，正式必须另核 Playing、主线程和确切 Game/Map/会话。同一窗口尚未开放，实际游戏更新 hook、真实 Present、独立 UI 取证/可信本图选择、原版移动与回执仍未接。所有拟挂点、回退与新目录运行说明见同目录 `RUN-BOUNDARY.md`。兼容岗另测旧 kind2 真镜头入口，不用本夹具替代未知/降级源读取的实机票。
- 补原 M1 bridge 独立 QA：`qa/M1Input/m1-5cfe.json` 在 43E7DAEC… + 5CFE… 三轮，A 的替身所选 602→(72,64)，B 的 855→(88,60)/(80,56)，正常各三次真 TCP 确认、零重复，撤权/真断线拒。此票只归原 M1 私有候选；本单收件还未组合原 M1 或实机。

## H+A 专用只读 trace 接线证明（C4128C29；未启动实际游戏）
- 冻结基线由总板裁定 **362F6DA8834482A59DC611B4D5C5ABCA0910563B5D255E9CC845A4E7A41392E5**（精确 18 源，经总板 inputs.json 校验）。私有目录 `_Work/native-input/ha-readonly-trace`，候选 `C4128C2975AEC8B37998B8C7B8D2F168947F35FD0E1D880563C6D09BD1C6F075`；不从私有 0AC 引入 Net 来源戳、Ping 或移动暂存；未带 7BEF startup、M1、真实游戏 hooks。没有部署或接线进任何正式源码。
- 私有仅改 `HostCameraControl.Pump(..., trace)`：原相机路径执行后给分支事实，单 TCP 入口、默认 null trace，同一时间没有第二次 dequeue；`ClientReplayPipeline.BuildReplayFrame(..., trace)` 在成功返帧前取**这次**实际 snap 的来源事实，不能凭“缓存最新”或手工填完整。增加诊断文件 `Source/Diagnostics/{HaReadOnlyTrace,PresentTrace,DiagnosticPacketBinder}.cs` 与本地 Brutal.Vulkan 只读引用。所有采集入口是观察对象，无 transport send、无输入拦截、无注册及世界修改。正式观测锚点和回退见同目录 `H-A-TRACE.md`。
- 构建 0 警告/错误、夹具 exit0（3组）。真正 TCP 三条相机请求走原分支，显式观测的两条有事件，默认的第三条不记；来自固定历史真字节的 untagged (含 tag1=0)、PartialTerrain (含全地形-0缺口)、Unavailable 均只读；1.7 UnityStubs Event 对象保持原类型，空窗口与缺 Play 上下文各自有拒因；采样没有实际窗口 accepted 或 HostPlayUpdate 阳性、没有移动、没有 ACK。JSON `EE2E780A98F4C6E078684AB6945DAB9094AED541445FD7F220C3FBD5AA71F4E1`（fixture/actual-readonly.json），夹具 DLL `355BBCEEFFE03D3355A297E42A93E6B7EEFD68B6CB68D3B28B7196D1A0A810D8`。
- 执行顺序：总板冻结只读 H+A 专包及获准的显式回环、测试档和两个窗口 → 原版 GUI/左或右键只听不拦，证明原相机不退化，分别观察真实窗口与正确房主 Play 更新，核窗口关闭/降级/切窗/断线再进入仍只读 → 确切生效许可与完整权威景物/原 UI/每玩家选择/授权真实入口和可信呈现缺一不可 → 另在原 M1 所有者负责的新窗与版本下才进行真正动作、回执、去重及恢复，不能拿本 trace 充当一次可玩验收。

## H+A 私有显式回环组合（141E，仅离线构建）
- 总板 362F 纯18件 → 自有 C412 诊断 → `_Work/native-input/ha-trace-loopback-combo`（单独 SHA `141E09991CE35B0B70FE8F5EB8ECBBED7291E5216E00FCAB996C4B7F382DC972`；构建 0/0；未执行 DLL、夹具、监听或游戏）。从己有 C412 精确只变 Host/Client 启动护栏和 Runtime 的 3 个私有文件，加 `Source/Diagnostics/HaPrivatePolicy.cs`；Net BCC16240… 不变。不引任何未批准的 A089/7BEF/0AC。仅私有副本，未修改正式源码。
- 必须明确一次 `-rimstream-qa-loopback` 才允许 Private Host 显式绑 IPv4 Loopback、Client 连字面 127.0.0.1；缺/错/冲突的参数在 Stop 或更换角色前拒。另旗 `-rimstream-qa-present-trace` 才开本试验源/镜头分支被动取样，默认不分配、不消费 Event、不执行 M1。真实 Present 仅接受目标 Waylith 哈希与唯一 Queue.PresentKHR 的准确路径，要求同 packet/实际 map slot 和确切 window/surface；绑定、实际回执/原版 Event、Play 只读 hook 未装、未观察。没有用假完成或源码推导替代可信 trace。见同目录 `PRIVATE-COMBO.md` / `lineage.json`。

## Waylith 实际 map packet → 窗口 Queue 观察链（私有仅静态）
- `_Work/native-input/native-present-link` 候选 DLL `2E4C47C280777EE1C566DB67B6EF511C86414D6FAB38026A1FFB59CFF17DC0F5`（离线 0W/0E）；`static-anchor.json` `B401C8D5B35064627E6B13ED0F9F0A4A9404952687187C6CC76F40FF9D2BA37D` 对真实本机 IL 核单一调用及两条不触队列的假 Success，未加载候选/JIT 动态补点，无游戏和真实窗口票。
- 原生 anchored：FrameRenderer.CaptureFrame 同一个 features[i] 写同包/原生 MeshDrawFrame，再由 RenderThread.RenderFrame 只读同一 WindowRenderContext 执行准确 TrySubmitFrame；GraphicsDevice 的确切 PresentFrame 委托作用域，排除 BeforeSubmit 的二次调用；仅唯一 Queue.PresentKHR 正常回返可见阳性。候选以确切对象 / 真实 map slot / 活位 / window 及 rebuild/recreate 前后一致判同，匹配缺失/窗变/多次/重入不合成成功。无可调用的游戏操作接口、默认无注册，只有显式双旗、原 SHA 和方法指纹以及未来另批启动才可尝试附加。
- **只解决本端链路候选**：原版 native payload 真呈现还未运行；T4 解码选中的宿主快照 origin 与本端同一 payload 跨链证据仍缺，始终 `TrustedHostFrame=false` 和 `Interactive=false`。未把候选搬进 0D7B/141E/H+A 运行基线；接口和确切挂点见 `NATIVE-LINK.md`，正式 Source 没动。

## 客机 exact FrameSnapshot→本端 Mesh/RenderFrame 旁观（A3EE，未进 H+A）
- 只在 `_Work/native-input/replay-payload-link` 私有 0D7B 同 18 源复演，`build/RimStream.dll` `A3EE09076B3700C4C9D9402A30358998A61C3688136769A239EE3BEBB92C0B83`，构建 0/0、3组 Windows 本机回环 exit0，`fixture/actual-replay-link.json` `4C46FA7A3DAB2D7DC49EDA28EBD45594C840795931E6D5B60DB3955A4E4D9C8E`。有真实收包与原本客户端切源/选择器，不是原生输出或 host 真写；夹具 CPU 创建 Mesh 仅测试负态/接口，NativePacketMatched=0。
- 只修改私有 `Render/ClientReplayPipeline.cs`（1EFCF8D6… → 0DB9766F…）：无 caller 的 AttachReadOnlyPayloadProbe，`AwaitSource`／`Disconnect`／`ObserveGeneration` 攻守，原 `PumpIncoming` 真接收后拿 inner bytes SHA，原 `BuildReplayFrame` 用实际 `snap` 构造返回对象的瞬间附证。不改原选择语义、线上序列或任何窗口内容。新增 `Diagnostics/ReplayPayloadLink.cs` F71E697E…，当前 1CD0/4D5C/2E4C 都不复制或调用本候选。
- 同 #404、同 SHA 重复接收仍要不同接受 ID；真实入队切源等待期间的迟到旧数据不成凭据；两次明确 Connect 都 raw=1 也不能共享本地仅增长 stamp。必要原生证明要求同一个真实 packet + canonical map slot/对象 + exact Mesh 构建 birth + 活位，绝不能凭重复编号。以后关联必须把 exact claim 同期送给真正 native present 观察复核；现在没有真实 frame/present 关联、没有宿主确切写完成或任何授权，世界和 Event/M1 未动。复核和接线详见 `REPLAY-LINK.md`、`lineage.json`。

## 宿主内层 SHA 写完成（AB688 私有候选，不进首个 H+A）
- `_Work/native-input/host-write-payload-link` 基于纯 0D7B，私有 DLL `AB688DAAACA55168D10829F0D4DAC071C588076E784CD3D397C39A007C7EE22D` 0W/0E；真实本地 `fixture/actual-host-write.json` SHA `BBCF123FA348A40DCABABDBB7D75E79095A5C58D9B27AD6ABFC2DA8271DD95AA` 两组 exit0。CPU 夹具从实际序列化输入经实际 StreamPeer 队列和 TCP 回环 `NetworkStream.WriteAsync`、不使用真 Game/HostCapture 画面。暂停在 reserve 后且真实 write 前：没有回执；同键未发尾被替换的旧帧无回执、胜者摘要和真接收内层字节相同；普通相机可靠包相对顺序保持，另一条未观察流仍写。两份完全相同 raw bytes 分次写均有不同观察序号。C 真断开在写前、两个挂起均无回执。
- 精确私有观察点：`HostCapturePipeline::SendTerrainToPeer/SendFrameToPeer` 对刚产出的 immutable `StreamSerializer.WriteFrame` 原 inner byte[] 只在明确挂一个活 listener/peer 探针时附 metadata。A089 `StreamPeer.TryQueue` 同 _sendGate 槽替换 wire+观察项（新项无观察须清旧），`SendLoopAsync` 同锁保留精确二元，只有原 `WriteAsync` 正常回返才给本 peer 的只读 channel 放行；业务 send/queue/codec 不变，writer 线程不做 SHA/I/O/同步阻塞，审计端读取时算 SHA。16 个只读样本、每 raw ≤1MiB；丢弃/超限不能签证明。无默认注册，不承诺远端收到/选中/显示。
- **首个 H+A 保持无此 observer**。没有宿主完成、客机确切已选、本端真实 Present 三者的同包且已配对单连接证据，设 `HostSendProof=NOT_WIRED`；客机实际 Present 只可降级分项为本端实际Queue，画面对齐不代表同包。Host LocalHostPeerStamp/ObservedWriteOrdinal 是其本地诊断索引、与 A 的 raw generation 不直比；相同 SHA 有歧义时不得靠时间猜。未动正式源码、游戏、输入/M1，无生产写窗。

## 私有 H+A 双旗 caller + 本地有界导出（510A，仅离线）
- `_Work/native-input/ha-approved-local-export` 固定 49A8 复演，构建 0W/0E，候选 `510A667A7E810CAA4527711FD21BF009DE362ED28CE4C46D27E7CD160523AD5F`。现有 UIRoot 主线程仅加双旗 gate；只读角色/cached Verse 根和约束下，由 A 的确切 runtime caller 安装原 49A8 原生探针，H 不装客户端钩；默认无新注册、原版输入无人消费/没有玩法/M1/网络新增。新增 `Diagnostics/HaApprovedLocalExport.cs` + 4 件既有私有文件窄差异，生产任一文件未动。
- 实际 1.7 `GenFilePaths.SaveDataFolderPath` 使用已解析 `saveDataPath`；先明确 -savedatafolder 且同原生 cache、批准顶层 `approved-ha-run.json`（case/role/endpoint/SHA + schema/approved）、角色及本地端口在真实正在运行的私有 H/A 之一、triad-runs 新测档隔离、Receipts 预存在且空、无软硬链接。固定 `host-readonly.jsonl`/`client-a-readonly.jsonl`、CreateNew，后台限256行/256KiB/20s，结束只停采集，包装透传。HostSendProof/PlayInputProof 恒 NOT_WIRED，窗口阳性只可据确切原生回执，本轮没有真实记录。
- `PRIVATE-EXPORT.md` 有精确 schema/调用点/复跑前提；`lineage.json`、`review-only-normalized.patch` 给总板审。未生成任何实际 marker 或槽，不启动、不部署、不做生产操作；Host 真实 WriteAsync、真 UI/世界以及今天实际结果均 NOT_RUN。


## 第二阶段 host 实写只读候选 2728（独占；不进入 4372/510A）
- _Work/native-input/host-send-approved：基底 0D7B exact 18 项 + AB688 已验三项，现 21 件。DLL 2728D780A73B6FB4BC0B259D5CFD111BC37C8552DDC44446E640450739A253AB 0W/0E；lineage.json SHA 9F9481940427FADDD0A3E623B72796395A7A5C7881C70FF6E5D2074020348FE8；review-ab688-only.patch SHA 0278B5E696D6A19E41B2D4B183DEEF1A993D9A5E47ED376903778AA9C3EE26B1。仅私有两新增 Diagnostic 和五件改动：AB688 Link/Net/Host、原有 UIRoot 旁观与 host-only 启动守门；正式、4372/510A、其他代理文件未改。
- 双旗均精确，半旗或错旗不回退 wildcard；实际只有 127.0.0.1、两端实际端口、同一 listener+peer、membership+gap。独立预先批准 qa-…-h-a-send/host、顶层六字段 approved-ha-host-send.json、初始无输出、真实 Verse 缓存与 argv 同根、Windows 目录及文件 handle 校验；独立固定输出 Receipts/host-send-readonly.jsonl 不覆盖，不创建目录。只记录原 NetworkStream.WriteAsync 已成功返回的 immutable raw payload digest、视口来源和序号，16 项队列、1 MiB/项、256 行/256 KiB/20 秒。旧作用域不给别的 peer 发证。未注册输入、帧呈现或 M1/写世界。
- 真 TCP 作者三组 PASS：fixture/actual-stage-two.json SHA 4820605230CDBAD5966855C1D12D4D81FBBA6A044987D442AB7DD19E0C69AFD1（同一 DLL 列于清单）；未写、被替、真实先断不给回执；A/B 同 host 端口且同帧/源/digest，因不同的真实客机 socket，回执不能混用。另有真实 Windows canonical file/硬链接拒绝和输出上限。复跑与例外见 STAGE-TWO.md。夹具手动构造合法 FrameSnapshot；不宣称原 Game Capture、实际数据根/导出挂点已实测、被客户端接收/显示或可用联机。未造真实 slot/marker，未启实机，首个 H+A 仍 HostSendProof=NOT_WIRED。

