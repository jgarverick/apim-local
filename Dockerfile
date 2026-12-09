FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/ApimLocal.Gateway/ApimLocal.Gateway.csproj src/ApimLocal.Gateway/
RUN dotnet restore src/ApimLocal.Gateway/ApimLocal.Gateway.csproj
COPY src/ src/
RUN dotnet publish src/ApimLocal.Gateway/ApimLocal.Gateway.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://+:8080 \
    Gateway__ConfigPath=/config \
    Gateway__PollIntervalSeconds=2 \
    Gateway__GeneratedPath=/tmp/apim-local/generated
EXPOSE 8080
VOLUME /config
ENTRYPOINT ["dotnet", "ApimLocal.Gateway.dll"]
