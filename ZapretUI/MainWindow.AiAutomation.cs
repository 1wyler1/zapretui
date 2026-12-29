using System.Windows;
using System.Windows.Threading;
using ZapretUI.Services;

namespace ZapretUI;

public partial class MainWindow
{
    private readonly DispatcherTimer _feedTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private CancellationTokenSource? _backgroundSync;
    private bool _refreshAfterDisconnect;
    private readonly Dictionary<int, DateTimeOffset> _retryAfter = new();

    private void StartAiAutomation()
    {
        if (_exiting) return;
        _feedTimer.Tick += CheckSubscriptions;
        if (_settings.AiAutoConnect)
        {
            if (!_settings.AiNoticeAccepted)
                AppendLog(UiText.Get("[VPN] Для автоподключения сначала откройте VPN и подтвердите памятку."));
            else
            {
                EnsureServersLoaded();
                if (_profile == null || !HasVpnSelection)
                    AppendLog(ServerText("[VPN] Для автоподключения выберите сервер и укажите, что направлять через VPN.",
                        "[VPN] To auto-connect, select a server and choose what to route through the VPN."));
                else if (!NetworkCheckBusy && _tunnel == null && _aiTask == null && _subscriptionTask == null)
                    _ = ConnectAiAsync();
            }
        }
        ConfigureSubscriptionTimer();
    }

    private void ConfigureSubscriptionTimer()
    {
        _feedTimer.Stop();
        _retryAfter.Clear();
        _backgroundSync?.Cancel();
        if (_exiting || _settings.FeedRefreshHours == 0) return;
        _feedTimer.Start();
        _ = RefreshDueSubscriptionsAsync();
    }

    private void CheckSubscriptions(object? sender, EventArgs e) => _ = RefreshDueSubscriptionsAsync();

    private async Task RefreshDueSubscriptionsAsync()
    {
        int hours = _settings.FeedRefreshHours;
        if (_exiting || hours == 0 || _backgroundSync != null || _subscriptionTask != null || ServerSwitchBusy || ServerSpeedBusy) return;
        EnsureServersLoaded();
        if (_profiles is not { } profiles) return;
        using var batch = new CancellationTokenSource();
        _backgroundSync = batch;
        try
        {
            foreach (var feed in profiles.DueFeeds(hours, DateTimeOffset.UtcNow))
            {
                if (batch.IsCancellationRequested || _exiting || _subscriptionTask != null || ServerSwitchBusy || ServerSpeedBusy) break;
                if (!ReferenceEquals(profiles.FindFeed(feed.Id), feed)) continue;
                if (_retryAfter.GetValueOrDefault(feed.Id) > DateTimeOffset.UtcNow) continue;
                _retryAfter.Remove(feed.Id);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(batch.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(25));
                    var address = AiSubscription.Address(feed.Address);
                    var body = await AiSubscription.LoadAsync(address, timeout.Token);
                    timeout.Token.ThrowIfCancellationRequested();
                    // A manual refresh or deletion during the download takes precedence.
                    if (_exiting || _subscriptionTask != null || ServerSwitchBusy || ServerSpeedBusy || !profiles.TryRefresh(feed, body)) continue;
                    AppendLog(UiText.Format($"[VPN] Подписка №{feed.Id} обновлена автоматически."));
                    // Keep the live tunnel and its displayed server unchanged until disconnect.
                    if (_tunnel != null) _refreshAfterDisconnect = true;
                    else ReloadUpdatedProfiles();
                }
                catch (Exception) when (batch.IsCancellationRequested) { break; }
                catch (Exception)
                {
                    _retryAfter[feed.Id] = DateTimeOffset.UtcNow.AddMinutes(15);
                    AppendLog(UiText.Format($"[VPN] Не удалось обновить подписку №{feed.Id}. Проверьте её в VPN."));
                }
            }
        }
        catch (Exception) { AppendLog(UiText.Get("[VPN] Не удалось проверить сроки обновления подписок.")); }
        finally
        {
            _backgroundSync = null;
            if (!_exiting && batch.IsCancellationRequested && _settings.FeedRefreshHours != 0)
                _ = RefreshDueSubscriptionsAsync();
        }
    }

    private void ReloadUpdatedProfiles()
    {
        _refreshAfterDisconnect = false;
        _pingTask?.Cancel();
        try { RefreshServers(ViewedGroup?.Id); }
        catch (Exception) { AiMessage(UiText.Get("Не удалось показать обновлённый список серверов."), true); }
    }
}
