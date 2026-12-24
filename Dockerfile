# Build stage
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY src/PatentLens.Api/PatentLens.Api.csproj src/PatentLens.Api/
RUN dotnet restore src/PatentLens.Api/PatentLens.Api.csproj
COPY src/ src/
RUN dotnet publish src/PatentLens.Api/PatentLens.Api.csproj -c Release -o /app --no-restore

# Runtime stage: ASP.NET runtime only, non-root user (APP_UID is defined by the .NET 8 images)
FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "PatentLens.Api.dll"]
CMD ["serve"]
