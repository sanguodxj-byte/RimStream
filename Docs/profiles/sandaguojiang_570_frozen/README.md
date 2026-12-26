# 三哒锅酱 RimWorld 1.7 联机整合包 — 595 模组固定化快照（`sandaguojiang_570_frozen`）

本目录为经 **AutoSortPlus 静态/拓扑全量校验**后的 **595 项纯净整合包快照**（`6` 项官方本体与 DLC + `589` 项创意工坊模组，**0 测试组件**），与线上合集 [`3858096609`](https://steamcommunity.com/sharedfiles/filedetails/?id=3858096609) 的 `589` 项工坊模组在条目与加载顺序上 **100% 一对一完全一致**。

## 一、快照文件清单与校验哈希

| 文件名 | 作用说明 | SHA-256 |
| :--- | :--- | :--- |
| `ModsConfig.xml` | 纯净版加载清单（595 项，不含测试桥 `brrainz.rimbridgeserver`；`.verify` 隔离测试目录在此基础上仅附加 `brrainz.rimbridgeserver` 共 596 项） | `26FFC93DA75F556691A9ED8B2590B0752FA2B8F6B5FA11A1E4A6C9A144F7FBC1` |
| `sandaguojiang_570.rml` | 标准 RimWorld / RimSort 可导入 `.rml` 清单（589 工坊 ID + 6 官方，0 测试组件） | `B154A5D37231D39BBD687E35F1773213091E03EB5951F2614A4468585ABB9434` |
| `manifest.lock.json` | 595 项全量机器可读锁文件（含逐项 `packageId`、工坊 ID、`aboutSha256`、DLL 计数与静态审计记录） | `94BBF7592169DC6180736589A4C0E36203E59EC48ABE3EF2E48768ADE98D9560` |
| `README.md` | 本快照说明与恢复指引 | — |

## 二、相对初版基线的更新明细

1. **新增附身直控与资源投递辅助（+3）**：`ferny.resourcedeliveryhelper`（`3696859196`）、`ferny.perspectiveshift`（`3686618980`）、`ferny.perspectiveshift.zh`（`3686684861`）。
2. **身体动态物理替换部件动画体系（1 进 4 出）**：`sideria.bodyphysics`（`3850963449`）替换 4 项旧部件动画。
3. **剥离测试组件与 AutoSortPlus 零告警收敛**：`Red=0`、`Orange=0`、`InvertedEdges=0`、`MissingDeps=0`、`BrokenEdges=0`、`Cycles=0`，27 项现成工坊简中汉化包，`RimIris Beta` (`3796735623`) 严格置底。
