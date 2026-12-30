using System.Numerics;
using DXRDemo.Camera;
using DXRDemo.DXR;
using DXRDemo.Scene;
using Vortice.Direct3D12;
using Vortice.Direct3D12.Debug;

internal static class SharcProbe
{
    internal static void Run(bool requireActive)
    {
        using var layer = D3D12.D3D12GetDebugInterface<ID3D12Debug>();
        layer.EnableDebugLayer();
        using var device = DxrDevice.CreateDefault();
        using var queue = device.Device.QueryInterface<ID3D12InfoQueue>();
        using (var backend = new DxrSceneBackend { CollectSharcStatistics = true })
        {
            backend.Initialize(device);
            Console.WriteLine($"SHaRC={backend.SharcActive}, {backend.ActualShaderModel}, inline={backend.InlineTraversalActive}, {backend.SharcStatus}");
            Require(backend.SharcActive == requireActive, "SHaRC 实际状态与探针要求不一致");
            var scene = Fixture();
            backend.SetScene(scene);
            var camera = CameraFrame.Look(new(0, 0, 2), -Vector3.UnitZ, .8f, .01f, 80);
            const int width = 192, height = 108;
            using var raw = device.CreateTexture2D<Vector4>(width, height);
            using var normal = device.CreateTexture2D<Rgba32>(width, height);
            using var surface = device.CreateTexture2D<Vector4>(width, height);
            using var guide = device.CreateTexture2D<Vector4>(width, height);
            using var signals = new PbrSignals(device, width, height);
            void Trace(int frame, float environment = 1) =>
                backend.Trace(camera, frame, 1, 4, default, environment, raw, normal, surface, guide, signals);
            int frames = requireActive ? 16 : 2;
            for (int i = 0; i < frames; i++) Trace(i);
            double sum = Energy(raw);
            Require(sum > 0, "双平面间接光没有能量");
            Console.WriteLine($"frames={frames}, RGB sum={sum:R}");
            if (requireActive)
            {
                var (queries, hits) = ReadStatistics(device, backend.SharcStatistics!);
                Console.WriteLine($"SHaRC queries={queries}, hits={hits}, resets={backend.SharcResetCount}, updates={backend.SharcUpdateCount}");
                Require(queries >= hits && hits > 0, "主路径没有实际复用 SHaRC 辐射");
                Require(backend.SharcResetCount == 1 && backend.SharcUpdateCount == frames, "静止帧没有保留历史");
                Trace(frames, 0);
                Require(backend.SharcResetCount == 2, "环境变化未重置 SHaRC");
                backend.SetScene(scene with { Lights = [] });
                Trace(frames + 1, 0);
                Require(backend.SharcResetCount == 3 && Energy(raw) == 0, "场景替换后残留光照");
                backend.Trace(camera, frames + 2, 1, 2, default, 0, raw, normal, surface, guide, signals);
                Require(backend.SharcUpdateCount == frames + 2, "二跳预算不应复用多跳缓存");
                backend.ReferenceMode = true;
                Trace(frames + 3, 0);
                Require(backend.SharcUpdateCount == frames + 2, "参考帧更新了 SHaRC");
            }
            else Require(backend.SharcUpdateCount == 0 && backend.SharcStatistics == null, "回退仍分配或更新了缓存");
        }
        for (ulong i = 0; i < queue.NumStoredMessagesAllowedByRetrievalFilter; i++)
        {
            var message = queue.GetMessage(i);
            Require(message.Severity is not (MessageSeverity.Error or MessageSeverity.Corruption), message.Description);
        }
        Console.WriteLine("PASS: SHaRC, D3D12 Error/Corruption=0");
    }

    private static double Energy(GpuTexture<Vector4> raw)
    {
        double total = 0;
        foreach (Vector4 p in raw.ToArray())
        {
            Require(float.IsFinite(p.X + p.Y + p.Z), "缓存产生非有限值");
            total += p.X + p.Y + p.Z;
        }
        return total;
    }

    private static SceneAsset Fixture()
    {
        var material = SceneMaterial.Default;
        material.Factors = new(0, 1, 1, 1);
        material.BaseColor = new(.6f, .5f, .4f, 1);
        SceneVertex Vertex(float x, float y) => new()
        {
            Position = new(x, y, 0, 1), Color = Vector4.One,
            Normal = new(0, 0, 1, 0), Tangent = new(1, 0, 0, 1)
        };
        SceneMesh quad = new("漫反射", [Vertex(-6, -6), Vertex(6, -6), Vertex(6, 6), Vertex(-6, 6)], [0, 1, 2, 0, 2, 3], 0);
        var light = new SceneLight { PositionType = new(1, 1, 2, 1), ColorIntensity = new(1, 1, 1, 8) };
        return new("SHaRC", [quad], [new("接收面", 0, Matrix4x4.Identity),
            new("背板", 0, Matrix4x4.CreateRotationY(MathF.PI) * Matrix4x4.CreateTranslation(0, 0, 4))],
            [material], [], [light], new(-6, -6, 0), new(6, 6, 4), []);
    }

    internal static unsafe (uint Queries, uint Hits) ReadStatistics(DxrDevice device, ID3D12Resource source)
    {
        using var readback = device.Device.CreateCommittedResource(new HeapProperties(HeapType.Readback),
            HeapFlags.None, ResourceDescription.Buffer(16), ResourceStates.CopyDest);
        var commands = device.CommandList;
        device.CommandAllocator.Reset();
        commands.Reset(device.CommandAllocator);
        commands.ResourceBarrierTransition(source, ResourceStates.UnorderedAccess, ResourceStates.CopySource);
        commands.CopyResource(readback, source);
        commands.ResourceBarrierTransition(source, ResourceStates.CopySource, ResourceStates.UnorderedAccess);
        commands.Close();
        device.CommandQueue.ExecuteCommandList(commands);
        device.SignalAndWait();
        void* pointer;
        readback.Map(0, null, &pointer).CheckError();
        try { return (((uint*)pointer)[0], ((uint*)pointer)[1]); }
        finally { readback.Unmap(0); }
    }

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }
}
