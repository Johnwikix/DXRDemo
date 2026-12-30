using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DXRDemo.DXR;
using DXRDemo.Scene;
using SharpGen.Runtime;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace DXRDemo.Rendering;

public sealed unsafe partial class GpuSceneCache
{
    private const int MinimumCompactTriangles = 65_536;
    private const ulong Page = 64 * 1024;
    private static ulong AlignPage(ulong size) => (size + Page - 1) & ~(Page - 1);
    private static bool OutOfMemory(Exception error) => error is OutOfMemoryException ||
        error is SharpGenException failure && (uint)failure.ResultCode.Code == 0x8007000E;
    private static bool OptionalAllocationError(Exception error) => OutOfMemory(error) ||
        error is SharpGenException failure && (uint)failure.ResultCode.Code is 0x80004002 or 0x887A0002 or 0x887A0004;

    // 仅供同进程探针隔离提交数量和压实收益。生产配置保持有界。
    internal int BuildBatchSize { get; init => field = Math.Clamp(value, 1, 64); } = 64;
    internal ulong CompactionLimit { get; init; } = 64UL << 20;
    internal int BlasBatches { get; private set; }
    internal int CompactCopies { get; private set; }
    internal ulong BlasBytesBefore { get; private set; }
    internal ulong BlasBytesAfter { get; private set; }
    internal ulong LargestScratch { get; private set; }
    internal ulong LastSourceAddress { get; private set; }
    internal ulong LastCompactAddress { get; private set; }

    private ID3D12Resource AccelerationBuffer(ulong bytes) =>
        DxrResources.CreateDefaultBuffer(_gpu.Device, bytes, ResourceFlags.AllowUnorderedAccess, ResourceStates.RaytracingAccelerationStructure);

    private ID3D12Resource Scratch(ulong bytes) =>
        DxrResources.CreateDefaultBuffer(_gpu.Device, bytes, ResourceFlags.AllowUnorderedAccess, ResourceStates.UnorderedAccess);

    private sealed class TemporaryResources(int count) : IDisposable
    {
        internal readonly ID3D12Resource[] Buffers = new ID3D12Resource[count];
        public void Dispose()
        {
            Exception? failure = null;
            foreach (var buffer in Buffers)
            {
                try { buffer?.Dispose(); }
                catch (Exception error) { failure ??= error; }
            }
            Array.Clear(Buffers);
            if (failure != null) throw failure;
        }
    }

    private RayTracingScene BuildRayTracingScene(GpuScene scene, CancellationToken cancellation)
    {
        if (!_gpu.SupportsRayTracing) throw new NotSupportedException("当前设备不支持 DXR 加速结构。");
        SceneAsset asset = scene.Asset;
        if (asset.Instances.Length > 1 << 24)
            throw new NotSupportedException("DXR instance IDs are limited to 24 bits.");
        var result = new RayTracingScene();
        try
        {
            var blas = result.Keep(new TemporaryResources(asset.Meshes.Length)).Buffers;
            BlasBatches = CompactCopies = 0;
            BlasBytesBefore = BlasBytesAfter = LargestScratch = LastSourceAddress = LastCompactAddress = 0;
            for (int start = 0; start < blas.Length; start += BuildBatchSize)
                BuildTrees(scene, start, Math.Min(BuildBatchSize, blas.Length - start), blas, cancellation);

            // 只在压实拷贝退休后写入最终地址。静态 TLAS 不再保留实例输入缓冲。
            var descriptions = new byte[checked(asset.Instances.Length * 64)];
            for (int i = 0; i < asset.Instances.Length; i++)
            {
                if ((i & 4095) == 0) cancellation.ThrowIfCancellationRequested();
                SceneInstance instance = asset.Instances[i];
                SceneMaterial material = asset.Materials[asset.Meshes[instance.Mesh].Material];
                Span<byte> desc = descriptions.AsSpan(i * 64, 64);
                Span<float> transform = MemoryMarshal.Cast<byte, float>(desc[..48]);
                Matrix4x4 m = Matrix4x4.Transpose(instance.Transform);
                MemoryMarshal.CreateReadOnlySpan(ref m.M11, 12).CopyTo(transform);
                // bit 0 是普通射线，bit 1 是仅透射阴影，bit 2 是不透明阴影。
                // TLAS 提前过滤不透明物体，避免每次玻璃查询都为墙面触发 any-hit。
                uint visibilityMask = material.Transmission.X > 0 ? 3u : 5u;
                MemoryMarshal.Write(desc[48..], (uint)i | (visibilityMask << 24));
                // DXR 在实例变换前判定绕序，与 glTF 物体空间法线一致；
                // 镜像实例继续沿用同一逆转置法线和剔除语义。
                uint instanceFlags = 0;
                if (material.Flags.Z != 0 || material.Transmission.X > 0)
                    instanceFlags |= (uint)RaytracingInstanceFlags.TriangleCullDisable;
                MemoryMarshal.Write(desc[52..], instanceFlags << 24);
                MemoryMarshal.Write(desc[56..], blas[instance.Mesh].GPUVirtualAddress);
            }
            using var instanceBuffer = DxrResources.CreateUploadBuffer(_gpu.Device, (ulong)descriptions.Length);
            Fill(instanceBuffer, descriptions);
            var top = new BuildRaytracingAccelerationStructureInputs
            {
                Type = RaytracingAccelerationStructureType.TopLevel,
                Flags = RaytracingAccelerationStructureBuildFlags.PreferFastTrace,
                DescriptorsCount = (uint)asset.Instances.Length,
                Layout = ElementsLayout.Array,
                InstanceDescriptions = instanceBuffer.GPUVirtualAddress
            };
            var sizes = _gpu.Device.GetRaytracingAccelerationStructurePrebuildInfo(top);
            result.Tlas = result.Keep(AccelerationBuffer(sizes.ResultDataMaxSizeInBytes));
            using var scratch = Scratch(sizes.ScratchDataSizeInBytes);
            using var batch = new SceneCommands(this, cancellation);
            batch.Commands.BuildRaytracingAccelerationStructure(new(result.Tlas.GPUVirtualAddress, top, 0, scratch.GPUVirtualAddress));
            batch.Commands.ResourceBarrierUnorderedAccessView(result.Tlas);
            batch.Submit();
            cancellation.ThrowIfCancellationRequested();
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    private void BuildTrees(GpuScene scene, int start, int count, ID3D12Resource[] blas, CancellationToken cancellation)
    {
        var asset = scene.Asset;
        var offsets = scene.MeshOffsets;
        var inputs = new BuildRaytracingAccelerationStructureInputs[count];
        var candidates = new List<int>();
        ulong scratchBytes = 0;
        for (int i = start; i < start + count; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            SceneMesh mesh = asset.Meshes[i];
            SceneMaterial material = asset.Materials[mesh.Material];
            bool opaque = material.Flags.X == 0 && material.Transmission.X == 0;
            var geometry = new RaytracingGeometryDescription(new RaytracingGeometryTrianglesDescription(
                new GpuVirtualAddressAndStride(scene.Vertices.GPUVirtualAddress + (ulong)offsets[i].Vertex * 80, 80),
                Format.R32G32B32_Float, (uint)mesh.Vertices.Length, transform3x4: 0,
                indexBuffer: scene.Indices.GPUVirtualAddress + (ulong)offsets[i].Index * 4,
                indexFormat: Format.R32_UInt, indexCount: (uint)mesh.Indices.Length),
                opaque ? RaytracingGeometryFlags.Opaque : RaytracingGeometryFlags.None);
            bool compact = mesh.Indices.Length >= MinimumCompactTriangles * 3 && CompactionLimit != 0;
            if (compact) candidates.Add(i);
            inputs[i - start] = new BuildRaytracingAccelerationStructureInputs
            {
                Type = RaytracingAccelerationStructureType.BottomLevel,
                Flags = RaytracingAccelerationStructureBuildFlags.PreferFastTrace |
                    (compact ? RaytracingAccelerationStructureBuildFlags.AllowCompaction : 0),
                DescriptorsCount = 1,
                Layout = ElementsLayout.Array,
                GeometryDescriptions = [geometry]
            };
            var sizes = _gpu.Device.GetRaytracingAccelerationStructurePrebuildInfo(inputs[i - start]);
            scratchBytes = Math.Max(scratchBytes, sizes.ScratchDataSizeInBytes);
            blas[i] = AccelerationBuffer(sizes.ResultDataMaxSizeInBytes);
            BlasBytesBefore += AlignPage(sizes.ResultDataMaxSizeInBytes);
            BlasBytesAfter += AlignPage(sizes.ResultDataMaxSizeInBytes);
        }
        LargestScratch = Math.Max(LargestScratch, AlignPage(scratchBytes));
        using var metadata = new TemporaryResources(2);
        ulong[]? addresses = null;
        using (var scratch = Scratch(scratchBytes))
        using (var batch = new SceneCommands(this, cancellation))
        {
            var cmd = batch.Commands;
            for (int j = 0; j < count; j++)
            {
                cancellation.ThrowIfCancellationRequested();
                if (j != 0) cmd.ResourceBarrierUnorderedAccessView(scratch);
                cmd.BuildRaytracingAccelerationStructure(new(blas[start + j].GPUVirtualAddress, inputs[j], 0, scratch.GPUVirtualAddress));
            }
            cmd.ResourceBarrierUnorderedAccessView(null!);
            if (candidates.Count > 0 && TryAllocateSizes(metadata, candidates.Count))
            {
                addresses = new ulong[candidates.Count];
                for (int i = 0; i < addresses.Length; i++) addresses[i] = blas[candidates[i]].GPUVirtualAddress;
                var sizes = metadata.Buffers[0];
                cmd.EmitRaytracingAccelerationStructurePostbuildInfo(new RaytracingAccelerationStructurePostBuildInfoDescription
                {
                    DestBuffer = sizes.GPUVirtualAddress,
                    InfoType = RaytracingAccelerationStructurePostBuildInfoType.CompactedSize
                }, addresses);
                cmd.ResourceBarrierTransition(sizes, ResourceStates.UnorderedAccess, ResourceStates.CopySource);
                cmd.CopyBufferRegion(metadata.Buffers[1], 0, sizes, 0, (ulong)addresses.Length * sizeof(ulong));
            }
            batch.Submit();
            BlasBatches++;
        }
        if (addresses != null)
            CompactTrees(blas, candidates, metadata.Buffers[1], cancellation);
    }

    private bool TryAllocateSizes(TemporaryResources metadata, int count)
    {
        try
        {
            ulong bytes = (ulong)count * sizeof(ulong);
            metadata.Buffers[0] = DxrResources.CreateDefaultBuffer(_gpu.Device, bytes,
                ResourceFlags.AllowUnorderedAccess, ResourceStates.UnorderedAccess);
            metadata.Buffers[1] = _gpu.Device.CreateCommittedResource(new HeapProperties(HeapType.Readback),
                HeapFlags.None, ResourceDescription.Buffer(bytes), ResourceStates.CopyDest);
            return true;
        }
        catch (Exception error) when (OptionalAllocationError(error))
        {
            _gpu.Device.DeviceRemovedReason.CheckError();
            return false;
        }
    }

    private ulong CompactBudget()
    {
        try
        {
            using var adapter = _gpu.DxgiFactory.EnumAdapterByLuid<IDXGIAdapter3>(
                Unsafe.BitCast<long, Vortice.Luid>(_gpu.Device.AdapterLuid));
            var memory = adapter.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
            ulong reserve = Math.Max(64UL << 20, memory.Budget / 32);
            if (memory.CurrentUsage >= memory.Budget || memory.Budget - memory.CurrentUsage <= reserve) return 0;
            return Math.Min(CompactionLimit, memory.Budget - memory.CurrentUsage - reserve);
        }
        catch (Exception error) when (OptionalAllocationError(error))
        {
            _gpu.Device.DeviceRemovedReason.CheckError();
            return 0;
        }
    }

    private void CompactTrees(ID3D12Resource[] blas, List<int> indices, ID3D12Resource readback, CancellationToken cancellation)
    {
        ulong available = CompactBudget();
        if (available == 0) return;
        using var replacements = new TemporaryResources(indices.Count);
        using var batch = new SceneCommands(this, cancellation);
        ulong* sizes;
        try { sizes = readback.Map<ulong>(0); }
        catch (Exception error) when (OptionalAllocationError(error))
        {
            _gpu.Device.DeviceRemovedReason.CheckError();
            return;
        }
        try
        {
            for (int i = 0; i < indices.Count; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                var source = blas[indices[i]];
                ulong bytes = sizes[i];
                if (bytes == 0 || bytes >= source.Description.Width || source.Description.Width - bytes < Page) continue;
                ulong committed = AlignPage(bytes);
                if (committed > available) continue;
                try { replacements.Buffers[i] = AccelerationBuffer((bytes + 255) & ~255UL); }
                catch (Exception error) when (OptionalAllocationError(error))
                {
                    _gpu.Device.DeviceRemovedReason.CheckError();
                    break;
                }
                available -= committed;
                var destination = replacements.Buffers[i];
                batch.Commands.CopyRaytracingAccelerationStructure(destination.GPUVirtualAddress,
                    source.GPUVirtualAddress, RaytracingAccelerationStructureCopyMode.Compact);
                batch.Commands.ResourceBarrierUnorderedAccessView(destination);
            }
        }
        finally { readback.Unmap(0); }
        // fence 退休以前同时保留两个版本。成功后交换所有权，由临时集合回收旧树。
        batch.Submit();
        for (int i = 0; i < indices.Count; i++)
        {
            if (replacements.Buffers[i] is not { } destination) continue;
            var source = blas[indices[i]];
            LastSourceAddress = source.GPUVirtualAddress;
            LastCompactAddress = destination.GPUVirtualAddress;
            BlasBytesAfter -= AlignPage(source.Description.Width) - AlignPage(destination.Description.Width);
            CompactCopies++;
            replacements.Buffers[i] = source;
            blas[indices[i]] = destination;
        }
    }
}
