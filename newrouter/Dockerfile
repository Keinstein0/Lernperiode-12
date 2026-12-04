FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

COPY newrouter.csproj .
RUN dotnet restore

COPY . .
RUN dotnet publish -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app
EXPOSE 8080

RUN mkdir -p /data

ENV ASPNETCORE_URLS=http://+:8080
ENV Database__Path=/data/router.db

COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "newrouter.dll"]
