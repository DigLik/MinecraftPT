using System.Runtime.InteropServices;

namespace MinecraftPT.ShaderCompiler;

/// <summary>
/// Ensures native downstream compiler libraries bundled with Slangc.NET (such as slang-glslang)
/// are discoverable by slang-compiler.dll even when no external Vulkan SDK / spirv-opt is on PATH.
/// </summary>
public static partial class SlangNativeBootstrap
{
    private static int _initialized;

    public static void EnsureInitialized()
    {
        if (Interlocked.Exchange(ref _initialized, 1) != 0)
            return;

        string? nativeDir = FindSlangNativeDirectory();
        if (string.IsNullOrEmpty(nativeDir) || !Directory.Exists(nativeDir))
            return;

        if (OperatingSystem.IsWindows())
        {
            SetDllDirectory(nativeDir);

            string currentPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            if (!currentPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Any(p => string.Equals(p.TrimEnd('\\'), nativeDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
            {
                Environment.SetEnvironmentVariable("PATH", $"{nativeDir}{Path.PathSeparator}{currentPath}");
            }
        }

        foreach (string libPath in Directory.EnumerateFiles(nativeDir, "*slang-glslang*"))
        {
            NativeLibrary.TryLoad(libPath, out _);
        }
    }

    private static string? FindSlangNativeDirectory()
    {
        string? rid = GetPortableRid();
        if (rid == null)
            return null;

        string candidate = Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native");
        if (Directory.Exists(candidate))
            return candidate;

        // When running under `dotnet run` or test runners without copying runtimes/ into BaseDirectory,
        // resolve the actual loaded slang-compiler directory via the NuGet assembly / .deps probing.
        if (NativeLibrary.TryLoad("slang-compiler", typeof(Slangc.NET.SlangCompiler).Assembly, null, out nint handle))
        {
            if (OperatingSystem.IsWindows())
            {
                string? modulePath = GetWindowsModulePath(handle);
                string? dir = Path.GetDirectoryName(modulePath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    return dir;
            }
        }

        return null;
    }

    private static string? GetPortableRid()
    {
        string? os = OperatingSystem.IsWindows() ? "win"
            : OperatingSystem.IsLinux() ? "linux"
            : OperatingSystem.IsMacOS() ? "osx"
            : null;

        string? arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => null
        };

        return os != null && arch != null ? $"{os}-{arch}" : null;
    }

    private static string? GetWindowsModulePath(nint moduleHandle)
    {
        Span<char> buffer = stackalloc char[1024];
        uint len = GetModuleFileName(moduleHandle, ref MemoryMarshal.GetReference(buffer), (uint)buffer.Length);
        return len > 0 && len < buffer.Length ? new string(buffer[..(int)len]) : null;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "SetDllDirectoryW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetDllDirectory(string lpPathName);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleFileNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetModuleFileName(nint hModule, ref char lpFilename, uint nSize);
}
