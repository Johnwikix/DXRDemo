// Linear Rec.709 SR path. The SDK consumes projection jitter; ray sampling uses its negative.
#include "NRD/NRD.hlsli"
cbuffer FrameConstants : register(b0)
{
    float4 CameraOrigin;
    float4 CameraForward;
    float4 CameraRight;
    float4 CameraUp;
    float4 PreviousOrigin;
    float4 PreviousForward;
    float4 PreviousRight;
    float4 PreviousUp;
    float4 Size;             // input width, height, output width, height
    float4 Jitter;           // current and previous ray sample offsets, in input pixels
    float4 Control;          // global reset, denoiser mode, progressive-only reset, unjittered camera changed
    float4 OutputParameters;// HDR, SDR white nits, peak nits, unused
    float4 Projection;      // tan(vertical FOV / 2), near, far, 0 = diffuse, 1 = PBR SH, 2 = PBR radiance
    float4 PreviousProjection; // previous tan(vertical FOV / 2), near, far, use REBLUR for primary
    float4 Lighting;        // separate mesh direct light, transparent pass, temporal SR, OptiX residual
    float4 GlassControl;    // x: reset glass history, y: generate DLSSD reflection motion
};

Texture2D<float4> Raw : register(t0);
Texture2D<float4> Normals : register(t1);
Texture2D<float4> Surfaces : register(t2); // world position + ray distance; sky direction + -1
Texture2D<float4> History : register(t3);  // native radiance / SR lighting + previous view depth (-1 for sky)
Texture2D<float2> PrimaryMotion : register(t4);
Texture2D<float4> Reconstructed : register(t5);
Texture2D<float4> PbrDiffuse : register(t6);
Texture2D<float4> PbrSpecular : register(t7);
Texture2D<float4> PbrAlbedo : register(t8);
Texture2D<float4> PbrUnfiltered : register(t9); // Primary analytic direct lighting + emission; preserve hard shadows.
Texture2D<float4> SpecularReconstructed : register(t10);
Texture2D<float4> PbrSpecularGuide : register(t11); // integrated reflectance RGB, mirror ray world hit distance A
Texture2D<float4> FloatNormalRoughness : register(t12);
Texture2D<float4> PbrDiffuseSh : register(t13);
Texture2D<float4> PbrSpecularSh : register(t14);
Texture2D<float4> PbrGlassSurface : register(t15);
Texture2D<float4> PbrDiffuseFactor : register(t16);
Texture2D<float4> PbrSpecularFactor : register(t17);
Texture2D<float4> DiffuseShReconstructed : register(t18);
Texture2D<float4> SpecularShReconstructed : register(t19);
Texture2D<float4> PbrGlassFallback : register(t20);
Texture2D<float4> PbrGlassNormal : register(t21); // World normal and one-based instance ID (also identifies its material).
Texture2D<float4> GlassHistory : register(t22); // Linear running mean, approximate frame count for diagnostics.
Texture2D<uint2> GlassSampleCounts : register(t23); // Exact 64-bit count, low/high words; no history-length cap.
Texture2D<float4> GlassCompensation : register(t24); // Compensated mean update error, one-based instance ID.
Texture2D<float4> GlassRaw : register(t25);
Texture2D<uint2> TemporalSampleCounts : register(t26); // Per-pixel linear temporal history count.
RWTexture2D<float4> Color : register(u0);
RWTexture2D<float> Depth : register(u1);
RWTexture2D<float2> Motion : register(u2);
RWTexture2D<float> Reactive : register(u3);
RWTexture2D<float4> NextHistory : register(u4);
RWTexture2D<float4> Encoded : register(u5);
RWTexture2D<float4> PackedSpecular : register(u6);
RWTexture2D<float> SpecularHitDistance : register(u7);
RWTexture2D<float4> PackedDiffuseSh : register(u8);
RWTexture2D<float4> PackedSpecularSh : register(u9);
RWTexture2D<uint2> NextGlassSampleCounts : register(u10);
RWTexture2D<float4> NextGlassCompensation : register(u11);
RWTexture2D<uint2> NextTemporalSampleCounts : register(u12);

float2 Project(float3 direction, float3 forward, float3 right, float3 up, float tanHalfFov)
{
    float z = max(dot(direction, forward), 0.00001);
    float2 ndc = float2(dot(direction, right) / (z * (Size.x / Size.y) * tanHalfFov),
                        dot(direction, up) / (z * tanHalfFov));
    return float2((ndc.x + 1) * 0.5, (1 - ndc.y) * 0.5) * Size.xy;
}

// 静态几何：把理想镜面命中关于切平面反射，虚像位于入射线的延长线上。
// 两个无抖动相机对同一世界点作投影，输出上一帧减当前帧的输入像素位移。
float2 ReflectedMotion(int2 p,float roughness,float hitDistance) {
    if(Control.x!=0) return 0;
    float2 fallback=PrimaryMotion[p];
    float4 surface=Surfaces[p];
    // 玻璃已有自己的虚面。覆盖变化、粗糙表面、天空和镜面未命中沿用主运动。
    if(surface.w<=0 || roughness>=.35 || PbrAlbedo[p].a>0 || !(hitDistance>0 && hitDistance<Projection.z))
        return fallback;
    float3 incident=surface.xyz-CameraOrigin.xyz;
    float3 current=incident+normalize(incident)*hitDistance;
    float3 previous=current+(CameraOrigin.xyz-PreviousOrigin.xyz);
    float z=dot(current,CameraForward.xyz),oldZ=dot(previous,PreviousForward.xyz);
    if(!(z>Projection.y && z<Projection.z && oldZ>PreviousProjection.y && oldZ<PreviousProjection.z))
        return fallback;
    float2 here=Project(current,CameraForward.xyz,CameraRight.xyz,CameraUp.xyz,Projection.x);
    float2 there=Project(previous,PreviousForward.xyz,PreviousRight.xyz,PreviousUp.xyz,PreviousProjection.x);
    float2 velocity=there-here;
    return all(isfinite(velocity))?clamp(velocity,-32700,32700):fallback;
}

[numthreads(8, 8, 1)]
void PrepareRr(uint3 tid : SV_DispatchThreadID)
{
    if (any(tid.xy >= uint2(Size.xy))) return;
    float4 guide = FloatNormalRoughness[tid.xy];
    PackedSpecular[tid.xy] = float4(normalize(guide.xyz), saturate(guide.w));
    float distance=max(PbrSpecularGuide[tid.xy].a, 0);
    SpecularHitDistance[tid.xy] = distance;
    if(GlassControl.y!=0) Motion[tid.xy]=ReflectedMotion(tid.xy,guide.w,distance);
}

bool HistoryDepthMatches(float depth, float previousZ, bool sky)
{
    return sky ? depth < 0 : depth > 0 && abs(depth - previousZ) < max(0.01, previousZ * 0.02);
}

bool ReprojectHistory(int2 pixel, float2 previousPixel, float previousZ, bool sky, out float3 color)
{
    // A fixed raster footprint needs an exact per-pixel mean. Reprojecting an unchanged
    // camera accumulates world-to-raster roundoff and diffuses isolated bright samples.
    // Under SR this PBR history contains demodulated lighting, not texture color.
    // Average the pixel's lighting samples across jitter without recursively
    // resampling rare bright paths into broad false light spots.
    bool stationaryLighting = Lighting.z != 0 && Projection.w != 0;
    if (Control.w == 0 && (all(Jitter.xy == Jitter.zw) || stationaryLighting))
    {
        float4 tap = History[pixel];
        color = tap.rgb;
        return HistoryDepthMatches(tap.w, previousZ, sky);
    }
    // Convert the previous jittered raster position to texel-center coordinates.
    // Rounding each frame's jitter delta to one texel introduces a directional drift.
    float2 position = previousPixel - Jitter.zw - 0.5;
    int2 base = int2(floor(position));
    float2 fraction = frac(position);
    float3 sum = 0;
    float weights = 0;
    [unroll] for (int y = 0; y < 2; y++) [unroll] for (int x = 0; x < 2; x++)
    {
        int2 q = base + int2(x, y);
        if (any(q < 0) || any(q >= int2(Size.xy))) continue;
        float4 tap = History[q];
        bool valid = HistoryDepthMatches(tap.w, previousZ, sky);
        if (!valid) continue;
        // Reject disoccluded taps individually, then renormalize the remaining footprint.
        float weight = (x == 0 ? 1 - fraction.x : fraction.x) * (y == 0 ? 1 - fraction.y : fraction.y);
        sum += tap.rgb * weight;
        weights += weight;
    }
    color = sum / max(weights, 0.00001);
    return weights > 0.00001;
}

float3 CurrentUnfiltered(int2 p)
{
    return Lighting.z != 0 && (Projection.w != 0 || Lighting.x != 0) ? max(PbrUnfiltered[p].rgb, 0) : 0;
}
float3 CurrentReflectance(int2 p)
{
    // Reproject lighting rather than the already textured image. Remodulating by
    // this frame's reflectance preserves the exact jitter footprint needed by SR.
    return Lighting.z != 0 && Projection.w != 0 ? max(PbrAlbedo[p].rgb, .04) : 1;
}
float3 TemporalSignal(int2 p)
{
    return max(Raw[p].rgb - CurrentUnfiltered(p), 0) / CurrentReflectance(p);
}

[numthreads(8, 8, 1)]
void Prepare(uint3 tid : SV_DispatchThreadID)
{
    int2 p = tid.xy;
    if (any(p >= int2(Size.xy))) return;
    float4 surface = Surfaces[p];
    bool sky = surface.w < 0;
    float3 currentDirection = sky ? surface.xyz : surface.xyz - CameraOrigin.xyz;
    float3 previousDirection = sky ? surface.xyz : surface.xyz - PreviousOrigin.xyz;
    float currentZ = dot(currentDirection, CameraForward.xyz);
    float previousZ = dot(previousDirection, PreviousForward.xyz);
    float2 currentPixel = Project(currentDirection, CameraForward.xyz, CameraRight.xyz, CameraUp.xyz, Projection.x);
    float2 previousPixel = Project(previousDirection, PreviousForward.xyz, PreviousRight.xyz, PreviousUp.xyz, PreviousProjection.x);
    float2 motion = previousPixel - currentPixel; // remove jitter by projecting both unjittered cameras
    if (Control.x != 0 || previousZ <= 0) motion = 0;
    Motion[p] = clamp(motion, -32700, 32700);
    // 公共帧统一 finite reverse-Z；厂商端点自行转换为桥接 ABI 所需的 forward-Z。
    Depth[p] = sky ? 0 : saturate(Projection.y * (Projection.z / max(currentZ, Projection.y) - 1) / (Projection.z - Projection.y));
    Reactive[p] = Projection.w != 0 ? PbrAlbedo[p].a : 0;

    float3 value = max(Raw[p].rgb, 0);
    if (Control.y != 1) {
        NextHistory[p] = float4(value, sky ? -1 : currentZ);
        Color[p] = float4(min(value, 65000), 1);
        return;
    }
    value = TemporalSignal(p);
    uint2 samples = uint2(1, 0);
    float3 lo = value, hi = value;
    float mean = 0, square = 0, count = 0;
    for (int y = -1; y <= 1; y++) for (int x = -1; x <= 1; x++)
    {
        int2 q = clamp(p + int2(x, y), 0, int2(Size.xy) - 1);
        float3 tap = TemporalSignal(q);
        lo = min(lo, tap); hi = max(hi, tap);
        float l = dot(tap, float3(0.2126, 0.7152, 0.0722));
        mean += l; square += l*l; count++;
    }
    float variance = max(square / count - (mean / count) * (mean / count), 0.0001);
    // Primary glass/coverage guides cannot safely reproject the visible background.
    bool unstableSurface = Lighting.z != 0 && Projection.w != 0 && PbrAlbedo[p].a > .5;
    if (Control.x == 0 && Control.z == 0 && previousZ > 0 && !unstableSurface)
    {
        float3 old;
        if (ReprojectHistory(p, previousPixel, previousZ, sky, old))
        {
            uint2 oldSamples = TemporalSampleCounts[p];
            if (any(oldSamples != 0))
            {
                // Moving history remains bounded and clipped. Once the camera stops, each
                // accepted pixel resumes an uncapped, unclipped running mean from that history.
                // A static scene's lighting stays valid across raster jitter. Clipping
                // to a single noisy neighborhood loses rare bright path samples and
                // systematically darkens 1-SPP transport. Only camera motion bounds it.
                bool resampled = Control.w != 0;
                uint limit = Lighting.z != 0 ? 16 : 32;
                if (resampled && (oldSamples.y != 0 || oldSamples.x >= limit)) oldSamples = uint2(limit - 1, 0);
                samples.x = oldSamples.x + 1;
                samples.y = oldSamples.y + (samples.x == 0 ? 1 : 0);
                float sampleCount = float(samples.y) * 4294967296.0 + float(samples.x);
                float3 history = resampled ? clamp(old, lo, hi) : old;
                value = lerp(history, value, 1.0 / sampleCount);
            }
        }
    }
    NextHistory[p] = float4(value, sky ? -1 : currentZ);
    NextTemporalSampleCounts[p] = samples;
    float3 radiance = value * CurrentReflectance(p);
    if (Lighting.w == 0) radiance += CurrentUnfiltered(p);
    Color[p] = float4(min(radiance, 65000), variance);
}

[numthreads(8, 8, 1)]
void ComposeOptix(uint3 tid : SV_DispatchThreadID)
{
    int2 p = tid.xy;
    if (any(p >= int2(Size.xy))) return;
    // Analytic primary lighting/emission was never noisy. Keep its current-frame
    // samples instead of allowing the spatial network to remove their fine detail.
    Color[p] = float4(min(max(Reconstructed[p].rgb, 0) + CurrentUnfiltered(p), 65000), 1);
}

[numthreads(8, 8, 1)]
void RestoreOptixFallback(uint3 tid : SV_DispatchThreadID)
{
    int2 p = tid.xy;
    if (any(p >= int2(Size.xy))) return;
    Color[p] = float4(min(Color[p].rgb + CurrentUnfiltered(p), 65000), 1);
}

float3 GlassSignal(int2 p)
{
    // Vendor SR needs the jittered, already-denoised opaque detail unchanged.
    // Only the uncached contribution needs another history; native output also needs glass TAA.
    return max(Lighting.z != 0 ? PbrGlassFallback[p].rgb : GlassRaw[p].rgb, 0);
}

[numthreads(8, 8, 1)]
void ResolveGlass(uint3 tid : SV_DispatchThreadID)
{
    int2 p = tid.xy;
    if (any(p >= int2(Size.xy))) return;
    float4 surface = PbrGlassSurface[p];
    bool glass = surface.w < -1;
    bool sky = surface.w == -1;
    float3 currentDirection = sky ? surface.xyz : surface.xyz - CameraOrigin.xyz;
    float3 previousDirection = sky ? surface.xyz : surface.xyz - PreviousOrigin.xyz;
    float previousZ = dot(previousDirection, PreviousForward.xyz);
    float2 previousPixel = Project(previousDirection, PreviousForward.xyz, PreviousRight.xyz, PreviousUp.xyz, PreviousProjection.x);
    float2 motion = previousPixel
        - Project(currentDirection, CameraForward.xyz, CameraRight.xyz, CameraUp.xyz, Projection.x);
    Motion[p] = Control.x != 0 || previousZ <= 0 ? 0 : clamp(motion, -32700, 32700);
    // Keep the opaque background depth, patch closest-glass MV after composition as in NRD-Sample.
    // Deterministically traced first reflection/refraction lobes can retain SR history.
    Reactive[p] = glass ? 0.1 : PbrAlbedo[p].a;
    float4 normal = PbrGlassNormal[p];
    float3 current = GlassSignal(p), value = current;
    uint2 samples = glass ? uint2(1, 0) : uint2(0, 0);
    float3 error = 0;
    if (glass && GlassControl.x == 0)
    {
        uint2 oldSamples = GlassSampleCounts[p];
        float4 oldCompensation = GlassCompensation[p];
        if (any(oldSamples != 0) && oldCompensation.w == normal.w)
        {
            samples.x = oldSamples.x + 1;
            samples.y = oldSamples.y + (samples.x == 0 ? 1 : 0);
            float count = float(samples.y) * 4294967296.0 + float(samples.x);
            float3 oldMean = GlassHistory[p].rgb;
            // The camera is fixed: read this pixel directly, with no repeated resampling
            // or neighborhood clipping. Each frame has equal weight, including after 64 frames.
            // Preserve tiny late updates rather than rounding them away in a long FP32 history.
            precise float3 update = (current - oldMean) / count - oldCompensation.rgb;
            precise float3 mean = oldMean + update;
            precise float3 remainder = (mean - oldMean) - update;
            value = mean; error = remainder;
        }
    }
    float count = float(samples.y) * 4294967296.0 + float(samples.x);
    NextHistory[p] = float4(glass ? value : 0, count);
    NextGlassSampleCounts[p] = samples;
    NextGlassCompensation[p] = float4(error, glass ? normal.w : 0);
    float3 color = GlassRaw[p].rgb;
    if (glass) color = Lighting.z != 0 ? max(color - PbrGlassFallback[p].rgb, 0) + value : value;
    Color[p] = float4(min(max(color, 0), 65000), 1);
}

float3 DiffuseAlbedo(int2 pixel)
{
    return Normals[pixel].w > 0.5 / 255.0 ? float3(0.7, 0.7, 0.7) : float3(0.65, 0.3, 0.12);
}

[numthreads(8, 8, 1)]
void PrepareNrd(uint3 tid : SV_DispatchThreadID)
{
    int2 p = tid.xy;
    if (any(p >= int2(Size.xy))) return;
    float4 surface = Surfaces[p];
    bool sky = surface.w < 0;
    float viewZ = dot(surface.xyz - CameraOrigin.xyz, CameraForward.xyz);
    // NRD linear view Z matches the right-handed camera matrix (forward is -Z).
    Depth[p] = sky ? -max(1000000, Projection.z * 2) : -viewZ;
    if (Projection.w != 0)
    {
        float4 d = PbrDiffuse[p], s = PbrSpecular[p];
        float hitD = sky ? 0 : d.a;
        float hitS = sky ? 0 : s.a;
        if (PreviousProjection.w != 0)
        {
            // 与 nrd::ReblurHitDistanceParameters 一致。跳过的 lobe 必须保留零距离，交给 SDK 重建。
            float3 parameters = float3(3, .1, 20);
            float roughness = NRD_FrontEnd_UnpackNormalAndRoughness(FloatNormalRoughness[p]).w;
            hitD = hitD <= 0 ? 0 : REBLUR_FrontEnd_GetNormHitDist(hitD, viewZ, parameters, 1);
            hitS = hitS <= 0 ? 0 : REBLUR_FrontEnd_GetNormHitDist(hitS, viewZ, parameters, roughness);
        }
        [branch] if (Projection.w == 2)
        {
            if (PreviousProjection.w != 0)
            {
                Color[p] = REBLUR_FrontEnd_PackRadianceAndNormHitDist(sky ? 0 : d.rgb, hitD, true);
                PackedSpecular[p] = REBLUR_FrontEnd_PackRadianceAndNormHitDist(sky ? 0 : s.rgb, hitS, true);
            }
            else
            {
                Color[p] = RELAX_FrontEnd_PackRadianceAndHitDist(sky ? 0 : d.rgb, hitD, true);
                PackedSpecular[p] = RELAX_FrontEnd_PackRadianceAndHitDist(sky ? 0 : s.rgb, hitS, true);
            }
            return;
        }
        float4 shD, shS;
        float3 directionD = PbrDiffuseSh[p].xyz / max(_NRD_Luminance(d.rgb), 1e-8);
        float3 directionS = PbrSpecularSh[p].xyz / max(_NRD_Luminance(s.rgb), 1e-8);
        if (PreviousProjection.w != 0)
        {
            Color[p] = REBLUR_FrontEnd_PackSh(sky ? 0 : d.rgb, hitD, directionD, shD, true);
            PackedSpecular[p] = REBLUR_FrontEnd_PackSh(sky ? 0 : s.rgb, hitS, directionS, shS, true);
        }
        else
        {
            Color[p] = RELAX_FrontEnd_PackSh(sky ? 0 : d.rgb, hitD, directionD, shD, true);
            PackedSpecular[p] = RELAX_FrontEnd_PackSh(sky ? 0 : s.rgb, hitS, directionS, shS, true);
        }
        PackedDiffuseSh[p] = sky ? 0 : shD;
        PackedSpecularSh[p] = sky ? 0 : shS;
    }
    else {
        float3 diffuse = Raw[p].rgb - (Lighting.x != 0 ? PbrUnfiltered[p].rgb : 0);
        Color[p] = sky ? 0 : RELAX_FrontEnd_PackRadianceAndHitDist(max(diffuse,0) / DiffuseAlbedo(p), Raw[p].w, true);
    }
}

[numthreads(8, 8, 1)]
void ComposeNrd(uint3 tid : SV_DispatchThreadID)
{
    int2 p = tid.xy;
    if (any(p >= int2(Size.xy))) return;
    float4 surface = Surfaces[p];
    float viewZ = dot(surface.xyz - CameraOrigin.xyz, CameraForward.xyz);
    // NRD leaves pixels beyond denoisingRange unwritten, including sky.
    float3 color;
    [branch] if (Projection.w == 2)
    {
        float3 d, s;
        if (PreviousProjection.w != 0)
        {
            d = REBLUR_BackEnd_UnpackRadianceAndNormHitDist(Reconstructed[p]).rgb;
            s = REBLUR_BackEnd_UnpackRadianceAndNormHitDist(SpecularReconstructed[p]).rgb;
        }
        else
        {
            d = RELAX_BackEnd_UnpackRadiance(Reconstructed[p]).rgb;
            s = RELAX_BackEnd_UnpackRadiance(SpecularReconstructed[p]).rgb;
        }
        color = d * PbrDiffuseFactor[p].rgb + s * PbrSpecularFactor[p].rgb + PbrUnfiltered[p].rgb;
    }
    else if (Projection.w != 0) {
        NRD_SG diffuse, specular;
        if (PreviousProjection.w != 0)
        {
            diffuse = REBLUR_BackEnd_UnpackSh(Reconstructed[p], DiffuseShReconstructed[p].xyz);
            specular = REBLUR_BackEnd_UnpackSh(SpecularReconstructed[p], SpecularShReconstructed[p].xyz);
        }
        else
        {
            diffuse = RELAX_BackEnd_UnpackSh(Reconstructed[p], DiffuseShReconstructed[p].xyz);
            specular = RELAX_BackEnd_UnpackSh(SpecularReconstructed[p], SpecularShReconstructed[p].xyz);
        }
        float4 guide = NRD_FrontEnd_UnpackNormalAndRoughness(FloatNormalRoughness[p]);
        float3 N = guide.xyz, V = normalize(CameraOrigin.xyz - surface.xyz);
        float3 d = NRD_SG_ResolveDiffuse(diffuse, N, V, guide.w);
        float3 s = NRD_SG_ResolveSpecular(specular, N, V, guide.w);
        if (Lighting.z != 0) {
            int2 e = min(p + int2(1, 0), int2(Size.xy) - 1), w = max(p - int2(1, 0), 0);
            int2 n = min(p + int2(0, 1), int2(Size.xy) - 1), south = max(p - int2(0, 1), 0);
            float2 scale = NRD_SG_ReJitter(diffuse, specular, V, guide.w, History[p].x,
                History[e].x, History[w].x, History[n].x, History[south].x, N,
                NRD_FrontEnd_UnpackNormalAndRoughness(FloatNormalRoughness[e]).xyz,
                NRD_FrontEnd_UnpackNormalAndRoughness(FloatNormalRoughness[w]).xyz,
                NRD_FrontEnd_UnpackNormalAndRoughness(FloatNormalRoughness[n]).xyz,
                NRD_FrontEnd_UnpackNormalAndRoughness(FloatNormalRoughness[south]).xyz);
            d *= scale.x; s *= scale.y;
        }
        if (PbrAlbedo[p].a > 0.5) { d = NRD_SG_ExtractColor(diffuse); s = NRD_SG_ExtractColor(specular); }
        color = d * PbrDiffuseFactor[p].rgb + s * PbrSpecularFactor[p].rgb + PbrUnfiltered[p].rgb;
    }
    else {
        color = RELAX_BackEnd_UnpackRadiance(Reconstructed[p]).rgb * DiffuseAlbedo(p);
        if (Lighting.x != 0) color += PbrUnfiltered[p].rgb;
    }
    if (surface.w < 0 || viewZ >= Projection.z) color = Raw[p].rgb;
    Color[p] = float4(max(color, 0), 1);
}
