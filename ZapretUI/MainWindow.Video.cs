using System.IO;
using ZapretUI.Services;

namespace ZapretUI;

public partial class MainWindow
{
    // All route transitions and mutex ownership stay on the WPF dispatcher.
    private AiRouting? _routing;
    private VideoRelay? _video;
    private string[] _vpnDomains = [];
    private string[] _videoExclusions = [];

    private void ApplyRoutes(string[] domains, VideoRelay? video, string[] exclusions)
    {
        if (domains.Length == 0 && video == null)
        {
            var old = _routing;
            _routing = null;
            old?.Dispose();
            return;
        }
        var next = new AiRouting(domains, _tunnel?.Port ?? 0, video?.Port ?? 0, exclusions);
        try { next.Enable(_routing); }
        catch { next.Dispose(); throw; }
        var previous = _routing;
        _routing = next;
        previous?.Dispose();
    }

    private void EnableVpnRoutes(string[] domains)
    {
        ApplyRoutes(domains, _video, _videoExclusions);
        _vpnDomains = domains;
    }

    private void DisableVpnRoutes()
    {
        if (_vpnDomains.Length == 0) return;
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

    private void SyncVideo(bool running)
    {
        bool enable = _settings.UseVideoRelay(running, _isBenchmarking, _exiting);
        if (!enable && _video == null) return;
        VideoRelay? candidate = null;
        try
        {
            string[] exclusions = enable ? ReadDomains(UserExcludePath).Split('\n')
                .Select(s=>s.Trim().ToLowerInvariant())
                .Where(s=>s=="googlevideo.com" || s.EndsWith(".googlevideo.com",StringComparison.Ordinal)).ToArray() : [];
            if (exclusions.Contains("googlevideo.com"))
            {
                enable = false;
                AppendLog(UiText.Get("[YT] Локальный прокси пропущен. googlevideo.com в исключениях."));
            }
            if (enable && _video!=null && exclusions.SequenceEqual(_videoExclusions)) return;
            if (!enable && _video==null) return;
            if (enable)
            {
                if (!AcquireAi()) { AppendLog(UiText.Get("[YT] Маршрут занят другим экземпляром.")); return; }
                candidate = new VideoRelay(AppendLog);
            }
            ApplyRoutes(_vpnDomains, candidate, exclusions);
            _video?.Dispose();
            _video = candidate;
            _videoExclusions = exclusions;
            candidate = null;
            AppendLog(enable ? UiText.Get("[YT] Локальный прокси YouTube включён. Повторный выбор сервера разрешён.")
                : UiText.Get("[YT] Локальный прокси YouTube отключён. Загрузкой управляет браузер."));
        }
        catch (Exception ex)
        {
            candidate?.Dispose();
            if (!enable)
            {
                _video?.Dispose();
                _video=null;
                if (_vpnDomains.Length==0) _routing=null;
            }
            AppendLog(UiText.Get("[YT] Не удалось применить маршрут видео. ") + ex.Message);
        }
        finally { ReleaseAi(); }
    }
}
