namespace AxilRep.Application.Sms;

/// <summary>Bound from the "Sms" configuration section, set per company.</summary>
public sealed class SmsOptions
{
    public const string SectionName = "Sms";

    /// <summary>Provider name. "log" is the default log-only stub.</summary>
    public string Provider { get; set; } = "log";

    public int MaxAttempts { get; set; } = 3;

    /// <summary>How often failed messages are retried automatically. 0 turns the background retry off.</summary>
    public int RetryIntervalSeconds { get; set; } = 60;
}
