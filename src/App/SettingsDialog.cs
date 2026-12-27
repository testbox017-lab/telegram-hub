using System.Globalization;

namespace Hub.App;

/// <summary>Настройки: слева разделы, справа страница. Меняется копия, в дело она идёт только по «Сохранить».
/// Страницы вкладки, которая сейчас работает, менять нельзя.</summary>
public static class SettingsDialog
{
    /// <summary>Разделы по порядку: чьи, название.</summary>
    public static readonly (Topic Topic, string Name)[] Pages =
    [
        (Topic.Common, "Вид и обновление"), (Topic.Common, "Аккаунт"), (Topic.Common, "Запуск"),
        (Topic.Forward, "Порции и паузы"), (Topic.Forward, "Фильтр"), (Topic.Forward, "Копирование"), (Topic.Forward, "Ещё получатели"), (Topic.Forward, "Уведомления"),
        (Topic.Dedup, "Что искать"), (Topic.Dedup, "Что не удалять"), (Topic.Dedup, "Корзина"), (Topic.Dedup, "Точность и скорость"),
    ];

    public static void Show(Window owner, Shell shell) => Build(owner, shell, Autorun.Task(Topic.Forward), Autorun.Task(Topic.Dedup)).Window.ShowDialog();

    private static TextBox Box(string value, double width = double.NaN) =>
        new() { Text = value, Width = width, HorizontalAlignment = double.IsNaN(width) ? HorizontalAlignment.Stretch : HorizontalAlignment.Left };
    private static TextBox Lines(string value) => new() { Text = value, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 64, MaxHeight = 120, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top };
    private static CheckBox Check(string text, bool on, string? note = null)
    {
        var body = Ui.Column(Ui.Text(text));
        if (note != null) body.Children.Add(Ui.Small(note));
        return new CheckBox { Content = body, IsChecked = on, Margin = new(0, 3, 0, 3) };
    }

    private static string Num(double v) => v.ToString("0.##", CultureInfo.CurrentCulture);
    private static double Read(TextBox b, string name, double min, double max) =>
        double.TryParse(b.Text.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v >= min && v <= max
            ? v : throw new FormatException($"«{name}»: нужно число от {Num(min)} до {Num(max)}.");
    private static DateOnly? ReadDate(TextBox b, string name) =>
        F.Filter.TryDate(b.Text, out var d) ? d : throw new FormatException($"«{name}»: нужна дата вида 31.12.2026 или пустое поле.");

    private static RadioButton Radio(string group, string text, bool on, string? note = null)
    {
        var body = Ui.Column(Ui.Text(text));
        if (note != null) body.Children.Add(Ui.Small(note));
        return new RadioButton { Content = body, IsChecked = on, GroupName = group, Margin = new(0, 3, 0, 3) };
    }

    /// <summary>Галочки типов сообщений. Возвращает панель и чтение выбора.</summary>
    private static (Panel Panel, Func<HashSet<string>> Read) Types(HashSet<string> now)
    {
        var p = new WrapPanel();
        foreach (var (code, name) in F.MsgTypes.All)
            p.Children.Add(new CheckBox { Content = name, Tag = code, IsChecked = now.Count == 0 || now.Contains(code), MinWidth = 205, FontSize = 14 });
        return (p, () =>
        {
            var t = p.Children.Cast<CheckBox>().Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToHashSet();
            return t.Count > 0 ? t : throw new FormatException("Отметьте хотя бы один тип сообщений.");
        });
    }

    /// <param name="forwardPlan">расписание пересылки словами; null — его нет</param>
    /// <param name="dedupPlan">то же для проверки дублей</param>
    /// <returns>Окно и список разделов (его выбирают в снимках)</returns>
    public static (Window Window, ListBox Pages) Build(Window owner, Shell shell, string? forwardPlan, string? dedupPlan)
    {
        Window w = null!;
        var (common, f, d) = (shell.Cfg, shell.Cfg.Forward.Clone(), shell.Cfg.Dedup.Clone());
        var (forwardFree, dedupFree) = (!shell.Forward.Busy, !shell.Dedup.Busy);

        // Пересылка
        var size = Box($"{f.BatchSize}", 90);
        var pause = Box(Num(f.BatchPause), 90);
        var chatPause = Box(Num(f.ChatPause), 90);
        var read = Check("Отмечать пересланное прочитанным", f.MarkRead);
        var dups = Check("Не присылать одинаковые фото, видео и файлы", f.SkipDuplicates, "Сверяется с тем, что уже есть в получателе, и со списком из «Дубликатов». Повтор с новой подписью и альбом, где есть новое, придут целиком.");
        var replies = Check("Сохранять ответы", f.KeepReplies, "Ответ на сообщение останется ответом и в получателе. Отправка идёт медленнее.");
        var portions = Ui.Column(Ui.Field("Сообщений в порции (10–100)", size), Ui.Field("Пауза между порциями, секунд", pause), Ui.Field("Пауза между чатами папки, секунд", chatPause),
            Ui.Small("Чем больше пауза, тем реже Telegram просит подождать.").With(bottom: 10), read, dups, replies);

        // Фильтр
        var (types, readTypes) = Types(f.Types);
        var from = Box(f.DateFrom?.ToString("dd.MM.yyyy") ?? "", 130);
        var to = Box(f.DateTo?.ToString("dd.MM.yyyy") ?? "", 130);
        var include = Box(string.Join(", ", f.Include));
        var exclude = Box(string.Join(", ", f.Exclude));
        var filter = Ui.Column(Ui.Head("Какие сообщения пересылать").With(bottom: 4), types, Ui.Small("Пропущенное из-за типа можно дослать потом."),
            Ui.Head("Даты"), Ui.Field("С какого дня", from), Ui.Field("По какой день", to),
            Ui.Head("Слова через запятую"), Ui.Field("Только с этими словами", include), Ui.Field("Кроме сообщений со словами", exclude));

        // Копирование
        var copy = Check("Копировать без пометки «Переслано из…»", f.Copy, "Сообщения придут от вашего имени. Правки ниже работают только при копировании.");
        var noText = Check("Убирать весь текст", f.Rules.RemoveText);
        var noLinks = Check("Убирать ссылки", f.Rules.RemoveLinks);
        var noNames = Check("Убирать @упоминания", f.Rules.RemoveMentions);
        var replace = Lines(string.Join("\n", f.Rules.Replace.Select(r => $"{r.Old} => {r.New}")));
        var append = Lines(f.Rules.Append);
        var rules = Ui.Column(noText, noLinks, noNames, Ui.Text("Замены, по одной в строке: старое => новое").With(top: 8, bottom: 4), replace, Ui.Text("Подпись в конце сообщения").With(top: 10, bottom: 4), append);
        void Dim() => rules.IsEnabled = copy.IsChecked == true;
        copy.Click += (_, _) => Dim();
        Dim();

        // Дополнительные получатели
        var routes = new ListBox { MinHeight = 140 };
        void FillRoutes()
        {
            routes.Items.Clear();
            foreach (var r in f.Routes) routes.Items.Add(new ListBoxItem { Tag = r, Content = Ui.Column(Ui.Text(r.Title == "" ? $"{r.Chat}" : r.Title), Ui.Small(f.RouteFilter(r) with { From = null, To = null } is var rule ? rule.Describe() : "")) });
        }
        F.Route? Selected() => (routes.SelectedItem as ListBoxItem)?.Tag as F.Route;
        void Edit() { if (Selected() is { } r && EditRoute(w, r)) FillRoutes(); }
        void Add()
        {
            if (ChatPicker.Pick(w, shell, shell.Forward, "Ещё один получатель") is not { } c) return;
            shell.Forward.Run("Открываю чат…", async ct =>
            {
                var chat = await c.Open(shell.ForwardEngine, ct);
                w.Dispatcher.Invoke(() =>
                {
                    if (chat == null) Ui.Warn(w, "Чат не открылся.");
                    else if (chat.Id == f.Target || f.Routes.Any(r => r.Chat == chat.Id)) Ui.Warn(w, "Этот получатель уже есть.");
                    else if (new F.Route { Chat = chat.Id, Title = chat.Title } is var r && EditRoute(w, r)) { f.Routes.Add(r); FillRoutes(); }
                });
            });
        }
        FillRoutes();
        var routesPage = Ui.Column(Ui.Text("Каждое сообщение источника уйдёт и сюда, если подходит под правило. У каждого получателя свой прогресс.").With(bottom: 8), routes,
            Ui.Row(Ui.Button("Добавить…", Add), Ui.Button("Правило…", Edit), Ui.Button("Убрать", () => { if (Selected() is { } r) { f.Routes.Remove(r); FillRoutes(); } })).With(top: 10));

        // Что искать
        var kinds = new WrapPanel();
        foreach (var k in D.Kinds.All) kinds.Children.Add(new CheckBox { Content = k.Title(), Tag = k, IsChecked = d.Types.Contains(k), MinWidth = 160, FontSize = 14 });
        var exact = Radio("compare", "По ID файла", !d.Loose, "Точно и быстро: тот же файл, пересланный или отправленный снова из Telegram.");
        var loose = Radio("compare", "Ещё и по размеру", d.Loose, "Найдёт и видео и фото, загруженные заново. Видео сравниваются по размеру, длительности и превью; фото только если совпали размер, разрешение и превью. Голосовые, музыка, стикеры и документы всегда сравниваются по ID файла.");
        var keep = new ComboBox { Width = 260, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var k in Enum.GetValues<D.Keep>()) keep.Items.Add(D.Settings.Name(k));
        keep.SelectedIndex = (int)d.Keep;
        var find = Ui.Column(Ui.Head("Какие сообщения сравнивать").With(bottom: 4), kinds, Ui.Head("Как сравнивать"), exact, loose, Ui.Head("Какую копию оставлять"), keep);

        // Что не удалять
        var caption = Check("Дубли со своей подписью", d.CaptionCheck, "Попадут в отчёт без отметки, чтобы не потерять текст.");
        var pinned = Check("Закреплённые", d.ProtectPinned);
        var replied = Check("Сообщения, на которые ответили", d.ProtectReplied);
        var reactions = Check("Сообщения с реакциями", d.ProtectReactions);
        var authors = Box(string.Join(", ", d.ProtectAuthors), double.NaN);
        authors.HorizontalAlignment = HorizontalAlignment.Stretch;
        var (max, share) = (Box($"{d.MaxDelete}"), Box(Num(d.MaxDupShare)));
        var protect = Ui.Column(Ui.Head("Никогда не удалять").With(bottom: 4), caption, pinned, replied, reactions, Ui.Field("Сообщения этих авторов", authors, 220), Ui.Small("@имена или номера через запятую."),
            Ui.Head("Стоп-кран"), Ui.Small("Если дублей подозрительно много, программа спросит второй раз, а без вас удалять не станет. Наблюдение считает удалённое за сутки. 0 выключает.").With(bottom: 6),
            Ui.Field("Больше стольких за раз", max), Ui.Field("Больше такой доли группы, %", share));

        // Корзина
        var trashNow = Ui.Text("", 15, true);
        void Trash() => trashNow.Text = d.Trash == 0 ? "Выключена: удалённое не вернуть" : $"Канал «{shell.Book.List?.ById(d.Trash)?.Name ?? $"{d.Trash}"}»";
        Trash();
        var create = Ui.Button("Создать канал", () =>
        {
            if (!Ui.Ask(w, "Создать в вашем аккаунте закрытый канал «Корзина дублей»?")) return;
            shell.Dedup.Run("Создаю канал…", ct => shell.DedupEngine.CreateTrash(ct), ok => { if (ok) { d.Trash = shell.Cfg.Dedup.Trash; Trash(); } else Ui.Warn(w, shell.Dedup.LastLine); });
        });
        var trash = Ui.Column(Ui.Text("Перед удалением сообщение пересылается в ваш закрытый канал. Если пересылка не удалась, оно не удаляется.").With(bottom: 12), trashNow.With(bottom: 12),
            Ui.Row(create, Ui.Button("Выбрать канал…", () =>
            {
                if (ChatPicker.Pick(w, shell, shell.Dedup, "Канал для удалённого") is not { Chat: { } c }) return;
                if (c.Id == d.Chat) { Ui.Warn(w, "Это та же группа, где ищутся дубли."); return; }
                d.Trash = c.Id;
                Trash();
            }), Ui.Button("Выключить", () => { d.Trash = 0; Trash(); })));

        // Прочее
        var (photo, video, similar) = (Box($"{d.PhotoHashDist}"), Box($"{d.VideoHashDist}"), Box($"{d.PhotoSimilarDist}"));
        var (groups, textMin) = (Box($"{d.MaxGroups}"), Box($"{d.TextMinLen}"));
        var premark = Check("Сразу отмечать похожие фото, кроме одного", d.SimilarPremark, "Удалятся, только если вы посмотрели их и сохранили отметки.");
        var (history, deletePause, recheck, every) = (Box(Num(d.HistoryWait)), Box(Num(d.DeleteWait)), Box(Num(d.RecheckHours)), Box(Num(d.WatchEvery)));
        var precision = Ui.Column(Ui.Head("Точность").With(bottom: 4), Ui.Small("Насколько превью могут отличаться. Меньше число, строже сравнение.").With(bottom: 4),
            Ui.Field("Одинаковые фото (0–10)", photo), Ui.Field("Одинаковые видео (0–20)", video), Ui.Field("Похожие фото (0–7)", similar), premark,
            Ui.Field("Тексты не короче, знаков", textMin), Ui.Field("Групп в окне просмотра", groups),
            Ui.Head("Скорость"), Ui.Field("Пауза между запросами, с", history), Ui.Field("Пауза между удалениями, с", deletePause), Ui.Field("Не перепроверять, часов", recheck), Ui.Field("Наблюдение: раз в, с", every));

        // Запуск пересылки
        var single = new RadioButton { Content = "Выбранный источник", IsChecked = !f.AutoFolder, FontSize = 14, GroupName = "auto" };
        var folder = new RadioButton { Content = "Чаты папки" + (f.Folder == "" ? " (сначала выберите их в главном окне)" : $" «{f.Folder}»"), IsChecked = f.AutoFolder, IsEnabled = f.Folder != "", FontSize = 14, GroupName = "auto" };
        var live = Check("Остаться в живом режиме", f.AutoLive, "Программа работает в трее и пересылает новое, пока вы её не закроете.");
        var interval = Box(Num(f.LiveInterval), 90);
        var liveAwake = Check("Не давать компьютеру заснуть в живом режиме", f.LiveAwake, "Без этого компьютер засыпает как обычно, а новое перешлётся, когда он проснётся.");
        var plan = new ComboBox { Width = 330, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var t in (string[])[forwardPlan == null ? "Не запускать" : $"Оставить: {forwardPlan}", "Каждый день в указанное время", "Раз в несколько часов", .. forwardPlan != null ? ["Убрать из расписания"] : (string[])[]])
            plan.Items.Add(t);
        plan.SelectedIndex = 0;
        var when = Box("09:00", 90);
        var whenRow = Ui.Field("Время", when);
        void Plan()
        {
            whenRow.Visibility = plan.SelectedIndex is 1 or 2 ? Visibility.Visible : Visibility.Collapsed;
            ((TextBlock)whenRow.Children[0]).Text = plan.SelectedIndex == 2 ? "Каждые сколько часов (1–23)" : "Время (ЧЧ:ММ)";
            when.Text = plan.SelectedIndex == 2 ? "3" : "09:00";
        }
        plan.SelectionChanged += (_, _) => Plan();
        Plan();
        var forwardLogon = Check("Начинать пересылку при входе в Windows", f.AtLogon);
        var forwardStart = Ui.Column(Ui.Text("Пересылка", 15, true).With(bottom: 6), Ui.Text("По расписанию").With(bottom: 4), plan, whenRow, forwardLogon.With(top: 8),
            Ui.Text("Что пересылать при таком запуске").With(top: 10, bottom: 2), single, folder, live, Ui.Field("Проверять новое каждые, секунд", interval), liveAwake);

        // Запуск проверки дублей
        var daily = Check("Искать дубли каждый день", dedupPlan != null);
        var at = Box(d.AutoAt, 90);
        var autoDelete = Check("И сразу удалять найденное", d.AutoDelete, "Стоп-кран действует: слишком много дублей без вас не удалится.");
        var notifyDedup = Check("Писать итог в «Избранное»", d.AutoNotify);
        var logon = Check("Наблюдать за новыми сообщениями с входа в Windows", d.WatchAtLogon, "Программа работает в трее.");
        var watchDelete = Check("При таком наблюдении сразу удалять новые дубли", d.WatchDelete, "Работает, только если оставляется самая ранняя копия.");
        var remote = Check("Слушать команды из «Избранного» во время наблюдения", d.RemoteCommands, "Напишите себе «помощь», чтобы увидеть список.");
        var dedupStart = Ui.Column(Ui.Text("Дубликаты", 15, true).With(bottom: 4), daily, Ui.Field("Время (ЧЧ:ММ)", at), autoDelete, notifyDedup, logon.With(top: 10), watchDelete, remote);
        if (d.LookFirst) dedupStart.Children.Insert(1, Ui.Text("Первая проверка в этой программе ничего не удалит, даже если удаление включено: сначала посмотрите найденное.", 13, brush: "SystemFillColorCautionBrush").With(bottom: 6));
        (forwardStart.IsEnabled, dedupStart.IsEnabled) = (forwardFree, dedupFree);
        var start = Ui.Column(Ui.Card(forwardStart).With(bottom: 12), Ui.Card(dedupStart));

        // Вид и обновление
        var font = Box(Num(common.LogFontSize), 90);
        var autoUpdate = Check("Обновлять программу автоматически", common.AutoUpdate, "Новая версия ставится, когда обе вкладки свободны. Живой режим и наблюдение после обновления продолжатся сами.");
        var checkedInfo = Ui.Text("");
        Button check = null!;
        check = Ui.Button("Проверить сейчас", async () =>
        {
            check.IsEnabled = false;
            checkedInfo.Text = "Проверяю…";
            await shell.CheckUpdate(text => checkedInfo.Text = text);
            if (shell.NewVersion != null && shell.UpdateWanted) checkedInfo.Text += "\nПока открыты настройки, она не установится.";
            check.IsEnabled = true;
        });
        var icons = TrayArt.Styles.Select(s =>
        {
            var r = Radio("tray", s.Name, common.TrayStyle == s.Style, s.Note);
            ((Panel)r.Content).Children.Add(new TraySamples(s.Style));
            r.Tag = s.Style;
            return r;
        }).ToList();
        var update = Ui.Column(Ui.Field("Размер шрифта журнала (10–30)", font),
            Ui.Head("Значок в трее"), Ui.Small("Образцы слева направо: " + string.Join(", ", TrayArt.Samples.Select(s => s.Name)) + ".").With(bottom: 4), Ui.Column(icons),
            Ui.Head("Обновление"), Ui.Text($"Установлена версия {Program.Version}.").With(bottom: 8), autoUpdate, Ui.Row(check).With(top: 10), checkedInfo.With(top: 2));

        // Аккаунт
        Button Leave(string text, Action then) => Ui.Button(text, () =>
        {
            if (shell.Common.Busy) { Ui.Warn(w, "Сначала остановите работу в обеих вкладках."); return; }
            then();
        });
        string Old(string what, string path) => path == "" ? "" : $"{what}: {path}\n";
        var links = Old("Прежняя пересылка", f.OldFolder) + Old("Прежние дубликаты", d.OldFolder) + Old("Пересылка на Python", f.PythonFolder) + Old("Дубликаты на Python", d.PythonFolder);
        var account = Ui.Column(Ui.Text("Вход в Telegram хранится рядом с программой, в файле telegram.session. Он даёт полный доступ к аккаунту: никому не передавайте этот файл.").With(bottom: 12),
            Ui.Row(Leave("Войти заново…", () =>
            {
                if (!Ui.Ask(w, "Забыть текущий вход и войти заново? Понадобится код из Telegram.\n\nПрежний вход останется в списке устройств Telegram, его можно завершить там.")) return;
                w.Close();
                shell.LoginAgain();
            })),
            Ui.Head("Прежние программы"),
            Ui.Text(links == "" ? "Ничего не перенесено." : "Перед пересылкой забираю их прогресс, если он ушёл дальше. Пока они открыты, здесь ничего не пересылается и не удаляется, чтобы не было повторов и не пропали обе копии."),
            Ui.Small(links.TrimEnd()).With(top: 6, bottom: 8),
            Ui.Row(Leave("Перенести из прежних программ…", () =>
            {
                if (!shell.Setup()) return;
                w.Close();
                shell.Connect();
            })));

        // Планировщик меняем, только когда всё введено верно
        var schedule = new List<Func<(bool Ok, string Text)>>();

        // Уведомления
        var notify = Check("Писать в Telegram, когда пересылка закончилась или остановилась", f.Notify);
        var notifyTo = Box(f.NotifyTo);
        var token = new PasswordBox { Password = f.BotToken };
        var note = Ui.Column(notify, Ui.Field("Кому", notifyTo, 160), Ui.Small("me — в «Избранное», либо @имя или id чата.").With(bottom: 10), Ui.Field("Токен бота", token, 160),
            Ui.Small("Не обязателен. С токеном сообщение пришлёт ваш бот, и оно будет со звуком: от самого себя Telegram присылает молча. Сначала напишите боту /start. Токен хранится зашифрованным.").With(bottom: 10),
            Ui.Button("Сохранить и проверить", () =>
            {
                if (!Save()) return;
                w.Close();
                shell.Forward.Run("Отправляю уведомление…", async ct => { if (await shell.ForwardEngine.Notify("Проверка уведомлений: всё работает.", ct, true)) shell.Forward.Say("Уведомление отправлено."); });
            }).With(top: 4));
        ((Button)note.Children[^1]).HorizontalAlignment = HorizontalAlignment.Left;

        bool Save()
        {
            schedule.Clear();
            try
            {
                // Пока окно было открыто, вкладку могло занять расписание
                if (forwardFree && shell.Forward.Busy || dedupFree && shell.Dedup.Busy) { Ui.Warn(w, "Вкладка начала работать. Дождитесь конца или нажмите в ней «Стоп», потом сохраните."); return false; }
                var size = Read(font, "Размер шрифта журнала", 10, 30);
                if (forwardFree) SaveForward();
                if (dedupFree && !SaveDedup()) return false;
                foreach (var change in schedule)
                    if (change() is (false, var why)) throw new IOException("Планировщик Windows не принял задачу: " + why);
                (common.LogFontSize, common.AutoUpdate) = (size, autoUpdate.IsChecked == true);
                common.TrayStyle = icons.First(r => r.IsChecked == true).Tag is TrayStyle style ? style : default;
                shell.Apply(forwardFree ? f : null, dedupFree ? d : null);
                Autorun.AtLogon = shell.Cfg.Forward.AtLogon || shell.Cfg.Dedup.WatchAtLogon;
                return true;
            }
            catch (Exception e) when (e is FormatException or SaveException or IOException or UnauthorizedAccessException) { Ui.Warn(w, e.Message); return false; }
        }

        void SaveForward()
        {
            f.BatchSize = (int)Read(size, "Сообщений в порции", 10, 100);
            f.BatchPause = Read(pause, "Пауза между порциями", 0, 86400);
            f.ChatPause = Read(chatPause, "Пауза между чатами папки", 0, 86400);
            (f.MarkRead, f.SkipDuplicates, f.KeepReplies) = (read.IsChecked == true, dups.IsChecked == true, replies.IsChecked == true);
            f.Types = readTypes();
            (f.DateFrom, f.DateTo) = (ReadDate(from, "С какого дня"), ReadDate(to, "По какой день"));
            if (f.DateFrom > f.DateTo) throw new FormatException("Начальная дата позже конечной.");
            (f.Include, f.Exclude) = (F.Filter.Words(include.Text), F.Filter.Words(exclude.Text));
            var bad = replace.Text.Split('\n').FirstOrDefault(l => l.Trim() != "" && F.ReplaceRule.Parse(l).Count == 0);
            if (bad != null) throw new FormatException($"Не понял замену «{bad.Trim()}». Нужно: старое => новое");
            f.Copy = copy.IsChecked == true;
            f.Rules = new() { RemoveText = noText.IsChecked == true, RemoveLinks = noLinks.IsChecked == true, RemoveMentions = noNames.IsChecked == true, Replace = F.ReplaceRule.Parse(replace.Text.Replace("\r", "")), Append = append.Text.Replace("\r", "").Trim() };
            (f.Notify, f.NotifyTo, f.BotToken) = (notify.IsChecked == true, notifyTo.Text.Trim() is "" ? "me" : notifyTo.Text.Trim(), token.Password.Trim());
            f.LiveAwake = liveAwake.IsChecked == true;
            (f.AutoFolder, f.AutoLive, f.LiveInterval, f.AtLogon) = (folder.IsChecked == true, live.IsChecked == true, Read(interval, "Проверять новое каждые", 10, 86400), forwardLogon.IsChecked == true);
            switch (plan.SelectedIndex)
            {
                case 1:
                    if (!TimeOnly.TryParseExact(when.Text.Trim(), ["HH:mm", "H:mm"], out var time)) throw new FormatException("Время нужно в виде 09:00.");
                    schedule.Add(() => Autorun.Daily(Topic.Forward, time));
                    break;
                case 2:
                    var hours = (int)Read(when, "Каждые сколько часов", 1, 23);
                    schedule.Add(() => Autorun.Hourly(Topic.Forward, hours));
                    break;
                case 3: schedule.Add(() => Autorun.RemoveTask(Topic.Forward)); break;
            }
        }

        bool SaveDedup()
        {
            d.Types = [.. kinds.Children.Cast<CheckBox>().Where(c => c.IsChecked == true).Select(c => (D.Kind)c.Tag)];
            if (d.Types.Count == 0) throw new FormatException("Отметьте хотя бы один тип сообщений.");
            (d.Loose, d.Keep) = (loose.IsChecked == true, (D.Keep)keep.SelectedIndex);
            (d.CaptionCheck, d.ProtectPinned, d.ProtectReplied, d.ProtectReactions) = (caption.IsChecked == true, pinned.IsChecked == true, replied.IsChecked == true, reactions.IsChecked == true);
            d.ProtectAuthors = [.. authors.Text.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)];
            (d.MaxDelete, d.MaxDupShare) = ((int)Read(max, "Больше стольких за раз", 0, 1_000_000), Read(share, "Больше такой доли группы", 0, 100));
            (d.PhotoHashDist, d.VideoHashDist, d.PhotoSimilarDist) = ((int)Read(photo, "Одинаковые фото", 0, 10), (int)Read(video, "Одинаковые видео", 0, 20), (int)Read(similar, "Похожие фото", 0, 7));
            (d.MaxGroups, d.TextMinLen, d.SimilarPremark) = ((int)Read(groups, "Групп в окне просмотра", 1, 5000), (int)Read(textMin, "Тексты не короче", 1, 4096), premark.IsChecked == true);
            (d.HistoryWait, d.DeleteWait) = (Read(history, "Пауза между запросами", 0, 60), Read(deletePause, "Пауза между удалениями", 0, 60));
            (d.RecheckHours, d.WatchEvery) = (Read(recheck, "Не перепроверять", 0, 8760), Read(every, "Наблюдение: раз в", 5, 86400));
            (d.AutoDelete, d.AutoNotify, d.WatchDelete, d.RemoteCommands, d.WatchAtLogon) = (autoDelete.IsChecked == true, notifyDedup.IsChecked == true, watchDelete.IsChecked == true, remote.IsChecked == true, logon.IsChecked == true);
            if (!TimeOnly.TryParseExact(at.Text.Trim(), ["HH:mm", "H:mm"], out var time)) throw new FormatException("Время нужно в виде 14:00.");
            var moved = d.AutoAt != time.ToString("HH:mm");
            d.AutoAt = time.ToString("HH:mm");
            // Спрашиваем, только когда удаление без вопросов включается сейчас
            bool Alone(D.Settings s, bool daily) => s.AutoDelete && daily || s.WatchDelete && s.WatchAtLogon;
            if (Alone(d, daily.IsChecked == true) && !Alone(shell.Cfg.Dedup, dedupPlan != null)
                && !Ui.Ask(w, "Программа будет сама удалять дубли без вопросов" + (d.Trash == 0 ? ", а корзина выключена, вернуть удалённое будет нельзя" : "") + ". Включить?")) return false;
            if (daily.IsChecked == true) { if (moved || dedupPlan == null) schedule.Add(() => Autorun.Daily(Topic.Dedup, time)); }
            else if (dedupPlan != null) schedule.Add(() => Autorun.RemoveTask(Topic.Dedup));
            return true;
        }

        UIElement[] bodies = [update, account, start, portions, filter, Ui.Column(copy, rules), routesPage, note, find, protect, trash, precision];
        var list = new ListBox { Width = 200, Margin = new(0, 0, 18, 0) };
        var page = new Border();
        foreach (var (group, items) in Pages.Zip(bodies).GroupBy(p => p.First.Topic).Select(g => (g.Key, g.ToList())))
        {
            // Название раздела: цветом и жирным, страницы под ним с отступом
            list.Items.Add(new ListBoxItem { Content = Ui.Text(group.Title(), 15, true, "AccentTextFillColorPrimaryBrush"), IsEnabled = false, Focusable = false, Margin = new(0, list.Items.Count == 0 ? 0 : 10, 0, 0) });
            var free = group switch { Topic.Forward => forwardFree, Topic.Dedup => dedupFree, _ => true };
            foreach (var ((_, name), body) in items)
            {
                body.IsEnabled &= free;
                var column = Ui.Column(Ui.Text(name, 18, true).With(bottom: 12));
                if (!free) column.Children.Add(Ui.Text("Вкладка сейчас работает. Чтобы изменить эти настройки, нажмите в ней «Стоп».", 13, brush: "SystemFillColorCautionBrush").With(bottom: 10));
                column.Children.Add(body);
                list.Items.Add(new ListBoxItem { Content = Ui.Text(name).With(left: 12), Tag = Ui.Scroll(new Border { Child = column, Padding = new(2, 2, 0, 8) }) });
            }
        }
        list.SelectionChanged += (_, _) => page.Child = (list.SelectedItem as ListBoxItem)?.Tag as UIElement;
        list.SelectedIndex = 1;
        var content = new DockPanel();
        DockPanel.SetDock(list, Dock.Left);
        content.Children.Add(list);
        content.Children.Add(page);
        w = Ui.Dialog(owner, "Настройки", 900, 700, content, Ui.Button("Сохранить", () => { if (Save()) w.Close(); }, true), Ui.Button("Отмена", () => w.Close()));
        return (w, list);
    }

    /// <summary>Правило дополнительного получателя. true — «OK».</summary>
    private static bool EditRoute(Window owner, F.Route r)
    {
        var saved = false;
        BuildRoute(owner, r, () => saved = true).ShowDialog();
        return saved;
    }

    public static Window BuildRoute(Window owner, F.Route r, Action done)
    {
        Window w = null!;
        var (types, read) = Types(r.Types);
        var include = Box(string.Join(", ", r.Include));
        var exclude = Box(string.Join(", ", r.Exclude));
        var ok = Ui.Button("OK", () =>
        {
            try { r.Types = read(); }
            catch (FormatException e) { Ui.Warn(w, e.Message); return; }
            (r.Include, r.Exclude) = (F.Filter.Words(include.Text), F.Filter.Words(exclude.Text));
            done();
            w.Close();
        }, true);
        return w = Ui.Dialog(owner, $"Что отправлять в «{r.Title}»", 680, double.NaN, Ui.Column(types, Ui.Head("Слова через запятую"), Ui.Field("Только с этими словами", include), Ui.Field("Кроме сообщений со словами", exclude)),
            ok, Ui.Button("Отмена", () => w.Close()));
    }
}
