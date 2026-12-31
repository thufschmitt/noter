using System;
using System.Collections.Generic;
using System.Linq;

namespace Longhand.Services;

/// <summary>Who answers: OpenAI models through the user's ChatGPT subscription, or Mistral's with an API key.</summary>
public enum ModelProvider { ChatGpt, Mistral }

/// <summary>
/// The models the settings offer: OpenAI models a ChatGPT subscription can use through the Codex backend (from the Codex CLI's
/// own catalog), and Mistral models that read pictures and call tools, through Mistral's API with the user's key. The first is
/// the default.
/// </summary>
public static class ModelChoice
{
    public sealed record Option(string Id, string Label, ModelProvider Provider = ModelProvider.ChatGpt);

    public static readonly IReadOnlyList<Option> All = new[]
    {
        new Option("gpt-6.1-sol", "GPT-6.1 Sol"),
        new Option("gpt-6.1-terra", "GPT-6.1 Terra"),
        new Option("mistral-large-latest", "Mistral Large", ModelProvider.Mistral),
        new Option("mistral-5-flash", "Mistral 5 Flash", ModelProvider.Mistral),
    };

    /// <summary>
    /// Models that were offered and went away, with the one that takes over, so what was set to them stays with the same provider (and
    /// key). Mistral retires Medium on 30 April 2027.
    /// </summary>
    static readonly IReadOnlyDictionary<string, string> Replaced = new Dictionary<string, string>
    {
        ["mistral-medium-latest"] = "mistral-5-flash",
    };

    public static string Default => All[0].Id;

    /// <summary>A saved id that is no longer offered gives the model that replaced it, or else (a Claude model, say) the default.</summary>
    public static string Resolve(string? id)
    {
        if (id is not null && Replaced.TryGetValue(id, out var successor)) id = successor;
        return All.Any(o => o.Id == id) ? id! : Default;
    }

    public static ModelProvider ProviderOf(string? id) => All.FirstOrDefault(o => o.Id == Resolve(id))?.Provider ?? ModelProvider.ChatGpt;

    /// <summary>How the provider is named to the user.</summary>
    public static string ProviderName(ModelProvider provider) => provider == ModelProvider.Mistral ? "Mistral" : "ChatGPT";
}
