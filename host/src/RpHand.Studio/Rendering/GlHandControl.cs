using System.Diagnostics;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;
using Avalonia.Rendering;
using Avalonia.Threading;
using RpHand.Core.Constants;
using RpHand.Core.Models;
using RpHand.Core.Services;
using Silk.NET.OpenGLES;

namespace RpHand.Studio.Rendering;

/// <summary>
/// Modern programmable-pipeline OpenGL ES 3.0 / OpenGL 3.3 Core 3D hand renderer.
/// Strictly zero fixed-function calls, dynamic shader headers, deferred FBO Color-ID picking
/// with guaranteed Avalonia framebuffer restoration, and HiDPI physical-pixel scaling.
/// </summary>
public sealed class GlHandControl : OpenGlControlBase, ICustomHitTest
{
    private const double DragPixelsFullStroke = 160.0;
    private const double DragEmitIntervalSec = 0.025;
    private const int DragDeadbandCounts = 15;
    private const double HoverPickIntervalSec = 0.035;
    private const double PosePaintIntervalSec = 0.016;

    // Hierarchical studio palette matching rphand_host/widgets/hand_3d_view.py
    private static readonly Vector3 MetallicGrayRgb = new(0.898f, 0.918f, 0.929f);
    private static readonly Vector3[] ActiveDepthPalette =
    [
        new(0.360f, 0.580f, 0.860f), // Depth 1: 4 fingers + thumb J1
        new(0.200f, 0.720f, 0.620f), // Depth 2: thumb J2
        new(0.580f, 0.480f, 0.880f), // Depth 3: deeper nested active joints
        new(0.840f, 0.660f, 0.280f), // Depth 4
    ];

    private static readonly Vector3 StallTintShell = new(0.95f, 0.22f, 0.16f);
    private static readonly Vector3 StallTintPad = new(0.62f, 0.14f, 0.10f);
    private static readonly Vector3 DragTintActive = new(1.00f, 0.80f, 0.24f);
    private static readonly Vector3 DragTintMimic = new(0.98f, 0.90f, 0.56f);
    private static readonly Vector3 DragTintPad = new(0.45f, 0.36f, 0.18f);
    private static readonly Vector3 HoverTintCyan = new(0.22f, 0.78f, 1.00f);

    private static readonly Vector3 KeyLightPos = new(0.35f, -0.55f, 0.60f);
    private static readonly Vector3 RimLightPos = new(-0.45f, 0.45f, 0.30f);

    private readonly object _syncLock = new();

    // CPU mesh cache (loaded on UI/caller side, uploaded on GL thread)
    private readonly Dictionary<string, StlMesh> _cpuMeshCache = new(StringComparer.OrdinalIgnoreCase);

    // GPU-only resources (touched exclusively on GL thread)
    private GL? _gl;
    private bool _glReady;
    private bool _glFailed;
    private string _lastGlError = string.Empty;
    private int _renderFrameCount;
    private uint _meshProgram;
    private uint _pickProgram;
    private uint _unlitProgram;

    // Cached uniform locations
    private int _uMeshMvp = -1;
    private int _uMeshModel = -1;
    private int _uMeshNormalMat = -1;
    private int _uMeshCameraPos = -1;
    private int _uMeshBaseColor = -1;
    private int _uMeshTintColor = -1;
    private int _uMeshTintStrength = -1;
    private int _uMeshKeyLightPos = -1;
    private int _uMeshRimLightPos = -1;
    private int _uMeshAmbientTop = -1;
    private int _uMeshAmbientBottom = -1;

    private int _uPickMvp = -1;
    private int _uPickColor = -1;
    private int _uUnlitMvp = -1;

    private uint _bgVao;
    private uint _bgVbo;
    private uint _gridVao;
    private uint _gridVbo;
    private int _gridVertexCount;

    private uint _pickFbo;
    private uint _pickColorTex;
    private uint _pickDepthRbo;
    private int _pickFboW;
    private int _pickFboH;

    private readonly Dictionary<string, GpuMesh> _gpuMeshes = new(StringComparer.OrdinalIgnoreCase);

    // Shared model & pose state (guarded by _syncLock)
    private UrdfModel? _model;
    private bool _meshesDirty;
    private bool _themeDirty = true;
    private string _themeKey = "modern_blue";
    private bool _showGrid = true;

    private readonly int[] _positions = new int[HandConstants.NumAxes];
    private readonly double[] _anglesDeg = new double[HandConstants.NumAxes];
    private readonly bool[] _stalled = new bool[HandConstants.NumAxes];
    private readonly int[] _stallDirs = new int[HandConstants.NumAxes];

    // Preallocated render-thread scratch arrays (zero per-frame allocations)
    private readonly int[] _renderPositions = new int[HandConstants.NumAxes];
    private readonly double[] _renderAngles = new double[HandConstants.NumAxes];
    private readonly bool[] _renderStalled = new bool[HandConstants.NumAxes];

    // Camera state (Z-up, palm faces -Y, centered around z = 0.078 m)
    private double _yawDeg = 22.0;
    private double _pitchDeg = 16.0;
    private double _distance = 0.30;
    private Vector3 _target = new(0f, 0f, 0.078f);

    // Highlight & drag state
    private int? _hoverAxis;
    private int? _externalHoverAxis;
    private int? _draggingAxis;

    private enum LeftDragMode
    {
        None,
        PendingPick,
        FingerDrag,
        Orbit,
    }

    private enum ActiveMouseButton
    {
        None,
        Left,
        Pan,
    }

    private ActiveMouseButton _activeButton = ActiveMouseButton.None;
    private LeftDragMode _leftDragMode = LeftDragMode.None;
    private Point _lastPointerPos;
    private double _pendingDragDx;
    private double _pendingDragDy;

    private (double Ux, double Uy) _dragScreenDir = (0.0, 1.0);
    private double _dragVirtualPos;
    private int _dragLastCmdPos = -1;
    private long _dragLastEmitTick;
    private long _lastHoverPickTick;
    private long _lastPosePaintTick;

    // Deferred pick slot (written on UI thread, consumed on GL thread)
    private struct PendingPickRequest
    {
        public bool Active;
        public bool IsClick;
        public int RequestId;
        public int PixelX;
        public int PixelY;
    }

    private PendingPickRequest _pendingPick;
    private int _nextPickRequestId;
    private int _activeClickPickId;
    private TaskCompletionSource<int?>? _probePickTcs;
    private int _probePickId;

    // FPS tracking (GL thread)
    private int _frameCount;
    private long _fpsStartTick;

    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly Cursor ArrowCursor = new(StandardCursorType.Arrow);

    public event EventHandler<(int AxisIdx, int TargetPos)>? AxisDragged;
    public event EventHandler<int?>? AxisHovered;
    public event EventHandler<int?>? DraggingAxisChanged;
    public event EventHandler<double>? FpsUpdated;
    public event EventHandler? GlInitialized;
    public event EventHandler<string>? GlInitFailed;

    public bool IsGlReady => _glReady;
    public bool IsGlFailed => _glFailed;
    public string LastGlError => _lastGlError;
    public string GlVersionInfo => $"{GlVersion.Type} {GlVersion.Major}.{GlVersion.Minor}";
    public int RenderFrameCount => _renderFrameCount;
    public double CameraYawDeg { get { lock (_syncLock) return _yawDeg; } }
    public double CameraPitchDeg { get { lock (_syncLock) return _pitchDeg; } }
    public double CameraDistance { get { lock (_syncLock) return _distance; } }

    /// <summary>
    /// Avalonia OpenGlControlBase renders via a CompositionDrawingSurface and has empty DrawingContext
    /// geometry, so ICustomHitTest MUST be implemented for pointer/wheel events to hit this control.
    /// </summary>
    public bool HitTest(Point point) =>
        IsVisible &&
        IsHitTestVisible &&
        point.X >= 0.0 &&
        point.Y >= 0.0 &&
        point.X <= Bounds.Width &&
        point.Y <= Bounds.Height;

    public UrdfModel? CurrentModel
    {
        get
        {
            lock (_syncLock)
                return _model;
        }
    }

    public bool ShowGrid
    {
        get
        {
            lock (_syncLock)
                return _showGrid;
        }
    }

    public GlHandControl()
    {
        Focusable = true;
        ClipToBounds = true;
    }

    public void SetModel(UrdfModel? model)
    {
        // Load STL geometry on CPU outside _syncLock so disk I/O never stalls rendering.
        Dictionary<string, StlMesh>? newlyLoaded = null;
        if (model is not null)
        {
            foreach (var link in model.Links.Values)
            {
                foreach (var vis in link.Visuals)
                {
                    if (string.IsNullOrWhiteSpace(vis.StlPath))
                        continue;

                    bool cached;
                    lock (_syncLock)
                        cached = _cpuMeshCache.ContainsKey(vis.StlPath);

                    if (!cached && (newlyLoaded is null || !newlyLoaded.ContainsKey(vis.StlPath)))
                    {
                        var mesh = ResourceLoader.LoadStlMesh(vis.StlPath);
                        if (mesh is not null)
                        {
                            newlyLoaded ??= new Dictionary<string, StlMesh>(StringComparer.OrdinalIgnoreCase);
                            newlyLoaded[vis.StlPath] = mesh;
                        }
                    }
                }
            }
        }

        lock (_syncLock)
        {
            if (newlyLoaded is not null)
            {
                foreach (var kv in newlyLoaded)
                    _cpuMeshCache[kv.Key] = kv.Value;
            }
            _model = model;
            _meshesDirty = true;
        }

        RequestNextFrameRendering();
    }

    public void UpdateState(HandSnapshot snap)
    {
        bool changed = false;
        int? dragAx;

        lock (_syncLock)
        {
            dragAx = _draggingAxis;
            int n = HandConstants.NumAxes;
            for (int i = 0; i < n; i++)
            {
                int pos = i < snap.Positions.Length ? snap.Positions[i] : 0;
                double ang = i < snap.Angles.Length ? snap.Angles[i] : 0.0;
                bool st = i < snap.Stalled.Length && snap.Stalled[i];
                int sdir = i < snap.StallDirs.Length ? snap.StallDirs[i] : 0;

                if (_positions[i] != pos ||
                    Math.Abs(_anglesDeg[i] - ang) > 1e-3 ||
                    _stalled[i] != st ||
                    _stallDirs[i] != sdir)
                {
                    changed = true;
                }

                _positions[i] = pos;
                _anglesDeg[i] = ang;
                _stalled[i] = st;
                _stallDirs[i] = sdir;
            }
        }

        // If the actively dragged axis just entered stall, pin virtual target to real feedback.
        if (dragAx is int ax && ax >= 0 && ax < HandConstants.NumAxes)
        {
            bool isStalled;
            int sdir;
            double actualPos;
            lock (_syncLock)
            {
                isStalled = _stalled[ax];
                sdir = _stallDirs[ax];
                actualPos = _positions[ax];
            }

            if (isStalled)
            {
                if ((sdir >= 0 && _dragVirtualPos > actualPos) ||
                    (sdir < 0 && _dragVirtualPos < actualPos))
                {
                    _dragVirtualPos = actualPos;
                }
            }
        }

        if (changed)
        {
            long now = Stopwatch.GetTimestamp();
            double elapsed = (now - _lastPosePaintTick) / (double)Stopwatch.Frequency;
            if (elapsed >= PosePaintIntervalSec)
            {
                _lastPosePaintTick = now;
                RequestNextFrameRendering();
            }
        }
    }

    public void SetHoveredAxis(int? axisIdx)
    {
        int? normalized = axisIdx is >= 0 and < HandConstants.NumAxes ? axisIdx : null;
        bool changed;
        lock (_syncLock)
        {
            changed = _externalHoverAxis != normalized;
            _externalHoverAxis = normalized;
        }
        if (changed)
            RequestNextFrameRendering();
    }

    public void SetTheme(string themeKey)
    {
        string normalized = NormalizeThemeKey(themeKey);
        lock (_syncLock)
        {
            if (string.Equals(_themeKey, normalized, StringComparison.Ordinal))
                return;
            _themeKey = normalized;
            _themeDirty = true;
        }
        RequestNextFrameRendering();
    }

    public void SetShowGrid(bool show)
    {
        lock (_syncLock)
        {
            if (_showGrid == show)
                return;
            _showGrid = show;
        }
        RequestNextFrameRendering();
    }

    public void SetViewPreset(string preset)
    {
        string key = (preset ?? "reset").Trim().ToLowerInvariant();
        lock (_syncLock)
        {
            switch (key)
            {
                case "front":
                    _yawDeg = 0.0;
                    _pitchDeg = 8.0;
                    _distance = 0.29;
                    break;
                case "back":
                    _yawDeg = 180.0;
                    _pitchDeg = 8.0;
                    _distance = 0.29;
                    break;
                case "side":
                    _yawDeg = 90.0;
                    _pitchDeg = 10.0;
                    _distance = 0.29;
                    break;
                case "top":
                    _yawDeg = 0.0;
                    _pitchDeg = 82.0;
                    _distance = 0.30;
                    break;
                case "iso":
                    _yawDeg = 32.0;
                    _pitchDeg = 20.0;
                    _distance = 0.30;
                    break;
                default: // "reset"
                    _yawDeg = 22.0;
                    _pitchDeg = 16.0;
                    _distance = 0.30;
                    break;
            }
            _target = new Vector3(0f, 0f, 0.078f);
        }
        RequestNextFrameRendering();
    }

    // ------------------------------------------------------------------
    // OpenGL Lifecycle (Strictly Modern ES 3.0 / Core 3.3 Pipeline)
    // ------------------------------------------------------------------

    protected override void OnOpenGlInit(GlInterface gl)
    {
        base.OnOpenGlInit(gl);
        try
        {
            _gl = GL.GetApi(gl.GetProcAddress);
            bool isEs = GlVersion.Type == GlProfileType.OpenGLES;
            string header = isEs
                ? "#version 300 es\nprecision highp float;\n"
                : "#version 330 core\n";

            _meshProgram = CompileProgram(header + MeshVertexBody, header + MeshFragmentBody);
            _pickProgram = CompileProgram(header + PickVertexBody, header + PickFragmentBody);
            _unlitProgram = CompileProgram(header + UnlitVertexBody, header + UnlitFragmentBody);

            CacheUniformLocations();
            CreateStaticGeometryBuffers();

            lock (_syncLock)
            {
                _themeDirty = true;
                _meshesDirty = true;
            }

            _fpsStartTick = Stopwatch.GetTimestamp();
            _frameCount = 0;
            _lastGlError = string.Empty;
            _glReady = true;
            _glFailed = false;

            Dispatcher.UIThread.Post(() => GlInitialized?.Invoke(this, EventArgs.Empty));
        }
        catch (Exception ex)
        {
            _glReady = false;
            _glFailed = true;
            _lastGlError = ex.Message;
            CleanupGlResources();
            string msg = ex.Message;
            Dispatcher.UIThread.Post(() => GlInitFailed?.Invoke(this, msg));
        }
    }

    protected override void OnOpenGlDeinit(GlInterface gl)
    {
        CleanupGlResources();
        base.OnOpenGlDeinit(gl);
    }

    protected override void OnOpenGlLost()
    {
        // Context is already lost; drop handle references without issuing invalid GL calls.
        _glReady = false;
        _gpuMeshes.Clear();
        _meshProgram = 0;
        _pickProgram = 0;
        _unlitProgram = 0;
        _bgVao = 0;
        _bgVbo = 0;
        _gridVao = 0;
        _gridVbo = 0;
        _pickFbo = 0;
        _pickColorTex = 0;
        _pickDepthRbo = 0;
        _pickFboW = 0;
        _pickFboH = 0;
        _gl?.Dispose();
        _gl = null;
        base.OnOpenGlLost();
    }

    protected override unsafe void OnOpenGlRender(GlInterface gl, int fb)
    {
        if (!_glReady || _gl is null || _glFailed)
            return;

        double scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        if (scale <= 0.0 || double.IsNaN(scale) || double.IsInfinity(scale))
            scale = 1.0;

        int fbW = Math.Max(1, (int)Math.Ceiling(Bounds.Width * scale));
        int fbH = Math.Max(1, (int)Math.Ceiling(Bounds.Height * scale));
        if (Bounds.Width <= 0.0 || Bounds.Height <= 0.0)
            return;

        UrdfModel? model;
        double yawDeg, pitchDeg, distance;
        Vector3 target;
        bool showGrid;
        string themeKey;
        bool themeDirty;
        bool meshesDirty;
        int? hoverAxis;
        int? extHoverAxis;
        int? dragAxis;
        PendingPickRequest pickReq;

        lock (_syncLock)
        {
            model = _model;
            yawDeg = _yawDeg;
            pitchDeg = _pitchDeg;
            distance = _distance;
            target = _target;
            showGrid = _showGrid;
            themeKey = _themeKey;
            themeDirty = _themeDirty;
            _themeDirty = false;
            meshesDirty = _meshesDirty;
            _meshesDirty = false;
            hoverAxis = _hoverAxis;
            extHoverAxis = _externalHoverAxis;
            dragAxis = _draggingAxis;

            Array.Copy(_positions, _renderPositions, HandConstants.NumAxes);
            Array.Copy(_anglesDeg, _renderAngles, HandConstants.NumAxes);
            Array.Copy(_stalled, _renderStalled, HandConstants.NumAxes);

            pickReq = _pendingPick;
            _pendingPick.Active = false;
        }

        try
        {
            if (themeDirty)
                UploadThemeGeometry(themeKey);

            if (meshesDirty && model is not null)
                UploadMissingMeshes(model);

            // Compute camera matrices (System.Numerics row-vector convention; uploaded with transpose=false)
            Vector3 eye = ComputeCameraEye(target, yawDeg, pitchDeg, distance);
            Matrix4x4 view = CreateLookAtRow(eye, target, Vector3.UnitZ);
            Matrix4x4 proj = CreateOpenGlPerspectiveRow(36.0f, fbW / (float)fbH, 0.005f, 10.0f);
            Matrix4x4 viewProj = view * proj;

            Dictionary<string, Matrix4x4>? worldTransforms = null;
            if (model is not null)
                worldTransforms = ResourceLoader.ComputeUrdfWorldTransforms(model, _renderPositions, _renderAngles);

            // 1. Execute deferred offscreen Color-ID pick BEFORE main render, ALWAYS restoring fb!
            if (pickReq.Active)
            {
                int? picked = (model is not null && worldTransforms is not null)
                    ? ExecuteOffscreenPick(fb, fbW, fbH, pickReq.PixelX, pickReq.PixelY, model, worldTransforms, viewProj)
                    : null;
                bool isClick = pickReq.IsClick;
                int reqId = pickReq.RequestId;
                Dispatcher.UIThread.Post(() => HandlePickResult(isClick, reqId, picked));
            }

            // 2. Render main studio scene into Avalonia's FBO (fb)
            _gl.BindFramebuffer(GLEnum.Framebuffer, (uint)fb);
            _gl.Viewport(0, 0, (uint)fbW, (uint)fbH);
            _gl.Disable(GLEnum.Blend);
            _gl.Disable(GLEnum.CullFace);
            _gl.ClearColor(0.05f, 0.08f, 0.14f, 1.0f);
            _gl.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);

            // 2a. Fullscreen NDC gradient background quad (depth test & depth write disabled)
            _gl.Disable(GLEnum.DepthTest);
            _gl.DepthMask(false);
            _gl.UseProgram(_unlitProgram);
            Matrix4x4 identity = Matrix4x4.Identity;
            _gl.UniformMatrix4(_uUnlitMvp, 1, false, &identity.M11);
            _gl.BindVertexArray(_bgVao);
            _gl.DrawArrays(GLEnum.Triangles, 0, 6);

            // 2b. Floor grid & mini XYZ axes (GL_LINES, default line width = 1.0)
            _gl.DepthMask(true);
            _gl.Enable(GLEnum.DepthTest);
            if (showGrid && _gridVertexCount > 0)
            {
                _gl.UniformMatrix4(_uUnlitMvp, 1, false, &viewProj.M11);
                _gl.BindVertexArray(_gridVao);
                _gl.DrawArrays(GLEnum.Lines, 0, (uint)_gridVertexCount);
            }

            // 2c. Render URDF STL meshes with 2-light two-sided Blinn-Phong shader
            if (model is not null && worldTransforms is not null)
            {
                var palette = GetThemePalette(themeKey);
                _gl.FrontFace(GLEnum.Ccw);
                _gl.UseProgram(_meshProgram);
                _gl.Uniform3(_uMeshCameraPos, eye.X, eye.Y, eye.Z);
                _gl.Uniform3(_uMeshKeyLightPos, KeyLightPos.X, KeyLightPos.Y, KeyLightPos.Z);
                _gl.Uniform3(_uMeshRimLightPos, RimLightPos.X, RimLightPos.Y, RimLightPos.Z);
                _gl.Uniform3(_uMeshAmbientTop, palette.AmbientTop.X, palette.AmbientTop.Y, palette.AmbientTop.Z);
                _gl.Uniform3(_uMeshAmbientBottom, palette.AmbientBottom.X, palette.AmbientBottom.Y, palette.AmbientBottom.Z);

                foreach (var (linkName, link) in model.Links)
                {
                    if (link.Visuals.Count == 0 || !worldTransforms.TryGetValue(linkName, out var linkWorld))
                        continue;

                    foreach (var vis in link.Visuals)
                    {
                        if (!_gpuMeshes.TryGetValue(vis.StlPath, out var gpuMesh) || gpuMesh.VertexCount <= 0)
                            continue;

                        Matrix4x4 modelMat = ComposeVisualTransform(vis, linkWorld);
                        Matrix4x4 mvp = modelMat * viewProj;
                        Matrix4x4 normalMat = ComputeNormalMatrixRow(modelMat);

                        var (baseColor, tintColor, tintStrength) = ResolveLinkShading(
                            model, linkName, vis.ColorRgb, dragAxis, hoverAxis, extHoverAxis, _renderStalled);

                        _gl.UniformMatrix4(_uMeshMvp, 1, false, &mvp.M11);
                        _gl.UniformMatrix4(_uMeshModel, 1, false, &modelMat.M11);
                        _gl.UniformMatrix4(_uMeshNormalMat, 1, false, &normalMat.M11);
                        _gl.Uniform3(_uMeshBaseColor, baseColor.X, baseColor.Y, baseColor.Z);
                        _gl.Uniform3(_uMeshTintColor, tintColor.X, tintColor.Y, tintColor.Z);
                        _gl.Uniform1(_uMeshTintStrength, tintStrength);

                        _gl.BindVertexArray(gpuMesh.Vao);
                        _gl.DrawArrays(GLEnum.Triangles, 0, (uint)gpuMesh.VertexCount);
                    }
                }
            }

            // FPS update (throttled ~0.6 s)
            _renderFrameCount++;
            _frameCount++;
            long now = Stopwatch.GetTimestamp();
            double fpsElapsed = (now - _fpsStartTick) / (double)Stopwatch.Frequency;
            if (fpsElapsed >= 0.6)
            {
                double fps = _frameCount / fpsElapsed;
                _frameCount = 0;
                _fpsStartTick = now;
                Dispatcher.UIThread.Post(() => FpsUpdated?.Invoke(this, fps));
            }
        }
        catch (Exception ex)
        {
            _glFailed = true;
            _glReady = false;
            string reason = ex.Message;
            Dispatcher.UIThread.Post(() => GlInitFailed?.Invoke(this, $"OpenGL 渲染异常: {reason}"));
        }
        finally
        {
            // Iron Rule #8: Restore clean GL state before returning to Avalonia compositor
            _gl.BindVertexArray(0);
            _gl.BindBuffer(GLEnum.ArrayBuffer, 0);
            _gl.UseProgram(0);
            _gl.Disable(GLEnum.DepthTest);
            _gl.Disable(GLEnum.CullFace);
            _gl.Disable(GLEnum.Blend);
            _gl.DepthMask(true);
            _gl.BindFramebuffer(GLEnum.Framebuffer, (uint)fb);
        }
    }

    // ------------------------------------------------------------------
    // Offscreen Color-ID Picking (GL Thread Only)
    // ------------------------------------------------------------------

    private unsafe int? ExecuteOffscreenPick(
        int avaloniaFb,
        int fbW,
        int fbH,
        int px,
        int py,
        UrdfModel model,
        Dictionary<string, Matrix4x4> worldTransforms,
        Matrix4x4 viewProj)
    {
        if (_gl is null)
            return null;

        if (!EnsurePickFbo(fbW, fbH))
        {
            _gl.BindFramebuffer(GLEnum.Framebuffer, (uint)avaloniaFb);
            return null;
        }

        try
        {
            _gl.BindFramebuffer(GLEnum.Framebuffer, _pickFbo);
            _gl.Viewport(0, 0, (uint)fbW, (uint)fbH);
            _gl.Disable(GLEnum.Blend);
            _gl.Disable(GLEnum.Dither);
            _gl.Disable(GLEnum.CullFace);
            _gl.Enable(GLEnum.DepthTest);
            _gl.DepthMask(true);

            _gl.ClearColor(0f, 0f, 0f, 1f);
            _gl.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);

            _gl.UseProgram(_pickProgram);

            foreach (var (linkName, link) in model.Links)
            {
                if (link.Visuals.Count == 0 || !worldTransforms.TryGetValue(linkName, out var linkWorld))
                    continue;

                int code = model.LinkToAxis.TryGetValue(linkName, out int axisIdx) ? axisIdx + 1 : 0;
                float cr = (code & 0xFF) / 255f;
                float cg = ((code >> 8) & 0xFF) / 255f;
                _gl.Uniform4(_uPickColor, cr, cg, 0f, 1f);

                foreach (var vis in link.Visuals)
                {
                    if (!_gpuMeshes.TryGetValue(vis.StlPath, out var gpuMesh) || gpuMesh.VertexCount <= 0)
                        continue;

                    Matrix4x4 modelMat = ComposeVisualTransform(vis, linkWorld);
                    Matrix4x4 mvp = modelMat * viewProj;
                    _gl.UniformMatrix4(_uPickMvp, 1, false, &mvp.M11);

                    _gl.BindVertexArray(gpuMesh.Vao);
                    _gl.DrawArrays(GLEnum.Triangles, 0, (uint)gpuMesh.VertexCount);
                }
            }

            int clampedX = Math.Clamp(px, 0, fbW - 1);
            int clampedY = Math.Clamp(py, 0, fbH - 1);

            // Iron Rule #5: Cross-platform GLES 3.0 requires GL_RGBA + GL_UNSIGNED_BYTE
            byte* rgba = stackalloc byte[4];
            rgba[0] = 0;
            rgba[1] = 0;
            rgba[2] = 0;
            rgba[3] = 0;
            _gl.ReadPixels(clampedX, clampedY, 1, 1, GLEnum.Rgba, GLEnum.UnsignedByte, rgba);

            int hitCode = rgba[0] | (rgba[1] << 8);
            if (hitCode >= 1 && hitCode <= model.ActiveJoints.Count)
                return hitCode - 1;
            return null;
        }
        finally
        {
            // Iron Rule #4: ALWAYS restore Avalonia's passed fb — NEVER bind 0!
            _gl.BindVertexArray(0);
            _gl.UseProgram(0);
            _gl.BindFramebuffer(GLEnum.Framebuffer, (uint)avaloniaFb);
        }
    }

    private unsafe bool EnsurePickFbo(int width, int height)
    {
        if (_gl is null)
            return false;

        if (_pickFbo != 0 && _pickFboW == width && _pickFboH == height)
            return true;

        DestroyPickFbo();

        _pickFbo = _gl.GenFramebuffer();
        _gl.BindFramebuffer(GLEnum.Framebuffer, _pickFbo);

        _pickColorTex = _gl.GenTexture();
        _gl.BindTexture(GLEnum.Texture2D, _pickColorTex);
        _gl.TexImage2D(
            GLEnum.Texture2D,
            0,
            (int)GLEnum.Rgba8,
            (uint)width,
            (uint)height,
            0,
            GLEnum.Rgba,
            GLEnum.UnsignedByte,
            (void*)null);
        _gl.TexParameter(GLEnum.Texture2D, GLEnum.TextureMinFilter, (int)GLEnum.Nearest);
        _gl.TexParameter(GLEnum.Texture2D, GLEnum.TextureMagFilter, (int)GLEnum.Nearest);
        _gl.TexParameter(GLEnum.Texture2D, GLEnum.TextureWrapS, (int)GLEnum.ClampToEdge);
        _gl.TexParameter(GLEnum.Texture2D, GLEnum.TextureWrapT, (int)GLEnum.ClampToEdge);
        _gl.FramebufferTexture2D(GLEnum.Framebuffer, GLEnum.ColorAttachment0, GLEnum.Texture2D, _pickColorTex, 0);

        _pickDepthRbo = _gl.GenRenderbuffer();
        _gl.BindRenderbuffer(GLEnum.Renderbuffer, _pickDepthRbo);
        _gl.RenderbufferStorage(GLEnum.Renderbuffer, GLEnum.DepthComponent24, (uint)width, (uint)height);
        _gl.FramebufferRenderbuffer(GLEnum.Framebuffer, GLEnum.DepthAttachment, GLEnum.Renderbuffer, _pickDepthRbo);

        GLEnum status = _gl.CheckFramebufferStatus(GLEnum.Framebuffer);
        if (status != GLEnum.FramebufferComplete)
        {
            // Fallback to 16-bit depth for stricter GLES / ANGLE implementations
            _gl.RenderbufferStorage(GLEnum.Renderbuffer, GLEnum.DepthComponent16, (uint)width, (uint)height);
            status = _gl.CheckFramebufferStatus(GLEnum.Framebuffer);
        }
        _gl.BindTexture(GLEnum.Texture2D, 0);
        _gl.BindRenderbuffer(GLEnum.Renderbuffer, 0);

        if (status != GLEnum.FramebufferComplete)
        {
            DestroyPickFbo();
            return false;
        }

        _pickFboW = width;
        _pickFboH = height;
        return true;
    }

    private void DestroyPickFbo()
    {
        if (_gl is null)
            return;
        if (_pickDepthRbo != 0)
        {
            _gl.DeleteRenderbuffer(_pickDepthRbo);
            _pickDepthRbo = 0;
        }
        if (_pickColorTex != 0)
        {
            _gl.DeleteTexture(_pickColorTex);
            _pickColorTex = 0;
        }
        if (_pickFbo != 0)
        {
            _gl.DeleteFramebuffer(_pickFbo);
            _pickFbo = 0;
        }
        _pickFboW = 0;
        _pickFboH = 0;
    }

    // ------------------------------------------------------------------
    // Pointer Input & Deferred Pick Resolution (UI Thread Only — ZERO GL Calls)
    // ------------------------------------------------------------------

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        var point = e.GetCurrentPoint(this);
        Point pos = point.Position;
        _lastPointerPos = pos;

        if (point.Properties.IsLeftButtonPressed)
        {
            if (e.ClickCount >= 2)
            {
                SetViewPreset("reset");
                e.Handled = true;
                return;
            }

            _activeButton = ActiveMouseButton.Left;
            _pendingDragDx = 0.0;
            _pendingDragDy = 0.0;
            e.Pointer.Capture(this);

            if (!_glReady || Bounds.Width <= 0.0 || Bounds.Height <= 0.0)
            {
                _leftDragMode = LeftDragMode.Orbit;
            }
            else
            {
                _leftDragMode = LeftDragMode.PendingPick;
                QueuePick(pos, isClick: true);
            }
            e.Handled = true;
        }
        else if (point.Properties.IsRightButtonPressed || point.Properties.IsMiddleButtonPressed)
        {
            _activeButton = ActiveMouseButton.Pan;
            _leftDragMode = LeftDragMode.None;
            e.Pointer.Capture(this);
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);

        Point pos = e.GetPosition(this);

        if (_activeButton == ActiveMouseButton.None)
        {
            long now = Stopwatch.GetTimestamp();
            double elapsed = (now - _lastHoverPickTick) / (double)Stopwatch.Frequency;
            if (elapsed >= HoverPickIntervalSec)
            {
                _lastHoverPickTick = now;
                QueuePick(pos, isClick: false);
            }
            return;
        }

        double dx = pos.X - _lastPointerPos.X;
        double dy = pos.Y - _lastPointerPos.Y;
        _lastPointerPos = pos;

        if (_activeButton == ActiveMouseButton.Left)
        {
            switch (_leftDragMode)
            {
                case LeftDragMode.PendingPick:
                    _pendingDragDx += dx;
                    _pendingDragDy += dy;
                    break;
                case LeftDragMode.FingerDrag:
                    UpdateAxisDrag(dx, dy);
                    break;
                case LeftDragMode.Orbit:
                    ApplyOrbitDelta(dx, dy);
                    break;
            }
            e.Handled = true;
        }
        else if (_activeButton == ActiveMouseButton.Pan)
        {
            ApplyPanDelta(dx, dy);
            e.Handled = true;
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);

        if (_leftDragMode == LeftDragMode.FingerDrag)
            EndAxisDrag();

        _activeButton = ActiveMouseButton.None;
        _leftDragMode = LeftDragMode.None;
        _pendingDragDx = 0.0;
        _pendingDragDy = 0.0;

        if (e.Pointer.Captured == this)
            e.Pointer.Capture(null);

        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);

        if (_leftDragMode == LeftDragMode.FingerDrag)
            EndAxisDrag();

        _activeButton = ActiveMouseButton.None;
        _leftDragMode = LeftDragMode.None;
        _pendingDragDx = 0.0;
        _pendingDragDy = 0.0;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);

        bool cleared = false;
        lock (_syncLock)
        {
            if (_draggingAxis is null && _hoverAxis is not null)
            {
                _hoverAxis = null;
                cleared = true;
            }
        }

        if (cleared)
        {
            Cursor = ArrowCursor;
            AxisHovered?.Invoke(this, null);
            RequestNextFrameRendering();
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);

        double factor = e.Delta.Y > 0 ? 0.90 : 1.11;
        lock (_syncLock)
            _distance = Math.Clamp(_distance * factor, 0.12, 0.85);

        RequestNextFrameRendering();
        e.Handled = true;
    }

    private void QueuePick(Point logicalPt, bool isClick)
    {
        if (Bounds.Width <= 0.0 || Bounds.Height <= 0.0)
            return;

        double scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        if (scale <= 0.0 || double.IsNaN(scale) || double.IsInfinity(scale))
            scale = 1.0;

        int fbW = Math.Max(1, (int)Math.Ceiling(Bounds.Width * scale));
        int fbH = Math.Max(1, (int)Math.Ceiling(Bounds.Height * scale));
        int px = Math.Clamp((int)Math.Round(logicalPt.X * scale), 0, fbW - 1);
        int py = Math.Clamp(fbH - 1 - (int)Math.Round(logicalPt.Y * scale), 0, fbH - 1);

        lock (_syncLock)
        {
            // Never let a hover pick overwrite a pending click pick
            if (!isClick && _pendingPick.Active && _pendingPick.IsClick)
                return;

            int reqId = ++_nextPickRequestId;
            if (isClick)
                _activeClickPickId = reqId;

            _pendingPick = new PendingPickRequest
            {
                Active = true,
                IsClick = isClick,
                RequestId = reqId,
                PixelX = px,
                PixelY = py,
            };
        }

        RequestNextFrameRendering();
    }

    public async Task<int?> ProbePickAsync(Point logicalPt, int timeoutMs = 400)
    {
        if (!_glReady || Bounds.Width <= 0.0 || Bounds.Height <= 0.0)
            return null;

        var tcs = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        double scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        if (scale <= 0.0 || double.IsNaN(scale) || double.IsInfinity(scale))
            scale = 1.0;

        int fbW = Math.Max(1, (int)Math.Ceiling(Bounds.Width * scale));
        int fbH = Math.Max(1, (int)Math.Ceiling(Bounds.Height * scale));
        int px = Math.Clamp((int)Math.Round(logicalPt.X * scale), 0, fbW - 1);
        int py = Math.Clamp(fbH - 1 - (int)Math.Round(logicalPt.Y * scale), 0, fbH - 1);

        lock (_syncLock)
        {
            int reqId = ++_nextPickRequestId;
            _probePickId = reqId;
            _probePickTcs = tcs;
            _pendingPick = new PendingPickRequest
            {
                Active = true,
                IsClick = false,
                RequestId = reqId,
                PixelX = px,
                PixelY = py,
            };
        }

        RequestNextFrameRendering();
        using var cts = new CancellationTokenSource(timeoutMs);
        using var reg = cts.Token.Register(() => tcs.TrySetResult(null));
        return await tcs.Task;
    }

    private void HandlePickResult(bool isClick, int requestId, int? pickedAxis)
    {
        if (_probePickTcs is { } probeTcs && requestId == _probePickId)
        {
            _probePickTcs = null;
            probeTcs.TrySetResult(pickedAxis);
            return;
        }

        if (isClick)
        {
            if (_activeButton != ActiveMouseButton.Left ||
                _leftDragMode != LeftDragMode.PendingPick ||
                requestId != _activeClickPickId)
            {
                return;
            }

            if (pickedAxis is int ax)
            {
                BeginAxisDrag(ax);
                if (Math.Abs(_pendingDragDx) > 1e-6 || Math.Abs(_pendingDragDy) > 1e-6)
                    UpdateAxisDrag(_pendingDragDx, _pendingDragDy);
            }
            else
            {
                _leftDragMode = LeftDragMode.Orbit;
                if (Math.Abs(_pendingDragDx) > 1e-6 || Math.Abs(_pendingDragDy) > 1e-6)
                    ApplyOrbitDelta(_pendingDragDx, _pendingDragDy);
            }

            _pendingDragDx = 0.0;
            _pendingDragDy = 0.0;
            return;
        }

        // Hover pick result
        if (_activeButton != ActiveMouseButton.None)
            return;

        bool changed;
        lock (_syncLock)
        {
            changed = _hoverAxis != pickedAxis;
            _hoverAxis = pickedAxis;
        }

        if (changed)
        {
            Cursor = pickedAxis.HasValue ? HandCursor : ArrowCursor;
            AxisHovered?.Invoke(this, pickedAxis);
            RequestNextFrameRendering();
        }
    }

    private void BeginAxisDrag(int axisIdx)
    {
        UrdfModel? model;
        double yawDeg, pitchDeg, distance;
        Vector3 target;
        int startPos;
        int[] posCopy = new int[HandConstants.NumAxes];
        double[] angCopy = new double[HandConstants.NumAxes];

        lock (_syncLock)
        {
            _draggingAxis = axisIdx;
            _hoverAxis = axisIdx;
            model = _model;
            yawDeg = _yawDeg;
            pitchDeg = _pitchDeg;
            distance = _distance;
            target = _target;
            startPos = axisIdx < _positions.Length ? _positions[axisIdx] : 0;
            Array.Copy(_positions, posCopy, HandConstants.NumAxes);
            Array.Copy(_anglesDeg, angCopy, HandConstants.NumAxes);
        }

        _leftDragMode = LeftDragMode.FingerDrag;
        _dragVirtualPos = startPos;
        _dragLastCmdPos = startPos;
        _dragLastEmitTick = 0;

        int w = Math.Max(1, (int)Math.Round(Bounds.Width));
        int h = Math.Max(1, (int)Math.Round(Bounds.Height));
        _dragScreenDir = model is not null
            ? ResourceLoader.ComputeScreenDragAxis(model, axisIdx, yawDeg, pitchDeg, distance, target, w, h, posCopy, angCopy)
            : (0.0, 1.0);

        Cursor = HandCursor;
        DraggingAxisChanged?.Invoke(this, axisIdx);
        AxisHovered?.Invoke(this, axisIdx);
        RequestNextFrameRendering();
    }

    private void UpdateAxisDrag(double dx, double dy)
    {
        int? axNullable;
        bool isStalled;
        int sdir;
        double actualPos;

        lock (_syncLock)
        {
            axNullable = _draggingAxis;
            if (axNullable is not int axVal || axVal < 0 || axVal >= HandConstants.NumAxes)
                return;
            isStalled = _stalled[axVal];
            sdir = _stallDirs[axVal];
            actualPos = _positions[axVal];
        }

        int ax = axNullable.Value;
        double projPx = dx * _dragScreenDir.Ux + dy * _dragScreenDir.Uy;
        double deltaCounts = projPx * ((HandConstants.PositionMax - HandConstants.PositionMin) / DragPixelsFullStroke);
        if (Math.Abs(deltaCounts) < 1e-6)
            return;

        if (isStalled)
        {
            // Reverse-only stall clamping: block pushing further into stall; allow clean back-off from actualPos
            if (sdir == 0 || deltaCounts * sdir > 0.0)
            {
                _dragVirtualPos = actualPos;
                return;
            }
            if (sdir > 0 && _dragVirtualPos > actualPos)
                _dragVirtualPos = actualPos;
            else if (sdir < 0 && _dragVirtualPos < actualPos)
                _dragVirtualPos = actualPos;
        }

        _dragVirtualPos = Math.Clamp(_dragVirtualPos + deltaCounts, HandConstants.PositionMin, HandConstants.PositionMax);
        int targetPos = (int)Math.Round(_dragVirtualPos);

        long now = Stopwatch.GetTimestamp();
        double elapsed = (now - _dragLastEmitTick) / (double)Stopwatch.Frequency;
        if (elapsed >= DragEmitIntervalSec && Math.Abs(targetPos - _dragLastCmdPos) >= DragDeadbandCounts)
        {
            _dragLastEmitTick = now;
            _dragLastCmdPos = targetPos;
            AxisDragged?.Invoke(this, (ax, targetPos));
        }
    }

    private void EndAxisDrag()
    {
        int? axNullable;
        bool isStalled = false;
        int? hoverAfter;

        lock (_syncLock)
        {
            axNullable = _draggingAxis;
            if (axNullable is int axVal && axVal >= 0 && axVal < HandConstants.NumAxes)
                isStalled = _stalled[axVal];
            _draggingAxis = null;
            hoverAfter = _hoverAxis;
        }

        if (axNullable is int ax)
        {
            int targetPos = (int)Math.Round(_dragVirtualPos);
            if (!isStalled && Math.Abs(targetPos - _dragLastCmdPos) >= 2)
            {
                _dragLastCmdPos = targetPos;
                AxisDragged?.Invoke(this, (ax, targetPos));
            }
        }

        Cursor = hoverAfter.HasValue ? HandCursor : ArrowCursor;
        DraggingAxisChanged?.Invoke(this, null);
        RequestNextFrameRendering();
    }

    private void ApplyOrbitDelta(double dx, double dy)
    {
        lock (_syncLock)
        {
            double yaw = (_yawDeg - dx * 0.45) % 360.0;
            if (yaw < 0.0) yaw += 360.0;
            _yawDeg = yaw;
            _pitchDeg = Math.Clamp(_pitchDeg + dy * 0.40, -80.0, 85.0);
        }
        RequestNextFrameRendering();
    }

    private void ApplyPanDelta(double dx, double dy)
    {
        lock (_syncLock)
        {
            double scale = _distance * 0.0018;
            double yawRad = _yawDeg * (Math.PI / 180.0);
            _target.X -= (float)(dx * scale * Math.Cos(yawRad));
            _target.Y -= (float)(dx * scale * Math.Sin(yawRad));
            _target.Z += (float)(dy * scale);
        }
        RequestNextFrameRendering();
    }

    // ------------------------------------------------------------------
    // GPU Resource Creation, Shaders & Cleanup
    // ------------------------------------------------------------------

    private void CacheUniformLocations()
    {
        if (_gl is null) return;

        _uMeshMvp = _gl.GetUniformLocation(_meshProgram, "uMvp");
        _uMeshModel = _gl.GetUniformLocation(_meshProgram, "uModel");
        _uMeshNormalMat = _gl.GetUniformLocation(_meshProgram, "uNormalMat");
        _uMeshCameraPos = _gl.GetUniformLocation(_meshProgram, "uCameraPos");
        _uMeshBaseColor = _gl.GetUniformLocation(_meshProgram, "uBaseColor");
        _uMeshTintColor = _gl.GetUniformLocation(_meshProgram, "uTintColor");
        _uMeshTintStrength = _gl.GetUniformLocation(_meshProgram, "uTintStrength");
        _uMeshKeyLightPos = _gl.GetUniformLocation(_meshProgram, "uKeyLightPos");
        _uMeshRimLightPos = _gl.GetUniformLocation(_meshProgram, "uRimLightPos");
        _uMeshAmbientTop = _gl.GetUniformLocation(_meshProgram, "uAmbientTop");
        _uMeshAmbientBottom = _gl.GetUniformLocation(_meshProgram, "uAmbientBottom");

        _uPickMvp = _gl.GetUniformLocation(_pickProgram, "uMvp");
        _uPickColor = _gl.GetUniformLocation(_pickProgram, "uPickColor");
        _uUnlitMvp = _gl.GetUniformLocation(_unlitProgram, "uMvp");
    }

    private unsafe void CreateStaticGeometryBuffers()
    {
        if (_gl is null) return;

        // Background quad VAO/VBO (interleaved: vec3 pos + vec3 color = 6 floats per vertex)
        _bgVao = _gl.GenVertexArray();
        _bgVbo = _gl.GenBuffer();
        _gl.BindVertexArray(_bgVao);
        _gl.BindBuffer(GLEnum.ArrayBuffer, _bgVbo);
        _gl.EnableVertexAttribArray(0);
        _gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 6 * sizeof(float), (void*)0);
        _gl.EnableVertexAttribArray(1);
        _gl.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, 6 * sizeof(float), (void*)(3 * sizeof(float)));

        // Floor grid + mini XYZ axes VAO/VBO (interleaved: vec3 pos + vec3 color)
        _gridVao = _gl.GenVertexArray();
        _gridVbo = _gl.GenBuffer();
        _gl.BindVertexArray(_gridVao);
        _gl.BindBuffer(GLEnum.ArrayBuffer, _gridVbo);
        _gl.EnableVertexAttribArray(0);
        _gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 6 * sizeof(float), (void*)0);
        _gl.EnableVertexAttribArray(1);
        _gl.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, 6 * sizeof(float), (void*)(3 * sizeof(float)));

        _gl.BindVertexArray(0);
        _gl.BindBuffer(GLEnum.ArrayBuffer, 0);
    }

    private unsafe void UploadThemeGeometry(string themeKey)
    {
        if (_gl is null) return;

        var p = GetThemePalette(themeKey);

        // Fullscreen NDC gradient quad (2 triangles)
        float[] bgVerts =
        [
            -1f,  1f, 0f, p.BgTop.X,    p.BgTop.Y,    p.BgTop.Z,
            -1f, -1f, 0f, p.BgBottom.X, p.BgBottom.Y, p.BgBottom.Z,
             1f, -1f, 0f, p.BgBottom.X, p.BgBottom.Y, p.BgBottom.Z,
            -1f,  1f, 0f, p.BgTop.X,    p.BgTop.Y,    p.BgTop.Z,
             1f, -1f, 0f, p.BgBottom.X, p.BgBottom.Y, p.BgBottom.Z,
             1f,  1f, 0f, p.BgTop.X,    p.BgTop.Y,    p.BgTop.Z,
        ];

        _gl.BindBuffer(GLEnum.ArrayBuffer, _bgVbo);
        fixed (float* ptr = bgVerts)
            _gl.BufferData(GLEnum.ArrayBuffer, (nuint)(bgVerts.Length * sizeof(float)), ptr, GLEnum.StaticDraw);

        // 20 mm floor grid (-0.14..0.14 m) + mini XYZ axes at origin
        const float step = 0.02f;
        const float extent = 0.14f;
        const int n = 7;
        var grid = new List<float>((2 * n + 1) * 4 * 6 + 6 * 6);

        static void AddLine(List<float> buf, float x0, float y0, float z0, float x1, float y1, float z1, Vector3 col)
        {
            buf.Add(x0); buf.Add(y0); buf.Add(z0); buf.Add(col.X); buf.Add(col.Y); buf.Add(col.Z);
            buf.Add(x1); buf.Add(y1); buf.Add(z1); buf.Add(col.X); buf.Add(col.Y); buf.Add(col.Z);
        }

        for (int i = -n; i <= n; i++)
        {
            float c = i * step;
            Vector3 col = i == 0 ? p.GridMajor : p.GridMinor;
            AddLine(grid, c, -extent, 0f, c, extent, 0f, col);
            AddLine(grid, -extent, c, 0f, extent, c, 0f, col);
        }

        // Mini XYZ axes slightly lifted above floor plane
        AddLine(grid, 0f, 0f, 0.001f, 0.035f, 0f, 0.001f, new Vector3(0.92f, 0.30f, 0.30f));
        AddLine(grid, 0f, 0f, 0.001f, 0f, 0.035f, 0.001f, new Vector3(0.25f, 0.85f, 0.45f));
        AddLine(grid, 0f, 0f, 0.001f, 0f, 0f, 0.036f, new Vector3(0.30f, 0.58f, 0.98f));

        float[] gridArr = grid.ToArray();
        _gridVertexCount = gridArr.Length / 6;

        _gl.BindBuffer(GLEnum.ArrayBuffer, _gridVbo);
        fixed (float* ptr = gridArr)
            _gl.BufferData(GLEnum.ArrayBuffer, (nuint)(gridArr.Length * sizeof(float)), ptr, GLEnum.StaticDraw);

        _gl.BindBuffer(GLEnum.ArrayBuffer, 0);
    }

    private unsafe void UploadMissingMeshes(UrdfModel model)
    {
        if (_gl is null) return;

        foreach (var link in model.Links.Values)
        {
            foreach (var vis in link.Visuals)
            {
                if (string.IsNullOrWhiteSpace(vis.StlPath) || _gpuMeshes.ContainsKey(vis.StlPath))
                    continue;

                StlMesh? cpuMesh;
                lock (_syncLock)
                    _cpuMeshCache.TryGetValue(vis.StlPath, out cpuMesh);

                if (cpuMesh is null || cpuMesh.VertexCount <= 0)
                    continue;

                uint vao = _gl.GenVertexArray();
                uint vboPos = _gl.GenBuffer();
                uint vboNrm = _gl.GenBuffer();

                _gl.BindVertexArray(vao);

                _gl.BindBuffer(GLEnum.ArrayBuffer, vboPos);
                fixed (float* pVerts = cpuMesh.Vertices)
                    _gl.BufferData(GLEnum.ArrayBuffer, (nuint)(cpuMesh.Vertices.Length * sizeof(float)), pVerts, GLEnum.StaticDraw);
                _gl.EnableVertexAttribArray(0);
                _gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 3 * sizeof(float), (void*)0);

                _gl.BindBuffer(GLEnum.ArrayBuffer, vboNrm);
                fixed (float* pNrms = cpuMesh.Normals)
                    _gl.BufferData(GLEnum.ArrayBuffer, (nuint)(cpuMesh.Normals.Length * sizeof(float)), pNrms, GLEnum.StaticDraw);
                _gl.EnableVertexAttribArray(1);
                _gl.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, 3 * sizeof(float), (void*)0);

                _gpuMeshes[vis.StlPath] = new GpuMesh(vao, vboPos, vboNrm, cpuMesh.VertexCount);
            }
        }

        _gl.BindVertexArray(0);
        _gl.BindBuffer(GLEnum.ArrayBuffer, 0);
    }

    private uint CompileProgram(string vertexSource, string fragmentSource)
    {
        if (_gl is null)
            throw new InvalidOperationException("OpenGL context is not initialized.");

        uint vs = CompileShader(GLEnum.VertexShader, vertexSource);
        uint fs = 0;
        uint prog = 0;
        try
        {
            fs = CompileShader(GLEnum.FragmentShader, fragmentSource);
            prog = _gl.CreateProgram();
            _gl.AttachShader(prog, vs);
            _gl.AttachShader(prog, fs);
            _gl.LinkProgram(prog);

            int linkStatus = _gl.GetProgram(prog, GLEnum.LinkStatus);
            if (linkStatus == 0)
            {
                string log = _gl.GetProgramInfoLog(prog);
                throw new InvalidOperationException($"GL shader link failed: {log}");
            }
            return prog;
        }
        catch
        {
            if (prog != 0) _gl.DeleteProgram(prog);
            throw;
        }
        finally
        {
            if (vs != 0) _gl.DeleteShader(vs);
            if (fs != 0) _gl.DeleteShader(fs);
        }
    }

    private uint CompileShader(GLEnum type, string source)
    {
        if (_gl is null)
            throw new InvalidOperationException("OpenGL context is not initialized.");

        uint shader = _gl.CreateShader(type);
        _gl.ShaderSource(shader, source);
        _gl.CompileShader(shader);

        int status = _gl.GetShader(shader, GLEnum.CompileStatus);
        if (status == 0)
        {
            string log = _gl.GetShaderInfoLog(shader);
            _gl.DeleteShader(shader);
            throw new InvalidOperationException($"GL {type} compile failed: {log}");
        }
        return shader;
    }

    private void CleanupGlResources()
    {
        _glReady = false;
        if (_gl is null)
            return;

        try
        {
            foreach (var mesh in _gpuMeshes.Values)
            {
                if (mesh.Vao != 0) _gl.DeleteVertexArray(mesh.Vao);
                if (mesh.VboPos != 0) _gl.DeleteBuffer(mesh.VboPos);
                if (mesh.VboNrm != 0) _gl.DeleteBuffer(mesh.VboNrm);
            }
            _gpuMeshes.Clear();

            if (_bgVao != 0) { _gl.DeleteVertexArray(_bgVao); _bgVao = 0; }
            if (_bgVbo != 0) { _gl.DeleteBuffer(_bgVbo); _bgVbo = 0; }
            if (_gridVao != 0) { _gl.DeleteVertexArray(_gridVao); _gridVao = 0; }
            if (_gridVbo != 0) { _gl.DeleteBuffer(_gridVbo); _gridVbo = 0; }

            DestroyPickFbo();

            if (_meshProgram != 0) { _gl.DeleteProgram(_meshProgram); _meshProgram = 0; }
            if (_pickProgram != 0) { _gl.DeleteProgram(_pickProgram); _pickProgram = 0; }
            if (_unlitProgram != 0) { _gl.DeleteProgram(_unlitProgram); _unlitProgram = 0; }
        }
        catch
        {
            // Ignore teardown errors if context is already being destroyed.
        }
        finally
        {
            _gl.Dispose();
            _gl = null;
        }
    }

    // ------------------------------------------------------------------
    // Math, Shading & Theme Helpers
    // ------------------------------------------------------------------

    private static Vector3 ComputeCameraEye(Vector3 target, double yawDeg, double pitchDeg, double distance)
    {
        double yaw = yawDeg * (Math.PI / 180.0);
        double pitch = pitchDeg * (Math.PI / 180.0);
        return new Vector3(
            (float)(target.X + distance * Math.Cos(pitch) * Math.Sin(yaw)),
            (float)(target.Y - distance * Math.Cos(pitch) * Math.Cos(yaw)),
            (float)(target.Z + distance * Math.Sin(pitch)));
    }

    /// <summary>
    /// Row-vector lookAt matrix (Transpose of standard OpenGL column-vector lookAt)
    /// so uploading with transpose=false yields the exact OpenGL view matrix.
    /// </summary>
    private static Matrix4x4 CreateLookAtRow(Vector3 eye, Vector3 target, Vector3 up)
    {
        Vector3 f = target - eye;
        if (f.LengthSquared() < 1e-12f)
            return Matrix4x4.Identity;
        f = Vector3.Normalize(f);

        Vector3 s = Vector3.Cross(f, up);
        s = s.LengthSquared() < 1e-12f ? Vector3.UnitX : Vector3.Normalize(s);
        Vector3 u = Vector3.Cross(s, f);

        return new Matrix4x4(
            s.X, u.X, -f.X, 0f,
            s.Y, u.Y, -f.Y, 0f,
            s.Z, u.Z, -f.Z, 0f,
            -Vector3.Dot(s, eye), -Vector3.Dot(u, eye), Vector3.Dot(f, eye), 1f);
    }

    /// <summary>
    /// OpenGL [-1, 1] Z-clip perspective projection in row-vector convention
    /// (Transpose of standard OpenGL column-vector gluPerspective).
    /// </summary>
    private static Matrix4x4 CreateOpenGlPerspectiveRow(float fovyDeg, float aspect, float zNear, float zFar)
    {
        float f = 1f / MathF.Tan(fovyDeg * (MathF.PI / 180f) * 0.5f);
        float a = MathF.Max(1e-6f, aspect);
        float invRange = 1f / (zNear - zFar);

        return new Matrix4x4(
            f / a, 0f, 0f, 0f,
            0f, f, 0f, 0f,
            0f, 0f, (zFar + zNear) * invRange, -1f,
            0f, 0f, 2f * zFar * zNear * invRange, 0f);
    }

    private static Matrix4x4 ComposeVisualTransform(UrdfVisual vis, Matrix4x4 linkWorld)
    {
        bool hasOffset = vis.OriginXyz != Vector3.Zero ||
                         vis.OriginRpy != Vector3.Zero ||
                         vis.Scale != Vector3.One;
        if (!hasOffset)
            return linkWorld;

        // Column-vector: linkWorld_col * T(xyz) * Rz(yaw) * Ry(pitch) * Rx(roll) * S(scale)
        // Row-vector   : S(scale) * Rx(roll) * Ry(pitch) * Rz(yaw) * T(xyz) * linkWorld_row
        Matrix4x4 local = Matrix4x4.CreateScale(vis.Scale) *
                          Matrix4x4.CreateRotationX(vis.OriginRpy.X) *
                          Matrix4x4.CreateRotationY(vis.OriginRpy.Y) *
                          Matrix4x4.CreateRotationZ(vis.OriginRpy.Z) *
                          Matrix4x4.CreateTranslation(vis.OriginXyz);
        return local * linkWorld;
    }

    private static Matrix4x4 ComputeNormalMatrixRow(Matrix4x4 modelRow)
    {
        // Strip translation so inverse operates on upper 3x3 linear basis cleanly
        Matrix4x4 linear = modelRow;
        linear.M41 = 0f; linear.M42 = 0f; linear.M43 = 0f; linear.M44 = 1f;
        linear.M14 = 0f; linear.M24 = 0f; linear.M34 = 0f;

        if (Matrix4x4.Invert(linear, out var invRow))
            return Matrix4x4.Transpose(invRow);
        return linear;
    }

    private static (Vector3 BaseColor, Vector3 TintColor, float TintStrength) ResolveLinkShading(
        UrdfModel model,
        string linkName,
        Vector3 visColorRgb,
        int? draggingAxis,
        int? hoverAxis,
        int? externalHoverAxis,
        bool[] stalledAxes)
    {
        bool isDarkPad = MathF.Max(visColorRgb.X, MathF.Max(visColorRgb.Y, visColorRgb.Z)) < 0.35f;
        bool hasAxis = model.LinkToAxis.TryGetValue(linkName, out int axisIdx);
        int activeDepth = model.LinkActiveDepth.TryGetValue(linkName, out int depth) ? depth : 0;

        Vector3 baseColor;
        if (isDarkPad)
            baseColor = visColorRgb;
        else if (activeDepth >= 1)
            baseColor = ActiveDepthPalette[(activeDepth - 1) % ActiveDepthPalette.Length];
        else
            baseColor = MetallicGrayRgb;

        if (hasAxis)
        {
            // Priority 1: Stall alarm tint (red/orange)
            if (axisIdx >= 0 && axisIdx < stalledAxes.Length && stalledAxes[axisIdx])
                return (baseColor, isDarkPad ? StallTintPad : StallTintShell, 0.86f);

            // Priority 2: Active mouse drag highlight (gold/amber)
            if (draggingAxis == axisIdx)
            {
                Vector3 dragTint = isDarkPad
                    ? DragTintPad
                    : (activeDepth >= 1 ? DragTintActive : DragTintMimic);
                return (baseColor, dragTint, 0.78f);
            }

            // Priority 3: Hover / side-panel highlight (cyan/blue tint)
            if (hoverAxis == axisIdx)
                return (baseColor, HoverTintCyan, 0.42f);

            if (externalHoverAxis == axisIdx)
                return (baseColor, HoverTintCyan, 0.30f);
        }

        return (baseColor, Vector3.Zero, 0.0f);
    }

    private static string NormalizeThemeKey(string? themeKey)
    {
        string k = (themeKey ?? "modern_blue").Trim().ToLowerInvariant();
        return k is "modern_light" or "modern_dark" ? k : "modern_blue";
    }

    private static ThemePalette GetThemePalette(string themeKey) => themeKey switch
    {
        "modern_light" => new ThemePalette(
            BgTop: new Vector3(0.92f, 0.94f, 0.97f),
            BgBottom: new Vector3(0.81f, 0.85f, 0.90f),
            GridMajor: new Vector3(0.56f, 0.63f, 0.72f),
            GridMinor: new Vector3(0.72f, 0.77f, 0.84f),
            AmbientTop: new Vector3(0.38f, 0.40f, 0.44f),
            AmbientBottom: new Vector3(0.20f, 0.22f, 0.26f)),
        "modern_dark" => new ThemePalette(
            BgTop: new Vector3(0.12f, 0.13f, 0.16f),
            BgBottom: new Vector3(0.06f, 0.07f, 0.09f),
            GridMajor: new Vector3(0.28f, 0.31f, 0.36f),
            GridMinor: new Vector3(0.17f, 0.19f, 0.22f),
            AmbientTop: new Vector3(0.28f, 0.30f, 0.34f),
            AmbientBottom: new Vector3(0.12f, 0.13f, 0.16f)),
        _ => new ThemePalette( // modern_blue
            BgTop: new Vector3(0.11f, 0.16f, 0.25f),
            BgBottom: new Vector3(0.05f, 0.08f, 0.14f),
            GridMajor: new Vector3(0.28f, 0.38f, 0.52f),
            GridMinor: new Vector3(0.16f, 0.22f, 0.32f),
            AmbientTop: new Vector3(0.30f, 0.34f, 0.40f),
            AmbientBottom: new Vector3(0.14f, 0.17f, 0.23f)),
    };

    private readonly record struct GpuMesh(uint Vao, uint VboPos, uint VboNrm, int VertexCount);

    private readonly record struct ThemePalette(
        Vector3 BgTop,
        Vector3 BgBottom,
        Vector3 GridMajor,
        Vector3 GridMinor,
        Vector3 AmbientTop,
        Vector3 AmbientBottom);

    // ------------------------------------------------------------------
    // GLSL 300 es / 330 core Shader Bodies
    // ------------------------------------------------------------------

    private const string MeshVertexBody = """
layout(location = 0) in vec3 aPos;
layout(location = 1) in vec3 aNormal;

uniform mat4 uMvp;
uniform mat4 uModel;
uniform mat4 uNormalMat;

out vec3 vWorldPos;
out vec3 vWorldNormal;

void main()
{
    vec4 wp = uModel * vec4(aPos, 1.0);
    vWorldPos = wp.xyz;
    vWorldNormal = mat3(uNormalMat) * aNormal;
    gl_Position = uMvp * vec4(aPos, 1.0);
}
""";

    private const string MeshFragmentBody = """
in vec3 vWorldPos;
in vec3 vWorldNormal;

uniform vec3 uCameraPos;
uniform vec3 uBaseColor;
uniform vec3 uTintColor;
uniform float uTintStrength;
uniform vec3 uKeyLightPos;
uniform vec3 uRimLightPos;
uniform vec3 uAmbientTop;
uniform vec3 uAmbientBottom;

out vec4 FragColor;

void main()
{
    vec3 N = normalize(vWorldNormal);
    if (!gl_FrontFacing)
        N = -N;

    vec3 V = normalize(uCameraPos - vWorldPos);
    float t = clamp(uTintStrength, 0.0, 1.0);
    vec3 albedo = mix(uBaseColor, uTintColor, t);

    // Hemisphere ambient lighting
    float hemi = clamp(N.z * 0.5 + 0.5, 0.0, 1.0);
    vec3 ambient = mix(uAmbientBottom, uAmbientTop, hemi) * albedo;

    // Warm studio key light (front-right)
    vec3 L0 = normalize(uKeyLightPos - vWorldPos);
    vec3 H0 = normalize(L0 + V);
    float diff0 = max(dot(N, L0), 0.0);
    float spec0 = pow(max(dot(N, H0), 0.0), 42.0);
    vec3 keyColor = vec3(0.94, 0.91, 0.86);
    vec3 keyLight = diff0 * keyColor * albedo * 0.82 + spec0 * vec3(0.36, 0.38, 0.42);

    // Cool studio rim/fill light (back-left)
    vec3 L1 = normalize(uRimLightPos - vWorldPos);
    vec3 H1 = normalize(L1 + V);
    float diff1 = max(dot(N, L1), 0.0);
    float spec1 = pow(max(dot(N, H1), 0.0), 28.0);
    vec3 rimColor = vec3(0.45, 0.64, 0.90);
    vec3 rimLight = diff1 * rimColor * albedo * 0.44 + spec1 * vec3(0.20, 0.28, 0.40);

    // Subtle fresnel rim accent when hovered, dragged, or stalled
    float fresnel = pow(1.0 - max(dot(N, V), 0.0), 3.0);
    vec3 rimGlow = uTintColor * (fresnel * t * 0.35);

    vec3 color = clamp(ambient + keyLight + rimLight + rimGlow, 0.0, 1.0);
    FragColor = vec4(color, 1.0);
}
""";

    private const string PickVertexBody = """
layout(location = 0) in vec3 aPos;

uniform mat4 uMvp;

void main()
{
    gl_Position = uMvp * vec4(aPos, 1.0);
}
""";

    private const string PickFragmentBody = """
uniform vec4 uPickColor;

out vec4 FragColor;

void main()
{
    FragColor = uPickColor;
}
""";

    private const string UnlitVertexBody = """
layout(location = 0) in vec3 aPos;
layout(location = 1) in vec3 aColor;

uniform mat4 uMvp;

out vec3 vColor;

void main()
{
    vColor = aColor;
    gl_Position = uMvp * vec4(aPos, 1.0);
}
""";

    private const string UnlitFragmentBody = """
in vec3 vColor;

out vec4 FragColor;

void main()
{
    FragColor = vec4(vColor, 1.0);
}
""";
}
