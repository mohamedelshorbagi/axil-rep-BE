namespace AxilRep.Infrastructure.Persistence;

/// <summary>SQL fragments for the company's own day boundaries (company setting <c>locale.time_zone</c>, an IANA name).</summary>
public static class LocalTime
{
    /// <summary>The company time zone, Africa/Cairo when the setting is missing. Has no braces, so it is safe inside raw SQL with {n} placeholders.</summary>
    public const string Zone = "coalesce((SELECT trim(both '\"' from value::text) FROM company_setting WHERE key = 'locale.time_zone'), 'Africa/Cairo')";

    /// <summary>The local calendar day of a timestamptz column or expression.</summary>
    public static string Day(string column) => $"(({column}) AT TIME ZONE {Zone})::date";
}
