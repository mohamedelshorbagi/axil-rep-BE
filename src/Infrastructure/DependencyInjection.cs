using AxilRep.Application.Auth;
using AxilRep.Application.Sms;
using AxilRep.Infrastructure.Auth;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Infrastructure.Sms;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AxilRep.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration config)
    {
        var smsOptions = config.GetSection(SmsOptions.SectionName).Get<SmsOptions>() ?? new SmsOptions();
        services.AddSingleton(smsOptions);
        switch (smsOptions.Provider.ToLowerInvariant())
        {
            case "log":
                services.AddSingleton<ISmsSender, LogOnlySmsSender>();
                break;
            default:
                throw new InvalidOperationException(
                    $"Unknown SMS provider '{smsOptions.Provider}'. Set Sms:Provider to a supported provider (log).");
        }

        // Temporary until the sms_messages table (AXILR-120) is merged and mapped.
        services.AddSingleton<ISmsMessageStore, InMemorySmsMessageStore>();
        services.AddSingleton<SmsService>();

        var authOptions = config.GetSection(AuthOptions.SectionName).Get<AuthOptions>() ?? new AuthOptions();
        if (authOptions.JwtKey.Length < 32)
            throw new InvalidOperationException("Auth:JwtKey must be set to a secret of at least 32 characters.");
        services.AddSingleton(authOptions);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IPasswordHasher, IdentityPasswordHasher>();

        var connection = config.GetConnectionString("Default");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("ConnectionStrings:Default must be set to the company's PostgreSQL connection string.");
        services.AddDbContext<AxilDbContext>(o => o.UseNpgsql(connection));
        services.AddScoped<IAuthStore, EfAuthStore>();
        services.AddScoped<AuthService>();
        return services;
    }
}
