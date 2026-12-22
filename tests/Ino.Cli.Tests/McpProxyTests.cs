using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Ino.Cli.Tests;

/// <summary>P2.1 `ino mcp proxy`: JSON-RPC lines go to the tenant's remote MCP with the profile's Ino sign-in; answers come back line by line,
/// notifications get none, a 401 refreshes once, and the token never reaches the client.</summary>
public class McpProxyTests
{
    static string Jwt(object claims) => "e30." + Convert.ToBase64String(Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(claims))).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".sig";

    [Fact]
    public async Task Lines_go_to_the_remote_mcp_with_a_fresh_sign_in_and_answers_come_back()
    {
        using var h = new Harness();
        var tokens = 0;
        var seen = new List<(string Auth, string Path, string Body)>();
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
            {
                tokens++;
                return RouteHandler.Json($$"""{"access_token":"{{Jwt(new { ino_tenant = "tabc1234", ino_env = "test", scope = "offline_access docs:read integration:read", exp = 1900000000, n = tokens })}}","refresh_token":"rt-{{tokens}}"}""");
            }
            if (path == "/t/tabc1234/mcp")
            {
                var text = Encoding.UTF8.GetString(body);
                seen.Add((req.Headers.Authorization!.ToString(), req.RequestUri.PathAndQuery, text));
                if (seen.Count == 2) return new HttpResponseMessage(HttpStatusCode.Unauthorized);            // an expired token: refreshed once
                if (text.Contains("notifications/")) return new HttpResponseMessage(HttpStatusCode.Accepted);
                var id = JsonNode.Parse(text)!["id"]!.ToJsonString();
                return RouteHandler.Json("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"ok\":true}}");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        await h.AddProfile();
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "login")).Code);
        var afterLogin = tokens;
        h.McpIn = new MemoryStream(Encoding.UTF8.GetBytes(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}\n" +
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}\n" +
            "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}\n"));
        var output = new MemoryStream();
        h.McpOut = output;
        var (code, _, err) = await h.Run("--profile", "dev", "mcp", "proxy", "--toolsets", "integration");
        Assert.True(code == ExitCodes.Ok, err);
        var lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(["1", "2"], lines.Select(l => JsonNode.Parse(l)!["id"]!.ToJsonString()));   // the notification got no answer
        Assert.All(seen, s => Assert.StartsWith("Bearer ", s.Auth));
        Assert.All(seen, s => Assert.Equal("/t/tabc1234/mcp?toolsets=integration", s.Path));
        Assert.Equal(4, seen.Count);                         // initialize, tools/list refused once then sent again, the notification
        Assert.NotEqual(seen[1].Auth, seen[2].Auth);         // the 401 got a new token
        Assert.Equal(afterLogin + 2, tokens);                // one refresh at start, one after the 401
        Assert.DoesNotContain("Bearer", Encoding.UTF8.GetString(output.ToArray()));
    }

    [Fact]
    public async Task A_tool_call_Ino_could_not_answer_is_a_readable_tool_result_and_other_calls_stay_rpc_errors()
    {
        // F8 (20M load test): the proxy's own failures reached the model as a .NET sentence in a JSON-RPC error, which clients show as a broken server.
        using var h = new Harness();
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
                return RouteHandler.Json($$"""{"access_token":"{{Jwt(new { ino_tenant = "tabc1234", ino_env = "test", scope = "offline_access", exp = 1900000000 })}}","refresh_token":"rt"}""");
            if (path == "/t/tabc1234/mcp")
            {
                var r = new HttpResponseMessage(HttpStatusCode.GatewayTimeout) { Content = new StringContent("<html>504</html>", Encoding.UTF8, "text/html") };
                r.Headers.Add("x-azure-ref", "ref-504");
                return r;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        await h.AddProfile();
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "login")).Code);
        h.McpIn = new MemoryStream(Encoding.UTF8.GetBytes(
            "{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"tools/call\",\"params\":{\"name\":\"ino_insights_query\",\"arguments\":{}}}\n" +
            "{\"jsonrpc\":\"2.0\",\"id\":8,\"method\":\"tools/list\"}\n"));
        var output = new MemoryStream();
        h.McpOut = output;
        Assert.Equal(ExitCodes.Ok, (await h.Run("--profile", "dev", "mcp", "proxy")).Code);
        var lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!).ToArray();
        var call = lines.Single(l => l["id"]!.GetValue<int>() == 7);
        Assert.Null(call["error"]);
        Assert.True(call["result"]!["isError"]!.GetValue<bool>());
        var text = call["result"]!["content"]![0]!["text"]!.ToString();
        Assert.Contains("504", text);
        Assert.Contains("ref-504", text);
        Assert.DoesNotContain("HttpClient", text);
        Assert.False(text.EndsWith(' '));
        var list = lines.Single(l => l["id"]!.GetValue<int>() == 8);
        Assert.Equal(-32000, list["error"]!["code"]!.GetValue<int>());
    }
}
