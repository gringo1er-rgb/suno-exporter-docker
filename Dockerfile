FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY SunoExporterDocker.csproj ./
RUN dotnet restore SunoExporterDocker.csproj
COPY . ./
RUN dotnet publish SunoExporterDocker.csproj -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg curl ca-certificates tzdata \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /app
COPY --from=build /app/publish ./

ENV PORT=8688 \
    SUNO_DATA_DIR=/data \
    SUNO_EXPORT_DIR=/exports \
    ASPNETCORE_ENVIRONMENT=Production

VOLUME ["/data", "/exports"]
EXPOSE 8688

HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
    CMD curl -fsS http://127.0.0.1:${PORT}/api/health || exit 1

LABEL org.opencontainers.image.title="suno-exporter-docker" \
      org.opencontainers.image.description="Suno Exporter Docker avec interface Web d'administration et serveur MCP pour export/conversion MP3 automatisée" \
      org.opencontainers.image.source="https://github.com/gringo1er-rgb/suno-exporter-docker" \
      org.opencontainers.image.licenses="MIT"

ENTRYPOINT ["dotnet", "SunoExporterDocker.dll"]
