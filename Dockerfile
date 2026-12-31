FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet run -c Release --project Cases/Catalog -- /catalog
RUN dotnet publish --configuration Release -p:UseAppHost=false -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out .
RUN mkdir /app/data /app/script-sets && chown app:app /app/data /app/script-sets
COPY --from=build --chown=app:app /catalog/ /app/script-sets/
ENV Scheduling__Container=true \
    Scheduling__Database=/app/data/demo.sqlite \
    ASPNETCORE_HTTP_PORTS=""
USER app
EXPOSE 5077
ENTRYPOINT ["dotnet", "DevFest.Scheduling.dll"]
