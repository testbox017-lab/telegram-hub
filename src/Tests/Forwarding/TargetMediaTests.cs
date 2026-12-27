using Hub.Dedup;
using Hub.Forwarding;
using TL;
using static Hub.Tests.Forwarding.Make;

namespace Hub.Tests.Forwarding;

/// <summary>Пересылка сверяется с тем, что уже есть в получателе.</summary>
public sealed class TargetMediaTests : EngineTest
{
    public TargetMediaTests() => Cfg.SkipDuplicates = true;

    /// <summary>База вкладки «Дубликаты», как после проверки получателя.</summary>
    private void Checked(int lastId, params Message[] msgs)
    {
        var cache = new Cache { LastId = lastId, Messages = msgs.Length, Reset = true };
        foreach (var m in msgs) cache.Files[m.id] = MessageInfo.Of(m, 10)!;
        new Store(Dir, 72).Save(Dst.Id, cache);
    }

    private static MessageMedia Shot(long id) => new MessageMediaPhoto
    {
        flags = MessageMediaPhoto.Flags.has_photo, photo = new Photo { id = id, file_reference = [1], sizes = [new PhotoSize { type = "x", w = 10, h = 10, size = 5 }] },
    };

    [Fact]
    public async Task Files_known_to_dedup_are_not_sent()
    {
        Checked(50, Msg(7, "", Shot(1)), Msg(8, "", Video(2)));
        History(Src, Msg(1, "", Shot(1)), Msg(2, "", Video(2)), Msg(3, "", Shot(3)), Msg(4, "текст"), Msg(5, "", Shot(2)));
        var e = New();
        await Run(e);
        Assert.Equal("3,4,5", Show(Tg.Forwarded()));   // фото и видео с одним номером — разные файлы
        Assert.Equal(2, e.State.DupCount("1->10"));
        Assert.Equal(5, Last());
    }

    [Fact]
    public async Task New_caption_is_sent_once()
    {
        Checked(50, Msg(7, "старая", Shot(1)), Msg(8, "", Shot(2)));
        History(Src, Msg(1, "старая", Shot(1)), Msg(2, "новая", Shot(1)), Msg(3, "новая", Shot(1)), Msg(4, " новая ", Shot(2)), Msg(5, "", Shot(1)));
        await Run();
        Assert.Equal("2,4", Show(Tg.Forwarded()));
        Assert.Contains("повторов с новой подписью (не пропускаются, чтобы не потерять текст): 2", Out.All);
        History(Src2, Msg(1, "новая", Shot(1)), Msg(2, "третья", Shot(1)));
        await Run(src: Src2);   // после перезапуска
        Assert.Equal("2,4 | 2", Show(Tg.Forwarded()));
    }

    [Fact]
    public async Task Album_with_something_new_goes_whole()
    {
        Checked(50, Msg(7, "", Shot(1)), Msg(8, "", Shot(2)));
        History(Src, Msg(1, "", Shot(1), 5), Msg(2, "", Shot(9), 5), Msg(3, "", Shot(1), 6), Msg(4, "", Shot(2), 6), Msg(5, "к альбому", Shot(1), 7), Msg(6, "", Shot(2), 7));
        await Run();
        Assert.Equal("1,2 | 5,6", string.Join(" | ", Tg.Forwarded().SelectMany(i => i).Chunk(2).Select(p => string.Join(",", p))));
    }

    [Fact]
    public async Task What_came_after_the_check_is_read()
    {
        Checked(50, Msg(7, "", Shot(1)));
        History(Dst, Msg(7, "", Shot(1)), Msg(60, "", Shot(2)), Msg(61, "своя", Shot(3)));
        History(Src, Msg(1, "", Shot(2)), Msg(2, "своя", Shot(3)), Msg(3, "", Shot(4)));
        await Run();
        Assert.Equal("3", Show(Tg.Forwarded()));
        Assert.Equal((50, 61), New().Seen.LearnedPart(Dst.RawId));
        Assert.DoesNotContain("просмотрен не весь", Out.All);
    }

    [Fact]
    public async Task Changed_base_is_read_again()
    {
        Checked(50, Msg(7, "", Shot(1)));
        History(Src, Msg(1, "", Shot(1)));
        var e = New();
        await Run(e);
        Checked(70, Msg(7, "", Shot(1)), Msg(65, "", Shot(2)));
        File.SetLastWriteTimeUtc(new Store(Dir, 72).PathOf(Dst.Id), DateTime.UtcNow.AddMinutes(1));
        Tg.Histories[1].AddRange([Msg(2, "", Shot(2)), Msg(3, "", Shot(3))]);
        await Run(e);
        Assert.Equal("3", Show(Tg.Forwarded()));
    }

    [Fact]
    public async Task Unread_target_is_reported_once_and_not_read()
    {
        History(Dst, Enumerable.Range(1, 20_001).Select(i => Msg(i, "", Photo(i))));
        History(Src, Msg(1, "", Photo(5)));
        var e = New();
        await Run(e);
        Assert.Equal("1", Show(Tg.Forwarded()));
        Tg.Histories[1].Add(Msg(2, "", Photo(100_000)));
        await Run(e);
        Assert.Single(Out.Lines, l => l.Contains("просмотрен не весь"));
        Assert.True(Tg.HistoryCalls < 15);
    }

    [Fact]
    public async Task Interrupted_full_check_is_reported()
    {
        Checked(50, Msg(7, "", Shot(1)));
        History(Dst, Msg(7, "", Shot(1)), Msg(60, "", Shot(2)));
        History(Src, Msg(1, "", Shot(2)));
        await Run();
        Checked(5);   // «Проверить всё заново» только началась
        Tg.Histories[1].Add(Msg(2, "", Shot(2)));
        await Run();
        Assert.Empty(Tg.Sends);
        Assert.Contains("просмотрен не весь", Out.All);
        await New().LearnMedia(Dst, None);
        Assert.Equal((5, 60), New().Seen.LearnedPart(Dst.RawId));
        Tg.Histories[1].Add(Msg(3, "", Shot(1)));
        await Run();
        Assert.Empty(Tg.Sends);
    }

    [Fact]
    public async Task Channel_signature_is_not_a_new_caption()
    {
        Checked(50, Msg(7, "", Shot(1)), Msg(8, "текст\n\nмой канал", Shot(2)));
        (Cfg.Copy, Cfg.Rules) = (true, new() { Append = "мой канал" });
        History(Src, Msg(1, "", Shot(1)), Msg(2, "текст", Shot(2)), Msg(3, "другой", Shot(2)));
        await Run();
        Assert.Contains("другой", Assert.Single(Assert.Single(Tg.Sends).Texts));
        History(Src2, Msg(1, "другой", Shot(2)));
        await Run(src: Src2);
        Assert.Single(Tg.Sends);
    }

    [Fact]
    public async Task Media_with_unknown_captions_is_not_repeated()
    {
        File.WriteAllText(Path.Combine(Dir, "media_seen.json"), """{"10":["p1"]}""");
        History(Src, Msg(1, "подпись", Photo(1)));
        await Run();
        Assert.Empty(Tg.Sends);
    }

    [Fact]
    public async Task Fresh_album_of_repeats_waits_in_live_mode()
    {
        Checked(50, Msg(7, "", Shot(1)));
        History(Src, Msg(1, "", Shot(1), 5, DateTime.UtcNow));
        await Run(live: true);
        Assert.Equal(0, Last());   // вторая часть альбома ещё может прийти
    }
}
