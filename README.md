# Forma Backup

![Platforms](https://img.shields.io/badge/platform-Windows%20%7C%20macOS%20%7C%20Linux-0078D4)
[![.NET 9](https://img.shields.io/badge/.NET-9.0-512BD4)](https://dotnet.microsoft.com/download/dotnet/9.0)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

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

Incremental reuse compares APS identity, version, timestamp, and size metadata with the local file length. It does not
calculate a content hash. Use `--force-full-download` for a fresh APS copy and checksummed storage when end-to-end bit
integrity is required.

### Configure credentials

Use environment variables so secrets do not appear in command history, scheduler arguments, or process listings.

| Variable | Required | Purpose |
| --- | --- | --- |
| `FORMA_BACKUP_CLIENT_ID` | Yes | APS application client ID |
| `FORMA_BACKUP_CLIENT_SECRET` | Yes | APS application client secret |
| `FORMA_BACKUP_ACCOUNT_ID` | One of account or hub | Forma account GUID |
| `FORMA_BACKUP_HUB_ID` | One of account or hub | Data Management hub ID, with or without `b.` |
| `FORMA_BACKUP_SMTP_PASSWORD` | No | SMTP password for email summaries |
| `FORMA_BACKUP_EXECUTABLE` | No | Executable path used by helper scripts |

If only `FORMA_BACKUP_ACCOUNT_ID` is supplied, the hub defaults to `b.{account-id}`. If only
`FORMA_BACKUP_HUB_ID` is supplied, the account ID is derived by removing the `b.` prefix. A bare GUID supplied as the
hub ID is normalized to `b.{GUID}`.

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

Cron example; ensure the job receives the required environment variables securely:

```cron
0 2 * * * /opt/forma-backup/scripts/run-forma-backup.sh --backupdirectory /srv/backups/forma/sync
```

### Command-line reference

Run `FormaBackup --help` for the authoritative list.

| Option | Default | Description |
| --- | --- | --- |
| `--backupdirectory` | Required | Dedicated backup destination |
| `--backupstorotate` | `1` | `1` for in-place sync; `2+` for versioned backups |
| `--maxdegreeofparallelism` | `8` | Maximum parallel file downloads |
| `--retryattempts` | `15` | API retry count |
| `--initialretryinseconds` | `2` | Base delay used by retries |
| `--projectstobackup` | All projects | Comma-separated project names or IDs |
| `--projectstoexclude` | None | Comma-separated project names or IDs; takes priority |
| `--dryrun` | `false` | Create placeholders instead of downloading content |
| `--force-full-download` | `false` | Disable incremental reuse |
| `--debuglogging` | `false` | Enable verbose diagnostics |
| `--tracelogging` | `false` | Enable extremely verbose diagnostics |

SMTP options are listed in `--help`. Email summaries are sent only when the host, from address, and to address are all
configured.

## Development

### Prerequisites

- [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0) to build from source.
- An APS server-to-server application with Autodesk Construction Cloud and Data Management API access.
- Account-level authorization for the application through a Forma custom integration.
- The construction account GUID or its Data Management hub form, `b.{account-id}`.
- Windows PowerShell 5.1 or later, or Bash, for the included helper scripts.

Create and manage APS applications in the
[APS Developer Hub](https://aps.autodesk.com/blog/developer-hubs-user-guide). The Developer Hub that owns an
application and the Data Management hub that contains construction projects are separate concepts. Do not pass a
Developer Hub ID as the backup account or hub parameter. In Forma Hub Admin (formerly ACC Account Admin), authorize
the APS application's client ID as a custom integration. The required account ID is the construction account GUID;
its Data Management hub ID normally adds the `b.` prefix.

### Build and run locally

```bash
git clone https://github.com/autodesk-platform-services/Forma-Backup.git
cd Forma-Backup
dotnet restore FormaBackup.sln
dotnet build FormaBackup.sln --configuration Release --no-restore
dotnet run --project FormaBackup/FormaBackup.csproj -- --help
```

After configuring the environment variables, test enumeration with a new empty directory:

```bash
dotnet run --project FormaBackup/FormaBackup.csproj -- \
  --backupdirectory '/tmp/forma-backup-dry-run' \
  --dryrun
```

Run the unit tests:

```bash
dotnet test ApiClient.UnitTests/ApiClient.UnitTests.csproj --configuration Release --no-build
dotnet test FormaBackup.UnitTests/FormaBackup.UnitTests.csproj --configuration Release --no-build
dotnet test Library.Logger.UnitTests/Library.Logger.UnitTests.csproj --configuration Release --no-build
```

APS integration tests are intentionally excluded from the standard unit-test commands because they require a live
account, credentials, a project ID, and network access.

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
- Incremental verification checks metadata and file length, not a cryptographic content hash.
- API availability and throttling can affect enumeration and download duration.

## Troubleshooting

Logs are written to the `Logs` directory beside the executable. Start with `--debuglogging`; use `--tracelogging` only
when necessary. OAuth tokens, authorization headers, and signed-download response bodies are excluded from logs, but
logs and manifests still contain project names, project IDs, file paths, and local backup paths.

Common checks:

- Confirm the APS application is authorized for the target Forma account.
- Confirm the supplied ID is the construction account/Data Management hub, not the APS Developer Hub ID.
- Try the construction account GUID as `FORMA_BACKUP_ACCOUNT_ID`; the application constructs the `b.` hub form.
- Use `--dryrun --debuglogging` to validate enumeration without downloading file content.

## Additional resources

- [APS Authentication API](https://aps.autodesk.com/developer/overview/authentication-api)
- [APS Data Management API](https://aps.autodesk.com/en/docs/data/v2/developers_guide/overview/)
- [Forma custom integrations](https://help.autodesk.com/cloudhelp/ENG/Docs-Admin/files/hub-administration/Custom_Integrations.html)
- [APS construction data tutorial](https://get-started.aps.autodesk.com/tutorials/acc-admin/data)
- [APS documentation](https://aps.autodesk.com/developer/documentation/)

## License

This project is available under the [MIT License](LICENSE). Third-party attribution required by the upstream license
is recorded separately in `THIRD_PARTY_NOTICES.md` so the repository's existing `LICENSE` file can remain unchanged.
