using TL;

namespace Hub.Forwarding;

/// <summary>Канал или группа, где состоит пользователь.</summary>
/// <param name="Since">когда вступил (UTC); null — узнать пока не удалось</param>
/// <param name="Mine">создал сам, а не подписался</param>
/// <param name="LastMessage">время последнего сообщения: вступление его тоже оставляет, поэтому вступить позже него нельзя</param>
public sealed record Subscription(SavedChat Chat, DateTime? Since, bool Mine, DateTime LastMessage = default)
{
    /// <summary>null — не канал и не группа, или пользователь там уже не состоит.</summary>
    public static Subscription? From(SavedChat? chat, IPeerInfo? info, DateTime lastMessage) => (chat, info) switch
    {
        (null, _) => null,
        // Участнику Telegram отдаёт здесь дату вступления, а не создания
        (_, Channel c) when !c.flags.HasFlag(Channel.Flags.left) => new(chat, c.date, c.flags.HasFlag(Channel.Flags.creator), lastMessage),
        // У обычной группы это дата создания: когда вступили, видно только в списке участников
        (_, TL.Chat c) when !c.flags.HasFlag(TL.Chat.Flags.left) => c.flags.HasFlag(TL.Chat.Flags.creator) ? new(chat, c.date, true, lastMessage) : new(chat, null, false, lastMessage),
        _ => null,
    };
}

/// <summary>Папка Telegram и чаты, добавленные в неё явно.</summary>
public sealed record FolderInfo(int Id, string Title, HashSet<long> Chats)
{
    /// <summary>Чаты, которые попали в папку сами, по её правилам: например, «все каналы».</summary>
    public HashSet<long> ByRule { get; init; } = [];
    public bool Has(long chat) => Chats.Contains(chat) || ByRule.Contains(chat);

    public static List<FolderInfo> From(IEnumerable<DialogFilterBase?> filters) =>
        [.. Engine.Real(filters).Select(f => new FolderInfo(f.ID, ChatList.FolderTitle(f), [.. Engine.Inside(f)]))];

    /// <summary>То же вместе с чатами, попавшими по правилам. Папки «только непрочитанные» не в счёт: их состав меняется сам.</summary>
    /// <param name="built">папки из того же ответа Telegram, в том же порядке</param>
    public static List<FolderInfo> From(IEnumerable<DialogFilterBase?> filters, List<SavedFolder> built) =>
        [.. From(filters).Select((f, i) => i < built.Count && built[i].Title == f.Title && !built[i].Unread ? f with { ByRule = [.. built[i].Chats.Except(f.Chats)] } : f)];
}

/// <summary>Ответ Telegram: список чатов, подписки и папки, всё за одну загрузку.</summary>
public sealed record LoadedSubscriptions(ChatList List, List<Subscription> Subscriptions, DialogFilterBase?[] Filters);

/// <param name="Unknown">сколько недавно активных групп, где дату вступления узнать нельзя</param>
public sealed record SubscriptionList(List<Subscription> Items, List<FolderInfo> Folders, int Unknown)
{
    public const int MaxDays = 30;

    /// <summary>Поиск по названию среди всех, за любое время. Отмеченные остаются на виду, вверху, даже если под новый запрос не подходят.</summary>
    /// <param name="max">сколько найденных показать: длинный список тормозит окно</param>
    public (List<Subscription> Rows, int Found) Find(string text, IReadOnlySet<long> ticked, int max)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var found = Items.Where(s => words.All(w => s.Chat.Name.Contains(w, StringComparison.CurrentCultureIgnoreCase))).ToList();
        var top = Items.Where(s => ticked.Contains(s.Chat.Id)).ToList();
        return ([.. top.OrderBy(s => s.Chat.Name, StringComparer.CurrentCultureIgnoreCase),
            .. found.Where(s => !ticked.Contains(s.Chat.Id)).OrderBy(s => s.Chat.Name, StringComparer.CurrentCultureIgnoreCase).Take(max)], found.Count);
    }

    /// <summary>Названия папок, где виден этот чат.</summary>
    public List<string> FoldersOf(long chat) => [.. Folders.Where(f => f.Has(chat)).Select(f => f.Title)];

    /// <summary>Папка изменилась или появилась новая.</summary>
    public SubscriptionList With(FolderInfo now) => this with
    {
        Folders = Folders.Any(f => f.Id == now.Id) ? [.. Folders.Select(f => f.Id == now.Id ? now with { ByRule = f.ByRule } : f)] : [.. Folders, now],
    };

    /// <summary>Вступления за последние дни по часам компьютера, новые сверху. 1 — только сегодня.</summary>
    public List<Subscription> Recent(int days, DateTime today) =>
        [.. Items.Where(s => s.Since is { } at && at.ToLocalTime() >= today.Date.AddDays(1 - days)).OrderByDescending(s => s.Since)];
}

/// <summary>Добавить в папку нельзя: причина понятна человеку.</summary>
public sealed class FolderException(string reason) : Exception(reason);

public sealed record FolderResult(FolderInfo Folder, int Added, int Missing);

/// <summary>«Мои подписки»: кто и когда добавился, и раскладка по папкам Telegram.</summary>
public sealed partial class Engine
{
    public const int TitleLimit = 12;   // столько знаков в названии папки допускает Telegram

    /// <summary>«Все чаты» библиотека отдаёт как null: это не папка.</summary>
    internal static IEnumerable<DialogFilterBase> Real(IEnumerable<DialogFilterBase?> filters) => filters.OfType<DialogFilterBase>().Where(f => f.Title != null);
    internal static IEnumerable<long> Inside(DialogFilterBase f) => (f.PinnedPeers ?? []).Concat(f.IncludePeers ?? []).Select(Chat.FullId);

    public async Task<SubscriptionList> Subscriptions(CancellationToken ct)
    {
        _out.Status("Загружаю из Telegram ваши каналы и группы…");
        var loaded = await Repeat(() => _tg.LoadSubscriptions().WaitAsync(TimeSpan.FromMinutes(10), ct), 2, ct);
        var folders = FolderInfo.From(loaded.Filters, loaded.List.Folders);   // до Replace: он дописывает в папки прежние чаты
        Book.Replace(loaded.List);
        var items = loaded.Subscriptions;
        var from = DateTime.UtcNow.AddDays(-SubscriptionList.MaxDays - 1);
        var ask = Enumerable.Range(0, items.Count).Where(i => items[i].Since == null && items[i].LastMessage >= from).ToList();
        var unknown = 0;
        for (var n = 0; n < ask.Count; n++)
        {
            _out.Status($"Узнаю, когда вы вступили в обычные группы: {n + 1} из {ask.Count}…");
            var s = items[ask[n]];
            DateTime? at = null;
            try { at = await Call(() => _tg.JoinedGroup(s.Chat.RawId), ct); }
            catch (RpcException e) when (!Errors.NeedsLogin(e)) { _log($"Дата вступления неизвестна: {e.Message}"); }
            if (at == null) unknown++;
            else items[ask[n]] = s with { Since = at };
        }
        return new(items, folders, unknown);
    }

    /// <summary>Добавляет чаты в папку Telegram. Остальное содержимое и правила папки не меняются.</summary>
    /// <param name="folder">id папки; null — создать новую с названием title</param>
    public async Task<FolderResult> AddToFolder(int? folder, string title, IReadOnlyList<SavedChat> chats, CancellationToken ct)
    {
        _out.Status("Добавляю в папку…");
        // Папку могли изменить с телефона, пока окно было открыто: берём её нынешнее содержимое
        var filters = Real(await Call(_tg.Filters, ct)).ToList();
        var premium = await _tg.Premium();
        DialogFilterBase f;
        if (folder is { } id) f = filters.FirstOrDefault(x => x.ID == id) ?? throw new FolderException($"Папки «{title}» в Telegram больше нет. Нажмите «Обновить».");
        else
        {
            title = title.Trim();
            if (title == "") throw new FolderException("Введите название новой папки.");
            if (title.Length > TitleLimit) throw new FolderException($"Название папки длиннее {TitleLimit} знаков, Telegram такое не примет.");
            if (filters.Any(x => string.Equals(x.Title.text, title, StringComparison.CurrentCultureIgnoreCase))) throw new FolderException($"Папка «{title}» уже есть. Выберите её в списке.");
            if (filters.Count >= (premium ? 20 : 10)) throw new FolderException($"Папок уже {filters.Count}, больше Telegram создать не даст.");
            f = new DialogFilter
            {
                id = Enumerable.Range(2, 254).First(n => filters.All(x => x.ID != n)),
                title = new() { text = title, entities = [] }, pinned_peers = [], include_peers = [], exclude_peers = [],
            };
        }
        var inside = Inside(f).ToHashSet();
        var add = chats.DistinctBy(c => c.Id).Where(c => !inside.Contains(c.Id)).ToList();
        var limit = premium ? 200 : 100;
        if (inside.Count + add.Count > limit)
            throw new FolderException($"В папке может быть не больше {limit} чатов. Сейчас в ней {inside.Count}, поместится ещё {Math.Max(0, limit - inside.Count)}, а отмечено {add.Count}.");
        if (add.Count > 0)
        {
            InputPeer[] include = [.. f switch { DialogFilter d => d.include_peers, DialogFilterChatlist l => l.include_peers, _ => throw new FolderException("Эту папку Telegram менять не даёт.") } ?? [], .. add.Select(c => c.Peer)];
            var ids = add.Select(c => c.Id).ToHashSet();
            if (f is DialogFilter filter) (filter.include_peers, filter.exclude_peers) = (include, [.. (filter.exclude_peers ?? []).Where(p => !ids.Contains(Chat.FullId(p)))]);
            else ((DialogFilterChatlist)f).include_peers = include;
            // Папка записывается целиком, поэтому повтор после обрыва ничего не удвоит
            await Call(async () => { await _tg.SaveFilter(f); return true; }, ct);
        }
        // Верим не ответу «принято», а тому, что в папке на самом деле
        var now = FolderInfo.From(await Call(_tg.Filters, ct)).FirstOrDefault(x => x.Id == f.ID) ?? throw new FolderException("Telegram не сохранил папку. Попробуйте ещё раз.");
        var missing = add.Count(c => !now.Chats.Contains(c.Id));
        if (Book.List is { } list) Book.Save(list.WithInFolder(now.Title, [.. add.Select(c => c.Id).Where(now.Chats.Contains)]));
        Say($"В папку «{now.Title}» добавлено каналов и групп: {add.Count - missing}." + (missing > 0 ? $" Не добавилось: {missing}." : ""));
        return new(now, add.Count - missing, missing);
    }
}
