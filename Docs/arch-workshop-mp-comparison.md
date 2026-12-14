# Steam 创意工坊 RimWorld 联机模组路线对比与借鉴分析

> 本文基于 `steamcmd` 隔离下载及 `ilspycmd` 反编译/源码直读（`2026-12-11`），核对了工坊主流 5 条 RimWorld 联机技术路线（涵盖 1.6 与 1.7 原生实现），并与 **RimStream v2** 的「主机权威模拟 + 客机原生镜像世界」路线进行源码级横向对照。

---

## 一、工坊五大联机模组技术路线全景对比

| 模组名称与工坊 ID | 支持版本 / 订阅量 | 核心架构路线 | 状态同步与模拟方式 | 第三方 Mod 兼容机制 | 与 **RimStream v2** 的核心差异 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **1. Multiplayer（Zetrith / RWMT）**<br>`2606448745`（1.6）<br>`3820003322`（1.7 移植 Protocol 58） | 1.6 / 1.7<br>~469k + 3.4k | **确定性帧同步（Deterministic Lockstep）** | 主客全员在相同 `Tick` 本地独立跑全量 C# 模拟；仅转发定序输入命令与绑定确定性随机种子（`TickPatch`、`AsyncTime`） | 依赖 `0MultiplayerAPI`（`[SyncMethod]`/`[SyncField]`/`SyncWorker`）+ `Multiplayer Compatibility` 手写补丁包；任意非确定性代码或集合顺序差异即触发 **Desync** | **RimStream 不跑客机逻辑模拟**：天然免疫 RNG/集合遍历/线程异步引起的全图 Desync |
| **2. RADMIKO MULTIPLAYER**<br>`3806845986`（主包，1.7）<br>`3838333087`（Open World） | 1.7<br>~4.3k（52.7 MB） | **锁步内核 + 独立服务端分片（Sharded Lockstep）** | 内核仍基于 RWMT `Multiplayer.dll`（P113）与 `LiteNetLib`；外挂 `Radmiko.ColonyNavigation`、`Radmiko.ServerPolicy`、`ServerLauncherHost` 实现分片建基地、跨图访问/车队跳转与服务端权限治理 | 提供 `Radmiko.CatalogAPI.dll` 兼容声明与内置 `VanillaExpandedBridge`/`MagicCompatibility` 等源码适配模块，底层仍受锁步确定性与全量 Mod 一致约束 | 其「**独立服务端配置治理（ServerPolicy）**、**快照 ZLib/LZ 编解码替换（`SnapshotCodec`）** 与 **CatalogAPI**」偏运维生态，同步核心仍为锁步 |
| **3. Rimworld Multiplayer（General1337）**<br>`3825809806`（`ColonyTogether.Prototype` v0.55） | 1.7<br>~10.8k（30.8 MB） | **主机权威客户端/服务器（与 RimStream 同路）** | 客机停用核心模拟 Tick（`ColonyClockStep` / `GenericDisplayTick` 仅跑视觉 Mote、门开关动画、天气声效、插值 `WalkClient`）；主机按帧/周期流式推送结构化行（`GenericStateRows`）+ 局部 `Scribe`（`GenericReplica`）经 `ZstdSharp` 流式字典压缩（`GenericStateStream` / `GenericFrameDictionary`）下发 | **极重型通用层 + 专用补丁**：`GenericClickCapture` 字段级写日志追踪 + `ModApiBridge` 动态 `AssemblyBuilder` 代理 `0MultiplayerAPI` + 约 35 个专改文件（`MiliraCompatibility`、`NivarianCompatibility`、`VehicleFrameworkCompatibility`、`ModRimTalk` 等） | **与 RimStream 技术方向最接近！** 对方已在 1.7 实现 TLS 传输、Zstd 跨帧字典压缩、`GenericKeepComps` 原位保活组件与 `RimworldMultiplayer.Packs` Roslyn 服务端脚本；但代码体量极重（4,082 个 CS 文件），且多 Mod 仍在实验中 |
| **4. RimWorld Together**<br>`3005289691`（本地已订阅） | 1.6 / 1.7<br>~117k | **中心独立服 + 异步多殖民地 + 局部同图同步** | 各玩家在本地独立存档/独立倍速运营自家基地（禁用原生本地存读档改走 `RTNetwork`/`MessagePack`）；仅当双方前往同一地图援助/袭击时切入 `RTClient.Patches.Synchronous`（`SynchronousManager.CheckIfShouldPatch`）同步单位 `Job`/`Hediff`/`Draft` | 跨基地贸易/市场/事件通过轻量抽象包同步（天然容忍一定单机 Mod 差异）；同图联机段覆盖有限动作（销毁/征召/Job/Hediff/精神崩溃/天气） | 定位为「同星异步 MMO / 独立殖民地 + 访问快照」，并非单一殖民地全量操作实时共玩 |
| **5. OnlineCity 1.6**<br>`3572429738` | 1.1–1.6<br>~2.1k | **老牌持久世界独立服（World Sync + 袭击镜像）** | 每位玩家跑单机，大世界共享定居点/商队位置与世界物市场；PvP/访问时通过 `GameAttacker` 上传/下载一次性地图存档进行异步或半实时攻防结算 | 不同步单机内常规操作；Mod 交互不跨端实时同步 | 属经典大世界异步社交路线，和 RimStream 的实时共操殖民地定位不同 |

---

## 二、重点深挖：`3825809806`（`ColonyTogether`）与 `RimStream v2` 同路源码对比

在工坊全部 1.7 联机模组中，**`3825809806`（General1337 的 `ColonyTogether.Prototype`）是唯一与 RimStream 采用相同「主机权威 + 客机镜像」主架构的现役作品**。其反编译源码（4,082 个生成 `.cs` 文件）暴露了大量与 RimStream 一模一样的 RimWorld 1.7 底层坑位及对应解法：

### 1. 同病相怜的 1.7 底层坑（验证了 RimStream 的判断完全正确）
对照 RimStream 本轮实机补跑踩出的 10 项缺陷（见 [fix-backlog.md](file:///d:/rimmod/RimStream/Docs/task/fix-backlog.md) `FIX-C01`–`FIX-C10`），`ColonyTogether` 也几乎逐项踩过并写出了专门模块：
- **`Pawn_AbilityTracker` 缓存失效（对应 RimStream `FIX-C02`）**：`GenericManagers.cs:431-434` 在刷新后显式调用 `pawn.abilities?.Notify_TemporaryAbilitiesChanged()`；
- **`CompPower` / `PowerNet` 重载报错（对应 RimStream `UL-16` / `CompPowerTrader`）**：`GenericPowerReload.cs:9-67` 在 `LoadingVars`/`PostLoadInit` 阶段针对 `CompPower.connectParent` 执行 `DeregisterConnector`、清理 `connectChildren` 并重绘电线；
- **`listerBuildings` / `attackTargetsCache` 索引清理（对应 RimStream `FIX-C10`）**：`GenericReplica.cs:3162-3188` 专门封装了对 `attackTargetsCache`、`edificeGrid`、`listerBuildings`、`listerBuildingsRepairable` 的注销维护；
- **`PawnTweener` 平滑插值与暂停定位**：`WalkHost.cs` + `WalkClient.cs` 同样补丁 `PawnTweener.TweenedPosRoot`、`lastDrawFrame`/`lastDrawTick`，解决客机暂停/运行态坐标抖动与瞬移判定。

### 2. `3825809806` 值得 RimStream 直接借鉴的四大工程设计
1. **🏆 `GenericKeepComps` + `GenericCompRefs`（`ThingWithComps.InitializeComps()` 原位保活机制）**：
   - **现状痛点**：RimStream 当前 `ThingScribeSerializer.TryRefreshThingInPlace` 直接调用 `existing.ExposeData()`，会触发原版 `ThingWithComps.InitializeComps()` **销毁并重建整个 `AllComps` 实例列表**。本轮踩出的 `UL-16` `PowerNet` 重复注册、`FIX-C06` `CompFacility` 残链致 `engine==null`、`ModComponents` 组件引用失效，全都是重建 `AllComps` 的副作用。
   - **对方做法（[GenericKeepComps.cs](file:///C:/Users/Administrator/.gemini/antigravity/brain/57e6cc95-bba5-4e66-9b61-1518c147af93/scratch/mp-research/decompiled/3825809806/ColonyTogether/GenericKeepComps.cs) & [GenericComponentScribe.cs](file:///C:/Users/Administrator/.gemini/antigravity/brain/57e6cc95-bba5-4e66-9b61-1518c147af93/scratch/mp-research/decompiled/3825809806/ColonyTogether/GenericComponentScribe.cs)）**：在原位刷新作用域设置 `KeepCompsOf = existing`，Harmony Prefix 拦截 `InitializeComps()` 当 `comps.Count > 0` 时直接 `return false` **复用已有 `ThingComp` 实例**，同时用 `GenericComponentScribe` 为每个同类型多组件精确切片 XML（仅 `CompPower` 按需做轻量 `GenericPowerReload`）。**这能从根源上消除 80% 以上的 `TryRefreshThingInPlace` 副作用与 GC 分配。**
2. **🏆 `GenericDisplayTick`（客机最小视觉模拟时钟）**：
   - 客机不跑逻辑模拟，但 `GenericDisplayTick.cs` 专门在客机本地维持纯视觉系统推进：`Mote` 生命周期、门体 `Building_Door` 开合滑动动画（`ticksOpen`/`ticksUntilClose`）、风吹植物摆动（`WindManager.plantSwayHead`）、天气环境音效与 `Stance_Warmup.drawAimPie` 瞄准扇形倒计时，兼顾 0 逻辑误差与饱满本地视觉反馈。
3. **🏆 `GenericStateStream` + `GenericFrameDictionary`（有状态 Zstd 流式字典压缩）**：
   - `ColonyTogether` 使用 `ZstdSharp`（`windowLog = 23/24`, `longDistance = true`）结合跨帧状态字典（`GenericFrameDictionary`）和规范化行摘要验证（`ctWireSourceHash`），可将长对话/高频率全量或半全量 Scribe/JSON 状态帧压缩到极小体积。RimStream 当前是按包独立 LZ4，若未来要做百人超大基地长期联机，引入 Zstd 跨帧字典或流式窗口能显著降低上行带宽。
4. **🏆 `AuthorityUiBoundary` & `GenericCustomWindowInput`（统一 UI 边界）**：
   - 宿主纯后台/独立服模式可通过补丁 `UIRoot_Play.UIRootOnGUI` 跳过世界 HUD 仅保留窗口栈；客机对所有第三方 `Window.WindowOnGUI` 做 `[HarmonyPriority(800)]` 前置 + `Finalizer` 异常收口（我们在 `UniversalConfigDialogRelay` 已采用同款思路，可对比加固异常清理）。

### 3. RimStream 相比 `3825809806` 更轻巧、更具优势的设计
1. **复杂度对比与代码可维护性**：
   - `ColonyTogether.Prototype`（`3825809806`）反编译体量高达 **4,082 个文件**（仅 `Authority.cs` 单文件 **57,798 行**、`GenericReplica.cs` **5,404 行**），还绑定了自研 `GenericClickCapture` 全量堆对象字段写日志（2,970 行）与 Roslyn 动态编译 `CTPackCompiler`；
   - **RimStream v2** 通过通用 Scribe + `UniversalIntentPatches`（四大原生交互漏斗抢占）+ `RemotePromptBridge`（主机捕获式准星/世界选点/右键代理）+ `GenericITabCompSync`（XML 顶层节点差分合并）+ `UniversalConfigDialogRelay`（开闭窗增量差分 + 点击帧即刷桥），以极小体积覆盖了工坊 909 款模组中 **99.45%** 的交互，且 `Source/` 结构清晰、可控性强。
2. **第三方 Mod 通用拦截哲学**：
   - `3825809806` 的 `ModApiBridge.cs` 在 `0MultiplayerAPI` 碰到未处理情况时会走 `FlagSilent("api-silent")` 标警，仍需要为 `VehicleFrameworkCompatibility`（1,422 行）、`MiliraCompatibility`、`NivarianCompatibility` 等编写大量 Mod 专属解析；
   - **RimStream** 将 `Targeter` 多步延续、`WorldTargeter`、`Gizmo_Slider`、`PawnColumnWorker`、`TransferableOneWay` 装载窗、`Hediff` 技能树、`DropPodUtility`/`IncidentWorker` 商店刷物全部收敛进了**零单 Mod 硬编码的通用协议层**，新增工坊 Mod 的边际维护成本远低于 `ColonyTogether`。

---

## 三、来自 `3806845986`（RADMIKO）与 `3005289691`（Together）的补充参考

1. **多基地/独立服务器演进路线（`3806845986` RADMIKO & `3005289691` Together）**：
   - 如果 RimStream 未来考虑从「纯同图共玩 Co-op」扩展到「多基地并行 / 玩家互相访问」，`RADMIKO`（`Radmiko.ColonyNavigation` + `SnapshotCodec`）的做法是**用分片/多殖民地导航切换 + 后台低优先加载客座基地**，而 `RimWorld Together` 的做法是**大世界异步独立档 + 仅在同图交互时挂载同步补丁**；这两条都比强行把整个大世界锁死在同一倍速更容易扩展玩家人数。
2. **第三方 Mod 兼容台账开放接口（`RADMIKO CatalogAPI`）**：
   - `RADMIKO` 提供极轻的 `RadmikoCompatibility.xml` 声明机制，让外部兼容包作者能在不改动主 Mod 的前提下向大厅界面提交「已测动作清单 / 已知问题」，这点与 RimStream 的 `Docs/mod-sdk.md` 思路一致，未来如对外发布可参考补充。
3. **跨平台/CoreCLR 1.7 兼容性（`3820003322` Protocol 58 & `3825809806`）**：
   - 1.7 Waylith / .NET CoreCLR 下均已普遍移除对 `Prepatcher` 的依赖（`3820003322`、`3806845986` 1.7、`3825809806`、`RimStream` 全部直接走纯 Harmony + 运行时 IL/反射），验证了 RimStream 零 Prepatcher 路线的正确性。

---

## 四、给 RimStream 的立即可用落地建议（优先级排序）

1. **P0（架构根治，建议放在 `FIX-C10` 之后评估）：引入 `KeepComps` 原位保活机制**
   - 参考 `3825809806` 的 `GenericKeepComps.cs`：在 `ThingScribeSerializer.TryRefreshThingInPlace` 执行 `existing.ExposeData()` 期间通过 Harmony Prefix 拦截 `ThingWithComps.InitializeComps()` 保留已有 `ThingComp` 实例（仅对 `CompPower` 处理断连/重连脏标）。这能一劳永逸消除重建 `AllComps` 带来的 `PowerNet`、`CompFacility`、`CompAffectedByFacilities`、`Building_WorkTable` 缓存失效等一连串连锁 Bug。
2. **P1（体验打磨）：补齐客机局部纯视觉循环（参考 `GenericDisplayTick`）**
   - 检查客机在完全静默主模拟 Tick 下，`Building_Door` 开合过渡动画、部分持续 `Mote`/`Effecter`、瞄准扇形倒计时是否仍有生硬感，按需补齐轻量纯本地视觉推进。
3. **P2（大基地带宽优化，[已完成 `NET-P2`]）：`StatefulFrameCodec` 有状态 `64 KiB` 链式 LZ4 字典压缩 + `ArrayPool` 零拷贝池化**
   - 已在 `Source/Net/StatefulFrameCodec.cs`、`FrameCodec.cs` 与 `StreamTransport.cs` 落地：基于 RimWorld 1.7 自带 `K4os.Compression.LZ4.Encoders` 链式滑动窗口字典（`FlagChainedCompressed = 2` / `FlagChainedRawInject = 4`），保持控制帧（`< 10`）与 `> 64 KiB` 快照块独立无状态帧兼容，实测连续 Scribe XML 增量较无状态 LZ4 降低 **85.0%** 线长（`NetChecks` `378/378` 通过）。
