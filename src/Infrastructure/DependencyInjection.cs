using AxilRep.Application.Sms;
using AxilRep.Infrastructure.Sms;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AxilRep.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration config)
    {
        var options = config.GetSection(SmsOptions.SectionName).Get<SmsOptions>() ?? new SmsOptions();
        services.AddSingleton(options);
        var provider = config[$"{SmsOptions.SectionName}:Provider"] ?? "log";
        switch (provider.ToLowerInvariant())
        {
            case "log":
                services.AddSingleton<ISmsSender, LogOnlySmsSender>();
                break;
            default:
                throw new InvalidOperationException(
                    $"Unknown SMS provider '{provider}'. Set Sms:Provider to a supported provider (log).");
        }

        services.AddSingleton<ISmsMessageStore, InMemorySmsMessageStore>();
        services.AddSingleton<SmsService>();
        return services;
    }
}
