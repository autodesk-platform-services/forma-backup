# Forma Backup

![Platforms](https://img.shields.io/badge/platform-Windows%20%7C%20macOS%20%7C%20Linux-0078D4)
[![.NET 10 LTS](https://img.shields.io/badge/.NET-10%20LTS-512BD4)](https://dotnet.microsoft.com/download/dotnet/10.0)
![C#](https://img.shields.io/badge/language-C%23-239120)
![Level](https://img.shields.io/badge/level-intermediate-blue)
[![CI](https://github.com/autodesk-platform-services/forma-backup/actions/workflows/ci.yml/badge.svg)](https://github.com/autodesk-platform-services/forma-backup/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

## Objective

Back up current project files and folder hierarchies from Autodesk Forma, Autodesk Construction Cloud, and BIM 360
through Autodesk Platform Services (APS), without configuring a separate job for every project.
Use the .NET CLI for one-off or scheduled backups, or the optional [web app](doc/web-app.md) and [Docker worker](doc/docker-worker.md).

Historical file versions, Issues, RFIs, and account settings are outside the [backup scope](doc/limitations.md).

## Short Demo

[![Forma Backup product tour](thumbnail.png)](https://product-tours.autodesk.com/psl/9s2i0jai)

Explore [Forma Backup (Product Tour)](https://product-tours.autodesk.com/psl/9s2i0jai). This is an interactive tour, not a video.

## Quick Getting Started

1. Prepare a [CLI build and authorized APS Server-to-Server app](doc/getting-started.md). Framework-dependent builds need the [.NET 10 runtime](https://dotnet.microsoft.com/download/dotnet/10.0); self-contained builds do not.
2. Copy [.env.example](.env.example) to a private `.env.local` in your working directory and fill in:

   ```dotenv
   APS_CLIENT_ID=your-server-application-client-id
   APS_CLIENT_SECRET="your-server-application-client-secret"
   FORMA_HUB_ID=b.00000000-0000-0000-0000-000000000000
   ```

   Use your construction hub ID, not the APS Developer Hub ID. Keep secrets out of Git and command-line arguments.
3. In PowerShell, check access, then back up one project to a new, dedicated destination:

   ```powershell
   .\FormaBackup.exe --backupdirectory 'D:\FormaBackups\Check' --enumerate-only --projectstobackup 'Your Project'
   .\FormaBackup.exe --backupdirectory 'D:\FormaBackups\Daily' --backupstorotate 5 --projectstobackup 'Your Project'
   ```

   Omit `--projectstobackup` to include all accessible projects after validating your setup.
   Default sync mode can remove obsolete tracked destination files; keep independent retention.

## Documentation

The [documentation index](doc/README.md) links to setup, configuration, backup modes, CLI options, scheduling,
development, troubleshooting, limitations, and the web/worker deployment guides.

## Contribution Guidelines

See [CONTRIBUTING.md](CONTRIBUTING.md) for development, testing, pull-request, and security-reporting guidance.

## License

This project is available under the [MIT License](LICENSE). Third-party attribution required by the upstream license
is recorded separately in `THIRD_PARTY_NOTICES.md` so the repository's existing `LICENSE` file can remain unchanged.

## Author

[Matt Racher](https://github.com/rachermatt), Autodesk Platform Services — author / maintainer.
