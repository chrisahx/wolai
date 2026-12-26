FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/Wolai.Web/Wolai.Web.csproj src/Wolai.Web/
COPY src/Wolai.ServiceDefaults/Wolai.ServiceDefaults.csproj src/Wolai.ServiceDefaults/
RUN dotnet restore src/Wolai.Web/Wolai.Web.csproj
COPY src/ src/
RUN dotnet publish src/Wolai.Web/Wolai.Web.csproj -c Release --no-restore -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
RUN mkdir /app/.keys && chown "$APP_UID" /app/.keys
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "Wolai.Web.dll"]
