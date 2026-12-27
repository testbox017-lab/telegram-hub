using Hub.Dedup;
using TL;

namespace Hub.Forwarding;

/// <summary>Новое, повтор или повтор с подписью, которой в получателе ещё нет.</summary>
public enum Novelty { New, NewCaption, Repeat }

/// <summary>Что уже есть в получателе: отправленное и прочитанное пересылкой, база «Дубликатов» и поставленное в очередь сейчас.</summary>
public sealed class TargetMedia(HashSet<string> seen, KnownFiles? files)
{
    private readonly HashSet<string> _queued = [];   // поставлено в очередь в этом запуске

    public void Queue(Post post) => _queued.UnionWith(post.Marks);

    public Novelty Of(Message m, TextRules? rules)
    {
        var keys = SeenMedia.Keys(m);
        if (keys.Count == 0) return Novelty.New;
        var (photo, fid) = m.media is MessageMediaPhoto { photo: Photo p } ? (true, p.id) : (false, ((Document)((MessageMediaDocument)m.media).document).id);
        var inFiles = files?.Has(photo, fid) == true;
        if (!inFiles && !SeenMedia.Has(seen, m, keys) && !keys.Any(_queued.Contains)) return Novelty.New;

        // Подпись канала, которую добавляет сама программа, новым текстом не считается
        var own = rules == null ? m.message : TextEdit.Transform(m.message, m.entities, rules, false).Text;
        if (string.IsNullOrWhiteSpace(own)) return Novelty.Repeat;
        // Неизвестно, с какими подписями файл уже есть (список прежних версий): лучше не прислать, чем прислать второй раз
        if (inFiles ? !files!.CaptionsKnown(photo, fid) : !keys.Any(k => Has(SeenMedia.CaptionsKnown(k)))) return Novelty.Repeat;
        var signed = rules == null ? own : TextEdit.Transform(m.message, m.entities, rules, true).Text;
        return new[] { m.message, own, signed }.Select(MessageInfo.CaptionHash).Where(h => h != "")
            .Any(h => inFiles && files!.HasCaption(photo, fid, h) || keys.Any(k => Has(SeenMedia.Caption(k, h)))) ? Novelty.Repeat : Novelty.NewCaption;
    }

    private bool Has(string mark) => seen.Contains(mark) || _queued.Contains(mark);
}
