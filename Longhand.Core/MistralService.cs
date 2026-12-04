using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Longhand.Services;

/// <summary>
/// Asks a Mistral model through Mistral's chat completions API, with the user's own API key: the same rules, picture and tools as
/// <see cref="CodexService"/>, in that API's shape, streamed. The app's tools (the calendar, connected apps) run here between
/// rounds. Mistral's chat API has no web search, so the model is told it can't search.
/// </summary>
public sealed class MistralService : IModelService
{
    public const string DefaultBaseUrl = "https://api.mistral.ai/v1";
    const int MaxTurns = 12;
    const int MaxToolRounds = 6;

    static readonly HttpClient SharedHttp = new() { Timeout = Timeout.InfiniteTimeSpan };

    readonly string _apiKey;
    readonly string _model;
    readonly IReadOnlyList<IAgentTool> _agentTools;
    readonly TimeZoneInfo _zone;
    readonly string _baseUrl;
    readonly HttpClient _http;
    readonly string? _instructions;

    /// <param name="model">One of the Mistral models in <see cref="ModelChoice.All"/>.</param>
    /// <param name="baseUrl">Only for tests against a local fake; the app leaves it null.</param>
    public MistralService(string apiKey, string model, IReadOnlyList<IAgentTool>? agentTools = null, TimeZoneInfo? zone = null, string? baseUrl = null,
        HttpClient? http = null, string? instructions = null)
    {
        _apiKey = apiKey.Trim();
        _model = model;
        _agentTools = agentTools ?? Array.Empty<IAgentTool>();
        _zone = zone ?? TimeZoneInfo.Local;
        _baseUrl = (baseUrl ?? DefaultBaseUrl).TrimEnd('/');
        _http = http ?? SharedHttp;
        _instructions = instructions;
    }

    public string Model => _model;

    /// <summary>Roughly what a Mistral key looks like (letters and digits, no spaces); the API says whether it works.</summary>
    public static string? CleanKey(string? key)
    {
        key = key?.Trim();
        return key is { Length: >= 16 and <= 200 } && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ? key : null;
    }

    public async Task<ReplyResult> AskAsync(byte[]? png, IReadOnlyList<Turn> history, Action<ReplyParser.Parsed> onProgress, CancellationToken ct,
        Action<string>? onStatus = null, bool hasContext = false, IReadOnlyList<LegendEntry>? legend = null, string? typed = null, string? cacheKey = null,
        string? edits = null, bool canEdit = false)
    {
        var messages = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = ModelPrompt.Instructions(canEdit, _instructions, webSearch: false) } };
        foreach (var turn in history.Skip(Math.Max(0, history.Count - MaxTurns)))
        {
            messages.Add(new JsonObject { ["role"] = "user", ["content"] = $"(earlier handwriting, transcribed) {turn.Heard}" });
            messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = $"HEARD: {turn.Heard}\n---\n{turn.Reply}" });
        }
        var content = new JsonArray();
        foreach (var part in ModelPrompt.UserParts(png, hasContext, legend, typed, edits, _zone))
            content.Add(part.Png is { } picture
                ? new JsonObject { ["type"] = "image_url", ["image_url"] = "data:image/png;base64," + Convert.ToBase64String(picture) }
                : new JsonObject { ["type"] = "text", ["text"] = part.Text });
        messages.Add(new JsonObject { ["role"] = "user", ["content"] = content });

        var text = new StringBuilder();
        var outcome = ReplyOutcome.Done;
        for (int round = 0; ; round++)
        {
            text.Clear(); // only the last round's text is the reply
            var (finish, calls) = await RoundAsync(messages, text, onProgress, onStatus, ct);
            outcome = finish;
            if (calls.Count == 0 || outcome != ReplyOutcome.Done || round >= MaxToolRounds) break;

            // The model asked for the app's tools: its message with the calls goes back with each call's result, and it is asked again.
            messages.Add(new JsonObject
            {
                ["role"] = "assistant",
                ["content"] = text.ToString(),
                ["tool_calls"] = new JsonArray(calls.Select(c => (JsonNode)new JsonObject
                {
                    ["id"] = c.Id, ["type"] = "function", ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = c.Arguments.ToString() },
                }).ToArray()),
            });
            foreach (var call in calls)
                messages.Add(new JsonObject
                {
                    ["role"] = "tool", ["tool_call_id"] = call.Id, ["name"] = call.Name,
                    ["content"] = await ToolRunner.RunAsync(_agentTools, call.Name, call.Arguments.ToString(), ct),
                });
        }

        var final = ReplyParser.Parse(text.ToString(), finished: true);
        return new ReplyResult(outcome, final.Heard, final.Body, final.Drawings ?? Array.Empty<string>(), final.Erases);
    }

    sealed class Call
    {
        public string Id = "", Name = "";
        public readonly StringBuilder Arguments = new();
    }

    /// <summary>One request: streams its text into <paramref name="text"/> and returns how it ended and the tools it called.</summary>
    async Task<(ReplyOutcome Outcome, List<Call> Calls)> RoundAsync(JsonArray messages, StringBuilder text, Action<ReplyParser.Parsed> onProgress, Action<string>? onStatus, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["model"] = _model,
            ["messages"] = messages.DeepClone(),
            ["stream"] = true,
        };
        if (_agentTools.Count > 0)
        {
            body["tools"] = new JsonArray(_agentTools.Select(t => (JsonNode)new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = t.Definition.Name,
                    ["description"] = t.Definition.Description,
                    ["parameters"] = JsonNode.Parse(t.Definition.Parameters.GetRawText()),
                },
            }).ToArray());
            body["tool_choice"] = "auto";
            body["parallel_tool_calls"] = false;
        }

        using var response = await SendAsync(body.ToJsonString(), ct);
        var calls = new SortedDictionary<int, Call>();
        string? finish = null;

        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        bool done = false;
        while (!done && await reader.ReadLineAsync(ct) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var payload = line[5..].Trim();
            if (payload == "[DONE]") { done = true; break; }
            JsonNode? chunk;
            try { chunk = JsonNode.Parse(payload); } catch (JsonException) { continue; }
            if (chunk?["error"] is JsonNode error) throw new InvalidOperationException((error is JsonValue ? (string?)error : (string?)error["message"]) ?? "Mistral couldn't answer");
            if (chunk?["choices"] is not JsonArray choices || choices.Count == 0) continue;
            var choice = choices[0];
            var delta = choice?["delta"];
            if (Words(delta?["content"]) is { Length: > 0 } words)
            {
                text.Append(words);
                var parsed = ReplyParser.Parse(text.ToString(), finished: false);
                if (parsed.Ready) onProgress(parsed);
            }
            if (delta?["tool_calls"] is JsonArray toolCalls)
                foreach (var tc in toolCalls)
                {
                    int index = (int?)tc?["index"] ?? calls.Count;
                    if (!calls.TryGetValue(index, out var call))
                    {
                        calls[index] = call = new Call();
                        // Anything written before a tool call is throwaway preamble; the real reply comes after the last one.
                        text.Clear();
                    }
                    if ((string?)tc?["id"] is { Length: > 0 } id) call.Id = id;
                    if ((string?)tc?["function"]?["name"] is { Length: > 0 } name)
                    {
                        call.Name = name;
                        onStatus?.Invoke(_agentTools.FirstOrDefault(t => t.Name == name)?.Status ?? "working…");
                    }
                    var args = tc?["function"]?["arguments"];
                    if (args is JsonValue v && v.TryGetValue<string>(out var piece)) call.Arguments.Append(piece);
                    else if (args is JsonObject o) call.Arguments.Append(o.ToJsonString());
                }
            if ((string?)choice?["finish_reason"] is { Length: > 0 } reason) finish = reason;
        }
        if (finish is null) throw new InvalidOperationException("The answer stopped before it was finished. Tap Ask to try again.");
        var outcome = finish switch
        {
            "length" or "model_length" => ReplyOutcome.Truncated,
            "error" => throw new InvalidOperationException("Mistral couldn't finish the answer."),
            _ => ReplyOutcome.Done,
        };
        return (outcome, calls.Values.Where(c => c.Name.Length > 0).ToList());
    }

    /// <summary>The words in a chunk's content: a string, or (from models that think first) a list of parts, of which only the text counts.</summary>
    static string? Words(JsonNode? content) => content switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonArray parts => string.Concat(parts.Where(p => (string?)p?["type"] == "text").Select(p => (string?)p?["text"])),
        _ => null,
    };

    async Task<HttpResponseMessage> SendAsync(string json, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _baseUrl + "/chat/completions") { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        request.Headers.UserAgent.ParseAdd("Longhand");
        request.Headers.Accept.ParseAdd("text/event-stream");
        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.IsSuccessStatusCode) return response;

        var status = response.StatusCode;
        var body = await response.Content.ReadAsStringAsync(ct);
        response.Dispose();
        var detail = Detail(body);
        throw status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new CodexSignInException("Mistral refused the API key" + (detail is null ? "" : $" ({detail})") + ". Check it in the settings (gear button)."),
            HttpStatusCode.TooManyRequests => new CodexRateLimitException(detail ?? "Too many requests right now."),
            _ => new InvalidOperationException($"Mistral answered {(int)status}" + (detail is null ? "." : $": {detail}")),
        };
    }

    /// <summary>The error message in an error answer's body, if it has one.</summary>
    static string? Detail(string body)
    {
        try
        {
            var node = JsonNode.Parse(body);
            return (string?)node?["message"] ?? (string?)node?["error"]?["message"] ?? (node?["detail"] is JsonValue d ? (string?)d : null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return body.Length is > 0 and < 300 ? body.Trim() : null;
        }
    }
}
