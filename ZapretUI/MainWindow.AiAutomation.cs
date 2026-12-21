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
                AppendLog(UiText.Get("[AI] Для автоподключения сначала откройте AI Services и подтвердите памятку."));
            else
            {
                EnsureServersLoaded();
                if (_profile == null || (Selection().Length == 0 && _customSites.Length == 0))
                    AppendLog(UiText.Get("[AI] Для автоподключения выберите сервер и нейросети в AI Services."));
                else if (_tunnel == null && _aiTask == null && _subscriptionTask == null)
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
        if (_exiting || hours == 0 || _backgroundSync != null || _subscriptionTask != null) return;
        EnsureServersLoaded();
        if (_profiles is not { } profiles) return;
        using var batch = new CancellationTokenSource();
        _backgroundSync = batch;
        try
        {
            foreach (var feed in profiles.DueFeeds(hours, DateTimeOffset.UtcNow))
            {
                if (batch.IsCancellationRequested || _exiting || _subscriptionTask != null) break;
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
                    if (_exiting || _subscriptionTask != null || !profiles.TryRefresh(feed, body)) continue;
                    AppendLog(UiText.Format($"[AI] Подписка №{feed.Id} обновлена автоматически."));
                    // Keep the live tunnel and its displayed server unchanged until disconnect.
                    if (_tunnel != null) _refreshAfterDisconnect = true;
                    else ReloadUpdatedProfiles();
                }
                catch (Exception) when (batch.IsCancellationRequested) { break; }
                catch (Exception)
                {
                    _retryAfter[feed.Id] = DateTimeOffset.UtcNow.AddMinutes(15);
                    AppendLog(UiText.Format($"[AI] Не удалось обновить подписку №{feed.Id}. Проверьте её в AI Services."));
                }
            }
        }
        catch (Exception) { AppendLog(UiText.Get("[AI] Не удалось проверить сроки обновления подписок.")); }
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