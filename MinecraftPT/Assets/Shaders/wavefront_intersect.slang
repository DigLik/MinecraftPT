#include "common.slang"
#include "wavefront_structs.slang"

// Set 0: Scene
RaytracingAccelerationStructure Scene : register(t0, space0);
[[vk::combinedImageSampler]]
[[vk::binding(3, 0)]]
Texture2DArray TexArray;

[[vk::combinedImageSampler]]
[[vk::binding(3, 0)]]
SamplerState TexArray_sampler;

StructuredBuffer<InstanceData> instances : register(t4, space0);
StructuredBuffer<MaterialData> materials : register(t5, space0);

// Set 1: Wavefront Queues
[[vk::binding(0, 1)]] RWStructuredBuffer<WavefrontCounters> counters;
[[vk::binding(1, 1)]] StructuredBuffer<CompactRay> inRayQueue;
[[vk::binding(3, 1)]] RWStructuredBuffer<HitRecord> hitRecords;

[shader("compute")]
[numthreads(64, 1, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    uint rayIdx = WavefrontLinearIndex(id);
    if (rayIdx >= counters[0].ActiveRayCount) return;

    CompactRay rayData = inRayQueue[rayIdx];

    RayQuery<RAY_FLAG_NONE> q;
    RayDesc ray;
    ray.Origin = rayData.Origin;
    ray.Direction = float3(rayData.Direction);
    ray.TMin = 0.0002;
    ray.TMax = 10000.0;

    // Без CULL_BACK_FACING_TRIANGLES, чтобы находить выходные грани воды и стекла (Type == 2.0)
    q.TraceRayInline(Scene, RAY_FLAG_NONE, 0xFF, ray);
    while (q.Proceed())
    {
        uint candInstId = q.CandidateInstanceID();
        uint candGeomIdx = q.CandidateGeometryIndex();
        uint candPrimId = q.CandidatePrimitiveIndex();

        InstanceData cInst = instances[candInstId];
        uint cBaseIndex = cInst.IndexOffset + ((candGeomIdx > 0) ? cInst.OpaqueIndexCount : 0) + (candPrimId * 3);
        vk::BufferPointer<Indices> cInds = vk::BufferPointer<Indices>(cInst.IndexAddress);
        vk::BufferPointer<Vertices> cVerts = vk::BufferPointer<Vertices>(cInst.VertexAddress);

        uint ci0 = uint(cInds.Get().i[cBaseIndex + 0]);
        ChunkVertex cv0 = cVerts.Get().v[cInst.VertexOffset + ci0];
        uint cPd = uint(cv0.packedData);
        int cTexIndex = int(cPd & 0xFF);
        MaterialData cMat = materials[cTexIndex];

        if (cMat.Type == 1.0)
        {
            if (!q.CandidateTriangleFrontFace())
            {
                continue;
            }
            float2 cuvs[4] = { float2(0,0), float2(0,1), float2(1,1), float2(1,0) };
            uint ci1 = uint(cInds.Get().i[cBaseIndex + 1]);
            uint ci2 = uint(cInds.Get().i[cBaseIndex + 2]);
            ChunkVertex cv1 = cVerts.Get().v[cInst.VertexOffset + ci1];
            ChunkVertex cv2 = cVerts.Get().v[cInst.VertexOffset + ci2];
            float2 cuv0 = cuvs[(cPd >> 8) & 0x3];
            float2 cuv1 = cuvs[(uint(cv1.packedData) >> 8) & 0x3];
            float2 cuv2 = cuvs[(uint(cv2.packedData) >> 8) & 0x3];
            float2 cBary = q.CandidateTriangleBarycentrics();
            float3 cbary3 = float3(1.0 - cBary.x - cBary.y, cBary.x, cBary.y);
            float2 cuv = cuv0 * cbary3.x + cuv1 * cbary3.y + cuv2 * cbary3.z;

            float4 cTexColor = TexArray.SampleLevel(TexArray_sampler, float3(cuv, float(cTexIndex)), 0.0);
            if (IsAlphaRejected(cMat, cTexColor.a))
            {
                continue;
            }
        }

        q.CommitNonOpaqueTriangleHit();
    }

    HitRecord hit;
    if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
    {
        float2 bary = q.CommittedTriangleBarycentrics();
        hit.HitDistance = q.CommittedRayT();
        hit.InstanceAndGeomId = (q.CommittedInstanceID() & 0x00FFFFFF) | (q.CommittedGeometryIndex() << 24);
        hit.PrimitiveId = q.CommittedPrimitiveIndex();
        hit.PackedBary = uint(clamp(bary.x, 0.0, 1.0) * 65535.0) | (uint(clamp(bary.y, 0.0, 1.0) * 65535.0) << 16);
    }
    else
    {
        hit.HitDistance = -1.0;
        hit.InstanceAndGeomId = 0;
        hit.PrimitiveId = 0;
        hit.PackedBary = 0;
    }

    hitRecords[rayIdx] = hit;
}
