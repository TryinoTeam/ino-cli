using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Ino.Cli.Tests;

/// <summary>`ino campaigns promote`: a campaign of one firm as a draft in another.</summary>
public class CampaignPromoteTests
{
    static string Jwt(object claims) => "e30." + Convert.ToBase64String(Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(claims))).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".sig";

    const string Weekend = """
        {"id":"0a8d1c52-64a5-4a0e-9b53-2f5f0d1d7a11","name":"Weekend 2x","code":"WEEKEND-2X","description":"Twice on weekends","status":"ACTIVE","type":"POINTS","channels":["POS"],
         "start":"2026-12-16T00:00","end":"2027-03-16T23:59","timeZone":"Europe/London","priority":0,"stackable":true,"approvalStatus":"APPROVED","usedCount":12,"contentVersion":6,
         "schedules":[{"mode":"INCLUDE","days":["SATURDAY","SUNDAY"],"allDay":true,"startMinute":540,"endMinute":1080,"validFrom":"","validTo":""}],
         "audience":{"include":[{"code":"VIP","name":"Best","memberCount":40}],"exclude":[]},
         "actions":[{"name":"Twice","root":{"kind":"group","logic":"AND","children":[{"kind":"rule","conditionType":"BASKET_TOTAL","operator":"GREATER_OR_EQUAL","value1":"500"}]},
                     "rewards":[{"rewardType":"POINTS_MULTIPLIER","value":2.0000}]}],
         "names":{"tier:GOLD":"Gold"}}
        """;

    /// <summary>Two firms with the engine's editor: what is created and saved in the live one is kept and read back.</summary>
    sealed class Fake
    {
        public JsonObject? Live;
        public bool FailSave;
        public readonly List<(string Firm, string Operation)> Writes = [];
        static string TokenFor(string tenant, string env) => Jwt(new { ino_tenant = tenant, ino_env = env, name = "Dana Whitlock", scope = "console:read console:write", exp = 1900000000 });

        public RouteHandler Handler => new((req, body) =>
        {
            var (path, text) = (req.RequestUri!.AbsolutePath, Encoding.UTF8.GetString(body));
            if (path == "/oauth/token")
            {
                var live = text.Contains("tlive001", StringComparison.Ordinal) || text.Contains("rt-live", StringComparison.Ordinal);
                return RouteHandler.Json($$"""{"access_token":"{{TokenFor(live ? "tlive001" : "tabc1234", live ? "live" : "test")}}","refresh_token":"{{(live ? "rt-live" : "rt-test")}}","expires_in":900,"token_type":"Bearer"}""");
            }
            var parts = path.Split('/');
            if (parts is not ["", "t", var firm, "manage", "v1", "console", var op]) return new HttpResponseMessage(HttpStatusCode.NotFound);
            var input = (JsonObject)JsonNode.Parse(body)!;
            var here = firm == "tlive001" ? Live : (JsonObject)JsonNode.Parse(Weekend)!;
            if (op is "campaigns.create-blank" or "campaigns.save") Writes.Add((firm, op));
            switch (op)
            {
                case "campaigns.list":
                    return RouteHandler.Json(new JsonObject { ["campaigns"] = here is null ? new JsonArray() : new JsonArray(new JsonObject { ["id"] = here["id"]!.DeepClone(), ["code"] = here["code"]!.DeepClone(), ["status"] = here["status"]!.DeepClone() }) }.ToJsonString());
                case "campaigns.editor":
                    return here is null || input["params"]!["id"]!.ToString() != here["id"]!.ToString() ? new HttpResponseMessage(HttpStatusCode.NotFound) : RouteHandler.Json(new JsonObject { ["campaign"] = here.DeepClone() }.ToJsonString());
                case "campaigns.create-blank":
                    var b = input["body"]!;
                    Live ??= new JsonObject { ["id"] = b["draftId"]!.DeepClone(), ["code"] = b["code"]!.DeepClone(), ["name"] = b["name"]!.DeepClone(), ["status"] = "TEMPLATE", ["contentVersion"] = 1, ["actions"] = new JsonArray() };
                    return RouteHandler.Json("{}");
                case "campaigns.save":
                    if (FailSave) return RouteHandler.Json("""{"error":"invalid_campaign","code":"unknown"}""", HttpStatusCode.BadRequest);
                    var doc = (JsonObject)input["body"]!["campaign"]!.DeepClone();
                    foreach (var k in new[] { "id", "status", "contentVersion", "names", "approvalStatus" }) doc.Remove(k);
                    doc["id"] = Live!["id"]!.DeepClone(); doc["status"] = "TEMPLATE"; doc["contentVersion"] = 2; doc["names"] = new JsonObject();
                    doc["audience"]!["include"]![0]!["memberCount"] = null; doc["audience"]!["include"]![0]!["name"] = "VIP";
                    doc["actions"]![0]!["rewards"]![0]!["value"] = 2;
                    Live = doc;
                    return RouteHandler.Json("""{"contentVersion":2}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        public Func<Uri, Task> Browser => url =>
        {
            var q = System.Web.HttpUtility.ParseQueryString(url.Query);
            var code = url.ToString().Contains("tlive001", StringComparison.Ordinal) ? "tlive001" : "code-1";
            _ = Task.Run(async () => { using var c = new HttpClient(); await c.GetAsync($"{q["redirect_uri"]}?code={code}&state={q["state"]}"); });
            return Task.CompletedTask;
        };
    }

    static async Task<(Harness H, Fake F)> SignedIn()
    {
        var h = new Harness();
        var f = new Fake();
        h.Browser = f.Browser; h.Auth = f.Handler;
        foreach (var (name, firm) in new[] { ("test", "tabc1234"), ("live", "tlive001") })
        {
            var login = await h.Run("--profile", name, "login", "--base-url", $"https://engine.example.test/t/{firm}", "--scopes", ConsoleOps.Login);
            Assert.True(login.Code == ExitCodes.Ok, login.Err);
        }
        return (h, f);
    }

    static Task<(int Code, string Out, string Err)> Promote(Harness h, params string[] more) => h.Run(["-p", "test", "campaigns", "promote", "WEEKEND-2X", "--to", "live", .. more]);

    [Fact]
    public async Task A_campaign_becomes_a_draft_in_the_live_firm_with_all_it_holds_and_its_code_is_asked_for()
    {
        var (h, f) = await SignedIn();
        using var hh = h;
        var asked = await Promote(h);
        Assert.Equal(ExitCodes.Usage, asked.Code);
        Assert.Contains("tlive001", asked.Err);
        Assert.Empty(f.Writes);

        var done = await Promote(h, "--live-firm", "tlive001");
        Assert.True(done.Code == ExitCodes.Ok, done.Err);
        Assert.Equal([("tlive001", "campaigns.create-blank"), ("tlive001", "campaigns.save")], f.Writes);       // the test firm is only read
        Assert.Equal("WEEKEND-2X", f.Live!["code"]!.ToString());
        Assert.Equal("500", f.Live["actions"]![0]!["root"]!["children"]![0]!["value1"]!.ToString());
        Assert.Contains("SATURDAY, SUNDAY all day", done.Out);
        Assert.Contains("POINTS_MULTIPLIER 2", done.Out);
        Assert.DoesNotContain("stored differently", done.Out);                                                  // 2.0000 and 2 are the same; a segment's name and count are the firm's own
        Assert.Contains("segment:VIP, tier:GOLD", done.Out);
        Assert.Contains("ino campaigns submit WEEKEND-2X --version 2 -p live", done.Out);
    }

    [Fact]
    public async Task A_campaign_that_is_already_there_is_left_alone_and_a_run_that_stopped_half_way_goes_on()
    {
        var (h, f) = await SignedIn();
        using var hh = h;
        f.FailSave = true;
        var refused = await Promote(h, "--live-firm", "tlive001");
        Assert.NotEqual(ExitCodes.Ok, refused.Code);
        Assert.Contains("still empty", refused.Err);
        var id = f.Live!["id"]!.ToString();
        f.FailSave = false;
        var again = await Promote(h, "--live-firm", "tlive001");
        Assert.True(again.Code == ExitCodes.Ok, again.Err);
        Assert.Equal(id, f.Live["id"]!.ToString());

        f.Writes.Clear();
        var twice = await Promote(h, "--live-firm", "tlive001");
        Assert.Equal(ExitCodes.Business, twice.Code);
        Assert.Contains("already has a campaign", twice.Err);
        Assert.Empty(f.Writes);
        Assert.Equal(ExitCodes.NotFound, (await h.Run("-p", "test", "campaigns", "promote", "NOT-THERE", "--to", "live")).Code);
        Assert.Equal(ExitCodes.Usage, (await h.Run("-p", "test", "campaigns", "promote", "WEEKEND-2X", "--to", "test")).Code);
    }
}
