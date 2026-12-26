using TL;
using F = Hub.Forwarding.Chat;

namespace Hub;

/// <summary>Пользователь закрыл окно входа.</summary>
public sealed class LoginCancelledException() : Exception("Вход отменён.");

/// <summary>Нужен вход в аккаунт, а спросить некого (запуск по расписанию).</summary>
public sealed class LoginRequiredException() : Exception("Вход в Telegram не выполнен.");

/// <summary>Вопрос при входе: phone_number, verification_code или password. Ответ null — отмена.
/// attempt больше 1 — прошлый ответ не подошёл.</summary>
public delegate string? LoginPrompt(string what, int attempt);

/// <summary>Настоящий Telegram через WTelegramClient.</summary>
public sealed class TelegramConnection(int apiId, string apiHash, string sessionPath) : Forwarding.ITelegram, Dedup.ITelegram, IAsyncDisposable
{
    private WTelegram.Client? _client, _connecting;
    private WTelegram.Client Client => _client ?? throw new IOException("нет подключения");

    public User? Me { get; private set; }

    public static void LogTo(Action<string> log) =>
        WTelegram.Helpers.Log = (level, text) => { if (level >= 4) log("WTelegram: " + text); };

    /// <summary>Подключение и вход. ask == null — не спрашивать: если входа ещё нет, LoginRequiredException.</summary>
    public async Task<User> Login(LoginPrompt? ask)
    {
        await Drop();
        CheckSession();
        var tries = new Dictionary<string, int>();
        var client = new WTelegram.Client(what =>
        {
            switch (what)
            {
                case "api_id": return $"{apiId}";
                case "api_hash": return apiHash;
                case "session_pathname": return sessionPath;
                case "user_id": return "-1";   // подойдёт тот аккаунт, в который уже вошли
                case "device_model": return "ПК";
                case "app_version": return typeof(TelegramConnection).Assembly.GetName().Version?.ToString(3);
                case "system_lang_code" or "lang_code": return "ru";
                case "phone_number" or "verification_code" or "password":
                    if (ask == null) throw new LoginRequiredException();
                    tries[what] = tries.GetValueOrDefault(what) + 1;
                    return ask(what, tries[what]) ?? throw new LoginCancelledException();
                case "first_name" or "last_name": throw new LoginCancelledException();   // новый аккаунт не заводим
                default: return null;
            }
        })
        {
            FloodRetryThreshold = 0,    // FLOOD_WAIT обрабатываем сами, с понятным сообщением
            MaxAutoReconnects = 1,      // обрыв — тоже: ждём сеть сколько угодно и подключаемся заново
            MaxCodePwdAttempts = 5,
        };
        _connecting = client;
        try
        {
            // false: сбой при проверке входа не должен выйти из аккаунта
            Me = await client.LoginUserIfNeeded(reloginOnFailedResume: false);
            if (_connecting != client) throw new IOException("подключение уже заменено новым");
            (_client, _connecting) = (client, null);
            return Me;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    /// <summary>Файл сессии зашифрован api_hash: с другим ключом он не читается. Это не обрыв сети, ждать бесполезно.</summary>
    private void CheckSession()
    {
        if (!File.Exists(sessionPath)) return;
        try { using var c = new WTelegram.Client(w => w switch { "api_id" => $"{apiId}", "api_hash" => apiHash, "session_pathname" => sessionPath, _ => null }); }
        catch (WTelegram.WTException e) { throw new BrokenFileException($"Файл входа {Path.GetFileName(sessionPath)} не подходит к этим api_id и api_hash: {e.Message}"); }
    }

    public async Task Reconnect() => await Login(null);

    private async Task Drop()
    {
        // Вместе с работающим закрываем и подключение, которое зависло на полпути: оно держит файл входа
        WTelegram.Client?[] old = [_client, _connecting];
        (_client, _connecting) = (null, null);
        foreach (var c in old)
        {
            try { if (c != null) await c.DisposeAsync(); }
            catch (Exception) { }   // соединение уже оборвано
        }
    }

    public async ValueTask DisposeAsync() => await Drop();

    public async Task<MessageBase[]> History(InputPeer peer, int offsetId, DateTime offsetDate, int addOffset, int limit) =>
        (await Client.Messages_GetHistory(peer, offsetId, offsetDate, addOffset, limit)).Messages;

    public async Task<int> Count(InputPeer peer) => (await Client.Messages_GetHistory(peer, limit: 1)).Count;

    public async Task<MessageBase[]> ById(InputPeer peer, int[] ids) =>
        (await Client.GetMessages(peer, [.. ids.Select(i => new InputMessageID { id = i })])).Messages;

    private static InputReplyTo? Reply(int? id) => id is { } i ? new InputReplyToMessage { reply_to_msg_id = i } : null;

    public Task<UpdatesBase> Forward(InputPeer from, int[] ids, long[] randomIds, InputPeer to, bool dropAuthor, int? replyTo) =>
        Client.Messages_ForwardMessages(from, ids, randomIds, to, drop_author: dropAuthor, reply_to: Reply(replyTo));

    public Task<UpdatesBase> SendText(InputPeer to, string text, MessageEntity[] entities, long randomId, int? replyTo, bool invertMedia) =>
        Client.Messages_SendMessage(to, text, randomId, reply_to: Reply(replyTo), entities: Entities(entities), invert_media: invertMedia);

    public Task<UpdatesBase> SendMedia(InputPeer to, InputMedia media, string text, MessageEntity[] entities, long randomId, int? replyTo, bool invertMedia) =>
        Client.Messages_SendMedia(to, media, text, randomId, reply_to: Reply(replyTo), entities: Entities(entities), invert_media: invertMedia);

    public Task<UpdatesBase> SendAlbum(InputPeer to, InputSingleMedia[] items, int? replyTo) =>
        Client.Messages_SendMultiMedia(to, items, reply_to: Reply(replyTo));

    private static MessageEntity[]? Entities(MessageEntity[] e) => e.Length == 0 ? null : e;

    public Task MarkRead(InputPeer peer, int maxId) => Client.ReadHistory(peer, maxId);

    private async Task<IPeerInfo?> Info(InputPeer peer) => peer switch
    {
        InputPeerChannel c => (await Client.Channels_GetChannels(new InputChannel(c.channel_id, c.access_hash))).chats.Values.FirstOrDefault(),
        InputPeerChat c => (await Client.Messages_GetChats(c.chat_id)).chats.Values.FirstOrDefault(),
        InputPeerUser u => (await Client.Users_GetUsers(new InputUser(u.user_id, u.access_hash))).FirstOrDefault() as User,
        _ => null,
    };

    async Task<Forwarding.Chat?> Forwarding.ITelegram.Open(InputPeer peer) => F.From(await Info(peer));
    async Task<Dedup.Chat?> Dedup.ITelegram.Open(InputPeer peer) => Dedup.Chat.From(await Info(peer));

    public async Task<Forwarding.Chat?> Resolve(string username) => F.From((await Client.Contacts_ResolveUsername(username)).UserOrChat);

    // ---------------------------------------------------------------- для дубликатов

    public Task<MessageBase[]> History(InputPeer peer, int offsetId, int addOffset, int limit) => History(peer, offsetId, default, addOffset, limit);

    public async Task<int> Delete(InputPeer peer, int[] ids) => (peer is InputPeerChannel c
        ? await Client.Channels_DeleteMessages(new InputChannel(c.channel_id, c.access_hash), ids)
        : await Client.Messages_DeleteMessages(ids, revoke: true)).pts_count;

    public async Task<Dictionary<long, int>> Forward(InputPeer from, int[] ids, long[] randomIds, InputPeer to, bool dropAuthor)
    {
        var r = await Client.Messages_ForwardMessages(from, ids, randomIds, to, silent: true, drop_author: dropAuthor);
        return r.UpdateList.OfType<UpdateMessageID>().DistinctBy(u => u.random_id).ToDictionary(u => u.random_id, u => u.id);
    }

    public Task SendToSelf(string text, long randomId) => Client.Messages_SendMessage(InputPeer.Self, text, randomId);

    public async Task<long?> ResolveId(string username)
    {
        try { return (await Client.Contacts_ResolveUsername(username)).peer is { } p ? F.FullId(p) : null; }
        catch (RpcException e) when (e.Message is "USERNAME_NOT_OCCUPIED" or "USERNAME_INVALID") { return null; }
    }

    public async Task<Dedup.Chat?> CreateChannel(string title, string about) =>
        Dedup.Chat.From((await Client.Channels_CreateChannel(title, about, broadcast: true)).Chats.Values.FirstOrDefault());

    // ---------------------------------------------------------------- общее

    public async Task<Dictionary<long, int>> TopMessages(InputPeer[] peers)
    {
        var r = await Client.Messages_GetPeerDialogs([.. peers.Select(p => new InputDialogPeer { peer = p })]);
        return r.dialogs.OfType<Dialog>().DistinctBy(d => F.FullId(d.peer)).ToDictionary(d => F.FullId(d.peer), d => d.top_message);
    }

    public async Task<ChatList> LoadChats(IRequests via) => (await LoadSubscriptions(via)).List;

    public async Task<Forwarding.LoadedSubscriptions> LoadSubscriptions(IRequests via)
    {
        var all = await AllDialogs((date, id, peer) => via.Call(() => Client.Messages_GetDialogs(date, id, peer, int.MaxValue)));
        var filters = await via.Call(() => Client.Messages_GetDialogFilters());
        var rows = all.dialogs.OfType<Dialog>().Select(d => (Dialog: d, Info: (IPeerInfo?)all.UserOrChat(d))).ToList();
        var last = all.messages.Where(m => m?.Peer != null).DistinctBy(m => (F.FullId(m.Peer), m.ID)).ToDictionary(m => (F.FullId(m.Peer), m.ID), m => m.Date);
        return new(ChatList.Build(rows, filters.filters),
            [.. rows.Select(r => Forwarding.Subscription.From(ChatList.Row(r.Info), r.Info, last.GetValueOrDefault((F.FullId(r.Dialog.peer), r.Dialog.top_message)))).OfType<Forwarding.Subscription>()], filters.filters);
    }

    public async Task<DateTime?> JoinedGroup(long chatId) =>
        (await Client.Messages_GetFullChat(chatId)).full_chat is ChatFull { participants: ChatParticipants all }
            ? all.participants.FirstOrDefault(p => p.UserId == Client.UserId) is ChatParticipant me ? me.date : null : null;

    public async Task<DialogFilterBase?[]> Filters() => (await Client.Messages_GetDialogFilters()).filters;
    public async Task SaveFilter(DialogFilterBase filter)
    {
        if (!await Client.Messages_UpdateDialogFilter(filter.ID, filter)) throw new Forwarding.FolderException("Telegram не сохранил папку. Попробуйте ещё раз.");
    }
    public Task<bool> Premium() => Task.FromResult(Me?.flags.HasFlag(User.Flags.premium) == true);

    /// <summary>Все диалоги по страницам. Готовый Messages_GetAllDialogs падает, если последнее сообщение чата удалено
    /// (у MessageEmpty нет чата) или о чате в странице нет сведений.</summary>
    public static async Task<Messages_Dialogs> AllDialogs(Func<DateTime, int, InputPeer?, Task<Messages_DialogsBase>> page)
    {
        var all = new Messages_Dialogs { chats = [], users = [], messages = [] };
        var dialogs = new Dictionary<long, DialogBase>();
        var messages = new List<MessageBase>();
        var pages = 0;
        for (var (date, id, peer) = (default(DateTime), 0, (InputPeer?)null); ; pages++)
        {
            var p = await page(date, id, peer);
            var fresh = Take(p);
            // Следующая страница — от последнего чата, у которого известны дата сообщения и адрес
            var next = p is not Messages_DialogsSlice || !fresh ? null : p.Dialogs!.Reverse()
                .Select(d => (Dialog: d, Info: all.UserOrChat(d), At: p.Messages.FirstOrDefault(m => m?.Peer != null && m.ID == d.TopMessage && F.FullId(m.Peer) == F.FullId(d.Peer))?.Date))
                .FirstOrDefault(x => x.Info != null && x.At is { } at && at != default).Dialog;
            if (next == null) break;
            date = p.Messages.First(m => m?.Peer != null && m.ID == next.TopMessage && F.FullId(m.Peer) == F.FullId(next.Peer)).Date;
            (id, peer) = (next.TopMessage, all.UserOrChat(next).ToInputPeer());
        }
        // Пока список грузился, в чат с дальней страницы могло прийти сообщение: он переехал наверх, и мы его не увидели
        if (pages > 0) Take(await page(default, 0, null));
        all.dialogs = [.. dialogs.Values];
        all.messages = [.. messages];
        return all;

        // true — на странице были новые чаты
        bool Take(Messages_DialogsBase p)
        {
            var (chats, users) = p switch { Messages_DialogsSlice s => (s.chats, s.users), Messages_Dialogs d => (d.chats, d.users), _ => ([], []) };
            if (p is not Messages_DialogsNotModified) messages.AddRange(p.Messages);
            foreach (var (k, v) in chats) all.chats[k] = v;
            foreach (var (k, v) in users) all.users[k] = v;
            var before = dialogs.Count;
            foreach (var d in p.Dialogs ?? []) dialogs.TryAdd(F.FullId(d.Peer), d);
            return dialogs.Count > before;
        }
    }

    public Task<long> SelfId() => Task.FromResult(Client.UserId);

    /// <summary>Файлы библиотека качает через отдельное подключение, а FloodRetryThreshold на него не переносит: оно молча ждало бы
    /// и повторяло запрос без конца, занимая очередь, даже когда картинка уже не нужна.</summary>
    private async Task FilesFrom(int dc) => (await Client.GetClientForDC(-dc)).FloodRetryThreshold = 0;

    public async Task<byte[]?> Thumb(Message m)
    {
        using var s = new MemoryStream();
        switch (m.media)
        {
            case MessageMediaPhoto { photo: Photo p }:
                var size = (p.sizes ?? []).Where(x => x is PhotoSize or PhotoSizeProgressive).MinBy(x => Math.Abs(Math.Max(x.Width, x.Height) - 320));
                if (size == null) return null;
                await FilesFrom(p.dc_id);
                await Client.DownloadFileAsync(p, s, size);
                break;
            case MessageMediaDocument { document: Document d }:
                var thumb = (d.thumbs ?? []).Where(x => x is PhotoSize or PhotoSizeProgressive).MinBy(x => Math.Abs(Math.Max(x.Width, x.Height) - 320));
                if (thumb == null) return null;
                await FilesFrom(d.dc_id);
                await Client.DownloadFileAsync(d, s, thumb);
                break;
            default: return null;
        }
        return s.Length > 0 ? s.ToArray() : null;
    }
}
