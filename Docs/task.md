# RimStream 开发任务：RimWorld 1.7 同图多人共同游玩

**当前是联网只读回放原型，不是可玩的同图联机。** TCP + LZ4、资产传输和地图帧回放已有代码，不是纸面方案；但主机取出上行包后直接丢弃（Source\Render\HostCapturePipeline.cs:61–70），随后把同一地图帧传给每个客机（同文件第 79–93 行）。客机只消费三类资产和帧快照（Source\Render\ClientReplayPipeline.cs:73–100）。连上主机、看到小人或平移画面，都不证明客机能指挥小人。

**产品目标是多人同时操作同一张地图、同一个殖民地，功能不低于现有同类联机模组。** 相机、选择、窗口、拖框和目标选择属于各玩家；小人、蓝图、库存和结算结果属于同一个世界。保留主机权威模拟与瘦客户端：客机不必另跑存档或采用锁步，但必须能通过自己的正常游戏界面改变主机世界。第一项可玩交付是下文的 M1，不是完善观看模式。

核查对象：Docs\01_Engine_Research_And_Architecture.md、Source 下的当前实现，以及游戏安装目录 D:\Steam\steamapps\common\RimWorld 中的实际程序集。Version.txt 为 **1.7.5028 rev893**；RimWorld.runtimeconfig.json 指定 **10.0.15-waylithclr.dev**，与架构文档一致。以下引擎出处均为直接反编译该构建的类型和方法，可用 ILSpy 在对应 DLL 中复查；没有把历史截图、编译通过或 API 存在当作双端实测。

## 并行协作（当前分工）

**提交提醒（会话、视口、原版输入、兼容、独立 QA、集成六岗）：** 首个 Git 基线建立后，各岗从该基线在独立工作树和分支提交自己认领的后续改动，不在共用目录切分支或暂存他岗文件。初始快照已包含的内容不必重复提交。请在各自子板回填分支、提交 SHA、实际验证结果及未测范围，供集成复核；没有新增改动则注明，无需空提交。测试与任务板只在本地提交。[公开仓库](https://github.com/sanguodxj-byte/RimStream) 仅收 Source 下已复核的正式 C# 源码和工程文件，由本地 public-source 分支推送到远端 main；不要把本地 main 的历史合入公开分支，也不要推送岗位分支或标签。临时产物、游戏程序集、存档、日志、截图和凭据不上传。

| 工作项 | 认领方 | 写入范围 | 状态与对接 |
|---|---|---|---|
| M1 主机玩法动作：移动、普通墙蓝图放置与按实体取消 | 本会话（权威执行） | Source\Gameplay、Tests\Gameplay；本行与 M1 接口说明 | 主机模块已交独立复核：Release 构建通过，31 项会话检查、6 项原生组件检查通过。尚未接到客机输入，未做双机实测。接口与指纹见下方 M1-A01。 |

### M1-A 权威执行对接（本会话单写）

- 给 T2／T4／T5：本层只消费**主机在该玩家会话内已校验的语义动作**，不是接收鼠标坐标或反序列化对端提供的 CLR 类型。T4 的有效已展示标签与 T5 的 UI 修订、命中、选择由上游核验；不得将网格 ID、玩家自报命中或本机 TCP generation 当作权威标识。地图与实体使用 map.uniqueID 和 thingIDNumber，0 合法。
- 本地接口（非线协议）：主机在游戏主线程调用 ColonyOrderAuthority.Open(hostEpoch, map, stillAuthorized)。map 来自当前游戏；stillAuthorized 由主机确认该玩家仍有权操作此殖民地，不能由客机提交。随后调用返回实例的 ColonyOrderSession.Submit(hostEpoch, sequence, order)，order 为 MovePawn、PlaceWall 或 CancelWall。一个已授权玩家的一条主机绑定使用一个实例。操作序号自 1 连续，和手势序号、视口序号、游戏 tick 分开。确认已收到且连续的回执后调用 Acknowledge(epoch, throughSequence)，断线在主线程 Close。未确认回执不挤掉，满窗退回 AwaitingAck，接线方保留原请求待确认后重试。
- Recorded 表示结果已记账，不等于世界动作成功；Replayed 返回同一结果而不再执行；重复序号但内容不同拒绝。只保证一个活动绑定内不会二次执行。重连后不能给旧动作换个新序号盲发；跨代恢复／持久回执属于另项。当前未更改任何包号、网络 pump 或 UI 文件。

**M1-A01 交接给会话、视口、输入、集成与 QA（2026-12-09 22:16 UTC）：主机模块待独立复核，未接生产上行。**

| 语义动作 | 主机实际执行 | 回执边界 |
|---|---|---|
| MovePawn | 同张当前地图的单个已征召、可受控殖民者；按原版移动选项校验可达性并处理 Goto 工作，只采用该玩家的排队键。 | Applied 表示工作已接受或按原版结束当前移动，不表示小人已到达。不处理离图、商队或多选编队。 |
| PlaceWall | 单格普通墙；使用会话自己的建造指定器，检查可用材料、规则和落点；不走上帝模式或瞬建。 | 在格子里找到本次产生且材料匹配的玩家墙蓝图才回传其实体 ID。原版动作已调用而结果无法确认时，不盲目重试。 |
| CancelWall | 用地图、格子、实体 ID 和墙定义定位，在核实归属与原版取消许可后只取消这一张蓝图。 | ID 已失效返回 TargetGone，不取消同格替换物。 |

- **作者复验：** .NET SDK 10.0.401、RimWorld 1.7.5028 rev893，全工程隔离 Release 构建 0 警告、0 错误。31 项会话检查覆盖双玩家同序号、重发只执行一次、权限失效、错线程、回执满窗与动作异常；6 项组件检查直接使用游戏程序集，验证蓝图 ID／位置／定义和主机输入事件的异常恢复。组件夹具没有运行游戏世界，不能代替双机或独立 QA。
- **QA 复跑：** 从工程根目录分别执行 `dotnet run --project Tests\Gameplay\GameplayChecks.csproj -c Release` 和 `dotnet run --project Tests\Gameplay\Native\NativeChecks.csproj -c Release`。证据：[全量构建](..\_Work\gameplay-m1\m1-a01\build.txt)、[会话结果](..\_Work\gameplay-m1\m1-a01\session.txt)、[原生组件结果](..\_Work\gameplay-m1\m1-a01\native.txt)、[输入指纹](..\_Work\gameplay-m1\m1-a01\inputs.sha256)。构建前后源码清单一致。
- **集成指纹（SHA-256）：** ColonyOrderAuthority.cs 为 c3ea06675f6fd44fff8f2414908a1bd53c71eb15f53674450dd05e398fe6526d，ColonyOrderSession.cs 为 30445203a5e381c1509618383a88f023e2deaae244a6d574c1c7212009152d25。全工作区诊断候选 [RimStream.dll](..\_Work\gameplay-m1\m1-a01\RimStream.dll) 为 cf12b7359c2ed22a0ff775fe8966c02f894856e0353cfc22a486c39d505691ac；它不是纯 T4 候选，也不是部署授权。
- **下一步接线：** 会话岗提供可信玩家、每次连接的新代际及实时权限；视口和输入岗在主机用实际已展示的视口、UI 修订与该玩家选择解出实体或格子；集成岗在独立于出帧的主线程输入阶段调用此端点并回传原序号结果。任一前提缺失则保持只读。正式链路接通后，QA 再从两个玩家界面验证实际到达、蓝图创建／取消、主机选择不变及中断恢复；本轮未启动游戏、访问存档或部署。

## M1　第一项可玩任务：两人在同图同时操作

**缺的是玩法层，不是换一种传输协议。** Source\Sync\StreamProtocol.cs:71–91 的帧里是网格、材质、矩阵和相机，没有可供下单的小人、地图或格子标识。两个小人可以使用同一网格；不能把 MeshId 当作小人 ID。只把客机鼠标送进主机的当前窗口也不行，那是两个人抢一套选择和焦点。

1. **建立玩家会话。** 一条已接受的连接绑定一个玩家和一次连接代际。主机玩家也有自己的相机、选择、窗口栈和目标选择器。先取 T2 的可用首帧、T4 的同图独立视口、T5 的正常游戏输入；不用等水面、静态增量或 QUIC 全部完成才验证玩法。
2. **接通权威执行。** 客机从自己的游戏界面发送带序号的操作。指针事件绑定当时展示的地图、视口和界面版本，由主机在该会话中命中目标；已经能表达为游戏动作的，则传稳定的实体标识或格子。两条路径不重复执行同一操作。主机在独立于地图出帧的主线程输入阶段校验身份、权限和当前目标，按顺序走原版操作入口；拒绝或已处理的操作有明确回执。视口能丢旧帧，已接受的玩法操作不能随旧帧一起被丢弃。不能把网络包变成任意方法调用。
3. **让结果回到双方。** 向发起者返回执行结果，并让所有相关视口呈现同一份权威世界变化。两人同时对同一对象下令，按主机次序及原版有效性检查处理；不通过限制玩家只能操控预分配小人来回避冲突。暂停时仍处理原版允许的界面操作，不多跑一次地图更新。断线或退出只清理该会话，不劫持主机鼠标或关闭另一人的窗口。

**可玩验证（待做）：** 用两个独立进程，主机打开殖民地，客机中途加入同图。两人镜头移向不同区域，经各自的原版界面分别选择不同小人并下达移动命令；在主机世界核对两名小人各自得到正确目标并实际到达，而不是仅出现移动标记。主机保持选中自己的小人时，客机在空格放置一段普通墙：主机世界应只有一个位置、材料均正确的建造蓝图，双方移到该处都能看到；客机取消后双方均不再看到它，主机选择不变。再覆盖操作重发、目标已失效及拖动中断线，检查不重复生成、不误作用于另一目标、原版控制可恢复。1.7 实际入口可对照 Assembly-CSharp.dll 的 **Pawn_JobTracker.TryTakeOrderedJob** 和 **Designator_Build.DesignateSingleCell → GenConstruct.PlaceBlueprintForBuild**；开发工具直接改世界不能代替玩家输入验证。

## 功能对标：M1 跑通也不等于成品

同图共管直接对标 **rwmt/Multiplayer**。其[创意工坊说明](https://steamcommunity.com/sharedfiles/filedetails/?id=2606448745)列出共同完成一局游戏、LAN／Steam／直连、可选殖民地异步时间、多派系测试功能、Steam 配置与创意工坊模组同步及兼容 API。参照源码还能核对[游戏操作注册](https://github.com/rwmt/Multiplayer/blob/4a3be276bbf90cc597abfa5b299935ca8eeeb285/Source/Client/Syncing/Game/SyncMethods.cs)、[商队编组会话](https://github.com/rwmt/Multiplayer/blob/4a3be276bbf90cc597abfa5b299935ca8eeeb285/Source/Client/Persistent/CaravanFormingSession.cs)和[重新加入](https://github.com/rwmt/Multiplayer/blob/4a3be276bbf90cc597abfa5b299935ca8eeeb285/Source/Client/Session/Rejoiner.cs)。对比玩家能做什么，不要求照搬锁步机制；这些是功能依据，不是参考模组在本机 1.7 上的测试结果。

| 待逐项对测 | 要检查的操作或结果 | RimStream 当前差距 |
|---|---|---|
| 同图指挥 | 各自选择、右键下令、征召与战斗、建造／取消、区域指定；另一人不必让出控制 | 只有同一主机帧的回放；没有客机玩法执行 |
| 殖民地管理 | 工作优先级、生产账单、研究、政策等由普通玩家从各自面板修改；另一人看到同一结果 | 没有独立的游戏窗口或权威修改链；不能靠少量自制按钮替代 |
| 跨界面与世界 | 交易、编组商队、任务确认、多地图和已支持 DLC 的操作；双方可在不同界面，一次交易不能重复结算 | 地图快照不包含这些交互；需处理多步会话、确认与取消 |
| 时间与派系 | 同图暂停／变速的共同结果；分别对测可选的殖民地异步时间、多派系及权限边界 | 独立镜头不是独立游戏时钟，也没有派系会话 |
| 开局与续局 | LAN、Steam、直连；加入进行中的游戏、重连、保存并重新开房，核对世界和玩家状态；玩家列表与聊天 | TCP 连接和自动重拨已有代码；不等于热加入、续局和协作功能已完成 |
| 模组生态与人数 | 按参考方实际可玩的 DLC 和模组组合验证完整操作；对照兼容状态、适配接口、Steam 配置与模组同步；从双人扩到多客机同时操作 | 资源能加载不等于模组按钮能用；没有功能持平或多人承载的实测结论 |

这张表是对测入口，不是最终功能白名单。对参照模组实际可用的每一项，固定参照构建、DLC、启用模组和玩家权限，以同一场景分别记录“参照结果／RimStream 结果／缺口”。未核验记为待测；参照能操作而这里只能观看、只能由主机代点、只能轮流控制，均算缺口。不能用已接线的命令数量或一组演示案例宣称持平。

## 架构文档逐项核对

| 原文位置 | 1.7 代码证据 | 对工程的影响 |
|---|---|---|
| 第 12–22 行：渲染捕获、动静分离 | Waylith.dll 的 **MeshDrawSubmission**：BeginCapture 和 UsePropertyArena 设置线程静态字段，Enqueue 分流普通命令；作用域退出是置空，不是恢复外层。SubmitPersistentSource 仍写共享列表。CaptureSnapshot 返回缓存快照并轮换命令缓冲和属性 arena。 | 捕获不是每玩家渲染器，也不是可嵌套的全帧截获。主机线程的作用域不传给作业线程。若异步编码，应先复制有效命令及其依赖，不能在网络线程持有引擎数组、arena 或池化帧。 |
| 第 18–21、69 行：Section 等同于持久源 | Assembly-CSharp.dll 的 **Section.DrawSection → MapDrawLayer.DrawLayer** 默认对已完成的子网格调用普通 DrawMesh；UnityStubs.dll 的 **UnityEngine.Graphics.DrawMesh** 将其送入 Enqueue。另一条路径中，Waylith.dll 的 **PersistentDrawCallSource** 有进程内递增 Id，Commit 只翻转双缓冲，无内容版本。 | 静态地面也可能出现在 Commands；不能用 PersistentDraws 的数量代表地形覆盖率。要做按源增量，需在快照的 PersistentSources 仍保有源身份时取数，不能从已经摊平的成品列表猜回来源。 |
| 第 24–33 行：资源标识与动态纹理 | Waylith.dll 的 **Mesh.MarkCpuStorageChanged** 增加 Version 并请求上传；**MaterialBinding.Update** 还处理全局状态和解析后资源。**Texture.GpuResource** 仅在 GPU 引用改变时增加 ResidencyGeneration。Assembly-CSharp.dll 的 **PortraitsCache.Get** 返回 RenderTexture；UnityStubs.dll 的 **RenderTexture** 使用 CreateUnbacked 建立核心纹理。 | Mesh 的版本可作会话内线索；材质版本不能代替依赖纹理版本。驻留代数不是像素修订号。肖像可在同一 GPU 目标上重绘，不能假设有可发的 CPU 像素；同名路径也不是内容相等的证明。 |
| 第 35–44、52–56 行：UI 快照及上下文 | RimWorld.dll 的 **ImGuiHost.Activation** 保存与恢复 ImGui 上下文和 GuiBackend；BeginFrame 按帧号复用快照槽。**ImGuiVulkanRenderer.Render** 把非负 TexId 用作本机描述符集，负值索引本帧 MaterialDraws，后者还有 FallbackTextureId。**ImguiDispatch.DispatchInput** 仍读本机 Input，默认派发到当前 UnityRuntime.World。 | 快照含几何，不是可直接上网的自包含包。切 ImGuiHost 不会切 Verse.Find 的选择器、窗口栈或静态 hotControl。只替换指针坐标也不能隔离键盘、滚轮和按钮。 |
| 第 46–51 行：“临时切地图与相机即可” | Assembly-CSharp.dll 的 **Map.MapUpdate** 在绘制块外还更新电网、区域、天气和 MapComponent。**MapDrawer.ViewRect** 和 **DynamicDrawManager.ComputeCulledThings** 均依赖 CameraDriver.CurrentViewRect；后者的视口来源按静态 lastViewRectGetFrame 缓存。**Game.CurrentMap** 改值会通知地图 UI 与环境音；**MapInterface.Notify_SwitchedMap** 会清空选择、取消指定和目标选择。 | 同一引擎帧换第二台相机仍可能取到第一台的裁剪矩形。把地图改回去也不会还原已清空的选择。不能每来一个客机就再跑一次 MapUpdate，也不能把修改全局地图再改回视为隔离。 |
| 第 58–72、89–93 行：传输、注入与无头 | 安装中有 K4os.Compression.LZ4、ZstdSharp、System.Net.Quic 和 msquic；**QuicConnection.IsSupported** 才是运行时能力探针，QUIC 流并非不可靠报文。Waylith.Injection.dll 的 **Injection** 提供字段注入与帧边界应用。RimWorld.dll 的 **Bootstrap** 在 Headless 分支清空帧提交，只有非 Headless 分支调用 ConfigureTextureRuntime、ConfigureFrameRenderer 并建立地图与 ImGui feature。 | 随游戏分发不等于传输已接线；字段注入不等于自动把第三方静态读写改成会话读写；有无头窗口后端不等于现有主机捕获钩子在无头模式下会被调用。 |

## 支撑任务与依赖

T1–T3 服务于呈现与传输；M1 只取其中必需部分，并前置 T4、T5。以下编号不是“全部做完回放，才开始做联机”的串行顺序。

### T1　分清“发送成功”和“客机看到了”

- **入口：** Source\Net\StreamTransport.cs:108–145 在入队前就编码并计入发送统计；积压时丢的是新来的帧，已经排队的旧帧仍会发送。Source\Render\HostCapturePipeline.cs:79–96 的耗时包含逐客机序列化和入队，不含引擎生成原帧或套接字写入。
- **做法：** 保留 TCP + LZ4 作对照。可靠资产与可替换的待发画面分别排队；尚未开始发送的画面只保留最新一份。按客机分开计捕获、编码、入队丢弃、写完字节、收到帧、实际显示的主机帧号。协议握手协商线格式和能力，而不是用模组版本标签判断可用性。
- **验证：** 同一场景比较无客机、一个及两个客机；分冷启动和缓存命中记录原始帧字节、实写 KB/s、主机额外耗时中位数及 P95、显示帧落后量。让一个客机慢读，另一个应继续前进；慢端恢复后应追到新帧，而不是回放整段旧画面。

### T2　补齐首帧、缺资源与重连

- **入口：** Source\Sync\HostAssetRegistry.cs:152–205、227–240 优先使用内容键，有键或路径时不附像素，材质版本相同就不再遍历其纹理；Source\Sync\ClientAssetStore.cs:46–131 已统计纹理回退次数，未命中可落到白纹理，材质关键字仍只追加。Source\Net\StreamTransport.cs:320–343 会自动重连，而 Source\Render\ClientReplayPipeline.cs:54–63 的清帧和资产清理在显式断开路径。白纹理仍能生成 draw，不能靠缺失 draw 计数发现。
- **做法：** 资源 ID 限定到连接代际；按“纹理和网格 → 材质和依赖 → 可显示帧”提交。入队不等于客机建好资源：未就绪时保留上一完整帧，支持请求缺件；重连重新建基线，撤销的关键字、旧绑定和已释放资源不沿用。静态资源用实际命中的内容包、逻辑路径和内容摘要识别；找不到或摘要不同就请求数据。CPU 可读纹理发明确的格式和修订；GPU 肖像单列，在渲染完成后验证按脏更新的读回或重建，不默认逐帧读回。
- **边界：** Source\Sync\HostAssetRegistry.cs:306–321 可返回绝对路径，Source\Sync\ClientAssetStore.cs:179–183 接受根路径。建议只从本机资源索引解析逻辑键，不按对端指定的文件路径加载。当前监听所有接口；在身份校验、包方向校验、解压后大小与数组计数上限、接收队列字节预算就绪前，只做受控回环验证。依据：Source\Net\StreamTransport.cs:157–181、233–239，Source\Net\FrameCodec.cs:45–51，Source\Sync\StreamProtocol.cs:309–345。
- **验证：** 客机无存档中途加入；分别测不同安装目录、同路径异内容、缺贴图、同材质换像素、肖像变更，再断线接入新会话。结果应是内容匹配或明确报缺、能补件；不能把白块、旧肖像或旧主机最后一帧判成成功。

### T3　验证地图回放的完整性，再做静态增量

- **入口：** Source\Render\MapRenderHooks.cs:36–52、79–112 已挂接刷新快照和地图帧；Source\Render\HostCapturePipeline.cs:135–238 把两路 draw 摊平成一张表，连同选定的全局着色器属性逐客机发送，持久项的 Overrides 为 null。Source\Render\ClientReplayPipeline.cs:130–179 把条目全部加入动态列表，实例及存储绑定为空、深度次序传零。
- **做法：** 对照 RimWorld.dll 的 **MapRenderFeature.CaptureFrame**：原版按视图计算 TransparentDepthOrder、保留并排序持久列表、收集 SceneGrabs；MapMainPass 还录制水深及分段抓屏。先对基础绘制与原版比较，再分别覆盖实例矩阵与存储数据、材质覆盖、全局 shader 状态、透明排序及水面。不能重建的类别单独计数；不把 GPU 句柄或本地排序 ID 当作跨进程资源键。
- **增量与验证：** 先留全量帧作对照。对真正的持久源维护内容修订和当前可见源集合，区分“离开视野”“内容改变”“资源释放”；普通 Section 提交另计。用地形、墙体、小人移动、成组绘制、透明遮挡和水面做同镜头双端对照，人工查看画面。造墙、拆墙、移出视野再移回；静止时不重发不变内容，重新入场既不能缺地块，也不能留下旧墙。

### T4　证明客机看到了主机视野之外（M1 的独立视口）

- **入口：** Source\Render\HostCapturePipeline.cs:66–93 排空上行包并把同一主机帧交给各 peer；Source\Render\ClientReplayPipeline.cs:182–202 只在本地改矩阵。Source\Net\PacketType.cs:5–13 虽有 ClientCamera，但没有驱动主机裁剪的收发链。
- **做法：** 先限同一地图。客机上报地图、视口序号、中心、缩放和显示宽高比；主机约束范围后，从明确传入的可见矩形收集 Section 和动态物件，让响应带回所采用的视口序号。只放行已核实的绘制步骤；预绘制作业完成后再读取结果，不依赖线程静态字段跨作业传播。若需借用相机、shader 全局量或绘制状态，串行限定作用域并在异常时恢复。跨地图在能绕开 CurrentMap setter 的副作用后单测。
- **验证：** 主机固定在 A 并保持选中小人，两客机同时看互不重叠的 B、C；让只在 B 出现的移动小人跨出该区域。B 应在主机不动时收到新物件及正确的离场，C 不应串帧。快速缩放、换图、断线后，主机的镜头、选择、目标选择、环境音不被改写；相同主机更新周期内不因客机数增加而多调用地图更新。

### T5　让每位玩家从自己的游戏界面下令（M1 的操作入口）

- **只读 UI：** 从 RimWorld.dll 的 **ImGuiRenderFeature.CaptureFrame → ImGuiHost.EndFrame → ImGuiDrawSnapshot.CopyFrom** 取有效计数范围，而非数组容量。传显示原点、尺寸、FramebufferScale 和裁剪矩形；对字体图集、图标、材质表及回退纹理建立客机本地映射。不要原样传 TexId，也不要把环形快照槽交给异步发送线程。先用不同分辨率和 UI 缩放验证中文文字、图标与裁剪窗口。
- **输入与隔离：** **ImguiDispatch.RunInputPass** 先 Layout 再派发事件；Draw 则执行 Layout 和 Repaint。按会话管理 Find.MapUI、WindowStack、选择器、目标器、拖框、焦点、按键状态和坐标变换。网络线程只入队；主机在既定输入阶段按会话、地图、已展示帧及事件序号校验并执行一次，不因重发或 Repaint 再执行。未适配窗口不得盲发输入；参照模组能操作的窗口若在这里仍是只读，明确记为功能缺口。
- **验证：** 两名玩家各自框选不同小人、打开不同菜单，其中一人放置普通建筑蓝图。检查主机世界中只有预期方格新增一个蓝图，而非只看按钮反馈；另一人的窗口、拖框和选择不变。拖动中断线、按键未抬起、窗口开启时退出，都应释放该会话输入并恢复本机控制。

### T6　分开验证世界视图、音频、模组兼容与专服

- **世界与音频：** RimWorld.dll 的 **WorldRenderFeature.CaptureFrame** 有独立的启用条件和相机集合，并非地图帧改矩阵。以一端看世界、一端留在地图、再切回为首例。音频另发主机事件和空间位置，以各自听者视点验证一次播放，不由两端各自重新触发模拟。
- **兼容与专服：** 对具体 UI 模组定位静态字段的读写点，以双会话操作验证适配；不将 Injection.IsSupported 当作兼容证明。先保留带图形设备的权威主机作为对照。专服另做“无窗口但有离屏渲染设备”的最小试验，分别证明地图帧、可解析资产、UI 帧能抵达客机；若要求完全无 GPU，须另证实 CPU 侧命令与资源路径，不承诺直接复用现有捕获钩子。

T1–T6 列出目标与验收场景，不代表已通过。各路当前实现与验证状态见本页 M1-A 和对应的共享任务板。
