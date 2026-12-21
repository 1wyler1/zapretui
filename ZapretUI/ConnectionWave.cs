using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ZapretUI;

public sealed class ConnectionWave : FrameworkElement
{
    public enum Mode { Idle, Testing, Online }
    public bool Backdrop { get; set; }
    private Mode _mode;
    private bool _ticking;
    private bool _motionEnabled = true;
    internal bool MotionEnabled
    {
        get => _motionEnabled;
        set
        {
            if (_motionEnabled == value) return;
            _motionEnabled = value;
            if (!value)
            {
                Transition(WarmthProperty, _mode == Mode.Testing ? 1 : 0, 0);
                Transition(AmountProperty, _mode == Mode.Idle ? 0 : 1, 0);
            }
            UpdateClock();
        }
    }

    private const int AnimationFps = 60;
    private const double Period = 16;
    private const double LagSeconds = .34;

    private static readonly DependencyProperty PhaseProperty = AnimatedValue("Phase");
    private static readonly DependencyProperty WarmthProperty = AnimatedValue("Warmth");
    private static readonly DependencyProperty AmountProperty = AnimatedValue("Amount", (d,e) =>
    {
        if ((double)e.NewValue == 0) ((ConnectionWave)d).UpdateClock();
    });

    private static DependencyProperty AnimatedValue(string name, PropertyChangedCallback? changed = null) =>
        DependencyProperty.Register(name, typeof(double), typeof(ConnectionWave),
            new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender, changed));

    private readonly Pen[] _pens = Enumerable.Range(0,30)
        .Select(_ => new Pen(new SolidColorBrush(), .85)).ToArray();
    private readonly RadialGradientBrush _glow = new();
    private readonly RadialGradientBrush _halo = new();
    private readonly SolidColorBrush _spark = new();
    private (double amount, double warmth) _palette = (-1,-1);

    public ConnectionWave()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        IsVisibleChanged += (_, _) => UpdateClock();
        Unloaded += (_, _) => StopClock();
        Loaded += (_, _) => UpdateClock();
    }

    private static Color Mix(Color a, Color b, double t)
    {
        byte Blend(byte x, byte y) => (byte)Math.Round(x + (y-x)*t);
        return Color.FromArgb(Blend(a.A,b.A), Blend(a.R,b.R), Blend(a.G,b.G), Blend(a.B,b.B));
    }

    private Color _wave, _accent, _highlight;

    internal void SetColors(Color wave, Color accent, Color highlight)
    {
        (_wave, _accent, _highlight) = (wave, accent, highlight);
        _palette = (-1, -1);
        InvalidateVisual();
    }

    private void UpdatePalette(double amount, double warmth)
    {
        if (_palette == (amount,warmth)) return;
        _palette = (amount,warmth);
        var tint = Mix(_accent,Color.FromRgb(255,155,39),warmth);
        var highlight = Mix(_highlight,Color.FromRgb(255,220,133),warmth);
        _glow.GradientStops.Clear();
        _glow.GradientStops.Add(new GradientStop(tint,0));
        _glow.GradientStops.Add(new GradientStop(Color.FromArgb(0,tint.R,tint.G,tint.B),1));
        _halo.GradientStops = _glow.GradientStops;
        _halo.Opacity = Backdrop ? .085*amount : .15 + .12*amount;
        _spark.Color = Mix(Colors.MintCream,Color.FromRgb(255,241,190),warmth);
        for(int i=0;i<_pens.Length;i++)
        {
            double v=i/29d;
            var color=Backdrop ? tint : Mix(Mix(_wave,_accent,v),tint,amount);
            if (i%10==0 || i==29) color=Mix(color,highlight,.56);
            color.A = Backdrop ? (byte)((12+i*1.16)*amount) :
                (byte)((i%10==0 || i==29 ? 178 : 77+33*v) * (.78+.22*amount));
            ((SolidColorBrush)_pens[i].Brush).Color = color;
        }
    }

    private void Transition(DependencyProperty property, double target, int ms)
    {
        if (!MotionEnabled)
        {
            BeginAnimation(property, null);
            SetValue(property, target);
            return;
        }
        double current = (double)GetValue(property);
        var ease = new DoubleAnimation(current,target,TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Timeline.SetDesiredFrameRate(ease, AnimationFps);
        BeginAnimation(property,ease);
    }

    public void SetMode(Mode mode)
    {
        if (_mode == mode) return;
        _mode = mode;
        // Keep moving through the entire return to rest, including interrupted transitions.
        if (mode != Mode.Idle)
        {
            double warmth = mode == Mode.Testing ? 1 : 0;
            if ((double)GetValue(AmountProperty)==0)
            {
                BeginAnimation(WarmthProperty,null);
                SetValue(WarmthProperty,warmth);
            }
            else Transition(WarmthProperty,warmth,650);
        }
        Transition(AmountProperty,mode == Mode.Idle ? 0 : 1,mode == Mode.Idle ? 960 : (Backdrop ? 980 : 780));
        UpdateClock();
    }

    private void StopClock()
    {
        if (!_ticking) return;
        _ticking = false;
        double phase = (double)GetValue(PhaseProperty);
        BeginAnimation(PhaseProperty, null);
        SetValue(PhaseProperty, phase % Math.Tau);
    }

    public void UpdateClock()
    {
        if (!MotionEnabled || SystemParameters.HighContrast || (Backdrop && _mode == Mode.Idle && (double)GetValue(AmountProperty)==0) ||
            !IsLoaded || !IsVisible || Window.GetWindow(this)?.WindowState == WindowState.Minimized)
        {
            StopClock();
            return;
        }
        if (_ticking) return;
        _ticking = true;
        double start = (double)GetValue(PhaseProperty);
        var cycle = new DoubleAnimation(start, start+Math.Tau, TimeSpan.FromSeconds(Period)) { RepeatBehavior=RepeatBehavior.Forever };
        // WPF can drive this timeline at 300 Hz on high-refresh displays.
        // Limit updates at the clock, before the geometry and render work are queued.
        Timeline.SetDesiredFrameRate(cycle, AnimationFps);
        BeginAnimation(PhaseProperty,cycle);
    }

    private static double Angle(double u, double phase) => 5.4*u - 6*phase;
    private static double Overtone(double angle) => .32*Math.Sin(1.5*angle);
    private const double Spread = 2.9;

    // Samples shared by all strands in a frame. Reuse the point buffers between frames.
    private readonly List<Point> _vertices = new(144);
    private double _tolerance;
    private const int SignalSamples = 144;
    private readonly Point[] _signalPoints = new Point[SignalSamples];
    private const int Samples = 64;
    private readonly Point[] _points = new Point[Samples];

    // These samples depend only on strand/column indices, never on time or window size.
    private static readonly (double X, double Envelope)[] SignalColumns =
        Enumerable.Range(0, SignalSamples + 1).Select(j =>
        {
            double x = (double)j / SignalSamples * Math.Tau;
            double wave = Math.Sin(x + .22);
            return (x, .34 + .66 * wave * wave);
        }).ToArray();
    private static readonly (double Sin, double Cos, double Twist)[] SignalStrands =
        Enumerable.Range(0, 30).Select(i =>
        {
            double v = i / 29d;
            var (sin, cos) = Math.SinCos(3.35*v-.9);
            return (sin, cos, Math.Sin(v*Math.Tau));
        }).ToArray();
    private static readonly (double Sin, double Cos)[] BackdropStrands =
        Enumerable.Range(0, 30).Select(i => Math.SinCos(Spread * (i / 29d))).ToArray();

    private void DrawBackdrop(DrawingContext dc, double w, double h, double amount, double phase)
    {
        phase -= Math.Tau * LagSeconds / Period;
        // Factor sin(angle + offset) so all 30 strands share one set of samples per frame.
        Span<(double baseline, double sin, double cos)> columns = stackalloc (double, double, double)[Samples];
        for (int j = 0; j < Samples; j++)
        {
            double u = (j + 1d) / Samples;
            double angle = Angle(u,phase);
            var (sin, cos) = Math.SinCos(angle);
            double amplitude = .21*Math.Sin(2.6*u);
            columns[j] = (1.12 - .48*u + amplitude*Overtone(angle), amplitude*sin, amplitude*cos);
        }

        for (int i = 0; i < 30; i++)
        {
            double v = i / 29d;
            var (sin, cos) = BackdropStrands[i];
            for (int j = 0; j < Samples; j++)
            {
                double u = (j + 1d) / Samples;
                var col = columns[j];
                double y = col.baseline - .36*u*u*v + col.sin*cos + col.cos*sin;
                _points[j] = new Point(w*u, h*(1.03 + (y-1.03)*amount));
            }
            var curve = new StreamGeometry();
            using (var path = curve.Open())
            {
                var start = new Point(0,h*(1.03 + .09*amount));
                path.BeginFigure(start, false, false);
            }
            curve.Freeze();
            dc.DrawGeometry(null, _pens[i], curve);
        }
    }

    // Share one set of samples across the luminous strands. Both endpoints
    // of a phase cycle have identical geometry, including the moving highlights.
    private void DrawSignal(DrawingContext dc, double w, double h, double amount, double phase)
    {
        Span<(double center, double a, double b, double twist)> samples =
            stackalloc (double, double, double, double)[SignalSamples + 1];
        for (int j=0; j<=SignalSamples; j++)
        {
            var (x, envelope) = SignalColumns[j];
            double swell = (.75 + .23*amount) * envelope;
            double angle = 2.15*x - 2*phase + .5*Math.Sin(x - phase);
            var (sin,cos) = Math.SinCos(angle);
            samples[j] = (.51 + .085*Math.Sin(1.48*x-phase+.6) + .038*Math.Cos(3*x+phase),
                .275*swell*sin, .30*swell*cos, .073*Math.Sin(2.7*x-3*phase));
        }
        dc.DrawEllipse(_halo,null,new Point(w*.5,h*.52),w*.56,h*.55);
        for (int i=0;i<30;i++)
        {
            var (sin, cos, twist) = SignalStrands[i];
            Point first=default;
            for (int j=0;j<=SignalSamples;j++)
            {
                var s=samples[j];
                var pt=new Point(w*j/SignalSamples, h*(s.center+s.a*cos+s.b*sin+s.twist*twist));
                if (j==0) first=pt;
                else _signalPoints[j-1]=pt;
            }
            var curve=new StreamGeometry();
            using (var path=curve.Open())
            {
                path.BeginFigure(first,false,false);
                Services.WavePath.Simplify(first, _signalPoints, _tolerance, _vertices);
                path.PolyLineTo(_vertices, true, true);
            }
            curve.Freeze();
            dc.DrawGeometry(null,_pens[i],curve);
            if(i%4!=0) continue;
            double pos=((phase/Math.Tau*(1+i%3) + i*.317 + .06)%1)*SignalSamples;
            int k=Math.Min((int)pos,SignalSamples-1);
            var start=k==0?first:_signalPoints[k-1];
            var dot=start+(_signalPoints[k]-start)*(pos-k);
            double radius=1.2+.65*amount;
            dc.DrawEllipse(_glow,null,dot,6*radius,6*radius);
            dc.DrawEllipse(_spark,null,dot,radius,radius);
        }
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var dc = drawingContext;
        double w=ActualWidth, h=ActualHeight;
        double amount=(double)GetValue(AmountProperty);
        if (w<=0 || h<=0 || (Backdrop && amount==0)) return;
        _tolerance = .24 / VisualTreeHelper.GetDpi(this).DpiScaleY;
        UpdatePalette(amount,(double)GetValue(WarmthProperty));
        double phase=(double)GetValue(PhaseProperty);
        if (!Backdrop) { DrawSignal(dc,w,h,amount,phase); return; }
        dc.DrawEllipse(_halo,null,new Point(w*.83,h*.86),w*.81,h*.86);
        DrawBackdrop(dc,w,h,amount,phase);
    }
}
