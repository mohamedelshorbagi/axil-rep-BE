using AxilRep.Application.Admin;
using AxilRep.Application.Catalog;
using AxilRep.Application.MasterData;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Catalog;
using AxilRep.Infrastructure.MasterData;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AxilRep.Tests;

/// <summary>Real PostgreSQL tests (AXILR_TEST_DB) for the product mapping and queries.</summary>
public class EfProductStoreTests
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

    private static async Task<Guid> LineAsync(Guid actor)
    {
        await using var db = NewDb();
        return (await new MasterDataService(new EfMasterDataStore(db)).CreateAsync(MasterList.ProductLines, new("L" + Tag(), "Line", "خط"), actor, null)).Value!.Id;
    }

    private static CatalogService Svc(AxilDbContext db) => new(new EfProductStore(db), new NoStockAvailability());

    private static ProductInput Input(Guid line, string code, string en = "Panadol", string ar = "بانادول") => new(code, line, en, ar, 100.50m, 120m, Dose: "500 mg", Pack: "20 tabs", ProductDiscountPct: 5m, UseAr: "مسكن");

    [PgFact]
    public async Task A_product_round_trips_every_field_with_Arabic_text_and_a_complete_audit_row()
    {
        var actor = await ActorAsync();
        var line = await LineAsync(actor);
        var code = "P" + Tag();
        await using var db = NewDb();
        var created = await Svc(db).CreateAsync(Input(line, code), actor, "9.9.9.9");
        Assert.True(created.Succeeded, created.Message);

        await using var db2 = NewDb();
        var p = (await Svc(db2).GetAsync(created.Value!.Id, false))!;
        Assert.Equal(100.50m, p.PharmacyPrice);
        Assert.Equal("بانادول", p.NameAr);
        Assert.Equal("مسكن", p.UseAr);
        Assert.Equal(5m, p.ProductDiscountPct);
        Assert.Equal("auto", p.AvailabilityOverride);
        Assert.False(p.PreOrder);

        await using var db3 = NewDb();
        var audit = (await new EfAdminStore(db3, Clock).QueryAuditAsync(new AuditQuery(EntityId: p.Id.ToString()))).Items.Single();
        Assert.Equal("product.create", audit.Action);
        Assert.Equal(actor, audit.ActorUserId);
    }

    [PgFact]
    public async Task Duplicate_codes_are_a_conflict_and_the_database_agrees()
    {
        var actor = await ActorAsync();
        var line = await LineAsync(actor);
        var code = "P" + Tag();
        await using var db = NewDb();
        Assert.True((await Svc(db).CreateAsync(Input(line, code), actor, null)).Succeeded);
        await using var db2 = NewDb();
        Assert.Equal(AdminError.Conflict, (await Svc(db2).CreateAsync(Input(line, code), actor, null)).Error);
        // bypassing the service: the unique constraint is the last line of defence
        await using var db3 = NewDb();
        await Assert.ThrowsAnyAsync<Exception>(() => new EfProductStore(db3).CreateAsync(Input(line, code), new AuditRecord(actor, "product.create", "product", null)));
    }

    [PgFact]
    public async Task Update_and_override_are_saved_with_their_audit_rows()
    {
        var actor = await ActorAsync();
        var line = await LineAsync(actor);
        await using var db = NewDb();
        var p = (await Svc(db).CreateAsync(Input(line, "P" + Tag()), actor, null)).Value!;

        await using var db2 = NewDb();
        var upd = await Svc(db2).UpdateAsync(p.Id, Input(line, p.Code, "Renamed") with { PharmacyPrice = 90m, Active = false }, actor, null);
        Assert.True(upd.Succeeded, upd.Message);
        await using var db3 = NewDb();
        var ov = await Svc(db3).SetOverrideAsync(p.Id, "unavailable", actor, null);
        Assert.True(ov.Value!.PreOrder);
        Assert.False(ov.Value.Active);
        Assert.Equal("Renamed", ov.Value.NameEn);

        await using var db4 = NewDb();
        var actions = (await new EfAdminStore(db4, Clock).QueryAuditAsync(new AuditQuery(EntityId: p.Id.ToString()))).Items.Select(a => a.Action).ToList();
        Assert.Equal(3, actions.Count);
        Assert.Contains("product.availability", actions);
    }

    [PgFact]
    public async Task List_filters_by_line_searches_code_and_both_names_and_treats_wildcards_literally()
    {
        var actor = await ActorAsync();
        var lineA = await LineAsync(actor);
        var lineB = await LineAsync(actor);
        var t = Tag();
        await using (var db = NewDb())
        {
            var svc = Svc(db);
            await svc.CreateAsync(Input(lineA, "A" + t, "Alpha " + t, "ألفا" + t), actor, null);
            await svc.CreateAsync(Input(lineB, "B" + t, "Beta 100% " + t, "بيتا" + t), actor, null);
            await svc.CreateAsync(Input(lineB, "C" + t, "Gamma " + t, "جاما" + t) with { Active = false }, actor, null);
        }
        await using var q = NewDb();
        var s = Svc(q);
        Assert.Equal(2, (await s.ListAsync(new ProductQuery(Search: t), default)).Total);          // inactive hidden
        Assert.Equal(3, (await s.ListAsync(new ProductQuery(Search: t, IncludeInactive: true), default)).Total);
        Assert.Single((await s.ListAsync(new ProductQuery(LineId: lineA), default)).Items);
        Assert.Single((await s.ListAsync(new ProductQuery(Search: "alpha " + t.ToUpperInvariant()), default)).Items);   // case-insensitive
        Assert.Single((await s.ListAsync(new ProductQuery(Search: "بيتا" + t), default)).Items);                         // Arabic
        Assert.Single((await s.ListAsync(new ProductQuery(Search: "100% " + t), default)).Items);                       // % is literal
        Assert.Empty((await s.ListAsync(new ProductQuery(Search: "%" + t + "%x"), default)).Items);
        var paged = await s.ListAsync(new ProductQuery(Search: t, IncludeInactive: true, Skip: 1, Take: 1), default);
        Assert.Equal(3, paged.Total);
        Assert.Equal("B" + t, paged.Items.Single().Code);                                            // ordered by code
    }

    [PgFact]
    public async Task A_product_line_with_products_cannot_be_deleted_and_the_service_checks_the_line()
    {
        var actor = await ActorAsync();
        var line = await LineAsync(actor);
        await using var db = NewDb();
        Assert.True((await Svc(db).CreateAsync(Input(line, "P" + Tag()), actor, null)).Succeeded);
        Assert.Equal(AdminError.Invalid, (await Svc(db).CreateAsync(Input(Guid.NewGuid(), "P" + Tag()), actor, null)).Error);
        await using var db2 = NewDb();
        Assert.Equal(AdminError.Conflict, (await new MasterDataService(new EfMasterDataStore(db2)).DeleteAsync(MasterList.ProductLines, line, actor, null)).Error);
    }
}
