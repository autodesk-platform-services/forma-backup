FROM node:24-bookworm-slim

RUN apt-get update \
    && apt-get install -y --no-install-recommends util-linux ca-certificates \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /app/worker /app/web/src /data /backups \
    && chown -R node:node /app /data /backups

WORKDIR /app
COPY --chown=node:node web/src/ ./web/src/
# Copy runtime files explicitly. Operator .env files and private-key mounts must
# never be baked into an image, even if they exist beside this Dockerfile.
COPY --chown=node:node worker/auth.mjs worker/service.mjs worker/server.mjs worker/fs-adapter.mjs worker/scheduler.mjs worker/entrypoint.sh ./worker/
USER node
ENV NODE_ENV=production PORT=8080 WORKER_DATA_DIR=/data BACKUP_ROOT=/backups
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=5s --start-period=10s CMD node -e "fetch('http://127.0.0.1:8080/health').then(r=>{if(!r.ok)process.exit(1)}).catch(()=>process.exit(1))"
ENTRYPOINT ["/bin/sh", "/app/worker/entrypoint.sh"]
