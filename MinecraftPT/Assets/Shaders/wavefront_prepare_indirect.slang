#include "wavefront_structs.slang"

[[vk::binding(0, 1)]]
RWStructuredBuffer<WavefrontCounters> counters;

[shader("compute")]
[numthreads(1, 1, 1)]
void main()
{
    uint activeRays = counters[0].ActiveRayCount;
    uint3 intersectArgs = WavefrontDispatchArgs(activeRays);
    counters[0].IntersectGroupX = intersectArgs.x;
    counters[0].IntersectGroupY = intersectArgs.y;
    counters[0].IntersectGroupZ = intersectArgs.z;

    uint opaqueRays = counters[0].OpaqueCount;
    uint3 opaqueArgs = WavefrontDispatchArgs(opaqueRays);
    counters[0].OpaqueGroupX = opaqueArgs.x;
    counters[0].OpaqueGroupY = opaqueArgs.y;
    counters[0].OpaqueGroupZ = opaqueArgs.z;

    uint glassRays = counters[0].GlassCount;
    uint3 glassArgs = WavefrontDispatchArgs(glassRays);
    counters[0].GlassGroupX = glassArgs.x;
    counters[0].GlassGroupY = glassArgs.y;
    counters[0].GlassGroupZ = glassArgs.z;

    uint shadowRays = counters[0].ShadowCount;
    uint3 shadowArgs = WavefrontDispatchArgs(shadowRays);
    counters[0].ShadowGroupX = shadowArgs.x;
    counters[0].ShadowGroupY = shadowArgs.y;
    counters[0].ShadowGroupZ = shadowArgs.z;
}
