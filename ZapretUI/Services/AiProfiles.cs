using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ZapretUI.Services;

internal sealed class AiProfiles
{
    internal sealed class Entry
    {
        public int Source { get; init; }
        public string Key { get; init; } = "";
        public string Label { get; init; } = "";
        public override string ToString() => Label;
    }

    internal sealed record Feed(int Id, string Address, DateTimeOffset Updated)
    {
        public override string ToString() => UiText.Format($"Подписка {Id}");
    }
    private sealed record State(Entry[] Records, int Index, Feed[]? Feeds = null);
    private Feed[] Feeds => _data.Feeds ?? [];
    internal Feed[] DueFeeds(int hours, DateTimeOffset now) => hours is 1 or 24
        ? Feeds.Where(f => now - f.Updated >= TimeSpan.FromHours(hours)).ToArray() : [];

    internal bool TryRefresh(Feed original, string body)
    {
        if (!ReferenceEquals(FindFeed(original.Id), original)) return false;
        ImportLines(body, original with { Updated = DateTimeOffset.UtcNow },
            preserveSelection: true, automatic: true);
        return true;
    }

    internal Feed? FindFeed(int id) => Feeds.FirstOrDefault(f => f.Id == id);
    internal int SelectedSource => Selected < 0 ? 0 : Entries[Selected].Source;
    internal Feed? CurrentFeed => FindFeed(SelectedSource);
    private readonly string _path;
    private State _data = new([], -1);
    private byte[]? _revision;
    public IReadOnlyList<Entry> Entries => _data.Records;
    public int Selected => _data.Index;

    internal AiProfiles(string? path = null)
    {
        _path = path ?? UserDataPaths.Profiles;
        if (!File.Exists(_path)) return;
        byte[] cipher = SafeFiles.Read(_path,32*1024*1024);
        byte[] clear = ProtectedData.Unprotect(cipher, null, DataProtectionScope.CurrentUser);
        try
        {
            var state = JsonSerializer.Deserialize<State>(clear) ?? throw new InvalidDataException();
            if (state.Records == null || state.Records.Length > 256 || state.Index < -1 || state.Index >= state.Records.Length ||
                state.Records.Any(e => e == null || string.IsNullOrWhiteSpace(e.Key) || string.IsNullOrWhiteSpace(e.Label)))
                throw new InvalidDataException();
            if (state.Feeds is { } feeds && (feeds.Length > 256 || feeds.Any(f => f == null || f.Id <= 0 ||
                string.IsNullOrWhiteSpace(f.Address) || AiSubscription.Address(f.Address).AbsoluteUri != f.Address)
                || feeds.Select(f=>f.Id).Distinct().Count()!=feeds.Length)) throw new InvalidDataException();
            if (state.Records.Any(e => e.Source != 0 && state.Feeds?.Any(f => f.Id == e.Source) != true))
                throw new InvalidDataException();
            _data = state;
            _revision = SHA256.HashData(cipher);
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    private void Commit(State next)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(next);
        byte[] cipher;
        try { cipher = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(bytes); }

        using var lease = SafeFiles.Guard(_path);
        using var guard = SafeFiles.LockFile(_path + ".lock");
        if (File.Exists(_path) ? _revision == null || !_revision.SequenceEqual(SHA256.HashData(SafeFiles.Read(_path,32*1024*1024)))
                              : _revision != null)
            throw new AiServices.ConfigError(UiText.Get("Список изменён в другом окне. Перезапустите приложение."));
        string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            SafeFiles.Create(temp,cipher);
            File.Move(temp,_path,true);
            _revision = SHA256.HashData(cipher);
            _data = next;
        }
        finally { File.Delete(temp); }
    }

    private static string Label(string key, string protocol, int ordinal)
    {
        var parts = key.Split('#',2);
        string name = parts.Length == 2 ? Uri.UnescapeDataString(parts[1].Replace('+',' ')).Trim() : "";
        if (name.Length is 0 or > 90 || name.Contains("://") || name.Any(char.IsControl))
            name = "Сервер " + ordinal;
        return name + "   ·   " + protocol;
    }

    internal (int Added, int Duplicates, int Invalid) Import(string input)
    {
        if (input.Length > 1024 * 1024) throw new AiServices.ConfigError(UiText.Get("Список слишком большой."));
        string text = input.Trim().TrimStart('\uFEFF');
        if (!text.Contains("://") && text.Length > 12)
        {
            string b64 = text.Replace('-', '+').Replace('_', '/');
            try { text = new UTF8Encoding(false,true).GetString(Convert.FromBase64String(b64.PadRight((b64.Length+3)/4*4,'='))); }
            catch (Exception ex) when (ex is FormatException or DecoderFallbackException) { }
        }
        return ImportLines(text,null);
    }

    internal (int Count,int Skipped) Sync(Uri subscription, string decoded, bool preserveSelection = false)
    {
        var existing = Feeds.FirstOrDefault(f => f.Address == subscription.AbsoluteUri);
        var feed = new Feed(existing?.Id ?? Feeds.Select(f=>f.Id).DefaultIfEmpty().Max()+1,
            subscription.AbsoluteUri, DateTimeOffset.Now);
        var report = ImportLines(decoded,feed,preserveSelection);
        return (report.Added,report.Invalid);
    }

    private (int Added,int Duplicates,int Invalid) ImportLines(string text,Feed? feed,bool preserveSelection = false, bool automatic = false)
    {
        var lines = text.Split(['\r','\n'],StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length is 0 or > 256) throw new AiServices.ConfigError(UiText.Get("Вставьте от 1 до 256 ключей, по одному на строку."));
        var source = feed?.Id ?? 0;
        var entries = feed == null ? _data.Records.ToList() : new List<Entry>();
        static string Identity(string key)
        {
            int split = key.IndexOf('#');
            return split < 0 ? key : key[..split];
        }
        var byKey = new Dictionary<string,int>(StringComparer.Ordinal);
        for (int i = 0; i < entries.Count; i++)
            if (entries[i].Source == source) byKey.TryAdd(Identity(entries[i].Key),i);
        var prior = Selected < 0 ? null : Entries[Selected];
        int selected = -1, firstNew = -1, invalid = 0, duplicates = 0;
        string reason = "";
        bool placeholder = false;
        foreach (string key in lines)
        {
            if (feed != null && Uri.TryCreate(key, UriKind.Absolute, out var uri) &&
                (uri.IdnHost is "0.0.0.0" or "::" || uri.IsLoopback))
            {
                placeholder = true;
                invalid++;
                continue;
            }
            AiServices.Profile profile;
            try { profile = AiServices.Parse(key); }
            catch (AiServices.ConfigError ex) { invalid++; reason = ex.Message; continue; }
            var identity = Identity(key);
            if (!byKey.TryGetValue(identity, out int index))
            {
                index = entries.Count;
                byKey.Add(identity,index);
                if (firstNew < 0) firstNew = index;
                entries.Add(new Entry { Source = source, Key = key, Label = Label(key,profile.Protocol,index+1) });
            }
            else duplicates++;
            if (selected < 0) selected = index;
        }
        if (selected < 0 && placeholder)
            throw new AiServices.ConfigError(UiText.Get("Провайдер вернул служебную запись вместо серверов. Проверьте срок подписки и лимит устройств."));
        if (selected < 0) throw new AiServices.ConfigError(feed == null ? reason :
            UiText.Get("Нет подходящих профилей VLESS, Trojan или SS. Прежние серверы сохранены."));
        int added = feed == null ? entries.Count - _data.Records.Length : entries.Count;
        var nextFeeds = Feeds;
        if (feed != null)
        {
            var keep = Entries.Where(e => e.Source != source).ToList();
            int start = Array.FindIndex(_data.Records,e=>e.Source==source);
            if (start < 0) start = keep.Count;
            int match = -1;
            if (prior?.Source == source)
            {
                match = byKey.GetValueOrDefault(Identity(prior.Key), -1);
                if (match < 0) match = entries.FindIndex(e => e.Label == prior.Label);
                if (automatic && match < 0)
                    throw new AiServices.ConfigError(UiText.Get("Выбранный сервер исчез из подписки. Обновите её вручную."));
            }
            keep.InsertRange(start,entries);
            entries = keep;
            firstNew = preserveSelection && prior != null && prior.Source != source
                ? entries.IndexOf(prior) : start + Math.Max(0,match);
            nextFeeds = Feeds.Where(f=>f.Id!=source).Append(feed).ToArray();
        }
        if (entries.Count > 256) throw new AiServices.ConfigError(UiText.Get("Максимум 256 сохранённых профилей."));
        int nextIndex = firstNew >= 0 ? firstNew : selected;
        if (feed != null || added != 0 || nextIndex != Selected)
            Commit(new(entries.ToArray(),nextIndex,nextFeeds));
        return (added, duplicates, invalid);
    }

    public void Select(int index)
    {
        if (index < 0 || index >= Entries.Count) throw new ArgumentOutOfRangeException(nameof(index));
        if (index != Selected) Commit(_data with { Index = index });
    }

    public void Remove(int index)
    {
        var entries = _data.Records.ToList();
        int source = entries[index].Source;
        entries.RemoveAt(index);
        int next = Selected < 0 || index == Selected ? entries.FindIndex(e => e.Source == source) : entries.IndexOf(Entries[Selected]);
        Commit(new(entries.ToArray(), next >= 0 ? next : Math.Min(index, entries.Count - 1),
            Feeds.Where(f=>entries.Any(e=>e.Source==f.Id)).ToArray()));
    }

    public void RemoveFeed(int id)
    {
        if (id <= 0 || FindFeed(id) == null) throw new InvalidOperationException();
        var keep = Entries.Where(e => e.Source != id).ToArray();
        int selected = Selected < 0 ? -1 : Array.IndexOf(keep, Entries[Selected]);
        Commit(new(keep, selected >= 0 ? selected : Math.Min(Selected, keep.Length - 1),
            Feeds.Where(f => f.Id != id).ToArray()));
    }
}
