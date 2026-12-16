using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Ino.Cli;

/// <summary>
/// MCP/CLI P1.3 (docs/MCP_CLI_P1_LOG.md, design v2): the difference between a setup folder and a firm, written nowhere. Rules: a section without a
/// file, or not exported on either side, is not managed (nothing is ever removed for it); a key missing from the folder is not managed (never null);
/// folder values are read by the target column's type; fields that differ by environment are listed apart and never counted as changes.
/// </summary>
public static class SetupPlan
{
    public const int MaxBytes = 1024 * 1024, MaxDepth = 16;

    /// <summary>Program fields that differ between environments by nature (shown apart; `programstatus` is never applied).</summary>
    public static readonly IReadOnlySet<string> EnvironmentFields = new HashSet<string>(StringComparer.Ordinal) { "programstatus", "programurl", "programtermsurl", "walletlogourl", "smsfromnumber" };

    static readonly IReadOnlyDictionary<string, string> ChannelTypes = new Dictionary<string, string> { ["backdateDays"] = "Integer", ["walletPercent"] = "Decimal", ["walletCap"] = "Decimal" };

    public sealed record Change(string Section, string Key, string? Field, string Action, string? From, string? To);

    public sealed class Result
    {
        public string Source = "", Target = "";
        public readonly List<Change> Changes = [], ByEnvironment = [];
        public readonly List<string> Warnings = [];
        /// <summary>E2E TR finding 9: what `ino apply` would refuse (an option the firm does not have, a field the expiry mode does not use).</summary>
        public readonly List<string> Problems = [];
        public readonly SortedDictionary<string, string> Sections = new(StringComparer.Ordinal);
        /// <summary>P1.4b: the rows the plan matched, for `ino apply` (tier code / benefit key → folder row and firm row).</summary>
        internal readonly Dictionary<string, (Dictionary<string, object?> Folder, JsonObject Firm)> Matched = new(StringComparer.Ordinal);
        /// <summary>P1.4b-2: the folder row of a tier or benefit to add or reactivate, and the firm's id of a benefit to remove or reactivate.</summary>
        internal readonly Dictionary<string, Dictionary<string, object?>> FolderRows = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, string> FirmIds = new(StringComparer.Ordinal);
        /// <summary>The folder was written from this firm: benefit ids in it are this firm's rows.</summary>
        internal bool SameFirm;
        /// <summary>P1.4c: a webhook plan label → its channel and URL hash.</summary>
        internal readonly Dictionary<string, (string Channel, string Hash)> WebhookKeys = new(StringComparer.Ordinal);
    }

    // ------------------------------------------------------------------ safe YAML: limits checked on parser events, before any tree; no recursion

    /// <summary>A YAML scalar as written: its text and whether it was a plain (unquoted) scalar.</summary>
    public sealed record Scalar(string Text, bool Plain);

    /// <summary>Reads a setup file: one document of mappings, sequences and scalars; no anchors or aliases, only standard tags, bounded depth and size.</summary>
    public static object? Load(string path)
    {
        try { return LoadCore(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw Bad(path, $"could not be read: {Printable(e.Message)}"); }
    }

    static object? LoadCore(string path)
    {
        // A regular file, read through a cap (the length on disk is not trusted: a FIFO or a growing file).
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0) throw Bad(path, "is not a regular file");
        var buffer = new byte[MaxBytes + 1];
        int read = 0;
        using (var file = File.OpenRead(path))
            for (int n; read < buffer.Length && (n = file.Read(buffer, read, buffer.Length - read)) > 0;) read += n;
        if (read > MaxBytes) throw Bad(path, $"is larger than {MaxBytes / 1024} KB");
        using var reader = new StreamReader(new MemoryStream(buffer, 0, read), new System.Text.UTF8Encoding(false));
        var parser = new Parser(reader);
        var stack = new Stack<(object Node, string? PendingKey)>();
        object? root = null;
        var documents = 0;
        try
        {
            while (parser.MoveNext())
            {
                var e = parser.Current!;
                switch (e)
                {
                    case StreamStart or StreamEnd or DocumentEnd: continue;
                    case DocumentStart: if (++documents > 1) throw Bad(path, "has more than one document"); continue;
                    case AnchorAlias: throw Bad(path, "uses an alias (*name); write values out instead");
                }
                if (e is NodeEvent n)
                {
                    if (!n.Anchor.IsEmpty) throw Bad(path, "uses an anchor (&name); write values out instead");
                    if (!n.Tag.IsEmpty && !StandardTag(n.Tag.Value)) throw Bad(path, $"uses the tag {Printable(n.Tag.Value)}, which is not allowed");
                }
                switch (e)
                {
                    case MappingStart or SequenceStart:
                        if (stack.Count >= MaxDepth) throw Bad(path, $"is nested deeper than {MaxDepth} levels");
                        object container = e is MappingStart ? new Dictionary<string, object?>(StringComparer.Ordinal) : new List<object?>();
                        Attach(container);
                        stack.Push((container, null));
                        break;
                    case MappingEnd or SequenceEnd:
                        var (done, _) = stack.Pop();
                        if (stack.Count == 0) root = done;
                        break;
                    case YamlDotNet.Core.Events.Scalar s:
                        var value = new Scalar(s.Value, s.Style == ScalarStyle.Plain && s.Tag.IsEmpty);   // a tag (`!!str 5`) is read like a quoted value
                        if (stack.Count == 0) { root = value; break; }
                        var (top, key) = stack.Peek();
                        if (top is Dictionary<string, object?> && key is null)
                        {
                            stack.Pop(); stack.Push((top, s.Value));       // a key
                        }
                        else Attach(value);
                        break;
                }
            }
        }
        catch (YamlException e) { throw Bad(path, $"is not valid YAML (line {e.Start.Line}): {Printable(e.Message)}"); }
        catch (ArgumentException e) { throw Bad(path, $"is not valid YAML: {Printable(e.Message)}"); }       // e.g. a verbatim tag that is not a URI
        return root;

        void Attach(object value)
        {
            if (stack.Count == 0) return;
            var (top, key) = stack.Pop();
            if (top is List<object?> list) list.Add(value);
            else if (top is Dictionary<string, object?> map)
            {
                if (key is null) throw Bad(path, "has a mapping or list used as a key");
                if (!map.TryAdd(key, value)) throw Bad(path, $"has the key '{Printable(key)}' twice");
                key = null;
            }
            stack.Push((top, key));
        }
    }

    static bool StandardTag(string tag) => tag is "tag:yaml.org,2002:str" or "tag:yaml.org,2002:int" or "tag:yaml.org,2002:float" or "tag:yaml.org,2002:bool"
        or "tag:yaml.org,2002:null" or "tag:yaml.org,2002:map" or "tag:yaml.org,2002:seq" or "!";

    static CliException Bad(string path, string what) => new(ExitCodes.Usage, "BAD_SETUP_FILE", $"{Path.GetFileName(path)} {what}.");

    static string Printable(string s) => new(s.Select(c => char.IsControl(c) ? '?' : c).ToArray());

    // ------------------------------------------------------------------ values: folder (by column type) and target (JSON) to one canonical form

    /// <summary>Canonical text of a value, or null for "empty". Throws for a folder value that does not fit its column's type.</summary>
    internal static string? FromFolder(object? v, string type, string where)
    {
        if (v is null) return null;
        if (v is List<object?> list)
            return type == "MultiPicklist" ? "[" + string.Join(",", list.Select(x => FromFolder(x, "Picklist", where))) + "]"
                : throw new CliException(ExitCodes.Usage, "BAD_VALUE", $"{where}: a list is not a {type}.");
        if (v is not Scalar s) throw new CliException(ExitCodes.Usage, "BAD_VALUE", $"{where}: a mapping is not a {type}.");
        if (s.Plain && s.Text is "" or "~" or "null" or "Null" or "NULL") return null;
        string Fail() => throw new CliException(ExitCodes.Usage, "BAD_VALUE", $"{where}: '{Printable(s.Text)}' is not a valid {type}.");
        return type switch
        {
            "String" or "Memo" or "DateTime" => s.Text.Length == 0 ? null : Text(s.Text),
            "Integer" => s.Plain && long.TryParse(s.Text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l) ? l.ToString(CultureInfo.InvariantCulture) : Fail(),
            "Decimal" or "Money" => s.Plain && decimal.TryParse(s.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? Number(d) : Fail(),
            "Boolean" => s.Plain && bool.TryParse(s.Text, out var b) ? (b ? "true" : "false") : Fail(),
            "Picklist" => s.Plain && int.TryParse(s.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? "#" + n : "o:" + s.Text,
            _ => Text(s.Text),
        };
    }

    internal static string? FromTarget(JsonNode? v, string type) => v switch
    {
        null => null,
        JsonArray a => "[" + string.Join(",", a.Select(x => FromTarget(x, "Picklist"))) + "]",
        JsonValue j => j.GetValueKind() switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Number when type == "Picklist" => "#" + j.ToJsonString(),
            JsonValueKind.Number => Number(decimal.Parse(j.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture)),
            JsonValueKind.String when type == "Picklist" => "o:" + j.GetValue<string>(),
            JsonValueKind.String => j.GetValue<string>() is { Length: > 0 } t ? Text(t) : null,
            _ => j.ToJsonString(),
        },
        _ => v.ToJsonString(),
    };

    static string Number(decimal d) => (d / 1.000000000000000000000000000000000m).ToString(CultureInfo.InvariantCulture);

    /// <summary>Text; a JSON object or array inside it (tier rules) compares by content, not by spacing.</summary>
    static string Text(string t)
    {
        var trimmed = t.TrimStart();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
            try { return "j:" + JsonNode.Parse(t)!.ToJsonString(); } catch (JsonException) { }
        return "s:" + t;
    }

    /// <summary>The value as a person reads it.</summary>
    /// <summary>
    /// Two long texts are cut around where they first differ, so the change is visible (E2E TR re-test note: two descriptions that differ only at
    /// the end looked the same).
    /// </summary>
    internal static (string From, string To) ShowPair(string? from, string? to)
    {
        static bool Long(string? c) => c is not null && c.StartsWith("s:", StringComparison.Ordinal) && c.Length - 2 > 80;
        if (!Long(from) && !Long(to) || from is null || to is null || !from.StartsWith("s:", StringComparison.Ordinal) || !to.StartsWith("s:", StringComparison.Ordinal))
            return (Show(from), Show(to));
        string a = from[2..], b = to[2..];
        var d = 0;
        while (d < a.Length && d < b.Length && a[d] == b[d]) d++;
        var start = Math.Max(0, d - 30);
        string Cut(string t) => Printable((start > 0 ? "…" : "") + (t.Length - start > 80 ? t[start..(start + 80)] + "…" : t[start..]));
        return (Cut(a), Cut(b));
    }

    internal static string Show(string? canonical) => canonical switch
    {
        null => "(empty)",
        _ when canonical.StartsWith("s:", StringComparison.Ordinal) || canonical.StartsWith("o:", StringComparison.Ordinal) || canonical.StartsWith("j:", StringComparison.Ordinal)
            => Printable(canonical[2..].Length > 80 ? canonical[2..80] + "…" : canonical[2..]),
        _ when canonical.StartsWith('#') => canonical[1..],
        _ => Printable(canonical),
    };

    // ------------------------------------------------------------------ apply (P1.4a): the plan's program changes as typed values

    /// <summary>A folder value as the engine takes it (export form): option names as text, numbers as numbers, empty as null.</summary>
    internal static JsonNode? FolderJson(object? v, string type, string where)
    {
        if (FromFolder(v, type, where) is null) return null;          // validates the value the same way the plan did
        var s = (Scalar)v!;
        return type switch
        {
            "Integer" => JsonValue.Create(long.Parse(s.Text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture)),
            "Decimal" or "Money" => JsonValue.Create(decimal.Parse(s.Text, NumberStyles.Float, CultureInfo.InvariantCulture)),
            "Boolean" => JsonValue.Create(bool.Parse(s.Text)),
            "Picklist" when s.Plain && int.TryParse(s.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) => JsonValue.Create(n),
            _ => JsonValue.Create(s.Text),
        };
    }

    /// <summary>What `ino apply` sends for the program: the changed fields it may write, the folder's values, the firm's values the plan saw.</summary>
    /// <param name="Values">Written first (a firm without a program gets it here).</param>
    /// <param name="Switches">The tier switches: written last, when the tiers they name exist.</param>
    public sealed record ProgramApply(JsonObject Values, JsonObject Expected, IReadOnlyList<string> Elsewhere, string PlanHash, JsonObject Switches, JsonObject SwitchesExpected)
    {
        /// <summary>Does it decide who is in which tier? Then a firm with members needs --allow-member-impact.</summary>
        public bool MovesMembers => Switches.ContainsKey("tiersenabled") || Switches.ContainsKey("tierentrymode");
    }

    static readonly string[] TierSwitches = ["tiersenabled", "tierentrymode", "tiergracedays"];

    /// <summary>Where a person changes what `ino apply` may not: the engine says it (older engines: Power Apps).</summary>
    public static string ManagedIn(JsonObject target) => target["managedIn"]?.ToString() is { Length: > 0 } where ? where : "Power Apps";

    public static ProgramApply? ProgramChanges(string dir, JsonObject target, Result plan)
    {
        var changes = plan.Changes.Where(c => c.Section == "program" && c.Field is not null).ToList();
        if (changes.Count == 0) return null;
        var applicable = (target["applicable"]?["program"] as JsonArray ?? []).Select(n => n?.ToString() ?? "").ToHashSet(StringComparer.Ordinal);
        var doc = Load(Path.Combine(dir, SetupFolder.Program)) as Dictionary<string, object?>;
        var folder = doc?.GetValueOrDefault("values") as Dictionary<string, object?> ?? [];
        var types = target["fieldTypes"]?["program"] as JsonObject ?? [];
        var now = target["program"]?["values"] as JsonObject;
        JsonObject values = [], expected = [], switches = [], switchesExpected = [];
        var elsewhere = new List<string>();
        foreach (var c in changes)
        {
            if (!applicable.Contains(c.Field!)) { elsewhere.Add(c.Field!); continue; }
            var type = types[c.Field!]?.ToString() ?? "String";
            var late = TierSwitches.Contains(c.Field!);
            (late ? switches : values)[c.Field!] = FolderJson(folder.GetValueOrDefault(c.Field!), type, $"program.{c.Field}");
            (late ? switchesExpected : expected)[c.Field!] = now?[c.Field!]?.DeepClone();
        }
        // The engine's expiry rules depend on the mode: the mode the plan saw goes along with any field it governs (review P1.4a K4).
        if (values.Select(kv => kv.Key).Any(k => k is "defaultpointvaliddays" or "expiryyearendmonths" or "expirynotifyenabled" or "expirynotifydays") && !expected.ContainsKey("expirymode"))
            expected["expirymode"] = now?["expirymode"]?.DeepClone();
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            string.Join("\n", changes.Select(c => $"{c.Field}|{c.From}|{c.To}")))))[..16];
        return new ProgramApply(values, expected, elsewhere, hash, switches, switchesExpected);
    }

    /// <summary>P1.4b: one change of an existing tier or benefit as `ino apply` sends it.</summary>
    public sealed record TierChange(string Kind, string Key, string Label, JsonObject Expected, JsonObject Values, string Op = "change");

    static readonly string[] TierCreate = ["tiercode", "name", "color", "description", "gracedays", "rank", "rule"];
    static readonly string[] BenefitCreate = ["name", "description", "benefittype", "value", "categories", "vouchertype", "voucherexpirydays", "grantfrequency", "intervaldays", "tier", "voucherBatch"];

    /// <summary>
    /// The plan's tier and benefit field changes `ino apply` may send (existing rows, allowed fields); anything else (adding, removing, reactivating,
    /// other fields) is listed for later or Power Apps.
    /// </summary>
    public static (List<TierChange> Changes, List<string> Elsewhere) TierChanges(JsonObject target, Result plan)
    {
        var tierFields = (target["applicable"]?["tier"] as JsonArray ?? []).Select(n => n?.ToString() ?? "").ToHashSet(StringComparer.Ordinal);
        var benefitFields = (target["applicable"]?["benefit"] as JsonArray ?? []).Select(n => n?.ToString() ?? "").ToHashSet(StringComparer.Ordinal);
        var types = target["fieldTypes"] as JsonObject ?? [];
        var ops = new Dictionary<string, TierChange>(StringComparer.Ordinal);
        var elsewhere = new List<string>();
        foreach (var c in plan.Changes.Where(c => c.Section is "tiers" or "benefits"))
        {
            var isTier = c.Section == "tiers";
            if (c.Field is null)
            {
                if (WholeRow(target, plan, c, types) is { } whole) ops[$"{c.Section}|{c.Key}"] = whole;
                else elsewhere.Add($"{c.Section} {c.Key}: {c.Action} (the firm's engine is too old for this; Power Apps)");
                continue;
            }
            if (!(isTier ? tierFields : benefitFields).Contains(c.Field)) { elsewhere.Add($"{c.Section} {c.Key}.{c.Field} (Power Apps)"); continue; }
            if (!plan.Matched.TryGetValue($"{c.Section}|{c.Key}", out var rows)) continue;
            var key = isTier ? c.Key : rows.Firm["id"]?.ToString() ?? "";
            if (key.Length == 0) { elsewhere.Add($"{c.Section} {c.Key}.{c.Field} (the firm's engine is too old to name the benefit)"); continue; }
            if (!ops.TryGetValue($"{c.Section}|{c.Key}", out var op))
                ops[$"{c.Section}|{c.Key}"] = op = new TierChange(isTier ? "tier" : "benefit", key, $"{c.Section} {c.Key}", [], []);
            var type = (types[isTier ? "tier" : "benefit"]?[c.Field])?.ToString() ?? "String";
            op.Values[c.Field] = FolderJson(rows.Folder.GetValueOrDefault(c.Field), type, $"{c.Section} {c.Key}.{c.Field}");
            op.Expected[c.Field] = rows.Firm[c.Field]?.DeepClone();
        }
        return (ops.Values.ToList(), elsewhere);
    }

    /// <summary>P1.4b-2: adding, reactivating or removing a whole tier or benefit (when the engine has these steps).</summary>
    static TierChange? WholeRow(JsonObject target, Result plan, Change c, JsonObject types)
    {
        var isTier = c.Section == "tiers";
        var kind = isTier ? "tier" : "benefit";
        if (!((target["applicableSteps"]?[kind] as JsonArray)?.Any(n => n?.ToString() == "add") ?? false)) return null;
        var label = $"{c.Section} {c.Key}";
        var key = $"{c.Section}|{c.Key}";
        JsonObject Values(IEnumerable<string> fields)
        {
            var o = new JsonObject();
            if (!plan.FolderRows.TryGetValue(key, out var row)) return o;
            var t = types[kind] as JsonObject ?? [];
            foreach (var f in fields)
            {
                var type = f is "tier" or "voucherBatch" ? "String" : t[f]?.ToString() ?? "String";
                if (row.GetValueOrDefault(f) is not { } v || FolderJson(v, type, $"{label}.{f}") is not { } j) continue;   // empty: left as the default
                o[f] = j;
            }
            return o;
        }
        var applicable = (target["applicable"]?[kind] as JsonArray ?? []).Select(n => n?.ToString() ?? "").ToHashSet(StringComparer.Ordinal);
        return (isTier, c.Action) switch
        {
            (true, "add") => new TierChange(kind, c.Key, label, [], Values(TierCreate), "add"),
            (true, "reactivate") => new TierChange(kind, c.Key, label, [], Values(TierCreate.Where(applicable.Contains)), "reactivate"),
            (true, "remove") => new TierChange(kind, c.Key, label, [], [], "deactivate"),
            (false, "add") => new TierChange(kind, "", label, [], Values(BenefitCreate), "add"),
            (false, "reactivate") when plan.FirmIds.TryGetValue(key, out var id) => new TierChange(kind, id, label, [], [], "reactivate"),
            (false, "remove") when plan.FirmIds.TryGetValue(key, out var id) => new TierChange(kind, id, label, [], [], "deactivate"),
            _ => null,
        };
    }

    // ------------------------------------------------------------------ the plan

    public static Result Build(string dir, JsonObject target, bool otherFirm, bool includeEnvironment)
    {
        var r = new Result();
        var manifestPath = Path.Combine(dir, SetupFolder.Manifest);
        if (!File.Exists(manifestPath)) throw new CliException(ExitCodes.Usage, "NOT_A_SETUP_FOLDER", $"{dir} has no {SetupFolder.Manifest}. Run `ino init` first.");
        var manifest = Load(manifestPath) as Dictionary<string, object?> ?? throw Bad(manifestPath, "is not a mapping");
        string? Str(object? o) => (o as Scalar)?.Text;
        var source = manifest.GetValueOrDefault("source") as Dictionary<string, object?>;
        var sourceTenant = Printable(Str(source?.GetValueOrDefault("tenant")) ?? "");
        var targetTenant = Printable(target["tenant"]?.ToString() ?? "");
        r.Source = $"{sourceTenant} ({Printable(Str(source?.GetValueOrDefault("environment")) ?? "")})";
        r.Target = $"{targetTenant} ({Printable(target["environment"]?.ToString() ?? "")})";
        if (sourceTenant.Length == 0) throw Bad(manifestPath, "does not say which firm it was written from (source.tenant)");
        if (!string.Equals(sourceTenant, targetTenant, StringComparison.Ordinal) && !otherFirm)
            throw new CliException(ExitCodes.Usage, "OTHER_FIRM", $"This folder was written from {sourceTenant}, the profile is {targetTenant}. Add --other-firm if you mean to compare them.");
        r.SameFirm = sourceTenant == targetTenant;
        if (sourceTenant != targetTenant) r.Warnings.Add($"Comparing a folder from {sourceTenant} with {targetTenant}: codes it refers to (segments, categories, voucher batches) may not exist there.");
        r.Warnings.Add("References (segments, stores, brands, categories, products, voucher batches) are not checked against the firm yet.");

        // An engine without the plan fields would make typed reading and "reactivate" impossible (review P1.3 T2-1).
        if (target["fieldTypes"] is not JsonObject || target["inactiveTierCodes"] is not JsonArray)
            throw new CliException(ExitCodes.Usage, "ENGINE_TOO_OLD", $"The engine of {targetTenant} is too old for `ino plan`; it needs the version with P1.3.");
        var folderSections = manifest.GetValueOrDefault("sections") as Dictionary<string, object?> ?? [];
        var targetSections = target["sections"] as JsonObject ?? [];
        var types = target["fieldTypes"] as JsonObject ?? [];

        bool FolderManaged(string key, string file) =>
            (folderSections.GetValueOrDefault(key) as Dictionary<string, object?>)?.GetValueOrDefault("exported") is Scalar { Text: "true" } && File.Exists(Path.Combine(dir, file));
        bool TargetReadable(string key, out string reason)
        {
            var s = targetSections[key];
            reason = Printable(s?["reason"]?.ToString() ?? "not exported by the firm");
            return s?["exported"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        }

        foreach (var (key, file) in new[] { ("program", SetupFolder.Program), ("tiers", SetupFolder.Tiers), ("channels", SetupFolder.Channels), ("webhooks", SetupFolder.Webhooks) })
        {
            if (!FolderManaged(key, file)) { r.Sections[key] = "not managed by this folder"; continue; }
            if (!TargetReadable(key, out var why)) { r.Sections[key] = "could not compare: " + why; continue; }
            var doc = Load(Path.Combine(dir, file)) as Dictionary<string, object?> ?? throw Bad(Path.Combine(dir, file), "is not a mapping");
            var before = r.Changes.Count;
            switch (key)
            {
                case "program":
                    Program(doc, target["program"] as JsonObject, types["program"] as JsonObject ?? [], r, includeEnvironment, Here(doc, target, r.SameFirm));
                    if (doc.GetValueOrDefault("values") is Dictionary<string, object?> pv)
                    {
                        // Only what `ino apply` would send: changed fields it writes (an untouched or Power Apps-only field never blocks it).
                        var writes = (target["applicable"]?["program"] as JsonArray)?.Select(n => n?.ToString() ?? "").ToHashSet(StringComparer.Ordinal);
                        CheckOptions("program", pv, target["fieldOptions"]?["program"] as JsonObject, r,
                            f => r.Changes.Any(c => c.Section == "program" && c.Field == f) && writes?.Contains(f) != false);
                        CheckExpiry(pv, r);
                    }
                    break;
                case "tiers": TierPlan(doc, folderSections, target, types, r); break;
                case "channels": Channels(doc, target["channels"] as JsonArray ?? [], r); break;
                case "webhooks": Webhooks(doc, target["webhooks"] as JsonArray ?? [], r); break;
            }
            r.Sections[key] = r.Changes.Count == before ? "no change" : $"{r.Changes.Count - before} change(s)";
        }
        foreach (var (key, node) in targetSections)
            if (!r.Sections.ContainsKey(key)) r.Sections[key] = "not managed: " + Printable(node?["reason"]?.ToString() ?? "");
        return r;
    }

    static void Fields(string section, string key, Dictionary<string, object?> folder, JsonObject? target, JsonObject types, Result r,
        ISet<string>? skip = null, Func<string, bool>? environment = null, IReadOnlyCollection<string>? notInTarget = null)
    {
        foreach (var (field, value) in folder)
        {
            if (skip?.Contains(field) == true) continue;
            var where = Printable($"{section}{(key.Length > 0 ? " " + key : "")}.{field}");
            if (!(types[field] is JsonValue tv && tv.TryGetValue<string>(out var type))) { r.Warnings.Add($"{Printable(where)} is not a field this firm knows; it is left out."); continue; }
            if (notInTarget?.Contains(field) == true || target is not null && !target.ContainsKey(field))
            { r.Warnings.Add($"{where}: the firm's environment does not have this field yet; it is left out."); continue; }
            var from = Canonical(field, FromTarget(target?[field], type));
            var to = Canonical(field, FromFolder(value, type, where));
            if (from == to) continue;
            // An option one engine version does not know is a number on one side and a name on the other: say so, do not change it.
            if (type == "Picklist" && (from?.StartsWith('#') == true) != (to?.StartsWith('#') == true) && from is not null && to is not null)
            { r.Warnings.Add($"{where}: {Show(from)} and {Show(to)} may be the same option seen by two engine versions; not changed."); continue; }
            var (shownFrom, shownTo) = ShowPair(from, to);
            var change = new Change(section, key, field, "change", shownFrom, shownTo);
            if (environment?.Invoke(field) == true) r.ByEnvironment.Add(change); else r.Changes.Add(change);
        }
    }

    /// <summary>Field-specific forms: category earn rates `CAT:points:amount;…` compare by entry, not by spacing, case or order.</summary>
    static string? Canonical(string field, string? value)
    {
        if (field != "earnrateoverrides" || value is null || !value.StartsWith("s:", StringComparison.Ordinal)) return value;
        var entries = value[2..].Split(new[] { ';', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(e => e.Split(':', StringSplitOptions.TrimEntries))
            .Select(f => f.Length == 3 && decimal.TryParse(f[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var p) && decimal.TryParse(f[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var a)
                ? $"{f[0].ToUpperInvariant()}:{Number(p)}:{Number(a)}" : string.Join(':', f))
            .Order(StringComparer.Ordinal);
        return "s:" + string.Join(";", entries);
    }

    /// <summary>
    /// The environment's own fields that are still this plan's to change: on the folder's own firm every one the engine writes (a page address), and
    /// anywhere publishing the program (PUBLISHED in the folder, a draft or no program in the firm). Never back to a draft.
    /// </summary>
    static HashSet<string> Here(Dictionary<string, object?> doc, JsonObject target, bool sameFirm)
    {
        var writes = (target["applicable"]?["program"] as JsonArray ?? []).Select(n => n?.ToString() ?? "").Where(EnvironmentFields.Contains).ToHashSet(StringComparer.Ordinal);
        var publishes = (doc.GetValueOrDefault("values") as Dictionary<string, object?>)?.GetValueOrDefault("programstatus") is Scalar { Text: "PUBLISHED" };
        if (!sameFirm) writes.RemoveWhere(f => f != "programstatus");
        if (!publishes) writes.Remove("programstatus");
        return writes;
    }

    static void Program(Dictionary<string, object?> doc, JsonObject? target, JsonObject types, Result r, bool includeEnvironment, HashSet<string> here)
    {
        if (doc.GetValueOrDefault("values") is not Dictionary<string, object?> values) { r.Warnings.Add("program.yaml has no values."); return; }
        var targetValues = target?["values"] as JsonObject;
        if (targetValues is null) r.Warnings.Add("The firm has no active program settings row: every value in the folder would be set.");
        var missing = (target?["notExported"] as JsonArray ?? []).Select(n => n?.ToString() ?? "").ToHashSet(StringComparer.Ordinal);
        Fields("program", "", values, targetValues, types, r, environment: f => !includeEnvironment && EnvironmentFields.Contains(f) && !here.Contains(f), notInTarget: missing);
        // E2E TR welcome re-test: a field newer than the folder is left as the firm has it; say so, or a setting looks managed when it is not.
        if (targetValues is not null)
        {
            var absent = targetValues.Where(kv => !values.ContainsKey(kv.Key) && kv.Value is not null && kv.Value.ToString() is { Length: > 0 }
                    && (types.Count == 0 || types.ContainsKey(kv.Key)) && (includeEnvironment || !EnvironmentFields.Contains(kv.Key)))
                .Select(kv => kv.Key).Order(StringComparer.Ordinal).ToList();
            if (absent.Count > 0)
                r.Warnings.Add(Printable($"The firm has program settings the folder does not list; they stay as they are: {string.Join(", ", absent)}. " +
                    "Add them to program.yaml, or run ino init --force into a new folder to see them."));
        }
        if (r.Changes.Any(c => c.Section == "program" && c.Field is "welcomebonusrelease" or "welcomebonusdelaydays"))
            r.Warnings.Add("Members already waiting for a welcome bonus keep the rule they joined under: it is given at their first purchase, or on its day.");
        if (doc.GetValueOrDefault("needsTargetCredentials") is List<object?> creds)
            foreach (var c in creds.OfType<Scalar>().Select(c => c.Text))
                if (r.Changes.Any(ch => ch.Section == "program" && ch.Field == c && ch.To is not "false" and not "(empty)"))
                    r.Warnings.Add($"program.{Printable(c)} needs the firm's own credentials (SMS provider or wallet certificates) before it works.");
    }

    /// <summary>A choice field whose folder value is not one of the firm's options (a number is an option the engine knows by value: left to it).</summary>
    static void CheckOptions(string where, Dictionary<string, object?> row, JsonObject? options, Result r, Func<string, bool>? relevant = null)
    {
        if (options is null) return;      // an older engine sends no options
        foreach (var (field, value) in row)
            if (relevant?.Invoke(field) != false && options[field] is JsonArray opts && value is Scalar { Text: { Length: > 0 } text } && !int.TryParse(text, out _)
                && !opts.Any(o => string.Equals(o?.ToString(), text, StringComparison.Ordinal)))
                r.Problems.Add(Printable($"{where}.{field}: '{text}' is not an option. Options: {string.Join(", ", opts.Select(o => o?.ToString()))}."));
    }

    /// <summary>The engine's expiry rules (ConfigApply.Rules): a validity in days needs DAYS_AFTER_EARN, extra months need END_OF_YEAR.</summary>
    static void CheckExpiry(Dictionary<string, object?> values, Result r)
    {
        string? V(string f) => values.GetValueOrDefault(f) is Scalar { Text: { Length: > 0 } t } ? t : null;
        bool Changing(string f) => r.Changes.Any(c => c.Section == "program" && c.Field == f);
        var mode = V("expirymode");
        var modeChanges = Changing("expirymode");
        // E2E TR re-test 19: when the mode changes, apply clears the fields the new mode does not use. Asking to empty them in the folder keeps the plan
        // and the apply the same (and the next plan clean).
        void Unused(string field, string needs, bool unused)
        {
            if (!unused || !(Changing(field) || modeChanges)) return;
            r.Problems.Add($"program.{field} needs expirymode: {needs} (it is {mode ?? "empty: points never expire"}). " +
                (Changing(field) ? "Set the mode, or remove the field." : "Empty it in the folder; apply would clear it when the mode changes."));
        }
        Unused("defaultpointvaliddays", "DAYS_AFTER_EARN", V("defaultpointvaliddays") is not null && mode != "DAYS_AFTER_EARN");
        Unused("expiryyearendmonths", "END_OF_YEAR", V("expiryyearendmonths") is not null && mode != "END_OF_YEAR");
        if (mode == "NEVER" && V("expirynotifyenabled") == "true" && (Changing("expirynotifyenabled") || modeChanges))
            r.Problems.Add("program.expirynotifyenabled cannot be on with expirymode: NEVER (no point expires). Set it to false.");
    }

    static void TierPlan(Dictionary<string, object?> doc, Dictionary<string, object?> folderSections, JsonObject target, JsonObject types, Result r)
    {
        var tierOptions = target["fieldOptions"]?["tier"] as JsonObject;
        var benefitOptions = target["fieldOptions"]?["benefit"] as JsonObject;
        var tierTypes = types["tier"] as JsonObject ?? [];
        string Code(string? c) => (c ?? "").Trim().ToUpperInvariant();
        if (Rows(doc, "tiers", SetupFolder.Tiers, r) is not { } tierRows) return;
        var folder = Keyed(tierRows, m => Code((m.GetValueOrDefault("tiercode") as Scalar)?.Text), "folder", r);
        var targetTiers = Keyed((target["tiers"]?["tiers"] as JsonArray ?? []).OfType<JsonObject>().ToList(), o => Code(o["tiercode"]?.ToString()), "firm", r);
        var inactive = (target["inactiveTierCodes"] as JsonArray ?? []).Select(n => n?.ToString() ?? "").ToHashSet(StringComparer.Ordinal);
        foreach (var (code, f) in folder)
        {
            CheckOptions($"tiers {code}", f, tierOptions, r, targetTiers.ContainsKey(code) ? field => r.Changes.Any(c => c.Section == "tiers" && c.Key == code && c.Field == field) : null);
            if (targetTiers.TryGetValue(code, out var t)) { Fields("tiers", code, f, t, tierTypes, r); r.Matched["tiers|" + code] = (f, t); }
            else { r.Changes.Add(new Change("tiers", code, null, inactive.Contains(code) ? "reactivate" : "add", null, null)); r.FolderRows["tiers|" + code] = f; }
        }
        foreach (var code in targetTiers.Keys.Where(c => !folder.ContainsKey(c))) r.Changes.Add(new Change("tiers", code, null, "remove", null, null));

        // Benefits: only when both sides exported them (a missing `benefits` key is "not managed", never "none").
        var folderBenefitsOff = (folderSections.GetValueOrDefault("tiers") as Dictionary<string, object?>)?.GetValueOrDefault("benefits") is Dictionary<string, object?> fb
            && fb.GetValueOrDefault("exported") is Scalar { Text: "false" };
        var targetBenefitsOff = target["sections"]?["tiers"]?["benefits"]?["exported"] is JsonValue tb && tb.TryGetValue<bool>(out var on) && !on;
        if (folderBenefitsOff) { r.Warnings.Add("Tier benefits are not managed by this folder."); return; }
        if (Rows(doc, "benefits", SetupFolder.Tiers, r) is not { } benefitRows) return;
        foreach (var b in benefitRows.OfType<Dictionary<string, object?>>().Where(b => b.GetValueOrDefault("id") is not Scalar { Text.Length: > 0 }))   // new rows; changed ones the engine checks
            CheckOptions($"benefits {(b.GetValueOrDefault("name") as Scalar)?.Text}", b, benefitOptions, r);
        if (targetBenefitsOff || target["tiers"]?["benefits"] is not JsonArray targetBenefits) { r.Warnings.Add("Tier benefits could not be compared (the firm did not export them)."); return; }
        Benefits(benefitRows, targetBenefits.OfType<JsonObject>().ToList(), types["benefit"] as JsonObject ?? [], r, target["inactiveBenefits"] as JsonArray);
    }

    /// <summary>
    /// The rows under a key: missing or empty means "not managed" (null, with a warning), never "none"; anything but a list of mappings is an error
    /// (review P1.3 K1: a deleted `tiers:` must not turn into "remove every tier").
    /// </summary>
    static List<object?>? Rows(Dictionary<string, object?> doc, string key, string file, Result r)
    {
        var v = doc.GetValueOrDefault(key);
        if (v is null || v is Scalar { Plain: true, Text: "" or "~" or "null" or "Null" or "NULL" })
        { r.Warnings.Add($"{file} has no {key}: they are not managed by this folder."); return null; }
        if (v is not List<object?> list) throw new CliException(ExitCodes.Usage, "BAD_VALUE", $"{file}: {key} must be a list.");
        if (list.Any(x => x is not Dictionary<string, object?>)) throw new CliException(ExitCodes.Usage, "BAD_VALUE", $"{file}: every entry of {key} must be a mapping (key: value lines).");
        return list;
    }

    static Dictionary<string, Dictionary<string, object?>> Keyed(List<object?> rows, Func<Dictionary<string, object?>, string> key, string side, Result r)
    {
        var map = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
        foreach (var m in rows.OfType<Dictionary<string, object?>>())
        {
            var k = key(m);
            if (k.Length == 0) r.Warnings.Add($"A tier without a code in the {side} is left out.");
            else if (!map.TryAdd(k, m)) r.Warnings.Add($"The tier code {Printable(k)} appears twice in the {side}; only the first is compared.");
        }
        return map;
    }

    static Dictionary<string, JsonObject> Keyed(List<JsonObject> rows, Func<JsonObject, string> key, string side, Result r)
    {
        var map = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var o in rows)
        {
            var k = key(o);
            if (k.Length == 0) r.Warnings.Add($"A tier without a code in the {side} is left out.");
            else if (!map.TryAdd(k, o)) r.Warnings.Add($"The tier code {Printable(k)} appears twice in the {side}; only the first is compared.");
        }
        return map;
    }

    static void Benefits(List<object?> folderRows, List<JsonObject> targetRows, JsonObject types, Result r, JsonArray? inactiveBenefits)
    {
        static string Norm(string? s) => (s ?? "").Trim().ToUpperInvariant();
        var folder = folderRows.OfType<Dictionary<string, object?>>().Select(m => (Tier: Norm((m.GetValueOrDefault("tier") as Scalar)?.Text),
            Type: Norm((m.GetValueOrDefault("benefittype") as Scalar)?.Text), Name: ((m.GetValueOrDefault("name") as Scalar)?.Text ?? "").Trim(), Row: m)).ToList();
        var target = targetRows.Select(o => (Tier: Norm(o["tier"]?.ToString()), Type: Norm(o["benefittype"]?.ToString()), Name: (o["name"]?.ToString() ?? "").Trim(), Row: o)).ToList();
        // (tier, type) when that pair is unique on both sides, else (tier, type, name).
        string Key(string tier, string type, string name) =>
            folder.Count(f => f.Tier == tier && f.Type == type) <= 1 && target.Count(t => t.Tier == tier && t.Type == type) <= 1 ? $"{tier}/{type}" : $"{tier}/{type}/{name}";
        var f2 = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
        var t2 = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var f in folder) if (!f2.TryAdd(Key(f.Tier, f.Type, f.Name), f.Row)) r.Warnings.Add(Printable($"Two benefits of {f.Tier} look the same in the folder ({f.Type}, {f.Name}); compare them in Power Apps."));
        foreach (var t in target) if (!t2.TryAdd(Key(t.Tier, t.Type, t.Name), t.Row)) r.Warnings.Add(Printable($"Two benefits of {t.Tier} look the same in the firm ({t.Type}, {t.Name}); compare them in Power Apps."));
        var changedTiers = new SortedSet<string>(StringComparer.Ordinal);
        // P1.4b-2: a folder benefit with this firm's id is that row, whatever its tier, type or name now; ids of removed benefits are "reactivate".
        string? IdOf(object? v) => v is Scalar { Text: { Length: > 0 } x } && Guid.TryParse(x, out var g) ? g.ToString("D") : null;
        var byId = r.SameFirm ? target.Where(t => IdOf(t.Row["id"] is JsonValue jv ? new Scalar(jv.ToString(), false) : null) is not null)
            .GroupBy(t => IdOf(new Scalar(t.Row["id"]!.ToString(), false))!).ToDictionary(g => g.Key, g => g.First().Row) : [];
        var removedIds = r.SameFirm ? (inactiveBenefits ?? []).OfType<JsonObject>().Select(o => IdOf(new Scalar(o["id"]?.ToString() ?? "", false)))
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase) : [];
        var used = new HashSet<JsonObject>(ReferenceEqualityComparer.Instance);
        var pairs = new Dictionary<string, JsonObject?>(StringComparer.Ordinal);
        foreach (var (k, f) in f2)
            if (IdOf(f.GetValueOrDefault("id")) is { } id && byId.TryGetValue(id, out var same))
            {
                // A copied row keeps the id of the one it was copied from: only the first is that row, the copy is new (review P1.4b-2 K3).
                if (!used.Add(same)) { r.Warnings.Add(Printable($"Two benefits in the folder have the id {id}; the second ({k}) is added as a new benefit.")); f.Remove("id"); continue; }
                pairs[k] = same;
            }
        foreach (var (k, f) in f2.Where(kv => !pairs.ContainsKey(kv.Key)))
        {
            if (IdOf(f.GetValueOrDefault("id")) is { } id && removedIds.Remove(id)) pairs[k] = null;              // reactivate (once per id)
            else if (t2.TryGetValue(k, out var t) && !used.Contains(t) && (IdOf(f.GetValueOrDefault("id")) is null || !r.SameFirm)) { pairs[k] = t; used.Add(t); }
        }
        foreach (var (k, f) in f2)
        {
            var tier = k.Split('/')[0];
            if (pairs.TryGetValue(k, out var paired) && paired is null)
            {
                r.Changes.Add(new Change("benefits", k, null, "reactivate", null, null));
                r.FirmIds["benefits|" + k] = IdOf(f.GetValueOrDefault("id"))!;
                r.FolderRows["benefits|" + k] = f;
                changedTiers.Add(tier);
            }
            else if (paired is { } t)
            {
                if (Norm(t["tier"]?.ToString()) != tier)
                    r.Warnings.Add(Printable($"The benefit {k} belongs to {Norm(t["tier"]?.ToString())} in the firm; moving a benefit to another tier is done in Power Apps."));
                var skip = new HashSet<string>(StringComparer.Ordinal) { "tier", "voucherBatchLinked", "id" };   // the id is the firm's own (P1.4b)
                r.Matched["benefits|" + k] = (f, t);
                // The batch code only when both sides could read it.
                bool Unreadable(object? linked, object? code) => linked is Scalar { Text: "true" } && (code is null || code is Scalar { Plain: true, Text: "" or "~" or "null" });
                if (Unreadable(f.GetValueOrDefault("voucherBatchLinked"), f.GetValueOrDefault("voucherBatch"))
                    || t["voucherBatchLinked"] is JsonValue lv && lv.TryGetValue<bool>(out var linkedOn) && linkedOn && t["voucherBatch"] is null) skip.Add("voucherBatch");
                var bt = new JsonObject(types.Select(kv => KeyValuePair.Create(kv.Key, kv.Value?.DeepClone())));
                bt["voucherBatch"] = "String";
                Fields("benefits", k, f, t, bt, r, skip);
            }
            else { r.Changes.Add(new Change("benefits", k, null, "add", null, null)); r.FolderRows["benefits|" + k] = f; changedTiers.Add(tier); }
        }
        foreach (var (k, t) in t2.Where(kv => !used.Contains(kv.Value)))
        {
            var label = f2.ContainsKey(k) ? $"{k} (firm)" : k;
            r.Changes.Add(new Change("benefits", label, null, "remove", null, null));
            if (IdOf(t["id"] is JsonValue iv ? new Scalar(iv.ToString(), false) : null) is { } rid) r.FirmIds["benefits|" + label] = rid;
            changedTiers.Add(k.Split('/')[0]);
        }
        foreach (var tier in changedTiers)
            r.Warnings.Add(Printable($"The benefits of {tier} change: review their translations, and note that a benefit created again may be granted to members again."));
    }

    static readonly IReadOnlyDictionary<string, string> WebhookTypes = new Dictionary<string, string>
    {
        ["name"] = "String", ["description"] = "String", ["channelCode"] = "String", ["host"] = "String", ["signatureScheme"] = "String",
        ["timeoutMs"] = "Integer", ["maxConcurrency"] = "Integer", ["maxBacklog"] = "Integer", ["backlogMaxAgeHours"] = "Integer",
        ["paused"] = "Boolean", ["credential"] = "String",
    };

    /// <summary>A list of codes as one canonical value (order does not matter); "all" stays apart from any explicit list.</summary>
    static string? CodeList(object? folder, string where)
    {
        if (folder is null || folder is Scalar { Plain: true, Text: "" or "~" or "null" }) return where.EndsWith(".events", StringComparison.Ordinal) ? "all" : null;
        if (folder is Scalar { Text: "all" }) return "all";
        if (folder is List<object?> { Count: 0 } && where.EndsWith(".events", StringComparison.Ordinal)) return "all";   // an empty event list means every event
        if (folder is not List<object?> list) throw new CliException(ExitCodes.Usage, "BAD_VALUE", $"{where}: must be a list (or \"all\").");
        return "[" + string.Join(",", list.Select(x => (x as Scalar)?.Text ?? throw new CliException(ExitCodes.Usage, "BAD_VALUE", $"{where}: every entry must be a text.")).Order(StringComparer.Ordinal)) + "]";
    }

    static string? CodeList(JsonNode? target) => target switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var s) => s == "all" ? "all" : s,
        JsonArray a => "[" + string.Join(",", a.Select(x => x?.ToString() ?? "").Order(StringComparer.Ordinal)) + "]",
        _ => target.ToJsonString(),
    };

    /// <summary>Webhook endpoints by the SHA-256 of their URL (the URL itself is a secret and never in the folder).</summary>
    static void Webhooks(Dictionary<string, object?> doc, JsonArray target, Result r)
    {
        var types = new JsonObject(WebhookTypes.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)JsonValue.Create(kv.Value))));
        // The database key is (channel, URL): the same receiver may serve two channels (review P1.2b K1).
        var t = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var o in target.OfType<JsonObject>())
            if (o["urlSha256"]?.ToString() is { Length: > 0 } h && !t.TryAdd($"{o["channelCode"]}|{h}", o)) r.Warnings.Add("Two webhook endpoints of the firm have the same channel and URL.");
        if (Rows(doc, "webhooks", SetupFolder.Webhooks, r) is not { } rows) return;
        var f = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
        foreach (var m in rows.OfType<Dictionary<string, object?>>())
        {
            var h = (m.GetValueOrDefault("urlSha256") as Scalar)?.Text ?? "";
            if (h.Length != 64 || !h.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
                throw new CliException(ExitCodes.Usage, "BAD_VALUE", $"{SetupFolder.Webhooks}: every endpoint needs its urlSha256 (64 lowercase hex characters).");
            var channel = (m.GetValueOrDefault("channelCode") as Scalar)?.Text ?? "ADMIN";
            if (!f.TryAdd($"{channel}|{h}", m)) r.Warnings.Add("Two webhook endpoints in the folder have the same channel and URL.");
        }
        string Label(string key, Dictionary<string, object?>? m, JsonObject? o)
        {
            var (channel, h) = (key[..key.IndexOf('|')], key[(key.IndexOf('|') + 1)..]);
            var name = (m?.GetValueOrDefault("name") as Scalar)?.Text ?? o?["name"]?.ToString();
            return Printable($"{(name is { Length: > 0 } ? name : (m?.GetValueOrDefault("host") as Scalar)?.Text ?? o?["host"]?.ToString())} ({channel}, {h[..8]})");
        }
        foreach (var (h, m) in f)
        {
            var label = Label(h, m, t.GetValueOrDefault(h));
            r.WebhookKeys[label] = (h[..h.IndexOf('|')], h[(h.IndexOf('|') + 1)..]);
            if (!t.TryGetValue(h, out var o))
            {
                r.Changes.Add(new Change("webhooks", label, null, "add", null, null));
                r.FolderRows["webhooks|" + label] = m;
                r.Warnings.Add($"Webhook {label}: `ino apply` will ask for its URL (URLs are never kept in the folder).");
                continue;
            }
            r.Matched["webhooks|" + label] = (m, o);
            // `host` comes from the URL (apply cannot change it), `channelCode` is part of the key.
            Fields("webhooks", label, m, o, types, r, new HashSet<string> { "urlSha256", "events", "originChannels", "storeIds", "host", "channelCode" });
            foreach (var field in new[] { "events", "originChannels", "storeIds" })
            {
                if (!m.ContainsKey(field)) continue;
                var to = CodeList(m[field], $"webhooks {label}.{field}");
                var from = CodeList(o[field]);
                if (to != from) r.Changes.Add(new Change("webhooks", label, field, "change", Printable(from ?? "(empty)"), Printable(to ?? "(empty)")));
            }
        }
        foreach (var (h, o) in t.Where(kv => !f.ContainsKey(kv.Key))) r.Changes.Add(new Change("webhooks", Label(h, null, o), null, "remove", null, null));
    }

    static void Channels(Dictionary<string, object?> doc, JsonArray target, Result r)
    {
        var types = new JsonObject(ChannelTypes.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)JsonValue.Create(kv.Value))));
        var t = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var o in target.OfType<JsonObject>().Where(o => o["code"] is not null))
            if (!t.TryAdd(o["code"]!.ToString(), o)) r.Warnings.Add($"The channel {Printable(o["code"]!.ToString())} appears twice in the firm.");
        if (Rows(doc, "channels", SetupFolder.Channels, r) is not { } channelRows) return;
        var f = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
        foreach (var m in channelRows.OfType<Dictionary<string, object?>>())
            if ((m.GetValueOrDefault("code") as Scalar)?.Text is { Length: > 0 } code && !f.TryAdd(code, m)) r.Warnings.Add($"The channel {Printable(code)} appears twice in the folder.");
        foreach (var (code, m) in f)
        {
            if (t.TryGetValue(code, out var o)) { Fields("channels", code, m, o, types, r, new HashSet<string> { "code" }); r.Matched["channels|" + code] = (m, o); }
            // The export lists every channel the firm has: one it lacks (a sample channel of the test firm, say) is left out, not set up there
            // (E2E TR promote preview).
            else r.Warnings.Add($"channels {Printable(code)}: {Printable(r.Target)} has no such channel; its settings are left out (a channel comes with a connector or its first key).");
        }
        // A channel the folder leaves out goes back to the defaults; one that has only defaults already is no change (E2E TR re-test note).
        foreach (var code in t.Keys.Where(c => !f.ContainsKey(c)))
            if (t[code].Where(kv => kv.Key != "code").Any(kv => kv.Value is not null))
                r.Changes.Add(new Change("channels", code, null, "reset", null, "defaults"));
    }

    // ------------------------------------------------------------------ P1.4c: channels and webhooks for `ino apply`

    /// <summary>The channel settings `ino apply` sends: per channel the folder's values and the firm's (the plan's) values.</summary>
    public static (List<JsonObject> Ops, List<string> Elsewhere) ChannelChanges(Result plan)
    {
        var ops = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var elsewhere = new List<string>();
        JsonObject For(string code) => ops.TryGetValue(code, out var o) ? o : ops[code] = new JsonObject { ["channel"] = code, ["expected"] = new JsonObject(), ["values"] = new JsonObject() };
        foreach (var c in plan.Changes.Where(c => c.Section == "channels"))
        {
            if (c.Action == "reset") { elsewhere.Add($"channels {c.Key}: back to the defaults (Power Apps → Developers)"); continue; }
            if (c.Field is null)       // a channel without settings yet: every value of the folder, against "none"
            {
                if (!plan.FolderRows.TryGetValue("channels|" + c.Key, out var row)) continue;
                foreach (var (f, type) in ChannelTypes)
                    if (row.ContainsKey(f) && FolderJson(row[f], type, $"channels {c.Key}.{f}") is { } j)
                    { var op = For(c.Key); op["values"]![f] = j; op["expected"]![f] = null; }
                continue;
            }
            if (!ChannelTypes.TryGetValue(c.Field, out var t) || !plan.Matched.TryGetValue("channels|" + c.Key, out var rows)) { elsewhere.Add($"channels {c.Key}.{c.Field} (Power Apps)"); continue; }
            var o2 = For(c.Key);
            o2["values"]![c.Field] = FolderJson(rows.Folder.GetValueOrDefault(c.Field), t, $"channels {c.Key}.{c.Field}");
            o2["expected"]![c.Field] = rows.Firm[c.Field]?.DeepClone();
        }
        return ([.. ops.Values], elsewhere);
    }

    static readonly string[] WebhookApply = ["name", "description", "events", "originChannels", "storeIds", "paused"];

    /// <summary>The webhook steps `ino apply` sends: new endpoints (their URL is asked for later) and changes of the fields it may write.</summary>
    public static (List<JsonObject> Ops, List<string> Elsewhere) WebhookChanges(Result plan)
    {
        var ops = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var elsewhere = new List<string>();
        JsonNode? Value(Dictionary<string, object?> row, string f, string label) => f switch
        {
            "events" or "originChannels" or "storeIds" => CodeList(row.GetValueOrDefault(f), $"webhooks {label}.{f}") is { } list
                ? list == "all" ? JsonValue.Create("all") : new JsonArray(list.Trim('[', ']').Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray())
                : f == "events" ? JsonValue.Create("all") : new JsonArray(),
            _ => FolderJson(row.GetValueOrDefault(f), WebhookTypes[f], $"webhooks {label}.{f}"),
        };
        foreach (var c in plan.Changes.Where(c => c.Section == "webhooks"))
        {
            if (c.Action == "remove") { elsewhere.Add($"webhooks {c.Key}: remove it in Power Apps → Developers (its delivery history goes with it)"); continue; }
            if (!plan.WebhookKeys.TryGetValue(c.Key, out var key)) continue;
            if (c.Field is null)
            {
                if (!plan.FolderRows.TryGetValue("webhooks|" + c.Key, out var row)) continue;
                var values = new JsonObject();
                foreach (var f in WebhookApply.Where(row.ContainsKey)) if (Value(row, f, c.Key) is { } v) values[f] = v;
                foreach (var f in row.Keys.Where(f => !WebhookApply.Contains(f) && f is not ("urlSha256" or "host" or "channelCode") && row[f] is not null))
                    elsewhere.Add($"webhooks {c.Key}.{f}: set it in Power Apps → Developers after the endpoint is created");
                ops[c.Key] = new JsonObject { ["op"] = "add", ["channel"] = key.Channel, ["urlSha256"] = key.Hash, ["label"] = c.Key, ["values"] = values };
                continue;
            }
            if (!WebhookApply.Contains(c.Field) || !plan.Matched.TryGetValue("webhooks|" + c.Key, out var rows)) { elsewhere.Add($"webhooks {c.Key}.{c.Field} (Power Apps → Developers)"); continue; }
            if (!ops.TryGetValue(c.Key, out var op))
                ops[c.Key] = op = new JsonObject { ["op"] = "change", ["channel"] = key.Channel, ["urlSha256"] = key.Hash, ["label"] = c.Key, ["expected"] = new JsonObject(), ["values"] = new JsonObject() };
            op["values"]![c.Field] = Value(rows.Folder, c.Field, c.Key);
            op["expected"]![c.Field] = rows.Firm[c.Field]?.DeepClone();
        }
        return ([.. ops.Values], elsewhere);
    }
}
