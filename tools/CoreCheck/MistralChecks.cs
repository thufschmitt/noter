using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Longhand.Services;

/// <summary>
/// Checks for answering with a Mistral model (its chat completions API, with the user's key): what a request looks like, the
/// tool loop, and what the page is told when something goes wrong. Against a fake of the API.
/// </summary>
static class MistralChecks
{
    static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    sealed class Calendar : IAgentTool
    {
        public string? Input;
        public string Name => "calendar_events";
        public string Status => "checking your calendar…";
        public ToolSpec Definition => ToolSpec.Object(Name, "The user's events.", new Dictionary<string, JsonElement> { ["start"] = JsonDocument.Parse("""{"type":"string"}""").RootElement }, "start");
        public Task<string> RunAsync(IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
        {
            Input = input["start"].GetString();
            return Task.FromResult("09:00 Standup, daily");
        }
    }

    static async Task<Exception?> Fails(Func<Task> action)
    {
        try { await action(); return null; }
        catch (Exception ex) { return ex; }
    }

    public static async Task RunAsync(Action<string, bool> check)
    {
        check("Mistral models are offered, and need a Mistral key", ModelChoice.ProviderOf("mistral-large-latest") == ModelProvider.Mistral && ModelChoice.ProviderOf("gpt-6.1-sol") == ModelProvider.ChatGpt
            && ModelChoice.Default == "gpt-6.1-sol");
        check("what was set to Mistral Medium, no longer offered, goes to Mistral 5 Flash, not to a ChatGPT model", ModelChoice.Resolve("mistral-medium-latest") == "mistral-5-flash"
            && ModelChoice.ProviderOf("mistral-medium-latest") == ModelProvider.Mistral && !ModelChoice.All.Any(o => o.Id == "mistral-medium-latest"));
        check("a key is tidied, and something that isn't one is refused", MistralService.CleanKey("  " + FakeMistral.Key + "\n") == FakeMistral.Key && MistralService.CleanKey("not a key") is null && MistralService.CleanKey("") is null);

        // ----- what a request looks like -----
        {
            await using var api = new FakeMistral { AskForTool = false };
            var service = new MistralService(FakeMistral.Key, "mistral-large-latest", baseUrl: api.BaseUrl);
            var result = await service.AskAsync(Png, new[] { new Turn("first", "One.") }, _ => { }, default, typed: "and this", canEdit: true);
            var request = api.Requests.Single();
            check("it goes to Mistral's chat completions, as a stream, with the key", request.Path == "/chat/completions" && request.Headers["Authorization"] == "Bearer " + FakeMistral.Key && request.Headers["Accept"].Contains("text/event-stream"));
            var body = JsonDocument.Parse(request.Body).RootElement;
            var messages = body.GetProperty("messages").EnumerateArray().ToList();
            check("the conversation's model, streamed, and no tools when there are none", body.GetProperty("model").GetString() == "mistral-large-latest" && body.GetProperty("stream").GetBoolean() && !body.TryGetProperty("tools", out _));
            var rules = messages[0].GetProperty("content").GetString()!;
            check("the same rules come first, as a system message, saying there is no web search", messages[0].GetProperty("role").GetString() == "system" && rules.Contains("HEARD:") && rules.Contains("<layout") && rules.Contains("edit on a part")
                && rules.Contains("can't search the web") && !rules.Contains("You can search the web") && !rules.Contains("It is now"));
            check("the earlier page follows as text", messages[1].GetProperty("content").GetString()!.Contains("first") && messages[2].GetProperty("role").GetString() == "assistant" && messages[2].GetProperty("content").GetString() == "HEARD: first\n---\nOne.");
            var newest = messages[^1].GetProperty("content").EnumerateArray().ToList();
            check("then the handwriting as a picture, the typed words, and the time last", newest[0].GetProperty("type").GetString() == "image_url" && newest[0].GetProperty("image_url").GetString()!.StartsWith("data:image/png;base64,")
                && newest.Any(c => c.TryGetProperty("text", out var t) && t.GetString()!.Contains("and this")) && newest[^1].GetProperty("text").GetString()!.StartsWith("It is now"));
            check("and the streamed reply is read", result.Outcome == ReplyOutcome.Done && result.Heard == "what is on tomorrow" && result.Body == "You have a standup at 9.");
        }

        // ----- the tool loop -----
        {
            await using var api = new FakeMistral();
            var tool = new Calendar();
            var statuses = new List<string>();
            var service = new MistralService(FakeMistral.Key, "mistral-5-flash", new IAgentTool[] { tool }, baseUrl: api.BaseUrl);
            var result = await service.AskAsync(Png, Array.Empty<Turn>(), _ => { }, default, statuses.Add);
            check("the tool is offered as a function, one call at a time", api.Requests[0].Body.Contains("\"calendar_events\"") && JsonDocument.Parse(api.Requests[0].Body).RootElement.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString() == "calendar_events"
                && !JsonDocument.Parse(api.Requests[0].Body).RootElement.GetProperty("parallel_tool_calls").GetBoolean());
            check("the tool runs with what the model asked, and the page is told", tool.Input == "2026-11-11" && statuses.SequenceEqual(new[] { "checking your calendar…" }));
            var second = JsonDocument.Parse(api.Requests[1].Body).RootElement.GetProperty("messages").EnumerateArray().ToList();
            check("the second call carries the model's call and the tool's result", api.Requests.Count == 2 && second[^2].GetProperty("tool_calls")[0].GetProperty("id").GetString() == "abcDEF123"
                && second[^1].GetProperty("role").GetString() == "tool" && second[^1].GetProperty("tool_call_id").GetString() == "abcDEF123" && second[^1].GetProperty("content").GetString() == "09:00 Standup, daily");
            check("and the reply is the last round's", result.Body == "You have a standup at 9.");
        }

        // ----- when something goes wrong -----
        {
            await using var api = new FakeMistral { AskForTool = false };
            var refused = await Fails(() => new MistralService("wrong-key-0123456789abc", "mistral-large-latest", baseUrl: api.BaseUrl).AskAsync(Png, Array.Empty<Turn>(), _ => { }, default));
            check("a refused key says to check it in the settings", refused is CodexSignInException && refused.Message.Contains("Mistral") && refused.Message.Contains("gear"));
            api.FailStatus = 429;
            var limited = await Fails(() => new MistralService(FakeMistral.Key, "mistral-large-latest", baseUrl: api.BaseUrl).AskAsync(Png, Array.Empty<Turn>(), _ => { }, default));
            check("a rate limit says so", limited is CodexRateLimitException && limited.Message.Contains("rate limit"));
            api.FailStatus = 0;
            api.Finish = "length";
            check("an answer cut short is marked so", (await new MistralService(FakeMistral.Key, "mistral-large-latest", baseUrl: api.BaseUrl).AskAsync(Png, Array.Empty<Turn>(), _ => { }, default)).Outcome == ReplyOutcome.Truncated);
        }
    }
}
