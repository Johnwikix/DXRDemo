// 直接采样发光面只需检查朝向、发光贴图与覆盖。普通灯面不必再读取顶点。
// 保留混合透明度到可见性之后才相乘，避免改变随机阴影和反馈的采样顺序。
bool EmitterRadiance(Emitter light,float2 bary,float3 view,out float3 emission,out float cosine,out float opacity,
    bool keepZeroRadiance=false) {
    Material material=Materials[light.material];
    float facing=dot(light.normal,view);
    cosine=abs(facing);
    emission=material.emissive.rgb;
    opacity=1;
    if(material.flags.z==0 && facing<0) return false;
    [branch] if(material.emissiveMap.info.x>=0 || material.flags.x!=0) {
        Instance node; Vertex a,b,c;
        Triangle((uint)light.meta.z,(uint)light.meta.w,node,a,b,c);
        float3 w=float3(1-bary.x-bary.y,bary);
        float4 uv=a.uv*w.x+b.uv*w.y+c.uv*w.z;
        if(material.flags.x!=0) {
            float alpha=saturate(material.baseColor.a*Sample(material.baseMap,uv,0).a*(a.color.a*w.x+b.color.a*w.y+c.color.a*w.z));
            if(material.flags.x==1 && alpha<material.flags.y) return false;
            if(material.flags.x==2) opacity=alpha;
        }
        emission*=Sample(material.emissiveMap,uv,0).rgb;
    }
    // 光栅 GI 保留黑色纹素的可见性采样顺序与世界探针方向信息。
    return keepZeroRadiance || any(emission>0);
}
