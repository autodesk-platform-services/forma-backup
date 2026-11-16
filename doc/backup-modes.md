# Backup modes and usage

[Documentation index](README.md) · [Project overview](../README.md)

## Backup modes

### In-place sync mode (default)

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

### Versioned backup mode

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

## Run a one-off backup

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

Read [scope and limitations](limitations.md) before relying on a backup. For scheduled execution, see [scheduling](scheduling.md).
