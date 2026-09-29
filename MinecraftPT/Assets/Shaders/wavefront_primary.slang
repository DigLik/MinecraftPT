#include "common.slang"
#include "atmosphere.slang"
#include "clouds.slang"
#include "water.slang"
#include "wavefront_structs.slang"

// Set 0: Scene, Constants, G-Buffers
RaytracingAccelerationStructure Scene : register(t0, space0);
[[vk::binding(1, 0)]] ConstantBuffer<AtmosphereParams> atmo : register(b1, space0);
ConstantBuffer<Camera> cam : register(b2, space0);

[[vk::binding(3, 0)]]
Texture2DArray TexArray;

[[vk::binding(3, 0)]]
SamplerState TexArray_sampler;

[[vk::binding(8, 0)]]
Texture2D<float4> TransmittanceLUT;

[[vk::binding(8, 0)]]
SamplerState TransmittanceLUT_sampler;

[[vk::binding(19, 0)]]
Texture2D<float4> SkyViewLUT;

[[vk::binding(19, 0)]]
SamplerState SkyViewLUT_sampler;

[[vk::binding(20, 0)]]
Texture2DArray NormalTexArray;

[[vk::binding(20, 0)]]
SamplerState NormalTexArray_sampler;

[[vk::binding(21, 0)]]
Texture2DArray SpecularTexArray;

[[vk::binding(21, 0)]]
SamplerState SpecularTexArray_sampler;

[[vk::combinedImageSampler]]
[[vk::binding(22, 0)]]
Texture2DArray StbnTexArray;

[[vk::binding(23, 0)]]
Texture3D<float4> AerialPerspectiveLUT;

[[vk::binding(23, 0)]]
SamplerState AerialPerspectiveLUT_sampler;

StructuredBuffer<InstanceData> instances : register(t4, space0);
StructuredBuffer<MaterialData> materials : register(t5, space0);

[[vk::image_format("rgba16f")]] RWTexture2D<float4> NoisyColorTarget : register(u6, space0);
[[vk::image_format("rgba16f")]] RWTexture2D<float4> NormalTarget : register(u7, space0);
[[vk::image_format("rgba16f")]] RWTexture2D<float4> AlbedoTarget : register(u9, space0);
[[vk::image_format("rgba16f")]] RWTexture2D<float4> SpecularAlbedoTarget : register(u10, space0);
[[vk::image_format("rg16f")]]   RWTexture2D<float2> MotionVectorsTarget : register(u11, space0);
[[vk::image_format("r32f")]]    RWTexture2D<float>  DepthTarget : register(u12, space0);
[[vk::image_format("rg16f")]]   RWTexture2D<float2> SpecularMotionVectorsTarget : register(u13, space0);
[[vk::image_format("r16f")]]    RWTexture2D<float>  SpecularHitDistanceTarget : register(u14, space0);
[[vk::image_format("r16f")]]    RWTexture2D<float>  BiasCurrentColorHintTarget : register(u15, space0);
[[vk::image_format("rgba16f")]] RWTexture2D<float4> ColorBeforeTransparencyTarget : register(u16, space0);

// Set 1: Wavefront Queues
[[vk::binding(0, 1)]] RWStructuredBuffer<WavefrontCounters> counters;
[[vk::binding(1, 1)]] RWStructuredBuffer<CompactRay> rayQueuePing;
[[vk::binding(7, 1)]] RWStructuredBuffer<PrimaryPathState> primaryPathStates;

struct SurfaceHit
{
    float3 Position;
    float3 GeomNormal;
    float3 Normal;
    float2 UV;
    float4 TexColor;
    float Roughness;
    float Metallic;
    float DielectricF0;
    float Emission;
    MaterialData Mat;
    int TexIndex;
};

// Единая компактная распаковка треугольника и текстур с рельефом и свойствами LabPBR
SurfaceHit UnpackSurfaceHit(uint instId, uint geomIdx, uint primId, float2 bary)
{
    InstanceData inst = instances[instId];
    uint baseIndex = inst.IndexOffset + ((geomIdx > 0) ? inst.OpaqueIndexCount : 0) + (primId * 3);

    vk::BufferPointer<Vertices> verts = vk::BufferPointer<Vertices>(inst.VertexAddress);
    vk::BufferPointer<Indices> inds = vk::BufferPointer<Indices>(inst.IndexAddress);

    uint i0 = uint(inds.Get().i[baseIndex + 0]);
    uint i1 = uint(inds.Get().i[baseIndex + 1]);
    uint i2 = uint(inds.Get().i[baseIndex + 2]);

    ChunkVertex v0 = verts.Get().v[inst.VertexOffset + i0];
    ChunkVertex v1 = verts.Get().v[inst.VertexOffset + i1];
    ChunkVertex v2 = verts.Get().v[inst.VertexOffset + i2];

    float3 p0 = float3(v0.x, v0.y, v0.z);
    float3 p1 = float3(v1.x, v1.y, v1.z);
    float3 p2 = float3(v2.x, v2.y, v2.z);

    float3 geomNormal = normalize(cross(p1 - p0, p2 - p0));

    uint pd = uint(v0.packedData);
    int texIndex = int(pd & 0xFF);
    uint tintType = (pd >> 10) & 0x3;
    uint overlayCode = (pd >> 12) & 0xF;
    int overlayTexIndex = overlayCode > 0 ? (int(overlayCode) - 1) : -1;

    float2 uvs[4] = { float2(0, 0), float2(0, 1), float2(1, 1), float2(1, 0) };
    float3 bary3 = float3(1.0 - bary.x - bary.y, bary.x, bary.y);
    float2 uv0 = uvs[(uint(v0.packedData) >> 8) & 0x3];
    float2 uv1 = uvs[(uint(v1.packedData) >> 8) & 0x3];
    float2 uv2 = uvs[(uint(v2.packedData) >> 8) & 0x3];
    float2 uv = uv0 * bary3.x + uv1 * bary3.y + uv2 * bary3.z;

    float4 baseTint = float4(1.0, 1.0, 1.0, 1.0);
    float4 overTint = float4(1.0, 1.0, 1.0, 1.0);
    if (tintType == 1) baseTint = float4(145.0 / 255.0, 189.0 / 255.0, 89.0 / 255.0, 1.0);
    else if (tintType == 2) overTint = float4(145.0 / 255.0, 189.0 / 255.0, 89.0 / 255.0, 1.0);
    else if (tintType == 3) baseTint = float4(72.0 / 255.0, 181.0 / 255.0, 72.0 / 255.0, 1.0);

    float4 texColor = TexArray.SampleLevel(TexArray_sampler, float3(uv, float(texIndex)), 0.0) * baseTint;
    if (overlayTexIndex >= 0)
    {
        float4 overlayTex = TexArray.SampleLevel(TexArray_sampler, float3(uv, float(overlayTexIndex)), 0.0);
        if (overlayTex.a > 0.5) texColor = overlayTex * overTint;
    }
    texColor.rgb = pow(texColor.rgb, 2.2);

    // Чтение LabPBR рельефа (Normal) без ветвлений
    float4 normData = NormalTexArray.SampleLevel(NormalTexArray_sampler, float3(uv, float(texIndex)), 0.0);
    float2 normXY = normData.rg * 2.0 - 1.0;
    float normZ = sqrt(saturate(1.0 - dot(normXY, normXY)));
    float3 t, b;
    BuildTriangleTBN(p0, p1, p2, uv0, uv1, uv2, geomNormal, t, b);
    float3 perturbedNormal = normalize(t * normXY.x + b * normXY.y + geomNormal * normZ);
    if (dot(perturbedNormal, geomNormal) < 0.2)
    {
        perturbedNormal = normalize(perturbedNormal + geomNormal * 0.5);
    }

    // Чтение LabPBR / oldPBR свойств (Specular)
    float4 specData = SpecularTexArray.SampleLevel(SpecularTexArray_sampler, float3(uv, float(texIndex)), 0.0);
    float roughness = clamp(1.0 - specData.r, 0.02, 1.0);
    float metallic = (specData.g >= 0.4) ? 1.0 : 0.0;
    float dielectricF0 = (metallic < 0.5 && specData.g > 0.001) ? clamp(specData.g, 0.0, 0.25) : 0.04;

    // В oldPBR / vanilla-pbr: B = эмиссия. В LabPBR: A (1..254) = эмиссия, а 0 и 255 = отсутствие эмиссии.
    float emission = specData.b * 10.0;
    if (specData.a > 0.001 && specData.a < (254.5 / 255.0))
    {
        emission = max(emission, specData.a * 10.0);
    }

    SurfaceHit hit;
    hit.Position = p0 * bary3.x + p1 * bary3.y + p2 * bary3.z;
    hit.GeomNormal = geomNormal;
    hit.Normal = perturbedNormal;
    hit.UV = uv;
    hit.TexColor = texColor;
    hit.Roughness = roughness;
    hit.Metallic = metallic;
    hit.DielectricF0 = dielectricF0;
    hit.Emission = emission;
    hit.Mat = materials[texIndex];
    hit.TexIndex = texIndex;
    return hit;
}

// Отсортированная по дистанции аппаратная трассировка прозрачных/цветных теней (Бер–Ламберт + тонирование Translucent)
float3 TraceShadowTransmittance(float3 origin, float3 dir, uint startMedium, float maxDist = 10000.0)
{
    float3 transmittance = float3(1.0, 1.0, 1.0);
    float3 currOrigin = origin;
    float remainingDist = maxDist;
    uint curMedium = startMedium;

    for (int step = 0; step < 16; step++)
    {
        if (remainingDist <= 0.0001) break;

        RayDesc sRay;
        sRay.Origin = currOrigin;
        sRay.Direction = dir;
        sRay.TMin = 0.00005;
        sRay.TMax = remainingDist;

        RayQuery<RAY_FLAG_SKIP_CLOSEST_HIT_SHADER> sq;
        sq.TraceRayInline(Scene, RAY_FLAG_SKIP_CLOSEST_HIT_SHADER, 0xFF, sRay);
        while (sq.Proceed())
        {
            uint instId = sq.CandidateInstanceID();
            uint geomIdx = sq.CandidateGeometryIndex();
            uint primId = sq.CandidatePrimitiveIndex();
            InstanceData cInst = instances[instId];
            uint cBaseIndex = cInst.IndexOffset + ((geomIdx > 0) ? cInst.OpaqueIndexCount : 0) + (primId * 3);
            vk::BufferPointer<Indices> cInds = vk::BufferPointer<Indices>(cInst.IndexAddress);
            vk::BufferPointer<Vertices> cVerts = vk::BufferPointer<Vertices>(cInst.VertexAddress);
            uint ci0 = uint(cInds.Get().i[cBaseIndex + 0]);
            ChunkVertex cv0 = cVerts.Get().v[cInst.VertexOffset + ci0];
            uint cPd = uint(cv0.packedData);
            int cTexIndex = int(cPd & 0xFF);
            MaterialData cMat = materials[cTexIndex];

            if (cMat.Type == 1.0)
            {
                float2 cuvs[4] = { float2(0,0), float2(0,1), float2(1,1), float2(1,0) };
                uint ci1 = uint(cInds.Get().i[cBaseIndex + 1]);
                uint ci2 = uint(cInds.Get().i[cBaseIndex + 2]);
                ChunkVertex cv1 = cVerts.Get().v[cInst.VertexOffset + ci1];
                ChunkVertex cv2 = cVerts.Get().v[cInst.VertexOffset + ci2];
                float2 cuv0 = cuvs[(cPd >> 8) & 0x3];
                float2 cuv1 = cuvs[(uint(cv1.packedData) >> 8) & 0x3];
                float2 cuv2 = cuvs[(uint(cv2.packedData) >> 8) & 0x3];
                float2 cBary = sq.CandidateTriangleBarycentrics();
                float3 cbary3 = float3(1.0 - cBary.x - cBary.y, cBary.x, cBary.y);
                float2 cuv = cuv0 * cbary3.x + cuv1 * cbary3.y + cuv2 * cbary3.z;

                float alpha = TexArray.SampleLevel(TexArray_sampler, float3(cuv, float(cTexIndex)), 0.0).a;
                if (IsAlphaRejected(cMat, alpha)) continue;
                sq.CommitNonOpaqueTriangleHit();
                sq.Abort();
                return float3(0.0, 0.0, 0.0);
            }

            sq.CommitNonOpaqueTriangleHit();
        }

        if (sq.CommittedStatus() != COMMITTED_TRIANGLE_HIT)
        {
            return transmittance;
        }

        float hitT = sq.CommittedRayT();
        SurfaceHit hit = UnpackSurfaceHit(sq.CommittedInstanceID(), sq.CommittedGeometryIndex(), sq.CommittedPrimitiveIndex(), sq.CommittedTriangleBarycentrics());

        if (curMedium > 0)
        {
            transmittance *= exp(-float3(materials[curMedium].AbsorptionRGB) * hitT);
        }

        // Непрозрачный блок или непрозрачная рамка стекла (alpha > 0.85) — полная тень
        if (hit.Mat.Type != 2.0 || !IsAlphaRejected(hit.Mat, hit.TexColor.a))
        {
            return float3(0.0, 0.0, 0.0);
        }

        bool entering = (dot(dir, hit.GeomNormal) < 0.0);
        float3 absRgb = float3(hit.Mat.AbsorptionRGB);
        if (entering && (absRgb.r + absRgb.g + absRgb.b) <= 0.05)
        {
            // hit.TexColor.rgb уже переведён в линейное пространство в UnpackSurfaceHit
            transmittance *= lerp(float3(1.0, 1.0, 1.0), hit.TexColor.rgb, saturate(hit.TexColor.a));
        }

        if (entering)
        {
            curMedium = uint(hit.TexIndex);
        }
        else if (curMedium == uint(hit.TexIndex))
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

// Удерживает возмущённую нормаль воды в верхней полусфере геометрической грани,
// чтобы отражение/преломление на пологих углах не уходило под поверхность.
float3 ClampNormalForGrazingRay(float3 shadingNormal, float3 gN, float3 rayDir)
{
    float3 N = (dot(shadingNormal, gN) < 0.0) ? -shadingNormal : shadingNormal;
    for (int iter = 0; iter < 3; ++iter)
    {
        float3 r = reflect(rayDir, N);
        if (dot(-rayDir, N) > 0.01 && dot(r, gN) > 0.001)
        {
            return N;
        }
        N = normalize(lerp(N, gN, 0.5));
    }
    float3 rFinal = reflect(rayDir, N);
    return (dot(-rayDir, N) > 0.01 && dot(rFinal, gN) > 0.001) ? N : gN;
}

// Небо из SkyViewLUT + диск солнца/луны + звёзды + 3D облака Minecraft (разделённые skyAmbient и skyFog)
float3 SampleSkyWithCloudsEx(
    float3 rayOriginRel,
    float3 rayDir,
    float maxTerrainDist,
    int maxSteps,
    float3 activeLightDir,
    float3 activeLightIrrad,
    float includeSunDiscWeight,
    out bool hitCloud,
    out float outCloudDist,
    out float3 outCloudNormal)
{
    hitCloud = false;
    outCloudDist = 0.0;
    outCloudNormal = -rayDir;

    float3 sky = SampleAtmosphereSky(rayDir, atmo, SkyViewLUT, SkyViewLUT_sampler, TransmittanceLUT, TransmittanceLUT_sampler, includeSunDiscWeight);
    if ((atmo.CloudFlags & kCloudFlagEnabled) != 0u && maxSteps > 0)
    {
        float3 skyFog = SampleSkyViewAtAltitude(SkyViewLUT, SkyViewLUT_sampler, rayDir, atmo.SunDirection, atmo.CameraAltitudeKm);
        float3 skyZenith = SampleSkyViewAtAltitude(SkyViewLUT, SkyViewLUT_sampler, float3(0.0, 0.0, 1.0), atmo.SunDirection, atmo.CameraAltitudeKm);
        float3 skyAmbient = lerp(skyFog, skyZenith, 0.75);
        float cloudDist;
        float3 cloudNormal;
        float3 cloudColor;
        if (TraceMinecraftClouds(rayOriginRel, rayDir, cam.ChunkPosition, cam.Time, maxTerrainDist, maxSteps, atmo, activeLightDir, activeLightIrrad, skyAmbient, skyFog, cloudDist, cloudNormal, cloudColor))
        {
            hitCloud = true;
            outCloudDist = cloudDist;
            outCloudNormal = cloudNormal;
            return cloudColor;
        }
    }
    return sky;
}

float3 SampleSkyWithClouds(float3 rayOriginRel, float3 rayDir, float maxTerrainDist, int maxSteps, float3 activeLightDir, float3 activeLightIrrad, float includeSunDiscWeight)
{
    bool hitCloud;
    float cloudDist;
    float3 cloudNormal;
    return SampleSkyWithCloudsEx(rayOriginRel, rayDir, maxTerrainDist, maxSteps, activeLightDir, activeLightIrrad, includeSunDiscWeight, hitCloud, cloudDist, cloudNormal);
}

static const float kSkySpecHitDistance = 65504.0;
static const float kMaxFiniteSpecHitDistance = 65000.0;
static const float kWaterBiasCurrentColorHint = 0.22;

// Безопасный вектор движения между позицией текущего и предыдущего кадра (MvecScale = (1, 1))
float2 ComputeWorldMotionVector(float3 currPos, float3 prevPos, float2 fallbackMV)
{
    float4 currClip = mul(cam.ViewProj, float4(currPos, 1.0));
    float4 prevClip = mul(cam.PrevViewProj, float4(prevPos, 1.0));
    if (currClip.w > 1e-4 && prevClip.w > 1e-4)
    {
        float2 mv = (prevClip.xy / prevClip.w - currClip.xy / currClip.w) * 0.5;
        return clamp(mv, float2(-0.5, -0.5), float2(0.5, 0.5));
    }
    return fallbackMV;
}

// Вращательный вектор движения неба/облаков на бесконечности (без трансляции камеры)
float2 ComputeSkyMotionVector(float3 dir)
{
    float4 currClip = mul(cam.ViewProj, float4(dir, 0.0));
    float4 prevClip = mul(cam.PrevViewProj, float4(dir, 0.0));
    if (currClip.w > 1e-4 && prevClip.w > 1e-4)
    {
        float2 mv = (prevClip.xy / prevClip.w - currClip.xy / currClip.w) * 0.5;
        return clamp(mv, float2(-0.5, -0.5), float2(0.5, 0.5));
    }
    return float2(0.0, 0.0);
}

// Универсальный расчет освещения поверхности (отражения на стекле/воде)
float3 EvaluateSurfaceLighting(SurfaceHit hit, float3 hitWorldPos, float3 viewDir, float3 activeLightDir, float3 activeLightIrrad, float3 skyColor, uint startMedium)
{
    float geomNdotL = dot(hit.GeomNormal, activeLightDir);
    float NdotL = max(dot(hit.Normal, activeLightDir), 0.0);
    float3 directLight = float3(0.0, 0.0, 0.0);

    float r0 = (float(hit.Mat.Ior) > 1.0) ? pow((1.0 - float(hit.Mat.Ior)) / (1.0 + float(hit.Mat.Ior)), 2.0) : 0.04;
    float dielectricBase = max(r0, hit.DielectricF0);
    float3 f0 = lerp(float3(dielectricBase, dielectricBase, dielectricBase), hit.TexColor.rgb, hit.Metallic);
    float effRough = max(hit.Roughness, 0.02);
    float NdotV = max(dot(hit.Normal, viewDir), 0.001);
    half2 ab = EnvBRDFApproxLazarov(effRough, NdotV);
    float3 msScale = EvalGGXMultiScatterScale(f0, ab);
    float3 kD = EvalMultiScatterDiffuseWeight(f0, ab, hit.Metallic);

    float activeLightMax = max(activeLightIrrad.r, max(activeLightIrrad.g, activeLightIrrad.b));
    if (activeLightMax > 1e-5 && geomNdotL > 0.0001 && NdotL > 0.0)
    {
        float3 transmittance = TraceShadowTransmittance(hitWorldPos + hit.GeomNormal * 0.0008, activeLightDir, startMedium);
        if (max(transmittance.r, max(transmittance.g, transmittance.b)) > 0.0)
        {
            if ((atmo.CloudFlags & kCloudFlagShadows) != 0u)
            {
                transmittance *= TraceCloudShadow(hitWorldPos, cam.ChunkPosition, cam.Time, activeLightDir, atmo);
            }
            float3 sunLightColor = activeLightIrrad * transmittance;
            float3 diffuseBRDF = kD * (hit.TexColor.rgb / kPi);
            float3 specBRDF = EvalCookTorranceSpec(hit.Normal, viewDir, activeLightDir, effRough, f0) * msScale;
            directLight = (diffuseBRDF + specBRDF) * sunLightColor * NdotL;
        }
    }

    float skyFactor = clamp(hit.Normal.z * 0.5 + 0.5, 0.1, 1.0);
    float3 ambientSky = kD * (hit.TexColor.rgb / kPi) * skyColor * skyFactor * 1.5;
    float3 emission = hit.TexColor.rgb * hit.Emission;

    return min(emission + directLight + ambientSky, float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance));
}

[shader("compute")]
[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    uint2 launchIndex = id.xy;
    uint2 launchDim;
    NoisyColorTarget.GetDimensions(launchDim.x, launchDim.y);
    if (launchIndex.x >= launchDim.x || launchIndex.y >= launchDim.y) return;

    float2 pixelCenter = float2(launchIndex) + 0.5;
    float2 inUV = pixelCenter / float2(launchDim);
    float2 crd = inUV * 2.0 - 1.0;

    if (cam.JitterX != 0.0 || cam.JitterY != 0.0)
    {
        crd += float2(cam.JitterX, cam.JitterY) * (2.0 / float2(launchDim));
    }

    float4 target = mul(cam.InverseViewProj, float4(crd.x, crd.y, 1.0, 1.0));
    float3 baseRayDir = normalize(target.xyz / target.w - cam.LocalPosition);
    float3 rayOrigin = cam.LocalPosition;

    RayQuery<RAY_FLAG_CULL_BACK_FACING_TRIANGLES> q;
    RayDesc ray;
    ray.Origin = rayOrigin;
    ray.Direction = baseRayDir;
    ray.TMin = 0.0;
    ray.TMax = 10000.0;

    q.TraceRayInline(Scene, RAY_FLAG_CULL_BACK_FACING_TRIANGLES, 0xFF, ray);
    while (q.Proceed())
    {
        // Стекло коммитим всегда (преломление считается ниже), cutout-листву без OMM — по альфе
        SurfaceHit cand = UnpackSurfaceHit(q.CandidateInstanceID(), q.CandidateGeometryIndex(), q.CandidatePrimitiveIndex(), q.CandidateTriangleBarycentrics());
        if (cand.Mat.Type == 1.0 && IsAlphaRejected(cand.Mat, cand.TexColor.a)) continue;
        q.CommitNonOpaqueTriangleHit();
    }

    float3 activeLightDir;
    float3 activeLightIrrad;
    GetActiveDirectLight(atmo, TransmittanceLUT, TransmittanceLUT_sampler, activeLightDir, activeLightIrrad);
    float3 skyColor = SampleSkyViewAtAltitude(SkyViewLUT, SkyViewLUT_sampler, float3(0.0, 0.0, 1.0), atmo.SunDirection, atmo.CameraAltitudeKm);
    // Физическая модуляция подводного рассеяния реальным светом неба и солнца/луны (днём ~1.0, ночью ~0.01)
    float downwellingLuma = dot(skyColor + activeLightIrrad * max(activeLightDir.z, 0.0) * 0.18, float3(0.2126, 0.7152, 0.0722));
    float3 waterFogColor = float3(0.015, 0.07, 0.11) * clamp(downwellingLuma, 0.0, 1.5);

    if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
    {
        float hitT = q.CommittedRayT();
        float2 bary = q.CommittedTriangleBarycentrics();
        SurfaceHit primHit = UnpackSurfaceHit(q.CommittedInstanceID(), q.CommittedGeometryIndex(), q.CommittedPrimitiveIndex(), bary);

        float3 normal = primHit.Normal;
        float4 texColor = primHit.TexColor;
        MaterialData mat = primHit.Mat;
        float3 currentHitPos = rayOrigin + baseRayDir * hitT;

        bool isPrimaryWater = (mat.Type == 2.0) && ((mat.Pad & 1u) != 0u);
        if (isPrimaryWater)
        {
            normal = PerturbWaterNormal(currentHitPos, primHit.GeomNormal, cam.ChunkPosition, cam.Time, hitT, -baseRayDir, atmo);
        }

        uint curMedium = cam.CameraMediumId;
        float n1 = (curMedium > 0) ? cam.CameraMediumIor : 1.0;
        if (n1 <= 0.0) n1 = 1.0;

        float3 camAbsorption = float3(1.0, 1.0, 1.0);
        if (curMedium > 0)
        {
            camAbsorption = exp(-float3(materials[curMedium].AbsorptionRGB) * hitT);
        }

        bool isGlass = (mat.Type == 2.0) && (texColor.a <= 0.85);
        bool isPrimaryWaterAnimated = isPrimaryWater && (atmo.WaterRippleEnabled != 0u) && (atmo.WaterRippleStrength > 0.0001);
        float3 glassReflection = float3(0.0, 0.0, 0.0);
        float3 glassThroughput = camAbsorption;
        float3 specReflectedColor = float3(0.0, 0.0, 0.0);
        float glassF = 0.04;
        float3 glassNormal = normal;
        float3 glassHitPos = currentHitPos;
        float3 glassSpecDir = reflect(baseRayDir, normal);
        float specHitT = 0.0;
        bool specHitSky = false;
        bool hitSkyBehindGlass = false;
        uint insideMedium = curMedium;
        float3 refrRayDir = baseRayDir;

        if (mat.Type == 2.0 && texColor.a > 0.85)
        {
            primHit.Roughness = 0.85;
            primHit.Metallic = 0.0;
        }

        if (isGlass)
        {
            {
                bool isInsideCurMedium = (curMedium == (uint)primHit.TexIndex);
                float3 gN = (dot(baseRayDir, primHit.GeomNormal) < 0.0) ? primHit.GeomNormal : -primHit.GeomNormal;
                bool entering = !isInsideCurMedium && (dot(baseRayDir, primHit.GeomNormal) < 0.0);
                float3 N = ClampNormalForGrazingRay(normal, gN, baseRayDir);
                glassNormal = N;
                
                float mediumN1 = isInsideCurMedium ? ((float(mat.Ior) > 1.0) ? float(mat.Ior) : 1.333) : n1;
                float mediumN2 = isInsideCurMedium ? 1.0 : ((float(mat.Ior) > 1.0) ? float(mat.Ior) : 1.333);
                float eta = mediumN1 / mediumN2;

                float cosTheta = saturate(dot(-baseRayDir, N));
                glassF = EvalDielectricFresnel(cosTheta, mediumN1, mediumN2);

                float3 refrDir = refract(baseRayDir, N, eta);
                bool totalInternalReflection = (dot(refrDir, refrDir) < 0.01);
                if (totalInternalReflection) glassF = 1.0;

                // Отражение от границы сред
                float3 specDir = reflect(baseRayDir, N);
                glassSpecDir = specDir;
                RayDesc specRay;
                specRay.Origin = currentHitPos + gN * 0.0008;
                specRay.Direction = specDir;
                specRay.TMin = 0.0002;
                specRay.TMax = 10000.0;

                RayQuery<RAY_FLAG_CULL_BACK_FACING_TRIANGLES> specQ;
                specQ.TraceRayInline(Scene, RAY_FLAG_CULL_BACK_FACING_TRIANGLES, 0xFF, specRay);
                while (specQ.Proceed())
                {
                    float2 sBary = specQ.CandidateTriangleBarycentrics();
                    SurfaceHit sCand = UnpackSurfaceHit(specQ.CandidateInstanceID(), specQ.CandidateGeometryIndex(), specQ.CandidatePrimitiveIndex(), sBary);
                    // Пропускаем только cutout-листву; воду и стекло (Type == 2.0) ловим в отражении
                    if (sCand.Mat.Type == 1.0 && IsAlphaRejected(sCand.Mat, sCand.TexColor.a)) continue;
                    specQ.CommitNonOpaqueTriangleHit();
                }

                if (specQ.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
                {
                    specHitT = min(specQ.CommittedRayT(), kMaxFiniteSpecHitDistance);
                    specHitSky = false;
                    float2 sBary = specQ.CommittedTriangleBarycentrics();
                    SurfaceHit sHit = UnpackSurfaceHit(specQ.CommittedInstanceID(), specQ.CommittedGeometryIndex(), specQ.CommittedPrimitiveIndex(), sBary);
                    float3 sHitPos = specRay.Origin + specDir * specHitT;
                    bool sIsTranslucent = (sHit.Mat.Type == 2.0) && (sHit.TexColor.a <= 0.85);
                    if (sIsTranslucent)
                    {
                        // 1-шаговое Френель-отражение + преломление для воды/стекла, попавших в первичное отражение
                        bool sIsWater = (sHit.Mat.Pad & 1u) != 0u;
                        if (sIsWater)
                        {
                            sHit.Normal = PerturbWaterNormal(sHitPos, sHit.GeomNormal, cam.ChunkPosition, cam.Time, hitT + specHitT, -specDir, atmo);
                        }
                        bool sInsideCur = (curMedium == (uint)sHit.TexIndex);
                        float3 sGN = (dot(specDir, sHit.GeomNormal) < 0.0) ? sHit.GeomNormal : -sHit.GeomNormal;
                        float3 sN = ClampNormalForGrazingRay(sHit.Normal, sGN, specDir);
                        float sMatIor = (float(sHit.Mat.Ior) > 1.0) ? float(sHit.Mat.Ior) : (sIsWater ? 1.333 : 1.5);
                        float sN1 = sInsideCur ? sMatIor : n1;
                        float sN2 = sInsideCur ? 1.0 : sMatIor;
                        float sEta = sN1 / sN2;
                        float sCos = saturate(dot(-specDir, sN));
                        float sF = EvalDielectricFresnel(sCos, sN1, sN2);

                        float3 sRefrDir = refract(specDir, sN, sEta);
                        bool sTir = (dot(sRefrDir, sRefrDir) < 0.01);
                        float3 sRefrDirN = sTir ? specDir : normalize(sRefrDir);
                        if (!sTir && dot(sRefrDirN, sGN) > -0.001) sTir = true;
                        if (sTir) sF = 1.0;

                        // Отражённый от воды/стекла луч (небо, облака, горы)
                        float3 sReflDir = reflect(specDir, sN);
                        RayDesc sReflRay;
                        sReflRay.Origin = sHitPos + sGN * 0.0008;
                        sReflRay.Direction = sReflDir;
                        sReflRay.TMin = 0.0002;
                        sReflRay.TMax = 10000.0;
                        RayQuery<RAY_FLAG_CULL_BACK_FACING_TRIANGLES> sReflQ;
                        sReflQ.TraceRayInline(Scene, RAY_FLAG_CULL_BACK_FACING_TRIANGLES, 0xFF, sReflRay);
                        while (sReflQ.Proceed())
                        {
                            SurfaceHit srCand = UnpackSurfaceHit(sReflQ.CandidateInstanceID(), sReflQ.CandidateGeometryIndex(), sReflQ.CandidatePrimitiveIndex(), sReflQ.CandidateTriangleBarycentrics());
                            if (IsAlphaRejected(srCand.Mat, srCand.TexColor.a)) continue;
                            sReflQ.CommitNonOpaqueTriangleHit();
                        }
                        float3 sReflCol;
                        if (sReflQ.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
                        {
                            float srT = min(sReflQ.CommittedRayT(), kMaxFiniteSpecHitDistance);
                            SurfaceHit srHit = UnpackSurfaceHit(sReflQ.CommittedInstanceID(), sReflQ.CommittedGeometryIndex(), sReflQ.CommittedPrimitiveIndex(), sReflQ.CommittedTriangleBarycentrics());
                            float3 srPos = sReflRay.Origin + sReflDir * srT;
                            if (dot(srHit.Normal, sReflDir) > 0.0) srHit.Normal = -srHit.Normal;
                            sReflCol = EvaluateSurfaceLighting(srHit, srPos, -sReflDir, activeLightDir, activeLightIrrad, skyColor, curMedium);
                            if (curMedium > 0) sReflCol *= exp(-float3(materials[curMedium].AbsorptionRGB) * srT);
                        }
                        else
                        {
                            sReflCol = SampleSkyWithClouds(sReflRay.Origin, sReflDir, 10000.0, 24, activeLightDir, activeLightIrrad, 1.0);
                            if (curMedium > 0) sReflCol *= exp(-float3(materials[curMedium].AbsorptionRGB) * 30.0);
                        }

                        // Преломлённый сквозь воду/стекло луч (дно с Бера–Ламберта или тинт стекла)
                        float3 sRefrCol = float3(0.0, 0.0, 0.0);
                        if (!sTir)
                        {
                            uint sNextMedium = sInsideCur ? 0u : (uint)sHit.TexIndex;
                            RayDesc sRefrRay;
                            sRefrRay.Origin = sHitPos - sGN * 0.0008;
                            sRefrRay.Direction = sRefrDirN;
                            sRefrRay.TMin = 0.0002;
                            sRefrRay.TMax = 10000.0;
                            RayQuery<RAY_FLAG_CULL_BACK_FACING_TRIANGLES> sRefrQ;
                            sRefrQ.TraceRayInline(Scene, RAY_FLAG_CULL_BACK_FACING_TRIANGLES, 0xFF, sRefrRay);
                            while (sRefrQ.Proceed())
                            {
                                SurfaceHit stCand = UnpackSurfaceHit(sRefrQ.CandidateInstanceID(), sRefrQ.CandidateGeometryIndex(), sRefrQ.CandidatePrimitiveIndex(), sRefrQ.CandidateTriangleBarycentrics());
                                if (IsAlphaRejected(stCand.Mat, stCand.TexColor.a)) continue;
                                sRefrQ.CommitNonOpaqueTriangleHit();
                            }
                            if (sRefrQ.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
                            {
                                float stT = min(sRefrQ.CommittedRayT(), kMaxFiniteSpecHitDistance);
                                SurfaceHit stHit = UnpackSurfaceHit(sRefrQ.CommittedInstanceID(), sRefrQ.CommittedGeometryIndex(), sRefrQ.CommittedPrimitiveIndex(), sRefrQ.CommittedTriangleBarycentrics());
                                float3 stPos = sRefrRay.Origin + sRefrDirN * stT;
                                if (dot(stHit.Normal, sRefrDirN) > 0.0) stHit.Normal = -stHit.Normal;
                                sRefrCol = EvaluateSurfaceLighting(stHit, stPos, -sRefrDirN, activeLightDir, activeLightIrrad, skyColor, sNextMedium);
                                if (sNextMedium > 0) sRefrCol *= exp(-float3(materials[sNextMedium].AbsorptionRGB) * stT);
                            }
                            else
                            {
                                sRefrCol = SampleSkyWithClouds(sRefrRay.Origin, sRefrDirN, 10000.0, 24, activeLightDir, activeLightIrrad, 1.0);
                                if (sNextMedium > 0) sRefrCol *= exp(-float3(materials[sNextMedium].AbsorptionRGB) * 30.0);
                            }

                            float3 sAbs = float3(sHit.Mat.AbsorptionRGB);
                            if (!sInsideCur && (sAbs.r + sAbs.g + sAbs.b) <= 0.05)
                            {
                                sRefrCol *= lerp(float3(1.0, 1.0, 1.0), sHit.TexColor.rgb, max(sHit.TexColor.a, 0.25));
                            }
                        }

                        specReflectedColor = sF * sReflCol + (1.0 - sF) * sRefrCol;
                    }
                    else
                    {
                        if (dot(sHit.Normal, specDir) > 0.0) sHit.Normal = -sHit.Normal;
                        specReflectedColor = EvaluateSurfaceLighting(sHit, sHitPos, -specDir, activeLightDir, activeLightIrrad, skyColor, curMedium);
                    }
                    if (curMedium > 0)
                    {
                        specReflectedColor *= exp(-float3(materials[curMedium].AbsorptionRGB) * specHitT);
                    }
                }
                else
                {
                    specHitT = kSkySpecHitDistance;
                    specHitSky = true;
                    specReflectedColor = SampleSkyWithClouds(specRay.Origin, specDir, 10000.0, 48, activeLightDir, activeLightIrrad, 1.0);
                    if (curMedium > 0)
                    {
                        specReflectedColor *= exp(-float3(materials[curMedium].AbsorptionRGB) * 30.0);
                    }
                }

                glassReflection = glassF * specReflectedColor * camAbsorption;

                if (totalInternalReflection)
                {
                    glassThroughput = float3(0.0, 0.0, 0.0);
                }
                else
                {
                    glassThroughput = float3(1.0 - glassF, 1.0 - glassF, 1.0 - glassF) * camAbsorption;
                    float3 currOrigin = currentHitPos;
                    float3 currDir = normalize(refrDir);
                    insideMedium = entering ? (uint)primHit.TexIndex : (isInsideCurMedium ? 0 : curMedium);
                    int step = 0;
                    bool reachedOpaque = false;

                    while (step < 4)
                    {
                        step++;
                        RayDesc refrRay;
                        refrRay.Origin = currOrigin + currDir * 0.0008;
                        refrRay.Direction = currDir;
                        refrRay.TMin = 0.0002;
                        refrRay.TMax = 10000.0;

                        RayQuery<RAY_FLAG_CULL_BACK_FACING_TRIANGLES> refrQ;
                        refrQ.TraceRayInline(Scene, RAY_FLAG_CULL_BACK_FACING_TRIANGLES, 0xFF, refrRay);
                        while (refrQ.Proceed())
                        {
                            SurfaceHit rCand = UnpackSurfaceHit(refrQ.CandidateInstanceID(), refrQ.CandidateGeometryIndex(), refrQ.CandidatePrimitiveIndex(), refrQ.CandidateTriangleBarycentrics());
                            if (rCand.Mat.Type == 1.0 && IsAlphaRejected(rCand.Mat, rCand.TexColor.a)) continue;
                            refrQ.CommitNonOpaqueTriangleHit();
                        }

                        if (refrQ.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
                        {
                            float bHitT = refrQ.CommittedRayT();
                            float2 bBary = refrQ.CommittedTriangleBarycentrics();
                            SurfaceHit bHit = UnpackSurfaceHit(refrQ.CommittedInstanceID(), refrQ.CommittedGeometryIndex(), refrQ.CommittedPrimitiveIndex(), bBary);
                            float3 nextHitPos = refrRay.Origin + currDir * bHitT;

                            if (insideMedium > 0)
                            {
                                glassThroughput *= exp(-float3(materials[insideMedium].AbsorptionRGB) * bHitT);
                            }

                            if (bHit.Mat.Type == 2.0 && bHit.TexColor.a <= 0.85)
                            {
                                // Преломление луча на границе воды/стекла
                                bool bIsWater = (bHit.Mat.Type == 2.0) && ((bHit.Mat.Pad & 1u) != 0u);
                                if (bIsWater)
                                {
                                    bHit.Normal = PerturbWaterNormal(nextHitPos, bHit.GeomNormal, cam.ChunkPosition, cam.Time, length(nextHitPos - rayOrigin), -currDir, atmo);
                                }
                                bool bInside = (insideMedium == (uint)bHit.TexIndex);
                                float bn1 = bInside ? ((float(bHit.Mat.Ior) > 1.0) ? float(bHit.Mat.Ior) : 1.333) : 1.0;
                                float bn2 = bInside ? 1.0 : ((float(bHit.Mat.Ior) > 1.0) ? float(bHit.Mat.Ior) : 1.333);
                                float3 bGN = (dot(currDir, bHit.GeomNormal) < 0.0) ? bHit.GeomNormal : -bHit.GeomNormal;
                                float3 bN = ClampNormalForGrazingRay(bHit.Normal, bGN, currDir);
                                float3 nextRefr = refract(currDir, bN, bn1 / bn2);
                                if (dot(nextRefr, nextRefr) > 0.01)
                                {
                                    currDir = normalize(nextRefr);
                                }

                                // Отражение от границы раздела сред (блик воды/стекла)
                                float3 wSpecDir = reflect(currDir, bN);
                                float3 wSpec = SampleAtmosphereSky(wSpecDir, atmo, SkyViewLUT, SkyViewLUT_sampler, TransmittanceLUT, TransmittanceLUT_sampler, 1.0);
                                glassReflection += glassThroughput * 0.04 * wSpec;

                                // Наложение текстуры полупрозрачного материала (текстура волн/воды)
                                glassThroughput *= lerp(float3(1.0, 1.0, 1.0), bHit.TexColor.rgb, max(bHit.TexColor.a, 0.25));

                                currOrigin = nextHitPos;
                                insideMedium = bInside ? 0 : (uint)bHit.TexIndex;
                                continue;
                            }
                            else
                            {
                                normal = bHit.Normal;
                                texColor = bHit.TexColor;
                                mat = bHit.Mat;
                                primHit = bHit;
                                currentHitPos = nextHitPos;
                                hitT = length(currentHitPos - rayOrigin);
                                reachedOpaque = true;
                                break;
                            }
                        }
                        else
                        {
                            reachedOpaque = false;
                            break;
                        }
                    }

                    if (!reachedOpaque)
                    {
                        hitSkyBehindGlass = true;
                        refrRayDir = currDir;
                    }
                }
            }
        }

        if (hitSkyBehindGlass)
        {
            float3 skyWithSun = SampleSkyWithClouds(currentHitPos, refrRayDir, 10000.0, 48, activeLightDir, activeLightIrrad, 1.0);
            float3 totalSky = min(glassReflection + glassThroughput * skyWithSun, float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance));
            float4 glassClip = mul(cam.ViewProj, float4(glassHitPos, 1.0));
            float glassDepth = (glassClip.w > 1e-4) ? clamp(glassClip.z / glassClip.w, 1e-6, 1.0) : 0.0;
            float2 glassMV = ComputeWorldMotionVector(glassHitPos, glassHitPos, ComputeSkyMotionVector(baseRayDir));
            float2 specMV = specHitSky
                ? ComputeSkyMotionVector(glassSpecDir)
                : ComputeWorldMotionVector(glassHitPos + baseRayDir * specHitT, glassHitPos + baseRayDir * specHitT, glassMV);

            NoisyColorTarget[launchIndex] = float4(totalSky, 1.0);
            NormalTarget[launchIndex] = float4(glassNormal, 0.0);
            AlbedoTarget[launchIndex] = float4(0.5, 0.5, 0.5, 1.0);
            SpecularAlbedoTarget[launchIndex] = float4(glassF, glassF, glassF, 1.0);
            DepthTarget[launchIndex] = glassDepth;
            MotionVectorsTarget[launchIndex] = glassMV;
            SpecularMotionVectorsTarget[launchIndex] = specMV;
            SpecularHitDistanceTarget[launchIndex] = specHitSky ? kSkySpecHitDistance : specHitT;
            BiasCurrentColorHintTarget[launchIndex] = isPrimaryWaterAnimated ? kWaterBiasCurrentColorHint : 0.0;
            ColorBeforeTransparencyTarget[launchIndex] = float4(min(skyWithSun, float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance)), 1.0);
            return;
        }

        float4 clipPos = mul(cam.ViewProj, float4(currentHitPos, 1.0));
        float3 ndcPos = clipPos.xyz / clipPos.w;
        float2 motionVector = ComputeWorldMotionVector(currentHitPos, currentHitPos, float2(0.0, 0.0));

        float NdotV = saturate(dot(normal, -baseRayDir));
        float linearDepth = dot(currentHitPos - cam.LocalPosition, cam.CameraFwd);

        // Параметры PBR с компенсацией многократного рассеяния GGX (вычисляются до NEE для согласованного MIS)
        float3 V = -baseRayDir;
        float effRough = max(primHit.Roughness, 0.02);
        float r0 = (float(mat.Ior) > 1.0) ? pow((1.0 - float(mat.Ior)) / (1.0 + float(mat.Ior)), 2.0) : 0.04;
        float dielectricBase = max(r0, primHit.DielectricF0);
        float3 f0 = lerp(float3(dielectricBase, dielectricBase, dielectricBase), texColor.rgb, primHit.Metallic);
        half2 ab = EnvBRDFApproxLazarov(effRough, NdotV);
        float3 msScale = EvalGGXMultiScatterScale(f0, ab);
        float3 kD = EvalMultiScatterDiffuseWeight(f0, ab, primHit.Metallic);

        float3 primaryDiffuseAlbedo = kD * texColor.rgb;
        float3 specAlbedo = isGlass ? float3(glassF, glassF, glassF) : saturate(EnvBRDFApprox(f0, effRough, NdotV) * msScale);

        // Вероятность зеркального отскока пропорциональна энергии Specular Albedo (чистые металлы — всегда specular)
        float specLuma = max(specAlbedo.r, max(specAlbedo.g, specAlbedo.b));
        float diffLuma = max(primaryDiffuseAlbedo.r, max(primaryDiffuseAlbedo.g, primaryDiffuseAlbedo.b));
        float specProbability;
        if (primHit.Metallic >= 0.5 || diffLuma < 1e-4) specProbability = 1.0;
        else if (specLuma < 1e-4) specProbability = 0.0;
        else specProbability = clamp(specLuma / max(specLuma + diffLuma, 0.001), 0.05, 0.95);
        // Шероховатые диэлектрики: отдаём непрямой путь диффузному лепестку (MIS остаётся согласованным).
        if (primHit.Metallic < 0.5 && primHit.Roughness > 0.6 && !isGlass) specProbability = 0.0;

        // Прямое солнечное/лунное освещение непрозрачной сцены (NEE + честный MIS + прозрачные/цветные тени + тени облаков)
        float3 directDiffuse = float3(0.0, 0.0, 0.0);
        float3 directSpecular = float3(0.0, 0.0, 0.0);
        float activeLightMax = max(activeLightIrrad.r, max(activeLightIrrad.g, activeLightIrrad.b));
        if (activeLightMax > 1e-5)
        {
            uint primarySampleSeed = WavefrontSampleSeed(cam.FrameCount, cam.SamplesPerPixel, 0u);
            float2 sunRand = SampleSTBN2D(StbnTexArray, launchIndex, primarySampleSeed, 2, 0);
            float3 sunDir = SampleSunDirection(activeLightDir, sunRand, kSunAngularRadius);
            float geomNdotL = dot(primHit.GeomNormal, sunDir);
            float NdotL = max(dot(normal, sunDir), 0.0);
            float3 shadowOrigin = currentHitPos + primHit.GeomNormal * 0.0012 + sunDir * 0.0004;
            if (geomNdotL > 0.0001 && NdotL > 0.0)
            {
                float3 transmittance = TraceShadowTransmittance(shadowOrigin, sunDir, insideMedium);
                if (max(transmittance.r, max(transmittance.g, transmittance.b)) > 0.0)
                {
                    if ((atmo.CloudFlags & kCloudFlagShadows) != 0u)
                    {
                        transmittance *= TraceCloudShadow(currentHitPos, cam.ChunkPosition, cam.Time, sunDir, atmo);
                    }
                    float pdfSpec = (specProbability > 0.0) ? EvalGGXVNDFPdf(V, sunDir, normal, effRough) : 0.0;
                    float pdfDiff = NdotL / kPi;
                    float mixturePdf = specProbability * pdfSpec + (1.0 - specProbability) * pdfDiff;
                    float wNee = MisPowerHeuristic(kSunPdf, mixturePdf);

                    float3 sunLightColor = activeLightIrrad * transmittance * wNee;
                    directDiffuse = (primaryDiffuseAlbedo / kPi) * sunLightColor * NdotL;

                    float3 specBRDF = EvalCookTorranceSpec(normal, V, sunDir, effRough, f0) * msScale;
                    directSpecular = min(specBRDF * sunLightColor * NdotL, float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance));
                }
            }
        }

        // Воздушная перспектива (Pre-DLSS-RR, Variant A): применяем один раз (только в воздухе, под водой — Бера-Ламберта)
        float3 apInscatter = float3(0.0, 0.0, 0.0);
        float apTrans = 1.0;
        if (cam.CameraMediumId == 0 && atmo.AerialEnabled != 0u && linearDepth > 0.0 && linearDepth < 9999.0)
        {
            float maxDist = max(atmo.AerialMaxDist, 1.0);
            float w = clamp(sqrt(max(linearDepth, 0.0) / maxDist), 0.0, 1.0);
            float4 ap = AerialPerspectiveLUT.SampleLevel(AerialPerspectiveLUT_sampler, float3(clamp(inUV, 0.0, 1.0), w), 0.0);
            apInscatter = max(ap.rgb, float3(0.0, 0.0, 0.0));
            apTrans = clamp(ap.a, 0.0, 1.0);
        }

        // Детерминированный луч дистанции зеркального отражения для гладких непрозрачных металлов и диэлектриков
        // (устраняет мигание SpecularHitDistanceTarget между 0/hitT/10000 в wavefront_binning)
        float opaqueSpecHitDist = 0.0;
        bool opaqueSpecHitSky = false;
        float3 opaqueSpecDir = reflect(baseRayDir, normal);
        if (!isGlass && primHit.Roughness <= 0.35 && specProbability > 0.0)
        {
            float3 oGN = (dot(baseRayDir, primHit.GeomNormal) < 0.0) ? primHit.GeomNormal : -primHit.GeomNormal;
            float3 oN = ClampNormalForGrazingRay(normal, oGN, baseRayDir);
            opaqueSpecDir = reflect(baseRayDir, oN);

            RayDesc oSpecRay;
            oSpecRay.Origin = currentHitPos + oGN * 0.0008;
            oSpecRay.Direction = opaqueSpecDir;
            oSpecRay.TMin = 0.0002;
            oSpecRay.TMax = 10000.0;

            RayQuery<RAY_FLAG_CULL_BACK_FACING_TRIANGLES> oSpecQ;
            oSpecQ.TraceRayInline(Scene, RAY_FLAG_CULL_BACK_FACING_TRIANGLES, 0xFF, oSpecRay);
            while (oSpecQ.Proceed())
            {
                SurfaceHit osCand = UnpackSurfaceHit(oSpecQ.CandidateInstanceID(), oSpecQ.CandidateGeometryIndex(), oSpecQ.CandidatePrimitiveIndex(), oSpecQ.CandidateTriangleBarycentrics());
                if (osCand.Mat.Type == 1.0 && IsAlphaRejected(osCand.Mat, osCand.TexColor.a)) continue;
                oSpecQ.CommitNonOpaqueTriangleHit();
            }

            if (oSpecQ.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
            {
                opaqueSpecHitDist = min(oSpecQ.CommittedRayT(), kMaxFiniteSpecHitDistance);
                opaqueSpecHitSky = false;
            }
            else
            {
                opaqueSpecHitDist = kSkySpecHitDistance;
                opaqueSpecHitSky = true;
            }
        }

        // Освещение с учетом стекла, сред и воздушной перспективы
        float3 rawEmission = texColor.rgb * primHit.Emission;
        float3 primaryEmission = rawEmission * apTrans;
        float3 litDiffuse = directDiffuse * glassThroughput * apTrans;
        float3 litSpecular = (directSpecular * glassThroughput + glassReflection) * apTrans;

        if (curMedium > 0)
        {
            // Объемное подводное рассеяние света (подводный туман / in-scattering)
            litDiffuse += waterFogColor * (1.0 - camAbsorption);
        }

        float outputRoughness = isGlass ? 0.0 : primHit.Roughness;
        float3 outputNormal = isGlass ? glassNormal : normal;

        float4 glassClipPos = mul(cam.ViewProj, float4(glassHitPos, 1.0));
        float glassDepthZ = (glassClipPos.w > 1e-4) ? clamp(glassClipPos.z / glassClipPos.w, 1e-6, 1.0) : ndcPos.z;
        float2 glassMotionVector = ComputeWorldMotionVector(glassHitPos, glassHitPos, motionVector);

        // Единая согласованная конвенция G-буферов: для воды/стекла Depth/Normal/MV/SpecAlbedo/SpecHitDist — передняя грань
        float outputDepth = isGlass ? glassDepthZ : ndcPos.z;
        float2 outputMV = isGlass ? glassMotionVector : motionVector;
        float3 outputAlbedo = isGlass ? (primaryDiffuseAlbedo * (1.0 - glassF)) : primaryDiffuseAlbedo;
        float finalHitDistance = isGlass
            ? (specHitSky ? kSkySpecHitDistance : specHitT)
            : (opaqueSpecHitSky ? kSkySpecHitDistance : opaqueSpecHitDist);

        // Виртуальные зеркальные векторы движения (flat-plane virtual image для стабильности при ряби воды)
        float2 outputSpecMV = outputMV;
        if (isGlass)
        {
            outputSpecMV = specHitSky
                ? ComputeSkyMotionVector(glassSpecDir)
                : ComputeWorldMotionVector(glassHitPos + baseRayDir * specHitT, glassHitPos + baseRayDir * specHitT, glassMotionVector);
        }
        else if (primHit.Roughness <= 0.35 && specProbability > 0.0)
        {
            outputSpecMV = opaqueSpecHitSky
                ? ComputeSkyMotionVector(opaqueSpecDir)
                : ComputeWorldMotionVector(currentHitPos + baseRayDir * opaqueSpecHitDist, currentHitPos + baseRayDir * opaqueSpecHitDist, motionVector);
        }

        // Запись первичных G-буферов (DLSS-RR v2.14.16: 11 тегов, Albedo/SpecAlbedo rgba16f, BiasCurrentColorHint r16f)
        NormalTarget[launchIndex] = float4(outputNormal, outputRoughness);
        AlbedoTarget[launchIndex] = float4(outputAlbedo, 1.0);
        SpecularAlbedoTarget[launchIndex] = float4(specAlbedo, 1.0);
        DepthTarget[launchIndex] = outputDepth;
        MotionVectorsTarget[launchIndex] = outputMV;
        SpecularMotionVectorsTarget[launchIndex] = outputSpecMV;
        SpecularHitDistanceTarget[launchIndex] = finalHitDistance;
        BiasCurrentColorHintTarget[launchIndex] = isPrimaryWaterAnimated ? kWaterBiasCurrentColorHint : 0.0;

        float3 combinedColor = min(primaryEmission + litDiffuse + litSpecular + apInscatter, float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance));
        NoisyColorTarget[launchIndex] = float4(combinedColor, 1.0);

        // ColorBeforeTransparency: бит-в-бит равен NoisyColor для opaque; для стекла/воды — сцена за границей без тинта/отражения
        float3 cbtColor = combinedColor;
        if (isGlass)
        {
            float3 noGlassDiffuse = directDiffuse * apTrans;
            if (curMedium > 0)
            {
                noGlassDiffuse = directDiffuse * camAbsorption * apTrans + waterFogColor * (1.0 - camAbsorption);
            }
            float3 noGlassSpecular = directSpecular * ((curMedium > 0) ? camAbsorption : float3(1.0, 1.0, 1.0)) * apTrans;
            cbtColor = min(primaryEmission + noGlassDiffuse + noGlassSpecular + apInscatter, float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance));
        }
        ColorBeforeTransparencyTarget[launchIndex] = float4(cbtColor, 1.0);

        // Непрямые пути порождает wavefront_spawn — по одному на каждый проход SPP — из сохранённого состояния попадания
        PrimaryPathState state;
        state.Origin = currentHitPos + primHit.GeomNormal * 0.001;
        state.Frame = cam.FrameCount;
        state.Normal = (half3)normal;
        state.Roughness = (half)primHit.Roughness;
        state.F0 = (half3)f0;
        state.Metallic = (half)primHit.Metallic;
        state.DiffuseAlbedo = (half3)primaryDiffuseAlbedo;
        state.SpecProbability = (half)specProbability;
        state.GlassThroughput = (half3)(glassThroughput * apTrans);
        state.InsideMedium = (uint16_t)(insideMedium & 0xFF);
        state.ViewDir = (half3)(-baseRayDir);
        if (isGlass)
        {
            float3 noGlassT = (curMedium > 0) ? camAbsorption : float3(1.0, 1.0, 1.0);
            float3 noGlassScale = float3(
                (glassThroughput.r > 1e-4) ? min(noGlassT.r / glassThroughput.r, 16.0) : 0.0,
                (glassThroughput.g > 1e-4) ? min(noGlassT.g / glassThroughput.g, 16.0) : 0.0,
                (glassThroughput.b > 1e-4) ? min(noGlassT.b / glassThroughput.b, 16.0) : 0.0);
            state.Flags = 1u;
            state.NoGlassScale = (half3)noGlassScale;
        }
        else
        {
            state.Flags = 0u;
            state.NoGlassScale = half3(1.0, 1.0, 1.0);
        }
        state.Pad = 0;
        primaryPathStates[launchIndex.y * launchDim.x + launchIndex.x] = state;
    }
    else
    {
        // Физическое небо с диском солнца/луны, звёздами и 3D облаками Minecraft
        float camWorldZ = float(cam.ChunkPosition.z) * 16.0 + rayOrigin.z;
        int cloudSteps = (abs(camWorldZ - atmo.CloudBaseZ) < 64.0) ? 96 : 48;
        bool hitCloud;
        float cloudDist;
        float3 cloudNormal;
        float3 directSky = SampleSkyWithCloudsEx(rayOrigin, baseRayDir, 10000.0, cloudSteps, activeLightDir, activeLightIrrad, 1.0, hitCloud, cloudDist, cloudNormal);
        float3 outSky = (cam.CameraMediumId > 0) ? (directSky * exp(-float3(materials[cam.CameraMediumId].AbsorptionRGB) * 30.0) + waterFogColor) : directSky;
        float2 skyMV = ComputeSkyMotionVector(baseRayDir);

        float outDepth = 0.0;
        float4 outNormal = float4(0.0, 0.0, 0.0, 0.0);
        float4 outAlbedo = float4(0.5, 0.5, 0.5, 1.0);
        float2 outMV = skyMV;
        if (hitCloud && cam.CameraMediumId == 0)
        {
            // Точный вектор движения облаков: параллакс конечного cloudHitPos + дрейф ветра по +X (cam.Time - cam.PrevTime)
            float3 cloudHitPos = rayOrigin + baseRayDir * cloudDist;
            float cloudDt = cam.Time - cam.PrevTime;
            float windDx = (abs(cloudDt) < 10.0) ? (atmo.CloudSpeed * cloudDt) : 0.0;
            float3 prevCloudHitPos = cloudHitPos - float3(windDx, 0.0, 0.0);
            float4 cClip = mul(cam.ViewProj, float4(cloudHitPos, 1.0));
            if (cClip.w > 1e-4)
            {
                outDepth = clamp(cClip.z / cClip.w, 1e-6, 1.0);
            }
            outMV = ComputeWorldMotionVector(cloudHitPos, prevCloudHitPos, skyMV);
            outNormal = float4(cloudNormal, 1.0);
            outAlbedo = float4(0.95, 0.96, 0.98, 1.0);
        }

        NoisyColorTarget[launchIndex] = float4(outSky, 1.0);
        NormalTarget[launchIndex] = outNormal;
        AlbedoTarget[launchIndex] = outAlbedo;
        SpecularAlbedoTarget[launchIndex] = float4(0, 0, 0, 1);
        DepthTarget[launchIndex] = outDepth;
        MotionVectorsTarget[launchIndex] = outMV;
        SpecularMotionVectorsTarget[launchIndex] = outMV;
        SpecularHitDistanceTarget[launchIndex] = kSkySpecHitDistance;
        BiasCurrentColorHintTarget[launchIndex] = 0.0;
        ColorBeforeTransparencyTarget[launchIndex] = float4(outSky, 1.0);
    }
}
