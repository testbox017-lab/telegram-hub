using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Hub.Dedup;

/// <summary>Записи группы, которые помнят, что изменилось с последнего сохранения.</summary>
public sealed class FileMap : IReadOnlyDictionary<int, Entry>
{
    private readonly Dictionary<int, Entry> _all = [];
    public HashSet<int> Dirty { get; } = [];
    public HashSet<int> Gone { get; } = [];

    /// <summary>Чтение из базы: не считается изменением.</summary>
    public void Load(int id, Entry e) => _all[id] = e;

    public Entry this[int id]
    {
        get => _all[id];
        set { _all[id] = value; Dirty.Add(id); Gone.Remove(id); }
    }

    public Entry? Remove(int id)
    {
        if (!_all.Remove(id, out var e)) return null;
        Gone.Add(id);
        Dirty.Remove(id);
        return e;
    }

    public int Count => _all.Count;
    public IEnumerable<int> Keys => _all.Keys;
    public IEnumerable<Entry> Values => _all.Values;
    public bool ContainsKey(int id) => _all.ContainsKey(id);
    public bool TryGetValue(int id, [MaybeNullWhen(false)] out Entry e) => _all.TryGetValue(id, out e);
    public IEnumerator<KeyValuePair<int, Entry>> GetEnumerator() => _all.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => _all.GetEnumerator();
}

/// <summary>Всё известное о группе. Повторная проверка читает только новые сообщения.</summary>
public sealed class Cache
{
    public int LastId { get; set; }
    public long Messages { get; set; }
    /// <summary>Ссылки и тексты известны только начиная с этого сообщения.</summary>
    public int TextSince { get; set; }
    public FileMap Files { get; } = new();
    /// <summary>Проверка заново: прежние записи стираются при первом сохранении.</summary>
    public bool Reset { get; set; }

    /// <summary>Во сколько раз сообщений больше, чем записей.</summary>
    public double Factor => Math.Max(1, (double)Messages / Math.Max(1, Files.Count));
}

[Flags]
public enum GuardFlags { None = 0, Pinned = 1, Replied = 2, Reactions = 4, Mine = 8 }

/// <summary>То, от чего зависит, можно ли удалять сообщение. Само решение принимается по нынешним настройкам.</summary>
public readonly record struct Guard(GuardFlags Flags, long Author);

/// <summary>База scan_ID.db (SQLite). Формат тот же, что у версии на Python: её файл можно просто скопировать.</summary>
public sealed class Store(string dir, double recheckHours, Random? random = null)
{
    private readonly Random _random = random ?? Random.Shared;

    static Store() => SQLitePCL.Batteries_V2.Init();

    public string PathOf(long chat) => Path.Combine(dir, $"scan_{chat}.db");
    public bool Exists(long chat) => File.Exists(PathOf(chat));

    private SqliteConnection Open(long chat)
    {
        var con = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = PathOf(chat), Pooling = false }.ToString());
        try
        {
            con.Open();
            Exec(con, """
                PRAGMA synchronous=NORMAL;
                CREATE TABLE IF NOT EXISTS meta(k TEXT PRIMARY KEY, v INTEGER);
                CREATE TABLE IF NOT EXISTS files(
                    id INTEGER PRIMARY KEY, kind TEXT, fid INTEGER, size INTEGER, dur INTEGER,
                    name TEXT, date TEXT, w INTEGER, h INTEGER, ph INTEGER, cap TEXT, gid INTEGER);
                CREATE TABLE IF NOT EXISTS checked(id INTEGER PRIMARY KEY, t REAL);
                CREATE TABLE IF NOT EXISTS guard(id INTEGER PRIMARY KEY, flags INTEGER, author INTEGER);
                CREATE TABLE IF NOT EXISTS nolinks(id INTEGER PRIMARY KEY, cap TEXT, text TEXT);
                """);
            return con;
        }
        catch (SqliteException e)
        {
            con.Dispose();
            throw new BrokenFileException($"Не читается база {Path.GetFileName(PathOf(chat))}: {e.Message}. Уберите этот файл из папки программы, и группа прочитается заново");
        }
    }

    private static void Exec(SqliteConnection con, string sql, SqliteTransaction? t = null)
    {
        using var c = con.CreateCommand();
        (c.CommandText, c.Transaction) = (sql, t);
        c.ExecuteNonQuery();
    }

    /// <summary>Одна команда, выполненная для каждой строки.</summary>
    private static void Many<T>(SqliteConnection con, SqliteTransaction t, string sql, IEnumerable<T> rows, Func<T, object?[]> values)
    {
        using var c = con.CreateCommand();
        (c.CommandText, c.Transaction) = (sql, t);
        foreach (var row in rows)
        {
            var v = values(row);
            for (var i = 0; i < v.Length; i++)
            {
                if (c.Parameters.Count <= i) c.Parameters.Add(new SqliteParameter($"${i + 1}", null));
                c.Parameters[i].Value = v[i] ?? DBNull.Value;
            }
            c.ExecuteNonQuery();
        }
    }

    private static Dictionary<string, long> Meta(SqliteConnection con)
    {
        using var c = con.CreateCommand();
        c.CommandText = "SELECT k, v FROM meta WHERE v IS NOT NULL";
        using var r = c.ExecuteReader();
        var o = new Dictionary<string, long>();
        while (r.Read()) o[r.GetString(0)] = r.GetInt64(1);
        return o;
    }

    public Cache Load(long chat)
    {
        if (!Exists(chat)) return new Cache { Reset = true };
        using var con = Open(chat);
        var meta = Meta(con);
        var last = (int)meta.GetValueOrDefault("last_id");
        var o = new Cache { LastId = last, Messages = meta.GetValueOrDefault("messages"), TextSince = (int)meta.GetValueOrDefault("text_since", last) };
        using var c = con.CreateCommand();
        c.CommandText = "SELECT id, kind, fid, size, dur, name, date, w, h, ph, cap, gid FROM files";
        using var r = c.ExecuteReader();
        long Num(int i) => r.IsDBNull(i) ? 0 : r.GetInt64(i);
        while (r.Read())
        {
            if (Kinds.Parse(r.GetString(1)) is not { } kind) continue;
            o.Files.Load(r.GetInt32(0), new(kind, Num(2), Num(3), (int)Num(4), r.IsDBNull(5) ? "" : r.GetString(5),
                DateTime.Parse(r.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal),
                r.IsDBNull(7) ? null : r.GetInt32(7), (int)Num(8), r.IsDBNull(9) ? null : unchecked((ulong)r.GetInt64(9)),
                r.IsDBNull(10) ? "" : r.GetString(10), r.IsDBNull(11) ? null : r.GetInt64(11)));
        }
        return o;
    }

    /// <summary>Только файлы и подписи, для пересылки. null — группу ещё не проверяли.</summary>
    public KnownFiles? Known(long chat)
    {
        if (!Exists(chat)) return null;
        using var con = Open(chat);
        try
        {
            var o = new KnownFiles { LastId = (int)Meta(con).GetValueOrDefault("last_id") };
            using var c = con.CreateCommand();
            c.CommandText = "SELECT kind, fid, cap, w IS NOT NULL FROM files WHERE fid IS NOT NULL";
            using var r = c.ExecuteReader();
            while (r.Read())
                if (Kinds.Parse(r.GetString(0)) is { } kind) o.Add(kind, r.GetInt64(1), r.GetBoolean(3) ? r.IsDBNull(2) ? "" : r.GetString(2) : null);
            return o;
        }
        catch (SqliteException e) { throw new BrokenFileException($"Не читается база {Path.GetFileName(PathOf(chat))}: {e.Message}"); }
    }

    /// <summary>Записывает только изменения, одной транзакцией: либо всё, либо ничего.</summary>
    public void Save(long chat, Cache cache)
    {
        var files = cache.Files;
        using (var con = Open(chat))
        using (var t = con.BeginTransaction())
        {
            if (cache.Reset) Exec(con, "DELETE FROM files", t);
            else Many(con, t, "DELETE FROM files WHERE id=$1", files.Gone, id => [id]);
            Many(con, t, "INSERT OR REPLACE INTO files VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12)",
                (cache.Reset ? files : files.Dirty.Select(id => KeyValuePair.Create(id, files[id]))),
                f => [f.Key, f.Value.Kind.Code(), f.Value.Fid, f.Value.Size, f.Value.Dur, f.Value.Name,
                    f.Value.Date.ToString("yyyy-MM-dd'T'HH:mm:ss'+00:00'", CultureInfo.InvariantCulture),
                    f.Value.W, f.Value.IsFull ? f.Value.H : null, f.Value.Ph is { } ph ? unchecked((long)ph) : null, f.Value.IsFull ? f.Value.Cap : null, f.Value.Gid]);
            Many(con, t, "INSERT OR REPLACE INTO meta VALUES ($1, $2)",
                ((string, long)[])[("last_id", cache.LastId), ("messages", cache.Messages), ("text_since", cache.TextSince), ("version", 3)], m => [m.Item1, m.Item2]);
            t.Commit();
        }
        cache.Reset = false;
        files.Dirty.Clear();
        files.Gone.Clear();
    }

    /// <summary>Убирает удалённые сообщения прямо в базе.</summary>
    public void Forget(long chat, IReadOnlyCollection<int> ids)
    {
        if (!Exists(chat) || ids.Count == 0) return;
        using var con = Open(chat);
        using var t = con.BeginTransaction();
        Many(con, t, "DELETE FROM files WHERE id=$1", ids, id => [id]);
        Many(con, t, "DELETE FROM checked WHERE id=$1", ids, id => [id]);
        Many(con, t, "DELETE FROM guard WHERE id=$1", ids, id => [id]);
        Many(con, t, "DELETE FROM nolinks WHERE id=$1", ids, id => [id]);
        t.Commit();
    }

    /// <summary>Что известно о защите сообщений от удаления.</summary>
    public Dictionary<int, Guard> Guards(long chat)
    {
        if (!Exists(chat)) return [];
        using var con = Open(chat);
        using var c = con.CreateCommand();
        c.CommandText = "SELECT id, flags, author FROM guard";
        using var r = c.ExecuteReader();
        var o = new Dictionary<int, Guard>();
        while (r.Read()) o[r.GetInt32(0)] = new((GuardFlags)r.GetInt32(1), r.GetInt64(2));
        return o;
    }

    public void SaveGuards(long chat, IReadOnlyDictionary<int, Guard> guards)
    {
        if (!Exists(chat) || guards.Count == 0) return;
        using var con = Open(chat);
        using var t = con.BeginTransaction();
        Many(con, t, "INSERT OR REPLACE INTO guard VALUES ($1, $2, $3)", guards, g => [g.Key, (int)g.Value.Flags, g.Value.Author]);
        t.Commit();
    }

    /// <summary>Сведения о сообщениях устарели: следующая проверка перечитает их.</summary>
    public void Uncheck(long chat, IReadOnlyCollection<int> ids)
    {
        if (!Exists(chat) || ids.Count == 0) return;
        using var con = Open(chat);
        using var t = con.BeginTransaction();
        Many(con, t, "DELETE FROM checked WHERE id=$1", ids, id => [id]);
        t.Commit();
    }

    /// <summary>Сообщения, которые входят в альбомы, и номер альбома.</summary>
    public Dictionary<int, long> InAlbums(long chat)
    {
        if (!Exists(chat)) return [];
        using var con = Open(chat);
        using var c = con.CreateCommand();
        c.CommandText = "SELECT id, gid FROM files WHERE gid IS NOT NULL AND gid <> 0";
        using var r = c.ExecuteReader();
        var o = new Dictionary<int, long>();
        while (r.Read()) o[r.GetInt32(0)] = r.GetInt64(1);
        return o;
    }

    /// <summary>Отпечатки подписей этих сообщений. Кого нет в ответе, у того подпись неизвестна.</summary>
    public Dictionary<int, string> Captions(long chat, IEnumerable<int> ids)
    {
        if (!Exists(chat)) return [];
        using var con = Open(chat);
        using var c = con.CreateCommand();
        c.CommandText = "SELECT cap FROM files WHERE id=$1 AND w IS NOT NULL";
        var id = c.Parameters.Add("$1", SqliteType.Integer);
        var o = new Dictionary<int, string>();
        foreach (var i in ids)
        {
            id.Value = i;
            if (c.ExecuteScalar() is { } cap) o[i] = cap as string ?? "";   // DBNull: подписи нет
        }
        return o;
    }

    /// <summary>Отпечатки подписей без ссылок и @имён. Рядом отпечаток самой подписи: она изменилась — запись устарела.</summary>
    public Dictionary<int, (string Caption, string Text)> NoLinks(long chat)
    {
        if (!Exists(chat)) return [];
        using var con = Open(chat);
        using var c = con.CreateCommand();
        c.CommandText = "SELECT id, cap, text FROM nolinks";
        using var r = c.ExecuteReader();
        var o = new Dictionary<int, (string, string)>();
        while (r.Read()) o[r.GetInt32(0)] = (r.GetString(1), r.GetString(2));
        return o;
    }

    public void SaveNoLinks(long chat, IReadOnlyDictionary<int, (string Caption, string Text)> texts)
    {
        if (!Exists(chat) || texts.Count == 0) return;
        using var con = Open(chat);
        using var t = con.BeginTransaction();
        Many(con, t, "INSERT OR REPLACE INTO nolinks VALUES ($1, $2, $3)", texts, x => [x.Key, x.Value.Caption, x.Value.Text]);
        t.Commit();
    }

    /// <summary>Id всех записей по порядку и поправка на сообщения без записей: для выбора быстрого способа чтения.</summary>
    public (int[] Ids, double Factor) Index(long chat)
    {
        if (!Exists(chat)) return ([], 1);
        using var con = Open(chat);
        using var c = con.CreateCommand();
        c.CommandText = "SELECT id FROM files ORDER BY id";
        var ids = new List<int>();
        using (var r = c.ExecuteReader()) while (r.Read()) ids.Add(r.GetInt32(0));
        return ([.. ids], Math.Max(1, (double)Meta(con).GetValueOrDefault("messages") / Math.Max(1, ids.Count)));
    }

    // ---------------------------------------------------------------- отметки «уже проверено»
    // Стареют не одновременно: время сдвигается в прошлое на случайную часть срока, свою у каждого блока соседних
    // сообщений. Иначе срок истекает у всех сразу, и одна проверка надолго затягивается.

    private const int Block = 1000;

    public void MarkChecked(long chat, IReadOnlyCollection<int> ids, DateTime? now = null)
    {
        if (ids.Count == 0) return;
        var when = Unix(now ?? DateTime.UtcNow);
        var shift = new Dictionary<int, double>();
        double At(int id)
        {
            if (!shift.TryGetValue(id / Block, out var s)) shift[id / Block] = s = _random.NextDouble() * Math.Max(0, recheckHours) * 3600 * 2 / 3;
            return when - s;
        }
        using var con = Open(chat);
        using var t = con.BeginTransaction();
        Many(con, t, "INSERT OR REPLACE INTO checked VALUES ($1, $2)", ids, id => [id, At(id)]);
        Exec(con, "INSERT OR REPLACE INTO meta VALUES ('checked_spread', 1)", t);
        t.Commit();
    }

    /// <summary>Какие сообщения были на месте не раньше чем recheckHours назад.</summary>
    public HashSet<int> CheckedRecently(long chat, DateTime? now = null)
    {
        if (!Exists(chat) || recheckHours <= 0) return [];
        using var con = Open(chat);
        using var c = con.CreateCommand();
        c.CommandText = "SELECT id FROM checked WHERE t >= $1";
        c.Parameters.AddWithValue("$1", Unix(now ?? DateTime.UtcNow) - recheckHours * 3600);
        using var r = c.ExecuteReader();
        var o = new HashSet<int>();
        while (r.Read()) o.Add(r.GetInt32(0));
        return o;
    }

    private static double Unix(DateTime utc) => (utc - DateTime.UnixEpoch).TotalSeconds;
}
