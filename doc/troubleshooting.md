# Troubleshooting and resources

[Documentation index](README.md) · [Project overview](../README.md)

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

For setup and credential precedence, see [getting started](getting-started.md) and [configuration](configuration.md).
