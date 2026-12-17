using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Tongtu.App;

/// <summary>
/// 极简双曲线图：上行/下行速率随时间变化。
/// 纯自绘，不依赖第三方图表库，保持体积。
/// </summary>
public sealed class TrafficChart : Control
{
    private static readonly Color DefaultUpload = Color.Parse("#4FA8D8");
    private static readonly Color DefaultDownload = Color.Parse("#3FCB86");
    private static readonly Color DefaultGrid = Color.Parse("#252A35");
    private static readonly Color DefaultText = Color.Parse("#8A94A3");

    /// <summary>首个大数字区域的小图不需要刻度文字，否则会压在曲线上。</summary>
    public bool ShowLabels { get; set; } = true;

    /// <summary>颜色跟着主题走：从应用资源里取令牌，取不到用默认值。</summary>
    private static Color Resolve(string key, Color fallback)
    {
        // FB-360：显式传 ActualThemeVariant，别依赖 null 的解析语义，
        // 否则浅色主题可能拿到深色令牌（0 B/s 网格线在白底上黑得像边框）。
        if (Application.Current is { } app
            && app.TryGetResource(key, app.ActualThemeVariant, out var value)
            && value is ISolidColorBrush brush)
        {
            return brush.Color;
        }

        return fallback;
    }

    private double[] upload = Array.Empty<double>();
    private double[] download = Array.Empty<double>();

    public void SetData(double[] uploadRates, double[] downloadRates)
    {
        upload = uploadRates;
        download = downloadRates;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 4 || height <= 4)
        {
            return;
        }

        var uploadColor = Resolve("SeriesUp", DefaultUpload);
        var downloadColor = Resolve("SeriesDown", DefaultDownload);
        var gridColor = Resolve("ChartGrid", DefaultGrid);
        var textColor = Resolve("Ink3", DefaultText);

        var max = 0d;
        var hasData = false;
        foreach (var value in upload)
        {
            if (value > 0)
            {
                hasData = true;
            }

            if (value > max)
            {
                max = value;
            }
        }

        foreach (var value in download)
        {
            if (value > 0)
            {
                hasData = true;
            }

            if (value > max)
            {
                max = value;
            }
        }

        // 没有任何流量时，量程只用来画网格，刻度一律显示 0；
        // 以前量程默认 1024 再乘 1.15，空图顶部会写着「1.1 KB/s」，看着像有流量在跑。
        if (max <= 0)
        {
            max = 1024;
        }
        else
        {
            max *= 1.15;
        }

        if (!hasData && !ShowLabels)
        {
            // 迷你图（延迟缩略）没有采样时不画：空网格/空直线会被误读成已有一条数据
            return;
        }

        var gridPen = new Pen(new SolidColorBrush(gridColor), 1);
        const int rows = 4;
        for (var i = 0; i <= rows; i++)
        {
            var y = height * i / rows;
            context.DrawLine(gridPen, new Point(0, y), new Point(width, y));
        }

        // 没有任何流量时，量程只用来画网格，刻度一律显示 0；
        DrawSeries(context, upload, max, width, height, uploadColor);
        DrawSeries(context, download, max, width, height, downloadColor);

        if (!ShowLabels)
        {
            return;
        }

        var scaleBrush = new SolidColorBrush(textColor);
        FormattedText Scale(string text) => new(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface("Segoe UI"),
            10.5,
            scaleBrush);

        // 两个刻度共用最大值的单位，否则会出现「1 KB/s」压着「589 B/s」这种读不出比例的写法
        string Tick(double value) => max >= 1024 * 1024
            ? $"{value / 1024 / 1024:F1} MB/s"
            : max >= 1024
                ? $"{value / 1024:F1} KB/s"
                : $"{value:F0} B/s";

        if (hasData)
        {
            context.DrawText(Scale(Tick(max)), new Point(8, 6));
            context.DrawText(Scale(Tick(max / 2)), new Point(8, height / 2 - 12));
        }
        else
        {
            context.DrawText(Scale("0 B/s"), new Point(8, 6));

            var hint = new FormattedText(
                "暂无流量",
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface("Microsoft YaHei UI, Segoe UI"),
                14,
                new SolidColorBrush(Resolve("Ink2", textColor)));
            // FB-356：600px 高的图表区只放一行 10.5px 小字，空得像没画完；改成主副两行，主行给结论
            var hintSub = new FormattedText(
                "浏览器走一次 GitHub 就会实时显示",
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface("Microsoft YaHei UI, Segoe UI"),
                11.5,
                new SolidColorBrush(Resolve("Ink3", textColor)));
            var hintTop = height / 2 - (hint.Height + 6 + hintSub.Height) / 2;
            context.DrawText(hint, new Point(Math.Max(8, (width - hint.Width) / 2), hintTop));
            context.DrawText(hintSub, new Point(Math.Max(8, (width - hintSub.Width) / 2), hintTop + hint.Height + 6));
        }

        // X 轴补上中间刻度，60 秒的跨度才有参照
        context.DrawText(Scale("60 秒前"), new Point(8, height - 16));

        var middle = Scale("30 秒前");
        context.DrawText(middle, new Point(width / 2 - middle.Width / 2, height - 16));

        var right = Scale("现在");
        context.DrawText(right, new Point(width - right.Width - 8, height - 16));
    }

    private static string FormatRate(double bytesPerSecond)
    {
        if (bytesPerSecond < 1024)
        {
            return $"{bytesPerSecond:F0} B/s";
        }

        if (bytesPerSecond < 1024 * 1024)
        {
            return $"{bytesPerSecond / 1024:F0} KB/s";
        }

        return $"{bytesPerSecond / 1024 / 1024:F1} MB/s";
    }

    private static void DrawSeries(
        DrawingContext context,
        double[] values,
        double max,
        double width,
        double height,
        Color color)
    {
        if (values.Length < 2)
        {
            return;
        }

        var count = values.Length;
        var stepX = width / (count - 1);
        var top = 22d;
        var bottom = height - 22;
        var usable = Math.Max(1, bottom - top);

        var line = new StreamGeometry();
        using (var ctx = line.Open())
        {
            var started = false;
            for (var i = 0; i < count; i++)
            {
                var x = i * stepX;
                var y = bottom - Math.Clamp(values[i] / max, 0, 1) * usable;
                if (!started)
                {
                    ctx.BeginFigure(new Point(x, y), false);
                    started = true;
                }
                else
                {
                    ctx.LineTo(new Point(x, y));
                }
            }
        }

        var pen = new Pen(new SolidColorBrush(color), 1.8);
        context.DrawGeometry(null, pen, line);

        // 曲线下方淡淡的渐变，让两条线更容易区分
        var fill = new StreamGeometry();
        using (var ctx = fill.Open())
        {
            var started = false;
            for (var i = 0; i < count; i++)
            {
                var x = i * stepX;
                var y = bottom - Math.Clamp(values[i] / max, 0, 1) * usable;
                if (!started)
                {
                    ctx.BeginFigure(new Point(x, bottom), true);
                    ctx.LineTo(new Point(x, y));
                    started = true;
                }
                else
                {
                    ctx.LineTo(new Point(x, y));
                }
            }

            ctx.LineTo(new Point((count - 1) * stepX, bottom));
            ctx.EndFigure(true);
        }

        var fillBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(color, 0.05),
                new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 0.95),
            },
        };
        context.DrawGeometry(fillBrush, null, fill);
    }
}
