# Dedicated server image for a Unity Linux server build.
# Build context: this folder, with the Unity Linux server build placed in ./build (see README). Settings come from server-config.json.
FROM debian:12-slim

RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates libstdc++6 \
    && rm -rf /var/lib/apt/lists/*

RUN groupadd --system game \
    && useradd --system --gid game --home-dir /srv/game --create-home game \
    && mkdir -p /srv/game/logs \
    && chown game:game /srv/game/logs

WORKDIR /srv/game
COPY --chown=game:game build/ /srv/game/
COPY --chown=game:game server-config.json /srv/game/server-config.json
RUN chmod +x /srv/game/Server.x86_64

# The UDP port comes from the environment. No secrets are baked into the image. SDL_VIDEODRIVER=dummy lets a normal Linux player (built without the Dedicated Server module) start in a container without a display.
ENV GAME_PORT=7777 \
    SERVER_CONFIG=/srv/game/server-config.json \
    HEALTH_FILE=/tmp/server-healthy \
    SDL_VIDEODRIVER=dummy
EXPOSE 7777/udp

USER game

# The server refreshes HEALTH_FILE every few seconds while its tick loop runs.
HEALTHCHECK --interval=15s --timeout=3s --start-period=20s --retries=3 \
  CMD test -f "$HEALTH_FILE" && test $(( $(date +%s) - $(stat -c %Y "$HEALTH_FILE") )) -lt 30 || exit 1

ENTRYPOINT ["/srv/game/Server.x86_64", "-batchmode", "-nographics", "-curitor-dedicated", "-logFile", "/srv/game/logs/server.log"]
