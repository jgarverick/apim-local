# The build stage runs on the builder's native platform and cross-compiles for
# TARGETARCH, so multi-architecture builds don't run the SDK under emulation.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
# The build context has no git history, so MinVer can't read tags here: the
# release workflow passes the version, and local builds get 0.0.0-local.
ARG VERSION=0.0.0-local
WORKDIR /src
COPY Directory.Build.props ./
COPY src/ApimLocal.Gateway/ApimLocal.Gateway.csproj src/ApimLocal.Gateway/
RUN dotnet restore src/ApimLocal.Gateway/ApimLocal.Gateway.csproj -a $TARGETARCH
COPY src/ src/
RUN dotnet publish src/ApimLocal.Gateway/ApimLocal.Gateway.csproj -c Release -a $TARGETARCH --no-restore -p:MinVerVersionOverride=$VERSION -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
LABEL org.opencontainers.image.source=https://github.com/jgarverick/apim-local \
      org.opencontainers.image.description="A local Azure API Management gateway that runs APIOps policies"
WORKDIR /app
COPY --from=build /app .
# Urls, not only ASPNETCORE_URLS: appsettings.json sets Urls to localhost, and plain environment variables
# load after it, so this makes the gateway listen on all interfaces where the published port reaches it.
ENV ASPNETCORE_URLS=http://+:8080 \
    Urls=http://+:8080 \
    Gateway__ConfigPath=/config \
    Gateway__PollIntervalSeconds=2 \
    Gateway__GeneratedPath=/tmp/apim-local/generated
EXPOSE 8080
VOLUME /config
ENTRYPOINT ["dotnet", "ApimLocal.Gateway.dll"]
