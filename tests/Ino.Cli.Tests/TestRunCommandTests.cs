using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Ino.Cli.Tests;

/// <summary>`ino test run`: scenarios call channel operations signed with the profile, check the answers, carry saved values to later steps, use a
/// new run id each time, stop a scenario at its first failing step, and never run on a live profile.</summary>
public class TestRunCommandTests
{
    [Fact]
    public async Task Scenarios_check_answers_carry_saved_values_and_report_failures()
    {
        using var h = new Harness();
        var bodies = new List<JsonNode>();
        h.Api = new RouteHandler((req, body) =>
        {
            var sent = JsonNode.Parse(Encoding.UTF8.GetString(body))!;
            bodies.Add(sent);
            var op = req.RequestUri!.AbsolutePath.Split('/')[^1];
            var json = op switch
            {
                "customer.create" => "{\"ResponseCode\":\"SUCCESS\",\"Data\":{\"CustomerId\":\"" + sent["customerId"] + "\"}}",
                "transaction.create" => "{\"ResponseCode\":\"SUCCESS\",\"Data\":{\"PointsEarned\":120,\"TransactionId\":\"T-9\"}}",
                _ => "{\"ResponseCode\":\"SUCCESS\",\"Data\":{\"Balance\":100}}",
            };
            var res = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            res.Headers.Date = DateTimeOffset.UtcNow;
            return res;
        });
        await h.AddProfile();
        var dir = Path.Combine(h.Dir, "tests");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "01-earn.yaml"), """
            name: Earn on a first order
            steps:
            - call: customer.create
              body: { customerId: "m-${run}", firstName: Avery, lastName: Collins }
              save: { member: data.customerId }
            - call: transaction.create
              body: { customerId: "${member}", transactionId: "t-${run}", totalAmount: 120 }
              expect: { status: 200, responseCode: SUCCESS, data.pointsEarned: 120 }
            """);
        File.WriteAllText(Path.Combine(dir, "02-balance.yaml"), """
            name: Balance after the order
            steps:
            - call: customer.get360
              body: { customerId: "m-${run}" }
              expect: { data.balance: 120 }
            - call: customer.get360
              body: { customerId: "never-called" }
            """);
        var (code, output, err) = await h.Run("test", "run", dir);
        Assert.Equal(ExitCodes.Business, code);
        Assert.Contains("PASS  Earn on a first order", output);
        Assert.Contains("FAIL  Balance after the order", output);
        Assert.Contains("data.balance: expected 120, got 100", output);
        Assert.Contains("1 of 2 scenario(s) passed", output);
        Assert.Equal(3, bodies.Count);                                       // the failing scenario stopped at its first step
        var member = bodies[0]["customerId"]!.ToString();
        Assert.StartsWith("m-uat", member);
        Assert.Equal(member, bodies[1]["customerId"]!.ToString());           // saved and reused
        Assert.Equal(member, bodies[2]["customerId"]!.ToString());           // the same run id across scenarios
        Assert.Equal(120m, bodies[1]["totalAmount"]!.GetValue<decimal>());    // plain numbers are numbers

        // A new run gets new ids.
        bodies.Clear();
        await h.Run("test", "run", dir);
        Assert.NotEqual(member, bodies[0]["customerId"]!.ToString());
    }

    [Fact]
    public async Task A_live_profile_or_an_unknown_operation_or_value_is_refused_before_any_call()
    {
        using var h = new Harness();
        var calls = 0;
        h.Api = new RouteHandler((_, _) => { calls++; return new HttpResponseMessage(HttpStatusCode.OK); });
        await h.AddProfile("live", env: "live");
        var dir = Path.Combine(h.Dir, "tests");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "a.yaml"), "name: A\nsteps:\n- call: customer.get360\n  body: { customerId: x }\n");
        var (code, _, err) = await h.Run("--profile", "live", "test", "run", dir);
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("never a live one", err);
        await h.AddProfile("dev");
        File.WriteAllText(Path.Combine(dir, "a.yaml"), "name: A\nsteps:\n- call: customer.delete\n");
        (code, _, err) = await h.Run("--profile", "dev", "test", "run", dir);
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("not a channel operation", err);
        File.WriteAllText(Path.Combine(dir, "a.yaml"), "name: A\nsteps:\n- call: customer.get360\n  body: { customerId: \"${nope}\" }\n");
        (code, _, err) = await h.Run("--profile", "dev", "test", "run", dir);
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("${nope}", err);
        Assert.Equal(0, calls);
    }

    [Fact]      // E2E TR K3: ${digits} for phones, ${uuid} anywhere, and a requestId on every call
    public async Task Each_call_gets_a_request_id_and_runs_have_digits_and_uuids()
    {
        var dir = Directory.CreateTempSubdirectory("ino-tests").FullName;
        var file = Path.Combine(dir, "a.yaml");
        File.WriteAllText(file, """
            name: Phones
            steps:
              - call: customer.create
                body: { fullName: Elif Yıldırım, mobilePhone: "+90555${digits}", note: "${uuid}" }
              - call: customer.get360
                body: { requestId: "${uuid}", mobilePhone: "+90555${digits}" }
            """);
        var bodies = new List<System.Text.Json.Nodes.JsonObject?>();
        await TestRun.RunAsync(file, "uat1", (op, body, _) => { bodies.Add(body); return Task.FromResult(new ChannelResponse(200, "POST", "/x", System.Text.Json.Nodes.JsonNode.Parse("{}"), "{}", null, null, null, null)); }, default);
        Assert.Equal(2, bodies.Count);
        Assert.All(bodies, b => Assert.True(Guid.TryParse(b!["requestId"]!.ToString(), out _)));
        Assert.NotEqual(bodies[0]!["requestId"]!.ToString(), bodies[1]!["requestId"]!.ToString());
        Assert.Matches(@"^\+90555\d{8}$", bodies[0]!["mobilePhone"]!.ToString());
        Assert.Equal(bodies[0]!["mobilePhone"]!.ToString(), bodies[1]!["mobilePhone"]!.ToString());
        Assert.True(Guid.TryParse(bodies[0]!["note"]!.ToString(), out _));
    }
}
