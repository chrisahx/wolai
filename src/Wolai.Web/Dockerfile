FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# Restore must see the Razor files so the SDK includes Blazor framework web assets.
COPY src/ src/
RUN dotnet restore src/Wolai.Web/Wolai.Web.csproj
RUN dotnet publish src/Wolai.Web/Wolai.Web.csproj -c Release --no-restore -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
RUN mkdir /app/.keys && chown "$APP_UID" /app/.keys
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "Wolai.Web.dll"]
