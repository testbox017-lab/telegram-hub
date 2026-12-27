using Hub;
using Hub.Dedup;
using TL;
using static Hub.Tests.Dedup.Make;

namespace Hub.Tests.Dedup;

public sealed class CheckTests : EngineTest
{
    private static string Report => $"duplicates_report_{Group.Id}.csv";

    [Fact]
    public async Task FindsAndDeletesOnlyDuplicates()
    {
        Put(Group, Msg(1, media: Video(10)), Msg(2, media: Video(11)), Msg(3, media: Video(10)), Msg(4, "короткий"), Msg(5, media: Video(10)), new MessageService { id = 6 });
        var e = New();
        var r = await e.Check(Group, false, None);
        Assert.Equal((4, 2), (r.Files, r.ToDelete));
        Assert.Empty(Tg.Deleted);
        Assert.Equal(["да", "да"], Column(Report, "Удалить"));
        Assert.Equal(2, await e.DeleteReport(Group, Ask, None));
        Assert.Equal([1, 2, 4, 6], Ids(Group));
        Assert.Single(Asked);
        Assert.Equal(["удалено", "удалено"], Column(Report, "Удалить"));
        Assert.Equal(["3", "5"], Column($"deleted_{Group.Id}.csv", "ID удалённого"));
        Assert.Equal(0, await e.DeleteReport(Group, Ask, None));   // второй раз удалять нечего
        Assert.Equal(0, (await e.Check(Group, false, None)).ToDelete);
        Assert.Equal(0, Out.Awake);
    }

    [Fact]
    public async Task NoAnswerNoDeletion()
    {
        Put(Group, Msg(1, media: Video(10)), Msg(2, media: Video(10)));
        Answer = _ => false;
        await New().Check(Group, false, None);
        await New().DeleteReport(Group, Ask, None);
        Assert.Empty(Tg.Deleted);
    }

    /// <summary>Главное правило: размер в байтах — не признак дубля у фото.</summary>
    [Fact]
    public async Task SameSizePhotosAreNotDuplicates()
    {
        Cfg.Loose = true;
        Put(Group, Msg(1, media: Photo(1)), Msg(2, media: Photo(2)), Msg(3, media: Photo(1)));
        Assert.Equal(1, (await New().Check(Group, false, None)).ToDelete);
        Assert.Equal(["3"], Column(Report, "ID дубля"));
    }

    [Fact]
    public async Task OriginalGoneKeepsLastCopy()
    {
        Put(Group, Msg(1, media: Video(10)), Msg(2, media: Video(10)));
        await New().Check(Group, false, None);
        In(Group).RemoveAll(m => m.ID == 1);
        Assert.Equal(0, await New().DeleteReport(Group, Ask, None));
        Assert.Equal([2], Ids(Group));
        Assert.Contains("последние копии", Out.All);
        Assert.Equal(0, (await New().Check(Group, false, None)).ToDelete);
    }

    /// <summary>Файл в сообщении заменили после проверки: это уже не дубль.</summary>
    [Fact]
    public async Task EditedMessageIsNotDeleted()
    {
        Put(Group, Msg(1, media: Video(10)), Msg(2, media: Video(10)));
        await New().Check(Group, false, None);
        In(Group)[1] = Msg(2, media: Video(77, 555));
        Assert.Equal(0, await New().DeleteReport(Group, Ask, None));
        Assert.Contains("не тот же файл", Out.All);
    }

    [Fact]
    public async Task ProtectedMessagesStay()
    {
        Cfg.ProtectAuthors = ["@author"];
        Put(Group, Msg(1, media: Video(10)), Msg(2, media: Video(10)).Pinned(), Msg(3, media: Video(10)).Replied(), Msg(4, media: Video(10)).By(42), Msg(5, media: Video(10)).By(43));
        await New().Check(Group, false, None);
        await New().DeleteReport(Group, Ask, None);
        Assert.Equal([1, 2, 3, 4], Ids(Group));
    }

    [Fact]
    public async Task FloodPauseCountsDown()
    {
        Put(Group, Msg(1, media: Video(10)));
        Tg.OnHistory = n => { if (n == 1) throw FakeTelegram.Error("FLOOD_WAIT_X", 420, 31); };
        await New().Check(Group, false, None);
        Assert.Contains("Telegram ограничил частоту запросов, продолжу через 32 с", Out.Notes);
        Assert.Contains("Продолжаю…", Out.Notes);

        var left = new List<string>();
        await Countdown.Wait(3, left.Add, Task.Delay, None);
        Assert.Equal(["2 с", "1 с"], left.Skip(1));
        Assert.Equal(["59 с", "5 мин 07 с", "1 ч 01 мин 01 с", "26 ч 00 мин 00 с"], new double[] { 59, 307, 3661, 93600 }.Select(Fmt.Left));
    }

    [Fact]
    public async Task UnknownAuthorStopsDeletion()
    {
        Cfg.ProtectAuthors = ["@nobody"];
        Put(Group, Msg(1, media: Video(10)), Msg(2, media: Video(10)));
        await New().Check(Group, false, None);
        await Assert.ThrowsAsync<StopException>(() => New().DeleteReport(Group, Ask, None));
        Assert.Empty(Tg.Deleted);
    }

    [Fact]
    public async Task CaptionsAndPartsOfAlbumsAreNotMarked()
    {
        Put(Group, Msg(1, media: Photo(1), album: 5), Msg(2, media: Photo(2), album: 5), Msg(3, media: Photo(1), album: 6), Msg(4, media: Photo(9), album: 6), Msg(5, "своё", Photo(2)),
            Msg(6, media: Photo(1), album: 7), Msg(7, media: Photo(2), album: 7));
        var r = await New().Check(Group, false, None);
        Assert.Equal((2, 1, 1), (r.ToDelete, r.OwnCaption, r.InAlbum));
        await New().DeleteReport(Group, Ask, None);
        Assert.Equal([1, 2, 3, 4, 5], Ids(Group));
    }

    [Fact]
    public async Task StopCrane()
    {
        Put(Group, Enumerable.Range(1, 300).Select(i => Msg(i, media: Video(i <= 150 ? 1 : i))));
        await New().Check(Group, false, None);
        Assert.Equal(0, await New().DeleteReport(Group, null, None));   // без вопросов
        Assert.Contains("СТОП-КРАН", Out.All);
        Answer = n => n == 1;                                           // второй вопрос — «нет»
        Assert.Equal(0, await New().DeleteReport(Group, Ask, None));
        Assert.True(Asked[1].Alarm);
        Assert.Empty(Tg.Deleted);
        Answer = _ => true;
        Assert.Equal(149, await New().DeleteReport(Group, Ask, None));
        Assert.Equal([100, 49], Tg.Deleted.Select(d => d.Length));
        Assert.Null(Engine.StopCrane(2000, 100_000, Cfg));
        Assert.NotNull(Engine.StopCrane(2001, 100_000, Cfg));
    }

    [Fact]
    public async Task KeptByUserStaysAfterNewChecks()
    {
        Put(Group, Msg(1, media: Video(10)), Msg(2, media: Video(10)), Msg(3, media: Video(10)));
        var e = New();
        await e.Check(Group, false, None);
        var review = e.ReviewReport(Group)!;
        Assert.True(review.Groups[0].Items[0].Locked);
        review.Groups[0].Items.Single(i => i.Id == 2).Delete = false;
        e.SaveReview(review);
        Assert.Equal(1, e.Pending(Group.Id).Count);
        var r = await New().Check(Group, false, None);
        Assert.Equal((1, 1), (r.ToDelete, r.KeptByUser));
        await New().DeleteReport(Group, Ask, None);
        Assert.Equal([1, 2], Ids(Group));
    }

    [Fact]
    public async Task OwnCaptionsAreMarkedOnlyByHand()
    {
        // 3 — часть альбома, 4 человек раньше отметил и снова снял
        Put(Group, Msg(1, media: Photo(1)), Msg(2, "своё", Photo(1)), Msg(3, "альбом", Photo(1), album: 7), Msg(9, media: Photo(9), album: 7), Msg(4, "ещё", Photo(1)));
        var e = New();
        await e.Check(Group, false, None);
        ReviewItem Item(Review r, int id) => r.Groups[0].Items.Single(i => i.Id == id);
        foreach (var on in (bool[])[true, false])
        {
            var r = e.ReviewReport(Group)!;
            Assert.True(Item(r, 2).OwnCaption && !Item(r, 3).OwnCaption && !Item(r, 1).OwnCaption);
            Item(r, 4).Delete = on;
            e.SaveReview(r);
        }
        var review = e.ReviewReport(Group)!;
        Assert.Equal([2], review.Groups.SelectMany(g => g.Items).Where(i => i.OwnCaption).Select(i => i.Id));
        Item(review, 2).Delete = true;
        e.SaveReview(review);
        Assert.Equal(1, e.Pending(Group.Id).Count);

        // Автоудаление сначала проверяет заново, и ручные отметки ему не достаются
        Cfg.AutoDelete = true;
        await New().Auto(Group, None);
        Assert.Empty(Tg.Deleted);

        // Удаление человеком: отмеченный уходит, остальные на месте
        e = New();
        review = e.ReviewReport(Group)!;
        Item(review, 2).Delete = true;
        e.SaveReview(review);
        Assert.Equal(1, await New().DeleteReport(Group, Ask, None));
        Assert.Equal([1, 3, 4, 9], Ids(Group).Order());
    }

    [Fact]
    public async Task AlbumWithOwnCaptionIsMarkedWhole()
    {
        // 6 повторяет альбом 5 целиком, 7 — только наполовину, в 8 обе копии внутри самого альбома, 9 человек решил оставить
        Put(Group, Msg(1, "было", Photo(1), album: 5), Msg(2, media: Photo(2), album: 5), Msg(3, "стало", Photo(1), album: 6), Msg(4, media: Photo(2), album: 6),
            Msg(5, "и ещё", Photo(1), album: 7), Msg(6, media: Photo(9), album: 7), Msg(7, media: Photo(8), album: 8), Msg(8, "своё", Photo(8), album: 8),
            Msg(9, "снова", Photo(1), album: 9), Msg(10, media: Photo(2), album: 9));
        await New().Check(Group, false, None);
        New().SaveKept(Group.Id, [10]);
        var review = New().ReviewReport(Group)!;
        var marked = review.Groups.SelectMany(g => g.Items).Where(i => i.OwnCaption).ToList();
        Assert.Equal([3, 4], marked.Select(i => i.Id).Order());
        Assert.All(marked, i => Assert.Equal(2, i.Album.Count));
        Assert.Equal([5, 8, 9], review.Groups.SelectMany(g => g.Items).Where(i => i.AlbumPart).Select(i => i.Id).Order());
        Assert.Equal([10], review.Groups.SelectMany(g => g.Items).Where(i => i.Kept).Select(i => i.Id));
        foreach (var i in marked) i.Delete = true;
        New().SaveReview(review);
        Assert.Equal(2, await New().DeleteReport(Group, Ask, None));
        Assert.Equal([1, 2, 5, 6, 7, 8, 9, 10], Ids(Group).Order());

        // Части альбомов: уходит только повторившееся, оригиналы и остальное на месте
        review = New().ReviewReport(Group)!;
        foreach (var i in review.Groups.SelectMany(g => g.Items).Where(i => i.AlbumPart)) i.Delete = true;
        New().SaveReview(review);
        Assert.Equal(3, await New().DeleteReport(Group, Ask, None));
        Assert.Equal([1, 2, 6, 7, 10], Ids(Group).Order());
    }

    private async Task<Review> CheckAndMark(bool parts = false, int maxGroups = 300)
    {
        await New().Check(Group, false, None);
        Cfg.MaxGroups = maxGroups;
        var review = New().ReviewReport(Group)!;
        review.MarkTextSafe(parts);
        New().SaveReview(review);
        return review;
    }

    [Fact]
    public async Task TextSafeKeepsEveryCaption()
    {
        // У оригинала подписи нет. «а» есть у 2, 3 и 5: останется самая ранняя. «б» одна, «в» человек решил оставить
        Put(Group, Msg(1, media: Photo(1)), Msg(2, "а", Photo(1)), Msg(3, "а", Photo(1)), Msg(4, "б", Photo(1)), Msg(5, " а ", Photo(1)), Msg(6, "в", Photo(1)), Msg(7, "в", Photo(1)),
            Msg(8, media: Photo(2)), Msg(9, "а", Photo(2)));   // другое фото с той же подписью не в счёт
        New().SaveKept(Group.Id, [7]);
        var review = await CheckAndMark(maxGroups: 1);
        Assert.Contains("не потеряв текст: 3 и ещё 0", Out.All);
        Assert.Equal((3, 0), (review.ToDelete, review.TextSafe(false).Count));
        Assert.Equal(3, await New().DeleteReport(Group, Ask, None));
        Assert.Equal([1, 2, 4, 7, 8, 9], Ids(Group));
    }

    [Fact]
    public async Task TextSafeTakesWholeAlbumsAndPartsSeparately()
    {
        // 6 и 7 повторяют альбом 5 с одной и той же новой подписью, 8 — со своей, 9 — только наполовину
        Put(Group, Msg(1, "было", Photo(1), album: 5), Msg(2, media: Photo(2), album: 5), Msg(3, "стало", Photo(1), album: 6), Msg(4, media: Photo(2), album: 6),
            Msg(5, "стало", Photo(1), album: 7), Msg(6, media: Photo(2), album: 7), Msg(7, "своё", Photo(1), album: 8), Msg(8, media: Photo(2), album: 8),
            Msg(9, "ещё", Photo(1), album: 9), Msg(10, media: Photo(2), album: 9), Msg(11, media: Photo(9), album: 9));
        // Окно вмещает одну группу, но отмечается весь отчёт
        await CheckAndMark(maxGroups: 1);
        Assert.Equal(2, await New().DeleteReport(Group, Ask, None));
        Assert.Equal([1, 2, 3, 4, 7, 8, 9, 10, 11], Ids(Group));

        await CheckAndMark(parts: true);
        Assert.Equal(1, await New().DeleteReport(Group, Ask, None));   // без подписи только 10
        Assert.Equal([1, 2, 3, 4, 7, 8, 9, 11], Ids(Group));
    }

    [Theory]
    [InlineData("удалено")]
    [InlineData("изменено")]
    [InlineData("тоже отмечено")]
    [InlineData("отмечено вручную")]
    public async Task TextSafeIsVerifiedBeforeDeletion(string what)
    {
        Put(Group, Msg(1, media: Photo(1)), Msg(2, "а", Photo(1)), Msg(3, "а", Photo(1)));
        var review = await CheckAndMark();
        Assert.Equal(["", "2"], Column(Report, "Текст останется в"));
        if (what == "удалено") In(Group).RemoveAll(m => m.ID == 2);
        if (what == "изменено") ((Message)In(Group).Single(m => m.ID == 2)).message = "другое";
        if (what is "тоже отмечено" or "отмечено вручную")
        {
            review = New().ReviewReport(Group)!;   // обещание помнит и заново открытое окно
            review.Groups[0].Items.Single(i => i.Id == 2).Delete = true;
            if (what == "отмечено вручную") review.Groups[0].Items.Single(i => i.Id == 3).Delete = true;   // человек сам решил удалить обе
            New().SaveReview(review);
        }
        Assert.Equal(what switch { "тоже отмечено" => 1, "отмечено вручную" => 2, _ => 0 }, await New().DeleteReport(Group, Ask, None));
        Assert.Equal(what != "отмечено вручную", Ids(Group).Contains(3));
    }

    [Fact]
    public async Task MarkingPartsKeepsTheCopyThatHoldsTheText()
    {
        // 5 уходит под обещание, что «а» останется у 3: части альбомов не должны забрать 3
        Put(Group, Msg(1, media: Photo(1)), Msg(3, "а", Photo(1), album: 6), Msg(4, media: Photo(8), album: 6), Msg(5, "а", Photo(1)), Msg(6, "а", Photo(1), album: 7), Msg(7, media: Photo(9), album: 7));
        var review = await CheckAndMark();
        review.MarkTextSafe(true);
        New().SaveReview(review);
        Assert.Equal(2, await New().DeleteReport(Group, Ask, None));
        Assert.Equal([1, 3, 4, 7], Ids(Group));
    }

    [Fact]
    public async Task UnknownCaptionsAreReadBeforeDeciding()
    {
        // Записи прежней программы без подписей: 2 на самом деле со своей подписью, у 4 она такая же, как у оригинала
        Put(Group, Msg(1, media: Photo(1)), Msg(2, "своё", Photo(1)), Msg(3, "а", Photo(2)), Msg(4, "а", Photo(2)));
        var old = new Cache { LastId = 4, Messages = 4 };
        foreach (var (id, file) in ((int, long)[])[(1, 1), (2, 1), (3, 2), (4, 2)]) old.Files[id] = new(Kind.Photo, file, 5000, 0, "", T0, W: null);
        new Store(Dir, 72).Save(Group.Id, old);
        Assert.Empty(new Store(Dir, 72).Captions(Group.Id, [1, 2]));
        var r = await New().Check(Group, false, None);
        Assert.Equal((1, 1), (r.ToDelete, r.OwnCaption));
        Assert.Equal(["", "да"], Column(Report, "Удалить"));
        Assert.Equal("", new Store(Dir, 72).Captions(Group.Id, [1])[1]);
    }

    [Theory]
    [InlineData("Закат  https://example.com/a?b=1 ", "Закат")]
    [InlineData("Закат\nt.me/kanal/5", "Закат @kanal_two")]
    [InlineData("Закат www.example.com/x|вид", "Закат |вид")]
    [InlineData("https://example.com/1 @kanal", "")]
    public void LinksDoNotCount(string a, string b) => Assert.Equal(MessageInfo.CaptionWithoutLinks(b), MessageInfo.CaptionWithoutLinks(a));

    [Theory]
    [InlineData("Закат", "Рассвет")]
    [InlineData("Закат", "закат")]
    [InlineData("пишите на a@example.com", "пишите на b@example.com")]
    [InlineData("версия 1.2", "версия 1.3")]
    [InlineData("https://example.com/яхта", "https://example.com/")]
    public void TextStillCounts(string a, string b) => Assert.NotEqual(MessageInfo.CaptionWithoutLinks(b), MessageInfo.CaptionWithoutLinks(a));

    [Fact]
    public async Task CaptionsThatDifferByLinkOnly()
    {
        // 2 и 3 отличаются ссылкой, 4 текстом, у 5 одна ссылка, альбом 7 повторяет альбом 6 с другой ссылкой
        Put(Group, Msg(1, media: Photo(1)), Msg(2, "Закат @kanal_one", Photo(1)), Msg(3, "Закат https://example.com/3", Photo(1)), Msg(4, "Рассвет @kanal_one", Photo(1)), Msg(5, "https://example.com/5", Photo(1)),
            Msg(6, "Море @kanal_one", Photo(2), album: 6), Msg(7, media: Photo(3), album: 6), Msg(8, "Море @kanal_two", Photo(2), album: 7), Msg(9, media: Photo(3), album: 7));
        await New().Check(Group, false, None);
        Assert.Contains("ссылкой, @именем или пробелами: 3. Подпись из одних ссылок и @имён: 1.", Out.All);
        Assert.Contains("уйдёт «Закат https://example.com/3», останется «Закат @kanal_one»", Out.All);
        Assert.Contains("уйдёт «https://example.com/5», останется без подписи", Out.All);

        Out.Lines.Clear();
        await New().Check(Group, false, None);
        Assert.DoesNotContain("Читаю подписи", Out.All);   // тексты уже известны

        Cfg.MaxGroups = 1;
        var review = New().ReviewReport(Group)!;
        Assert.Empty(review.TextSafe(false));
        review.MarkLinkSafe(false);
        New().SaveReview(review);
        Assert.Equal(3, await New().DeleteReport(Group, Ask, None));
        Assert.Equal([1, 2, 4, 5, 6, 7], Ids(Group));
        review = New().ReviewReport(Group)!;
        review.MarkLinkSafe(true);
        New().SaveReview(review);
        Assert.Equal(1, await New().DeleteReport(Group, Ask, None));
        Assert.Equal([1, 2, 4, 6, 7], Ids(Group));
    }

    [Theory]
    [InlineData("Закат @kanal_new", 1)]   // у остающейся изменилась только ссылка
    [InlineData("Другое @kanal_one", 0)]
    [InlineData("@kanal_one", 0)]
    public async Task LinkOnlyDifferenceIsVerifiedBeforeDeletion(string edited, int deleted)
    {
        Put(Group, Msg(1, "Закат @kanal_one", Photo(1)), Msg(2, "Закат @kanal_two", Photo(1)));
        await New().Check(Group, false, None);
        var review = New().ReviewReport(Group)!;
        review.MarkLinkSafe(false);
        New().SaveReview(review);
        New().SaveReview(New().ReviewReport(Group)!);   // открыли и сохранили ещё раз: условие не забылось
        ((Message)In(Group)[0]).message = edited;
        Assert.Equal(deleted, await New().DeleteReport(Group, Ask, None));
    }

    [Fact]
    public async Task EditedCaptionIsReadAgain()
    {
        Put(Group, Msg(1, "Закат @kanal_one", Photo(1)), Msg(2, "Закат @kanal_two", Photo(1)));
        await New().Check(Group, false, None);
        ((Message)In(Group)[1]).message = "Рассвет @kanal_two";
        await New().Check(Group, true, None);
        Assert.Empty(New().ReviewReport(Group)!.LinkSafe(false));
    }

    [Fact]
    public async Task AlbumOutsideTheWindowIsMarkedWhole()
    {
        // Альбом 6 повторяет альбом 5, а в окно помещается только группа с первой его половиной
        Put(Group, Msg(1, "было", Photo(1), album: 5), Msg(2, media: Photo(2), album: 5), Msg(3, "стало", Photo(1), album: 6), Msg(4, media: Photo(2), album: 6));
        Review Open() { var e = New(); e.Cfg.MaxGroups = 1; return e.ReviewReport(Group)!; }
        await New().Check(Group, false, None);
        var review = Open();
        Assert.Equal((1, 1, 0, 0), (review.Groups.Count, review.Hidden, review.ToDelete, review.UnseenToDelete));
        var seen = review.Groups[0].Items.Single(i => i.Id == 3);
        void Mark() { foreach (var i in review.Captions(review.Groups)) i.Delete = true; }
        Assert.Equal([3, 4], review.Captions(review.Groups).Select(i => i.Id).Order());
        Mark();
        Assert.Equal((2, 1), (review.ToDelete, review.UnseenToDelete));
        review.Unmark(seen);   // вместе с видимой частью снимается и невидимая
        Assert.Equal((0, 0), (review.ToDelete, review.UnseenToDelete));

        // Сохранённая отметка за пределами окна видна в счёте и при следующем открытии, и снять её можно
        Mark();
        New().SaveReview(review);
        review = Open();
        Assert.Equal((2, 1), (review.ToDelete, review.UnseenToDelete));
        review.Unmark(review.Groups[0].Items.Single(i => i.Id == 3));
        New().SaveReview(review);
        Assert.Equal(0, await New().DeleteReport(Group, Ask, None));
        Assert.Equal([3, 4], New().LoadKept(Group.Id).Order());

        New().SaveKept(Group.Id, []);
        await New().Check(Group, false, None);
        review = Open();
        Mark();
        New().SaveReview(review);
        Assert.Equal(2, await New().DeleteReport(Group, Ask, None));
        Assert.Equal([1, 2], Ids(Group).Order());
    }

    [Fact]
    public async Task AlbumAmongTooManyCopiesIsMarkedWhole()
    {
        // У второй половины альбома 70 копий: до неё показ в группе не доходит
        Put(Group, [Msg(1, media: Photo(1)), Msg(2, media: Photo(2)), .. Enumerable.Range(3, 70).Select(i => Msg(i, media: Photo(2))), Msg(100, "своё", Photo(1), album: 6), Msg(101, media: Photo(2), album: 6)]);
        await New().Check(Group, false, None);
        var review = New().ReviewReport(Group)!;
        Assert.DoesNotContain(review.Groups.SelectMany(review.Shown), i => i.Id == 101);
        Assert.Equal([100, 101], review.Captions(review.Groups).Select(i => i.Id).Order());
    }

    [Fact]
    public async Task OldReportAsksFirst()
    {
        Put(Group, Msg(1, media: Video(10)), Msg(2, media: Video(10)));
        await New().Check(Group, false, None);
        File.SetLastWriteTimeUtc(PathOf(Report), DateTime.UtcNow.AddDays(-4));
        Answer = _ => false;
        Assert.Equal(0, await New().DeleteReport(Group, Ask, None));
        Assert.Equal(0, await New().DeleteReport(Group, null, None));
        Assert.Empty(Tg.Deleted);
    }

    [Fact]
    public async Task StopInTheMiddleOfReadingContinuesLater()
    {
        Put(Group, Enumerable.Range(1, 450).Select(i => Msg(i, media: Video(i))));
        using var stop = new CancellationTokenSource();
        Tg.OnHistory = n => { if (n == 4) stop.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => New().Check(Group, false, stop.Token));
        var known = new Store(Dir, 72).Load(Group.Id);
        Assert.InRange(known.LastId, 100, 300);
        Tg.OnHistory = null;
        Assert.Equal(450, (await New().Check(Group, false, None)).Files);
    }

    [Fact]
    public async Task FloodAndNetworkAreWaitedOut()
    {
        Put(Group, Msg(1, media: Video(10)), Msg(2, media: Video(10)));
        Tg.OnHistory = n => { if (n == 1) throw FakeTelegram.Error("FLOOD_WAIT_X", 420, 20); if (n == 2) throw new IOException("обрыв"); };
        Assert.Equal(1, (await New().Check(Group, false, None)).ToDelete);
        Assert.Equal(1, Tg.Reconnects);
    }

    [Fact]
    public async Task ForeignMessagesWithoutRights()
    {
        Tg.Known[1] = Group with { CanDelete = false };
        var mine = Msg(3, media: Video(10));
        mine.flags |= Message.Flags.out_;
        Put(Group, Msg(1, media: Video(10)), Msg(2, media: Video(10)), mine);
        await New().Check(Tg.Known[1], false, None);
        await New().DeleteReport(Tg.Known[1], Ask, None);
        Assert.Equal([1, 2], Ids(Group));
    }

    [Fact]
    public async Task OtherGroupIsSourceOnly()
    {
        Put(Other, Msg(1, media: Video(10)), Msg(2, media: Video(11)));
        Put(Group, Msg(1, media: Video(10)), Msg(2, media: Video(12)), Msg(3, media: Video(11)));
        await New().Cross(Group, Other, Ask, None);
        Assert.Equal([2], Ids(Group));
        Assert.Equal([1, 2], Ids(Other));
        Assert.Equal($"https://t.me/c/2/1", Asked[0].Pairs[0].Keep);
    }

    [Fact]
    public async Task OtherGroupLosesItsCopyMeanwhile()
    {
        Put(Other, Msg(1, media: Video(10)));
        Put(Group, Msg(1, media: Video(10)));
        await New().Check(Other, false, None);
        In(Other).Clear();
        await New().Cross(Group, Other, Ask, None);
        Assert.Equal([1], Ids(Group));
    }
}

public sealed class TrashTests : EngineTest
{
    private void TwoCopies()
    {
        Cfg.Trash = Trash.Id;
        Put(Group, Msg(1, media: Video(10)), Msg(2, media: Video(10)), Msg(3, media: Video(10)));
    }

    [Fact]
    public async Task ForwardsFirstAndDeletesOnlyForwarded()
    {
        TwoCopies();
        Tg.NoForward.Add(3);
        await New().Check(Group, false, None);
        Assert.Equal(1, await New().DeleteReport(Group, Ask, None));
        Assert.Equal([1, 3], Ids(Group));
        Assert.Single(In(Trash));
        Assert.Equal([$"{Trash.Id}"], Column($"deleted_{Group.Id}.csv", "Корзина"));
    }

    [Fact]
    public async Task UnavailableTrashMeansNoDeletion()
    {
        TwoCopies();
        await New().Check(Group, false, None);
        Tg.Known.Remove(3);
        await Assert.ThrowsAsync<StopException>(() => New().DeleteReport(Group, Ask, None));
        Tg.Known[3] = Trash;
        await Assert.ThrowsAsync<StopException>(() => New().DeleteReport(Group with { Protected = true }, Ask, None));
        Assert.Empty(Tg.Deleted);
    }

    [Fact]
    public async Task LostForwardAnswerDeletesNothing()
    {
        TwoCopies();
        await New().Check(Group, false, None);
        Tg.OnForward = _ => throw FakeTelegram.Error("RANDOM_ID_DUPLICATE", 500);
        Assert.Equal(0, await New().DeleteReport(Group, Ask, None));
        Assert.Empty(Tg.Deleted);
    }

    [Fact]
    public async Task RestoresOnceAndDoesNotDeleteAgain()
    {
        TwoCopies();
        await New().Check(Group, false, None);
        await New().DeleteReport(Group, Ask, None);
        await New().Restore(Group, "24ч", Ask, None);
        Assert.Equal(3, Ids(Group).Length);
        await New().Restore(Group, "24ч", Ask, None);
        Assert.Equal(3, Ids(Group).Length);
        var r = await New().Check(Group, false, None);
        Assert.Equal((0, 2), (r.ToDelete, r.KeptByUser));
    }

    [Fact]
    public void WhatToRestore()
    {
        Assert.Equal(24, Engine.ParseRestore("24ч")!.Value.Hours);
        Assert.Equal(1.5, Engine.ParseRestore("1,5 часа")!.Value.Hours);
        Assert.Equal([5, 7], Engine.ParseRestore("5, https://t.me/c/1/7")!.Value.Ids.Order());
        Assert.Null(Engine.ParseRestore("вчера"));
        Assert.Null(Engine.ParseRestore(""));
    }

    [Fact]
    public async Task ConnectionLostAfterDeletionIsWrittenDown()
    {
        Put(Group, Msg(1, media: Video(10)), Msg(2, media: Video(10)));
        await New().Check(Group, false, None);
        using var stop = new CancellationTokenSource();
        Tg.AfterDelete = _ => { stop.Cancel(); throw new IOException("обрыв"); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => New().DeleteReport(Group, Ask, stop.Token));
        Assert.StartsWith("прервано", Column($"deleted_{Group.Id}.csv", "Как удалено").Single());
        Assert.Empty(Stats.Deleted(Dir, Group.Id));
    }
}

public sealed class SimilarTests : EngineTest
{
    private static MessageMedia Look(long id, byte seed)
    {
        // Крошечное превью: случайная, но верная картинка из общих данных
        var m = (MessageMediaPhoto)Photo(id, 1000 + (int)id);
        var p = (Photo)m.photo;
        p.sizes = [.. p.sizes, new PhotoStrippedSize { type = "i", bytes = Pictures[seed] }];
        return m;
    }

    // Сжатые превью 40×30 в виде, в котором их присылает Telegram (без заголовка JPEG)
    private static readonly byte[][] Pictures = [.. File.ReadAllLines("fixtures/stripped.txt").Select(l => Convert.FromBase64String(l.Split(' ')[0]))];

    [Fact]
    public async Task OnlyMarkedByPersonAreDeleted()
    {
        Cfg.SimilarPremark = true;
        Put(Group, Msg(1, media: Look(1, 0)), Msg(2, media: Look(2, 0)), Msg(3, media: Look(3, 1)), Msg(4, media: Look(4, 0)));
        var e = New();
        Assert.Equal(1, await e.FindSimilar(Group, None));
        Assert.Equal(0, await e.DeleteSimilar(Group, Ask, None));   // отметила программа, человек не смотрел
        var r = e.ReviewSimilar(Group)!;
        Assert.Equal([1, 2, 4], r.Groups[0].Items.Select(i => i.Id));
        e.SaveReview(r);
        Assert.Equal(0, await e.DeleteSimilar(Group, Ask, None));   // группу не показывали
        r = e.ReviewSimilar(Group)!;
        r.Groups[0].Seen = true;
        r.Groups[0].Items[1].Delete = false;
        e.SaveReview(r);
        Assert.Equal(1, await e.DeleteSimilar(Group, Ask, None));
        Assert.Equal([1, 2, 3], Ids(Group));
        Assert.Equal(0, await New().FindSimilar(Group, None));      // разобранное больше не показывается
    }

    [Fact]
    public async Task OneAlwaysStays()
    {
        Put(Group, Msg(1, media: Look(1, 0)), Msg(2, media: Look(2, 0)));
        var e = New();
        await e.FindSimilar(Group, None);
        var r = e.ReviewSimilar(Group)!;
        r.Groups[0].Seen = true;
        foreach (var i in r.Groups[0].Items) i.Delete = true;
        e.SaveReview(r);
        Assert.Equal(0, await e.DeleteSimilar(Group, Ask, None));
        Assert.Empty(Tg.Deleted);
    }
}

public sealed class WatchTests : EngineTest
{
    /// <summary>Наблюдение: на каждой паузе выполняется следующий шаг, после последнего — «Стоп».</summary>
    private async Task Watch(bool delete, params Action[] steps)
    {
        Cfg.HistoryWait = 0;
        using var stop = new CancellationTokenSource();
        var (n, e) = (0, (Engine?)null);
        OnPause = () => { if (!e!.Resting) return; if (n < steps.Length) steps[n++](); else stop.Cancel(); };
        e = New();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => e.Watch(Group, delete, stop.Token));
    }

    [Fact]
    public async Task DeletesNewKeepsOld()
    {
        Put(Group, Msg(1, media: Video(10)), Msg(2, media: Video(10)));
        await Watch(true, () => Put(Group, Msg(3, media: Video(10)), Msg(4, media: Video(11))), () => Put(Group, Msg(5, media: Video(11))));
        Assert.Equal([1, 2, 4], Ids(Group));   // старый дубль 2 разбирает обычная проверка
        Assert.Equal(["удалено", "удалено"], Column($"watch_{Group.Id}.csv", "Действие"));
        Assert.Equal(5, new Store(Dir, 72).Load(Group.Id).LastId);
    }

    [Fact]
    public async Task WithoutDeletionOnlyWrites()
    {
        Put(Group, Msg(1, media: Video(10)));
        await Watch(false, () => Put(Group, Msg(2, media: Video(10))));
        Assert.Equal([1, 2], Ids(Group));
        Assert.Equal(["удалил бы"], Column($"watch_{Group.Id}.csv", "Действие"));
    }

    [Fact]
    public async Task OriginalDeletedByHand()
    {
        Put(Group, Msg(1, media: Video(10)));
        await Watch(true, () => { In(Group).Clear(); Put(Group, Msg(2, media: Video(10))); });
        Assert.Equal([2], Ids(Group));
    }

    [Fact]
    public async Task AlbumWaitsForItsEnd()
    {
        Put(Group, Msg(1, media: Photo(1), album: 5), Msg(2, media: Photo(2), album: 5));
        await Watch(true, () => Put(Group, Msg(3, media: Photo(1), album: 6)), () => Put(Group, Msg(4, media: Photo(2), album: 6)), () => Put(Group, Msg(5, media: Photo(1), album: 7), Msg(6, media: Photo(9), album: 7)), () => { });
        Assert.Equal([1, 2, 5, 6], Ids(Group));
    }

    [Fact]
    public async Task TooManyDeletionsTurnItOff()
    {
        Cfg.MaxDelete = 2;
        Put(Group, Msg(1, media: Video(10)));
        await Watch(true, () => Put(Group, Msg(2, media: Video(10)), Msg(3, media: Video(10))), () => Put(Group, Msg(4, media: Video(10))));
        Assert.Equal([1, 4], Ids(Group));
        Assert.Contains("СТОП-КРАН", Out.All);
    }

    [Fact]
    public async Task PhoneCommands()
    {
        var me = 0;
        void Say(string text) => Tg.Of(InputPeer.Self).Add(Msg(++me, text));
        string Code() => Tg.ToSelf.Select(t => System.Text.RegularExpressions.Regex.Match(t, @"удалить (\d{4})")).Last(m => m.Success).Groups[1].Value;
        Put(Group, Msg(1, media: Video(10)), Msg(2, media: Video(10)));
        Say("удалить 1111");   // написано до запуска: не команда
        await Watch(false, () => Say("статус"), () => Say("проверить"), () => Say("удалить 0000"), () => Say("удалить"), () => Say($"удалить {Code()}"), () => Say("сводка"));
        Assert.Equal([1], Ids(Group));
        Assert.Contains(Tg.ToSelf, t => t.Contains("Отчёта ещё нет"));
        Assert.Contains(Tg.ToSelf, t => t.Contains("Код неверный"));
        Assert.Contains(Tg.ToSelf, t => t.Contains("За 7 дней: удалено 1"));
        Assert.All(Tg.ToSelf, t => Assert.StartsWith(Remote.Prefix, t));
    }

    [Fact]
    public void Commands()
    {
        Assert.Equal(("delete", "1234"), Remote.Parse(" Удалить 1234 "));
        Assert.All((string[])["удалить фото", "проверить завтра почту", "🤖 статус", "", "статус сейчас"], t => Assert.Null(Remote.Parse(t)));
        var now = DateTime.UtcNow;
        var r = new Remote(() => now);
        var code = r.NewCode();
        Assert.False(r.TakeCode("1"));
        Assert.False(r.TakeCode(code));   // после ошибки нужен новый
        code = r.NewCode();
        now = now.AddMinutes(11);
        Assert.False(r.TakeCode(code));
        Assert.True(r.TakeCode(r.NewCode()));
    }

    [Fact]
    public async Task Schedule()
    {
        Put(Group, Msg(1, media: Video(10)), Msg(2, media: Video(10)));
        await New().Auto(Group, None);
        Assert.Equal([1, 2], Ids(Group));   // по умолчанию только проверка
        Cfg.AutoDelete = true;
        await New().Auto(Group, None);
        Assert.Equal([1], Ids(Group));
        Assert.Contains("Дублей к удалению: 1", Tg.ToSelf[0]);
        Assert.Contains("Удалено сообщений: 1", Tg.ToSelf[1]);
    }
}

public sealed class PythonTests : EngineTest
{
    private string Old()
    {
        var d = Directory.CreateDirectory(PathOf("python")).FullName;
        File.WriteAllText(Path.Combine(d, "tg_dedup.py"), "");
        return d;
    }

    /// <summary>Две программы с разными правилами могли бы удалить обе копии.</summary>
    [Fact]
    public async Task NoDeletionWhilePythonWorks()
    {
        if (!OperatingSystem.IsWindows()) return;   // в Linux свой процесс блокировку не видит
        Cfg.PythonFolder = Old();
        Put(Group, Msg(1, media: Video(10)), Msg(2, media: Video(10)));
        await New().Check(Group, false, None);
        using (FileLock.TryTake(Path.Combine(Cfg.PythonFolder, "dedup.lock")))
            await Assert.ThrowsAsync<PythonBusyException>(() => New().DeleteReport(Group, Ask, None));
        Assert.Empty(Tg.Deleted);
        Assert.Equal(1, await New().DeleteReport(Group, Ask, None));
    }

    [Fact]
    public async Task ItsDeletionsAreKnown()
    {
        Cfg.PythonFolder = Old();
        Put(Group, Msg(1, media: Video(10)), Msg(2, media: Video(10)), Msg(3, media: Video(10)));
        await New().Check(Group, false, None);
        Table.Append(Path.Combine(Cfg.PythonFolder, $"deleted_{Group.Id}.csv"), ["Время удаления", "ID удалённого", "Как удалено"], [["2026-12-24 13:00:00", "1", ""]], _ => { });
        In(Group).RemoveAll(m => m.ID == 1);
        Assert.Equal(1, (await New().Check(Group, false, None)).ToDelete);
        await New().DeleteReport(Group, Ask, None);
        Assert.Equal([2], Ids(Group));
    }

    [Fact]
    public async Task ChatListIsLoadedOnce()
    {
        Assert.Equal(Group, await New().Open(Group.Id, None));
        Tg.Known.Remove(2);
        Assert.Equal(3, New().SavedChats!.Chats.Count);
        Assert.Equal("группа", New().SavedChats!.ById(Group.Id)!.Kind);
        Assert.Null(await New().Open(Other.Id, None));   // есть в списке, но больше не открывается
    }

    [Fact]
    public void BrokenKeepListStopsWork()
    {
        File.WriteAllText(PathOf("dups_keep_5.json"), "[1,");
        Assert.Throws<BrokenFileException>(() => New().LoadKept(5));
    }

    [Fact]
    public void TableSurvivesExcel()
    {
        var path = PathOf("t.csv");
        var t = new Table(path, "Имя", "Удалить") { Rows = { new() { "a;\"б\"\nв", "да" } } };
        t.Save(_ => { });
        Assert.Equal("a;\"б\"\nв", Table.Load(path)!.Rows[0][0]);
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        File.WriteAllText(path, "Имя,Удалить\r\nфайл,да\r\n", System.Text.Encoding.GetEncoding(1251));
        Assert.Equal(["файл", "да"], Table.Load(path)!.Rows[0]);
        Assert.True(Table.IsYes(" ДА ") && !Table.IsYes(Table.Auto) && !Table.IsYes(Table.Done));
    }
}
