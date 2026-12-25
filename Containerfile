# Friheim intermediate API — ASP.NET Core Minimal APIs (C#), REST/JSON.
# This is the only site component allowed to hold a (least-privilege)
# database login. No Node/TypeScript in the API (Allan, 2026-12-25).
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /build
COPY src/Friheim.Api.csproj ./src/
RUN dotnet restore src/Friheim.Api.csproj
COPY src ./src
RUN dotnet publish src/Friheim.Api.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0
RUN apt-get update -qq && apt-get install -y -qq --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /srv/friheim
WORKDIR /app
COPY --from=build /app .
COPY --chmod=644 news.json /srv/friheim/news.json
ENV FRIHEIM_API_PORT=8081 FRIHEIM_NEWS_PATH=/srv/friheim/news.json \
    ASPNETCORE_ENVIRONMENT=Production DOTNET_CLI_TELEMETRY_OPTOUT=1
EXPOSE 8081
USER app
HEALTHCHECK --interval=10s --timeout=3s --retries=3 \
    CMD curl -fsS http://127.0.0.1:8081/healthz || exit 1
ENTRYPOINT ["dotnet", "Friheim.Api.dll"]
