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
    public bool Delete { get; set; }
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

public sealed class ReviewGroup(string title, List<ReviewItem> items)
{
    public string Title => title;
    public List<ReviewItem> Items => items;
    /// <summary>Группу показывали на экране. Отметки программы у непоказанных похожих фото не считаются решением человека.</summary>
    public bool Seen { get; set; }
}

/// <summary>Найденное с картинками: точные дубли по отчёту или похожие фото. Отметки сохраняются в тот же отчёт.</summary>
public sealed class Review(Chat chat, bool similar, Table table, List<ReviewGroup> groups, int hidden)
{
    public Chat Chat => chat;
    public bool Similar => similar;
    public List<ReviewGroup> Groups => groups;
    /// <summary>Сколько групп не поместилось.</summary>
    public int Hidden => hidden;
    internal Table Table => table;
    /// <summary>Отметки программы считаются, только если их видел человек.</summary>
    public int ToDelete => groups.Sum(g => g.Items.Count(i => i.Delete && (g.Seen || !i.Auto)));
}

public sealed partial class Engine
{
    /// <summary>Точные дубли последнего отчёта. null — отчёта нет.</summary>
    public Review? ReviewReport(Chat chat)
    {
        if (Report(chat.Id) is not { } t || t.Col("ID дубля") < 0) return null;
        var rows = t.Rows.Where(r => t.Id(r, "ID дубля") != 0 && !Table.IsDone(t.Get(r, "Удалить")));
        var all = rows.GroupBy(r => t.Id(r, "ID оригинала")).OrderBy(g => g.Any(r => Table.IsYes(t.Get(r, "Удалить"))) ? 0 : g.All(r => t.Get(r, "Подпись").StartsWith(Planned.Stays)) ? 2 : 1)
            .ThenBy(g => g.Key).ToList();   // сначала те, где есть что удалять, в конце те, где всё под защитой
        var shown = Cfg.MaxGroups > 0 ? all.Take(Cfg.MaxGroups) : all;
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
                { Guarded = reason.StartsWith(Planned.Stays), Delete = Table.IsYes(t.Get(r, "Удалить")), OwnCaption = count > 0 || own && !part && !stays, Album = count > 0 ? (gid, count) : default, AlbumPart = part && !stays, Kept = stays };
        }
        var groups = shown.Select(g => new ReviewGroup($"{t.Get(g.First(), "Тип")}, копий: {g.Count() + 1}",
        [
            new(g.Key, t.Get(g.First(), "Ссылка на оригинал"), "", "", true, []),
            .. g.Select(Dup),
        ])).ToList();
        return new(chat, false, t, groups, all.Count - groups.Count);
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
        return new(chat, true, t, groups, 0);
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
        foreach (var i in review.Groups.SelectMany(g => g.Items).Where(i => !i.Locked))
        {
            var was = Table.IsYes(t.Get(i.Row, "Удалить"));
            if (i.Delete) kept.Remove(i.Id);
            else if (was) kept.Add(i.Id);
            if (was != i.Delete) t.Set(i.Row, "Удалить", i.Delete ? Table.Yes : Table.No);
        }
        SaveKept(id, kept);   // сначала запрет, потом отчёт: при сбое между ними лишнее не удалится
        t.Save(Say);
    }

    /// <summary>Картинки для окна просмотра. show вызывается по мере загрузки: сообщение и JPEG, либо null, если картинки нет.</summary>
    public async Task Thumbs(Chat chat, IReadOnlyList<int> ids, Action<int, byte[]?, bool> show, CancellationToken ct)
    {
        foreach (var chunk in ids.Chunk(Page))
        {
            var got = (await Call(() => _tg.ById(chat.Peer, chunk), ct)).OfType<Message>().ToDictionary(m => m.id);
            foreach (var i in chunk.Where(i => !got.ContainsKey(i))) show(i, null, true);
            await Parallel.ForEachAsync(got.Values, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (m, _) =>
            {
                byte[]? bytes = null;
                try { bytes = await Call(() => _tg.Thumb(m), ct); }
                catch (RpcException e) when (!Errors.NeedsLogin(e)) { _log($"Картинка {m.id}: {e.Message}"); }
                var small = m.media switch { MessageMediaPhoto { photo: Photo p } => p.sizes, MessageMediaDocument { document: Document d } => d.thumbs, _ => null };
                show(m.id, bytes ?? (MessageInfo.Stripped(small) is { } s ? Preview.ToJpeg(s) : null), false);
            });
        }
    }
}
