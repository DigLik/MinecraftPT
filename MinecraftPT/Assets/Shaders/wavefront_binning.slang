#include "common.slang"
#include "atmosphere.slang"
#include "clouds.slang"
#include "wavefront_structs.slang"

// Set 0: Scene & Targets
[[vk::binding(1, 0)]] ConstantBuffer<AtmosphereParams> atmo : register(b1, space0);
ConstantBuffer<Camera> cam : register(b2, space0);

[[vk::binding(3, 0)]]
Texture2DArray TexArray;

[[vk::binding(3, 0)]]
SamplerState TexArray_sampler;

StructuredBuffer<InstanceData> instances : register(t4, space0);
StructuredBuffer<MaterialData> materials : register(t5, space0);

[[vk::binding(8, 0)]]
Texture2D<float4> TransmittanceLUT;

[[vk::binding(8, 0)]]
SamplerState TransmittanceLUT_sampler;

[[vk::binding(19, 0)]]
Texture2D<float4> SkyViewLUT;

[[vk::binding(19, 0)]]
SamplerState SkyViewLUT_sampler;

[[vk::image_format("rgba16f")]] RWTexture2D<float4> NoisyColorTarget : register(u6, space0);
[[vk::image_format("rgba16f")]] RWTexture2D<float4> ColorBeforeTransparencyTarget : register(u16, space0);

// Set 1: Wavefront Queues
[[vk::binding(0, 1)]] RWStructuredBuffer<WavefrontCounters> counters;
[[vk::binding(1, 1)]] StructuredBuffer<CompactRay> inRayQueue;
[[vk::binding(3, 1)]] StructuredBuffer<HitRecord> hitRecords;
[[vk::binding(4, 1)]] RWStructuredBuffer<uint> opaqueQueue;
[[vk::binding(5, 1)]] RWStructuredBuffer<uint> glassQueue;
[[vk::binding(7, 1)]] StructuredBuffer<PrimaryPathState> primaryPathStates;

[shader("compute")]
[numthreads(64, 1, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    uint rayIdx = WavefrontLinearIndex(id);
    if (rayIdx >= counters[0].ActiveRayCount) return;

    HitRecord hit = hitRecords[rayIdx];
    CompactRay rayData = inRayQueue[rayIdx];
    uint2 pixelCoord = uint2(rayData.PixelCoord & 0xFFFF, rayData.PixelCoord >> 16);

    if (hit.HitDistance < 0.0)
    {
        // Физическое небо + диск солнца/луны с предвычисленным весом MIS (PrevMisWeight) — без двойного счёта с NEE
        float3 rayDir = float3(rayData.Direction);
        float3 activeLightDir;
        float3 activeLightIrrad;
        GetActiveDirectLight(atmo, TransmittanceLUT, TransmittanceLUT_sampler, activeLightDir, activeLightIrrad);
        float3 skyColor = SampleAtmosphereSky(rayDir, atmo, SkyViewLUT, SkyViewLUT_sampler, TransmittanceLUT, TransmittanceLUT_sampler, float(rayData.PrevMisWeight));
        if ((atmo.CloudFlags & kCloudFlagSecRays) != 0u)
        {
            float3 skyFog = SampleSkyViewAtAltitude(SkyViewLUT, SkyViewLUT_sampler, rayDir, atmo.SunDirection, atmo.CameraAltitudeKm);
            float3 skyZenith = SampleSkyViewAtAltitude(SkyViewLUT, SkyViewLUT_sampler, float3(0.0, 0.0, 1.0), atmo.SunDirection, atmo.CameraAltitudeKm);
            float3 skyAmbient = lerp(skyFog, skyZenith, 0.75);
            float cloudDist;
            float3 cloudNormal;
            float3 cloudColor;
            if (TraceMinecraftClouds(rayData.Origin, rayDir, cam.ChunkPosition, cam.Time, 10000.0, 12, atmo, activeLightDir, activeLightIrrad, skyAmbient, skyFog, cloudDist, cloudNormal, cloudColor))
            {
                skyColor = cloudColor;
            }
        }
        uint curMedium = (rayData.PackedFlags >> 9) & 0xFF;
        if (curMedium > 0)
        {
            skyColor *= exp(-float3(materials[curMedium].AbsorptionRGB) * 30.0);
        }
        float3 radiance = min(float3(rayData.Throughput) * skyColor, float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance));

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
    else
    {
        uint instId = hit.InstanceAndGeomId & 0x00FFFFFF;
        uint geomIdx = hit.InstanceAndGeomId >> 24;
        InstanceData inst = instances[instId];
        uint baseIndex = inst.IndexOffset + ((geomIdx > 0) ? inst.OpaqueIndexCount : 0) + (hit.PrimitiveId * 3);

        vk::BufferPointer<Indices> inds = vk::BufferPointer<Indices>(inst.IndexAddress);
        vk::BufferPointer<Vertices> verts = vk::BufferPointer<Vertices>(inst.VertexAddress);

        uint i0 = uint(inds.Get().i[baseIndex + 0]);
        ChunkVertex v0 = verts.Get().v[inst.VertexOffset + i0];

        int texIndex = int(v0.packedData & 0xFF);
        MaterialData mat = materials[texIndex];

        // Вода и прозрачная часть стекла (Type == 2.0, alpha <= 0.85) уходят в glassQueue;
        // непрозрачные блоки и рамки стекла (alpha > 0.85) — в opaqueQueue.
        if (mat.Type == 2.0)
        {
            uint i1 = uint(inds.Get().i[baseIndex + 1]);
            uint i2 = uint(inds.Get().i[baseIndex + 2]);
            ChunkVertex v1 = verts.Get().v[inst.VertexOffset + i1];
            ChunkVertex v2 = verts.Get().v[inst.VertexOffset + i2];

            float u = float(hit.PackedBary & 0xFFFF) / 65535.0;
            float v = float(hit.PackedBary >> 16) / 65535.0;
            float3 bary = float3(1.0 - u - v, u, v);

            float2 uvs[4] = { float2(0,0), float2(0,1), float2(1,1), float2(1,0) };
            float2 uv0 = uvs[(uint(v0.packedData) >> 8) & 0x3];
            float2 uv1 = uvs[(uint(v1.packedData) >> 8) & 0x3];
            float2 uv2 = uvs[(uint(v2.packedData) >> 8) & 0x3];
            float2 uv = uv0 * bary.x + uv1 * bary.y + uv2 * bary.z;

            float alpha = TexArray.SampleLevel(TexArray_sampler, float3(uv, float(texIndex)), 0.0).a;
            if (IsAlphaRejected(mat, alpha))
            {
                uint glassSlot;
                InterlockedAdd(counters[0].GlassCount, 1, glassSlot);
                glassQueue[glassSlot] = rayIdx;
                return;
            }
        }

        uint slot;
        InterlockedAdd(counters[0].OpaqueCount, 1, slot);
        opaqueQueue[slot] = rayIdx;
    }
}
