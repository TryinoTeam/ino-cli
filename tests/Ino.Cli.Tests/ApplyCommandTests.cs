using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Ino.Cli.Tests;

/// <summary>P1.4a (docs/MCP_CLI_P1_LOG.md): `ino apply` shows the program changes, asks, then sends the folder's values and the values the plan saw,
/// with an Idempotency-Key; fields it may not write are named for Power Apps; a live firm is refused before anything is sent.</summary>
public class ApplyCommandTests
{
    static string Jwt(object claims) => "e30." + Convert.ToBase64String(Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(claims))).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".sig";

    const string Export = """
        {"schemaVersion":1,"tenant":"tabc1234","environment":"test","exportedAt":"2026-11-30T09:00:00Z",
         "sections":{"program":{"exported":true},"tiers":{"exported":false,"reason":"no"},"channels":{"exported":false,"reason":"no"},"webhooks":{"exported":false,"reason":"no"}},
         "program":{"values":{"name":"Harbor Rewards","pointvalue":0.01,"roundingmode":"HALF_UP","currencycode":"USD"},"notExported":[],"needsTargetCredentials":[]},
         "references":{"segments":[],"stores":[],"brands":[],"categories":[],"products":[],"voucherBatches":[]},"warnings":[],
         "fieldTypes":{"program":{"name":"String","pointvalue":"Decimal","roundingmode":"Picklist","currencycode":"String"},"tier":{},"benefit":{}},
         "inactiveTierCodes":[],"applicable":{"program":["name","pointvalue","roundingmode"]}}
        """;

    const string TierExport = """
        {"schemaVersion":1,"tenant":"tabc1234","environment":"test","exportedAt":"2026-11-30T09:00:00Z",
         "sections":{"program":{"exported":false,"reason":"no"},"tiers":{"exported":true,"benefits":{"exported":true}},"channels":{"exported":false,"reason":"no"},"webhooks":{"exported":false,"reason":"no"}},
         "tiers":{"tiers":[{"tiercode":"GOLD","name":"Gold","rank":2,"color":"#C9A227"},{"tiercode":"SILVER","name":"Silver","rank":1,"color":null}],
                  "benefits":[{"name":"Birthday","benefittype":"VOUCHER","value":10,"tier":"GOLD","voucherBatch":null,"voucherBatchLinked":false,"id":"b-1","grantfrequency":"ON_ENTRY"}]},
         "references":{"segments":[],"stores":[],"brands":[],"categories":[],"products":[],"voucherBatches":[]},"warnings":[],
         "fieldTypes":{"program":{},"tier":{"tiercode":"String","name":"String","rank":"Integer","color":"String"},"benefit":{"name":"String","benefittype":"Picklist","value":"Decimal","grantfrequency":"Picklist"}},
         "inactiveTierCodes":[],"applicable":{"program":[],"tier":["color","description","gracedays","name","rank","rule"],"benefit":["categories","description","name","value","voucherexpirydays","vouchertype"]}}
        """;

    const string B1 = "0b6c1d6e-5a8f-4b0e-9a51-1f2d3c4b5a61", Gone = "7d2e9f40-3c1b-4e8a-b6f2-9a0c1d2e3f45";

    static string StepsExport => TierExport
        .Replace("\"id\":\"b-1\"", $"\"id\":\"{B1}\"")
        .Replace("\"inactiveTierCodes\":[]", $"\"inactiveTierCodes\":[\"BRONZE\"],\"inactiveBenefits\":[{{\"id\":\"{Gone}\",\"name\":\"Old lounge\",\"benefittype\":\"EARN_MULTIPLIER\",\"tier\":\"GOLD\"}}],\"applicableSteps\":{{\"tier\":[\"add\",\"reactivate\",\"deactivate\"],\"benefit\":[\"add\",\"reactivate\",\"deactivate\"]}}");

    [Fact]
    public async Task Whole_tiers_and_benefits_are_previewed_and_applied_only_with_allow_member_impact()
    {
        using var h = new Harness();
        var previews = new List<string>();
        var posts = new List<string>();
        h.Browser = async url =>
        {
            var q = System.Web.HttpUtility.ParseQueryString(url.Query);
            _ = Task.Run(async () => { using var c = new HttpClient(); await c.GetAsync($"{q["redirect_uri"]}?code=code-1&state={q["state"]}"); });
            await Task.CompletedTask;
        };
        h.Auth = new RouteHandler((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/oauth/token")
                return RouteHandler.Json($$"""{"access_token":"{{Jwt(new { ino_tenant = "tabc1234", ino_env = "test", name = "Dana Whitfield", scope = "offline_access integration:read integration:write", exp = 1900000000 })}}","refresh_token":"rt-1"}""");
            if (path == "/t/tabc1234/manage/v1/config") return RouteHandler.Json($$"""{"data":{{StepsExport}}}""");
            if (path == "/t/tabc1234/manage/v1/config/apply/preview")
            {
                previews.Add(Encoding.UTF8.GetString(body));
                return RouteHandler.Json("""
                    {"data":{"impactful":true,"impactHash":"h-123","steps":[],"skipped":[],"impact":{"engineOn":true,"movements":[{"action":"Downgrade","to":"GOLD","members":12}],
                     "grants":[{"benefit":"Welcome","tier":"PLATINUM","frequency":"ON_ENTRY","vouchers":3,"maxFaceValue":60,"when":"at each member's next order"}],"locked":[],"membersAffected":12,"notes":["Counts are as of now."]}}}
                    """);
            }
            if (path == "/t/tabc1234/manage/v1/config/apply")
            {
                posts.Add(Encoding.UTF8.GetString(body));
                return RouteHandler.Json("""{"data":{"applied":4,"done":[],"skipped":[],"failedAt":null,"reason":null,"remaining":[],"notes":[]}}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        await h.AddProfile();
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "login")).Code);
        var dir = Path.Combine(h.Dir, "setup");
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "init", dir)).Code);
        // SILVER leaves the folder, PLATINUM and its voucher come in, the removed "Old lounge" is back (by its id).
        File.WriteAllText(Path.Combine(dir, "program/tiers.yaml"), $"""
            tiers:
              - tiercode: GOLD
                name: Gold
                rank: 2
                color: '#C9A227'
              - tiercode: PLATINUM
                name: Platinum
                rank: 3
            benefits:
              - name: Birthday
                benefittype: VOUCHER
                value: 10
                tier: GOLD
                voucherBatch: null
                voucherBatchLinked: false
                id: {B1}
                grantfrequency: ON_ENTRY
              - name: Old lounge
                benefittype: EARN_MULTIPLIER
                tier: GOLD
                id: {Gone}
              - name: Welcome
                benefittype: VOUCHER
                value: 20
                tier: PLATINUM
            """);
        var (code, output, _) = await h.Run("--profile", "dev", "apply", dir, "--yes");
        Assert.Equal(ExitCodes.Business, code);
        Assert.Empty(posts);                                                   // nothing written without --allow-member-impact
        Assert.Contains("12 member(s): Downgrade → GOLD", output);
        Assert.Contains("3 voucher(s) of Welcome (PLATINUM), up to 60 face value", output);
        Assert.Contains("--allow-member-impact", output);

        (code, output, var err) = await h.Run("--profile", "dev", "apply", dir, "--yes", "--allow-member-impact");
        Assert.True(code == ExitCodes.Ok, err + output);
        var sent = JsonNode.Parse(Assert.Single(posts))!;
        Assert.Equal((true, "h-123"), (sent["allowMemberImpact"]!.GetValue<bool>(), sent["impactHash"]!.ToString()));
        // The preview saw exactly the ops that were applied.
        Assert.Equal(JsonNode.Parse(previews[^1])!["ops"]!.ToJsonString(), sent["ops"]!.ToJsonString());
        var ops = sent["ops"]!.AsArray().Select(o => $"{o!["op"]} {o["kind"]} {o["key"]}").ToList();
        Assert.Contains("add tier PLATINUM", ops);
        Assert.Contains("deactivate tier SILVER", ops);
        Assert.Contains($"reactivate benefit {Gone}", ops);
        Assert.Contains("add benefit ", ops);
        Assert.Equal(4, ops.Count);                                            // Birthday is the same row (paired by id): no step
        var added = sent["ops"]!.AsArray().Single(o => o!["op"]!.ToString() == "add" && o["kind"]!.ToString() == "benefit")!["values"]!;
        Assert.Equal(("PLATINUM", "20"), (added["tier"]!.ToString(), added["value"]!.ToJsonString()));
        Assert.Contains("+ tiers PLATINUM (add)", output);
        Assert.Contains("- tiers SILVER (remove", output);
    }

    const string HookUrl = "https://hooks.example.test/ino/T0KEN";
    static string HookSha => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(HookUrl)));

    const string EngineExport = """
        {"schemaVersion":1,"tenant":"tabc1234","environment":"test","exportedAt":"2026-11-30T09:00:00Z",
         "sections":{"program":{"exported":false,"reason":"no"},"tiers":{"exported":false,"reason":"no"},"channels":{"exported":true},"webhooks":{"exported":true}},
         "channels":[{"code":"MODERN_ECOM","backdateDays":null,"walletPercent":null,"walletCap":null}],
         "webhooks":[{"name":"CRM sync","description":null,"channelCode":"ADMIN","host":"crm.example.test","urlSha256":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","events":"all",
                      "originChannels":[],"storeIds":[],"signatureScheme":"standard","timeoutMs":5000,"maxConcurrency":4,"maxBacklog":10000,"backlogMaxAgeHours":72,"paused":false,"credential":null}],
         "references":{"segments":[],"stores":[],"brands":[],"categories":[],"products":[],"voucherBatches":[]},"warnings":[],
         "fieldTypes":{"program":{},"tier":{},"benefit":{}},"inactiveTierCodes":[],"applicable":{"program":[],"tier":[],"benefit":[]}}
        """;

    [Fact]
    public async Task Channel_settings_and_webhooks_are_applied_and_a_new_endpoints_secret_goes_to_a_0600_file()
    {
        using var h = new Harness();
        var posts = new List<JsonNode>();
        h.Browser = async url =>
        {
            var q = System.Web.HttpUtility.ParseQueryString(url.Query);
            _ = Task.Run(async () => { using var c = new HttpClient(); await c.GetAsync($"{q["redirect_uri"]}?code=code-1&state={q["state"]}"); });
            await Task.CompletedTask;
        };
        h.Auth = new RouteHandler((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/oauth/token")
                return RouteHandler.Json($$"""{"access_token":"{{Jwt(new { ino_tenant = "tabc1234", ino_env = "test", name = "Dana Whitfield", scope = "offline_access integration:read integration:write", exp = 1900000000 })}}","refresh_token":"rt-1"}""");
            if (path == "/t/tabc1234/manage/v1/config") return RouteHandler.Json($$"""{"data":{{EngineExport}}}""");
            if (path == "/t/tabc1234/manage/v1/config/apply")
            {
                var sent = JsonNode.Parse(Encoding.UTF8.GetString(body))!;
                posts.Add(sent);
                return sent["section"]!.ToString() == "webhooks"
                    ? RouteHandler.Json($$$"""{"data":{"applied":2,"done":[{"label":"x","action":"CREATE","urlSha256":"{{{HookSha}}}","secret":"whsec_TESTSECRET"},{"label":"y","action":"UPDATE","urlSha256":null,"secret":null}],"failedAt":null,"reason":null,"remaining":[]}}""")
                    : RouteHandler.Json("""{"data":{"applied":1,"done":[{"label":"c","action":"CHANNEL_SETTINGS_SET","secret":null}],"failedAt":null,"reason":null,"remaining":[]}}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        await h.AddProfile();
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "login")).Code);
        var dir = Path.Combine(h.Dir, "setup");
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "init", dir)).Code);
        var settings = Path.Combine(dir, "channels/settings.yaml");
        File.WriteAllText(settings, "channels:\n- code: MODERN_ECOM\n  backdateDays: 14\n  walletPercent:\n  walletCap:\n");
        var hooks = Path.Combine(dir, "webhooks/webhooks.yaml");
        File.AppendAllText(hooks, $"""

            - name: Orders feed
              channelCode: ADMIN
              host: hooks.example.test
              urlSha256: {HookSha}
              events:
              - member.enrolled
              paused: false

            """);
        File.WriteAllText(hooks, File.ReadAllText(hooks).Replace("name: CRM sync", "name: CRM sync v2"));
        // A new endpoint needs somewhere to keep its secret; nothing is sent without it.
        var (code, _, err) = await h.Run("--profile", "dev", "apply", dir, "--yes");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.True(err.Contains("--webhook-secrets"), err);
        Assert.Empty(posts);
        var urls = Path.Combine(h.Dir, "urls.env");
        File.WriteAllText(urls, $"INO_WEBHOOK_URL_{HookSha[..8]}={HookUrl}x\n");
        var secrets = Path.Combine(h.Dir, "hook-secrets.env");
        (code, _, err) = await h.Run("--profile", "dev", "apply", dir, "--yes", "--webhook-urls", urls, "--webhook-secrets", secrets);
        Assert.Equal(ExitCodes.Usage, code);                                    // the URL is not the one the folder names
        Assert.Contains("SHA-256 differs", err);
        Assert.Empty(posts);
        File.WriteAllText(urls, $"INO_WEBHOOK_URL_{HookSha[..8]}={HookUrl}\n");
        (code, var output, err) = await h.Run("--profile", "dev", "apply", dir, "--yes", "--webhook-urls", urls, "--webhook-secrets", secrets);
        Assert.True(code == ExitCodes.Ok, err + output);
        Assert.Equal(["channels", "webhooks"], posts.Select(p => p["section"]!.ToString()));
        var channel = posts[0]["channels"]![0]!;
        Assert.Equal(("MODERN_ECOM", "14"), (channel["channel"]!.ToString(), channel["values"]!["backdateDays"]!.ToJsonString()));
        var ops = posts[1]["webhooks"]!.AsArray();
        var add = ops.Single(o => o!["op"]!.ToString() == "add")!;
        Assert.Equal((HookUrl, "[\"member.enrolled\"]"), (add["url"]!.ToString(), add["values"]!["events"]!.ToJsonString()));
        var change = ops.Single(o => o!["op"]!.ToString() == "change")!;
        Assert.Equal(("CRM sync v2", "CRM sync"), (change["values"]!["name"]!.ToString(), change["expected"]!["name"]!.ToString()));
        Assert.Equal($"INO_WEBHOOK_SECRET_{HookSha[..8]}=whsec_TESTSECRET\n", File.ReadAllText(secrets));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(secrets));
        Assert.DoesNotContain("whsec_TESTSECRET", output + err);              // the secret is in the file only
        Assert.DoesNotContain("T0KEN", output + err);
    }

    [Fact]
    public async Task Promote_writes_a_live_firm_only_after_its_code_is_typed_and_apply_never_does()
    {
        using var h = new Harness();
        var posts = new List<JsonNode>();
        var live = EngineExport.Replace("\"environment\":\"test\"", "\"environment\":\"live\"");
        h.Browser = async url =>
        {
            var q = System.Web.HttpUtility.ParseQueryString(url.Query);
            _ = Task.Run(async () => { using var c = new HttpClient(); await c.GetAsync($"{q["redirect_uri"]}?code=code-1&state={q["state"]}"); });
            await Task.CompletedTask;
        };
        h.Auth = new RouteHandler((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/oauth/token")
                return RouteHandler.Json($$"""{"access_token":"{{Jwt(new { ino_tenant = "tabc1234", ino_env = "live", name = "Dana Whitfield", scope = "offline_access integration:read integration:write:live", exp = 1900000000 })}}","refresh_token":"rt-1"}""");
            if (path == "/t/tabc1234/manage/v1/config") return RouteHandler.Json($$"""{"data":{{live}}}""");
            if (path == "/t/tabc1234/manage/v1/config/apply")
            {
                posts.Add(JsonNode.Parse(Encoding.UTF8.GetString(body))!);
                return RouteHandler.Json("""{"data":{"applied":1,"done":[{"label":"c","action":"CHANNEL_SETTINGS_SET","secret":null}],"failedAt":null,"reason":null,"remaining":[]}}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        await h.AddProfile();
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "login")).Code);
        var dir = Path.Combine(h.Dir, "setup");
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "init", dir)).Code);
        File.WriteAllText(Path.Combine(dir, "channels/settings.yaml"), "channels:\n- code: MODERN_ECOM\n  backdateDays: 14\n  walletPercent:\n  walletCap:\n");

        var (code, _, err) = await h.Run("--profile", "dev", "apply", dir, "--yes");
        Assert.Equal(ExitCodes.Usage, code);                                  // apply never writes a live firm
        Assert.Contains("ino promote", err);
        (code, _, err) = await h.Run("promote", dir, "--to", "dev", "--confirm", "tother999");
        Assert.Equal(ExitCodes.Business, code);                               // the wrong code: nothing sent
        Assert.Empty(posts);
        (code, _, _) = await h.Run("--json", "promote", dir, "--to", "dev");
        Assert.Equal(ExitCodes.Usage, code);                                  // JSON mode never asks: --confirm is needed
        Assert.Empty(posts);
        (code, var output, err) = await h.Run("promote", dir, "--to", "dev", "--confirm", "tabc1234");
        Assert.True(code == ExitCodes.Ok, err + output);
        var sent = Assert.Single(posts);
        Assert.Equal((true, "tabc1234"), (sent["promote"]!.GetValue<bool>(), sent["confirm"]!.ToString()));
        Assert.Contains("to the LIVE firm tabc1234", output);
    }

    [Fact]
    public async Task Apply_sends_existing_tier_and_benefit_changes_and_leaves_the_rest_for_later()
    {
        using var h = new Harness();
        var posts = new List<string>();
        h.Browser = async url =>
        {
            var q = System.Web.HttpUtility.ParseQueryString(url.Query);
            _ = Task.Run(async () => { using var c = new HttpClient(); await c.GetAsync($"{q["redirect_uri"]}?code=code-1&state={q["state"]}"); });
            await Task.CompletedTask;
        };
        h.Auth = new RouteHandler((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/oauth/token")
                return RouteHandler.Json($$"""{"access_token":"{{Jwt(new { ino_tenant = "tabc1234", ino_env = "test", name = "Dana Whitfield", scope = "offline_access integration:read integration:write", exp = 1900000000 })}}","refresh_token":"rt-1"}""");
            if (path == "/t/tabc1234/manage/v1/config") return RouteHandler.Json($$"""{"data":{{TierExport}}}""");
            if (path == "/t/tabc1234/manage/v1/config/apply")
            {
                posts.Add(Encoding.UTF8.GetString(body));
                return RouteHandler.Json("""{"data":{"applied":2,"done":[],"skipped":[],"failedAt":null,"reason":null,"remaining":[],"notes":["Tier changes take effect within about 30 seconds."]}}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        await h.AddProfile();
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "login")).Code);
        var dir = Path.Combine(h.Dir, "setup");
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "init", dir)).Code);
        var tiers = Path.Combine(dir, "program/tiers.yaml");
        File.WriteAllText(tiers, File.ReadAllText(tiers).Replace("#C9A227", "#D4AF37").Replace("value: 10", "value: 15")
            .Replace("grantfrequency: ON_ENTRY", "grantfrequency: EVERY_N_DAYS"));
        var (code, output, err) = await h.Run("--profile", "dev", "apply", dir, "--yes");
        Assert.True(code == ExitCodes.Ok, err);
        var sent = JsonNode.Parse(Assert.Single(posts))!;
        Assert.Equal("tiers", sent["section"]!.ToString());
        var ops = sent["ops"]!.AsArray();
        Assert.Contains(ops, o => o!["kind"]!.ToString() == "tier" && o["key"]!.ToString() == "GOLD" && o["values"]!["color"]!.ToString() == "#D4AF37" && o["expected"]!["color"]!.ToString() == "#C9A227");
        Assert.Contains(ops, o => o!["kind"]!.ToString() == "benefit" && o["key"]!.ToString() == "b-1" && o["values"]!["value"]!.ToJsonString() == "15");
        Assert.DoesNotContain("grantfrequency", sent.ToJsonString());                    // would re-grant: Power Apps
        Assert.Contains("grantfrequency (Power Apps)", output);
    }

    [Fact]
    public async Task Apply_asks_then_sends_the_changed_values_and_what_the_plan_saw()
    {
        using var h = new Harness();
        var export = JsonNode.Parse(Export)!.AsObject();
        var posts = new List<(string Body, string? Key)>();
        h.Browser = async url =>
        {
            var q = System.Web.HttpUtility.ParseQueryString(url.Query);
            _ = Task.Run(async () => { using var c = new HttpClient(); await c.GetAsync($"{q["redirect_uri"]}?code=code-1&state={q["state"]}"); });
            await Task.CompletedTask;
        };
        h.Auth = new RouteHandler((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/oauth/token")
                return RouteHandler.Json($$"""{"access_token":"{{Jwt(new { ino_tenant = "tabc1234", ino_env = "test", name = "Dana Whitfield", scope = "offline_access integration:read integration:write", exp = 1900000000 })}}","refresh_token":"rt-1"}""");
            if (path == "/t/tabc1234/manage/v1/config") return RouteHandler.Json($$"""{"data":{{export.ToJsonString()}}}""");
            if (path == "/t/tabc1234/manage/v1/config/apply" && req.Method == HttpMethod.Post)
            {
                posts.Add((Encoding.UTF8.GetString(body), req.Headers.TryGetValues("Idempotency-Key", out var k) ? k.Single() : null));
                return RouteHandler.Json("""{"data":{"applied":2,"rowId":"r1","notes":["Changes take effect within about a minute."]}}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        await h.AddProfile();
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "login")).Code);
        var dir = Path.Combine(h.Dir, "setup");
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "init", dir)).Code);
        var program = Path.Combine(dir, "program/program.yaml");
        File.WriteAllText(program, File.ReadAllText(program).Replace("pointvalue: 0.01", "pointvalue: 0.02").Replace("roundingmode: HALF_UP", "roundingmode: DOWN").Replace("currencycode: USD", "currencycode: EUR"));

        // Answer "no": nothing is sent.
        var (no, noOut, _) = await h.RunWithInput("n\n", "--profile", "dev", "apply", dir);
        Assert.Equal(ExitCodes.Business, no);
        Assert.Contains("~ pointvalue (value of 1 point): 0.01 → 0.02", noOut);
        Assert.Empty(posts);

        var (code, output, err) = await h.Run("--profile", "dev", "apply", dir, "--yes");
        Assert.True(code == ExitCodes.Ok, err);
        var (sent, key) = Assert.Single(posts);
        var b = JsonNode.Parse(sent)!;
        Assert.Equal("program", b["section"]!.ToString());
        Assert.Equal("0.02", b["values"]!["pointvalue"]!.ToJsonString());
        Assert.Equal("DOWN", b["values"]!["roundingmode"]!.ToString());
        Assert.Equal("0.01", b["expected"]!["pointvalue"]!.ToJsonString());               // the value the plan saw
        Assert.False(b["values"]!.AsObject().ContainsKey("currencycode"));                 // not writable here
        Assert.False(string.IsNullOrEmpty(key));
        Assert.Contains("currencycode", output);                                          // named for Power Apps
        Assert.Contains("Applied 2 change(s)", output);

        export["environment"] = "live";
        var (live, _, liveErr) = await h.Run("--profile", "dev", "apply", dir, "--yes");
        Assert.Equal(ExitCodes.Usage, live);
        Assert.Contains("is for test firms", liveErr);
        Assert.Single(posts);
    }

    /// <summary>A firm without a program: one `ino apply` creates and publishes the program, adds the tier, then switches tiers on.</summary>
    [Fact]
    public async Task One_apply_creates_publishes_adds_tiers_and_switches_them_on_in_that_order()
    {
        using var h = new Harness();
        var export = JsonNode.Parse(StepsExport)!.AsObject();
        export["sections"]!["program"] = new JsonObject { ["exported"] = true };
        export["program"] = new JsonObject { ["values"] = null, ["notExported"] = new JsonArray() };
        export["tiers"] = new JsonObject { ["tiers"] = new JsonArray(), ["benefits"] = new JsonArray() };
        export["inactiveTierCodes"] = new JsonArray();
        export["inactiveBenefits"] = new JsonArray();
        export["fieldTypes"]!["program"] = JsonNode.Parse("""{"name":"String","currencycode":"String","programurl":"String","programstatus":"Picklist","tiersenabled":"Boolean","tierentrymode":"Picklist"}""");
        export["applicable"]!["program"] = new JsonArray("name", "currencycode", "programurl", "programstatus", "tiersenabled", "tierentrymode");
        export["managedIn"] = "Ino Console";
        export["hasMembers"] = true;
        var posts = new List<JsonNode>();
        h.Browser = async url =>
        {
            var q = System.Web.HttpUtility.ParseQueryString(url.Query);
            _ = Task.Run(async () => { using var c = new HttpClient(); await c.GetAsync($"{q["redirect_uri"]}?code=code-1&state={q["state"]}"); });
            await Task.CompletedTask;
        };
        h.Auth = new RouteHandler((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/oauth/token")
                return RouteHandler.Json($$"""{"access_token":"{{Jwt(new { ino_tenant = "tabc1234", ino_env = "test", name = "Dana Whitfield", scope = "offline_access integration:read integration:write", exp = 1900000000 })}}","refresh_token":"rt-1"}""");
            if (path == "/t/tabc1234/manage/v1/config") return RouteHandler.Json(new JsonObject { ["data"] = export.DeepClone() }.ToJsonString());
            if (path == "/t/tabc1234/manage/v1/config/apply/preview") return RouteHandler.Json("""{"data":{"impactful":true,"impactHash":"h","impact":{"engineOn":false,"movements":[],"grants":[],"locked":[]}}}""");
            if (path == "/t/tabc1234/manage/v1/config/apply")
            {
                var b = JsonNode.Parse(Encoding.UTF8.GetString(body))!;
                posts.Add(b);
                return RouteHandler.Json(new JsonObject { ["data"] = new JsonObject { ["applied"] = (b["values"] as JsonObject)?.Count ?? 1, ["failedAt"] = null } }.ToJsonString());
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        await h.AddProfile();
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "login")).Code);
        var dir = Path.Combine(h.Dir, "setup");
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "init", dir)).Code);
        File.WriteAllText(Path.Combine(dir, "program/program.yaml"), """
            values:
              name: Harbor Kulüp
              currencycode: TRY
              programurl: https://example.com/kulup
              programstatus: PUBLISHED
              tiersenabled: true
              tierentrymode: LOWEST_TIER
            """);
        File.WriteAllText(Path.Combine(dir, "program/tiers.yaml"), """
            tiers:
              - tiercode: BRONZ
                name: Bronz
                rank: 1
            benefits: []
            """);

        var (_, plan, _) = await h.Run("--profile", "dev", "plan", dir);
        Assert.Contains("programstatus", plan);
        Assert.DoesNotContain("Power Apps", plan);
        Assert.DoesNotContain("to make in", plan);

        // The firm has members: the switches are agreed before anything is written.
        var (stop, stopOut, _) = await h.Run("--profile", "dev", "apply", dir, "--yes");
        Assert.Equal(ExitCodes.Business, stop);
        Assert.Contains("--allow-member-impact", stopOut);
        Assert.Empty(posts);

        var (code, output, err) = await h.Run("--profile", "dev", "apply", dir, "--yes", "--allow-member-impact");
        Assert.True(code == ExitCodes.Ok, err + output);
        Assert.Equal(["program", "tiers", "program"], posts.Select(p => p["section"]!.ToString()));
        Assert.Equal(["currencycode", "name", "programstatus", "programurl"], posts[0]["values"]!.AsObject().Select(kv => kv.Key).Order(StringComparer.Ordinal));
        Assert.Equal(["tierentrymode", "tiersenabled"], posts[2]["values"]!.AsObject().Select(kv => kv.Key).Order(StringComparer.Ordinal));
        Assert.True(posts[2]["allowMemberImpact"]!.GetValue<bool>());
        Assert.Contains("Applied 7 change(s)", output);
        Assert.Contains("Ino Console → Developers", output);

        // A firm without members: nobody to move, so a first setup needs no flag at all.
        export["hasMembers"] = false;
        posts.Clear();
        (code, output, err) = await h.Run("--profile", "dev", "apply", dir, "--yes");
        Assert.True(code == ExitCodes.Ok, err + output);
        Assert.Equal(["program", "tiers", "program"], posts.Select(p => p["section"]!.ToString()));
    }

    [Fact]      // a published firm is never taken back to a draft by a folder that says DRAFT
    public void A_draft_in_the_folder_does_not_unpublish_the_firm()
    {
        var target = JsonNode.Parse(Export)!.AsObject();
        target["program"]!["values"]!["programstatus"] = "PUBLISHED";
        target["fieldTypes"]!["program"]!["programstatus"] = "Picklist";
        target["applicable"]!["program"]!.AsArray().Add("programstatus");
        var dir = Directory.CreateTempSubdirectory("ino-draft").FullName;
        try
        {
            SetupFolder.Write(dir, target, force: true);
            var file = Path.Combine(dir, "program/program.yaml");
            File.WriteAllText(file, File.ReadAllText(file).Replace("PUBLISHED", "DRAFT"));
            var plan = SetupPlan.Build(dir, target, otherFirm: false, includeEnvironment: false);
            Assert.Empty(plan.Changes);
            Assert.Equal("programstatus", Assert.Single(plan.ByEnvironment).Field);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]      // K2.1c1: a firm on Ino storage refuses program changes for now; apply says so once and does not fail
    public async Task Apply_notes_program_changes_that_wait_for_ino_storage_and_exits_cleanly()
    {
        using var h = new Harness();
        var posts = 0;
        h.Browser = async url =>
        {
            var q = System.Web.HttpUtility.ParseQueryString(url.Query);
            _ = Task.Run(async () => { using var c = new HttpClient(); await c.GetAsync($"{q["redirect_uri"]}?code=code-1&state={q["state"]}"); });
            await Task.CompletedTask;
        };
        h.Auth = new RouteHandler((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/oauth/token")
                return RouteHandler.Json($$"""{"access_token":"{{Jwt(new { ino_tenant = "tabc1234", ino_env = "test", name = "Dana Whitfield", scope = "offline_access integration:read integration:write", exp = 1900000000 })}}","refresh_token":"rt-1"}""");
            if (path == "/t/tabc1234/manage/v1/config") return RouteHandler.Json($$"""{"data":{{Export}}}""");
            if (path == "/t/tabc1234/manage/v1/config/apply" && req.Method == HttpMethod.Post)
            {
                posts++;
                return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent(
                    """{"error":"not_on_ino_storage_yet","message":"Program and tier changes through `ino apply` are not available yet for firms on Ino storage; they arrive in a later release."}""",
                    Encoding.UTF8, "application/json") };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        await h.AddProfile();
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "login")).Code);
        var dir = Path.Combine(h.Dir, "setup");
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "init", dir)).Code);
        var program = Path.Combine(dir, "program/program.yaml");
        File.WriteAllText(program, File.ReadAllText(program).Replace("pointvalue: 0.01", "pointvalue: 0.02"));
        var (code, output, err) = await h.Run("--profile", "dev", "apply", dir, "--yes");
        Assert.True(code == ExitCodes.Ok, err + output);
        Assert.Equal(1, posts);
        var all = output + err;
        Assert.Contains("Not applied: Program and tier changes", all);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(all, "Not applied:"));
    }

    [Theory]      // E2E TR finding 13: a preview with no effect needs no --allow-member-impact
    [InlineData("""{"engineOn":true,"movements":[],"grants":[],"locked":[]}""", true)]
    [InlineData("""{"engineOn":true,"movements":[{"action":"Upgrade","to":"GOLD","members":0}],"grants":[{"vouchers":0}],"locked":[]}""", true)]
    [InlineData("""{"engineOn":false,"movements":[],"grants":[],"locked":[]}""", false)]      // off: the tiers decide later
    [InlineData("""{"engineOn":true,"approximate":true,"movements":[],"grants":[],"locked":[]}""", false)]    // an estimate: a few members may be missed
    [InlineData("""{"movements":[],"grants":[],"locked":[]}""", false)]                       // unknown: has effect
    [InlineData("""{"movements":[{"action":"Upgrade","to":"GOLD","members":2}],"grants":[],"locked":[]}""", false)]
    [InlineData("""{"movements":[],"grants":[{"vouchers":1}],"locked":[]}""", false)]
    [InlineData("""{"movements":[],"grants":[],"locked":[{"tier":"GOLD","members":1}]}""", false)]
    public void A_preview_without_effect_needs_no_flag(string report, bool none) =>
        Assert.Equal(none, Commands.NoEffect(JsonNode.Parse(report) as JsonObject));

    [Fact]
    public void An_estimated_effect_says_so()
    {
        static string Text(string json) => Commands.ImpactText(JsonNode.Parse(json) as JsonObject);
        Assert.Contains("estimates from a random part", Text("""{"engineOn":true,"approximate":true,"movements":[],"grants":[],"locked":[]}"""));
        Assert.DoesNotContain("estimates", Text("""{"engineOn":true,"approximate":false,"movements":[],"grants":[],"locked":[]}"""));
    }

    [Fact]      // E2E TR re-test 20: apply shows a tier rule as the plan does, not as an escaped JSON string
    public void Apply_values_read_like_the_plan()
    {
        Assert.Equal("""{"op":"AND","children":[]}""", Commands.Value(JsonValue.Create("""{"op":"AND","children":[]}"""), "(empty)"));
        Assert.Equal("Son 12 ayda 4.500 TL", Commands.Value(JsonValue.Create("Son 12 ayda 4.500 TL"), "(empty)"));
        Assert.Equal("4500", Commands.Value(JsonValue.Create(4500), "(empty)"));
        Assert.Equal("(default)", Commands.Value(null, "(default)"));
    }

    [Fact]      // E2E TR re-test note: long texts that differ only at the end show the difference in the plan
    public void Long_texts_are_cut_where_they_differ()
    {
        var head = new string('x', 120);
        var (from, to) = SetupPlan.ShowPair("s:" + head + " hediye çeki.", "s:" + head + " hediye çeki (60 gün geçerli).");
        Assert.NotEqual(from, to);
        Assert.Contains("(60 gün geçerli)", to);
        Assert.StartsWith("…", to);
        Assert.Equal(("short", "other"), SetupPlan.ShowPair("s:short", "s:other"));
    }
}
