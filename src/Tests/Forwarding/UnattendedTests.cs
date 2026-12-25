using Hub;
using Hub.Forwarding;
using TL;
using Chat = Hub.Forwarding.Chat;
using static Hub.Tests.Forwarding.Make;

namespace Hub.Tests.Forwarding;

/// <summary>Долгая работа без человека: ничего не теряется, не приходит дважды и не останавливается молча.</summary>
public sealed class UnattendedTests : EngineTest
{
    private static MessageMedia Doc(long id, string name, long size = 50_000_000) => new MessageMediaDocument
    {
        flags = MessageMediaDocument.Flags.has_document,
        document = new Document { id = id, file_reference = [1], mime_type = "application/x-rar", size = size, attributes = [new DocumentAttributeFilename { file_name = name }] },
    };

    /// <summary>Живой режим на заданное число проверок; each вызывается после каждой, до паузы.</summary>
    private async Task<Engine> Live(int passes, Action<int>? each = null, List<SavedChat>? queue = null)
    {
        using var stop = new CancellationTokenSource();
        var n = 0;
        Engine e = null!;
        e = new(Tg, Cfg, Dir, Out, _ => { }, () => { })
        {
            Delay = (t, ct) =>
            {
                Pauses.Add(t.TotalSeconds);
                if (e.BetweenChecks)
                {
                    n++;
                    each?.Invoke(n);
                    if (n >= passes) stop.Cancel();
                }
                ct.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            },
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queue == null ? e.Live(Dst, stop.Token, Src) : e.Live(Dst, stop.Token, folder: Cfg.Folder, queue: queue));
        return e;
    }

    // ---------------------------------------------------------------- дубли при пересылке

    [Fact]
    public async Task Archive_parts_of_same_size_are_all_sent()
    {
        Cfg.SkipDuplicates = true;
        History(Src, Msg(1, "", Doc(1, "a.part1.rar")), Msg(2, "", Doc(2, "a.part2.rar")), Msg(3, "", Doc(3, "A.PART1.rar")));
        await Run();
        Assert.Equal("1,2", Show(Tg.Forwarded()));   // третье — тот же файл, загруженный заново
    }

    [Fact]
    public async Task Skipped_duplicates_can_be_sent_later()
    {
        Cfg.SkipDuplicates = true;
        History(Src, Msg(1, "", Video(1)), Msg(2, "", Video(2)), Msg(3, "текст"));
        var e = New();
        await Run(e);
        Assert.Equal("1,3", Show(Tg.Forwarded()));
        var key = State.Key(Src, Dst);
        Assert.Equal((0, 1), (e.State.SkippedCount(key), e.State.DupCount(key)));
        e = New();   // список переживает перезапуск
        Assert.Equal([2], e.State.Resendable(key)[State.DupKind]);
        await e.Resend(Src, Dst, [State.DupKind], None);
        Assert.Equal("1,3 | 2", Show(Tg.Forwarded()));
        Assert.Empty(e.State.Resendable(key));
    }

    [Fact]
    public async Task Video_remembered_by_old_version_is_not_sent_again()
    {
        Cfg.SkipDuplicates = true;
        File.WriteAllText(Path.Combine(Dir, "media_seen.json"), """{"10":["d1","s10000000:video/mp4","s50000000:application/x-rar"]}""");
        History(Src, Msg(1, "", Video(2)), Msg(2, "", Doc(3, "b.rar")));
        await Run();
        Assert.Equal("2", Show(Tg.Forwarded()));
    }

    // ---------------------------------------------------------------- порция без ответа

    [Theory, InlineData(0), InlineData(3), InlineData(48)]
    public async Task Portion_that_arrived_late_is_not_repeated(int hours)
    {
        History(Src, Msg(1, "a"), Msg(2, "b"));
        using var stop = new CancellationTokenSource();
        Tg.AfterSend = _ =>
        {
            Tg.Histories[10] = [.. new[] { 1, 2 }.Select(i => (MessageBase)new Message
            {
                id = 5000 + i, message = i == 1 ? "a" : "b", date = DateTime.UtcNow.AddHours(hours), peer_id = new PeerChat { chat_id = 10 },
                fwd_from = new MessageFwdHeader { date = T0.AddMinutes(i) },
            })];
            stop.Cancel();
            throw new IOException();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(ct: stop.Token));
        Tg.AfterSend = null;
        await Run();
        Assert.Equal("1,2", Show(Tg.Forwarded()));
        Assert.Equal(2, Last());
    }

    // ---------------------------------------------------------------- живой режим

    [Fact]
    public async Task Missing_target_is_looked_up_once_an_hour()
    {
        History(Src, Msg(1, "a"));
        Cfg.Routes = [new() { Chat = -999, Title = "Нет" }];
        await Live(10);
        Assert.InRange(Tg.ListLoads, 1, 2);
        Assert.Single(Out.Lines, l => l.Contains("«Нет» не найден"));
        Assert.Equal("1", Show(Tg.Forwarded(Dst)));
    }

    [Fact]
    public async Task Live_survives_an_error_and_tells_about_it()
    {
        Cfg.Notify = true;
        History(Src, Msg(1, "a"));
        var bad = false;
        Tg.OnHistory = _ => { if (bad) throw FakeTelegram.Error("MSG_ID_INVALID"); };
        await Live(8, n =>
        {
            bad = n is >= 2 and < 6;
            if (n == 5) History(Src, Msg(1, "a"), Msg(2, "b"));
        });
        Assert.Equal("1 | 2", Show(Tg.Forwarded(Dst)));
        Assert.Equal(4, Out.Lines.Count(l => l.Contains($"Повторю через {Fmt.Duration(300)}")));
        var told = Tg.Sends.Where(s => s.Kind == "text").Select(s => s.Texts[0]).ToList();
        Assert.Equal(2, told.Count);
        Assert.Contains("не может пересылать", told[0]);
        Assert.Contains("снова работает", told[1]);
    }

    [Fact]
    public async Task Repeated_drops_wait_longer_and_are_reported()
    {
        History(Src, Msg(1, "a"));
        Tg.OnHistory = n => { if (n <= 8) throw new IOException("x"); };
        await Run();
        Assert.Equal([2, 4, 8, 16, 32, 60, 60, 60], Pauses.Take(8));
        Assert.Single(Out.Lines, l => l.Contains("Telegram не отвечает на запрос"));
        Assert.Contains("Telegram снова отвечает", Out.All);
        Assert.Equal("1", Show(Tg.Forwarded()));
    }

    // ---------------------------------------------------------------- сон

    [Theory, InlineData(false), InlineData(true)]
    public async Task Computer_stays_awake_while_forwarding(bool live)
    {
        History(Src, Msg(1, "a"));
        var during = new List<int>();
        Tg.BeforeSend = (_, _) => during.Add(Out.Awake);
        await New().ForwardSource(Src, Dst, None);
        Assert.Equal([1], during);
        Assert.Equal(0, Out.Awake);

        Cfg.LiveAwake = live;
        var waiting = new List<int>();
        await Live(3, _ => waiting.Add(Out.Awake));
        Assert.All(waiting, a => Assert.Equal(live ? 1 : 0, a));
        Assert.Equal(0, Out.Awake);
    }

    // ---------------------------------------------------------------- список чатов

    private static SavedChat Saved(Chat c) => new(c.Id, c.Title, "группа", c.RawId, null);

    private void Folder(DateTime saved, params Chat[] later)
    {
        Cfg.Folder = "Папка";
        Cfg.Target = Dst.Id;
        new ChatList { Saved = saved, Chats = [Saved(Src), Saved(Dst)], Folders = [new("Папка", [Src.Id])] }.Save(Path.Combine(Dir, "chats_cache.json"));
        Tg.List = new() { Saved = DateTime.Now, Chats = [Saved(Src), Saved(Dst), .. later.Select(Saved)], Folders = [new("Папка", [Src.Id, .. later.Select(c => c.Id)])] };
    }

    [Theory, InlineData(1, "1"), InlineData(30, "1 | 7")]
    public async Task Live_sees_chats_added_to_the_folder(int hoursOld, string sent)
    {
        Folder(DateTime.Now.AddHours(-hoursOld), Src2);
        History(Src, Msg(1, "a"));
        History(Src2, Msg(7, "b"));
        await Live(3, queue: New().SavedQueue());
        Assert.Equal(sent, Show(Tg.Forwarded(Dst)));
        Assert.Equal(hoursOld > 24 ? 1 : 0, Tg.ListLoads);
    }

    [Fact]
    public async Task Failed_or_empty_refresh_keeps_the_queue()
    {
        Folder(DateTime.Now.AddDays(-2));
        Tg.List.Folders.Clear();
        var e = New();
        var queue = e.SavedQueue()!;
        Assert.Same(queue, await e.FreshQueue(queue, TimeSpan.FromDays(1), None));
        Assert.Contains("пустая или переименована", Out.All);
        Cfg.FolderChats = [Src.Id];   // чаты выбраны поимённо: обновлять нечего
        e = New();
        Assert.Same(queue, await e.FreshQueue(queue, TimeSpan.Zero, None));
        Assert.Equal(1, Tg.ListLoads);
    }

    [Fact]
    public void Refreshed_list_keeps_chosen_chats_and_unread_folders()
    {
        var book = new ChatBook(Path.Combine(Dir, "chats_cache.json")) { InUse = () => [Dst2.Id, 0] };
        book.Save(new() { Chats = [Saved(Src), Saved(Src2), Saved(Dst2)], Folders = [new("Новое", [Src.Id, Src2.Id], true), new("Всё", [Src.Id, Src2.Id])] });
        book.Replace(new() { Chats = [Saved(Src), Saved(Src2)], Folders = [new("Новое", [Src2.Id], true), new("Всё", [Src2.Id])] });
        Assert.NotNull(book.List!.ById(Dst2.Id));
        Assert.Equal([Src2.Id, Src.Id], book.List.Folders[0].Chats);
        Assert.Equal([Src2.Id], book.List.Folders[1].Chats);
    }
}
