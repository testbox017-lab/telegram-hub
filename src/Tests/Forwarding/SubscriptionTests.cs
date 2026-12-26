using Hub;
using Hub.Forwarding;
using TL;

namespace Hub.Tests.Forwarding;

/// <summary>«Мои подписки»: отбор по дате вступления и добавление в папку Telegram.</summary>
public sealed class SubscriptionTests : EngineTest
{
    private static readonly DateTime Now = DateTime.UtcNow;
    private static SavedChat Channel(long raw) => new(Hub.Forwarding.Chat.FullId(ChatKind.Channel, raw), $"Канал {raw}", "канал", raw, raw * 7);
    private static SavedChat Group(long raw) => new(-raw, $"Группа {raw}", "группа", raw, null);
    private static TextWithEntities Title(string t) => new() { text = t, entities = [] };
    private static DialogFilter Folder(int id, string title, params SavedChat[] chats) =>
        new() { id = id, title = Title(title), pinned_peers = [], include_peers = [.. chats.Select(c => c.Peer)], exclude_peers = [] };
    private long[] Inside(int id) => [.. Tg.Folders.First(f => f?.ID == id)!.IncludePeers.Select(Hub.Forwarding.Chat.FullId)];
    private Task<FolderResult> Add(int? id, string title, params SavedChat[] chats) => New().AddToFolder(id, title, chats, None);

    [Fact]
    public void Join_date_is_taken_from_the_right_place()
    {
        var at = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        Assert.Equal(at, Subscription.From(Channel(1), new TL.Channel { id = 1, date = at }, Now)!.Since);
        Assert.True(Subscription.From(Channel(1), new TL.Channel { id = 1, date = at, flags = TL.Channel.Flags.creator }, Now)!.Mine);
        Assert.Null(Subscription.From(Channel(1), new TL.Channel { id = 1, date = at, flags = TL.Channel.Flags.left }, Now));
        // У обычной группы дата означает создание, а не вступление
        Assert.Null(Subscription.From(Group(1), new TL.Chat { id = 1, date = at }, Now)!.Since);
        Assert.Null(Subscription.From(new(5, "Бот", "бот", 5, 1), new User { id = 5 }, Now));
    }

    [Fact]
    public async Task Small_groups_are_asked_only_if_recently_active()
    {
        Tg.Subs = [new(Channel(1), Now, false, Now), new(Group(2), null, false, Now), new(Group(3), null, false, Now.AddDays(-90)), new(Group(4), null, false, Now), new(Group(5), null, false, Now)];
        Tg.Joined = new() { [2] = Now.AddDays(-3), [3] = Now, [5] = null };   // 4 не отвечает
        Tg.Folders.Add(Folder(2, "Чтение", Channel(1)));
        var r = await New().Subscriptions(None);
        Assert.Equal(2, r.Unknown);
        Assert.Equal([Channel(1).Id, -2], r.Items.Where(s => s.Since != null).Select(s => s.Chat.Id));
        Assert.Equal("Чтение", Assert.Single(r.Folders).Title);
        Assert.Contains(Channel(1).Id, r.Folders[0].Chats);
    }

    [Fact]
    public void Today_starts_at_local_midnight()
    {
        var today = new DateTime(2026, 5, 10, 15, 0, 0, DateTimeKind.Local);
        Subscription At(long id, DateTime local) => new(Channel(id), DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime(), false);
        var list = new SubscriptionList([At(1, new(2026, 5, 10, 0, 0, 0)), At(2, new(2026, 5, 9, 23, 59, 59)), At(3, new(2026, 5, 10, 14, 0, 0)), At(4, new(2026, 5, 3)), new(Group(5), null, false)], [], 0);
        Assert.Equal([3L, 1], list.Recent(1, today).Select(s => s.Chat.RawId));
        Assert.Equal([3L, 1, 2], list.Recent(2, today).Select(s => s.Chat.RawId));
        Assert.Equal([3L, 1, 2], list.Recent(7, today).Select(s => s.Chat.RawId));
    }

    [Fact]
    public async Task Adding_keeps_everything_else_in_the_folder()
    {
        var f = Folder(3, "Чтение", Channel(1));
        (f.flags, f.pinned_peers, f.exclude_peers) = (DialogFilter.Flags.groups | DialogFilter.Flags.exclude_muted, [Channel(2).Peer], [Channel(4).Peer, Channel(9).Peer]);
        var other = Folder(4, "Другая", Channel(8));
        Tg.Folders.AddRange([f, other]);
        var r = await Add(3, "Чтение", Channel(1), Channel(2), Channel(4), Channel(4), Group(5));
        Assert.Equal((2, 0), (r.Added, r.Missing));   // 1 и 2 там уже были
        Assert.Equal([Channel(1).Id, Channel(4).Id, -5], Inside(3));
        var now = (DialogFilter)Tg.Folders.First(x => x?.ID == 3)!;
        Assert.Equal(DialogFilter.Flags.groups | DialogFilter.Flags.exclude_muted, now.flags);
        Assert.Equal(Channel(2).Id, Hub.Forwarding.Chat.FullId(Assert.Single(now.pinned_peers)));
        Assert.Equal(Channel(9).Id, Hub.Forwarding.Chat.FullId(Assert.Single(now.exclude_peers)));   // 4 из исключений убран
        Assert.Equal([Channel(8).Id], Inside(4));
    }

    [Fact]
    public async Task Nothing_new_means_no_write()
    {
        Tg.Folders.Add(Folder(3, "Чтение", Channel(1)));
        Assert.Equal(0, (await Add(3, "Чтение", Channel(1))).Added);
        Assert.Equal(0, Tg.FolderSaves);
    }

    [Fact]
    public async Task New_folder_takes_a_free_id()
    {
        Tg.Folders.AddRange([Folder(2, "Чтение"), Folder(4, "Работа")]);
        var r = await Add(null, " Новое ", Channel(1));
        Assert.Equal((3, "Новое", 1), (r.Folder.Id, r.Folder.Title, r.Added));
        Assert.Equal([Channel(1).Id], Inside(3));
    }

    [Fact]
    public async Task Lost_answer_does_not_make_a_second_folder()
    {
        Tg.AfterFolder = n => { if (n == 1) throw new IOException("обрыв"); };
        var r = await Add(null, "Новое", Channel(1), Channel(2));
        Assert.Equal((2, 2), (r.Added, Tg.FolderSaves));
        Assert.Single(Tg.Folders.OfType<DialogFilterBase>());
        Assert.Equal(2, Inside(r.Folder.Id).Length);
    }

    [Fact]
    public async Task Shared_folder_can_be_extended()
    {
        Tg.Folders.Add(new DialogFilterChatlist { id = 5, title = Title("Общая"), pinned_peers = [], include_peers = [Channel(1).Peer] });
        Assert.Equal(1, (await Add(5, "Общая", Channel(2))).Added);
        Assert.Equal([Channel(1).Id, Channel(2).Id], Inside(5));
    }

    [Fact]
    public async Task Refusals_change_nothing()
    {
        Tg.Folders.Add(Folder(2, "Полная", [.. Enumerable.Range(1, 99).Select(i => Channel(i))]));
        async Task No(string why, int? id, string title, params SavedChat[] chats) =>
            Assert.Contains(why, (await Assert.ThrowsAsync<FolderException>(() => Add(id, title, chats))).Message);
        await No("поместится ещё 1", 2, "Полная", Channel(200), Channel(201));
        await No("больше нет", 7, "Старая", Channel(200));
        await No("уже есть", null, "полная", Channel(200));
        await No("Введите", null, "  ", Channel(200));
        await No("длиннее", null, "Очень длинное имя", Channel(200));
        for (var i = 3; i < 12; i++) Tg.Folders.Add(Folder(i, $"Папка {i}"));
        await No("Папок уже 10", null, "Ещё", Channel(200));
        Assert.Equal(0, Tg.FolderSaves);
        Tg.IsPremium = true;
        Assert.Equal(2, (await Add(2, "Полная", Channel(200), Channel(201))).Added);
        Assert.Equal(1, (await Add(null, "Ещё", Channel(200))).Added);
    }

    [Fact]
    public void Search_looks_everywhere_and_keeps_ticked_in_sight()
    {
        Subscription Named(long id, string name, DateTime? since) => new(Channel(id) with { Name = name }, since, false);
        var list = new SubscriptionList([Named(1, "Новости города", Now.AddYears(-3)), Named(2, "Городские НОВОСТИ", null), Named(3, "Книги", Now), Named(4, "Архив новостей", Now)], [], 0);
        long[] Ids(string text, HashSet<long> ticked, int max = 10) => [.. list.Find(text, ticked, max).Rows.Select(s => s.Chat.RawId)];
        Assert.Equal([2L, 1], Ids(" новости  город ", []));             // все слова, в любом порядке, без учёта регистра
        Assert.Equal([3L, 4, 2, 1], Ids("новост", [Channel(3).Id]));    // отмеченное раньше остаётся вверху
        Assert.Equal([4L], Ids("новост", [], 1));
        Assert.Equal(3, list.Find("новост", new HashSet<long>(), 1).Found);
        Assert.Empty(Ids("нет такого", []));
    }

    [Fact]
    public async Task Every_folder_of_a_chat_is_named()
    {
        Tg.Subs = [new(Channel(1), Now, false, Now)];
        Tg.Folders.AddRange([Folder(2, "Чтение", Channel(1)), Folder(3, "Каналы"), Folder(4, "Новое"), Folder(5, "Работа")]);
        // Во вторую канал попал по правилу; «Новое» показывает только непрочитанное, её состав не постоянный
        Tg.List = new() { Chats = [Channel(1)], Folders = [new("Чтение", [Channel(1).Id]), new("Каналы", [Channel(1).Id]), new("Новое", [Channel(1).Id], true), new("Работа", [])] };
        var e = New();
        var r = await e.Subscriptions(None);
        Assert.Equal(["Чтение", "Каналы"], r.FoldersOf(Channel(1).Id));
        r = r.With((await e.AddToFolder(5, "Работа", [Channel(1)], None)).Folder).With((await e.AddToFolder(null, "Своя", [Channel(1)], None)).Folder);
        Assert.Equal(["Чтение", "Каналы", "Работа", "Своя"], r.FoldersOf(Channel(1).Id));
        r = r.With((await e.AddToFolder(3, "Каналы", [Channel(7)], None)).Folder);
        Assert.Contains("Каналы", r.FoldersOf(Channel(1).Id));   // попавшее по правилу не забылось
    }

    [Fact]
    public async Task Saved_list_learns_about_the_folder()
    {
        var e = New();
        var old = new ChatList { Chats = [Channel(1), Channel(2)], Folders = [new("Чтение", [Channel(1).Id])] };
        e.Book.Save(old);
        Tg.Folders.Add(Folder(2, "Чтение", Channel(1)));
        await e.AddToFolder(2, "Чтение", [Channel(2)], None);
        Assert.Equal([1L, 2], e.Book.List!.InFolder("Чтение").Select(c => c.RawId));
        Assert.Single(old.Folders[0].Chats);   // прежний список мог читаться в эту минуту
        await e.AddToFolder(null, "Новое", [Channel(1)], None);
        Assert.Equal([1L], e.Book.List!.InFolder("Новое").Select(c => c.RawId));
    }
}
