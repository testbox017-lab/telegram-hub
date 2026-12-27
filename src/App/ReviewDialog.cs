using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Hub.App;

/// <summary>Найденное с картинками: что удалить, а что оставить. Само окно ничего не удаляет, только сохраняет отметки.</summary>
public static class ReviewDialog
{
    private const int PageSize = 20;

    /// <summary>Загрузка картинок; в снимках экранов — поддельная.</summary>
    public delegate Task Loader(IReadOnlyList<int> ids, Action<int, byte[]?, D.Picture> show, Action<string> note, CancellationToken ct);

    public static void Show(Window owner, Shell shell, D.Review review) =>
        Build(owner, shell, review, (ids, show, note, ct) => shell.DedupEngine.Thumbs(review.Chat, ids, show, note, ct)).ShowDialog();

    public static Window Build(Window owner, Shell shell, D.Review review, Loader load)
    {
        Window w = null!;
        var pictures = new Dictionary<int, (BitmapSource? Image, D.Picture Kind)>();
        var tiles = new Dictionary<int, Action>();
        var stop = new CancellationTokenSource();
        var (page, changed) = (0, false);
        var pages = Math.Max(1, (review.Groups.Count + PageSize - 1) / PageSize);
        var column = new StackPanel();
        var scroll = Ui.Scroll(column);
        var (info, where, waiting) = (Ui.Text(""), Ui.Text(""), Ui.Small(""));
        Button back = null!, next = null!;

        IEnumerable<D.ReviewGroup> OnPage() => review.Groups.Skip(page * PageSize).Take(PageSize);
        List<D.ReviewItem> Shown(D.ReviewGroup g) => review.Shown(g);
        var visible = review.Groups.SelectMany(Shown).ToList();
        List<D.ReviewItem> Parts(IEnumerable<D.ReviewGroup> groups) => [.. groups.SelectMany(Shown).Where(i => i.AlbumPart && !i.Delete)];
        // Кнопки с числом: сколько ещё можно отметить
        var marks = new List<(Button Button, string Name, Func<int> Count)>();
        string Left()
        {
            var kept = visible.Count(i => i.Kept && !i.Delete);
            return kept > 0 ? $"\nКнопки не отмечают: вы решили оставить {kept}. Их можно отметить вручную." : "";
        }
        void Count()
        {
            var unseen = review.UnseenToDelete;
            info.Text = $"Отмечено к удалению: {review.ToDelete}" + (unseen > 0 ? $", из них в этом окне не видно: {unseen}" : "") + (review.Hidden > 0 ? $". Ещё групп: {review.Hidden}, они здесь не показаны" : "") + Left();
            foreach (var (b, name, count) in marks)
            {
                var n = count();
                (b.Content, b.IsEnabled) = ($"{name} ({n})", n > 0);
            }
        }

        void Fill()
        {
            stop.Cancel();
            stop = new();
            column.Children.Clear();
            tiles.Clear();
            foreach (var g in OnPage())
            {
                g.Seen = true;
                var row = Ui.Row(Shown(g).Select(Tile));
                var card = Ui.Column(Ui.Text(g.Title, 14, true).With(bottom: 6), row);
                if (g.Items.Count > Shown(g).Count) card.Children.Add(Ui.Small($"И ещё копий: {g.Items.Count - Shown(g).Count}, они здесь не показаны."));
                column.Children.Add(Ui.Card(card).With(bottom: 10));
            }
            scroll.ScrollToTop();
            where.Text = $"Страница {page + 1} из {pages}";
            (back.IsEnabled, next.IsEnabled) = (page > 0, page + 1 < pages);
            Count();
            _ = Load(stop.Token);
        }

        FrameworkElement Tile(D.ReviewItem i)
        {
            var image = new Image { Width = 160, Height = 160, Stretch = Stretch.Uniform };
            var none = Ui.Small("загружаю…");
            none.HorizontalAlignment = HorizontalAlignment.Center;
            var frame = new Border { CornerRadius = new(6), Width = 164, Height = 164, Child = new Grid { Children = { none, image } }, BorderThickness = new(2) };
            frame.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
            var check = new CheckBox { Content = i.Locked ? "останется" : "удалить", IsChecked = !i.Locked && i.Delete, IsEnabled = !i.Locked, FontSize = 14, MinWidth = 0 };
            void Frame() => frame.SetResourceReference(Border.BorderBrushProperty, i.Delete ? "SystemFillColorCriticalBrush" : i.Locked && !i.Guarded ? "SystemFillColorSuccessBrush" : "ControlStrokeColorDefaultBrush");
            void Set(bool on)
            {
                if (on) i.Delete = true; else review.Unmark(i);
                (check.IsChecked, changed) = (on, true);
                Frame();
                w.Dispatcher.BeginInvoke(Count, System.Windows.Threading.DispatcherPriority.Background);   // в большом отчёте счёт заметен: сначала рамка
            }
            check.Click += (_, _) => Set(check.IsChecked == true);
            if (!i.Locked)
            {
                frame.Cursor = System.Windows.Input.Cursors.Hand;
                frame.MouseLeftButtonUp += (_, _) => Set(!i.Delete);
            }
            Frame();
            var link = i.Link.StartsWith("https://") ? Ui.Link("открыть", i.Link) : Ui.Small($"№ {i.Id}");
            link.VerticalAlignment = VerticalAlignment.Center;
            var line = new DockPanel { Width = 164 };
            DockPanel.SetDock(link, Dock.Right);
            line.Children.Add(link);
            line.Children.Add(check);
            var note = Ui.Small(string.Join("\n", ((string[])[i.Note, i.Info]).Where(s => s != "")));
            (note.Width, note.Height, note.TextTrimming, note.ToolTip) = (164, 34, TextTrimming.CharacterEllipsis, note.Text == "" ? null : note.Text);
            note.VerticalAlignment = VerticalAlignment.Top;
            void Picture()
            {
                if (!pictures.TryGetValue(i.Id, out var p)) return;
                image.Source = p.Image;
                none.Text = p.Image != null ? "" : p.Kind switch { D.Picture.Gone => "уже удалено", D.Picture.Small => "пока не загрузилась", _ => "без картинки" };
            }
            tiles[i.Id] = Picture;
            Picture();
            return Ui.Column(frame, line, note).With(right: 12, bottom: 6);
        }

        async Task Load(CancellationToken ct)
        {
            waiting.Text = "";
            // Крошечное превью не в счёт: картинку получше попросим снова
            var ids = OnPage().SelectMany(Shown).Select(i => i.Id).Where(i => !pictures.TryGetValue(i, out var p) || p.Kind == D.Picture.Small).ToList();
            if (ids.Count == 0) return;
            try
            {
                await Task.Run(() => load(ids, (id, bytes, kind) =>
                {
                    var image = Decode(bytes);
                    w.Dispatcher.BeginInvoke(() =>
                    {
                        pictures[id] = (image, kind);
                        if (tiles.TryGetValue(id, out var show)) show();
                    });
                }, text => w.Dispatcher.BeginInvoke(() => { if (!ct.IsCancellationRequested) waiting.Text = text; }), ct), ct);
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { shell.Dedup.Say($"Картинки не загрузились: {D.Errors.Text(e)}."); }
        }

        void Go(int by) { page += by; Fill(); }
        void Mark(bool on)
        {
            foreach (var i in OnPage().SelectMany(Shown).Where(i => !i.Locked && (!on || i.Note == "")))
                if (on) i.Delete = true; else review.Unmark(i);
            changed = true;
            Fill();
        }

        Button MarkButton(string name, Func<int> count, Action mark, string tip)
        {
            var b = Ui.Button("", () =>
            {
                mark();
                changed = true;
                var at = scroll.VerticalOffset;
                Fill();
                scroll.ScrollToVerticalOffset(at);
            }, tip: tip);
            ToolTipService.SetShowOnDisabled(b, true);
            marks.Add((b, name, count));
            return b;
        }
        // Подпись и две кнопки
        WrapPanel Marks(string what, Button first, Button second)
        {
            var text = Ui.Text(what).With(right: 10, bottom: 8);
            text.Width = 270;
            return Ui.Row(text, first, second);
        }
        WrapPanel MarkRow(string what, Func<IEnumerable<D.ReviewGroup>, List<D.ReviewItem>> items, string tip)
        {
            Button On(string name, Func<IEnumerable<D.ReviewGroup>> groups) =>
                MarkButton(name, () => items(groups()).Count, () => { foreach (var i in items(groups())) i.Delete = true; }, tip);
            return Marks(what, On("На странице", OnPage), On("На всех страницах", () => review.Groups));
        }
        Button SafeButton(string name, Func<int> count, Action mark, string tip) =>
            MarkButton(name, count, mark,
                tip + "\nОтмечается во всём отчёте, даже то, чего в этом окне не видно. Перед удалением подписи сверяются ещё раз.");

        back = Ui.Button("← Назад", () => Go(-1));
        next = Ui.Button("Дальше →", () => Go(1));
        var hint = Ui.Text(review.Similar
            ? "Это похожие, а не одинаковые фото. Нажмите на те, которые нужно удалить: они станут с красной рамкой. В каждой группе останется хотя бы одно."
            : "С красной рамкой то, что удалится, с зелёной оригинал, он останется. Нажмите на картинку, чтобы оставить её. Оставленное не удалится и после новых проверок.");
        var bar = new DockPanel { Margin = new(0, 8, 0, 0) };
        var left = Ui.Row(back, next, where.With(right: 16, bottom: 8), Ui.Button("Снять отметки на странице", () => Mark(false)));
        if (!review.Similar) left.Children.Add(Ui.Button("Отметить всё на странице", () => Mark(true), tip: "Кроме сообщений со своей подписью и частей альбомов"));
        bar.Children.Add(review.Similar ? left : Ui.Column(left,
            Marks("Отметить, где текст не пропадёт:",
                SafeButton("Дубли и целые альбомы", () => review.TextSafe(false).Count, () => review.MarkTextSafe(false), "Дубли со своей подписью, если точно такая же подпись есть у копии, которая останется."),
                SafeButton("Части альбомов", () => review.TextSafe(true).Count, () => review.MarkTextSafe(true), "Повторившиеся части неполных альбомов, у которых подписи нет или такая же остаётся у другой копии.\nОт такого альбома останутся только неповторившиеся сообщения.")),
            Marks("Отметить, где разница в ссылке:",
                SafeButton("Текст тот же", () => review.LinkSafe(false).Count, () => review.MarkLinkSafe(false), "Подпись отличается от остающейся только ссылкой, @именем или пробелами. Ссылка из удалённой копии пропадёт."),
                SafeButton("Одни ссылки без текста", () => review.LinkSafe(true).Count, () => review.MarkLinkSafe(true), "В подписи только ссылки и @имена. Они пропадут: если по ним вы находите первоисточник, не отмечайте.")),
            MarkRow("Отметить дубли со своей подписью:", review.Captions, "Дубли, которые отличаются только подписью. Их текст удалится вместе с ними.\nАльбом отмечается, только если он повторился целиком, и сразу весь: даже те его части, которые в это окно не поместились.\nСнимите отметку с любой его части, и невидимые тоже останутся."),
            MarkRow("Отметить части альбомов:", Parts, "Дубли из альбомов, которые повторились не целиком.\nПосле удаления от такого альбома останутся только неповторившиеся сообщения.")));
        var body = new DockPanel();
        foreach (var (e, d) in ((FrameworkElement, Dock)[])[(hint.With(bottom: 10), Dock.Top), (info.With(top: 4), Dock.Bottom), (waiting.With(top: 4), Dock.Bottom), (bar, Dock.Bottom)]) { DockPanel.SetDock(e, d); body.Children.Add(e); }
        body.Children.Add(scroll);

        bool Save()
        {
            try { shell.DedupEngine.SaveReview(review); changed = false; return true; }
            catch (Exception e) when (e is SaveException or BrokenFileException) { Ui.Warn(w, e.Message); return false; }
        }
        // Для похожих и сам просмотр — решение: отметки программы на показанных страницах становятся отметками человека
        var ok = Ui.Button("Сохранить отметки", () => { if (Save()) { shell.Dedup.Say($"Отметки сохранены, к удалению: {review.ToDelete}."); w.Close(); } }, true);
        w = Ui.Dialog(owner, $"{(review.Similar ? "Похожие фото" : "Найденные дубли")}: {review.Chat.Title}", 980, 760, body, ok, Ui.Button("Закрыть", () => w.Close()));
        w.Closing += (_, e) =>
        {
            if (changed && !shell.Quitting && !Ui.Ask(w, "Закрыть без сохранения отметок?")) { e.Cancel = true; return; }
            stop.Cancel();
        };
        w.Loaded += (_, _) => Fill();
        return w;
    }

    private static BitmapSource? Decode(byte[]? bytes)
    {
        if (bytes == null) return null;
        try
        {
            var b = new BitmapImage();
            b.BeginInit();
            (b.CacheOption, b.DecodePixelWidth, b.StreamSource) = (BitmapCacheOption.OnLoad, 320, new MemoryStream(bytes));
            b.EndInit();
            b.Freeze();
            return b;
        }
        catch (Exception e) when (e is NotSupportedException or FileFormatException or IOException or ArgumentException) { return null; }   // например, WebP без кодека
    }
}
