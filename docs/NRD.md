# Official NVIDIA NRD integration

## 路径追踪的主表面降噪

在「设置 → 降噪」中，默认选项为 NRD 4.17.3 的 `RELAX_DIFFUSE_SPECULAR_SH`，也可选择 `REBLUR_DIFFUSE_SPECULAR_SH`。两者都使用项目固定的官方 DXIL 和完整的 `nrd::GetComputeDispatches` 序列。REBLUR 的空间滤波半径和收敛设置来自 Spectrum 的 `331c7d9`。默认沿用 DXRDemo 的 SH 信号，包括原生分辨率。切换算法或改变分辨率后，重建上下文并清空历史。静止时最多累积 30 帧，镜头运动时降至 8 帧。

SH 主表面以去调制的漫反射、镜面辐射及各自的亮度加权方向矩为输入。RELAX 使用世界空间次级命中距离。REBLUR 按 `ReblurHitDistanceParameters` 的 `(3, 0.1, 20)`、视图深度与粗糙度归一化距离，漫反射粗糙度取 1。未采样的分量保持零距离，交给 SDK 的 3×3 重建。打包与解包依据实际创建的上下文选择，避免把 REBLUR 的 YCoCg 信号作为 RELAX 的 RGB 读取。解包后共用 SG resolve、超分前的 re-jittering、材质还原及未过滤的照明合成。平滑玻璃反射和透射继续使用各自的 `RELAX_DIFFUSE` 历史。

REBLUR 创建失败时尝试 RELAX。若 REBLUR 录制失败，先放弃本帧未提交的命令，再用 RELAX 重建下一帧。NRD 缺失时改用时间累积，仍保留可用的厂商超分。DLSS 光线重建生效时旁路常规降噪。设置文件沿用版本 1 的索引 0–3，新增的索引 4 表示 REBLUR。诊断信息按实际生效的算法显示。

## 原生分辨率的非 SH 主表面降噪

按 Spectrum 的 `MachiDxrBackend.DirectionalNrd` 分流方式，启动进程前可显式设置 `$env:DXR_NRD_RADIANCE = '1'`。在未启用超分时，主表面改用官方 `RELAX_DIFFUSE_SPECULAR` 或 `REBLUR_DIFFUSE_SPECULAR`，状态中标明“非 SH”。用 `$env:DXR_NRD_RADIANCE = $null` 清除后重新启动即可恢复默认 SH。环境变量只在构建重建服务时读取。

这个模式仍分别降噪漫反射和镜面反射。RELAX 打包线性 RGB 与实际命中距离，REBLUR 打包 YCoCg 与归一化距离，按同一算法解包后重乘材质因子并加回未过滤的光照。省去重建端四张方向矩中间纹理和 SG resolve。路径追踪端仍共享原有 PBR 信号，玻璃反射、透射仍各有独立的 RELAX 上下文。任何实际生效的厂商超分（包括 100% 比例）都保留 SH 和 re-jittering，DLSSD 继续旁路 NRD。

非 SH 入口缺失或创建失败时先尝试同算法的 SH 版本。运行中非 SH 调度失败时，丢弃本帧未提交命令，下帧重新录制 SH 信号，避免混用布局。切换算法、分辨率或超分模式时重建所需资源并重置历史。若 NRD 整体不可用，沿用时间累积回退。

### 2026-12-30 原生分辨率信号对照

Intel Arc 140T（驱动 32.0.101.8991），纯 DXR 分支 `c50dd8a` 同一份 x64 Release 产物，固定 Bistro 视角。按表中顺序串行启动独立进程，均运行 `--temporal-scene --bistro --width 384 --height 216 --texture-size 256 --frames 32 --reference-frames 4 --reference-spp 16 --spp 1 --bounces 8 --reference-independent --capture-linear`，RELAX 加 `--nrd`，REBLUR 加 `--reblur`。仅非 SH 组设置 `DXR_NRD_RADIANCE=1` 并加 `--require-nrd-radiance`。关闭 SHaRC、超分与呈现。

前 16 帧预热，后 16 帧取逐帧重建 GPU 时间戳中位数，包含准备、NRD、玻璃和显示编码，排除追踪、加载、AS 构建、编译、回读与保存图片。RMS 衡量末 16 帧波动，RMSE 衡量末帧对独立 64 SPP 参考的误差。压缩 RGB 的计算方法与下文一致。

| 主面信号 | 重建 p50 (ms) | 原始 RMS | 降噪 RMS | 原始 RMSE | 降噪 RMSE |
|---|---:|---:|---:|---:|---:|
| RELAX SH | 2.667838541666667 | 0.02341184830187456 | 0.0005409356609412104 | 0.03369524372233058 | 0.02407645448759643 |
| RELAX 非 SH | 2.2003385416666665 | 0.023411369951093497 | 0.0006613519974395469 | 0.03369526327510757 | 0.02392590980467277 |
| REBLUR 非 SH | 2.352708333333333 | 0.023411377243103902 | 0.0009467648418527138 | 0.03369526458340511 | 0.023547131650888883 |
| REBLUR SH | 2.3753385416666664 | 0.02341138029080618 | 0.0008788137259149204 | 0.03369523553949976 | 0.023671635116252854 |

另用上轮交付版 `420643a` 相同参数独立运行 RELAX SH，原始 RMS 为 0.023411453010736178、降噪 RMS 为 0.000540863891991318、原始 RMSE 为 0.033695232814688385、降噪 RMSE 为 0.02407659012142331。新版默认 RELAX SH 两项降噪指标与之接近。旧版探针未保留相同的逐帧重建时间，不以静态时间跨版本比较。

这次测量中两种算法的非 SH 结果都更接近参考，但帧间波动更大。RELAX 的重建中位耗时下降，REBLUR 两组耗时接近，建议优先保留 SH 以减少波动。同算法下 SH 与非 SH 两组分别生成参考图，RELAX 有 18 个像素不同，REBLUR 有 8 个像素不同。本组期间另有项目构建，没有其他验证探针并发占用 GPU。仅为该机静态视角的单轮观测，不外推到全部场景、运动质量或持续帧率。

## 2026-12-30 路径追踪对照验证

Intel Arc 140T（驱动 32.0.101.8991），x64 Release，DXR 内联遍历，SM 6.9，未开启 SER、超分或呈现。除最后单列的 SHaRC 对照外，均未启用缓存。原版为 `525721e`。移植版在纯 DXR 分支 `d2392f2` 运行，测试覆盖两分支共享的路径追踪与 NRD 代码。静态和运镜测试共用同一份移植版产物，旧版单独构建。后续的 SHaRC 保护、设置迁移与 RR 队列预算调整不影响本组测试路径。光栅路径另行验证。两版 `--offline --contracts` 均通过 36 项 GPU 契约。以下命令在对应探针输出目录内运行，使用同版主应用的 DXC。

### 静态 Bistro

运行 `--temporal-scene --bistro --width 384 --height 216 --texture-size 256 --frames 32 --reference-frames 4 --reference-spp 16 --spp 1 --bounces 8 --reference-independent --capture-linear`，分别加 `--nrd` 或 `--reblur`。RMS 是末 16 帧的波动，RMSE 对比第 32 帧与独立采样的 64 SPP 参考，均在 `max(x,0)/(1+max(x,0))` 压缩后的 RGB 上计算，越小越好。

| 版本与主面算法 | 原始 RMS | 降噪 RMS | 原始 RMSE | 降噪 RMSE |
|---|---:|---:|---:|---:|
| 原版 RELAX | 0.023626969618688144 | 0.0005580153654639149 | 0.033590657572787695 | 0.024045282060365235 |
| 移植版 RELAX | 0.023411424849428444 | 0.0005411216486123435 | 0.03369521018117692 | 0.024077049087780824 |
| 移植版 REBLUR | 0.023411431823816255 | 0.0008788463173470495 | 0.03369521269181625 | 0.023671577080387935 |

在这组样本中，移植后 RELAX 的帧间波动比原版小，参考误差略高。换用 REBLUR 后，参考误差更低，帧间波动更大。两种主面算法均要求实际 NRD 调度，未报告 D3D12 Error 或 Corruption。各次独立参考重新生成，移植版 RELAX 与 REBLUR 的参考 PNG 分别有 18、17 个像素与原版不同，共 82,944 个像素。结果仅描述该视角和样本预算。

### Bistro 运镜

使用 `--offline --motion --bistro --production --nrd --width 384 --height 216 --spp 1 --bounces 8 --texture-size 256`。两版依次独立运行，同一 64 帧轨迹，前 16 帧预热，后 48 帧涵盖环绕、平移、视野调整与停止。GPU 时间戳覆盖追踪和重建（含 NRD 与显示编码），不含加载、AS 构建、着色器编译、回读、PNG 写入或 Present。合计取逐帧两段之和的中位数。误差检查主表面与透射虚面，另验证运动 8 帧、静止 30 帧历史。

| 版本 | 运动矢量最大采样误差（输入像素） | 追踪 p50 (ms) | 重建 p50 (ms) | 合计 p50 (ms) |
|---|---:|---:|---:|---:|
| 原版 RELAX | 0.01548004150390625 | 30.014505208333333 | 2.832369791666667 | 33.20833333333333 |
| 移植版 RELAX | 0.01548004150390625 | 25.069322916666668 | 2.865390625 | 27.944166666666668 |
| 复测，移植版 RELAX | 0.01548004150390625 | 22.52796875 | 2.8255729166666663 | 25.269140625 |
| 复测，原版 RELAX | 0.01548004150390625 | 29.454140625 | 2.7338802083333333 | 32.358125 |

首轮先跑原版，复测交换顺序，均使用各版本首轮的二进制文件。四次运行没有同时执行其他验证探针。两轮中移植版的追踪中位耗时都更低，重建中位耗时略高，逐帧合计的中位耗时更低。独立进程的功耗、频率和后台负载可能不同，不能据此推算持续帧率或把差异归因于某一项优化。运镜模式使用完整 NRD 信号，未触发 RR 光学队列。另用仅移植 REBLUR 的 `f8fc6ff` 执行相同运镜，将 `--nrd` 换成 `--reblur`，最大运动误差为 0.01548004150390625 输入像素。该机不支持实际 DLSS RR。

### 静态 Bistro 的 REBLUR 与可选 SHaRC

沿用上述静态参数、显卡和驱动。本组两次运行共用混合分支的 x64 Release 探针，调用 DXR 路径。生产代码为 `8d9453f`，叠加 `0aac6c2` 的计数检查，与 `09b89b0` 的探针源文件一致。先清空 `DXR_SHARC_INCLUDE_DIR` 运行 `--reblur`，再按照 [SHaRC 说明](SHARC.md) 指向本机 1.8.3 SDK，追加 `--require-sharc`。两次均保留 `--reference-independent`，使用独立参考，参考阶段不更新缓存。

| SHaRC | 原始 RMS | 降噪 RMS | 原始 RMSE | 降噪 RMSE |
|---|---:|---:|---:|---:|
| 关闭 | 0.02341135147768148 | 0.0008788258210829494 | 0.033695241269913315 | 0.02367162749649836 |
| 开启 | 0.02332443504048941 | 0.0008872544736304769 | 0.03354966197173671 | 0.02367260115574268 |

缓存组 32 帧更新 32 次、重置 1 次，主路径查询 414921 次、命中 101306 次。两份参考 PNG 有 12 个像素不同。本组开启缓存后，原始 RMS 和 RMSE 均较小，REBLUR 输出的两项数值均略大，未观察到降噪后画质改善。缓存组统计增加了 GPU 原子操作，因此此处只比较画质。

## 2026-11-22 NRD 提交与临时池

原生 NRD 桥复用固定 SRV/UAV 描述符，并在每次 dispatch 前批量提交资源屏障。平滑反射与透射两路在同一队列按顺序执行，共用临时纹理池和 PSO，各自保留历史、常量和描述符。托管端在绑定同一组输入期间复用重建所需的固定 PBR 描述符。

RTX 5070 Ti 上以 320×192 合成相机交错测量旧、新原生桥。4 轮各 40 帧，排除暖机后每版 128 帧，NRD 命令录制 CPU 耗时 p50 为 39.7 → 27.1 µs，p90 为 42.6 → 28.8 µs。40 帧完整浮点读回的 SHA-256 逐帧一致。1920×1080 的双光学上下文显存从 181.750 降至 145.8125 MiB，销毁后两版都回到测量前基线；已暖机的创建耗时 p50 为 15.53 → 13.74 ms。

## 低粗糙闭合玻璃与运动（2026-11-19）

NRD 和 DLSS Ray Reconstruction 对近镜面玻璃显式分别抽样首层反射、透射，部分透射时还取漫反射。闭合玻璃背面需要分层时，仅在透射分支增配样本。NRD 的虚表面深度考虑折射造成的视深缩放，RR 使用主要光路的虚表面深度与运动。仅精确 delta 光路上的当前帧发光/稳定直射可以绕过 NRD；粗糙玻璃仍采用 GGX 散射并过滤随机间接光。RainyCorner 的 0.06 粗糙玻璃启用分层采样，NRD 保留其实际界面主层引导。

新增 `IntegrationProbe.exe --native-glass-noise --volume`，在合成闭合玻璃和条纹背景上检查原生 NRD，以及受支持硬件上的实际 RR。RTX 5070 Ti 的 384×240、1 SPP 固定用例中，NRD 条纹对比由 0.01467 恢复至 0.99895，移动误差由 0.15969 降至 0.000294。RR 移动误差由 0.03392 降至 0.002674，采样点的光学运动向量误差由 0.54653 降至 0.000344 输入像素。

首命中必须与引导的实例、材质及透射类别一致才进行分层。子像素或 Alpha 命中相邻表面时抽样完整 BSDF。边界探针 `--glass-edge` 中，分层时误套玻璃权重的亮度为普通抽样的 48.75%，修正后为 100.42%。

同一设备的 RainyCorner 640×400、2 SPP、10 次反弹序列中，排除玻璃轮廓并用同一组虚面运动向量配准后的静止/移动线性亮度 RMS，NRD 从 0.009422/0.213693 降至 0.008720/0.164634，RR 从 0.019119/0.117960 降至 0.014840/0.092791。采样 16 个静止帧和 8 个移动帧。路径追踪与重建合计的 GPU 时间戳中位数，NRD 从 1.58 ms 增至 1.91 ms，RR 从 1.79 ms 增至 2.46 ms。此口径覆盖离屏计算，运动残差仍包含真实的反射变化。

## 多层玻璃与光学引导（2026-11-20）

低粗糙玻璃的透射链最多显式分层四个界面。每层分别估计 Fresnel 反射与透射，积分权重传给尚未分裂的路径。保留实际 GGX 方向、折射和介质吸收。解析权重的短光学分支不经过俄罗斯轮盘。薄片散射展宽在输入像素内时，首见发光和确定性直射走细节信号，随机间接光仍由 NRD 处理。

RR 的虚表面使用同一光路的材质、法线、粗糙度和反射距离。透过玻璃看向天空时提供有效法线，普通几何沿用原先的表面引导。深度和运动仍取主导光路。

RTX 5070 Ti 使用 `IntegrationProbe.exe --native-glass-noise --stacked --scale 67` 离屏对照。384×240 输出、1 SPP、48 帧静止序列及连续平移，RR 输入比例 67%。附加 `--rough` 复测粗糙薄片。合成四层薄片后，平滑玻璃的 NRD 条纹对比由 0.003170 提升到 0.990934，运动误差由 0.149771 降到 0.001348。RR 静止 RMS 由 0.002045 降到 0.000960，运动误差由 0.006713 降到 0.003944。粗糙度 0.02 的四层薄片，NRD 对比为 0.986994，静止 RMS 为 0.012923，运动误差为 0.014978。RR 对应为 0.997766、0.001225 和 0.003599。

RainyCorner 使用 640×400、2 SPP、10 次反弹和原生尺寸 RR。按可见透射表面重投影，移动时售货机窗区最差帧的色调映射亮度 P99 残差由 0.10830 降到 0.10113，偏差大于 0.08 的异常像素峰值由 2 升至 3。

留在主 NRD 层的低粗糙全透玻璃在原有轨迹预算内从像素内采样相机位置。各条路径继续追踪实际 GGX、折射和遮挡，中心射线继续提供深度、运动和材质引导。样本打到相邻几何或 Alpha 覆盖时使用完整 BSDF。此路径修正本机尺寸下移动相机经过细灯带时的几何覆盖跳变。

同一 GPU 的 RainyCorner 柜机及前窗近景使用 640×400、主要场景采样 2 SPP、10 次反弹、24 个静止和 16 个连续水平旋转帧。用独立的光学运动矢量重投影并排除玻璃轮廓，售货机窗区最差移动帧色调映射亮度 P99 残差从 0.32847 降至 0.13435，邻域仍无法匹配且残差大于 0.08 的像素峰值由 29 降至 5，最大连通斑块由 7 降至 3。全玻璃 P99 从 0.03265 降至 0.02912。固定相机姿态的 256 SPP 线性参考中，售货机玻璃亮度均值为 0.65224，NRD 从 0.39670 提升至 0.50929，RMSE 从 1.49890 降至 0.92529。同一序列的静止柜机 P99 为 0.02136 → 0.02807，全玻璃为 0.01049 → 0.01066。最终 Release 附带着色器复测中，追踪加重建的离屏 GPU 时间中位数为 3.7862 → 4.1374 ms，P95 为 4.8696 → 5.1286 ms。仍有残差，未执行实际显示验收。

## Camera-motion history (2026-10-24)

The native ABI now carries both current and previous unjittered projection matrices.
Previously `viewToClipMatrixPrev` incorrectly reused the current projection; the
main and stable-plane motion shaders likewise projected the previous camera with
the current FOV. Stable-plane motion now follows the same contract as primary
motion: project the virtual surface through both unjittered cameras and subtract
current from previous, without adding pixel-center or previous-jitter offsets.
The C# and C++ frame layouts are both checked at 384 bytes.

RELAX uses 8 accumulated frames while the unjittered camera changes and restores
30 frames when it stops. This applies to primary, reflected and transmitted NRD
contexts; fast-history limits remain below the selected main-history limit. The
shorter moving history limits visible lag at 1 SPP without reducing stationary
accumulation. It is separate from the projection fix and from explicit cuts,
which still use `CLEAR_AND_RESTART`.

`--offline --motion` covers native 4K NRD and 1080p→4K NRD+DLSS with a fixed
warmup/orbit/pan/FOV/stop trajectory. It writes every frame and checks motion
vectors against independent CPU matrices, NRD activity, history-length changes
and D3D12 errors. `--nrd-motion` adds a noise-free world-anchored 4K signal so
reprojection correctness can be distinguished from low-SPP temporal response.
See [offline probe commands](../diagnostics/integration/README.md).
On the RTX 5070 Ti, the 64-frame native 4K run reports 0.1251 pixels maximum
sampled motion error, and the NRD+DLSS run reports 0.0628 pixels at its 1080p
input resolution. The corrected noise-free 4K sequence's maximum linear RMSE is
0.00204. Native readback confirms 8-frame histories during motion and restoration
of 30-frame accumulation after the camera stops.

## PBR glass and upscaling (2026-09-30)

The old integration denoised glass transmission as a specular lobe using the
glass pane's depth, normal and motion. That mixes unrelated surfaces behind
the pane and discards detail needed by temporal upscalers. Its fully reactive
glass mask also prevented useful SR history accumulation.

The corrected sequence follows the NRD README and its transparent sample:

1. Trace the primary **opaque** surface, skipping transmitting geometry only on
   the primary ray. Secondary transport, transparent shadows and caustics still
   use the actual materials. NRD guides describe the opaque surface being denoised.
2. Separate diffuse/specular irradiance and apply `NRD_MaterialFactors` to both
   lobes. Accumulate luminance-weighted moments from the actual light/first-bounce
   directions, pack with `RELAX_FrontEnd_PackSh`, and execute all official SH
   dispatches. Specular hit distances use the official averaging helpers.
3. Unpack the SG output, resolve diffuse/specular against the current normal,
   view and roughness, and apply `NRD_SG_ReJitter` when SR is active. Neighbor
   accesses clamp to the render rectangle. Restore the same material factors,
   then add unfiltered primary direct light and emission.
4. Compose glass **after** NRD. Trace one reflection and one refraction path per
   sample at fully transmitting primary surfaces. Look up lighting in the
   completed current opaque frame with bilinear reprojection and position,
   normal and outgoing-direction rejection. Cache misses continue the real
   path tracer, including absorption and nested media. No SHARC cache is used.
5. Resolve glass history explicitly. With SR, accumulate only lighting that did
   not come from the denoised opaque cache; cached, re-jittered detail stays in the
   current frame. At native resolution, accumulate the complete glass radiance.
   A stationary camera uses a same-pixel running mean with no history-length cap,
   bilinear history resampling or neighborhood clipping. Each frame receives
   weight `1 / frameCount`; two integer words retain the exact 64-bit count and
   compensated FP32 updates preserve small late contributions. Any change to the
   unjittered camera position, basis, FOV or clipping planes resets glass on that
   frame. SR sampling jitter does not reset it. A pixel that changes glass instance
   also starts fresh. Lighting/scene changes, sample/bounce changes and size/mode
   transitions retain the existing explicit reset.
6. Keep opaque depth for SR, but patch motion to the closest glass layer, as in
   the NRD transparent sample. Motion remains current-to-previous and unjittered.
   Glass uses a 0.1 reactive value so stable detail can retain temporal history.

NRD and SR have the same logical input/render resolution. SG resolve runs there
before the vendor upscaler; it does not claim to create display-resolution guides.
The first glass composition revision omitted the history for traced cache misses,
which left low-SPP reflection/refraction noise visible. The glass resolve now
stabilizes that contribution independently of the opaque NRD history. The later
64/8-frame capped revision still had a noise floor: resampling and clipping the
mean every frame prevented progressive convergence. The current accumulator
keeps the stationary mean intact and discards it immediately when the camera
changes. Curved/
refractive glass still follows the actual optical path;
the closest-glass motion is a heuristic rather than exact refractive scene flow.

Opaque and transparent guides are separate textures. The transparent guide stores
the closest glass position with `w = -(rayDistance + 1)`; sky remains `w = -1`.
Glass history stores a linear mean, integer frame count and FP32 compensation
with instance identity. It cannot reuse another pane's history merely because
the panes share a material. Reset prevents old lighting from surviving. Replacing
the old position/normal histories uses the same total texture bytes per pixel;
the render loop does not allocate managed buffers.
Queues finish before borrowed textures/descriptors are reused. Cache SRVs are
cleared after the glass fence, and linear denoised color remains a non-pixel SRV
after execution, including the glass output.

Old saved denoiser indices 2 (custom RELAX) and 3 (NRD) both migrate to the current
NRD selection. Off and Temporal keep their saved meanings. DLSSD continues to
consume raw noisy PBR radiance and uses its existing guides, independently of
this NRD glass composition path.

## Data and resource contract

- Each frame uses one primary sample location for all SPP, with independent
  cosine-weighted diffuse continuation paths. A separate FP32 guide stores
  world-space normal and linear roughness 1, packed exactly as encoding 4.
- In NRD mode raw alpha contains the average **first diffuse bounce hit distance**
  in world units. A miss is 65504. It excludes the camera-to-primary distance and
  any PDF weighting. A one-bounce/direct-light-only render still traces the guide
  ray. The old encoded primary distance remains unchanged outside NRD mode.
- Before NRD, the shader removes the primary material albedo from linear color
  and uses the matching official `RELAX_FrontEnd_PackRadianceAndHitDist` helper.
  Current mesh/ground albedos are the tracer's constants. Future materials must
  extend the guide contract instead of retaining these fixed values.
- `IN_VIEWZ` is signed linear view depth matching the right-handed camera, not
  the normalized perspective depth sent to SR. Sky uses -1,000,000 and stays
  outside the 1,000-unit denoising range. Composition restores sky/out-of-range
  pixels directly from the tracer because NRD does not write them.
- Motion is current-to-previous, without jitter, scaled from input pixels into
  UVs for NRD. Non-jittered current/previous view matrices and projection are
  supplied in NRD's column-major convention. NRD receives ray sample jitter;
  vendor SR SDKs continue to receive inverse projection jitter.
- NRD output is unpacked with the official helper and multiplied by the same
  primary albedo. It then enters FSR/XeSS/DLSS, or the HDR/SDR encoder when SR is
  off. The custom temporal reference is bypassed when NRD is active.
- NRD works independently of SR. At native resolution this path uses unjittered
  pixel centers; NRD itself is a denoiser, not an added TAA pass. Vendor SR at
  100% can provide temporal antialiasing where supported.
- The native adapter creates the SDK-declared permanent/transient pools, exact
  per-pipeline root signatures, sampler states and descriptor tables. Constants
  and resources are reused, with SRV/UAV transitions and UAV ordering barriers
  for every dispatch. Imported textures enter and leave as non-pixel SRVs.
  Existing queue fences protect reuse and disposal. Reset uses the official
  `CLEAR_AND_RESTART`; resize/mode changes rebuild the size-dependent instance.

## Current glass and pipeline verification on Intel Arc 140T (2026-09-30)

`IntegrationProbe.exe --glass-sr` uses a unit-IOR glass slab in front of fine
emissive stripes (linear values 1.0 and 0.65). This isolates filtering from optical
distortion. Contrast is normalized to the glass-free reference; temporal RMS is
measured in linear red-channel units over the last 12 of 48 stationary frames,
on stripe interiors. It deliberately also runs the incorrect pane-guide path as
a negative control, which reproduces the loss of detail.

| Pipeline | Normalized contrast | Frame RMS |
|---|---:|---:|
| Incorrect pane guides, NRD | 0.02734 | — |
| Corrected NRD, native 100% | 0.99980 | 0.00071 |
| Corrected NRD + FSR 67% | 0.99790 | 0.00092 |
| Corrected NRD + FSR 100% | 1.00296 | 0.00121 |
| Corrected NRD + XeSS 67% | 0.99250 | 0.00561 |
| Corrected NRD + XeSS 100% | 0.99391 | 0.00534 |

- All positive glass cases execute 13 official NRD dispatches. Guide readback
  verifies opaque depth and closest-glass motion separately; independent camera
  projection checks unjittered motion. Translation (including a tiny change),
  rotation, roll, FOV and clipping-plane changes all reset glass on the first
  changed frame; stationary frames resume accumulation. SR jitter preserves the
  count. Explicit history reset and SR resize also pass,
  with no D3D12 Error/Corruption messages. A split transmission texture checks
  that opaque texels remain in the NRD guides; metallic non-transmitting areas
  are also retained. That check fails before the material-aware primary query.
- `--glass ../../Samples/RainyCorner/RainyCorner.glb` checks the actual refractive
  scene against an independently sampled 512-SPP reference. Across 2,991 glass
  pixels, RGB RMSE after `c / (1 + c)` compression is **0.217002** for raw 2 SPP
  and **0.076389** for the composed NRD result after 256 frames (previously
  **0.083975** with capped glass history and **0.100277** without it).
  Non-unit IOR changes refraction;
  transmission/volume import and stable primary guides pass.
- The actual-scene noise regression compares frames 33–48 and 241–256, after
  the same `c / (1 + c)` RGB mapping. At native 320×240, across 2,991 glass pixels,
  resolved temporal RMS continues falling from **0.005891** to **0.001617**;
  late single-frame raw RMS is **0.051466**, with mapped mean ratio **1.05396**.
  Every tested glass pixel reaches 256 accumulated frames. Against an independent
  CPU average of the raw glass compositions, maximum linear mean error is
  **7.963e-8**. Counts and this arithmetic-mean check fail with the old capped,
  clipped or repeatedly reprojected history.
- FSR and XeSS at 67% both continue reducing fallback-history RMS from
  **0.010725** at 48 frames to **0.005235** at 256. Across 878 pixels with an
  unchanged glass instance, counts reach 256 despite changing SR jitter;
  maximum error against the CPU fallback mean is **3.983e-8**. The complete
  input-space color, which retains current jittered cache detail, has late RMS
  **0.051422** versus raw **0.067169** over 897 glass-interior pixels; mapped mean
  ratio is **1.04996**. These figures are before vendor SR at 214×160 input,
  not display-space noise. Reset matches the current raw glass composition.
- `--scene`, `--sr` and `--lighting` pass: transactional scene loading, packaged
  startup, camera/reset, hard shadows, ReSTIR and photon caustics, plus 60
  FSR/XeSS × five-scale × three-denoiser × SDR/HDR combinations. Odd dimensions,
  tiny input execution, history/disocclusion checks and mode transitions pass.
- With only the probe's NRD.dll temporarily renamed, `--nrd-missing` reports
  **Temporal** fallback and FSR still executes. The DLL was restored afterward.
- Native bridge, integration probe and WinUI Release builds pass. WinUI retains
  its existing generated WinUIEx obsolete `Icon` warning.
- DLSS SR and DLSSD execution were not tested on this Intel adapter. These are
  regression fixtures, not a general glass-quality or performance benchmark.

Run the probe from `diagnostics/integration`; captures and logs are in its ignored
`output/` directory. `--glass-sr` captures are under `output/glass-sr/`, while the
actual scene's raw, NRD and reference images are under `output/scenes/`.

Settings also use a **1–100% slider**, step 1%, for SR scale. The value is shown
beside it; arrow/PageUp/PageDown input is supported. Changes are applied after
200 ms without further input. SR Off keeps native size and disables the slider.

## Sources and build provenance

- [NRD upscaling, PSR, material demodulation and resolution guidance](https://github.com/NVIDIA-RTX/NRD#interaction-with-upscaling-dlssfsrxesstaau)
- [Official transparent composition sample](https://github.com/NVIDIA-RTX/NRD-Sample/blob/simplex/Shaders/TraceTransparent.cs.hlsl)
- [Pinned official NRD guide](https://github.com/NVIDIA-RTX/NRD/blob/792eff196afdd350fd9c3f862119017ccb438a0e/README.md)
- [Pinned resource/API contract](https://github.com/NVIDIA-RTX/NRD/blob/792eff196afdd350fd9c3f862119017ccb438a0e/Include/NRDDescs.h)
- [Camera/settings contract](https://github.com/NVIDIA-RTX/NRD/blob/792eff196afdd350fd9c3f862119017ccb438a0e/Include/NRDSettings.h)
- [Rebuild and checksum instructions](../External/NRD/README.md)


## 2026-10-30：光栅一跳 GI 的独立 RELAX 上下文

光栅硬件 GI 现在默认使用固定 **NRD 4.17.3 / RELAX_DIFFUSE_SPECULAR**（非 SH），由 `RasterHardwareDenoiser` 持有独立上下文。它复用现有 `NativeNrd` 与原生 `GetComputeDispatches` 执行器，不借用路径追踪/稳定面的历史，也不升级或重建厂商 SDK。选择普通 radiance 模式是因为当前一跳管线直接输出双 lobe 辐亮度，尚未提供 SH 方向矩；不把普通 RGB 强行声明为 SH。未来的 SG resolve/re-jitter 可以另行按输入契约接入。

流程为 `opaque GBuffer → 硬件 GI 双信号 → 材质去调制/官方打包/opaque guides → 官方 RELAX 全 dispatch → 材质还原 → 加回直接光与 emission → 前向透明 → 公共 TAA/SR/显示`。公共 TAA 仍负责抗锯齿；NRD 有效时跳过此前 5×5 双边 GI resolve，避免两套空间过滤叠加。

- Diffuse 保存原 E/π 估计，再按当前 diffuse 因子还原为出射光后用 `NRD_MaterialFactors` 去调制；specular 为 BRDF/PDF 加权的出射光，除以匹配的 specular 因子。两者使用 `RELAX_FrontEnd_PackRadianceAndHitDist` 打包，输出经 `RELAX_BackEnd_UnpackRadiance` 解包并乘回同一因子；禁止对最终合成颜色直接模糊。
- 双信号 alpha 已从占位常数 1 改为真实首个次级 hit distance（世界单位，无 PDF 权重、不含相机距离）；miss 为 65504，几何法线拒绝或无有效镜面方向时为 0。面积光与环境 NEE 的方向不冒充 hit-distance 采样方向；现阶段使用对应余弦/VNDF 样本作距离 guide。SDK 的 AREA_3X3 重建处理无有效方向的像素。
- Guides 来自 opaque GBuffer：官方 normal/roughness 打包、右手系负线性 viewZ（sky=-1000000 或更远）、当前→上一帧的输入像素 motion（无 jitter）。NRD 原生桥缩放为 UV；current/previous 的 view 与 projection 独立提交，NRD 使用当前/上一 ray jitter。前向玻璃尚未覆盖这些 guides。
- 场景/灯光/camera cut/配置显式 reset 清历史；尺寸变化重建上下文。静止历史 30 帧、相机变化 8 帧，继续复用原生设置策略。所有命令录制在 RasterBackend 当前列表上，沿原同步 fence 保护 SDK 池、描述符、导入纹理与销毁；不添加新队列或逐 pass CPU 等待。
- 输入/输出纹理进出 NRD 均为 NonPixelShaderResource，转换/打包阶段显式配对 UAV barrier。C++/C# `NativeNrd.Frame` 仍为 384 字节，新增导出 `NrdCreateRadiance` 不改变原 `NrdCreate` 与 `NrdCreatePbr` 的算法选择。
- NRD DLL 缺失、架构/入口不匹配或初始化失败时，硬件 GI 使用现有双边过滤+公共 TAA/SR 回退；HUD 与共享 ReconstructionStatus 报告实际 NRD 状态及原因。状态快照仅在变化时创建。`--require-nrd` 与 `--raster-nrd` 必须有真实 SDK dispatch，回退即失败。
- SDK 池之外，NRD 适配器拥有 48 bytes/pixel 的打包/normal/viewZ/motion/双输出纹理，720p 为 44236800 字节（不含驱动对齐与 SDK permanent/transient pools）；随尺寸归还。原始 GI 双纹理另计。未测量热路径 GC 分配，不宣称零分配。

### 本次离屏证据（Intel Arc 140T，报告 15GB）

`--raster-nrd` 在 64×48 跑 32 帧，不接 TAA；同像素、同随机帧序号对照旧双边 GI resolve。舍弃前 16 帧，统计接收面内部 24×18 区域的红通道帧间 RMS 与平均亮度：

| 指标 | 原始结果 |
| --- | --- |
| 双边基线帧间 RMS | `0.19084694496942395` |
| NRD 帧间 RMS | `0.001620510324862552` |
| 双边基线平均值 | `1.247356485437464` |
| NRD 平均值 | `1.2340340790925202` |
| 平移 motion 对独立 CPU 投影的误差 | `0.00085258484` 输入像素 |
| reset/resize | 清除旧照明，重建实际上下文；resize 首帧 32 个含清理的 SDK dispatch |

上述小场景数据不是任意资产/运动的收益比例，也不是图像相对于高 SPP 参考的 RMSE。静止 jitter 的 motion、负 viewZ、移动时 8 帧历史、回到静止 30 帧与显式 reset 均有断言，D3D12 Error/Corruption=0。

Kitchen（额外太阳关闭）与 Bistro（太阳方位 135°/仰角 65°）各用 1280×720、8 帧、1024 上限纹理、1024/256 阴影、环境 1、曝光 0 验证；`--require-nrd` 强制真实 NRD，稳态均为每帧 13 个官方 dispatch，D3D12 Error/Corruption=0。PNG/JSON 在 ignored `output/raster-validation/`，含 `-nrd` 后缀；`--no-nrd` 可保留同输入的双边基线。8 帧只是有限负载的冷启动预览，仍可能有低频斑块、偏软的粗糙镜面和未收敛区，复杂运动/消遮挡/多显示器未在本次遍历。

`--raster-nrd-missing` 临时移走的仅是探针输出 NRD.dll：验证 GI 回退且真实 FSR 继续执行，之后恢复并核对 SHA-256 完全一致。固定 External 目录未修改。原有 `--nrd-motion --width 128 --height 96 --frames 25` 的单 diffuse NRD 路径通过，最大线性 RMSE=`0.005412440793496404`；`--common-frame` 的真实 FSR/XeSS、切换、resize/HDR、WARP 与 D3D12 检查通过。本机不支持 NVIDIA DLSS，未宣称 DLSS RR 或完整 PT SH/稳定面回归已执行。

### 本机原生桥构建记录

新增 C++ 导出触发重链接后，本机 VS 18/v145 报 `LNK1101 MSPDB140.DLL` 版本错误。使用已安装 VS2022 的 MSBuild，单次输入 `/p:PlatformToolset=v143 /p:VCToolsVersion=14.44.35207 /p:PreferredToolArchitecture=x64` 成功构建 **应用自己的 Reconstruction 桥**，未改工程 toolset、SDK 版本或厂商文件。随后主应用 Debug/Release 与探针使用 `-p:SkipReconstructionNativeBuild=true` 复用这份刚构建的桥，均构建成功；已有生成 XAML 的 Icon CS0618 警告仍在。健康 v145 环境仍走标准自动构建入口。


## 2026-11-02：世界缓存 GI 与屏幕重建分辨率

生产漫反射已转为世界探针缓存查询，不再按屏幕像素发射漫反射 GI 射线。它使用自身的方向/时间滤波，raw alpha 为 0；探针间距不充当 NRD 的命中距离。生产 diffuse 的 NRD 输入全填零，合成直接使用缓存 E/π 并恢复全分辨率材质。高粗糙度探针反射同样不送 NRD，仅实际反射射线使用真实 hit distance、官方打包与降噪输出。

独立 RELAX 上下文默认运行于输入尺寸的 1/4 宽高；当前继续复用 combined dispatch 执行器，未使用的 diffuse 输出不参与合成，后续可独立优化为官方 specular 单通道。guides 来自固定网格的真实 opaque 样本，世界位置按原始像素重建；motion 以真实步长换成降噪像素。奇数尺寸使用 padded 投影，不完整边缘 block 标记无效，pixel-center 偏移进入 NRD jitter；极小输入将采样步长缩至 2/1。最终按深度/法线/粗糙度重建，直接光、emission、unlit 与透明后合成保留原分辨率。

世界/表面缓存不借用 NRD 历史，不因 camera cut 或屏幕 resize 清空；场景/灯光失效由缓存自身处理。完整契约与未完成项见[设计第 18 节](RASTER_PIPELINE_DESIGN.md#18-2026-11-02实现核对与缓存式-gi)。原 `--raster-nrd` 继续以 1× 分辨率、关闭世界缓存作为双信号 SDK 契约对照；缺 DLL 仍回退并保留厂商 SR。`--raster-world` 检查缓存输入全零、高粗糙度反射不伪造距离，以及屏幕外金属反射确有真实 NRD hit distance。

三级世界缓存继续遵守上述信号隔离：三个 16×8×16 网格共享每帧 256 个探针的更新预算，世界探针私有 stride 改为 640 字节（六轴 irradiance＋8×8 方向距离矩），不改变 NativeNrd.Frame、payload 或公共 LinearFrame。层间按覆盖混合，窗口 resize 保留全部层；NRD 只处理实际反射射线，仍使用原官方 combined 上下文。层级结构与验证见[设计第 19 节](RASTER_PIPELINE_DESIGN.md#19-2026-11-02三级滚动世界缓存与方向可见性)。

2026-11-04 的 Cards atlas 同样使用独立的材质/漫反射 radiance/stamp，不进入 NRD 池。Card 更新只读上一版世界缓存；生产主表面 diffuse alpha 与 NRD diffuse 输入继续为 0，高粗糙度近似不伪造射线距离，真实光滑/金属反射继续走原 RELAX 打包和 dispatch。Frame/payload/NativeNrd ABI 未变，Cards 的私有 space5 根表见[设计第 20 节](RASTER_PIPELINE_DESIGN.md#20-2026-11-04cards-材质捕获与光照-atlas)。
