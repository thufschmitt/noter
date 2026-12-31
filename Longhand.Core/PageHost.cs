using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Longhand.Services;

/// <summary>
/// Everything the page needs from the screen it is shown on: the ink, the notes as drawn things, and a few messages. The
/// Windows app implements it over XAML; the web server implements it by talking to a browser.
/// </summary>
public interface IPageView
{
    // ----- the ink -----
    IReadOnlyList<StrokeSpan> Strokes();
    /// <summary>Moves every stroke whose top is at or below <paramref name="anchor"/> by <paramref name="delta"/>, except the ones in <paramref name="keep"/>.</summary>
    void ShiftStrokes(double anchor, double delta, IReadOnlySet<uint> keep);
    /// <summary>Moves these strokes, those that are still there, by this much.</summary>
    void MoveStrokes(IReadOnlyCollection<uint> ids, double dx, double dy);
    /// <returns>False when there is no such stroke any more.</returns>
    bool DeleteStroke(uint id);
    /// <summary>The points a stroke was drawn through, in page coordinates and drawing order; null when there is no such stroke.</summary>
    IReadOnlyList<(double X, double Y)>? StrokePoints(uint id);
    /// <summary>Removes a stroke and returns what <see cref="RestoreStrokes"/> needs to put it back; null when there is no such stroke.</summary>
    object? TakeStroke(uint id);
    /// <summary>Puts back strokes that were erased; <paramref name="token"/> is what <see cref="PageSession.StrokesErased"/> was given.</summary>
    void RestoreStrokes(object token);
    void ClearStrokes();

    // ----- the notes -----
    void NoteAdded(NoteModel note);
    /// <summary>The note's <see cref="NoteModel.Shown"/> text changed.</summary>
    void NoteChanged(NoteModel note);
    void NoteRemoved(NoteModel note);
    void DrawingAdded(NoteModel note, DrawingModel drawing);
    void DrawingsCleared(NoteModel note);
    /// <summary>The drawing's <see cref="DrawingModel.Markup"/> was replaced (by the model, or by undoing an edit): show it again. It will be measured next.</summary>
    void DrawingChanged(NoteModel note, DrawingModel drawing);
    /// <summary>How wide the blocks are laid out (the page's text width), which says where a block is on the page.</summary>
    double TextWidth => PageLayout.PageMaxWidth - PageLayout.MarginX - PageLayout.RightPad - 8;
    /// <summary>Whether the user can select, move, turn and delete the editable parts of a drawing here. The model is told, so it doesn't offer what can't be done.</summary>
    bool CanEdit { get; }
    /// <summary>Works out how many rule lines the note's words and each drawing take (sets <see cref="NoteModel.Lines"/> and <see cref="DrawingModel.Lines"/>).</summary>
    Task MeasureAsync(NoteModel note);
    /// <summary>Puts the note's pieces where its <see cref="NoteModel.Y"/> says.</summary>
    void Place(NoteModel note);
    /// <summary>Something on the page grew or moved, so the sheet may need to be taller.</summary>
    void ContentChanged();
    void EnsureVisible(double bottom);
    /// <summary>A conversation has just been put on the page.</summary>
    void PageShown();

    /// <summary>
    /// The picture Claude reads: the strokes with these ids on white, each in its pen's colour (plain ink in black; see
    /// <see cref="Pens.SnapshotValue"/>). With a context, what they were written over too: the earlier ink faded, the replies in blue.
    /// </summary>
    Task<byte[]> RenderSnapshotAsync(IReadOnlyList<uint> strokeIds, SnapshotContext? context);

    // ----- messages -----
    /// <summary>
    /// Asks the user to sign in for <paramref name="provider"/>: to paste their ChatGPT sign-in (the Codex CLI's auth.json), or a
    /// Mistral API key. What they give is stored; the ChatGPT sign-in is also returned (null if they gave none, or for Mistral).
    /// </summary>
    Task<CodexSignIn?> RequestSignInAsync(ModelProvider provider = ModelProvider.ChatGpt);
    void Toast(string message, double seconds = 3.5);
    /// <summary>A typed note couldn't be sent, so the words go back where they were typed.</summary>
    void RestoreTyped(string text);
    void StateChanged(PageState state);

    /// <summary>The calendar app shows this day now (<paramref name="today"/> when it is today). Only the calendar app is told.</summary>
    void DayShown(DateOnly day, bool today) { }

    /// <summary>The calendar app: where the day's timeline is on the page now; null when it isn't shown.</summary>
    Task<TimelineGeometry?> TimelineAsync(NoteModel note, DrawingModel drawing) => Task.FromResult<TimelineGeometry?>(null);

    /// <summary>
    /// The calendar app: the title of an event the user drew, from the handwriting in <paramref name="words"/> (read on the device), or
    /// typed by the user when it can't be read. <paramref name="when"/> says which event (like "14:00–15:00"); <paramref name="current"/>
    /// is its title when the writing renames an event already there. Null leaves the event as it is (or not added).
    /// </summary>
    Task<string?> EventTitleAsync(IReadOnlyList<uint> words, string when, string? current = null) => Task.FromResult<string?>(current is null ? "New event" : null);

    /// <summary>Something failed that the page caught and carried on from (the user is told in a note): kept for the user to report, with where it happened.</summary>
    void ErrorCaught(Exception error, string where) { }
}

/// <summary>What the calendar app needs besides <see cref="IPageData"/>: the connected calendars, read fresh each time so changes to them take effect at once.</summary>
public interface IDayData
{
    /// <summary>The connected calendars; null when none is connected.</summary>
    DayCalendar? DayCalendar();
    /// <summary>The user's time zone, which says what day it is.</summary>
    TimeZoneInfo Zone { get; }
}

/// <summary>What one Ask needs, gathered fresh each time so changes to settings and connected apps take effect at once.</summary>
/// <param name="Unavailable">Connected apps left out of this answer: their sign-in couldn't be renewed, or they couldn't be reached.</param>
public sealed record PreparedAsk(IModelService Model, IReadOnlyList<LegendEntry> Legend, IReadOnlyList<string>? Unavailable = null);

/// <summary>Where the conversations and settings live: Windows storage in the app, a data folder on the server.</summary>
public interface IPageData
{
    /// <summary>The stored ChatGPT sign-in, or null when there is none.</summary>
    CodexSignIn? SignIn { get; }
    /// <summary>The stored Mistral API key, or null when there is none.</summary>
    string? MistralKey => null;
    /// <summary>The model a new conversation starts with: the one last chosen.</summary>
    string DefaultModel { get; set; }
    Task<ConversationIndex> LoadIndexAsync();
    Task SaveIndexAsync(ConversationIndex index);
    /// <summary>Loads a conversation's notes, and puts its ink on the page (the platform keeps the ink). Null when nothing is saved yet.</summary>
    Task<List<SavedNote>?> LoadPageAsync(string id);
    Task SavePageAsync(string id, IReadOnlyList<SavedNote> notes);
    Task DeletePageAsync(string id);
    /// <param name="model">The model the open conversation is answered by: a ChatGPT one is asked with <paramref name="signIn"/>, a Mistral one with <see cref="MistralKey"/>.</param>
    Task<PreparedAsk> PrepareAskAsync(CodexSignIn? signIn, string model, CancellationToken ct);
}
