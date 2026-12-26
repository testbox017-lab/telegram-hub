using TL;

namespace Hub.App;

/// <summary>Всё приложение без самих окон: настройки, подключение, работа вкладок.</summary>
public sealed class Shell
{
    private readonly string _dir;
    private readonly LogFile _log;
    private readonly SettingsStore _store;
    private readonly F.OldLink _oldForwarder = new();
    private TelegramConnection? _telegram;
    private Tray? _tray;
    private bool _dropSession;      // вход сброшен на стороне Telegram: файл входа больше не годится
    private bool _opened;           // окно показывали: программа нужна человеку, сама не закрывается
    private bool _waiting;          // ждём сеть при входе
    private SetupResult? _import;   // что перенести из прежних программ, как только начнём подключаться

    public AppSettings Cfg { get; private set; }
    public ChatBook Book { get; private set; }
    public F.Engine ForwardEngine { get; private set; }
    public D.Engine DedupEngine { get; private set; }
    /// <summary>«Мои подписки»: только список чатов и папки, поэтому может работать вместе с пересылкой.</summary>
    public F.Engine ChatsEngine { get; private set; }
    public Lane Common { get; }
    public Lane Forward { get; }
    public Lane Dedup { get; }
    public Lane Chats { get; }
    public MainWindow Window { get; }
    public F.Chat? Src { get; set; }
    public F.Chat? Dst { get; set; }
    /// <summary>Группа, где ищем дубли.</summary>
    public D.Chat? Group { get; set; }
    /// <summary>Вход выполнен.</summary>
    public bool Ready { get; private set; }
    public bool Quitting { get; private set; }
    /// <summary>Идёт работа, а не пауза и не ожидание сети: значок в трее движется.</summary>
    public bool Working => Common.Running && !_waiting || Forward.Running && !ForwardEngine.Resting || Dedup.Running && !DedupEngine.Resting;
    public string LogPath => _log.Path;
    private string SessionPath => Path.Combine(_dir, "telegram.session");

    public Shell(string dir, LogFile log) : this(dir, log, new(Path.Combine(dir, "settings.json"), Dpapi.Protect, Dpapi.Unprotect), null)
    {
        TelegramConnection.LogTo(log.Write);
        _oldForwarder.Take(Cfg.Forward.OldFolder);
    }

    /// <summary>Для снимков экранов: готовое состояние без Telegram.</summary>
    public Shell(string dir, AppSettings cfg, F.Chat src, F.Chat dst, D.Chat group) : this(dir, new(Path.Combine(dir, "telegram.log")), new(Path.Combine(dir, "settings.json"), s => s, s => s), cfg)
    {
        (Src, Dst, Group, Ready) = (src, dst, group, true);
        Window.EndJob(Topic.Common);
    }

    private Shell(string dir, LogFile log, SettingsStore store, AppSettings? cfg)
    {
        (_dir, _log, _store) = (dir, log, store);
        Cfg = cfg ?? store.Load();
        (Common, Forward, Dedup, Chats) = (new(this, Topic.Common), new(this, Topic.Forward), new(this, Topic.Dedup), new(this, Topic.Chats));
        NewEngines(null);
        Window = new(this);
    }

    [System.Diagnostics.CodeAnalysis.MemberNotNull(nameof(ForwardEngine), nameof(DedupEngine), nameof(ChatsEngine), nameof(Book))]
    private void NewEngines(TelegramConnection? telegram)
    {
        var gate = new Gate();   // одна очередь запросов на обе вкладки
        Book = new(Path.Combine(_dir, "chats_cache.json"))
        {
            InUse = () => [Cfg.Forward.Source, Cfg.Forward.Target, .. Cfg.Forward.Routes.Select(r => r.Chat), Cfg.Dedup.Chat, Cfg.Dedup.Trash],
        };
        var none = new NoTelegram();
        ForwardEngine = new(telegram ?? (F.ITelegram)none, Cfg.Forward, _dir, Forward, t => Log(Topic.Forward, t), Save) { Gate = gate, Book = Book };
        ChatsEngine = new(telegram ?? (F.ITelegram)none, new(), _dir, Chats, t => Log(Topic.Chats, t), () => { }) { Gate = gate, Book = Book };
        DedupEngine = new(telegram ?? (D.ITelegram)none, Cfg.Dedup, _dir, Dedup, t => Log(Topic.Dedup, t), Save)
            { Gate = gate, Book = Book, HoldOld = () => OldRunning.HoldDedup(Cfg.Dedup.OldFolder) };
    }

    public void Save() => _store.Save(Cfg);
    public void Log(Topic topic, string text) => _log.Write($"[{topic.Title()}] {text}");
    public void TellIfHidden(string text) { if (!Window.IsVisible) _tray?.Say(text); }

    /// <summary>Что показать на значке в трее. Между проверками живого режима и наблюдения — отсчёт до следующей.</summary>
    public TrayState TrayState => new(
        Forward.Running ? ForwardEngine.CheckPart ?? Forward.Part : null,
        Dedup.Running ? DedupEngine.CheckPart ?? Dedup.Part : null,
        Dedup.Running && DedupEngine.Deleting, Window.Found, !Ready && !Common.Running);

    // ---------------------------------------------------------------- запуск

    /// <param name="args">--auto forward|dedup — по расписанию; --logon — вместе с Windows, в трее;
    /// после обновления --updated или --update-failed, --tray, --live source|folder, --resume delete|log</param>
    public void Start(string[] args, Topic? auto)
    {
        string? After(string name) => Array.IndexOf(args, name) is >= 0 and var at ? args.ElementAtOrDefault(at + 1) ?? "" : null;
        var (logon, tray) = (args.Contains("--logon"), args.Contains("--tray"));
        _tray = new(this);
        if (args.Contains("--updated")) Common.Say($"Программа обновлена до версии {Program.Version}.");
        if (args.Contains("--update-failed"))
        {
            _autoUpdateFrom = DateTime.Now.AddDays(1);
            Common.Say($"Новая версия не установилась, работает прежняя, {Program.Version}. Обычно файл программы занят антивирусом или папка защищена от записи. Сама программа попробует снова через сутки, раньше можно кнопкой «Обновить».");
            TellIfHidden("Новая версия не установилась, работает прежняя. Подробности в журнале.");
        }
        if (tray || logon && Cfg.Dedup.WatchAtLogon) _opened = true;   // остаётся в трее
        else if (auto == null && !logon) ShowWindow();
        _ = Updates();
        if (Cfg.ApiId == 0 || Cfg.ApiHash == "")
        {
            if (auto != null || logon || tray) { Quit(1); return; }
            if (!Setup()) { Quit(); return; }
        }
        var (live, resume) = (After("--live"), After("--resume"));
        Connect(ask: auto == null && !logon && !tray && live == null && resume == null, then: () =>
        {
            if (auto is { } topic) Auto(topic);
            if (logon && Cfg.Forward.AtLogon) Auto(Topic.Forward);
            if (logon && Cfg.Dedup.WatchAtLogon) StartWatch(Cfg.Dedup.WatchDelete, false);
            if (live != null) ResumeLive(live == "folder");
            if (resume != null) StartWatch(resume == "delete", false);
            if (logon) CloseIfDone(true);
        });
    }

    /// <summary>Первый запуск: перенос из прежних программ или ключи. false — отменили.</summary>
    public bool Setup()
    {
        if (SetupDialog.Show(Window, _dir, Cfg) is not { } r) return false;
        (Cfg, _import) = (r.Settings, r);
        // Настройки записываются последними, после данных: прервут перенос, следующий запуск начнёт его сначала
        if (r.Forwarder == "" && r.Dedup == "") { Save(); _import = null; }
        NewEngines(null);
        Window.Refresh();
        return true;
    }

    /// <summary>Копирует прогресс и всё, что прежние программы знают о чатах. Их файлы только читает.</summary>
    private void Import(SetupResult r)
    {
        if (r.Dedup != "")
        {
            using var hold = OldRunning.HoldDedup(r.Dedup);
            Common.Say("Копирую то, что прежняя программа дубликатов уже знает о группах…");
            Common.Say($"Скопировано файлов: {OldPrograms.CopyDedup(r.Dedup, _dir, overwrite: !_store.Exists)}. Её папка не изменилась.");
            Common.Say(Cfg.Dedup is { AutoDelete: true } or { WatchDelete: true }
                ? "Автоудаление дублей было включено и осталось включённым. Начнёт работать после первой проверки: она только покажет найденное."
                : "Автоудаление дублей было выключено и осталось выключенным.");
        }
        if (r.Forwarder != "")
        {
            if (!_oldForwarder.Take(r.Forwarder)) throw new F.StopForwardingException("Прежняя программа пересылки открыта. Закройте её и нажмите «Войти в Telegram»", false);
            OldPrograms.CopyChats(r.Forwarder, _dir);
            F.OldLink.Sync(Cfg.Forward, ForwardEngine.State, ForwardEngine.Seen, ForwardEngine.Replies, Common.Say, () => { });
        }
        Save();
        _import = null;
    }

    /// <summary>Подключение, вход и открытие выбранных чатов.</summary>
    public void Connect(bool ask = true, Action? then = null)
    {
        if (Common.Busy) return;
        Ready = false;
        var imported = _import != null;
        Common.Run("Подключение…", async ct =>
        {
            if (_import is { } r) Import(r);
            await DropConnection();
            if (_dropSession) { File.Delete(SessionPath); _dropSession = false; }
            _telegram = new(Cfg.ApiId, Cfg.ApiHash, SessionPath);
            NewEngines(_telegram);
            Common.Say("Подключаюсь к Telegram…");
            var me = await Login(ask ? Prompt : null, ct);
            Common.Say($"Вход выполнен: {F.Chat.UserName(me)}.");
            Src = await ForwardEngine.OpenId(Cfg.Forward.Source, ct);
            Dst = await ForwardEngine.OpenId(Cfg.Forward.Target, ct);
            Group = Cfg.Dedup.Chat == 0 ? null : await DedupEngine.Open(Cfg.Dedup.Chat, ct);
            Ready = true;
        }, ok =>
        {
            if (ok) { then?.Invoke(); if (imported) OfferAutostart(); }
            else if (!ask) ShowWindow();   // запуск по расписанию без входа: пусть человек увидит, что нужно войти
        });
    }

    private async Task<User> Login(LoginPrompt? prompt, CancellationToken ct)
    {
        for (var (pause, said) = (3, false); ; pause = Math.Min(pause * 2, 60))
        {
            // Вопросы при входе задаёт поток библиотеки, поэтому сам вход — тоже не в потоке окна
            try { return await Task.Run(() => _telegram!.Login(prompt), ct).WaitAsync(ct); }
            catch (BrokenFileException) { _dropSession = true; throw; }
            catch (RpcException e) when (e.Message is "PHONE_NUMBER_INVALID" or "PHONE_NUMBER_UNOCCUPIED" && prompt != null)
            {
                Common.Say("Telegram не знает такого номера, введите ещё раз.");
            }
            catch (Exception e) when (F.Errors.Kind(e) is F.Trouble.Network or F.Trouble.Telegram && !ct.IsCancellationRequested)
            {
                Log(Topic.Common, $"Подключение: {e.GetType().Name}: {e.Message}");
                if (!said) Common.Say("Нет связи с Telegram. Жду, пока появится интернет…");
                said = true;
                _waiting = true;
                try { await Task.Delay(TimeSpan.FromSeconds(pause), ct); }
                finally { _waiting = false; }
            }
        }
    }

    private string? Prompt(string what, int attempt) => Window.Dispatcher.Invoke(() =>
    {
        ShowWindow();
        return LoginDialog.Ask(Window, what, attempt);
    });

    private async Task DropConnection()
    {
        if (_telegram is { } t) await t.DisposeAsync();
        _telegram = null;
    }

    public void LoginAgain()
    {
        if (Common.Busy) { Common.Say("Сначала остановите работу в обеих вкладках."); return; }
        _dropSession = true;
        AskKeysAndConnect();
    }

    public void AskKeysAndConnect()
    {
        if ((Cfg.ApiId == 0 || Cfg.ApiHash == "") && !Setup()) return;
        Connect();
    }

    /// <summary>Прежние программы могли запускаться сами. Без ответа человека ничего не меняем.</summary>
    private void OfferAutostart()
    {
        var old = Autorun.Old(Cfg.Forward.OldFolder, Cfg.Dedup.OldFolder);
        if (old.Count == 0) return;
        ShowWindow();
        if (!Ui.Ask(Window, "Прежние программы запускаются сами:\n" + string.Concat(old.Select(o => $"•  {o.Text}\n"))
            + "\nВыключить их запуск и включить такой же здесь?\n\nЕсли оставить как есть, прежняя пересылка может прислать ещё раз то, что уже переслала новая программа."))
        {
            Common.Say("Прежние программы по-прежнему запускаются сами. Выключить это можно в их настройках.");
            return;
        }
        foreach (var o in old)
        {
            var (ok, why) = Autorun.TakeOver(o);
            if (ok && o.Xml == null) (Cfg.Forward.AtLogon, Cfg.Dedup.WatchAtLogon) = (Cfg.Forward.AtLogon || o.Topic == Topic.Forward, Cfg.Dedup.WatchAtLogon || o.Topic == Topic.Dedup);
            Common.Say(ok ? $"Запуск перенесён, {o.Text}." : $"Запуск не перенесён, {o.Text}: {why}.");
        }
        Save();
    }

    // ---------------------------------------------------------------- обновление

    private readonly Updater _updater = new(Program.UpdateSource, new(Program.Version));
    private bool _downloaded, _checking;
    private DateTime _autoUpdateFrom;   // прошлая установка не удалась: сразу пробовать снова нельзя, иначе программа перезапускалась бы без конца
    /// <summary>Новую версию поставим сами. false и после неудачной установки: тогда сутки нужна кнопка «Обновить».</summary>
    public bool AutoUpdateNow => Cfg.AutoUpdate && DateTime.Now >= _autoUpdateFrom;
    /// <summary>Найдена новая версия. Задают снаружи только для снимков.</summary>
    public UpdateInfo? NewVersion { get; set; }
    /// <summary>Человек согласился обновить (или включено автоматическое обновление).</summary>
    public bool UpdateWanted { get; private set; }

    private async Task Updates()
    {
        await Install.Clean();
        _ = WatchFree();
        // Нет связи — повторяем через полчаса, иначе раз в шесть часов
        await Task.Delay(TimeSpan.FromSeconds(5));
        while (!Quitting) await Task.Delay(await CheckUpdate() ? TimeSpan.FromHours(6) : TimeSpan.FromMinutes(30));
    }

    /// <summary>Не DispatcherTimer: у него низкий приоритет, и занятое окно может его надолго отложить.</summary>
    private async Task WatchFree()
    {
        while (!Quitting)
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            InstallWhenFree();
        }
    }

    /// <summary>false — проверить не удалось.</summary>
    /// <param name="tell">куда, кроме журнала, написать итог: проверку попросил человек</param>
    public async Task<bool> CheckUpdate(Action<string>? tell = null)
    {
        void Tell(string text) { Common.Say(text); tell?.Invoke(text); }
        if (_checking) { tell?.Invoke("Проверка уже идёт, итог будет в журнале."); return true; }
        _checking = true;
        try
        {
            if (!_downloaded && await _updater.Check() is { } found && found != NewVersion)
            {
                NewVersion = found;
                Window.Refresh();
                Tell($"Вышла новая версия {found.Version}." + (AutoUpdateNow ? " Поставлю её, как только программа освободится." : " Нажмите «Обновить»."));
            }
            else if (tell != null) Tell(NewVersion == null ? $"У вас последняя версия, {Program.Version}." : $"Версия {NewVersion.Version} уже найдена.");
            if (NewVersion != null && (AutoUpdateNow || UpdateWanted)) await Download();
            return true;
        }
        catch (Exception e) when (e is System.Net.Http.HttpRequestException or TaskCanceledException or IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Log(Topic.Common, $"Обновление: {e.Message}");
            if (tell != null || UpdateWanted) Tell("Не удалось проверить или скачать обновление. Попробую позже.");
            return false;
        }
        finally
        {
            _checking = false;
            Window.Refresh();
        }
    }

    private async Task Download()
    {
        UpdateWanted = true;
        if (_downloaded) return;
        await _updater.Download(NewVersion!, Install.Fresh);
        _downloaded = true;
    }

    /// <summary>Кнопка «Обновить».</summary>
    public async void UpdateNow()
    {
        UpdateWanted = true;
        Window.Refresh();
        if (Forward.Running && _live == null || Dedup.Running && !_watching) Common.Say("Обновлю программу, когда закончится текущая работа.");
        await CheckUpdate();
        InstallWhenFree();
    }

    /// <summary>Работу не прерываем: ждём конца, а в живом режиме и при наблюдении — паузы сразу в обеих вкладках, и потом продолжаем то же самое.</summary>
    private void InstallWhenFree()
    {
        if (!_downloaded || Quitting || _autoWaits.Count > 0 || Common.Running || Chats.Running || Window.OwnedWindows.Count > 0) return;
        if (Forward.Running && !(_live != null && ForwardEngine.BetweenChecks)) return;
        if (Dedup.Running && !(_watching && DedupEngine.Resting && !DedupEngine.AutoAsked)) return;
        Common.Say($"Ставлю версию {NewVersion!.Version}, программа откроется снова…");
        Quit(restart: [.. _live != null ? ["--live", _live] : (string[])[], .. _watching ? ["--resume", DedupEngine.WatchDeletes ? "delete" : "log"] : (string[])[],
            .. Window.IsVisible ? (string[])[] : ["--tray"]]);
    }

    // ---------------------------------------------------------------- пересылка

    private string? _live;   // что идёт в живом режиме: source или folder

    /// <summary>Действие, которое отправляет сообщения: следит за прежними программами.</summary>
    public bool RunForwarding(string name, Func<CancellationToken, Task> job, Action<bool>? done = null) => Forward.Work(name, async ct =>
    {
        const string twice = "Закройте её и повторите: вместе они пришлют сообщения дважды.";
        if (!_oldForwarder.Take(Cfg.Forward.OldFolder)) { Forward.Say("Сейчас открыта прежняя программа пересылки. " + twice); return; }
        F.OldLink.Sync(Cfg.Forward, ForwardEngine.State, ForwardEngine.Seen, ForwardEngine.Replies, Forward.Say, Save);
        var (hold, running) = F.PythonLink.Begin(Cfg.Forward, ForwardEngine.State, Forward.Say, Save);
        if (running) { Forward.Say("Сейчас открыта версия на Python. " + twice); return; }
        using (hold) await job(ct);
        // Группа-получатель во время пересылки могла стать супергруппой с новым id
        if (Dst != null && Dst.Id != Cfg.Forward.Target) Dst = await ForwardEngine.OpenId(Cfg.Forward.Target, ct) ?? Dst;
        if (Src != null && Src.Id != Cfg.Forward.Source) Src = await ForwardEngine.OpenId(Cfg.Forward.Source, ct) ?? Src;
    }, done);

    /// <param name="queue">чаты папки; null — выбранный источник</param>
    public void StartLive(List<SavedChat>? queue)
    {
        if (Forward.Busy) return;
        var (src, dst) = (Src, Dst!);
        _live = queue != null ? "folder" : "source";
        Cfg.Forward.UseFolder = queue != null;   // после обновления окно показывает то, что идёт
        RunForwarding("Живой режим…", ct => queue != null ? ForwardEngine.Live(dst, ct, folder: Cfg.Forward.Folder, queue: queue) : ForwardEngine.Live(dst, ct, src), ok => { _live = null; CloseIfDone(ok); });
    }

    /// <summary>После обновления продолжаем живой режим.</summary>
    private void ResumeLive(bool folder)
    {
        var queue = folder ? ForwardEngine.SavedQueue() : null;
        if (Dst == null || (folder ? queue is not { Count: > 0 } : Src == null)) Forward.Say("Не удалось продолжить живой режим, включите его снова.");
        else StartLive(queue);
    }

    // ---------------------------------------------------------------- дубликаты

    private bool _watching;

    /// <summary>Действие с группой, где ищем дубли.</summary>
    public bool WithGroup(string name, Func<D.Chat, CancellationToken, Task> job, Action<bool>? done = null) =>
        Group is { } g && Dedup.Work(name, async ct =>
        {
            // Права могли дать или забрать после запуска программы
            var chat = Group = await DedupEngine.Refresh(g, ct);
            await job(chat, ct);
        }, done);

    /// <summary>Вопрос из фоновой работы задаётся в потоке окна.</summary>
    public Task<bool> Ask(D.Question q) => Window.Dispatcher.InvokeAsync(() =>
    {
        if (Quitting) return false;
        ShowWindow();
        return QuestionDialog.Ask(Window, q);
    }).Task;

    /// <param name="ask">спросить перед удалением; при запуске вместе с Windows человек согласился в настройках</param>
    public void StartWatch(bool delete, bool ask = true)
    {
        if (Group == null) { Dedup.Say("Группа не выбрана, наблюдать не за чем."); return; }
        if (delete && ask && !QuestionDialog.Ask(Window, new("Наблюдение с удалением",
            $"Новые дубли в «{Group.Title}» будут удаляться сразу, без вопросов.\n" + (Cfg.Dedup.Trash != 0 ? "Копии останутся в корзине." : "Корзина выключена, вернуть их будет нельзя."), "Начать", []))) return;
        if (Dedup.Busy) return;
        _watching = true;
        WithGroup("Наблюдение…", (chat, ct) => DedupEngine.Watch(chat, delete, ct), ok => { _watching = false; CloseIfDone(ok); });
    }

    // ---------------------------------------------------------------- по расписанию

    private readonly HashSet<Topic> _autoWaits = [];

    /// <summary>Работа по расписанию. Программа была закрыта — после работы закроется снова.</summary>
    private void Auto(Topic topic)
    {
        if (topic == Topic.Dedup)
        {
            if (Group == null) { Dedup.Say("Группа не выбрана, проверять нечего."); CloseIfDone(false); return; }
            WithGroup("Проверка по расписанию…", DedupEngine.Auto, CloseIfDone);
            return;
        }
        var cfg = Cfg.Forward;
        var queue = cfg.AutoFolder ? ForwardEngine.SavedQueue() : null;
        if (Dst == null || (cfg.AutoFolder ? queue is not { Count: > 0 } : Src == null))
        {
            Forward.Say(Dst == null ? "Получатель не выбран." : cfg.AutoFolder ? "Чаты папки не выбраны: выберите их в главном окне, в «Откуда»." : "Источник не выбран.");
            CloseIfDone(false);
            return;
        }
        if (cfg.AutoLive) { StartLive(queue); return; }
        var (src, dst) = (Src, Dst);
        RunForwarding("Пересылка по расписанию…", async ct =>
        {
            if (queue != null) await ForwardEngine.Batch(cfg.Folder, await ForwardEngine.FreshQueue(queue, TimeSpan.FromHours(1), ct), dst, ct);
            else await ForwardEngine.ForwardSource(src!, dst, ct);
        }, CloseIfDone);
    }

    /// <summary>Программу открыло расписание, и вся работа закончена: закрываемся.</summary>
    private void CloseIfDone(bool ok)
    {
        if (!_opened && !Forward.Running && !Dedup.Running && _autoWaits.Count == 0) Quit(ok ? 0 : 1);
    }

    /// <summary>Пришло время по расписанию, а программа уже открыта: выполняем в ней, как только вкладка освободится.</summary>
    public async void AutoWhileOpen(Topic topic)
    {
        var lane = topic == Topic.Forward ? Forward : Dedup;
        if (topic == Topic.Dedup && _watching) { DedupEngine.AskAuto(); return; }
        if (topic == Topic.Forward && _live != null || !_autoWaits.Add(topic)) return;   // живой режим и так пересылает новое
        // Не DispatcherTimer: у него низкий приоритет, и занятое окно может его надолго отложить
        for (var i = 0; i < 720 && !Quitting && (!Ready || lane.Busy || Window.OwnedWindows.Count > 0); i++) await Task.Delay(TimeSpan.FromSeconds(5));
        _autoWaits.Remove(topic);
        if (Quitting) return;
        if (Ready && !lane.Busy && Window.OwnedWindows.Count == 0) Auto(topic);
        else lane.Say("Запуск по расписанию пропущен: программа целый час была занята.");
    }

    /// <summary>Настройки вкладки заменяются целиком и только пока она свободна. null — не меняем.</summary>
    public void Apply(F.Settings? forward, D.Settings? dedup)
    {
        if (forward != null) Cfg.Forward = ForwardEngine.Cfg = forward;
        if (dedup != null) Cfg.Dedup = DedupEngine.Cfg = dedup;
        Save();
        Window.Refresh();
    }

    // ---------------------------------------------------------------- ошибки

    public void Explain(Lane lane, Exception e)
    {
        if (D.Errors.NeedsLogin(e))
        {
            Ready = false;
            _dropSession = e is RpcException;
            lane.Say("Вход в аккаунт сброшен или не выполнен. Нажмите «Войти в Telegram».");
            return;
        }
        switch (e)
        {
            case LoginCancelledException: lane.Say("Вход отменён. Чтобы войти, нажмите «Войти в Telegram»."); break;
            case RpcException { Message: "API_ID_INVALID" or "API_ID_PUBLISHED_FLOOD" }:
                lane.Say("Telegram не принимает api_id и api_hash. Нажмите «Войти в Telegram» и введите их заново.");
                Cfg.ApiHash = "";
                _dropSession = true;
                break;
            case RpcException { Code: 420 } r: lane.Say($"Слишком много попыток. Telegram просит подождать {Fmt.Duration(r.X)}."); break;
            case RpcException r: lane.Say($"Ошибка Telegram: {(lane.Topic == Topic.Dedup ? D.Errors.Text(r) : F.Errors.Text(r))}."); break;
            case BrokenFileException when _dropSession: lane.Say(e.Message.TrimEnd('.') + ". Нажмите «Войти в Telegram», чтобы войти заново."); break;
            case F.FolderException or F.ProtectedSourceException or F.StopForwardingException or D.StopException or D.PythonBusyException or SaveException or BrokenFileException:
                lane.Say(e.Message.TrimEnd('.') + ".");
                break;
            default:
                Log(lane.Topic, "Сбой: " + e);
                lane.Say($"Ошибка: {e.Message.TrimEnd('.')}. Подробности в журнале.");
                break;
        }
    }

    // ---------------------------------------------------------------- окно и выход

    public void ShowWindow()
    {
        _opened = true;
        Window.Show();
        if (Window.WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(Window);
        Window.Activate();
    }

    /// <summary>Крестик прячет окно в трей, выход — в меню значка. true — окно только спрятать.</summary>
    public bool HideInsteadOfClose()
    {
        if (Quitting || _tray == null) return false;
        if (!Cfg.TrayHintShown)
        {
            Cfg.TrayHintShown = true;
            if (_store.Exists) Save();   // до конца переноса файла настроек быть не должно
            _tray.Say("Программа осталась в трее. Открыть её можно щелчком по значку, закрыть — правой кнопкой по нему.");
        }
        return true;
    }

    /// <param name="restart">с чем снова открыть программу после обновления; null — не открывать</param>
    public async void Quit(int code = 0, string[]? restart = null, bool install = true)
    {
        if (Quitting) return;
        Quitting = true;
        foreach (Window w in Window.OwnedWindows) w.Close();
        Window.Hide();
        foreach (var l in (Lane[])[Common, Forward, Dedup, Chats]) l.Stop();
        // Ждём, пока запишется итог уже ушедших запросов
        await Task.WhenAny(Task.WhenAll(Common.Job, Forward.Job, Dedup.Job, Chats.Job), Task.Delay(TimeSpan.FromSeconds(12)));
        await Task.WhenAny(DropConnection(), Task.Delay(TimeSpan.FromSeconds(3)));
        _oldForwarder.Dispose();
        _tray?.Dispose();
        // Скачанное обновление ставим и при обычном выходе, но программу тогда не открываем
        try { if (_downloaded && install) Install.Begin(restart); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { Log(Topic.Common, "Обновление не запустилось: " + e.Message); }
        Application.Current.Shutdown(code);
    }
}

/// <summary>До подключения: любой запрос — «вход не выполнен».</summary>
public sealed class NoTelegram : F.ITelegram, D.ITelegram
{
    private static Exception No => new LoginRequiredException();
    public Task Reconnect() => throw No;
    public Task<MessageBase[]> History(InputPeer peer, int offsetId, DateTime offsetDate, int addOffset, int limit) => throw No;
    public Task<MessageBase[]> History(InputPeer peer, int offsetId, int addOffset, int limit) => throw No;
    public Task<int> Count(InputPeer peer) => throw No;
    public Task<MessageBase[]> ById(InputPeer peer, int[] ids) => throw No;
    public Task<UpdatesBase> Forward(InputPeer from, int[] ids, long[] randomIds, InputPeer to, bool dropAuthor, int? replyTo) => throw No;
    public Task<Dictionary<long, int>> Forward(InputPeer from, int[] ids, long[] randomIds, InputPeer to, bool dropAuthor) => throw No;
    public Task<UpdatesBase> SendText(InputPeer to, string text, MessageEntity[] entities, long randomId, int? replyTo, bool invertMedia) => throw No;
    public Task<UpdatesBase> SendMedia(InputPeer to, InputMedia media, string text, MessageEntity[] entities, long randomId, int? replyTo, bool invertMedia) => throw No;
    public Task<UpdatesBase> SendAlbum(InputPeer to, InputSingleMedia[] items, int? replyTo) => throw No;
    public Task SendToSelf(string text, long randomId) => throw No;
    public Task MarkRead(InputPeer peer, int maxId) => throw No;
    public Task<int> Delete(InputPeer peer, int[] ids) => throw No;
    Task<F.Chat?> F.ITelegram.Open(InputPeer peer) => throw No;
    Task<D.Chat?> D.ITelegram.Open(InputPeer peer) => throw No;
    public Task<F.Chat?> Resolve(string username) => throw No;
    public Task<long?> ResolveId(string username) => throw No;
    public Task<D.Chat?> CreateChannel(string title, string about) => throw No;
    public Task<Dictionary<long, int>> TopMessages(InputPeer[] peers) => throw No;
    public Task<ChatList> LoadChats(IRequests via) => throw No;
    public Task<long> SelfId() => throw No;
    public Task<F.LoadedSubscriptions> LoadSubscriptions(IRequests via) => throw No;
    public Task<DateTime?> JoinedGroup(long chatId) => throw No;
    public Task<DialogFilterBase?[]> Filters() => throw No;
    public Task SaveFilter(DialogFilterBase filter) => throw No;
    public Task<bool> Premium() => throw No;
    public Task<byte[]?> Thumb(Message message) => throw No;
}
