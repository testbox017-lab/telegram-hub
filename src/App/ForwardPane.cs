namespace Hub.App;

/// <summary>Вкладка «Пересылка»: откуда, куда и действия.</summary>
public sealed class ForwardPane : Pane
{
    private readonly TextBlock _src = Ui.Text("", 16, true), _srcInfo = Ui.Small(""), _dst = Ui.Text("", 16, true), _dstInfo = Ui.Small("");
    private readonly MenuItem _resend, _learn;
    private readonly List<Control> _needBoth = [], _needReady = [], _oneChat = [];
    private readonly RadioButton _single = new() { Content = "Один чат", FontSize = 14, MinWidth = 0 }, _folder = new() { Content = "Чаты папки", FontSize = 14, MinWidth = 0 };

    public ForwardPane(Shell shell) : base(shell, shell.Forward)
    {
        var cards = new Grid();
        cards.ColumnDefinitions.Add(new());
        cards.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        cards.ColumnDefinitions.Add(new());
        void Place(UIElement e, int col) { Grid.SetColumn(e, col); cards.Children.Add(e); }
        _single.Click += (_, _) => UseFolder(false);
        _folder.Click += (_, _) => UseFolder(true);
        Place(Card("Откуда", _src, _srcInfo, B(_needReady, "Выбрать…", () => { if (Shell.Cfg.Forward.UseFolder) UseFolder(true, choose: true); else Pick(true); }),
            _single.With(left: 14), _folder.With(left: 18)), 0);
        var arrow = Ui.Text("→", 22);
        arrow.Margin = new(12, 0, 12, 0);
        Place(arrow, 1);
        Place(Card("Куда", _dst, _dstInfo, B(_needReady, "Выбрать…", () => Pick(false))), 2);

        _resend = M(null, "Дослать пропущенные…", Resend, "Сообщения, которые пропустил фильтр типов, которые программа сочла дублями или не смогла отправить");
        _learn = M(_needReady, "Запомнить медиа получателя", () => Shell.Forward.Run("Просматриваю получателя…", ct => Shell.ForwardEngine.LearnMedia(Shell.Dst!, ct)),
            "Запоминает фото и видео, которые уже есть в получателе, чтобы не присылать их ещё раз. Не нужно, если получатель проверен на вкладке «Дубликаты»");
        Build(cards, [
            B(_needBoth, "Переслать всё новое", Everything, true, "Один раз: всё, что ещё не переслано, от старых к новым"),
            B(_needBoth, "Живой режим", () => Shell.StartLive(Shell.Cfg.Forward.UseFolder ? Shell.ForwardEngine.SavedQueue() : null), tip: "Дослать старое и сразу пересылать новое, пока не нажмёте «Стоп»")],
            [
                M(_oneChat, "Проверить доступ", () => Shell.Forward.Run("Проверяю…", ct => Shell.ForwardEngine.Check(Shell.Src, Shell.Dst, ct))),
                M(_oneChat, "Пробный прогон", () => Forward(null, dry: true), "Показывает, что будет переслано, но ничего не отправляет"),
                M(_oneChat, "Переслать только часть…", Part, "Переслать только указанное число сообщений"),
                _resend,
                M(_oneChat, "Начать заново…", Reset, "Забыть прогресс и пересылать с самого старого сообщения"),
                new Separator(), _learn, M(null, "Открыть файл журнала", () => Shell.Window.OpenLog()),
            ]);
    }

    public override void Refresh()
    {
        base.Refresh();
        var (src, dst, cfg, engine) = (Shell.Src, Shell.Dst, Shell.Cfg.Forward, Shell.ForwardEngine);
        var many = cfg.UseFolder;
        var queue = many ? engine.SavedQueue() : null;
        (_single.IsChecked, _folder.IsChecked) = (!many, many);
        _single.IsEnabled = _folder.IsEnabled = Free;
        _src.Text = many ? $"Папка «{cfg.Folder}»" : src?.Title ?? "Не выбрано";
        _dst.Text = dst?.Title ?? "Не выбрано";
        _src.ToolTip = _src.Text;
        _dst.ToolTip = _dst.Text;
        _dstInfo.Text = dst == null ? "" : dst.KindName + (dst.NoPost != null ? $", писать нельзя: {dst.NoPost}" : "");
        _dstInfo.ToolTip = dst?.NoPost;
        var (waiting, dups) = (0, 0);
        if (many)
        {
            _srcInfo.Text = queue is not { Count: > 0 } ? "Чаты не выбраны" : $"Чатов: {queue.Count}\nПересылаются по очереди";
        }
        else if (!Shell.Forward.Running)   // пока идёт пересылка, прогресс меняется в другом потоке
        {
            _srcInfo.Text = src == null ? "" : src.KindName + (src.Protected ? ", пересылка запрещена" : "");
            if (src != null && dst != null)
            {
                var (state, key) = (engine.State, F.State.Key(src, dst));
                var last = state.LastId(key);
                (waiting, dups) = (state.SkippedCount(key) + state.FailedCount(key), state.DupCount(key));
                _srcInfo.Text += last == 0 ? "\nЕщё ничего не переслано" : $"\nПереслано до #{last}" + (waiting > 0 ? $", можно дослать: {waiting}" : "");
            }
        }
        var mode = cfg.Summary();
        Mode.Text = mode.Count == 0 ? "Пересылается всё, без фильтров." : "Включено: " + string.Join("; ", mode) + ".";
        Mode.ToolTip = Mode.Text;
        _learn.Visibility = cfg.SkipDuplicates && dst != null ? Visibility.Visible : Visibility.Collapsed;
        foreach (var b in _needReady) b.IsEnabled = Free;
        foreach (var b in _needBoth) b.IsEnabled = Free && dst != null && (many ? queue is { Count: > 0 } : src != null);
        // Эти действия относятся к одному чату
        foreach (var b in _oneChat) b.IsEnabled = Free && !many && src != null && dst != null;
        _resend.IsEnabled = Free && !many && src != null && dst != null && (waiting + dups > 0 || cfg.Routes.Count > 0);
    }

    // ---------------------------------------------------------------- действия

    private void Forward(int? limit, bool dry = false)
    {
        var (src, dst) = (Shell.Src!, Shell.Dst!);
        Task Job(CancellationToken ct) => Shell.ForwardEngine.ForwardSource(src, dst, ct, limit, dry);
        if (dry) Shell.Forward.Run("Пробный прогон…", Job);
        else Shell.RunForwarding("Пересылка…", Job);
    }

    private void Part()
    {
        var text = InputDialog.Ask(Window, "Переслать часть", "Сколько сообщений переслать?", "100", check: s => int.TryParse(s, out var n) && n > 0 ? null : "Введите число больше нуля.");
        if (text != null) Forward(int.Parse(text));
    }

    private void Pick(bool source)
    {
        var cfg = Shell.Cfg.Forward;
        var choice = ChatPicker.Pick(Window, Shell, Shell.Forward, source ? "Откуда пересылать" : "Куда пересылать", source ? cfg.SourceSearch : "");
        if (choice == null) return;
        Shell.Forward.Run("Открываю чат…", async ct =>
        {
            if (await choice.Open(Shell.ForwardEngine, ct) is not { } chat) return;
            if (chat.Id == (source ? Shell.Dst : Shell.Src)?.Id) { Shell.Forward.Say("Источник и получатель не могут быть одним чатом."); return; }
            if (source) (Shell.Src, Shell.Cfg.Forward.Source, Shell.Cfg.Forward.SourceSearch) = (chat, chat.Id, choice.Search);
            else (Shell.Dst, Shell.Cfg.Forward.Target) = (chat, chat.Id);
            Shell.Save();
            Shell.Forward.Say($"{(source ? "Источник" : "Получатель")}: {chat.Title} ({chat.KindName}).");
            if (source && chat.Protected) Shell.Forward.Say("В этом чате запрещена пересылка, Telegram не даст переслать сообщения.");
            if (!source && chat.NoPost != null) Shell.Forward.Say($"Писать сюда нельзя: {chat.NoPost}.");
        });
    }

    /// <summary>«Один чат» или «Чаты папки». Чаты папки ещё не выбирали — сразу спрашиваем какие.</summary>
    private void UseFolder(bool on, bool choose = false)
    {
        if (!on || !choose && Shell.ForwardEngine.SavedQueue() is { Count: > 0 } || FolderDialog.Show(Window, Shell)) Shell.Cfg.Forward.UseFolder = on;
        Shell.Save();
        Shell.Window.Refresh();
    }

    private void Everything()
    {
        if (!Shell.Cfg.Forward.UseFolder) { Forward(null); return; }
        var (folder, queue, dst) = (Shell.Cfg.Forward.Folder, Shell.ForwardEngine.SavedQueue()!, Shell.Dst!);
        Shell.RunForwarding("Пересылка чатов папки…", async ct => await Shell.ForwardEngine.Batch(folder, await Shell.ForwardEngine.FreshQueue(queue, TimeSpan.FromDays(1), ct), dst, ct));
    }

    /// <summary>У каждого получателя свой прогресс. Если их несколько, спрашиваем, о каком речь.</summary>
    private void WithTarget(string title, Action<F.Chat> then)
    {
        var routes = Shell.Cfg.Forward.Routes;
        if (routes.Count == 0) { then(Shell.Dst!); return; }
        if (ChoiceDialog.Ask(Window, title, "Для какого получателя?", [Shell.Dst!.Title, .. routes.Select(r => r.Title)]) is not { } n) return;
        if (n == 0) { then(Shell.Dst!); return; }
        F.Chat? chat = null;
        Shell.Forward.Run("Открываю чат…", async ct => chat = await Shell.ForwardEngine.OpenId(routes[n - 1].Chat, ct), _ => { if (chat != null) then(chat); });
    }

    private void Resend() => WithTarget("Дослать пропущенные", dst =>
    {
        var src = Shell.Src!;
        var waiting = Shell.ForwardEngine.State.Resendable(F.State.Key(src, dst));
        if (waiting.Count == 0) { Shell.Forward.Say($"Для «{dst.Title}» досылать нечего."); return; }
        if (ResendDialog.Ask(Window, waiting) is { Count: > 0 } kinds) Shell.RunForwarding("Досылаю…", ct => Shell.ForwardEngine.Resend(src, dst, kinds, ct));
    });

    private void Reset() => WithTarget("Начать заново", dst =>
    {
        var src = Shell.Src!;
        if (!Ui.Ask(Window, $"Забыть, что уже переслано из «{src.Title}» в «{dst.Title}»?\n\nСледующая пересылка начнётся с самого старого сообщения, и всё пересланное раньше придёт ещё раз. Отменить это нельзя.")) return;
        Shell.ForwardEngine.State.Reset(F.State.Key(src, dst));
        Shell.Forward.Say($"Прогресс «{src.Title}» → «{dst.Title}» сброшен.");
        Shell.Window.Refresh();
    });
}
