using System.Text.Json;
using Hub;
using Hub.Dedup;

namespace Hub.Tests.Dedup;

/// <summary>Те же данные — те же ответы, что у версии на Python (fixtures/python.json, его пишет make_fixtures.py).</summary>
public sealed class ParityTests
{
    private static readonly JsonElement Data = JsonDocument.Parse(File.ReadAllText("fixtures/python.json")).RootElement;
    private static readonly Settings Cfg = new();

    private static Entry Read(JsonElement e)
    {
        var full = e.GetArrayLength() > 6;
        return new(Kinds.Parse(e[0].GetString()!)!.Value, e[1].GetInt64(), e[2].GetInt64(), e[3].GetInt32(), e[4].GetString()!, e[5].GetDateTime().ToUniversalTime(),
            full ? e[6].GetInt32() : null, full ? e[7].GetInt32() : 0, full && e[8].ValueKind == JsonValueKind.Number ? e[8].GetUInt64() : null,
            full ? e[9].GetString()! : "", e.GetArrayLength() > 10 ? e[10].GetInt64() : null);
    }

    private static Dictionary<int, Entry> Files(JsonElement e) => e.EnumerateObject().ToDictionary(p => int.Parse(p.Name), p => Read(p.Value));
    private static List<int> Ints(JsonElement e) => [.. e.EnumerateArray().Select(x => x.GetInt32())];
    private static string Show(IEnumerable<IEnumerable<int>> groups) => string.Join(" | ", groups.Select(g => string.Join(",", g)).Order(StringComparer.Ordinal));
    private static List<string> Rows(JsonElement e) => [.. e.EnumerateArray().Select(r => $"{r[0]} {r[1]} {r[2]}")];
    private static List<string> Rows(IEnumerable<Planned> p) => [.. p.OrderBy(x => x.Dup).Select(x => $"{x.Dup} {x.Orig} {x.Why}")];

    [Fact]
    public void Links() => Assert.All(Data.GetProperty("urls").EnumerateArray(), u => Assert.Equal(u[1].GetString(), MessageInfo.NormUrl(u[0].GetString()!)));

    [Fact]
    public void TextKeys()
    {
        Assert.All(Data.GetProperty("keys").EnumerateArray(), k => Assert.Equal(k[1].GetInt64(), MessageInfo.KeyId(k[0].GetString()!)));
        Assert.All(Data.GetProperty("captions").EnumerateArray(), k => Assert.Equal(k[1].GetString(), MessageInfo.CaptionHash(k[0].GetString())));
    }

    /// <summary>Отпечатки уже лежат в базе от версии на Python: новые должны с ними сравниваться. JPEG распаковывает другая библиотека,
    /// яркость расходится на единицу, поэтому изредка отличается один бит из 64.</summary>
    [Fact]
    public void Pictures()
    {
        var far = File.ReadAllLines("fixtures/stripped.txt").Select(l => l.Split(' '))
            .Select(p => Preview.Distance(Preview.Hash(Preview.ToJpeg(Convert.FromBase64String(p[0])))!.Value, ulong.Parse(p[1]))).ToList();
        Assert.True(far.Max() <= 1 && far.Average() < 0.2, string.Join(" ", far));
        // Плоские рисунки: соседние клетки почти равны, это худший случай
        foreach (var p in Data.GetProperty("pictures").EnumerateArray())
        {
            var mine = Preview.Hash(p[0].GetBytesFromBase64());
            if (p[1].ValueKind == JsonValueKind.Null) Assert.Null(mine);
            else Assert.InRange(Preview.Distance(mine!.Value, p[1].GetUInt64()), 0, 2);
        }
    }

    [Theory, InlineData(0), InlineData(1), InlineData(2), InlineData(3), InlineData(4)]
    public void Decisions(int n)
    {
        var c = Data.GetProperty("cases")[n];
        var (files, source) = (Files(c.GetProperty("files")), Files(c.GetProperty("source")));
        var kinds = c.GetProperty("kinds").EnumerateArray().Select(k => Kinds.Parse(k.GetString()!)!.Value).ToHashSet();
        var (loose, caps, keep) = (c.GetProperty("loose").GetBoolean(), c.GetProperty("caps").GetBoolean(), Enum.Parse<Keep>(c.GetProperty("keep").GetString()!, true));
        // Одно намеренное отличие от версии на Python: голосовые, музыку, файлы и стикеры сравниваем только по ID.
        // Поэтому сами группы и пары сверяем без них, а решения о найденном — по группам версии на Python, полностью
        bool Differs(Entry e) => loose && Match.OnlyById(e.Kind) && !e.Kind.IsText();
        var theirs = c.GetProperty("groups").EnumerateArray().Select(Ints).ToList();
        var groups = Match.Groups(files, kinds, loose, Cfg);
        // Ещё два намеренных отличия: у ссылок сравниваем и текст, а дубль должен совпасть с самим оригиналом, не только с другим дублем.
        // Группы той версии, где так и есть, должны совпасть полностью, остальные только делиться на части
        var mine = groups.Where(g => !Differs(files[g[0]])).ToList();
        bool Together(List<int> g) => g.All(i => files[i].Kind == Kind.Link ? files[i].Caption == files[g[0]].Caption : !loose || Match.Same(files[g[0]], files[i], Cfg));
        var (whole, split) = (theirs.Where(g => !Differs(files[g[0]]) && Together(g)).ToList(), theirs.Where(g => !Differs(files[g[0]]) && !Together(g)).ToList());
        var parts = split.SelectMany(g => g).ToHashSet();
        Assert.Contains(whole, g => g.Count > 1);
        Assert.Equal(Show(whole), Show(mine.Where(g => !parts.Contains(g[0]))));
        Assert.All(mine.Where(g => parts.Contains(g[0])), g => { Assert.True(Together(g)); Assert.Contains(split, s => g.All(s.Contains)); });
        Assert.Equal(parts.Order(), mine.Where(g => parts.Contains(g[0])).SelectMany(g => g).Order());
        Assert.All(groups.Where(g => Differs(files[g[0]])), g => Assert.Single(g.Select(i => files[i].Fid).Distinct()));
        var plan = Match.Plan(theirs.Select(g => g.ToList()), files, keep, caps);
        Assert.Equal(Rows(c.GetProperty("plan")), Rows(plan));
        Assert.Equal(Ints(c.GetProperty("fill")), Match.PhotosToFill(files, kinds, loose));
        Assert.Equal(Ints(c.GetProperty("albums")), Match.AlbumsToFill(plan.Select(p => p.Dup), files));
        var cross = Match.Cross(source, files, kinds, loose, Cfg);
        var theirCross = c.GetProperty("cross").EnumerateObject().ToDictionary(p => int.Parse(p.Name), p => Ints(p.Value).ToList());
        bool Media(int id) => !Differs(source[id]) && source[id].Kind != Kind.Link;
        Assert.Equal(Show(theirCross.Where(p => Media(p.Key)).Select(p => p.Value.Prepend(p.Key))), Show(cross.Where(p => Media(p.Key)).Select(p => p.Value.Prepend(p.Key))));
        Assert.All(cross.Where(p => source[p.Key].Kind == Kind.Link), p => Assert.All(p.Value, i => Assert.Equal((source[p.Key].Fid, source[p.Key].Caption), (files[i].Fid, files[i].Caption))));
        Assert.Equal(Rows(c.GetProperty("planCross")), Rows(Match.PlanCross(theirCross.ToDictionary(p => p.Key, p => p.Value[0]), source, files, caps)));
        Assert.All(c.GetProperty("pairs").EnumerateArray(), p =>
        {
            var (a, b) = (files[p[0].GetInt32()], files[p[1].GetInt32()]);
            Assert.Equal(p[2].GetBoolean() && (a.Fid == b.Fid && (a.Kind != Kind.Link || a.Caption == b.Caption) || !Match.OnlyById(a.Kind)), Match.Same(a, b, Cfg));
        });
    }

    [Fact]
    public void SimilarPhotos() => Assert.All(Data.GetProperty("similar").EnumerateArray(), s =>
        Assert.Equal(Show(s.GetProperty("groups").EnumerateArray().Select(Ints)),
            Show(Match.Similar([.. s.GetProperty("items").EnumerateArray().Select(i => (i[0].GetInt32(), i[1].GetInt32(), i[2].GetUInt64()))], s.GetProperty("dist").GetInt32()))));

    [Fact]
    public void FastReading() => Assert.All(Data.GetProperty("fetch").EnumerateArray(), f =>
    {
        var (history, rest) = Engine.PlanFetch(Ints(f.GetProperty("ids")), [.. Ints(f.GetProperty("all"))], f.GetProperty("factor").GetDouble());
        Assert.Equal(Show(f.GetProperty("history").EnumerateArray().Select(Ints)), Show(history));
        Assert.Equal(Ints(f.GetProperty("rest")), rest);
    });

    /// <summary>База той версии читается как есть, а записанная здесь не теряет ни одного поля.</summary>
    [Fact]
    public void Database()
    {
        var dir = Directory.CreateTempSubdirectory("db").FullName;
        File.Copy("fixtures/scan_python.db", Path.Combine(dir, "scan_-1001.db"));
        var store = new Store(dir, 24 * 365 * 100);   // проверки в образце записаны в декабре 2026: со сроком 72 часа тест через три дня переставал проходить
        var expected = Files(Data.GetProperty("cases")[1].GetProperty("files"));
        var cache = store.Load(-1001);
        Assert.Equal((400, 600, 0), (cache.LastId, cache.Messages, cache.TextSince));
        Assert.Equal(expected.OrderBy(e => e.Key), cache.Files.OrderBy(e => e.Key));
        Assert.Equal([1, 2, 3], store.CheckedRecently(-1001).Order());
        cache.Reset = true;
        store.Save(-1001, cache);
        Assert.Equal(expected.OrderBy(e => e.Key), store.Load(-1001).Files.OrderBy(e => e.Key));
        Directory.Delete(dir, true);
    }
}
