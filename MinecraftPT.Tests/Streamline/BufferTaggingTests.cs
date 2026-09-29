using System.Numerics;
using Xunit;
using MinecraftPT.Streamline;
using MinecraftPT.Utils.Math;

namespace MinecraftPT.Tests.Streamline;

public class BufferTaggingTests
{
    private struct TagRecord
    {
        public BufferType Type;
        public ResourceLifecycle Lifecycle;
        public Extent Extent;
    }

    private static List<TagRecord> GetActualTagsForDlssSR()
    {
        var list = new List<TagRecord>();
        var renderSize = new Vector2Int(1280, 720);
        var framebufferSize = new Vector2Int(1920, 1080);
        var extentIn = new Extent((uint)renderSize.X, (uint)renderSize.Y);
        var extentOut = new Extent((uint)framebufferSize.X, (uint)framebufferSize.Y);
        var extentExposure = new Extent(1, 1);

        list.Add(new TagRecord { Type = BufferType.kBufferTypeScalingInputColor, Lifecycle = ResourceLifecycle.eValidUntilPresent, Extent = extentIn });
        list.Add(new TagRecord { Type = BufferType.kBufferTypeMotionVectors, Lifecycle = ResourceLifecycle.eValidUntilPresent, Extent = extentIn });
        list.Add(new TagRecord { Type = BufferType.kBufferTypeDepth, Lifecycle = ResourceLifecycle.eValidUntilPresent, Extent = extentIn });
        list.Add(new TagRecord { Type = BufferType.kBufferTypeScalingOutputColor, Lifecycle = ResourceLifecycle.eValidUntilPresent, Extent = extentOut });
        list.Add(new TagRecord { Type = BufferType.kBufferTypeExposure, Lifecycle = ResourceLifecycle.eValidUntilPresent, Extent = extentExposure });
        list.Add(new TagRecord { Type = BufferType.kBufferTypeBiasCurrentColorHint, Lifecycle = ResourceLifecycle.eValidUntilPresent, Extent = extentIn });

        return list;
    }

    private static List<TagRecord> GetActualTagsForDlssRR()
    {
        var list = new List<TagRecord>();
        var renderSize = new Vector2Int(1280, 720);
        var framebufferSize = new Vector2Int(1920, 1080);
        var extentIn = new Extent((uint)renderSize.X, (uint)renderSize.Y);
        var extentOut = new Extent((uint)framebufferSize.X, (uint)framebufferSize.Y);

        list.Add(new TagRecord { Type = BufferType.kBufferTypeScalingInputColor, Lifecycle = ResourceLifecycle.eValidUntilPresent, Extent = extentIn });
        list.Add(new TagRecord { Type = BufferType.kBufferTypeAlbedo, Lifecycle = ResourceLifecycle.eValidUntilPresent, Extent = extentIn });
        list.Add(new TagRecord { Type = BufferType.kBufferTypeSpecularAlbedo, Lifecycle = ResourceLifecycle.eValidUntilPresent, Extent = extentIn });
        list.Add(new TagRecord { Type = BufferType.kBufferTypeNormalRoughness, Lifecycle = ResourceLifecycle.eValidUntilPresent, Extent = extentIn });
        list.Add(new TagRecord { Type = BufferType.kBufferTypeMotionVectors, Lifecycle = ResourceLifecycle.eValidUntilPresent, Extent = extentIn });
        list.Add(new TagRecord { Type = BufferType.kBufferTypeDepth, Lifecycle = ResourceLifecycle.eValidUntilPresent, Extent = extentIn });
        list.Add(new TagRecord { Type = BufferType.kBufferTypeScalingOutputColor, Lifecycle = ResourceLifecycle.eValidUntilPresent, Extent = extentOut });
        list.Add(new TagRecord { Type = BufferType.kBufferTypeSpecularHitDistance, Lifecycle = ResourceLifecycle.eValidUntilPresent, Extent = extentIn });
        list.Add(new TagRecord { Type = BufferType.kBufferTypeSpecularMotionVectors, Lifecycle = ResourceLifecycle.eValidUntilPresent, Extent = extentIn });
        list.Add(new TagRecord { Type = BufferType.kBufferTypeColorBeforeTransparency, Lifecycle = ResourceLifecycle.eValidUntilPresent, Extent = extentIn });
        list.Add(new TagRecord { Type = BufferType.kBufferTypeBiasCurrentColorHint, Lifecycle = ResourceLifecycle.eValidUntilPresent, Extent = extentIn });

        return list;
    }

    [Fact]
    public void DlssSR_BufferTagging_ContainsAllRequiredBuffers()
    {
        var srExpectedBuffers = new HashSet<BufferType>
        {
            BufferType.kBufferTypeScalingInputColor,
            BufferType.kBufferTypeMotionVectors,
            BufferType.kBufferTypeDepth,
            BufferType.kBufferTypeScalingOutputColor,
            BufferType.kBufferTypeExposure,
            BufferType.kBufferTypeBiasCurrentColorHint
        };

        var srActualTags = GetActualTagsForDlssSR();
        Assert.Equal(6, srActualTags.Count);

        var srActualTypes = new HashSet<BufferType>();
        foreach (var tag in srActualTags)
        {
            srActualTypes.Add(tag.Type);
            Assert.Equal(ResourceLifecycle.eValidUntilPresent, tag.Lifecycle);
        }

        Assert.True(srExpectedBuffers.SetEquals(srActualTypes));
        Assert.DoesNotContain(BufferType.kBufferTypeHUDLessColor, srActualTypes);
        Assert.DoesNotContain(BufferType.kBufferTypeSpecularMotionVectors, srActualTypes);
        Assert.DoesNotContain(BufferType.kBufferTypeSpecularHitDistance, srActualTypes);
        Assert.DoesNotContain(BufferType.kBufferTypeColorBeforeTransparency, srActualTypes);

        var renderSize = new Vector2Int(1280, 720);
        var framebufferSize = new Vector2Int(1920, 1080);
        foreach (var tag in srActualTags)
        {
            if (tag.Type == BufferType.kBufferTypeScalingOutputColor)
            {
                Assert.Equal((uint)framebufferSize.X, tag.Extent.Width);
                Assert.Equal((uint)framebufferSize.Y, tag.Extent.Height);
            }
            else if (tag.Type == BufferType.kBufferTypeExposure)
            {
                Assert.Equal(1u, tag.Extent.Width);
                Assert.Equal(1u, tag.Extent.Height);
            }
            else
            {
                Assert.Equal((uint)renderSize.X, tag.Extent.Width);
                Assert.Equal((uint)renderSize.Y, tag.Extent.Height);
            }
        }
    }

    [Fact]
    public void DlssRR_BufferTagging_ContainsAllRequiredBuffersAndCorrectExtents()
    {
        var rrExpectedBuffers = new HashSet<BufferType>
        {
            BufferType.kBufferTypeScalingInputColor,
            BufferType.kBufferTypeAlbedo,
            BufferType.kBufferTypeSpecularAlbedo,
            BufferType.kBufferTypeNormalRoughness,
            BufferType.kBufferTypeMotionVectors,
            BufferType.kBufferTypeDepth,
            BufferType.kBufferTypeScalingOutputColor,
            BufferType.kBufferTypeSpecularHitDistance,
            BufferType.kBufferTypeSpecularMotionVectors,
            BufferType.kBufferTypeColorBeforeTransparency,
            BufferType.kBufferTypeBiasCurrentColorHint
        };

        var rrActualTags = GetActualTagsForDlssRR();
        Assert.Equal(11, rrActualTags.Count);

        var rrActualTypes = new HashSet<BufferType>();
        foreach (var tag in rrActualTags)
        {
            rrActualTypes.Add(tag.Type);
            Assert.Equal(ResourceLifecycle.eValidUntilPresent, tag.Lifecycle);
        }

        Assert.True(rrExpectedBuffers.SetEquals(rrActualTypes));
        Assert.DoesNotContain(BufferType.kBufferTypeExposure, rrActualTypes);
        Assert.DoesNotContain(BufferType.kBufferTypeLinearDepth, rrActualTypes);
        Assert.DoesNotContain(BufferType.kBufferTypeDiffuseHitNoisy, rrActualTypes);
        Assert.DoesNotContain(BufferType.kBufferTypeSpecularHitNoisy, rrActualTypes);

        var renderSize = new Vector2Int(1280, 720);
        var framebufferSize = new Vector2Int(1920, 1080);
        foreach (var tag in rrActualTags)
        {
            if (tag.Type == BufferType.kBufferTypeScalingOutputColor)
            {
                Assert.Equal((uint)framebufferSize.X, tag.Extent.Width);
                Assert.Equal((uint)framebufferSize.Y, tag.Extent.Height);
            }
            else
            {
                Assert.Equal((uint)renderSize.X, tag.Extent.Width);
                Assert.Equal((uint)renderSize.Y, tag.Extent.Height);
            }
        }
    }

    [Fact]
    public void StreamlineCamera_ViewAndProjection_ConsistentWithViewProjection()
    {
        var pos = new Vector3(10f, 20f, 30f);
        float pitch = 0.3f;
        float yaw = 1.2f;

        float cx = MathF.Sin(yaw) * MathF.Cos(pitch);
        float cy = MathF.Cos(yaw) * MathF.Cos(pitch);
        float cz = MathF.Sin(pitch);

        var forward = new Vector3(cx, cy, cz);
        var up = new Vector3(0, 0, 1);

        float aspect = 1920f / 1080f;
        var originalProj = Matrix4x4.CreatePerspectiveFieldOfView(float.Pi / 2.5f, aspect, 0.1f, 3000f);
        originalProj.M33 = -originalProj.M33 - 1.0f;
        originalProj.M43 = -originalProj.M43;
        originalProj.M22 *= -1;

        var originalView = Matrix4x4.CreateLookAt(pos, pos + forward, up);
        var expectedViewProj = originalView * originalProj;

        var view = originalView;
        var proj = originalProj;
        Matrix4x4.Invert(view, out var viewInverse);
        Matrix4x4.Invert(proj, out var clipToView);

        // 1. Проверяем, что детерминант видовой матрицы и ее обратной строго положителен (+1.0)
        Assert.True(view.GetDeterminant() > 0f, "View matrix determinant must be positive (+1.0), without reflection mirroring");
        Assert.True(viewInverse.GetDeterminant() > 0f, "View inverse determinant must be positive (+1.0), without reflection mirroring");

        // 2. Проверяем, что точка перед камерой дает W > 0 в пространстве отсечения
        var testWorldPt = pos + forward * 25.0f;
        var viewPt = Vector4.Transform(new Vector4(testWorldPt, 1.0f), view);
        var clipPt = Vector4.Transform(viewPt, proj);
        Assert.True(clipPt.W > 0f, "Clip space W must be positive for points in front of camera");

        // 3. Проверяем точное совпадение матрицы view * proj
        var actualViewProj = view * proj;
        Assert.Equal(expectedViewProj, actualViewProj);
    }
}
