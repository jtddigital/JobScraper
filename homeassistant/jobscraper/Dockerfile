# syntax=docker/dockerfile:1
# JobScraper as a Home Assistant app. Home Assistant builds this on the device (amd64 or aarch64) from the app folder,
# which holds this file and a copy of src/ (tools/ha/package.py puts them together).
#
# Stage 1 runs on the build machine's own architecture and publishes for the target one, so it's the same .NET SDK work
# on any device (and quick when building for aarch64 on a PC).
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY src/JobScraper/JobScraper.csproj src/JobScraper/
RUN case "$TARGETARCH" in arm64) echo arm64 ;; *) echo x64 ;; esac > /tmp/arch \
 && dotnet restore src/JobScraper/JobScraper.csproj -a "$(cat /tmp/arch)"
COPY src/ src/
RUN dotnet publish src/JobScraper/JobScraper.csproj -c Release -a "$(cat /tmp/arch)" --self-contained false --no-restore -o /app \
 && mkdir -p /app/ai \
 && cp src/JobScraper/*/context.example.md /app/ai/ \
 && rm -f /app/appsettings.Development.json

# Stage 2: the ASP.NET runtime (Ubuntu, with ICU for dates in any culture), the time zone database, and curl (used when a
# career site's Cloudflare bot check refuses .NET's own HTTP client but lets curl through).
FROM mcr.microsoft.com/dotnet/aspnet:10.0
ARG BUILD_VERSION=1.0.0
ARG BUILD_ARCH=amd64
LABEL io.hass.version="${BUILD_VERSION}" io.hass.type="app" io.hass.arch="${BUILD_ARCH}"
RUN apt-get update \
 && apt-get install -y --no-install-recommends tzdata curl ca-certificates \
 && rm -rf /var/lib/apt/lists/*

# Everything that lasts lives in /data (database, API key and settings, resume and context, exports), so it survives
# updates and is in Home Assistant's backups. The page is served to Home Assistant's ingress proxy only.
ENV DOTNET_ENVIRONMENT=Production \
    Ui__Url=http://0.0.0.0:8099 \
    Ui__Mode=ingress \
    Scraper__Database=/data/jobscraper.db \
    Scraper__OutputCsv=/data/jobs.csv \
    Scraper__ExtraSitesDirectory=/config/sites \
    Scraper__ExtraPresetsDirectory=/config/presets \
    Ai__ResumePath=/data/ai/resume \
    Ai__ContextPath=/data/ai/context \
    Ai__HistoryPath=/data/ai/history \
    HomeAssistant__OptionsFile=/data/options.json

WORKDIR /app
COPY --from=build /app /app
ENTRYPOINT ["/app/JobScraper"]
