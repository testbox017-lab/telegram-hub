using System.Globalization;
using System.Text.RegularExpressions;
using TL;

namespace Hub.Dedup;

public sealed partial class Engine
{
    private const int Batch = 100;          // больше за один запрос Telegram не удаляет
    private const int ReportMaxDays = 3;    // отчёт старше — переспрашиваем

    /// <summary>Держит блокировки прежних программ, пока идёт удаление.</summary>
    private IDisposable? HoldPython()
    {
        var python = PythonLink.Hold(Cfg.PythonFolder);
        try
        {
            var old = HoldOld?.Invoke();
            return new OnDispose(() => { old?.Dispose(); python?.Dispose(); });
        }
        catch { python?.Dispose(); throw; }
    }

    /// <summary>То, что уже удалили прежние программы, убираем из своей базы.</summary>
    private void ForgetPythonDeleted(long chat)
    {
        foreach (var folder in ((string[])[Cfg.PythonFolder, Cfg.OldFolder]).Where(f => f != "" && Store.Exists(chat)))
            try { Store.Forget(chat, PythonLink.Deleted(folder, chat)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log($"Список удалённого в папке {folder} не прочитан: {e.Message}"); }
    }

    // ---------------------------------------------------------------- удаление по отчёту

    /// <summary>Удаляет строки отчёта с «да». Каждая пара сверяется заново. Возвращает, сколько удалено.</summary>
    /// <param name="ask">null — без вопросов (расписание, команда с телефона); стоп-кран тогда удалять не даёт</param>
    public async Task<int> DeleteReport(Chat chat, Ask? ask, CancellationToken ct, string how = "")
    {
        using var _ = Awake();
        using var hold = HoldPython();
        if (Report(chat.Id) is not { } table) throw new StopException("Отчёта ещё нет. Сначала нажмите «Проверить»");
        if (table.Col("ID дубля") < 0 || table.Col("ID оригинала") < 0 || table.Col("Удалить") < 0) throw new StopException("Отчёт повреждён. Сделайте проверку заново");
        var age = (DateTime.UtcNow - System.IO.File.GetLastWriteTimeUtc(table.Path)).TotalDays;
        if (age > ReportMaxDays && (ask == null || !await ask(new("Отчёт старый", $"Отчёту {age:0} дн., за это время в группе многое могло измениться. Лучше сначала проверить заново.", "Всё равно удалить", []))))
        {
            Say("Отчёт старый, ничего не удаляю. Сделайте проверку заново.");
            return 0;
        }
        var origOf = new Dictionary<int, int>();
        var (originals, textIn) = (new HashSet<int>(), new Dictionary<int, (int Id, bool NoLinks)>());
        foreach (var r in table.Rows)
        {
            var (dup, orig) = (table.Id(r, "ID дубля"), table.Id(r, "ID оригинала"));
            if (dup == 0 || orig == 0) continue;
            originals.Add(orig);
            if (!Table.IsYes(table.Get(r, "Удалить"))) continue;
            origOf[dup] = orig;
            if (table.Id(r, TextCol) is > 0 and var text) textIn[dup] = (text, Table.IsYes(table.Get(r, NoLinksCol)));
        }
        var kept = LoadKept(chat.Id);
        var ids = origOf.Keys.Where(i => !originals.Contains(i) && !kept.Contains(i)).Order().ToList();   // оригиналы не трогаем никогда
        if (ids.Count == 0) { Say("В отчёте нет дублей к удалению. Для новых нажмите «Проверить»."); return 0; }

        var known = new Dictionary<int, MessageBase?>();
        ids = await Verify(chat, ids, origOf, known, ct);
        ids = await KeepTexts(chat, ids, textIn, known, ct);
        if (ids.Count == 0) { Say("После сверки удалять нечего."); return 0; }
        var total = Store.Index(chat.Id).Ids.Length;
        return await DeleteIds(chat, ids, origOf, chat, known, total, ask, how, table, "ID дубля", ct);
    }

    /// <summary>Оставляет только дубли, у которых оригинал на месте и это по нынешним правилам тот же файл.</summary>
    private async Task<List<int>> Verify(Chat chat, List<int> ids, Dictionary<int, int> origOf, Dictionary<int, MessageBase?> known, CancellationToken ct)
    {
        var need = ids.Concat(ids.Select(i => origOf[i])).Distinct().ToList();
        Say($"Сверяю дубли с оригиналами: {need.Count} сообщений.");
        await Fetch(chat, need, known, Store.Index(chat.Id), ct);
        var (keep, lost, gone, differ) = (new List<int>(), 0, 0, new List<int>());
        foreach (var i in ids)
        {
            var (dup, orig) = (known[i], known[origOf[i]]);
            if (orig == null) lost++;
            else if (dup == null) gone++;
            else if (!Match.Same(EntryOf(dup), EntryOf(orig), Cfg)) differ.Add(i);
            else keep.Add(i);
        }
        if (lost > 0) Say($"  не удаляю {lost}: их оригиналов уже нет, это последние копии. Проверьте группу заново.");
        if (gone > 0) Say($"  уже удалены раньше: {gone}.");
        if (differ.Count > 0) Say($"  не удаляю {differ.Count}: это не тот же файл, что оригинал. Например: {string.Join(", ", differ.Take(3).Select(chat.Link))}.");
        Store.Uncheck(chat.Id, [.. differ.SelectMany(i => (int[])[i, origOf[i]])]);   // иначе проверка ещё несколько дней предлагала бы их снова
        Store.Forget(chat.Id, [.. need.Where(i => known[i] == null)]);   // чтобы следующая проверка выбрала новый оригинал
        return keep;
    }

    /// <summary>Отмеченное с условием «текст не пропадёт» уходит, только если такая же подпись и правда остаётся в группе.</summary>
    private async Task<List<int>> KeepTexts(Chat chat, List<int> ids, Dictionary<int, (int Id, bool NoLinks)> textIn, Dictionary<int, MessageBase?> known, CancellationToken ct)
    {
        await Fetch(chat, ids.Where(textIn.ContainsKey).Select(i => textIn[i].Id), known, Store.Index(chat.Id), ct);
        var leaving = ids.ToHashSet();
        bool Safe(int id)
        {
            if (!textIn.TryGetValue(id, out var stays)) return true;
            string Caption(int i) => stays.NoLinks ? MessageInfo.CaptionWithoutLinks(TextOf(known[i])) : MessageInfo.CaptionHash(TextOf(known[i]));
            var text = Caption(id);
            return text == "" || !leaving.Contains(stays.Id) && Caption(stays.Id) == text;
        }
        var lost = ids.Where(i => !Safe(i)).ToList();
        if (lost.Count == 0) return ids;
        Say($"  не удаляю {lost.Count}: такой же подписи в группе больше не останется.");
        Store.Uncheck(chat.Id, [.. lost.SelectMany(i => (int[])[i, textIn[i].Id])]);
        return [.. ids.Except(lost)];
    }

    // ---------------------------------------------------------------- что удалять нельзя

    private static readonly TimeSpan AuthorTtl = TimeSpan.FromDays(1);
    private readonly Dictionary<string, (long At, long Id)> _authors = [];   // поиск по @имени Telegram строго ограничивает

    private async Task<HashSet<long>> ProtectedAuthors(CancellationToken ct)
    {
        var o = new HashSet<long>();
        foreach (var a in Cfg.ProtectAuthors)
        {
            if (long.TryParse(a, out var id)) { o.Add(id); continue; }
            var name = a.TrimStart('@').ToLowerInvariant();
            if (!_authors.TryGetValue(name, out var hit) || Environment.TickCount64 - hit.At > AuthorTtl.TotalMilliseconds)
                _authors[name] = hit = (Environment.TickCount64, await Call(() => _tg.ResolveId(name), ct)
                    ?? throw new StopException($"Не нашёл автора «{a}» из исключений. Исправьте его в настройках, иначе его сообщения могут удалиться"));
            o.Add(hit.Id);
        }
        return o;
    }

    /// <summary>Почему сообщение нельзя удалять; пусто — можно.</summary>
    private string Protection(Chat chat, MessageBase? message, HashSet<long> authors) => GuardOf(chat, message) is { } g ? Protection(chat, g, authors) : "";

    private string Protection(Chat chat, Guard g, HashSet<long> authors)
    {
        if (Cfg.ProtectPinned && g.Flags.HasFlag(GuardFlags.Pinned)) return "закреплено";
        if (Cfg.ProtectReplied && g.Flags.HasFlag(GuardFlags.Replied)) return "на него ответили";
        if (Cfg.ProtectReactions && g.Flags.HasFlag(GuardFlags.Reactions)) return "есть реакции";
        if (authors.Contains(g.Author)) return "автор в исключениях";
        if (!chat.CanDelete && !g.Flags.HasFlag(GuardFlags.Mine)) return "чужое, а прав администратора нет";
        return "";
    }

    private static Guard? GuardOf(Chat chat, MessageBase? message) => message is not Message m ? null : new(
        (m.flags.HasFlag(Message.Flags.pinned) ? GuardFlags.Pinned : 0) | (m.replies?.replies > 0 ? GuardFlags.Replied : 0)
        | (m.reactions?.results?.Any(r => r.count > 0) == true ? GuardFlags.Reactions : 0) | (m.flags.HasFlag(Message.Flags.out_) ? GuardFlags.Mine : 0),
        m.from_id != null ? Chat.FullId(m.from_id) : chat.Id);

    /// <summary>Программа их не удалит: в отчёте снимаем отметку и пишем почему, иначе они предлагались бы снова и снова.</summary>
    private void MarkGuarded(Table t, string idColumn, IEnumerable<(int Id, string Why)> skipped)
    {
        var why = skipped.ToDictionary(x => x.Id, x => Planned.Stays + x.Why);
        foreach (var r in t.Rows)
        {
            if (!why.TryGetValue(t.Id(r, idColumn), out var text)) continue;
            t.Set(r, "Удалить", "");
            if (t.Col("Подпись") >= 0) t.Set(r, "Подпись", text);
        }
        t.Save(Say);
    }

    /// <summary>Причина не удалять столько сразу. Защита от ошибки в правилах, из-за которой дублями сочлись бы разные файлы.</summary>
    public static string? StopCrane(int n, int total, Settings s)
    {
        var why = new List<string>();
        if (s.MaxDelete > 0 && n > s.MaxDelete) why.Add($"к удалению {n}, это больше предела {s.MaxDelete}");
        if (s.MaxDupShare > 0 && total > 0 && n >= 100 && n * 100.0 / total > s.MaxDupShare) why.Add($"дублями признано {n * 100.0 / total:0}% файлов группы, предел {s.MaxDupShare:0.#}%");
        return why.Count > 0 ? string.Join("; ", why) : null;
    }

    // ---------------------------------------------------------------- само удаление

    private async Task<int> DeleteIds(Chat chat, List<int> ids, IReadOnlyDictionary<int, int> origOf, Chat origChat, Dictionary<int, MessageBase?> known,
        int total, Ask? ask, string how, Table table, string idColumn, CancellationToken ct)
    {
        var authors = await ProtectedAuthors(ct);
        await Fetch(chat, ids, known, Store.Index(chat.Id), ct);
        var skipped = ids.Select(i => (Id: i, Why: Protection(chat, known[i], authors))).Where(x => x.Why != "").ToList();
        Store.SaveGuards(chat.Id, ids.Where(i => known[i] is Message).ToDictionary(i => i, i => GuardOf(chat, known[i])!.Value));
        if (skipped.Count > 0) MarkGuarded(table, idColumn, skipped);
        foreach (var g in skipped.GroupBy(x => x.Why)) Say($"  не удаляю ({g.Key}): {g.Count()}.");
        ids = [.. ids.Except(skipped.Select(x => x.Id))];
        if (ids.Count == 0) { Say("Удалять нечего."); return 0; }

        var trash = await OpenTrash(chat, ct);
        var crane = StopCrane(ids.Count, total, Cfg);
        if (crane != null) Say($"СТОП-КРАН: {crane}.");
        if (crane != null && ask == null)
        {
            Say("Без вопросов столько не удаляю. Если всё верно, удалите вручную или поднимите предел в настройках.");
            return 0;
        }
        if (ask != null)
        {
            var dups = ids.Where(origOf.ContainsKey).ToArray();
            Random.Shuffle(dups);
            var pairs = dups.Take(10).Order().Select(d => (origChat.Link(origOf[d]), chat.Link(d))).ToList();
            var text = $"Удалить {ids.Count} сообщений из «{chat.Title}» у всех участников?\n" + (trash != null
                ? $"Копии останутся в канале «{trash.Title}», оттуда их можно вернуть." : "Корзина выключена, вернуть удалённое будет нельзя.");
            if (!await ask(new("Удаление дублей", text, "Удалить", pairs))
                || crane != null && !await ask(new("Стоп-кран", $"Это намного больше обычного: {crane}.\nВы открыли несколько пар и убедились, что это одно и то же?", $"Да, удалить все {ids.Count}", pairs, true)))
            {
                Say("Удаление отменено.");
                return 0;
            }
        }

        using var changes = await Gate.Exclusive(ct, () => _out.Progress(null, "Жду, пока отправится порция пересылки…"));
        var (done, fails, began) = (new List<int>(), 0, Environment.TickCount64);
        Deleting = true;
        try
        {
            foreach (var part in ids.Chunk(Batch))
            {
                var chunk = part;
                Dictionary<int, int> copies = [];
                if (trash != null)
                {
                    copies = await ForwardIds(chat, part, trash, false, ct);
                    chunk = [.. part.Where(copies.ContainsKey)];
                    if (chunk.Length < part.Length) Say($"  в корзину не переслалось {part.Length - chunk.Length}, их не удаляю.");
                    fails = chunk.Length == 0 ? fails + 1 : 0;
                    if (fails >= 3) throw new StopException("В корзину три раза подряд ничего не переслалось. Останавливаю удаление");
                    if (chunk.Length == 0) continue;
                }
                done.AddRange(await DeleteBatch(chat, chunk, known, origOf, origChat, copies, trash, how, ct));
                Note($"Удалено {done.Count} из {ids.Count}", done.Count, ids.Count, began);
                await Delay(TimeSpan.FromSeconds(Cfg.DeleteWait), ct);
            }
        }
        finally
        {
            Deleting = false;
            // И при «Стоп», и при ошибке: удалённое отмечаем, чтобы потом просто продолжить
            if (done.Count > 0) { Store.Forget(chat.Id, done); MarkDone(table, idColumn, done); }
            Say($"Удалено сообщений: {done.Count}{(done.Count < ids.Count ? $" из {ids.Count}" : "")}.");
        }
        return done.Count;
    }

    /// <summary>Прямо сейчас удаляются сообщения.</summary>
    public bool Deleting { get; private set; }

    /// <summary>Одна пачка: удаление и запись в список удалённого. Возвращает те, которых в группе больше нет.</summary>
    private async Task<int[]> DeleteBatch(Chat chat, int[] ids, Dictionary<int, MessageBase?> known, IReadOnlyDictionary<int, int> origOf, Chat origChat,
        Dictionary<int, int> copies, Chat? trash, string how, CancellationToken ct)
    {
        var (sent, answered, gone) = (false, false, ids);
        try
        {
            var n = await Act(() => { sent = true; return _tg.Delete(chat.Peer, ids); }, ct);
            answered = true;
            if (n < ids.Length)
            {
                // Удалилось не всё, или первый ответ потерялся, а повтор уже ничего не нашёл: смотрим, что осталось
                var left = (await Call(() => _tg.ById(chat.Peer, ids), ct)).Where(m => m is not (null or MessageEmpty)).Select(m => m.ID).ToHashSet();
                gone = [.. ids.Where(i => !left.Contains(i))];
                if (gone.Length < ids.Length) Say($"  Telegram не удалил {ids.Length - gone.Length}, они остались в группе.{(trash != null ? " Их копии уже в корзине." : "")}");
            }
        }
        catch (Exception e) when (answered || sent && e is not RpcException)
        {
            // Ответа нет, но запрос мог успеть выполниться: записываем с пометкой
            AppendDeleted(chat, ids, known, origOf, origChat, copies, trash, Stats.Interrupted + " — возможно, удалено");
            throw;
        }
        if (gone.Length > 0) AppendDeleted(chat, gone, known, origOf, origChat, copies, trash, how);
        return gone;
    }

    private static readonly string[] DeletedHead = ["Время удаления", "ID удалённого", "Дата сообщения", "Тип", "Размер, МБ", "Имя файла", "Текст",
        "ID оригинала", "Ссылка на оригинал", "Как удалено", "ID в корзине", "Корзина"];

    public string DeletedPath(long chat) => File($"deleted_{chat}.csv");

    private void AppendDeleted(Chat chat, int[] ids, Dictionary<int, MessageBase?> known, IReadOnlyDictionary<int, int> origOf, Chat origChat,
        Dictionary<int, int> copies, Chat? trash, string how)
    {
        var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        Table.Append(DeletedPath(chat.Id), DeletedHead, [.. ids.Select(i =>
        {
            var m = known.GetValueOrDefault(i);
            var e = EntryOf(m);
            var copy = copies.TryGetValue(i, out var c) ? c : 0;
            return (string[])[now, $"{i}", Table.Local(m?.Date ?? default), e?.Kind.Title() ?? "", e is { Size: > 0 } ? Table.Mb(e.Size) : "", e?.Name ?? "",
                MessageInfo.Cut((m as Message)?.message ?? "", 1000), origOf.TryGetValue(i, out var o) ? $"{o}" : "", o != 0 ? origChat.Link(o) : "", how,
                copy != 0 ? $"{copy}" : "", copy != 0 ? $"{trash!.Id}" : ""];
        })], Say);
    }

    // ---------------------------------------------------------------- корзина

    /// <summary>null — корзина выключена. Включена, но недоступна — ошибка: удалять тогда нельзя.</summary>
    private async Task<Chat?> OpenTrash(Chat chat, CancellationToken ct)
    {
        if (Cfg.Trash == 0) return null;
        if (Cfg.Trash == chat.Id) throw new StopException("Корзиной выбрана сама группа. Выберите другой канал");
        if (chat.Protected) throw new StopException("В группе запрещена пересылка, поэтому корзина с ней не работает. Чтобы удалять без копий, выключите корзину");
        return await Open(Cfg.Trash, ct) ?? throw new StopException("Канал-корзина не открывается, поэтому ничего не удаляю. Исправьте корзину в меню «Ещё» или выключите её");
    }

    /// <summary>Пересылает пачку. Возвращает id → id копии для тех, что точно переслались.</summary>
    private async Task<Dictionary<int, int>> ForwardIds(Chat from, int[] ids, Chat to, bool dropAuthor, CancellationToken ct)
    {
        var random = ids.Select(_ => Random.NextInt64()).ToArray();   // при повторе те же: второй копии не будет
        try
        {
            var got = await Act(() => _tg.Forward(from.Peer, ids, random, to.Peer, dropAuthor), ct);
            return Enumerable.Range(0, ids.Length).Where(i => got.ContainsKey(random[i])).ToDictionary(i => ids[i], i => got[random[i]]);
        }
        catch (RpcException e) when (!Errors.NeedsLogin(e))
        {
            Say(e.Message == "RANDOM_ID_DUPLICATE" ? "  Пачка переслалась, но ответ потерялся из-за обрыва связи. Пропускаю её." : $"  Не переслалось: {Errors.Text(e)}.");
            return [];
        }
    }

    public async Task<Chat> CreateTrash(CancellationToken ct)
    {
        var chat = await Act(() => _tg.CreateChannel("Корзина дублей", "Сюда программа пересылает удаляемые дубли."), ct) ?? throw new StopException("Telegram не создал канал");
        var list = SavedChats ?? new ChatList { Saved = DateTime.Now };
        list.Chats.Insert(0, new(chat.Id, chat.Title, chat.KindName, chat.RawId, chat.AccessHash));
        Book.Save(list);
        Cfg.Trash = chat.Id;
        saveSettings();
        Say($"Создан закрытый канал «{chat.Title}». Удаляемое сначала пересылается туда.");
        return chat;
    }

    [GeneratedRegex(@"^(\d+(?:[.,]\d+)?)\s*(?:h|ч|час|часа|часов)$")]
    private static partial Regex Hours();

    /// <summary>«24ч» — за последние часы; номера или ссылки через запятую — именно эти. null — не понял.</summary>
    public static (double Hours, HashSet<int> Ids)? ParseRestore(string what)
    {
        what = what.Trim().ToLowerInvariant();
        if (Hours().Match(what) is { Success: true } m) return (double.Parse(m.Groups[1].Value.Replace(',', '.'), CultureInfo.InvariantCulture), []);
        var ids = new HashSet<int>();
        foreach (var p in what.Split([' ', ',', ';', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries))
            if (int.TryParse(p.TrimEnd('/').Split('/')[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var id)) ids.Add(id);
            else return null;
        return ids.Count > 0 ? (0, ids) : null;
    }

    /// <summary>Пересылает удалённое из корзины обратно. Возвращённое помечается «оставить», чтобы не удалить снова.</summary>
    public async Task Restore(Chat chat, string what, Ask ask, CancellationToken ct)
    {
        if (ParseRestore(what) is not var (hours, ids)) throw new StopException("Не понял, что вернуть. Напишите, например, «24ч» или номера сообщений через запятую");
        using var _ = Awake();
        var (restored, since) = (LoadIds($"restored_{chat.Id}.json"), DateTime.Now.AddHours(-hours));
        var rows = Stats.Deleted(_dir, chat.Id, interrupted: true).Where(r => r.Copy != 0 && !restored.Contains(r.Id) && (hours > 0 ? r.At >= since : ids.Contains(r.Id))).DistinctBy(r => r.Id).ToList();
        // Удаление прервалось без ответа: возвращаем, только если сообщения в группе и правда нет
        if (rows.Where(r => r.IsInterrupted).Select(r => r.Id).ToList() is { Count: > 0 } unsure)
        {
            var known = new Dictionary<int, MessageBase?>();
            await Fetch(chat, unsure, known, ([], 1), ct);
            rows.RemoveAll(r => known.GetValueOrDefault(r.Id) != null);
        }
        if (rows.Count == 0) { Say("Возвращать нечего: среди удалённого нет таких сообщений с копией в корзине, или они уже возвращены."); return; }
        if (!await ask(new("Вернуть из корзины", $"Вернуть {rows.Count} сообщений в «{chat.Title}»? Они придут в конец группы.", "Вернуть", []))) { Say("Возврат отменён."); return; }
        var (kept, back) = (LoadKept(chat.Id), 0);
        foreach (var g in rows.GroupBy(r => r.Trash))
        {
            if (await Open(g.Key, ct) is not { } trash) continue;
            foreach (var part in g.OrderBy(r => r.Copy).Chunk(Batch))   // по порядку: альбомы останутся альбомами
            {
                var got = await ForwardIds(trash, [.. part.Select(r => r.Copy)], chat, true, ct);
                if (got.Count < part.Length) Say($"  не вернулось {part.Length - got.Count}: в корзине их уже нет.");
                restored.UnionWith(part.Where(r => got.ContainsKey(r.Copy)).Select(r => r.Id));
                kept.UnionWith(got.Values);
                SaveIds($"restored_{chat.Id}.json", restored);   // после каждой пачки: дважды одно не вернётся
                SaveKept(chat.Id, kept);
                Note($"Возвращено {back += got.Count} из {rows.Count}", back, rows.Count, Environment.TickCount64);
                await Delay(TimeSpan.FromSeconds(Cfg.DeleteWait), ct);
            }
        }
        Say($"Возвращено в группу: {back}. Следующие проверки их не удалят.");
    }
}
