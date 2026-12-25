namespace Hub.App;

/// <summary>Одно поле и «OK».</summary>
public static class InputDialog
{
    /// <param name="check">null — всё верно, иначе что не так</param>
    public static string? Ask(Window owner, string title, string text, string value = "", string? note = null, bool secret = false, Func<string, string?>? check = null)
    {
        string? result = null;
        var (w, _) = Build(owner, title, text, value, note, secret, check, s => result = s);
        w.ShowDialog();
        return result;
    }

    public static (Window Window, Button Ok) Build(Window owner, string title, string text, string value, string? note, bool secret, Func<string, string?>? check, Action<string> done)
    {
        Window w = null!;
        var box = new TextBox { Text = value, FontSize = 16 };
        var hidden = new PasswordBox { FontSize = 16 };
        var error = Ui.Text("", 13, brush: "SystemFillColorCriticalBrush");
        var ok = Ui.Button("OK", () =>
        {
            var s = secret ? hidden.Password : box.Text.Trim();
            error.Text = s == "" ? "Поле пустое." : check?.Invoke(s) ?? "";
            if (error.Text != "") return;
            done(s);
            w.Close();
        }, true);
        ok.IsDefault = true;
        FrameworkElement field = secret ? hidden : box;
        var body = Ui.Column(Ui.Text(text).With(bottom: 8), field, error.With(top: 6));
        if (note != null) body.Children.Insert(1, Ui.Text(note, 13, brush: "TextFillColorSecondaryBrush").With(bottom: 8));
        w = Ui.Dialog(owner, title, 460, double.NaN, body, ok, Ui.Button("Отмена", () => w.Close()));
        w.Loaded += (_, _) => { field.Focus(); box.SelectAll(); };
        return (w, ok);
    }
}

public static class LoginDialog
{
    private static (string Text, string Note) Words(string what) => what switch
    {
        "phone_number" => ("Номер телефона вашего аккаунта Telegram", "Вместе с кодом страны, например +79001234567. Номер и код уходят только в Telegram."),
        "verification_code" => ("Код из Telegram", "Telegram прислал его в приложение на другом вашем устройстве, а если его нет, то в SMS."),
        _ => ("Облачный пароль", "У аккаунта включена двухэтапная проверка. Это пароль, который вы сами задали в Telegram."),
    };

    public static string? Ask(Window owner, string what, int attempt)
    {
        var (text, note) = Words(what);
        return InputDialog.Ask(owner, "Вход в Telegram", text, note: (attempt > 1 ? "Не подошло, попробуйте ещё раз.\n" : "") + note, secret: what == "password");
    }
}

/// <summary>Чем начинать работу. Пустая папка — оттуда ничего не переносим.</summary>
public sealed record SetupResult(AppSettings Settings, string Forwarder, string Dedup);

/// <summary>Первый запуск: перенести всё из прежних программ или ввести ключи.</summary>
public static class SetupDialog
{
    public static SetupResult? Show(Window owner, string dir, AppSettings cfg)
    {
        SetupResult? result = null;
        var (f, d) = OldPrograms.Find(dir);
        Build(owner, cfg, f ?? "", d ?? "", r => result = r).ShowDialog();
        return result;
    }

    public static Window Build(Window owner, AppSettings cfg, string forwarder, string dedup, Action<SetupResult> done)
    {
        Window w = null!;
        Button import = null!;
        AppSettings Copy() => new()
        {
            ApiId = cfg.ApiId, ApiHash = cfg.ApiHash, LogFontSize = cfg.LogFontSize, AutoUpdate = cfg.AutoUpdate, TrayHintShown = cfg.TrayHintShown, DedupTab = cfg.DedupTab,
            Forward = cfg.Forward.Clone(), Dedup = cfg.Dedup.Clone(),
        };

        void Import()
        {
            try
            {
                if (forwarder != "" && OldRunning.Forwarder(forwarder)) { Ui.Warn(w, "Прежняя программа пересылки сейчас открыта. Закройте её: правой кнопкой по значку в трее, «Выход». Потом нажмите ещё раз."); return; }
                if (dedup != "" && OldRunning.Dedup(dedup)) { Ui.Warn(w, "Прежняя программа дубликатов сейчас открыта. Закройте её: правой кнопкой по значку в трее, «Выход». Потом нажмите ещё раз."); return; }
                var s = Copy();
                var keys = new List<(string Where, int Id, string Hash)>();
                if (forwarder != "")
                {
                    var o = OldPrograms.Forwarder(forwarder, Dpapi.Unprotect);
                    s.Forward = o.Settings;
                    keys.Add(("из программы пересылки", o.ApiId, o.ApiHash));
                }
                if (dedup != "")
                {
                    var o = OldPrograms.Dedup(dedup, Dpapi.Unprotect);
                    s.Dedup = o.Settings;
                    keys.Add(("из программы дубликатов", o.ApiId, o.ApiHash));
                }
                keys = [.. keys.Where(k => k.Id != 0 && k.Hash != "").DistinctBy(k => (k.Id, k.Hash))];
                var n = keys.Count < 2 ? 0 : ChoiceDialog.Ask(w, "Ключи Telegram", "В программах разные ключи api_id. Какие взять?", [.. keys.Select(k => $"{k.Id}, {k.Where}")]) ?? -1;
                if (n < 0) return;
                if (keys.Count > 0) (s.ApiId, s.ApiHash) = (keys[n].Id, keys[n].Hash);
                if (s.ApiId == 0 || s.ApiHash == "") { Ui.Warn(w, "Ключи Telegram в прежних программах не нашлись. Введите их ниже: перенос продолжится с ними."); return; }
                done(new(s, forwarder, dedup));
                w.Close();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or BrokenFileException) { Ui.Warn(w, $"Не удалось прочитать настройки: {e.Message}"); }
        }

        FrameworkElement Row(string title, Func<string> get, Action<string> set, Func<string, bool> fits, string hint)
        {
            var path = Ui.Small("");
            (path.TextTrimming, path.TextWrapping) = (TextTrimming.CharacterEllipsis, TextWrapping.NoWrap);
            void Show() => (path.Text, path.ToolTip) = (get() == "" ? "не найдена, переноса не будет" : get(), get() == "" ? null : get());
            var pick = Ui.Button("Папка…", () =>
            {
                var o = new Microsoft.Win32.OpenFolderDialog { Title = hint };
                if (o.ShowDialog(w) != true) return;
                if (!fits(o.FolderName)) { Ui.Warn(w, "В этой папке нет настроек нужной программы."); return; }
                set(o.FolderName);
                Show();
                import.IsEnabled = true;
            }).With(left: 12);
            Show();
            var row = new DockPanel { Margin = new(0, 0, 0, 8) };
            DockPanel.SetDock(pick, Dock.Right);
            row.Children.Add(pick);
            row.Children.Add(Ui.Column(Ui.Text(title), path));
            return row;
        }

        var id = new TextBox { Text = cfg.ApiId == 0 ? "" : $"{cfg.ApiId}" };
        var hash = new PasswordBox();
        var any = forwarder != "" || dedup != "";
        import = Ui.Button("Перенести", Import, any);
        import.IsEnabled = any;
        var ok = Ui.Button("Продолжить без переноса", () =>
        {
            if (!int.TryParse(id.Text.Trim(), out var n) || n <= 0) { Ui.Warn(w, "api_id — это число."); return; }
            var h = hash.Password.Trim();
            if (h.Length != 32 || !h.All(char.IsAsciiHexDigit)) { Ui.Warn(w, "api_hash — это 32 знака: цифры и буквы a–f."); return; }
            var s = Copy();
            (s.ApiId, s.ApiHash, s.Dedup.LookFirst) = (n, h, true);
            done(new(s, "", ""));
            w.Close();
        }, !any);

        var first = Ui.Column(Ui.Text("Перенести из прежних программ", 15, true).With(bottom: 4),
            Ui.Text("Перейдут ключи, выбранные чаты, фильтры, правила, корзина, то, докуда уже переслано, и всё, что известно о сообщениях в группах. Прежние папки не изменятся. Обе программы перед этим закройте: значок в трее, «Выход».").With(bottom: 12),
            Row("Пересылка", () => forwarder, p => forwarder = p, OldPrograms.IsForwarder, "Папка прежней программы пересылки"),
            Row("Дубликаты", () => dedup, p => dedup = p, OldPrograms.IsDedup, "Папка прежней программы дубликатов"), Ui.Row(import).With(top: 4));
        var second = Ui.Column(Ui.Text("Или начать с чистого листа", 15, true).With(bottom: 4),
            Ui.Text("Ключи выдаёт Telegram в разделе API development tools на странице:"), Ui.Link("my.telegram.org", "https://my.telegram.org").With(bottom: 6),
            Ui.Field("api_id", id, 90), Ui.Field("api_hash", hash, 90));
        w = Ui.Dialog(owner, "Первый запуск", 580, double.NaN, Ui.Column(Ui.Card(first).With(bottom: 12), Ui.Card(second)), ok, Ui.Button("Отмена", () => w.Close()));
        return w;
    }
}

/// <summary>Выбранный чат: из списка или по ссылке.</summary>
public sealed record ChatChoice(SavedChat? Chat, string Search)
{
    public Task<F.Chat?> Open(F.Engine e, CancellationToken ct) => Chat != null ? e.Open(Chat.Peer, Chat.Name, ct) : e.OpenLink(Search, ct);
}

/// <summary>Список чатов с поиском и папками Telegram.</summary>
public static class ChatPicker
{
    private const string AllChats = "Все чаты";

    public static ChatChoice? Pick(Window owner, Shell shell, Lane lane, string title, string search = "")
    {
        ChatChoice? result = null;
        Build(owner, shell, lane, title, search, c => result = c).ShowDialog();
        return result;
    }

    public static Window Build(Window owner, Shell shell, Lane lane, string title, string search, Action<ChatChoice> done)
    {
        Window w = null!;
        // Ссылки и боты нужны только пересылке: дубли ищем в группах и каналах из списка
        var links = lane.Topic == Topic.Forward;
        bool IsLink(string text) => links && F.Engine.LinkName(text) != null;
        var box = new TextBox { Text = search };
        var folders = new ComboBox { MinWidth = 190, Margin = new(8, 0, 0, 0) };
        var list = new ListBox();
        var info = Ui.Small("");
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        Button refresh = null!;
        refresh = Ui.Button("Обновить список", () => Load(true), tip: "Загрузить список групп, каналов и папок из Telegram");
        var ok = Ui.Button("Выбрать", Accept, true);
        ok.IsDefault = true;

        void Accept()
        {
            var text = box.Text.Trim();
            var chat = (list.SelectedItem as ListBoxItem)?.Tag as SavedChat;
            if (chat == null && !IsLink(text)) { info.Text = links ? "Выберите чат в списке или введите @имя либо ссылку t.me/имя." : "Выберите группу или канал в списке."; return; }
            done(new(chat, text));
            w.Close();
        }

        void Fill()
        {
            list.Items.Clear();
            if (shell.Book.List is not { } all) return;
            var from = folders.SelectedItem is string f && f != AllChats ? all.InFolder(f) : all.Chats;
            if (!links) from = [.. from.Where(c => !c.IsBot)];
            var text = box.Text.Trim();
            var found = from.Where(c => text == "" || c.Name.Contains(text, StringComparison.CurrentCultureIgnoreCase)).ToList();
            foreach (var c in found)
            {
                var kind = Ui.Small(c.Kind);
                DockPanel.SetDock(kind, Dock.Right);
                var name = Ui.Text(c.Name);
                name.TextTrimming = TextTrimming.CharacterEllipsis;
                name.TextWrapping = TextWrapping.NoWrap;
                var item = new ListBoxItem { Tag = c, HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = new DockPanel { Children = { kind, name } } };
                item.MouseDoubleClick += (_, _) => { item.IsSelected = true; Accept(); };
                list.Items.Add(item);
            }
            info.Text = IsLink(text) && found.Count == 0 ? "Нажмите «Выбрать», чтобы открыть чат по ссылке."
                : $"Показано: {found.Count} из {all.Chats.Count}. Список от {all.Saved:dd.MM.yyyy HH:mm}.";
            if (found.Count == 1) list.SelectedIndex = 0;
        }

        void Folders()
        {
            var old = folders.SelectedItem as string ?? AllChats;
            folders.Items.Clear();
            folders.Items.Add(AllChats);
            foreach (var f in shell.Book.List?.Folders ?? []) folders.Items.Add(f.Title);
            folders.SelectedItem = folders.Items.Contains(old) ? old : AllChats;
        }

        void Load(bool again)
        {
            refresh.IsEnabled = false;
            info.Text = "Загружаю список из Telegram, это может занять несколько минут…";
            var started = lane.Run("Загружаю список чатов…", ct => links ? shell.ForwardEngine.Chats(again, ct) : shell.DedupEngine.Chats(again, ct), good =>
            {
                refresh.IsEnabled = true;
                Folders();
                Fill();
                if (!good) info.Text = "Список не загрузился: " + lane.LastLine;
            });
            if (started) return;
            refresh.IsEnabled = true;
            info.Text = "Сейчас программа занята, обновите список позже.";
        }

        box.TextChanged += (_, _) => Fill();
        folders.SelectionChanged += (_, _) => Fill();
        var top = new DockPanel { Margin = new(0, 0, 0, 10) };
        DockPanel.SetDock(folders, Dock.Right);
        top.Children.Add(folders);
        top.Children.Add(box);
        var hint = Ui.Small(links ? "Поиск по названию, либо @имя или ссылка t.me/имя" : "Поиск по названию").With(bottom: 4);
        var bottom = new DockPanel { Margin = new(0, 8, 0, 0) };
        DockPanel.SetDock(refresh, Dock.Right);
        refresh.Margin = new(8, 0, 0, 0);
        bottom.Children.Add(refresh);
        bottom.Children.Add(info);
        var body = new DockPanel();
        foreach (var (e, d) in ((FrameworkElement, Dock)[])[(hint, Dock.Top), (top, Dock.Top), (bottom, Dock.Bottom)]) { DockPanel.SetDock(e, d); body.Children.Add(e); }
        body.Children.Add(list);
        w = Ui.Dialog(owner, title, 620, 600, body, ok, Ui.Button("Отмена", () => w.Close()));
        Folders();
        Fill();
        w.Loaded += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
            if (shell.Book.List == null) Load(false);
        };
        return w;
    }
}

/// <summary>Чаты папки Telegram: какие и в каком порядке пересылать.</summary>
public static class FolderDialog
{
    /// <summary>true — выбор сохранён.</summary>
    public static bool Show(Window owner, Shell shell)
    {
        if (shell.Book.List is not { Folders.Count: > 0 })
        {
            Ui.Warn(owner, "Список папок пуст. Выберите «Один чат», нажмите «Выбрать…» и обновите список чатов.");
            return false;
        }
        var saved = false;
        Build(owner, shell, () => saved = true).ShowDialog();
        return saved;
    }

    public static Window Build(Window owner, Shell shell, Action done)
    {
        Window w = null!;
        var cfg = shell.Cfg.Forward;
        var chats = shell.Book.List!;
        var folders = new ComboBox();
        foreach (var f in chats.Folders) folders.Items.Add(f.Title);
        folders.SelectedItem = folders.Items.Contains(cfg.Folder) ? cfg.Folder : folders.Items[0];
        var list = new ListBox();
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        var info = Ui.Small("");
        Button ok = null!;
        string Folder() => (string)folders.SelectedItem;
        List<SavedChat> InFolder() => [.. chats.InFolder(Folder()).Where(c => c.Id != cfg.Target)];
        List<SavedChat> Queue() => [.. list.Items.Cast<ListBoxItem>().Where(i => ((CheckBox)i.Content).IsChecked == true).Select(i => (SavedChat)i.Tag)];

        void Count()
        {
            var n = Queue().Count;
            info.Text = $"Выбрано чатов: {n} из {list.Items.Count}. Пересылаются по очереди сверху вниз.";
            ok.IsEnabled = n > 0;
        }

        void Fill()
        {
            list.Items.Clear();
            var all = InFolder();
            var chosen = Folder() == cfg.Folder ? ChatList.Order(all, cfg.FolderChats) : all;
            foreach (var c in chosen.Concat(all.Except(chosen)))
            {
                var name = Ui.Text($"{c.Name}  ({c.Kind})");
                (name.TextTrimming, name.TextWrapping) = (TextTrimming.CharacterEllipsis, TextWrapping.NoWrap);
                var check = new CheckBox { Content = name, IsChecked = chosen.Contains(c), FontSize = 14 };
                check.Click += (_, _) => Count();
                list.Items.Add(new ListBoxItem { Tag = c, Content = check });
            }
            Count();
        }

        void Move(int by)
        {
            var i = list.SelectedIndex;
            if (i < 0 || i + by < 0 || i + by >= list.Items.Count) return;
            var item = list.Items[i];
            list.Items.RemoveAt(i);
            list.Items.Insert(i + by, item);
            list.SelectedIndex = i + by;
            list.ScrollIntoView(item);
        }

        void Check(bool on)
        {
            foreach (ListBoxItem i in list.Items) ((CheckBox)i.Content).IsChecked = on;
            Count();
        }

        void Remember()
        {
            var (queue, all) = (Queue(), InFolder());
            cfg.Folder = Folder();
            // Вся папка по порядку — пустой список: новые чаты папки тогда попадут в пересылку сами
            cfg.FolderChats = queue.SequenceEqual(all) ? [] : [.. queue.Select(c => c.Id)];
            shell.Save();
        }

        ok = Ui.Button("Готово", () => { Remember(); done(); w.Close(); }, true);
        folders.SelectionChanged += (_, _) => Fill();
        var side = Ui.Column(Ui.Button("▲ Выше", () => Move(-1)), Ui.Button("▼ Ниже", () => Move(1)), Ui.Button("Выбрать все", () => Check(true)).With(top: 14, bottom: 8), Ui.Button("Снять все", () => Check(false)));
        foreach (Button b in side.Children) { b.HorizontalAlignment = HorizontalAlignment.Stretch; b.Margin = new(10, b.Margin.Top, 0, 8); }
        var body = new DockPanel();
        foreach (var (e, d) in ((FrameworkElement, Dock)[])[(Ui.Field("Папка Telegram", folders, 130).With(bottom: 10), Dock.Top), (info.With(top: 8), Dock.Bottom), (side, Dock.Right)]) { DockPanel.SetDock(e, d); body.Children.Add(e); }
        body.Children.Add(list);
        w = Ui.Dialog(owner, "Какие чаты пересылать", 680, 580, body, ok, Ui.Button("Отмена", () => w.Close()));
        Fill();
        return w;
    }
}

/// <summary>Выбор одного из нескольких. Возвращает номер.</summary>
public static class ChoiceDialog
{
    public static int? Ask(Window owner, string title, string text, IReadOnlyList<string> names)
    {
        int? result = null;
        Window w = null!;
        var list = new ListBox { ItemsSource = names, SelectedIndex = 0, MaxHeight = 300 };
        var ok = Ui.Button("Дальше", () => { result = list.SelectedIndex; w.Close(); }, true);
        ok.IsDefault = true;
        w = Ui.Dialog(owner, title, 460, double.NaN, Ui.Column(Ui.Text(text).With(bottom: 8), list), ok, Ui.Button("Отмена", () => w.Close()));
        w.ShowDialog();
        return result;
    }
}

/// <summary>Что дослать из пропущенного.</summary>
public static class ResendDialog
{
    public static List<string>? Ask(Window owner, Dictionary<string, int[]> kinds)
    {
        List<string>? result = null;
        Build(owner, kinds, r => result = r).ShowDialog();
        return result;
    }

    public static Window Build(Window owner, Dictionary<string, int[]> kinds, Action<List<string>> done)
    {
        Window w = null!;
        var boxes = kinds.Select(k => new CheckBox
        {
            Tag = k.Key, FontSize = 14, IsChecked = k.Key == F.State.FailedKind,
            Content = $"{F.State.KindName(k.Key)}: {k.Value.Length}",
        }).ToList();
        var ok = Ui.Button("Дослать", () => { done([.. boxes.Where(b => b.IsChecked == true).Select(b => (string)b.Tag)]); w.Close(); }, true);
        void Update() => ok.IsEnabled = boxes.Any(b => b.IsChecked == true);
        foreach (var b in boxes) b.Click += (_, _) => Update();
        Update();
        return w = Ui.Dialog(owner, "Дослать пропущенные", 460, double.NaN,
            Ui.Column([Ui.Text("Эти сообщения пропустил фильтр типов, программа сочла дублями или не принял Telegram. Отмеченные придут в конец получателя, после уже пересланных.").With(bottom: 8), .. boxes]),
            ok, Ui.Button("Отмена", () => w.Close()));
    }
}

/// <summary>Вопрос перед удалением: сколько, и несколько случайных пар, чтобы сравнить своими глазами.</summary>
public static class QuestionDialog
{
    public static bool Ask(Window owner, D.Question q)
    {
        var yes = false;
        Build(owner, q, () => yes = true).ShowDialog();
        return yes;
    }

    public static Window Build(Window owner, D.Question q, Action yes)
    {
        Window w = null!;
        var ok = Ui.Button(q.Yes, () => { yes(); w.Close(); }, !q.Alarm);
        var no = Ui.Button("Отмена", () => w.Close());
        no.IsDefault = true;   // Enter ничего не удаляет
        var body = Ui.Column(Ui.Text(q.Text, 15));
        if (q.Pairs.Count > 0)
        {
            body.Children.Add(Ui.Text("Откройте несколько пар и сравните, что это одно и то же:", 14, true).With(top: 14, bottom: 4));
            foreach (var (keep, delete) in q.Pairs)
                body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new(0, 3, 0, 3), Children = { Link("оставить", keep), Link("удалить", delete) } });
        }
        if (q.Alarm)
        {
            var sure = new CheckBox { Content = "Да, пары проверены", FontSize = 14, Margin = new(0, 14, 0, 0) };
            ok.IsEnabled = false;
            sure.Click += (_, _) => ok.IsEnabled = sure.IsChecked == true;
            body.Children.Add(sure);
        }
        w = Ui.Dialog(owner, q.Title, 560, double.NaN, body, ok, no);
        w.Loaded += (_, _) => no.Focus();
        return w;
    }

    private static StackPanel Link(string word, string url)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Width = 250, Children = { Ui.Small(word + " ") } };
        p.Children.Add(url.StartsWith("https://") ? Ui.Link(url[(url.IndexOf("t.me/") + 5)..], url) : Ui.Small("ссылки нет"));
        return p;
    }
}

/// <summary>Текст, который можно выделить и скопировать.</summary>
public static class TextDialog
{
    public static Window Build(Window owner, string title, string text)
    {
        Window w = null!;
        var box = new TextBox { Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, FontSize = 14, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top };
        var ok = Ui.Button("Закрыть", () => w.Close(), true);
        ok.IsDefault = true;
        return w = Ui.Dialog(owner, title, 520, 600, box, ok);
    }
}

/// <summary>Наблюдение: только записывать или сразу удалять.</summary>
public static class WatchDialog
{
    public static bool? Ask(Window owner, D.Settings cfg, string? trash)
    {
        bool? result = null;
        Build(owner, cfg, trash, d => result = d).ShowDialog();
        return result;
    }

    public static Window Build(Window owner, D.Settings cfg, string? trash, Action<bool> done)
    {
        Window w = null!;
        var can = cfg.Keep == D.Keep.Earliest;   // наблюдение видит только новые сообщения, а удалять пришлось бы старые
        var only = new RadioButton { Content = "Только записывать найденное", IsChecked = !cfg.WatchDelete || !can, FontSize = 14 };
        var delete = new RadioButton { Content = "Сразу удалять новые дубли", IsChecked = cfg.WatchDelete && can, IsEnabled = can, FontSize = 14 };
        var ok = Ui.Button("Начать", () => { done(delete.IsChecked == true); w.Close(); }, true);
        return w = Ui.Dialog(owner, "Наблюдение за новыми сообщениями", 540, double.NaN, Ui.Column(
            Ui.Text($"Программа будет каждые {cfg.WatchEvery:0.#} с проверять новые сообщения, пока вы не нажмёте «Стоп». Окно можно закрыть, она останется в трее.").With(bottom: 10),
            only, Ui.Small("Группа не меняется. Начните с этого и посмотрите журнал.").With(left: 28, bottom: 8),
            delete, Ui.Small(!can ? $"Недоступно: в настройках выбрано оставлять {cfg.KeepName}, а наблюдение удаляет новые сообщения." : trash != null ? $"Копии останутся в канале «{trash}»." : "Корзина выключена, вернуть удалённое будет нельзя.").With(left: 28)), ok, Ui.Button("Отмена", () => w.Close()));
    }
}
