using DXRDemo.DXR;
using DXRDemo.Hdr;
using DXRDemo.Shaders.RayTrace;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct3D12;
using Vortice.DXGI;
using DXRDemo.Camera;
using DXRDemo.Scene;
using DXRDemo.Rendering;
using Float2 = System.Numerics.Vector2;
using Float4 = System.Numerics.Vector4;

namespace DXRDemo.SuperResolution;

/// <summary>路径专属降噪、stable planes 和玻璃 resolve；线性帧交给共享重建/显示服务。</summary>
internal sealed unsafe class PathTracingResolve : IDisposable
{
    private const int SrvCount = 27, UavCount = 13, SetCount = 7, DescriptorsPerSet = SrvCount + UavCount;
    private readonly DxrDevice _gpu = new();
    private readonly GpuInterval _gpuInterval;
    internal double GpuMilliseconds
    {
        get; private set;
    }
    private readonly List<IDisposable> _pipelineResources = [];
    private readonly List<IDisposable> _sizeResources = [];
    private readonly ReconstructionService _reconstruction;
    private readonly DisplayOutput _display;
    private readonly bool _ownsCommon;
    private int _commonVersion = -1;
    private uint _capabilities => _reconstruction.Status.Capabilities;
    internal LinearFrame LastFrame
    {
        get; private set;
    }
    private readonly bool _nrdAvailable;
    private readonly bool _optixAvailable;
    private string _optixMessage = "";
    private nint _optixContext;
    private ID3D12Resource _optixOutput = null!;
    private bool _optixUsed, _optixComposed;
    private string _nrdMessage = "";
    private ID3D12RootSignature _root = null!;
    private ID3D12PipelineState _prepare = null!, _resolveGlass = null!;
    private ID3D12PipelineState _prepareNrd = null!, _composeNrd = null!;
    private ID3D12PipelineState _prepareRr = null!, _composeOptix = null!, _restoreOptixFallback = null!;
    private ID3D12DescriptorHeap _heap = null!;
    private ID3D12Resource _constants = null!;
    private nint _constantPointer;
    private nint _nrdContext;
    private bool _reblurActive;
    private bool _radianceFailed;
    internal bool PreferRadiance { get; init; } = Environment.GetEnvironmentVariable("DXR_NRD_RADIANCE") == "1";
    internal bool RadianceActive { get; private set; }
    private StablePlaneDenoiser? _stablePlanes;
    private int _descriptorStride;
    private ID3D12Resource _color = null!, _depth = null!, _motion = null!, _reactive = null!;
    private ID3D12Resource _historySampleCountFallback = null!;
    private ID3D12Resource _viewZ = null!, _nrdOutput = null!;
    private ID3D12Resource _nrdSpecInput = null!, _nrdSpecOutput = null!;
    private ID3D12Resource _nrdDiffShInput = null!, _nrdSpecShInput = null!, _nrdDiffShOutput = null!, _nrdSpecShOutput = null!;
    private ID3D12Resource _glassColor = null!, _glassRaw = null!;
    private readonly ID3D12Resource[] _glassHistory = new ID3D12Resource[2];
    private readonly ID3D12Resource[] _glassSampleCounts = new ID3D12Resource[2];
    private readonly ID3D12Resource[] _glassCompensation = new ID3D12Resource[2];
    private readonly ID3D12Resource[] _temporalSampleCounts = new ID3D12Resource[2];
    private readonly ID3D12Resource?[] _pbrInputs = new ID3D12Resource?[12];
    private ID3D12Resource _rrNormals = null!, _rrHitDistance = null!;
    private ID3D12Resource? _rrReflectionMotion;
    private bool _reflectionMotionEnabled = Environment.GetEnvironmentVariable("DXR_RR_REFLECTION_MOTION") != "0";
    private readonly ID3D12Resource[] _history = new ID3D12Resource[2];
    private ID3D12Resource? _raw, _normals, _surfaces;
    private ID3D12Resource? _nrdNormals;
    private GpuTexture<Float4>? _boundRaw;
    private PbrSignals? _boundPbr;
    private GpuTexture<Float4>? _boundDirectLight;
    private (ReconstructionMode Mode, int Scale, int Width, int Height, bool Nrd, bool Pbr, bool Optix, bool Reblur) _configuration;
    private bool _linearReady;
    private bool _glassComposed;
    private bool _configured, _disposed, _recording, _pipelinesReady, _reset = true;
    private uint _frame;
    private Float2 _previousJitter;
    private CameraFrame _previousCamera;
    private ReconstructionStatus _status;

    internal PathTracingResolve(DxrDevice device) : this(device, CreateCommon(device)) { }
    private PathTracingResolve(DxrDevice device, (ReconstructionService Reconstruction, DisplayOutput Display) common)
        : this(device, common.Reconstruction, common.Display, true) { }
    private static (ReconstructionService, DisplayOutput) CreateCommon(DxrDevice device)
    {
        var reconstruction = new ReconstructionService(device);
        try
        {
            return (reconstruction, new DisplayOutput(device));
        }
        catch { reconstruction.Dispose(); throw; }
    }
    internal PathTracingResolve(DxrDevice device, ReconstructionService reconstruction, DisplayOutput display, bool ownsCommon = false)
    {
        _reconstruction = reconstruction;
        _display = display;
        _ownsCommon = ownsCommon;
        try
        {
            _gpu.Initialize(device.Device, requireRayTracing: false);
            _gpuInterval = new GpuInterval(_gpu);
        }
        catch
        {
            var cleanup = new ResourceCleanup();
            cleanup.Release(_gpu);
            if (_ownsCommon)
            {
                cleanup.Release(_reconstruction);
                cleanup.Release(_display);
            }
            throw;
        }
        try
        {
            _nrdAvailable = NativeNrd.Available() != 0;
            if (!_nrdAvailable)
                _nrdMessage = Marshal.PtrToStringUTF8(NativeNrd.Diagnostic()) ?? "NRD 不可用";
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _nrdMessage = "NRD SDK 未安装或架构不匹配";
        }
        try
        {
            _optixAvailable = NativeOptix.Available(_gpu.Device.NativePointer) != 0;
            if (!_optixAvailable)
                _optixMessage = Marshal.PtrToStringUTF8(NativeOptix.Diagnostic()) ?? "OptiX 不可用";
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _optixMessage = "OptiX 原生桥不可用";
        }
        _status = new(_capabilities, ReconstructionMode.Off, ReconstructionMode.Off, 0, 0, 0, 0, "原生分辨率", _nrdAvailable,
            OptixAvailable: _optixAvailable);
    }

    internal ReconstructionStatus Status => Volatile.Read(ref _status);
    internal ReconstructionMode Active => Status.Active;
    internal bool LinearPipelineActive => _linearReady;
    internal uint NrdDispatchCount => _nrdContext == 0 ? 0 : NativeNrd.DispatchCount(_nrdContext);
    internal uint NrdMaxAccumulatedFrames => _nrdContext == 0 ? 0 : NativeNrd.MaxAccumulatedFrames(_nrdContext);
    internal uint OptixDispatchCount => _optixContext == 0 ? 0 : NativeOptix.DispatchCount(_optixContext);
    internal float OptixGpuMilliseconds => _optixContext == 0 ? 0 : NativeOptix.GpuMilliseconds(_optixContext);
    internal int InputWidth => Status.InputWidth;
    internal int InputHeight => Status.InputHeight;
    internal bool HistoryReset => _reset;
    // Exposed internally for the offscreen resource-contract probe, never used by the UI.
    internal ID3D12Resource Depth => _depth;
    internal ID3D12Resource Motion => _motion;
    internal ID3D12Resource LinearOutput => _reconstruction.Output;
    internal ID3D12Resource DenoisedColor => _optixUsed && !_optixComposed ? _optixOutput : _glassComposed ? _glassColor : _color;
    internal float TextureLodBias => Active == ReconstructionMode.Off ? 0 :
        MathF.Log2(MathF.Min(InputWidth / (float)Status.OutputWidth, InputHeight / (float)Status.OutputHeight));
    internal ID3D12Resource? StableMotion => _stablePlanes?.Motion;
    internal ID3D12Resource GlassUnfilteredColor => _glassRaw;
    /// <summary>Gets the glass running mean and frame count for convergence regression checks.</summary>
    internal ID3D12Resource GlassAccumulation => _glassHistory[(int)((_frame - 1) % 2)];
    internal ID3D12Resource NrdViewZ => _viewZ;
    /// <summary>Gets the most recently written linear denoiser history for offscreen regression checks.</summary>
    internal ID3D12Resource DenoiserHistory => _history[(int)((_frame - 1) % 2)];
    internal ID3D12Resource TemporalHistorySampleCounts => _temporalSampleCounts[(int)((_frame - 1) % 2)];

    private T Keep<T>(T value) where T : IDisposable
    {
        _pipelineResources.Add(value);
        return value;
    }
    private T Sized<T>(T value) where T : IDisposable
    {
        _sizeResources.Add(value);
        return value;
    }

    // Create pipelines before tracing the first frame, so shader compilation
    // cannot insert a CPU stall between path tracing and reconstruction.
    internal void PrepareStablePlanes()
    {
        if (_nrdContext != 0 && _configuration.Pbr)
            _stablePlanes ??= new StablePlaneDenoiser(_gpu, InputWidth, InputHeight);
    }

    private int CreateNrdContext(int width, int height, bool pbr, bool reblur)
    {
        nint device = _gpu.Device.NativePointer;
        if (!pbr)
            return NativeNrd.Create(device, (uint)width, (uint)height, out _nrdContext);
        if (PreferRadiance && !_radianceFailed && _reconstruction.Status.Active == ReconstructionMode.Off)
        {
            try
            {
                if (NativeNrd.CreatePbrRadiance(device, (uint)width, (uint)height, reblur ? 1u : 0u, out _nrdContext) == 0)
                {
                    _reblurActive = reblur;
                    RadianceActive = true;
                    return 0;
                }
            }
            catch (EntryPointNotFoundException) { _radianceFailed = true; } // 旧桥保留 SH。
        }
        if (reblur)
        {
            try
            {
                if (NativeNrd.CreateReblur(device, (uint)width, (uint)height, out _nrdContext) == 0)
                {
                    _reblurActive = true;
                    return 0;
                }
            }
            catch (EntryPointNotFoundException) { /* 旧桥仍提供 RELAX。 */ }
        }
        return NativeNrd.CreatePbr(device, (uint)width, (uint)height, out _nrdContext);
    }

    internal void Configure(ReconstructionMode mode, int scale, int outputWidth, int outputHeight,
        bool nrd = false, bool pbr = false, bool optix = false, bool reblur = false)
    {
        if (reblur && (!nrd || !pbr || optix))
            throw new ArgumentException("REBLUR 仅支持 PBR 主表面的 NRD 管线。", nameof(reblur));
        var configuration = (mode, scale, outputWidth, outputHeight, nrd, pbr, optix, reblur);
        _reconstruction.Configure(mode, scale, outputWidth, outputHeight, allowRr: pbr);
        if (_configured && _configuration == configuration && _commonVersion == _reconstruction.ConfigurationVersion)
        {
            if (_status.Capabilities != _capabilities)
                Volatile.Write(ref _status, _status with { Capabilities = _capabilities });
            return;
        }
        _commonVersion = _reconstruction.ConfigurationVersion;
        _configured = true;
        _configuration = configuration;
        ReleaseSizeResources();
        Reset();
        mode = _reconstruction.Status.Active;
        bool useNrd = nrd && _nrdAvailable && !optix && mode != ReconstructionMode.DlssRayReconstruction;
        string message = _reconstruction.Status.Message;
        int width = _reconstruction.Status.InputWidth, height = _reconstruction.Status.InputHeight;
        if (mode == ReconstructionMode.Off && !useNrd && !pbr && !optix)
        {
            Publish(mode, width, height, message);
            return;
        }
        try
        {
            EnsurePipelines();
            if (mode == ReconstructionMode.DlssRayReconstruction)
            {
                _rrNormals = Texture(width, height, Format.R16G16B16A16_Float);
                _rrHitDistance = Texture(width, height, Format.R32_Float);
                if (_reflectionMotionEnabled)
                {
                    try { _rrReflectionMotion = Texture(width, height, Format.R16G16_Float); }
                    catch (Exception error) when (error is OutOfMemoryException ||
                        error is SharpGen.Runtime.SharpGenException native && unchecked((uint)native.ResultCode.Code) == 0x8007000E)
                    {
                        message += "；显存不足，跳过额外反射运动。";
                    }
                }
            }
            if (useNrd)
            {
                int result = CreateNrdContext(width, height, pbr, reblur);
                if (result != 0)
                {
                    _nrdMessage = Marshal.PtrToStringUTF8(NativeNrd.Diagnostic()) ?? $"NRD 初始化失败 ({result})";
                    if (mode == ReconstructionMode.Off && !pbr)
                    {
                        Publish(mode, width, height, message);
                        return;
                    }
                }
                else
                {
                    _viewZ = Texture(width, height, Format.R32_Float);
                    _nrdOutput = Texture(width, height, Format.R16G16B16A16_Float);
                    if (pbr)
                    {
                        _nrdSpecInput = Texture(width, height, Format.R16G16B16A16_Float);
                        _nrdSpecOutput = Texture(width, height, Format.R16G16B16A16_Float);
                        if (!RadianceActive)
                        {
                            _nrdDiffShInput = Texture(width, height, Format.R16G16B16A16_Float);
                            _nrdSpecShInput = Texture(width, height, Format.R16G16B16A16_Float);
                            _nrdDiffShOutput = Texture(width, height, Format.R16G16B16A16_Float);
                            _nrdSpecShOutput = Texture(width, height, Format.R16G16B16A16_Float);
                        }
                        _glassColor = Texture(width, height, Format.R16G16B16A16_Float);
                        _glassRaw = Texture(width, height, Format.R16G16B16A16_Float);
                        for (int i = 0; i < 2; i++)
                        {
                            _glassHistory[i] = Texture(width, height, Format.R32G32B32A32_Float);
                            _glassSampleCounts[i] = Texture(width, height, Format.R32G32_UInt);
                            _glassCompensation[i] = Texture(width, height, Format.R32G32B32A32_Float);
                        }
                    }
                }
            }
            _color = Texture(width, height, Format.R16G16B16A16_Float);
            if (optix && mode != ReconstructionMode.DlssRayReconstruction && _optixAvailable)
            {
                if (NativeOptix.Create(_gpu.Device.NativePointer, (uint)width, (uint)height, out _optixContext) == 0)
                    _optixOutput = Texture(width, height, Format.R16G16B16A16_Float);
                else
                    _optixMessage = Marshal.PtrToStringUTF8(NativeOptix.Diagnostic()) ?? "OptiX 初始化失败";
            }
            _depth = Texture(width, height, Format.R32_Float);
            _motion = Texture(width, height, Format.R16G16_Float);
            _reactive = Texture(width, height, Format.R8_UNorm);
            for (int i = 0; i < 2; i++)
            {
                _history[i] = Texture(width, height, Format.R32G32B32A32_Float);
                if (_nrdContext == 0)
                    _temporalSampleCounts[i] = Texture(width, height, Format.R32G32_UInt);
            }
            _linearReady = true;
            Publish(mode, width, height, message);
        }
        catch (Exception e)
        {
            Discard(); // Discard partially recorded work; no resource state has changed on the GPU.
            ReleaseSizeResources();
            if (configuration.mode == ReconstructionMode.DlssRayReconstruction)
            {
                Configure((_capabilities & (1u << (int)ReconstructionMode.Dlss)) != 0 ? ReconstructionMode.Dlss : ReconstructionMode.Off,
                    scale, outputWidth, outputHeight, nrd, pbr, optix, reblur);
                _configuration = configuration;
                Publish(Active, InputWidth, InputHeight, e.Message + "；光线重建已回退到常规管线。");
                return;
            }
            if (pbr && (configuration.mode != ReconstructionMode.Off || configuration.nrd))
            {
                Configure(ReconstructionMode.Off, 100, outputWidth, outputHeight, false, true);
                _configuration = configuration;
            }
            Publish(ReconstructionMode.Off, outputWidth, outputHeight, $"{e.Message}；使用原生分辨率。");
        }
    }

    private void Publish(ReconstructionMode active, int width, int height, string message)
        => Volatile.Write(ref _status, new(_capabilities, _configuration.Mode, active, width, height,
            _configuration.Width, _configuration.Height, message + (active == ReconstructionMode.DlssRayReconstruction ? " · DLSSD（已旁路常规降噪）" : _reblurActive ? " · NVIDIA NRD REBLUR" :
                _nrdContext != 0 ? (_configuration.Reblur ? " · REBLUR 不可用，已回退到 NRD RELAX" : " · NVIDIA NRD RELAX") :
                _configuration.Nrd ? $" · NRD 不可用，使用时间累积：{_nrdMessage}" : "") +
                (RadianceActive ? "（非 SH）" : PreferRadiance && _nrdContext != 0 && _configuration.Pbr && active == ReconstructionMode.Off
                    ? "（非 SH 不可用，使用 SH）" : "") +
                (active == ReconstructionMode.DlssRayReconstruction || !_configuration.Optix ? "" : _optixContext != 0 ?
                active == ReconstructionMode.Off ? " · NVIDIA OptiX AI（渐进累积）" : " · NVIDIA OptiX AI（光照累积 + SR）" :
                $" · OptiX 不可用，使用时间累积：{_optixMessage}"), _nrdAvailable, _nrdContext != 0, _optixAvailable, _optixContext != 0, _reblurActive));

    private ID3D12Resource Texture(int width, int height, Format format,
        ResourceStates state = ResourceStates.NonPixelShaderResource)
        => Sized(DxrResources.CreateUnorderedAccessTexture2D(_gpu.Device, (uint)width, (uint)height, format, state));

    private void EnsurePipelines()
    {
        if (_pipelinesReady)
            return;
        ReleasePipelines();
        _root = Keep(_gpu.Device.CreateRootSignature(new RootSignatureDescription1(RootSignatureFlags.None,
            [new RootParameter1(RootParameterType.ConstantBufferView, new RootDescriptor1(0, 0), ShaderVisibility.All),
             new RootParameter1(new RootDescriptorTable1(
                new DescriptorRange1(DescriptorRangeType.ShaderResourceView, SrvCount, 0, 0),
                 new DescriptorRange1(DescriptorRangeType.UnorderedAccessView, UavCount, 0, 0)), ShaderVisibility.All)])));
        string file = Path.Combine(AppContext.BaseDirectory, "Shaders", "DXR", "Reconstruction.hlsl");
        _prepare = Compile(file, "Prepare");
        _resolveGlass = Compile(file, "ResolveGlass");
        _prepareNrd = Compile(file, "PrepareNrd");
        _composeNrd = Compile(file, "ComposeNrd");
        _prepareRr = Compile(file, "PrepareRr");
        _composeOptix = Compile(file, "ComposeOptix");
        _restoreOptixFallback = Compile(file, "RestoreOptixFallback");
        _heap = Keep(_gpu.Device.CreateDescriptorHeap<ID3D12DescriptorHeap>(new DescriptorHeapDescription(
            DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView, DescriptorsPerSet * SetCount, DescriptorHeapFlags.ShaderVisible)));
        _descriptorStride = (int)_gpu.Device.GetDescriptorHandleIncrementSize(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView);
        // .NET 10: 常量持久映射，帧内只写入值类型，描述符与资源复用。
        _constants = Keep(DxrResources.CreateUploadBuffer(_gpu.Device, 256 * 2));
        void* pointer;
        _constants.Map(0, null, &pointer).CheckError();
        _constantPointer = (nint)pointer;
        _historySampleCountFallback = Keep(DxrResources.CreateUnorderedAccessTexture2D(_gpu.Device, 1, 1,
            Format.R32G32_UInt, ResourceStates.NonPixelShaderResource));
        ClearDescriptorTables();
        _pipelinesReady = true;
    }

    private void ClearDescriptorTables()
    {
        // Static descriptor tables must be fully initialized even when an entry point only uses a subset.
        var nullSrv = new ShaderResourceViewDescription
        {
            Format = Format.R32G32B32A32_Float,
            ViewDimension = ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 }
        };
        var nullUav = new UnorderedAccessViewDescription
        {
            Format = Format.R32G32B32A32_Float,
            ViewDimension = UnorderedAccessViewDimension.Texture2D
        };
        for (int set = 0; set < SetCount; set++)
        {
            var start = _heap.GetCPUDescriptorHandleForHeapStart() + set * DescriptorsPerSet * _descriptorStride;
            for (int i = 0; i < SrvCount; i++)
                _gpu.Device.CreateShaderResourceView(null, nullSrv, start + i * _descriptorStride);
            for (int i = 0; i < UavCount; i++)
                _gpu.Device.CreateUnorderedAccessView(null, null, nullUav, start + (SrvCount + i) * _descriptorStride);
        }
    }

    private ID3D12PipelineState Compile(string file, string entry)
    {
        using var compiler = new DxrShaderCompiler();
        compiler.CompileCompute(file, entry);
        return Keep(_gpu.Device.CreateComputePipelineState(new ComputePipelineStateDescription
        {
            RootSignature = _root,
            ComputeShader = compiler.DxilBytes
        }));
    }

    internal void Reset()
    {
        _reset = true;
        _frame = 0;
        _previousJitter = default;
        _reconstruction.Reset();
    }

    internal Float2 Jitter() => _reconstruction.Jitter();

    private void BindInputs(GpuTexture<Float4> raw, GpuTexture<Rgba32> normals,
        GpuTexture<Float4> surfaces, GpuTexture<Float4>? nrdNormals, PbrSignals? pbr, GpuTexture<Float4>? directLight)
    {
        if (ReferenceEquals(raw, _boundRaw) && ReferenceEquals(normals.Resource, _normals) &&
            ReferenceEquals(surfaces.Resource, _surfaces) && ReferenceEquals(nrdNormals?.Resource, _nrdNormals) &&
            ReferenceEquals(pbr, _boundPbr) && ReferenceEquals(directLight, _boundDirectLight))
            return;
        // Static ranges include unused entries. A different scene/configuration may
        // release the old PBR/OptiX resources, so remove every stale descriptor.
        ClearDescriptorTables();
        _raw = raw.Resource;
        _normals = normals.Resource;
        _surfaces = surfaces.Resource;
        _nrdNormals = nrdNormals?.Resource;
        Array.Clear(_pbrInputs);
        if (pbr != null)
        {
            if (_nrdNormals != null) Srv(1, 12, _nrdNormals);
            if (_rrReflectionMotion != null)
            {
                Srv(3, 2, _surfaces);
                Srv(3, 4, _motion);
                Uav(3, 2, _rrReflectionMotion);
            }
            _pbrInputs[0] = pbr.Diffuse.Resource;
            _pbrInputs[1] = pbr.Specular.Resource;
            _pbrInputs[2] = pbr.Albedo.Resource;
            _pbrInputs[3] = pbr.Unfiltered.Resource;
            _pbrInputs[4] = pbr.SpecularGuide.Resource;
            _pbrInputs[5] = pbr.DiffuseSh.Resource;
            _pbrInputs[6] = pbr.SpecularSh.Resource;
            _pbrInputs[7] = pbr.GlassSurface.Resource;
            _pbrInputs[8] = pbr.DiffuseFactor.Resource;
            _pbrInputs[9] = pbr.SpecularFactor.Resource;
            _pbrInputs[10] = pbr.GlassFallback.Resource;
            _pbrInputs[11] = pbr.GlassNormal.Resource;
            // 同一套追踪纹理跨帧复用；只在尺寸或绑定改变时写入各 pass 的固定 SRV。
            for (int set = 0; set < SetCount; set++)
                for (int i = 0; i < _pbrInputs.Length; i++)
                    Srv(set, i < 4 ? 6 + i : i == 4 ? 11 : i < 10 ? 8 + i : 10 + i, _pbrInputs[i]!);
        }
        else if (directLight != null)
        {
            _pbrInputs[3] = directLight.Resource;
            for (int set = 0; set < SetCount; set++)
                Srv(set, 9, _pbrInputs[3]!);
        }
        _boundRaw = raw;
        _boundPbr = pbr;
        _boundDirectLight = directLight;
    }

    private void Srv(int set, int index, ID3D12Resource resource)
        => _gpu.Device.CreateShaderResourceView(resource, null, _heap.GetCPUDescriptorHandleForHeapStart() + (set * DescriptorsPerSet + index) * _descriptorStride);

    private void Uav(int set, int index, ID3D12Resource resource)
        => _gpu.Device.CreateUnorderedAccessView(resource, null, null, _heap.GetCPUDescriptorHandleForHeapStart() + (set * DescriptorsPerSet + SrvCount + index) * _descriptorStride);

    private void Bind(int set, ID3D12PipelineState pipeline, int constants)
    {
        var cmd = _gpu.CommandList;
        cmd.SetDescriptorHeaps(_heap);
        cmd.SetComputeRootSignature(_root);
        cmd.SetComputeRootConstantBufferView(0, _constants.GPUVirtualAddress + (ulong)(constants * 256));
        cmd.SetComputeRootDescriptorTable(1, _heap.GetGPUDescriptorHandleForHeapStart() + set * DescriptorsPerSet * _descriptorStride);
        cmd.SetPipelineState(pipeline);
    }

    private void Transition(ID3D12Resource resource, ResourceStates before, ResourceStates after)
        => _gpu.CommandList.ResourceBarrierTransition(resource, before, after);

    internal bool Execute(GpuTexture<Float4> raw, GpuTexture<Rgba32> normals,
        GpuTexture<Float4> surfaces, GpuTexture<Rgba64> target,
        Float2 orbit, float distance, Float2 jitter, RayTraceDenoiserMode denoiser, in HdrRenderParameters hdr, double seconds,
        GpuTexture<Float4>? nrdNormals = null, CameraFrame? cameraFrame = null, PbrSignals? pbr = null, float exposure = 0,
        GpuTexture<Float4>? directLight = null, DxrSceneBackend? transparentBackend = null, FrameRevisions revisions = default)
    {
        GpuMilliseconds = 0;
        if (seconds > 0.25 || seconds <= 0)
            Reset();
        _glassComposed = false;
        _optixUsed = false;
        _optixComposed = false;
        bool rayReconstruction = Active == ReconstructionMode.DlssRayReconstruction;
        if (rayReconstruction)
            denoiser = RayTraceDenoiserMode.None;
        bool useOptix = denoiser == RayTraceDenoiserMode.Optix && _optixContext != 0;
        if (denoiser == RayTraceDenoiserMode.Optix)
            denoiser = RayTraceDenoiserMode.TemporalOnly;
        BindInputs(raw, normals, surfaces, nrdNormals, pbr, directLight);
        CameraFrame camera = cameraFrame ?? CameraFrame.FromOrbit(orbit.X, orbit.Y, distance);
        // .NET 10: 值类型相机比较无分配；SR 采样抖动不属于镜头变化。
        bool cameraChanged = !_reset && camera != _previousCamera;
        bool resetOptix = _reset || cameraChanged || jitter.X != _previousJitter.X || jitter.Y != _previousJitter.Y;
        bool resetGlass = _reset || cameraChanged;
        if (_reset)
        {
            _previousCamera = camera;
            _previousJitter = jitter;
        }
        Constants data = new()
        {
            Origin = new(camera.Origin, 0),
            Forward = new(camera.Forward, 0),
            Right = new(camera.Right, 0),
            Up = new(camera.Up, 0),
            PreviousOrigin = new(_previousCamera.Origin, 0),
            PreviousForward = new(_previousCamera.Forward, 0),
            PreviousRight = new(_previousCamera.Right, 0),
            PreviousUp = new(_previousCamera.Up, 0),
            Size = new(InputWidth, InputHeight, target.Width, target.Height),
            Jitter = new(jitter.X, jitter.Y, _previousJitter.X, _previousJitter.Y),
            // Reset the progressive image without suppressing the SR motion vectors.
            Control = new(_reset ? 1 : 0, (int)denoiser, useOptix && Active == ReconstructionMode.Off && resetOptix ? 1 : 0, cameraChanged ? 1 : 0),
            Output = new(hdr.IsHdrEnabled ? 1 : 0, hdr.SdrWhiteLevelInNits, hdr.MaxLuminanceInNits, exposure),
            Projection = new(MathF.Tan(camera.VerticalFov * .5f), camera.Near, camera.Far, RadianceActive ? 2 : pbr != null ? 1 : 0),
            PreviousProjection = new(MathF.Tan(_previousCamera.VerticalFov * .5f), _previousCamera.Near, _previousCamera.Far, _reblurActive ? 1 : 0),
            Lighting = new(directLight != null ? 1 : 0, 0, Active != ReconstructionMode.Off ? 1 : 0, useOptix && Active != ReconstructionMode.Off ? 1 : 0),
            GlassControl = new(resetGlass ? 1 : 0, _rrReflectionMotion != null ? 1 : 0, 0, 0)
        };
        *(Constants*)_constantPointer = data;
        data.Lighting.Y = transparentBackend != null ? 1 : 0;
        *(Constants*)(_constantPointer + 256) = data;
        int historySlot = (int)(_frame % 2);
        bool temporalHistory = denoiser == RayTraceDenoiserMode.TemporalOnly;
        ID3D12Resource historySampleCounts = _temporalSampleCounts[historySlot] ?? _historySampleCountFallback;
        ID3D12Resource previousHistorySampleCounts = _temporalSampleCounts[1 - historySlot] ?? _historySampleCountFallback;
        Srv(0, 0, _raw!);
        Srv(0, 1, _normals!);
        Srv(0, 2, _surfaces!);
        Srv(0, 3, _history[1 - historySlot]);
        Srv(0, 26, previousHistorySampleCounts);
        Uav(0, 0, _color);
        Uav(0, 1, _depth);
        Uav(0, 2, _motion);
        Uav(0, 3, _reactive);
        Uav(0, 4, _history[historySlot]);
        Uav(0, 12, historySampleCounts);
        try
        {
            Begin();
            Transition(_raw!, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
            Transition(_normals!, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
            Transition(_surfaces!, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
            if (pbr != null)
                foreach (var inputResource in _pbrInputs)
                    Transition(inputResource!, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
            else if (directLight != null)
                Transition(_pbrInputs[3]!, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
            Transition(_color, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
            Transition(_depth, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
            Transition(_motion, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
            Transition(_reactive, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
            Transition(_history[historySlot], ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
            if (temporalHistory)
                Transition(historySampleCounts, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
            Bind(0, _prepare, 0);
            _gpu.CommandList.Dispatch((uint)(InputWidth + 7) / 8, (uint)(InputHeight + 7) / 8, 1);
            Transition(_color, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
            Transition(_depth, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
            Transition(_motion, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
            Transition(_reactive, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
            Transition(_history[historySlot], ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
            if (temporalHistory)
                Transition(historySampleCounts, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
            ID3D12Resource input = _color;
            if (useOptix)
            {
                ID3D12Resource normalInput = _nrdNormals ?? _normals!;
                if (_nrdNormals != null)
                    Transition(normalInput, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
                End(); // Finish raw accumulation before transferring GPU ownership to CUDA.
                float* basis = stackalloc float[12] { camera.Right.X, camera.Right.Y, camera.Right.Z, 0,
                    camera.Up.X, camera.Up.Y, camera.Up.Z, 0, camera.Forward.X, camera.Forward.Y, camera.Forward.Z, 0 };
                bool optixSr = Active != ReconstructionMode.Off;
                int result = NativeOptix.Execute(_optixContext, (optixSr ? _color : _history[historySlot]).NativePointer, normalInput.NativePointer,
                    pbr != null ? _pbrInputs[2]!.NativePointer : 0, pbr != null ? _pbrInputs[4]!.NativePointer : 0,
                    _optixOutput.NativePointer, basis, pbr != null ? 1u : 0u, optixSr || resetOptix ? 1u : 0u);
                Begin();
                if (_nrdNormals != null)
                    Transition(normalInput, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
                if (result == 0)
                {
                    input = _optixOutput;
                    _optixUsed = true;
                    GpuMilliseconds += NativeOptix.TotalGpuMilliseconds(_optixContext);
                }
                else
                {
                    _optixMessage = Marshal.PtrToStringUTF8(NativeOptix.Diagnostic()) ?? "OptiX 执行失败";
                    NativeOptix.Destroy(_optixContext);
                    _optixContext = 0;
                    Publish(Active, InputWidth, InputHeight, "OptiX 执行失败；已回退到时间累积。");
                }
                if (optixSr)
                {
                    Srv(6, 5, _optixOutput);
                    Uav(6, 0, _color);
                    Transition(_color, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
                    Bind(6, result == 0 ? _composeOptix : _restoreOptixFallback, 0);
                    _gpu.CommandList.Dispatch((uint)(InputWidth + 7) / 8, (uint)(InputHeight + 7) / 8, 1);
                    Transition(_color, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
                    input = _color;
                    _optixComposed = result == 0;
                }
            }
            if (_nrdContext != 0)
            {
                if (_nrdNormals == null)
                    throw new InvalidOperationException("NRD normal/roughness guide missing");
                Srv(1, 0, _raw!);
                Srv(1, 1, _normals!);
                Srv(1, 2, _surfaces!);
                Uav(1, 0, _color);
                Uav(1, 1, _viewZ);
                if (pbr != null)
                {
                    Uav(1, 6, _nrdSpecInput);
                    Transition(_nrdSpecInput, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
                    if (!RadianceActive)
                    {
                        Uav(1, 8, _nrdDiffShInput);
                        Uav(1, 9, _nrdSpecShInput);
                        Transition(_nrdDiffShInput, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
                        Transition(_nrdSpecShInput, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
                    }
                }
                Transition(_color, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
                Transition(_viewZ, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
                Transition(_nrdNormals, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
                Bind(1, _prepareNrd, 0);
                _gpu.CommandList.Dispatch((uint)(InputWidth + 7) / 8, (uint)(InputHeight + 7) / 8, 1);
                Transition(_color, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
                Transition(_viewZ, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
                if (pbr != null)
                {
                    Transition(_nrdSpecInput, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
                    if (!RadianceActive)
                    {
                        Transition(_nrdDiffShInput, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
                        Transition(_nrdSpecShInput, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
                    }
                }
                // .NET 10: 值类型矩阵直接写入栈上的 ABI 帧，复用 NRD 资源，不在渲染循环分配数组。
                NativeNrd.Frame nrdFrame = new()
                {
                    Color = _color.NativePointer,
                    NormalRoughness = _nrdNormals.NativePointer,
                    ViewZ = _viewZ.NativePointer,
                    Motion = _motion.NativePointer,
                    Output = _nrdOutput.NativePointer,
                    WorldToView = Matrix4x4.CreateLookAt(camera.Origin, camera.Origin + camera.Forward, camera.Up),
                    WorldToViewPrevious = Matrix4x4.CreateLookAt(_previousCamera.Origin, _previousCamera.Origin + _previousCamera.Forward, _previousCamera.Up),
                    ViewToClip = Matrix4x4.CreatePerspectiveFieldOfView(camera.VerticalFov, InputWidth / (float)InputHeight, camera.Near, camera.Far),
                    ViewToClipPrevious = Matrix4x4.CreatePerspectiveFieldOfView(_previousCamera.VerticalFov, InputWidth / (float)InputHeight, _previousCamera.Near, _previousCamera.Far),
                    // NRD asks for ray sample offsets; SR SDKs below ask for projection offsets.
                    Jitter = new(jitter.X, jitter.Y),
                    PreviousJitter = new(_previousJitter.X, _previousJitter.Y),
                    Milliseconds = (float)Math.Clamp(seconds * 1000, 1, 250),
                    FrameIndex = _frame,
                    Reset = _reset ? 1u : 0u,
                    Specular = pbr != null ? _nrdSpecInput.NativePointer : 0,
                    SpecularOutput = pbr != null ? _nrdSpecOutput.NativePointer : 0,
                    DenoisingRange = camera.Far,
                    MaxAccumulatedFrames = cameraChanged ? NativeNrd.MotionMaxAccumulatedFrames : NativeNrd.DefaultMaxAccumulatedFrames,
                    DiffuseSh = pbr != null && !RadianceActive ? _nrdDiffShInput.NativePointer : 0,
                    SpecularSh = pbr != null && !RadianceActive ? _nrdSpecShInput.NativePointer : 0,
                    DiffuseShOutput = pbr != null && !RadianceActive ? _nrdDiffShOutput.NativePointer : 0,
                    SpecularShOutput = pbr != null && !RadianceActive ? _nrdSpecShOutput.NativePointer : 0
                };
                if (NativeNrd.Execute(_nrdContext, _gpu.CommandList.NativePointer, &nrdFrame) != 0)
                {
                    string error = Marshal.PtrToStringUTF8(NativeNrd.Diagnostic()) ?? "NRD 执行失败";
                    if (RadianceActive)
                    {
                        // 已录入的信号布局不能交给 SH 上下文；下一帧重录并避免循环重试。
                        Discard();
                        _radianceFailed = true;
                        _configured = false;
                        var previous = _configuration;
                        Configure(previous.Mode, previous.Scale, target.Width, target.Height, nrd: true, pbr: true, reblur: previous.Reblur);
                        return false;
                    }
                    if (!_reblurActive) throw new InvalidOperationException(error);
                    // 放弃含 REBLUR 打包数据的命令，下一帧按 RELAX 契约重录。保留 SR 和原请求，避免逐帧重试。
                    Discard();
                    var failed = _configuration;
                    Configure(Active, failed.Scale, target.Width, target.Height, nrd: true, pbr: true);
                    _configuration = failed;
                    Publish(Active, InputWidth, InputHeight, error);
                    return false;
                }
                Srv(2, 0, _raw!);
                Srv(2, 1, _normals!);
                Srv(2, 2, _surfaces!);
                Srv(2, 5, _nrdOutput);
                if (pbr != null)
                {
                    Srv(2, 10, _nrdSpecOutput);
                    Srv(2, 12, _nrdNormals);
                    if (!RadianceActive)
                    {
                        Srv(2, 18, _nrdDiffShOutput);
                        Srv(2, 19, _nrdSpecShOutput);
                    }
                    Srv(2, 3, _viewZ);
                }
                Uav(2, 0, _color);
                Transition(_color, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
                Bind(2, _composeNrd, 0);
                _gpu.CommandList.Dispatch((uint)(InputWidth + 7) / 8, (uint)(InputHeight + 7) / 8, 1);
                Transition(_color, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
                if (pbr != null && transparentBackend?.StablePlanesActive == true)
                {
                    Transition(_glassColor, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
                    _stablePlanes ??= new StablePlaneDenoiser(_gpu, InputWidth, InputHeight);
                    _stablePlanes.Execute(pbr, _color, _glassColor, camera, jitter, seconds, _reset);
                    Transition(_glassColor, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
                    input = _glassColor;
                    _glassComposed = true;
                }
                else if (pbr != null && transparentBackend != null)
                {
                    Transition(_pbrInputs[7]!, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
                    Transition(_pbrInputs[10]!, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
                    Transition(_pbrInputs[11]!, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
                    Transition(_glassRaw, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
                    End(); // The glass queue reads the completed current-frame NRD result.
                    transparentBackend.ComposeTransparent(_color, _glassRaw);
                    Begin();
                    Transition(_pbrInputs[7]!, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
                    Transition(_pbrInputs[10]!, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
                    Transition(_pbrInputs[11]!, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
                    Transition(_glassRaw, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
                    Transition(_glassColor, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
                    Transition(_glassHistory[historySlot], ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
                    Transition(_glassSampleCounts[historySlot], ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
                    Transition(_glassCompensation[historySlot], ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
                    input = _glassColor;
                    _glassComposed = true;
                    Srv(5, 2, _surfaces!);
                    Uav(5, 2, _motion);
                    Uav(5, 3, _reactive);
                    Srv(5, 22, _glassHistory[1 - historySlot]);
                    Srv(5, 23, _glassSampleCounts[1 - historySlot]);
                    Srv(5, 24, _glassCompensation[1 - historySlot]);
                    Srv(5, 25, _glassRaw);
                    Uav(5, 0, _glassColor);
                    Uav(5, 4, _glassHistory[historySlot]);
                    Uav(5, 10, _glassSampleCounts[historySlot]);
                    Uav(5, 11, _glassCompensation[historySlot]);
                    Transition(_motion, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
                    Transition(_reactive, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
                    Bind(5, _resolveGlass, 1);
                    _gpu.CommandList.Dispatch((uint)(InputWidth + 7) / 8, (uint)(InputHeight + 7) / 8, 1);
                    Transition(_glassColor, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
                    Transition(_glassHistory[historySlot], ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
                    Transition(_glassSampleCounts[historySlot], ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
                    Transition(_glassCompensation[historySlot], ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
                    Transition(_motion, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
                    Transition(_reactive, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
                }
                Transition(_nrdNormals, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
            }
            NativeReconstruction.RayReconstructionFrame? rr = null;
            if (rayReconstruction)
            {
                if (pbr == null || _nrdNormals == null)
                    throw new InvalidOperationException("DLSSD PBR guides missing");
                Srv(3, 12, _nrdNormals);
                Uav(3, 6, _rrNormals);
                Uav(3, 7, _rrHitDistance);
                Transition(_nrdNormals, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
                Transition(_rrNormals, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
                Transition(_rrHitDistance, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
                if (_rrReflectionMotion != null)
                    Transition(_rrReflectionMotion, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
                Bind(3, _prepareRr, 0);
                _gpu.CommandList.Dispatch((uint)(InputWidth + 7) / 8, (uint)(InputHeight + 7) / 8, 1);
                Transition(_rrNormals, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
                Transition(_rrHitDistance, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
                if (_rrReflectionMotion != null)
                    Transition(_rrReflectionMotion, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
                Transition(_nrdNormals, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
                rr = new NativeReconstruction.RayReconstructionFrame
                {
                    Common = new() { Color = _raw!.NativePointer },
                    DiffuseAlbedo = _pbrInputs[2]!.NativePointer,
                    SpecularAlbedo = _pbrInputs[4]!.NativePointer,
                    NormalRoughness = _rrNormals.NativePointer,
                    SpecularHitDistance = _rrHitDistance.NativePointer,
                    WorldToView = Matrix4x4.CreateLookAt(camera.Origin, camera.Origin + camera.Forward, camera.Up),
                    ViewToClip = Matrix4x4.CreatePerspectiveFieldOfView(camera.VerticalFov, InputWidth / (float)InputHeight, camera.Near, camera.Far)
                };
            }
            LastFrame = new(input, _depth, _motion, _reactive, InputWidth, InputHeight,
                camera, jitter, _previousJitter, seconds, _reset, Revisions: revisions);
            input = _reconstruction.Record(_gpu.CommandList, LastFrame, rr, _rrReflectionMotion?.NativePointer ?? 0);
            _display.Record(_gpu.CommandList, input, target, hdr, exposure, toneMap: pbr != null);
            _reconstruction.Complete(_gpu.CommandList);
            Transition(_raw!, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
            Transition(_normals!, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
            Transition(_surfaces!, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
            if (pbr != null)
                foreach (var inputResource in _pbrInputs)
                    Transition(inputResource!, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
            else if (directLight != null)
                Transition(_pbrInputs[3]!, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
            End(); // Complete before the HUD or presentation consumes the shared target.
            _previousCamera = camera;
            _previousJitter = jitter;
            _frame++;
            _reset = false;
            return true;
        }
        catch (Exception e) when (_rrReflectionMotion != null && e is EntryPointNotFoundException or VendorReconstructionException)
        {
            // 不在同一条可能已写入厂商命令的列表上重试。废弃录制并重置历史，
            // 下一帧使用原版 DLSSD 入口；再次失败仍按既有策略降级。
            Discard();
            _reflectionMotionEnabled = false;
            _configured = false;
            Reset();
            Publish(Active, InputWidth, InputHeight, $"反射运动不可用，下一帧重试标准 DLSSD。{e.Message}");
            return false;
        }
        catch (Exception e)
        {
            Discard();
            var failed = _configuration;
            ReleaseSizeResources();
            if (failed.Mode == ReconstructionMode.DlssRayReconstruction)
            {
                Configure((_capabilities & (1u << (int)ReconstructionMode.Dlss)) != 0 ? ReconstructionMode.Dlss : ReconstructionMode.Off,
                    failed.Scale, target.Width, target.Height, failed.Nrd, failed.Pbr, failed.Optix, failed.Reblur);
                _configuration = failed;
                Publish(Active, InputWidth, InputHeight, e.Message + "；光线重建已回退到常规管线。");
                return false;
            }
            if (_configuration.Nrd)
                _nrdMessage = e.Message;
            if (failed.Pbr && (failed.Mode != ReconstructionMode.Off || failed.Nrd))
            {
                Configure(ReconstructionMode.Off, 100, target.Width, target.Height, false, true);
                _configuration = failed;
            }
            Publish(ReconstructionMode.Off, target.Width, target.Height, $"{e.Message}；使用原生分辨率。");
            return false;
        }
    }

    private void Begin()
    {
        _gpu.CommandAllocator.Reset();
        _gpu.CommandList.Reset(_gpu.CommandAllocator);
        _gpuInterval.Begin(_gpu.CommandList);
        _recording = true;
    }

    private void End()
    {
        _gpuInterval.End(_gpu.CommandList);
        _gpu.CommandList.Close();
        _recording = false;
        _gpu.CommandQueue.ExecuteCommandList(_gpu.CommandList);
        _gpu.SignalAndWait();
        GpuMilliseconds += _gpuInterval.ReadMilliseconds();
        _gpu.Device.DeviceRemovedReason.CheckError();
    }

    private void Discard()
    {
        if (!_recording)
            return;
        _gpu.CommandList.Close();
        _recording = false;
    }

    private void ReleasePipelines()
    {
        if (_constantPointer != 0)
        {
            _constants.Unmap(0);
            _constantPointer = 0;
        }
        var cleanup = new ResourceCleanup();
        for (int i = _pipelineResources.Count - 1; i >= 0; i--)
            cleanup.Release(_pipelineResources[i]);
        _pipelineResources.Clear();
        _pipelinesReady = false;
        cleanup.Finish();
    }

    private void ReleaseSizeResources()
    {
        _linearReady = false;
        _glassComposed = false;
        _optixUsed = false;
        var cleanup = new ResourceCleanup();
        cleanup.Run(() => _gpu.SignalAndWait());
        if (_nrdContext != 0)
        {
            nint context = _nrdContext;
            _nrdContext = 0;
            _reblurActive = false;
            RadianceActive = false;
            cleanup.Run(() => NativeNrd.Destroy(context));
        }
        if (_optixContext != 0)
        {
            nint context = _optixContext;
            _optixContext = 0;
            cleanup.Run(() => NativeOptix.Destroy(context));
        }
        cleanup.Release(_stablePlanes);
        _stablePlanes = null;
        _nrdNormals = _rrReflectionMotion = null;
        _raw = _normals = _surfaces = null;
        _boundRaw = null;
        _boundPbr = null;
        _boundDirectLight = null;
        Array.Clear(_pbrInputs);
        for (int i = _sizeResources.Count - 1; i >= 0; i--)
            cleanup.Release(_sizeResources[i]);
        _sizeResources.Clear();
        for (int i = 0; i < 2; i++)
            _temporalSampleCounts[i] = null!;
        cleanup.Finish();
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        var cleanup = new ResourceCleanup();
        cleanup.Run(ReleaseSizeResources);
        cleanup.Run(ReleasePipelines);
        cleanup.Release(_gpuInterval);
        cleanup.Release(_gpu);
        if (_ownsCommon)
        {
            cleanup.Release(_reconstruction);
            cleanup.Release(_display);
        }
        cleanup.Finish();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Constants
    {
        internal Vector4 Origin, Forward, Right, Up, PreviousOrigin, PreviousForward, PreviousRight, PreviousUp;
        internal Vector4 Size, Jitter, Control, Output;
        internal Vector4 Projection, PreviousProjection, Lighting, GlassControl;
    }

}
