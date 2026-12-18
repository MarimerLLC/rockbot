# The web MCP server (web_search, web_fetch) with its headless Chromium. Build from the repository root:
#   docker build -t rockbot-web:dev -f servers/RockBot.Web/Dockerfile .
# Based on MarimerLLC/rockbot deploy/Dockerfile.browser.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src
RUN case "$TARGETARCH" in arm64) echo linux-arm64 ;; *) echo linux-x64 ;; esac > /rid
COPY global.json Directory.Build.props ./
COPY src/RockBot.Telemetry/RockBot.Telemetry.csproj src/RockBot.Telemetry/
COPY servers/RockBot.Web/RockBot.Web.csproj servers/RockBot.Web/
RUN dotnet restore servers/RockBot.Web/RockBot.Web.csproj -r "$(cat /rid)"
COPY src/RockBot.Telemetry/ src/RockBot.Telemetry/
COPY servers/RockBot.Web/ servers/RockBot.Web/
# A Linux RID, so the output carries only that platform's Playwright driver (node + cli).
RUN dotnet publish servers/RockBot.Web/RockBot.Web.csproj -c Release -r "$(cat /rid)" \
      --self-contained false --no-restore -o /app /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
ENV PLAYWRIGHT_BROWSERS_PATH=/ms-playwright
WORKDIR /app
COPY --from=build /app .
# The Chromium headless shell this Microsoft.Playwright version expects, and its libraries,
# installed with the driver bundled in the package.
RUN NODE=$(echo /app/.playwright/node/linux-*/node) \
 && "$NODE" /app/.playwright/package/cli.js install --with-deps --only-shell chromium \
 && rm -rf /var/lib/apt/lists/* \
 && chmod -R a+rX /ms-playwright /app/.playwright \
 && chmod a+x "$NODE"
USER app
ENV Urls=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "RockBot.Web.dll"]
