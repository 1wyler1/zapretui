using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace ZapretUI.Services;

public sealed record ServiceStatus(string Label, bool Success, string Hint, bool Unstable = false, string? Source = null)
{
    public static ServiceStatus FromProbe(ProbeResult probe)
    {
        string label = probe.ShortName switch
        {
            "YT" => "YouTube",
            "YT-Img" => UiText.Get("Превью YT"),
            "DC-CDN" => UiText.Get("Файлы Discord"),
            _ => probe.ShortName
        };
        string name = probe.ShortName == "YT-Img" ? UiText.Get("Превью YouTube") : label;
        string detail = probe.Success ? UiText.Format($"{probe.LatencyMs} мс") : probe.Error ?? UiText.Get("Проверка не пройдена");
        if (probe.HttpRatioBeforeTlsWarning is { } ratio) detail += $" · HTTP {ratio} · {probe.Error}";
        else if (probe.Unstable && probe.ThreeSucceeded) detail += $" · 3/3 · {probe.Error}";
        else if (probe.Unstable) detail += UiText.Format($" · {(probe.TwoOfThree ? UiText.Get("2 из 3") : UiText.Get("1 из 2"))} попыток. {probe.Error}");
        return new(label, probe.Success, $"{name} · {detail}", probe.Unstable);
    }
}

public sealed class StrategyItem : INotifyPropertyChanged
{
    private string _scoreText = "—";
    private string _latencyText = "";
    private ServiceStatus[] _services = [];
    private string _badgeText = "";
    private Brush _badgeBrush = Brushes.Transparent;
    private Brush _scoreBrush = new SolidColorBrush(Color.FromRgb(152, 163, 174));
    private bool _isActive;
    private int _passedCount;
    private int _avgLatencyMs = int.MaxValue;

    internal StrategyStore.Rules? Profile { get; init; }
    public AdaptivePlan? Plan { get; init; }
    public bool IsPersonal => Plan != null;
    private string _diagnostic = "";
    public string Diagnostic
    {
        get => _diagnostic;
        set { _diagnostic = value; OnPropertyChanged(); }
    }
    public string IndexText { get; set; } = "00";
    public string Name { get; set; } = string.Empty;
    public string DisplayName => ShortCode switch
    {
        "A1" => UiText.Get("Adaptive · Для вашей сети"),
        "V1" => "Fast Split",
        "V2" => "MultiSplit",
        "V3" => "Reverse",
        "V4" => "Reverse TS",
        "V5" => "TTL 5",
        "V6" => "Host Split",
        "M1" => "Auto TTL",
        "M2" => "Deep Split",
        "L2" => "Light",
        _ => Name[(Name.IndexOf('·') + 1)..].Trim()
    };
    public string Summary => ShortCode switch
    {
        "A1" => UiText.Get("Adaptive подбирает стратегию отдельно для YouTube, Discord и X. При смене сети повторите проверку."),
        "S1" => UiText.Get("Stable использует одинаковый способ подключения к сайтам. При проверке дополнительно подтверждает стабильность."),
        "L3" => UiText.Get("Lite сокращает повторы пакетов. Попробуйте этот вариант, если важно снизить нагрузку."),
        "C1" => UiText.Get("Compatibility делит запросы без перестановки частей. Попробуйте, если другие варианты дают сбои."),
        "D1" => UiText.Get("Dual Stack поддерживает IPv4 и IPv6. При проверке отдельно показывает доступ к превью YT по каждому протоколу."),
        "V1" => UiText.Get("Fast Split разделяет первый запрос к сайту на две части и добавляет ложные пакеты."),
        "V2" => UiText.Get("MultiSplit делит запрос в нескольких местах, в том числе внутри имени сайта."),
        "V3" => UiText.Get("Reverse отправляет части запроса в обратном порядке. Сервер собирает их в исходном порядке."),
        "V4" => UiText.Get("Reverse TS меняет порядок частей запроса и добавляет ложные пакеты с изменёнными метками времени."),
        "V5" => UiText.Get("TTL 5 ограничивает путь ложных пакетов пятью сетевыми узлами. Для X и Discord использует V6."),
        "V6" => UiText.Get("Host Split разделяет имя сайта в запросе и добавляет ложные данные с другим именем."),
        "M1" => UiText.Get("Auto TTL подбирает дальность отправки ложных пакетов по длине маршрута до сервера."),
        "M2" => UiText.Get("Deep Split дробит имя сайта на несколько частей и меняет порядок их отправки. Для YouTube использует V6."),
        "L2" => UiText.Get("Light делит запрос в одной точке. Для YouTube и превью использует V4, для Discord и X — V6."),
        _ => Description
    };

    public string LogName => ShortCode + " · " + DisplayName;
    public string Details => LogName + Environment.NewLine + Description;
    public string Description { get; set; } = string.Empty;
    public string[] Args { get; set; } = [];

    public string ShortCode
    {
        get
        {
            int idx = Name.IndexOf('·');
            return idx > 0 ? Name[..idx].Trim() : Name;
        }
    }

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MetaLine));
            OnPropertyChanged(nameof(HasMetaLine));
        }
    }

    public int PassedCount
    {
        get => _passedCount;
        set
        {
            _passedCount = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PingBarWidth));
            OnPropertyChanged(nameof(HasPingBar));
        }
    }

    public int TotalCount { get; set; }

    public int AvgLatencyMs
    {
        get => _avgLatencyMs;
        set
        {
            _avgLatencyMs = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PingBarWidth));
            OnPropertyChanged(nameof(HasPingBar));
        }
    }

    public string ScoreText
    {
        get => _scoreText;
        set { _scoreText = value; OnPropertyChanged(); }
    }

    public string LatencyText
    {
        get => _latencyText;
        set
        {
            _latencyText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DisplayLatency));
        }
    }

    public string DisplayLatency => string.IsNullOrWhiteSpace(_latencyText) ? "—" : _latencyText;

    public double PingBarWidth =>
        _avgLatencyMs == int.MaxValue || _passedCount == 0
            ? 0
            : Math.Clamp(44.0 - (_avgLatencyMs - 30.0) * 0.12, 8.0, 44.0);

    public bool HasPingBar => PingBarWidth > 0;

    public ServiceStatus[] Services
    {
        get => _services;
        set { _services = value; OnPropertyChanged(); OnPropertyChanged(nameof(ScoreHint)); }
    }

    public string? ScoreHint
    {
        get
        {
            if (_services.Length == 0) return null;
            int available = _services.Count(s => s.Success);
            int stable = _services.Count(s => s.Success && !s.Unstable);
            return UiText.Format($"Доступно {available}/{_services.Length} · стабильно {stable}/{_services.Length}");
        }
    }

    private string _testError = "";
    public string TestError
    {
        get => _testError;
        set { _testError = value; OnPropertyChanged(); }
    }

    public string BadgeText
    {
        get => _badgeText;
        set
        {
            _badgeText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasBadge));
            OnPropertyChanged(nameof(MetaLine));
            OnPropertyChanged(nameof(HasMetaLine));
        }
    }

    public bool HasBadge => !string.IsNullOrEmpty(_badgeText);

    public string MetaLine => (_isActive, HasBadge) switch
    {
        (true, true) => UiText.Format($"{_badgeText}  ·  Активна"),
        (true, false) => UiText.Get("Активна"),
        (false, true) => _badgeText,
        _ => string.Empty
    };

    public bool HasMetaLine => !string.IsNullOrEmpty(MetaLine);

    public Brush BadgeBrush
    {
        get => _badgeBrush;
        set { _badgeBrush = value; OnPropertyChanged(); }
    }

    public Brush ScoreBrush
    {
        get => _scoreBrush;
        set { _scoreBrush = value; OnPropertyChanged(); }
    }

    public void ResetTestState()
    {
        PassedCount = 0;
        TotalCount = 0;
        AvgLatencyMs = int.MaxValue;
        ScoreText = "—";
        LatencyText = "";
        Services = [];
        TestError = "";
        Diagnostic = "";
        BadgeText = "";
        BadgeBrush = Brushes.Transparent;
        ScoreBrush = new SolidColorBrush(Color.FromRgb(152, 163, 174));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? prop = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}
