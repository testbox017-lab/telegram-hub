using TL;

namespace Hub.Dedup;

public sealed partial class Engine
{
    private const int Try = 3;                                             // сколько ранних копий проверять, если первую удалили
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(10);     // без удаления оригинал так часто не перепроверяем

    public string WatchPath(long chat) => File($"watch_{chat}.csv");

    /// <summary>Идёт пауза между проверками: значок в трее стоит.</summary>
    public bool Resting { get; private set; }
    private long _rested;
    private double _restFor = 1;
    /// <summary>Какая часть ожидания до следующей проверки прошла; null — сейчас не ждём.</summary>
    public double? CheckPart => Resting ? Math.Clamp((Environment.TickCount64 - _rested) / 1000.0 / _restFor, 0.01, 1) : null;

    /// <summary>Наблюдение удаляет дубли; false и тогда, когда стоп-кран перевёл его в «только журнал».</summary>
    public bool WatchDeletes { get; private set; }

    private volatile bool _autoAsked;
    /// <summary>Проверка по расписанию ещё ждёт своей очереди внутри наблюдения.</summary>
    public bool AutoAsked => _autoAsked;
    /// <summary>Пришло время по расписанию, а наблюдение уже идёт: проверка пройдёт внутри него.</summary>
    public void AskAuto() => _autoAsked = true;

    /// <summary>Всё известное о группе с быстрым поиском более ранних копий.</summary>
    private sealed class Watched
    {
        public Cache Cache { get; }
        public Dictionary<int, long> Seen { get; } = [];   // когда видели, что сообщение на месте
        private readonly Dictionary<CoarseKey, List<int>> _by = [];
        private readonly HashSet<Kind> _kinds;
        private readonly Settings _s;

        public Watched(Cache cache, Settings s)
        {
            (Cache, _s, _kinds) = (cache, s, s.TypeSet);
            foreach (var id in cache.Files.Keys.Order()) Index(id, cache.Files[id]);
        }

        private void Index(int id, Entry e)
        {
            if (!_kinds.Contains(e.Kind)) return;
            var key = Match.Key(e, _s.Loose);
            if (!_by.TryGetValue(key, out var list)) _by[key] = list = [];
            if (list.BinarySearch(id) is < 0 and var at) list.Insert(~at, id);
        }

        public void Add(int id, Entry e) { Cache.Files[id] = e; Index(id, e); }
        public void Remove(int id) { if (Cache.Files.Remove(id) is { } e && _by.TryGetValue(Match.Key(e, _s.Loose), out var list)) list.Remove(id); }

        /// <summary>Более ранние копии, от самой ранней.</summary>
        public IEnumerable<int> Earlier(int id, Entry e) => !_kinds.Contains(e.Kind) || !_by.TryGetValue(Match.Key(e, _s.Loose), out var list) ? []
            : list.TakeWhile(i => i < id).Where(i => Cache.Files.TryGetValue(i, out var o) && (!_s.Loose || Match.OnlyById(e.Kind) || Match.FilesEqual(o, e, _s)));
    }

    private sealed class Decision { public required Message M; public required Entry E; public int Orig; public string Why = "", Action = ""; }

    private sealed class WatchCount { public int Seen, Found, Deleted; public bool Delete; }

    /// <summary>Следит за новыми сообщениями и сразу находит дубли. Старые сообщения только запоминаются: их разбирает обычная проверка.</summary>
    /// <param name="delete">false — только записывать найденное</param>
    public async Task Watch(Chat chat, bool delete, CancellationToken ct)
    {
        if (Cfg.TypeSet.Count == 0) throw new StopException("Не выбран ни один тип сообщений");
        if (delete && Cfg.LookFirst)
        {
            Say("Автоудаление начнёт работать после первой проверки: сначала посмотрите, что программа считает дублями.");
            delete = false;
        }
        if (delete && Cfg.Keep != Keep.Earliest)
        {
            Say($"Вы оставляете {Cfg.KeepName}, а наблюдение умеет удалять только новые сообщения. Поэтому буду лишь записывать найденное; удалит дубли обычная проверка.");
            delete = false;
        }
        Say($"Наблюдение за «{chat.Title}»{(delete ? " с удалением" : " без удаления, только журнал")}. Сравнение {Cfg.CompareName}.");
        var trash = delete ? await OpenTrash(chat, ct) : null;
        ForgetPythonDeleted(chat.Id);
        var w = new Watched((await Scan(chat, false, ct)).Cache, Cfg);
        var (n, held, started, remote) = (new WatchCount { Delete = delete }, new HashSet<long>(), Environment.TickCount64, new Remote());
        var (saved, told) = (started, started);
        var notes = Cfg.RemoteCommands ? await TopId(InputPeer.Self, ct) : 0;
        if (Cfg.RemoteCommands) Say("Командовать можно с телефона: напишите себе в «Избранное» слово «помощь».");
        _autoAsked = false;

        async Task<List<string>> Inside(Func<Task> action)
        {
            // База на диске общая: сохраняем своё, а потом перечитываем то, что изменило действие
            Store.Save(chat.Id, w.Cache);
            var heard = _heard = [];
            try { await action(); }
            catch (Exception e) when (e is StopException or PythonBusyException or RpcException && !Errors.NeedsLogin(e)) { Say($"Не получилось: {Errors.Text(e)}."); }
            finally { _heard = null; }
            w = new Watched((await Scan(chat, false, ct)).Cache, Cfg);
            return heard;
        }

        try
        {
            while (true)
            {
                var wait = Cfg.WatchEvery;
                try
                {
                    var got = new List<MessageBase>();
                    await foreach (var page in History(chat.Peer, w.Cache.LastId, int.MaxValue - 1, ct)) got.AddRange(page);
                    var now = HoldBackAlbum(got, held);
                    if (now.Count > 0) await Step(chat, w, now, n, trash, ct);
                    n.Seen += now.Count;
                }
                catch (Exception e) when (e is not OperationCanceledException && !Errors.IsFatal(e))
                {
                    _log("Наблюдение: " + e);
                    wait = Math.Max(wait, 300);
                    Say($"Ошибка наблюдения: {Errors.Text(e)}. Повторю через {Fmt.Duration(wait)}.");
                }
                if (Cfg.RemoteCommands)
                {
                    var commands = new List<(string, string)>();
                    await foreach (var page in History(InputPeer.Self, notes, int.MaxValue - 1, ct))
                        foreach (var m in page)
                        {
                            notes = m.ID;
                            if (m is Message { fwd_from: null } msg && Remote.Parse(msg.message) is { } c) commands.Add(c);
                        }
                    foreach (var (c, arg) in commands)
                        if (await Command(c, arg)) return;
                }
                if (_autoAsked)
                {
                    _autoAsked = false;
                    await Inside(() => Auto(chat, ct));
                }
                if (Environment.TickCount64 - saved >= Cfg.SaveEvery * 1000) { Store.Save(chat.Id, w.Cache); saved = Environment.TickCount64; }
                if (Environment.TickCount64 - told >= 3_600_000) { Say($"За {Fmt.Duration((Environment.TickCount64 - started) / 1000.0)}: {Counts()}."); told = Environment.TickCount64; }
                _out.Progress(null, $"Наблюдаю. {Counts()}");
                WatchDeletes = n.Delete;
                (_rested, _restFor, Resting) = (Environment.TickCount64, Math.Max(wait, 1), true);
                try { await Delay(TimeSpan.FromSeconds(wait), ct); }
                finally { Resting = false; }
            }
        }
        finally
        {
            Store.Save(chat.Id, w.Cache);
            Say($"Наблюдение остановлено. {Counts()}.");
        }

        string Counts() => $"Новых сообщений: {n.Seen}, дублей: {n.Found}, удалено: {n.Deleted}";
        Task Reply(string text) => Notify(Remote.Prefix + text, ct);

        // true — остановиться
        async Task<bool> Command(string c, string arg)
        {
            Say($"Команда из «Избранного»: {c}.");
            var (pending, made) = Pending(chat.Id);
            switch (c)
            {
                case "help": await Reply(Remote.Help); break;
                case "status":
                    await Reply($"Наблюдение за «{chat.Title}» идёт {Fmt.Duration((Environment.TickCount64 - started) / 1000.0)}{(n.Delete ? ", с удалением" : ", без удаления")}.\n{Counts()}.\n"
                        + (made is { } at ? $"Последний отчёт: {at:dd.MM HH:mm}, к удалению по нему: {pending}." : "Отчёта ещё нет: напишите «проверить»."));
                    break;
                case "summary": await Reply(Stats.Summary(_dir, chat.Id, chat.Title, DateTime.Now)); break;
                case "check":
                    await Reply("Начинаю проверку, это может занять несколько минут…");
                    CheckResult? r = null;
                    var lines = await Inside(async () => r = await Check(chat, false, ct));
                    await Reply(r != null ? $"Проверка готова.\n{r.Text}\n\nЧтобы удалить по отчёту, напишите «удалить»." : lines.LastOrDefault() ?? "Не получилось.");
                    break;
                case "delete" when arg == "":
                    await Reply(pending == 0 ? "В отчёте нечего удалять. Сначала напишите «проверить»."
                        : $"По отчёту от {made:dd.MM HH:mm} к удалению {pending} сообщений. Чтобы удалить, напишите:\nудалить {remote.NewCode()}\nКод действует 10 минут."
                            + (Cfg.Trash != 0 ? " Копии останутся в корзине." : " Корзина выключена, вернуть их будет нельзя."));
                    break;
                case "delete":
                    if (!remote.TakeCode(arg)) { await Reply("Код неверный или устарел. Напишите «удалить» ещё раз."); break; }
                    await Reply("Удаляю по отчёту…");
                    await Reply(string.Join('\n', (await Inside(() => DeleteReport(chat, null, ct, "из «Избранного»"))).TakeLast(8)));
                    break;
                case "stop":
                    await Reply("Останавливаю наблюдение.");
                    return true;
            }
            return false;
        }
    }

    /// <summary>Сколько строк отчёта отмечено к удалению и когда он сделан.</summary>
    public (int Count, DateTime? Made) Pending(long chat) => Report(chat) is { } t
        ? (t.Rows.Count(r => Table.IsYes(t.Get(r, "Удалить"))), System.IO.File.GetLastWriteTime(t.Path)) : (0, null);

    /// <summary>Альбом мог прийти не целиком: если новейшее сообщение из альбома, альбом один раз ждёт следующей проверки.</summary>
    public static List<MessageBase> HoldBackAlbum(List<MessageBase> got, HashSet<long> held)
    {
        if (got.Count == 0 || got.MaxBy(m => m.ID) is not Message { grouped_id: not 0 and var g } || !held.Add(g)) return got;
        var cut = got.Where(m => m is Message { grouped_id: var x } && x == g).Min(m => m.ID);
        return [.. got.Where(m => m.ID < cut)];
    }

    private async Task Step(Chat chat, Watched w, List<MessageBase> got, WatchCount n, Chat? trash, CancellationToken ct)
    {
        var files = w.Cache.Files;
        var now = Environment.TickCount64;
        var pending = new List<(Message M, Entry E, List<int> Earlier)>();
        foreach (var m in got.OrderBy(m => m.ID))
        {
            if (EntryOf(m) is not { } e) continue;
            w.Seen[m.ID] = now;
            var earlier = w.Earlier(m.ID, e).Take(Try).ToList();
            w.Add(m.ID, e);
            if (earlier.Count > 0) pending.Add(((Message)m, e, earlier));
        }
        var decided = new List<Decision>();
        if (pending.Count > 0)
        {
            // Оригиналы могли удалить вручную. Перед удалением проверяем всегда, иначе раз в 10 минут
            var need = pending.SelectMany(p => p.Earlier).Distinct().Where(i => !w.Seen.TryGetValue(i, out var at) || at != now && (n.Delete || now - at > Fresh.TotalMilliseconds)).ToList();
            var known = new Dictionary<int, MessageBase?>();
            await Fetch(chat, need, known, ([], 1), ct);
            foreach (var i in need)
                if (EntryOf(known[i]) is { } e && files.TryGetValue(i, out var old) && Match.Same(old, e, Cfg)) w.Seen[i] = now;
                else w.Remove(i);   // удалено или отредактировано
            var authors = await ProtectedAuthors(ct);
            foreach (var (m, e, earlier) in pending)
                if (earlier.FirstOrDefault(files.ContainsKey) is not 0 and var orig)
                    decided.Add(new() { M = m, E = e, Orig = orig, Why = Match.Caption(e, files[orig], Cfg.CaptionCheck) is { Length: > 0 } why ? why : Protection(chat, m, authors) });
            // Альбом удаляем, только если повторился целиком
            var ok = decided.Where(d => d.Why == "").Select(d => d.M.id).ToHashSet();
            foreach (var d in decided.Where(d => d.Why == "" && d.M.grouped_id != 0))
                if (got.Any(m => m is Message x && x.grouped_id == d.M.grouped_id && !ok.Contains(x.id))) d.Why = "часть альбома";
        }

        var delete = decided.Where(d => d.Why == "").ToList();
        if (n.Delete && Cfg.MaxDelete > 0 && n.Deleted + delete.Count > Cfg.MaxDelete)
        {
            Say($"СТОП-КРАН: за это наблюдение удалилось бы больше {Cfg.MaxDelete} сообщений. Дальше только записываю найденное.");
            n.Delete = false;
        }
        foreach (var d in decided) d.Action = d.Why != "" ? "оставлено: " + d.Why : n.Delete ? "не удалено" : Cfg.Keep == Keep.Earliest ? "удалил бы" : "найден дубль";
        try
        {
            if (n.Delete && delete.Count > 0) await DeleteNew(chat, w, delete, n, trash, ct);
        }
        finally
        {
            n.Found += decided.Count;
            foreach (var d in decided) Say($"  {d.E.Kind.Title()} {chat.Link(d.M.id)}, оригинал {chat.Link(d.Orig)}: {d.Action}.");
            var stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            Table.Append(WatchPath(chat.Id), ["Время", "Тип", "ID дубля", "ID оригинала", "Ссылка на оригинал", "Ссылка на дубль", "Размер, МБ", "Имя файла", "Действие"],
                [.. decided.Select(d => (string[])[stamp, d.E.Kind.Title(), $"{d.M.id}", $"{d.Orig}", chat.Link(d.Orig), chat.Link(d.M.id), Table.Mb(d.E.Size), d.E.Name, d.Action])], Say);
        }
        // Только теперь: при сбое выше эти сообщения прочитаются ещё раз
        w.Cache.LastId = Math.Max(w.Cache.LastId, got.Max(m => m.ID));
        w.Cache.Messages += got.Count;
    }

    private async Task DeleteNew(Chat chat, Watched w, List<Decision> delete, WatchCount n, Chat? trash, CancellationToken ct)
    {
        IDisposable? hold;
        try { hold = HoldPython(); }
        catch (PythonBusyException)
        {
            foreach (var d in delete) d.Action = "не удалено: открыта прежняя программа";
            return;
        }
        using var _ = hold;
        using var changes = await Gate.Exclusive(ct);
        var (known, origOf) = (delete.ToDictionary(d => d.M.id, d => (MessageBase?)d.M), delete.ToDictionary(d => d.M.id, d => d.Orig));
        foreach (var part in delete.Chunk(Batch))
        {
            Dictionary<int, int> copies = trash == null ? [] : await ForwardIds(chat, [.. part.Select(d => d.M.id)], trash, false, ct);
            var go = trash == null ? part : [.. part.Where(d => copies.ContainsKey(d.M.id))];
            foreach (var d in part.Except(go)) d.Action = "не удалено: не переслалось в корзину";
            if (go.Length == 0) continue;
            await DeleteBatch(chat, [.. go.Select(d => d.M.id)], known, origOf, chat, copies, trash, "наблюдение", ct);
            foreach (var d in go) { w.Remove(d.M.id); d.Action = "удалено"; }
            n.Deleted += go.Length;
        }
    }

    // ---------------------------------------------------------------- запуск по расписанию

    /// <summary>Проверка по расписанию, при AutoDelete — и удаление. Вопросов не задаёт, поэтому стоп-кран удалять не даст.</summary>
    public async Task Auto(Chat chat, CancellationToken ct)
    {
        var text = $"«{chat.Title}», проверка по расписанию.\n";
        var first = Cfg.LookFirst;
        try
        {
            text += (await Check(chat, false, ct)).Text;
            if (Cfg.AutoDelete && first)
            {
                const string look = "Это первая проверка в новой программе, поэтому ничего не удалено. Посмотрите найденное; со следующей проверки автоудаление работает.";
                Say(look);
                text += "\n\n" + look;
            }
            else if (Cfg.AutoDelete)
            {
                var (old, mine) = (_heard, new List<string>());
                _heard = mine;
                try { await DeleteReport(chat, null, ct, "по расписанию"); }
                finally { _heard = old; }
                text += "\n\n" + string.Join('\n', mine.TakeLast(6));
            }
        }
        catch (Exception e) when (e is not OperationCanceledException && !Errors.NeedsLogin(e))
        {
            if (Cfg.AutoNotify) await Notify($"{Remote.Prefix}{text}\nНе получилось: {Errors.Text(e)}.", ct);
            throw;
        }
        if (Cfg.AutoNotify) await Notify(Remote.Prefix + text, ct);
    }
}
