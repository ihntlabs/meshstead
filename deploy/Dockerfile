# syntax=docker/dockerfile:1
# Porchlight: one image for the API, the hub and the built web app.
# Build from the repo root:  docker build -f deploy/Dockerfile -t porchlight:local .

# --- web app ------------------------------------------------------------------------------------
FROM node:24-bookworm-slim AS web
WORKDIR /src
RUN corepack enable
COPY web/package.json web/pnpm-lock.yaml web/
RUN cd web && pnpm install --frozen-lockfile
COPY web/ web/
# vite emits to ../src/Porchlight.Web/wwwroot
RUN mkdir -p src/Porchlight.Web && cd web && pnpm build

# --- .NET ---------------------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json nuget.config Directory.Build.props Directory.Packages.props Porchlight.slnx ./
COPY src/ src/
# Pre-generate Wolverine's handler and endpoint code so production runs in Static mode, without Roslyn.
RUN cd src/Porchlight.Web && dotnet run -- codegen write
COPY --from=web /src/src/Porchlight.Web/wwwroot src/Porchlight.Web/wwwroot
RUN dotnet publish src/Porchlight.Web/Porchlight.Web.csproj -c Release -o /app /p:UseAppHost=false

# --- runtime ------------------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app .
RUN mkdir -p /data && chown app:app /data
USER app
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_URLS=http://+:8080 \
    Porchlight__DataDir=/data \
    DOTNET_gcServer=0
VOLUME /data
EXPOSE 8080
ENTRYPOINT ["dotnet", "Porchlight.Web.dll"]
