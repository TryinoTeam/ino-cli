using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Ino.Cli.Tests;

/// <summary>
/// Ino Console K2.1b2 (docs/INO_CONSOLE_LOG.md, Kapı T S2): `ino login --base-url https://&lt;api&gt;/o/&lt;organization&gt;` and `ino org …` against a fake
/// Ino Auth and My Ino. The organization sign-in is a normal profile; its saved token is bound to the organization and never used for a tenant.
/// </summary>
public class OrganizationLoginTests
{
    const string Base = "https://engine.example.test/o/harbor-lane";
    const string Env = "t7k2m9x4";
    const string Person = "3f2c1b9e-4d5a-4e6f-8a7b-9c0d1e2f3a4b";

    static string Jwt(object claims) => "e30." + Convert.ToBase64String(Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(claims))).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".sig";

    sealed class FakeMyIno
    {
        public string? Challenge;
        public readonly List<string> Calls = [];
        public readonly List<string> Bodies = [];
        public readonly List<string> Revoked = [];
        public int Refreshes;
        public static readonly string Token = Jwt(new { ino_org = "harbor-lane", ino_org_id = "aaaaaaaa-0000-0000-0000-000000000001", name = "Dana Whitfield",
            oid = "11111111-2222-3333-4444-555555555555", scope = "offline_access org:admin", exp = 1900000000 });

        public RouteHandler Handler => new((req, body) =>
        {
            var form = System.Web.HttpUtility.ParseQueryString(Encoding.UTF8.GetString(body));
            switch (req.RequestUri!.AbsolutePath)
            {
                case "/oauth/token" when form["grant_type"] == "authorization_code":
                    var expected = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"] ?? ""))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                    return expected == Challenge ? RouteHandler.Json($$"""{"access_token":"{{Token}}","refresh_token":"rt-0"}""") : RouteHandler.Json("""{"error":"invalid_grant"}""", HttpStatusCode.BadRequest);
                case "/oauth/token":
                    if (form["refresh_token"] != $"rt-{Refreshes}") return RouteHandler.Json("""{"error":"invalid_grant"}""", HttpStatusCode.BadRequest);
                    Refreshes++;
                    return RouteHandler.Json($$"""{"access_token":"{{Token}}","refresh_token":"rt-{{Refreshes}}"}""");
                case "/oauth/revoke":
                    Revoked.Add(form["token"]!);
                    return new HttpResponseMessage(HttpStatusCode.OK);
                case var path when path.StartsWith("/o/harbor-lane/v1/", StringComparison.Ordinal):
                    if (req.Headers.Authorization?.Parameter != Token) return RouteHandler.Json("""{"error":"invalid_token"}""", HttpStatusCode.Unauthorized);
                    var rest = path["/o/harbor-lane/v1/".Length..] + req.RequestUri.Query;
                    Calls.Add($"{req.Method} {rest}");
                    if (body.Length > 0) Bodies.Add(Encoding.UTF8.GetString(body));
                    return rest switch
                    {
                        "me" => RouteHandler.Json("""{"organization":{"slug":"harbor-lane","name":"Harbor Lane Outfitters"},"you":{"objectId":"11111111-2222-3333-4444-555555555555","name":"Dana Whitfield"},"roles":["OrganizationAdmin"]}"""),
                        "notices?days=1" => RouteHandler.Json($$"""{"notices":[],"newCount":2,"cursor":{"{{Env}}":7},"unavailable":[]}"""),
                        "notices?days=30" => RouteHandler.Json($$"""{"notices":[{"environment":"{{Env}}","environmentName":"harbor-prod","id":7,"at":"2026-12-03T10:00:00Z","action":"role.grant","role":"ProgramAdmin","actor":{"objectId":"33333333-0000-0000-0000-000000000003","name":"Ben Carter"},"person":{"objectId":"33333333-0000-0000-0000-000000000003","name":"Ben Carter"},"self":true,"yours":false,"new":true}],"newCount":1,"cursor":{"{{Env}}":7},"unavailable":["tdown001"]}"""),
                        "notices/seen" => RouteHandler.Json($$"""{"marked":["{{Env}}"],"unavailable":[]}"""),
                        _ when rest.StartsWith($"environments/{Env}/me/roles/", StringComparison.Ordinal) => RouteHandler.Json($$"""{"personId":"{{Person}}","changed":true}"""),
                        "environments" => RouteHandler.Json($$"""[{"code":"{{Env}}","name":"harbor-prod","companyName":"Harbor Lane","environment":"live","status":"active","manageable":true}]"""),
                        _ when rest == $"environments/{Env}/people" && req.Method == HttpMethod.Get =>
                            RouteHandler.Json($$"""[{"id":"{{Person}}","objectId":"22222222-0000-0000-0000-000000000002","displayName":"Riley Morgan","active":true,"roles":["ProgramAdmin"]}]"""),
                        _ when rest == $"environments/{Env}/people" => RouteHandler.Json($$"""{"personId":"{{Person}}"}"""),
                        _ when rest.StartsWith($"environments/{Env}/changes", StringComparison.Ordinal) =>
                            RouteHandler.Json($$"""[{"id":1,"at":"2026-12-03T10:00:00Z","actorKind":"organization_admin","actor":"org-admin:11111111-2222-3333-4444-555555555555","action":"role.grant","personId":"{{Person}}","role":"ProgramAdmin"}]"""),
                        _ when rest.StartsWith("environments/tzzzz999", StringComparison.Ordinal) =>
                            RouteHandler.Json("""{"error":"environment_not_found","message":"No such environment in this organization that My Ino can manage."}""", HttpStatusCode.NotFound),
                        _ when rest.StartsWith($"environments/{Env}/people/", StringComparison.Ordinal) => RouteHandler.Json("""{"changed":true}"""),
                        "admins" when req.Method == HttpMethod.Get => RouteHandler.Json("""[{"objectId":"11111111-2222-3333-4444-555555555555","displayName":"Dana Whitfield","active":true,"you":true}]"""),
                        "admins" => RouteHandler.Json("""{"changed":true}"""),
                        _ when rest == "admins/11111111-2222-3333-4444-555555555555/status" =>
                            RouteHandler.Json("""{"error":"self_change","message":"You can't change your own Organization Admin access. Ask another Organization Admin."}""", HttpStatusCode.Conflict),
                        _ when rest.StartsWith("admins/", StringComparison.Ordinal) => RouteHandler.Json("""{"changed":true}"""),
                        "sessions" => RouteHandler.Json("""[{"id":"9a8b7c6d-0000-0000-0000-000000000001","current":true,"started":"2026-12-03T10:00:00Z","scopes":["org:admin"]}]"""),
                        "sessions/end-this" => RouteHandler.Json("""{"ended":1}"""),
                        "sessions/end-mine" => RouteHandler.Json("""{"ended":2}"""),
                        _ => new HttpResponseMessage(HttpStatusCode.NotFound),
                    };
                default: return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        });

        public Func<Uri, Task> Browser => async url =>
        {
            var q = System.Web.HttpUtility.ParseQueryString(url.Query);
            Assert.Equal("https://engine.example.test/oauth/authorize", url.GetLeftPart(UriPartial.Path));
            Assert.Equal("harbor-lane", q["ino_org"]);
            Assert.Null(q["ino_tenant"]);
            Assert.Equal("offline_access org:admin", q["scope"]);
            Challenge = q["code_challenge"];
            var back = $"{q["redirect_uri"]}?code=code-1&state={q["state"]}";
            _ = Task.Run(async () => { using var c = new HttpClient(); await c.GetAsync(back); });
            await Task.CompletedTask;
        };
    }

    static async Task<(Harness H, FakeMyIno My)> SignedIn()
    {
        var h = new Harness();
        var my = new FakeMyIno();
        h.Browser = my.Browser; h.Auth = my.Handler;
        var (code, output, err) = await h.Run("login", "--base-url", Base);
        Assert.True(code == ExitCodes.Ok, err);
        Assert.Contains("Dana Whitfield · organization harbor-lane (My Ino)", output);
        return (h, my);
    }

    [Theory]
    [InlineData("https://api.inoloyalty.com/o/harbor-lane", "harbor-lane")]
    [InlineData("https://api.inoloyalty.com/o/harbor-lane/", "harbor-lane")]
    [InlineData("https://API.inoloyalty.com/o/a1", "a1")]
    public void An_organization_address_is_a_My_Ino_target(string baseUrl, string slug)
    {
        var t = InoLogin.TargetOf(baseUrl);
        Assert.Equal("https://api.inoloyalty.com/oauth/", t.Issuer.ToString());
        Assert.True(t.IsOrganization);
        Assert.Equal(slug, t.Organization);
        Assert.Equal($"/o/{slug}/v1/me", t.ApiPath("me"));
        Assert.Equal(ExitCodes.Usage, Assert.Throws<CliException>(() => t.Tenant).ExitCode);   // a tenant command never runs on it
        Assert.DoesNotContain("Exception", t.ToString());
    }

    [Theory]
    [InlineData("https://api.inoloyalty.com/o/Harbor-Lane")]
    [InlineData("https://api.inoloyalty.com/o/harbor--lane")]
    [InlineData("https://api.inoloyalty.com/o/-harbor")]
    [InlineData("https://api.inoloyalty.com/x/o/harbor-lane")]
    [InlineData("https://api.inoloyalty.com/o")]
    [InlineData("http://api.inoloyalty.com/o/harbor-lane")]
    [InlineData("https://api.inoloyalty.com/t/o:harbor-lane")]
    public void A_bad_organization_address_is_refused(string baseUrl) =>
        Assert.Equal(ExitCodes.Usage, Assert.Throws<CliException>(() => InoLogin.TargetOf(baseUrl)).ExitCode);

    [Fact]
    public void A_tenant_address_is_still_a_tenant_target()
    {
        var t = InoLogin.TargetOf("https://api.inoloyalty.com/t/tacme001");
        Assert.False(t.IsOrganization);
        Assert.Equal("tacme001", t.Tenant);
        Assert.Equal("/t/tacme001/manage/v1/channels", t.ApiPath("channels"));
        Assert.Equal(ExitCodes.Usage, Assert.Throws<CliException>(() => t.Organization).ExitCode);
    }

    [Fact]
    public async Task Login_makes_an_organization_profile_and_org_commands_use_My_Ino()
    {
        var (h, my) = await SignedIn();
        using var _ = h;
        Assert.Equal("rt-0", h.Secrets.Items["login:harbor-lane"].Secret);
        Assert.Equal("ino-auth|https://engine.example.test/oauth/|o:harbor-lane", h.Secrets.Items["login:harbor-lane"].ApiKey);

        var (c1, me, e1) = await h.Run("org", "me");
        Assert.True(c1 == ExitCodes.Ok, e1);
        Assert.Contains("Harbor Lane Outfitters [harbor-lane] · OrganizationAdmin", me);
        Assert.Contains("2 new notice(s): ino org notices", me);
        Assert.Contains($"{Env}  live  active    manageable", (await h.Run("org", "envs")).Out);
        Assert.Contains("Riley Morgan", (await h.Run("org", "people", Env)).Out);

        var (c2, added, e2) = await h.Run("org", "people", "add", Env, "--object-id", "22222222-0000-0000-0000-000000000002", "--name", "Riley Morgan");
        Assert.True(c2 == ExitCodes.Ok, e2);
        Assert.Contains($"person {Person}", added);
        Assert.Contains("\"objectId\":\"22222222-0000-0000-0000-000000000002\"", my.Bodies.Last());
        Assert.Contains("Granted ProgramAdmin.", (await h.Run("org", "role", "grant", Env, Person, "ProgramAdmin")).Out);
        Assert.Contains("Took TierManager away.", (await h.Run("org", "role", "revoke", Env, Person, "TierManager")).Out);
        Assert.Contains("Disabled.", (await h.Run("org", "people", "disable", Env, Person)).Out);
        Assert.Contains("role.grant", (await h.Run("org", "changes", Env, "--take", "5")).Out);
        Assert.Contains("(you)", (await h.Run("org", "admins")).Out);
        Assert.Contains("Added as Organization Admin.", (await h.Run("org", "admins", "add", "--object-id", "33333333-0000-0000-0000-000000000003")).Out);

        Assert.Equal([
            "GET me", "GET notices?days=1", "GET environments", $"GET environments/{Env}/people", $"POST environments/{Env}/people",
            $"PUT environments/{Env}/people/{Person}/roles/ProgramAdmin", $"DELETE environments/{Env}/people/{Person}/roles/TierManager",
            $"PUT environments/{Env}/people/{Person}/status", $"GET environments/{Env}/changes?take=5", "GET admins", "POST admins"], my.Calls);
    }

    [Fact]
    public async Task Refusals_and_bad_input_are_shown_with_their_reason_and_nothing_is_sent_for_bad_input()
    {
        var (h, my) = await SignedIn();
        using var _ = h;
        var (c1, _, e1) = await h.Run("org", "admins", "disable", "11111111-2222-3333-4444-555555555555");
        Assert.NotEqual(ExitCodes.Ok, c1);
        Assert.Contains("You can't change your own Organization Admin access", e1);
        var (c2, _, e2) = await h.Run("org", "people", "tzzzz999");
        Assert.Equal(ExitCodes.NotFound, c2);
        Assert.Contains("No such environment in this organization", e2);

        var before = my.Calls.Count;
        Assert.Equal(ExitCodes.Usage, (await h.Run("org", "people", "NOT-A-CODE")).Code);
        Assert.Equal(ExitCodes.Usage, (await h.Run("org", "people", "add", Env, "--object-id", "not-a-guid")).Code);
        Assert.Equal(ExitCodes.Usage, (await h.Run("org", "role", "grant", Env, Person, "../admins")).Code);
        Assert.Equal(ExitCodes.Usage, (await h.Run("org", "admins", "enable", "00000000-0000-0000-0000-000000000000")).Code);
        Assert.Equal(before, my.Calls.Count);
    }

    // K2.1b3: an Organization Admin takes a role for themselves (`me`, any case) and reads, then marks, the notices.
    [Fact]
    public async Task An_organization_admin_takes_a_role_with_me_and_reads_the_notices()
    {
        var (h, my) = await SignedIn();
        using var _ = h;
        var (c1, granted, e1) = await h.Run("org", "role", "grant", Env, "ME", "ProgramAdmin");
        Assert.True(c1 == ExitCodes.Ok, e1);
        Assert.Contains("Granted ProgramAdmin.", granted);
        Assert.Contains("Took ProgramAdmin away.", (await h.Run("org", "role", "revoke", Env, "me", "ProgramAdmin")).Out);
        var (c2, list, e2) = await h.Run("org", "notices");
        Assert.True(c2 == ExitCodes.Ok, e2);
        Assert.Contains($"NEW 2026-12-03T10:00:00Z  {Env}  Ben Carter (33333333-0000-0000-0000-000000000003) gave themselves ProgramAdmin", list);
        Assert.Contains("Not reachable now: tdown001.", list);
        Assert.Contains("1 new. Mark them seen: ino org notices --seen", list);
        Assert.Contains("Marked as seen.", (await h.Run("org", "notices", "--seen")).Out);
        Assert.Contains($"\"{Env}\":7", my.Bodies.Last());
        Assert.Equal([$"PUT environments/{Env}/me/roles/ProgramAdmin", $"DELETE environments/{Env}/me/roles/ProgramAdmin", "GET notices?days=30", "GET notices?days=30", "POST notices/seen"], my.Calls);
        // A wrong person word is still refused before anything is sent.
        Assert.Equal(ExitCodes.Usage, (await h.Run("org", "role", "grant", Env, "myself", "ProgramAdmin")).Code);
        Assert.Equal(5, my.Calls.Count);
    }

    [Fact]
    public async Task Logout_ends_the_organization_sign_in_at_My_Ino()
    {
        var (h, my) = await SignedIn();
        using var _ = h;
        Assert.Contains("9a8b7c6d-0000-0000-0000-000000000001", (await h.Run("sessions")).Out);
        var (code, text, err) = await h.Run("logout", "--all");
        Assert.True(code == ExitCodes.Ok, err);
        Assert.Contains("2 session(s) of yours in this organization ended", text);
        Assert.Contains("POST sessions/end-mine", my.Calls);
        Assert.False(h.Secrets.Items.ContainsKey("login:harbor-lane"));
        Assert.NotEmpty(my.Revoked);
    }

    [Fact]
    public async Task Tenant_commands_refuse_an_organization_profile_and_org_commands_refuse_a_tenant_profile()
    {
        var (h, my) = await SignedIn();
        using var _ = h;
        var before = my.Calls.Count;
        var (c1, _, e1) = await h.Run("channels", "list");
        Assert.Equal(ExitCodes.Usage, c1);
        Assert.Contains("My Ino", e1);
        // K2.1b3: a channel command points to My Ino and to taking a role, not to channels/keys (which refuse this profile).
        var (c3, _, e3) = await h.Run("api", "call", "customer.get360", "--data", "{}");
        Assert.Equal(ExitCodes.Usage, c3);
        Assert.Contains("signs in to My Ino", e3);
        Assert.Contains("ino org role grant <environment> me <role>", e3);
        Assert.DoesNotContain("`ino channels`", e3);
        Assert.Equal(before, my.Calls.Count);

        await h.AddProfile();   // a firm profile (…/t/tabc1234)
        var (c2, _, e2) = await h.Run("org", "me", "--profile", "dev");
        Assert.Equal(ExitCodes.Usage, c2);
        Assert.Contains("needs a My Ino profile", e2);
    }

    [Fact]
    public async Task A_saved_organization_sign_in_is_never_sent_for_a_tenant_with_the_same_name()
    {
        var (h, _) = await SignedIn();
        using var __ = h;
        // The profile's address is changed by hand to a tenant: the stored token is bound to the organization and is refused, not sent.
        var cfg = JsonNode.Parse(await File.ReadAllTextAsync(h.ConfigPath))!;
        cfg["profiles"]!["harbor-lane"]!["baseUrl"] = "https://engine.example.test/t/tabc1234";
        await File.WriteAllTextAsync(h.ConfigPath, cfg.ToJsonString());
        var (code, _, err) = await h.Run("login", "status", "--profile", "harbor-lane");
        Assert.Equal(ExitCodes.Auth, code);
        Assert.Contains("not for this profile's address", err);
    }
}
