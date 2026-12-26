# 三哒锅酱 RimWorld 1.7 备选整合包（RimMP 版，替代 RimCoop）

本目录基于更新后的冻结基线 [sandaguojiang_570_frozen](file:///D:/rimmod/RimStream/Docs/profiles/sandaguojiang_570_frozen/README.md)（595 项，0 测试组件）生成两套使用 **General1337 的 `Rimworld Multiplayer`（工坊 `3825809806`，`packageId: rimworld.multiplayer`）** 替代 `RimCoop`（`sanguodxj.rimcoop`）的备选合集，已同步装入 **Resource Delivery Helper（`3696859196`）**、**Perspective Shift（`3686618980`）**、**Perspective Shift 简繁汉化（`3686684861`）** 与 **身体动态物理（`3850963449`）**，共纳入 **27 项工坊现成简中汉化包** 并通过 `AutoSortPlus` 零倒置边校验。

## 一、两套备选方案一览

| 方案目录 | 适用场景 | 总数 | 官方 / 工坊 / 本地 | Steam 创意工坊合集 | 相对 595 基线变化 |
| :--- | :--- | :---: | :---: | :--- | :--- |
| **`strict/`**（稳妥推荐） | **零官方 `Broken`**、全官方+工坊可分享给好友 | **566** | 6 / 560 / **0** | [3861962065](https://steamcommunity.com/sharedfiles/filedetails/?id=3861962065)（`Public`，560/560 顺序一致） | `-1` `sanguodxj.rimcoop` + `-29` 鼠族完整族系闭包 + `+1` `rimworld.multiplayer` (`3825809806`) |
| **`keep_ratkin/`**（最小改动） | 保留鼠族主题，在新版 **RimMP 0.59** 上实测 | **595** | 6 / 589 / **0** | [3861963738](https://steamcommunity.com/sharedfiles/filedetails/?id=3861963738)（`Public`，589/589 顺序一致） | `-1` `sanguodxj.rimcoop` + `+1` `rimworld.multiplayer` (`3825809806`) |

### 文件清单与 SHA-256

| 文件 | SHA-256 |
| :--- | :--- |
| `strict/ModsConfig.xml` | `FABE712C8BFBCFDA62056D2CE346CCF03520551F47C5BD4F7AD981ED4B04A5EE` |
| `strict/sandaguojiang_rimmp_strict.rml` | `564B430FCE728A9A5113D1EC85B74D2AFB4AA97C4820E25B51047B7092E364FD` |
| `strict/manifest.lock.json` | `C764E0857A4F58F85FE461C3AB00E199D44BE29D54E8B0509B738E656A4AC7D7` |
| `keep_ratkin/ModsConfig.xml` | `42B8FC84B4E54115B464726651ED2D2EB6DB0B1C1F91CCE74B20AEFCF05C52C6` |
| `keep_ratkin/sandaguojiang_rimmp_keep_ratkin.rml` | `358D34F890883343649151D5D95D5E93CD20368240A4A1CCF5CE079ED5855EAF` |
| `keep_ratkin/manifest.lock.json` | `27B3B015B3DB80805E3F9C5CC10209E605781798B9A822355330BB759ABD5E69` |

## 二、静态排序与校验结果

- `Red = 0`、`Orange = 0`、`InvertedEdges = 0`
- `MissingDeps (1.7) = 0`、`BrokenEdges = 0`、`Cycles = 0`、`DuplicatePackageIds = 0`、`Local = 0`
