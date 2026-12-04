# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
WORKDIR /src

COPY global.json Directory.Build.props Directory.Packages.props NuGet.config .editorconfig .globalconfig ./
COPY src/ src/
COPY tests/Directory.Build.props tests/
RUN dotnet restore src/BrightTime.Provision/BrightTime.Provision.csproj

RUN dotnet publish src/BrightTime.Provision/BrightTime.Provision.csproj \
    --no-restore -c Release -o /app

# The modules reference the ASP.NET Core shared framework, so this needs the aspnet runtime.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble AS runtime
WORKDIR /app

# Non-root. An operator's tool (D172): check, create, activate or invite, then exit.
RUN useradd --uid 64198 --create-home --shell /usr/sbin/nologin brighttime
USER 64198

COPY --from=build --chown=64198:64198 /app .

ENTRYPOINT ["dotnet", "BrightTime.Provision.dll"]
