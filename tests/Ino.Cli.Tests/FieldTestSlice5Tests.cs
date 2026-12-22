using System.Text.Json.Nodes;

namespace Ino.Cli.Tests;

/// <summary>Field test findings, slice 5: F13 one result shape, F22 newer version, F24 a group without its command, F25 "did you mean".</summary>
public class FieldTestSlice5Tests
{
    static CliContext Context(Func<CancellationToken, Task<string?>>? latest) => new()
    {
        Out = new StringWriter(), Err = new StringWriter(), In = new StringReader(""), Env = new Dictionary<string, string?>(), Profiles = null!, LatestRelease = latest,
    };

    [Fact]
    public async Task F22_doctor_says_when_a_newer_ino_is_out_and_stays_quiet_when_it_cannot_tell()
    {
        var newer = await Doctor.VersionAsync(Context(_ => Task.FromResult<string?>("1.2.0")), "1.0.0+abc123", default);
        Assert.Equal("warn", newer!.State);
        Assert.Contains("ino 1.2.0 is out (you have 1.0.0+abc123)", newer.Detail);
        Assert.Contains("brew upgrade tryinoteam/tap/ino", newer.Detail);
        Assert.Equal("ok", (await Doctor.VersionAsync(Context(_ => Task.FromResult<string?>("1.0.0")), "1.0.0", default))!.State);
        Assert.Null(await Doctor.VersionAsync(Context(_ => Task.FromResult<string?>(null)), "1.0.0", default));
        Assert.Null(await Doctor.VersionAsync(Context(_ => Task.FromResult<string?>("not-a-version")), "1.0.0", default));
        Assert.Null(await Doctor.VersionAsync(Context(null), "1.0.0", default));      // tests and INO_NO_UPDATE_CHECK=1 never ask
    }

    [Fact]
    public void F13_every_answer_has_one_result_shape()
    {
        var envelope = Commands.Normalized(200, JsonNode.Parse("""{"ResponseCode":"SUCCESS","ResponseMessage":"Ok","RequestId":"r1","Data":{"points":5}}"""), true);
        Assert.Equal("SUCCESS", envelope["code"]!.ToString());
        Assert.Equal("Ok", envelope["message"]!.ToString());
        Assert.Equal(5, envelope["data"]!["points"]!.GetValue<int>());
        var mapped = Commands.Normalized(200, JsonNode.Parse("""{"httpStatus":200,"message":"Success","transactionId":"t1"}"""), true);
        Assert.Equal("SUCCESS", mapped["code"]!.ToString());
        Assert.Equal("Success", mapped["message"]!.ToString());
        Assert.Equal("t1", mapped["data"]!["transactionId"]!.ToString());
        Assert.Null(mapped["data"]!["httpStatus"]);
        var refused = Commands.Normalized(400, JsonNode.Parse("""{"httpStatus":400,"message":"Bad"}"""), false);
        Assert.False(refused["ok"]!.GetValue<bool>());
        Assert.Equal("HTTP_400", refused["code"]!.ToString());
    }

    [Fact]
    public void F25_a_mistyped_name_gets_the_operation_it_most_likely_meant()
    {
        (string, string)[] all = [("campaigns.decide", "Submit, withdraw, approve, reject or discard a campaign {action: submit|approve}"), ("campaigns.get", "One campaign"),
            ("campaigns.list", "Campaigns"), ("vouchers.list", "Voucher batches"), ("transaction.return.quote", "Dry-run refund quote")];
        Assert.Equal("campaigns.decide", Names.Suggest("campaigns.approve", all)[0]);
        Assert.Equal("transaction.return.quote", Names.Suggest("transaction.retrun.quote", all)[0]);
        Assert.Equal("campaigns.get", Names.Suggest("campaign.get", all)[0]);
        Assert.Empty(Names.Suggest("zzz.qqq", all));
        Assert.Contains("Did you mean campaigns.decide", Names.DidYouMean("campaigns.approve", all));
    }

    [Theory]
    [InlineData("channels", "list")]
    [InlineData("docs", "search")]
    [InlineData("logs", "tail")]
    public async Task F24_a_group_without_its_command_lists_its_commands(string group, string child)
    {
        using var h = new Harness();
        var (code, output, err) = await h.Run(group);
        Assert.True(code == ExitCodes.Ok, err);
        Assert.Contains($"ino {group}:", output);
        Assert.Contains($"  {child}", output);
        Assert.DoesNotContain("Required command", output + err);
    }

    [Fact]
    public async Task F25_api_describe_suggests_the_operation_meant()
    {
        using var h = new Harness();
        var (code, _, err) = await h.Run("api", "describe", "transaction.retrun.quote");
        Assert.Equal(ExitCodes.NotFound, code);
        Assert.Contains("Did you mean transaction.return.quote", err);
    }
}

public class SignInLockTests
{
    [Fact]
    public void A_second_command_that_cannot_get_the_sign_in_says_why_instead_of_crashing()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ino-lock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var ctx = new CliContext
            {
                Out = new StringWriter(), Err = new StringWriter(), In = new StringReader(""), Env = new Dictionary<string, string?>(),
                Profiles = new ProfileStore(new MemorySecrets(), Path.Combine(dir, "config.json")),
            };
            using var first = InoLogin.Lock(ctx, "p");
            var e = Assert.Throws<CliException>(() => InoLogin.Lock(ctx, "p", tries: 2));
            Assert.Equal("SIGN_IN_BUSY", e.Code);
            Assert.Equal(ExitCodes.Conflict, e.ExitCode);
            Assert.Contains("keychain", e.Hint);
            using var other = InoLogin.Lock(ctx, "q", tries: 2);                     // another profile is not held up
        }
        finally { Directory.Delete(dir, true); }
    }
}

public class CampaignDatesTests
{
    [Fact]
    public void An_open_campaign_is_said_as_open_not_as_dots()
    {
        Assert.Equal("no start or end date", Commands.Dates(null, null));
        Assert.StartsWith("from 2027-", Commands.Dates(System.Text.Json.Nodes.JsonValue.Create("2027-01-10T12:00:00Z"), null));
        Assert.Contains(", no end date", Commands.Dates(System.Text.Json.Nodes.JsonValue.Create("2027-01-10T12:00:00Z"), null));
        Assert.Contains(" to 2027-", Commands.Dates(System.Text.Json.Nodes.JsonValue.Create("2027-01-10T12:00:00Z"), System.Text.Json.Nodes.JsonValue.Create("2027-02-10T12:00:00Z")));
    }
}
