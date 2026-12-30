using DXRDemo.Hdr;
using DXRDemo.Shaders;
using DXRDemo.Shaders.RayTrace;
using DXRDemo.SuperResolution;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using System.Diagnostics;
using Microsoft.UI.Windowing;
using Windows.Graphics;
using WinUIEx;
using DispatcherTimer = Microsoft.UI.Xaml.DispatcherTimer;
using Microsoft.UI;
using DXRDemo.Camera;
using DXRDemo.Scene;
using DXRDemo.DXR;
using Windows.System;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;

namespace DXRDemo;

public sealed partial class MainWindow : WindowEx
{
    private readonly SettingsWindow _settings = new();
    private readonly HashSet<IShaderPass> _initializedPasses = [];
    private readonly DispatcherTimer _recheckTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _renderScaleTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly DispatcherTimer _settingsSaveTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private AppSettings? _savedSettings;
    private int _pendingRenderScale = 67;
    private ReconstructionStatus? _lastReconstructionStatus;
    private int _lastSceneRevision = -1;
    private ComboBox ShaderSelector => _settings.ShaderSelector;
    private ComboBox ModelSelector => _settings.ModelSelector;
    private ComboBox DenoiserSelector => _settings.DenoiserSelector;
    private NumberBox MaxBouncesBox => _settings.MaxBouncesBox;
    private NumberBox SamplesBox => _settings.SamplesBox;
    private FrameworkElement RayTraceParamBar => _settings.RayTraceParamBar;
    private ToggleSwitch HdrToggle => _settings.HdrToggle;
    private TextBlock HdrStatusText => _settings.HdrStatusText;
    private readonly DxrDevice _device = new();
    private ShaderFactory _factory = null!;
    private HdrShaderPanel _shaderPanel = null!;
    private HdrDisplayInfoTracker? _hdrTracker;
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private IShaderPass? _activePass;
    private SceneSession? ActiveSession => (_activePass as ISceneShaderPass)?.Session;
    private bool _hdrAutoEnabled;
    private bool _hdrDetectionInitialized;
    private bool _layoutInitialized;
    private bool _disposed;
    private bool _syncingRayTraceParams;
    private uint? _dragPointer;
    private Windows.Foundation.Point _previousPointer;
    private bool _panDrag;
    private CameraMovement _movement;
    private CancellationTokenSource? _loadCancellation;

    // XAML sizes are in DIPs; the swap chain / render target must be physical pixels.
    private double DpiScale => RootGrid.XamlRoot?.RasterizationScale ?? 1.0;

    public MainWindow()
    {
        InitializeComponent();
        Title = "DXR Demo";
        AppWindow.TitleBar.PreferredTheme = TitleBarTheme.UseDefaultAppMode;
        AppWindow.ResizeClient(new SizeInt32(1920, 1080));
        MinWidth = 480; MinHeight = 320;
        ShaderSelector.SelectionChanged += OnShaderSelected;
        DenoiserSelector.SelectionChanged += OnDenoiserSelected;
        MaxBouncesBox.ValueChanged += OnMaxBouncesChanged;
        SamplesBox.ValueChanged += OnSamplesChanged;
        _settings.ReconstructionSelector.SelectionChanged += OnReconstructionChanged;
        _settings.RenderScaleSlider.ValueChanged += OnRenderScaleChanged;
        _renderScaleTimer.Tick += (_, _) =>
        {
            _renderScaleTimer.Stop();
            if (ActiveSession is { } pass) pass.RenderScalePercent = _pendingRenderScale;
        };
        HdrToggle.Toggled += OnHdrToggled;
        ModelSelector.SelectionChanged += (_, _) =>
        {
            if (!_syncingRayTraceParams && ModelSelector.SelectedIndex >= 0 && ActiveSession is { } pass)
            {
                pass.SceneIndex = ModelSelector.SelectedIndex;
                _settings.ExposureBox.Value = pass.Exposure;
            }
        };
        _settings.ResetCameraButton.Click += OnResetCamera;
        _settings.CameraSpeedBox.ValueChanged += (_, e) => { if (!_syncingRayTraceParams && ActiveSession is { } pass && double.IsFinite(e.NewValue)) pass.Camera.Speed = (float)e.NewValue; };
        _settings.EnvironmentBox.ValueChanged += (_, e) => { if (!_syncingRayTraceParams && ActiveSession is { } pass && double.IsFinite(e.NewValue)) pass.EnvironmentIntensity = (float)e.NewValue; };
        _settings.ExposureBox.ValueChanged += (_, e) => { if (!_syncingRayTraceParams && ActiveSession is { } pass && double.IsFinite(e.NewValue)) pass.Exposure = (float)e.NewValue; };
        _settings.SunToggle.Toggled += (_, _) => ApplySunSettings();
        _settings.SunAzimuthBox.ValueChanged += (_, _) => ApplySunSettings();
        _settings.SunElevationBox.ValueChanged += (_, _) => ApplySunSettings();
        _settings.SunIntensityBox.ValueChanged += (_, _) => ApplySunSettings();
        _settings.SunAngularDiameterBox.ValueChanged += (_, _) => ApplySunSettings();
        _settings.ModelLightingOnlyToggle.Toggled += (_, _) =>
        {
            if (!_syncingRayTraceParams && ActiveSession is { } pass)
                pass.ExternalLightingEnabled = !_settings.ModelLightingOnlyToggle.IsOn;
        };
        _settings.DiagnosticsToggle.Toggled += (_, _) => { if (_shaderPanel != null) _shaderPanel.ShowDiagnostics = _settings.DiagnosticsToggle.IsOn; };
        _settings.ResolutionButton.Click += (_, _) => AppWindow.ResizeClient(new SizeInt32(1920,
            1080 + (int)Math.Round((RootGrid.ActualHeight - ViewportFocus.ActualHeight) * DpiScale)));
        DxrDevice.TryActivateAgilityRuntime();

        // Create the GPU device and shader panel
        _device.Initialize(requireRayTracing: false);
        _factory = new ShaderFactory();
        _settings.Activated += (_, args) =>
        {
            if (!_disposed && args.WindowActivationState != WindowActivationState.Deactivated)
                _factory.RequestReconstructionCapabilities();
        };

        _shaderPanel = new HdrShaderPanel(_device);
        PanelHost.Children.Add(_shaderPanel);

        // Populate shader selector and restore the persisted shader
        ShaderSelector.ItemsSource = ShaderFactory.Catalog;
        _savedSettings = AppSettingsStore.Load();
        ShaderSelector.SelectedIndex = _device.SupportsRayTracing ? FindShaderIndex(_savedSettings?.ShaderId) : FindShaderIndex("raster");

        // Mouse tracking
        _shaderPanel.PointerMoved += OnPointerMoved;
        _shaderPanel.PointerPressed += OnPointerPressed;
        _shaderPanel.PointerReleased += OnPointerReleased;
        _shaderPanel.PointerCaptureLost += OnPointerReleased;
        _shaderPanel.PointerCanceled += OnPointerReleased;
        _shaderPanel.PointerWheelChanged += OnPointerWheelChanged;
        _shaderPanel.SizeChanged += OnShaderPanelSizeChanged;
        _shaderPanel.RenderingFailed += OnRenderingFailed;
        _shaderPanel.OutputCapabilitiesChanged += OnOutputCapabilitiesChanged;

        // Track window moves/resizes so the HDR state of the current display stays accurate
        // (multi-monitor setups with mixed HDR/SDR outputs).
        AppWindow.Changed += OnAppWindowChanged;

        // Safety-net output recheck (HDR state can change without a window event)
        _recheckTimer.Tick += (_, _) => { UpdateWindowBoundsAndRecheckOutput(); RefreshReconstructionUi(); };
        _recheckTimer.Start();

        // HDR detection is deferred until the window is activated: DisplayInformation
        // is not reliably available while the window is still being constructed.
        Activated += OnWindowActivated;

        // Initial toolbar state (refreshed once detection + the DXGI output query complete)
        HdrStatusText.Text = "HDR: 检测中…";
        HdrToggle.IsEnabled = false;
        ApplyHdrMode();

        // Restore persisted settings (all handlers are wired and the initial shader is active by now),
        // then keep the settings file in sync while the app runs.
        ApplyPersistedSettings();
        WireSettingsPersistence();

        // Cleanup
        Closed += (_, _) => SaveSettingsNow();
        Closed += (_, _) => Dispose();
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs e)
    {
        if (e.WindowActivationState == WindowActivationState.Deactivated) ClearCameraInput();
        if (_hdrDetectionInitialized) return;
        _hdrDetectionInitialized = true;

        // Detect HDR support and keep tracking display changes (monitor switch, Windows HDR toggle...)
        try
        {
            _hdrTracker = HdrDisplayInfoTracker.Create();
            _hdrTracker.Changed += OnHdrStateChanged;
        }
        catch (Exception ex)
        {
            _hdrTracker = null;

            Debug.WriteLine($"[HDR] DisplayInformation unavailable: {ex.Message}");
        }

        // Track DPI/monitor changes (SizeChanged does not fire for DPI-only changes)
        if (RootGrid.XamlRoot is XamlRoot xamlRoot)
        {
            xamlRoot.Changed += OnXamlRootChanged;
        }

        TrySyncPanelAndBuffer();
        UpdateHdrUi();
    }

    private void OnShaderSelected(object sender, Microsoft.UI.Xaml.Controls.SelectionChangedEventArgs e)
    {
        if (e.AddedItems.FirstOrDefault() is ShaderAuthoringInfo info)
        {
            try { SwitchShader(info); }
            catch (Exception error)
            {
                if (_activePass != null) ShaderSelector.SelectedIndex = FindShaderIndex(_activePass.Id);
                _settings.ErrorText.Text = "管线初始化失败：" + error.Message;
            }
        }
    }

    private void SwitchShader(ShaderAuthoringInfo info)
    {
        if (info.Id == "ray-trace" && !_device.SupportsRayTracing)
        {
            ShaderSelector.SelectedIndex = FindShaderIndex("raster");
            _settings.ErrorText.Text = "当前设备不支持 DXR，请使用光栅化管线。";
            return;
        }
        // Cached passes stay alive until the renderer has stopped. Never dispose GPU resources on this UI thread.

        var pass = _factory.GetOrCreate(info.Id);
        RenderSize size = default;

        if (_shaderPanel.ActualWidth > 0 && _shaderPanel.ActualHeight > 0)
        {
            size = new RenderSize((int)_shaderPanel.ActualWidth, (int)_shaderPanel.ActualHeight);
        }

        if (!_initializedPasses.Contains(pass))
        {
            // 从光栅入口启动时也恢复路径专属设置，不能依赖禁用控件的事件写回。
            if (pass is RayTracePass path && _savedSettings is { } saved)
            {
                if (AppSettingsStore.DenoiserSelection(saved) is int denoiser) path.DenoiserMode = (RayTraceDenoiserMode)denoiser;
                if (saved.Samples is double samples && double.IsFinite(samples)) path.Samples = (int)Math.Clamp(samples, 1, 16);
                if (saved.MaxBounces is double bounces && double.IsFinite(bounces)) path.MaxBounces = (int)Math.Clamp(bounces, 1, 32);
            }
            pass.Initialize(_device, size);
            _initializedPasses.Add(pass);
        }
        pass.OnResize(size);

        _shaderPanel.ShaderRunner = pass;
        _shaderPanel.IsPaused = false;
        _activePass = pass;

        _settings.ErrorText.Text = string.Empty;

        if (pass is ISceneShaderPass)
        {
            SyncSceneParams();
        }
        else
        {
            RayTraceParamBar.Visibility = Visibility.Collapsed;
        }

        // The parameter bar visibility changes the canvas slot height without resizing
        // RootGrid itself, so re-sync the panel/buffer once the pending layout pass has
        // updated the row heights.
        DispatcherQueue.TryEnqueue(() => SafeTry(TrySyncPanelAndBuffer));
    }

    // Populates the ray-trace parameter bar from the pass state. The sync flag keeps the
    // control change handlers from writing back (and resetting the frame counter) while
    // the controls are being initialized.
    private void SyncSceneParams()
    {
        if (ActiveSession is not { } pass) return;
        _syncingRayTraceParams = true;
        try
        {
            RayTraceParamBar.Visibility = Visibility.Visible;
            if (!ReferenceEquals(ModelSelector.ItemsSource, pass.Scenes)) ModelSelector.ItemsSource = pass.Scenes;
            ModelSelector.SelectedIndex = pass.SceneIndex;
            if (_activePass is RayTracePass trace)
            {
                DenoiserSelector.SelectedIndex = (int)trace.DenoiserMode;
                MaxBouncesBox.Value = trace.MaxBounces;
                SamplesBox.Value = trace.Samples;
            }
            DenoiserSelector.IsEnabled = _activePass is RayTracePass;
            MaxBouncesBox.IsEnabled = _activePass is RayTracePass;
            SamplesBox.IsEnabled = _activePass is RayTracePass;
            _settings.SunAngularDiameterBox.IsEnabled = _activePass is RayTracePass;
            _settings.ReconstructionSelector.SelectedIndex = pass.ReconstructionMode switch
            {
                ReconstructionMode.Fsr => 1, ReconstructionMode.XeSS => 2, ReconstructionMode.Dlss => 3, ReconstructionMode.DlssRayReconstruction => 4, _ => 0
            };
            _settings.RenderScaleSlider.Value = pass.RenderScalePercent;
            _settings.CameraSpeedBox.Value = pass.Camera.Speed;
            _settings.EnvironmentBox.Value = pass.EnvironmentIntensity;
            _settings.ExposureBox.Value = pass.Exposure;
            _settings.SunToggle.IsOn = pass.Sun.Enabled;
            _settings.SunAzimuthBox.Value = pass.Sun.Azimuth;
            _settings.SunElevationBox.Value = pass.Sun.Elevation;
            _settings.SunIntensityBox.Value = pass.Sun.Intensity;
            _settings.SunAngularDiameterBox.Value = pass.Sun.AngularDiameter;
            _settings.ModelLightingOnlyToggle.IsOn = !pass.ExternalLightingEnabled;
            _lastSceneRevision = pass.Snapshot.SceneRevision;
        }
        finally
        {
            _syncingRayTraceParams = false;
        }
    }

    private void OnReconstructionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingRayTraceParams || ActiveSession is not { } pass) return;
        pass.ReconstructionMode = _settings.ReconstructionSelector.SelectedIndex switch
        {
            1 => ReconstructionMode.Fsr, 2 => ReconstructionMode.XeSS, 3 => ReconstructionMode.Dlss, 4 => ReconstructionMode.DlssRayReconstruction, _ => ReconstructionMode.Off
        };
        _settings.RenderScaleSlider.IsEnabled = pass.ReconstructionMode != ReconstructionMode.Off;
        _settings.ReconstructionStatusText.Text = "正在应用超分设置；首次启用需要初始化 SDK。";
    }

    private void ApplySunSettings()
    {
        if (_syncingRayTraceParams || ActiveSession is not { } pass) return;
        double azimuth = _settings.SunAzimuthBox.Value, elevation = _settings.SunElevationBox.Value, intensity = _settings.SunIntensityBox.Value;
        double diameter = _settings.SunAngularDiameterBox.Value;
        if (!double.IsFinite(azimuth) || !double.IsFinite(elevation) || !double.IsFinite(intensity) || !double.IsFinite(diameter)) return;
        pass.Sun = new(_settings.SunToggle.IsOn, (float)azimuth, (float)elevation, (float)intensity, (float)diameter);
    }

    private void OnRenderScaleChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingRayTraceParams || double.IsNaN(e.NewValue)) return;
        _pendingRenderScale = (int)Math.Round(e.NewValue);
        _renderScaleTimer.Stop();
        _renderScaleTimer.Start();
    }

    private void RefreshReconstructionUi()
    {
        if (ActiveSession is { } selected && (ModelSelector.SelectedIndex != selected.SceneIndex ||
            !ReferenceEquals(ModelSelector.ItemsSource, selected.Scenes) || _lastSceneRevision != selected.Snapshot.SceneRevision))
            SyncSceneParams();
        if (ActiveSession is not { } pass || pass.ReconstructionStatus is not ReconstructionStatus status ||
            ReferenceEquals(_lastReconstructionStatus, status)) return;
        _lastReconstructionStatus = status;
        _settings.ReconstructionSelector.IsEnabled = true;
        ((ComboBoxItem)_settings.ReconstructionSelector.Items[1]).IsEnabled = status.Supports(ReconstructionMode.Fsr);
        ((ComboBoxItem)_settings.ReconstructionSelector.Items[2]).IsEnabled = status.Supports(ReconstructionMode.XeSS);
        ((ComboBoxItem)_settings.ReconstructionSelector.Items[3]).IsEnabled = status.Supports(ReconstructionMode.Dlss);
        ((ComboBoxItem)_settings.ReconstructionSelector.Items[4]).IsEnabled = _activePass is RayTracePass && status.Supports(ReconstructionMode.DlssRayReconstruction);
        DenoiserSelector.IsEnabled = _activePass is RayTracePass && status.Active != ReconstructionMode.DlssRayReconstruction;
        ((ComboBoxItem)DenoiserSelector.Items[(int)RayTraceDenoiserMode.NrdRelax]).IsEnabled = status.NrdAvailable;
        ((ComboBoxItem)DenoiserSelector.Items[(int)RayTraceDenoiserMode.NrdReblur]).IsEnabled = status.NrdAvailable;
        ((ComboBoxItem)DenoiserSelector.Items[(int)RayTraceDenoiserMode.Optix]).IsEnabled = status.OptixAvailable && _activePass is RayTracePass trace && trace.SupportsOptix;
        _settings.RenderScaleSlider.IsEnabled = pass.ReconstructionMode != ReconstructionMode.Off;
        _settings.ReconstructionStatusText.Text = status.Message;
    }

    private void OnDenoiserSelected(object sender, Microsoft.UI.Xaml.Controls.SelectionChangedEventArgs e)
    {
        if (_syncingRayTraceParams || _activePass is not RayTracePass pass) return;

        pass.DenoiserMode = (RayTraceDenoiserMode)DenoiserSelector.SelectedIndex;
    }

    private void OnMaxBouncesChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_syncingRayTraceParams || _activePass is not RayTracePass pass || double.IsNaN(args.NewValue)) return;

        pass.MaxBounces = (int)Math.Round(args.NewValue);
    }

    private void OnSamplesChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_syncingRayTraceParams || _activePass is not RayTracePass pass || double.IsNaN(args.NewValue)) return;

        pass.Samples = (int)Math.Round(args.NewValue);
    }

    private static int FindShaderIndex(string? shaderId)
    {
        if (shaderId is not null)
        {
            var catalog = ShaderFactory.Catalog;
            for (int i = 0; i < catalog.Count; i++)
                if (catalog[i].Id == shaderId) return i;
        }
        return 0;
    }

    // Pushes the persisted values into the controls; the regular change handlers then
    // forward them to the active pass, so no manual pass sync is needed here.
    private void ApplyPersistedSettings()
    {
        if (_savedSettings is not { } s) return;

        var sceneSelection = AppSettingsStore.SceneSelection(s);
        bool migrateDefault = sceneSelection.UseKitchenDefaults;
        RestoreSelection(ModelSelector, sceneSelection.Index);
        // 旧设置中的自实现 RELAX(2) 和 NRD(3) 均迁移到官方 NRD；保留已保存的关闭/时间累积。
        RestoreSelection(DenoiserSelector, AppSettingsStore.DenoiserSelection(s));
        RestoreSelection(_settings.ReconstructionSelector, s.ReconstructionMode);
        if (s.RenderScalePercent is int scale &&
            scale >= _settings.RenderScaleSlider.Minimum && scale <= _settings.RenderScaleSlider.Maximum)
            _settings.RenderScaleSlider.Value = scale;
        RestoreNumber(SamplesBox, s.Samples);
        RestoreNumber(MaxBouncesBox, s.MaxBounces);
        RestoreNumber(_settings.CameraSpeedBox, s.CameraSpeed);
        RestoreNumber(_settings.EnvironmentBox, migrateDefault ? 1 : s.EnvironmentIntensity);
        RestoreNumber(_settings.ExposureBox, migrateDefault ? 1.3 : s.Exposure);
        RestoreNumber(_settings.SunAzimuthBox, s.SunAzimuth);
        RestoreNumber(_settings.SunElevationBox, s.SunElevation);
        RestoreNumber(_settings.SunIntensityBox, s.SunIntensity);
        RestoreNumber(_settings.SunAngularDiameterBox, s.SunAngularDiameter);
        if (s.SunEnabled is { } sun) _settings.SunToggle.IsOn = sun;
        if (migrateDefault) _settings.ModelLightingOnlyToggle.IsOn = false;
        else if (s.ModelLightingOnly is { } modelLightingOnly) _settings.ModelLightingOnlyToggle.IsOn = modelLightingOnly;
        if (s.HdrEnabled is { } hdr)
        {
            _hdrAutoEnabled = true; // suppress first-detection auto-enable so the saved choice wins
            HdrToggle.IsOn = hdr;
        }
        if (s.ShowDiagnostics is { } diagnostics) _settings.DiagnosticsToggle.IsOn = diagnostics;
        RestoreSelection(CameraModeSelector, s.CameraMode);
    }

    private static void RestoreSelection(ComboBox selector, int? index)
    {
        // 导入场景不跨会话保留；.NET 10 中的整数边界检查不分配临时集合。
        if (index is int value && (uint)value < (uint)selector.Items.Count)
            selector.SelectedIndex = value;
    }

    private static void RestoreNumber(NumberBox control, double? value)
    {
        if (value is double number && double.IsFinite(number) && number >= control.Minimum && number <= control.Maximum)
            control.Value = number;
    }

    private static double? CaptureNumber(NumberBox control)
    {
        double value = control.Value;
        return double.IsFinite(value) && value >= control.Minimum && value <= control.Maximum ? value : null;
    }

    private int? CaptureSceneIndex()
    {
        int index = ModelSelector.SelectedIndex;
        // 未保存导入文件路径，不能把仅在当前会话有效的场景索引写入下次启动的设置。
        return index >= 0 && index < SceneCatalog.Packaged.Count ? index : null;
    }

    private void WireSettingsPersistence()
    {
        _settingsSaveTimer.Tick += (_, _) => { _settingsSaveTimer.Stop(); SaveSettingsNow(); };

        ShaderSelector.SelectionChanged += (_, _) => QueueSettingsSave();
        ModelSelector.SelectionChanged += (_, _) => QueueSettingsSave();
        DenoiserSelector.SelectionChanged += (_, _) => QueueSettingsSave();
        CameraModeSelector.SelectionChanged += (_, _) => QueueSettingsSave();
        _settings.ReconstructionSelector.SelectionChanged += (_, _) => QueueSettingsSave();
        _settings.RenderScaleSlider.ValueChanged += (_, _) => QueueSettingsSave();
        SamplesBox.ValueChanged += (_, _) => QueueSettingsSave();
        MaxBouncesBox.ValueChanged += (_, _) => QueueSettingsSave();
        _settings.CameraSpeedBox.ValueChanged += (_, _) => QueueSettingsSave();
        _settings.EnvironmentBox.ValueChanged += (_, _) => QueueSettingsSave();
        _settings.ExposureBox.ValueChanged += (_, _) => QueueSettingsSave();
        _settings.SunAzimuthBox.ValueChanged += (_, _) => QueueSettingsSave();
        _settings.SunElevationBox.ValueChanged += (_, _) => QueueSettingsSave();
        _settings.SunIntensityBox.ValueChanged += (_, _) => QueueSettingsSave();
        _settings.SunAngularDiameterBox.ValueChanged += (_, _) => QueueSettingsSave();
        _settings.SunToggle.Toggled += (_, _) => QueueSettingsSave();
        _settings.ModelLightingOnlyToggle.Toggled += (_, _) => QueueSettingsSave();
        HdrToggle.Toggled += (_, _) => QueueSettingsSave();
        _settings.DiagnosticsToggle.Toggled += (_, _) => QueueSettingsSave();
    }

    private void QueueSettingsSave()
    {
        _settingsSaveTimer.Stop();
        _settingsSaveTimer.Start();
    }

    private AppSettings CaptureSettings() => new()
    {
        ShaderId = (ShaderSelector.SelectedItem as ShaderAuthoringInfo)?.Id,
        SceneIndex = CaptureSceneIndex(),
        SceneCatalogVersion = 2,
        DenoiserMode = DenoiserSelector.SelectedIndex,
        DenoiserCatalogVersion = 1,
        ReconstructionMode = _settings.ReconstructionSelector.SelectedIndex,
        RenderScalePercent = (int)Math.Round(_settings.RenderScaleSlider.Value),
        Samples = CaptureNumber(SamplesBox),
        MaxBounces = CaptureNumber(MaxBouncesBox),
        CameraSpeed = CaptureNumber(_settings.CameraSpeedBox),
        EnvironmentIntensity = CaptureNumber(_settings.EnvironmentBox),
        Exposure = CaptureNumber(_settings.ExposureBox),
        SunEnabled = _settings.SunToggle.IsOn,
        SunAzimuth = CaptureNumber(_settings.SunAzimuthBox),
        SunElevation = CaptureNumber(_settings.SunElevationBox),
        SunIntensity = CaptureNumber(_settings.SunIntensityBox),
        SunAngularDiameter = CaptureNumber(_settings.SunAngularDiameterBox),
        ModelLightingOnly = _settings.ModelLightingOnlyToggle.IsOn,
        HdrEnabled = HdrToggle.IsOn,
        ShowDiagnostics = _settings.DiagnosticsToggle.IsOn,
        CameraMode = CameraModeSelector.SelectedIndex,
    };

    private void SaveSettingsNow() => AppSettingsStore.Save(CaptureSettings());

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (ActiveSession is not { } pass || _dragPointer != e.Pointer.PointerId) return;
        var point = e.GetCurrentPoint(_shaderPanel);
        float dx = (float)((point.Position.X - _previousPointer.X) / Math.Max(1, _shaderPanel.ActualWidth));
        float dy = (float)((point.Position.Y - _previousPointer.Y) / Math.Max(1, _shaderPanel.ActualHeight));
        _previousPointer = point.Position;
        if (_panDrag) pass.Camera.Pan(dx * (float)(_shaderPanel.ActualWidth / Math.Max(1, _shaderPanel.ActualHeight)), dy);
        else if (pass.Camera.Mode == CameraMode.Fly) pass.Camera.Rotate(-dx * MathF.Tau, dy * 2.4f);
        else pass.Camera.Rotate(dx * MathF.Tau, -dy * 2.4f);
        e.Handled = true;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (ActiveSession is not { } pass) return;
        ViewportFocus.Focus(FocusState.Pointer);
        var point = e.GetCurrentPoint(_shaderPanel);
        bool rotate = pass.Camera.Mode == CameraMode.Orbit ? point.Properties.IsLeftButtonPressed : point.Properties.IsRightButtonPressed;
        if ((!rotate && !point.Properties.IsMiddleButtonPressed) || _dragPointer != null) return;
        _previousPointer = point.Position; _panDrag = point.Properties.IsMiddleButtonPressed;
        if (_shaderPanel.CapturePointer(e.Pointer)) _dragPointer = e.Pointer.PointerId;
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragPointer != e.Pointer.PointerId) return;
        _dragPointer = null; _shaderPanel.ReleasePointerCapture(e.Pointer);
    }
    private static CameraMovement MovementKey(VirtualKey key) => key switch
    {
        VirtualKey.W => CameraMovement.Forward, VirtualKey.S => CameraMovement.Backward,
        VirtualKey.A => CameraMovement.Left, VirtualKey.D => CameraMovement.Right,
        VirtualKey.E => CameraMovement.Up, VirtualKey.Q => CameraMovement.Down,
        VirtualKey.Shift => CameraMovement.Fast, _ => CameraMovement.None
    };
    private void OnCameraKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (ActiveSession is not { } pass) return;
        if (e.Key == VirtualKey.R) { pass.ResetCamera(); _movement = 0; e.Handled = true; return; }
        if (e.Key == VirtualKey.Escape) { ClearCameraInput(); e.Handled = true; return; }
        if (pass.Camera.Mode != CameraMode.Fly) return;
        CameraMovement key = MovementKey(e.Key); if (key == 0) return;
        _movement |= key; pass.Camera.SetMovement(_movement); e.Handled = true;
    }
    private void OnCameraKeyUp(object sender, KeyRoutedEventArgs e)
    {
        CameraMovement key = MovementKey(e.Key); if (key == 0) return;
        _movement &= ~key; if (ActiveSession is { } pass) pass.Camera.SetMovement(_movement); e.Handled = true;
    }
    private void OnViewportLostFocus(object sender, RoutedEventArgs e) => ClearCameraInput();
    private void ClearCameraInput()
    {
        _movement = 0; _dragPointer = null;
        if (ActiveSession is { } pass) pass.Camera.SetMovement(0);
        _shaderPanel?.ReleasePointerCaptures();
    }
    private void OnCameraModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ActiveSession is not { } pass) return;
        ClearCameraInput(); pass.Camera.Mode = CameraModeSelector.SelectedIndex == 1 ? CameraMode.Fly : CameraMode.Orbit;
        NavigationHint.Text = pass.Camera.Mode == CameraMode.Fly ? "点击视口后 WASD 移动 · Q/E 升降 · 右键观察 · Shift 加速 · 滚轮调速 · R 重置" :
            "左键旋转 · 中键平移 · 滚轮缩放 · 拖入 glTF / GLB 打开";
        ViewportFocus.Focus(FocusState.Programmatic);
    }
    private void OnResetCamera(object sender, RoutedEventArgs e) { ClearCameraInput(); if (ActiveSession is { } pass) pass.ResetCamera(); }
    private async void OnOpenModel(object sender, RoutedEventArgs e) => await PickModelAsync();
    private async void OnOpenModelShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e) { e.Handled = true; await PickModelAsync(); }
    private async Task PickModelAsync()
    {
        try
        {
            ClearCameraInput();
            var picker = new FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            picker.FileTypeFilter.Add(".gltf"); picker.FileTypeFilter.Add(".glb");
            StorageFile? file = await picker.PickSingleFileAsync();
            if (file != null) await LoadModelAsync(file.Path);
        }
        catch (Exception error) { SceneLoadStatus.Visibility = Visibility.Visible; SceneLoadStatus.Text = error.Message; }
    }
    private async Task LoadModelAsync(string path)
    {
        if (ActiveSession is not { } pass) return;
        _loadCancellation?.Cancel();
        using var cancellation = new CancellationTokenSource(); _loadCancellation = cancellation;
        ClearCameraInput(); CancelLoadButton.Visibility = Visibility.Visible; SceneLoadStatus.Visibility = Visibility.Visible;
        SceneLoadStatus.Text = $"正在解析模型、解码贴图并上传 GPU：{System.IO.Path.GetFileName(path)}";
        try
        {
            var document = await pass.ImportAsync(path, cancellation.Token);
            if (_disposed || !ReferenceEquals(_loadCancellation, cancellation)) return;
            SyncSceneParams();
            var scene = document.Scenes[document.DefaultScene];
            SceneLoadStatus.Text = $"{System.IO.Path.GetFileName(path)} · {scene.Instances.Length} 实例 · {scene.Materials.Length - 1} 材质 · {scene.Textures.Length} 贴图 · {scene.Lights.Length} 灯光" +
                (scene.Warnings.Length > 0 ? "\n" + string.Join("\n", scene.Warnings) : "");
        }
        catch (OperationCanceledException) { if (!_disposed && ReferenceEquals(_loadCancellation, cancellation)) SceneLoadStatus.Text = "已取消加载。"; }
        catch (Exception error) { if (!_disposed && ReferenceEquals(_loadCancellation, cancellation)) SceneLoadStatus.Text = "加载失败：" + error.Message; }
        finally { if (ReferenceEquals(_loadCancellation, cancellation)) { _loadCancellation = null; if (!_disposed) CancelLoadButton.Visibility = Visibility.Collapsed; } }
    }
    private void OnCancelLoad(object sender, RoutedEventArgs e) => _loadCancellation?.Cancel();
    private void OnSceneDragOver(object sender, DragEventArgs e)
    { if (e.DataView.Contains(StandardDataFormats.StorageItems)) e.AcceptedOperation = DataPackageOperation.Copy; }
    private async void OnSceneDrop(object sender, DragEventArgs e)
    {
        try
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            var items = await e.DataView.GetStorageItemsAsync();
            foreach (var item in items) if (item is StorageFile file) { await LoadModelAsync(file.Path); break; }
        }
        catch (Exception error) { if (!_disposed) SceneLoadStatus.Text = error.Message; }
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_activePass is not null)
        {
            var pointerPoint = e.GetCurrentPoint(_shaderPanel);
            float delta = (float)pointerPoint.Properties.MouseWheelDelta / 120.0f;
            _activePass.SetZoom(delta);
        }
    }

    private void OnShaderPanelSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_activePass is null) return;

        var size = new RenderSize((int)e.NewSize.Width, (int)e.NewSize.Height);
        _activePass.OnResize(size);
    }

    // Re-evaluates HDR whenever the display configuration changes (HDR toggle in
    // Windows settings, monitor switch, ...).
    private void OnHdrStateChanged(object? sender, HdrDisplayInfo info)
    {
        UpdateHdrUi();
    }

    private void OnOutputCapabilitiesChanged(object? sender, EventArgs e)
    {
        UpdateHdrUi();
    }

    private void OnHdrToggled(object sender, RoutedEventArgs e)
    {
        ApplyHdrMode();
    }

    private void OnRootGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        SafeTry(() => TrySyncPanelAndBuffer());
    }

    // Fires on DPI/monitor changes (moving across monitors with different scaling):
    // re-derive the physical buffer size and re-evaluate the HDR state of the new display.
    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        SafeTry(() =>
        {
            TrySyncPanelAndBuffer();
            UpdateWindowBoundsAndRecheckOutput();
        });
    }

    // Fires on window position/size changes: keep the current-output HDR state accurate.
    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        SafeTry(() =>
        {
            if (args.DidPositionChange || args.DidSizeChange)
            {
                UpdateWindowBoundsAndRecheckOutput();
            }

            if (args.DidSizeChange)
            {
                TrySyncPanelAndBuffer();
            }
        });
    }

    // Event handlers must never break the event chain on a single exception.
    private void SafeTry(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            Debug.WriteLine($"[HDR] UI handler failed: {e.Message}");
        }
    }

    // Merges the WinRT display detection and the DXGI hardware query into a single
    // effective HDR capability snapshot.
    private HdrDisplayInfo GetEffectiveHdrInfo()
    {
        HdrDisplayInfo info = _hdrTracker?.Current ?? HdrDisplayInfoTracker.Unsupported;

        return new HdrDisplayInfo(
            Kind: info.Kind,
            IsSupported: info.IsSupported || _shaderPanel.IsCurrentOutputHdrCapable,
            MaxLuminanceInNits: info.MaxLuminanceInNits > 0 ? info.MaxLuminanceInNits : _shaderPanel.CurrentOutputMaxLuminanceInNits,
            MinLuminanceInNits: info.MinLuminanceInNits,
            SdrWhiteLevelInNits: info.SdrWhiteLevelInNits);
    }

    // Refreshes the toolbar state and applies the HDR mode.
    private void UpdateHdrUi()
    {
        if (_shaderPanel is null) return;

        HdrDisplayInfo effective = GetEffectiveHdrInfo();

        HdrStatusText.Text = effective.StatusText;
        HdrToggle.IsEnabled = effective.IsSupported;

        // Auto-enable HDR the first time it becomes available; the user can still
        // toggle it afterwards.
        if (effective.IsSupported && !_hdrAutoEnabled)
        {
            _hdrAutoEnabled = true;
            HdrToggle.IsOn = true;
        }

        ApplyHdrMode();
    }

    // Applies the current toggle + detection state to the rendering pipeline.
    private void ApplyHdrMode()
    {
        if (_shaderPanel is null) return;

        HdrDisplayInfo effective = GetEffectiveHdrInfo();
        bool enabled = HdrToggle.IsOn && effective.IsSupported;

        _shaderPanel.SetHdrParameters(
            effective.SdrWhiteLevelInNits > 0 ? effective.SdrWhiteLevelInNits : 200,
            effective.MaxLuminanceInNits > 0 ? effective.MaxLuminanceInNits : 1000);

        _shaderPanel.IsHdrEnabled = enabled;
    }

    // SwapChainPanel displays swapchain buffer pixels as DIPs (WinUI bug #8219): the panel
    // host is sized to the physical pixel size (1 buffer px = 1 px, no crop), and the panel
    // is counter-scaled by 1/DpiScale so it fits its layout slot again.
    private void TrySyncPanelAndBuffer()
    {
        SafeTry(() =>
        {
            if (RootGrid.ActualWidth <= 0 || RootGrid.ActualHeight <= 0)
            {
                return;
            }

            double dpiScale = DpiScale;
            double contentWidth = ViewportFocus.ActualWidth;
            double contentHeight = Math.Max(1, ViewportFocus.ActualHeight);

            double w = Math.Round(contentWidth * dpiScale);
            double h = Math.Round(contentHeight * dpiScale);
            if (w <= 0 || h <= 0)
            {
                return;
            }

            bool dirty = double.IsNaN(PanelHost.Width) || double.IsNaN(PanelHost.Height)
                || Math.Abs(PanelHost.Width - w) > 0.5 || Math.Abs(PanelHost.Height - h) > 0.5;

            if (dirty)
            {
                PanelHost.Width = w;
                PanelHost.Height = h;
            }

            if (double.IsNaN(_shaderPanel.Width) || Math.Abs(_shaderPanel.Width - w) > 0.5)
            {
                _shaderPanel.Width = w;
            }

            if (double.IsNaN(_shaderPanel.Height) || Math.Abs(_shaderPanel.Height - h) > 0.5)
            {
                _shaderPanel.Height = h;
            }

            _shaderPanel.SetDpiScale(dpiScale);
            _shaderPanel.QueueResize(w, h);

            _layoutInitialized = true;
        });
    }

    private void OnOpenSettings(object sender, RoutedEventArgs e) => _settings.Activate();
    private void OnSettingsShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        _settings.Activate(); e.Handled = true;
    }

    private void OnToggleFullscreen(object sender, RoutedEventArgs e) => ToggleFullscreen();
    private void OnFullscreenShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        ToggleFullscreen(); e.Handled = true;
    }

    private void ToggleFullscreen()
    {
        bool enteringFullscreen = AppWindow.Presenter.Kind != AppWindowPresenterKind.FullScreen;
        AppWindow.SetPresenter(enteringFullscreen ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Overlapped);
        FullscreenButton.Content = enteringFullscreen ? "退出全屏" : "全屏";
    }

    // Keeps the current-output HDR state in sync with the window position (multi-monitor).
    private void UpdateWindowBoundsAndRecheckOutput()
    {
        SafeTry(() =>
        {
            if (!_layoutInitialized) return;

            PointInt32 position = AppWindow.Position;
            SizeInt32 size = AppWindow.Size;

            if (size.Width > 0 && size.Height > 0)
            {
                _shaderPanel.SetWindowBounds(new RectInt32(position.X, position.Y, size.Width, size.Height));
            }

            _shaderPanel.RecheckOutput();
        });
    }

    private void OnRenderingFailed(object? sender, Exception e)
    {
        // Do NOT clear the shader runner: the render loop is resilient to transient
        // errors (resizes, presents), so a single failure must not stop rendering.
        Debug.WriteLine($"Rendering failed: {e}");
        _settings.ErrorText.Text = e.ToString();
        _settings.Activate();
    }

    private void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _recheckTimer.Stop();
        _loadCancellation?.Cancel(); ClearCameraInput();
        _renderScaleTimer.Stop();
        _settings.AllowClose = true;
        _settings.Close();
        _hdrTracker?.Dispose();

        if (RootGrid.XamlRoot is XamlRoot xamlRoot)
        {
            xamlRoot.Changed -= OnXamlRootChanged;
        }

        AppWindow.Changed -= OnAppWindowChanged;

        // Pass resources and the root device are released after the render thread
        // has exited and the GPU is idle.
        _shaderPanel.Dispose(() =>
        {
            _factory.Dispose();
            _device.Dispose();
        });

        _stopwatch.Stop();
    }
}
