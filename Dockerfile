# Build with the SDK, run on the smaller ASP.NET runtime image as a non-root user.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/Fulfillment.Api -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
LABEL org.opencontainers.image.source="https://github.com/RamMallela/fulfillment-api" \
      org.opencontainers.image.description="Fulfillment API: orders, stock and signed webhooks for warehouses, on PostgreSQL" \
      org.opencontainers.image.licenses="MIT"
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
HEALTHCHECK --interval=10s --timeout=3s --start-period=20s CMD ["dotnet", "Fulfillment.Api.dll", "--healthcheck"]
ENTRYPOINT ["dotnet", "Fulfillment.Api.dll"]
