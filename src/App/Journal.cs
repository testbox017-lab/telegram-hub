using System.Windows.Documents;
using System.Windows.Media;

namespace Hub.App;

/// <summary>Общий журнал: время, вкладка, текст. Можно оставить строки одной вкладки.</summary>
public sealed class Journal : DockPanel
{
    private const int MaxLines = 1000;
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
        foreach (var (name, topic) in ((string, Topic?)[])[("Всё", null), ("Пересылка", Topic.Forward), ("Дубликаты", Topic.Dedup)])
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
        _box.Document = new() { PagePadding = new(0) };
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
        set { if (_box.FontSize != value) { _box.FontSize = value; Rebuild(); } }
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

    /// <summary>Строка — таблица из трёх столбцов: длинный текст переносится под себя, а выделение и копирование работают как обычно.</summary>
    private Table Row(Line l)
    {
        static TableCell Cell(string text, string? brush)
        {
            var p = new Paragraph(new Run(text)) { Margin = new(0) };
            if (brush != null) p.SetResourceReference(TextElement.ForegroundProperty, brush);
            return new TableCell(p) { Padding = new(0, 1, 0, 1) };
        }
        var t = new Table { CellSpacing = 0, Margin = new(0) };
        var em = _box.FontSize;
        foreach (var width in (GridLength[])[new(em * 3.3), new(em * 6.4), new(1, GridUnitType.Star)]) t.Columns.Add(new() { Width = width });
        t.RowGroups.Add(new() { Rows = { new() { Cells =
        {
            Cell($"{l.At:HH:mm}", "TextFillColorTertiaryBrush"),
            Cell(l.Topic.Title(), l.Topic switch { Topic.Forward => "AccentTextFillColorPrimaryBrush", Topic.Dedup => "SystemFillColorCautionBrush", _ => "TextFillColorTertiaryBrush" }),
            Cell(l.Text, null),
        } } } });
        return t;
    }
}
