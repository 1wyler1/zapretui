using ZapretUI.Services;

namespace ZapretUI;

public partial class MainWindow
{
    // All route transitions and mutex ownership stay on the WPF dispatcher.
    private AiRouting? _routing;
    private VideoRelay? _video;
    private string[] _vpnDomains = [];
    private string[] _videoExclusions = [];
    private bool _vpnAppRoutes;

    private void ApplyRoutes(string[] domains, VideoRelay? video, string[] exclusions, bool appRouting = false)
    {
        if (domains.Length == 0 && video == null)
        {
            var old = _routing;
            if (!_exiting && _video != null) old?.Disable();
            _routing = null;
            old?.Dispose();
            return;
        }
        var next = new AiRouting(domains, _tunnel?.Port ?? 0, video?.Port ?? 0, exclusions, video?.PageRoute(appRouting) ?? 0);
        try { next.Enable(_routing); }
        catch { next.Dispose(); throw; }
        // A browser can retain the previous script briefly during a mode switch.
        if (video != null) video.PagesPaused = appRouting;
        var previous = _routing;
        _routing = next;
        previous?.Dispose();
    }

    private void EnableVpnRoutes(string[] domains)
    {
        // Called before the router starts. Remember the choice even if the
        // user only enables the YouTube proxy later in the same VPN session.
        bool apps = !VpnFullMode && VpnHasApps;
        if (domains.Length != 0 || _vpnDomains.Length != 0 || (_video != null && apps != _vpnAppRoutes))
            ApplyRoutes(domains, _video, _videoExclusions, apps);
        _vpnAppRoutes = apps;
        _vpnDomains = domains;
    }

    private void DisableVpnRoutes()
    {
        bool resumePages = _vpnAppRoutes && _video != null;
        _vpnAppRoutes = false;
        if (_vpnDomains.Length == 0 && !resumePages) return;
        _vpnDomains = [];
        try { ApplyRoutes([], _video, _videoExclusions); }
        catch
        {
            _video?.Dispose();
            _video = null;
            ApplyRoutes([], null, []);
            throw;
        }
    }

    private bool SyncVideo(bool running)
    {
        bool enable = _settings.UseVideoRelay(running, _isBenchmarking, _exiting);
        if (!enable && _video == null) return true;
        VideoRelay? candidate = null;
        try
        {
            string[] exclusions = enable ? VideoRelay.MediaExclusions(ReadDomains(UserExcludePath)) : [];
            if (exclusions.Contains("googlevideo.com"))
            {
                enable = false;
                AppendLog(UiText.Get("[YT] Локальный прокси пропущен. googlevideo.com в исключениях."));
            }
            if (enable && _video != null && exclusions.SequenceEqual(_videoExclusions)) return true;
            if (!enable && _video == null)
            {
                _videoExclusions = exclusions;
                return true;
            }
            if (enable)
            {
                if (!AcquireAi()) { AppendLog(UiText.Get("[YT] Маршрут занят другим экземпляром.")); return false; }
                candidate = new VideoRelay(AppendLog);
            }
            ApplyRoutes(_vpnDomains, candidate, exclusions, _vpnAppRoutes);
            var previous = _video;
            _video = candidate;
            _videoExclusions = exclusions;
            candidate = null;
            previous?.Dispose();
            AppendLog(enable ? UiText.Get("[YT] Локальный прокси YouTube включён. Повторный выбор сервера разрешён.")
                : UiText.Get("[YT] Локальный прокси YouTube отключён. Загрузкой управляет браузер."));
            return true;
        }
        catch (Exception ex)
        {
            candidate?.Dispose();
            // A failed replacement can leave the old combined VPN + video
            // PAC installed. Never strand that PAC on a closed relay port.
            if (_routing == null)
            {
                _video?.Dispose();
                _video = null;
            }
            AppendLog(UiText.Get("[YT] Не удалось применить маршрут видео. ") +
                (ex is AiServices.ConfigError ? ex.Message : VpnText(
                    "Проверьте системный прокси и повторите попытку.",
                    "Check the system proxy and try again.")));
            return false;
        }
        finally { ReleaseAi(); }
    }
}
