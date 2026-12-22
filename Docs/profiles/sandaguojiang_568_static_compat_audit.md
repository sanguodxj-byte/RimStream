# 三哒锅酱 RimWorld 1.7（568 模组）单机与 RimStream 联机静态不兼容排查报告

> **文档性质**：基于固化 568 项基线快照的全量静态二进制、XML、Harmony 与源码级架构审查报告（零猜测、全实证）。
> **Phase 1A 处置策略（硬性口径）**：严格遵循 **「模组原生问题写入文档但是不处理，可以调整排序解决的调整排序」** —— **完整保留全部 568 / 568 模组（零删减、零改动第三方模组原件）**；所有第三方模组原生缺陷（`SP-P1-02`–`SP-P1-10`、`SP-P2-01`–`SP-P2-05`、`SP-P2-07`–`SP-P2-09`）仅透明建档记录、有意保持原样不改不动。Phase 1A 仅落地 **2 项纯加载排序修复**（`SP-P1-01`：`rimiris.rimiris.beta` 原 `[252]`→`[567]` 置底；`SP-P2-06`：`tw.tangs.retexture.structure` 原 `[324]`→`[094]` 置于 MO `[095]` 之前，`OrderViolations=0`、`InvariantViolations=0`、`ZhBeforeTarget=0`）并完成 **Host → Client `Config/Mod_*.xml` 全量同步对齐**（42 / 42 第三方模组配置 SHA-256 一致，保留 `Mod_RimStream_RimStreamMod.xml`、`Prefs.xml`、`KeyPrefs.xml`、`Knowledge.xml` 独立不动，用于消除 `handshake=defsDiff`）。全文 `[NNN]` 序号与校验指纹均已同步更新至 Phase 1A 最新 568 项排序。
> **配套文档**：[568 项固化快照说明](file:///D:/rimmod/RimStream/Docs/profiles/sandaguojiang_570_frozen/README.md) · [全量 568 项模组目录与健康巡检报告](file:///D:/rimmod/RimStream/Docs/profiles/sandaguojiang_modlist_catalog.md) · [需求拆解与对齐规范](file:///D:/rimmod/RimStream/Docs/profiles/sandaguojiang_modpack_spec_and_gap.md)

---

## 总览与排查口径

### 1. 基线配置与校验指纹

| 基线维度 | 实测值 / 校验指纹 |
| :--- | :--- |
| **固化配置快照** | [ModsConfig.xml](file:///D:/rimmod/RimStream/Docs/profiles/sandaguojiang_570_frozen/ModsConfig.xml)（与隔离运行环境 `.verify\host-runtime\Config\ModsConfig.xml` / `.verify\client-runtime\Config\ModsConfig.xml` 字节一致） |
| **`ModsConfig.xml` SHA-256** | `6686C53A07525A385F9ED310004148077FA7826A24C35A3A4C44E433D9AC8ADA`（Phase 1A 纯排序更新后；调序前扫描基线为 `C5AE714171843FD38D89B74F2E89D27F27290B9167D32B327DFF5F432424CA89`） |
| **激活模组总数** | **568 项**（`[000]`–`[567]`）：Official `6` + Local `3` + Steam Workshop `559` |
| **程序集分布** | 磁盘含 DLL 模组 **278 项**（1.7 实际加载激活 DLL 模组 **277 项** + 仅旧版 1.2–1.4 目录含 DLL、1.7 为纯 XML 的 `[225] mlie.cobblestonefloors` **1 项**）+ 纯 0-DLL 模组 **290 项** |
| **RimWorld 运行时** | RimWorld 1.7 Waylith（.NET 10 CoreCLR + Vulkan + `UnityStubs.dll`）；实时托管程序集版本 `1.7.5041 rev1065`（固化快照 `ModsConfig.xml` 记录 `<version>1.7.5028 rev893</version>`） |
| **`RimStream.dll` SHA-256** | **最终实机验收版（Iteration 3）**：`C538C7DE4951E7BCC7C21FDE69C7A10FF31E485EB2B2A675F51D263896B4070E`（工作区 == `Mods\RimStream`，`rimdeploy.py` 11/11 全量哈希一致、0 备份；原 Phase 1A 静态基线为 `73BC3F9979A799CB37AB1531225BAA18DC40B8A42F8B3EC0AE2201F9C7F7F910`，详见第四部分） |
| **实机主机基线** | `fp=B4484861716D` · `loadedSessionHash=471dee1bdc8209d0`；启动阶段 `launch.log`（L1–L3272）**0 ERROR / 0 FATAL / 148 基线 WARN**；开局建图至 Tick 0 全量日志 4,033 行仅 1 条原版 Ideology 非致命命名池回退（`NamerDeityChristian`），0 模组/RimStream 报错 |

### 2. 静态扫描范围与方法

1. **单机维度（全量 568 项模组）**：
   - **元数据与负载序**：逐项校验全部 568 项 `About.xml` SHA-256、`LoadFolders.xml` 1.7/1.6 实际激活路径、`<incompatibleWith>`、`<modDependencies>`、`<loadAfter>` 与 `<loadBefore>`。
   - **二进制与 Harmony 元数据扫描**：使用 `.NET` `System.Reflection.Metadata` 静态解析 277 个激活 DLL 模组的 **437 个标准 `Assemblies/*.dll`**（其中 **415 个非第三方重分发模组 DLL** 逐一对照 **240 个 RimWorld 1.7 运行时 DLL** 执行 `TypeRef`/`MemberRef` 签名验证），同时提取全部 **3,839 条属性 `[HarmonyPatch]`** 与 **286 处手动 `Harmony.Patch` 调用点**。
   - **XML 与视觉资产扫描**：遍历全部激活加载目录中的 **8,028 份 Def XML（54,808 项具体 Def）**、**1,278 份 Patch XML（6,562 条激活操作）** 及 **57,419 项贴图资源**，交叉比对 `launch.log` 实机告警。
2. **联机维度（RimStream 主机权威镜像世界架构）**：
   - **RimStream 源码全量盘点**：审计 `D:\rimmod\RimStream\Source\` 下全部同步、中继、隔离、兼容桥、视觉通道与 `MultiplayerApiShim` 源码及实机初始化日志（`launch.log` L569–L576、L4035–L4036）。
   - **全量 568 模组联机风险面扫描**：在 277 个激活 DLL 模组中共扫描 **451 个激活程序集**（即上述 437 个标准 `Assemblies/*.dll` 外加 `LunarLoader.dll` 动态加载的 **14 个 `Lunar/Components/*.dll`**，扫描错误 `0`），按 `M-A`（客机命令/UI 变更缺口）、`M-B`（客机 `OnGUI`/组件崩溃与配置分歧）、`M-C`（多地图/传送门/自定义大地图对象）、`M-D`（未镜像的客机状态与视觉引擎）、`M-E`（`0MultiplayerAPI` 集成与 `MPShim` 适配）、`M-F`（纯本地/零风险）六类对全部 568 项模组逐一分级，并对高风险类执行 C# 反编译实证。

### 3. 严重度分级标准（单机 vs 联机严格区分口径）

| 等级 | 第一部分：单机静态排查口径（按归并风险簇计数） | 第二部分：联机静态排查口径（按全量 568 模组逐一计数） |
| :---: | :--- | :--- |
| **P0** | 启动期必崩 / 阻断进图 / 必然损坏存档或导致大规模红字异常 | 客机/联机运行期**必崩、破坏共享静态 `DefDatabase` 或直接阻断联机会话**，必须禁用或严禁客机触碰 |
| **P1** | 明确静态缺陷、加载序破坏渲染管线、实机已报冲突、核心方法正面碰撞（多 `Transpiler` / `bool Prefix` 短路）或原版关键 Def 被静默劫持 | 客机操作**点击无效、状态立即回弹、触发小人克隆等数据异常，或存在显著画面/UI 不同步**，需明确由房主操作或补充 RimStream 通用桥接 |
| **P2** | 存在中危跨系统交互叠加、次级双 `Transpiler`、XML 覆写、贴图/遮罩瑕疵或键位/音效小冲突，不影响启动但需留意实机表现 | 已由 RimStream 通用层部分覆盖，但涉及**多地图/传送门全量重同步、复杂自定义窗口、本地热键或配置一致性**，需纳入双端实机重点验收 |
| **P3** | 静态扫描洁净通过、安全门控无激活断裂、无害预期覆盖或零碰撞集群 | **已由 RimStream 专属软桥接 / `MPShim` / 自动修复完整覆盖**，或属纯 XML / 贴图 / 汉化 / 客机本地只读无害模组 |

### 4. 执行仪表盘与风险总计数表

| 排查维度 | 统计口径 | **P0** | **P1** | **P2** | **P3** | 合计 | 核心结论摘要 |
| :--- | :--- | :---: | :---: | :---: | :---: | :---: | :--- |
| **第一部分：单机静态排查** | 跨 568 模组归并风险簇（Findings） | **0** | **10** | **9** | **3** | **22 项** | **0 启动阻断**；`SP-P1-01`（`[567]` RimIris 置底）与 `SP-P2-06`（`[094]` TangW 建筑前置）**已通过纯排序修复**；其余原生缺陷（含 `[278]` Compact Hediffs、5 处 LunarFramework 地图冲突与 `[141]`/`[186]`/`[030]`/`[120]`/`[046]` 等）按策略仅建档记录，完整保留 568/568 模组 |
| **第二部分：RimStream 联机排查** | 全量 568 模组逐一分级（详细条目 108 项） | **1** | **30** | **48** | **489** | **568 项** | **86.1%（489/568）联机安全或已覆盖**；唯一 **P0** 为 `[012]` Character Editor；**30 项 P1** 集中于直继承 `Verse.Gizmo`、`ARCH-U15`/`ARCH-U20b` 缺口（含 `[140]` 乘客弹射复制小人）与有状态 `Designator` |

> **联机主风险类别分布（全量 568 项）**：`M-A` 客机指令/UI 缺口 **54**（P0:1 / P1:25 / P2:24 / P3:4） · `M-B` 客机崩溃/配置分歧 **3**（P2:2 / P3:1） · `M-C` 多地图/大地图对象 **15**（P1:3 / P2:12） · `M-D` 未镜像状态/视觉 **15**（P1:2 / P2:9 / P3:4） · `M-E` `MP.API` 集成 **3**（P2:1 / P3:2，注：`[059]`/`[074]`/`[032]` 等主类归入 `M-A`/`M-D` 而以 `M-E` 为次类，共 6 项含 `MP.API`） · `M-F` 零风险/纯本地/纯资源 **478**（全为 P3）。

---

## 第一部分：单机模组间静态不兼容排查（568 项）

### 1.1 元数据、依赖与 1.6-on-1.7 程序集 `MemberRef` 静态体检

#### 1.1.1 元数据与负载序体检结果

全量 568 项模组元数据一致性极高：

| 检查指标 | 实测结果 | 说明 |
| :--- | :---: | :--- |
| 模组根目录缺失 / `About.xml` SHA-256 漂移 | **0 / 0** | 568/568 完整对齐冻结快照 `manifest.lock.json` |
| `<incompatibleWith>` 声明命中 | **0** | 无显式互不兼容模组组合 |
| `<modDependencies>` 缺失 / 顺序倒置 | **0 / 0** | 全部前置框架就位且顺序合规 |
| `<loadAfter>` / `<loadBefore>` 显式声明违规 | **0 / 0** | XML 元数据声明层零违规 |
| `LoadFolders.xml` 缺失子目录 | **1** | `[151] oels.nanamewalls`（WID `3543791340`）引用不存在子目录 `Test`，引擎自动跳过（无害，归入 `SP-P3-03`） |
| **运行期自检报告的隐藏负载序缺陷（`SP-P1-01`）** | **1 处（P1，✅ Phase 1A 已纯排序修复）** | 调序前 `rimiris.rimiris.beta`（WID `3796735623`）位于原 `[252]`、其后有 315 个模组；**Phase 1A 已将其移至全包最末尾 `[567]`（其后 0 个模组，`OrderViolations=0`）** |

- **`[SP-P1-01]` `[567] rimiris.rimiris.beta`（RimIris Beta，WID `3796735623`）加载位偏前（✅ Phase 1A 已通过纯排序修复）**：
  - **实证（调序前基线）**：调序前位于 `[252]`，`launch.log` L1976–L1980 输出 `WARN [RimIris] sits below us without declaring loadAfter RimIris: 'jintuzilamian.hairstyle.afuwomenshairstyles' (ours: 'rimiris.rimiris.beta')`。经反编译 `RimIris.LoadOrderCheck.Run` 实证，其遍历 `LoadedModManager.RunningModsListForReading` 中位于自身之后的**全部模组（含汉化包）**，只要任一后置模组未在 `About.xml` 声明 `loadAfter RimIris` 即告警；且 `RimIris` 仅含 1 项静态 `MainButtonDef`（0 动态 Def、0 `Patches/`、0 其余模组 XML 引用，自带 597 条独立 `RimIris_*` 前缀简中键），无任何本地化覆写或 `pigeaca.reefkin`（`[442]`）短哈希碰撞风险。同时 `RimIris.dll` 手动向 `Verse.SectionLayer_Terrain::Regenerate`（`RimIris.Watergen_Patch`）与 `Verse.SectionLayer_Things::Regenerate`（`RimIris.PlantWet_Things_Patch`）挂 Postfix，并引用 `Unity.Collections.NativeBitArray`（当前由 `[030]` 携带的 `Unity.Collections.dll` 提供）且自带重复 `0Harmony.dll v2.4.2.0`。
  - **处置结果（✅ 已落地）**：Phase 1A 已将 `rimiris.rimiris.beta` 由原 `[252]` 精准移至全包最末尾 **`[567]`**（置于全部汉化包 `[443..566]` 之后，`OrderViolations=0`、`InvariantViolations=0`、`ZhBeforeTarget=0`），彻底消除该加载序告警隐患。

#### 1.1.2 1.6-on-1.7 程序集来源与 `MemberRef` 二进制体检

在 277 个激活 DLL 模组中，按加载目录来源分布为：`native_1.7_folder` **151 项**、`common_or_root_1.7_supported` **40 项**、**回退/遗留 DLL 合计 86 项**（`fallback_1.6_folder` **76 项** + `common_or_root_legacy` **9 项** + `fallback_1.5_or_older_folder` **1 项**）。

对 415 个非重分发激活模组 DLL 对照 240 个 RimWorld 1.7.5041 Waylith 运行时程序集进行全量 `TypeRef`/`MemberRef` 校验后：**字段/方法类型签名不匹配为 `0`**，**86 个回退 DLL 模组中有 83 个（含 1.5 模组 `[430] 3hstltd.nohairchange` WID `3314697429` 的 `BDsNoHairChange.dll`）100% 洁净通过**（`SP-P3-01`）。仅检出以下 **3 处真实二进制 `MemberRef`/`TypeRef` 缺陷** 与 **1 处 Vulkan Shader 缺失**：

| 编号 | 级别 | 模组（`[序号]` / `packageId` / WID） | 程序集与精确缺失引用 / 缺陷位置 | 触发条件与影响 |
| :--- | :---: | :--- | :--- | :--- |
| **SP-P1-04** | **P1** | `[186] aoba.fortress.medieval`（Fortifications - Medieval，WID `2501486827`，1.6 回退） | `1.6/Assemblies/FortificationMedieval.dll` → `FortificationMedieval.ModExtension_ShootWithFleck.BurstFleck` 引用已删除字段 `Assembly-CSharp::Verse.TerrainDef.holdSnow (Boolean)`（RimWorld 1.7 已更名为 `Verse.TerrainDef.holdSnowOrSand`） | 1.6 版 `FT_Turrets.xml` 已不再挂载该扩展（仅遗留 1.5 XML 使用），故当前开火暂未崩；若被任何扩展挂载将立刻抛 `MissingFieldException` |
| **SP-P1-04** | **P1** | `[030] laayoune.author`（小登成长阶段更多选择，WID `3583066936`，1.6 回退） | 误打包 Unity 2022 引擎库 `1.6/Assemblies/Unity.Collections.dll`（452,096 B，344 types，`sha256=b1af8a6facb55c1a`），对 Waylith 1.7 `UnityStubs.dll` 存在 **11 处 Missing TypeRef**（`JobProducerTypeAttribute`、`JobsUtility+JobScheduleParameters`、`ScheduleMode`、`JobRanges`、`MovedFromAttribute`、`MonoPInvokeCallbackAttribute`、`CreatePropertyAttribute`、`NativeSliceUnsafeUtility` 等）及 **25 处 Missing MemberRef**（`UnsafeUtility.AddressOf` 等） | 污染 .NET 10 Waylith AppDomain；**重要连锁**：`[567] rimiris.rimiris.beta` 的 `RimIris.dll` 引用了 `Unity.Collections.NativeBitArray`（虽未触及 25 处缺失成员），若未来删除 `[030]` 需实测 `[567]` 启动兼容性 |
| **SP-P1-04** | **P1** | `[269] fly.vallhalla.hairs`（VA-11 Hall-A Hair Pack，WID `3534483447`） | 误打包 Unity 引擎模块 `Assemblies/UnityEngine.TextRenderingModule.dll`（37,568 B，17 types，`sha256=b63769ad71c7fc79`） | 发型包不应携带 Unity 引擎模块，存在污染 AppDomain 风险 |
| **SP-P2-03** | **P2** | `[032] adaptive.storage.framework`（Adaptive Storage Framework，WID `3033901359`，1.6 回退） | `1.6/Assemblies/AdaptiveStorageFramework.dll` → `AdaptiveStorage.Fishery.FunctionPointers.Equals+Methods.Label` 引用 .NET Framework/Mono 私有字段 `System.Reflection.Emit.Label.label`（.NET 10 CoreCLR `System.Private.CoreLib` 已更名为 `m_label`） | 经全量 IL 调用链核查，当前 DLL 内有 **0 处直接调用**，属 Fishery 反射表中的潜伏分支，暂不崩但应在升级 1.7 版后消除 |
| **SP-P2-04** | **P2** | `[124] rka.ratkinalchemy`（Ratkin Alchemy+，WID `3811315616`，1.6 回退） | AssetBundle `rka_shaders` 中 4 个自定义 Shader（`RatkinAlchemy/BlueMotion`、`GhostFade`、`GhostTrail`、`RKA_SwordSlash`）缺失 Waylith 1.7 Vulkan SPIR-V 变体（`launch.log` L1826/1847/1868/1889） | 不崩溃，但技能拖尾、剑气斩击与残影特效全部退化为引擎默认着色器，可能出现硬边/白块 |

#### 1.1.3 重复与过期核心依赖 DLL 打包隐患（`SP-P1-05`）

静态扫描检出 **7 组重复/越权打包的激活 DLL**，其中两处核心框架存在真实字节与类型数漂移：

| DLL 名称 | 版本漂移 | 携带模组清单（`[序号]` `packageId` · 字节数 / 类型数 / SHA-256 前缀） | 风险说明 |
| :--- | :---: | :--- | :--- |
| **`AlienRace.dll`** | **是（过期副本）** | `[031] erdelf.humanoidalienraces`（427,008 B / 329 types / `4da18e87`）vs **`[120] bbb.ratkinweapon.morefailure`**（420,864 B / 330 types / `9b5dc059`） | 附属武器包误打包过期 HAR 本体，顺序倒置或二次解析易触发类型漂移 |
| **`Axolotl.FactionExpand.dll`** | **是（过期副本）** | `[045] hentailoliteam.axolotl.factionexpand`（141,824 B / 148 types / `bbc327b6`）vs **`[046] fxz.moelotlzombie.update`**（`1.6/Mods/MoelotlCrimson/Assemblies/`，137,728 B / 143 types / `612e02c0`，少 5 个类型） | 静态层面导致 `Pawn::Kill`、`Faction::CommFloatMenuOption`、`Faction::TryOpenComms`、`ExecutionUtility::ExecutionInt` 出现重复 `[HarmonyPatch]` 声明，可能引发死亡转化双重触发 |
| `NewRatkin.dll` | 否（3 份同哈希） | `[054] solaris.ratkinracemod`、`[120] bbb.ratkinweapon.morefailure`、`[121] fxz.ratkinfaction`（均 309,760 B / 323 types / `d808ea4a`） | 同体三份加载入 `ModContentPack.loadedAssemblies`，增加冗余登记与补丁重入隐患 |
| `ThingColor.dll` | 否（2 份同哈希） | `[131] bigt.houseignivar`、`[133] joeownage.medievaloverhaul.arcanearchaeologists`（均 9,216 B / `d61f08b0`） | 两者均声明 `ApparelGraphicRecordGetter::TryGetGraphicApparel` 的 `bool Prefix` |
| `0Harmony.dll` | **是（5 个版本共 11 份）** | 除 `[000] brrainz.harmony`（v3.0.0.0）外，另有 **10 个模组**自带：`[011]` HugsLib (v1.2.0.1)、`[031]` HAR (v2.4.3.0)、`[112]` Dragons Descent、`[120]` Ratkin Weapons+ (v3.0.0.0)、`[121]` Ratkin Faction+ (v3.0.0.0)、`[224]` Dub's Paint Shop (v3.0.0.0)、`[567]` RimIris (v2.4.2.0)、`[273]` Show Storage On Building (v2.3.3.0)、`[279]` Dubs Mint Minimap (v3.0.0.0)、`[439]` Smart Farming (v2.3.3.0) | 必须确保 `[000] brrainz.harmony` 始终位于最前（当前满足） |
| `Unity.Collections.dll` / `UnityEngine.TextRenderingModule.dll` | **是（误打包引擎库）** | `[030] laayoune.author` / `[269] fly.vallhalla.hairs` | 见上节 `SP-P1-04` |

---

### 1.2 Harmony 补丁碰撞热点分析

全量扫描共识别 **3,839 条属性 `[HarmonyPatch]`** 与 **286 处手动 `Harmony.Patch` 调用点**：
- **0 处激活期断裂补丁**：全部属性补丁中仅 10 处目标类型未在当前包加载，经 IL 逐一验证全部带安全门控（`[061]` WaterFreezes x2、`[114]` WhatTheHack/LordToil x2、`[115]` DualWield x2 具备 `[HarmonyPrepare]`；`[061]` AsAboveSoBelow x2、`[151]` NoCrowdedContextMenu/VVRace x2 通过 `PatchCategory`/`CreateClassProcessor` 门控，归入 `SP-P3-02`）。
- **核心碰撞规模**：**486 个**跨多模组共享目标方法、**16 个**多 `Transpiler` 叠加目标（15 项属性扫描 + 1 项手动补丁实机确证）、**174 个**含 `bool Prefix` 碰撞目标、**90 个** ≥4 模组高扇入目标。

#### 1.2.1 全部 16 处多 `Transpiler` 叠加热点表

| # | 目标方法 | 涉及模组 / Transpiler / `bool Prefix` | 叠加的 `Transpiler` 模组（及优先级） | 关联风险项与冲突焦点 |
| :-: | :--- | :---: | :--- | :--- |
| 1 | `RimWorld.ApparelGraphicRecordGetter::TryGetGraphicApparel` | 11（含手动共 12） / **3** / 5 | `[034]` VEF、`[092]` VFE-M2、`[095]` MO | **`SP-P1-07`**：外加 `[107]`(prio=800)/`[313]`(prio=600)/`[131]`/`[133]`/`[137]` 5 个 `bool Prefix` 与 `[426]` 手动 Postfix，异星种族穿护甲易跳过贴图回退 |
| 2 | `Verse.PawnRenderUtility::DrawEquipmentAndApparelExtras` | 10 / **2** / 7 | `[097]` RimFantasy、`[115]` Yayo Animation | **`SP-P1-06`**：叠加 7 模组 `bool Prefix`（`[046]` prio=40000、`[092]` prio=800、`[059]` prio=600、`[054]`、`[120]`、`[142]`、`[284]`） |
| 3 | `Verse.PawnRenderer::ParallelGetPreRenderResults` | 11（实机 13 Prefix + 2 Transpiler） / **2** / 0 | `[031]` HAR（`PostureTranspiler` 手动）、`[115]` Yayo Animation | **`SP-P1-06`**：外加 `[117]` LaborMotion x6、`[036]` FA、`[114]` Giddy-Up、`[145]` MeleeAnim 等，实机被 `[MeleeAnim]` 点名 |
| 4 | `RimWorld.StorytellerUtility::DefaultThreatPointsNow` | 4 / **3** / 0 | `[026]` Unlimited Threat Scale、`[027]` Elite Raid Plus、`[028]` Visible Raid Points | **`SP-P1-08`**：三重修改 10,000 点数上限常量，易致显示点数与压缩后袭击点数脱节 |
| 5 | `RimWorld.IncidentWorker_Raid::TryGenerateRaidInfo` | 4 / **2** / 0 | `[027]` Elite Raid Plus、`[114]` Giddy-Up 2 | **`SP-P1-08`**：高财富骑乘袭击点数与坐骑生成逻辑串行改写 |
| 6 | `RimWorld.MechClusterGenerator::GenerateClusterSketch` | 2 / **2** / 0 | `[027]` Elite Raid Plus、`[028]` Visible Raid Points | **`SP-P1-08`**：机械簇点数上限双 Transpiler |
| 7 | `RimWorld.GlobalControls::TemperatureString` | 2 / **2** / 0 | `[079]` VPE（`Priority.Last` / `-2147483648`）、`[097]` RimFantasy（`Priority.Last` / `-2147483648`） | **`SP-P2-01` / `SP-P2-02`**：双方同设极端 `Priority.Last` 争抢温度显示 IL |
| 8 | `Verse.SectionLayer_Terrain::Regenerate` | 2（+`[567]` 手动 Postfix） / **2** / 0 | `[061]` NANAME Floors、`[062]` Neat Edges | **`SP-P2-01` / `SP-P1-01`**：斜边地板与地形边沿淡出网格双改写，后接 `[567]` RimIris 水体 Postfix |
| 9 | `RimWorld.FishingUtility::GetCatchesFor` | 2 / **2** / 0 | `[072]` Vanilla Fishing Expanded、`[422]` Fishing Spots and Angler Kits | **`SP-P2-01`**：钓鱼捕获表与稀有倍率双改写 |
| 10 | `RimWorld.PregnancyUtility::ApplyBirthOutcome` | 3 / **2** / 1 | `[046]` Rigor Mortis、`[050]` Ariandel Library | **`SP-P2-01`**：外加 `[059]` Fortified `bool Prefix`，分娩产出逻辑串联 |
| 11 | `RimWorld.Planet.SettlementDefeatUtility::CheckDefeated` | 2 / **2** / 0 | `[059]` Fortified、`[066]` Simple Warrants | **`SP-P2-01`**：据点战败判定双改写 |
| 12 | `RimWorld.ITab_Pawn_Gear::TryDrawOverallArmor` | 2 / **2** / 0 | `[034]` VEF、`[107]` ISEKAI Armory（`prio=0`） | **`SP-P2-01` / `SP-P2-02`**：装备页总护甲 UI 面板双改写 |
| 13 | `Verse.Thing::SpawnSetup` | 4 / **2** / 0 | `[034]` VEF (`PipeSystem.dll`)、`[112]` Dragons Descent | **`SP-P2-01`**：物品生成初始化双改写 |
| 14 | `Verse.SectionLayer_LightingOverlay::GenerateLightingOverlay` | 2 / **2** / 0 | `[034]` VEF、`[091]` ReBuild: Doors and Corners | **`SP-P2-01`**：光照遮罩网格双改写 |
| 15 | `RimWorld.CharacterCardUtility::DoTopStack` | 2 / **2** / 0 | `[013]` RimTalk、`[046]` Rigor Mortis | **`SP-P2-01`**：角色卡顶部按钮栏双改写 |
| 16 | `Verse.DebugWindowsOpener::DrawButtons` | 3 / **3** / 0 | `[011]` HugsLib、`[034]` VEF、`[088]` Tabula Rasa | **`SP-P2-01`**：仅开发者模式顶栏调试按钮，普通游玩无影响 |

#### 1.2.2 高危 `bool Prefix` 短路碰撞专题

1. **`[SP-P1-02]` 健康面板三方法正面冲突（`[049]` vs `[278]`）**：
   - `[049] andromeda.nicehealthtab`（1.7 原生，WID `3328729902`）与 `[278] petetimessix.compacthediffs`（1.6 遗留，WID `2031734067`）均整页接管原版健康面板：在 `RimWorld.HealthCardUtility::DrawPawnHealthCard` 上 `[049]` 以 `bool Prefix` 短路原方法并压死 `[278]` 的 `Transpiler`（同点还挂有 `[048]` Postfix）；一旦回退至 `RimWorld.HealthCardUtility::DrawHediffRow`，`[278]` 的 `HealthCardUtility_DrawHediffRow_DestructivePrefix` 又会以 `bool Prefix` 短路 `[034]` VEF 基因栏与 `[353]` Outland - Genetics（WID `2910172297`）的健康行绘制；且双方还在 `RimWorld.ITab_Pawn_Health::.ctor` 叠加 Postfix（`[049]` 显式声明 `[HarmonyPriority(200)]`）。经反编译验证，两者补丁执行序由 Harmony 补丁类型与显式优先级决定，纯加载排序无法消除碰撞。**策略记录**：属第三方原生设计重叠，按「仅建档不删改」原则完整保留两者，实机仅需留意健康面板行显示。
2. **`[SP-P1-03]` LunarFramework 实机确证 5 处地图生成/科技锁破坏性 `bool Prefix` 冲突（`launch.log` L2030–L2131）**：
   - `[008] m00nl1ght.worldtechlevel`（WID `3414187030`）vs `[168] owlchemist.midsaversaver`（WID `3261311100`）：`MidsaverSaver.Patch_GenStep_ScatterLumpsMineable::Prefix` 挂于 `RimWorld.GenStep_ScatterLumpsMineable::ChooseThingDef()`（L2030）。
   - `[008]` World Tech Level vs `[040] hailuan.customquestframework`（WID `2978572782`）：`QuestEditor_Library.Patch_ExtraGenStepDefs::postfix`（实为 `bool Prefix`）挂于 `Verse.MapGenerator::GenerateContentsIntoMap(...)`（L2055）。
   - `[008]` World Tech Level vs `[140] rku.ratkinunderground`（WID `3613814532`）：`RatkinUnderground.MapGenerator_GenerateContentsIntoMap_Patch::Prefix` 挂于同一 `Verse.MapGenerator::GenerateContentsIntoMap(...)`（L2080；与 `[040]` 双 `bool Prefix` 无优先级协调）。
   - `[017] m00nl1ght.mappreview`（WID `2800857642`）vs `[040]` Custom Quest Framework：`QuestEditor_Library.Patch_MapGenerate::prefix` 挂于 `Verse.MapGenerator::GenerateMap(...)`（L2106）。
   - `[150] m00nl1ght.geologicallandforms`（WID `2773943594`，联动 `[368] m00nl1ght.geologicallandforms.biometransitions`）vs `[040]` Custom Quest Framework：`QuestEditor_Library.Patch_CQFEcologyBiomes::Prefix` 挂于 `Verse.Map::get_Biomes()`（L2129）。
   - **风险**：任一 `bool Prefix` 返回 `false` 可导致任务地图/地下地图绕过中世纪科技锁刷出超时代矿石、或使地图预览与实际地貌不一致。
3. **`[SP-P1-06]` 战斗渲染风暴（武器手部 + 60 处近战动画告警）**：
   - `Verse.PawnRenderUtility::DrawEquipmentAiming` 上挂载 13 Prefix（含 5 `bool Prefix`）+ `[117] local.labormotion`（WID `3833680066`）的 `local.labormotion.hands::CaptureNative` Transpiler（prio=400），实机触发 `[116] mlie.showmeyourhands`（WID `2475965842`）告警（`launch.log` L3258–L3259）；`[145] co.uk.epicguru.meleeanimation`（WID `2944488802`）实机点名 60 处潜在冲突（`launch.log` L2185–L2315），集中于 `DrawEquipmentAiming`、`ParallelGetPreRenderResults`、`Verb_MeleeAttack::TryCastShot`（`[145]` prio=800 Prefix + `[117]` Transpiler & 2 Prefix + `[358]`/`[054]`/`[127]`/`[111]`/`[103]`）与 `PawnRenderer::RenderPawnAt`。
4. **`[SP-P1-09]` 全包最高扇入方法 `Verse.Pawn::Kill`（25 模组 / 48 补丁）**：
   - 7 个模组挂载 `bool Prefix`：`[137]` Mia（`ProtectAnimeNpc` prio=800 & `Patch_PawnKill`）、`[045]`/`[046]` `Axolotl.FactionExpand`（prio=700，且被 `[046]` 重复打包）、`[046]` RigorMortis（`QuestKill_Patch` & `Kill_Patch`）、`[034]` VEF、`[050]` AriandelLibrary、`[079]` VPE、`[127]` ISEKAI（`Patch_Undying_CheatDeath`），外加 `[042]` Non uno Pinata 的 Transpiler。上游免死/保护 Prefix 拦死（返回 `false`）后会跳过下游低优先级 Prefix，但下游 20 余个 Postfix（`[127]`/`[128]`/`[136]` 击杀经验、`[066]` 悬赏结算、`[284]` 教育等）仍会执行，若未严格校验 `pawn.Dead` 则会引发免死刷经验、悬赏误判完成或装备重复掉落。
5. **`[SP-P2-08]` 其余 7 条高频核心玩法 `bool Prefix` 链**：`MentalStateHandler::TryStartMentalState`（8 模组 / 6 `bool Prefix`）、`Pawn_HealthTracker::AddHediff`（5 模组 / 3 `bool Prefix`）、`Pawn_HealthTracker::PreApplyDamage`（4 模组 / 3 `bool Prefix`）、`Thing::TakeDamage`（11 模组 / 16 补丁 / 3 `bool Prefix` 含 `[137]` prio=800）、`Verb_LaunchProjectile::TryCastShot`（`[053]` Yayo's Combat 3 `bool Prefix` + `[034]`/`[097]`/`[136]`）、`CaravanEnterMapUtility::Enter`（`[040]`/`[140]` 3 `bool Prefix` + `[114]` Transpiler + `[358]`）、`JobDriver_Wait::CheckForAutoAttack`（`[034]` Transpiler + `[099]` Milira / `[102]` Kiiro `bool Prefix` + `[101]`/`[375]`）。

#### 1.2.3 全包 Top 15 高扇入核心方法热点表

| 排名 | 目标方法 | 模组数 | 补丁总数 | `bool Prefix` 模组数 | `Transpiler` 模组数 | 代表参与模组（`[序号]` `packageId`） |
| :-: | :--- | :---: | :---: | :---: | :---: | :--- |
| 1 | `Verse.Pawn::Kill` | **25** | 48 | **7** | 1 | `[034]` VEF, `[042]` NonUnoPinata, `[045]`/`[046]` MoeLotl, `[079]` VPE, `[127]` ISEKAI, `[137]` Mia |
| 2 | `Verse.Pawn::GetGizmos` | **21** | 26 | 0 | 0 | `[013]` RimTalk, `[034]` VEF, `[044]` RunAndGun, `[060]` ManaOdyssey, `[127]` ISEKAI, `[136]`/`[138]` |
| 3 | `Verse.PawnGenerator::GeneratePawn` | **14** | 23 | 0 | 0 | `[035]` MoeLotl, `[050]` Ariandel, `[059]` Fortified, `[088]` TabulaRasa, `[099]` Milira, `[103]` MiliraMedieval |
| 4 | `Verse.Profile.MemoryUtility::ClearAllMapsAndWorld` | **13** | 16 | 0 | 0 | `[010]` Bubbles, `[034]` VEF, `[043]` Romance, `[048]` MintMenus, `[052]` Achtung, `[074]` DBH |
| 5 | `RimWorld.PlaySettings::DoPlaySettingsGlobalControls` | **13** | 13 | 0 | 0 | `[010]` Bubbles, `[013]` RimTalk, `[033]` BamStructure, `[035]` MoeLotl, `[062]` NeatEdges, `[068]` UniversalBlueprints |
| 6 | `Verse.GenRecipe::MakeRecipeProducts` | **12** | 14 | 0 | 1 | `[034]` VEF, `[065]` OA, `[070]` VTE, `[082]` VCE, `[092]` VFE-M2, `[095]` MO |
| 7 | `RimWorld.ApparelGraphicRecordGetter::TryGetGraphicApparel` | **11**（含手动 12） | 13 | **5** | **3** | `[034]` VEF, `[092]` VFE-M2, `[095]` MO, `[107]` ISEKAI Armory, `[131]`/`[133]` ThingColor, `[313]` UAT |
| 8 | `Verse.Thing::TakeDamage` | **11** | 16 | **3** | 0 | `[034]` VEF, `[053]` YayoCombat3, `[059]` Fortified, `[088]` TabulaRasa, `[127]` ISEKAI, `[137]` Mia |
| 9 | `Verse.PawnRenderUtility::DrawEquipmentAndApparelExtras` | **10** | 15 | **7** | **2** | `[046]` RigorMortis, `[054]` Ratkin, `[059]` Fortified, `[092]` VFE-M2, `[097]` RimFantasy, `[115]` YayoAni |
| 10 | `Verse.Pawn::SpawnSetup` | **10** | 13 | 0 | 0 | `[034]` VEF, `[050]` Ariandel, `[070]` VTE, `[079]` VPE, `[097]` RimFantasy, `[106]` BWM |
| 11 | `Verse.Game::FinalizeInit` | **10** | 10 | 0 | 0 | `[011]` HugsLib, `[052]` Achtung, `[113]` SearchAndDestroy, `[126]` RimHUD, `[127]`/`[128]` ISEKAI |
| 12 | `Verse.AI.MentalStateHandler::TryStartMentalState` | **8** | 9 | **6** | 0 | `[013]` RimTalk, `[044]` RunAndGun, `[046]` RigorMortis, `[050]` Ariandel, `[070]` VTE, `[092]` VFE-M2 |
| 13 | `Verse.BackCompatibility::GetBackCompatibleType` | **8** | 9 | **5** | 0 | `[032]` ASF, `[034]` VEF, `[059]` Fortified, `[060]` ManaOdyssey, `[062]` NeatEdges, `[074]` DBH |
| 14 | `Verse.BackCompatibility::BackCompatibleDefName` | **8** | 8 | **2** | 0 | `[034]` VEF, `[059]` Fortified, `[060]` ManaOdyssey, `[074]` DBH, `[107]` ISEKAI Armory, `[136]` IsekaiCreatures |
| 15 | `Verse.PawnRenderer::ParallelGetPreRenderResults` | **8**（含手动 11） | 14 | 0 | **1**（含手动 **2**） | `[031]` HAR（手动）, `[034]` VEF, `[059]` Fortified, `[114]` Giddy-Up 2, `[115]` YayoAni, `[117]` LaborMotion |

---

### 1.3 XML Def 重名与破坏性 Patch（Replace / Remove）冲突排查

全量激活 XML 扫描共解析 **8,028 份 Def XML（54,808 项具体 Def）** 与 **1,278 份 Patch XML（6,562 条激活操作）**，**XML 解析错误为 `0`**；检出 **194 项跨模组重名具体 Def**、**13 项跨模组重名 `Abstract`/`Name` 属性**、**45 处破坏性 XPath 碰撞**（含 7 处先 Remove 后触碰同路径，0 处祖先节点 Remove 冲突）以及 **86 处 ≥3 模组高扇入 XPath**。

#### 1.3.1 高危原始 Def 静默覆盖清单（`SP-P1-10`、`SP-P2-03`、`SP-P2-05`、`SP-P2-09`）

| 级别 | 关联项 | 冲突 Def 类型与名称 | 原定义方 → 后加载覆盖方 | 精确文件与实证影响 |
| :---: | :---: | :--- | :--- | :--- |
| **P1** | `SP-P1-10` | `GenStepDef:OutpostPower`（及 `SitePartDef` `Name="Outpost"`） | `[002] ludeon.rimworld` → **`[141] ancot.kiirostoryeventsexpanded`**（WID `3036480100`） | `[141]` 在 `Defs/Sites/Parts/Kiiro_SiteThreat.xml` 定义同名 `OutpostPower`，却把 `<linkWithSite>` 从原版 `Outpost` 改为 `Kiiro_Outpost`（`order` 401→451），导致**所有原版敌方前哨据点静默丢失供电生成步骤**！ |
| **P1** | `SP-P1-10` | **18 项**原版 Anomaly `ResearchProjectDef`（`BioferriteShaping`、`BioferriteHarvesting`、`BioferriteGenerator`、`AtmosphericHeater` 等） | `[006] ludeon.rimworld.anomaly` → **`[385] shuimohexian.medievalanomalytweak`**（WID `3387270759`） | `[385]` 在 `Defs/ResearchProjectDefs/ResearchProjects_Anomaly.xml` 直接用 `<Defs>` 整块覆盖原版科技，清零前置模组（如 `[008]` World Tech Level）的 XML Patch 修饰 |
| **P2** | `SP-P2-05` | **62 项** `KCSG.SymbolDef`（61 项 MO + 1 项 Roxmont `DankPyon_Grill_Steel_North`） | `[095]` MO / `[096]` House Roxmont → **`[172] accurex.medievalempireoverhaul`**（1.6 回退，WID `2646321064`） | `[172]` 在 `Defs/CustomGenDef/Accurex_Settlement_Symbols.xml` 以 1.6 原始 Def 覆盖 1.7 原生 MO 的 61 个据点家具符号，可能造成帝国/贵族据点朝向偏差 |
| **P2** | `SP-P2-05` | **13 项** `ThingSetMakerDef`（`MapGen_AbandonedColonyStockpile`、`Reward_AncientSafe`、`MapGen_FleshSackLoot` 等） | `[002]`/`[004]`/`[006]`/`[007]` 官方 → **`[247] frozensnowfox.betterexplorationloot`**（WID `3526957922`） | 原始 `<Defs>` 整块覆写探索战利品表，清零前置中世纪 XML 过滤（仍需依赖 `[008]` 运行时过滤兜底） |
| **P2** | `SP-P2-03` | `ThingDef:DankPyon_TableMarket_Bread` | `[095] dankpyon.medieval.overhaul` → **`[130] eeg.moxasf`**（WID `3425601715`） | `[130]` 在 `Defs/Buildings_Storage.xml` 将其覆写为 5×3 的 `DankPyon_TableMarketASF` 存储摊位 |
| **P2** | `SP-P2-05` | `ThingDef:HotTub`（及 `Name="DubsHotTubBase"`） | `[074] dubwise.dubsbadhygiene` → **`[204] gerrymon.medievaldbh`**（WID `3510803927`） | 原始 `<Defs>` 整块覆写并移除 4 工业零部件造价，抹除其他前置对 `HotTub` 的 Patch |
| **P2** | `SP-P2-05` | `Name="CastleWall"`（`XmlInheritance` 重名） | `[186] aoba.fortress.medieval`（`FT_CastleWall`）↔ `[402] kongkim.medievalwalls`（`KK_MedievalWall`） | 两者均在具体 `ThingDef` 上声明 `Name="CastleWall"`，跨模组引用将以后加载 `[402]` 为准 |
| **P2** | `SP-P2-09` | 4 处非等价 Def 覆写：`BodyPartGroupDef:Tail`、`DragonianCulture`/`Dragonian_PlayerFaction`、`Ratkin_Explorer`/`Ratkin_Wanderer`、`VFEArch_CobblestoneFloorMarble` | `[035]`→`[095]`、`[076]`→`[143]`、`[054]`→`[387]`、`[073]`→`[095]` | 局部排序、文化/派系、背景或石板地覆写，属轻度内容覆写 |
| **P3** | `SP-P3-03` | 66 项 `FacialAnimation.*` + 共享社区 Def（`VanillaExpanded`、`Accessories`、`VFEC_OuterShell`、`CutoutSkinOverlay` 等） | `[036]`/`[108]`/`[109]`/`[110]`/`[195]`/`[312]` 等 | 核查为无害空标记 `ShapeDef` 及 `[109]` 按设计覆写 `[036]` |

> **全部 13 项跨模组 `Abstract`/`Name` 重名说明**：除上述 `Outpost`（`[002]`/`[141]`）、`DubsHotTubBase`（`[074]`/`[204]`）、`CastleWall`（`[186]`/`[402]`）外，其余 10 项为 `Arrow`（`DamageDef`，`[002]`/`[120]`）、`BaseDroneKind`（`PawnKindDef`，`[007]`/`[146]`）、`BaseIncendiaryProjectile`（`ThingDef`，`[002]`/`[131]`）、`FleckPsycastAreaEffect`（`[002]`/`[112]`）、`Horse`（`[002]`/`[132]`）、`LongJump`（`[005]`/`[353]`）、`ShockWaveLight`（`[054]`/`[120]`）以及 `MUS_ArtableBedBase`/`MUS_BedBase`/`MUS_BedWithQualityBase`（同作者 `[170]`/`[211]`）。

#### 1.3.2 45 处破坏性 XML Patch（Replace / Remove）碰撞归类表

| 冲突簇 | 碰撞条数 | 涉及 XPath 与操作 | 碰撞模组（先 → 后覆盖方） | 门控与风险评估 |
| :--- | :---: | :--- | :--- | :--- |
| **餐点重绘叠加** | **14** | `MealSimple`/`MealFine*`/`MealLavish*`/`MealNutrientPaste`/`MealSurvivalPack` 的 `texPath` 与 `graphicClass`（双 Replace） | `[154] jelheb.rusticmealretexture` → `[339] tw.tangs.retexture.foods` | 双方对原版餐点无条件 Replace，后置 `[339]` 堂丸覆盖原版餐点，而 `[154]` 仍保留对 VCE / VCE-Stews / Biotech / Odyssey 扩展餐点的质朴木盘覆盖（`SP-P2-07`，保留原样） |
| **奇幻药剂重命名** | **7** | `MechSerumHealer`/`AdministerMechSerumHealer`/`MechSerumResurrector` 的 `label`/`description`/`jobString`（双 Replace） | `[176] botchjob.medievalfantasyquestrewards` → `[177] joedaly.medmeds.mo` | 双方无条件 Replace，`[177]` 覆盖 `[176]` 命名（`SP-P2-07`） |
| **中世纪贵族商队** | **6** | `FactionDef[@Name="DankPyon_NobleHouseFactionBase"]` 的 `caravan`/`visitor`/`baseTraderKinds`（双 Replace + 双 Remove + Add） | `[101]` MO QoL Fixes → `[172]` MO:Royalty（后接 `[352]` 无条件 Add） | 有条件门控；后加载 `[172]` 覆盖 `[101]` 商队表（`SP-P2-05`） |
| **酿造台 & 发酵桶** | **6** | `ThingDef[Brewery]` 4 项（`texPath`/`costStuffCount`/`stuffCategories`/`constructEffect`）+ `ThingDef[FermentingBarrel]` 2 项（`costList`/`constructEffect`） | `[071]` Processor Framework / `[085]` Gloomy Furniture → `[095]` MO | `[095]` 覆盖造价与贴图；`FermentingBarrel/constructEffect` 存在无条件 Remove（`SP-P2-05`） |
| **科技坐标与重叠名** | **5** | `ComplexFurniture` 3 项（`tab`/`researchViewX`/`researchViewY`）；`VFEM2_Alchemy`/`DankPyon_Apiary` 2 项（`label`） | `[095]` MO → `[213]` VFE / `[349]` Overlap Remover | 可能引起科技树节点坐标偏移（`SP-P2-05`） |
| **贵族房间要求** | **2** | 卧室 `Dresser` 要求（`[034]`→`[095]`）；骑士王座室 `Column` 要求（`[065]`→`[394]`） | `[034]`→`[095]`；`[065]`→`[394]` | 以后加载定义为准 |
| **课桌/穿梭机外观文本** | **2** | `ThingDef[SchoolDesk]/graphicData/texPath`（`[284]`→`[334]`）；`ThingDef[Shuttle]/description`（`[007]`→`[327]`） | `[284]`→`[334]`；`[007]`→`[327]` | 无条件 Replace，后加载生效（`SP-P2-07`） |
| **无害保护/等值碰撞** | **3** | `CompStatEntrySchoolDesk`/`CompInspectStringBlackboard` 双 Remove（`[034]` vs `[284]`，已带 `<success>Always</success>`）；`RKBasePawnKind/useFactionXenotypes` 双 Replace（`[055]` vs `[144]`，均写 `true`） | `[034]`/`[284]`；`[055]`/`[144]` | 完全无害（`SP-P3-03`） |

---

### 1.4 跨系统机制冲突、视觉贴图覆盖与单机全量风险总表

#### 1.4.1 五大跨系统交互集群矩阵

| 系统集群 | 风险评级 | 内部 Harmony 碰撞目标数 | 关联风险项 | 核心交互结论 |
| :--- | :---: | :---: | :--- | :--- |
| **战斗与动画集群**（Yayo's Combat 3 / Melee Animation / Simple Sidearms / RunAndGun / Giddy-Up 2 / Search and Destroy / Show Me Your Hands / Yayo Animation / LaborMotion） | **P1** | 30 | `SP-P1-06`, `SP-P1-08`, `SP-P2-08` | `[116]` 实机告警 `[117]` `DrawEquipmentAiming` Transpiler；`[145]` 报 60 处潜在冲突；`DrawEquipmentAndApparelExtras` 与 `ParallelGetPreRenderResults` 双 Transpiler；`[053]` 与 `[097]`/`[127]` 在射击/受伤交汇；`[114]` 与 `[027]` 在骑乘袭击双 Transpiler、与 `[358]` 在远行进图交汇 |
| **世界生成与中世纪科技锁集群**（WTL / VFE-M2 / MO / Overlap Remover / VEE / Ocean Overhaul / Dusk Wood / Geological Landforms / Biome Transitions / Map Designer） | **P1** | 8 | `SP-P1-03`, `SP-P1-10`, `SP-P2-05`, `SP-P3-03` | LunarFramework 实机确证 5 处地图/科技锁碰撞；XML 层 `[141]` 劫持 `OutpostPower`、`[385]` 覆写 18 项 Anomaly 科技、`[172]` 覆写 62 项 KCSG、`[247]` 覆写 13 项战利品表；`[343]`/`[442]`/`[397]`/`[158]`/`[368]` 自身静态干净 |
| **种族、渲染与 FA 集群**（HAR / FA / Ratkin / MoeLotl / Milira / Kiiro / Dragonian / Yuran / AB Head Apparel Tweaker / UAT / RimIris） | **P1** | 49 | `SP-P1-01`, `SP-P1-05`, `SP-P1-06`, `SP-P1-07`, `SP-P2-04`, `SP-P2-07`, `SP-P3-03` | `[567]` 负载序偏前；`[120]`/`[046]` 打包过期 `AlienRace.dll`/`Axolotl.FactionExpand.dll`；`[194]`（5 手动 Transpiler）与 `[313]` 重叠调整头饰；`[124]` 4 个 Shader 缺 Vulkan 变体；66 项 FA 重名 Def 无害 |
| **工作、UI 与存储集群**（Allow Tool / Smart Farming / Smarter Deconstruction / ASF×6 / RimHUD / RPG Style Inventory / Nice Health Tab / Compact Hediffs） | **P1** | 22 | `SP-P1-02`, `SP-P2-03`, `SP-P2-05`, `SP-P3-03` | `[049]` 与 `[278]` 在健康面板三方法正面冲突（移除 `[278]`）；`[032]` 含 `.NET 10` Fishery 潜伏字段断链；`[130]` 覆写 MO 面包摊；`[126]` 与 `[067]` 无直接冲突；`[375]`/`[439]`/`[432]`/`[018]` 内部兼容良好 |
| **四大魔法与 RPG 集群**（VPE / MANA ODYSSEY / ISEKAI RPG 系列 / RimFantasy） | **P2** | 26 | `SP-P1-07`, `SP-P1-09`, `SP-P2-01`, `SP-P2-02` | `[060]` 与 `[079]` 在 `Hediff_Psylink::TryGiveAbilityOfLevel` 双 `bool Prefix`；`[079]` 与 `[097]` 同设 `Priority.Last` 争 `TemperatureString`；`[107]` 与 `[034]` 在护甲显示双 Transpiler；5 模组共挤 `Pawn::GetGizmos` 与 `Pawn::Kill` |

#### 1.4.2 视觉贴图覆盖与遮罩不匹配（`SP-P2-06`、`SP-P2-07`）

- **`[SP-P2-06]` `TableButcher` 漫反射与遮罩尺寸不匹配（实机 8 条图集剔除告警 — ✅ Phase 1A 已通过纯排序修复）**：调序前 `[094] tw.tangs.retexture.structure`（原 `[324]`，WID `3168625192`，纯贴图包、0 DLL/Def/Patch）排在 `[095] dankpyon.medieval.overhaul`（原 `[094]`，WID `3219596926`）之后，以 298×128 漫反射覆写 MO 屠宰桌却未提供对应 `*m.png` 遮罩，导致引擎混用 MO 的 672×288 遮罩并报 8 条图集剔除告警。**Phase 1A 已将 `tw.tangs.retexture.structure` 前移至 `[094]`（仍位于 `[091]` ReBuild 之后、紧邻 `[095]` MO 之前）**，令 MO 的 672×288 完整漫反射+遮罩成套生效并同步保护 `[176]` 中世纪望远镜，其余 156+ 项堂丸建筑贴图完整保留。
- **`[SP-P2-07]` 大规模同品类贴图覆写（全包 75 对模组间覆写、1,452 项被覆写贴图、405 项三方以上覆写，0 处音效覆写）**：

| 排名 | 被覆盖模组（`[序号]` `packageId`） | 最终生效覆盖方（`[序号]` `packageId`） | 覆盖贴图数 | 典型影响与评估 |
| :-: | :--- | :--- | :---: | :--- |
| 1 | `[054] solaris.ratkinracemod` | `[389] yg.ratkinhd17`（Ratkin Texture Upgrade 1.7 Patch） | **357** | 鼠族高清重绘 1.7 补丁覆盖原鼠族基础贴图（预期） |
| 2 | `[388] momanacha.ratkintextureupgrade` | `[389] yg.ratkinhd17` | **336** | 1.7 补丁覆盖旧版鼠族高清包（预期；另 `[388]` 覆盖 `[108]` 鼠耳 11 张） |
| 3 | `[341] hourai.vanillahairsretex.1.6` | `[374] unagi.hairs.b.zibunyou`（UNAGI Vanilla Hairs） | **183** | 同品类原版发型重绘互相覆写（`[341]` 另覆盖 `[193]` VHE 28 张），可按审美精简 |
| 4 | `[398] tw.tangs.retexture.apparel` | `[407] unagi.apparel.b.zibunyou`（UNAGI Vanilla Apparel） | **150** | 同品类原版服饰重绘互相覆写（后又被 `[410]` 覆写披风/兜帽 12+4+16 张） |
| 5 | `[120] bbb.ratkinweapon.morefailure` | `[388] momanacha.ratkintextureupgrade` | **124** | 鼠族武器高清覆写（预期） |
| 6 | `[102] ancot.kiirorace` | `[318] rh.kiiroraceretexture` | **121** | 绮罗种族重绘覆写（预期） |
| 7 | `[191] momanacha.ratkinapparelexpanded1.6fix` | `[388] momanacha.ratkintextureupgrade` | **65** | 鼠族服装高清覆写（预期） |
| 8 | `[074] dubwise.dubsbadhygiene` | `[204] gerrymon.medievaldbh` | **63** | 卫生模组中世纪化覆写（预期） |
| 9 | `[176] botchjob.medievalfantasyquestrewards` | `[413] serek.fantasyquestrewardsretextured` | **60** | 任务奖励重绘覆写（`[176]` 文本另被 `[177]` 覆盖 7 处） |
| 10 | `[419] aoba.tent` | `[420] sirvan.tentsretexture` | **48** | 帐篷重绘覆写（预期） |
| 11–15 | `[090]`→`[091]`(29)、`[193]`→`[341]`(28)、`[094]`→`[095]`(24，Phase 1A 调序后由 MO 成套覆盖以消除 `TableButcher` 遮罩错配)、`[095]`→`[321]`(21)、`[316]`→`[407]`(21) | 多重中世纪/建筑/服饰重绘叠层 | 21–29 | 另 `[154]` Rustic Meal Retexture 原版餐点被 `[339]` TangW Foods 覆盖，但仍保留对 VCE/Stews/Biotech/Odyssey 餐点生效（保留原样） |

#### 1.4.3 第一部分单机静态风险全量总表（P0: 0 | P1: 10 | P2: 9 | P3: 3）

| 编号 | 级别 | 类别 | 核心涉及模组（`[序号]` `packageId` / WID） | 问题机理与关键证据 | 建议处置 |
| :--- | :---: | :--- | :--- | :--- | :--- |
| **SP-P1-01** | **P1** | 渲染管线负载序 | `[567] rimiris.rimiris.beta` (`3796735623`)（原 `[252]`） | 调序前位于中段，实机 `launch.log` L1976 报渲染管线顺序警告；另依赖 `[030]` 提供的 `NativeBitArray` | **✅ Phase 1A 已通过纯排序修复**：移至最末尾 `[567]`（`OrderViolations=0`） |
| **SP-P1-02** | **P1** | UI Harmony 正面碰撞 | `[049] andromeda.nicehealthtab` (`3328729902`) vs `[278] petetimessix.compacthediffs` (`2031734067`)（波及 `[034]`/`[048]`/`[353]`） | `DrawPawnHealthCard` / `DrawHediffRow` / `ITab_Pawn_Health..ctor` 三方法正面碰撞（`bool Prefix` + `DestructivePrefix`），排序无法消除 | **📝 原生问题建档不处理**（完整保留 568 模组，实机留意健康面板） |
| **SP-P1-03** | **P1** | 世界生成/科技锁冲突 | `[008]`/`[017]`/`[150]`/`[368]` vs `[040]`/`[140]`/`[168]` | LunarFramework 实机检出 5 处破坏性 `bool Prefix` 冲突（`launch.log` L2030–L2131） | 建图与进任务图复核矿脉/地貌与科技锁一致性 |
| **SP-P1-04** | **P1** | 1.7 二进制 `MemberRef` 缺陷 | `[186] aoba.fortress.medieval` (`2501486827`)、`[030] laayoune.author` (`3583066936`)、`[269] fly.vallhalla.hairs` (`3534483447`) | `[186]` 缺 `TerrainDef.holdSnow`；`[030]` 误打包 `Unity.Collections.dll`（11 Missing TypeRef / 25 Missing MemberRef）；`[269]` 误打包 `UnityEngine.TextRenderingModule.dll` | 勿启用 `[186]` 旧扩展；关注作者清理 `[030]`/`[269]` 引擎库（删 `[030]` 需测 `[567]`） |
| **SP-P1-05** | **P1** | 过期/重复核心 DLL | `[031]` vs `[120]`；`[045]` vs `[046]`；`[054]`/`[120]`/`[121]`；`[131]`/`[133]`；`[000]` + 10 份 `0Harmony.dll` | `[120]` 打包过期 `AlienRace.dll`；`[046]` 打包过期 `Axolotl.FactionExpand.dll`（少 5 类型，重复 `Pawn::Kill` 补丁）；`NewRatkin.dll` 三份加载 | 严格维持核心框架在前；反馈作者清理打包冗余 DLL |
| **SP-P1-06** | **P1** | 战斗/动画碰撞风暴 | `[116]`/`[117]`/`[145]`/`[115]`/`[031]`/`[036]`/`[114]`/`[097]`/`[092]`/`[046]`/`[054]`/`[059]`/`[358]`/`[053]` | `DrawEquipmentAiming` 实机触发 ShowMeYourHands 告警（L3258）；`MeleeAnim` 报 60 处潜在冲突；2 个核心渲染方法双 Transpiler | 实机战斗抽检手部握持与近战动作，异常时可按需关闭 `[117]` 手部或 `[145]` 冲突项 |
| **SP-P1-07** | **P1** | 服饰渲染多 Transpiler | `[034]`/`[092]`/`[095]`/`[107]`/`[131]`/`[133]`/`[137]`/`[194]`/`[313]`/`[426]` 等 | `TryGetGraphicApparel` 3 Transpiler + 5 `bool Prefix`；`[194]`（5 手动 Transpiler）与 `[313]` 重叠调头饰 | 避免在 `[194]` 与 `[313]` 中对同一头饰重复设规则 |
| **SP-P1-08** | **P1** | 袭击点数多 Transpiler | `[026]`/`[027]`/`[028]`/`[114]`/`[066]`/`[137]` | `DefaultThreatPointsNow` 三重 Transpiler；`TryGenerateRaidInfo` 与 `GenerateClusterSketch` 双重 Transpiler | 勿在 `[026]` 与 `[027]` 重复开上限突破开关，实机测高点数袭击 |
| **SP-P1-09** | **P1** | 超高扇入死亡链 | `Verse.Pawn::Kill`（25 模组 / 48 补丁，7 `bool Prefix` + 1 Transpiler） | 免死/保护 Prefix（`[137]`/`[045]`/`[046]`/`[079]`/`[127]` 等）短路时，下游击杀 XP/悬赏 Postfix 存在误结算风险 | 关注 Boss/免死角色击杀经验与悬赏结算，尤防 `[046]` 双重触发 |
| **SP-P1-10** | **P1** | XML 原始 Def 劫持 | `[141] ancot.kiirostoryeventsexpanded` (`3036480100`)、`[385] shuimohexian.medievalanomalytweak` (`3387270759`) | `[141]` 覆写原版 `GenStepDef:OutpostPower` 并改绑 `Kiiro_Outpost`；`[385]` 原始重写 18 项原版 Anomaly 科技 | 反馈 `[141]` 重命名 `Kiiro_OutpostPower`；核查 `[385]` 中世纪异象科技树 |
| **SP-P2-01** | **P2** | 次级多 Transpiler | `[079]`/`[097]`、`[061]`/`[062]`、`[072]`/`[422]`、`[046]`/`[050]`/`[059]`、`[066]`、`[034]`/`[107]`/`[112]`/`[091]`、`[013]`、`[011]`/`[088]` | 其余 10 处多 Transpiler（含 `TemperatureString` 双 `Priority.Last`、`SectionLayer_Terrain` 双 Transpiler 等） | 实机抽检斜边地板、钓鱼倍率、护甲页、室温显示与角色卡顶栏 |
| **SP-P2-02** | **P2** | 四大魔法/RPG 叠加 | `[060]`/`[079]`/`[097]`/`[107]`/`[127]`/`[128]`/`[133]`/`[136]`/`[138]`/`[174]` | `TryGiveAbilityOfLevel` 双 `bool Prefix`、温度与远程攻击交汇、底栏 Gizmo 拥挤与数值膨胀 | `[060]` 设置勿开互斥 VPE 接管项，保持 CE 面板补丁启用 |
| **SP-P2-03** | **P2** | ASF 存储潜伏断链与覆写 | `[032]` + 7 项配套存储模组（`[063]`/`[078]`/`[130]`/`[271]`/`[272]`/`[273]`/`[342]`）与 `[095]` | `[032]` 潜伏引用 `.NET` 旧字段 `Label.label`（0 直接调用）；`[130]` 覆写 MO `DankPyon_TableMarket_Bread` | 跟踪 `[032]` 1.7 更新，确认面包集市摊位显示正常 |
| **SP-P2-04** | **P2** | Vulkan Shader 缺失 | `[124] rka.ratkinalchemy` (`3811315616`) | `rka_shaders` 4 个 Shader 缺 Vulkan SPIR-V 变体（`launch.log` L1826–L1889），退化默认着色 | 等待作者发布含 Vulkan 变体的 1.7 AssetBundle |
| **SP-P2-05** | **P2** | 中世纪大包 XML 碰撞 | `[095]`/`[096]`/`[172]`/`[101]`/`[092]`/`[349]`/`[071]`/`[085]`/`[213]`/`[247]`/`[186]`/`[402]`/`[074]`/`[204]`/`[352]` | 62 项 KCSG 重名、13 项战利品表覆写、6 处贵族商队碰撞、酿造/发酵/科技坐标冲突、`CastleWall` 重名、`HotTub` 覆写 | 依赖 `[008]` 兜底探索箱；排查据点家具朝向与科技坐标 |
| **SP-P2-06** | **P2** | 遮罩尺寸不匹配 | `[094]` TangW 建筑（`3168625192`，原 `[324]`）vs `[095]` MO（原 `[094]`） | 调序前 `TableButcher` 298×128 漫反射混用 MO 672×288 遮罩，实机报 8 条图集告警 | **✅ Phase 1A 已通过纯排序修复**：`[094]` 前置于 `[095]` MO 之前（保留 `[091]` ReBuild 之后） |
| **SP-P2-07** | **P2** | 贴图/主题叠加覆盖 | `[154]`/`[339]`、`[341]`/`[374]`、`[398]`/`[407]`/`[410]`、`[176]`/`[177]`/`[413]`、`[388]`/`[389]`/`[108]`、`[284]`/`[334]`、`[327]` | 75 对模组间贴图覆写（1,452 项被覆写，405 项三方+）；`[154]` 原版餐点被 `[339]` 覆盖但仍覆盖 VCE/Stews/Biotech/Odyssey 餐点 | **📝 原生叠加建档不处理**（完整保留 568 模组） |
| **SP-P2-08** | **P2** | 高频核心玩法短路链 | `[044]`/`[046]`/`[050]`/`[053]`/`[070]`/`[092]`/`[097]`/`[098]`/`[099]`/`[101]`/`[102]`/`[114]`/`[127]`/`[136]`/`[137]`/`[140]`/`[358]`/`[375]` 等 | 精神崩溃/加 Hediff/受伤/远程射击/远行进图/自动索敌 7 条 `bool Prefix` 链 | 实机战斗与远行重点抽查弹药、骑乘进图与征召索敌 |
| **SP-P2-09** | **P2** | 键位/音效/窗墙小瑕疵 | `[054]`/`[122]`/`[140]`/`[068]`/`[085]`/`[035]`/`[095]`/`[076]`/`[143]`/`[387]`/`[073]` | `I` 键（`RK_OpenInfoCard`/`Misc9`/`UB_ImportPrefab`）与 `Alt` 键冲突；`[122]` 缺 5 音效、`[140]` 缺 1 音效；`RGK_window` 窗墙提示；4 处非等价 Def 覆写 | 游戏设置重绑 `I` 与 `Alt` 热键；其余影响轻微 |
| **SP-P3-01** | **P3** | 1.6 回退 DLL 洁净通过 | 83/86 回退 DLL 模组（含 `[430]`）、`[225]` 1.7 纯 XML | 100% 通过 1.7 元数据与类型签名校验，仅产生版本黄标 | 无需处理 |
| **SP-P3-02** | **P3** | 门控可选 Harmony 补丁 | `[061]`/`[114]`/`[115]`/`[151]` | 10 处未加载目标类型均带 `[HarmonyPrepare]` 或选择性门控，0 激活断裂 | 无需处理 |
| **SP-P3-03** | **P3** | 无害覆盖与洁净集群 | FA 6 模组、`[034]`×`[284]`、`[055]`×`[144]`、`[397]`/`[442]`/`[158]`/`[343]`/`[368]`/`[018]`/`[432]`、`[151]`、`[145]` | 共享空标记 `ShapeDef`、带 `<success>Always</success>` 补丁、等值 Replace、无高危冲突集群 | 无需处理 |

---

## 第二部分：联机模组间静态不兼容排查（RimStream 主机权威镜像架构）

### 2.1 RimStream 既有通用同步与专属软桥接覆盖盘点

#### 2.1.1 架构纠偏：主机权威镜像世界 ≠ Zetrith 锁步联机（`rwmt.Multiplayer`）

评估 568 模组的联机兼容性前，**必须纠正“把 Zetrith 锁步联机经验套用到 RimStream”的常见误区**：

| 维度 | Zetrith 锁步架构（`rwmt.Multiplayer`） | RimStream 主机权威镜像架构（本项目实际架构） | 对 568 模组兼容性的决定性差异 |
| :--- | :--- | :--- | :--- |
| **仿真 Tick 执行端** | 所有客户端严格同步运行完整 `TickManager` 仿真与 RNG | **100% 仅在房主（Host）执行仿真 Tick、AI、RNG、故事叙述者与组件逻辑**；客机（Mirror Client）在 `Priority.First` 阻断 `TickManagerUpdate`/`DoSingleTick`（[MirrorClientPatches.cs](file:///D:/rimmod/RimStream/Source/Core/MirrorClientPatches.cs#L36-L41)） | **纯后端 AI/RNG/事件/战利品模组（如 `[355]` Loot Boxes、`[239]` Alpha Random、`[432]` Smarter Deconstruction、`[037]` IdeoTickOpt）在 RimStream 下天生 100% 联机安全**，无需任何随机数同步补丁！ |
| **`MP.enabled` / `0MultiplayerAPI`** | 依赖 `MP.enabled == true`、`SyncWorker` 与全方法确定性重放 | `MultiplayerApiShim`（`ARCH-U12`）**刻意保持 `MP.enabled = false` 与 `MP.IsInMultiplayer = false`**，仅自动桥接可线缆编码、≤8 参数的 `void [SyncMethod]`（[MultiplayerApiShim.cs](file:///D:/rimmod/RimStream/Source/Commands/MultiplayerApiShim.cs#L14-L140)） | 标称“支持 Multiplayer”并不自动保证客机全功能可用（如 `[059]` Fortified 依赖 `MP.RegisterSyncWorker` 的 `SubTurret` 会被 `MPShim` 跳过）；反之无 `MP.API` 的模组只要走标准 `Command`/`Designator`/`ITab` 即可被 RimStream 通用层自动接管 |
| **真正的高危故障面** | RNG 失步导致 Desync 断链 | **① 客机自定义 UI/Gizmo/Designator 绕过通用中继导致“点击无效/回弹”或副作用失真；② 客机不跑 Tick 导致无 `ExposeData()` 的纯内存视觉/管网组件画面停滞；③ 运行时动态创建/篡改 `DefDatabase` 导致 `handshake=defsDiff` 或缺失 Def** | 排查重心应精准聚焦于 `M-A`（客机操作漏斗缺口）、`M-B`（未熔断 `OnGUI` 与配置分歧）、`M-C`（多地图重同步与自定义大地图窗口）与 `M-D`（无状态视觉/管网组件） |

#### 2.1.2 RimStream 既有 8 大通用同步层盘点（对任意模组自动生效）

| 通用层编号 | 机制名称 | RimStream 核心源码位置 | 对 568 模组的实际通用覆盖范围 |
| :--- | :--- | :--- | :--- |
| **SIM-LOCKDOWN** | 客机仿真封锁与非核心组件 3 错熔断 | [MirrorClientPatches.cs](file:///D:/rimmod/RimStream/Source/Core/MirrorClientPatches.cs#L36-L66), [L278-L293](file:///D:/rimmod/RimStream/Source/Core/MirrorClientPatches.cs#L278-L293), [L306-L400](file:///D:/rimmod/RimStream/Source/Core/MirrorClientPatches.cs#L306-L400) | 封锁客机 `TickManager`、`FactionGenerator.CreateFactionAndAddToManager`、`WorldPawns.RemoveAndDiscardPawnViaGC`、`QuestManager.Remove`、`Autosaver.DoAutosave` 及本地 `Pawn_JobTracker`；将非核心 `Game/Map/WorldComponentUpdate` 置于连续 3 次异常熔断保护内（**缺口**：`ComponentOnGUI` 尚未包裹熔断） |
| **DESIGNATOR-GUARD** | 1.6 造价提示 Transpiler 自动修复与 OOM 脱选 | [MirrorDesignatorGuard.cs](file:///D:/rimmod/RimStream/Source/Core/MirrorDesignatorGuard.cs#L20-L97) | `Priority.Last` 的 `RepairCostText` 自动修复 1.6 硬编码局部变量索引造价提示（精准覆盖 `[273]` `ShowStorageOnBuilding.dll` 的 `Ldloc_S 9` OOM 风险）；`DesignationManagerOnGUI` 遇 OOM 或 2 次异常自动取消工具选中 |
| **FOUR-FUNNELS** | 四大通用意图漏斗（FloatMenu / Command / Designator / OrderedJob） | [UniversalIntentPatches.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalIntentPatches.cs#L723-L1340), [NativeUniversalExecutors.cs](file:///D:/rimmod/RimStream/Source/Commands/NativeUniversalExecutors.cs#L696-L835), [MirrorCommandPatches.cs](file:///D:/rimmod/RimStream/Source/Commands/MirrorCommandPatches.cs) | 自动拦截 `FloatMenuMakerMap`/`FloatMenuOption.Chosen`（`FloatMenuInvoke`）、全部 `Command` 子类 `ProcessInput` 与 `Gizmo.RightClickFloatMenuOptions`（`GizmoInvoke`）、全部 `Designator` 子类 `DesignateSingleCell/MultiCell/Thing`（`DesignatorInvoke`，含 `ARCH-U18b` 蓝图沙盒展开与 `ARCH-U19` `CompColorable` 染色捕获）以及 `Pawn_JobTracker.TryTakeOrderedJob` |
| **SLIDER-ITAB-TABLE-FILTER** | 通用滑块 / ITab / 人员表 / 过滤器 / 容器与传送门中继 | [UniversalGizmoSliderSync.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalGizmoSliderSync.cs), [GenericITabCompSync.cs](file:///D:/rimmod/RimStream/Source/Commands/GenericITabCompSync.cs), [UniversalPawnTableSync.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalPawnTableSync.cs), [UniversalFilterRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalFilterRelay.cs), [ContainerFishingPortalSync.cs](file:///D:/rimmod/RimStream/Source/Commands/ContainerFishingPortalSync.cs) | 自动同步所有 `Gizmo_Slider` 子类；对非排除 `ITab` 的 `ThingComp`/`Hediff`/`Zone` 做顶层 Scribe XML 差分；同步 `PawnColumnWorker_Checkbox`、双参 `SetValue` 及非核心 `DoCell` 点击；同步 `ThingFilterUI` 编辑、`ITab_ContentsBase.OnDropThing` 与 `Dialog_EnterPortal.TryAccept` |
| **CARGO-DIALOG-SIDEEFFECT** | 通用载货（`ARCH-U9`）、配置窗差分（`ARCH-U8/U11/U15/U17/U20a`）与窗口副作用中继（`ARCH-U20b`） | [UniversalTransferableRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalTransferableRelay.cs#L85-L150), [UniversalConfigDialogRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalConfigDialogRelay.cs#L784-L860), [UniversalWindowSideEffectRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalWindowSideEffectRelay.cs#L361-L468), [L600-L980](file:///D:/rimmod/RimStream/Source/Commands/UniversalWindowSideEffectRelay.cs#L600-L980) | `ARCH-U9` 自动挂钩持单一 `Thing`/`ThingComp` + `List<TransferableOneWay>` + 无参 `Accept`/`Confirm` 的载货窗；`ARCH-U15/U17/U20a` 在关窗时按四步互斥分支差分绑定对象（唯一 `Pawn` 的外观+非核心 `ThingComp`/`Hediff`、唯一 `ThingWithComps`、唯一 `WorldObject`，或全局 `ExposeData` 组件+科技+派系）；`ARCH-U20b` 拦截非核心 `Window.InnerWindowOnGUI` 内的 `IncidentWorker.TryExecute`、`DropPodUtility.DropThingsNear`、`GenSpawn.Spawn`、`TradeUtility.LaunchThingsOfType` |
| **TRADE-CARAVAN-WORLD** | 交易、远行队、动态多地图与世界事件同步 | [TradeSync.cs](file:///D:/rimmod/RimStream/Source/Commands/TradeSync.cs#L62-L350), [ColonyDialogAndCaravanSync.cs](file:///D:/rimmod/RimStream/Source/Commands/ColonyDialogAndCaravanSync.cs#L320-L520), [ColonyStateSync.cs](file:///D:/rimmod/RimStream/Source/Commands/ColonyStateSync.cs#L162-L246), [RemotePromptBridge.cs](file:///D:/rimmod/RimStream/Source/Commands/RemotePromptBridge.cs), [WorldEventSync.cs](file:///D:/rimmod/RimStream/Source/Sync/WorldEventSync.cs), [MirrorSyncPatches.cs](file:///D:/rimmod/RimStream/Source/Sync/MirrorSyncPatches.cs#L694-L707) | 房主原子隔离交易（含 `Dialog_Trade` 与 `[286]` `Window_DynamicTrade`，限定 `Pawn`/`PassingShip`/`Settlement`）；`Dialog_FormCaravan` 组队/重组/拆分；囚犯交互模式、信件/任务/树状对话/成长时刻；`RemotePromptBridge` 反向代理房主弹窗；`Game.AddMap` 触发全量快照重同步、`Game.DeinitAndRemoveMap` 广播卸图 |
| **MOD-COMPONENTS-AND-VISUALS** | 1.5s 组件 Scribe 脉冲、`MapVisualRegistry`、`MapDrawRelay` 与动画驱动 | [HostSyncPublisher.cs](file:///D:/rimmod/RimStream/Source/Sync/HostSyncPublisher.cs#L2425-L2439), [L2750-L2826](file:///D:/rimmod/RimStream/Source/Sync/HostSyncPublisher.cs#L2750-L2826), [MapVisualRegistry.cs](file:///D:/rimmod/RimStream/Source/Sync/MapVisualRegistry.cs), [MapDrawRelay.cs](file:///D:/rimmod/RimStream/Source/Sync/MapDrawRelay.cs), [ClientAnimationDriver.cs](file:///D:/rimmod/RimStream/Source/Sync/ClientAnimationDriver.cs) | 每 `1500ms` 脉冲同步重写了 `ExposeData()` 的非核心 `Game/World/MapComponent`（单批上限 12、切片预算 1.0ms）；`MapVisualRegistry` 镜像已注册地图 VFX 通道；`MapDrawRelay` 仅观测 `MapComponentUpdate`/`MapComponentDraw` 内的 `Graphics.DrawMeshCore`；`ClientAnimationDriver` 标准化行走周期 |
| **MPSHIM** | `ARCH-U12` `0MultiplayerAPI` 通用反射桥 | [MultiplayerApiShim.cs](file:///D:/rimmod/RimStream/Source/Commands/MultiplayerApiShim.cs#L14-L140) | 在 568 包实机激活 **80 sync methods / 0 sync fields**（覆盖 `[032]`/`[052]`/`[059]`/`[074]`/`[434]`），同时保持 `MP.enabled = false` |

#### 2.1.3 当前 568 模组包中已激活的专属软桥接、视觉通道与特判保护（`launch.log` L569–L576 实证）

| 已激活机制 | 源码位置 | 覆盖的 568 包内模组（`[序号]` `packageId` / WID） | 实机日志证据 |
| :--- | :--- | :--- | :--- |
| **`VanillaExpandedCompatBridge`（VEF.Abilities，3 hooks）** | [VanillaExpandedCompatBridge.cs](file:///D:/rimmod/RimStream/Source/Commands/VanillaExpandedCompatBridge.cs#L64-L206) | `[034] oskarpotocki.vanillafactionsexpanded.core` (`2023507013`) 及下游技能模组 | `launch.log` L573 |
| **`VanillaExpandedCompatBridge`（PipeSystem.Window_Overclock，1 hook）** | [VanillaExpandedCompatBridge.cs](file:///D:/rimmod/RimStream/Source/Commands/VanillaExpandedCompatBridge.cs#L211-L270) | `[034]` VEF（`PipeSystem.dll` 建筑超频弹窗） | `launch.log` L574 |
| **`VanillaExpandedCompatBridge`（VPE，8 hooks）** | [VanillaExpandedCompatBridge.cs](file:///D:/rimmod/RimStream/Source/Commands/VanillaExpandedCompatBridge.cs#L275-L325) | `[079] vanillaexpanded.vpsycastse` (`2842502659`) | `launch.log` L575 |
| **`RimTalkCompatBridge`（9 hooks + 无 Key 客机同步通道）** | [RimTalkCompatBridge.cs](file:///D:/rimmod/RimStream/Source/Commands/RimTalkCompatBridge.cs#L53-L364) | `[013] cj.rimtalk` (`3551203752`)、`[014] saltgin.rimtalkeventmemory` (`3612632140`)、`[209] neachi.rimtalkdialoguepatch` (`3631632728`)、`[010] jaxe.bubbles` (`1516158345`) | `launch.log` L576 |
| **`MapVisualRegistry`（3 条专属地图 VFX 通道）** | [ModCompatRelayBridge.cs](file:///D:/rimmod/RimStream/Source/Commands/ModCompatRelayBridge.cs#L76-L78) | `[060]` `ManaOdyssey.Vfx.MapComponent_Vfx`、`[136]` `IsekaiCreatures.Vfx.IsekaiVfxRenderer`、`[127]` `IsekaiLeveling.Effects.AuraPressureFxManager` | `launch.log` L570–L572 |
| **`TradeSync` 显式识别 `Window_DynamicTrade`** | [TradeSync.cs](file:///D:/rimmod/RimStream/Source/Commands/TradeSync.cs#L62-L70) | `[286] zeracronius.dynamictradeinterface` (`3020706506`) | 静态与运行期生效 |
| **`MirrorDesignatorGuard` 自动修复 1.6 造价 Transpiler** | [MirrorDesignatorGuard.cs](file:///D:/rimmod/RimStream/Source/Core/MirrorDesignatorGuard.cs#L31-L61) | `[273] ordpus.showstorageonbuilding` (`2655611522`) | 静态与运行期生效 |

> **附注**：[ModCompatRelayBridge.cs](file:///D:/rimmod/RimStream/Source/Commands/ModCompatRelayBridge.cs#L74-L81) 内置的另外 5 座桥接（Vehicle Framework / GiantCreatureFramework / NivarianStarryRoad / CharacterStudio / Fluffy WorkTab）因本 568 包未安装对应模组而处于安全休眠态。
> **实机握手警示（`launch.log` L4035–L4036）**：实机观察到尽管双端 `ModsConfig.xml` 字节一致，Peer-1 握手仍曾报告 `handshake=defsDiff (missingMods=0, entries=0)`——直接印证了启动期基于模组设置修改 Def 的模组（`[029]` XML Extensions、`[008]` World Tech Level、`[027]` Elite Raid Plus、`[313]` Universal Apparel Tweaker）在开服前**必须强制同步双端 `Config/Mod_*.xml` 配置文件**。

#### 2.1.4 RimStream 架构级 9 类结构性未自动覆盖边界（`GAP-01`–`GAP-09`）

| 缺口编号 | 类别 | 核心结构限制（精确源码锚点） | 典型触发表现 |
| :--- | :---: | :--- | :--- |
| **GAP-01** | `M-A` | 直接继承 `Verse.Gizmo`（既非 `Command` 也非 `Gizmo_Slider`）的自定义底栏组件绕过 [UniversalIntentPatches.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalIntentPatches.cs) 与 [UniversalGizmoSliderSync.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalGizmoSliderSync.cs) | 在 `GizmoOnGUI` 内点击按钮/滑条仅本地改动，下一次主机同步立即回弹 |
| **GAP-02** | `M-A` | 有状态 `Command` 在 `GizmoOnGUI` 捕获子控件点击态后再走 `ProcessInput`（`GizmoInvoke` 仅传类型/标签/索引，主机重建干净实例丢失点击态） | 客机点击副手栏（`[358]` `Gizmo_SidearmsList`）全部静默无响应 |
| **GAP-03** | `M-A` | 含运行期构造参数的瞬态 `Designator`（`ResolveDesignator` 无法实例化）、依赖自定义静态/实例字段的 `Designator`、漏出 `IsExpandableBlueprintDesignator` 白名单的蓝图/规划工具、纯本地选区工具被误劫持至主机，以及绕过 `DesignateSingleCell/MultiCell` 的工具（[UniversalIntentPatches.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalIntentPatches.cs#L723-L878), [L1033-L1078](file:///D:/rimmod/RimStream/Source/Commands/UniversalIntentPatches.cs#L1033-L1078)；[NativeUniversalExecutors.cs](file:///D:/rimmod/RimStream/Source/Commands/NativeUniversalExecutors.cs#L696-L830)） | 客机框选/吸管/批量规划/自动屋檐/指定搬运失效或主机抛 `InvalidOperationException` |
| **GAP-04** | `M-A` | `UniversalConfigDialogRelay`（`ARCH-U15/U17`）在 [L810-L858](file:///D:/rimmod/RimStream/Source/Commands/UniversalConfigDialogRelay.cs#L810-L858) 四步互斥早退：持唯一绑定 `Pawn` 的弹窗于 L825 提前返回，**不再快照全局 `GameComponent`**；且不差分原版 `Pawn.story.traits`/`genes`/`skills` 与多小人窗 | `[060]` `Window_Spellforge` 扣除法术点却丢掉铭刻法术；特性/基因/多小人招募窗变更回弹 |
| **GAP-05** | `M-A` | `UniversalWindowSideEffectRelay`（`ARCH-U20b`，[L361-L468](file:///D:/rimmod/RimStream/Source/Commands/UniversalWindowSideEffectRelay.cs#L361-L468), [L652-L980](file:///D:/rimmod/RimStream/Source/Commands/UniversalWindowSideEffectRelay.cs#L652-L980)）仅拦截 4 个方法，不拦截 `Thing.Destroy`、`AddHediff`、`SetFaction`、`WorldObjectsHolder.Add`、`CreateFactionAndAddToManager`、`PawnGenerator.GeneratePawn`、`DropThingGroupsNear`；且对“先移除容器再 `GenSpawn.Spawn` 既有小人”执行 `ReassignFreshHostThingIds` 会**在房主端复制出克隆小人** | **`[140]` `Dialog_ManagePassengers` 客机弹射乘客触发小人复制 Bug**；其余非拦截弹窗直接失效 |
| **GAP-06** | `M-A`/`M-C` | `ARCH-U9`（[UniversalTransferableRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalTransferableRelay.cs#L105-L108)）跳过 `WorldObject` 载货窗；[TradeSync.cs](file:///D:/rimmod/RimStream/Source/Commands/TradeSync.cs#L62-L70), [L137-L164](file:///D:/rimmod/RimStream/Source/Commands/TradeSync.cs#L137-L164) 与 [ColonyDialogAndCaravanSync.cs](file:///D:/rimmod/RimStream/Source/Commands/ColonyDialogAndCaravanSync.cs#L320-L354) 仅覆盖原版交易与远行队类型 | `Outposts` 物资收发、中世纪易物 `Dialog_Barter`、鼠族无线电交易、水下远行队组队绕过同步 |
| **GAP-07** | `M-B`/`M-D` | 无 `ExposeData()` 的组件不走 1.5s `ModComponents` 脉冲且客机 `ComponentTick` 被阻断；`ComponentOnGUI` 未加 3 错熔断；`MapDrawRelay` 不捕获 `GameComponentUpdate` 内的 `DrawMeshCore`（[MirrorClientPatches.cs](file:///D:/rimmod/RimStream/Source/Core/MirrorClientPatches.cs#L36-L41), [L306-L400](file:///D:/rimmod/RimStream/Source/Core/MirrorClientPatches.cs#L306-L400)；[HostSyncPublisher.cs](file:///D:/rimmod/RimStream/Source/Sync/HostSyncPublisher.cs#L2425-L2439)；[MapDrawRelay.cs](file:///D:/rimmod/RimStream/Source/Sync/MapDrawRelay.cs)） | 卫生/管道网视图陈旧、近战决斗与劳作动画在客机静止、雨天湿润地貌客机偏干、个别 `OnGUI` 无熔断兜底 |
| **GAP-08** | `M-C` | 每次 `Game.AddMap`（副本/口袋图/预览图）触发全体客机全量世界快照重同步（[MirrorSyncPatches.cs](file:///D:/rimmod/RimStream/Source/Sync/MirrorSyncPatches.cs#L694-L707)）；运行期动态创建/篡改 Def（`[284]` `FinalizeInit` 动态课表 Def、`[012]`、`[029]`/`[008]` 配置漂移）导致客机缺 Def 或 `handshake=defsDiff`（[HandshakeCoordinator.cs](file:///D:/rimmod/RimStream/Source/Net/HandshakeCoordinator.cs)） | 进出副本/预览图短暂卡顿重同步；客机课表块显示空白或握手被拒 |
| **GAP-09** | `M-E` | `MPShim` 保持 `MP.enabled=false`，跳过 `MP.RegisterSyncWorker`、自定义非线缆类型与 >8 参数方法（[MultiplayerApiShim.cs](file:///D:/rimmod/RimStream/Source/Commands/MultiplayerApiShim.cs#L19-L28), [L230-L350](file:///D:/rimmod/RimStream/Source/Commands/MultiplayerApiShim.cs#L230-L350)） | `[059]` `SubTurret` 约 12 方法与 `[052]` `ApplySettings`（10 参数）被跳过 |

---

### 2.2 P0 / P1 高危联机不兼容与同步缺口清单（P0: 1 项 + P1: 30 项，100% 全量）

#### 2.2.1 P0 阻断级联机红线（1 项）

| 模组（`[序号]` `packageId` / WID / DLL） | 风险类别 | RimStream 源码锚点 | 目标类型与高危机理 | 强制红线处置 |
| :--- | :---: | :--- | :--- | :--- |
| **`[012] void.charactereditor`**（Character Editor，WID `1874644848`，`CharacterEditor.dll`） | `M-A` (`M-D`) | [UniversalConfigDialogRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalConfigDialogRelay.cs#L810-L858), [UniversalWindowSideEffectRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalWindowSideEffectRelay.cs#L727-L842), [MirrorClientPatches.cs](file:///D:/rimmod/RimStream/Source/Core/MirrorClientPatches.cs#L42-L43), [L91-L93](file:///D:/rimmod/RimStream/Source/Core/MirrorClientPatches.cs#L91-L93), [HandshakeCoordinator.cs](file:///D:/rimmod/RimStream/Source/Net/HandshakeCoordinator.cs) | `CharacterEditor.AbilityTool` 与 Def 编辑器在运行期**直接修改静态共享 `DefDatabase`**（`AbilityDef`/`CompProperties_AbilityTeleport`/`VerbProperties`/`ThingDef`/`GeneDef`），造成双端定义永久分歧且无任何同步通道；25 个 `Window_*` / 2 个 `MainTabWindow` 直接调用 `DropPodUtility.DropThingGroupsNear`（`ARCH-U20b` 未拦截）、`DebugTools.curTool`、`Verse.GameDataSaveLoader::SaveGame`，并直接改写原版 `Pawn.skills`/`traits`/`genes`/`apparel`/`equipment`/`health`（`ARCH-U15` 不差分）。客机打开即污染镜像或静默失效，房主局中改 Def 亦会破坏客机状态。 | **联机期间禁开，或严禁客机触碰且严禁房主在客机加入后修改任何 Def**（同步关注其伴生 P2 补丁 `[275]`/`[277]`） |

#### 2.2.2 P1 高危联机不兼容与同步缺口清单（全部 30 项，按结构性缺口分组）

##### A. 直接继承 `Verse.Gizmo` / 有状态 `Command` 绕过中继（7 项：GAP-01 / GAP-02 / GAP-09）

| # | 模组（`[序号]` `packageId` / WID / DLL） | 类别 | RimStream 源码锚点 | 目标类型/方法与失效机理 | 联机建议处置 |
| :-: | :--- | :---: | :--- | :--- | :--- |
| 1 | **`[059] aoba.framework`**（Fortified Features Framework，WID `3498575851`，`Fortified.dll`） | `M-A` (`M-E`/`M-C`/`M-D`) | [MultiplayerApiShim.cs](file:///D:/rimmod/RimStream/Source/Commands/MultiplayerApiShim.cs#L19-L28), [UniversalIntentPatches.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalIntentPatches.cs#L723-L878), [NativeUniversalExecutors.cs](file:///D:/rimmod/RimStream/Source/Commands/NativeUniversalExecutors.cs#L696-L830), [HostSyncPublisher.cs](file:///D:/rimmod/RimStream/Source/Sync/HostSyncPublisher.cs#L2425-L2439) | `MPShim` 已桥接 29 个 `[SyncMethod]`，但丢弃依赖 `MP.RegisterSyncWorker` 的 `Fortified.SubTurret`（`SyncTarget`/`SyncClearTarget`/`SyncAutoFire` 等 ~12 项）；`SubturretGizmo` 直继承 `Verse.Gizmo` 绕过中继；`Designator_LandTransferShip`/`Designator_Relocate` 含运行期构造参数无法在房主解析；`MapComponent_SiteAircraft`/`TerminalImpactMarkers` 无 `ExposeData` | 副炮塔控制、运输船降落与建筑搬迁由**房主操作**；后续可加 Fortified 软桥接 |
| 2 | **`[098] ancot.ancotlibrary`**（Ancot Library，WID `2988801276`，`AncotLibrary.dll`） | `M-A` (`M-B`/`M-C`) | [UniversalIntentPatches.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalIntentPatches.cs#L723-L878), [UniversalGizmoSliderSync.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalGizmoSliderSync.cs), [NativeUniversalExecutors.cs](file:///D:/rimmod/RimStream/Source/Commands/NativeUniversalExecutors.cs#L696-L830), [UniversalTransferableRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalTransferableRelay.cs#L105-L108), [UniversalWindowSideEffectRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalWindowSideEffectRelay.cs#L652-L925) | **7 个直继承 `Verse.Gizmo` 的交互组件**（`Gizmo_ActionAndToggle`、`DroneGizmo`、`Gizmo_TurretGun`/`Building`、`ThingCarrierGizmo`、`MechCarrierGizmo_Custom`、`Gizmo_ApparelReloadable_Custom`）在 `GizmoOnGUI` 内直接改写字段，客机点击/拖拽全部回弹；`Designator_Land` 含闭包参数无法在房主解析；`Dialog_DeliveryInfo` 持 `WorldObjectComp`+`Caravan`（`ARCH-U9` 跳过）并直调 `Thing.Destroy`；另 `TickManager_TogglePaused_Patch` 在 Boss 战拦截暂停 | 无人机/炮塔/充能条 Gizmo、手动降落与快递交付窗由**房主操作** |
| 3 | **`[358] petetimessix.simplesidearms`**（Simple sidearms（1.7 Continue），WID `3852840657`，`SimpleSidearms.dll`） | `M-A` (`M-D`) | [UniversalIntentPatches.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalIntentPatches.cs), [NativeUniversalExecutors.cs](file:///D:/rimmod/RimStream/Source/Commands/NativeUniversalExecutors.cs) | `Gizmo_SidearmsList : Command` 在 `GizmoOnGUI_New` 写入实例字段 `interactedWith`/`interactionWeapon`/`interactionAsOffhand`，再由 `ProcessInput` 分发；经 `GizmoInvoke` 中继后房主新建实例的 `interactedWith == None`，导致**客机全部副手栏点击静默无响应** | 客机可用右键菜单（`FloatMenuOptionProvider_EquipSidearm`）装备且房主 AI 自动切武器正常；手动底栏切换/强制/丢弃副手由**房主操作** |
| 4 | **`[035] hentailoliteam.axolotl`**（MoeLotl Race，WID `3292351432`，`Axolotl.dll`） | `M-A` (`M-D`) | [UniversalIntentPatches.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalIntentPatches.cs), [UniversalGizmoSliderSync.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalGizmoSliderSync.cs) | `Gizmo_LotlQiOverView`（4 个 `ButtonImage` + 护盾 `DraggableBar`）与 `Gizmo_DestDraggableRefineFuel` 均直继承 `Verse.Gizmo`，客机调节灵晶/护盾/炼丹燃料条直接改本地字段并在下次同步回弹 | 灵晶充放、护盾重置与炼丹炉燃料条由**房主操作** |
| 5 | **`[046] fxz.moelotlzombie.update`**（MoeLotl: Rigor Mortis，WID `3454053400`，`RigorMortis.dll`） | `M-A` (`M-B`) | [UniversalIntentPatches.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalIntentPatches.cs), [MirrorClientPatches.cs](file:///D:/rimmod/RimStream/Source/Core/MirrorClientPatches.cs#L306-L400) | `TaoistArtifactGizmo` 直继承 `Verse.Gizmo`（直接改写 `selectedArtifact`/`roll`），客机点击回弹（`YinAndMalevolentGizmo` 只读安全）；另 `UIDisplay_Patch` 在 `GameComponent_End.darkTick == 601` 时用 `bool Prefix` **完全屏蔽 `UIRoot_Play.UIRootOnGUI`** 且无客机熔断保护 | 法器抽取/切换由**房主操作**；联机避免触发 `darkTick==601` 全 UI 熄屏结局演出 |
| 6 | **`[147] hailuan.hivecreatureframework`**（Hive Creature Framework，WID `3610194164`，`HiveCreatureFramework.dll`） | `M-A` (`M-D`) | [UniversalIntentPatches.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalIntentPatches.cs#L723-L878), [NativeUniversalExecutors.cs](file:///D:/rimmod/RimStream/Source/Commands/NativeUniversalExecutors.cs#L696-L830), [MapDrawRelay.cs](file:///D:/rimmod/RimStream/Source/Sync/MapDrawRelay.cs) | `Gizmo_Group` 直继承 `Verse.Gizmo` 改组模式回弹；`Designator_HiveBuilding(HiveBuildingDef)` 含构造参数且非 `Designator_Build` 无法在房主解析；`GameComponent_UnitGroup` 在 `GameComponentUpdate` 内绘制批次（`MapDrawRelay` 不观测） | 巢群建筑放置与编组模式切换由**房主操作** |
| 7 | **`[149] hailuan.fleshhive`**（Flesh Hive，WID `3800058953`，`FleshHive.dll`） | `M-A` (`M-D`) | [UniversalIntentPatches.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalIntentPatches.cs), [NativeUniversalExecutors.cs](file:///D:/rimmod/RimStream/Source/Commands/NativeUniversalExecutors.cs#L696-L830) | `ParasitismAbilityGizmo` 直继承 `Verse.Gizmo`，在 `GizmoOnGUI` 直接切换 `tentacle.AutoAttackEnabled` 回弹；且继承 `[147]` 的 `Designator_HiveBuilding` 与 `Gizmo_Group` 缺口 | 寄生触手自动攻击开关与血肉巢建筑由**房主操作** |

##### B. 窗口副作用 / `ARCH-U15` 早退 / 自定义交易、据点与招募缺口（11 项：GAP-04 / GAP-05 / GAP-06 / GAP-08）

| # | 模组（`[序号]` `packageId` / WID / DLL） | 类别 | RimStream 源码锚点 | 目标类型/方法与失效机理 | 联机建议处置 |
| :-: | :--- | :---: | :--- | :--- | :--- |
| 8 | **`[140] rku.ratkinunderground`**（Ratkin Underground+，WID `3613814532`，`RatkinUnderground.dll`） | `M-A` (`M-C`) | [UniversalWindowSideEffectRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalWindowSideEffectRelay.cs#L404-L453), [L844-L891](file:///D:/rimmod/RimStream/Source/Commands/UniversalWindowSideEffectRelay.cs#L844-L891), [TradeSync.cs](file:///D:/rimmod/RimStream/Source/Commands/TradeSync.cs#L137-L164) | **高危数据异常（小人复制 Bug）**：客机在 `Dialog_ManagePassengers` 点击弹射乘客时，`vehicle.GetDirectlyHeldThings().Remove(pawn)` 仅在客机本地执行，随后的 `GenSpawn.Spawn(pawn)` 被 `ARCH-U20b` 拦截序列化并执行 `ReassignFreshHostThingIds`，**在房主端凭空生成一只克隆小人而原小人仍困在载具内**！另 `Dialog_RKU_Radio` 直接实现 `ITrader`，`TradeSync.TryEncodeTraderTarget` 返回 `false` 导致无线电交易失败 | **严禁客机使用 `Dialog_ManagePassengers` 弹射乘客（必须房主操作）**；`Dialog_RKU_Radio` 交易与对话亦由**房主操作** |
| 9 | **`[060] jellycreative.amanaodyssey`**（MANA ODYSSEY，WID `3846855664`，`AManaOdyssey.dll`） | `M-A` (`M-D`) | [UniversalConfigDialogRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalConfigDialogRelay.cs#L810-L858), [ModCompatRelayBridge.cs](file:///D:/rimmod/RimStream/Source/Commands/ModCompatRelayBridge.cs#L76) | 注：`MapComponent_Vfx` **已由专属 VFX 通道覆盖**（`launch.log` L570），`Window_MagicTree`/`Window_Grimoire` 由 `ARCH-U15` 正常同步。但 **`Window_Spellforge` 同时持唯一 `Pawn` 字段并调用全局 `GameComponent_Spellforge.Get.Inscribe`**，命中 `UniversalConfigDialogRelay` L825 唯一 Pawn 早退分支——导致**客机铭刻自创法术会扣掉 `CompManaCore` 点数，却在 1.5s 后丢失 `GameComponent_Spellforge` 中的铭刻配方**！ | 客机可正常施法及操作天赋树/魔导书；**`Window_Spellforge` 法术铭刻必须由房主操作**（待修 `ARCH-U15` 组合快照） |
| 10 | **`[034] oskarpotocki.vanillafactionsexpanded.core`**（Vanilla Expanded Framework，WID `2023507013`，`Outposts.dll` / `PipeSystem.dll`） | `M-A` (`M-C`/`M-D`) | [VanillaExpandedCompatBridge.cs](file:///D:/rimmod/RimStream/Source/Commands/VanillaExpandedCompatBridge.cs#L50-L270), [UniversalTransferableRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalTransferableRelay.cs#L105-L108), [UniversalWindowSideEffectRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalWindowSideEffectRelay.cs#L652-L925), [HostSyncPublisher.cs](file:///D:/rimmod/RimStream/Source/Sync/HostSyncPublisher.cs#L2425-L2439) | 注：`VEF.Abilities`（3 hooks）与 `PipeSystem.Window_Overclock`（1 hook）**已由专属桥接覆盖**。缺口在于内置 `Outposts.dll`：`Dialog_CreateOutpost` 直调 `WorldObjectsHolder.Add`（`ARCH-U20b` 未拦截）；`Dialog_GiveItems`/`Dialog_TakeItems` 持 `Outpost`+`Caravan` `WorldObject` 字段（被 `ARCH-U9` 明确跳过）；另 `PipeSystem.PipeNetManager` 无 `ExposeData` 且客机不跑 Tick，管道网视图滞后 | 据点建立与物资收发由**房主操作**；管道网显示异常时切地图或重连刷新 |
| 11 | **`[093] vanillaexpanded.outposts`**（Vanilla Outposts Expanded，WID `2688941031`，`VOE.dll`） | `M-C` (`M-A`) | [UniversalTransferableRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalTransferableRelay.cs#L105-L108), [UniversalWindowSideEffectRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalWindowSideEffectRelay.cs#L652-L925) | 基于 `[034]` `Outposts.dll` 实现 `VOE.Outpost_*`，完全继承 `Dialog_CreateOutpost` / `Dialog_GiveItems` / `Dialog_TakeItems` 未桥接缺口 | 据点创建、驻军调动与物资收发由**房主操作**（世界图标与产出可自动同步客机） |
| 12 | **`[425] mlie.vanillaoutpostsexpandedexpandedranch`**（VOE Expanded: Ranch，WID `2900645347`，`Ranch.dll`） | `M-C` (`M-A`) | [UniversalTransferableRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalTransferableRelay.cs#L105-L108), [UniversalWindowSideEffectRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalWindowSideEffectRelay.cs#L652-L925) | 基于 `[034]` `Outposts.dll` 实现 `VOEE.Outpost_Ranching`，同上继承 `Outposts` 创建与牲畜/物资转运缺口 | 牧场据点创建与牲畜收发由**房主操作** |
| 13 | **`[092] oskarpotocki.vfe.medieval2`**（VFE - Medieval 2，WID `3444347874`，`VFEMedieval.dll`） | `M-A` (`M-C`) | [TradeSync.cs](file:///D:/rimmod/RimStream/Source/Commands/TradeSync.cs#L62-L70), [L137-L164](file:///D:/rimmod/RimStream/Source/Commands/TradeSync.cs#L137-L164), [ColonyStateSync.cs](file:///D:/rimmod/RimStream/Source/Commands/ColonyStateSync.cs#L162-L166) | `VFEMedieval.Dialog_Barter` 不匹配 `IsTradeSessionWindow`，且 `BarterDeal.TryExecute` 绕过 `RimWorld.TradeDeal` 并将交易商转为不支持的 `VEF.Planet.MovingBase`，导致客机以物易物仅本地执行并失步 | 中世纪易物窗口（`Dialog_Barter`）由**房主操作**（常规白银贸易双端正常） |
| 14 | **`[284] ferny.progressioneducation`**（Progression: Education，WID `3590863552`，`ProgressionEducation.dll`） | `M-A` (`M-D`) | [HostSyncPublisher.cs](file:///D:/rimmod/RimStream/Source/Sync/HostSyncPublisher.cs#L2425-L2439), [UniversalConfigDialogRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalConfigDialogRelay.cs#L810-L858), [UniversalWindowSideEffectRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalWindowSideEffectRelay.cs#L652-L925) | `EducationManager.FinalizeInit` 动态注册课程 `TimeAssignmentDef`，但 `ExposeData()` 不重建动态 Def——房主建课后客机经 `ModComponents` 脉冲同步却缺少该 `TimeAssignmentDef`（课表渲染空白）；另 `Dialog_BestowProficiency` 直接修改原版 `Pawn.story.traits`（`ARCH-U15/U20b` 未覆盖） | 课程创建/删除与 `Dialog_BestowProficiency` 授勋弹窗由**房主操作**；新建课程后如客机课表空白可重连刷新 |
| 15 | **`[066] pb3n.simplewarrants`**（Simple Warrants，WID `2676828755`，`SimpleWarrants.dll`） | `M-A` (`M-C`) | [UniversalConfigDialogRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalConfigDialogRelay.cs#L800-L805), [UniversalWindowSideEffectRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalWindowSideEffectRelay.cs#L652-L925) | `MainTabWindow_Warrants` 与 `Dialog_SelectAnimal` 在 `DoWindowContents` 内直调 `PawnGenerator.GeneratePawn`（生成未分配主机 ID 的客机本地小人）并直调 `selectedWarrant.DoAcceptAction()`（客机本地刷据点/任务） | 客机仅可只读浏览悬赏板；**发布与接取悬赏必须由房主操作** |
| 16 | **`[125] sarg.alphagenes`**（Alpha Genes，WID `2891845502`，`AlphaGenes.dll`） | `M-A` | [UniversalConfigDialogRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalConfigDialogRelay.cs#L810-L826), [UniversalWindowSideEffectRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalWindowSideEffectRelay.cs#L652-L925) | `Dialog_ChooseAndRemoveGene`、`Dialog_EndogeneToXenogene`、`Dialog_XenogeneToEndogene` 直接调用 `AddHediff`/`pawn.genes.RemoveGene`/`tool.Destroy`，均在 `ARCH-U15`/`ARCH-U20b` 覆盖之外，客机点击基因修改耗材即回弹 | 基因移除/转化耗材弹窗选择由**房主操作** |
| 17 | **`[054] solaris.ratkinracemod`**（NewRatkinPlus，WID `1578693166`，`NewRatkin.dll`） | `M-A` | [UniversalConfigDialogRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalConfigDialogRelay.cs#L810-L858), [UniversalWindowSideEffectRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalWindowSideEffectRelay.cs#L652-L925) | `Dialog_CaravanSettlers.AcceptPawn` 持多小人（跳过 `ARCH-U15`）并直调 `lord.Notify_PawnLost` 与 `pawn.SetFaction(Faction.OfPlayer)`（`ARCH-U20b` 未拦截），客机点击接纳流浪鼠族商队定居者无效（另 `[120]`/`[121]` 重复打包此 DLL） | 流浪鼠族定居者招募弹窗（`Dialog_CaravanSettlers`）由**房主操作** |
| 18 | **`[008] m00nl1ght.worldtechlevel`**（World Tech Level，WID `3414187030`，`Lunar/Components/WorldTechLevel.dll`） | `M-A` (`M-C`/`M-B`) | [MirrorClientPatches.cs](file:///D:/rimmod/RimStream/Source/Core/MirrorClientPatches.cs#L65), [L278-L293](file:///D:/rimmod/RimStream/Source/Core/MirrorClientPatches.cs#L278-L293), [UniversalWindowSideEffectRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalWindowSideEffectRelay.cs#L652-L925), [HandshakeCoordinator.cs](file:///D:/rimmod/RimStream/Source/Net/HandshakeCoordinator.cs) | `Window_AddFactions` 直调已被客机封锁的 `FactionGenerator.CreateFactionAndAddToManager` 及未拦截的 `WorldObjectsHolder.Add`，客机点击静默失效；152 条 Harmony 补丁依据设置动态过滤科技/配方/事件，双端设置不一致必触发 `handshake=defsDiff` | **双端启动前必须对齐 `WorldTechLevel` 配置文件**；科技时代推进与 `Window_AddFactions` 仅由**房主操作** |

##### C. 多地图 / 水下传送门与自定义远行队缺口（1 项：GAP-06 / GAP-07 / GAP-08）

| # | 模组（`[序号]` `packageId` / WID / DLL） | 类别 | RimStream 源码锚点 | 目标类型/方法与失效机理 | 联机建议处置 |
| :-: | :--- | :---: | :--- | :--- | :--- |
| 19 | **`[442] pigeaca.reefkin`**（Ocean Overhaul，WID `3837470494`，`Mermaid.dll`） | `M-C` (`M-A`/`M-D`) | [ColonyDialogAndCaravanSync.cs](file:///D:/rimmod/RimStream/Source/Commands/ColonyDialogAndCaravanSync.cs#L320-L354), [MirrorSyncPatches.cs](file:///D:/rimmod/RimStream/Source/Sync/MirrorSyncPatches.cs#L694-L707), [MirrorClientPatches.cs](file:///D:/rimmod/RimStream/Source/Core/MirrorClientPatches.cs#L36-L41), [HostSyncPublisher.cs](file:///D:/rimmod/RimStream/Source/Sync/HostSyncPublisher.cs#L2425-L2439) | `Dialog_AC_FormSwimmingCaravan` 不继承 `Dialog_FormCaravan`（绕过远行队同步）且直调 `Thing.Destroy`；含 6 个自定义 `MapParent` + 5 个 `MapPortal` 触发 `Game.AddMap` 全量重同步；`MapComponent_AC_Medium` 与 7 个无 `ExposeData` 视觉组件在客机不跑 Tick，水下介质/水位画面失步 | 组建游泳远行队与发起水下跨图转移由**房主操作**，实机复核水下客机画面 |

##### D. `Designator` 构造参数 / 静态选择态 / 蓝图白名单缺失 / 本地工具误劫持（9 项：GAP-03 / GAP-07）

| # | 模组（`[序号]` `packageId` / WID / DLL） | 类别 | RimStream 源码锚点 | 目标类型/方法与失效机理 | 联机建议处置 |
| :-: | :--- | :---: | :--- | :--- | :--- |
| 20 | **`[074] dubwise.dubsbadhygiene`**（Dubs Bad Hygiene，WID `836308268`，`BadHygiene.dll`） | `M-A` (`M-D`/`M-E`) | [UniversalIntentPatches.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalIntentPatches.cs#L844-L878), [MirrorClientPatches.cs](file:///D:/rimmod/RimStream/Source/Core/MirrorClientPatches.cs#L36-L41), [HostSyncPublisher.cs](file:///D:/rimmod/RimStream/Source/Sync/HostSyncPublisher.cs#L2425-L2439), [MultiplayerApiShim.cs](file:///D:/rimmod/RimStream/Source/Commands/MultiplayerApiShim.cs#L49-L140) | **注：35 个卫生设施 `[SyncMethod]` 已由 `MPShim` 正常桥接！** 剩余 P1 缺口：① `Designator_RemovePlumbing` 在 `ProcessInput` 设置客机本地 `RemovalMode`，`SendDesignator` 未转发；② `HygienePipeMapComp` 无 `ExposeData` 且在被阻断的 `MapComponentTick` 中重建 `PlumbingNet[]`（`RegisterPipe` 检 `MP.IsInMultiplayer` 为 `false`），新建水管后客机管网叠加层变陈旧 | 选择性拆管（`Designator_RemovePlumbing`）由**房主操作**或客机直接拆格子；管网视图陈旧时重连刷新 |
| 21 | **`[287] robtrg.hotelsandrecreation`**（Hotels and Recreation，WID `3814336747`，`RJWHotel.dll`） | `M-A` (`M-D`) | [UniversalIntentPatches.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalIntentPatches.cs#L844-L878), [TradeSync.cs](file:///D:/rimmod/RimStream/Source/Commands/TradeSync.cs#L303-L322), [HostSyncPublisher.cs](file:///D:/rimmod/RimStream/Source/Sync/HostSyncPublisher.cs#L2425-L2439) | `Designator_HotelZone` 不继承 `Designator_AreaAllowed`，本地建区并存静态 `selected` 导致客机画区失效（`Designator_AreaHotel` 单例区可用）；`Patch_TradeDealCredits` 注入 `WorldComponent_HotelAccounts.Credits` 虚拟白银，若 1.5s 脉冲内余额变动会触发 `TradeSync` 精确报价校验拒绝（`TradeOutcome.Rejected`）；4 个无 `ExposeData` 地图组件（`MapComponent_BedGlyphs` 等）在客机不刷新 | 酒店区创建/绘制与电子信用点交易由**房主操作**；常规旅馆床位/定价需实机抽检 |
| 22 | **`[068] trigger.universalblueprints`**（Universal Blueprints，WID `3540066516`，`RimworldPrefabProject.dll`） | `M-A` (`M-C`) | [UniversalIntentPatches.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalIntentPatches.cs#L1033-L1078), [NativeUniversalExecutors.cs](file:///D:/rimmod/RimStream/Source/Commands/NativeUniversalExecutors.cs#L696-L830), [MirrorSyncPatches.cs](file:///D:/rimmod/RimStream/Source/Sync/MirrorSyncPatches.cs#L694-L707) | `DesignatorPlacePrefab`、`DesignatorPlaceProjection`、`DesignatorQuickPlace`、`DesignatorProjectionRemove` 的类型与字段均不含 `Blueprint`/`MorePlanning`/`.Planning.`，**漏出 `ARCH-U18b` 蓝图展开白名单**，转走 `SendDesignator` 后房主无法解析瞬态预制体（仅 `DesignatorConvertToBlueprint` 命中）；另预览图调用 `MapGenerator.GenerateMap` 会触发全体客机重同步 | 预制体放置由**房主操作**（客机可用“投影→转蓝图”绕过）；RimStream 可扩展 `IsExpandableBlueprintDesignator` 匹配 `Prefab`/`Projection` |
| 23 | **`[307] scherub.planningextended`**（Planning Extended，WID `2877392159`，`PlanningExtended.dll`） | `M-A` | [UniversalIntentPatches.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalIntentPatches.cs#L723-L878), [L1053-L1058](file:///D:/rimmod/RimStream/Source/Commands/UniversalIntentPatches.cs#L1053-L1058), [NativeUniversalExecutors.cs](file:///D:/rimmod/RimStream/Source/Commands/NativeUniversalExecutors.cs#L696-L830) | 命名空间为 `PlanningExtended.Designators`（不含 `.Planning.`），漏出 `ARCH-U18b` 白名单：`CopyPlanDesignator` 被劫持至房主导致客机剪贴板为空；`ColorPickerDesignator` 带回调参数在房主解析失败；`IsModifierKeyPressed` 在房主恒为 `false` | 客机使用原版规划或由房主复制/粘贴规划；RimStream 可将 `PlanningExtended` 加入 `ARCH-U18b` 并放行本地取色器 |
| 24 | **`[375] baizhishuijing.allowtool`**（Allow Tool (1.7 Rebuild)，WID `3855600987`，`AllowTool.dll`） | `M-A` | [UniversalIntentPatches.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalIntentPatches.cs#L723-L842) | `Designator_SelectSimilar`（纯本地框选同类）被 `UniversalIntentPatches` 误劫持发往房主导致客机选区无反应；`Designator_StripMine` 的 `DesignateMultiCell` 为空方法、在 `DraggerOnSelectionComplete` 直接改 `designationManager` 导致客机条带挖矿永不发往房主（注：紧急搬运与普通允许/禁止正常） | 客机避开“选中同类”与“条带挖矿”（使用标准挖矿/紧急搬运）；RimStream 应将 `Designator_SelectSimilar` 列入本地工具放行名单 |
| 25 | **`[021] ferny.floorpipettetool`**（Floor Pipette Tool，WID `3706877822`，`FloorPipetteTool.dll`） | `M-A` | [UniversalIntentPatches.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalIntentPatches.cs#L723-L768) | `Designator_FloorEyedropper` 直接继承 `Verse.Designator` 而非 `DesignatorWithEyedropper`，未命中 L738 豁免条件，客机吸取地板被误劫持发往房主而本地不切工具 | 客机从建筑栏手选地板；RimStream 可对 `Eyedropper`/`Pipette` 放行本地执行 |
| 26 | **`[290] likeafox.haulexplicitly`**（Haul Explicitly Reborn，WID `3556245703`，`HaulExplicitly.dll`） | `M-A` | [UniversalIntentPatches.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalIntentPatches.cs#L723-L768), [NativeUniversalExecutors.cs](file:///D:/rimmod/RimStream/Source/Commands/NativeUniversalExecutors.cs#L696-L830) | `Designator_HaulExplicitly.DesignateSingleCell` 读取在客机 `Selected()`/`DoExtraGuiControls` 填充的私有静态字段 `data` 并调用 `UI.MouseMapPosition()`；转发至房主时 `data == null` 立刻抛出 `InvalidOperationException` | 客机改用常规储存区/搬运，或由**房主下达精确搬运** |
| 27 | **`[361] eeg.architecture`**（Architecture of the Rim，WID `3330807313`，`ArchitectureEaves.dll`） | `M-A` | [UniversalIntentPatches.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalIntentPatches.cs#L844-L878) | `Designator_AutoEaves` 直接继承 `Verse.Designator` 并将样式 `style` 与材料 `stuff` 存入静态字段，`SendDesignator` 未转发，房主端因 `style==null` 拒建或错用房主上次样式 | 客机用常规建筑工具放置单片屋檐，或由**房主使用自动屋檐** |
| 28 | **`[114] memegoddess.giddyup`**（Giddy-Up 2 - Continued，WID `3674332861`，`GiddyUpCore.dll`） | `M-A` (`M-D`) | [UniversalIntentPatches.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalIntentPatches.cs#L844-L878), [HostSyncPublisher.cs](file:///D:/rimmod/RimStream/Source/Sync/HostSyncPublisher.cs#L2425-L2439) | `Designator_GU`（`DropAnimal`/`NoMount`）不继承 `Designator_AreaAllowed`，客机点击会在本地新建 `Area_GU` 不同步至房主；另骑乘关联表 `ExtendedDataStorage` 走 1.5s `ModComponents` 脉冲而非 30Hz 位姿包，上下马客机有约 1–1.5s 视觉偏移滞后（右键骑乘菜单与表格勾选均正常） | 栓马区/禁骑区由**房主绘制**；接受客机上下马 ~1.5s 视觉对齐延迟 |

##### E. 客机 Tick 阻断导致的无状态视觉引擎不同步（2 项：GAP-07）

| # | 模组（`[序号]` `packageId` / WID / DLL） | 类别 | RimStream 源码锚点 | 目标类型/方法与失效机理 | 联机建议处置 |
| :-: | :--- | :---: | :--- | :--- | :--- |
| 29 | **`[145] co.uk.epicguru.meleeanimation`**（Melee Animation，WID `2944488802`，`zAnimationMod.dll`） | `M-D` (`M-B`) | [MirrorClientPatches.cs](file:///D:/rimmod/RimStream/Source/Core/MirrorClientPatches.cs#L36-L41), [HostSyncPublisher.cs](file:///D:/rimmod/RimStream/Source/Sync/HostSyncPublisher.cs#L2425-L2439), [ClientAnimationDriver.cs](file:///D:/rimmod/RimStream/Source/Sync/ClientAnimationDriver.cs) | `AM.AnimationManager`（`MapComponent`）与 `AM.GameComp`（`GameComponent`）均无 `ExposeData()` 且完全依赖被客机阻断的 `Tick` 驱动 `AnimRenderer.ActiveRenderers`；战斗伤害/击杀保持房主权威完全正常，但房主可见近战决斗/套索/处决动画而**客机仅见静态原版动作** | 接受为客机纯视觉降级（不影响战斗逻辑），或追求双端画面一致时关闭，或未来补充 `AnimRenderer` 视觉通道 |
| 30 | **`[117] local.labormotion`**（baolei的动画增强，WID `3833680066`，`LaborMotion.dll`） | `M-D` (`M-B`) | [MirrorClientPatches.cs](file:///D:/rimmod/RimStream/Source/Core/MirrorClientPatches.cs#L36-L41), [HostSyncPublisher.cs](file:///D:/rimmod/RimStream/Source/Sync/HostSyncPublisher.cs#L2425-L2439) | 9 个 `GameComponent` 中有 **6 个无 `ExposeData()`** 并依赖 `GameComponentTick` 驱动劳作动画（71 条 Harmony 补丁），客机 Tick 被阻断后工作动画停滞（玩法不受影响） | 接受为客机纯视觉差异，或追求双端画面严格一致时关闭 |

---

### 2.3 P2 需双端实机重点验收的交互清单（全部 48 项，按玩法场景分类）

下表覆盖 `mp_audit.json` 中全部 **48 项 P2 模组**，按实际联机游玩场景给出双端验收动作与通过标准：

#### 场景 1：多地图、副本传送门与大地图据点事件（12 项）

| 模组（`[序号]` `packageId` / WID） | 类别 | 核心风险点与源码锚点 | 双端实机验证动作与预期表现 |
| :--- | :---: | :--- | :--- |
| `[138] poupun.isekaidungeonsaddon` (`3813394602`) | `M-C` | 口袋副本与传送门触发 `Game.AddMap` 全量重同步；`GateLabels` `OnGUI`（[MirrorSyncPatches.cs](file:///D:/rimmod/RimStream/Source/Sync/MirrorSyncPatches.cs#L694-L707), [ContainerFishingPortalSync.cs](file:///D:/rimmod/RimStream/Source/Commands/ContainerFishingPortalSync.cs)） | 客机操作进入多层副本→推进一层→退出；预期：重同步不卡死、双端地图实体一致、客机 `OnGUI` 0 报错 |
| `[040] hailuan.customquestframework` (`2978572782`) | `M-C` | 11 类 `MapParent`/`Portal` + `CQFDialogTreeWindow` 自定义剧情树（[UniversalConfigDialogRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalConfigDialogRelay.cs#L784-L858)） | 房主推进 CQF 剧情树后双端同时切入 CQF 自定义任务图；预期：任务点生成与小人进图双端同步 |
| `[124] rka.ratkinalchemy` (`3811315616`) | `M-C` | `CityPortal`/`CellarDoor` 传送门 + `Window_NecromancyBook` | 双端测试进出地窖/城市传送门；死灵书弹窗操作优先房主验证是否回弹 |
| `[050] ariandel.ariandellibrary` (`3665997350`) | `M-C` | 帷幕口袋图传送门、`AL_PsionicAbilityWindow`/`Dialog_WeatherSelect` 与 `OnGUI` 组件 | 客机切入帷幕图并抽查 `OnGUI` 日志无刷屏；灵能/天气窗验证是否回弹（回弹则转房主） |
| `[345] albion.goexplore` (`1814100216`) | `M-C` | 自定义可访问 `WorldObject`、抵达动作与轨道轰炸点（[ColonyStateSync.cs](file:///D:/rimmod/RimStream/Source/Commands/ColonyStateSync.cs#L180-L190)） | 客机派出远行队访问一处 Go Explore! 事件点并进入地图；预期：抵达菜单中继成功、进图同步 |
| `[080] oskarpotocki.vfe.insectoid2` (`3309003431`) | `M-C` | 自定义虫族据点、`HordeModeManager` 与 1 个直继承 `Gizmo` | 客机点击虫巢 Gizmo 并检验波次追踪显示；确认无回弹或记录为房主操作 |
| `[112] onyxae.dragonsdescent` (`2026992161`) | `M-C` | 大地图仪式选目标、`WorldObject` 替换、1 个直继承 `Gizmo` 与 `Graphic_Animation`（[RoyaltyAndAbilityRelaySync.cs](file:///D:/rimmod/RimStream/Source/Commands/RoyaltyAndAbilityRelaySync.cs)） | 客机释放龙族技能与世界地图仪式；核对客机龙族动画渲染与技能生效一致性 |
| `[128] poupun.guildfactionaddon` (`3718568958`) | `M-C` | 公会任务板窗口、`WorldComponent` 与世界任务对象 | 客机打开公会窗口查看并测试接取任务（若不生成则明确由房主接取） |
| `[038] oark.oberoniaaurea.framework` (`3713589764`) | `M-C` | 自定义 `WorldObject` 与可进入 `MapParent` | 双端测试大地图交互与进入据点图无异常重同步 |
| `[058] oark.ratkinfaction.scenarioexpand.snowstorm` (`3381392312`) | `M-C` | 故乡 `MapParent` 与 `GameComponent_SnowstormStory` | 客机运行 `GameComponentUpdate` 期间核查是否发生本地篡改 Hediff 或日志异常 |
| `[103] miliramedieval.worldisolation` (`3822153942`) | `M-C` | 19 个模块化 DLL、6 个 `GameComponent`、自定义 `MedievalResearchUi` 与遗物窗口 | 客机打开中世纪研究 UI 与遗物交互窗，验证点击是否正常落盘到房主 |
| `[141] ancot.kiirostoryeventsexpanded` (`3036480100`) | `M-C` | 节日 `WorldObject`、`Dialog_TradeFestivalDate` 与商人 `PawnTable` | 节日日期弹窗优先房主操作；客机验证商人表与大地图节日点同步 |

#### 场景 2：异世界 RPG 生态、装备、存储与自定义 UI 弹窗（18 项）

| 模组（`[序号]` `packageId` / WID） | 类别 | 核心风险点与源码锚点 | 双端实机验证动作与预期表现 |
| :--- | :---: | :--- | :--- |
| `[127] jellycreative.isekaileveling` (`3657580708`) | `M-D` | VFX 通道与 `ARCH-U15` 已覆盖；狩猎点与子窗口需实测（[ModCompatRelayBridge.cs](file:///D:/rimmod/RimStream/Source/Commands/ModCompatRelayBridge.cs#L78)） | 客机分配属性/技能点、触发威压 VFX、核查 `IsekaiHuntSite`/WorldBoss 双端同步 |
| `[136] poupun.isekaicreaturesaddon` (`3757560461`) | `M-D` | VFX 通道已激活（`launch.log` L571），核查驯服菜单与生物生成 | 客机右键驯服/交互异界生物，抽检双端战斗 VFX 画面一致 |
| `[107] hito.isekaiarmory` (`3847019756`) | `M-D` | 本地工坊部件编辑窗与 `EffectMapComponent` 视觉 | 确认双端自定义部件一致且局中不新建导入；核对客机装备特效渲染 |
| `[032] adaptive.storage.framework` (`3033901359`) | `M-D` | `MPShim` 覆盖 1 方法（跳过 `GodModeGizmos.AddStackFor`）；动态堆叠图形（[GenericITabCompSync.cs](file:///D:/rimmod/RimStream/Source/Commands/GenericITabCompSync.cs)） | 客机向 ASF 容器存取物品并改筛选；双端截图核对动态贴图刷新，局中禁用 `DefEditorWindow` |
| `[095] dankpyon.medieval.overhaul` (`3219596926`) | `M-D` | 51 条 Harmony 补丁、`TransparentThings` 与 `RefuelableMapComponent` | 客机在 MO 工作台/晒肉/鞣革/发酵建筑下清单与点燃料 Gizmo，核对双端显示 |
| `[065] oark.ratkinfaction.oberoniaaurea` (`3159926804`) | `M-D` | 无状态 `MapComponent` 与天气响应服饰视觉 | 切换雨雪天气，抽检双端天气响应服饰与护盾状态 Gizmo |
| `[048] dubwise.dubsmintmenus` (`1446523594`) | `M-A` | 自定义建筑轮盘与工作台清单菜单（[ColonyStateSync.cs](file:///D:/rimmod/RimStream/Source/Commands/ColonyStateSync.cs)） | 客机通过 Mint Menus 选建筑建造、给工作台新增/修改清单，验证实时同步 |
| `[346] radio14.prisonermanagementpanel` (`3523828989`) | `M-A` | 囚犯模式已同步；**Shift+点击表头批量剥衣**绕过 Designator（[UniversalPawnTableSync.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalPawnTableSync.cs)） | 客机逐行改囚犯交互模式、批量手术/基因弹窗；避免 Shift+点击剥衣表头 |
| `[285] squishyjellyfish.nicescheduletab` (`3742689571`) | `M-A` | 21 条 Harmony 补丁重写排班绘制界面 | 客机拖画排班表并复制粘贴，核对房主端排班立即同步 |
| `[041] fluffy.animaltab` (`3821183602`) | `M-A` | 自定义动物 `MainTabWindow_PawnTable`（[RenameAndAnimalSync.cs](file:///D:/rimmod/RimStream/Source/Commands/RenameAndAnimalSync.cs)） | 客机在动物标签页切换训练、主人、屠宰开关，验证无回弹 |
| `[022] savestoragesettings.kv.rw.fishtmp` (`3222246658`) | `M-A` | 批量加载储存区/服装/清单预设弹窗（[UniversalFilterRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalFilterRelay.cs)） | 客机加载一份已保存储存区与工作台预设，确认变更完整传至房主 |
| `[088] neronix17.toolbox` (`1660622094`) | `M-A` | 框架级子分类 Designator、全息/传送 Comp 与弹窗 | 抽检涉及 Tabula Rasa 全息/槽位装载 Gizmo 的建筑互动 |
| `[090] sarg.alphamemes` (`2661356814`) | `M-A` | 风格区域切换弹窗 + 2 个无状态追踪组件 | 风格更换弹窗优先房主操作；实测客机触发是否回弹 |
| `[137] ialways1ose.mia.storyteller` (`3650384941`) | `M-A` | 自定义人格/奖励/事件弹窗 + 70 条 Harmony 补丁 | 触发 Mia 奖励/人格选择弹窗时由房主确认并检查客机界面同步 |
| `[099] ancot.milirarace` (`3256974620`) | `M-A` | 米莉拉专属工作/配置 `PawnTable` 与发型窗 | 客机操作米莉拉工作表与配置窗，Ancot 类 Gizmo 遵循 `[098]` 规则 |
| `[043] telardo.romanceontherim` (`2654432921`) | `M-A` | 自定义约会/聚会弹窗 + 1 个 `MapParent` | 客机发起约会/聚会对话，核对任务与心情反馈双端一致 |
| `[369] ri.rimimmortal.farmcraft` (`3655458570`) | `M-A` | 2 个自定义 Window + 1 个无状态组件（16 补丁） | 客机测试农耕/烹饪专属弹窗交互无回弹 |
| `[045] hentailoliteam.axolotl.factionexpand` (`3412260468`) | `M-A` | 直继承 `Gizmo` `Gizmo_OminousLotlQiOverView` | 实机核验该 Gizmo 是否含交互按钮（若有则归房主操作） |

#### 场景 3：建筑、涂装、快捷热键与 `MPShim` 边缘能力（10 项）

| 模组（`[序号]` `packageId` / WID） | 类别 | 核心风险点与源码锚点 | 双端实机验证动作与预期表现 |
| :--- | :---: | :--- | :--- |
| `[052] brrainz.achtung` (`730936602`) | `M-E` | `MPShim` 已桥接 6+ 核心方法（含强迫工作/编队/进传送门）；`ApplySettings`（10 参数 > 8）被跳过 | 双端对齐 Achtung 设置；客机实测征召右键拖拽阵型与强制清扫房间 |
| `[224] dubwise.dubspaintshop` (`1579516669`) | `M-A` | `ARCH-U19` 已覆盖建筑/墙体/服饰涂色；吸管与地形/区域涂色需核验（[UniversalIntentPatches.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalIntentPatches.cs#L882-L980)） | 客机给墙体与服饰上色确认同步；改用手选色盘替代吸管，实测地形涂色 |
| `[039] rabiosus.minesight` (`3769804600`) | `M-A` | 矿脉一键挖矿修饰键标志仅在客机本地，房主退化为单格挖矿 | 客机挖整条矿脉时改用原版“开采矿脉”工具 |
| `[061] oels.nanamefloors` (`3293767181`) | `M-A` | 覆盖层地板修饰热键仅在客机本地（房主铺设普通底层地板） | 常规斜边地板双端可用；使用覆盖层修饰键铺设时由房主执行 |
| `[033] bammalting.bamstructure` (`3584936871`) | `M-A` | `TinyBuilder` 自定义 Designator + 无状态 `RoofVisibility` 组件 | 客机放置小型装饰并切换屋顶可见性，核对双端一致性 |
| `[062] mrbeverage.neatedges` (`3815430443`) | `M-A` | 8 个修边下拉 Designator + 无状态 `MapComponent_EdgeOverlay` | 客机放置修边形状并比对双端边缘叠加层渲染 |
| `[148] hatti.qualitybuilder` (`3512466087`) | `M-A` | 高技工/普通建造蓝图切换 Designator | 客机切换蓝图质量要求并确认房主端同步 |
| `[213] vanillaexpanded.vfecore` (`1718190143`) | `M-A` | 直继承 `Gizmo` `Command_CleanupTarget` | 客机点击清洁目标 Gizmo 确认是否生效（回弹则房主操作） |
| `[394] ri.rimimmortal.furniture` (`3478098371`) | `M-A` | 可折叠建筑栏分组切换 Designator | 客机点击仙路家具折叠组开关验证不误劫持 |
| `[343] vanillaexpanded.vee` (`1938420742`) | `M-B` | 2 个无状态地图/世界组件与紫色事件视觉 | 触发 VEE 紫色事件时抽检客机信件与天气/环境渲染 |

#### 场景 4：配置一致性防 `defsDiff`、装饰渲染降级与伴生模组（8 项）

| 模组（`[序号]` `packageId` / WID） | 类别 | 核心风险点与源码锚点 | 双端实机验证动作与预期表现 |
| :--- | :---: | :--- | :--- |
| `[029] imranfish.xmlextensions` (`2574315206`) | `M-B` | 启动期条件 Patch 依赖设置 XML，不一致必致 `handshake=defsDiff`（[HandshakeCoordinator.cs](file:///D:/rimmod/RimStream/Source/Net/HandshakeCoordinator.cs)） | 开服前从房主复制完全一致的 `Mod_*_XmlExtensions*.xml` 至客机，验证握手 `defsDiff=0` |
| `[027] trigger.eliteraidplus` (`3598139446`) | `M-D` | 体型/部位血量缩放补丁依赖双端一致设置 | 开服前对齐双端 `EliteRaidPlus` 配置文件 |
| `[313] zuoyao.universalappareltweaker` (`3643491142`) | `M-D` | 运行期服饰 Def/视觉微调需配置一致 | 对齐双端设置，局中不热改服饰 Def |
| `[567] rimiris.rimiris.beta` (`3796735623`) | `M-D` | `WetnessGrid` 依赖被阻断的 `MapComponentTick`（雨天客机地面偏干；Bloom 后处理完全安全） | 纯画质差异可安全保留；若需双端雨天湿润一致可在设置中关闭 Wet Ground |
| `[120] bbb.ratkinweapon.morefailure` (`2779404660`) | `M-A` | 重复打包 `[054]` `NewRatkin.dll`（含 `Dialog_CaravanSettlers`）+ 盾牌状态 Gizmo | 遵循 `[054]` 房主招募规则；核查盾牌 Gizmo 显示 |
| `[121] fxz.ratkinfaction` (`3036302713`) | `M-A` | 重复打包 `[054]` `NewRatkin.dll`（含 `Dialog_CaravanSettlers`） | 遵循 `[054]` 房主招募规则 |
| `[275] birby.isekaicepatch` (`3712581712`) | `M-A` | P0 `[012]` Character Editor 异世界伴生扩展 DLL | 随 `[012]` 同步禁开或严禁客机使用 |
| `[277] local.manaodyssey.ce` (`3850926562`) | `M-A` | P0 `[012]` Character Editor 魔力奥德赛伴生扩展 DLL | 随 `[012]` 同步禁开或严禁客机使用 |

---

### 2.4 P3 联机安全 / 已覆盖 / 纯本地无害分类统计（489 项）与 `MPShim` 专项核查

#### 2.4.1 `MPShim`（`ARCH-U12`）专项审计：全部 6 个 `0MultiplayerAPI` 集成模组

实机主机启动报告 `[RimStream.MPShim] 0MultiplayerAPI universal bridge active (80 sync methods, 0 sync fields)`（`launch.log` L569），全量扫描确认 568 包中共有 **6 个模组**集成 `0MultiplayerAPI`：

| 模组（`[序号]` `packageId` / WID） | 联机评级 | `MP.API` 项数 | `MPShim` 实际桥接行为与限制 |
| :--- | :---: | :---: | :--- |
| `[074] dubwise.dubsbadhygiene` (`836308268`) | **P1** | 39 | **35 个 `[SyncMethod]` 完整桥接**（卫浴/阀门/锅炉/温控切换生效）；因 `MP.IsInMultiplayer=false` 且管网组件无 `ExposeData`，水管网重算与拆管工具留为 P1 |
| `[059] aoba.framework` (`3498575851`) | **P1** | 44 | **29+ 个 `[SyncMethod]` 完整桥接**；约 12 项因 `Fortified.SubTurret` 依赖不支持的 `MP.RegisterSyncWorker` 及空袭目标类型被跳过（留为 P1） |
| `[052] brrainz.achtung` (`730936602`) | **P2** | 13 | **6+ 个核心方法完整桥接**（含 `List<Pawn>` 取消征召/彻底工作/强制工作/进传送门）；`ApplySettings`（10 参数 > 上限 8）被跳过；`MP.IsHosting`/`IsInMultiplayer` 为 `false` |
| `[032] adaptive.storage.framework` (`3033901359`) | **P2** | 4 | **1 个 `void [SyncMethod]` 完整桥接**；仅开发模式 `GodModeGizmos.AddStackFor`（参数为自定义 `AdaptiveStorage.ThingClass`）被跳过 |
| `[434] weilbyte.snapout` (`1319782555`) | **P3** | 10 | **1 个 `void [SyncMethod]`（`AttemptSendSafety`）完整桥接**；其余 7 个非 `void` RNG/Toil 辅助方法在主机权威架构下无需同步、安全跳过 |
| `[037] sakurata.ideotickopt` (`3692498711`) | **P3** | 3 | 仅查询 `MP.enabled` / `MP.IsInMultiplayer`（均为 `false`），安全作为纯房主端 Tick 优化运行 |

#### 2.4.2 489 项 P3 联机安全模组构成与代表清单

在全部 568 项模组中，**489 项（86.1%）被判定为 P3（安全/已覆盖/无害）**：
- **0 激活 DLL 模组（291 项）**：包含全部 **290 项纯无 DLL 模组**（6 项官方 Core+DLC、284 项纯 XML 内容包、贴图重绘包、发型包与汉化包）+ **`[225] mlie.cobblestonefloors`**（WID `2071776075`，1.7 加载目录为纯 XML），零客户端同步面，100% 联机安全。
- **含激活 DLL 的 P3 模组（198 项）**：包含由 RimStream 专属软桥接、`MPShim`、自动修复守卫完整覆盖的模组，以及纯房主权威模拟模组与纯客机本地只读 UI 覆盖层。

以下从全部 489 项 P3 中选取 **29 项重点核验代表模组**（含 28 项含激活 DLL 的代表模组 + 1 项 1.7 纯 XML 遗留 DLL 模组 `[225]`）归类汇总：

| P3 细分类型 | 代表模组（`[序号]` `packageId` / WID） | 安全/已覆盖依据 |
| :--- | :--- | :--- |
| **RimStream 专属桥接 / 自动修复覆盖（8 项）** | `[273] ordpus.showstorageonbuilding` (`2655611522`)、`[079] vanillaexpanded.vpsycastse` (`2842502659`)、`[013] cj.rimtalk` (`3551203752`)、`[014] saltgin.rimtalkeventmemory` (`3612632140`)、`[209] neachi.rimtalkdialoguepatch` (`3631632728`)、`[010] jaxe.bubbles` (`1516158345`)、`[286] zeracronius.dynamictradeinterface` (`3020706506`)、`[439] owlchemist.smartfarming` (`3220129183`) | 分别由 `MirrorDesignatorGuard`、`VanillaExpandedCompatBridge`（8 hooks）、`RimTalkCompatBridge`（9 hooks）、`TradeSync` 与 `GizmoInvoke`+`ExposeData` 完整覆盖 |
| **`MPShim` / 纯房主权威安全（5 项）** | `[434] weilbyte.snapout` (`1319782555`)、`[037] sakurata.ideotickopt` (`3692498711`)、`[355] mlie.lootboxes` (`3258852853`)、`[239] sarg.alpharandom` (`3642631969`)、`[432] mlie.smarterdeconstructionandmining` (`3261302741`) | 经源码验证 `[355]`/`[239]` 100% 走标准 `CompUseEffect`/`IOpenable`/`GenPlace` 无自定义窗；`[432]`/`[037]` 为纯房主仿真补丁 |
| **只读状态 Gizmo + `ExposeData` 组件（3 项）** | `[011] unlimitedhugs.hugslib` (`818773962`)、`[097] sierra.rf.medievaloverhaul` (`2836791007`)、`[143] kalospacer.dragonianmix` (`2961683592`) | 护盾 Gizmo 经反编译确认只读，核心组件重写 `ExposeData` 自动同步 |
| **纯客机本地 UI / 渲染 / 工具与 1.7 纯 XML 遗留包（13 项）** | `[036] nals.facialanimation` (`1635901197`)、`[279] dubwise.dubsmintminimap` (`1662119905`)、`[440] crashm.colorcodedmoodbar.11` (`2006605356`)、`[175] automatic.bionicicons` (`1677616980`)、`[441] bodlosh.weaponstats` (`974066449`)、`[157] mlie.stufflist` (`2798767227`)、`[126] jaxe.rimhud` (`1508850027`)、`[028] visibleraidpoints.1trickpwnyta` (`2562730174`)、`[047] brrainz.rangefinder` (`1332119637`)、`[160] sanguodxj.autosortplus` (`0`)、`[024] sanguodxj.rimstream` (`0`)、`[023] brrainz.rimbridgeserver` (`0`)、`[225] mlie.cobblestonefloors` (`2071776075`) | 纯客机信息展示、主菜单排序、联机/测试核心本体或 1.7 零激活 DLL 纯 XML 遗留包，无状态回弹风险（`[279]` 地图标记亦自动中继） |

---

## 第三部分：优先级行动路线图

### 3.1 第一阶段：纯加载排序优化、双端配置同步与第三方原生问题建档（Phase 1A 已落地）

> **执行边界声明**：严格遵照 **「模组原生问题写入文档但是不处理，可以调整排序解决的调整排序」** 硬性指令：
> - **完整保留全部 568 / 568 模组**（零删减、零修改第三方模组原件）；所有无法通过纯排序消除的第三方原生问题（`SP-P1-02`–`SP-P1-10`、`SP-P2-01`–`SP-P2-05`、`SP-P2-07`–`SP-P2-09`，含 `[278]` Compact Hediffs、`[154]` Rustic Meal、`[030]`、`[186]`、`[120]`、`[046]`、`[141]`、`[385]` 等）均已透明写入本文档并**有意保持原样不处理**。
> - **仅落地 2 项经静态实证零违规（`OrderViolations=0`、`InvariantViolations=0`、`ZhBeforeTarget=0`）的纯加载排序修复**，并同步完成 **Host → Client `Config/Mod_*.xml` 全量对齐**（42 / 42 第三方模组配置 SHA-256 严格一致；保留 `Mod_RimStream_RimStreamMod.xml`、`Prefs.xml`、`KeyPrefs.xml`、`Knowledge.xml` 独立不动）。

| 编号 | 状态 | 动作项 | 涉及模组 / 配置文件 | 实证结果与预期收益 |
| :---: | :---: | :--- | :--- | :--- |
| **S1** | **✅ 已落地** | **纯排序修复 `SP-P1-01`**：将 RimIris Beta 移至全包最末尾 | `[567] rimiris.rimiris.beta`（原 `[252]` → `[567]`） | 反编译证实 `RimIris.LoadOrderCheck.Run` 检查其后所有模组（含汉化包），且 RimIris 0 动态 Def / 0 Patch / 597 条独立 `RimIris_*` 键；置底彻底消除 `launch.log` L1976 渲染管线告警且 `OrderViolations=0` |
| **S2** | **✅ 已落地** | **纯排序修复 `SP-P2-06`**：将 TangW 建筑贴图前移至 MO 之前 | `[094] tw.tangs.retexture.structure`（原 `[324]` → `[094]`，置于 `[091]` ReBuild 后、`[095]` MO 前） | 纯贴图包零依赖影响；令 MO `TableButcher` 672×288 漫反射+遮罩成套生效（根治 8 条图集剔除告警）并保护 `[176]` 望远镜，同时保留 156+ 项其余堂丸建筑贴图 |
| **S3** | **✅ 已落地** | **Host → Client `Config/Mod_*.xml` 同步对齐** | `.verify\host-runtime\Config\Mod_*.xml` → `.verify\client-runtime\Config\` | 42 / 42 第三方 `Mod_*.xml` SHA-256 严格一致（新增 8、更新 11、清理客机孤立旧配置 2、保持已一致 23；保留双方 `Mod_RimStream_RimStreamMod.xml` 角色配置独立），消除 `handshake=defsDiff` |
| **S4** | **📝 建档保留** | **第三方原生冲突/重叠仅记录不删改** | `[049]`/`[278]`（`SP-P1-02`）、LunarFramework 5 处碰撞（`SP-P1-03`）、`[116]`/`[117]`/`[145]`（`SP-P1-06`）、`[154]`/`[339]` 与发型/服饰贴图叠加（`SP-P2-07`）等 | 经验证均无法通过纯加载排序消除（由 Harmony 补丁类型/优先级、显式 `loadAfter` 或游戏内设置决定）；完整保留 568 模组，仅在局内配置与热键层按需自调（如 `[026]`/`[027]` 上限、`I`/`Alt` 键位） |
| **S5** | **📝 建档跟踪** | **上游二进制与 XML 原生缺陷只读记录（不手改工坊原件）** | `[141]` `OutpostPower`、`[385]` 18 项 Anomaly 科技、`[186]` `TerrainDef.holdSnow`、`[030]`/`[269]` 误打包 Unity 库、`[120]`/`[046]` 重复过期核心 DLL、`[124]` Vulkan Shader、`[032]` Fishery 字段（`SP-P1-04`/`05`/`10`、`SP-P2-03`/`04`） | 完整保留 568 模组原件不改，作为透明风险台账等待上游更新 |

### 3.2 第二阶段：联机开服守则与 RimStream 通用层补强排期

#### A. 立即可执行的联机开服红线与房主分工守则（0 代码改动即可稳定开玩）

1. **P0 红线**：联机期间禁用 `[012] void.charactereditor`（连同 `[275]`/`[277]`），或严禁客机打开且严禁房主在客机连入后修改任何 Def。
2. **P1 数据安全红线**：**严禁客机在 `[140]` `Dialog_ManagePassengers` 中点击弹射乘客**（防小人复制 Bug）。
3. **开服前配置对齐红线**：从房主完整同步 `[029]` XML Extensions、`[008]` World Tech Level、`[027]` Elite Raid Plus、`[313]` Universal Apparel Tweaker、`[052]` Achtung! 的 `Config/Mod_*.xml` 至所有客机，确保握手 `handshake=defsDiff` 清零。
4. **房主专属操作清单（30 项 P1 临时规避）**：据点建立与收发（`[034]`/`[093]`/`[425]`）、中世纪易物与无线电交易（`[092]`/`[140]`）、`Window_Spellforge` 法术铭刻（`[060]`）、悬赏发布/接取（`[066]`）、教育建课与授勋（`[284]`）、科技时代加派系（`[008]`）、基因耗材弹窗（`[125]`）、流浪鼠族招募（`[054]`）、游泳远行队与水下进图（`[442]`）、酒店区画区与信用点交易（`[287]`）、选择性拆管（`[074]`）、预制体放置/规划复制/精确搬运/自动屋檐/栓马区（`[068]`/`[307]`/`[290]`/`[361]`/`[114]`）、副手底栏手切与 Ancot/Fortified/MoeLotl/Hive 直继承 Gizmo（`[358]`/`[059]`/`[098]`/`[035]`/`[046]`/`[147]`/`[149]`）。

#### B. RimStream 通用层高 ROI 补强排期（严守 `AGENTS.md` 通用层优先、禁止单 Mod 特判钩子原则）

| 排期 | RimStream 目标源码文件 | 通用架构补强方案 | 一次性消灭的 568 包 P1 项 |
| :---: | :--- | :--- | :--- |
| **M1** | [UniversalWindowSideEffectRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalWindowSideEffectRelay.cs#L404-L453) | 在 `ARCH-U20b` 拦截 `GenSpawn.Spawn` 时检测“是否已持有合法在册主机 `thingIDNumber`”，禁止对既有容器内小人执行 `ReassignFreshHostThingIds` 克隆 | 根除 **`[140]` 乘客弹射复制小人** 严重数据异常 |
| **M2** | [UniversalConfigDialogRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalConfigDialogRelay.cs#L810-L826) | 解除 `ARCH-U15` L825 唯一绑定 Pawn 早退限制，允许在差分 Pawn 的同时附加全局有状态 `GameComponent` 差分 | 一举打通 **`[060]` `Window_Spellforge`** 及所有“角色+全局组件混合窗” |
| **M3** | [UniversalIntentPatches.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalIntentPatches.cs#L723-L768), [L1033-L1078](file:///D:/rimmod/RimStream/Source/Commands/UniversalIntentPatches.cs#L1033-L1078) | ① 增补客户端本地只读 Designator 放行谓词（`SelectSimilar` / `Eyedropper` / `Pipette`）；② 扩展 `IsExpandableBlueprintDesignator` 识别 `PlanningExtended` / `Prefab` / `Projection` | 一举修复 **`[375]`、`[021]`、`[307]`、`[068]`** 四大高频建造/规划工具 |
| **M4** | [UniversalTransferableRelay.cs](file:///D:/rimmod/RimStream/Source/Commands/UniversalTransferableRelay.cs#L105-L108) | 扩展 `ARCH-U9` 支持 `WorldObject` / `WorldObjectComp` 宿主载货窗序列化与房主原子转运 | 一举打通 **`[034]`/`[093]`/`[425]` `Outposts` 物资收发**与 **`[098]` 快递交付窗** |
| **M5** | [MirrorClientPatches.cs](file:///D:/rimmod/RimStream/Source/Core/MirrorClientPatches.cs#L306-L400) 与软桥接层 | 为 `Game/Map/WorldComponentOnGUI` 补齐 3 错熔断保护；评估通用的“直继承 `Verse.Gizmo` `GizmoOnGUI` 后置 Comp 差分观测器”或高频框架软桥接（`SimpleSidearms` / `AncotLibrary` / `Axolotl` / `DBH`） | 兜底 `OnGUI` 崩溃面，系统性收敛直继承 `Verse.Gizmo` 与副手交互缺口 |

### 3.3 第三阶段：下一轮双端实机必测用例表（遵循 `AGENTS.md` 隔离环境 + 随机 5 节点双端截图验收）

| 用例编号 | 覆盖风险项 | 测试前置与操作流程（Host ↔ Client 双端） | 通过判定标准（日志 + 双端视觉抽检） |
| :---: | :--- | :--- | :--- |
| **TC-01** | 握手基线 & `M-B` (`[029]`/`[008]`/`[027]`) | 同步双端 `Config/Mod_*.xml` 后部署最新 `RimStream.dll`（核验 SHA-256），启动隔离 Host 与 Client 连接入局 | `handshake=defsDiff` 清零；`RimStream` 0 ERROR/WARN；`launch.log` 静置 0 增长 |
| **TC-02** | `SP-P1-01` & `SP-P2-06`（Phase 1A 调序后复测，全量 568 模组） | 保持全部 568/568 模组（`[567]` RimIris 置底、`[094]` TangW 建筑置于 `[095]` MO 前）冷启动进图，核查 `launch.log`、屠宰桌渲染及双端健康面板（含 `[049]`/`[278]` 共存） | `launch.log` 彻底清零 RimIris 负载序告警（`-1`）与 `TableButcher` 遮罩尺寸告警（`-8`）；屠宰桌与雨天地表双端显示正常 |
| **TC-03** | `SP-P1-06`/`07`/`09` & `MP P1` (`[145]`/`[117]`/`[358]`) | 触发近战/远程遇敌战斗，穿戴 MO/VFE-M2/ISEKAI 护甲，测试免死角色承受致命伤害与客机右键装备副手 | 无粉块/手部错位爆红；免死未触发重复 XP/悬赏；记录 `[145]`/`[117]` 双端动画差异 |
| **TC-04** | `MP P1` (`[060]` / `[127]` / `[136]` / `[079]`) | 客机释放 VPE 灵能、Mana Odyssey 魔法与 ISEKAI 技能，操作天赋树/魔导书，对比房主使用 `Window_Spellforge` | 3 条 `MapVisualRegistry` VFX 双端截图一致；天赋点同步无回弹；铭刻走房主正常落盘 |
| **TC-05** | `MP P1` (`[140]` / `[092]` / `[286]` / `[287]`) | 客机使用 `[286]` Dynamic Trade 与商队交易；房主操作 `[092]` `Dialog_Barter`、`[140]` 载具乘客弹射与 `[287]` 酒店区 | 常规贸易双端扣款/交货一致；房主弹射乘客仅生成 1 名原小人无克隆 |
| **TC-06** | `MP P1`/`P2` (`[074]` DBH / `[034]` PipeSystem) | 客机切换 DBH 卫浴/锅炉/温控（`MPShim` 35 方法）与 PipeSystem 超频窗；新建水管后比对双端管网叠加层 | `MPShim` 开关全部生效无回弹；记录管网叠加层同步延迟或陈旧表现 |
| **TC-07** | `MP P2` (`[138]` / `[040]` / `[124]` / `[345]` / `[442]`) | 客机操作小人进入 `[138]` 异界副本传送门并退回主图；房主触发一次 Go Explore! 据点进图 | `Game.AddMap`/`DeinitAndRemoveMap` 全量重同步顺利完成无卡死断链，客机 `OnGUI` 0 异常 |
| **TC-08** | `MP P1`/`P2` (`[032]` ASF / `[048]` MintMenus / `[224]` PaintShop / `[052]` Achtung!) | 客机经 Mint Menus 建 ASF 储物架并存取物品、用 PaintShop 给墙体/衣服上色、用 Achtung! 拖拽阵型与强制工作 | 双端截图核对 ASF 动态物品显示与染色一致；Achtung! 命令同步落盘 |
| **TC-09** | `MP P1`/`P2` (`[284]` / `[285]` / `[346]` / `[041]` / `[022]`) | 客机在排班表、动物表、囚犯表（逐行模式）、KV 储存预设窗操作；房主新建教育课程后核查客机课表 | 表格勾选与排班实时同步；记录新建动态课程在客机是否需重连刷新 |
| **TC-10** | `SP-P1-03`/`08` & `SP-P2-01` (`[008]`/`[017]`/`[026]`/`[027]`/`[061]`/`[062]`) | 对比地图预览与落地实际地貌/矿脉科技等级；生成一次高点数骑乘袭击；双端铺设 NANAME 斜边地板与 Neat Edges 修边 | 地貌/矿石符合中世纪科技锁；骑乘袭击点数与坐骑正常；双端地板拼接无撕裂 |

---

## 第四部分：M1–M5 通用修复与双端实机全内容游玩验证及迭代记录

> **验收结论**：在完整保留 **568 / 568 模组**（0 删减、0 修改第三方模组原件）及严守 `AGENTS.md` §1/§2/§3（通用引擎层修复、零单 Mod 特判钩子、零硬依赖、零部署备份、隔离环境双端实机、随机多节点同步截图视觉审查与全盘 `launch.log` 门禁）前提下，已完成 **M1–M5 通用架构增强**、**5 轮全内容双端实机联机游玩（Wave 1–5）**、**3 轮外科手术式实机缺陷迭代修复（Iteration 1–3）** 及 **7 组双端同步 2560×1440 截图视觉一致验收（`S1`–`S5` + `S_IT2` + `S_IT3`）**。最终版本通过 **1,092 / 1,092 离线单元测试（0 警告 / 0 错误）**，双端握手 **`0 defsDiff`（`handshake=exact`）**，启动期 **`0` RimIris 负载序告警 / `0` TableButcher 遮罩图集告警 / `0` `Map_0` 跨引用告警 / `0` `HeraldryPawns` 告警**，且所有实机发现的 RimStream 缺陷均已闭环修复并复测通过。

### 4.1 最终部署与配置校验指纹（Iteration 3 收官基线）

| 验收维度 | 实测指纹 / 校验结果 |
| :--- | :--- |
| **部署方式（`AGENTS.md` §3）** | 经 `rimdeploy.py plan` → `rimdeploy.py apply` 全量原位覆盖（`11/11` 文件工作区 == 正式 `Mods\RimStream` SHA-256 严格一致，`unresolved=[]`，`removed=[]`，**`0` 历史副本/备份文件**） |
| **`RimStream.dll` SHA-256** | `C538C7DE4951E7BCC7C21FDE69C7A10FF31E485EB2B2A675F51D263896B4070E`（工作区与 `D:\Steam\steamapps\common\RimWorld\Mods\RimStream\1.7\Assemblies\RimStream.dll` 一致） |
| **`RimStreamChecks.BridgeTools.dll` SHA-256** | `3E276DF8C5DB5F0C228FD2B9632B8C938FD523C2B2D9655C8D1890598BCEE363`（工作区与部署一致） |
| **`ModsConfig.xml` SHA-256** | `6686C53A07525A385F9ED310004148077FA7826A24C35A3A4C44E433D9AC8ADA`（Host == Client == 固化快照三端一致，**568 / 568 模组**） |
| **第三方 `Config/Mod_*.xml` 对齐** | **42 / 42** 第三方模组配置 Host == Client SHA-256 一致（保留 `Mod_RimStream_RimStreamMod.xml`、`Prefs.xml`、`KeyPrefs.xml`、`Knowledge.xml` 独立） |
| **握手与兼容桥激活实证** | **`0 defsDiff`（`handshake=exact`，`mods=568`）**；双端同步激活 `0MultiplayerAPI` 通用桥（由 80 提升至 **82 sync methods**）、3 条 `MapVisualRegistry` VFX 通道（`ManaOdyssey` / `IsekaiCreatures` / `IsekaiLeveling`）、`VEF.Abilities`（3 hooks）、`VEF PipeSystem`（1 hook）、`VPE`（8 hooks）、`RimTalk`（9 hooks） |
| **编译与离线回归测试** | `dotnet build -c Release -warnaserror` **0 警告 / 0 错误**；`python Tests/run_offline.py`（8 套件全量）**`1092 / 1092 PASS`**（`Command 39`、`Gameplay 31`、`Native 6`、`Mirror 11`、`Net 488`、`Sync 246`、`UiBridgeTools 15`、`Universal 256`） |
| **Phase 1A 排序修复实机复核** | 双端冷启动 `launch.log` 均确认 **`RimIrisWarn = 0`**（`SP-P1-01` 清零）、**`TableButcherWarn = 0`**（`SP-P2-06` 清零） |

### 4.2 M1–M5 通用架构增强与 3 轮实机缺陷迭代修复台账

全部修改严格位于 RimStream 通用同步/隔离层，**零单 Mod 硬编码、零第三方 DLL 引用**，每轮修改均经独立代码审查（`@code-reviewer` APPROVED）、全量离线单测与双端实机复测闭环：

| 阶段 / 编号 | 目标文件（RimStream 通用层） | 实机发现的根因与通用修复方案 | 离线测试与实机复测结果 |
| :---: | :--- | :--- | :--- |
| **Phase 1B · M1** | `EntityLookup.cs`、`UniversalWindowSideEffectRelay.cs`、`MirrorClientPatches.cs` | 为 `ARCH-U20b` 增加既有主机 ID 实体检测（`WindowSpawnModeExistingEntity=2` + `EID1` 描述符 + `ThingOwner.NotifyRemoved` 与 `DropThingGroupsNear` 拦截 + 房主防克隆兜底），并在刷新追踪窗差分前先行恢复客机容器原位（防误删在册小人）；为不安全编辑器弹窗（IL 静态扫描）、`GameDataSaveLoader.SaveGame` 与 `DebugTools.curTool` 建立客机封锁 | `M1_TrackedContainerWindowUnload` 等回归通过；Wave 5 实机 `CryptosleepCasket` 殖民者总数 `6→6`（`0` 复制），`CharacterEditor`/`SaveGame`/`DebugTools` 客机安全拦截 `0` 报错 |
| **Phase 1B · M2** | `UniversalConfigDialogRelay.cs` | 解除 `ARCH-U15` 唯一绑定 Pawn 时的早退限制，使混合型窗口在提交 Pawn `ThingComp` 差分的同时合并提交全局有状态 `GameComponent`/`WorldComponent`/`MapComponent` 差分，并跳过被封锁的不安全编辑器窗 | `CompatM1ToM5Checks` 通过；Wave 3 & Iteration 2 实机 `Window_MagicTree` / `Window_Spellforge` 客机开启与交互 `0` 报错 |
| **Phase 1B · M3** | `UniversalIntentPatches.cs`、`MirrorDesignatorGuard.cs`、`NativeUniversalExecutors.cs` | 增补 fail-closed 客机本地只读 `Designator` 谓词（含核心基类链与外部副作用 IL 门控）；扩展 `IsExpandableBlueprintDesignator` 覆盖 `Planning`/`Prefab`/`Projection` 及 1.7 `PlanManager`（O(N) 原计划回滚）；增加 `DesignationManager.AddDesignation` 批处理中继与 PLAY-06 守卫、鼠标定位守卫与自定义 `Area` 绑定恢复 | Wave 1 实机验证 `Floor Pipette`、`Allow Tool`（`SelectSimilar`）纯客机本地执行 `0` 报错；`PlanningExtended` 经 Iteration 1 补全后全量同步 |
| **Phase 1B · M4** | `UniversalTransferableRelay.cs` | 扩展 `ARCH-U9` 支持 1–2 个 `WorldObject`/`WorldObjectComp` 宿主载货/拆分窗口（`ExecuteWorldCargoWindowAccept` + `IThingHolder` 树重建 + `WorldObjects` 脏通知） | Wave 5 实机客机在 `Dialog_SplitCaravan` 拆分 `Caravan 125`（`蜀枣的远行队`），`0.9s` 内房主生成并同步回 **`Caravan 126`（`芙蓉葵茶的远行队`）** |
| **Phase 1B · M5** | `MirrorClientPatches.cs`、`UniversalGizmoInteractionObserver.cs`、`UniversalRelayProtocol.cs`、`UniversalActionRelay.cs`、`MapDrawFrame.cs`、`MapDrawRelay.cs` | 为 `Game/Map/WorldComponentOnGUI` 统一包裹 3 错熔断器（零每帧分配）；新增 `UniversalGizmoInteractionObserver` 通用观测直继承 `Verse.Gizmo` 与有状态 `Command`；放宽 `UniversalRelayCodec` 并新增 `ThingSubObject=40` 实时子对象编码（`MPShim` 激活数 `80→82`）；`MapDrawRelay` 纳入 `GameComponentUpdate` 网格观测 | 5 轮游玩全程 `0` `ComponentOnGUI` 刷屏；`Simple Sidearms` 经 Iteration 2–3 完善后实机闭环通过 |
| **Iteration 1** (`26fc6013…`) | `ThingScribeSerializer.cs`、`UniversalIntentPatches.cs`、`NativeUniversalExecutors.cs` | **① Run 1 `Map_0` 跨引用丢失**：`CacheLiveHolderTree` 跨过 `MapParent→Map` 边界导致 `WorldObjects` 刷新时驱逐 `Map_0`（引发 `DD.RitualTracker`/`FerociousPawnTracker`/`IncidentWatcher` 告警）→ 禁止越界下钻、保护活体 `Map` 键并增补 `Map_*` O(Maps) 回退。<br>**② Run 1 `PlanningExtended` 被误抑制**：无拖拽程序调用下 `DesignateMultiCell` 依赖 `UI.MouseMapPosition` 返回 0 格落入抑制分支 → 拆分 `UsesClientOnlyMousePositionInSingleCell`、非拖拽时逐格展开并以 `IsMultiCell=false` 批重放自定义 `Plan*` 标记 | `1084/1084` PASS；Wave 1 实机 `PlanWalls`/`PlanFloors` 双向可见、`0` 抑制告警；后续全流程 **`Map_0` 跨引用告警 = `0`** |
| **Iteration 2** (`8c8089d3…`) | `MirrorDesignatorGuard.cs`、`UniversalIntentPatches.cs`、`NativeUniversalExecutors.cs`、`UniversalGizmoInteractionObserver.cs`、`ClientSyncApplier.cs`、`HostSyncPublisher.cs`、`SyncWireCodec.cs`、`SnapshotPawnCollections.cs`、`ThingScribeSerializer.cs` | **① Wave 2 DBH `SectionLayer_PipeOverlay` 每帧 NRE 刷屏（1,442× / +2.01 MB）与 `RemovePlumbing` 拒绝**：增补 `MapDrawer.DrawMapMesh` 异常终结器（连续 2 帧异常自动取消故障工具并仅报 1 次 `WarningOnce`）+ 通用非核心 `Designator` `Def` 模式字段同步（`$f:RemovalMode=sewagePipeStuff` 克隆并解析于房主）。<br>**② Wave 1–5 天气与室外温度滞冻（客机卡死 `4C 晴`）**：`ApplyTickSync` 锁步推进 `TileTemperaturesComp` 与 `WeatherManager.curWeatherAge`，`ComputeWeatherSignature` 混入 500-tick 过渡桶。<br>**③ Wave 1 `DubRoss.Designator_PaintFixtures` / `KCSG.Designator_ExportToXmlFromArea` 房主抛 `NotImplementedException`**：`HasUnimplementedCellDesignation` 抑制无效格点 RPC（另证实 `BamStructure` `HalfWoodWall` 为 XML 仅允石材/金属，非联机故障）。<br>**④ Wave 3 `IsekaiComponent` 暂停态同步滞后与 Wave 1–5 `HeraldryPawns` 25× 告警**：`MaxPawnCustomComps` 扩至 `256`、新增轮询式 `PollColonistCustomComps` 主动推送变化小人组件、将 `SnapshotPawnCollections` 孤儿小人剪枝扩展至 `WorldComponent`/`MapComponent` 并在房主出站 XML 过滤孤儿引用。<br>**⑤ Wave 4 `Simple Sidearms` 装备转移**：新增两阶段防丢件回滚 `ExecutePawnGearTransfer` 与客机缓存失效 | `1091/1091` PASS；Iteration 2 实机复核 **4/5 全部 100% PASS**：DBH `RemovalMode=null` 报错 **`1,442→0`**，真 UI `ProcessInput→FloatMenu→管道` 在房主成功标出全部 3 格 `Deconstruct`；天气/温度同步（`太阳耀斑 12C/11C`、虚假御寒警报消失）；`PaintFixtures`/`KCSG` `NotImplemented=0`、`HalfWoodWall`（花岗岩/钢）同步；`843` 暂停态即刻同步 `Lv 22 / Int 8 / pts 7` 且 **`HeraldryPawns` 告警 `25→0`** |
| **Iteration 3** (`c538c7de…`) | `UniversalIntentPatches.cs`、`UniversalGizmoInteractionObserver.cs` | **Wave 4 / Iteration 2 `Simple Sidearms` `Gizmo_SidearmsList` 仍未触发中继**：反编译实证 `RimBridgeUiWorkbench.QueueClick` 在 `EventType.Repaint` 触发按钮（及快捷键/自定义激活器/滚动画布偏移），绕过 `DrawGizmoGrid_Prefix` 事件门控，且 `[RimStreamSync] ExecutePawnGearTransfer` 缺 `NoInlining` 存在 Release JIT 内联风险 → 在既有 `Command.ProcessInput` 钩子上直接配对 `Command_ProcessInput_Finalizer`（0 新增 Harmony 目标，`_gridDepth` 防重入防双发），为 `ExecutePawnGearTransfer` 补 `[MethodImpl(MethodImplOptions.NoInlining)]`，并将 `DrawGizmoGrid_Prefix` 空间判定切换为屏幕坐标 `UI.MousePositionOnUIInverted.y` | **`1092/1092` PASS**；Iteration 3 实机客机点击 `Gizmo_SidearmsList` 切换 `511`（`杜英`）`钢制匕首→反曲弓`，**暂停态下即刻同步至房主**（主武器、背包、`D` 强征标、`搜寻并摧毁(远)`、`移动射击！` 双端完全一致，推进 25 Tick `0` 回弹，`室外 16C == 16C`） |

### 4.3 五轮双端实机全内容游玩覆盖表（Wave 1–5 + Iteration 2/3 复测）

| 轮次 | 测试主题与覆盖模组簇 | 双端核心交互实证与结果 |
| :---: | :--- | :--- |
| **Wave 1** | **中世纪核心、建筑、设计器与存储**（`Medieval Overhaul`、`VFE-M2`、`VFE Architecture`、`Outland`、`Gloomy`、`BamStructure`、`NANAME`、`Adaptive Storage`、`Standalone Hot Spring`、`ReplaceLib`、`Overlap Remover`、`Allow Tool`、`Floor Pipette`、`Planning Extended`、`Blueprints`、`Dubs Paint Shop`、`Mint Menus`、`Nice Health Tab` + `Compact Hediffs`） | 房主与客机协同搭建木板地、原木/斜角墙、中世纪门/工作台、货架/篮子、温泉与 `ReplaceLib` 覆建蓝图；客机 `Floor Pipette` 与 `Allow Tool`（`SelectSimilar`）纯本地生效；`PlanningExtended` `PlanWalls`/`PlanFloors`（Iteration 1 修复后）双向同步；`Nice Health Tab` + `Compact Hediffs` 双端同屏无错位；`DubRoss.Designator_PaintFixtures` / `KCSG` / `HalfWoodWall` 于 Iteration 2 闭环验证通过 |
| **Wave 2** | **旅馆、教育、卫生、烹饪、悬赏、盲盒、桌游、交易与对话**（`Hotels and Recreation`、`Progression: Education`、`Dubs Bad Hygiene`、`VCE - Stews`、`Tabletop Trove`、`Loot Boxes`、`Alpha Random`、`Simple Warrants`、`DynamicTradeInterface`、`RimTalk`、`PrisonerManagementPanel`、`Work`/`Schedule`） | 搭建 `RatkinAcademy` 教室与旅馆（2 客房床 + 活体旅客 `西玛斯波`）、桌游与炖锅；客机 `MPShim` 切换 `plumbingValve` 阀门无回弹、右键菜单指挥小人开启盲盒并掉落物品、`Work`/`Schedule`/`Hotel`/`Education`/`Prisoners`/`Warrants` 面板 0 报错、`RimTalk` 发送正常；暴露并经 Iteration 2 彻底修复 DBH `SectionLayer_PipeOverlay` 每帧 NRE（`1,442→0`）与 `RemovePlumbing` 真 UI 拆管同步 |
| **Wave 3** | **魔法、灵能、异世界 RPG、基因与种族外观**（`VPE` 8-hook 桥、`MANA ODYSSEY`、`ISEKAI RPG` + 3 条 `MapVisualRegistry` VFX、`Medieval Gene Assembler`、`Alpha Genes`、`Ratkin Alchemy+`、`Kiiro`、`AB's Head Apparel Tweaker`、`RimIris`、`Facial Animation`） | 授予 `VPE` 灵能（`ITab_Pawn_Psycasts` + `PsychicStatusGizmo` 双端同步）、唤醒 `MANA ODYSSEY` 法师（`ITab_ManaCore`、`Window_MagicTree`、`Window_Spellforge`、火球 VFX 与金色魔力光环双端可见）、搭建中世纪与古代基因广场、验证 `UAT`/`RimIris`/`NLFaceSelectTab` 0 报错；暴露并经 Iteration 2 修复 `IsekaiComponent` 暂停态主动同步（`843` `Lv 22 / Int 8 / pts 7` 即刻同步） |
| **Wave 4** | **战斗、副手热切、骑乘与奇幻遭遇战**（`Isekai Creatures`、`Yayo's Combat 3`、`Melee Animation`、`Blood`/`Gore`、`Simple Sidearms`、`Achtung!` `MPShim`、`Giddy-Up 2`、`RunAndGun`、`Search and Destroy`） | 触发 2 只敌对 `IsekaiGoblin_Runt` 遭遇战并推进 527 Tick 实机交战（近战接敌 + 远程齐射 + 驯服雪牛骑乘命令 + `Achtung!` 右键编队 + `RunAndGun` / `Search and Destroy` 开关），全程客机 **`0` 报错**；暴露 `Simple Sidearms` `Gizmo_SidearmsList` 切换漏传与天气/温度滞冻，分别于 Iteration 2（天气/温度）与 Iteration 3（`Command.ProcessInput` 直接观测）100% 修复并通过实机热切复测 |
| **Wave 5** | **大地图据点、多地图重同步与 P0/M1/M4 守卫**（`Vanilla Outposts Expanded`、`Dialog_SplitCaravan`、`Dialog_LoadTransporters`、`TC-07` 多地图、`Isekai Dungeons`、`CryptosleepCasket`、`CharacterEditor`、`SaveGame`、`DebugTools`） | **M4 实机通过**：客机拆分 `Caravan 125` 于 `0.9s` 内在房主生成并同步回 `Caravan 126`；**TC-07 实机通过**：`Game.AddMap` 触发 `23.4 MB` 全量快照并于 `3s` 内平滑切入 `mapCount=2`（`Map_0 ↔ Map_1` 双端切换 `0` `OnGUI` 报错）；**M1 实机通过**：低温休眠舱零小人复制（`6→6`），客机 `CharacterEditor`/`SaveGame`/`DebugTools` 拦截且 `0` `ComponentOnGUI` 刷屏 |

### 4.4 双端同步截图视觉一致性审查总表（7 组 2560×1440 实拍核验）

> **截图清理合规声明（`AGENTS.md` §2 铁律）**：全部 7 组共 14 张临时截图均已通过视觉检查工具逐对人工审视并核对完毕，验收收尾阶段已立即彻底删除全部临时截图与 scratch 文件（实测 `SCRATCH_REMAINING: 0`，仓库与 `.verify` 无本轮测试截图残留）。

| 节点 | 相机坐标 / 缩放 / Tick | 双端同屏核验焦点 | 视觉一致性判定与发现 |
| :---: | :--- | :--- | :--- |
| **`S1`** | `Map_0` `(114, 131)` · `rootSize=18` · `tick=8242` | 5 名鼠族殖民者、Wave 1 建筑/蓝图/斜角墙、`ReplaceLib`、`PlanningExtended` `PlanWalls`/`PlanFloors`、`1229` `ITab_Pawn_Health`（`Nice Health Tab` + `Compact Hediffs`）、`RimHUD`、Minimap | **PASS**：全部实体、建筑、规划格、健康面板与 UI 100% 像素对齐，0 粉块/缺图/文字裁切；同步捕获到客机室外温度滞留（`8C` vs `4C`） |
| **`S2`** | `Map_0` `(109, 107)` · `rootSize=16` · `tick=10064` | `RatkinAcademy` 教室/旅馆、客房床 `?` 标、桌游、DBH 水井/水塔/阀门/管道、炖锅、盲盒掉落物、殖民者、信件与 Gizmo | **PASS（视觉一致）**：画面 100% 一致，0 粉块/缺图；同步记录 Wave 2 客机 `Designator_RemovePlumbing` 选中期 DBH `PipeOverlay` 刷屏并排入 Iteration 2 |
| **`S3`** | `Map_0` `(123, 108)` · `rootSize=16` · `tick=10621` | 魔法/基因/异世界广场、`DDJY_TransmutationCircle`、`1225` `ITab_ManaCore`（`魔力核心 82/82`）、`VPE` `PsychicStatusGizmo`、`芫荽` 金色魔力光环、`升级了!` 信件 | **PASS**：建筑、道具、`ITab_ManaCore`、光环与信件完全一致，0 粉块/缺图；仅记录房主单帧升级特效与 `Interaction Bubbles` 瞬时气泡未镜像 |
| **`S4`** | `Map_0` `(128, 108)` · `rootSize=16` · `tick=11627` | 527 Tick 实机交战后 `秋葵`/`马兰花` 与敌对 `IsekaiGoblin_Runt`、底栏 `Gizmo_SidearmsList`、天气与室外温度 HUD | **实拍捕获 2 项真实差异并推动 Iteration 2–3 修复**：角色与哥布林站位 100% 对齐、0 粉块/缺图，但清晰暴露 ① `秋葵` 武器分歧（房主 `反曲弓` vs 客机 `钢制匕首`）；② 天气/温度分歧（房主 `雾雨 11C` vs 客机 `晴 4C`） |
| **`S5`** | `Map_0` `(118, 115)` · `rootSize=18` · `tick=12546` | 全景覆盖 Wave 1–5 殖民地、顶栏 9 名殖民者（含 `Map_1` `电矢` 与 M4 新拆分 `Caravan 126` `芙蓉葵茶`）、`CryptosleepCasket40758`、`TC-07` 重同步后状态 | **100% PASS**：9 殖民者顶栏、5 轮全部建筑与实体、天气（双端 `雾雨`）与 UI 完美对齐，0 粉块/缺图 |
| **`S_IT2`** | `Map_0` `(99, 102)` · `rootSize=16` · `tick=3084` | Iteration 2 复测：DBH 3 格 `Deconstruct` 标、`HalfWoodWall`（花岗岩/钢）、`太阳耀斑` 与室外温度（`12C` vs `11C`，无虚假御寒警报）、`835` `Gizmo_SidearmsList` | **4/5 PASS + 定位最终 1 项**：Fix #1/#3/#4/#5 视觉与日志全部闭环；唯 `835` 副手切换仍滞留客机，直接促成 Iteration 3 精准根治 |
| **`S_IT3`** | `Map_0` `(135, 127)` · `rootSize=16` · `tick=5825` | Iteration 3 最终收官复测：客机点击 `Gizmo_SidearmsList` 切换 `511`（`杜英`）`钢制匕首→反曲弓` 后推进 25 Tick | **100% 像素级 PASS**：双端 `511` 均显示 `装备: 反曲弓 (一般)`、弓图标 `D` 强征标、匕首入包、`搜寻并摧毁(远)`、`移动射击！` 与 **`室外 16C == 16C / 晴 / 8时 / FPS 60`**，0 粉块/缺图/错位 |

### 4.5 双端磁盘全量 `launch.log` 门禁指标汇总

| 运行阶段 / 区间 | `rimstream-host\launch.log`（字节 / 行增量 · `ERR` · `WARN`） | `rimstream-client\launch.log`（字节 / 行增量 · `ERR` · `WARN`） | 关键专项计数与门禁结论 |
| :--- | :--- | :--- | :--- |
| **Iteration 1 启动基线** | `522,303 B` / `6,555 L` · `ERR=0` · `WARN=272` | `299,042 B` / `4,004 L` · `ERR=0` · `WARN=145` | `RimIrisWarn=0`, `TableButcherWarn=0`, `Map0CrossRef=0`（消除 Run 1 `Map_0` 告警） |
| **Wave 1 增量（`S1`）** | `+3,423 B` / `+36 L` · **`ERR=0`** · `WARN=+3`（`PaintFixtures`×2、`KCSG`×1，已于 IT2 清零） | `+10,057 B` / `+85 L` · `ERR=+1`（纯第三方 `RimBridgeServer` 跨线程 `HaulExplicitly` 图标加载，0 RimStream 帧）· `WARN=+1` | `Map0CrossRef=0`, `PlanningExtended` 抑制告警 `=0`, `OnGUI` 刷屏 `=0` |
| **Wave 2 增量（`S2`）** | `+3,493 B` / `+44 L` · `ERR=+1`（第三方 `Loot Boxes_zh` 空行）· `WARN=+1`（`0` RimStream 错警） | `+2,014,691 B` / `+22,053 L` · **`ERR=+1,442`**（全为 DBH `SectionLayer_PipeOverlay` NRE）· `WARN=+11`（`HeraldryPawns`） | 实机精准捕获 2 项严重/高频问题，均已于 Iteration 2 彻底归零 |
| **Wave 3 增量（`S3`）** | `+3,705 B` / `+38 L` · `ERR=+1`（开发直刷 `MO_Grimoire` `CompBook` 空 `doers`）· **`WARN=0`** | `+19,861 B` / `+175 L` · **`ERR=0`** · `WARN=+8`（`HeraldryPawns`） | 魔法/灵能/基因/异世界全程客机 **`0` ERROR** |
| **Wave 4 增量（`S4`）** | `+4,603 B` / `+52 L` · `ERR=+3`（开发刷武器 `stuff=null`）· **`WARN=0`** | `+15,429 B` / `+138 L` · **`ERR=0`** · `WARN=+6`（`HeraldryPawns`×5、`MVCF`×1） | 527 Tick 实机战斗全程客机 **`0` ERROR** |
| **Wave 5 增量（`S5`）** | `+1,285 B` / `+18 L` · **`ERR=0`** · **`WARN=0`** | `+41,369 B` / `+777 L` · **`ERR=0`** · `WARN=+9`（`TC-07` `23.4 MB` 多地图快照 3s 切入） | 多地图重同步 + M1/M4 验证双端 **`0` ERROR** |
| **Iteration 2 复测增量（`S_IT2`）** | `415,094→417,482 B` (`+2,388 B` / `+30 L`) · `ERR=+1`（开发刷匕首 `stuff=null`）· **`WARN=0`** | `305,839→310,178 B` (`+4,339 B` / `+45 L`) · **`ERR=0`** · `WARN=+2`（含 1 条预期 DBH 故障熔断取消提示） | **DBH 报错 `1,442→0`、`HeraldryPawns` `25→0`、`PaintFixtures`/`KCSG` `3→0`、`Map0=0`** |
| **Iteration 3 最终收官（`S_IT3`）** | `513,423→519,523 B` (`+6,100 B` / `+67 L`) · `ERR=+1`（开发刷匕首 `stuff=null`）· `WARN=+1`（预期 `MVCF` 换刀提示） | `300,684→304,975 B` (`+4,291 B` / `+46 L`) · **`ERR=0`** · `WARN=+1`（同步对应 `MVCF` 换刀提示） | **全盘 `RimIris=0` / `TableButcher=0` / `Map0=0` / `Heraldry=0` / `RimStream ERR=0` / `RimStream WARN=0`；收尾无保存退回主菜单并经 `localhost:8095` 安全停机（`status=stopped`，0 残留进程）** |
