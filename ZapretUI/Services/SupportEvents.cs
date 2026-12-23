namespace ZapretUI.Services;

// Keep only recognised categories, never the original log line or its parameters.
internal sealed class SupportEvents
{
    private readonly Queue<(DateTime At,string Code)> _events = new();

    internal void Observe(string line)
    {
        bool Has(string value)=>line.Contains(value,StringComparison.OrdinalIgnoreCase);
        string? code =
            Has("[AI_LAUNCH · Win32 5]") ? "AI_LAUNCH_DENIED" :
            Has("[AI_LAUNCH") ? "AI_LAUNCH" :
            Has("[AI_SERVICE") ? "AI_SERVICE" :
            Has("[AI_ENDPOINT") ? "AI_ENDPOINT" :
            Has("[AI_RECOVERY") ? "AI_RECOVERY" :
            Has("[AI_PROXY") ? "AI_PROXY" :
            Has("[AI_DESKTOP") ? "AI_DESKTOP" :
            Has("[AI_CORE") ? "AI_CORE" :
            Has("AG_LS_PROXY") ? "AI_PROXY_OVERRIDE" :
            Has("[DNS]") ? "DNS_NOTICE" :
            Has("[TG-WS]") && (Has("прямой TCP") || Has("direct TCP") && !Has("timed out")) ? "TG_TCP_FALLBACK" :
            Has("[TG-WS]") && (Has("Разрыв") || Has("session closed") || Has("session interrupted")) ? "TG_DISCONNECT" :
            Has("Bad Gateway") ? "GATEWAY_502" :
            Has("тайм-аут") || Has("timeout") || Has("timed out") || Has("Истекло время") ? "TIMEOUT" :
            Has("отказано в доступе") || Has("access denied") ? "ACCESS_DENIED" :
            Has("[ОШИБКА]") || Has("[ERROR]") ? "APP_ERROR" : null;
        if(code==null) return;
        lock(_events)
        {
            if(_events.Count==30) _events.Dequeue();
            _events.Enqueue((DateTime.Now,code));
        }
    }

    internal void Clear()
    {
        lock(_events) _events.Clear();
    }

    internal HealthItem Snapshot()
    {
        lock(_events)
        {
            string text=string.Join(" · ",_events.GroupBy(x=>x.Code).OrderByDescending(g=>g.Last().At)
                .Select(g=>$"{g.Last().At:HH:mm:ss} {g.Key} ×{g.Count()}"));
            return new(UiText.English ? "Recent signals (30)" : "События (до 30)",
                text.Length>0 ? text : UiText.English ? "No matching events this session." : "С начала сеанса совпадений нет.",HealthLevel.Info);
        }
    }
}
