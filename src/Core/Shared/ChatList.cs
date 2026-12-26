using System.Text.Json;
using System.Text.Json.Serialization;
using TL;
using F = Hub.Forwarding.Chat;

namespace Hub;

/// <summary>Чат из сохранённого списка (chats_cache.json, формат версии на Python).</summary>
public sealed record SavedChat(
    [property: JsonPropertyName("id")] long Id, [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("kind")] string Kind, [property: JsonPropertyName("raw_id")] long RawId,
    [property: JsonPropertyName("access_hash")] long? AccessHash)
{
    [JsonIgnore]
    public InputPeer Peer => Kind == "бот" ? new InputPeerUser(RawId, AccessHash ?? 0)
        : AccessHash is { } h ? new InputPeerChannel(RawId, h) : new InputPeerChat(RawId);
    [JsonIgnore] public bool IsBot => Kind == "бот";
}

/// <param name="Unread">папка показывает только чаты с непрочитанным: её состав меняется сам собой</param>
public sealed record SavedFolder([property: JsonPropertyName("title")] string Title, [property: JsonPropertyName("chats")] List<long> Chats,
    [property: JsonPropertyName("unread")] bool Unread = false);

/// <summary>Список групп, каналов, ботов и папок. Загружать его из Telegram долго, поэтому он хранится в файле.</summary>
public sealed class ChatList
{
    private const int FormatVersion = 2;
    [JsonPropertyName("version")] public int Version { get; set; } = FormatVersion;
    [JsonPropertyName("saved")] public DateTime Saved { get; set; }
    [JsonPropertyName("chats")] public List<SavedChat> Chats { get; set; } = [];
    [JsonPropertyName("folders")] public List<SavedFolder> Folders { get; set; } = [];

    public SavedChat? ById(long id) => Chats.FirstOrDefault(c => c.Id == id);

    public List<SavedChat> InFolder(string title)
    {
        var index = Chats.DistinctBy(c => c.Id).ToDictionary(c => c.Id);
        return [.. (Folders.FirstOrDefault(f => f.Title == title)?.Chats ?? []).Where(index.ContainsKey).Select(i => index[i])];
    }

    /// <summary>Чаты в сохранённом порядке; пустой список id — все чаты папки.</summary>
    public static List<SavedChat> Order(List<SavedChat> chats, IReadOnlyCollection<long> ids) =>
        ids.Count == 0 ? [.. chats] : [.. ids.Select(i => chats.FirstOrDefault(c => c.Id == i)).OfType<SavedChat>()];

    public static ChatList? Load(string path)
    {
        try
        {
            var l = JsonSerializer.Deserialize<ChatList>(Files.Read(path) ?? "null");
            return l?.Version == FormatVersion ? l : null;
        }
        catch (JsonException) { return null; }   // загрузится из Telegram заново
    }

    public void Save(string path) => Files.WriteAtomic(path, JsonSerializer.Serialize(this, AppSettings.Json));

    public static ChatList Build(IEnumerable<(Dialog Dialog, IPeerInfo? Info)> dialogs, IEnumerable<DialogFilterBase?> filters)
    {
        var known = new List<(Dialog D, IPeerInfo I, SavedChat C)>();
        foreach (var (d, info) in dialogs)
            if (Row(info) is { } c && known.All(k => k.C.Id != c.Id)) known.Add((d, info!, c));
        var list = new ChatList { Saved = DateTime.Now, Chats = [.. known.Select(k => k.C)] };
        // «Все чаты» библиотека отдаёт как null: это не папка
        foreach (var f in filters.OfType<DialogFilterBase>().Where(f => f.Title != null))
        {
            var pinned = (f.PinnedPeers ?? []).Select(F.FullId).ToList();
            var include = (f.IncludePeers ?? []).Select(F.FullId).ToHashSet();
            var exclude = ((f as DialogFilter)?.exclude_peers ?? []).Select(F.FullId).ToHashSet();
            var ids = known.Where(k => pinned.Contains(k.C.Id) || include.Contains(k.C.Id)   // «всегда показывать» сильнее исключений
                                       || !exclude.Contains(k.C.Id) && f is DialogFilter df && Matches(df, k.D, k.I))
                .Select(k => k.C.Id).OrderBy(id => pinned.IndexOf(id) is >= 0 and var i ? i : int.MaxValue).ToList();
            list.Folders.Add(new(FolderTitle(f), ids,
                (f as DialogFilter)?.flags.HasFlag(DialogFilter.Flags.exclude_read) == true));
        }
        return list;
    }

    public static string FolderTitle(DialogFilterBase f) => string.IsNullOrEmpty(f.Emoticon) ? f.Title.text : $"{f.Emoticon} {f.Title.text}";

    /// <summary>Тот же список, где в папку добавлены чаты. Прежний не меняется: его может читать идущая пересылка.</summary>
    public ChatList WithInFolder(string title, List<long> ids)
    {
        var folders = Folders.Select(f => f.Title == title ? f with { Chats = [.. f.Chats.Union(ids)] } : f).ToList();
        if (folders.All(f => f.Title != title)) folders.Add(new(title, ids));
        return new() { Saved = Saved, Chats = Chats, Folders = folders };
    }

    internal static SavedChat? Row(IPeerInfo? info) => info switch
    {
        Channel c => new(F.FullId(Hub.Forwarding.ChatKind.Channel, c.id), c.title, c.flags.HasFlag(Channel.Flags.broadcast) ? "канал" : "группа", c.id, c.access_hash),
        TL.Chat c when !c.flags.HasFlag(TL.Chat.Flags.deactivated) => new(-c.id, c.title, "группа", c.id, null),
        User { IsBot: true } u => new(u.id, F.UserName(u) + (u.MainUsername is { } n ? $" (@{n})" : ""), "бот", u.id, u.access_hash),
        _ => null,
    };

    /// <summary>Входит ли чат в папку по её общим правилам — так же, как решает сам Telegram.</summary>
    private static bool Matches(DialogFilter f, Dialog d, IPeerInfo info)
    {
        var kind = info is Channel c && c.flags.HasFlag(Channel.Flags.broadcast) ? DialogFilter.Flags.broadcasts
            : info is User ? DialogFilter.Flags.bots : DialogFilter.Flags.groups;
        if (!f.flags.HasFlag(kind)) return false;
        if (f.flags.HasFlag(DialogFilter.Flags.exclude_archived) && d.folder_id == 1) return false;
        if (f.flags.HasFlag(DialogFilter.Flags.exclude_read) && d.unread_count == 0 && !d.flags.HasFlag(Dialog.Flags.unread_mark)) return false;
        return !(f.flags.HasFlag(DialogFilter.Flags.exclude_muted) && d.notify_settings?.mute_until > DateTime.UtcNow);
    }
}

/// <summary>Список чатов, общий для обеих вкладок.</summary>
public sealed class ChatBook(string path)
{
    public ChatList? List { get => field ??= ChatList.Load(path); private set; }

    /// <summary>Id выбранных чатов: они остаются в списке, даже если среди ваших чатов их нет (открыты по ссылке).</summary>
    public Func<IEnumerable<long>>? InUse { get; set; }

    /// <summary>Список заново загружен из Telegram.</summary>
    public void Replace(ChatList list)
    {
        if (List is { } old)
        {
            foreach (var id in InUse?.Invoke() ?? [])
                if (list.ById(id) == null && old.ById(id) is { } c) list.Chats.Add(c);
            // Прочитанный чат пропал бы из такой папки вместе с тем, что ещё не переслано
            foreach (var f in list.Folders.Where(f => f.Unread))
                f.Chats.AddRange((old.Folders.FirstOrDefault(o => o.Title == f.Title)?.Chats ?? []).Where(i => !f.Chats.Contains(i) && list.ById(i) != null).ToList());
        }
        Save(list);
    }

    /// <summary>Группа стала супергруппой: в списке и папках ставим новую на место прежней.</summary>
    public void Moved(long oldId, SavedChat now)
    {
        if (List is not { } l || l.ById(oldId) == null && l.ById(now.Id) != null) return;
        List<long> Swap(List<long> ids) => [.. ids.Select(i => i == oldId ? now.Id : i).Distinct()];
        Save(new() { Saved = l.Saved, Chats = [.. l.Chats.Select(c => c.Id == oldId ? now : c).Append(now).DistinctBy(c => c.Id)], Folders = [.. l.Folders.Select(f => f with { Chats = Swap(f.Chats) })] });
    }

    public void Save(ChatList list)
    {
        lock (this) list.Save(path);
        List = list;
    }
}
