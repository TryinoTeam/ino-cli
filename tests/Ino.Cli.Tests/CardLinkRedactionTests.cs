namespace Ino.Cli.Tests;

/// <summary>Ino Verify P3c: a link to a member's own Wallet card opens the card for whoever has it; a model never sees one.</summary>
public class CardLinkRedactionTests
{
    [Fact]
    public void The_link_to_a_members_own_card_is_masked_and_the_lasting_one_is_not()
    {
        var secret = new string('A', 40) + "-_9";
        var text = Redaction.Patterns($$"""{"url":"https://x.test/t/a/wallet/apple/card/{{secret}}","walletPassUrl":"/wallet/apple/pass/1?k=2"}""");
        Assert.DoesNotContain(secret, text);
        Assert.Contains("/wallet/apple/card/", text);
        Assert.Contains("/wallet/apple/pass/1?k=2", text);
    }
}
