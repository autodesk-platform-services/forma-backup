# Forma Backup — Synthetic Demo

![Demo](https://img.shields.io/badge/demo-anonymous%20%7C%20synthetic-d5f96b)
![Runtime](https://img.shields.io/badge/runtime-browser%20JavaScript-303737)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

## Objective

Try the Forma Backup workflow with synthetic projects and files. No Autodesk account, APS credentials, or environment variables are needed.
The simulator runs entirely in the browser; it does not connect to Autodesk, create real backups, or measure production performance.

> This is the **`demo` branch** only. The live application, Autodesk sign-in, and operator authorization remain on
> [`main`](https://github.com/autodesk-platform-services/forma-backup/tree/main). Deploy this branch as a separate demo project; do not replace the live project.

## Product Tour

[![Forma Backup product tour](thumbnail.png)](https://product-tours.autodesk.com/psl/9s2i0jai)

Explore the [Forma Backup product tour](https://product-tours.autodesk.com/psl/9s2i0jai), or run this browser simulation locally.

## Quick Getting Started

Use Node.js 22 or newer, from the repository root:

```bash
npm test
npm run build
npm run dev
```

Open `http://127.0.0.1:4173/`. Try an initial backup, run again unchanged, then select **Simulate changes** and compare the results.
ZIP exports contain synthetic files and a `DemoManifest.json`; they are not compatible with production backup roots.

## Deploy the Demo

Import `autodesk-platform-services/forma-backup` into a **separate Vercel project**. Set the production branch to **`demo`** and keep Root Directory at the repository root.
The root configuration builds with `npm run build` and publishes only `demo/dist`. Leave environment variables empty; do not add APS secrets.
Website/domain deployment is a separate step from publishing this Git branch. See the [demo deployment guide](demo/README.md#deploy-as-a-dedicated-vercel-project).

## Documentation

- [Demo walkthrough, deployment, and privacy](demo/README.md)
- [Source provenance and branch isolation](demo/PROVENANCE.md)
- [Original simulator MIT license](demo/LICENSE)
- [Live application documentation on `main`](https://github.com/autodesk-platform-services/forma-backup/tree/main/doc)

## License

This project is available under the [MIT License](LICENSE). Third-party attribution required by the upstream license
is recorded separately in `THIRD_PARTY_NOTICES.md` so the repository's existing `LICENSE` file can remain unchanged.

## Author

[Matt Racher](https://github.com/rachermatt), Autodesk Platform Services — author / maintainer.
