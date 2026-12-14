# 工坊离线回归

在 RimStream 根目录使用 Python 3.11 和 .NET 10 运行。使用新的输出目录保存每次运行的证据。

```powershell
python Tests/Workshop/test_scan.py
python Tests/Workshop/scan.py --out _Work/workshop-run --check
python Tests/run_offline.py
```

默认检查本机工坊 294100 下每个目录。可以传入 `--workshop`、`--game` 和隔离的 `--profile`。条件目录的计算使用指定列表加当前被测包。默认列表是 `Docs/profiles/mods_200_profile.xml`。工坊中未声明 1.7 的项目仍参与抽样，版本声明单独记录。相同 packageId 的不同订阅按工坊 ID 区分。

- `packages.csv` 记录目录、声明、程序集数及候选数量。profile 仅表示包 ID 相符。解析异常见 `issues.csv`。
- `cases.csv` 记录静态发现的场景，状态保持 NOT_RUN。读取 XML 和 PE 元数据，不执行第三方 DLL。动态 Harmony 注册、运行时生成的菜单、泛型基类和无法唯一解析的跨包继承可能遗漏。XML 不展开继承、不应用补丁、不构造 DefDatabase。无候选也需要复核。
- `--check` 运行真实目录全量指纹、快速指纹与握手往返。内容不同应被兼容性报告标出。重复包分开测试，并检查合并时能否拒绝重复 ID。批量测试仅用每个包 ID 的一个样本检查顺序，无实际加载。
- `vectors.json` 来自 GeneDef、HediffDef、AbilityDef、WorldObjectDef 的 defName。每行使用独立的合成主客机对象，走正式转发编码、解码和实例查找。相同测试结构的不同输入分别计数。这些检查不表明某个 Def 一定挂载了对应组件。授予能力测试预置原版读取缓存，不覆盖 DLC 初始化。
- `checks.json` 校验测试名集合、退出码和 DLL 散列。`checks.log` 逐项列出结果。扫描异常和跳过的目录单独保留在清单中。实机验收仍需独立的双端操作证据。

