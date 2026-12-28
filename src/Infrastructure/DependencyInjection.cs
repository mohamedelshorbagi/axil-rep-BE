using AxilRep.Application.Frequency;
using AxilRep.Infrastructure.Frequency;
using AxilRep.Application.CoreRate;
using AxilRep.Infrastructure.CoreRate;
using AxilRep.Infrastructure.Export;
using AxilRep.Application.Admin;
using AxilRep.Application.Auth;
using AxilRep.Application.Config;
using AxilRep.Application.Catalog;
using AxilRep.Application.Doctors;
using AxilRep.Application.Fulfilment;
using AxilRep.Infrastructure.Doctors;
using AxilRep.Infrastructure.Plans;
using AxilRep.Application.Plans;
using AxilRep.Application.Inventory;
using AxilRep.Infrastructure.Fulfilment;
using AxilRep.Infrastructure.Inventory;
using AxilRep.Application.Orders;
using AxilRep.Application.Registrations;
using AxilRep.Infrastructure.Orders;
using AxilRep.Infrastructure.Registrations;
using AxilRep.Application.MasterData;
using AxilRep.Application.Marketing;
using AxilRep.Application.Notifications;
using AxilRep.Application.Returns;
using AxilRep.Application.Targets;
using AxilRep.Application.Points;
using AxilRep.Application.Offers;
using AxilRep.Application.Samples;
using AxilRep.Application.District;
using AxilRep.Application.Decks;
using AxilRep.Application.FieldWork;
using AxilRep.Application.Reports;
using AxilRep.Application.Sync;
using AxilRep.Application.Forecast;
using AxilRep.Application.Suggestions;
using AxilRep.Application.PharmacyStock;
using AxilRep.Application.SalesAreas;
using AxilRep.Application.Pricing;
using AxilRep.Application.Sms;
using AxilRep.Infrastructure.Admin;
using AxilRep.Infrastructure.Auth;
using AxilRep.Infrastructure.Config;
using AxilRep.Infrastructure.Catalog;
using AxilRep.Infrastructure.MasterData;
using AxilRep.Infrastructure.Marketing;
using AxilRep.Infrastructure.Notifications;
using AxilRep.Infrastructure.Returns;
using AxilRep.Infrastructure.Targets;
using AxilRep.Infrastructure.Points;
using AxilRep.Infrastructure.Offers;
using AxilRep.Infrastructure.Samples;
using AxilRep.Infrastructure.District;
using AxilRep.Infrastructure.Decks;
using AxilRep.Infrastructure.FieldWork;
using AxilRep.Infrastructure.Maps;
using AxilRep.Infrastructure.Secrets;
using AxilRep.Application.Providers;
using AxilRep.Infrastructure.Notifications.WebPush;
using AxilRep.Infrastructure.OnBehalf;
using AxilRep.Infrastructure.Reports;
using AxilRep.Infrastructure.Sync;
using AxilRep.Infrastructure.Forecast;
using AxilRep.Infrastructure.Suggestions;
using AxilRep.Infrastructure.PharmacyStock;
using AxilRep.Infrastructure.SalesAreas;
using AxilRep.Infrastructure.Pricing;
using AxilRep.Infrastructure.Persistence;
using AxilRep.Application.Files;
using AxilRep.Application.Deliveries;
using AxilRep.Application.Visits;
using AxilRep.Infrastructure.Deliveries;
using AxilRep.Infrastructure.Visits;
using AxilRep.Infrastructure.Files;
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

        var push = (config["Push:Provider"] ?? "log").ToLowerInvariant();
        Func<IServiceProvider, IPushSender> primaryPush;
        switch (push)
        {
            case "log":
                services.AddSingleton<LogOnlyPushSender>();
                primaryPush = sp => sp.GetRequiredService<LogOnlyPushSender>();
                break;
            case "fcm":
                var fcm = config.GetSection(FcmOptions.SectionName).Get<FcmOptions>() ?? new FcmOptions();
                services.AddSingleton(fcm);
                services.AddSingleton<IFcmGateway, FirebaseFcmGateway>();
                services.AddSingleton<FcmPushSender>();
                primaryPush = sp => sp.GetRequiredService<FcmPushSender>();
                break;
            default:
                throw new InvalidOperationException($"Unknown push provider '{push}'. Set Push:Provider to a supported provider (log, fcm).");
        }
        // browsers can also be reached directly with Web Push (VAPID); that needs the company's own key pair
        var webPush = config.GetSection(WebPushOptions.SectionName).Get<WebPushOptions>() ?? new WebPushOptions();
        services.AddSingleton(webPush);
        if (webPush.Enabled)
        {
            WebPushCrypto.LoadVapidKey(webPush.PublicKey!, webPush.PrivateKey!).Dispose();   // refuse a bad key at startup, not at the first message
            services.AddSingleton(sp => new WebPushSender(new HttpClient { Timeout = TimeSpan.FromSeconds(15) }, webPush, sp.GetRequiredService<TimeProvider>()));
            services.AddSingleton<IPushSender>(sp => new RoutingPushSender(primaryPush(sp), sp.GetRequiredService<WebPushSender>()));
        }
        else services.AddSingleton<IPushSender>(sp => primaryPush(sp));
        services.AddHostedService<SmsRetryWorker>();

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
        var fileOptions = config.GetSection(FileStorageOptions.SectionName).Get<FileStorageOptions>() ?? new FileStorageOptions();
        if (!string.Equals(fileOptions.Provider, "local", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Unknown file storage provider '{fileOptions.Provider}'. Set Files:Provider to a supported provider (local).");
        services.AddSingleton(fileOptions);
        services.AddSingleton<IFileBlobStore, LocalFileBlobStore>();
        services.AddScoped<IFileStore, EfFileStore>();
        services.AddScoped<FileService>();
        services.AddScoped<IVisitStore, EfVisitStore>();
        services.AddScoped<VisitService>();
        services.AddScoped<IDeliveryStore, EfDeliveryStore>();
        services.AddScoped<DeliveryService>();
        services.AddHostedService<FileRetentionWorker>();
        services.AddScoped<ISmsMessageStore, EfSmsMessageStore>();
        services.AddScoped<SmsService>();
        services.AddScoped<ICompanyConfigStore, EfCompanyConfigStore>();
        services.AddScoped<CompanyConfigService>();
        services.AddScoped<INotificationStore, EfNotificationStore>();
        services.AddScoped<IPharmacySmsSwitchStore, EfPharmacySmsSwitchStore>();
        services.AddScoped<PharmacySmsSwitchService>();
        services.AddScoped<NotificationService>();
        services.AddScoped<AuthService>();
        services.AddScoped<EfAdminStore>();
        services.AddScoped<IAdminStore>(sp => sp.GetRequiredService<EfAdminStore>());
        services.AddScoped<IAuditWriter>(sp => sp.GetRequiredService<EfAdminStore>());
        services.AddScoped<AdminService>();
        services.AddScoped<IPricingStore, EfPricingStore>();
        services.AddScoped<PricingService>();
        services.AddScoped<IMasterDataStore, EfMasterDataStore>();
        services.AddScoped<MasterDataService>();
        services.AddScoped<IProductStore, EfProductStore>();
        services.AddScoped<CatalogService>();
        // stock levels come from the inventory service (E5); until it exists nothing is known and every product counts as in stock
        var registration = config.GetSection(RegistrationOptions.SectionName).Get<RegistrationOptions>() ?? new RegistrationOptions();
        services.AddSingleton(registration);
        // documents go to local disk by default; the root is a path outside the application folder in production (AXILR-125 moves this to cloud storage)
        var storageRoot = config["Storage:Root"] ?? Path.Combine(Path.GetTempPath(), "axil-rep-files");
        services.AddSingleton<IDocumentStorage>(new LocalDocumentStorage(storageRoot));
        services.AddScoped<IRegistrationStore, EfRegistrationStore>();
        services.AddScoped<RegistrationService>();
        services.AddScoped<IOrderStore, EfOrderStore>();
        // the points ledger (AXILR-118) and stock reservation (AXILR-72) replace these two when they exist; until then no points can be spent and nothing is reserved
        services.AddScoped<IPointsStore, EfPointsStore>();
        services.AddScoped<IPointsBalance, EfPointsBalance>();
        services.AddScoped<PointsService>();
        services.AddScoped<IOfferStore, EfOfferStore>();
        services.AddScoped<OfferService>();
        services.AddScoped<ISampleStore, EfSampleStore>();
        services.AddScoped<SampleService>();
        services.AddScoped<IDistrictStore, EfDistrictStore>();
        services.AddScoped<DistrictService>();
        services.AddScoped<TeamSampleService>();
        services.AddScoped<IDeckStore, EfDeckStore>();
        services.AddScoped<DeckService>();
        services.AddScoped<IPharmacyStockStore, EfPharmacyStockStore>();
        services.AddScoped<PharmacyStockService>();
        services.AddScoped<IFieldWorkStore, EfFieldWorkStore>();
        services.AddScoped<FieldWorkService>();
        services.AddScoped<AxilRep.Application.Print.PrintService>();
        services.AddScoped<IOnBehalfStore, EfOnBehalfStore>();
        services.AddScoped<OnBehalfService>();
        services.AddScoped<ISyncStore, EfSyncStore>();
        services.AddScoped<SyncService>();
        services.AddScoped<IReportStore, EfReportStore>();
        services.AddScoped<ReportService>();
        services.AddScoped<IForecastStore, EfForecastStore>();
        services.AddScoped<ForecastService>();
        services.AddScoped<IDataSuggestionStore, EfDataSuggestionStore>();
        services.AddScoped<SuggestionService>();
        services.AddScoped<NotificationOrderEvents>();
        services.AddScoped<IOrderEvents>(sp => new PointsOrderEvents(sp.GetRequiredService<NotificationOrderEvents>(), sp.GetRequiredService<PointsService>()));
        services.AddScoped<OrderService>();
        services.AddScoped<OrderDeskService>();
        services.AddScoped<ISpecialDiscountStore, EfSpecialDiscountStore>();
        services.AddScoped<ISpecialDiscountEvents, NotificationSpecialDiscountEvents>();
        services.AddScoped<SpecialDiscountService>();
        // stock: free units for the shop and order service, holds for open orders, and the warehouse's own service
        services.AddScoped<IInventoryStore, EfInventoryStore>();
        services.AddScoped<IStockAvailability, InventoryStockAvailability>();
        services.AddScoped<IStockReservation, InventoryStockReservation>();
        services.AddScoped<InventoryService>();
        services.AddScoped<EfInventoryStore>();
        services.AddScoped<IFulfilmentStore, EfFulfilmentStore>();
        services.AddScoped<FulfilmentService>();
        services.AddScoped<IReturnStore, EfReturnStore>();
        services.AddScoped<ReturnService>();
        services.AddScoped<ITargetStore, EfTargetStore>();
        services.AddScoped<TargetService>();
        services.AddScoped<IExpenseStore, EfExpenseStore>();
        services.AddScoped<ExpenseService>();
        services.AddScoped<IMarketingStore, EfMarketingStore>();
        services.AddScoped<MarketingService>();
        services.AddScoped<ISalesAreaStore, EfSalesAreaStore>();
        services.AddScoped<SalesAreaService>();
        services.AddScoped<IDoctorStore, EfDoctorStore>();
        services.AddScoped<DoctorService>();
        services.AddScoped<IPlanStore, EfPlanStore>();
        services.AddScoped<IPlanEvents, NotificationPlanEvents>();
        services.AddScoped<PlanService>();
        services.AddScoped<IJoinStore, EfJoinStore>();
        services.AddScoped<IJoinEvents, NotificationJoinEvents>();
        services.AddScoped<JoinService>();
        services.AddScoped<IPlanChangeStore, EfPlanChangeStore>();
        services.AddScoped<IPlanChangeEvents, NotificationPlanChangeEvents>();
        services.AddScoped<PlanChangeService>();
        services.AddScoped<ICoreRateStore, EfCoreRateStore>();
        services.AddScoped<CoreRateService>();
        services.AddSingleton<ITableExport, ExcelTableExport>();
        services.AddScoped<IFrequencyStore, EfFrequencyStore>();
        services.AddScoped<FrequencyService>();
        services.AddScoped<IPlanPointStore, EfPlanPointStore>();
        services.AddScoped<PlanOptionService>();
        // Maps: an admin sets the provider and key in company settings (/admin/providers/maps); configuration is the fallback until they do.
        var maps = config.GetSection(MapsOptions.SectionName).Get<MapsOptions>() ?? new MapsOptions();
        var mapsProvider = maps.Provider.Trim().ToLowerInvariant();
        if (!MapsProviderService.Providers.Contains(mapsProvider)) throw new InvalidOperationException($"Unknown maps provider '{maps.Provider}'. Set Maps:Provider to none or google.");
        if (mapsProvider == "google" && string.IsNullOrWhiteSpace(maps.ApiKey)) throw new InvalidOperationException("Maps:ApiKey must be set when Maps:Provider is google.");
        services.AddSingleton(new MapsDefaults(mapsProvider, string.IsNullOrWhiteSpace(maps.ApiKey) ? null : maps.ApiKey));
        services.AddSingleton<ISecretProtector>(AesGcmSecretProtector.FromConfig(config[AesGcmSecretProtector.ConfigKey]));
        services.AddSingleton(new MapsHttp(new HttpClient { Timeout = TimeSpan.FromSeconds(15) }));
        services.AddScoped<IMapsKeyTester, MapsKeyTester>();
        services.AddScoped<MapsProviderService>();
        services.AddScoped<IRoadDistanceProvider, CompanyRoadDistanceProvider>();
        return services;
    }
}
