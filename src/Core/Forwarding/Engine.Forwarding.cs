using System.Runtime.CompilerServices;
using TL;

namespace Hub.Forwarding;

/// <param name="Sent">переслано за этот запуск</param>
/// <param name="Stopped">почему остановились раньше времени</param>
/// <param name="Account">остановка из-за аккаунта: касается всех получателей</param>
public sealed record ForwardResult(int Sent = 0, int Failed = 0, string? Stopped = null, bool Account = false);

public sealed partial class Engine
{
    /// <summary>В живом режиме альбом моложе этого ждёт следующей проверки: Telegram мог ещё не получить все его фото.</summary>
    private static readonly TimeSpan FreshAlbum = TimeSpan.FromSeconds(60);
    private const int Page = 100;

    /// <summary>Сообщения от старых к новым: после minId (или с даты from) и до maxId включительно.</summary>
    private async IAsyncEnumerable<MessageBase> History(InputPeer peer, int minId, int maxId, DateTime? from, [EnumeratorCancellation] CancellationToken ct)
    {
        var last = minId;
        // Дата нужна только для первого запроса и только если ещё ничего не прочитано
        for (var date = minId == 0 ? from : null; last < maxId; date = null)
        {
            var (offset, at) = date is { } d ? (0, d) : (last + 1, default);
            // add_offset = -100: сервер отдаёт 100 сообщений новее указанного места
            var page = await Call(() => _tg.History(peer, offset, at, -Page, Page), ct);
            var fresh = page.Where(m => m.ID > last).OrderBy(m => m.ID).ToList();
            if (fresh.Count == 0) yield break;
            foreach (var m in fresh)
            {
                if (m.ID > maxId) yield break;
                last = m.ID;
                if (m is not MessageEmpty) yield return m;
            }
        }
    }

    /// <summary>Посты по порядку: одиночные сообщения и альбомы целиком.</summary>
    private static async IAsyncEnumerable<List<MessageBase>> PostsOf(IAsyncEnumerable<MessageBase> messages)
    {
        var cur = new List<MessageBase>();
        await foreach (var m in messages)
        {
            if (cur.Count > 0 && (Album(m) == 0 || Album(m) != Album(cur[0])))
            {
                yield return cur;
                cur = [];
            }
            cur.Add(m);
        }
        if (cur.Count > 0) yield return cur;
    }

    private static long Album(MessageBase m) => (m as Message)?.grouped_id ?? 0;

    private static int? ReplySource(IEnumerable<Message> msgs) => msgs.Select(m => m.reply_to).OfType<MessageReplyHeader>()
        .Where(r => r.reply_to_msg_id != 0 && r.reply_to_peer_id == null).Select(r => (int?)r.reply_to_msg_id).FirstOrDefault();

    /// <summary>Готовит пост к отправке; при копировании — с новым текстом. null — после правки ничего не осталось.</summary>
    public static Post? MakePost(Message[] msgs, TextRules? rules, bool replies = false, Action<string>? log = null)
    {
        var post = new Post(msgs, null, replies ? ReplySource(msgs) : null);
        if (rules?.Active() != true) return post;
        // Подпись добавляем к последнему сообщению с текстом (в альбоме текст обычно у одного фото)
        var signAt = Math.Max(0, Array.FindLastIndex(msgs, m => !string.IsNullOrEmpty(m.message)));
        var changed = false;
        var edited = msgs.Select((m, i) =>
        {
            var r = TextEdit.Transform(m.message, m.entities, rules, i == signAt);
            if (i == signAt && rules.Append != "" && r.Text.Length > (HasMedia(m) ? TextEdit.CaptionMax : TextEdit.TextMax))
            {
                r = TextEdit.Transform(m.message, m.entities, rules, false);
                log?.Invoke($"#{m.id}: подпись не добавлена — текст и так слишком длинный");
            }
            changed |= r.Changed;
            return (r.Text, r.Entities);
        }).ToArray();
        if (msgs.Length == 1 && !HasMedia(msgs[0]) && string.IsNullOrWhiteSpace(edited[0].Text)) return null;
        return changed ? post with { Edited = edited } : post;
    }

    private TextRules? ActiveRules => Cfg.Copy && Cfg.Rules.Active() ? Cfg.Rules : null;
    private int BatchSize => Math.Clamp(Cfg.BatchSize, 10, 100);

    /// <summary>Читает историю от старых к новым и пересылает по ходу чтения, порциями. Альбом никогда не разрывается.</summary>
    /// <param name="quiet">не писать ничего, если нового нет (живой режим)</param>
    /// <param name="live">свежий альбом подождёт следующей проверки</param>
    public async Task<ForwardResult> Forward(Chat src, Chat dst, Filter flt, CancellationToken ct,
        int? limit = null, bool dryRun = false, bool quiet = false, bool live = false)
    {
        var key = State.Key(src, dst);
        if (!dryRun) await Recover(key, dst, ct);
        var lastId = State.LastId(key);
        var rules = ActiveRules;
        var seen = Cfg.SkipDuplicates ? Seen.For(dst.RawId) : null;
        TargetMedia? known = null;
        var headerShown = false;

        void Header()
        {
            if (headerShown) return;
            headerShown = true;
            Say($"{src.Title} → {dst.Title}: " + (lastId > 0 ? $"продолжаю после сообщения #{lastId}" : "начинаю с самого старого сообщения") + ".");
        }

        if (!quiet) Header();
        // Что придёт во время пересылки, дошлёт следующий запуск: иначе альбом, который ещё загружается, ушёл бы по частям
        var endId = (await Call(() => _tg.History(src.Peer, 0, default, 0, 1), ct)).FirstOrDefault()?.ID ?? 0;
        if (endId <= lastId)
        {
            if (!quiet) Say("Новых сообщений для пересылки нет.");
            return new();
        }
        if (!quiet)
        {
            if (dryRun) Say("Пробный прогон: ничего не пересылается, только показываю порции.");
            if (!flt.IsEmpty) Say($"Фильтр: {flt.Describe()}.");
            if (Cfg.Copy) Say("Режим: копирование (без пометки «Переслано из…»).");
        }

        var started = Environment.TickCount64;
        int sent = 0, service = 0, guarded = 0, byDate = 0, byWords = 0, dups = 0, recaptioned = 0, emptied = 0, batches = 0;
        var failed = new HashSet<int>();
        var kind = new Dictionary<int, string>();       // id → тип, для итога
        var sentTypes = new Dictionary<string, int>();
        var filtered = new Dictionary<string, int>();
        var pendingSkip = new List<(int Id, string Type)>();   // пропущено фильтром типов или как дубль, но ещё не записано
        var idMap = new Dictionary<int, int>();
        var readPos = lastId;

        void Show(string note = "")
        {
            if (quiet && !headerShown) return;
            var frac = (double)(readPos - lastId) / (endId - lastId);
            var spent = (Environment.TickCount64 - started) / 1000.0;
            var left = frac is > 0.02 and < 1 ? $", осталось ~{Fmt.Duration(spent / frac * (1 - frac))}" : "";
            _out.Progress(frac, $"{(dryRun ? "Подходит" : "Переслано")}: {sent}{left}{(note == "" ? "" : $" ({note})")}");
        }

        void Commit(int upto)
        {
            State.Last[key] = upto;
            foreach (var (id, type) in pendingSkip.Where(p => p.Id <= upto)) State.AddSkipped(key, type, id);
            pendingSkip.RemoveAll(p => p.Id <= upto);
            State.Save();
        }

        Dictionary<string, List<int>> SkippedBefore(int upto) =>
            pendingSkip.Where(p => p.Id <= upto).GroupBy(p => p.Type).ToDictionary(g => g.Key, g => g.Select(p => p.Id).ToList());

        async Task MarkRead(int maxId)
        {
            if (!Cfg.MarkRead) return;
            try { using (await Turn(ct)) await _tg.MarkRead(src.Peer, maxId).WaitAsync(TimeSpan.FromSeconds(30), ct); }
            catch (Exception e) when (!ct.IsCancellationRequested) { _log($"Не удалось отметить прочитанным: {e.Message}"); }
            catch (OperationCanceledException) { }   // прогресс уже записан, остановимся на следующем шаге
        }

        void Remember(List<Post> posts, SendResult res)
        {
            if (res.LastOk is null && res.Stop != null) return;   // из порции ничего не ушло
            var upto = res.Stop == null ? posts[^1].LastId : res.LastOk!.Value;
            var bad = res.Failed.Where(i => i <= upto).ToHashSet();
            foreach (var p in posts.Where(p => p.LastId <= upto))
            {
                var ok = p.Ids.Where(i => !bad.Contains(i)).ToList();
                sent += ok.Count;
                foreach (var i in ok) Add(sentTypes, kind.GetValueOrDefault(i, "other"));
                if (seen != null && ok.Count > 0) seen.UnionWith(p.Marks);
            }
            failed.UnionWith(bad);
            if (bad.Count > 0) State.AddFailed(key, bad);
            Commit(upto);
            if (seen != null) Seen.Save();
            if (Cfg.KeepReplies) Replies.Add(key, idMap.Where(p => p.Key <= upto).ToList());
        }

        async Task Flush(List<Post> posts)
        {
            if (posts.Count == 0) return;
            Header();
            var ids = posts.SelectMany(p => p.Ids).ToList();
            if (dryRun)
            {
                Say($"  порция {batches + 1}: {ids.Count} сообщ., #{ids[0]}–#{ids[^1]}");
                sent += ids.Count;
                foreach (var i in ids) Add(sentTypes, kind.GetValueOrDefault(i, "other"));
            }
            else
            {
                if (batches > 0)
                {
                    await Wait(Cfg.BatchPause, left => Show($"пауза между порциями: {left}"), ct);
                }
                SendResult res;
                using (await Gate.Exclusive(ct, () => Show("жду, пока закончится удаление дублей")))
                {
                    Show("отправка");
                    res = await SendPosts(key, src, dst, posts, idMap, ct, SkippedBefore, (upto, part) =>
                    {
                        if (part.Failed.Where(i => i <= upto).ToList() is { Count: > 0 } bad) State.AddFailed(key, bad);
                        Commit(upto);
                    });
                    Remember(posts, res);
                    if (!res.Unknown) Outbox.Clear(key);
                }
                if (res.LastOk is { } ok) await MarkRead(ok);
                if (res.Stop != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(res.Stop);
                _log($"{(Cfg.Copy ? "Скопировано" : "Переслано")} {ids.Count - res.Failed.Count}: #{ids[0]}..#{ids[^1]}");
            }
            batches++;
            Show();
        }

        var batch = new List<Post>();
        var batchLen = 0;
        var early = false;          // остановились раньше конца истории
        var lastDone = lastId;      // последний пост, по которому всё решено (отправлен или пропущен)
        var clear = lastId;         // то же, но до него точно ничего не ждёт отправки
        void SaveSkipped() { if (!dryRun && clear > State.LastId(key)) Commit(clear); }
        Show();
        try
        {
            var shown = 0;
            await foreach (var all in PostsOf(History(src.Peer, lastId, endId, flt.FromUtc(), ct)))
            {
                if (limit is { } max && sent + batchLen >= max) { early = true; break; }
                if (batch.Count == 0) clear = lastDone;
                readPos = all[^1].ID;
                if (++shown % 50 == 0) Show();
                if (shown % 1000 == 0) SaveSkipped();   // фильтр может пропускать тысячи сообщений подряд
                var msgs = new List<Message>();
                foreach (var m in all)
                    if (m is not Message x) service++;     // «вступил в группу», «закреплено»
                    else if (x.flags.HasFlag(Message.Flags.noforwards)) guarded++;
                    else msgs.Add(x);
                if (msgs.Count == 0) { lastDone = readPos; continue; }
                if (flt.TooNew(msgs[0].date)) { readPos = lastDone; break; }   // дальше только ещё более новые
                if (flt.TooOld(msgs[0].date)) { byDate++; lastDone = readPos; continue; }
                if (flt.HasWords && !flt.TextOk(string.Join(" ", msgs.Select(m => m.message)))) { byWords++; lastDone = readPos; continue; }

                var parts = new List<Message>();
                foreach (var m in msgs)
                {
                    var t = MsgTypes.Of(m);
                    if (!flt.Types.Contains(t)) { Add(filtered, t); pendingSkip.Add((m.id, t)); continue; }
                    kind[m.id] = t;
                    parts.Add(m);
                }
                if (parts.Count == 0) { lastDone = readPos; continue; }
                // Свежий альбом (даже если пока пришла только его первая часть) ждёт следующей проверки
                if (live && Album(all[^1]) != 0 && DateTime.UtcNow - all[^1].Date < FreshAlbum) { early = true; break; }
                var again = false;   // всё уже есть, но подпись новая
                if (seen != null)
                {
                    known ??= await MeetTarget(dst, seen, ct);
                    // Альбом, где новое хоть что-то, уходит целиком: по частям его не собрать
                    var news = parts.Select(m => known.Of(m, rules)).ToList();
                    if (news.All(n => n == Novelty.Repeat))
                    {
                        dups += parts.Count;
                        pendingSkip.AddRange(parts.Select(m => (m.id, State.DupKind)));
                        lastDone = readPos;
                        continue;
                    }
                    again = !news.Contains(Novelty.New);
                }
                if (MakePost([.. parts], rules, Cfg.KeepReplies, _log) is not { } post) { emptied++; lastDone = readPos; continue; }
                var n = parts.Count;
                if (limit is { } lim && sent + batchLen > 0 && sent + batchLen + n > lim) { early = true; break; }
                if (batch.Count > 0 && batchLen + n > BatchSize)
                {
                    await Flush(batch);
                    (batch, batchLen) = ([], 0);
                }
                batch.Add(post);
                batchLen += n;
                known?.Queue(post);
                if (again) recaptioned++;
                lastDone = readPos;
            }
            await Flush(batch);
            // Всё прочитано: запоминаем место, чтобы не перечитывать пропущенное в конце
            if (!early) readPos = endId;
            if (!early && !dryRun && lastDone > State.LastId(key))
            {
                Commit(lastDone);
                await MarkRead(lastDone);
            }
        }
        catch (StopForwardingException e)
        {
            _out.EndProgress();
            Header();
            Say($"Пересылка ОСТАНОВЛЕНА: {e.Message}.");
            Say($"Переслано за этот запуск: {sent}. Прогресс сохранён до сообщения #{State.LastId(key)}. "
                + "Проверьте получателя и запустите пересылку снова: она продолжится с этого места.");
            if (failed.Count > 0) Say($"Не удалось отправить: {failed.Count}, их можно дослать.");
            return new(sent, failed.Count, e.Message, e.Account);
        }
        catch (Exception e) when (e is not SaveException)
        {
            if (batch.Count == 0) clear = lastDone;
            SaveSkipped();   // и при «Стоп», и при сбое: пропущенное не читаем заново
            throw;
        }
        Show();
        _out.EndProgress();
        if (quiet && !headerShown) return new();

        void Note(int n, string text) { if (n > 0) Say($"  {text}: {n}"); }
        Note(service, "пропущено служебных (вход и выход участников, закрепы и т. п.)");
        Note(guarded, "пропущено с запретом пересылки");
        Note(byDate, "пропущено постов по дате");
        Note(byWords, "пропущено постов по словам");
        if (filtered.Count > 0) Say($"  пропущено фильтром типов: {MsgTypes.Counts(filtered)}");
        Note(dups, "пропущено дублей (это медиа уже есть в получателе; если нет, выберите «Дослать пропущенные»)");
        Note(recaptioned, "повторов с новой подписью (не пропускаются, чтобы не потерять текст)");
        Note(emptied, "пропущено текстовых, от которых после правки ничего не осталось");
        if (sentTypes.Count > 0) Say($"  {(dryRun ? "подходит" : "переслано")} по типам: {MsgTypes.Counts(sentTypes)}");
        if (dryRun) Say($"Пробный прогон закончен: было бы переслано {sent}, порций: {batches}.");
        else if (sent + failed.Count == 0) Say("Подходящих новых сообщений нет.");
        else Say($"Готово за {Fmt.Duration((Environment.TickCount64 - started) / 1000.0)}: переслано {sent}"
                 + (failed.Count > 0 ? $", не удалось {failed.Count} (их можно дослать)." : "."));
        return new(sent, failed.Count);
    }

    private static void Add(Dictionary<string, int> d, string key) => d[key] = d.GetValueOrDefault(key) + 1;

    // ---------------------------------------------------------------- порция, ответа на которую не дождались

    private static readonly TimeSpan ClockError = TimeSpan.FromMinutes(30);   // часы ПК могут отставать от Telegram или спешить

    /// <summary>Прошлый запуск закрылся, не узнав, дошла ли порция. Ищем её в получателе: дошла — идём дальше,
    /// не дошла — она уйдёт обычным порядком.</summary>
    private async Task Recover(string key, Chat dst, CancellationToken ct)
    {
        if (Outbox.Find(key) is not { } p) return;
        Say("В прошлый раз программа не дождалась ответа Telegram. Проверяю, дошла ли последняя порция…");
        var known = p.Prints.Where(x => x != "" && !x.EndsWith(':') || !p.Copy).ToHashSet();
        var found = new HashSet<string>();
        if (known.Count > 0)
            // До самого конца: порция могла прийти и намного позже, например после сна компьютера
            await foreach (var m in History(dst.Peer, 0, int.MaxValue - 1, p.At - ClockError, ct))
            {
                if (m is Message x && (p.Copy || x.fwd_from != null) && Outbox.Print(x, p.Copy) is var print && known.Contains(print)) found.Add(print);
                if (found.Count == known.Count) break;
            }
        // Запрос выполняется целиком: у пересланных дата оригинала точная, хватит и одного; у копий сверяем все
        var arrived = known.Count > 0 && (p.Copy ? found.Count == known.Count : found.Count > 0);
        if (known.Count > 0 && !arrived) Say("Порция не дошла, отправлю её сейчас.");
        else
        {
            foreach (var (type, ids) in p.Skipped) foreach (var id in ids) State.AddSkipped(key, type, id);
            foreach (var id in p.Ids) foreach (var kind in State.Kinds) State.Forget(key, kind, id);
            if (known.Count == 0) State.AddFailed(key, p.Ids);
            State.Last[key] = Math.Max(State.LastId(key), p.Ids[^1]);
            if (arrived && Cfg.SkipDuplicates)
            {
                Seen.For(dst.RawId).UnionWith(known.Select(x => p.Copy ? x : x[(x.IndexOf(':') + 1)..]).Where(x => x is ['p' or 'd', ..]));
                Seen.Save();
            }
            State.Save();
            Say(arrived ? $"Порция дошла: сообщений {p.Ids.Length}, до #{p.Ids[^1]}. Второй раз не отправляю."
                : $"Не могу узнать, дошли ли #{p.Ids[0]}–#{p.Ids[^1]}. Чтобы не было повтора, не отправляю их. Проверьте получателя: если их нет, нажмите «Дослать пропущенные».");
        }
        Outbox.Clear(key);
    }

    // ---------------------------------------------------------------- досылка пропущенных

    public static List<List<Post>> Chunks(IEnumerable<Post> posts, int size)
    {
        var o = new List<List<Post>>();
        var n = 0;
        foreach (var p in posts)
        {
            if (o.Count > 0 && n + p.Ids.Length <= size) { o[^1].Add(p); n += p.Ids.Length; }
            else { o.Add([p]); n = p.Ids.Length; }
        }
        return o;
    }

    /// <summary>Досылает пропущенное: kinds — коды типов, State.DupKind или State.FailedKind.</summary>
    public async Task Resend(Chat src, Chat dst, IReadOnlyCollection<string> kinds, CancellationToken ct)
    {
        using var _ = Awake();
        dst = await FreshTarget(dst, ct);
        if (!Ready(src, dst)) return;
        var key = State.Key(src, dst);
        await Recover(key, dst, ct);
        var kindOf = new Dictionary<int, string>();
        foreach (var (kind, ids) in State.Resendable(key).Where(k => kinds.Contains(k.Key)))
            foreach (var id in ids) kindOf.TryAdd(id, kind);
        if (kindOf.Count == 0) { Say("Досылать нечего."); return; }
        Say($"Досылаю в «{dst.Title}» {kindOf.Count} сообщ. от старых к новым. Они окажутся после уже пересланных.");

        void Forget(IEnumerable<int> ids) { foreach (var i in ids) State.Forget(key, kindOf[i], i); }

        var msgs = new List<Message>();
        foreach (var part in kindOf.Keys.Order().Chunk(100))
        {
            var got = (await Call(() => _tg.ById(src.Peer, part), ct)).OfType<Message>().Where(m => kindOf.ContainsKey(m.id)).OrderBy(m => m.id).ToList();
            Forget(part.Except(got.Select(m => m.id)));   // удалены в источнике
            msgs.AddRange(got);
            _out.Status($"Читаю сообщения: {msgs.Count}…");
        }
        State.Save();
        if (msgs.Count < kindOf.Count) Say($"Удалены в источнике, досылать нечего: {kindOf.Count - msgs.Count}.");

        var posts = new List<Post>();
        var rules = ActiveRules;
        for (var i = 0; i < msgs.Count;)
        {
            var n = 1;
            while (msgs[i].grouped_id != 0 && i + n < msgs.Count && msgs[i + n].grouped_id == msgs[i].grouped_id) n++;
            var part = msgs.GetRange(i, n).ToArray();
            if (MakePost(part, rules, Cfg.KeepReplies, _log) is { } p) posts.Add(p);
            else Forget(part.Select(m => m.id));
            i += n;
        }
        int done = 0, total = posts.Sum(p => p.Ids.Length), failed = 0;
        var map = new Dictionary<int, int>();
        foreach (var chunk in Chunks(posts, BatchSize))
        {
            if (done > 0)
            {
                await Wait(Cfg.BatchPause, left => _out.Progress((double)done / total, $"Дослано: {done - failed} (пауза между порциями: {left})"), ct);
            }
            _out.Progress((double)done / total, $"Дослано: {done - failed} (отправка)");
            using var changes = await Gate.Exclusive(ct, () => _out.Status("Жду, пока закончится удаление дублей…"));
            var res = await SendPosts(key, src, dst, chunk, map, ct, upto => [], (upto, part) =>
            {
                Forget(chunk.Where(p => p.LastId <= upto && !part.Failed.Contains(p.Ids[0])).SelectMany(p => p.Ids));
                State.Save();
            });
            var upto = res.Stop == null ? chunk[^1].LastId : res.LastOk ?? 0;
            var bad = res.Failed.ToHashSet();
            var ok = chunk.Where(p => p.LastId <= upto && !bad.Contains(p.Ids[0])).ToList();
            Forget(ok.SelectMany(p => p.Ids));
            foreach (var i in bad.Where(i => kindOf[i] != State.FailedKind)) State.Forget(key, kindOf[i], i);
            if (bad.Count > 0) State.AddFailed(key, bad);
            State.Save();
            if (!res.Unknown) Outbox.Clear(key);
            if (Cfg.SkipDuplicates)
            {
                Seen.For(dst.RawId).UnionWith(ok.SelectMany(p => p.Marks));
                Seen.Save();
            }
            if (Cfg.KeepReplies) Replies.Add(key, map.ToList());
            done += chunk.Sum(p => p.Ids.Length);
            failed += bad.Count;
            if (res.Stop is StopForwardingException stop)
            {
                Say($"Досылка ОСТАНОВЛЕНА: {stop.Message}. Недосланные остались в списке.");
                return;
            }
            if (res.Stop != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(res.Stop);
        }
        _out.EndProgress();
        Say($"Дослано: {done - failed}" + (failed > 0 ? $", не удалось: {failed} (остались в списке)." : "."));
    }

    // ---------------------------------------------------------------- что уже есть в получателе

    private const int CatchUp = 20_000;   // столько сообщений получателя дочитываем сами, это около двух минут
    private readonly Dictionary<long, (DateTime At, long Size, Dedup.KnownFiles? Files)> _files = [];
    private readonly HashSet<long> _warned = [];

    /// <summary>База «Дубликатов» этого чата. Перечитывается, когда файл изменился.</summary>
    private Dedup.KnownFiles? FilesOf(Chat dst)
    {
        var file = new FileInfo(_scans.PathOf(dst.Id));
        if (!file.Exists) return null;
        var (at, size) = (file.LastWriteTimeUtc, file.Length);
        if (_files.TryGetValue(dst.Id, out var old) && (old.At, old.Size) == (at, size)) return old.Files;
        _out.Status("Читаю список файлов получателя…");
        var files = _scans.Known(dst.Id);
        _files[dst.Id] = (at, size, files);
        return files;
    }

    /// <summary>Сверка с получателем: база «Дубликатов» и то, что появилось после неё, откуда бы оно ни пришло.</summary>
    private async Task<TargetMedia> MeetTarget(Chat dst, HashSet<string> seen, CancellationToken ct)
    {
        var files = FilesOf(dst);
        var (from, at) = Seen.LearnedPart(dst.RawId);
        var last = files?.LastId ?? 0;
        var hole = at > 0 && last < from;   // «Проверить всё заново» ещё не дошла до прежнего места
        if (last > at) (from, at) = (last, last);
        var top = (await Call(() => _tg.History(dst.Peer, 0, default, 0, 1), ct)).FirstOrDefault()?.ID ?? 0;
        var far = top - at > CatchUp && await Call(() => _tg.Count(dst.Peer), ct) > CatchUp;
        if ((far || hole) && _warned.Add(dst.Id))
            Say($"Получатель «{dst.Title}» просмотрен не весь, часть повторов может пройти. Проверьте его на вкладке «Дубликаты» или нажмите «Запомнить медиа получателя».");
        if (!far && top > at) await Learn(dst, seen, from, at, top, ct);
        return new(seen, files);
    }

    /// <summary>Читает получателя после at и до top и запоминает медиа с подписями. Возвращает, сколько сообщений просмотрено.</summary>
    private async Task<int> Learn(Chat dst, HashSet<string> seen, int from, int at, int top, CancellationToken ct)
    {
        var n = 0;
        try
        {
            await foreach (var m in History(dst.Peer, at, top, null, ct))
            {
                if (m is Message x) seen.UnionWith(SeenMedia.Marks(x, x.message));
                at = m.ID;
                if (++n % 500 == 0) _out.Status($"Просмотрено сообщений получателя: {n}");
                if (n % 5000 == 0) Seen.SaveLearned(dst.RawId, from, at);
            }
        }
        finally { Seen.SaveLearned(dst.RawId, from, at); }   // и при «Стоп»
        return n;
    }

    /// <summary>Запоминает медиа, которые уже есть в получателе, чтобы не присылать их повторно. Только чтение.</summary>
    public async Task LearnMedia(Chat dst, CancellationToken ct)
    {
        using var _ = Awake();
        Say($"Просматриваю историю «{dst.Title}» и запоминаю фото, видео и файлы…");
        var seen = Seen.For(dst.RawId);
        var last = FilesOf(dst)?.LastId ?? 0;
        var (from, at) = Seen.LearnedPart(dst.RawId);
        if (last > at || last < from) (from, at) = (last, last);   // дальше известное из «Дубликатов» или между ними пробел
        if (at > 0) Say($"Начало уже известно, продолжаю после сообщения #{at}.");
        var before = seen.Count(IsFile);
        var n = await Learn(dst, seen, from, at, int.MaxValue - 1, ct);
        Say($"Готово: просмотрено {n}, запомнено новых медиа: {seen.Count(IsFile) - before}.");

        static bool IsFile(string mark) => mark[0] is 'p' or 'd' && !mark.Contains('#');
    }
}
