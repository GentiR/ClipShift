FROM denoland/deno:bin-2.9.8 AS deno
FROM node:24-bookworm-slim

RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates ffmpeg python3-venv \
    && rm -rf /var/lib/apt/lists/* \
    && python3 -m venv /opt/clipshift-tools \
    && /opt/clipshift-tools/bin/pip install --no-cache-dir 'yt-dlp[default]'
COPY --from=deno /deno /usr/local/bin/deno

WORKDIR /app
COPY --chown=node:node server/ server/
COPY --chown=node:node web/public/ web/public/
ENV HOST=0.0.0.0 PORT=4173 PATH="/opt/clipshift-tools/bin:${PATH}"
EXPOSE 4173
USER node
CMD ["node", "server/start.mjs"]
