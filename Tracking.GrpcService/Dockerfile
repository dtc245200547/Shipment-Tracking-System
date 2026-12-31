FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY Tracking.GrpcService/Tracking.GrpcService.csproj Tracking.GrpcService/
RUN dotnet restore Tracking.GrpcService/Tracking.GrpcService.csproj

COPY Tracking.GrpcService/ Tracking.GrpcService/
RUN dotnet publish Tracking.GrpcService/Tracking.GrpcService.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*

COPY --from=build /app/publish .

ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

HEALTHCHECK --interval=10s --timeout=5s --start-period=10s --retries=3 \
    CMD curl --http2-prior-knowledge -fsS http://localhost:8080/health || exit 1

ENTRYPOINT ["dotnet", "Tracking.GrpcService.dll"]
