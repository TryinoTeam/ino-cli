using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Ino.Cli;

/// <summary>
/// `ino campaigns promote &lt;code&gt; --to &lt;profile&gt;`: one campaign of this firm as a draft in another (test → live), with everything the editor
/// holds. The draft never runs by itself: it is submitted, approved and started in the target firm. It goes through the engine's own editor there
/// (campaigns.create-blank, then campaigns.save), so the engine checks every value and the person's role.
/// </summary>
public static class CampaignPromote
{
    static readonly string[] Sections = ["basics", "schedules", "audience", "actions"];

    public static async Task<(JsonObject Json, string Text)> RunAsync(CliContext ctx, (string Name, InoLogin.Target At) from, (string Name, InoLogin.Target At) to, string code,
        bool quiet, CancellationToken ct)
    {
        code = code.Trim();
        if (from.At.Issuer == to.At.Issuer && from.At.Tenant == to.At.Tenant)
            throw new CliException(ExitCodes.Usage, "SAME_FIRM", "Both profiles are the same firm. `ino console run campaigns.copy` copies a campaign inside a firm.");
        var source = await FindAsync(ctx, from, code, ct) ?? throw new CliException(ExitCodes.NotFound, "NOT_FOUND", $"{from.At.Tenant} has no campaign {Safe(code)}. `ino campaigns list` shows them.");
        var campaign = await EditorAsync(ctx, from, Text(source["id"]), ct);

        // The same campaign to the same firm is the same draft, so a run that stopped half way goes on instead of making a second one.
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"ino campaign promote\n{from.At.Tenant}\n{Text(source["id"])}\n{to.At.Tenant}"))[..16]).ToString("D");
        if (await FindAsync(ctx, to, code, ct) is { } there)
        {
            var half = Text(there["id"]) == id && Text(there["status"]) == "TEMPLATE" && (await EditorAsync(ctx, to, id, ct))["actions"] is JsonArray { Count: 0 };
            if (!half) throw new CliException(ExitCodes.Business, "ALREADY_THERE", $"{to.At.Tenant} already has a campaign {Safe(code)}; nothing was changed.", "Change that one in Ino Console, or close it first.");
        }

        if (!quiet) ctx.Out.WriteLine($"{from.At.Tenant} → {to.At.Tenant}, as a draft:\n{Describe(campaign)}");
        await CallAsync(ctx, to, "campaigns.create-blank", new() { ["body"] = new JsonObject { ["name"] = campaign["name"]?.DeepClone(), ["code"] = code, ["draftId"] = id } }, change: true, ct);
        var blank = await EditorAsync(ctx, to, id, ct);
        try
        {
            await CallAsync(ctx, to, "campaigns.save", new()
            {
                ["params"] = new JsonObject { ["id"] = id },
                ["body"] = new JsonObject { ["contentVersion"] = blank["contentVersion"]?.DeepClone(), ["sections"] = new JsonArray([.. Sections.Select(s => (JsonNode)s)]), ["campaign"] = campaign.DeepClone() },
            }, change: true, ct);
        }
        catch (CliException e) when (e.Code != "UNCERTAIN")
        {
            // A segment, a voucher batch or a webhook the target does not have: the engine names it; the draft is there, still empty.
            throw new CliException(e.ExitCode, e.Code, $"{e.Message} The draft in {to.At.Tenant} is still empty. Put this right there and run the same command again; it goes on with that draft.", e.Hint);
        }

        // Read back: what the target firm now holds, and which of the campaign's codes it does not know.
        var written = await EditorAsync(ctx, to, id, ct);
        var differs = Content(campaign).Where(p => !JsonNode.DeepEquals(Normal(p.Value), Normal(written[p.Key]))).Select(p => p.Key).ToList();
        var known = (campaign["names"] as JsonObject ?? []).Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
        known.ExceptWith((written["names"] as JsonObject ?? []).Select(p => p.Key));
        foreach (var lane in new[] { "include", "exclude" })
            foreach (var s in (written["audience"]?[lane] as JsonArray ?? []).OfType<JsonObject>())
                if (s["memberCount"] is null) known.Add("segment:" + Text(s["code"]));
        var missing = known.Order(StringComparer.Ordinal).ToList();

        var json = new JsonObject
        {
            ["code"] = code, ["id"] = id, ["from"] = from.At.Tenant, ["to"] = to.At.Tenant, ["status"] = written["status"]?.DeepClone(), ["contentVersion"] = written["contentVersion"]?.DeepClone(),
            ["differs"] = new JsonArray([.. differs.Select(d => (JsonNode)d)]), ["notInTarget"] = new JsonArray([.. missing.Select(m => (JsonNode)m)]),
        };
        var sb = new StringBuilder($"{Safe(code)}: a draft in {to.At.Tenant} now; it does not run yet.");
        if (differs.Count > 0) sb.Append($"\n! Look at these in Ino Console, they were stored differently: {string.Join(", ", differs)}.");
        if (missing.Count > 0) sb.Append($"\n! {to.At.Tenant} does not have these, or has not counted them yet: {string.Join(", ", missing.Select(Safe))}. Set them up there before you submit it.");
        sb.Append($"\nNext: ino campaigns submit {Safe(code)} --version {Safe(written["contentVersion"]?.ToString())} -p {Safe(to.Name)}; a Campaign Approver approves it, then ino campaigns start {Safe(code)} -p {Safe(to.Name)}");
        return (json, sb.ToString());
    }

    /// <summary>What is compared after the save: the content, not who approved it, when, or how often it was used.</summary>
    static IEnumerable<KeyValuePair<string, JsonNode?>> Content(JsonObject c) => new[]
    {
        "name", "description", "type", "channels", "start", "end", "timeZone", "priority", "stackable", "exclusivityGroup", "returnBehavior", "maxPerCustomer", "maxTotal", "budgetLimit",
        "showOnStorefront", "publicTitle", "publicDescription", "publicLinkUrl", "controlPercent", "schedules", "audience", "actions",
    }.Select(k => KeyValuePair.Create(k, c[k]));

    /// <summary>Segment names and counts, and a voucher batch's name, belong to each firm: left out. 500 and 500.0000 are the same number.</summary>
    static JsonNode? Normal(JsonNode? n) => n switch
    {
        JsonArray a => new JsonArray([.. a.Select(Normal)]),
        JsonObject o when o.ContainsKey("memberCount") => JsonValue.Create(Text(o["code"])),
        JsonObject o => new JsonObject(o.Where(p => p.Key != "voucherBatchName").Select(p => KeyValuePair.Create(p.Key, Normal(p.Value)))),
        JsonValue v when v.GetValueKind() == JsonValueKind.Number && decimal.TryParse(v.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)
            => JsonValue.Create(d.ToString("0.############", System.Globalization.CultureInfo.InvariantCulture)),
        _ => n?.DeepClone(),
    };

    static string Describe(JsonObject c)
    {
        var sb = new StringBuilder($"  {Safe(c["name"])}\n");
        void Line(string label, string value) { if (value.Length > 0) sb.Append($"  {label,-11} {value}\n"); }
        string Or(JsonNode? n, string none) => Text(n) is { Length: > 0 } s ? Safe(s.Replace('T', ' ')) : none;
        Line("dates", $"{Or(c["start"], "from its start")} to {Or(c["end"], "no end")} ({Safe(c["timeZone"])})");
        Line("channels", string.Join(", ", (c["channels"] as JsonArray ?? []).Select(x => Safe(x))));
        foreach (var s in (c["schedules"] as JsonArray ?? []).OfType<JsonObject>())
            Line(Text(s["mode"]) == "EXCLUDE" ? "not on" : "days", string.Join(", ", (s["days"] as JsonArray ?? []).Select(x => Safe(x))) + (s["allDay"]?.GetValueKind() == JsonValueKind.False ? $" {Clock(s["startMinute"])}-{Clock(s["endMinute"])}" : " all day"));
        foreach (var a in (c["actions"] as JsonArray ?? []).OfType<JsonObject>())
            Line("gives", string.Join(", ", (a["rewards"] as JsonArray ?? []).OfType<JsonObject>().Select(r => $"{Safe(r["rewardType"])} {Safe(r["value"])}".TrimEnd())));
        return sb.ToString().TrimEnd('\n');
    }

    static string Clock(JsonNode? minutes) => minutes is JsonValue v && v.TryGetValue<int>(out var m) ? $"{m / 60:00}:{m % 60:00}" : "";

    static async Task<JsonObject?> FindAsync(CliContext ctx, (string Name, InoLogin.Target At) firm, string code, CancellationToken ct)
    {
        var list = await CallAsync(ctx, firm, "campaigns.list", [], change: false, ct);
        return (list?["campaigns"] as JsonArray ?? throw new CliException(ExitCodes.Business, "NO_DATA", "Ino returned no campaign list.")).OfType<JsonObject>()
            .FirstOrDefault(c => string.Equals(Text(c["code"]), code, StringComparison.Ordinal));
    }

    static async Task<JsonObject> EditorAsync(CliContext ctx, (string Name, InoLogin.Target At) firm, string id, CancellationToken ct) =>
        (await CallAsync(ctx, firm, "campaigns.editor", new() { ["params"] = new JsonObject { ["id"] = id } }, change: false, ct))?["campaign"] as JsonObject
        ?? throw new CliException(ExitCodes.Business, "NO_DATA", "Ino returned no campaign content.");

    static async Task<JsonNode?> CallAsync(CliContext ctx, (string Name, InoLogin.Target At) firm, string operation, JsonObject envelope, bool change, CancellationToken ct)
    {
        try
        {
            var (_, _, bytes) = await InoLogin.ConsoleAsync(ctx, firm.Name, firm.At, HttpMethod.Post, "/" + operation, envelope, change ? Guid.NewGuid().ToString("D") : null, change, ct);
            return bytes.Length == 0 ? null : JsonNode.Parse(bytes);
        }
        catch (Exception e) when (change && (e is HttpRequestException || e is TaskCanceledException && !ct.IsCancellationRequested))
        { throw new CliException(ExitCodes.Network, "UNCERTAIN", "Ino did not confirm. Run the same command again: it goes on with the same draft."); }
    }

    static string Text(JsonNode? n) => ConsoleOps.Text(n);
    static string Safe(JsonNode? n) => Commands.Safe(n);
    static string Safe(string? s) => Commands.Safe(JsonValue.Create(s ?? ""));
}
