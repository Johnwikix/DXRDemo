using System.Numerics;
using System.Runtime.InteropServices;
using DXRDemo.Camera;
using DXRDemo.DXR;
using DXRDemo.Rendering;
using DXRDemo.SuperResolution;
using Vortice.Direct3D12;
using Vortice.Direct3D12.Debug;
using Vortice.DXGI;

// 调用生产 PrepareRr。无需 NGX 或 RTX，不把引导检查计作实际光线重建。
internal static unsafe class ReflectionMotionProbe
{
    internal static void Run()
    {
        if (Marshal.SizeOf<NativeReconstruction.RayReconstructionFrame>() != 240)
            throw new InvalidOperationException("Legacy RR frame ABI changed.");
        const int width = 17, height = 11;
        using var layer = D3D12.D3D12GetDebugInterface<ID3D12Debug>();
        layer.EnableDebugLayer();
        using var device = DxrDevice.CreateDefault();
        using var diagnostics = device.Device.QueryInterface<ID3D12InfoQueue>();
        using var pass = new ComputePass(device.Device, "Reconstruction.hlsl", "PrepareRr", 13, 8);
        using var constants = DxrResources.CreateUploadBuffer(device.Device, 256);
        using var surfaces = device.CreateTexture2D<Vector4>(width, height);
        using var albedo = device.CreateTexture2D<Vector4>(width, height);
        using var specular = device.CreateTexture2D<Vector4>(width, height);
        using var normals = device.CreateTexture2D<Vector4>(width, height);
        ID3D12Resource Texture(Format format) => DxrResources.CreateUnorderedAccessTexture2D(
            device.Device, width, height, format, ResourceStates.UnorderedAccess);
        using var primary = new GpuTexture<Vector2>(device, Texture(Format.R32G32_Float), width, height, Format.R32G32_Float);
        using var motion = Texture(Format.R16G16_Float);
        using var packed = Texture(Format.R16G16B16A16_Float);
        using var distance = Texture(Format.R32_Float);
        pass.Srv(2, surfaces.Resource);
        pass.Srv(4, primary.Resource);
        pass.Srv(8, albedo.Resource);
        pass.Srv(11, specular.Resource);
        pass.Srv(12, normals.Resource);
        pass.Uav(2, motion);
        pass.Uav(6, packed);
        pass.Uav(7, distance);
        var camera = CameraFrame.Look(Vector3.Zero, -Vector3.UnitZ, .85f, .01f, 100);
        var previous = CameraFrame.Look(new(.3f, -.1f, .4f), new(.05f, .01f, -1), .79f, .01f, 100);
        var points = new Vector4[height, width];
        var colors = new Vector4[height, width];
        var guides = new Vector4[height, width];
        var roughness = new Vector4[height, width];
        var fallback = new Vector2[height, width];
        var expected = new Vector2[height, width];
        var images = new Vector3[height, width];
        static bool InDepth(CameraFrame view, Vector3 point)
        {
            Vector3 v = Vector3.Transform(point, Matrix4x4.CreateLookAt(view.Origin, view.Origin + view.Forward, view.Up));
            return -v.Z > view.Near && -v.Z < view.Far;
        }
        static Vector2 Project(CameraFrame view, Vector3 point)
        {
            var matrix = Matrix4x4.CreateLookAt(view.Origin, view.Origin + view.Forward, view.Up) *
                Matrix4x4.CreatePerspectiveFieldOfView(view.VerticalFov, width / (float)height, view.Near, view.Far);
            Vector4 p = Vector4.Transform(new Vector4(point, 1), matrix);
            return new((p.X / p.W + 1) * width * .5f, (1 - p.Y / p.W) * height * .5f);
        }
        Vector3 n = Vector3.Normalize(new Vector3(.1f, .2f, 1));
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            // 第 6 行保留原来的 99 单位斜射线，同时覆盖有效与越界虚像。第 7 行全部越界。
            Vector3 hit = new((x - 8) * .2f, (5 - y) * .2f, y == 7 ? -10 : -3);
            points[y, x] = new(hit, y == 1 ? -1 : hit.Length());
            colors[y, x].W = y == 2 ? .08f : 0;
            roughness[y, x] = new(n, y == 3 ? .35f : .15f);
            float d = guides[y, x].W = y == 4 ? 0 : y == 5 ? 100 : y is 6 or 7 ? 99 : 2 + x * .25f;
            fallback[y, x] = Project(previous, hit) - Project(camera, hit);
            // CPU 先沿反射射线得到真实物点，再围绕倾斜的平面作镜像。
            Vector3 real = hit + Vector3.Reflect(Vector3.Normalize(hit), n) * d;
            Vector3 image = real - 2 * Vector3.Dot(real - hit, n) * n;
            images[y, x] = image;
            bool outside = !InDepth(camera, image) || !InDepth(previous, image);
            if (y == 7 && !outside) throw new InvalidOperationException("Far-plane fixture is still visible.");
            expected[y, x] = (y is >= 1 and <= 5) || outside ? fallback[y, x] : Project(previous, image) - Project(camera, image);
        }
        surfaces.CopyFrom(points);
        albedo.CopyFrom(colors);
        specular.CopyFrom(guides);
        normals.CopyFrom(roughness);
        primary.CopyFrom(fallback);
        float Check(CameraFrame old, bool reset, float offset)
        {
            var data = constants.Map<Vector4>(0);
            new Span<Vector4>(data, 16).Clear();
            data[0] = new(camera.Origin, 0); data[1] = new(camera.Forward, 0);
            data[2] = new(camera.Right, 0); data[3] = new(camera.Up, 0);
            data[4] = new(old.Origin, 0); data[5] = new(old.Forward, 0);
            data[6] = new(old.Right, 0); data[7] = new(old.Up, 0);
            data[8] = new(width, height, width, height);
            data[9] = new(offset, -.25f, .33f, offset);
            data[10].X = reset ? 1 : 0;
            data[12] = new(MathF.Tan(camera.VerticalFov / 2), camera.Near, camera.Far, 1);
            data[13] = new(MathF.Tan(old.VerticalFov / 2), old.Near, old.Far, 0);
            data[15].Y = 1;
            constants.Unmap(0);
            device.ExecuteAndWait(commands =>
            {
                ID3D12Resource[] resources = [surfaces.Resource, primary.Resource, albedo.Resource, specular.Resource, normals.Resource];
                foreach (var resource in resources)
                    commands.ResourceBarrierTransition(resource, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
                pass.Dispatch(commands, constants, width, height);
                foreach (var resource in resources)
                    commands.ResourceBarrierTransition(resource, ResourceStates.NonPixelShaderResource, ResourceStates.UnorderedAccess);
            });
            var actual = ReconstructionProbe.ReadTexture(device.Device, motion, true, ResourceStates.UnorderedAccess);
            float error = 0;
            int worst = 0, validOblique = 0, maxIndex = 0;
            float obliqueDelta = 0;
            for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
            {
                int i = 2 * (y * width + x);
                bool fallbackCase = (y is >= 1 and <= 5) || !InDepth(camera, images[y, x]) || !InDepth(old, images[y, x]);
                Vector2 reference = reset ? default : fallbackCase ? fallback[y, x] : old == camera ? default : expected[y, x];
                Vector2 value = new(actual[i], actual[i + 1]);
                if (!reset && y == 6 && !fallbackCase)
                {
                    validOblique++;
                    Vector2 delta = Vector2.Abs(fallback[y, x] - value);
                    if (Math.Max(delta.X, delta.Y) > obliqueDelta)
                    {
                        maxIndex = x;
                        obliqueDelta = Math.Max(delta.X, delta.Y);
                    }
                }
                var difference = Vector2.Abs(reference - value);
                float pixelError = Math.Max(difference.X, difference.Y);
                if (pixelError > error) worst = i;
                error = Math.Max(error, pixelError);
            }
            if (!(error < .002f)) throw new InvalidOperationException(
                $"RR reflection motion error {error} px at ({worst / 2 % width},{worst / 2 / width}), " +
                $"actual=({actual[worst]},{actual[worst+1]}), reset={reset}, moving={old!=camera}.");
            if (!reset && old != camera)
            {
                if (validOblique == 0 || validOblique == width) throw new InvalidOperationException("Missing oblique boundary cases.");
                Console.WriteLine($"Oblique: in-depth={validOblique}/{width}, max deviation from primary={obliqueDelta} px at ({maxIndex},6), depth={-images[6,maxIndex].Z}.");
            }
            return error;
        }
        float moving = Check(previous, false, .45f), still = Check(camera, false, -.42f), reset = Check(previous, true, .14f);
        for (ulong i = 0; i < diagnostics.NumStoredMessagesAllowedByRetrievalFilter; i++)
        {
            var message = diagnostics.GetMessage(i);
            if (message.Severity is MessageSeverity.Error or MessageSeverity.Corruption)
                throw new InvalidOperationException(message.Description);
        }
        Console.WriteLine($"PASS PrepareRr 17x11, moving={moving}, still={still}, reset={reset} px; D3D12 Error/Corruption=0, NGX not executed.");
    }
}
