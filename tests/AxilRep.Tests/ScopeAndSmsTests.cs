using AxilRep.Application.Auth;
using AxilRep.Application.Sms;
using AxilRep.Domain.Sms;
using AxilRep.Infrastructure.Sms;
using Microsoft.Extensions.Logging.Abstractions;

namespace AxilRep.Tests;

public class ScopeAccessTests
{
    private static readonly Guid DistrictA = Guid.NewGuid();
    private static readonly Guid DistrictB = Guid.NewGuid();

    [Fact]
    public void Global_scope_can_access_any_territory() =>
        Assert.True(ScopeAccess.CanAccess(["global"], "district", DistrictA));

    [Fact]
    public void A_district_scope_only_reaches_its_own_district()
    {
        var scopes = new[] { ScopeAccess.Format("district", DistrictA) };
        Assert.True(ScopeAccess.CanAccess(scopes, "district", DistrictA));
        Assert.False(ScopeAccess.CanAccess(scopes, "district", DistrictB));
    }

    [Fact]
    public void A_scope_of_another_type_does_not_match() =>
        Assert.False(ScopeAccess.CanAccess([ScopeAccess.Format("area", DistrictA)], "district", DistrictA));

    [Fact]
    public void No_scopes_means_no_access() =>
        Assert.False(ScopeAccess.CanAccess([], "district", DistrictA));
}

public class SmsServiceTests
{
    [Fact]
    public async Task Sent_message_is_stored_with_provider_and_status()
    {
        var svc = new SmsService(new LogOnlySmsSender(NullLogger<LogOnlySmsSender>.Instance), new InMemorySmsMessageStore(), new SmsOptions(), TimeProvider.System);
        var m = await svc.SendAsync(new SmsMessage { RecipientPhone = "+20100", EventType = "special_discount", Body = "x" });
        Assert.Equal(SmsStatus.Sent, m.Status);
        Assert.Equal("log", m.Provider);
        Assert.Equal(1, m.Attempts);
        Assert.NotNull(m.SentAt);
    }

    [Fact]
    public async Task Failed_send_is_recorded_and_retry_stops_at_the_limit()
    {
        var svc = new SmsService(new FailingSender(), new InMemorySmsMessageStore(), new SmsOptions { MaxAttempts = 2 }, TimeProvider.System);
        var m = await svc.SendAsync(new SmsMessage { RecipientPhone = "+20100", EventType = "e", Body = "b" });
        Assert.Equal(SmsStatus.Failed, m.Status);
        Assert.Equal("boom", m.Error);
        Assert.True(svc.CanRetry(m));
        await svc.SendAsync(m);
        Assert.False(svc.CanRetry(m));
    }

    private sealed class FailingSender : ISmsSender
    {
        public string ProviderName => "fail";
        public Task<SmsSendResult> SendAsync(string phone, string body, CancellationToken ct = default) =>
            Task.FromResult(new SmsSendResult(false, null, "boom"));
    }
}
