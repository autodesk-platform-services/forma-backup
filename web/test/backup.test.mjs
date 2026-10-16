import test from "node:test";
import assert from "node:assert/strict";
import { backupToDirectory, scanProjects, safePathSegment, MANIFEST_NAME, ROOT_MARKER_NAME } from "../src/backup.mjs";

function fsError(name) { return new DOMException(name, name); }
class MemoryFile {
  kind = "file";
  constructor(name, content = "") { this.name = name; this.bytes = new TextEncoder().encode(content); this.aborts = 0; }
  async getFile() { return new File([this.bytes], this.name); }
  async createWritable() {
    const owner = this;
    const chunks = [];
    return {
      async write(value) { chunks.push(typeof value === "string" ? new TextEncoder().encode(value) : new Uint8Array(value)); },
      async close() { owner.bytes = new Uint8Array(await new Blob(chunks).arrayBuffer()); },
      async abort() { owner.aborts++; },
    };
  }
}
class MemoryDirectory {
  kind = "directory";
  constructor(name = "root") { this.name = name; this.children = new Map(); }
  async *entries() { yield* this.children; }
  async getDirectoryHandle(name, { create = false } = {}) {
    let handle = this.children.get(name);
    if (!handle && create) { handle = new MemoryDirectory(name); this.children.set(name, handle); }
    if (!handle) throw fsError("NotFoundError");
    if (handle.kind !== "directory") throw fsError("TypeMismatchError");
    return handle;
  }
  async getFileHandle(name, { create = false } = {}) {
    let handle = this.children.get(name);
    if (!handle && create) { handle = new MemoryFile(name); this.children.set(name, handle); }
    if (!handle) throw fsError("NotFoundError");
    if (handle.kind !== "file") throw fsError("TypeMismatchError");
    return handle;
  }
  async removeEntry(name, { recursive = false } = {}) {
    const handle = this.children.get(name);
    if (!handle) throw fsError("NotFoundError");
    if (handle.kind === "directory" && handle.children.size && !recursive) throw fsError("InvalidModificationError");
    this.children.delete(name);
  }
}
const identity = { hubId: "b.hub", userId: "user", clientId: "app" };
const sample = (path = "Project/Files/plan.txt", content = "alpha") => ({ projectId: "p1", id: "item1", name: "plan.txt", path, versionId: "v1", version: 1, modifiedAt: "2026-01-01T00:00:00Z", size: new TextEncoder().encode(content).length, storageId: "urn:storage:item1" });
function makePlan(files = [sample()], projects = [{ id: "p1", name: "Project", path: "Project", complete: true }]) {
  return { hubId: identity.hubId, projects, files, folders: [{ projectId: "p1", path: "Project" }, { projectId: "p1", path: "Project/Files" }], errors: [], warnings: [] };
}
function downloadApi(content = "alpha") {
  let requests = 0;
  return {
    api: { async getDownloadUrl() { requests++; return { url: "https://bucket.s3.amazonaws.com/signed?secret=never-persist", size: new TextEncoder().encode(content).length }; } },
    fetchImpl: async (_url, options) => { assert.equal(options.credentials, "omit"); assert.equal(options.headers, undefined); assert.equal(options.redirect, "error"); return new Response(content); },
    get requests() { return requests; },
  };
}
async function textAt(root, path) {
  const parts = path.split("/");
  let parent = root;
  for (const part of parts.slice(0, -1)) parent = await parent.getDirectoryHandle(part);
  return (await (await parent.getFileHandle(parts.at(-1))).getFile()).text();
}
function snapshot(directory) {
  const copy = new MemoryDirectory(directory.name);
  for (const [name, handle] of directory.children) {
    if (handle.kind === "directory") copy.children.set(name, snapshot(handle));
    else { const file = new MemoryFile(name); file.bytes = handle.bytes.slice(); copy.children.set(name, file); }
  }
  return copy;
}

test("interrupted initial sync checkpoints files and retries pending commits after restart", async () => {
  const root = new MemoryDirectory();
  const network = downloadApi();
  const second = { ...sample("Project/Files/second.txt"), id: "item2" };
  let interrupted;
  await backupToDirectory({ ...network, plan: makePlan([sample(), second]), directory: root, identity,
    onProgress(event) { if (event.kind === "transferring" && event.file.id === "item2") interrupted = snapshot(root); },
  });
  const saved = JSON.parse(await textAt(interrupted, `sync/${MANIFEST_NAME}`));
  assert.equal(saved.complete, false);
  assert.equal(saved.files.find(file => file.id === "item1").pending, undefined);
  assert.equal(saved.files.find(file => file.id === "item2").pending, true);
  // Simulate process death after the second atomic payload commit but before its
  // completion checkpoint. Matching byte length alone must not trust this file.
  const files = await (await (await interrupted.getDirectoryHandle("sync")).getDirectoryHandle("Project")).getDirectoryHandle("Files");
  files.children.get("second.txt").bytes = new TextEncoder().encode("wrong");
  const retryNetwork = downloadApi();
  const retry = await backupToDirectory({ ...retryNetwork, plan: makePlan([sample(), second]), directory: interrupted, identity });
  assert.equal(retry.complete, true);
  assert.equal(retry.unchanged, 1);
  assert.equal(retry.downloaded, 1);
  assert.equal(await textAt(interrupted, "sync/Project/Files/second.txt"), "alpha");
});

test("scan traverses APS folders, sanitizes names, reports unsupported files as incomplete", async () => {
  const api = {
    async listTopFolders() { return [{ id: "root", name: "Project Files" }]; },
    async listFolderContents(_project, folder) {
      return folder === "root"
        ? { folders: [{ id: "a", name: "Design" }, { id: "b", name: "design" }], items: [{ ...sample(), name: "Bad?Name.txt" }, { id: "unsupported", name: "Model", size: null }] }
        : { folders: [], items: [] };
    },
  };
  const plan = await scanProjects(api, identity.hubId, [{ id: "p1", name: "Harbor Point" }]);
  assert.equal(plan.files.length, 1);
  assert.match(plan.files[0].path, /Bad_Name\.txt$/);
  assert.equal(plan.projects[0].complete, false);
  assert.equal(plan.warnings.length, 1);
  const design = plan.folders.filter((folder) => /[Dd]esign~/.test(folder.path));
  assert.equal(design.length, 2);
  assert.notEqual(design[0].path.toLowerCase(), design[1].path.toLowerCase());
});

test("scan records enumeration failure and rejects traversal/control path segments", async () => {
  for (const name of [".", "..", MANIFEST_NAME, ROOT_MARKER_NAME]) assert.throws(() => safePathSegment(name));
  assert.equal(safePathSegment("CON.txt"), "_CON.txt");
  const plan = await scanProjects({ async listTopFolders() { throw new Error("403 forbidden"); } }, identity.hubId, [{ id: "p1", name: "Project" }]);
  assert.equal(plan.projects[0].complete, false);
  assert.match(plan.errors[0].message, /403/);
});

test("unowned nonempty destination receives no writes", async () => {
  const root = new MemoryDirectory();
  root.children.set("notes.txt", new MemoryFile("notes.txt", "private"));
  const network = downloadApi();
  await assert.rejects(backupToDirectory({ ...network, plan: makePlan(), directory: root, identity }), /empty folder/);
  assert.deepEqual([...root.children.keys()], ["notes.txt"]);
  assert.equal(network.requests, 0);
});

test("initial sync downloads real bytes; second sync verifies and reuses local files", async () => {
  const root = new MemoryDirectory();
  const network = downloadApi();
  const first = await backupToDirectory({ ...network, plan: makePlan(), directory: root, identity });
  assert.equal(first.complete, true);
  assert.equal(first.downloaded, 1);
  assert.equal(first.bytesDownloaded, 5);
  assert.equal(await textAt(root, "sync/Project/Files/plan.txt"), "alpha");
  const second = await backupToDirectory({ ...network, plan: makePlan(), directory: root, identity });
  assert.equal(second.unchanged, 1);
  assert.equal(second.downloaded, 0);
  assert.equal(second.bytesReused, 5);
  assert.equal(network.requests, 1);
  const saved = await textAt(root, `sync/${MANIFEST_NAME}`);
  assert.equal(saved.includes("secret="), false);
  assert.equal(saved.includes("storageId"), false);
  assert.equal(saved.includes("FormaBackupWeb"), true);
});

test("ownership binds both Autodesk identity and APS application", async () => {
  const root = new MemoryDirectory();
  const network = downloadApi();
  await backupToDirectory({ ...network, plan: makePlan(), directory: root, identity });
  for (const change of [{ userId: "other-user" }, { clientId: "other-app" }]) {
    await assert.rejects(backupToDirectory({ ...network, plan: makePlan(), directory: root, identity: { ...identity, ...change } }), /belongs to another/);
  }
  assert.equal(network.requests, 1);
});

test("size mismatch aborts the writable and preserves previous bytes and manifest version", async () => {
  const root = new MemoryDirectory();
  const network = downloadApi();
  await backupToDirectory({ ...network, plan: makePlan(), directory: root, identity });
  const changed = { ...sample(), version: 2, versionId: "v2", size: 9 };
  const broken = { api: { async getDownloadUrl() { return { url: "https://bucket.s3.amazonaws.com/file", size: 9 }; } }, fetchImpl: async () => new Response("bad") };
  const run = await backupToDirectory({ ...broken, plan: makePlan([changed]), directory: root, identity, removeObsolete: true });
  assert.equal(run.complete, false);
  assert.equal(await textAt(root, "sync/Project/Files/plan.txt"), "alpha");
  assert.equal(run.manifest.files[0].version, 1);
  assert.match(run.errors[0].message, /size mismatch/i);
});

test("sync cleanup removes only tracked obsolete files and preserves untracked files", async () => {
  const root = new MemoryDirectory();
  const network = downloadApi();
  await backupToDirectory({ ...network, plan: makePlan(), directory: root, identity });
  const project = await (await root.getDirectoryHandle("sync")).getDirectoryHandle("Project");
  const files = await project.getDirectoryHandle("Files");
  files.children.set("personal.txt", new MemoryFile("personal.txt", "keep"));
  const run = await backupToDirectory({ ...network, plan: makePlan([]), directory: root, identity, removeObsolete: true });
  assert.equal(run.removed, 1);
  assert.equal(run.complete, true);
  assert.equal(await textAt(root, "sync/Project/Files/personal.txt"), "keep");
  assert.equal(files.children.has("plan.txt"), false);
});

test("failed or unselected projects retain tracked files during cleanup", async () => {
  for (const projects of [[{ id: "p1", name: "Project", path: "Project", complete: false }], [{ id: "p2", name: "Other", path: "Other", complete: true }]]) {
    const root = new MemoryDirectory();
    const network = downloadApi();
    await backupToDirectory({ ...network, plan: makePlan(), directory: root, identity });
    const run = await backupToDirectory({ ...network, plan: makePlan([], projects), directory: root, identity, removeObsolete: true });
    assert.equal(run.removed, 0);
    assert.equal(run.manifest.files.length, 1);
    assert.equal(await textAt(root, "sync/Project/Files/plan.txt"), "alpha");
  }
});

test("versioned backup copies unchanged files and retains only explicitly requested complete versions", async () => {
  const root = new MemoryDirectory();
  const network = downloadApi();
  const first = await backupToDirectory({ ...network, plan: makePlan(), directory: root, identity, mode: "versioned" });
  const second = await backupToDirectory({ ...network, plan: makePlan(), directory: root, identity, mode: "versioned", retention: 1 });
  assert.equal(first.downloaded, 1);
  assert.equal(second.copied, 1);
  assert.equal(network.requests, 1);
  assert.equal((await root.getDirectoryHandle("versions")).children.size, 1);
  assert.equal(await textAt(root, `${second.destinationName}/Project/Files/plan.txt`), "alpha");
});

test("retention keeps a prior version containing untracked local content", async () => {
  const root = new MemoryDirectory();
  const network = downloadApi();
  const first = await backupToDirectory({ ...network, plan: makePlan(), directory: root, identity, mode: "versioned" });
  const versions = await root.getDirectoryHandle("versions");
  const old = await versions.getDirectoryHandle(first.destinationName.split("/")[1]);
  old.children.set("personal.txt", new MemoryFile("personal.txt", "keep"));
  const second = await backupToDirectory({ ...network, plan: makePlan(), directory: root, identity, mode: "versioned", retention: 1 });
  assert.equal(versions.children.size, 2);
  assert.equal(second.warnings.length, 1);
  assert.equal(await textAt(root, `${first.destinationName}/personal.txt`), "keep");
});

test("untracked target file cannot be overwritten by a new backup item", async () => {
  const root = new MemoryDirectory();
  const network = downloadApi();
  await backupToDirectory({ ...network, plan: makePlan([]), directory: root, identity });
  const files = await (await (await root.getDirectoryHandle("sync")).getDirectoryHandle("Project")).getDirectoryHandle("Files");
  files.children.set("plan.txt", new MemoryFile("plan.txt", "local"));
  const run = await backupToDirectory({ ...network, plan: makePlan(), directory: root, identity });
  assert.equal(run.complete, false);
  assert.equal(network.requests, 0);
  assert.equal(await textAt(root, "sync/Project/Files/plan.txt"), "local");
});

test("already cancelled backup does not create a marker or start downloads", async () => {
  const root = new MemoryDirectory();
  const network = downloadApi();
  const controller = new AbortController();
  controller.abort();
  await assert.rejects(backupToDirectory({ ...network, plan: makePlan(), directory: root, identity, signal: controller.signal }), { name: "AbortError" });
  assert.equal(root.children.size, 0);
  assert.equal(network.requests, 0);
});

test("project directory names stay stable across duplicate names and project filters", async () => {
  const api = { async listTopFolders() { return []; } };
  const all = await scanProjects(api, identity.hubId, [{ id: "p1", name: "Project" }, { id: "p2", name: "Project" }]);
  const filtered = await scanProjects(api, identity.hubId, [{ id: "p1", name: "Project" }]);
  assert.equal(all.projects[0].path, filtered.projects[0].path);
  assert.notEqual(all.projects[0].path, all.projects[1].path);
});

test("an owned root cannot adopt a nonempty sync folder without a manifest", async () => {
  const root = new MemoryDirectory();
  const network = downloadApi();
  await backupToDirectory({ ...network, plan: makePlan([]), directory: root, identity });
  const sync = await root.getDirectoryHandle("sync");
  await sync.removeEntry(MANIFEST_NAME);
  const before = [...sync.children.keys()];
  await assert.rejects(backupToDirectory({ ...network, plan: makePlan(), directory: root, identity }), /no matching browser backup manifest/);
  assert.deepEqual([...sync.children.keys()], before);
  assert.equal(network.requests, 0);
});

test("a failed first download removes only its newly created empty target, allowing retry", async () => {
  const root = new MemoryDirectory();
  const network = downloadApi();
  const broken = await backupToDirectory({ api: network.api, fetchImpl: async () => new Response("bad"), plan: makePlan(), directory: root, identity });
  assert.equal(broken.complete, false);
  const files = await (await (await root.getDirectoryHandle("sync")).getDirectoryHandle("Project")).getDirectoryHandle("Files");
  assert.equal(files.children.has("plan.txt"), false);
  const retried = await backupToDirectory({ ...network, plan: makePlan(), directory: root, identity });
  assert.equal(retried.complete, true);
  assert.equal(retried.downloaded, 1);
});

test("colliding destination paths are rejected before any root writes", async () => {
  for (const second of [sample("project/files/PLAN.txt"), sample("Project")]) {
    const root = new MemoryDirectory();
    const network = downloadApi();
    await assert.rejects(backupToDirectory({ ...network, plan: makePlan([sample(), { ...second, id: "item2" }]), directory: root, identity }), /collid|same destination|blocks/);
    assert.equal(root.children.size, 0);
  }
});

test("a signed URL outside Autodesk storage hosts is rejected without fetching", async () => {
  const root = new MemoryDirectory();
  let requests = 0;
  const run = await backupToDirectory({ api: { async getDownloadUrl() { return { url: "https://attacker.example/file" }; } }, fetchImpl: async () => { requests++; return new Response("alpha"); }, plan: makePlan(), directory: root, identity });
  assert.equal(run.complete, false);
  assert.equal(requests, 0);
  assert.match(run.errors[0].message, /unsupported download host/);
});

test("download failure prevents pruning other missing files in the same project", async () => {
  const root = new MemoryDirectory();
  const network = downloadApi();
  await backupToDirectory({ ...network, plan: makePlan(), directory: root, identity });
  const newFile = { ...sample("Project/Files/new.txt"), id: "item2" };
  const run = await backupToDirectory({ api: network.api, fetchImpl: async () => new Response("bad"), plan: makePlan([newFile]), directory: root, identity, removeObsolete: true });
  assert.equal(run.complete, false);
  assert.equal(run.removed, 0);
  assert.equal(await textAt(root, "sync/Project/Files/plan.txt"), "alpha");
});

test("an incomplete versioned run retains prior complete snapshots", async () => {
  const root = new MemoryDirectory();
  const network = downloadApi();
  const first = await backupToDirectory({ ...network, plan: makePlan(), directory: root, identity, mode: "versioned" });
  const next = { ...sample(), versionId: "v2", version: 2 };
  const run = await backupToDirectory({ api: network.api, fetchImpl: async () => new Response("bad"), plan: makePlan([next]), directory: root, identity, mode: "versioned", retention: 1 });
  assert.equal(run.complete, false);
  assert.equal((await root.getDirectoryHandle("versions")).children.size, 2);
  assert.equal(await textAt(root, `${first.destinationName}/Project/Files/plan.txt`), "alpha");
});
