ARG BUILD_FROM=ghcr.io/home-assistant/amd64-base-debian:bookworm
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

RUN apt-get update && apt-get install -y --no-install-recommends clang zlib1g-dev && rm -rf /var/lib/apt/lists/*

COPY Meshstead.slnx Directory.Build.props Directory.Packages.props global.json ./
COPY src/Meshstead.NodeProtocol/ src/Meshstead.NodeProtocol/
COPY src/Meshstead.Node/ src/Meshstead.Node/

RUN dotnet publish src/Meshstead.Node/Meshstead.Node.csproj -c Release -o /app/publish

FROM ${BUILD_FROM}
RUN apt-get update && apt-get install -y --no-install-recommends ca-certificates jq && rm -rf /var/lib/apt/lists/*

COPY --from=build /app/publish/meshstead-node /usr/local/bin/meshstead-node
COPY deploy/ha-addon/run.sh /run.sh
RUN chmod a+x /run.sh

CMD ["/run.sh"]
