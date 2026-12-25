using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using RpHand.Core.Constants;
using RpHand.Core.Models;
using RpHand.Core.Services;

namespace RpHand.Studio.Rendering;

/// <summary>
/// Graceful 2D Skia-backed schematic hand fallback displayed automatically when OpenGL
/// initialization fails or hardware acceleration is unavailable (VM / RDP / headless).
/// Supports real-time joint angles, stall/hover highlights, Left/Right mirroring, and drag control.
/// </summary>
public sealed class SkiaHandFallbackControl : Control
{
    private const double DragPixelsFullStroke = 150.0;
    private const double DragEmitIntervalSec = 0.025;
    private const int DragDeadbandCounts = 15;

    private readonly int[] _positions = new int[HandConstants.NumAxes];
    private readonly double[] _anglesDeg = new double[HandConstants.NumAxes];
    private readonly bool[] _stalled = new bool[HandConstants.NumAxes];
    private readonly int[] _stallDirs = new int[HandConstants.NumAxes];

    // Hit-test rectangles in control coordinates updated each Render pass
    private readonly Rect[] _axisHitBoxes = new Rect[HandConstants.NumAxes];

    private string _direction = "Right";
    private string _modelKey = "DH116S";
    private string _themeKey = "modern_blue";
    private bool _showGrid = true;
    private string _fallbackReason = string.Empty;

    private int? _hoverAxis;
    private int? _externalHoverAxis;
    private int? _draggingAxis;

    private Point _lastPointerPos;
    private double _dragVirtualPos;
    private int _dragLastCmdPos = -1;
    private long _dragLastEmitTick;

    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly Cursor ArrowCursor = new(StandardCursorType.Arrow);

    public event EventHandler<(int AxisIdx, int TargetPos)>? AxisDragged;
    public event EventHandler<int?>? AxisHovered;
    public event EventHandler<int?>? DraggingAxisChanged;

    public SkiaHandFallbackControl()
    {
        ClipToBounds = true;
    }

    public void SetModel(UrdfModel? model)
    {
        if (model is not null)
        {
            _modelKey = string.IsNullOrWhiteSpace(model.ModelKey) ? "DH116S" : model.ModelKey;
            _direction = string.Equals(model.Direction, "Left", StringComparison.OrdinalIgnoreCase) ? "Left" : "Right";
        }
        InvalidateVisual();
    }

    public void SetDirection(string direction)
    {
        _direction = string.Equals(direction?.Trim(), "left", StringComparison.OrdinalIgnoreCase) ? "Left" : "Right";
        InvalidateVisual();
    }

    public void SetFallbackReason(string? reason)
    {
        _fallbackReason = (reason ?? string.Empty).Trim();
        InvalidateVisual();
    }

    public void SetShowGrid(bool show)
    {
        if (_showGrid == show) return;
        _showGrid = show;
        InvalidateVisual();
    }

    public void SetTheme(string themeKey)
    {
        string normalized = (themeKey ?? "modern_blue").Trim().ToLowerInvariant();
        if (normalized is not ("modern_light" or "modern_dark"))
            normalized = "modern_blue";
        if (string.Equals(_themeKey, normalized, StringComparison.Ordinal))
            return;
        _themeKey = normalized;
        InvalidateVisual();
    }

    public void SetHoveredAxis(int? axisIdx)
    {
        int? normalized = axisIdx is >= 0 and < HandConstants.NumAxes ? axisIdx : null;
        if (_externalHoverAxis == normalized)
            return;
        _externalHoverAxis = normalized;
        InvalidateVisual();
    }

    public void UpdateState(HandSnapshot snap)
    {
        bool changed = false;
        for (int i = 0; i < HandConstants.NumAxes; i++)
        {
            int pos = i < snap.Positions.Length ? snap.Positions[i] : 0;
            double ang = i < snap.Angles.Length ? snap.Angles[i] : 0.0;
            bool st = i < snap.Stalled.Length && snap.Stalled[i];
            int sdir = i < snap.StallDirs.Length ? snap.StallDirs[i] : 0;

            if (_positions[i] != pos ||
                Math.Abs(_anglesDeg[i] - ang) > 1e-2 ||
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

        if (_draggingAxis is int ax && ax >= 0 && ax < HandConstants.NumAxes && _stalled[ax])
        {
            int sdir = _stallDirs[ax];
            double actualPos = _positions[ax];
            if ((sdir >= 0 && _dragVirtualPos > actualPos) || (sdir < 0 && _dragVirtualPos < actualPos))
                _dragVirtualPos = actualPos;
        }

        if (changed)
            InvalidateVisual();
    }

    public void Retranslate() => InvalidateVisual();

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w <= 4 || h <= 4)
            return;

        bool isLight = _themeKey == "modern_light";
        bool isDark = _themeKey == "modern_dark";

        // 1. Studio gradient background
        Color bgTop = isLight
            ? Color.FromRgb(235, 240, 247)
            : (isDark ? Color.FromRgb(30, 33, 41) : Color.FromRgb(28, 41, 64));
        Color bgBottom = isLight
            ? Color.FromRgb(206, 217, 230)
            : (isDark ? Color.FromRgb(15, 18, 23) : Color.FromRgb(13, 20, 36));

        var bgBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = [new GradientStop(bgTop, 0.0), new GradientStop(bgBottom, 1.0)],
        };
        context.FillRectangle(bgBrush, new Rect(0, 0, w, h));

        // 2. Subtle reference grid
        if (_showGrid)
        {
            Color gridCol = isLight
                ? Color.FromArgb(48, 100, 116, 139)
                : Color.FromArgb(36, 148, 163, 184);
            var gridPen = new Pen(new SolidColorBrush(gridCol), 1.0);
            double step = Math.Max(24.0, Math.Min(w, h) / 14.0);
            for (double x = step; x < w; x += step)
                context.DrawLine(gridPen, new Point(x, 0), new Point(x, h));
            for (double y = step; y < h; y += step)
                context.DrawLine(gridPen, new Point(0, y), new Point(w, y));
        }

        // 3. Layout coordinates for 2D schematic hand (mirrored for Left vs Right)
        double cx = w * 0.5;
        double cy = h * 0.56;
        double unit = Math.Min(w, h) * 0.26;
        double mirror = string.Equals(_direction, "Left", StringComparison.OrdinalIgnoreCase) ? -1.0 : 1.0;

        Color palmFill = isLight ? Color.FromRgb(220, 227, 236) : Color.FromRgb(42, 54, 74);
        Color palmStroke = isLight ? Color.FromRgb(130, 148, 170) : Color.FromRgb(100, 125, 160);
        Color labelFg = isLight ? Color.FromRgb(30, 41, 59) : Color.FromRgb(226, 232, 240);
        Color mutedFg = isLight ? Color.FromRgb(71, 85, 105) : Color.FromRgb(148, 163, 184);

        // Wrist cuff
        var wristRect = new Rect(cx - unit * 0.42, cy + unit * 0.55, unit * 0.84, unit * 0.36);
        context.DrawRectangle(
            new SolidColorBrush(isLight ? Color.FromRgb(198, 208, 220) : Color.FromRgb(26, 35, 50)),
            new Pen(new SolidColorBrush(palmStroke), 1.5),
            new RoundedRect(wristRect, 8));

        // Palm body
        var palmRect = new Rect(cx - unit * 0.62, cy - unit * 0.52, unit * 1.24, unit * 1.12);
        context.DrawRectangle(
            new SolidColorBrush(palmFill),
            new Pen(new SolidColorBrush(palmStroke), 2.0),
            new RoundedRect(palmRect, 22));

        // 4. Four fingers: Index (axis 2), Middle (axis 3), Ring (axis 4), Pinky (axis 5)
        double[] fingerOffsetX = [-0.42, -0.14, 0.14, 0.42];
        double[] fingerBaseLen = [0.96, 1.06, 0.98, 0.78];

        for (int f = 0; f < 4; f++)
        {
            int axisIdx = f + 2;
            double ratio = Math.Clamp(_positions[axisIdx] / (double)HandConstants.PositionMax, 0.0, 1.0);
            double fx = cx + mirror * fingerOffsetX[f] * unit;
            double baseY = cy - unit * 0.50;
            double fullLen = fingerBaseLen[f] * unit;
            // Flexion shortens visible extended finger length and increases proximal curl indicator
            double extLen = fullLen * (1.0 - 0.62 * ratio);
            double fingerW = unit * 0.21;

            Color fill = ResolveAxisColor(axisIdx, activeDepth: 1);
            var fingerRect = new Rect(fx - fingerW * 0.5, baseY - extLen, fingerW, extLen + 6);
            var strokeBrush = new SolidColorBrush(isLight ? Color.FromRgb(51, 65, 85) : Color.FromRgb(203, 213, 225));

            context.DrawRectangle(new SolidColorBrush(fill), new Pen(strokeBrush, 1.6), new RoundedRect(fingerRect, fingerW * 0.45));

            // Knuckle joint dot & fingertip curl bar
            context.DrawEllipse(new SolidColorBrush(palmStroke), null, new Point(fx, baseY), 4.5, 4.5);
            double midY = baseY - extLen * 0.52;
            context.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(140, 15, 23, 42)), 1.5),
                new Point(fx - fingerW * 0.35, midY), new Point(fx + fingerW * 0.35, midY));

            // Hit box encompasses full reach so curled fingers stay easy to grab
            _axisHitBoxes[axisIdx] = new Rect(fx - fingerW * 0.72, baseY - fullLen - 12, fingerW * 1.44, fullLen + 26);

            DrawCenteredText(context, $"J{axisIdx + 1}", fx, baseY - extLen - 28, 11, labelFg, FontWeight.SemiBold);
            DrawCenteredText(context, string.Create(CultureInfo.InvariantCulture, $"{_anglesDeg[axisIdx]:F1}°"), fx, baseY - extLen - 14, 10, mutedFg, FontWeight.Normal);
        }

        // 5. Thumb: J1 Rotation (axis 0, metacarpal base) + J2 Flexion (axis 1, distal phalanx)
        double r0 = Math.Clamp(_positions[0] / (double)HandConstants.PositionMax, 0.0, 1.0);
        double r1 = Math.Clamp(_positions[1] / (double)HandConstants.PositionMax, 0.0, 1.0);

        Point thumbOrigin = new(cx - mirror * unit * 0.56, cy + unit * 0.16);
        double baseAngleRad = (-145.0 + r0 * 62.0) * (Math.PI / 180.0);
        double seg1Len = unit * 0.50;
        Point thumbMid = new(
            thumbOrigin.X + mirror * Math.Cos(baseAngleRad) * seg1Len,
            thumbOrigin.Y + Math.Sin(baseAngleRad) * seg1Len);

        double tipAngleRad = baseAngleRad + r1 * 0.85;
        double seg2Len = unit * (0.48 - 0.18 * r1);
        Point thumbTip = new(
            thumbMid.X + mirror * Math.Cos(tipAngleRad) * seg2Len,
            thumbMid.Y + Math.Sin(tipAngleRad) * seg2Len);

        double thumbStrokeW = Math.Max(14.0, unit * 0.21);
        var thumbJ1Pen = new Pen(new SolidColorBrush(ResolveAxisColor(0, activeDepth: 1)), thumbStrokeW, lineCap: PenLineCap.Round);
        var thumbJ2Pen = new Pen(new SolidColorBrush(ResolveAxisColor(1, activeDepth: 2)), thumbStrokeW * 0.88, lineCap: PenLineCap.Round);

        context.DrawLine(thumbJ1Pen, thumbOrigin, thumbMid);
        context.DrawLine(thumbJ2Pen, thumbMid, thumbTip);
        context.DrawEllipse(new SolidColorBrush(palmStroke), null, thumbOrigin, 5.5, 5.5);
        context.DrawEllipse(new SolidColorBrush(Color.FromRgb(241, 245, 249)), null, thumbMid, 4.5, 4.5);

        _axisHitBoxes[0] = InflateSegmentRect(thumbOrigin, thumbMid, thumbStrokeW * 0.75);
        _axisHitBoxes[1] = InflateSegmentRect(thumbMid, thumbTip, thumbStrokeW * 0.75);

        DrawCenteredText(context, string.Create(CultureInfo.InvariantCulture, $"J1 {_anglesDeg[0]:F1}°"), (thumbOrigin.X + thumbMid.X) * 0.5 - mirror * 28, (thumbOrigin.Y + thumbMid.Y) * 0.5 + 16, 10, labelFg, FontWeight.SemiBold);
        DrawCenteredText(context, string.Create(CultureInfo.InvariantCulture, $"J2 {_anglesDeg[1]:F1}°"), thumbTip.X - mirror * 18, thumbTip.Y - 22, 10, labelFg, FontWeight.SemiBold);

        // 6. Subtle fallback banner at top-left
        bool isEn = string.Equals(LocalizationService.Instance.CurrentLanguage, "en", StringComparison.OrdinalIgnoreCase);
        string title = isEn
            ? "2D Schematic Fallback (OpenGL unavailable)"
            : "2D 示意降级视图（OpenGL 不可用）";
        if (!string.IsNullOrEmpty(_fallbackReason))
            title += $" · {_fallbackReason}";

        var badgeBg = new SolidColorBrush(isLight ? Color.FromArgb(210, 255, 255, 255) : Color.FromArgb(185, 15, 23, 42));
        var badgeBorder = new Pen(new SolidColorBrush(Color.FromArgb(140, 245, 158, 11)), 1.0);
        var ft = new FormattedText(
            title,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            Typeface.Default,
            11,
            new SolidColorBrush(isLight ? Color.FromRgb(180, 83, 9) : Color.FromRgb(251, 191, 36)));

        var badgeRect = new Rect(12, 12, Math.Min(w - 24, ft.Width + 20), ft.Height + 10);
        context.DrawRectangle(badgeBg, badgeBorder, new RoundedRect(badgeRect, 6));
        context.DrawText(ft, new Point(22, 17));

        // Palm center model watermark
        DrawCenteredText(context, _modelKey, cx, cy + unit * 0.04, 12, mutedFg, FontWeight.SemiBold);
    }

    // ------------------------------------------------------------------
    // Interactive Drag & Hover on 2D Schematic Hand
    // ------------------------------------------------------------------

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
            return;

        Point pos = point.Position;
        int? hit = HitTestAxis(pos);
        if (hit is not int ax)
            return;

        _draggingAxis = ax;
        _hoverAxis = ax;
        _lastPointerPos = pos;
        _dragVirtualPos = _positions[ax];
        _dragLastCmdPos = _positions[ax];
        _dragLastEmitTick = 0;

        e.Pointer.Capture(this);
        Cursor = HandCursor;
        DraggingAxisChanged?.Invoke(this, ax);
        AxisHovered?.Invoke(this, ax);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);

        Point pos = e.GetPosition(this);
        if (_draggingAxis is int ax)
        {
            double dy = pos.Y - _lastPointerPos.Y;
            double dx = pos.X - _lastPointerPos.X;
            _lastPointerPos = pos;

            // Dragging downward flexes fingers; dragging inward rotates thumb J1
            double mirror = string.Equals(_direction, "Left", StringComparison.OrdinalIgnoreCase) ? -1.0 : 1.0;
            double deltaPx = ax == 0 ? (dx * mirror * 0.8 + dy * 0.4) : dy;
            double deltaCounts = deltaPx * ((HandConstants.PositionMax - HandConstants.PositionMin) / DragPixelsFullStroke);

            if (Math.Abs(deltaCounts) < 1e-6)
                return;

            bool isStalled = _stalled[ax];
            int sdir = _stallDirs[ax];
            double actualPos = _positions[ax];

            if (isStalled)
            {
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
            e.Handled = true;
            return;
        }

        int? hit = HitTestAxis(pos);
        if (hit != _hoverAxis)
        {
            _hoverAxis = hit;
            Cursor = hit.HasValue ? HandCursor : ArrowCursor;
            AxisHovered?.Invoke(this, hit);
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        FinishDrag(e.Pointer);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        FinishDrag(null);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_draggingAxis is null && _hoverAxis is not null)
        {
            _hoverAxis = null;
            Cursor = ArrowCursor;
            AxisHovered?.Invoke(this, null);
            InvalidateVisual();
        }
    }

    private void FinishDrag(IPointer? pointer)
    {
        if (_draggingAxis is int ax)
        {
            int targetPos = (int)Math.Round(_dragVirtualPos);
            if (!_stalled[ax] && Math.Abs(targetPos - _dragLastCmdPos) >= 2)
            {
                _dragLastCmdPos = targetPos;
                AxisDragged?.Invoke(this, (ax, targetPos));
            }
            _draggingAxis = null;
            DraggingAxisChanged?.Invoke(this, null);
            Cursor = _hoverAxis.HasValue ? HandCursor : ArrowCursor;
            InvalidateVisual();
        }

        if (pointer is not null && pointer.Captured == this)
            pointer.Capture(null);
    }

    private int? HitTestAxis(Point pt)
    {
        // Prefer distal thumb (axis 1) over proximal thumb (axis 0) if overlapping
        int[] order = [1, 0, 2, 3, 4, 5];
        foreach (int idx in order)
        {
            if (_axisHitBoxes[idx].Contains(pt))
                return idx;
        }
        return null;
    }

    private Color ResolveAxisColor(int axisIdx, int activeDepth)
    {
        if (_stalled[axisIdx])
            return Color.FromRgb(239, 68, 68);
        if (_draggingAxis == axisIdx)
            return Color.FromRgb(250, 204, 21);
        if (_hoverAxis == axisIdx || _externalHoverAxis == axisIdx)
            return Color.FromRgb(56, 189, 248);

        return activeDepth == 2
            ? Color.FromRgb(51, 184, 158)
            : Color.FromRgb(92, 148, 219);
    }

    private static Rect InflateSegmentRect(Point a, Point b, double pad)
    {
        double minX = Math.Min(a.X, b.X) - pad;
        double minY = Math.Min(a.Y, b.Y) - pad;
        double maxX = Math.Max(a.X, b.X) + pad;
        double maxY = Math.Max(a.Y, b.Y) + pad;
        return new Rect(minX, minY, Math.Max(1, maxX - minX), Math.Max(1, maxY - minY));
    }

    private static void DrawCenteredText(
        DrawingContext ctx,
        string text,
        double cx,
        double topY,
        double fontSize,
        Color color,
        FontWeight weight)
    {
        var ft = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default, FontStyle.Normal, weight),
            fontSize,
            new SolidColorBrush(color));
        ctx.DrawText(ft, new Point(cx - ft.Width * 0.5, topY));
    }
}
