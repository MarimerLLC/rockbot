# The test A2A agent, for scenarios and live checks. Build from the repository root:
#   docker build -t minirockbot-testa2a:dev -f tools/MiniRockBot.TestA2A/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY tools/MiniRockBot.TestA2A/ tools/MiniRockBot.TestA2A/
RUN dotnet publish tools/MiniRockBot.TestA2A/MiniRockBot.TestA2A.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
USER app
ENV Urls=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "MiniRockBot.TestA2A.dll"]
