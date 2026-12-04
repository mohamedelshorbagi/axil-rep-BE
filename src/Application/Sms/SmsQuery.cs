using AxilRep.Domain.Sms;

namespace AxilRep.Application.Sms;

public sealed record SmsQuery(
    SmsStatus? Status = null, string? EventType = null, string? Phone = null,
    DateTimeOffset? From = null, DateTimeOffset? To = null, int Skip = 0, int Take = 50);

public sealed record SmsPage(IReadOnlyList<SmsMessage> Items, int Total);
public sealed record SmsCount(string EventType, SmsStatus Status, int Count);
