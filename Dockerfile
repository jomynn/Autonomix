# syntax=docker/dockerfile:1
# Autonomix: web UI + API in one image. See docs/11-DOCKER.md for what it can and cannot do.

FROM node:22-alpine AS web
WORKDIR /src/web
COPY web/package.json web/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY web/ ./
# vite writes to ../src/Autonomix.Api/wwwroot
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props ./
COPY src/ src/
COPY --from=web /src/src/Autonomix.Api/wwwroot src/Autonomix.Api/wwwroot
RUN dotnet publish src/Autonomix.Api/Autonomix.Api.csproj -c Release -o /out --nologo

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS run
# git is needed for the developer workflow (worktrees). There is deliberately no Docker CLI and no Docker socket in this image.
RUN apt-get update && apt-get install -y --no-install-recommends git ca-certificates \
    && rm -rf /var/lib/apt/lists/* \
    && useradd --uid 10001 --create-home --shell /usr/sbin/nologin autonomix \
    && mkdir /data && chown 10001:10001 /data
WORKDIR /app
COPY --from=build /out ./
USER 10001
ENV Urls=http://0.0.0.0:5199 \
    Autonomix__DataDir=/data \
    Autonomix__ContainerListen=true \
    ASPNETCORE_ENVIRONMENT=Production
VOLUME /data
EXPOSE 5199
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s CMD ["dotnet", "Autonomix.Api.dll", "--healthcheck"]
ENTRYPOINT ["dotnet", "Autonomix.Api.dll"]
