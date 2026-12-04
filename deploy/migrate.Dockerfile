# syntax=docker/dockerfile:1
# The migrator (D171): brings a database up to date with db/migrations, then exits. Run it
# before the hosts start, with a connection as the role that owns the schema
# (docs/technical/operations.md).
FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
WORKDIR /src

COPY global.json Directory.Build.props Directory.Packages.props NuGet.config .editorconfig .globalconfig ./
COPY src/BrightTime.Migrate/ src/BrightTime.Migrate/
COPY db/migrations/ db/migrations/
RUN dotnet restore src/BrightTime.Migrate/BrightTime.Migrate.csproj

# The project copies db/migrations to migrations/ beside the program.
RUN dotnet publish src/BrightTime.Migrate/BrightTime.Migrate.csproj \
    --no-restore -c Release -o /app

# Npgsql and logging only, so the plain runtime is enough.
FROM mcr.microsoft.com/dotnet/runtime:10.0-noble AS runtime
WORKDIR /app

# Non-root. A one-shot job.
RUN useradd --uid 64198 --create-home --shell /usr/sbin/nologin brighttime
USER 64198

COPY --from=build --chown=64198:64198 /app .

ENTRYPOINT ["dotnet", "BrightTime.Migrate.dll"]
