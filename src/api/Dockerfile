# Build context: the repository root (the API uses the shared data library).
#   docker build -f src/api/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/shared/DocIntel.Data/DocIntel.Data.csproj src/shared/DocIntel.Data/
COPY src/api/DocIntel.Api/DocIntel.Api.csproj src/api/DocIntel.Api/
RUN dotnet restore src/api/DocIntel.Api/DocIntel.Api.csproj
COPY src/shared/DocIntel.Data/ src/shared/DocIntel.Data/
COPY src/api/DocIntel.Api/ src/api/DocIntel.Api/
RUN dotnet publish src/api/DocIntel.Api/DocIntel.Api.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
# The .NET images listen on 8080 and run as the non-root "app" user.
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "DocIntel.Api.dll"]
