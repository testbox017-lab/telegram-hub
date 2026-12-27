using Hub;
using Hub.Forwarding;
using TL;
using static Hub.Tests.Forwarding.Make;
using Chat = Hub.Forwarding.Chat;

namespace Hub.Tests.Forwarding;

/// <summary>Ошибки, найденные при разборе версии 1.8.0.</summary>
public sealed class ReviewFixTests : EngineTest
{
    private static readonly Chat Super = new(500, ChatKind.Supergroup, "Источник", 9);

    private void Migrate()
    {
        (Tg.Known[1], Tg.Known[500]) = (Src with { MovedTo = new InputPeerChannel(500, 9) }, Super);
        History(Super, Msg(1, "новое"), Msg(2, "ещё"));
    }

    [Fact]
    public async Task Source_became_supergroup()
    {
        History(Src, Msg(1, "a"), Msg(2, "остаток"), Service(3));
        var e = New();
        (e.State.Last["1->10"], Cfg.Source) = (1, Src.Id);
        Migrate();
        Assert.True(await e.ForwardSource(Src, Dst, None));
        Assert.Equal("2 | 1,2", Show(Tg.Forwarded()));   // сначала остаток прежней группы
        Assert.Equal(Super.Id, Cfg.Source);
        await e.ForwardSource(Super, Dst, None);
        Assert.Equal(2, Tg.Sends.Count);
    }

    [Fact]
    public async Task Partial_run_keeps_the_old_group_until_it_is_finished()
    {
        History(Src, Msg(1, "a"), Msg(2, "b"));
        Migrate();
        Cfg.Source = Src.Id;
        await New().ForwardSource(Src, Dst, None, limit: 1);
        Assert.Equal("1", Show(Tg.Forwarded()));
        Assert.Equal(Src.Id, Cfg.Source);
    }

    [Fact]
    public async Task Folder_chat_became_supergroup_in_live_mode()
    {
        List<SavedChat> queue = [new(-1, "Источник", "группа", 1, null)];
        History(Src, Msg(1, "a"));
        Cfg.FolderChats = [-1];
        using var stop = new CancellationTokenSource();
        var (n, e) = (0, (Engine?)null);
        e = new(Tg, Cfg, Dir, Out, _ => { }, () => { })
        {
            Delay = (_, ct) =>
            {
                if (e!.BetweenChecks && ++n == 100) { Migrate(); Tg.Histories[1].Add(Service(2)); }
                if (n == 400) stop.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            },
        };
        e.Book.Save(new() { Saved = DateTime.Now, Chats = [.. queue], Folders = [new("Папка", [-1])] });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => e.Live(Dst, stop.Token, folder: "Папка", queue: queue));
        Assert.Equal("1 | 1,2", Show(Tg.Forwarded()));
        Assert.Equal([Super.Id], Cfg.FolderChats);
        Assert.Equal([Super.Id], e.Book.List!.Folders[0].Chats);
        Assert.Null(e.Book.List.ById(-1));
    }

    [Fact]
    public async Task Stop_remembers_what_the_filter_skipped()
    {
        Cfg.Types = ["video"];
        History(Src, Enumerable.Range(1, 1000).Select(i => Msg(i, "t")));
        using var stop = new CancellationTokenSource();
        Tg.OnHistory = n => { if (n == 9) stop.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(ct: stop.Token));
        Assert.InRange(Last(), 600, 800);
        Assert.Equal(Last(), new State(Path.Combine(Dir, "state.json")).SkippedCount("1->10"));   // всё пропущенное можно дослать
        Tg.OnHistory = null;
        await Run();
        Assert.Equal(1000, Last());
        Assert.Equal(1000, new State(Path.Combine(Dir, "state.json")).SkippedCount("1->10"));
    }

    [Fact]
    public async Task Stop_does_not_skip_what_waits_to_be_sent()
    {
        Cfg.Types = ["video"];
        History(Src, [Msg(1, "t"), Msg(2, media: Video(5)), .. Enumerable.Range(3, 500).Select(i => Msg(i, "t"))]);
        using var stop = new CancellationTokenSource();
        Tg.OnHistory = n => { if (n == 4) stop.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(ct: stop.Token));
        Assert.Equal(1, Last());
        Tg.OnHistory = null;
        await Run();
        Assert.Equal("2", Show(Tg.Forwarded()));
    }

    [Fact]
    public async Task Chat_list_goes_on_from_the_same_page()
    {
        var (starts, calls) = (0, 0);
        Task<Messages_DialogsBase> Page(DateTime date, int id, InputPeer? peer)
        {
            if (peer == null) starts++;
            if (++calls % 2 == 0) throw FakeTelegram.Error("FLOOD_WAIT_X", 420, 5);
            var k = id + 1;
            return Task.FromResult<Messages_DialogsBase>(new Messages_DialogsSlice
            {
                count = 5, users = [], chats = k > 5 ? [] : new() { [k] = new TL.Chat { id = k, title = "c" } },
                dialogs = k > 5 ? [] : [new Dialog { peer = new PeerChat { chat_id = k }, top_message = k }],
                messages = k > 5 ? [] : [new Message { id = k, peer_id = new PeerChat { chat_id = k }, date = T0.AddDays(-k) }],
            });
        }
        var via = new Retry();
        var all = await TelegramConnection.AllDialogs((d, i, p) => via.Call(() => Page(d, i, p)));
        Assert.Equal(5, all.dialogs.Length);
        Assert.InRange(starts, 2, 3);   // начало и повторный взгляд на первую страницу в конце
        Assert.True(via.Waits >= 5);
    }

    private sealed class Retry : IRequests
    {
        public int Waits;
        public async Task<T> Call<T>(Func<Task<T>> request)
        {
            while (true)
                try { return await request(); }
                catch (RpcException) { Waits++; }
        }
    }

    [Theory, InlineData("AUTH_KEY_DUPLICATED", 406), InlineData("AUTH_KEY_UNREGISTERED", 401)]
    public async Task Live_mode_asks_to_log_in(string error, int code)
    {
        History(Src, Msg(1, "a"));
        Tg.OnHistory = _ => throw FakeTelegram.Error(error, code);
        Assert.True(Errors.NeedsLogin(await Assert.ThrowsAsync<RpcException>(() => New().Live(Dst, None, Src))));
        Tg.OnHistory = null;
        Tg.BeforeSend = (_, _) => throw FakeTelegram.Error(error, code);
        Assert.True(Errors.NeedsLogin(await Assert.ThrowsAsync<RpcException>(() => New().Live(Dst, None, Src))));
        Assert.Equal(0, Last());
    }

    [Fact]
    public async Task Learning_media_goes_on_after_stop()
    {
        History(Dst, Enumerable.Range(1, 500).Select(i => Msg(i, media: Photo(i))));
        using var stop = new CancellationTokenSource();
        Tg.OnHistory = n => { if (n == 4) stop.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => New().LearnMedia(Dst, stop.Token));
        var file = Path.Combine(Dir, "media_seen.json");
        var saved = new SeenMedia(file, _ => { });
        Assert.InRange(saved.LearnedPart(Dst.RawId).To, 300, 400);
        Assert.Equal(saved.LearnedPart(Dst.RawId).To, saved.For(Dst.RawId).Count(k => !k.Contains('#')));
        Tg.OnHistory = null;
        await New().LearnMedia(Dst, None);
        saved = new(file, _ => { });
        Assert.Equal(((0, 500), 500), (saved.LearnedPart(Dst.RawId), saved.For(Dst.RawId).Count(k => !k.Contains('#'))));
        Assert.Contains("продолжаю после сообщения", Out.All);
    }
}
