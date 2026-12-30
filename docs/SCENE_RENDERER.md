# glTF/GLB 实时 DXR 场景渲染器

## 操作

- 右上工具栏「打开模型」或 Ctrl+O，选择 `.gltf` / `.glb`；也可以将文件拖到视口。左上显示 GPU 调试信息。
- 启动默认选中「RTXPT · Kitchen」，使用原作相机、程序化环境和固定曝光 +1.3 EV。内置场景索引固定为 Rainy Corner=0、Kitchen=1、Convergence Test=2、Bistro 街角=3；导入文件不会移除内置场景。资产转换、路径重写及单帧校验见 [RTXPT_REWRITE](RTXPT_REWRITE.md)。
- `.gltf` 引用的 `.bin` 和图片需要保留原有相对路径；GLB 可以内嵌缓冲和图片。
- 文件包含多个场景时，在设置窗口的「场景模型」中切换。
- 轨道相机：左键拖动旋转，中键平移，滚轮缩放。
- 自由相机：先点击视口，W/S 前后、A/D 左右、Q/E 升降，右键拖动观察，Shift 加速，滚轮调速。
- 工具栏和设置窗口的重置按钮、视口焦点下的 R，恢复当前场景的初始取景。模式切换保持当前视图。
- 设置提供移动速度、环境亮度和曝光 EV。环境强度设为 0、太阳关闭时可以检查模型自身灯光；导入场景不自动添加太阳或地面。
- 「全局太阳光」默认关闭，可设置方位角（0° 为 +Z，90° 为 +X）、高度角（0° 为地平线，90° 为正上方）、强度和角直径。角直径默认 0.526°，对远处太阳光盘按立体角采样，遮挡物与接收面距离越远，半影越宽；设为 0° 恢复硬阴影。应用于当前场景，独立于模型嵌入灯光；改变太阳参数即时重置光照历史与焦散光子，无需重建场景。
- 薄片玻璃两侧的阴影查询使用空气→玻璃的 Fresnel 比例，避免从室内向太阳查询时误判全反射；有厚度介质保留入射/出射区别。`--sun-glass` 对照覆盖两侧透射、48.5° 斜射与不透明遮挡。
- 「仅使用模型光照」统一禁用外加的天光与太阳，保留模型内嵌灯光、自发光材质和它们的间接照明；取消开关恢复原先外部光照参数。
- 加载期间可取消；解析/上传失败保持先前场景。GPU 上传和加速结构构建期间可能暂停呈现，但 UI 线程仍可响应。

## 当前支持范围

| 项目 | 支持情况 |
|---|---|
| 文件 | glTF 2.0 JSON + 外部资源、GLB、Data URI，SharpGLTF.Core 1.0.6 解析 |
| 场景 | 多 scene、节点层级、矩阵/TRS、重复网格实例、负缩放/非均匀缩放、包围盒自动取景 |
| 网格 | TRIANGLES、TRIANGLE_STRIP、TRIANGLE_FAN；索引、法线、切线、顶点颜色、TEXCOORD_0/1；accessor 解码由 SharpGLTF 提供 |
| 材质 | Metallic-Roughness；基础色、金属度/粗糙度、法线、遮蔽、自发光贴图及因子；双面材质 |
| 图片 | PNG/JPEG，按用途区分 sRGB/线性；上传为原生 `GpuTexture`，生成 mip 链，显式 ray-cone LOD；读取 wrap/filter |
| 透明度/玻璃 | OPAQUE、MASK、BLEND；覆盖率透明与实体透射分开；`KHR_materials_transmission`、`KHR_materials_ior`、`KHR_materials_volume`，含透射/厚度贴图 |
| 灯光 | `KHR_lights_punctual`：方向光、点光源、聚光灯；颜色、强度、范围、锥角和节点变换 |
| 常用扩展 | `KHR_texture_transform`、`KHR_materials_unlit`、`KHR_materials_emissive_strength`、`KHR_mesh_quantization` |
| 光照 | GGX 镜面反射、漫反射、ReSTIR DI、环境照明、自发光三角形采样、MIS、折射焦散、路径继续与 Russian roulette |
| 降噪/显示 | NRD RELAX_DIFFUSE_SPECULAR_SH 或 REBLUR_DIFFUSE_SPECULAR_SH、SG resolve/re-jittering、降噪后玻璃合成、FSR/XeSS/DLSS SR、DLSSD、时间累积、曝光、SDR/HDR 编码 |

这是静态场景渲染器，不宣称完整支持所有 glTF 扩展。蒙皮和 Morph Target 暂时明确拒绝，节点动画显示静态姿态并提示；点/线图元、UV 集 2 以上暂不支持。

Draco、Meshopt、KTX2/BasisU、WebP 解码尚未接入。有标准回退数据的可选扩展使用回退并提示；不支持的 `extensionsRequired` 会拒绝加载。图片没有 PNG/JPEG 回退时明确报告错误。当前每个 GPU 场景最多 1024 个纹理视图；同一图像用于 sRGB 和线性数据时会占用不同视图/纹理。

BLEND 表示覆盖率透明；玻璃使用独立的 transmission/IOR/volume 路径。透射包含 Snell 折射、Fresnel 反射、全反射、粗糙微表面和 Beer–Lambert 吸收；封闭几何提供实际穿行厚度，厚度为零时按薄片处理。最多支持七层正确嵌套的实体介质；重叠且不嵌套的体积未完整处理。解析灯光穿过具有聚焦可能的实体玻璃时，由光子焦散通道计算照明；平行平板玻璃保留连续透射阴影，避免用稀疏光子替代窗户透光。薄片、自发光网格和环境的透射阴影仍采用直线近似。焦散在非透射接收表面按漫反射/镜面 BSDF 分别求值；光子镜面估计使用有限角向带宽，会适度展宽尖锐镜面焦散。Clearcoat、sheen、各向异性以及 OBJ/FBX 导入器仍是后续工作。环境照明目前为可调程序化天空，尚未提供 HDRI 文件导入。

多光源样例位于 `Samples/RainyCorner`，通过 Blender MCP 制作，包含 2,019,650 个实例化三角形、3,199 个网格实例、24 个导出材质（含渲染器默认项为 25）和 8 盏灯。瓶罐、包装、货架、五金及街道设备补充了真实几何细节。附 `.blend` / `.glb`、可复现脚本、Blender 参考图和实际 DXR 预览。

## 相机与线程

`CameraController` 用相对鼠标位移更新角度；按下事件只初始化拖动起点，解决原先绝对坐标重新映射造成的跳变。捕获丢失、失焦、重置时清理输入。WASD 由渲染时间步进驱动，斜向输入归一化。相机帧是值类型，锁内更新后同时交给光追和重投影，帧内不构造委托/集合。

导入层在后台解析并解码图片，产生共享 mesh/material/texture 数据及每个 scene 的实例列表。渲染线程上传候选 GPU 场景，构建成功后才发布选择项并完成异步请求。相机重置不重新加载文件或构建加速结构。GPU 资源通过队列 fence 保护销毁。

## 渲染与重建

主路径由 `SceneAsset` 提供场景数据，`DxrSceneBackend` / `SceneTrace.hlsl` 管理显式布局的索引几何、每网格 BLAS、节点 TLAS 实例、材质/灯光缓冲、原生 `GpuTexture` 和采样器描述符表。

主命中插值顶点属性，在世界空间使用逆转置法线；缺少法线时使用面法线，缺少切线时根据三角形 UV 构造切线基。纹理 LOD 使用世界 ray cone 到 UV 的面积换算，避免模型尺度改变贴图清晰度。

导入场景始终经过线性输出管线。带噪漫反射、镜面反射与无需降噪的照明分开保存，NRD 使用真实粗糙度、线性 view Z、相机运动矢量和各 lobe 的次级命中距离。概率 lobe 选择对应 NRD hit-distance reconstruction；天空/超出降噪范围的像素旁路，镜面信号不伪装成漫反射。

玻璃和镜面现在可使用主表面、平滑反射、透射三层信号，各自保存虚拟几何引导并经独立 NRD 历史降噪后合成。当前仅分离首个平滑分支，曲面折射的运动引导仍是近似；低 SPP 仍可能有噪点，未进行多帧运动验收。实现范围见 [RTXPT_REWRITE](RTXPT_REWRITE.md)。

Temporal/OptiX 配合 FSR/XeSS/DLSS SR 时，光滑玻璃（粗糙度 ≤0.05，无 BLEND 覆盖率）另有稳定路径：固定分层采样首界面的反射/透射/可选漫反射，实体平板或双窗片再分层采样第二个理想全透射界面；主导光学虚拟表面提供深度与运动，有厚度折射计入视深比例。确定性光学路径上的自发光、天空与确定性直射保留当前帧细节，在 AI 后合成。轻微粗糙薄片透射连续趋近直线极限；粗糙薄片仍是近似散射模型。新 `--glass-temporal` 以独立解析参考检查多帧闪烁、对比度、能量和相机平移。一个运动向量无法表达任意多层运动，曲面/强竞争分支仍有局限，详见 [超分玻璃路径](SUPER_RESOLUTION.md#glass-with-temporal--optix-and-conventional-sr)。

DLSSD 使用独立的 NGX feature 和评价入口，消费原始带噪线性辐射、漫反射/镜面反照率、单位世界法线/粗糙度、真实镜面射线距离、深度、运动与相机矩阵。启用时旁路 NRD/自定义滤波和单独的 DLSS SR。界面按能力查询启用选项，失败时显示具体 NGX 状态并回退常规管线。此路径只做编译和静态接线检查，按用户要求未运行，详见 [超分与光线重建](SUPER_RESOLUTION.md)。

导入场景默认使用发光功率分布与重投影局部反馈混合的选光概率，保留全局分布支撑；每次重新查询可见性，NEE 与 BSDF 命中发光面的 MIS 使用同一 PDF。旧 ReSTIR DI 路径保留在关闭自适应选光后的兼容模式。历史贡献只用于选光，不直接复用历史辐射。HDR 环境使用按亮度与立体角构建的 alias 表；参考模式关闭反馈选光和 firefly 过滤。实现与验证限制见 [RTXPT_REWRITE](RTXPT_REWRITE.md)。

有限太阳光盘的随机直射光进入漫反射/镜面降噪输入，避免随机半影绕过降噪。光盘按垂直入射照度归一化，改变尺寸不会同时增大能量。ReSTIR 缓存保留光盘采样坐标，焦散光子使用相同角分布。

`--sun-shadow` 隔离纯漫反射接收面与半平面遮挡物：0° 时过渡宽度为零；0.526° 时，1 米/8 米遮挡距离的 10%–90% 半影宽度为 10/82 像素；角直径加倍后为 162 像素。0.526°/20° 的无遮挡照度相对 0° 的最大误差为 2.7e-6/2.4e-4。inline ray query 与 `--legacy-trace` 的 DXR TraceRay 回退遍历均通过，同时验证带噪直射光没有写入 Unfiltered 旁路。HDRI 自带太阳仍使用环境采样，不受这个额外太阳的角直径控制。太阳角尺寸、稳定的 `1-cos(half_angle)` 与照度归一化可对照 [Cycles SunLight 实现](https://github.com/blender/blender/blob/main/intern/cycles/scene/light.cpp)。

连续相机运动保留可重投影历史；重置、场景/照明变化和长时间间隔清空历史。投影 FOV/near/far 同时传递给光追、深度、NRD 和 SR。SDK 失败会报告实际回退；PBR 可以继续运行原生分辨率的线性滤波管线。

## 验证入口

从仓库根目录构建应用；没有完整安装所声明 Windows SDK 时，本机验证使用以下覆盖参数：

```powershell
dotnet build DXRDemo/DXRDemo.csproj -c Release -p:Platform=x64 -p:WindowsSdkPackageVersion=10.0.22621.57 -p:WindowsPackageType=None
dotnet build diagnostics/integration/IntegrationProbe.csproj -c Release --configfile diagnostics/NuGet.Config
```

在 `diagnostics/integration` 目录运行实际 EXE（厂商 SDK provider discovery 依赖进程目录）：

```powershell
./bin/Release/net11.0-windows10.0.22621.0/IntegrationProbe.exe --scene
./bin/Release/net11.0-windows10.0.22621.0/IntegrationProbe.exe --lighting
./bin/Release/net11.0-windows10.0.22621.0/IntegrationProbe.exe --scene C:/Models/example.glb
./bin/Release/net11.0-windows10.0.22621.0/IntegrationProbe.exe --glass ../../Samples/RainyCorner/RainyCorner.glb
./bin/Release/net11.0-windows10.0.22621.0/IntegrationProbe.exe
./bin/Release/net11.0-windows10.0.22621.0/IntegrationProbe.exe --sr
```

`SceneProbe` 生成可重现的 glTF/GLB、3×3 贴图和重复实例样例。检查相机帧率独立性、模式连续性、重置、导入取消/失败、材质参数、灯光、alpha、纯金属信号、lobe 能量重组、模型尺度与 mip、真实 NRD dispatch 及可用 SR。太阳测试验证开关、角度、强度线性关系，以及双面遮挡片的 225 个可见阴影像素；隔离直接光时，NRD 与关闭降噪的输出最大误差为 0。D3D12 Error/Corruption 消息会使测试失败。截图和日志写入忽略的 `output/`。

`--glass` 对 2,888 个可见玻璃像素比较 512 SPP 参考与 2 SPP 输出：在线性辐射经 `x/(1+x)` 压缩后，RGB RMSE 从 0.351406 降至 0.131150（约 63%）。同时检查材质 ABI、volume 导入、静止相机引导稳定、IOR 改变影响折射结果及 D3D12 调试层。它不会创建或执行 DLSSD feature；误差降低也不等于多层玻璃和运动质量已经完美。

<a id="dxr-loading"></a>

## 2026-12-30　静态场景构建与 DXR 库复用

参考 Spectrum 的 `MachiDxrBackend.Geometry.cs` 与 `MachiDxrBackend.Compaction.cs`。导入时按最多 64 个资源、16 MiB 暂存分批提交。大于此上限的单个资源独占一次提交。BLAS 每批最多 64 个，共用按批内最大需求分配的一块 scratch，逐树插入 UAV 屏障。每批由缓存自己的队列 fence 保护，取消时关闭未提交的命令列表并释放候选。仍先取得静态场景租约再渲染，未改变宿主帧槽或呈现方式。

仅对不少于 65,536 个三角形的静态网格请求压实大小。构建退休后释放 scratch，再读取 GPU 返回的尺寸。至少节省 64 KiB 且 DXGI 本地预算可用才拷贝，每批最多再占 64 MiB，并预留 64 MiB 和显存预算的 1/32 中较大者。尺寸无效、预算不足或临时分配失败时保留原树。原树在拷贝 fence 完成后才释放，TLAS 随后使用最终地址构建。TLAS 构建完直接归还实例输入缓冲，后续静态帧不再使用该缓冲。

Intel Arc 140T，驱动 32.0.101.8991，混合版 x64 Release，D3D12 调试层开启。`--scene-build --require-compact` 创建 129 个网格，一个 131,072 三角形网格和 128 个双三角形网格。每组先预热一次，按正逆序轮换测量各 5 次。计时为 CPU 调用 `GpuSceneCache.Acquire` 的墙钟中位数，含灯表生成、上传、BLAS、TLAS 和 fence 等待，不含资源解析、DXC、驱动初始化、帧渲染或呈现。单项提交是同版构建器的批量上限设为 1。上传批次数包含混合版的 Cards 和灯组缓冲。

| 每批上限 | 压实预算 | 上传批次 | BLAS 批次 | Acquire 中位 ms | BLAS 原页数对应字节 | BLAS 最终页数对应字节 |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 0 | 10 | 129 | 165.9048 | 26869760 | 26869760 |
| 64 | 0 | 2 | 3 | 72.1925 | 26869760 | 26869760 |
| 64 | 1 B | 2 | 3 | 78.5841 | 26869760 | 26869760 |
| 64 | 64 MiB | 2 | 3 | 75.9011 | 26869760 | 13565952 |

页数按 64 KiB 向上对齐。单项暂存峰值为 10,551,296 B，批处理暂存峰值为 10,747,904 B，BLAS scratch 峰值均为 7,602,176 B。压实期间新旧树短暂共存，上表只体现 BLAS 常驻分配。生产预算实际压实一次，探针核对地址变化并从新 TLAS 追踪到大网格。另用 `--gpu-scene-cache` 检查租约共享、候选取消、错误纹理恢复、调整分辨率和释放后的再次初始化。两项 D3D12 Error/Corruption 均为 0。不同场景的加载收益与驱动相关。

### DXIL 库缓存

借鉴 Spectrum 的 `ShaderCompiler.cs`。普通 DXR 库使用 `%LOCALAPPDATA%\DXRDemo\DXIL-v1`。设置 `DXR_LIBRARY_CACHE=0` 可禁用。每次查找仍需可用的 DXC。键包含入口绝对路径、编译参数、DXC 预处理结果及 `dxc.exe`、`dxcompiler.dll`、`dxil.dll` 的内容摘要。首次编译继续使用原始 HLSL，成功后再次核对键才允许写入。损坏、截断、目录不可用或预处理不支持时仍可按原入口编译。计算着色器、图形阶段和需本地 SDK 的 SHaRC 变体旁路缓存。

内存 8 槽，磁盘 32 槽，每槽至多 2 MiB 代码。磁盘额外有每槽 64 字节的完整键与校验值，以及最多一个待替换临时文件。相同槽位碰撞按完整键判定未命中，写入时持有独占文件句柄并原子替换。缓存只保存 DXIL 和校验数据，不发布本地缓存文件。

同机 x64 Release，`--library-cache` 在隔离目录依次测量一次 `CompileLibrary`，冷编译、内存命中和独立新进程磁盘命中分别为 15242.2289、146.0623、176.3478 ms。三次均为 `SceneTrace.hlsl`、`lib_6_9`、内联遍历，结果 525912 B 且 SHA-256 一致。计时含预处理和哈希，不含进程启动、驱动状态对象创建、GPU 执行。此处为单次功能验收，未测稳态帧率。小型 `lib_6_5` 测试另覆盖嵌套头文件、不同目录、宏及编译期间变更、并发、槽碰撞、损坏和不可写目录、原始 DXC 错误。

## 性能与后续工作

加载时间包含后台解码、mip 生成、GPU 上传、BLAS/TLAS 构建和首次着色器/驱动编译；冷启动首次导入会更慢。静态场景不逐帧重建加速结构，帧资源和输出资源引用会复用。当前队列间仍采用保守同步，未宣称任意模型在任意 GPU 上达到固定 FPS。

后续优先项为压缩资产解码、HDRI 环境、纹理/显存预算、批量异步上传和 GPU 队列重叠；再扩展高级材质、动画和其他模型格式。ReSTIR 当前为有偏的实时复用版本，尚未实现光源树、ReSTIR GI/PT 或可见性偏差校正。

规范依据：[glTF 2.0](https://registry.khronos.org/glTF/specs/2.0/glTF-2.0.html)、[punctual lights](https://github.com/KhronosGroup/glTF/blob/main/extensions/2.0/Khronos/KHR_lights_punctual/README.md)、[SharpGLTF](https://github.com/vpenades/SharpGLTF)、[NRD](https://github.com/NVIDIA-RTX/NRD)。真实资产验证使用 [Khronos DamagedHelmet](https://github.com/KhronosGroup/glTF-Sample-Assets/tree/main/Models/DamagedHelmet)，下载文件仅保存在本地测试输出目录，许可证见原资产页面。
