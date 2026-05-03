FROM mcr.microsoft.com/dotnet/sdk:8.0-alpine AS build
WORKDIR /src
COPY src/IndexSync/*.csproj .
RUN dotnet restore
COPY src/IndexSync/ .
RUN dotnet publish -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0-alpine
WORKDIR /app
COPY --from=build /app .

# These directories will be mounted as volumes
VOLUME ["/app/config", "/app/queries", "/app/scripts", "/app/mappings", "/app/data"]

EXPOSE 8080

ENTRYPOINT ["dotnet", "IndexSync.dll"]
