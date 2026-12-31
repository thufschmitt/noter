using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static Longhand.Services.PageLayout;

namespace Longhand.Services;

/// <summary>
/// The notebook page and what happens on it: strokes waiting to be answered, Claude's notes, asking, undo, saving and the
/// conversations. Everything here is the same on every platform; what the page looks like is the <see cref="IPageView"/>'s
/// business, and where things are kept is the <see cref="IPageData"/>'s.
///
/// Call it from one thread at a time (the UI thread, or a single-threaded context on a server). Methods that await continue where
/// they started.
/// </summary>
public sealed class PageSession
{
    abstract record UndoStep;
    sealed record AddedStroke(uint StrokeId) : UndoStep;
    sealed record ErasedStrokes(object Token) : UndoStep;
    /// <summary>Strokes the user dragged somewhere else, and how far.</summary>
    sealed record MovedStrokes(IReadOnlyList<uint> StrokeIds, double Dx, double Dy) : UndoStep;
    /// <summary>Marks of the user's that the model erased, as one step.</summary>
    sealed record ErasedByModel(IReadOnlyList<object> Tokens) : UndoStep;
    /// <summary>A drawing as it was before the user edited it, or before the model replaced it.</summary>
    sealed record EditedDrawing(NoteModel Note, DrawingModel Drawing, string Markup, Dictionary<string, Layout.EditEntry> Edits) : UndoStep;
    /// <summary>The calendar app: an event the user moved or resized, with where it was (its local times) and its id now.</summary>
    sealed record MovedEvent(DateOnly Day, string Id, string Title, DateTime Start, DateTime End) : UndoStep;
    /// <summary>
    /// The calendar app: events added from the user's drawing, events renamed by writing over them (with their old titles), and the ink
    /// that did it (taken off the page).
    /// </summary>
    sealed record AddedEvents(DateOnly Day, IReadOnlyList<(string Id, string Title)> Events, IReadOnlyList<(string Id, string Old, string New)> Renamed, IReadOnlyList<object> Ink) : UndoStep;

    /// <summary>One answer being written, so the layout updates that follow it can be merged.</summary>
    sealed class Answer
    {
        public required NoteModel Note;
        public required HashSet<uint> Ids;
        public double Occupied;
        /// <summary>The note the user typed, which this answers (it sits just above), and the room it takes.</summary>
        public NoteModel? Typed;
        public double TypedOccupied;
        /// <summary>The edits this answer responds to, taken off the drawings when it was asked (put back if it never arrives).</summary>
        public List<(DrawingModel Drawing, Dictionary<string, Layout.EditEntry> Edits)> TakenEdits = new();
        public bool Pumping, Again;
        public Task Pump = Task.CompletedTask;
    }

    readonly IPageView _view;
    readonly IPageData _data;
    readonly List<NoteModel> _notes = new();
    readonly HashSet<uint> _pending = new();       // strokes written since Claude last answered
    readonly Stack<UndoStep> _undo = new();
    readonly SemaphoreSlim _saveLock = new(1, 1);
    CancellationTokenSource? _askCts, _saveCts;
    bool _busy, _loaded, _dirty, _switching, _discardOnCancel;
    ConversationIndex _index = new();
    string _currentId = "";

    // ----- the calendar app: one day of the user's calendar instead of conversations -----
    readonly bool _dayMode;
    DateOnly _day;
    DayLayout? _dayLayout;
    NoteModel? _dayNote;
    readonly SemaphoreSlim _dayLock = new(1, 1);
    int _dayLoads;

    /// <param name="calendarDay">
    /// The calendar app: the page shows one day of the user's calendar (<paramref name="data"/> must be an <see cref="IDayData"/>),
    /// moving and resizing its events changes the calendar at once, and events drawn on it are added (<see cref="InkEvents"/>). No
    /// model is asked, and nothing is saved.
    /// </param>
    public PageSession(IPageView view, IPageData data, bool calendarDay = false)
    {
        _view = view;
        _data = data;
        _dayMode = calendarDay;
        if (calendarDay && data is not IDayData) throw new ArgumentException("The calendar app needs an IDayData.", nameof(data));
    }

    /// <summary>True in the calendar app.</summary>
    public bool IsCalendarDay => _dayMode;
    /// <summary>The day the calendar app shows.</summary>
    public DateOnly Day => _day;

    public ConversationIndex Index => _index;
    public string CurrentId => _currentId;
    public bool Busy => _busy;
    public int PendingCount => _pending.Count;
    public IReadOnlyList<NoteModel> Notes => _notes;
    public bool IsBlankNow => _view.Strokes().Count == 0 && !_notes.Any(n => !n.IsHint);

    /// <summary>Opens the conversation that was open last time.</summary>
    public async Task StartAsync()
    {
        if (_dayMode)
        {
            await ShowDayAsync(Today());
            return;
        }
        _index = await _data.LoadIndexAsync();
        var start = _index.Find(_index.CurrentId) ?? _index.Newest().FirstOrDefault() ?? _index.Create(DateTimeOffset.UtcNow, _data.DefaultModel);
        await ShowConversationAsync(start.Id);
        await _data.SaveIndexAsync(_index);
        _loaded = true;
        if (!HasCredentials(ModelChoice.ProviderOf(CurrentModel)))
            _view.Toast(SignInHint(ModelChoice.ProviderOf(CurrentModel)) + " You can write in the meantime.", 6);
    }

    /// <summary>The bottom of the lowest thing on the page, which the sheet has to reach past.</summary>
    public double ContentBottom()
    {
        double bottom = Top;
        foreach (var s in _view.Strokes()) bottom = Math.Max(bottom, s.Bottom);
        foreach (var n in _notes) bottom = Math.Max(bottom, n.Bottom);
        return bottom;
    }

    /// <summary>True when the user has changed a drawing since the model last heard (and not changed it back).</summary>
    public bool HasEdits => _notes.Any(n => n.Drawings.Any(HasNetEdits));

    static bool HasNetEdits(DrawingModel d) => Layout.HasNetEdits(d.Markup, d.Edits);

    void UpdateState() => _view.StateChanged(new PageState(_busy, _busy || _pending.Count > 0 || HasEdits));

    /// <summary>The page was resized, so every note is measured again at the new width.</summary>
    public async Task RelayoutAsync()
    {
        foreach (var n in _notes.ToList())
        {
            try { await LayoutAsync(n); }
            catch (Exception) { /* a view that can't measure keeps the last layout */ }
        }
        _view.ContentChanged();
    }

    // ---------- ink events ----------

    public void StrokesCollected(IEnumerable<uint> ids)
    {
        var list = ids.ToList();
        if (list.Count == 1 && IsAskStar(list[0]))
        {
            // The star asks: it comes off the page (Ctrl+Z puts it back) and what was written before it goes to Claude.
            if (_view.TakeStroke(list[0]) is { } token) _undo.Push(new ErasedStrokes(token));
            ScheduleSave();
            _ = AskAsync();
            return;
        }
        foreach (var id in list)
        {
            _pending.Add(id);
            _undo.Push(new AddedStroke(id));
        }
        _view.ContentChanged();
        UpdateState();
        ScheduleSave();
    }

    /// <param name="restore">What the view needs to put the strokes back if the erasing is undone.</param>
    public void StrokesErased(IEnumerable<uint> ids, object restore)
    {
        bool any = false;
        foreach (var id in ids)
        {
            _pending.Remove(id);
            any = true;
        }
        if (any) _undo.Push(new ErasedStrokes(restore));
        UpdateState();
        ScheduleSave();
    }

    /// <summary>The user dragged strokes this far (the view has moved them already). What waits to be answered stays the same: moving isn't writing.</summary>
    public void StrokesMoved(IEnumerable<uint> ids, double dx, double dy)
    {
        var list = ids.ToList();
        if (list.Count == 0 || (dx == 0 && dy == 0)) return;
        _undo.Push(new MovedStrokes(list, dx, dy));
        _view.ContentChanged();
        ScheduleSave();
    }

    /// <summary>
    /// Whether a stroke is the star that asks Claude: a five-point star drawn in one go (<see cref="StarGesture"/>), standing
    /// apart from other ink (a star touching it belongs to it), with something written (or a drawing edited) that waits to be
    /// asked. It can be anywhere on the page, also level with one of Claude's replies. Anything else is ink like any other.
    /// </summary>
    bool IsAskStar(uint id)
    {
        if (_busy || (_pending.Count == 0 && !HasEdits)) return false;
        if (_view.StrokePoints(id) is not { } points || !StarGesture.IsStar(points)) return false;
        const double Gap = 4;
        var star = Box(points);
        foreach (var other in _view.Strokes())
            if (other.Id != id && _view.StrokePoints(other.Id) is { } p && Box(p) is var box
                && box.Left < star.Right + Gap && star.Left < box.Right + Gap && box.Top < star.Bottom + Gap && star.Top < box.Bottom + Gap)
                return false;
        return true;
    }

    static (double Left, double Top, double Right, double Bottom) Box(IReadOnlyList<(double X, double Y)> points) =>
        (points.Min(p => p.X), points.Min(p => p.Y), points.Max(p => p.X), points.Max(p => p.Y));

    public void Undo()
    {
        if (_undo.Count == 0) return;
        switch (_undo.Pop())
        {
            case MovedEvent moved:
                _ = MoveBackAsync(moved);
                break;
            case AddedEvents added:
                foreach (var token in added.Ink) _view.RestoreStrokes(token);
                _ = RemoveAddedAsync(added);
                break;
            case AddedStroke added:
                _view.DeleteStroke(added.StrokeId);
                _pending.Remove(added.StrokeId);
                break;
            case ErasedStrokes erased:
                _view.RestoreStrokes(erased.Token);
                break;
            case MovedStrokes moved:
                _view.MoveStrokes(moved.StrokeIds, -moved.Dx, -moved.Dy);
                _view.ContentChanged();
                break;
            case ErasedByModel byModel:
                foreach (var token in byModel.Tokens) _view.RestoreStrokes(token);
                break;
            case EditedDrawing edit:
                if (_notes.Contains(edit.Note) && edit.Note.Drawings.Contains(edit.Drawing))
                {
                    edit.Drawing.Markup = edit.Markup;
                    edit.Drawing.Alt = Blocks.Title(edit.Markup);
                    edit.Drawing.Edits = edit.Edits;
                    _view.DrawingChanged(edit.Note, edit.Drawing);
                    _ = RelayoutChangedAsync(edit.Note);
                }
                break;
        }
        // In the calendar app all ink on the page is waiting to be added, also what came back.
        if (_dayMode) foreach (var s in _view.Strokes()) _pending.Add(s.Id);
        UpdateState();
        ScheduleSave();
    }

    // ---------- asking Claude ----------

    /// <summary>The Ask button: stops the answer being written, or asks for one.</summary>
    public async Task AskOrStopAsync()
    {
        if (_busy) _askCts?.Cancel();
        else await AskAsync();
    }

    public Task AskAsync() => AskCoreAsync(null);

    /// <summary>Sends a note typed with the keyboard, together with any writing that hasn't been answered yet.</summary>
    public async Task TypeAsync(string text)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) return;
        if (text.Length > MaxTyped)
        {
            _view.Toast($"That note is too long to send (the most is {MaxTyped} characters).");
            _view.RestoreTyped(text);
            return;
        }
        if (_busy || _switching)
        {
            _view.Toast("Still answering. Send it again in a moment.");
            _view.RestoreTyped(text);
            return;
        }
        await AskCoreAsync(text);
    }

    async Task AskCoreAsync(string? typed)
    {
        if (_dayMode)
        {
            // The calendar app asks no model: Add reads the events from the ink itself.
            if (typed is not null) _view.RestoreTyped(typed);
            await AddDrawnEventsAsync();
            return;
        }
        if (_busy || (_pending.Count == 0 && typed is null && !HasEdits)) return;

        var conversation = _currentId;
        var provider = ModelChoice.ProviderOf(CurrentModel);
        CodexSignIn? signIn = null;
        if (provider == ModelProvider.ChatGpt) signIn = _data.SignIn ?? await _view.RequestSignInAsync(provider);
        else if (_data.MistralKey is null) await _view.RequestSignInAsync(provider);
        if (_switching || conversation != _currentId) return; // moved to another conversation meanwhile
        if (!HasCredentials(provider, signIn))
        {
            _view.Toast(SignInHint(provider));
            if (typed is not null) _view.RestoreTyped(typed);
            return;
        }

        var ids = new HashSet<uint>(_pending);
        var spans = _view.Strokes().Where(s => ids.Contains(s.Id)).ToList();
        if (spans.Count == 0 && typed is null && !HasEdits)
        {
            _pending.Clear();
            UpdateState();
            return;
        }
        var strokeIds = spans.Select(s => s.Id).ToList();

        // Writing over earlier replies (annotating them) sends those replies along, so Claude sees what the ink refers to.
        var context = spans.Count > 0 ? ContextAround(spans, ids) : null;

        // A typed note on its own has no picture.
        byte[]? png = null;
        try
        {
            if (spans.Count > 0)
            {
                try
                {
                    png = await _view.RenderSnapshotAsync(strokeIds, context);
                }
                catch (Exception) when (context is not null)
                {
                    // The earlier replies are a bonus: rather than not asking, send the new ink alone.
                    context = null;
                    _view.Toast("Only your new ink is sent this time.");
                    png = await _view.RenderSnapshotAsync(strokeIds, null);
                }
            }
        }
        catch (Exception ex)
        {
            _view.Toast("Couldn't capture the handwriting: " + ex.Message);
            if (typed is not null) _view.RestoreTyped(typed);
            return;
        }
        if (_switching || conversation != _currentId) return;
        _pending.Clear();
        // What the user did to the drawings goes along; the drawings count as heard from here on.
        var editReport = TakeEdits(out var takenEdits);
        if (png is null && typed is null && editReport is null)
        {
            // Only edits that cancel out: nothing to say.
            UpdateState();
            return;
        }

        // What was typed goes on the page first, below the writing, and the answer follows it.
        NoteModel? typedNote = null;
        double typedOccupied = 0;
        if (typed is not null)
        {
            // The hint says what to do on an empty page, and the typed note takes its place.
            foreach (var hint in _notes.Where(n => n.IsHint).ToList()) RemoveNote(hint);
            typedNote = await AddNoteAsync(EndOfPage(), typed, isHint: false, done: true, typed: true);
            typedOccupied = typedNote.Span;
            ShiftBelow(typedNote.Y, typedOccupied, typedNote, ids);
        }

        // The answer goes at the end of the page, so it never lands in the middle of what is already there. Anything the user
        // writes below it while it streams is pushed down out of the way.
        var note = await AddNoteAsync(EndOfPage(), "…", isHint: false, done: false);
        note.Text = "";
        var answer = new Answer { Note = note, Ids = ids, Occupied = note.Span, Typed = typedNote, TypedOccupied = typedOccupied, TakenEdits = takenEdits };
        ShiftBelow(note.Y, answer.Occupied, note, ids);
        _view.EnsureVisible(note.Bottom);

        PreparedAsk? prepared = null;
        _busy = true;
        _askCts = new CancellationTokenSource();
        var ct = _askCts.Token;
        UpdateState();
        try
        {
            prepared = await _data.PrepareAskAsync(signIn, CurrentModel, ct);
            // Connected apps that can't be used this time are left out; say so, since the model won't have them.
            if (prepared.Unavailable is { Count: > 0 } missing) _view.Toast("Not available this time: " + string.Join("; ", missing) + ". Check them in the settings, under Connected apps.", missing.Any(m => m.Contains('(')) ? 12 : 6);
            var result = await prepared.Model.AskAsync(png, History(), progress =>
            {
                note.Heard = progress.Heard;
                note.Text = progress.Body;
                bool hasDrawing = progress.Drawing || progress.Drawings is { Count: > 0 };
                note.Shown = progress.Body.Length > 0 ? progress.Body : progress.Drawing ? "drawing…" : hasDrawing ? "" : "…";
                _view.NoteChanged(note);
                AddNewDrawings(note, progress.Drawings);
                RequestGrow(answer);
            }, ct, status =>
            {
                // A tool is running: show what it is doing in place of the reply, which is written after it finishes.
                note.Text = "";
                ClearDrawings(note);
                note.Shown = status;
                _view.NoteChanged(note);
                RequestGrow(answer);
            }, hasContext: context is not null, legend: prepared.Legend, typed: typed, cacheKey: conversation, edits: editReport, canEdit: _view.CanEdit);

            note.Heard = result.Heard;
            AddNewDrawings(note, result.Drawings);
            // A drawing with the id of one already on the page replaces that one, where it is.
            int replaced = result.Outcome == ReplyOutcome.Done ? await ReplaceFiguresAsync(note, result.Drawings) : 0;
            // Marks of the user's over its blocks that it said no longer make sense.
            int erased = result.Outcome == ReplyOutcome.Done ? EraseMarks(result.Erases) : 0;
            note.Text = result.Outcome switch
            {
                ReplyOutcome.Refused when result.Body.Length == 0 && note.Drawings.Count == 0 => "I can't help with that one.",
                ReplyOutcome.Truncated => result.Body + " …",
                _ when result.Body.Length > 0 => result.Body,
                _ when note.Drawings.Count > 0 => "",
                _ when replaced > 0 => "Updated the drawing above.",
                _ when erased > 0 => "Erased the marks above.",
                _ => "I couldn't come up with a reply. Try writing it again?",
            };
            note.Done = true;
            note.Shown = note.Text;
            _view.NoteChanged(note);
            await FlushGrowAsync(answer);
        }
        catch (OperationCanceledException)
        {
            if ((note.Text.Length > 0 || note.Drawings.Count > 0) && !_discardOnCancel) await FinishPartialAsync(answer);
            else await DiscardAsync(answer);
        }
        catch (CodexSignInException ex)
        {
            await DiscardAsync(answer);
            _view.Toast(ex.Message, 8);
        }
        catch (CodexRateLimitException ex)
        {
            await DiscardAsync(answer);
            _view.Toast(ModelChoice.ProviderName(provider) + " is limiting requests right now (" + ex.Message.TrimEnd('.') + "). Wait a moment, then tap Ask.", 7);
        }
        catch (Exception ex)
        {
            await DiscardAsync(answer);
            _view.Toast("No answer: " + ex.Message + " Tap Ask to try again.", 7);
        }
        finally
        {
            _busy = false;
            _askCts?.Dispose();
            _askCts = null;
            UpdateState();
            ScheduleSave();
        }
    }

    /// <summary>The exchanges on the page, top to bottom.</summary>
    List<NoteModel> Exchanges() => _notes
        .Where(n => !n.IsHint && !n.IsTyped && !n.IsDay && n.Done && n.HasContent)
        .OrderBy(n => n.Y)
        .ToList();

    static Turn ToTurn(NoteModel n) =>
        new(n.Heard.Length > 0 ? n.Heard : "(unclear handwriting)", (n.Text + string.Concat(n.Drawings.Select(d => "\n" + Blocks.Text(d.Markup)))).Trim());

    /// <summary>The first free rule below all the ink and all the replies.</summary>
    double EndOfPage()
    {
        double ink = _view.Strokes().Select(s => s.Bottom).DefaultIfEmpty(Top).Max() - LineHeight * 0.3;
        double notes = _notes.Where(n => !n.IsHint).Select(n => n.Bottom).DefaultIfEmpty(Top).Max();
        return RuleAtOrBelow(Math.Max(ink, notes));
    }

    /// <summary>
    /// When the new ink overlaps earlier replies, what Claude should be shown of the page around it: those replies, and the
    /// writing they answered. Null when the ink simply follows the page.
    /// </summary>
    SnapshotContext? ContextAround(List<StrokeSpan> strokes, HashSet<uint> ids)
    {
        var replies = Exchanges();
        var band = AnnotationContext.Find(
            strokes.Min(s => s.Top),
            strokes.Max(s => s.Bottom),
            replies.Select(n => (n.Y, n.Y + n.Covered)).ToList(),
            Top);
        if (band is not { } found) return null;

        var earlier = _view.Strokes()
            .Where(s => !ids.Contains(s.Id) && s.Top < found.To && s.Bottom > found.From)
            .Select(s => s.Id)
            .ToList();
        return new SnapshotContext(earlier, found.Replies.Select(i => replies[i]).ToList());
    }

    /// <summary>What Claude is told of the earlier exchanges on the page, top to bottom.</summary>
    public IReadOnlyList<Turn> History() => Exchanges().Select(ToTurn).ToList();

    // ----- keeping the layout in step with a growing answer -----

    /// <summary>Measuring can take a while (a browser has to do it), so updates that arrive meanwhile are merged into one more round.</summary>
    void RequestGrow(Answer a)
    {
        a.Again = true;
        if (a.Pumping) return;
        a.Pumping = true;
        a.Pump = PumpAsync(a);
    }

    async Task PumpAsync(Answer a)
    {
        try
        {
            while (a.Again)
            {
                a.Again = false;
                await GrowAsync(a);
            }
        }
        finally
        {
            a.Pumping = false;
        }
    }

    Task FlushGrowAsync(Answer a)
    {
        RequestGrow(a);
        return a.Pump;
    }

    async Task GrowAsync(Answer a)
    {
        var note = a.Note;
        try { await LayoutAsync(note); }
        catch (Exception) { return; } // a view that can't measure just keeps the last layout
        if (!_notes.Contains(note)) return; // discarded meanwhile
        if (note.Span != a.Occupied)
        {
            ShiftBelow(note.Y + a.Occupied, note.Span - a.Occupied, note, a.Ids);
            a.Occupied = note.Span;
        }
        _view.EnsureVisible(note.Bottom);
    }

    async Task FinishPartialAsync(Answer a)
    {
        var note = a.Note;
        if (note.Text.Length > 0) note.Text += " …";
        note.Shown = note.Text;
        note.Done = true;
        _view.NoteChanged(note);
        await FlushGrowAsync(a);
    }

    /// <summary>Removes an answer that never arrived and gives the writing back so it can be asked again.</summary>
    async Task DiscardAsync(Answer a)
    {
        await a.Pump; // let a measurement in flight finish first
        RemoveNote(a.Note);
        ShiftBelow(a.Note.Y + a.Occupied, -a.Occupied, null, a.Ids);
        if (a.Typed is { } typed)
        {
            // The words go back to where they were typed, unless the user is leaving the conversation (then they go with it).
            RemoveNote(typed);
            ShiftBelow(typed.Y + a.TypedOccupied, -a.TypedOccupied, null, a.Ids);
            if (!_discardOnCancel) _view.RestoreTyped(typed.Text);
        }
        foreach (var s in _view.Strokes()) if (a.Ids.Contains(s.Id)) _pending.Add(s.Id);
        foreach (var (drawing, edits) in a.TakenEdits)
            foreach (var (id, entry) in edits)
                if (!drawing.Edits.ContainsKey(id)) drawing.Edits[id] = entry;
        a.TakenEdits = new();
    }

    // ---------- notes ----------

    async Task<NoteModel> AddNoteAsync(double y, string text, bool isHint, bool done, bool typed = false)
    {
        var note = new NoteModel { Y = y, IsHint = isHint, IsTyped = typed, Done = done, Text = text, Shown = text };
        _notes.Add(note);
        _view.NoteAdded(note);
        await LayoutAsync(note);
        return note;
    }

    async Task LayoutAsync(NoteModel note)
    {
        await _view.MeasureAsync(note);
        _view.Place(note);
    }

    void RemoveNote(NoteModel note)
    {
        _view.NoteRemoved(note);
        _notes.Remove(note);
    }

    /// <summary>Pushes everything below <paramref name="anchor"/> down (or up) to make room for an answer.</summary>
    void ShiftBelow(double anchor, double delta, NoteModel? except, HashSet<uint>? keepStrokes)
    {
        if (delta == 0) return;
        _view.ShiftStrokes(anchor, delta, keepStrokes ?? new HashSet<uint>());
        foreach (var n in _notes)
        {
            if (n == except || n.Y < anchor) continue;
            n.Y += delta;
            _view.Place(n);
        }
        _view.ContentChanged();
    }

    /// <summary>Adds one of the model's blocks (a layout or an SVG picture) under the note's words. False when it isn't safe or sensible to show.</summary>
    bool AddDrawing(NoteModel note, string raw)
    {
        if (note.Drawings.Count >= Blocks.MaxBlocks || Blocks.Sanitize(raw) is not { } block) return false;
        // The view works out its shape when it lays the block out at the page's width.
        var drawing = new DrawingModel { Markup = block, Alt = Blocks.Title(block) };
        note.Drawings.Add(drawing);
        _view.DrawingAdded(note, drawing);
        return true;
    }

    /// <summary>Takes in the blocks of a reply that haven't been added yet. Those that replace one already on the page wait for <see cref="ReplaceFiguresAsync"/>.</summary>
    void AddNewDrawings(NoteModel note, IReadOnlyList<string>? drawings)
    {
        if (drawings is null) return;
        for (; note.DrawingsSeen < drawings.Count; note.DrawingsSeen++)
        {
            var raw = drawings[note.DrawingsSeen];
            if (Blocks.Sanitize(raw) is { } clean && FindFigure(note, Blocks.FigureId(clean)) is not null) continue;
            if (!AddDrawing(note, raw)) _view.Toast("A layout or drawing in the answer couldn't be shown.");
        }
    }

    /// <summary>The block on the page (in another, finished note) whose root has this id.</summary>
    (NoteModel Note, DrawingModel Drawing)? FindFigure(NoteModel except, string? id)
    {
        if (id is null) return null;
        foreach (var n in _notes)
        {
            if (n == except || !n.Done) continue;
            foreach (var d in n.Drawings)
                if (Blocks.FigureId(d.Markup) == id) return (n, d);
        }
        return null;
    }

    /// <summary>
    /// A block in the reply whose id is one already on the page replaces that block, where it is (its edits are history now, and
    /// undo brings the old one back). Returns how many were replaced.
    /// </summary>
    async Task<int> ReplaceFiguresAsync(NoteModel note, IReadOnlyList<string> drawings)
    {
        int replaced = 0;
        foreach (var raw in drawings)
        {
            if (Blocks.Sanitize(raw) is not { } clean || FindFigure(note, Blocks.FigureId(clean)) is not { } target) continue;
            var d = target.Drawing;
            _undo.Push(new EditedDrawing(target.Note, d, d.Markup, CopyEdits(d.Edits)));
            d.Markup = clean;
            d.Alt = Blocks.Title(clean);
            d.Edits = new();
            _view.DrawingChanged(target.Note, d);
            await RelayoutChangedAsync(target.Note);
            replaced++;
        }
        return replaced;
    }

    // ---------- erasing the user's marks over the model's blocks ----------

    /// <summary>Where each block is on the page (its note's words come first, then its blocks one under another, as the views place them).</summary>
    IEnumerable<(DrawingModel Drawing, HitRect Box)> BlockBoxes()
    {
        foreach (var n in _notes.Where(n => !n.IsHint))
        {
            double top = n.Y + n.Lines * LineHeight;
            foreach (var d in n.Drawings)
            {
                var (w, h) = Blocks.Fit(d.Aspect, _view.TextWidth);
                yield return (d, new HitRect(PageLayout.MarginX, top, PageLayout.MarginX + w, top + h));
                top += d.Lines * LineHeight;
            }
        }
    }

    /// <summary>
    /// Takes the user's ink that lies on the regions the model named off the page, as one undo step. Only ink that is mostly inside
    /// a region goes, never anything else, and a block that isn't on the page is ignored. Returns how many strokes went.
    /// </summary>
    int EraseMarks(IReadOnlyList<EraseRequest>? requests)
    {
        if (requests is null || requests.Count == 0) return 0;
        var tokens = new List<object>();
        var boxes = BlockBoxes().ToList();
        foreach (var request in requests.Take(InkErase.MaxRequests))
            foreach (var (drawing, box) in boxes.Where(b => Blocks.FigureId(b.Drawing.Markup) == request.Over))
            {
                var region = InkErase.Region(box, request);
                foreach (var stroke in _view.Strokes().Where(s => s.Top < region.Bottom + 6 && s.Bottom > region.Top - 6))
                    if (_view.StrokePoints(stroke.Id) is { } points && InkErase.MostlyIn(points, region) && _view.TakeStroke(stroke.Id) is { } token)
                    {
                        tokens.Add(token);
                        _pending.Remove(stroke.Id);
                    }
            }
        if (tokens.Count == 0) return 0;
        _undo.Push(new ErasedByModel(tokens));
        _view.Toast(tokens.Count == 1 ? "Erased 1 of your marks. Undo brings it back." : $"Erased {tokens.Count} of your marks. Undo brings them back.", 5);
        UpdateState();
        ScheduleSave();
        return tokens.Count;
    }

    static Dictionary<string, Layout.EditEntry> CopyEdits(Dictionary<string, Layout.EditEntry> edits) => edits.ToDictionary(p => p.Key, p => p.Value.Copy());

    /// <summary>Measures a note again after one of its blocks changed, and makes room (or closes up) below it.</summary>
    async Task RelayoutChangedAsync(NoteModel note)
    {
        double before = note.Span;
        try { await LayoutAsync(note); }
        catch (Exception) { return; } // a view that can't measure keeps the last layout
        if (!_notes.Contains(note)) return;
        if (note.Span != before) ShiftBelow(note.Y + before, note.Span - before, note, new HashSet<uint>());
    }

    // ---------- the user's edits to layouts ----------

    /// <summary>
    /// The user moved, turned or deleted parts of a layout. This makes the change in the layout (the screen has shown it already
    /// but is sent the layout again, which is the truth), remembers where each part was for the next Ask (nothing is sent now) and
    /// lets Ctrl+Z take it back.
    /// </summary>
    /// <returns>False when the change wasn't allowed; the screen is then told to show the layout as it is.</returns>
    public bool EditDrawing(NoteModel note, DrawingModel drawing, IReadOnlyList<DrawingChange> changes)
    {
        if (!_notes.Contains(note) || !note.Drawings.Contains(drawing)) return false;
        if (note.IsDay) return EditDay(note, drawing, changes);
        var applied = note.Done && changes.Count > 0 && Blocks.IsLayout(drawing.Markup) ? Layout.ApplyEdits(drawing.Markup, changes) : null;
        if (applied is null)
        {
            _view.DrawingChanged(note, drawing);
            return false;
        }
        _undo.Push(new EditedDrawing(note, drawing, drawing.Markup, CopyEdits(drawing.Edits)));
        foreach (var c in changes)
        {
            if (!drawing.Edits.TryGetValue(c.Id, out var entry))
            {
                entry = Layout.Capture(drawing.Markup, c.Id) ?? new Layout.EditEntry();
                drawing.Edits[c.Id] = entry;
            }
            if (c.Op == "delete") entry.Deleted = true;
        }
        drawing.Markup = applied;
        _view.DrawingChanged(note, drawing);
        _ = RelayoutChangedAsync(note);
        UpdateState();
        ScheduleSave();
        return true;
    }

    /// <summary>
    /// What the model is told of the edits since it last heard: for each edited layout, one line per part that changed. (The layout
    /// itself, as it is now, is in the history the model reads.) Takes the edits off the layouts; null when there is nothing to tell.
    /// </summary>
    string? TakeEdits(out List<(DrawingModel Drawing, Dictionary<string, Layout.EditEntry> Edits)> taken)
    {
        taken = new();
        var sb = new System.Text.StringBuilder();
        foreach (var note in _notes.OrderBy(n => n.Y))
            foreach (var d in note.Drawings)
            {
                if (d.Edits.Count == 0) continue;
                taken.Add((d, d.Edits));
                var list = Layout.DescribeEdits(d.Markup, d.Edits);
                d.Edits = new();
                if (list is null) continue;
                var name = Blocks.FigureId(d.Markup) is { } id ? $"\"{id}\"" : $"\"{d.Alt}\"";
                sb.Append($"Layout {name}:\n{list}\n\n");
            }
        if (sb.Length == 0) return null;
        return "I changed your layouts by hand since your last reply. (Nothing was changed anywhere else: it is up to you whether it means something should change elsewhere. "
            + "Each layout in the conversation above is shown as it is now, with these changes made.)\n\n" + sb.ToString().TrimEnd();
    }

    void ClearDrawings(NoteModel note)
    {
        _view.DrawingsCleared(note);
        note.Drawings.Clear();
        note.DrawingsSeen = 0;
    }

    // ---------- the calendar app ----------

    IDayData DayData => (IDayData)_data;

    DateOnly Today() => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.Now, DayData.Zone).DateTime);

    /// <summary>
    /// Shows a day of the user's calendar (the calendar app only). Another day starts afresh: the ink, the answer and undo go. The
    /// same day is read again from the calendar, keeping the ink.
    /// </summary>
    public async Task ShowDayAsync(DateOnly day)
    {
        if (!_dayMode) return;
        if (_busy && day != _day)
        {
            _view.Toast("Still answering. Change the day in a moment.");
            return;
        }
        if (day != _day || _dayNote is null)
        {
            ResetPage();
            _dayNote = null;
            _dayLayout = null;
            _day = day;
            _view.PageShown();
        }
        _view.DayShown(day, day == Today());
        await ReloadDayAsync();
        UpdateState();
    }

    /// <summary>The day after (+1) or before (-1) the one shown.</summary>
    public Task MoveDayAsync(int days) => ShowDayAsync(_day.AddDays(days));

    public Task TodayAsync() => ShowDayAsync(Today());

    /// <summary>Reads the day from the calendar and shows it: the block at the top of the page, made again when it changed.</summary>
    async Task ReloadDayAsync()
    {
        var load = ++_dayLoads;
        var day = _day;
        var calendar = DayData.DayCalendar();
        var events = new List<DayEvent>();
        var failed = new List<string>();
        if (calendar is null) _view.Toast("Connect a calendar (Google or Nextcloud, with the link button) to see your day here.", 6);
        else
        {
            try { events = await calendar.EventsAsync(day, CancellationToken.None, failed); }
            catch (Exception ex) { failed.Add(ex.Message); }
        }
        if (load != _dayLoads || day != _day) return; // another day, or a newer read, took over
        if (failed.Count > 0) _view.Toast("Couldn't read your calendar: " + string.Join(" ", failed), 7);

        var layout = DayLayout.Build(day, events, calendar?.Zone ?? DayData.Zone);
        _dayLayout = layout;
        if (_dayNote is not { } note || !_notes.Contains(note))
        {
            note = new NoteModel { Y = Top, IsDay = true, Done = true };
            _notes.Add(note);
            _view.NoteAdded(note);
            AddDrawing(note, layout.Markup);
            note.DrawingsSeen = note.Drawings.Count;
            _dayNote = note;
            await LayoutAsync(note);
            _view.ContentChanged();
        }
        else if (note.Drawings.Count > 0 && note.Drawings[0].Markup != layout.Markup)
        {
            var d = note.Drawings[0];
            d.Markup = layout.Markup;
            d.Alt = Blocks.Title(layout.Markup);
            d.Edits = new();
            _view.DrawingChanged(note, d);
            await RelayoutChangedAsync(note);
        }
    }

    /// <summary>Reads the day again from the calendar, keeping what is on the page (a window coming back to the front, say).</summary>
    public Task RefreshDayAsync() => _dayMode && !_busy ? ShowDayAsync(_day) : Task.CompletedTask;

    /// <summary>
    /// Add (or the star) in the calendar app: the events drawn over the day are read from the ink (<see cref="InkEvents"/>), each one's
    /// title is read from its handwriting on the device or typed, and they are added to the calendar. The ink they were drawn with
    /// comes off the page; one undo deletes them again and puts it back. Ink that marks no event stays.
    /// </summary>
    async Task AddDrawnEventsAsync()
    {
        if (_busy || _pending.Count == 0 || _dayNote is not { Drawings.Count: > 0 } note) return;
        var day = _day;
        _busy = true;
        UpdateState();
        var added = new List<(string Id, string Title)>();
        var renamed = new List<(string Id, string Old, string New)>();
        var used = new List<uint>();
        var layout = _dayLayout;
        string? problem = null;
        try
        {
            var calendar = DayData.DayCalendar();
            var grid = await _view.TimelineAsync(note, note.Drawings[0]);
            if (calendar is null) problem = "Connect a calendar (Google or Nextcloud, with the link button) to add events.";
            else if (!calendar.CanAdd) problem = "None of your calendars can be changed from Longhand (Google Calendar is connected read-only). Allow changes in the connected apps.";
            else if (grid is null) problem = "The day isn't shown yet. Try again in a moment.";
            else
            {
                var ink = _pending.Select(id => _view.StrokePoints(id) is { } p ? new InkPath(id, p) : null).OfType<InkPath>().ToList();
                var found = InkEvents.Find(ink, grid);
                if (found.Count == 0) problem = "No event found in the ink. Draw a box over its hours (or a line down them) and write its title in it, or write a new title over an event, then tap Add.";
                var midnight = day.ToDateTime(TimeOnly.MinValue);
                foreach (var e in found)
                {
                    if (e.Item is not null)
                    {
                        // Writing over an event already there: a new title for it.
                        if (layout is null || !layout.Events.TryGetValue(e.Item, out var target)) continue;
                        var old = target.Event;
                        if (!target.Editable)
                        {
                            problem = $"\"{old.Title}\" is in a calendar that can't be changed, so it keeps its title.";
                            continue;
                        }
                        var when = old.AllDay ? "all day" : TimeZoneInfo.ConvertTime(old.Start, calendar.Zone).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture) + "–" + TimeZoneInfo.ConvertTime(old.End, calendar.Zone).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                        var name = (await _view.EventTitleAsync(e.Words, when, old.Title))?.Trim();
                        if (day != _day) return;
                        if (string.IsNullOrEmpty(name) || name == old.Title) continue;
                        try
                        {
                            var id = await calendar.RenameAsync(old.Id, name, CancellationToken.None);
                            renamed.Add((id, old.Title, name));
                            used.AddRange(e.Words);
                        }
                        catch (Exception ex)
                        {
                            problem = $"Couldn't rename \"{old.Title}\": {ex.Message}";
                            break;
                        }
                        continue;
                    }
                    var title = (await _view.EventTitleAsync(e.Words, Layout.Hhmm(e.Start) + "–" + Layout.Hhmm(e.End)))?.Trim();
                    if (day != _day) return; // the user went to another day meanwhile
                    if (string.IsNullOrEmpty(title)) continue; // skipped
                    try
                    {
                        var (id, _) = await calendar.AddAsync(title, midnight.AddMinutes(e.Start), midnight.AddMinutes(e.End), CancellationToken.None);
                        added.Add((id, title));
                        used.AddRange(e.Shape.Concat(e.Words));
                    }
                    catch (Exception ex)
                    {
                        problem = $"Couldn't add \"{title}\": {ex.Message}";
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            // Reading the drawing failed (the screen's handwriting reading, say): say so, keep what was added, and keep the error.
            _view.ErrorCaught(ex, "adding the events drawn on the day");
            problem = "Something went wrong reading the drawing: " + ex.Message;
        }
        finally
        {
            _busy = false;
            if (day == _day && added.Count + renamed.Count > 0)
            {
                var tokens = new List<object>();
                foreach (var id in used)
                    if (_view.TakeStroke(id) is { } token) tokens.Add(token);
                _pending.ExceptWith(used);
                _undo.Push(new AddedEvents(day, added, renamed, tokens));
            }
            UpdateState();
        }
        var said = new List<string>();
        if (added.Count > 0) said.Add(added.Count == 1 ? $"Added \"{added[0].Title}\"." : $"Added {added.Count} events: " + string.Join(", ", added.Select(a => $"\"{a.Title}\"")) + ".");
        said.AddRange(renamed.Select(r => $"Renamed \"{r.Old}\" to \"{r.New}\"."));
        if (said.Count > 0) said.Add("Ctrl+Z takes it back.");
        if (problem is not null) said.Add(problem);
        if (said.Count > 0) _view.Toast(string.Join(" ", said), problem is null ? 5 : 9);
        if (added.Count + renamed.Count > 0 && day == _day) await ReloadDayAsync();
    }

    /// <summary>Undo of what a drawing did: the events it added are deleted, those it renamed get their old titles (the ink is already back).</summary>
    async Task RemoveAddedAsync(AddedEvents step)
    {
        await _dayLock.WaitAsync();
        try
        {
            var calendar = DayData.DayCalendar() ?? throw new InvalidOperationException("No calendar is connected any more.");
            foreach (var (id, _) in step.Events.Where(e => e.Id.Length > 0)) await calendar.DeleteAsync(id, CancellationToken.None);
            foreach (var (id, old, _) in step.Renamed) await calendar.RenameAsync(id, old, CancellationToken.None);
            var said = new List<string>();
            if (step.Events.Count > 0) said.Add(step.Events.Count == 1 ? $"Removed \"{step.Events[0].Title}\" again." : $"Removed those {step.Events.Count} events again.");
            said.AddRange(step.Renamed.Select(r => $"\"{r.New}\" is \"{r.Old}\" again."));
            _view.Toast(string.Join(" ", said));
        }
        catch (Exception ex)
        {
            _view.Toast("Couldn't remove it again: " + ex.Message, 7);
        }
        finally
        {
            _dayLock.Release();
        }
        if (step.Day == _day) await ReloadDayAsync();
    }

    /// <summary>
    /// The user moved, resized or deleted events of the day: the page shows it at once, and the calendar is changed (in order, one
    /// change at a time); then the day is read again, which also puts back what the calendar refused.
    /// </summary>
    bool EditDay(NoteModel note, DrawingModel drawing, IReadOnlyList<DrawingChange> changes)
    {
        var layout = _dayLayout;
        var applied = layout is not null && changes.Count > 0 && changes.All(c => c.Op is "move" or "resize" or "delete" && layout.Events.ContainsKey(c.Id))
            ? Layout.ApplyEdits(drawing.Markup, changes) : null;
        if (applied is null)
        {
            _view.DrawingChanged(note, drawing);
            return false;
        }
        drawing.Markup = applied;
        _view.DrawingChanged(note, drawing);
        _ = RelayoutChangedAsync(note);
        _ = CommitDayAsync(layout!, applied, changes);
        return true;
    }

    async Task CommitDayAsync(DayLayout layout, string markup, IReadOnlyList<DrawingChange> changes)
    {
        await _dayLock.WaitAsync();
        try
        {
            var calendar = DayData.DayCalendar() ?? throw new InvalidOperationException("No calendar is connected any more.");
            foreach (var item in changes.Select(c => c.Id).Distinct())
            {
                var e = layout.Events[item].Event;
                if (changes.Any(c => c.Id == item && c.Op == "delete"))
                {
                    await calendar.DeleteAsync(e.Id, CancellationToken.None);
                    _view.Toast($"Deleted \"{e.Title}\" from your calendar.", 5);
                    continue;
                }
                if (DayLayout.TimesIn(markup, item, layout.Day) is not { } now) continue;
                var was = (Start: TimeZoneInfo.ConvertTime(e.Start, calendar.Zone).DateTime, End: TimeZoneInfo.ConvertTime(e.End, calendar.Zone).DateTime);
                if (now.Start == was.Start && now.End == was.End) continue;
                var id = await calendar.MoveAsync(e.Id, now.Start, now.End, CancellationToken.None);
                _undo.Push(new MovedEvent(layout.Day, id, e.Title, was.Start, was.End));
            }
        }
        catch (Exception ex)
        {
            _view.Toast("Couldn't change your calendar: " + ex.Message, 7);
        }
        finally
        {
            _dayLock.Release();
        }
        if (layout.Day == _day) await ReloadDayAsync();
    }

    /// <summary>Undo of a move or resize: the event goes back to where it was, in the calendar.</summary>
    async Task MoveBackAsync(MovedEvent moved)
    {
        await _dayLock.WaitAsync();
        try
        {
            var calendar = DayData.DayCalendar() ?? throw new InvalidOperationException("No calendar is connected any more.");
            await calendar.MoveAsync(moved.Id, moved.Start, moved.End, CancellationToken.None);
            _view.Toast($"Moved \"{moved.Title}\" back.");
        }
        catch (Exception ex)
        {
            _view.Toast("Couldn't move it back: " + ex.Message, 7);
        }
        finally
        {
            _dayLock.Release();
        }
        if (moved.Day == _day) await ReloadDayAsync();
    }

    // ---------- conversations ----------

    /// <summary>Empties the page. What was on it must have been saved already.</summary>
    void ResetPage()
    {
        _view.ClearStrokes();
        foreach (var n in _notes.ToList()) RemoveNote(n);
        _pending.Clear();
        _undo.Clear();
    }

    /// <summary>Loads a conversation's page and makes it the open one.</summary>
    async Task ShowConversationAsync(string id)
    {
        ResetPage();
        _currentId = id;
        _index.CurrentId = id;
        // A conversation from before each had its own model keeps the one it is opened with, whatever is chosen elsewhere later.
        if (_index.Find(id) is { Model: null }) _index.SetModel(id, _data.DefaultModel);

        var saved = await _data.LoadPageAsync(id);
        // A new page starts empty: its title box at the top says what it is for. (Pages saved before kept the old written hint;
        // it is left out.)
        if (saved is { Count: > 0 })
            foreach (var n in saved.Where(n => !n.IsHint))
            {
                var note = await AddNoteAsync(n.Y, n.Text, n.IsHint, done: true, typed: n.Typed);
                note.Heard = n.Heard;
                foreach (var svg in n.Drawings ?? new List<string>()) AddDrawing(note, svg);
                note.DrawingsSeen = note.Drawings.Count;
                foreach (var e in n.Edits ?? new List<SavedEdit>())
                    if (e.Drawing >= 0 && e.Drawing < note.Drawings.Count)
                        note.Drawings[e.Drawing].Edits[e.Id] = new Layout.EditEntry { Parent = e.Parent, Position = e.Position, Rot = e.Rot, Deleted = e.Deleted, Label = e.Label ?? "", Start = e.Start, End = e.End };
                await LayoutAsync(note);
            }

        // Writing below the last reply hasn't been answered yet (this survives a restart or a switch away).
        double answered = _notes.Where(n => !n.IsHint).Select(n => n.Y + n.Covered).DefaultIfEmpty(0).Max();
        foreach (var s in _view.Strokes())
            if (s.Bottom > answered) _pending.Add(s.Id);

        _dirty = false;
        _view.PageShown();
        UpdateState();
    }

    /// <summary>Runs a change of conversation: stops any answer being written, saves the open one, then makes the change.</summary>
    async Task SwitchAsync(Func<Task> change)
    {
        if (_switching) return;
        _switching = true;
        try
        {
            if (_busy)
            {
                // The half-written reply is dropped and its ink goes back to "not yet answered".
                _discardOnCancel = true;
                _askCts?.Cancel();
                while (_busy) await Task.Delay(20);
            }
            CancelSave();
            await SaveAsync();
            await change();
        }
        catch (Exception ex)
        {
            _view.Toast("Couldn't switch conversation: " + ex.Message);
        }
        finally
        {
            _discardOnCancel = false;
            _switching = false;
        }
    }

    /// <summary>Whether the provider can be asked: a ChatGPT sign-in, or a Mistral key, is stored (or was just given).</summary>
    bool HasCredentials(ModelProvider provider, CodexSignIn? signIn = null) =>
        provider == ModelProvider.Mistral ? _data.MistralKey is not null : (signIn ?? _data.SignIn) is not null;

    static string SignInHint(ModelProvider provider) => provider == ModelProvider.Mistral
        ? "Add your Mistral API key (gear button) to get answers from Mistral."
        : "Sign in with ChatGPT (gear button) to get answers.";

    /// <summary>The model the open conversation is answered by.</summary>
    public string CurrentModel => ModelChoice.Resolve(_index.Find(_currentId)?.Model ?? _data.DefaultModel);

    /// <summary>
    /// Changes the model the open conversation is answered by. It also becomes the one new conversations start with, so the
    /// last choice carries on.
    /// </summary>
    public async Task SetModelAsync(string model)
    {
        model = ModelChoice.Resolve(model);
        _data.DefaultModel = model;
        if (_currentId.Length == 0 || _index.Find(_currentId) is null) return;
        _index.SetModel(_currentId, model);
        await SaveIndexAsync();
    }

    /// <summary>
    /// Starts a new page: the last one under <paramref name="parentId"/> (the top level when null), or right after
    /// <paramref name="afterId"/> as its sibling.
    /// </summary>
    public async Task NewConversationAsync(string? parentId = null, string? afterId = null)
    {
        if (_index.Find(parentId) is null) parentId = null;
        if (_index.Find(afterId) is null) afterId = null;
        // An empty page already is a fresh conversation: it only moves to where the new one was asked for. (A sub-note of the
        // empty page itself is a real new one, and makes the empty page a heading.)
        if (IsBlankNow && _index.Find(_currentId) is { } blank && parentId != blank.Id)
        {
            if (afterId == blank.Id) return;
            if (afterId is not null) _index.Move(blank.Id, afterId, ConversationIndex.Place.After);
            else if (parentId is not null) _index.Move(blank.Id, parentId, ConversationIndex.Place.Inside);
            else _index.Move(blank.Id, null, ConversationIndex.Place.Inside);
            await SaveIndexAsync();
            return;
        }
        await SwitchAsync(async () =>
        {
            var created = _index.Create(DateTimeOffset.UtcNow, _data.DefaultModel, parentId, afterId);
            await DropBlankAsync(keepId: created.Id);
            await ShowConversationAsync(created.Id);
            await SaveIndexAsync();
        });
    }

    /// <summary>Moves a note, with its sub-notes, next to another (or to the end of the top level when the target is null).</summary>
    public async Task MoveConversationAsync(string id, string? targetId, ConversationIndex.Place place)
    {
        if (_index.Move(id, targetId, place)) await SaveIndexAsync();
    }

    /// <summary>Folds or unfolds a note's sub-notes in the contents.</summary>
    public async Task SetCollapsedAsync(string id, bool collapsed)
    {
        if (_index.Find(id) is null) return;
        _index.SetCollapsed(id, collapsed);
        await SaveIndexAsync();
    }

    public async Task OpenConversationAsync(string id)
    {
        if (id == _currentId) return;
        await SwitchAsync(async () =>
        {
            await DropBlankAsync(keepId: id);
            await ShowConversationAsync(id);
            await SaveIndexAsync();
        });
    }

    /// <summary>Deletes a note for good, with everything under it.</summary>
    public async Task DeleteConversationAsync(string id)
    {
        if (!_index.Subtree(id).Any(c => c.Id == _currentId))
        {
            _index.Delete(id, out var removed);
            foreach (var gone in removed) await _data.DeletePageAsync(gone);
            await SaveIndexAsync();
            return;
        }
        await SwitchAsync(async () =>
        {
            var next = _index.Delete(id, out var removed);
            foreach (var gone in removed) await _data.DeletePageAsync(gone);
            _dirty = false; // what was just deleted must not be saved again
            _currentId = "";
            await ShowConversationAsync(next ?? _index.Create(DateTimeOffset.UtcNow, _data.DefaultModel).Id);
            await SaveIndexAsync();
        });
    }

    /// <summary>
    /// Moves a conversation to the archive, or back. Archiving the open one opens the newest left in the main list (or a new one),
    /// so the page shown is always one from the main list unless an archived one is opened on purpose. Sub-notes go with their note,
    /// so archiving a note above the open one does the same.
    /// </summary>
    public async Task ArchiveConversationAsync(string id, bool archived)
    {
        if (_index.Find(id) is null) return;
        if (!archived || !_index.Subtree(id).Any(c => c.Id == _currentId) || _index.IsArchived(_index.Find(id)!))
        {
            _index.SetArchived(id, archived);
            await SaveIndexAsync();
            return;
        }
        if (IsBlankNow && id == _currentId && !_index.Children(id).Any())
        {
            // Nothing to keep: archiving an empty page is just starting afresh.
            await DeleteConversationAsync(id);
            return;
        }
        await SwitchAsync(async () =>
        {
            var next = _index.NextAfterArchiving(id);
            _index.SetArchived(id, true);
            await DropBlankAsync(keepId: next);
            await ShowConversationAsync(next ?? _index.Create(DateTimeOffset.UtcNow, _data.DefaultModel).Id);
            await SaveIndexAsync();
        });
    }

    public async Task RenameConversationAsync(string id, string name)
    {
        _index.Rename(id, name);
        await SaveIndexAsync();
    }

    /// <summary>Conversations nothing was written in don't stay in the list once you move away from them.</summary>
    async Task DropBlankAsync(string? keepId)
    {
        foreach (var id in _index.RemoveBlank(keepId)) await _data.DeletePageAsync(id);
    }

    async Task SaveIndexAsync()
    {
        await _saveLock.WaitAsync();
        try { await _data.SaveIndexAsync(_index); }
        catch (Exception ex) { _view.Toast("Couldn't save the conversation list: " + ex.Message); }
        finally { _saveLock.Release(); }
    }

    // ---------- saving ----------

    /// <summary>Saves a second after the last change.</summary>
    void ScheduleSave()
    {
        if (!_loaded) return;
        _dirty = true;
        if (_switching) return; // the switch saves when it has stopped the answer
        CancelSave();
        var cts = _saveCts = new CancellationTokenSource();
        _ = SaveLaterAsync(cts);
    }

    void CancelSave()
    {
        var cts = _saveCts;
        _saveCts = null;
        cts?.Cancel();
        cts?.Dispose();
    }

    async Task SaveLaterAsync(CancellationTokenSource cts)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(1), cts.Token); }
        catch (OperationCanceledException) { return; }
        if (_saveCts == cts) _saveCts = null;
        if (!_switching) await SaveAsync();
    }

    static List<SavedEdit>? SavedEdits(NoteModel n)
    {
        var list = new List<SavedEdit>();
        for (int i = 0; i < n.Drawings.Count; i++)
            foreach (var (id, e) in n.Drawings[i].Edits)
                list.Add(new SavedEdit(i, id, e.Parent, e.Position, e.Rot, e.Deleted, e.Label.Length > 0 ? e.Label : null, e.Start, e.End));
        return list.Count > 0 ? list : null;
    }

    public async Task SaveAsync()
    {
        await _saveLock.WaitAsync();
        try
        {
            if (!_dirty || _currentId.Length == 0) return;
            _dirty = false;
            var id = _currentId;
            var notes = _notes.Where(n => n.Done)
                .Select(n => new SavedNote(n.Y, n.Text, n.Heard, n.IsHint, n.Drawings.Count > 0 ? n.Drawings.Select(d => d.Markup).ToList() : null, n.IsTyped, SavedEdits(n)))
                .ToList();
            await _data.SavePageAsync(id, notes);

            _index.Touch(id, DateTimeOffset.UtcNow, blank: IsBlankNow);
            // The title comes from the first thing Claude heard on the page.
            var first = _notes.Where(n => !n.IsHint && n.Heard.Length > 0).OrderBy(n => n.Y).FirstOrDefault();
            if (first is not null) _index.SetAutoTitle(id, first.Heard);
            await _data.SaveIndexAsync(_index);
        }
        catch (Exception ex)
        {
            _dirty = true;
            _view.Toast("Couldn't save the page: " + ex.Message);
        }
        finally
        {
            _saveLock.Release();
        }
    }
}
