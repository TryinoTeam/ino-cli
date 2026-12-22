using System.Net;
using System.Text.Json.Nodes;
using Ino.Cli;

namespace Ino.Cli.Tests;

/// <summary>F7 (field test 2026-12-22): a refusal from the firewall in front of Ino is named as the firewall's, on every path, with its reference.</summary>
public class HttpRefusalTests
{
    const string Blocked = """{"error":"blocked_by_firewall","error_description":"A firewall in front of Ino refused this request before it reached Ino.","reference":"ref-77"}""";

    static FakeHandler Firewall(string body = Blocked) => new(HttpStatusCode.Forbidden, body, r =>
    {
        r.Content.Headers.ContentType = new("text/html");      // Front Door does not say JSON
        r.Headers.TryAddWithoutValidation("x-azure-ref", "ref-77");
    });

    [Fact]
    public void Only_what_is_not_inos_own_answer_is_explained()
    {
        Assert.Equal(ExitCodes.Blocked, HttpRefusal.Explain(403, HttpRefusal.Parse(Blocked), null)!.ExitCode);
        // The placeholder of a policy whose reference was not filled in is not shown; the header's is.
        Assert.Contains("ref-9", HttpRefusal.Explain(403, JsonNode.Parse("""{"error":"blocked_by_firewall","reference":"{{azure-ref}}"}"""), "ref-9")!.Hint);
        Assert.Null(HttpRefusal.Explain(403, JsonNode.Parse("""{"error":"forbidden"}"""), "ref-9"));
        Assert.Null(HttpRefusal.Explain(403, null, null));                 // no reference: nothing says a gateway answered
        Assert.Equal(ExitCodes.Auth, HttpRefusal.Explain(403, null, "ref-9")!.ExitCode);
        var gateway = HttpRefusal.Explain(502, HttpRefusal.Parse("<html>Bad gateway</html>"), "ref-9")!;
        Assert.Equal((ExitCodes.Network, "UNAVAILABLE"), (gateway.ExitCode, gateway.Code));      // the code every retry loop of a write keys on
        Assert.Null(HttpRefusal.Explain(503, JsonNode.Parse("""{"ResponseCode":"SERVICE_UNAVAILABLE"}"""), "ref-9"));
        Assert.Null(HttpRefusal.Parse("<html>{</html>"));
        // Whatever answered may not write control characters to the terminal.
        Assert.DoesNotContain("\u001b", HttpRefusal.Explain(403, JsonNode.Parse("{\"error\":\"blocked_by_firewall\",\"reference\":\"a\\u001b[31mb\"}"), null)!.Hint);
    }

    [Fact]
    public async Task A_signed_call_the_firewall_refused_exits_8_with_the_reference()
    {
        using var h = new Harness();
        await h.AddProfile();
        h.Http = Firewall();
        var (code, output, err) = await h.Run("api", "call", "customer.get360", "--data", "{}");
        Assert.Equal(ExitCodes.Blocked, code);
        Assert.Contains("ref-77", output + err);
        Assert.Contains("firewall", output + err);
    }

    [Fact]
    public async Task Doctor_does_not_take_the_firewalls_403_for_an_accepted_signature()
    {
        using var h = new Harness();
        await h.AddProfile();
        h.Http = Firewall();
        var (code, output, _) = await h.Run("doctor");
        Assert.NotEqual(ExitCodes.Ok, code);
        Assert.DoesNotContain("signature accepted", output);
        Assert.Contains("firewall", output);
    }
}
