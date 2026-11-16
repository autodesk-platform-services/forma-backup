# Forma Backup worker

[Documentation index](README.md) · [Project overview](../README.md)

The worker runs unattended backups on a Docker host, VM, or NAS with Docker support. It uses Node.js and the same live APS enumeration, streaming download, incremental comparison, manifest, and retention engine as the browser application. It does not require .NET or an open browser. The browser controls jobs; backup bytes go directly from Autodesk object storage to the worker's mounted backup directory.

The Vercel front end and this persistent worker are separate deployments. Vercel stores neither the worker's APS secret nor backup files. Expose the worker behind an HTTPS reverse proxy, and set the front end's `BACKUP_WORKER_URL` to that HTTPS origin.

## Set up the service integration

1. Create a separate APS server application and authorize it for the intended Autodesk hub/projects. Keep its client secret on the worker host.
2. Prefer Secure Service Account authentication (`APS_AUTH_MODE=ssa`). Register an RSA public key with the SSA integration, retain the corresponding private PEM key, and supply the SSA ID and registered key ID below. Grant the integration the project access needed for backups.
3. If the hub still supports a legacy two-legged custom integration, explicitly choose `APS_AUTH_MODE=client-credentials`. No automatic fallback occurs when SSA authentication fails.
4. Identify the Autodesk **user IDs** of human administrators permitted to operate this worker. Put only those IDs in `WORKER_ALLOWED_USER_IDS`; email addresses are not substituted for user IDs. Browser sign-in must request `user-profile:read` so the worker can verify the caller against Autodesk's user-profile endpoint.

The worker's own token requests use `data:read`. It caches access tokens only in memory. Caller tokens are verified against Autodesk and a SHA-256 token-keyed profile result may be cached in memory for 60 seconds. Caller tokens and signed file URLs are never written to job state or backup manifests.

## Deploy with Docker Compose

Run these commands from this repository's `worker` directory. Copy `.env.example` to `.env`, then edit the placeholders before starting Docker:

```bash
cp .env.example .env
mkdir -p secrets
# Place your SSA private key at secrets/ssa-private-key.pem.
chmod 700 secrets
chmod 600 secrets/ssa-private-key.pem
docker compose --env-file .env -f compose.yml up -d --build
docker compose --env-file .env -f compose.yml logs -f
```

Prepare `BACKUP_HOST_PATH` on the Docker host first. The container runs as UID/GID 1000 (`node`). That account must be able to create, write, rename, and delete backup files in the mounted directory and read the private key. Set ownership and mount permissions for your host/NAS; do not make the backup directory writable by unrelated local users. A named local Docker volume holds `/data` and initializes from the image's node-owned directory. `/data` contains the scheduler state and must remain local to this one worker; the backup mount may reside on the NAS.

For legacy `client-credentials` authentication, omit the three `SSA_*` settings, leave the `secrets` directory empty, and set `APS_AUTH_MODE=client-credentials` explicitly.

The container exposes port 8080 only on host loopback. Configure an existing HTTPS proxy to forward your worker hostname to it. For example, a host Caddy configuration can contain:

```caddyfile
backup-worker.example.com {
    reverse_proxy 127.0.0.1:8080
}
```

Allow the exact production UI origin in `WORKER_ALLOWED_ORIGINS` and set the UI's `BACKUP_WORKER_URL` to `https://backup-worker.example.com`. A different Vercel preview hostname must be explicitly added if you want that preview to control this worker. The control API uses bearer tokens and no cookies. `/health` reveals only `{"status":"ok"}` and requires no token.

The Docker entrypoint acquires an exclusive `flock` on `/data/.worker.lock`. Run one replica per state volume and backup location. Do not start a second independently configured worker against the same backup paths. Back up the `/data` volume separately so job definitions, occurrence keys, and run history survive host replacement. Do not restore two active copies of that state.

## Configuration

| Setting | Purpose |
| --- | --- |
| `APS_AUTH_MODE` | `ssa` (default), or explicitly `client-credentials` |
| `APS_CLIENT_ID`, `APS_CLIENT_SECRET` | Server application credentials; never front-end variables |
| `SSA_SERVICE_ACCOUNT_ID`, `SSA_KEY_ID`, `SSA_PRIVATE_KEY_FILE` | Required when using SSA; RSA private PEM file available only to worker |
| `WORKER_HUB_ID` | One fixed Data Management hub ID |
| `WORKER_ALLOWED_USER_IDS` | Required comma-separated Autodesk operator user IDs |
| `WORKER_ALLOWED_ORIGINS` | Required exact HTTPS UI origins; local HTTP is allowed only for localhost/loopback |
| `WORKER_PROJECT_IDS` | Optional project allowlist; empty permits trusted operators to select accessible projects in the configured hub |
| `WORKER_STORAGE_LABEL` | Human-readable storage label shown in the UI |
| `WORKER_DATA_DIR` | Scheduler state directory; Compose fixes this at `/data` |
| `BACKUP_ROOT` | Backup directory; Compose fixes this at `/backups` |
| `BACKUP_HOST_PATH` | Compose-only absolute host backup mount path |
| `WORKER_SECRETS_HOST_PATH` | Compose-only host secrets directory, mounted read-only at `/run/secrets` |
| `HOST`, `PORT` | Node listen settings; defaults `0.0.0.0:8080` |

## Jobs and retention

Jobs select explicit projects by default. An operator must explicitly choose `allProjects: true` to include every accessible project inside the configured hub and project allowlist. A missing requested project causes the run to fail before destination writes. Scans that fail partway remain incomplete; failed project data is preserved and cleanup is suppressed for that project.

Jobs use daily or weekly schedules in an IANA time zone. Scheduling checks every 30 seconds. Each intended local occurrence has a persisted key, so repeated checks, a repeated daylight-saving hour, and restarts do not enqueue the same occurrence twice. A nonexistent spring clock time advances to the first existing local minute that day. After downtime, only the most recent occurrence within 24 hours is eligible for catch-up. An occurrence before job creation is not run.

All jobs run serially. A manual run of a queued/running job returns 409. Jobs already running at restart are marked `interrupted`, and queued work resumes. SIGTERM/SIGINT requests cancellation of the active scan/download so the engine can checkpoint safely before exit; the Docker grace period is 30 seconds. An interrupted run is not treated as a complete snapshot; the operator can run it again. Disabling a job stops future scheduled enqueueing; it does not cancel queued or running work. A failed state-write before claiming a queued run restores it to the queue, allowing the next scheduler check to retry after storage recovers.

Sync cleanup and version retention are opt-in job settings. `removeObsolete` defaults to false. `retention: null` keeps all versioned snapshots. If a positive retention count is chosen, the worker deletes only matching complete versions after another successful run and preserves a version containing untracked local files. Separate job IDs have separate destination roots under `/backups/<hub-hash>/<job-id>/`; file paths cannot be supplied by API clients. Each root is bound to the service application and configured hub identity.

Files are streamed into a same-directory temporary file and atomically renamed after their byte count matches APS metadata. A failed write aborts the temporary file and preserves the previous file. The adapter rejects symlinks and checks ancestor/target identities, but Node does not expose directory-relative `openat` operations: protect backup mounts from concurrent edits by untrusted local users. On NAS filesystems, confirm that rename and fsync semantics meet your storage requirements. A sync mirror remains one part of a wider retention strategy.

## Control API

Send `Origin: https://your-ui.example` and `Authorization: Bearer <signed-in-user-APS-token>` for every `/api/worker/*` call. JSON writes require `Content-Type: application/json` and are limited to 64 KB.

| Method | Endpoint | Result |
| --- | --- | --- |
| GET | `/health` | Minimal unauthenticated health |
| GET | `/api/worker/status` | Fixed hub, storage label, auth mode, running status and allowed project IDs |
| GET | `/api/worker/jobs` | Stored job definitions |
| POST | `/api/worker/jobs` | Create a job; `{job}` |
| PATCH | `/api/worker/jobs/:id` | Update `name`, `enabled`, or `schedule`; `{job}` |
| POST | `/api/worker/jobs/:id/run` | Queue manual run using JSON `{}`; `{run}` |
| GET | `/api/worker/runs` | Most recent 100 run records and current progress |

Example job:

```json
{
  "name": "Nightly project files",
  "hubId": "b.YOUR_HUB_UUID",
  "projectIds": ["b.YOUR_PROJECT_UUID"],
  "allProjects": false,
  "mode": "versioned",
  "retention": null,
  "forceFull": false,
  "removeObsolete": false,
  "schedule": { "cadence": "daily", "time": "02:00", "timeZone": "America/New_York" }
}
```

## Local verification

The worker uses only Node.js built-ins. From the repository root:

```bash
node --test worker/test/*.test.mjs
```

Tests use isolated temporary storage, fake APS responses, and generated test-only RSA keys. They do not connect to Autodesk or use real credentials. To run without Docker, set the environment variables, use absolute real directories with no symlink ancestors, and start one `node worker/server.mjs` process under your service manager. The provided Docker entrypoint supplies the cross-process lock; direct Node deployment must provide an equivalent exclusive lock and restart policy.
