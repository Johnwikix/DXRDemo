// RTXPT's effect-separated, per-vertex sampling adapted to the C# scene ABI.
#include "RTXPT/NoiseAndSequences.hlsli"

// Uniform solid-angle sampling of the distant solar disk. W stores 1-cos(radius),
// computed with sin on the CPU to retain precision at the real sun's small angle.
float3 SampleSun(float2 u) {
    float h=u.x*SunDirection.w;
    float cosine=1-h,sine=sqrt(max(h*(2-h),0)),s,c;
    sincos(6.28318530718*u.y,s,c);
    float3 axis=SunDirection.xyz;
    float3 tangent=normalize(cross(abs(axis.y)<.99?float3(0,1,0):float3(1,0,0),axis));
    return axis*cosine+(tangent*c+cross(axis,tangent)*s)*sine;
}
// Li/pdf for a disk normalized to the input perpendicular irradiance:
// integral_disk cos(theta) dOmega = pi*sin(radius)^2.
float SunSampleWeight() { return 2/(2-SunDirection.w); }

uint PathSeed(uint2 pixel, uint vertex, uint effect) {
    return Hash32Combine(Hash32Combine(Hash32(pixel.x + 0x035f9f29u), pixel.y), vertex * 8u + effect);
}
float3 ScatterSamples(uint2 pixel, uint sampleIndex, uint vertex) {
    // 第一维是反序位。后两维用 GF(2) 蝶形变换展开 RTXPT 的 32 列方向数，
    // 保留原来的种子和 Owen 置乱，避免每次反弹逐位扫描方向表。
    uint seed=PathSeed(pixel,vertex,1);
    uint bits=bhos_reverse_bits(bhos_owen_scramble(sampleIndex,Hash32Combine(seed,0)));
    uint second=bits;
    [unroll] for(uint shift=1;shift<=16;shift*=2) {
        uint mask=0xffffffffu/((1u<<shift)+1);
        second^=(second&mask)<<shift;
    }
    uint third=bits^(((bits<<8)^(bits<<24))&0xffff0000u);
    [unroll] for(uint step=4;step>0;step/=2) {
        uint mask=~(0xffffffffu/((1u<<(step*2))+1));
        third^=((third<<step)^(third<<(2*step)))&mask;
    }
    return Hash32ToFloat(uint3(
        bhos_owen_scramble(bits,Hash32Combine(seed,1)),
        bhos_owen_scramble(second,Hash32Combine(seed,2)),
        bhos_owen_scramble(third,Hash32Combine(seed,3))));
}

// 相邻 2×2 和连续四个样本都覆盖四个区间。每组重新排列区间，
// 避免首跳波瓣选择固定绑定 GGX 方向序列的低位。
float PrimaryLobeSample(uint2 pixel,uint sampleIndex) {
    uint quartet=sampleIndex>>2;
    uint tile=(((pixel.x^pixel.y)&1u)<<1)|(pixel.y&1u);
    uint bin=tile^((sampleIndex^Hash32(quartet))&3u);
    float offset=burley_shuffled_scrambled_sobol_1D(quartet,PathSeed(pixel,0,5));
    return min((bin+offset)*.25,asfloat(0x3f7fffff));
}
float RouletteSample(uint2 pixel, uint sampleIndex, uint vertex) {
    return burley_shuffled_scrambled_sobol_1D(sampleIndex, PathSeed(pixel, vertex, 6));
}
float2 CameraSample(uint2 pixel, uint sampleIndex) {
    return burley_shuffled_scrambled_sobol_2D(sampleIndex, PathSeed(pixel, 0, 0)) - .5;
}
