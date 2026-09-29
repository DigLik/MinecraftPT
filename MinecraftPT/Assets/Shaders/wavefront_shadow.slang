#include "common.slang"
#include "wavefront_structs.slang"

// Set 0: Scene & Output Targets
RaytracingAccelerationStructure Scene : register(t0, space0);
[[vk::combinedImageSampler]]
[[vk::binding(3, 0)]]
Texture2DArray TexArray;

[[vk::combinedImageSampler]]
[[vk::binding(3, 0)]]
SamplerState TexArray_sampler;

StructuredBuffer<InstanceData> instances : register(t4, space0);
StructuredBuffer<MaterialData> materials : register(t5, space0);
[[vk::image_format("rgba16f")]] RWTexture2D<float4> NoisyColorTarget : register(u6, space0);
[[vk::image_format("rgba16f")]] RWTexture2D<float4> ColorBeforeTransparencyTarget : register(u16, space0);

// Set 1: Wavefront Queues
[[vk::binding(0, 1)]] RWStructuredBuffer<WavefrontCounters> counters;
[[vk::binding(6, 1)]] StructuredBuffer<ShadowRay> shadowQueue;
[[vk::binding(7, 1)]] StructuredBuffer<PrimaryPathState> primaryPathStates;

float3 TraceShadowTransmittance(float3 origin, float3 dir, uint startMedium, float maxDist)
{
    float3 transmittance = float3(1.0, 1.0, 1.0);
    float3 currOrigin = origin;
    float remainingDist = maxDist;
    uint curMedium = startMedium;

    for (int step = 0; step < 16; step++)
    {
        if (remainingDist <= 0.0001) break;

        RayDesc ray;
        ray.Origin = currOrigin;
        ray.Direction = dir;
        ray.TMin = 0.00005;
        ray.TMax = remainingDist;

        // Без ACCEPT_FIRST_HIT (нужно ближайшее Translucent-пересечение для точного порядка Бера–Ламберта)
        // и без CULL_BACK_FACING (нужны и входные, и выходные грани воды/стекла).
        RayQuery<RAY_FLAG_SKIP_CLOSEST_HIT_SHADER> q;
        q.TraceRayInline(Scene, RAY_FLAG_SKIP_CLOSEST_HIT_SHADER, 0xFF, ray);
        while (q.Proceed())
        {
            uint sInstId = q.CandidateInstanceID();
            uint sGeomIdx = q.CandidateGeometryIndex();
            uint sPrimId = q.CandidatePrimitiveIndex();
            InstanceData sInst = instances[sInstId];
            uint sBaseIndex = sInst.IndexOffset + ((sGeomIdx > 0) ? sInst.OpaqueIndexCount : 0) + (sPrimId * 3);
            vk::BufferPointer<Indices> sInds = vk::BufferPointer<Indices>(sInst.IndexAddress);
            vk::BufferPointer<Vertices> sVerts = vk::BufferPointer<Vertices>(sInst.VertexAddress);
            uint sI0 = uint(sInds.Get().i[sBaseIndex + 0]);
            ChunkVertex sV0 = sVerts.Get().v[sInst.VertexOffset + sI0];
            uint sPd = uint(sV0.packedData);
            int sTexIdx = int(sPd & 0xFF);
            MaterialData sMat = materials[sTexIdx];

            if (sMat.Type == 1.0)
            {
                float2 suvs[4] = { float2(0,0), float2(0,1), float2(1,1), float2(1,0) };
                uint sI1 = uint(sInds.Get().i[sBaseIndex + 1]);
                uint sI2 = uint(sInds.Get().i[sBaseIndex + 2]);
                ChunkVertex sV1 = sVerts.Get().v[sInst.VertexOffset + sI1];
                ChunkVertex sV2 = sVerts.Get().v[sInst.VertexOffset + sI2];
                float2 suv0 = suvs[(sPd >> 8) & 0x3];
                float2 suv1 = suvs[(uint(sV1.packedData) >> 8) & 0x3];
                float2 suv2 = suvs[(uint(sV2.packedData) >> 8) & 0x3];
                float2 sBary = q.CandidateTriangleBarycentrics();
                float3 sbary3 = float3(1.0 - sBary.x - sBary.y, sBary.x, sBary.y);
                float2 suv = suv0 * sbary3.x + suv1 * sbary3.y + suv2 * sbary3.z;

                float alpha = TexArray.SampleLevel(TexArray_sampler, float3(suv, float(sTexIdx)), 0.0).a;
                if (IsAlphaRejected(sMat, alpha))
                {
                    continue;
                }
                q.CommitNonOpaqueTriangleHit();
                q.Abort();
                return float3(0.0, 0.0, 0.0);
            }

            q.CommitNonOpaqueTriangleHit();
        }

        if (q.CommittedStatus() != COMMITTED_TRIANGLE_HIT)
        {
            return transmittance;
        }

        float hitT = q.CommittedRayT();
        uint instId = q.CommittedInstanceID();
        uint geomIdx = q.CommittedGeometryIndex();
        uint primId = q.CommittedPrimitiveIndex();
        InstanceData inst = instances[instId];
        uint baseIndex = inst.IndexOffset + ((geomIdx > 0) ? inst.OpaqueIndexCount : 0) + (primId * 3);
        vk::BufferPointer<Indices> inds = vk::BufferPointer<Indices>(inst.IndexAddress);
        vk::BufferPointer<Vertices> verts = vk::BufferPointer<Vertices>(inst.VertexAddress);
        uint i0 = uint(inds.Get().i[baseIndex + 0]);
        uint i1 = uint(inds.Get().i[baseIndex + 1]);
        uint i2 = uint(inds.Get().i[baseIndex + 2]);
        ChunkVertex v0 = verts.Get().v[inst.VertexOffset + i0];
        ChunkVertex v1 = verts.Get().v[inst.VertexOffset + i1];
        ChunkVertex v2 = verts.Get().v[inst.VertexOffset + i2];
        uint pd = uint(v0.packedData);
        int texIndex = int(pd & 0xFF);
        MaterialData mat = materials[texIndex];

        if (curMedium > 0)
        {
            transmittance *= exp(-float3(materials[curMedium].AbsorptionRGB) * hitT);
        }

        if (mat.Type != 2.0)
        {
            return float3(0.0, 0.0, 0.0);
        }

        float2 uvs[4] = { float2(0,0), float2(0,1), float2(1,1), float2(1,0) };
        float2 bary = q.CommittedTriangleBarycentrics();
        float3 bary3 = float3(1.0 - bary.x - bary.y, bary.x, bary.y);
        float2 uv = uvs[(pd >> 8) & 0x3] * bary3.x +
                    uvs[(uint(v1.packedData) >> 8) & 0x3] * bary3.y +
                    uvs[(uint(v2.packedData) >> 8) & 0x3] * bary3.z;
        float4 texColor = TexArray.SampleLevel(TexArray_sampler, float3(uv, float(texIndex)), 0.0);
        // Для Translucent (Type == 2.0): alpha > 0.85 — непрозрачная рамка стекла (полная тень)
        if (!IsAlphaRejected(mat, texColor.a))
        {
            return float3(0.0, 0.0, 0.0);
        }

        float3 p0 = float3(v0.x, v0.y, v0.z);
        float3 p1 = float3(v1.x, v1.y, v1.z);
        float3 p2 = float3(v2.x, v2.y, v2.z);
        float3 geomNormal = normalize(cross(p1 - p0, p2 - p0));
        bool entering = (dot(dir, geomNormal) < 0.0);

        float3 absRgb = float3(mat.AbsorptionRGB);
        if (entering && (absRgb.r + absRgb.g + absRgb.b) <= 0.05)
        {
            float3 linearTint = pow(texColor.rgb, 2.2);
            transmittance *= lerp(float3(1.0, 1.0, 1.0), linearTint, saturate(texColor.a));
        }

        if (entering)
        {
            curMedium = uint(texIndex);
        }
        else if (curMedium == uint(texIndex))
        {
            curMedium = 0;
        }

        if (max(transmittance.r, max(transmittance.g, transmittance.b)) < 0.004)
        {
            return float3(0.0, 0.0, 0.0);
        }

        float stepDist = hitT + 0.0005;
        currOrigin += dir * stepDist;
        remainingDist -= stepDist;
    }

    return transmittance;
}

[shader("compute")]
[numthreads(64, 1, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    uint idx = WavefrontLinearIndex(id);
    if (idx >= counters[0].ShadowCount) return;

    ShadowRay sRay = shadowQueue[idx];
    uint2 pixelCoord = uint2(sRay.PixelCoord & 0xFFFF, sRay.PixelCoord >> 16);
    uint startMedium = (sRay.Pad >> 1u) & 0xFFu;

    float3 transmittance = TraceShadowTransmittance(sRay.Origin, float3(sRay.Direction), startMedium, float(sRay.TMax));
    if (max(transmittance.r, max(transmittance.g, transmittance.b)) > 0.0)
    {
        float3 radiance = min(float3(sRay.Radiance) * transmittance, float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance));
        float4 currColor = NoisyColorTarget[pixelCoord];
        NoisyColorTarget[pixelCoord] = float4(min(currColor.rgb + radiance, float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance)), 1.0);

        uint2 launchDim;
        NoisyColorTarget.GetDimensions(launchDim.x, launchDim.y);
        PrimaryPathState pState = primaryPathStates[pixelCoord.y * launchDim.x + pixelCoord.x];
        float3 cbtRad = ((pState.Flags & 1u) != 0u)
            ? min(radiance * float3(pState.NoGlassScale), float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance))
            : radiance;
        float4 currCbt = ColorBeforeTransparencyTarget[pixelCoord];
        ColorBeforeTransparencyTarget[pixelCoord] = float4(min(currCbt.rgb + cbtRad, float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance)), 1.0);
    }
}
