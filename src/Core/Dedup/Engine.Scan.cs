using System.Runtime.CompilerServices;
using TL;

namespace Hub.Dedup;

public sealed partial class Engine
{
    private const int Page = 100;

    /// <summary>Страницы сообщений от старых к новым: после minId и до maxId включительно.</summary>
    private async IAsyncEnumerable<List<MessageBase>> History(InputPeer peer, int minId, int maxId, [EnumeratorCancellation] CancellationToken ct)
    {
        for (var last = minId; last < maxId;)
        {
            var from = last;
            // add_offset = -100: сервер отдаёт 100 сообщений новее указанного места
            var page = await Call(() => _tg.History(peer, from + 1, -Page, Page), ct);
            var fresh = page.Where(m => m.ID > last).OrderBy(m => m.ID).ToList();
            if (fresh.Count == 0) yield break;
            last = fresh[^1].ID;
            yield return [.. fresh.Where(m => m.ID <= maxId && m is not MessageEmpty)];
            await Delay(TimeSpan.FromSeconds(Cfg.HistoryWait), ct);
        }
    }

    private async Task<int> TopId(InputPeer peer, CancellationToken ct) => (await Call(() => _tg.History(peer, 0, 0, 1), ct)).FirstOrDefault()?.ID ?? 0;

    /// <summary>Дочитывает новые сообщения в кэш. Fresh — прочитанные только что, они точно на месте.</summary>
    private async Task<(Cache Cache, HashSet<int> Fresh)> Scan(Chat chat, bool full, CancellationToken ct, Dictionary<int, Guard>? guards = null)
    {
        var store = Store;
        var cache = full ? new Cache { Reset = true } : store.Load(chat.Id);
        Say(cache.LastId > 0 ? $"Известно файлов: {cache.Files.Count}, просмотрено до сообщения № {cache.LastId}. Читаю новые…"
            : "Читаю всю историю группы, от старых к новым. Прерванное чтение потом продолжится с того же места.");
        var (start, top) = (cache.LastId, await TopId(chat.Peer, ct));
        var (seen, found, fresh) = (0, 0, new HashSet<int>());
        var began = Environment.TickCount64;
        var saved = began;
        try
        {
            await foreach (var page in History(chat.Peer, cache.LastId, int.MaxValue - 1, ct))
            {
                foreach (var m in page)
                {
                    seen++;
                    cache.LastId = m.ID;
                    cache.Messages++;
                    if (EntryOf(m) is not { } e) continue;
                    found++;
                    cache.Files[m.ID] = e;
                    fresh.Add(m.ID);
                    if (guards != null && GuardOf(chat, m) is { } g) guards[m.ID] = g;
                }
                if (top > start) Note($"Прочитано новых сообщений: {seen}, файлов: {found}", cache.LastId - start, top - start, began);
                if (Environment.TickCount64 - saved < Cfg.SaveEvery * 1000) continue;
                store.Save(chat.Id, cache);
                saved = Environment.TickCount64;
            }
        }
        finally { store.Save(chat.Id, cache); }   // и при «Стоп»: прочитанное не пропадает
        Say($"Новых сообщений: {seen}, новых файлов: {found} (за {Fmt.Duration((Environment.TickCount64 - began) / 1000.0)}).");
        if (cache.TextSince > 0 && Cfg.Types.Any(k => k.IsText()))
            Say($"Ссылки и тексты известны только с сообщения № {cache.TextSince}. Чтобы сравнить и более старые, один раз сделайте «Проверить всё заново».");
        return (cache, fresh);
    }

    private void Note(string text, double done, double total, long began)
    {
        var part = total <= 0 ? 1 : Math.Clamp(done / total, 0, 1);
        var left = part is > 0 and < 1 ? (Environment.TickCount64 - began) / 1000.0 / part * (1 - part) : 0;
        _out.Progress(part, left >= 1 ? $"{text} ({part:P0}, осталось ~{Fmt.Duration(left)})" : text);
    }

    // ---------------------------------------------------------------- чтение по номерам

    /// <summary>Делит id на участки, которые быстрее прочитать историей, и остаток для запроса по номерам. Telegram отдаёт
    /// по номерам раз в десять медленнее, чем подряд.</summary>
    public static (List<List<int>> History, List<int> ById) PlanFetch(IReadOnlyList<int> ids, int[] all, double factor)
    {
        if (ids.Count < 2 || all.Length == 0) return ([], [.. ids]);
        int At(int id) => Array.BinarySearch(all, id) is var i && i < 0 ? ~i : i;   // сколько известных id меньше данного
        double Count(int a, int b) => (At(b + 1) - At(a)) * factor;
        var parts = new List<List<int>> { new() { ids[0] } };
        for (var i = 1; i < ids.Count; i++)
        {
            if (Count(ids[i - 1] + 1, ids[i] - 1) > 100) parts.Add([]);
            parts[^1].Add(ids[i]);
        }
        var (history, rest) = (new List<List<int>>(), new List<int>());
        foreach (var p in parts)
        {
            if (Math.Ceiling(Math.Max(Count(p[0], p[^1]), p.Count) / 100) <= p.Count / 10.0) history.Add(p);
            else rest.AddRange(p);
        }
        return (history, rest);
    }

    /// <summary>Читает сообщения, которых ещё нет в known. Удалённые получают null — так заодно видно, что их нет.</summary>
    private async Task Fetch(Chat chat, IEnumerable<int> ids, Dictionary<int, MessageBase?> known, (int[] Ids, double Factor) index, CancellationToken ct)
    {
        var missing = ids.Where(i => !known.ContainsKey(i)).Distinct().Order().ToList();
        if (missing.Count == 0) return;
        var (history, byId) = PlanFetch(missing, index.Ids, index.Factor);
        var (done, began) = (0, Environment.TickCount64);
        void Tell(int n) => Note($"Сверяю сообщения: {done += n} из {missing.Count}", done, missing.Count, began);
        foreach (var part in history)
        {
            var want = part.ToHashSet();
            await foreach (var page in History(chat.Peer, part[0] - 1, part[^1], ct))
                foreach (var m in page)
                    if (want.Contains(m.ID)) known[m.ID] = m;
            foreach (var i in part) known.TryAdd(i, null);
            Tell(part.Count);
        }
        foreach (var chunk in byId.Chunk(Page))
        {
            var got = await Call(() => _tg.ById(chat.Peer, chunk), ct);
            foreach (var i in chunk) known[i] = null;
            foreach (var m in got) if (m is not (null or MessageEmpty) && known.ContainsKey(m.ID)) known[m.ID] = m;
            Tell(chunk.Length);
        }
    }

    private static (int[], double) IndexOf(Cache c) => ([.. c.Files.Keys.Order()], c.Factor);

    /// <summary>Обновляет записи по только что прочитанным сообщениям. Возвращает, сколько пропало или изменилось до неузнаваемости.</summary>
    private int Apply(FileMap files, IEnumerable<int> ids, Dictionary<int, MessageBase?> known)
    {
        var gone = 0;
        foreach (var i in ids)
        {
            if (!files.TryGetValue(i, out var old) || !known.TryGetValue(i, out var m)) continue;
            if (EntryOf(m) is not { } e || e.Kind.IsText() != old.Kind.IsText()) { files.Remove(i); gone++; }
            else if (e != old) files[i] = e;
        }
        return gone;
    }
}
