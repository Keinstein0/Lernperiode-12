# UniSKv2 node wrapper: a Native AOT single binary, in two flavours.
#   /unisk-wrapper       glibc (Debian, Ubuntu, distroless, chiseled, ... bases)
#   /unisk-wrapper-musl  musl  (Alpine bases)
# node_builder/unisk-wrap.sh copies the right one into a wrapped image. Built for the
# platform it runs on (amd64 or arm64); the release builds each natively and merges them.

# ── glibc build ──────────────────────────────────────────────────────────────
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build-glibc
ARG VERSION=0.0.0-dev
RUN apt-get update && apt-get install -y --no-install-recommends clang zlib1g-dev \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /src
COPY src/NodeWrapper/NodeWrapper.csproj src/NodeWrapper/
RUN RID="linux-$(uname -m | sed 's/x86_64/x64/;s/aarch64/arm64/')" \
    && dotnet restore src/NodeWrapper/NodeWrapper.csproj -r "$RID" -p:PublishAot=true
COPY src/NodeWrapper/ src/NodeWrapper/
RUN RID="linux-$(uname -m | sed 's/x86_64/x64/;s/aarch64/arm64/')" \
    && dotnet publish src/NodeWrapper/NodeWrapper.csproj -c Release -r "$RID" -p:PublishAot=true \
       -p:Version="$VERSION" --no-restore -o /out \
    && rm -f /out/*.dbg \
    && mv /out/NodeWrapper /out/unisk-wrapper

# ── musl build (Alpine) ─────────────────────────────────────────────────────
FROM mcr.microsoft.com/dotnet/sdk:11.0-alpine AS build-musl
ARG VERSION=0.0.0-dev
RUN apk add --no-cache clang build-base zlib-dev
WORKDIR /src
COPY src/NodeWrapper/NodeWrapper.csproj src/NodeWrapper/
RUN RID="linux-musl-$(uname -m | sed 's/x86_64/x64/;s/aarch64/arm64/')" \
    && dotnet restore src/NodeWrapper/NodeWrapper.csproj -r "$RID" -p:PublishAot=true
COPY src/NodeWrapper/ src/NodeWrapper/
RUN RID="linux-musl-$(uname -m | sed 's/x86_64/x64/;s/aarch64/arm64/')" \
    && dotnet publish src/NodeWrapper/NodeWrapper.csproj -c Release -r "$RID" -p:PublishAot=true \
       -p:Version="$VERSION" --no-restore -o /out \
    && rm -f /out/*.dbg \
    && mv /out/NodeWrapper /out/unisk-wrapper-musl

# ── Runtime: tiny image usable standalone OR as COPY --from=... ─────────────
FROM mcr.microsoft.com/dotnet/runtime-deps:8.0-noble-chiseled
ARG VERSION=0.0.0-dev
LABEL org.opencontainers.image.title="unisk-wrapper" \
      org.opencontainers.image.description="Turns a native A2A agent image into a UniSKv2 node" \
      org.opencontainers.image.source="https://github.com/Keinstein0/Lernperiode-12" \
      org.opencontainers.image.version="${VERSION}"
COPY --from=build-glibc /out/unisk-wrapper /unisk-wrapper
COPY --from=build-musl /out/unisk-wrapper-musl /unisk-wrapper-musl
ENV LISTEN_PORT=9000
EXPOSE 9000
ENTRYPOINT ["/unisk-wrapper"]
