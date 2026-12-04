using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Longhand.Services;

/// <summary>A model that answers the page: ChatGPT's (<see cref="CodexService"/>) or Mistral's (<see cref="MistralService"/>).</summary>
public interface IModelService
{
    /// <summary>The model this service asks.</summary>
    string Model { get; }

    /// <summary>
    /// Asks about the newest handwriting (a PNG), typed note or edits, with the earlier page as text, and streams the reply as it is
    /// written. Tools run in between; <paramref name="onStatus"/> says what one is doing while it runs.
    /// </summary>
    Task<ReplyResult> AskAsync(byte[]? png, IReadOnlyList<Turn> history, Action<ReplyParser.Parsed> onProgress, CancellationToken ct,
        Action<string>? onStatus = null, bool hasContext = false, IReadOnlyList<LegendEntry>? legend = null, string? typed = null, string? cacheKey = null,
        string? edits = null, bool canEdit = false);
}

/// <summary>Runs a tool the model called, by name, with the arguments it wrote (JSON); anything that goes wrong comes back as an error the model reads.</summary>
public static class ToolRunner
{
    public static async Task<string> RunAsync(IReadOnlyList<IAgentTool> tools, string name, string? arguments, CancellationToken ct)
    {
        var tool = tools.FirstOrDefault(t => t.Name == name);
        if (tool is null) return $"Error: there is no tool called {name}.";
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return "Error: the tool's input must be a JSON object.";
            var input = doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
            return await tool.RunAsync(input, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (JsonException)
        {
            return "Error: the tool's input wasn't valid JSON.";
        }
        catch (Exception ex)
        {
            // The model sees what went wrong and can say so, or try again differently.
            return "Error: " + ex.Message;
        }
    }
}
