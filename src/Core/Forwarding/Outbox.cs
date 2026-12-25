using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TL;

namespace Hub.Forwarding;

/// <summary>Запрос на отправку, ответа на который ещё нет.</summary>
/// <param name="Prints">по чему узнать каждое сообщение в получателе; пусто — узнать нельзя</param>
/// <param name="Skipped">пропущенное перед этой порцией: тип или State.DupKind → id</param>
public sealed record Pending(int[] Ids, string[] Prints, bool Copy, DateTime At, Dictionary<string, List<int>> Skipped);

/// <summary>Порция записывается сюда до отправки (outbox.json). Если программу закроют или пропадёт питание, пока Telegram не ответил,
/// следующий запуск посмотрит в получателе, дошла ли она, и не пришлёт её второй раз.</summary>
public sealed class Outbox
{
    private readonly string _path;
    private readonly Dictionary<string, Pending> _all;

    public Outbox(string path)
    {
        _path = path;
        try { _all = JsonSerializer.Deserialize<Dictionary<string, Pending>>(Files.Read(path) ?? "{}") ?? []; }
        catch (JsonException e) { throw new BrokenFileException($"Файл {Path.GetFileName(path)} не читается: {e.Message}. В нём записана последняя порция. Проверьте получателя и удалите этот файл"); }
    }

    public Pending? Find(string key) => _all.GetValueOrDefault(key);

    public void Put(string key, Pending p)
    {
        _all[key] = p;
        Save();
    }

    public void Clear(string key) { if (_all.Remove(key)) Save(); }

    /// <summary>Группа-получатель стала супергруппой: у неё новый id.</summary>
    public void MoveTarget(long from, long to)
    {
        foreach (var key in _all.Keys.Where(k => k.EndsWith($"->{from}")).ToList())
        {
            _all[key[..^$"{from}".Length] + to] = _all[key];
            _all.Remove(key);
        }
        Save();
    }

    private void Save() => Files.WriteAtomic(_path, JsonSerializer.Serialize(_all));

    /// <summary>Приметы сообщения: id файла или текст, а у пересланного ещё и дата оригинала.</summary>
    public static string Print(Message m, bool copy, string? text = null)
    {
        text ??= m.message ?? "";
        var body = SeenMedia.Keys(m).FirstOrDefault()
            ?? (text == "" ? "" : "t" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16]);
        return copy ? body : $"{new DateTimeOffset((m.fwd_from?.date ?? m.date).ToUniversalTime()).ToUnixTimeSeconds()}:{body}";
    }
}
