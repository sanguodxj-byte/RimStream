# RimStream 协同总板

> **钩子节制原则**：已移除“禁止任何补丁”一刀切限制，但严禁滥用 Harmony 钩子——禁止针对单个物品/实体/Mod 打特判补丁，优先复用既有通用引擎钩子与纯数据同步，新增钩子必须限于不可替代的通用引擎级事件点。

> **Round 2 架构已重置（2026-12-10）：** 旧的渲染指令流（B 路）与逐物白名单（旧 A 路）已全部推倒清理。当前唯一主线为 **RimStream v2：主机权威模拟 + 客机原生镜像世界**。

- **架构设计**：[RimStream v2 架构文档](../01_Engine_Research_And_Architecture.md)
- **标准 200-Mod 持久化排序档**：[mods_200_profile.xml](../profiles/mods_200_profile.xml)（原生排序 XML）｜[mods_200_order.txt](../profiles/mods_200_order.txt)（可读序号清单）｜[mods_200_manifest.json](../profiles/mods_200_manifest.json)
- **里程碑总表**：[v2 主任务表](../task.md)
- **Task 7 · 镜像一致性与联机质量**　[源码对应任务](../task.md#task7) · [首批修复顺序](task7.md#dispatch) · [认领入口](round3-allocation.md#task7-allocation) · [验收矩阵](task7.md#acceptance)
- **Task 6 · 架构收敛与性能优化**：[十二项编码任务](../task.md#task6) · [子代理分派与验收](task6.md#dispatch) · [认领入口](round3-allocation.md#task6-allocation)
- **Task 5 · 通用层架构与编码任务**：[八项开发任务与依赖](../task.md#task5) · [源码入口和验收矩阵](task5.md)
- **Round 2 讨论与分配**：[Round 2 协同讨论与任务分配板](round2-allocation.md)（M1–M5、U1–U6 与二期通用层 P0–P2 已全部完成并留档）
- **Round 3 工坊全量收口分配板（当前活跃开发板）**：[Round 3 协同开发分配板：创意工坊全量收口](round3-allocation.md)（零文件交集双泳道 `W3-A` = `ARCH-U19` + 工坊 `RimTalkCompatBridge` `RT-01..03`；`W3-B` = `ARCH-U20a/b` 派系快照与积分商店/空投终端桥）
- **架构审查与通用层/Mod 边界任务单**：[架构审查、字节码静态分析与通用层/实机任务单](arch-review-and-universal-backlog.md)（含 U1-U6 验收矩阵 `UL-09..14`、已合入二期通用层 `ARCH-U9..U18b` 状态及最后两项工坊通用补口 `ARCH-U19..U20`）
- **创意工坊全量 909 模组反编译适配专档**：[RimStream 创意工坊全量 909 款模组反编译架构审查与适配专档](../arch-full-mod-decompile-audit.md)（已排除全部本地私有模组，100% 聚焦工坊 `294100` 全量 485 C# + 424 XML 模组：已兼容 892 款，收口 `ARCH-U19/U20` + 工坊 `RimTalk` 后可达 `904 / 909 = 99.45%`）
- **工坊 RimTalk 系列完全兼容专项架构单**：[创意工坊 RimTalk 系列模组联机完全兼容专项架构与研发任务单](rimtalk-full-compat-spec.md)（仅针对工坊 `3551203752` `RimTalk`、`3631632728` `Dialogue Patch`、`3612632140` `Event+` 与 `3431511558` `RKCS_RimTalkBridge`，总计约 240 行三通道精简桥 `RT-01..03`）
- **离线测试与跨模组能力清单**：[统一运行器、合成用例与自动纠偏](offline-contracts.md)
- **实机真 UI 验收标准**：[通用层与真玩家实机体验全链路测试任务单（v2）](universal-layer-qa.md)
- **待修复项与实机补跑清单（当前活跃闭环追踪）**：[RimStream 待修复项与实机补跑任务清单](fix-backlog.md)（汇总已闭环修复 `FIX-C01..C17`、实机验收 `FIX-T01..T11`、阻塞解除 `BLK-01..02` 与最新 525-Mod 实玩待修队列 `PLAY-01..09`）

## 协作基本规则

1. **单写窗纪律**：同一目录或同一文件同一时段仅允许一名写者；动手改 `Source/` 或 `Tests/` 前，必须在 [round3-allocation.md](round3-allocation.md)（或 [round2-allocation.md](round2-allocation.md)）登记模块归属与精确文件范围。
2. **禁止复用旧路线**：不再修改或扩展旧 `_Work/` 下的 B 路或逐物 `Entity` 白名单（`m1-route-a-bridge.md` 等历史文件仅作旧方案留档，不再作为 v2 接口依据）。
3. **验证与实机红线**：编译、单测必须标注实际命令与退出结果；未经明确许可，不擅自启动双游戏实例、向 Steam Mods 目录部署或读取普通玩家存档。
4. **测试员视觉一致性抽检规范**：执行实机联机测试时，须从流程中**随机抽取 5 个节点**对 Host 与 Client 进行双端截图并完成视觉一致性核对，**检查完成后立即清理截图文件**（详见项目根目录 [AGENTS.md](../../AGENTS.md)）。
5. **启动前强制部署最新版**。按 [AGENTS.md](../../AGENTS.md) 第 2～4 节执行。使用 `rimdeploy` 与项目 `rimdeploy.json` 核实计划并授权部署，校验工作区与正式 `Mods/RimCoop/1.7/Assemblies/RimCoop.dll` 的 SHA-256 及完整文件集合。禁止保留部署备份。
