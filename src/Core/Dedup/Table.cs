using System.Globalization;
using System.Text;

namespace Hub.Dedup;

/// <summary>Таблица CSV с заголовком: отчёты, которые можно открыть и поправить в Excel.</summary>
public sealed class Table
{
    public const string Yes = "да", No = "нет", Done = "удалено", Auto = "да (авто)";
    private static readonly HashSet<string> YesMarks = ["да", "д", "x", "х", "+", "1", "yes", "y", "удалить"];

    public string Path { get; private set; }
    public List<string> Head { get; }
    public List<List<string>> Rows { get; } = [];

    public Table(string path, params IEnumerable<string> head) => (Path, Head) = (path, [.. head]);

    public static bool IsYes(string mark) => YesMarks.Contains(mark.Trim().ToLowerInvariant());
    public static bool IsDone(string mark) => mark.Trim().Equals(Done, StringComparison.OrdinalIgnoreCase);

    public int Col(string name) => Head.IndexOf(name);
    public string Get(List<string> row, string col) => Col(col) is >= 0 and var i && i < row.Count ? row[i] : "";
    public void Set(List<string> row, string col, string value)
    {
        var i = Col(col);
        if (i < 0) { Head.Add(col); i = Head.Count - 1; }
        while (row.Count <= i) row.Add("");
        row[i] = value;
    }
    public int Id(List<string> row, string col) => int.TryParse(Get(row, col).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : 0;

    /// <summary>null — файла нет. Понимает UTF-8 и Windows-1251, «;» и «,»: Excel сохраняет по-разному.</summary>
    public static Table? Load(string path)
    {
        if (!File.Exists(path)) return null;
        byte[] bytes;
        using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))   // может быть открыт в Excel
        using (var m = new MemoryStream()) { f.CopyTo(m); bytes = m.ToArray(); }
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            text = Encoding.GetEncoding(1251).GetString(bytes);
        }
        var first = text.Split('\n', 2)[0];
        var rows = Parse(text, first.Count(c => c == ';') >= first.Count(c => c == ',') ? ';' : ',');
        if (rows.Count == 0) return new Table(path);
        var t = new Table(path, rows[0]);
        t.Rows.AddRange(rows.Skip(1).Where(r => r.Count > 1 || r[0] != ""));
        return t;
    }

    private static List<List<string>> Parse(string text, char delimiter)
    {
        var (rows, row, cell, quoted) = (new List<List<string>>(), new List<string>(), new StringBuilder(), false);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c != '"') cell.Append(c);
                else if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else quoted = false;
            }
            else if (c == '"' && cell.Length == 0) quoted = true;
            else if (c == delimiter) { row.Add(cell.ToString()); cell.Clear(); }
            else if (c is '\r' or '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(cell.ToString());
                cell.Clear();
                rows.Add(row);
                row = [];
            }
            else cell.Append(c);
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row); }
        return rows;
    }

    private static string Line(IEnumerable<string> row) =>
        string.Join(';', row.Select(v => v.AsSpan().IndexOfAny(";\"\r\n") >= 0 ? $"\"{v.Replace("\"", "\"\"")}\"" : v)) + "\r\n";

    /// <summary>Файл открыт в Excel — пишем рядом в ИМЯ_new.csv и говорим об этом.</summary>
    public void Save(Action<string> say)
    {
        var tmp = Path + ".tmp";
        try
        {
            File.WriteAllText(tmp, string.Concat(Rows.Prepend(Head).Select(Line)), new UTF8Encoding(true));
            try { File.Move(tmp, Path, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                var other = Path[..^4] + "_new.csv";
                File.Move(tmp, other, true);
                say($"Файл {System.IO.Path.GetFileName(Path)} занят (открыт в Excel?), сохраняю в {System.IO.Path.GetFileName(other)}.");
                Path = other;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new SaveException($"не удалось записать {System.IO.Path.GetFileName(Path)}: {e.Message}", e); }
    }

    /// <summary>Дописывает строки в конец. Удаление из-за журнала не останавливается, но о сбое говорим.</summary>
    public static void Append(string path, string[] head, IReadOnlyCollection<string[]> rows, Action<string> say)
    {
        if (rows.Count == 0) return;
        foreach (var p in (string[])[path, path[..^4] + "_new.csv"])
        {
            try
            {
                var text = string.Concat((File.Exists(p) ? rows : rows.Prepend(head)).Select(Line));
                File.AppendAllText(p, text, new UTF8Encoding(!File.Exists(p)));
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { say($"Не записалось в {System.IO.Path.GetFileName(p)}: {e.Message}"); }
        }
    }

    /// <summary>Размер с запятой: иначе Excel превращает «2.62» в дату.</summary>
    public static string Mb(long size) => (size / 1048576.0).ToString("0.00", CultureInfo.InvariantCulture).Replace('.', ',');
    public static string Local(DateTime utc) => utc == default ? "" : DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}
