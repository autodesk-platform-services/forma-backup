# Forma Backup web application

[Documentation index](README.md) · [Project overview](../README.md)

This is the live-data counterpart to the synthetic demo: an Autodesk sign-in, hub/project browser, current-file backup workspace, and schedule-management interface. No demo projects, placeholder downloads, client secrets, or preset account credentials are bundled. It can run independently of the .NET application.

## Choose where backups execute

| Mode | Execution and storage | Browser can close? |
| --- | --- | --- |
| Browser folder backup | This tab streams files from Autodesk to a user-selected local folder | No |
| Browser ZIP snapshot | This tab assembles and downloads a ZIP; maximum 64 MiB of source files | No |
| Scheduled worker backup | A persistent Node.js Docker worker saves to its server/VM/NAS backup mount | Yes |

The same APS adapter and incremental backup engine power folder backups and the worker. Browser runs do not upload backup bytes to Vercel. The optional same-origin metadata relay forwards only allowlisted read requests; it never proxies file payloads. Scheduled backups use the worker's separate service integration, not a saved browser session.

## Prerequisites

- Node.js 22 or newer for development/building; no npm dependencies are required.
- An APS **Single-Page Application** registration supporting Authorization Code + PKCE, with your exact callback URL registered.
- Autodesk user access to the intended Forma/ACC/BIM 360 hub/projects, and the integration provisioned as required by the hub administrator.
- HTTPS in production. Local development uses `http://localhost:4174/`.
- For unattended jobs: the separate [Docker worker](docker-worker.md), a backup storage mount, and an HTTPS worker endpoint reachable by the web browser.

A server-to-server application's secret must **not** be used in this web app. Create a separate public SPA registration for human sign-in. Existing .NET credentials remain separate.

## Deploy on Vercel

1. Import this GitHub repository into a Vercel project.
2. Set **Root Directory** to `web`. The included configuration uses `npm run build` and output directory `dist`; there is no package installation beyond the dependency-free package metadata.
3. Choose the final production domain, then register its exact callback URL in the APS SPA application. Use a fixed URL such as `https://forma-backup.example.com/`; preview deployment URLs are not automatically registered callbacks.
4. Set the public build variables below, then deploy/redeploy.
5. Visit the site, sign in with Autodesk, select a hub and projects, and scan. The app displays API access failures rather than substituting synthetic data.

| Vercel variable | Required | Value |
| --- | --- | --- |
| `APS_CLIENT_ID` | Yes | Public client ID of the **SPA** application |
| `APS_CALLBACK_URL` | Recommended | Exact registered callback URL; defaults to the current origin plus `/` |
| `BACKUP_WORKER_URL` | For schedules | HTTPS origin of your Docker worker, for example `https://backup-worker.example.com` |

Do not add `APS_CLIENT_SECRET`, SSA keys, or service credentials to this project's environment. All three listed values are intentionally public and compiled into `dist/config.mjs`. Changing a value requires a new build. Without `APS_CLIENT_ID`, the site shows deployment instructions and disables sign-in.

The build generates a restrictive Content Security Policy including the configured worker origin. The Vercel API function at `/api/aps` is an optional read-only metadata relay: if direct APS metadata requests encounter a browser CORS restriction, choose **Same-origin relay** in the workspace. File downloads still require Autodesk's signed storage endpoint to allow browser access; the relay does not bypass storage CORS restrictions. Do not use `no-cors` or disable browser security.

## Run locally

From the repository’s `web` directory:

```bash
cp .env.example .env.local
# Edit .env.local with the public SPA client ID and registered localhost callback.
npm run dev
```

Open `http://localhost:4174/`. Do not open `index.html` using `file://`; module configuration, OAuth callbacks, the relay, and secure browser directory access need an HTTP(S) deployment. The development server listens only on loopback.

```bash
npm test
npm run build
```

Tests use fixtures and isolated storage; production code does not expose a mock-data switch. Tests do not prove that your Autodesk integration has been provisioned correctly. Complete a small real-project backup and inspect the downloaded files before scheduling production runs.

## Browser backups

1. Sign in and select a hub. Select all accessible projects or filter to specific project IDs using the checklist.
2. Select **Local folder** (supported browsers only) or **ZIP snapshot**, then scan the selected projects.
3. Review scan errors and source folders/files. Missing storage objects, unknown file sizes, and inaccessible folders mark the scan incomplete; they are not silently represented by empty placeholder files.
4. For a folder backup, choose an empty, dedicated directory. Its ownership marker binds it to the hub, Autodesk user, and SPA application. Existing CLI backup folders are not adopted.
5. Choose sync or versioned mode. Sync retains obsolete files by default; explicitly enable cleanup if desired. Versioned mode keeps all snapshots by default; an explicit retention count enables rotation after a complete run. Confirm deletion-capable settings before starting.
6. Keep the tab, device, and destination available until completion. A browser run is not an unattended service. Closing the page, sleep, revoked folder permission, or connectivity failure can interrupt it.

Each folder run writes `FormaBackupWebManifest.json`. Incomplete write checkpoints allow interrupted syncs to retry uncertain files. Unchanged-file reuse compares item/version/timestamp/size metadata and local length, not a content hash. Force a full download when a fresh source copy is needed. Unselected/failed projects and untracked local files are not pruned. A sync mirror is not a substitute for independent, immutable retention.

The File System Access directory picker is not supported by every browser; ZIP is the bounded fallback. ZIP mode does not synchronize local files or rotate prior ZIP downloads. Its 64 MiB limit bounds source payload memory and is not suitable for large portfolios. Use the worker for those backups.

Browser tokens remain in memory; only short-lived PKCE transaction state is placed in session storage. Reloading requires a fresh sign-in. Browser run history and activity logs are session-local unless downloaded. Worker history is stored on its persistent state volume. Signing out clears this application's in-memory session; it does not sign out of Autodesk globally.

## Unattended schedules

Deploy the [Docker worker](docker-worker.md), authorize its service integration, and configure its fixed hub, optional project allowlist, allowed UI origin, and human operator user IDs. Then set `BACKUP_WORKER_URL` here and redeploy.

After Autodesk sign-in, open **Unattended schedules**, connect to the worker, select its hub/projects in the workspace, and create a daily or weekly job with an IANA time zone. You can run a job immediately or pause/enable future occurrences. The worker serializes jobs and persists its queue/history. Backup destinations are determined on the worker; API callers cannot choose host filesystem paths.

The website can be public, but operating the worker requires both an Autodesk token verified by Autodesk and an explicitly allowed Autodesk user ID. Browser access and service-account access can differ; the worker fails a job if a requested project is unavailable to its integration.

## Scope and limitations

- Downloads current file versions and folder hierarchy exposed by APS Data Management. Not historical versions, Issues, RFIs, account settings, or a complete export of every Forma product record.
- Partial scans/runs remain incomplete. Review errors and validate recoverability; do not interpret a displayed folder tree as proof of a complete backup.
- Dedicated browser manifests are not compatible with the .NET CLI manifest. Do not point different tools/workers at the same destination.
- Browser local-folder access and signed-download CORS vary by browser/storage endpoint. The Docker worker avoids browser-specific filesystem/CORS constraints.
- The current engine transfers files sequentially. It does not currently expose the .NET CLI's parallelism, SMTP summaries, dry-run placeholders, or every CLI option.
- Restoring files is a manual operation; there is no restore-to-Autodesk workflow or historical-version reconstruction.
- Store backup volumes, manifests, scheduler state, and downloaded logs as sensitive project data. Protect the worker with TLS, host permissions, updates, monitoring, and independent storage snapshots.

## References

- [APS application types](https://aps.autodesk.com/blog/new-application-types)
- [APS PKCE authorization tutorial](https://aps.autodesk.com/en/docs/oauth/v2/tutorials/get-3-legged-token-pkce/get-3-legged-token-pkce/)
- [Autodesk hub custom integrations](https://help.autodesk.com/cloudhelp/ENG/Docs-Admin/files/hub-administration/Custom_Integrations.html)
- [APS Secure Service Accounts](https://aps.autodesk.com/blog/update-secure-service-accounts-ssa-goes-ga)
- [Browser directory-picker support and security requirements](https://developer.mozilla.org/en-US/docs/Web/API/Window/showDirectoryPicker)

## License

MIT; see the unchanged repository [LICENSE](../LICENSE).
