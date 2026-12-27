// Снимки всех окон с выдуманными данными: Shots.exe папка. Telegram не нужен.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Hub.App;

internal static class Shots
{
    [STAThread]
    private static void Main(string[] args)
    {
        var dir = args[0];
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "task.xml"), Schedule.Daily(new(14, 0), Path.Combine(AppContext.BaseDirectory, "Папка & имя.exe"), Autorun.Args(Topic.Dedup), true, DateTime.Now), System.Text.Encoding.Unicode);
        File.WriteAllText(Path.Combine(dir, "task-hourly.xml"), Schedule.Hourly(3, Path.Combine(AppContext.BaseDirectory, "Папка & имя.exe"), Autorun.Args(Topic.Forward), DateTime.Now), System.Text.Encoding.Unicode);
        var app = Program.NewApp();
        app.DispatcherUnhandledException += (_, e) => { e.Handled = true; File.AppendAllText(Path.Combine(dir, "error.txt"), e.Exception + "\n"); };
        app.Startup += async (_, _) =>
        {
            try { foreach (var dark in new[] { false, true }) { app.ThemeMode = dark ? ThemeMode.Dark : ThemeMode.Light; await All(dir, dark ? "dark-" : ""); } }
            catch (Exception e) { File.AppendAllText(Path.Combine(dir, "error.txt"), e + "\n"); }
            app.Shutdown();
        };
        app.Run();
    }

    private static async Task All(string dir, string prefix)
    {
        var data = Directory.CreateTempSubdirectory("shots").FullName;
        string[] names = ["Новости города", "Книги и статьи", "Рецепты на каждый день", "Чат соседей", "Фотографии природы с очень длинным названием, которое не помещается в строку 🌲", "Клуб путешественников"];
        var list = new ChatList { Saved = new(2026, 12, 24, 10, 0, 0) };
        list.Chats.Add(new(-1000000000009, "Корзина дублей", "канал", 9, 1));
        for (var i = 0; i < 180; i++) list.Chats.Add(new(-1000000000100 - i, i < names.Length ? names[i] : $"{names[i % names.Length]} {i}", i % 2 == 0 ? "канал" : "группа", 100 + i, 1));
        list.Folders.Add(new("📚 Чтение", [-1000000000100, -1000000000101, -1000000000102, -1000000000104]));
        list.Folders.Add(new("Большая папка", [.. list.Chats.Skip(1).Select(c => c.Id)]));
        list.Save(Path.Combine(data, "chats_cache.json"));
        File.WriteAllText(Path.Combine(data, "state.json"), """{"1->10": 4821, "_skipped": {"1->10": {"sticker": [3,5,9], "poll": [12]}}, "_failed": {"1->10": [77]}}""");
        var group = new D.Chat(103, D.ChatKind.Supergroup, "Мой архив", 1);
        const string old = @"D:\Программы\Пересылка", oldDedup = @"D:\Программы\Дубликаты";
        var cfg = new AppSettings
        {
            ApiId = 1, ApiHash = "x",
            Forward = new() { Folder = "📚 Чтение", Copy = true, SkipDuplicates = true, Source = 1, Target = 10, Exclude = ["реклама"], OldFolder = old, Routes = [new() { Chat = 5, Title = "Только видео", Types = ["video", "gif"] }] },
            Dedup = new() { Chat = group.Id, Types = [D.Kind.Photo, D.Kind.Video, D.Kind.Gif], Trash = -1000000000009, OldFolder = oldDedup, SimilarPremark = true, AutoDelete = true, LookFirst = true, MaxGroups = 234 },
        };

        var report = new D.Table(Path.Combine(data, $"duplicates_report_{group.Id}.csv"), "Тип", "ID дубля", "Дата", "Размер, МБ", "Длительность, с", "ID оригинала", "Ссылка на оригинал", "Ссылка на дубль", "Имя файла", "Подпись", "Удалить");
        for (var i = 0; i < 700; i++)
        {
            var orig = 1000 + i / 3 * 10;
            var why = i % 7 == 3 ? D.Planned.OwnCaption : i % 11 == 5 ? D.Planned.PartOfAlbum : i % 13 == 4 ? D.Planned.Stays + "на него ответили" : i == 1 ? D.Planned.Stays + "закреплено" : "";
            report.Rows.Add([i % 6 < 3 ? "фото" : "видео", $"{50000 + i}", "2026-12-23 18:05", i % 6 < 3 ? "0,21" : "14,80", "0", $"{orig}", group.Link(orig), group.Link(50000 + i), i % 6 < 3 ? "" : "Поездка в горы, день второй.mp4", why, why == "" ? "да" : ""]);
        }
        // Вторая половина этих альбомов в окно просмотра не помещается; первый уже отмечен целиком
        report.Rows[3][^1] = "да";
        for (var i = 3; i < 700; i += 70) report.Rows.Add(["фото", $"{90000 + i}", "2026-12-23 18:05", "0,21", "0", $"{80000 + i}", group.Link(80000 + i), group.Link(90000 + i), "", D.Planned.PartOfAlbum, i == 3 ? "да" : ""]);
        report.Save(_ => { });
        var known = new D.Cache { LastId = 60000 };   // часть дублей со своей подписью лежит в альбомах
        for (var i = 0; i < 700; i++)   // у части дублей такая же подпись остаётся у оригинала
        {
            var orig = 1000 + i / 3 * 10;
            known.Files[orig] = new(D.Kind.Photo, orig, 1, 0, "", DateTime.UnixEpoch, 1, 1, 0, "а");
            known.Files[50000 + i] = new(D.Kind.Photo, orig, 1, 0, "", DateTime.UnixEpoch, 1, 1, 0, i % 7 != 3 ? "" : i % 2 == 0 ? "а" : "б");
        }
        for (var i = 3; i < 700; i += 35) foreach (var id in (int[])[50000 + i, 90000 + i]) known.Files[id] = new(D.Kind.Photo, id, 1, 0, "", DateTime.UnixEpoch, 1, 1, 0, "", i);
        new D.Store(data, 72).Save(group.Id, known);
        new D.Store(data, 72).SaveNoLinks(group.Id, Enumerable.Range(0, 700).Where(i => i % 7 == 3).SelectMany(i => ((int, string, string)[])[(1000 + i / 3 * 10, "а", "а"), (50000 + i, i % 2 == 0 ? "а" : "б", i % 4 == 1 ? "" : "а")])
            .DistinctBy(x => x.Item1).ToDictionary(x => x.Item1, x => (x.Item2, x.Item3)));
        File.WriteAllText(Path.Combine(data, $"dups_keep_{group.Id}.json"), "[50010, 50017]");
        var alike = new D.Table(Path.Combine(data, $"similar_{group.Id}.csv"), "Группа", "ID сообщения", "Дата", "Размер, МБ", "Длительность, с", "Имя файла", "Ссылка", "Удалить");
        for (var i = 0; i < 50; i++) alike.Rows.Add([$"{i / 2 + 1}", $"{70000 + i}", "2026-12-20 09:12", "0,34", "0", "", group.Link(70000 + i), i % 2 == 1 ? D.Table.Auto : ""]);
        alike.Save(_ => { });

        var shell = new Shell(data, cfg, new(1, F.ChatKind.Channel, "Новости города"), new(10, F.ChatKind.Supergroup, "Мой архив"), group);
        var main = shell.Window;
        main.Show();
        shell.Common.Say("Скопировано файлов: 9. Её папка не изменилась.");
        shell.Common.Say("Вход выполнен: Тест.");
        shell.Forward.Say("Новости города → Мой архив: продолжаю после сообщения #4809.");
        shell.Forward.Say("Переслано сообщений: 12. Дальше проверяю новое раз в минуту.");
        shell.Dedup.Say("Проверка: «Мой архив». Сравнение по ID файла, оставляю самую раннюю копию.");
        shell.Dedup.Say("Известно файлов: 210400, просмотрено до сообщения № 390000. Новых сообщений: 81240, новых файлов: 64105 (за 14 мин 05 с). Проверяю, на месте ли дубли и их оригиналы: 1284.");
        shell.Forward.Say("Telegram просит подождать 14 с, жду.");
        shell.Dedup.Say("Дублей к удалению: 565 (~1.9 ГБ). Не отмечены: 100 со своей подписью, чтобы не потерять текст.");
        shell.Forward.Say("Новых сообщений нет.");
        await Take(main, dir, prefix + "1-forward", close: false);
        main.Select(Topic.Dedup);
        await Take(main, dir, prefix + "1-dedup", close: false);
        main.Select(Topic.Forward);

        // Обе вкладки работают одновременно
        shell.Forward.Run("Живой режим…", ct => Task.Delay(-1, ct));
        ((F.IOutput)shell.Forward).Progress(0.32, "Живой режим: переслано за сеанс: 12. Следующая проверка через 41 с");
        shell.Dedup.Run("Проверка…", ct => Task.Delay(-1, ct));
        shell.Dedup.Progress(0.42, "Прочитано новых сообщений: 34100, файлов: 27012 (42 %, осталось ~8 мин 10 с)");
        await Take(main, dir, prefix + "2-forward-running", close: false);
        main.Select(Topic.Dedup);
        await Take(main, dir, prefix + "2-dedup-running", close: false);
        main.Select(Topic.Forward);
        await Take(Open(main, shell, 5), dir, prefix + "9-settings-busy");
        (main.Width, main.Height) = (main.MinWidth, main.MinHeight);
        shell.NewVersion = new("1.2.0", "a.exe", "");
        main.Refresh();
        await Take(main, dir, prefix + "2-smallest", close: false);
        shell.NewVersion = null;
        (main.Width, main.Height) = (920, 760);
        shell.Forward.Stop();
        shell.Dedup.Stop();
        await Task.Delay(200);
        (cfg.Forward.UseFolder, cfg.Forward.Folder) = (true, "Большая папка");
        main.Refresh();
        await Take(main, dir, prefix + "1-folder", close: false);
        (cfg.Forward.UseFolder, cfg.Forward.Folder) = (false, "📚 Чтение");

        await Take(SetupDialog.Build(main, new(), old, oldDedup, _ => { }), dir, prefix + "3-setup");
        await Take(SetupDialog.Build(main, new(), "", "", _ => { }), dir, prefix + "3-setup-empty");
        await Take(InputDialog.Build(main, "Вход в Telegram", "Код из Telegram", "", "Telegram прислал его в приложение на другом вашем устройстве.", false, null, _ => { }).Window, dir, prefix + "4-login");
        await Take(ChatPicker.Build(main, shell, shell.Forward, "Откуда пересылать", "", _ => { }), dir, prefix + "5-picker");
        // Подписки: за сегодня, с уже добавленным и созданным самим
        F.Subscription Sub(int i, double hoursAgo, bool mine = false) => new(list.Chats[i + 1], DateTime.Today.AddHours(20 - hoursAgo).ToUniversalTime(), mine);
        var subs = new F.SubscriptionList([Sub(0, 1), Sub(1, 2.3), Sub(4, 3.1), Sub(2, 4.5), Sub(3, 5, true), Sub(5, 7.2), .. Enumerable.Range(6, 40).Select(i => Sub(i, 24 + i * 9))],
            [new(2, "📚 Чтение", [list.Chats[3].Id]), new(3, "Большая папка", [list.Chats[1].Id, list.Chats[3].Id, list.Chats[5].Id]), new(4, "Каналы", []) { ByRule = [.. list.Chats.Where(c => c.Kind == "канал").Select(c => c.Id)] }], 1);
        cfg.SubscriptionsFolder = "📚 Чтение";
        await Take(SubscriptionsDialog.Build(main, shell, subs), dir, prefix + "5-subscriptions");
        var many = SubscriptionsDialog.Build(main, shell, subs);
        many.Loaded += (_, _) =>
        {
            var boxes = Inside<ComboBox>(many).ToList();
            boxes[0].SelectedIndex = 3;
            boxes[1].SelectedIndex = boxes[1].Items.Count - 1;
        };
        await Take(many, dir, prefix + "5-subscriptions-new");
        var find = SubscriptionsDialog.Build(main, shell, subs);
        find.Loaded += (_, _) => Inside<TextBox>(find).First().Text = "ро";
        await Take(find, dir, prefix + "5-subscriptions-search");
        await Take(FolderDialog.Build(main, shell, () => { }), dir, prefix + "5-folder");
        await Take(ResendDialog.Build(main, shell.ForwardEngine.State.Resendable("1->10"), _ => { }), dir, prefix + "5-resend");
        await Take(SettingsDialog.BuildRoute(main, cfg.Forward.Routes[0], () => { }), dir, prefix + "5-route");
        await Take(ReviewDialog.Build(main, shell, shell.DedupEngine.ReviewReport(group)!, Pictures), dir, prefix + "6-review", wait: 1500);
        await Take(ReviewDialog.Build(main, shell, shell.DedupEngine.ReviewSimilar(group)!, Pictures), dir, prefix + "6-similar", wait: 1500);
        var pairs = Enumerable.Range(0, 10).Select(i => (group.Link(1000 + i * 10), group.Link(50000 + i * 3))).ToList();
        await Take(QuestionDialog.Build(main, new("Удаление дублей", $"Удалить 565 сообщений из «{group.Title}» у всех участников?\nКопии останутся в канале «Корзина дублей», оттуда их можно вернуть.", "Удалить", pairs), () => { }), dir, prefix + "7-question");
        await Take(QuestionDialog.Build(main, new("Стоп-кран", "Это намного больше обычного: к удалению 5200, это больше предела 2000.\nВы открыли несколько пар и убедились, что это одно и то же?", "Да, удалить все 5200", pairs, true), () => { }), dir, prefix + "7-alarm");
        await Take(WatchDialog.Build(main, cfg.Dedup, "Корзина дублей", _ => { }), dir, prefix + "8-watch");
        await Take(TextDialog.Build(main, "Сводка удалённого", D.Stats.Summary(data, group.Id, group.Title, DateTime.Now)), dir, prefix + "8-summary");
        for (var i = 0; i < SettingsDialog.Pages.Length; i++) await Take(Open(main, shell, i), dir, $"{prefix}9-settings{i + 1:00}");

        await Take(TraySheet(main), dir, prefix + "tray");

        // Полный журнал не должен тормозить окно
        async Task Time(string what, Action act)
        {
            var began = Environment.TickCount64;
            act();
            await main.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            File.AppendAllText(Path.Combine(dir, "speed.txt"), $"{prefix}{what}: {Environment.TickCount64 - began} мс\n");
        }
        void Lines(int n) { for (var i = 0; i < n; i++) main.Journal.Add(i % 3 == 0 ? Topic.Dedup : Topic.Forward, $"Строка {i}: переслано сообщений: {i}"); }
        if (prefix != "")
        {
            foreach (var n in (int[])[50, 200]) await Time($"{n} строк журнала", () => Lines(n));
            await Time("журнал заново", () => main.Journal.TextSize = 15);
        }
        await Take(main, dir, prefix + "1-long-journal", close: false);
        main.Hide();
    }

    /// <summary>Все значки трея: каждое состояние крупно и в настоящих размерах; справа числа и работа без известного конца.</summary>
    private static Window TraySheet(Window owner)
    {
        var rows = Ui.Column();
        TrayState[] more = [new(0), new(0, 0.5), new(0.3, 0.6, true), new(Found: 545), new(Found: 5200)];
        foreach (var (style, name, _) in TrayArt.Styles)
        {
            rows.Children.Add(Ui.Text(name));
            foreach (var size in (int[])[48, 24, 16])
                rows.Children.Add(Ui.Row(TrayArt.Samples.Select(s => s.At(9)).Concat(more).Select(s => new Image { Source = TrayArt.Picture(style, s, 9, size), Width = size, Height = size, Margin = new(6 + (48 - size) / 2, 3, 6 + (48 - size) / 2, 3) })));
        }
        return Ui.Dialog(owner, "Значки", 800, double.NaN, rows);
    }

    private static IEnumerable<T> Inside<T>(DependencyObject o) where T : DependencyObject
    {
        foreach (var c in LogicalTreeHelper.GetChildren(o).OfType<DependencyObject>())
        {
            if (c is T box) yield return box;
            else foreach (var inner in Inside<T>(c)) yield return inner;
        }
    }

    /// <summary>Настройки на странице с этим номером.</summary>
    private static Window Open(MainWindow main, Shell shell, int page)
    {
        var (w, list) = SettingsDialog.Build(main, shell, "каждые 3 ч", "каждый день в 13:00");
        list.SelectedItem = list.Items.Cast<ListBoxItem>().Where(i => i.IsEnabled).ElementAt(page);
        return w;
    }

    /// <summary>Нарисованные «фотографии»: у одинаковых дублей одна и та же картинка.</summary>
    private static Task Pictures(IReadOnlyList<int> ids, Action<int, byte[]?, D.Picture> show, Action<string> note, CancellationToken ct)
    {
        foreach (var id in ids)
        {
            var group = id >= 70000 ? (id - 70000) / 2 : id >= 50000 ? (id - 50000) / 3 : (id - 1000) / 10;
            if (group % 6 == 5) { show(id, null, group % 12 == 5 ? D.Picture.Gone : D.Picture.Full); continue; }
            const int W = 320, H = 240;
            var (r, px) = (new Random(group + 7), new byte[W * H * 3]);
            var (a, b, hill) = (new byte[3], new byte[3], r.Next(90, 180));
            r.NextBytes(a);
            r.NextBytes(b);
            for (var y = 0; y < H; y++)
                for (var x = 0; x < W; x++)
                    for (var c = 0; c < 3; c++)
                        px[(y * W + x) * 3 + c] = y > hill + 30 * Math.Sin(x / (20.0 + group % 5 * 8)) ? (byte)(b[c] / 2) : (byte)(a[c] * (H - y / 2) / H);
            var png = new PngBitmapEncoder { Frames = { BitmapFrame.Create(BitmapSource.Create(W, H, 96, 96, PixelFormats.Bgr24, null, px, W * 3)) } };
            using var m = new MemoryStream();
            png.Save(m);
            show(id, m.ToArray(), D.Picture.Full);
        }
        note("Telegram просит подождать, картинки продолжат загружаться через 9 с");
        return Task.CompletedTask;
    }

    private static async Task Take(Window w, string dir, string name, bool close = true, int wait = 350)
    {
        if (!w.IsVisible) w.Show();
        await Task.Delay(wait);
        await w.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        var root = (FrameworkElement)w.Content;
        var (cx, cy) = ((int)w.ActualWidth, (int)w.ActualHeight);
        var visual = new DrawingVisual();
        using (var d = visual.RenderOpen())
        {
            d.DrawRectangle(new SolidColorBrush(Application.Current.ThemeMode == ThemeMode.Dark ? Color.FromRgb(32, 32, 32) : Color.FromRgb(243, 243, 243)), null, new(0, 0, cx, cy));
            d.DrawRectangle(new VisualBrush(root) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new(0, 0, cx, cy) }, null, new(root.Margin.Left, root.Margin.Top, cx, cy));
        }
        var bmp = new RenderTargetBitmap(cx, cy, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        var png = new PngBitmapEncoder { Frames = { BitmapFrame.Create(bmp) } };
        using (var f = File.Create(Path.Combine(dir, name + ".png"))) png.Save(f);
        File.AppendAllText(Path.Combine(dir, "speed.txt"), $"{Environment.TickCount64 / 1000 % 1000} {name}\n");
        if (close) w.Close();
    }
}
