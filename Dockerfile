FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS base
WORKDIR /app
EXPOSE 80
EXPOSE 443

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY ["FadingFlame/FadingFlame.csproj", "FadingFlame/"]
RUN dotnet restore "FadingFlame/FadingFlame.csproj"
COPY . .
WORKDIR "/src/FadingFlame"
RUN dotnet build "FadingFlame.csproj" -c Release -o /app/build

FROM build AS publish
RUN dotnet publish "FadingFlame.csproj" -c Release -o /app/publish

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
# mount point for the persistent Data Protection keys volume, owned by the app user
USER root
RUN mkdir -p /app/dataprotection-keys && chown -R $APP_UID /app/dataprotection-keys
USER $APP_UID
ENTRYPOINT ["dotnet", "FadingFlame.dll"]
