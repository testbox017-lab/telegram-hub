using TL;

namespace Hub.Dedup;

/// <summary>Итог проверки.</summary>
public sealed class CheckResult
{
    public int Files, ToDelete, OwnCaption, InAlbum, KeptByUser, Protected;
    public long Bytes;
    public required string Report;
    public List<string> Lines { get; } = [];
    public string Text => string.Join('\n', Lines);
}

public sealed partial class Engine
{
    public string ReportPath(long chat) => File($"duplicates_report_{chat}.csv");
    public string CrossPath(long chat) => File($"cross_{chat}.csv");

    /// <summary>Отчёт мог быть открыт в Excel, тогда свежий лежит рядом в ИМЯ_new.csv: берём тот, что новее.</summary>
    private static Table? LoadNewest(string path)
    {
        var other = path[..^4] + "_new.csv";
        return Table.Load(System.IO.File.Exists(other) && System.IO.File.GetLastWriteTimeUtc(other) > System.IO.File.GetLastWriteTimeUtc(path) ? other : path);
    }

    public Table? Report(long chat) => LoadNewest(ReportPath(chat));

    /// <summary>Ищет дубли и пишет отчёт. Ничего не удаляет.</summary>
    public async Task<CheckResult> Check(Chat chat, bool full, CancellationToken ct)
    {
        var r = (await CheckGroups(chat, full, ct)).Result;
        if (r.OwnCaption + r.InAlbum == 0 || ReviewReport(chat) is not { } review) return r;
        var (whole, parts) = (review.TextSafe(false).Count, review.TextSafe(true).Count);
        if (whole + parts > 0) r.Lines.Add($"Из неотмеченных можно убрать, не потеряв текст: {whole} и ещё {parts} из неполных альбомов. Для этого нажмите «Посмотреть найденное».");
        var said = r.Lines.Count - (whole + parts > 0 ? 1 : 0);
        if (await ReadCaptions(chat, review, ct)) review = ReviewReport(chat)!;
        var (links, only) = (review.LinkSafe(false), review.LinkSafe(true));
        if (links.Count + only.Count > 0) r.Lines.Add($"Подпись отличается только ссылкой, @именем или пробелами: {links.Count}. Подпись из одних ссылок и @имён: {only.Count}.");
        foreach (var l in r.Lines.Skip(said)) Say(l);
        await SayExamples(chat, links, "Отличаются только ссылкой", ct);
        await SayExamples(chat, only, "Подпись из одних ссылок", ct);
        return r;
    }

    private const int CaptionsAtOnce = 2000;

    /// <summary>В базе только отпечатки подписей. Чтобы сравнить их без ссылок, тексты нужно один раз прочитать. false — всё уже известно.</summary>
    private async Task<bool> ReadCaptions(Chat chat, Review review, CancellationToken ct)
    {
        var need = review.UnknownTexts();
        if (need.Count == 0) return false;
        Say($"Читаю подписи, чтобы сравнить их без ссылок: {need.Count} (один раз, потом запомнится).");
        var index = Store.Index(chat.Id);
        foreach (var part in need.Chunk(CaptionsAtOnce))   // и при «Стоп» прочитанное не пропадает
        {
            var known = new Dictionary<int, MessageBase?>();
            await Fetch(chat, part, known, index, ct);
            Store.SaveNoLinks(chat.Id, known.Where(m => m.Value is Message)
                .ToDictionary(m => m.Key, m => (MessageInfo.CaptionHash(TextOf(m.Value)), MessageInfo.CaptionWithoutLinks(TextOf(m.Value)))));
        }
        return true;
    }

    private static string TextOf(MessageBase? m) => (m as Message)?.message ?? "";

    /// <summary>Несколько пар в журнал: по ним видно, стоит ли такое удалять.</summary>
    private async Task SayExamples(Chat chat, IReadOnlyDictionary<int, int> safe, string what, CancellationToken ct)
    {
        if (safe.Count == 0) return;
        var pairs = safe.OrderBy(p => p.Key).Where((_, i) => i % Math.Max(1, safe.Count / 3) == 0).Take(3).ToList();
        var known = new Dictionary<int, MessageBase?>();
        await Fetch(chat, pairs.SelectMany(p => (int[])[p.Key, p.Value]), known, Store.Index(chat.Id), ct);
        string Show(int id) => MessageInfo.Cut(string.Join(' ', TextOf(known[id]).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), 120) is { Length: > 0 } t ? $"«{t}»" : "без подписи";
        Say($"{what}, примеры:");
        foreach (var (dup, stays) in pairs) Say($"  уйдёт {Show(dup)}, останется {Show(stays)}");
    }

    private async Task<(CheckResult Result, Cache Cache, List<List<int>> Groups)> CheckGroups(Chat chat, bool full, CancellationToken ct)
    {
        using var _ = Awake();
        var (kinds, store) = (Cfg.TypeSet, Store);
        if (kinds.Count == 0) throw new StopException("Не выбран ни один тип сообщений");
        Say($"Проверка{(full ? " заново" : "")}: «{chat.Title}». Сравнение {Cfg.CompareName}, оставляю {Cfg.KeepName}.");
        ForgetPythonDeleted(chat.Id);
        var guards = new Dictionary<int, Guard>();
        var (cache, fresh) = await Scan(chat, full, ct, guards);
        var (files, index, known) = (cache.Files, IndexOf(cache), new Dictionary<int, MessageBase?>());

        // 1) Старым фото того же размера не хватает разрешения и превью: дочитываем один раз
        if (Match.PhotosToFill(files, kinds, Cfg.Loose) is { Count: > 0 } photos)
        {
            Say($"Дочитываю разрешение и превью у старых фото: {photos.Count} (один раз, потом запомнится).");
            await Fetch(chat, photos, known, index, ct);
            Apply(files, photos, known);
        }
        List<List<int>> Groups() => Match.Groups(files, kinds, Cfg.Loose, Cfg);
        var groups = Groups();
        store.MarkChecked(chat.Id, [.. groups.Where(g => g.Count > 1).SelectMany(g => g).Where(fresh.Contains)]);

        // 2) Альбомы: сначала сами дубли, потом соседи тех, что оказались в альбомах
        for (var i = 0; i < 3 && Match.AlbumsToFill(groups.Where(g => g.Count > 1).SelectMany(g => g), files) is { Count: > 0 } fill; i++)
        {
            Say($"Узнаю, какие дубли входят в альбомы: {fill.Count} (один раз, потом запомнится).");
            await Fetch(chat, fill, known, index, ct);
            Apply(files, fill, known);
            groups = Groups();
        }

        // У записей прежней программы подпись бывает неизвестна: тогда не понять, потеряется ли текст
        if (Cfg.CaptionCheck && groups.Where(g => g.Count > 1).SelectMany(g => g).Where(id => !files[id].IsFull).ToList() is { Count: > 0 } captions)
        {
            Say($"Узнаю подписи у дублей: {captions.Count} (один раз, потом запомнится).");
            await Fetch(chat, captions, known, index, ct);
            Apply(files, captions, known);
            groups = Groups();
        }
        store.Save(chat.Id, cache);

        var kept = LoadKept(chat.Id);
        List<Planned> Plan()
        {
            var o = Match.Plan(groups, files, Cfg.Keep, Cfg.CaptionCheck);
            foreach (var p in o) if (p.Why == "" && kept.Contains(p.Dup)) p.Why = Planned.KeptByUser;
            return o;
        }
        var plan = Plan();

        // 3) Перечитываем то, что пойдёт под удаление, и оригиналы: их могли удалить вручную. Недавно проверенные пропускаем.
        // Изменилось — решаем заново: у нового оригинала тоже нужна проверка
        // О каждом дубле нужно знать и то, защищён ли он: о ком не знаем, перечитываем
        var (recent, stored) = (store.CheckedRecently(chat.Id), store.Guards(chat.Id));
        for (var i = 0; i < 3; i++)
        {
            var need = plan.Where(p => p.Why == "").SelectMany(p => (int[])[p.Dup, p.Orig]).Distinct()
                .Where(id => !recent.Contains(id)).Concat(plan.Select(p => p.Dup).Where(id => !stored.ContainsKey(id))).Distinct()
                .Where(id => !fresh.Contains(id) && !known.ContainsKey(id)).Order().ToList();
            if (need.Count == 0) break;
            Say($"Проверяю, на месте ли дубли и их оригиналы: {need.Count}.");
            await Fetch(chat, need, known, index, ct);
            var gone = Apply(files, need, known);
            if (gone > 0) Say($"  уже удалены или изменились: {gone}.");
            store.MarkChecked(chat.Id, [.. need.Where(files.ContainsKey)]);
            store.Save(chat.Id, cache);
            groups = Groups();
            plan = Plan();
        }

        // 4) Защищённое не отмечаем: перед удалением программа всё равно его пропустит
        foreach (var (id, m) in known) if (GuardOf(chat, m) is { } g) guards[id] = g;
        store.SaveGuards(chat.Id, plan.Select(p => p.Dup).Where(guards.ContainsKey).Distinct().ToDictionary(id => id, id => guards[id]));
        HashSet<long> authors;
        try { authors = await ProtectedAuthors(ct); }
        catch (StopException e) { Say(e.Message + "."); authors = []; }   // удалить с такой ошибкой в настройках не получится, а проверить можно
        foreach (var p in plan)
            if (p.Why != Planned.KeptByUser && (guards.TryGetValue(p.Dup, out var g) || stored.TryGetValue(p.Dup, out g)) && Protection(chat, g, authors) is { Length: > 0 } why) p.Why = Planned.Stays + why;

        var table = new Table(ReportPath(chat.Id), "Тип", "ID дубля", "Дата", "Размер, МБ", "Длительность, с", "ID оригинала",
            "Ссылка на оригинал", "Ссылка на дубль", "Имя файла", "Подпись", "Удалить");
        foreach (var p in plan.OrderBy(p => p.Dup)) table.Rows.Add(Row(p, files[p.Dup], chat, chat));
        table.Save(Say);

        var r = new CheckResult
        {
            Report = table.Path, Files = groups.Sum(g => g.Count),
            ToDelete = plan.Count(p => p.Why == ""), Bytes = plan.Where(p => p.Why == "").Sum(p => files[p.Dup].Size),
            OwnCaption = plan.Count(p => p.Why == Planned.OwnCaption), KeptByUser = plan.Count(p => p.Why == Planned.KeptByUser),
        };
        var stays = plan.Where(p => p.Why.StartsWith(Planned.Stays)).GroupBy(p => p.Why[Planned.Stays.Length..]).Select(g => $"{g.Key}: {g.Count()}").ToList();
        r.Protected = plan.Count(p => p.Why.StartsWith(Planned.Stays));
        r.InAlbum = plan.Count(p => p.Why != "") - r.OwnCaption - r.KeptByUser - r.Protected;
        var total = groups.GroupBy(g => files[g[0]].Kind).ToDictionary(g => g.Key, g => g.Sum(x => x.Count));
        var dups = plan.GroupBy(p => files[p.Dup].Kind).ToDictionary(g => g.Key, g => g.Count());
        r.Lines.Add($"Сообщений выбранных типов: {r.Files}.");
        foreach (var k in Kinds.All.Where(dups.ContainsKey)) r.Lines.Add($"  {k.Title()}: {total[k]}, из них дублей {dups[k]}");
        r.Lines.Add($"Дублей к удалению: {r.ToDelete} ({Fmt.Size(r.Bytes)}).");
        if (r.OwnCaption > 0) r.Lines.Add($"Не отмечены: {r.OwnCaption} со своей подписью, чтобы не потерять текст.");
        if (r.InAlbum > 0) r.Lines.Add($"Не отмечены: {r.InAlbum} из альбомов, которые повторились не целиком.");
        if (r.KeptByUser > 0) r.Lines.Add($"Не отмечены: {r.KeptByUser}, которые вы раньше решили оставить.");
        if (r.Protected > 0) r.Lines.Add($"Не отмечены: {r.Protected} под защитой ({string.Join(", ", stays)}).");
        foreach (var l in r.Lines) Say(l);
        if (Cfg.LookFirst) { Cfg.LookFirst = false; saveSettings(); }
        return (r, cache, groups);
    }

    private static List<string> Row(Planned p, Entry e, Chat chat, Chat source) =>
        [e.Kind.Title(), $"{p.Dup}", Table.Local(e.Date), Table.Mb(e.Size), $"{e.Dur}", $"{p.Orig}", source.Link(p.Orig), chat.Link(p.Dup), e.Name, p.Why, p.Why == "" ? Table.Yes : ""];

    // ---------------------------------------------------------------- дубли из другой группы

    /// <summary>Удаляет в chat то, что уже есть в source. Сама source не меняется. Перед удалением — отчёт и вопрос.</summary>
    public async Task Cross(Chat chat, Chat source, Ask ask, CancellationToken ct)
    {
        if (chat.Id == source.Id) throw new StopException("Источник и группа совпадают. Для дублей внутри одной группы нажмите «Проверить»");
        using var _ = Awake();
        using var hold = HoldPython();
        var (kinds, store) = (Cfg.TypeSet, Store);
        Say($"Ищу в «{chat.Title}» то, что уже есть в «{source.Title}». Источник не меняется.");
        var (a, freshA) = await Scan(source, false, ct);
        var (b, freshB) = await Scan(chat, false, ct);
        var (indexA, indexB) = (IndexOf(a), IndexOf(b));
        var (knownA, knownB) = (new Dictionary<int, MessageBase?>(), new Dictionary<int, MessageBase?>());

        // Удаляем только те копии, чей оригинал в источнике точно на месте
        for (var i = 0; i < 4; i++)
        {
            var first = Match.Cross(b.Files, a.Files, kinds, Cfg.Loose, Cfg).Values.Select(v => v[0]).Distinct().Where(id => !freshA.Contains(id) && !knownA.ContainsKey(id)).ToList();
            if (first.Count == 0) break;
            Say($"Проверяю, на месте ли сообщения в источнике: {first.Count}.");
            await Fetch(source, first, knownA, indexA, ct);
            Apply(a.Files, first, knownA);
        }
        store.Save(source.Id, a);
        var origOf = Match.Cross(b.Files, a.Files, kinds, Cfg.Loose, Cfg)
            .Where(p => freshA.Contains(p.Value[0]) || knownA.GetValueOrDefault(p.Value[0]) != null).ToDictionary(p => p.Key, p => p.Value[0]);

        bool StillSame(int dup, int orig) => b.Files.TryGetValue(dup, out var x) && a.Files.TryGetValue(orig, out var y)
            && (Cfg.Loose ? Match.Same(x, y, Cfg) : Match.Key(x, false) == Match.Key(y, false));
        async Task Reread(List<int> ids)
        {
            await Fetch(chat, ids, knownB, indexB, ct);
            Apply(b.Files, ids, knownB);
            origOf = origOf.Where(p => StillSame(p.Key, p.Value)).ToDictionary();
        }
        await Reread([.. origOf.Keys.Where(id => !freshB.Contains(id))]);
        for (var i = 0; i < 3 && Match.AlbumsToFill(origOf.Keys, b.Files).Where(id => !knownB.ContainsKey(id)).ToList() is { Count: > 0 } fill; i++) await Reread(fill);
        store.Save(chat.Id, b);

        var plan = Match.PlanCross(origOf, b.Files, a.Files, Cfg.CaptionCheck);
        var kept = LoadKept(chat.Id);
        foreach (var p in plan) if (p.Why == "" && kept.Contains(p.Dup)) p.Why = Planned.KeptByUser;
        var table = new Table(CrossPath(chat.Id), "Тип", "ID дубля", "Дата", "Размер, МБ", "Длительность, с", "ID в источнике",
            "Ссылка на источник", "Ссылка на дубль", "Имя файла", "Подпись", "Удалить");
        foreach (var p in plan) table.Rows.Add(Row(p, b.Files[p.Dup], chat, source));
        table.Save(Say);
        var delete = plan.Where(p => p.Why == "").ToDictionary(p => p.Dup, p => p.Orig);
        Say($"Найдено того, что уже есть в источнике: {plan.Count}, к удалению {delete.Count} ({Fmt.Size(delete.Keys.Sum(id => b.Files[id].Size))}).");
        if (plan.Count > delete.Count) Say($"Не удаляю {plan.Count - delete.Count}: своя подпись, в источнике есть не весь альбом или вы раньше решили оставить.");
        if (delete.Count == 0) return;
        await DeleteIds(chat, [.. delete.Keys.Order()], delete, source, knownB, b.Files.Count, ask, "из другой группы", table, "ID дубля", ct);
    }

    private void MarkDone(Table t, string idColumn, IReadOnlyCollection<int> ids)
    {
        foreach (var r in t.Rows) if (ids.Contains(t.Id(r, idColumn))) t.Set(r, "Удалить", Table.Done);
        t.Save(Say);
    }
}
