using System.Globalization;
using System.Text;

namespace Hub.Dedup;

/// <summary>Строка списка удалённого.</summary>
public sealed record DeletedRow(DateTime At, int Id, string Type, double Mb, string How, int Copy, long Trash)
{
    /// <summary>Ответа Telegram не дождались: могло и не удалиться.</summary>
    public bool IsInterrupted => How.StartsWith(Stats.Interrupted);
}

/// <summary>Сводка по списку удалённого, включая перенесённый из версии на Python.</summary>
public static class Stats
{
    public static IEnumerable<string> Paths(string dir, long chat)
    {
        var archive = Path.Combine(dir, "archive");
        return (Directory.Exists(archive) ? Directory.GetFiles(archive, $"deleted_{chat}_????-??.csv").Order() : Enumerable.Empty<string>())
            .Concat(((string[])[$"deleted_{chat}.csv", $"deleted_{chat}_new.csv"]).Select(n => Path.Combine(dir, n)).Where(File.Exists));
    }

    public const string Interrupted = "прервано";

    /// <param name="interrupted">вернуть и «прервано»: такое могло и не удалиться, поэтому обычно не считаем</param>
    public static List<DeletedRow> Deleted(string dir, long chat, bool interrupted = false)
    {
        var o = new List<DeletedRow>();
        foreach (var path in Paths(dir, chat))
        {
            if (Table.Load(path) is not { } t) continue;
            foreach (var r in t.Rows)
            {
                if (!DateTime.TryParseExact(t.Get(r, "Время удаления").Trim(), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) continue;
                var how = t.Get(r, "Как удалено").Trim();
                if (!interrupted && how.StartsWith(Interrupted)) continue;
                double.TryParse(t.Get(r, "Размер, МБ").Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var mb);
                long.TryParse(t.Get(r, "Корзина").Trim(), out var trash);
                o.Add(new(at, t.Id(r, "ID удалённого"), t.Get(r, "Тип").Trim() is { Length: > 0 } k ? k : "другое", mb, how, t.Id(r, "ID в корзине"), trash));
            }
        }
        return o;
    }

    public static string Summary(string dir, long chat, string title, DateTime now)
    {
        var rows = Deleted(dir, chat);
        var o = new StringBuilder($"{title}, {now:dd.MM.yyyy HH:mm}\n\n");
        void Period(string name, DateTime since)
        {
            var part = rows.Where(r => r.At >= since).ToList();
            var mb = part.Sum(r => r.Mb);
            o.Append($"{name}: удалено {part.Count}{(mb > 0 ? $", освобождено {Fmt.Size((long)(mb * 1048576))}" : "")}\n");
        }
        Period("Сегодня", now.Date);
        Period("За 7 дней", now.AddDays(-7));
        Period("За 30 дней", now.AddDays(-30));
        Period("За всё время", DateTime.MinValue);
        void Group(string name, Func<DeletedRow, string> by)
        {
            var part = rows.Where(r => r.At >= now.AddDays(-7)).GroupBy(by).OrderByDescending(g => g.Count()).ToList();
            if (part.Count > 0) o.Append($"\n{name}:\n{string.Concat(part.Select(g => $"  {g.Key}: {g.Count()}\n"))}");
        }
        Group("За 7 дней по типам", r => r.Type);
        Group("За 7 дней по способу", r => r.How == "" ? "вручную по отчёту" : r.How);
        if (rows.Count > 0) o.Append($"\nПо дням:\n{string.Concat(Enumerable.Range(0, 7).Select(i => now.Date.AddDays(i - 6)).Select(d => $"  {d:dd.MM}: {rows.Count(r => r.At.Date == d)}\n"))}");
        var report = Path.Combine(dir, $"duplicates_report_{chat}.csv");
        o.Append(File.Exists(report) ? $"\nПоследний отчёт: {File.GetLastWriteTime(report):dd.MM.yyyy HH:mm}" : "\nПроверок ещё не было.");
        return o.ToString();
    }
}
