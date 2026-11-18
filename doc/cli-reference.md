# CLI reference

[Documentation index](README.md) · [Project overview](../README.md)

## Command-line reference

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

See [configuration](configuration.md) for dotenv/environment values and [backup modes](backup-modes.md) for examples.
