using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Longhand.Services;

/// <summary>
/// Lets the model put text on the system clipboard, so the user can paste it into another app (a reply to send, an address, some
/// code). The platform does the copying: Windows sets the clipboard itself; a browser may need a tap first, and says so.
/// </summary>
public sealed class ClipboardTool : IAgentTool
{
    public const string ToolName = "copy_to_clipboard";
    /// <summary>The most text that is copied at once.</summary>
    public const int MaxLength = 100_000;

    readonly Func<string, CancellationToken, Task<string>> _copy;

    /// <param name="copy">Puts the text on the clipboard and returns what happened, in words for the model (e.g. "Copied.").</param>
    public ClipboardTool(Func<string, CancellationToken, Task<string>> copy) => _copy = copy;

    public string Name => ToolName;
    public string Status => "copying to the clipboard…";

    public ToolSpec Definition => ToolSpec.Object(
        ToolName,
        "Puts text on the user's system clipboard, replacing what was there, so they can paste it into another app. Use it only " +
        "when the user asks for something to be copied (in words, or with one of their symbols), with exactly the text they " +
        "should get: the finished thing, such as a drafted message, an address, a list or some code, with no commentary around it. " +
        "Plain text only. Call it once, with all of the text. In your reply, say briefly what you copied; if the result says it " +
        "wasn't copied yet, pass on what it says the user should do.",
        new Dictionary<string, JsonElement>
        {
            ["text"] = JsonDocument.Parse("""{"type":"string","description":"The text to put on the clipboard, exactly as it should be pasted."}""").RootElement.Clone(),
        },
        "text");

    public async Task<string> RunAsync(IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
    {
        if (!input.TryGetValue("text", out var value) || value.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException("text must be a string.");
        var text = value.GetString() ?? "";
        if (text.Length == 0) throw new InvalidOperationException("There is nothing to copy: text is empty.");
        if (text.Length > MaxLength) throw new InvalidOperationException($"That is too long to copy: at most {MaxLength} characters.");
        return await _copy(text, ct);
    }
}
