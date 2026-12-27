using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using TL;

namespace Hub.Dedup;

/// <summary>Из сообщения Telegram — запись для сравнения.</summary>
public static partial class MessageInfo
{
    private static readonly string[] VideoExt = [".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm", ".m4v", ".mpg", ".mpeg", ".3gp", ".ts", ".mts", ".m2ts", ".vob"];

    /// <summary>Запись о файле, ссылке или тексте. null — сравнивать нечего (служебное, короткий текст, опрос…).</summary>
    public static Entry? Of(MessageBase? message, int textMinLen)
    {
        if (message is not Message m) return null;   // MessageService и MessageEmpty — не файлы
        return m.media switch
        {
            MessageMediaPhoto { photo: Photo p } => OfPhoto(m, p),
            MessageMediaDocument { document: Document d } => OfDocument(m, d),
            _ => OfText(m, textMinLen),
        };
    }

    private static Entry OfPhoto(Message m, Photo p)
    {
        var (size, w, h) = (0L, 0, 0);
        foreach (var s in p.sizes ?? [])
        {
            var (z, zw, zh) = s switch
            {
                PhotoSize x => (x.size, x.w, x.h),
                PhotoSizeProgressive { sizes.Length: > 0 } x => (x.sizes.Max(), x.w, x.h),
                _ => (0, 0, 0),
            };
            if (z > size) (size, w, h) = (z, zw, zh);
        }
        return new(Kind.Photo, p.id, size, 0, "", m.date, w, h, StrippedHash(p.sizes), CaptionHash(m.message), m.grouped_id);
    }

    private static Entry OfDocument(Message m, Document d)
    {
        var (dur, w, h) = (0, 0, 0);
        foreach (var a in d.attributes ?? [])
            switch (a)
            {
                case DocumentAttributeVideo v: (dur, w, h) = ((int)Math.Round(v.duration), v.w, v.h); break;
                case DocumentAttributeAudio v: dur = v.duration; break;
                case DocumentAttributeImageSize v: (w, h) = (v.w, v.h); break;
            }
        return new(KindOf(d), d.id, d.size, dur, FileName(d), m.date, w, h, StrippedHash(d.thumbs), CaptionHash(m.message), m.grouped_id);
    }

    private static string FileName(Document d) => d.attributes?.OfType<DocumentAttributeFilename>().FirstOrDefault()?.file_name ?? "";

    /// <summary>Порядок проверок важен: GIF и кружочек — тоже видео.</summary>
    private static Kind KindOf(Document d)
    {
        var a = d.attributes ?? [];
        if (a.OfType<DocumentAttributeSticker>().Any()) return Kind.Sticker;
        if (a.OfType<DocumentAttributeAnimated>().Any()) return Kind.Gif;
        var video = a.OfType<DocumentAttributeVideo>().FirstOrDefault();
        if (video?.flags.HasFlag(DocumentAttributeVideo.Flags.round_message) == true) return Kind.Round;
        if (a.OfType<DocumentAttributeAudio>().FirstOrDefault() is { } audio)
            return audio.flags.HasFlag(DocumentAttributeAudio.Flags.voice) ? Kind.Voice : Kind.Audio;
        // Видео, отправленное «как файл», часто приходит без пометки: смотрим на тип и расширение
        return video != null || d.mime_type?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true
            || VideoExt.Any(x => FileName(d).EndsWith(x, StringComparison.OrdinalIgnoreCase)) ? Kind.Video : Kind.Document;
    }

    private static ulong? StrippedHash(PhotoSizeBase[]? sizes) =>
        Stripped(sizes) is { } bytes ? Preview.Hash(Preview.ToJpeg(bytes)) : null;

    public static byte[]? Stripped(PhotoSizeBase[]? sizes) => sizes?.OfType<PhotoStrippedSize>().FirstOrDefault()?.bytes;

    // ---------------------------------------------------------------- ссылки и тексты

    private static Entry? OfText(Message m, int minLen)
    {
        var urls = Urls(m);
        if (urls.Count > 0) return new(Kind.Link, KeyId(string.Join('\n', urls)), 0, 0, Cut(urls[0], 200), m.date, Cap: CaptionHash(m.message));
        var text = NormText(m.message);
        return text.EnumerateRunes().Count() < minLen ? null : new(Kind.Text, KeyId(text), 0, 0, Cut(text, 80), m.date, Cap: CaptionHash(m.message));
    }

    public static string NormText(string? text) =>
        string.Join(' ', (text ?? "").ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Очищенные ссылки сообщения: из текста, скрытые под словами и из предпросмотра.</summary>
    private static List<string> Urls(Message m)
    {
        var urls = new HashSet<string>();
        var text = m.message ?? "";
        foreach (var e in m.entities ?? [])
            if (e is MessageEntityUrl && e.offset >= 0 && e.offset < text.Length) urls.Add(NormUrl(text.Substring(e.offset, Math.Min(e.length, text.Length - e.offset))));
            else if (e is MessageEntityTextUrl { url.Length: > 0 } t) urls.Add(NormUrl(t.url));
        if (m.media is MessageMediaWebPage { webpage: WebPage { url: not null } page }) urls.Add(NormUrl(page.url));
        urls.Remove("");
        return [.. urls.Order(StringComparer.Ordinal)];
    }

    [GeneratedRegex(@"^(utm_.*|fbclid|gclid|yclid|igshid|si|ref|ref_src|mc_cid|mc_eid)$")]
    private static partial Regex Tracking();

    /// <summary>Ссылка без https://, www, «/» в конце, якоря и меток вроде utm_source.</summary>
    public static string NormUrl(string url)
    {
        var u = url.Trim();
        if (!u.Contains("://")) u = "http://" + u;
        u = u[(u.IndexOf("://", StringComparison.Ordinal) + 3)..];
        if (u.IndexOf('#') is >= 0 and var hash) u = u[..hash];
        var query = "";
        if (u.IndexOf('?') is >= 0 and var q) (u, query) = (u[..q], u[(q + 1)..]);
        var slash = u.IndexOf('/');
        var (host, path) = slash < 0 ? (u, "") : (u[..slash], u[slash..]);
        host = host[(host.LastIndexOf('@') + 1)..];
        if (host.IndexOf(':') is >= 0 and var port) host = host[..port];
        host = host.ToLowerInvariant();
        if (host.StartsWith("www.")) host = host[4..];
        var pairs = query.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.IndexOf('=') is >= 0 and var i ? (Key: Decode(p[..i]), Value: Decode(p[(i + 1)..])) : (Key: Decode(p), Value: ""))
            .Where(p => !Tracking().IsMatch(p.Key.ToLowerInvariant()))
            .OrderBy(p => p.Key, StringComparer.Ordinal).ThenBy(p => p.Value, StringComparer.Ordinal)
            .Select(p => $"{Encode(p.Key)}={Encode(p.Value)}").ToList();
        return host + path.TrimEnd('/') + (pairs.Count > 0 ? "?" + string.Join('&', pairs) : "");
    }

    private static string Decode(string s) => Uri.UnescapeDataString(s.Replace('+', ' '));
    private static string Encode(string s) => Uri.EscapeDataString(s).Replace("%20", "+");

    /// <summary>Число вместо длинного ключа — как ID у файла.</summary>
    public static long KeyId(string key) =>
        (long)(System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(MD5.HashData(Encoding.UTF8.GetBytes(key))) >> 1);

    public static string CaptionHash(string? text) =>
        (text ?? "").Trim() is { Length: > 0 } t ? Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(t)))[..12] : "";

    // Знаки ссылки перечислены: у [^…] без учёта регистра .NET вместе с «K» (знак кельвина) исключает и обычную k
    [GeneratedRegex("""(?:https?://|tg://|www\.)[!#-;=?-{}~]+|(?<![\w@.])(?:[a-z0-9-]+\.)+[a-z]{2,}/[!#-;=?-{}~]*|(?<![\w.])@[a-z]\w{3,31}""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Links();

    /// <summary>Отпечаток подписи без ссылок, @имён и лишних пробелов. Пусто — кроме них в подписи ничего нет.</summary>
    public static string CaptionWithoutLinks(string? text) =>
        CaptionHash(string.Join(' ', Links().Replace(text ?? "", " ").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));

    /// <summary>Не больше n знаков, не разрезая эмодзи пополам.</summary>
    public static string Cut(string s, int n) => s.Length <= n ? s : string.Concat(s.EnumerateRunes().Take(n));
}
