# Offline RTXPT validation

先构建主应用，再用 `dotnet build diagnostics/integration/IntegrationProbe.csproj -c Release --configfile diagnostics/NuGet.Config` 构建探针。设置 `DXR_DXC_PATH` 指向刚构建的主程序目录中的 dxc.exe，切到探针 exe 目录运行，以便加载 Agility。所有 GPU 模式均要求 D3D12 Error/Corruption 为零。

`--common-frame` 检查 LinearFrame 与 NativeTAA 的响应、遮挡失效和相机切换，对照 SDR/HDR 的 CPU 编码，并检查 DXR 上传、加速结构与相机复用、可用的实际 SR/RR、失败候选和尺寸变化。光栅专用探针在 `codex/dxr-raster` 分支维护。

`--rr-motion` 运行生产 `PrepareRr` 计算着色器，用独立的 CPU 镜面反射与投影检查 17×11 运动、静止和重置结果。覆盖视野、相机旋转平移、抖动、斜射线的深度裁剪和主运动回退。最大误差必须小于 0.002 输入像素，D3D12 Error/Corruption 必须为零。此项不需要 NVIDIA 硬件，不执行 NGX。参见 [反射运动](../../docs/SUPER_RESOLUTION.md#rr-reflection-motion)。

`--optical-queue` 需要 DXR Tier 1.1，检查 RR 原始追踪输入。合成玻璃场景使用 383×239、640×400 两种尺寸，1 SPP、6 次反弹，两种调度各预热 4 帧后取 17 帧追踪 GPU 时间戳中位数，并逐像素核对末帧六张浮点纹理与 D3D12 Error/Corruption。计时不含编译、AS、回读、重建及呈现。

`--scene-session` 是 2026-10-28 新增的无 GPU 事务回归：解析/上传失败、取消、旧解析与旧上传迟到、失败导入恢复目录选择、关闭与空闲帧复用；还检查多材质逻辑网格、同名同变换但不同节点的身份、重新导入的稳定性与未知身份回退。

`--scene-session-gpu` 用 64×48 原生帧执行真实 GPU 上传、非法候选失败恢复、导入目录提交及共享会话借用生命周期；要求 D3D12 Error/Corruption 为零。该模式固定关闭 SR/降噪以隔离场景事务，不代表厂商 SDK 或画质回归。

`--gpu-scene-cache` 验证一个共享设备上的公共 GPU 场景租约、按需 LOD0 BLAS/TLAS、两个真实 DXR 后端的独立可写描述符、交错渲染像素完全一致、缩放/消费者销毁隔离、取消/失败/放弃候选、缓存先关闭和最后租约释放。空闲项必须为 0；不同设备用 WARP 身份验证拒绝共享，不用 WARP 渲染。要求 D3D12 Error/Corruption 为零，不作性能或异步退休结论。

- `--scene-build` 使用 129 个网格，对照逐项提交、批量提交、压实预算不足和生产预算。每组预热一次，轮换正逆序测量各五次场景租用的 CPU 墙钟。输出暂存峰值、BLAS 原始和最终页数对应字节及 GPU 地址，验证最终 TLAS 能命中大网格。附加 `--require-compact` 会强制要求压实实际执行，预算不足或驱动未提供有效压实量时失败。
- `--library-cache` 在当前目录的 `output/` 下新建独立缓存，要求可用的随附 DXC 及 `lib_6_9` 支持。测试主库的冷编译、内存和跨进程磁盘命中，同时使用小型 `lib_6_5` 库覆盖失效、损坏、并发和错误传播。运行前清除 `DXR_LIBRARY_CACHE=0`。口径见[场景构建与 DXR 库复用](../../docs/SCENE_RENDERER.md#dxr-loading)。

`--scene-core` 执行 `--scene` 前半段现有的完整资源/材质/灯光断言（glTF/GLB、实例与 mip、MASK/BLEND、金属/自发光、点/聚光/方向光、太阳阴影、三种降噪及真实 NRD），末尾核对 debug queue。它不执行后半启动/导入/厂商模式检查，不能计作完整 `--scene` 通过；默认入口和阈值不变。

`--hud` 验证原生 GPU 诊断信息的字体/字符常量缓冲布局，逐像素对照已知字形，覆盖非四元素对齐的字符、跨文本行、1×/2× 尺寸、SDR/HDR 编码白值及生产 HUD 绘制；要求存在实际亮字形像素，且 D3D12 Error/Corruption 为零。它验证显示契约，不把 HUD 的 FPS 计数当作基准。

`IntegrationProbe.exe --offline` renders exactly one 256×144, 4-SPP frame with
256-pixel textures, no window, warmup, photon pass, denoiser or SR. It saves PNG,
RGBA32F and JSON to `output/rtxpt-offline`. `--cpu-only` checks assets, the authored
camera and light PDFs without creating a graphics device; add `--convergence`
or `--bistro` to select another packaged RTXPT model. Bistro includes its Shanghai Bund HDR environment. See [commands and limits](../../docs/RTXPT_REWRITE.md).

`--contracts` 在一次 10×4 派发中检查材质、介质优先级、HDR 与面光源 PDF、全反射、delta 波瓣、镜像与剔除、近镜面数值稳定性。新增四个像素将预计算灯表与完整命中材质对照，覆盖单面常量灯、双面贴图灯、镜像非均匀变换、混合和遮罩透明度。 `--environment`
accepts a Radiance `.hdr`; `--production` enables the real-time feature switches
without enabling photon passes. `--stable` checks three-plane recomposition;
`--nrd` additionally executes the three independent NRD contexts once, without
temporal warmup. These switches remain bounded single-frame commands. CPU checks
also exercise HDR decoding, alias-table normalization and glTF lighting metadata.

For single-frame 4K validation, use `--offline --bistro --production --dlss-4k`:
3840×2160 output, 1920×1080 input, 1 SPP, 10 bounces, 1024 texture limit,
three NRD contexts and DLSS Super Resolution. Exactly one traced frame and one
reconstruction execution, with no temporal warmup. The actual 4K encoded output
is checked and saved as `*-4k.png`. `--spp`, `--bounces`, `--texture-size`,
`--uncompressed`, `--reorder` and `--no-ser` provide explicit comparisons.
Use `--rr-4k` instead of `--dlss-4k` for DLSS Ray Reconstruction without NRD.
The normal path uses SM 6.9 inline traversal without reordering; `--reorder`
enables material-coherent SER, and `--legacy-trace` (`--no-ser` alias) selects the TraceRay fallback.

## REBLUR 主表面验证

- `--offline --production --reblur` 强制执行官方主表面 REBLUR SH，平滑玻璃继续走独立 RELAX。可加 `--motion --bistro --width 384 --height 216 --spp 1 --bounces 8 --texture-size 256`，检查运镜、主面和透射运动矢量、8/30 帧历史以及 D3D12 错误。
- `--temporal-scene --bistro --reblur --width 384 --height 216 --texture-size 256 --frames 32 --reference-frames 4 --reference-spp 16 --spp 1 --bounces 8 --reference-independent` 保存与独立 64 SPP 参考图的误差及后 16 帧的波动。用 `--nrd` 替换 `--reblur` 可在相同设置下测 RELAX。
- `--sr-capabilities` 检查原生分辨率零探测、打开设置前恢复 FSR、补齐厂商、重复激活、切回原生分辨率和新实例。要求实际 FSR 可用。用独立探针输出副本替换为仅有全量查询的旧 `DXRDemo.Reconstruction.dll` 时加 `--legacy-bridge`，独立副本完全缺少该桥时加 `--missing-bridge`。
- `--sr-capabilities --check-radiance` 额外验证原生 RELAX / REBLUR 信号选择、FSR 强制 SH 和历史重置，可结合 `--legacy-bridge` 检查非 SH 入口缺失时沿用 SH。设置 `$env:DXR_NRD_RADIANCE = '1'` 后，用 `--temporal-scene` 或 `--offline --motion` 配合 `--nrd` 或 `--reblur` 并加 `--require-nrd-radiance`，任何非 SH 回退均失败。静态探针 `metrics.json` 记录末 16 帧（不足 16 帧时为全部帧）重建 GPU 时间戳。
- `--reblur-quality` 复用 `--sr` 的 Convergence 512 SPP 独立参考、能量、运镜与重置断言，只运行 REBLUR 画质检查。任何回退均视为失败。`--sr` 也会检查切换两种 NRD 算法时的超分、尺寸和 HDR 组合。
- `--nrd-missing` 在不带 NRD.dll 的独立探针副本中验证两种 NRD 请求都能降级，且 FSR 仍实际运行。保留原始 SDK 文件。

## Temporal camera-motion validation

`--offline --motion` renders 64 deterministic frames: 16 stationary warmup, 16 orbit,
8 pan, 16 FOV changes and 8 stopped frames. It saves every display-resolution PNG
and `motion.json` under `output/rtxpt-motion`. The first orbit/pan/FOV frame is
checked against an independent CPU view-projection calculation for both primary
and stable-transmission motion; the maximum sampled error must be below 0.25
input pixels. Every frame also asserts the native NRD history length (8 while
the camera changes, 30 when stationary). `--motion-frames N` can shorten the
sequence to no fewer than 57 frames so every phase is still covered, and
`--motion-name LABEL` selects a separate `output/rtxpt-motion-LABEL` directory.

```powershell
# Native 4K input/output, primary NRD plus reflected/transmitted histories.
./bin/Release/net11.0-windows10.0.22621.0/IntegrationProbe.exe --offline --motion --bistro --production --nrd --width 3840 --height 2160 --spp 1 --bounces 10 --texture-size 1024

# 1920x1080 input -> 3840x2160 output, NRD plus DLSS SR and nonzero jitter.
./bin/Release/net11.0-windows10.0.22621.0/IntegrationProbe.exe --offline --motion --motion-name dlss-4k --bistro --production --dlss-4k --spp 1 --bounces 10
```

`--nrd-motion` is a separate noise-free 4K regression. It feeds a world-anchored
linear color field through the real NRD adapter for 32 frames of translation and
FOV changes, checks linear output RMSE below 0.01 and writes
`output/nrd-synthetic-motion`. `--width`, `--height` and `--frames` can reduce
its resource cost for iteration.

Agility is activated before device creation. JSON records the reported shader
model, actual SER setting, compressed texture count/bytes and GPU timestamps.
Both GPU stages run before CPU readbacks and validation; all reconstruction
pipeline creation occurs before the traced frame. GPU timestamps cover trace plus
reconstruction work, excluding asset load, shader compilation, CPU checks, PNG
encoding and presentation. They are not a sustained FPS measurement.

The older commands below run multiple frames and should not be used while gaming.

# Model / HDR / settings integration validation

`--sr-detail` measures texture contrast and linear error after 48 frames through
the actual FSR/XeSS/DLSS SDKs at 50% input, with None/Temporal/OptiX. `--noisy`
adds deterministic exponential Monte Carlo noise; `--emissive` tests current-frame
unfiltered detail. `--sparse` ensures rare bright paths retain their mean across
jitter, and `--impulse` rejects recursive spreading into adjacent pixels.
`--fsr-only` bounds iteration to one provider. JSON and PNG
artifacts are saved under `output/sr-detail[-noisy][-emissive]`.
`--sr-mips` independently compares actual production texture sampling at 50%
input with identical native-resolution rays. `--sr-bistro` captures 64 frames of
the actual application Bistro path at 1 SPP / 8 bounces, 67% input, 1280×720
output and the first available DLSS/XeSS/FSR provider. Add `--temporal` to compare
Temporal instead of OptiX; captures go to `output/sr-bistro`.

`IntegrationProbe.exe --glass-temporal` executes the actual FSR/XeSS/DLSS SDKs
with Temporal and OptiX on a 384×240 striped-background glass fixture, at 50%
input and 1 SPP. It measures 16 of 48 stationary frames and eight camera-motion
frames against independent optical depth, motion and radiance references.
Assertions cover contrast, frame RMS, optical motion/depth, moving detail,
energy, actual OptiX execution and D3D12 Error/Corruption messages. Add one of
`--volume` (closed 0.01-thick slab), `--partial` (60% transmission), `--reflective`
(reflection-dominant IOR), `--rough` (0.02 roughness) or `--layered` (two thin
sheets). `--hdr-detail` adds bright emission with production firefly clipping;
`--scale 67` / `--scale 100` check other input ratios. `--fsr-only` bounds
iteration. JSON/PNG results go to `output/glass-temporal[-variant][-hdr][-scale]`.
Opaque stripe reference classification, volume instance identity and analytic
moving-image checks keep the feedback independent of the reconstruction shader.
The partial-transmission energy check allows its additional foreground diffuse
contribution. These tests do not replace noisy-scene or curved-glass evaluation.

`IntegrationProbe.exe --optix` requires actual OptiX execution and checks noise
reduction against known radiance, an independent raw arithmetic mean, oblique
thin-glass background transmission, moving-camera motion vectors, camera/jitter
resets, resize, NRD transitions and an explicit unavailable adapter.
`--temporal-scene --optix`
captures actual Bistro checkpoints at 1/4/8/16/32/64/... frames and reports CUDA
inference time separately from the complete reconstruction GPU stage.
Use `--output <directory>` to avoid overwriting other ablation captures.

`IntegrationProbe.exe --native-glass-noise --volume` checks offscreen native-resolution
NRD and, when supported, actual DLSS Ray Reconstruction on a closed glass slab.
It checks stationary contrast and variation, analytic optical depth and motion,
moving stripe detail, energy and D3D12 Error/Corruption messages.
`IntegrationProbe.exe --glass-edge` checks unconstrained BSDF energy on a subpixel
boundary where the guide sees glass and some samples hit an opaque surface.

Known baseline failures on the current renderer: `--glass-sr` fails the rough
glass detail contrast assertion (0.02541), and `--lighting` fails the old ReSTIR
convergence assertion. Both reproduce with the pre-OptiX production shader files.
The targeted OptiX/thin-sheet transmission checks do not count these as passing.
`--sun-shadow` and `--sun-glass` are independent entry points.

`--sun-glass` isolates a directional sun shadow ray through the back of a thin
IOR=1.9 window at 48.5 degrees. It first reproduced zero transmittance from one
side versus 0.886646 when the same pane was flipped. The regression requires
facing-independent thin-sheet Fresnel and an opaque-sheet negative control.
Add `--legacy-trace` to exercise the fallback traversal.

`--sun-shadow` traces a diffuse receiver and a knife edge at 1 m and 8 m using
256 samples per pixel. It requires distance-dependent penumbrae for the default
0.526-degree solar diameter, double width when the diameter doubles, and hard
shadows at zero diameter. It also checks normalized unoccluded irradiance at
0.526 and 20 degrees, exact lobe recomposition, and that stochastic solar light
does not bypass denoising in Unfiltered. `output/sun-shadow/profiles.json` records
the measured radiance profiles. Add `--legacy-trace` for the fallback traversal.
`IntegrationProbe.exe --temporal-convergence` feeds deterministic noisy samples
through the production linear Temporal shader at native resolution. It checks
RMSE at 32 and 256 frames against both the known reference and an independent CPU
arithmetic mean, then verifies per-pixel counts and the two-sample mean immediately
after a depth discontinuity. It rejects fixed-frame-count noise floors, stationary
history clipping and global-frame-count reuse after history rejection. On the
RTX 5070 Ti, linear RMSE falls from 0.024807 to 0.008759 (CPU-mean RMSE
1.269e-6), and the post-disocclusion two-sample error is 1.376e-8.

`IntegrationProbe.exe --temporal-scene --bistro --width 1920 --height 1080 --frames 256 --reference-frames 16 --reference-spp 32 --spp 1 --bounces 8`
renders the actual Bistro camera with native Temporal accumulation and a production
512-SPP reference. Raw/checkpoint/reference PNGs and `metrics.json` are written to
`output/temporal-bistro-1920x1080`. Every pixel reaches 256 samples; late-frame RMS
falls from 0.024385 to 0.000819 and reference RMSE from 0.027784 (raw) to 0.009533
(Temporal). The production 512-SPP reference still contains heavy-tailed path noise,
so this is not evidence that 1-SPP Bistro becomes clean within a few hundred frames.
Add `--nrd` for the separate `output/temporal-bistro-1920x1080-nrd` comparison; it is
cleaner but more blurred and is not an unbiased reference. `--reference-independent`
selects the independent transport/subpixel sampler instead of the production sampler.

The temporal suite also checks a sparse first-frame impulse with an off-origin
stationary camera: subsequent black samples must never gain energy from adjacent
pixels through repeated reprojection. This failed before the same-pixel history
path (neighbor leakage 0.002126) and passes with zero leakage. A changed-jitter
case verifies that SR footprints still reproject. `--environment-sampling` tests
the production HDR sampler against an independent CPU spherical integral.
For scene ablations, `--output <directory>` separates runs and `--capture-linear`
exports RGBA float32 snapshots. The probe accepts `--no-emission`,
`--no-environment`, `--no-normal-maps`, `--uncompressed`, `--no-adaptive-lighting`,
`--no-caustics` and `--firefly-threshold <value>`.
See [OptiX investigation and remaining input noise](../../docs/OPTIX_DENOISING.md).

`IntegrationProbe.exe --glass-sr` checks the actual NRD/SR glass composition with
a fine stripe fixture: detail contrast, frame-to-frame RMS over the jitter
sequence, opaque/transparent guide separation, closest-glass motion, camera
translation/rotation/roll/FOV/projection resets, resumed accumulation and
resize, plus opaque transmission-map texels and metallic materials. A negative
control deliberately uses pane guides and must reproduce
blur. Each available FSR/XeSS/DLSS provider runs at 67% and 100%; unsupported
providers are explicitly skipped. Images are saved under `output/glass-sr/`.
`--glass ../../Samples/RainyCorner/RainyCorner.glb` separately checks non-unit IOR
and noise against a 512-SPP reference in the actual refractive scene. It also
measures frame-to-frame glass noise before/after resolve at native size and at
67% FSR/XeSS input size over 256 frames, checks continued convergence after the
old 64-frame limit, mapped brightness and history reset. GPU means are compared
with independent CPU averages; changing jitter must preserve counts at stable
glass instances. These regressions reject capped, clipped or reprojected means.
Current metrics and limitations are recorded in [NRD verification](../../docs/NRD.md).
Current denoiser choices are Off, Temporal, official NRD RELAX, OptiX and official NRD REBLUR.

`IntegrationProbe.exe --lighting` exercises ReSTIR DI and refractive photon caustics
with synthetic fixtures and the D3D12 debug layer. It checks many-light and emissive
area-light energy, history/camera cuts, lobe reconstruction, glass focusing, IOR=1,
light removal and resize. See [implementation and results](../../docs/RESTIR_CAUSTICS.md).
The `DXR_DXC_PATH` environment override is honored by all probe modes.

The lighting suite includes raw-radiance regressions for a wet floor behind
parallel glass (including mirrored/scaled and densely tessellated variants),
plus static photon reuse and light-change invalidation. These fail on the original
photon-blotch implementation; the glass-sphere caustic focusing fixture must
continue to pass.

`--lighting-scene baseline|no-restir|no-caustics|neither` captures the actual
Rainy Corner scene at a fixed camera, frame sequence, 640×400, 2 SPP and 10 bounces,
without a denoiser or SR. It saves exposure −2 SDR PPMs and linear RGBA32F buffers
under `output/lighting/scene/`. This is an attribution probe; it does not assert
that the image quality is acceptable.

`--lighting-scene nrd-fixed` and `--lighting-scene dlssd-fixed` execute the actual
requested reconstruction for 48 frames and save display PNGs alongside raw buffers.
They fail if NRD/DLSSD falls back. Run outside a restricted sandbox if vendor
capability initialization cannot access its driver/SDK cache.

The `--sr` option now exercises the real NRD/FSR/XeSS/DLSS adapters, temporal guides,
scale/denoiser/HDR transitions, a 512-SPP quality reference and fallback. NRD must
execute its official dispatches for its cases to pass. Run the built **IntegrationProbe.exe**
so the FidelityFX loader discovers providers beside the executable. The native
bridge builds automatically; `SkipReconstructionNativeBuild=true` reuses it.
Intel results and the DLSSD feasibility assessment are in
[`docs/SUPER_RESOLUTION.md`](../../docs/SUPER_RESOLUTION.md).
The new NRD contract and results are in [`docs/NRD.md`](../../docs/NRD.md).

The main window's **设置** button or **F1** opens settings. Closing settings hides
that window and keeps rendering. Closing the main window closes settings and
releases the renderer.

The GPU HUD is a compute pass writing a bitmap font into the frame UAV after
denoising. Text changes twice per second. There is no XAML frame counter. It shows
the backend, model, triangle count, SPP, bounce limit, denoiser, resolution and HDR
mode. RENDER counts completed render-loop frames; SUBMIT counts successful
`Present` calls, which is not the monitor's display rate. FRAME includes rendering,
denoising, synchronization, HUD and submission; it is not a GPU timestamp result.

## Run the verification probe

From this directory:

```powershell
dotnet build IntegrationProbe.csproj -c Release --configfile ../NuGet.Config
./bin/Release/net11.0-windows10.0.22621.0/IntegrationProbe.exe
```

Build DXR first so its bundled DXC exists. Model assets are copied into the probe's
output directory by MSBuild. `ui_settings.py MAIN_HWND SETTINGS_HWND MODEL DENOISER
HDR` drives actual lvt controls using a fresh UIA tree before each action.

Model attribution and terms are bundled with the assets in `SOURCES.md`.

## 可选 SHaRC 验证

设置 `DXR_SHARC_INCLUDE_DIR` 后，在上述 Bistro 的 `--temporal-scene --reblur --reference-independent` 完整命令末尾追加 `--require-sharc`，强制检验主路径复用。该模式要求实际启用 SDK、每帧更新、静止期间仅重置一次、主路径命中非零，且参考帧不得更新缓存。默认输出目录追加 `-sharc`，`metrics.json` 记录 `sharc` 对象。对照组清空环境变量并去掉 `--require-sharc`，保留其他参数。命中计数有额外原子操作，仅用于画质和功能验证。

`--sharc-active` 强制验证主路径的缓存命中和历史失效，`--sharc-fallback` 验证未配置 SDK 或给出错误目录时仍执行普通追踪。运行命令与硬件条件见 [SHaRC 辐射缓存](../../docs/SHARC.md)。
