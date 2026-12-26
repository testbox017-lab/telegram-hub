using System.Diagnostics;

namespace Hub.App;

/// <summary>Главное окно: шапка, две вкладки и общий журнал.</summary>
public sealed class MainWindow : Window
{
    private readonly Shell _shell;
    private readonly ForwardPane _forward;
    private readonly DedupPane _dedup;
    private readonly TextBlock _news = Ui.Text(""), _account = Ui.Text("", 14, brush: "TextFillColorSecondaryBrush");
    private readonly Border _newsCard;
    private readonly Button _login, _update, _chats;
    private readonly RadioButton _forwardTab, _dedupTab;
    private readonly UIElement _dot = Styles.Dot(), _forwardDot = Styles.Dot(), _dedupDot = Styles.Dot();
    private readonly (Border Badge, TextBlock Text) _found = Styles.Badge();
    private bool _minimized;

    public Journal Journal { get; } = new();

    public MainWindow(Shell shell)
    {
        _shell = shell;
        (Title, Width, Height, MinWidth, MinHeight) = (Program.Title, 920, 760, 780, 600);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _login = Ui.Button("Войти в Telegram", _shell.AskKeysAndConnect, true);
        _update = Ui.Button("Обновить", _shell.UpdateNow, true);
        var newsRow = new DockPanel();
        DockPanel.SetDock(_update, Dock.Right);
        newsRow.Children.Add(_update.With(left: 12));
        newsRow.Children.Add(_news);
        _newsCard = Ui.Card(newsRow).With(bottom: 10);
        _newsCard.SetResourceReference(Border.BorderBrushProperty, "AccentFillColorDefaultBrush");

        _chats = Ui.Button("Мои подписки…", () => SubscriptionsDialog.Show(this, _shell), tip: "Куда вы вступили сегодня или недавно. Отмеченное можно добавить в папку Telegram");

        // Шрифт строки заголовка задаёт Windows, поэтому крупное название — в самом окне
        var name = new StackPanel { Orientation = Orientation.Horizontal };
        var version = Ui.Text($"версия {Program.Version}", 14, brush: "TextFillColorSecondaryBrush");
        version.VerticalAlignment = VerticalAlignment.Bottom;
        name.Children.Add(Ui.Text("Telegram", 24, true));
        name.Children.Add(version.With(left: 12, bottom: 4));
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var e in (UIElement[])[_dot, _account.With(left: 8, right: 16), _login.With(right: 8), _chats.With(right: 8), Ui.Button("Настройки…", () => SettingsDialog.Show(this, _shell)).With()]) right.Children.Add(e);
        var head = new DockPanel();
        DockPanel.SetDock(right, Dock.Right);
        head.Children.Add(right);
        head.Children.Add(name);

        _forward = new(shell);
        _dedup = new(shell);
        RadioButton Tab(string text, bool dedup, params UIElement[] marks)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Children = { Ui.Text(text, 16) } };
            foreach (FrameworkElement m in marks) row.Children.Add(m.With(left: 9));
            var b = new RadioButton { Content = row, Style = Styles.Tab, GroupName = "tabs", IsChecked = shell.Cfg.DedupTab == dedup };
            b.Checked += (_, _) => { _shell.Cfg.DedupTab = dedup; ShowTab(); };
            return b;
        }
        _forwardTab = Tab("Пересылка", false, _forwardDot);
        _dedupTab = Tab("Дубликаты", true, _dedupDot, _found.Badge);
        var tabs = new Border { Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { _forwardTab, _dedupTab } }, BorderThickness = new(0, 0, 0, 1) };
        tabs.SetResourceReference(Border.BorderBrushProperty, "DividerStrokeColorDefaultBrush");

        var dock = new DockPanel { Margin = new(18, 14, 18, 18) };
        // Обе вкладки лежат друг на друге: высота одна, и журнал при переключении не прыгает
        var top = Ui.Column(head.With(bottom: 8), _newsCard, tabs.With(bottom: 12), new Grid { Children = { _forward.Root, _dedup.Root } });
        DockPanel.SetDock(top, Dock.Top);
        dock.Children.Add(top);
        dock.Children.Add(Journal);
        Content = dock;

        // Окно снова открыли, из трея или свёрнутое: показываем последнее
        IsVisibleChanged += (_, _) => { if (IsVisible) Journal.ToLastLine(); };
        StateChanged += (_, _) =>
        {
            if (_minimized && WindowState != WindowState.Minimized) Journal.ToLastLine();
            _minimized = WindowState == WindowState.Minimized;
        };
        Closing += (_, e) =>
        {
            if (!_shell.HideInsteadOfClose()) return;
            e.Cancel = true;
            Hide();
        };
        ShowTab();
        EndJob(Topic.Common);
    }

    private void ShowTab()
    {
        var dedup = _shell.Cfg.DedupTab;
        (_forward.Root.Visibility, _dedup.Root.Visibility) = (dedup ? Visibility.Hidden : Visibility.Visible, dedup ? Visibility.Visible : Visibility.Hidden);
        foreach (var (tab, on) in ((RadioButton, bool)[])[(_forwardTab, !dedup), (_dedupTab, dedup)])
        {
            var t = (TextBlock)((StackPanel)tab.Content).Children[0];
            t.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
            t.SetResourceReference(TextBlock.ForegroundProperty, on ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");
        }
    }

    /// <summary>Открыть вкладку; для снимков.</summary>
    public void Select(Topic topic) => (topic == Topic.Dedup ? _dedupTab : _forwardTab).IsChecked = true;

    // ---------------------------------------------------------------- состояние

    /// <summary>Сколько дублей отмечено к удалению.</summary>
    public int Found => _dedup.Found;

    public void Refresh()
    {
        static Visibility If(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
        var (ready, cfg) = (_shell.Ready, _shell.Cfg);
        _forward.Refresh();
        _dedup.Refresh();
        Journal.TextSize = Math.Clamp(cfg.LogFontSize, 10, 30);
        _account.Text = ready ? "Вход выполнен" : _shell.Common.Running ? "Подключаюсь…" : "Вход не выполнен";
        _dot.Visibility = If(ready);
        _login.Visibility = If(!ready && !_shell.Common.Running);
        _chats.Visibility = If(ready);
        _login.IsEnabled = !_shell.Common.Busy;
        _forwardDot.Visibility = If(_shell.Forward.Running);
        _dedupDot.Visibility = If(_shell.Dedup.Running);
        _found.Badge.Visibility = If(_dedup.Found > 0);
        _found.Text.Text = _dedup.Found > 999 ? "999+" : $"{_dedup.Found}";
        _update.Visibility = If(!_shell.UpdateWanted && !_shell.AutoUpdateNow);
        _newsCard.Visibility = If(_shell.NewVersion != null);
        _news.Text = $"Есть новая версия {_shell.NewVersion?.Version}." + (_shell.UpdateWanted || _shell.AutoUpdateNow ? " Поставлю её, как только программа освободится." : "");
    }

    private IEnumerable<Pane> Panes(Topic t) => t switch { Topic.Forward => [_forward], Topic.Dedup => [_dedup], Topic.Chats => [], _ => [_forward, _dedup] };

    public void EndJob(Topic topic)
    {
        foreach (var p in Panes(topic)) p.EndJob();
        Refresh();
    }

    public void SetStatus(Topic topic, double? fraction, string text) { foreach (var p in Panes(topic)) p.SetStatus(fraction, text); }
    public void Post(Action action) => Dispatcher.BeginInvoke(action);

    // ---------------------------------------------------------------- файлы

    public void OpenLog()
    {
        if (File.Exists(_shell.LogPath)) Process.Start(new ProcessStartInfo("notepad.exe") { ArgumentList = { _shell.LogPath } });
    }

    public void Open(string path)
    {
        try { if (File.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception e) { Ui.Warn(this, $"Файл не открылся: {e.Message}\n{path}"); }
    }
}
