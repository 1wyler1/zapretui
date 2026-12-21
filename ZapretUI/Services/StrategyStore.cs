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
        if (probe.Unstable && probe.ThreeSucceeded) detail += $" · 3/3 · {probe.Error}";
        else if (probe.Unstable) detail += UiText.Format($" · {(probe.TwoOfThree ? UiText.Get("2 из 3") : UiText.Get("1 из 2"))} попыток. {probe.Error}");
        return new(label, probe.Success, $"{name} · {detail}", probe.Unstable);
    }
}

// Persist only built-in identifiers. Never deserialize engine arguments from settings.
public sealed record AdaptivePlan(string Base, string Youtube, string Preview, string Discord, string X, string? Cdn = null);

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

    public string Details => Name + Environment.NewLine + Description;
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
        set { _services = value; OnPropertyChanged(); }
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

public static class StrategyStore
{
    // Telegram TLS использует параметры V3 независимо от выбранной стратегии.
    private static readonly string[] V3TlsDesync =
    [
        "--lua-desync=fake:blob=tls_google2:tcp_ack=-66000:tcp_ts_up:ip_id=zero:repeats=2",
        "--lua-desync=multidisorder:pos=1,midsld"
    ];

    private static readonly string[] V6Tls =
    [
        "--lua-desync=hostfakesplit:host=ozon.ru:tcp_ts=-600000:tcp_md5:repeats=2"
    ];

    private static readonly string[] V6Youtube =
    [
        "--lua-desync=fake:blob=fake_default_tls:tls_mod=rnd,dupsid,sni=www.google.com:tcp_ts=-600000:tcp_md5:repeats=2",
        "--lua-desync=multidisorder:pos=1,midsld"
    ];

    private static readonly string[] V4Youtube =
    [
        "--lua-desync=fake:blob=fake_default_tls:tls_mod=rnd,dupsid,sni=www.google.com:tcp_ts=-600000:ip_id=zero:repeats=3",
        "--lua-desync=fakeddisorder:pos=midsld:tcp_ts=-600000:ip_id=zero:repeats=2"
    ];

    public static List<StrategyItem> Load()
    {
        List<StrategyItem> list =
        [
            // V1: Ускоренный TS + FakedSplit
            BuildStrategy(
                name: "V1 · Fast TS + FakedSplit",
                description: UiText.Get("Ускоренная база: tcp_ts (-600000), repeats=2, --out-range=-n4."),
                extraInit: [],
                quicDesync:
                [
                    "--lua-desync=fake:blob=quic_google2:repeats=2",
                    "--lua-desync=send:repeats=1:dir=out"
                ],
                discordMediaDesync:
                [
                    "--lua-desync=fake:blob=fake_default_tls:tls_mod=rnd,dupsid,sni=www.google.com:tcp_ts=-600000:ip_id=zero:repeats=2",
                    "--lua-desync=fakedsplit:pos=midsld:tcp_ts=-600000:nofake4:ip_id=zero:repeats=2"
                ],
                youtubeDesync:
                [
                    "--lua-desync=fake:blob=fake_default_tls:tls_mod=rnd,dupsid,sni=www.google.com:tcp_ts=-600000:ip_id=zero:repeats=2",
                    "--lua-desync=fakedsplit:pos=midsld:tcp_ts=-600000:seqovl=620:nofake4:ip_id=zero:repeats=2"
                ],
                tlsDesync:
                [
                    "--lua-desync=fake:blob=tls_google2:tcp_ts=-600000:repeats=2",
                    "--lua-desync=fakedsplit:pos=midsld:tcp_ts=-600000:repeats=2"
                ],
                httpDesync:
                [
                    "--lua-desync=fake:blob=tls_sferum:tcp_ts=-600000:repeats=2",
                    "--lua-desync=fakedsplit:tcp_ts=-600000:repeats=2"
                ],
                gameTcpUnknownDesync:
                [
                    "--lua-desync=fake:blob=stun2:tcp_ts=-600000:repeats=2:payload=all",
                    "--lua-desync=fakedsplit:tcp_ts=-600000:repeats=2:payload=all"
                ]
            ),

            // V2: Ускоренный SeqAck + MultiSplit
            BuildStrategy(
                name: "V2 · Fast SeqAck + MultiSplit",
                description: UiText.Get("Смещение tcp_seq/tcp_ack с repeats=2, zero4 на YouTube."),
                extraInit: ["--blob=zero4:0x00000000"],
                quicDesync:
                [
                    "--lua-desync=fake:blob=quic_google2:repeats=2",
                    "--lua-desync=udplen:increment=32:min=1200:max=1300"
                ],
                discordMediaDesync:
                [
                    "--lua-desync=fake:blob=tls_google:tcp_seq=1000:tcp_ack=-66000:tcp_ts_up:repeats=2",
                    "--lua-desync=multisplit:pos=1,midsld"
                ],
                youtubeDesync:
                [
                    "--lua-desync=fake:blob=zero4:tcp_seq=1000:tcp_ack=-66000:tcp_ts_up:ip_id=zero:repeats=3",
                    "--lua-desync=fake:blob=tls_google3:tls_mod=rnd,dupsid,sni=www.google.com:tcp_seq=1000:tcp_ack=-66000:tcp_ts_up:ip_id=zero:repeats=2",
                    "--lua-desync=multisplit:pos=1,sld,sld+3,endhost-1:seqovl=600:seqovl_pattern=tls_google3:ip_id=zero"
                ],
                tlsDesync:
                [
                    "--lua-desync=fake:blob=tls_google:tcp_seq=1000:tcp_ack=-66000:tcp_ts_up:repeats=2",
                    "--lua-desync=multisplit:pos=1,midsld"
                ],
                httpDesync:
                [
                    "--lua-desync=fake:blob=tls_sferum:tcp_seq=1000:tcp_ack=-66000:tcp_ts_up:repeats=2",
                    "--lua-desync=multisplit"
                ],
                gameTcpUnknownDesync:
                [
                    "--lua-desync=fake:blob=stun:tcp_seq=1000:tcp_ack=-66000:tcp_ts_up:repeats=2:payload=all",
                    "--lua-desync=multisplit:payload=all"
                ]
            ),

            // V3: Disorder SNI + BadAck
            BuildStrategy(
                name: "V3 · Disorder SNI + BadAck",
                description: UiText.Get("Обратный порядок сегментов (multidisorder) + фейки с bad ack."),
                extraInit: [],
                quicDesync:
                [
                    "--lua-desync=fake:blob=quic_google:repeats=2",
                    "--lua-desync=udplen:increment=64:min=1200:max=1350"
                ],
                discordMediaDesync:
                [
                    "--lua-desync=fake:blob=tls_google2:tcp_ack=-66000:tcp_ts_up:ip_id=zero:repeats=2",
                    "--lua-desync=multidisorder:pos=1,midsld"
                ],
                youtubeDesync:
                [
                    "--lua-desync=fake:blob=fake_default_tls:tls_mod=rnd,dupsid,sni=www.google.com:tcp_ack=-66000:tcp_ts_up:ip_id=zero:repeats=2",
                    "--lua-desync=multidisorder:pos=1,midsld"
                ],
                tlsDesync: V3TlsDesync,
                httpDesync:
                [
                    "--lua-desync=fake:blob=tls_sferum:tcp_ack=-66000:tcp_ts_up:repeats=2",
                    "--lua-desync=multidisorder:pos=1,midsld"
                ],
                gameTcpUnknownDesync:
                [
                    "--lua-desync=fake:blob=stun2:tcp_ack=-66000:tcp_ts_up:repeats=2:payload=all",
                    "--lua-desync=multidisorder:pos=2:payload=all"
                ]
            ),

            // V4: FakedDisorder + TS
            BuildStrategy(
                name: "V4 · FakedDisorder + TS",
                description: UiText.Get("Обратный порядок с вклиниванием фейков и таймстампами."),
                extraInit: [],
                quicDesync:
                [
                    "--lua-desync=fake:blob=quic_google2:repeats=3",
                    "--lua-desync=send:repeats=1:dir=out"
                ],
                discordMediaDesync:
                [
                    "--lua-desync=fake:blob=fake_default_tls:tls_mod=rnd,dupsid,sni=www.google.com:tcp_ts=-600000:ip_id=zero:repeats=2",
                    "--lua-desync=fakeddisorder:pos=midsld:tcp_ts=-600000:ip_id=zero:repeats=2"
                ],
                youtubeDesync: V4Youtube,
                tlsDesync:
                [
                    "--lua-desync=fake:blob=tls_google3:tcp_ts=-600000:ip_id=zero:repeats=2",
                    "--lua-desync=fakeddisorder:pos=midsld:tcp_ts=-600000:ip_id=zero:repeats=2"
                ],
                httpDesync:
                [
                    "--lua-desync=fake:blob=tls_sferum:tcp_ts=-600000:repeats=2",
                    "--lua-desync=fakeddisorder:pos=midsld:tcp_ts=-600000:repeats=2"
                ],
                gameTcpUnknownDesync:
                [
                    "--lua-desync=fake:blob=stun2:tcp_ts=-600000:repeats=2:payload=all",
                    "--lua-desync=fakeddisorder:pos=2:tcp_ts=-600000:repeats=2:payload=all"
                ]
            ),

            // V5: Low TTL=5 + MultiSplit
            BuildStrategy(
                name: "V5 · Low TTL=5 + MultiSplit",
                description: UiText.Get("TTL 5 для коротких маршрутов. Для X и Discord используется Host Split."),
                extraInit: [],
                quicDesync:
                [
                    "--lua-desync=fake:blob=quic_google2:ip_ttl=5:ip6_ttl=5:repeats=3",
                    "--lua-desync=udplen:increment=32:min=1200:max=1300"
                ],
                discordMediaDesync:
                [
                    "--lua-desync=fake:blob=tls_google2:ip_ttl=5:ip6_ttl=5:repeats=2",
                    "--lua-desync=multisplit:pos=1,midsld"
                ],
                youtubeDesync:
                [
                    "--lua-desync=fake:blob=tls_google3:tls_mod=rnd,dupsid,sni=www.google.com:ip_ttl=5:ip6_ttl=5:repeats=2",
                    "--lua-desync=multisplit:pos=1,midsld"
                ],
                tlsDesync:
                [
                    "--lua-desync=fake:blob=tls_google2:ip_ttl=5:ip6_ttl=5:repeats=2",
                    "--lua-desync=multisplit:pos=1,midsld"
                ],
                httpDesync:
                [
                    "--lua-desync=fake:blob=tls_sferum:ip_ttl=5:ip6_ttl=5:repeats=2",
                    "--lua-desync=multisplit:pos=1,midsld"
                ],
                gameTcpUnknownDesync:
                [
                    "--lua-desync=fake:blob=stun:ip_ttl=5:ip6_ttl=5:repeats=2:payload=all",
                    "--lua-desync=multisplit:pos=2:payload=all"
                ],
                separateX: true,
                separateDiscord: true
            ),

            // V6: HostFakeSplit + TCP MD5
            BuildStrategy(
                name: "V6 · HostFakeSplit + TCP MD5",
                description: UiText.Get("Подмена SNI (ozon.ru) с tcp_ts и tcp_md5 на TLS + multidisorder."),
                extraInit: [],
                quicDesync:
                [
                    "--lua-desync=fake:blob=quic_google2:repeats=2",
                    "--lua-desync=udplen:increment=32:min=1200:max=1300"
                ],
                discordMediaDesync:
                [
                    "--lua-desync=hostfakesplit:host=ozon.ru:tcp_ts=-600000:tcp_md5:repeats=2"
                ],
                youtubeDesync: V6Youtube,
                tlsDesync: V6Tls,
                httpDesync:
                [
                    "--lua-desync=hostfakesplit:host=ozon.ru:tcp_ts=-600000:tcp_md5:repeats=2"
                ],
                gameTcpUnknownDesync:
                [
                    "--lua-desync=fake:blob=stun2:tcp_ts=-600000:repeats=2:payload=all",
                    "--lua-desync=multidisorder:pos=2:payload=all"
                ]
            ),

            // === СПЕЦПАКЕТ ДЛЯ РЕГИОНАЛЬНЫХ ПРОВАЙДЕРОВ (ЧЕРНОГОРСК / МЕГАБИТ) ===

            // M1: AutoTTL + HostFakeSplit (ozon.ru)
            BuildStrategy(
                name: "M1 · Мегабит (AutoTTL + HostFakeSplit)",
                description: UiText.Get("Автоматический TTL. Если длина маршрута неизвестна, используется TTL 5."),
                extraInit: [],
                quicDesync:
                [
                    "--lua-desync=fake:blob=quic_google2:ip_autottl=-2,3-20:ip_ttl=5:ip6_autottl=-2,3-20:ip6_ttl=5:repeats=3",
                    "--lua-desync=udplen:increment=64:min=1200:max=1350"
                ],
                discordMediaDesync:
                [
                    "--lua-desync=hostfakesplit:host=ozon.ru:midhost=midsld:ip_autottl=-2,3-20:ip_ttl=5:ip6_autottl=-2,3-20:ip6_ttl=5:repeats=2"
                ],
                youtubeDesync:
                [
                    "--lua-desync=hostfakesplit:host=ozon.ru:midhost=midsld:ip_autottl=-2,3-20:ip_ttl=5:ip6_autottl=-2,3-20:ip6_ttl=5:repeats=2"
                ],
                tlsDesync:
                [
                    "--lua-desync=hostfakesplit:host=ozon.ru:midhost=midsld:ip_autottl=-2,3-20:ip_ttl=5:ip6_autottl=-2,3-20:ip6_ttl=5:repeats=2"
                ],
                httpDesync:
                [
                    "--lua-desync=hostfakesplit:host=ozon.ru:midhost=midsld:ip_autottl=-2,3-20:ip_ttl=5:ip6_autottl=-2,3-20:ip6_ttl=5:repeats=2"
                ],
                gameTcpUnknownDesync:
                [
                    "--lua-desync=fake:blob=stun2:ip_autottl=-2,3-20:ip_ttl=5:ip6_autottl=-2,3-20:ip6_ttl=5:repeats=2:payload=all",
                    "--lua-desync=multidisorder:pos=2:payload=all"
                ],
                captureIncomingTcp: true,
                separateX: true
            ),

            // M2: дополнительные разрезы в ClientHello без изменения TCP-рукопожатия.
            BuildStrategy(
                name: "M2 · Мегабит (Deep MultiDisorder)",
                description: UiText.Get("Разделяет запрос на несколько частей. YouTube, превью, Discord, его файлы и X используют профиль V6."),
                extraInit: [],
                quicDesync:
                [
                    "--lua-desync=fake:blob=quic_google3:repeats=3",
                    "--lua-desync=udplen:increment=64:min=1200:max=1350"
                ],
                discordMediaDesync:
                [
                    "--lua-desync=multidisorder:pos=1,sniext+1,midsld,endhost-1"
                ],
                youtubeDesync: V6Youtube,
                tlsDesync:
                [
                    "--lua-desync=multidisorder:pos=1,sniext+1,midsld,endhost-1"
                ],
                httpDesync:
                [
                    "--lua-desync=multidisorder:pos=1,midsld"
                ],
                gameTcpUnknownDesync:
                [
                    "--lua-desync=multidisorder:pos=2:payload=all"
                ],
                separateX: true,
                separateDiscord: true,
                separateCdn: true
            ),

            BuildStrategy(
                name: "L2 · Light Disorder",
                description: UiText.Get("Лёгкий профиль для сайтов. YouTube и превью используют V4, Discord, его файлы и X — V6."),
                extraInit: [],
                quicDesync: ["--lua-desync=fake:blob=quic_google2:repeats=1"],
                discordMediaDesync: ["--lua-desync=multidisorder:pos=host+1"],
                youtubeDesync: V4Youtube,
                tlsDesync: ["--lua-desync=multidisorder:pos=host+1"],
                httpDesync: ["--lua-desync=multidisorder:pos=host+1"],
                gameTcpUnknownDesync: ["--lua-desync=multidisorder:pos=2:payload=all"],
                separateDiscord: true, separateX: true, separateCdn: true)
        ];

        // Use the same rule compiler, host exclusions and optional features as the existing profiles.
        var light = list.Single(s => s.ShortCode == "L2").Profile! with
        {
            separateDiscord = false, separateX = false, separateCdn = false
        };
        var auto = list.Single(s => s.ShortCode == "M1").Profile!;
        // Lite keeps one repeat. Compatibility keeps the original segment order and TTL.
        string[] lite = ["--lua-desync=fake:blob=tls_google2:tcp_ack=-66000:tcp_ts_up:ip_id=zero:repeats=1",
            "--lua-desync=multidisorder:pos=1,midsld"];
        string[] split = ["--lua-desync=fake:blob=tls_google:tcp_seq=1000:tcp_ack=-66000:repeats=2",
            "--lua-desync=multisplit:pos=1,midsld"];
        string[] simple = ["--lua-desync=multisplit:pos=1"];
        list.Add(Compile(light with
        {
            name = "S1 · Stable",
            description = UiText.Get("Единый порядок обработки HTTPS без фиксированного TTL. Третий замер подтверждает два успешных ответа."),
            quicDesync = ["--lua-desync=fake:blob=quic_google2:repeats=2"],
            discordMediaDesync = V3TlsDesync, youtubeDesync = V3TlsDesync,
            tlsDesync = V3TlsDesync
        }));
        list.Add(Compile(light with
        {
            name = "L3 · Lite",
            description = UiText.Get("Обработка HTTPS по схеме Stable с одним повтором. Для UDP сокращено количество повторов."),
            youtubeDesync = lite, tlsDesync = lite, httpDesync = simple,
            discordMediaDesync = lite, reduceRepeats = true
        }));
        list.Add(Compile(light with
        {
            name = "C1 · Compatibility",
            description = UiText.Get("Разделение без смены порядка, изменения TTL и дополнительных TCP-опций."),
            discordMediaDesync = split, youtubeDesync = split, tlsDesync = split,
            httpDesync = simple, gameTcpUnknownDesync = ["--lua-desync=multisplit:pos=2:payload=all"]
        }));
        list.Add(Compile(auto with
        {
            name = "D1 · Dual Stack",
            description = UiText.Get("Автоматический TTL для IPv4 и IPv6. Отдельная диагностика обоих протоколов на i.ytimg.com."),
            quicDesync = light.quicDesync
        }));

        for (int i = 0; i < list.Count; i++)
            list[i].IndexText = $"{i + 1:D2}";

        return list;
    }

    internal sealed record Rules(
        string name,
        string description,
        string[] extraInit,
        string[] quicDesync,
        string[] discordMediaDesync,
        string[] youtubeDesync,
        string[] tlsDesync,
        string[] httpDesync,
        string[] gameTcpUnknownDesync,
        bool captureIncomingTcp = false,
        bool separateX = false,
        bool separateDiscord = false,
        bool separateCdn = false,
        bool reduceRepeats = false);

    internal static StrategyItem? Restore(AdaptivePlan? plan, IEnumerable<StrategyItem> items)
    {
        if (plan == null) return null;
        var profiles = items.Where(s => !s.IsPersonal && s.Profile != null)
            .ToDictionary(s => s.ShortCode, s => s.Profile!);
        Rules? Find(string? code) => code == null ? null : profiles.GetValueOrDefault(code);
        if (Find(plan.Base) is not { } basis || Find(plan.Youtube) is not { } youtube ||
            Find(plan.Preview) is not { } preview || Find(plan.Discord) is not { } discord ||
            Find(plan.X) is not { } x) return null;

        // Older saved plans used the base profile for Discord attachments.
        if (Find(plan.Cdn ?? plan.Base) is not { } cdn) return null;
        var combined = basis with
        {
            name = "A1 · Adaptive",
            description = UiText.Format($"Подобрано для вашей сети. YouTube — {plan.Youtube}, превью — {plan.Preview}, ") +
                UiText.Format($"Discord — {plan.Discord}, файлы Discord — {plan.Cdn ?? plan.Base}, X — {plan.X}. Остальные правила — {plan.Base}."),
            extraInit = new[] { basis, youtube, preview, discord, x, cdn }
                .SelectMany(p => p.extraInit).Distinct().ToArray()
        };
        return Compile(combined, plan, youtube, preview, discord, x, cdn);
    }

    private static StrategyItem BuildStrategy(
        string name,
        string description,
        string[] extraInit,
        string[] quicDesync,
        string[] discordMediaDesync,
        string[] youtubeDesync,
        string[] tlsDesync,
        string[] httpDesync,
        string[] gameTcpUnknownDesync,
        bool captureIncomingTcp = false,
        bool separateX = false,
        bool separateDiscord = false,
        bool separateCdn = false) =>
        Compile(new Rules(name, description, extraInit, quicDesync, discordMediaDesync,
            youtubeDesync, tlsDesync, httpDesync, gameTcpUnknownDesync, captureIncomingTcp,
            separateX, separateDiscord, separateCdn));

    private static StrategyItem Compile(Rules basis, AdaptivePlan? plan = null, Rules? youtube = null,
        Rules? preview = null, Rules? discord = null, Rules? x = null, Rules? cdn = null)
    {
        var (name, description, extraInit, quicDesync, discordMediaDesync, _, tlsDesync,
            httpDesync, gameTcpUnknownDesync, captureIncomingTcp, _, _, _, reduceRepeats) = basis;
        youtube ??= basis;
        preview ??= basis;
        discord ??= basis;
        x ??= basis;
        cdn ??= basis;
        var args = new List<string>
        {
            "--wf-tcp-out=80,443,2053,2083,2087,2096,8443,{GAME_TCP}",
            "--wf-udp-out=443,19294-19344,50000-50100,{TG_UDP},{GAME_UDP}"
        };

        if (captureIncomingTcp || (cdn.captureIncomingTcp && !cdn.separateCdn) || youtube.captureIncomingTcp || preview.captureIncomingTcp ||
            (discord.captureIncomingTcp && !discord.separateDiscord) || (x.captureIncomingTcp && !x.separateX))
        {
            args.Add("--wf-tcp-in=80,443,2053,2083,2087,2096,8443");
        }

        args.AddRange(extraInit);

        args.AddRange(
        [
            "--lua-init=@\"{LUA}\\blobs.lua\"",
            "--lua-init=@\"{LUA}\\zapret-lib.lua\"",
            "--lua-init=@\"{LUA}\\zapret-antidpi.lua\"",

            "--template=i",
            "--ipset-exclude=\"{LISTS}\\ipset-exclude.txt\"",
            "--ipset-exclude=\"{LISTS}\\ipset-exclude-user.txt\"",
            "--new",

            "--template=h",
            "--hostlist-exclude=\"{LISTS}\\list-exclude.txt\"",
            "--hostlist-exclude=\"{LISTS}\\list-exclude-user.txt\"",
            "--import=i",
            "--new",

            // Пустой профиль для HTTPS шлюза моста, до общих правил Telegram и IP.
            "--name=\"TG WS Direct\"",
            "--filter-tcp=443",
            $"--ipset-ip={TelegramWsProxy.GatewayAddress}",
            "--new",

            // Domain QUIC
            "--name=\"Domain Quic\"",
            "--filter-udp=443",
            "--hostlist=\"{LISTS}\\list-general.txt\"",
            "--hostlist=\"{LISTS}\\list-general-user.txt\"",
            "--hostlist-domains=ytimg.com,ggpht.com,youtube.com,youtu.be,googlevideo.com,youtubei.googleapis.com",
            "--import=h",
            "--out-range=-n3",
            "--payload=quic_initial"
        ]);
        args.AddRange(quicDesync);

        args.AddRange(
        [
            "--new",
            // Discord Voice
            "--name=\"Discord Voice\"",
            "--filter-udp=19294-19344,50000-50100",
            "--filter-l7=discord,stun",
            "--import=i",
            "--payload=discord_ip_discovery,stun",
            $"--lua-desync=fake:blob=ACTIVE_DISCORD:repeats={(reduceRepeats ? 1 : 4)}",
            $"--lua-desync=fake:blob=quic_google2:repeats={(reduceRepeats ? 1 : 2)}",
            "--new",
            // Telegram Voice (звонки UDP / STUN)
            "--name=\"Telegram Voice\"",
            "--filter-udp={TG_UDP}",
            "--ipset=\"{LISTS}\\ipset-telegram.txt\"",
            "--import=i",
            "--out-range=-n4",
            "--payload=all",
            $"--lua-desync=fake:blob=stun:repeats={(reduceRepeats ? 1 : 4)}:payload=all",
            $"--lua-desync=fake:blob=quic_google2:repeats={(reduceRepeats ? 1 : 2)}:payload=all",
            "--new",

            // Discord Media
            "--name=\"Discord Media\"",
            "--filter-tcp=2053,2083,2087,2096,8443",
            "--hostlist-domains=discord.media",
            "--import=h",
            "--out-range=-n4"
        ]);
        if (captureIncomingTcp) args.Add("--in-range=-n2");
        args.Add("--payload=tls_client_hello");
        args.AddRange(discordMediaDesync);

        args.AddRange(
        [
            "--new",
            // YT-Media (превью и аватарки через рабочий профиль YouTube)
            "--name=\"YT-Media\"",
            "--filter-tcp=443",
            "--hostlist-domains=ytimg.com,ggpht.com,googleusercontent.com",
            "--import=h",
            "--out-range=-n4"
        ]);
        if (preview.captureIncomingTcp) args.Add("--in-range=-n2");
        args.Add("--payload=tls_client_hello");
        args.AddRange(preview.youtubeDesync);

        args.AddRange(
        [
            "--new",
            // YouTube
            "--name=\"Youtube\"",
            "--filter-tcp=443",
            "--hostlist=\"{LISTS}\\list-google.txt\"",
            "--hostlist-domains=youtube.com,youtu.be,googlevideo.com,youtubei.googleapis.com",
            "--import=h",
            "--out-range=-n4"
        ]);
        if (youtube.captureIncomingTcp) args.Add("--in-range=-n2");
        args.Add("--payload=tls_client_hello");
        args.AddRange(youtube.youtubeDesync);

        // Специальные правила идут до общих списков и учитывают исключения.
        if (plan?.Cdn != null || cdn.separateCdn) AddSiteTls(args, "Discord CDN", "cdn.discordapp.com", cdn, cdn.separateCdn);
        if (plan != null || x.separateX) AddSiteTls(args, "X TLS", "x.com", x, x.separateX);
        if (plan != null || discord.separateDiscord) AddSiteTls(args, "Discord TLS", "discord.com", discord, discord.separateDiscord);

        args.AddRange(
        [
            "--new",
            // Telegram Web / API / WebSocket
            "--name=\"Telegram TLS\"",
            "--filter-tcp=443",
            "--hostlist-domains=telegram.org,t.me,telegram.me,telesco.pe,cdn-telegram.org",
            "--import=h",
            "--out-range=-n4"
        ]);
        args.Add("--payload=tls_client_hello");
        args.AddRange(V3TlsDesync);

        args.AddRange(
        [
            "--new",
            // Domain TLS + HTTP
            "--name=\"Domain TLS\"",
            "--filter-tcp=80,443",
            "--hostlist=\"{LISTS}\\list-general.txt\"",
            "--hostlist=\"{LISTS}\\list-general-user.txt\"",
            "--hostlist-domains=telegram.org,t.me,telegram.me,telesco.pe,cdn-telegram.org",
            "--import=h",
            "--out-range=-n4"
        ]);
        if (captureIncomingTcp) args.Add("--in-range=-n2");
        args.Add("--payload=tls_client_hello");
        args.AddRange(tlsDesync);
        args.Add("--payload=http_req");
        args.AddRange(httpDesync);

        args.AddRange(
        [
            "--new",
            // IP QUIC
            "--name=\"IP Quic\"",
            "--filter-udp=443",
            "--ipset=\"{LISTS}\\ipset-all.txt\"",
            "--import=h",
            "--out-range=-n3",
            "--payload=quic_initial",
            $"--lua-desync=fake:blob=quic_google:repeats={(reduceRepeats ? 1 : 3)}",
            "--new",

            // IP TLS + HTTP
            "--name=\"IP TLS\"",
            "--filter-tcp=80,443,8443",
            "--ipset=\"{LISTS}\\ipset-all.txt\"",
            "--import=h",
            "--out-range=-n4"
        ]);
        if (captureIncomingTcp) args.Add("--in-range=-n2");
        args.Add("--payload=tls_client_hello");
        args.AddRange(tlsDesync);
        args.Add("--payload=http_req");
        args.AddRange(httpDesync);

        args.AddRange(
        [
            "--new",
            // GameFilter TCP
            "--name=\"GameFilter TCP\"",
            "--filter-tcp={GAME_TCP}",
            "--ipset=\"{LISTS}\\ipset-all.txt\"",
            "--import=i",
            "--out-range=-n4",
            "--payload=tls_client_hello"
        ]);
        args.AddRange(tlsDesync);
        args.Add("--payload=http_req");
        args.AddRange(httpDesync);
        args.Add("--payload=unknown");
        args.AddRange(gameTcpUnknownDesync);

        args.AddRange(
        [
            "--new",
            // GameFilter UDP
            "--name=\"GameFilter UDP\"",
            "--filter-udp={GAME_UDP}",
            "--ipset=\"{LISTS}\\ipset-all.txt\"",
            "--import=i",
            "--out-range=-n3",
            "--payload=all",
            $"--lua-desync=fake:blob=ACTIVE_GAME:repeats={(reduceRepeats ? 1 : 6)}:payload=all"
        ]);

        return new StrategyItem
        {
            Profile = basis, Plan = plan,
            Name = name,
            Description = description,
            Args = [.. args]
        };
    }

    private static void AddSiteTls(List<string> args, string title, string domain, Rules source, bool useV6)
    {
        args.AddRange(["--new", $"--name=\"{title}\"", "--filter-tcp=443",
            $"--hostlist-domains={domain}", "--import=h", "--out-range=-n4"]);
        if (!useV6 && source.captureIncomingTcp) args.Add("--in-range=-n2");
        args.Add("--payload=tls_client_hello");
        args.AddRange(useV6 ? V6Tls : source.tlsDesync);
    }

}
