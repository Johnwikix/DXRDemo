using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace DXRDemo.DXR;

public sealed class DxrShaderCompiler : IDisposable
{
    public byte[] DxilBytes { get; private set; } = null!;

    private readonly DxrLibraryCache _cache;
    public DxrShaderCompiler() : this(DxrLibraryCache.Shared) { }
    internal DxrShaderCompiler(DxrLibraryCache cache) => _cache = cache;
    internal LibraryCacheResult CacheResult { get; private set; }

    private static string? _dxcPath;
    private static readonly object _lock = new();

    private static string FindDxcPath()
    {
        if (_dxcPath != null)
            return _dxcPath;

        lock (_lock)
        {
            if (_dxcPath != null)
                return _dxcPath;

            var searched = new List<string>();

            // 1. Environment override
            string? env = Environment.GetEnvironmentVariable("DXR_DXC_PATH");
            if (!string.IsNullOrEmpty(env) && File.Exists(env))
                return _dxcPath = env;

            string arch = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => "arm64",
                Architecture.X86   => "x86",
                _                  => "x64",
            };

            // Use the packaged compiler matching our shader features before an
            // installed Windows SDK, which may predate Shader Model 6.9.
            string bundled = Path.Combine(AppContext.BaseDirectory, "dxc.exe");
            searched.Add(bundled);
            if (File.Exists(bundled))
                return _dxcPath = bundled;

            // Installed Windows SDKs (registry root + default Program Files roots)
            var roots = new[]
            {
                ReadSdkRootFromRegistry(),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            }.Where(r => !string.IsNullOrEmpty(r)).Select(r => r!).Distinct();

            var candidates = new List<(Version Version, string Path)>();
            foreach (string root in roots)
            {
                string binDir = Path.Combine(root, "Windows Kits", "10", "bin");
                if (!Directory.Exists(binDir))
                    continue;

                foreach (string verDir in Directory.EnumerateDirectories(binDir))
                {
                    if (!Version.TryParse(Path.GetFileName(verDir), out Version? ver))
                        continue;

                    string candidate = Path.Combine(verDir, arch, "dxc.exe");
                    searched.Add(candidate);
                    if (File.Exists(candidate))
                        candidates.Add((ver, candidate));
                }
            }

            if (candidates.Count > 0)
            {
                candidates.Sort((a, b) => b.Version.CompareTo(a.Version));
                return _dxcPath = candidates[0].Path;
            }

            // 4. PATH fallback (CreateProcess resolves "dxc" via PATH)
            string? pathResolved = ResolveFromPath("dxc.exe");
            if (pathResolved != null)
                return _dxcPath = pathResolved;

            throw new FileNotFoundException(
                "dxc.exe not found. Install Windows SDK, add DXC to PATH, " +
                $"or set DXR_DXC_PATH.\nSearched:\n  {string.Join("\n  ", searched)}");
        }
    }

    private static string? ReadSdkRootFromRegistry()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows Kits\Installed Roots");
            return key?.GetValue("KitsRoot10") as string;
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveFromPath(string fileName)
    {
        try
        {
            string? path = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrEmpty(path))
                return null;

            foreach (string dir in path.Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(dir))
                    continue;
                string candidate = Path.Combine(dir.Trim(), fileName);
                if (File.Exists(candidate))
                    return candidate;
            }
        }
        catch
        {
        }
        return null;
    }

    /// <summary>
    /// 编译 DXR 库。内联遍历要求 DXR Tier 1.1，材质重排另要求 SM 6.9。
    /// </summary>
    public void CompileLibrary(string entryHlsl, bool useShaderModel69 = false, bool inlineTraversal = false, bool reorderThreads = false)
        => Compile(entryHlsl, useShaderModel69 ? "lib_6_9" : "lib_6_5", null, inlineTraversal, useShaderModel69, reorderThreads);

    internal void CompileSharcLibrary(string entryHlsl, bool model69, string directory)
        => Compile(entryHlsl, model69 ? "lib_6_9" : "lib_6_6", null, true, model69, false, directory);

    /// <summary>Compiles a compute entry point for reconstruction preparation or output encoding.</summary>
    /// <param name="entryHlsl">The HLSL source path.</param>
    /// <param name="entryPoint">The compute shader entry point.</param>
    public void CompileCompute(string entryHlsl, string entryPoint)
        => Compile(entryHlsl, "cs_6_0", entryPoint);

    private void Compile(string entryHlsl, string profile, string? entryPoint, bool inlineTraversal = false, bool useShaderModel69 = false, bool reorderThreads = false, string? sharcDirectory = null)
    {
        if (!File.Exists(entryHlsl))
            throw new FileNotFoundException("HLSL not found.", entryHlsl);

        string dxcPath = FindDxcPath();

        string dir = Path.GetDirectoryName(entryHlsl) ?? string.Empty;
        var arguments = new List<string>();
        arguments.Add("-T"); arguments.Add(profile);
        arguments.Add("-I"); arguments.Add(dir);
        arguments.Add("-D"); arguments.Add($"DXR_SHADER_MODEL_69={(useShaderModel69 ? 1 : 0)}");
        arguments.Add("-D"); arguments.Add($"DXR_INLINE_TRAVERSAL={(inlineTraversal ? 1 : 0)}");
        arguments.Add("-D"); arguments.Add($"DXR_REORDER_THREADS={(inlineTraversal && useShaderModel69 && reorderThreads ? 1 : 0)}");
        if (sharcDirectory != null)
        {
            arguments.Add("-enable-16bit-types");
            arguments.Add("-I"); arguments.Add(sharcDirectory);
            arguments.Add("-D"); arguments.Add("DXR_SHARC=1");
        }
        if (entryPoint != null) { arguments.Add("-E"); arguments.Add(entryPoint); }
        arguments.Add(entryHlsl);
        CacheResult = LibraryCacheResult.Bypass;
        // 小型计算和光栅阶段的预处理成本已接近编译成本。自定义 SHaRC 头生成的 DXIL 不写入缓存。
        if (entryPoint != null || sharcDirectory != null || Environment.GetEnvironmentVariable("DXR_LIBRARY_CACHE") == "0")
        {
            DxilBytes = RunDxc(dxcPath, arguments, false);
            return;
        }

        byte[] CompileLibrary() => RunDxc(dxcPath, arguments, false);
        byte[]? Identify() => DxrLibraryCache.Key(dxcPath, arguments, () => RunDxc(dxcPath, arguments, true));
        DxilBytes = _cache.Get(Identify, CompileLibrary, out var result);
        CacheResult = result;
    }

    private static byte[] RunDxc(string dxcPath, List<string> arguments, bool preprocess)
    {
        string outFile = Path.Combine(Path.GetTempPath(), "dxr_" + Guid.NewGuid().ToString("N") + (preprocess ? ".hlsl" : ".dxil"));
        try
        {
            var psi = new ProcessStartInfo(dxcPath)
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            if (preprocess) psi.ArgumentList.Add("-P");
            psi.ArgumentList.Add(preprocess ? "-Fi" : "-Fo");
            psi.ArgumentList.Add(outFile);
            foreach (string arg in arguments) psi.ArgumentList.Add(arg);

            using var proc = Process.Start(psi);
            if (proc == null)
                throw new InvalidOperationException($"Failed to start {dxcPath}. Is DXC installed?");

            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(30000);

            if (proc.ExitCode != 0)
                throw new InvalidOperationException(
                    $"dxc.exe failed (exit {proc.ExitCode}):\n{stderr}");

            return File.ReadAllBytes(outFile);
        }
        finally
        {
            if (File.Exists(outFile))
                File.Delete(outFile);
        }
    }

    public void Dispose() { }
}
