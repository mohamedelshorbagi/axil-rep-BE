using System.Collections.Concurrent;
using AxilRep.Application.Sms;
using AxilRep.Domain.Sms;

namespace AxilRep.Infrastructure.Sms;

/// <summary>In-memory store for unit tests only. Production uses EfSmsMessageStore.</summary>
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

    public Task<SmsMessage?> GetAsync(Guid id, CancellationToken ct = default) =>
        Task.FromResult(_rows.GetValueOrDefault(id));

    public Task<SmsPage> ListAsync(SmsQuery q, CancellationToken ct = default)
    {
        var rows = _rows.Values.Where(m =>
            (q.Status is null || m.Status == q.Status) && (q.EventType is null || m.EventType == q.EventType) &&
            (q.Phone is null || m.RecipientPhone == q.Phone) && (q.From is null || m.CreatedAt >= q.From) &&
            (q.To is null || m.CreatedAt < q.To)).OrderByDescending(m => m.CreatedAt).ToList();
        return Task.FromResult(new SmsPage(rows.Skip(q.Skip).Take(q.Take).ToList(), rows.Count));
    }

    public Task<IReadOnlyList<SmsMessage>> ListRetryableAsync(int maxAttempts, int take, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<SmsMessage>>(_rows.Values
            .Where(m => m.Status == SmsStatus.Failed && m.Attempts < maxAttempts).OrderBy(m => m.CreatedAt).Take(take).ToList());

    public Task<IReadOnlyList<SmsCount>> CountAsync(DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<SmsCount>>(_rows.Values
            .Where(m => (from is null || m.CreatedAt >= from) && (to is null || m.CreatedAt < to))
            .GroupBy(m => (m.EventType, m.Status)).Select(g => new SmsCount(g.Key.EventType, g.Key.Status, g.Count())).ToList());
}
