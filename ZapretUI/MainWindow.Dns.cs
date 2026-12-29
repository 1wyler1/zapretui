using System.Windows;
using System.Windows.Controls;
using ZapretUI.Services;

namespace ZapretUI;

public partial class MainWindow
{
    private DnsAdvice? _dnsAdvice;
    private DnsState _dnsState;
    private DnsProvider? _activeDns;
    private bool _dnsBusy;
    private int _dnsRevision;
    private string? _dnsMessage;
    private bool DnsCanRestore => _dnsState is DnsState.Active or DnsState.PreviousAdapter or DnsState.RestorePending;
    private bool DnsSupported => DnsAdapter.Supported && _dnsState != DnsState.Unsupported;
    private readonly Dictionary<string, DnsScore> _dnsScores = new();
    private DnsScore? _dnsBaseline;
    private Guid _dnsAdapter;
    private long _dnsStarted;
    private CancellationTokenSource? _dnsScan;
    private string? _dnsRunning;
    private bool DnsOpen => DnsPicker.Visibility == Visibility.Visible;
    private readonly DnsSelection _dnsChoice = new();
    private DnsProvider? _customDns => _dnsChoice.Input;
    private bool CustomInvalid => CustomDnsInput.Text.Trim().Length != 0 && _customDns == null;
    private bool DnsResultsFresh => _dnsAdapter != Guid.Empty && Environment.TickCount64 - _dnsStarted <= 120_000;
    private DnsScore? Recommendation => _dnsScan == null && _dnsBaseline is { Suspicious: false } && DnsResultsFresh
        ? DnsBenchmark.Best(_dnsScores.Values) : null;
    private DnsProvider? SelectedDns => _dnsChoice.Current(CustomInvalid ? null : Recommendation);

    private void CustomDns_Changed(object sender, TextChangedEventArgs e)
    {
        if (CustomDnsTest == null || _dnsBusy) return;
        if (_customDns is { Custom: true } previous) _dnsScores.Remove(previous.Id);
        _dnsChoice.Edit(CustomDnsInput.Text, DnsAdapter.Encrypted);
        _dnsMessage = null;
        RenderDns();
    }

    private void DnsPick_Click(object sender, RoutedEventArgs e)
    {
        if (NetworkCheckBusy || _exiting) return;
        bool fromInput = sender == CustomDnsPick;
        var provider = fromInput ? _customDns : (sender as Button)?.Tag as DnsProvider;
        if (provider == null) return;
        _dnsChoice.Pick(provider, fromInput);
        _dnsMessage = null;
        RenderDns();
    }

    private void UpdateDnsPlaceholder() =>
        CustomDnsHint.Visibility = CustomDnsInput.Text.Length == 0 && !CustomDnsInput.IsKeyboardFocusWithin
            ? Visibility.Visible : Visibility.Collapsed;

    private void CustomDns_Focus(object sender, DependencyPropertyChangedEventArgs e) => UpdateDnsPlaceholder();

    private void CustomDns_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        e.Handled = true;
        if (CustomDnsTest.IsEnabled) DnsRun_Click(CustomDnsTest, e);
    }

    private void RenderCustomDns(DnsProvider? selected, DnsProvider? best, bool testing)
    {
        var server = _customDns;
        bool running = testing && server != null && (_dnsRunning == null || _dnsRunning == server.Id);
        var score = server == null ? null : _dnsScores.GetValueOrDefault(server.Id);
        bool picked = selected?.Custom == true && selected == server;
        CustomDnsLabel.Text = DnsText("Свой DNS", "Custom DNS");
        CustomDnsInput.IsEnabled = !_dnsBusy;
        CustomDnsInput.ToolTip = DnsText("Один IPv4-адрес, например адрес роутера. Запросы идут без шифрования по UDP, порт 53.",
            "One IPv4 address, such as your router. DNS queries use unencrypted UDP on port 53.");
        UpdateDnsPlaceholder();
        CustomDnsRow.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty,
            picked ? "ThemeHighlight" : "ThemeEdge");
        CustomDnsRow.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty,
            picked ? "ThemeTint" : "ThemePanel");
        CustomDnsReplies.Text = score?.Suspicious == true ? DnsText("Проверить IP", "Check IP")
            : score != null ? $"{score.Replies}/{DnsBenchmark.Attempts}" : running ? "…" : "—";
        CustomDnsReplies.Foreground = score == null ? MutedGray : score.Eligible ? StarkWhite : Amber;
        CustomDnsTime.Text = score is { MedianMs: > 0 } ? score.MedianMs + DnsText(" мс", " ms") : "—";
        CustomDnsTest.Content = DnsText("Проверить", "Test");
        CustomDnsPick.Content = picked ? DnsText("Выбран", "Selected") : DnsText("Выбрать", "Select");
        CustomDnsPick.IsEnabled = CustomDnsTest.IsEnabled = !_dnsBusy && server != null;
        System.Windows.Automation.AutomationProperties.SetName(CustomDnsPick, DnsText("Выбрать свой DNS", "Select custom DNS"));
        CustomDnsRow.ToolTip = score == null ? null : DnsDetails(score);
        if (CustomInvalid)
            DnsHint.Text = DnsText("Введите один IPv4-адрес без порта или очистите поле.", "Enter one IPv4 address without a port or clear the field.");
        else if (server is { Custom:false })
            DnsHint.Text = DnsText($"Этот адрес уже в списке. Используем {ServerName(server)}.", $"Already listed. We'll use {ServerName(server)}.");
        else if (server != null)
            DnsHint.Text = (best == server ? DnsText("Лучший из проверенных · ", "Best tested · ") : "") +
                DnsText("Свой DNS использует UDP без шифрования.", "Custom DNS uses unencrypted UDP.");
        DnsHint.Foreground = CustomInvalid ? Amber : TelemetryGray;
    }

    private static string DnsText(string ru, string en) => UiText.English ? en : ru;
    private static string ServerName(DnsProvider p) => p.Custom ? DnsText("Свой DNS", "Custom DNS")
        : p.Id == "yandex" ? DnsText("Яндекс DNS", p.Name) : p.Name;

    private void ClearDnsResults()
    {
        _dnsScores.Clear();
        _dnsBaseline = null;
        _dnsAdapter = Guid.Empty;
        _dnsStarted = 0;
    }

    private void ShowDnsAdvice(DnsAdvice advice)
    {
        _dnsAdvice = advice;
        _dnsMessage = null;
        if (advice.Suggest || advice.Many || DnsCanRestore) DnsCard.Visibility = Visibility.Visible;
        RenderDns();
        RefreshDnsStatus();
    }

    private void DnsMenu_Click(object sender, RoutedEventArgs e)
    {
        if (_isBenchmarking || _dnsBusy) return;
        if (sender == DnsDismiss) { DnsCard.Visibility = Visibility.Collapsed; return; }
        if (Environment.TickCount64 - _dnsStarted > 120_000) ClearDnsResults();
        _dnsMessage = null;
        DnsPicker.Visibility = Visibility.Visible;
        StrategyContent.Visibility = Visibility.Collapsed;
        RenderDns();
        RefreshDnsStatus();
    }

    private void DnsBack_Click(object sender, RoutedEventArgs e)
    {
        if (_dnsBusy) return;
        DnsPicker.Visibility = Visibility.Collapsed;
        StrategyContent.Visibility = Visibility.Visible;
        RenderDns();
    }

    private static (DnsState State, DnsProvider? Provider) SendDns(Operation op, Guid adapter = default, DnsProvider? provider = null)
    {
        try
        {
            var reply = BrokerClient.Call(new(op, Code: adapter == Guid.Empty ? null : adapter.ToString("N"),
                DnsId: provider?.Id ?? DnsCatalog.All[0].Id));
            return (reply.Dns ?? DnsState.Unsupported, DnsCatalog.Find(reply.DnsId));
        }
        catch { return (DnsState.Failed, null); }
    }

    private async void RefreshDnsStatus()
    {
        if (_dnsBusy || _exiting) return;
        var revision = ++_dnsRevision;
        var (state, provider) = await Task.Run(() => SendDns(Operation.DnsStatus));
        if (revision != _dnsRevision || _exiting || _isBenchmarking) return;
        if ((state is DnsState.Failed or DnsState.Unsupported) && DnsCanRestore)
            state = DnsState.RestorePending;
        if ((state != _dnsState && (DnsCanRestore || state is DnsState.Active or DnsState.Changed
                or DnsState.RestorePending or DnsState.PreviousAdapter)) ||
            (state == DnsState.Active && provider != _activeDns))
        {
            _dnsChoice.Reset();
            _dnsMessage = null;
            ClearDnsResults();
        }
        _dnsState = state;
        _activeDns = provider;
        if (DnsCanRestore) DnsCard.Visibility = Visibility.Visible;
        RenderDns();
    }

    private void RenderDns()
    {
        var active = DnsCanRestore;
        var advice = _dnsAdvice;
        DnsBadge.Text = active ? "DNS  •" : "DNS";
        DnsBadge.Foreground = active ? Accent : StarkWhite;
        DnsMenu.ToolTip = DnsText("Выбрать или проверить DNS", "Choose or test DNS");
        DnsDismiss.ToolTip = DnsText("Скрыть подсказку", "Hide tip");
        System.Windows.Automation.AutomationProperties.SetName(DnsDismiss, DnsDismiss.ToolTip.ToString()!);
        DnsIcon.Text = _dnsState == DnsState.Active ? "\uE73E" : "\uE774";
        DnsApply.Content = active ? DnsText("Вернуть DNS", "Restore DNS") : DnsText("Подобрать DNS", "Find DNS");
        DnsApply.IsEnabled = DnsDismiss.IsEnabled = DnsMenu.IsEnabled = !_dnsBusy && !_isBenchmarking;
        string title = DnsText("Проверка DNS", "DNS test");
        string reason = DnsText("Сравните, как DNS-серверы находят адреса сайтов.", "Compare how DNS servers resolve site addresses.");
        if (advice?.Many == true)
        {
            title = DnsText($"Нестабильные стратегии · {advice.Unstable} из {advice.Total}",
                            $"Inconsistent strategies · {advice.Unstable} of {advice.Total}");
            reason = DnsText("Одна из возможных причин — ошибки DNS. Проверьте, все ли адреса сайтов удаётся получить.",
                             "DNS errors are one possible cause. Check which site addresses resolve.");
        }
        if (advice?.Fallback == true)
        {
            if (!advice.Many) title = DnsText("Сработал резервный DNS", "Backup DNS was used");
            reason = DnsText("Адрес сайта нашёл только резервный DNS. Сравните четыре сервера на этой сети.",
                             "Only backup DNS resolved a site. Compare four servers on this network.");
        }
        string note = DnsText("Проверка не меняет настройки Windows.", "Testing leaves Windows settings unchanged.");
        if (active)
        {
            title = _activeDns is { } p ? $"{ServerName(p)}   ·   {p.Address(DnsAdapter.Encrypted)}" : DnsText("DNS изменён", "DNS changed");
            reason = DnsText("Откройте сайт заново или повторите проверку стратегий.",
                             "Reopen the site or test your strategies again.");
            if (advice?.Fallback == true)
                reason = DnsText("При проверке часть адресов нашёл резервный DNS. Проверьте результаты в журнале.",
                                 "Backup DNS resolved some addresses during testing. See the log for details.");
            note = DnsText("Все приложения · до выхода из ZapretUI", "All apps · until you quit ZapretUI");
        }
        if (_dnsState == DnsState.PreviousAdapter)
        {
            title = DnsText("Подключение изменилось", "Connection changed");
            reason = DnsText("Верните DNS на предыдущем адаптере, прежде чем менять его на новом.",
                             "Restore DNS on the previous adapter before changing the new one.");
            note = DnsText("На новом адаптере DNS не менялся.", "DNS on the new adapter is unchanged.");
        }
        if (_dnsState == DnsState.RestorePending)
        {
            title = DnsText("Проверьте восстановление DNS", "Check DNS restoration");
            reason = DnsText("Подключите исходный адаптер и повторите восстановление.",
                             "Reconnect the original adapter and retry restoring DNS.");
            note = "";
        }
        if (_dnsState == DnsState.Changed)
        {
            title = DnsText("Настройки DNS изменились", "DNS settings changed");
            reason = DnsText("ZapretUI оставил внешние изменения в силе.", "ZapretUI kept the external changes.");
        }
        if (!active && advice is { Many:true, Synthetic:true })
            reason = DnsText("VPN выдал служебные адреса. Повторите проверку без внешнего VPN.",
                             "A VPN supplied virtual addresses. Test again without the external VPN.");
        if (!active && !DnsSupported)
            reason = DnsText("Смена DNS недоступна. Проверьте версию Windows, службу и настройки адаптера.",
                             "DNS switching is unavailable. Check Windows, the service and adapter settings.");
        DnsTitle.Text = title;
        DnsReason.Text = _dnsMessage ?? reason;
        DnsScope.Text = note;
        if (DnsOpen) RenderDnsPicker(title, reason);
    }

    private void UpdateDnsIntro() => DnsIntro.Text = VpnCheckNotice ?? DnsText(
        "Можно выбрать сервер сразу. Проверка сравнит ответы DNS и не изменит настройки Windows.",
        "Choose a server now or compare DNS responses. Testing leaves Windows settings unchanged.");

    private void RenderDnsPicker(string title, string reason)
    {
        var best = Recommendation?.Provider;
        var selected = SelectedDns;
        bool testing = _dnsScan != null;
        string mode = DnsAdapter.Encrypted ? DnsText("Встроенные · DoH", "Presets · DoH") : "IPv4 · UDP";
        DnsHeading.Text = DnsText("Выбор DNS", "DNS selection");
        DnsMode.Text = mode;
        DnsBack.ToolTip = DnsText("К стратегиям", "Back to strategies");
        DnsBack.IsEnabled = !_dnsBusy;
        DnsRunAll.IsEnabled = testing || (!_dnsBusy && !CustomInvalid);
        DnsRunAll.Content = testing ? DnsText("Остановить", "Stop") : DnsText("Проверить все", "Test all");
        UpdateDnsIntro();
        DnsCurrentTitle.Text = _dnsState == DnsState.Active && _activeDns != null
            ? DnsText("Сейчас · ", "Active · ") + title : DnsText("Текущий DNS Windows", "Current Windows DNS");
        if (_dnsBaseline is { Missed.Length: > 0 } current)
            DnsCurrentTitle.Text += " · " + DnsText("нет ответа для ", "missed ") + current.Missed[0] +
                (current.Missed.Length > 1 ? $"  +{current.Missed.Length - 1}" : "");
        DnsCurrentTitle.ToolTip = DnsText("Возможны ответы из кэша. ", "May include cached answers. ") + string.Join(", ", DnsBenchmark.Hosts);
        DnsCurrentCount.Text = _dnsBaseline is { } b
            ? DnsText($"Ответов {b.Replies} из {DnsBenchmark.Attempts}", $"Replies {b.Replies} of {DnsBenchmark.Attempts}")
            : testing ? DnsText("Проверяем…","Testing…") : "—";
        DnsCurrentCount.ToolTip = _dnsBaseline == null ? null : DnsDetails(_dnsBaseline);
        DnsServerColumn.Text = DnsText("Сервер", "Server");
        DnsResultsColumn.Text = DnsText("Ответы", "Replies");
        DnsMedianColumn.Text = DnsText("Медиана", "Median");
        DnsMedianColumn.ToolTip = DnsText("Типичное время ответа DNS в миллисекундах", "Typical DNS response time in milliseconds");
        DnsRows.ItemsSource = DnsCatalog.All.Select(p =>
        {
            _dnsScores.TryGetValue(p.Id, out var score);
            bool running = testing && (_dnsRunning == null || _dnsRunning == p.Id) && score == null;
            bool winner = !testing && best == p;
            string label = DnsText("Проверить", "Test");
            string pick = selected == p ? DnsText("Выбран", "Selected") : DnsText("Выбрать", "Select");
            return new
            {
                Server = p, Name = ServerName(p), Address = p.Address(DnsAdapter.Encrypted), Winner = winner,
                Selected = selected == p, Pick = pick, PickName = pick + " " + ServerName(p),
                Badge = winner ? DnsText("Лучший", "Best") : "",
                Answers = running ? "…" : score == null ? "—" : score.Suspicious ? DnsText("Проверить IP", "Check IP") : $"{score.Replies}/{DnsBenchmark.Attempts}",
                Color = score == null ? MutedGray : score.Eligible ? StarkWhite : Amber,
                Latency = score is { MedianMs: > 0 } ? score.MedianMs + DnsText(" мс", " ms") : "—",
                Details = score == null ? p.Address(DnsAdapter.Encrypted) : DnsDetails(score),
                Ready = !_dnsBusy, Action = label, ActionName = label + " " + ServerName(p)
            };
        }).ToArray();
        DnsHint.Text = DnsText($"Для рекомендации нужны все {DnsBenchmark.Attempts} ответов. Ручной выбор важнее рейтинга.",
            $"A recommendation requires all {DnsBenchmark.Attempts} replies. Your selection takes priority.");
        RenderCustomDns(selected, best, testing);
        DnsRestore.Visibility = DnsCanRestore ? Visibility.Visible : Visibility.Collapsed;
        DnsRestore.Content = DnsText("Вернуть DNS", "Restore DNS");
        DnsRestore.IsEnabled = !_dnsBusy && DnsCanRestore;
        DnsCommit.IsEnabled = !_dnsBusy && DnsSupported && DnsSelection.CanApply(_dnsState, _activeDns, selected);
        DnsCommit.Content = DnsText("Применить", "Apply");
        string verdict = DnsText("Выберите DNS-сервер", "Select a DNS server");
        string explanation = DnsText("DNS изменится для всех приложений до выхода из ZapretUI.",
            "The DNS setting will apply to all apps until you quit ZapretUI.");
        if (!DnsSupported || _dnsState is DnsState.RestorePending or DnsState.PreviousAdapter)
        {
            verdict = title;
            explanation = reason;
        }
        else if (selected != null && selected != _activeDns)
        {
            verdict = (_dnsChoice.Manual == null ? DnsText("Рекомендуем · ", "Recommended · ") : DnsText("Выбран · ", "Selected · "))
                + ServerName(selected) + " · " + selected.Address(DnsAdapter.Encrypted);
            var score = _dnsScores.GetValueOrDefault(selected.Id);
            string warning = !DnsResultsFresh || score == null ? DnsText("Нет свежей проверки.", "No recent test.")
                : score.Suspicious ? DnsText("Обнаружены подозрительные ответы.", "Suspicious replies detected.")
                : !score.Eligible ? DnsText($"Получено {score.Replies} из {DnsBenchmark.Attempts} ответов.", $"Received {score.Replies} of {DnsBenchmark.Attempts} replies.")
                : "";
            if (_dnsBaseline?.Suspicious == true)
                warning += DnsText(" Windows вернула подозрительные адреса.", " Windows returned suspicious addresses.");
            explanation = (warning + " " + DnsText("Для всех приложений до выхода из ZapretUI.",
                "For all apps until you quit ZapretUI.")).TrimStart();
        }
        else if (CustomInvalid)
        {
            verdict = DnsText("Проверьте адрес", "Check the address");
            explanation = DnsText("Укажите IPv4, например 192.168.1.1. Имена сайтов и ссылки не поддерживаются.",
                "Use an IPv4 address such as 192.168.1.1. Hostnames and URLs are not supported.");
        }
        else if (DnsCanRestore) { verdict = title; explanation = reason; }
        else if (_dnsBaseline?.Suspicious == true)
        {
            verdict = DnsText("Проверьте подключение", "Check your connection");
            explanation = DnsText("Обнаружены подменные адреса. Повторите тест без внешнего VPN.",
                "Synthetic addresses detected. Test again without the external VPN.");
        }
        else if (_dnsScores.Count > 0)
        {
            verdict = DnsText("Нет рекомендации", "No recommendation");
            explanation = DnsText("Можно выбрать DNS вручную. Наведите курсор на строку, чтобы увидеть подробности.",
                "You can choose a server manually. Hover over a row for details.");
        }
        if (testing)
        {
            verdict = DnsText("Проверяем DNS…", "Testing DNS…");
            explanation = DnsText("Настройки Windows остаются прежними.", "Windows settings remain unchanged.");
        }
        DnsVerdict.Text = verdict;
        DnsExplanation.Text = _dnsMessage ?? explanation;
    }

    private static string DnsDetails(DnsScore score) => score.Suspicious
        ? DnsText("Получены подменные или одинаковые адреса для разных сайтов.", "Synthetic or identical addresses returned for different sites.")
        : score.Missed.Length > 0 ? DnsText("Пропущены запросы к ", "Missed lookups for ") + string.Join(", ", score.Missed)
        : DnsText($"Все запросы успешны. 90% ответов за {score.TailMs} мс или быстрее.",
                  $"All lookups succeeded. 90% of responses within {score.TailMs} ms.");

    private void SetDnsBusy(bool busy)
    {
        _dnsBusy = busy;
        UpdateAi();
        ++_dnsRevision;
        BenchmarkButton.IsEnabled = HomeBenchmark.IsEnabled = AdaptiveSetup.IsEnabled = !busy;
        RenderDns();
    }

    private async void DnsRun_Click(object sender, RoutedEventArgs e)
    {
        if (sender == DnsRunAll && _dnsScan != null) { _dnsScan.Cancel(); return; }
        if (NetworkCheckBusy || _exiting || !CanStartNetworkCheck()) return;
        if ((sender == DnsRunAll && CustomInvalid) || (sender == CustomDnsTest && _customDns == null))
        {
            CustomDnsInput.Focus();
            CustomDnsInput.SelectAll();
            return;
        }
        var only = sender == CustomDnsTest ? _customDns : (sender as Button)?.Tag as DnsProvider;
        using var scan = CancellationTokenSource.CreateLinkedTokenSource(_releaseLifetime.Token);
        _dnsScan = scan;
        _dnsRunning = only?.Id;
        _dnsMessage = null;
        long now = Environment.TickCount64;
        Guid adapter = DnsAdapter.Current();
        if (only == null || adapter == Guid.Empty || _dnsAdapter != adapter || now - _dnsStarted > 120_000)
            ClearDnsResults();
        if (only != null) _dnsScores.Remove(only.Id);
        if (_dnsScores.Count == 0) _dnsStarted = now;
        _dnsAdapter = adapter;
        _dnsBaseline = null;
        SetDnsBusy(true);
        try
        {
            async Task Test(DnsProvider? p)
            {
                var score = await Task.Run(() => DnsBenchmark.MeasureAsync(p, DnsAdapter.Encrypted, scan.Token), scan.Token);
                if (_exiting || scan.IsCancellationRequested) return;
                if (p == null) _dnsBaseline = score;
                else _dnsScores[p.Id] = score;
                RenderDns();
            }
            var checks = DnsCatalog.All.Where(p => only == null || p == only).Select(p => Test(p)).ToList();
            if (_customDns is { Custom:true } custom && (only == null || only == custom))
                checks.Add(Test(custom));
            checks.Add(Test(null));
            await Task.WhenAll(checks);
            scan.Token.ThrowIfCancellationRequested();
            if (_exiting) return;
            if (adapter == Guid.Empty || adapter != DnsAdapter.Current())
            {
                _dnsAdapter = Guid.Empty;
                _dnsMessage = DnsText("Не удалось подтвердить сетевой адаптер. Проверьте сеть и VPN.",
                    "Could not confirm the network adapter. Check your connection and VPN.");
            }
            else
            {
                foreach (var p in _dnsScores.Values.Where(s => only == null || s.Provider == only))
                    AppendLog($"[DNS] {ServerName(p.Provider!)} · {p.Replies}/{DnsBenchmark.Attempts} · {p.MedianMs} " +
                        DnsText("мс · ", "ms · ") + DnsDetails(p));
            }
        }
        catch (OperationCanceledException)
        {
            ClearDnsResults();
            _dnsMessage = DnsText("Проверка остановлена. DNS не менялся.", "Test stopped. DNS unchanged.");
        }
        catch
        {
            ClearDnsResults();
            _dnsMessage = DnsText("Не удалось завершить проверку. Повторите её.", "Test failed. Please retry.");
        }
        finally
        {
            _dnsScan = null;
            _dnsRunning = null;
            if (!_exiting) { SetDnsBusy(false); RefreshDnsStatus(); }
        }
    }

    private async void DnsApply_Click(object sender, RoutedEventArgs e)
    {
        if (_isBenchmarking || _dnsBusy || _exiting) return;
        if (sender == DnsApply && !DnsCanRestore) { DnsMenu_Click(sender, e); return; }
        bool restore = sender == DnsRestore || sender == DnsApply;
        if (restore && !DnsCanRestore) return;
        var selected = restore ? null : SelectedDns;
        var previous = DnsCanRestore ? _activeDns : null;
        var expected = Guid.Empty;
        if (!restore)
        {
            if (!CanStartNetworkCheck() || !DnsSupported) return;
            if (selected == null || !DnsSelection.CanApply(_dnsState, previous, selected))
            {
                RenderDns();
                return;
            }
            expected = DnsAdapter.Current(selected);
            if (expected == Guid.Empty || (_dnsAdapter != Guid.Empty && _dnsAdapter != expected))
            {
                _dnsChoice.Reset();
                ClearDnsResults();
                _dnsMessage = DnsText("Проверьте адаптер и VPN, затем выберите DNS заново. Настройки не изменены.",
                    "Check the adapter and VPN, then select DNS again. Settings unchanged.");
                RenderDns();
                return;
            }
        }
        var token = _releaseLifetime.Token;
        _dnsMessage = restore ? DnsText("Возвращаем прежние настройки…", "Restoring previous settings…")
            : DnsText("Применяем DNS и проверяем подключение…", "Applying DNS and checking connectivity…");
        SetDnsBusy(true);
        try
        {
            var result = await Task.Run(() => DnsChange.ApplyAsync(selected, previous, expected,
                SendDns, DnsAdapter.Current, DnsCheck.ProbeAsync, token));
            if (_exiting) return;
            _dnsState = result.State;
            _activeDns = result.Provider;
            _dnsMessage = result.State == DnsState.AlreadySet && selected != null
                ? $"{ServerName(selected)} · {selected.Address(DnsAdapter.Encrypted)} · " +
                    DnsText("уже настроен в Windows", "already configured in Windows")
                : DnsChangeNote(result);
            ProbeDns.ClearCache();
            _dnsChoice.Reset();
            ClearDnsResults();
            if (_dnsState is DnsState.Idle or DnsState.Active) _dnsAdvice = null;
            if (DnsCanRestore || restore || _dnsState == DnsState.AlreadySet)
            {
                DnsCard.Visibility = Visibility.Visible;
                DnsPicker.Visibility = Visibility.Collapsed;
                StrategyContent.Visibility = Visibility.Visible;
            }
            RenderDns();
            AppendLog("[DNS] " + (_dnsMessage ?? DnsTitle.Text));
        }
        catch
        {
            _dnsState = DnsState.RestorePending;
            _dnsMessage = null;
            DnsCard.Visibility = Visibility.Visible;
        }
        finally
        {
            if (!_exiting) SetDnsBusy(false);
        }
    }

    private static string? DnsChangeNote(DnsChange result)
    {
        if (result.State == DnsState.RestorePending)
            return DnsText("Не удалось подтвердить восстановление DNS. Подключите исходный адаптер и повторите возврат.",
                "DNS restoration could not be confirmed. Reconnect the original adapter and retry restoring DNS.");
        if (result.State == DnsState.Failed)
            return DnsText("Не удалось сменить DNS. Проверьте подключение и службу ZapretUI.",
                "Could not change DNS. Check your connection and the ZapretUI service.");
        if (result.State == DnsState.PreviousAdapter) return null;
        if (result.State == DnsState.Unsupported)
            return DnsText("Этот профиль DNS не поддерживается. Проверьте настройки Windows.",
                "This DNS profile is unsupported. Check Windows settings.");
        if (result.Notice == DnsNotice.Conflict || result.State is DnsState.NoAdapter or DnsState.Changed)
            return DnsText("Сеть или DNS изменились. Проверьте текущие настройки и выберите сервер заново.",
                "The network or DNS changed. Check the current settings and choose a server again.");
        return result.Notice switch
        {
            DnsNotice.Partial => DnsText("Не все проверенные сайты получили адрес. DNS оставлен включённым.",
                "Some test sites did not resolve. The selected DNS remains active."),
            DnsNotice.PreviousActive => DnsText("Не удалось применить новый DNS. Снова включён предыдущий сервер.",
                "The new DNS could not be applied. Your previous server is active again."),
            DnsNotice.WindowsRestored => DnsText("Не удалось подтвердить работу нового DNS. Исходные настройки Windows восстановлены.",
                "The new DNS could not be verified. Your original Windows settings were restored."),
            _ when result.State == DnsState.Idle => DnsText("Прежние настройки DNS восстановлены.", "Previous DNS settings restored."),
            _ => null
        };
    }
}
