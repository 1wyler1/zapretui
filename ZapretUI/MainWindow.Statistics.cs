using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ZapretUI.Services;

namespace ZapretUI;

public partial class MainWindow
{
    private readonly Dictionary<string,TrafficHistory> _traffic = new();
    private readonly Dictionary<StrategyItem,(DateTime Time, StrategyTestResult Test)> _lastTests = new();
    private readonly DispatcherTimer _sampleTimer = new(DispatcherPriority.Background);
    private AdapterCounters[] _adapters = [];
    private string? _adapterId;
    private double _sampleTime;
    private int _rangeSeconds = 60;
    private bool _readingStats;
    private StrategyTestResult? _shownTest;
    private readonly SolidColorBrush _upload = new();

    private void StartStatistics()
    {
        _sampleTimer.Interval = TimeSpan.FromSeconds(1);
        _sampleTimer.Tick += ReadTraffic;
        _sampleTimer.Start();
        ReadTraffic(null, EventArgs.Empty);
    }

    private async void ReadTraffic(object? sender, EventArgs e)
    {
        if (_readingStats || _exiting) return;
        _readingStats = true;
        try
        {
            AdapterCounters[] adapters;
            try { adapters = await Task.Run(NetworkCounters.Read); }
            // A failed sample is a gap, not an instruction to erase all history.
            catch (Exception) { return; }
            if (_exiting) return;
            _sampleTimer.Interval = TimeSpan.FromSeconds(IsVisible && WindowState != WindowState.Minimized ? 1 : 5);
            StoreTraffic(adapters, Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
        }
        finally { _readingStats = false; }
    }

    private void StoreTraffic(AdapterCounters[] adapters, double now)
    {
        _sampleTime = now;
        _adapters = adapters;
        foreach (var id in _traffic.Keys.Where(id => !adapters.Any(a => a.Id == id)).ToArray())
            _traffic.Remove(id);
        foreach (var item in adapters)
        {
            if (!_traffic.TryGetValue(item.Id, out var history))
                _traffic[item.Id] = history = new TrafficHistory();
            history.Record(now,item.Received,item.Sent);
        }
        if (_adapterId == null || !_traffic.ContainsKey(_adapterId))
            _adapterId = adapters.FirstOrDefault().Id;
        if (StatsPanel.IsVisible && WindowState != WindowState.Minimized) RenderStatistics();
    }

    private void TabStats_Click(object sender, RoutedEventArgs e) => SwitchTab(RightTab.Statistics);
    private void StatsRange_Click(object sender, RoutedEventArgs e)
    {
        _rangeSeconds = int.Parse((string)((RadioButton)sender).Tag, System.Globalization.CultureInfo.InvariantCulture);
        RenderStatistics();
    }

    private void Adapter_Click(object sender, RoutedEventArgs e)
    {
        AdapterOptions.Children.Clear();
        foreach (var item in _adapters)
        {
            var choice = new Button
            {
                Style = (Style)FindResource("Menu"), Padding = new Thickness(12,9,12,9),
                Content = new TextBlock { Text = item.Name, MaxWidth = 315, TextTrimming = TextTrimming.CharacterEllipsis },
                Foreground = item.Id == _adapterId ? Accent : StarkWhite
            };
            choice.Click += (_,_) =>
            {
                AdapterPopup.IsOpen = false;
                if (_traffic.ContainsKey(item.Id)) _adapterId = item.Id;
                RenderStatistics();
            };
            AdapterOptions.Children.Add(choice);
        }
        AdapterPopup.IsOpen = _adapters.Length > 0;
    }

    private static string Speed(double rate) => rate is > 0 and < .01 ? "< 0,01" : rate.ToString(rate >= 100 ? "0.#" : "0.##", System.Globalization.CultureInfo.CurrentCulture);
    private static string Volume(double bytes) => bytes switch
    {
        >= 1e9 => UiText.Format($"{bytes/1e9:0.##} ГБ"),
        >= 1e6 => UiText.Format($"{bytes/1e6:0.##} МБ"),
        >= 1e3 => UiText.Format($"{bytes/1e3:0.#} КБ"),
        _ => UiText.Format($"{bytes:0} Б")
    };

    private void RenderStatistics()
    {
        var adapter = _adapters.FirstOrDefault(a => a.Id == _adapterId);
        AdapterLabel.Text = adapter.Name ?? UiText.Get("Нет активной сети");
        AdapterButton.IsEnabled = _adapters.Length > 0;
        double start = _sampleTime - _rangeSeconds;
        RatePoint[] points = _adapterId != null && _traffic.TryGetValue(_adapterId,out var h) ? h.Window(start) : [];
        double measured = points.Sum(p => Math.Min(p.Seconds,p.End-start));
        StatsCoverage.Text = points.Length == 0 ? UiText.Get("Ожидание данных") : UiText.Format($"Весь трафик  ·  {TimeSpan.FromSeconds(Math.Round(measured)):mm\\:ss}");
        bool current = points.Length > 0 && points[^1].End == _sampleTime;
        DownNow.Text = current ? Speed(points[^1].Down) : "—";
        UpNow.Text = current ? Speed(points[^1].Up) : "—";
        void Metrics(bool down, TextBlock avg, TextBlock peak, TextBlock total)
        {
            var summary = TrafficHistory.Summarize(points,start,down);
            avg.Text = points.Length == 0 ? "—" : Speed(summary.Average);
            peak.Text = points.Length == 0 ? "—" : Speed(summary.Peak);
            total.Text = points.Length == 0 ? "—" : Volume(summary.Bytes);
        }
        Metrics(true,DownAverage,DownPeak,DownVolume);
        Metrics(false,UpAverage,UpPeak,UpVolume);
        _upload.Color = _currentTheme == "Ocean" ? Rgb(0xE2A3FF) : Rgb(0x86B4FF);
        UploadLabel.Foreground = _upload;
        TrafficChart.Show(points,_sampleTime,_rangeSeconds,Accent,_upload);

        var strategy = _activeStrategy ?? StrategyList.SelectedItem as StrategyItem;
        bool active = _wasActive && !_isBenchmarking;
        StatsDot.Fill = _isBenchmarking ? Amber : active ? Accent : TelemetryGray;
        StatsState.Text = _isBenchmarking ? UiText.Get("Проверка") : active ? UiText.Get("Подключено") : UiText.Get("Отключено");
        StatsStrategy.Text = strategy == null ? UiText.Get("Нет стратегии") : $"{strategy.ShortCode}  ·  {strategy.DisplayName}";
        var elapsed = Stopwatch.GetElapsedTime(_sessionStartedAt);
        StatsTime.Text = active ? $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}" : "—";
        StatsTime.ToolTip = UiText.Get("Время работы стратегии");
        void State(TextBlock label, bool on)
        {
            label.Text = on ? UiText.Get("Вкл.") : UiText.Get("Выкл.");
            label.Foreground = on ? Accent : TelemetryGray;
        }
        State(StatsAi,_tunnel?.Running == true);
        State(StatsTg,_tgProxy.IsRunning);
        RenderProbes(strategy);
    }

    private void RenderProbes(StrategyItem? strategy)
    {
        var record = strategy == null ? default : _lastTests.GetValueOrDefault(strategy);
        var test = record.Test;
        ProbeStamp.Text = test == null || test.EngineCrashed ? "" : $"{test.PassedCount}/{test.TotalCount}  ·  {record.Time:HH:mm:ss}";
        bool empty = test == null || test.EngineCrashed || test.TotalCount == 0;
        NoProbes.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ProbeHint.Text = _isBenchmarking ? UiText.Get("Идёт проверка стратегий…") : test?.EngineCrashed == true
            ? UiText.Get("Стратегия не запустилась") : UiText.Get("Запустите проверку, чтобы увидеть задержку");
        if (ReferenceEquals(test,_shownTest)) return;
        _shownTest = test;
        ProbeRows.Children.Clear();
        if (empty || test == null) return;
        double max = Math.Max(1,test.Probes.Where(p=>p.Success).Select(p=>p.LatencyMs).DefaultIfEmpty().Max());
        foreach (var probe in test.Probes)
        {
            var status = ServiceStatus.FromProbe(probe);
            var row = new DockPanel { ToolTip = status.Hint, VerticalAlignment=VerticalAlignment.Center };
            var name = new TextBlock { Width=100, Text=status.Label, FontSize=12 };
            var value = new TextBlock { Width=75, Text=probe.Success ? UiText.Format($"{probe.LatencyMs} мс") : UiText.Get("Нет ответа"),
                TextAlignment=TextAlignment.Right, FontSize=12, Foreground=!probe.Success ? Red : probe.Unstable ? Amber : StarkWhite };
            DockPanel.SetDock(value,Dock.Right);
            row.Children.Add(name);
            row.Children.Add(value);
            var track = new Grid { Height=5, VerticalAlignment=VerticalAlignment.Center };
            double part = probe.Success ? Math.Clamp(probe.LatencyMs/max,.015,1) : 0;
            track.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(part,GridUnitType.Star) });
            track.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(1-part,GridUnitType.Star) });
            var rail = new Border { CornerRadius=new CornerRadius(3), Background=BorderSubtle };
            Grid.SetColumnSpan(rail,2);
            track.Children.Add(rail);
            if (probe.Success) track.Children.Add(new Border { CornerRadius=new CornerRadius(3), Background=probe.Unstable ? Amber : Accent });
            row.Children.Add(track);
            ProbeRows.Children.Add(row);
        }
    }
}