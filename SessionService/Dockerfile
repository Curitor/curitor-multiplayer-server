# Session service and relay image.
# Build context: the repository root: docker build -f SessionService/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY SessionService/ SessionService/
COPY Protocol/ Protocol/
RUN dotnet publish "SessionService/SessionService.csproj" -c Release -o /out

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /out/ /app/
# Persistent data (device token hashes, save slots): mount a volume here. Owned by the non-root user so a fresh volume is writable.
RUN mkdir -p /app/data && chown app /app/data
ENV CURITOR_service__dataFolder=/app/data
VOLUME ["/app/data"]

# Settings come from /app/server-config.json (mounted) and CURITOR_ environment variables. No secrets in the image.
ENV CURITOR_CONFIG=/app/server-config.json \
    CURITOR_service__bindAddress=0.0.0.0
# 7800-7899/udp: game rooms hosted in the service (games section, default port range)
EXPOSE 8080/tcp 7778/udp 7800-7899/udp

# The image runs as the non-root user "app" that Microsoft ships in the base image.
USER app

HEALTHCHECK --interval=15s --timeout=3s --start-period=10s --retries=3 \
  CMD ["dotnet", "/app/Curitor.SessionService.dll", "--healthcheck"]

ENTRYPOINT ["dotnet", "/app/Curitor.SessionService.dll"]
