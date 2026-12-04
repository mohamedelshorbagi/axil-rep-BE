using AxilRep.Application.Sms;
using AxilRep.Domain.Notifications;
using AxilRep.Domain.Sms;
using AxilRep.Infrastructure.Notifications;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Infrastructure.Sms;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Tests;

/// <summary>Real PostgreSQL tests (AXILR_TEST_DB) for the sms_messages, notification and device_token mappings.</summary>
public class EfNotificationStoreTests
{
    private static string Conn => Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;
    private static AxilDbContext NewDb() => new(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(Conn).Options);

    private static async Task<Guid> InsertUserAsync()
    {
        var id = Guid.NewGuid();
        await using var c = new NpgsqlConnection(Conn);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand("INSERT INTO app_user (id, full_name, email) VALUES (@id, 'N', @e)", c);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("e", $"{id:N}@t.com");
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    [PgFact]
    public async Task Sms_message_round_trips_through_add_and_update_with_lowercase_status()
    {
        var m = new SmsMessage { RecipientPhone = $"+2010{Random.Shared.Next(1000000, 9999999)}", EventType = "order.status_changed", Body = "hi", Provider = "log" };
        await using (var db = NewDb()) await new EfSmsMessageStore(db).AddAsync(m);

        // a new context (as in a later request): the row is detached, update must still work
        m.Status = SmsStatus.Failed; m.Error = "gateway down"; m.Attempts = 1;
        await using (var db = NewDb()) await new EfSmsMessageStore(db).UpdateAsync(m);

        await using (var db = NewDb())
        {
            var loaded = await new EfSmsMessageStore(db).GetAsync(m.Id);
            Assert.Equal(SmsStatus.Failed, loaded!.Status);
            Assert.Equal("gateway down", loaded.Error);
        }
        await using var c = new NpgsqlConnection(Conn);
        await c.OpenAsync();
        Assert.Equal("failed", (string)(await new NpgsqlCommand($"SELECT status FROM sms_messages WHERE id = '{m.Id}'", c).ExecuteScalarAsync())!);
    }

    [PgFact]
    public async Task Sms_list_filters_retry_selection_and_report_counts_work()
    {
        var evt = "test." + new string(Enumerable.Range(0, 12).Select(_ => (char)('a' + Random.Shared.Next(26))).ToArray());
        await using var db = NewDb();
        var store = new EfSmsMessageStore(db);
        await store.AddAsync(new SmsMessage { RecipientPhone = "+1", EventType = evt, Body = "b", Status = SmsStatus.Failed, Error = "e", Attempts = 1 });
        await store.AddAsync(new SmsMessage { RecipientPhone = "+2", EventType = evt, Body = "b", Status = SmsStatus.Failed, Error = "e", Attempts = 3 });
        await store.AddAsync(new SmsMessage { RecipientPhone = "+3", EventType = evt, Body = "b", Status = SmsStatus.Sent, SentAt = DateTimeOffset.UtcNow });

        var failed = await store.ListAsync(new SmsQuery(SmsStatus.Failed, evt));
        Assert.Equal(2, failed.Total);
        var retry = await store.ListRetryableAsync(3, 50);
        Assert.Contains(retry, r => r.EventType == evt && r.Attempts == 1);
        Assert.DoesNotContain(retry, r => r.EventType == evt && r.Attempts == 3);
        var counts = await store.CountAsync(null, null);
        Assert.Equal(2, counts.Single(c => c.EventType == evt && c.Status == SmsStatus.Failed).Count);
        Assert.Equal(1, counts.Single(c => c.EventType == evt && c.Status == SmsStatus.Sent).Count);
    }

    [PgFact]
    public async Task Notifications_list_read_and_count_per_user()
    {
        var u1 = await InsertUserAsync();
        var u2 = await InsertUserAsync();
        var n = new Notification { UserId = u1, EventType = "order.status_changed", TitleEn = "t", TitleAr = "ع", BodyEn = "b", BodyAr = "ن", RefType = "order", RefId = Guid.NewGuid() };
        await using var db = NewDb();
        var store = new EfNotificationStore(db);
        await store.AddAsync(n);
        await store.AddAsync(new Notification { UserId = u1, EventType = "order.status_changed", TitleEn = "t2", TitleAr = "ع", BodyEn = "b", BodyAr = "ن" });
        await store.AddAsync(new Notification { UserId = u2, EventType = "order.status_changed", TitleEn = "t3", TitleAr = "ع", BodyEn = "b", BodyAr = "ن" });

        Assert.Equal(2, await store.CountUnreadAsync(u1));
        Assert.False(await store.MarkReadAsync(u2, n.Id, DateTimeOffset.UtcNow));   // not theirs
        Assert.Equal(2, await store.CountUnreadAsync(u1));
        Assert.True(await store.MarkReadAsync(u1, n.Id, DateTimeOffset.UtcNow));
        Assert.Equal(1, await store.CountUnreadAsync(u1));
        Assert.Single(await store.ListForUserAsync(u1, unreadOnly: true, 50));
        Assert.Equal(1, await store.MarkAllReadAsync(u1, DateTimeOffset.UtcNow));
        Assert.Equal(0, await store.CountUnreadAsync(u1));
        Assert.Equal(1, await store.CountUnreadAsync(u2));
    }

    [PgFact]
    public async Task Device_tokens_upsert_move_between_users_and_delete_only_own()
    {
        var u1 = await InsertUserAsync();
        var u2 = await InsertUserAsync();
        var token = $"tok-{Guid.NewGuid():N}";
        await using var db = NewDb();
        var store = new EfNotificationStore(db);
        await store.UpsertDeviceTokenAsync(u1, "android", token, DateTimeOffset.UtcNow);
        await store.UpsertDeviceTokenAsync(u1, "android", token, DateTimeOffset.UtcNow); // same token again: still one row
        Assert.Single(await store.ListDeviceTokensAsync(u1));
        await store.UpsertDeviceTokenAsync(u2, "ios", token, DateTimeOffset.UtcNow);       // device handed to another user
        Assert.Empty(await store.ListDeviceTokensAsync(u1));
        Assert.Single(await store.ListDeviceTokensAsync(u2));
        Assert.False(await store.RemoveDeviceTokenAsync(u1, token));
        Assert.True(await store.RemoveDeviceTokenAsync(u2, token));
    }
}
