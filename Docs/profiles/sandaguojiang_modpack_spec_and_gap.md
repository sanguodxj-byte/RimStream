# 客户整合包需求拆解、科技锁审查与参考排序对标方案（三哒锅酱）

- **文档版本**：v4.1（已完成四批全量对齐 + **v4.1 Item 3 功能重叠精简与 Item 4 磁盘瑕疵清零**：402 基座保留 + 73 项第三批 1.7 原生增补保留 + 93 项第四批 1.6 实机排雷通过增补 = **568 项**，经 RimWorld 1.7 实机冷启动 + 读档 + 60 帧实时步进 + 保留项探针全量验收；客户明确决策保留 Item 1 魔法/异世界 RPG 体系以强敌对冲）
- **需求来源**：三哒锅酱（2026-12-14；2026-12-17 追加指令：大量 1.6 模组实际支持 1.7，按实际报错来；保留魔法/异世界 RPG 体系以强敌对冲；执行巡检第 3/4 项重叠精简与磁盘清理）
- **目标平台**：RimWorld 1.7（Waylith）+ `RimStream` 主机权威镜像世界联机架构
- **当前双端对齐配置**：[ModsConfig.xml (Host)](file:///D:/rimmod/RimStream/.verify/host-runtime/Config/ModsConfig.xml) / [ModsConfig.xml (Client)](file:///D:/rimmod/RimStream/.verify/client-runtime/Config/ModsConfig.xml) / [全量 568 项模组目录与健康巡检报告](file:///D:/rimmod/RimStream/docs/profiles/sandaguojiang_modlist_catalog.md)（双端严格同步 **568** 项 = **402 项基座保留** + **73 项第三批 1.7 精选增补保留**（50 核心 + 23 项 0-DLL 汉化包）+ **93 项第四批 1.6 实机排雷通过增补**（67 核心 + 26 项 0-DLL 汉化包），总构成 **434 核心与功能模组 + 134 项中文汉化包**，较 v4.0 574 项精简 Item 3 功能重叠 6 项；双端 `ModsConfig.xml` SHA-256 严格一致：`C5AE714171843FD38D89B74F2E89D27F27290B9167D32B327DFF5F432424CA89`；`RimStream.dll` 双端严格一致：`73BC3F9979A799CB37AB1531225BAA18DC40B8A42F8B3EC0AE2201F9C7F7F910`；静态校验 `MissingDeps=0`、`DepsLoadedAfterConsumer=0`、`Incompats=0`、`OrderViolations=0`、`InvariantViolations=0`、`DuplicatePackageIds=0`、`OrphanZhPacks=0`、`ZhBeforeTarget=0`、`DiskMissing=0`、`VdfMissing=0`、`DuplicateWorkshopFoldersForActive=0`；实机 1.7 冷启动 **`568/568` 全量激活、`0` 启动红字、`0` `CuringSnack` WARN/ERROR（总启动 WARN `148`，较 574 态 `-2`）、读档 `0` 短哈希碰撞红字、60 帧实时步进 `0` 报错**）
- **固化快照归档**：[sandaguojiang_570_frozen/](file:///D:/rimmod/RimStream/docs/profiles/sandaguojiang_570_frozen/README.md)（含字节级锁定 [ModsConfig.xml](file:///D:/rimmod/RimStream/docs/profiles/sandaguojiang_570_frozen/ModsConfig.xml)、标准 [sandaguojiang_570.rml](file:///D:/rimmod/RimStream/docs/profiles/sandaguojiang_570_frozen/sandaguojiang_570.rml) 与 [manifest.lock.json](file:///D:/rimmod/RimStream/docs/profiles/sandaguojiang_570_frozen/manifest.lock.json)，联机指纹 `fp=B4484861716D`）
- **参考清单**：`莱莱的中世纪鼠鼠1.6.2.rml`（447 项单机 1.6 参考包，**严格仅用于对照筛选增补，严禁以 RML 重建基座**；原始对标统计为与初期 398 项重合 135 项、`[OFF]` 68 项、`[NEW]` 244 项）
- **核心裁决规则（五条并行）**：
  1. **优先级严格按 `必要条件 (M1–M3) → S → A+ → A → B → C`**：低优先级与必要条件冲突时直接裁剪。
  2. **科技锁可锁即不管（不误杀）**：经反编译核验 `World Tech Level`（`m00nl1ght.worldtechlevel`，3414187030，1.7 原生支持）规则——凡高科物品/派系/电力建筑已通过 `techLevel > Medieval`、`researchPrerequisites`（工业及以上前置）或 `CompProperties_Power` 被科技锁自动屏蔽的 Mod，**直接保留不管，无需移除**。
  3. **外观类全部不管（零误杀）**：凡属于**服装、家具、建筑装饰/摆件、发型、贴图/视觉美化**等纯外观类 Mod，只要无报错、不超模，**全部免清理、直接保留/按需增补**。
  4. **仅排除影响「实际游戏进程 / 平衡 / 稳定」的项**：只移除会干扰中世纪实际玩法进程（叙事者/派系/现代任务经济/深海异形玩法等，且无中世纪补丁、无法被科技锁屏蔽），以及违背 **M1（1.7 报错/断链）** 或 **M2（无脑超模）** 的 Mod。
  5. **1.6 模组按实机报错实证裁决（不凭版本号一刀切）**：不因缺少 `1.7` 标签提前拒收客户需求模组；先订阅纳入隔离环境执行 RimWorld 1.7 实机冷启动、读档与实时步进排雷——能通过加载排序根治的保留，仅精确剔除在 1.7 实机确实抛出异常/报错的项（本轮 100 项候选中 **93 项实机 0 报错通过**，仅 **7 项**因实机报错移除）。
- **待补充外部参考帖**：
  - 贴吧参考帖 1（家具/装饰）：`https://tieba.baidu.com/p/10919277683`
  - 贴吧参考帖 2（整合包清单）：`https://tieba.baidu.com/p/11115788160`
  - *(公开搜索引擎未收录上述两帖正文快照；目前已先以《莱莱的中世纪鼠鼠1.6.2.rml》作为实操参考清单完成全量对标。)*

---

## 一、需求精细化拆解

### 1.1 必要条件（红线门禁，一票否决）

| 编号 | 必要条件 | 可验证工程指标 / 选型门禁 |
| :--- | :--- | :--- |
| **M1** | **联机稳定性（含长存档防断连）** | 1. 杜绝高频 `OnGUI` / `Tick` 报错与 `WARN` 刷屏；<br>2. 避免强依赖客户端本地状态/不兼容 1.7 Waylith 的 1.6 老式性能/Tick 魔改 Mod；<br>3. 配备 1.7 长存档护航（`Better GC`、`Savegame Shrinker`、`Dubs Performance Analyzer`），配合 `Elite Raid` 控制中后期袭击单位总数以保护 TPS 与同步帧率。 |
| **M2** | **原版硬核体验与数值平衡（拒绝无脑超模）** | 1. 玩家偏好高难度（类 CK3 非常困难），**严禁无代价数值碾压/突破上限超模 Mod**（例如打破 20 级上限的 `EndlessGrowth`、25x 肉量/0.95 护甲类超模特质）；<br>2. **强成长 ↔ 强敌人对冲**：经客户 2026-12-17 明确决策，完整保留基座魔法/异世界 RPG 体系（`VPE` + `MANA ODYSSEY` + `ISEKAI RPG` + `RimFantasy`），配合需求 #3 **关闭入侵点数上限**（`Unlimited Threat Scale`）、`Elite Raid Plus` 及多系高危强敌/巨龙/异象实现高压攻防对冲。 |
| **M3** | **原版融洽画风 + 科技锁保障中世纪进程** | 1. 美术基线对标 **`Vanilla Expanded`** 与 **`Medieval Overhaul`**，拒绝粗制滥造；<br>2. **双豁免规则**：① 可被 `World Tech Level (Medieval)` 自动锁死的工业/太空/电力项**不管**；② **所有外观类（服装/家具/装饰/发型/贴图）全部不管**；仅排除会穿透科技锁并影响**实际游戏进程**的非中世纪玩法项。 |

### 1.2 核心玩法画像与整包指标

| 编号 | 维度 | 具体拆解 |
| :--- | :--- | :--- |
| **R1** | **模组规模与丰富度** | 有效模组数 **250+ 不封顶**（当前四批全量对齐 + v4.1 Item 3 功能重叠精简落地 **568 项**，均经 1.7 实机 `0` 启动红字、`0` 读档短哈希碰撞、`0` 步进报错验证）。 |
| **R2** | **女方核心玩法（建家 & 养成）** | 1. **高颜值中世纪建家**：家具、墙饰/桌饰、花园庭院、斜角墙、楼梯、双层床、温泉、古风建筑、地板、染色；<br>2. **养成与家族**：多精致种族、儿童教育、繁育、联姻外交、基因收集遗传、恋爱交互、遗物/食材/美酒图鉴。 |
| **R3** | **男方核心玩法（抽奖 & 赌博 & 爽感战斗）** | 1. **高上头随机与抽奖（中世纪适配）**：开盲盒（`Loot Boxes`）、特质稀有度染色 + 扩充大特质池、钓鱼宝箱、随机遗物/地牢寻宝、中世纪酒馆桌面博弈（`Tabletop Trove`）；<br>2. **硬核且爽的战斗**：精英化袭击（`Elite Raid`）、近战武器动画与打击音效（`Melee Animation` + `Blood Animations`）、骑乘作战（`Giddy-Up 2`）、副手切换（`Simple Sidearms`）、巨龙/奇幻巨兽/中世纪地牢讨伐；<br>3. **无上限入侵**：不压财富、越富越刺激。 |
| **R4** | **全 DLC 兼容** | 完整兼容 **Core + Royalty + Ideology + Biotech + Anomaly + Odyssey**，并通过 `Fantasy Biotech` + `Medieval Gene Assembler` + `Medieval Anomaly Tweak` 等把 Biotech/Anomaly 完整中世纪化。 |

---

## 二、`World Tech Level` 科技锁核验结论（哪些不用管 vs 哪些必须删）

经对 `3414187030\1.7\Lunar\Components\WorldTechLevel.dll` 与 `1.7\Defs\TechLevels_*.xml` 实测分析：
- **可自动锁死（Locked by WTL）**：`ThingDef`（含 `techLevel > Medieval`、`researchPrerequisites` 指向工业及以上科技、或含 `CompProperties_Power` 的用电建筑）、`ResearchProjectDef`、`FactionDef`、`PawnKindDef`、`IncidentDef`、`QuestScriptDef`、`RaidStrategyDef`、`SitePartDef`、`TerrainDef`、`BackstoryDef`、`TraitDef`、`MemeDef`、`PreceptDef`、`XenotypeDef`、`TileMutatorDef`、`WorldGenStepDef`、`GenStepDef`。
- **无法锁死（Leaks past WTL）**：`HairDef`、`StorytellerDef`、`MainButtonDef`，以及未标记 `techLevel` 且无工业前置/无电力的 `ThingDef`（`req=[]` 或 `Neolithic` / `ComplexFurniture` / `ComplexClothing` / `Smithing`）。

### 2.1 确认可被科技锁限制 → **直接保留不管**（共 16 组）

> 以下 Mod 此前在严格静态扫 XML 时看似含高科标签，但经逐文件核验其高科部分会被 `World Tech Level (Medieval)` 自动过滤，且剩余中世纪内容均自然可用（其中多项在参考清单《莱莱的中世纪鼠鼠1.6.2.rml》中也原样保留）：

| Mod | 科技锁实测明细 | 结论 |
| :--- | :--- | :--- |
| **`Vanilla Weapons Expanded`** (`vanillaexpanded.vwe`) | 28 件现代枪械全带工业+前置（自动锁死）；仅剩 8 件中世纪冷兵器（战锤/战斧/戟/斧） | ✅ **不管，保留** |
| **`Vanilla Apparel Expanded`** (`vanillaexpanded.vappe`) | 30 件工业现代服饰全锁死；仅剩 7 件中世纪服饰（靴/束腰外衣/罩衫/围裙） | ✅ **不管，保留** |
| **`Vanilla Furniture Expanded` + `VFE - Farming`** | 电力/水培等 23 项带电或工业前置全锁死；仅剩木凳/坐垫/石棺/木花箱/稻草人（RML 同留） | ✅ **不管，保留** |
| **`Vanilla Furniture Expanded - Props and Decor`** | 纯装饰菜单项，玩家只造木石装饰即可（RML `#41` 同留） | ✅ **不管，保留** |
| **`Adaptive Simple Storage` / `Ideology Storage` / `[sbz] Neat Storage`** | 现代油桶/罐体（`BiofuelRefining`）与现代枪架（`Machining`）自动锁死；留下的全是木桶/布袋/木箱/木展示桌（RML `#34/#361` 同留） | ✅ **不管，保留** |
| **`Dubs Bad Hygiene`** + **`Gerrymon's Medieval DBH Retexture`** | 40 项工业水电设备自动锁死，保留中世纪水井/木桶浴/茅厕与贴图重绘 | ✅ **不管，保留** |
| **`[OA]Ratkin Faction: Oberonia aurea`**（金雀花，S2） | 6 个 `Faction:Spacer` + 256 件高科物品 + 2 项电力建筑全被锁死（**97%+ 锁定**，仅 7 个杂项无标签） | ✅ **按 S2 核心保留**（若追求零杂项可效仿 RML 只开 OA 家具/基因/剧本） |
| **`Ratkin Weapons+`** (`bbb.ratkinweapon.morefailure`) | 30 件高科火器自动锁死，保留 36 件中世纪冷兵器与服饰（RML `#167` 同留） | ✅ **不管，保留** |
| **`Ratkin Underground+`** (`rku.ratkinunderground`) | `Faction:Industrial` + 26 件高科自动锁死（仅钻车/矿工帽 2 项无标签，影响极微） | ✅ **可保留**（轻度留意） |
| **`Ratkin Anomaly+`** (`fxz.ratkinanomaly.update`) | A5 点名难度项；中世纪扑克锡兵/怀表为主，高科仅 2 项自动锁死（RML `#249` 同留） | ✅ **不管，保留** |
| **`Kiiro Race`** (`ancot.kiirorace`) | 42 件高科自动锁死，保留 4 个中世纪派系与 272 件中世纪/女仆服饰；且 RML 发现存在 **`Kiiro Medieval Expansion`** 可补完（RML `#162/#164` 同留） | ✅ **保留 + 建议补中世纪扩展** |
| **`Milira Race` + `Milira Makeshift Medieval Patch`**（S2，本机 `[OFF]`） | 6 个 Ultra/Spacer 派系 + 52 高科 + 16 电力自动锁死，叠加本机已下载中世纪补丁提供 `Faction:Medieval` | ✅ **必须启用（S2 核心）** |
| **`VFE - Insectoids 2`** + **`Alpha Genes`** | `VFEI2` 锁死 Spacer 派系与 20 件高科反虫装备；`Alpha Genes` 锁死 26 件高科，仅留大剑/战斧/长弓且有 MO 补丁 | ✅ **不管，保留** |
| **`Hotels and Recreation`** (`robtrg.hotelsandrecreation`) | Industrial/Spacer 派系 + 14 高科 + 14 电力街机/老虎机/扭蛋机全带 `CompProperties_Power` 自动锁死；剩余 26 项旅馆功能可用 | ✅ **科技锁安全**（但 S4 优先评估换回 `Hospitality + Gastronomy`） |
| **`Hospitality: Casino`** (`adamas.hospitalitycasino`) | 6 台老虎机全带 `CompProperties_Power` 自动锁死 → 在中世纪下等于白装无效果 | ⚠️ **中世纪下全锁失效，没必要装**（改用中世纪赌桌/盲盒） |
| **`Rimstro`** (`lat.rimstro`) | 8 件电力厨电自动锁死，余下 16 件桌面摆件且属家具/装饰类 | ✅ **不管，保留** |
| **`Ponpeco Kids' Room` / `School Desk` / `Kids' Clothes`** | 外观/家具/服装类，不影响游戏进程 | ✅ **不管，保留** |
| **`Simple Warrants`** (`pb3n.simplewarrants`) | 实读 `Keyed.xml` 纠偏：**根本不现代！**是通用悬赏通缉令系统（赏金猎人/悬赏狩猎/驯兽/寻宝），收付款和交货靠访客/远行队，无需通讯台（运输舱仅可选） | ✅ **纠偏保留**（还能助力男方悬赏战斗乐趣） |
| **`Ocean Overhaul`** (`pigeaca.reefkin`，C9) | 实读 55 条科技纠偏：工业/太空深海线（潜水服/涡轮/飞镖枪/电子/重力船/采矿公司）可被科技锁自动锁死；留下的新石器/中世纪线主要是礁民、海带、贝壳水泥、珊瑚墙、鱼叉（仅附带气闸/循环呼吸器/电动鼓风/淤泥微电 4 项海底特化科技），且自带 `MoeLotl` 联动补丁 | ✅ **可保留**（不选海底地块基本不打扰陆地中世纪进程，客户 C9 点名想玩） |
| **`Flesh Hive`** (`hailuan.fleshhive`，C9) | 实读 13 条科技与 115 条 Def 纠偏：**一点都不现代！**纯 Anomaly 异象血肉怪/活体生物巢穴扩展（之前脚本误判是因为骨刺喷吐器官命名 `FH_Gun_BoneSpearSpitter`）；全包仅 2 件大怪内嵌武器标 `Spacer`。<br>**⚠️ 唯一真实问题是技术冲突**：实机 `launch.log` 存在 1 条启动短哈希碰撞 `ERROR`（`HCF_Blueprint_FH_FleshDoubleBed` 与 `Frame_VFE_Hydroponics_Tilable_NAWDiagonal` 均撞 `14767`） | ⚠️ **无时代冲突，仅看是否处理 `14767` 短哈希碰撞**（若保留需打个微型 XML 改名补丁或接受/隔离该蓝图，否则移除） |

### 2.2 最终必删清单 → **纠偏后仅剩 2 项硬必删 + 1 项叙事者提示**

| 序号 | PackageId / 名称 | 实测确凿问题 | 处理结论 |
| :---: | :--- | :--- | :--- |
| 1 | `slimesenpai.endlessgrowth`（EndlessGrowth） | 打破技能 20 级上限，直接违背客户 **M2（拒绝超模）** 红线 | ❌ **必删**（M2 红线） |
| 2 | `giwaffed.haulersdream`（Hauler's Dream） | 仅标 1.6（`incompatible version`），实机双端报 `WARN` 且触发过搬运报错 | ❌ **必删**（M1 稳定红线） |
| 3 | `vanillastorytellersexpanded.winstonwave`（VSE - Winston Waves） | **唯一真含工业/太空硬编码进程的 Mod**：奖励表直接写死空投 `ComponentIndustrial`（零部件）、`ComponentSpacer`（高级零部件）、5 名 `Mercenary_Gunner`（现代枪手雇佣兵）、`VVE_EngineBlock`，事件含 `VESWW_OrbitalBombardement`（轨道轰炸）与 `Spacer` 级酸化器。<br>*(注：仅在开档选用 Winston 当叙事者时生效，不选他不会触发，只多一个空投点图标。)* | ⚠️ **建议移除**（中世纪不会选他当叙事者，留着易误选破科技锁） |

> **同样因「穿透科技锁 + 核心内容被锁死成死重」而不应纳入的未启用候选项**：
> - `The Dead Man's Switch`（C1，19 件现代军帽军大衣 `req=DMS_EquipmentBasis` 泄漏，主体机甲被锁）
> - `Glitterworld Destroyer 5`（A5，32 件现代风衣/机械人偶泄漏，主体机械族被锁）
> - `Vanilla Genetics Expanded`（A3，18 个电力基因舱全被科技锁锁死导致玩法瘫痪，且有 6 件无科技标签的实验室信标/天线泄漏 → **由 RML 的 `Fantasy Biotech + Medieval Gene Assembler + Outland Genetics` 完美替代！**）
> - `RimCities`（C5，现代柏油城废墟地图生成不被 WTL 锁死）

---

## 三、按 `S → A+ → A → B → C` 逐项对标与最终对齐总览（568 项）

| 优先级 | 编号 | 客户需求 | 最终 568 项状态 | 合并科技锁规则、1.7 原生、1.6 实证通过增补与 v4.1 巡检治理后的落地结果 |
| :---: | :---: | :--- | :---: | :--- |
| **S** | **S1** | 中世纪大修（MO）及风味扩展 | ✅ 已拉满 | 基座保留 MO 27 项 + `MO: House Roxmont`；第三批新增 **`VFE - Medieval 2`** + zh、**`ReplaceLib`**、**`Medieval Overlap Remover`** + zh（自动将 `VFEM2_Wine` 替换为 `DankPyon_Wine`）、**`MO - Component Replacement Patch`**、**`Medieval Backstories Patch`**；第四批新增并实机验通 **`Medieval Anomaly Tweak`**、**`Medieval Repair`**、**`Hunting Traps` + zh**、**`Famine Food` + zh**、**`Simple Cape and Hood Retexture`**、**`Fantasy Quest Rewards Retexture`**（`House Sanguin / Finch.Blood` 因实机 7 条 1.7/VEF/MO 启动报错移除）；v4.1 移除旧版 `Medieval Overhaul Extra Signs`，保留独立重制版 **`Medieval Signs`**。 |
| **S** | **S2** | 鼠族全家桶（含金雀花/基因/服装/剧本/不秃头）、萌螈、米莉拉 | ✅ 全量达标 | 1. 基座含米莉拉中世纪全套 5 项 + `Ratkin Medieval Steel Patch` + 鼠族/金雀花/萌螈；<br>2. 第三批新增并验通 **`Ratkin Medievalization (3740036627)`**（排于 `Ratkin Weapons+` 之前消除 `DemomanPatch.xml` 冲突）；戴帽不秃头于 v4.1 Item 3 统一收敛为真 1.7 原生 **`AB's Head Apparel Tweaker (2990606008)`**（移除冗余 1.6 全局钩子 `Show Hair Under Stuff`）；<br>3. 第四批实机排雷验通 **`MoeLotl Faction Expand (3412260468)`** + **`MoeLotl-FactionExpand-MeleeAnimationPatch (3413342283)`**、**`Ratkin Auxiliary Framework` + `Ratkin BackStory Expanded`**、**`Ratkin Texture Upgrade` + `1.7 Patch`**、**`Show Me Your Eyes (Ratkin)`**（`Ratkin Lifestyle+` 因硬依赖旧版 `Solaris.FurnitureBase` 与基座 `gloomy.furniture.unified17` 互斥未引入）。 |
| **S** | **S3** | Dubs Bad Hygiene（卫生） | ✅ 已达标 | 基座完整版 + `Gerrymon's Medieval DBH Retexture`（高科水电自动被 WTL 锁死）。 |
| **S** | **S4** | Hospitality（旅馆 + 餐厅 + 赌博厅） | ✅ 保留基座方案 | 实测 `Hospitality + Cash Register + Gastronomy` 与基座 `Hotels and Recreation (3814336747)` 显式互斥（`incompatibleWith`），且 `Hospitality: Casino` 全被科技锁锁死；**遵循不破坏不可变基座原则保留 `Hotels and Recreation`**，娱乐博弈由 **`Loot Boxes`** + **`Tabletop Trove`** 补足（客户拍板项仍保留切换选项）。 |
| **S** | **S5** | VE 钓鱼、烹饪、寿司 | ✅ 全面补强 | 基座全齐（含钓鱼宝箱）；第三批新增 **`VCE - Stews`** + **`Fish Traps` + zh**；第四批新增并实机验通 **`Campfire Stews` + zh**（实机生成「原始粘土」）与 **`Fishing Spots and Angler Kits`**（实机生成「金钓竿」）。 |
| **A+** | **A+1** | RimTalk（主机调 API → 同步文字到客机） | ✅ 已达标 | 基座全齐 + `RimStream` 内置 `RimTalkCompatBridge.cs` 软反射桥。 |
| **A+** | **A+2** | 原版灵能扩展（VPE）或 RimWorld of Magic | ✅ 已拍板保留（强敌对冲） | **客户 2026-12-17 明确决策完整保留 Item 1 魔法与异世界 RPG 体系**（`VPE` + `MANA ODYSSEY` + `ISEKAI RPG` 全套 + `RimFantasy`，共 13 项），配合无上限入侵（`Unlimited Threat Scale`）、`Elite Raid Plus` 及多系高危强敌/巨龙/异象形成强成长 ↔ 强敌人对冲，568 项实机 0 报错共存。 |
| **A** | **A1** | Gloomy / 捕鱼 / 吸血鬼家具 + 高颜值中世纪建家 | ✅ 极度丰富 | 第三批已纳入 `Outland` 家具/地板、`Architecture of the Rim`、`Alpha Props`、`Epochs` 四件套、`Glowbug Jars`、`边缘仙路-炊耕百味`；第四批新增并实机验通 **`BamStructure` + zh**（排序 `[33]` 0 报错）、**`Gloomy Extra - Kitchen` + zh**（「边缘厨房」22 项）、**`Bunk Beds` + zh**、**`[1.7]边缘仙路-雕梁画栋`**（「仙路家具」52 + 「仙路生产」25）、**`[HRK] Medieval deathrest coffin` + zh**、**`[MUS] 吸血鬼死眠棺材床`** + **`Royalty Patch for [MUS]Gothicstyle Vampire Furniture`**（排序 `[170]` 0 报错）、**`Standalone Hot Spring` + zh + `Xeva Retexture`**、**`UNAGI Decorative Furniture` + zh + `Vanilla Apparel`**、**`Ponpeco Accessories` + zh**、**`Medieval Walls` + zh**、**`Decorative Cliffs` + zh**、**`[T] MoreFloors` + zh**、**`More animal beds` + zh**、**`Graphic Chair Overhaul 2` + zh**、**`Thrumbo Plushie` + zh**、**`Beautiful Outdoors`**、**`Door Mat` + zh**；v4.1 Item 3 精简移除重复的 `Small Hot Spring`、`UNAGI 温泉`（被 Xeva 100% 覆盖）与旧版 `Medieval Overhaul Extra Signs`，温泉统一为 `Standalone Hot Spring + Xeva Retexture + zh`、招牌统一为 `Medieval Signs`（`华夏扩展` 与 `Medieval Bunkbeds Retexture` 已于第四批因实机启动报错移除）。 |
| **A** | **A2** | VE 剧本与叙事者扩展 | ✅ 已达标 | 第一批已移除破科技锁的 `Winston Waves`，保留中世纪兼容叙事者体系。 |
| **A** | **A3** | Vanilla Genetics Expanded（基因体系） | ✅ 中世纪替代链完备 | 弃用电力瘫痪的 VGE；第三批已落 **`Medieval Gene Assembler`** + **`Tabula Rasa`** + **`Outland - Core / Genetics` + zh** + **`Better Gene Graphics Framework`**；第四批新增并实机验通 **`AFU Cosmetic Gene Expanded (2880942803)`** + **`[HRK] Medieval deathrest coffin` + zh** + **`Van's Retexture: Hemogen Vials / Organ jars`**；`Fantasy Biotech (3632363090)` 因实机与不可变基座 `Medieval Gene Assembler` 发生无保护 XML `DesignationCategoryDef` 重复删节点冲突（4 条启动报错）而按实机报错移除。 |
| **A** | **A4** | Biome 与动物扩展 | ✅ 全量拉满 | 基座 + 第三批 `More Vanilla Biomes` / `Biome Transitions` / `Mythic Ages: Megafauna Bestiary` 之上，第四批实机排雷验通 **`Dragons Descent (2026992161)` + zh**（实机验证「巢穴」建筑栏 5 项、设置面与生成「龙仙果」）与 **`Dusk Wood Biome (3560499511)` + zh**。 |
| **A** | **A5** | 难度类负正义 Mod | ✅ 已达标 | 基座保留 `VFE - Insectoids 2`、`Ratkin Anomaly+`、`MoeLotl: Rigor Mortis`、`Better Infestations`、`Unlimited Threat Scale`；第三批 **`Elite Raid Plus (3598139446)`** 替代旧版 `Elite Raid`；第四批叠加 **`Famine Food` + zh**（实机生成「木屑糊」）。 |
| **A** | **A6** | 酿酒扩展 | ✅ 已达标 | 基座 VBE + 咖啡茶 + MO 酿造链 + `VFE - Medieval 2` 蜜酒（经 `Overlap Remover` 去重）。 |
| **A** | **A7** | 更多高颜值种族 | ✅ 全量补齐 | 龙娘、玉兰、鼠族、萌螈、米莉拉、绮罗齐全；第四批实机排雷验通 **`Kiiro Medieval Expansion (3552593338)`** 与 **`绮罗名称拓展 (3567190141)`**。 |
| **A** | **A8** | 更多特质（含稀有度）+ 更多基因 + **男方抽奖赌博（R3）** | ✅ 全面拉满 | 第三批 **`Loot Boxes` + zh**、**`Misc Traits`**、**`Tabletop Trove` + zh**、**`Go Explore!` + zh** 之上，第四批实机排雷验通 **`耀星的特性拓展 / ShiningStars Trait Expanded (3335717889)`** 与 **`AFU Cosmetic Gene Expanded`**。 |
| **B** | **B1** | 贴图重置（堂丸）+ 新光影（RimIris） | ✅ 全量补齐 | 基座堂丸系列 + `RimIris Beta` + `Rustic Meal Retexture` + `Clean Textures` 之上，第四批实机验通 **`[TW1.6]堂丸贴图重置~服饰 (3255510656)`**、**`Ratkin Texture Upgrade` + `1.7 Patch`**、**`Standalone Hot Spring Retexture`**、**`Simple Cape and Hood Retexture`**、**`Van's Retexture`（血包/器官/帐篷三件套）**、**`Fantasy Quest Rewards Retexture`**、**`原版服饰渲染层修复 (3236976580)`**。 |
| **B** | **B2** | VI / Kirisaki 发型 + 其他发型 | ✅ VI 与 Kirisaki 全补齐 | 第三批 **`[VK]Star Rail Hair F/M`** + **`[VK]Twst Hair`** + **`UNAGI Vanilla Hairs`**（戴帽显发于 v4.1 Item 3 统一保留基座真 1.7 原生 **`AB's Head Apparel Tweaker`**）之上，第四批实机验通 **`Variety Hair (Continued) (3044217526)`**（原 1.0 `Kirisaki/Variety Hair 2006886792` 的 1.6 续作）、**`Kiri Senko's Hairstyles (3446262215)`**、**`[1.7]边缘仙路-雾鬓风鬟`** 与 **`Bill Doors' No Auto Hairstyle Change`**。 |
| **B** | **B3** | QoL（更好存储、袭击优化等） | ✅ 极度完善 | 第三批 `Allow Tool` / `No Center Drop Raids` / `PrisonerManagementPanel` / `Injured Carry` / `Elite Raid Plus` 之上，第四批实机验通 **`Smarter Deconstruction and Mining` + zh**、**`Smart Farming`**、**`Snap Out!`**、**`Stop, Drop, And Roll!`**、**`Ugh You Got Me`**、**`No Job Authors`**、**`Pawn Target Fix`**、**`Patricia's Moveable Monoliths` + zh**、**`Door Mat` + zh**，并补齐基座 `Stuff List` zh 与 `Non uno Pinata` zh。 |
| **B** | **B4** | Bionic Icons | ✅ 已达标 | 纯图标资源，无泄漏无冲突，保留。 |
| **B** | **B5** | Map Preview | ✅ 已达标 | 基座已启 + `Biome Transitions` + `Dusk Wood Biome` 实机验通。 |
| **B** | **B6** | 斜角墙、楼梯 | ✅ 已达标 | 基座 `NANAME` + `ReBuild` + `SimpleStairs` + `Architecture of the Rim (incl. corners)` + zh。 |
| **B** | **B7** | UI 美化（受伤/RPG 装备/伤害数字） | ✅ 全面补强 | 基座全齐 + 第四批实机验通 **`CM Color Coded Mood Bar`**、**`WeaponStats` + zh**（`Level Up!` 因 Pass 2 实机读档 NRE 移除）。 |
| **C** | **C1–C2** | 失能机关（DMS）/ Combat Extended | ✅ 轻量中世纪战斗替代 | 排除 DMS/CE；`Yayo's Combat 3` + `Melee Animation` + `Giddy-Up 2` + `Simple Sidearms` 均已实机验通。 |
| **C** | **C3** | 战斗/血液动画 | ✅ 全面补强 | 基座 `Blood Animations` + `Yayo Animation 1.7` + 第三批 `Melee Animation` 之上，第四批新增并实机验通 **`Gore Upon Dismemberment (2957877186)`** 与 **`MoeLotl-FactionExpand-MeleeAnimationPatch`**。 |
| **C** | **C4** | Alpha 系列 | ✅ 已达标 | 基座 `Alpha Genes` / `Random` + 第三批 `Alpha Memes` + `Alpha Props - Parks and Gardens`（+ zh）；排除科幻 `Alpha Mechs`。 |
| **C** | **C5** | RimCities / Outpost / 远行队冒险 | ✅ 全面补强 | 排除现代 `RimCities`；第三批 `Go Explore!` + `Vanilla Outposts Expanded` 之上，第四批新增并实机验通 **`Camping Tent`** + **`Van's Retexture: Camping tents`**（实机生成「野营行李」）与 **`VOEE: Ranch (Continued)` + zh**。 |
| **C** | **C6** | Romance on the Rim 类爱情/养成 | ✅ 全面补强 | 基座 + 第三批 **`Progression: Education`**（v4.1 Item 3 精简移除冗余的 `Pawn Education` + 孤儿汉化包后成为唯一统一教育体系）+ `VSIE` 之上，第四批实机验通 **`Diplomatic Marriage + (3222768517)`**、**`Wider Marriage Spot (3358393642)`** 与 **`We Are United` + zh**。 |
| **C** | **C7** | RimWar / Factional War | ⏸️ 暂缓 | 联机大地图同步风险高，暂缓纳入。 |
| **C** | **C8** | 更多 VE（优先带 `*`：**饮食多样性、愿望、故事背景、事件**） | ✅ 全面补齐 | 第三批 `VEE` / `VFE - Medieval 2` / `VCE - Stews` / `VOE` / `VIE - Relics` 之上，第四批实机验通 **`VIE - Icons and Symbols (2552609458)`** 与 **`VOEE: Ranch (Continued)` + zh**。 |
| **C** | **C9** | Flesh Hive / 海底世界 | ✅ 纠偏保留且 0 碰撞 | 基座保留 `Flesh Hive` 与 `Ocean Overhaul`（`pigeaca.reefkin` 尾置 `[443]` 已在 568 项实机读档复测确认 **0 短哈希碰撞**）。 |

---

## 四、参考清单《莱莱的中世纪鼠鼠1.6.2.rml》（447 项）排序架构与 1.7 联机适配

### 4.1 交叉统计概览
- **总条目**：447 项（来源游戏版本 `1.6.4633` 单机中世纪鼠鼠包）
- **与当前 398 项重合**：**135 项**（核心架构高度一致：HAR、MO、Ratkin、MoeLotl、Kiiro、RimTalk、VPE、VCE/VFE/VBE/VCEF、Gloomy、MUS 捕鱼/吸血鬼、World Tech Level、Trait Rarity Colors、堂丸贴图等均重合）
- **本机已下载但未启用 (`[OFF]`)**：**68 项**（其中大量已有 1.7 原生支持，可直接零下载启用）
- **未订阅新候选 (`[NEW]`)**：**244 项**（含汉化包；有效本体中筛出约 35–45 个直击三哒锅酱痛点的高价值中世纪 Mod）

### 4.2 参考排序架构（适配 RimWorld 1.7 + `RimStream` 四层加载顺序）

结合《莱莱的中世纪鼠鼠1.6.2.rml》的实测加载层级与 `RimStream` 1.7 联机要求，最终整合包应严格遵循以下 **四层排序骨架**：

```text
【Layer 0：引导、核心、全 DLC 与联机/底层框架】（对应 RML #1–#26）
  1. brrainz.harmony
  2. RimStream / RimBridgeServer（联机核心紧随 Harmony/Core 之后或按 RimStream 依赖位固定）
  3. Core → Royalty → Ideology → Biotech → Anomaly → Odyssey
  4. 底层框架：XML Extensions → Humanoid Alien Races → NewRatkinPlus（注意 1.7 仍用当前 1.7 版，勿切 RML 的 1.6 版）
     → HugsLib → Adaptive Storage Framework → Vanilla Expanded Framework → [NL] Facial Animation (+ Experimentals)
     → [SYR] Processor Framework → Better Gene Graphics Framework → Tabula Rasa / Outland Core / Ancot Library

【Layer 1：地形地貌、基础存储、中世纪世界观基座与旅馆经济链】（对应 RML #27–#95）
  5. 选图与地形：Map Preview → Geological Landforms → Biome Transitions → Dusk Wood / Gulden / More Vanilla Biomes
  6. 基础存储：Adaptive Primitive Storage → Adaptive Simple Storage → MO: Adaptive Storage → [sbz] Bookcase
  7. 中世纪主干（关键顺序！）：
     ★ Vanilla Factions Expanded - Medieval 2（必须排在 Medieval Overhaul 之前，对应 RML #44 → #45）
     → Medieval Overhaul → Medieval Overhaul: Royalty → MO 各家族/扩展（House Roxmont / Ignivar / Barbarians / Deep Vein / Signs）
  8. VE 家具/烹饪/钓鱼/灵能：VFE Core / Architect / Art / Farming / Props → VCE (+ Sushi / Bakery / Stews) → VCEF → VPE
  9. 旅馆与餐厅链（严格相对顺序，对应 RML #78–#82）：
     ★ Cash Register → Non uno Pinata → Hospitality (Continued) → Gastronomy (Continued) → Cash Register Retexture / Storefront

【Layer 2：内容主体 — 种族、家具、养成、战斗、事件、抽奖与 UI】（对应 RML #96–#335）
  10. 核心种族本体与扩展：
      - Ratkin 全家桶（Knights+ / Alchemy+ / Weapons+ / Anomaly+ / Lifestyle+ / Apparel / Hair / [OA] 系列）
      - Milira 全套（Race → FA → Gene Patch → Milira Makeshift Medieval Patch）
      - Kiiro 全套（Ancot → Kiiro Race → Gene Patch → Kiiro Medieval Expansion → FA → Events）
      - 龙娘（Gloomy Dragonian）、玉兰（Yuran）
  11. 高颜值建家装饰：Gloomy (+ Extra Kitchen)、Outland Furniture/More Floors、BamStructure、Architecture of the Rim、
      [MUS] 捕鱼/吸血鬼家具（+ Royalty Patch）、Alpha Props Parks、Epochs 系列、Tabletop Trove、边缘仙路、华夏扩展、温泉系列
  12. 养成/恋爱/社交/教育：Romance On The Rim、Vanilla Social Interactions Expanded、Pawn Education、Progression: Education、
      Diplomatic Marriage+、RimTalk (+ Event+ / Dialogue Patch / Interaction Bubbles / SpeakUp)
  13. 男方抽奖/战斗/事件：Loot Boxes、Trait Rarity Colors + VTE + Misc Traits + 耀星特性、Go Explore!、Vanilla Events Expanded、
      Expanded Incidents、Dragons Descent、Mythic Ages、Dark Ages (Beasts / Crypts / Tools)、Giddy-Up 2、Simple Sidearms、
      Melee Animation、Blood Animations、Yayo's Combat 3、Unlimited Threat Scale
  14. UI/QoL 与堂丸美化：RimHUD、RPG Inventory、Nice Health/Bill/Schedule Tab、Damage Indicators、Dubs Mint Menus/Minimap、
      堂丸全套（含服饰重置）、RimIris Beta、Clean Textures、Rustic Meal Retexture

【Layer 3：科技锁、中世纪全局转换/去重补丁、萌螈尾置与全量汉化层】（对应 RML #336–#447）
  ★ 关键排序原则（借鉴 RML 尾部设计）：
  15. World Tech Level（置于全部内容 Mod 之后，确保全局科技过滤覆盖所有 Mod！）
  16. Fantasy Biotech（紧随 World Tech Level 之后，对应 RML #336 → #337）
  17. 全局中世纪重绘、去重与转换补丁（靠后覆盖）：
      - Gerrymon's Medieval DBH Retexture / Bunk Beds Medieval Retexture / Simple Cape & Hood Retexture / Van's Hemogen & Organ Retextures
      - Medieval Overhaul - Component Replacement Patch / Medieval Anomaly Tweak / Medieval Backstories Patch
      - Medieval Overlap Remover（清重名/重复配方，对应 RML #403）
      - Medieval Gene Assembler（中世纪基因组装，对应 RML #405）
      - Ratkin Medieval Steel Patch + Ratkin Medieval+（鼠族全量中世纪覆盖，对应 RML #447）
      - [HRK] Medieval Deathrest Coffin + [MUS] 吸血鬼死眠棺材床
  18. 尾部兼容与性能护航：
      - MoeLotl 全套（RML 置于末尾以兼容 MeleeAnimationPatch，1.7 保持既有稳定位即可）、Elite Raid、Better GC、Savegame Shrinker
  19. 全部中文汉化包（zh-pack 统一放最底或紧随对应本体之后，确保不被英文覆盖）
```

> **⚠️ 从 1.6 RML 移植到 1.7 `RimStream` 时的 4 项「不可照搬」避坑项**：
> 1. **禁止照搬 1.6 老式性能/GC Mod**：RML 中的 `RuntimeGC [1.6] fork2`、`Performance Optimizer`、`Pick Up And Haul Unoffical (1.6)` 仅面向 1.6 单机，在 1.7 Waylith 联机下存在极高报错/破坏同步风险，**改用我们已验证的 1.7 原生 `Better GC` + `Savegame Shrinker`**。
> 2. **禁止照搬超模与去惩罚项**：RML 中的 `EndlessGrowth`、`Removes Skill Decay`、`Infinite apparel durability`、`Infinite Fishing` 直接违背客户 **M2（高难硬核/拒绝无脑超模）**，**坚决不启用**。
> 3. **禁止替换鼠族本体版本**：RML 第 12 项 `fxz.solaris.ratkinracemod.odyssey` 仅标 1.6，我们当前 1.7 实机已验证稳定版 `NewRatkinPlus` 应继续保留。
> 4. **仅标 1.6 的内容 Mod 需先做 1.7 启动与日志验收**：任何引入的新增 `[NEW]` 或 `[OFF]` 1.6 Mod（如 `MO: House Roxmont`、`Standalone Hot Spring`、`MoeLotl Faction Expand`）在加入最终清单前，均须经双端冷启动校验磁盘 `launch.log` 确认无红字/无高频黄字。

---

## 五、可执行落地清单（按优先级分批推进）

### 第一批：红字修复 + 清理（✅ 已实机验证清零）
1. ✅ **根因修复两类既有启动/读档红字（无需任何魔改补丁，纯加载顺序根治）**：
   - **`[Vanilla Expanded Framework] Ideology_PrePatches.xml` 2 条启动红字**：根因为 `[OA] 金雀花`（原第 61 位）排在 `Vanilla Expanded Framework`（原第 66 位）之前提前改掉了 `IdeoBuilding` 的 `Column` 节点；现已将 `Adaptive Storage Framework`（#32）→ `Vanilla Expanded Framework`（#33）前移至 Layer 0，实机验证 **0 红字**。
   - **`Hash collision 14767`（`Frame_VFE_Hydroponics_Tilable_NAWDiagonal` vs `HCF_Blueprint_FH_FleshDoubleBed`）读档红字**：反编译 `Mermaid.dll`（`Ocean Overhaul`）定位根因为 `pigeaca.reefkin`（原第 130 位）排在 `oels.nanamewalls`（原第 132 位）之前，其 `ShortHashGuard.Init()` 在 `NanameWallsWorker.GenerateDefs` 之前释放了 `14767` 并在读档切回 `Scheme.Game` 时撞车；现已将 `pigeaca.reefkin` 移至全部动态 Def 生成器之后，实机冷启动 + 读档 `MapFileCompressor.ThingsToSpawnAfterLoad()` + 实机生成 `FH_FleshDoubleBed`（血肉双人床）均 **0 碰撞红字**！
2. ✅ **已从双端隔离 `ModsConfig.xml` 移除**：`slimesenpai.endlessgrowth` + zh、`giwaffed.haulersdream` + zh、`vanillastorytellersexpanded.winstonwave` + zh。
3. ✅ **纠偏保留**：`hailuan.fleshhive`（已彻底无碰撞红字）、`pb3n.simplewarrants`、`pigeaca.reefkin`、全部外观类与科技锁可锁项。

### 第二批：本机补丁启用与 1.7 实机可靠性验收（✅ 已完成 13 项实机通过）
- ✅ **已启用并通过 1.7 实机冷启动（0 ERROR）+ 读档 + 游戏内生成/设置面验证（13 项，均可靠）**：
  - **S2 米莉拉中世纪全套（5 项）**：`Milira Race (3256974620)`、`Milira Race Facial Animation (3260848700)`、`Milira Race Gene Patch (3257000248)`、`[DG] Milira BodyPart Animation (3762460912)`、**`Milira Makeshift Medieval Patch (3822153942)`**（实机成功生成 `Milira_SunLightFuel`、`MiliraMedieval_IvoryCottonTowel`、`MiliraMedieval_AngelStatue`，`HarAnimate` 18 光环+4 羽翼与 `ForestCabinCQF`/`MedievalStart` Harmony 补丁全部正常加载，0 报错）。
  - **S2 鼠族中世纪钢补丁（1 项）**：**`Ratkin Medieval Steel Patch (3834120526)`**（实机启动确认：`swapped steel for iron ingot: 210 cost entries, 180 recipe ingredients. Rows: 248, enabled: 248`，无 `Ratkin Medievalization` 也可完整生效，0 报错）。
  - **S1 风味扩展（1 项）**：`Medieval Overhaul: House Roxmont (3526042587)`（虽仅标 1.6 但 RimWorld 1.7 自动回退加载 `1.6/` 目录成功，实机生成 `DankPyon_RoxberryStout` 罗克斯黑啤酒、`DankPyon_Apparel_FullPlate_Roxmont` 钢制连身板甲均正常含中文，0 报错）。
  - **A / B / C 实用 1.7 补丁（6 项）**：`Expanded Incidents (Continued) (2039064466)` + zh (`2039717021`)、`Rustic Meal Retexture (3453364177)`、`Food Poisoning Stack Fix (2843483188)`、`More Orders (3462617228)`、`Stuff List (Continued) (2798767227)`（全部 0 报错/0 警告）。
- 🚫 **实查 `About.xml` 明确不兼容/已弃用而拦截（避免踩坑）**：
  - **`Elite Raid (3492954974)`**：显式声明 `incompatibleWith: unlimitedthreatscale.1trickpwnyta`（与客户必关入侵上限冲突），且作者内置公告已停止维护并建议改用新版 **`Elite Raid Plus`**。
  - **`Hospitality (3509486825)` + `Cash Register (3509487668)` + `Gastronomy (3509488152)`**：与当前启用中的 `Hotels and Recreation (3814336747)` 显式互斥（`incompatibleWith`），需在决定替换旅馆方案时二选一。
  - **`MoeLotl Faction Expand (3412260468)`**：仅含 1.6 编译 DLL（无 1.7 构建），暂不混入。
- ✅ **原 10 项本机有缓存但未订阅的候选（均已在第三批完成订阅并入列 481 项、实机验通）**：`Vanilla Events Expanded` + zh、`Vanilla Social Interactions Expanded` + zh、`Yayo's Combat 3` + zh、`Go Explore!` + zh、`PrisonerManagementPanel`、`Injured Carry`。

### 第三批：最终双端对齐态（481 项 = 405 基座 + 76 项 1.7 实机验通增补，✅ 已完成）

#### 5.3.1 最终对齐配置与不可变基座原则
- **严守基座红线**：严格以我方已验证的 **405 项**为不可变基座（405/405 零删改完整保留），`莱莱的中世纪鼠鼠1.6.2.rml` **仅用于对照筛选增补，绝不以 RML 为基础重建**。
- **最终构成**：`405`（不可变基座）+ `60`（精选 1.7 增补，含 `ferny.ReplaceLib` 与 7 项配套汉化包）+ `16`（专项检索并经 XML/0-DLL 审计的中文汉化包）= **`481` 项**（按功能统计：**405 基座 + 53 核心内容模组 + 23 项 0-DLL 纯 XML 汉化包**）。
- **双端与程序集一致性**：
  - `ModsConfig.xml`（Host & Client 隔离配置完全一致）：**`481` 项**，SHA-256 `609F5F834DFC418A60DB20361E1F51919CCCB68878D1117B448BD22B1D655330`
  - 静态拓扑与元数据审计：`MissingDeps=0`、`Incompats=0`、`OrderViolations=0`、`InvariantViolations=0`、`DuplicatePackageIds=0`、`WorkshopDupFoldersForAdded=0`、`DepsLoadedAfterConsumer=0`；全部 481 项均已在活动 Steam 账号（`76561198051568347`）`294100_subscriptions.vdf` 订阅且落地磁盘。
  - `RimStream.dll`（工作区 `1.7\Assemblies\RimStream.dll` 与游戏目录 `Mods\RimStream\1.7\Assemblies\RimStream.dll` 严格一致，0 备份/残留 DLL）：SHA-256 `351A4CC95E51E6DCC40850C628D9F97E4F8C08A5E92EFE77669A77B5A116F073`
  - 关键实证排序不变量（0-indexed 实测位次）：
    - `adaptive.storage.framework` [32] → `oskarpotocki.vanillafactionsexpanded.core` [33] → `oark.ratkinfaction.oberoniaaurea` [63]（防止 VEF `Ideology_PrePatches.xml` 报错）
    - `unlimitedhugs.hugslib` [11] → `mlie.yayoscombat3` [51] → `solaris.ratkinracemod` [52]
    - `neronix17.toolbox` [86] → `neronix17.outland.core` [87] → Outland 各子模组 [241, 351, 357]
    - `oskarpotocki.vfe.medieval2` [90] → `dankpyon.medieval.overhaul` [92] → `amegakull.amertknmid` [115] → `bbb.ratkinweapon.morefailure` [116] → `xiayuan2004.ratkinmedievalsteelpatch` [119]（`Ratkin Medievalization` 排在 `Ratkin Weapons+` 之前，彻底消除 `DemomanPatch.xml` XPath 冲突）
    - `ferny.replacelib` [345] → `joeownage.overlap.remover` [346]（紧随 VFE-M2 与 MO 之后执行重叠替换）
    - `pigeaca.reefkin` [381]（位于全部 381 项非汉化模组及动态 Def 生成器之后、尾部汉化层 [382..480] 之前，彻底根治 `14767` 短哈希碰撞）

#### 5.3.2 全部 76 项新订阅且实机验通增补明细表

##### A. 53 项核心功能与内容模组

| 分类 | Workshop ID | `packageId` | 模组名称 | 1.7 状态与说明 |
| :---: | :---: | :--- | :--- | :--- |
| **S1** | `3444347874` | `OskarPotocki.VFE.Medieval2` | Vanilla Factions Expanded - Medieval 2 | 1.7 原生（`1.5,1.6,1.7`，2 DLL） |
| **S1** | `3417393194` | `ferny.ReplaceLib` | ReplaceLib | 1.7 原生（`1.5,1.6,1.7`，3 DLL；`Overlap Remover` 运行期替换底层） |
| **S1** | `3455187565` | `joeownage.overlap.remover` | Medieval Overlap Remover | 1.7 原生（`1.5,1.6,1.7`，0 DLL；实机验证运行期去重） |
| **S1** | `3170653412` | `GrassTypeFire.Medieval.BackstoriesPatch` | Medieval Backstories Patch | 1.7 原生（`1.4–1.7`，0 DLL；基座大汉化已覆盖） |
| **S1** | `3246144126` | `Jabba.MOComponentRep` | Medieval Overhaul - Component Replacement Patch - (Continued) | 1.7 原生（`1.4–1.7`，1 DLL） |
| **S2** | `3740036627` | `amegakull.AMErtknMid` | Ratkin Medievalization | 1.7 原生（`1.6,1.7`，0 DLL；排于 `Ratkin Weapons+` 前 0 报错） |
| **S2 / B2** | `3255379190` | `RaccoonCuddler.ShowHair` | Show Hair Under Stuff | 1.7 标称（单根 1.6 DLL；**v4.1 Item 3 已精简移除**，统一保留真 1.7 原生 `AB's Head Apparel Tweaker`） |
| **S5 / C8** | `2134312965` | `VanillaExpanded.VCookEStews` | Vanilla Cooking Expanded - Stews | 1.7 原生（`1.5–1.7`，0 DLL；基座 1.7 汉化已覆盖） |
| **S5** | `2594468074` | `warlocksforge.fishtraps` | Fish Traps | 1.7 原生（`1.3–1.7`，6 DLL） |
| **A3 / R4** | `3171518917` | `DDJY.MedievalGeneAssembler` | Medieval Gene Assembler | 1.7 原生（`1.4–1.7`，9 DLL；内置简中） |
| **A3 / A1** | `1660622094` | `neronix17.toolbox` | Tabula Rasa | 1.7 原生（`1.3–1.7`，15 DLL；Outland 前置，内置简中） |
| **A3 / A1** | `2755501685` | `Neronix17.Outland.Core` | Outland - Core | 1.7 原生（`1.3–1.7`，50 DLL） |
| **A3 / R2** | `2910172297` | `Neronix17.Outland.Genetics` | Outland - Genetics | 1.7 原生（`1.4–1.7`，18 DLL） |
| **A3 / R2** | `2880940958` | `telardo.BetterGeneGraphicsFramework` | Better Gene Graphics Framework | 1.7 原生（`1.4–1.7`，4 DLL） |
| **A8 / R3** | `3258852853` | `Mlie.LootBoxes` | Loot Boxes (Continued) | 1.7 原生（`1.0–1.7`，12 DLL；开箱抽奖核心） |
| **A8 / R3** | `3504061921` | `duz.misctraits` | Misc Traits | 1.7 原生（`1.4–1.7`，0 DLL；内置简中） |
| **A8 / R3** | `3262297105` | `SoulfulPumpkin.TabletopTroveUnofficial` | Tabletop Trove - Additional Joy Objects and Decor (Unofficial 1.7) | 1.7 原生（`1.2–1.7`，0 DLL；酒馆桌面博弈） |
| **A5 / M1 / R3** | `3598139446` | `trigger.eliteraidplus` | Elite Raid Plus | 1.7 原生（`1.6,1.7`，2 DLL；内置简中，替代旧版 `Elite Raid`） |
| **C3 / R3** | `2944488802` | `co.uk.epicguru.meleeanimation` | Melee Animation | 1.7 原生（`1.4–1.7`，61 DLL） |
| **C1–C2 / R3** | `3674332861` | `MemeGoddess.GiddyUp` | Giddy-Up 2 - Continued | 1.7 原生（`1.4–1.7`，4 DLL） |
| **C1–C2 / R3** | `3852840657` | `PeteTimesSix.SimpleSidearms` | Simple sidearms（1.7 Continue） | 1.7 原生（`1.1–1.7`，7 DLL；内置 1.7 简中） |
| **C1–C2 / R3** | `2854006492` | `Mlie.YayosCombat3` | Yayo's Combat 3 (Continued) | 1.7 原生（`1.1–1.7`，9 DLL） |
| **A4 / R3** | `3537788184` | `veterano.mythicages.megafaunabestiary` | Mythic Ages: Megafauna Bestiary | 1.7 原生（`1.6,1.7`，1 DLL） |
| **A8 / C5 / R3** | `1814100216` | `Albion.GoExplore` | Go Explore! | 1.7 原生（`1.0–1.7`，9 DLL） |
| **A1 / R2** | `2897435739` | `Neronix17.Outland.FurnitureAndDecor` | Outland - Furniture & Decor | 1.7 原生（`1.4–1.7`，0 DLL） |
| **A1 / R2** | `2873199953` | `Neronix17.Outland.MoreFloors` | Outland - More Floors | 1.7 原生（`1.4–1.7`，0 DLL） |
| **A1 / C4 / R2** | `3146268928` | `sarg.alphapropsparks` | Alpha Props - Parks and Gardens | 1.7 原生（`1.5–1.7`，0 DLL） |
| **A1 / B6 / R2** | `3330807313` | `EEG.Architecture` | Architecture of the Rim (incl. corners) | 1.7 原生（`1.5–1.7`，1 DLL） |
| **A1 / R2** | `3092351095` | `det.epochspottery` | Epochs - Pottery | 1.7 原生（`1.4–1.7`，0 DLL） |
| **A1 / R2** | `3072579620` | `det.epochsincense` | Epochs - Incense | 1.7 原生（`1.4–1.7`，0 DLL） |
| **A1 / R2** | `3336544632` | `det.epochspyrinth` | Epochs - Pyrinth | 1.7 原生（`1.5–1.7`，0 DLL） |
| **A1 / R2** | `3502180016` | `det.epochstallow` | Epochs - Tallow | 1.7 原生（`1.5–1.7`，0 DLL） |
| **A1 / R2** | `3556290113` | `Pineapple.GlowbugJars` | Glowbug Jars | 1.7 原生（`1.6,1.7`，2 DLL） |
| **A1 / R2** | `3171013935` | `zal.smallhotspring` | Small Hot Spring (Continued) | 1.7 原生（`1.4–1.7`，7 DLL；**v4.1 Item 3 已精简移除**，统一保留 `Standalone Hot Spring + Xeva`） |
| **A1 / R2** | `3280231285` | `UNAGI.OnsenminiMOD` | UNAGI MiniMOD うなぎの温泉 | 1.7 原生（`1.4–1.7`，0 DLL；**v4.1 Item 3 已精简移除**，原被 Xeva 100% 贴图覆盖） |
| **A1 / R2** | `3655458570` | `RI.RimImmortal.Farmcraft` | [1.7]边缘仙路-炊耕百味 RimImmortal-Farmcraft | 1.7 原生（`1.6,1.7`，2 DLL；原生中文） |
| **A4 / R2** | `1931453053` | `zylle.MoreVanillaBiomes` | More Vanilla Biomes | 1.7 原生（`1.0–1.7`，7 DLL；内置简中） |
| **A4 / B5** | `2814391846` | `m00nl1ght.GeologicalLandforms.BiomeTransitions` | Biome Transitions | 1.7 原生（`1.3–1.7`，0 DLL；基座 `2774968010` 已含 `BTKeys.xml`） |
| **C6 / R2** | `3590863552` | `ferny.ProgressionEducation` | Progression: Education | 1.7 原生（`1.6,1.7`，3 DLL） |
| **C6 / R2** | `2439736083` | `VanillaExpanded.VanillaSocialInteractionsExpanded` | Vanilla Social Interactions Expanded | 1.7 原生（`1.5–1.7`，3 DLL） |
| **B1** | `2865361569` | `IH.Clean.Textures` | Clean Textures | 0-DLL 纯贴图包（标 `1.3–1.6`，1.7 实机 0 报错加载） |
| **B2** | `3473753709` | `vk.starrail.f.hair` | [VK]Star Rail Hair/F | 1.7 原生（`1.5–1.7`，0 DLL；客户点名 VI 发型） |
| **B2** | `3473753871` | `vk.starrail.m.hair` | [VK]Star Rail Hair/M | 1.7 原生（`1.5–1.7`，0 DLL；客户点名 VI 发型） |
| **B2** | `2932972874` | `vk.twst.hair` | [VK]Twst Hair | 1.7 原生（`1.6,1.7`，0 DLL；客户点名 VI 发型） |
| **B2** | `3386935298` | `UNAGI.Hairs.B.Zibunyou` | UNAGI Vanilla Hairs うなぎのバニラ髪 | 1.7 原生（`1.4–1.7`，0 DLL） |
| **B3** | `3855600987` | `Baizhishuijing.AllowTool` | Allow Tool (1.7 Rebuild) | 1.7 原生（`1.7`，1 DLL） |
| **B3** | `2600535803` | `TheVillageGuy.NoDropCenterDropRaids.1` | No Center Drop Raids | 1.7 原生（`1.3–1.7`，0 DLL） |
| **B3** | `3523828989` | `radio14.PrisonerManagementPanel` | PrisonerManagementPanel(囚犯管理面板) | 1.7 原生（`1.5–1.7`，3 DLL；内置简中） |
| **B3** | `2413690575` | `Haecriver.InjuredCarry` | Injured Carry | 1.7 原生（`1.2–1.7`，6 DLL） |
| **C8** | `1938420742` | `VanillaExpanded.VEE` | Vanilla Events Expanded | 1.7 原生（`1.5–1.7`，4 DLL） |
| **C5 / C8** | `2688941031` | `vanillaexpanded.outposts` | Vanilla Outposts Expanded | 1.7 原生（`1.5–1.7`，5 DLL） |
| **C8 / R2** | `2564895018` | `VanillaExpanded.Ideo.RelicsAndArtifacts` | Vanilla Ideology Expanded - Relics and Artifacts | 1.7 原生（`1.5–1.7`，0 DLL） |
| **C4** | `2661356814` | `Sarg.AlphaMemes` | Alpha Memes | 1.7 原生（`1.6,1.7`，2 DLL） |

##### B. 23 项 0-DLL 纯 XML 中文汉化包（7 项随本体引入 + 16 项专项审计补齐）

> 全部 23 项汉化包均经磁盘审核：`0 DLLs`、`0 Defs/Patches`、全部 XML 经 `ElementTree` 语法解析零畸形、`0 incompatibleWith`、`0` 重复 `packageId`，统一置尾于对应本体之后。以下 4 项有问题的工坊候选汉化包已在审计阶段**主动拒绝并退订**：`3733266908`（`Neronix17.Outland.CHS`，夹带 4 个 1.6 DLL）、`3834560839`（`laiguai.ProgressionEducation.zh`，夹带 2 个 Harmony DLL，改用 0-DLL 版 `3591932807`）、`3562078351`（`Small Hot Spring_zh`，非法空格 `packageId` 与裸 HTML 标签）、`3750354429`（`InjuredCarryzh`，缺失 `<LanguageData>` 畸形 XML）。

| 分类 | Workshop ID | `packageId` | 汉化包名称 / 对应本体 | 1.7 状态 |
| :---: | :---: | :--- | :--- | :--- |
| **S1** | `3444927859` | `shavius.vfemedieval2.zh` | VFE - Medieval 2 zh pack（对应 `OskarPotocki.VFE.Medieval2`） | 1.7 原生（`1.5–1.7`，0 DLL） |
| **S1** | `3801090004` | `laiguai.Medieval.Overlap.Remover.zh` | Medieval Overlap Remover 简&繁汉化（对应 `joeownage.overlap.remover`） | 1.7 原生（`1.6,1.7`，0 DLL，实机验证） |
| **S5** | `2595846157` | `ZH.warlocksforge.fishtraps` | Fish Traps_zh（对应 `warlocksforge.fishtraps`） | 0-DLL 纯 XML（标 `1.3–1.6`，1.7 实机 0 报错） |
| **A3** | `3257288777` | `CN.Dinosaur.Outland.Genetics` | Outland - Genetics 简中（对应 `Neronix17.Outland.Genetics`） | 0-DLL 纯 XML（标 `1.4–1.6`，1.7 实机 0 报错） |
| **A8 / R3** | `2591581024` | `ZH.lanilor.lootboxes` | Loot Boxes_zh（对应 `Mlie.LootBoxes`，升级内置机翻为人工汉化） | 0-DLL 纯 XML（标 `1.0–1.6`，1.7 实机验证） |
| **A8 / R3** | `1964081349` | `RWZH.ChinesePack.TabletopTrove` | Tabletop Trove zh（对应 `SoulfulPumpkin.TabletopTroveUnofficial`） | 1.7 原生（`1.0–1.9`，0 DLL，实机验证） |
| **A8 / C5** | `1814831300` | `RWZH.ChinesePack.GoExplore` | Go Explore! zh-pack（对应 `Albion.GoExplore`） | 1.7 原生（`1.0–1.9`，0 DLL） |
| **C3 / R3** | `2946827690` | `ZH.co.uk.epicguru.meleeanimation` | Melee Animation_zh（对应 `co.uk.epicguru.meleeanimation`） | 0-DLL 纯 XML（标 `1.4–1.6`，1.7 实机 0 报错） |
| **C1–C2 / R3** | `3829061624` | `leafmeteor.giddyup2.zhcn` | Giddy-Up 2 简体中文补丁（对应 `MemeGoddess.GiddyUp`） | 1.7 原生（`1.6,1.7`，0 DLL） |
| **C1–C2 / R3** | `2122675053` | `shavius.yayocombat3.zh` | Yayo's Combat 3 zh pack（对应 `Mlie.YayosCombat3`） | 1.7 原生（`1.1–1.7`，0 DLL，实机验证） |
| **A4 / R3** | `3549162530` | `ChinesePack.veterano.mythicages.megafaunabestiary` | Mythic Ages: Megafauna Bestiary zh-pack | 1.7 原生（`1.2–1.9`，0 DLL，实机验证） |
| **A1 / R2** | `2961370499` | `spirit.OutlandMoreFloors.zht` | Outland - More Floors [zht+zh]（对应 `Neronix17.Outland.MoreFloors`） | 0-DLL 纯 XML（标 `1.4–1.6`，1.7 实机 0 报错） |
| **A1 / C4** | `3146838952` | `ZH.sarg.alphapropsparks` | Alpha Props_zh（对应 `sarg.alphapropsparks`） | 1.7 原生（`1.4–1.7`，0 DLL） |
| **A1 / B6** | `3535649323` | `mooncell.AOTR.ZH` | Architecture of the Rim (incl. corners) 中文汉化 | 0-DLL 纯 XML（标 `1.5,1.6`，1.7 实机 0 报错） |
| **A1 / R2** | `3458596790` | `Akiu.Epochs.zh` | Epochs Series zh-pack（对应 `det.epochs*` 四件套） | 0-DLL 纯 XML（标 `1.4–1.6`，1.7 实机 0 报错） |
| **A1 / R2** | `3559577206` | `GouSheng.glowbugjars.zh.75` | Glowbug Jars 简体中文汉化（对应 `Pineapple.GlowbugJars`） | 0-DLL 纯 XML（标 `1.6`，1.7 实机 0 报错） |
| **C6 / R2** | `3591932807` | `ferny.ProgressionEducation.zh` | Progression: Education 汉化（对应 `ferny.ProgressionEducation`） | 0-DLL 纯 XML（标 `1.5,1.6`，1.7 实机验证） |
| **C6 / R2** | `2440769267` | `RWZH.ChinesePack.VanillaSocialInteractionsExpanded` | Vanilla Social Interactions Expanded zh-pack | 1.7 原生（`1.0–1.9`，0 DLL） |
| **B3** | `2016725307` | `RWZH.ChinesePack.AllowTool` | Allow Tool zh-pack（对应 `Baizhishuijing.AllowTool`） | 1.7 原生（`1.0–1.9`，0 DLL，实机验证） |
| **C8** | `1938880416` | `RWZH.ChinesePack.VanillaExpandedVEE` | Vanilla Events Expanded zh-pack（对应 `VanillaExpanded.VEE`） | 1.7 原生（`1.4–1.9`，0 DLL） |
| **C5 / C8** | `2688962099` | `ZH.vanillaexpanded.outposts` | Vanilla Outposts Expanded_zh（对应 `vanillaexpanded.outposts`） | 1.7 原生（`1.3–1.8`，0 DLL） |
| **C8 / R2** | `2570297002` | `shavius.vie.zh` | Vanilla Ideology Expanded zh pack（对应 `VIE - Relics and Artifacts`） | 1.7 原生（`1.1–1.7`，0 DLL） |
| **C4** | `2710809189` | `ZH.Sarg.AlphaMemes` | Alpha Memes_zh（对应 `Sarg.AlphaMemes`） | 1.7 原生（`1.5–1.8`，0 DLL，实机验证） |

### 第四批：1.6 候选模组实机排雷与实证纳入（574 项 = 481 基座 + 93 项 1.6 实证通过增补，✅ 已完成）

#### 5.4.1 排雷原则、三轮实证闭环与最终对齐态
- **实证裁决原则**（执行用户指示「大量 1.6 模组实际支持 1.7，按实际报错来」）：在完整保留 **481 项不可变基座**（405 初始基座 + 76 项第三批 1.7 增补）的前提下，从参考 RML 与客户 S/A+/A/B/C/R2/R3 痛点中精选并订阅落地 **100 项** 1.6 候选模组（`72` 核心 + `28` 项 0-DLL 纯 XML 中文汉化包，经磁盘静态校验 `MissingDeps=0`、`Incompats=0`、`DuplicatePackageIds=0`、`383` 个汉化 XML 零畸形、全部进入活动 Steam 账号 `76561198051568347` `294100_subscriptions.vdf`），在隔离环境 `http://localhost:8095/mcp` 上执行三轮实机排雷：
  - **Pass 1（`581` 项冷启动）**：`581/581` 全量加载、**0 C#/Harmony/`MissingMethodException`/`TypeLoadException`**；`94/100` 新增模组零报错启动，全部 39 条启动 ERROR 精确定位至 6 个模组——其中 **2 项可通过加载排序根治并保留**（`Bammalting.bamstructure` 前置至 VEF 之前；`mingtuwuxiang.gothicdecorative` → `nm93.P.MUSGVF` 前置至 `accurex.medievalempireoverhaul` 之前），仅 **4 项核心 + 1 项孤儿汉化包**因真实 1.7 / 不可变基座冲突精确移除（`581 → 576`）。
  - **Pass 2（`576` 项冷启动 + 读档 + 120 帧步进）**：**启动 ERROR 清零（`0`）**，2 项排序修复全部验证无报错；读档 `ratkin_medieval_hotel_ep2_v2_end` 保持 **`0` 短哈希碰撞**且 120 帧步进 **`0` Tick/OnGUI 报错**，仅在读档 `FinalizeInit` 阶段捕获 1 项新增模组 C# NRE（`Krafs.LevelUp` `1701592470` + 孤儿汉化 `3457861400`），随即精确剥离（`576 → 574`）。
  - **Pass 3 / 3b（`574` 项最终复测与游戏内探针）**：**`574/574` 精确匹配、0 启动红字、读档 0 短哈希碰撞、0 新增模组读档/运行时报错、21 项设置面 + 51 个建筑栏 + 7/7 实机生成探针全部通过**。
- **最终双端对齐态与关键排序不变量（0-indexed 实测位次）**：
  - `ModsConfig.xml`（Host & Client 隔离配置严格一致）：**`574` 项**（`481` 基座 + `67` 实证核心 + `26` 实证纯 XML 汉化包），SHA-256 `FB1FC97A0CD39AB0E20F849454540C762DCA2B5CBDDEFACE55BBD4228BF3E9CE`。
  - `RimStream.dll`（工作区 `1.7\Assemblies\RimStream.dll` 与部署目录 `Mods\RimStream\1.7\Assemblies\RimStream.dll` 严格一致，0 残留/备份 DLL）：SHA-256 `73BC3F9979A799CB37AB1531225BAA18DC40B8A42F8B3EC0AE2201F9C7F7F910`。
  - 静态与 VDF 校验全零：`MissingBaseMods=0`、`MissingDeps=0`、`DepsLoadedAfterConsumer=0`、`Incompats=0`、`OrderViolations=0`、`InvariantViolations=0`、`DuplicatePackageIds=0`、`DiskMissing=0`、`VdfMissing=0`、`WorkshopDupFoldersForAdded=0`。
  - 关键实证排序位次：
    - `m00nl1ght.worldtechlevel` `[8]`；`unlimitedhugs.hugslib` `[11]` → `mlie.yayoscombat3` `[53]` → `solaris.ratkinracemod` `[54]`
    - `adaptive.storage.framework` `[32]` → **`bammalting.bamstructure` `[33]`** → `oskarpotocki.vanillafactionsexpanded.core` `[34]` → `oark.ratkinfaction.oberoniaaurea` `[65]`（Pass 2 排序修复：消除 `BamStructure` `IdeologyPatch.xml` 与 VEF `EndTable` 冲突）
    - `neronix17.toolbox` `[88]` → `neronix17.outland.core` `[89]`；`oskarpotocki.vfe.medieval2` `[92]` → `dankpyon.medieval.overhaul` `[94]` → `amegakull.amertknmid` `[118]` → `bbb.ratkinweapon.morefailure` `[119]` → `xiayuan2004.ratkinmedievalsteelpatch` `[122]`
    - **`mingtuwuxiang.gothicdecorative` `[169]` → `nm93.p.musgvf` `[170]` → `accurex.medievalempireoverhaul` `[171]`**（Pass 2 排序修复：消除 `MUSGVF` `2_VEF_compatibility.xml` 与中世纪帝国大修 `Drape` 冲突）
    - `ferny.replacelib` `[351]` → `joeownage.overlap.remover` `[352]`
    - **`pigeaca.reefkin` `[448]`**（位于全部 448 项非汉化模组与动态 Def 生成器 `[0..447]` 之后、全部 125 项尾部汉化包 `[449..573]` 之前，实机 574 项读档 0 短哈希碰撞）

#### 5.4.2 全部 93 项 1.6 实机排雷通过增补明细表（0 启动红字 / 0 读档红字 / 0 运行时报错）

##### A. 67 项实机通过的核心内容与功能模组

| 分类 | Workshop ID | `packageId` | 模组名称 | 标称版本 / DLL | 1.7 实机验证证据 |
| :---: | :---: | :--- | :--- | :--- | :--- |
| **A3 / A8 / R2** | `2880942803` | `JintuziLamian.Gene.XenoCosmetic` | AFU Cosmetic Gene Expanded | `1.4–1.6` / 0 DLL | 原第七节暂缓项解禁，位次 `[387]`，0 报错（内置简中） |
| **A4 / R3** | `2026992161` | `onyxae.dragonsdescent` | Dragons Descent | `1.1–1.6` / 7 DLL | 原第七节暂缓项解禁，位次 `[111]`，设置面 +「巢穴」建筑栏(5) + 实机生成 `DraconicAmbrosia`（「龙仙果」） |
| **A7 / S1** | `3552593338` | `Chougou.KiiroMedievalExpansion` | Kiiro Medieval Expansion | `1.6` / 0 DLL | 原第七节暂缓项解禁，位次 `[388]`，0 报错（内置简中） |
| **A8 / R3** | `3335717889` | `RimWorld.Trait.Expanded` | 耀星的特性拓展【ShiningStars Trait Expanded】 | `1.5,1.6` / 0 DLL | 原第七节暂缓项解禁，位次 `[389]`，0 报错（原生中文） |
| **S2** | `3412260468` | `HenTaiLoliTeam.Axolotl.FactionExpand` | MoeLotl Faction Expand | `1.5,1.6` / 4 DLL | 原第七节暂缓项解禁，位次 `[45]`，设置面正常挂载，0 报错（内置简中） |
| **S2 / C3** | `3413342283` | `Sanity.MoeLotlSeries.MeleeAnimation` | MoeLotl-FactionExpand-MeleeAnimationPatch | `1.5–1.7` / 0 DLL | 萌螈全系近战动画补丁，位次 `[390]`，0 报错 |
| **R4 / S1** | `3387270759` | `shuimohexian.MedievalAnomalyTweak` | Medieval Anomaly Tweak | `1.5,1.6` / 0 DLL | 异象中世纪适配补丁，位次 `[391]`，0 报错 |
| **S2** | `2928149707` | `DARKkai.RatkinExtensionFramework` | Ratkin Auxiliary Framework | `1.3–1.6` / 0 DLL | 鼠族扩展前置，位次 `[392]`，0 报错（内置简中） |
| **S2** | `3015200738` | `DARKkai.RatkinBackStoryExpanded` | Ratkin BackStory Expanded | `1.3–1.6` / 0 DLL | 鼠族背景扩展，位次 `[393]`，0 报错（内置简中） |
| **S2 / B1** | `3383002343` | `MoManaCha.RatkinTextureUpgrade` | Ratkin Texture Upgrade | `1.0–1.6` / 0 DLL | 鼠族高清贴图重置，位次 `[394]`，0 报错 |
| **S2 / B1** | `3840993159` | `YG.RatkinHD17` | Ratkin Texture Upgrade Version 1.7 Patch | `1.7` / 0 DLL | 鼠族高清 1.7 适配补丁，位次 `[395]`，0 报错 |
| **A1 / A3 / R4** | `2881104575` | `Harkon.BiotechAddOn.MedievalDeathrestCoffin` | [HRK] Medieval deathrest coffin | `1.5,1.6` / 0 DLL | 中世纪死眠棺材，位次 `[396]`，0 报错 |
| **A1 / R2 / R4** | `3261636943` | `XXK.CoffinBedCanBeDeathRest` | 哥特式吸血鬼家具--死眠棺材床 | `1.5,1.6` / 0 DLL | 吸血鬼死眠棺材床，位次 `[397]`，0 报错（原生中文） |
| **A1 / R2 / R4** | `3135383068` | `nm93.P.MUSGVF` | Royalty Patch for [MUS]Gothicstyle Vampire Furniture | `1.4–1.6` / 0 DLL | **Pass 2 排序修复**：位次 `[170]`（排于中世纪帝国大修 `[171]` 前），0 报错 |
| **A1 / R2** | `3584936871` | `Bammalting.bamstructure` | BamStructure | `1.6` / 36 DLL | **Pass 2 排序修复**：位次 `[33]`（排于 VEF `[34]` 前），设置面激活 + 实机生成 `TinyBeerBottle`（「啤酒瓶」） |
| **A1 / R2** | `3147698168` | `zal.gloomyextrakitchen` | Gloomy Extra - Kitchen (Continued) | `1.4–1.6` / 0 DLL | 位次 `[398]`，实机「边缘厨房」建筑栏(22) 正常激活，0 报错 |
| **A1 / R2** | `2961752749` | `Darknote.BunkBeds` | Bunk Beds | `1.4–1.6` / 3 DLL | 位次 `[399]`，设置面激活，0 报错（已单独剥离报错的第三方重绘补丁） |
| **A1 / R2** | `3478098371` | `RI.RimImmortal.Furniture` | [1.7]边缘仙路-雕梁画栋 RimImmortal-Furniture | `1.5–1.7` / 3 DLL | 位次 `[400]`，实机「仙路家具」(52) +「仙路生产」(25) 建筑栏激活（原生中文） |
| **B2 / R2** | `3265157569` | `RI.RimImmortals.Hairstyle` | [1.7]边缘仙路-雾鬓风鬟 RimImmortal-Hairstyle | `1.5–1.7` / 0 DLL | 位次 `[401]`，古风发型包，0 报错（原生中文） |
| **R2 / C6** | `3222768517` | `Ionfrigate12345.DiplomaticMarriagePlus` | Diplomatic Marriage + | `1.5,1.6` / 2 DLL | 位次 `[402]`，设置面正常挂载，0 报错 |
| **A4 / R2** | `3560499511` | `Okagrim.duskwood` | Dusk Wood Biome | `1.6` / 1 DLL | 位次 `[403]`，简中实机冷启动 + 读档 0 报错 |
| **B1** | `3255510656` | `TW.Tangs.Retexture.Apparel` | [TW1.6]堂丸贴图重置~服饰 Tang's~Retexture~Apparel | `1.4–1.6` / 0 DLL | 位次 `[404]`，堂丸服饰贴图重置，0 报错 |
| **A1 / R2** | `3298397484` | `ponpeco.PonpecoAccessories` | Ponpeco Accessories | `1.6` / 0 DLL | 位次 `[405]`，实机生成 `Apparel_PAETeardropEarrings`（「钢制PAE泪滴耳环」），0 报错 |
| **B2** | `3044217526` | `zal.varietyhair` | Variety Hair (Continued) | `1.4–1.6` / 0 DLL | 原 1.0 Kirisaki/Variety Hair (`2006886792`) 1.6 续作，位次 `[406]`，0 报错 |
| **B2** | `3446262215` | `KiriSenko.Textures.KiriHairstyles` | Kiri Senko's Hairstyles | `1.5,1.6` / 0 DLL | Kiri 风格发型包，位次 `[407]`，0 报错 |
| **A1 / R2** | `2883913520` | `kongkim.MedievalWalls` | Medieval Walls | `1.2–1.7` / 0 DLL | 位次 `[408]`，中世纪城墙，0 报错 |
| **A1 / R2** | `2453099145` | `Mlie.DecorativeCliffs` | Decorative Cliffs (Continued) | `1.1–1.7` / 0 DLL | 位次 `[409]`，实机「装饰性峭壁」建筑栏(23) 激活，0 报错 |
| **A1 / R2** | `2878200208` | `Telkir.TMods.MoreFloors` | [T] MoreFloors | `1.0–1.7` / 0 DLL | 位次 `[246]`，实机「地板(More Floors)」建筑栏(27) 激活，0 报错 |
| **A1 / R2** | `3107972819` | `Animal.BedsNew` | More animal beds | `1.4–1.7` / 1 DLL | 位次 `[410]`，0 报错 |
| **A1 / R2** | `2982680251` | `sicafe.chair.overhaul` | Graphic Chair Overhaul 2 | `1.3–1.7` / 7 DLL | 位次 `[411]`，设置面正常挂载，0 报错 |
| **A1 / R2** | `3379047800` | `UNAGI.Funiture.Build.window` | UNAGI Decorative Furniture | `1.5–1.7` / 0 DLL | 位次 `[412]`，实机「UNA家居」建筑栏(33) 激活，0 报错 |
| **A1 / R2** | `3245977854` | `UNAGI.apparel.B.Zibunyou` | UNAGI Vanilla Apparel うなぎのバニラ服 | `1.4–1.7` / 0 DLL | 位次 `[413]`，0 报错 |
| **A1 / R2** | `2205980094` | `balistafreak.StandaloneHotSpring` | Standalone Hot Spring | `1.1–1.6` / 73 DLL | 位次 `[414]`，73 个历史版本目录自动择 1.6 加载，0 报错 |
| **A1 / B1** | `2759464668` | `Xeva.HSRetexture.11` | Standalone Hot Spring Retexture | `1.1–1.7` / 0 DLL | 位次 `[415]`，温泉高清重绘，0 报错 |
| **B1 / S1** | `3543386604` | `Stokes.simplehoodcape` | Simple Cape and Hood Retexture | `1.6` / 0 DLL | 位次 `[416]`，斗篷与兜帽中世纪重绘，0 报错 |
| **B1 / A3** | `3453224032` | `sirvan.hemogentexture` | Van's Retexture : Hemogen Vials | `1.5–1.7` / 0 DLL | 位次 `[417]`，血包中世纪玻璃瓶重绘，0 报错 |
| **B1 / A3** | `3541295970` | `sirvan.organretexture` | Van's Retexture : Organ jars | `1.3–1.7` / 0 DLL | 位次 `[418]`，器官罐重绘，0 报错 |
| **B1 / S1** | `3444852216` | `Serek.FantasyQuestRewardsRetextured` | Fantasy Quest Rewards Retexture | `1.5,1.6` / 0 DLL | 位次 `[419]`，任务奖励奇幻重绘，0 报错 |
| **S1 / B1** | `2955709750` | `SM.MedievalRepair` | Medieval Repair | `1.4–1.6` / 0 DLL | 位次 `[420]`，中世纪修补，0 报错 |
| **A1 / R2** | `2972704114` | `Arquebus.ThrumboPlushie` | Thrumbo Plushie | `1.4–1.6` / 0 DLL | 位次 `[421]`，敲击兽毛绒摆件，0 报错 |
| **A1 / R2** | `2011794898` | `Meltup.BeautifulOutdoors` | Beautiful Outdoors | `1.1–1.6` / 0 DLL | 位次 `[422]`，户外美观度优化，0 报错 |
| **A1 / B3** | `1505423207` | `dracoix.doormat.r12a` | Door Mat | `1.0–1.6` / 9 DLL | 位次 `[423]`，门垫防脏污，0 报错 |
| **R2 / C6** | `3358393642` | `Inglix.WiderMarriageSpot` | Wider Marriage Spot | `1.5,1.6` / 3 DLL | 位次 `[424]`，设置面正常挂载，0 报错 |
| **C5 / R3** | `2407128339` | `Aoba.Tent` | Camping Tent | `1.1–1.7` / 12 DLL | 位次 `[425]`，设置面激活 + 实机生成 `CampingLuggages`（「野营行李」），0 报错 |
| **B1 / C5** | `3670840512` | `sirvan.tentsretexture` | Van's Retexture : Camping tents | `1.3–1.7` / 0 DLL | 位次 `[426]`，露营帐篷重绘，0 报错 |
| **S1 / R3** | `3219487356` | `hazN.huntingtraps` | Hunting Traps | `1.4–1.6` / 3 DLL | 位次 `[427]`，设置面正常挂载，0 报错 |
| **S5 / R3** | `3526361152` | `kearril.FishingSpotsandAnglerKits` | Fishing Spots and Angler Kits | `1.6` / 1 DLL | 位次 `[428]`，实机生成 `GoldenFishingRod`（「金钓竿 (一般)」），0 报错 |
| **S5 / S1** | `3467551920` | `badoaks.CampfireStews` | Campfire Stews | `1.5,1.6` / 3 DLL | 位次 `[429]`，设置面激活 + 实机生成 `CS_RawClay`（「原始粘土」），0 报错 |
| **S1 / A5** | `3574094064` | `van.foodfamine` | Famine Food | `1.6` / 0 DLL | 位次 `[285]`，实机生成 `SV_BeaverGruel`（「木屑糊」），0 报错 |
| **C8 / R2** | `2552609458` | `VanillaExpanded.Ideo.IconsandSymbols` | Vanilla Ideology Expanded - Icons and Symbols | `1.5–1.7` / 0 DLL | 位次 `[430]`，0 报错 |
| **C5 / C8** | `2900645347` | `Mlie.VanillaOutpostsExpandedExpandedRanch` | Vanilla Outposts Expanded Expanded: Ranch (Continued) | `1.3–1.7` / 5 DLL | 位次 `[431]`，0 报错 |
| **C3 / R3** | `2957877186` | `Thumb.GoreMod` | Gore Upon Dismemberment | `1.4–1.6` / 3 DLL | 位次 `[432]`，设置面正常挂载，0 报错（内置简中） |
| **S2 / B1** | `3272366171` | `Novsole.ShowMeYourEyes.Ratkin` | Show Me Your Eyes | `1.5,1.6` / 0 DLL | 位次 `[433]`，鼠族透发显眼，0 报错 |
| **A7** | `3567190141` | `pulllll.kiironameexpansion` | 绮罗名称拓展KiiroNameExpansion | `1.0–1.6` / 0 DLL | 位次 `[434]`，0 报错（原生中文） |
| **B1 / B3** | `3236976580` | `WeiShanMaoWei.WaiTaoFix` | 原版服饰渲染层修复 | `1.5–1.7` / 0 DLL | 位次 `[435]`，0 报错（原生中文） |
| **B2 / R2** | `3314697429` | `3HSTltd.NoHairChange` | Bill Doors' No Auto Hairstyle Change | `1.4,1.5` / 3 DLL | 位次 `[436]`，0 报错 |
| **R2 / C6** | `3030804445` | `Sl4vP0weR.WeAreUnited` | We Are United | `1.3–1.7` / 5 DLL | 位次 `[437]`，设置面正常挂载，0 报错 |
| **B3** | `3261302741` | `Mlie.SmarterDeconstructionAndMining` | Smarter Deconstruction and Mining (Continued) | `1.2–1.7` / 11 DLL | 位次 `[438]`，设置面正常挂载，0 报错 |
| **R4 / B3** | `3219733061` | `PAT.moveablemonoliths` | Patricia's Moveable Monoliths | `1.5,1.6` / 1 DLL | 位次 `[439]`，设置面正常挂载，0 报错 |
| **B3 / R2** | `1319782555` | `weilbyte.snapout` | Snap Out! | `1.0–1.6` / 17 DLL | 位次 `[440]`，设置面正常挂载，0 报错（内置简中） |
| **B3 / R3** | `2362707956` | `balistafreak.StopDropAndRoll` | Stop, Drop, And Roll! [BAL] | `1.2–1.6` / 39 DLL | 位次 `[441]`，设置面正常挂载，0 报错（内置简中） |
| **B3 / R2** | `1542424705` | `marvinkosh.ughyougotme` | Ugh You Got Me | `1.0–1.7` / 7 DLL | 位次 `[442]`，设置面正常挂载，0 报错 |
| **B3** | `2009825774` | `Doug.NoJobAuthors` | No Job Authors | `1.1–1.6` / 6 DLL | 位次 `[443]`，设置面正常挂载，0 报错（内置简中） |
| **B3 / R3** | `2014789938` | `fed1sPlay.PawnTargetFix` | Pawn Target Fix | `1.1–1.6` / 5 DLL | 位次 `[444]`，设置面正常挂载，0 报错（内置简中） |
| **B3** | `3220129183` | `Owlchemist.SmartFarming` | Smart Farming | `1.3–1.6` / 6 DLL | 位次 `[445]`，设置面正常挂载，0 报错（内置简中） |
| **B7** | `2006605356` | `CrashM.ColorCodedMoodBar.11` | CM Color Coded Mood Bar [1.1+] | `1.1–1.7` / 20 DLL | 位次 `[446]`，设置面正常挂载，0 报错 |
| **B7 / R3** | `974066449` | `bodlosh.WeaponStats` | WeaponStats | `1.0–1.6` / 8 DLL | 位次 `[447]`，0 报错 |

##### B. 26 项实机通过的 0-DLL 纯 XML 中文汉化包（含 2 项基座 481 补汉化）

> 全部 26 项均经磁盘审核（`0 DLLs`、`0 Defs/Patches`、全部 XML `ET.parse` 零畸形）并置尾于 `[548..573]`，实机 1.7 冷启动 + 读档 **0 报错**。

| 分类 | Workshop ID | `packageId` | 汉化包名称 / 对应目标 | 标称版本 & 实机状态 |
| :---: | :---: | :--- | :--- | :--- |
| **A4 / R3** | `2813369231` | `Huppias.DragonsDescent.SimplifiedChinese` | Dragons Descent - 简体中文（`onyxae.dragonsdescent`） | `1.1–1.6`，0 DLL，实机验证「巢穴」与「龙仙果」 |
| **A1 / A3 / R4** | `2969948011` | `ZH.Harkon.BiotechAddOn.MedievalDeathrestCoffin` | [HRK] Medieval deathrest coffin_zh（`harkon.biotechaddon.medievaldeathrestcoffin`） | `1.4–1.6`，0 DLL，实机 0 报错 |
| **A1 / R2** | `3587667170` | `Bammalting.bamstructure.zh` | BamStructure_zh Bam的家具（`bammalting.bamstructure`） | `1.6`，0 DLL，实机验证「啤酒瓶」 |
| **A1 / R2** | `2039805756` | `RWZH.ChinesePack.gloomyextrakitchen` | Gloomy Extra - Kitchen zh-pack（`zal.gloomyextrakitchen`） | `1.0–1.9`，0 DLL，实机验证「边缘厨房」 |
| **A1 / R2** | `2962976872` | `ZH.LoftBedBunkBeds` | Loft Bed&Bunk Beds_zh（`darknote.bunkbeds`） | `1.4–1.7`，0 DLL，实机 0 报错 |
| **A4 / R2** | `3560772705` | `Ariandel.Okagrim.duskwood` | DuskWoodBiome黄昏森林生物群系简体中文翻译（`okagrim.duskwood`） | `1.6`，0 DLL，实机 0 报错 |
| **A1 / R2** | `3566615322` | `Maiya.PonpecoAccessories.zh` | Ponpeco Accessories 简繁中文汉化（`ponpeco.ponpecoaccessories`） | `1.6`，0 DLL，实机验证「钢制PAE泪滴耳环」 |
| **A1 / R2** | `2904263139` | `ZH.kongkim.MedievalWalls` | Medieval Walls_zh（`kongkim.medievalwalls`） | `1.2–1.6`，0 DLL，实机 0 报错 |
| **A1 / R2** | `2861522155` | `mlikyfox.decorativecliffs.chs` | Decorative Cliffs 中文个人翻译（`mlie.decorativecliffs`） | `1.3–1.5`，0 DLL，实机验证「装饰性峭壁」 |
| **A1 / R2** | `2961661481` | `spirit.TMods.MoreFloors.zht` | [T] MoreFloors [zht+zh]（`telkir.tmods.morefloors`） | `1.4–1.6`，0 DLL，实机验证「地板(More Floors)」 |
| **A1 / R2** | `3130001201` | `ZH.Animal.BedsNew` | More animal beds_zh（`animal.bedsnew`） | `1.4–1.6`，0 DLL，实机 0 报错 |
| **A1 / R2** | `3234179575` | `zh.chair.overhaul` | Graphic Chair Overhaul 2_zh（`sicafe.chair.overhaul`） | `1.4–1.7`，0 DLL，实机 0 报错 |
| **A1 / R2** | `3393859150` | `ttyet.UNAGIDeco.zh` | UNAGI Decorative Furniture 汉化TTYET（`unagi.funiture.build.window`） | `1.5–1.7`，0 DLL，实机验证「UNA家居」 |
| **A1 / R2** | `2210994825` | `RWZH.ChinesePack.StandaloneHotSpring` | Standalone Hot Spring zh-pack（`balistafreak.standalonehotspring`） | `1.0–1.9`，0 DLL，实机 0 报错 |
| **A1 / R2** | `3433415243` | `tpzy.ccj66629` | Thrumbo Plushie 简体中文汉化包（`arquebus.thrumboplushie`） | `1.1–1.6`，0 DLL，位次 `[562]` 尾置于本体 `[421]` 后，0 报错 |
| **A1 / B3** | `2975064799` | `spirit.doormat.zht` | Door Mat [zht+zh]（`dracoix.doormat.r12a`） | `1.3–1.6`，0 DLL，实机 0 报错 |
| **S1 / R3** | `3583517570` | `hazN.huntingtraps.zh` | Hunting Traps_zh 捕猎陷阱（`hazn.huntingtraps`） | `1.4–1.6`，0 DLL，实机 0 报错 |
| **S5 / S1** | `3540855346` | `zh.badoaks.CampfireStews` | Campfire Stews简体中文翻译（`badoaks.campfirestews`） | `1.6`，0 DLL，实机验证「原始粘土」 |
| **S1 / A5** | `3574920436` | `GouSheng.faminefood.zh.102` | Famine Food 简体中文汉化（`van.foodfamine`） | `1.6`，0 DLL，实机验证「木屑糊」 |
| **C5 / C8** | `2797034242` | `ZH.ClownCat.VOEE.Ranch` | VOEE: Ranch&Trading_zh（`mlie.vanillaoutpostsexpandedexpandedranch`） | `1.3–1.6`，0 DLL，实机 0 报错 |
| **R2 / C6** | `3276591546` | `WeAreUnited.Language.CNpack` | [1.6]We Are United-简繁汉化（`sl4vp0wer.weareunited`） | `1.0–3.2`，0 DLL，实机 0 报错 |
| **B3** | `2549780477` | `oninotamasi.legodude17.smartdecon.zh` | Smarter Deconstruction and Mining繁簡漢化（`mlie.smarterdeconstructionandmining`） | `1.2–1.6`，0 DLL，实机 0 报错 |
| **R4 / B3** | `3307712348` | `PAT.moveablemonoliths.zh` | Patricia's Moveable Monoliths（简中汉化）（`pat.moveablemonoliths`） | `1.5–1.9`，0 DLL，实机 0 报错 |
| **B7 / R3** | `2706071296` | `bodlosh.WeaponStats.zh.hc` | WeaponStats_zh（`bodlosh.weaponstats`） | `1.1–1.6`，0 DLL，实机 0 报错 |
| **B3** | `2801602253` | `oninotamasi.Mlie.StuffList.zh` | Stuff List繁簡漢化（基座 `mlie.stufflist` 补汉化） | `1.0–1.6`，0 DLL，实机 0 报错 |
| **B3** | `3232296662` | `Hecatessg.avilmask.NonUnoPinata.cn` | Non uno Pinata简体中文汉化（基座 `avilmask.nonunopinata` 补汉化） | `1.5,1.6`，0 DLL，实机 0 报错 |

#### 5.4.3 实机报错精确移除明细表（共 7 项 = 5 核心 + 2 孤儿汉化包）

> 以下 7 项均是在 RimWorld 1.7 实机冷启动（Pass 1）或读档（Pass 2）中**真实捕获 `launch.log` 报错/异常**后才被精确移除；其余 93 项 1.6 候选模组全部保留。

| 序号 | Workshop ID | `packageId` | 模组名称 | 失败阶段 | 实机 `launch.log` 确凿报错证据 |
| :---: | :---: | :--- | :--- | :---: | :--- |
| 1 | `3292190756` | `Finch.Blood` | ↁ House Sanguin [Continued] | Pass 1 冷启动 | 共 7 条 1.7 / VEF 1.7 / MO 1.7 断裂报错：`BloodWeapons.xml` `Could not find type named VFECore.ThingDefExtension`；`Alcohol_BloodWine.xml` `Type ItemProcessor.CombinationDef is not a Def type`；`MO.xml` `PatchOperationAdd(DankPyon_RusticFermentingBarrel/comps/li[1]/processes)` 失败；3 条未解析跨引用（`DankPyon_TailorsBench` x2、`DankPyon_Tailoring` x1）。 |
| 2 | `3221850511` | `ninedaylongbow.ChineseComprehensiveExpansion` | 华夏扩展 Chinese Comprehensive Expansion | Pass 1 冷启动 | 共 20 条 1.7 贴图加载报错（L2007–L2486）：10x `Could not load Texture2D at 'Plants/Immature/<Name>'` + 10x `MatFrom with null sourceTex`（`ChestnutShrub`、`ChestnutTree`、`ChineseChiliA/B`、`MugwortA/B`、`TeaPlantA/B`、`ZaJiaoShuiDaoA/B`）。 |
| 3 | `3737621301` | `volpino.medievalbunkbedsupdate` | Medieval Bunkbeds Retexture(1.6 Update) | Pass 1 冷启动 | 共 4 条补丁报错（L738/L755/L1640/L1653）：`Patches\BunkbedFix.xml` `PatchOperationReplace(BB_BunkBedDouble\|BB_BunkBedTriple/statBases/BedRestEffectiveness)` 失败（本体 `Darknote.BunkBeds` 仅在抽象父节点 `BB_BunkBedBase` 定义该属性）。*注：本体 `Darknote.BunkBeds (2961752749)` 与汉化 `2962976872` 均 0 报错保留。* |
| 4 | `3632363090`<br>`3632432936` | `vr.fantasy.biotech`<br>`Natsuki.fantasy.biotech.zhcn`（孤儿汉化） | Fantasy Biotech + 简体中文汉化 | Pass 1 冷启动 | 共 4 条无保护 XML 重复删除报错（L667/L684/L1587/L1600）：`1.6\Patches\Patch_DesignationCategoryDef.xml` 无条件 `PatchOperationRemove(Defs/DesignationCategoryDef[defName="Biotech"]/researchPrerequisites)` 与不可变基座 481 内的 `ddjy.medievalgeneassembler (3171518917)` 相同无条件移除补丁正面撞车（任意排序均报错），且 `Patch_GrowthVats.xml` 与 `Jabba.MOComponentRep` 冲突。*透明备注：其 C# DLL / Harmony 在 1.7 加载为 0 报错，移除纯粹因与不可变基座 `Medieval Gene Assembler` 互斥。* |
| 5 | `1701592470`<br>`3457861400` | `Krafs.LevelUp`<br>`day29zh.LevelUp`（孤儿汉化） | Level Up! + 汉化 | Pass 2 读档 | 读档 `L3986–4023` 抛出 `System.NullReferenceException`：`LevelUp.Patcher.Prefix(Int32& __state, SkillRecord __instance)` 钩住 `RimWorld.SkillRecord.DirtyAptitudes()`，在基座 `ProgressionEducation.EducationManager.FinalizeInit(fromLoad=true)` 期间提前调用 `get_Level()` → `Pawn.get_CombinedDisabledWorkTags()` → `Hediff_Addiction.get_Need()` 时触发世界角色 `needs == null` 空引用（Harmony Prefix 无法靠排序规避）。 |

### 第五批（v4.1）：巡检第 3/4 项功能重叠精简与磁盘瑕疵清零（574 → 568 项，✅ 已完成）

根据客户对 574 项巡检报告的明确批示（**保留 Item 1 魔法/异世界 RPG 体系以强敌对冲、Item 2 外观贴图叠加保留不动、执行 Item 3 功能重叠精简与 Item 4 磁盘瑕疵清零**），完成以下精确治理并重新对齐双端隔离配置：

#### 5.5.1 Item 3 功能重叠精简明细（共移除 6 项 = 5 冗余功能 + 1 孤儿汉化包）

| 组别 | 移除模组（原 574 位次 / WID / `packageId`） | 原来源 | 移除原因 | 保留对应项（新 568 实测位次）与裁决依据 |
| :---: | :--- | :---: | :--- | :--- |
| **双套教育收敛** | 原 `[229]` `2296533470` `Mlie.PawnEducation`（Pawn Education）<br>原 `[478]` `2380908925` `RWZH.ChinesePack.PawnEducation`（唯一孤儿汉化包） | 基座 405 | 与完整课堂教育体系功能重叠且会叠加加速技能成长；同步清理唯一目标为它的孤儿汉化包 | **`[284]` `ferny.ProgressionEducation`**（`3590863552`）+ **`[535]` `ferny.ProgressionEducation.zh`**（`3591932807`）：完整黑板/课桌/钟铃课堂体系，实机设置面与 23 项建筑设计器全通。 |
| **戴帽显发统一** | 原 `[354]` `3255379190` `RaccoonCuddler.ShowHair`（Show Hair Under Stuff） | 第三批(1.7) | 仅含未分版本根目录 `Assemblies\ShowHair.dll`（1.6 commit `1a5f9af` 全局暴力 `PawnRenderTree.AdjustParms` 后置钩子），0 本地化、无 HAR/VEF 感知且会覆盖单件头饰配置（0 关联汉化包） | **`[193]` `AB.HATweaker`**（`2990606008`，`AB's Head Apparel Tweaker`）：真 1.7 原生构建（`1.7\Assemblies\HeadApparelTweaker.dll` + `ABEasyLib.dll` + `<v1.7>` LoadFolders + Odyssey 真空隐藏）、原生简繁中文 UI、HAR Alien Patch + VEF 兼容开关及按服装精细层级控制。 |
| **新旧招牌去重** | 原 `[180]` `2967087032` `Mewn.Extra.Signs`（Medieval Overhaul Extra Signs） | 基座 405 | 同作者早期 8 款旧招牌，已被独立重制版取代（`local.mo.zhpack` 仅以可选 `IfModActive` 引用，0 孤儿汉化包） | **`[179]` `Mewn.MedievalSigns`**（`3488857567`，`Medieval Signs`）：独立重制版，实机验证 `furniture` 栏 15 项 `ES_*Sign` 生效。 |
| **三重温泉统一** | 原 `[373]` `3171013935` `zal.smallhotspring`（Small Hot Spring）<br>原 `[374]` `3280231285` `UNAGI.OnsenminiMOD`（UNAGI 温泉） | 第三批(1.7) | 重复小型温泉 + 100% 被 Xeva 贴图覆盖的冗余重绘（0 关联汉化包） | **`[409]` `balistafreak.StandaloneHotSpring`**（`2205980094`）+ **`[410]` `Xeva.HSRetexture.11`**（`2759464668`）+ **`[555]` `RWZH.ChinesePack.StandaloneHotSpring`**（`2210994825`）：统一温泉体系，实机 `joy` 栏 3 项温泉设计器生效。 |

#### 5.5.2 Item 4 磁盘瑕疵清零明细（0 残留 / 0 重复工坊目录）
1. **Item 4a — `3036480100`（`Ancot.KiiroStoryEventsExpanded`）`CuringSnackA/B.JPG` 清理**：经二进制与源码核验，`CuringSnackA.JPG`（9,806 B）与 `CuringSnackB.JPG`（12,956 B）均带有 `\x89PNG` 文件头且 SHA-256 与同名 `CuringSnackA.png`（`9091A072...`）/ `CuringSnackB.png`（`0E80FD1B...`）完全一致，模组内 XML 与代码对 `.JPG` 的引用为 `0`；精准删除这 2 个错误扩展名重复文件，完整保留 `CuringSnackA.png`、`CuringSnackB.png`、`CuringSnackC.png`。实机复测 `CuringSnack` WARN/ERROR 归 **`0`**，总启动 WARN 由 `150` 精准降至 **`148`**（`-2`）。
2. **Item 4b — 2 个跨 Steam 账号未订阅重复目录清理**：核验活动账号 `91302619` 的 `294100_subscriptions.vdf` 确认仅订阅 `818773962`（`UnlimitedHugs.HugsLib`）与 `3818640415`（`syrchalis.processor.framework` 1.7 原生），未订阅 `3513789221` 与 `3210544395`；在确认 `818773962` 与 `3818640415` 完整无损后精准删除 2 个残留旧目录 `3513789221` 与 `3210544395`，复核全包 568 项活动模组 **`DuplicateWorkshopFoldersForActive = 0`**。

#### 5.5.3 最终 568 项双端对齐态与关键排序不变量（0-indexed 实测位次）
- **配置与程序集哈希**：
  - Host & Client `ModsConfig.xml`（严格字节一致）：**`568` 项**（`434` 核心/功能 + `134` Cat-14 汉化包；基座保留 `402` + 第三批保留 `73` + 第四批 `93`），SHA-256 `C5AE714171843FD38D89B74F2E89D27F27290B9167D32B327DFF5F432424CA89`。
  - `RimStream.dll`（工作区 `1.7\Assemblies\RimStream.dll` 与 `Mods\RimStream\1.7\Assemblies\RimStream.dll` 严格一致，0 备份/残留 DLL）：SHA-256 `73BC3F9979A799CB37AB1531225BAA18DC40B8A42F8B3EC0AE2201F9C7F7F910`。
  - 静态与磁盘门禁全零：`MissingDeps=0`、`DepsLoadedAfterConsumer=0`、`Incompats=0`、`OrderViolations=0`、`InvariantViolations=0`、`DuplicatePackageIds=0`、`OrphanZhPacks=0`、`ZhBeforeTarget=0`、`DiskMissing=0`、`VdfMissing=0`、`DuplicateWorkshopFoldersForActive=0`。
- **关键实证排序位次（568 项精确索引，详见 [全量 568 项模组目录](file:///D:/rimmod/RimStream/docs/profiles/sandaguojiang_modlist_catalog.md)）**：
  - `m00nl1ght.worldtechlevel` `[8]`；`unlimitedhugs.hugslib` `[11]` → `mlie.yayoscombat3` `[53]` → `solaris.ratkinracemod` `[54]`
  - `adaptive.storage.framework` `[32]` → **`bammalting.bamstructure` `[33]`** → `oskarpotocki.vanillafactionsexpanded.core` `[34]` → `oark.ratkinfaction.oberoniaaurea` `[65]`
  - `neronix17.toolbox` `[88]` → `neronix17.outland.core` `[89]`；`oskarpotocki.vfe.medieval2` `[92]` → `dankpyon.medieval.overhaul` `[94]` → `amegakull.amertknmid` `[118]` → `bbb.ratkinweapon.morefailure` `[119]` → `xiayuan2004.ratkinmedievalsteelpatch` `[122]`
  - **`mingtuwuxiang.gothicdecorative` `[169]` → `nm93.p.musgvf` `[170]` → `accurex.medievalempireoverhaul` `[171]`**
  - 保留项坐标：`mewn.medievalsigns` `[179]`、`ab.hatweaker` `[193]`、`ferny.progressioneducation` `[284]`（zh `[535]`）、`ferny.replacelib` `[349]` → `joeownage.overlap.remover` `[350]`、`balistafreak.standalonehotspring` `[409]` → `xeva.hsretexture.11` `[410]`（zh `[555]`）
  - **`pigeaca.reefkin` `[443]`**（位于全部动态 Def 生成器之后、124 项尾部汉化层 `[444..567]` 之前，实机 568 项读档 0 短哈希碰撞）

---

## 六、RimWorld 1.7 实机验收报告（568 项最终对齐态，v4.1 全量复测通过）

在隔离环境 `http://localhost:8095/mcp`（`rimstream-host`，`RimStream.dll` SHA-256 `73BC3F9979A799CB37AB1531225BAA18DC40B8A42F8B3EC0AE2201F9C7F7F910`）上，继第三批（481 项）与第四批三轮排雷（581 → 576 → 574 项）之后，对 **v4.1 最终 568 项配置**完成完整冷启动、全盘磁盘日志审计、读档、60 帧实时步进、保留项游戏内探针与干净退出复测：

### 6.1 冷启动与全盘磁盘日志审计（`launch.log` L1–L3309）
- **激活模组一致性**：`activeModCount = 568`、`loadedSessionModCount = 568`、`sessionMismatchCount = 0`、`configurationIssueCount = 0`、`orderingIssueCount = 0`、`unsatisfiedDependencyCount = 0`、`restartRequired = False`、`exactOrderMatch = True`（`loadedSessionHash == currentConfigurationHash == 471dee1bdc8209d0`），与 Host/Client `ModsConfig.xml`（`C5AE714171843FD38D89B74F2E89D27F27290B9167D32B327DFF5F432424CA89`）100% 严格一致；`RimStream` 主机指纹：`mods=568, fp=B4484861716D`。
- **启动红字（ERROR / FATAL）**：**`0`**（`INFO: 366`、`WARN: 148`、`ERROR: 0`；RimBridge `list_logs`：`0` errors；全部 568 项模组 0 C#/Harmony/XML/Def/Patch 启动报错、0 短哈希碰撞）。
- **Item 4a `CuringSnack` 清零与 WARN 收敛**：全盘 `launch.log` **`0` 条 `CuringSnack` WARN/ERROR 或提及**；总启动 WARN 由 574 态的 `150` 精准降至 **`148`**（`-2`，恰好对应被移除的 2 个 `CuringSnackA/B.JPG` 重复贴图警告），**0 高频刷屏**。

### 6.2 读档稳定性、短哈希碰撞与 60 帧实时步进复核
- **测试存档**：`ratkin_medieval_hotel_ep2_v2_end`（`ignoreModCompatibility=True`，`15.1s` 进入 `readiness=playable`，`Map_0`、`ticksGame=101168`、`paused=True`），验收后通过 `rimworld_go_to_main_menu` 不保存退出并执行 `games_stop`（PID `30164` 干净退出 → `games_status=stopped`、`0` 个残留 `RimWorldWin64.exe` 进程，`ratkin_medieval_hotel_ep2_v2_end.rws` 文件原样未动：`size=8776663`、`mtime=2026-12-17 04:31:24`）。
- **短哈希碰撞（`Hash collision`）**：**`0`**（`pigeaca.reefkin` 尾置 `[443]` 在 568 项规模下依然稳固）。
- **读档报错透明拆解**：**`0` 新增/未知读档报错**。该旧 398 项历史存档上的 `75` 条非致命旧档提示全部可精确归因：`13` 条既有旧档基线（`6` 条 HaulersDream + `5` 条 VSEWW + `2` 条 `madSurgeonsWithLastHarvestedTick`）+ `62` 条因从基座精简 2 项旧模组而在旧档产生的良性缺失引用（`54` 条 `mlie.pawneducation` 历史互动/心情记录 + `8` 条 `mewn.extra.signs` `Mewn_Sign_*` ThingDef 引用；其余 4 项被删模组 `showhair`/`smallhotspring`/`unagi.onsenminimod`/`pawneducation.zh` 产生 `0` 条提示；新建联机存档无上述旧档残留）。
- **实时 Tick 步进验证**：连续步进 **`60` 帧**（`ticksGame: 101168 → 101228`，60 Unity frames，`1004ms`，`visualReady=True`），**`0` Tick / OnGUI 报错、`0` 警告、`0` 新增 `launch.log` 行、`0` 未决告警项**（结合第四批 Pass 2 的 120 帧步进全绿记录，运行时稳定性充分验证）。

### 6.3 游戏内实机探针验证（v4.1 保留项核验 + 第三/四批核心探针）
- **v4.1 Item 3 保留对应项实机探针（4 组全绿、6 项被删模组全部确认缺席、0 报错）**：
  - **`[284]/[535]` `Progression: Education` (+ zh)**：`ProgressionEducation.EducationMod` 设置面激活 + 建筑栏 `ferny-education`（「教育」，`23` 项设计器）完整可用（`mlie.pawneducation` 与孤儿汉化包确认缺席）。
  - **`[193]` `AB's Head Apparel Tweaker`**：`HeadApparelTweaker.HATweakerMod` 设置面激活（`raccooncuddler.showhair` 确认缺席）。
  - **`[179]` `Medieval Signs`**：`furniture` 建筑栏 `15` 项 `ES_*Sign` 设计器完整激活（`Mewn_Sign_*` 确认缺席）。
  - **`[409]/[410]/[555]` `Standalone Hot Spring` + `Xeva Retexture` (+ zh)**：`joy` 建筑栏 `3` 项统一 `温泉...` 设计器（`StandaloneHotSpring`、`StandaloneHotSpringEXJ`、`StandaloneHotSpringEXE`）完整激活（`SmallHotSpring` 与 `UNAGI Onsen` 确认缺席）。
- **第四批 21 项新增实机设置面、7 个中文化建筑栏与 `7/7` `spawn_thing` 探针持续有效**：`Dragons Descent`（「巢穴」5 +「龙仙果」）、`MoeLotl Faction Expand`、`BamStructure`（「啤酒瓶」）、`Gloomy Extra Kitchen`（「边缘厨房」22）、`Bunk Beds`、`RimImmortal Furniture`（「仙路家具」52 +「仙路生产」25）、`UNAGI Deco`（「UNA家居」33）、`More Floors`（「地板(More Floors)」27）、`Decorative Cliffs`（「装饰性峭壁」23）、`Famine Food`（「木屑糊」）、`Camping Tent`（「野营行李」）、`Fishing Spots`（「金钓竿 (一般)」）、`Campfire Stews`（「原始粘土」）、`Ponpeco Accessories`（「钢制PAE泪滴耳环」）、`AFU Cosmetic Gene Expanded`、`Kiiro Medieval Expansion`、`ShiningStars Trait Expanded` 等全部实机 0 报错验证。
- **第三批重点 1.7 模组探针持续有效**：`VFE - Medieval 2`（「清冽蜜酒」）、`Medieval Overlap Remover + ReplaceLib`（`VFEM2_Wine` 自动替换为 `DankPyon_Wine`）、`Loot Boxes`（「密藏宝箱」）、`Misc Traits`、`Outland` 四件套、`Medieval Gene Assembler`、`Elite Raid Plus`（「精英袭击增强」）、`Tabletop Trove`、`Allow Tool`、`VI [VK]` 发型三件套、`Ratkin Medievalization`、`VCE - Stews`、`Fish Traps`、`Alpha Memes`、`Vanilla Outposts Expanded` 等全部维持激活无报错。

---

## 七、实机报错裁决移除、非版本红线拦截与替代清单（未纳入项透明说明）

> 原 v3.0 曾仅因缺少 `1.7` 标签暂缓的 5 项重点 1.6 模组（**`AFU Cosmetic Gene Expanded`**、**`Dragons Descent`**、**`Kiiro Medieval Expansion`**、**`ShiningStars Trait Expanded`**、**`MoeLotl Faction Expand`**）均已在第四批实机排雷中 **0 报错验通并保留于最终 568 项清单**；`Kirisaki / Variety Hair` 也已由 1.6 续作 **`Variety Hair (Continued) (3044217526)`** + **`Kiri Senko's Hairstyles (3446262215)`** 实机验通纳入。
>
> 当前**仅保留以下经实机真实报错、硬性非版本红线拦截或 v4.1 Item 3 重叠精简的未纳入项**（Item 3 精简的 6 项功能重叠明细见上文 §5.5.1）：

| 类别 | 模组名称与 Workshop ID | 裁决移除 / 拦截原因 | 当前替代与处理方案 |
| :---: | :--- | :--- | :--- |
| **1.7 实机启动报错移除** | `ↁ House Sanguin [Continued]` (`3292190756` / `Finch.Blood`) | Pass 1 实机 7 条启动报错（VEF 1.7 `ThingDefExtension` / `ItemProcessor.CombinationDef` 失效 + MO 1.7 发酵桶与裁缝台引用断裂） | 保持基座吸血鬼体系 + 已验通的 `[HRK]` / `[MUS]` 中世纪死眠棺材与吸血鬼家具 |
| **1.7 实机启动报错移除** | `华夏扩展 Chinese Comprehensive Expansion` (`3221850511`) | Pass 1 实机 20 条启动报错（10 种作物 `Plants/Immature/*` 贴图加载失败 + `MatFrom with null sourceTex`） | 东方古风建家由已验通的 **`[1.7]边缘仙路-炊耕百味 / 雕梁画栋 / 雾鬓风鬟`**（77 项家具生产 + 古风发型）承接 |
| **1.7 实机启动报错移除** | `Medieval Bunkbeds Retexture(1.6 Update)` (`3737621301`) | Pass 1 实机 4 条启动报错（`BunkbedFix.xml` 替换不存在的子节点 `BedRestEffectiveness`）；原 SINIGR 旧版 `3274337245` 亦已从工坊删除 | **保留 0 报错的本体 `Darknote.BunkBeds (2961752749)` + 汉化 `2962976872`**，仅剥离报错重绘补丁 |
| **不可变基座 XML 冲突移除** | `Fantasy Biotech` (`3632363090`) + 汉化 (`3632432936`) | Pass 1 实机 4 条启动报错：与不可变基座 `Medieval Gene Assembler (3171518917)` 同时对 `DesignationCategoryDef[defName="Biotech"]/researchPrerequisites` 执行无条件移除导致双删报错，且 `Patch_GrowthVats.xml` 与 `MOComponentRep` 冲突（*其 C# DLL 本身 0 报错*） | 保持基座 **`Medieval Gene Assembler` + `Outland - Genetics` + `Alpha Genes` + `AFU Cosmetic Gene Expanded`** 中世纪基因链；若客户偏好切换为 `Fantasy Biotech`，可单独替换掉 `Medieval Gene Assembler` 后复测 |
| **1.7 实机读档 NRE 移除** | `Level Up!` (`1701592470` / `Krafs.LevelUp`) + 汉化 (`3457861400`) | Pass 2 实机读档触发 `System.NullReferenceException`（`LevelUp.Patcher.Prefix` 在 `ProgressionEducation.EducationManager.FinalizeInit` 期间访问未初始化的世界角色 `needs`） | 移除该提示条 Mod，保留全部核心 UI/养成模组（`RimHUD` / `Progression: Education` / `CM Color Coded Mood Bar` / `WeaponStats`） |
| **非版本冲突拦截** | `Ratkin Lifestyle+` (`3263391066` / `fxz.ratkinlifestyle.update`) | 硬依赖旧版 `Solaris.FurnitureBase`，与不可变基座 `gloomy.furniture.unified17 (3853785542)` 冲突 | 保留 1.7 统一的 `gloomy.furniture.unified17` + 实机验通的 `Gloomy Extra - Kitchen` 与全套鼠族扩展 |
| **非版本冲突拦截** | `Susir.MoeLotlPatch` (`3335824568`) | 显式声明与更全的 `Sanity.MoeLotlSeries.MeleeAnimation (3413342283)` 互斥 | 已纳入 1.5–1.7 全覆盖版 `3413342283`（同时兼容萌螈本体 + 派系扩展 + 尸僵） |
| **非版本冲突拦截** | `Butter++` (`3643170015`) | 显式声明 `incompatibleWith DubsPerformanceAnalyzer`（违背 M1 长存档性能监测护航） | 保留基座 `Dubs Performance Analyzer` |
| **M2 超模红线拦截** | `Q.M 青的更多特性` (`3225933653`) 等 | 含 25x 肉量 / 0.95 护甲 / 机械族超模特质，违背 M2 拒绝无脑超模红线 | 已以实机验通的 **`耀星的特性拓展` + `Misc Traits` + `Trait Rarity Colors`** 扩充平衡特质池 |
| **官方并入废弃跳过** | `[FSF] Better Ancient Complex Loot` (`2559244124`) | 原作者已停止维护并将其功能正式合并入 `[FSF] Better Exploration Loot (3526957922)` | 基座 481 已启用 `3526957922`，无需重复安装 |
| **远古版本替代** | `Kirisaki / Variety Hair 1.0+` (`2006886792`) | 停留在 1.0 时代远古版本 | 已替换为实机验通的 1.6 续作 **`Variety Hair (Continued) (3044217526)`** + **`Kiri Senko's Hairstyles (3446262215)`** |
| **显式互斥保留基座** | `Hospitality (3509486825)` + `Cash Register (3509487668)` + `Gastronomy (3509488152)` | 与不可变基座中已启用的 `Hotels and Recreation (3814336747)` 显式互斥（`incompatibleWith`） | 严格保留基座 `Hotels and Recreation`；酒馆博弈与抽奖由 `Tabletop Trove` + `Loot Boxes` 补足（客户拍板项仍保留二选一切换方案） |
| **已弃用/冲突替换** | `Elite Raid` (`3492954974`) | 原作者停更且显式声明 `incompatibleWith: unlimitedthreatscale.1trickpwnyta` | 已替换为 1.7 原生继任版 **`Elite Raid Plus (3598139446)`** 并通过实机验收 |

---

### 客户决策状态与剩余可选拍板项
1. **✅ 已拍板 — 魔法/异世界 RPG 体系（Item 1 · M2 + A+2）**：经客户明确决策，**完整保留**当前 **568 项**中的 `VPE` + `MANA ODYSSEY` + `ISEKAI RPG LEVELING` + `ISEKAI Armory` + `RimFantasy` 全套（13 项），以无上限入侵、`Elite Raid Plus` 及多系强敌/巨龙/异象形成高难对冲；同时 **Item 3（功能重叠 6 项）** 与 **Item 4（`CuringSnackA/B.JPG` + 2 个跨账号重复目录）** 均已于 v4.1 全部清零并通过 1.7 实机复测。
2. **可选二选一 — 旅馆路线（S4）与中世纪基因路线（A3）**：
   - **旅馆**：当前保留基座 `Hotels and Recreation`（零冲突）；是否需要按二选一切换为 `Hospitality (Continued) + Gastronomy (Continued)` 并额外跑一轮双端实机压测？
   - **中世纪基因**：当前保留基座 `Medieval Gene Assembler`（零冲突）；如更偏好 `Fantasy Biotech`（实机 C# 0 报错），可将 `Medieval Gene Assembler` 替换为 `Fantasy Biotech` 后单跑一轮冷启动验证。
3. **可选增补 — 贴吧两帖（家具与清单）**：如贴吧两帖中还有上述已对齐 **568 项**（完整清单见 [sandaguojiang_modlist_catalog.md](file:///D:/rimmod/RimStream/docs/profiles/sandaguojiang_modlist_catalog.md)）之外的专属特色 Mod，可直接发截图或清单文本再按「实机排雷」流程做一轮补录。

---

## 八、增量更新：RimTalk 记忆扩展与人格导演入列（568 → 570 项冻结快照）
- **新增订阅与入列（+2 项，内置简中、零冲突、`OrderViolations=0`）**：
  - `[015]` **`RimTalk - Expand Memory`**（`cj.rimtalk.expandmemory`，工坊 ID `3608181242`，`1.5–1.7` 原生）：四层分层记忆与常识库；静态二进制审计 `162 TypeRefs / 345 MemberRefs` 全部解析零缺失。
  - `[016]` **`RimTalk: Persona Director`**（`RP.RimTalk.PersonaDirector`，工坊 ID `3619548407`，`1.6`）：角色人格导演与自动演化；静态二进制审计 `202 TypeRefs / 366 MemberRefs` 全部解析零缺失、0 直接 HTTP 调用（全走 RimTalk 本体接口）。
- **同步冻结快照**：[sandaguojiang_570_frozen/README.md](file:///D:/rimmod/RimStream/Docs/profiles/sandaguojiang_570_frozen/README.md)（`ModsConfig.xml` SHA-256 `91027AA38E02B18E674EDF7F01515CC0326709B7A3C7DB2EA01EDF887ED950FE`，含 `.rml` 与 `manifest.lock.json` 570/570 有序双射校验通过，联机核心同步跟进为 `[026]` `sanguodxj.rimcoop`）。
