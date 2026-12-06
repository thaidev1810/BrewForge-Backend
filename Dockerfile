# RF-05 (Review 2): the BrewForge API as a container, for staging (docker-compose.staging.yml).
# The schema scripts of db/migrations are embedded in the build and applied on start-up.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props BrewForge.slnx ./
COPY db/ db/
COPY docs/reference/ docs/reference/
COPY src/ src/
RUN dotnet publish src/BrewForge.Api/BrewForge.Api.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
# Npgsql loads GSSAPI at start-up; without the library it logs an error (Kerberos itself is not used).
RUN apt-get update && apt-get install -y --no-install-recommends libgssapi-krb5-2 && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
# Uploaded practical videos and lesson media are kept on a volume (see the compose file).
RUN mkdir -p /data/practical-videos /data/lesson-media && chown -R app:app /data
USER app
ENV ASPNETCORE_URLS=http://+:8080 \
    Storage__PracticalVideoRoot=/data/practical-videos \
    Storage__LessonMediaRoot=/data/lesson-media
EXPOSE 8080
ENTRYPOINT ["dotnet", "BrewForge.Api.dll"]
