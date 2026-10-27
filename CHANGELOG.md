# Changelog

## Forma Backup 1.2.2-forma.1 (2026-10-27)

- Addressed review feedback in issue #2: .NET 10 LTS targets/SDK selection and updated hosting dependencies.
- Added private `.env.local` loading, APS-standard configuration aliases, and tested explicit override precedence.
- Hardened APS storage-address parsing, object-key escaping, token refresh synchronization, and Windows path checks.
- Added optional SHA-256 local-content verification before incremental reuse, with safe re-download of legacy/mismatched files.
- Added `--enumerate-only` for access checks without backup-destination mutations; retained the documented placeholder `--dryrun` behavior.
- Replaced the SMTP client with MailKit, required TLS by default, and made plaintext relay use explicit and unauthenticated.
- Removed reflection from project conversion, hardened pipeline completion/resource cleanup and empty summaries, and standardized JSON serialization.
- Added regression coverage including the Windows manifest-save exception case and Windows/Linux GitHub Actions CI.
- Expanded provisioning, end-user quick start, SMTP reference, security limitations, and troubleshooting documentation.

## Forma Backup 1.2.1-forma.1 (2026-09-08)

### Rebrand and security

- Rebranded the executable, assembly, namespaces, documentation, logs, and email summaries as Forma Backup.
- Added environment-variable configuration for APS credentials and identifiers so scheduled jobs do not need secrets in command-line arguments.
- Added secure one-off, cron, and Windows Task Scheduler helper scripts.
- Removed OAuth tokens, authorization headers, and signed-download response bodies from debug logs.
- Normalized bare Forma/ACC account GUIDs to the `b.{GUID}` Data Management hub format.
- Added cross-platform path handling and reproducible publish helpers.
- Added per-destination case-sensitivity handling, path containment, symlink rejection, reserved control filenames,
  collision-safe project directories, and atomic verified file replacement.
- Added a single-run destination lock and fail-fast requested-project validation for unattended schedules.
- Added folder-aware manifests so obsolete empty directories can be removed without deleting live empty folders.
- Added schema-versioned, account-bound manifests and refusal of non-empty unowned sync destinations.
- Added portable Unicode normalization and pre-download path-alias rejection.
- Added transactional quarantine and rollback for remote file/folder type changes, preserving unexpected local content.
- Preserved whole projects that disappear from an unfiltered accessible-project listing instead of treating
  visibility loss as authoritative deletion, and marked the run incomplete so it cannot rotate a known-good version.
- Added safe manifest merging for filtered/failed runs, valid-only rotation, marked incomplete backups, and
  failure exit codes when enumeration, download, or manifest persistence is incomplete.
- Added per-request bearer headers, one-time 401 refresh, Autodesk-host allowlisting for authorized pagination,
  sanitized HTTP errors, and deterministic cleanup of interrupted download parts.
- Made unresolved current-version relationships fail project enumeration rather than silently omitting files.

## Version 1.2.1 (2025-09-29)

### Bug Fixes

- Fixed a regression where the initial in-place sync run could fail with an empty path error when no previous backup existed

## Version 1.2.0 (2025-09-22)

### Major Features

- **In-Place Sync Mode**: New backup approach that maintains a single synchronized directory instead of timestamped versions
    - Enabled by default with `--backupstorotate 1`
    - Automatically removes obsolete files no longer in ACC
    - Cleans up empty directories after file removal
    - Dramatically reduces storage requirements for regular backups
    - Existing files verified and only re-downloaded if changed

- **Enhanced Thread Safety**: Improved concurrent operations handling
    - Thread-safe directory creation with double-check locking pattern
    - Concurrent collections (ConcurrentBag) for parallel file operations
    - Optimized semaphore limits (3 concurrent project enumerations)
    - Prevents race conditions during parallel processing

### Breaking Changes

- **`--backupstorotate` parameter behavior changed**:
    - Value of 1 now enables In-Place Sync Mode (single synchronized directory)
    - Values of 2+ enable versioned backups with timestamped folders (v1.1.0 behavior)
    - Users wanting timestamped backups must update scripts to use `--backupstorotate 2` or higher

### Improvements

- Enhanced backup reporting with mode-specific messaging
- Detailed statistics showing unchanged vs downloaded files
- Better progress tracking and visibility
- Improved manifest handling for sync mode operations
- Automatic cleanup of obsolete files and directories in sync mode

### Technical Details

- Manifest stored and loaded from sync directory itself in sync mode
- File comparison uses FileId, VersionNumber, LastModifiedTime, and StorageSize
- Thread-safe counters using Interlocked operations
- Cleanup process handles both file deletion and empty directory removal

## Version 1.1.0 (2025-08-19)

### Major Features

- **Incremental Backup**: Dramatically reduces backup time by copying unchanged files from previous backup instead of
  re-downloading
    - 95% faster backups for mostly unchanged data (12 hours → 30 minutes for 250GB)
    - Automatic file integrity verification
    - Fallback to download if local copy fails verification
    - BackupManifest.json tracking for reliable change detection

### Bug Fixes

- **Fixed critical bug where `--backupstorotate 1` prevented incremental backup from working**, ensuring an available
  previous manifest can be used for incremental comparison (current Forma Backup semantics are documented above)
- Fixed backup rotation timing - now rotates after backup completion instead of before
- Fixed issue where backup tool could attempt to delete its own directory during rotation
- Improved path handling for cross-platform compatibility
- Enhanced robustness for special characters in project names
- Improved error handling in manifest loading with specific exception types for better debugging

### Improvements

- Upgraded to .NET 9 for improved performance and latest runtime features
- Migrated from NLog to Serilog for improved logging capabilities and performance
- Added `--force-full-download` flag to bypass incremental backup when needed
- Better logging with incremental backup statistics
- Estimated time saved reporting
- Case-insensitive manifest lookups for cross-platform compatibility

### Technical Details

- Files are considered unchanged when FileId, VersionNumber, LastModifiedTime, and StorageSize all match
- Manifest uses normalized paths with forward slashes for consistency
- Project names are sanitized to handle special characters safely

## Version 1.0.4 (Previous Release)

- Updated to .NET 8 (Note: v1.1.0 now uses .NET 9)
- Migrated ApiClient to Autodesk's Authentication v2 endpoint as Authentication v1 goes offline April 30 2024
- Updated file download process to use the new AWS S3 signeds3download endpoint to fix authentication issues with
  certain users downloading
- Fixed download timeout bug
