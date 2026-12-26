using System.Windows.Documents;
using System.Windows.Media;

namespace Hub.App;

/// <summary>Общий журнал: время, вкладка, текст. Можно оставить строки одной вкладки.</summary>
public sealed class Journal : DockPanel
{
    private const int MaxLines = 400;   // всё остальное в файле журнала; больше строк заметно тормозят окно
    private sealed record Line(DateTime At, Topic Topic, string Text);
    private readonly Queue<Line> _lines = new();
    private readonly RichTextBox _box = new()
    {
        IsReadOnly = true, IsUndoEnabled = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MinHeight = 90, Padding = new(8, 6, 8, 6),
        VerticalContentAlignment = VerticalAlignment.Top,
    };
    private Topic? _only;
    private bool _follow = true;   // журнал стоит на последней строке и едет за новыми

    public Journal()
    {
        var filter = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (name, topic) in ((string, Topic?)[])[("Всё", null), ("Пересылка", Topic.Forward), ("Дубликаты", Topic.Dedup), ("Подписки", Topic.Chats)])
        {
            var b = new RadioButton { Content = name, IsChecked = topic == null, GroupName = "journal", Style = Styles.Segment, FontSize = 13 };
            b.Checked += (_, _) => { _only = topic; Rebuild(); };
            filter.Children.Add(b);
        }
        var frame = new Border { Child = filter, CornerRadius = new(5), BorderThickness = new(1), Padding = new(1) };
        frame.SetResourceReference(Border.BorderBrushProperty, "ControlStrokeColorDefaultBrush");
        var head = new DockPanel { Margin = new(0, 6, 0, 6) };
        SetDock(frame, Dock.Right);
        head.Children.Add(frame);
        head.Children.Add(Ui.Text("Журнал", 15, true));
        SetDock(head, Dock.Top);
        Children.Add(head);
        Children.Add(_box);
        _box.Document = new() { PagePadding = new(0), FontFamily = new("Segoe UI"), TextAlignment = TextAlignment.Left };
        _box.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) =>
        {
            // Прокрутил человек — запоминаем, где он; изменился размер окна или текста — остаёмся в конце, если были там
            if (e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0) _follow = e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 4;
            else if (_follow) _box.ScrollToEnd();
        }));
    }

    public double TextSize
    {
        get => _box.FontSize;
        set { if (_box.Document.FontSize != value) { (_box.FontSize, _box.Document.FontSize) = (value, value); Rebuild(); } }
    }

    public void Add(Topic topic, string text)
    {
        var line = new Line(DateTime.Now, topic, text);
        _lines.Enqueue(line);
        var shown = Shown(line);
        if (_lines.Count > MaxLines)
        {
            var old = _lines.Dequeue();
            if (Shown(old) && _box.Document.Blocks.FirstBlock is { } first)
            {
                var (offset, height) = (_box.VerticalOffset, _box.ExtentHeight);
                _box.Document.Blocks.Remove(first);
                if (!_follow) { _box.UpdateLayout(); _box.ScrollToVerticalOffset(offset - (height - _box.ExtentHeight)); }   // человек читает строки выше: оставляем их на месте
            }
        }
        if (!shown) return;
        _box.Document.Blocks.Add(Row(line));
        if (_follow) _box.ScrollToEnd();
    }

    /// <summary>Окно снова открыли: показываем последнее.</summary>
    public void ToLastLine()
    {
        _follow = true;
        Dispatcher.BeginInvoke(_box.ScrollToEnd, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private bool Shown(Line l) => _only is not { } t || l.Topic == t;

    private void Rebuild()
    {
        _box.Document.Blocks.Clear();
        _box.Document.Blocks.AddRange(_lines.Where(Shown).Select(Row).ToList());
        ToLastLine();
    }

    /// <summary>Время и вкладка стоят своими столбцами слева, длинный текст переносится под себя.</summary>
    private Paragraph Row(Line l)
    {
        var em = _box.Document.FontSize;
        TextBlock Mark(string text, double width, string brush)
        {
            var t = Ui.Text(text, em, brush: brush);
            (t.Width, t.TextWrapping) = (width, TextWrapping.NoWrap);
            return t;
        }
        var (time, topic) = (em * 3.3, em * 6.4);
        var marks = new StackPanel { Orientation = Orientation.Horizontal, Children =
        {
            Mark($"{l.At:HH:mm}", time, "TextFillColorTertiaryBrush"),
            Mark(l.Topic.Title(), topic, l.Topic switch { Topic.Forward => "AccentTextFillColorPrimaryBrush", Topic.Dedup => "SystemFillColorCautionBrush", _ => "TextFillColorTertiaryBrush" }),
        } };
        return new(new InlineUIContainer(marks) { BaselineAlignment = BaselineAlignment.TextBottom }) { Margin = new(time + topic, 1, 0, 1), TextIndent = -(time + topic), Inlines = { new Run(l.Text) } };
    }
}
