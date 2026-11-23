# Demo source and branch isolation

This anonymous simulator is imported from [rachermatt/forma-backup-demo](https://github.com/rachermatt/forma-backup-demo), commit [`6506358928a0d3f708548df01792b7ebb3819f7c`](https://github.com/rachermatt/forma-backup-demo/commit/6506358928a0d3f708548df01792b7ebb3819f7c).

## Import and adaptations

- The source files are copied into `demo/`, including the original [MIT license](LICENSE), tests, deterministic data model, ZIP exporter, styles, and build tools.
- The demo model, application logic, styles, ZIP code, original tests, package metadata, and build/server scripts are unchanged from that source commit.
- The HTML template's production links explicitly target Autodesk's `main` branch and current backup-mode documentation. Its production CLI runtime label is updated from .NET 9 to .NET 10; the generated self-contained HTML is rebuilt from that template.
- The demo README describes deployment from the Autodesk repository's `demo` branch rather than the personal repository.
- Root npm/Vercel wrappers publish only `demo/dist`; integration tests verify the output and absence of environment-secret injection.

`VERIFICATION.md` is the source project's historical verification record. Current branch verification runs through `npm test`, `npm run build`, and the **Synthetic demo** workflow.

## Production remains separate

This branch starts from Autodesk `main` commit [`3792f1f2fbf2cb0176da69d047868d6d24733fa5`](https://github.com/autodesk-platform-services/forma-backup/commit/3792f1f2fbf2cb0176da69d047868d6d24733fa5). The production `web/`, `worker/`, .NET sources, and existing live documentation are retained without changes.

Only the `demo` branch is published for this change. Nothing is merged into or pushed to `main`; the live Autodesk sign-in and operator checks are not disabled. The root [Autodesk MIT license](../LICENSE) remains unchanged, and the imported simulator's original license is retained alongside its source.

## Deployment boundary

Use a separate hosting project with production branch `demo`, repository-root build settings, and output directory `demo/dist`. The deployable artifact contains only the generated synthetic `index.html`; it contains no live APS adapter, API function, worker, token, or secret configuration.

The page's Content Security Policy sets `connect-src 'none'`. Synthetic exports use `DemoManifest.json` and must not be used as live backup roots. The demo requires no environment variables or Autodesk login.

Repository publication does not reserve a domain or alter any Vercel project. If a hosting platform applies its own deployment authentication, review that separately for the dedicated synthetic demo; do not change protections on the production project.
