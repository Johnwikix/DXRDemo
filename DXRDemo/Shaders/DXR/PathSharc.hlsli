// 使用本机 NVIDIA SHaRC 1.8.3 的公开接口。SDK 头文件由 DXC 的可选包含目录提供。
// This software contains source code provided by NVIDIA Corporation.
#define SHARC_UPDATE 1
#define SHARC_ENABLE_CACHE_RESAMPLING 0
#define SHARC_ENABLE_RESPONSIVE_LIGHTING 0
#define SHARC_SEPARATE_EMISSIVE 1
#define SHARC_MATERIAL_DEMODULATION 1
#include "SharcCommon.h"

RWStructuredBuffer<HashGridKey> RadianceKeys : register(u27);
RWStructuredBuffer<SharcAccumulationData> RadianceSamples : register(u28);
RWStructuredBuffer<SharcPackedData> RadianceHistory : register(u29);
RWStructuredBuffer<uint> RadianceStatistics : register(u30);

SharcParameters RadianceGrid() {
    SharcParameters grid;
    grid.hashGridParameters.cameraPosition=CameraOrigin.xyz;
    grid.hashGridParameters.logarithmBase=2;
    grid.hashGridParameters.sceneScale=80;
    grid.hashGridParameters.levelBias=0;
    grid.hashGridData.capacity=(uint)RadianceSettings.y;
    grid.hashGridData.hashEntriesBuffer=RadianceKeys;
    grid.radianceScale=1000;
    grid.accumulationBuffer=RadianceSamples;
    grid.resolvedBuffer=RadianceHistory;
    return grid;
}
SharcHitData RadianceHit(Surface s,float3 emissive) {
    SharcHitData hit=(SharcHitData)0;
    hit.positionWorld=s.p;
    hit.normalWorld=s.g;
    hit.emissive=emissive;
    hit.materialDemodulation=max(.04,s.base);
    return hit;
}

[shader("raygeneration")]
void ClearRadianceGrid() {
    uint index=DispatchRaysIndex().x;
    RadianceKeys[index]=0;
    RadianceSamples[index]=(SharcAccumulationData)0;
    RadianceHistory[index]=(SharcPackedData)0;
    if(index<2)RadianceStatistics[index]=0;
}

// 按屏幕分块选取稀疏路径。复用相机、材质、可见性和 MIS，最多四次独立缓存更新。
// 遇到介质边界后停止更新，避免把折射和吸收近似为普通漫反射。
[shader("raygeneration")]
void UpdateRadianceGrid() {
    uint2 cell=DispatchRaysIndex().xy;
    uint step=(uint)RadianceSettings.x;
    uint2 origin=cell*step;
    uint2 extent=min(step,(uint2)Size.xy-origin);
    uint frame=(uint)Control.z;
    uint2 pixel=origin+min(extent-1,(uint2)(extent*ScatterSamples(cell,frame,512).xy));
    float2 ndc=(float2(pixel)+.5+Size.zw)/Size.xy*2-1;
    float3 direction=normalize(CameraForward.xyz+CameraRight.xyz*ndc.x*(Size.x/Size.y)*CameraForward.w-CameraUp.xyz*ndc.y*CameraForward.w);
    float3 position=CameraOrigin.xyz;
    SharcState state;
    SharcInit(state);
    uint rng=PathSeed(pixel,frame,4096);
    float pdf=0,cone=0;
    // 查询只发生在第二个顶点。即便命中来自更新主面的值，也不能超出原剩余深度。
    uint end=min((uint)Control.y-1,4u);
    [loop] for(uint bounce=0;bounce<end;bounce++) {
        Payload hit=Trace(position,direction,CameraRight.w,false,rng);
        if(hit.instance==0xffffffff) {
            float w=pdf>0?Weight(pdf,EnvironmentPdf(direction)):1;
            SharcUpdateMiss(RadianceGrid(),state,Sky(direction)*w);
            return;
        }
        cone+=hit.t*CameraForward.w*2/Size.y;
        Surface s=Evaluate(hit.instance,hit.primitive,hit.bary,cone,-direction);
        float lightPdf=s.emissionPdf*hit.t*hit.t/max(abs(dot(s.g,-direction)),1e-10);
        float3 emission=s.emission*(pdf>0?Weight(pdf,lightPdf):1);
        if(Materials[s.material].flags.w!=0) {
            SharcUpdateMiss(RadianceGrid(),state,emission+s.base);
            return;
        }
        if(s.transmission>0) {
            SharcUpdateMiss(RadianceGrid(),state,emission);
            return;
        }
        float3 diffuse,specular,unfiltered,momentD,momentS;
        Reservoir feedback=(Reservoir)0;
        // 末顶点不再散射，没有竞争的 BSDF 样本。
        s.bsdfSampling=bounce+1<end?1:0;
        DirectClassic(s,-direction,rng,(AreaProposal)0,feedback,1,diffuse,specular,unfiltered,momentD,momentS,false);
        // 缓存值替代命中点剩余光照，因此在更新时包含光子贡献，查询成功后不重复采集。
        float3 causticD,causticS;
        GatherCaustics(s,-direction,causticD,causticS,momentD,momentS);
        float3 lighting=diffuse+specular+unfiltered+causticD+causticS;
        if(!SharcUpdateHit(RadianceGrid(),state,RadianceHit(s,emission),lighting,Random(rng))||bounce+1==end)return;
        ScatterResult sample=Scatter(s,-direction,ScatterSamples(pixel,frame,513+bounce));
        if(!sample.valid)return;
        SharcSetThroughput(state,sample.weight);
        pdf=sample.pdf;
        direction=sample.direction;
        position=Offset(s,direction);
    }
}

[shader("raygeneration")]
void ResolveRadianceGrid() {
    SharcResolveParameters resolve;
    resolve.cameraPositionPrev=Lighting.y!=0?PreviousOrigin.xyz:CameraOrigin.xyz;
    resolve.accumulationFrameNum=32;
    resolve.responsiveFrameNum=4;
    resolve.staleFrameNumMax=32;
    resolve.frameIndex=(uint)Control.z;
    SharcResolveEntry(DispatchRaysIndex().x,RadianceGrid(),resolve);
}

// 只替换漫反射之后的粗糙不透明二次命中。主路径已按 MIS 处理自发光，查询不再累加它。
bool CachedIndirect(Surface s,out float3 value) {
    value=0;
    if(s.transmission>0||s.roughness<.5||s.metallic>.2)return false;
    bool found=SharcGetCachedRadiance(RadianceGrid(),RadianceHit(s,0),value,false);
    found=found&&all(isfinite(value))&&all(value>=0);
    if(RadianceSettings.z!=0) {
        InterlockedAdd(RadianceStatistics[0],1);
        if(found)InterlockedAdd(RadianceStatistics[1],1);
    }
    return found;
}
