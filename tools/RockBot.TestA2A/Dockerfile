# The test A2A agent, for scenarios and live checks. Build from the repository root:
#   docker build -t rockbot-testa2a:dev -f tools/RockBot.TestA2A/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY tools/RockBot.TestA2A/ tools/RockBot.TestA2A/
RUN dotnet publish tools/RockBot.TestA2A/RockBot.TestA2A.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
USER app
ENV Urls=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "RockBot.TestA2A.dll"]
