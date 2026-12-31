FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY SunoExporterDocker.csproj ./
RUN RID=$( [ "$TARGETARCH" = "arm64" ] && echo "linux-arm64" || echo "linux-x64" ) \
    && dotnet restore SunoExporterDocker.csproj -r "$RID"
COPY . ./
RUN RID=$( [ "$TARGETARCH" = "arm64" ] && echo "linux-arm64" || echo "linux-x64" ) \
    && dotnet publish SunoExporterDocker.csproj -c Release -r "$RID" --self-contained true -o /app/publish

FROM debian:trixie-slim AS runtime
RUN apt-get update \
    && apt-get install -y --no-install-recommends \
       ca-certificates curl tzdata libicu76 \
       ffmpeg \
       chromium xvfb x11vnc novnc openbox \
       fonts-dejavu-core fonts-noto-color-emoji \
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
      org.opencontainers.image.description="Suno Exporter Docker avec connexion Suno intégrée (E-mail/Mot de passe & OAuth), interface Web et serveur MCP" \
      org.opencontainers.image.source="https://github.com/gringo1er-rgb/suno-exporter-docker" \
      org.opencontainers.image.licenses="MIT"

ENTRYPOINT ["/app/SunoExporterDocker"]
