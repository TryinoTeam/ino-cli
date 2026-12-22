using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Ino.Cli.Tests;

/// <summary>`ino campaigns approval / submit / withdraw / approve / reject` (Ino Console K2.1c2).</summary>
public class CampaignApprovalCommandTests
{
    static string Jwt(object claims) => "e30." + Convert.ToBase64String(Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(claims))).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".sig";

    sealed class Fake
    {
        public readonly List<(string Path, JsonNode Body)> Posts = [];
        public readonly List<string> Gets = [];
        public int FailFirstPosts;
        public HttpResponseMessage? PostAnswer;
        public string ViewText = View;
        public const string View = """
            {"data":{"code":"DENIM-WKND","name":"Denim\u001b[31m weekend","status":"TEMPLATE","approvalStatus":"APPROVED","contentVersion":7,"approvalCoversCurrentContent":false,
              "summary":"Denim weekend (DENIM-WKND), status TEMPLATE.\nChannels: POS, ECOM.","submittedBy":{"name":"Alice Morgan","username":"alice@fernwood.test"},
              "submittedOn":"2026-12-03T10:00:00+00:00","decidedBy":null,"decidedOn":null,"rejectionReason":null,
              "history":[{"action":"submit","by":{"name":"Alice\u0007 Morgan","username":"alice@fernwood.test"},"at":"2026-12-03T10:00:00+00:00","contentVersion":7,"reason":null,"statusAfter":"PENDING"}]}}
            """;
        public RouteHandler Handler => new((req, body) =>
        {
            var text = Encoding.UTF8.GetString(body);
            var token = Jwt(new { ino_tenant = "tabc1234", ino_env = "test", name = "Bob Carter", scope = "offline_access integration:read campaigns:approve", exp = 1900000000 });
            switch (req.RequestUri!.AbsolutePath)
            {
                case "/oauth/token":
                    return RouteHandler.Json($$"""{"access_token":"{{token}}","refresh_token":"rt-1"}""");
                case var p when (p.StartsWith("/t/tabc1234/manage/v1/campaigns", StringComparison.Ordinal) || p.StartsWith("/t/tabc1234/manage/v1/segments", StringComparison.Ordinal)) && req.Method == HttpMethod.Get:
                    Gets.Add(req.RequestUri.AbsolutePath);
                    return RouteHandler.Json(ViewText);
                case var p when (p.StartsWith("/t/tabc1234/manage/v1/campaigns/", StringComparison.Ordinal) || p.StartsWith("/t/tabc1234/manage/v1/segments/", StringComparison.Ordinal)) && req.Method == HttpMethod.Post:
                    Posts.Add((req.RequestUri.AbsolutePath, JsonNode.Parse(text)!));
                    if (Posts.Count <= FailFirstPosts) throw new HttpRequestException("connection reset");
                    if (PostAnswer is { } a) return a;
                    var n = JsonNode.Parse(text)!;
                    var answer = new JsonObject { ["code"] = "DENIM-WKND", ["action"] = n["action"]!.ToString(), ["approvalStatus"] = "APPROVED", ["contentVersion"] = 7, ["already"] = Posts.Count > 1 };
                    return RouteHandler.Json(new JsonObject { ["data"] = answer }.ToJsonString());
                default: return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        });
        public Func<Uri, Task> Browser => async url =>
        {
            var q = System.Web.HttpUtility.ParseQueryString(url.Query);
            _ = Task.Run(async () => { using var c = new HttpClient(); await c.GetAsync($"{q["redirect_uri"]}?code=code-1&state={q["state"]}"); });
            await Task.CompletedTask;
        };
    }

    static async Task<(Harness H, Fake F)> SignedIn()
    {
        var h = new Harness();
        var f = new Fake();
        h.Browser = f.Browser; h.Auth = f.Handler;
        await h.AddProfile();
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "login", "--scopes", Commands.ApprovalLogin)).Code);
        return (h, f);
    }

    [Fact]
    public async Task Approval_shows_the_version_summary_and_history_with_control_characters_made_harmless()
    {
        var (h, f) = await SignedIn();
        using var hh = h;
        var (code, output, err) = await h.Run("--profile", "dev", "campaigns", "approval", "DENIM WKND/x");
        Assert.True(code == ExitCodes.Ok, err);
        Assert.Equal("/t/tabc1234/manage/v1/campaigns/DENIM%20WKND%2Fx/approval", Assert.Single(f.Gets));   // the code is one path segment
        Assert.Contains("approval APPROVED, content version 7 (changed since it was approved", output.Replace("\r", ""), StringComparison.Ordinal);
        Assert.Contains("  Channels: POS, ECOM.", output);
        Assert.Contains("Alice Morgan (alice@fernwood.test)", output);
        Assert.DoesNotContain('\u001b', output);
        Assert.DoesNotContain('\u0007', output);
    }

    [Fact]
    public async Task Approving_needs_the_reviewed_version_when_nothing_can_be_asked()
    {
        var (h, f) = await SignedIn();
        using var hh = h;
        var (code, _, err) = await h.Run("--profile", "dev", "campaigns", "approve", "DENIM-WKND");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("--version", err);
        Assert.Empty(f.Posts);

        (code, _, err) = await h.Run("--profile", "dev", "campaigns", "approve", "DENIM-WKND", "--version", "7");
        Assert.True(code == ExitCodes.Ok, err);
        var post = Assert.Single(f.Posts);
        Assert.Equal("approve", post.Body["action"]!.ToString());
        Assert.Equal(7, post.Body["contentVersion"]!.GetValue<long>());
    }

    [Fact]
    public async Task At_a_terminal_the_summary_is_shown_and_only_yes_sends()
    {
        var (h, f) = await SignedIn();
        using var hh = h;
        h.Terminal = true;
        var (code, output, _) = await h.RunWithInput("n\n", "--profile", "dev", "campaigns", "submit", "DENIM-WKND");
        Assert.Equal(ExitCodes.Business, code);
        Assert.Contains("Submit content version 7? [y/N]", output);
        Assert.Empty(f.Posts);
        (code, _, _) = await h.RunWithInput("y\n", "--profile", "dev", "campaigns", "submit", "DENIM-WKND");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Equal(7, Assert.Single(f.Posts).Body["contentVersion"]!.GetValue<long>());
    }

    [Fact]
    public async Task Reject_needs_a_reason_and_a_lost_answer_is_retried_into_already()
    {
        var (h, f) = await SignedIn();
        using var hh = h;
        Assert.Equal(ExitCodes.Usage, (await h.Run("--profile", "dev", "campaigns", "reject", "DENIM-WKND")).Code);
        Assert.Empty(f.Posts);
        f.FailFirstPosts = 1;
        var (code, output, err) = await h.Run("--profile", "dev", "campaigns", "reject", "DENIM-WKND", "--reason", "Budget too high");
        Assert.True(code == ExitCodes.Ok, err);
        Assert.Equal(2, f.Posts.Count);
        Assert.Contains("already recorded", output);
    }

    [Fact]
    public async Task Start_and_pause_are_asked_by_code_and_a_lost_answer_is_tried_again()
    {
        var (h, f) = await SignedIn();
        using var hh = h;
        f.FailFirstPosts = 1;
        f.PostAnswer = RouteHandler.Json("""{"data":{"id":"x","code":"DENIM-WKND","status":"ACTIVE","already":false}}""");
        var (code, output, err) = await h.Run("--profile", "dev", "campaigns", "start", "DENIM-WKND");
        Assert.True(code == ExitCodes.Ok, err);
        Assert.Equal(2, f.Posts.Count);
        Assert.All(f.Posts, p => Assert.Equal("/t/tabc1234/manage/v1/campaigns/DENIM-WKND/resume", p.Path));
        Assert.Contains("DENIM-WKND: started, status ACTIVE.", output);
        f.PostAnswer = RouteHandler.Json("""{"data":{"id":"x","code":"DENIM-WKND","status":"PASSIVE","already":true}}""");
        (_, output, _) = await h.Run("--profile", "dev", "campaigns", "pause", "DENIM-WKND");
        Assert.Equal("/t/tabc1234/manage/v1/campaigns/DENIM-WKND/pause", f.Posts[^1].Path);
        Assert.Contains("nothing to do, status PASSIVE", output);
    }

    [Fact]
    public async Task Lists_show_what_runs_and_segments_are_switched_by_code()
    {
        var (h, f) = await SignedIn();
        using var hh = h;
        f.ViewText = """
            {"data":{"currency":"TRY","totals":true,"campaigns":[{"code":"WEEKEND-2X","name":"Hafta\u001b[31m Sonu","status":"ACTIVE","approval":"APPROVED","live":true,
              "start":"2026-12-16T12:00:00+03:00","end":null,"sales":1250.5,"points":40}]}}
            """;
        var (code, output, err) = await h.Run("--profile", "dev", "campaigns", "list");
        Assert.True(code == ExitCodes.Ok, err);
        Assert.Contains("RUNNING, approval APPROVED, from 2026-12-16, no end date, 1250.5 TRY sales, 40 points", output);
        Assert.DoesNotContain('\u001b', output);
        f.ViewText = """{"data":{"segments":[{"code":"VIP","active":true,"memberCount":12,"lastRefreshedOn":"2026-12-16T09:00:00Z","untrusted":{"name":"VIP members","rule":"spend is at least 500"}},{"code":"NEW","active":false,"untrusted":{"name":"New"}}]}}""";
        (_, output, _) = await h.Run("--profile", "dev", "segments", "list");
        Assert.Contains("VIP  VIP members: on, 12 member(s). spend is at least 500", output);
        Assert.Contains("NEW  New: off, not counted yet", output);
        f.PostAnswer = RouteHandler.Json("""{"data":{"code":"NEW","active":true,"already":false}}""");
        (code, output, err) = await h.Run("--profile", "dev", "segments", "on", "NEW");
        Assert.True(code == ExitCodes.Ok, err);
        Assert.Equal("/t/tabc1234/manage/v1/segments/NEW/on", f.Posts[^1].Path);
        Assert.Contains("NEW: on;", output);
    }

    [Fact]
    public async Task A_refusal_reaches_json_with_its_code()
    {
        var (h, f) = await SignedIn();
        using var hh = h;
        f.PostAnswer = new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = new StringContent("""{"error":"content_changed","error_description":"The campaign changed after you opened it."}""", Encoding.UTF8, "application/json"),
        };
        var (code, _, err) = await h.Run("--profile", "dev", "--json", "campaigns", "approve", "DENIM-WKND", "--version", "6");
        Assert.NotEqual(ExitCodes.Ok, code);
        Assert.Contains("CONTENT_CHANGED", err);
    }

    /// <summary>Kapı S K2.1c4: stored text cannot reorder a line in the terminal (direction overrides) nor carry control characters.</summary>
    [Fact]
    public void Text_from_the_engine_loses_direction_overrides_and_control_characters()
    {
        var shown = Commands.Safe(System.Text.Json.Nodes.JsonValue.Create("Denim \u202E05 \u2066x\u2069 \u001b[31m"));
        Assert.DoesNotContain(shown, c => c is '\u202E' or '\u2066' or '\u2069' or '\u001b');
        Assert.StartsWith("Denim ?05", shown);
    }

    // K1.3d (F4): limit changes of a live campaign.
    [Fact]
    public async Task A_limit_change_is_proposed_with_its_fields_and_approved_with_the_change_that_was_reviewed()
    {
        var (h, f) = await SignedIn();
        using var hh = h;
        Assert.Equal(ExitCodes.Usage, (await h.Run("--profile", "dev", "campaigns", "change", "DENIM-WKND")).Code);   // nothing to change
        Assert.Empty(f.Posts);

        var (code, _, err) = await h.Run("--profile", "dev", "campaigns", "change", "DENIM-WKND", "--budget", "7500.5", "--end", "2030-01-31T18:00Z", "--max-per-member", "3");
        Assert.True(code == ExitCodes.Ok, err);
        var (path, body) = Assert.Single(f.Posts);
        Assert.Equal("/t/tabc1234/manage/v1/campaigns/DENIM-WKND/change", path);
        Assert.Equal("propose", body["action"]!.ToString());
        Assert.Equal(7500.5m, body["changes"]!["budgetLimit"]!.GetValue<decimal>());
        Assert.Equal("2030-01-31T18:00Z", body["changes"]!["endDate"]!.ToString());
        Assert.Equal(3, body["changes"]!["maxUsagePerCustomer"]!.GetValue<int>());

        // --yes without the reviewed fingerprint is refused before anything is read or sent (review K1.3d, Kapı K #3).
        Assert.Equal(ExitCodes.Usage, (await h.Run("--profile", "dev", "campaigns", "change-approve", "DENIM-WKND", "--yes")).Code);
        Assert.Single(f.Posts);

        f.ViewText = Fake.View.Replace("\"rejectionReason\":null,", "\"rejectionReason\":null,\"pendingChange\":{\"changes\":{\"budgetLimit\":7500.5},\"proposedBy\":{\"name\":\"Alice Morgan\",\"username\":\"alice@fernwood.test\"},\"proposedOn\":\"2026-12-03T10:00:00+00:00\",\"fingerprint\":\"v2:reviewed\"},");
        var (code2, output, err2) = await h.Run("--profile", "dev", "campaigns", "approval", "DENIM-WKND");
        Assert.True(code2 == ExitCodes.Ok, err2);
        Assert.Contains("Limit change waiting for approval, proposed by Alice Morgan (alice@fernwood.test)", output);
        Assert.Contains("Change fingerprint: v2:reviewed", output);
        Assert.Equal(ExitCodes.Usage, (await h.Run("--profile", "dev", "campaigns", "change-approve", "DENIM-WKND")).Code);   // not a terminal: --yes is needed
        // The fingerprint the approver gives is sent as it is, not the one pending now: a change replaced since is refused by Ino.
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "campaigns", "change-approve", "DENIM-WKND", "--expected", "v2:what-i-saw", "--yes")).Code);
        Assert.Equal(("approve", "v2:what-i-saw"), (f.Posts[^1].Body["action"]!.ToString(), f.Posts[^1].Body["expected"]!.ToString()));
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "campaigns", "change-approve", "DENIM-WKND", "--expected", "v2:reviewed", "--yes")).Code);
        Assert.Equal(("approve", "v2:reviewed"), (f.Posts[^1].Body["action"]!.ToString(), f.Posts[^1].Body["expected"]!.ToString()));
        Assert.Equal(ExitCodes.Usage, (await h.Run("--profile", "dev", "campaigns", "change-reject", "DENIM-WKND")).Code);    // a reason is needed
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "campaigns", "change-reject", "DENIM-WKND", "--reason", "Too much")).Code);
        Assert.Equal(("reject", "v2:reviewed", "Too much"), (f.Posts[^1].Body["action"]!.ToString(), f.Posts[^1].Body["expected"]!.ToString(), f.Posts[^1].Body["reason"]!.ToString()));
    }

    [Fact]
    public async Task Discard_is_sent_as_a_decision_without_a_version()
    {
        var (h, f) = await SignedIn();
        using var hh = h;
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "campaigns", "discard", "DENIM-WKND-DRAFT")).Code);
        var (path, body) = Assert.Single(f.Posts);
        Assert.Equal("/t/tabc1234/manage/v1/campaigns/DENIM-WKND-DRAFT/approval", path);
        Assert.Equal("discard", body["action"]!.ToString());
        Assert.Null(body["contentVersion"]);
    }
}
