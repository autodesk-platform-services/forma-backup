# Contribution guidelines

Thanks for helping improve Forma Backup. Keep changes focused and explain their effect on backup safety, compatibility, and recovery.

## Before starting

- Read the [documentation index](doc/README.md), [development guide](doc/development.md), and [scope and limitations](doc/limitations.md).
- Check existing [issues](https://github.com/autodesk-platform-services/forma-backup/issues) and [pull requests](https://github.com/autodesk-platform-services/forma-backup/pulls) for related work.
- Discuss significant changes to authentication, manifests, deletion, retention, or recovery in an issue before implementation. Do not include secrets or customer project data.

## Develop and test

From the repository root, use a stable .NET 10 SDK:

```bash
dotnet restore FormaBackup.sln
dotnet build FormaBackup.sln --configuration Release --no-restore
dotnet test ApiClient.UnitTests/ApiClient.UnitTests.csproj --configuration Release --no-build
dotnet test FormaBackup.UnitTests/FormaBackup.UnitTests.csproj --configuration Release --no-build
dotnet test Library.Logger.UnitTests/Library.Logger.UnitTests.csproj --configuration Release --no-build
```

For web/worker changes, also run:

```bash
node --test web/test/*.test.mjs worker/test/*.test.mjs
npm --prefix web run build
```

Standard tests use fixtures and temporary storage, not live APS accounts. Do not add real credentials, project identifiers, or customer files to test fixtures. Live APS integration tests require separately provisioned access and are not part of credential-free CI.

## Pull-request checklist

- Explain the problem, approach, relevant issue, and compatibility implications.
- Add deterministic regression tests for changed behaviour, especially partial failures, interruption, path validation, manifests, retention, and cleanup.
- Preserve unselected, failed-project, untracked, and known-good backup data. Do not weaken ownership/path checks to make a test pass.
- Keep secrets out of source, process arguments, test output, logs, and screenshots. Never commit `.env.local` or private keys.
- Update the relevant `doc/` guide; keep the root README short. Update the changelog for user-visible behaviour changes.
- Ensure the existing Windows/Linux and web/worker CI checks pass. Note any untested live-service behaviour.
- Preserve the repository's MIT license and required upstream attribution.

## Report a problem safely

For ordinary bugs, include the application version, OS, redacted command, exit code, and a minimal reproduction. Follow the [troubleshooting guidance](doc/troubleshooting.md) before attaching logs.

Do not disclose credentials, customer data, or exploitable security details in public issues. Use [GitHub private vulnerability reporting](https://docs.github.com/en/code-security/security-advisories/working-with-repository-security-advisories/privately-reporting-a-security-vulnerability) if it is enabled for the repository; otherwise contact the maintainer privately before sharing sensitive details.

## License

See [LICENSE](LICENSE) and [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md). Do not remove required license or attribution text.
