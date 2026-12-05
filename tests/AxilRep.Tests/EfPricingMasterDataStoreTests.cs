using AxilRep.Application.Admin;
using AxilRep.Application.MasterData;
using AxilRep.Application.Pricing;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.MasterData;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Infrastructure.Pricing;
using AxilRep.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Tests;

/// <summary>Real PostgreSQL tests (AXILR_TEST_DB) for the pricing-rule and master-data mappings.</summary>
public class EfPricingMasterDataStoreTests
{
    private static string Conn => Environment.GetEnvironmentVariable(PgFactAttribute.EnvVar)!;
    private static readonly TestClock Clock = new(new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.Zero));
    private static AxilDbContext NewDb() => new(new DbContextOptionsBuilder<AxilDbContext>().UseNpgsql(Conn).Options);
    private static string Tag() => Guid.NewGuid().ToString("N")[..8];

    private static async Task<Guid> ActorAsync()
    {
        var id = Guid.NewGuid();
        await using var c = new NpgsqlConnection(Conn);
        await c.OpenAsync();
        await new NpgsqlCommand($"INSERT INTO app_user (id, full_name, email) VALUES ('{id}', 'Actor', '{id:N}@t.com')", c).ExecuteNonQueryAsync();
        return id;
    }

    private static async Task<List<(string Action, string? Before, string? After)>> AuditFor(string entityId)
    {
        await using var db = NewDb();
        return (await new EfAdminStore(db, Clock).QueryAuditAsync(new AuditQuery(EntityId: entityId))).Items.Select(a => (a.Action, a.BeforeJson, a.AfterJson)).ToList();
    }

    [PgFact]
    public async Task Seeded_rules_are_read_edited_and_audited_with_before_and_after()
    {
        var actor = await ActorAsync();
        await using (var db = NewDb())
        {
            var svc = new PricingService(new EfPricingStore(db, Clock));
            var snap = await svc.GetSnapshotAsync();
            Assert.True(snap.EgpPerPoint > 0);
            Assert.Equal(5, (await svc.ListAsync()).Count);

            var original = (await svc.ListAsync()).First(r => r.Key == "special_discount_threshold_egp").Value;
            var changed = original + 1234m;
            Assert.True((await svc.UpdateAsync("special_discount_threshold_egp", changed, actor, "1.2.3.4")).Succeeded);
            await using var db2 = NewDb();
            Assert.Equal(changed, (await new PricingService(new EfPricingStore(db2, Clock)).GetSnapshotAsync()).SpecialDiscountThresholdEgp);

            var audit = (await AuditFor("special_discount_threshold_egp")).First(a => System.Text.Json.JsonDocument.Parse(a.After!).RootElement.GetProperty("value").GetDecimal() == changed);
            Assert.Equal("pricing_rule.update", audit.Action);
            Assert.Equal("egp", System.Text.Json.JsonDocument.Parse(audit.After!).RootElement.GetProperty("unit").GetString());

            await using var db3 = NewDb();
            await new PricingService(new EfPricingStore(db3, Clock)).UpdateAsync("special_discount_threshold_egp", original, actor, null);   // restore the seed
        }
        await using var c = new NpgsqlConnection(Conn);
        await c.OpenAsync();
        Assert.Equal(actor, (Guid)(await new NpgsqlCommand("SELECT updated_by FROM pricing_rule WHERE key='special_discount_threshold_egp'", c).ExecuteScalarAsync())!);
    }

    [PgFact]
    public async Task Database_rejects_what_the_service_would_also_reject()
    {
        // the CHECK constraints are the last line of defence: bypass the service and write directly
        await using var db = NewDb();
        var store = new EfPricingStore(db, Clock);
        await Assert.ThrowsAnyAsync<Exception>(() => store.UpdateAsync("cash_discount_pct", 150m, null, new AuditRecord(null, "x", "pricing_rule", "cash_discount_pct")));
    }

    [PgFact]
    public async Task Every_master_list_round_trips_create_update_get_list_and_delete()
    {
        var actor = await ActorAsync();
        foreach (var list in Enum.GetValues<MasterList>())
        {
            await using var db = NewDb();
            var svc = new MasterDataService(new EfMasterDataStore(db));
            var code = "t" + Tag();
            var input = new MasterInput(code, "Name " + code, "اسم " + code,
                Kind: list == MasterList.Classes ? "pharmacy" : null, SortOrder: list == MasterList.ProductLines ? 7 : null);
            var created = await svc.CreateAsync(list, input, actor, null);
            Assert.True(created.Succeeded, $"{list}: {created.Message}");
            var id = created.Value!.Id;

            await using var db2 = NewDb();
            var svc2 = new MasterDataService(new EfMasterDataStore(db2));
            var listed = await svc2.ListAsync(list, null, false);
            var item = listed.Single(x => x.Id == id);
            Assert.Equal("اسم " + code, item.NameAr);                      // Arabic survives the round trip
            if (list == MasterList.Classes) Assert.Equal("pharmacy", item.Kind);
            if (list == MasterList.ProductLines) Assert.Equal(7, item.SortOrder);

            Assert.Equal(AdminError.Conflict, (await svc2.CreateAsync(list, input, actor, null)).Error);   // duplicate code

            Assert.True((await svc2.UpdateAsync(list, id, input with { NameEn = "Renamed", Active = false }, actor, null)).Succeeded);
            await using var db3 = NewDb();
            var svc3 = new MasterDataService(new EfMasterDataStore(db3));
            Assert.DoesNotContain(await svc3.ListAsync(list, null, false), x => x.Id == id);   // inactive hidden
            Assert.Contains(await svc3.ListAsync(list, null, true), x => x.Id == id && x.NameEn == "Renamed");

            Assert.True((await svc3.DeleteAsync(list, id, actor, null)).Succeeded);
            var audit = await AuditFor(id.ToString());
            Assert.Equal(3, audit.Count);                                  // create, update, delete
            Assert.Contains(audit, a => a.Action.EndsWith(".delete") && a.Before is not null);
        }
    }

    [PgFact]
    public async Task Class_codes_are_unique_per_kind_in_the_database_too()
    {
        var actor = await ActorAsync();
        await using var db = NewDb();
        var svc = new MasterDataService(new EfMasterDataStore(db));
        var code = "k" + Tag();
        Assert.True((await svc.CreateAsync(MasterList.Classes, new(code, "A", "أ", Kind: "doctor"), actor, null)).Succeeded);
        await using var db2 = NewDb();
        var svc2 = new MasterDataService(new EfMasterDataStore(db2));
        Assert.True((await svc2.CreateAsync(MasterList.Classes, new(code, "A", "أ", Kind: "pharmacy"), actor, null)).Succeeded);
        Assert.Equal(AdminError.Conflict, (await svc2.CreateAsync(MasterList.Classes, new(code, "A2", "أ", Kind: "doctor"), actor, null)).Error);
    }

    [PgFact]
    public async Task An_area_with_children_cannot_be_deleted_and_no_audit_row_is_kept()
    {
        var actor = await ActorAsync();
        await using var db = NewDb();
        var svc = new MasterDataService(new EfMasterDataStore(db));
        var parent = (await svc.CreateAsync(MasterList.Areas, new("p" + Tag(), "Gov", "محافظة"), actor, null)).Value!;
        await using var db2 = NewDb();
        var svc2 = new MasterDataService(new EfMasterDataStore(db2));
        await svc2.CreateAsync(MasterList.Areas, new("c" + Tag(), "City", "مدينة", ParentId: parent.Id), actor, null);

        await using var db3 = NewDb();
        var del = await new MasterDataService(new EfMasterDataStore(db3)).DeleteAsync(MasterList.Areas, parent.Id, actor, null);
        Assert.Equal(AdminError.Conflict, del.Error);
        Assert.DoesNotContain(await AuditFor(parent.Id.ToString()), a => a.Action == "area.delete");   // the failed delete left nothing behind
        await using var db4 = NewDb();
        Assert.NotNull(await new EfMasterDataStore(db4).GetAsync(MasterList.Areas, parent.Id));
    }

    [PgFact]
    public async Task Area_hierarchy_loop_is_stopped_before_the_database()
    {
        var actor = await ActorAsync();
        await using var db = NewDb();
        var svc = new MasterDataService(new EfMasterDataStore(db));
        var gov = (await svc.CreateAsync(MasterList.Areas, new("g" + Tag(), "Gov", "محافظة"), actor, null)).Value!;
        await using var db2 = NewDb();
        var svc2 = new MasterDataService(new EfMasterDataStore(db2));
        var city = (await svc2.CreateAsync(MasterList.Areas, new("c" + Tag(), "City", "مدينة", ParentId: gov.Id), actor, null)).Value!;
        await using var db3 = NewDb();
        var r = await new MasterDataService(new EfMasterDataStore(db3)).UpdateAsync(MasterList.Areas, gov.Id, new(gov.Code, "Gov", "محافظة", ParentId: city.Id), actor, null);
        Assert.Equal(AdminError.Invalid, r.Error);
    }
}
