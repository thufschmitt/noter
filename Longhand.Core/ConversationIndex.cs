using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Longhand.Services;

/// <summary>
/// One conversation in the list. <c>AutoTitle</c> comes from the first exchange; a name the user gave wins over it.
/// <c>Model</c> is the Claude model this conversation is answered by (null for one saved before each had its own).
/// <c>Archived</c> ones are kept, and can still be opened, but are listed apart so they don't clutter the list; a note's sub-notes
/// go with it. Notes nest: <c>ParentId</c> is the note this one sits under (null at the top), and siblings keep their order in
/// <see cref="ConversationIndex.Items"/>. <c>Collapsed</c> hides a note's sub-notes in the contents.
/// </summary>
public sealed record Conversation(string Id, string AutoTitle, string CustomTitle, DateTimeOffset Updated, bool Blank, string? Model = null, bool Archived = false,
    string? ParentId = null, bool Collapsed = false)
{
    [JsonIgnore]
    public string Title => CustomTitle.Length > 0 ? CustomTitle : AutoTitle.Length > 0 ? AutoTitle : "New page";
}

/// <summary>
/// The list of conversations and which one is open. Pure bookkeeping, so it can be checked without Windows; the pages
/// themselves live in one folder per conversation (see ConversationStore).
/// </summary>
public sealed class ConversationIndex
{
    public const int MaxTitle = 48;

    /// <summary>Where a moved note lands next to another: just above it, just below it (with its sub-notes), or as its last sub-note.</summary>
    public enum Place { Before, After, Inside }

    public List<Conversation> Items { get; set; } = new();
    public string? CurrentId { get; set; }

    public static ConversationIndex Parse(string? json)
    {
        ConversationIndex index;
        try { index = string.IsNullOrWhiteSpace(json) ? new() : JsonSerializer.Deserialize<ConversationIndex>(json) ?? new(); }
        catch (JsonException) { index = new(); }

        // A hand-edited or damaged file shouldn't be able to break the list.
        var seen = new HashSet<string>();
        index.Items = (index.Items ?? new())
            .Where(c => !string.IsNullOrEmpty(c.Id) && seen.Add(c.Id))
            .Select(c => c with { AutoTitle = c.AutoTitle ?? "", CustomTitle = c.CustomTitle ?? "" })
            .ToList();
        // A parent that is missing, or a loop of parents, would hide notes: those go back to the top.
        for (var i = 0; i < index.Items.Count; i++)
        {
            var c = index.Items[i];
            if (c.ParentId is null) continue;
            if (index.Find(c.ParentId) is null || index.Ancestors(c.ParentId).Any(a => a.Id == c.Id) || c.ParentId == c.Id)
                index.Items[i] = c with { ParentId = null };
        }
        if (index.Find(index.CurrentId) is null) index.CurrentId = index.NextToOpen();
        return index;
    }

    public string ToJson() => JsonSerializer.Serialize(this);

    public Conversation? Find(string? id) => id is null ? null : Items.FirstOrDefault(c => c.Id == id);

    public IEnumerable<Conversation> Newest() => Items.OrderByDescending(c => c.Updated);

    /// <summary>The notes a note sits in, nearest first. Stops at a loop, so a damaged file can't hang it.</summary>
    public IEnumerable<Conversation> Ancestors(string? id)
    {
        var seen = new HashSet<string>();
        for (var c = Find(Find(id)?.ParentId); c is not null && seen.Add(c.Id); c = Find(c.ParentId)) yield return c;
    }

    /// <summary>The way down to a note from the top: its ancestors, outermost first, then the note.</summary>
    public List<Conversation> Path(string? id) => Find(id) is { } c ? Ancestors(id).Reverse().Append(c).ToList() : new();

    /// <summary>The notes directly under <paramref name="parentId"/> (null for the top), in their order.</summary>
    public IEnumerable<Conversation> Children(string? parentId) => Items.Where(c => c.ParentId == parentId);

    /// <summary>A note and everything under it, the note first.</summary>
    public List<Conversation> Subtree(string id)
    {
        var all = new List<Conversation>();
        if (Find(id) is not { } root) return all;
        var seen = new HashSet<string>();
        void Walk(Conversation c)
        {
            if (!seen.Add(c.Id)) return;
            all.Add(c);
            foreach (var child in Children(c.Id).ToList()) Walk(child);
        }
        Walk(root);
        return all;
    }

    /// <summary>Archived itself, or sitting under an archived note.</summary>
    public bool IsArchived(Conversation c) => c.Archived || Ancestors(c.Id).Any(a => a.Archived);

    /// <summary>The conversations in the main list, newest first.</summary>
    public IEnumerable<Conversation> Active() => Newest().Where(c => !IsArchived(c));

    /// <summary>The archived conversations (with what sits under them), newest first.</summary>
    public IEnumerable<Conversation> Archived() => Newest().Where(IsArchived);

    /// <summary>
    /// The contents, as rows to show in order with how deep each sits: the main list (<paramref name="archived"/> false), or the
    /// archived notes, each with the notes under it. A collapsed note's sub-notes are left out unless <paramref name="all"/>.
    /// </summary>
    public List<(Conversation Note, int Depth)> Outline(bool archived, bool all = false)
    {
        var rows = new List<(Conversation, int)>();
        var seen = new HashSet<string>();
        void Walk(Conversation c, int depth)
        {
            if (!seen.Add(c.Id)) return;
            rows.Add((c, depth));
            if (c.Collapsed && !all) return;
            foreach (var child in Children(c.Id).ToList())
                if (archived || !child.Archived) Walk(child, depth + 1);
        }
        // In the archive, the roots are the archived notes whose parent isn't archived itself.
        var roots = archived ? Items.Where(c => c.Archived && !Ancestors(c.Id).Any(a => a.Archived)) : Children(null).Where(c => !c.Archived);
        foreach (var c in roots.ToList()) Walk(c, 0);
        return rows;
    }

    /// <summary>How many notes are under this one (all levels).</summary>
    public int Descendants(string id) => Subtree(id).Count - 1;

    /// <summary>What to open when the open one goes away: the newest in the main list, else the newest archived one.</summary>
    string? NextToOpen() => (Active().FirstOrDefault() ?? Newest().FirstOrDefault())?.Id;

    /// <summary>
    /// Adds an empty conversation, answered by <paramref name="model"/>, and makes it the open one. It goes last under
    /// <paramref name="parentId"/> (the top when null), or just after <paramref name="afterId"/> when that is given (a sibling of it).
    /// </summary>
    public Conversation Create(DateTimeOffset now, string? model = null, string? parentId = null, string? afterId = null)
    {
        if (Find(afterId) is { } after) parentId = after.ParentId;
        else afterId = null;
        if (Find(parentId) is null) parentId = null;
        var created = new Conversation(Guid.NewGuid().ToString("N"), "", "", now, Blank: true, model, ParentId: parentId);
        Items.Add(created);
        if (afterId is not null) Move(created.Id, afterId, Place.After);
        // A new sub-note shows: its parent unfolds.
        if (parentId is not null) Change(parentId, c => c with { Collapsed = false });
        CurrentId = created.Id;
        return created;
    }

    /// <summary>
    /// Moves a note (with its sub-notes) next to <paramref name="targetId"/>, or to the end of the top level when that is null.
    /// Refused (false) when it would put a note inside itself.
    /// </summary>
    public bool Move(string id, string? targetId, Place place)
    {
        if (Find(id) is not { } moving) return false;
        var target = Find(targetId);
        if (targetId is not null && target is null) return false;
        if (target is not null && (target.Id == id || Ancestors(target.Id).Any(a => a.Id == id))) return false;

        var parentId = target is null ? null : place == Place.Inside ? target.Id : target.ParentId;
        Items.Remove(moving);
        moving = moving with { ParentId = parentId };
        int at;
        if (target is null || place == Place.Inside) at = Items.Count;
        else if (place == Place.Before) at = Items.IndexOf(target);
        else
        {
            // After the target's whole subtree, so it stays together in the file too (its order among siblings is what counts).
            var under = Subtree(target.Id).Select(c => Items.IndexOf(c)).Max();
            at = under + 1;
        }
        Items.Insert(at, moving);
        if (place == Place.Inside && target is not null) Change(target.Id, c => c with { Collapsed = false });
        return true;
    }

    /// <summary>Folds or unfolds a note's sub-notes in the contents.</summary>
    public void SetCollapsed(string id, bool collapsed) => Change(id, c => c with { Collapsed = collapsed });

    void Change(string id, Func<Conversation, Conversation> change)
    {
        var i = Items.FindIndex(c => c.Id == id);
        if (i >= 0) Items[i] = change(Items[i]);
    }

    /// <summary>Records that the conversation was saved. <c>Blank</c> is true when nothing has been written or answered in it.</summary>
    public void Touch(string id, DateTimeOffset now, bool blank) => Change(id, c => c with { Updated = now, Blank = blank });

    /// <summary>Gives the conversation a title from the first thing Claude heard. Later exchanges never change it.</summary>
    public void SetAutoTitle(string id, string heard)
    {
        var title = TitleFrom(heard);
        if (title.Length > 0) Change(id, c => c.AutoTitle.Length > 0 ? c : c with { AutoTitle = title });
    }

    /// <summary>Sets the model the conversation is answered by.</summary>
    public void SetModel(string id, string model) => Change(id, c => c with { Model = ModelChoice.Resolve(model) });

    /// <summary>An empty name goes back to the automatic title.</summary>
    public void Rename(string id, string name) => Change(id, c => c with { CustomTitle = Collapse(name) });

    /// <summary>Deletes a note and everything under it; <paramref name="removed"/> lists them all, for their pages to go too.</summary>
    /// <returns>The conversation to open afterwards (the newest remaining, or null when none are left or another one stays open).</returns>
    public string? Delete(string id, out List<string> removed)
    {
        removed = Subtree(id).Select(c => c.Id).ToList();
        var gone = removed.ToHashSet();
        Items.RemoveAll(c => gone.Contains(c.Id));
        if (CurrentId is not null && gone.Contains(CurrentId)) CurrentId = NextToOpen();
        return CurrentId;
    }

    public string? Delete(string id) => Delete(id, out _);

    /// <summary>Moves a conversation to the archive, or back to the main list. It keeps its place in time.</summary>
    public void SetArchived(string id, bool archived) => Change(id, c => c with { Archived = archived });

    /// <returns>
    /// What to open after archiving the open conversation: the newest left in the main list, or null when it is empty (a new one
    /// should be started then).
    /// </returns>
    public string? NextAfterArchiving(string id)
    {
        var going = Subtree(id).Select(c => c.Id).ToHashSet();
        return Active().FirstOrDefault(c => !going.Contains(c.Id))?.Id;
    }

    /// <summary>
    /// Drops conversations nothing was written in, except the one being kept. A blank note that was named, or that holds other
    /// notes, stays: it is a heading. Returns their ids.
    /// </summary>
    public List<string> RemoveBlank(string? keepId)
    {
        var blank = Items.Where(c => c.Blank && c.Id != keepId && c.CustomTitle.Length == 0 && !Children(c.Id).Any()).Select(c => c.Id).ToList();
        Items.RemoveAll(c => blank.Contains(c.Id));
        return blank;
    }

    static string Collapse(string text) => Regex.Replace(text ?? "", @"\s+", " ").Trim();

    /// <summary>
    /// The one-line transcription, made into a short title. Drawings are described in [brackets]: those are kept only when they
    /// are all there is.
    /// </summary>
    public static string TitleFrom(string heard)
    {
        var text = Collapse(Regex.Replace(heard ?? "", @"\[[^\]]*\]", " "));
        if (text.Length == 0) text = Collapse((heard ?? "").Replace("[", " ").Replace("]", " "));
        if (text.Length <= MaxTitle) return text;
        var cut = text.LastIndexOf(' ', MaxTitle);
        return text[..(cut > MaxTitle / 2 ? cut : MaxTitle)].TrimEnd(',', ';', ':', '.', '-') + "…";
    }

    /// <summary>"14:05" for today, "3 Nov" for earlier days.</summary>
    public static string When(DateTimeOffset updated, DateTimeOffset now)
    {
        var local = updated.ToLocalTime();
        return local.Date == now.ToLocalTime().Date ? local.ToString("t") : local.ToString("d MMM");
    }
}
