# Builds newrouter/ exactly like newrouter/Dockerfile, but from the repo root.
#
# Why this file exists: newrouter/.dockerignore excludes "data/" (meant for the
# SQLite files), which also drops the source folder newrouter/data/RouterDb.cs,
# so newrouter/Dockerfile can't build. Delete this file once that's fixed
# (e.g. ignore "data/*.db*" instead of "data/") and point compose back at
# ./newrouter.
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

COPY newrouter/newrouter.csproj .
RUN dotnet restore

COPY newrouter/ .
RUN dotnet publish -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app
EXPOSE 8080

# The aspnet image's non-root user (uid 1654) owns /data, where the database and the
# signing key live; the router itself runs as that user, not as root.
RUN mkdir -p /data && chown app:app /data

ENV ASPNETCORE_URLS=http://+:8080
ENV Database__Path=/data/router.db

COPY --from=build /app/publish .
USER app
ENTRYPOINT ["dotnet", "newrouter.dll"]
