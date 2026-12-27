using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Ino.Cli;

/// <summary>
/// `ino console`: everything Ino Console can do, as the signed-in person (the engine's table of operations, GET /manage/v1/console). The engine
/// checks the scope, the role and the rules exactly as it does for the page; here a secret is asked for and sealed, an answer that holds one goes to
/// a file, and a change on a live firm asks for the firm's code.
/// </summary>
public static class ConsoleOps
{
    public const string Login = "offline_access docs:read integration:read loyalty:read console:read console:write campaigns:approve";
    static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.BasicLatin, System.Text.Unicode.UnicodeRanges.Latin1Supplement, System.Text.Unicode.UnicodeRanges.LatinExtendedA) };

    public sealed record Options(string Operation, string[] Values, JsonObject? Body, string? File, string? Output, string? SecretEnv, string? SecretFile, string? IdempotencyKey, bool Yes, bool AsJson);

    public static string Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    static bool Flag(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    public static async Task<JsonObject> CatalogAsync(CliContext ctx, string profile, InoLogin.Target target, CancellationToken ct)
    {
        var (_, type, bytes) = await InoLogin.ConsoleAsync(ctx, profile, target, HttpMethod.Get, "", null, null, change: false, ct);
        return type.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) && JsonNode.Parse(bytes) is JsonObject o && o["operations"] is JsonArray ? o
            : throw new CliException(ExitCodes.NotFound, "NOT_AVAILABLE", "This environment does not have Ino Console's operations (the engine is older, or Ino Console is off).");
    }

    static IEnumerable<JsonObject> Operations(JsonObject catalog) => ((JsonArray)catalog["operations"]!).OfType<JsonObject>();

    public static string ListText(JsonObject catalog, string? area)
    {
        var sb = new StringBuilder();
        var all = Operations(catalog).ToList();
        var rows = all.Where(o => area is null || Text(o["name"]).StartsWith(area + ".", StringComparison.Ordinal)).ToList();
        if (rows.Count == 0)
            throw new CliException(ExitCodes.NotFound, "UNKNOWN_AREA", "Areas: " + string.Join(", ", all.Select(o => Commands.Safe(JsonValue.Create(Text(o["name"]).Split('.')[0]))).Distinct()) + ".");
        foreach (var g in rows.GroupBy(o => Text(o["name"]).Split('.')[0]))
        {
            sb.AppendLine(Commands.Safe(JsonValue.Create(g.Key)));
            foreach (var o in g) sb.AppendLine($"  {Commands.Safe(o["name"]),-34} {(Flag(o["change"]) ? "change" : "read  ")}  {Commands.Safe(o["title"])}");
        }
        if (area is null && catalog["consoleOnly"] is JsonObject only)
        {
            sb.AppendLine("only in Ino Console");
            foreach (var (path, why) in only) sb.AppendLine($"  {Commands.Safe(JsonValue.Create(path)),-34} {Commands.Safe(why)}");
        }
        sb.Append("One in full: ino console describe <operation>");
        return sb.ToString();
    }

    public static JsonObject Find(JsonObject catalog, string name) => Operations(catalog).FirstOrDefault(o => Text(o["name"]) == name)
        ?? throw new CliException(ExitCodes.NotFound, "UNKNOWN_OPERATION", $"There is no operation {Commands.Safe(JsonValue.Create(name))}.{Names.DidYouMean(name, Operations(catalog).Select(o => (Text(o["name"]), $"{Text(o["title"])} {Text(o["body"])}")))}", "`ino console list` shows them all, and at its end what only Ino Console does (giving roles, for one).");

    static string[] Params(JsonObject o) => o["params"] is JsonArray a ? [.. a.Select(Text)] : [];

    public static string DescribeText(JsonObject o)
    {
        var sb = new StringBuilder();
        void Line(string label, JsonNode? v) { if (Text(v).Length > 0) sb.AppendLine($"  {label,-9} {Commands.Safe(v)}"); }
        sb.AppendLine($"{Commands.Safe(o["name"])}: {Commands.Safe(o["title"])} ({(Flag(o["change"]) ? "changes something; needs console:write" : "reads; needs console:read")})");
        var p = Params(o);
        if (p.Length > 0) sb.AppendLine($"  {"values",-9} {string.Join(" ", p.Select(x => Commands.Safe(JsonValue.Create(x)) + "=…"))} (required)");
        if (o["choices"] is JsonObject choices)
            foreach (var (k, v) in choices)
                if (v is JsonArray list) sb.AppendLine($"  {"",-9} {Commands.Safe(JsonValue.Create(k))} is one of: {string.Join(", ", list.Select(i => Commands.Safe(i)).Order(StringComparer.Ordinal))}");
        Line("filters", o["query"]);
        Line("body", o["body"]);
        if (Text(o["secret"]).Length > 0) sb.AppendLine($"  {"secret",-9} asked for without showing it, or --secret-env / --secret-file; never in --data");
        Line("also", o["needs"]);
        if (Text(o["output"]).Length > 0) sb.AppendLine($"  {"answer",-9} {(Text(o["output"]) == "secret" ? "holds a secret shown once; give --output <new file>" : "a file; give --output <new file>")}");
        Line("AI", o["aiNote"]);
        sb.Append($"  example   ino console run {Commands.Safe(o["name"])}{string.Concat(p.Select(x => $" {Commands.Safe(JsonValue.Create(x))}=<{Commands.Safe(JsonValue.Create(x))}>"))}{(Flag(o["upload"]) ? " --file picture.png" : Text(o["body"]).Length > 2 ? " --data @body.json" : "")}");
        return sb.ToString();
    }

    public static async Task RunAsync(CliContext ctx, string profile, InoLogin.Target target, Options x, CancellationToken ct)
    {
        var op = Find(await CatalogAsync(ctx, profile, target, ct), x.Operation);
        var (names, change, output) = (Params(op), Flag(op["change"]), Text(op["output"]));
        JsonObject p = [], q = [];
        foreach (var pair in x.Values)
        {
            var at = pair.IndexOf('=');
            if (at <= 0) throw new CliException(ExitCodes.Usage, "BAD_VALUE", $"Write values as name=value, e.g. {(names.Length > 0 ? names[0] : "q")}=…");
            (names.Contains(pair[..at]) ? p : q)[pair[..at]] = pair[(at + 1)..];
        }
        if (names.Where(n => !p.ContainsKey(n)).ToList() is { Count: > 0 } missing)
            throw new CliException(ExitCodes.Usage, "MISSING_VALUE", $"Give {string.Join(" ", missing.Select(m => Commands.Safe(JsonValue.Create(m)) + "=…"))}.", $"ino console describe {x.Operation}");

        // Where the answer goes is settled before anything happens: a secret is shown once.
        if (output.Length > 0)
        {
            if (x.Output is null) throw new CliException(ExitCodes.Usage, "NO_OUTPUT", output == "secret" ? "The answer holds a secret that is shown once. Give --output <new file>; nothing was done." : "The answer is a file. Give --output <new file>; nothing was done.");
        }
        if (x.Output is not null)
        {
            if (File.Exists(x.Output)) throw new CliException(ExitCodes.Usage, "FILE_EXISTS", $"{x.Output} exists already. Give a new file; nothing was done.");
            var dir = Path.GetDirectoryName(Path.GetFullPath(x.Output));
            if (!Directory.Exists(dir)) throw new CliException(ExitCodes.Usage, "NO_FOLDER", $"The folder of {x.Output} does not exist; nothing was done.");
        }

        var envelope = new JsonObject { ["params"] = p, ["query"] = q };
        var body = x.Body;
        if (Flag(op["upload"]))
        {
            if (x.File is null || !File.Exists(x.File)) throw new CliException(ExitCodes.Usage, "NO_FILE", x.File is null ? "Give the picture with --file <path>." : $"{x.File} does not exist.");
            if (new FileInfo(x.File).Length is 0 or > 1024 * 1024) throw new CliException(ExitCodes.Usage, "BAD_FILE", "The picture must be at most 1 MB.");
            envelope["file"] = Convert.ToBase64String(await File.ReadAllBytesAsync(x.File, ct));
            if (Text(op["name"]) == "pictures.upload") envelope["fileName"] = Path.GetFileName(x.File);
        }
        else if (x.File is not null) throw new CliException(ExitCodes.Usage, "NO_FILE_TAKEN", $"{x.Operation} takes no file; the body goes in --data @file.");

        var secretPath = Text(op["secret"]);
        if (secretPath.Length > 0) body = await WithSecretAsync(ctx, profile, target, op, secretPath, body ?? [], x, ct);
        else if (x.SecretEnv is not null || x.SecretFile is not null) throw new CliException(ExitCodes.Usage, "NO_SECRET_TAKEN", $"{x.Operation} takes no secret.");
        // F10 (field test 2026-12-22): a change that takes a body is not sent without one (say what it takes); a read is sent with an empty one, whose fields
        // may all be optional (an export's status), and a refusal names the body the operation takes (below).
        if (body is null && !Flag(op["upload"]) && Text(op["body"]) is { Length: > 2 } shape && shape != "{}")
        {
            if (change) throw new CliException(ExitCodes.Usage, "MISSING_BODY", $"{Commands.Safe(op["name"])} takes a body: {Commands.Safe(op["body"])}. Give it with --data @body.json (or --data '{{…}}'); nothing was sent.",
                $"ino console describe {x.Operation}");
            body = [];
        }
        if (body is not null) envelope["body"] = body;

        // Approving or rejecting someone's work is asked about, as `ino campaigns approve` does.
        if (Text(op["needs"]) == "campaigns:approve" && body is not null && Text(body["action"]) is "approve" or "reject" && !x.Yes)
        {
            if (!ctx.InputIsTerminal) throw new CliException(ExitCodes.Usage, "CONFIRM", "Approving and rejecting are asked about; add --yes to do it without a question. Nothing was done.");
            ctx.Err.Write($"{Commands.Safe(body!["action"])} with {x.Operation}? (y/N) ");
            if ((ctx.In.ReadLine() ?? "").Trim().ToLowerInvariant() is not ("y" or "yes")) throw new CliException(ExitCodes.Usage, "CANCELLED", "Nothing was done.");
        }

        var key = change ? x.IdempotencyKey ?? Guid.NewGuid().ToString("D") : null;
        (int Status, string Type, byte[] Bytes) answer;
        try { answer = await InoLogin.ConsoleAsync(ctx, profile, target, HttpMethod.Post, "/" + Uri.EscapeDataString(x.Operation), envelope, key, change, ct); }
        catch (CliException e) when (e.Code is "INVALID_REQUEST" or "INVALID_QUERY" && Shape(op, e.Code) is { } what)
        {
            // F10, F11: the engine refused the body or the filters without naming the field; say what the operation takes, from its own table.
            throw new CliException(e.ExitCode, e.Code, e.Message.StartsWith("Ino refused this:", StringComparison.Ordinal) ? $"Ino refused the {what}{(change ? "; nothing was changed" : "")}." : e.Message,
                Shape(op, e.Code, full: true) + (e.Hint is null ? "" : " Answer: " + e.Hint));
        }
        catch (Exception e) when (change && (e is HttpRequestException || e is TaskCanceledException && !ct.IsCancellationRequested))
        { throw new CliException(ExitCodes.Network, "UNCERTAIN", "Ino did not confirm. Look at the current state before running it again.", $"The same try again: --idempotency-key {key}"); }

        var json = answer.Type.StartsWith("application/json", StringComparison.OrdinalIgnoreCase);
        if (x.Output is not null)
        {
            WriteFile(ctx, x.Operation, x.Output, json ? Encoding.UTF8.GetBytes(JsonNode.Parse(answer.Bytes)!.ToJsonString(Pretty) + "\n") : answer.Bytes, output == "secret" && json);
            var note = $"{x.Operation}: done; the answer is in {x.Output} (mode 0600).{(output == "secret" ? " It holds a secret that is not shown again: keep it out of version control." : "")}";
            ctx.Out.WriteLine(x.AsJson ? new JsonObject { ["operation"] = x.Operation, ["file"] = x.Output }.ToJsonString() : note);
            return;
        }
        if (answer.Bytes.Length == 0) { ctx.Out.WriteLine(x.AsJson ? "{}" : $"{x.Operation}: done."); return; }
        if (!json) throw new CliException(ExitCodes.Usage, "NO_OUTPUT", "The answer is a file. Run it again with --output <new file>.");
        var node = JsonNode.Parse(answer.Bytes);
        ctx.Out.WriteLine(x.AsJson ? node?.ToJsonString() : node?.ToJsonString(Pretty));
    }

    /// <summary>F10, F11: what an operation takes, from the engine's table: its body for a refused body, its filters (with an example) for refused filters.</summary>
    static string? Shape(JsonObject op, string code, bool full = false)
    {
        var name = Commands.Safe(op["name"]);
        if (code == "INVALID_QUERY" && Text(op["query"]) is { Length: > 0 } query)
            return full ? $"{name} takes these filters: {Commands.Safe(op["query"])}. Example: ino console run {name}{string.Concat(Params(op).Select(p => $" {p}=<{p}>"))} {query.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries)[0].Trim()}=…" : "filters";
        if (code == "INVALID_REQUEST" && Text(op["body"]) is { Length: > 2 })
            return full ? $"{name} takes exactly this body: {Commands.Safe(op["body"])}. See `ino console describe {name}`." : "body";
        return null;
    }

    static async Task<JsonObject> WithSecretAsync(CliContext ctx, string profile, InoLogin.Target target, JsonObject op, string path, JsonObject body, Options x, CancellationToken ct)
    {
        var parts = path.Split('.');
        var at = body;
        foreach (var part in parts[..^1])
        {
            if (at[part] is null) at[part] = new JsonObject();
            at = at[part] as JsonObject ?? throw new CliException(ExitCodes.Usage, "BAD_BODY", $"{part} is an object.");
        }
        if (at[parts[^1]] is not null)
            throw new CliException(ExitCodes.Usage, "SECRET_IN_DATA", $"Take \"{parts[^1]}\" out of --data: it is asked for, or comes from --secret-env or --secret-file. Nothing was done.");
        string? secret = null;
        if (x.SecretEnv is not null || x.SecretFile is not null)
            secret = TransportSeal.ReadKey(x.SecretEnv, x.SecretFile, ctx.Err, n => ctx.Env.TryGetValue(n, out var v) && !string.IsNullOrEmpty(v) ? v : Environment.GetEnvironmentVariable(n));
        else if (ctx.InputIsTerminal)
        {
            ctx.Err.Write($"{Commands.Safe(op["name"])}: {parts[^1]} (not shown; leave it empty to send none): ");
            secret = ctx.ReadHidden();
        }
        if (string.IsNullOrEmpty(secret)) return body;
        if (Text(op["secretKey"]) is not { Length: > 0 } keyOperation) { at[parts[^1]] = secret; return body; }
        var (_, _, bytes) = await InoLogin.ConsoleAsync(ctx, profile, target, HttpMethod.Post, "/" + Uri.EscapeDataString(keyOperation), [], null, change: false, ct);
        var tk = JsonNode.Parse(bytes);
        try { at[parts[^1]] = TransportSeal.Seal(Text(tk?["kid"]), Text(tk?["publicKey"]), secret); }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or FormatException)
        { throw new CliException(ExitCodes.Business, "BAD_TRANSPORT_KEY", "Ino's transport key could not be used; nothing was sent."); }
        return body;
    }

    static void WriteFile(CliContext ctx, string operation, string file, byte[] bytes, bool secret)
    {
        var opts = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try { using var fs = new FileStream(file, opts); fs.Write(bytes); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The change is made: a secret that reached nowhere is lost, so it goes to stderr once (as `ino keys create` does).
            if (secret) ctx.Err.WriteLine($"The answer, shown once:\n{Encoding.UTF8.GetString(bytes)}");
            throw new CliException(ExitCodes.Business, "FILE_NOT_WRITTEN", $"It was done, but {file} could not be written ({e.Message}).",
                operation == "cards.create-batch" ? "The codes of this batch are lost. Withdraw it (ino console run cards.batches, then cards.cancel-batch) and make a new one." : null);
        }
    }
}
