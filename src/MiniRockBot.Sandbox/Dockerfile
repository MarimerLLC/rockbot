# The sandbox: a shell and the workspace, with no credentials. Build from the repository root:
#   docker build -t minirockbot-sandbox:dev -f src/MiniRockBot.Sandbox/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY src/MiniRockBot.Sandbox/ src/MiniRockBot.Sandbox/
RUN dotnet publish src/MiniRockBot.Sandbox/MiniRockBot.Sandbox.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
RUN apt-get update \
 && apt-get install -y --no-install-recommends \
      bash ca-certificates curl file git jq less procps python3 python3-pip python3-venv \
      ripgrep sqlite3 unzip zip \
 && rm -rf /var/lib/apt/lists/* \
 && mkdir /work && chown app:app /work
WORKDIR /app
COPY --from=build /app .
# rb: scripts' way to the user's MCP servers, through the bridge.
COPY --chmod=755 src/MiniRockBot.Sandbox/rb/rb /usr/local/bin/rb
# The aspnet image's non-root user.
USER app
ENV Sandbox__Root=/work
EXPOSE 8080
ENTRYPOINT ["dotnet", "MiniRockBot.Sandbox.dll"]
