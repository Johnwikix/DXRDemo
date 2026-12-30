# 可选的 SHaRC 辐射缓存

本项目借鉴 Spectrum 的 Machi 路径追踪器，使用 NVIDIA SHaRC 1.8.3 的公开 HLSL 接口。该功能默认关闭。在路径追踪后端初始化之前设置进程环境变量即可请求启用。应用与探针使用相同的开关。

```powershell
# 以本地已有的 Spectrum 仓库为例。只影响当前 PowerShell 及它随后启动的进程。
$env:DXR_SHARC_INCLUDE_DIR = (Resolve-Path ..\Spectrum\External\SHARC).Path
# 从仓库根目录运行。先按 README 构建主工程和集成探针。
$env:DXR_DXC_PATH = (Resolve-Path DXRDemo\bin\x64\Release\net11.0-windows10.0.22621.0\dxc.exe).Path
$probe = (Resolve-Path diagnostics\integration\bin\Release\net11.0-windows10.0.22621.0\IntegrationProbe.exe).Path
& $probe --sharc-active
$env:DXR_SHARC_INCLUDE_DIR = $null
& $probe --sharc-fallback
```

目录必须是可信的绝对路径，包含原版 `SharcCommon.h`、`SharcTypes.h`、`HashGridCommon.h`、`HashGridTypes.h`。初始化时按 LF 统一行尾，在内存中校验四个头的 SHA-256，避免缓存结构和 GPU 分配不符。本项目不下载、不复制、不分发这些文件。使用者需遵守随本机 SDK 提供的 NVIDIA RTX SDK 许可。设备要求为 DXR Tier 1.1、SM 6.6 及以上、64 位整数和原生 16 位着色器运算。DXC 在编译缓存变体时追加本地包含目录和 `-enable-16bit-types`。未指定目录、目录无效、设备能力不足、缓存着色器编译失败或相应 GPU 资源无法分配时走普通路径追踪。设备移除仍交由现有宿主处理。

## 路径、预算与限制

- 后端单独持有 1,048,576 个哈希项，键、累积和解析缓冲每项占 8、16、16 字节，共 40 MiB。另有 16 字节统计区。根参数 16–19 绑定 u27–u30，帧常量尾部额外一个 float4 传递更新步长、容量和统计开关。关闭时不分配缓存。
- 每帧先在每个屏幕分块内取一个独立扰动的路径样本。块边至少 6 像素，更新数上限为 320 × 180。更新路径最多处理 4 个顶点，并限制到原始反弹数减 1。每个顶点计入可见直接光和光子焦散，末顶点关闭与 BSDF 竞争的 MIS 权重。缓存跟踪粗糙表面的时空照明，最多累计 32 帧。更新、解析和主路径查询在同一条队列上按顺序执行，阶段间用 UAV 屏障隔开。GPU 追踪时间戳包含缓存维护。
- 仅在首跳为漫反射、第二个着色顶点为非透射、粗糙度 ≥ 0.5 且金属度 ≤ 0.2 时尝试复用。保留当前交点的 MIS 自发光，命中后以缓存辐射替代剩余照明。未命中沿用原有反弹上限。参考模式、两次及以下反弹、透明合成不使用缓存。场景切换、尺寸变化、灯光变化、镜头突变及其他不兼容历史均清空缓存。
- 这是近似估计。高频间接照明、薄壁、动态遮挡和镜头运动可能出现偏差。单帧样本与普通路径追踪不保证相同，更新和查询成本也可能高于节省的追踪成本。对照收敛结果或作像素级比较前清除环境变量，再重新启动对应进程。
- `--sharc-active` 要求设备确实使用缓存，在 192×108 双平面场景连续渲染 16 帧并读回主路径查询、命中次数。检查替换灯光与场景后的历史失效、零光源残留和参考模式。任何回退都会失败。`--sharc-fallback` 要求不分配、不更新缓存，且普通追踪结果非黑且有限。两个模式均检查 D3D12 Error/Corruption。

## 2026-12-30 验证

Intel Arc 140T GPU，x64 Release，NVIDIA SHaRC 1.8.3，`--sharc-active` 实际使用 SM 6.9 和内联遍历。192×108、1 SPP、4 次反弹，双平面静止 16 帧，`RGB sum=18523.144140437245`，`queries=229586, hits=8671, resets=1, updates=16`。环境变化、替换为无光场景、二跳旁路及参考模式均通过，D3D12 Error/Corruption 为 0。命中次数仅用于证明调用链，不能推断其他场景的命中率或收益。

两次独立运行 `--sharc-fallback`，一次清除 `DXR_SHARC_INCLUDE_DIR`，一次将其指向缺少 SDK 头的本地绝对目录。两次均实际进入普通 SM 6.9 内联路径，无缓存分配或更新。相同双平面场景渲染 2 帧均得到 `RGB sum=18488.323380678892`，D3D12 Error/Corruption 为 0。REBLUR 联合测试与高采样参考的误差见 [Bistro 对照](NRD.md#静态-bistro-的-reblur-与可选-sharc)。
