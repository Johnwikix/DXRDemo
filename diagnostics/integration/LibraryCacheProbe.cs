using System.Diagnostics;
using System.Security.Cryptography;
using DXRDemo.DXR;

internal static class LibraryCacheProbe
{
    internal static void Run(string[] args)
    {
        int child = Array.IndexOf(args, "--read-library");
        string root = child >= 0 ? args[child + 1] :
            Directory.CreateDirectory(Path.GetFullPath(Path.Combine("output", "dxil-" + Guid.NewGuid().ToString("N")))).FullName;
        string shader = Path.Combine(AppContext.BaseDirectory, "Shaders", "DXR", "SceneTrace.hlsl");
        var shared = new DxrLibraryCache(root);
        byte[] Scene(LibraryCacheResult expected)
        {
            using var compiler = new DxrShaderCompiler(shared);
            var watch = Stopwatch.StartNew();
            compiler.CompileLibrary(shader, true, true);
            watch.Stop();
            Console.WriteLine($"SceneTrace lib_6_9 {compiler.CacheResult} ms={watch.Elapsed.TotalMilliseconds:R} bytes={compiler.DxilBytes.Length}");
            Check(compiler.CacheResult == expected, $"expected {expected}");
            return compiler.DxilBytes;
        }

        if (child >= 0)
        {
            var bytes = Scene(LibraryCacheResult.Disk);
            Check(Convert.ToHexString(SHA256.HashData(bytes)) == args[child + 2], "disk bytes");
            return;
        }
        Console.WriteLine($"Private cache: {root}");
        byte[] first = Scene(LibraryCacheResult.Compiled);
        string expected = Convert.ToHexString(SHA256.HashData(first));
        first[0] = 0;
        Check(Convert.ToHexString(SHA256.HashData(Scene(LibraryCacheResult.Memory))) == expected, "caller changed cached data");
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet") start.ArgumentList.Add(typeof(LibraryCacheProbe).Assembly.Location);
        foreach (string arg in new[] { "--library-cache", "--read-library", root, expected }) start.ArgumentList.Add(arg);
        using var other = Process.Start(start)!;
        other.WaitForExit();
        Check(other.ExitCode == 0, "another process did not read the cached library");

        string fixtures = Directory.CreateDirectory(Path.Combine(root, "fixtures")).FullName;
        string file = Path.Combine(fixtures, "Tiny.hlsl");
        string header = Path.Combine(fixtures, "Nested.hlsli");
        File.WriteAllText(file, "#include \"Outer.hlsli\"\r\nexport float Example(float v) { return Value(v); }\r\n");
        File.WriteAllText(Path.Combine(fixtures, "Outer.hlsli"), "#include \"Nested.hlsli\"\r\n");
        void Change(int i) => File.WriteAllText(header, $"float Value(float v) {{ return v + {i}; }}\r\n");
        Change(1);
        string small = Path.Combine(root, "small-cache");
        var cache = new DxrLibraryCache(small);
        (LibraryCacheResult Status, byte[] Value) Compile(DxrLibraryCache owner, bool inline = false)
        {
            using var compiler = new DxrShaderCompiler(owner);
            compiler.CompileLibrary(file, false, inline);
            return (compiler.CacheResult, compiler.DxilBytes);
        }

        var a = Compile(cache);
        Check(a.Status == LibraryCacheResult.Compiled, "cold lib_6_5");
        string path = Directory.GetFiles(small, "*.dxil").Single();
        byte[] broken = File.ReadAllBytes(path);
        broken[^1] ^= 1;
        File.WriteAllBytes(path, broken);
        Check(Compile(new(small)).Status == LibraryCacheResult.Compiled, "damaged disk bytes");
        File.WriteAllBytes(path, broken[..41]);
        Check(Compile(new(small)).Status == LibraryCacheResult.Compiled, "partial write");
        Check(Compile(cache, true).Status == LibraryCacheResult.Compiled, "macro variant");
        Change(2);
        var b = Compile(cache);
        Check(b.Status == LibraryCacheResult.Compiled && !a.Value.SequenceEqual(b.Value), "nested include changed");
        File.WriteAllText(header, "#error expected failure\r\n");
        bool failed = false;
        try { Compile(cache); }
        catch (InvalidOperationException e) when (e.Message.Contains("expected failure")) { failed = true; }
        Check(failed, "cache masked DXC failure");
        Change(3);
        var parallel = Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Compile(cache)))).GetAwaiter().GetResult();
        Check(parallel.Count(r => r.Status == LibraryCacheResult.Compiled) == 1 &&
            parallel.All(r => r.Value.SequenceEqual(parallel[0].Value)), "concurrent cache fill");
        Check(Compile(new(file)).Status == LibraryCacheResult.Compiled, "unwritable cache path");
        string otherRoot = Directory.CreateDirectory(Path.Combine(root, "second path")).FullName;
        foreach (var source in Directory.GetFiles(fixtures)) File.Copy(source, Path.Combine(otherRoot, Path.GetFileName(source)));
        using (var compiler = new DxrShaderCompiler(cache))
        {
            compiler.CompileLibrary(Path.Combine(otherRoot, "Tiny.hlsl"));
            Check(compiler.CacheResult == LibraryCacheResult.Compiled, "different absolute directory");
        }

        // 模拟 DXC 运行期间依赖变化，输出不能写到运行前的键下。
        var changing = new DxrLibraryCache(Path.Combine(root, "changed"));
        int reads = 0;
        var before = SHA256.HashData("before"u8);
        var after = SHA256.HashData("after"u8);
        changing.Get(() => reads++ == 0 ? before : after, () => a.Value, out _);
        changing.Get(() => before, () => b.Value, out var retry);
        Check(retry == LibraryCacheResult.Compiled, "stored changing dependencies");

        string capacity = Path.Combine(root, "capacity");
        var bounded = new DxrLibraryCache(capacity);
        for (int i = 0; i < 40; i++)
        {
            byte[] tag = new byte[32];
            tag[0] = (byte)i;
            bounded.Get(() => tag, () => a.Value, out _);
        }
        Check(Directory.GetFiles(capacity, "*.dxil").Length == 32, "disk slot count");
        byte[] recent = new byte[32];
        recent[0] = 31;
        bounded.Get(() => recent, () => throw new InvalidOperationException("lost recent entry"), out var evicted);
        Check(evicted == LibraryCacheResult.Disk, "memory slot count");
        bounded.Get(() => new byte[32], () => b.Value, out var collision);
        Check(collision == LibraryCacheResult.Compiled, "slot collision returned another key");
        Console.WriteLine("PASS: lib_6_5/6_9, cross-process hit, absolute directory, nested include, macro, mid-compile change, damaged/truncated/unwritable cache, concurrent request, slot limits, DXC error.");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
