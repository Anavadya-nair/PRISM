# PRISM API. Build context: repository root (the project links the shared files in data/reference).
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY data/reference data/reference
COPY backend backend
RUN dotnet publish backend/src/Prism.Api/Prism.Api.csproj -c Release -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out .
RUN mkdir -p /app/storage && chown -R app /app
USER app
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "Prism.Api.dll"]
