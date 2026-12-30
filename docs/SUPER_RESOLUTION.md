# Super resolution and ray reconstruction

## Implemented behavior

Settings offer Off, AMD FSR 3.1, Intel XeSS, NVIDIA DLSS SR and DLSS Ray Reconstruction, with a common
1–100% input-resolution control (50% initially). A fresh session requests
DLSS Ray Reconstruction. Off renders at native resolution. At 100%, a supported temporal algorithm operates
at native resolution for antialiasing. Unsupported algorithms are disabled in
the UI; programmatic requests and SDK failures report the fallback explicitly.
The GPU HUD shows the actual algorithm and input/output dimensions.

The scale is `max(1, floor(outputDimension * percent / 100))` on each axis.
Changes are applied by the render thread; the 1%-step slider is debounced for
200 ms. Preset K is requested for DLSS, matching Spectrum's default. No frame
generation is included. The optional vendor SDK bridge currently targets x64.

## 按需探测与回退

窗口采用 Spectrum `2c5be93` 的按需探测策略。原生分辨率启动不查询 FSR、XeSS 或 NGX。恢复保存的 SR 模式时只探测对应厂商。DLSS SR 和 RR 共用 NGX，首次一起探测，避免在有活动上下文时反复初始化和关闭 NGX。NRD 和 OptiX 仍独立判断。

激活设置窗口时，UI 只发送请求。渲染线程在下一个有效场景帧补齐尚未查询的能力并发布不可变状态，支持项随后在设置中启用。即使窗口在首帧前打开，请求也会保留。补齐和反复打开设置不会改变渲染尺寸、重建上下文或清空历史。查询结果归当前设备上的重建服务持有，重新创建服务时重新判断。直接创建的离屏探针默认保持全量查询。

新桥通过 `ReconstructionCapabilitiesMasked` 接收厂商位掩码，旧桥缺少这个入口时使用旧的全量查询。缺少原生桥时按原有机制回退，缺少 NRD 不影响可用的超分。2026-12-30 在 Intel Arc 140T（驱动 32.0.101.8991）x64 Release 上，`--sr-capabilities` 的启动、恢复 FSR、打开设置三个阶段已探测掩码依次为 `0x0`、`0x10`、`0x78`。替换成 `420643a` 的旧桥时为 `0x0`、`0x78`、`0x78`。两者最终可用掩码均为 `0x18`。无桥时 FSR 请求回到原生分辨率。此项只验证查询行为，没有测量启动时间。

## Frame contract

1. The production triangle tracer renders at the selected input size, using one
   Halton sample position per frame. SPP still controls independent lighting
   paths; it no longer changes the primary sample location within that SR frame.
2. A first-hit texture stores world position and ray distance, or sky direction.
   From it, the preparation shader produces conventional finite perspective
   depth (near 0.01, far 1000, vertical FOV `2*atan(0.5)`) and current-to-previous
   **unjittered input-pixel** motion. Sky motion accounts for camera rotation
   without false translation parallax. The opaque scene uses a zero reactive mask.
3. Denoising stays in linear Rec.709 floating point. At native resolution,
   stationary Temporal retains an uncapped per-pixel mean; it reads the identical
   history pixel when camera and raster footprint are unchanged. Moving native
   history is depth-rejected, clipped and bounded to 32 frames. A rejected pixel
   restarts at one sample.
   With temporal SR, Temporal and OptiX instead reproject **lighting divided by
   current reflectance**, not the already textured color. With a stationary PBR
   camera it averages lighting at the identical pixel across jitter, with no
   clipping, cap or recursive interpolation of rare bright samples. Camera motion
   reprojects lighting, with clipping and a 16-frame bound. Remodulation uses the current
   jittered reflectance; deterministic primary lighting and emission are added
   from the current frame. This preserves the subpixel detail the SR SDK needs,
   while accumulating transport noise. Smooth glass uses the dominant visible
   optical surface for depth and motion, including reflected virtual positions
   and a volume's apparent thickness. Its lighting can therefore retain history.
   Coverage transparency and unsupported rough transmission still reject it.
   OptiX receives the remodulated noisy contribution with current-frame guides;
   it no longer restarts its noisy input solely because SR jitter changed.
   The spatial AI output never enters the lighting history. Primary unfiltered
   detail, including deterministically split smooth-glass paths, is composed after
   AI, then the actual SR SDK runs once. This differs
   from both native progressive OptiX and DLSS Ray Reconstruction.
   These are floating-point means, not a claim of infinite numerical precision.
   Removing the fixed cap does not make heavy-tailed 1-SPP transport converge
   quickly: the actual Bistro sequence still needs substantially more than a few
   hundred frames for its residual path noise. NRD retains its own adaptive
   30-frame stationary / 8-frame moving histories;
   it is not an unlimited Monte Carlo reference accumulator. The default
   **NVIDIA NRD RELAX** mode and optional **NRD REBLUR** mode use the official
   SDK. Before vendor SR, both use primary SH signals with material demodulation, SG resolve and
   re-jittering. Native output may instead use [radiance signals](NRD.md#原生分辨率的非-sh-主表面降噪). Glass is composited after opaque denoising, using
   current-frame reprojection and traced cache misses; its closest-surface motion
   replaces background motion for SR. Traced fallback lighting has a separate
   glass history with an uncapped same-pixel running mean and 64-bit frame count.
   Every unjittered camera change resets it immediately; sampling jitter does
   not. Instance changes and explicit scene/lighting/settings resets also start
   fresh. Compensated updates retain small contributions in a long history,
   without neighborhood clipping or history resampling. Cached opaque detail
   stays in the current frame for SR; native output accumulates the complete
   glass radiance. The custom RELAX/A-trous implementation
   has been removed; see [NRD integration](NRD.md). None of these
   modes implements DLSS Ray Reconstruction. The separate DLSSD mode instead
   consumes the original noisy radiance and bypasses all conventional denoisers.
4. The real vendor SDK consumes FP16 linear color, R32 depth, RG16F motion and
   R8 reactive masks. Its FP16 output is then encoded to SDR gamma or Rec.2020/PQ.
   The GPU HUD and XAML controls remain at output resolution.

PBR ray-cone texture sampling applies `log2(inputResolution/outputResolution)`
as a mip bias with SR, including guide textures. This retains the native output
footprint instead of irreversibly removing texture detail at the low input size.
Off uses zero bias. The bias does not sharpen the reconstructed output. See the
vendor guidance on [mip selection](https://gpuopen.com/manuals/fidelityfx_sdk/techniques/super-resolution-upscaler/#mipmap-biasing)
and [jittered input / replacing TAA](https://www.intel.com/content/www/us/en/developer/articles/technical/xess-sr-developer-guide.html).

Ray-sampling offsets are the inverse of projection offsets supplied to the SDK.
The preparation shader removes jitter from motion and compensates previous
jitter when looking up denoiser history. History uses texel-center bilinear
sampling with per-tap depth rejection and weight renormalization. Rounding
`currentJitter - previousJitter` to a single history texel each frame can
accumulate a directional error even when the camera and motion vectors are
stationary; the subpixel position must survive the history lookup.
Camera dragging/zooming uses motion
reprojection. Explicit camera reset, model/settings discontinuities, size/mode
changes and long frame gaps reset history. HDR encoding happens after SR and
does not contaminate its linear history.

SR and the DXR ray tracer use the same D3D12 device. Queue completion
is required before SDK contexts, mapped constants or descriptor tables are
reused, and before the next queue reads shared output. SDK dispatch changes root
bindings, so encoding explicitly binds its own state again. A failed unsubmitted
command list is discarded before native fallback; a changed configuration can
retry initialization. Static descriptor tables are cleared when inputs are rebound,
so transitions between scenes and denoisers cannot retain released
resources in unused slots. OptiX composition has its own table to avoid overwriting
encoding descriptors before their command list executes. Resources and descriptors
are reused in steady state.
No whole-application zero-allocation or FPS claim is made.

## Glass with Temporal / OptiX and conventional SR

For transmission with roughness at most 0.05 and no BLEND coverage, the tracer
follows the dominant reflection/transmission closure to derive a virtual surface.
The choice includes diffuse and tinted transmission weights. Reflection folds
position about the interface; volume refraction also scales apparent depth.
Physical closest-glass metadata remains separate. A reactive value based on
competing closure energy (bounded to 0.08–0.45) limits trust in this single motion
vector instead of unconditionally disabling history. The approach follows the
[virtual-surface motivation described by NRD](https://github.com/NVIDIA-RTX/NRD),
but does not run NRD in this path. Reactive transparency guidance is documented
by [AMD](https://gpuopen.com/manuals/fidelityfx_sdk/techniques/super-resolution-upscaler/).

First-event reflection/transmission are stratified at every SPP; partially
transmitting materials also sample their diffuse closure. A second ideal full
transmission interface is stratified for a slab or another pane. This costs two
paths for a full thin sheet, three for partial transmission, and twice that when
the second interface is enabled; the extra work is restricted to glass pixels.
Weights preserve the original sampling probabilities. Emission, sky and existing
deterministic direct terms reached through these fully deterministic delta
prefixes bypass spatial AI and stochastic firefly clipping. Noisy soft-light and
indirect terms still enter the lighting history/denoiser. Rough thin-sheet
scattering now approaches straight transmission continuously as roughness
approaches zero, instead of reversing the tangential direction.

This is one dominant motion vector per pixel, not independent histories for every
optical layer. Curved refraction, competing moving reflections, more than two
interfaces, frosted glass and BLEND coverage can retain artifacts. Native
progressive accumulation, NRD's separate glass composition and DLSSD do not use
this SR-specific stabilization path.

`IntegrationProbe.exe --glass-temporal` checks actual FSR/XeSS/DLSS execution with
Temporal and OptiX: 48 stationary frames, eight camera translations, independent
analytic optical motion/depth, stripe contrast, temporal RMS and energy.
`--volume`, `--partial`, `--reflective`, `--rough`, `--layered`, `--hdr-detail` and
`--scale 67` / `--scale 100` exercise the corresponding cases. These controlled
fixtures isolate glass reconstruction; they are not a general noisy-scene or FPS
claim.

2026-10-25, RTX 5070 Ti / NVIDIA 617.14: all 54 actual SDK combinations passed
(seven 50% fixtures × three providers × two denoisers, plus thin glass at 67%
and 100%). At 50%, contrast ranges and maximum stationary linear RMS across
providers/denoisers were:

| Fixture | Retained stripe contrast | Maximum frame RMS |
| --- | ---: | ---: |
| Thin glass | 99.7–99.9% | 0.001133 |
| Closed slab | 99.4–99.9% | 0.001269 |
| Partial transmission | 99.3–100.4% | 0.002521 |
| Reflection-dominant | 99.5–99.7% | 0.001037 |
| Roughness 0.02 | 95.5–99.0% | 0.001500 |
| Two thin panes | 99.4–99.9% | 0.001004 |
| HDR closed slab | 92.9–99.3% | 0.007571 |

HDR RMS is normalized by its 101× source radiance. Maximum optical-motion error
was below 0.000173 input pixels; maximum moving-image error was 0.01582.
The original FSR thin-glass RMS was 0.144968 with Temporal and 0.026782 with
OptiX; both become 0.000034 in that same controlled fixture. Contrast above 100%
can result from SR ringing and does not mean added source detail.
The 36 GPU contracts for inline and `--legacy-trace` DXR traversal, native OptiX
isolation/convergence, native temporal means, clean/noisy SR detail and production
mip-footprint checks also passed. The actual application Bistro path rendered 64 frames each with
DLSS + OptiX and DLSS + Temporal at 67%, 1 SPP / 8 bounces, 1280×720 output;
both captures were inspected. Pure Temporal still shows substantial indirect
path noise there; the glass fixture's stability is not a whole-scene noise claim.

With SR and NRD both off, stochastic primary sampling remains. Temporal surfaces
are allocated when SR or NRD is active.
One loading frame is presented before cold shader/SDK initialization.

## Validation on Intel Arc 140T

Date: 2026-09-29; driver 32.0.101.8826. All checks below are offscreen; no new
application/UI automation, display-mode changes or monitor HDR validation was
performed for this feature.

- Native bridge and WinUI x64 Release build passed. The app retains its existing
  generated WinUIEx obsolete `Icon` warning.
- Actual capability mask `0x18`: FSR and XeSS available; DLSS unavailable.
- 80 actual SDK cases: FSR/XeSS × 67/50/100/33/37% × four denoiser modes × SDR/HDR.
  Every case requires the actual active algorithm to equal the requested one;
  fallback output does not count as SR success. RGB is nonempty and nonconstant.
- Odd resize (401×227 at 37%), return to the previous size, model changes,
  disabling SR, unavailable-DLSS fallback and rejected-configuration recovery.
- Both available SDKs executed with 16×9 input and 1600×900 output. This verifies
  dispatch and lifetime, not perceptual quality at extreme ratios.
- GPU readback checks depth against independent CPU view/projection matrices,
  verifies motion direction/magnitude, confirms changing jitter produces no
  static-camera motion, and confirms explicit reset discards old motion.
- FP16 linear output is finite; the D3D12 debug layer reports no Error/Corruption.
- A 96-frame stationary analytic-plane regression reads back the denoiser history
  before vendor SR. The old nearest-texel lookup failed with 0.968769 input-pixel
  error; bilinear reprojection reduces the maximum to 0.000477 pixels on both
  FSR and XeSS. This catches history drift that the zero-motion-vector check
  alone cannot detect. Separate cases cover depth edges, disocclusions and
  image borders. These are numeric checks, not a claim that stochastic path
  tracing noise disappears or a substitute for visual motion-quality testing.
- FSR/XeSS SDR snapshots were inspected. Motion quality, sustained performance,
  settings-window interaction and physical HDR output remain user/device checks.
  DLSS execution/quality tests are intentionally skipped on this Intel device.

Reproduce from `diagnostics/integration`:

```powershell
dotnet build IntegrationProbe.csproj -c Release --configfile ../NuGet.Config
./bin/Release/net11.0-windows10.0.22621.0/IntegrationProbe.exe --sr
./bin/Release/net11.0-windows10.0.22621.0/IntegrationProbe.exe
```

Use the EXE: FidelityFX provider discovery follows the native process executable
directory. Starting the DLL with `dotnet.exe` instead can produce
`FFX_API_RETURN_NO_PROVIDER`. Logs and image captures are under ignored
`diagnostics/integration/output/`. SDK versions, byte hashes and deployment rules
are in `External/Upscalers/README.md`.

## DLSS Ray Reconstruction (DLSSD)

The x64 native adapter now creates `NVSDK_NGX_Feature_RayReconstruction` through
`NGX_D3D12_CREATE_DLSSD_EXT` and evaluates it through `NGX_D3D12_EVALUATE_DLSSD_EXT`.
The pinned NVIDIA headers, release `nvngx_dlssd.dll`, restoration manifest and
SHA-256 verification are included in build/publish assets. This is a separate
feature from the existing DLSS SR context.

The glTF/GLB PBR tracer supplies raw linear radiance, linear diffuse albedo,
integrated specular reflectance (split-sum approximation), unit world normals
with linear roughness in alpha, hardware depth, input-pixel motion, jitter and
reset state. A separate mirror ray supplies world-space secondary specular hit
distance only while RR is active. The 240-byte C ABI also supplies world-to-view
and view-to-clip matrices. Resources and descriptor tables are reused; resize or
mode changes release the feature only after queue completion.

RR uses unified denoising and reconstruction. It receives no temporal, custom or
NRD prefilter and is not followed by a DLSS SR dispatch. The selected regular
denoiser is retained for switching back. Display exposure and encoding follow RR.
The NGX availability query gates the settings option. Unsupported devices,
feature-creation failures and evaluation failures report an explicit fallback
to conventional denoising plus DLSS SR when available,
otherwise native resolution. NGX errors are included in the status text.

<a id="rr-reflection-motion"></a>
### RR 镜面虚像运动

仅在 DLSSD 实际生效时，`PrepareRr` 可利用已有的理想镜面命中距离，向本项目固定 NGX 头中的 `pInMotionVectorsReflections` 提供独立运动矢量。静态几何的反射虚像位于入射线向前延长相同距离的位置。当前和上一相机均以无抖动投影计算其位置，输出上一帧减当前帧的输入像素位移。没有额外光线或计算派发。

仅使用粗糙度低于 0.35 的有效不透明命中。天空、覆盖变化、玻璃已有虚面、无效距离、当前或上一相机近远裁剪范围外的虚像沿用主运动。历史重置时写零。此近似适用于静态局部平面，不建模动态对象的运动及曲面反射的视差变化。

默认开启。可在进程启动前设置 `$env:DXR_RR_REFLECTION_MOTION = '0'` 关闭，清除变量后重启恢复。仅为 RR 按输入尺寸增加一张 `R16G16_FLOAT` 纹理，未计对齐为每像素 4 字节。使用已有描述符表，生成时为 UAV，提交给 NGX 前恢复为非像素着色器读状态，随尺寸资源一起释放。显存分配失败时跳过新增输入。

`ReconstructionExecuteDlssdV2` 在原有 240 字节帧结构之外接收可选纹理，保留旧入口。加载旧桥缺少新入口或厂商拒绝附加引导时，丢弃未提交的命令并重置历史，下帧用标准 DLSSD 重试。再次失败则沿用常规降级策略。

2026-12-30 在 Intel Arc 140T（驱动 32.0.101.8991）执行 `--rr-motion`。合成 17×11 输入的运动、静止、重置最大误差分别为 0.0019388199、0.0019388199、0 输入像素，D3D12 Error/Corruption 为 0。该探针验证 GPU 生成的运动与独立 CPU 投影吻合。此设备不能运行 NGX DLSSD，厂商模型效果、反遮挡与实际玻璃画质仍待 RTX 硬件验证。

To exercise it manually, open the packaged convenience store on a supported RTX
device and select “NVIDIA DLSS 光线重建（DLSSD）” under “超分辨率 / 光线重建”.
Check the status reports DLSSD active, rather than a fallback. It also supports
requesting 100% input resolution; actual SDK acceptance remains authoritative.

## Primary references

- [NVIDIA DLSS RR integration guide](https://github.com/NVIDIA-RTX/Streamline/blob/main/docs/ProgrammingGuideDLSS_RR.md)
- [NVIDIA DLSS SR integration guide](https://github.com/NVIDIA/DLSS/blob/374959484e79a640feaba44c93ac8cfb0a03f5b5/doc/DLSS_Programming_Guide_Release.pdf)
- [Intel XeSS SR input/resource contract](https://github.com/intel/xess/blob/de0fb9c1c510661c571164e1418ceca8101dab69/doc/xess_sr_developer_guide_english.md)
- [AMD FSR upscaling integration](https://gpuopen.com/manuals/fidelityfx_sdk/techniques/super-resolution-upscaler/)
