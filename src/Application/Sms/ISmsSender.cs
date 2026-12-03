namespace AxilRep.Application.Sms;

public sealed record SmsSendResult(bool Success, string? ProviderMessageId, string? Error);

/// <summary>A provider adapter. The provider in use is chosen in configuration (Sms:Provider).</summary>
public interface ISmsSender
{
    string ProviderName { get; }
    Task<SmsSendResult> SendAsync(string phone, string body, CancellationToken ct = default);
}
