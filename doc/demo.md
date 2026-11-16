# Short demo

[Documentation index](README.md) · [Project overview](../README.md)

## Video status

A hosted 1–2 minute Forma Backup walkthrough is not currently linked in this repository. The root [thumbnail](../thumbnail.png) is a static preview, not a video.

## Suggested 90-second walkthrough

1. **0–15 seconds — Objective:** explain the need to back up current project files across authorized projects without a separate job for each one.
2. **15–35 seconds — Setup:** show a dedicated APS Server-to-Server integration and the configuration variable names. Hide all credential values and private account/project identifiers.
3. **35–55 seconds — Safe access check:** run `--enumerate-only` against a dedicated test project and show the file/folder summary without destination writes.
4. **55–80 seconds — Backup:** show a versioned backup, the resulting folder tree, and an unchanged-file reuse example. Use prepared runs or an explicitly labelled time compression rather than implying large backups finish instantly.
5. **80–90 seconds — Next steps:** point to setup, scheduling, and scope documentation. Note that current file versions are covered, not Issues, RFIs, or historical file versions.

Use an authorized test project or clearly label synthetic/illustrative footage. Do not display credentials, signed URLs, private project data, logs, or local paths that identify customers.

## Add the recording

- Publish the finished 1–2 minute recording to an approved video host or a repository attachment.
- Replace the status sentence under **Short Demo** in the root README with the actual recording link, and update this page.
- Identify whether the recording shows the CLI, live web application, or a synthetic simulation.
- Keep the required root `thumbnail.png` for the APS sample gallery.

See [getting started](getting-started.md), [backup modes](backup-modes.md), and [scope](limitations.md) for the workflow being demonstrated.
