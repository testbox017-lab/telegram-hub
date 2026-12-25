using System.Security.Cryptography;

namespace Hub.Dedup;

/// <summary>Команды из «Избранного», пока идёт наблюдение.</summary>
public sealed class Remote(Func<DateTime>? clock = null)
{
    public const string Prefix = "🤖 ";
    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);
    private string? _code;
    private DateTime _until;

    private static readonly Dictionary<string, string> Names = new()
    {
        ["статус"] = "status", ["/status"] = "status", ["сводка"] = "summary", ["/summary"] = "summary",
        ["проверить"] = "check", ["проверка"] = "check", ["/check"] = "check", ["удалить"] = "delete", ["/delete"] = "delete",
        ["стоп"] = "stop", ["/stop"] = "stop", ["помощь"] = "help", ["/help"] = "help",
    };

    public const string Help = """
        Команды (пишите сюда, в «Избранное»):
        статус: что нашло и удалило наблюдение
        сводка: сколько удалено за день, неделю, месяц
        проверить: проверка группы, только отчёт
        удалить: сколько удалится по отчёту и код подтверждения
        стоп: остановить наблюдение
        """;

    /// <summary>null — не команда, а обычная заметка.</summary>
    public static (string Command, string Arg)? Parse(string? text)
    {
        var t = (text ?? "").Trim();
        if (t.Length is 0 or > 40 || t.StartsWith(Prefix.Trim())) return null;
        var parts = t.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 2 || !Names.TryGetValue(parts[0], out var c)) return null;
        // «удалить фото» — заметка, а не команда: за командой может идти только код
        return parts.Length == 2 && (c != "delete" || !parts[1].All(char.IsAsciiDigit)) ? null : (c, parts.Length == 2 ? parts[1] : "");
    }

    public string NewCode()
    {
        (_code, _until) = ($"{RandomNumberGenerator.GetInt32(1000, 10000)}", _clock().AddMinutes(10));
        return _code;
    }

    /// <summary>Код одноразовый: и после верного, и после ошибочного нужен новый.</summary>
    public bool TakeCode(string code)
    {
        var ok = _code != null && code == _code && _clock() < _until;
        _code = null;
        return ok;
    }
}
