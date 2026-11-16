# Configuration

[Documentation index](README.md) · [Project overview](../README.md)

## Configure credentials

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

Next: [CLI reference](cli-reference.md) · [scheduling](scheduling.md).
