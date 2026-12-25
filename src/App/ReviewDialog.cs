using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Hub.App;

/// <summary>Найденное с картинками: что удалить, а что оставить. Само окно ничего не удаляет, только сохраняет отметки.</summary>
public static class ReviewDialog
{
    private const int PageSize = 20;
    private const int MaxTiles = 60;   // у одной ссылки или картинки бывают сотни копий

    /// <summary>Загрузка картинок; в снимках экранов — поддельная.</summary>
    public delegate Task Loader(IReadOnlyList<int> ids, Action<int, byte[]?, bool> show, CancellationToken ct);

    public static void Show(Window owner, Shell shell, D.Review review) =>
        Build(owner, shell, review, (ids, show, ct) => shell.DedupEngine.Thumbs(review.Chat, ids, show, ct)).ShowDialog();

    public static Window Build(Window owner, Shell shell, D.Review review, Loader load)
    {
        Window w = null!;
        var pictures = new Dictionary<int, (BitmapSource? Image, bool Gone)>();
        var tiles = new Dictionary<int, Action>();
        var stop = new CancellationTokenSource();
        var (page, changed) = (0, false);
        var pages = Math.Max(1, (review.Groups.Count + PageSize - 1) / PageSize);
        var column = new StackPanel();
        var scroll = Ui.Scroll(column);
        var (info, where) = (Ui.Text(""), Ui.Text(""));
        Button back = null!, next = null!, captions = null!, allCaptions = null!;

        IEnumerable<D.ReviewGroup> OnPage() => review.Groups.Skip(page * PageSize).Take(PageSize);
        List<D.ReviewItem> Shown(D.ReviewGroup g) => review.Similar ? g.Items : [.. g.Items.Take(MaxTiles)];
        // Альбом отмечаем только целиком: он может лежать на двух страницах, а может и не поместиться в просмотр
        var visible = review.Groups.SelectMany(Shown).ToList();
        var albums = visible.Where(i => i.Album.Count > 0).ToLookup(i => i.Album.Id);
        bool Fits(D.ReviewItem i) => i.Album.Count == 0 || albums[i.Album.Id].Count() == i.Album.Count;
        List<D.ReviewItem> Captions(IEnumerable<D.ReviewGroup> groups) =>
            [.. groups.SelectMany(Shown).Where(i => i.OwnCaption && Fits(i)).SelectMany(i => i.Album.Count == 0 ? [i] : albums[i.Album.Id]).Distinct().Where(i => !i.Delete)];
        string Left()
        {
            var why = visible.Where(i => !i.Delete).Select(i => i.OwnCaption && !Fits(i) ? "из альбомов, которые не поместились в просмотр" : i.Skipped).Where(s => s != "").GroupBy(s => s).Select(g => $"{g.Count()} {g.Key}");
            return string.Join(", ", why) is { Length: > 0 } s ? $"\nСо своей подписью, но кнопки их не отметят: {s}. Отметить можно вручную." : "";
        }
        void Count()
        {
            info.Text = $"Отмечено к удалению: {review.ToDelete}" + (review.Hidden > 0 ? $". Ещё групп: {review.Hidden}, они здесь не показаны" : "") + Left();
            if (review.Similar) return;
            foreach (var (b, name, n) in ((Button, string, int)[])[(captions, "На странице", Captions(OnPage()).Count), (allCaptions, "На всех страницах", Captions(review.Groups).Count)])
                (b.Content, b.IsEnabled) = ($"{name} ({n})", n > 0);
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
                if (g.Items.Count > Shown(g).Count) card.Children.Add(Ui.Small($"И ещё копий: {g.Items.Count - Shown(g).Count}. Их отметки не изменятся."));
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
            void Frame() => frame.SetResourceReference(Border.BorderBrushProperty, i.Delete ? "SystemFillColorCriticalBrush" : i.Locked ? "SystemFillColorSuccessBrush" : "ControlStrokeColorDefaultBrush");
            void Set(bool on)
            {
                (i.Delete, check.IsChecked, changed) = (on, on, true);
                Frame();
                Count();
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
                none.Text = p.Image != null ? "" : p.Gone ? "уже удалено" : "без картинки";
            }
            tiles[i.Id] = Picture;
            Picture();
            return Ui.Column(frame, line, note).With(right: 12, bottom: 6);
        }

        async Task Load(CancellationToken ct)
        {
            var ids = OnPage().SelectMany(Shown).Select(i => i.Id).Where(i => !pictures.ContainsKey(i)).ToList();
            if (ids.Count == 0) return;
            try
            {
                await Task.Run(() => load(ids, (id, bytes, gone) =>
                {
                    var image = Decode(bytes);
                    w.Dispatcher.BeginInvoke(() =>
                    {
                        pictures[id] = (image, gone);
                        if (tiles.TryGetValue(id, out var show)) show();
                    });
                }, ct), ct);
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { shell.Dedup.Say($"Картинки не загрузились: {D.Errors.Text(e)}."); }
        }

        void Go(int by) { page += by; Fill(); }
        void Mark(bool on)
        {
            foreach (var i in OnPage().SelectMany(Shown).Where(i => !i.Locked && (!on || i.Note == ""))) i.Delete = on;
            changed = true;
            Fill();
        }

        void MarkCaptions(IEnumerable<D.ReviewGroup> groups)
        {
            foreach (var i in Captions(groups)) i.Delete = true;
            changed = true;
            var at = scroll.VerticalOffset;
            Fill();
            scroll.ScrollToVerticalOffset(at);
        }

        back = Ui.Button("← Назад", () => Go(-1));
        next = Ui.Button("Дальше →", () => Go(1));
        var hint = Ui.Text(review.Similar
            ? "Это похожие, а не одинаковые фото. Нажмите на те, которые нужно удалить: они станут с красной рамкой. В каждой группе останется хотя бы одно."
            : "С красной рамкой то, что удалится, с зелёной оригинал, он останется. Нажмите на картинку, чтобы оставить её. Оставленное не удалится и после новых проверок.");
        var bar = new DockPanel { Margin = new(0, 8, 0, 0) };
        var left = Ui.Row(back, next, where.With(right: 16, bottom: 8), Ui.Button("Снять отметки на странице", () => Mark(false)));
        if (!review.Similar)
        {
            const string tip = "Ставит отметки у дублей, которые отличаются только подписью. Их текст удалится вместе с ними.\nАльбом отмечает, только если он повторился целиком. То, что вы решили оставить, не отмечает.";
            left.Children.Add(Ui.Button("Отметить всё на странице", () => Mark(true), tip: "Кроме сообщений со своей подписью и частей альбомов"));
            captions = Ui.Button("", () => MarkCaptions(OnPage()), tip: tip);
            allCaptions = Ui.Button("", () => MarkCaptions(review.Groups), tip: tip);
            foreach (var b in (Button[])[captions, allCaptions]) ToolTipService.SetShowOnDisabled(b, true);
        }
        bar.Children.Add(review.Similar ? left : Ui.Column(left, Ui.Row(Ui.Text("Отметить дубли со своей подписью:").With(right: 10, bottom: 8), captions, allCaptions)));
        var body = new DockPanel();
        foreach (var (e, d) in ((FrameworkElement, Dock)[])[(hint.With(bottom: 10), Dock.Top), (info.With(top: 4), Dock.Bottom), (bar, Dock.Bottom)]) { DockPanel.SetDock(e, d); body.Children.Add(e); }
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
