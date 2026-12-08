# Alexander.ProxyServer as a container (IBM Code Engine, Azure Container Apps, anything that runs one).
# Build from the folder that holds BOTH Alexander.ProxyServer and Alexander.UI.Mobile (Alexander.GUI):
#   docker build -f Alexander.ProxyServer/Dockerfile -t alexander-relay .
# IBM Code Engine builds it for you from this folder: deploy\Deploy-Ibm.ps1.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Alexander.ProxyServer/ Alexander.ProxyServer/
COPY Alexander.UI.Mobile/web/ Alexander.UI.Mobile/web/
RUN dotnet publish Alexander.ProxyServer/Alexander.ProxyServer.csproj -c Release -o /out --nologo

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out .
ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_gcServer=0 \
    DOTNET_TieredPGO=0
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "Alexander.ProxyServer.dll"]
