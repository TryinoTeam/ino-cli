using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Ino.Cli.Tests;

/// <summary>P1.3 (docs/MCP_CLI_P1_LOG.md): `ino plan` compares the setup folder with the firm's export and changes nothing.</summary>
public class PlanCommandTests
{
    static string Jwt(object claims) => "e30." + Convert.ToBase64String(Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(claims))).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".sig";

    const string Base = """
        {"schemaVersion":1,"tenant":"tabc1234","environment":"test","exportedAt":"2026-11-27T12:00:00Z",
         "sections":{"program":{"exported":true},"tiers":{"exported":true,"benefits":{"exported":true}},"channels":{"exported":true},
                     "webhooks":{"exported":true},"translations":{"exported":false,"reason":"Not managed."}},
         "program":{"values":{"name":"Harbor Rewards","pointvalue":0.01,"roundingmode":"HALF_UP","programstatus":"DRAFT","earnrateoverrides":"SHOES:2:10;BAGS:1:5",
                              "smsverificationrequired":false,"maxredeempercent":null},
                    "notExported":["pointpendingdays"],"needsTargetCredentials":["smsverificationrequired"]},
         "tiers":{"tiers":[{"tiercode":"GOLD","name":"Gold","rank":2,"rule":"{\"op\":\"AND\",\"children\":[]}"}],
                  "benefits":[{"name":"Birthday","benefittype":"VOUCHER","value":10,"tier":"GOLD","voucherBatch":"WELCOME10","voucherBatchLinked":true}]},
         "channels":[{"code":"STORE_TILLS","backdateDays":14,"walletPercent":25,"walletCap":null}],
         "webhooks":[{"name":"CRM sync","description":null,"channelCode":"ADMIN","host":"hooks.example.test","urlSha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","events":"all",
                       "originChannels":[],"storeIds":[],"signatureScheme":"BOTH","timeoutMs":10000,"maxConcurrency":4,"maxBacklog":10000,
                       "backlogMaxAgeHours":168,"paused":false,"credential":null}],
         "references":{"segments":[],"stores":[],"brands":[],"categories":[],"products":[],"voucherBatches":["WELCOME10"]},
         "warnings":[],
         "fieldTypes":{"program":{"name":"String","pointvalue":"Decimal","roundingmode":"Picklist","programstatus":"Picklist","earnrateoverrides":"String",
                                  "smsverificationrequired":"Boolean","maxredeempercent":"Decimal","pointpendingdays":"Integer"},
                       "tier":{"tiercode":"String","name":"String","rank":"Integer","rule":"Memo"},
                       "benefit":{"name":"String","benefittype":"Picklist","value":"Decimal"}},
         "inactiveTierCodes":[]}
        """;

    sealed class Firm
    {
        public JsonObject Export = JsonNode.Parse(Base)!.AsObject();
        public RouteHandler Handler(Func<string> token) => new((req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/oauth/token" => RouteHandler.Json($$"""{"access_token":"{{token()}}","refresh_token":"rt-1"}"""),
            "/t/tabc1234/manage/v1/config" => RouteHandler.Json($$"""{"data":{{Export.ToJsonString()}}}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
    }

    static async Task<(Harness H, Firm F, string Dir)> Folder()
    {
        var h = new Harness();
        var f = new Firm();
        h.Browser = async url =>
        {
            var q = System.Web.HttpUtility.ParseQueryString(url.Query);
            _ = Task.Run(async () => { using var c = new HttpClient(); await c.GetAsync($"{q["redirect_uri"]}?code=code-1&state={q["state"]}"); });
            await Task.CompletedTask;
        };
        h.Auth = f.Handler(() => Jwt(new { ino_tenant = "tabc1234", ino_env = "test", name = "Dana Whitfield", scope = "offline_access integration:read", exp = 1900000000 }));
        await h.AddProfile();
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "login")).Code);
        var dir = Path.Combine(h.Dir, "setup");
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "init", dir)).Code);
        return (h, f, dir);
    }

    static void Edit(string dir, string rel, string from, string to)
    {
        var p = Path.Combine(dir, rel);
        var text = File.ReadAllText(p);
        Assert.Contains(from, text);
        File.WriteAllText(p, text.Replace(from, to));
    }

    [Fact]
    public async Task A_fresh_folder_has_no_changes_and_equal_values_in_other_forms_stay_equal()
    {
        var (h, f, dir) = await Folder();
        using var hh = h;
        var (code, output, err) = await h.Run("--profile", "dev", "plan", dir);
        Assert.True(code == ExitCodes.Ok, err);
        Assert.Contains("No changes.", output);
        Assert.Contains("translations: not managed", output);
        Assert.Contains("webhooks: no change", output);
        Assert.Contains("Summary:\n", output);
        Assert.DoesNotContain("https://", File.ReadAllText(Path.Combine(dir, "webhooks/webhooks.yaml")));
        // The same values written differently by the firm: trailing zeros, earn-rate order and case, rule spacing.
        f.Export["program"]!["values"]!["pointvalue"] = JsonValue.Create(0.0100m);
        f.Export["program"]!["values"]!["earnrateoverrides"] = "bags:1.0:5; SHOES:2:10";
        f.Export["tiers"]!["tiers"]![0]!["rule"] = "{ \"op\": \"AND\", \"children\": [] }";
        var again = (await h.Run("--profile", "dev", "plan", dir)).Out;
        Assert.True(again.Contains("No changes."), again);
        // The tier still matches when the firm wrote its code in another case or with spaces; that difference itself is shown (review P1.3 T-2).
        f.Export["tiers"]!["tiers"]![0]!["tiercode"] = " gold ";
        var cased = (await h.Run("--profile", "dev", "plan", dir)).Out;
        Assert.Contains("~ GOLD.tiercode:  gold  → GOLD", cased);
        Assert.DoesNotContain("+ GOLD", cased);
    }

    [Fact]
    public async Task Changes_are_shown_by_section_and_nothing_unmanaged_is_removed()
    {
        var (h, f, dir) = await Folder();
        using var hh = h;
        Edit(dir, "program/program.yaml", "pointvalue: 0.01", "pointvalue: 0.02");
        Edit(dir, "program/program.yaml", "smsverificationrequired: false", "smsverificationrequired: true");
        // The firm since: another program status, an extra tier, GOLD inactive, benefits it cannot export, a channel the folder does not have.
        f.Export["program"]!["values"]!["programstatus"] = "PUBLISHED";
        f.Export["tiers"]!["tiers"] = JsonNode.Parse("""[{"tiercode":"SILVER","name":"Silver","rank":1}]""");
        f.Export["inactiveTierCodes"] = JsonNode.Parse("""["GOLD"]""");
        f.Export["sections"]!["tiers"]!["benefits"] = JsonNode.Parse("""{"exported":false,"reason":"no"}""");
        f.Export["tiers"]!.AsObject().Remove("benefits");
        f.Export["channels"]!.AsArray().Add(JsonNode.Parse("""{"code":"WEB","backdateDays":3,"walletPercent":null,"walletCap":null}"""));
        // A field the folder does not have is not managed (removed from the folder file).
        var programPath = Path.Combine(dir, "program/program.yaml");
        File.WriteAllLines(programPath, File.ReadAllLines(programPath).Where(l => !l.TrimStart().StartsWith("maxredeempercent:")));

        var (code, output, err) = await h.Run("--profile", "dev", "plan", dir, "--json");
        Assert.True(code == ExitCodes.Ok, err);
        var plan = JsonNode.Parse(output)!;
        var changes = plan["changes"]!.AsArray().Select(c => $"{c!["section"]}|{c["key"]}|{c["field"]}|{c["action"]}|{c["from"]}|{c["to"]}").ToList();
        Assert.Contains("program||pointvalue|change|0.01|0.02", changes);
        Assert.Contains("tiers|GOLD||reactivate||", changes);
        Assert.Contains("tiers|SILVER||remove||", changes);
        Assert.Contains("channels|WEB||reset||defaults", changes);
        Assert.DoesNotContain(changes, c => c.Contains("programstatus") || c.StartsWith("benefits") || c.Contains("maxredeempercent"));
        Assert.Contains(plan["byEnvironment"]!.AsArray(), c => c!["field"]!.ToString() == "programstatus");
        var warnings = plan["warnings"]!.AsArray().Select(w => w!.ToString()).ToList();
        Assert.Contains(warnings, w => w.Contains("smsverificationrequired needs the firm's own credentials"));
        Assert.Contains(warnings, w => w.Contains("benefits could not be compared"));

        var (_, human, _) = await h.Run("--profile", "dev", "plan", dir);
        Assert.Contains("~ pointvalue (value of 1 point): 0.01 → 0.02", human);
        Assert.Contains("Nothing was changed.", human);
    }

    [Fact]
    public async Task Webhooks_match_by_url_hash_and_a_new_one_needs_its_url_at_apply()
    {
        var (h, f, dir) = await Folder();
        using var hh = h;
        // The firm since: the endpoint renamed, listening to two events only, plus one the folder does not have.
        f.Export["webhooks"]![0]!["name"] = "CRM sync (old)";
        f.Export["webhooks"]![0]!["events"] = JsonNode.Parse("""["member.created","member.updated"]""");
        f.Export["webhooks"]!.AsArray().Add(JsonNode.Parse("""{"name":"Extra","channelCode":"ADMIN","host":"x.test","urlSha256":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","events":"all","originChannels":[],"storeIds":[],"signatureScheme":"BOTH","timeoutMs":10000,"maxConcurrency":4,"maxBacklog":10000,"backlogMaxAgeHours":168,"paused":false,"credential":null}"""));
        // The folder gets an endpoint the firm does not have.
        File.AppendAllText(Path.Combine(dir, "webhooks/webhooks.yaml"), "- name: New\n  host: new.test\n  urlSha256: cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc\n  events: all\n");
        var (code, output, err) = await h.Run("--profile", "dev", "plan", dir, "--json");
        Assert.True(code == ExitCodes.Ok, err);
        var plan = JsonNode.Parse(output)!;
        var changes = plan["changes"]!.AsArray().Select(c => $"{c!["key"]}|{c["field"]}|{c["action"]}|{c["from"]}|{c["to"]}").ToList();
        Assert.Contains("CRM sync (ADMIN, aaaaaaaa)|name|change|CRM sync (old)|CRM sync", changes);
        Assert.Contains("CRM sync (ADMIN, aaaaaaaa)|events|change|[member.created,member.updated]|all", changes);
        Assert.Contains("Extra (ADMIN, bbbbbbbb)||remove||", changes);
        Assert.Contains(changes, c => c.StartsWith("New (ADMIN, cccccccc)") && c.Contains("|add|"));
        Assert.Contains(plan["warnings"]!.AsArray(), w => w!.ToString().Contains("will ask for its URL"));

        // The same receiver under another channel is another endpoint, not a duplicate (review P1.2b K1).
        f.Export["webhooks"]!.AsArray().Add(JsonNode.Parse(f.Export["webhooks"]![0]!.ToJsonString().Replace("\"ADMIN\"", "\"STORE_TILLS\"")));
        var two = JsonNode.Parse((await h.Run("--profile", "dev", "plan", dir, "--json")).Out)!;
        Assert.Contains(two["changes"]!.AsArray(), c => c!["key"]!.ToString().Contains("STORE_TILLS") && c["action"]!.ToString() == "remove");
        Assert.DoesNotContain(two["warnings"]!.AsArray(), w => w!.ToString().Contains("same channel and URL"));
    }

    [Fact]
    public async Task A_deleted_list_is_not_managed_never_removed()
    {
        var (h, f, dir) = await Folder();
        using var hh = h;
        var tiers = Path.Combine(dir, "program/tiers.yaml");
        File.WriteAllLines(tiers, File.ReadAllLines(tiers).TakeWhile(l => !l.StartsWith("tiers:")).Append("benefits:"));   // tiers gone, benefits empty
        var (code, output, err) = await h.Run("--profile", "dev", "plan", dir, "--json");
        Assert.True(code == ExitCodes.Ok, err);
        var plan = JsonNode.Parse(output)!;
        Assert.Empty(plan["changes"]!.AsArray());                                     // no "remove GOLD", no benefit removed
        Assert.Contains(plan["warnings"]!.AsArray(), w => w!.ToString().Contains("has no tiers"));
    }

    [Fact]
    public async Task Unsafe_or_mistyped_files_other_firms_and_old_engines_are_refused()
    {
        var (h, f, dir) = await Folder();
        using var hh = h;
        var program = Path.Combine(dir, "program/program.yaml");
        var good = File.ReadAllText(program);

        async Task<string> Refused(string why)
        {
            var (code, _, err) = await h.Run("--profile", "dev", "plan", dir);
            Assert.Equal(ExitCodes.Usage, code);
            Assert.Contains(why, err);
            return err;
        }
        File.WriteAllText(program, "values: &a\n  name: x\nother: *a\n");
        await Refused("anchor");
        File.WriteAllText(program, "values: !!python/object:os.system\n  name: x\n");
        await Refused("is not allowed");
        File.WriteAllText(program, string.Concat(Enumerable.Repeat("- ", 40)) + "x\n");
        await Refused("nested deeper");
        File.WriteAllText(program, "values:\n  name: a\n  name: b\n");
        await Refused("twice");
        File.WriteAllText(program, good.Replace("pointvalue: 0.01", "pointvalue: 0,02"));
        await Refused("is not a valid Decimal");
        File.WriteAllText(program, "values: !<tag:a%1B[2J> x\n");                    // a tag the parser cannot even read: no stack trace
        Assert.DoesNotContain('\u001b', await Refused("not valid YAML"));
        File.WriteAllText(program, "values:\n  \"k\\e[2J\": 1\n");                  // an escape in a key never reaches the terminal
        var (_, escOut, escErr) = await h.Run("--profile", "dev", "plan", dir);
        Assert.DoesNotContain('\u001b', escOut + escErr);
        File.WriteAllText(program, good);
        var channels = Path.Combine(dir, "channels/settings.yaml");
        var goodChannels = File.ReadAllText(channels);
        File.WriteAllText(channels, "channels: x\n");
        await Refused("must be a list");
        File.WriteAllText(channels, goodChannels);

        f.Export["tenant"] = "tother99";
        var other = await Refused("--other-firm");
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "plan", dir, "--other-firm")).Code);
        f.Export["tenant"] = "tabc1234";
        f.Export.Remove("fieldTypes");
        await Refused("too old");
    }

    [Fact]
    public async Task Plan_shows_what_apply_would_refuse_and_what_belongs_in_Power_Apps()     // E2E TR findings 9-12
    {
        var (h, f, dir) = await Folder();
        using var hh = h;
        f.Export["fieldTypes"]!["program"]!["expirymode"] = "Picklist";
        f.Export["fieldTypes"]!["program"]!["defaultpointvaliddays"] = "Integer";
        f.Export["fieldTypes"]!["program"]!["currencycode"] = "String";
        f.Export["program"]!["values"]!["expirymode"] = null;
        f.Export["program"]!["values"]!["defaultpointvaliddays"] = null;
        f.Export["program"]!["values"]!["currencycode"] = null;
        f.Export["fieldOptions"] = JsonNode.Parse("""{"program":{"roundingmode":["BANKERS","HALF_UP","UP","DOWN"],"expirymode":["NEVER","DAYS_AFTER_EARN","END_OF_YEAR"]},"tier":{},"benefit":{"benefittype":["EARN_MULTIPLIER","VOUCHER"]}}""");
        f.Export["applicable"] = JsonNode.Parse("""{"program":["pointvalue","roundingmode","expirymode","defaultpointvaliddays"],"tier":[],"benefit":[]}""");
        File.Delete(Path.Combine(dir, "program/program.yaml"));
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "init", dir, "--force")).Code);
        var yaml = Path.Combine(dir, "program/program.yaml");
        File.WriteAllText(yaml, System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(yaml).Replace("roundingmode: HALF_UP", "roundingmode: HALFUP"),
            @"(?m)^  (defaultpointvaliddays|currencycode):.*$", m => m.Groups[1].Value == "currencycode" ? "  currencycode: TRY" : "  defaultpointvaliddays: 365"));

        var (code, output, err) = await h.Run("--profile", "dev", "plan", dir);
        Assert.True(code == ExitCodes.Business, err);                // problems fail the plan (re-test 9)
        Assert.Contains("program: 3 change(s) (1 of them in Power Apps)", output);
        Assert.Contains("✗ program.roundingmode: 'HALFUP' is not an option. Options: BANKERS, HALF_UP, UP, DOWN.", output);
        Assert.Contains("✗ program.defaultpointvaliddays needs expirymode: DAYS_AFTER_EARN (it is empty: points never expire).", output);
        Assert.Contains("Change in Power Apps → Ino Loyalty → Program Settings", output);
        Assert.Matches(@"Program Settings[^\n]*\n  ~ currencycode", output);

        (code, output, err) = await h.Run("--profile", "dev", "apply", dir, "--yes");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("Fix the folder first", err + output);
    }

    [Fact]
    public async Task A_mode_change_asks_to_empty_the_field_the_new_mode_clears()      // E2E TR re-test 19
    {
        var (h, f, dir) = await Folder();
        using var hh = h;
        foreach (var (k, t) in new[] { ("expirymode", "Picklist"), ("defaultpointvaliddays", "Integer"), ("expiryyearendmonths", "Integer") })
            f.Export["fieldTypes"]!["program"]![k] = t;
        f.Export["program"]!["values"]!["expirymode"] = "END_OF_YEAR";
        f.Export["program"]!["values"]!["defaultpointvaliddays"] = null;
        f.Export["program"]!["values"]!["expiryyearendmonths"] = 0;
        File.Delete(Path.Combine(dir, "program/program.yaml"));
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "init", dir, "--force")).Code);
        var yaml = Path.Combine(dir, "program/program.yaml");
        File.WriteAllText(yaml, System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(yaml), @"(?m)^  (expirymode|defaultpointvaliddays):.*$",
            m => m.Groups[1].Value == "expirymode" ? "  expirymode: DAYS_AFTER_EARN" : "  defaultpointvaliddays: 365"));

        var (code, output, _) = await h.Run("--profile", "dev", "plan", dir);
        Assert.Equal(ExitCodes.Business, code);
        Assert.Contains("✗ program.expiryyearendmonths needs expirymode: END_OF_YEAR (it is DAYS_AFTER_EARN). Empty it in the folder", output);
        Assert.DoesNotContain("✗ program.defaultpointvaliddays", output);

        File.WriteAllText(yaml, System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(yaml), @"(?m)^  expiryyearendmonths:.*$", "  expiryyearendmonths:"));
        (code, output, _) = await h.Run("--profile", "dev", "plan", dir);
        Assert.Equal(ExitCodes.Ok, code);
        Assert.DoesNotContain("Problems", output);
    }

    [Fact]
    public async Task A_setting_newer_than_the_folder_is_named_and_a_welcome_rule_change_explains_waiting_members()      // E2E TR welcome re-test
    {
        var (h, f, dir) = await Folder();
        using var hh = h;
        f.Export["fieldTypes"]!["program"]!["welcomebonusrelease"] = "Picklist";
        f.Export["program"]!["values"]!["welcomebonusrelease"] = "AFTER_FIRST_PURCHASE";
        var (code, output, _) = await h.Run("--profile", "dev", "plan", dir);
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("The firm has program settings the folder does not list; they stay as they are: welcomebonusrelease.", output);
        Assert.DoesNotContain("Members already waiting", output);

        Edit(dir, "program/program.yaml", "  maxredeempercent: \n", "  maxredeempercent: \n  welcomebonusrelease: IMMEDIATELY\n");
        (code, output, var err) = await h.Run("--profile", "dev", "plan", dir);
        Assert.True(code == ExitCodes.Ok, output + err + File.ReadAllText(Path.Combine(dir, "program/program.yaml")));
        Assert.DoesNotContain("does not list", output);
        Assert.Contains("Members already waiting for a welcome bonus keep the rule they joined under", output);
    }

    [Fact]
    public async Task A_channel_with_only_defaults_left_out_of_the_folder_is_no_change()      // E2E TR re-test note
    {
        var (h, f, dir) = await Folder();
        using var hh = h;
        f.Export["channels"]!.AsArray().Add(JsonNode.Parse("""{"code":"MODERN_ECOM","backdateDays":null,"walletPercent":null,"walletCap":null}"""));
        var (code, output, _) = await h.Run("--profile", "dev", "plan", dir);
        Assert.Equal(ExitCodes.Ok, code);
        Assert.DoesNotContain("MODERN_ECOM", output);
        Assert.Contains("No changes.", output);
    }

    [Fact]
    public async Task A_channel_the_firm_lacks_is_left_out_with_a_warning()      // E2E TR promote preview: a test firm's sample channel
    {
        var (h, f, dir) = await Folder();
        using var hh = h;
        var yaml = Path.Combine(dir, "channels/settings.yaml");
        File.AppendAllText(yaml, "- code: EXAMPLE_POS\n  backdateDays: 7\n");
        var (code, output, _) = await h.Run("--profile", "dev", "plan", dir);
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("channels EXAMPLE_POS: tabc1234 (test) has no such channel; its settings are left out", output);
        Assert.Contains("No changes.", output);
    }
}
