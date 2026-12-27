#if INO_ENGINE
namespace InoLoyalty.Api.Management.Mcp;   // compiled into the engine for the remote MCP (MCP/CLI P2.1): one source
#else
namespace Ino.Cli;
#endif

public enum OperationClass { Read, Write }

public sealed record OperationInfo(string Name, OperationClass Class, string Purpose);

/// <summary>
/// The channel API operations (engine: OperationRegistry). Reads are an allowlist: an operation that is not listed as a read, including one added to the
/// engine later, is treated as a write. Contract tests keep this list equal to the engine's registry and to DeveloperAgentFacts.
/// </summary>
public static class Catalog
{
    public static readonly IReadOnlyList<OperationInfo> Operations =
    [
        new("campaign.inquiry", OperationClass.Read, "price a cart: which campaign rewards it would get (call on every cart change); with a voucher code it may mark an expired voucher as expired"),
        new("customer.get360", OperationClass.Read, "read a member: profile, point balance, tier, segments, consent"),
        new("customer.create", OperationClass.Write, "register a member directly (no SMS check)"),
        new("customer.register.initiate", OperationClass.Write, "start SMS-verified registration (sends an SMS)"),
        new("customer.register.confirm", OperationClass.Write, "finish SMS-verified registration with the code"),
        new("member.identify", OperationClass.Write, "open a till verification session for one basket from the member's phone, member number, card or email (no name returned; only H••• V••• when the member lets the till go on their phone number alone)"),
        new("member.verify.start", OperationClass.Write, "send an SMS code to the phone on the member's record for a till verification session (sends an SMS)"),
        new("member.verify.confirm", OperationClass.Write, "confirm a till verification session with the code the member reads out"),
        new("member.verify.pin", OperationClass.Write, "take the PIN the member types on a device that faces them, for a till verification session (the key needs this operation by name; the cashier never types it)"),
        new("member.card.give", OperationClass.Write, "give the member a printed card the cashier scans, right after an SMS code confirmed them at this till; the member is told by SMS (sends an SMS)"),
        new("transaction.create", OperationClass.Write, "commit a completed sale: earns/spends points and applies campaign rewards (call once after checkout)"),
        new("transaction.return.inquiry", OperationClass.Read, "preview what returning items does to points and discounts, nothing saved"),
        new("transaction.return.quote", OperationClass.Read, "dry-run refund quote for a return, nothing saved"),
        new("transaction.return.commit", OperationClass.Write, "commit a return or cancellation"),
        new("transaction.reconcile", OperationClass.Write, "send sales made offline later (reconciliation)"),
        new("transaction.batch", OperationClass.Write, "send up to 500 sales and returns in one call (nightly offline sync); processed in order in the background"),
        new("transaction.batch.status", OperationClass.Read, "read a batch's progress and each row's result"),
        new("member.snapshot", OperationClass.Read, "read the member list for offline tills (full list or changes since a time): codes, cards, short names, tier, balance, phone hash, card code hashes"),
        new("voucher.pack", OperationClass.Read, "read the voucher pack for offline tills (usable vouchers as keyed code hashes, or changes since a time)"),
        new("rules.export", OperationClass.Read, "read the simple rules an offline till can apply (earn rate, tier benefits, simple campaigns) and which campaigns apply only at sync"),
        new("transaction.file.import", OperationClass.Write, "import a POS file (CSV or JSON Lines; sales, payments and returns) as batches; read results with transaction.batch.status"),
        new("order.loyalty", OperationClass.Read, "read the current net loyalty result of an order already sent (for order pages)"),
        new("order.sync", OperationClass.Write, "sync an order's later status changes"),
        new("voucher.validate", OperationClass.Read, "check whether a voucher code can be used; marks an expired voucher as expired"),
        new("voucher.redeem", OperationClass.Write, "redeem a voucher against an order"),
        new("referral.info", OperationClass.Write, "read a member's refer-a-friend code, link and invites (creates the member's code on first call)"),
        new("referral.apply", OperationClass.Write, "attach a friend's referral code to a new member"),
        new("member.session.create", OperationClass.Write, "create a short session token for the member panel on your site"),
        new("member.card.link", OperationClass.Write, "create a short-lived link to the signed-in member's own Wallet card (the key must name this operation)"),
        new("member.card.end", OperationClass.Write, "end all cards of the signed-in member, on phones and printed, for a lost phone (the key must name this operation or member.card.link)"),
        new("member.phone.change", OperationClass.Write, "change the phone number of the member signed in on your site: a code goes to the new number; without a number, sends the current code again (the key must name this operation)"),
        new("member.phone.confirm", OperationClass.Write, "confirm a phone number change with the code the member received: first the new number's, then the old number's (the key must name member.phone.change)"),
        new("game.programs", OperationClass.Read, "list the games a member can play"),
        new("game.session.create", OperationClass.Write, "start a game session for a member"),
    ];

    public static OperationInfo? Find(string name) => Operations.FirstOrDefault(o => o.Name == name);

    /// <summary>Unknown operations count as writes.</summary>
    public static OperationClass ClassOf(string name) => Find(name)?.Class ?? OperationClass.Write;
}
