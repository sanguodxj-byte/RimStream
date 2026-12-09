# SESSION-01：隔离自动重拨前后的回放状态
负责人：rimstream_protocol；开发中。只写 Source/Net/StreamTransport.cs、Source/Render/ClientReplayPipeline.cs、本子板，不占用 M1 或独立 QA 文件。对接 QA-01。

旧实现：出站重拨已有，但每次客户端连接都用 PeerId 0；接收队列跨连接混在一起，旧帧、资源表只在手动断开时清。自动连到重启的房主时，数字资源 ID 可重用。当前首项修正是在 TCP 建连后绑定独立本地代际，与房主会话 ID 和游戏 tick 不混用。
QA 契约：StreamClientConnection.ActiveGeneration 是活动代际（从 1 起；无连接为 0）；客户端 TryDequeue 得到的数据包 PeerId 与该连接代际一致。关闭或换线后旧缓存不作新线数据使用。入队无新线上包时也要在下一次主线程 PumpIncoming 重置投影；用户手动断开同理。维持现有 6 字节包头、TCP/LZ4 和包号。无新线快照时不重播旧帧；此项不代表首帧全部依赖就绪、指令幂等、保存恢复或双游戏实测。仅受控本地回环；未部署。
## 已落实与复核交接（2026-12-10 约 05:46，Windows 本地）
- 现实变更：`Source/Net/StreamTransport.cs` 每次成功连接独立单调代际和收件队列；关闭时丢弃该代际的未消费包。由 socket 线程接收时只向本代队列写，即便迟到也不能进入新队列。协议线上格式未变。此代际为客户端对象进程内标记，不替代玩家身份或世界 ID。
- `Source/Render/ClientReplayPipeline.cs` 由主线程在消费包之前发现换代；旧渲染快照、资源索引和旧统计清空。HasFrame 仅承认当前代际。显式断开同样处理。`Source/Sync/ClientAssetStore.cs` 同时清除以本地文件路径为键的纹理对象缓存，避免在后续连接沿用上一条链的路径解析结果；不宣称已实现内容摘要核对。
- 正式项目构建：在模组根执行 `dotnet build Source/RimStream.csproj -c Release --no-restore -p:OutputPath=D:/rimmod/RimStream/_Work/session-01/build/ -p:IntermediateOutputPath=D:/rimmod/RimStream/_Work/session-01/obj/`。本机 SDK 10.0.401、既有 RimWorld 1.7 引用；0 警告、0 错误。开发候选 `_Work/session-01/build/RimStream.dll` SHA-256 `AD00A6A72E941A706BBDD96E725CD953BBB43A81FB8A09ED92E6526C5D932FD4`。未覆盖正式模组 DLL，未部署，未启动游戏，不涉及存档。
- 独立复核已交 QA-01（见同目录 qa.md）。仅编译不是回环重连或画面正确的验证；冷加入完整资源依赖、不同主机世界辨别、持久玩家与回执重发、同图两人实际下令均不在此增量完成范围。
### SESSION-01 作者回环自检（不是游戏渲染验收）
从项目根执行 `dotnet run --project _Work/session-01/selftest/EpochChurn.csproj -c Release`，直接引用已冻结候选。1 个真实 StreamClientConnection、127.0.0.1 上 24 次发 Ping 后立刻断开，连续短连接后第 25 代不含任何旧标记，读到新标记；主动停止 500 ms 无再拨；耗时 5475 ms。独立 QA 的整段回放结果见 qa.md。

## T2-ASSET-02：同代际材质依赖入队
负责人 rimstream_protocol。认领 Source/Sync/HostAssetRegistry.cs 与本次新增专属发送记账和回归文件。保持 SESSION-01 二进制不变，不写 Source/Gameplay、Source/Render 的其他组路径。现有 EnsureTextureSynced 在纹理拒绝入队时也返回合法 ID；材质可能随后被标记已发送，失去再次发送缺件的机会。材质版本不变时目前也不会重新检查所引用纹理的代际。针对这两条修复与本机可重复回归；“进入 TCP 发送队列”不等于“客机 GPU 建好”。
### ASSET-02 冻结，给 QA-02（仅主机发送端）
- 候选 DLL：`_Work/asset-02/build/RimStream.dll`，SHA-256 `1B50951EC3E0AD225251EBF8E2269EF6D180FF43B16A759799A72BB665028A8D`。正式项目本机 1.7 引用离线 build 0 警告/0 错误。与 SESSION-01 独立路径，不覆盖其样本。
- 正式入口：`HostAssetRegistry.EnsureTextureSynced(tex, peer, state)`；每一依赖的 TextureDefine 若队列拒绝则回传 0、不记 SentTextures。`EnsureMaterialSynced(mat,peer,state)` 先复核本代所有可序列化纹理 ID/代数，再按 `MaterialDeliveryBook.Decide` 允许发送。材质拒绝入队时不更新绑定指纹和缓存；下次访问重试。已入队的纹理不重复发；超出可知范围的资源内容没有被伪造。A、B 共享纹理时，新代数成功入队后，两件材质即使自身版本未换也分别重绑；不同连接独立记账。
- 可观测标准：同代正常压力测试中，纹理没入队时看不到引用它的新 MaterialDefine，也没有材质已发缓存；释放压力后线上先 TextureDefine、后 MaterialDefine；再次访问同一版本不重复发送，代数改变重新绑定。暂不承诺首个 FrameSnapshot 不引用缺网格、材质或 overrides，也不把可靠 FIFO 接纳叫成 GPU ACK；ASSET-03 的接入位置和降级策略须单独协调，不能靠整帧永等解决。
- 作者可重跑：项目根 `dotnet run --project _Work/asset-02/selftest/MaterialLedger.csproj -c Release`。直接链接本地正式 MaterialDeliveryBook.cs，18 个断言全部通过：部分依赖、纹理/材质未入队后的重试、同材质同代缓存、共享纹理换代两件材质各自重绑、对端隔离等。没有打开游戏或渲染；独立 QA 用上述固定候选另验真实入口与队列。
## ASSET-03：逐绘制缺件门、部分帧及旧格式互读（Windows 本地，待独立 QA）
- 冻结候选：`_Work/asset-03/build/RimStream.dll`，SHA-256 `8D0B0FBFF1A3B5B7617D4141D4E09B6403782F636F4E6AC4868B863EF565A970`；正式项目构建 0 警告/错误。ASSET-02 与 SESSION-01 原 DLL 未覆盖。
- 写入界线：`HostCapturePipeline.SendFrameToPeer` 的构造/投递快照末尾才执行 `FrameAdmission.Select`；不改上行 pump、不改相机。对每条已提交 draw 核对该 peer 的网格、材质、覆盖纹理的队列状态；依赖仍缺就只跳过该条，保持其他 draw 的相对顺序，不在队列中堆旧帧。缺件未恢复则持续明示降级，不用超时冒充完整。下一次访问成功入队的依赖可随下一幅被发送的最新帧恢复。对捕获以前已经丢失的引擎提交、内容摘要不匹配/白纹理、GPU 实际绘制、所有来源同轴呈现，无保证。
- 格式：`StreamSerializer.WriteFrame/ReadFrame` 处理已完整消费的旧 Draws 列表后可选扩展；小端 UInt32 `0x31585352`（ASCII RSX1）、byte envelope=1、UInt16 扩展体字节数（≤512），每项 byte tag、UInt16 length、payload。`tag=1,len=4` 的 Int32 DeferredDraws：0=本帧**发送端**没有推迟候选，正数=有缺件，-1=无声明（不编码）。未知 tag 按长度跳过；可识别 tag 重复/错误长、整个尾记截断或版本不支持则拒绝该帧。在同一尾记下为 T4/T5 另行登记 tag，不占 tag1、不另拼尾记。当前客户端没有将数字签发为可游戏操作权限。
- 客机 `ClientReplayPipeline.CurrentSnapshot` 仅认活动代；`SenderDeferredDraws` 在断开/换代/旧帧为 -1（未知）。有可用对象且部分缺失：仍可观看、`StatusText=Partial`；全部候选缺失：`HasFrame=false`、`StatusText=Waiting for assets`。T4/T5 只能考虑正在显示且无已知缺件的画面，并另核实际呈现票据/地图/视口/玩家权限；`HasFrame` 或 `SenderDeferredDraws==0` 单独都不授权操作。未部署，未双游戏实测。
- 冻结旧端 1B50951E 阅读新端具 14 字节尾记的真实产物，保留帧号；新端读旧帧得未知，新端表示部分/无延迟。另测未知字段跳过、逐字节截断、重复、负值、长度不匹配与未知版本，符合约定。入口 `_Work/asset-03/wiretest/FrameWire.csproj`：`new <asset-03 DLL> <new.bin>` 后 `old <asset-02 DLL> <new.bin>`。
- `dotnet run --project _Work/asset-03/gate-test/FrameGate.csproj -c Release -- D:/rimmod/RimStream/_Work/asset-03/build/RimStream.dll`：正式 FrameAdmission + TCP 客机状态，4/4 候选缺件时进入等待不显示；持续 120 幅有缺件时，每幅 2 条可用 draw 维持正确顺序，不被另 2 条阻塞；依赖补齐下一次投递恢复 4/4；旧网格修订与未入列 override 没有漏过。测试输入是受控资产记账，不冒充引擎双开绘制、完整资产到达或输入可玩。
## T2 MULTIPEER-04：首帧拒绝重试、两端隔离与跨代发送量
认领独占 `_Work/multipeer-04/` 的可复跑测量程序/数据，不改任何生产源和前几轮冻结候选。输入固定 ASSET-03 8D0B0FBF。以同一房主线程顺序投递、独立真实回环 TCP 连接，明确区分“入队”“实际收到可解码帧”“GPU 实际显示”；与单端基准比较，另计各端纹理/材质/网格定义数量与错序。
### MULTIPEER-04 实测回执（Windows；无生产改动）
正式冻结候选 ASSET-03。真实原版传输对象 `StreamPeer`（每个套接字独立发送 FIFO）+ HostAssetRegistry、FrameAdmission、TCP/LZ4 帧编解码；同一投递线程，依次给堵塞端和健康端投递。回环监听手动绑定 127.0.0.1：不运行正式对外监听器/游戏。负载为一个 CPU 三角网格、一份 1px 纹理和材质及一条受控 draw，不是殖民地压测。主动在发送线程冻结并填满一个 256 槽队列，非公网模拟；“首帧”指对端解码到带已到达的依赖的包，不是游戏 GPU 实际首屏。
- 交替 5 轮单客机和 5 轮已在场的客机 A＋新加入却受阻的客机 B。各轮 1 次 A 基线帧 + 80 次投递。受阻期间 B 的 400 次帧均被拒绝、未误计成已收，A 实收 400/400 个目标帧；单端对照也 400/400。每次对照两边定义均先于引用，错序 0。
- B 释放拥堵并重投最新帧，恢复阶段每轮 45.23–48.03ms（含排空这 256 个探针小包及末尾对照标记），未回放被拒绝的 80 幅。A 在全程仅收到 mesh/texture/material 各 1；B 的首次成功代际分别 1/1/1，同一监听点关闭并重建 B 的新代也分别 1/1/1，均未导致 A 重发。A/B 的实际收包计数，不采用入队前 NetStats 作为成功证据。
- 房主投递循环耗时 P95 的跨五轮中位：单端 84.5µs，双端 131.9µs；存在额外工作，不是免费的。A 从投递到用户态解码的各轮 P95：单端 180.4–330.4µs，双端 159.4–337.6µs，范围重叠。小规模实验只说明受阻端没有饿死健康端；不能推断真实主机帧时间、64 位大资源/高并发、真实渲染时延或公网稳定性。
- 数据 `_Work/multipeer-04/results.json` SHA-256 `6FC52158C945195890F01245BA1AF7764CCD304BBB4C8611A25DB1D515AF15E3`。复跑：`dotnet run --project _Work/multipeer-04/Multipeer.csproj -c Release -- D:/rimmod/RimStream/_Work/asset-03/build/RimStream.dll D:/Steam/steamapps/common/RimWorld D:/rimmod/RimStream/_Work/multipeer-04/repeat.json`。探针以本机 Assets.zip 初始化 shader，不读存档、不部署。
- 已归还三份共享源写窗（HostCapturePipeline、ClientReplayPipeline、StreamProtocol）；后继 T4/T5 由总板协调。此次作者测量不替代 QA-03 独立签核。
## MULTIPEER-05｜增加纹理页和绘制项：ASSET-03 在持续背压下不合格
同一冻结 8D0B0FBF，专属 `_Work/multipeer-05-heavy/`、临时回环端口。候选真实 StreamPeer、LZ4、发送端 Mesh/Texture/Material 准入、帧门和解码；4 个确定性合成 RGBA 纹理页、按页面复用材质，每条 draw 像生产捕获一样重新确保网格/材质，不以“每种材质只检查一次”的假设美化压力。单个共享小三角形可复用；并非实际殖民地、GPU、模组或 WAN。较大纹理压缩率因素材生成方式而有局限。每档三轮；第一轮中档包括 JIT。
|4 页 RGBA；每幅绘制数|健康冷端第一份完整可解码数据|填满的 B 释放→成功帧|B 同端点新连接→成功帧|持久在线端热投递 P95（按轮）|
|---|---:|---:|---:|---:|
|512² × 4＝4MiB；1,024|24.35–167.56ms|46.30–76.66ms|13.18–14.08ms|3.86–12.03ms|
|1024² × 4＝16MiB；4,096|43.39–69.90ms|77.10–102.96ms|30.64–45.28ms|3.97–4.73ms|
- **背压失败点**：共 30/30 个堵塞端 offer 触及本探针防护（每次最多 160ms 或全进程新分配 96MiB，按 draw 边界检查；生产候选没有此保护）。中档每次只完成 38/1,024 个 draw 即分配平均 96.8MiB；大档才 10/4,096 个即平均 101.9MiB。被强制截短的五轮窗口，A 虽每次 5/5 帧都进，但输出节奏只有 9.58–12.96Hz；完整未截断的背压帧未测，不得报隔离成功或固定 FPS。原因与代码吻合：同一帧同一 peer 反复 EnsureTextureSynced→WriteTexture，而 TryEnqueue 在检查队列前又做 Encode；拒绝不记 cache，后续相同纹理重复做高成本工作。
- 正常/补齐后的每个连接只需网格 1、纹理 4、材质 4，三代均无错序；每一代解码得到 4 或 16MiB 页像素（探针不在 GPU 留存）。每代资产线上约 1.08／4.36MiB，每平均帧线上约 11.34／45.00KiB。三角形真实 CPU 资产、相同网格和矩阵实例化分布不等同真实地图的不同网格数量。每 10ms 抽样全测试进程（含收发两端、运行时），工作集峰值 122.5–171.2MiB、托管堆峰值 70.6–124.2MiB；最大 256 个队列项为主动制造的拥堵。队列数据字节采样峰值最多 1.09MiB，采样可能错过短峰值，不含在途 socket/GPU。
- `dotnet run --project _Work/multipeer-05-heavy/Heavy.csproj -c Release -- D:/rimmod/RimStream/_Work/asset-03/build/RimStream.dll D:/Steam/steamapps/common/RimWorld D:/rimmod/RimStream/_Work/multipeer-05-heavy/repeat.json`。原始结果 `results.json` SHA-256 `115B01E111DE9FA613A5C22CBD45A7FEEA99E7F82A747F0265052D9C962C85CB`，含逐次探针触发位置、时延和逐端字节计数。候选级修复应以相同夹具对照，未改正式共享文件。
## MULTIPEER-06｜两项改动的同负载拆分对照（仅独立候选，不在正式树）
基于 integration-m1/run-20261209T215614377Z-4c460562 的 14 个冻结源码输入按逐文件 SHA 校验取样；生产初始对照 DLL 为 8D0B0FBF。`_Work/multipeer-06/{scope,preflight,both}` 各自独立 Source 和 build。scope 仅令同一 peer、同一次捕获对相同 ID/修订的失败重活最多做一次（离开捕获清空，下次重试）；preflight 仅在读取/复制 CPU 资源和编码前非阻塞检查可用队列空间，最终仍用 TryAdd 确认；both 同时做两者。未修改正式 Source，也未更新安装。
|4 页 × 1024² / 4096 draw，15 次受阻 offer|触发保护|平均走完条目|平均新分配（全进程估值）|平均 offer 成本|
|---|---:|---:|---:|---:|
|旧冻结件（同夹具复跑）|15/15|10/4096|101.876 MiB|57.75 ms，已被测量保护截断|
|仅每帧每 peer 去重 `7E2C4C80`|0/15|4096|41.209 MiB|26.50 ms|
|仅编码前判满 `8FCD34E6`|0/15|4096|0.473 MiB|0.76 ms|
|组合 `1AA82B06`|0/15|4096|0.473 MiB|0.79 ms|
512² / 1024 draw 的另 15 次也为原版 15/15 碰限、三个候选均 0/15；四组平均分别分配 96.814 / 10.295 / 0.121 / 0.120 MiB。在“队列持续正好填满”的样本，编码前判满承担主要收益；去重不是比只判满额外快一倍。大档组合健康冷首帧 27.77–39.79ms，释放 B 后当前完整帧 60.07–77.15ms。三条连接各送 mesh/texture/material=1/4/4，未见旧 B 影响 A 或新 B 漏补。不要声称整个进程 RSS 下降：大档组合采样峰值 296.1MiB，含双方、CPU 解码及运行时；平均分配是受阻 offer 的局部指标，不是 GPU 占用。
- 证据：`_Work/multipeer-06/result-{original,scope,preflight,both}.json`；组合 DLL SHA `1AA82B0647B811AB8E4607E48303983836047FF9231DEF513931CD499E6D3C78`，结果 SHA `A860A0B6CF4388B51B0C7F1D97BF7AB19FFEB6CF8464A6DF195EE98A8D62BEF0`。仍是本机 loopback 受控、非实机。
- 拟合入界线，未会签不写：`Source/Net/StreamTransport.cs::StreamPeer.CanEnqueue/TryEnqueue`（不动 QA 的 StreamHostServer 或 Listener）；`Source/Sync/HostAssetRegistry.cs::PeerAssetState.BeginAssetFrame/EndAssetFrame`、三个 Ensure* 方法；`Source/Render/HostCapturePipeline.cs::SendFrameToPeer` 开头唯一一行进入 scope。T4 写的是同文件另一方法 OnMapFrameCaptured；必须先结束其物理文件写窗，或由唯一集成人合并。无新的包号、玩法方法、客户端、视口、画面状态或共享 UI 修改。独立 QA 与后继常态样板另记。
## MULTIPEER-07｜正常流量、真实原版图像、换代不偷发（候选 1AA82B06）
独占 _Work/multipeer-07；正式源码、原版 PNG、存档与安装未改。源为本机 `Data/Core/About/Preview.png` 1920×1080 RGBA，文件 SHA `168A6A6E3B97B63BDE6B0DDCC9CD20540AAE54AA09A8C90C7355AB6009977D70`。只解码原像素，不重绘；种子 83107 取 18 个原图随机窗口，实际宽 92–447、高 33–318。原始裁取坐标/像素哈希保存在输出里；素材不发给外部。
- 常态按每个新纹理＋材质＋帧一组、本机 FIFO 上组已到达再开始下一组：两个 peer 共 36/36 组正确投递，线上真实纹理 ID、解码 RGBA 哈希、材质引用、随后帧号均匹配，72 个纹理/材质定义；本样本 0 常态误拒、0 热重发。不是所有图或任意突发都承诺不拒。
- 精确压力边界：A 当前捕获遇满，不登记；B 在自己作用域立即得到同一纹理并逐像素哈希匹配。A 释放队列后同一捕获再次请求旧资源仍被抑制，没有迟到包。下一捕获只请求新纹理，线上只有新 ID；另一次捕获明确请求先前旧纹理时才正常发送。新建 peer 初始无自发包，重用全局纹理 ID 只按新请求送一次，没有继承前代缓存/过期重放。测试使用正式生产公开资产及 TCP 对象；帧仅用于消息次序，不是 GPU 画面验证。
- 可复跑：在专属目录执行 `python read-input.py`，然后 `dotnet run --project Normal.csproj -c Release -- D:/rimmod/RimStream/_Work/multipeer-06/both/build/RimStream.dll D:/Steam/steamapps/common/RimWorld core-preview.rgba repeat.json`。证据 `_Work/multipeer-07/result.json` SHA `3D473F538B774CE223CE4637A242010159A15E82FB9873230E2863767EF14027`。拟合入的三文件/逐方法及 T4、QA 共享写窗见 MULTIPEER-06；没有正式合入/部署。
## SESSION-08｜背压修复已按会签合入本机开发 Source（未部署）
总板对照纯 T4-04 冻结与 live，三份旧哈希逐一匹配后才开放唯一三文件写窗。仅在本机 Windows 上，先用 MULTIPEER-06 已独立复核的候选窄 diff 对应三处锚点制作冻结源，构建成功后再以当前 live SHA 检查应用。没有整件覆盖旧传输/捕获文件；正式源码写窗已归还。
|正式源码|旧 SHA-256|新 SHA-256|限界|
|---|---|---|---|
|Source/Net/StreamTransport.cs|1C691E091B5BD9C45199B82E5C6B15094E9DA14B49F89F55BDEFEBAE0AD171AE|E33D13878336E712304301F4A101AD041DF457429301FE915460B9DDFAFAB4A7|+9/-1；只写 StreamPeer.CanEnqueue/TryEnqueue，StreamHostServer 监听默认不动|
|Source/Sync/HostAssetRegistry.cs|7ED6FB8479CAC245F09DE24ED83DB85A7855BCF8C59006E98638BCB1A62AEBDF|5D3C97F0C290D458B590EB7F7994265739135AB8CB6D358D9512D95B7F3512E4|+37；PeerAssetState 作用域和三个 Ensure* 入口|
|Source/Render/HostCapturePipeline.cs|60001BE25F5E8991F9C009B45C1416C887B226D70D0D9323F44D3672F9B671E0|828FA0A19497AE6065C22EC727193250F0715D140F7BEA23AC1AE3C262F62D09|+1；只在 SendFrameToPeer 入口进入作用域，保留 T4 OnMapFrameCaptured 上行|
- 冻结路径 _Work/session-08-integrate/{Source,manifest.json,narrow.patch,applied.json,build/RimStream.dll}；narrow.patch SHA 77EEF75BE02345802D4DA9C056AF85310543ABFF11B53336F6C57A7A07907F59，manifest.json SHA 004E712F7F11948A31B301ECAB825FF76B65535470E8CE123429DE5F42B20B11，逐文件 19 件含 csproj。作者组合 DLL SHA 44328E210AA302801B52D912D8BD723899DE5897CF14F1AE80DACACF765E986B，Windows .NET 10 Release 0 警告/0 错；同一快照的 T4 读取/UI、RSX1 与既有 M1 源均保留。客机回放源、StreamProtocol 源及开发模组原 DLL SHA 5F3180DF432D5FD0E2557FDE1C5E318D9057D3B36B51C5DC48BF36B90133C94E 未变。未部署、未开游戏。
- 作者对这颗确切组合回环重跑：normal.json SHA 57AE7500291808270C46EB9377E1194D55671549F0FA25514A82D204CB50A5F1，18 张真实原版裁图×双端 36/36，对端、封包、下一明确捕获重试、不串世代均通过。heavy.json SHA 3ACB2226559F868D772A9EF746DB6DC8DB225AED4CA0295860E909DDA35649FC，两档 30/30 受阻 offer 走完对应 1024/4096 项且零触及测量保护；健康端 30/30 帧，资产定义顺序错 0。大档局部均值 0.473 MiB / 0.864 ms（包括局部遍历/拒绝，不是游戏整帧）；健康端首个可解码完整快照 30.08–34.30ms，放行 B 后 62.51–91.34ms、重新建连接后 24.80–30.06ms。只是本机真实 TCP/发送与解码，不证明真实殖民地、长期多人、GPU 或公网。
- 复跑既有程序：Normal.exe 入口等价为 dotnet _Work/multipeer-07/bin/Release/net10.0/Normal.dll <冻结DLL> <RimWorld 1.7目录> <core-preview.rgba绝对路径> <新输出>；Heavy 同上用 dotnet _Work/multipeer-06/bench/bin/Release/net10.0/Heavy.dll <冻结DLL> <RimWorld 1.7目录> <新输出>。不覆盖冻结证据。已交总板和独立 QA 验证新 SHA；旧候选票不自动继承为正式组合的独立验收。


## CAPTURE-09｜实捕获里面已存在、但资源登记缺失的持久项不能冒充完整
与 SESSION-08/T4-04 不同的新作者冻结候选；**未获正式 HostCapture 单写窗，只交 QA/总板复核**。在本机用真实 MeshDrawFrame.PersistentDraws、真实 SendFrameToPeer、TCP/LZ4 收包和正式 ClientReplayPipeline 验证：当前开发源对应 44328E21，显式提交一条但网格或材质无法从主机登记找到时，直接跳过且对端收到 0 draw / 0 deferred。客机显示 HasFrame=true。混合的三个已捕获项虽正确保留两条顺序，仍漏报一条缺件。仅一个条目同时缺 mesh/material 应计一项。
- 候选只改 HostCapturePipeline.SendFrameToPeer 内已枚举的非空 persistent item 两项登记检查及现有 deferred 求和。Mesh/Material 其一缺，此项只计一次且继续独立项；登记后重新进入正常 FIFO/Gate，无需新网络标记。区分**真空捕获列表**（0）、**捕获列表内存在却尚未登记**（正数）和**已登记但尚未成功接入该 peer 队列**（FrameAdmission 原计数）。未捕获或未投影的内容、GPU 属性或未知材质仍不能靠 0 证明完整或发放交互；镜头范围、T5 许可另核。
- 冻结候选 _Work/capture-completeness-09/candidate/build/RimStream.dll SHA 7584807A27C9B4DD7B408C218E8AE73199985A4A256B5123DBCDEE2BE3F29BF1，0 警告/0 错；输入旧 HostCapture SHA 828FA0A19497AE6065C22EC727193250F0715D140F7BEA23AC1AE3C262F62D09，新 SHA 3D96769FA412A17A0C233A0E2177C5026662832356541C221BCAD9620771165D；独占路径 candidate/narrow.patch SHA 2C3058F9986CF2C99C0E6423477B016B7D910B0CB2A68B4D86E961FDEEBF9800。不涉及 T4 的 OnMapFrameCaptured、T2 发锁、M1、输入与包格式。2026-12-09 UTC 查正式 HostCapture SHA 仍是 828FA0A1。
- 未修对照 baseline-full.json SHA 175E337049E525B5822C08D93A977213635D1026A983C0B22F828656F39BF34E，原作者组合 3/7 捕获用例符合期望且客机等待失败；候选 candidate-full.json SHA 87E8ED2022E33B5D7017F9A79DE3D346C6AC80AEFAFE4F84089F8DCD50B3AB43，7/7 捕获＋正式客户端等待 1/1 正确，缺两项只计一个、保留顺序、真空与重新登记恢复对照均过。无实机/GPU/部署，后继独立 QA 不沿用作者票。复跑在模组根 dotnet _Work/capture-completeness-09/bin/Release/net10.0/CaptureProbe.dll <被测 DLL> <实际 RimWorld 1.7 路径> <独占新 JSON> <baseline 或 strict>。


### CAPTURE-09 在 T4-05 上重锚（依旧独立候选）
- 新正式 T4-05 HostCapture 前置 SHA 6BEB048E85965AA2694FE232107C437C58FF186526D59FEEB30B91D6C4765AFB；仅给旧 SendFrameToPeer 重放 CAPTURE-09 三个精确字节锚，后置 SHA E6EFB3779F1B3C6F08369F26DE6CF442B6AD888973960F48FE22087EF2F5D8BA。保留 BOM/CRLF、T4 Opt-in / OnMapFrameCaptured / SendTerrainToPeer 逐字节与正式一致、T2 tag1 和 BeginAssetFrame 不动；其余 19 份输入逐字节相同。
- _Work/capture-completeness-09/rebase-t4-05/{baseline,candidate}/build/RimStream.dll：T4-05 现状对照 AD24C4361166423D40C2D285FFC2CDB3BEC65B9B4B00EFBDBF98B1ADC2B4BC24；窄候选 1BED51DF7B402D7661E4F19063E4C54FCAB24B129B3735B99E4A91FE03B04013。两份通过本机 1.7 引用编译 0 warning/error。新对照仍 3/7 且正式客机假可用，新候选 7/7 且正式客机正确等待。新 patch SHA 362E16B23E0CAF1BA1AD208CEC777EE64A055FF3D8E61E3B632388468BE844CD；不把旧独立票 7584807A 当新组合的证据。
## HOST-LIFECYCLE-10｜连退发布顺序与短时慢观察者（候选冻结，不改正式）
- 普通本机连接和关闭 TCP。短暂停住第一个 PeerConnected 订阅者，显式回环对照 F8064E2B… 3/3 看到 B2 的 disconnect→connect，主机只剩 A1，但第二订阅者留下 [A1,B2]。重连为 B3，A 持续收 Ping。这是生命周期订阅真证据，不证明游戏角色或权限实际出错。
- _Work/host-lifecycle-10/candidate/build/RimStream.dll SHA 434163FC78B730F846E84B232671016916099377B771A2C4A8B06B18B7C4FE12；只改隔离 StreamHostServer：socket 发布、关闭回调、通知排队共用短锁，异步独立投递不堵 TCP，异常订阅者相互隔离。三轮 connect→disconnect 且名册等于实际 [A1]。慢加入通知时，A1、新 C3 两连接实际都入站（旧仅 A1）；停止后三个 peer 各一次退役，B2 晚退役未删新 B3。复跑见 lane 的 HostLifecycle.csproj 和 baseline-full.json、candidate-full.json。
- 只绑定显式 127.0.0.1:0；默认 IPAddress.Any 未动或调用。正式 Net 仍 E33D13878336E712304301F4A101AD041DF457429301FE915460B9DDFAFAB4A7。**此冻件是无上限对照，不可生产合入**。当前真正 HostCapture 又用裸 int 的共享字典；生产接前需把缓存按具体 listener/会话及真实 StreamPeer 隔离，处理同端口 Stop→Start 晚回调；不要让慢的 Connect 回调重置已初始化同代状态。
## HOST-LIFECYCLE-11｜在 434163FC 上做三轮有限负载、退出和异常收口
- _Work/host-lifecycle-11/result.json SHA 3105B9BD109A274D0D77D0BACEE8B0742552A21E4F72EB18A210C3CA97000E76。每轮 28 个短连接 + 1 个长连接，7 个健康端 Ping、29 个 peer 的 58 个事件都完整且每 ID 连退各一次；短缓观察者造成约 56 条待分发，释放到完全排清 0.88–0.90s（含系统线程间隔）。
- 同端口 Stop→Start 三轮，两个 listener 都获得裸 ID 1；旧事件延迟，新实际通信之后才放行旧通知，按实例实测只撤旧。每轮故意设置 3 次加入 + 3 次退役观察者异常，后续观察者仍收全部记录；空实际连接列表、测试用旧新 socket 关闭、通道完成。T5 已以同 SHA + 真实回环在 host-retirement-02 独立示证，旧 A release 不可用，新 B 锚点不受影响；不是世界指令。此有限测试不代表无限慢回调有界。
## HOST-LIFECYCLE-12｜严格限制通知积压与缺口对账（候选冻结，不改正式）
- _Work/host-lifecycle-12/candidate/build/RimStream.dll SHA DD9FD43F73351A790E7C709032DD4FB415160070E915CF014E90FAF3B3391566。正常差分排队最多 64 + 一个正在执行的通知；唤醒 Channel 单槽、非阻塞、不在接收线程执行。首次满则将待投递尾部及当前变动合成显式缺口，每个 listener 的 GapEpoch +1；缺口未被取走前继续统计算入 CoalescedTransitions，不重播过时差分。每次真实入/退更新 MembershipRevision；处于较早回调时仍可同步读到新的缺口。
- 接口：StreamHostServer.GetPeerLifecycleStatus() 提供 MembershipRevision / GapEpoch / CoalescedTransitions / PendingDeltaCount / ReconciliationPending；GetPeerLifecycleSnapshot() 在同门内取状态和真实仍在线的具体 StreamPeer 引用，快照不是永久有效；PeerReconciliationRequired(PeerLifecycleStatus) 是滞后的提醒，不能代替当前快照。T5 每个手势开始、继续及落地前核对当前 listener 对象、当前 gap 与真实 peer；gap 改变/missing/已退役时清理旧锚与未决输入、重新扫描。只接受重新建立的意图，不恢复旧鼠标释放或授予透过旧快照的权限。当前正式 HostCapture 的裸整数共享状态必须换具体 peer 或 listener 局部缓存，并按当前联连快照重建；这份候选不擅改 T4/Capture/M1。
- 首次同一进程有界回归，停住加入观察者，随后再停住第一次差异对账观察者。76 个合法短 TCP／16 次健康线 Ping 均收到；实际排队达到但未超过 64。两次同步缺口 1、2 在对应通知仍阻塞时就可见，放行后两次明确提示、用最新快照只剩 A1/D80，没有去世的 B2/C41；恢复后原始逐项通知继续。全部 162 次实际成员变动 = 156 次合并对账 + 6 次精确投递，退出无待分发。overflow.json SHA B5497A683ACA05B9EB95F5A2CBE8875906918CB2E4B1258E95DFDD22165A331E，过程约 2.53s。
- 交独立 QA 的可重复入口：模组根 dotnet _Work/host-lifecycle-12/bin/Release/net10.0/OverflowProbe.dll <准确冻件 DLL> <RimWorld 目录> <新 JSON>。.NET 10.0.401/Windows，回环测试，未部署、未运行游戏、不改正式 Source；长期 T5/真实世界/公网不由此证明。



### CAPTURE-09 T4-05 窄写窗收据
总板/root 复核并指定唯一写窗后，实际正式 HostCapturePipeline.cs 从 6BEB048E… 到 E6EFB377…，只写旧 SendFrameToPeer 三锚；已退窗。真实源命中同一 1BED51DF… 冻结快照，该候选仍在 _Work，不替换运行 DLL。流式协议、客户端、镜头和 Net 指纹前后相同，原 1.7/Assemblies/RimStream.dll 仍 5F3180DF…，未部署/未玩。收据 _Work/capture-completeness-09/rebase-t4-05/applied.json SHA 4319E4F39EAB4C9EC227CF8C5E638B87313D468A142147D4F36A542757DB26D3；对新 SHA 的独立票由 QA 行负责。

### HOST-LIFECYCLE-12 正常路径附加回归
在确切 DD9FD43F… 上另跑无溢出旧夹具：三轮交错连退按序、慢订阅者时不同连接继续、晚退役不删新连接（normal.json SHA 17361E1E422584072C55098257C2FCBC57A8DECD3AEF88D67DB9628488581679）；三个同端口重开重号、84 个短连接/21 个健康 ping/174 个逐项通知、18 次故意订阅者异常全隔离、旧新 socket 和单槽唤醒通道收口（sameport-exceptions.json SHA 3CEF7457201D15E07FB422FCD8F59E1C585E870294A0EB9AA10A15D77C85A106）。正常验收与 64 槽有界溢出证据并列，不用一项代替另一项。正式 Net 仍 E33D1387，生命周期没合入。



## ASSET-LIFETIME-13｜主机资产缓存随真实连接对象，通知只写诊断（独占冻结）
- 主机原正式 HostCapture 用裸 peerId 维护共享资产缓存，慢加入会替换已初始化值，跨同端口重开数字 ID 会重用，晚档退役可能删除新状态。候选把字典换成 ConditionalWeakTable<StreamPeer,PeerAssetState>：既有主发送循环的唯一 AssetsFor(peer) 在通用和目标地形判路之前取同一真实对象的状态；加入、退役、对账缺口只写诊断，不清除、不替换缓存。没有改 SendTerrainToPeer 或 SendFrameToPeer 字节；T4 地形范围、fog、T2 tag1、CAPTURE-09 及连接/初始配置均保留。关闭后只有真实连接对象曾作为弱键，未声称全局资源登记表或 GPU 驻留被释放。
- 本地开发组合来自正式 CAPTURE/T4 文件 E6EFB3779F1B3C6F08369F26DE6CF442B6AD888973960F48FE22087EF2F5D8BA 和有界候选 Net 文件 BCC162407248FED539AD3EAC2C16C7CF73AF91B75723C6D2E52B3D14245FA154；只在 _Work/asset-lifetime-13。变更后候选 HostCapture SHA E316E81D4054808E3291DCBF989F35DA455CE1F535572927EACC72516F523194，host-only.patch SHA 2B280571B544D210E31AFCDA5B2DA1318E49B77A5DE1E0ECCB4F463A585F3BF6。20 文件输入快照 manifest.json SHA 12FD2B5669CC36EA882E4327EFB8A229D33F27D80D40DB0FB52A0ACB48232932，Release 0 警告/0 错；候选 DLL SHA 72BB3658CD1021B80C9B54BE1FAA5E3962C9BA1626B074A262AE455F5F8F1269。
- 3 次都在同一端口停止重开，老新数字 ID 都为 1。用真实 native Map/Section/Layer CPU 合成几何，调用正式 HostCapture 的同一状态入口、两个正式发送方法及真实 Stop；用显式 loopback 服务器夹具和生产诊断钩子，不调用默认通配 Start，不启动游戏。老连接先普通帧再目标地形，新连接先目标再普通并混用。每条 TCP 始终正好一份 MeshDefine + 一份 MaterialDefine，先定义后引用；新连接首帧确实重新定义，晚加入和晚退役均未恢复旧状态或让新状态重发。目标区域依旧为 PartialTerrain，不代表可操作；无实际画面/GPU。三个相同 JSON 的结果指纹 03BC5267BF42CD3386798124A1DCE5120C37A98D7B84108FA1850AB6B516FC22。
- 在夹具仍持有 HostCapture 和新连接、新缓存时，等待已关闭旧连接、放行退役，用 WeakReference 检查：每次本测试强制 GC 的首个观测点看到旧具体 StreamPeer 和旧 PeerAssetState 均不再存活，新有效缓存继续命中。这不是生产回收时延承诺，也不等于堆或 RSS 绝不会增长。已独立跑 HOST-LIFECYCLE-12 76 个短连接/两次 gap 同候选未回归，输出 overflow-unchanged.json SHA 8A759B85D85CEC7EDE6B81CFF3660203388A8F730480E2003C9581A4CF77F5AA。
- 复跑：模组根 dotnet _Work/asset-lifetime-13/bin/Release/net10.0/AssetLifetimeProbe.dll <上述冻件> <RimWorld 1.7目录> <新 JSON>。正式 Host 仍 E6EFB377、Net 仍 E33D1387；所有候选保留、不申请/占用 T4、测试 Start 或生产单写窗，未部署。



## FIRST-FRAME-14｜真实原版 RGBA 冷/暖首帧与物理排队 vs 晚登记
- 精确定版为总板的 18 件 T4-05/CAPTURE-09 纯组合 385784D6448F83CB324FCA7421D8A30A6545CA99B51170D7F30D23356A3C144D，未带游戏 Start 环回或后继生命周期。源是合法已安装 RimWorld 1.7 Core/About/Preview.png，取 128×128 裁图和 1920×1080 全图，像素 65,536 和 8,294,400 B，实际独立线上 62,906 和 3,556,460 B；不把预览艺术当作实际地图场景。两份真实 CPU 网格、材质、纹理，沿实际 SendFrameToPeer → StreamPeer 编码＋真实 loopback TCP → 原样转发＋独立线序/计时 → 正式 ClientReplayPipeline 主线程 Pump。物理包到达与解码/状态分开，客户端 CPU 像素从正式 store 取 SHA 一致，Fallback=0。只有逻辑可看/完整 CPU，不是已提交 GPU 或屏幕已显示，也不是可下令。
- 4 组×3轮。以建 TCP 后第一个主机捕获为 t0；第 1 轮含 JIT。人工每项等待取既有 StreamPeer 延迟 hook 设 20ms，各项时钟/Windows 调度可更久。这不是测得 RTT、真实公网、丢包或带宽；单独的晚登记约 184–188ms 是夹具规定的素材未就绪，两因素不混。暖帧在实际 wire marker 证明队列清空后发，所有连接均 MeshDefine/MaterialDefine/TextureDefine 各 2、单素材只次、暖帧不重发依赖。
|条件|首个逻辑可预览，ms|首个完整逻辑 CPU 帧，ms|暖帧，ms|
|---|---:|---:|---:|
|两份素材从开始均可用，原生本机|47.91–65.72|47.92–67.49|1.08–16.04|
|两份素材从开始均可用，人为每出站项20ms|230.36–233.37|230.37–233.38|46.45–47.01|
|大材质晚登记，原生本机|13.19–13.90，1/2 draw|218.52–223.72|15.33–15.55|
|大材质晚登记，人为每出站项20ms|135.93–138.13，1/2 draw|414.20–419.67|45.67–46.71|
- 证据 _Work/first-frame-14/result.json SHA 5C079FC89BC49ACDB5F430E2395BBDFE569EC902444483A65123C327C84E676A。texture-inputs.json SHA 07AA3EF38D45417EE4E3B7A826D69949117A89516887694CBCD4C900F6A96E4A。复跑 first-frame-14/bin/Release/net10.0/FirstFrame.dll <准确 DLL> <RimWorld目录> <纹理工作目录> <新输出JSON>，不上传素材。晚素材人造慢场景的完整帧前，多个旧部分帧首先消耗 FIFO；提出候选只替换未开始的同源画面，保留可靠 FIFO。

## LATEST-FRAME-15｜仅替换尚未获得发送保留的同键队尾画面
- 独占 _Work/latest-frame-15/build/RimStream.dll SHA 8BC5C5E2BF649499AC246C1E0D16BE8CE406816962DE1C3FC5B2C8D8B36B75BE，输入严格为旧 385784D6（不是 T4-07、也不与生命周期+资产支合并）。Release 0/0。候选只改 HostCapture 和 StreamPeer：Host 每个实际 Map 对象生成不可碰撞的本地身份 token；同 StreamPeer 本身，来源类、地图对象、目标 epoch/revision、确切相机矩阵和裁剪 mask 相同才带键。未知地图/来源仍按旧 FIFO；目标 PartialTerrain / Unavailable 不合并；不同来源、地图、视图或可靠资产未被跨过。队尾槽在发送循环保留字节即禁止替换（含人工等待阶段），不打断 socket；可靠资产仍以原相对次序发。私有队列元素新为 SendSlot，旧直接反射 BlockingCollection<byte[]> 的探针需使用线迹或适配，不拿旧夹具假失败；NetStats 仍不是物理写完真值。
- 真实回环顺序夹具 4 项：已保留的 100 原样发，101/102→103，另一线 501 不受影响；可靠屏障物理顺序 200→201→Mesh→Material→203；更换地图/相机矩阵/未标来源时 300、301、302、303、304 全保留，没有向前找替换。生产真实目标发送显示 rev1、rev2各自保留；有雾 Kind=Unavailable 前的 PartialTerrain 不被替换，仅同版同不可用尾 404→405。ordering.json SHA F908EE4EC500A549D08C52A91E68A6ED093D399A22264CC295C74A771C99D6C4。没有真实 GPU/图形 UI、输入或公网验收。
- 同一基准 12 轮每版、4组各3：晚大材质+人为等待20ms，首个部分中位 137.85→138.99ms 基本不变；完整 CPU 中位 416.86→326.77ms，约少 90ms。全部依赖从 t0 已知的人工等待组完整中位 232.28→230.07ms，近似不变，但首个完整样本从第 3 帧到第 6 帧，已完整画面较新。无人工等待时两版端到端范围有重叠；不可宣称正常链路明显加速。普通稳定 18×3 帧两版各 54/54，无候选替换；全组仍每连接 2/2/2 可靠资产各一次，暖帧 0 额外定义、CPU byte hash 精确；不能宣称无丢帧。
- A/B control.json SHA 15EA94B3DF53E1062F16856427B80AB9B3A8DBD70CEAF370698B2D0B8DAB4B0C、candidate.json SHA D1213B9D431182267234DDF28FC365406813E7CC0513276B8397186C4CF835D9；narrow.patch SHA 9F7FC1D3545D9A1766FDA6EC792FA469483586AF92A6D862F57AC7A0DD171688。下一步独立候选可测真正捕获的多 peer 更大场景，不承诺并上生产。未改正式 Net/Host，不附加 WAN 或新的协议。
 
## 生命周期+资产在纯 T4-07 的 A/B 冻件
- 从总板 18 件 2F6B69F7C59591FC0AD37AAA89AAABF81D81340AEB7875C359994738E4D9654A 重锚，18 件仍一致，仅 Net::StreamHostServer 的 E33D1387→BCC16240 三锚，HostCapture 诊断和缓存 E6EFB377→E316E81D 五锚。StreamPeer 背压、ClientReplay T4-07 1EFC…、协议线格式、两个真实发送方法逐字节保留。候选 _Work/lifecycle-asset-t407/build/RimStream.dll SHA 5CFE084F1796646C376ABBCCF1D27E083ECB0C6F4E52C9EAC328F286C06F3AA5。只带最初已测显式 HostServer 绑定重载供夹具，不带实际游戏 Start、latest-frame-15、M1/T5。patch SHA 8FA4164A6C7E0CF665F66391748A6C4A3646E6DF56D6D1B46DF11CD3EC951635，manifest SHA FD9947F35AE236B9EBEB11CF31760C995BE4AC19318F744C4C575B05D3CA62CC。
- 新 SHA 再跑两实际资产发送分支同号同端口、60 余通知有界及两次 gap、三轮无溢出同端口 Stop/Start、订阅异常隔离和连接收口。各 JSON 在该 lane，已交 T5 真旧 peer/新 gap 与独立 QA 两票同冻。不把 434163FC、DD9FD 或 72BB 的票迁移。仅受控 Windows 回环，未修改正式文件、未启动实机和部署。



### LATEST-FRAME-15 纯 T4-07 同候选重锚
- 按纯 18 件 2F6B69F7C59591FC0AD37AAA89AAABF81D81340AEB7875C359994738E4D9654A 重锚，只有 Net E33D1387→1B8438BB / Host E6EFB377→1A4AA9A4，T4-07 客机、T2 deferred/资产工作域保留，未引入 5CFE 生命周期或测试宿主 Start。冻件 _Work/latest-frame-15/rebase-t407/build/RimStream.dll SHA A08907FC0608F743009CF430CF0CA998CAF9AF84361A277DB31120BDA8AD469B。
- 新 DLL 重跑四顺序案例与 12×2 场景：迟来大贴图 + 人为出站每项等待 20ms，首个部分中位 137.961→138.451 ms，完整 CPU 416.974→323.840 ms；从 t0 有大贴图的同人工等待，完整 231.452→230.880ms、帧序从 3→6；正常连接两版均 54/54、候选稳态零合并。可靠素材每线各一次、暖态无重发；未上 GPU 或测真实网络。结果 ordering.json SHA 6849904B37D06EC9D0A9268356A570FA3C1435DCCD29B55A75AC3F97F8730E4A；A/B control SHA 24E3888E384EA2E740CD5DE72FBC63231235885692FB38B3F71310EA63D772B7 / candidate SHA 1EC3251C974934C87B18F85C9F78D158743A8D91847534149AFAB2D117109023。不迁旧 8BC5 证据。
- 计划上先谈生命周期的两文件独占写窗与新冻件再验证；退窗后才重新锚本候选，保留彼时 HostServer/资产诊断，重新验图身份、可靠线序和稳态。未授权集成此项，正式 Net/Host 不变。

### 纯 T4-07 5CFE 同运输缓存正负与输入衔接
- 精确 5CFE084F… 的正候选，与同有界传输的独占负对照 F81B1C79196A8ED2913AC3FA3D30CE218DFB79C4F938BC239858DCA211544527。同一夹具在原 E6EF 裸整数方法只提取 AssetsFor/HookPeerDiagnostics 供注入显式 Loopback，保留旧赋值/清除行为，不是纯 2F6B 生产编译。正/负实际跨同端口同 ID=1；新资产注册后才放晚退役。旧线晚加入重置实际累计发2份Mesh+2份Material；晚退役还清空新线同号缓存，实际累计同为2+2。正均只发1+1，传输和两个发送分支仍可用。不是发生概率或长期资源承诺。
- _Work/lifecycle-asset-t407/control-probe/{negative,positive}.json 指纹 5E323EEDEF27702F3131B18F0AD2832BCB4B9602B5493790B07900FD51673423／3449CC5A21EB551C46C05508BA3FE3DD22B9C0FF99EE6BD3334D330AB79BCDB2。复跑 AssetComparison.dll 对 control-fixture/build/RimStream.dll 末尾加 legacy-cache-control，正件不加。T5 在同冻件的真实宿主对账、退役和双在线回环由输入路 _Work/native-input/host-lifecycle-5cfe-recheck 保管；非实际游戏操作。无正式写或部署。


## 正式生命周期与最新帧退窗收据
- 生命周期正式两件 BCC16240 / E316E81D，_Work/lifecycle-asset-t407/applied.json SHA C1BA1C38262982C3A0BD98E3B5E869F034EE32371E3269A11BB14260DE571124，总板双编 362F6DA8，独立票另记。
- 其后唯一队尾合帧窗按独立 0D7B 零重叠核准：Net BCC16240→0FD35DDA70415732F0D94BF9C3D09D04C227ADDD0A3F27D1396D28CF12CCB2E5 四锚，Host E316E81D→A212A718034CD68D1D2BCA10850788EE807BED627892DCC9C2A2D561A6550DFB 五锚。逐字节核完整 18 前后，其中 16 件未动、HostServer/客户端传输/Host CWT/诊断、CAPTURE-09 与协议保留；只写两正式源然后退窗。_Work/latest-frame-15/live-362f-pair/applied.json SHA 7B31E11F6D25BB3AF1D6960E8F971043534B5E2304D233236BC51404261C1544。待总板实际写后独立编/QA；未部署、运行 DLL 保持 5F3180DF，不含新预算、T5/M1、游戏 QA Start。

## RELIABLE-RESOURCE-16｜已经接纳的旧可靠定义会阻塞新区域（可逆实验不合入）
纯 2F6B 和纯队尾 A089 同一 24 条本机 TCP 场景，实际 HostCapture.SendTerrainToPeer、原生 Verse 两 section / map、正式 CPU ClientAssetStore。用本机 Core/Biotech/Anomaly 合法原版/已安装预览图作为像素夹具，source/像素 SHA 在 texture-inputs.json；无实际 GPU、游戏、远程网络、操作权限。测同地图视口修订及实际换图，已保留首项不会被打断。人工逐出站项等待 20ms，不是实网 RTT。
- 两版都证实三份已接纳旧纹理及依赖在首个目的区域 CPU 完整帧之前真发 7,526,882 B，人工排队时 153–155ms（无旧）到 397–407ms（三旧），同场 A089 合帧无显著改善。主数据纯2F6B hash 8A74094A8FC2D566DA6B8C639319CD0B9441D7A1373735412FE36730185B3195 / A089 hash ACD90A84C587530C03A53794B31C4DDEFBF0DF861371BFA5DD112E980A114BC4。首轮正常本机含 JIT，另热机控做后续。
- 实验 4ED2087403454B2945CF53B43EF067E93DDBF6A3FA0C3F9B88A5E2FCE0EBDB11 基于 A089，不含后来的生命周期正式。仅预选当前合法目标的纹理 ID/修订元数据，先让仍需要且等待最久者获得每连接单个 ≥1MiB 未压缩纹理定义槽，充抵从入队到实际 WriteAsync 成功；到期再按现有资源幂等逻辑重试。不会取消、移走、重排已经接纳的任何可靠/当前发送项；已无关的仅丢未入队元数据。
- 换目标实验：人工排队三旧纹理，旧定义线上 7,526,882→3,556,792B，完整 CPU 同图 401.932→268.840ms、换图 396.178→273.808ms；单页已经开始时几乎没改善，保留原线序。稳定三页全需的条件，虽然更早先显示1/3并明示2缺件，完全状态反而 357.041→382.435ms；另把新需求移到首位，仍最老先到且最终3份各一次，但全齐338.986→384.116ms。非任意无限 churn 保障，不能把片区完整叫整地图/可操作。
- compare/control.json SHA 3F04DCB15D700213458261A8CD11ADE7C43E6D043BACB35658B365088496A88F；compare/budget.json SHA 70E44ACED0183F8AA951590CB2CB352A683FB4037F222DB64D17D0F3A69C95B6；复跑 compare/bin/Release/net10.0/BudgetCompare.dll <A089或上述4ED> <RimWorld目录> <_Work/reliable-resource-budget-16目录> <新JSON>。常开有稳定冷启动代价，root 明确保留实验，不合入。条件窗口评估单独开展。



## CONDITIONAL-BUDGET-17｜只评估临时开启与静止回落（不进正式）
- _Work/conditional-budget-17/build/RimStream.dll SHA 0EFC30BB1318518EC8B7C1A08F4FF0BE28CA18E64AD397CC86DADB5979571F6A，来自 4ED 常开实验，不带 lifecycle/live 集成。实际合法目标改变到另一个 Map 对象，或同 epoch 的两次已接受视口修订相隔不超过 250ms，才打开临时重纹理预算；连续变化延长至最后变化后 300ms，重复/旧修订不延长。新玩家稳定冷启动仍走旧策略；同图新 offer epoch 不算连续。回到通用视图清掉实验元数据。所有时间是本地实验参数，非实网 SLA。
- 11 个确定性计时边界 + 3 种策略各 4 条真实 TCP 短回环。三大图、目的图小素材已缓存、人工每出站项20ms：连续移动，关闭309.709ms→条件181.203ms，命中的换图连跳302.333→179.373ms，两者已接纳旧图 3→1，实际 7,526,381→3,556,443B，留下接纳的一份完整 FIFO 传完。一直开对应约179ms。条件门关闭的第一次孤立换视图，仍是3份旧图/7.53MB，310.527→300.674ms，不把时序波动判成解决；已经接纳无法撤回。首次冷启动或慢速变化未触发、间隔超过新阈值、350ms左右静止后再单次跳都可能不保住池化收益，旧队列可重新积累。
- 安静340ms后同一修订新增真实目标依赖，条件与关闭同样在首捕获接纳3份，常开只接纳1份；此次全部CPU缺件归零 off340.185 / conditional355.375 / always384.470ms。只证已回常态准入，不宣称运行时间开销消失。全部仍是实际 SendTerrainToPeer 的目标区域 CPU 状态，非GPU世界、外网/操作或实机结果。
- off.json SHA 92E62F18CB024C888253B50322A4C23F2B0B3783E51B429E1842F11C2D8A5041；always.json SHA CE9DC35EC3308E5FC37F74E6DBAC4608A999D69C99564BA6B7C4D3C87458F4C7；conditional.json SHA E4F0C410A44535ADF520A62F3BF58D0248CA00837309528BAC1FE4345853A626。夹具 probe/bin/Release/net10.0/WindowProbe.dll <任一固定实验DLL> <RimWorld目录> <_Work/reliable-resource-budget-16已准备合法素材目录> <新JSON>。不走正式源码/部署，不与已落地最新帧或新生命周期冻件混票。


## HA-PASSIVE-PLAN-18 + TRANSPORT-OBSERVE-19（本地实验，非首次 H+A）
- `_Work/ha-passive-plan-18/{README.md,observe.py,verified-fixtures.json,selftest-with-reconnect.json}`：四个冻结的本机实测 JSON 只据其真正已记录的字段验证，缺监听 accept/可靠已接受/各阶段证据即 NOT_OBSERVABLE；不把独立时钟减、TCP 启动、部分地形或 CPU 画面冒充实机可玩。未来标准另列，不是已接 H+A。
- 私有诊断 `_Work/transport-observe-19` 基准确切 0D7B；默认无观察类/字段/调用，TryQueue 与 SendLoop 状态机 IL 实测同原。冻件 off SHA B482555D064F6B6A04C25E2C7D5CD8EE572C87E46E09DB7C5E989D6FB5985522；opt-in SHA 2314AD6CAD1B7B552D99A8109644D8777C8B38C78BABF426DE06B9DFF1160343。4 组真实 Windows IPv4 回环中前 3 组无记录；仅显式注册 13 rows，资产入队和本地写各 204B、0 dropped；四组实收 Mesh/Texture/Material/最新帧 21 值、线包 SHA、顺序与 1 次同尾替换一致。comparison.json SHA D89832DD7A09575F5A4C779050526C029A29F9B9F19FE443A3EAE20AA6269C70；README 有复跑。只短夹具，不覆盖 GPU/首个 H+A/业务。Root 明确保持独立，不合入首个只读包。
- `_Work/ha-passive-plan-18/host-tx-client-selection.md` 是交 T5/QA 的独立只读差距核查：1CD0 只有客户端选中源事实，不含宿主发送完成来源戳、可联双方真实 link 的内层摘要、可靠的跨进程时钟或真窗口闭环。T5 继续自己唯一路径，不重写。父路本次不加入输送观察代码、导出或任何接线；若无法证，不持久化，不用队列、局部/旧图或进程号猜。当前 H+A 未运行，正式 Source/部署皆无改动。

## TRANSPORT-LIVENESS-20（私有传输核验）
- 精确 0D7B 的 Ping/Pong 只有包号和普通收包；业务端不自动回复。没有应用无绘制/无镜头包判离、TCP read timeout 或启用保活；实际 TCP FIN/读写失败/显式停止才走已有退役。正在安静的活跃连接不主动拨号。上述不是真实丢链诊断。
- `_Work/transport-liveness-20` 固定 18 输入，仅 StreamPeer 构造器中加每套接字 Windows 条件的默认 TCP keepalive 调用，加一个只调启用和超时选项的小文件。冻结 DLL 1596F6C8E955BFE139115838D0E6005C0E8DE298B45FF20FE5542C25634C93CF。实际接受/主动连接从 0D7B SO_KEEPALIVE=0 到 90s idle / 15s 间隔 / 3 次；显式 caller 1/1/3 保留；不支持时启用失败则不加应用替代。没变数据包、发送、可靠次序、线程节奏、游戏停顿逻辑、重拨、系统选项和产物。
- 原版与候选均正常静默约 0.73s、无自动 Ping/Pong、双向恢复，模拟写延 120ms 不掉线。真实 FIN 分别约 125/92ms 观察到从代1到代2，旧队列未混入；耗时非优劣。另有 accelerated 1/1/3 自配实 socket 4.2s 安静后仍通，真关闭回调每条仅一次。基准报告 SHA CD399061AD1DD1EADF30E74A35173BCA28B2D5AC968C371747EDEA24798E1083，候选 SHA 10137DE240EE47C7EC008CF1D91395082409F8F6D11199976FA07E7D00F3EB9F。未捕获 OS 探测/真实中断，不能承诺重连 SLA、断链修复或解决应用挂死；未并入首次 H+A，不动正式源或安装。

### LIVENESS-20：普通应用中继等到同链下一目标
0D7B / 1596F6C8 实际视口向同机私有 127.0.0.1 中继：房主分别 4227/4240ms 无绘制，旧目标仍有时只供只读；新目标发出后 2082/2107ms 明确等待且旧快照清空，同一 gen 1；另扣住房主→客机首 91B 643/648ms，放行后同样 31ms 出 rev2 真新 mesh/material CPU 地形，只读。DLC/真实地图、GPU、正常 H+A 均无。 `_Work/transport-liveness-20/viewport-relay/{baseline,candidate}.json` SHA A61D1C3D6B71BFA7FC089D85A24D9418ABBD6451259A0AC386182050ED75FB9B / A592D459836C2227E271044FBE9AF593B4D2DAA849FF30E487CC99553497F248。中继两侧 TCP 均可由内核 ACK，不能验证 OS 真实黑洞。
后继半开/实际断网非本轮：先独立同步授权、双方拥有的隔离测试链与恢复审查、同版基准/候选及健康对照，不碰当前远控网卡或共享网络；验独立断路证据、非 FIN/RST、真 peer 退役、恢复后真新代与正确新目标，区分已测 FIN、业务静默和未测丢链，不能由中继推断。详细前置见 `_Work/transport-liveness-20/README.md`；本轮从未执行断网、网络配置更改或生产接线，保活只冻结实验。

## LIVE-MIXED-THREE-21（正式 0D7B 冻结对照，三回放角色）
- 独占 `_Work/live-mixed-three-21`。两个作者新进程实加载同一 0D7B，未引用 08f 或 1596；各 3 轮、24 实际来源，6 轮/48 来源检查，不是 48 个单独联机局。每轮三真本地回环 peer：A/B 明示 tag2 区域；C 普通 kind2 镜像未获区域 capability。实际捕获发送、接收选择、同 peer 资产缓存和线包逐件检查，不调用默认通配 Host.Start/不启游戏、不外发。
- A 真 FIN 后只退役一次，旧 CPU 快照/缓存不可见；宿主还未接受 A2 时，B 原物理连接收第2区真实新 mesh/texture/material，C 原物理连接确有新镜像（始终不冒充 tag2），B/C 均 gen1。A 重进使用真新 peer4、epoch2004/gen2、独立 ledger；冷复送 A0 原资产各一次，同时 B 在原连接正常收第3区；C 不被 B 的数据污染。每段实际内层 payload SHA、CPU texture RGBA SHA、依赖先于引用次序留档。
- `baseline-0d7b.r2.json` SHA 4C412B65620F2DE8C7C15B86F1D7D665685E17121645B5458864E4F58717EEE8；`baseline-0d7b-repeat.json` SHA 32AA18B6E623EFF1F85999A668F9078455308DDF223268CAD655C96778BEFB9B。原始合成场、真实 CPU/有线夹具（不是视觉、GPU、实机或跨 DLL 互通）；复查说明 README，`check_reports.py` 不开网络可复核。本轮不动生产、首次 H+A 或部署。

## ASSET-LIMITS-22（正式 0D7B 冻件，只读诊断）
- 独占 `_Work/asset-limits-22`，四组实际本机受控同代回放（2 组一直不可得、2 组稍后正常补）。两个区源都未就绪时 0 draws + Unavailable；HasFrame=true 只说明可保有导航用的状态，仍 read-only。一个区未就绪，持续 2728–2811ms 及每组5次新帧：1 draw/源 Pending=1/队列 Deferred=0，无误转全可用和断链；B 真 peer 在别区继续收到不同真 RGBA 和新图，没混 A 素材。
- 迟到组让新一批可靠 mesh/texture/material 先实际抵达，普通中继只暂扣对应帧 215/219ms，见缺件的 CPU RGBA 入缓存但旧快照仍 1 draw/1 pending；随后正确新帧使已选的地形到 2 draw/0 pending，仍 partial terrain/read-only，B 同时可继续；无原生 GPU/命令测试。
- 现有 HUD 在 1 draw+1 pending 和 2 draw+0 pending 均显示「2 sections; 0 deferred」，只给检查范围和队列欠交，未报告采集源 pending/hidden/unsupported。只读核查无源等待计时器，必须等新合格帧或切目标/连接；本机有界观察不声称无限、不把 HasFrame 或 0 deferred 当完整画面。只输出诊断 README/diagnose.py，不改调度、正式 Source、首次 H+A、安装，不复跑 QA-18。
- 原始 actual.json SHA D8914800CD332F1182839693BF164543489EA1E1F74C154C08B76BF84EF1EC6D；探针 DLL 9E248BF22ACE302B73EB719920DA2D7F25C043ADF9BB834D592A542F87EC3185。复跑及诊断见该目录 README 和 readout。

## ASSET-STATUS-23（只读文案候选，私有，不开正式）
- `_Work/asset-status-23` 从确切 0D7B 私有复制；只改 ClientReplayPipeline 的 terrain StatusText/附计数 getter、Overlay 原诊断块加一行，新文件 TerrainStatus。不改 HasFrame/渲染、协议、补件、发送、相机、授权、联机超时或任何调度。缺全部显示「No terrain; nav only (read-only)」；另行分「Source pending n | Wire deferred m」；有合格新图且报告范围内无缺口，仅称「Selected terrain ready (read-only)」。数据不明保守不给 ready。
- 真值表 `state-table.json` 9AFD19CB3DF260AD686C042172CF9B4E1F28A42D7D9B6A471C536510EE7268B3，`verified-table.json` FFA4A12F07A471E38F51A3BE7FCA7CBA73CF23E420586C87D44351982E60C2BE，实际候选 14/14。22 同一实验私有真实回放四场，`actual-diagnostic-loopback.json` 50D30CDCB9253197F8D010431AB9C1F1F67508D1FFE6AAA68A544D5139CC875C；对照 26 阶段所有非文案字段（含真实内层负载 SHA）一致，`comparison.json` 8528A9785EB0248610FE1248397F1039B2885D0D73F46454F398E2CFDEE4F10F。私有 DLL 63635952FD3FE4879967B903AEBEF73F38F7FA5D453027B6C7EC8F318C36F354；不声明实机文案布局或视觉验收。
- 与 T4 会签：08i getter F237F431… 的等待/小人/小人不可用绝不能被地形新诊断吞，若将来开合并窗必须保真实 RequestsPawn/实验 kind3 优先，特别不能凭 Unavailable 枚举直接代替其路由。只留后继窄接线说明，未混 08i，首次 H+A 和所有正式 Source 未动、未部署。
