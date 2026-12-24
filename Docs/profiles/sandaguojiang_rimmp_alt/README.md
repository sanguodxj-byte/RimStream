# 三哒锅酱 RimWorld 1.7 备选整合包（RimMP 版，替代 RimCoop）

本目录基于冻结基线 [sandaguojiang_570_frozen](file:///D:/rimmod/RimStream/Docs/profiles/sandaguojiang_570_frozen/README.md)（570 项）生成两套使用 **General1337 的 `Rimworld Multiplayer`（工坊 `3825809806`，`packageId: rimworld.multiplayer`）** 替代 `RimCoop`（`sanguodxj.rimcoop`）的备选合集。

> 原始 `sandaguojiang_570_frozen` 以及隔离运行环境 `.verify/host-runtime`、`.verify/client-runtime` 均未改动；也未触碰个人 `AppData/LocalLow/.../ModsConfig.xml` 与 `Saves/`。

---

## 一、两套备选方案一览

| 方案目录 | 适用场景 | 总数 | 官方 / 工坊 / 本地 | Steam 创意工坊合集 | 相对 570 基线变化 |
| :--- | :--- | :---: | :---: | :--- | :--- |
| **`strict/`**（稳妥推荐） | **零官方 `Broken`**、全官方+工坊可一键分享给好友 | **539** | 6 / 533 / **0** | [3861962065](https://steamcommunity.com/sharedfiles/filedetails/?id=3861962065)（`Public`，533/533 顺序一致） | `-2` 互斥/本地测试桥 + `AutoSortPlus` 切工坊版 (`3858871139`) + `-30` 鼠族完整族系闭包 + `+1` `rimworld.multiplayer` (`3825809806`) |
| **`keep_ratkin/`**（最小改动） | 想保留鼠族主题，先在新版 **RimMP 0.59** 上自行实测 | **569** | 6 / 563 / **0** | [3861963738](https://steamcommunity.com/sharedfiles/filedetails/?id=3861963738)（`Public`，563/563 顺序一致） | `-2` 互斥/本地测试桥 + `AutoSortPlus` 切工坊版 (`3858871139`) + `+1` `rimworld.multiplayer` (`3825809806`) |

### 文件清单与 SHA-256

| 文件 | SHA-256 |
| :--- | :--- |
| `strict/ModsConfig.xml` | `A12B14E99B24ABCBC78E62B47679E1A2064615D18F658F62A55AF02AF40FF58A` |
| `strict/sandaguojiang_rimmp_strict.rml` | `6773B5F48BC6F5B6503EDFDCB8388C185903C1F97456DF4860B5B088D4E5126F` |
| `strict/manifest.lock.json` | `C0C5D4EFCC28FAE89B4528FCA49EA3504F30748EA7DD0F4B3237464A2324794B` |
| `keep_ratkin/ModsConfig.xml` | `5F90A7E678642347BC696F9B705262EEDD5CF97CEB08525B453F03570067FEDA` |
| `keep_ratkin/sandaguojiang_rimmp_keep_ratkin.rml` | `00E2344570F6A319D42B7F4EEAF924D45CD8031A339F60004491513A3BF420A4` |
| `keep_ratkin/manifest.lock.json` | `34152D85B9443CEE6A3DCAEFC474C5578A05A89C77FEB32F1C2B180B9B26129C` |

---

## 二、精确增删明细

### 1. 新增 / 切工坊版（两套方案相同）
- `[008]` **`rimworld.multiplayer`** — *Rimworld Multiplayer*（General1337，工坊 `3825809806`，版本 `0.59`，1.7）。置于 `brrainz.harmony` → `ilyvion.loadingprogress` → `Core + 5 DLC` 之后、全部内容模组与前置框架之前，确保所有声称 `loadAfter: rimworld.multiplayer` 的模组与兼容扩展均在其后加载。
  - 本机当前未下载 `3825809806`，`manifest.lock.json` 中该条的 `aboutSha256` 留空、`dllCount` 暂为 `null`，订阅后可复核。
- **`sanguodxj.autosortplus`** — *AutoSortPlus*（从 `Local` 切换为已发布工坊版 **`3858871139`**，`strict` `[144]` / `keep_ratkin` `[161]`；已写回 `.rml` `<modSteamIds>`，本地未订阅工坊副本，订阅后可直接同步；注意使用工坊版时需避免同时在 `Mods/` 留有同 `packageId` 本地副本）。

### 2. 移除的互斥 / 纯本地项（两套方案相同，共 2 项）
| 原序号 | `packageId` | 名称 | 原因 |
| :---: | :--- | :--- | :--- |
| `[025]` | `brrainz.rimbridgeserver` | RimBridgeServer | 本地 QA 桥接工具，非工坊模组，好友导入 `.rml` 无法获取 |
| `[026]` | `sanguodxj.rimcoop` | RimCoop | 独立联机引擎，与 RimMP 互斥 |

### 3. `strict/` 额外移除的鼠族闭包（共 30 项）
因 `General1337/RimworldMP-Compatibility`（2026-12-13）将 **`[056] NewRatkinPlus` (`1578693166`)** 明确标记为 **`Broken`**（房主与客机外观、存档数据与原型链锯剑效果不一致），`strict/` 移除其本体、全部 19 项硬依赖以及 10 项鼠族专属软依赖/拓展/汉化（已验证包内**没有任何非鼠族模组硬依赖这 30 项**）：

- 本体与框架（3）：`[056] solaris.ratkinracemod` (`1578693166`)、`[040] oark.oberoniaaurea.framework` (`3713589764`)、`[388] darkkai.ratkinextensionframework` (`2928149707`)
- 派系 / 玩法 / 武器扩展（11）：`[057] oark.ratkinfaction.geneexpand` (`3300291918`)、`[058] fxz.ratkinanomaly.update` (`3293914637`)、`[059] coahuilite.squeakyratkin` (`3758115669`)、`[060] oark.ratkinfaction.scenarioexpand.snowstorm` (`3381392312`)、`[067] oark.ratkinfaction.oberoniaaurea` (`3159926804`)、`[122] bbb.ratkinweapon.morefailure` (`2779404660`)、`[123] fxz.ratkinfaction` (`3036302713`)、`[124] rkk.ratknights.core` (`3394862242`)、`[126] rka.ratkinalchemy` (`3811315616`)、`[141] ww.oberoniaaurea.steppedflowercake` (`3379736801`)、`[142] rku.ratkinunderground` (`3613814532`)
- 中世纪化 / 补丁 / 基因（3）：`[121] amegakull.amertknmid` (`3740036627`)、`[125] xiayuan2004.ratkinmedievalsteelpatch` (`3834120526`)、`[146] nightocean.squirrelgenes` (`3733696954`)
- 家具 / 服饰 / 表情 / 发型 / 贴图 / 背景 / 汉化（13）：`[110] fxz.ratkin.facialanimation` (`2852881266`)、`[192] oark.ratkinknightorderfurniture` (`3492088220`)、`[193] momanacha.ratkinapparelexpanded1.6fix` (`3715792524`)、`[194] dtrndg.rkbodypartanimate` (`3761197692`)、`[263] momanacha.rkhairexpanded` (`3329107474`)、`[264] rpowder.ratkinhairplus` (`3523307344`)、`[319] corvenik.ratkinlayerfix` (`3430848970`)、`[389] darkkai.ratkinbackstoryexpanded` (`3015200738`)、`[390] momanacha.ratkintextureupgrade` (`3383002343`)、`[391] yg.ratkinhd17` (`3840993159`)、`[429] novsole.showmeyoureyes.ratkin` (`3272366171`)、`[455] zh.new.solaris.ratkinracemod` (`2898638732`)、`[456] thewwworld.ratkinnameplus` (`3116965370`)

---

## 三、静态校验结果

两套方案均通过以下检查：
- `DuplicatePackageIds = 0`、`DepsLoadedAfterConsumer = 0`、`Incompats = 0`、`Local = 0`
- `MissingDeps (1.7) = 0`（注：检查器会扫到 `pphhyy.guldennew` 声明 `regrowth.botr.core`，经核其 `About.xml` 仅写在 `<modDependenciesByVersion><v1.5>` 中，`<v1.6>` 为空且 1.7 无硬依赖）
- 排序不变量全部保持：`brrainz.harmony` 置顶 `[000]`、`Core + 5 DLC` 位于 `rimworld.multiplayer` 之前、`tw.tangs.retexture.structure` 位于 `dankpyon.medieval.overhaul` 之前、`pigeaca.reefkin` 位于 `VEF` 之后、`rimiris.rimiris.beta` 置底（`strict` `[538]` / `keep_ratkin` `[568]`）
- 继承自 570 基线的 1 条软排序提示：`local.mo.zhpack`（`Medieval Overhaul 整合汉化包`）新版本 `About.xml` 写了 `loadAfter: joeownage.overlap.remover`，按原冻结顺序未擅自调动（不影响硬依赖）
- 570 包内所有含 `multiplayer` 字样的元数据仅指向旧版 `rwmt.multiplayer` 的 `loadAfter`/`loadBefore`（ASF、Achtung!、Geological Landforms），对 `rimworld.multiplayer` **无 `incompatibleWith` 冲突**

---

## 四、RimMP 兼容扩展（Add-on）配套建议

`General1337/RimworldMP-Compatibility` 的 `mods/` 目录下有以下扩展命中本合集（`0.59` 主包已自带 19 个扩展，含 `ManaOdysseyMultiplayer`；其余需视 `0.59` 包内 `LoadFolders.xml` 是否已自带，未自带者可在装有 .NET 10 SDK 的环境从该仓库编译并放到双方相同位置、排在目标模组和 `rimworld.multiplayer` 之后）：

**官方 `COMPATIBILITY.md` 明确提示需要安装的 3 项**：
1. `RunAndGunMultiplayer` → 对应 `memegoddess.runandgun` (`3562365100`)
2. `VanillaFishingMultiplayer` → 对应 `vanillaexpanded.vcef` (`1914064942`)
3. `VanillaHairMultiplayer` → 对应 `vanillaexpanded.vhe` (`1888705256`)

**其余仓库内可按需检查/编译的 5 项**：
- `DoctorScrubsMultiplayer` → `vanillaexpanded.vappe` (`1814987817`)
- `DubsMintResearchMultiplayer` → `dubwise.dubsmintmenus` (`1446523594`)
- `DubsPaintGridMultiplayer` → `dubwise.dubspaintshop` (`1579516669`)
- `ManaOdysseyMultiplayer` → `jellycreative.amanaodyssey` (`3846855664`)（`0.59` 已内置）
- `PsycastTravelMultiplayer` → `vanillaexpanded.vpsycastse` (`2842502659`)

> 注意：仓库里的 `AllowToolMultiplayer` 依赖 `unlimitedhugs.allowtool`（本包为 `baizhishuijing.allowtool`）；`MeleeAnimationMultiplayer` 依赖 `radmiko.meleeanimation17`（本包为 `co.uk.epicguru.meleeanimation`），两者**不直接匹配**本合集包名。

---

## 五、如实测遇到 `Partial` / `Provisional` 问题的进阶裁剪参考

以下模组在 RimMP 列表中标有已知小问题或 12/10–11 临时测试 `problem found`，暂已保留；如实机触发不同步，可按下方精准连带成本决定是否移除：

| 目标模组（工坊 ID） | RimMP 记录的问题 | 移除连带硬依赖数（含自身） |
| :--- | :--- | :---: |
| `Loading Progress` (`3535481557`) | 客机仅见 RimMP 自带加入界面（不影响联机） | 2（含汉化 `3542771983`） |
| `Romance On The Rim` (`2654432921`) | 临时测试：双端信息不一致 | 1 |
| `Dark Ages : Beasts and Monsters` (`3472275628`) | 临时测试：双端信息不一致 | 1 |
| `Fortified Features Framework` (`3498575851`) | 已测动作暂未生效 | 1（`aoba.fortress.neolithic` 为软顺序） |
| `Dubs Mint Menus` (`1446523594`) | 菜单/页签对客机无效（临时测试） | 1（另建议去汉化 `2327364313`） |
| `VFE - Insectoids 2` (`3309003431`) | 临时测试：双端差异 | 1（另建议去汉化 `3310768095`） |
| `ReBuild: Doors and Corners` (`3262718980`) | 临时测试：客机读档后有差异 | 1（另建议去汉化 `3266897521`） |
| `Character Editor` (`1874644848`) | 客机 `Full Heal` 仅本地生效 | 4（连带 `3028061958`、`3712581712`、`3850926562`；另建议去 `3850665937`） |
| `MoeLotl Race` (`3292351432`) | 按钮可能作用于错误殖民地 | 9（含 `Faction Expand`、`Rigor Mortis` 及 FA/服装/补丁） |
| `ISEKAI RPG LEVELING` (`3657580708`) | 按钮可能作用于错误殖民地 | 9（含 Guild / Creatures / Dungeons / Medieval Guild 及汉化） |
| `VFE - Medieval 2` (`3444347874`) | 按钮可能给出不同结果 | 3（含 `Overlap Remover` 及其汉化） |
| **`VEF`** (`2023507013`) / **`HAR`** (`839005762`) | 临时测试异常 / 未定位 | **65 / 57（不建议移除，否则整合包解体）** |

---

## 六、使用方式

1. 在 Steam 订阅 [Rimworld Multiplayer (`3825809806`)](https://steamcommunity.com/sharedfiles/filedetails/?id=3825809806) 与 [AutoSortPlus (`3858871139`)](https://steamcommunity.com/sharedfiles/filedetails/?id=3858871139)。
2. 使用 **RimSort** 或游戏内置模组管理导入 `strict/sandaguojiang_rimmp_strict.rml`（稳妥版）或 `keep_ratkin/sandaguojiang_rimmp_keep_ratkin.rml`（最小改动版），或将对应 `ModsConfig.xml` 复制到**独立的隔离运行目录**。
3. 所有联机玩家必须使用**完全一致的模组集合、版本、排序与 `Config/Mod_*.xml` 设置**（尤其 `World Tech Level`、`MANA ODYSSEY` 等影响定义或全局行为的设置项）。
