# The test MCP server (a fake mailbox), for scenarios and live checks. Build from the repository root:
#   docker build -t minirockbot-testmcp:dev -f tools/MiniRockBot.TestMcp/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY tools/MiniRockBot.TestMcp/ tools/MiniRockBot.TestMcp/
RUN dotnet publish tools/MiniRockBot.TestMcp/MiniRockBot.TestMcp.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
USER app
ENV Urls=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "MiniRockBot.TestMcp.dll"]
