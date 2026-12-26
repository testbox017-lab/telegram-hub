using Hub;
using Hub.Dedup;
using TL;
using Chat = Hub.Dedup.Chat;

namespace Hub.Tests.Dedup;

/// <summary>Поддельный Telegram: сообщения в памяти, удаление и пересылка работают по-настоящему, random_id дважды не принимается.</summary>
public sealed class FakeTelegram : ITelegram
{
    public Dictionary<long, List<MessageBase>> Histories = [];
    public Dictionary<long, Chat> Known = [];
    public List<int[]> Deleted = [], Forwarded = [];
    public List<string> ToSelf = [];
    public HashSet<int> NoForward = [];
    public int HistoryCalls, ByIdCalls, Reconnects;
    /// <summary>Вызываются перед ответом; могут бросить ошибку или изменить группу.</summary>
    public Action<int>? OnHistory;
    public Action<int[]>? OnDelete, AfterDelete, OnForward;
    /// <summary>Чтение «Избранного».</summary>
    public Action? OnSelf;
    /// <summary>Сколько удалено, по словам Telegram; null — сколько на самом деле.</summary>
    public int? DeleteAnswer;
    private readonly HashSet<long> _randomIds = [];
    private int _next = 100_000;

    public static RpcException Error(string message, int code = 400, int x = -1) => new(code, message, x);
    public Task Reconnect() { Reconnects++; return Task.CompletedTask; }

    public List<MessageBase> Of(InputPeer p)
    {
        var id = p is InputPeerSelf ? 0 : p.ID;
        if (!Histories.TryGetValue(id, out var list)) Histories[id] = list = [];
        return list;
    }

    public Task<MessageBase[]> History(InputPeer peer, int offsetId, int addOffset, int limit)
    {
        OnHistory?.Invoke(++HistoryCalls);
        if (peer is InputPeerSelf) OnSelf?.Invoke();
        // Как в Telegram: список от новых к старым, место — первый с id меньше offsetId, затем сдвиг
        var desc = Of(peer).OrderByDescending(m => m.ID).ToList();
        var at = offsetId > 0 ? desc.FindIndex(m => m.ID < offsetId) : 0;
        if (at < 0) at = desc.Count;
        var (from, n) = (at + addOffset, limit);
        if (from < 0) { n += from; from = 0; }
        return Task.FromResult(desc.Skip(from).Take(Math.Max(0, n)).ToArray());
    }

    public Task<MessageBase[]> ById(InputPeer peer, int[] ids)
    {
        ByIdCalls++;
        return Task.FromResult(ids.Select(i => Of(peer).FirstOrDefault(m => m.ID == i) ?? new MessageEmpty { id = i }).ToArray());
    }

    public Task<int> Delete(InputPeer peer, int[] ids)
    {
        OnDelete?.Invoke(ids);
        Deleted.Add(ids);
        var n = Of(peer).RemoveAll(m => ids.Contains(m.ID));
        AfterDelete?.Invoke(ids);
        return Task.FromResult(DeleteAnswer ?? n);
    }

    public Task<Dictionary<long, int>> Forward(InputPeer from, int[] ids, long[] randomIds, InputPeer to, bool dropAuthor)
    {
        OnForward?.Invoke(ids);
        if (randomIds.Any(r => !_randomIds.Add(r))) throw Error("RANDOM_ID_DUPLICATE", 500);
        Forwarded.Add(ids);
        var o = new Dictionary<long, int>();
        for (var i = 0; i < ids.Length; i++)
        {
            if (NoForward.Contains(ids[i]) || Of(from).FirstOrDefault(m => m.ID == ids[i]) is not Message m) continue;
            var copy = Make.Msg(o[randomIds[i]] = ++_next, m.message, m.media, m.grouped_id);
            Of(to).Add(copy);
        }
        return Task.FromResult(o);
    }

    public Task SendToSelf(string text, long randomId) { ToSelf.Add(text); return Task.CompletedTask; }
    public Task<Chat?> Open(InputPeer peer) => Task.FromResult(Known.GetValueOrDefault(peer.ID));
    public int Resolves;
    public Task<long?> ResolveId(string username) { Resolves++; return Task.FromResult<long?>(username == "author" ? 42 : null); }
    public Task<Chat?> CreateChannel(string title, string about) { var c = new Chat(900, ChatKind.Channel, title, 1); Known[900] = c; return Task.FromResult<Chat?>(c); }
    public Task<ChatList> LoadChats(IRequests via) => Task.FromResult(new ChatList { Chats = [.. Known.Values.Select(c => new SavedChat(c.Id, c.Title, c.KindName, c.RawId, c.AccessHash))] });
    public Func<int, byte[]?>? OnThumb;
    public int Thumbs;
    public Task<byte[]?> Thumb(Message message) { Thumbs++; return Task.FromResult(OnThumb?.Invoke(message.id)); }
}

public static class Make
{
    public static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    public static MessageMedia Photo(long id, int size = 5000, int w = 640, int h = 480) => new MessageMediaPhoto
    {
        flags = MessageMediaPhoto.Flags.has_photo, photo = new Photo { id = id, file_reference = [1], sizes = [new PhotoSize { type = "y", w = w, h = h, size = size }] },
    };

    public static MessageMedia Video(long id, long size = 10_000_000, double duration = 10, string? name = null) => new MessageMediaDocument
    {
        flags = MessageMediaDocument.Flags.has_document,
        document = new Document
        {
            id = id, file_reference = [1], mime_type = "video/mp4", size = size,
            attributes = [new DocumentAttributeVideo { w = 640, h = 480, duration = duration }, .. name == null ? (DocumentAttribute[])[] : [new DocumentAttributeFilename { file_name = name }]],
        },
    };

    public static Message Msg(int id, string text = "", MessageMedia? media = null, long album = 0) =>
        new() { id = id, message = text, media = media, grouped_id = album, date = T0.AddMinutes(id), peer_id = new PeerChannel { channel_id = 1 } };

    public static Message Pinned(this Message m) { m.flags |= Message.Flags.pinned; return m; }
    public static Message By(this Message m, long user) { m.from_id = new PeerUser { user_id = user }; return m; }
    public static Message Replied(this Message m) { m.replies = new MessageReplies { replies = 1 }; return m; }
}

public sealed class Output : IOutput
{
    public List<string> Lines = [];
    public List<string> Notes = [];
    public int Awake;
    public void Say(string text) { lock (Lines) Lines.Add(text); }
    public void Progress(double? fraction, string note) { if (fraction is { } f) Assert.InRange(f, 0, 1); lock (Notes) Notes.Add(note); }
    public void KeepAwake(bool on) => Awake += on ? 1 : -1;
    public string All => string.Join("\n", Lines);
}

/// <summary>Файлы — во временной папке, паузы — мгновенные.</summary>
public abstract class EngineTest : IDisposable
{
    protected static readonly Chat Group = new(1, ChatKind.Supergroup, "Группа", 1), Other = new(2, ChatKind.Channel, "Источник", 1), Trash = new(3, ChatKind.Channel, "Корзина", 1);
    protected readonly string Dir = Directory.CreateTempSubdirectory("dedup").FullName;
    protected readonly FakeTelegram Tg = new();
    protected readonly Output Out = new();
    protected Settings Cfg = new() { Types = [.. Kinds.All] };
    protected static readonly CancellationToken None = CancellationToken.None;
    protected readonly List<Question> Asked = [];
    protected Func<int, bool> Answer = _ => true;
    /// <summary>Вызывается на каждой паузе: в тестах наблюдения здесь приходят новые сообщения.</summary>
    protected Action? OnPause;

    protected EngineTest() { foreach (var c in (Chat[])[Group, Other, Trash]) Tg.Known[c.RawId] = c; }

    protected Engine New() => new(Tg, Cfg, Dir, Out, _ => { }, () => { })
    {
        Random = new(1),
        Delay = (t, ct) => { ct.ThrowIfCancellationRequested(); OnPause?.Invoke(); ct.ThrowIfCancellationRequested(); return Task.CompletedTask; },
    };

    protected Task<bool> Ask(Question q) { Asked.Add(q); return Task.FromResult(Answer(Asked.Count)); }
    protected List<MessageBase> In(Chat c) => Tg.Of(c.Peer);
    protected void Put(Chat c, params IEnumerable<MessageBase> m) => In(c).AddRange(m);
    protected int[] Ids(Chat c) => [.. In(c).Select(m => m.ID).Order()];
    protected string PathOf(string name) => Path.Combine(Dir, name);
    protected List<string> Column(string file, string column) => Table.Load(PathOf(file)) is { } t ? [.. t.Rows.Select(r => t.Get(r, column))] : [];
    public void Dispose() => Directory.Delete(Dir, true);
}
