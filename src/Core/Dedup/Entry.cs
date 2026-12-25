namespace Hub.Dedup;

/// <summary>Тип сообщения. Порядок — как в отчётах.</summary>
public enum Kind : byte { Video, Round, Gif, Photo, Document, Audio, Voice, Sticker, Link, Text }

public static class Kinds
{
    public static readonly Kind[] All = Enum.GetValues<Kind>();
    private static readonly string[] Names = ["видео", "кружочек", "GIF", "фото", "документ", "музыка", "голосовое", "стикер", "ссылка", "текст"];

    public static string Code(this Kind k) => k.ToString().ToLowerInvariant();
    public static string Title(this Kind k) => Names[(int)k];
    /// <summary>Сообщение без файла.</summary>
    public static bool IsText(this Kind k) => k is Kind.Link or Kind.Text;
    public static Kind? Parse(string code) => Enum.TryParse<Kind>(code.Trim(), true, out var k) && Enum.IsDefined(k) ? k : null;
    public static HashSet<Kind> ParseList(string codes) =>
        codes.Contains("all") ? [.. All] : [.. codes.Split(',').Select(Parse).OfType<Kind>()];
}

/// <summary>Какую копию оставлять.</summary>
public enum Keep { Earliest, Newest, Largest }

/// <summary>Всё, что известно о сообщении группы для сравнения. Строка таблицы files в scan_ID.db, формат общий с версией на Python.</summary>
/// <param name="Fid">ID файла в Telegram; у ссылок и текстов — число из их содержимого</param>
/// <param name="W">ширина; null — старая запись без разрешения, превью и подписи</param>
/// <param name="Ph">отпечаток крошечного превью; null — превью нет или оно однотонное</param>
/// <param name="Cap">отпечаток подписи; пусто — без подписи</param>
/// <param name="Gid">номер альбома: 0 — не в альбоме, null — неизвестно</param>
public sealed record Entry(Kind Kind, long Fid, long Size, int Dur, string Name, DateTime Date, int? W = 0, int H = 0, ulong? Ph = null, string Cap = "", long? Gid = 0)
{
    public bool IsFull => W != null;
    public string Caption => IsFull ? Cap : "";
}
