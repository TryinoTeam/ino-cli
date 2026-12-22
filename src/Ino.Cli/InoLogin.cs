using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Ino.Cli;

/// <summary>
/// MCP/CLI P0c.1c (docs/MCP_CLI_P0C.md): `ino login / logout` against Ino Auth. Authorization code + PKCE (S256) through the system browser and a
/// loopback listener on a free port (RFC 8252); the tenant comes from the profile's address (…/t/&lt;tenant&gt;) and is sent as ino_tenant.
/// Only the refresh token is kept, in the keychain under "login:&lt;profile&gt;"; access tokens live in memory. A file lock serialises refreshes
/// (`ino mcp serve` and a terminal share one refresh token: N8 / major 8).
/// </summary>
public static class InoLogin
{
    public const string ClientId = "ino-cli";
    public const string DefaultScopes = "offline_access docs:read integration:read loyalty:read";
    /// <summary>Ino Console K2.1b2: a My Ino sign-in asks for these (an organization grants nothing else).</summary>
    public const string OrganizationScopes = "offline_access org:admin";

    public enum TargetKind { Tenant, Organization }

    /// <summary>
    /// What a profile signs in to: a firm's environment (…/t/&lt;tenant&gt;) or, K2.1b2, an organization in My Ino (…/o/&lt;organization&gt;).
    /// A tenant command on an organization profile (and the reverse) stops with a clear message instead of calling the wrong API.
    /// </summary>
    public sealed record Target(Uri Issuer, TargetKind Kind, string Id)
    {
        public Target(Uri issuer, string tenant) : this(issuer, TargetKind.Tenant, tenant) { }

        public bool IsOrganization => Kind == TargetKind.Organization;

        public string Tenant => Kind == TargetKind.Tenant ? Id : throw new CliException(ExitCodes.Usage, "ORGANIZATION_PROFILE",
            $"This profile signs in to My Ino (organization {Id}); this command is for a firm's environment. Use a profile whose address ends in /t/<tenant>.");

        public string Organization => Kind == TargetKind.Organization ? Id : throw new CliException(ExitCodes.Usage, "NOT_ORGANIZATION_PROFILE",
            $"This profile is for the firm environment {Id}. `ino org` needs a My Ino profile: ino login --base-url https://<api>/o/<organization> --profile <name>.");

        /// <summary>Tenant: …/t/&lt;tenant&gt;/manage/v1/&lt;path&gt;; organization: …/o/&lt;organization&gt;/v1/&lt;path&gt;.</summary>
        public string ApiPath(string path) => Kind == TargetKind.Organization ? $"/o/{Id}/v1/{path}" : $"/t/{Id}/manage/v1/{path}";

        public string Describe => Kind == TargetKind.Organization ? $"organization {Id} (My Ino)" : Id;

        bool PrintMembers(StringBuilder b) { b.Append($"Issuer = {Issuer}, Kind = {Kind}, Id = {Id}"); return true; }
    }

    public sealed record Session(string AccessToken, string RefreshToken, JsonObject Claims);

    /// <summary>
    /// https://api.inoloyalty.com/t/tacme001 → issuer https://api.inoloyalty.com/oauth/, tenant tacme001.
    /// https://api.inoloyalty.com/o/harbor-lane → the same issuer, organization harbor-lane (My Ino).
    /// </summary>
    public static Target TargetOf(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps)
            throw new CliException(ExitCodes.Usage, "BAD_BASE_URL", "Signing in needs an https profile address like https://api.inoloyalty.com/t/<tenant>.");
        var parts = u.AbsolutePath.Trim('/').Split('/');
        var issuer = new Uri($"{u.Scheme}://{u.Authority}/oauth/");
        // My Ino: exactly /o/<organization> at the root (the server's organization resource), never under another path.
        if (parts is ["o", var slug])
            return IsSlug(slug) ? new Target(issuer, TargetKind.Organization, slug)
                : throw new CliException(ExitCodes.Usage, "BAD_ORGANIZATION", "The organization in …/o/<organization> is lower-case letters, digits and single dashes (at most 40).");
        // A tenant code never has ':' (an organization's keychain binding is "o:<slug>": the two can never be equal).
        if (parts.Length < 2 || parts[^2] != "t" || parts[^1].Length is < 3 or > 30 || parts[^1].Contains(':'))
            throw new CliException(ExitCodes.Usage, "NO_TENANT", "The profile address has no tenant (…/t/<tenant>) or organization (…/o/<organization>). Sign-in is for Ino Cloud.");
        return new Target(issuer, parts[^1]);
    }

    static bool IsSlug(string s) => s.Length is >= 1 and <= 40 && System.Text.RegularExpressions.Regex.IsMatch(s, "^[a-z0-9]+(-[a-z0-9]+)*$");

    static string Key(string profile) => "login:" + profile;
    static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Browser sign-in; returns the session without storing it (the caller decides where it goes: <see cref="SaveAsync"/>).</summary>
    public static async Task<Session> LoginAsync(CliContext ctx, Target target, string scopes, CancellationToken ct)
    {
        var verifier = B64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = B64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = B64Url(RandomNumberGenerator.GetBytes(16));
        var port = FreePort();
        var redirect = $"http://127.0.0.1:{port}/callback";
        var authorize = new Uri(target.Issuer, "authorize?" + string.Join("&", new Dictionary<string, string>
        {
            ["client_id"] = ClientId, ["response_type"] = "code", ["redirect_uri"] = redirect, ["scope"] = scopes, ["state"] = state,
            ["code_challenge"] = challenge, ["code_challenge_method"] = "S256", [target.IsOrganization ? "ino_org" : "ino_tenant"] = target.Id,
        }.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}")));

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var waiting = listener.GetContextAsync();
        ctx.Err.WriteLine($"Opening your browser to sign in to {target.Describe}. If it does not open, visit:\n{authorize.AbsoluteUri}");
        await (ctx.OpenBrowser ?? OpenSystemBrowser)(authorize);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var done = await Task.WhenAny(waiting, Task.Delay(Timeout.Infinite, timeout.Token).ContinueWith(_ => { }, TaskScheduler.Default));
        if (done != waiting) throw new CliException(ExitCodes.Usage, "LOGIN_TIMEOUT", "No sign-in within 5 minutes. Run `ino login` again.");
        var call = await waiting;
        var q = System.Web.HttpUtility.ParseQueryString(call.Request.Url!.Query);
        var ok = q["state"] == state && q["code"] is { Length: > 0 };
        await Reply(call.Response, ok ? "Signed in. You can close this tab and return to the terminal." : "Sign-in did not complete. Return to the terminal.");
        if (q["state"] != state) throw new CliException(ExitCodes.Auth, "LOGIN_STATE", "The sign-in answer was not for this request. Run `ino login` again.");
        if (q["error"] is { } error) throw new CliException(ExitCodes.Auth, "LOGIN_REFUSED", $"Sign-in refused: {error}. {q["error_description"]}".Trim());

        var session = await TokenAsync(ctx, target, new()
        {
            ["grant_type"] = "authorization_code", ["client_id"] = ClientId, ["code"] = q["code"]!, ["redirect_uri"] = redirect, ["code_verifier"] = verifier,
        }, ct);
        return session;
    }

    /// <summary>
    /// Keeps a new sign-in for the profile under the profile's login lock (a refresh by `ino mcp serve` cannot overwrite it), bound to its address,
    /// and ends the sign-in it replaces (best effort) so a second `ino login` leaves no orphan session.
    /// </summary>
    public static async Task SaveAsync(CliContext ctx, string profile, Target target, Session session, CancellationToken ct)
    {
        var (_, _, store) = ctx.Profiles.ResolveForLogin(profile);
        Credentials? previous;
        using (Lock(ctx, profile))
        {
            previous = store.Read(Key(profile));
            Store(store, profile, target, session);
        }
        // Only a token bound to this address is ended here; one saved before the binding ("ino-auth") may be from another host, so it is never
        // sent anywhere (Gate S): it is overwritten and its session expires when unused for 14 days.
        if (previous is not null && previous.ApiKey == Binding(target) && previous.Secret != session.RefreshToken)
            await RevokeAsync(ctx, target, previous.Secret, ct);
    }

    /// <summary>Revokes a refresh token at its own issuer (best effort): a profile's address check refused it, or a new sign-in replaced it.</summary>
    public static async Task RevokeAsync(CliContext ctx, Target target, string refreshToken, CancellationToken ct)
    {
        using var http = Http(ctx);
        try
        {
            using var _ = await http.PostAsync(new Uri(target.Issuer, "revoke"), new FormUrlEncodedContent(new Dictionary<string, string>
                { ["client_id"] = ClientId, ["token"] = refreshToken, ["token_type_hint"] = "refresh_token" }), ct);
        }
        catch (Exception e) when (e is HttpRequestException || e is TaskCanceledException && !ct.IsCancellationRequested) { }
    }

    /// <summary>
    /// What a stored refresh token is for (B2): issuer and tenant, or issuer and "o:&lt;organization&gt;" (K2.1b2; a tenant code never starts with
    /// "o:", so the two never match). A token is only ever sent to the address it was issued by; a profile whose address changed (or a token
    /// saved before this binding) needs `ino login` again.
    /// </summary>
    static string Binding(Target t) => $"ino-auth|{t.Issuer.AbsoluteUri.ToLowerInvariant()}|{(t.IsOrganization ? "o:" : "")}{t.Id}";

    static Credentials? Saved(ISecretStore store, string profile, Target target)
    {
        if (store.Read(Key(profile)) is not { } saved) return null;
        if (saved.ApiKey != Binding(target))
            throw new CliException(ExitCodes.Auth, "LOGIN_OTHER_ADDRESS", "The saved sign-in is not for this profile's address. Run `ino login` again.");
        return saved;
    }

    /// <summary>Whether this profile has a stored sign-in for its own address (no network call; the sign-in may still have ended at Ino).</summary>
    public static bool HasSignIn(CliContext ctx, string profile)
    {
        try
        {
            var (_, prof, store) = ctx.Profiles.ResolveForLogin(profile);
            return Saved(store, profile, TargetOf(prof.BaseUrl)) is not null;
        }
        catch (Exception e) when (e is not OperationCanceledException) { return false; }      // keychain or address trouble: just say "run ino login"
    }

    /// <summary>A fresh access token from the stored refresh token (rotated and stored again), under a file lock shared by every ino process.</summary>
    public static async Task<Session?> RefreshAsync(CliContext ctx, string profile, Target target, CancellationToken ct)
    {
        var (_, _, store) = ctx.Profiles.ResolveForLogin(profile);
        using var gate = Lock(ctx, profile);
        if (Saved(store, profile, target) is not { } saved) return null;
        var session = await TokenAsync(ctx, target, new() { ["grant_type"] = "refresh_token", ["client_id"] = ClientId, ["refresh_token"] = saved.Secret }, ct);
        Store(store, profile, target, session);
        return session;
    }

    public sealed record LogoutResult(bool WasSignedIn, int? Ended, string? Note);

    /// <summary>
    /// P0c.4: ends this sign-in at Ino (its authorization, so its access token stops within a minute and it leaves the Sessions list), or with
    /// <paramref name="all"/> every session of the person in this tenant (other machines, agents). Then revokes the refresh token and removes it
    /// from the keychain. Offline: removed here, and the session ends on its own when unused for 14 days.
    /// </summary>
    public static async Task<LogoutResult> LogoutAsync(CliContext ctx, string profile, Target target, bool all, CancellationToken ct)
    {
        var (_, _, store) = ctx.Profiles.ResolveForLogin(profile);
        using var gate = Lock(ctx, profile);
        Credentials? saved;
        try { saved = Saved(store, profile, target); }
        catch (CliException e) when (e.Code == "LOGIN_OTHER_ADDRESS" && !all)
        {
            store.Delete(Key(profile));   // never sent anywhere: it is not for this address
            return new LogoutResult(true, null, "The saved sign-in was for another address; removed here without contacting Ino.");
        }
        if (saved is null) return all
            ? throw new CliException(ExitCodes.Auth, "NOT_SIGNED_IN", "Not signed in for this profile. Run `ino login`, then `ino logout --all`.")
            : new LogoutResult(false, null, null);
        Session session;
        try
        {
            session = await TokenAsync(ctx, target, new() { ["grant_type"] = "refresh_token", ["client_id"] = ClientId, ["refresh_token"] = saved.Secret }, ct);
            Store(store, profile, target, session);   // rotated: if ending fails below, the profile keeps a usable token (a retry must not look like reuse)
        }
        catch (CliException e) when (e.Code == "LOGIN_ENDED")
        {
            store.Delete(Key(profile));
            if (all) throw new CliException(ExitCodes.Auth, "SESSION_ENDED",
                "This profile's sign-in had already ended, so your other sessions could not be reached. Run `ino login`, then `ino logout --all`.");
            return new LogoutResult(true, null, "Your sign-in had already ended.");
        }
        catch (Exception e) when (e is HttpRequestException or CliException { Code: "LOGIN_FAILED" } || e is TaskCanceledException && !ct.IsCancellationRequested)
        {
            if (all) throw new CliException(ExitCodes.Network, "OFFLINE", "Ino did not answer, so your sessions could not be ended. Nothing was removed; try again.");
            store.Delete(Key(profile));
            return new LogoutResult(true, null, target.IsOrganization ? "Ino was not reachable: removed here; the My Ino sign-in ends within 8 hours."
                : "Ino was not reachable: removed here; the session ends when unused for 14 days.");
        }
        int? ended = null;
        try
        {
            var res = await ManageAsync(ctx, target, session.AccessToken, HttpMethod.Post, all ? "sessions/end-mine" : "sessions/end-this", ct);
            ended = res?["ended"]?.GetValue<int>();
        }
        catch (Exception e) when (!all && (e is HttpRequestException or CliException || e is TaskCanceledException && !ct.IsCancellationRequested)) { }   // single logout: revoking the refresh token below still ends it
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CliException(ExitCodes.Network, "TIMEOUT", "Ino did not answer in time, so your sessions may still be open. You are still signed in here; try again.");
        }
        using (var http = Http(ctx))
            try
            {
                using var _ = await http.PostAsync(new Uri(target.Issuer, "revoke"), new FormUrlEncodedContent(new Dictionary<string, string>
                    { ["client_id"] = ClientId, ["token"] = session.RefreshToken, ["token_type_hint"] = "refresh_token" }), ct);
            }
            catch (Exception e) when (e is HttpRequestException || e is TaskCanceledException && !ct.IsCancellationRequested) { }
        store.Delete(Key(profile));
        return new LogoutResult(true, ended, null);
    }

    /// <summary>P0c.4: the person's own sessions in this tenant (`ino sessions`).</summary>
    public static async Task<JsonArray> SessionsAsync(CliContext ctx, string profile, Target target, CancellationToken ct)
    {
        var s = await RefreshAsync(ctx, profile, target, ct) ?? throw new CliException(ExitCodes.Auth, "NOT_SIGNED_IN", "Not signed in for this profile. Run `ino login`.");
        return (await ManageAsync(ctx, target, s.AccessToken, HttpMethod.Get, "sessions", ct)) as JsonArray ?? [];
    }

    /// <summary>P0c.3: a Management API call as the signed-in person (refreshes the sign-in first). Returns the "data" member.</summary>
    public static async Task<JsonNode?> ManageAsync(CliContext ctx, string profile, Target target, HttpMethod method, string path, JsonNode? body, string? idempotencyKey, CancellationToken ct)
    {
        _ = target.Tenant;   // a firm's Management API: never with a My Ino profile
        var s = await RefreshAsync(ctx, profile, target, ct) ?? throw new CliException(ExitCodes.Auth, "NOT_SIGNED_IN", "Not signed in for this profile. Run `ino login`.");
        ConfirmLive(ctx, s, target, method, path);
        return await ManageAsync(ctx, target, s.AccessToken, method, path, ct, body, idempotencyKey);
    }

    /// <summary>"test" only when the sign-in says so, else "live": a key saved from it must never be taken for a test key (live writes then ask).</summary>
    public static async Task<string> EnvironmentAsync(CliContext ctx, string profile, Target target, CancellationToken ct) =>
        await RefreshAsync(ctx, profile, target, ct) is { } s ? Text(s.Claims, "ino_env") == "test" ? "test" : "live"
            : throw new CliException(ExitCodes.Auth, "NOT_SIGNED_IN", "Not signed in for this profile. Run `ino login`.");

    /// <summary>
    /// A command that changes a live firm: the person types the firm's code once per command (or gives it with --live-firm). Reads, previews and
    /// checks change nothing and are not asked about. The engine checks the live scope and the roles itself; this is against writing to the wrong firm.
    /// </summary>
    static void ConfirmLive(CliContext ctx, Session s, Target target, HttpMethod method, string path)
    {
        var (claim, bare) = (Text(s.Claims, "ino_env"), path.Split('?')[0]);
        if (method == HttpMethod.Get || claim == "test" || bare.EndsWith("/preview", StringComparison.Ordinal) || bare == "connector-packages/check") return;
        ConfirmLive(ctx, target);
    }

    static void ConfirmLive(CliContext ctx, Target target)
    {
        var firm = target.Tenant;
        if (ctx.LiveFirm is null && ctx.InputIsTerminal)
        {
            ctx.Err.Write($"This changes the LIVE firm {firm}. Type its code to continue: ");
            ctx.LiveFirm = (ctx.In.ReadLine() ?? "").Trim();
        }
        if (ctx.LiveFirm is null) throw new CliException(ExitCodes.Usage, "LIVE_FIRM", $"This changes the LIVE firm {firm}. Nothing was changed.", $"If that is what you want, run it again with --live-firm {firm}.");
        if (!string.Equals(ctx.LiveFirm, firm, StringComparison.Ordinal)) throw new CliException(ExitCodes.Usage, "LIVE_FIRM", $"This changes the LIVE firm {firm}, and the code given is not its code. Nothing was changed.");
    }

    /// <summary>A Management API POST whose body is a file sent as is (a connector definition: the engine stores and hashes exactly these bytes).</summary>
    public static async Task<JsonNode?> ManageRawAsync(CliContext ctx, string profile, Target target, string path, byte[] raw, CancellationToken ct)
    {
        _ = target.Tenant;
        var s = await RefreshAsync(ctx, profile, target, ct) ?? throw new CliException(ExitCodes.Auth, "NOT_SIGNED_IN", "Not signed in for this profile. Run `ino login`.");
        ConfirmLive(ctx, s, target, HttpMethod.Post, path);
        return await ManageAsync(ctx, target, s.AccessToken, HttpMethod.Post, path, ct, raw: raw);
    }

    /// <summary>`ino login --full`: the environment says (its public sign-in metadata) whether it is test or live and whether it has the Console's operations.</summary>
    public static async Task<string> FullScopesAsync(CliContext ctx, Target target, CancellationToken ct)
    {
        using var http = Http(ctx);
        using var res = await http.GetAsync(new Uri(target.Issuer, $"/t/{target.Tenant}/.well-known/oauth-protected-resource"), ct);
        HashSet<string> offered = [];
        try { if (res.IsSuccessStatusCode && JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))?["scopes_supported"] is JsonArray a) offered = [.. a.Select(x => x!.ToString())]; }
        catch (JsonException) { }
        if (offered.Count == 0) throw new CliException(ExitCodes.NotFound, "NOT_AVAILABLE", "This address did not say what a sign-in may ask for. Check the address, or use --scopes.");
        var test = offered.Contains("integration:write");
        return "offline_access docs:read integration:read " + (test ? "integration:write" : "integration:write:live") + " connector:install loyalty:read members:read drafts:write campaigns:approve campaigns:manage"
            + (offered.Contains("console:read") ? " segments:manage console:read console:write" : "");
    }

    /// <summary>
    /// One of Ino Console's operations (…/manage/v1/console[/&lt;operation&gt;]): the answer as it came (JSON, a CSV, a picture). A refusal is an error
    /// with the engine's sentence, and the rest of its answer (the field, the confirmations it asks for) as the hint.
    /// </summary>
    static readonly JsonSerializerOptions Readable = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static async Task<(int Status, string Type, byte[] Bytes)> ConsoleAsync(CliContext ctx, string profile, Target target, HttpMethod method, string path, JsonObject? envelope,
        string? idempotencyKey, bool change, CancellationToken ct)
    {
        _ = target.Tenant;
        var s = await RefreshAsync(ctx, profile, target, ct) ?? throw new CliException(ExitCodes.Auth, "NOT_SIGNED_IN", "Not signed in for this profile. Run `ino login`.");
        if (change && Text(s.Claims, "ino_env") != "test") ConfirmLive(ctx, target);
        using var http = Http(ctx);
        http.Timeout = TimeSpan.FromMinutes(3);   // an export or the pre-publish check may take a while
        using var req = new HttpRequestMessage(method, new Uri(target.Issuer, target.ApiPath("console" + path)));
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", s.AccessToken);
        if (idempotencyKey is not null) req.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        if (envelope is not null) req.Content = new StringContent(envelope.ToJsonString(), Encoding.UTF8, "application/json");
        using var res = await http.SendAsync(req, ct);
        var bytes = await res.Content.ReadAsByteArrayAsync(ct);
        var status = (int)res.StatusCode;
        if (res.IsSuccessStatusCode) return (status, res.Content.Headers.ContentType?.MediaType ?? "", bytes);
        var json = HttpRefusal.Parse(Encoding.UTF8.GetString(bytes));
        if (HttpRefusal.Explain(status, json, HttpRefusal.Reference(res.Headers)) is { } edge) throw edge;
        var error = Text(json, "error");
        if (json is null && status == 404)
            throw new CliException(ExitCodes.NotFound, "NOT_AVAILABLE", "This environment does not have Ino Console's operations (the engine is older, or Ino Console is off).");
        var message = Text(json, "error_description") ?? Text(json, "message") ?? (error, status) switch
        {
            ("forbidden", _) => "Your role in this environment does not allow this.",
            ("storage_mode", _) => "This firm keeps this data in Power Apps; do it there.",
            (_, 429) => "Too many calls; wait a minute.",
            (_, >= 500) => "Ino could not do this now; try again in a minute.",
            _ => $"Ino refused this: {error ?? status.ToString()}.",
        };
        string? hint = null;
        if (json is JsonObject o)
        {
            o.Remove("error"); o.Remove("error_description");
            // F23 (field test 2026-12-22): the rest of the answer as readable text, not escaped JSON (\u0022); control characters stay escaped.
            var rest = o.ToJsonString(Readable);
            if (o.Count > 0) hint = rest.Length > 2000 ? rest[..2000] : rest;
        }
        throw new CliException(status is 401 or 403 ? ExitCodes.Auth : status >= 500 ? ExitCodes.Network : ExitCodes.FromStatus(status), error?.ToUpperInvariant() ?? (status >= 500 ? "UNAVAILABLE" : "REFUSED"), message, hint);
    }

    /// <summary>
    /// Ino Console K2.1b2: a My Ino call (…/o/&lt;organization&gt;/v1/&lt;path&gt;) as the signed-in Organization Admin (refreshes the sign-in first).
    /// My Ino answers with the object itself (no "data" member).
    /// </summary>
    public static async Task<JsonNode?> OrganizationAsync(CliContext ctx, string profile, Target target, HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        _ = target.Organization;
        var s = await RefreshAsync(ctx, profile, target, ct) ?? throw new CliException(ExitCodes.Auth, "NOT_SIGNED_IN", "Not signed in for this profile. Run `ino login`.");
        return await ManageAsync(ctx, target, s.AccessToken, method, path, ct, body);
    }

    /// <summary>
    /// A Management API call (…/t/&lt;tenant&gt;/manage/v1/&lt;path&gt;) with the person's access token; returns the "data" member. For a My Ino
    /// profile, the same call to …/o/&lt;organization&gt;/v1/&lt;path&gt;, which returns the whole answer (sessions, logout).
    /// </summary>
    static async Task<JsonNode?> ManageAsync(CliContext ctx, Target target, string accessToken, HttpMethod method, string path, CancellationToken ct,
        JsonNode? body = null, string? idempotencyKey = null, byte[]? raw = null)
    {
        using var http = Http(ctx);
        using var req = new HttpRequestMessage(method, new Uri(target.Issuer, target.ApiPath(path)));
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        if (idempotencyKey is not null) req.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        if (body is not null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        if (raw is not null) { req.Content = new ByteArrayContent(raw); req.Content.Headers.ContentType = new("application/json"); }
        using var res = await http.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        var json = HttpRefusal.Parse(text);
        if (!res.IsSuccessStatusCode && HttpRefusal.Explain((int)res.StatusCode, json, HttpRefusal.Reference(res.Headers)) is { } edge) throw edge;
        // The engine's own 404 (e.g. "local_pos 1.2.0 is not saved") is shown as is; a bare 404 means the route is missing.
        // My Ino explains refusals in "message" (the Management API in "error_description").
        var explained = Text(json, "error_description") ?? Text(json, "message");
        if (res.StatusCode == HttpStatusCode.NotFound && explained is { } notFound)
            throw new CliException(ExitCodes.NotFound, Text(json, "error")?.ToUpperInvariant() ?? "NOT_FOUND", notFound);
        if (res.StatusCode == HttpStatusCode.NotFound)
            throw new CliException(ExitCodes.NotFound, "NOT_AVAILABLE", target.IsOrganization ? "My Ino does not have this (the organization address is wrong, or the engine is older)."
                : path.StartsWith("sessions", StringComparison.Ordinal)
                ? "Sessions are not available for this tenant (Ino Auth is off, or the engine is older)."
                : "This command is not available for this tenant (Ino Auth is off, or the engine is older).");
        if (!res.IsSuccessStatusCode)
        {
            var status = (int)res.StatusCode;
            var message = explained ?? $"Ino refused the request ({status}).";
            var code = Text(json, "error")?.ToUpperInvariant();
            throw status is 401 or 403
                ? new CliException(ExitCodes.Auth, code ?? "MANAGE_REFUSED", message)     // IL3b-3 Gate T m7: insufficient_scope etc. reach --json
                : new CliException(status >= 500 ? ExitCodes.Network : ExitCodes.FromStatus(status), code ?? (status >= 500 ? "UNAVAILABLE" : "REFUSED"), message);
        }
        return target.IsOrganization ? json : json?["data"];
    }

    static string? Text(JsonNode? json, string name) => json is JsonObject o && o[name] is JsonValue v && v.TryGetValue<string>(out var t) ? t : null;

    static async Task<Session> TokenAsync(CliContext ctx, Target target, Dictionary<string, string> form, CancellationToken ct)
    {
        using var http = Http(ctx);
        using var res = await http.PostAsync(new Uri(target.Issuer, "token"), new FormUrlEncodedContent(form), ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        var json = HttpRefusal.Parse(body) as JsonObject;
        if (!res.IsSuccessStatusCode && HttpRefusal.Explain((int)res.StatusCode, json, HttpRefusal.Reference(res.Headers)) is { } edge) throw edge;
        if (!res.IsSuccessStatusCode || json?["access_token"]?.GetValue<string>() is not { } access)
        {
            var error = json?["error"]?.GetValue<string>() ?? ((int)res.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture);
            throw new CliException(ExitCodes.Auth, error == "invalid_grant" ? "LOGIN_ENDED" : "LOGIN_FAILED", error == "invalid_grant"
                ? "Your Ino sign-in ended (expired or revoked). Run `ino login` again." : $"Ino Auth refused the request ({error}).");
        }
        var refresh = json["refresh_token"]?.GetValue<string>() ?? throw new CliException(ExitCodes.Auth, "LOGIN_FAILED", "Ino Auth issued no refresh token.");
        return new Session(access, refresh, Claims(access));
    }

    /// <summary>The access token's claims (shown, not trusted: the engine verifies the signature on every call).</summary>
    public static JsonObject Claims(string jwt)
    {
        var parts = jwt.Split('.');
        if (parts.Length < 2) return [];
        var p = parts[1].Replace('-', '+').Replace('_', '/');
        try { return JsonNode.Parse(Convert.FromBase64String(p.PadRight(p.Length + (4 - p.Length % 4) % 4, '='))) as JsonObject ?? []; }
        catch (Exception e) when (e is FormatException or JsonException) { return []; }
    }

    static void Store(ISecretStore store, string profile, Target target, Session s) => store.Write(Key(profile), new Credentials(Binding(target), s.RefreshToken));

    /// <summary>
    /// MCP/CLI P2.1: `ino mcp proxy`. A local stdio MCP server for clients that cannot sign in to Ino themselves (Claude Code, Claude Desktop,
    /// Cursor): each JSON-RPC line goes to the tenant's remote MCP (/t/&lt;tenant&gt;/mcp) with this profile's Ino sign-in, refreshed when it is
    /// about to expire (and once more after a 401). Answers go back line by line; notifications (202) get none. The token never reaches the client.
    /// </summary>
    public static async Task<int> McpProxyAsync(CliContext ctx, string profile, Target target, string? toolsets, TextReader input, TextWriter output, CancellationToken ct)
    {
        string? token = null;
        var expires = DateTimeOffset.MinValue;
        async Task<string> Token(bool force)
        {
            if (!force && token is not null && DateTimeOffset.UtcNow < expires) return token;
            var s = await RefreshAsync(ctx, profile, target, ct) ?? throw new CliException(ExitCodes.Auth, "NOT_SIGNED_IN", "Not signed in for this profile. Run `ino login`.");
            token = s.AccessToken;
            expires = s.Claims["exp"] is JsonValue e && e.TryGetValue<long>(out var exp) ? DateTimeOffset.FromUnixTimeSeconds(exp).AddSeconds(-60) : DateTimeOffset.UtcNow.AddMinutes(5);
            return token;
        }
        var url = new Uri(target.Issuer, $"/t/{target.Tenant}/mcp" + (string.IsNullOrEmpty(toolsets) ? "" : "?toolsets=" + Uri.EscapeDataString(toolsets)));
        using var http = Http(ctx, ProxyWait);
        while (await input.ReadLineAsync(ct) is { } line)
        {
            if (line.Trim().Length == 0) continue;
            JsonNode? id = null; string? method = null;
            try
            {
                var request = JsonNode.Parse(line) as JsonObject;
                id = request?["id"]?.DeepClone();
                method = request?["method"] is JsonValue m && m.TryGetValue<string>(out var name) ? name : null;
            }
            catch (JsonException) { }
            // F8: a tool call that Ino or the way to it could not answer is a tool result with isError (the model reads it and tells the person);
            // only what is not a tool call stays a JSON-RPC error.
            string Fail(string message) => method == "tools/call" ? ToolFailure(id, message) : Error(id, message);
            async Task<HttpResponseMessage> Send(bool force)
            {
                var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(line, Encoding.UTF8, "application/json") };
                req.Headers.Accept.ParseAdd("application/json, text/event-stream");
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", await Token(force));
                return await http.SendAsync(req, ct);
            }
            string answer;
            try
            {
                var res = await Send(false);
                if (res.StatusCode == HttpStatusCode.Unauthorized) { res.Dispose(); res = await Send(true); }
                using (res)
                {
                    if (res.StatusCode == HttpStatusCode.Accepted && id is null) continue;
                    var text = await res.Content.ReadAsStringAsync(ct);
                    var parsed = HttpRefusal.Parse(text);
                    answer = parsed is JsonObject o && o["jsonrpc"] is not null ? o.ToJsonString()
                        : HttpRefusal.Explain((int)res.StatusCode, parsed, HttpRefusal.Reference(res.Headers)) is { } edge ? Fail(edge.Hint is null ? edge.Message : edge.Message + " " + edge.Hint)
                        : Fail(res.StatusCode == HttpStatusCode.NotFound ? "The remote MCP is not open for this tenant (your firm switched it off, or its engine is an older version)."
                            : (parsed as JsonObject)?["error_description"] is JsonValue d && d.TryGetValue<string>(out var desc) ? desc : $"Ino answered {(int)res.StatusCode}.");
                }
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                answer = Fail($"Ino did not answer within {ProxyWait.TotalSeconds:0} seconds. It may still be working: ask again in a minute, or narrow the question.");
            }
            catch (HttpRequestException)
            {
                answer = Fail("Ino could not be reached from this computer (network, VPN or proxy). Check the connection and ask again.");
            }
            catch (CliException e)
            {
                answer = Fail(e.Hint is null ? e.Message : e.Message + " " + e.Hint);
            }
            if (id is null) continue;          // a notification never gets an answer, not even an error
            await output.WriteLineAsync(answer);
            await output.FlushAsync(ct);
        }
        return ExitCodes.Ok;

        static string Error(JsonNode? id, string message) => new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = -32000, ["message"] = message } }.ToJsonString();
        static string ToolFailure(JsonNode? id, string message) => new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(),
            ["result"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = message }), ["isError"] = true } }.ToJsonString();
    }

    static HttpClient Http(CliContext ctx, TimeSpan? wait = null) => new(ctx.AuthHandler ?? new SocketsHttpHandler { AllowAutoRedirect = false }, disposeHandler: ctx.AuthHandler is null)
        { Timeout = wait ?? TimeSpan.FromSeconds(30) };

    /// <summary>F8: how long the proxy waits for one answer. Ino stops a read at 25 s and says so (McpRemote.ReadBudget); a write may take longer.</summary>
    internal static readonly TimeSpan ProxyWait = TimeSpan.FromSeconds(90);

    /// <summary>
    /// One ino at a time renews a profile's sign-in. Field test 2026-12-22: a command waiting for the user to allow keychain access holds it,
    /// so another one waits 10 s and then says why it stops instead of crashing with the file error.
    /// </summary>
    internal static IDisposable Lock(CliContext ctx, string profile, int tries = 100)
    {
        var dir = Path.Combine(Path.GetDirectoryName(ctx.Profiles.ConfigPath)!, "state");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"login-{profile}.lock");
        for (var i = 0; ; i++)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
            catch (IOException) when (i < tries) { Thread.Sleep(100); }
            catch (IOException)
            {
                throw new CliException(ExitCodes.Conflict, "SIGN_IN_BUSY",
                    $"Another ino command is using the sign-in of profile {profile} right now.",
                    "Try again when it has finished. If one is waiting for you to allow keychain access, answer that window first.");
            }
        }
    }

    static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    static async Task Reply(HttpListenerResponse response, string text)
    {
        var bytes = Encoding.UTF8.GetBytes($"<!doctype html><meta charset=utf-8><title>ino</title><p style=\"font:16px system-ui;margin:48px\">{WebUtility.HtmlEncode(text)}</p>");
        response.ContentType = "text/html; charset=utf-8";
        response.Headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
        response.Close();
    }

    static Task OpenSystemBrowser(Uri url)
    {
        // AbsoluteUri keeps the escaping (Uri.ToString() turns %20 back into spaces, and the address then splits into several arguments),
        // and the address is one argument, never parsed by a command line.
        var target = url.AbsoluteUri;
        var psi = OperatingSystem.IsMacOS() ? new System.Diagnostics.ProcessStartInfo("open") : OperatingSystem.IsWindows() ? new System.Diagnostics.ProcessStartInfo("rundll32") : new System.Diagnostics.ProcessStartInfo("xdg-open");
        if (OperatingSystem.IsWindows()) psi.ArgumentList.Add("url.dll,FileProtocolHandler");
        psi.ArgumentList.Add(target);
        psi.UseShellExecute = false;
        try { System.Diagnostics.Process.Start(psi)?.Dispose(); }
        catch (System.ComponentModel.Win32Exception) { }   // no browser: the URL is printed above
        return Task.CompletedTask;
    }
}
