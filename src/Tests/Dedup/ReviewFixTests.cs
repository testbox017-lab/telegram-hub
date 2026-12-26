using Hub;
using Hub.Dedup;
using TL;
using Chat = Hub.Dedup.Chat;
using static Hub.Tests.Dedup.Make;

namespace Hub.Tests.Dedup;

/// <summary>Ошибки, найденные при разборе версии 1.8.0.</summary>
public sealed class ReviewFixTests : EngineTest
{
    private static Message Link(int id, string text) => new()
    {
        id = id, message = text + " t.me/foot", date = T0.AddMinutes(id), peer_id = new PeerChannel { channel_id = 1 }, entities = [new MessageEntityUrl { offset = text.Length + 1, length = 9 }],
    };

    private static MessageMedia Sized(long id, int w, int h) => new MessageMediaDocument
    {
        flags = MessageMediaDocument.Flags.has_document,
        document = new Document { id = id, file_reference = [1], mime_type = "video/mp4", size = 10_000_000, attributes = [new DocumentAttributeVideo { w = w, h = h, duration = 10 }] },
    };

    [Theory, InlineData(true, true), InlineData(true, false), InlineData(false, true), InlineData(false, false)]
    public async Task Same_link_under_different_posts_is_not_a_duplicate(bool captions, bool loose)
    {
        (Cfg.CaptionCheck, Cfg.Loose) = (captions, loose);
        Put(Group, Link(1, "Новость про погоду"), Link(2, "Совсем другой рассказ"), Link(3, "Новость про погоду"));
        var e = New();
        await e.Check(Group, false, None);
        var r = e.ReviewReport(Group)!;
        Assert.Empty(r.Captions(r.Groups));
        await e.DeleteReport(Group, Ask, None);
        Assert.Equal([1, 2], Ids(Group));
    }

    [Fact]
    public async Task Same_link_from_other_group_needs_same_text()
    {
        Cfg.CaptionCheck = false;
        Put(Other, Link(1, "Новость про погоду"));
        Put(Group, Link(5, "Совсем другой рассказ"), Link(6, "Новость про погоду"));
        await New().Cross(Group, Other, Ask, None);
        Assert.Equal([5], Ids(Group));
    }

    [Fact]
    public async Task Every_duplicate_matches_the_original_itself()
    {
        Cfg.Loose = true;
        Put(Group, Msg(1, media: Sized(1, 640, 480)), Msg(2, media: Sized(2, 0, 0)), Msg(3, media: Sized(3, 320, 240)));
        Assert.Equal(1, (await New().Check(Group, false, None)).ToDelete);
        Assert.Equal(1, await New().DeleteReport(Group, Ask, None));
        Assert.Equal([1, 3], Ids(Group));
        Assert.Equal(0, (await New().Check(Group, false, None)).ToDelete);
    }

    [Fact]
    public async Task Kept_by_Telegram_stays_known()
    {
        Put(Group, Msg(1, media: Video(5)), Msg(2, media: Video(5)), Msg(3, media: Video(5)));
        await New().Check(Group, false, None);
        var stubborn = In(Group)[1];
        Tg.AfterDelete = _ => { if (!In(Group).Contains(stubborn)) In(Group).Add(stubborn); };
        // Поддельный Telegram считает удалённым и то, что вернул: ответ исправляем на настоящий
        Tg.DeleteAnswer = 1;
        Assert.Equal(1, await New().DeleteReport(Group, Ask, None));
        Assert.Equal(["3"], Column($"deleted_{Group.Id}.csv", "ID удалённого"));
        Assert.Contains("Telegram не удалил 1", Out.All);
        Assert.Equal(1, (await New().Check(Group, false, None)).ToDelete);
    }

    [Fact]
    public async Task Repeated_request_after_lost_answer_counts_as_deleted()
    {
        Put(Group, Msg(1, media: Video(5)), Msg(2, media: Video(5)));
        await New().Check(Group, false, None);
        var once = false;
        Tg.AfterDelete = _ => { if (!once) { once = true; throw new IOException("обрыв"); } };
        Assert.Equal(1, await New().DeleteReport(Group, Ask, None));
        Assert.Equal(["2"], Column($"deleted_{Group.Id}.csv", "ID удалённого"));
    }

    // ---------------------------------------------------------------- наблюдение

    private readonly CancellationTokenSource _stop = new();

    /// <summary>На каждом ожидании выполняется следующий шаг, после последнего — «Стоп».</summary>
    private Engine Watching(Func<DateTime>? clock, params Action<Engine>[] steps)
    {
        var (n, e) = (0, (Engine?)null);
        OnPause = () => { if (!e!.Resting) return; if (n < steps.Length) steps[n++](e); else _stop.Cancel(); };
        return e = new(Tg, Cfg, Dir, Out, _ => { }, () => { })
        {
            Random = new(1), Clock = clock ?? (() => DateTime.UtcNow),
            Delay = (t, ct) => { ct.ThrowIfCancellationRequested(); OnPause?.Invoke(); ct.ThrowIfCancellationRequested(); return Task.CompletedTask; },
        };
    }

    [Fact]
    public async Task Arrived_during_the_check_is_not_missed()
    {
        Put(Group, Msg(1, media: Video(5)));
        var added = false;
        Tg.OnHistory = _ => { if (!added && Out.All.Contains("Проверка:")) { added = true; Put(Group, Msg(2, media: Video(5))); } };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Watching(null, e => e.AskAuto(), _ => { }, _ => { }).Watch(Group, true, _stop.Token));
        Assert.True(added);
        Assert.Equal([1], Ids(Group));
        Assert.Equal(2, new Store(Dir, 72).Load(Group.Id).LastId);
        Assert.Equal(2, new Store(Dir, 72).Load(Group.Id).Messages);
    }

    [Fact]
    public async Task Unreadable_notes_do_not_stop_watching()
    {
        Put(Group, Msg(1, media: Video(5)));
        Tg.OnSelf = () => throw FakeTelegram.Error("SOME_ODD_ERROR");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Watching(null, _ => Put(Group, Msg(2, media: Video(5))), _ => { }).Watch(Group, true, _stop.Token));
        Assert.Equal([1], Ids(Group));
        Assert.Single(Out.Lines, l => l.Contains("не читаются"));
    }

    [Fact]
    public async Task Says_when_watching_stopped_by_itself()
    {
        Put(Group, Msg(1, media: Video(5)));
        await Assert.ThrowsAsync<RpcException>(() => Watching(null, _ => Tg.OnHistory = _ => throw FakeTelegram.Error("CHANNEL_PRIVATE")).Watch(Group, true, _stop.Token));
        Assert.Contains(Tg.ToSelf, t => t.Contains("остановилось"));
    }

    [Theory, InlineData(25, new[] { 1 }, 0), InlineData(1, new[] { 1, 4 }, 1)]
    public async Task Emergency_brake_counts_one_day_and_tells(int hours, int[] left, int told)
    {
        Cfg.MaxDelete = 2;
        var now = T0;
        Put(Group, Msg(1, media: Video(5)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Watching(() => now,
            _ => Put(Group, Msg(2, media: Video(5)), Msg(3, media: Video(5))), _ => { now += TimeSpan.FromHours(hours); Put(Group, Msg(4, media: Video(5))); }, _ => { }).Watch(Group, true, _stop.Token));
        Assert.Equal(left, Ids(Group));
        Assert.Equal(told, Tg.ToSelf.Count(t => t.Contains("СТОП-КРАН")));
    }

    [Fact]
    public async Task Watching_follows_the_group_to_the_supergroup()
    {
        var (old, super) = (new Chat(50, ChatKind.Group, "Группа"), new Chat(500, ChatKind.Supergroup, "Группа", 9));
        Tg.Known[50] = old;
        Cfg.Chat = old.Id;
        Put(old, Msg(1, media: Video(5)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Watching(null, _ =>
            {
                (Tg.Known[50], Tg.Known[500]) = (old with { MovedTo = new InputPeerChannel(500, 9) }, super);
                Put(old, new MessageService { id = 2, date = T0, action = new MessageActionChatMigrateTo { channel_id = 500 } });
                Put(super, Msg(1, media: Video(5)));
            }, _ => Put(super, Msg(2, media: Video(5))), _ => { }).Watch(old, true, _stop.Token));
        Assert.Equal([1], Ids(super));
        Assert.Equal(super.Id, Cfg.Chat);
    }

    [Fact]
    public async Task Fresh_rights_before_work()
    {
        Tg.Known[1] = Group with { CanDelete = false };
        Assert.False((await New().Refresh(Group, None)).CanDelete);
        Tg.Known.Remove(1);
        Assert.Equal(Group, await New().Refresh(Group, None));   // не открылась: работаем с прежними сведениями
    }
}
