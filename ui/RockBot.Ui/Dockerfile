# The web UI (Blazor Server). It holds the Host access token and nothing else, and talks only to
# the Host. Build from the repository root (compose.yaml does this):
#   docker build -t rockbot-ui:dev -f ui/RockBot.Ui/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY ui/RockBot.Ui/ ui/RockBot.Ui/
RUN dotnet publish ui/RockBot.Ui/RockBot.Ui.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
RUN mkdir /data && chown app:app /data
WORKDIR /app
COPY --from=build /app .
# The aspnet image's non-root user.
USER app
ENV Urls=http://+:8080 \
    DataProtection__KeyRingPath=/data/keys
EXPOSE 8080
ENTRYPOINT ["dotnet", "RockBot.Ui.dll"]
