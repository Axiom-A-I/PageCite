# PageCite web host: REST API, SSE streaming, MCP endpoint and playground.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/PageCite.Web -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://+:8080 \
    PageCite__ConnectionStrings__Sqlite="Data Source=/data/pagecite.db"
# The app runs as a non-root user, which must be able to create the database here.
RUN mkdir -p /data && chown $APP_UID /data
VOLUME /data
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "PageCite.Web.dll"]
