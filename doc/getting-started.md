# Getting started

[Documentation index](README.md) · [Project overview](../README.md)

## Prerequisites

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

## End-user quick start (Windows)

1. Obtain a published Windows build from your administrator or the [Releases page](https://github.com/autodesk-platform-services/forma-backup/releases) when available. Unzip it into a tools folder. Framework-dependent builds require the [.NET 10 console runtime](https://dotnet.microsoft.com/download/dotnet/10.0); self-contained builds do not require a separate runtime. See [publishing](development.md#publish) to create a build from source.
2. Complete [APS application creation and product provisioning](https://get-started.aps.autodesk.com/#create-app-credentials): select **Server-to-Server App**, enable the Data Management and construction APIs required by the integration, and authorize its client ID in the target hub's **Custom Integrations**. The console app uses two-legged `client_credentials` with the read-only **`data:read`** scope. **No callback URL or browser sign-in is required for the console app.** See the [APS two-legged token documentation](https://aps.autodesk.com/en/docs/oauth/v2/tutorials/get-2-legged-token/).
3. Open PowerShell in the extracted application folder. Copy [.env.example](../.env.example) to `.env.local` and edit it with your own values:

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

## macOS and Linux

Use a build for your platform, configure the same private `.env.local`, and run `./FormaBackup` instead of `.\FormaBackup.exe`. See [one-off commands and backup modes](backup-modes.md) and [building/publishing](development.md).

## Choose an execution environment

The [web app](web-app.md) uses a separate public SPA/PKCE registration with a callback URL. [Unattended Docker jobs](docker-worker.md) use their own server-side service integration and mounted storage. Browser, worker, and CLI destinations/manifests must remain separate.

Next: [configuration and precedence](configuration.md).
