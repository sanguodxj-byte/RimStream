# 三哒锅酱 RimWorld 1.7 联机整合包全量模组目录与健康巡检报告（570 项）

## 一、配置元信息与完整性校验摘要

| 巡检维度 | 实测结果 |
| :--- | :--- |
| **激活模组总数** | **570 项**（`[000]`–`[569]`，磁盘落地 `570 / 570`，缺失 `0`，重复 `packageId` `0`，活动模组重复工坊目录 `0`） |
| **双端配置一致性** | Host 与 Client 隔离 `ModsConfig.xml` 字节级严格一致（Parity = **True**）<br>SHA-256：`91027AA38E02B18E674EDF7F01515CC0326709B7A3C7DB2EA01EDF887ED950FE` |
| **批次演进构成** | **基座 405 保留**（`402` 项）+ **第三批 1.7 精选增补保留**（`73` 项：50 核心 + 23 汉化）+ **第四批 1.6 实机排雷增补**（`93` 项：67 核心 + 26 汉化）+ **RimTalk 增补**（`2` 项：记忆扩展 + 人格导演）= **`570` 项** |
| **安装来源分布** | 官方核心/DLC **`6` 项** · 本地自研/联机 **`3` 项**（`RimCoop`、`RimBridgeServer`、`AutoSortPlus`）· Steam 工坊 **`561` 项**（活动账号 `91302619` / `76561198051568347` VDF 缺失 `0`） |
| **版本标签分布** | 官方核心/DLC **`6` 项** · **1.7 原生支持 `424` 项** · **1.6 实机/静态验通 `137` 项** · **1.5 及以下实机验通 `3` 项** |
| **程序集与资源结构** | 含 C# 程序集（DLL）**`280` 项** · 纯 XML / 贴图 / 语言资源（0-DLL）**`290` 项** |
| **功能与汉化构成** | 功能与内容模组 **`436` 项**（第 1–13 类）· 中文汉化包 **`134` 项**（第 14 类：纯 0-DLL/0-Patch 语言包 `124` 项 + 含最小文本补丁/XML Patch 汉化包 `10` 项，**0 孤儿汉化包**） |
| **依赖、冲突与实机门禁** | 1.6/1.7 有效缺失前置依赖 **`0`** · 显式 `incompatibleWith` 冲突 **`0`** · 实机 1.7 冷启动红字 **`0`**（启动 WARN **`148`**，较 574 态 `-2`；`CuringSnack` WARN/ERROR **`0`**）· 读档短哈希碰撞 **`0`** · 60 帧实时步进报错 **`0`** |

> **配置路径（只读核验）**：[Host ModsConfig.xml](file:///D:/rimmod/RimStream/.verify/host-runtime/Config/ModsConfig.xml) · [Client ModsConfig.xml](file:///D:/rimmod/RimStream/.verify/client-runtime/Config/ModsConfig.xml) · [需求拆解与对齐规范 v4.1](file:///D:/rimmod/RimStream/docs/profiles/sandaguojiang_modpack_spec_and_gap.md)
> **固化快照归档**：[sandaguojiang_570_frozen/](file:///D:/rimmod/RimStream/docs/profiles/sandaguojiang_570_frozen/README.md)（含 [ModsConfig.xml](file:///D:/rimmod/RimStream/docs/profiles/sandaguojiang_570_frozen/ModsConfig.xml) · [sandaguojiang_570.rml](file:///D:/rimmod/RimStream/docs/profiles/sandaguojiang_570_frozen/sandaguojiang_570.rml) · [manifest.lock.json](file:///D:/rimmod/RimStream/docs/profiles/sandaguojiang_570_frozen/manifest.lock.json)，联机指纹 `fp=B4484861716D`）

## 二、14 大分类总览表（合计 570 项）

| 编号 | 分类名称 | 数量 | 基座保留 | 第三批(1.7) | 第四批(1.6) | 1.7 原生/官方 | 1.6 及以下验通 |
| :---: | :--- | :---: | :---: | :---: | :---: | :---: | :---: |
| **1** | **官方核心、全 DLC 与联机引擎** | **8** | 8 | 0 | 0 | 8 | 0 |
| **2** | **底层框架、前置库、科技锁与性能护航** | **31** | 27 | 4 | 0 | 26 | 5 |
| **3** | **中世纪世界观主干、派系大修与时代转换补丁** | **25** | 19 | 4 | 2 | 19 | 6 |
| **4** | **种族全家桶与种族扩展** | **63** | 53 | 1 | 9 | 41 | 22 |
| **5** | **旅馆接待、社交养成、教育与 AI 互动** | **24** | 17 | 2 | 3 | 19 | 5 |
| **6** | **烹饪、酿造、农牧与卫生生活** | **23** | 16 | 3 | 4 | 18 | 5 |
| **7** | **建家、家具、建筑结构、装饰与存储** | **67** | 39 | 9 | 19 | 49 | 18 |
| **8** | **基因、特质、抽奖博弈与文化/遗物** | **17** | 7 | 7 | 3 | 15 | 2 |
| **9** | **灵能、魔法与异世界 RPG 成长体系** | **13** | 13 | 0 | 0 | 13 | 0 |
| **10** | **战斗机制、动画、武器护甲与高难威胁** | **21** | 14 | 6 | 1 | 17 | 4 |
| **11** | **生态地貌、世界冒险、据点、事件与奇幻生物** | **21** | 12 | 6 | 3 | 18 | 3 |
| **12** | **视觉美化、贴图重置、光影、音效、服饰与发型** | **58** | 40 | 5 | 13 | 44 | 14 |
| **13** | **UI 界面优化与 QoL 实用工具** | **65** | 52 | 3 | 10 | 54 | 11 |
| **14** | **中文汉化包（zh-packs，标明对应本体模组）** | **134** | 85 | 23 | 26 | 89 | 45 |
| — | **总计（100% 覆盖，零遗漏零重复）** | **570** | **402** | **73** | **93**（+2 RimTalk 增补） | **430** | **140** |

## 三、模组列表健康巡检与功能重叠分析

### 3.1 健康状态与磁盘实查结论（Item 4 磁盘瑕疵已清零）
- **100% 落地与零静态冲突**：570 项激活模组全部存在于本机 `Data/`、`Mods/` 或活动 Steam 账号（`91302619` / `76561198051568347`）订阅的 `workshop\content\294100\*` 目录中；按 1.6/1.7 有效依赖规则扫描，`MissingDeps = 0`、`incompatibleWith = 0`、`OrderViolations = 0`、`OrphanZhPacks = 0`、`DuplicateWorkshopFoldersForActive = 0`（注：`[246]` `Gulden Biome` 仅在 `<v1.5>` 分支声明依赖 `ReGrowth: Core`，`<v1.6>` 及 1.7 无前置依赖）。
- **3 项标称 ≤1.5 旧版模组核验**：全包仅 3 项标称版本停留在 1.5 及以下——`[009]` `World Tech Level_zh`（`1.5`，0-DLL 纯汉化）、`[549]` `Decorative Cliffs 中文个人翻译`（`1.3–1.5`，0-DLL 纯汉化）、`[430]` `Bill Doors' No Auto Hairstyle Change`（`1.4,1.5`，1 运行时 DLL），三者均已通过 1.7 实机冷启动、读档与步进 0 报错验证。
- **6 项跨分支/续作汉化包顺序核验**：`[446]`（Better GC zh）、`[462]`（GloomyFurniture zh）、`[471]`（SimpleStairs zh）、`[491]`（Yayo's Animation zh）、`[524]`（Allow Tool zh）、`[539]`（Tabletop Trove zh）原 `loadAfter` 指向旧版原作者 `packageId`，但因统一尾置于 `[443..566]`，实际均正确排在对应 1.6/1.7 续作/复刻版之后生效。
- **两处磁盘技术瑕疵（Item 4）已全部解决并经 1.7 实机复测清零**：
  1. **Item 4a（✅ 已解决）**：基座 `[141]` `Ancot.KiiroStoryEventsExpanded`（`3036480100`）上游更新误留的 `CuringSnackA.JPG`（9,806 B）与 `CuringSnackB.JPG`（12,956 B）经二进制核验均含 PNG 文件头（`\x89PNG`）且与同名 `.png` SHA-256 完全一致、全模组 XML/代码 `0` 处引用 `.JPG`；已精准删除这 2 个错误扩展名重复文件（完整保留 `CuringSnackA/B/C.png`）。570 项实机冷启动复测 **`0` 条 `CuringSnack` WARN/ERROR**，总启动 WARN 由 `150` 降至 **`148`**（精准 `-2`）。
  2. **Item 4b（✅ 已解决）**：已核验活动账号 `91302619` 的 `294100_subscriptions.vdf` 仅订阅 `818773962`（`[011]` `HugsLib`）与 `3818640415`（`[071]` `Processor Framework 1.7`），并精准删除未订阅的 2 个跨账号残留旧目录 `3513789221` 与 `3210544395`；全量复核 **`DuplicateWorkshopFoldersForActive = 0`**。
- **已锁定的关键实证排序不变量（切勿随意打乱）**：`BamStructure` `[033]` 位于 `VEF` `[034]` 前；`[MUS]哥特吸血鬼家具` `[170]` → `Royalty Patch` `[171]` 位于 `Medieval Overhaul: Royalty` `[172]` 前；`VFE-M2` `[092]` 位于 `Medieval Overhaul` `[095]` 前；`Ratkin Medievalization` `[119]` 位于 `Ratkin Weapons+` `[120]` 前；`ReplaceLib` `[348]` → `Medieval Overlap Remover` `[349]` 协同去重；`Ocean Overhaul` `[442]` 尾置于全部动态 Def 生成器之后、尾部汉化层 `[443..566]` 之前（根治 `14767` 短哈希碰撞）；`[TW1.7]堂丸贴图重置~建筑` `[094]` 置于 `ReBuild` `[091]` 后、`Medieval Overhaul` `[095]` 前（根治 `TableButcher` 8 条遮罩尺寸不匹配告警）；`RimIris Beta` `[567]` 尾置于全包最末尾（根治 `RimIris` 渲染管线加载序告警）。

### 3.2 功能重叠清理结论（Item 3 已解决）、贴图覆盖与客户决策记录

| 状态/性质 | 涉及模组组合 | 实查现状与裁决依据 | 当前落地状态 |
| :---: | :--- | :--- | :--- |
| **✅ 客户决策保留<br>(Item 1 · 强敌对冲)** | **四重魔法与异世界 RPG 体系**<br>`[079]` VPE + `[060]` MANA ODYSSEY + `[127]`/`[128]`/`[136]`/`[138]`/`[107]` ISEKAI RPG 全套 + `[097]`/`[133]`/`[174]` RimFantasy | 四套成长/魔力/技能树并存零报错。**经客户明确决策有意完整保留**，以高难强敌体系（`Unlimited Threat Scale`、`Elite Raid Plus`、异象/巨龙/高危派系）对冲角色成长曲线。 | **有意保留不动**（全套 13 项原样保留，570 项实机 0 报错）。 |
| **✅ 已解决精简<br>(Item 3 · 温泉统一)** | **三重温泉 → 统一温泉体系**<br>保留 `[408]` `Standalone Hot Spring` + `[409]` `Xeva Retexture` + `[554]` zh-pack | 移除旧 `[373]` `Small Hot Spring (Continued)`（`zal.smallhotspring` / `3171013935`）与旧 `[374]` `UNAGI MiniMOD うなぎの温泉`（`UNAGI.OnsenminiMOD` / `3280231285`，原 100% 被 Xeva 覆盖），零孤儿汉化包。 | **已完成并实机验通**：`joy` 建筑栏 3 项统一温泉设计器生效、0 报错。 |
| **✅ 已解决精简<br>(Item 3 · 教育收敛)** | **双套教育体系 → 课堂教育体系**<br>保留 `[284]` `Progression: Education` + `[534]` zh-pack | 移除旧 `[229]` `Pawn Education (Continued)`（`Mlie.PawnEducation` / `2296533470`）及唯一孤儿汉化包旧 `[478]` `Pawn Education zh-pack`（`RWZH.ChinesePack.PawnEducation` / `2380908925`）。 | **已完成并实机验通**：设置面与「教育」建筑栏（23 项）生效、0 报错。 |
| **✅ 已解决精简<br>(Item 3 · 帽发统一)** | **双套戴帽显发 → 真 1.7 原生微调器**<br>保留 `[194]` `AB's Head Apparel Tweaker` | 移除旧 `[354]` `Show Hair Under Stuff`（`RaccoonCuddler.ShowHair` / `3255379190`，仅含未分版本根目录 1.6 DLL 全局暴力钩子、无中文、无 HAR/VEF 感知）；保留真 1.7 原生 DLL + Odyssey 真空隐藏 + 原生简繁中文 + HAR/VEF 兼容开关的 `AB's Head Apparel Tweaker`。 | **已完成并实机验通**：`HATweakerMod` 设置面激活、0 报错。 |
| **✅ 已解决精简<br>(Item 3 · 招牌去重)** | **同作者新旧招牌 → 独立重制版**<br>保留 `[180]` `Medieval Signs` | 移除旧 `[180]` `Medieval Overhaul Extra Signs`（`Mewn.Extra.Signs` / `2967087032`，早期 8 款旧版；`local.mo.zhpack` 仅以可选 `IfModActive` 引用，无孤儿汉化包）。 | **已完成并实机验通**：`furniture` 栏 15 项 `ES_*Sign` 生效、0 报错。 |
| **🔍 贴图覆盖<br>(Item 2 · 保留观察)** | **原版服饰双重重绘**<br>`[398]` `[TW1.6]堂丸贴图重置~服饰` vs `[407]` `UNAGI Vanilla Apparel` | 实查磁盘路径：**153 张原版常服贴图路径完全重合**（堂丸 263 张、UNAGI 233 张）。排在后面的 `[407]` UNAGI 覆盖了这 153 张常用服饰，仅余约 110 张保持堂丸画风。 | 零报错，当前保留未动；若需全套堂丸统一画风可按需调整先后或二选一。 |
| **🔍 贴图覆盖<br>(Item 2 · 保留观察)** | **原版发型双重重绘**<br>`[341]` `Vanilla Hairs and Beards Retextured` vs `[374]` `UNAGI Vanilla Hairs` | 实查磁盘路径：**183 张原版发型贴图路径完全重合**（`[341]` 263 张、`[374]` 237 张）。后置 `[374]` UNAGI 生效于原版头发，`[341]` 保留胡须及未重叠部分。 | 零报错，当前保留未动；按对原版发型的画风偏好随时可调序或二选一。 |
| **🔍 贴图覆盖<br>(Item 2 · 轻度叠加)** | **餐食贴图重绘叠加**<br>`[154]` `Rustic Meal Retexture` vs `[339]` `[TW1.7]堂丸贴图重置~食物` | 两者均含 Patch 重定向原版餐点贴图；后置 `[339]` 堂丸覆盖原版餐食，而 `[154]` 仍保留对 VCE/Stews/Odyssey 扩展餐点的质朴木盘覆盖。 | 良性叠加无报错；若希望原版餐食也呈中世纪木盘风，可将 `[154]` 移至 `[339]` 之后。 |
| **✅ 良性互补** | **双套炖锅与多套钓鱼生态**<br>`[153]` VCE-Stews + `[423]` Campfire Stews；`[072]` VCEF 体系 + `[223]` `[HLS]` 鱼塘 + `[422]` Fishing Spots | 柴火大锅炖菜与营火瓦锅炖菜食谱互补；VCEF 河流捕鱼/渔笼/宝箱与 Odyssey 官方鱼类人工鱼塘互补，但同时存在两套鱼类物品体系。 | 无需改动，贴合农牧与生活沉浸感；建家按需选用即可。 |
| **✅ 良性互补** | **双套开箱抽奖与桌游博弈**<br>`[239]` `Alpha Random` + `[355]` `Loot Boxes` + `[357]` `Tabletop Trove` | 袭击者掉落宝箱、神秘红箱金银抽盲盒与酒馆桌游各自独立、互不抢占，完美覆盖男方抽奖博弈需求。 | 强烈建议全留。 |
| **✅ 良性互补** | **AI 动态对话 + 本地台词库**<br>`[013]`/`[014]`/`[209]` `RimTalk` 体系 + `[210]` `SpeakUp` + `[010]` `Interaction Bubbles` | `RimTalk` 由房主调 API 生成深度上下文对话，`SpeakUp` 丰富未触发 LLM 时的常规社交互动日志，`Interaction Bubbles` 统一负责气泡可视化。 | 推荐全留（联机已由 `RimStream` 内置 `RimTalkCompatBridge` 桥接同步）。 |
| **✅ 已自动去重** | **中世纪双主干协同**<br>`[092]` `VFE - Medieval 2` + `[095]` `Medieval Overhaul` → `[348]` `ReplaceLib` + `[349]` `Medieval Overlap Remover` | 运行期已自动将 `VFEM2` 重复的葡萄酒、蜂箱、蜂蜜、蜜酒、城墙、壁炉、毛皮床等统一合并至 `Medieval Overhaul` 体系。 | 已达最优状态，勿拆散。 |
| **✅ 良性互补** | **六套 ASF 存储 / 健康栏 / 鼠族高清双包**<br>ASF 6 套存储；`[049]` Nice Health Tab + `[278]` Compact Hediffs；`[388]` Ratkin HD + `[389]` 1.7 Patch | 6 套存储共享 ASF 底层、外观风格互补（现代容器已被 WTL 锁死）；Nice Health Tab 负责插画、Compact Hediffs 负责精简症状列表；`[389]` 精准覆盖 1.7 变更路径的 343 张并补 21 张新路径，与 `[388]` 拼齐 512×512 高清鼠族贴图。 | 全部建议保留；旅馆路线（`Hotels & Recreation` vs `Hospitality + Gastronomy`）及中世纪基因路线（`Medieval Gene Assembler` vs `Fantasy Biotech`）仍按规范文档保留给客户二选一拍板。 |

## 四、全量 570 项模组分类目录

> **图例说明**：`序号` 为双端 `ModsConfig.xml` 精确加载位次（`[000]`–`[569]`）；`版本` 中 `1.7 原生` 指 `About.xml` 显式声明 `1.7`，`1.6 验通` / `1.5 验通` 指仅声明至对应旧版但已通过 RimWorld 1.7 实机冷启动、读档与步进 0 报错验证。

### 1. 官方核心、全 DLC 与联机引擎（共 8 项）

> RimWorld 1.7 本体、五大官方 DLC（Royalty / Ideology / Biotech / Anomaly / Odyssey），以及 `RimStream` 主机权威联机引擎与 `RimBridgeServer` 实机测试桥。

| 序号 | 模组名称 | packageId | 工坊ID/来源 | 版本 | 批次 | 中文简介 |
| :---: | :--- | :--- | :---: | :---: | :---: | :--- |
| `[002]` | RimWorld Core（原版核心） | `Ludeon.RimWorld` | Official | Official (1.7) | 基座405 | RimWorld 1.7（Waylith）官方核心本体，提供基础世界生成、殖民地模拟与玩法规则。 |
| `[003]` | Royalty（皇权 DLC） | `Ludeon.RimWorld.Royalty` | Official | Official (1.7) | 基座405 | 官方皇权 DLC：引入破碎帝国、贵族头衔、灵能体系与机械集群等核心机制。 |
| `[004]` | Ideology（文化 DLC） | `Ludeon.RimWorld.Ideology` | Official | Official (1.7) | 基座405 | 官方文化 DLC：引入信仰理念、模因、戒律、圣物搜寻与特色风格系统。 |
| `[005]` | Biotech（生物科技 DLC） | `Ludeon.RimWorld.Biotech` | Official | Official (1.7) | 基座405 | 官方生物科技 DLC：引入生育与儿童成长、基因编辑、血族死眠与机械师系统。 |
| `[006]` | Anomaly（异象 DLC） | `Ludeon.RimWorld.Anomaly` | Official | Official (1.7) | 基座405 | 官方异象 DLC：引入虚空巨石、异常实体收容、活铁科技与克苏鲁式恐怖事件。 |
| `[007]` | Odyssey（奥德赛 DLC） | `Ludeon.RimWorld.Odyssey` | Official | Official (1.7) | 基座405 | 官方奥德赛 DLC：引入新型生态地貌、渔业、地标探索与高阶远征内容。 |
| `[025]` | RimBridgeServer | `brrainz.rimbridgeserver` | Local | 1.7 原生 | 基座405 | 本地开发的 RimWorld 1.6/1.7 实时自动化与调试桥接服务，用于实机状态巡检与验证。 |
| `[026]` | RimCoop | `sanguodxj.rimcoop` | Local | 1.7 原生 | 基座405 | 本地开发的 RimWorld 1.7 主机权威镜像世界多人联机核心模组，支持房主开房与客机同步共玩。 |

### 2. 底层框架、前置库、科技锁与性能护航（共 31 项）

> Harmony、HugsLib、VEF、HAR、ASF、Facial Animation、Processor Framework 等公共前置库，`World Tech Level` 全局科技锁，以及长存档 GC/瘦身/性能分析与离线排序工具。

| 序号 | 模组名称 | packageId | 工坊ID/来源 | 版本 | 批次 | 中文简介 |
| :---: | :--- | :--- | :---: | :---: | :---: | :--- |
| `[000]` | Harmony | `brrainz.harmony` | `2009463077` | 1.7 原生 | 基座405 | C# 运行时方法补丁底层库，绝大多数功能型模组的必备前置依赖。 |
| `[001]` | Loading Progress | `ilyvion.LoadingProgress` | `3535481557` | 1.7 原生 | 基座405 | 在游戏启动时提供细粒度分阶段加载进度窗口，便于观察大型模组包启动过程。 |
| `[008]` | World Tech Level | `m00nl1ght.WorldTechLevel` | `3414187030` | 1.7 原生 | 基座405 | 全局科技锁核心模组：创世时限制世界最高科技时代（中世纪），自动过滤高科派系、科技与建筑。 |
| `[011]` | HugsLib | `UnlimitedHugs.HugsLib` | `818773962` | 1.6 验通 | 基座405 | 经典共享模组前置库，为依赖它的模组提供统一设置、日志与生命周期钩子（活动账号订阅 `818773962`，旧跨账号残留副本已清理）。 |
| `[017]` | No Missing Gene Icons | `Mlie.NoMissingGeneIcons` | `2890795292` | 1.7 原生 | 基座405 | 自动为第三方模组新增化学物质生成的成瘾/抗性基因补全图标，消除缺失贴图报错。 |
| `[027]` | Dubs Performance Analyzer | `Dubwise.DubsPerformanceAnalyzer.steam` | `2038874626` | 1.7 原生 | 基座405 | 深度 CPU/Tick 耗时分析工具，帮助玩家与开发者定位大型模组包中的性能瓶颈。 |
| `[031]` | XML Extensions | `imranfish.xmlextensions` | `2574315206` | 1.7 原生 | 基座405 | 扩展 XML 补丁语法并支持纯 XML 定义模组设置与增强型 XML 错误堆栈追踪。 |
| `[033]` | Humanoid Alien Races | `erdelf.HumanoidAlienRaces` | `839005762` | 1.7 原生 | 基座405 | 外星人种族框架（HAR）：所有非人类自定义类人种族与派系模组的核心前置底层。 |
| `[034]` | Adaptive Storage Framework | `adaptive.storage.framework` | `3033901359` | 1.6 验通 | 基座405 | 自适应存储框架（ASF）：支持按存放物品动态切换贴图外观与精细堆叠规则的现代存储底层。 |
| `[036]` | Vanilla Expanded Framework | `OskarPotocki.VanillaFactionsExpanded.Core` | `2023507013` | 1.7 原生 | 基座405 | Vanilla Expanded 系列核心前置框架（VEF），提供派系、装备、技能、建筑与通用机制共享库。 |
| `[038]` | [NL] Facial Animation - WIP | `Nals.FacialAnimation` | `1635901197` | 1.7 原生 | 基座405 | 面部动画核心框架（WIP）：为殖民者提供眨眼、工作、战斗、社交、倒地等动态表情渲染底层。 |
| `[039]` | Ideo Tick Optimization | `sakurata.ideotickopt` | `3692498711` | 1.6 验通 | 基座405 | 跳过无人信奉的文化戒律每帧运算，显著缓解多文化/多派系中后期存档的 TPS 下降问题。 |
| `[040]` | [OA]Oberonia Aurea Framework | `OARK.OberoniaAurea.Framework` | `3713589764` | 1.7 原生 | 基座405 | 金雀花（Oberonia Aurea）系列扩展的必要前置公共框架。 |
| `[042]` | Custom Quest Framework | `HaiLuan.CustomQuestFramework` | `2978572782` | 1.7 原生 | 基座405 | 自定义任务与自定义剧情地图编辑框架，为多个剧情事件与种族冒险模组提供底层支持。 |
| `[052]` | Ariandel Library | `Ariandel.AriandelLibrary` | `3665997350` | 1.7 原生 | 基座405 | Ariandel 系列模组的公共代码与特效工具库。 |
| `[061]` | Fortified Features Framework | `AOBA.Framework` | `3498575851` | 1.7 原生 | 基座405 | AOBA 系列模组共用的统一功能底层框架（Fortified Features Framework）。 |
| `[073]` | [SYR] Processor Framework - Legacy Edition | `syrchalis.processor.framework` | `3818640415` | 1.7 原生 | 基座405 | [SYR] 通用加工器框架 1.7 传承版（活动账号订阅 `3818640415`，旧跨账号残留副本已清理），Medieval Overhaul 等酿造加工链核心前置。 |
| `[090]` | Tabula Rasa | `neronix17.toolbox` | `1660622094` | 1.7 原生 | 第三批(1.7) | Neronix17 公共代码工具库（原 [O21] Toolbox），为 Outland 系列及其他模组提供基础框架。 |
| `[091]` | Outland - Core | `Neronix17.Outland.Core` | `2755501685` | 1.7 原生 | 第三批(1.7) | Outland 中世纪奇幻系列核心底层模块，为 Outland 基因、家具与地板扩展提供共享支持。 |
| `[100]` | Ancot Library | `Ancot.AncotLibrary` | `2988801276` | 1.7 原生 | 基座405 | Ancot 系列种族（米莉拉、绮罗等）共用的核心前置代码库。 |
| `[111]` | [NL] Facial Animation - Experimentals | `Nals.FacialAnimationExperimentals` | `2581693737` | 1.7 原生 | 基座405 | [NL] Facial Animation 人类实验性扩展资源包，提供更丰富的眼型、表情纹理与种族补丁接口。 |
| `[149]` | Hive Creature Framework | `HaiLuan.HiveCreatureFramework` | `3610194164` | 1.7 原生 | 基座405 | 蜂巢集群生物底层框架（Hive Creature Framework），支撑虫群/血肉巢穴等集体生物单位生产与生态机制。 |
| `[162]` | AutoSortPlus | `sanguodxj.autosortplus` | Local | 1.7 原生 | 基座405 | 本地开发的 1.7 智能模组排序与静态冲突分析工具（AutoSortPlus），离线扫描 XML 与 Harmony 补丁并分级提示。 |
| `[163]` | [HAR]Universal Race and Xeno Fix - 通用种族异种基因修复 | `mingyue.UniversalRaceAndXenoFix` | `3748310957` | 1.7 原生 | 基座405 | [HAR] 通用种族与异种基因修复：自动纠正任务/事件生成角色时出现的种族与异种基因错配问题。 |
| `[164]` | HAR BodyPart Animate FrameWork | `dtrndg.haranimate` | `3761190956` | 1.7 原生 | 基座405 | HAR 身体部位程序化动画框架：通过数学曲线驱动耳朵、尾巴、翅膀、犄角实现呼吸与摆动动态效果。 |
| `[168]` | Better GC: Mothballed and World Pawns | `GwinnBleidd.MothballedAndDeadPawns` | `2982026860` | 1.6 验通 | 基座405 | 长存档 GC 性能护航：智能封存非活跃角色并清理冗余世界角色，显著减轻中后期存档膨胀与卡顿。 |
| `[169]` | Savegame Shrinker | `HopeSeekr.BetterRimworlds.SavegameShrinker` | `2978713095` | 1.7 原生 | 基座405 | 存档瘦身工具：可按需清理长期运行（10 年+）存档中的冗余历史记录与膨胀数据，提升存读档与运行速度。 |
| `[170]` | Mid-saver Saver | `Owlchemist.MidSaverSaver` | `3261311100` | 1.7 原生 | 基座405 | 中途增删模组急救工具箱：内置多项默认关闭的存档修复开关，供排障急救时按需勾选。 |
| `[171]` | FPS And TPS | `Yuki.FPSAndTPS` | `3264612179` | 1.6 验通 | 基座405 | 轻量级屏幕实时 FPS 与 TPS 帧率/刻速监控显示，支持自定义刷新间隔。 |
| `[350]` | ReplaceLib | `ferny.ReplaceLib` | `3417393194` | 1.7 原生 | 第三批(1.7) | 运行期 Def/配方替换底层工具库（ReplaceLib），为 `Medieval Overlap Remover` 提供核心去重能力。 |
| `[356]` | Better Gene Graphics Framework | `telardo.BetterGeneGraphicsFramework` | `2880940958` | 1.7 原生 | 第三批(1.7) | 基因外观图形增强框架（BGFF），为各类多形态、多颜色外观基因提供底层渲染支持。 |

### 3. 中世纪世界观主干、派系大修与时代转换补丁（共 25 项）

> `Medieval Overhaul` 与 `VFE - Medieval 2` 双中世纪核心主干、MO 官方及扩展中世纪势力、`Medieval Overlap Remover` 重叠去重与各项高科/异象/医药/锻造中世纪转换补丁。

| 序号 | 模组名称 | packageId | 工坊ID/来源 | 版本 | 批次 | 中文简介 |
| :---: | :--- | :--- | :---: | :---: | :---: | :--- |
| `[094]` | Vanilla Factions Expanded - Medieval 2 | `OskarPotocki.VFE.Medieval2` | `3444347874` | 1.7 原生 | 第三批(1.7) | VFE 中世纪 2：融合旧版中世纪与维京派系，新增中世纪王国、维京氏族、以物易物行商公会与丰富冷兵器。 |
| `[097]` | Medieval Overhaul | `DankPyon.Medieval.Overhaul` | `3219596926` | 1.7 原生 | 基座405 | 中世纪大修（Medieval Overhaul）核心本体：重构木材/矿石/皮革/锻造/农业/酿造/派系与古林生态的中世纪主干。 |
| `[098]` | Medieval Overhaul: House Roxmont | `DankPyon.Medieval.Overhaul.House.Roxmont` | `3526042587` | 1.6 验通 | 基座405 | 中世纪大修官方附属家族：新增罗克斯蒙特家族派系、板甲装备、罗克斯黑啤酒与专属风味内容。 |
| `[103]` | Medieval Overhaul: QoL & Fixes | `EEG.MedievalOverhaul.QoLFixes` | `3796380591` | 1.7 原生 | 基座405 | 中世纪大修实用体验与缺陷修复包：为加工器/燃料建筑加入设置复制粘贴，并支持倾倒水桶灭火。 |
| `[120]` | Dark Ages : Medieval Tools | `Van.DATools` | `3028566550` | 1.7 原生 | 基座405 | 黑暗时代中世纪农工工具包：新增多款中世纪风格农具、矿镐与建筑工具以提升作业效率。 |
| `[133]` | Medieval Overhaul: House Ignivar | `BigT.HouseIgnivar` | `3712538846` | 1.6 验通 | 基座405 | 中世纪大修附属势力「伊格尼瓦尔家族」，新增家族派系、中世纪武器、护甲与特色餐食。 |
| `[134]` | Medieval Overhaul: Barbarians (Continued) | `zal.mobarbarians` | `3601347953` | 1.6 验通 | 基座405 | 中世纪大修附属「野蛮人」扩展：新增蛮族派系与部落掠夺向中世纪游玩体验。 |
| `[136]` | Divine Order | `BotchJob.divineorder` | `3017163907` | 1.7 原生 | 基座405 | 神圣骑士团（Divine Order）：新增中世纪奇幻教会派系及其专属武器、板甲、服饰与文化风格。 |
| `[174]` | Medieval Overhaul: Royalty | `Accurex.MedievalEmpireOverhaul` | `2646321064` | 1.7 原生 | 基座405 | 中世纪大修官方皇权帝国适配补丁，将破碎帝国派系与机制全面中世纪化。 |
| `[175]` | Medieval Overhaul: Toggleable Stuff | `Accurex.MedievalOverhaul.Stuff` | `2898440531` | 1.7 原生 | 基座405 | 中世纪大修可开关材质补丁：允许自定义开关 MO 的矿石、木材与织物等原材料替换规则。 |
| `[178]` | Medieval Fantasy Themed Quest Rewards | `BotchJob.medievalfantasyquestrewards` | `2955864975` | 1.7 原生 | 基座405 | 将原版高科任务奖励物品的名称、描述与贴图全面重塑为中世纪奇幻风味（功能与原版一致）。 |
| `[179]` | Medieval Medicines Medieval Overhaul Edition | `JoeDaly.MedMeds.MO` | `2883228057` | 1.7 原生 | 基座405 | 中世纪大修专用医药扩展：新增中世纪草药药品、义肢、休眠替代装置与各类魔药。 |
| `[180]` | Medieval Tailor Continued | `Tinda.Medieval.Tailor.Continued` | `3512201406` | 1.7 原生 | 基座405 | 中世纪裁缝续作独立版：扩充丰富的中世纪风格常服、斗篷、头饰与裁缝配方。 |
| `[181]` | Hooded Helms addon for Medieval Overhaul | `JoeDaly.HoodedHelms` | `2872166785` | 1.7 原生 | 基座405 | 中世纪大修兜帽头盔扩展包：新增多款兼具防护与帅气造型的兜帽头盔。 |
| `[183]` | Farmable Neutroamine - Medieval | `JoeDaly.Neutro.Medieval` | `2826944163` | 1.7 原生 | 基座405 | 中世纪可种植中性胺：新增中世纪科技解锁的「中性叶」作物，可在中世纪炼药台提炼中性胺。 |
| `[184]` | Medieval Overhaul Deep Vein Mining | `Phant0m5.MODeepVeinMines` | `2942453140` | 1.7 原生 | 基座405 | 中世纪大修深层矿井补丁：将深钻机与扫描仪转化为中世纪深脉矿井与勘探台。 |
| `[186]` | Medieval Adventures: Implants | `Seti.Medieval.Implants` | `3397035499` | 1.7 原生 | 基座405 | 中世纪冒险-野兽植入体：利用猎杀奇幻生物获取的身体部位改造殖民者以增强战力。 |
| `[328]` | Medieval Fantasy Themed Rare Resources | `BotchJob.medievalfantasyrareresources` | `2942661554` | 1.7 原生 | 基座405 | 将原版玻璃钢、铀、合成纤维与超织物等稀有材料重塑为中世纪奇幻稀有材料名称与贴图（属性不变）。 |
| `[329]` | Medieval Fantasy Themed Relic Quests | `BotchJob.medievalfantasythemedrelicquests` | `3035624471` | 1.7 原生 | 基座405 | 将文化 DLC 的圣物搜寻任务及相关要素整体替换为中世纪奇幻叙事风格与贴图。 |
| `[330]` | Medieval Backstories Patch | `GrassTypeFire.Medieval.BackstoriesPatch` | `3170653412` | 1.7 原生 | 第三批(1.7) | 将原版及第三方模组中更多背景故事归入中世纪分类，解决科技锁下人物背景池过窄的问题。 |
| `[332]` | Medieval Isekai Guild | `Bloodysanny.Medieval.Isekai.Guild` | `3719979966` | 1.6 验通 | 基座405 | 将 `GUILD FACTION ADD-ON`（异世界冒险者公会）的两个派系科技等级调整为中世纪，确保在科技锁下正常运作。 |
| `[351]` | Medieval Overlap Remover | `joeownage.overlap.remover` | `3455187565` | 1.7 原生 | 第三批(1.7) | 借助 ReplaceLib 自动消除 `Medieval Overhaul` 与 `VFE - Medieval 2` 之间的蜂箱、蜂蜜、蜜酒、葡萄、葡萄酒、城墙、壁炉等重复内容。 |
| `[352]` | Medieval Overhaul - Component Replacement Patch - (Continued) | `Jabba.MOComponentRep` | `3246144126` | 1.7 原生 | 第三批(1.7) | 将原版及模组配方中的工业零部件替换为 MO 基础零件，使各类装备与建筑在不脱离中世纪科技的情况下正常制造。 |
| `[387]` | Medieval Anomaly Tweak | `shuimohexian.MedievalAnomalyTweak` | `3387270759` | 1.6 验通 | 第四批(1.6) | 异象 DLC 中世纪适配补丁：去除活铁塑造与实体收容的电力前置、改用活铁燃料驱动，并将工业异象科技交由科技锁过滤。 |
| `[416]` | Medieval Repair | `SM.MedievalRepair` | `2955709750` | 1.6 验通 | 第四批(1.6) | 将「修理建筑」时的现代电焊视听特效替换为贴合中世纪的铁锤敲打视听效果。 |

### 4. 种族全家桶与种族扩展（共 63 项）

> 六大高颜值异星种族全家桶（鼠族/金雀花、萌螈、米莉拉、绮罗、龙娘、玉兰）及其派系、基因、中世纪适配、面部/耳尾动画、服饰、发型、高清贴图与命名扩展。

| 序号 | 模组名称 | packageId | 工坊ID/来源 | 版本 | 批次 | 中文简介 |
| :---: | :--- | :--- | :---: | :---: | :---: | :--- |
| `[037]` | MoeLotl Race | `HenTaiLoliTeam.Axolotl` | `3292351432` | 1.6 验通 | 基座405 | 萌螈族本体：以六角蝾螈演化的东方修真风类人种族，拥有断肢再生能力与需丹药打通的螈气体系。 |
| `[047]` | MoeLotl Faction Expand | `HenTaiLoliTeam.Axolotl.FactionExpand` | `3412260468` | 1.6 验通 | 第四批(1.6) | 萌螈族派系扩展：新增永久敌对隐藏派系「赤血宗」、专属袭击、武器服装及双档难度配置。 |
| `[048]` | MoeLotl: Rigor Mortis | `fxz.moelotlzombie.update` | `3454053400` | 1.6 验通 | 基座405 | 萌螈族尸僵扩展（七日重生）：为萌螈体系加入僵尸危机与道法主题特色机制与威胁。 |
| `[056]` | NewRatkinPlus | `Solaris.RatkinRaceMod` | `1578693166` | 1.7 原生 | 基座405 | 鼠族本体（NewRatkinPlus）：高人气类人鼠耳种族，含专属科技、职业服饰、高穿武器与罗蒂叙事者。 |
| `[057]` | [OA]Ratkin Gene Expand | `OARK.RatkinFaction.GeneExpand` | `3300291918` | 1.7 原生 | 基座405 | [OA]鼠族基因扩展（可独立运行）：新增 30 种特色基因并调整塑形仓耗时与近视机制。 |
| `[058]` | Ratkin Anomaly+ | `fxz.ratkinanomaly.update` | `3293914637` | 1.7 原生 | 基座405 | 鼠族异象扩展：结合 Anomaly 机制加入鼠族主题异常实体与高难度中世纪奇幻威胁。 |
| `[059]` | Squeaky Ratkin | `coahuilite.squeakyratkin` | `3758115669` | 1.7 原生 | 基座405 | 轻量化鼠族音效模组：为鼠族角色日常活动加入可爱的吱吱叫声效。 |
| `[060]` | [OA]Ratkin Scenario: Snowstorm Orphan | `OARK.RatkinFaction.ScenarioExpand.Snowstorm` | `3381392312` | 1.7 原生 | 基座405 | [OA]鼠族剧本扩展：完整重制《风雪的遗孤》剧情开局与相关事件内容。 |
| `[067]` | [OA]Ratkin Faction: Oberonia aurea | `OARK.RatkinFaction.OberoniaAurea` | `3159926804` | 1.7 原生 | 基座405 | [OA]金雀花帝国：大型鼠族衍生派系与世界观扩展（高科部分由 WTL 科技锁自动过滤，保留中世纪与剧情内容）。 |
| `[078]` | Gloomy Dragonian race | `RooAndGloomy.DragonianRaceMod` | `2960593459` | 1.7 原生 | 基座405 | 复古龙娘种族本体：融合龙族特征与人类外形的复古画风种族，体格强健、擅长近战。 |
| `[101]` | Milira Race | `Ancot.MiliraRace` | `3256974620` | 1.7 原生 | 基座405 | 米莉拉（Milira）种族本体：自带光环、羽翼与独特能力体系的天空精灵类人种族。 |
| `[102]` | Milira Race Gene Patch | `Ancot.MiliraRaceGenePatch` | `3257000248` | 1.6 验通 | 基座405 | 米莉拉种族基因兼容补丁，补齐与 Biotech 基因系统的种族适配。 |
| `[104]` | Kiiro Race | `Ancot.KiiroRace` | `2988200143` | 1.7 原生 | 基座405 | 绮罗（Kiiro）种族本体：猫耳兽娘类人种族，拥有多派系、精致日常与女仆服饰及独立背景设定。 |
| `[105]` | Milira Makeshift Medieval Patch - 米莉拉简陋中世纪补丁 | `miliramedieval.worldisolation` | `3822153942` | 1.7 原生 | 基座405 | 米莉拉简陋中世纪补丁：为米莉拉补齐适配 Medieval Overhaul 的中世纪科技、服装贴图与探索事件。 |
| `[106]` | Kiiro Race Gene Patch | `Ancot.KiiroRaceGenePatch` | `2988200826` | 1.6 验通 | 基座405 | 绮罗种族基因兼容补丁，实现绮罗与 Biotech 基因系统的深度兼容。 |
| `[107]` | Kiiro Race - Orange Cat Xenotype (绮罗橘猫异种) | `ZuoYao.KiiroOrangeCat` | `3674298993` | 1.7 原生 | 基座405 | 绮罗橘猫异种分支：新增大胃烹饪与高承重肉肉橘猫基因，并重绘全套 XL 橘猫体型服饰贴图。 |
| `[110]` | Hyacinth's Ratkin Facial Animation | `fxz.Ratkin.FacialAnimation` | `2852881266` | 1.7 原生 | 基座405 | 为鼠族（NewRatkinPlus）适配 [NL] Facial Animation 动态面部表情。 |
| `[112]` | Milira Race Facial Animation | `Ancot.MiliraRaceFacialAnimation` | `3260848700` | 1.6 验通 | 基座405 | 为米莉拉种族适配 [NL] Facial Animation 动态面部表情。 |
| `[113]` | Kiiro Race - Maine Coon Xenotype (绮罗缅因异种) | `ZuoYao.KiiroMaineCoon` | `3706665681` | 1.7 原生 | 基座405 | 绮罗缅因异种分支：新增 1.5 倍体型血量「温柔的巨人」与近战 AOE「猫猫大姐大」基因及专属耳尾贴图。 |
| `[121]` | Ratkin Medievalization | `amegakull.AMErtknMid` | `3740036627` | 1.7 原生 | 第三批(1.7) | 鼠族中世纪化补丁：将鼠族派系与装备科技等级从工业调至中世纪，使其在科技锁环境下正常生成。 |
| `[122]` | Ratkin Weapons+ | `bbb.ratkinweapon.morefailure` | `2779404660` | 1.7 原生 | 基座405 | 鼠族武器扩展+：新增多款鼠族冷兵器与服饰（高科火器由 WTL 科技锁自动屏蔽，保留中世纪装备）。 |
| `[123]` | Ratkin Faction+ | `fxz.ratkinfaction` | `3036302713` | 1.7 原生 | 基座405 | 鼠族派系扩展+：新增默认敌对的「鼠族军阀」势力及其专属单位。 |
| `[124]` | Ratkin Knights+ | `RKK.RatKnights.Core` | `3394862242` | 1.7 原生 | 基座405 | 鼠族骑士团扩展+：新增骑士团祭坛、骑士礼堂机制、高战力友军招募与荣耀试炼挑战。 |
| `[125]` | Ratkin Medieval Steel Patch | `xiayuan2004.ratkinmedievalsteelpatch` | `3834120526` | 1.7 原生 | 基座405 | 鼠族中世纪钢替换补丁：将 MO 环境下鼠族装备原本消耗的原版钢改为铁锭，契合中世纪科技树进度。 |
| `[126]` | Ratkin Alchemy+ | `rka.ratkinalchemy` | `3811315616` | 1.7 原生 | 基座405 | 鼠族炼金术扩展+（基于鼠族异象）：新增流亡炼金术士开局、异端女巫养成、修道院/古墓探索与炼金死灵玩法。 |
| `[141]` | [OA]Stepped Flower Cake | `WW.OberoniaAurea.SteppedFlowerCake` | `3379736801` | 1.7 原生 | 基座405 | [OA]金雀花趣味道具小扩展，新增玩梗向「脚踩花糕」互动制作内容。 |
| `[142]` | Ratkin Underground+ | `RKU.RatkinUnderground` | `3613814532` | 1.7 原生 | 基座405 | 鼠族地下抵抗军扩展+：基于风信子小说世界观，新增鼠族游击队剧情线、特殊地图与探索奇遇（高科由 WTL 锁死）。 |
| `[143]` | Kiiro Story: Events Expanded | `Ancot.KiiroStoryEventsExpanded` | `3036480100` | 1.7 原生 | 基座405 | 绮罗故事事件扩展：新增多组绮罗派系专属随机事件与角色互动（注：已精准清理上游 12-17 更新误留的 2 个重复扩展名文件 `CuringSnackA/B.JPG`，实机 0 WARN/ERROR）。 |
| `[144]` | Yuran race | `RooAndGloomy.YuranRaceMod` | `2844129100` | 1.7 原生 | 基座405 | 玉兰（Yuran）种族本体：以兔耳巫女文化为核心的少数女性类人种族，含专属服饰、武器与巫女能力。 |
| `[145]` | Dragonian Mix | `kalospacer.DragonianMix` | `2961683592` | 1.7 原生 | 基座405 | 复古龙娘派系与剧本补丁：为龙娘补充友好/敌对派系、专属背景故事、开局剧本与工作适配。 |
| `[146]` | 松鼠基因 | `NightOcean.SquirrelGenes` | `3733696954` | 1.7 原生 | 基座405 | 鼠族衍生「松鼠种」基因与异种扩展：偏向山地农牧手工业，附带松鼠球技能与专属背景故事。 |
| `[165]` | [DG] Milira BodyPart Animation | `dtrndg.milirabodypartanimate` | `3762460912` | 1.7 原生 | 基座405 | 基于 HAR 身体部位动画框架的米莉拉专属光环与羽翼动态动画包。 |
| `[192]` | [OA]Ratkin : Knight Order(Furniture) | `OARK.RatkinKnightOrderFurniture` | `3492088220` | 1.6 验通 | 基座405 | [OA] 鼠族骑士团先行家具包：新增 21 件特色骑士团家具、2 把武器及可查阅通知的「骑士信箱」。 |
| `[193]` | Ratkin Apparel Expanded (1.6 fix) | `MoManaCha.RatkinApparelExpanded1.6fix` | `3715792524` | 1.6 验通 | 基座405 | 鼠族服装扩展 1.6 修复版：修复新版鼠族中服装 ThingDef 与染色属性错误，恢复全套扩展服饰显示。 |
| `[194]` | [DG] Ratkin BodyPart Animation | `dtrndg.rkbodypartanimate` | `3761197692` | 1.7 原生 | 基座405 | 基于 HAR 身体部位动画框架的鼠族耳朵与尾巴动态摆动动画包。 |
| `[197]` | MoeLotl Facial Animation | `HenTaiLoliTeam.Axolotl.FA` | `3292354961` | 1.6 验通 | 基座405 | 为萌螈族（MoeLotl Race）适配 [NL] Facial Animation 动态面部表情。 |
| `[198]` | TAWM's MoeLotl | `TAWM.ML` | `3497111393` | 1.7 原生 | 基座405 | TAWM 萌螈个人扩展包：为萌螈新增原创服装、发型、动态表情与可爱玩偶摆件。 |
| `[199]` | SomeMoelotlApparel | `sinol.axolotlapparel` | `3587013952` | 1.6 验通 | 基座405 | 萌螈服装小包（SomeMoelotlApparel）：为萌螈增添多款可爱日常小衣服。 |
| `[200]` | MoeLotl Settlement Trade Faction Fix | `vorsel.moelotl.settlementtradefactionfix` | `3783743602` | 1.7 原生 | 基座405 | 修复萌螈派系据点贸易库存中出售的萌螈不归属萌螈派系的错位问题，并兼容 Real Faction Guest。 |
| `[201]` | Kiiro Race Facial Animation | `Ancot.KiiroFacialAnimation` | `2991489003` | 1.6 验通 | 基座405 | 为绮罗族（Kiiro Race）适配 [NL] Facial Animation 动态面部表情。 |
| `[202]` | Kiiro Race - Siamese Xenotype (绮罗暹罗异种) | `ZuoYao.KiiroSiamese` | `3726273824` | 1.7 原生 | 基座405 | 绮罗暹罗异种分支：新增耐高温与采矿高手基因，且小黑脸贴图会随环境温度（25℃ 阈值）深浅变化。 |
| `[203]` | Kiiro Race - Ragdoll Xenotype (绮罗布偶异种) | `ZuoYao.KiiroRagdoll` | `3739674393` | 1.7 原生 | 基座405 | 绮罗布偶异种分支：新增高美观/社交且可定期梳毛产柔顺毛发的「猫咪仙女」与「玻璃胃」基因及专属外观。 |
| `[204]` | 绮罗服装扩展 | `Alive.KiiroYeClothes` | `3750208980` | 1.7 原生 | 基座405 | 绮罗服装扩展包：由多位画师联手为绮罗新增多套精致服饰。 |
| `[205]` | Kiiro Catmint Food Expanded | `PikaJo.KiiroCatmintFoodExpend` | `3669848797` | 1.6 验通 | 基座405 | 绮罗猫薄荷料理扩展：新增 6 款猫薄荷风味特色美食，非绮罗角色同样可享用。 |
| `[251]` | MoeLotl: Rigor Mortis — 1.7临时兼容补丁 | `MiracurKJC.RigorMortis.Compat17` | `3819738079` | 1.7 原生 | 基座405 | 萌螈尸僵 1.7 临时兼容补丁：兼容 Melee Animation 避免反击打断近战动作，并修复 1.7 阳光寻路与突袭倒地通知。 |
| `[263]` | Ratkin Hairstyle Expanded | `MoManaCha.RKHairExpanded` | `3329107474` | 1.6 验通 | 基座405 | 鼠族发型扩展（MoManaCha）：为鼠族额外新增 5 款可爱专属发型。 |
| `[264]` | Ratkin Hair Plus | `RPowder.RatkinHairPlus` | `3523307344` | 1.6 验通 | 基座405 | 鼠族发型补充包（Ratkin Hair Plus）：为鼠族增添更多新发型选择。 |
| `[313]` | Yuran Facial Animation | `Ancot.YuranFacialAnimation` | `2876425160` | 1.6 验通 | 基座405 | 为玉兰族（Yuran Race）适配 [NL] Facial Animation 动态面部表情。 |
| `[314]` | Gloomy Dragonian Facial Animation | `Talos.DragonianFacialAnimation` | `3518304838` | 1.7 原生 | 基座405 | 复古龙娘动态面部表情 1.6/1.7 维护版（与 Ancot 交接维护，支持随肤色联动的龙娘表情）。 |
| `[316]` | Kiiro Ear and Tail Animation+ | `aota.kiiro.ear.tail.animation.plus` | `3761021694` | 1.7 原生 | 基座405 | 轻量化绮罗专属耳朵与尾巴动态摆动动画扩展。 |
| `[319]` | Ratkin Apparel Layer Fix | `Corvenik.RatkinLayerFix` | `3430848970` | 1.7 原生 | 基座405 | 调整鼠族外层服饰与背包的渲染层级（外衣置于头发下、背包置于外衣上），并修复圣诞袍背面贴图命名 Bug。 |
| `[320]` | Kiiro Race贴图重绘 | `RH.KiiroRaceRetexture` | `3680312022` | 1.7 原生 | 基座405 | 以接近堂丸风格的画风重绘 Kiiro Race（绮罗族）全套基础贴图。 |
| `[333]` | MoeLotlNameExpansion | `waterbear.moelotlname` | `3559882650` | 1.6 验通 | 基座405 | 萌螈族名称扩展：为萌螈新增约 730 个名字与 170 个姓氏，大幅减少重名现象。 |
| `[339]` | 部分种族儿童穿衣修复 | `yukikaze.ChildApparelFix` | `3762397624` | 1.7 原生 | 基座405 | 修复鼠族、绮罗、萌螈等种族儿童生成时因服饰缺省仅限成人而光身的问题，自动补齐可穿戴儿童衣物标签。 |
| `[384]` | Kiiro Medieval Expansion | `Chougou.KiiroMedievalExpansion` | `3552593338` | 1.6 验通 | 第四批(1.6) | 绮罗中世纪扩展：为绮罗新增中世纪护甲，并与 MO 联动调整魅影匕首、猫爪、作战服与荆芥制品为中世纪科技与锻造/炼金配方。 |
| `[386]` | MoeLotl-FactionExpand-MeleeAnimationPatch | `Sanity.MoeLotlSeries.MeleeAnimation` | `3413342283` | 1.7 原生 | 第四批(1.6) | 萌螈全系近战动画适配补丁：为萌螈本体、派系扩展（赤血宗）与尸僵（七日重生）武器补齐 Melee Animation 动作支持。 |
| `[388]` | Ratkin Auxiliary Framework | `DARKkai.RatkinExtensionFramework` | `2928149707` | 1.6 验通 | 第四批(1.6) | DARKkai 鼠族扩展系列辅助前置框架（为鼠族背景扩展等提供底层支持）。 |
| `[389]` | Ratkin BackStory Expanded | `DARKkai.RatkinBackStoryExpanded` | `3015200738` | 1.6 验通 | 第四批(1.6) | 鼠族背景故事扩展：为 NewRatkinPlus 补充大量社区共创的鼠族童年与成年背景故事。 |
| `[390]` | Ratkin Texture Upgrade | `MoManaCha.RatkinTextureUpgrade` | `3383002343` | 1.6 验通 | 第四批(1.6) | 鼠族全资源 512×512 高清贴图升级包（972 张高清贴图，显著提升鼠族角色、装备与生物清晰度）。 |
| `[391]` | Ratkin Texture Upgrade Version 1.7 Patch | `YG.RatkinHD17` | `3840993159` | 1.7 原生 | 第四批(1.6) | 鼠族 512×512 高清贴图 1.7 适配补丁：补充并覆盖 1.7 版本新路径的 364 张高清鼠族贴图。 |
| `[429]` | Show Me Your Eyes | `Novsole.ShowMeYourEyes.Ratkin` | `3272366171` | 1.6 验通 | 第四批(1.6) | 鼠族透发显眼贴图校准包：让鼠族可爱的眼睛穿透刘海清晰可见（针对 Hyacinth 鼠族 FA Normal 眼型校准）。 |
| `[430]` | 绮罗名称拓展KiiroNameExpansion | `pulllll.kiironameexpansion` | `3567190141` | 1.6 验通 | 第四批(1.6) | 绮罗族中文随机姓名扩展：为绮罗新增 100+ 姓氏与 400+ 名字（纯简中语言库，仅服务绮罗命名）。 |
| `[456]` | 鼠族名称扩展RatkinNamePlus | `TheWWworld.RatkinNamePlus` | `3116965370` | 1.7 原生 | 基座405 | 鼠族随机姓名扩展（RatkinNamePlus）：遵循鼠族命名习惯，新增大量植物主题鼠族随机名字（纯语言命名池）。 |

### 5. 旅馆接待、社交养成、教育与 AI 互动（共 24 项）

> `Hotels and Recreation` 旅馆接待体系、`RimTalk` 实时 AI 对话与 `SpeakUp` 动态台词、恋爱联姻外交、儿童成长与双套教育系统。

| 序号 | 模组名称 | packageId | 工坊ID/来源 | 版本 | 批次 | 中文简介 |
| :---: | :--- | :--- | :---: | :---: | :---: | :--- |
| `[010]` | Interaction Bubbles | `Jaxe.Bubbles` | `1516158345` | 1.7 原生 | 基座405 | 将角色社交互动日志实时以聊天气泡形式悬浮显示在角色头顶，便于直观观看日常对话。 |
| `[013]` | RimTalk | `cj.rimtalk` | `3551203752` | 1.7 原生 | 基座405 | AI 驱动的动态对话模组：结合殖民者性格、心情、想法与殖民地现状实时生成自然互动对话。 |
| `[014]` | RimTalk Event+ | `saltgin.rimtalkeventmemory` | `3612632140` | 1.7 原生 | 基座405 | RimTalk 扩展：向对话上下文注入进行中的任务、袭击、威胁、环境与世界据点信息。 |
| `[015]` | RimTalk - Expand Memory | `cj.rimtalk.expandmemory` | `3608181242` | 1.7 原生 | 增补(RimTalk) | RimTalk 记忆扩展 v3.4.3（内置简/繁中文）：四层分层记忆（ABM/SCM/ELS/CLPA）、常识库、记忆时间线 UI 与多平台总结接口。 |
| `[016]` | RimTalk: Persona Director | `RP.RimTalk.PersonaDirector` | `3619548407` | 1.6 静态验通 | 增补(RimTalk) | RimTalk 人格导演（内置简中）：角色人格导演管理、自动生成与动态演化、预设库与人格历史记录（全走 RimTalk 本体 API）。 |
| `[032]` | 小登成长阶段更多选择 More Choices at Growth Tiers | `Laayoune.author` | `3583066936` | 1.6 验通 | 基座405 | 通过 Harmony 补丁为儿童成长阶段提供更多特质与兴趣选项，支持自由配置抽取参数。 |
| `[045]` | Romance On The Rim | `telardo.RomanceOnTheRim` | `2654432921` | 1.6 验通 | 基座405 | 丰富恋爱体验：新增「浪漫」需求以及多种情侣互动、约会想法与相关文化戒律。 |
| `[207]` | [Og] Recruit Guest | `Og.Recruit.Guest` | `3719628649` | 1.7 原生 | 基座405 | 允许玩家尝试招募任意造访殖民地的非敌对访客。 |
| `[211]` | RimTalk Dialogue Patch | `neachi.RimTalkDialoguePatch` | `3631632728` | 1.7 原生 | 基座405 | RimTalk 对话输入补丁：优化手动对话输入窗口与交互体验。 |
| `[212]` | SpeakUp畅所欲言 中文版 | `cn.speakup.ttyet` | `3445623063` | 1.7 原生 | 基座405 | 畅所欲言中文独立版（含内置汉化，无需英文原版）：基于天气、心情与状态为角色日常交互生成丰富动态台词。 |
| `[231]` | 宝宝不哭 | `Gura.babynocry` | `3682485137` | 1.7 原生 | 基座405 | 婴儿心情高于 33% 时禁止无故大哭，避免婴儿持续哭闹导致周围殖民者心情崩坏或关系恶化。 |
| `[233]` | [SH]Reading At Leisure | `Shirohane.ReadingAtLeisure` | `3656602969` | 1.7 原生 | 基座405 | 闲暇阅读：让殖民者在空闲无事可做时自动前往书架取书阅读，兼顾娱乐与学习。 |
| `[235]` | Less Stupid Romance Attempt (Continued) | `Mlie.LessStupidRomanceAttempt` | `2014603702` | 1.7 原生 | 基座405 | 减少不合理求爱行为续作：优化求爱判定，避免殖民者反复向已婚或低好感对象盲目表白刷负心情。 |
| `[236]` | RomanceAgeFix | `com.Aquin.RomanceAgeFix` | `3478283526` | 1.7 原生 | 基座405 | 长生种恋爱与生育年龄修复：消除高龄长生种与短生种之间的恋爱与生育年龄惩罚，兼容各类外星种族。 |
| `[237]` | Co-Love Relations | `Lke.Ideology.CoLovePartnerRelations` | `2987226624` | 1.7 原生 | 基座405 | 共同恋人关系扩展：为同属一人伴侣的角色建立隐含共同恋人关系，消除同床心情惩罚并优化双人/大床睡位排序。 |
| `[239]` | Vanilla Aspirations Expanded | `VanillaExpanded.VanillaAspirationsExpanded` | `3268401022` | 1.7 原生 | 基座405 | 原版愿望扩展：类《模拟人生》愿望机制，为殖民者生成个人人生愿望，达成后获得永久增益。 |
| `[240]` | Vanilla Backstories Expanded | `VanillaExpanded.VanillaBackstoriesExpanded` | `2861806869` | 1.7 原生 | 基座405 | 原版背景故事扩展：新增超过 150 条社区精选与 VE 团队撰写的原版风格角色背景故事。 |
| `[286]` | Progression: Education | `ferny.ProgressionEducation` | `3590863552` | 1.7 原生 | 第三批(1.7) | 现代化教育进度系统（Progression: Education）：新增课程、黑板、课桌、上课钟铃与系统化教学设施。 |
| `[289]` | Hotels and Recreation | `ROBTRG.HotelsAndRecreation` | `3814336747` | 1.7 原生 | 基座405 | 从零重构的高性能旅馆与娱乐系统（Hotels and Recreation）：轻量访客 AI、15 天客流预报与星级客房评分（电力机台已由 WTL 锁死）。 |
| `[338]` | Childrens Drawings | `zylle.ChildrensDrawings` | `2918817041` | 1.7 原生 | 基座405 | 新增 70+ 款可爱童趣的儿童地面粉笔画贴图，并设定地板涂鸦不再降低房间清洁度。 |
| `[346]` | Vanilla Social Interactions Expanded | `VanillaExpanded.VanillaSocialInteractionsExpanded` | `2439736083` | 1.7 原生 | 第三批(1.7) | 原版社交扩展（VSIE）：重做灵感系统、新增丰富闲暇互动、约会、教学、挚友与宿敌关系，让小人更具生命力。 |
| `[398]` | Diplomatic Marriage + | `Ionfrigate12345.DiplomaticMarriagePlus` | `3222768517` | 1.6 验通 | 第四批(1.6) | 外交联姻增强：可将文化领袖的子女嫁予原版盟友缔结永久同盟，长期锁定高好感以换取商队与军事支援。 |
| `[420]` | Wider Marriage Spot | `Inglix.WiderMarriageSpot` | `3358393642` | 1.6 验通 | 第四批(1.6) | 拓宽婚礼仪式点：支持摆放宽度超过 2×1 格的大尺寸婚礼仪式点，方便布置盛大中世纪教堂婚礼。 |
| `[433]` | We Are United | `Sl4vP0weR.WeAreUnited` | `3030804445` | 1.7 原生 | 第四批(1.6) | 家庭团聚招募（We Are United）：允许殖民者向造访商队中有亲属关系或无家可归的友好角色发起「请求团聚」以概率招募。 |

### 6. 烹饪、酿造、农牧与卫生生活（共 23 项）

> `Dubs Bad Hygiene` 卫生温控与中世纪重绘、VCE/VBE/VPE/VCEF 烹饪酿造农耕渔业全家桶、炖锅、鱼塘、捕猎陷阱与边缘仙路农耕美食。

| 序号 | 模组名称 | packageId | 工坊ID/来源 | 版本 | 批次 | 中文简介 |
| :---: | :--- | :--- | :---: | :---: | :---: | :--- |
| `[074]` | Vanilla Fishing Expanded | `VanillaExpanded.VCEF` | `1914064942` | 1.7 原生 | 基座405 | 原版渔猎扩展（VCEF）：在河流与海岸开辟捕鱼区，引入按生态分布的渔获与捕鱼玩法。 |
| `[076]` | Dubs Bad Hygiene | `Dubwise.DubsBadHygiene` | `836308268` | 1.7 原生 | 基座405 | 杜布斯卫生与温控（DBH）：引入饮水、洗浴、如厕、排污与供暖系统（工业水电由 WTL 锁死，中世纪水井/木桶可用）。 |
| `[079]` | Rimstro | `Lat.Rimstro` | `1714572710` | 1.6 验通 | 基座405 | 精致厨房餐点与厨具扩展，新增多款特色料理配方、餐厅桌面摆件与新动物（电力厨电由 WTL 锁死）。 |
| `[083]` | Vanilla Plants Expanded | `VanillaExpanded.VPlantsE` | `2134308522` | 1.7 原生 | 基座405 | 原版植物扩展（VPE）：大幅扩充蔬菜、水果与经济作物种类，与烹饪及酿造链深度联动。 |
| `[084]` | Vanilla Cooking Expanded | `VanillaExpanded.VCookE` | `2134308519` | 1.7 原生 | 基座405 | 原版烹饪扩展（VCE）：新增烤肉、汤品、甜点与调味料系统，并与钓鱼和植物扩展联动。 |
| `[086]` | Vanilla Cooking Expanded - Sushi | `VanillaExpanded.VCookESushi` | `2158539170` | 1.7 原生 | 基座405 | VCE 寿司子模块：引入寿司料理、芥末/海苔/大豆等作物与调味品，消耗渔获制作高质感餐食。 |
| `[089]` | Vanilla Fishing Expanded - Fishing Treasures AddOn | `VanillaExpanded.VCEFAddon` | `2468543398` | 1.7 原生 | 基座405 | VCEF 钓鱼宝箱附加包：将各类模组物品加入捕鱼「特殊打捞」奖池，增加垂钓随机惊喜。 |
| `[155]` | Vanilla Cooking Expanded - Stews | `VanillaExpanded.VCookEStews` | `2134312965` | 1.7 原生 | 第三批(1.7) | VCE 炖菜子模块：新增柴火炖锅与慢炖中世纪浓汤，营养高且能消除虫肉等特殊食材的心情减益。 |
| `[157]` | Food Poisoning Stack Fix (Continued) | `Mlie.FoodPoisoningStackFix` | `2843483188` | 1.7 原生 | 基座405 | 食物中毒堆叠修复：防止单份变质食物混入整堆干净餐食后导致整堆全部触发食物中毒。 |
| `[206]` | Gerrymon's Medieval DBH Retexture | `Gerrymon.MedievalDBH` | `3510803927` | 1.7 原生 | 基座405 | 中世纪风格 Dubs Bad Hygiene 贴图重绘，并将热水浴缸调整为中世纪柴火供暖而非电力驱动。 |
| `[208]` | Vanilla Cooking Expanded - Bakery | `VanillaExpanded.VCookEBakery` | `3590516685` | 1.7 原生 | 基座405 | VCE 烘焙子模块：新增烘焙烤箱及饼干、纸杯蛋糕、甜甜圈等创意甜点制作链。 |
| `[209]` | Vanilla Brewing Expanded | `VanillaExpanded.VBrewE` | `2186560858` | 1.7 原生 | 基座405 | 原版酿造扩展（VBE）：新增多类美酒、发酵桶与鸡尾酒调制体系，并与 VCE/VPE 深度联动。 |
| `[210]` | Vanilla Brewing Expanded - Coffees and Teas | `VanillaExpanded.VBrewECandT` | `2275449762` | 1.7 原生 | 基座405 | VBE 咖啡与茶子模块：新增 8 种咖啡与 9 种茶饮，每种热饮均附带独特增益效果。 |
| `[225]` | [HLS] 鱼塘 | `LBY.FishPond` | `3769179960` | 1.7 原生 | 基座405 | [HLS] 鱼塘：可人工建造池塘供殖民者稳定垂钓，产出按群系调用 Odyssey 官方鱼类且受驯兽技能加成。 |
| `[238]` | Vanilla Food Variety Expanded | `VanillaExpanded.VanillaFoodVarietyExpanded` | `3334272487` | 1.7 原生 | 基座405 | 原版饮食多样性扩展：引入「饮食多样性」需求，鼓励轮换多样食材与菜谱以换取心情加成。 |
| `[285]` | Famine Food | `van.foodfamine` | `3574094064` | 1.6 验通 | 第四批(1.6) | 灾荒应急食物包：为极限生存或饥荒时期新增木屑糊等低端充饥食谱，提升硬核生存代入感。 |
| `[312]` | Harvest When Butchering | `Mlie.HarvestWhenButchering` | `2898826891` | 1.7 原生 | 基座405 | 屠宰动物尸体时自动一并收获其可产出的羊毛、牛奶等可采集副产物。 |
| `[353]` | Fish Traps | `warlocksforge.fishtraps` | `2594468074` | 1.7 原生 | 第三批(1.7) | VCEF 捕鱼拓展：新增可放置在浅水区随时间被动捕获鱼类的渔网与渔笼建筑。 |
| `[371]` | [1.7]边缘仙路-炊耕百味 RimImmortal-Farmcraft | `RI.RimImmortal.Farmcraft` | `3655458570` | 1.7 原生 | 第三批(1.7) | 边缘仙路-炊耕百味（独立模组）：新增中式古风烹饪工作台、丰富菜谱、奶制品产业链以及火腿、腊肠等腌渍食品。 |
| `[380]` | [FSF] Filth Vanishes With Rain And Time | `FrozenSnowFox.FilthVanishesWithRainAndTime` | `1508341791` | 1.7 原生 | 基座405 | [FSF] 污渍随雨雪与时间自然消散：使各类血迹与地面脏污在雨雪冲刷或 14–15 天后自动清除，减轻清洁负担。 |
| `[423]` | Hunting Traps | `hazN.huntingtraps` | `3219487356` | 1.6 验通 | 第四批(1.6) | 小型捕猎陷阱：消耗饲料或生植物作诱饵，可随时间在野外被动诱捕小型野生动物。 |
| `[424]` | Fishing Spots and Angler Kits | `kearril.FishingSpotsandAnglerKits` | `3526361152` | 1.6 验通 | 第四批(1.6) | 钓鱼点与钓鱼佬套件（原生中文）：新增优先垂钓点、防崩溃折叠椅、提速 50% 饵料盒与提高稀有出货率的金钓竿。 |
| `[425]` | Campfire Stews | `badoaks.CampfireStews` | `3467551920` | 1.6 验通 | 第四批(1.6) | 营火慢炖锅（Campfire Stews）：引入简易制陶制作瓦锅机制，在营火上搭配蔬菜与香料慢炖丰盛炖菜。 |

### 7. 建家、家具、建筑结构、装饰与存储（共 67 项）

> Gloomy、Outland、BamStructure、边缘仙路-雕梁画栋、哥特吸血鬼家具、斜角墙/门/地板、楼梯、Epochs 四件套、温泉系列、海量室内外装饰及 ASF 全系存储建筑。

| 序号 | 模组名称 | packageId | 工坊ID/来源 | 版本 | 批次 | 中文简介 |
| :---: | :--- | :--- | :---: | :---: | :---: | :--- |
| `[035]` | BamStructure | `Bammalting.bamstructure` | `3584936871` | 1.6 验通 | 第四批(1.6) | 原版画风建筑结构与家具包，新增可定制床铺、连体花盆、半高墙、带顶桥梁、葬礼石棺与装饰小品。 |
| `[053]` | NANAME Doors | `oels.nanamedoors` | `3293767424` | 1.7 原生 | 基座405 | 新增斜向 45 度门与斜向围栏门，配合斜角墙与斜角地板打造更丰富的建筑平面。 |
| `[063]` | NANAME Floors | `oels.nanamefloors` | `3293767181` | 1.7 原生 | 基座405 | 斜向地板模组：支持按遮罩混合两种地形贴图，实现自然斜角地板拼接。 |
| `[064]` | Neat Edges | `MrBeverage.NeatEdges` | `3815430443` | 1.7 原生 | 基座405 | 消除原版地块边缘模糊羽化，提供硬边界地板分隔与修边条（Perspective: Paths 替代品）。 |
| `[065]` | [sbz] Neat Storage | `sbz.NeatStorage` | `3416243474` | 1.7 原生 | 基座405 | 基于 ASF 的整洁存储建筑包，新增 27 种能够直观整齐展示内部存放物品的储物家具。 |
| `[066]` | [sbz] Bookcase | `sbz.Bookcase` | `3789304104` | 1.7 原生 | 基座405 | 新增 4 款整洁美观的书架与双层书柜建筑，用于收纳书籍与卷轴。 |
| `[075]` | Vanilla Furniture Expanded - Architect | `VanillaExpanded.VFEArchitect` | `2608762624` | 1.7 原生 | 基座405 | VFE 建筑师扩展：新增大量符合原版审美的墙体、地毯、栅栏、桥梁与基础建筑结构。 |
| `[080]` | Adaptive Primitive Storage | `Adaptive.PrimitiveStorage` | `3400037215` | 1.6 验通 | 基座405 | 将原始存储（Primitive Storage）移植至 ASF 框架并采用 Phaneron 重绘风格的低科技储物容器。 |
| `[085]` | Fortifications - Neolithic | `Aoba.Fortress.Neolithic` | `2385960678` | 1.7 原生 | 基座405 | 新石器时代防御工事：新增木栅栏、拒马与简易防御壁垒等早期驻地防卫建筑。 |
| `[087]` | Gloomy Furniture 1.7 | `gloomy.furniture.unified17` | `3853785542` | 1.7 原生 | 基座405 | 复古家具 1.7 整合维护版：提供全套温馨典雅的古典欧风木质家具、灯具与内饰建筑。 |
| `[088]` | Vanilla Furniture Expanded - Art | `VanillaExpanded.VFEArt` | `1968134023` | 1.7 原生 | 基座405 | VFE 艺术扩展：新增纪念碑、挂毯、石柱、壁画等多样化艺术品，大幅提升艺术技能实用性。 |
| `[093]` | ReBuild: Doors and Corners | `ReBuild.COTR.DoorsAndCorners` | `3262718980` | 1.7 原生 | 基座405 | 原版风格门窗与转角结构扩展：新增斜角墙块、玻璃墙窗、特色门扇与屋檐细节。 |
| `[132]` | Medieval Overhaul: Adaptive Storage | `EEG.MOxASF` | `3425601715` | 1.7 原生 | 基座405 | 将 Medieval Overhaul 储物建筑接入 ASF 框架，支持动态堆叠显示并可隐藏被替代的旧版菜单项。 |
| `[153]` | Hull Style: NANAME Walls | `OELS.NanameWalls` | `3543791340` | 1.7 原生 | 基座405 | 斜角墙模组：生成可像船体一样 45 度斜向拼接的墙体建筑。 |
| `[172]` | [MUS]哥特式吸血鬼家具 Gothicstyle Vampire Furniture | `mingtuwuxiang.GothicDecorative` | `3102678787` | 1.6 验通 | 基座405 | [MUS] 哥特式吸血鬼家具：新增 50+ 件奢华颓废哥特风格的吸血鬼城堡结构与华丽家具。 |
| `[173]` | Royalty Patch for [MUS]Gothicstyle Vampire Furniture | `nm93.P.MUSGVF` | `3135383068` | 1.6 验通 | 第四批(1.6) | [MUS] 哥特式吸血鬼家具的皇权兼容补丁，使哥特家具满足贵族卧室与谒见厅头衔需求（已排序至帝国大修前）。 |
| `[182]` | Medieval Signs | `Mewn.MedievalSigns` | `3488857567` | 1.7 原生 | 基座405 | 中世纪装饰招牌（新版重制）：新增旅馆、酒馆、马厩、铁匠铺、魔法店等 14 款中世纪店铺挂牌。 |
| `[187]` | Dark Ages : Crypts and Tombs | `Van.DACrypts` | `2963826335` | 1.7 原生 | 基座405 | 黑暗时代墓穴与陵墓扩展：新增骨灰瓮、石棺、祭坛与宏伟纪念碑等墓室建家建筑与装饰。 |
| `[188]` | Fortifications - Medieval | `Aoba.Fortress.Medieval` | `2501486827` | 1.6 验通 | 基座405 | 中世纪防御工事：新增城垛、射击孔、中世纪堡垒掩体与守城防御设施。 |
| `[213]` | [MUS]捕鱼装饰 FishingDecorative | `mingtuwuxiang.FishingDecorative` | `2981211719` | 1.7 原生 | 基座405 | [MUS] 捕鱼装饰包：新增 30 件渔业文化展品、特色家具、承重柱与发光景观水箱。 |
| `[214]` | 雅居 · Elegant Interiors | `baolei.elegantinteriors` | `3802178852` | 1.7 原生 | 基座405 | 雅居（Elegant Interiors）：精致室内装潢包，新增六角砖地板、柔和灯光、多款双人/皇家床铺与高颜值家居。 |
| `[215]` | Vanilla Furniture Expanded | `VanillaExpanded.VFECore` | `1718190143` | 1.7 原生 | 基座405 | 原版家具扩展核心（VFE 2）：新增 30+ 件跨时代实用家具（工业电力项由 WTL 科技锁自动屏蔽，保留木石家具）。 |
| `[216]` | Vanilla Furniture Expanded - Farming | `VanillaExpanded.VFEFarming` | `1957158779` | 1.7 原生 | 基座405 | VFE 农耕扩展：新增木质种植箱、稻草人等农作辅助设施（电力水培盆由 WTL 科技锁自动屏蔽）。 |
| `[217]` | Vanilla Furniture Expanded - Props and Decor | `VanillaExpanded.VFEPropsandDecor` | `2102143149` | 1.7 原生 | 基座405 | VFE 道具与装饰：新增近 350 款原版手绘风格纯装饰摆件，大幅提升据点与庭院场景细节。 |
| `[218]` | Ponpeco Furnitures : Kids' Room | `ponpeco.PFKidsRoom` | `3367310887` | 1.6 验通 | 基座405 | Ponpeco 儿童房家具包：提供温馨可爱风格的儿童床、玩具柜与童趣卧室装饰家具。 |
| `[219]` | Wall Decorations | `ucp.WallDecorations` | `2546782400` | 1.7 原生 | 基座405 | 墙壁装饰包：新增多款挂画、壁饰与墙面小件，填补殖民地空旷墙面。 |
| `[220]` | Tabletop Decorations | `ucp.TabletopDecorations` | `2535771403` | 1.7 原生 | 基座405 | 桌面装饰包：新增餐具、花瓶、书本等桌面点缀摆件，让餐桌与书桌更具生活气息。 |
| `[221]` | [KCB] Plant Pot Deco | `kcb.pottingdeco` | `3575201181` | 1.7 原生 | 基座405 | [KCB] 盆栽装饰包：新增多种用于美化室内外空间的精致观赏花盆。 |
| `[222]` | Gerrymon's Misc Props: Fences | `GMMP.Fences` | `3797400517` | 1.7 原生 | 基座405 | Gerrymon 杂项装饰-栅栏包：新增多款装饰性围栏与矮墙，可自动归入 VFE 道具菜单。 |
| `[223]` | Miniature Props and Decor | `Leo.PropsDecor` | `3579351912` | 1.7 原生 | 基座405 | 微缩摆件与装饰：纯 XML 零代码新增 140+ 件手办、玩偶、纪念品与日常杂物摆件。 |
| `[224]` | Spidercamp's Decorative Plants (Continued) | `Mlie.SpidercampsDecorativePlants` | `2453107898` | 1.7 原生 | 基座405 | Spidercamp 观赏植物续作：新增多种纯美观园艺花卉与灌木，丰富庭院造景。 |
| `[226]` | Dub's Paint Shop | `Dubwise.DubsPaintShop` | `1579516669` | 1.7 原生 | 基座405 | 杜布斯油漆工坊：提供建筑、服饰与地板的自由染色、吸色与擦色工具，原生支持联机。 |
| `[227]` | Cobblestone Floors (Continued) | `Mlie.CobblestoneFloors` | `2071776075` | 1.7 原生 | 基座405 | 鹅卵石地板续作：新增古朴自然的中世纪风格鹅卵石铺装地面。 |
| `[228]` | Refined floors (Continued) | `Mlie.RefinedFloors` | `3820904193` | 1.7 原生 | 基座405 | 精致地板续作 1.7 版：新增多款典雅石材与木纹精修地板（采用 1.7 资产缓存优化）。 |
| `[229]` | [sd] Bridges (Continued) | `Mlie.SDBridges` | `2036488024` | 1.7 原生 | 基座405 | [sd] 桥梁扩展续作：新增石桥、重型桥梁与水域地形改造设施，更好利用河流与湖泊地形。 |
| `[230]` | SimpleStairs (Fork) | `rw.mod.simplestairs` | `3526906079` | 1.6 验通 | 基座405 | 简易楼梯分支版（SimpleStairs Fork）：新增视觉错层楼梯、扶手与墙板装饰结构，打造多层城堡观感。 |
| `[246]` | Outland - More Floors | `Neronix17.Outland.MoreFloors` | `2873199953` | 1.7 原生 | 第三批(1.7) | Outland 扩展地板包：新增多款契合中世纪奇幻城镇与城堡美学的石砖、木板与地面纹理。 |
| `[247]` | [T] MoreFloors | `Telkir.TMods.MoreFloors` | `2878200208` | 1.7 原生 | 第四批(1.6) | [T] 更多地板扩展：新增木地板、多种石砖拼花、地毯与可染色地板，并支持 Biotech 污染覆盖层。 |
| `[273]` | Adaptive Simple Storage | `Adaptive.SimpleStorage` | `3297307747` | 1.6 验通 | 基座405 | 将 [JDS] Simple Storage 移植至 ASF 并采用 Phaneron 重绘的通用存储包（现代油桶/枪架已被 WTL 锁死，留木箱/木桶/布袋）。 |
| `[274]` | Adaptive Ideology Storage | `Adaptive.Ideology.Storage` | `3301337278` | 1.6 验通 | 基座405 | 将文化 DLC 中的部分储物装饰转化为可用 ASF 存储容器。 |
| `[336]` | Ponpeco Furnitures : School Desk | `ponpeco.PFKSchoolDesk` | `3367534692` | 1.6 验通 | 基座405 | 将原版课桌贴图重绘为与 `Ponpeco Furnitures: Kids' Room` 统一的温馨童趣风格。 |
| `[337]` | Floors Are (Absolutely) Worthless | `Hawkwood.FloorsAreAlmostWorthless` | `2960126462` | 1.7 原生 | 基座405 | 将所有人工铺设地板的殖民地财富价值归零，让玩家可放心美化基地地板而不被异常拉高袭击点数。 |
| `[344]` | [FSF] No Default Shelf Storage | `FrozenSnowFox.NoDefaultShelfStorage` | `945085502` | 1.7 原生 | 基座405 | 取消新建货架默认勾选「允许存放所有物品」的设定，并将默认存储优先级设为普通。 |
| `[361]` | Outland - Furniture & Decor | `Neronix17.Outland.FurnitureAndDecor` | `2897435739` | 1.7 原生 | 第三批(1.7) | Outland 家具与装饰独立模块：新增整套中世纪奇幻风格室内外家具、挂饰与领主厅堂摆件。 |
| `[362]` | Alpha Props - Parks and Gardens | `sarg.alphapropsparks` | `3146268928` | 1.7 原生 | 第三批(1.7) | Alpha 公园与花园装饰扩展（基于 VFE Props）：新增 150+ 款户外庭院、喷泉、花坛、长椅与步道景观道具。 |
| `[363]` | Architecture of the Rim (incl. corners) | `EEG.Architecture` | `3330807313` | 1.7 原生 | 第三批(1.7) | 环世界建筑细节扩展（含转角与屋檐）：新增古建屋檐、墙角线脚与多种立面装饰建筑构件。 |
| `[364]` | Epochs - Pottery | `det.epochspottery` | `3092351095` | 1.7 原生 | 第三批(1.7) | Epochs 陶艺扩展：可将石块加工为粘土，烧制高贸易价值的精美装饰陶器并修筑粘土砖墙。 |
| `[365]` | Epochs - Incense | `det.epochsincense` | `3072579620` | 1.7 原生 | 第三批(1.7) | Epochs 焚香扩展：新增中世纪香炉与熏香道具，装点教堂、神殿与仪式大厅并提供周边心情加成。 |
| `[366]` | Epochs - Pyrinth | `det.epochspyrinth` | `3336544632` | 1.7 原生 | 第三批(1.7) | Epochs 焰晶扩展：利用特色矿物「焰晶」打造无需反复添柴的永久照明火把、火盆与供暖设备。 |
| `[367]` | Epochs - Tallow | `det.epochstallow` | `3502180016` | 1.7 原生 | 第三批(1.7) | Epochs 脂油扩展：从生肉提炼兽脂，制作持久照明的免加油脂油火把与温暖的脂油壁炉。 |
| `[368]` | Glowbug Jars | `Pineapple.GlowbugJars` | `3556290113` | 1.7 原生 | 第三批(1.7) | 萤火虫灯罐：新增 9 种柔和呼吸光效的生物发光萤火瓶与殖民者可佩戴萤火提灯（可用虫胶供能）。 |
| `[392]` | [HRK] Medieval deathrest coffin | `Harkon.BiotechAddOn.MedievalDeathrestCoffin` | `2881104575` | 1.6 验通 | 第四批(1.6) | [HRK] 中世纪死眠古柩：新增两款无需电力、契合中世纪吸血鬼贵族美学的死眠棺材建筑。 |
| `[393]` | 哥特式吸血鬼家具--死眠棺材床 Gothicstyle Vampire Furniture--CoffinBedCanBeDeathRest | `XXK.CoffinBedCanBeDeathRest` | `3261636943` | 1.6 验通 | 第四批(1.6) | 为 `[170]` `[MUS]哥特式吸血鬼家具` 中的哥特棺材床赋予高效血族死眠功能。 |
| `[394]` | Gloomy Extra - Kitchen (Continued) | `zal.gloomyextrakitchen` | `3147698168` | 1.6 验通 | 第四批(1.6) | 复古厨房续作（Gloomy Furniture 附属）：新增 22 款古典欧风厨房灶台、橱柜、餐具与烘焙装饰。 |
| `[395]` | Bunk Beds | `Darknote.BunkBeds` | `2961752749` | 1.6 验通 | 第四批(1.6) | 双层床与三层床模组：在 2 格占地内最多容纳 3 名殖民者睡眠，大幅节省营房与旅馆空间。 |
| `[396]` | [1.7]边缘仙路-雕梁画栋 RimImmortal-Furniture | `RI.RimImmortal.Furniture` | `3478098371` | 1.7 原生 | 第四批(1.6) | 边缘仙路-雕梁画栋（原生中文）：独立古风家具结构大包，提供 52 项中式家具、25 项古风生产建筑及地板装饰。 |
| `[404]` | Medieval Walls | `kongkim.MedievalWalls` | `2883913520` | 1.7 原生 | 第四批(1.6) | 中世纪城墙防御包：新增厚重石质城墙、射击垛墙与可减速敌军进攻步伐的护城沟渠。 |
| `[405]` | Decorative Cliffs (Continued) | `Mlie.DecorativeCliffs` | `2453099145` | 1.7 原生 | 第四批(1.6) | 可建造装饰性峭壁续作：新增 23 款兼具造景美观、掩体与减速效果的人造岩壁与崖石建筑。 |
| `[406]` | More animal beds | `Animal.BedsNew` | `3107972819` | 1.7 原生 | 第四批(1.6) | 更多动物床铺：新增 2×2 宽大动物床与豪华动物床，为宠兽提供更高休息舒适度与属性增益。 |
| `[407]` | Graphic Chair Overhaul 2 | `sicafe.chair.overhaul` | `2982680251` | 1.7 原生 | 第四批(1.6) | 座椅双图层立体坐姿大修 2：在角色坐上朝北座椅时将椅背渲染至人物前方，营造真实就坐层次感（兼容原版、Gloomy、VFE 等）。 |
| `[408]` | UNAGI Decorative Furniture | `UNAGI.Funiture.Build.window` | `3379047800` | 1.7 原生 | 第四批(1.6) | UNAGI 装饰家居包（UNA 家居）：新增 33 款精致圆桌、蕾丝椅、沙发、彩绘玫瑰花窗与水晶吊灯等欧式装潢。 |
| `[410]` | Standalone Hot Spring | `balistafreak.StandaloneHotSpring` | `2205980094` | 1.6 验通 | 第四批(1.6) | 经典独立治疗温泉（Standalone Hot Spring）：可在蒸汽间歇泉上修建 4×8 地热温泉，泡汤可加速伤病康复并缓解压力。 |
| `[411]` | Standalone Hot Spring Retexture | `Xeva.HSRetexture.11` | `2759464668` | 1.7 原生 | 第四批(1.6) | 为 `[408]` `Standalone Hot Spring` 提供的高清温泉外观重绘包（Xeva 版，Item 3 精简后作为统一温泉体系唯一生效重绘）。 |
| `[417]` | Thrumbo Plushie | `Arquebus.ThrumboPlushie` | `2972704114` | 1.6 验通 | 第四批(1.6) | 敲击兽毛绒玩偶：新增可爱的敲击兽毛绒公仔，供儿童玩耍提升学习速度或作为居家摆件。 |
| `[418]` | Beautiful Outdoors | `Meltup.BeautifulOutdoors` | `2011794898` | 1.6 验通 | 第四批(1.6) | 优化自然环境美观度数值：大幅提升花朵、橡树/柚木、草丛、浆果丛与水域的户外美观度，鼓励户外庭院造景。 |
| `[419]` | Door Mat | `dracoix.doormat.r12a` | `1505423207` | 1.6 验通 | 第四批(1.6) | 经典门垫模组（Door Mat）：铺设在房间出入口自动截留鞋底泥垢与脏污，显著保持室内洁净。 |
| `[421]` | Camping Tent | `Aoba.Tent` | `2407128339` | 1.7 原生 | 第四批(1.6) | 露营帐篷模组（Camping Tent）：新增可打包随身携带的野营行李与多规格户外帐篷，方便远行扎营。 |

### 8. 基因、特质、抽奖博弈与文化/遗物（共 17 项）

> 中世纪基因组装与 `Alpha Genes` / `Outland Genetics` / `AFU` 基因体系、特质稀有度染色与大特质池、`Loot Boxes` + `Alpha Random` 开箱抽奖、`Tabletop Trove` 桌游博弈与文化模因/圣物扩展。

| 序号 | 模组名称 | packageId | 工坊ID/来源 | 版本 | 批次 | 中文简介 |
| :---: | :--- | :--- | :---: | :---: | :---: | :--- |
| `[072]` | Vanilla Traits Expanded | `VanillaExpanded.VanillaTraitsExpanded` | `2296404655` | 1.7 原生 | 基座405 | 原版特质扩展（VTE）：新增 55 个原版画风与平衡度的角色特质，极大丰富人物性格维度。 |
| `[092]` | Alpha Memes | `Sarg.AlphaMemes` | `2661356814` | 1.7 原生 | 第三批(1.7) | Alpha 模因扩展：新增 14 种文化结构、23 个模因、4 个极端影响模因及 500+ 风格化建筑武器外观。 |
| `[127]` | Alpha Genes | `sarg.alphagenes` | `2891845502` | 1.7 原生 | 基座405 | Alpha 基因扩展：新增 250+ 种基因、16 个特色异种、随机自定义异种阵营与废弃生科实验室任务（高科由 WTL 锁死）。 |
| `[241]` | Alpha Random | `sarg.alpharandom` | `3642631969` | 1.7 原生 | 基座405 | Alpha 随机战利品扩展：新增袭击者掉落/商队可购的主题战利品盲盒与可触发事件的超凡命运干预器。 |
| `[242]` | Trait Rarity Colors | `CarnySenpai.TraitRarityColors` | `1751884355` | 1.7 原生 | 基座405 | 特质稀有度染色：按稀有度为原版及模组特质自动着色，并支持一键浮动展示全图角色特质方便筛选人才。 |
| `[243]` | Trait and Backstory Icons | `Superniquito.TraitIcons` | `2873494547` | 1.7 原生 | 基座405 | 在角色履历栏为特质与背景故事补充直观分类图标，并可显示所属模组/DLC 标识。 |
| `[244]` | Xenotype Summary | `Zhuma.XenotypeSummary` | `3710012135` | 1.7 原生 | 基座405 | 异种基因总览面板：在一页可滚动窗口中汇总复杂异种的所有基因说明与聚合属性修正。 |
| `[245]` | Hide Gene Label | `Arkymn.HideGeneLabel` | `3302273885` | 1.7 原生 | 基座405 | 隐藏角色基因条中的冗长文字标签，使复杂基因面板更简洁清爽。 |
| `[354]` | Medieval Gene Assembler | `DDJY.MedievalGeneAssembler` | `3171518917` | 1.7 原生 | 第三批(1.7) | 中世纪基因组装器：将 Biotech 基因组装与提取体系转化为符合中世纪奇幻氛围的灵魂融合/炼金基因工坊。 |
| `[355]` | Outland - Genetics | `Neronix17.Outland.Genetics` | `2910172297` | 1.7 原生 | 第三批(1.7) | Outland 基因扩展：新增海量外观与功能性奇幻基因，并自带精细的基因包生成白名单设置开关。 |
| `[357]` | Loot Boxes (Continued) | `Mlie.LootBoxes` | `3258852853` | 1.7 原生 | 第三批(1.7) | 战利品盲盒续作（Loot Boxes）：新增任务、商队及神秘红箱以金银兑换开启的各类随机战利品宝箱，提供爽快开箱博弈。 |
| `[358]` | Misc Traits | `duz.misctraits` | `3504061921` | 1.7 原生 | 第三批(1.7) | 杂项特质扩充（Misc Traits）：新增 48 个原版画风平衡特性（内置中文），不带超模职业数值加成。 |
| `[359]` | Tabletop Trove - Additional Joy Objects and Decor (Unofficial 1.7) | `SoulfulPumpkin.TabletopTroveUnofficial` | `3262297105` | 1.7 原生 | 第三批(1.7) | 桌游典藏 1.7 非官方适配版：新增中世纪奇幻地下城跑团（DM 屏风与角色卡）、卡牌等酒馆桌面博弈娱乐家具与装饰。 |
| `[379]` | Vanilla Ideology Expanded - Relics and Artifacts | `VanillaExpanded.Ideo.RelicsAndArtifacts` | `2564895018` | 1.7 原生 | 第三批(1.7) | VIE 圣物与神器扩展：为文化 DLC 新增 40 款圣杯、法柜、断剑等特色圣物，并允许各类装备成为可搜寻圣物。 |
| `[383]` | AFU Cosmetic Gene Expanded | `JintuziLamian.Gene.XenoCosmetic` | `2880942803` | 1.6 验通 | 第四批(1.6) | AFU 外观基因扩展：基于 BGFF 新增 30 种精致异种外观基因并替换部分原版基因贴图（内置中文）。 |
| `[385]` | 耀星的特性拓展【ShiningStars Trait Expanded】 | `RimWorld.Trait.Expanded` | `3335717889` | 1.6 验通 | 第四批(1.6) | 耀星的特性拓展（原生中文）：新增数十个偏向原版平衡度的正负面生活/战斗/灵能特质，大幅拓宽随机特质池。 |
| `[426]` | Vanilla Ideology Expanded - Icons and Symbols | `VanillaExpanded.Ideo.IconsandSymbols` | `2552609458` | 1.7 原生 | 第四批(1.6) | VIE 文化图标与徽记扩展：为文化 DLC 新增 200+ 款按流派分类的精美信仰图标与宗教纹章。 |

### 9. 灵能、魔法与异世界 RPG 成长体系（共 13 项）

> `Vanilla Psycasts Expanded`、`MANA ODYSSEY`、`RimFantasy - MO Edition`、`ISEKAI RPG LEVELING`（含公会/怪物/地牢/军械库）及角色编辑器联动补丁。

| 序号 | 模组名称 | packageId | 工坊ID/来源 | 版本 | 批次 | 中文简介 |
| :---: | :--- | :--- | :---: | :---: | :---: | :--- |
| `[062]` | MANA ODYSSEY | `JellyCreative.AManaOdyssey` | `3846855664` | 1.7 原生 | 基座405 | 魔力奥德赛魔法大修（需皇权 DLC）：引入魔力核心、十六系元素亲和技能树、法术锻造、魔导书与魔法议会。 |
| `[081]` | Vanilla Psycasts Expanded | `VanillaExpanded.VPsycastsE` | `2842502659` | 1.7 原生 | 基座405 | 原版灵能扩展（VPE）：彻底重做皇权灵能体系，引入多流派灵能技能树、灵质装备与冥想升级机制。 |
| `[099]` | RimFantasy - Medieval Overhaul Edition | `Sierra.RF.MedievalOverhaul` | `2836791007` | 1.7 原生 | 基座405 | 基于中世纪大修重做平衡的魔法宝石与奥术制造扩展（RimFantasy MO 版）。 |
| `[109]` | ISEKAI Armory | `hito.isekaiarmory` | `3847019756` | 1.7 原生 | 基座405 | 异世界军械库：程序化拼装武器、衣物与护甲系统，可由独立部件自由定制躯干与头部装备。 |
| `[129]` | ISEKAI RPG LEVELING | `JellyCreative.IsekaiLeveling` | `3657580708` | 1.7 原生 | 基座405 | 异世界 RPG 等级系统：引入 STR/DEX/VIT/INT/WIS/CHA 六维加点、战斗/生活经验、F–SSS 冒险者位阶与星座树。 |
| `[130]` | GUILD FACTION ADD-ON - Isekai RPG Leveling | `Poupun.GuildFactionAddon` | `3718568958` | 1.7 原生 | 基座405 | 异世界 RPG 公会派系扩展：在大地图具象化冒险者公会据点、悬赏任务板、决斗招募与英雄访客事件。 |
| `[135]` | Medieval Overhaul: Arcane Archaeologists (Continued) | `JoeOwnage.MedievalOverhaul.ArcaneArchaeologists` | `3573374885` | 1.7 原生 | 基座405 | 中世纪大修附属「奥术考古学家」家族：依托 RimFantasy 新增法杖/魔导武器、可染色护甲与法师派系。 |
| `[138]` | ISEKAI CREATURES ADD-ON - Isekai RPG Leveling | `Poupun.IsekaiCreaturesAddon` | `3757560461` | 1.7 原生 | 基座405 | 异世界 RPG 怪物扩展：按 F 至国家位阶引入史莱姆到巨兽的 JRPG 怪物图鉴及配套公会讨伐委托。 |
| `[140]` | ISEKAI DUNGEONS ADD-ON - Isekai RPG Leveling | `Poupun.IsekaiDungeonsAddon` | `3813394602` | 1.7 原生 | 基座405 | 异世界 RPG 地下城扩展：在地图开启分级平行传送门地牢与众神之塔，挑战逐层怪物与首领赢取宝藏。 |
| `[176]` | RimFantasy - House Doyle | `Sierra.RF.HouseDoyle` | `2903293603` | 1.7 原生 | 基座405 | RimFantasy 中世纪大修版附属贵族势力「多伊尔家族」，补充魔导主题家族阵营与装备。 |
| `[254]` | AutoBlink | `rabiosus.autoblink` | `3493889625` | 1.7 原生 | 基座405 | 自动闪现控制工具：为瞬移/折跃技能添加右键自动施法切换、距离阈值与精细触发配置。 |
| `[277]` | Isekai RPG Leveling - Character Editor Support | `Birby.IsekaiCEPatch` | `3712581712` | 1.7 原生 | 基座405 | 为角色编辑器新增「Status」状态面板，支持直接编辑殖民者及生物的异世界 RPG 等级、经验与位阶。 |
| `[279]` | MANA ODYSSEY - Character Editor Support | `local.manaodyssey.ce` | `3850926562` | 1.7 原生 | 基座405 | 为角色编辑器新增「Magic」魔法面板，支持直接编辑 MANA ODYSSEY 的魔核阶段、魔力池与已学法术。 |

### 10. 战斗机制、动画、武器护甲与高难威胁（共 21 项）

> `Yayo's Combat 3`、近战/血液/断肢/动作/持手动画、骑乘作战、副手武器与走射，以及无上限袭击点数、`Elite Raid Plus`、虫族 2 代与古代首领威胁。

| 序号 | 模组名称 | packageId | 工坊ID/来源 | 版本 | 批次 | 中文简介 |
| :---: | :--- | :--- | :---: | :---: | :---: | :--- |
| `[028]` | Unlimited Threat Scale | `unlimitedthreatscale.1trickPwnyta` | `2562732435` | 1.6 验通 | 基座405 | 解除原版袭击点数 10,000 点上限与威胁倍率上限，并可放开财富曲线封顶，适配高难不压财富玩法。 |
| `[029]` | Elite Raid Plus | `trigger.eliteraidplus` | `3598139446` | 1.7 原生 | 第三批(1.7) | 精英袭击增强版：压缩后期海量袭击人数以保护 TPS，同时赋予敌人肉鸽式随机强化与更高俘虏品质。 |
| `[030]` | Visible Raid Points | `visibleraidpoints.1trickPwnyta` | `2562730174` | 1.6 验通 | 基座405 | 显示每次袭击与事件实际消耗的威胁点数，并支持查看逐项威胁点数计算明细。 |
| `[046]` | RunAndGun - Continued | `MemeGoddess.RunAndGun` | `3562365100` | 1.7 原生 | 基座405 | 允许征召中的殖民者在移动同时开火射击，并附带可调的命中率与移速惩罚。 |
| `[049]` | Range Finder | `brrainz.rangefinder` | `1332119637` | 1.7 原生 | 基座405 | 选中殖民者或炮塔后按快捷键（默认 Ctrl）即可随时显示或锁定武器射程圈。 |
| `[055]` | Yayo's Combat 3 (Continued) | `Mlie.YayosCombat3` | `2854006492` | 1.7 原生 | 第三批(1.7) | 重做原版战斗算法与护甲穿透/命中逻辑的轻量级战斗大修（1.6/1.7 已移除内置动画与 HugsLib 依赖）。 |
| `[077]` | Blood Animations | `Fuu.BloodAnimations` | `3228047321` | 1.7 原生 | 基座405 | 战斗飙血与受击特效动画：引入方向性血浆喷溅、持续流血动画、跳弹火花与建筑破片效果。 |
| `[082]` | Vanilla Factions Expanded - Insectoids 2 | `OskarPotocki.VFE.Insectoid2` | `3309003431` | 1.7 原生 | 基座405 | VFE 虫族扩展 2：新增多支特色虫族种系、大地图虫巢生态、震地器召唤虫族首领与信息核玩法（高科装备由 WTL 锁死）。 |
| `[115]` | Search and Destroy (Continued) | `MemeGoddess.SearchAndDestroy` | `3232242247` | 1.7 原生 | 基座405 | 搜寻与歼灭：征召状态下可一键切换 AI 自动接管战斗寻敌，大幅减轻多线交火微操负担。 |
| `[116]` | Giddy-Up 2 - Continued | `MemeGoddess.GiddyUp` | `3674332861` | 1.7 原生 | 第三批(1.7) | 动物骑乘整合版（Giddy-Up 2）：允许殖民者骑乘驯服动物赶路、远行或编组骑兵投入战斗。 |
| `[117]` | Yayo Animation 1.7 + Tick Fix | `com.yayo.yayoAni.continued.briana17` | `3821140192` | 1.7 原生 | 基座405 | Yayo 人物动作动画 1.7 适配版（含长存档 Tick 溢出修复），为行走、作业与战斗赋予灵动动画。 |
| `[118]` | Show Me Your Hands | `Mlie.ShowMeYourHands` | `2475965842` | 1.7 原生 | 基座405 | 征召持械时在武器握持位置动态渲染殖民者双手，兼容原版及绝大多数模组武器。 |
| `[119]` | baolei的动画增强 | `local.labormotion` | `3833680066` | 1.7 原生 | 基座405 | baolei 动画增强补丁：修复 HAR 种族角/耳/鳍动画错位，优化中世纪大修长柄武器与战矛持姿。 |
| `[147]` | Melee Animation | `co.uk.epicguru.meleeanimation` | `2944488802` | 1.7 原生 | 第三批(1.7) | 近战格斗动画大修：为近战武器赋予挥砍、处决、套索拉人与决斗点对决动作表现。 |
| `[148]` | Ancient amorphous threat | `XMB.AncientThreat.MO` | `3313313985` | 1.7 原生 | 基座405 | 古代无形威胁：新增一位高难古代首领实体、配套事件链、专属装备与两首原创配乐，击败后可招募。 |
| `[161]` | Better Infestations (Continued) | `zal.betterinfestations` | `3285516766` | 1.7 原生 | 基座405 | 虫害机制增强续作：强化虫巢生态、大地图虫害与虫族行为逻辑，提升洞穴防守挑战性。 |
| `[252]` | Vanilla Weapons Expanded | `VanillaExpanded.VWE` | `1814383360` | 1.7 原生 | 基座405 | 原版武器扩展（VWE）：新增 30+ 种冷热兵器（28 件工业/太空枪械已被 WTL 科技锁屏蔽，保留 8 件中世纪冷兵器）。 |
| `[317]` | Medieval Melee Sounds | `Bonible.MedievalMeleeSounds` | `2962064646` | 1.6 验通 | 基座405 | 纯 XML 中世纪近战音效包：用更具金铁交鸣质感的冷兵器碰撞声替换原版单调近战音效。 |
| `[360]` | Simple sidearms（1.7 Continue） | `PeteTimesSix.SimpleSidearms` | `3852840657` | 1.7 原生 | 第三批(1.7) | 副手武器 1.7 续作（Simple Sidearms，内置简/繁中文）：允许殖民者随身携带副手武器并在近战/远程间自动或手动切换。 |
| `[378]` | No Center Drop Raids | `TheVillageGuy.NoDropCenterDropRaids.1` | `2600535803` | 1.7 原生 | 第三批(1.7) | 禁用中心空投袭击：将敌人直接空投砸脸殖民地核心区的权重降至 0，保障城防布局与中世纪沉浸感。 |
| `[428]` | Gore Upon Dismemberment | `Thumb.GoreMod` | `2957877186` | 1.6 验通 | 第四批(1.6) | 断肢血肉残骸特效（内置中文）：在战斗发生断肢或致命重创时于战场生成更直观的血肉残片细节。 |

### 11. 生态地貌、世界冒险、据点、事件与奇幻生物（共 21 项）

> 选图预览与地形定制、多生态群系与深海大修、巨龙/神话巨兽/黑暗时代怪物/血肉巢穴，以及悬赏令、VOE 据点、探索事件与自定义叙事者。

| 序号 | 模组名称 | packageId | 工坊ID/来源 | 版本 | 批次 | 中文简介 |
| :---: | :--- | :--- | :---: | :---: | :---: | :--- |
| `[019]` | Map Preview | `m00nl1ght.MapPreview` | `2800857642` | 1.7 原生 | 基座405 | 在世界大地图选址界面实时渲染地块缩略地形预览，方便挑选理想建家地形。 |
| `[068]` | Simple Warrants | `pb3n.SimpleWarrants` | `2676828755` | 1.7 原生 | 基座405 | 悬赏通缉令系统：接受他派系悬赏或发布赏金委托以狩猎、俘虏、讨伐目标并赚取报酬。 |
| `[095]` | Vanilla Outposts Expanded | `vanillaexpanded.outposts` | `2688941031` | 1.7 原生 | 第三批(1.7) | 原版据点扩展（VOE）：派遣远行队在大地图建立各类驻外营地，定期自动向主基地输送资源。 |
| `[114]` | Dragons Descent | `onyxae.dragonsdescent` | `2026992161` | 1.6 验通 | 第四批(1.6) | 巨龙降临（Dragons Descent）：引入多种强大稀有的奇幻巨龙、龙巢建造、驯龙与龙系稀有产物。 |
| `[137]` | Dark Ages : Beasts and Monsters | `Van.Beasts` | `3472275628` | 1.7 原生 | 基座405 | 黑暗时代奇幻野兽与怪物图鉴，为各类生物群系注入多种中世纪奇幻生态巨兽与危险生物。 |
| `[139]` | Storyteller:Mia | `ialways1ose.Mia.Storyteller` | `3650384941` | 1.7 原生 | 基座405 | 新增自定义叙事者「Mia」，具备随游戏事件实时波动的六段兴趣状态系统，动态调节事件强度与频率。 |
| `[151]` | Flesh Hive | `HaiLuan.FleshHive` | `3800058953` | 1.7 原生 | 基座405 | 血肉巢穴（Flesh Hive）：基于 Hive 框架与 Anomaly 主题的活体血肉生物巢穴与生态扩展。 |
| `[152]` | Geological Landforms | `m00nl1ght.GeologicalLandforms` | `2773943594` | 1.7 原生 | 基座405 | 地质地貌扩展：新增 44 种跨群系独立生成的地貌形态（峡谷、火山口、峡湾、岛屿等），大幅丰富地图地形。 |
| `[154]` | Expanded Incidents (Continued) | `Mlie.ExpandedIncidents` | `2039064466` | 1.7 原生 | 基座405 | 事件扩展续作：新增多类富有创意的日常随机小事件，并支持在设置中微调各类事件触发概率。 |
| `[160]` | Map Designer | `zylle.MapDesigner` | `2111424996` | 1.7 原生 | 基座405 | 地图定制器：允许在建图前自由调节山脉形态、肥沃度、水域、岩种、动植物密度与遗迹数量。 |
| `[185]` | Medieval Adventures: Hunts | `Seti.Medieval.Hunts` | `3394688448` | 1.6 验通 | 基座405 | 中世纪冒险-狩猎远征：依托 Custom Quest Framework 主动出击探索并狩猎大地图上的稀有猎物。 |
| `[248]` | Gulden Biome (Continued) | `pphhyy.GuldenNew` | `3607066070` | 1.7 原生 | 基座405 | 黄金树林生物群系续作（Gulden Biome）：新增充满金色神圣植被与奇幻氛围的特色生态群系。 |
| `[249]` | [FSF] Better Exploration Loot | `FrozenSnowFox.BetterExplorationLoot` | `3526957922` | 1.7 原生 | 基座405 | [FSF] 探索战利品优化：重构遗迹与世界探索点战利品表（已官方合并 Better Ancient Complex Loot），提升探险回报。 |
| `[284]` | Mythic Ages: Megafauna Bestiary | `veterano.mythicages.megafaunabestiary` | `3537788184` | 1.7 原生 | 第三批(1.7) | 神话纪元巨兽图鉴：为寒带与温带生态引入堪比敲击兽的史前及近神话泰坦级巨兽与稀有副产物。 |
| `[345]` | Vanilla Events Expanded | `VanillaExpanded.VEE` | `1938420742` | 1.7 原生 | 第三批(1.7) | 原版事件扩展 2（VEE 2）：新增旱灾、陨石雨、作物萌芽等日常事件及漫漫长夜、炽灼天灾等大型星球紫色事件。 |
| `[347]` | Go Explore! | `Albion.GoExplore` | `1814100216` | 1.7 原生 | 第三批(1.7) | 去探索！（Go Explore!）：新增失落遗城、仙馐兽群、远古遗址等大地图主动探索事件与高回报战利品。 |
| `[369]` | More Vanilla Biomes | `zylle.MoreVanillaBiomes` | `1931453053` | 1.7 原生 | 第三批(1.7) | 更多原版风格生物群系：新增沼泽、风暴草原、海岸沙丘、沙洲等 8 种贴合原版氛围的生态群系。 |
| `[370]` | Biome Transitions | `m00nl1ght.GeologicalLandforms.BiomeTransitions` | `2814391846` | 1.7 原生 | 第三批(1.7) | 群系过渡扩展（Geological Landforms 附属）：在多群系交界地块建家时生成自然融合的复合生态地图。 |
| `[399]` | Dusk Wood Biome | `Okagrim.duskwood` | `3560499511` | 1.6 验通 | 第四批(1.6) | 黄昏森林生物群系（Dusk Wood，依赖 Crypts and Tombs）：新增充满亡灵诅咒、毒水与诡谲古木的暗黑中世纪生态群系。 |
| `[427]` | Vanilla Outposts Expanded Expanded: Ranch (Continued) | `Mlie.VanillaOutpostsExpandedExpandedRanch` | `2900645347` | 1.7 原生 | 第四批(1.6) | VOE 牧场据点扩展续作：为 Vanilla Outposts Expanded 新增可畜牧养殖牲畜并回传肉奶毛皮的牧场据点。 |
| `[444]` | Ocean Overhaul | `pigeaca.reefkin` | `3837470494` | 1.7 原生 | 基座405 | 深海大修（Ocean Overhaul）：允许在海底建造气闸泵干基地并引入水下呼吸种族礁民（高科潜水/电力线由 WTL 锁死，尾置 `[442]` 防 14767 短哈希碰撞）。 |

### 12. 视觉美化、贴图重置、光影、音效、服饰与发型（共 58 项）

> `RimIris` 光影大修、堂丸全套贴图重置、`Clean Textures`、SirVan 重绘、音乐包、珠宝与服饰配件、戴帽显发及海量二次元/古风/皇室发型合集。

| 序号 | 模组名称 | packageId | 工坊ID/来源 | 版本 | 批次 | 中文简介 |
| :---: | :--- | :--- | :---: | :---: | :---: | :--- |
| `[096]` | [TW1.7]堂丸贴图重置~建筑 TangW's~Retexture~Building | `TW.Tangs.Retexture.Structure` | `3168625192` | 1.7 原生 | 基座405 | 堂丸贴图重置系列（1.7 版）：重绘部分原版建筑、墙体、沙袋与掩体贴图。 |
| `[156]` | Rustic Meal Retexture | `Jelheb.RusticMealRetexture` | `3453364177` | 1.7 原生 | 基座405 | 质朴餐食贴图重绘：将原版及 VCE/Stews 等餐点外观替换为更契合前工业中世纪氛围的木盘陶碗风格。 |
| `[166]` | Music Manager (Continued) | `zal.musicmanager` | `3220120457` | 1.7 原生 | 基座405 | 音乐管理器续作：提供局内切歌、曲目列表控制与播放节奏管理。 |
| `[167]` | P-Music | `Peppsen.PMusic` | `725130005` | 1.7 原生 | 基座405 | 广受好评的 RimWorld 同人原声音乐合集，新增 56 首高质量背景音乐。 |
| `[177]` | Bionic icons | `automatic.bionicicons` | `1677616980` | 1.6 验通 | 基座405 | 为身体部位与义体箱子替换直观清晰的专属图形图标，告别千篇一律的白色盒子。 |
| `[195]` | Vanilla Hair Expanded | `VanillaExpanded.VHE` | `1888705256` | 1.7 原生 | 基座405 | 原版发型扩展（VHE）：新增上百款贴合原版美术风格的部落至帝国风发型与胡须。 |
| `[196]` | AB's Head Apparel Tweaker | `AB.HATweaker` | `2990606008` | 1.7 原生 | 基座405 | 头饰与头发显示微调器：可灵活控制帽子位于头发上方/下方及是否隐藏头发，并支持兼容 VEF 头饰绘制。 |
| `[232]` | Ponpeco Kids' Clothes | `ponpeco.KidsClothes` | `3237739433` | 1.6 验通 | 基座405 | Ponpeco 儿童服饰包：新增多套中世纪/贵族/日常儿童衣裙、动物头套、背包与毛绒玩偶。 |
| `[234]` | Jewelry | `kikohi.jewelry` | `3203280763` | 1.7 原生 | 基座405 | 珠宝首饰扩展：新增多种宝石与可由黄金镶嵌制作的项链、戒指、手镯和耳环装备，提升黄金用途。 |
| `[253]` | Vanilla Apparel Expanded | `VanillaExpanded.VAPPE` | `1814987817` | 1.7 原生 | 基座405 | 原版服饰扩展（VAppE）：新增多时代服装（30 件现代工业服饰已被 WTL 屏蔽，保留 7 件中世纪鞋靴与罩衫）。 |
| `[255]` | AFU女士发型_Women's hairstyles | `JintuziLamian.Hairstyle.AFUWomenshairstyles` | `2020779666` | 1.6 验通 | 基座405 | AFU 女士发型包：新增 80 款精致女性发型，玩家与 NPC 派系均可使用。 |
| `[256]` | AFU男士发型_Men's hairstyles | `JintuziLamian.Hairstyle.AFUMenshairstyles` | `2072106893` | 1.6 验通 | 基座405 | AFU 男士发型包：新增 35 款精致男性发型，玩家与 NPC 派系均可使用。 |
| `[257]` | Gloomy Hair | `Gloomylynx.Kotobike` | `2883462751` | 1.7 原生 | 基座405 | Gloomy 经典复古风格发型合集。 |
| `[258]` | Gloomy Hair mk2 FORKED | `KLR.GloomyHairMk2FORKED` | `2895002564` | 1.7 原生 | 基座405 | Gloomy Hair mk2 分支维护版，扩充多款经典长发与中分复古发型。 |
| `[259]` | Ponpeco Hair | `ponpeco.PPHair` | `3258157717` | 1.6 验通 | 基座405 | Ponpeco 风格精致日系发型合集。 |
| `[260]` | Reel's Galactic Hairs | `Reel.Hair` | `2278578765` | 1.7 原生 | 基座405 | Reel 银河英雄传说灵感发型合集，风格偏古典贵族与帝国礼仪。 |
| `[261]` | Reel's Frieren Hairs | `Reel.Hair2` | `3119772468` | 1.7 原生 | 基座405 | Reel《葬送的芙莉莲》灵感奇幻中世纪风格发型合集。 |
| `[262]` | Kira's Vanilla-friendly Limbus Hairstyles | `kirabadartist.LimbusHairstyles` | `3802607446` | 1.7 原生 | 基座405 | Kira 贴合原版风格的《边狱巴士》角色发型合集。 |
| `[265]` | Roo's HD Royalty Hairstyles | `Rooboid.RoyalhairHD` | `3535824054` | 1.7 原生 | 基座405 | Roo 高清皇室发型包：新增 60+ 款 512×512 高分辨率古典皇室贵族发型。 |
| `[266]` | Lux's Hairstyles | `luxsolace.hairs` | `3813656379` | 1.7 原生 | 基座405 | Lux 精致发型包：新增多款优雅欧风女性发型。 |
| `[267]` | Howl's Hairs | `howl.hairstyles` | `3801784284` | 1.7 原生 | 基座405 | Howl 奇幻女巫风个性化发型合集。 |
| `[268]` | House Phillorn Hairstyles | `sufferay.hair` | `3799152131` | 1.7 原生 | 基座405 | 卓尔精灵菲洛恩家族（House Phillorn）奇幻长发与编发合集。 |
| `[269]` | Prim's Hair | `Loopus.PrimHairs` | `3416781129` | 1.7 原生 | 基座405 | Prim 蓬松软萌系原创女性发型合集。 |
| `[270]` | Endfield Hairs and Apparel | `Loopus.EndfieldHairs` | `3655939102` | 1.7 原生 | 基座405 | 《明日方舟：终末地》灵感发型与配套角色服饰包。 |
| `[271]` | VA-11 Hall-A Hair Pack | `Fly.Vallhalla.Hairs` | `3534483447` | 1.7 原生 | 基座405 | 《VA-11 Hall-A》角色发型合集（含 Jill、Kira Miki、Dorothy、Dana 等）。 |
| `[272]` | Bocchi the Rock! Hairstyles | `AntFrank.Btr.Hairs` | `3509117326` | 1.7 原生 | 基座405 | 《孤独摇滚！》结束乐队全员及主要角色发型合集。 |
| `[315]` | Universal Apparel Tweaker | `ZuoYao.UniversalApparelTweaker` | `3643491142` | 1.7 原生 | 基座405 | 通用服饰可视化调整器：支持选中角色实时分正/侧/背面三向微调任意装备缩放与偏移，修复外星种族穿戴错位。 |
| `[318]` | [Odyssey] Gravship Aethric Retextured | `Okagrim.AetTextgrav` | `3548185907` | 1.6 验通 | 基座405 | 将奥德赛 DLC 的重力船贴图重绘为更具奇幻以太舟风格的外观。 |
| `[321]` | JustStoneTile | `tiagocc0.JustStoneTile` | `3189952629` | 1.7 原生 | 基座405 | 重绘原版石砖地板（及 VFE-Architect 石桥）贴图，使石材铺装更具细腻层次感。 |
| `[322]` | HD Storytellers | `jakie.hdstorytellers` | `3640615320` | 1.7 原生 | 基座405 | 高清重制原版叙事者立绘贴图。 |
| `[323]` | [TW1.7]堂丸贴图重置~原材料 TangW's~Retexture~Resource | `TW.Tangs.Retexture.Resource` | `3050448166` | 1.7 原生 | 基座405 | 堂丸贴图重置系列（1.7 版）：高清重绘钢铁、木料、啤酒花、逆重板、黑曜石等原版及 DLC 原材料贴图。 |
| `[324]` | [TW1.7]堂丸贴图重置~脸型 TangW's~Retexture~Face | `TW.Tangs.Retexture.Face.Scar` | `3051527562` | 1.7 原生 | 基座405 | 堂丸贴图重置系列（1.7 版）：重绘人类脸型、头骨、仿生眼、伤疤及异种面部基因贴图。 |
| `[325]` | [TW1.7]堂丸贴图重置~制成品 TangW's~Retexture~Manufactured | `TW.Tangs.Retexture.Manufactured` | `3058943402` | 1.7 原生 | 基座405 | 堂丸贴图重置系列（1.7 版）：重绘各类制成品与石块/块堆贴图。 |
| `[326]` | [TW1.7]堂丸贴图重置~体型 TangW's~Retexture~Body | `TW.Tangs.Retexture.Body` | `3186074453` | 1.7 原生 | 基座405 | 堂丸贴图重置系列（1.7 版）：重绘人类各体型与骨架贴图。 |
| `[327]` | [TW1.7]雪人贴图重置 Retexture~Snow man | `TW.Tangs.Retexture.Snowman` | `3482433222` | 1.7 原生 | 基座405 | 堂丸贴图重置系列（1.7 版）：轻量替换原版雪人外观贴图。 |
| `[340]` | [TW1.7]堂丸贴图重置~武器 TangW's~Retexture~Weapons | `TW.Tangs.Retexture.Weapons` | `3048306872` | 1.7 原生 | 基座405 | 堂丸贴图重置系列（1.7 版）：重绘几乎全部原版与异象 DLC 近战/远程武器及炮台贴图。 |
| `[341]` | [TW1.7]堂丸贴图重置~食物 TangW's~Retexture~Foods | `TW.Tangs.Retexture.Foods` | `3050762215` | 1.7 原生 | 基座405 | 堂丸贴图重置系列（1.7 版）：重绘原版食物、餐点、鱼类、毒薯、血包等食材与成品贴图。 |
| `[342]` | [TW1.7]堂丸贴图重置~植物 TangW's~Retexture~Plants | `TW.Tangs.Retexture.Plants` | `3053738633` | 1.7 原生 | 基座405 | 堂丸贴图重置系列（1.7 版）：重绘原版及部分 DLC 农作物与树木植物贴图。 |
| `[343]` | Vanilla Hairs and Beards Retextured | `hourai.vanillahairsretex.1.6` | `3626568836` | 1.7 原生 | 基座405 | 适配 [NL] Facial Animation 头型的原版发型与胡须高清重绘包。 |
| `[372]` | Clean Textures | `IH.Clean.Textures` | `2865361569` | 1.6 验通 | 第三批(1.7) | 清爽地形贴图包（Clean Textures）：替换 220+ 张原版与部分模组地表纹理，画面更干净明快且零性能开销。 |
| `[373]` | [VK]Star Rail Hair/F | `vk.starrail.f.hair` | `3473753709` | 1.7 原生 | 第三批(1.7) | [VK]《崩坏：星穹铁道》女性角色发型合集（由 Vi/Kirisaki 制作，专为 FA 脸型适配）。 |
| `[374]` | [VK]Star Rail Hair/M | `vk.starrail.m.hair` | `3473753871` | 1.7 原生 | 第三批(1.7) | [VK]《崩坏：星穹铁道》男性角色发型合集（由 Vi/Kirisaki 制作，专为 FA 脸型适配）。 |
| `[375]` | [VK]Twst Hair | `vk.twst.hair` | `2932972874` | 1.7 原生 | 第三批(1.7) | [VK]《迪士尼扭曲仙境》角色发型合集（由 Vi/Kirisaki 制作，共收录 66 款精致发型）。 |
| `[376]` | UNAGI Vanilla Hairs うなぎのバニラ髪 | `UNAGI.Hairs.B.Zibunyou` | `3386935298` | 1.7 原生 | 第三批(1.7) | UNAGI 原版发型贴图重绘：以更柔和精致的笔触重绘 237 张原版发型贴图。 |
| `[397]` | [1.7]边缘仙路-雾鬓风鬟 RimImmortal-Hairstyle | `RI.RimImmortals.Hairstyle` | `3265157569` | 1.7 原生 | 第四批(1.6) | 边缘仙路-雾鬓风鬟（原生中文）：新增多款古风男女发型、胡须与典雅面纹。 |
| `[400]` | [TW1.6]堂丸贴图重置~服饰 Tang's~Retexture~Apparel | `TW.Tangs.Retexture.Apparel` | `3255510656` | 1.6 验通 | 第四批(1.6) | 堂丸贴图重置系列（1.6 实机验通）：高清重绘原版全套常服与装备服饰贴图。 |
| `[401]` | Ponpeco Accessories | `ponpeco.PonpecoAccessories` | `3298397484` | 1.6 验通 | 第四批(1.6) | Ponpeco 装饰配件包：新增眼镜、发带、耳环、围巾与发夹等纯外观或原版平衡级面部与头部饰品。 |
| `[402]` | Variety Hair (Continued) | `zal.varietyhair` | `3044217526` | 1.6 验通 | 第四批(1.6) | Variety Hair 续作（原 1.0 Kirisaki/Variety Hair 传承版）：新增 11 款经典中性与二次元风格发型。 |
| `[403]` | Kiri Senko's Hairstyles | `KiriSenko.Textures.KiriHairstyles` | `3446262215` | 1.6 验通 | 第四批(1.6) | Kiri Senko 动漫风格发型小包，新增 8 款清爽精致的日系发型。 |
| `[409]` | UNAGI Vanilla Apparel うなぎのバニラ服 | `UNAGI.apparel.B.Zibunyou` | `3245977854` | 1.7 原生 | 第四批(1.6) | UNAGI 原版服饰贴图重绘：保留原版轮廓同时以简洁细腻画风重绘 233 张常用原版服装贴图。 |
| `[412]` | Simple Cape and Hood Retexture | `Stokes.simplehoodcape` | `3543386604` | 1.6 验通 | 第四批(1.6) | 重绘原版兜帽、斗篷以及 VPE 灵质斗篷的外观贴图，使其更具中世纪游侠与贵族质感。 |
| `[413]` | Van's Retexture : Hemogen Vials | `sirvan.hemogentexture` | `3453224032` | 1.7 原生 | 第四批(1.6) | SirVan 重绘系列：将原版塑料袋血包重绘为《血源》风格中世纪暗黑玻璃血瓶。 |
| `[414]` | Van's Retexture : Organ jars | `sirvan.organretexture` | `3541295970` | 1.7 原生 | 第四批(1.6) | SirVan 重绘系列：将原版冷冰冰的器官运输箱重绘为更具中世纪炼金实验室气息的玻璃器官罐。 |
| `[415]` | Fantasy Quest Rewards Retexture | `Serek.FantasyQuestRewardsRetextured` | `3444852216` | 1.6 验通 | 第四批(1.6) | 全面重绘 `[176]` `Medieval Fantasy Themed Quest Rewards` 中世纪奇幻任务奖励物品贴图。 |
| `[422]` | Van's Retexture : Camping tents | `sirvan.tentsretexture` | `3670840512` | 1.7 原生 | 第四批(1.6) | SirVan 重绘系列：重绘 `[419]` AOBA `Camping Tent` 的露营帐篷外观贴图，使其更贴合中世纪营地画风。 |
| `[431]` | 原版服饰渲染层修复 | `WeiShanMaoWei.WaiTaoFix` | `3236976580` | 1.7 原生 | 第四批(1.6) | 原版服饰渲染层修复：通过 XML 补丁调整夹克、风衣、防弹衣等外衣的背面绘制层级（layer 51），避免与发型或内搭穿模。 |
| `[432]` | Bill Doors' No Auto Hairstyle Change | `3HSTltd.NoHairChange` | `3314697429` | 1.5 验通 | 第四批(1.6) | 禁止殖民者无故自行跑去梳妆台更换发型，保护玩家精心搭配好的角色造型（标称 1.4/1.5，1.7 实机 0 报错）。 |
| `[569]` | RimIris Beta | `RimIris.RimIris.Beta` | `3796735623` | 1.7 原生 | 基座405 | RimIris 光影与视觉大修（纯 Harmony 无需 ReShade）：新增 ACES 色调映射、泛光、景深、水体波光、雨天湿润与真实夜色。 |

### 13. UI 界面优化与 QoL 实用工具（共 65 项）

> 角色编辑器、RimHUD、RPG 装备栏、健康/清单/作物/日程/交易/动物/囚犯/武器面板美化、拼音搜索与全套建造/搬运/拆建/种植/防崩溃实用效率工具。

| 序号 | 模组名称 | packageId | 工坊ID/来源 | 版本 | 批次 | 中文简介 |
| :---: | :--- | :--- | :---: | :---: | :---: | :--- |
| `[012]` | Character Editor | `void.charactereditor` | `1874644848` | 1.7 原生 | 基座405 | 功能全面的局内与开局角色编辑器，支持自由修改外貌、技能、特质、背景、基因、健康与关系。 |
| `[018]` | Storage Stats in Description | `ferny.StorageStatsinDescription` | `3740185419` | 1.7 原生 | 基座405 | 在存储建筑简介面板中直接显示总堆叠数、单格堆叠上限与满载取物耗时等实用参数。 |
| `[020]` | Smarter Construction | `dhultgren.smarterconstruction` | `2202185773` | 1.7 原生 | 基座405 | 优化建造逻辑，避免殖民者施工时把自己封进墙体或卡住后续待建蓝图。 |
| `[021]` | What's That Mod | `co.uk.epicguru.whatsthatmod` | `2258431182` | 1.7 原生 | 基座405 | 在所有模组新增物品、建筑、生物与配方的信息卡中标注其所属模组名称，便于排查溯源。 |
| `[022]` | Clean Research Sort | `Leo.CleanResearchSort` | `3566639513` | 1.7 原生 | 基座405 | 轻量级自动研究树排布工具，消除多模组研究节点重叠，保持原版科技树美学风格。 |
| `[023]` | Floor Pipette Tool | `ferny.FloorPipetteTool` | `3706877822` | 1.7 原生 | 基座405 | 地板吸管工具：点击地面已有地板即可快速在建筑菜单中定位并选中同款地板。 |
| `[024]` | [KV] Save Storage, Outfit, Crafting, Drug, & Operation Settings [1.5-1.7] | `savestoragesettings.kv.rw.fishtmp` | `3222246658` | 1.7 原生 | 基座405 | 支持跨存档保存与导入储存区、服装方案、工作清单、成瘾品方案及手术方案预设。 |
| `[041]` | Mine Sight | `rabiosus.minesight` | `3769804600` | 1.7 原生 | 基座405 | 启用采矿指令时高亮显示可开采矿脉，按住 Shift 单击即可一键框选整条矿脉。 |
| `[043]` | Animal Tab — Unofficial Update | `Fluffy.AnimalTab` | `3821183602` | 1.7 原生 | 基座405 | Fluffy 动物标签页 1.7 非官方维护版：增强动物排序、筛选、挤奶剪毛状态容错与驯兽师管理。 |
| `[044]` | Non uno Pinata (don't drop items) | `avilmask.NonUnoPinata` | `1778821244` | 1.7 原生 | 基座405 | 防止角色倒地或死亡时随身装备洒满一地，并提供更便捷的尸体物品管理机制。 |
| `[050]` | Dubs Mint Menus | `Dubwise.DubsMintMenus` | `1446523594` | 1.7 原生 | 基座405 | 重构工作台配方清单、手术单、作物选择、建筑与研究菜单为带搜索的现代化列表窗口。 |
| `[051]` | Nice Health Tab | `Andromeda.NiceHealthTab` | `3328729902` | 1.7 原生 | 基座405 | 为角色健康面板加入手绘风格人体部位插画与直观可视化健康状态展示。 |
| `[054]` | Achtung! | `brrainz.achtung` | `730936602` | 1.7 原生 | 基座405 | 殖民者微操增强工具：支持征召列队排布、群体下令、强制持续工作与一键搬运/清理。 |
| `[069]` | RPG Style Inventory Revamped | `Sandy.RPGStyleInventory.avilmask.Revamped` | `2478833213` | 1.7 原生 | 基座405 | RPG 风格角色装备栏重制版，按身体槽位直观展示穿戴装备与背包库存。 |
| `[070]` | Universal Blueprints | `trigger.universalblueprints` | `3540066516` | 1.7 原生 | 基座405 | 通用蓝图建造工具：内置 101 套实用分类建筑蓝图，支持导出、收藏及核查科技与材料需求。 |
| `[071]` | Cut plants before building (Continued) | `Mlie.CutPlantsBeforeBuilding` | `3286376165` | 1.7 原生 | 基座405 | 放置建筑蓝图时自动标记清理下方植物，且智能跳过仙树、母树与厄兆树等特殊树木。 |
| `[108]` | Better Workbench Management - 1.7 Waylith (Unofficial) | `falconne.BWM` | `3819555998` | 1.7 原生 | 基座405 | 工作台管理增强 1.7 非官方适配版：支持工作清单复制粘贴、链接同步与更精准的库存计数。 |
| `[128]` | RimHUD | `Jaxe.RimHUD` | `1508850027` | 1.7 原生 | 基座405 | 高信息密度角色信息栏重构（RimHUD），在选中面板或悬浮窗内直观呈现技能、需求、状态与预警。 |
| `[131]` | Nice Bill Tab | `Andromeda.NiceBillTab` | `3520130671` | 1.7 原生 | 基座405 | 美化并重制工作台任务清单（Bill Tab）界面，显著提升多模组配方的浏览与管理体验。 |
| `[150]` | QualityBuilder Unofficial 1.6 | `hatti.qualitybuilder` | `3512466087` | 1.7 原生 | 基座405 | 建造品质保底工具：为床铺/家具设定最低期望品质，不达标时自动拆除重建直至达标。 |
| `[158]` | More Orders | `ferny.moreorders` | `3462617228` | 1.7 原生 | 基座405 | 在「命令」菜单中补充更多快捷批量指令，简化日常殖民地管理操作。 |
| `[159]` | Stuff List (Continued) | `Mlie.StuffList` | `2798767227` | 1.7 原生 | 基座405 | 全材质属性一览表：动态汇总原版与所有模组材料的护甲、耐久、美观度与当前地图库存。 |
| `[250]` | Visible Wealth | `visiblewealth.1trickPwnyta` | `3461137081` | 1.6 验通 | 基座405 | 殖民地财富可视化统计：通过列表或饼图精确拆解物品、建筑与殖民者各自的财富占比。 |
| `[275]` | Show Storage On Building | `ordpus.showstorageonbuilding` | `2655611522` | 1.6 验通 | 基座405 | 在放置建筑蓝图时直接浮显当前储存区内可用建筑材料库存，省去频繁切回仓库查看的麻烦。 |
| `[280]` | Compact Hediffs | `PeteTimesSix.CompactHediffs` | `2031734067` | 1.6 验通 | 基座405 | 紧凑型健康状态栏：折叠义体至部位名下、按伤势/出血严重程度分级显示图标并合并同类症状。 |
| `[281]` | Dubs Mint Minimap | `dubwise.dubsmintminimap` | `1662119905` | 1.7 原生 | 基座405 | 杜布斯实时小地图：低性能开销的可定制地图总览，并自带多人联机标记（Ping）工具。 |
| `[282]` | Nice Bill Tab - Expansion | `HICON.NiceBillTabExpansion` | `3721023311` | 1.7 原生 | 基座405 | Nice Bill Tab 功能扩展：新增配方隐藏、快捷添加按钮、紧凑原料图标与可选并排清单布局。 |
| `[283]` | Nice Plants Menu | `Andromeda.NicePlantsMenu` | `3685058533` | 1.7 原生 | 基座405 | 美化并重制种植区作物选择界面，使多模组农作物检索更清晰直观。 |
| `[287]` | Sleek Work Schedule Tab | `squishyjellyfish.NiceScheduleTab` | `3742689571` | 1.7 原生 | 基座405 | 将原版拥挤的日程方块重构为合并标签式时间轴（Sleek Work Schedule Tab），全天排班一目了然。 |
| `[288]` | Dynamic Trade Interface | `zeracronius.dynamictradeinterface` | `3020706506` | 1.7 原生 | 基座405 | 高性能动态交易界面替换（Dynamic Trade Interface），大幅提升大宗多模组商品检索与交易流畅度。 |
| `[292]` | Haul Explicitly Reborn | `likeafox.haulexplicitly` | `3556245703` | 1.7 原生 | 基座405 | 精细搬运控制重生版（Haul Explicitly Reborn）：允许指定物品精确搬运至目标格位或特定容器。 |
| `[293]` | Quality Colors (Continued) | `DawnsGlow.qualcolor` | `3513846773` | 1.7 原生 | 基座405 | 在交易界面按物品品质（劣质至传奇）高亮着色显示，支持在设置中自由定制品质配色。 |
| `[294]` | SimpleCameraSetting | `ray1203.SimpleCameraSetting` | `3232415388` | 1.7 原生 | 基座405 | 轻量高性能镜头增强（Camera+ 轻量替代品）：支持自定义缩放范围、平滑变焦与快捷键镜头跟随。 |
| `[295]` | Smart Speed | `sarg.smartspeed` | `1504723424` | 1.7 原生 | 基座405 | 无需开发者模式即可启用四倍超高速（Ultra Speed），并可右键倍速条自由配置事件触发时的强制减速倍率。 |
| `[296]` | DragSelect | `telardo.DragSelect` | `2599942235` | 1.7 原生 | 基座405 | 支持在交易、远行队、运输舱、工作优先级与日程表界面按住鼠标左/右拖拽批量勾选或清除。 |
| `[297]` | Draw From Center | `rabiosus.DrawFromCenter` | `3553713342` | 1.7 原生 | 基座405 | 提供从中心点向四周对称拉框绘制建筑与区域的快捷键操作（Draw From Center）。 |
| `[298]` | Deselect Zone | `cheesex.DeselectZone` | `3328706359` | 1.7 原生 | 基座405 | 按住左 Shift 即可快捷取消已选中的区域（Deselect Zone），提升规划与框选效率。 |
| `[299]` | 拼音搜索 Pinyin Quick Search | `cedaro.PinyinQuickSearch` | `3244870513` | 1.7 原生 | 基座405 | 为环世界搜索框提供中文全拼与拼音首字母快捷检索支持，极大幅度提升中文多模组查找效率。 |
| `[300]` | What's Missing? | `Revolus.WhatsMissing` | `3231090162` | 1.7 原生 | 基座405 | 在配方说明中直观高亮已满足与缺失的原材料清单与提示，免去反复核对仓库库存的麻烦。 |
| `[301]` | BetterInfoCard | `Creeper.BetterInfoCard` | `2890920739` | 1.7 原生 | 基座405 | 扩展原版物品与角色信息卡界面，补充更详细的实用属性展示与交互优化。 |
| `[302]` | Improved Need Indicator | `AmCh.ImprovedNeedIndicator` | `3211635205` | 1.6 验通 | 基座405 | 在角色饮食、室内外、娱乐与休息需求悬停提示中新增精确倒计时，便于提前安排作息。 |
| `[303]` | Show Known Techprints | `Spacemoth.ShowKnownTechprints` | `2920370783` | 1.7 原生 | 基座405 | 在所有科技蓝图旁标注是否已学习图标及对应解锁科技与所需数量，杜绝重复买错或误卖。 |
| `[304]` | Esc Closes Letters | `cat.hisa.escclosesletters` | `3690191745` | 1.7 原生 | 基座405 | 允许使用取消（Esc）或确认键快捷关闭右侧弹出的信件窗口。 |
| `[305]` | Limited Letter Slots 有限信件槽 | `RunningBugs.LimitedLetterSlots` | `3512134102` | 1.7 原生 | 基座405 | 限制屏幕右侧同时显示的信件槽数量，多余信件自动收纳为聚合按钮防止顶掉上方信息栏。 |
| `[306]` | 补货状态 Restocking Status | `RunningBugs.RestockingStatus` | `3216091476` | 1.7 原生 | 基座405 | 在大地图定居点图标上直观标记该据点是否正处于贸易补货冷却状态。 |
| `[307]` | No Forced Slowdown | `TheGooseBehindTheSlaughter.NoForcedSlowdown` | `3223768532` | 1.7 原生 | 基座405 | 取消游戏在袭击或威胁事件发生时的强制降速限制，保持玩家自主控速。 |
| `[308]` | Clean Command Bar | `Leo.CleanCommandBar` | `3688400757` | 1.7 原生 | 基座405 | 精简多模组/多 DLC 叠加后过于杂乱的底部技能与命令栏，方便战斗中迅速定位施法者与核心指令。 |
| `[309]` | Planning Extended | `Scherub.PlanningExtended` | `2877392159` | 1.7 原生 | 基座405 | 高级蓝图规划工具：支持彩色分类标注（墙/门/地板/物体）、几何图形（圆/多边形/网格）、中心绘制与封闭区填充。 |
| `[310]` | 角色名字汉化补全PawnNameZH | `kapa.PawnNameZH` | `2556008664` | 1.7 原生 | 基座405 | 通过 C# 程序集替换游戏底层封装的内置英文随机人名库，使系统生成的角色姓名全面中文化。 |
| `[311]` | Just Put It Over There | `Mlie.JustPutItOverThere` | `2856471776` | 1.7 原生 | 基座405 | 与商队交易后，商队会主动将玩家购入的货物直接搬入可达仓库，而非随意丢在交易点地面。 |
| `[348]` | PrisonerManagementPanel(囚犯管理面板) | `radio14.PrisonerManagementPanel` | `3523828989` | 1.7 原生 | 第三批(1.7) | 在底栏新增「囚犯」独立总览管理面板，集中查看与操作所有囚犯的招募、抵抗与健康信息。 |
| `[349]` | Injured Carry | `Haecriver.InjuredCarry` | `2413690575` | 1.7 原生 | 第三批(1.7) | 允许手动命令殖民者主动背负并救助尚未倒地但已受伤流血、行动迟缓的同伴前往病床。 |
| `[377]` | Allow Tool (1.7 Rebuild) | `Baizhishuijing.AllowTool` | `3855600987` | 1.7 原生 | 第三批(1.7) | 命令工具 1.7 复刻版（已移除 HugsLib 依赖）：提供全图允许、紧急搬运、选择相似、收获成熟、条带采矿与了结倒地目标等经典神级工具。 |
| `[381]` | Damage Indicators [1.7] | `CaesarV6.DamageIndicators` | `2016331497` | 1.7 原生 | 基座405 | 伤害飘字提示 1.7 版：在战斗受击瞬间于目标上方直观弹出具体伤害数值。 |
| `[382]` | [QW]房间统计数据染色 | `QW.ColoredRoomStats` | `3079295527` | 1.7 原生 | 基座405 | 通过零开销语言文本着色技巧，为房间美观度、空间、财富与洁净度统计及评定等级赋予清晰直观的彩色高亮。 |
| `[434]` | Smarter Deconstruction and Mining (Continued) | `Mlie.SmarterDeconstructionAndMining` | `3261302741` | 1.7 原生 | 第四批(1.6) | 智能拆建与采矿续作：拆墙与挖矿时自动规划顺序避免屋顶坍塌砸伤殖民者，并支持安全处理山岩屋顶。 |
| `[435]` | Patricia's Moveable Monoliths | `PAT.moveablemonoliths` | `3219733061` | 1.6 验通 | 第四批(1.6) | 允许搬迁异象 DLC 中的虚空巨石、方尖碑、厄兆噬树与巨坑，解决奇观卡死基地扩建规划的痛点。 |
| `[436]` | Snap Out! | `weilbyte.snapout` | `1319782555` | 1.6 验通 | 第四批(1.6) | 冷静一下！（Snap Out!，内置中文）：赋予高社交殖民者主动上前安抚并平息同伴精神崩溃的能力。 |
| `[437]` | Stop, Drop, And Roll! [BAL] | `balistafreak.StopDropAndRoll` | `2362707956` | 1.6 验通 | 第四批(1.6) | 停下、卧倒并翻滚！（内置中文）：当殖民者身上着火时优先就地翻滚或寻水自救扑火，不再满图乱跑引燃全基地。 |
| `[438]` | Ugh You Got Me | `marvinkosh.ughyougotme` | `1542424705` | 1.7 原生 | 第四批(1.6) | 社交斗殴点到为止：当殖民者在社交斗殴中受重伤或剧痛时及时收手停战（受虐狂与嗜血者除外），减少无谓致残致死。 |
| `[439]` | No Job Authors | `Doug.NoJobAuthors` | `2009825774` | 1.6 验通 | 第四批(1.6) | 无工作作者（No Job Authors，内置中文）：移除半成品装备与艺术品的制作者绑定限制，任意工匠均可接手完成并优先续做半成品。 |
| `[440]` | Pawn Target Fix | `fed1sPlay.PawnTargetFix` | `2014789938` | 1.6 验通 | 第四批(1.6) | 优化角色自动索敌逻辑（内置中文）：支持精准优先/距离优先切换、倒地敌人降权与目标黏性，减少频繁切火且保留防误伤判断。 |
| `[441]` | Smart Farming | `Owlchemist.SmartFarming` | `3220129183` | 1.6 验通 | 第四批(1.6) | 智能种植区管理（内置中文）：为农田新增播种优先级、入冬禁播、成熟提醒、自动收割与更丰富的种植信息提示。 |
| `[442]` | CM Color Coded Mood Bar [1.1+] | `CrashM.ColorCodedMoodBar.11` | `2006605356` | 1.7 原生 | 第四批(1.6) | 心情色条殖民者栏（CM Color Coded Mood Bar）：按当前心情等级为顶部小人头像着色，并在濒临崩溃时高亮边框预警。 |
| `[443]` | WeaponStats | `bodlosh.WeaponStats` | `974066449` | 1.6 验通 | 第四批(1.6) | 新增独立「武器」总览标签页，集中列出地图内全部远程、近战、投掷武器与护甲的详细属性数值以方便横向对比。 |

### 14. 中文汉化包（zh-packs，标明对应本体模组）（共 134 项）

> 共 **135** 项中文汉化包（其中 **125** 项为 0-DLL/0-Patch 纯语言包，**10** 项为附带最小文本本地化补丁 DLL 或 XML 排版 Patch 的专属汉化包，均不改动玩法数值），全部一一对应已激活本体，**0 孤儿汉化包**。

| 序号 | 模组名称 | packageId | 工坊ID/来源 | 版本 | 批次 | 中文简介 |
| :---: | :--- | :--- | :---: | :---: | :---: | :--- |
| `[009]` | World Tech Level_zh | `ZH.World.Tech.Level` | `3416691456` | 1.5 验通 | 基座405 | 对应 `[008]` `World Tech Level`（标称 1.5，0-DLL 纯 XML，1.7 实机验通）的简体中文汉化包。 |
| `[189]` | 异世界RPG等级（ISEKAI RPG LEVELING） - 简体/繁体中文汉化 | `local.jellycreative.isekai.zh` | `3850495331` | 1.7 原生 | 基座405 | 对应 `[129]` `ISEKAI RPG LEVELING` 的简/繁中文汉化包（3,093 条，含最小 Harmony 文本本地化补丁，不改数值）。 |
| `[190]` | GUILD FACTION ADD-ON - Isekai RPG Leveling zh-pack | `Poupun.GuildFactionAddon.zh` | `3720844628` | 1.7 原生 | 基座405 | 对应 `[130]` `GUILD FACTION ADD-ON - Isekai RPG Leveling` 的中文汉化包（含最小界面本地化补丁 DLL）。 |
| `[191]` | 魔力奥德赛（MANA ODYSSEY） - 简体/繁体中文汉化 | `local.jellycreative.manaodyssey.zh` | `3850642519` | 1.7 原生 | 基座405 | 对应 `[062]` `MANA ODYSSEY` 的简/繁中文汉化包（8,752 条，含最小 Harmony 文本本地化与换行修复补丁，不改数值）。 |
| `[276]` | Character Editor 中文化 | `nb.charactereditor.chinese` | `3028061958` | 1.7 原生 | 基座405 | 对应 `[012]` `Character Editor` 的中文化包（含 1 个界面文本本地化补丁 DLL，需排在本体之后）。 |
| `[278]` | 角色编辑器支持（ISEKAI RPG LEVELING） - 简体/繁体中文汉化 | `local.birby.isekaicepatch.zh` | `3850665937` | 1.7 原生 | 基座405 | 对应 `[277]` `Isekai RPG Leveling - Character Editor Support` 的简/繁中文汉化包（含最小 Harmony 文本本地化补丁）。 |
| `[290]` | Hotels and Recreation 简体中文汉化 | `robtrg.hotelsandrecreation.cn` | `3821159272` | 1.7 原生 | 基座405 | 对应 `[289]` `Hotels and Recreation` 的简体中文汉化包（5,114 条 Keyed + 500 条 Def，含英文口音前缀/后缀屏蔽 Patch `SpeechAccentTuning`）。 |
| `[291]` | Dynamic Trade Interface_zh | `dynamictradeinterface.zh` | `3205295998` | 1.7 原生 | 基座405 | 对应 `[288]` `Dynamic Trade Interface` 的简体中文汉化包（含 1 个 1.7 界面文本汉化补丁 DLL）。 |
| `[331]` | Medieval Overhaul 整合汉化包 | `local.mo.zhpack` | `3838767641` | 1.7 原生 | 基座405 | 对应 `[097]` `Medieval Overhaul` 及全套附属（`[098]`、`[133]`、`[136]`、`[174]`、`[175]`、`[178]`–`[181]`、`[328]`、`[329]` 等）的简/繁整合汉化包（含文本兼容 Patch）。 |
| `[334]` | Vanilla Fishing Expanded zh-pack | `RWZH.ChinesePack.VCEF` | `2035866747` | 1.7 原生 | 基座405 | 对应 `[074]` `Vanilla Fishing Expanded` 与 `[089]` `Fishing Treasures AddOn` 的边缘汉化组简/繁汉化包（含兼容 Patch）。 |
| `[335]` | Vanilla Cooking Expanded zh pack | `shavius.vce.zh` | `2134998064` | 1.7 原生 | 基座405 | 对应 `[084]` `Vanilla Cooking Expanded` 及其子模块（`[086]` 寿司、`[155]` 炖菜、`[208]` 烘焙）的边缘汉化组简/繁整合汉化包（含兼容 Patch）。 |
| `[445]` | XML Extensions简繁中文汉化 | `asavikle.XML.Extensions.cn` | `2719998589` | 1.7 原生 | 基座405 | 对应 `[031]` `XML Extensions` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[446]` | Humanoid Alien Races zh-pack | `RWZH.ChinesePack.HumanoidAlienRaces` | `1783630214` | 1.7 原生 | 基座405 | 对应 `[033]` `Humanoid Alien Races` 的边缘汉化组简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[447]` | Music Manager zh | `zal.musicmanager.zh` | `3342597518` | 1.7 原生 | 基座405 | 对应 `[166]` `Music Manager (Continued)` 的精简版中文汉化包（0-DLL 纯 XML）。 |
| `[448]` | Better GC:Mothballed and World Pawns简中汉化包 | `gwinnbleidd.mothballedanddeadpawns.zh` | `3366531095` | 1.6 验通 | 基座405 | 对应 `[168]` `Better GC: Mothballed and World Pawns` 的简体中文汉化包（0-DLL 纯 XML）。 |
| `[449]` | Dubs Performance Analyzer_zh | `ZH.Dubwise.DubsPerformanceAnalyzer.steam` | `3525634104` | 1.6 验通 | 基座405 | 对应 `[027]` `Dubs Performance Analyzer` 的完整简体中文汉化包（0-DLL 纯 XML）。 |
| `[450]` | Loading Progress（简中汉化） | `ilyvion.LoadingProgress.zh` | `3542771983` | 1.7 原生 | 基座405 | 对应 `[001]` `Loading Progress` 的简体中文汉化包（0-DLL 纯 XML）。 |
| `[451]` | Mid-saver Saver_zh | `ChinesePackage.Owlchemist.MidSaverSaver` | `2924284353` | 1.6 验通 | 基座405 | 对应 `[170]` `Mid-saver Saver` 的边缘汉化组简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[452]` | ISEKAI CREATURES ADD-ON - Isekai RPG Leveling zh-pack | `Poupun.IsekaiCreaturesAddon.zh` | `3759482417` | 1.7 原生 | 基座405 | 对应 `[138]` `ISEKAI CREATURES ADD-ON - Isekai RPG Leveling` 的边缘汉化组中文汉化包（0-DLL 纯 XML）。 |
| `[453]` | ISEKAI DUNGEONS ADD-ON 简体中文 | `RimCrow.IsekaiDungeonsZh` | `3815685940` | 1.7 原生 | 基座405 | 对应 `[140]` `ISEKAI DUNGEONS ADD-ON - Isekai RPG Leveling` 的简体中文汉化包（1,306 条全覆盖，0-DLL 纯 XML）。 |
| `[454]` | 异世界军械库（ISEKAI Armory） - 简体/繁体中文汉化 | `local.hito.isekaiarmory.zh` | `3850600165` | 1.7 原生 | 基座405 | 对应 `[109]` `ISEKAI Armory` 的简/繁中文汉化包（3,904 条，覆盖全护甲/武器部件与军械库界面，0-DLL 纯 XML）。 |
| `[455]` | NewRatkinPlus_zh | `ZH.NEW.Solaris.RatkinRaceMod` | `2898638732` | 1.7 原生 | 基座405 | 对应 `[056]` `NewRatkinPlus`（鼠族本体）的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[457]` | Yuran race_zh | `ZH.RooAndGloomy.YuranRaceMod` | `2847942445` | 1.7 原生 | 基座405 | 对应 `[144]` `Yuran race`（玉兰族）的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[458]` | Gloomy Dragonian race中文語言包 | `RooAndGloomy.DragonianRaceMod.cht.chs` | `2961379440` | 1.7 原生 | 基座405 | 对应 `[078]` `Gloomy Dragonian race`（复古龙娘）的繁/简中文语言包（0-DLL 纯 XML）。 |
| `[459]` | Dubs Bad Hygiene zh-pack | `RWZH.ChinesePack.DubsBadHygiene` | `2280087061` | 1.7 原生 | 基座405 | 对应 `[076]` `Dubs Bad Hygiene`（卫生与温控）的边缘汉化组简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[460]` | Vanilla Brewing Expanded zh pack | `shavius.vbe.zh` | `2186781445` | 1.7 原生 | 基座405 | 对应 `[209]` `Vanilla Brewing Expanded` 与 `[210]` `VBE - Coffees and Teas` 的简/繁整合汉化包（0-DLL 纯 XML）。 |
| `[461]` | Vanilla Plants Expanded zh pack | `shavius.vpe.zh` | `2135654735` | 1.7 原生 | 基座405 | 对应 `[083]` `Vanilla Plants Expanded` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[462]` | Interaction Bubbles_zh | `Jaxe.Bubbles.zh.hc` | `2707586104` | 1.7 原生 | 基座405 | 对应 `[010]` `Interaction Bubbles`（互动气泡）的简体中文汉化包（0-DLL 纯 XML）。 |
| `[463]` | Vanilla Psycast Expanded zh pack | `shavius.vpsye.zh` | `2842884313` | 1.7 原生 | 基座405 | 对应 `[081]` `Vanilla Psycasts Expanded`（原版灵能扩展）的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[464]` | GloomyFurniture zh-pack | `RWZH.ChinesePack.FurnitureBase` | `2039720904` | 1.7 原生 | 基座405 | 对应 `[087]` `Gloomy Furniture 1.7`（复古家具）的边缘汉化组简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[465]` | ReBuild: Doors and Corners_zh | `ZH.MZMGOW.ReBuild` | `3266897521` | 1.7 原生 | 基座405 | 对应 `[093]` `ReBuild: Doors and Corners` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[466]` | Vanilla Furniture Expanded zh-pack | `RWZH.ChinesePack.VFE` | `2033672219` | 1.7 原生 | 基座405 | 对应 `[215]` `Vanilla Furniture Expanded`、`[075]` `Architect`、`[088]` `Art`、`[216]` `Farming` 等 VFE 系列的边缘汉化组整合包（0-DLL 纯 XML）。 |
| `[467]` | Vanilla Furniture Expanded - Props and Decor_zh | `ZH.VanillaExpanded.VFEPropsandDecor` | `3140718853` | 1.7 原生 | 基座405 | 对应 `[217]` `Vanilla Furniture Expanded - Props and Decor` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[468]` | Ponpeco Furnitures_zh | `ZH.MZMGOW.ponpeco.PF` | `3368509763` | 1.7 原生 | 基座405 | 对应 `[218]` `Ponpeco Furnitures: Kids' Room` 与 `[336]` `School Desk` 系列的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[469]` | Rimstro_zh | `ZH.Lat.Rimstro` | `2584596091` | 1.7 原生 | 基座405 | 对应 `[079]` `Rimstro` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[470]` | Dub's Paint Shop zh-pack | `RWZH.ChinesePack.DubsPaintShop` | `2327363480` | 1.7 原生 | 基座405 | 对应 `[226]` `Dub's Paint Shop` 的边缘汉化组简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[471]` | [sd]Bridges 桥 简/繁汉化 | `holarula.mlie.sdbridges.zh` | `3248796760` | 1.6 验通 | 基座405 | 对应 `[229]` `[sd] Bridges (Continued)` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[472]` | NANAME Doors&Floors&Walls_zh | `ZH.MZMGOW.oels.naname.doors.floors` | `3294304122` | 1.7 原生 | 基座405 | 对应 `[053]` `NANAME Doors`、`[063]` `NANAME Floors` 与 `[153]` `NANAME Walls` 三件套的简/繁整合汉化包（0-DLL 纯 XML）。 |
| `[473]` | SimpleStairs_zh | `ZH.gomi.simplestairs` | `2926450509` | 1.6 验通 | 基座405 | 对应 `[230]` `SimpleStairs (Fork)` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[474]` | Ponpeco Kids' Clothes_zh | `lan.ppclothes.zh` | `3241230303` | 1.7 原生 | 基座405 | 对应 `[232]` `Ponpeco Kids' Clothes`（儿童服饰）的简体中文汉化包（0-DLL 纯 XML）。 |
| `[475]` | Jewelry zh-pack | `RWZH.ChinesePack.jewelry` | `2022907848` | 1.7 原生 | 基座405 | 对应 `[234]` `Jewelry`（珠宝首饰）的边缘汉化组简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[476]` | Vanilla Food Variety Expanded_zh | `ZH.MZMGOW.VanillaExpanded.VanillaFoodVarietyExpanded` | `3337056094` | 1.7 原生 | 基座405 | 对应 `[238]` `Vanilla Food Variety Expanded` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[477]` | Vanilla Aspirations Expanded_zh | `ZH.MZMGOW.VanillaExpanded.VanillaAspirationsExpanded` | `3270296102` | 1.7 原生 | 基座405 | 对应 `[239]` `Vanilla Aspirations Expanded` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[478]` | Vanilla Backstories Expanded zh-pack | `VanillaExpanded.VanillaBackstoriesExpanded.zh` | `3342384007` | 1.6 验通 | 基座405 | 对应 `[240]` `Vanilla Backstories Expanded` 的边缘汉化组简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[479]` | Alpha Random_zh | `ZH.MZMGOW.sarg.alpharandom` | `3643272513` | 1.7 原生 | 基座405 | 对应 `[241]` `Alpha Random` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[480]` | Trait Rarity Colors简体中文汉化包 | `ZH.TraitRarityColors` | `2785892711` | 1.7 原生 | 基座405 | 对应 `[242]` `Trait Rarity Colors` 的简体中文汉化包（0-DLL 纯 XML）。 |
| `[481]` | Vanilla Traits Expanded zh-pack | `RWZH.ChinesePack.VanillaTraitsExpanded` | `2301508015` | 1.7 原生 | 基座405 | 对应 `[072]` `Vanilla Traits Expanded` 的边缘汉化组简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[482]` | Alpha Genes 简繁汉化 | `sarg.alphagenes.zh` | `3658519810` | 1.7 原生 | 基座405 | 对应 `[127]` `Alpha Genes` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[483]` | Xenotype Summary_zh | `XenotypeSummary.KazZH` | `3712406418` | 1.6 验通 | 基座405 | 对应 `[244]` `Xenotype Summary` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[484]` | Gulden Biome [zht+zh] | `spirit.GuldenNew.zht` | `3244944409` | 1.6 验通 | 基座405 | 对应 `[248]` `Gulden Biome (Continued)` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[485]` | Geological Landforms_zh | `ZH.m00nl1ght.GeologicalLandforms` | `2774968010` | 1.7 原生 | 基座405 | 对应 `[152]` `Geological Landforms` 与 `[370]` `Biome Transitions` 的简/繁整合汉化包（0-DLL 纯 XML）。 |
| `[486]` | Simple Warrants_zh | `ZH.pb3n.SimpleWarrants` | `2677422418` | 1.7 原生 | 基座405 | 对应 `[068]` `Simple Warrants`（悬赏令）的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[487]` | Unlimited Threat Scale个人汉化 | `hanami.ChinesePack.unlimitedthreatscale.1trickPwnyta` | `2973056296` | 1.6 验通 | 基座405 | 对应 `[028]` `Unlimited Threat Scale` 的简体中文汉化包（0-DLL 纯 XML）。 |
| `[488]` | Visible Raid Points简体中文汉化 | `ChinesePack.visibleraidpoints.1trickPwnyta` | `3327029362` | 1.7 原生 | 基座405 | 对应 `[030]` `Visible Raid Points` 的简体中文汉化包（0-DLL 纯 XML）。 |
| `[489]` | Visible Wealth_zh | `TianTi.ch.visiblewealth` | `3463685531` | 1.6 验通 | 基座405 | 对应 `[250]` `Visible Wealth` 的简体中文汉化包（0-DLL 纯 XML）。 |
| `[490]` | Vanilla Factions Expanded - Insectoids2 虫族派系扩展2 zh pack | `shavius.vfeinsectoids2.zh` | `3310768095` | 1.7 原生 | 基座405 | 对应 `[082]` `Vanilla Factions Expanded - Insectoids 2` 的边缘汉化组中文汉化包（0-DLL 纯 XML）。 |
| `[491]` | Better Infestations zh-pack | `RWZH.leafzxg.betterinfestations` | `1864663241` | 1.7 原生 | 基座405 | 对应 `[161]` `Better Infestations (Continued)` 的边缘汉化组简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[492]` | Blood Animations 汉化补丁 | `lemontea.BloodAnimationszh` | `3254753488` | 1.6 验通 | 基座405 | 对应 `[077]` `Blood Animations` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[493]` | Yayo's Animation_zh | `ZH.com.yayo.yayoAni` | `2585417219` | 1.6 验通 | 基座405 | 对应 `[117]` `Yayo Animation 1.7 + Tick Fix` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[494]` | [NL] Facial Animation - WIP-zh | `day29zh.FacialAnimation` | `3457860194` | 1.6 验通 | 基座405 | 对应 `[038]` `[NL] Facial Animation - WIP` 界面与设置的中文汉化包（0-DLL 纯 XML）。 |
| `[495]` | Vanilla Hair Expanded zh-pack | `RWZH.ChinesePack.VHE` | `2189272277` | 1.7 原生 | 基座405 | 对应 `[195]` `Vanilla Hair Expanded` 的边缘汉化组简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[496]` | [sbz] Neat Storage_zh | `ZH.MZMGOW.sbz.NeatStorage` | `3424068498` | 1.7 原生 | 基座405 | 对应 `[065]` `[sbz] Neat Storage` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[497]` | [sbz] Bookcase_zh | `ZH.MZMGOW.sbz.Bookcase` | `3789362304` | 1.7 原生 | 基座405 | 对应 `[066]` `[sbz] Bookcase` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[498]` | Adaptive Storage_zh | `ZH.adaptive.storage.neolithic` | `3050506223` | 1.7 原生 | 基座405 | 对应 `[034]` `Adaptive Storage Framework`、`[080]` `Primitive`、`[273]` `Simple`、`[274]` `Ideology Storage` 系列的简/繁整合汉化包（0-DLL 纯 XML）。 |
| `[499]` | Map Preview_zh | `ZH.m00nl1ght.MapPreview` | `2804421885` | 1.7 原生 | 基座405 | 对应 `[019]` `Map Preview` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[500]` | Map Designer zh-pack | `RWZH.ChinesePack.MapDesigner` | `2115722898` | 1.7 原生 | 基座405 | 对应 `[160]` `Map Designer` 的边缘汉化组简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[501]` | RimHUD_zh | `shouer.chinesepack.RimHUD` | `1928161832` | 1.7 原生 | 基座405 | 对应 `[128]` `RimHUD` 的简体中文汉化包（0-DLL 纯 XML）。 |
| `[502]` | Nice Health Tab-zh | `day29zh.NiceHealthTab` | `3457859579` | 1.6 验通 | 基座405 | 对应 `[051]` `Nice Health Tab` 设置界面的简体中文汉化包（0-DLL 纯 XML）。 |
| `[503]` | Compact Hediffs_zh | `lan.CompactHediffs.zh` | `3256133883` | 1.7 原生 | 基座405 | 对应 `[280]` `Compact Hediffs` 的简体中文汉化包（0-DLL 纯 XML）。 |
| `[504]` | Damage Indicators [1.6]_zh | `CaesarV6.DamageIndicators.zh.hc` | `2708368978` | 1.6 验通 | 基座405 | 对应 `[381]` `Damage Indicators [1.7]` 的简体中文汉化包（0-DLL 纯 XML）。 |
| `[505]` | Dubs Mint Menus zh-pack | `RWZH.ChinesePack.DubsMintMenus` | `2327364313` | 1.7 原生 | 基座405 | 对应 `[050]` `Dubs Mint Menus` 的边缘汉化组简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[506]` | Dubs Mint Minimap zh-pack | `RWZH.ChinesePack.dubsmintminimap` | `2272462685` | 1.7 原生 | 基座405 | 对应 `[281]` `Dubs Mint Minimap` 的边缘汉化组简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[507]` | Nice Bill Tab zh-pack | `Andromeda.NiceBillTab.zh` | `3520314998` | 1.7 原生 | 基座405 | 对应 `[131]` `Nice Bill Tab` 与 `[282]` `Nice Bill Tab - Expansion` 的边缘汉化组汉化包（0-DLL 纯 XML）。 |
| `[508]` | Nice Plants Menu zh-pack | `Andromeda.NicePlantsMenu.zh` | `3685625301` | 1.7 原生 | 基座405 | 对应 `[283]` `Nice Plants Menu` 的边缘汉化组中文汉化包（0-DLL 纯 XML）。 |
| `[509]` | Sleek Work Schedule Tab - 简&繁汉化包 | `laiguai.NiceScheduleTab.zh` | `3802173314` | 1.7 原生 | 基座405 | 对应 `[287]` `Sleek Work Schedule Tab` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[510]` | Animal_Tab_zh | `RWZH.leafzxg.AnimalTab` | `2905108493` | 1.7 原生 | 基座405 | 对应 `[043]` `Animal Tab — Unofficial Update` 的边缘汉化组完整简/繁汉化包（0-DLL 纯 XML）。 |
| `[511]` | Achtung! zh-pack | `RWZH.ChinesePack.achtung` | `1782765741` | 1.7 原生 | 基座405 | 对应 `[054]` `Achtung!` 的边缘汉化组简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[512]` | QualityBuilder_zh 建造品质 | `hatti.qualitybuilder.zh` | `3537087581` | 1.6 验通 | 基座405 | 对应 `[150]` `QualityBuilder Unofficial 1.6` 的简体中文汉化包（0-DLL 纯 XML）。 |
| `[513]` | Smart Speed_zh | `Soulwolf.ch.smartspeed` | `3231575678` | 1.7 原生 | 基座405 | 对应 `[295]` `Smart Speed` 的繁/简中文汉化包（0-DLL 纯 XML）。 |
| `[514]` | Range Finder zh-pack | `RWZH.ChinesePack.rangefinder` | `1783454321` | 1.7 原生 | 基座405 | 对应 `[049]` `Range Finder` 的边缘汉化组简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[515]` | What's That Mod_zh | `co.uk.epicguru.whatsthatmod.zh.hc` | `2708354367` | 1.7 原生 | 基座405 | 对应 `[021]` `What's That Mod` 的简体中文汉化包（0-DLL 纯 XML）。 |
| `[516]` | Clean Research Sort - 汉化 | `TS.zh.Leo.CleanResearchSort` | `3569748078` | 1.6 验通 | 基座405 | 对应 `[022]` `Clean Research Sort` 的简体中文汉化包（0-DLL 纯 XML）。 |
| `[517]` | Clean Command Bar（简中汉化） | `Leo.CleanCommandBar.zh` | `3733768356` | 1.7 原生 | 基座405 | 对应 `[308]` `Clean Command Bar` 的简体中文汉化包（0-DLL 纯 XML）。 |
| `[518]` | Planning Extended_zh | `Scherub.PlanningExtended.zh` | `3072857914` | 1.7 原生 | 基座405 | 对应 `[309]` `Planning Extended` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[519]` | Expanded Incidents zh-pack | `RWZH.ChinesePack.ExpandedIncidents` | `2039717021` | 1.7 原生 | 基座405 | 对应 `[154]` `Expanded Incidents (Continued)` 的边缘汉化组简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[520]` | Vanilla Events Expanded zh-pack | `RWZH.ChinesePack.VanillaExpandedVEE` | `1938880416` | 1.7 原生 | 第三批(1.7) | 对应 `[345]` `Vanilla Events Expanded` 的边缘汉化组简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[521]` | Vanilla Social Interactions Expanded zh-pack | `RWZH.ChinesePack.VanillaSocialInteractionsExpanded` | `2440769267` | 1.7 原生 | 第三批(1.7) | 对应 `[346]` `Vanilla Social Interactions Expanded` 的边缘汉化组简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[522]` | Yayo's Combat 3 zh pack | `shavius.yayocombat3.zh` | `2122675053` | 1.7 原生 | 第三批(1.7) | 对应 `[055]` `Yayo's Combat 3 (Continued)` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[523]` | Go Explore! zh-pack | `RWZH.ChinesePack.GoExplore` | `1814831300` | 1.7 原生 | 第三批(1.7) | 对应 `[347]` `Go Explore!` 的边缘汉化组简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[524]` | Giddy-Up 2 简体中文补丁 | `leafmeteor.giddyup2.zhcn` | `3829061624` | 1.7 原生 | 第三批(1.7) | 对应 `[116]` `Giddy-Up 2 - Continued` 的简体中文修复补丁（修正原目录名未生效问题并补齐 19 条缺失 Keyed，0-DLL 纯 XML）。 |
| `[525]` | Mythic Ages: Megafauna Bestiary zh-pack | `ChinesePack.veterano.mythicages.megafaunabestiary` | `3549162530` | 1.7 原生 | 第三批(1.7) | 对应 `[284]` `Mythic Ages: Megafauna Bestiary` 的简体中文汉化包（0-DLL 纯 XML）。 |
| `[526]` | Allow Tool zh-pack | `RWZH.ChinesePack.AllowTool` | `2016725307` | 1.7 原生 | 第三批(1.7) | 对应 `[377]` `Allow Tool (1.7 Rebuild)` 的边缘汉化组简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[527]` | Vanilla Factions Expanded - Medieval 2 zh pack | `shavius.vfemedieval2.zh` | `3444927859` | 1.7 原生 | 第三批(1.7) | 对应 `[094]` `Vanilla Factions Expanded - Medieval 2` 的边缘汉化组简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[528]` | Vanilla Outposts Expanded_zh | `ZH.vanillaexpanded.outposts` | `2688962099` | 1.7 原生 | 第三批(1.7) | 对应 `[095]` `Vanilla Outposts Expanded` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[529]` | Vanilla Ideology Expanded zh pack | `shavius.vie.zh` | `2570297002` | 1.7 原生 | 第三批(1.7) | 对应 `[379]` `Vanilla Ideology Expanded - Relics and Artifacts` 的文化系列简/繁整合汉化包（0-DLL 纯 XML）。 |
| `[530]` | Alpha Memes_zh | `ZH.Sarg.AlphaMemes` | `2710809189` | 1.7 原生 | 第三批(1.7) | 对应 `[092]` `Alpha Memes` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[531]` | Alpha Props_zh | `ZH.sarg.alphapropsparks` | `3146838952` | 1.7 原生 | 第三批(1.7) | 对应 `[362]` `Alpha Props - Parks and Gardens` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[532]` | Melee Animation_zh | `ZH.co.uk.epicguru.meleeanimation` | `2946827690` | 1.6 验通 | 第三批(1.7) | 对应 `[147]` `Melee Animation` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[533]` | Epochs Series zh-pack | `Akiu.Epochs.zh` | `3458596790` | 1.6 验通 | 第三批(1.7) | 对应 `[364]` `Epochs - Pottery`、`[365]` `Incense`、`[366]` `Pyrinth`、`[367]` `Tallow` 四件套的边缘汉化组整合汉化包（0-DLL 纯 XML）。 |
| `[534]` | Outland - Genetics Simplified Chinese | `CN.Dinosaur.Outland.Genetics` | `3257288777` | 1.6 验通 | 第三批(1.7) | 对应 `[355]` `Outland - Genetics` 的简体中文汉化包（0-DLL 纯 XML）。 |
| `[535]` | Outland - More Floors [zht+zh] | `spirit.OutlandMoreFloors.zht` | `2961370499` | 1.6 验通 | 第三批(1.7) | 对应 `[246]` `Outland - More Floors` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[536]` | Progression: Education 汉化 | `ferny.ProgressionEducation.zh` | `3591932807` | 1.6 验通 | 第三批(1.7) | 对应 `[286]` `Progression: Education` 的简体中文汉化包（0-DLL 纯 XML，无多余 Harmony DLL）。 |
| `[537]` | Architecture of the Rim (incl. corners)ZH-中文汉化(1.6) | `mooncell.AOTR.ZH` | `3535649323` | 1.6 验通 | 第三批(1.7) | 对应 `[363]` `Architecture of the Rim (incl. corners)` 的中文汉化包（0-DLL 纯 XML）。 |
| `[538]` | Fish Traps_zh | `ZH.warlocksforge.fishtraps` | `2595846157` | 1.6 验通 | 第三批(1.7) | 对应 `[353]` `Fish Traps` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[539]` | Glowbug Jars 简体中文汉化 | `GouSheng.glowbugjars.zh.75` | `3559577206` | 1.6 验通 | 第三批(1.7) | 对应 `[368]` `Glowbug Jars` 的简体中文汉化包（0-DLL 纯 XML）。 |
| `[540]` | Medieval Overlap Remover - 简&繁汉化包 | `laiguai.Medieval.Overlap.Remover.zh` | `3801090004` | 1.7 原生 | 第三批(1.7) | 对应 `[351]` `Medieval Overlap Remover` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[541]` | Tabletop_Trove_Additional_Joy_Objects_and_Decor_zh | `RWZH.ChinesePack.TabletopTrove` | `1964081349` | 1.7 原生 | 第三批(1.7) | 对应 `[359]` `Tabletop Trove - Additional Joy Objects and Decor (Unofficial 1.7)` 的边缘汉化组简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[542]` | Loot Boxes_zh | `ZH.lanilor.lootboxes` | `2591581024` | 1.6 验通 | 第三批(1.7) | 对应 `[357]` `Loot Boxes (Continued)` 的人工润色简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[543]` | Dragons Descent - 简体中文 | `Huppias.DragonsDescent.SimplifiedChinese` | `2813369231` | 1.6 验通 | 第四批(1.6) | 对应 `[114]` `Dragons Descent`（巨龙降临）的简体中文汉化包（颜色龙/金属龙译法，0-DLL 纯 XML）。 |
| `[544]` | [HRK] Medieval deathrest coffin_zh | `ZH.Harkon.BiotechAddOn.MedievalDeathrestCoffin` | `2969948011` | 1.6 验通 | 第四批(1.6) | 对应 `[392]` `[HRK] Medieval deathrest coffin` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[545]` | BamStructure_zh Bam的家具 - 简繁中文汉化包 | `Bammalting.bamstructure.zh` | `3587667170` | 1.6 验通 | 第四批(1.6) | 对应 `[035]` `BamStructure` 的边缘汉化组简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[546]` | Gloomy Extra - Kitchen zh-pack | `RWZH.ChinesePack.gloomyextrakitchen` | `2039805756` | 1.7 原生 | 第四批(1.6) | 对应 `[394]` `Gloomy Extra - Kitchen (Continued)` 的边缘汉化组简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[547]` | Loft Bed&Bunk Beds_zh | `ZH.LoftBedBunkBeds` | `2962976872` | 1.7 原生 | 第四批(1.6) | 对应 `[395]` `Bunk Beds` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[548]` | DuskWoodBiome黄昏森林生物群系简体中文翻译 | `Ariandel.Okagrim.duskwood` | `3560772705` | 1.6 验通 | 第四批(1.6) | 对应 `[399]` `Dusk Wood Biome`（黄昏森林生物群系）的简体中文汉化包（0-DLL 纯 XML）。 |
| `[549]` | Ponpeco Accessories 简繁中文汉化 | `Maiya.PonpecoAccessories.zh` | `3566615322` | 1.6 验通 | 第四批(1.6) | 对应 `[401]` `Ponpeco Accessories` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[550]` | Medieval Walls_zh | `ZH.kongkim.MedievalWalls` | `2904263139` | 1.6 验通 | 第四批(1.6) | 对应 `[404]` `Medieval Walls` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[551]` | Decorative Cliffs 中文个人翻译 | `mlikyfox.decorativecliffs.chs` | `2861522155` | 1.5 验通 | 第四批(1.6) | 对应 `[405]` `Decorative Cliffs (Continued)`（标称 1.3–1.5，0-DLL 纯 XML，1.7 实机验通）的简体中文翻译包。 |
| `[552]` | [T] MoreFloors [zht+zh] | `spirit.TMods.MoreFloors.zht` | `2961661481` | 1.6 验通 | 第四批(1.6) | 对应 `[247]` `[T] MoreFloors` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[553]` | More animal beds_zh | `ZH.Animal.BedsNew` | `3130001201` | 1.6 验通 | 第四批(1.6) | 对应 `[406]` `More animal beds` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[554]` | Graphic Chair Overhaul 2_zh | `zh.chair.overhaul` | `3234179575` | 1.7 原生 | 第四批(1.6) | 对应 `[407]` `Graphic Chair Overhaul 2` 的简体中文汉化包（0-DLL 纯 XML）。 |
| `[555]` | UNAGI Decorative Furniture 汉化TTYET | `ttyet.UNAGIDeco.zh` | `3393859150` | 1.7 原生 | 第四批(1.6) | 对应 `[408]` `UNAGI Decorative Furniture` 的简体中文汉化包（0-DLL 纯 XML）。 |
| `[556]` | Standalone Hot Spring zh-pack | `RWZH.ChinesePack.StandaloneHotSpring` | `2210994825` | 1.7 原生 | 第四批(1.6) | 对应 `[410]` `Standalone Hot Spring`（治疗温泉）的边缘汉化组简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[557]` | Thrumbo Plushie 简体中文汉化包 | `tpzy.ccj66629` | `3433415243` | 1.6 验通 | 第四批(1.6) | 对应 `[417]` `Thrumbo Plushie`（敲击兽毛绒玩偶）的简体中文汉化包（0-DLL 纯 XML）。 |
| `[558]` | Door Mat [zht+zh] | `spirit.doormat.zht` | `2975064799` | 1.6 验通 | 第四批(1.6) | 对应 `[419]` `Door Mat`（门垫）的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[559]` | Hunting Traps_zh 捕猎陷阱 - 简繁中文汉化包 | `hazN.huntingtraps.zh` | `3583517570` | 1.6 验通 | 第四批(1.6) | 对应 `[423]` `Hunting Traps`（捕猎陷阱）的边缘汉化组简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[560]` | Campfire Stews简体中文翻译 | `zh.badoaks.CampfireStews` | `3540855346` | 1.6 验通 | 第四批(1.6) | 对应 `[425]` `Campfire Stews`（营火慢炖锅）的简体中文汉化包（0-DLL 纯 XML）。 |
| `[561]` | Famine Food 简体中文汉化 | `GouSheng.faminefood.zh.102` | `3574920436` | 1.6 验通 | 第四批(1.6) | 对应 `[285]` `Famine Food`（灾荒食物）的简体中文汉化包（0-DLL 纯 XML）。 |
| `[562]` | Vanilla Outposts Expanded Expanded: Ranch&Trading_zh | `ZH.ClownCat.VOEE.Ranch` | `2797034242` | 1.6 验通 | 第四批(1.6) | 对应 `[427]` `Vanilla Outposts Expanded Expanded: Ranch (Continued)` 的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[563]` | [1.6]We Are United-简繁汉化 | `WeAreUnited.Language.CNpack` | `3276591546` | 1.7 原生 | 第四批(1.6) | 对应 `[433]` `We Are United`（我们团结一致）的简/繁中文汉化包（0-DLL 纯 XML）。 |
| `[564]` | Smarter Deconstruction and Mining繁簡漢化 | `oninotamasi.legodude17.smartdecon.zh` | `2549780477` | 1.6 验通 | 第四批(1.6) | 对应 `[434]` `Smarter Deconstruction and Mining (Continued)` 的繁/简中文汉化包（0-DLL 纯 XML）。 |
| `[565]` | Patricia's Moveable Monoliths（简中汉化） | `PAT.moveablemonoliths.zh` | `3307712348` | 1.7 原生 | 第四批(1.6) | 对应 `[435]` `Patricia's Moveable Monoliths` 的简体中文汉化包（0-DLL 纯 XML）。 |
| `[566]` | WeaponStats_zh | `bodlosh.WeaponStats.zh.hc` | `2706071296` | 1.6 验通 | 第四批(1.6) | 对应 `[443]` `WeaponStats` 的简体中文汉化包（0-DLL 纯 XML）。 |
| `[567]` | Stuff List繁簡漢化 | `oninotamasi.Mlie.StuffList.zh` | `2801602253` | 1.7 原生 | 第四批(1.6) | 对应 `[159]` `Stuff List (Continued)`（基座补汉化）的繁/简中文汉化包（0-DLL 纯 XML）。 |
| `[568]` | Non uno Pinata (don't drop items)简体中文汉化 | `Hecatessg.avilmask.NonUnoPinata.cn` | `3232296662` | 1.6 验通 | 第四批(1.6) | 对应 `[044]` `Non uno Pinata (don't drop items)`（基座补汉化）的简体中文汉化包（0-DLL 纯 XML）。 |
