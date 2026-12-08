FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY global.json ./
COPY src/Sociallis.Totem.Api/Sociallis.Totem.Api.csproj src/Sociallis.Totem.Api/packages.lock.json ./src/Sociallis.Totem.Api/
RUN dotnet restore src/Sociallis.Totem.Api/Sociallis.Totem.Api.csproj --locked-mode
COPY src/Sociallis.Totem.Api/ ./src/Sociallis.Totem.Api/
RUN dotnet publish src/Sociallis.Totem.Api/Sociallis.Totem.Api.csproj --configuration Release \
    --no-restore -p:UseAppHost=false --output /published

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
RUN mkdir /data && chown "$APP_UID" /data
ENV ASPNETCORE_HTTP_PORTS=8080 \
    Database__Path=/data/totem.db
EXPOSE 8080
COPY --from=build /published/ ./
USER $APP_UID
ENTRYPOINT ["dotnet", "Sociallis.Totem.Api.dll"]
