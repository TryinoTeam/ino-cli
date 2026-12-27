using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Ino.Cli.Tests;

/// <summary>`ino console list / describe / run`: Ino Console's operations from the command line.</summary>
public class ConsoleCommandTests
{
    static string Jwt(object claims) => "e30." + Convert.ToBase64String(Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(claims))).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".sig";
    static readonly RSA Key = RSA.Create(2048);

    const string Catalog = """
        {"environment":"test","operations":[
          {"name":"campaigns.get","title":"One campaign","change":false,"params":["id"],"query":null,"body":null,"secret":null,"output":null},
          {"name":"campaigns.decide","title":"Decide","change":true,"params":["id"],"body":"{action}","needs":"campaigns:approve","aiNote":"An AI client may only: submit."},
          {"name":"vouchers.list","title":"Voucher\u001b[31m batches","change":false,"params":[],"query":"status","body":null},
          {"name":"vouchers.export","title":"Export","change":false,"params":["id"],"body":"{status}","output":"file"},
          {"name":"keys.create","title":"Create an API key","change":true,"params":[],"body":"{name}","output":"secret"},
          {"name":"credentials.create","title":"Add a credential","change":true,"params":[],"body":"{name}","secret":"secret","secretKey":"credentials.transport-key"},
          {"name":"catalog-connector.test","title":"Try","change":false,"params":[],"body":"{connection{}}","secret":"connection.password","secretKey":"credentials.transport-key"},
          {"name":"games.picture-upload","title":"Upload","change":true,"params":["code"],"body":"the picture file","upload":true},
          {"name":"pictures.upload","title":"Upload","change":true,"params":[],"body":"the picture file","upload":true},
          {"name":"campaigns.check","title":"Check a draft","change":false,"params":[],"body":"{campaign, timeZone}"},
          {"name":"members.c360","title":"Customer 360","change":false,"params":["id","part"],"query":"order","body":null,"choices":{"part":["wallet","profile"]}}],
         "consoleOnly":{"/api/users/role":"Giving a role stays with a person."}}
        """;

    sealed class Fake(string env)
    {
        public readonly List<(string Operation, JsonNode Body, string? Key)> Runs = [];
        public Func<string, HttpResponseMessage?> Answer = _ => null;
        public RouteHandler Handler => new((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/oauth/token")
                return RouteHandler.Json($$"""{"access_token":"{{Jwt(new { ino_tenant = "tabc1234", ino_env = env, name = "Dana Whitlock", scope = "console:read console:write", exp = 1900000000 })}}","refresh_token":"rt-1"}""");
            if (path == "/t/tabc1234/.well-known/oauth-protected-resource")
                return RouteHandler.Json(env == "test" ? """{"scopes_supported":["docs:read","integration:write","console:read","console:write"]}""" : """{"scopes_supported":["docs:read","console:read"]}""");
            const string at = "/t/tabc1234/manage/v1/console";
            if (path == at && req.Method == HttpMethod.Get) return RouteHandler.Json(Catalog);
            if (!path.StartsWith(at + "/", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NotFound);
            var op = path[(at.Length + 1)..];
            if (op == "credentials.transport-key") return RouteHandler.Json($$"""{"kid":"0f5f0e9e-6f0a-4b55-9a3e-3b1a0c8c1d11","publicKey":"{{Convert.ToBase64String(Key.ExportSubjectPublicKeyInfo())}}"}""");
            Runs.Add((op, JsonNode.Parse(body)!, req.Headers.TryGetValues("Idempotency-Key", out var k) ? k.Single() : null));
            return Answer(op) ?? RouteHandler.Json("""{"ok":true,"name":"Yaz\u001b[31m"}""");
        });
        public string AskedScopes = "";
        public Func<Uri, Task> Browser => url =>
        {
            AskedScopes = System.Web.HttpUtility.ParseQueryString(url.Query)["scope"]!;
            var q = System.Web.HttpUtility.ParseQueryString(url.Query);
            _ = Task.Run(async () => { using var c = new HttpClient(); await c.GetAsync($"{q["redirect_uri"]}?code=code-1&state={q["state"]}"); });
            return Task.CompletedTask;
        };
    }

    static async Task<(Harness H, Fake F)> SignedIn(string env = "test")
    {
        var h = new Harness();
        var f = new Fake(env);
        h.Browser = f.Browser; h.Auth = f.Handler;
        await h.AddProfile();
        var login = await h.Run("--profile", "dev", "login", "--scopes", ConsoleOps.Login);
        Assert.True(login.Code == ExitCodes.Ok, login.Err);
        return (h, f);
    }

    static Task<(int Code, string Out, string Err)> Run(Harness h, params string[] args) => h.Run(["--profile", "dev", "console", .. args]);

    [Fact]
    public async Task The_list_and_the_description_show_what_there_is_with_control_characters_made_harmless()
    {
        var (h, _) = await SignedIn();
        using var hh = h;
        var all = await Run(h, "list");
        Assert.True(all.Code == ExitCodes.Ok, all.Err);
        Assert.Contains("vouchers.list", all.Out);
        Assert.Contains("only in Ino Console", all.Out);
        Assert.DoesNotContain("\u001b", all.Out);
        var area = await Run(h, "list", "vouchers");
        Assert.DoesNotContain("campaigns.get", area.Out);
        Assert.Equal(ExitCodes.NotFound, (await Run(h, "list", "nothing")).Code);
        var one = await Run(h, "describe", "credentials.create");
        Assert.Contains("--secret-env", one.Out);
        Assert.Contains("console:write", one.Out);
        Assert.Equal(ExitCodes.NotFound, (await Run(h, "describe", "users.role")).Code);
    }

    [Fact]
    public async Task A_run_puts_values_filters_and_body_where_they_belong()
    {
        var (h, f) = await SignedIn();
        using var hh = h;
        var r = await Run(h, "run", "campaigns.get", "id=x=1");
        Assert.True(r.Code == ExitCodes.Ok, r.Err);
        Assert.DoesNotContain("\u001b", r.Out);
        Assert.Equal("x=1", f.Runs[0].Body["params"]!["id"]!.ToString());
        Assert.Null(f.Runs[0].Key);
        Assert.Equal(ExitCodes.Ok, (await Run(h, "run", "vouchers.list", "status=ACTIVE")).Code);
        Assert.Equal("ACTIVE", f.Runs[1].Body["query"]!["status"]!.ToString());
        Assert.Equal(ExitCodes.Usage, (await Run(h, "run", "campaigns.get")).Code);
        Assert.Equal(ExitCodes.Usage, (await Run(h, "run", "campaigns.get", "x1")).Code);
        Assert.Equal(2, f.Runs.Count);
    }

    [Fact]
    public async Task A_refusal_shows_the_engines_sentence_and_the_rest_of_its_answer()
    {
        var (h, f) = await SignedIn();
        using var hh = h;
        f.Answer = _ => RouteHandler.Json("""{"error":"confirm","error_description":"Confirm the currency.","confirm":["currency"]}""", HttpStatusCode.Conflict);
        var r = await Run(h, "run", "vouchers.list");
        Assert.Equal(ExitCodes.Conflict, r.Code);
        Assert.Contains("Confirm the currency.", r.Err);
        Assert.Contains("currency\"]", r.Err);
        Assert.DoesNotContain("\\u0022", r.Err);                                  // F23: readable, not escaped JSON
        f.Answer = _ => RouteHandler.Json("""{"error":"forbidden"}""", HttpStatusCode.Forbidden);
        r = await Run(h, "run", "vouchers.list");
        Assert.Equal(ExitCodes.Auth, r.Code);
        Assert.Contains("role", r.Err);
        f.Answer = _ => throw new HttpRequestException("reset");
        r = await Run(h, "run", "campaigns.decide", "id=1", "-d", """{"action":"submit"}""");
        Assert.Equal(ExitCodes.Network, r.Code);
        Assert.Contains(f.Runs[^1].Key!, r.Err);
    }

    [Fact]
    public async Task A_secret_is_sealed_never_taken_from_the_body_and_an_answer_with_one_goes_to_a_file()
    {
        var (h, f) = await SignedIn();
        using var hh = h;
        h.Env["MY_SECRET"] = "pk-very-secret-1";
        Assert.Equal(ExitCodes.Usage, (await Run(h, "run", "credentials.create", "-d", """{"name":"x","secret":"pk-very-secret-1"}""")).Code);
        Assert.Empty(f.Runs);
        var r = await Run(h, "run", "credentials.create", "-d", """{"name":"x"}""", "--secret-env", "MY_SECRET");
        Assert.True(r.Code == ExitCodes.Ok, r.Err);
        var sent = f.Runs.Single().Body;
        Assert.DoesNotContain("pk-very-secret-1", sent.ToJsonString());
        Assert.Equal("0f5f0e9e-6f0a-4b55-9a3e-3b1a0c8c1d11", sent["body"]!["secret"]!["kid"]!.ToString());
        Assert.Equal(ExitCodes.Ok, (await Run(h, "run", "catalog-connector.test", "-d", """{"connection":{"host":"h"}}""", "--secret-env", "MY_SECRET")).Code);
        Assert.NotNull(f.Runs[^1].Body["body"]!["connection"]!["password"]!["ct"]);

        var before = f.Runs.Count;
        Assert.Equal(ExitCodes.Usage, (await Run(h, "run", "keys.create", "-d", """{"name":"till"}""")).Code);
        Assert.Equal(before, f.Runs.Count);   // nothing is made whose secret could be lost
        f.Answer = _ => RouteHandler.Json("""{"secret":"shown-once-42"}""");
        var file = Path.Combine(h.Dir, "key.json");
        r = await Run(h, "run", "keys.create", "-d", """{"name":"till"}""", "-o", file);
        Assert.True(r.Code == ExitCodes.Ok, r.Err);
        Assert.DoesNotContain("shown-once-42", r.Out + r.Err);
        Assert.Contains("shown-once-42", File.ReadAllText(file));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        Assert.Equal(ExitCodes.Usage, (await Run(h, "run", "keys.create", "-d", "{}", "-o", file)).Code);
        Assert.Contains("shown-once-42", File.ReadAllText(file));
    }

    [Theory]
    [InlineData("test", "integration:write")]
    [InlineData("live", "integration:write:live")]
    public async Task A_full_sign_in_asks_for_what_the_environment_has(string env, string write)
    {
        var (h, f) = await SignedIn(env);
        using var hh = h;
        var r = await h.Run("--profile", "dev", "login", "--full");
        Assert.True(r.Code == ExitCodes.Ok, r.Err);
        var asked = f.AskedScopes.Split(' ');
        Assert.Contains(write, asked);
        Assert.Contains("console:write", asked);
        Assert.DoesNotContain("members:profile", asked);
        Assert.Equal(ExitCodes.Usage, (await h.Run("--profile", "dev", "login", "--full", "--scopes", "docs:read")).Code);
    }

    [Fact]
    public async Task Files_go_both_ways()
    {
        var (h, f) = await SignedIn();
        using var hh = h;
        Assert.Equal(ExitCodes.Usage, (await Run(h, "run", "vouchers.export", "id=1")).Code);
        f.Answer = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("code\nA-1\n", Encoding.UTF8, "text/csv") };
        var csv = Path.Combine(h.Dir, "codes.csv");
        Assert.Equal(ExitCodes.Ok, (await Run(h, "run", "vouchers.export", "id=1", "-o", csv)).Code);
        Assert.Equal("code\nA-1\n", File.ReadAllText(csv));
        f.Answer = _ => null;
        var picture = Path.Combine(h.Dir, "p.png");
        File.WriteAllBytes(picture, [1, 2, 3]);
        Assert.Equal(ExitCodes.Ok, (await Run(h, "run", "games.picture-upload", "code=wheel", "--file", picture)).Code);
        Assert.Equal("AQID", f.Runs[^1].Body["file"]!.ToString());
        Assert.False(f.Runs[^1].Body.AsObject().ContainsKey("fileName"));
        Assert.Equal(ExitCodes.Ok, (await Run(h, "run", "pictures.upload", "--file", picture)).Code);
        Assert.Equal(Path.GetFileName(picture), f.Runs[^1].Body["fileName"]!.ToString());
    }

    [Fact]
    public async Task Approving_and_changing_a_live_firm_are_asked_about_reading_is_not()
    {
        var (h, f) = await SignedIn();
        using (h)
        {
            Assert.Equal(ExitCodes.Usage, (await Run(h, "run", "campaigns.decide", "id=1", "-d", """{"action":"approve"}""")).Code);
            Assert.Empty(f.Runs);
            Assert.Equal(ExitCodes.Ok, (await Run(h, "run", "campaigns.decide", "id=1", "-d", """{"action":"submit"}""")).Code);
            Assert.Equal(ExitCodes.Ok, (await Run(h, "run", "campaigns.decide", "id=1", "-d", """{"action":"approve"}""", "--yes")).Code);
        }
        (h, f) = await SignedIn("live");
        using (h)
        {
            Assert.Equal(ExitCodes.Ok, (await Run(h, "run", "vouchers.list")).Code);
            Assert.Equal(ExitCodes.Usage, (await Run(h, "run", "campaigns.decide", "id=1", "-d", """{"action":"submit"}""")).Code);
            Assert.Single(f.Runs);
            Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "--live-firm", "tabc1234", "console", "run", "campaigns.decide", "id=1", "-d", """{"action":"submit"}""")).Code);
        }
    }

    // F7 (field test 2026-12-22): the firewall's refusal was reported as "your role does not allow this".
    static HttpResponseMessage FromFirewall(string body, string type = "text/html")
    {
        var r = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent(body, Encoding.UTF8, type) };
        r.Headers.TryAddWithoutValidation("x-azure-ref", "20261222T1800Z-abc123");
        return r;
    }

    [Fact]
    public async Task F10_F11_F17_a_refused_body_or_filter_names_what_the_operation_takes()
    {
        var (h, f) = await SignedIn();
        using var hh = h;
        // A change that takes a body is not sent without one.
        var runs = f.Runs.Count;
        var r = await Run(h, "run", "campaigns.decide", "id=1");
        Assert.Equal(ExitCodes.Usage, r.Code);
        Assert.Contains("takes a body: {action}", r.Err);
        Assert.Equal(runs, f.Runs.Count);
        // A read goes with an empty body; the engine's bare refusal comes back with the body the operation takes.
        f.Answer = op => op == "campaigns.check" ? RouteHandler.Json("""{"error":"invalid_request"}""", HttpStatusCode.BadRequest) : null;
        r = await Run(h, "run", "campaigns.check");
        Assert.Equal("{}", f.Runs[^1].Body["body"]!.ToJsonString());
        Assert.Contains("Ino refused the body.", r.Err);
        Assert.Contains("campaigns.check takes exactly this body: {campaign, timeZone}", r.Err);
        // Filters: the same, with an example.
        f.Answer = op => op == "vouchers.list" ? RouteHandler.Json("""{"error":"invalid_query"}""", HttpStatusCode.BadRequest) : null;
        r = await Run(h, "run", "vouchers.list", "state=x");
        Assert.Contains("Ino refused the filters.", r.Err);
        Assert.Contains("vouchers.list takes these filters: status. Example: ino console run vouchers.list status=…", r.Err);
        // The engine's own sentence stays when it has one.
        f.Answer = _ => RouteHandler.Json("""{"error":"invalid_request","error_description":"The rule is not valid JSON."}""", HttpStatusCode.BadRequest);
        r = await Run(h, "run", "campaigns.check", "-d", """{"campaign":{}}""");
        Assert.Contains("The rule is not valid JSON.", r.Err);
        // F17: the values a param may take are in the description.
        var d = await Run(h, "describe", "members.c360");
        Assert.Contains("part is one of: profile, wallet", d.Out);
    }

    [Fact]
    public async Task A_firewall_refusal_is_named_as_such_with_its_reference_and_its_own_exit_code()
    {
        var (h, f) = await SignedIn();
        using var hh = h;
        f.Answer = _ => FromFirewall("""{"error":"blocked_by_firewall","error_description":"A firewall in front of Ino refused this request before it reached Ino.","reference":"20261222T1800Z-abc123"}""");
        var (code, _, err) = await Run(h, "run", "campaigns.get", "id=1");
        Assert.Equal(ExitCodes.Blocked, code);
        Assert.Contains("firewall", err);
        Assert.Contains("20261222T1800Z-abc123", err);
        Assert.DoesNotContain("does not allow", err);

        var (c2, o2, _) = await h.Run("--json", "--profile", "dev", "console", "run", "campaigns.get", "id=1");
        Assert.Equal(ExitCodes.Blocked, c2);
        Assert.Contains("BLOCKED_BY_FIREWALL", o2 + (await h.Run("--json", "--profile", "dev", "console", "run", "campaigns.get", "id=1")).Err);

        // An older policy: an empty 403 with Front Door's reference is not called a missing role either.
        f.Answer = _ => FromFirewall("");
        var (c3, _, e3) = await Run(h, "run", "campaigns.get", "id=1");
        Assert.Equal(ExitCodes.Auth, c3);
        Assert.Contains("firewall", e3);
        Assert.Contains("20261222T1800Z-abc123", e3);

        // Ino's own refusal is still Ino's.
        f.Answer = _ => RouteHandler.Json("""{"error":"forbidden","error_description":"Your role does not allow this."}""", HttpStatusCode.Forbidden);
        var (c4, _, e4) = await Run(h, "run", "campaigns.get", "id=1");
        Assert.Equal(ExitCodes.Auth, c4);
        Assert.Contains("Your role does not allow this.", e4);
        Assert.DoesNotContain("firewall", e4);
    }
}
