# The sandbox: a shell and the workspace, with no credentials. Build from the repository root:
#   docker build -t rockbot-sandbox:dev -f src/RockBot.Sandbox/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY src/RockBot.Sandbox/ src/RockBot.Sandbox/
RUN dotnet publish src/RockBot.Sandbox/RockBot.Sandbox.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
# The sandbox has no internet, so the document toolkit is baked in: pandoc, and Python libraries
# for Word, Excel, PowerPoint and PDF (weasyprint is also pandoc's PDF engine; it needs pango;
# pypdfium2 draws a PDF's pages as images, for charts that are in neither its text nor its images). LibreOffice reads the old
# formats (.doc, .xls, .ppt) and makes PDFs that keep an Office file's layout; Carlito and Caladea
# have the widths of Calibri and Cambria, so lines break where they did in Office.
RUN apt-get update \
 && apt-get install -y --no-install-recommends \
      bash ca-certificates curl file git jq less procps python3 python3-pip python3-venv \
      ripgrep sqlite3 unzip zip \
      pandoc libpango-1.0-0 libpangoft2-1.0-0 libharfbuzz-subset0 fonts-dejavu-core fonts-liberation \
      libreoffice-writer-nogui libreoffice-calc-nogui libreoffice-impress-nogui \
      fonts-crosextra-carlito fonts-crosextra-caladea \
 && pip3 install --no-cache-dir --break-system-packages \
      python-docx==1.2.0 openpyxl==3.1.5 python-pptx==1.0.2 pypdf==7.3.1 pypdfium2==5.16.0 \
      reportlab==5.1.3 weasyprint==70.0 markdown==3.11.4 matplotlib==3.11.2 \
 && python3 -c "import docx, openpyxl, pptx, pypdf, pypdfium2, reportlab, weasyprint, markdown, matplotlib" \
 && rm -rf /var/lib/apt/lists/* \
 && mkdir /work && chown app:app /work
WORKDIR /app
COPY --from=build /app .
# rb: scripts' way to the user's MCP servers, through the bridge.
COPY --chmod=755 src/RockBot.Sandbox/rb/rb /usr/local/bin/rb
# Ahead of LibreOffice's own on the path; see the script for why.
COPY --chmod=755 src/RockBot.Sandbox/office/soffice /usr/local/bin/soffice
COPY --chmod=755 src/RockBot.Sandbox/office/soffice /usr/local/bin/libreoffice
# The aspnet image's non-root user.
USER app
ENV Sandbox__Root=/work
EXPOSE 8080
ENTRYPOINT ["dotnet", "RockBot.Sandbox.dll"]
