using System.Windows;
using ZapretUI.Services;

namespace ZapretUI;

public partial class MainWindow
{
    private CancellationTokenSource? _speedTask;
    private CancellationTokenSource? _serverSwitch;
    private bool ServerSwitchBusy => _serverSwitch != null;
    private bool ServerSpeedBusy => _speedTask != null;
    private bool _sortBySpeed;
    private AiServerView? _pendingServer;
    // Feed refresh can reorder entries while a tunnel is active. Never read credentials
    // using an old row index in the new list, and never put them into a WPF binding.
    private AiProfiles.Entry[] _serverEntries = [];

    private static string ServerText(string ru, string en) => UiText.English ? en : ru;
    private static string ServerNumber(double value) =>
        value.ToString("0.#", UiText.English ? System.Globalization.CultureInfo.InvariantCulture : System.Globalization.CultureInfo.CurrentCulture);

    private void CancelServerMeasurements()
    {
        _speedTask?.Cancel();
        _serverSwitch?.Cancel();
        _pingTask?.Cancel();
    }

    private void UpdateServerTools(bool canBrowse)
    {
        var row = Servers.SelectedItem as AiServerView;
        bool switching = _tunnel?.Running == true && row != null && ReferenceEquals(row, _pendingServer);
        ServerDone.Content = ServerSwitchBusy ? ServerText("Проверка…", "Checking…")
            : switching ? ServerText("Переключить", "Switch")
            : row == null ? UiText.Get("Назад") : UiText.Get("Готово");
        ServerDone.IsEnabled = canBrowse && (!switching || !NetworkCheckBusy);
        ServerBack.IsEnabled = !ServerSwitchBusy;
        ForgetKey.Visibility = _tunnel == null && !ServerSwitchBusy ? Visibility.Visible : Visibility.Collapsed;
        RefreshPing.Content = ServerText("↻  Задержка", "↻  Latency");
        RefreshPing.IsEnabled = canBrowse && _pingTask == null && ViewedGroup != null;
        SpeedAll.IsEnabled = ServerSpeedBusy || canBrowse && !NetworkCheckBusy && ViewedGroup != null;
        SpeedAll.Content = ServerSpeedBusy ? ServerText("■  Остановить", "■  Stop test") : ServerText("↓  Скорость всех", "↓  Test all speeds");
        SpeedAll.ToolTip = ServerSpeedBusy ? ServerText("Остановить загрузку", "Stop downloading")
            : ServerText("Сравнить все серверы в группе, включая скрытые поиском. Примерно 2 МБ на сервер.",
                "Compare every server in this group, including those hidden by search. About 2 MB per server.");
        SpeedOne.IsEnabled = canBrowse && !NetworkCheckBusy && row != null;
        SpeedOne.Content = ServerText("Тест скорости", "Speed test");
        SpeedOne.ToolTip = ServerText("Измерить скорость загрузки выбранного сервера. Примерно 2 МБ.",
            "Test the selected server’s download speed. About 2 MB.");
        UpdateServerSort();
    }

    private void UpdateServerSort()
    {
        SortSpeed.Content = (_sortBySpeed ? "↓  " : "⇅  ") + ServerText("По скорости", "By speed");
        SortSpeed.Foreground = _sortBySpeed ? Accent : StarkWhite;
        SortSpeed.ToolTip = ServerText("Сначала более высокая скорость загрузки. Повторное нажатие вернёт исходный порядок.",
            "Fastest download first. Click again to restore the original order.");
        SortServers.Content = (_sortByLatency ? "↑  " : "⇅  ") + ServerText("По задержке", "By latency");
        SortServers.Foreground = _sortByLatency ? Accent : StarkWhite;
    }

    private void SortSpeed_Click(object sender, RoutedEventArgs e)
    {
        _sortByLatency = false;
        _sortBySpeed = !_sortBySpeed;
        UpdateServerSort();
        RefilterServers();
    }

    private async void SpeedAll_Click(object sender, RoutedEventArgs e)
    {
        if (_speedTask != null) { _speedTask.Cancel(); return; }
        if (ViewedGroup is { } group) await RunSpeedTestsAsync(_rows.Where(r => r.Source == group.Id).ToArray());
    }

    private async void SpeedOne_Click(object sender, RoutedEventArgs e)
    {
        if (Servers.SelectedItem is AiServerView row) await RunSpeedTestsAsync([row]);
    }

    private void ServerStatus(string text, bool warning = false)
    {
        if (_exiting || AiList.Visibility != Visibility.Visible) return;
        AiDetail.Text = text;
        AiDetail.Foreground = warning ? Amber : TelemetryGray;
    }

    private int EntryIndex(AiServerView row)
    {
        if (_profiles == null || row.Index >= _rows.Length || !ReferenceEquals(_rows[row.Index], row)) return -1;
        var source = _serverEntries[row.Index];
        if (row.Index < _profiles.Entries.Count && ReferenceEquals(source, _profiles.Entries[row.Index])) return row.Index;
        static ReadOnlySpan<char> Identity(string key)
        {
            int split = key.IndexOf('#');
            return split < 0 ? key.AsSpan() : key.AsSpan(0, split);
        }
        for (int i = 0; i < _profiles.Entries.Count; i++)
        {
            var entry = _profiles.Entries[i];
            if (entry.Source == source.Source && Identity(entry.Key).SequenceEqual(Identity(source.Key))) return i;
        }
        return -1;
    }

    private static AiServices.Profile ParseServer(AiProfiles.Entry entry) =>
        AiServices.Parse(entry.Key) with { Subscription = entry.Source != 0 };

    private static Task<SpeedSample> MeasureServerAsync(AiServices.Profile profile, bool probeOnly,
        CancellationToken ct, Action<int>? received = null, AiTunnel? active = null, string? probeAdapter = null) =>
        Task.Run(async () =>
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(probeOnly ? 10 : 18));
        try
        {
            // No PAC, hosts, TUN or system proxy changes. Never dispose the main tunnel.
            using var isolated = active == null ? new AiTunnel() : null;
            if (isolated != null)
            {
                try { await isolated.StartCoreAsync(profile, [VpnSpeedProbe.Host], deadline.Token, [],probeAdapter:probeAdapter); }
                catch (Exception ex) when (isolated.Step == AiTunnel.StartupStep.Endpoint &&
                    ex is System.IO.IOException or System.Net.Sockets.SocketException)
                {
                    return SpeedSample.Failed(SpeedFailure.Endpoint);
                }
            }
            var tunnel = active ?? isolated!;
            using var client = VpnSpeedProbe.Client(tunnel.DiagnosticPort);
            return await VpnSpeedProbe.DownloadAsync(client, probeOnly, deadline.Token, received);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return SpeedSample.Failed(SpeedFailure.Timeout); }
        catch (Exception) { return SpeedSample.Failed(SpeedFailure.NoResponse); }
    }, ct);

    private async Task RunSpeedTestsAsync(AiServerView[] rows)
    {
        if (rows.Length == 0 || NetworkCheckBusy || ServerSpeedBusy || ServerSwitchBusy || _subscriptionTask != null || _aiTask != null ||
            _exiting || _profiles == null) return;
        double estimate = Math.Ceiling(rows.Length * VpnSpeedProbe.BytesPerServer / 100_000d) / 10d;
        string info = ServerText(
            $"Серверов для проверки: {rows.Length}. Объём тестовых данных до {estimate} МБ плюс служебный трафик.\n\nПрограмма по очереди загрузит тестовые данные с Cloudflare через каждый профиль. Это расходует трафик подписки. Маршрут Windows не изменится.\n\nНачать измерение?",
            $"Servers to test: {rows.Length}. Test data up to {ServerNumber(estimate)} MB plus network overhead.\n\nThe app downloads test data from Cloudflare through each profile in turn. This uses subscription data. Windows routing stays unchanged.\n\nStart the test?");
        if (MessageBox.Show(this, info, ServerText("Скорость загрузки", "Download speed"), MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        if (_exiting || NetworkCheckBusy || ServerSpeedBusy || ServerSwitchBusy || _aiTask != null || _subscriptionTask != null || !AiList.IsVisible) return;
        // A feed refresh may remove one entry without invalidating the rest of the group.
        // A removed but still connected server can be tested using its existing tunnel.
        bool IsCurrent(AiServerView row) => ReferenceEquals(CurrentServer.Content, row) && _tunnel?.Running == true;
        var stale = rows.Where(row => !IsCurrent(row) && EntryIndex(row) < 0).ToHashSet();
        foreach (var row in stale) row.SetSpeed(null);
        int skipped = stale.Count;
        rows = rows.Where(row => !stale.Contains(row)).ToArray();
        if (rows.Length == 0)
        {
            ServerStatus(ServerText("Этих серверов больше нет в подписке. Обновите список после отключения.",
                "These servers are no longer in the subscription. Refresh the list after disconnecting."), true);
            return;
        }

        using var cancel = new CancellationTokenSource();
        _speedTask = cancel;
        _pingTask?.Cancel();
        UpdateAi();
        long bytes = 0;
        int finished = 0, passed = 0, endpoints = 0;
        bool limited = false;
        AiServerView? checking = null;
        SpeedSample? best = null;
        foreach (var row in rows) row.SetSpeed(null);
        try
        {
            foreach (var row in rows)
            {
                cancel.Token.ThrowIfCancellationRequested();
                checking = row;
                row.SetSpeed(null, true);
                ServerStatus(ServerText($"Проверяю {finished+1} из {rows.Length} · получено {bytes/1e6:0.#} МБ",
                    $"Testing {finished+1} of {rows.Length} · {ServerNumber(bytes/1e6)} MB received"));
                SpeedSample sample;
                try
                {
                    var profile = ParseServer(_serverEntries[row.Index]);
                    var active = ReferenceEquals(CurrentServer.Content, row) && _tunnel?.Running == true ? _tunnel : null;
                    sample = await MeasureServerAsync(profile, false, cancel.Token, n => Interlocked.Add(ref bytes, n), active, _tunnel?.PhysicalName);
                }
                catch (AiServices.ConfigError) { sample = SpeedSample.Failed(SpeedFailure.NoResponse); }
                cancel.Token.ThrowIfCancellationRequested();
                row.SetSpeed(sample);
                checking = null;
                finished++;
                if (sample.Mbps.HasValue)
                {
                    passed++;
                    if (best == null || sample.Mbps > best.Value.Mbps) best = sample;
                }
                if (sample.Failure == SpeedFailure.Endpoint) endpoints++;
                if (sample.Failure == SpeedFailure.RateLimited) { limited = true; break; }
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch { checking?.SetSpeed(SpeedSample.Failed(SpeedFailure.NoResponse)); checking = null; }
        finally
        {
            checking?.SetSpeed(null);
            _speedTask = null;
            if (!_exiting)
            {
                UpdateAi();
                if (_sortBySpeed) RefilterServers();
                var prefix = cancel.IsCancellationRequested ? ServerText("Остановлено · ", "Stopped · ")
                    : limited ? ServerText("Лимит Cloudflare · ", "Cloudflare rate limit · ") : "";
                var result = ServerText($"Измерено {passed} из {rows.Length} · {bytes/1e6:0.#} МБ",
                    $"Measured {passed} of {rows.Length} · {ServerNumber(bytes/1e6)} MB");
                if (best?.Mbps is double peak && rows.Length > 1)
                    result += ServerText($" · максимум {peak:0.#} Мбит/с", $" · fastest {ServerNumber(peak)} Mbps");
                if (endpoints == rows.Length)
                    result = ServerText("Нет публичного адреса. Проверьте DNS и другие VPN.",
                        "No public address found. Check your DNS and other active VPNs.");
                if (skipped > 0) result += ServerText($" · устарело {skipped}", $" · skipped {skipped} outdated");
                ServerStatus(prefix + result, limited || passed == 0 || skipped > 0);
            }
        }
    }

    private async void ServerDone_Click(object sender, RoutedEventArgs e)
    {
        if (_exiting || ServerSwitchBusy || ServerSpeedBusy || _subscriptionTask != null || _aiTask != null) return;
        if (_pendingServer == null || !ReferenceEquals(Servers.SelectedItem, _pendingServer) ||
            _tunnel is not { Running: true } previous || _profile == null || _profiles == null)
        {
            ShowAiPage(AiHome);
            return;
        }
        if (NetworkCheckBusy) return;
        var candidate = _pendingServer;
        var index = EntryIndex(candidate);
        if (index < 0)
        {
            ServerStatus(ServerText("Сервера уже нет в подписке. Обновите список после отключения.",
                "This server is no longer in the subscription. Refresh the list after disconnecting."), true);
            return;
        }

        AiServices.Profile next;
        try { next = ParseServer(_profiles.Entries[index]); }
        catch
        {
            ServerStatus(ServerText("Не удалось прочитать профиль сервера.", "Could not read the server profile."), true);
            return;
        }
        var prior = _profile;
        using var cancel = new CancellationTokenSource();
        _serverSwitch = cancel;
        _pingTask?.Cancel();
        UpdateAi();
        ServerStatus(ServerText("Проверяю новый сервер через Cloudflare. Прежний VPN работает.",
            "Checking the new server via Cloudflare. Your previous VPN is still active."));
        SpeedFailure lastFailure = SpeedFailure.None;
        async Task<bool> Reachable(AiServices.Profile profile, AiTunnel? active = null)
        {
            var result = await MeasureServerAsync(profile, true, cancel.Token, active: active, probeAdapter: _tunnel?.PhysicalName);
            lastFailure = result.Failure;
            return result.Failure == SpeedFailure.None;
        }

        async Task<bool> StartAndVerify(AiServices.Profile profile)
        {
            if (_exiting || cancel.IsCancellationRequested) return false;
            if (_tunnel != null) await DisconnectAiAsync();
            if (_exiting || cancel.IsCancellationRequested) return false;
            _profile = profile;
            await ConnectAiAsync();
            if (_exiting || cancel.IsCancellationRequested || _tunnel is not { Running:true } tunnel) return false;
            bool ok = await Reachable(profile, tunnel);
            return !_exiting && ReferenceEquals(tunnel, _tunnel) && tunnel.Running && ok;
        }

        ServerChange result;
        try
        {
            result = await VpnProfileSwitch.RunAsync(
                async () => await Reachable(next) && !_exiting && ReferenceEquals(previous, _tunnel) && previous.Running &&
                    index == EntryIndex(candidate),
                () => StartAndVerify(next),
                () =>
                {
                    if (_exiting || _tunnel?.Running != true || index != EntryIndex(candidate))
                        throw new InvalidOperationException();
                    _profiles.Select(index);
                },
                () => StartAndVerify(prior), cancel.Token);

            if (_exiting) return;
            if (result == ServerChange.Connected)
            {
                _pendingServer = null;
                if (_refreshAfterDisconnect) ReloadUpdatedProfiles();
                else UpdateCurrentServer();
                if (AiList.Visibility == Visibility.Visible) ShowAiPage(AiHome);
                AiMessage(ServerText("VPN переключён. Новый сервер ответил по HTTPS.",
                    "VPN switched. The new server responded over HTTPS."));
            }
            else
            {
                _profile = prior;
                if (_tunnel == null && _refreshAfterDisconnect) ReloadUpdatedProfiles();
                bool running = _tunnel?.Running == true;
                var text = result switch
                {
                    ServerChange.Restored => ServerText("Новый сервер не подключился. Прежнее соединение восстановлено.",
                        "The new server failed. Your previous VPN connection was restored."),
                    ServerChange.Kept when running && lastFailure == SpeedFailure.Endpoint =>
                        ServerText("Проверьте DNS и другие VPN. Прежний сервер по-прежнему подключён.",
                            "Check your DNS and other VPNs. Your previous server remains connected."),
                    ServerChange.Kept when running && lastFailure == SpeedFailure.RateLimited => ServerText("Лимит Cloudflare. VPN остался на прежнем сервере.",
                        "Cloudflare rate limit. Your previous VPN connection is unchanged."),
                    ServerChange.Kept when running => ServerText("Новый сервер не прошёл проверку. VPN остался на прежнем сервере.",
                        "The new server failed the test. Your previous VPN connection is unchanged."),
                    ServerChange.Cancelled => ServerText("Переключение отменено.", "Switch cancelled."),
                    _ when running => ServerText("Вернулся на прежний сервер. Проверьте подключение, нет подтверждения HTTPS.",
                        "Back on the previous server. HTTPS was not confirmed. Check your connection."),
                    _ => ServerText("Не удалось восстановить подключение. VPN отключён. Проверьте сервер и сеть.",
                        "Could not restore the connection. VPN is off. Check the server and your network.")
                };
                AiMessage(text, true);
            }
        }
        finally
        {
            _serverSwitch = null;
            if (!_exiting)
            {
                UpdateAi();
                _ = RefreshLatencyAsync();
            }
        }
    }
}
