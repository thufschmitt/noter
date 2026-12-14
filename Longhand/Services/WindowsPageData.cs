using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Input.Inking;

namespace Longhand.Services;

/// <summary>Where the page keeps things on Windows: the app's local folder, Credential Manager and local settings.</summary>
public sealed class WindowsPageData : IPageData, IDayData
{
    readonly Func<InkStrokeContainer> _ink;
    readonly McpOAuth _oauth;
    readonly Nextcloud _nextcloud;
    readonly Func<string, CancellationToken, Task<string>> _copy;

    /// <param name="ink">The page's ink, which is loaded into and saved from the canvas the user writes on.</param>
    /// <param name="copy">Puts text the model asks for on the clipboard (see <see cref="ClipboardTool"/>).</param>
    public WindowsPageData(Func<InkStrokeContainer> ink, McpOAuth oauth, Nextcloud nextcloud, Func<string, CancellationToken, Task<string>> copy)
    {
        _ink = ink;
        _oauth = oauth;
        _nextcloud = nextcloud;
        _copy = copy;
    }

    public CodexSignIn? SignIn => SignInStore.Load();
    public string? MistralKey => MistralKeyStore.Load();

    public string DefaultModel
    {
        get => ModelStore.Load();
        set => ModelStore.Save(value);
    }

    public Task<ConversationIndex> LoadIndexAsync() => ConversationStore.LoadAsync();
    /// <summary>Raised after the list of pages is saved, so the contents can show what changed (a title, a new page, a move).</summary>
    public event Action? IndexSaved;

    public async Task SaveIndexAsync(ConversationIndex index)
    {
        await ConversationStore.SaveAsync(index);
        IndexSaved?.Invoke();
    }

    public async Task<List<SavedNote>?> LoadPageAsync(string id) =>
        await PageStore.LoadAsync(await ConversationStore.FolderAsync(id), _ink());

    public async Task SavePageAsync(string id, IReadOnlyList<SavedNote> notes) =>
        await PageStore.SaveAsync(await ConversationStore.FolderAsync(id), _ink(), notes);

    public Task DeletePageAsync(string id) => ConversationStore.DeleteAsync(id);

    /// <summary>
    /// The model can always copy text to the clipboard. It gets the calendar while a Nextcloud account is connected, and the tools of the connected apps (Longhand calls
    /// them itself); apps whose sign-in can't be renewed or that can't be reached are left out and named. A renewed ChatGPT
    /// sign-in is saved at once, since the old refresh token stops working when it is used.
    /// </summary>
    public async Task<PreparedAsk> PrepareAskAsync(CodexSignIn? signIn, string model, CancellationToken ct)
    {
        var tools = new List<IAgentTool> { new ClipboardTool(_copy) };
        var settings = WindowsSettings.Local;
        var nextcloud = NextcloudStore.Load();
        if (nextcloud is not null) tools.AddRange(CalendarTools.For(_nextcloud, nextcloud, calendars: NextcloudStore.Calendars(), defaultCalendar: DefaultCalendar.For(settings, DefaultCalendar.Nextcloud)));
        if (GoogleStore.Book.Connected) tools.AddRange(GoogleCalendarTools.For(Google(), GoogleStore.Book.CanWrite, calendars: GoogleStore.Book.Calendars(), defaultCalendar: DefaultCalendar.For(settings, DefaultCalendar.Google)));
        var (connectors, expired) = await ConnectorStore.ActiveAsync(_oauth, ct);
        var (appTools, failures) = await McpTool.ForWithReasonsAsync(connectors, ct);
        var unreachable = failures.Select(f => f.Reason.Length > 0 ? $"{f.Name} ({f.Reason})" : f.Name);
        tools.AddRange(appTools);
        var legend = await SymbolStore.LegendAsync();
        var hint = DefaultCalendar.Hint(DefaultCalendar.Read(settings), GoogleStore.Book.Connected && GoogleStore.Book.CanWrite, nextcloud is not null);
        var instructions = hint is null ? null : "- " + hint;
        IModelService service = ModelChoice.ProviderOf(model) == ModelProvider.Mistral
            ? new MistralService(MistralKeyStore.Load() ?? throw new CodexSignInException("Add your Mistral API key (gear button) to get answers from Mistral."), model, tools, instructions: instructions)
            : new CodexService(signIn ?? throw new CodexSignInException("Sign in with ChatGPT (gear button) to get answers."), renewed => { SignInStore.Save(renewed); return Task.CompletedTask; }, model, tools, instructions: instructions);
        return new PreparedAsk(service, legend, expired.Concat(unreachable).ToList());
    }

    GoogleCalendar Google() => new(ct => GoogleStore.Book.AccessTokenAsync(_oauth, ct));

    // ---------- IDayData: the calendar app ----------

    public TimeZoneInfo Zone => TimeZoneInfo.Local;

    public DayCalendar? DayCalendar() => Services.DayCalendar.From(
        GoogleStore.Book.Connected ? Google() : null, GoogleStore.Book.CanWrite, GoogleStore.Book.Calendars(),
        _nextcloud, NextcloudStore.Load(), NextcloudStore.Calendars(), Zone, DefaultCalendar.Read(WindowsSettings.Local));
}
