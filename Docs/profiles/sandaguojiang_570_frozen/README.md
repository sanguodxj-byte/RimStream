# 三哒锅酱 RimWorld 1.7 联机整合包 — 570 模组固定化快照（`sandaguojiang_570_frozen`）

本目录为当前已验证并同步更新后的 **570 项模组**固定化排序合集（在原 568 冻结快照基础上，新增订阅并校验加入 RimTalk **记忆扩展** `[015]` 与 **人格导演** `[016]`，同步跟进联机核心 `sanguodxj.rimcoop` `[026]`）。

## 一、快照文件清单与校验哈希

| 文件名 | 作用说明 | SHA-256 |
| :--- | :--- | :--- |
| `ModsConfig.xml` | 冻结版双端加载清单（与 `.verify/host-runtime`、`.verify/client-runtime` 字节级完全一致，570 项精确排序） | `91027AA38E02B18E674EDF7F01515CC0326709B7A3C7DB2EA01EDF887ED950FE` |
| `sandaguojiang_570.rml` | 标准 RimWorld / RimSort 可一键导入 `.rml` 清单（561 工坊 ID + 9 官方/本地） | `6DA68B23BD30429871AA34F55213B26B0B76574F0D79A683AEC5A89328CBD7DE` |
| `manifest.lock.json` | 570 项全量机器可读锁文件（含逐项 `packageId`、工坊 ID、`aboutSha256`、DLL 计数与静态审计记录） | `1B449EC1EA234AAD31A451813CC250BADE7521CDEB24AA75F6044EC1E09DD13B` |
| `README.md` | 本快照说明与恢复指引 | — |

## 二、本次相对 568 快照的增量更新

| 排序位 | 模组名称 | `packageId` | 工坊 ID | 版本 | 说明与静态核验 |
| :---: | :--- | :--- | :---: | :---: | :--- |
| `[015]` | **RimTalk - Expand Memory**（记忆扩展） | `cj.rimtalk.expandmemory` | `3608181242` | `1.5,1.6,1.7` | 1.7 原生（内置简/繁中文），四层分层记忆与常识库；静态审计 `162 TypeRefs / 345 MemberRefs` 全部解析零缺失。 |
| `[016]` | **RimTalk: Persona Director**（人格导演） | `rp.rimtalk.personadirector` | `3619548407` | `1.6` | 内置简中，角色人格导演/自动演化/历史与预设管理；静态审计 `202 TypeRefs / 366 MemberRefs` 全部解析零缺失、0 直接 HTTP 调用（全部经 RimTalk 本体执行，天然受 `RimTalkCompatBridge` 房主权威托管）。 |
| `[026]` | **RimCoop**（原 `RimStream`） | `sanguodxj.rimcoop` | Local | `1.7` | 同步跟进工作区包名迁移（原位 `[026]`，工作区 `RimCoop.dll` SHA-256 `81E6B7061EE35724278620A3DDDE01CC78F2DAE94BCA6B17057C42E74631CBFB`）。 |

## 三、完整构成与校验摘要
- **游戏版本**：`1.7.5028 rev893`
- **模组总数**：`570`（官方核心/DLC `6` · 本地 `3` · 工坊 `561`；活动 Steam 账号 `91302619` / `76561198051568347` VDF 缺失 `0`）
- **版本分布**：官方 `6` · 1.7 原生 `424` · 1.6 验通 `137` · ≤1.5 验通 `3`
- **程序集分布**：含 DLL `280` · 零 DLL `290`
- **排序与依赖门禁**：`MissingDeps=0` · `Incompats=0` · `OrderViolations=0` · `DuplicatePackageIds=0`（`RimIris Beta` 保持绝对末尾 `[569]`，`Ocean Overhaul` 保持 `[444]` 位于动态 Def 生成器之后、尾部汉化层之前，`堂丸建筑重置` 保持 `[096]` 紧邻 `Medieval Overhaul` `[097]` 之前）

## 四、使用与恢复方式
1. **隔离双端快速恢复**：将本目录 `ModsConfig.xml` 复制覆盖至 `.verify\host-runtime\Config\ModsConfig.xml` 与 `.verify\client-runtime\Config\ModsConfig.xml`，并同步主机 `Config\Mod_*.xml` 至客机以维持 `0 defsDiff`。
2. **RimSort / 好友一键导入**：直接导入 `sandaguojiang_570.rml` 并按内含 Steam 工坊 ID 订阅即可获得与本机完全一致的 570 项排序。
