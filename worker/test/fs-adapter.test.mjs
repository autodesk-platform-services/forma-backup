import test from "node:test";
import assert from "node:assert/strict";
import { mkdtemp, readFile, writeFile, readdir, mkdir, realpath, rm, symlink, rename } from "node:fs/promises";
import { tmpdir } from "node:os";
import path from "node:path";
import { createDirectoryHandle } from "../fs-adapter.mjs";
import { backupToDirectory, scanProjects, MANIFEST_NAME } from "../../web/src/backup.mjs";

async function sandbox(t) {
  const root = await mkdtemp(path.join(await realpath(tmpdir()), "forma-fsa-"));
  t.after(() => rm(root, { recursive: true, force: true }));
  return root;
}

test("writes atomically and abort preserves the previous file", async (t) => {
  const location = await sandbox(t);
  await writeFile(path.join(location, "drawing.txt"), "original");
  const root = await createDirectoryHandle(location);
  const entry = await root.getFileHandle("drawing.txt");
  const writable = await entry.createWritable();
  await writable.write("replacement");
  assert.equal(await readFile(path.join(location, "drawing.txt"), "utf8"), "original");
  await writable.abort();
  assert.equal(await readFile(path.join(location, "drawing.txt"), "utf8"), "original");
  assert.deepEqual(await readdir(location), ["drawing.txt"]);
  const committed = await entry.createWritable();
  await committed.write("first ");
  await committed.write(new TextEncoder().encode("second"));
  await committed.close();
  assert.equal(await (await entry.getFile()).text(), "first second");
  assert.deepEqual(await readdir(location), ["drawing.txt"]);
});

test("streams binary files without decoding or modifying bytes", async (t) => {
  const location = await sandbox(t);
  const root = await createDirectoryHandle(location);
  const expected = Uint8Array.from({ length: 300_001 }, (_, index) => index % 251);
  const entry = await root.getFileHandle("model.bin", { create: true });
  const writable = await entry.createWritable();
  await writable.write(expected.subarray(0, 17));
  await writable.write(expected.subarray(17));
  await writable.close();
  const file = await entry.getFile();
  assert.equal(file.size, expected.length);
  const bytes = new Uint8Array(await new Response(file.stream()).arrayBuffer());
  assert.deepEqual(bytes, expected);
});

test("enumerates directory handles and removes only files or empty directories", async (t) => {
  const location = await sandbox(t);
  const root = await createDirectoryHandle(location);
  const folder = await root.getDirectoryHandle("project", { create: true });
  await folder.getFileHandle("spec.txt", { create: true });
  const entries = [];
  for await (const [name, entry] of root.entries()) entries.push([name, entry.kind]);
  assert.deepEqual(entries, [["project", "directory"]]);
  await assert.rejects(root.removeEntry("project"), { name: "InvalidModificationError" });
  await assert.rejects(root.removeEntry("project", { recursive: true }), { name: "NotAllowedError" });
  await folder.removeEntry("spec.txt");
  await root.removeEntry("project");
  assert.deepEqual(await readdir(location), []);
  await assert.rejects(root.getFileHandle("missing"), { name: "NotFoundError" });
});

test("rejects symlink roots, ancestors, entries and targets", async (t) => {
  const location = await sandbox(t);
  const actual = path.join(location, "actual");
  await mkdir(actual);
  await writeFile(path.join(actual, "secret.txt"), "do not change");
  await symlink(actual, path.join(location, "link"));
  await assert.rejects(createDirectoryHandle(path.join(location, "link")), { name: "NotAllowedError" });
  await assert.rejects(createDirectoryHandle(path.join(location, "link", "new")), { name: "NotAllowedError" });
  const root = await createDirectoryHandle(actual);
  await symlink(path.join(actual, "secret.txt"), path.join(actual, "linked.txt"));
  await assert.rejects(root.getFileHandle("linked.txt"), { name: "NotAllowedError" });
  await assert.rejects(root.getFileHandle("linked.txt", { create: true }), { name: "NotAllowedError" });
  await assert.rejects(root.removeEntry("linked.txt"), { name: "NotAllowedError" });
  await assert.rejects(async () => { for await (const entry of root.entries()) void entry; }, { name: "NotAllowedError" });
  assert.equal(await readFile(path.join(actual, "secret.txt"), "utf8"), "do not change");
});

test("rejects traversal names and filesystem root destinations", async (t) => {
  const location = await sandbox(t);
  const root = await createDirectoryHandle(location);
  for (const name of ["", ".", "..", "../outside", "nested/file", "nested\\file", "/absolute", "bad\0name"]) {
    await assert.rejects(root.getFileHandle(name, { create: true }));
    await assert.rejects(root.getDirectoryHandle(name, { create: true }));
    await assert.rejects(root.removeEntry(name));
  }
  await assert.rejects(createDirectoryHandle(path.parse(location).root), { name: "NotAllowedError" });
  await assert.rejects(createDirectoryHandle(path.join(location, "missing"), { create: false }), { name: "NotFoundError" });
  assert.deepEqual(await readdir(location), []);
});

test("rejects a destination replaced with a symlink during an atomic write", async (t) => {
  const location = await sandbox(t);
  await writeFile(path.join(location, "file.txt"), "old");
  await writeFile(path.join(location, "foreign.txt"), "foreign");
  const root = await createDirectoryHandle(location);
  const writable = await (await root.getFileHandle("file.txt")).createWritable();
  await writable.write("new");
  await rename(path.join(location, "file.txt"), path.join(location, "saved.txt"));
  await symlink(path.join(location, "foreign.txt"), path.join(location, "file.txt"));
  await assert.rejects(writable.close(), { name: "NotAllowedError" });
  assert.equal(await readFile(path.join(location, "foreign.txt"), "utf8"), "foreign");
  assert.equal((await readdir(location)).some((name) => name.startsWith(".forma-backup-write-")), false);
});

test("rejects replaced parent directories through existing handles", async (t) => {
  const location = await sandbox(t);
  const root = await createDirectoryHandle(location);
  const folder = await root.getDirectoryHandle("project", { create: true });
  await rename(path.join(location, "project"), path.join(location, "saved"));
  await mkdir(path.join(location, "project"));
  await assert.rejects(folder.getFileHandle("file.txt", { create: true }), { name: "NotAllowedError" });
  assert.deepEqual(await readdir(path.join(location, "project")), []);
});

test("shared backup engine completes initial, unchanged, and modified syncs through the real filesystem adapter", async (t) => {
  const location = await sandbox(t);
  const identity = { hubId: "b.integration-hub", userId: "integration-user", clientId: "integration-app" };
  let version = 1;
  let signedRequests = 0;
  let downloads = 0;
  const bytes = (item) => new TextEncoder().encode(item === "plan" ? "drawing bytes" : `specification version ${version}`);
  const api = {
    async listTopFolders(hubId, projectId) {
      assert.equal(hubId, identity.hubId);
      assert.equal(projectId, "project-1");
      return [{ id: "folder-1", name: "Project Files" }];
    },
    async listFolderContents() {
      return { folders: [], items: ["plan", "spec"].map((id) => ({
        id, name: `${id}.txt`, storageId: `urn:storage:${id}`, size: bytes(id).length,
        version: id === "plan" ? 1 : version, versionId: `${id}-v${id === "plan" ? 1 : version}`,
        modifiedAt: id === "plan" ? "2026-01-01T00:00:00Z" : `2026-01-0${version}T00:00:00Z`,
      })) };
    },
    async getDownloadUrl(storageId) {
      signedRequests++;
      const id = storageId.split(":").at(-1);
      return { url: `https://integration-bucket.s3.amazonaws.com/${id}?signature=transient`, size: bytes(id).length };
    },
  };
  const fetchImpl = async (url, options) => {
    downloads++;
    assert.equal(options.credentials, "omit");
    assert.equal(options.redirect, "error");
    const content = bytes(new URL(url).pathname.slice(1));
    return new Response(new ReadableStream({
      start(controller) {
        controller.enqueue(content.subarray(0, 3));
        controller.enqueue(content.subarray(3));
        controller.close();
      },
    }));
  };
  const run = async () => {
    const plan = await scanProjects(api, identity.hubId, [{ id: "project-1", name: "Harbor Point" }]);
    const result = await backupToDirectory({ api, plan, identity, directory: await createDirectoryHandle(location), fetchImpl });
    assert.equal(result.complete, true, JSON.stringify(result.errors));
    return result;
  };
  const initial = await run();
  assert.equal(initial.downloaded, 2);
  assert.equal(initial.unchanged, 0);
  const unchanged = await run();
  assert.equal(unchanged.downloaded, 0);
  assert.equal(unchanged.unchanged, 2);
  assert.equal(downloads, 2);
  version = 2;
  const modified = await run();
  assert.equal(modified.downloaded, 1);
  assert.equal(modified.unchanged, 1);
  assert.equal(downloads, 3);
  assert.equal(signedRequests, 3);
  const spec = modified.manifest.files.find((file) => file.id === "spec");
  assert.equal(await readFile(path.join(location, "sync", spec.path), "utf8"), "specification version 2");
  const manifest = JSON.parse(await readFile(path.join(location, "sync", MANIFEST_NAME), "utf8"));
  assert.equal(manifest.complete, true);
  assert.equal(manifest.files.find((file) => file.id === "spec").version, 2);
  assert.equal(JSON.stringify(manifest).includes("signature=transient"), false);
});
