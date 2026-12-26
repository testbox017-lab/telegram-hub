namespace Hub.App;

/// <summary>«Мои подписки»: куда вступили сегодня или недавно, и раскладка по папкам Telegram.</summary>
public static class SubscriptionsDialog
{
    private const string PickFolder = "Выберите папку…", NewFolder = "Новая папка…";
    private static readonly (string Name, int Days)[] Periods = [("Сегодня", 1), ("Сегодня и вчера", 2), ("За 7 дней", 7), ("За 30 дней", F.SubscriptionList.MaxDays)];

    public static void Show(Window owner, Shell shell) => Build(owner, shell, null).ShowDialog();

    /// <param name="ready">готовые данные для снимков; null — загрузить из Telegram</param>
    public static Window Build(Window owner, Shell shell, F.SubscriptionList? ready)
    {
        Window w = null!;
        var (data, lane, closed, filling) = (ready, shell.Chats, false, false);
        var off = new HashSet<long>();   // с чего человек снял отметку; созданное им самим не отмечаем сразу
        var period = new ComboBox { MinWidth = 180, ItemsSource = Periods.Select(p => p.Name).ToList(), SelectedIndex = 0 };
        var folders = new ComboBox { MinWidth = 220 };
        var name = new TextBox { MaxLength = F.Engine.TitleLimit, MinWidth = 160, Margin = new(8, 0, 0, 0), ToolTip = $"Не длиннее {F.Engine.TitleLimit} знаков" };
        var list = new ListBox();
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        var (info, warn) = (Ui.Small(""), Ui.Text("", 13, brush: "SystemFillColorCautionBrush"));
        Button add = null!, refresh = null!, all = null!, none = null!;

        F.FolderInfo? Folder() => (folders.SelectedItem as ComboBoxItem)?.Tag as F.FolderInfo;
        bool IsNew() => (folders.SelectedItem as ComboBoxItem)?.Content as string == NewFolder && Folder() == null;
        List<F.Subscription> Shown() => data?.Recent(Periods[period.SelectedIndex].Days, DateTime.Now) ?? [];
        bool Has(F.Subscription s) => Folder()?.Has(s.Chat.Id) == true;
        List<SavedChat> Chosen() => [.. Shown().Where(s => !Has(s) && !off.Contains(s.Chat.Id)).Select(s => s.Chat)];

        void State()
        {
            var (free, n) = (!lane.Running, Chosen().Count);
            foreach (var c in (Control[])[period, folders, name, list, all, none]) c.IsEnabled = free && data != null;
            refresh.IsEnabled = free;
            name.Visibility = IsNew() ? Visibility.Visible : Visibility.Collapsed;
            add.IsEnabled = free && n > 0 && (Folder() != null || IsNew() && name.Text.Trim() != "");
            add.Content = n > 0 ? $"Добавить в папку ({n})" : "Добавить в папку";
            // Новые чаты папки, которую пересылают целиком, попадают в пересылку сами
            var cfg = shell.Cfg.Forward;
            var forwarded = Folder() is { } f && f.Title == cfg.Folder && cfg.FolderChats.Count == 0 && (cfg.UseFolder || cfg.AutoFolder);
            warn.Text = forwarded ? "Из этой папки идёт пересылка всех чатов. Добавленные каналы и группы тоже начнут пересылаться, с самого старого сообщения." : "";
            warn.Visibility = forwarded ? Visibility.Visible : Visibility.Collapsed;
        }

        void Fill()
        {
            list.Items.Clear();
            var shown = Shown();
            foreach (var s in shown)
            {
                var at = s.Since!.Value.ToLocalTime();
                var note = Ui.Small((Has(s) ? "уже в папке, " : s.Mine ? "создано вами, " : "") + $"{s.Chat.Kind}, " + (at.Date == DateTime.Today ? $"сегодня в {at:HH:mm}" : $"{at:dd.MM HH:mm}"));
                DockPanel.SetDock(note, Dock.Right);
                var title = Ui.Text(s.Chat.Name);
                (title.TextTrimming, title.TextWrapping, title.ToolTip) = (TextTrimming.CharacterEllipsis, TextWrapping.NoWrap, s.Chat.Name);
                var content = Ui.Column(title);
                if (data!.FoldersOf(s.Chat.Id) is { Count: > 0 } inside)
                {
                    var where = Ui.Text((inside.Count == 1 ? "в папке: " : "в папках: ") + string.Join(", ", inside), 12, brush: "AccentTextFillColorPrimaryBrush");
                    (where.TextTrimming, where.TextWrapping, where.ToolTip) = (TextTrimming.CharacterEllipsis, TextWrapping.NoWrap, where.Text);
                    content.Children.Add(where);
                }
                var check = new CheckBox { Content = content, FontSize = 14, IsChecked = !Has(s) && !off.Contains(s.Chat.Id), IsEnabled = !Has(s) };
                check.Click += (_, _) =>
                {
                    if (check.IsChecked == true) off.Remove(s.Chat.Id); else off.Add(s.Chat.Id);
                    State();
                };
                list.Items.Add(new ListBoxItem { HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = new DockPanel { Children = { note.With(left: 12), check } } });
            }
            if (data != null)
                info.Text = (shown.Count == 0 ? "За это время вступлений не нашлось." : $"Нашлось: {shown.Count}.") + (data.Unknown > 0 ? $" Групп, где дату вступления узнать не удалось: {data.Unknown}." : "");
            State();
        }

        void Folders(string select)
        {
            filling = true;
            folders.Items.Clear();
            folders.Items.Add(new ComboBoxItem { Content = PickFolder });
            foreach (var f in data?.Folders ?? []) folders.Items.Add(new ComboBoxItem { Content = f.Title, Tag = f });
            folders.Items.Add(new ComboBoxItem { Content = NewFolder });
            folders.SelectedItem = folders.Items.Cast<ComboBoxItem>().FirstOrDefault(i => i.Tag is F.FolderInfo f && f.Title == select) ?? folders.Items[0];
            filling = false;
        }

        void Take(F.SubscriptionList loaded)
        {
            data = loaded;
            foreach (var s in loaded.Items.Where(s => s.Mine)) off.Add(s.Chat.Id);
            Folders(Folder()?.Title ?? shell.Cfg.SubscriptionsFolder);
            Fill();
        }

        // Ход загрузки и просьбы Telegram подождать видны прямо здесь
        void Note(string text) { if (lane.Running && text != "") info.Text = text; }

        void Run(string what, Func<CancellationToken, Task> job, Action<bool> done)
        {
            var started = lane.Run(what, job, ok => { if (!closed) done(ok); });
            if (started) info.Text = what;
            State();
            if (!started) info.Text = "Сейчас программа занята. Нажмите «Обновить» чуть позже.";
        }

        void Load()
        {
            F.SubscriptionList? loaded = null;
            Run("Загружаю ваши каналы и группы, это может занять несколько минут…", async ct => loaded = await shell.ChatsEngine.Subscriptions(ct), ok =>
            {
                if (ok) Take(loaded!);
                else { State(); info.Text = "Список не загрузился: " + lane.LastLine; }
            });
        }

        void Add()
        {
            var (chats, folder, title) = (Chosen(), Folder(), Folder()?.Title ?? name.Text.Trim());
            F.FolderResult? result = null;
            Run("Добавляю в папку…", async ct => result = await shell.ChatsEngine.AddToFolder(folder?.Id, title, chats, ct), ok =>
            {
                if (!ok) { State(); info.Text = lane.LastLine; return; }
                var now = result!.Folder;
                data = data!.With(now);
                shell.Cfg.SubscriptionsFolder = now.Title;
                shell.Save();
                name.Text = "";
                Folders(now.Title);
                Fill();
                info.Text = $"Готово. В папку «{now.Title}» добавлено: {result.Added}." + (result.Missing > 0 ? $" Не добавилось: {result.Missing}." : "");
            });
        }

        void Check(bool on)
        {
            foreach (var s in Shown()) if (on) off.Remove(s.Chat.Id); else off.Add(s.Chat.Id);
            Fill();
        }

        add = Ui.Button("Добавить в папку", Add, true);
        refresh = Ui.Button("Обновить", Load, tip: "Загрузить список из Telegram ещё раз");
        (all, none) = (Ui.Button("Выбрать все", () => Check(true)), Ui.Button("Снять все", () => Check(false)));
        period.SelectionChanged += (_, _) => Fill();
        folders.SelectionChanged += (_, _) => { if (!filling) { Fill(); if (IsNew()) name.Focus(); } };
        name.TextChanged += (_, _) => State();

        var top = new DockPanel { Margin = new(0, 0, 0, 10) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Children = { all.With(right: 8), none.With(right: 8), refresh.With() } };
        DockPanel.SetDock(buttons, Dock.Right);
        top.Children.Add(buttons);
        top.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { Ui.Text("Вступили").With(right: 10), period } });
        var into = new StackPanel { Orientation = Orientation.Horizontal, Children = { Ui.Text("Папка Telegram").With(right: 10), folders, name } };
        var bottom = Ui.Column(info.With(top: 8, bottom: 10), into, warn.With(top: 8));
        var body = new DockPanel();
        foreach (var (e, d) in ((FrameworkElement, Dock)[])[(top, Dock.Top), (bottom, Dock.Bottom)]) { DockPanel.SetDock(e, d); body.Children.Add(e); }
        body.Children.Add(list);
        w = Ui.Dialog(owner, "Мои подписки", 720, 600, body, add, Ui.Button("Закрыть", () => w.Close()));
        w.MinWidth = 640;
        lane.Noted += Note;
        w.Closed += (_, _) =>
        {
            closed = true;
            lane.Noted -= Note;
            lane.Stop();
        };
        if (ready != null) Take(ready);
        else
        {
            Folders("");
            State();
            w.Loaded += (_, _) => Load();
        }
        return w;
    }
}
