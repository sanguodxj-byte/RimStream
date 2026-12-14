# RimStream 离线测试与跨模组能力清单

在仓库根目录执行。需要 Python 3.10+、.NET 10 SDK 和各测试工程引用的本机 RimWorld、Harmony、RimBridgeServer SDK。运行器会编译工作区 Release，不部署到游戏目录，不启动游戏。部分网络测试使用本机回环连接。

```powershell
python Tests/run_offline.py --contracts
python Tests/run_offline.py --suite Universal --suite UiBridgeTools
python Tests/run_offline.py
```

第一条只跑合成行为用例。第二条按需组合测试组。第三条覆盖现有八组，已包含合成用例。每个命令默认限时 240 秒，可用 `--timeout` 调整单步超时。测试按组串行执行，每个进程使用独立的 `-savedatafolder`。

## 结果与复现

- 每次运行输出到 `_Work/offline/<UTC时间>/`。查看 `report.json` 的状态、测试名、进程退出码、用时、哈希和日志名，失败堆栈见对应日志。原始文件哈希保存在 `sources.json`。
- 主工程以 `dotnet build Source/RimStream.csproj -c Release -v quiet -warnaserror` 构建。测试组摘要与逐条结果须一致。构建出错、测试失败、缺少结果、超时、运行期间检测到源码或工作区 DLL 变化均不能判为通过。退出码 0 表示所选范围通过。
- 报告的计数沿用各工程原有粒度，包含断言和场景。不能据此计算第三方 Mod 兼容率。离线检查使用当前工作区，不证明 Steam 部署版本或双端实机结果。

## 2026-12-14 简化设置后复验

当前处于发布前开发阶段，设置用例验证首次启动默认值与当前版本的保存、恢复。调整后运行 `python Tests/run_offline.py --contracts`，退出码 0，46 项通过。报告位于 `_Work/offline/20261213-162227-436949Z/report.json`。

此前的完整回归记录如下。

`python Tests/run_offline.py --contracts` 退出码 0，45 项通过。覆盖端口解析、自动纠偏和重复加载保护。`python Tests/run_offline.py` 退出码 0，8 组 956 项通过，0 失败，未跳过测试组。Release 主工程零警告、零错误。完整报告位于 `_Work/offline/20261213-161732-102949Z/report.json`。工作区 DLL SHA-256 为 `228127D47C9E3EDAEC02EF6E7845A407960FCF7549FD9BF304E332E41D8B44E3`。未部署或启动游戏，界面显示与双端联机待实机验证。

## 2026-12-14 初版验证记录

RimWorld 1.7.5028 rev893。主工程 Release 零警告、零错误。工作区 RimStream.dll SHA-256 为 `B004438076259307B1F676794B90B503A88C34988716D8A9B74B4986DFCCB337`，与完整报告一致。未部署本次修改，未启动双端游戏。

| 命令 | 退出码 | 结果 |
|---|---|---|
| `python Tests/run_offline.py --contracts` | 0 | 43 项通过 |
| `python Tests/run_offline.py` | 0 | Command 39、Gameplay 31、Native 6、Mirror 11、Net 479、Sync 226、UiBridgeTools 8、Universal 154，共 954 项通过 |

本机完整报告位于 `_Work/offline/20261213-161113-117347Z/report.json`。首轮对照的 38 项中 22 项未满足预期，包含尚未实现的功能要求。修正后这 38 项及追加的 5 项均通过。报告日期使用 UTC。

## 添加用例

1. 在 [BehaviorContracts.cs](../../Tests/Universal/BehaviorContracts.cs) 注册稳定名称 `Contract.<类别>.<行为>`。用合成类型或输入矩阵表达机制，避免依赖特定 packageId、翻译文案、坐标和玩家存档。
2. 组件测试复用 [OfflineSession](../../Tests/Universal/OfflineSession.cs) 和 [OfflineMirrorLink](../../Tests/Universal/OfflineMirrorLink.cs)。同一进程内为主客机各建 Game、Map 和组件。主机轮询和发送使用指定毫秒时钟，队列中的真实帧经过 LZ4 解码、客户端分派和 Scribe 原位刷新。全局状态共享，必须串行执行。此工具只接收普通组件子状态包，大包分片由原有专项测试覆盖。
3. 断言初始状态、变更后的即时状态和收敛状态。失败注入应覆盖主机不变、主机改无关字段、旧房间包、入队失败等情形。开关组检查使用 1.7 原版规则的独立预期值，同时核对回调顺序及次数。未经过真实 IMGUI 点击或 Mod 补丁链。
4. 新增测试工程须命名为 `*Checks.csproj`，正常输出逐项结果、总数及非零失败退出码。建立常驻测试组后加入运行器的 EXPECTED 集合。

## 当前架构行为

- 普通左键的已匹配命令按 Order 稳定排序，复用 GroupsWith、MergeWith、InheritInteractionsFrom 和 ProcessGroupInput。混合开关尊重 activateIfAmbiguous，其他继承者先执行，代表按钮最后执行。禁用成员保留在组内但不触发。匹配出多个无法合并的组时不批量执行。此轮未补齐多阶段 Targeter 或修饰键协议。
- 小型组件纠偏自动运行，无需玩家设置。复用原有 1.5 秒扫描，距上次完整记录成功入队满 60 秒的组件才进入候选。Game 和 World 共用一个预算，每张地图各有一个预算。每个预算每 1.5 秒最多额外选一个最久未刷新的组件，原始 UTF-8 XML 上限 64 KiB。实际等待还受候选数量、发送状态、包容量影响。未修改 v8 线格式。
- 纠偏为低频完整记录重发，不检测客户端哈希。游戏已有的窗口编辑合并规则继续生效。大记录保留常规增量和强制快照路径。持续的本地写入仍可能再次产生漂移。未持久化状态、ThingComp、静态字段不在本次周期纠偏范围。
- 客机收到小型完整记录时，若无跟踪中的编辑窗口且本地序列化内容完全相同，则跳过重复加载。窗口开启期间仍执行原有编辑合并。真实模组列表仍需观察暂停态、编辑、重连、带宽以及额外序列化的副作用。
- 主菜单、暂停菜单和 Mod 设置统一打开「多人联机」。开房直接使用已保存端口（初始 27480）。加入支持主机名、IPv4、裸 IPv6、主机名或 IPv4 加端口、方括号 IPv6 加端口。地址内的端口优先并保存。仅限本机或端口非默认时会展开高级连接选项，审批偏好始终可见。开发面板仅在开发模式下提供。

## 真实列表能力发现

测试桥 [rimui/discover_capabilities](../../Tools/RimUiAutomation.BridgeTools/RimUiTools.Capabilities.cs) 按运行时加载顺序读取程序集元数据。首次调用使用 `offset=0, limit=8`，之后把 `nextOffset` 作为新偏移，直到返回 -1。每次最多取 32 个包。只为合成程序集做过离线检查，实机使用前需部署对应测试桥。

输出包含包 ID、程序集模块 ID、具体类型、能力类别和候选场景。状态含义如下。

| 状态 | 含义 |
|---|---|
| NOT_RUN | 找到候选类型，仍需准备对象、操作并验证 |
| NO_ASSEMBLIES | 没有可枚举的代码程序集，可能含 XML 内容 |
| NO_MATCH | 本轮分类器未发现已知类型 |
| PARTIAL | 部分类型加载或检查失败，详见 errors |

扫描不会实例化类型，不调用游戏操作。未识别 XML 定义挂载的原版组件、运行时委托、独立 Harmony 补丁或动态 UI。候选场景仍需在隔离测试环境中绑定真实对象，通过 [真实 UI 验收流程](universal-layer-qa.md) 执行。待接入清单持久化、场景自动布置、原生与远程对照及失败组合缩减。
