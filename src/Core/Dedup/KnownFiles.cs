using System.Globalization;

namespace Hub.Dedup;

/// <summary>Какие фото и файлы уже есть в группе и с какими подписями: из базы проверки дублей. Пересылка по нему узнаёт повторы.</summary>
public sealed class KnownFiles
{
    private readonly HashSet<(bool Photo, long Fid)> _files = [], _unclear = [];
    private readonly HashSet<(bool Photo, long Fid, ulong Caption)> _captions = [];

    /// <summary>До какого сообщения группа просмотрена.</summary>
    public int LastId { get; init; }

    /// <param name="caption">отпечаток подписи; null — запись старая, подпись неизвестна</param>
    public void Add(Kind kind, long fid, string? caption)
    {
        if (kind.IsText()) return;
        var file = (kind == Kind.Photo, fid);
        _files.Add(file);
        if (caption == null) _unclear.Add(file);
        else if (caption != "" && Number(caption) is { } n) _captions.Add((file.Item1, fid, n));
    }

    public bool Has(bool photo, long fid) => _files.Contains((photo, fid));
    /// <summary>Подписи всех копий этого файла известны.</summary>
    public bool CaptionsKnown(bool photo, long fid) => !_unclear.Contains((photo, fid));
    public bool HasCaption(bool photo, long fid, string caption) => Number(caption) is { } n && _captions.Contains((photo, fid, n));

    private static ulong? Number(string hash) => ulong.TryParse(hash, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var n) ? n : null;
}
