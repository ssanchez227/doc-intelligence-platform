using DocIntel.Data.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocIntel.Data;

public static class DataServices
{
    // Database:Provider is "SqlServer" (Azure SQL, migrations) or "Sqlite" (tests and
    // local runs, created from the model). ConnectionStrings:DocIntel points at it.
    // With no provider configured the app still starts but every data call fails:
    // an empty in-memory database stands in.
    public static IServiceCollection AddDocIntelData(this IServiceCollection services, IConfiguration config)
    {
        var provider = config["Database:Provider"];
        var connection = provider is null ? "Data Source=:memory:" : config.GetConnectionString("DocIntel")
            ?? throw new InvalidOperationException("ConnectionStrings:DocIntel is not set.");

        // Interceptors registered by the app (the API's index wake-up) join every context.
        services.AddDbContext<DocIntelDb>((sp, options) =>
        {
            options.AddInterceptors(sp.GetServices<IInterceptor>());
            if (string.Equals(provider, "SqlServer", StringComparison.OrdinalIgnoreCase))
            {
                options.UseSqlServer(connection, sql => sql.EnableRetryOnFailure());
            }
            else
            {
                options.UseSqlite(connection);
            }
        });

        var storage = config.GetSection("Storage").Get<StorageOptions>() ?? new StorageOptions();
        services.AddSingleton(storage);
        services.AddSingleton<IFileStore>(storage.Provider.Equals("Blob", StringComparison.OrdinalIgnoreCase)
            ? new BlobFileStore(storage)
            : new LocalFileStore(storage));

        return services;
    }
}
