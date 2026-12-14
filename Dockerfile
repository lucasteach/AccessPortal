# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY Guichet.Acces.slnx ./
COPY src/Guichet.Acces.Domain/Guichet.Acces.Domain.csproj src/Guichet.Acces.Domain/
COPY src/Guichet.Acces.Application/Guichet.Acces.Application.csproj src/Guichet.Acces.Application/
COPY src/Guichet.Acces.Infrastructure/Guichet.Acces.Infrastructure.csproj src/Guichet.Acces.Infrastructure/
COPY src/Guichet.Acces.Web/Guichet.Acces.Web.csproj src/Guichet.Acces.Web/

RUN dotnet restore src/Guichet.Acces.Web/Guichet.Acces.Web.csproj

COPY src/ src/

RUN dotnet publish src/Guichet.Acces.Web/Guichet.Acces.Web.csproj \
    -c Release \
    -o /app/publish \
    --no-restore \
    /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

# Utilitaire minimal pour la sonde de santé HTTP et prise en charge LDAPS (libldap/ca-certificates)
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl ca-certificates libldap2 \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /app/App_Data /app/App_Data/logs /app/App_Data/backups /app/App_Data/keys /app/App_Data/branding \
    && chown -R $APP_UID:$APP_UID /app

COPY --from=build --chown=$APP_UID:$APP_UID /app/publish ./

ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_EnableDiagnostics=0

EXPOSE 8080
VOLUME ["/app/App_Data"]

USER $APP_UID

HEALTHCHECK --interval=30s --timeout=5s --start-period=15s --retries=3 \
    CMD curl --fail --silent http://127.0.0.1:8080/health/live || exit 1

ENTRYPOINT ["dotnet", "Guichet.Acces.Web.dll"]
