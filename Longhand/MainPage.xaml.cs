using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Longhand.Services;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Input.Inking;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Shapes;

namespace Longhand;

public sealed partial class MainPage : Page, IPageView
{
    // Page geometry lives in PageLayout, shared with the web version.
    const double PageMaxWidth = PageLayout.PageMaxWidth, LineHeight = PageLayout.LineHeight, Top = PageLayout.Top, MarginX = PageLayout.MarginX, RightPad = PageLayout.RightPad, FontPx = PageLayout.FontPx;
    const double TextNudge = PageLayout.TextNudge;

    /// <summary>What a note is drawn with: its words and the tick in the margin. Kept in <see cref="NoteModel.View"/>.</summary>
    sealed class NoteVisual
    {
        public required TextBlock Block;
        public required Rectangle Tick;
    }

    static NoteVisual Visual(NoteModel note) => (NoteVisual)note.View!;
    /// <summary>A layout or drawing of Claude's, as the native controls it is built from (MainPage.Drawings.cs).</summary>
    static DrawingVisual VisualOf(DrawingModel drawing) => (DrawingVisual)drawing.View!;

    /// <summary>The page itself: what is on it, asking, saving, conversations. This class is its screen.</summary>
    readonly PageSession _session;
    readonly WindowsPageData _data;
    readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    double _sheetWidth = 800, _rulesDrawnTo, _rulesWidth;

    // Shared brushes: changing their Color on a theme switch recolours everything that uses them.
    readonly SolidColorBrush _desk = new(), _paper = new(), _rule = new(), _margin = new(), _claudeInk = new(),
        _muted = new(), _tray = new(), _trayLine = new(), _uiText = new();
    readonly FontFamily _handFont = new("Ink Free, Segoe Print, Comic Sans MS");

    InkStrokeContainer Strokes => Ink.InkPresenter.StrokeContainer;
    public double TextWidth => Math.Max(200, _sheetWidth - MarginX - RightPad - 8);

    public MainPage()
    {
        InitializeComponent();
        _data = new WindowsPageData(() => Ink.InkPresenter.StrokeContainer, _oauth, _nextcloud, CopyForModelAsync);
        _session = new PageSession(this, _data, calendarDay: AppKind.IsCalendar);

        var presenter = Ink.InkPresenter;
        presenter.InputDeviceTypes = CoreInputDeviceTypes.Pen | CoreInputDeviceTypes.Mouse;
        presenter.StrokesCollected += OnStrokesCollected;
        presenter.StrokesErased += OnStrokesErased;
        // The barrel button (or a mouse's right button) leaves the pen's input alone, and the page draws a lasso with it to select
        // parts of a layout (MainPage.Editing.cs).
        presenter.InputProcessingConfiguration.RightDragAction = InkInputRightDragAction.LeaveUnprocessed;
        presenter.UnprocessedInput.PointerPressed += OnLassoPressed;
        presenter.UnprocessedInput.PointerMoved += OnLassoMoved;
        presenter.UnprocessedInput.PointerReleased += OnLassoReleased;
        presenter.UnprocessedInput.PointerLost += OnLassoLost;
        Sheet.Tapped += Sheet_Tapped;
        // Handled or not: the page follows the pointer to know whether the pen is over what takes hold of a selected part.
        Sheet.AddHandler(PointerMovedEvent, new PointerEventHandler(Sheet_PointerMoved), true);
        BuildEditOverlay();

        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); ToastBox.Visibility = Visibility.Collapsed; };
        if (AppKind.IsCalendar) SetUpCalendar();
        else BuildContents();

        var newConversation = new Windows.UI.Xaml.Input.KeyboardAccelerator
        {
            Key = Windows.System.VirtualKey.N,
            Modifiers = Windows.System.VirtualKeyModifiers.Control,
        };
        newConversation.Invoked += (_, args) => Guard(async () =>
        {
            args.Handled = true;
            // A new page next to the open one, under the same page.
            if (!AppKind.IsCalendar) await _session.NewConversationAsync(afterId: _session.CurrentId);
        });
        KeyboardAccelerators.Add(newConversation);

        Root.Background = _desk;
        Sheet.Background = _paper;
        Tray.Background = _tray;
        Tray.BorderBrush = _trayLine;
        TypeBar.Background = _tray;
        TypeBar.BorderBrush = _trayLine;
        ToastBox.Background = _tray;
        ToastBox.BorderBrush = _trayLine;
        ToastText.Foreground = _uiText;
        TraySeparator.Fill = _trayLine;

        ActualThemeChanged += (_, _) =>
        {
            ApplyTheme(recolorInk: true);
            RefreshDrawings();
        };
        Loaded += OnLoaded;
    }

    void OnLoaded(object sender, RoutedEventArgs e) => Guard(OnLoadedAsync);

    async Task OnLoadedAsync()
    {
        LoadPens();
        ApplyTheme(recolorInk: false);
        Window.Current.CoreWindow.KeyDown += OnWindowKeyDown;
        Window.Current.CoreWindow.KeyDown += OnClipboardKeyDown;
        CrashLog.Reported += message => _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            ShowToast("Something went wrong: " + message + " It's in the crash report (gear button → Copy crash report).", 8));
        await _session.StartAsync();
        _started = true;
        PlaceContents();
        RenderConversations();
        LayoutSheet();
        if (CrashLog.HasUnreadCrash) await ShowLastCrashAsync();
    }

    // ---------- crashes ----------

    /// <summary>
    /// Runs an event handler's work, catching what it throws. An error escaping an async handler can end the app whatever the app's
    /// last-chance handler says, and arrives there without its stack; caught here it keeps both. It is written to the crash log, with
    /// where (the method and line that started the work), and the page says so.
    /// </summary>
    async void Guard(Func<Task> work, [System.Runtime.CompilerServices.CallerMemberName] string member = "", [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        try
        {
            await work();
        }
        catch (Exception ex)
        {
            try
            {
                CrashLog.Write(ex, $"{member} (MainPage.xaml.cs, line {line})", fatal: false);
                ShowToast("Something went wrong: " + ex.Message + " It's in the crash report (gear button → Copy crash report).", 8);
            }
            catch (Exception) { /* nothing more can be done */ }
        }
    }

    void IPageView.ErrorCaught(Exception error, string where) => CrashLog.Write(error, where, fatal: false);

    /// <summary>The app closed because of an error last time: say so, and offer to copy what happened.</summary>
    async Task ShowLastCrashAsync()
    {
        CrashLog.MarkRead();
        var dialog = new ContentDialog
        {
            Title = AppKind.Name + " closed unexpectedly last time",
            Content = new TextBlock
            {
                Text = "What went wrong was written down. Copy it to paste it wherever you report the problem (it holds the error and where in the code it happened; nothing from your pages or calendar, but read it before sharing it). You can copy it later too, from the gear button.",
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 380,
            },
            PrimaryButtonText = "Copy details",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary && CrashLog.CopyReport()) ShowToast("Crash report copied.");
    }

    /// <summary>The crash report in the gear dialog: copy the latest entries, or clear them.</summary>
    StackPanel BuildCrashSection()
    {
        var section = new StackPanel { Spacing = 6, MaxWidth = 380 };
        section.Children.Add(new TextBlock { Text = "Crash report", FontWeight = Windows.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 0) });
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.75 };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var copy = new Button { Content = "Copy crash report" };
        var clear = new Button { Content = "Clear" };
        void Refresh()
        {
            bool any = CrashLog.HasEntries;
            note.Text = any
                ? "Errors the app ran into are written down, with where in the code they happened. Copy the latest to paste them into a bug report."
                : "No errors have been written down.";
            copy.IsEnabled = clear.IsEnabled = any;
        }
        copy.Click += (_, _) => { note.Text = CrashLog.CopyReport() ? "Copied: the latest entries are on the clipboard." : "Nothing to copy."; };
        clear.Click += (_, _) => { CrashLog.Clear(); Refresh(); };
        buttons.Children.Add(copy);
        buttons.Children.Add(clear);
        Refresh();
        section.Children.Add(note);
        section.Children.Add(buttons);
        return section;
    }

    // ---------- Longhand Calendar ----------

    /// <summary>
    /// Longhand Calendar: no conversations and no typing, a bar to change the day instead, and the day read again when the window
    /// comes back to the front (it may have changed elsewhere).
    /// </summary>
    void SetUpCalendar()
    {
        KeyboardButton.Visibility = Visibility.Collapsed;
        AskLabel.Text = "Add";
        ToolTipService.SetToolTip(AskButton, "Add the events drawn on the day (Ctrl+Enter)");
        DayBar.Visibility = Visibility.Visible;
        DayBar.Background = _tray;
        DayBar.BorderBrush = _trayLine;
        DayLabel.Foreground = _uiText;
        foreach (var (key, days) in new[] { (Windows.System.VirtualKey.Left, -1), (Windows.System.VirtualKey.Right, 1) })
        {
            var accelerator = new Windows.UI.Xaml.Input.KeyboardAccelerator { Key = key, Modifiers = Windows.System.VirtualKeyModifiers.Menu };
            accelerator.Invoked += (_, args) => Guard(async () =>
            {
                args.Handled = true;
                await _session.MoveDayAsync(days);
            });
            KeyboardAccelerators.Add(accelerator);
        }
        Window.Current.Activated += (_, args) => Guard(async () =>
        {
            if (args.WindowActivationState != CoreWindowActivationState.Deactivated && _started) await _session.RefreshDayAsync();
        });
    }

    bool _started;

    void DayPrev_Click(object sender, RoutedEventArgs e) => Guard(() => _session.MoveDayAsync(-1));
    void DayNext_Click(object sender, RoutedEventArgs e) => Guard(() => _session.MoveDayAsync(1));
    void DayToday_Click(object sender, RoutedEventArgs e) => Guard(() => _session.TodayAsync());

    /// <summary>Where the day's hour grid is on the sheet: the native timeline's place (layouts aren't scaled on Windows), past its hours' labels.</summary>
    Task<TimelineGeometry?> IPageView.TimelineAsync(NoteModel note, DrawingModel drawing)
    {
        if (drawing.View is not DrawingVisual { Built: { } built } || built.Grids.Values.FirstOrDefault() is not { } grid || grid.ActualHeight <= 0)
            return Task.FromResult<TimelineGeometry?>(null);
        var r = PageRect(grid);
        // Where each event's box is, so writing over one can rename it (the all-day ones too, above the hours).
        var items = built.Elements.Where(p => p.Key.Tag == "box" && p.Key.Id is { } id && id.StartsWith('e')).ToDictionary(p => p.Key.Id!, p => PageRect(p.Value));
        return Task.FromResult<TimelineGeometry?>(new TimelineGeometry(r.Top, Layout.PxPerHour / 60.0, grid.FromMinutes, grid.ToMinutes, r.Left + grid.Gutter, r.Right, items));
    }

    /// <summary>
    /// The title of an event drawn on the day: its handwriting read by Windows' own recognizers, on this PC (no network), in each of the
    /// user's languages (French and English unless they chose others), and the reading with the most real words of its language
    /// taken (<see cref="HandwritingChoice"/>, with Windows' spell checking). When that is sure, it is used as it is; otherwise the
    /// user confirms it, with the other readings one tap away, or types it. Skip leaves the event out.
    /// </summary>
    async Task<string?> IPageView.EventTitleAsync(IReadOnlyList<uint> words, string when, string? current)
    {
        var readings = words.Count > 0 ? await ReadHandwritingAsync(words) : new List<HandwritingReading>();
        var (guesses, sure) = HandwritingChoice.Rank(readings, SpellCheck.IsWord);
        if (sure && guesses.Count > 0) return guesses[0].Text;

        var box = new TextBox { PlaceholderText = "What is it?", MaxLength = 200, Width = 320, Text = guesses.FirstOrDefault()?.Text ?? current ?? "" };
        box.SelectAll();
        var panel = new StackPanel { Spacing = 8 };
        string about = current is null ? "From " + when.Replace("–", " to ") : $"\"{current}\" ({when.Replace("–", " to ")})";
        panel.Children.Add(new TextBlock
        {
            Text = about + ". " + (guesses.Count > 0 ? "Is this the " + (current is null ? "title?" : "new title?")
                : words.Count > 0 ? "The writing couldn't be read: type its " + (current is null ? "title." : "new title.") : "Type its title:"),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 320,
        });
        panel.Children.Add(box);
        if (guesses.Count > 1)
        {
            // The other ways the writing reads, one tap away.
            var wrap = new StackPanel { Spacing = 4 };
            wrap.Children.Add(new TextBlock { Text = "Or:", FontSize = 12, Opacity = 0.75 });
            var list = new StackPanel { Spacing = 4 };
            foreach (var guess in guesses.Skip(1))
            {
                // Which language read it, shown small.
                var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                label.Children.Add(new TextBlock { Text = guess.Text });
                label.Children.Add(new TextBlock { Text = guess.Language, FontSize = 11, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center });
                var choice = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(10, 4, 10, 4) };
                ToolTipService.SetToolTip(choice, "Read as " + guess.Language);
                choice.Click += (_, _) => { box.Text = guess.Text; box.SelectAll(); box.Focus(FocusState.Programmatic); };
                list.Children.Add(choice);
            }
            wrap.Children.Add(list);
            panel.Children.Add(wrap);
        }
        var dialog = new ContentDialog
        {
            Title = current is null ? "New event" : "Rename event",
            Content = panel,
            PrimaryButtonText = current is null ? "Add" : "Rename",
            CloseButtonText = "Skip",
            DefaultButton = ContentDialogButton.Primary,
        };
        box.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Enter) return;
            e.Handled = true;
            _typedTitle = box.Text;
            dialog.Hide();
        };
        _typedTitle = null;
        var result = await dialog.ShowAsync();
        var typed = result == ContentDialogResult.Primary ? box.Text : _typedTitle;
        return string.IsNullOrWhiteSpace(typed) ? null : typed.Trim();
    }

    string? _typedTitle;

    /// <summary>
    /// What each of the user's handwriting recognizers reads in these strokes: every word with its guesses, best first. A recognizer that
    /// fails is left out; none at all (no handwriting installed) gives nothing.
    /// </summary>
    async Task<List<HandwritingReading>> ReadHandwritingAsync(IReadOnlyList<uint> ids)
    {
        var readings = new List<HandwritingReading>();
        var wanted = ids.ToHashSet();
        var selected = new List<InkStroke>();
        try
        {
            foreach (var stroke in Strokes.GetStrokes())
            {
                stroke.Selected = wanted.Contains(stroke.Id);
                if (stroke.Selected) selected.Add(stroke);
            }
            if (selected.Count == 0) return readings;
            foreach (var recognizer in HandwritingStore.Chosen())
            {
                try
                {
                    var container = new InkRecognizerContainer();
                    container.SetDefaultRecognizer(recognizer);
                    var results = await container.RecognizeAsync(Strokes, InkRecognitionTarget.Selected);
                    var words = results.Select(r => (IReadOnlyList<string>)r.GetTextCandidates().Where(c => !string.IsNullOrWhiteSpace(c)).ToList()).Where(w => w.Count > 0).ToList();
                    if (words.Count > 0) readings.Add(new HandwritingReading(HandwritingChoice.LanguageOf(recognizer.Name) ?? "", words));
                }
                catch (Exception) { /* this language can't read it; the others still can */ }
            }
        }
        finally
        {
            foreach (var stroke in selected) stroke.Selected = false;
        }
        return readings;
    }

    void IPageView.DayShown(DateOnly day, bool today)
    {
        DayLabel.Text = day.ToString("dddd d MMMM yyyy", System.Globalization.CultureInfo.CurrentCulture);
        DayToday.IsEnabled = !today;
    }

    // ---------- theme ----------

    void ApplyTheme(bool recolorInk)
    {
        bool dark = ActualTheme == ElementTheme.Dark;
        _desk.Color = dark ? Hex(0x0D0F13) : Hex(0xE9EDF2);
        _paper.Color = dark ? Hex(0x16191F) : Hex(0xFBFCFD);
        _rule.Color = dark ? Hex(0x252B35) : Hex(0xD9E3EE);
        _margin.Color = dark ? Hex(0x4A2A2E) : Hex(0xF0C9C9);
        _claudeInk.Color = dark ? Hex(0x93A9FF) : Hex(0x2C4FC4);
        _muted.Color = dark ? Hex(0x8D96A6) : Hex(0x7A8494);
        _tray.Color = dark ? Color.FromArgb(0xEB, 0x1E, 0x22, 0x2A) : Color.FromArgb(0xEB, 0xFF, 0xFF, 0xFF);
        _trayLine.Color = dark ? Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x1F, 0x1E, 0x28, 0x3C);
        _uiText.Color = dark ? Hex(0xE6E8EC) : Hex(0x2A2F37);

        UpdatePenAttributes();
        UpdatePenButtons();
        if (recolorInk)
            foreach (var stroke in Strokes.GetStrokes()) Recolor(stroke);
    }

    static Color Hex(int rgb) => Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    // ---------- page layout ----------

    void Scroller_SizeChanged(object sender, SizeChangedEventArgs e) => LayoutSheet();

    void LayoutSheet()
    {
        _sheetWidth = Math.Min(Scroller.ActualWidth, PageMaxWidth);
        if (_sheetWidth <= 0) return;
        Sheet.Width = _sheetWidth;
        foreach (var n in _session.Notes)
        {
            Visual(n).Block.Width = TextWidth;
            Remeasure(n);
            Position(n);
        }
        UpdateSheetHeight();
        ScheduleFrameUpdate();
    }

    double ContentBottom() => _session.ContentBottom();

    /// <summary>The sheet always runs well past the last ink, so there are fresh lines to write on.</summary>
    void UpdateSheetHeight()
    {
        double viewport = Math.Max(Scroller.ViewportHeight, 400);
        double height = Math.Max(viewport, ContentBottom() + viewport * 0.75);
        Sheet.Height = height;
        DrawRules(height);
    }

    void DrawRules(double height)
    {
        if (_rulesWidth != _sheetWidth)
        {
            RuleLayer.Children.Clear();
            _rulesDrawnTo = 0;
            _rulesWidth = _sheetWidth;

            var margin = new Rectangle { Width = 1.5, Fill = _margin, Height = 100000 };
            Canvas.SetLeft(margin, MarginX - 16);
            RuleLayer.Children.Add(margin);

            var title = new TextBlock { Text = "LONGHAND", FontSize = 13, FontWeight = Windows.UI.Text.FontWeights.SemiBold, Foreground = _muted, CharacterSpacing = 60 };
            // In the notebook the page's own title box takes its place.
            title.Visibility = AppKind.IsCalendar ? Visibility.Visible : Visibility.Collapsed;
            Canvas.SetLeft(title, MarginX);
            Canvas.SetTop(title, 48);
            RuleLayer.Children.Add(title);

            var date = new TextBlock { Text = DateTime.Now.ToString("MMM d, yyyy").ToUpperInvariant(), FontSize = 13, FontWeight = Windows.UI.Text.FontWeights.SemiBold, Foreground = _muted, Width = 200, TextAlignment = TextAlignment.Right };
            Canvas.SetLeft(date, _sheetWidth - RightPad - 200);
            Canvas.SetTop(date, AppKind.IsCalendar ? 48 : 64);
            RuleLayer.Children.Add(date);
        }
        double y = _rulesDrawnTo == 0 ? Top : _rulesDrawnTo + LineHeight;
        for (; y <= height; y += LineHeight)
        {
            RuleLayer.Children.Add(new Line { X1 = 0, X2 = _sheetWidth, Y1 = y, Y2 = y, Stroke = _rule, StrokeThickness = 1 });
            _rulesDrawnTo = y;
        }
    }

    // ---------- Claude's notes ----------

    /// <summary>Works out how many rule lines a note's words and drawings take at the current page width.</summary>
    void Remeasure(NoteModel n)
    {
        var block = Visual(n).Block;
        block.Measure(new Size(TextWidth, double.PositiveInfinity));
        // A reply that is only a drawing has no line of words above it.
        int least = n.Drawings.Count > 0 && block.Text.Length == 0 ? 0 : 1;
        n.Lines = Math.Max(least, (int)Math.Round(block.DesiredSize.Height / LineHeight));
        foreach (var d in n.Drawings) d.Lines = SizeDrawing(VisualOf(d));
    }

    void Position(NoteModel n)
    {
        var visual = Visual(n);
        Canvas.SetTop(visual.Block, n.Y + TextNudge);
        Canvas.SetTop(visual.Tick, n.Y + LineHeight * 0.35);
        visual.Tick.Height = Math.Max(4, (n.Lines + n.DrawLines) * LineHeight - LineHeight * 0.35 + 4);
        double top = n.Y + n.Lines * LineHeight;
        foreach (var d in n.Drawings)
        {
            var host = VisualOf(d).Host;
            Canvas.SetLeft(host, MarginX);
            Canvas.SetTop(host, top);
            top += d.Lines * LineHeight;
        }
        ScheduleFrameUpdate(); // what is selected may have moved with the page
    }

    void EnsureVisible(double bottom)
    {
        // The scroller's offsets and viewport are in zoomed pixels; the sheet's are not.
        double zoom = Scroller.ZoomFactor, margin = 90 / zoom;
        double visibleBottom = (Scroller.VerticalOffset + Scroller.ViewportHeight) / zoom - margin;
        if (bottom > visibleBottom) Scroller.ChangeView(null, (bottom + margin) * zoom - Scroller.ViewportHeight, null);
    }

    // ---------- ink events ----------

    void OnStrokesCollected(InkPresenter sender, InkStrokesCollectedEventArgs args)
    {
        // A tap on a part of a layout selects it and leaves no dot; anything else is ink, and writing puts the selection away.
        if (Safe(() => TapSelects(args.Strokes), false)) return;
        Safe(() =>
        {
            NoteInk(args.Strokes);
            ClearSelection();
            ClearInkSelection();
        });
        _session.StrokesCollected(args.Strokes.Select(s => s.Id).ToList());
    }

    void OnStrokesErased(InkPresenter sender, InkStrokesErasedEventArgs args) =>
        _session.StrokesErased(args.Strokes.Select(s => s.Id).ToList(), args.Strokes.Select(s => s.Clone()).ToList());

    // ---------- typing ----------

    void ShowTypeBar(bool on)
    {
        TypeBar.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        KeyboardButton.IsChecked = on;
        if (on) TypeBox.Focus(FocusState.Programmatic);
    }

    void Keyboard_Click(object sender, RoutedEventArgs e) => ShowTypeBar(KeyboardButton.IsChecked == true);

    async Task SendTypedAsync()
    {
        var text = TypeBox.Text.Trim();
        if (text.Length == 0) return;
        TypeBox.Text = "";
        await _session.TypeAsync(text);
    }

    void TypeSend_Click(object sender, RoutedEventArgs e) => Guard(() => SendTypedAsync());

    void TypeBox_KeyDown(object sender, Windows.UI.Xaml.Input.KeyRoutedEventArgs e) => Guard(async () =>
    {
        if (e.Key == Windows.System.VirtualKey.Escape)
        {
            e.Handled = true;
            ShowTypeBar(false);
            return;
        }
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        bool shift = Window.Current.CoreWindow.GetKeyState(Windows.System.VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        if (shift) return; // a new line
        e.Handled = true;
        await SendTypedAsync();
    });

    // ---------- toolbar ----------

    void Eraser_Click(object sender, RoutedEventArgs e) => SetErasing(true);

    void SetErasing(bool erasing)
    {
        _erasing = erasing;
        Ink.InkPresenter.InputProcessingConfiguration.Mode = erasing ? InkInputProcessingMode.Erasing : InkInputProcessingMode.Inking;
        EraserButton.IsChecked = erasing;
        UpdatePenAttributes();
        UpdatePenButtons();
    }

    void Touch_Click(object sender, RoutedEventArgs e)
    {
        bool on = TouchButton.IsChecked == true;
        var types = CoreInputDeviceTypes.Pen | CoreInputDeviceTypes.Mouse;
        Ink.InkPresenter.InputDeviceTypes = on ? types | CoreInputDeviceTypes.Touch : types;
        ShowToast(on ? "Finger writing is on. Scroll with the scroll bar or mouse wheel." : "Fingers scroll the page again. Write with a pen or mouse.");
    }

    void Undo_Click(object sender, RoutedEventArgs e) => _session.Undo();

    // ---------- drawings ----------
    // (what they are built from, and how they are sized, is in MainPage.Drawings.cs)

    /// <summary>Lays the page out again with the drawings built afresh (after a change of theme, which changes the palette).</summary>
    void RefreshDrawings()
    {
        RebuildDrawings();
        _ = _session.RelayoutAsync();
    }

    // ---------- tools the app runs for Claude ----------

    readonly Nextcloud _nextcloud = new();

    // ---------- the contents (conversations) ----------

    // Every page of the notebook is a conversation. The contents list them as a ruled index, sub-pages indented under theirs.
    const double PanelDefault = 300, PanelMin = 200, DockAt = 900, RowHeight = 36, Indent = 22;
    readonly StackPanel _conversationList = new();
    readonly TextBlock _contentsTitle = new() { Text = "CONTENTS", FontSize = 13, FontWeight = Windows.UI.Text.FontWeights.SemiBold, CharacterSpacing = 60, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
    readonly Button _archiveBack = new(), _swapSide = new(), _newPage = new(), _archivedToggle = new();
    string? _armedDelete, _renaming, _dragId;
    bool _showArchived, _contentsOpen, _wasWide, _placed;

    /// <summary>Whether the contents were folded away on a wide window, kept for next time.</summary>
    static bool ContentsFolded
    {
        get => Windows.Storage.ApplicationData.Current.LocalSettings.Values["ContentsFolded"] is true;
        set => Windows.Storage.ApplicationData.Current.LocalSettings.Values["ContentsFolded"] = value;
    }

    /// <summary>Whether the contents sit on the right of the window instead of the left, kept for next time.</summary>
    static bool ContentsOnRight
    {
        get => Windows.Storage.ApplicationData.Current.LocalSettings.Values["ContentsOnRight"] is true;
        set => Windows.Storage.ApplicationData.Current.LocalSettings.Values["ContentsOnRight"] = value;
    }

    bool Wide => Root.ActualWidth >= DockAt;

    /// <summary>How wide the contents are, as last pulled, kept for next time.</summary>
    static double PanelWidthSetting
    {
        get => Windows.Storage.ApplicationData.Current.LocalSettings.Values["ContentsWidth"] is double w ? w : PanelDefault;
        set => Windows.Storage.ApplicationData.Current.LocalSettings.Values["ContentsWidth"] = value;
    }

    double _panelWidth = PanelWidthSetting;
    double PanelMax => Math.Max(PanelMin, Math.Min(640, Root.ActualWidth * 0.6));
    // On a narrow window they come over the page, and leave a strip of it showing.
    double PanelWidthNow => Math.Min(Math.Max(PanelMin, Math.Min(PanelMax, _panelWidth)), Wide ? double.MaxValue : Root.ActualWidth * 0.86);

    // The pull tab: a tap opens or folds the contents; pulling it sideways sets how wide they are (and opens them).
    (uint Pointer, double X, double From, bool Moved)? _pull;
    DateTime _pulledAt;

    void SetUpPullTab()
    {
        PullTab.Click += (_, _) => { if ((DateTime.UtcNow - _pulledAt).TotalMilliseconds > 150) ShowContents(!_contentsOpen); };
        // The button takes the pointer for itself, so these listen to what it has already handled too.
        PullTab.AddHandler(PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            _pull = (e.Pointer.PointerId, e.GetCurrentPoint(Root).Position.X, _contentsOpen ? PanelWidthNow : 0, false);
            PullTab.CapturePointer(e.Pointer);
        }), true);
        PullTab.AddHandler(PointerMovedEvent, new PointerEventHandler((_, e) => Safe(() =>
        {
            if (_pull is not { } p || p.Pointer != e.Pointer.PointerId) return;
            double x = e.GetCurrentPoint(Root).Position.X;
            if (!p.Moved && Math.Abs(x - p.X) < 6) return;
            if (!p.Moved)
            {
                _pull = p with { Moved = true };
                if (!_contentsOpen) { _contentsOpen = true; if (Wide) ContentsFolded = false; }
            }
            // The edge follows the pointer, wherever on the tab it was taken.
            _panelWidth = Math.Max(PanelMin, Math.Min(PanelMax, p.From + (ContentsOnRight ? p.X - x : x - p.X)));
            PlaceContents();
        })), true);
        void End(PointerRoutedEventArgs e)
        {
            if (_pull is not { } p || p.Pointer != e.Pointer.PointerId) return;
            _pull = null;
            PullTab.ReleasePointerCapture(e.Pointer);
            if (!p.Moved) return; // a tap: the click opens or folds them
            _pulledAt = DateTime.UtcNow;
            PanelWidthSetting = _panelWidth;
            RenderConversations();
        }
        PullTab.AddHandler(PointerReleasedEvent, new PointerEventHandler((_, e) => Safe(() => End(e))), true);
        PullTab.AddHandler(PointerCaptureLostEvent, new PointerEventHandler((_, e) => Safe(() => End(e))), true);
    }

    void BuildContents()
    {
        Button Tool(Button b, string glyph, string tip)
        {
            b.Style = (Style)Resources["ToolButton"];
            b.Width = b.Height = 34;
            b.Content = new FontIcon { Glyph = glyph, FontSize = 13 };
            ToolTipService.SetToolTip(b, tip);
            AutomationProperties.SetName(b, tip);
            return b;
        }
        var head = new Grid { Height = 44 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(Tool(_archiveBack, "\uE76B", "Back to the contents"));
        Grid.SetColumn(Tool(_swapSide, "\uE8AB", "Move the contents to the other side"), 2);
        head.Children.Add(_swapSide);
        Grid.SetColumn(_contentsTitle, 1);
        head.Children.Add(_contentsTitle);
        _contentsTitle.Foreground = _muted;

        _newPage.Content = new TextBlock { Text = "+ new page", FontFamily = _handFont, FontSize = 21 };
        _newPage.Foreground = _muted;
        _newPage.Background = new SolidColorBrush(Colors.Transparent);
        _newPage.BorderThickness = new Thickness(0);
        _newPage.Padding = new Thickness(Indent + 4, 0, 4, 0);
        _newPage.Height = RowHeight;
        _newPage.HorizontalAlignment = HorizontalAlignment.Stretch;
        _newPage.HorizontalContentAlignment = HorizontalAlignment.Left;
        ToolTipService.SetToolTip(_newPage, "A new page at the end");
        // Dropping a page here sends it to the end of the top level.
        _newPage.AllowDrop = true;
        _newPage.DragOver += (_, e) => { e.AcceptedOperation = _dragId is null ? Windows.ApplicationModel.DataTransfer.DataPackageOperation.None : Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move; e.Handled = true; };
        _newPage.Drop += (_, e) => Guard(async () =>
        {
            e.Handled = true;
            if (_dragId is { } id) { _dragId = null; await _session.MoveConversationAsync(id, null, ConversationIndex.Place.Inside); }
        });

        var list = new StackPanel();
        list.Children.Add(_conversationList);
        list.Children.Add(_newPage);
        var scroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Disabled };

        _archivedToggle.Background = new SolidColorBrush(Colors.Transparent);
        _archivedToggle.BorderThickness = new Thickness(0, 1, 0, 0);
        _archivedToggle.BorderBrush = _trayLine;
        _archivedToggle.CornerRadius = new CornerRadius(0);
        _archivedToggle.Foreground = _muted;
        _archivedToggle.FontSize = 13;
        _archivedToggle.HorizontalAlignment = HorizontalAlignment.Stretch;
        _archivedToggle.HorizontalContentAlignment = HorizontalAlignment.Left;

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.Children.Add(head);
        Grid.SetRow(scroll, 1);
        layout.Children.Add(scroll);
        Grid.SetRow(_archivedToggle, 2);
        layout.Children.Add(_archivedToggle);
        ContentsPanel.Child = layout;
        ContentsPanel.Background = _paper;
        ContentsPanel.BorderBrush = _trayLine;
        PullTab.Background = _tray;
        PullTab.BorderBrush = _trayLine;
        PullTab.Foreground = _muted;

        SetUpPullTab();
        _swapSide.Click += (_, _) =>
        {
            ContentsOnRight = !ContentsOnRight;
            PlaceContents();
        };
        Scrim.Tapped += (_, _) => ShowContents(false, remember: false);
        _archivedToggle.Click += (_, _) => { _showArchived = true; _armedDelete = _renaming = null; RenderConversations(); };
        _archiveBack.Click += (_, _) => { _showArchived = false; _armedDelete = _renaming = null; RenderConversations(); };
        _newPage.Click += (_, _) => Guard(async () =>
        {
            if (!Wide) ShowContents(false, remember: false);
            await _session.NewConversationAsync();
        });
        Root.SizeChanged += (_, _) => PlaceContents();
        SetUpTitleBox();
        // Titles, new pages and moves arrive when the list is saved.
        _data.IndexSaved += RenderConversations;
        _contentsOpen = !ContentsFolded;
    }

    void ShowContents(bool open, bool remember = true)
    {
        _contentsOpen = open;
        if (remember && Wide) ContentsFolded = !open;
        if (!open) { _armedDelete = _renaming = null; _showArchived = false; }
        PlaceContents();
        RenderConversations();
    }

    /// <summary>Docked beside the page when the window is wide enough; otherwise over it, folded again once a page is picked.</summary>
    void PlaceContents()
    {
        if (AppKind.IsCalendar || Root.ActualWidth <= 0) return;
        bool wide = Wide;
        // Going narrow puts the contents away (they would cover the page); going wide brings back what was chosen there.
        if (!_placed || wide != _wasWide) _contentsOpen = wide && !ContentsFolded;
        _placed = true;
        _wasWide = wide;
        bool docked = _contentsOpen && wide, changed = ContentsPanel.Visibility != (_contentsOpen ? Visibility.Visible : Visibility.Collapsed);
        ContentsPanel.Visibility = _contentsOpen ? Visibility.Visible : Visibility.Collapsed;
        // The pull tab stays: on the window's edge while they are folded, on theirs while open.
        PullTab.Visibility = Visibility.Visible;
        double width = PanelWidthNow;
        ContentsPanel.Width = width;
        Scrim.Visibility = _contentsOpen && !wide ? Visibility.Visible : Visibility.Collapsed;
        // On whichever side was chosen; the page, and the bars centred on it, make room on that side.
        bool right = ContentsOnRight;
        var side = right ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        ContentsPanel.HorizontalAlignment = PullTab.HorizontalAlignment = side;
        ContentsPanel.BorderThickness = right ? new Thickness(1, 0, 0, 0) : new Thickness(0, 0, 1, 0);
        PullTab.CornerRadius = right ? new CornerRadius(10, 0, 0, 10) : new CornerRadius(0, 10, 10, 0);
        PullTab.BorderThickness = right ? new Thickness(1, 1, 0, 1) : new Thickness(0, 1, 1, 1);
        // Its arrow points the way it would move them: out when folded, back in when open.
        PullTab.Content = new FontIcon { Glyph = right != _contentsOpen ? "\uE76B" : "\uE76C", FontSize = 12 };
        double edge = _contentsOpen ? width : 0;
        PullTab.Margin = right ? new Thickness(0, 0, edge, 0) : new Thickness(edge, 0, 0, 0);
        ToolTipService.SetToolTip(PullTab, _contentsOpen ? "Fold the contents away (pull to make them wider or narrower)" : "Show the contents (pull to set how wide)");
        ToolTipService.SetToolTip(_swapSide, right ? "Move the contents to the left" : "Move the contents to the right");
        double room = docked ? width : 0, left = right ? 0 : room, rightRoom = right ? room : 0;
        Scroller.Margin = new Thickness(left, 0, rightRoom, 0);
        Tray.Margin = new Thickness(12 + left, 0, 12 + rightRoom, 16);
        TypeBar.Margin = new Thickness(12 + left, 0, 12 + rightRoom, 76);
        ToastBox.Margin = new Thickness(16 + left, 16, 16 + rightRoom, 16);
        if (changed && _started) RenderConversations();
    }

    /// <summary>The contents (or, one tap away at their foot, the archive), and the path in the page's header.</summary>
    void RenderConversations()
    {
        if (AppKind.IsCalendar) return;
        RenderCrumbs();
        // Not while a name is being typed or a page dragged: rebuilding the rows would drop them.
        if (_renaming is not null || _dragId is not null || !_contentsOpen) return;
        RebuildRows();
    }

    void RebuildRows()
    {
        var index = _session.Index;
        var archive = index.Outline(archived: true);
        if (_showArchived && archive.Count == 0) _showArchived = false;
        _contentsTitle.Text = _showArchived ? "ARCHIVED" : "CONTENTS";
        _archiveBack.Visibility = _showArchived ? Visibility.Visible : Visibility.Collapsed;
        _newPage.Visibility = _showArchived ? Visibility.Collapsed : Visibility.Visible;
        int roots = archive.Count(r => r.Depth == 0);
        _archivedToggle.Visibility = _showArchived || roots == 0 ? Visibility.Collapsed : Visibility.Visible;
        _archivedToggle.Content = $"Archived ({roots})";

        _conversationList.Children.Clear();
        foreach (var row in _showArchived ? archive : index.Outline(archived: false))
            _conversationList.Children.Add(Entry(row.Note, row.Depth, _showArchived));
    }

    string? _titleFor;

    /// <summary>
    /// The title box at the top of the page: what is typed there names the page, once you're done (Enter, or leaving the box).
    /// Left empty, the automatic title from the first thing the model heard shows in grey.
    /// </summary>
    void SetUpTitleBox()
    {
        TitleBox.Visibility = Visibility.Visible;
        TitleBox.FontFamily = _handFont;
        TitleBox.Foreground = _uiText;
        TitleBox.BorderBrush = _rule;
        async Task Save()
        {
            if (_titleFor is not { } id || _session.Index.Find(id) is not { } page) return;
            if (TitleBox.Text.Trim() == page.CustomTitle) return;
            await _session.RenameConversationAsync(id, TitleBox.Text);
        }
        TitleBox.LostFocus += (_, _) => Guard(Save);
        TitleBox.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; Focus(FocusState.Programmatic); }
            else if (e.Key == Windows.System.VirtualKey.Escape)
            {
                e.Handled = true;
                TitleBox.Text = _session.Index.Find(_titleFor)?.CustomTitle ?? "";
                Focus(FocusState.Programmatic);
            }
        };
    }

    void RenderTitle()
    {
        var page = _session.Index.Find(_session.CurrentId);
        TitleBox.PlaceholderText = page is { AutoTitle.Length: > 0 } ? page.AutoTitle : "Title";
        // Not while it is being typed in, unless another page was opened meanwhile.
        if (TitleBox.FocusState != FocusState.Unfocused && _titleFor == _session.CurrentId) return;
        _titleFor = _session.CurrentId;
        TitleBox.Text = page?.CustomTitle ?? "";
    }

    void RenderCrumbs()
    {
        RenderTitle();
        // Only the pages above this one: its own name is in the title box below.
        var path = _session.Index.Path(_session.CurrentId);
        Crumbs.Children.Clear();
        bool nested = path.Count > 1;
        Crumbs.Visibility = nested ? Visibility.Visible : Visibility.Collapsed;
        if (!nested) return;
        TextBlock Label(string text) => new() { Text = text.ToUpperInvariant(), FontSize = 13, FontWeight = Windows.UI.Text.FontWeights.SemiBold, CharacterSpacing = 60, Foreground = _muted, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 220, VerticalAlignment = VerticalAlignment.Center };
        for (int i = 0; i < path.Count; i++)
        {
            var page = path[i];
            if (i > 0) Crumbs.Children.Add(new TextBlock { Text = "›", Foreground = _muted, Margin = new Thickness(2, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center });
            if (i == path.Count - 1)
                continue;
            var label = Label(page.Title);
            label.TextDecorations = Windows.UI.Text.TextDecorations.Underline;
            var up = new Button { Content = label, Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0), Padding = new Thickness(6, 4, 6, 4) };
            ToolTipService.SetToolTip(up, "Open " + page.Title);
            up.Click += (_, _) => Guard(() => OpenPageAsync(page.Id));
            Crumbs.Children.Add(up);
        }
    }

    async Task OpenPageAsync(string id)
    {
        if (!Wide) ShowContents(false, remember: false);
        _armedDelete = null;
        await _session.OpenConversationAsync(id);
        RenderConversations();
    }

    /// <summary>
    /// One page in the contents: a fold arrow when it has pages under it, its name in the hand, and when it was written in. The open
    /// page (and one under the mouse) also shows what can be done with it. Pages are dragged by their rows: onto the top or bottom
    /// of another to go before or after it, onto its middle to go under it.
    /// </summary>
    FrameworkElement Entry(Conversation c, int depth, bool archive)
    {
        var index = _session.Index;
        bool current = c.Id == _session.CurrentId, armed = _armedDelete == c.Id;
        int kids = index.Children(c.Id).Count(k => archive || !k.Archived);

        var row = new Grid { Height = RowHeight, Padding = new Thickness(depth * Indent, 0, 0, 0), Background = new SolidColorBrush(Colors.Transparent) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Indent) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var rule = new Rectangle { Height = 1, Fill = _rule, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(-depth * Indent, 0, 0, 0), IsHitTestVisible = false };
        Grid.SetColumnSpan(rule, 4);
        row.Children.Add(rule);

        var fold = new Button
        {
            Content = new FontIcon { Glyph = c.Collapsed ? "\uE76C" : "\uE70D", FontSize = 10 },
            Width = Indent, Height = RowHeight - 4, Padding = new Thickness(0), BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Colors.Transparent), Foreground = _muted,
            Visibility = kids > 0 ? Visibility.Visible : Visibility.Collapsed,
        };
        ToolTipService.SetToolTip(fold, c.Collapsed ? "Show the pages under it" : "Fold the pages under it");
        fold.Click += (_, _) => Guard(() => _session.SetCollapsedAsync(c.Id, !c.Collapsed));
        row.Children.Add(fold);

        if (_renaming == c.Id)
        {
            var box = new TextBox { Text = c.CustomTitle.Length > 0 ? c.CustomTitle : c.AutoTitle, PlaceholderText = "Name (empty for the automatic one)", MaxLength = 80, FontFamily = _handFont, FontSize = 18, VerticalAlignment = VerticalAlignment.Center };
            bool done = false;
            async Task Commit()
            {
                if (done) return;
                done = true;
                _renaming = null;
                await _session.RenameConversationAsync(c.Id, box.Text);
                RenderConversations();
            }
            box.KeyDown += (_, e) => Guard(async () =>
            {
                if (e.Key == Windows.System.VirtualKey.Enter) await Commit();
                else if (e.Key == Windows.System.VirtualKey.Escape) { done = true; _renaming = null; RenderConversations(); }
            });
            box.LostFocus += (_, _) => Guard(() => Commit());
            Grid.SetColumn(box, 1);
            Grid.SetColumnSpan(box, 3);
            row.Children.Add(box);
            box.Loaded += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };
            return row;
        }

        var title = new TextBlock
        {
            Text = c.Title, FontFamily = _handFont, FontSize = 21, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, Foreground = current ? _claudeInk : _uiText, Margin = new Thickness(4, 0, 4, 0),
            TextDecorations = current ? Windows.UI.Text.TextDecorations.Underline : Windows.UI.Text.TextDecorations.None,
        };
        ToolTipService.SetToolTip(title, c.Title);
        var titleArea = new Border { Child = title, Background = new SolidColorBrush(Colors.Transparent) };
        titleArea.Tapped += (_, e) => { e.Handled = true; Guard(() => OpenPageAsync(c.Id)); };
        Grid.SetColumn(titleArea, 1);
        row.Children.Add(titleArea);

        var when = new TextBlock
        {
            Text = c.Collapsed && kids > 0 ? $"{kids} more" : ConversationIndex.When(c.Updated, DateTimeOffset.UtcNow),
            FontSize = 12, Foreground = _muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 4, 0),
        };
        Grid.SetColumn(when, 2);
        row.Children.Add(when);

        var acts = new StackPanel { Orientation = Orientation.Horizontal };
        Button Act(string glyph, string tip, Func<Task> run)
        {
            var b = new Button { Content = new FontIcon { Glyph = glyph, FontSize = 13 }, Width = 30, Height = 30, Padding = new Thickness(0), BorderThickness = new Thickness(0), Background = new SolidColorBrush(Colors.Transparent) };
            ToolTipService.SetToolTip(b, tip);
            AutomationProperties.SetName(b, tip);
            b.Click += (_, _) => Guard(run);
            acts.Children.Add(b);
            return b;
        }
        Task Rename()
        {
            _renaming = c.Id;
            _armedDelete = null;
            RebuildRows();
            return Task.CompletedTask;
        }
        if (!archive)
        {
            Act("\uE710", "A new page under this one", async () =>
            {
                if (!Wide) ShowContents(false, remember: false);
                await _session.NewConversationAsync(parentId: c.Id);
            });
            Act("\uE70F", "Rename", Rename);
            Act("\uE7B8", kids > 0 ? "Archive, with the pages under it" : "Archive (it stays under Archived)", async () =>
            {
                _armedDelete = null;
                await _session.ArchiveConversationAsync(c.Id, true);
                RenderConversations();
            });
        }
        else
        {
            // Only a page archived itself comes back; the pages under it go with it.
            if (depth == 0)
                Act("\uE7A7", "Back to the contents", async () =>
                {
                    _armedDelete = null;
                    await _session.ArchiveConversationAsync(c.Id, false);
                    RenderConversations();
                });
            Act("\uE70F", "Rename", Rename);
            var delete = Act("\uE74D", armed ? "Tap again to delete this page for good" + (kids > 0 ? ", with the pages under it" : "") : "Delete for good", async () =>
            {
                if (_armedDelete != c.Id)
                {
                    _armedDelete = c.Id;
                    RenderConversations();
                    return;
                }
                _armedDelete = null;
                await _session.DeleteConversationAsync(c.Id);
                RenderConversations();
            });
            if (armed)
            {
                delete.Content = new TextBlock { Text = "Delete?", FontSize = 12, FontWeight = Windows.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(Hex(0xC2402A)) };
                delete.Width = double.NaN;
                delete.Padding = new Thickness(6, 0, 6, 0);
            }
        }
        Grid.SetColumn(acts, 3);
        row.Children.Add(acts);
        void ShowActs(bool show)
        {
            acts.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            when.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        }
        ShowActs(current || armed);
        row.PointerEntered += (_, e) => { if (e.Pointer.PointerDeviceType == Windows.Devices.Input.PointerDeviceType.Mouse) ShowActs(true); };
        row.PointerExited += (_, _) => ShowActs(current || armed);

        if (!archive) MakeDraggable(row, c, depth);
        return row;
    }

    void MakeDraggable(Grid row, Conversation c, int depth)
    {
        // The line or frame showing where a dragged page would land.
        var mark = new Rectangle { IsHitTestVisible = false, Visibility = Visibility.Collapsed, Stroke = _claudeInk, Fill = _claudeInk };
        Grid.SetColumn(mark, 1);
        Grid.SetColumnSpan(mark, 3);
        row.Children.Add(mark);
        ConversationIndex.Place? place = null;

        row.CanDrag = true;
        row.DragStarting += (_, e) =>
        {
            _dragId = c.Id;
            e.Data.SetText(c.Title);
            e.Data.RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
            row.Opacity = 0.45;
        };
        row.DropCompleted += (_, _) =>
        {
            row.Opacity = 1;
            _dragId = null;
            RenderConversations();
        };
        row.AllowDrop = true;
        row.DragOver += (_, e) =>
        {
            e.Handled = true;
            // A page and what is under it move together, so none of those can be where it lands.
            if (_dragId is null || _session.Index.Subtree(_dragId).Any(s => s.Id == c.Id))
            {
                e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;
                mark.Visibility = Visibility.Collapsed;
                return;
            }
            double f = e.GetPosition(row).Y / Math.Max(1, row.ActualHeight);
            place = f < 0.28 ? ConversationIndex.Place.Before : f > 0.72 ? ConversationIndex.Place.After : ConversationIndex.Place.Inside;
            e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
            e.DragUIOverride.Caption = place switch
            {
                ConversationIndex.Place.Before => "Before " + c.Title,
                ConversationIndex.Place.After => "After " + c.Title,
                _ => "Under " + c.Title,
            };
            mark.Visibility = Visibility.Visible;
            if (place == ConversationIndex.Place.Inside)
            {
                mark.Height = double.NaN;
                mark.VerticalAlignment = VerticalAlignment.Stretch;
                mark.Fill = null;
                mark.StrokeThickness = 1.5;
                mark.StrokeDashArray = new DoubleCollection { 3, 2 };
            }
            else
            {
                mark.Height = 2;
                mark.VerticalAlignment = place == ConversationIndex.Place.Before ? VerticalAlignment.Top : VerticalAlignment.Bottom;
                mark.Fill = _claudeInk;
                mark.StrokeThickness = 0;
            }
        };
        row.DragLeave += (_, _) => mark.Visibility = Visibility.Collapsed;
        row.Drop += (_, e) => Guard(async () =>
        {
            e.Handled = true;
            mark.Visibility = Visibility.Collapsed;
            if (_dragId is not { } id || place is not { } where) return;
            _dragId = null;
            await _session.MoveConversationAsync(id, c.Id, where);
        });
    }

    void Settings_Click(object sender, RoutedEventArgs e) => Guard(() => PromptForSignInAsync());

    void Ask_Click(object sender, RoutedEventArgs e) => Guard(() => _session.AskOrStopAsync());

    // ---------- the page's screen (IPageView) ----------

    IReadOnlyList<StrokeSpan> IPageView.Strokes() =>
        Strokes.GetStrokes().Select(s => new StrokeSpan(s.Id, s.BoundingRect.Y, s.BoundingRect.Y + s.BoundingRect.Height)).ToList();

    void IPageView.ShiftStrokes(double anchor, double delta, IReadOnlySet<uint> keep)
    {
        OnStrokes(s => !keep.Contains(s.Id) && s.BoundingRect.Y >= anchor, () => Strokes.MoveSelected(new Point(0, delta)));
    }

    void IPageView.MoveStrokes(IReadOnlyCollection<uint> ids, double dx, double dy) => MoveInk(ids, dx, dy);

    bool IPageView.DeleteStroke(uint id) => OnStrokes(s => s.Id == id, () => Strokes.DeleteSelected());

    void MoveInk(IReadOnlyCollection<uint> ids, double dx, double dy) =>
        OnStrokes(s => ids.Contains(s.Id), () => Strokes.MoveSelected(new Point(dx, dy)));

    /// <summary>
    /// Windows moves and deletes ink by selecting it: this selects the strokes that <paramref name="which"/> picks for as long as
    /// <paramref name="work"/> takes, then gives the user's own selection back. False when it picks none.
    /// </summary>
    bool OnStrokes(Func<InkStroke, bool> which, Action work)
    {
        var all = Strokes.GetStrokes();
        var picked = all.Where(which).Select(s => s.Id).ToHashSet();
        if (picked.Count == 0) return false;
        var selected = all.Where(s => s.Selected).Select(s => s.Id).ToHashSet();
        foreach (var s in all) s.Selected = picked.Contains(s.Id);
        work();
        foreach (var s in Strokes.GetStrokes()) s.Selected = selected.Contains(s.Id);
        if (_inkSelected) UpdateInkFrame();
        return true;
    }

    IReadOnlyList<(double X, double Y)>? IPageView.StrokePoints(uint id) =>
        Strokes.GetStrokes().FirstOrDefault(s => s.Id == id)?.GetInkPoints().Select(p => ((double)p.Position.X, (double)p.Position.Y)).ToList();

    object? IPageView.TakeStroke(uint id)
    {
        var stroke = Strokes.GetStrokes().FirstOrDefault(s => s.Id == id);
        if (stroke is null) return null;
        var copy = new List<InkStroke> { stroke.Clone() };
        return ((IPageView)this).DeleteStroke(id) ? copy : null;
    }

    void IPageView.RestoreStrokes(object token)
    {
        foreach (var copy in (List<InkStroke>)token) Strokes.AddStroke(copy);
    }

    void IPageView.ClearStrokes() => Strokes.Clear();

    void IPageView.NoteAdded(NoteModel note)
    {
        var block = new TextBlock
        {
            Text = note.Shown,
            FontFamily = _handFont,
            FontSize = FontPx,
            LineHeight = LineHeight,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            TextWrapping = TextWrapping.WrapWholeWords,
            Foreground = note.IsTyped ? _uiText : _claudeInk,
            Width = TextWidth,
            Opacity = note.IsHint ? 0.8 : 1,
            IsTextScaleFactorEnabled = false,
        };
        var tick = new Rectangle { Width = 2.5, RadiusX = 1.25, RadiusY = 1.25, Fill = note.IsTyped ? _uiText : _claudeInk, Opacity = note.IsHint ? 0.35 : 0.6 };
        Canvas.SetLeft(block, MarginX);
        Canvas.SetLeft(tick, MarginX - 31);
        NoteLayer.Children.Add(tick);
        NoteLayer.Children.Add(block);
        note.View = new NoteVisual { Block = block, Tick = tick };
    }

    void IPageView.NoteChanged(NoteModel note) => Visual(note).Block.Text = note.Shown;

    void IPageView.NoteRemoved(NoteModel note)
    {
        var visual = Visual(note);
        NoteLayer.Children.Remove(visual.Block);
        NoteLayer.Children.Remove(visual.Tick);
        foreach (var d in note.Drawings) RemoveDrawing(d);
    }

    void IPageView.DrawingAdded(NoteModel note, DrawingModel drawing)
    {
        var visual = new DrawingVisual { Note = note, Drawing = drawing };
        drawing.View = visual;
        BuildVisual(visual); // sized when the note is measured
    }

    void IPageView.DrawingsCleared(NoteModel note)
    {
        foreach (var d in note.Drawings) RemoveDrawing(d);
    }

    /// <summary>The model redrew a drawing in place, the user edited it, or undo brought an older one back: it is built again from its markup (the truth). The note is measured next, which makes room for it.</summary>
    void IPageView.DrawingChanged(NoteModel note, DrawingModel drawing)
    {
        var visual = VisualOf(drawing);
        BuildVisual(visual);
        ScheduleFrameUpdate();
    }

    /// <summary>Layouts are native controls here, so their parts can be selected, moved, turned, resized and deleted (MainPage.Editing.cs).</summary>
    bool IPageView.CanEdit => true;

    Task IPageView.MeasureAsync(NoteModel note)
    {
        Remeasure(note);
        return Task.CompletedTask;
    }

    void IPageView.Place(NoteModel note) => Position(note);
    void IPageView.ContentChanged() => UpdateSheetHeight();
    void IPageView.EnsureVisible(double bottom) => EnsureVisible(bottom);

    void IPageView.PageShown()
    {
        _inkDrag = null; // what it was dragging went with the page before
        _inkSelected = false;
        UpdateInkFrame();
        ApplyTheme(recolorInk: true); // loaded strokes take the current theme's value of their colour
        LayoutSheet();
        Scroller.ChangeView(null, 0, null);
    }

    async Task<byte[]> IPageView.RenderSnapshotAsync(IReadOnlyList<uint> strokeIds, SnapshotContext? context)
    {
        var wanted = strokeIds.ToHashSet();
        var strokes = Strokes.GetStrokes().Where(s => wanted.Contains(s.Id)).ToList();
        if (context is null) return await InkSnapshot.RenderPngAsync(strokes);

        var earlierIds = context.EarlierInk.ToHashSet();
        var earlier = Strokes.GetStrokes().Where(s => earlierIds.Contains(s.Id)).ToList();
        // Each reply's words and each of its drawings are drawn into the picture on their own.
        var shown = new List<PageReply>();
        foreach (var n in context.Replies)
        {
            var block = Visual(n).Block;
            if (n.Text.Length > 0)
                shown.Add(new PageReply(new Rect(MarginX, n.Y + TextNudge, block.ActualWidth, block.ActualHeight), scale => RenderElementAsync(block, scale)));
            foreach (var d in n.Drawings)
            {
                var visual = VisualOf(d);
                shown.Add(new PageReply(new Rect(MarginX, Canvas.GetTop(visual.Host), visual.Host.ActualWidth, visual.Host.ActualHeight), scale => RenderDrawingAsync(visual, scale)));
            }
        }
        return await InkSnapshot.RenderPngAsync(strokes, new PageContext(earlier, shown));
    }

    static async Task<RenderedText> RenderElementAsync(FrameworkElement element, double scale)
    {
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(element, (int)Math.Ceiling(element.ActualWidth * scale), (int)Math.Ceiling(element.ActualHeight * scale));
        var pixels = await bitmap.GetPixelsAsync();
        return new RenderedText(pixels.ToArray(), bitmap.PixelWidth, bitmap.PixelHeight);
    }

    Task<CodexSignIn?> IPageView.RequestSignInAsync(ModelProvider provider) => PromptForSignInAsync(provider);
    void IPageView.Toast(string message, double seconds) => ShowToast(message, seconds);

    /// <summary>A note that couldn't be sent: its words come back into the box (ahead of anything typed since).</summary>
    void IPageView.RestoreTyped(string text)
    {
        ShowTypeBar(true);
        TypeBox.Text = TypeBox.Text.Length > 0 ? text + "\n" + TypeBox.Text : text;
        TypeBox.SelectionStart = TypeBox.Text.Length;
    }

    void IPageView.StateChanged(PageState state)
    {
        AskLabel.Text = AppKind.IsCalendar ? "Add" : state.Busy ? "Stop" : "Ask";
        BusyRing.IsActive = state.Busy;
        AskIcon.Visibility = state.Busy ? Visibility.Collapsed : Visibility.Visible;
        AskButton.IsEnabled = state.CanAsk;
    }

    // ---------- connected apps ----------

    static readonly (string Name, string Url)[] AppPresets =
    {
        ("todoist", "https://ai.todoist.net/mcp"),
    };


    readonly McpOAuth _oauth = new();
    readonly McpRegistry _registry = new();

    async Task ShowAppsAsync()
    {
        using var cts = new CancellationTokenSource();
        var list = new StackPanel { Spacing = 10 };
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 380, Opacity = 0.75 };

        string? tokenEditing = null; // the app whose access token is being typed

        void Render()
        {
            list.Children.Clear();
            var apps = ConnectorStore.List();
            if (apps.Count == 0)
                list.Children.Add(new TextBlock { Text = "No apps yet. Find one in the registry below, or add one by address.", Opacity = 0.75, TextWrapping = TextWrapping.Wrap });
            foreach (var app in apps)
            {
                var row = new Grid { ColumnSpacing = 8, Width = 380 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var status = app.Access switch
                {
                    AppAccess.Open => "No sign-in needed",
                    AppAccess.Token => app.Ready ? "Access token saved" : "Needs an access token",
                    _ => app.Ready ? "Signed in" : "Not signed in",
                };
                var label = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                label.Children.Add(new TextBlock { Text = app.Name, FontWeight = Windows.UI.Text.FontWeights.SemiBold });
                label.Children.Add(new TextBlock { Text = status, FontSize = 12, Opacity = 0.75 });
                row.Children.Add(label);

                if (app.Access != AppAccess.Open)
                {
                    var action = new Button { Content = app.Access == AppAccess.Token ? (app.Ready ? "Remove token" : "Add token") : (app.Ready ? "Sign out" : "Sign in") };
                    action.Click += (_, _) => Guard(async () =>
                    {
                        if (app.Ready)
                        {
                            ConnectorStore.SignOut(app.Name);
                            Render();
                            return;
                        }
                        if (app.Access == AppAccess.Token)
                        {
                            tokenEditing = app.Name;
                            Render();
                            return;
                        }
                        action.IsEnabled = false;
                        message.Text = $"Finish signing in to {app.Name} in your browser. This page continues when you come back.";
                        try
                        {
                            await SignInAsync(app, cts.Token);
                            message.Text = "";
                        }
                        catch (OperationCanceledException)
                        {
                            message.Text = "";
                        }
                        catch (Exception ex)
                        {
                            message.Text = $"Couldn't sign in to {app.Name}: {ex.Message}";
                        }
                        Render();
                    });
                    Grid.SetColumn(action, 1);
                    row.Children.Add(action);
                }

                var remove = new Button { Content = new FontIcon { Glyph = "\uE74D", FontSize = 14 } };
                ToolTipService.SetToolTip(remove, "Remove");
                remove.Click += (_, _) =>
                {
                    ConnectorStore.Remove(app.Name);
                    Render();
                };
                Grid.SetColumn(remove, 2);
                row.Children.Add(remove);
                list.Children.Add(row);

                if (tokenEditing == app.Name)
                {
                    var box = new PasswordBox { PlaceholderText = "Access token from the service", Width = 380 };
                    var save = new Button { Content = "Save token" };
                    save.Click += (_, _) =>
                    {
                        var token = box.Password.Trim();
                        if (token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) token = token[7..].Trim();
                        if (token.Length == 0) return;
                        ConnectorStore.SaveToken(app.Name, token);
                        tokenEditing = null;
                        Render();
                    };
                    var cancel = new Button { Content = "Cancel" };
                    cancel.Click += (_, _) =>
                    {
                        tokenEditing = null;
                        Render();
                    };
                    var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    buttons.Children.Add(save);
                    buttons.Children.Add(cancel);
                    list.Children.Add(box);
                    list.Children.Add(buttons);
                }
            }
        }

        /// <summary>Adds a server and finds out how it lets you in, so the right button shows up.</summary>
        async Task AddAppAsync(string wantedName, string url, bool tokenRequired, OAuthClient? client = null)
        {
            var name = ConnectorStore.UniqueName(wantedName);
            string access;
            try
            {
                message.Text = $"Checking how {name} lets you in…";
                var found = await _oauth.InspectAsync(url, cts.Token);
                access = found switch
                {
                    McpAccess.SignIn => AppAccess.SignIn,
                    McpAccess.Token => AppAccess.Token,
                    _ => tokenRequired ? AppAccess.Token : AppAccess.Open,
                };
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                message.Text = $"Couldn't add {name}: {ex.Message}";
                return;
            }
            if (client is not null && access == AppAccess.Open) access = AppAccess.SignIn; // the user says it signs in, though the probe was let in
            if (client is not null && access != AppAccess.SignIn)
            {
                message.Text = $"Couldn't add {name}: it doesn't use a browser sign-in, so a client ID is of no use.";
                return;
            }
            ConnectorStore.Add(name, url, access, client);
            message.Text = access switch
            {
                AppAccess.SignIn => $"Added {name}. Sign in to use it.",
                AppAccess.Token => $"Added {name}. It needs an access token: get one from the service, then tap Add token.",
                _ => $"Added {name}. It needs no sign-in.",
            };
            Render();
        }

        // ----- the MCP registry: any server published there that is hosted online -----
        var searchBox = new TextBox { PlaceholderText = "Search the registry (todo, github, calendar…)", Width = 380 };
        var searchButton = new Button { Content = "Search" };
        var results = new StackPanel { Spacing = 10, Width = 380 };
        var resultsNote = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.75, MaxWidth = 380 };
        var moreButton = new Button { Content = "More results", Visibility = Visibility.Collapsed };
        string? nextCursor = null, lastQuery = null;
        int shown = 0, hidden = 0;

        UIElement ResultRow(RegistryServer server)
        {
            var box = new StackPanel { Spacing = 6 };
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var label = new StackPanel();
            label.Children.Add(new TextBlock { Text = server.Title, FontWeight = Windows.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            label.Children.Add(new TextBlock { Text = server.Host + (server.Remote.TokenRequired ? " · needs an access token" : ""), FontSize = 12, Opacity = 0.75, TextTrimming = TextTrimming.CharacterEllipsis });
            if (server.Description.Length > 0)
                label.Children.Add(new TextBlock { Text = server.Description, FontSize = 12, MaxLines = 2, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis });
            row.Children.Add(label);

            var addButton = new Button { Content = "Add", VerticalAlignment = VerticalAlignment.Top };
            Grid.SetColumn(addButton, 1);
            row.Children.Add(addButton);
            box.Children.Add(row);

            addButton.Click += (_, _) => Guard(async () =>
            {
                if (server.Remote.Variables.Count == 0)
                {
                    addButton.IsEnabled = false;
                    await AddAppAsync(McpRegistry.Slug(server.Name), server.Remote.Url, server.Remote.TokenRequired);
                    addButton.IsEnabled = true;
                    return;
                }

                // The address has blanks (an account or region name): ask for them first.
                addButton.IsEnabled = false;
                var getters = new Dictionary<string, Func<string>>();
                var form = new StackPanel { Spacing = 6 };
                foreach (var v in server.Remote.Variables)
                {
                    form.Children.Add(new TextBlock { Text = (v.Description.Length > 0 ? v.Description : v.Name) + (v.Required ? " *" : ""), FontSize = 12, TextWrapping = TextWrapping.Wrap });
                    if (v.Choices.Count > 0)
                    {
                        var choice = new ComboBox { ItemsSource = v.Choices.ToList(), Width = 380 };
                        choice.SelectedIndex = Math.Max(0, v.Choices.ToList().IndexOf(v.Default));
                        form.Children.Add(choice);
                        getters[v.Name] = () => choice.SelectedItem as string ?? "";
                    }
                    else
                    {
                        var text = new TextBox { Text = v.Default, PlaceholderText = v.Name, Width = 380 };
                        form.Children.Add(text);
                        getters[v.Name] = () => text.Text;
                    }
                }
                var confirm = new Button { Content = "Add " + server.Title };
                confirm.Click += (_, _) => Guard(async () =>
                {
                    var url = server.Remote.Resolve(getters.ToDictionary(g => g.Key, g => g.Value()));
                    if (url is null)
                    {
                        message.Text = "Fill in the starred boxes with plain values (no slashes or spaces).";
                        return;
                    }
                    confirm.IsEnabled = false;
                    await AddAppAsync(McpRegistry.Slug(server.Name), url, server.Remote.TokenRequired);
                    box.Children.Remove(form);
                    addButton.IsEnabled = true;
                });
                form.Children.Add(confirm);
                box.Children.Add(form);
            });
            return box;
        }

        async Task SearchRegistryAsync(bool more)
        {
            searchButton.IsEnabled = moreButton.IsEnabled = false;
            try
            {
                if (!more)
                {
                    lastQuery = searchBox.Text;
                    results.Children.Clear();
                    shown = hidden = 0;
                }
                resultsNote.Text = "Searching…";
                var page = await _registry.SearchAsync(lastQuery, more ? nextCursor : null, cts.Token);
                foreach (var server in page.Servers) results.Children.Add(ResultRow(server));
                shown += page.Servers.Count;
                hidden += page.Hidden;
                nextCursor = page.NextCursor;
                moreButton.Visibility = nextCursor is null ? Visibility.Collapsed : Visibility.Visible;
                resultsNote.Text = shown == 0 && nextCursor is null
                    ? "Nothing found."
                    : $"{shown} found" + (hidden > 0 ? $"; {hidden} more can't be used here (they run on your own PC, or need a kind of sign-in this app can't do)." : ".");
            }
            catch (OperationCanceledException)
            {
                resultsNote.Text = "";
            }
            catch (Exception ex)
            {
                resultsNote.Text = "Couldn't search the registry: " + ex.Message;
            }
            searchButton.IsEnabled = moreButton.IsEnabled = true;
        }
        searchButton.Click += (_, _) => Guard(() => SearchRegistryAsync(more: false));
        moreButton.Click += (_, _) => Guard(() => SearchRegistryAsync(more: true));
        searchBox.KeyDown += (_, e) => Guard(async () =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) await SearchRegistryAsync(more: false);
        });

        // ----- adding one by address -----
        var presets = new ComboBox { PlaceholderText = "Pick a service, or fill in the two boxes", Width = 380, ItemsSource = AppPresets.Select(p => p.Name).ToList() };
        var nameBox = new TextBox { PlaceholderText = "Name", Width = 380 };
        var urlBox = new TextBox { PlaceholderText = "https://server/mcp", Width = 380 };
        // For services that don't let apps register themselves (Google's): an OAuth client the user created with the service.
        var clientNote = new TextBlock
        {
            Text = "Sign-in client, only for services that don't let apps register themselves. Create an OAuth client with the service, register " + McpOAuth.RedirectUri + " as its redirect address, and paste its ID and secret here. The secret is kept in Credential Manager.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.75,
            Width = 380,
        };
        var clientIdBox = new TextBox { PlaceholderText = "Client ID", Width = 380 };
        var clientSecretBox = new PasswordBox { PlaceholderText = "Client secret (if it has one)", Width = 380 };
        var scopeBox = new TextBox { PlaceholderText = "Scopes, separated by spaces (empty: what the server asks for)", Width = 380 };
        presets.SelectionChanged += (_, _) =>
        {
            if (presets.SelectedIndex < 0) return;
            var preset = AppPresets[presets.SelectedIndex];
            nameBox.Text = preset.Name;
            urlBox.Text = preset.Url;
        };
        var add = new Button { Content = "Add" };
        add.Click += (_, _) => Guard(async () =>
        {
            // Names go to the API as server names, so keep them to letters, digits and dashes.
            var name = System.Text.RegularExpressions.Regex.Replace(nameBox.Text.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
            var url = urlBox.Text.Trim();
            if (name.Length == 0 || !McpRegistry.IsPublicHttps(url))
            {
                message.Text = "An app needs a name and an https address that is reachable from the internet.";
                return;
            }
            add.IsEnabled = false;
            var id = clientIdBox.Text.Trim();
            if (id.Length > 0 && (id.Any(char.IsWhiteSpace) || id.Length > 300))
            {
                message.Text = "That client ID doesn't look right.";
                add.IsEnabled = true;
                return;
            }
            OAuthClient? client = id.Length == 0 ? null : new OAuthClient(id, clientSecretBox.Password.Trim() is { Length: > 0 } secret ? secret : null, scopeBox.Text.Trim());
            await AddAppAsync(name, url, tokenRequired: false, client);
            nameBox.Text = urlBox.Text = clientIdBox.Text = clientSecretBox.Password = scopeBox.Text = "";
            presets.SelectedIndex = -1;
            add.IsEnabled = true;
        });

        // ----- which calendars the model may use: the account's calendars as check boxes; a tick is kept as soon as it is made -----
        StackPanel CalendarPicker(Func<CancellationToken, Task<List<(string Id, string Label, bool Used)>>> load, Action<IEnumerable<string>> save)
        {
            var picker = new StackPanel { Spacing = 4 };
            picker.Children.Add(new TextBlock { Text = "Loading your calendars…", FontSize = 12, Opacity = 0.75 });

            async Task FillAsync()
            {
                try
                {
                    var calendars = await load(cts.Token);
                    picker.Children.Clear();
                    picker.Children.Add(new TextBlock { Text = calendars.Count == 0 ? "No calendars found." : "Calendars the model can use:", FontSize = 12, Opacity = 0.75 });
                    var ticks = new List<(CheckBox Tick, string Id)>();
                    void Changed(object sender, RoutedEventArgs e)
                    {
                        var picked = ticks.Where(t => t.Tick.IsChecked == true).Select(t => t.Id).ToList();
                        save(picked);
                        message.Text = picked.Count == 0 ? "No calendar is ticked, so the model can't use any of them." : "";
                    }
                    foreach (var calendar in calendars)
                    {
                        var tick = new CheckBox { Content = new TextBlock { Text = calendar.Label, TextWrapping = TextWrapping.Wrap, FontSize = 12, Width = 330 }, IsChecked = calendar.Used };
                        tick.Checked += Changed;
                        tick.Unchecked += Changed;
                        ticks.Add((tick, calendar.Id));
                        picker.Children.Add(tick);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    picker.Children.Clear();
                    picker.Children.Add(new TextBlock { Text = ex.Message, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.75 });
                }
            }
            _ = FillAsync();
            return picker;
        }

        // ----- Google Calendar: through Google's own API, with an OAuth client the user made in their own Google Cloud project -----
        var google = new StackPanel { Spacing = 8, Width = 380 };
        var googleIdBox = new TextBox { PlaceholderText = "Client ID (ends in .apps.googleusercontent.com)", Width = 380 };
        var googleSecretBox = new PasswordBox { PlaceholderText = "Client secret", Width = 380 };
        var googleWrite = new CheckBox
        {
            Content = new TextBlock { Text = "Also let the model add, change and delete events (asks Google for more access; it only does so when you ask it to)", TextWrapping = TextWrapping.Wrap, FontSize = 12, Width = 330 },
        };

        void RenderGoogle()
        {
            google.Children.Clear();
            google.Children.Add(new TextBlock { Text = "Google Calendar", FontWeight = Windows.UI.Text.FontWeights.SemiBold });
            var book = GoogleStore.Book;
            if (book.Connected)
            {
                google.Children.Add(new TextBlock
                {
                    Text = "Connected. " + (book.CanWrite ? "The model can read your events and, when you ask it to, add, change and delete them." : "The model can read your events (it can't change them)."),
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Opacity = 0.75,
                });
                google.Children.Add(CalendarPicker(
                    async ct =>
                    {
                        var chosen = book.Calendars();
                        return (await new GoogleCalendar(token => book.AccessTokenAsync(_oauth, token)).ListCalendarsAsync(ct))
                            .Select(c => (c.Id, c.Writable ? c.Name : c.Name + " (read only)", GoogleCalendar.IsUsed(c, chosen))).ToList();
                    },
                    ids => book.SaveCalendars(ids)));
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                async Task Disconnect(bool forget)
                {
                    if (book.TokenToRevoke() is { } token)
                    {
                        try { await GoogleCalendar.RevokeAsync(token, ct: cts.Token); }
                        catch (Exception) { /* forgotten here either way; it can be removed in the Google account's security page */ }
                    }
                    if (forget) book.Forget(); else book.SignOut();
                    message.Text = forget ? "Google Calendar and its OAuth client are forgotten." : "Disconnected from Google Calendar.";
                    RenderGoogle();
                }
                var disconnect = new Button { Content = "Disconnect" };
                disconnect.Click += (_, _) => Guard(() => Disconnect(false));
                var forgetButton = new Button { Content = "Forget client" };
                forgetButton.Click += (_, _) => Guard(() => Disconnect(true));
                buttons.Children.Add(disconnect);
                buttons.Children.Add(forgetButton);
                google.Children.Add(buttons);
                return;
            }
            google.Children.Add(new TextBlock
            {
                Text = "Lets the model read your Google Calendar. Google needs an OAuth client of your own: in a Google Cloud project, enable the Google Calendar API, set up the OAuth consent screen (add yourself as a test user), create a \"Web application\" client, and register " + McpOAuth.RedirectUri + " as its redirect address. Then paste the client's ID and secret here and connect; you approve it in your browser. The secret is kept in Credential Manager.",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Opacity = 0.75,
            });
            if (book.Client() is { } saved)
            {
                if (googleIdBox.Text.Length == 0) googleIdBox.Text = saved.ClientId;
                googleWrite.IsChecked = book.CanWrite;
                googleSecretBox.PlaceholderText = string.IsNullOrEmpty(saved.ClientSecret) ? "Client secret" : "Client secret (kept: leave empty to keep it)";
            }
            google.Children.Add(googleIdBox);
            google.Children.Add(googleSecretBox);
            google.Children.Add(googleWrite);
            var connect = new Button { Content = "Connect" };
            connect.Click += (_, _) => Guard(async () =>
            {
                connect.IsEnabled = false;
                try
                {
                    var id = googleIdBox.Text.Trim();
                    if (id.Length == 0 || id.Length > 300 || id.Any(char.IsWhiteSpace))
                        throw new InvalidOperationException("Paste the client ID of the OAuth client you made in Google Cloud (it ends in .apps.googleusercontent.com).");
                    // A secret left blank next to the same client ID is the one already kept.
                    var kept = book.Client() is { } current && current.ClientId == id ? current.ClientSecret : null;
                    var secret = googleSecretBox.Password.Trim() is { Length: > 0 } typed ? typed : kept;
                    book.SaveClient(new OAuthClient(id, secret), googleWrite.IsChecked == true);
                    var request = GoogleSignIn.Begin(book.Client()!, McpOAuth.RedirectUri, book.CanWrite);
                    message.Text = "Approve the connection in your browser. This page continues when you have.";
                    var query = await OAuthBroker.AuthorizeAsync(request.AuthorizeUrl, request.State, cts.Token);
                    book.SaveSession(await _oauth.FinishAsync(request, query, cts.Token));
                    message.Text = "Connected. Tick the calendars the model can use.";
                    googleSecretBox.Password = "";
                }
                catch (OperationCanceledException)
                {
                    message.Text = "";
                }
                catch (Exception ex)
                {
                    message.Text = "Couldn't connect to Google Calendar: " + ex.Message;
                }
                RenderGoogle();
            });
            google.Children.Add(connect);
        }

        // ----- Nextcloud calendar: signs in through the browser, so there is nothing to paste -----
        var nextcloud = new StackPanel { Spacing = 8, Width = 380 };
        var serverBox = new TextBox { PlaceholderText = "cloud.example.com", Width = 380 };

        void RenderNextcloud()
        {
            nextcloud.Children.Clear();
            nextcloud.Children.Add(new TextBlock { Text = "Nextcloud calendar", FontWeight = Windows.UI.Text.FontWeights.SemiBold });
            var account = NextcloudStore.Load();
            if (account is null)
            {
                nextcloud.Children.Add(new TextBlock
                {
                    Text = "Lets the model read your calendar, and add, change or delete events when you ask it to. You approve the connection in your browser; no password is typed here.",
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Opacity = 0.75,
                });
                nextcloud.Children.Add(serverBox);
                var connect = new Button { Content = "Connect" };
                connect.Click += (_, _) => Guard(async () =>
                {
                    connect.IsEnabled = false;
                    try
                    {
                        var server = Nextcloud.NormalizeServer(serverBox.Text) ?? throw new InvalidOperationException("Type the address of your Nextcloud, like cloud.example.com. It has to be https.");
                        message.Text = "Contacting Nextcloud…";
                        var start = await _nextcloud.BeginLoginAsync(server.ToString(), cts.Token);
                        if (!await Windows.System.Launcher.LaunchUriAsync(start.LoginUrl)) throw new InvalidOperationException("Couldn't open the browser.");
                        message.Text = "Approve the connection in your browser. This page continues when you have.";
                        var connected = await _nextcloud.WaitForLoginAsync(start, TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(10), cts.Token);
                        NextcloudStore.Save(connected);
                        message.Text = "Connected. Tick the calendars the model can use.";
                    }
                    catch (OperationCanceledException)
                    {
                        message.Text = "";
                    }
                    catch (Exception ex)
                    {
                        message.Text = "Couldn't connect to Nextcloud: " + ex.Message;
                    }
                    RenderNextcloud();
                });
                nextcloud.Children.Add(connect);
            }
            else
            {
                nextcloud.Children.Add(new TextBlock { Text = $"Connected as {account.User} on {new Uri(account.Server).Host}", FontSize = 12, Opacity = 0.75 });
                nextcloud.Children.Add(CalendarPicker(
                    async ct =>
                    {
                        var chosen = NextcloudStore.Calendars();
                        return (await _nextcloud.ListCalendarsAsync(account, ct))
                            .Select(c => (c.Segment, c.Label, chosen is null || chosen.Contains(c.Segment))).ToList();
                    },
                    segments => NextcloudStore.SaveCalendars(segments)));
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                var disconnect = new Button { Content = "Disconnect" };
                disconnect.Click += (_, _) => Guard(async () =>
                {
                    disconnect.IsEnabled = false;
                    await _nextcloud.RevokeAsync(account, cts.Token);
                    NextcloudStore.Clear();
                    message.Text = "Disconnected from Nextcloud.";
                    RenderNextcloud();
                });
                buttons.Children.Add(disconnect);
                nextcloud.Children.Add(buttons);
            }
        }
        RenderNextcloud();
        RenderGoogle();

        // ----- the calendar new events go to: those drawn in the calendar app, and those the model adds from the notebook -----
        var defaultCalendar = new StackPanel { Spacing = 6, Width = 380 };
        async Task RenderDefaultCalendarAsync()
        {
            defaultCalendar.Children.Clear();
            defaultCalendar.Children.Add(new TextBlock { Text = "New events", FontWeight = Windows.UI.Text.FontWeights.SemiBold });
            var nextcloudAccount = NextcloudStore.Load();
            var book = GoogleStore.Book;
            if (nextcloudAccount is null && !book.Connected)
            {
                defaultCalendar.Children.Add(new TextBlock { Text = "Connect a calendar above first.", FontSize = 12, Opacity = 0.75 });
                return;
            }
            var loading = new TextBlock { Text = "Loading your calendars…", FontSize = 12, Opacity = 0.75 };
            defaultCalendar.Children.Add(loading);
            try
            {
                var (options, problems) = await DefaultCalendar.OptionsAsync(
                    book.Connected ? new GoogleCalendar(token => book.AccessTokenAsync(_oauth, token)) : null, book.CanWrite, book.Calendars(),
                    _nextcloud, nextcloudAccount, NextcloudStore.Calendars(), cts.Token);
                defaultCalendar.Children.Remove(loading);
                defaultCalendar.Children.Add(new TextBlock
                {
                    Text = "The calendar new events go to when you don't name one: those you draw in Longhand Calendar, and those the model adds from the notebook.",
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Opacity = 0.75,
                });
                var current = DefaultCalendar.Read(WindowsSettings.Local);
                var choices = new List<DefaultCalendar.Choice?> { null };
                choices.AddRange(options);
                if (current is not null && !options.Contains(current)) choices.Add(current);
                var combo = new ComboBox { Width = 380 };
                foreach (var c in choices)
                    combo.Items.Add(c is null ? "Each calendar's own default (Google's main one, Nextcloud's personal one)" : DefaultCalendar.Label(c) + (options.Contains(c) ? "" : " (not available now)"));
                combo.SelectedIndex = current is null ? 0 : choices.IndexOf(current);
                combo.SelectionChanged += (_, _) =>
                {
                    if (combo.SelectedIndex < 0) return;
                    DefaultCalendar.Write(WindowsSettings.Local, choices[combo.SelectedIndex]);
                    message.Text = "Saved.";
                };
                defaultCalendar.Children.Add(combo);
                if (problems.Count > 0) defaultCalendar.Children.Add(new TextBlock { Text = "Couldn't list: " + string.Join(" ", problems), TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.75 });
            }
            catch (OperationCanceledException) { }
        }
        _ = RenderDefaultCalendarAsync();

        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock
        {
            Text = "The model can always search the web. Connected apps let it use your own services too. Sign in once in your browser; Longhand keeps the sign-in on this PC.",
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 380,
        });
        panel.Children.Add(nextcloud);
        panel.Children.Add(google);
        panel.Children.Add(defaultCalendar);
        panel.Children.Add(new TextBlock { Text = "Other apps (MCP servers)", FontWeight = Windows.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0) });
        panel.Children.Add(list);
        panel.Children.Add(message);
        panel.Children.Add(new TextBlock { Text = "Find more in the MCP registry", FontWeight = Windows.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0) });
        panel.Children.Add(new TextBlock
        {
            Text = "Anyone can publish a server there. Only add ones you trust: the model can use what they offer, and what it sends them leaves your PC.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.75,
            MaxWidth = 380,
        });
        panel.Children.Add(searchBox);
        panel.Children.Add(searchButton);
        panel.Children.Add(results);
        panel.Children.Add(moreButton);
        panel.Children.Add(resultsNote);
        panel.Children.Add(new TextBlock { Text = "Add one by address", FontWeight = Windows.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0) });
        panel.Children.Add(presets);
        panel.Children.Add(nameBox);
        panel.Children.Add(urlBox);
        panel.Children.Add(clientNote);
        panel.Children.Add(clientIdBox);
        panel.Children.Add(clientSecretBox);
        panel.Children.Add(scopeBox);
        panel.Children.Add(add);
        Render();

        var dialog = new ContentDialog
        {
            Title = "Connected apps",
            Content = new ScrollViewer { Content = panel, MaxHeight = 520, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            CloseButtonText = "Done",
        };
        await dialog.ShowAsync();
        cts.Cancel();
    }

    async Task SignInAsync(ConnectedApp app, CancellationToken ct)
    {
        var request = await _oauth.BeginAsync(app.Url, McpOAuth.RedirectUri, ct, ConnectorStore.ClientFor(app.Name));
        var query = await OAuthBroker.AuthorizeAsync(request.AuthorizeUrl, request.State, ct);
        ConnectorStore.SaveSession(app.Name, await _oauth.FinishAsync(request, query, ct));
    }

    // ---------- symbols ----------

    /// <summary>
    /// The symbols section of the settings: the user's own shortcuts, each a name, what it means and (optionally) an example
    /// drawing. Changes are saved as they are made.
    /// </summary>
    /// <summary>
    /// The languages Longhand Calendar reads titles in: a main one and a second, from the handwriting recognizers installed on this PC.
    /// A choice is kept as soon as it is made.
    /// </summary>
    StackPanel BuildHandwritingSection()
    {
        var section = new StackPanel { Spacing = 6, MaxWidth = 380 };
        section.Children.Add(new TextBlock { Text = "Handwriting", FontWeight = Windows.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 0) });
        var installed = HandwritingStore.Installed();
        if (installed.Count == 0)
        {
            section.Children.Add(new TextBlock
            {
                Text = "No handwriting recognition is installed. Add it in Windows: Settings → Time & language → Language, your language's options, Handwriting. Until then, titles are typed.",
                TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.75,
            });
            return section;
        }
        section.Children.Add(new TextBlock
        {
            Text = "Longhand Calendar reads the titles you write in these languages and keeps the reading that makes the most sense; when it isn't sure it asks, with the other readings one tap away. More languages can be added in Windows: Settings → Time & language → Language, Handwriting.",
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.75,
        });
        var chosen = HandwritingStore.Chosen();
        var main = new ComboBox { Width = 380, Header = "Main language" };
        var second = new ComboBox { Width = 380, Header = "Second language" };
        foreach (var r in installed) main.Items.Add(r.Name);
        second.Items.Add("None");
        foreach (var r in installed) second.Items.Add(r.Name);
        main.SelectedIndex = Math.Max(0, installed.ToList().FindIndex(r => r.Name == chosen[0].Name));
        second.SelectedIndex = chosen.Count > 1 ? installed.ToList().FindIndex(r => r.Name == chosen[1].Name) + 1 : 0;
        void Save()
        {
            if (main.SelectedIndex < 0) return;
            HandwritingStore.Save(installed[main.SelectedIndex].Name, second.SelectedIndex > 0 ? installed[second.SelectedIndex - 1].Name : null);
        }
        main.SelectionChanged += (_, _) => Save();
        second.SelectionChanged += (_, _) => Save();
        section.Children.Add(main);
        section.Children.Add(second);
        return section;
    }

    StackPanel BuildSymbolsSection()
    {
        var section = new StackPanel { Spacing = 8, Width = 380 };
        var symbols = new List<UserSymbol>();
        string? editingId = null, armedDelete = null;
        bool removeDrawing = false;

        var list = new StackPanel { Spacing = 6 };
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.75 };
        var formTitle = new TextBlock { Text = "New symbol", FontWeight = Windows.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 0) };
        var nameBox = new TextBox { PlaceholderText = "Name, like envelope", MaxLength = SymbolList.MaxName, Width = 380 };
        var meaningBox = new TextBox
        {
            PlaceholderText = "What it means, like: add what I wrote to my Todoist inbox",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MaxLength = SymbolList.MaxMeaning,
            Height = 80,
            Width = 380,
        };

        // A small pad to draw the symbol on once, so Claude knows what yours looks like. Optional.
        var pad = new InkCanvas { Width = 378, Height = 140 };
        pad.InkPresenter.InputDeviceTypes = CoreInputDeviceTypes.Pen | CoreInputDeviceTypes.Mouse;
        pad.InkPresenter.UpdateDefaultDrawingAttributes(new InkDrawingAttributes { Color = _uiText.Color, Size = new Size(2.4, 2.4), FitToCurve = true, PenTip = PenTipShape.Circle });
        var padFrame = new Border { Child = pad, BorderBrush = _muted, BorderThickness = new Thickness(1), Background = _paper, Width = 380 };
        var padHint = new TextBlock { Text = "Optional: draw the symbol here (pen or mouse) so the model can recognise it.", TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.75 };
        var savedImage = new Image { Height = 56, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };
        var savedLabel = new TextBlock { Text = "Saved drawing (draw above to replace it):", FontSize = 12, Opacity = 0.75, Visibility = Visibility.Collapsed };
        var clearPad = new Button { Content = "Clear drawing" };
        var dropSaved = new Button { Content = "Remove saved drawing", Visibility = Visibility.Collapsed };
        var save = new Button { Content = "Add symbol" };
        var cancel = new Button { Content = "Cancel", Visibility = Visibility.Collapsed };

        async Task<BitmapImage?> ThumbnailAsync(string id)
        {
            var png = await SymbolStore.ReadDrawingAsync(id);
            if (png is null) return null;
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream))
            {
                writer.WriteBytes(png);
                await writer.StoreAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            return bitmap;
        }

        void ResetForm()
        {
            editingId = null;
            removeDrawing = false;
            nameBox.Text = meaningBox.Text = "";
            pad.InkPresenter.StrokeContainer.Clear();
            formTitle.Text = "New symbol";
            save.Content = "Add symbol";
            cancel.Visibility = dropSaved.Visibility = savedImage.Visibility = savedLabel.Visibility = Visibility.Collapsed;
            savedImage.Source = null;
        }

        void Render()
        {
            list.Children.Clear();
            if (symbols.Count == 0)
                list.Children.Add(new TextBlock { Text = "No symbols yet.", Opacity = 0.75 });
            foreach (var symbol in symbols)
            {
                var row = new Grid { ColumnSpacing = 8, Width = 380 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var thumb = new Image { Width = 48, Height = 40, Stretch = Stretch.Uniform };
                if (symbol.HasDrawing) _ = ShowThumbnailAsync(thumb, symbol.Id);
                var label = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                label.Children.Add(new TextBlock { Text = symbol.Name, FontWeight = Windows.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                label.Children.Add(new TextBlock { Text = symbol.Meaning, FontSize = 12, Opacity = 0.75, MaxLines = 2, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis });

                var edit = new Button { Content = new FontIcon { Glyph = "\uE70F", FontSize = 14 } };
                ToolTipService.SetToolTip(edit, "Edit");
                edit.Click += (_, _) => Guard(async () =>
                {
                    ResetForm();
                    editingId = symbol.Id;
                    nameBox.Text = symbol.Name;
                    meaningBox.Text = symbol.Meaning;
                    formTitle.Text = "Edit symbol";
                    save.Content = "Save changes";
                    cancel.Visibility = Visibility.Visible;
                    if (symbol.HasDrawing)
                    {
                        savedImage.Source = await ThumbnailAsync(symbol.Id);
                        savedImage.Visibility = savedLabel.Visibility = dropSaved.Visibility = Visibility.Visible;
                    }
                    message.Text = "";
                });

                bool armed = armedDelete == symbol.Id;
                var delete = new Button { Content = armed ? new TextBlock { Text = "Delete?" } : new FontIcon { Glyph = "\uE74D", FontSize = 14 } };
                ToolTipService.SetToolTip(delete, armed ? "Tap again to delete this symbol" : "Delete");
                delete.Click += (_, _) => Guard(async () =>
                {
                    if (!armed)
                    {
                        armedDelete = symbol.Id;
                        Render();
                        return;
                    }
                    armedDelete = null;
                    try
                    {
                        symbols = SymbolList.Remove(symbols, symbol.Id);
                        await SymbolStore.SaveAsync(symbols);
                        await SymbolStore.DeleteDrawingAsync(symbol.Id);
                        if (editingId == symbol.Id) ResetForm();
                    }
                    catch (Exception ex)
                    {
                        message.Text = "Couldn't delete the symbol: " + ex.Message;
                    }
                    Render();
                });

                Grid.SetColumn(label, 1);
                Grid.SetColumn(edit, 2);
                Grid.SetColumn(delete, 3);
                row.Children.Add(thumb);
                row.Children.Add(label);
                row.Children.Add(edit);
                row.Children.Add(delete);
                list.Children.Add(row);
            }
        }

        async Task ShowThumbnailAsync(Image target, string id) => target.Source = await ThumbnailAsync(id);

        clearPad.Click += (_, _) => pad.InkPresenter.StrokeContainer.Clear();
        dropSaved.Click += (_, _) =>
        {
            removeDrawing = true;
            savedImage.Visibility = savedLabel.Visibility = dropSaved.Visibility = Visibility.Collapsed;
        };
        cancel.Click += (_, _) =>
        {
            ResetForm();
            message.Text = "";
        };
        save.Click += (_, _) => Guard(async () =>
        {
            var problem = SymbolList.Problem(symbols, editingId, nameBox.Text, meaningBox.Text);
            if (problem is not null)
            {
                message.Text = problem;
                return;
            }
            save.IsEnabled = false;
            try
            {
                var id = editingId ?? SymbolList.NewId();
                bool hasDrawing = symbols.FirstOrDefault(s => s.Id == id)?.HasDrawing ?? false;
                var strokes = pad.InkPresenter.StrokeContainer.GetStrokes().ToList();
                if (strokes.Count > 0)
                {
                    await SymbolStore.WriteDrawingAsync(id, await InkSnapshot.RenderPngAsync(strokes));
                    hasDrawing = true;
                }
                else if (removeDrawing && hasDrawing)
                {
                    await SymbolStore.DeleteDrawingAsync(id);
                    hasDrawing = false;
                }
                symbols = SymbolList.Upsert(symbols, new UserSymbol(id, nameBox.Text, meaningBox.Text, hasDrawing));
                await SymbolStore.SaveAsync(symbols);
                message.Text = "Saved.";
                ResetForm();
                Render();
            }
            catch (Exception ex)
            {
                message.Text = "Couldn't save the symbol: " + ex.Message;
            }
            save.IsEnabled = true;
        });

        section.Children.Add(new TextBlock
        {
            Text = "Symbols are your own shortcuts: a mark you draw in the margin that means something to you. Give it a name and say what it means; the model then does that when it sees the symbol in your writing. There are none until you add some. They are saved as you go.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.75,
        });
        section.Children.Add(list);
        section.Children.Add(formTitle);
        section.Children.Add(nameBox);
        section.Children.Add(meaningBox);
        section.Children.Add(padHint);
        section.Children.Add(padFrame);
        section.Children.Add(savedLabel);
        section.Children.Add(savedImage);
        var padButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        padButtons.Children.Add(clearPad);
        padButtons.Children.Add(dropSaved);
        section.Children.Add(padButtons);
        var formButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        formButtons.Children.Add(save);
        formButtons.Children.Add(cancel);
        section.Children.Add(formButtons);
        section.Children.Add(message);

        _ = LoadSymbolsAsync();
        async Task LoadSymbolsAsync()
        {
            symbols = await SymbolStore.LoadAsync();
            Render();
        }
        return section;
    }

    /// <param name="need">The provider an answer needs a sign-in for, if any: the dialog puts the cursor in its box.</param>
    async Task<CodexSignIn?> PromptForSignInAsync(ModelProvider? need = null)
    {
        bool hasKey = SignInStore.Load() is not null;
        var box = new PasswordBox { PlaceholderText = hasKey ? "Signed in. Paste a new auth.json to replace it." : "Paste the contents of ~/.codex/auth.json", Width = 380 };
        var models = new ComboBox { Width = 380, ItemsSource = ModelChoice.All.Select(o => o.Provider == ModelProvider.Mistral ? o.Label + " (Mistral API key)" : o.Label + " (ChatGPT)").ToList() };
        bool hasMistralKey = MistralKeyStore.Load() is not null;
        var mistralBox = new PasswordBox { PlaceholderText = hasMistralKey ? "A key is saved. Type a new one to replace it." : "Your key from console.mistral.ai", Width = 380 };
        var removeMistral = new HyperlinkButton { Content = "Remove the saved Mistral key", Visibility = hasMistralKey ? Visibility.Visible : Visibility.Collapsed, Padding = new Thickness(0) };
        removeMistral.Click += (_, _) =>
        {
            MistralKeyStore.Clear();
            removeMistral.Visibility = Visibility.Collapsed;
            mistralBox.PlaceholderText = "Your key from console.mistral.ai";
            ShowToast("The Mistral key is removed.");
        };
        models.SelectedIndex = ModelChoice.All.ToList().FindIndex(o => o.Id == _session.CurrentModel);
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock
        {
            Text = "Longhand answers with OpenAI's models through your ChatGPT subscription, or with Mistral's through your Mistral API key: choose under Model. For OpenAI's, it sends your handwriting the way the Codex CLI does. Sign in to the Codex CLI with ChatGPT, then paste the contents of ~/.codex/auth.json (in your user folder) below. It is stored in Windows Credential Manager on this PC. This uses ChatGPT's private Codex service: it may stop working without notice. Longhand renews the sign-in when it runs out, after which the Codex CLI's copy stops working (and the other way round), so you may have to sign in there again.",
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 380,
        });
        panel.Children.Add(box);
        panel.Children.Add(new TextBlock { Text = "Mistral API key", Margin = new Thickness(0, 4, 0, -6) });
        panel.Children.Add(mistralBox);
        panel.Children.Add(new TextBlock { Text = "For the Mistral models: create a key at console.mistral.ai (API Keys). Your handwriting then goes to Mistral, billed to that key. It is stored in Windows Credential Manager on this PC. Mistral's models can't search the web here.", FontSize = 12, Opacity = 0.75, TextWrapping = TextWrapping.Wrap, MaxWidth = 380 });
        panel.Children.Add(removeMistral);
        panel.Children.Add(new TextBlock { Text = "Model for this conversation", Margin = new Thickness(0, 4, 0, -6) });
        panel.Children.Add(models);
        panel.Children.Add(new TextBlock { Text = "Each conversation keeps its own model. New ones start with the one you chose last.", FontSize = 12, Opacity = 0.75, TextWrapping = TextWrapping.Wrap, MaxWidth = 380 });
        // Connected apps have a dialog of their own; only one dialog can be open, so this one closes first.
        bool openApps = false;
        var appsButton = new Button { Content = "Connected apps…" };
        panel.Children.Add(new TextBlock { Text = "Connected apps", FontWeight = Windows.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, -6) });
        panel.Children.Add(new TextBlock { Text = "Your calendar (Nextcloud or Google) and other apps (MCP servers) the model can use.", FontSize = 12, Opacity = 0.75, TextWrapping = TextWrapping.Wrap, MaxWidth = 380 });
        panel.Children.Add(appsButton);
        var v = Windows.ApplicationModel.Package.Current.Id.Version;
        panel.Children.Add(new TextBlock { Text = $"Longhand version {v.Major}.{v.Minor}.{v.Build}.{v.Revision}", FontSize = 12, Opacity = 0.75, Margin = new Thickness(0, 6, 0, 0) });
        panel.Children.Add(new TextBlock { Text = "Symbols", FontWeight = Windows.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, -6) });
        panel.Children.Add(BuildSymbolsSection());
        panel.Children.Add(BuildHandwritingSection());
        panel.Children.Add(BuildCrashSection());

        var dialog = new ContentDialog
        {
            Title = "Settings",
            Content = new ScrollViewer { Content = panel, MaxHeight = 560, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        if (hasKey) dialog.SecondaryButtonText = "Sign out";
        appsButton.Click += (_, _) => { openApps = true; dialog.Hide(); };
        if (need is { } needed) dialog.Opened += (_, _) => (needed == ModelProvider.Mistral ? (Control)mistralBox : box).Focus(FocusState.Programmatic);

        var choice = await dialog.ShowAsync();
        if (openApps)
        {
            await ShowAppsAsync();
            return SignInStore.Load();
        }
        if (choice != ContentDialogResult.None && models.SelectedIndex >= 0 && ModelChoice.All[models.SelectedIndex].Id != _session.CurrentModel)
            await _session.SetModelAsync(ModelChoice.All[models.SelectedIndex].Id);
        if (choice == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(mistralBox.Password))
        {
            if (MistralService.CleanKey(mistralBox.Password) is { } key)
            {
                MistralKeyStore.Save(key);
                ShowToast("The Mistral key is saved.");
            }
            else ShowToast("That doesn't look like a Mistral API key. Copy it from console.mistral.ai (API Keys).", 7);
        }
        if (choice == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(box.Password))
        {
            if (CodexSignIn.Parse(box.Password) is not { } signIn)
            {
                ShowToast("That isn't a ChatGPT sign-in. Paste the whole contents of ~/.codex/auth.json (after signing in to the Codex CLI with ChatGPT).", 7);
                return SignInStore.Load();
            }
            SignInStore.Save(signIn);
            ShowToast("Signed in with ChatGPT.");
            return signIn;
        }
        if (choice == ContentDialogResult.Secondary)
        {
            SignInStore.Clear();
            ShowToast("Signed out.");
        }
        return SignInStore.Load();
    }

    // ---------- toast ----------

    void ShowToast(string message, double seconds = 3.5)
    {
        ToastText.Text = message;
        ToastBox.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(seconds);
        _toastTimer.Start();
    }
}
