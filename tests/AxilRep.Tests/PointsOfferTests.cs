using AxilRep.Application.Admin;
using AxilRep.Application.Notifications;
using AxilRep.Application.Offers;
using AxilRep.Application.Orders;
using AxilRep.Application.Points;
using AxilRep.Application.Pricing;
using AxilRep.Application.Sms;
using AxilRep.Infrastructure.Offers;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Infrastructure.Points;
using AxilRep.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Tests;

internal sealed class FakePointsStore : IPointsStore
{
    public Dictionary<Guid, int> Balances { get; } = [];
    public List<(Guid Pharmacy, string Type, int Points, Guid? Ref)> Ledger { get; } = [];
    public Dictionary<Guid, InvoiceView> Invoices { get; } = [];
    public HashSet<Guid> Files { get; } = [];
    public List<AuditRecord> Audits { get; } = [];
    private int B(Guid p) => Balances.GetValueOrDefault(p);
    public Task<int> BalanceAsync(Guid p, CancellationToken ct = default) => Task.FromResult(B(p));
    public Task<DateTimeOffset?> NextExpiryAsync(Guid p, DateTimeOffset now, CancellationToken ct = default) => Task.FromResult<DateTimeOffset?>(null);
    public Task<LedgerPage> LedgerAsync(Guid p, int skip, int take, CancellationToken ct = default) =>
        Task.FromResult(new LedgerPage(Ledger.Where(l => l.Pharmacy == p).Select((l, i) => new LedgerEntry(i, l.Type, l.Points, null, l.Ref, null, null, DateTimeOffset.UtcNow)).ToList(), Ledger.Count(l => l.Pharmacy == p)));
    public Task<bool> EarnForOrderAsync(Guid p, Guid orderId, int points, DateTimeOffset exp, CancellationToken ct = default)
    {
        if (Ledger.Any(l => l.Type == "earn" && l.Ref == orderId)) return Task.FromResult(false);
        Ledger.Add((p, "earn", points, orderId)); Balances[p] = B(p) + points; return Task.FromResult(true);
    }
    public Task<int> RefundOrderAsync(Guid p, Guid orderId, CancellationToken ct = default)
    {
        var back = -Ledger.Where(l => l.Type == "redeem" && l.Ref == orderId).Sum(l => l.Points) - Ledger.Where(l => l.Type == "refund" && l.Ref == orderId).Sum(l => l.Points);
        if (back <= 0) return Task.FromResult(0);
        Ledger.Add((p, "refund", back, orderId)); Balances[p] = B(p) + back; return Task.FromResult(back);
    }
    public Task<AdjustOutcome> AdjustAsync(Guid p, int points, string note, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        if (B(p) + points < 0) return Task.FromResult(AdjustOutcome.WouldGoBelowZero);
        Balances[p] = B(p) + points; Ledger.Add((p, "adjust", points, null)); Audits.Add(audit); return Task.FromResult(AdjustOutcome.Ok);
    }
    public Task<ExpireResult> ExpireDueAsync(DateTimeOffset now, CancellationToken ct = default) => Task.FromResult(new ExpireResult(0, 0, 0));
    public Task<IReadOnlyList<Guid>> DuplicateInvoicesAsync(string supplier, string no, Guid? except, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<Guid>>(Invoices.Values.Where(i => i.Id != except && i.InvoiceNo.Equals(no, StringComparison.OrdinalIgnoreCase) && i.SupplierName.Equals(supplier, StringComparison.OrdinalIgnoreCase)).Select(i => i.Id).ToList());
    public Task<bool> InvoiceFileUsableAsync(Guid f, CancellationToken ct = default) => Task.FromResult(Files.Contains(f) && !Invoices.Values.Any(i => i.FileId == f));
    public Task<Guid?> CreateInvoiceAsync(NewInvoice i, AuditRecord audit, CancellationToken ct = default)
    {
        Invoices[i.Id] = new(i.Id, i.PharmacyId, "Ph", Area, i.SupplierName, i.InvoiceNo, i.InvoiceDate, i.Amount, i.FileId, "submitted", null, null, null, null, DateTimeOffset.UtcNow,
            Invoices.Values.Where(x => x.InvoiceNo.Equals(i.InvoiceNo, StringComparison.OrdinalIgnoreCase) && x.SupplierName.Equals(i.SupplierName, StringComparison.OrdinalIgnoreCase)).Select(x => x.Id).ToList());
        Audits.Add(audit); return Task.FromResult<Guid?>(i.Id);
    }
    public Guid Area { get; set; }
    public Task<InvoiceView?> GetInvoiceAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Invoices.GetValueOrDefault(id));
    public Task<InvoicePage> ListInvoicesAsync(InvoiceQuery q, InvoiceFilter f, CancellationToken ct = default)
    {
        var rows = Invoices.Values.Where(i => (q.Status is null || i.Status == q.Status) && (f.OnlyPharmacy is null || i.PharmacyId == f.OnlyPharmacy)).ToList();
        return Task.FromResult(new InvoicePage(rows, rows.Count));
    }
    public Task<InvoiceOutcome> DecideInvoiceAsync(Guid id, bool approve, Guid by, string? reason, int points, DateTimeOffset exp, AuditRecord audit, CancellationToken ct = default)
    {
        if (!Invoices.TryGetValue(id, out var v)) return Task.FromResult(InvoiceOutcome.NotFound);
        if (v.Status != "submitted") return Task.FromResult(InvoiceOutcome.NotSubmitted);
        Invoices[id] = v with { Status = approve ? "approved" : "rejected", RejectReason = reason, PointsAwarded = approve ? points : null };
        if (approve && points > 0) { Ledger.Add((v.PharmacyId, "earn", points, id)); Balances[v.PharmacyId] = B(v.PharmacyId) + points; }
        Audits.Add(audit); return Task.FromResult(InvoiceOutcome.Ok);
    }
}

public class PointsServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
    private readonly FakePointsStore _store = new(); private readonly InMemoryOrderStore _orders = new();
    private readonly Guid _user = Guid.NewGuid(); private readonly Guid _area = Guid.NewGuid(); private readonly PharmacyRef _ph;
    private readonly PointsService _svc;
    private PointsCaller Pharmacy => new(_user, false, false, []);
    private PointsCaller Manager => new(Guid.NewGuid(), false, true, [$"area:{_area}"]);

    private sealed class OkSender : ISmsSender
    {
        public string ProviderName => "ok";
        public Task<SmsSendResult> SendAsync(string phone, string body, CancellationToken ct = default) => Task.FromResult(new SmsSendResult(true, "m", null));
    }

    public PointsServiceTests()
    {
        _ph = new PharmacyRef(Guid.NewGuid(), "Ph", _area, true, _user);
        _orders.Pharmacies.Add(_ph); _orders.PharmacyByUser[_user] = _ph.Id; _orders.Recipient = (_user, "en"); _store.Area = _area;
        var clock = new TestClock(Now);
        var notify = new NotificationService(new FakeNotificationStore(), new FakePushSender(), new SmsService(new OkSender(), new AxilRep.Infrastructure.Sms.InMemorySmsMessageStore(), new SmsOptions(), clock), clock);
        _svc = new PointsService(_store, _orders, new PricingService(new InMemoryPricingStore()), notify, clock);
    }

    private Guid Order(decimal net, string status, int pointsUsed = 0)
    {
        var id = Guid.NewGuid();
        var price = new PriceBreakdown([], net, 0, net, 0, 0, pointsUsed, pointsUsed * 0.1m, net, false);
        _orders.Placed.Add(new NewOrder(id, _ph.Id, _user, false, null, status, "cash", null, price)); _orders.Created[id] = Now;
        _orders.Totals[id] = new OrderTotals(net, 0, 0, net);
        return id;
    }

    [Fact]
    public async Task A_delivered_order_earns_one_point_per_ten_egp_once()
    {
        var o = Order(1234.50m, OrderStatus.Delivered);
        await _svc.EarnForOrderAsync(o); await _svc.EarnForOrderAsync(o);
        Assert.Equal(123, await _store.BalanceAsync(_ph.Id));
        Assert.Single(_store.Ledger);
    }

    [Fact]
    public async Task Orders_that_are_not_delivered_or_pay_less_than_ten_earn_nothing()
    {
        await _svc.EarnForOrderAsync(Order(500, OrderStatus.Accepted));
        await _svc.EarnForOrderAsync(Order(9.99m, OrderStatus.Delivered));
        Assert.Empty(_store.Ledger);
    }

    [Fact]
    public async Task A_cancelled_order_gives_back_the_redeemed_points_once()
    {
        var o = Order(100, OrderStatus.Cancelled, pointsUsed: 40);
        _store.Ledger.Add((_ph.Id, "redeem", -40, o));
        await _svc.RefundForOrderAsync(o); await _svc.RefundForOrderAsync(o);
        Assert.Equal(40, await _store.BalanceAsync(_ph.Id));
    }

    [Fact]
    public async Task The_order_event_decorator_earns_on_delivery_and_still_passes_the_event_on()
    {
        var inner = new RecordingEvents(); var ev = new PointsOrderEvents(inner, _svc);
        var o = Order(200, OrderStatus.Delivered);
        await ev.PublishAsync(new OrderStatusChanged(o, 1, _ph.Id, OrderStatus.OnTheWay, OrderStatus.Delivered, null, null));
        Assert.Equal(20, await _store.BalanceAsync(_ph.Id));
        Assert.Single(inner.Published);
    }

    [Fact]
    public async Task A_pharmacy_sees_its_own_points_and_nobody_else_can_name_another_pharmacy()
    {
        _store.Balances[_ph.Id] = 250;
        var s = (await _svc.SummaryAsync(null, Pharmacy)).Value!;
        Assert.Equal((250, 25m), (s.Balance, s.BalanceEgp));
        Assert.Equal(AdminError.Forbidden, (await _svc.SummaryAsync(Guid.NewGuid(), Pharmacy)).Error);
        Assert.Equal(AdminError.Forbidden, (await _svc.SummaryAsync(null, new(Guid.NewGuid(), false, false, []))).Error);
    }

    [Fact]
    public async Task Adjusting_needs_a_manager_a_reason_and_cannot_go_below_zero()
    {
        _store.Balances[_ph.Id] = 10;
        Assert.Equal(AdminError.Forbidden, (await _svc.AdjustAsync(new(_ph.Id, 5, "x"), Pharmacy, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.AdjustAsync(new(_ph.Id, 5, " "), Manager, null)).Error);
        Assert.Equal(AdminError.Invalid, (await _svc.AdjustAsync(new(_ph.Id, 0, "x"), Manager, null)).Error);
        Assert.Equal(AdminError.Conflict, (await _svc.AdjustAsync(new(_ph.Id, -11, "fix"), Manager, null)).Error);
        Assert.Equal(15, (await _svc.AdjustAsync(new(_ph.Id, 5, "bonus"), Manager, null)).Value!.Balance);
        Assert.Equal(AdminError.Forbidden, (await _svc.AdjustAsync(new(_ph.Id, 5, "x"), new(Guid.NewGuid(), false, true, [$"area:{Guid.NewGuid()}"]), null)).Error);
    }

    private SubmitInvoiceRequest Invoice(string no = "INV-1", decimal amount = 1000m) { var f = Guid.NewGuid(); _store.Files.Add(f); return new(null, "Supplier A", no, new DateOnly(2026, 12, 1), amount, f); }

    [Fact]
    public async Task A_repeated_invoice_number_is_saved_with_a_warning_and_a_file_is_used_once()
    {
        var first = (await _svc.SubmitInvoiceAsync(Invoice(), Pharmacy, null)).Value!;
        Assert.Empty(first.Duplicates);
        var second = await _svc.SubmitInvoiceAsync(Invoice(" inv-1 "), Pharmacy, null);
        Assert.True(second.Succeeded); Assert.Contains(first.Id, second.Value!.Duplicates);
        var req = Invoice("INV-9");
        Assert.True((await _svc.SubmitInvoiceAsync(req, Pharmacy, null)).Succeeded);
        Assert.Equal(AdminError.Invalid, (await _svc.SubmitInvoiceAsync(req, Pharmacy, null)).Error);
    }

    [Theory]
    [InlineData("", "INV", 10)]
    [InlineData("S", "", 10)]
    [InlineData("S", "INV", 0)]
    [InlineData("S", "INV", 10.555)]
    public async Task Invoice_fields_are_checked(string supplier, string no, double amount) =>
        Assert.Equal(AdminError.Invalid, (await _svc.SubmitInvoiceAsync(Invoice() with { SupplierName = supplier, InvoiceNo = no, Amount = (decimal)amount }, Pharmacy, null)).Error);

    [Fact]
    public async Task Approving_an_invoice_awards_points_once_and_rejecting_needs_a_reason()
    {
        var inv = (await _svc.SubmitInvoiceAsync(Invoice(amount: 2599m), Pharmacy, null)).Value!;
        Assert.Equal(AdminError.Invalid, (await _svc.DecideInvoiceAsync(inv.Id, new(false, " "), Manager, null)).Error);
        Assert.Equal(AdminError.Forbidden, (await _svc.DecideInvoiceAsync(inv.Id, new(true, null), Pharmacy, null)).Error);
        Assert.Equal(AdminError.NotFound, (await _svc.DecideInvoiceAsync(inv.Id, new(true, null), new(Guid.NewGuid(), false, true, [$"area:{Guid.NewGuid()}"]), null)).Error);
        var ok = (await _svc.DecideInvoiceAsync(inv.Id, new(true, null), Manager, null)).Value!;
        Assert.Equal((259, "approved"), (ok.PointsAwarded, ok.Status));
        Assert.Equal(259, await _store.BalanceAsync(_ph.Id));
        Assert.Equal(AdminError.Conflict, (await _svc.DecideInvoiceAsync(inv.Id, new(false, "late"), Manager, null)).Error);
        Assert.Equal(259, await _store.BalanceAsync(_ph.Id));
    }

    [Fact]
    public async Task A_pharmacy_lists_only_its_own_invoices()
    {
        await _svc.SubmitInvoiceAsync(Invoice(), Pharmacy, null);
        _store.Invoices[Guid.NewGuid()] = _store.Invoices.Values.First() with { Id = Guid.NewGuid(), PharmacyId = Guid.NewGuid() };
        Assert.Single((await _svc.ListInvoicesAsync(new(null, null, 0, 10), Pharmacy, false)).Value!.Items);
        Assert.Equal(AdminError.Forbidden, (await _svc.ListInvoicesAsync(new(null, null, 0, 10), Pharmacy, true)).Error);
    }
}

internal sealed class FakeOfferStore : IOfferStore
{
    public Dictionary<Guid, OfferView> Offers { get; } = [];
    public List<OfferRecipient> Audience { get; } = [];
    public List<AuditRecord> Audits { get; } = [];
    public Task<Guid> CreateAsync(OfferInput i, Guid by, AuditRecord audit, CancellationToken ct = default)
    {
        var id = Guid.NewGuid(); Offers[id] = new(id, i.TitleEn!, i.TitleAr!, i.BodyEn, i.BodyAr, i.StartsAt, i.EndsAt, i.Channel!, i.AreaId, null, null, "draft", null, DateTimeOffset.UtcNow);
        Audits.Add(audit); return Task.FromResult(id);
    }
    public Task<OfferView?> GetAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Offers.GetValueOrDefault(id));
    public Task<bool> UpdateDraftAsync(Guid id, OfferInput i, AuditRecord audit, CancellationToken ct = default)
    {
        if (Offers[id].Status != "draft") return Task.FromResult(false);
        Offers[id] = Offers[id] with { TitleEn = i.TitleEn!, TitleAr = i.TitleAr!, StartsAt = i.StartsAt, EndsAt = i.EndsAt, Channel = i.Channel!, AreaId = i.AreaId }; return Task.FromResult(true);
    }
    public Task<bool> DeleteDraftAsync(Guid id, AuditRecord audit, CancellationToken ct = default) => Task.FromResult(Offers[id].Status == "draft" && Offers.Remove(id));
    public Task<IReadOnlyList<OfferView>> ListAsync(OfferFilter f, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<OfferView>>(Offers.Values.Where(o => (f.Status is null || o.Status == f.Status) && (f.Areas is null || (o.AreaId is { } a && f.Areas.Contains(a)))).ToList());
    public Task<IReadOnlyList<OfferView>> ActiveForAsync(Guid? areaId, DateTimeOffset now, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<OfferView>>(Offers.Values.Where(o => o.Status == "sent" && o.StartsAt <= now && o.EndsAt > now && (o.AreaId is null || o.AreaId == areaId)).ToList());
    public Task<IReadOnlyList<OfferRecipient>> AudienceAsync(Guid? areaId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<OfferRecipient>>(Audience);
    public Task<bool> MarkSentAsync(Guid id, int? c, decimal? cost, DateTimeOffset now, AuditRecord audit, CancellationToken ct = default)
    {
        if (Offers[id].Status != "draft") return Task.FromResult(false);
        Offers[id] = Offers[id] with { Status = "sent", SentAt = now, SmsEstimatedCount = c, SmsEstimatedCost = cost }; Audits.Add(audit); return Task.FromResult(true);
    }
    public Task<bool> CancelAsync(Guid id, AuditRecord audit, CancellationToken ct = default)
    {
        if (Offers[id].Status == "cancelled") return Task.FromResult(false);
        Offers[id] = Offers[id] with { Status = "cancelled" }; return Task.FromResult(true);
    }
}

public class OfferServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
    private readonly FakeOfferStore _store = new(); private readonly InMemoryOrderStore _orders = new(); private readonly FakeNotificationStore _notes = new();
    private readonly FakeConfigStore _config = new(); private readonly Guid _area = Guid.NewGuid(); private readonly OfferService _svc;
    private OfferCaller Manager => new(Guid.NewGuid(), true, [$"area:{_area}"]);
    private OfferCaller Global => new(Guid.NewGuid(), true, ["global"]);

    private sealed class OkSender : ISmsSender
    {
        public string ProviderName => "ok";
        public Task<SmsSendResult> SendAsync(string phone, string body, CancellationToken ct = default) => Task.FromResult(new SmsSendResult(true, "m", null));
    }

    public OfferServiceTests()
    {
        var clock = new TestClock(Now);
        var notify = new NotificationService(_notes, new FakePushSender(), new SmsService(new OkSender(), new AxilRep.Infrastructure.Sms.InMemorySmsMessageStore(), new SmsOptions(), clock), clock);
        _svc = new OfferService(_store, _orders, notify, _config, clock);
        _store.Audience.AddRange([new(Guid.NewGuid(), Guid.NewGuid(), "en", "0100"), new(Guid.NewGuid(), Guid.NewGuid(), "ar", null), new(Guid.NewGuid(), Guid.NewGuid(), "en", "0111")]);
    }

    private OfferInput Input(string? channel = "push", Guid? area = null) => new("Title", "عنوان", "Body", "نص", Now.AddDays(-1), Now.AddDays(10), channel, area ?? _area);

    [Fact]
    public async Task A_manager_creates_a_draft_inside_their_area_and_global_offers_need_the_global_scope()
    {
        Assert.Equal("draft", (await _svc.CreateAsync(Input(), Manager, null)).Value!.Status);
        Assert.Equal(AdminError.Forbidden, (await _svc.CreateAsync(Input(area: Guid.NewGuid()), Manager, null)).Error);
        Assert.Equal(AdminError.Forbidden, (await _svc.CreateAsync(Input() with { AreaId = null }, Manager, null)).Error);
        Assert.True((await _svc.CreateAsync(Input() with { AreaId = null }, Global, null)).Succeeded);
        Assert.Equal(AdminError.Forbidden, (await _svc.CreateAsync(Input(), new(Guid.NewGuid(), false, []), null)).Error);
    }

    [Theory]
    [InlineData("", "عنوان", "push", 1)]
    [InlineData("T", "ع", "email", 1)]
    [InlineData("T", "ع", "push", -1)]
    public async Task Bad_offers_are_rejected(string en, string ar, string channel, int days) =>
        Assert.Equal(AdminError.Invalid, (await _svc.CreateAsync(Input(channel) with { TitleEn = en, TitleAr = ar, EndsAt = Now.AddDays(days - 3) }, Manager, null)).Error);

    [Fact]
    public async Task Only_a_draft_can_be_edited_or_deleted()
    {
        var a = (await _svc.CreateAsync(Input(), Manager, null)).Value!;
        Assert.Equal("T2", (await _svc.UpdateAsync(a.Id, Input() with { TitleEn = "T2" }, Manager, null)).Value!.TitleEn);
        await _svc.SendAsync(a.Id, Manager, null);
        Assert.Equal(AdminError.Conflict, (await _svc.UpdateAsync(a.Id, Input(), Manager, null)).Error);
        Assert.Equal(AdminError.Conflict, (await _svc.DeleteAsync(a.Id, Manager, null)).Error);
        var b = (await _svc.CreateAsync(Input(), Manager, null)).Value!;
        Assert.True((await _svc.DeleteAsync(b.Id, Manager, null)).Succeeded);
    }

    [Fact]
    public async Task The_preview_counts_recipients_and_prices_the_sms_from_the_company_setting()
    {
        _config.Settings["sms.cost_per_message_egp"] = "0.35";
        var o = (await _svc.CreateAsync(Input(OfferChannel.PushSms), Manager, null)).Value!;
        var p = (await _svc.PreviewAsync(o.Id, Manager)).Value!;
        Assert.Equal((3, 2, 0.70m), (p.Recipients, p.SmsCount, p.SmsEstimatedCost));
        var push = (await _svc.CreateAsync(Input(), Manager, null)).Value!;
        Assert.Equal(0, (await _svc.PreviewAsync(push.Id, Manager)).Value!.SmsCount);
    }

    [Fact]
    public async Task Sending_notifies_everyone_once_and_a_second_send_does_nothing()
    {
        var o = (await _svc.CreateAsync(Input(), Manager, null)).Value!;
        var r = (await _svc.SendAsync(o.Id, Manager, null)).Value!;
        Assert.Equal((3, 0, "sent"), (r.Notified, r.Failed, r.Offer.Status));
        Assert.Equal(3, _notes.Notifications.Count(n => n.EventType == "offer.new"));
        Assert.Equal(AdminError.Conflict, (await _svc.SendAsync(o.Id, Manager, null)).Error);
        Assert.Equal(3, _notes.Notifications.Count(n => n.EventType == "offer.new"));
    }

    [Fact]
    public async Task An_ended_offer_cannot_be_sent_and_a_cancelled_one_is_final()
    {
        var ended = (await _svc.CreateAsync(Input() with { StartsAt = Now.AddDays(-5), EndsAt = Now.AddDays(-1) }, Manager, null)).Value!;
        Assert.Equal(AdminError.Invalid, (await _svc.SendAsync(ended.Id, Manager, null)).Error);
        Assert.Equal("cancelled", (await _svc.CancelAsync(ended.Id, Manager, null)).Value!.Status);
        Assert.Equal(AdminError.Conflict, (await _svc.CancelAsync(ended.Id, Manager, null)).Error);
    }

    [Fact]
    public async Task A_pharmacy_sees_only_sent_offers_running_for_its_area()
    {
        var user = Guid.NewGuid(); var ph = new PharmacyRef(Guid.NewGuid(), "P", _area, true, user);
        _orders.Pharmacies.Add(ph); _orders.PharmacyByUser[user] = ph.Id;
        var mine = (await _svc.CreateAsync(Input(), Manager, null)).Value!; await _svc.SendAsync(mine.Id, Manager, null);
        var draft = (await _svc.CreateAsync(Input(), Manager, null)).Value!;
        var other = (await _svc.CreateAsync(Input(area: Guid.NewGuid()), Global, null)).Value!; await _svc.SendAsync(other.Id, Global, null);
        var seen = (await _svc.ActiveAsync(new(user, false, []))).Value!;
        Assert.Equal([mine.Id], seen.Select(o => o.Id));
        Assert.Equal(AdminError.Forbidden, (await _svc.ActiveAsync(new(Guid.NewGuid(), false, []))).Error);
        Assert.DoesNotContain(draft.Id, seen.Select(o => o.Id));
    }
}

public class EfPointsTests
{
    private static string Conn => Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;
    private static AxilDbContext NewDb() => new(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(Conn).Options);
    private static string Tag() => Guid.NewGuid().ToString("N")[..8];
    private static async Task ExecAsync(string sql)
    {
        await using var c = new NpgsqlConnection(Conn); await c.OpenAsync();
        await new NpgsqlCommand(sql, c).ExecuteNonQueryAsync();
    }
    private static async Task<Guid> UserAsync()
    {
        var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO app_user (id, full_name, email, is_active) VALUES ('{id}', 'U {Tag()}', '{id:N}@t.com', true)");
        return id;
    }
    private static async Task<(Guid Pharmacy, Guid Area)> PharmacyAsync(bool withUser = false)
    {
        var area = Guid.NewGuid(); var ph = Guid.NewGuid(); var user = withUser ? await UserAsync() : (Guid?)null;
        await ExecAsync($"INSERT INTO area (id, code, name_en, name_ar) VALUES ('{area}', 'P{Tag()}', 'A', 'أ')");
        await ExecAsync($"INSERT INTO pharmacy (id, system_code, name, area_id, phone, app_user_id, app_registered) VALUES ('{ph}', 'PP{ph:N}', 'Ph {Tag()}', '{area}', '0100{Tag()}', {(user is null ? "NULL" : $"'{user}'")}, {(withUser ? "true" : "false")})");
        return (ph, area);
    }
    private static async Task<Guid> FileAsync()
    {
        var id = Guid.NewGuid();
        await ExecAsync($"INSERT INTO stored_file (id, owner_type, owner_id, storage_key, content_type, size_bytes, expires_at) VALUES ('{id}', 'supplier_invoice', '{Guid.NewGuid()}', 'k/{id:N}', 'image/png', 10, now() + interval '1 year')");
        return id;
    }
    private static readonly AuditRecord A = new(null, "t", "t", null);

    [PgFact]
    public async Task The_ledger_earns_once_per_order_adjusts_without_going_below_zero_and_refunds_a_redemption_once()
    {
        var (ph, _) = await PharmacyAsync(); var user = await UserAsync(); var order = Guid.NewGuid(); var other = Guid.NewGuid();
        await using var db = NewDb(); var store = new EfPointsStore(db); var exp = DateTimeOffset.UtcNow.AddMonths(12);
        Assert.True(await store.EarnForOrderAsync(ph, order, 100, exp));
        Assert.False(await store.EarnForOrderAsync(ph, order, 100, exp));
        Assert.Equal(100, await store.BalanceAsync(ph));
        Assert.Equal(AdjustOutcome.WouldGoBelowZero, await store.AdjustAsync(ph, -101, "too much", user, A));
        Assert.Equal(AdjustOutcome.Ok, await store.AdjustAsync(ph, -30, "correction", user, new(user, "points.adjust", "pharmacy", ph.ToString())));
        Assert.Equal(70, await store.BalanceAsync(ph));
        await ExecAsync($"INSERT INTO points_ledger (pharmacy_id, type, points, ref_type, ref_id, note) VALUES ('{ph}', 'redeem', -50, 'order', '{other}', 'Redeemed at checkout')");
        Assert.Equal(20, await store.BalanceAsync(ph));
        Assert.Equal(50, await store.RefundOrderAsync(ph, other));
        Assert.Equal(0, await store.RefundOrderAsync(ph, other));
        Assert.Equal(70, await new EfPointsBalance(NewDb()).GetAvailableAsync(ph));
        var page = await store.LedgerAsync(ph, 0, 10);
        Assert.Equal((4, "adjust"), (page.Total, page.Items[0].Type));
    }

    [PgFact]
    public async Task Placing_an_order_that_spends_points_takes_them_from_the_ledger_in_the_same_transaction()
    {
        var (ph, _) = await PharmacyAsync(); var user = await UserAsync();
        await using var db = NewDb(); var points = new EfPointsStore(db);
        await points.EarnForOrderAsync(ph, Guid.NewGuid(), 100, DateTimeOffset.UtcNow.AddMonths(12));
        var orders = new AxilRep.Infrastructure.Orders.EfOrderStore(NewDb());
        var id = Guid.NewGuid();
        var price = new PriceBreakdown([], 500m, 0m, 500m, 0m, 0m, 30, 3m, 497m, false);
        Assert.True(await orders.PlaceAsync([new NewOrder(id, ph, user, false, null, OrderStatus.Requested, "cash", null, price)]));
        Assert.Equal(70, await points.BalanceAsync(ph));
        // asking for more than the balance is refused by the database and leaves no order behind
        var big = new PriceBreakdown([], 5000m, 0m, 5000m, 0m, 0m, 500, 50m, 4950m, false); var id2 = Guid.NewGuid();
        await Assert.ThrowsAnyAsync<Exception>(() => new AxilRep.Infrastructure.Orders.EfOrderStore(NewDb()).PlaceAsync([new NewOrder(id2, ph, user, false, null, OrderStatus.Requested, "cash", null, big)]));
        Assert.Null(await new AxilRep.Infrastructure.Orders.EfOrderStore(NewDb()).GetOrderAsync(id2));
        Assert.Equal(70, await points.BalanceAsync(ph));
    }

    [PgFact]
    public async Task Expiry_takes_only_unspent_points_oldest_spent_first_and_runs_once()
    {
        var (ph, _) = await PharmacyAsync(); var user = await UserAsync();
        await using var db = NewDb(); var store = new EfPointsStore(db);
        // two earned entries that are already due, 100 then 50; 120 points were spent, so the first is used up and 30 of the second remain
        await ExecAsync($"""
            INSERT INTO points_ledger (pharmacy_id, type, points, ref_type, ref_id, expires_at, created_at) VALUES
              ('{ph}', 'earn', 100, 'order', '{Guid.NewGuid()}', now() + interval '1 minute', now() - interval '2 days'),
              ('{ph}', 'earn', 50, 'order', '{Guid.NewGuid()}', now() + interval '2 minutes', now() - interval '1 day')
            """);
        await ExecAsync($"INSERT INTO points_ledger (pharmacy_id, type, points, ref_type, ref_id) VALUES ('{ph}', 'redeem', -120, 'order', '{Guid.NewGuid()}')");
        var r = await store.ExpireDueAsync(DateTimeOffset.UtcNow.AddMinutes(5));
        Assert.True(r.Entries >= 1 && r.Points >= 30);
        Assert.Equal(0, await store.BalanceAsync(ph));
        var again = await store.ExpireDueAsync(DateTimeOffset.UtcNow.AddMinutes(5));
        Assert.Equal(0, await store.BalanceAsync(ph));
        Assert.DoesNotContain((await store.LedgerAsync(ph, 0, 50)).Items, e => e.Type == "expire" && e.Points > -1);
        Assert.Equal(1, (await store.LedgerAsync(ph, 0, 50)).Items.Count(e => e.Type == "expire"));
        Assert.Equal(-30, (await store.LedgerAsync(ph, 0, 50)).Items.Single(e => e.Type == "expire").Points);
        _ = again; _ = user;
    }

    [PgFact]
    public async Task An_approved_invoice_earns_in_the_same_transaction_and_is_final_and_duplicates_are_found()
    {
        var (ph, _) = await PharmacyAsync(); var mgr = await UserAsync(); var f1 = await FileAsync(); var f2 = await FileAsync();
        await using var db = NewDb(); var store = new EfPointsStore(db);
        var no = "INV-" + Tag(); var id = Guid.NewGuid(); var id2 = Guid.NewGuid();
        Assert.True(await store.InvoiceFileUsableAsync(f1));
        Assert.Equal(id, await store.CreateInvoiceAsync(new(id, ph, "Supplier", no, new DateOnly(2026, 12, 1), 1234.5m, f1), A));
        Assert.Null(await store.CreateInvoiceAsync(new(Guid.NewGuid(), ph, "Supplier", no + "x", new DateOnly(2026, 12, 1), 10m, f1), A));
        Assert.False(await store.InvoiceFileUsableAsync(f1));
        Assert.Equal(id2, await store.CreateInvoiceAsync(new(id2, ph, "SUPPLIER ", " " + no.ToLower(), new DateOnly(2026, 12, 2), 99m, f2), A));
        Assert.Equal([id], (await store.GetInvoiceAsync(id2))!.Duplicates);
        Assert.Equal(InvoiceOutcome.Ok, await store.DecideInvoiceAsync(id, true, mgr, null, 123, DateTimeOffset.UtcNow.AddMonths(12), new(mgr, "invoice.approve", "supplier_invoice", id.ToString())));
        Assert.Equal(123, await store.BalanceAsync(ph));
        Assert.Equal(InvoiceOutcome.NotSubmitted, await store.DecideInvoiceAsync(id, false, mgr, "late", 0, DateTimeOffset.UtcNow, A));
        Assert.Equal(InvoiceOutcome.Ok, await store.DecideInvoiceAsync(id2, false, mgr, "blurry", 0, DateTimeOffset.UtcNow, A));
        Assert.Equal(123, await store.BalanceAsync(ph));
        Assert.Equal(InvoiceOutcome.NotFound, await store.DecideInvoiceAsync(Guid.NewGuid(), true, mgr, null, 1, DateTimeOffset.UtcNow, A));
        var v = (await store.GetInvoiceAsync(id))!;
        Assert.Equal(("approved", 123), (v.Status, v.PointsAwarded));
        Assert.Equal(1, (await store.ListInvoicesAsync(new(null, "approved", 0, 10), new(null, ph))).Items.Count);
        Assert.Equal(2, (await store.ListInvoicesAsync(new(null, null, 0, 10), new(null, ph))).Total);
    }

    [PgFact]
    public async Task Offers_move_from_draft_to_sent_once_and_the_audience_is_the_registered_pharmacies_of_the_area()
    {
        var (ph, area) = await PharmacyAsync(withUser: true); await PharmacyAsync();   // a pharmacy without an account is not reached
        var mgr = await UserAsync();
        await using var db = NewDb(); var store = new EfOfferStore(db);
        var now = DateTimeOffset.UtcNow;
        var id = await store.CreateAsync(new("T", "ع", "b", null, now.AddDays(-1), now.AddDays(5), "push_sms", area), mgr, new(mgr, "offer.create", "offer", null));
        Assert.Single(await store.AudienceAsync(area)); Assert.Equal(ph, (await store.AudienceAsync(area))[0].PharmacyId);
        Assert.True(await store.UpdateDraftAsync(id, new("T2", "ع", null, null, now.AddDays(-1), now.AddDays(6), "push", area), A));
        Assert.Empty(await store.ActiveForAsync(area, now));
        Assert.True(await store.MarkSentAsync(id, 1, 0.35m, now, A));
        Assert.False(await store.MarkSentAsync(id, 1, 0.35m, now, A));
        Assert.False(await store.UpdateDraftAsync(id, new("T3", "ع", null, null, now, now.AddDays(1), "push", area), A));
        Assert.False(await store.DeleteDraftAsync(id, A));
        Assert.Equal([id], (await store.ActiveForAsync(area, now)).Select(o => o.Id));
        Assert.Empty(await store.ActiveForAsync(Guid.NewGuid(), now));
        Assert.True(await store.CancelAsync(id, A)); Assert.False(await store.CancelAsync(id, A));
        Assert.Empty(await store.ActiveForAsync(area, now));
        Assert.Equal("cancelled", (await store.GetAsync(id))!.Status);
        Assert.Single(await store.ListAsync(new([area], "cancelled")));
        var d = await store.CreateAsync(new("D", "د", null, null, now, now.AddDays(1), "push", area), mgr, A);
        Assert.True(await store.DeleteDraftAsync(d, A)); Assert.Null(await store.GetAsync(d));
    }
}
