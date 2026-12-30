using System.IO;
using DXRDemo.Rendering;
using SharpGen.Runtime;
using Vortice.Direct3D12;

namespace DXRDemo.DXR;

internal sealed unsafe partial class DxrSceneBackend
{
    private const uint RadianceCapacity = 1u << 20;
    private SharcResources? _sharc;
    internal bool CollectSharcStatistics { get; init; }
    internal ID3D12Resource? SharcStatistics => _sharc?.Statistics;
    internal bool SharcActive => _sharc != null;
    internal string SharcStatus { get; private set; } = "未指定 DXR_SHARC_INCLUDE_DIR";
    internal int SharcResetCount { get; private set; }
    internal int SharcUpdateCount { get; private set; }

    // SHaRC 1.8.3 默认布局，每项 8 + 16 + 16 字节。独立于窗口尺寸，切景和不兼容帧清空内容。
    private sealed class SharcResources : GpuResourceOwner
    {
        internal readonly ID3D12Resource Keys, Samples, History, Statistics;

        internal SharcResources(ID3D12Device5 device)
        {
            ID3D12Resource Allocate(uint bytes) => Keep(DxrResources.CreateDefaultBuffer(device, bytes,
                ResourceFlags.AllowUnorderedAccess, ResourceStates.UnorderedAccess));
            try
            {
                Keys = Allocate(8 * RadianceCapacity);
                Samples = Allocate(16 * RadianceCapacity);
                History = Allocate(16 * RadianceCapacity);
                Statistics = Allocate(16);
            }
            catch { Dispose(); throw; }
        }

        internal void Bind(ID3D12GraphicsCommandList4 commands)
        {
            commands.SetComputeRootUnorderedAccessView(16, Keys.GPUVirtualAddress);
            commands.SetComputeRootUnorderedAccessView(17, Samples.GPUVirtualAddress);
            commands.SetComputeRootUnorderedAccessView(18, History.GPUVirtualAddress);
            commands.SetComputeRootUnorderedAccessView(19, Statistics.GPUVirtualAddress);
        }
    }

    private bool TryInitializeSharc(bool inline, bool model69)
    {
        string? directory = Environment.GetEnvironmentVariable("DXR_SHARC_INCLUDE_DIR");
        if (string.IsNullOrWhiteSpace(directory) || ShaderLibraryFile != "SceneTrace.hlsl") return false;
        if (!Path.IsPathFullyQualified(directory) || !File.Exists(Path.Combine(directory, "SharcCommon.h")))
        {
            SharcStatus = "缺少本地 SHaRC 头文件或目录不是绝对路径";
            return false;
        }
        if (!inline || _gpu.HighestShaderModel < ShaderModel.Model6_6 ||
            !_gpu.Device.CheckFeatureSupport<FeatureDataD3D12Options1>(Vortice.Direct3D12.Feature.Options1).Int64ShaderOps ||
            !_gpu.Device.CheckFeatureSupport<FeatureDataD3D12Options4>(Vortice.Direct3D12.Feature.Options4).Native16BitShaderOpsSupported)
        {
            SharcStatus = "需要 DXR Tier 1.1、SM 6.6、Int64 和原生 16 位运算";
            return false;
        }

        SharcResources? candidate = null;
        try
        {
            candidate = new SharcResources(_gpu.Device);
            BuildPipeline(model69, inline: true, reorder: false, sharcDirectory: directory);
            _owned.Add(candidate);
            _sharc = candidate;
            SharcStatus = "SHaRC " + ActualShaderModel;
            return true;
        }
        catch (Exception error) when (error is InvalidOperationException ||
            error is SharpGenException native && unchecked((uint)native.ResultCode.Code) is 0x80070057 or 0x80004001 or 0x887A0004 or 0x8007000E)
        {
            SharcStatus = "SHaRC 回退到普通路径追踪：" + error.Message;
            System.Diagnostics.Trace.WriteLine(SharcStatus);
            return false;
        }
        finally { if (_sharc == null) candidate?.Dispose(); }
    }

    private void RecordSharc(ID3D12GraphicsCommandList4 commands, in Constants frame, bool reset)
    {
        if (_sharc == null) return;
        _sharc.Bind(commands);
        uint step = (uint)frame.RadianceSettings.X;
        if (step == 0) return;
        // 同一条队列串行更新。清空、插入、解析、查询分别访问多个 UAV。
        commands.ResourceBarrierUnorderedAccessView(null!);
        if (reset)
        {
            commands.DispatchRays(new(new(_lightingTable.GPUVirtualAddress + 256, 64), default, default, default, RadianceCapacity, 1, 1));
            commands.ResourceBarrierUnorderedAccessView(null!);
            SharcResetCount++;
        }
        commands.DispatchRays(new(new(_lightingTable.GPUVirtualAddress + 320, 64), default, default, default,
            ((uint)frame.Size.X + step - 1) / step, ((uint)frame.Size.Y + step - 1) / step, 1));
        commands.ResourceBarrierUnorderedAccessView(null!);
        commands.DispatchRays(new(new(_lightingTable.GPUVirtualAddress + 384, 64), default, default, default, RadianceCapacity, 1, 1));
        commands.ResourceBarrierUnorderedAccessView(null!);
        SharcUpdateCount++;
    }
}
