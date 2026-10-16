#!/bin/sh
set -eu
worker_state_dir="${WORKER_DATA_DIR:-/data}"
if [ ! -d "$worker_state_dir" ] || [ ! -w "$worker_state_dir" ]; then
    echo "Worker state storage must exist and be writable by container UID 1000." >&2
    exit 1
fi
# The local state volume also holds the OS lock. A second worker using the same
# state volume exits instead of running another scheduler or writing backups.
exec flock --no-fork --exclusive --nonblock "$worker_state_dir/.worker.lock" node /app/worker/server.mjs
