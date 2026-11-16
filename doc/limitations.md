# Scope and limitations

[Documentation index](README.md) · [Project overview](../README.md)

Forma Backup protects the **current project file versions and folder hierarchy** exposed by APS Data Management. It is not an export of every Forma product record or a substitute for independent retained storage.

- Only the current file version and folder hierarchy exposed by the APS Data Management API are backed up.
- Issues, RFIs, account administration settings, and other non-file product records are outside the current scope.
- Metadata and file-length comparison is the default; SHA-256 local verification is opt-in with `--verify-local-hashes`.
- Windows destinations use conservative traditional `MAX_PATH` checks, including temporary/control paths. Use a
  shorter backup root when a path is rejected; the tool does not change Windows policy or registry settings.
- API availability and throttling can affect enumeration and download duration.

- A synchronized destination can reflect source deletions. Use independent snapshots or versioned retention where point-in-time recovery matters.
- Verify downloaded files and recovery procedures with a small real project before unattended production use.
- Keep credentials, backup files, manifests, and logs protected as sensitive project data.
- Browser/worker manifests and destinations are separate from the .NET CLI. Their specific restrictions are covered in the [web](web-app.md#scope-and-limitations) and [worker](docker-worker.md) guides.

See [backup modes](backup-modes.md), [configuration](configuration.md), and [troubleshooting](troubleshooting.md).
