using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Ino.Cli;

/// <summary>
/// MCP/CLI P1 (`ino test run`, docs/MCP_CLI.md §8): acceptance scenarios of a setup folder (tests/*.yaml), run against a TEST firm with the
/// channel profile's signed calls. A scenario is a list of steps; each step calls one channel operation with a body, checks values in the answer
/// and may keep some for later steps:
/// <code>
/// name: Earn on a first order
/// steps:
///   - call: customer.create
///     body: { customerId: "uat-${run}-1", firstName: Avery, lastName: Collins }
///   - call: transaction.create
///     body: { customerId: "uat-${run}-1", transactionId: "uat-${run}-t1", totalAmount: 120 }
///     expect: { status: 200, data.pointsEarned: 120 }
///     save: { tx: data.transactionId }
/// </code>
/// <c>${run}</c> is new on every run (fresh members each time), <c>${digits}</c> is it as 8 digits (phone numbers), <c>${uuid}</c> is a new GUID
/// where it is written; <c>${name}</c> is a value an earlier step saved. A step without a requestId gets a new one.
/// </summary>
public static partial class TestRun
{
    public sealed record StepResult(int Index, string Operation, int Status, bool Passed, IReadOnlyList<string> Problems);
    public sealed record ScenarioResult(string File, string Name, bool Passed, IReadOnlyList<StepResult> Steps);

    const int MaxScenarios = 200, MaxSteps = 50;

    public static List<string> Files(string dir)
    {
        if (File.Exists(dir)) return [dir];
        if (!Directory.Exists(dir)) throw new CliException(ExitCodes.Usage, "NO_TESTS", $"{dir} is not a folder of scenarios (tests/*.yaml).");
        var files = Directory.EnumerateFiles(dir, "*.yaml").Concat(Directory.EnumerateFiles(dir, "*.yml")).Order(StringComparer.Ordinal).ToList();
        if (files.Count == 0) throw new CliException(ExitCodes.Usage, "NO_TESTS", $"{dir} has no scenarios (*.yaml).");
        if (files.Count > MaxScenarios) throw new CliException(ExitCodes.Usage, "TOO_MANY", $"At most {MaxScenarios} scenarios at a time.");
        return files;
    }

    public static async Task<ScenarioResult> RunAsync(string file, string run, Func<string, JsonObject?, CancellationToken, Task<ChannelResponse>> call, CancellationToken ct)
    {
        var doc = SetupPlan.Load(file) as Dictionary<string, object?> ?? throw Bad(file, "is not a mapping");
        var name = (doc.GetValueOrDefault("name") as SetupPlan.Scalar)?.Text ?? Path.GetFileNameWithoutExtension(file);
        if (doc.GetValueOrDefault("steps") is not List<object?> { Count: > 0 } steps) throw Bad(file, "has no steps");
        if (steps.Count > MaxSteps) throw Bad(file, $"has more than {MaxSteps} steps");
        // E2E TR K3: ${digits} (the run as 8 digits, for phone numbers: "+90555${digits}") and ${uuid} (a new GUID wherever it is written).
        var digits = (Math.Abs((long)StringComparer.Ordinal.GetHashCode(run + file)) % 100_000_000).ToString("D8", System.Globalization.CultureInfo.InvariantCulture);
        var vars = new Dictionary<string, string>(StringComparer.Ordinal) { ["run"] = run, ["digits"] = digits };
        var results = new List<StepResult>();
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i] is not Dictionary<string, object?> step) throw Bad(file, $"step {i + 1} is not a mapping");
            var op = (step.GetValueOrDefault("call") as SetupPlan.Scalar)?.Text ?? throw Bad(file, $"step {i + 1} has no call");
            if (Catalog.Find(op) is null) throw Bad(file, $"step {i + 1} calls {op}, which is not a channel operation (see `ino api list`)");
            var body = step.GetValueOrDefault("body") is { } b ? Json(b, vars) as JsonObject ?? throw Bad(file, $"step {i + 1}: body must be a mapping") : null;
            // Every channel call needs a requestId (its idempotency key); a step that does not set one gets a new GUID.
            body ??= [];
            if (!body.ContainsKey("requestId")) body["requestId"] = Guid.NewGuid().ToString();
            ChannelResponse res;
            try { res = await call(op, body, ct); }
            catch (CliException e) { results.Add(new StepResult(i + 1, op, 0, false, [e.Message])); break; }
            var problems = new List<string>();
            if (step.GetValueOrDefault("expect") is Dictionary<string, object?> expect)
                foreach (var (path, want) in expect)
                {
                    var expected = Json(want, vars);
                    JsonNode? actual = path switch
                    {
                        "status" => JsonValue.Create(res.Status),
                        "responseCode" => ChannelClient.ResponseCodeOf(res.Body) is { } rc ? JsonValue.Create(rc) : null,
                        _ => Read(res.Body, path),
                    };
                    if (!Same(expected, actual)) problems.Add($"{path}: expected {Show(expected)}, got {Show(actual)}");
                }
            else if (res.Status is < 200 or >= 300 || ChannelClient.ResponseCodeOf(res.Body) is { } code && code != "SUCCESS")
                problems.Add($"the call failed: HTTP {res.Status} {ChannelClient.ResponseCodeOf(res.Body)}");
            if (step.GetValueOrDefault("save") is Dictionary<string, object?> save)
                foreach (var (key, from) in save)
                {
                    if (!VarName().IsMatch(key)) throw Bad(file, $"step {i + 1}: '{key}' is not a valid name to save");
                    if (Read(res.Body, (from as SetupPlan.Scalar)?.Text ?? "") is { } v) vars[key] = v is JsonValue jv && jv.GetValueKind() == JsonValueKind.String ? jv.GetValue<string>() : v.ToJsonString();
                    else problems.Add($"save {key}: the answer has no {(from as SetupPlan.Scalar)?.Text}");
                }
            results.Add(new StepResult(i + 1, op, res.Status, problems.Count == 0, problems));
            if (problems.Count > 0) break;                  // later steps depend on this one
        }
        return new ScenarioResult(Path.GetFileName(file), name, results.Count == steps.Count && results.All(r => r.Passed), results);
    }

    /// <summary>A short id new on every run: members and orders of one run never collide with another's.</summary>
    public static string NewRunId() => "uat" + DateTimeOffset.UtcNow.ToString("MMddHHmmss", CultureInfo.InvariantCulture) + Random.Shared.Next(100, 999);

    /// <summary>YAML as written → JSON: plain true/false/null/numbers are typed, quoted text stays text; ${name} is replaced inside text.</summary>
    internal static JsonNode? Json(object? v, IReadOnlyDictionary<string, string> vars) => v switch
    {
        null => null,
        Dictionary<string, object?> m => new JsonObject(m.Select(kv => KeyValuePair.Create(kv.Key, Json(kv.Value, vars)))),
        List<object?> l => new JsonArray(l.Select(x => Json(x, vars)).ToArray()),
        SetupPlan.Scalar { Plain: true, Text: "null" or "~" or "" } => null,
        SetupPlan.Scalar { Plain: true, Text: "true" } => JsonValue.Create(true),
        SetupPlan.Scalar { Plain: true, Text: "false" } => JsonValue.Create(false),
        SetupPlan.Scalar { Plain: true } s when decimal.TryParse(s.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => JsonValue.Create(d),
        SetupPlan.Scalar s => JsonValue.Create(Substitute(s.Text, vars)),
        _ => throw new CliException(ExitCodes.Usage, "BAD_VALUE", "A scenario value could not be read."),
    };

    static string Substitute(string text, IReadOnlyDictionary<string, string> vars) =>
        VarRef().Replace(text, m => m.Groups[1].Value == "uuid" ? Guid.NewGuid().ToString() : vars.TryGetValue(m.Groups[1].Value, out var v) ? v : throw new CliException(ExitCodes.Usage, "UNKNOWN_VALUE", $"${{{m.Groups[1].Value}}} is not saved by an earlier step."));

    /// <summary>data.items.0.points: property names match without case (the engine's answers use either), numbers index lists.</summary>
    internal static JsonNode? Read(JsonNode? node, string path)
    {
        foreach (var part in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            node = node switch
            {
                JsonObject o => o.FirstOrDefault(kv => string.Equals(kv.Key, part, StringComparison.OrdinalIgnoreCase)).Value,
                JsonArray a when int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var i) && i < a.Count => a[i],
                _ => null,
            };
            if (node is null) return null;
        }
        return node;
    }

    internal static bool Same(JsonNode? expected, JsonNode? actual)
    {
        if (expected is null) return actual is null;
        if (actual is null) return false;
        if (expected is JsonValue e && actual is JsonValue a)
        {
            if (e.GetValueKind() == JsonValueKind.Number && a.GetValueKind() == JsonValueKind.Number)
                return decimal.Parse(e.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture) == decimal.Parse(a.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);
            if (e.GetValueKind() == JsonValueKind.String && a.GetValueKind() == JsonValueKind.Number)      // "120" written quoted
                return decimal.TryParse(e.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                    && d == decimal.Parse(a.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);
        }
        return JsonNode.DeepEquals(expected, actual);
    }

    static string Show(JsonNode? n)
    {
        var s = n?.ToJsonString() ?? "nothing";
        return s.Length > 120 ? s[..117] + "..." : s;
    }

    static CliException Bad(string file, string what) => new(ExitCodes.Usage, "BAD_SCENARIO", $"{Path.GetFileName(file)} {what}.");

    [GeneratedRegex(@"\$\{([A-Za-z_][A-Za-z0-9_]{0,40})\}")] private static partial Regex VarRef();
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,40}$")] private static partial Regex VarName();
}
