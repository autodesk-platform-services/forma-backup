# Forma Backup

![Platforms](https://img.shields.io/badge/platform-Windows%20%7C%20macOS%20%7C%20Linux-0078D4)
[![.NET 10 LTS](https://img.shields.io/badge/.NET-10%20LTS-512BD4)](https://dotnet.microsoft.com/download/dotnet/10.0)
![C#](https://img.shields.io/badge/language-C%23-239120)
![Level](https://img.shields.io/badge/level-intermediate-blue)
[![CI](https://github.com/autodesk-platform-services/forma-backup/actions/workflows/ci.yml/badge.svg)](https://github.com/autodesk-platform-services/forma-backup/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

Author / maintainer: [Matt Racher](https://github.com/rachermatt), Autodesk Platform Services.
Original open-source attribution is retained in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

Forma Backup is a .NET console application for one-off or scheduled backups of Autodesk Forma (formerly Autodesk
Construction Cloud), Forma Data Management (formerly Autodesk Docs), and BIM 360 project files through Autodesk
Platform Services (APS). By default, it backs up every project available to the configured server-to-server
application. It supports incremental synchronization, versioned backups, project filters, dry runs, retries, parallel
downloads, and email summaries.

The repository also includes a [live Autodesk-sign-in web application](web/README.md) and a
[Node.js Docker worker](worker/README.md). Deploy the front end on Vercel for browser backups and schedule controls;
run the worker on your own server, VM, or NAS for unattended backups to mounted storage. These components do not
require .NET. Their manifests and destinations are separate from the console application's backups.

![Forma Backup project thumbnail](thumbnail.png)

> **Backup scope:** Forma Backup downloads the current project file version and folder hierarchy exposed by the APS
> Data Management API. It does not export every non-file product record, such as Issues, RFIs, account settings, or
> historical file versions. Treat the backup directory, logs, and manifests as sensitive project data.

## Usage

### End-user quick start (Windows)

1. Obtain a published Windows build from your administrator or the [Releases page](https://github.com/autodesk-platform-services/forma-backup/releases) when available. Unzip it into a tools folder. Framework-dependent builds require the [.NET 10 console runtime](https://dotnet.microsoft.com/download/dotnet/10.0); self-contained builds do not require a separate runtime. See **Publish** below to create a build from source.
2. Complete [APS application creation and product provisioning](https://get-started.aps.autodesk.com/#create-app-credentials): select **Server-to-Server App**, enable the Data Management and construction APIs required by the integration, and authorize its client ID in the target hub's **Custom Integrations**. The console app uses two-legged `client_credentials` with the read-only **`data:read`** scope. **No callback URL or browser sign-in is required for the console app.** See the [APS two-legged token documentation](https://aps.autodesk.com/en/docs/oauth/v2/tutorials/get-2-legged-token/).
3. Open PowerShell in the extracted application folder. Copy [.env.example](.env.example) to `.env.local` and edit it with your own values:

   ```dotenv
   APS_CLIENT_ID=your-server-application-client-id
   APS_CLIENT_SECRET="your-server-application-client-secret"
   FORMA_HUB_ID=b.00000000-0000-0000-0000-000000000000
   ```

   Use your construction hub/account GUID, **not** the APS Developer Hub ID. Keep `.env.local` private, restrict its filesystem access, and never commit it or attach it to an issue.
4. Check access without creating backup folders, a lock file, placeholders, or a manifest:

   ```powershell
   .\FormaBackup.exe --backupdirectory 'D:\FormaBackups\AccessCheck' --enumerate-only --projectstobackup 'Your Project'
   ```

   Progress is written to the console; enumeration-only also disables file logging. Unlike `--enumerate-only`, the existing `--dryrun` option intentionally creates a placeholder tree.
5. Back up one project to a new, dedicated destination and inspect the files before expanding the job:

   ```powershell
   .\FormaBackup.exe --backupdirectory 'D:\FormaBackups\Daily' --backupstorotate 5 --projectstobackup 'Your Project'
   ```

   Omit `--projectstobackup` to include all accessible projects. Keep an independent retained copy before enabling sync mode, which removes obsolete tracked destination files.

### Web application and unattended Docker worker

See [web setup and Vercel deployment](web/README.md) for public SPA/PKCE sign-in, live hub/project discovery, local-folder
backups, and small ZIP snapshots. See [worker setup](worker/README.md) for server-side APS credentials, operator access
controls, persistent daily/weekly schedules, and local/NAS storage. The browser can close while a worker job runs;
browser-only backups require the tab to remain open. The console instructions below remain available unchanged.

### Backup modes

#### In-place sync mode (default)

Use `--backupstorotate 1` to maintain one continuously synchronized directory.

- Downloads new and modified files.
- Verifies unchanged local files against APS metadata and file size.
- Removes manifest-tracked files that no longer exist in a successfully enumerated source project.
- Cleans only manifest-tracked empty directories that no longer exist in the source project.
- Stores `BackupManifest.json` for the next incremental run.
- Binds the manifest to the configured account and Data Management hub.
- Preserves unselected or failed projects during partial syncs.
- Refuses overlapping runs against the same backup root.
- Safely handles file/folder type changes and retains unresolved conflicts for review.

Because this mode removes obsolete files from the destination, use a dedicated backup directory and protect it with
storage snapshots or retention controls when point-in-time recovery matters.

The first in-place run requires an empty dedicated destination. Subsequent runs require the account-bound manifest
created by the first successful run. To migrate from another backup tool, preserve the old backup as an archive and
start Forma Backup in a new empty directory.

#### Versioned backup mode

Use `--backupstorotate 2` or greater to create timestamped directories such as `2026-09-08_02-00-00`.

- Each timestamped directory contains a complete project tree.
- Unchanged files are copied from the preceding backup instead of downloaded again.
- The configured total number of timestamped backups, including the current backup, is retained.
- Incomplete runs do not rotate known-good backup versions.

Use `--force-full-download` to bypass incremental reuse and download every current file again.

By default, incremental reuse compares APS identity, version, timestamp, and size metadata with the local file length.
Use `--verify-local-hashes` to record SHA-256 hashes and verify local content before reuse. A mismatch or a legacy
manifest without a hash triggers a fresh download. Hashing adds local disk I/O; it does not replace storage-level
integrity checks or prove that the source file itself is correct. `--force-full-download` always bypasses reuse.

### Configure credentials

Use a private `.env.local` file or environment variables so secrets do not appear in command history, scheduler
arguments, or process listings. `.env.local` is read only from the **current working directory**, not automatically
from the executable directory. It is never executed as a shell script and does not modify process environment variables.

| Variable | Required | Purpose |
| --- | --- | --- |
| `APS_CLIENT_ID` | Yes, unless overridden | Server-to-server APS application client ID |
| `APS_CLIENT_SECRET` | Yes, unless overridden | Server-to-server APS application client secret |
| `FORMA_HUB_ID` | One of account or hub | Data Management hub ID, with or without `b.` |
| `FORMA_BACKUP_CLIENT_ID` | No | Overrides `APS_CLIENT_ID` |
| `FORMA_BACKUP_CLIENT_SECRET` | No | Overrides `APS_CLIENT_SECRET` |
| `FORMA_BACKUP_ACCOUNT_ID` | No | Explicit construction account GUID; must agree with `FORMA_BACKUP_HUB_ID` when both are set |
| `FORMA_BACKUP_HUB_ID` | No | Overrides `FORMA_HUB_ID` |
| `FORMA_BACKUP_SMTP_PASSWORD` | No | SMTP password for email summaries |
| `FORMA_BACKUP_EXECUTABLE` | No | Executable path used by helper scripts |

If only `FORMA_BACKUP_ACCOUNT_ID` is supplied, the hub defaults to `b.{account-id}`. If only
`FORMA_BACKUP_HUB_ID` is supplied, the account ID is derived by removing the `b.` prefix. A bare GUID supplied as the
hub ID is normalized to `b.{GUID}`.

Resolution order is command-line option first, then the `FORMA_BACKUP_*` override, then the primary `APS_*` / `FORMA_HUB_ID`
name. For each individual variable name, a process environment value takes precedence over `.env.local`. Blank values
are ignored. Therefore an explicit `FORMA_BACKUP_*` entry in the file overrides a primary-name process value; remove
stale overrides when changing accounts. The loader supports optional `export`, quoted values, and comments, but does
not interpolate `$VARIABLES`, run substitutions, or load parent-directory files. Malformed configuration errors name
the line/key, never the secret value. A `FORMA_BACKUP_ACCOUNT_ID` or `FORMA_BACKUP_HUB_ID` selects the override identity
group and supersedes `FORMA_HUB_ID`; missing identifiers are derived within the selected group.

PowerShell process-level setup:

```powershell
$env:FORMA_BACKUP_CLIENT_ID = '<client-id>'
$secureSecret = Read-Host 'APS client secret' -AsSecureString
$secretPointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secureSecret)
try {
  $env:FORMA_BACKUP_CLIENT_SECRET = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($secretPointer)
} finally {
  [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($secretPointer)
}
$env:FORMA_BACKUP_ACCOUNT_ID = '<construction-account-guid>'
```

Bash process-level setup:

```bash
export FORMA_BACKUP_CLIENT_ID='<client-id>'
read -rsp 'APS client secret: ' FORMA_BACKUP_CLIENT_SECRET && echo
export FORMA_BACKUP_CLIENT_SECRET
export FORMA_BACKUP_ACCOUNT_ID='<construction-account-guid>'
```

The legacy `--clientid`, `--clientsecret`, `--accountid`, `--hubid`, and `--smtppassword` options remain available for
compatibility. Avoid putting secrets in command-line options. For unattended execution, inject variables from a
restricted service account or your organization's secret-management system.

### Run a one-off backup

Windows, in-place sync:

```powershell
.\FormaBackup.exe --backupdirectory 'D:\Backups\Forma\Sync'
```

macOS or Linux, in-place sync:

```bash
./FormaBackup --backupdirectory '/srv/backups/forma/sync'
```

Dry run with zero-byte placeholders. The destination must be dedicated and empty; dry runs never rotate backups,
remove obsolete files, or write a production manifest:

```powershell
.\FormaBackup.exe --backupdirectory 'D:\Backups\Forma\DryRun' --dryrun
```

Enumeration-only access check, with no backup-destination writes:

```powershell
.\FormaBackup.exe --backupdirectory 'D:\Backups\Forma\AccessCheck' --enumerate-only
```

Verify local SHA-256 before incremental reuse:

```powershell
.\FormaBackup.exe --backupdirectory 'D:\Backups\Forma\Sync' --verify-local-hashes
```

Keep five timestamped backup versions:

```powershell
.\FormaBackup.exe --backupdirectory 'D:\Backups\Forma\Daily' --backupstorotate 5
```

Back up only selected projects by name or ID:

```powershell
.\FormaBackup.exe --backupdirectory 'D:\Backups\Forma\Sync' `
  --projectstobackup 'Project A,7468066c-53e6-4acf-8086-6b5fce0048d6'
```

Back up everything except selected projects:

```powershell
.\FormaBackup.exe --backupdirectory 'D:\Backups\Forma\Sync' `
  --projectstoexclude 'Training Project,7468066c-53e6-4acf-8086-6b5fce0048d6'
```

Force a fresh download:

```powershell
.\FormaBackup.exe --backupdirectory 'D:\Backups\Forma\Sync' --force-full-download
```

### Schedule backups

The `scripts` directory contains secret-free wrappers:

- `run-forma-backup.ps1` for PowerShell and Windows Task Scheduler.
- `run-forma-backup.sh` for Bash and cron.
- `register-forma-backup-task.ps1` for registering a daily Windows scheduled task.
- `publish-forma-backup.ps1` and `publish-forma-backup.sh` for repeatable publishing.

PowerShell wrapper:

```powershell
.\scripts\run-forma-backup.ps1 `
  -ExecutablePath '.\publish\win-x64\FormaBackup.exe' `
  -BackupDirectory 'D:\Backups\Forma\Sync' `
  -BackupsToRotate 1
```

Bash wrapper:

```bash
./scripts/run-forma-backup.sh \
  --executable ./publish/osx-arm64/FormaBackup \
  --backupdirectory /srv/backups/forma/sync \
  --backupstorotate 1
```

Register a daily Windows task after securely making the required variables available to the Windows user that will
run the task:

```powershell
.\scripts\register-forma-backup-task.ps1 `
  -ExecutablePath 'C:\Tools\FormaBackup\FormaBackup.exe' `
  -BackupDirectory 'D:\Backups\Forma\Sync' `
  -DailyAt '02:00' `
  -TaskName 'Forma Backup Nightly'
```

For `.env.local` deployments, make the scheduler's working directory the folder containing that file. The Windows
registration helper uses the executable's folder when `-ExecutablePath` is supplied, otherwise the application root; the wrappers also accept process-level
variables. Keep the file readable only by the scheduled service user. Do not source it in Bash.

Cron example; ensure the job receives the required environment variables securely:

```cron
0 2 * * * /opt/forma-backup/scripts/run-forma-backup.sh --backupdirectory /srv/backups/forma/sync
```

### Command-line reference

Run `FormaBackup --help` for the authoritative list.

| Option | Default | Description |
| --- | --- | --- |
| `--backupdirectory` | Required | Dedicated backup destination |
| `--clientid` | Configuration | APS client ID; prefer file/environment configuration |
| `--clientsecret` | Configuration | Legacy secret option; avoid process arguments; wrappers reject it |
| `--accountid` | Derived/configuration | Construction account GUID |
| `--hubid` | Derived/configuration | Data Management hub ID, normalized to `b.{GUID}` |
| `--backupstorotate` | `1` | `1` for in-place sync; `2+` for versioned backups |
| `--maxdegreeofparallelism` | `8` | Maximum parallel file downloads |
| `--retryattempts` | `15` | API retry count |
| `--initialretryinseconds` | `2` | Base delay used by retries |
| `--projectstobackup` | All projects | Comma-separated project names or IDs |
| `--projectstoexclude` | None | Comma-separated project names or IDs; takes priority |
| `--dryrun` | `false` | Create placeholders instead of downloading content |
| `--enumerate-only` | `false` | Enumerate/report only; no destination, lock, placeholder, or manifest writes |
| `--force-full-download` | `false` | Disable incremental reuse |
| `--verify-local-hashes` | `false` | Verify SHA-256 before reusing local files; redownload missing/mismatched hashes |
| `--debuglogging` | `false` | Enable verbose diagnostics |
| `--tracelogging` | `false` | Enable extremely verbose diagnostics |
| `--smtphost` | None | SMTP host; notifications disabled unless host/from/to are configured |
| `--smtpport` | `587` | SMTP port; commonly `465` for implicit TLS |
| `--smtpsecurity` | `starttls` | Required STARTTLS (`starttls`), implicit TLS (`ssl`), or explicit unauthenticated relay (`none`) |
| `--smtpenablessl` | Legacy alias | Forces TLS; selects implicit TLS on port 465, otherwise required STARTTLS |
| `--smtpfromaddress` | None | Sender email address |
| `--smtpfromname` | None | Sender display name |
| `--smtptoaddress` | None | Recipient email address |
| `--smtpusername` | None | Optional SMTP username; requires TLS |
| `--smtppassword` | `FORMA_BACKUP_SMTP_PASSWORD` | Prefer file/environment secret configuration; wrappers reject the CLI secret |
| `--help`, `--version` | — | Show help or version |

SMTP uses MailKit and requires TLS by default; it never silently downgrades to plaintext. Use `--smtpsecurity none`
only for an explicitly trusted unauthenticated relay; SMTP credentials with this setting are rejected. For implicit TLS,
use `--smtpsecurity ssl --smtpport 465`. No certificate-validation bypass is provided.

## Development

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) to build from source. [.NET 10 is LTS](https://learn.microsoft.com/dotnet/core/releases-and-support).
- An APS server-to-server application with Autodesk Construction Cloud and Data Management API access.
- Account-level authorization for the application through a Forma custom integration.
- The construction account GUID or its Data Management hub form, `b.{account-id}`.
- Windows PowerShell 5.1 or later, or Bash, for the included helper scripts.

Create and manage APS applications in the
[APS Developer Hub](https://aps.autodesk.com/blog/developer-hubs-user-guide), following the
[application creation and provisioning guide](https://get-started.aps.autodesk.com/#create-app-credentials).
For this console application choose **Server-to-Server App** and the **`data:read`** scope; no callback URL is needed.
The optional browser application has a separate SPA/PKCE setup and does require a callback URL. The Developer Hub that owns an
application and the Data Management hub that contains construction projects are separate concepts. Do not pass a
Developer Hub ID as the backup account or hub parameter. In Forma Hub Admin (formerly ACC Account Admin), authorize
the APS application's client ID as a custom integration. The required account ID is the construction account GUID;
its Data Management hub ID normally adds the `b.` prefix.

### Build and run locally

```bash
git clone https://github.com/autodesk-platform-services/forma-backup.git
cd forma-backup
dotnet restore FormaBackup.sln
dotnet build FormaBackup.sln --configuration Release --no-restore
dotnet run --project FormaBackup/FormaBackup.csproj -- --help
```

Copy `.env.example` to `.env.local` and edit it, or configure process environment variables. Test enumeration without
creating a backup destination:

```bash
dotnet run --project FormaBackup/FormaBackup.csproj -- \
  --backupdirectory '/tmp/forma-backup-dry-run' \
  --enumerate-only
```

Run the unit tests:

```bash
dotnet test ApiClient.UnitTests/ApiClient.UnitTests.csproj --configuration Release --no-build
dotnet test FormaBackup.UnitTests/FormaBackup.UnitTests.csproj --configuration Release --no-build
dotnet test Library.Logger.UnitTests/Library.Logger.UnitTests.csproj --configuration Release --no-build
```

APS integration tests are intentionally excluded from the standard unit-test commands because they require a live
account, credentials, a project ID, and network access.

### Continuous integration

[GitHub Actions](.github/workflows/ci.yml) restores/builds the solution, runs the three credential-free unit-test
projects, and smoke-tests a published CLI on Windows and Linux with .NET 10. A separate job runs the web/worker Node
tests, builds the web app, and builds the Docker worker image without credentials. Live APS integration tests and
SMTP delivery are not executed in CI. No repository secrets are required by this workflow.

### Publish

Framework-dependent Windows x64 build:

```powershell
.\scripts\publish-forma-backup.ps1 -Runtime win-x64 -OutputDirectory '.\publish\win-x64'
```

Self-contained Windows x64 build:

```powershell
.\scripts\publish-forma-backup.ps1 `
  -Runtime win-x64 `
  -SelfContained `
  -OutputDirectory '.\publish\win-x64-self-contained'
```

## Known limitations

- Only the current file version and folder hierarchy exposed by the APS Data Management API are backed up.
- Issues, RFIs, account administration settings, and other non-file product records are outside the current scope.
- Metadata and file-length comparison is the default; SHA-256 local verification is opt-in with `--verify-local-hashes`.
- Windows destinations use conservative traditional `MAX_PATH` checks, including temporary/control paths. Use a
  shorter backup root when a path is rejected; the tool does not change Windows policy or registry settings.
- API availability and throttling can affect enumeration and download duration.

## Troubleshooting

Normal backup logs are written to the `Logs` directory beside the executable; enumeration-only uses console output
and disables file logging. Start with `--debuglogging`; use `--tracelogging` only
when necessary. OAuth tokens, authorization headers, and signed-download response bodies are excluded from logs, but
logs and manifests still contain project names, project IDs, file paths, and local backup paths.

| Symptom | Check / action |
| --- | --- |
| A compatible SDK/runtime was not found | Build with a .NET 10 SDK; run framework-dependent builds with the .NET 10 console runtime, or obtain a self-contained build. `global.json` allows stable .NET 10 feature-band roll-forward, not a .NET 9-only installation. |
| Missing credentials or the wrong account | Check the current working directory and `.env.local`; remove stale `FORMA_BACKUP_*` overrides. Do not print the file or full environment in diagnostics. |
| HTTP 401 | Confirm the server application's client ID/secret, API access, `data:read` permission, and secret rotation status. This CLI uses client credentials, not a callback URL. |
| HTTP 403 or no expected projects | Have the hub administrator provision the exact client ID and appropriate project/document access. Integration access is not implied by owning the APS app or by selecting many APIs. |
| Account/hub mismatch | Use the construction account GUID or `b.{GUID}`, not the APS Developer Hub ID. If multiple account/hub variables are set, they must refer to the same account. |
| HTTP 429 | Let the configured retries honor `Retry-After`; reduce `--maxdegreeofparallelism` if throttling persists. Do not start overlapping jobs to bypass limits. |
| `MAX_PATH`, invalid name, alias, or symlink error | Shorten the Windows destination root and inspect conflicting names. Symlinks/reparse points and path escape attempts are deliberately rejected. Do not disable these checks to resume. |
| Non-empty unowned directory / invalid manifest | Preserve the old data, then select a new empty dedicated destination. Do not fabricate a manifest or delete its ownership fields to adopt unknown files. |
| Another backup holds the destination lock | Check the existing process/scheduler before retrying. Run one writer per backup root; do not delete a lock while a job is active. |
| Enumeration-only versus dry run | `--enumerate-only` leaves the backup destination untouched. `--dryrun` creates folders, a lock file, and zero-byte placeholders, but no production manifest/rotation/source downloads. |
| Suspected local file corruption | Run `--verify-local-hashes`; legacy files without hashes are downloaded once. Use `--force-full-download` for a fresh source copy. Hash verification cannot reconstruct past source versions. |
| SMTP TLS failure | Confirm port 587 with required STARTTLS or port 465 with `--smtpsecurity ssl`, server certificates, and credentials. Plaintext relays require explicit `none` and cannot receive credentials. |
| A run fails or is incomplete | Check the project errors and process exit code. Retain the prior complete backup; do not rely on a partial directory or count of scanned files as proof of recovery. |

Use `--enumerate-only --debuglogging --projectstobackup '<one-project-id>'` to narrow an access failure. For a report,
include the app version, OS, command with **all secrets removed**, exit code, and a minimal redacted log excerpt in
[a repository issue](https://github.com/autodesk-platform-services/forma-backup/issues). Remove project/customer names,
private paths, identifiers, tokens, signed URLs, and email addresses as appropriate. Never upload `.env.local`, keys,
complete backups, or unredacted trace logs.

## Additional resources

- [APS Authentication API](https://aps.autodesk.com/developer/overview/authentication-api)
- [APS Data Management API](https://aps.autodesk.com/en/docs/data/v2/developers_guide/overview/)
- [Forma custom integrations](https://help.autodesk.com/cloudhelp/ENG/Docs-Admin/files/hub-administration/Custom_Integrations.html)
- [APS construction data tutorial](https://get-started.aps.autodesk.com/tutorials/acc-admin/data)
- [APS documentation](https://aps.autodesk.com/developer/documentation/)

## License

This project is available under the [MIT License](LICENSE). Third-party attribution required by the upstream license
is recorded separately in `THIRD_PARTY_NOTICES.md` so the repository's existing `LICENSE` file can remain unchanged.
