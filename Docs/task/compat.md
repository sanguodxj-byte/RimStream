# RS-COMPAT：同图玩家的玩法与模组兼容验收板

负责人：兼容对照路 | 2026-12-09 | 主板：[Docs/task.md](../task.md) | 状态：**公开作者资料与本地源码已核对；未运行竞品或两个真实游戏进程。**
本板不指定新传输栈，不修改规则、存档、配置或 Mod。实际对标对象是「两个玩家同时操作同一殖民地」，不是「两个客户端都收到了一张帧」。

## 对手究竟支持什么

| 对照对象 | 可从作者资料确认的范围 | 不可据此声称 |
|---|---|---|
| [rwmt 原项目](https://steamcommunity.com/sharedfiles/filedetails/?id=2606448745) | 共同殖民地、Steam/LAN/直连，可选按殖民地时间、多派系 beta、Steam 配置/模组同步和兼容 API。作者承认并非全部模组、任务可用。其官方 [master 版本声明](https://raw.githubusercontent.com/rwmt/Multiplayer/master/About/About.xml) 本次读取仅列 1.6。 | 不是本机 1.7 成功基线；不能把下述移植成就记到原团队身上。 |
| [SecDefPachiko 1.7 移植版发布记录](https://github.com/SecDefPachiko/rimworld-multiplayer-fixes/releases/tag/v0.11.5-rw1.7.9) | 有独立发布的 1.7 beta 移植；该版本要求两端相同构建，并列出运行约束。 | 未与本机 1.7.5028 对跑，不证明当前稳定版、长局或任意组合兼容；不拿特定旧移植的限制代表所有 1.7 实现。 |
| [RADMIKO 1.7（作者页）](https://steamcommunity.com/workshop/filedetails/?id=3806845986) | 支持多殖民地／派系、访问、商贸、兼容目录。作者报告在版本 1.7.5000 rev1275 做过两台 Windows、全 DLC、600 checksum ticks 和重连；其可选兼容包声称 30 模组合测。 | 作者自己区分声明、实测范围和长战役；64 人配置不等于 64 人远征通过。我们未独立重复，不能称 RimStream 已超越。 |
| [同名独立 Rimworld Multiplayer，ID 3825809806](https://steamcommunity.com/sharedfiles/filedetails/?id=3825809806) | 作者明确说明 1.7、主机权威、同殖民地和多个殖民地；同时注明模组目前未充分测试、每个人装相同模组。 | 主机权威本身不是新增玩法，也不是实测无断链。 |
| [RimWorld Together，ID 3005289691](https://steamcommunity.com/sharedfiles/filedetails/?id=3005289691) | 作者发布页标注 1.7，以同星球独立殖民地和各自时间为核心，列有拜访、商贸、派系等。 | 跨聚落互动不等于两个玩家并行管理同一殖民地；作者描述的兼容目标不是逐模组逐玩法的通过记录。 |

[1.7 官方发行说明](https://store.steampowered.com/news/app/294100/view/672887440046817633)是引擎版本依据，不是上述模组通过证明。以上链接为原项目作者／开发商发布页，不是玩家传闻。本轮不连、不测任何第三方的服务器。

## 本机证据，不能跨层推断

- 本机游戏版本文件为 **1.7.5028 rev893**；游戏 Data 下有 Core、Royalty、Ideology、Biotech、Anomaly、Odyssey 六个目录。目录存在不代表玩家测试配置均已启用、拥有或已跑通。
- RimStream [About](../../About/About.xml) 限 1.7、依赖 Harmony。[主机取包](../../Source/Render/HostCapturePipeline.cs) 的本轮起始版本在第 67 行丢弃上行；[客机回放](../../Source/Render/ClientReplayPipeline.cs) 第 88–97 行分发 Mesh、Texture、Material 和 Frame。基线只能证明有渲染回放链；若攻击指令、窗口、交易等只有收到图而没有改变主机世界，应计为缺口。此处是起始快照，不覆盖其他路后续接线。
- [客户端资产处理](../../Source/Sync/ClientAssetStore.cs) 能回退白纹理；物件有轮廓、draw 数量正常都不能代替真实材质显示。不同语言、同名不同内容、客户端缺包都必须用明确场景区分，不做隐式安装。本板不是要求给客机加载主机全套模拟 DLL；缺资源与缺少能执行的 UI 路径应是不同诊断。

## 双游戏操作清单（尚未执行）

先在获准的两个 1.7 实例中固定构建、主客机角色、测试存档、同一 tick 的对照点、语言/缩放、DLC、Mod 顺序与版本及权限。每行都记录「参考结果 / RimStream 结果 / 实际差异」；对手该构建不能运行则记「不适用/未知」，不得计赢。表里是每个场景的最低可观察标准，不是已实现功能。

| ID、优先 | 玩法；客机须用自己的正常界面 | 实际看什么；哪些情况不通过 |
|---|---|---|
| C01 P0 | 同图选择与移动：主客机各选一名小人去不同格，另做同一小人收到两条命令的变体 | 独立镜头、选择、菜单；主机世界中两人走到各自目标。冲突按权威顺序结算。只看到路径点、不走或改变另一人的选择均不算。 |
| C02 P0 | 主机选人，客机正常放、再取消指定材料普通墙；在确认回执前临时断客机网络、重连 | 主机仅有一个正确格／材料的蓝图；取消只移除该实体。两侧均看见真实结果，未回执时重试不生成第二份。仅统计网络已连接不算。 |
| C03 P1 | 管理／战斗：同时开工作表和生产台，改一项优先级、设一条配方；征召与撤销；暂停后下原版允许的指令 | 各人窗口不抢焦点；小人按新优先级干活、生产正确数量。域内效果一致、时间只由权威推进一次。 |
| C04 P1 | 任务、交易、商队、多地图：接任务，客机独立开交易页后同时确认；组队离图，另一端留在原地图，再返回 | 扣物资、钱、奖励不重复；在途队员与物资身份跨图／重连保留；主机未因为客机改图失去目标或选择。 |
| C05 P1 | 主机继续游玩，客机断开、赶追；另测房主完整保存退出、重新开房 | 主客机看到已确认结果；不给旧世界、旧窗口或旧权限发送新操作。写明物理掉线时长、恢复耗时与成功/失败次数；进程崩溃回已存进度和普通短断不能混称。 |
| C06 P1 | 两名玩家完整玩过发展、研究、袭击与恢复；到一个可记录的原版终局。测中文/英文、不同缩放。 | 记录完整存档链和未能由客机独立操作的步骤。引导、战斗窗口或最后确认必须由房主代按，均列入缺口。 |
| C07 P2 | 跨派系、异步时间、LAN／Steam／直连、专服分别立案 | 不混同异步殖民地与同图多人共管；只处理了局域网双端不写公网穿透、独立派系或无人值守已支持。 |

### 本地兼容组合（阶段抽样，不代表覆盖率）

先跑最低 **Core + Harmony + RimStream**，再分别加入单个 DLC、全五 DLC，最后叠加代表模组。每组从相同的测试夹具或相同流程起步，不在玩家正常存档启停 DLC。代码、资源、世界效果、原版 UI、自定义 UI 都需可区分：

| 组合 | 代表操作 / 判据 |
|---|---|
| Royalty／Ideology／Biotech／Anomaly／Odyssey 各自 + 基线 | 分别触发一次适用的超能、仪式、机械族指令、实体收容操作、重力飞船移动。每一项都是独立场景；源主机世界和两个端点要一致，不用显示按钮代替玩法。再在全 DLC 组合回归这些场景与 C01–C05。 |
| 渲染＋自定义技能：D:/rimmod/[GCF]Rajang，sanguo.giantcreatureframework.rajang，依赖 sanguo.giantcreatureframework | 一人操作巨兽可用指令、另一人保持不同选择，观察同一动作和一次权威结算；缺材质白块、控制只在主机有效或无确认均分别记失败。 |
| UI＋自定义种族：白鸽与重装雪豹-林栖羽，sanguo.whitedove.linqiyu，声明 Harmony、erdelf.HumanoidAlienRaces | 使用该组合中**实装并对所测角色可用**的一项角色控制，两人独立打开／关闭对应 UI；检查资源显示与权威结果。若缺前置或未找到真实入口，记阻塞，不能拿近似测试代替。 |
| 地图＋存档：GiantCreatureEcology，rimmod.gcf.ecology，声明 Harmony、sanguo.giantcreatureframework，叠加同一已确认物种 | 一人看世界巨兽迁徙，另一人留殖民地；读回测试存档，核对同一只巨兽位置与所属，不重复生成。资产、操作、存读档分别留证。 |
| 资产差异（受控测试包） | 同一静态资源在两个目录；同逻辑键不同内容；客机缺静态资源；画面端改变语言与 UI 缩放。核对实际画面与诊断。合法回退要显式显示范围，不能白图冒充成功；不得自动执行陌生插件或覆盖玩家配置。 |

上述模组 ID 和依赖来自开发目录各自 About/About.xml；**未读取玩家活动模组单、未安装这些组合、未认证任何模组**。不得将单模组一次演示当整包通过。

### 接入边界和交接

1. **模拟状态**归主机；意图携带会话、世界/地图、指令序号、稳定目标和必要预条件；只执行显式玩法入口，一次世代内重复回执不应重复结算。普通断开能否跨会话恢复尚待协商及实现；不要为了通过 C02 把所有重连都永久禁发。
2. **界面状态**归玩家；模组自己的静态选择／模态窗口并非天然隔离。兼容声明必须区分「只可观看」「原生可操作」「需适配」「明确不可用」「尚未测」。写出哪一个控制或流程已测，不能用包 ID 白名单给整款模组盖章。
3. **资产呈现**只协商逻辑资源和协议能力；内容、UI 状态、指令能力分别核对。未支持的自定义窗口应安全停止该次操作并保留其他人的控制，不把鼠标偷转到主机当前窗口。投影一致性由双方视觉与权威结果共同记录。
4. **发给 M1/T2/T4/T5**：以 C01/C02 为最小玩点，优先正常输入→权威世界→双方可见；断网后旧窗口事件不得作用新目标。**发给 QA**：请逐样本标明参考构建、网络拓扑、游戏设置、已执行操作、可见现象、主机结果和未测项。任务板只记录结论和证据位置，不在板中存连接凭据或个人存档。
5. **何以“超过”**：用相同条件证明参考无法操作而 RimStream 可操作，或同一操作在已定义重复中更可靠；例如「同一含自定义技能组合，异语言双端，从客机完成施放、重连、读档，权威只结算一次」。在取得双游戏和对照记录前，此项是目标，不是结论。


## RS-COMPAT-PREFLIGHT｜本机可复跑（2026-12-09）

**状态：本机离线预检 17/17；不是双端实机。** 在 Windows HJH202312091555 上，用真实 1.7.5028 rev893、Core、五个 DLC、Harmony 3.0.4.0 以及 GCF 1.0.0／金狮子 0.1.0／巨兽生态 0.2.0 的 About 元数据跑通。RimStream 的 About 未填写模组版本；报告显示空值与提示，不虚构版本或把元数据相同当成网络协议相同。

- [入口](../../_Work/compat-preflight/preflight.py) / [回归入口](../../_Work/compat-preflight/test_preflight.py) / [运行原始报告](../../_Work/compat-preflight/report.json)。报告 SHA-256：08A1FF139FCE4AD4B66F2769F09962C2C50C08EB7E1550E18A45505A5A40A780。
- 在 RimStream 根目录运行（PowerShell，Python 3.11 标准库）：

~~~powershell
$fixture = @('--game', 'D:\Steam\steamapps\common\RimWorld',
             '--dev', 'D:\rimmod',
             '--harmony', 'D:\Steam\steamapps\workshop\content\294100\2009463077')
python -B _Work/compat-preflight/test_preflight.py @fixture
python -B _Work/compat-preflight/preflight.py @fixture --host giants --client base --required-asset rajang-body --client-body-cache same
~~~

输出为 JSON。报告按端列出有序包 ID、元数据声明版本、硬依赖与顺序条件、About 摘要，并保留两端差异。不读取玩家 ModsConfig、普通存档或外部服务；夹具顺序是显式候选，不是用户实际启用列表。

| 结果 | 如何处理 | 本轮实例 |
|---|---|---|
| READY_FOR_SMOKE（0） | 所列元数据与明确抽样资产未阻塞，可进入**另获授权**的专项烟测。 | Core 基线、独立五 DLC、全五 DLC 主机／基础客机；巨兽主机／基础客机、有同摘要代表贴图。 |
| BLOCKED（2） | 先修复必需依赖、硬顺序或已知不允许的构建差异。客机不需要代补主机的模拟模组。 | 主机缺 GCF 或选定的野生物种、Anomaly/Odyssey 硬顺序反转、重复包、主机未启用资产所属样本；另两例合成版本差异明确标为非实机。 |
| NEEDS_ASSET_RESOLUTION（3） | 不验收此画面。补核准且内容摘要正确的资源，或换不依赖该资产的场景；不默认拉模组/启用 DLL，不假定有权下发资源。 | 基础客机的代表贴图没有缓存，或相同逻辑键下实际字节不相同。 |
| INPUT_ERROR（1） | 修正 fixture 路径或元数据输入。 | 不把读取失败解释成「通过」。 |

**角色和证据边界：**巨兽组的房主 11 个包，基础客机 3 个包。一个代表 Body.png 同摘要情形取自同机同一个已选读源，模拟客机在未启用巨兽模组时具备资产；没有将它装进客机真实缓存，也没有实际传输、读回或显示。缺件对照不提供缓存；异内容对照将实际 Body_Sil.png 的摘要赋给同一逻辑键，不改原文件。DLC 文件存在不证明激活、授权、玩法或任何自动分发资格。不是所有着色器、动态材质、弹窗、脚本和跨地图的预检，更不能替代 C01–C07。

**交接 → QA / 会话 / 接入：**QA 用 report.json 为真实双进程测试记录候选组合和样本，不将 17 次预检当实机通过；接入共用状态区分「禁止开始」「等待资源」「允许继续烟测」，协议握手与实际资产可见性仍需分别复核。下一优先场景是 host=giants/client=base 的 C01/C02 与同一体贴图实显；首次接入时留存真实两端版本、按序实际清单和图像/游戏后果。


## RS-COMPAT-RENDER｜高复杂渲染夹具追加（2026-12-09）

**状态：新增 8/8 离线断言；原 17 项报告未改。** 使用同一实机安装构建 1.7.5028 rev893，开发源选择 GCF＋金狮子＋巨兽生态的 host preset 和基础 client preset。不是修改金狮子或制作新特效，也没有编译着色器、传输资产、启动游戏或视觉验收。

- [复跑入口](../../_Work/compat-preflight/render_preflight.py) / [追加报告](../../_Work/compat-preflight/render-report.json)，沿用上节 $fixture：python -B _Work/compat-preflight/render_preflight.py @fixture
- 新报告 SHA-256：98B6BD96E58E28B668B51181E5EBA9A5D874F3E75D29045DF508481FE4E3D1E4；复查原报告仍为 08A1FF139FCE4AD4B66F2769F09962C2C50C08EB7E1550E18A45505A5A40A780。

| 类型 | 具体输入与本轮所证 | 尚未知／必做的实际检查 |
|---|---|---|
| 普通静态 PNG | 金狮子 Body.png 使用实际文件摘要；缓存缺失、异内容和同内容分开，以公开入口验证。 | 资源成功解析、纹理在正确位置绘制、没有白图回退；仅该 PNG 匹配不证明其他材质。 |
| 自定义着色器 + 动态参数 | ShaderDefs_Rajang.xml 声明 Map/GCF_RajangThunderVfx，检查 GLSL 文件、声明及其实际摘要；异内容夹具使用不同的真实 ArmAura 片元文件而非改原件。RajangMoveVfxRenderer.cs 将 _VfxParams1/2 动态提交。脚本区分缺、错、同源码，最后一种仍为 NEEDS_RUNTIME_RENDER_EVIDENCE。 | 双端验证 ShaderRegistry 正确解析，不以 MoteGlow / 白贴图回退充当通过；同步正确变体、混合和随帧参数。光有同一个片元文件也不能证明有相同顶点阶段和渲染状态。 |
| 程序生成的像素/动态材质 | GCF 的 PawnRenderNode_GiantSkinnedMesh.cs 先 BuildSeveredLayerPixels，再由 CreateDynamicSpriteTexture 设像素，并 Apply(makeNoLongerReadable: true)。静态 atlas 格式、源文件摘要和源码中生成分支存在，都不等于拿到了运行时像素。 | 在获准独立夹具产生真实变化，验证主机是否能取得该版本内容，客机在产生前、变化后和重连时是否显示正确，不预断现有 EnsureCpuData/读回一定成功或失败。若选定金狮子场景不会触发该分支，只能改用另有确认能触发此分支的 GCF 样本，不能用手工贴一张图代替。 |

已验证的判断边界：普通贴图同摘要仅进对应静态 smoke；贴图正常而 shader 源码缺失/同键异文件时需先解决资源；普通贴图与 shader 源都一致仍标运行时缺证；主机缺 GCF 时以上都不能覆盖硬阻塞。两份报告是预检器判断测试，不是联机玩法、效果兼容或授权分发认证。

**交接 → QA/T2/T3：**后续为三类分开留证，分别记「资源摘要或主机生成代数 → 客机解析/应用 → 实际画面」。着色器的普通分支、变化中和重连后至少留三组同场景画面；程序资产关注一个版本发生变化而旧句柄或图层缓存不冒充新版。两组表示能单独通过，不允许「静态 PNG 成功」覆盖 Shader／程序资产缺证。


## RS-COMPAT-CAPABILITY｜只读能力清单与双端 GABS 取证（2026-12-09）

**状态：第三轮本机离线 16/16；未改生产代码、未启动 GABS/游戏、未部署。** [能力夹具](../../_Work/compat-preflight/capability_selection.py) / [原始报告](../../_Work/compat-preflight/capability-report.json)。原 17 与 8 项报告哈希不变。新增报告 SHA-256：6629632AA28EFDAAB8DC0803F6A351EF6BA7AD36426C4EB86FF93D12FEB2155B。

在项目根运行：python -B _Work/compat-preflight/capability_selection.py --dev D:\rimmod。只读下列样本和元数据，无额外依赖。回退判定是原型夹具中的可复跑规则，不是 RimStream 现已发生的画面回退。

| ID | 选择理由与离线证明 | 获单独授权后的两端 GABS 采样点 |
|---|---|---|
| RSR-01 普通贴图 | GiantRig_Rajang.xml 指向 Things/Pawn/Animal/Rajang/Body。以真实 Body.png 264872 字节向内存流复制，原始和副本 SHA-256 一致。模拟可复制的是静态字节，不是模组 DLL、授权或最终画面；未写入客机缓存。 | 同一新 QA 游戏与同一视口固定完整待机姿势。主机和客机分别取实际画面；观察躯干纹理/透明边，对照实际逻辑键与命中的摘要。分别取「首帧」「缺/异摘要时」与「批准并实际补齐后的首帧」，B 端不能以白块算成功。无实际补件路径时记能力缺失。 |
| RSR-02A 动态 shader/材质 | Race_Rajang.xml 可选 GCF_Ability_Rajang_LightningBeam；实际局内应依动作记录核实名字和材质命中。GCF_RajangThunderVfx 已有自定义 ShaderDef 及动态参数，但普通贴图和 GLSL 同哈希不证明实际解析、变体、层级或动画。 | 使用经授权的 QA 角色/技能前置，从合法游戏 UI 完成一次雷炮施放，捕获两端蓄力、首个亮帧、持续中段与结束同一帧；记录着色器解析 key、材质和参数修订、实际图像，不拿默认发光代替；回连后同样场景重复。若技能未走该材质须标此轮不满足采样，不能硬算通过。 |
| RSR-02B 程序生成动态像素 | GCF 的断肢蒙皮缓存源码有生成分支；选定源 rig 有 cullSeveredBoneTriangles 标记，不把它当作分支已触发。 | 在可确认实际触发蒙皮变体的 GCF 专用样本上，双端截「变体前」「主机新变体首帧」「下一次变更或回连后首帧」；一起核对可见部件、描边、生成修订、像素/上传证据。无读回或未触发分支时分别记缺能力/不可测。 |
| RSR-03 未知 draw capture | 离线合成「未知类别」，并不声称 Rajang 某 draw 真实未知。仅在健康链路、同世界+代际+地图+视口、前帧已真实完整显示、依赖齐且区域非互动时允许短期只读旧画面，明确标旧；本夹具上限 2 帧，只是测试参数。当前新帧不能拿旧帧签名/投影命中下令。 | 由后续获批 QA 层按明确的采集夹具标注未知类别，不通过改 DLC/关着色器臆造未知类别。双端截「前一完整帧」「主机仍向前但客机标旧的帧」「重新完整渲染帧」，并做跨会话、切地图/视口及目标操作的负对照：不得跨边界显示旧画面、误把旧图当正常、误发蓝图/指挥；在不安全时显示明确不可用。未知 draw 发不出来只能保留此项离线，不能判作真机通过。 |

### GABS 取证接点（只给已批准的 QA；本轮未调用）

1. [QA 子板](qa.md) 当前已有两个独立 GABS 实例 ID rimstream-host／rimstream-client，仅基础模组组，不包含上述巨兽组合。后续必须使用另获批准的样本版本、开发证据目录与测试档，不修改现有基础组，不读玩家普通档；安装流程只用 RimDeploy，不调用历史 .verify 的部署脚本。
2. 两个授权测试实例接桥后对各自执行 GABS games_connect、games_tool_names；实际确认桥公开的 rimworld/take_screenshot（参数参照已读项目验证脚本：outputDirectory、fileName、includeTargets=false、suppressMessage=true）。截图参数使用专用 QA 输出目录；文件名带 run/scene/phase/role。GABS 用于取证和阶段定位，不以桥强制改世界充当正常玩家操作。
3. 采样行必须记录两端相同的逻辑主体、World/SessionEpoch/Map/ViewRevision/FrameId、tick、角色、摄像范围、游戏构建、有序安装模组与测试候选摘要；帧号不是 tick。当前工具若不暴露指标，写「未采集」并向原接线路请求取样点，不伪造。客机按其实际显示帧标记取证，对照主机同事件而非碰巧在同一时刻截图；标明画面通过/缺资产/无安全回退/不支持，不能只收集计数。
4. 发给 → QA：RSR-01 与 Q6 关联，RSR-02A/B 各自保留动态样本，RSR-03 与 Q3 代际隔离、M1 只认有效已呈现输入标签关联；旧图回退只算「透明的不可用处理」，不算 GPU、画风或功能通过。


## RS-COMPAT-GAMEPLAY｜两个宿主行为及可证伪剧本（2026-12-09）

**状态：第四轮本机离线预检 14/14；实际游戏操作次数 0。** 定义、版本和源码入口来自 Windows 本地开发样本；断言用正负合成观测检验判据，不装 DLC/模组、不跑联机进程，也不改运行时。前三份报告哈希未改。

- [预检入口](../../_Work/compat-preflight/gameplay_preflight.py) / [本轮报告](../../_Work/compat-preflight/gameplay-report.json)，报告 SHA-256：0D72910B96D93F0D805BC42C298A9128655D3624C430C9F9199956E075A96DFF。
- 项目根复跑：python -B _Work/compat-preflight/gameplay_preflight.py --game D:\Steam\steamapps\common\RimWorld --dev D:\rimmod --har D:\Steam\steamapps\workshop\content\294100\839005762
- T5/M1 约束：只从正常玩家界面下令，使用真实显示的 T4 ViewStamp+UI 修订或同一动作的稳定实体/格子，不能把两条路径都执行；主机按当前地图、对象、权限和原生规则在主线程复核。客机不是另一套模拟，主机窗口/选择器不归客机；尚无的装备、技能输入或 UI 能力记「不支持」，而非要求客机预装整套逻辑。

### RSB-01｜HAR 种族中只有正确角色能穿专属制服

- **本地入口：**雪豹项目 About 声明 HAR/Harmony；已读本机 HAR 0.19 About 的 1.7 声明。候选是 LQY_LinQiyu_Peacekeeper、同种族普通 LQY_SnowLeopard_Colonist 和地上唯一 LQY_Apparel_UNUniform。Race 的 apparelList 不是最终身份检查；CompLinQiyuExclusive.CanBeWornBy 调用 LinQiyuIdentityUtility.IsLinQiyu，Patch_ExclusiveAndBrideSave 拦 Apparel.PawnCanWear。同种族普通样本须确认不是 tracker 已登记角色且不带身份标记，否则不适合作负对照。
- **实机步骤（待授权）：**从专用新局初始化两个合法由玩家控制的小人、一件唯一制服和无阻路径，不直接把衣服强制装进 Pawn。先让客机选普通雪豹，右键该衣；应无有效穿戴命令或明确拒绝，并提供 UI/诊断证据，主机衣服仍在地上且双方穿戴列表不变。重置相同状态，用林栖羽从该行原版正常操作下穿戴单。主机独立保持自己的选择和另一窗口；在小人完成工作后，主机 Pawn apparel.WornApparel 按实体 ID 仅出现该衣一次，地图/他人身上没有第二份。两端装备面板显示同一物品归属；再从重连与重新读测试存档分别核对。衣着贴图变了但装备实体没转移，或只有主机代下单才能穿，不通过。
- **竞态：**命令前先让主机把地上的原目标移走，或窗口变更后尝试沿用旧目标。不应消耗同类型新物件；正常切回后能按当前图重新选。发起后断线没拿到回执时先查已穿/队列/真实物品归属，同代重复意图不能执行两次，跨代不盲发旧动作。

### RSB-02｜GCF 金狮子技能必须由权威对象结算

- **本地入口：**GCF 和 Rajang About 依赖可查。AbilityDefs/Abilities_Rajang.xml 的 GCF_Ability_Rajang_LightningBeam 指向 GiantCreatureFramework.Verb_CastGiantAbility，含视线/范围/骨条件和冷却定义。RajangCombatSystem.cs 的 CompAbilityEffect_RajangMove.Apply 取宿主 caster/目标及地图，并由 MapComponent 周期推进 pulse；FireGoldenLightningBeamPulse 调用 TakeDamage。一次合法施放可以连续多个脉冲，同一次副作用还可能对目标调用多种 DamageInfo，不用「一条伤害」或「动画有几帧」当施放次数。
- **实机步骤（待授权）：**用独立测试档准备可由玩家实际操作的健康金狮子和固定目标；先有同构建、同血量/装备/地形/阵营的房主单进程参考。客机经实际显示的原版技能按钮选合法区域或目标，由宿主接收一次，记录所选稳定目标/格、实际冷却、命中链和目标健康前后，另存不在范围的对照。另一人同时用独立选择/窗口，不受镜头、目标选择或鼠标状态影响。两个端均显示正确的冷却与被击对象结果，客机不是只看到光束。
- **负对照：**超出合法距离或仍在冷却时应原生禁用、明确拒绝且无新施放/战斗副作用。重复运输同代的同一次操作不能登记第二次施放；同类资源 ID 或帧号不表示目标稳定。回执丢失时先对照回放与宿主冷却、目标变化，再由用户决定是否新下一道命令；跨代不自动执行旧目标。参考中目标死亡、护甲差、AI 已另施法或目标 ID 不一致时另记环境偏差，不用臆测数值凑过。

**交接 → QA / T5 / M1：**RSB-01 和 RSB-02 作为 Q6 宿主行为的额外同图场景；必须同时提供客机原版操作、主机原生实际结果、双方呈现这三份证据。与 RSR 渲染分开记录，不用 GABS 直接穿衣/结算充当经过 T5 的动作。负对照须写「哪条原版限制触发、宿主状态没变、另一会话正常」；无权限、候选没接线或分支实际不触发分别记阻塞/不支持/未测。


## RS-COMPAT-LONGPLAY｜RSL-01 原版远行队完整流程

- **已核本机测试专用配置，未运行。** 主客两端为 1.7.5028 rev893，同一顺序 Harmony/Core/RimBridgeServer/RimStream，DLC 均未启用；本机 Core 世界定义含 Caravan 和 Settlement，所以本剧本只依赖原版。未打开或改任何存档、配置，未启动/接管旧槽。
- [QA 可操作剧本](../../_Work/compat-preflight/caravan-playbook.md) / [逐点证据字段](../../_Work/compat-preflight/caravan-evidence-template.json)。A 包含正常编队、取消、实际离图、途中断开、继续进展、重新加入及地图回归；B 从专用存档 S1 保存/退出/指定读回，再完成归队并复查 S3，不使用主机现有 -quicktest 启动参数直接读档。
- **发给 → QA：**作为 Q4 存读档、Q5 完整游玩和 Q3 重连的共同流程，保留输入/宿主权威/实际呈现/恢复四列。前置世界窗口或命令不存在时明确标阻塞；UI 有图标、客户端连接、仅房主代做都不能代替通过。共享游戏目录不得绕过 INT-01/RimDeploy 和本项目实机批准。


## RS-COMPAT-DEGRADE｜DLC／定义来源／首帧压力（本机预检 14/14）

[离线入口](../../_Work/compat-preflight/degradation.py) / [判定报告](../../_Work/compat-preflight/degradation-report.json)。项目根复跑：python -B _Work/compat-preflight/degradation.py --game D:\Steam\steamapps\common\RimWorld --dev D:\rimmod 。报告 SHA-256：24DF3B3E59D1DE7B4C8A6E6D2DDCC853A2BF737B2C3AEDA13F22A2C3DFAB8658。实际输入为 1.7.5028 rev893 的 Odyssey About.xml、金狮子 Race Def 和六张真实 PNG；DLC 启用/缓存大小与同型冲突是明确的合成组合。未安装、未改生产源码、未启动游戏。

| 情形 | 预检能拦/能继续的范围 | 只由获准的实际双端 QA 确认 |
|---|---|---|
| 只有房主启用 Odyssey，客机为基础组 | 若所选宿主玩法要求 Odyssey 而房主没启用，拦该测试；若房主启用、当前只玩 Core 路线，则两边包清单不相同不自动拦。所需玩法本来就是 DLC 行为时标待运行验证，不擅自要求瘦客机装整套 DLC 或自动分发任何资源。 | 先做相同原版镜头和普通输入；再选一个独立 DLC 特有窗口与实际重力船移动。分别核对房主是否拥有/启用、客机所需资源是否有获准且实在的可呈现路径、行动/目标在权威侧是否改变；若只看得到且不能操作，记录该 DLC 范围不可用而非整个会话失败。 |
| 同一 Def 名来自两个来源 | 键至少区分实际 Def 类型与 defName，再记录候选包和声明顺序。金狮子 XML 真实同时有 ThingDef 和 PawnKindDef 名为 GCF_Rajang，两种类型不冲突。相同类型+名+不同来源若不是明确有意的覆盖，拦该组合等待人审；不会用「最后加载」猜结果。脚本中的冲突另一来源是对照用假包，并非本机已有冲突。 | 有意覆盖也要从获准游戏的最终 Def/已应用 Patch、可观测属性及相关可执行操作证明来源，区分注册前 XML、实际运行 Def 和客机资产键。释义失败、猜错包、渲染不明或 Host/Client 表达不一致需分别记录。 |
| 资源大/冷缓存/部分首帧 | 六个样本的 PNG 文件合计 **682,331 B**，按每像素 4 B 估算完全展开为 **8,381,132 B**（非游戏实际驻留）。真实像素摘要不同即不命中缓存；暖缓存只可减少估算传输，仍可能超出估算驻留预算。单资源超预算和总额排队分开，所有预算都是夹具数值，不宣称部署上限。 | 同一候选、同视口分别冷/暖运行，在本地获准的压力夹具采集入队/实写/接收/实际应用、队列峰值、被丢帧、首个部分帧、首个**完整且实际显示**的帧与首个可下令时刻。用同名称异摘要做已知失败样本；测缺非当前互动物件时是否明确降级、补齐后是否逐步恢复；不能以固定超时宣布通过。 |
| 统计为零，但画面缺物体或捕获类别不明 | 内容匹配和预算都满足仍只算预检。asset-03 的 deferred 数只描述挂钩已经收到的 draw 所缺依赖；未覆盖的原始引擎提交可能根本没进清单，旧帧无尾也不是明确绿灯。 | 对照同场景原版 host 图和 client **实际显示**；分「没捕获到」「没入队」「未到达/解码」「到达但没渲染」。保留不同玩家视角、冷/暖与回连三个维度；首帧部分可用不应自动授予该帧整体的互动能力（T4/T5）。 |

**发给 → QA/T2：**作为 Q6 的 DLC/重复 Def、首帧性能交叉检查。最小记录：两端 active DLC／版本与顺序、样本 Def 类型和来源、资源键/修订/摘要、冷暖条件与压力、deferred/回退原因、两端画面以及操作结果。离线判定可以说明「先修什么」或「是否有条件做烟测」，本轮没有任何 DLC 或大量资源的运行时通过。


## RS-COMPAT-SUMMARY｜可执行验收矩阵

- [汇总脚本](../../_Work/compat-preflight/acceptance_matrix.py) → [本机生成结果](../../_Work/compat-preflight/acceptance-matrix.json)，项目根运行 python -X utf8 -B _Work/compat-preflight/acceptance_matrix.py --format markdown（去掉 --format markdown 则输出 JSON）。输出为 11 行，摘要 7BA4280C69D4F80DA898DEA4B22402935BF424DD15856569764A9CA2004433EA。
- 直接读取现有报告，列基本清单、真实资源/合成场景、候选序列化、独立托管回环和实机待证。校验 asset-03 本体哈希、实际 14 字节尾记和三轮公开画面就绪字段（旧版未知、全缺件、部分、再等待、补齐），把旧安装失败和 SESSION-01 历史候选单列，绝不套给 asset-03。报表缺证负对照退出 2，不出一张看似完整的表。
- 复跑与保存的 JSON 内容一致。**双游戏画面和玩法证据录入为 0**，不计算所谓「兼容通过率」。既有原始文件不覆盖。发给 → QA / 统筹：使用矩阵明示当前能确认的层次和待运行的最短下一步。


### T4-04 候选证据门（只读准备版）

[待证矩阵](../../_Work/compat-preflight/acceptance-matrix-t4.json) / [旧冻结负对照](../../_Work/compat-preflight/t4-old-control.json)。默认汇总器报 AWAITING_ACTUAL_FROZEN_T4_UPLINK；使用 --without-t4 可逐字复现先前 11 行。旧 asset-03 的 DLL 由本机 ILSpy 观察：OnMapFrameCaptured 对上行的循环是空体，仍向下发送画面。三份已有 QA 在旧版未知/新部分画面上都得到 HasFrame=true；它们不能说明存在实际显示标签或能进行 T5 此帧操作，也不是实机拒绝命令记录。把该旧 DLL 与旧报告传作新 T4 的实跑负对照：退出 2。

拿到真实冻结后才传 --t4-report 与 --t4-dll（本工程相对路径）。门点只允许生产 HostControl.Pump 的实际读数、候选本体摘要和多 peer 同图的受理、隔离及旧数据负对照；不会从合成几何、源码存在或编译成功给上行通过。受理通过只解锁「上行已有受控生产组件证据」；独立镜头像素、实际呈现 ViewStamp 和原版交互始终待验证。本轮未启动游戏。


**T4 门负对照复跑：**[入口](../../_Work/compat-preflight/test_t4_evidence_gate.py) / [报告](../../_Work/compat-preflight/t4-negative-controls.json)。本机 10/10，升格为当前 T4 的证据 0。单独拒绝 DLL 不符、只有发包没有宿主分派、错 peer/epoch、已受理但宣称呈现或 T5 权限、合成自报；两条真实旧版阴性/未升格对照保持原样。项目根运行 python -X utf8 -B _Work/compat-preflight/test_t4_evidence_gate.py。


### 轻载与重载证据分列

[新增可复跑矩阵](../../_Work/compat-preflight/acceptance-matrix-with-load.json)（SHA-256 313DF5D7CD65CF429560D257F09F0640735CB616425BF76031DBCB3AACC78C80）。汇总器直接读取 MULTIPEER-04、MULTIPEER-05 的本机真实探针报告，核对两者均使用冻结的 asset-03 DLL；未重跑两组压力，也未动原报告。

- **轻载回环过门，只在小夹具范围。** 10 个窗口各投递 80 次，合并显示 5 个轻载单端和 5 个受压加入窗口；只代表一小网格、一贴图、一材质下的部件/分连接效果。恢复耗时 45.23–48.03 ms 为放开探针后的可解码帧，不是画面。
- **重载回环未过门。** 6 个窗口、30/30 个受压投递都触发探针保护；1024 项每次只访问到 38、4096 项只到 10，完整未截断的受压投递是 **0**。汇总不展示被截短的健康端节奏为 FPS，不从这些数据推断任何持续负载能力。探针保护本身不证明生产版已有保护。
- 用同一汇总器加 --load-dll <冻结 DLL> 并提供 --light-report 与/或 --heavy-report，可在旧阴性对照旁列入后续候选。带不同 SHA 的证据直接拒绝；默认输出读取上述旧压力报告；--without-load 逐字复现只加 T4 的原矩阵，--without-t4 复现最早 11 行。不同层证据不得加起来换算兼容百分比。


### 冻结 T4+Loopback 与同参数重载修复的实际收口

[候选矩阵](../../_Work/compat-preflight/acceptance-matrix-t4-load-candidates.json)，SHA-256 0072A2911218BFF7321930D6AB5476439A7336CEFB39C0CDD87DF88A1B8336A3。脚本读取原探针输出，不复跑重复任务，也不改变先前的无证据及失败快照。

- **T4 F8064E2B…：上行有证据，未显示。** 匹配 Loopback 构建回执、三份独立 QA bind-host 与作者实际双 peer 的 epoch/map/revision。实际生产 HostCameraControl.Pump 确认同图独立对端受理、旧/异代隔离、换图与断线清理；没有实际游戏图、未获得视口呈现凭据，也不签游戏回调或 T5。只发包的 7739AA2A… 纯 T4 证据不可换入这一结论。
- **重载 1AA82B06…：同参数投递终于完整；扩展门仍待证。** 原 30/30 触发停表；新 30/30 未触发且完整执行夹具绘制查询。新完整压力投递 P95 为 0.94 ms，旧 90.66 ms 是被保护截短时观测到的计时，不可换算提升倍数。矩阵保留采样工作集峰值（候选 95,309,824–310,452,224 B，旧 128,475,136–179,478,528 B），不推断实际游戏帧率、GPU 内存或保证内存下降。
- 原报告只见放开后首帧、重连首帧，不证明后续完整段；也没有在实际编码点计「无用资源重复编码」。因此 FULL_PRESSURE_RESTORED_IN_FIXTURE_EXTENDED_EVIDENCE_PENDING 的 gatePassed=false。后续原报告每一行若新增 extendedPhaseEvidence，可分别提供 continuedCompleteFrames 的 afterRelease/afterRejoin（expected、observedComplete、fallback）以及 uselessResourceReencodes（unchangedRejectedAttempts、reenteredCodecForSameUnneededBytes、measuredAtProductionCodec=true）；不靠线上 TextureDefine 数推断编码次数。

项目根复跑：

~~~powershell
python -X utf8 -B _Work/compat-preflight/acceptance_matrix.py --t4-report qa/CameraUplink/bind-host-1.json --t4-dll _Work/integration-m1/run-20261209T220240468Z-73ef95f0/build/RimStream.dll --heavy-report _Work/multipeer-06/result-both.json --load-dll _Work/multipeer-06/both/build/RimStream.dll
~~~

发给 → QA、T4、协议、统筹：当前汇总已将上行、T4 实际显示待证、旧重载失败、新短窗完整及恢复/重编码缺证分别标注。


### 独立重载 QA 和测量窗口

[独立 QA 汇总矩阵](../../_Work/compat-preflight/acceptance-matrix-independent-qa.json)，SHA-256 403E05958B7D4E14A6EC8B4A904D181BBB7C3F827AB07E0025BEABE24721433F。消费 qa/MultiPeerLoad 的独立 control-8D0B、candidate-1AA8 与 3 次 scope 证据；不把作者数值或小夹具当独立重载。两次生成逐字一致，旧作者候选矩阵也逐字可复现，未重启探针。

- 同一轮的 **短时分配** 是某次慢端 Offer 前后整进程累计分配差，不是当前驻留内存；**工作集峰** 是整个冷载、预热、背压、放开和重连的每 10 ms 采样；**健康端解码帧** 是五次压力投递及 barrier 期间的 TCP 解码，非 GPU；各 peer 总帧跨多个时段。矩阵逐轮保存三类，不将其称同窗口或同口径，也没有工作集因果归因。
- 独立复核的 4096 项档：原短窗分配约 106.8 MB 后截断，候选约 0.49–0.50 MB 且实际全部访问；同档整轮峰值原 159.15–233.98 MB，候选 215.38–240.16 MB。不能据短时分配说工作集下降。候选完整压力投递 P95 **1.20 ms**，原 **62.91 ms** 是截断记录；不换算加速倍数。
- 独立小夹具只证同帧不重复入队及下一次捕获恢复；它不是直接编码计数。重载仍只见放开/重新加入首个解码帧，没有持续完整恢复段，HQA 扩展门仍待证；实际双游戏录入仍为 0。

复用上一段的命令，把 --heavy-report 换成 qa/MultiPeerLoad/candidate-1AA8.json 并加 --independent-load；工具会自动核对独立阴性和三份 scope 原证据。



### T4-05 同图目标区域来源待验

[待验矩阵](../../_Work/compat-preflight/acceptance-matrix-t4-content-pending.json)（SHA-256 7869FAC367C79C0B60452983289C4B6917A69763471252390E341A239B1F38E3）/ [证据字段与失败归类](../../_Work/compat-preflight/viewport_content_gate.py)。在独立 QA 的汇总命令加 --t4-content-contract；旧输出不变。9 项只测归类，本轮候选或作者探针均未执行，T4-05 真实内容证据 0。

- 同一宿主地图和渲染采样下，以两对端和互不重叠的两个世界区域取证。记录实际世界地形 Section/LayerSubMesh 来源与绘制、雾和可披露范围、原版 Pawn 在本区域的枚举与对象/位置、自定义 draw 的已登记覆盖或明确未知。两个客户端仅镜头矩阵不同、同一 host draw 批次移位或没结果便说区域为空，都不是覆盖证明。
- 仅在实际地形来源覆盖目标且已确认揭露边界时可标只读地形。雾越界不允许显示，Pawn 或自定义 draw 缺失要解释，收到包或 HasFrame 不等于实际 present。部分帧、未知来源及缺验证的实际显示状态不得授权 T5。当前 T4-04 相机受理仍是单独证据，不能替身。



### T4-05 tag2 版本兼容：旧冻结读入基线

[探针源码](../../_Work/compat-preflight/tag2/Program.cs) · [asset-02 旧基线](../../_Work/compat-preflight/tag2/legacy02-baseline.json) · [asset-03 tag1 基线](../../_Work/compat-preflight/tag2/readiness03-baseline.json)。Windows 本机离线装载两个确切 SHA 的冻结 DLL，各 7/7。先由被测版本的实际 WriteFrame 编码含一条 draw 的帧，再附上由 T4 提议但**尚未冻结**的 37 字节 tag2 TLV。没有启动套接字、服务或游戏。

- asset-02 不懂尾记，仍保留帧号和 mesh/material ID。asset-03 跳过未知 tag2 并保留 tag1：旧无尾/仅 tag2 为未知；tag1 为 0 或 3 时，标签顺序在前/后不改变读数。这里只证旧版本解析器能容忍合法扩展，不证旧版懂覆盖或知道该画面能下令。
- 待真正冻结再使用新 DLL 复验：旧无 tag2 和 tag1=0 不能授权交互；tag1 资源完备性仍单列，不能被 tag2 PartialTerrain/Unavailable 覆盖；未知/重复 tag2 不误进入可用。另须证明中间代已有 CameraRequest 但不理解 tag2 时不会收到未协商的目标内容。单测解析不代替候选的呈现或输入门，也不开展真实网络服务。

项目根可复跑：先以 tag2 目录下的 NuGet.Config（无远程源）对 Tag2ReadProbe.csproj 做 dotnet restore，再 dotnet build -c Release --no-restore。探针入参为 Tag2ReadProbe.dll <冻结 RimStream.dll> <本机游戏目录> <完整 DLL SHA-256> <legacy02 或 readiness03>。可追加一份最终冻结的 tag2 payload.bin；不能把提案读入说成最终格式签核。


[旧 tag2 读取矩阵](../../_Work/compat-preflight/acceptance-matrix-tag2-old-wire.json)：汇总器添加 --tag2-wire-baseline，读取原始证据和两个冻结 DLL SHA，新增 TAG2OLD02/03。已重跑确认上一份内容待证矩阵不变；两行均标非最终 tag2 工件验收。



### T4-05 新旧 codec 独立签核（87D384D0…，非运行/协商/画面）

- [真正双向读取](../../_Work/compat-preflight/tag2-cross/cross-result-87D3.json) 11/11；[真实新读端的正交与拒绝](../../_Work/compat-preflight/tag2-candidate/new-reader-87D3.json) 10/10。新 DLL 完整 SHA-256 87D384D0DB023A25081F6473ECDC00C664EF283404ACC71135C18028A02C8B5F；原两冻结件仍是 1B50951E… 与 8D0B0FBF…。测真实 codec，在内存交换其实际编码 bytes，不开服务、游戏或部署。
- 真旧 writer → 新 reader：无尾及只有 tag1 0/3 的帧仍无 Region，不能用 readiness 当覆盖/输入许可。真新 writer → 旧 reader：保留帧号、draw 及旧 reader 会读的 tag1。新↔新为 PartialTerrain / Unavailable 这两种 Region 时，全部八个身份/计数字段原样，Region.Interactive=false；Unavailable 不允许携 draw，未知/重复/错宽的新 tag2 都拒绝。旧端会忽略 tag2，不证明知道该只读，非声明方不得被送新目标覆盖。
- [T2 冻结的正负证据输入](../../_Work/compat-preflight/capture-readiness-input.json)（复跑：python -X utf8 -B _Work/compat-preflight/capture_readiness_input.py）。只消费既有作者结果，未执行 T2 探针。44328E21… 已投影却缺持久 mesh/material 注册的帧发送 0 draw/0 deferred、旧客机 HasFrame=true；捕获计数修正候选 7584807A… 同场景 0 draw/1 deferred 且 HasFrame=false。两依赖同失按一条投影项计；另一正常注册和后续补回确有 draw。真正空帧仍可 0/0；在投影前就没采到或覆盖未知的资料不能由 tag1 排除。三者均未证实 GPU 实显或 T5，禁止将结果移给 C7D9 或最终 T4-05。
- 已交总板。下一票分开：显式 opt-in 的同连接/跨代兼容语义，以及 QA 的真实双 socket；本票不含客户端呈现或动作验证。



### T4-05 显式 opt-in 离线状态票（67EA71EE…）

[二十项本机结果](../../_Work/compat-preflight/tag2-opt-in/opt-in-offline-67EA.json)，报告 SHA-256 7B16CA40549D29736DB79338C8C22A1CD8F8DBB111DBC160AF04E668B7E54BAF。按包含 kind3 的冻结 route DLL 67EA71EEE16459688301770C4A37F97E2490FF7D19B9B3B9DBB4FD2C45723F3D 精确核对，独立于前一 codec-only 87D384D0… 和 QA 的真实双 socket。

- 真旧中间版 F8064E2B… 的 kind2 实际 writer 可驱动镜头，但不声明 Region。新 kind3 广告不是控制请求；广告后没有发有效本代声明仍走传统，当前较新 kind2 可退出新覆盖路径；过期 kind2 不改现态。
- 新会话拒旧 epoch，不继承已声明状态；客户端换新 Offer 或 Reset 后，没有重新声明不接受区域元数据。只有在本代匹配能力及声明状态后才接受对应 epoch/map/revision 的 Partial/Unavailable 元数据；重复内容和错目标拒绝。两种 Region 都不授予交互。
- 纯内存直接使用公开 CameraWire、HostCameraSession、ClientCameraControl；反射只模拟宿主成功入队与客户端成功发送后的标记。未启动或调用真实双 socket，未测画面或 T5。QA 的真实收发/重连是另一张票。复跑源码位于 tag2-opt-in，使用 tag2/NuGet.Config 的空包源编译，运行 OptInOffline.dll <本地 RimStream 根>。



### 同一汇总器载入 T4-05/CAPTURE 与当前独立 095AC QA

[当前区域与捕获综合矩阵](../../_Work/compat-preflight/acceptance-matrix-region-current.json)，SHA-256 EA24069EA4CEC47EB1773CB05005D6D8C724A1D65B29912DD217D76005031777。前一份完整汇总命令再加 --region-evidence 即可（可并用 --tag2-wire-baseline）。29 行按实际冻结候选与证据范围分票，两次解析逐字一致；不带新增选项仍逐字复现旧版。不执行任何作者或 QA 探针。

| 冻结与证据 | 只认这层 |
|---|---|
| 87D384D0 codec / 67EA71EE opt-in | codec 双向实际读写与只读语义；后者是内存状态含模拟发送后标志，不是网络。 |
| 44328E21 旧漏计 → 7584807A CAPTURE-09 | 独立 QA 新件 18/18，已投影的持久 draw 缺注册时 0/0→0/1、HasFrame 不再误标；未知覆盖/真空结果不能放行 T5，未转给 C7D9。 |
| 7739AA2A 纯 T4 / C7D966F5 联合 | 分别绑定客机上行；C7D9 另有本版 T2 传输、队列与重载组件证据，不是 T4-05，不能把其他 DLL 的宿主路由算进来。 |
| 095AC38E 显式回环组合：作者票／独立 QA 票 | 分别引用各自真实本机收发。独立 QA 用生产 OnMapFrameCaptured、预构造的 Verse 夹具地图和真实 TCP；同一样本的两目标世界顶点及摘要不同、雾区冷端无新 mesh/material、不声明/退回时不送目标来源、换图后需新声明。旧客户端实际在另一票测过。不是 RimWorld 进程真实画面、GPU present、渲染风格或 M1/T5 可玩。 |

所有行的双游戏实际呈现/输入仍待证，工具没有推断兼容率。



### T4-05 热缓存降级接缝：095AC38E 控制一项阻断

[离线生产回放原始报告](../../_Work/compat-preflight/warm-region/control-095A.json)，SHA-256 C6269DAE8CCAA9DC2F65EFCA3F4F7C1C2299E27EB20B38826BA4AB3F6291B0B5。冻结 DLL 095AC38E2055E9D4EB914E9A80F6C351D50F2049C08C9C8A680F11ABA410FD97。四条序列均先由真实 ClientReplayPipeline 泵入合法网格、材质、区域帧，热身确认缓存 1/1 和当前帧一次 draw。三个报告输出字节一致；退出 1 表示这一冻版有语义失败，不是探针异常。

| 路径 | 真实生产客户端观测 |
|---|---|
| 同连接 kind3→kind2，不等传统新帧 | **失败**：生产发包队列里已有 kind2 rev2、WantsRegion=false，但 HasFrame=true，CurrentSnapshot 仍是地图 19、epoch 1001、rev1、content10 的区域帧 #1，带 mesh103/material203；仅在传统帧 #2 到达后改选。 |
| 同连接收到 map30/epoch2002 新 Offer | 通过离线检查：旧 mesh/material 仍在缓存，但在新帧之前 HasFrame=false、无当前快照。新帧 #3 用新资源 ID。 |
| 断开 → 回到同数字 map id | 通过离线检查：断线代切换先屏蔽旧帧，下一 Pump 清 1/1 缓存；新连接只有重新接收定义后才显示出新帧的 CPU 候选（故意重用同组数值 ID，新 draw 位置从 60 改到 167）。未拨实际网络。 |
| 已见 A 变雾 → 揭雾 | 通过离线检查：当期全雾帧 #5 hidden=1、draw=0、不可交互，历史定义仍留 1/1；只有重新收到揭雾帧 #6 才重新出现旧资源引用。未宣称雾事件到新帧之间的延迟为零或 GPU 已检查。 |

入口：[WarmRegion.csproj](../../_Work/compat-preflight/warm-region/WarmRegion.csproj)；运行 `dotnet _Work/compat-preflight/warm-region/bin/Release/net10.0/WarmRegion.dll _Work/viewport/tag2-05/route-bind-build/RimStream.dll 'D:/Steam/steamapps/common/RimWorld' <冻结 SHA-256>`。通过夹具注入正常输入队列／连接代边界，发送排队、codec、缓存和客户端 Pump 是冻结生产代码；无 sockets、宿主捕获、GPU/窗口像素或 T5。与 QA-095A 的真实局部宿主路线、雾区冷端证据不互相替代。

[总矩阵追加已知失败](../../_Work/compat-preflight/acceptance-matrix-warm-region-control.json)，SHA-256 8450EB6133E4F34997C27B4FF241F70A175DFA3446E6EC9AC49563B759A315EE。在前版参数后加 `--warm-region-evidence` 得到第 30 行 T4WARM；不加该参数前 29 行保持原样。待修复精确 DLL + 同一时序 4/4 后再讨论网络与实机呈现，不能用“最终传统帧正常”略过接缝。


非 Loopback 原始候选 67EA71EE… 使用完全同一离线探针得到 [独立对照](../../_Work/compat-preflight/warm-region/control-67EA.json)，SHA-256 E63FCD71AE91228354F422262945BE6C48BE4E7B7FE93C0F3C8E5E4B364BC0FA。两次字节一致，仍为同一 kind2 等待接缝失败及其余三项通过，故不是添加 Loopback bind 的 DLL 变体独有。不把第二冻版重复制作为另一功能或通过票。

**独立修复候选确认，ABA7619C。** [同探针同四项复跑](../../_Work/compat-preflight/warm-region/candidate-ABA7.json)，报告 SHA-256 279774C2F2784FCEB14EF35D5F009B0F4DA507DD0DA75D871923975915A188A0。DLL 位于 _Work/viewport/source-switch-07/build/RimStream.dll，冻结 SHA-256 ABA7619C718A07FBE2FDCB69D20022A9C48991FB8C5C5DB751C315BCC3802F44。三轮字节一致，均 4/4：已排队 kind2 且传统浏览帧未到的窗口，HasFrame=false、CurrentSnapshot=null、旧资产仍在；传统新帧 #2 后用其自身 draw，换图／重连／收到全雾新帧均没有回归。只签本探针四项，未独立覆盖另外方向、网络与 GPU。

[旧失败和新候选并列的 31 行矩阵](../../_Work/compat-preflight/acceptance-matrix-warm-region-candidate.json)，SHA-256 15CB9243891340DA514B63912525E80B6B1AE467D62AD37212DC003F5414AA93。在前版参数上加 --warm-region-candidate，不加时 30 行旧失败输出不变。联合候选、真实断链和屏幕呈现必须按各自版本复核，目标区域未获得玩法输入资格。


### T4-07 正式合入精确复验／旧新＋宿主 DLC 共存门

- **正式 2F6B69F7**：[合入回执](../../_Work/integration-m1/t4-only/t4-07-capture09-final/build-receipt.json) 与 [兼容路原四项独立离线复跑](../../_Work/compat-preflight/warm-region/merged-2F6B.json)，报告 SHA-256 D624433EAA371593CE73B5E480E87984157660734D7E3D0A5CD6C7FDF9B2C064。三轮相同，4/4；kind2 排队后等待传统新帧时无当前快照、资产仍在，换图/重连/warm fog 无回归。不是套接字、M1/T5 或 GPU 票。
- **真正 TCP、分开认版本**：[正式 2F6B 真双 TCP 同代贴图](../../qa/Integration-2F6B/switch-with-cache.json) 27/27，九个阶段三轮，实际生产客机、脚本房主；同一 CPU 纹理/RGBA 27 次并且只发送一次定义、另一客户端保持 #20。不复跑 QA 作者实验。[旧 3857](../../qa/RegionClientSwitch/old.json) 12/27 与 [独占 ABA7](../../qa/RegionClientSwitch/fixed.json) 27/27 另列；[作者两拨握手](../../_Work/viewport/source-switch-07/author-wire.json) 是两新客户分别接传统/现代脚本房主，不是老二进制和真房主共存。
- **旧新真实同房仍待测**：[验收剧本](../../_Work/compat-preflight/t4-coexistence-protocol.md)／[同一会话证据模板](../../_Work/compat-preflight/coexistence-evidence-template.json)：两种真实客户端（旧 C7D966F5 走合法 kind2，A 使用合并冻版）同时在仅房主启用 Biotech 的原版新档，记录两客户端未装启用 Biotech、同一会话与可见 DLC/权威标志。三处（仍是部分帧、退出待新宿主帧、普通帧已入但未对应实际呈现）必须验证正常输入不授权、不下发、不迟来重放；不以收到传统帧代替新交互凭据。12 条 [证据结构否决对照](../../_Work/compat-preflight/t4-coexistence-negative-controls.json) 只测报告检查器，未玩游戏、无部署。
- [36 行复跑证据矩阵](../../_Work/compat-preflight/acceptance-matrix-t4-07-coexistence-merged-tcp.json)：在上一共同命令上另加 `--t4-coexistence --t4-coexistence-merged-tcp`；不加后一项可重现 [35 行历史快照](../../_Work/compat-preflight/acceptance-matrix-t4-07-coexistence.json)，不加两项保持原 31 行。T407COEX 固定待测，现阶段不能说正式合入版已真实像素呈现、可下令或全兼容。



### M1/T5 移动桥：旧 kind2 和局部地形格式隔离

[独立离线实际读端](../../_Work/compat-preflight/m1-format/read-baseline-2F6B.json)，报告 SHA-256 C8ECEF5285E7E7B4F4A060696B6965D33C448FD16C08CA19F6496E49A3F9FE53。Windows 上严格钉 2F6B69F7、旧 C7D966F5 writer 和 T5 只读诊断 Binder 9C680805。真实旧 writer 的 kind2 经旧真 codec 数据只进 ClientCamera；另外五条 2F6B frame 读端样本正常解出。无 tag2 帧在 tag1=-1/0 时都为 LegacyUnknown；PartialTerrain即使 100% 已考虑地形、0 deferred，仍不可交互；有雾/缺件 Partial、不可用 Unavailable 同样不可交互。上面只调实际 codec 及只读 SourceFacts.Copy，没有调用 T5 实际呈现或输入、M1 桥接或 Submit。

[新桥格式门及待验条件](../../_Work/compat-preflight/m1-format/format-gate.md)，遵守 T5/M1 当前草案：不分配包号、不从 tag1=0／tag2 缺失推完整覆盖；同连接退出部分区域，未具备新的匹配呈现不得复用权限。只接受未来精确冻结候选的**实际 reader / mapper**证据，人工设置 CoverageKnownComplete=false 不能代替。九项 [模板结构否决](../../_Work/compat-preflight/m1-format/schema-controls.json) 未实际跑桥件。仍不给玩法、DLC 或实机通过票。

[38 行矩阵](../../_Work/compat-preflight/acceptance-matrix-m1-move-format-pending.json)：在上一 36 行全量命令上新增 `--m1-move-format`，M1MOVEBASIS 为真实已有格式实测，M1MOVEFORMAT 等精确候选；不加该开关仍重现旧 36 行。原始 probe 命令：`dotnet _Work/compat-preflight/m1-format/bin/Release/net10.0/Baseline.dll . 'D:/Steam/steamapps/common/RimWorld'`。



### 冻结 43E7 草案的真实读端缺口（不是失败或通过票）

先核对 M1Bridge.dll SHA-256 43E7DAEC7BE12E2665612910301DD3E563050AFD29CC3CAFFAB5D0C8E5383AC6 与 [原 lineage](../../_Work/native-input/m1-bridge-draft/lineage.json) F8E0CAFA30CAD3F2E54590A48F7F28D28414C80B2A2CEB399EC266A370CABC4F。独立 [实际冻件接口审计](../../_Work/compat-preflight/m1-format/frozen-draft-43E7-ingress-gap.json) SHA-256 60EA7E4DE3535EFA81BA0068943CA9D6C9BDC7F0F516047DE5BD80D95637345A，不执行其程序。冻结桥的 Begin/Finish/Cancel 收已经构造的 PointerMessage，消费外部现成的 trustedPresentation；不读真实 FrameSnapshot/Region。其实际 5CFE 依赖 HostCameraControl.Pump 只分派 ClientCamera。作者记录是测试 Ping 信封、人工呈现/覆盖，世界结算用计数替身；它说明类型化消费口能拒绝给定的部分/不完整夹具，不说明真实帧能被正确识别、或已经能玩。

| 需要候选实际读端 | 43E7 证据状态 |
|---|---|
| 真实合法旧 kind2 仍进传统相机，不进 Move | 未运行，无生产输入接入 |
| 无 tag2，tag1=0 且画面 draw 可解 | 未运行，无生产输入接入 |
| 全部考虑地形、零 deferred 的 PartialTerrain | 未运行，无生产输入接入 |
| Unavailable、tag1=0 | 未运行，无生产输入接入 |
| 同连接退出目标至传统帧，尚无新匹配呈现 | 未运行，无生产输入接入 |

**保留复测入口。** `python -X utf8 -B _Work/compat-preflight/m1-format/inspect_frozen_draft.py` 重做相同只读冻件审计。[合法离线数据](../../_Work/compat-preflight/m1-format/reader-fixtures-2F6B.json) SHA-256 B0A8AF7BED27F799E8D4933421D997B38AC302C1402162203063033B668CB63B，由现成 Baseline.dll 加 `--emit-fixtures` 生成（真 C7D9 writer + 2F6B codec；1 份合法相机、5 份合法帧）；同连接第 5 项还需候选真实入口提供退出顺序和实际呈现代际，不能把样本直接塞入 typed consumer 或手填覆盖位。探针生产入口可用后按既有模板只测读端边界，不代替显示/玩法。

[39 行矩阵](../../_Work/compat-preflight/acceptance-matrix-m1-draft-43e7-ingress-gap.json) 在 38 行参数上加 `--m1-draft-read-audit`，保留旧 38 行复跑。M1DRAFT43GAP 是明确阻断且核验数未冒填 5；这五项的 Move Submit 次数为未知，不是实测零。生产未改、未装、未开游戏。



### 私有 0AC1 单收件：真实旧 kind2 通过镜头，两项生产入口未证

[独立单例](../../_Work/compat-preflight/m1-route/kind2-route-0AC1.json) SHA-256 2135074765990777CC35C0A1601D638768C9F724579269E6A569E9E00282F61A，冻版 0AC1242F81133397ECABF29F26154A948D6BC0467EBDCACD846E8CE651A4C901，原 [lineage](../../_Work/native-input/single-ingress-draft/lineage.json) 2C2EC4475D7FD0A2CFD13B15AE430D64081F933FE88E7B52372249613E7F7240。启用私有 staging 后，以真 C7D966F5 writer 写单条合法 kind2，经 127.0.0.1 进入同一个实际 HostCameraControl.Pump。原 peer 接受 map19/rev3/(60,65)，保持 RegionRequested=false，拒绝数为 0；演练队列、交付、权限检查及 recorder 都为 0。两轮报告字节一致。只测这条路由，不签完整旧客户端、握手、M1/实机；没有发送玩法或测试 Ping。

[独立精确接口核查](../../_Work/compat-preflight/m1-route/missing-routes-0AC1.json) SHA-256 B2963D440FB4E6C31348F0CB7091C083DD16A4B7F3E66366D3E4D0EA2D412918：
- 无 tag 或局部/不可用的真实帧进入输入判定，**未证**。生产 ClientReplayPipeline 的来源仍只用于回放，没有实际 T4→呈现→授权映射，不将合成覆盖/窗口信号当成结果。
- 真 Entry/Play 切换与客户端 UI 拦截，**未证**。接口只比较调用者提供的 currentPlayMap，而冻结 RimWorld 1.7 Assembly-CSharp 里两种阶段都会触发 GameComponentUpdate。未来要明确实际 Playing、同 Game/Map、同窗和 Native colony UI，不能从“进了普通更新”推已在 Play，也不能用夹具 null-map 当现场旧输入清理的通过证据。

两项的到路/Submit 计数均留 null。[后续同一冻件证据格式](../../_Work/compat-preflight/m1-route/missing-case-template.json) 与 [三条分列的 42 行矩阵](../../_Work/compat-preflight/acceptance-matrix-m1-single-ingress-0ac1.json) 已落；原参数再加 `--m1-single-ingress`，不加仍重现 39 行。探针项目见 [Route.csproj](../../_Work/compat-preflight/m1-route/Route.csproj)，续跑 `dotnet _Work/compat-preflight/m1-route/bin/Release/net10.0/Route.dll . 'D:/Steam/steamapps/common/RimWorld'`。未改生产、游戏或部署。

### 362F live18 兼容复跑最小确认（仅盘点，不挪旧票）

[正式双构建回执](../../_Work/integration-m1/t4-only/t4-07-lifecycle-live-20261209223730832-72264f/build-comparison.json) SHA-256 9E82FB410E9CD6F381D005323FD055FDB81A35BD7912D28D3CC60B24AA58E5AF；首次产物 [路径](../../_Work/integration-m1/run-20261209T223731067Z-61a1bf49/build/RimStream.dll) 实际 SHA-256 362F6DA8834482A59DC611B4D5C5ABCA0910563B5D255E9CC845A4E7A41392E5。只读确认无 M1/T5/真游戏 Loopback 开关，不等于安装。最小两项：原暖缓存四项可直接换该路径和 exact SHA 复跑，保持非套接字；新旧 codec 需固定新 362F 和旧 reader 两端，用 tag2-cross 源副本改仅新端针脚（原成熟探针自身硬钉 87D3），验证旧→新仍无覆盖、新→旧正确跳扩展并保 tag1，仍不跑握手或生命周期。此处只盘点，未把 2F6B、5CFE、0AC1 已过票转给新 SHA。H+A+B 实际同时在线、只宿主启用 Biotech、退出后不误授与画面仍须真实另证。



**362F 复跑已补完。** 正式两次构建冻结 362F6DA8…：[新旧实际 codec 双向 11/11](../../_Work/compat-preflight/live-362f/cross-codec-362f.json)（9DC9E728…），[原四项暖缓存 4/4](../../_Work/compat-preflight/live-362f/warm-cache-362f.json)（E52A51BB…），[真实 C7D9 旧 writer 合法 kind2＋5 项帧读端](../../_Work/compat-preflight/live-362f/legacy-camera-read-362f.json)（44088AB8…），均在当前二进制离线复跑且结果字节一致，不继承之前 DLL 的票。旧 kind2 解为镜头、不当作区域申请；未知/局部帧不产生输入权限。[同版只读编译路由](../../_Work/compat-preflight/live-362f/route-scope-362f.json)（80908E01…）只见相机分派，没有独占 0AC1 输入演练口、T5 呈现/M1。真实联网、显示、Entry/Play、原生输入和 DLC 同房仍待观测。本次未回环、未运行 RimWorld 或部署。

[补完整的 46 行兼容矩阵](../../_Work/compat-preflight/acceptance-matrix-live-362f-compat.json)，在 42 行参数上加 `--live362f-compat`；四份原报告及已写的 adapter 都在 Windows 重连后校验过，原 42 行输出保持不变。



### T4 Pawn 08c：宿主原生头身＋纹理仅支持小范围，只读来源未接生产

[08c 作者冻结检查](../../_Work/viewport/pawn-region-08c/checks.txt)（SHA-256 64D25382…）和 [宿主回环收据](../../_Work/viewport/pawn-region-08c/wire.json)（188E7E71…），对应独占 Check.dll 3B79B96933C31BCC69F89F27311DF3860FC3C7170FFC9150E20BCF3A658C8E9C。兼容只读复核准确文件和源码路径，未重复跑作者回环。

- **覆盖**：夹具的普通站立原版人形可按需取 body/head 原生 worker、矩阵及当前 cell，不覆盖全套原版动作/装备。未知图、hediff/可见性不明、额外采样器或扩展节点整只略过，不把人物误画成裸替身；先验雾，同域队友不受影响。并非支持自定义动态节点，也不因此认整帧覆盖完成。
- **来源资产**：两真实回环 peer 的世界 X 是 10.5 / 79.5，身体和头部保持分别 12.50 / 12.82 Z，网格与材质各自独立，双方收到宿主来源的同两份原版独立 128×128 RGBA mip0（每张 65,536 B）。wire 与 08b 内容相同，按需原生来源归因于 08c 精确 DLL、作者日志和 `autoA/autoB` 调用，不单凭相同摘要或不一样的位置推断。
- **只读**：PawnWindow Interactive=false；实验 FrameSnapshot 只有 DeferredDraws=0，**没写 RegionSource/tag2**，wire JSON 的 interactive=false 是作者摘要，不是网络里的新来源凭据。真实部署、生产目标捕获、客机显示、全 vanilla 与 T5 输入保持未证。

[49 行兼容矩阵](../../_Work/compat-preflight/acceptance-matrix-pawn-08c.json) 可在上一版 46 行命令加 `--pawn-08c` 复跑，分列 T408CPOSE/T408CTEX/T408CSCOPE；不变更任何作者报告或生产代码。



### 08d 原版人类／普通衣物输入（只做资料和源纹理，尚未验后继）

[1.7 实物输入矩阵](../../_Work/compat-preflight/pawn-inputs/input-matrix-1.7.5028.json) SHA-256 2C98E35C…，[真实 Core 打包源解码](../../_Work/compat-preflight/pawn-inputs/core-shirt-mip0.json) 3E3BEA2E…，[观察模板](../../_Work/compat-preflight/pawn-inputs/successor-observation-template.json) 10C35BFD…。限定只读 Def、包版本与精选资源。Core Human 引用 Humanlike、ApparelBody 锚点20/Head50/ApparelHead70；这些是声明，不是运行时完整结点顺序。两件男体南面衣物从真 Assets.zip 的方式可直接解 128×128 RGBA mip0（各 65536B），`Apparel_CollarShirt` = ShirtButton（39494294…），`Apparel_BasicShirt` = ShirtBasic（B52DF026…）；不同 Def 不可互换。底图取到了和 Pawn 现在确实有正确穿着、实际材质着色、有图或可交互分开。

- 08d 窄测仅原版人类男体南向中性、实际一件 CollarShirt；同 Pawn 的 WornApparel/确切附加节点、宿主矩阵和材质、同代资源与客机后续结果要同一冻版实证。有衣却缺正确动态节点应整只拒绝，不用裸身替代。T 恤、实际染色、其它朝向、深层叠穿和完整人类树一概不外推。
- Biotech 的 Eyes_Red 左/右锚和 Furskin/Fur worker 是静态声明，实际 Gene 状态及加出的节点要运行观察；HAR 雪豹仍叫 Humanlike，但 Def 类为 AlienRace、尾巴有方向偏移／层反转、身体和头图异种，不能只靠树名开白名单；GCF Rajang 用 GCF_GiantSkeletalRenderTree + GCF_Rig_Rajang 和自定义 aura，基础 PNG 可读并不能得出骨骼、材质或当前帧。专门动态源没有运行证据时只读或标未支持，不能报告当前画面通过。
- 08c 作者正式索引 3B2DD1CF… 所绑的 3B79B969… 仍仅窄头身、无普通穿戴和实机。后继 08d candidate SHA 当前保留空值，模板不继承 08c。见 [复验边界](../../_Work/compat-preflight/pawn-inputs/coverage-inputs.md)。

[52 行兼容矩阵](../../_Work/compat-preflight/acceptance-matrix-pawn-inputs-pending-08d.json) 在原 49 行入口追加 `--pawn-coverage-inputs`；只加源资产实测、动态边界和后继证据待验三条。不启动游戏、不访问普通存档、不部署、不修改生产。



### 08d 冻版：窄原版衬衫已送达读端；新 kind=3 不能直接混发给旧端

[精确作者清单](../../_Work/viewport/pawn-region-08d/manifest.json) CD687A53…，Check.dll 85E25BA5…，私有协议 E584E44C…，[作者真实回环解码报告](../../_Work/viewport/pawn-region-08d/wire.json) F3ACC1F2…，[22 条夹具观察](../../_Work/viewport/pawn-region-08d/checks.txt) 9A428984…。A 原版男体南向一件 CollarShirt 3 draw、B 无衣头身 2，A 得到原版 128px ShirtButton 的 host mip0，哈希与兼容路独立读源 39494294… 一致；未知树或衣服节点不匹配整个拒绝，不伪装成裸身，也不以头图代衣。不是完整 Humanlike 自动建树、染色/其它服装或 GPU 呈现。

实验 tag2 真读出：A/B 为新 PartialPawnLayersExperimental=3，unknown/fog 均为已有 Unavailable=2，公共缺口统一 Unsupported=1、Interactive=false、tag1=0；两负端没有 draw、材质、网格或纹理，不暴露未知与雾之差。这个标记只在专用实验接收端实际走线，没有正式协商或权限。

**独立 codec 可复跑。** [24 条跨冻结版结果](../../_Work/compat-preflight/pawn-08d/old-readers-08d.json) SHA-256 723B0428…；使用 E584 实际 writer 重构作者已解码的四种合法 payload，比较相同的字节；不是回收作者 TCP 原始线上包、不重跑网络。旧 asset02/03/C7D9 跳过整个 tag2、保留 draw 但不知来源；已经认识 tag2 的正式 2F6B/362F 对**新枚举 3**拒解析（Invalid region source.），对 Unavailable=2 正常按只读零件处理。E584 识别两种。不得把“tag2 可选”理解成“任何新枚举老版本都安全”；保留传统来源或单独协商新来源能力。这是解码行为，不推断线上掉线/回退体验。08c、08d 与未来 08e 各自冻结，未互相代签。

[55 行兼容矩阵](../../_Work/compat-preflight/acceptance-matrix-pawn-08d.json) 用原命令加 `--pawn-08d`，原 52 行保持。真实客机画面、真实衣物材质、正式协商和 T5/M1 仍待独立证据。未改正式源、启动游戏或部署。


### 08e 冻版：原版穿衣工厂真的构建目标衬衫节点，但仍是窄夹具

独立回读 [08e 清单](../../_Work/viewport/pawn-region-08e/manifest.json) E2E210AD…，Check.dll 9F250DB6…，绑 27 条作者记录、原始夹具代码和另版解码报告 D65A072E…。穿戴对象来自 WornApparel；由原生 `DynamicPawnRenderNodeSetup_Apparel.GetDynamicNodes` 造衣物节点，`ApparelGraphicRecordGetter` 返回四向 Graphic_Multi，EnsureInitialized 装同一原生 graphic、MeshSetFor 解析真实衣网格；Cutout_ShirtButton_Male_south 的 128×128 RGBA mip0 与独立本地素材读取一致（39494294…）。夹具仍人工提供男性站姿、南向头身及部分 Def/树架：不是整树、着色或玩家画面。未知图／错误衣节点不回退成裸人；解码 A/B/未知/雾 仍 3/2/0/0，tag1=0 不改部分只读语义。其 wire.json scope 有旧“08d”模板字样，不把它单独当自动化原生工厂的证据。

[57 行更新](../../_Work/compat-preflight/acceptance-matrix-pawn-08e.json) E47FBBD8…：原命令加 `--pawn-08e`，原 55 行逐字节保持。专用协议仍是 E584；08d 老读端拒绝现象仍单列，不能把 08e 当协商修好。[08f 独立用例](../../_Work/compat-preflight/pawn-08f/expected-matrix.md) 另行对新 SHA 核正向老帧和只读 opt-in，源、网络及实际 GPU 证据分开。


### 08f C28D 私有协商：旧端正向回退与新端状态验收

本机 [冻结 DLL](../../_Work/viewport/pawn-mode-08f/candidate/RimStream.dll) C28DA6E8…； [独立读端和协商结果](../../_Work/compat-preflight/pawn-08f/mixed-read-and-optin-C28D.json) 4C7D986E…，同命令双跑字节一致。与 08d、08e、后继 QA 或正式源各自分列。

- **9 条合法读端正对照**：asset02、asset03、C7D9、2F6B、362F 都实际读到同一份旧主视（有 draw，不是空帧假成功）。C7D9、2F6B、362F 忽略新广告且实际旧 kind2 写入仍可移动旧相机。2F6B/362F 由各自真实 kind3 writer 请求，继续正确读旧地形 kind1 或 Unavailable kind2；不允许测试宿主选择 Pawn kind3。老 asset02 和 asset03 没有这个相机控制流，未以猜测填包。
- **17 条独立协议状态观察**：外层相机包还是 30，新 RSC1 kind4 区分广告与显式请求。只有广告、只有 UI 开关、仍在旧地形模式时，能解码也不会接纳新 Pawn source；完成当前模式声明才接匹配 epoch/map/revision 的只读新标记。tag1=2 保持独立，`Interactive=false`。旧源在退回主视、更换 map/epoch、Reset 后不恢复。
- **明确的上限**：这是合法离线序列，反射模拟两端已成功入队字段，真正判断由冻版主客机方法执行，不测试 TrySend、真实重连或 GPU。该 C28D 的私有 HostCapture 没接 Pawn 生产器，kind4 实际捕获降级为 Unavailable；`MaySend` 探针不能充当生产画面。三类能力不等于真实可控制，未合入生产、未部署。

独立探针复跑（仓库根，离线 NuGet 源配置）：

```powershell
dotnet restore _Work/compat-preflight/pawn-08f/probe/MixedVersions.csproj --configfile _Work/compat-preflight/tag2/NuGet.Config --disable-build-servers
dotnet build _Work/compat-preflight/pawn-08f/probe/MixedVersions.csproj -c Release --no-restore --disable-build-servers
dotnet _Work/compat-preflight/pawn-08f/probe/bin/Release/net10.0/MixedVersions.dll $PWD 'D:/Steam/steamapps/common/RimWorld'
```

[60 行精确冻结矩阵](../../_Work/compat-preflight/acceptance-matrix-pawn-08f-C28D.json) D774D79B…：原 08e 命令追加 `--pawn-08f`，55 与 57 行两旧结果均逐字节保持，未录入实机双端证据。



### 08g 39EA：受控实际分派读端，原版衣物定义与旧版本语义分别复验

[作者精确清单](../../_Work/viewport/pawn-route-08g/manifest.json) 5B5CD40B…，候选 39EA9F6A…；[分派结果](../../_Work/viewport/pawn-route-08g/route.json) DE47F3E7…。新接的窄 Pawn producer 经实际 `OnMapFrameCaptured` 为已声明 kind4 的 A/B 生成各自世界坐标，10.5 的男体南向穿原版 CollarShirt 计 3 draw、3 mesh、3 material；79.5 无衣 2/2/2。A 的真实已装资源 mip0 39494294… 只发给 A；检查实际接收顺序为贴图先于引用它的材质，绘制只引用已接定义。两个 Peer 都是 `Unsupported=1, Interactive=false`，不是完整当前帧或可交互。

- **未知暖端**：当前 frame 成为 Unavailable，0 draw，旧贴图/网格/材质仍在累计接收字典，不能当成当前画面／新资源重发。
- **雾冷端**：同一公共缺口类别 Unavailable，0 draw 且 0 贴图、mesh、material 定义；不直接向读端标示未知图或雾的具体原因。
- **旧模式路径**：作者在同一候选客户端中发旧 kind3，真实分派无 Pawn 资产，合成地形当次为空；退回镜像没有 tag2，本次构造的宿主正常帧为空。不是旧版本真正同房的画面。作者 JSON 不含 tag1 实际值，不能因其没列缺项断言为 0。

另外用 exact 39EA 重新编译/运行 [独立旧读端和声明状态](../../_Work/compat-preflight/pawn-08g/mixed-read-and-optin-39EA.json) C5D77384…（非沿用 C28D 运行）：五份旧 DLL 实读一条合法旧主视 draw，正式 2F6B/362F 仍可读旧地形/Unavailable；9 个跨版本读入 + 17 个明确声明状态均符合，tag1 正负观察仍是离线测试值。这个探针不运行作者/QA 已验证的网络；其主机/客机成功入队字段有反射夹具，不能解释成正式连接、重连或输入。

[63 行矩阵](../../_Work/compat-preflight/acceptance-matrix-pawn-08g-39EA.json) 48B1B422… 用原 60 行参数追加 `--pawn-08g`；双跑逐字一致，原 60 行不动。不签真实 GPU 人物/完整默认图、多模组、部署或玩法操作。



### 0D7B ↔ 39EA 只读合并门：格式正向，整文件替换不合格

[独立双冻件离线探针](../../_Work/compat-preflight/pawn-merge-0D7B-39EA/frame-format.json) 8FF86E87…，精确 0D7B 正式冻结与 39EA 私有冻结。同一合法 payload 比较 **18 种格式**：普通主视、PartialTerrain、Unavailable 与 PartialPawn，各自 tag1 无/0/4；出现 tag1+tag2 时同时验证两种顺序。旧端对既有类型 13 项字段一致；旧端认识 tag2 却不认识新 kind=3 的 5 项明确拒读，不把 payload 隐式视作兼容。所有测试使用相同示例 FrameNumber，**16 条**状态/键检验显示：序号递增的当前内容可纳入，同帧号的过时/重复、错地图/epoch/rev 不纳入；明确撤回、切连接后重新声明分别检查。只读来源不因 tag1=0 或成功接到变成完整／可操作，没有物理屏幕与命令。反射只模拟成功队列后的本地请求字段；本次没运行 TCP。

现有正式 [0D7B 队尾 QA](../../qa/Integration-0D7B/queue.json)、[真实 Capture 资源双路之一](../../qa/Integration-0D7B/assets-1.json)、[常规资源回执](../../qa/Integration-0D7B/normal.json) 均按旧准确 SHA 读取，保持三轮的同数字 peer 换连接、迟到旧退役、定义屏障、视图/地图对象/类型隔离，有效到达与解码，不把这些票给 39EA。

**基线差异要先处理**：39EA Host 私有枝恢复用数字 peer 字典，正式 0D7B 则按 `StreamPeer` 对象；39EA 没有 0D7B `FrameReplaceKey` 和 `TryEnqueueFrame`。整件覆盖会丢掉已有连接记账／相邻队尾合并保序，不批准。迁移只能保留正式基线上已核的旧主视、旧地形及切换，在真实绘制模式键上增加新路径，不能混新旧来源、丢失依赖定义或按 FrameNumber 判连接身份。合并后再交同版本的混旧端、明示和撤回、旧区块与 Pawn 的同等可靠依赖、实际新旧窗口等票。39EA 客机展示源码与 0D7B 完全相同：已接纳的新 Pawn 枚举会落入“Region unavailable (read-only)”通用状态；当前仅定义了默认关闭的内部选择，没有接到正常产品开关。应明确部分内容，同时不授权输入。此项为只读源码差异和业务缺口，不是合并实现。

[66 行矩阵](../../_Work/compat-preflight/acceptance-matrix-pawn-merge-0D7B-39EA.json) 208DDFE9…：原 63 行参数加 `--pawn-merge-audit`，双跑字节一致，旧快照未改。未动正式 Source、未运行游戏、不部署。



### 08i 60A4 重锚通过旧路径结构复核；T2 状态证据分列

[重锚来源清单](../../_Work/viewport/pawn-rebase-08i/source-manifest.json) ABA9CF2E…，独立逐件哈希核准正式 0D7B 的 18 件与私有 60A41594… 的 20 件（13 件相同，5 改＋2 新）。`StreamTransport`、FrameAdmission、资产依赖账本均未换；Host 去掉一个 Pawn 分支插入和新 sender 后，按内容等于原 0D7B，保留真实 StreamPeer CWT、旧主视、旧地形、可靠定义和旧队尾键。新增 `0x200+kind` 使 Pawn 不可用与旧地形 Unavailable 即使同 map/epoch/rev 也不合批。新增 UI 开关默认关闭、可保存并让客机发明示请求；已选的新 source 指示为 “Pawn layers only … incomplete, read-only”，不再误报不可用。这是源和独占候选，不是用户实机视觉验收。

[独立精确 0D7B + 60A4 离线运行](../../_Work/compat-preflight/pawn-08i/frame-format-60A4.json) D2D3D36A…，两次输出逐字节一致；18 格式 + 17 状态/真实 key 断言。旧兼容内容保留，tag1 的无/0/4 与 tag2 来源、两个 TLV 顺序独立；相同帧号不是新代；新模式未声明、撤回或 epoch 不匹配不采用。与旧 39EA 阻塞记录各自保留。不据此称新旧真实同房或新画面已显示。

[T2 ASSET-LIMITS-22 真状态录制](../../_Work/asset-limits-22/actual.json) D8914800… **仅 0D7B**。两个源尚不可得时 `Pending=2, Deferred=0, draws=0`，HasFrame=true 不等于已呈现；已有 1 个 draw 仍 `Pending=1, Deferred=0`，晚到贴图本身不改变当前快照，直到新合格帧才 `Pending=0, Deferred=0, draws=2`。所有状态仍只读；此时旧 HUD 从有欠件到无欠件文案相同，60A4 源仍沿用旧地形可见文案，仅修 Pawn 模式提示。T2 后继 23 文案应独列绘制项、源 considered/pending/hidden/unsupported、投递欠交（或未知）与只读，不能把任选一列作完备或交互。没有 23 精确冻件/结果则不签，没重复录制网络。

[69 行矩阵](../../_Work/compat-preflight/acceptance-matrix-pawn-08i-60A4.json) C00C1869…：原 66 行参数追加 `--pawn-08i`，两次相同、原 66 行无字节变化。未写生产、未开启游戏或部署。



### ASSET-STATUS-23：发布文案验证，和 08i 放一起时先分 Pawn / Terrain

私有 DLL [63635952…](../../_Work/asset-status-23/candidate/RimStream.dll)，[三件显示源的清单](../../_Work/asset-status-23/manifest.json) 6D836974…；其 Host/Net/Camera 和真实 ClientReplay 取帧/切源/输入段按内容仍等于 0D7B。独立复核 [作者 formatter 已运行表](../../_Work/asset-status-23/verified-table.json) FFA4A12F… 的 14 项：无绘制只能显示仅导航，源 Pending 和传输 Deferred 独立；tag1 不存在用 ?，不冒作 0；Hidden / Unsupported 会阻止“已选地形就绪”，即使两显示计数都为零；Unknown 与现有已知缺项不混；都不宣称可操作。缺 tag2 的旧主视和 Pawn kind3 被 helper 拒作地形，不冒充已覆盖。只验真实 formatter 输出，未验游戏画面。

[候选 23 真实 getter 录制](../../_Work/asset-status-23/actual-diagnostic-loopback.json) 50D30CDC… 与 [正式 22 的原记录](../../_Work/asset-limits-22/actual.json) D8914800… 两组 SHA 分开，四种同条件逐项对照，不重开网络。记录相同真实包摘要、源缺口与零绘制状态；两次迟到，可靠贴图入缓存而选择帧仍旧，直到新合格帧才从 partial → selected terrain ready，所有实际 getter 记录仍只读。真实收包表提供 getter 主标题，Pending/Wire Deferred 的逐项诊断由 14 条 formatter 证据支持，不冒称游戏 HUD 截图。

**08i 交接保留项**：只在一次当前请求成功入队后使旧快照失效；同连接切源保留 mesh/material cache，但缓存本身不能让旧快照再成为当前；更换连接代际立即挡旧包，并清当前画面、缓存和声明；来源匹配看当前 epoch/map/rev 和 content，帧号重复不授权。保留 Host 连接对象 CWT、逐模式队尾键、旧 API 与 H+A 当前边界。23 的 helper 不认识 Pawn kind3 是正确隔离，但 **Unavailable=2 两模式共用**。未来联合源码必须先用已受理的 Pawn 模式判断“等待、部分、不可用”，仅未走 Pawn 的合法地形再借用 23 title 和 counters；不能只看当前复选框，也不能整用 6363 的 ClientReplay 覆盖 60A4。无联合冻件或画面证据，故不签组合。

[72 行矩阵](../../_Work/compat-preflight/acceptance-matrix-asset-status-23.json) E5A313B9…，原 69 行参数追加 `--asset-status-23`，双跑逐字一致、旧快照保持。未动生产、未运行游戏、不部署。

