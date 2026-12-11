using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Longhand.Services;
using Windows.Foundation;
using Windows.Graphics.Printing;
using Windows.UI.Core;
using Windows.UI.Input.Inking;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Printing;
using Windows.UI.Xaml.Shapes;

namespace Longhand;

/// <summary>
/// Saving the open page as a PDF: the button (or Ctrl+P) opens Windows' print dialog, where Microsoft Print to PDF is one of the
/// printers. The page is built again for the paper, as on the screen and in its theme, scaled so the sheet fills the paper's width
/// and cut into pages on a rule: the rules and the margin, the title, Claude's notes, its layouts and drawings (built afresh from
/// their markup), and the ink as vector paths (Windows Ink draws its strokes outside XAML, where printing doesn't see them). The
/// tray, the contents and the selection stay off the paper. Like the web version (preparePrint in app.js).
/// </summary>
public sealed partial class MainPage
{
    /// <summary>A highlighter is see-through on the page; on paper it is drawn at this opacity, under the ink.</summary>
    const double PrintHighlighterOpacity = 0.5;

    PrintDocument? _printDocument;
    IPrintDocumentSource? _printSource;
    readonly List<UIElement> _printPages = new();
    // The pages being printed must be in the visual tree to be laid out; they sit here, unseen.
    readonly Canvas _printRoot = new() { Opacity = 0, IsHitTestVisible = false };
    bool _printRegistered;
    string _printTitle = "Longhand";

    void SavePdf_Click(object sender, RoutedEventArgs e) => Guard(PrintAsync);

    async Task PrintAsync()
    {
        if (!PrintManager.IsSupported())
        {
            ShowToast("This device can't print, so the page can't be saved as a PDF here.");
            return;
        }
        if (_printDocument is not null) return; // the print dialog is already open
        ClearSelection();
        ClearInkSelection();

        var page = _session.Index.Find(_session.CurrentId);
        _printTitle = AppKind.IsCalendar ? "Longhand Calendar " + DayLabel.Text
            : page is { CustomTitle.Length: > 0 } ? page.CustomTitle
            : page is { AutoTitle.Length: > 0 } ? page.AutoTitle
            : "Longhand";
        if (_printRoot.Parent is null) Root.Children.Insert(0, _printRoot);

        var document = new PrintDocument();
        document.Paginate += OnPaginate;
        document.GetPreviewPage += OnGetPreviewPage;
        document.AddPages += OnAddPages;
        _printDocument = document;
        _printSource = document.DocumentSource;

        if (!_printRegistered)
        {
            PrintManager.GetForCurrentView().PrintTaskRequested += OnPrintTaskRequested;
            _printRegistered = true;
        }
        try
        {
            if (!await PrintManager.ShowPrintUIAsync()) EndPrint();
        }
        catch (Exception)
        {
            EndPrint();
            throw;
        }
    }

    // Windows asks for the print task on a thread of its own: only what was taken from the document on the page's thread is used.
    void OnPrintTaskRequested(PrintManager sender, PrintTaskRequestedEventArgs args)
    {
        if (_printSource is not { } source) return;
        var task = args.Request.CreatePrintTask(_printTitle, request => request.SetSource(source));
        task.Completed += (sender, e) => _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
        {
            EndPrint();
            if (e.Completion == PrintTaskCompletion.Failed) ShowToast("The page couldn't be printed or saved.");
        });
    }

    void EndPrint()
    {
        if (_printDocument is { } document)
        {
            document.Paginate -= OnPaginate;
            document.GetPreviewPage -= OnGetPreviewPage;
            document.AddPages -= OnAddPages;
        }
        _printDocument = null;
        _printSource = null;
        _printPages.Clear();
        _printRoot.Children.Clear();
    }

    // The dialog paginates again whenever the paper changes (its size, its orientation).
    void OnPaginate(object sender, PaginateEventArgs e) => PrintStep(() =>
    {
        var paper = e.PrintTaskOptions.GetPageDescription(0);
        BuildPrintPages(paper.PageSize, paper.ImageableRect);
        _printDocument?.SetPreviewPageCount(_printPages.Count, PreviewPageCountType.Final);
    });

    void OnGetPreviewPage(object sender, GetPreviewPageEventArgs e) => PrintStep(() =>
    {
        int i = Math.Clamp(e.PageNumber - 1, 0, Math.Max(0, _printPages.Count - 1));
        if (_printPages.Count > 0) _printDocument?.SetPreviewPage(e.PageNumber, _printPages[i]);
    });

    void OnAddPages(object sender, AddPagesEventArgs e) => PrintStep(() =>
    {
        if (_printDocument is not { } document) return;
        foreach (var page in _printPages) document.AddPage(page);
        document.AddPagesComplete();
    });

    void PrintStep(Action work, [System.Runtime.CompilerServices.CallerMemberName] string member = "")
    {
        try
        {
            work();
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, member, fatal: false);
            ShowToast("Preparing the page for printing hit a problem: " + ex.Message, 8);
        }
    }

    /// <summary>The page cut into sheets of paper: the sheet scaled to the paper's printable width, each piece a whole number of lines tall.</summary>
    void BuildPrintPages(Size paper, Rect printable)
    {
        _printPages.Clear();
        _printRoot.Children.Clear();
        if (printable.Width <= 0 || printable.Height <= 0) printable = new Rect(0, 0, paper.Width, paper.Height);
        double scale = printable.Width / _sheetWidth;
        double slice = Math.Max(LineHeight, Math.Floor(printable.Height / scale / LineHeight) * LineHeight);
        int count = Math.Max(1, (int)Math.Ceiling((ContentBottom() + LineHeight / 2) / slice));
        var strokes = Strokes.GetStrokes().OrderBy(s => s.DrawingAttributes.DrawAsHighlighter ? 0 : 1).ToList();

        for (int i = 0; i < count; i++)
        {
            double top = i * slice;
            var content = new Canvas { RenderTransform = new TranslateTransform { Y = -top } };
            FillPrintSheet(content, top, top + slice, strokes);
            var sheet = new Canvas
            {
                Width = _sheetWidth,
                Height = slice,
                Background = _paper,
                Clip = new RectangleGeometry { Rect = new Rect(0, 0, _sheetWidth, slice) },
                RenderTransform = new ScaleTransform { ScaleX = scale, ScaleY = scale },
            };
            sheet.Children.Add(content);
            Canvas.SetLeft(sheet, printable.X);
            Canvas.SetTop(sheet, printable.Y);
            var page = new Canvas { Width = paper.Width, Height = paper.Height };
            page.Children.Add(sheet);
            _printRoot.Children.Add(page);
            _printPages.Add(page);
        }
    }

    /// <summary>What is on the page between two heights, in page coordinates (the canvas is moved up to the slice).</summary>
    void FillPrintSheet(Canvas c, double from, double to, IReadOnlyList<InkStroke> strokes)
    {
        bool Shows(double top, double bottom) => bottom >= from && top <= to;
        void Add(UIElement e, double left, double top)
        {
            Canvas.SetLeft(e, left);
            Canvas.SetTop(e, top);
            c.Children.Add(e);
        }

        // The margin and the rules, as DrawRules draws them.
        Add(new Rectangle { Width = 1.5, Height = to - from, Fill = _margin }, MarginX - 16, from);
        for (double y = Math.Max(Top, Top + Math.Ceiling((from - Top) / LineHeight) * LineHeight); y <= to; y += LineHeight)
            c.Children.Add(new Line { X1 = 0, X2 = _sheetWidth, Y1 = y, Y2 = y, Stroke = _rule, StrokeThickness = 1 });

        // The header: the date, and the page's title (in the calendar, the app's name and the day).
        if (from < Top)
        {
            var date = new TextBlock { Text = DateTime.Now.ToString("MMM d, yyyy").ToUpperInvariant(), FontSize = 13, FontWeight = Windows.UI.Text.FontWeights.SemiBold, Foreground = _muted, Width = 200, TextAlignment = TextAlignment.Right };
            Add(date, _sheetWidth - RightPad - 200, AppKind.IsCalendar ? 48 : 64);
            if (AppKind.IsCalendar)
            {
                Add(new TextBlock { Text = "LONGHAND", FontSize = 13, FontWeight = Windows.UI.Text.FontWeights.SemiBold, Foreground = _muted, CharacterSpacing = 60 }, MarginX, 48);
                Add(new TextBlock { Text = DayLabel.Text, FontWeight = Windows.UI.Text.FontWeights.SemiBold, Foreground = _muted, FontSize = 15 }, MarginX, 72);
            }
            else
            {
                bool named = TitleBox.Text.Trim().Length > 0;
                var title = new TextBlock
                {
                    Text = named ? TitleBox.Text : TitleBox.PlaceholderText == "Title" ? "" : TitleBox.PlaceholderText,
                    FontFamily = _handFont,
                    FontSize = 30,
                    Foreground = named ? _uiText : _muted,
                    Opacity = named ? 1 : 0.75,
                    Width = Math.Max(0, _sheetWidth - 68 - 180 - 12),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    IsTextScaleFactorEnabled = false,
                };
                Add(title, 74, 48);
            }
        }

        // Claude's notes (and what was typed), and their blocks under them.
        foreach (var n in _session.Notes)
        {
            if (!Shows(n.Y, n.Y + (n.Lines + n.DrawLines + 1) * LineHeight)) continue;
            var shown = Visual(n);
            var block = new TextBlock
            {
                Text = n.Shown,
                FontFamily = _handFont,
                FontSize = FontPx,
                LineHeight = LineHeight,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                TextWrapping = TextWrapping.WrapWholeWords,
                Foreground = shown.Block.Foreground,
                Width = TextWidth,
                Opacity = shown.Block.Opacity,
                IsTextScaleFactorEnabled = false,
            };
            Add(new Rectangle { Width = 2.5, Height = shown.Tick.Height, RadiusX = 1.25, RadiusY = 1.25, Fill = shown.Tick.Fill, Opacity = shown.Tick.Opacity }, MarginX - 31, n.Y + LineHeight * 0.35);
            Add(block, MarginX, n.Y + TextNudge);

            double top = n.Y + n.Lines * LineHeight;
            foreach (var d in n.Drawings)
            {
                double height = d.Lines * LineHeight;
                if (Shows(top, top + height) && BuildBlock(d, out var built, out var scene) is { } host)
                {
                    if (built is not null) host.Width = TextWidth;
                    else if (scene is not null)
                    {
                        var (w, h) = SvgXaml.DisplaySize(scene, TextWidth);
                        host.Width = w;
                        host.Height = h;
                    }
                    Add(host, MarginX, top);
                }
                top += height;
            }
        }

        // The ink on top, highlighters first.
        foreach (var s in strokes)
        {
            var r = s.BoundingRect;
            if (Shows(r.Y, r.Y + r.Height) && InkPath(s) is { } path) c.Children.Add(path);
        }
    }

    /// <summary>A stroke as a path through the curve Windows Ink draws it along, as wide as its pen (pressure is not kept).</summary>
    static Path? InkPath(InkStroke stroke)
    {
        var segments = stroke.GetRenderingSegments();
        if (segments.Count == 0) return null;
        var start = segments[0].Position;
        var figure = new PathFigure { StartPoint = start, IsClosed = false, IsFilled = false };
        if (segments.Count == 1) figure.Segments.Add(new LineSegment { Point = new Point(start.X + 0.01, start.Y) });
        for (int i = 1; i < segments.Count; i++)
        {
            var s = segments[i];
            figure.Segments.Add(new BezierSegment { Point1 = s.BezierControlPoint1, Point2 = s.BezierControlPoint2, Point3 = s.Position });
        }
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        var a = stroke.DrawingAttributes;
        return new Path
        {
            Data = geometry,
            Stroke = new SolidColorBrush(a.Color),
            StrokeThickness = a.Size.Width,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Opacity = a.DrawAsHighlighter ? PrintHighlighterOpacity : 1,
        };
    }
}
