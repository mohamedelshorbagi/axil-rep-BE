using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AxilRep.Application.Config;
using AxilRep.Application.CoreRate;
using AxilRep.Application.Frequency;
using AxilRep.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AxilRep.Tests;

/// <summary>Core Rate and Doctor Frequency belong to the seeded <c>weekly_plans</c> module.</summary>
public class ReportModuleTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Theory]
    [InlineData("/core-rate/employees", true)]
    [InlineData("/core-rate/employees", false)]
    [InlineData("/frequency?month=2026-12", true)]
    [InlineData("/frequency?month=2026-12", false)]
    public async Task The_weekly_plans_module_switches_the_report(string url, bool enabled)
    {
        var config = new FakeConfigStore { Modules = { new ModuleInfo("weekly_plans", "Weekly plans", "الخطط الأسبوعية", enabled, 1) } };
        var client = factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
        {
            s.RemoveAll<ICompanyConfigStore>(); s.AddSingleton<ICompanyConfigStore>(config);
            s.RemoveAll<ICoreRateStore>(); s.AddSingleton<ICoreRateStore>(new FakeCoreRateStore());
            s.RemoveAll<IFrequencyStore>(); s.AddSingleton<IFrequencyStore>(new FakeFrequencyStore());
        })).CreateClient();
        var email = $"{Guid.NewGuid():N}@t.com";
        factory.AddUser(email, "Passw0rd!x", [], ["global"]);
        var login = await client.PostAsJsonAsync("/auth/login", new { identifier = email, password = "Passw0rd!x" });
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString();
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);

        var status = (await client.GetAsync(url)).StatusCode;

        if (enabled) Assert.NotEqual(HttpStatusCode.NotFound, status);
        else Assert.Equal(HttpStatusCode.NotFound, status);
    }
}
