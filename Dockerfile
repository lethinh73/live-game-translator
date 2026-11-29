# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
# NOTE: do NOT split this into a csproj-only `dotnet restore` layer followed by
# `dotnet publish --no-restore`. Verified by hand: that classic Docker caching
# pattern silently drops the Blazor static web assets pipeline on this SDK
# version (the published wwwroot ends up missing _framework/blazor.web.js
# entirely, build still reports success, and every button on the page becomes
# a dead click because the SignalR circuit script never loads). A single
# `dotnet publish` with the full source already present restores correctly.
RUN dotnet publish -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .

# Persist settings.json across container restarts by mounting a volume here.
ENV SettingsDirectory=/data
VOLUME ["/data"]

ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

ENTRYPOINT ["dotnet", "PersonaLiveTranslator.dll"]
