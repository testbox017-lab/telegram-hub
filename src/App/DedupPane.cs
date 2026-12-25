namespace Hub.App;

/// <summary>Вкладка «Дубликаты»: группа, найденное и удаление.</summary>
public sealed class DedupPane : Pane
{
    private readonly TextBlock _chat = Ui.Text("", 16, true), _info = Ui.Small("");
    private readonly Button _check, _look, _delete;
    private readonly MenuItem _lookSimilar, _deleteSimilar, _openReport;
    private readonly List<Control> _needChat = [], _needReady = [];
    private (string Path, DateTime At, int Count) _pending;

    /// <summary>Сколько дублей ждут решения.</summary>
    public int Found { get; private set; }

    public DedupPane(Shell shell) : base(shell, shell.Dedup)
    {
        _check = B(_needChat, "Проверить", () => Shell.WithGroup("Проверка…", (c, ct) => Shell.DedupEngine.Check(c, false, ct)), tip: "Ищет дубли и пишет отчёт. Ничего не удаляет");
        _look = B(_needChat, "Посмотреть найденное", () => Look(false), tip: "Картинки оригиналов и дублей. Здесь можно снять отметку с того, что нужно оставить");
        _delete = B(_needChat, "Удалить отмеченные…", () => Shell.WithGroup("Удаление дублей…", (c, ct) => Shell.DedupEngine.DeleteReport(c, Shell.Ask, ct)), tip: "Удаляет то, что отмечено в последнем отчёте. Сначала сверит каждую пару и спросит");
        _lookSimilar = M(_needChat, "Посмотреть похожие фото", () => Look(true));
        _deleteSimilar = M(_needChat, "Удалить отмеченные похожие…", () => Shell.WithGroup("Удаление похожих…", (c, ct) => Shell.DedupEngine.DeleteSimilar(c, Shell.Ask, ct)));
        _openReport = M(null, "Открыть отчёт таблицей", () => { if (Shell.Group is { } c && Shell.DedupEngine.Report(c.Id) is { } t) Shell.Window.Open(t.Path); });
        Build(Card("Где искать дубли", _chat, _info, B(_needReady, "Выбрать…", Pick)), [_check, _look, _delete],
            [
                M(_needChat, "Наблюдать за новыми сообщениями…", Watch, "Находит дубли сразу, как только они появляются"),
                M(_needChat, "Сравнить с другой группой…", Cross, "Удалить здесь то, что уже есть в другой группе"),
                M(_needChat, "Проверить всё заново", () => Shell.WithGroup("Проверка заново…", (c, ct) => Shell.DedupEngine.Check(c, true, ct)), "Прочитать всю историю группы ещё раз. В большой группе это часы"),
                new Separator(),
                M(_needChat, "Найти похожие фото", () => Shell.WithGroup("Поиск похожих…", (c, ct) => Shell.DedupEngine.FindSimilar(c, ct), ok => { if (ok && Shell.DedupEngine.ReviewSimilar(Shell.Group!) is { Groups.Count: > 0 } && Window.IsVisible) Look(true); })),
                _lookSimilar, _deleteSimilar,
                new Separator(),
                M(_needChat, "Вернуть из корзины…", Restore), M(null, "Сводка удалённого", Summary), _openReport, M(null, "Открыть файл журнала", () => Shell.Window.OpenLog()),
            ]);
    }

    public override void Refresh()
    {
        var (chat, cfg) = (Shell.Group, Shell.Cfg.Dedup);
        _chat.Text = chat?.Title ?? "Группа не выбрана";
        _chat.ToolTip = _chat.Text;
        (Found, var made) = Pending(chat?.Id);
        _info.Text = chat == null ? "Выберите группу или канал, где искать дубли" : chat.KindName + "\n" + (made is { } at ? $"Проверка {at:dd.MM.yyyy HH:mm}, отмечено к удалению: {Found}" : "Проверок ещё не было");
        _look.Content = Found > 0 ? $"Посмотреть найденное ({Found})" : "Посмотреть найденное";
        Mode.Text = $"Ищу: {(cfg.TypeSet.Count == D.Kinds.All.Length ? "сообщения всех типов" : string.Join(", ", cfg.TypeSet.Order().Select(k => k.Title())))}. Сравниваю {cfg.CompareName}. Оставляю {cfg.KeepName}. "
            + (cfg.Trash == 0 ? "Корзина выключена." : $"Копии удалённого: «{Shell.Book.List?.ById(cfg.Trash)?.Name ?? "корзина"}».");
        base.Refresh();
        foreach (var b in _needReady) b.IsEnabled = Free;
        foreach (var b in _needChat) b.IsEnabled = Free && chat != null;
        _look.IsEnabled &= made != null;
        _delete.IsEnabled &= Found > 0;
        _openReport.IsEnabled = made != null;
        _lookSimilar.IsEnabled &= File.Exists(Shell.DedupEngine.SimilarPath(chat?.Id ?? 0));
        _deleteSimilar.IsEnabled &= _lookSimilar.IsEnabled;
        // Главное действие: сначала проверить, а когда найдено — посмотреть
        var main = Found > 0 ? _look : _check;
        foreach (var b in (Button[])[_check, _look])
            if (b == main) b.SetResourceReference(FrameworkElement.StyleProperty, "AccentButtonStyle"); else b.ClearValue(FrameworkElement.StyleProperty);
    }

    /// <summary>Отчёт бывает большим: читаем его, только когда он изменился.</summary>
    private (int Count, DateTime? Made) Pending(long? id)
    {
        if (id is not { } chat) return (0, null);
        var path = Shell.DedupEngine.ReportPath(chat);
        var other = path[..^4] + "_new.csv";
        var at = ((string[])[path, other]).Select(File.GetLastWriteTimeUtc).Max();
        if (at.Year < 2000) return (0, null);
        if (!Shell.Dedup.Running && (_pending.Path != path || _pending.At != at))
            try { _pending = (path, at, Shell.DedupEngine.Pending(chat).Count); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (0, at.ToLocalTime()); }
        return _pending.Path == path ? (_pending.Count, at.ToLocalTime()) : (0, null);
    }

    // ---------------------------------------------------------------- действия

    private void Pick()
    {
        if (ChatPicker.Pick(Window, Shell, Shell.Dedup, "Где искать дубли") is not { Chat: { } c }) return;
        Shell.Dedup.Run("Открываю группу…", async ct =>
        {
            if (await Shell.DedupEngine.Open(c.Id, ct) is not { } chat) return;
            (Shell.Group, Shell.Cfg.Dedup.Chat) = (chat, chat.Id);
            Shell.Save();
            Shell.Dedup.Say($"Группа: {chat.Title}.");
            if (!chat.CanDelete) Shell.Dedup.Say("У вас нет права удалять чужие сообщения здесь: удаляться смогут только ваши.");
        });
    }

    private void Look(bool similar)
    {
        D.Review? review;
        try { review = similar ? Shell.DedupEngine.ReviewSimilar(Shell.Group!) : Shell.DedupEngine.ReviewReport(Shell.Group!); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Ui.Warn(Window, $"Отчёт не читается: {e.Message}"); return; }
        if (review is not { Groups.Count: > 0 }) { Shell.Dedup.Say(similar ? "Похожих фото для просмотра нет." : "В отчёте нет дублей."); return; }
        ReviewDialog.Show(Window, Shell, review);
        Shell.Window.Refresh();
    }

    private void Watch()
    {
        var trash = Shell.Cfg.Dedup.Trash == 0 ? null : Shell.DedupEngine.SavedChats?.ById(Shell.Cfg.Dedup.Trash)?.Name ?? "корзина";
        if (WatchDialog.Ask(Window, Shell.Cfg.Dedup, trash) is { } delete) Shell.StartWatch(delete);
    }

    private void Cross()
    {
        if (ChatPicker.Pick(Window, Shell, Shell.Dedup, "Где лежат оригиналы (эта группа не изменится)") is not { Chat: { } c }) return;
        Shell.WithGroup("Сравниваю группы…", async (chat, ct) => { if (await Shell.DedupEngine.Open(c.Id, ct) is { } source) await Shell.DedupEngine.Cross(chat, source, Shell.Ask, ct); });
    }

    private void Restore()
    {
        var what = InputDialog.Ask(Window, "Вернуть из корзины", "Что вернуть?", "24ч", "За последние часы, например 24ч, или номера удалённых сообщений через запятую. Сообщения придут в конец группы.",
            check: s => D.Engine.ParseRestore(s) == null ? "Напишите, например, 24ч или номера сообщений." : null);
        if (what != null) Shell.WithGroup("Возвращаю из корзины…", (c, ct) => Shell.DedupEngine.Restore(c, what, Shell.Ask, ct));
    }

    private void Summary()
    {
        if (Shell.Group is { } c) TextDialog.Build(Window, "Сводка удалённого", D.Stats.Summary(Program.Dir, c.Id, c.Title, DateTime.Now)).ShowDialog();
    }
}
