# Development and publishing

[Documentation index](README.md) · [Project overview](../README.md)

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and Git. APS credentials are needed only for live operations; see [provisioning](getting-started.md) and [configuration](configuration.md).

## Build and run locally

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

## Continuous integration

[GitHub Actions](https://github.com/autodesk-platform-services/forma-backup/blob/main/.github/workflows/ci.yml) restores/builds the solution, runs the three credential-free unit-test
projects, and smoke-tests a published CLI on Windows and Linux with .NET 10. A separate job runs the web/worker Node
tests, builds the web app, and builds the Docker worker image without credentials. Live APS integration tests and
SMTP delivery are not executed in CI. No repository secrets are required by this workflow.

## Publish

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

See [CONTRIBUTING.md](../CONTRIBUTING.md) for the pull-request checklist. Web/worker development is documented in the [web app](web-app.md) and [Docker worker](docker-worker.md) guides.
