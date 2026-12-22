using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Ino.Cli;

/// <summary>
/// A refusal that did not come from Ino but from what stands in front of it: Azure Front Door's firewall (every installation has one), or a gateway
/// that got no answer. In a field test (2026-12-22, F7) the firewall's empty 403 was reported as "your role does not allow this", and the person looked for a
/// missing permission. The firewall now answers <c>{"error":"blocked_by_firewall", "reference": …}</c> (deploy/bicep/modules/frontdoor.bicep).
/// </summary>
public static class HttpRefusal
{
    public const string FirewallError = "blocked_by_firewall";

    public const string FirewallMessage = "A firewall in front of Ino refused this request before it reached Ino. It is not about your role or your key.";

    /// <summary>Front Door's reference for the request (x-azure-ref), or Cloudflare's (cf-ray): what support needs to find it in the firewall log.</summary>
    public static string? Reference(HttpResponseHeaders headers) =>
        Clean(headers.TryGetValues("x-azure-ref", out var a) ? a.FirstOrDefault() : headers.TryGetValues("cf-ray", out var c) ? c.FirstOrDefault() : null);

    /// <summary>A reference is printed to the terminal: only letters, digits and . - _ : (no control characters from whoever answered), at most 100.</summary>
    static string? Clean(string? r) =>
        r is { Length: > 0 and <= 100 } && r.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_' or ':') ? r : null;

    /// <summary>The body as JSON whatever its content type (a firewall's answer may say text/html); null when it is not JSON.</summary>
    public static JsonNode? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.TrimStart()[0] is not ('{' or '[')) return null;
        try { return JsonNode.Parse(text); } catch (JsonException) { return null; }
    }

    public static bool IsFirewall(JsonNode? body) =>
        body is JsonObject o && o["error"] is JsonValue v && v.TryGetValue<string>(out var e) && e == FirewallError;

    /// <summary>What to tell the person, when the answer is not Ino's own; null when it is (the caller explains it as before).</summary>
    public static CliException? Explain(int status, JsonNode? body, string? reference)
    {
        if (IsFirewall(body))
        {
            var r = (body!["reference"] is JsonValue v && v.TryGetValue<string>(out var s) ? Clean(s) : null) ?? reference;
            return new CliException(ExitCodes.Blocked, "BLOCKED_BY_FIREWALL", FirewallMessage, FirewallHint(r));
        }
        if (body is JsonObject) return null;                       // Ino's own answer
        if (status == 403 && reference is not null)
            return new CliException(ExitCodes.Auth, "REFUSED_WITHOUT_ANSWER",
                "Ino's address refused this (403) without an answer from Ino. If you do have the permission, the firewall in front of Ino may have stopped it.",
                FirewallHint(reference));
        if (status is 502 or 503 or 504)
            // Same code as Ino's own 5xx: every retry loop (and the "it may have been done" warning of writes) keys on UNAVAILABLE.
            return new CliException(ExitCodes.Network, "UNAVAILABLE", $"The gateway in front of Ino got no answer from it ({status}). Try again in a minute.",
                reference is null ? null : $"If it keeps happening, give Ino support the time and this reference: {reference}");
        return null;
    }

    public static string FirewallHint(string? reference) =>
        "Something in the request (an address, a name or a value) looked like an attack to the firewall. If you typed text, try it worded differently; "
        + "otherwise give Ino support the time of the call" + (reference is null ? "." : $" and this reference: {reference}");
}
