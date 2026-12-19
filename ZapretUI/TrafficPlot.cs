using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ZapretUI.Services;

namespace ZapretUI;

public sealed class TrafficPlot : FrameworkElement
{
    private RatePoint[] _points = [];
    private double _end, _span;
    private Brush _down = Brushes.Turquoise, _up = Brushes.CornflowerBlue;
    private static readonly Typeface Face = new("Segoe UI");
    private static readonly Brush Gray = new SolidColorBrush(Color.FromRgb(146,168,181));
    private static readonly Pen GridPen = new(new SolidColorBrush(Color.FromArgb(34,174,205,222)),1);

    internal void Show(RatePoint[] points, double end, double span, Brush down, Brush up)
    {
        (_points, _end, _span, _down, _up) = (points, end, span, down, up);
        InvalidateVisual();
    }

    private RatePoint _hover;
    private RatePoint Hit(double cursor)
    {
        const double left = 44;
        double right = ActualWidth - 6;
        if (right <= left || cursor < left || cursor > right || _span <= 0) return default;
        double target = _end - _span * (right-cursor)/(right-left);
        // Points are ordered. Find the first interval ending at or after the cursor.
        int lo = 0, hi = _points.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (_points[mid].End < target) lo = mid + 1;
            else hi = mid;
        }
        return lo < _points.Length && target >= _points[lo].End - _points[lo].Seconds ? _points[lo] : default;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (Hit(e.GetPosition(this).X) != _hover) InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover.Seconds > 0) InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var dc = drawingContext;
        _hover = default;
        if (ActualWidth < 200 || ActualHeight < 60 || _span <= 0) return;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        void Label(string text, double x, double y, Brush brush, double align = 0, double size = 11)
        {
            var line = new FormattedText(text,CultureInfo.CurrentCulture,FlowDirection.LeftToRight,
                Face,size,brush,dpi);
            dc.DrawText(line,new Point(x - line.Width * align,y));
        }
        double left = 44, right = ActualWidth - 6, top = 10, bottom = ActualHeight - 23;
        double peak = .1;
        foreach (var point in _points) peak = Math.Max(peak, Math.Max(point.Down, point.Up));
        double unit = Math.Pow(10, Math.Floor(Math.Log10(peak)));
        double ceiling = Math.Ceiling(peak * 1.05 / unit * 2) * unit / 2;
        double X(double time) => left + (right-left) * (1 + (time - _end) / _span);
        double Y(double rate) => bottom - rate / ceiling * (bottom-top);
        for (int i=0; i<=3; i++)
        {
            double value = ceiling * i / 3;
            Label(value.ToString(ceiling < 1 ? "0.##" : "0.#", CultureInfo.CurrentCulture),left-9,Y(value)-8,Gray,1);
            dc.DrawLine(GridPen,new Point(left,Y(value)),new Point(right,Y(value)));
        }
        for (int i=0; i<=4; i++)
        {
            double ago = _span * (4-i) / 4;
            double x = X(_end-ago);
            string label = i == 4 ? UiText.Get("Сейчас") : "−" + TimeSpan.FromSeconds(ago).ToString(@"mm\:ss", CultureInfo.InvariantCulture);
            Label(label,x,bottom+6,Gray,i==0 ? 0 : i==4 ? 1 : .5);
        }
        if (_points.Length == 0)
        {
            Label(UiText.Get("Нет замеров"), (left+right)/2,(top+bottom)/2-8,Gray,.5,13);
            return;
        }

        void Series(bool down, Brush brush)
        {
            var pen = new Pen(brush,1.8) { LineJoin = PenLineJoin.Round };
            var color = ((SolidColorBrush)brush).Color;
            var fill = new LinearGradientBrush(Color.FromArgb(72,color.R,color.G,color.B),
                Color.FromArgb(3,color.R,color.G,color.B),90);
            double Rate(RatePoint p) => down ? p.Down : p.Up;
            for (int first=0; first<_points.Length;)
            {
                int last = first;
                while (last+1<_points.Length && _points[last+1].End - _points[last+1].Seconds - _points[last].End < .01) last++;
                double startX = Math.Max(left,X(_points[first].End - _points[first].Seconds));
                var shape = new StreamGeometry();
                using (var ctx = shape.Open())
                {
                    ctx.BeginFigure(new(startX,bottom),true,false);
                    ctx.LineTo(new(startX,Y(Rate(_points[first]))),false,false);
                    for (int i=first;i<=last;i++)
                        ctx.LineTo(new(X(_points[i].End),Y(Rate(_points[i]))),true,false);
                    ctx.LineTo(new(X(_points[last].End),bottom),false,false);
                }
                shape.Freeze();
                dc.DrawGeometry(fill,pen,shape);
                first = last+1;
            }
            var latest = _points[^1];
            if (_end-latest.End < .1) dc.DrawEllipse(brush,null,new(X(latest.End),Y(Rate(latest))),3,3);
        }
        Series(true,_down);
        Series(false,_up);

        if (!IsMouseOver) return;
        var hit = _hover = Hit(Mouse.GetPosition(this).X);
        if (hit.Seconds <= 0) return;
        double cx = X(hit.End);
        dc.DrawLine(new Pen(Gray,1),new(cx,top),new(cx,bottom));
        dc.DrawEllipse(_down,null,new(cx,Y(hit.Down)),4,4);
        dc.DrawEllipse(_up,null,new(cx,Y(hit.Up)),4,4);
        double box = cx > right-175 ? cx-169 : cx+10;
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(12,18,26)),GridPen,new Rect(box,3,158,68),8,8);
        Label(UiText.Format($"−{_end-hit.End:0} с   ·   Мбит/с"),box+11,8,Gray);
        Label(UiText.Format($"↓  Приём    {hit.Down:0.##}"),box+11,25,_down,0,12);
        Label(UiText.Format($"↑  Отдача   {hit.Up:0.##}"),box+11,44,_up,0,12);
    }
}