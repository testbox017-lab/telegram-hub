using TL;

namespace Hub.Dedup;

/// <summary>Сообщение в окне просмотра.</summary>
public sealed class ReviewItem(int id, string link, string info, string note, bool locked, List<string> row)
{
    public int Id => id;
    public string Link => link;
    public string Info => info;
    /// <summary>Почему программа сама его не отметила.</summary>
    public string Note => note;
    /// <summary>Оригинал: его удалить нельзя.</summary>
    public bool Locked => locked;
    /// <summary>Новая отметка человека забывает прежнее обещание сохранить текст: его дают только <see cref="Review.MarkTextSafe"/> и <see cref="Review.MarkLinkSafe"/>.</summary>
    public bool Delete { get; set { field = value; (TextIn, NoLinks) = (0, false); } }
    /// <summary>Сообщение, у которого останется такая же подпись. Перед удалением оно сверяется; 0 — отмечено без этого условия.</summary>
    internal int TextIn { get; set; }
    /// <summary>Подписи сравнивались без ссылок и @имён.</summary>
    internal bool NoLinks { get; set; }
    /// <summary>Защищено настройками «Что не удалять»: отметить нельзя, программа его всё равно пропустит.</summary>
    public bool Guarded { get; init; }
    /// <summary>Дубль отличается только подписью: его отмечают кнопки «со своей подписью».
    /// Оставленное человеком сюда не входит, часть альбома — только если повторился весь альбом: иначе в нём осталась бы дыра.</summary>
    public bool OwnCaption { get; init; }
    /// <summary>Альбом, который можно отметить только целиком, и сколько в нём сообщений.</summary>
    public (long Id, int Count) Album { get; init; }
    /// <summary>Дубль из альбома, который повторился не целиком: после удаления от альбома останутся остальные сообщения.</summary>
    public bool AlbumPart { get; init; }
    /// <summary>Человек раньше решил оставить: кнопки такое не отмечают.</summary>
    public bool Kept { get; init; }
    internal List<string> Row => row;
    internal bool Auto { get; init; }
}

/// <summary>Что пришло для окна просмотра: крошечное превью (картинка получше ещё будет), окончательная картинка или сообщения уже нет.</summary>
public enum Picture { Small, Full, Gone }

public sealed class ReviewGroup(string title, List<ReviewItem> items)
{
    public string Title => title;
    public List<ReviewItem> Items => items;
    /// <summary>Группу показывали на экране. Отметки программы у непоказанных похожих фото не считаются решением человека.</summary>
    public bool Seen { get; set; }
}

/// <summary>Найденное с картинками: точные дубли по отчёту или похожие фото. Отметки сохраняются в тот же отчёт.</summary>
public sealed class Review(Chat chat, bool similar, Table table, List<ReviewGroup> groups, int hidden, List<ReviewItem> outside,
    IReadOnlyDictionary<int, List<int>> copies, IReadOnlyDictionary<int, string> captions, IReadOnlyDictionary<int, string> texts)
{
    private const int MaxTiles = 60;   // у одной ссылки или картинки бывают сотни копий
    private readonly HashSet<ReviewItem> _visible = [.. groups.SelectMany(g => similar ? g.Items : g.Items.Take(MaxTiles))];
    private readonly ILookup<long, ReviewItem> _albums = groups.SelectMany(g => g.Items).Concat(outside).Where(i => i.Album.Count > 0).ToLookup(i => i.Album.Id);

    public Chat Chat => chat;
    public bool Similar => similar;
    public List<ReviewGroup> Groups => groups;
    /// <summary>Сколько групп не поместилось.</summary>
    public int Hidden => hidden;
    internal Table Table => table;
    /// <summary>Отметки программы считаются, только если их видел человек.</summary>
    public int ToDelete => groups.Sum(g => g.Items.Count(i => i.Delete && (g.Seen || !i.Auto))) + outside.Count(i => i.Delete);
    /// <summary>Сколько из отмеченного в окне не видно: группа не поместилась или в ней слишком много копий.</summary>
    public int UnseenToDelete => All.Count(i => i.Delete && !_visible.Contains(i));
    /// <summary>Всё, у чего может измениться отметка: и то, чего в окне не видно.</summary>
    internal IEnumerable<ReviewItem> All => groups.SelectMany(g => g.Items).Concat(outside);

    /// <summary>Сообщения группы, которые видно в окне.</summary>
    public List<ReviewItem> Shown(ReviewGroup g) => [.. g.Items.Where(_visible.Contains)];

    /// <summary>Ещё не отмеченные дубли со своей подписью. Альбом берём целиком: он может лежать на двух страницах, а может и не поместиться в окно.</summary>
    public List<ReviewItem> Captions(IEnumerable<ReviewGroup> of) =>
        [.. of.SelectMany(Shown).Where(i => i.OwnCaption).SelectMany(i => i.Album.Count == 0 ? [i] : _albums[i.Album.Id]).Distinct().Where(i => !i.Delete)];

    /// <summary>Что можно убрать во всём отчёте, не потеряв ни одной подписи, и у кого останется текст.</summary>
    /// <param name="parts">false — отдельные сообщения и альбомы, повторившиеся целиком; true — повторившиеся части остальных альбомов</param>
    public IReadOnlyDictionary<int, int> TextSafe(bool parts)
    {
        return Match.TextSafe(copies, parts ? Free().Where(i => i.AlbumPart).Select(i => (int[])[i.Id]) : Whole(), Leaving(), captions);
    }

    /// <summary>То же, но подписи сравниваются без ссылок, @имён и пробелов. Только отдельные сообщения и альбомы, повторившиеся целиком.</summary>
    /// <param name="only">false — кроме ссылок есть и текст, и он останется у другой копии; true — подпись из одних ссылок, пропадут именно они</param>
    public IReadOnlyDictionary<int, int> LinkSafe(bool only) =>
        Match.TextSafe(copies, Whole().Where(u => u.Any(i => captions.GetValueOrDefault(i, "") != "" && texts.GetValueOrDefault(i) == "") == only), Leaving(), texts);

    /// <summary>Чьи подписи нужно прочитать, чтобы сравнить их без ссылок.</summary>
    internal List<int> UnknownTexts()
    {
        var own = Whole().SelectMany(u => u).ToHashSet();
        return [.. copies.Values.Where(c => c.Any(own.Contains)).SelectMany(c => c).Where(i => captions.GetValueOrDefault(i, "") != "" && !texts.ContainsKey(i)).Distinct().Order()];
    }

    private HashSet<int> Leaving() => [.. All.Where(i => i.Delete).Select(i => i.Id)];

    /// <summary>Что ещё можно отметить: без оставленного человеком и без тех, у кого остаётся текст уже отмеченных.</summary>
    private List<ReviewItem> Free()
    {
        var holders = All.Select(i => i.TextIn).ToHashSet();
        return [.. All.Where(i => !i.Locked && !i.Delete && !i.Kept && !holders.Contains(i.Id))];
    }

    /// <summary>Дубли со своей подписью: отдельные сообщения и целые альбомы.</summary>
    private List<int[]> Whole()
    {
        var free = Free();
        return [.. free.Where(i => i.OwnCaption && i.Album.Count == 0).Select(i => (int[])[i.Id]),
            .. free.Where(i => i.Album.Count > 0).GroupBy(i => i.Album.Id).Where(g => g.Count() == g.First().Album.Count).Select(g => g.Select(i => i.Id).ToArray())];
    }

    /// <summary>Отмечает всё из <see cref="TextSafe"/>, и то, чего в окне не видно.</summary>
    public void MarkTextSafe(bool parts) => Mark(TextSafe(parts), false);

    /// <summary>Отмечает всё из <see cref="LinkSafe"/>.</summary>
    public void MarkLinkSafe(bool only) => Mark(LinkSafe(only), true);

    private void Mark(IReadOnlyDictionary<int, int> safe, bool noLinks)
    {
        foreach (var i in All) if (safe.TryGetValue(i.Id, out var text)) (i.Delete, i.TextIn, i.NoLinks) = (true, text, noLinks);
    }

    /// <summary>Снимает отметку. Вместе с ней снимаются отметки у частей того же альбома, которых в окне не видно: иначе человек о них не узнает.</summary>
    public void Unmark(ReviewItem item)
    {
        item.Delete = false;
        if (item.Album.Count == 0) return;
        foreach (var i in _albums[item.Album.Id].Where(i => !_visible.Contains(i))) i.Delete = false;
    }
}

public sealed partial class Engine
{
    /// <summary>Столбец отчёта: у какого сообщения останется текст удаляемого.</summary>
    private const string TextCol = "Текст останется в";
    /// <summary>Столбец отчёта: подписи сравнивались без ссылок.</summary>
    private const string NoLinksCol = "Без учёта ссылок";

    /// <summary>Точные дубли последнего отчёта. null — отчёта нет.</summary>
    public Review? ReviewReport(Chat chat)
    {
        if (Report(chat.Id) is not { } t || t.Col("ID дубля") < 0) return null;
        var rows = t.Rows.Where(r => t.Id(r, "ID дубля") != 0 && !Table.IsDone(t.Get(r, "Удалить")));
        var all = rows.GroupBy(r => t.Id(r, "ID оригинала")).OrderBy(g => g.Any(r => Table.IsYes(t.Get(r, "Удалить"))) ? 0 : g.All(r => t.Get(r, "Подпись").StartsWith(Planned.Stays)) ? 2 : 1)
            .ThenBy(g => g.Key).ToList();   // сначала те, где есть что удалять, в конце те, где всё под защитой
        var fit = Cfg.MaxGroups > 0 ? Math.Min(Cfg.MaxGroups, all.Count) : all.Count;
        // Альбом повторился целиком, если каждое его сообщение — дубль чего-то вне альбома, а помешала только подпись
        var (gids, kept) = (Store.InAlbums(chat.Id), LoadKept(chat.Id));
        var why = all.SelectMany(g => g).DistinctBy(r => t.Id(r, "ID дубля")).ToDictionary(r => t.Id(r, "ID дубля"), r => (Why: t.Get(r, "Подпись"), Orig: t.Id(r, "ID оригинала")));
        var whole = gids.GroupBy(p => p.Value, p => p.Key).Where(g => g.All(i => why.TryGetValue(i, out var x) && !kept.Contains(i)
                && x.Why is "" or Planned.OwnCaption or Planned.PartOfAlbum && gids.GetValueOrDefault(x.Orig) != g.Key))
            .Where(g => g.Any(i => why[i].Why == Planned.OwnCaption)).ToDictionary(g => g.Key, g => g.Count());
        ReviewItem Dup(List<string> r)
        {
            var id = t.Id(r, "ID дубля");
            var (reason, gid) = (why[id].Why, gids.GetValueOrDefault(id));
            var (own, count) = (reason == Planned.OwnCaption, gid == 0 ? 0 : whole.GetValueOrDefault(gid));
            var part = count == 0 && (reason is Planned.PartOfAlbum or Planned.SameAlbum || own && gid != 0);
            var stays = kept.Contains(id);
            var note = count > 0 ? "альбом повторился целиком, но со своей подписью" : reason == Planned.KeptByUser ? reason
                : string.Join(", ", ((string[])[reason, own && part ? "часть альбома" : "", stays ? Planned.KeptByUser : ""]).Where(s => s != ""));
            return new(id, t.Get(r, "Ссылка на дубль"), Info(t, r), note, reason.StartsWith(Planned.Stays), r)
                { Guarded = reason.StartsWith(Planned.Stays), Delete = Table.IsYes(t.Get(r, "Удалить")), TextIn = t.Id(r, TextCol), NoLinks = Table.IsYes(t.Get(r, NoLinksCol)), OwnCaption = count > 0 || own && !part && !stays, Album = count > 0 ? (gid, count) : default, AlbumPart = part && !stays, Kept = stays };
        }
        var groups = all.Take(fit).Select(g => new ReviewGroup($"{t.Get(g.First(), "Тип")}, копий: {g.Count() + 1}",
        [
            new(g.Key, t.Get(g.First(), "Ссылка на оригинал"), "", "", true, []),
            .. g.Select(Dup),
        ])).ToList();
        // Не поместившиеся группы тоже нужны: в них уже отмеченное, части показанных альбомов и то, что убирается без потери текста
        var outside = all.Skip(fit).SelectMany(g => g).Select(Dup).Where(i => !i.Locked).ToList();
        var copies = all.ToDictionary(g => g.Key, g => g.Select(r => t.Id(r, "ID дубля")).Prepend(g.Key).ToList());
        var captions = Store.Captions(chat.Id, copies.Values.SelectMany(c => c));
        var known = Store.NoLinks(chat.Id);
        var texts = captions.Where(c => c.Value == "" || known.TryGetValue(c.Key, out var k) && k.Caption == c.Value).ToDictionary(c => c.Key, c => c.Value == "" ? "" : known[c.Key].Text);
        return new(chat, false, t, groups, all.Count - fit, outside, copies, captions, texts);
    }

    /// <summary>Похожие фото. null — их ещё не искали.</summary>
    public Review? ReviewSimilar(Chat chat)
    {
        if (LoadNewest(SimilarPath(chat.Id)) is not { } t || t.Col("ID сообщения") < 0) return null;
        var rows = t.Rows.Where(r => t.Id(r, "ID сообщения") != 0 && !Table.IsDone(t.Get(r, "Удалить")));
        // Поиск похожих сообщения не перечитывает: о защите знаем по прежним проверкам и удалениям
        var (guards, authors) = (Store.Guards(chat.Id), Cfg.ProtectAuthors.Select(a => long.TryParse(a, out var id) ? id : 0).Where(a => a != 0).ToHashSet());
        var groups = rows.GroupBy(r => t.Get(r, "Группа")).Where(g => g.Count() > 1).Select(g => new ReviewGroup($"Похожие фото, группа {g.Key}", [.. g.Select(r =>
        {
            var auto = t.Get(r, "Удалить").Trim() == Table.Auto;
            var id = t.Id(r, "ID сообщения");
            if (guards.TryGetValue(id, out var guard) && Protection(chat, guard, authors) is { Length: > 0 } why)
                return new ReviewItem(id, t.Get(r, "Ссылка"), Info(t, r), Planned.Stays + why, true, r) { Guarded = true };
            return new ReviewItem(id, t.Get(r, "Ссылка"), Info(t, r), auto ? "отметила программа" : "", false, r) { Delete = auto || Table.IsYes(t.Get(r, "Удалить")), Auto = auto };
        })])).ToList();
        return new(chat, true, t, groups, 0, [], new Dictionary<int, List<int>>(), new Dictionary<int, string>(), new Dictionary<int, string>());
    }

    private static string Info(Table t, List<string> r) => string.Join(", ", ((string[])[t.Get(r, "Дата"), t.Get(r, "Размер, МБ") is "" or "0,00" ? "" : t.Get(r, "Размер, МБ") + " МБ", t.Get(r, "Имя файла")]).Where(s => s != ""));

    /// <summary>Записывает отметки. Снятые запоминаются, и следующие проверки их уже не отметят.</summary>
    public void SaveReview(Review review)
    {
        var t = review.Table;
        var id = review.Chat.Id;
        if (review.Similar)
        {
            var seen = LoadIds(SeenName(id));
            foreach (var g in review.Groups.Where(g => g.Seen))
                foreach (var i in g.Items.Where(i => !i.Locked))
                {
                    t.Set(i.Row, "Удалить", i.Delete ? Table.Yes : "");
                    if (i.Delete) seen.Remove(i.Id); else seen.Add(i.Id);
                }
            t.Save(Say);
            SaveIds(SeenName(id), seen);
            return;
        }
        var kept = LoadKept(id);
        foreach (var i in review.All.Where(i => !i.Locked))
        {
            var was = Table.IsYes(t.Get(i.Row, "Удалить"));
            if (i.Delete) kept.Remove(i.Id);
            else if (was) kept.Add(i.Id);
            if (was != i.Delete) t.Set(i.Row, "Удалить", i.Delete ? Table.Yes : Table.No);
            if (t.Id(i.Row, TextCol) != i.TextIn) t.Set(i.Row, TextCol, i.TextIn == 0 ? "" : $"{i.TextIn}");
            if (Table.IsYes(t.Get(i.Row, NoLinksCol)) != i.NoLinks) t.Set(i.Row, NoLinksCol, i.NoLinks ? Table.Yes : "");
        }
        SaveKept(id, kept);   // сначала запрет, потом отчёт: при сбое между ними лишнее не удалится
        t.Save(Say);
    }

    private const int ThumbTries = 5;   // столько просьб подождать подряд, и картинки пока не просим

    /// <summary>Картинки для окна просмотра. Сначала крошечные превью, которые приходят вместе с сообщениями, потом картинки получше.
    /// show вызывается по мере загрузки, note получает, чего ждём (пусто — ничего).</summary>
    public async Task Thumbs(Chat chat, IReadOnlyList<int> ids, Action<int, byte[]?, Picture> show, Action<string> note, CancellationToken ct)
    {
        var messages = new List<Message>();
        foreach (var chunk in ids.Chunk(Page))
        {
            var got = (await Call(() => _tg.ById(chat.Peer, chunk), ct)).OfType<Message>().ToDictionary(m => m.id);
            foreach (var i in chunk)
                if (!got.TryGetValue(i, out var m)) show(i, null, Picture.Gone);
                else
                {
                    messages.Add(m);
                    if (Small(m) is { } small) show(i, small, Picture.Small);
                }
        }
        var refused = 0;
        for (var n = 0; n < messages.Count;)
        {
            ct.ThrowIfCancellationRequested();
            var m = messages[n];
            var (bytes, wait) = ((byte[]?)null, 0);
            try { (bytes, wait) = await Call(() => Thumb(m), ct); }
            catch (RpcException e) when (!Errors.NeedsLogin(e)) { _log($"Картинка {m.id}: {e.Message}"); }
            if (wait == 0)
            {
                refused = 0;
                show(m.id, bytes ?? Small(m), Picture.Full);
                n++;
                continue;
            }
            if (++refused >= ThumbTries)
            {
                foreach (var left in messages.Skip(n).Where(x => Small(x) == null)) show(left.id, null, Picture.Small);
                note("Telegram пока не отдаёт картинки. Подождите несколько минут и откройте эту страницу снова.");
                return;
            }
            await Countdown.Wait(wait, left => note($"Telegram просит подождать, картинки продолжат загружаться через {left}"), Delay, ct);
            note("");
        }
    }

    /// <summary>Просьба подождать касается только загрузки файлов: общую очередь она не останавливает, пересылка идёт дальше.</summary>
    private async Task<(byte[]? Bytes, int Wait)> Thumb(Message m)
    {
        try { return (await _tg.Thumb(m), 0); }
        catch (RpcException e) when (Errors.Kind(e) == Trouble.Flood) { return (null, e.X + 1); }
    }

    private static byte[]? Small(Message m)
    {
        var sizes = m.media switch { MessageMediaPhoto { photo: Photo p } => p.sizes, MessageMediaDocument { document: Document d } => d.thumbs, _ => null };
        return MessageInfo.Stripped(sizes) is { } s ? Preview.ToJpeg(s) : null;
    }
}
