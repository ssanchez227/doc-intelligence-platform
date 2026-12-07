using DocIntel.Data;
using Microsoft.EntityFrameworkCore;

namespace DocIntel.Api.Data;

public static class DataSetup
{
    // Azure SQL: apply migrations when Database:MigrateOnStartup is true (the API's
    // identity holds db_ddladmin; revisit before M8). SQLite: create from the model.
    public static async Task PrepareDatabaseAsync(this WebApplication app)
    {
        if (app.Configuration["Database:Provider"] is null)
        {
            app.Logger.LogWarning("Database:Provider is not set; data endpoints will fail.");
            return;
        }

        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DocIntelDb>();

        if (db.Database.IsSqlite())
        {
            var source = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(db.Database.GetConnectionString()).DataSource;
            var inMemory = source == ":memory:" || source.StartsWith("file:", StringComparison.Ordinal);
            if (!inMemory && Path.GetDirectoryName(Path.GetFullPath(source)) is { Length: > 0 } folder)
            {
                Directory.CreateDirectory(folder);
            }
            await db.Database.EnsureCreatedAsync();
        }
        else if (app.Configuration.GetValue<bool>("Database:MigrateOnStartup"))
        {
            await db.Database.MigrateAsync();
        }
    }
}
