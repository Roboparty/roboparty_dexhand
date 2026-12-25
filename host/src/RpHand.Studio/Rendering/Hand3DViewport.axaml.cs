using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using RpHand.Core.Constants;
using RpHand.Core.Models;
using RpHand.Core.Services;

namespace RpHand.Studio.Rendering;

/// <summary>
/// Studio 3D hand viewport container hosting the modern OpenGL ES 3.0 / Core 3.3 canvas
/// with automatic 2D Skia fallback, floating view-preset toolbar, and live joint telemetry HUD.
/// </summary>
public partial class Hand3DViewport : UserControl
{
    private const double HudRefreshIntervalSec = 0.066;

    private readonly Dictionary<(string ModelKey, string Direction), UrdfModel> _modelCache = new();
    private readonly double[] _lastAngles = new double[HandConstants.NumAxes];
    private readonly int[] _lastPositions = new int[HandConstants.NumAxes];
    private readonly bool[] _lastStalled = new bool[HandConstants.NumAxes];

    private UrdfModel? _currentModel;
    private HandSnapshot? _lastSnapshot;
    private string _currentModelKey = "DH116S";
    private string _currentDirection = "Right";
    private string _currentTheme = "modern_blue";

    private int? _hoveredAxis;
    private int? _externalHoveredAxis;
    private int? _draggingAxis;
    private bool _usingFallback;
    private long _lastHudTick;
    private DispatcherTimer? _glWatchdog;

    public event EventHandler<(int AxisIdx, int TargetPos)>? AxisDragged;
    public event EventHandler<int?>? AxisHovered;

    public UrdfModel? CurrentModel => _currentModel;
    public bool IsGlReady => GlCanvas.IsGlReady;
    public bool IsUsingFallback => _usingFallback;
    public string GlDiagnostics =>
        $"GlReady={GlCanvas.IsGlReady}, Fallback={_usingFallback}, Ver={GlCanvas.GlVersionInfo}, Frames={GlCanvas.RenderFrameCount}, Err={GlCanvas.LastGlError}";
    internal GlHandControl GlCanvasControl => GlCanvas;
    internal SkiaHandFallbackControl FallbackCanvasControl => FallbackCanvas;
    internal string CurrentAngleHudText => AngleHudText.Text ?? string.Empty;
    internal string CurrentActiveAxisText => ActiveAxisText.Text ?? string.Empty;

    public Hand3DViewport()
    {
        InitializeComponent();

        // Wire OpenGL canvas events
        GlCanvas.AxisDragged += OnCanvasAxisDragged;
        GlCanvas.AxisHovered += OnCanvasAxisHovered;
        GlCanvas.DraggingAxisChanged += OnCanvasDraggingAxisChanged;
        GlCanvas.FpsUpdated += OnCanvasFpsUpdated;
        GlCanvas.GlInitialized += OnGlInitialized;
        GlCanvas.GlInitFailed += OnGlInitFailed;

        // Wire 2D Skia fallback events
        FallbackCanvas.AxisDragged += OnCanvasAxisDragged;
        FallbackCanvas.AxisHovered += OnCanvasAxisHovered;
        FallbackCanvas.DraggingAxisChanged += OnCanvasDraggingAxisChanged;

        // Attempt to load default DH116S Right URDF model (non-fatal if assets absent in design mode)
        try
        {
            var initial = GetOrLoadModel("DH116S", "Right");
            SetModel(initial);
        }
        catch
        {
            // Keep clean empty viewport until SetModel / SetDirection is called
        }

        ApplyThemeVisuals(_currentTheme);
        Retranslate();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
        StartGlInitWatchdog();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        StopGlInitWatchdog();
        base.OnDetachedFromVisualTree(e);
    }

    public void SetModel(UrdfModel? model)
    {
        _currentModel = model;
        if (model is not null)
        {
            _currentModelKey = string.IsNullOrWhiteSpace(model.ModelKey) ? "DH116S" : model.ModelKey;
            _currentDirection = NormalizeDirection(model.Direction);
            _modelCache[(_currentModelKey, _currentDirection)] = model;
        }

        GlCanvas.SetModel(model);
        FallbackCanvas.SetModel(model);
        RefreshModelTitle();
    }

    public void SetDirection(string direction)
    {
        string normDir = NormalizeDirection(direction);
        if (_currentModel is not null &&
            string.Equals(_currentModel.Direction, normDir, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_currentModel.ModelKey, _currentModelKey, StringComparison.OrdinalIgnoreCase))
        {
            RefreshModelTitle();
            return;
        }

        _currentDirection = normDir;
        FallbackCanvas.SetDirection(normDir);

        try
        {
            var loaded = GetOrLoadModel("DH116S", normDir);
            SetModel(loaded);
        }
        catch
        {
            RefreshModelTitle();
        }
    }

    public void UpdateState(HandSnapshot snap)
    {
        _lastSnapshot = snap;
        for (int i = 0; i < HandConstants.NumAxes; i++)
        {
            _lastAngles[i] = i < snap.Angles.Length ? snap.Angles[i] : 0.0;
            _lastPositions[i] = i < snap.Positions.Length ? snap.Positions[i] : 0;
            _lastStalled[i] = i < snap.Stalled.Length && snap.Stalled[i];
        }

        if (_usingFallback)
            FallbackCanvas.UpdateState(snap);
        else
            GlCanvas.UpdateState(snap);

        long now = Stopwatch.GetTimestamp();
        if (!snap.Connected || _lastHudTick == 0 ||
            (now - _lastHudTick) / (double)Stopwatch.Frequency >= HudRefreshIntervalSec)
        {
            _lastHudTick = snap.Connected ? now : 0;
            RefreshTelemetryHud();
        }
    }

    public void SetHoveredAxis(int? axisIdx)
    {
        _externalHoveredAxis = axisIdx is >= 0 and < HandConstants.NumAxes ? axisIdx : null;
        GlCanvas.SetHoveredAxis(_externalHoveredAxis);
        FallbackCanvas.SetHoveredAxis(_externalHoveredAxis);
        RefreshActiveAxisBadge();
    }

    public void SetTheme(string themeKey)
    {
        string norm = (themeKey ?? "modern_blue").Trim().ToLowerInvariant();
        if (norm is not ("modern_light" or "modern_dark"))
            norm = "modern_blue";

        _currentTheme = norm;
        GlCanvas.SetTheme(norm);
        FallbackCanvas.SetTheme(norm);
        ApplyThemeVisuals(norm);
    }

    public void SetViewPreset(string preset)
    {
        GlCanvas.SetViewPreset(preset);
    }

    public void Retranslate()
    {
        var loc = LocalizationService.Instance;
        BtnFront.Content = loc.Tr("v3d.front");
        BtnBack.Content = loc.Tr("v3d.back");
        BtnSide.Content = loc.Tr("v3d.side");
        BtnTop.Content = string.Equals(loc.CurrentLanguage, "en", StringComparison.OrdinalIgnoreCase) ? "Top" : "顶视";
        BtnReset.Content = loc.Tr("v3d.reset");
        BtnGrid.Content = loc.Tr("v3d.grid");
        HintText.Text = loc.Tr("v3d.hint");

        RefreshModelTitle();
        RefreshActiveAxisBadge();
        FallbackCanvas.Retranslate();
    }

    // ------------------------------------------------------------------
    // Internal Helpers & Fallback Watchdog
    // ------------------------------------------------------------------

    private UrdfModel GetOrLoadModel(string modelKey, string normDir)
    {
        var key = (string.IsNullOrWhiteSpace(modelKey) ? "DH116S" : modelKey, normDir);
        if (!_modelCache.TryGetValue(key, out var cached))
        {
            cached = ResourceLoader.LoadUrdfModel(key.Item1, key.Item2);
            _modelCache[key] = cached;
        }
        return cached;
    }

    private static string NormalizeDirection(string? direction) =>
        string.Equals((direction ?? string.Empty).Trim(), "left", StringComparison.OrdinalIgnoreCase)
            ? "Left"
            : "Right";

    private void StartGlInitWatchdog()
    {
        if (GlCanvas.IsGlReady || _usingFallback)
            return;

        StopGlInitWatchdog();
        _glWatchdog = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1800) };
        _glWatchdog.Tick += (_, _) =>
        {
            StopGlInitWatchdog();
            if (!GlCanvas.IsGlReady && !_usingFallback)
                ActivateFallback("No OpenGL context");
        };
        _glWatchdog.Start();
    }

    private void StopGlInitWatchdog()
    {
        if (_glWatchdog is not null)
        {
            _glWatchdog.Stop();
            _glWatchdog = null;
        }
    }

    private void ActivateFallback(string reason)
    {
        StopGlInitWatchdog();
        _usingFallback = true;
        GlCanvas.IsVisible = false;
        FallbackCanvas.SetFallbackReason(reason);
        FallbackCanvas.SetModel(_currentModel);
        FallbackCanvas.SetDirection(_currentDirection);
        FallbackCanvas.SetTheme(_currentTheme);
        FallbackCanvas.SetShowGrid(BtnGrid.IsChecked ?? true);
        if (_lastSnapshot is not null)
            FallbackCanvas.UpdateState(_lastSnapshot);
        FallbackCanvas.IsVisible = true;
        FpsText.Text = "2D";
    }

    private void OnGlInitialized(object? sender, EventArgs e)
    {
        StopGlInitWatchdog();
        _usingFallback = false;
        FallbackCanvas.IsVisible = false;
        GlCanvas.IsVisible = true;
    }

    private void OnGlInitFailed(object? sender, string reason)
    {
        ActivateFallback(reason);
    }

    private void OnCanvasAxisDragged(object? sender, (int AxisIdx, int TargetPos) e)
    {
        AxisDragged?.Invoke(this, e);
    }

    private void OnCanvasAxisHovered(object? sender, int? axisIdx)
    {
        _hoveredAxis = axisIdx;
        RefreshActiveAxisBadge();
        AxisHovered?.Invoke(this, axisIdx);
    }

    private void OnCanvasDraggingAxisChanged(object? sender, int? axisIdx)
    {
        _draggingAxis = axisIdx;
        RefreshActiveAxisBadge();
    }

    private void OnCanvasFpsUpdated(object? sender, double fps)
    {
        if (!_usingFallback)
            FpsText.Text = string.Create(CultureInfo.InvariantCulture, $"FPS: {fps:F0}");
    }

    private void OnLanguageChanged(object? sender, string lang)
    {
        Dispatcher.UIThread.Post(Retranslate);
    }

    private void OnFrontClicked(object? sender, RoutedEventArgs e) => SetViewPreset("front");
    private void OnBackClicked(object? sender, RoutedEventArgs e) => SetViewPreset("back");
    private void OnSideClicked(object? sender, RoutedEventArgs e) => SetViewPreset("side");
    private void OnTopClicked(object? sender, RoutedEventArgs e) => SetViewPreset("top");
    private void OnResetClicked(object? sender, RoutedEventArgs e) => SetViewPreset("reset");

    private void OnGridToggled(object? sender, RoutedEventArgs e)
    {
        bool show = BtnGrid.IsChecked ?? true;
        GlCanvas.SetShowGrid(show);
        FallbackCanvas.SetShowGrid(show);
    }

    private void RefreshModelTitle()
    {
        var loc = LocalizationService.Instance;
        string dirLbl = string.Equals(_currentDirection, "Left", StringComparison.OrdinalIgnoreCase)
            ? loc.Tr("hand.left")
            : loc.Tr("hand.right");
        ModelTitleText.Text = $"{_currentModelKey} · {dirLbl}";
    }

    private void RefreshTelemetryHud()
    {
        AngleHudText.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"J1:{_lastAngles[0],4:F1}°  J2:{_lastAngles[1],4:F1}°  J3:{_lastAngles[2],4:F1}°  J4:{_lastAngles[3],4:F1}°  J5:{_lastAngles[4],4:F1}°  J6:{_lastAngles[5],4:F1}°");
        RefreshActiveAxisBadge();
    }

    private void RefreshActiveAxisBadge()
    {
        int? activeAx = _draggingAxis ?? _hoveredAxis ?? _externalHoveredAxis;
        if (activeAx is not int ax || ax < 0 || ax >= HandConstants.Dh116sAxes.Count)
        {
            ActiveAxisText.IsVisible = false;
            ActiveAxisText.Text = string.Empty;
            return;
        }

        var spec = HandConstants.Dh116sAxes[ax];
        bool isEn = string.Equals(LocalizationService.Instance.CurrentLanguage, "en", StringComparison.OrdinalIgnoreCase);
        string name = isEn ? $"J{spec.AxisId} {spec.NameEn}" : $"J{spec.AxisId} {spec.NameZh}";
        bool stalled = _lastStalled[ax];
        string stallTag = stalled ? (isEn ? " [STALL]" : " [堵转]") : string.Empty;

        ActiveAxisText.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"· {name} {_lastAngles[ax]:F1}° ({_lastPositions[ax]}){stallTag}");

        bool isLight = _currentTheme == "modern_light";
        Color fg = stalled
            ? Color.FromRgb(239, 68, 68)
            : (_draggingAxis == ax
                ? (isLight ? Color.FromRgb(180, 83, 9) : Color.FromRgb(250, 204, 21))
                : (isLight ? Color.FromRgb(2, 132, 199) : Color.FromRgb(56, 189, 248)));

        ActiveAxisText.Foreground = new SolidColorBrush(fg);
        ActiveAxisText.IsVisible = true;
    }

    private void ApplyThemeVisuals(string themeKey)
    {
        bool isLight = themeKey == "modern_light";
        bool isDark = themeKey == "modern_dark";

        var cardBg = new SolidColorBrush(isLight
            ? Color.FromArgb(224, 255, 255, 255)
            : (isDark ? Color.FromArgb(204, 20, 22, 28) : Color.FromArgb(204, 15, 23, 42)));
        var cardBorder = new SolidColorBrush(isLight
            ? Color.FromArgb(160, 203, 213, 225)
            : (isDark ? Color.FromArgb(130, 63, 68, 81) : Color.FromArgb(120, 51, 65, 85)));

        var btnBg = new SolidColorBrush(isLight
            ? Color.FromRgb(241, 245, 249)
            : (isDark ? Color.FromRgb(36, 39, 48) : Color.FromRgb(30, 41, 59)));
        var btnBorder = new SolidColorBrush(isLight
            ? Color.FromRgb(203, 213, 225)
            : (isDark ? Color.FromRgb(68, 74, 88) : Color.FromRgb(51, 65, 85)));
        var btnFg = new SolidColorBrush(isLight
            ? Color.FromRgb(15, 23, 42)
            : Color.FromRgb(226, 232, 240));

        ToolbarBorder.Background = cardBg;
        ToolbarBorder.BorderBrush = cardBorder;
        HintBadgeBorder.Background = cardBg;
        HintBadgeBorder.BorderBrush = cardBorder;
        TelemetryBadgeBorder.Background = cardBg;
        TelemetryBadgeBorder.BorderBrush = cardBorder;

        ModelTitleText.Foreground = new SolidColorBrush(isLight ? Color.FromRgb(15, 23, 42) : Color.FromRgb(248, 250, 252));
        HintText.Foreground = new SolidColorBrush(isLight ? Color.FromRgb(71, 85, 105) : Color.FromRgb(148, 163, 184));
        AngleHudText.Foreground = new SolidColorBrush(isLight ? Color.FromRgb(37, 99, 235) : Color.FromRgb(147, 197, 253));
        FpsText.Foreground = new SolidColorBrush(isLight ? Color.FromRgb(5, 150, 105) : Color.FromRgb(52, 211, 153));

        foreach (Control btn in new Control[] { BtnFront, BtnBack, BtnSide, BtnTop, BtnReset, BtnGrid })
        {
            if (btn is Avalonia.Controls.Primitives.TemplatedControl tc)
            {
                tc.Background = btnBg;
                tc.BorderBrush = btnBorder;
                tc.Foreground = btnFg;
            }
        }

        RefreshActiveAxisBadge();
    }
}
