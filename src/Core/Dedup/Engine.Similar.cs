using TL;

namespace Hub.Dedup;

public sealed partial class Engine
{
    public string SimilarPath(long chat) => File($"similar_{chat}.csv");
    private static string SeenName(long chat) => $"similar_seen_{chat}.json";

    /// <summary>Ищет похожие, но не одинаковые фото. Ничего не удаляет: решает человек, глядя на картинки.
    /// Видео не сравниваются: у них есть только первый кадр, и разные ролики с одинаковым началом путались бы.</summary>
    public async Task<int> FindSimilar(Chat chat, CancellationToken ct)
    {
        using var _ = Awake();
        if (!Cfg.TypeSet.Contains(Kind.Photo)) throw new StopException("Похожие ищутся только среди фото. Отметьте тип «фото» в настройках");
        var (_, cache, groups) = await CheckGroups(chat, false, ct);
        var files = cache.Files;
        // От каждой группы точных дублей — та копия, которая останется
        var photos = groups.Where(g => files[g[0]].Kind == Kind.Photo).Select(g => Match.PickKeep(g, files, Cfg.Keep)).ToList();
        var items = photos.Where(i => files[i].Ph != null && Match.Aspect(files[i]) != null).Select(i => (i, Match.Aspect(files[i])!.Value, files[i].Ph!.Value)).ToList();
        Say($"Ищу похожие среди {items.Count} фото…");
        _out.Progress(null, "Сравниваю фото между собой…");
        var seen = LoadIds(SeenName(chat.Id));
        var found = Match.Similar(items, Cfg.PhotoSimilarDist, ct).Where(g => !g.All(seen.Contains)).OrderBy(g => g[0]).ToList();
        if (photos.Count > items.Count) Say($"  не сравнивались {photos.Count - items.Count}: у них нет превью или оно однотонное.");
        if (Cfg.MaxGroups > 0 && found.Count > Cfg.MaxGroups)
        {
            Say($"  групп похожих {found.Count}, показываю первые {Cfg.MaxGroups}. Разберите их и запустите поиск снова.");
            found = found[..Cfg.MaxGroups];
        }
        var known = new Dictionary<int, MessageBase?>();
        await Fetch(chat, found.SelectMany(g => g), known, IndexOf(cache), ct);
        Store.Forget(chat.Id, [.. known.Where(k => k.Value == null).Select(k => k.Key)]);
        found = [.. found.Select(g => g.Where(i => known[i] != null).ToList()).Where(g => g.Count > 1)];

        var path = SimilarPath(chat.Id);
        if (System.IO.File.Exists(path))
            try { System.IO.File.Copy(path, path[..^4] + "_prev.csv", true); }   // прошлые отметки не теряем
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log("Прошлые отметки не скопированы: " + e.Message); }
        var t = new Table(path, "Группа", "ID сообщения", "Дата", "Размер, МБ", "Длительность, с", "Имя файла", "Ссылка", "Удалить");
        foreach (var (g, n) in found.Select((g, n) => (g, n + 1)))
        {
            var keep = Match.PickKeep(g, files, Cfg.Keep);
            foreach (var i in g)
                t.Rows.Add([$"{n}", $"{i}", Table.Local(files[i].Date), Table.Mb(files[i].Size), $"{files[i].Dur}", files[i].Name, chat.Link(i), Cfg.SimilarPremark && i != keep ? Table.Auto : ""]);
        }
        t.Save(Say);
        Say(found.Count == 0 ? "Похожих фото не нашлось." : $"Групп похожих фото: {found.Count}, в них {found.Sum(g => g.Count)} фото. Посмотрите их и отметьте лишние.");
        return found.Count;
    }

    /// <summary>Удаляет отмеченные человеком похожие фото. В каждой группе остаётся хотя бы одно.</summary>
    public async Task<int> DeleteSimilar(Chat chat, Ask ask, CancellationToken ct)
    {
        using var _ = Awake();
        using var hold = HoldPython();
        if (LoadNewest(SimilarPath(chat.Id)) is not { } t) throw new StopException("Сначала найдите похожие фото");
        var rows = t.Rows.Where(r => t.Id(r, "ID сообщения") != 0 && !Table.IsDone(t.Get(r, "Удалить"))).ToList();
        var auto = rows.Count(r => t.Get(r, "Удалить").Trim() == Table.Auto);
        if (auto > 0) Say($"Не удаляю {auto} фото, которые отметила только программа: сначала посмотрите их сами.");
        var known = new Dictionary<int, MessageBase?>();
        var (delete, origOf) = (new List<int>(), new Dictionary<int, int>());
        var groups = rows.GroupBy(r => t.Get(r, "Группа")).Select(g => (Name: g.Key, Lookup: g.ToLookup(r => Table.IsYes(t.Get(r, "Удалить")), r => t.Id(r, "ID сообщения")))).Where(g => g.Lookup[true].Any()).ToList();
        var index = Store.Index(chat.Id);
        await Fetch(chat, groups.SelectMany(g => g.Lookup[false]), known, index, ct);
        foreach (var (name, marks) in groups)
        {
            var keep = marks[false].FirstOrDefault(i => known.GetValueOrDefault(i) != null);
            if (keep == 0) { Say($"  группу {name} пропускаю: в ней не осталось бы ни одного фото."); continue; }
            foreach (var i in marks[true]) { delete.Add(i); origOf[i] = keep; }
        }
        if (delete.Count == 0) { Say("Нечего удалять: ничего не отмечено."); return 0; }
        return await DeleteIds(chat, delete, origOf, chat, known, index.Ids.Length, ask, "похожие", done => MarkDone(t, "ID сообщения", done), ct);
    }
}
