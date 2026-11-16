# Scheduling and automation

[Documentation index](README.md) · [Project overview](../README.md)

## Schedule backups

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

For scheduling through the web front end without .NET, see the [Docker worker guide](docker-worker.md). See [configuration](configuration.md) for file/environment precedence.
