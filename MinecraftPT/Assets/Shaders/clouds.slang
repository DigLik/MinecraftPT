#ifndef CLOUDS_SLANG
#define CLOUDS_SLANG

#include "atmosphere.slang"

// =================================================================================================
// Classic Minecraft 3D Blocky Clouds (2D Amanatides-Woo DDA over periodic 256x256 integer lattice)
// World convention: Z-up (+Z = zenith), cloud slab z in [CloudBaseZ, CloudBaseZ + CloudThickness].
// =================================================================================================

static const int   kCloudPeriodCells  = 256;
static const int   kCloudPeriodMask   = 255;
static const uint  kCloudFlagEnabled  = 1u;
static const uint  kCloudFlagShadows  = 2u;
static const uint  kCloudFlagSecRays  = 4u;

float CloudCellHash(int2 p)
{
    uint ux = uint(p.x & kCloudPeriodMask);
    uint uy = uint(p.y & kCloudPeriodMask);
    uint h = ux * 374761393u + uy * 668265263u;
    h = (h ^ (h >> 13u)) * 1274126177u;
    h = h ^ (h >> 16u);
    return float(h & 0xFFFFu) / 65535.0;
}

float CloudPeriodicValueNoise(int2 wrappedCell, int scale)
{
    int mask = (kCloudPeriodCells / scale) - 1;
    int2 g = wrappedCell / scale;
    int2 l = wrappedCell & (scale - 1);
    float2 f = (float2(l) + 0.5) / float(scale);
    f = f * f * (3.0 - 2.0 * f);

    float n00 = CloudCellHash(g & mask);
    float n10 = CloudCellHash((g + int2(1, 0)) & mask);
    float n01 = CloudCellHash((g + int2(0, 1)) & mask);
    float n11 = CloudCellHash((g + int2(1, 1)) & mask);

    float nx0 = lerp(n00, n10, f.x);
    float nx1 = lerp(n01, n11, f.x);
    return lerp(nx0, nx1, f.y);
}

// Periodic 256x256 integer-lattice FBM -> chunky Minecraft cloud islands.
bool IsCloudCellSolid(int2 cell, float coverage)
{
    float cov = clamp(coverage, 0.0, 1.0);
    if (cov <= 0.001) return false;
    if (cov >= 0.999) return true;

    int2 wrapped = int2(cell.x & kCloudPeriodMask, cell.y & kCloudPeriodMask);

    // 3 periodic octaves (strides 16, 8, 4 cells) with power-of-two periods dividing 256.
    float o0 = CloudPeriodicValueNoise(wrapped, 16);
    float o1 = CloudPeriodicValueNoise(wrapped, 8);
    float o2 = CloudPeriodicValueNoise(wrapped, 4);
    float fbm = o0 * 0.56 + o1 * 0.30 + o2 * 0.14;

    // Gentle contrast remap around 0.5 so default coverage=0.56 yields crisp ~40% sky cloud cover.
    float threshold = 0.5 + (0.5 - cov) * 0.52;
    return fbm > threshold;
}

uint CloudPosMod(int value, uint modulus)
{
    if (value >= 0)
    {
        return uint(value) % modulus;
    }
    // Two's-complement negation in uint avoids signed OpSRem driver bugs (observed on RTX 5080 / 621.47)
    // and avoids UB/overflow at INT_MIN.
    uint r = (0u - uint(value)) % modulus;
    return (r == 0u) ? 0u : (modulus - r);
}

// Wrapped horizontal wind offset along +X in cells (exact periodic match to WorldRelToCloudCells).
float GetCloudWindCells(float time, AtmosphereParams atmo)
{
    float cellSize = max(atmo.CloudCellSize, 1.0);
    float periodBlocks = float(kCloudPeriodCells) * cellSize;
    return frac((time * atmo.CloudSpeed) / periodBlocks) * float(kCloudPeriodCells);
}

// Drift-free conversion from chunk-relative position + wind offset to wrapped cloud cell coordinates in [0, 256).
float2 WorldRelToCloudCells(float2 relXY, int2 camChunkXY, float time, AtmosphereParams atmo)
{
    float cellSize = max(atmo.CloudCellSize, 1.0);
    float periodBlocks = float(kCloudPeriodCells) * cellSize;

    float2 chunkOriginCells;
    float roundedCell = round(cellSize);
    if (abs(cellSize - roundedCell) < 1e-4 && roundedCell >= 1.0)
    {
        // Exact integer chunk modulo: 16 * N chunks = 256 * N blocks = 256 cells.
        uint periodChunks = 16u * uint(roundedCell);
        uint cx = CloudPosMod(camChunkXY.x, periodChunks);
        uint cy = CloudPosMod(camChunkXY.y, periodChunks);
        chunkOriginCells = float2(float(cx), float(cy)) * (16.0 / cellSize);
    }
    else
    {
        chunkOriginCells = frac(float2(camChunkXY) * (16.0 / periodBlocks)) * float(kCloudPeriodCells);
    }

    // Drift along +X with periodic wrap so long sessions never accumulate FP32 drift.
    float windCells = GetCloudWindCells(time, atmo);
    float2 localCells = relXY / cellSize;

    float2 wrapped = chunkOriginCells + localCells - float2(windCells, 0.0);
    return frac(wrapped / float(kCloudPeriodCells)) * float(kCloudPeriodCells);
}

// Fast single-plane cloud shadow lookup: returns 1.0 (lit) or ~0.35 (in cloud shadow).
float TraceCloudShadow(float3 hitWorldPosRel, int3 camChunkPos, float time, float3 lightDir, AtmosphereParams atmo)
{
    if ((atmo.CloudFlags & kCloudFlagEnabled) == 0u || (atmo.CloudFlags & kCloudFlagShadows) == 0u)
    {
        return 1.0;
    }
    if (lightDir.z <= 0.02)
    {
        return 1.0;
    }

    float baseZ = atmo.CloudBaseZ + 0.5 * max(atmo.CloudThickness, 1.0);
    float hitWorldZ = float(camChunkPos.z) * 16.0 + hitWorldPosRel.z;
    float dz = baseZ - hitWorldZ;
    if (dz <= 0.0)
    {
        return 1.0;
    }

    float t = dz / max(lightDir.z, 1e-4);
    float maxDist = max(atmo.CloudMaxDist, 64.0);
    if (t >= maxDist * 1.4)
    {
        return 1.0;
    }

    float2 cloudHitRelXY = hitWorldPosRel.xy + lightDir.xy * t;
    float2 cellPos = WorldRelToCloudCells(cloudHitRelXY, camChunkPos.xy, time, atmo);
    int2 cell = int2(floor(cellPos));

    if (!IsCloudCellSolid(cell, atmo.CloudCoverage))
    {
        return 1.0;
    }

    float elevFade = smoothstep(0.02, 0.14, lightDir.z);
    float distFade = 1.0 - smoothstep(maxDist * 0.85, maxDist * 1.4, t);
    return lerp(1.0, 0.35, elevFade * distFade);
}

// Exact Minecraft 3D cloud slab ray-marcher using 2D Amanatides-Woo DDA.
bool TraceMinecraftClouds(
    float3 rayOriginRel,
    float3 rayDir,
    int3 camChunkPos,
    float time,
    float maxTerrainDist,
    int maxSteps,
    AtmosphereParams atmo,
    float3 directLightDir,
    float3 directLightIrrad,
    float3 skyAmbient,
    float3 skyFog,
    out float cloudDist,
    out float3 cloudNormal,
    out float3 cloudColor)
{
    cloudDist = 0.0;
    cloudNormal = float3(0.0, 0.0, -1.0);
    cloudColor = float3(0.0, 0.0, 0.0);

    if ((atmo.CloudFlags & kCloudFlagEnabled) == 0u || maxSteps <= 0)
    {
        return false;
    }

    float maxDist = min(maxTerrainDist, max(atmo.CloudMaxDist, 64.0));
    if (maxDist <= 0.0)
    {
        return false;
    }

    float baseZ = atmo.CloudBaseZ;
    float topZ = baseZ + max(atmo.CloudThickness, 1.0);
    float originZ = float(camChunkPos.z) * 16.0 + rayOriginRel.z;

    bool insideSlab = (originZ >= baseZ && originZ <= topZ);
    float tEnter = 0.0;
    float tExit = maxDist;
    float3 entryNormal = float3(0.0, 0.0, 1.0);

    if (abs(rayDir.z) < 1e-6)
    {
        if (!insideSlab)
        {
            return false;
        }
    }
    else
    {
        float invZ = 1.0 / rayDir.z;
        float t0 = (baseZ - originZ) * invZ;
        float t1 = (topZ - originZ) * invZ;
        tEnter = min(t0, t1);
        tExit = max(t0, t1);
        entryNormal = (originZ > topZ) ? float3(0.0, 0.0, 1.0) : float3(0.0, 0.0, -1.0);
    }

    if (tExit <= 0.0 || tEnter >= maxDist)
    {
        return false;
    }

    float tStart = max(tEnter, 0.0);
    float tEnd = min(tExit, maxDist);
    if (tStart >= tEnd)
    {
        return false;
    }

    float cellSize = max(atmo.CloudCellSize, 1.0);
    float2 startRelXY = rayOriginRel.xy + rayDir.xy * tStart;
    float2 pStart = WorldRelToCloudCells(startRelXY, camChunkPos.xy, time, atmo);
    int2 cell = int2(floor(pStart));

    bool hit = false;
    float hitT = tStart;
    float3 hitNormal = entryNormal;

    // Entering the slab from above or below hits the flat top/bottom face immediately if solid.
    if (!insideSlab && IsCloudCellSolid(cell, atmo.CloudCoverage))
    {
        hit = true;
        hitT = tStart;
        hitNormal = entryNormal;
    }
    else
    {
        int2 stepInt = int2(rayDir.x >= 0.0 ? 1 : -1, rayDir.y >= 0.0 ? 1 : -1);
        float2 invDir;
        float2 tDelta;
        float2 tMax;

        if (abs(rayDir.x) > 1e-7)
        {
            invDir.x = cellSize / rayDir.x;
            tDelta.x = abs(invDir.x);
            float nextX = float(cell.x) + ((stepInt.x > 0) ? 1.0 : 0.0);
            tMax.x = tStart + (nextX - pStart.x) * invDir.x;
        }
        else
        {
            invDir.x = 0.0;
            tDelta.x = 1e30;
            tMax.x = 1e30;
        }

        if (abs(rayDir.y) > 1e-7)
        {
            invDir.y = cellSize / rayDir.y;
            tDelta.y = abs(invDir.y);
            float nextY = float(cell.y) + ((stepInt.y > 0) ? 1.0 : 0.0);
            tMax.y = tStart + (nextY - pStart.y) * invDir.y;
        }
        else
        {
            invDir.y = 0.0;
            tDelta.y = 1e30;
            tMax.y = 1e30;
        }

        for (int i = 0; i < maxSteps; ++i)
        {
            float tCurr;
            if (tMax.x < tMax.y)
            {
                tCurr = tMax.x;
                tMax.x += tDelta.x;
                cell.x += stepInt.x;
                hitNormal = float3(-float(stepInt.x), 0.0, 0.0);
            }
            else
            {
                tCurr = tMax.y;
                tMax.y += tDelta.y;
                cell.y += stepInt.y;
                hitNormal = float3(0.0, -float(stepInt.y), 0.0);
            }

            if (tCurr > tEnd)
            {
                break;
            }

            if (IsCloudCellSolid(cell, atmo.CloudCoverage))
            {
                hit = true;
                hitT = tCurr;
                break;
            }
        }
    }

    if (!hit)
    {
        return false;
    }

    // Classic Minecraft directional face shading with stronger 3D volume contrast against undersides.
    float faceShade = 0.78;
    if (hitNormal.z > 0.5)           faceShade = 1.00;
    else if (hitNormal.z < -0.5)     faceShade = 0.52;
    else if (abs(hitNormal.x) > 0.5) faceShade = 0.82;
    else                             faceShade = 0.74;

    float3 ld = normalize(directLightDir);
    float ndl = max(dot(hitNormal, ld), 0.0);
    // Tighter wrap lighting keeps undersides visibly shadowed instead of flat peach silhouettes.
    float wrapDiffuse = (ndl * 0.85 + 0.15) * faceShade;
    // Gate forward-scattering silver lining away from opaque shadowed undersides.
    float undersideMask = 1.0 - saturate(-hitNormal.z * 0.85);
    float silverLining = undersideMask * pow(max(dot(rayDir, ld), 0.0), 24.0) * 0.16;
    float3 cloudAlbedo = float3(0.95, 0.96, 0.98);

    float3 direct = directLightIrrad * ((wrapDiffuse + silverLining) * (1.0 / kPi));
    float3 ambient = skyAmbient * (faceShade * 0.90);
    float3 lit = cloudAlbedo * (direct + ambient);

    // Distance haze blends cleanly into directional skyFog near CloudMaxDist.
    float cloudMaxDist = max(atmo.CloudMaxDist, 64.0);
    float fog = smoothstep(cloudMaxDist * 0.52, cloudMaxDist, hitT);
    cloudColor = clamp(lerp(lit, skyFog, fog), float3(0.0, 0.0, 0.0), float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance));
    cloudNormal = hitNormal;
    cloudDist = hitT;
    return true;
}

#endif // CLOUDS_SLANG
