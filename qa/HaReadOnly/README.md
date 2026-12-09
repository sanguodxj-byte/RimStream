# H+A 双进程只读证据 QA
这不是运行器，不设置网络、Binder 或 Harmony，不启动游戏，不生成操作。只分析本地文件；不产生 M1 命令。不得把静态审计、作者夹具、同进程合成轨迹、主机画面、CPU 可回放或一张单独截图当成新客户端游戏画面。既不替 T4 补源，也不替 T5 签输入。

## 三个入口
- 旧样本：python -B -X utf8 qa/HaReadOnly/judge.py --sample _Work/native-input/ha-readonly-trace/fixture/actual-readonly.json。历史文件 SHA EE2E780A98F4C6E078684AB6945DAB9094AED541445FD7F220C3FBD5AA71F4E1。只验行结构及显式缺失：12行，2相机，5个历史 CPU 源，0个真实队列呈现或真实游戏主线程。--sample 从不签 live。
- 自测：python -B -X utf8 qa/HaReadOnly/test_judge.py。40条内存生成的判读器单测，不伪造存档、不冒充真实游戏轨迹；同目录 judge-tests.json 已保存。预期阳性只用于证明去掉一环能否否决，不能转签游戏。
- 未来的真双进程：python -B -X utf8 qa/HaReadOnly/judge.py --manifest <本次独立证据目录/manifest.json> --candidate <总板已冻结并独立提供的64位SHA>。此入口当前没有运行过真游戏资料。收到新冻件只会核对可在离线观察的字段，缺失就保留 NOT_RUN。

## 证据抽取契约，不是新增联机包格式
manifest: schema=rimstream.qa.ha/1、source=native-process-trace、run、candidate、roles.H/A。每个 role 有独立 pid、candidate、engine、defaultOff、enabledForThisRun、diagnosticOnly、drops、trace（同运行目录内相对 JSONL 路径）、sha256（原始 JSONL 文件独立摘要）。要求两 PID 不同、同已批准的官方候选、精确 Waylith 版本、明确诊断默认关且只在本次许可的 QA 会话开、无丢项。每行 run/role/pid、各自连续的 seq 和 edge；首 Start、末 Flush。绝不用不同进程的渲染帧号或墙钟碰巧相近来对齐。

宿主必须有真实 HostNativePlayUpdate(nativePhase=Playing,actualMap=true,map) 和该图实际出站的 HostSentFrame(wireComplete=true)。前后两端关联字段一样且是真实采集：connection（本次会话关联，非复用数字 peerId）、epoch、map、revision、hostFrame、packetSha（同一条具体消息的规范原始 payload 字节，不是把字段拼接后 Hash，也不是压缩前后两个不同层）。不改变线上消息；现有代码若两端拿不到同一事实，必须报缺，不补造。各字段建议只记录数字、摘要、运行内临时标签；无需窗体标题、文件内存、用户名、原始输入键位或存档内容。

客机在同一有效 NativePlayWindow 期间：ClientReceivedFrame(wireComplete,sourceVerifier=payload-sha256) → ActualReplayBuilt(实际同源地图 feature、窗口、surfaceGeneration、localRender、sourceStatus) → ActualQueuePresentReturn（同地图负载挂到同一次 RenderFrame、同窗口原生 PresentKHR 正常回返、queueAccepted=true、skipped=false、focused=true），各自序号严格递增。需要本地观测仪提供可审计的同对象映射，不能仅仅贴布尔标志。Entry、失焦、切窗/换表面、断开或切源使旧关联无效，不接受已经见过的旧包重新冒充新帧。未知、Unavailable、只跑了 convenience postfix、lose/rebuild 后晚到、只有最终截图、缺包/窗口/真正 native return 任何一步，都不是完整证据。

## 输出边界 / 最终验证
- STANDALONE_ONLY：非双实机结构；REJECTED：元数据/完整性不合；NO_CORRELATED_SUBMISSION：缺任何一环或有作废；QUEUE_SUBMISSION_CORRELATED：只表示同一数据链在记录内可关联到原生队列受理，绝不自动表示像素正确、显示器已显示、可以输入、完整 gameplay 或通过用户视觉验收。Partial 和 Legacy 即便排进显示队列，仍只读；Unavailable 根本不作为有效地图帧。所有模式固定 readyForCommands=false / m1Gameplay=NOT_RUN。
- 运行前还要总板核对未经改动的专用 H/A 路径、版本、进程启动记录、不可变原始日志及采样钩子的版本。脚本不能凭本地自报 JSON 证明采集真伪。真正视觉验收要有客机原窗口和房主管理的同一时段对应画面；进入界面、切换表面、回连过程中必须保留否决画面，不能只给端点。只有宿主+A两进程时，不能推导出 B 还在线。
