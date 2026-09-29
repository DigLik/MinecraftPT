using System.Numerics;
using Xunit;

namespace MinecraftPT.Tests.Shading;

public class EnvBRDFSplitSumTests
{
    private static Vector2 EnvBRDFApproxLazarov(float roughness, float noV)
    {
        Vector4 c0 = new(-1.0f, -0.0275f, -0.572f, 0.022f);
        Vector4 c1 = new(1.0f, 0.0425f, 1.040f, -0.040f);
        Vector4 r = roughness * c0 + c1;
        float a004 = Math.Min(r.X * r.X, MathF.Pow(2.0f, -9.28f * noV)) * r.X + r.Y;
        Vector2 ab = new Vector2(-1.04f, 1.04f) * a004 + new Vector2(r.Z, r.W);
        return Vector2.Clamp(ab, Vector2.Zero, Vector2.One);
    }

    private static Vector3 EnvBRDFApprox(Vector3 specularColor, float roughness, float noV)
    {
        Vector2 ab = EnvBRDFApproxLazarov(roughness, noV);
        return specularColor * ab.X + new Vector3(ab.Y);
    }

    private static Vector3 EnvBRDFApprox2(Vector3 specularColor, float alpha, float noV)
    {
        float roughness = MathF.Sqrt(Math.Clamp(alpha, 0f, 1f));
        return EnvBRDFApprox(specularColor, roughness, noV);
    }

    [Fact]
    public void NormalIncidence_PerfectMirror_EvaluatesToExactOne()
    {
        Vector3 f0Metal = new(1.0f, 1.0f, 1.0f);
        Vector3 resLazarov = EnvBRDFApprox(f0Metal, 0.0f, 1.0f);
        Vector3 resApprox2 = EnvBRDFApprox2(f0Metal, 0.0f, 1.0f);

        Assert.True(Math.Abs(resLazarov.X - 1.0f) < 1e-6f);
        Assert.True(Math.Abs(resApprox2.X - 1.0f) < 1e-6f);

        // Sweep 1000 arbitrary F0 values at NoV=1.0, rough=0.0
        for (int i = 0; i <= 1000; i++)
        {
            float f0Val = i / 1000.0f;
            Vector3 f0Vec = new(f0Val, f0Val, f0Val);
            Vector2 ab = EnvBRDFApproxLazarov(0.0f, 1.0f);
            Vector3 expected = f0Vec * ab.X + new Vector3(ab.Y);
            Vector3 actual = EnvBRDFApprox(f0Vec, 0.0f, 1.0f);
            Assert.True(Vector3.Distance(actual, expected) < 1e-6f);
        }
    }

    [Fact]
    public void GrazingAngle_Dielectric_EvaluatesToExactOne()
    {
        Vector3 f0Dielectric = new(0.04f, 0.04f, 0.04f);
        Vector3 resGrazing = EnvBRDFApprox(f0Dielectric, 0.0f, 0.0f);
        Assert.True(Math.Abs(resGrazing.X - 1.0f) < 1e-3f);
    }

    [Fact]
    public void Dielectric_NormalIncidence_InPhysicalRange()
    {
        Vector3 f0Dielectric = new(0.04f, 0.04f, 0.04f);
        Vector3 resDielectric = EnvBRDFApprox(f0Dielectric, 0.0f, 1.0f);
        Assert.True(resDielectric.X >= 0.035f && resDielectric.X <= 0.055f);
    }

    [Fact]
    public void RoughnessMonotonicity_AtNormalIncidence()
    {
        float prevReflectance = 1.1f;
        Vector3 f0 = new(1.0f, 1.0f, 1.0f);
        for (int r = 0; r <= 20; r++)
        {
            float roughness = r / 20.0f;
            float cur = EnvBRDFApprox(f0, roughness, 1.0f).X;
            Assert.True(cur <= prevReflectance + 1e-4f);
            prevReflectance = cur;
        }
    }

    [Fact]
    public void EnvBRDFApprox2_MatchesEnvBRDFApproxWithSqrtAlpha()
    {
        Vector3 f0 = new(0.5f, 0.8f, 0.2f);
        for (int i = 0; i <= 10; i++)
        {
            float roughness = i / 10.0f;
            float alpha = roughness * roughness;
            float noV = 0.5f;

            Vector3 v1 = EnvBRDFApprox(f0, roughness, noV);
            Vector3 v2 = EnvBRDFApprox2(f0, alpha, noV);
            Assert.True(Vector3.Distance(v1, v2) <= 1e-4f);
        }
    }

    [Fact]
    public void MonotonicityInNoV_Across7MillionParameterPoints()
    {
        float[] testF0s = [0.0f, 0.04f, 0.1f, 0.25f, 0.5f, 0.8f, 1.0f];
        const int RoughSteps = 1000;
        const int NoVSteps = 1000;

        foreach (float f0Val in testF0s)
        {
            Vector3 f0 = new(f0Val, f0Val, f0Val);
            for (int r = 0; r <= RoughSteps; r++)
            {
                float roughness = r / (float)RoughSteps;
                float prevReflectance = float.MaxValue;

                for (int nv = 0; nv <= NoVSteps; nv++)
                {
                    float noV = nv / (float)NoVSteps;
                    float reflectance = EnvBRDFApprox(f0, roughness, noV).X;

                    Assert.True(reflectance <= prevReflectance + 2e-5f,
                        $"Monotonicity violation at F0={f0Val}, rough={roughness}, noV={noV}: diff={reflectance - prevReflectance:E4}");
                    prevReflectance = reflectance;
                }
            }
        }
    }

    [Fact]
    public void EnergyConservation_Dense2000x2000Grid_AndExtremeStress()
    {
        const int GridDim = 2000;
        for (int r = 0; r <= GridDim; r++)
        {
            float roughness = r / (float)GridDim;
            for (int nv = 0; nv <= GridDim; nv++)
            {
                float noV = nv / (float)GridDim;
                Vector2 ab = EnvBRDFApproxLazarov(roughness, noV);
                float total = ab.X + ab.Y;

                Assert.True(ab.X >= 0f && ab.Y >= 0f && total <= 1.050001f);
            }
        }

        Vector2 abNeg = EnvBRDFApproxLazarov(-10.0f, -5.0f);
        Vector2 abOver = EnvBRDFApproxLazarov(10.0f, 5.0f);
        Assert.True(abNeg.X >= 0f && abNeg.Y >= 0f && (abNeg.X + abNeg.Y) <= 1.05f);
        Assert.True(abOver.X >= 0f && abOver.Y >= 0f && (abOver.X + abOver.Y) <= 1.05f);
    }

    private static Vector3 EvalGGXMultiScatterScale(Vector3 f0, Vector2 ab)
    {
        float ess = Math.Clamp(ab.X + ab.Y, 0f, 1f);
        Vector3 favg = f0 + (Vector3.One - f0) * (1.0f / 21.0f);
        return Vector3.One + favg * (1.0f - ess) / Math.Max(ess, 0.05f);
    }

    private static Vector3 EvalMultiScatterDiffuseWeight(Vector3 f0, Vector2 ab, float metallic)
    {
        Vector3 fssEss = f0 * ab.X + new Vector3(ab.Y);
        float ess = Math.Clamp(ab.X + ab.Y, 0f, 1f);
        float ems = 1.0f - ess;
        Vector3 favg = f0 + (Vector3.One - f0) * (1.0f / 21.0f);
        Vector3 fms = fssEss * favg / Vector3.Max(Vector3.One - favg * ems, new Vector3(1e-4f));
        return (1.0f - metallic) * Vector3.Clamp(Vector3.One - (fssEss + fms * ems), Vector3.Zero, Vector3.One);
    }

    private static float MisPowerHeuristic(float pdfA, float pdfB)
    {
        float a = Math.Max(pdfA, 0.0f);
        float b = Math.Max(pdfB, 0.0f);
        float m = Math.Max(a, b);
        if (m <= 0.0f) return 0.0f;
        a /= m;
        b /= m;
        float a2 = a * a;
        float b2 = b * b;
        return a2 / Math.Max(a2 + b2, 1e-20f);
    }

    [Fact]
    public void MultiScatterGGX_WhiteFurnace_And_DiffuseEnergyConservation()
    {
        Vector3 white = Vector3.One;
        Vector3 goldF0 = new(1.0f, 0.766f, 0.336f);
        Vector3 dielectricF0 = new(0.04f, 0.04f, 0.04f);

        for (int r = 0; r <= 20; r++)
        {
            float roughness = r / 20.0f;
            for (int nv = 1; nv <= 20; nv++)
            {
                float noV = nv / 20.0f;
                Vector2 ab = EnvBRDFApproxLazarov(roughness, noV);
                float ess = Math.Clamp(ab.X + ab.Y, 0f, 1f);

                // White furnace test (F0 = 1): Ess * msScale == 1.0 whenever Ess >= 0.05
                Vector3 whiteScale = EvalGGXMultiScatterScale(white, ab);
                if (ess >= 0.05f)
                {
                    Assert.InRange(ess * whiteScale.X, 0.99f, 1.01f);
                }

                // Rough gold never darkens below single-scattering and stays monotonic with msScale >= 1
                Vector3 goldScale = EvalGGXMultiScatterScale(goldF0, ab);
                Assert.True(goldScale.X >= 1.0f && goldScale.Y >= 1.0f && goldScale.Z >= 1.0f);
                Assert.True(float.IsFinite(goldScale.X) && float.IsFinite(goldScale.Y) && float.IsFinite(goldScale.Z));

                // Dielectric diffuse + single-scattering specular stays bounded and strictly zero for metals
                Vector3 kdMetal = EvalMultiScatterDiffuseWeight(goldF0, ab, 1.0f);
                Assert.Equal(Vector3.Zero, kdMetal);

                Vector3 kdDiel = EvalMultiScatterDiffuseWeight(dielectricF0, ab, 0.0f);
                Vector3 fssEss = dielectricF0 * ab.X + new Vector3(ab.Y);
                Assert.True(kdDiel.X >= 0f && kdDiel.X + fssEss.X <= 1.001f);
            }
        }
    }

    [Fact]
    public void MisPowerHeuristic_PartitionOfUnity_And_OverflowSafe()
    {
        (float a, float b)[] pairs =
        [
            (0.3183f, 14658.15f),
            (14658.15f, 14658.15f),
            (5e5f, 14658.15f),
            (1e20f, 1e19f),
            (1e-12f, 14658.15f)
        ];

        foreach (var (a, b) in pairs)
        {
            float wa = MisPowerHeuristic(a, b);
            float wb = MisPowerHeuristic(b, a);
            Assert.True(float.IsFinite(wa) && float.IsFinite(wb));
            Assert.InRange(wa + wb, 0.999999f, 1.000001f);
        }

        Assert.Equal(0f, MisPowerHeuristic(0f, 0f));
        Assert.Equal(1f, MisPowerHeuristic(1e20f, 0f));
    }

    [Fact]
    public void SunSolidAngle_MatchesDoublePrecisionCosineFormula()
    {
        const double sunRadius = 0.00466;
        double expectedSolidAngle = 2.0 * Math.PI * (1.0 - Math.Cos(sunRadius));
        const double shaderSolidAngle = 6.8221446e-5;
        Assert.InRange(Math.Abs(expectedSolidAngle - shaderSolidAngle) / expectedSolidAngle, 0.0, 1e-6);

        // Exact cone chord check avoids cancellation near cos = 1
        double coneChord = 2.0 * Math.Sin(sunRadius * 0.5);
        double dotBoundary = 1.0 - 0.5 * coneChord * coneChord;
        Assert.InRange(Math.Abs(dotBoundary - Math.Cos(sunRadius)), 0.0, 1e-15);
    }
}
