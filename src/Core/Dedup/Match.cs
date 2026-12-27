namespace Hub.Dedup;

/// <summary>Ключ первой, грубой группировки.</summary>
public readonly record struct CoarseKey(Kind Kind, long A, int Dur, string Name);

/// <summary>Что с дублем делать: удалить (Why пусто) или почему нет.</summary>
public sealed class Planned(int dup, int orig, string why)
{
    public const string OwnCaption = "у дубля своя подпись", KeptByUser = "оставлено вами", PartOfAlbum = "часть альбома (повторяется не весь альбом)",
        SameAlbum = "оригинал в том же альбоме",
        Stays = "останется: ";   // начало пометки у защищённых: дальше причина
    public int Dup => dup;
    public int Orig => orig;
    public string Why { get; set; } = why;
}

/// <summary>Правила сравнения. Одинаковый размер сам по себе не признак дубля: так можно удалить тысячи разных фото.</summary>
public static class Match
{
    public const int AlbumMax = 10;   // в альбоме не больше 10 сообщений, они идут подряд

    /// <summary>Сверить содержимое нечем: у голосовых, музыки, файлов и стикеров нет ни разрешения с превью, ни уникальных имён.
    /// Размер, длительность и имя совпадают и у разных, поэтому дубль здесь только тот же файл Telegram.</summary>
    public static bool OnlyById(Kind k) => k.IsText() || k is Kind.Voice or Kind.Audio or Kind.Sticker or Kind.Document;

    public static CoarseKey Key(Entry e, bool loose) =>
        // Одна и та же ссылка бывает под каждым постом: у ссылок сравниваем и текст
        !loose || OnlyById(e.Kind) ? new(e.Kind, e.Fid, 0, e.Kind == Kind.Link ? e.Caption : "")
        : e.Kind == Kind.Photo ? new(e.Kind, e.Size, 0, "")
        : new(e.Kind, e.Size, e.Dur, "");

    /// <summary>Два фото одного размера в байтах — одна и та же картинка?</summary>
    public static bool Photos(Entry a, Entry b, int maxDist) =>
        a.Fid == b.Fid
        || a.IsFull && b.IsFull && a.W != 0 && a.W == b.W && a.H == b.H && a.Ph is { } x && b.Ph is { } y && Preview.Distance(x, y) <= maxDist;

    /// <summary>Два файла с одинаковым грубым ключом — один и тот же файл?</summary>
    public static bool FilesEqual(Entry a, Entry b, Settings s)
    {
        if (a.Kind == Kind.Photo) return Photos(a, b, s.PhotoHashDist);
        if (a.Fid == b.Fid || !a.IsFull || !b.IsFull) return true;
        if (a.W != 0 && b.W != 0 && (a.W != b.W || a.H != b.H)) return false;
        return a.Ph is not { } x || b.Ph is not { } y || Preview.Distance(x, y) <= s.VideoHashDist;
    }

    /// <summary>Две записи — один и тот же файл по нынешним правилам? Для перепроверки пар перед удалением.</summary>
    public static bool Same(Entry? a, Entry? b, Settings s) =>
        a != null && b != null && a.Kind == b.Kind
        && (Key(a, false) == Key(b, false) || !OnlyById(a.Kind) && Key(a, true) == Key(b, true) && FilesEqual(a, b, s));

    /// <summary>Группы одинаковых сообщений: id по возрастанию. Одиночные тоже (для статистики).</summary>
    public static List<List<int>> Groups(IReadOnlyDictionary<int, Entry> files, HashSet<Kind> kinds, bool loose, Settings s)
    {
        var coarse = new Dictionary<CoarseKey, List<int>>();
        foreach (var (id, e) in files)
        {
            if (!kinds.Contains(e.Kind)) continue;
            var key = Key(e, loose);
            if (!coarse.TryGetValue(key, out var list)) coarse[key] = list = [];
            list.Add(id);
        }
        var o = new List<List<int>>(coarse.Count);
        foreach (var (key, ids) in coarse)
        {
            ids.Sort();
            if (loose && !OnlyById(key.Kind) && ids.Count > 1) o.AddRange(Split(ids, files, s));
            else o.Add(ids);
        }
        return o;
    }

    /// <summary>Делит грубую группу на группы настоящих дублей. Каждый дубль совпал с самим оригиналом, а не с другим дублем:
    /// первое видео бывает похоже на второе, а второе на третье, хотя первое и третье разные.</summary>
    private static IEnumerable<List<int>> Split(List<int> ids, IReadOnlyDictionary<int, Entry> files, Settings s)
    {
        for (var left = ids; left.Count > 0;)
        {
            var keep = PickKeep(left, files, s.Keep);
            var same = left.ToLookup(i => i == keep || FilesEqual(files[keep], files[i], s));
            yield return [.. same[true]];
            left = [.. same[false]];
        }
    }

    /// <summary>Старые записи фото без разрешения и превью, у которых есть фото того же размера: их нужно дочитать.</summary>
    public static List<int> PhotosToFill(IReadOnlyDictionary<int, Entry> files, HashSet<Kind> kinds, bool loose) =>
        !loose || !kinds.Contains(Kind.Photo) ? []
        : [.. files.Where(f => f.Value.Kind == Kind.Photo).GroupBy(f => f.Value.Size).Where(g => g.Count() > 1)
            .SelectMany(g => g).Where(f => !f.Value.IsFull).Select(f => f.Key).Order()];

    /// <summary>Кому из дублей надо узнать номер альбома: тем, у кого он неизвестен, а у дублей из альбомов — и соседям.</summary>
    public static List<int> AlbumsToFill(IEnumerable<int> dups, IReadOnlyDictionary<int, Entry> files)
    {
        var need = new SortedSet<int>();
        foreach (var id in dups)
        {
            var gid = files[id].Gid;
            if (gid == null) need.Add(id);
            else if (gid != 0)
                for (var n = id - AlbumMax + 1; n < id + AlbumMax; n++)
                    if (files.TryGetValue(n, out var e) && e.Gid == null) need.Add(n);
        }
        return [.. need];
    }

    public static int PickKeep(IEnumerable<int> ids, IReadOnlyDictionary<int, Entry> files, Keep keep) => keep switch
    {
        Keep.Newest => ids.Max(),
        Keep.Largest => ids.OrderByDescending(i => files[i].Size).ThenBy(i => i).First(),
        _ => ids.Min(),
    };

    /// <summary>Решает, что удалять. Альбом удаляется, только если повторился целиком: иначе в нём остались бы дыры.</summary>
    public static List<Planned> Plan(IEnumerable<List<int>> groups, IReadOnlyDictionary<int, Entry> files, Keep keep, bool checkCaptions)
    {
        var o = new List<Planned>();
        foreach (var ids in groups.Where(g => g.Count > 1))
        {
            var orig = PickKeep(ids, files, keep);
            foreach (var dup in ids.Where(i => i != orig)) o.Add(new(dup, orig, Caption(files[dup], files[orig], checkCaptions)));
        }
        Albums(o, files, Planned.PartOfAlbum, (gid, orig) => files.TryGetValue(orig, out var e) && e.Gid == gid);
        return o;
    }

    public static string Caption(Entry dup, Entry orig, bool check) => check && dup.Caption != "" && dup.Caption != orig.Caption ? Planned.OwnCaption : "";

    private static void Albums(List<Planned> plan, IReadOnlyDictionary<int, Entry> files, string part, Func<long, int, bool> sameAlbum)
    {
        var ok = plan.Where(p => p.Why == "").Select(p => p.Dup).ToHashSet();
        var albums = files.Where(f => f.Value.Gid is { } g && g != 0).ToLookup(f => f.Value.Gid!.Value, f => f.Key);
        foreach (var p in plan)
        {
            if (p.Why != "" || files[p.Dup].Gid is not { } g || g == 0) continue;
            if (!albums[g].All(ok.Contains)) p.Why = part;
            else if (sameAlbum(g, p.Orig)) p.Why = Planned.SameAlbum;
        }
    }

    /// <summary>Какие сообщения можно удалить, не потеряв ни одной подписи: такая же подпись есть у копии того же файла, которая останется.</summary>
    /// <param name="groups">группы копий: все сообщения, которые сейчас на месте, вместе с оригиналом</param>
    /// <param name="units">что удаляется только вместе: отдельные сообщения и целые альбомы</param>
    /// <param name="leaving">уже отмеченные к удалению: на их подписи рассчитывать нельзя</param>
    /// <param name="captions">отпечатки подписей; у кого подпись неизвестна, того здесь нет</param>
    /// <returns>сообщение → копия, у которой остаётся его текст</returns>
    public static Dictionary<int, int> TextSafe(IReadOnlyDictionary<int, List<int>> groups, IEnumerable<IReadOnlyList<int>> units, IReadOnlySet<int> leaving, IReadOnlyDictionary<int, string> captions)
    {
        var groupOf = groups.SelectMany(g => g.Value.Select(id => (id, g.Key))).DistinctBy(x => x.id).ToDictionary(x => x.id, x => x.Key);
        // В каждой группе: подпись → у кого она останется
        var left = new Dictionary<(int Group, string Caption), SortedSet<int>>();
        foreach (var (id, group) in groupOf)
        {
            if (leaving.Contains(id) || !captions.TryGetValue(id, out var c)) continue;
            if (!left.TryGetValue((group, c), out var set)) left[(group, c)] = set = [];
            set.Add(id);
        }
        // Без подписи терять нечего: хватит любой копии, поэтому помним оригинал
        SortedSet<int>? Same(int id) => groupOf.TryGetValue(id, out var g) && captions.TryGetValue(id, out var c) ? left.GetValueOrDefault((g, c)) : null;
        var o = new List<int>();
        foreach (var unit in units.OrderByDescending(u => u.Max()))   // уходят более поздние, остаются более ранние
        {
            if (unit.Any(i => leaving.Contains(i) || Same(i) == null)) continue;
            foreach (var i in unit) Same(i)!.Remove(i);
            if (unit.All(i => captions[i] == "" || Same(i)!.Count > 0)) o.AddRange(unit);
            else foreach (var i in unit) Same(i)!.Add(i);
        }
        return o.ToDictionary(i => i, i => captions[i] == "" ? groupOf[i] : Same(i)!.Min);
    }

    // ---------------------------------------------------------------- дубли из другой группы

    private const int CrossTry = 3;   // сколько копий в источнике держать про запас: вдруг первую удалили

    /// <summary>Id в выбранной группе → копии в источнике, самые ранние первыми.</summary>
    public static Dictionary<int, List<int>> Cross(IReadOnlyDictionary<int, Entry> target, IReadOnlyDictionary<int, Entry> source, HashSet<Kind> kinds, bool loose, Settings s)
    {
        var index = source.Where(f => kinds.Contains(f.Value.Kind)).OrderBy(f => f.Key).ToLookup(f => Key(f.Value, loose), f => f.Key);
        var o = new Dictionary<int, List<int>>();
        foreach (var (id, e) in target)
        {
            if (!kinds.Contains(e.Kind)) continue;
            var found = index[Key(e, loose)].Where(a => !loose || OnlyById(e.Kind) || FilesEqual(e, source[a], s)).Take(CrossTry).ToList();
            if (found.Count > 0) o[id] = found;
        }
        return o;
    }

    public static List<Planned> PlanCross(IReadOnlyDictionary<int, int> origOf, IReadOnlyDictionary<int, Entry> target, IReadOnlyDictionary<int, Entry> source, bool checkCaptions)
    {
        var o = origOf.OrderBy(p => p.Key).Select(p => new Planned(p.Key, p.Value, Caption(target[p.Key], source[p.Value], checkCaptions))).ToList();
        Albums(o, target, "часть альбома (в источнике есть не весь альбом)", (_, _) => false);
        return o;
    }

    // ---------------------------------------------------------------- похожие фото

    /// <summary>Класс пропорций (шаг 5 %): похожими считаются только фото с близкими пропорциями.</summary>
    public static int? Aspect(Entry e) => e.W is > 0 && e.H > 0 ? (int)Math.Round(20.0 * e.W.Value / e.H) : null;

    /// <summary>Группы, где каждый похож на каждого: отпечатки отличаются не больше чем на maxDist бит, пропорции — не больше чем на шаг.
    /// Отпечаток делится на maxDist + 1 кусков: у похожих хотя бы один совпадает, поэтому сравнивать каждый с каждым не нужно.</summary>
    public static List<List<int>> Similar(IReadOnlyList<(int Id, int Slot, ulong Hash)> items, int maxDist, CancellationToken ct = default)
    {
        var chunks = new (int Shift, ulong Mask)[maxDist + 1];
        for (var (k, at) = (0, 0); k < chunks.Length; k++)
        {
            var width = (64 - at) / (chunks.Length - k);
            chunks[k] = (at, width == 64 ? ulong.MaxValue : (1UL << width) - 1);
            at += width;
        }
        var buckets = new Dictionary<(int Slot, int Chunk, ulong Value), List<int>>();
        for (var n = 0; n < items.Count; n++)
            for (var k = 0; k < chunks.Length; k++)
            {
                var key = (items[n].Slot, k, items[n].Hash >> chunks[k].Shift & chunks[k].Mask);
                if (!buckets.TryGetValue(key, out var list)) buckets[key] = list = [];
                list.Add(n);
            }
        var near = new Dictionary<int, HashSet<int>>();
        void Link(int a, int b)
        {
            if (!near.TryGetValue(a, out var set)) near[a] = set = [];
            set.Add(b);
        }
        for (var n = 0; n < items.Count; n++)
        {
            if (n % 1000 == 0) ct.ThrowIfCancellationRequested();
            var (id, slot, hash) = items[n];
            for (var d = slot - 1; d <= slot + 1; d++)
                for (var k = 0; k < chunks.Length; k++)
                {
                    if (!buckets.TryGetValue((d, k, hash >> chunks[k].Shift & chunks[k].Mask), out var list)) continue;
                    foreach (var j in list)
                        if (j > n && Preview.Distance(hash, items[j].Hash) <= maxDist) { Link(id, items[j].Id); Link(items[j].Id, id); }
                }
        }
        var taken = new HashSet<int>();
        var o = new List<List<int>>();
        // Центр — файл с наибольшим числом похожих, при равенстве более ранний
        foreach (var id in near.Keys.OrderByDescending(i => near[i].Count).ThenBy(i => i))
        {
            if (taken.Contains(id)) continue;
            var members = new List<int> { id };
            foreach (var n in near[id].Order())
                if (!taken.Contains(n) && members.All(m => near[m].Contains(n))) members.Add(n);
            if (members.Count < 2) continue;
            taken.UnionWith(members);
            members.Sort();
            o.Add(members);
        }
        return o;
    }
}
