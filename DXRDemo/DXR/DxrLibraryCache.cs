using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DXRDemo.DXR;

internal enum LibraryCacheResult { Bypass, Compiled, Memory, Disk }

/// <summary>限于普通 DXR 库。分槽限制磁盘与内存容量，碰撞时必须核对完整键。</summary>
internal sealed class DxrLibraryCache(string directory)
{
    private const int MaxBytes = 2 * 1024 * 1024;
    private const int Header = 64;
    private readonly object[] _gates = Enumerable.Range(0, 8).Select(_ => new object()).ToArray();
    private readonly (byte[] Key, byte[] Value)?[] _memory = new (byte[], byte[])?[8];
    internal static readonly DxrLibraryCache Shared = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DXRDemo", "DXIL-v1"));

    private static bool Unavailable(Exception error) => error is IOException or UnauthorizedAccessException or
        NotSupportedException or ArgumentException or System.Security.SecurityException;

    // 不自行解析条件编译或嵌套 include。使用同一 DXC、宏和目标的完整预处理结果。
    internal static byte[]? Key(string dxc, IReadOnlyList<string> arguments, Func<byte[]> preprocess)
    {
        try
        {
            string compiler = Path.GetFullPath(dxc);
            string folder = Path.GetDirectoryName(compiler)!;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            void Add(string text)
            {
                hash.AppendData(Encoding.UTF8.GetBytes(text));
                hash.AppendData([0]);
            }
            Add(compiler);
            Add(Path.GetFullPath(arguments[^1]));
            foreach (var arg in arguments) Add(arg);
            foreach (var path in new[] { compiler, Path.Combine(folder, "dxcompiler.dll"), Path.Combine(folder, "dxil.dll") })
            {
                using var file = File.OpenRead(path);
                hash.AppendData(SHA256.HashData(file));
            }
            hash.AppendData(preprocess());
            return hash.GetHashAndReset();
        }
        catch (Exception error) when (Unavailable(error) || error is InvalidOperationException)
        {
            // 工具链不支持预处理、找不到随附 DLL 或预处理失败时，仍让正常编译报告准确错误。
            return null;
        }
    }

    internal byte[] Get(Func<byte[]?> identify, Func<byte[]> compile, out LibraryCacheResult result)
    {
        result = LibraryCacheResult.Bypass;
        byte[]? key = identify();
        if (key == null || !Path.IsPathFullyQualified(directory)) return compile();
        int slot = key[0] % _memory.Length;
        lock (_gates[slot])
        {
            if (_memory[slot] is { } hit && key.AsSpan().SequenceEqual(hit.Key))
            {
                result = LibraryCacheResult.Memory;
                // DxilBytes 是可写的公共数组，不能将缓存所有权交给调用方。
                return (byte[])hit.Value.Clone();
            }
            string file = Path.Combine(directory, $"{key[0] % 32:X2}.dxil");
            byte[]? bytes = Read(file, key);
            if (bytes == null)
            {
                bytes = compile();
                result = LibraryCacheResult.Compiled;
                // 正常编译始终使用原始入口文件。编译期间若工具或输入发生变化，不写入旧键。
                if (!Valid(bytes) || !key.AsSpan().SequenceEqual(identify())) return bytes;
                Write(file, key, bytes);
            }
            else result = LibraryCacheResult.Disk;
            _memory[slot] = (key, (byte[])bytes.Clone());
            return bytes;
        }
    }

    private static byte[] Checksum(byte[] key, byte[] value)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(key);
        hash.AppendData(value);
        return hash.GetHashAndReset();
    }

    private static bool Valid(byte[] value) => value.Length is >= 32 and <= MaxBytes &&
        value.AsSpan(0, 4).SequenceEqual("DXBC"u8) &&
        BinaryPrimitives.ReadUInt32LittleEndian(value.AsSpan(24)) == value.Length;

    private static byte[]? Read(string file, byte[] key)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is < Header + 32 or > Header + MaxBytes) return null;
            Span<byte> header = stackalloc byte[Header];
            stream.ReadExactly(header);
            if (!header[..32].SequenceEqual(key)) return null;
            var value = new byte[stream.Length - Header];
            stream.ReadExactly(value);
            return Valid(value) && header[32..].SequenceEqual(Checksum(key, value)) ? value : null;
        }
        catch (Exception error) when (Unavailable(error)) { return null; }
    }

    private void Write(string file, byte[] key, byte[] value)
    {
        try
        {
            Directory.CreateDirectory(directory);
            // 独占写句柄只覆盖发布过程，不互斥读缓存与 DXC 编译。并发写冲突允许跳过持久化。
            using var gate = new FileStream(Path.Combine(directory, "writer.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            string temporary = Path.Combine(directory, "pending.tmp");
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(key);
                stream.Write(Checksum(key, value));
                stream.Write(value);
            }
            File.Move(temporary, file, true);
        }
        catch (Exception error) when (Unavailable(error)) { Trace.WriteLine(error.Message); }
    }
}
