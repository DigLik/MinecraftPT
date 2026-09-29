#include "wavefront_structs.slang"

[[vk::binding(0, 1)]]
RWStructuredBuffer<WavefrontCounters> counters;

[shader("compute")]
[numthreads(1, 1, 1)]
void main()
{
    uint nextRays = counters[0].NextRayCount;
    counters[0].ActiveRayCount = nextRays;
    counters[0].NextRayCount = 0;
    counters[0].OpaqueCount = 0;
    counters[0].GlassCount = 0;
    counters[0].ShadowCount = 0;

    counters[0].IntersectGroupX = (nextRays + 63) / 64;
    counters[0].IntersectGroupY = (nextRays > 0) ? 1 : 0;
    counters[0].IntersectGroupZ = (nextRays > 0) ? 1 : 0;
}
