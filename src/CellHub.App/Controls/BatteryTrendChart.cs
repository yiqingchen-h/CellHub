using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CellHub.Core.Abstractions;
using CellHub.Core.Models;

namespace CellHub.App.Controls;

/// <summary>
/// Material Design 3 极简中性风格原生矢量交互式电量趋势图：
/// - 充/放电分段着色与柔和渐变面积填充
/// - 长休眠/关机间隙（>4h）虚线衔接，真实反映采样连续性
/// - 低电量阈值警戒虚线
/// - 鼠标悬停实时吸附最近采样点，绘制垂直准星、高亮节点与圆角 Tooltip 浮标
/// </summary>
public sealed class BatteryTrendChart : FrameworkElement
{
    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(
        nameof(Points),
        typeof(IReadOnlyList<BatteryHistoryPoint>),
        typeof(BatteryTrendChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnDataChanged));

    public static readonly DependencyProperty RangeProperty = DependencyProperty.Register(
        nameof(Range),
        typeof(BatteryChartRange),
        typeof(BatteryTrendChart),
        new FrameworkPropertyMetadata(BatteryChartRange.Last24Hours, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LowThresholdProperty = DependencyProperty.Register(
        nameof(LowThreshold),
        typeof(int),
        typeof(BatteryTrendChart),
        new FrameworkPropertyMetadata(20, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<BatteryHistoryPoint>? Points
    {
        get => (IReadOnlyList<BatteryHistoryPoint>?)GetValue(PointsProperty);
        set => SetValue(PointsProperty, value);
    }

    public BatteryChartRange Range
    {
        get => (BatteryChartRange)GetValue(RangeProperty);
        set => SetValue(RangeProperty, value);
    }

    public int LowThreshold
    {
        get => (int)GetValue(LowThresholdProperty);
        set => SetValue(LowThresholdProperty, value);
    }

    private const double PadLeft = 42;
    private const double PadRight = 18;
    private const double PadTop = 16;
    private const double PadBottom = 28;

    private List<(Point ScreenPoint, BatteryHistoryPoint Data)> _mappedPoints = new();
    private int _hoveredIndex = -1;

    public BatteryTrendChart()
    {
        ClipToBounds = true;
        MouseMove += OnMouseMove;
        MouseLeave += OnMouseLeave;
    }

    private static void OnDataChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is BatteryTrendChart chart)
        {
            chart._hoveredIndex = -1;
            chart.InvalidateVisual();
        }
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_mappedPoints.Count == 0)
        {
            return;
        }

        var pos = e.GetPosition(this);
        var bestIdx = -1;
        var bestDist = double.MaxValue;

        for (var i = 0; i < _mappedPoints.Count; i++)
        {
            var dx = Math.Abs(_mappedPoints[i].ScreenPoint.X - pos.X);
            if (dx < bestDist)
            {
                bestDist = dx;
                bestIdx = i;
            }
        }

        var nextIdx = bestDist <= 36 ? bestIdx : -1;
        if (nextIdx != _hoveredIndex)
        {
            _hoveredIndex = nextIdx;
            InvalidateVisual();
        }
    }

    private void OnMouseLeave(object sender, MouseEventArgs e)
    {
        if (_hoveredIndex != -1)
        {
            _hoveredIndex = -1;
            InvalidateVisual();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 80 || height < 80)
        {
            return;
        }

        var plotW = Math.Max(10, width - PadLeft - PadRight);
        var plotH = Math.Max(10, height - PadTop - PadBottom);
        var plotRect = new Rect(PadLeft, PadTop, plotW, plotH);

        // 透明命中区，确保鼠标移动事件在整个画布生效
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var textPrimary = ResolveBrush("M3TextPrimaryBrush", Color.FromRgb(0x18, 0x18, 0x1B));
        var textMuted = ResolveBrush("M3TextMutedBrush", Color.FromRgb(0x8C, 0x8C, 0x96));
        var gridBrush = ResolveBrush("M3BorderBrush", Color.FromRgb(0xE4, 0xE4, 0xE7));
        var cardBrush = ResolveBrush("M3CardBrush", Colors.White);

        var gridPen = new Pen(gridBrush, 1.0);
        gridPen.Freeze();

        // 1) Y 轴刻度与水平细网格线（0 / 25 / 50 / 75 / 100）
        foreach (var pct in new[] { 0, 25, 50, 75, 100 })
        {
            var y = PadTop + plotH * (1.0 - pct / 100.0);
            dc.DrawLine(gridPen, new Point(PadLeft, y), new Point(PadLeft + plotW, y));

            var label = CreateText($"{pct}%", 10.5, textMuted, dpi);
            dc.DrawText(label, new Point(PadLeft - label.Width - 8, y - label.Height / 2));
        }

        // 2) 低电量警戒参考虚线
        var clampedThreshold = Math.Clamp(LowThreshold, 5, 50);
        var lowY = PadTop + plotH * (1.0 - clampedThreshold / 100.0);
        var lowPen = new Pen(new SolidColorBrush(Color.FromArgb(145, 239, 68, 68)), 1.0)
        {
            DashStyle = new DashStyle(new[] { 4.0, 4.0 }, 0)
        };
        lowPen.Freeze();
        dc.DrawLine(lowPen, new Point(PadLeft, lowY), new Point(PadLeft + plotW, lowY));

        var rawPoints = Points;
        _mappedPoints.Clear();

        if (rawPoints is null || rawPoints.Count == 0)
        {
            var emptyText = CreateText("该时间范围内暂无历史电量记录，使用一段时间后将自动绘制曲线", 12.5, textMuted, dpi);
            dc.DrawText(emptyText, new Point(PadLeft + (plotW - emptyText.Width) / 2, PadTop + (plotH - emptyText.Height) / 2));
            return;
        }

        // 3) 计算时间轴起止范围
        var nowUtc = DateTimeOffset.UtcNow;
        var span = Range switch
        {
            BatteryChartRange.Last7Days => TimeSpan.FromDays(7),
            BatteryChartRange.Last30Days => TimeSpan.FromDays(30),
            _ => TimeSpan.FromHours(24)
        };
        var endUtc = rawPoints[^1].TimestampUtc > nowUtc ? rawPoints[^1].TimestampUtc : nowUtc;
        var startUtc = endUtc - span;
        var totalSec = Math.Max(1.0, (endUtc - startUtc).TotalSeconds);

        // X 轴时间刻度（4 等分）
        for (var i = 0; i <= 4; i++)
        {
            var t = startUtc + TimeSpan.FromSeconds(totalSec * i / 4.0);
            var x = PadLeft + plotW * i / 4.0;
            var local = t.ToLocalTime();
            var fmt = Range == BatteryChartRange.Last24Hours ? local.ToString("HH:mm") : local.ToString("MM-dd");
            var label = CreateText(fmt, 10.5, textMuted, dpi);
            var lx = i == 0 ? x : (i == 4 ? x - label.Width : x - label.Width / 2);
            dc.DrawText(label, new Point(lx, PadTop + plotH + 8));
        }

        // 映射采样点到屏幕坐标（过多时按像素步长轻量抽稀保证丝滑）
        var sampled = DownsampleIfNeeded(rawPoints, 260);
        foreach (var pt in sampled)
        {
            var ratioX = Math.Clamp((pt.TimestampUtc - startUtc).TotalSeconds / totalSec, 0.0, 1.0);
            var x = PadLeft + plotW * ratioX;
            var y = PadTop + plotH * (1.0 - Math.Clamp(pt.Percentage, 0, 100) / 100.0);
            _mappedPoints.Add((new Point(x, y), pt));
        }

        if (_mappedPoints.Count == 1)
        {
            var only = _mappedPoints[0];
            var dotBrush = only.Data.ChargingState == ChargingState.Charging
                ? new SolidColorBrush(Color.FromRgb(16, 185, 129))
                : textPrimary;
            dc.DrawEllipse(dotBrush, new Pen(cardBrush, 2), only.ScreenPoint, 5, 5);
            DrawHoverTooltip(dc, only, plotRect, textPrimary, textMuted, cardBrush, gridBrush, dpi);
            return;
        }

        // 4) 分段绘制柔和渐变面积与折线（充电段翡翠绿、放电段中性高对比、长休眠间隙虚线衔接）
        var dischargeColor = textPrimary is SolidColorBrush sb ? sb.Color : Color.FromRgb(0x18, 0x18, 0x1B);
        var chargeColor = Color.FromRgb(16, 185, 129);

        var dischargePen = new Pen(new SolidColorBrush(dischargeColor), 2.2) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        var chargePen = new Pen(new SolidColorBrush(chargeColor), 2.4) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        var gapPen = new Pen(new SolidColorBrush(Color.FromArgb(110, dischargeColor.R, dischargeColor.G, dischargeColor.B)), 1.3)
        {
            DashStyle = new DashStyle(new[] { 3.0, 4.0 }, 0)
        };
        dischargePen.Freeze();
        chargePen.Freeze();
        gapPen.Freeze();

        var dischargeFill = new LinearGradientBrush(
            Color.FromArgb(46, dischargeColor.R, dischargeColor.G, dischargeColor.B),
            Color.FromArgb(0, dischargeColor.R, dischargeColor.G, dischargeColor.B),
            new Point(0, 0), new Point(0, 1));
        var chargeFill = new LinearGradientBrush(
            Color.FromArgb(62, chargeColor.R, chargeColor.G, chargeColor.B),
            Color.FromArgb(0, chargeColor.R, chargeColor.G, chargeColor.B),
            new Point(0, 0), new Point(0, 1));
        dischargeFill.Freeze();
        chargeFill.Freeze();

        var baseY = PadTop + plotH;
        for (var i = 1; i < _mappedPoints.Count; i++)
        {
            var p0 = _mappedPoints[i - 1];
            var p1 = _mappedPoints[i];
            var dtHours = (p1.Data.TimestampUtc - p0.Data.TimestampUtc).TotalHours;

            if (dtHours > 4.0)
            {
                dc.DrawLine(gapPen, p0.ScreenPoint, p1.ScreenPoint);
                continue;
            }

            var isChargingSeg = p1.Data.ChargingState == ChargingState.Charging ||
                                (p1.Data.Percentage - p0.Data.Percentage >= 2 && p1.Data.ChargingState != ChargingState.Discharging);

            // 面积填充梯形
            var areaGeom = new StreamGeometry();
            using (var ctx = areaGeom.Open())
            {
                ctx.BeginFigure(new Point(p0.ScreenPoint.X, baseY), true, true);
                ctx.LineTo(p0.ScreenPoint, true, false);
                ctx.LineTo(p1.ScreenPoint, true, false);
                ctx.LineTo(new Point(p1.ScreenPoint.X, baseY), true, false);
            }

            areaGeom.Freeze();
            dc.DrawGeometry(isChargingSeg ? chargeFill : dischargeFill, null, areaGeom);
            dc.DrawLine(isChargingSeg ? chargePen : dischargePen, p0.ScreenPoint, p1.ScreenPoint);
        }

        // 在末尾绘制最新点高亮圆点
        var last = _mappedPoints[^1];
        var lastBrush = last.Data.ChargingState == ChargingState.Charging
            ? new SolidColorBrush(chargeColor)
            : new SolidColorBrush(dischargeColor);
        dc.DrawEllipse(lastBrush, new Pen(cardBrush, 2), last.ScreenPoint, 4.2, 4.2);

        // 5) 鼠标悬停十字准星与圆角浮标 Tooltip
        if (_hoveredIndex >= 0 && _hoveredIndex < _mappedPoints.Count)
        {
            var hovered = _mappedPoints[_hoveredIndex];
            var guidePen = new Pen(textMuted, 1.0) { DashStyle = new DashStyle(new[] { 3.0, 3.0 }, 0) };
            guidePen.Freeze();
            dc.DrawLine(guidePen, new Point(hovered.ScreenPoint.X, PadTop), new Point(hovered.ScreenPoint.X, PadTop + plotH));

            var nodeColor = hovered.Data.ChargingState == ChargingState.Charging ? chargeColor : dischargeColor;
            dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(60, nodeColor.R, nodeColor.G, nodeColor.B)), null, hovered.ScreenPoint, 9, 9);
            dc.DrawEllipse(new SolidColorBrush(nodeColor), new Pen(cardBrush, 2), hovered.ScreenPoint, 4.8, 4.8);

            DrawHoverTooltip(dc, hovered, plotRect, textPrimary, textMuted, cardBrush, gridBrush, dpi);
        }
    }

    private static void DrawHoverTooltip(
        DrawingContext dc,
        (Point ScreenPoint, BatteryHistoryPoint Data) item,
        Rect plotRect,
        Brush textPrimary,
        Brush textMuted,
        Brush cardBrush,
        Brush borderBrush,
        double dpi)
    {
        var stateLabel = item.Data.ChargingState switch
        {
            ChargingState.Charging => "充电中 ⚡",
            ChargingState.Full => "已充满",
            ChargingState.Discharging => "使用中",
            _ => "记录点"
        };

        var line1 = CreateText($"{item.Data.Percentage}%  ·  {stateLabel}", 12, textPrimary, dpi, FontWeights.SemiBold);
        var line2 = CreateText(item.Data.TimestampUtc.ToLocalTime().ToString("MM-dd HH:mm"), 10.5, textMuted, dpi);

        var boxW = Math.Max(line1.Width, line2.Width) + 20;
        var boxH = line1.Height + line2.Height + 14;

        var bx = item.ScreenPoint.X + 12;
        if (bx + boxW > plotRect.Right)
        {
            bx = item.ScreenPoint.X - boxW - 12;
        }

        bx = Math.Clamp(bx, plotRect.Left, Math.Max(plotRect.Left, plotRect.Right - boxW));
        var by = Math.Clamp(item.ScreenPoint.Y - boxH - 10, plotRect.Top, Math.Max(plotRect.Top, plotRect.Bottom - boxH));

        var rect = new Rect(bx, by, boxW, boxH);
        dc.DrawRoundedRectangle(cardBrush, new Pen(borderBrush, 1.0), rect, 10, 10);
        dc.DrawText(line1, new Point(bx + 10, by + 6));
        dc.DrawText(line2, new Point(bx + 10, by + 6 + line1.Height + 2));
    }

    private static List<BatteryHistoryPoint> DownsampleIfNeeded(IReadOnlyList<BatteryHistoryPoint> src, int maxPoints)
    {
        if (src.Count <= maxPoints)
        {
            return src.ToList();
        }

        var result = new List<BatteryHistoryPoint>(maxPoints);
        var step = (double)(src.Count - 1) / (maxPoints - 1);
        for (var i = 0; i < maxPoints; i++)
        {
            var idx = (int)Math.Round(i * step);
            result.Add(src[Math.Clamp(idx, 0, src.Count - 1)]);
        }

        return result;
    }

    private static Brush ResolveBrush(string key, Color fallback)
    {
        if (Application.Current?.Resources[key] is Brush b)
        {
            return b;
        }

        var solid = new SolidColorBrush(fallback);
        solid.Freeze();
        return solid;
    }

    private static FormattedText CreateText(string text, double fontSize, Brush brush, double dpi, FontWeight? weight = null)
    {
        return new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, weight ?? FontWeights.Normal, FontStretches.Normal),
            fontSize,
            brush,
            dpi);
    }
}
