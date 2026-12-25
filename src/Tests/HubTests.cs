using Hub.Tests.Forwarding;
using TL;
using DedupBase = Hub.Tests.Dedup.EngineTest;
using ForwardBase = Hub.Tests.Forwarding.EngineTest;
using M = Hub.Tests.Forwarding.Make;
using D = Hub.Tests.Dedup.Make;

namespace Hub.Tests;

public sealed class GateTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task One_request_at_a_time()
    {
        var gate = new Gate();
        var (now, most) = (0, 0);
        await Task.WhenAll(Enumerable.Range(0, 20).Select(async _ =>
        {
            using var turn = await gate.Enter(None);
            most = Math.Max(most, Interlocked.Increment(ref now));
            await Task.Delay(1);
            Interlocked.Decrement(ref now);
        }));
        Assert.Equal(1, most);
    }

    [Fact]
    public async Task Pause_holds_the_other_tab_until_owner_waited_it_out()
    {
        var waits = 0;
        Gate gate = null!;
        long pause = 0;
        gate = new Gate((_, _) => { if (++waits == 3) gate.Resume(pause); return Task.CompletedTask; });
        pause = gate.Pause(100);
        var told = new List<string>();
        using (await gate.Enter(None, told.Add)) { }
        Assert.Equal(3, waits);
        Assert.Contains("1 мин", told[0]);
    }

    [Fact]
    public async Task Longer_pause_of_the_other_tab_is_not_cancelled()
    {
        var gate = new Gate((_, _) => throw new InvalidOperationException("ждёт"));
        var mine = gate.Pause(10);
        gate.Pause(100);
        gate.Resume(mine);
        await Assert.ThrowsAsync<InvalidOperationException>(() => gate.Enter(None));
        Assert.Equal(0, gate.Pause(5));   // короткая просьба внутри длинной ничего не меняет
    }

    [Fact]
    public async Task Only_the_first_reconnects()
    {
        var gate = new Gate();
        var n = 0;
        Task Connect() { n++; return Task.CompletedTask; }
        int seen;
        using (var t = await gate.Enter(None)) seen = t.Connection;
        await gate.Reconnect(seen, Connect, None);
        await gate.Reconnect(seen, Connect, None);   // вторая вкладка увидела тот же обрыв
        Assert.Equal(1, n);
        await Assert.ThrowsAsync<IOException>(() => gate.Reconnect(seen + 1, () => throw new IOException(), None));
        using (await gate.Enter(None)) { }           // после неудачи очередь свободна
    }

    [Fact]
    public async Task Sending_and_deleting_do_not_overlap()
    {
        var gate = new Gate();
        var first = await gate.Exclusive(None);
        var waited = false;
        var second = gate.Exclusive(None, () => waited = true);
        Assert.False(second.IsCompleted);
        first.Dispose();
        first.Dispose();   // повторно — ничего не ломает
        using (await second) Assert.True(waited);
    }
}

/// <summary>Программу закрыли, пока Telegram не ответил на порцию.</summary>
public sealed class OutboxTests : ForwardBase
{
    /// <summary>Отправка доходит до получателя, но ответа нет, и пользователь выключает программу.</summary>
    private async Task Crash(int attempt, bool arrives = true)
    {
        using var stop = new CancellationTokenSource();
        Tg.BeforeSend = (n, _) => { if (n == attempt && !arrives) { stop.Cancel(); throw new IOException(); } };
        Tg.AfterSend = n =>
        {
            Deliver(Tg.Sends[^1]);
            if (n == attempt) { stop.Cancel(); throw new IOException(); }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(ct: stop.Token));
        Tg.BeforeSend = null;
        Tg.AfterSend = null;
    }

    private void Deliver(Sent s)
    {
        if (!Tg.Histories.TryGetValue(Dst.RawId, out var list)) Tg.Histories[Dst.RawId] = list = [];
        void Add(string text, MessageMedia? media, DateTime? original) =>
            list.Add(new Message
            {
                id = 5000 + list.Count, message = text, media = media, date = DateTime.UtcNow, peer_id = new PeerChat { chat_id = Dst.RawId },
                fwd_from = original is { } d ? new MessageFwdHeader { date = d } : null,
            });
        if (s.Kind != "forward") { foreach (var t in s.Texts) Add(t, null, null); return; }
        foreach (var m in s.Ids.Select(i => (Message)Tg.Histories[Src.RawId].First(x => x.ID == i))) Add(m.message, m.media, s.DropAuthor ? null : m.date);
    }

    [Fact]
    public async Task Arrived_portion_is_not_sent_again()
    {
        History(Src, Enumerable.Range(1, 25).Select(i => M.Msg(i, $"t{i}")));
        await Crash(2);
        Assert.Equal(10, Last());
        Assert.Equal(5, (await Run()).Sent);
        Assert.Equal(Enumerable.Range(1, 25), Tg.Forwarded().SelectMany(i => i));   // каждое ровно один раз
        Assert.Contains("Порция дошла: сообщений 10", Out.All);
        Assert.Equal(25, Last());
        Assert.Equal("{}", File.ReadAllText(Path.Combine(Dir, "outbox.json")));
    }

    [Fact]
    public async Task Lost_portion_is_sent()
    {
        History(Src, Enumerable.Range(1, 25).Select(i => M.Msg(i, $"t{i}")));
        await Crash(2, arrives: false);
        await Run();
        Assert.Equal(Enumerable.Range(1, 25), Tg.Forwarded().SelectMany(i => i));
        Assert.Contains("Порция не дошла", Out.All);
    }

    [Theory]
    [InlineData(true), InlineData(false)]
    public async Task Copies_are_recognised_too(bool edited)
    {
        Cfg.Copy = true;
        if (edited) Cfg.Rules = new() { Append = "подпись" };
        History(Src, M.Msg(1, "a"), M.Msg(2, "b"), M.Msg(3, "", M.Photo(7)));
        await Crash(1);
        Tg.Sends.Clear();
        await Run();
        if (edited) Assert.Equal("b\n\nподпись", Assert.Single(Tg.Sends, s => s.Kind == "text").Texts[0]);
        else Assert.Empty(Tg.Sends);
        Assert.Equal(3, Last());
    }

    /// <summary>Пропущенное фильтром перед этой порцией должно остаться в списке для досылки.</summary>
    [Fact]
    public async Task Skipped_before_the_portion_is_kept()
    {
        Cfg.Types = ["text"];
        History(Src, M.Msg(1, "a"), M.Msg(2, "", M.Photo(5)), M.Msg(3, "b"));
        await Crash(1);
        var e = New();
        await Run(e);
        Assert.Equal([2], e.State.Resendable("1->10")["photo"]);
        Assert.Equal("1,3", Show(Tg.Forwarded()));
    }

    [Fact]
    public async Task Resend_after_crash()
    {
        Cfg.Types = ["text"];
        History(Src, M.Msg(1, "a"), M.Msg(2, "", M.Photo(5)), M.Msg(3, "b"));
        await Run();
        using var stop = new CancellationTokenSource();
        Tg.AfterSend = _ => { Deliver(Tg.Sends[^1]); stop.Cancel(); throw new IOException(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => New().Resend(Src, Dst, ["photo"], stop.Token));
        Tg.AfterSend = null;
        await New().Resend(Src, Dst, ["photo"], None);
        Assert.Equal("1,3 | 2", Show(Tg.Forwarded()));
        Assert.Equal(3, Last());
    }

    /// <summary>Копию, на которую отвечает сообщение, уже удалили как дубль.</summary>
    [Fact]
    public async Task Reply_to_deleted_copy_is_sent_without_reply()
    {
        Cfg.KeepReplies = true;
        Tg.BeforeSend = (_, s) => { if (s.ReplyTo != null) throw Hub.Tests.Forwarding.FakeTelegram.Error("REPLY_MESSAGE_ID_INVALID"); };
        History(Src, M.Msg(1, "a"), M.Msg(2, "b", reply: 1), M.Msg(3, "c"));
        Assert.Equal(3, (await Run()).Sent);
        Assert.Equal("1 | 2 | 3", Show(Tg.Forwarded()));
    }

    [Fact]
    public async Task Refusal_is_not_an_unknown_answer()
    {
        History(Src, M.Msg(1, "a"), M.Msg(2, "b"));
        Tg.FailIds = [2];
        await Run();
        Assert.Equal("{}", File.ReadAllText(Path.Combine(Dir, "outbox.json")));
        Assert.Equal([2], New().State.Resendable("1->10")[Hub.Forwarding.State.FailedKind]);
    }
}

public sealed class OldProgramsTests : ForwardBase
{
    private string Old(string name, string settings)
    {
        var d = Directory.CreateDirectory(Path.Combine(Dir, name)).FullName;
        File.WriteAllText(Path.Combine(d, "settings.json"), settings);
        return d;
    }

    private static string Rev(string s) => new([.. s.Reverse()]);

    private string OldForwarder() => Old("Прежняя пересылка", """
        {"ApiId": 5, "ApiHashProtected": "hsah", "BotTokenProtected": "nekot", "Source": -1, "Target": -10, "BatchSize": 40, "BatchPause": 20,
         "Types": ["video"], "Routes": [{"Chat": -11, "Title": "Видео", "Types": ["video"]}], "LogFontSize": 15}
        """);

    private string OldDedup() => Old("Прежние дубликаты", """
        {"ApiId": 5, "ApiHashProtected": "hsah", "Chat": -1001, "Types": ["Photo"], "Loose": true, "MaxDupShare": 30, "AutoDelete": true, "WatchDelete": true, "Trash": -1003}
        """);

    [Fact]
    public void Both_are_found_and_read()
    {
        var (f, d) = (OldForwarder(), OldDedup());
        Assert.Equal((f, d), Hub.OldPrograms.Find(Directory.CreateDirectory(Path.Combine(Dir, "TelegramHub")).FullName));
        var a = Hub.OldPrograms.Forwarder(f, Rev);
        Assert.Equal((5, "hash", "token", 40, -10L, "Видео", f), (a.ApiId, a.ApiHash, a.Settings.BotToken, a.Settings.BatchSize, a.Settings.Target, a.Settings.Routes[0].Title, a.Settings.OldFolder));
        var b = Hub.OldPrograms.Dedup(d, Rev);
        Assert.Equal((-1001L, true, 30.0, -1003L, d), (b.Settings.Chat, b.Settings.Loose, b.Settings.MaxDupShare, b.Settings.Trash, b.Settings.OldFolder));
        Assert.True(b.Settings is { AutoDelete: true, WatchDelete: true, LookFirst: true });
        Assert.Throws<BrokenFileException>(() => Hub.OldPrograms.Forwarder(Dir, Rev));
    }

    /// <summary>Главное в переносе: пересланное прежней программой не уходит второй раз.</summary>
    [Fact]
    public async Task Progress_and_seen_media_come_along()
    {
        Cfg.OldFolder = OldForwarder();
        History(Src, M.Msg(1, "a"), M.Msg(2, "b"), M.Msg(3, "", M.Photo(7)), M.Msg(4, "c", reply: 2));
        File.WriteAllText(Path.Combine(Cfg.OldFolder, "state.json"), """{"1->10": 2}""");
        File.WriteAllText(Path.Combine(Cfg.OldFolder, "media_seen.json"), """{"10": ["p7"]}""");
        File.WriteAllText(Path.Combine(Cfg.OldFolder, "reply_map.tsv"), "1->10\t2\t222\n");
        (Cfg.SkipDuplicates, Cfg.KeepReplies) = (true, true);
        var before = Directory.GetFiles(Cfg.OldFolder).Order().ToDictionary(p => p, File.ReadAllBytes);
        var e = New();
        Sync(e);
        await Run(e);
        Assert.Equal("4", Show(Tg.Forwarded()));
        Assert.Equal(222, Tg.Sends[0].ReplyTo);
        // Прежняя папка не изменилась
        Assert.Equal(before.Keys, Directory.GetFiles(Cfg.OldFolder).Order());
        Assert.All(before, p => Assert.Equal(p.Value, File.ReadAllBytes(p.Key)));
        // «Начать заново» не отменяется, а новый прогресс прежней программы подхватывается
        e.State.Reset("1->10");
        Sync(e);
        Assert.Equal(0, e.State.LastId("1->10"));
        File.WriteAllText(Path.Combine(Cfg.OldFolder, "state.json"), """{"1->10": 9}""");
        File.SetLastWriteTimeUtc(Path.Combine(Cfg.OldFolder, "state.json"), DateTime.UtcNow.AddMinutes(1));
        Sync(e);
        Assert.Equal(9, e.State.LastId("1->10"));
    }

    private void Sync(Hub.Forwarding.Engine e) => Hub.Forwarding.OldLink.Sync(Cfg, e.State, e.Seen, e.Replies, _ => { }, () => { });

    [Fact]
    public void Broken_old_progress_stops_work()
    {
        Cfg.OldFolder = OldForwarder();
        File.WriteAllText(Path.Combine(Cfg.OldFolder, "state.json"), """{"1->10": 2}""");
        File.WriteAllText(Path.Combine(Cfg.OldFolder, "media_seen.json"), "{");
        var e = New();
        Assert.Throws<BrokenFileException>(() => Sync(e));
        Assert.Equal(default, Cfg.OldStateAt);   // повторится при следующем запуске
    }

    [Fact]
    public void Dedup_data_is_copied_without_login_and_logs()
    {
        var old = OldDedup();
        foreach (var f in (string[])["scan_-1001.db", "dups_keep_-1001.json", "deleted_-1001.csv", "duplicates_report_-1001.csv", "restored_-1001.json", "telegram.session", "dedup.log", "chats_cache.json"])
            File.WriteAllText(Path.Combine(old, f), f);
        Directory.CreateDirectory(Path.Combine(old, "archive"));
        File.WriteAllText(Path.Combine(old, "archive", "deleted_-1001.csv"), "");
        var to = Directory.CreateDirectory(Path.Combine(Dir, "TelegramHub")).FullName;
        File.WriteAllText(Path.Combine(to, "scan_-1001.db"), "обрывок");
        Assert.Equal(6, Hub.OldPrograms.CopyDedup(old, to, overwrite: true));
        Assert.Equal("scan_-1001.db", File.ReadAllText(Path.Combine(to, "scan_-1001.db")));
        Assert.False(File.Exists(Path.Combine(to, "telegram.session")) || File.Exists(Path.Combine(to, "dedup.log")) || File.Exists(Path.Combine(to, "settings.json")));
        Assert.True(File.Exists(Path.Combine(to, "archive", "deleted_-1001.csv")));
        Assert.Equal(0, Hub.OldPrograms.CopyDedup(old, to, overwrite: false));
    }

    [Fact]
    public void Old_lock_is_only_opened()
    {
        var old = OldForwarder();
        using var link = new Hub.Forwarding.OldLink();
        Assert.True(link.Take(old));
        Assert.False(File.Exists(Path.Combine(old, "forwarder.lock")));   // чужую папку не меняем
        File.WriteAllText(Path.Combine(old, "forwarder.lock"), "");
        Assert.True(link.Take(old));
        if (!OperatingSystem.IsWindows()) return;   // в Linux свой процесс блокировку не видит
        using var second = new Hub.Forwarding.OldLink();
        Assert.False(second.Take(old));
        link.Dispose();
        Assert.True(second.Take(old));
    }
}

/// <summary>Автоудаление перенесено, но первая проверка в новой программе только показывает.</summary>
public sealed class FirstLookTests : DedupBase
{
    [Fact]
    public async Task First_scheduled_check_only_shows()
    {
        (Cfg.LookFirst, Cfg.AutoDelete) = (true, true);
        Put(Group, D.Msg(1, media: D.Video(10)), D.Msg(2, media: D.Video(10)));
        await New().Auto(Group, None);
        Assert.Empty(Tg.Deleted);
        Assert.False(Cfg.LookFirst);
        Assert.Contains("ничего не удалено", Out.All);
        await New().Auto(Group, None);
        Assert.Equal([1], Ids(Group));
    }

    [Fact]
    public async Task Watching_before_the_first_check_does_not_delete()
    {
        (Cfg.LookFirst, Cfg.WatchDelete) = (true, true);
        Put(Group, D.Msg(1, media: D.Video(10)));
        using var stop = new CancellationTokenSource();
        var n = 0;
        OnPause = () => { if (++n == 3) Put(Group, D.Msg(2, media: D.Video(10))); if (n > 12) stop.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => New().Watch(Group, true, stop.Token));
        Assert.Empty(Tg.Deleted);
        Assert.True(Cfg.LookFirst);
    }

    [Fact]
    public async Task Without_permission_nothing_is_deleted_by_schedule()
    {
        Put(Group, D.Msg(1, media: D.Video(10)), D.Msg(2, media: D.Video(10)));
        for (var i = 0; i < 2; i++) await New().Auto(Group, None);
        Assert.Empty(Tg.Deleted);
    }

    /// <summary>Открыта прежняя программа дубликатов: каждая могла бы удалить ту копию, что оставила другая.</summary>
    [Fact]
    public async Task Open_old_program_blocks_deletion()
    {
        Put(Group, D.Msg(1, media: D.Video(10)), D.Msg(2, media: D.Video(10)));
        await New().Check(Group, false, None);
        var held = 0;
        Hub.Dedup.Engine With(Func<IDisposable?> hold) => new(Tg, Cfg, Dir, Out, _ => { }, () => { }) { Delay = (_, _) => Task.CompletedTask, HoldOld = hold };
        await Assert.ThrowsAsync<Hub.Dedup.PythonBusyException>(() => With(() => throw new Hub.Dedup.PythonBusyException("прежняя программа дубликатов")).DeleteReport(Group, Ask, None));
        Assert.Empty(Tg.Deleted);
        Assert.Equal(1, await With(() => { held++; return new System.IO.MemoryStream(); }).DeleteReport(Group, Ask, None));
        Assert.Equal(1, held);
    }

    [Fact]
    public async Task Deletion_waits_for_a_sending_portion()
    {
        Put(Group, D.Msg(1, media: D.Video(10)), D.Msg(2, media: D.Video(10)));
        await New().Check(Group, false, None);
        var gate = new Gate();
        var portion = await gate.Exclusive(None);
        var e = new Hub.Dedup.Engine(Tg, Cfg, Dir, Out, _ => { }, () => { }) { Delay = (_, _) => Task.CompletedTask, Gate = gate };
        var work = e.DeleteReport(Group, Ask, None);
        await Task.Delay(300);
        Assert.False(work.IsCompleted);
        Assert.Empty(Tg.Deleted);
        portion.Dispose();
        Assert.Equal(1, await work);
    }
}

/// <summary>Живой режим пишет в ту же группу, где одновременно ищутся и удаляются дубли.</summary>
public sealed class TogetherTests : DedupBase
{
    private const int Last = 60;

    [Theory]
    [InlineData(false), InlineData(true)]
    public async Task Live_forwarding_and_deduplication_in_one_group(bool watch)
    {
        // Источник: каждое фото повторяется трижды; половина сообщений появится уже во время работы
        var source = new Hub.Tests.Forwarding.FakeTelegram();
        var (src, dst) = (new Hub.Forwarding.Chat(50, Hub.Forwarding.ChatKind.Group, "Источник"), new Hub.Forwarding.Chat(Group.RawId, Hub.Forwarding.ChatKind.Channel, Group.Title, 1));
        (source.Known[50], source.Known[dst.RawId]) = (src, dst);
        source.Histories[50] = [.. Enumerable.Range(1, Last / 2).Select(Post)];
        Message Post(int i) => M.Msg(i, "", M.Photo(1 + i % (Last / 3)), reply: i % 7 == 0 ? i - 1 : 0);

        var (gate, busy) = (new Gate(), 0);
        var world = new Lock();
        void Alone(Action a)   // одновременных запросов быть не должно
        {
            Assert.Equal(1, Interlocked.Increment(ref busy));
            lock (world) a();
            Interlocked.Decrement(ref busy);
        }
        source.BeforeSend = (_, s) =>
        {
            if (s.ReplyTo is { } r && In(Group).All(m => m.ID != r)) throw Hub.Tests.Forwarding.FakeTelegram.Error("REPLY_MESSAGE_ID_INVALID");
        };
        source.AfterSend = _ => Alone(() =>
        {
            // Id в получателе те же, что вернёт поддельный ответ: он считает их с 1001 по порядку
            var sent = source.Sends.Sum(x => x.Ids.Length) - source.Sends[^1].Ids.Length;
            foreach (var id in source.Sends[^1].Ids)
            {
                var m = (Message)source.Histories[50].First(x => x.ID == id);
                Put(Group, new Message { id = 1000 + ++sent, message = "", media = m.media, date = DateTime.UtcNow, peer_id = new PeerChannel { channel_id = Group.RawId } });
            }
        });
        Tg.OnHistory = _ => Alone(() => { });
        var deleting = false;
        Tg.OnDelete = _ => { deleting = true; Alone(() => { }); };
        source.BeforeSend += (_, _) => Assert.False(deleting);
        Tg.AfterDelete = _ => deleting = false;

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Func<TimeSpan, CancellationToken, Task> delay = (_, ct) => Task.Delay(1, ct);
        var forwarder = new Hub.Forwarding.Engine(source, new() { BatchSize = 10, BatchPause = 0, KeepReplies = true }, Directory.CreateDirectory(PathOf("f")).FullName, new Hub.Tests.Forwarding.Output(), _ => { }, () => { }) { Delay = delay, Gate = gate };
        (Cfg.Types, Cfg.MaxDupShare, Cfg.ProtectReplied) = ([Hub.Dedup.Kind.Photo], 0, false);
        var dedup = new Hub.Dedup.Engine(Tg, Cfg, Dir, Out, _ => { }, () => { }) { Delay = delay, Gate = gate };

        var live = Task.Run(() => forwarder.Live(dst, stop.Token, src));
        var watching = watch ? Task.Run(() => dedup.Watch(Group, true, stop.Token)) : Task.CompletedTask;
        for (var i = Last / 2 + 1; i <= Last; i++)
        {
            await Task.Delay(5);
            lock (world) source.Histories[50] = [.. source.Histories[50], Post(i)];
            if (!watch && i % 5 == 0) { await dedup.Check(Group, false, stop.Token); await dedup.DeleteReport(Group, Ask, stop.Token); }
        }
        while (source.Forwarded().Sum(f => f.Length) < Last) await Task.Delay(20, stop.Token);
        if (watch) while (In(Group).Count > Last / 3) await Task.Delay(20, stop.Token);
        else { await dedup.Check(Group, false, stop.Token); await dedup.DeleteReport(Group, Ask, stop.Token); }
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => live);
        if (watch) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watching);

        Assert.Equal(Enumerable.Range(1, Last), source.Forwarded().SelectMany(f => f));   // каждое отправлено ровно один раз
        Assert.Equal(Last / 3, In(Group).Count);                                          // от каждого фото осталась одна копия
        Assert.Equal(Enumerable.Range(1, Last / 3).Select(i => (long)i), In(Group).Select(m => ((Photo)((MessageMediaPhoto)((Message)m).media).photo).id).Order());
        Assert.Equal(Last, forwarder.State.LastId("50->" + dst.RawId));
    }
}
