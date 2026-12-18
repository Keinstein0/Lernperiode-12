FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

COPY newrouter.csproj .
RUN dotnet restore

COPY . .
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
