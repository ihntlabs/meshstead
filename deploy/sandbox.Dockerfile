# syntax=docker/dockerfile:1
# The Meshstead sandbox service: the HTTP API in front of a rootless Podman. It is given that Podman's socket and
# nothing else; workspace containers and their runtime image live in that Podman, not here.
# Build from the repo root:  docker build -f deploy/sandbox.Dockerfile -t meshstead-sandbox:local .

# --- .NET ---------------------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json nuget.config Directory.Build.props Directory.Packages.props ./
# Only the sandbox and the projects it references (its protocol, the backend seam, the container backend): it shares no other
# project with the core. Every project the sandbox references is copied (tests/Meshstead.Sandbox.Tests/BackendLayoutTests.cs).
COPY src/Meshstead.SandboxProtocol/Meshstead.SandboxProtocol.csproj src/Meshstead.SandboxProtocol/
COPY src/Meshstead.Sandbox.Abstractions/Meshstead.Sandbox.Abstractions.csproj src/Meshstead.Sandbox.Abstractions/
COPY src/Meshstead.Sandbox.Containers/Meshstead.Sandbox.Containers.csproj src/Meshstead.Sandbox.Containers/
COPY src/Meshstead.Sandbox/Meshstead.Sandbox.csproj src/Meshstead.Sandbox/
RUN dotnet restore src/Meshstead.Sandbox/Meshstead.Sandbox.csproj
COPY src/Meshstead.SandboxProtocol/ src/Meshstead.SandboxProtocol/
COPY src/Meshstead.Sandbox.Abstractions/ src/Meshstead.Sandbox.Abstractions/
COPY src/Meshstead.Sandbox.Containers/ src/Meshstead.Sandbox.Containers/
COPY src/Meshstead.Sandbox/ src/Meshstead.Sandbox/
RUN dotnet publish src/Meshstead.Sandbox/Meshstead.Sandbox.csproj -c Release -o /app /p:UseAppHost=false

# --- runtime ------------------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app .
# Compose runs it as the host user that owns the Podman socket; `app` is only the default.
USER app
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_URLS=http://+:8090 \
    DOTNET_gcServer=0
EXPOSE 8090
ENTRYPOINT ["dotnet", "Meshstead.Sandbox.dll"]
