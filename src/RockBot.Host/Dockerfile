# The Host: the kernel and the AG-UI channel. It holds no credentials: model calls go through the
# bridge, commands through the sandbox. Build from the repository root (compose.yaml does this):
#   docker build -t rockbot-host:dev -f src/RockBot.Host/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY src/RockBot.Kernel/ src/RockBot.Kernel/
COPY src/RockBot.Llm.Anthropic/ src/RockBot.Llm.Anthropic/
COPY src/RockBot.Telemetry/ src/RockBot.Telemetry/
COPY src/RockBot.Host/ src/RockBot.Host/
RUN dotnet publish src/RockBot.Host/RockBot.Host.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
RUN mkdir /data && chown app:app /data
WORKDIR /app
COPY --from=build /app .
# The aspnet image's non-root user.
USER app
ENV Urls=http://+:8080 \
    Kernel__DataDirectory=/data
EXPOSE 8080
ENTRYPOINT ["dotnet", "RockBot.Host.dll"]
