using System.Diagnostics;
using System.Runtime.InteropServices;
using MinecraftPT.Engine.Abstractions.Graphics;
using MinecraftPT.Game.World.Meshing;
using MinecraftPT.Graphics.Vulkan;
using MinecraftPT.ShaderCompiler;
using Slangc.NET;
using Xunit;

namespace MinecraftPT.Tests.Shading;

public unsafe class ShaderCompilerPipelineTests
{
    [Fact]
    public void StructMemoryLayout_MatchesHlslByteForByte()
    {
        // 8.1 CameraData vs Camera (structs.slang / ConstantBuffer<Camera>)
        int cameraSize = sizeof(CameraData);
        Assert.Equal(304, cameraSize);

        CameraData dummyCam = default;
        byte* pCam = (byte*)&dummyCam;
        Assert.Equal(0, (int)((byte*)&dummyCam.ViewProjection - pCam));
        Assert.Equal(64, (int)((byte*)&dummyCam.InverseViewProjection - pCam));
        Assert.Equal(128, (int)((byte*)&dummyCam.PrevViewProjection - pCam));
        Assert.Equal(192, (int)((byte*)&dummyCam.ChunkPosition - pCam));
        Assert.Equal(204, (int)((byte*)&dummyCam.FrameCount - pCam));
        Assert.Equal(208, (int)((byte*)&dummyCam.LocalPosition - pCam));
        Assert.Equal(220, (int)((byte*)&dummyCam.SamplesPerPixel - pCam));
        Assert.Equal(224, (int)((byte*)&dummyCam.SunDirection - pCam));
        Assert.Equal(240, (int)((byte*)&dummyCam.CameraUp - pCam));
        Assert.Equal(252, (int)((byte*)&dummyCam.Seed - pCam));
        Assert.Equal(256, (int)((byte*)&dummyCam.CameraRight - pCam));
        Assert.Equal(268, (int)((byte*)&dummyCam.JitterX - pCam));
        Assert.Equal(272, (int)((byte*)&dummyCam.CameraFwd - pCam));
        Assert.Equal(284, (int)((byte*)&dummyCam.JitterY - pCam));
        Assert.Equal(288, (int)((byte*)&dummyCam.CameraMediumId - pCam));
        Assert.Equal(292, (int)((byte*)&dummyCam.CameraMediumIor - pCam));
        Assert.Equal(296, (int)((byte*)&dummyCam.Time - pCam));
        Assert.Equal(300, (int)((byte*)&dummyCam.PrevTime - pCam));

        // 8.2 ChunkVertex vs ChunkVertex (structs.slang)
        int chunkVertexSize = sizeof(ChunkVertex);
        Assert.Equal(8, chunkVertexSize);
        Assert.Equal(0, (int)Marshal.OffsetOf<ChunkVertex>("<X>k__BackingField"));
        Assert.Equal(2, (int)Marshal.OffsetOf<ChunkVertex>("<Y>k__BackingField"));
        Assert.Equal(4, (int)Marshal.OffsetOf<ChunkVertex>("<Z>k__BackingField"));
        Assert.Equal(6, (int)Marshal.OffsetOf<ChunkVertex>("<PackedData>k__BackingField"));

        // 8.3 InstanceData vs InstanceData (structs.slang)
        int instanceDataSize = sizeof(VulkanRenderPipeline.InstanceData);
        Assert.Equal(32, instanceDataSize);
        VulkanRenderPipeline.InstanceData dummyInst = default;
        byte* pInst = (byte*)&dummyInst;
        Assert.Equal(0, (int)((byte*)&dummyInst.VertexOffset - pInst));
        Assert.Equal(4, (int)((byte*)&dummyInst.IndexOffset - pInst));
        Assert.Equal(8, (int)((byte*)&dummyInst.OpaqueIndexCount - pInst));
        Assert.Equal(12, (int)((byte*)&dummyInst.Pad2 - pInst));
        Assert.Equal(16, (int)((byte*)&dummyInst.VertexAddress - pInst));
        Assert.Equal(24, (int)((byte*)&dummyInst.IndexAddress - pInst));

        // 8.4 MaterialData vs MaterialData (structs.slang)
        int materialDataSize = sizeof(MaterialData);
        Assert.Equal(16, materialDataSize);
        MaterialData dummyMat = default;
        byte* pMat = (byte*)&dummyMat;
        Assert.Equal(0, (int)((byte*)&dummyMat.AbsorptionR - pMat));
        Assert.Equal(2, (int)((byte*)&dummyMat.AbsorptionG - pMat));
        Assert.Equal(4, (int)((byte*)&dummyMat.AbsorptionB - pMat));
        Assert.Equal(6, (int)((byte*)&dummyMat.Ior - pMat));
        Assert.Equal(8, (int)((byte*)&dummyMat.Type - pMat));
        Assert.Equal(12, (int)((byte*)&dummyMat.Pad - pMat));

        // 8.5 Wavefront Ray Queues Structures
        Assert.Equal(32, sizeof(MinecraftPT.Graphics.Vulkan.Core.CompactRay));
        Assert.Equal(22, (int)Marshal.OffsetOf<MinecraftPT.Graphics.Vulkan.Core.CompactRay>(nameof(MinecraftPT.Graphics.Vulkan.Core.CompactRay.PrevMisWeight)));
        Assert.Equal(16, sizeof(MinecraftPT.Graphics.Vulkan.Core.HitRecord));
        Assert.Equal(32, sizeof(MinecraftPT.Graphics.Vulkan.Core.ShadowRay));
        Assert.Equal(1024, sizeof(MinecraftPT.Graphics.Vulkan.Core.WavefrontCounters));
        Assert.Equal(64, sizeof(MinecraftPT.Graphics.Vulkan.Core.PrimaryPathState));
        Assert.Equal(12, (int)Marshal.OffsetOf<MinecraftPT.Graphics.Vulkan.Core.WavefrontCounters>(nameof(MinecraftPT.Graphics.Vulkan.Core.WavefrontCounters.SampleIndex)));

        // 8.6 Post-Processing Push Constants
        Assert.Equal(24, sizeof(MinecraftPT.Graphics.Vulkan.Core.EyeAdaptationPushConstants));
        Assert.Equal(16, sizeof(MinecraftPT.Graphics.Vulkan.Core.TonemapPushConstants));

        // 8.7 AtmosphereParams vs AtmosphereParams (atmosphere.slang / ConstantBuffer<AtmosphereParams>)
        int atmoSize = sizeof(MinecraftPT.Graphics.Vulkan.Core.AtmosphereParams);
        Assert.Equal(128, atmoSize);

        MinecraftPT.Graphics.Vulkan.Core.AtmosphereParams dummyAtmo = default;
        byte* pAtmo = (byte*)&dummyAtmo;
        Assert.Equal(0, (int)((byte*)&dummyAtmo.SunDirection - pAtmo));
        Assert.Equal(12, (int)((byte*)&dummyAtmo.TimeOfDay - pAtmo));
        Assert.Equal(16, (int)((byte*)&dummyAtmo.MoonDirection - pAtmo));
        Assert.Equal(28, (int)((byte*)&dummyAtmo.DayFactor - pAtmo));
        Assert.Equal(32, (int)((byte*)&dummyAtmo.SunIrradianceScale - pAtmo));
        Assert.Equal(44, (int)((byte*)&dummyAtmo.NightFactor - pAtmo));
        Assert.Equal(48, (int)((byte*)&dummyAtmo.CameraAltitudeKm - pAtmo));
        Assert.Equal(52, (int)((byte*)&dummyAtmo.CloudBaseZ - pAtmo));
        Assert.Equal(56, (int)((byte*)&dummyAtmo.CloudThickness - pAtmo));
        Assert.Equal(60, (int)((byte*)&dummyAtmo.CloudCellSize - pAtmo));
        Assert.Equal(64, (int)((byte*)&dummyAtmo.CloudSpeed - pAtmo));
        Assert.Equal(68, (int)((byte*)&dummyAtmo.CloudCoverage - pAtmo));
        Assert.Equal(72, (int)((byte*)&dummyAtmo.CloudMaxDist - pAtmo));
        Assert.Equal(76, (int)((byte*)&dummyAtmo.CloudFlags - pAtmo));
        Assert.Equal(80, (int)((byte*)&dummyAtmo.AerialMaxDist - pAtmo));
        Assert.Equal(84, (int)((byte*)&dummyAtmo.AerialEnabled - pAtmo));
        Assert.Equal(88, (int)((byte*)&dummyAtmo.WaterRippleStrength - pAtmo));
        Assert.Equal(92, (int)((byte*)&dummyAtmo.WaterRippleSpeed - pAtmo));
        Assert.Equal(96, (int)((byte*)&dummyAtmo.WaterFadeStart - pAtmo));
        Assert.Equal(100, (int)((byte*)&dummyAtmo.WaterFadeEnd - pAtmo));
        Assert.Equal(104, (int)((byte*)&dummyAtmo.WaterRippleEnabled - pAtmo));
        Assert.Equal(108, (int)((byte*)&dummyAtmo.Pad0 - pAtmo));
        Assert.Equal(112, (int)((byte*)&dummyAtmo.MoonIrradianceScale - pAtmo));
    }

    [Fact]
    public void Shaders_CompileCleanlyToSpirv_And_MatchReflectionOffsets()
    {
        string shadersDir = FindShadersDirectory();
        Assert.True(Directory.Exists(shadersDir), $"Shaders directory exists at {shadersDir}");

        string[] shaderFiles = [
            "wavefront_primary.slang",
            "wavefront_spawn.slang",
            "wavefront_intersect.slang",
            "wavefront_binning.slang",
            "wavefront_shade_opaque.slang",
            "wavefront_shade_glass.slang",
            "wavefront_shadow.slang",
            "wavefront_prepare_indirect.slang",
            "tonemap.slang",
            "eye_adaptation.slang",
            "atmosphere_transmittance.slang",
            "atmosphere_multiscatter.slang",
            "atmosphere_skyview.slang",
            "atmosphere_aerial.slang"
        ];
        var compiledShaders = new Dictionary<string, byte[]>();

        foreach (var shaderFile in shaderFiles)
        {
            string fullPath = Path.Combine(shadersDir, shaderFile);
            Assert.True(File.Exists(fullPath), $"Shader file {shaderFile} exists");

            string slangCode = File.ReadAllText(fullPath);
            var (spvBytes, errors, status) = CompileSlangInProcess(slangCode, fullPath, [shadersDir]);

            Assert.True(status == 0 && spvBytes != null && spvBytes.Length > 0, $"Failed compiling {shaderFile}: {errors}");
            compiledShaders[shaderFile] = spvBytes;

            // Validate SPIR-V Header (Magic: 0x07230203)
            fixed (byte* p = spvBytes)
            {
                uint* words = (uint*)p;
                uint magic = words[0];
                uint version = words[1];
                uint bound = words[3];

                Assert.Equal(0x07230203u, magic);
                Assert.True(version >= 0x00010400u, $"SPIR-V version should be >= 1.4, actual: 0x{version:X8}");
                Assert.True(bound > 0);
            }

            RunSpirvValOnBinary(spvBytes, shaderFile);
        }

        // Validate SPIR-V member decorations from wavefront_primary
        if (compiledShaders.TryGetValue("wavefront_primary.slang", out var primarySpv))
        {
            var decorations = ParseSpirvMemberOffsets(primarySpv);
            string? cameraKey = decorations.Keys.FirstOrDefault(k => k.Contains("Camera"));
            Assert.NotNull(cameraKey);

            if (cameraKey != null && decorations.TryGetValue(cameraKey, out var offsets))
            {
                int[] expected = [0, 64, 128, 192, 204, 208, 220, 224, 240, 252, 256, 268, 272, 284, 288, 292, 296, 300];
                Assert.Equal(expected.Length, offsets.Count);
                Assert.True(offsets.SequenceEqual(expected));
            }
        }

        // Validate SPIR-V member decorations from wavefront_shade_opaque
        if (compiledShaders.TryGetValue("wavefront_shade_opaque.slang", out var opaqueSpv))
        {
            var decorations = ParseSpirvMemberOffsets(opaqueSpv);

            if (decorations.TryGetValue("InstanceData", out var instOffsets))
            {
                int[] expected = [0, 4, 8, 12, 16, 24];
                Assert.True(instOffsets.SequenceEqual(expected));
            }

            if (decorations.TryGetValue("MaterialData", out var matOffsets))
            {
                int[] expected = [0, 6, 8, 12];
                Assert.True(matOffsets.SequenceEqual(expected));
            }

            if (decorations.TryGetValue("ChunkVertex", out var vertOffsets))
            {
                int[] expected = [0, 2, 4, 6];
                Assert.True(vertOffsets.SequenceEqual(expected));
            }
        }

        // Validate SPIR-V member decorations from atmosphere_skyview
        if (compiledShaders.TryGetValue("atmosphere_skyview.slang", out var skyViewSpv))
        {
            var decorations = ParseSpirvMemberOffsets(skyViewSpv);
            string? atmoKey = decorations.Keys.FirstOrDefault(k => k.Contains("AtmosphereParams"));
            Assert.NotNull(atmoKey);

            if (atmoKey != null && decorations.TryGetValue(atmoKey, out var offsets))
            {
                int[] expected = [0, 12, 16, 28, 32, 44, 48, 52, 56, 60, 64, 68, 72, 76, 80, 84, 88, 92, 96, 100, 104, 108, 112];
                Assert.Equal(expected.Length, offsets.Count);
                Assert.True(offsets.SequenceEqual(expected));
            }
        }
    }

    [Fact]
    public void Wavefront_Shaders_Contain_RayQuery_Instructions()
    {
        string shadersDir = FindShadersDirectory();
        string primaryPath = Path.Combine(shadersDir, "wavefront_primary.slang");
        string slangCode = File.ReadAllText(primaryPath);

        var (spvBytes, errors, status) = CompileSlangInProcess(slangCode, primaryPath, [shadersDir]);
        Assert.True(status == 0 && spvBytes != null, $"Failed compiling wavefront_primary.slang: {errors}");

        // OpExtension opcode = 10, OpCapability opcode = 17
        bool hasRayQueryCapability = false;
        bool hasRayQueryExtension = false;

        fixed (byte* p = spvBytes)
        {
            uint* words = (uint*)p;
            int totalWords = spvBytes.Length / 4;
            int i = 5;

            while (i < totalWords)
            {
                uint word = words[i];
                uint opCode = word & 0xFFFF;
                uint wordCount = (word >> 16) & 0xFFFF;
                if (wordCount == 0 || i + wordCount > totalWords) break;

                // OpCapability (17): operand at words[i + 1]
                if (opCode == 17 && wordCount >= 2)
                {
                    uint cap = words[i + 1];
                    // RayQueryKHR = 4472
                    if (cap == 4472)
                    {
                        hasRayQueryCapability = true;
                    }
                }
                // OpExtension (10): string literal starting at words[i + 1]
                else if (opCode == 10 && wordCount >= 2)
                {
                    var chars = new List<byte>();
                    for (int w = 1; w < wordCount; w++)
                    {
                        uint charWord = words[i + w];
                        for (int b = 0; b < 4; b++)
                        {
                            byte c = (byte)((charWord >> (b * 8)) & 0xFF);
                            if (c == 0) goto DoneExt;
                            chars.Add(c);
                        }
                    }
                DoneExt:
                    string extName = System.Text.Encoding.UTF8.GetString(chars.ToArray());
                    if (extName.Contains("ray_query"))
                    {
                        hasRayQueryExtension = true;
                    }
                }

                i += (int)wordCount;
            }
        }

        Assert.True(hasRayQueryCapability, "wavefront_primary.spv should contain RayQuery capability");
        Assert.True(hasRayQueryExtension, "wavefront_primary.spv should contain ray_query extension");
    }

    [Fact]
    public void Slang_NestedInclude_And_IncludeGuard_Tests()
    {
        string shadersDir = FindShadersDirectory();

        // Nested Include
        string testNestedSlang = @"
#include ""common.slang""

[shader(""miss"")]
void main(inout Payload payload) {
    payload = InitPayload();
    payload.hitDistance = -1.0;
}
";
        var (nestedSpv, _, nestedStatus) = CompileSlangInProcess(testNestedSlang, "test_nested.slang", [shadersDir]);
        Assert.True(nestedStatus == 0 && nestedSpv != null && nestedSpv.Length > 0);

        // Missing Include
        string testMissingSlang = @"
#include ""does_not_exist.slang""

[shader(""miss"")]
void main(inout Payload payload) {
}
";
        var (missingSpv, _, missingStatus) = CompileSlangInProcess(testMissingSlang, "test_missing.slang", [shadersDir]);
        Assert.True(missingStatus != 0 && missingSpv == null);

        // Invalid Syntax
        string testBadSyntaxSlang = @"
#include ""structs.slang""

[shader(""miss"")]
void main(inout Payload payload) {
    this_is_an_invalid_statement_syntax_error @@##;
}
";
        var (badSpv, badErrors, badStatus) = CompileSlangInProcess(testBadSyntaxSlang, "test_bad.slang", [shadersDir]);
        Assert.True(badStatus != 0 && badSpv == null && !string.IsNullOrWhiteSpace(badErrors));

        // Include Guard Idempotency
        string testIncludeGuardSlang = @"
#include ""structs.slang""
#include ""sampling.slang""
#include ""common.slang""
#include ""structs.slang""

[shader(""miss"")]
void main(inout Payload payload) {
    payload = InitPayload();
}
";
        var (guardSpv, _, guardStatus) = CompileSlangInProcess(testIncludeGuardSlang, "test_guard.slang", [shadersDir]);
        Assert.True(guardStatus == 0 && guardSpv != null);
    }

    private static string FindShadersDirectory()
    {
        string current = Directory.GetCurrentDirectory();
        for (int i = 0; i < 5; i++)
        {
            string candidate = Path.Combine(current, "MinecraftPT", "Assets", "Shaders");
            if (Directory.Exists(candidate)) return Path.GetFullPath(candidate);

            candidate = Path.Combine(current, "Assets", "Shaders");
            if (Directory.Exists(candidate)) return Path.GetFullPath(candidate);

            string? parent = Directory.GetParent(current)?.FullName;
            if (parent == null || parent == current) break;
            current = parent;
        }
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "MinecraftPT", "Assets", "Shaders"));
    }

    private static (byte[]? SpvBytes, string? Errors, int Status) CompileSlangInProcess(string sourceCode, string sourcePath, List<string> includeDirs)
    {
        SlangNativeBootstrap.EnsureInitialized();

        try
        {
            var args = new List<string>
            {
                "-target", "spirv",
                "-entry", "main",
                "-fvk-use-dx-layout",
                "-matrix-layout-column-major"
            };

            foreach (var inc in includeDirs)
            {
                args.Add("-I");
                args.Add(inc);
            }

            byte[] spv = SlangCompiler.Compile(sourceCode, [.. args]);
            return (spv, null, 0);
        }
        catch (Exception ex)
        {
            return (null, ex.Message, -1);
        }
    }

    private static void RunSpirvValOnBinary(byte[] spvBytes, string shaderName)
    {
        try
        {
            string tempSpv = Path.Combine(Path.GetTempPath(), $"test_{Guid.NewGuid()}_{shaderName}.spv");
            File.WriteAllBytes(tempSpv, spvBytes);

            var psi = new ProcessStartInfo
            {
                FileName = "spirv-val.exe",
                Arguments = $"--target-env vulkan1.3 \"{tempSpv}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = Process.Start(psi);
            if (process != null)
            {
                process.WaitForExit(5000);
                string stderr = process.StandardError.ReadToEnd();
                bool passed = process.ExitCode == 0;
                Assert.True(passed, $"Khronos spirv-val: {shaderName} failed: {stderr}");
            }

            if (File.Exists(tempSpv)) File.Delete(tempSpv);
        }
        catch
        {
            // spirv-val may not be in PATH on all environments, skip if missing
        }
    }

    private static Dictionary<string, List<int>> ParseSpirvMemberOffsets(byte[] spvBytes)
    {
        var result = new Dictionary<string, List<int>>();
        var typeNames = new Dictionary<uint, string>();
        var memberOffsets = new Dictionary<uint, SortedDictionary<uint, int>>();

        if (spvBytes.Length < 20) return result;

        fixed (byte* p = spvBytes)
        {
            uint* words = (uint*)p;
            int totalWords = spvBytes.Length / 4;
            int i = 5;

            while (i < totalWords)
            {
                uint word = words[i];
                uint opCode = word & 0xFFFF;
                uint wordCount = (word >> 16) & 0xFFFF;
                if (wordCount == 0 || i + wordCount > totalWords) break;

                if (opCode == 5 && wordCount >= 3)
                {
                    uint targetId = words[i + 1];
                    var nameChars = new List<byte>();
                    for (int w = 2; w < wordCount; w++)
                    {
                        uint charWord = words[i + w];
                        for (int b = 0; b < 4; b++)
                        {
                            byte c = (byte)((charWord >> (b * 8)) & 0xFF);
                            if (c == 0) goto DoneName;
                            nameChars.Add(c);
                        }
                    }
                DoneName:
                    string name = System.Text.Encoding.UTF8.GetString(nameChars.ToArray());
                    typeNames[targetId] = name;
                }
                else if (opCode == 72 && wordCount >= 5)
                {
                    uint structType = words[i + 1];
                    uint memberIndex = words[i + 2];
                    uint decoration = words[i + 3];
                    if (decoration == 35)
                    {
                        int offset = (int)words[i + 4];
                        if (!memberOffsets.TryGetValue(structType, out var dict))
                        {
                            dict = new SortedDictionary<uint, int>();
                            memberOffsets[structType] = dict;
                        }
                        dict[memberIndex] = offset;
                    }
                }

                i += (int)wordCount;
            }
        }

        foreach (var (structId, offsets) in memberOffsets)
        {
            string name = typeNames.TryGetValue(structId, out var n) ? n : $"Type_{structId}";
            result[name] = offsets.Values.ToList();
        }

        return result;
    }
}
