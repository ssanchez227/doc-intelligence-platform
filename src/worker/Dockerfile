# Build context: the repository root (the worker uses the shared data library).
#   docker build -f src/worker/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/shared/DocIntel.Data/DocIntel.Data.csproj src/shared/DocIntel.Data/
COPY src/worker/DocIntel.Worker/DocIntel.Worker.csproj src/worker/DocIntel.Worker/
RUN dotnet restore src/worker/DocIntel.Worker/DocIntel.Worker.csproj
COPY src/shared/DocIntel.Data/ src/shared/DocIntel.Data/
COPY src/worker/DocIntel.Worker/ src/worker/DocIntel.Worker/
RUN dotnet publish src/worker/DocIntel.Worker/DocIntel.Worker.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
ENTRYPOINT ["dotnet", "DocIntel.Worker.dll"]
