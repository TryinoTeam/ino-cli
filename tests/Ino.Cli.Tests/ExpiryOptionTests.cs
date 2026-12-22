using System.Text.Json.Nodes;
using Ino.Cli;

namespace Ino.Cli.Tests;

/// <summary>Field test 2026-12-22 (F6): `--expires 2026-12-23` from Istanbul reached the engine as "+03:00" and came back as a raw database error.</summary>
public class ExpiryOptionTests
{
    static readonly TimeZoneInfo Istanbul = TimeZoneInfo.CreateCustomTimeZone("test+3", TimeSpan.FromHours(3), "test+3", "test+3");
    static readonly DateTimeOffset Now = new(2026, 12, 22, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_plain_date_is_the_whole_day_in_the_persons_zone_and_is_sent_in_utc()
    {
        var at = ExpiryOption.Parse("2026-12-23", Now, Istanbul);
        Assert.Equal(new DateTimeOffset(2026, 12, 23, 21, 0, 0, TimeSpan.Zero), at);     // midnight after the 23rd in Istanbul
        Assert.Equal(TimeSpan.Zero, at.Offset);
        Assert.Equal("2026-12-24 00:00 +03:00 (2026-12-23 21:00 UTC)", ExpiryOption.Describe(at, Istanbul));
    }

    [Theory]
    [InlineData("2026-12-23T18:00", "2026-12-23T15:00:00Z")]             // a wall-clock time is the person's own
    [InlineData("2026-12-23T18:00:00+01:00", "2026-12-23T17:00:00Z")]    // an offset is kept as given
    [InlineData("2026-12-23T15:00:00Z", "2026-12-23T15:00:00Z")]
    public void A_time_is_read_in_the_persons_zone_unless_it_names_its_own(string raw, string utc) =>
        Assert.Equal(DateTimeOffset.Parse(utc), ExpiryOption.Parse(raw, Now, Istanbul));

    [Fact]
    public void A_day_across_a_clock_change_ends_at_that_days_own_midnight()
    {
        TimeZoneInfo london;
        try { london = TimeZoneInfo.FindSystemTimeZoneById("Europe/London"); } catch (TimeZoneNotFoundException) { return; }
        Assert.Equal(new DateTimeOffset(2027, 3, 28, 23, 0, 0, TimeSpan.Zero), ExpiryOption.Parse("2027-03-28", Now, london));   // BST from 28 March
        Assert.Equal(new DateTimeOffset(2027, 1, 16, 0, 0, 0, TimeSpan.Zero), ExpiryOption.Parse("2027-01-15", Now, london));
    }

    [Theory]
    [InlineData("2026-12-21")]                // past
    [InlineData("2026-12-22T21:03")]          // within five minutes (21:03 Istanbul = 18:03 UTC)
    [InlineData("tomorrow")]
    [InlineData("23.12.2026")]
    [InlineData("9999-12-31")]
    public void A_date_the_engine_would_refuse_is_refused_here_with_an_example(string raw)
    {
        var e = Assert.Throws<CliException>(() => ExpiryOption.Parse(raw, Now, Istanbul));
        Assert.Equal(ExitCodes.Usage, e.ExitCode);
        Assert.Contains("--expires " + raw, e.Message);
    }
}
