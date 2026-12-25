using Hub.Dedup;
using TL;
using static Hub.Tests.Dedup.Make;

namespace Hub.Tests.Dedup;

/// <summary>Лишнее не удаляется, а решения человека не забываются.</summary>
public sealed class SafetyTests : EngineTest
{
    private static MessageMedia Doc(long id, int size, string mime, params DocumentAttribute[] a) => new MessageMediaDocument
    {
        flags = MessageMediaDocument.Flags.has_document, document = new Document { id = id, file_reference = [1], mime_type = mime, size = size, attributes = a },
    };

    private static MessageMedia File(string kind, long id) => kind switch
    {
        "стикер" => Doc(id, 20_000, "image/webp", new DocumentAttributeImageSize { w = 512, h = 512 }, new DocumentAttributeSticker { alt = "x" }, new DocumentAttributeFilename { file_name = "sticker.webp" }),
        "голосовое" => Doc(id, 20_000, "audio/ogg", new DocumentAttributeAudio { duration = 5, flags = DocumentAttributeAudio.Flags.voice }),
        "музыка" => Doc(id, 4_000_000, "audio/mpeg", new DocumentAttributeAudio { duration = 180 }, new DocumentAttributeFilename { file_name = $"Песня {id}.mp3" }),
        _ => Doc(id, 4_000_000, "application/zip", new DocumentAttributeFilename { file_name = "архив.zip" }),
    };

    /// <summary>Наблюдение с удалением: перед каждой проверкой выполняется следующий шаг.</summary>
    private async Task Watch(params Action[] steps)
    {
        Cfg.HistoryWait = 0;
        using var stop = new CancellationTokenSource();
        var n = 0;
        Engine e = null!;
        OnPause = () =>
        {
            if (!e.Resting) return;
            if (n < steps.Length) steps[n++](); else stop.Cancel();
        };
        e = New();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => e.Watch(Group, true, stop.Token));
        OnPause = null;
    }

    [Theory, InlineData("стикер"), InlineData("голосовое"), InlineData("музыка"), InlineData("документ")]
    public async Task Same_size_is_not_a_duplicate(string kind)
    {
        Cfg.Loose = true;
        Put(Group, Msg(1, media: File(kind, 1)), Msg(2, media: File(kind, 2)), Msg(3, media: File(kind, 1)));
        await New().Check(Group, false, None);
        await New().DeleteReport(Group, null, None);
        Assert.Equal([1, 2], Ids(Group));
        await Watch(() => Put(Group, Msg(4, media: File(kind, 3))), () => Put(Group, Msg(5, media: File(kind, 2))));
        Assert.Equal([1, 2, 4], Ids(Group));
    }

    [Fact]
    public async Task Protected_is_not_offered_for_deletion()
    {
        Put(Group, Msg(1, media: Photo(1)), Msg(2, media: Photo(1)).Replied(), Msg(3, media: Photo(1)).Pinned(), Msg(4, media: Photo(1)), Msg(5, "своё", Photo(1)).Replied());
        for (var i = 0; i < 2; i++)   // и когда сообщения только что прочитаны, и когда известны из базы
        {
            var r = await New().Check(Group, false, None);
            Assert.Equal((1, 3, 0, 0), (r.ToDelete, r.Protected, r.OwnCaption, r.InAlbum));
            Assert.Contains("на него ответили: 2, закреплено: 1", r.Text);
        }
        var items = New().ReviewReport(Group)!.Groups[0].Items;
        Assert.Equal([2, 3, 5], items.Where(i => i.Guarded && i.Locked && !i.Delete && !i.OwnCaption).Select(i => i.Id));
        Assert.Equal("останется: на него ответили", items.Single(i => i.Id == 2).Note);

        // Настройку выключили: следующая проверка снова предлагает
        Cfg.ProtectReplied = false;
        Assert.Equal(2, (await New().Check(Group, false, None)).ToDelete);
    }

    [Fact]
    public async Task Protection_found_during_deletion_is_remembered()
    {
        Put(Group, Msg(1, media: Photo(1)), Msg(2, media: Photo(1)), Msg(3, media: Photo(1)));
        await New().Check(Group, false, None);
        ((Message)In(Group)[1]).Replied();   // ответили уже после проверки
        Assert.Equal(1, await New().DeleteReport(Group, Ask, None));
        Assert.True(New().ReviewReport(Group)!.Groups[0].Items.Single(i => i.Id == 2).Guarded);
        Assert.Equal(0, New().Pending(Group.Id).Count);
        var r = await New().Check(Group, false, None);
        Assert.Equal((0, 1), (r.ToDelete, r.Protected));
    }

    /// <summary>База прежней версии ничего не знает о защите: сообщения один раз перечитываются.</summary>
    [Fact]
    public async Task Old_base_learns_protection_once()
    {
        Put(Group, Msg(1, media: Photo(1)), Msg(2, media: Photo(1)));
        await New().Check(Group, false, None);
        using (var con = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={PathOf($"scan_{Group.Id}.db")};Pooling=False"))
        {
            con.Open();
            using var c = con.CreateCommand();
            c.CommandText = "DROP TABLE guard";
            c.ExecuteNonQuery();
        }
        ((Message)In(Group)[1]).Replied();
        Assert.Equal(1, (await New().Check(Group, false, None)).Protected);
    }

    [Fact]
    public async Task Changed_file_is_not_offered_again()
    {
        Put(Group, Msg(1, media: Video(10)), Msg(2, media: Video(10)));
        await New().Check(Group, false, None);
        In(Group)[1] = Msg(2, media: Video(77, 555));
        Assert.Equal(0, await New().DeleteReport(Group, Ask, None));
        Assert.Equal(0, (await New().Check(Group, false, None)).ToDelete);
    }

    [Fact]
    public async Task Kept_copy_is_not_marked_again()
    {
        Put(Group, Msg(1, media: Photo(1)), Msg(2, media: Photo(1)));
        var e = New();
        await e.Check(Group, false, None);
        var r = e.ReviewReport(Group)!;
        r.Groups[0].Items[1].Delete = false;
        e.SaveReview(r);
        for (var i = 0; i < 2; i++)   // сразу и после новой проверки
        {
            var item = e.ReviewReport(Group)!.Groups[0].Items[1];
            Assert.Equal((false, true, Planned.KeptByUser), (item.Delete, item.Kept, item.Note));
            await e.Check(Group, false, None);
        }
    }

    [Fact]
    public async Task Cross_respects_kept()
    {
        Put(Group, Msg(2, media: Video(10)), Msg(3, media: Video(11)));
        Put(Other, Msg(1, media: Video(10)), Msg(2, media: Video(11)));
        var e = New();
        e.SaveKept(Group.Id, [2]);
        await e.Cross(Group, Other, Ask, None);
        Assert.Equal([2], Ids(Group));
    }

    [Theory, InlineData(Keep.Newest), InlineData(Keep.Largest), InlineData(Keep.Earliest)]
    public async Task Watch_deletes_only_when_earliest_is_kept(Keep keep)
    {
        Cfg.Keep = keep;
        Put(Group, Msg(1, media: Video(10)));
        await Watch(() => Put(Group, Msg(2, media: Video(10))));
        Assert.Equal(keep == Keep.Earliest ? [1] : [1, 2], Ids(Group));
        if (keep != Keep.Earliest) Assert.Contains("лишь записывать найденное", Out.All);
    }

    [Fact]
    public async Task Protected_author_is_looked_up_once()
    {
        Cfg.ProtectAuthors = ["@Author"];
        Put(Group, Msg(1, media: Video(10)));
        await Watch([.. Enumerable.Range(2, 10).Select(i => (Action)(() => Put(Group, i == 5 ? Msg(i, media: Video(10)).By(42) : Msg(i, media: Video(10)))))]);
        Assert.Equal(1, Tg.Resolves);
        Assert.Equal([1, 5], Ids(Group));
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task Interrupted_deletion_can_be_restored(bool deleted)
    {
        Cfg.Trash = Trash.Id;
        Put(Group, Msg(1, media: Video(10)), Msg(2, media: Video(10)));
        var e = New();
        await e.Check(Group, false, None);
        using var stop = new CancellationTokenSource();
        void Break(int[] _) { stop.Cancel(); throw new IOException(); }
        if (deleted) Tg.AfterDelete = Break; else Tg.OnDelete = Break;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => e.DeleteReport(Group, Ask, stop.Token));
        (Tg.AfterDelete, Tg.OnDelete) = (null, null);
        Assert.Empty(Stats.Deleted(Dir, Group.Id));   // в сводку такое не входит
        await e.Restore(Group, "24ч", Ask, None);
        Assert.Equal(2, Ids(Group).Length);           // вернулось или и не пропадало, но не удвоилось
        if (!deleted) Assert.Contains("Возвращать нечего", Out.All);
    }

    [Fact]
    public async Task Repeated_drops_wait_longer_and_are_reported()
    {
        Put(Group, Msg(1, media: Video(10)));
        Tg.OnHistory = n => { if (n <= 6) throw new IOException("x"); };
        await New().Check(Group, false, None);
        Assert.Single(Out.Lines, l => l.Contains("Telegram не отвечает на запрос"));
        Assert.Contains("Telegram снова отвечает", Out.All);
    }
}
