# The Host: the kernel and the AG-UI channel. It holds no credentials: model calls go through the
# bridge, commands through the sandbox. Build from the repository root (compose.yaml does this):
#   docker build -t minirockbot-host:dev -f src/MiniRockBot.Host/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY src/MiniRockBot.Kernel/ src/MiniRockBot.Kernel/
COPY src/MiniRockBot.Host/ src/MiniRockBot.Host/
RUN dotnet publish src/MiniRockBot.Host/MiniRockBot.Host.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
RUN mkdir /data && chown app:app /data
WORKDIR /app
COPY --from=build /app .
# The aspnet image's non-root user.
USER app
ENV Urls=http://+:8080 \
    Kernel__DataDirectory=/data
EXPOSE 8080
ENTRYPOINT ["dotnet", "MiniRockBot.Host.dll"]
