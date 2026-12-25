using System.Windows.Controls.Primitives;

namespace Hub.App;

/// <summary>Содержимое вкладки: карточки, строка режима, кнопки, состояние и полоса.</summary>
public abstract class Pane
{
    protected readonly Shell Shell;
    private readonly Lane _lane;
    private readonly TextBlock _status = Ui.Text("");
    private readonly ProgressBar _bar = new() { Maximum = 1, Height = 6 };
    protected readonly TextBlock Mode = Ui.Small("");
    protected readonly Button StopButton;
    public StackPanel Root { get; } = new();

    protected Pane(Shell shell, Lane lane)
    {
        (Shell, _lane) = (shell, lane);
        StopButton = B(null, "Стоп", () => { _lane.Stop(); SetStatus(null, "Останавливаю: жду ответа Telegram…"); });
        (_status.TextTrimming, _status.TextWrapping) = (TextTrimming.CharacterEllipsis, TextWrapping.NoWrap);   // высота окна не прыгает
        Mode.TextWrapping = TextWrapping.NoWrap;
        Mode.TextTrimming = TextTrimming.CharacterEllipsis;
    }

    protected bool Free => Shell.Ready && !_lane.Busy;
    protected Window Window => Shell.Window;

    protected void Build(UIElement cards, IEnumerable<UIElement> buttons, IEnumerable<Control> menu)
    {
        var popup = new ContextMenu();
        foreach (var item in menu) popup.Items.Add(item);
        Button more = null!;
        more = B(null, "Ещё ▾", () =>
        {
            (popup.PlacementTarget, popup.Placement) = (more, PlacementMode.Bottom);
            popup.IsOpen = true;
        });
        more.Margin = new(0, 0, 0, 8);
        more.VerticalAlignment = VerticalAlignment.Top;
        var actions = new DockPanel();
        DockPanel.SetDock(more, Dock.Right);
        actions.Children.Add(more);
        actions.Children.Add(Ui.Row([.. buttons, StopButton]));
        foreach (var e in (UIElement[])[cards, Mode.With(top: 8, left: 2), actions.With(top: 12), _status.With(top: 4, bottom: 6, left: 2), _bar.With(bottom: 8)]) Root.Children.Add(e);
    }

    protected static Button B(List<Control>? group, string text, Action click, bool accent = false, string? tip = null)
    {
        var b = Ui.Button(text, click, accent, tip);
        ToolTipService.SetShowOnDisabled(b, true);
        group?.Add(b);
        return b;
    }

    protected static MenuItem M(List<Control>? group, string text, Action click, string? tip = null)
    {
        var m = new MenuItem { Header = text, ToolTip = tip };
        ToolTipService.SetShowOnDisabled(m, true);
        m.Click += (_, _) => click();
        group?.Add(m);
        return m;
    }

    /// <summary>Карточка чата: подпись, название, две строки сведений и «Выбрать…». Высота одна в любом режиме: длинное обрезается и видно целиком в подсказке.</summary>
    protected static Border Card(string head, TextBlock title, TextBlock info, Button pick, params UIElement[] choice)
    {
        foreach (var t in (TextBlock[])[title, info]) (t.TextTrimming, t.TextWrapping) = (TextTrimming.CharacterEllipsis, TextWrapping.NoWrap);
        info.MinHeight = 34;
        info.VerticalAlignment = VerticalAlignment.Top;
        pick.Margin = new(12, 0, 0, 0);
        pick.VerticalAlignment = VerticalAlignment.Center;
        var row = new DockPanel();
        DockPanel.SetDock(pick, Dock.Right);
        row.Children.Add(pick);
        row.Children.Add(Ui.Column(title.With(bottom: 2), info));
        var line = new StackPanel { Orientation = Orientation.Horizontal, MinHeight = 34 };
        foreach (var e in (UIElement[])[Ui.Small(head), .. choice]) line.Children.Add(e);
        return Ui.Card(Ui.Column(line, row));
    }

    public virtual void Refresh()
    {
        Mode.ToolTip = Mode.Text;
        _bar.Visibility = _lane.Running || Shell.Common.Running ? Visibility.Visible : Visibility.Hidden;
        StopButton.IsEnabled = _lane.Running;
    }

    /// <param name="fraction">null — сколько осталось, неизвестно: полоса остаётся как была</param>
    public void SetStatus(double? fraction, string text)
    {
        if (fraction is { } f) _bar.Value = f;
        if (text != "") _status.Text = text;
    }

    public void EndJob() => SetStatus(0, Shell.Ready ? "Готово к работе." : "Вход в Telegram не выполнен.");
}
