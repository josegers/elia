using System.Security.Cryptography.X509Certificates;
using EliaNomination.Application.Abstractions;
using EliaNomination.Application.Contracts;
using EliaNomination.Domain.Enums;
using EliaNomination.Infrastructure.EliaB2B;
using EliaNomination.Infrastructure.Files;
using EliaNomination.Infrastructure.Persistence;
using EliaNomination.Infrastructure.Services;
using EliaNomination.Infrastructure.Workers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace EliaNomination.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddEliaInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration,
        bool enableBackgroundWatchdog = true)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddOptions<EliaB2BOptions>()
            .BindConfiguration(EliaB2BOptions.SectionName);

        services.AddDbContext<EliaDbContext>((sp, options) =>
        {
            var cfg = sp.GetRequiredService<IConfiguration>();
            string provider = cfg["Database:Provider"] ?? "SqlServer";
            string connectionString = cfg.GetConnectionString("DefaultConnection")
                ?? "Server=localhost,1433;Database=EliaNomination;User Id=sa;Password=Your_Strong_Password123!;TrustServerCertificate=True;";

            if (string.Equals(provider, "Sqlite", StringComparison.OrdinalIgnoreCase))
            {
                options.UseSqlite(connectionString);
            }
            else
            {
                options.UseSqlServer(connectionString, sql =>
                {
                    sql.EnableRetryOnFailure(maxRetryCount: 5, maxRetryDelay: TimeSpan.FromSeconds(10), errorNumbersToAdd: null);
                });
            }
        });

        services.AddSingleton<IEliaXmlService, EliaXmlService>();
        services.AddSingleton<IScheduleFileParser, ScheduleFileParser>();
        services.AddSingleton<IDistributedLeaseManager, SqlDistributedLeaseManager>();
        services.AddScoped<INominationOrchestrator, NominationOrchestrator>();

        services.AddHttpClient<IEliaB2BClient, EliaB2BHttpClient>(EliaB2BHttpClient.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(sp =>
            {
                var opts = sp.GetRequiredService<IOptions<EliaB2BOptions>>().Value;
                var handler = new SocketsHttpHandler
                {
                    PooledConnectionLifetime = TimeSpan.FromMinutes(10)
                };

                if (!string.IsNullOrWhiteSpace(opts.ClientCertificatePfxPath) && File.Exists(opts.ClientCertificatePfxPath))
                {
                    var clientCert = X509CertificateLoader.LoadPkcs12FromFile(
                        opts.ClientCertificatePfxPath,
                        opts.ClientCertificatePassword);
                    handler.SslOptions.ClientCertificates = new X509CertificateCollection { clientCert };
                }

                if (opts.AllowUntrustedServerCertificateInDev && opts.Environment != B2BEnvironment.Production)
                {
                    handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
                }

                return handler;
            })
            .AddStandardResilienceHandler();

        if (enableBackgroundWatchdog)
        {
            services.AddHostedService<GateClosureWatchdogWorker>();
        }

        return services;
    }
}
