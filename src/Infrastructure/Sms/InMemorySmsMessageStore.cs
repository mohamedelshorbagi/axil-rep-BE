using System.Collections.Concurrent;
using AxilRep.Application.Sms;
using AxilRep.Domain.Sms;

namespace AxilRep.Infrastructure.Sms;

/// <summary>Temporary store until the PostgreSQL sms_messages mapping (EF Core) is added.</summary>
public sealed class InMemorySmsMessageStore : ISmsMessageStore
{
    private readonly ConcurrentDictionary<Guid, SmsMessage> _rows = new();

    public Task AddAsync(SmsMessage message, CancellationToken ct = default)
    {
        _rows[message.Id] = message;
        return Task.CompletedTask;
    }

    public Task UpdateAsync(SmsMessage message, CancellationToken ct = default)
    {
        _rows[message.Id] = message;
        return Task.CompletedTask;
    }
}
