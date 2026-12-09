# QA-01｜恢复链与两端玩法验收
负责人：rimstream_qa；独占本板与 `qa/SessionRecovery/`。收到 ← [SESSION-01](session.md)：验证真实客户端，按 TCP 连接代际清理待消费包、可回放帧与资产。不改玩法、传输实现、原认领或安装目录。
## 当前基线
Windows HJH202312091555；本机游戏 Version.txt: 1.7.5028 rev893，.NET SDK 10.0.401。现成 `.verify/gabs/config.json` 为 rimstream-host / rimstream-client 两个独立运行目录，主机 -quicktest，双端 1280×720，仅开 Core、Harmony、RimBridgeServer、RimStream。旧截图不计为本次验收。游戏端口 27480、GABS 8095；当前生产监听绑定所有网卡，不将其作为本次测试端点。不要运行默认部署的 `.verify/redeploy_and_verify.py` 或 `sync_mod.ps1`，后者会直接复制到正式 Mods。没有本项目部署与实机授权时，不启动游戏，不读取普通存档。当前阶段是独立可执行夹具；不把 TCP 实验当成双游戏实测。
## 首轮证据口径
从用户可调用的生产对象读取包/帧/资产状态，不读取私有字段。A 代先显示信息；积压一个已经收到但未消费的包；切断一条普通正在发送的消息模拟掉线，B 代同一数字 ID 使用新定义，客户端不重建对象也不显式 Disconnect 就自动重拨。不把“Connected”当成界面已恢复。独立记录 A 数据已收到、TCP 断开、旧包不再可消费、无新快照时 HasFrame 为假、新定义进入、随后新快照可用、C 代再次重连。复跑器、结果与仍需游戏验证的事项见本板下方。
## 正式双端回归矩阵（全部待实机，不是功能清单或通过声明）
|场景|操作与可观察结果|
|---|---|
|M1.1 新局和热加入|从新 QA 档启动主机，客机本地无此存档。两端镜头移至不同区，通过普通界面分别命令两个小人到不同格，主机世界核准两者均到达。两端选中状态与窗口独立。|
|M1.2 并发和操作回执|主机保持已有选择。客机放置一格特定材质的墙、再取消；双方看到恰好一个正确蓝图及其消失。重发相同操作不重复扣料、生成或取消其他实体。对象失效返回明确拒绝。|
|Q3 中断与恢复|测试工具只对 QA 专用连接限速/断开；先做 5s、30s、120s 分组，各重复 3 次、保留健康连接作为对照。主机在断开时继续 3 项有记录的状态变更；客机不将无回执操作标成成功。重连后旧场景不闪回，受影响连接追至主机同一时点，其他玩家控制不受影响，记录停顿时间和未恢复次数。另测主机退出/重启、版本不匹配、连接到另一新档，不能跨世界重放命令。|
|Q4 存读档|用专用新局记录建筑材质/格、物品堆数、小人当前工作及商队；主机保存、关闭、重新加载并邀请加入。两端经正常游戏界面核对同一实体和数量，B 客机能继续下一次操作。不用压缩存档的文件哈希代替语义一致。|
|Q5 完整游玩|依次检查种植采收→库存→配方工单→加工、医疗和工作优先级、随机来袭/战斗、暂停变速、研究、交易和商队分合、世界图与两张地图切换、任务接受与奖励只结算一次、胜利/结局。至少一人经正常客机界面修改；主机代点或开发工具强制结算均不算。多步交易途中断线必须明确取消或续接。|
|Q6 兼容与长期|固定版本、实际加载顺序及摘要；先 Core，再逐一已安装且授权的 DLC、组合 DLC、内容类/自定义渲染/自定义窗口或 Gizmo / Harmony 深度逻辑类模组，最后典型组合。每组合复跑 M1、恢复与对应的标志性交互，并与同版本单机控制及可用的现有联机模组比较。记录未知、阻塞、失败，不混入通过分母。|
|Q7 运行时长|把性能与正确性分开。每基线先做 30 分钟冒烟，再做至少 2 小时双端联机及经批准的跨局长跑，报告窗口大小、断开/恢复计数、输入到权威结果时延中位与 P95、首个完整画面时延、已确认操作损失或重复（任何一次直接失败）。本机回环不能证明公网或所有模组都不断线。|
## 复核证据与交接
每场使用测试档与独立实例、记录构建/DLL SHA-256、有序 modlist、允许的故障安排、主客画面对照、必要的测试专用日志和权威状态对照；接续失败要保留最小复现。区分“套接字连上”“缓存清空”“同一资产 ID 有新内容”“屏幕实际显示完整帧”“双端可以指挥”。最后两项未实测不能声称通过。


## 已执行：SESSION-01 / rev893 本机托管组件黑盒（非双实机）
收到 ← [兼容路](compat.md) C01–C07；保留为实机门槛，未把下列组件测试算入玩法/兼容性分子。发给 → SESSION-01 与总板：本轮可复核的结论如下。

|目标 DLL（只读加载）|旧包隔离、连续两次自动重拨|生产回放无新帧时清空/新资产与首帧重新接入|相同 ID+修订的纹理 CPU 像素|原始证据|
|---|---|---|---|---|
|当前安装基线 `5F3180DF432D5FD0E2557FDE1C5E318D9057D3B36B51C5DC48BF36B90133C94E`|失败，换线后第一个包仍是 A 的标记 11|失败，B 沉默时 A 已有帧/纹理没有清空|显式调用资产库 Clear 可以重用 ID，单项通过；旧自动重拨没有把它接上|[对照](../../qa/SessionRecovery/baseline-final.json)|
|协议路候选 `AD00A6A72E941A706BBDD96E725CD953BBB43A81FB8A09ED92E6526C5D932FD4`|5/5 通过，A 的已收未消费数据、传输中途断开的消息不进入 B，B 的余包不进入 C|5/5 通过，A 有 2 个纹理及帧；B 沉默归零，只收 ID 7 新纹理时无帧，收到 B 的快照才重新可回放；C 沉默再归零|5/5 通过，显式 Clear 后同 ID 7 / revision 1，读取 CPU 像素从红 RGBA(255,0,0,255) 到蓝 RGBA(0,0,255,255)|[1](../../qa/SessionRecovery/candidate-final-1.json)／[2](../../qa/SessionRecovery/candidate-final-2.json)／[3](../../qa/SessionRecovery/candidate-final-3.json)／[4](../../qa/SessionRecovery/candidate-final-4.json)／[5](../../qa/SessionRecovery/candidate-final-5.json)|
|另一个本机冻结源码构建 `1B4D9C8F0AC19301A85E13CFED3319E5CC7973604C2294DBF39FBFC42CF0227E`|1/1 通过|1/1 通过|1/1 通过|[冻结构建](../../qa/SessionRecovery/integration-baseline.json)；不作失败对照，不等于 M1 或完整 T2 已交付|

真实对象：探针通过公开 API 实例化目标 DLL 的 StreamClientConnection 与 ClientReplayPipeline，启一个随实验结束关闭的回环随机端口假房主，发送合法线格式（未压缩）的标记/帧/纹理；第三项单独通过生产 ClientAssetStore 的公开 CPU 纹理读取接口取样。对照与候选跑同一份二进制。未启动实际游戏、GABS 或外网服务，不部署，不接触常规玩家档。
 
复跑（PowerShell，**不运行旧的同步/部署脚本**）：

```powershell
Set-Location D:\rimmod\RimStream\qa\SessionRecovery
dotnet restore Probe.csproj --configfile NuGet.Config
dotnet build Probe.csproj -c Release --no-restore
dotnet .\bin\Release\net10.0\Probe.dll D:\rimmod\RimStream\_Work\session-01\build\RimStream.dll D:\Steam\steamapps\common\RimWorld
```

探针源码 SHA-256 `CDD154C45D6D23754A917ADCAAB7BD829C8B41A71F09812D4A58DA04B5FF284B`。退出码非 0 看每个测试的 error。早期 `*-evidence.txt` 的枚举类型定位错误是探针适配问题；最后对照使用上表 final JSON，不以早期文件认证。此处不是公网稳定性、GPU 画面、游戏 UI、真实主机资产依赖、LZ4 覆盖或存档/命令幂等测试。CPU 纹理值亦不是屏幕截图；同路径图像文件变更、全资产可用时再显示/补件、两个完整游戏进程还需验证。


## QA-02｜纹理／材质发生背压后要能自行补发（开发中）
收到 ← SESSION 的 T2-ASSET-02：针对实际 `HostAssetRegistry.EnsureTextureSynced / EnsureMaterialSynced` 与真实 `StreamPeer`，在一次回环会话内受控暂缓发送，让本机有限队列正常拒绝一个资产，再恢复。验证 (1) 拒绝纹理不返回可用 ID、不登记已发送；(2) 重新访问材质后线上按 TextureDefine → MaterialDefine 发送，引用 ID 指向前者，重复访问不重复入队；(3) 仅材质入队失败后也可以恢复。此处不是完整帧依赖屏障、对端 ACK 或 GPU 就绪断言。旧快照 1B4D9C8F 已测重连，不自动给新候选通过。夹具与额外证据独占 `qa/AssetDelivery/`。


### QA-02 结果：同一连接上的真实发送队列，2026-12-09 UTC
复核器使用生产 StreamPeer、HostAssetRegistry、PeerAssetState、原装 1.7 Assets.zip 中的默认着色器与真正的 1px CPU 纹理；短生命周期 127.0.0.1 随机端口接收并解析实际发出的数据。通过注入 StreamPeer 已有的延迟回调暂停出队并设置栅栏，使拒绝可重现；只排入 256 个单字节正常心跳，未操作系统网络或线上房间。API 的判断与实际收到的包都分别记录。

|实测 DLL|满队列拒绝纹理时无可用 ID、恢复时纹理像素正确|再次访问时纹理先于材质、引用正确、重复访问静默|仅材质定义遭拒后单独重试|只余一个槽位、两份材质共享一纹理|
|---|---|---|---|---|
|AD00A6A72E941A706BBDD96E725CD953BBB43A81FB8A09ED92E6526C5D932FD4（上一层 SESSION-01 对照）|**失败，实际返回 2**|通过|通过|通过|
|1B50951EC3E0AD225251EBF8E2269EF6D180FF43B16A759799A72BB665028A8D（T2-ASSET-02）|5/5|5/5|5/5|5/5|
|8D0B0FBFF1A3B5B7617D4141D4E09B6403782F636F4E6AC4868B863EF565A970（T2-ASSET-03 另跑）|1/1|1/1|1/1|1/1|

[对照](../../qa/AssetDelivery/A-control.json) · [ASSET-02 第 1 次](../../qa/AssetDelivery/B-repeat-1.json)（同目录 B-repeat-2 至 5） · [ASSET-03 单独实际执行](../../qa/AssetDelivery/C-separate.json)。这四项验证的是发送端 API、已解码的本机 TCP 结果与特定拒绝场景；没有验证 GPU 驻留代际切换、客户端完整画面、远程 ACK、存档或双游戏可玩。早期 *final.json 与 *candidate.json 是夹具调试（缺默认 shader 包／暂停点有竞态），**不作判定**。使用 .NET 10.0.401，于 qa/AssetDelivery 下运行：

```powershell
dotnet restore AssetProbe.csproj --configfile ..\SessionRecovery\NuGet.Config
dotnet build AssetProbe.csproj -c Release --no-restore
dotnet .\bin\Release\net10.0\AssetProbe.dll ..\..\_Work\asset-02\build\RimStream.dll 'D:\Steam\steamapps\common\RimWorld'
```

收到 ← [兼容子板](compat.md) 的 RSR-01/02A/02B/03 和 RSB-01/02：动态 shader 参数、GPU/生成蒙皮、未知 draw 只读降级归 Q3/Q6；同图身份服装、巨兽雷炮真实施放/冷却/健康归 Q6。元数据预检不代替屏幕或权威玩法。收到 T4/T5 候选作者检查，尚未由本路进行窗口输入／视口实机核验。


### QA-03｜有缺件的快照在正式客户端如何呈现
仅针对冻结 `8D0B0FBFF1A3B5B7617D4141D4E09B6403782F636F4E6AC4868B863EF565A970`，与前述四项发送测试分开。用真实 ClientReplayPipeline 接收测试工具独立写入的就绪元数据，公开状态实际按：旧格式无标记 -1 / 可用 → 全部延后 2 / 不可用 → 部分延后 3 / 可预览 → 再次全部延后 1 / 不可用 → 延后 0 / 可用。**3 轮各 5 个步骤均符合**。其中的人工 draw 只用于验证客户端接报后分支，不提供真实网格、材质或 GPU；“可预览”不等于实际画面完整，也不是下令资格。没有用人工缺件标记倒推真实主机捕获出的标记一定正确。
[原始值第 1 轮](../../qa/AssetDelivery/frame-client-1.json) · [第 2 轮](../../qa/AssetDelivery/frame-client-2.json) · [第 3 轮](../../qa/AssetDelivery/frame-client-3.json)。复跑在上述 qa/AssetDelivery 目录：
```powershell
dotnet .\bin\Release\net10.0\AssetProbe.dll ..\..\_Work\asset-03\build\RimStream.dll 'D:\Steam\steamapps\common\RimWorld' --frame-client
```
Q4/Q5 后续原版商队实机路径见兼容组 `_Work/compat-preflight/caravan-playbook.md` 与取证模板，分别测中断后继续及明确重读同一个 QA 存档；不把 -quicktest 的新局冒充读回旧局。未启动、未部署，未访问用户常规存档。


## QA-04｜T4/T5 frozen-02 独立复核（无游戏进程）
收到 ← 视口与原版输入：冻结 Check.dll `5432FF79A72B4C449F469F8A151D6D01D11C03974739245C00C26292E1D73DE3`、lineage.json `66BAD8E94C2411EF3A1A9E3B3EA9B4E4B83FF71EA5798AC1806D0DCFF59A8E42`、共同 Viewport.cs `DE7C3C3579BD810104F69BF383662C3A8D14D11DD8944B82462A73C01924EE4A`。不运行作者自己的测试入口，而是引用冻结 DLL 公开 API 和本机原版矩阵及 Event。独立 6/6 正合预期：不同玩家同界面拖动分别映射 A (39,82)→(56,71)、B (130,136)→(147,125)，区域不相交；A 的出帧凭据不能在 B 使用；A 退房不影响 B；失焦、窗口布局切换或 Used 输入后的旧释放不产出意图；连接升级后旧回执/鼠标释放失效；37 帧后旧版起点已过保留窗，**拒绝，不是长拖已可用**。只有调用方确实撤下输入许可及旧命中快照时，部分帧不再收操作。T2 `8D0B0FBF…` 的 HasFrame=true 可能仅表示部分预览；绝不可直接传给 T5 作为可操作许可，T4 camera 上行请求被受理也不是画面已呈现或能下令。
[独立证据](../../qa/PointerViewport/frozen-02.json)。复跑：在 `qa/PointerViewport` 下 `dotnet restore --configfile ../SessionRecovery/NuGet.Config`、`dotnet build -c Release --no-restore`、`dotnet bin/Release/net10.0/PointerProbe.dll ../../_Work/native-input/frozen-02 D:/Steam/steamapps/common/RimWorld`；输入文件指纹不符直接退出。本地独立场景不是实际 UI/正常点击导致 M1 游戏世界变化；根窗口命中策略是夹具。下一件仅以 frozen-03 的独立产物签长拖，不迁移本结论。


## QA-05｜T5 frozen-03 长拖独立复核
实际核验：Check.dll `966598AE3790FD7C3C2F900AA77F35C62F3407680E7C247D90FF8EFB0497556E`，lineage `98C3C9453ACAACCF919EFE5436288C90C8ED1029F1F79A613F02A4DFE47EF374`，共享 Viewport.cs `DE7C3C3579BD810104F69BF383662C3A8D14D11DD8944B82462A73C01924EE4A`。与 frozen-02 独立留票。真实 1.7 Unity Event／矩阵，公开 LongDragLease 与 HostPointerResolver；模拟宿主的 UI 命中与消息交接，未改变世界。

[五项独立结果](../../qa/LongDrag/frozen-03.json)：持续推进 **411 帧** 后，先证实起始凭据已从正常滚动窗口淘汰且无锚点时不再可解，然后有效锚点仍保留起点 (65,106)，由刚呈现的释放帧解出 (81,96)，第二次相同释放不产生意图。另四项：主机收到取消后延迟释放无效，客机丢焦后不产出新释放；两张图的起终点不能混用且 B 可继续；旧连接关闭后新会话拒收旧锚点；窗口关闭后即使用相同 UI 号重开旧锚点也失效，新按下可正常完成。5/5。

目录 `qa/LongDrag` 下用 `dotnet restore --configfile ../SessionRecovery/NuGet.Config`、`dotnet build -c Release --no-restore`、`dotnet bin/Release/net10.0/LeaseProbe.dll ../../_Work/native-input/frozen-03 D:/Steam/steamapps/common/RimWorld`。此证据不证明生产网络一定把鼠标按下/取消/释放可靠送达，不证明玩家已能在实机拖选或下令。另一个生产 DLL、T4 上行和 T2 的可预览标志不能沿用这票。


## QA-06｜T4-04 生产相机上行；禁止把请求当作呈现
独占 `qa/CameraUplink`。当前只读安装 DLL `5F3180DF432D5FD0E2557FDE1C5E318D9057D3B36B51C5DC48BF36B90133C94E`：对两个真实 ClientReplayPipeline 分别送入合法 Offer，各持续 Pump 800 ms，实际 TCP 收到 0 字节上行，[真实阴性对照](../../qa/CameraUplink/legacy-negative.json)。集成板纯 5 件 T4-04 冻结 `7739AA2A3461589F87391F2655D55FCE9AA7D408C570721C210B67951A6F484C`，同一探针进程、两个正式客机对象、回环随机端口和独立测试发送端，3 轮各自从“两条真实 TCP”读到不同同图镜头：A=(47,76)，B=(97,43)，各自 revision=1；仅 A 移动后 A=(44,76) revision=2，B 无重复请求，双方 HasFrame 均未出现。见 [第 1 轮](../../qa/CameraUplink/pure-uplink-1.json)／[2](../../qa/CameraUplink/pure-uplink-2.json)／[3](../../qa/CameraUplink/pure-uplink-3.json)。**纯 T4 票只给客机实际发包**，没有调用该 DLL 的 wildcard 主机，不用其他构建的结果替代。


**T4 + bind-01，独立票（不是纯五件）**。明确使用 `StreamHostServer(port, callback, IPAddress.Loopback)` 和真实 `HostCameraControl.Pump`，并在同一候选上将两只真实 ClientReplayPipeline 接入该主机的随机回环端口（port=0），冻结 DLL `F8064E2B9D654E87E0ACF4892D0ABA308013B4AA77169D4D1083204A6AE3ABA1`。3 轮 × 5 项全部通过：两个 peer 的主机侧受理位置独立；乱序/失效的 A 镜头请求不会改变当前 A、正常 B 可继续；A 掉线重新加入取得新 epoch，旧请求不生效，B 状态保留；换到测试 map 7 两方收到新 Offer 并撤销旧绑定；另设一次完整生产客机到生产控制器测试，A (58,111)→(71,111) rev2，B 仍 (131,88) rev1。**两客机均无地图帧，主机受理并没有让 HasFrame 变成 true。** [第 1 轮](../../qa/CameraUplink/bind-host-1.json) · [第 2 轮](../../qa/CameraUplink/bind-host-2.json) · [第 3 轮](../../qa/CameraUplink/bind-host-3.json)。生产 HostCapturePipeline.Start 默认通配、未调用；Pump 的地图描述由夹具提供，未实测 OnMapFrameCaptured、主机镜头外实体或真实呈现，未下发 T5 游戏操作。

复跑于 `qa/CameraUplink`：`dotnet restore --configfile ../SessionRecovery/NuGet.Config`、`dotnet build -c Release --no-restore` 后执行 `dotnet bin/Release/net10.0/CameraProbe.dll <冻结DLL路径> D:/Steam/steamapps/common/RimWorld <legacy|uplink|host> <对应完整SHA256>`。`host` 找不到显式 IP 绑定重载即退出，不退回通配入口；输出的生产组件范围在 JSON 的 scope 字段。


## QA-07｜同一画面大量 draw 复用相同资产，两档独立重跑
QA 在 Windows 独立作两次运行（每个候选一个新进程），依次启动同一个已有 Heavy 夹具、相同 160ms 或 96MiB 每次拥塞 offer 上限，输出到自己的目录，不采用作者的 JSON/计数作为实测值。每档 3 轮，每轮 5 次拥塞。健康端与慢端都是回环 TCP，使用实际生产素材处理；没有启动生产公网主机、GPU 或游戏。基准不是常规帧率测量。

|实测 SHA-256 / 输入|被护栏截断|每个拥塞循环实际走过的 draw|全进程每次分配观察值|该循环耗时范围|
|---|---:|---:|---:|---:|
|旧 ASSET-03 8D0B0FBFF1A3B5B7617D4141D4E09B6403782F636F4E6AC4868B863EF565A970，4 × 512²，1,024 draw|15/15|38/1,024|96.79–96.83 MiB|47.82–68.87ms（已截断，仅为下界）|
|同一旧 DLL，4 × 1,024²，4,096 draw|15/15|10/4,096|101.86–101.89 MiB|42.56–60.72ms（已截断，仅为下界）|
|独立候选 1AA82B0647B811AB8E4607E48303983836047FF9231DEF513931CD499E6D3C78，4 × 512²|0/15|1,024/1,024|0.10–0.13 MiB|0.23–0.82ms|
|同一候选，4 × 1,024²|0/15|4,096/4,096|0.47–0.48 MiB|0.61–1.42ms|

两版健康端均有 30/30 个预期新帧抵达；旧版测试窗口节奏 11.99–14.98Hz，候选 53.34–54.87Hz（包括夹具主动等待，**不是游戏 FPS**）。候选放开拥塞后收到新可用帧 45.99–94.40ms，旧版 45.30–63.19ms；不能称重连或追帧用时总是变快。各轮三个连接记录的线上素材/帧顺序错误都是 0。拥塞时遍历完整并不等于慢端收到全部旧帧（正常行为是拒绝入队/跳过）。[独立旧版结果](../../qa/MultiPeerLoad/control-8D0B.json) · [独立新结果](../../qa/MultiPeerLoad/candidate-1AA8.json)。在项目根运行 `dotnet _Work/multipeer-06/bench/bin/Release/net10.0/Heavy.dll <被测DLL> D:/Steam/steamapps/common/RimWorld <专用新JSON>`。

另用 QA 自写一像素夹具独立检验组合作用：[scope 1](../../qa/MultiPeerLoad/qa-scope-1.json) / [2](../../qa/MultiPeerLoad/qa-scope-2.json) / [3](../../qa/MultiPeerLoad/qa-scope-3.json)。在打开的慢端资产帧中造成有界拒绝，快端仍实际收到同 ID 的正确 RGBA；慢端队列被释放后，同帧再查询 63 次没有补发或误登记；进入**下一帧**同连接真正收到该 ID 一次，3/3。使用 qa/AssetDelivery 下编译的 `AssetProbe.dll <被测DLL> <游戏目录> --scope`。此处是逐帧调用 + 受控回环证据；**未测模组场景的真实 GPU 物体数量、实机帧率、WAN、多小时游戏或自动保证全兼容**。不改正式生产源码；同名文件的后续整合候选必须换 SHA 再核验。


**QA 自写阈值对照（两条 TCP，独立于作者重载基准）**：[旧版](../../qa/MultiPeerLoad/threshold-baseline.json)，[组合候选](../../qa/MultiPeerLoad/threshold-candidate.json)。四组数字依次为 offered / admitted / 完整包头及包体已在线上读出 / 解码成功。正常无拥塞：双方各 **24/24/24/24**；追加 12 轮有界竞争后，慢端累计 **48/36/36/36**，健康端 **36/36/36/36**，两个 DLL 的结果分别如此。逐帧序号核对，无重复或顺序异动。候选中预检时尚可入队、但另一合法生产者随即占据第 4 槽而真实入队失败 6 次；预检时无空间、随后排空又能发送 6 次。12 次暂拒后下一帧 12/12 实际收到，不把早退记成已接收/也不重放旧帧。此处 written 是从接收端读出完整报文的可证下界，不是声称有发送端写完时戳。**不报告零掉帧**。复跑将 AssetProbe 模式设为 `--threshold`。


**QA-07 补记：正常原版素材独立复跑**。独立候选 1AA82B06… 的两客户端各收 18 套不同原版图块、材质和帧，36/36 线上内容顺序吻合，常态误拒与暖缓存额外定义均为 0。拥塞甲端不影响乙端，排空不会送出旧需求，下一次主动请求才正常重发。[QA 独立执行作者正常夹具的原始输出](../../qa/MultiPeerLoad/normal-independent-run-01.json)，SHA-256 7E199377490025B6D767888092822EE30A9E00EF31108A99983672DEAA44E95C。
 
## QA-08｜T5-05 连接对象替换与同对象重拨：真实两对象、三条 TCP；呈现仍由夹具报告
冻结 T5 DLL C730C2C4D97F9AD96519C6B3C739E5E7E10685A6888DA742CB55567C2B5954CE，lineage EA2F1EBD9956FEA5BDCD2C5079738877B420496E89C392F390C5E74C0ED45175，T4 Viewport DE7C3C3579BD810104F69BF383662C3A8D14D11DD8944B82462A73C01924EE4A，真实 StreamClientConnection 程序集 8D0B0FBFF1A3B5B7617D4141D4E09B6403782F636F4E6AC4868B863EF565A970。[三轮独立证据](../../qa/ConnectionLifetime/frozen-05.json) · [QA 实现](../../qa/ConnectionLifetime/Program.cs)。

3 轮；每轮 A 对象首次拨入、B 新对象首次拨入、B 同对象掉线后真正重拨；三条 IPv4 回环 TCP 均做有标记的双向收发，确证实际接收代际 1、1、2。强制重用主机 epoch=441、同图、窗口=2、宿主帧=11及本地帧号。迟到的旧对象和旧代呈现均无效；清掉旧排队按下，旧松开/旧断开不串入；当前会话重新按下/松开可解出新意图。**房主锚点必须单独按 peer 退役**：只换客户端对象时，负对照里房主已收到的旧锚点仍可解析；显式关闭原通道、清租约后即不再解析。这不是生产接线已经实现的证明。测试将真的接入/重拨及其实际包代际送入冻结 T5；呈现完成回调、UI、镜头及 Unity 输入事件是夹具驱动，不是实际游戏窗口、GPU 或玩法。
 
复跑：项目根执行 dotnet restore qa/ConnectionLifetime/LifetimeProbe.csproj --configfile qa/SessionRecovery/NuGet.Config；dotnet build qa/ConnectionLifetime/LifetimeProbe.csproj -c Release --no-restore；dotnet qa/ConnectionLifetime/bin/Release/net10.0/LifetimeProbe.dll . D:/Steam/steamapps/common/RimWorld。

## QA-09｜T4-04 + T2-06，精确 17 件联合候选
新联合冻结 DLL C7D966F5F32F1377DCBAB6A3F8460B76A51926F2E91DF8AA70988059E51CA223；绝非把 1AA8 / 7739 / F806 或作者 44328E21 的票挪来。此组合输出 [两级重载](../../qa/Integration-C7D9/heavy.json)、[正常真实素材](../../qa/Integration-C7D9/normal.json)、[阈值](../../qa/Integration-C7D9/threshold.json)、[逐帧隔离与恢复](../../qa/Integration-C7D9/scope.json)、[纯 T4 上行第 1 轮](../../qa/Integration-C7D9/uplink-1.json)/[2](../../qa/Integration-C7D9/uplink-2.json)/[3](../../qa/Integration-C7D9/uplink-3.json)。复跑命令采用 QA-06 和 QA-07 原命令但替换为本节 SHA 对应的新联合 DLL、写新的 QA 子目录；正常材料用 _Work/multipeer-07/bin/Release/net10.0/Normal.dll，参数依次 DLL、游戏目录、_Work/multipeer-07/core-preview.rgba、输出 JSON。

重载两档 15+15 次均遍历完整 1024/4096 draw；0/30 达护栏，健康端在慢端受控拒绝时 30/30 收到预期帧。512² 本次耗时 0.33–1.04ms、分配 121688–131120 B；1024² 分别 1.01–1.62ms、491384–500208 B；不是实机 FPS。放行到收到可用新帧 45.69–77.55ms。正常图材 36/36 到线并正确解码，0 误拒/多发；正常小帧两端各 24/24/24/24；分歧阈值慢端累计 48/36/36/36，健康端 36/36/36/36，下一帧恢复 12/12；拥塞端同样本帧排空不补旧需求，下一次采样可重试。T4 三轮两真实客户端从各自 TCP 送出 A(47,76)、B(97,43)，仅移动 A→(44,76) 仅 A 发 rev2。纯联合未含显式 loopback 主机绑定，因此未启动其默认通配主机；这票只覆盖客户端发包，非生成/呈现远端地图或游戏操作。未部署任何版本。

## QA-10｜重连后播放、可输入、权威生效三道实机闸（未执行）
只读复核了现成 .verify/probe_tier1.py、run_tier1.py、redeploy_and_verify.py、集成前置及兼容的 [RSL-01 远行队剧本](../../_Work/compat-preflight/caravan-playbook.md)。旧工具能采到 HUD、截图与连接状态，现成 Q3/RSL-01 保留，对远行队不重复另造流程；但现有二槽脚本没有把“恢复后 A 自己的新画面→原生输入确实可用→一次正确的房主目标变更”完整联在一起，也无法提供另一真人客机 B 的连续性。以下是 Q3 追加步骤，**不运行旧一键脚本、不改外部脚本、不启动/部署**。

1. 预置私有新档：地图分成肉眼明确不重合的主机区和客机 A 区。在 A 自己的区域记下同地图唯一物品堆 T（格、ThingID、初始允许/禁止状态）和旁边不应改变的对照 U。断点命令另用 A 区明确一格 S 的普通墙蓝图，不与 T 混淆。附件及日志分别标明 host/A/可选 B，冻结 DLL、会话与帧、主机游戏 tick、实际时间及区域。
2. 断点：A 在普通建筑 UI 对 S 只发一次命令，在确认边界断开 A 连接。房主继续推进并在 A 区做可见、唯一、断前不存在的标志变更。保留断点命令号（若有）、接收与权威执行结果及个数、断线前后画面。允许只有两种可证结果：恰好一次权威创建同格同材质蓝图；或明确未执行、计数 0、无延期重放。有蓝图截图但无执行计数，单靠延时、未知回执或重连后悄悄重试，均记“未证”而非通过。
3. 闸 1：A 重连后，专用真实游戏窗口必须显示 **A 区断线后产生的新标志**，与同一主机状态对照；记录首个完整新帧时间、图与区域，保留旧帧/未完整时段。Connected、HasFrame、主机区画面、回放填充物与旧截图均不计。
4. 闸 2：在上述帧后，A 玩家按实际原生输入选中区域里的 T；记录 A 窗口中正确选中框与名称/格，加入对应输入凭据时间。远程工具只采证，不代点，不把下发/点击回执当作输入已在真实界面生效。主机选择不应被挪走。
5. 闸 3：A 在同一画面通过正常 gizmo **只点一次**切换 T 的允许/禁止。由主机权威证明 T（记录相同 ThingID）状态仅变一次、邻近 U 不变，并记录 A 后续真实画面出现正确状态的时间。前 2 闸未开时，提前的输入不得排队并在恢复后生效。按独立三列报告结果，不能把主机代点或观察到选中当成权威执行。
6. **H+A 只有两个真实游戏进程，B 的连续呈现与操作固定记 NOT_RUN。** 有单独允许且隔离的三实例 H+A+B 后，A 同样断线，B 保持不同区域，以原生界面各在断线前、中、后操作另一个真实对象，记录其连续画面、目标及主机权威结果、最长停顿；主机不能代替 B，TCP 夹具也不能补票。


## QA-11｜真正空帧、未注册 draw、补资产后的跨帧恢复
在生产 HostCapturePipeline.SendFrameToPeer（不启用正式主机）→ 实际回环 TCP → 同一个真实 ClientReplayPipeline 连续 6 帧。QA 自写场景、断言和结果，只复用作者的原生 CPU 三角形和 FinalDrawItem 创建函数，不人工填 deferred；每个 DLL 独立重复 3 轮。[原版 44328E210AA302801B52D912D8BD723899DE5897CF14F1AE80DACACF765E986B](../../qa/CaptureCompleteness/control.json) 的 18 个期望有 9 个不成立：缺注册时仍宣称 0 推迟且 HasFrame=true，无法区别真的空帧和画不出来的帧。[窄候选 7584807A27C9B4DD7B408C218E8AE73199985A4A256B5123DBCDEE2BE3F29BF1](../../qa/CaptureCompleteness/candidate.json) 达到 18/18：一条 draw 同缺网格和材质只计 1 个，纯缺时 HasFrame=false、Waiting；两条 draw 即使用同一未注册材质仍各自计数，混合帧保留图层 19、4、15（次序不重排）并显示 Partial；只补网格继续等待材质，补完材质原次序恢复为 19、12、4、3、15。真的空帧和没有推迟的快照未被误记。这里“恢复”指客机收到了全量快照；不是 GPU、游戏实况或可下令签字。

## QA-12｜新旧协议显式目标区域协商（分开签）
[老安装 DLL 5F3180DF 的两次生产客机观测](../../qa/RegionNegotiation/old-no-camera.json)：各 600ms 窗口，对合法 Offer 没有相机回复。[中间代 C7D966F5 的两次观测](../../qa/RegionNegotiation/old-camera-v1.json)：每条仅有 1 个 kind=2 旧请求，并无 kind=3 显式区域请求。这里确证已发/在采样期没发何种字节，不能以结构体定义替代。另复跑 [老地形原型](../../qa/RegionNegotiation/prior-region-observation.json)：真实 Verse 数据的合成几何、两真实套接字，内容摘要不同，单分区出现雾后 1→0 且另一个不变；其拼装发送不是新的生产路由。新版 095AC38E… 回环组合及未带 bind 的 67EA71EE… 分别跟踪，不开后者默认监听，旧结果不可转票。

**QA-12 新版独立回环**。[QA 自编验收观察](../../qa/RegionSourceWire/route-095A-1.json) · [入口及断言](../../qa/RegionSourceWire/Program.cs)。仅 095AC38E2055E9D4EB914E9A80F6C351D50F2049C08C9C8A680F11ABA410FD97（保留预算改动的显式 loopback 变体）：独立进程构造 Verse.Game/Map/Section/LayerSubMesh、安装版素材包；注入已约束 Loopback 的真生产 StreamHostServer 以避免 Start 通配监听，**直接调公开 OnMapFrameCaptured**，并未用手工拼装目标快照代替生产分支。3 条真实 TCP 先看同一主机空帧：一条实际发送旧 kind2 仍看主机内容，两条仅显式 kind3 才收到不同区域，实际解码网格首个顶点世界 X=0 / 68，资源字节指纹不同、两者均只读。B 区加雾后 A 不变、B 的新帧没有地形；第四条首次入场的冷端请求同一雾区，连 mesh/material 定义也未收到。解雾恢复同一 B 区几何；仅 B 退回旧 kind2 时即回主机帧，其余区域不变。换图后旧 epoch 不能重新申请；新 epoch 明确重新 opt-in 才收到新图部分地形。此处只有地形，已看过的数据不能追溯抹掉；还没有真实游戏窗口/截图/GPU/玩家操作。纯无 bind 67EA71EE… 只由兼容路做离线验证，不混票。

## QA-13｜T5 宿主已接收输入锚点的实际连接退役
[01 原始](../../qa/HostRetirement01/retirement-01.json) 1D7B92CB4B3AA30610EB63205F1C3F9713A216BDE94D761F7FDC7B92BB817BC5 + F8064E2B9D654E87E0ACF4892D0ABA308013B4AA77169D4D1083204A6AE3ABA1；[02 原始](../../qa/HostRetirement/retirement-02.json) BB44DCC73954C1B8B074469308B87897A2F3E970F589236C60545E82762621AD + 434163FC78B730F846E84B232671016916099377B771A2C4A8B06B18B7C4FE12。QA 独立实现分别 3 轮，真实同时 A/B 两客户端从不同套接字发实际相机请求；使用 T4 已发视图和受控 UI/手势。未订阅断线通知也能拒原 A，B 可继续；裸锚点负对照仍会接受。数值 mapId/尺寸不变但换地图对象时拒旧锚点，需新会话重建。02 在先前监听停止、本机同一个端口复用、新旧 peerId 均为 1 时，将老回调暂缓到新锚点已发，旧信息不会取消新连接，后者仍解出 (92,104)→(108,96)，只一次。这不是现行 M1 动作/游戏实测。

## QA-14｜CAPTURE-09 后续来源与正式组合单独复跑
沿用 QA-11 自写按同一连接 6 帧的夹具及完整 SHA 校验，[新版快照基线 AD24C436…](../../qa/CaptureCompleteness/rebase-baseline.json) 3 轮中 9/18 表现符合，未注册时仍误报无推迟；[仅修缺项的 rebased 1BED51DF7B402D7661E4F19063E4C54FCAB24B129B3735B99E4A91FE03B04013](../../qa/CaptureCompleteness/rebase-candidate.json) 18/18；[总板实际冻结正式组合 385784D6448F83CB324FCA7421D8A30A6545CA99B51170D7F30D23356A3C144D](../../qa/CaptureCompleteness/pure-3857.json) 亦独立重跑 18/18。各自输入、营业端已注册情况与实际落地快照在 JSON，不做 GPU 签核。

## QA-15｜客户端回退和切源间隙（实 TCP，非实际显示）
[纯 T4 E9ACB68FB09A4E0FE1A1AC8529A3B018CA548DE22A3869772111F5670B02A329](../../qa/RegionClientInterop/pure-E9AC.json) 2 轮 2 个生产客户端接两种受控真实 TCP 对端。未宣传能力的老房主回复仅 kind2；有能力时仍从 kind2 开始，偏离镜头发 kind3，实际收到提示 Partial/Unavailable/read-only（HasFrame 可以为真，不表明可控制），返回发 kind2。收到第一份传统帧后迟到旧区帧拒绝。但 [E9AC 实时切换观察](../../qa/RegionClientInterop/pure-E9AC-warm-transition.json) 和 [正式 3857 同条件观察](../../qa/RegionClientInterop/pure-3857-warm-transition.json) 各 2 轮，在第一份目的帧**尚未**到时仍选择旧 #102 或 #106。不能把前者票据当作覆盖这一间隙。
 
独立精细 A/B：[3857 旧序列](../../qa/RegionClientSwitch/old.json)，[冻结修复 ABA7619C718A07FBE2FDCB69D20022A9C48991FB8C5C5DB751C315BCC3802F44](../../qa/RegionClientSwitch/fixed.json)，同一个双真实客户端，三轮重复。旧版三种切换（传统→区域、区域修订、区域→传统）保留旧快照；修复版一旦请求真实发出即无可回放快照，错/迟修订不能复活，第一份正确目的帧恢复。镜头不变时原画面保留；短时间内另一个镜头想法未实际入队时也不闪退，未切换的 B 保留 #20。测试是快照选择；仍需实际游戏窗口连续三张（旧、等待、首新）、不能以这一托管信号证明 GPU 停显。

## QA-16｜有界生命周期与缺口重对账
冻结 DD9FD43F73351A790E7C709032DD4FB415160070E915CF014E90FAF3B3391566，[自主夹具](../../qa/BoundedLifecycle/Program.cs)及[独立实际结果](../../qa/BoundedLifecycle/dd9f.json)。每轮合法 35 次正常短回环会话，实收实回标记，两轮均在慢观察者阻塞时测到待通知峰值 64、另端 10 个双向请求均响应。超出后在回调放行前即可同步读出 gap=1 和此刻在线名单 [1,2,38]；放行前 2 已离线，真正处理对账时读取 [1,38]，未倒用历史快照；随后新增/移出恢复逐项。保留晚到旧通知时将同端口归新宿主，实际复用 id=1 而对象不同，新端额外两次双向响应，停时两代名单均空。不是“全事件逐条无损”、不是整体进程内存上界；未启动游戏、正式对外监听或部署。

## QA-17–24 / Windows 本机回环新证据
- QA-17：72BB3658… 的 [资产三次独立检查](../../qa/AssetLifetime/run-1.json)（同目录 run-2 和 run-3）；同端口两代 peer=1，正常图→区域与反向，晚到的旧通知不清新账。
- QA-18：2F6B69F7… 正式 [双向切源、暖缓存](../../qa/Integration-2F6B/switch-with-cache.json)、[漏记捕获](../../qa/Integration-2F6B/capture.json)、[tag1](../../qa/Integration-2F6B/frame-tag1.json)，三个独立文件带完整 SHA。成功请求才清理旧视图，错修订不解除等待；共享旧素材不多发。
- QA-19：5CFE084F… 窄组合 [两轮通知](../../qa/Integration-5CFE/lifecycle.json)、[同号资产](../../qa/Integration-5CFE/assets-1.json)（同目录 assets-2、assets-3）；两类夹具各自确核此 DLL。重启后同数字的新连接各只收一次 mesh+material，无继承或误清。
- QA-20：[2F6B 首帧](../../qa/FirstFrame/first-2f6b.json)、[A089 首帧](../../qa/FirstFrame/first-a089.json)：各三轮4阶段：冷→暖→缺素材的部分图→新素材/完整图。原版真实 RGBA，发送和回放间两段真实回环。素材已到不是整帧已到；不比较 GPU/WAN。
- QA-21：仅真正未发、同视图的连续队尾可合并。[2F6B旧FIFO](../../qa/FrameQueue/baseline-2f6b.json)、[A089队尾候选](../../qa/FrameQueue/latest-a089.json)、[0D7B重放](../../qa/FrameQueue/latest-0d7b.json)，各三轮×10，解码 F13，已发送不换，可靠纹理/地图对象/区域/雾/修订/epoch/矩阵/剔除组均保序。只证生产 StreamPeer 队列 API，并非所有游戏采集 key。
- QA-22：[5CFE + M1Bridge 43E7DAEC](../../qa/M1Input/m1-5cfe.json)：3轮原生事件、真实 TCP/真实 M1 收件回执，A一次/B两次/C断开零次；在线撤权和重复松开拒。世界 Apply 为替身，不证明真实游戏接入。
- QA-23：[QA 自编两名玩家在线重对账](../../qa/HostGap5CFE/independent.json)及[独立复跑作者用例](../../qa/HostGap5CFE/author-rerun/actual-timing.json)。准确 5CFE084F… × F30DF040… 控制件，各3轮。通知堵塞时 A/B 不断，33次开关达到64条，未收到提醒即识别 gap。旧按下/旧画面/未发布新画面/错连接或旧 nonce 全拒；A/B 新授予经各自 TCP 实际收回，各自地图位置各一次。CPU 手势，不是画面/GPU或实机玩法。
- QA-24：正式 SHA 362F6DA8834482A59DC611B4D5C5ABCA0910563B5D255E9CC845A4E7A41392E5，[独立通知两轮](../../qa/Integration-362F/lifecycle.json)，[资产](../../qa/Integration-362F/assets-1.json) 三轮、[正常原版素材36/36](../../qa/Integration-362F/normal.json)、[阈值](../../qa/Integration-362F/threshold.json)、[两端/下帧补发](../../qa/Integration-362F/scope.json)。没有启动默认 Any 宿主、游戏、部署或读取普通存档。所有上列文件内含独立完整哈希，真实游戏/连续运行验收仍未执行。

**QA-25 / 单收件口**：[独立3轮](../../qa/SingleIngress/independent.json)，冻结 0AC1242F81133397ECABF29F26154A948D6BC0467EBDCACD846E8CE651A4C901、夹具 [源码](../../qa/SingleIngress/Program.cs)。渲染回调只暂存，默认与越线回调零效果；主线程每次最多8，单客户8、全房32，重入拒绝，手动撤权/真正断线/gap 前旧事件拒绝，新的 B 事件仍抵达。每轮35次为替身接收，不是35次实际游戏操作，尚无正式协议/Play UI/GPU/原生地图效果。
**QA-26 / 0D7B 正式路径**：正式 0D7B76F3E9DB867C681ACA1CEAF24830B8935BE244746DDB81CBE0A316FB5D04 在 c5ce8b55 实际冻结路径另行加载：[队尾3×10](../../qa/Integration-0D7B/queue.json)、[真正送入 OnMapFrameCaptured 的两条绘制路径](../../qa/Integration-0D7B/assets-1.json)（三轮、同目录其余两份）、[36/36 常态原始贴图](../../qa/Integration-0D7B/normal.json)。先定义后引用，换线重用 peer1 的反向顺序也正确。虽与早前私有件逐字节相同，此处是重新跑出的证据；受控合成分区与真实 TCP，不是游戏验收。

**QA-27 / H+A 只读验收**：[规则与复跑入口](../../qa/HaReadOnly/README.md)，[40项判读器自身内存测试](../../qa/HaReadOnly/judge-tests.json)，[旧样例的独立结构结论](../../qa/HaReadOnly/historical-sample.json)。旧样只有12行、无真实Play或原生排帧证据，STANDALONE_ONLY。新的双进程组合没有运行；要求从 H 的确切包、A 收件/真正选中同源到正确 window/surface/本地渲染作用域的原生队列返回一一对应，任何缺失均不宣布成功。即使相关通过也不验实际屏幕、操作或 M1。

**QA-28：只读 H+A 冻件实际离线负对照。** [1CD0/缺参数](../../qa/HaReadOnly/Frozen1CD0/default-off.json)、[两旗均开](../../qa/HaReadOnly/Frozen1CD0/selected.json)、[22份源核对](../../qa/HaReadOnly/Frozen1CD0/static.json)。无实际 packet/slot/window、仅新窗口代数或已退役分别拒绝；没有真实 Play 亦拒。下一颗 [4D5C 负样](../../qa/HaReadOnly/Frozen4D5C/none.json)、[仅 loopback](../../qa/HaReadOnly/Frozen4D5C/loopback.json)、[仅 trace](../../qa/HaReadOnly/Frozen4D5C/trace.json)、[双旗仅查询](../../qa/HaReadOnly/Frozen4D5C/both.json)、[静态23件](../../qa/HaReadOnly/Frozen4D5C/static.json)。缺旗才调 TryInstall，实收 false；双旗不调用；无人挂钩。原始 VkResult 0/1/2/1000001003/-1000001004 直通，未观察真实队列。不同设备/不同呈现窗、零次/多次原生调用拒，从 exact snapshot 源核对，不宣传现实的设备/窗口负例。没有运行游戏或生成真实画面。
**QA-29：原版小人图层分区。** [第一次](../../qa/Pawn08D/wire-1.json)、[第二次](../../qa/Pawn08D/wire-2.json)、[第三次](../../qa/Pawn08D/wire-3.json)，直接链接冻结 85E25BA5CBA60053DF5C63801028A4AD35FBAE67F31297C7850BF2277B2E098F / 专用 E584E44C91C1422F8796546CC3E5DABE771298141994D53A7B37030490DD7722。原作者的合成地图构造仅作输入，QA 将 B 换用真正的原版瘦体与窄尖脸；A 有原版普通男头身和翻领衬衫。独立送收端每轮4路，在不同世界坐标实际读出不同的3/2项原版 SHA 共5种；未知或雾的两端不收任何 mesh、material 或 texture。接收端在 tag1=0/2 时均读取同一个缺覆盖的 tag2 标志，不可授权。新 tag2 实验枚举未并入正式宿主，不覆盖正式游戏、完整小人图或 GPU。

**QA-30：08f 显式分区协商。** 真实宿主 `OnMapFrameCaptured` 的候选 **C28DA6E8A0E4F3BD0264268678BD5067917AD8E5068686BD021BE302EF9DBD5B**，[三轮1](../../qa/Pawn08F/route-1.json)、[2](../../qa/Pawn08F/route-2.json)、[3](../../qa/Pawn08F/route-3.json)。QA 自编路由和断线驱动，旧端复用作者加载适配器但已固定 adapter 以及旧 DLL 摘要，并要求每条实际 wire 回执中的执行 reader SHA 正确。仅 ALC resolver 的准备错误被排除：若未预装，旧 reader 会误退到默认 Context 的 C28D。真正运行 C7D9 只镜像，362F/默认新端用旧地形。真正选择实验模式的自己的连接只收 Unavailable/0 draw/0新定义，不触碰其他三条连线；同一 raw=1 的新 TCP 使用不同 epoch，正常退出、重连、换图不继承；重选才有新标记，旧 marker 不再被采纳。实验可用码的肯定对照仅无 draw 的合成 tag2/状态机，宿主无实际 Pawn producer；未测玩家账号、像素、GPU 或输入。

**QA-31：49A8 接受数据链只读负验。** **49A80160BE899FF3CBACF616C92812907E28BA0E9FE687105142EA2B24DAE663**，[默认拒](../../qa/HaReadOnly/Frozen49A8/default.json)、[只环回旗](../../qa/HaReadOnly/Frozen49A8/without.json)、[双旗实际网络接收](../../qa/HaReadOnly/Frozen49A8/with.json)、[冻结24源独立核对](../../qa/HaReadOnly/Frozen49A8/static.json)。用真实 `ClientReplayPipeline` 和 127.0.0.1 注入正常测试帧，客户端对真正接受的数据逐个保留同一原始 payload SHA；相同 wireFrame 460 的两个消息不同，按实际 bytes 区分，legacy 不补造远端 epoch/map；新 map 先撤旧，普通重连虽同 raw1，分配新观察器/关联。无 native packet 不能提供确切 claim，真正返回值路径仅源审。没有调用 TryInstall、Harmony 或 Queue，没有运行游戏或部署；H实际写完事实、真实 native window、导出、屏幕呈现、M1维持 NOT_OBSERVABLE / NOT_RUN。

**QA-32：08g 实际宿主小人图层支路。** 候选 **39EA9F6AA3DF484F47E1B2008E5BFF6FC8FC92E99E3239EBD32FD139B4310F5E**，[第1轮](../../qa/Pawn08G/route-1.json)、[2](../../qa/Pawn08G/route-2.json)、[3](../../qa/Pawn08G/route-3.json)、[独立验收](../../qa/Pawn08G/IndependentRoute.cs)。原作者受控 Verse 输入构造经独立变更 B 为原版瘦体/窄尖脸，A原版头身/动态原版翻领衬衫。实际 HostCapture.OnMapFrameCaptured 与本地四连接每轮覆盖取回3/2/0层，逐个 mesh/material 对上5组真实像素摘要，定义先于引用；tag1无延迟不等于tag2全覆盖。未知、雾冷端都0引用/0新定义，故意公开一个 Unavailable 而不透露被隐藏的数量或原因；暖端保留旧资产不再引用，解除雾恢复真实素材，改看另一区只引用新两层，回镜像不影响另一端。注意旧 terrain 客机实际解码的证据见08f；08g 此轮仅已知相同旧 kind3 路作为不接收小人的对照，合成图没有地形素材。没有启动游戏/部署；不证明完整原版/模组姿态、GPU或任何输入权限。

**QA-33：大可靠素材预算 A/B。** 真实 `SendTerrainToPeer` 走原版 3 大页＋1 小页、CPU AssetStore，同冻结 [A089 对照1](../../qa/ReliableBudget16/control-1.json)、[2](../../qa/ReliableBudget16/control-2.json)、[4ED 私有候选1](../../qa/ReliableBudget16/budget-1.json)、[2](../../qa/ReliableBudget16/budget-2.json)。各两轮×原有12切换+2稳态和新增2双端检查。两版均在 A 旧出站停留时令 B 的最新纹理/完整视区先到且无额外旧页。4ED 旧待页由3降1，实传7,526,381→3,556,443字节。在人工每发送等待20ms重负样本，换图首个 CPU 完整 A089 402–404ms→4ED 277–282；同图换区394–405→263–268。留在原区3张图齐备变慢，约351–363→381–454ms，仍沿接纳顺序各一次。报告是本机样本，不能推断公网/画面帧率/普遍无断链。未合入、未部署。

**QA-34：510A 私有只读导出负验。** 精确 **510A667A7E810CAA4527711FD21BF009DE362ED28CE4C46D27E7CD160523AD5F**，[默认](../../qa/HaReadOnly/Frozen510A/default.json)、[仅回环](../../qa/HaReadOnly/Frozen510A/loopback.json)、[仅轨迹](../../qa/HaReadOnly/Frozen510A/trace.json)、[两旗时只查不被批准的 QA 根](../../qa/HaReadOnly/Frozen510A/wrong-root.json)、[独立25源核对](../../qa/HaReadOnly/Frozen510A/static.json)。前3档实际调用默认拒的 sidecar，均未关联游戏、不安装、无输出；双旗不调用侧车或安装器，只执行实际拒绝专用 QA 非试验路径的判据。普通/缺失目录、真正硬链接、文件软链接和目录 junction 的守卫均实跑，目标全在 QA 独占目录，未创建真正试验槽、permit 或 receipt。Static 确认路径→许可→句柄→A才可安装、H无原生输入、schema有别于端到端、256行/256KiB/20秒与未连 H 精确出站；没有证明授权运行过程。H exact write、native install、真实窗口或游戏均未跑。

**QA-35：正式选定的诊断冻件 4372 另行运行。** **43722F3F7AA7C6D433F8E7C4374146BAB369C691857825F9BE7B20BE25FA1C9F**，[两孤立构建的25源摘要](../../qa/HaReadOnly/Frozen4372/static.json)，各路径实际独立4档×18个守卫：[第一默认](../../qa/HaReadOnly/Frozen4372/0-default.json)、[第一双旗负向](../../qa/HaReadOnly/Frozen4372/0-wrong-root.json)、[第二默认](../../qa/HaReadOnly/Frozen4372/1-default.json)、[第二双旗负向](../../qa/HaReadOnly/Frozen4372/1-wrong-root.json)（单旗在同目录）。同名源码不转用 510A 票，确切 DLL 两路径各实跑。未创建实际授权标记、未打开游戏/原生呈现/hook/网络或产生真正观察回执，不得作为显示、输入、与宿主精确发送联立或通过实际场景的证据。
**QA-36：08i 私有新基线重跑。** **60A415940A06503D4B4FEBB2468290E4F630A4E76DF3242971006DDCCF19D0CB**，[房主分区三轮首](../../qa/Pawn08I/route-1.json)（另两份同目录）实际生产路在本机回环收到A原始三层、B独立另两层、未授权旧分支及冷未知/雾均无新定义，并抽回到镜像；[真实客机设置回归](../../qa/Pawn08I/setting/result.json) 默认设定走kind3，开启相同镜头重发kind4且立即撤旧源，等待/不可用/部分分别只读，关掉后迟到旧数据不恢复；0draw 上的 HasFrame 不等于呈现证据。[队尾夹具](../../qa/Pawn08I/queue/result.json) 3轮各15，固定API和真实TCP，pawn同源未起发可替换；terrain/pawn 的相同 Unavailable 标记也不跨，可靠纹理和已保留帧不替换。仅私有本地构造源，不测实际窗口、实机行为、GPU、角色全集或真实控制。
