using System.Globalization;

namespace Ino.Cli;

/// <summary>
/// `--expires` of `ino keys create`. A plain date means "through that day" in the person's own time zone: the key stops at the next midnight there.
/// A time without an offset is read in the same zone. What is sent is always UTC, and the output names the moment in both (field test 2026-12-22, F6:
/// "2026-12-23" was sent as "2026-12-23T00:00:00+03:00", the start of the day, and the engine's database refused the offset).
/// </summary>
public static class ExpiryOption
{
    /// <summary>The engine refuses an expiry within five minutes; checked here too, so the person hears it before anything is sent.</summary>
    public static readonly TimeSpan Lead = TimeSpan.FromMinutes(5);

    public static DateTimeOffset Parse(string raw, DateTimeOffset now, TimeZoneInfo zone)
    {
        var text = raw.Trim();
        DateTimeOffset at;
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            if (day == DateOnly.MaxValue) throw Bad(raw);
            at = Local(day.AddDays(1).ToDateTime(TimeOnly.MinValue), zone);
        }
        else if (HasOffset(text) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact)) at = exact;
        else if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var wall) && wall.Kind != DateTimeKind.Utc) at = Local(wall, zone);
        else throw Bad(raw);
        at = at.ToUniversalTime();
        if (at <= now + Lead)
            throw new CliException(ExitCodes.Usage, "BAD_EXPIRY", $"--expires {raw} is {Describe(at, zone)}, which is not at least five minutes from now.",
                "Give a later date, e.g. --expires " + now.ToOffset(zone.GetUtcOffset(now)).AddDays(30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".");
        return at;
    }

    /// <summary>"2026-12-24 00:00 +03:00 (2026-12-23 21:00 UTC)": the moment in the person's zone and in UTC.</summary>
    public static string Describe(DateTimeOffset at, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(at, zone);
        var utc = at.ToUniversalTime();
        return local.Offset == TimeSpan.Zero
            ? utc.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)
            : $"{local.ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture)} ({utc.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)})";
    }

    /// <summary>A wall-clock time in the zone. In a skipped hour (spring forward) the clock is moved on; in a repeated hour the first one is taken.</summary>
    static DateTimeOffset Local(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(wall)) wall = wall.AddMinutes(30);
        var offset = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max() : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    static bool HasOffset(string text) =>
        text.EndsWith('Z') || text.EndsWith('z') || (text.Length > 6 && (text[^6] is '+' or '-') && text[^3] == ':');

    static CliException Bad(string raw) =>
        new(ExitCodes.Usage, "BAD_EXPIRY", $"--expires {raw} is not a date.", "Use a date such as 2027-06-30 (the key works through that day), or a time such as 2027-06-30T18:00 or 2027-06-30T15:00:00Z.");
}
