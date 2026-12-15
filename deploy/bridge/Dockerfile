FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

RUN apt-get update && apt-get install -y --no-install-recommends clang zlib1g-dev && rm -rf /var/lib/apt/lists/*

COPY Meshstead.slnx Directory.Build.props Directory.Packages.props global.json ./
COPY src/Meshstead.NodeProtocol/ src/Meshstead.NodeProtocol/
COPY src/Meshstead.Node/ src/Meshstead.Node/

RUN dotnet publish src/Meshstead.Node/Meshstead.Node.csproj -c Release -o /app/publish

FROM debian:bookworm-slim AS runtime
RUN apt-get update && apt-get install -y --no-install-recommends ca-certificates && rm -rf /var/lib/apt/lists/* \
    && useradd --create-home --uid 10001 --shell /usr/sbin/nologin meshstead \
    && mkdir -p /data && chown 10001:10001 /data && chmod 700 /data

COPY --from=build /app/publish/meshstead-node /usr/local/bin/meshstead-node

USER 10001:10001
ENV MESHSTEAD_NODE_HOME=/data
ENV MESHSTEAD_NODE_PROFILE=lan-bridge
VOLUME ["/data"]

ENTRYPOINT ["/usr/local/bin/meshstead-node", "run", "--profile", "lan-bridge"]
