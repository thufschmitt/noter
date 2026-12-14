using System;
using System.Linq;
using Longhand.Services;

int failures = 0;
void Check(string name, bool ok) { Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}"); if (!ok) failures++; }

var p = ReplyParser.Parse("HEARD: what is 2+2\n---\n2 + 2 = 4.", finished: true);
Check("well-formed reply", p.Ready && p.Heard == "what is 2+2" && p.Body == "2 + 2 = 4.");

var partial = ReplyParser.Parse("HEARD: what is", finished: false);
Check("partial header is not shown yet", !partial.Ready);

var streaming = ReplyParser.Parse("HEARD: hi\n---\nHel", finished: false);
Check("body streams after separator", streaming.Ready && streaming.Body == "Hel");

var noFormat = ReplyParser.Parse("Just an answer.", finished: true);
Check("reply without format falls back to whole text", noFormat.Ready && noFormat.Body == "Just an answer.");

var md = ReplyParser.Clean("**Bold** and `code`\n* item");
Check("markdown stripped", md == "Bold and code\n– item");

// Which earlier replies are shown when new ink is written over them.
var replies = new[] { (Top: 160.0, Bottom: 280.0), (Top: 400.0, Bottom: 520.0), (Top: 640.0, Bottom: 760.0) };
Check("ink after the last reply shows no context", AnnotationContext.Find(800, 860, replies, 120) is null);
Check("ink between replies shows no context", AnnotationContext.Find(540, 600, replies, 120) is null);
var over = AnnotationContext.Find(430, 470, replies, 120);
Check("ink over a reply shows it and what it answered", over is { } o1 && o1.Replies.SequenceEqual(new[] { 1 }) && o1.From == 280 && o1.To == 520);
var first = AnnotationContext.Find(200, 220, replies, 120);
Check("the first reply answers what is above it on the page", first is { } o2 && o2.From == 120 && o2.To == 280);
var both = AnnotationContext.Find(250, 700, replies, 120);
Check("ink spanning replies shows all of them", both is { } o3 && o3.Replies.SequenceEqual(new[] { 0, 1, 2 }) && o3.From == 120 && o3.To == 760);

// Resizing a rendered reply to the size it should have, whatever size the renderer produced.
byte[] Px(int w, int h, Func<int, int, byte> alpha) { var b = new byte[w * h * 4]; for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) b[(y * w + x) * 4 + 3] = alpha(x, y); return b; }
var solid = Px(4, 4, (x, y) => 200);
Check("same size keeps the coverage", AlphaMask.Resize(solid, 4, 4, 4, 4).All(a => a == 200));
Check("a bitmap twice too large comes back to the right size", AlphaMask.Resize(solid, 4, 4, 2, 2).Length == 4 && AlphaMask.Resize(solid, 4, 4, 2, 2).All(a => a == 200));
var leftHalf = Px(4, 2, (x, y) => (byte)(x < 2 ? 255 : 0));
var halved = AlphaMask.Resize(leftHalf, 4, 2, 2, 1);
Check("shrinking keeps what is where", halved[0] == 255 && halved[1] == 0);
var smaller = AlphaMask.Resize(leftHalf, 4, 2, 8, 4);
Check("enlarging keeps what is where", smaller[0] == 255 && smaller[7] == 0 && smaller[3] == 255 && smaller[4] == 0);
Check("a blend is averaged", AlphaMask.Resize(Px(2, 1, (x, y) => (byte)(x == 0 ? 100 : 200)), 2, 1, 1, 1)[0] == 150);

Check("the default model is the first offered", ModelChoice.Default == "gpt-6.1-sol");
Check("a model no longer offered (a Claude one, saved before) falls back to the default", ModelChoice.Resolve("claude-haiku-5-5") == ModelChoice.Default && ModelChoice.Resolve(null) == ModelChoice.Default);
Check("a listed model is kept", ModelChoice.Resolve("gpt-6.1-terra") == "gpt-6.1-terra");

// Conversations: the list, titles, renaming, deleting and cleaning up blanks.
var t0 = new DateTimeOffset(2026, 11, 10, 9, 0, 0, TimeSpan.Zero);
var index = new ConversationIndex();
var oldest = index.Create(t0);
var blankOne = index.Create(t0.AddMinutes(5));
Check("a new conversation is open and blank", index.CurrentId == blankOne.Id && blankOne.Blank && blankOne.Title == "New page");
index.Touch(oldest.Id, t0.AddMinutes(10), blank: false);
Check("the list is newest oldest", index.Newest().First().Id == oldest.Id);

index.SetAutoTitle(oldest.Id, "Make a list 1-5 in separate lines");
index.SetAutoTitle(oldest.Id, "Something said later");
Check("the title comes from the oldest exchange only", index.Find(oldest.Id)!.Title == "Make a list 1-5 in separate lines");
index.Rename(oldest.Id, "  Shopping   list ");
Check("a given name wins and is tidied", index.Find(oldest.Id)!.Title == "Shopping list");
index.SetAutoTitle(oldest.Id, "Ignored");
Check("a given name is never overwritten", index.Find(oldest.Id)!.Title == "Shopping list");
index.Rename(oldest.Id, "");
Check("an empty name goes back to the automatic title", index.Find(oldest.Id)!.Title == "Make a list 1-5 in separate lines");

Check("a drawing is not a title", ConversationIndex.TitleFrom("[a sketch of a house] what is this") == "what is this");
Check("only a drawing is kept as the title", ConversationIndex.TitleFrom("[a sketch of a house]") == "a sketch of a house");
var longTitle = ConversationIndex.TitleFrom("Please write me a very long and rambling question about the weather in Paris tomorrow");
Check("long titles are cut at a word", longTitle.Length <= ConversationIndex.MaxTitle + 1 && longTitle.EndsWith("…") && !longTitle.Contains("tomorrow"));
Check("nothing heard gives no title", ConversationIndex.TitleFrom("   ") == "");

var removed = index.RemoveBlank(keepId: null);
Check("blank conversations are removed", removed.SequenceEqual(new[] { blankOne.Id }) && index.Items.Count == 1);
var newest = index.Create(t0.AddHours(1));
Check("the blank one being used is kept", index.RemoveBlank(keepId: newest.Id).Count == 0);

index.Touch(newest.Id, t0.AddHours(2), blank: false);
Check("deleting another conversation keeps the open one", index.Delete(oldest.Id) == newest.Id && index.CurrentId == newest.Id);
Check("deleting the open one opens the newest left", index.Delete(newest.Id) is null && index.Items.Count == 0);

var shelf = new ConversationIndex();
var olderChat = shelf.Create(t0);
var newerChat = shelf.Create(t0.AddHours(1));
shelf.Touch(olderChat.Id, t0, blank: false);
shelf.Touch(newerChat.Id, t0.AddHours(1), blank: false);
Check("after archiving the open one, the newest other one in the main list opens", shelf.NextAfterArchiving(newerChat.Id) == olderChat.Id && shelf.NextAfterArchiving(olderChat.Id) == newerChat.Id);
shelf.SetArchived(newerChat.Id, true);
Check("an archived conversation is kept, but listed apart", shelf.Items.Count == 2 && shelf.Active().Select(c => c.Id).SequenceEqual(new[] { olderChat.Id }) && shelf.Archived().Select(c => c.Id).SequenceEqual(new[] { newerChat.Id }));
Check("archiving the only one left in the main list leaves nothing to open there", shelf.NextAfterArchiving(olderChat.Id) is null);
Check("being archived survives saving and loading", ConversationIndex.Parse(shelf.ToJson()).Find(newerChat.Id)!.Archived);
Check("a list saved before archiving existed loads with nothing archived", ConversationIndex.Parse("""{"Items":[{"Id":"a","AutoTitle":"A","CustomTitle":"","Updated":"2026-11-10T09:00:00+00:00","Blank":false}],"CurrentId":"a"}""").Archived().Count() == 0);
shelf.CurrentId = olderChat.Id;
Check("deleting the open one prefers the main list, then the archive", shelf.Delete(olderChat.Id) == newerChat.Id);
shelf.SetArchived(newerChat.Id, false);
Check("an archived conversation can come back", shelf.Active().Count() == 1 && !shelf.Archived().Any());
var archivedOnly = ConversationIndex.Parse("""{"Items":[{"Id":"a","AutoTitle":"A","CustomTitle":"","Updated":"2026-11-10T09:00:00+00:00","Blank":false,"Archived":true},{"Id":"b","AutoTitle":"B","CustomTitle":"","Updated":"2026-11-09T09:00:00+00:00","Blank":false}],"CurrentId":"gone"}""");
Check("a dangling open conversation falls back to the main list before the archive", archivedOnly.CurrentId == "b");

var saved = new ConversationIndex();
var kept = saved.Create(t0);
saved.Rename(kept.Id, "Kept");
var restored = ConversationIndex.Parse(saved.ToJson());
Check("the list survives saving and loading", restored.Items.Count == 1 && restored.Find(kept.Id)!.Title == "Kept" && restored.CurrentId == kept.Id);
Check("a damaged file gives an empty list", ConversationIndex.Parse("{ not json").Items.Count == 0 && ConversationIndex.Parse(null).CurrentId is null);
var dangling = ConversationIndex.Parse($$"""{"Items":[{"Id":"a","AutoTitle":"A","CustomTitle":"","Updated":"2026-11-10T09:00:00+00:00","Blank":false}],"CurrentId":"gone"}""");
Check("an open conversation that no longer exists falls back to the newest", dangling.CurrentId == "a");

// Notes inside notes: the contents, moving, folding, and what archiving and deleting take with them.
var tree = new ConversationIndex();
var work = tree.Create(t0); tree.Rename(work.Id, "Work");
var garden = tree.Create(t0); tree.Rename(garden.Id, "Garden");
var plan = tree.Create(t0, parentId: work.Id);
var hiring = tree.Create(t0, parentId: plan.Id);
var roadmap = tree.Create(t0, parentId: plan.Id);
var oneOnOne = tree.Create(t0, parentId: work.Id);
string Shape(ConversationIndex ix, bool archived = false) => string.Join(" ", ix.Outline(archived).Select(r => r.Depth + (r.Note.CustomTitle.Length > 0 ? r.Note.CustomTitle : r.Note.Id[..4])));
Check("the contents nest sub-notes under their note, in order", tree.Outline(false).Select(r => (r.Note.Id, r.Depth)).SequenceEqual(new[] { (work.Id, 0), (plan.Id, 1), (hiring.Id, 2), (roadmap.Id, 2), (oneOnOne.Id, 1), (garden.Id, 0) }));
Check("the path goes from the top down to the note", tree.Path(hiring.Id).Select(c => c.Id).SequenceEqual(new[] { work.Id, plan.Id, hiring.Id }));
var sibling = tree.Create(t0, afterId: hiring.Id);
Check("a new page after another is its next sibling", tree.Children(plan.Id).Select(c => c.Id).SequenceEqual(new[] { hiring.Id, sibling.Id, roadmap.Id }) && tree.CurrentId == sibling.Id);
tree.Delete(sibling.Id);
Check("a note can't move inside itself or below itself", !tree.Move(work.Id, hiring.Id, ConversationIndex.Place.Inside) && !tree.Move(work.Id, work.Id, ConversationIndex.Place.Before));
Check("moving before a note makes it that note's sibling", tree.Move(roadmap.Id, hiring.Id, ConversationIndex.Place.Before) && tree.Children(plan.Id).Select(c => c.Id).SequenceEqual(new[] { roadmap.Id, hiring.Id }));
Check("moving after a note goes after its sub-notes", tree.Move(garden.Id, plan.Id, ConversationIndex.Place.After) && tree.Children(work.Id).Select(c => c.Id).SequenceEqual(new[] { plan.Id, garden.Id, oneOnOne.Id }));
Check("moving inside makes it the last sub-note, sub-notes and all", tree.Move(plan.Id, garden.Id, ConversationIndex.Place.Inside) && tree.Path(hiring.Id).Select(c => c.Id).SequenceEqual(new[] { work.Id, garden.Id, plan.Id, hiring.Id }));
Check("moving to no target goes to the end of the top level", tree.Move(garden.Id, null, ConversationIndex.Place.Inside) && tree.Children(null).Last().Id == garden.Id && tree.Find(garden.Id)!.ParentId is null);
tree.SetCollapsed(garden.Id, true);
Check("a folded note hides its sub-notes in the contents", !tree.Outline(false).Any(r => r.Note.Id == plan.Id) && tree.Outline(false, all: true).Any(r => r.Note.Id == plan.Id));
tree.Create(t0, parentId: garden.Id);
Check("a new sub-note unfolds its note", !tree.Find(garden.Id)!.Collapsed);
tree.Delete(tree.CurrentId!);
Check("nesting and folding survive saving and loading", Shape(ConversationIndex.Parse(tree.ToJson())) == Shape(tree));
foreach (var c in tree.Items.ToList()) tree.Touch(c.Id, t0, blank: false);
var blankHeading = tree.Create(t0, parentId: null);
var blankChild = tree.Create(t0, parentId: blankHeading.Id);
tree.Touch(blankChild.Id, t0, blank: false);
var renamedBlank = tree.Create(t0); tree.Rename(renamedBlank.Id, "Ideas");
Check("a blank note that holds others, or was named, is not cleaned up", tree.RemoveBlank(keepId: null).Count == 0 && tree.Find(blankHeading.Id) is not null && tree.Find(renamedBlank.Id) is not null);
tree.CurrentId = hiring.Id;
Check("archiving a note above the open one moves on to a note outside it", tree.NextAfterArchiving(garden.Id) is { } nextOne && !tree.Subtree(garden.Id).Any(c => c.Id == nextOne));
tree.SetArchived(garden.Id, true);
Check("a note's sub-notes are archived with it", tree.IsArchived(tree.Find(hiring.Id)!) && !tree.Active().Any(c => c.Id == hiring.Id) && tree.Outline(archived: true).First().Note.Id == garden.Id && tree.Outline(archived: true).Any(r => r.Note.Id == hiring.Id && r.Depth == 2));
tree.SetArchived(garden.Id, false);
tree.Delete(garden.Id, out var deletedTree);
Check("deleting a note deletes what is under it", deletedTree.Count == 4 && tree.Find(hiring.Id) is null && tree.CurrentId is not null && tree.Find(tree.CurrentId) is not null);
var loop = ConversationIndex.Parse("""{"Items":[{"Id":"a","AutoTitle":"A","CustomTitle":"","Updated":"2026-11-10T09:00:00+00:00","Blank":false,"ParentId":"b"},{"Id":"b","AutoTitle":"B","CustomTitle":"","Updated":"2026-11-10T09:00:00+00:00","Blank":false,"ParentId":"a"},{"Id":"c","AutoTitle":"C","CustomTitle":"","Updated":"2026-11-10T09:00:00+00:00","Blank":false,"ParentId":"gone"}],"CurrentId":"a"}""");
Check("a damaged tree (a loop, a missing parent) still shows every note", loop.Outline(false).Count == 3);


// MCP sign-in against a small in-process fake of an OAuth-protected server.
await using (var fake = new FakeOAuthServer())
{
    var oauth = new McpOAuth();
    var request = await oauth.BeginAsync(fake.BaseUrl + "/mcp", McpOAuth.RedirectUri, default);
    var q = McpOAuth.ParseQuery(request.AuthorizeUrl.Query);
    Check("sign-in url built from discovery", request.AuthorizeUrl.AbsolutePath == "/authorize" && q["client_id"] == "cid-1" && q["code_challenge_method"] == "S256" && q["redirect_uri"] == McpOAuth.RedirectUri && q["resource"] == fake.BaseUrl + "/mcp");
    Check("scopes asked for, with offline access", q["scope"] == "read write offline_access");
    Check("client registered as a public client with the https redirect", fake.RegisteredRedirect == McpOAuth.RedirectUri && fake.RegisteredAuthMethod == "none");

    var session = await oauth.FinishAsync(request, "?code=abc&state=" + Uri.EscapeDataString(request.State), default);
    Check("code traded for tokens", session.AccessToken == "access-1" && session.RefreshToken == "refresh-1" && !session.NeedsRefresh);
    Check("pkce verifier sent and matches the challenge", fake.LastVerifier == request.Verifier && q["code_challenge"] == fake.Challenge(request.Verifier));

    var refreshed = await oauth.RefreshAsync(session, default);
    Check("refresh gives a new access token and keeps the refresh token", refreshed.AccessToken == "access-2" && refreshed.RefreshToken == "refresh-1");

    var failed = false;
    try { await oauth.FinishAsync(request, "?code=abc&state=wrong", default); } catch (InvalidOperationException) { failed = true; }
    Check("mismatched state is rejected", failed);
    failed = false;
    try { await oauth.FinishAsync(request, "?error=access_denied&error_description=No", default); } catch (InvalidOperationException ex) { failed = ex.Message == "No"; }
    Check("denied sign-in reports why", failed);
}

// Optional: set LONGHAND_MCP_URL to a real MCP server to run discovery and registration against it (this registers a client with it).
if (Environment.GetEnvironmentVariable("LONGHAND_MCP_URL") is { Length: > 0 } mcpUrl)
{
    var real = await new McpOAuth().BeginAsync(mcpUrl, McpOAuth.RedirectUri, default);
    Console.WriteLine($"sign-in page: {real.AuthorizeUrl.GetLeftPart(UriPartial.Path)} (client {real.ClientId}, token endpoint {real.TokenEndpoint})");
    Console.WriteLine("  scope: " + (McpOAuth.ParseQuery(real.AuthorizeUrl.Query).TryGetValue("scope", out var scope) ? scope : "(none)"));
}


await AgentChecks.RunAsync(Check);
await AgentChecks.ClipboardAsync(Check);
await RegistryChecks.RunAsync(Check);
await SymbolChecks.RunAsync(Check);
await CodexChecks.RunAsync(Check);
await MistralChecks.RunAsync(Check);
await ModelChecks.RunAsync(Check);
await CalendarWriteChecks.RunAsync(Check);
await StarChecks.RunAsync(Check);
await McpChecks.RunAsync(Check);
await PageChecks.RunAsync(Check);
await EditChecks.RunAsync(Check);
NativeChecks.Run(Check);
await EraseChecks.RunAsync(Check);
await BookChecks.RunAsync(Check);
await GoogleChecks.RunAsync(Check);
await DayChecks.RunAsync(Check);
HandwritingChecks.Run(Check);
ScoreChecks.Run(Check);

// ----- pens -----
Check("no pen is the model's blue", !Pens.PenColors.Contains("blue") && !Pens.HighlighterColors.Contains("blue"));
Check("a pen colour follows the theme", Pens.Value("red", false, dark: false) == Layout.Palette["red"].Light && Pens.Value("red", false, dark: true) == Layout.Palette["red"].Dark);
Check("plain ink is the page's ink", Pens.Value(Pens.Ink, false, false) == "#22262C" && Pens.Value(Pens.Ink, false, true) == "#E6E8EC");
Check("a colour is found from its value in either theme", Pens.NameOf(0xFF, 0x8A, 0x80, false) == "red" && Pens.NameOf(0xC6, 0x28, 0x28, false) == "red" && Pens.NameOf(0xFF, 0xE1, 0x4D, true) == "yellow");
Check("ink of any other colour (pasted from another app) is plain ink", Pens.NameOf(0x12, 0x34, 0x56, false) == Pens.Ink && Pens.NameOf(0x12, 0x34, 0x56, true) == "yellow");
Check("the model sees new plain ink in black and earlier in grey", Pens.SnapshotValue(null, false, false) == "#000000" && Pens.SnapshotValue(Pens.Ink, false, true) == "#8C9098");
Check("and a coloured pen in its colour, faded when it is earlier", Pens.SnapshotValue("green", false, false) == "#2E7D32" && Pens.SnapshotValue("green", false, true) == "#97BE99");
var pens = PenSlot.Parse(PenSlot.Format(new[] { new PenSlot("green", "bold", false), new PenSlot(Pens.Ink, "fine", false), new PenSlot("orange", "marker", false), new PenSlot("pink", "regular", true) }));
Check("the tray's pens are saved and read back", pens[0] == new PenSlot("green", "bold", false) && pens[2].Width == 5.5 && pens[3] is { Highlighter: true, Color: "pink", Width: Pens.HighlighterWidth });
Check("a damaged or old save gives the default pens", PenSlot.Parse(null).SequenceEqual(PenSlot.Defaults) && PenSlot.Parse("blue/huge,,hl:red").SequenceEqual(PenSlot.Defaults));

Console.WriteLine(failures == 0 ? "All checks passed." : $"{failures} check(s) failed.");
return failures == 0 ? 0 : 1;
