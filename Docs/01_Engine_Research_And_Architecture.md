# RimStream：RimWorld 1.7 (Waylith) 渲染指令流联机架构调研

> 目标版本：`RimWorld 1.7.5028 rev893` / `.NET 10.0.15-waylithclr.dev`
> 核心路线：**主机权威模拟 + Waylith 渲染指令流 & ImGui 快照流瘦客户端**（非帧同步，零 Desync）

---

## 一、1.7 引擎底层实测发现（关键基础设施）

通过反编译 `RimWorld.dll`、`Waylith.dll`、`Waylith.UnityCompat.dll`、`Assembly-CSharp.dll`，确认 1.7 引擎已原生具备支撑指令流联机的几乎全部底层积木：

### 1. 地图渲染提交与隔离捕获（`Waylith.Rendering`）
* **统一绘制入口**：所有 2D/3D 世界绘制经 `Waylith.Rendering.Graphics.DrawMesh*` 汇总至 `MeshDrawSubmission`。
* **原生线程级捕获作用域**：
  * `MeshDrawSubmission.BeginCapture(List<MeshDrawCommand> into)`（`[ThreadStatic]`）
  * `MeshDrawSubmission.UsePropertyArena(DrawPropertyArena arena)`（`[ThreadStatic]`）
  * **意义**：主机可在不影响自身帧渲染的前提下，为每个客机开启独立捕获作用域，仅针对该客机的 `CameraView` 与 `Find.CurrentMap` 采集视野内绘制命令。
* **动静天然分离**：
  * **动态命令**：`MeshDrawSubmissionSnapshot.Commands` -> 经 `DrawItemFactory.TryMake` 生成 `FinalDrawItem`（含 `Matrix4x4`、`MeshDrawGeometry`、`MaterialBinding`、`MaterialUniformBytes`、`MaterialTextureResourceSet<Texture?>`、`Instancing`、`SortKey`）。
  * **静态持久化源**：`PersistentDrawCallSource`（带全局唯一 `long Id` 及双缓冲 `DrawItemsReadOnly`），对应地形/墙体等低频变更的 `Section` 网格。
* **渲染管线组装点**：`RimWorldWaylith.Rendering.MapRenderFeature.CaptureFrame` 产出 `MeshDrawFrame`（含 `CameraView`、`Draws`、`PersistentDraws`、`SunDirection`、`BackgroundColor`、`SceneGrabs`），交由 `MapMainPass.Record` 录制 Vulkan 命令。
* **可热插拔管线**：`Waylith.Rendering.FrameRenderer` 支持 `AddFeature` / `InsertFeature` / `RemoveFeature`，客机端可直接接管或替换帧载荷。

### 2. 资产标识与版本号体系（增量同步基础）
* **Mesh（`Waylith.Graphics.Meshes.Mesh`）**：
  * 自带全局递增 `int Id`、`long Version`、CPU 侧原始顶点/索引存储 `CpuStorage` (`CpuMeshData`)。
  * 自带全局静态事件 `Mesh.UploadRequested` 与 `Mesh.ReleaseRequested`，可精准捕获运行时动态生成/修改的地图区块 Mesh 与骨骼蒙皮 Mesh。
* **Material（`Waylith.Rendering.MaterialBinding`）**：
  * 自带 `Id`、`MaterialId`、`MaterialVersion`、`ResolvedDataVersion`、`Shader`、`Uniforms`、`Resources`、`RenderQueue`、`ShaderVariant`、`PipelineState`。
* **Texture（`Waylith.Rendering.Texture` / `Texture2D`）**：
  * 自带 `ResidencyGeneration`（版本代数）。
  * 静态贴图保留 `SourcePath` / `TrackerName`，客机若已安装同名 Mod 资源可直接按规范化相对路径哈希零流量命中。
  * 运行时动态贴图（肖像、迷雾、程序化贴图）可通过 `Texture2D.CpuData`（`TexturePixelData`）按版本号压缩下发。

### 3. UI 快照流与输入派发（`RimWorldWaylith.Imgui`）
* **自包含 UI 绘制快照**：`ImGuiDrawSnapshot` 原生封装整帧 UI 几何与材质状态：
  * `ImDrawVert[] Vertices`、`ushort[] Indices`
  * `ImGuiDrawCommand[] Commands`（`ClipRect`、`TexId`、`ElemCount`、`IdxOffset`、`VtxOffset`）
  * `ImGuiMaterialDraw[] MaterialDraws`（`Shader`、`MainTexture`、`FallbackTextureId`、`Uniforms`、`Resources`、`StorageArrays`）
* **多上下文支持**：`ImGuiHost` 支持多实例并通过 `using (host.Activate())` 切换 `ImGuiContextPtr` 与 `GuiBackend.Current`。
* **输入与绘制分离**：`Bootstrap.OnUpdate` 中：
  1. `_imguiDispatch.DispatchInput(_imguiHost)` 读取 `Input` / `InputState`，构造 `UnityEngine.Event` 依次跑 `Layout` + `MouseDown/Drag/Up/KeyDown/Scroll`；
  2. `_unityRuntime.Update(...)` 运行 RimWorld 游戏逻辑与地图绘制；
  3. `ImGuiRenderFeature.CaptureFrame` 调用 `ImguiDispatch.Draw` 跑 `Layout` + `Repaint` 并输出 `ImGuiDrawSnapshot`。

### 4. RimWorld 视口裁剪与会话隔离点（`Assembly-CSharp.dll`）
* **视口级按需绘制**：`Verse.Map.MapUpdate()` 仅在 `WorldRendererUtility.DrawingMap && Find.CurrentMap == this` 时执行：
  * `mapDrawer.DrawMapMesh()`
  * `dynamicDrawManager.DrawDynamicThings()`（内部 `CullJob` 按 `Find.CameraDriver.CurrentViewRect` 剔除）
  * `gameConditionManager` / `designationManager` / `overlayDrawer` / `temporaryThingDrawer` / `flecks`
  * 这意味着主机为不同客机渲染不同地图/不同区域时，只需临时切换 `CurrentMap` 与 `CameraDriver` 视口并执行局部绘制块即可，无需全图渲染。
* **多玩家 UI 会话隔离清单（PlayerSession）**：
  * 地图视图：`Find.CurrentMap`、`CameraDriver` 位置与缩放、世界/地图视图模式（`WorldRendererUtility.WorldRendered`）
  * `RimWorld.MapInterface` 实例：包含 `selector`、`targeter`、`designatorManager`、`reverseDesignatorDatabase`、`mouseoverReadout`、`globalControls`、`resourceReadout`、`colonistBar`、`thingOverlays`
  * `RimWorld.UIRoot_Play`：`windows`（`WindowStack`）、`mainButtonsRoot`、`alerts`
  * `UnityEngine.Event.current`、`GUIUtility.hotControl` / `keyboardControl`

### 5. 内置网络与压缩栈
* 游戏目录已自带 `System.Net.Quic` + `msquic.dll`、`System.Net.Sockets`、`System.IO.Pipelines`、`K4os.Compression.LZ4`、`ZstdSharp`，零外部原生依赖即可构建高吞吐低延迟传输层。

---

## 二、协议与数据分层设计（草案）

| 通道/数据类型 | 传输特性 | 同步策略 |
| :--- | :--- | :--- |
| **Control / Handshake** | 可靠有序 | 版本校验、Mod 贴图路径索引表同步、Session ID 分配 |
| **Asset Sync (Mesh / Material / Texture)** | 可靠流 + LZ4 | 按 `(Id, Version)` 去重增量推送；静态贴图优先按相对路径本地解析，未命中再回退像素传输 |
| **Static Map (`PersistentDrawCallSource`)** | 可靠增量 | 按 `Source.Id` + 内容版本哈希缓存，地图区块脏了才重发 |
| **Dynamic Frame (`MeshDrawFrame`)** | 不可靠最新帧 / 差量 | 每帧按客机视口捕获的 `FinalDrawItem` 列表（矩阵 + MeshId + MaterialId + Uniform 覆盖） |
| **UI Frame (`ImGuiDrawSnapshot`)** | 不可靠最新帧 / 差量 | 客机专属 `ImGuiHost` 生成的压缩顶点/索引/DrawCommand 快照 |
| **Client Input -> Host** | 可靠事件 + 不可靠相机 | 客机本地零延迟移动相机并高频上报 `CameraView`；鼠标/键盘/滚轮事件可靠上报主机对应 Session |

---

## 三、三阶段实施路线

### 阶段一：只读渲染流原型（MVP — 验证通路与性能）
* **目标**：本地双开（或同进程环回测试），主机捕获地图 `MeshDrawFrame`（静态 + 动态）并通过 `LZ4 + TCP/QUIC` 流式推送；客机不加载存档，直接注入 `MapRenderFeature` 重建渲染画面。
* **验收指标**：
  1. 客机能实时看到主机地图画面（含地形、建筑、移动中的小人、动态贴图）；
  2. 客机可本地自由平移/缩放相机，主机按客机视口独立捕获并下发；
  3. 记录实测指标：单帧原始字节数、LZ4 压缩后带宽（KB/s）、主机额外捕获耗时（ms）。

### 阶段二：UI 快照流与多玩家交互隔离
* **目标**：主机为每个客机建立独立 `PlayerSession`（隔离 `MapInterface`、`WindowStack`、`CurrentMap`、`CameraDriver`）与独立 `ImGuiHost`；客机接收 `ImGuiDrawSnapshot` 并回传鼠键输入。
* **验收指标**：两名玩家可在同一地图不同位置同时框选小人、下达建造指令、打开不同菜单而互不干扰。

### 阶段三：生态兼容加固与无头服务端
* **目标**：
  1. 接入世界大地图（`WorldRenderFeature`）与音频事件同步；
  2. 利用 `Waylith.Injection` 对主流 UI Mod 的静态状态字段做按 Session 隔离；
  3. 结合 `Waylith.Windowing.Backends.Headless` 支持专用无头服务器模式。
