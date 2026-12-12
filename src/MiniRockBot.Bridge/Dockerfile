# The bridge: the only container that holds credentials (model provider keys, later MCP server
# keys and OAuth tokens). Build from the repository root (compose.yaml does this):
#   docker build -t minirockbot-bridge:dev -f src/MiniRockBot.Bridge/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY src/MiniRockBot.Bridge/ src/MiniRockBot.Bridge/
RUN dotnet publish src/MiniRockBot.Bridge/MiniRockBot.Bridge.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
RUN mkdir /data && chown app:app /data
WORKDIR /app
COPY --from=build /app .
# The aspnet image's non-root user.
USER app
ENV Urls=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "MiniRockBot.Bridge.dll"]
