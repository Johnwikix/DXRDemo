using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using DXRDemo.DXR;
using DXRDemo.Scene;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace DXRDemo.Rendering;

public sealed unsafe partial class GpuSceneCache
{
    // 上传与加速结构构建共用缓存的独占队列。未提交的录制可在取消时丢弃。
    private sealed class SceneCommands(GpuSceneCache cache, CancellationToken cancellation) : IDisposable
    {
        private readonly DxrDevice _device = cache._gpu;
        private readonly GpuStaging _staging = new();
        private sealed class GpuStaging : GpuResourceOwner { }
        private ulong _bytes;
        private int _uploads;
        private bool _open;

        internal ID3D12GraphicsCommandList4 Commands
        {
            get
            {
                if (!_open)
                {
                    _device.CommandAllocator.Reset();
                    _device.CommandList.Reset(_device.CommandAllocator);
                    _open = true;
                }
                return _device.CommandList;
            }
        }

        internal ID3D12Resource Stage(ulong bytes)
        {
            cancellation.ThrowIfCancellationRequested();
            // 暂存按 committed buffer 的页计费；大资源独占一次提交，不与其他暂存叠加。
            ulong pages = AlignPage(bytes);
            if (_uploads != 0 && (_uploads >= cache.BuildBatchSize || _bytes + pages > 16 * 1024 * 1024))
                Submit();
            ID3D12Resource staging;
            try { staging = DxrResources.CreateUploadBuffer(_device.Device, bytes); }
            catch (Exception error) when (_uploads != 0 && OutOfMemory(error))
            {
                Submit();
                staging = DxrResources.CreateUploadBuffer(_device.Device, bytes);
            }
            _uploads++;
            _bytes += pages;
            cache.PeakStagingBytes = Math.Max(cache.PeakStagingBytes, _bytes);
            return _staging.Keep(staging);
        }

        internal void RetireLargeUpload()
        {
            if (_bytes >= 16 * 1024 * 1024) Submit();
        }

        internal void Submit()
        {
            if (!_open) return;
            cancellation.ThrowIfCancellationRequested();
            _open = false;
            _device.CommandList.Close();
            _device.CommandQueue.ExecuteCommandList(_device.CommandList);
            try { _device.SignalAndWait(); }
            catch
            {
                // SetEventOnCompletion 失败时仍须保护已提交的资源，直到 fence 退休或设备移除。
                _device.Device.DeviceRemovedReason.CheckError();
                ulong value = _device.SignalFence();
                while (_device.Fence.CompletedValue < value)
                {
                    _device.Device.DeviceRemovedReason.CheckError();
                    Thread.Sleep(1);
                }
                throw;
            }
            _device.Device.DeviceRemovedReason.CheckError();
            if (_uploads != 0) cache.UploadBatches++;
            _staging.Dispose();
            _bytes = 0;
            _uploads = 0;
        }

        public void Dispose()
        {
            try { if (_open) _device.CommandList.Close(); }
            finally { _staging.Dispose(); }
        }
    }

    internal int UploadBatches { get; private set; }
    internal ulong PeakStagingBytes { get; private set; }

    private static ID3D12Resource Fill(ID3D12Resource staging, ReadOnlySpan<byte> bytes)
    {
        void* pointer;
        staging.Map(0, null, &pointer).CheckError();
        try
        {
            if (bytes.Length < 16) NativeMemory.Clear(pointer, 16);
            bytes.CopyTo(new Span<byte>(pointer, bytes.Length));
        }
        finally { staging.Unmap(0); }
        return staging;
    }

    private GpuScene BuildScene(SceneAsset asset, CancellationToken cancellation)
    {
        if (asset.Textures.Length > MaxTextures)
            throw new NotSupportedException($"场景贴图数超过 {MaxTextures}。");
        if (asset.Instances.Length == 0)
            throw new InvalidDataException("所选场景没有可渲染网格。");
        var scene = new GpuScene { Asset = asset };
        try
        {
            UploadBatches = 0;
            PeakStagingBytes = 0;
            using var uploads = new SceneCommands(this, cancellation);
            ID3D12Resource Upload(GpuScene owner, ReadOnlySpan<byte> bytes,
                ResourceStates state = ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource)
            {
                ulong count = (ulong)Math.Max(16, bytes.Length);
                var staging = Fill(uploads.Stage(count), bytes);
                var output = owner.Keep(DxrResources.CreateDefaultBuffer(_gpu.Device, count, ResourceFlags.None, ResourceStates.CopyDest));
                uploads.Commands.CopyBufferRegion(output, 0, staging, 0, count);
                uploads.Commands.ResourceBarrierTransition(output, ResourceStates.CopyDest, state);
                uploads.RetireLargeUpload();
                return output;
            }

            int vertexCount = 0, indexCount = 0;
            var offsets = new (int Vertex, int Index)[asset.Meshes.Length];
            for (int i = 0; i < offsets.Length; i++)
            {
                offsets[i] = (vertexCount, indexCount);
                vertexCount = checked(vertexCount + asset.Meshes[i].Vertices.Length);
                indexCount = checked(indexCount + asset.Meshes[i].Indices.Length);
            }
            cancellation.ThrowIfCancellationRequested();
            var vertices = new SceneVertex[vertexCount];
            var indices = new uint[indexCount];
            for (int i = 0; i < offsets.Length; i++)
            {
                asset.Meshes[i].Vertices.CopyTo(vertices, offsets[i].Vertex);
                asset.Meshes[i].Indices.CopyTo(indices, offsets[i].Index);
            }
            scene.MeshOffsets = offsets;
            scene.Vertices = Upload(scene, MemoryMarshal.AsBytes(vertices.AsSpan()), ResourceStates.VertexAndConstantBuffer | ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource);
            scene.Indices = Upload(scene, MemoryMarshal.AsBytes(indices.AsSpan()), ResourceStates.IndexBuffer | ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource);
            scene.Materials = Upload(scene, MemoryMarshal.AsBytes(asset.Materials.AsSpan()));
            SceneLight[] lights = asset.Lights.Length == 0 ? new SceneLight[1] : asset.Lights;
            scene.Lights = Upload(scene, MemoryMarshal.AsBytes(lights.AsSpan()));
            var distribution = new SceneLightDistribution(asset, cancellation);
            var instanceData = new GpuSceneInstance[asset.Instances.Length];
            Vector3 glassMin = new(float.PositiveInfinity), glassMax = new(float.NegativeInfinity);
            for (int i = 0; i < instanceData.Length; i++)
            {
                SceneInstance instance = asset.Instances[i];
                var mesh = asset.Meshes[instance.Mesh];
                SceneMaterial material = asset.Materials[mesh.Material];
                scene.HasTransmission |= material.Transmission.X > 0;
                bool causticCaster = CausticGeometry.IsCaster(mesh, material, instance.Transform);
                if (causticCaster)
                {
                    scene.HasRefractiveVolumes = true;
                    foreach (ref readonly SceneVertex vertex in mesh.Vertices.AsSpan())
                    {
                        Vector3 point = Vector3.Transform(new(vertex.Position.X, vertex.Position.Y, vertex.Position.Z), instance.Transform);
                        glassMin = Vector3.Min(glassMin, point);
                        glassMax = Vector3.Max(glassMax, point);
                    }
                }
                Matrix4x4.Invert(instance.Transform, out Matrix4x4 inverse);
                instanceData[i] = new()
                {
                    VertexOffset = (uint)offsets[instance.Mesh].Vertex,
                    IndexOffset = (uint)offsets[instance.Mesh].Index,
                    Material = (uint)mesh.Material,
                    CausticCaster = causticCaster ? 1u : 0u,
                    World = instance.Transform,
                    Normal = Matrix4x4.Transpose(inverse),
                    EmissionSampling = new(distribution.InstanceAreaPdf[i], distribution.InstanceEmitterStart[i] + 1, 0, 0)
                };
            }
            scene.EmitterCount = distribution.TotalPower > 0 ? (uint)distribution.Emitters.Length : 0;
            scene.EmitterPower = distribution.TotalPower;
            if (scene.HasRefractiveVolumes)
                scene.CausticBounds = new((glassMin + glassMax) * .5f, MathF.Max(Vector3.Distance(glassMin, glassMax) * .501f, 1e-4f));
            scene.Emitters = Upload(scene, MemoryMarshal.AsBytes(distribution.Emitters.AsSpan()));
            EnvironmentDistribution.Texel[] environmentTexels = asset.EnvironmentMap is { } map ? new EnvironmentDistribution(map).Texels : [default];
            scene.EnvironmentTexels = Upload(scene, MemoryMarshal.AsBytes(environmentTexels.AsSpan()));
            scene.Instances = Upload(scene, MemoryMarshal.AsBytes(instanceData.AsSpan()));
            scene.TextureViews = scene.Keep(_gpu.Device.CreateDescriptorHeap<ID3D12DescriptorHeap>(new(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView, MaxTextures, DescriptorHeapFlags.None)));
            scene.Samplers = scene.Keep(_gpu.Device.CreateDescriptorHeap<ID3D12DescriptorHeap>(new(DescriptorHeapType.Sampler, MaxTextures, DescriptorHeapFlags.ShaderVisible)));
            var nullView = new ShaderResourceViewDescription
            {
                Format = Format.R8G8B8A8_UNorm,
                ViewDimension = ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new() { MipLevels = 1 }
            };
            int samplerStride = (int)_gpu.Device.GetDescriptorHandleIncrementSize(DescriptorHeapType.Sampler);
            for (int i = 0; i < MaxTextures; i++)
            {
                _gpu.Device.CreateShaderResourceView(null, nullView, scene.TextureViews.GetCPUDescriptorHandleForHeapStart() + i * _stride);
                var texture = i < asset.Textures.Length ? asset.Textures[i] : null;
                int min = texture?.MinFilter ?? 9987, mag = texture?.MagFilter ?? 9729;
                bool minLinear = min is 9729 or 9985 or 9987, mipLinear = min is 9986 or 9987;
                var samplerDescription = new SamplerDescription
                {
                    Filter = (Filter)((minLinear ? 16 : 0) | (mag == 9729 ? 4 : 0) | (mipLinear ? 1 : 0)),
                    AddressU = Address(texture?.WrapS ?? 10497),
                    AddressV = Address(texture?.WrapT ?? 10497),
                    AddressW = TextureAddressMode.Wrap,
                    MinLOD = 0,
                    MaxLOD = min is 9728 or 9729 ? 0 : float.MaxValue,
                    MaxAnisotropy = 1,
                    ComparisonFunction = ComparisonFunction.Always
                };
                _gpu.Device.CreateSampler(ref samplerDescription, scene.Samplers.GetCPUDescriptorHandleForHeapStart() + i * samplerStride);
            }
            for (int i = 0; i < asset.Textures.Length; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                UploadTexture(uploads, scene, asset.Textures[i], i);
            }
            cancellation.ThrowIfCancellationRequested();
            uploads.Submit();
            return scene;
        }
        catch { scene.Dispose(); throw; }
    }

    private static TextureAddressMode Address(int wrap) => wrap == 33071 ? TextureAddressMode.Clamp : wrap == 33648 ? TextureAddressMode.Mirror : TextureAddressMode.Wrap;

    private void UploadTexture(SceneCommands uploads, GpuScene scene, SceneTexture source, int index)
    {
        bool compressed = source.Bc7Mips != null;
        byte[][] mips = source.Bc7Mips ?? source.Mips;
        if (source.Width <= 0 || source.Height <= 0 || mips.Length == 0 ||
            mips.Length > 1 + BitOperations.Log2((uint)Math.Max(source.Width, source.Height)))
            throw new InvalidDataException("贴图尺寸或 mip 数量无效。");
        // 在分配纹理前检查每级数据；无效候选会丢弃整批未提交的录制。
        int RowBytes(int width) => compressed ? checked(((width + 3) / 4) * 16) : checked(width * 4);
        int Rows(int height) => compressed ? (height + 3) / 4 : height;
        int checkWidth = source.Width, checkHeight = source.Height;
        foreach (byte[] mip in mips)
        {
            if (mip.Length < checked(RowBytes(checkWidth) * Rows(checkHeight)))
                throw new InvalidDataException("贴图 mip 数据不完整。");
            checkWidth = Math.Max(1, checkWidth / 2);
            checkHeight = Math.Max(1, checkHeight / 2);
        }
        Format format = compressed ? (source.Srgb ? Format.BC7_UNorm_SRgb : Format.BC7_UNorm) :
            (source.Srgb ? Format.R8G8B8A8_UNorm_SRgb : Format.R8G8B8A8_UNorm);
        var desc = ResourceDescription.Texture2D(format,
            (uint)source.Width, (uint)source.Height, 1, (ushort)mips.Length);
        // 上传阶段遵守 D3D12 的行与切片对齐；帧渲染不再创建这些暂存资源。
        ulong total = 0;
        int w = source.Width, h = source.Height;
        for (int i = 0; i < mips.Length; i++)
        {
            total = (total + 511) & ~511ul;
            total += (ulong)((RowBytes(w) + 255) & ~255) * (uint)Rows(h);
            w = Math.Max(1, w / 2);
            h = Math.Max(1, h / 2);
        }
        var staging = uploads.Stage(total);
        var texture = scene.Keep(_gpu.Device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None, desc, ResourceStates.CopyDest));
        void* p;
        staging.Map(0, null, &p).CheckError();
        try
        {
            w = source.Width;
            h = source.Height;
            ulong offset = 0;
            for (int i = 0; i < mips.Length; i++)
            {
                int rowBytes = RowBytes(w), rows = Rows(h);
                offset = (offset + 511) & ~511ul;
                uint pitch = (uint)((rowBytes + 255) & ~255);
                for (int y = 0; y < rows; y++)
                    mips[i].AsSpan(y * rowBytes, rowBytes).CopyTo(new Span<byte>((byte*)p + offset + (ulong)y * pitch, rowBytes));
                var footprint = new PlacedSubresourceFootPrint { Offset = offset, Footprint = new SubresourceFootPrint { Format = desc.Format, Width = (uint)w, Height = (uint)h, Depth = 1, RowPitch = pitch } };
                uploads.Commands.CopyTextureRegion(new TextureCopyLocation(texture, (uint)i), 0, 0, 0, new TextureCopyLocation(staging, footprint));
                offset += pitch * (uint)rows;
                w = Math.Max(1, w / 2);
                h = Math.Max(1, h / 2);
            }
        }
        finally { staging.Unmap(0); }
        uploads.Commands.ResourceBarrierTransition(texture, ResourceStates.CopyDest, ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource);
        uploads.RetireLargeUpload();
        _gpu.Device.CreateShaderResourceView(texture, null, scene.TextureViews.GetCPUDescriptorHandleForHeapStart() + index * _stride);
    }

}
