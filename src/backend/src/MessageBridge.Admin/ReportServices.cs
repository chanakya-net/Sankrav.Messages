using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Providers;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MessageBridge.Admin;

internal static class ReportServices
{
    internal static void Register(WebApplicationBuilder builder, CatalogSettings settings)
    {
        var config = builder.Configuration;
        var reader = config.GetSection("Reporting:Reader").Get<DatabaseOptions>();
        if (reader != null)
        {
            reader.MaxPoolSize = 3;
            builder.Services.AddKeyedSingleton<NpgsqlDataSource>("reports", (_, _) => NpgsqlDataSourceFactory.Create(reader));
            builder.Services.AddKeyedScoped<MessageBridgeDbContext>("reports", (sp, _) =>
                new MessageBridgeDbContext(new DbContextOptionsBuilder<MessageBridgeDbContext>()
                    .UseNpgsql(sp.GetRequiredKeyedService<NpgsqlDataSource>("reports"), pg => pg.CommandTimeout(20)).Options));
        }
        else if (settings.Sender.Mode == WhatsAppMode.MetaLive)
        {
            throw new InvalidOperationException("Configure a dedicated report reader for production.");
        }
        builder.Services.AddScoped<ReportApi>();
        builder.Services.AddScoped<Infrastructure.Reporting.MonthlyClose>();
    }
}
