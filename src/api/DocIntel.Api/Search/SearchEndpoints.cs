using DocIntel.Api.Auth;
using DocIntel.Api.Content;

namespace DocIntel.Api.Search;

public static class SearchEndpoints
{
    public static IServiceCollection AddSearch(this IServiceCollection services, IConfiguration config)
    {
        var settings = config.GetSection("Search").Get<SearchSettings>() ?? new SearchSettings();
        if (string.IsNullOrEmpty(settings.Endpoint))
        {
            services.AddSingleton<IChunkSearch, NoChunkSearch>();
        }
        else
        {
            services.AddSingleton<IChunkSearch>(new AzureChunkSearch(settings));
        }
        services.AddScoped<SearchService>();
        return services;
    }

    // UC-20: GET /api/search?q=&category=&status=&version=
    public static void MapSearchEndpoints(this WebApplication app)
    {
        app.MapGet("/api/search", async (string? q, int? category, string? status, string? version,
                CurrentUser user, SearchService service, CancellationToken ct) =>
            {
                try
                {
                    return Results.Ok(await service.SearchAsync(user, q, category, status, version, ct));
                }
                catch (ContentException ex)
                {
                    return Results.Json(ex.Body, statusCode: ex.Status);
                }
                catch (SearchUnavailableException ex)
                {
                    return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            })
            .RequireAuthorization();
    }
}
