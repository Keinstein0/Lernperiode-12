# ── Build: Native AOT single binary (clang + zlib required next to .NET SDK) ──
ARG RID=linux-x64
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
ARG RID
RUN apt-get update && apt-get install -y --no-install-recommends clang zlib1g-dev \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /src
COPY src/NodeWrapper/NodeWrapper.csproj src/NodeWrapper/
RUN dotnet restore src/NodeWrapper/NodeWrapper.csproj -r ${RID} -p:PublishAot=true
COPY src/NodeWrapper/ src/NodeWrapper/
RUN dotnet publish src/NodeWrapper/NodeWrapper.csproj -c Release -r ${RID} -p:PublishAot=true --no-restore -o /out \
    && rm -f /out/*.dbg \
    && mv /out/NodeWrapper /out/unisk-wrapper

# ── Runtime: tiny image usable standalone OR as COPY --from=... /unisk-wrapper ─
FROM mcr.microsoft.com/dotnet/runtime-deps:8.0-noble-chiseled
COPY --from=build /out/unisk-wrapper /unisk-wrapper
ENV LISTEN_PORT=9000
EXPOSE 9000
ENTRYPOINT ["/unisk-wrapper"]
