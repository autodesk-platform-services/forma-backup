import { validateSignedDownloadUrl } from "./aps.mjs";

/** Browser backup engine. All sources are supplied by the live APS adapter. */
export const MANIFEST_NAME = "FormaBackupWebManifest.json";
export const ROOT_MARKER_NAME = ".forma-backup-web-root.json";
const TOOL_MARKER = "FormaBackupWeb";
const ROOT_MARKER = "FormaBackupWebRoot";
const RESERVED = new Set([MANIFEST_NAME.toLowerCase(), ROOT_MARKER_NAME, "backupmanifest.json", ".forma-backup.lock"]);
const WINDOWS_RESERVED = /^(con|prn|aux|nul|com[1-9]|lpt[1-9])(?:\.|$)/i;

function assertActive(signal) {
  if (signal?.aborted) throw signal.reason instanceof Error ? signal.reason : new DOMException("Backup cancelled.", "AbortError");
}
function failure(error) { return error?.message || String(error); }
function uuid() { return globalThis.crypto?.randomUUID?.() || `${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 14)}`; }
function key(value) { return String(value).normalize("NFC").toLowerCase(); }
function hash(value) {
  let result = 2166136261;
  for (const character of String(value)) result = Math.imul(result ^ character.codePointAt(0), 16777619);
  return (result >>> 0).toString(16).padStart(8, "0");
}

/** Sanitize a single name; path/control names never become writable targets. */
export function safePathSegment(value) {
  const original = String(value ?? "").normalize("NFC");
  if (!original.trim() || original === "." || original === "..") throw new Error("A file or folder has an invalid name.");
  let name = original.replace(/[\u0000-\u001f\u007f<>:"/\\|?*]/g, "_").replace(/[ .]+$/g, "");
  if (!name || name === "." || name === ".." || RESERVED.has(key(name))) throw new Error(`Reserved backup control name: ${original}`);
  if (WINDOWS_RESERVED.test(name)) name = `_${name}`;
  if (name.length > 180) name = `${name.slice(0, 160)}~${hash(original)}`;
  return name;
}

function checkedSegments(path) {
  if (typeof path !== "string" || !path || path.startsWith("/") || path.includes("\\")) throw new Error("Invalid relative backup path.");
  const segments = path.split("/");
  for (const segment of segments) if (safePathSegment(segment) !== segment) throw new Error("Unsafe relative backup path.");
  return segments;
}

function allocateNames(entries) {
  const prepared = entries.map((entry) => ({ entry, name: safePathSegment(entry.name), id: String(entry.id) }));
  const counts = new Map();
  for (const item of prepared) counts.set(key(item.name), (counts.get(key(item.name)) || 0) + 1);
  const used = new Set();
  return prepared.sort((a, b) => a.id.localeCompare(b.id)).map((item) => {
    let name = item.name;
    if (counts.get(key(name)) > 1) name = `${name.slice(0, 160)}~${hash(item.id)}`;
    let candidate = name;
    let suffix = 1;
    while (used.has(key(candidate))) candidate = `${name}~${suffix++}`;
    used.add(key(candidate));
    return { ...item.entry, safeName: candidate };
  });
}

/** Enumerate real projects without writing to a local destination. */
export async function scanProjects(api, hub, projects, { signal, onProgress = () => {} } = {}) {
  const hubId = typeof hub === "string" ? hub : hub.id;
  const plan = { hubId, projects: [], files: [], folders: [], errors: [], warnings: [] };
  // Project directories remain stable when selection changes or projects share a name.
  const namedProjects = projects.map((project) => ({ ...project, safeName: `${safePathSegment(project.name).slice(0, 160)}~${hash(project.id)}` }));
  for (const project of namedProjects) {
    assertActive(signal);
    const result = { id: project.id, name: project.name, path: project.safeName, complete: true, error: null, files: [], folders: [] };
    plan.projects.push(result);
    const reportError = (message, warning = false) => {
      result.complete = false;
      result.error = result.error ? `${result.error}; ${message}` : message;
      const entry = { projectId: project.id, message };
      plan.errors.push(entry);
      if (warning) plan.warnings.push(entry);
      onProgress({ phase: "scan", kind: warning ? "warning" : "error", message, projectId: project.id });
    };
    const addFolder = (id, path) => {
      const folder = { projectId: project.id, id, path };
      result.folders.push(folder);
      plan.folders.push(folder);
    };
    addFolder(null, result.path);
    onProgress({ phase: "scan", kind: "project", message: `Scanning ${project.name}`, projectId: project.id });
    try {
      const roots = allocateNames(await api.listTopFolders(hubId, project.id, { signal }));
      const queue = roots.map((folder) => ({ ...folder, path: `${result.path}/${folder.safeName}` }));
      const visited = new Set();
      while (queue.length) {
        assertActive(signal);
        const folder = queue.shift();
        if (visited.has(folder.id)) { reportError(`Repeated folder reference in ${project.name}: ${folder.name}`); continue; }
        visited.add(folder.id);
        addFolder(folder.id, folder.path);
        try {
          const contents = await api.listFolderContents(project.id, folder.id, { signal });
          const children = allocateNames([
            ...(contents.folders || []).map((entry) => ({ ...entry, entryType: "folder" })),
            ...(contents.items || []).map((entry) => ({ ...entry, entryType: "file" })),
          ]);
          for (const child of children) {
            const path = `${folder.path}/${child.safeName}`;
            if (child.entryType === "folder") { queue.push({ ...child, path }); continue; }
            if (!child.storageId || !Number.isSafeInteger(child.size) || child.size < 0) {
              reportError(`Skipped ${path}: ${!child.storageId ? "no downloadable storage object" : "file size is unavailable"}.`, true);
              continue;
            }
            const file = { projectId: project.id, id: child.id, name: child.name, path, versionId: child.versionId ?? null, version: child.version ?? null, modifiedAt: child.modifiedAt ?? null, size: child.size, storageId: child.storageId };
            result.files.push(file);
            plan.files.push(file);
            onProgress({ phase: "scan", kind: "file", message: path, file, total: plan.files.length });
          }
        } catch (error) {
          if (signal?.aborted) throw error;
          reportError(`Could not enumerate ${folder.path}: ${failure(error)}`);
        }
      }
    } catch (error) {
      if (signal?.aborted) throw error;
      reportError(`Could not enumerate ${project.name}: ${failure(error)}`);
    }
  }
  return plan;
}

async function entries(directory) {
  const result = [];
  for await (const entry of directory.entries()) result.push(entry);
  return result;
}
async function readJson(directory, name) {
  try { return JSON.parse(await (await directory.getFileHandle(name)).getFile().then((file) => file.text())); }
  catch (error) { if (error?.name === "NotFoundError") return null; throw error; }
}
async function writeJson(directory, name, value) {
  const handle = await directory.getFileHandle(name, { create: true });
  const writable = await handle.createWritable();
  try { await writable.write(JSON.stringify(value, null, 2)); await writable.close(); }
  catch (error) { await writable.abort().catch(() => {}); throw error; }
}
function sameIdentity(a, b) { return ["hubId", "userId", "clientId"].every((field) => typeof a?.[field] === "string" && a[field] && a[field] === b?.[field]); }
async function ownRoot(directory, identity) {
  if (!["hubId", "userId", "clientId"].every((field) => typeof identity?.[field] === "string" && identity[field])) throw new Error("A hub, Autodesk user, and APS application identity are required.");
  let marker = await readJson(directory, ROOT_MARKER_NAME);
  if (!marker) {
    if ((await entries(directory)).length) throw new Error("Choose an empty folder. This destination has no Forma Backup web ownership marker.");
    marker = { toolMarker: ROOT_MARKER, schemaVersion: 1, rootId: uuid(), identity, createdAt: new Date().toISOString() };
    await writeJson(directory, ROOT_MARKER_NAME, marker);
  }
  if (marker.toolMarker !== ROOT_MARKER || marker.schemaVersion !== 1 || !marker.rootId || !sameIdentity(marker.identity, identity)) throw new Error("This backup folder belongs to another hub, Autodesk user, or APS application.");
  return marker;
}

function validateManifest(manifest, marker) {
  if (!manifest) return null;
  if (manifest.toolMarker !== TOOL_MARKER || manifest.schemaVersion !== 1 || manifest.rootId !== marker.rootId || !sameIdentity(manifest.identity, marker.identity) || !Array.isArray(manifest.files) || !Array.isArray(manifest.folders)) throw new Error("The browser backup manifest does not match this destination.");
  const paths = new Set();
  for (const file of manifest.files) {
    checkedSegments(file.path);
    if (!file.projectId || !file.id || !Number.isSafeInteger(file.size) || file.size < 0 || paths.has(key(file.path))) throw new Error("Invalid file metadata in browser backup manifest.");
    paths.add(key(file.path));
  }
  for (const folder of manifest.folders) checkedSegments(typeof folder === "string" ? folder : folder.path);
  return manifest;
}
async function parentDirectory(directory, path, create = false) {
  const segments = checkedSegments(path);
  const name = segments.pop();
  let parent = directory;
  for (const segment of segments) parent = await parent.getDirectoryHandle(segment, { create });
  return { parent, name };
}
async function fileAt(directory, path) {
  try {
    const { parent, name } = await parentDirectory(directory, path);
    return await (await parent.getFileHandle(name)).getFile();
  } catch (error) { if (error?.name === "NotFoundError") return null; throw error; }
}
async function ensureFolder(directory, path) {
  let result = directory;
  for (const segment of checkedSegments(path)) result = await result.getDirectoryHandle(segment, { create: true });
  return result;
}
function equivalent(a, b) {
  return !!a && !a.pending && ["id", "versionId", "version", "modifiedAt", "size"].every((field) => (a[field] ?? null) === (b[field] ?? null));
}
function manifestFile(file) {
  const { projectId, id, path, versionId, version, modifiedAt, size } = file;
  return { projectId, id, path, versionId: versionId ?? null, version: version ?? null, modifiedAt: modifiedAt ?? null, size };
}

function validatePlan(plan) {
  if (!Array.isArray(plan.projects) || !Array.isArray(plan.files) || !Array.isArray(plan.folders)) throw new Error("A complete project scan is required.");
  const projectIds = new Set(plan.projects.map((project) => project.id));
  if (projectIds.size !== plan.projects.length) throw new Error("The scan contains duplicate projects.");
  const files = new Set();
  const folders = new Set();
  for (const file of plan.files) {
    checkedSegments(file.path);
    const path = key(file.path);
    if (files.has(path)) throw new Error("The scan contains colliding file paths. No destination was changed.");
    if (!projectIds.has(file.projectId) || !file.id || !file.storageId || !Number.isSafeInteger(file.size) || file.size < 0) throw new Error("The scan contains incomplete file metadata.");
    files.add(path);
  }
  for (const folder of plan.folders) {
    const path = typeof folder === "string" ? folder : folder.path;
    checkedSegments(path);
    folders.add(key(path));
  }
  for (const path of [...files, ...folders]) {
    if (folders.has(path) && files.has(path)) throw new Error("A scanned file and folder have the same destination path.");
    const parts = path.split("/");
    while (parts.length > 1) {
      parts.pop();
      if (files.has(parts.join("/"))) throw new Error("A scanned file blocks a required destination directory.");
    }
  }
}

/** Stream bytes to an FSA writable. Aborting preserves an existing local file. */
export async function downloadToWritable({ response, writable, expectedSize, signal, onBytes = () => {} }) {
  let reader;
  let count = 0;
  try {
    if (!response.body?.getReader) throw new Error("This browser cannot stream the file response.");
    reader = response.body.getReader();
    while (true) {
      assertActive(signal);
      const { done, value } = await reader.read();
      if (done) break;
      count += value.byteLength;
      if (count > expectedSize) throw new Error("Downloaded file exceeds its APS metadata size.");
      await writable.write(value);
      onBytes(count);
    }
    assertActive(signal);
    if (count !== expectedSize) throw new Error(`File size mismatch: expected ${expectedSize} bytes, received ${count}.`);
    await writable.close();
    return count;
  } catch (error) {
    await reader?.cancel().catch(() => {});
    await writable.abort().catch(() => {});
    throw error;
  } finally { reader?.releaseLock(); }
}

async function copyFile(source, directory, path, size, signal) {
  const { parent, name } = await parentDirectory(directory, path, true);
  const writable = await (await parent.getFileHandle(name, { create: true })).createWritable();
  return downloadToWritable({ response: { body: source.stream() }, writable, expectedSize: size, signal });
}
async function listVersions(versions, marker) {
  const result = [];
  for (const [name, handle] of await entries(versions)) {
    if (handle.kind !== "directory") continue;
    try {
      const manifest = validateManifest(await readJson(handle, MANIFEST_NAME), marker);
      if (manifest?.complete && manifest.mode === "versioned" && manifest.destinationName === `versions/${name}`) result.push({ name, directory: handle, manifest });
    } catch { /* Foreign, legacy, or invalid directories are never reused or removed. */ }
  }
  return result.sort((a, b) => String(b.manifest.createdAt).localeCompare(String(a.manifest.createdAt)) || b.name.localeCompare(a.name));
}

async function removeOwnedVersion(versions, version, signal) {
  const allowedFiles = new Set([MANIFEST_NAME, ...version.manifest.files.map((file) => file.path)]);
  const allowedFolders = new Set(version.manifest.folders.map((folder) => typeof folder === "string" ? folder : folder.path));
  for (const path of version.manifest.files.map((file) => file.path)) {
    const parts = path.split("/");
    while (parts.length > 1) { parts.pop(); allowedFolders.add(parts.join("/")); }
  }
  const files = [];
  const folders = [];
  const walk = async (directory, prefix = "") => {
    for (const [name, handle] of await entries(directory)) {
      const path = prefix ? `${prefix}/${name}` : name;
      if (handle.kind === "file") {
        if (!allowedFiles.has(path)) return false;
        files.push({ parent: directory, name });
      } else {
        if (!allowedFolders.has(path) || !await walk(handle, path)) return false;
        folders.push({ parent: directory, name });
      }
    }
    return true;
  };
  if (!await walk(version.directory)) return false;
  for (const entry of [...files, ...folders]) { assertActive(signal); await entry.parent.removeEntry(entry.name); }
  await versions.removeEntry(version.name);
  return true;
}

/** Run a live browser backup into an explicitly selected local directory. */
export async function backupToDirectory({ api, plan, directory, identity, mode = "sync", retention, forceFull = false, removeObsolete = false, signal, onProgress = () => {}, fetchImpl = globalThis.fetch }) {
  assertActive(signal);
  if (!["sync", "versioned"].includes(mode)) throw new Error("Choose sync or versioned backup mode.");
  if (plan.hubId !== identity.hubId) throw new Error("The selected hub does not match the scan.");
  if (retention !== undefined && retention !== null && (!Number.isInteger(retention) || retention < 1)) throw new Error("Retention must be a positive whole number, or omitted to keep all versions.");
  validatePlan(plan);
  const marker = await ownRoot(directory, identity);
  const createdAt = new Date().toISOString();
  const run = { id: uuid(), complete: false, downloaded: 0, unchanged: 0, copied: 0, removed: 0, bytesDownloaded: 0, bytesReused: 0, errors: [...(plan.errors || [])], warnings: [...(plan.warnings || [])], mode, destinationName: "sync", manifest: null };
  let destination;
  let previous;
  let previousDirectory;
  let versions;
  if (mode === "sync") {
    destination = await directory.getDirectoryHandle("sync", { create: true });
    previous = validateManifest(await readJson(destination, MANIFEST_NAME), marker);
    if (!previous && (await entries(destination)).length) throw new Error("The sync directory is not empty and has no matching browser backup manifest. Choose a new empty destination.");
    if (previous && previous.mode !== "sync") throw new Error("Invalid manifest mode in the sync directory.");
    previousDirectory = destination;
  } else {
    versions = await directory.getDirectoryHandle("versions", { create: true });
    const prior = (await listVersions(versions, marker))[0];
    previous = prior?.manifest;
    previousDirectory = prior?.directory;
    const name = `${createdAt.replace(/[:.]/g, "-")}~${run.id.slice(0, 8)}`;
    destination = await versions.getDirectoryHandle(name, { create: true });
    run.destinationName = `versions/${name}`;
  }
  const previousFiles = new Map((previous?.files || []).map((file) => [file.path, file]));
  const manifestFiles = new Map(mode === "sync" ? previousFiles : []);
  const manifestFolders = new Map((mode === "sync" ? previous?.folders || [] : []).map((folder) => [typeof folder === "string" ? folder : folder.path, typeof folder === "string" ? { path: folder } : folder]));
  const projectFailures = new Set(plan.projects.filter((project) => !project.complete).map((project) => project.id));
  const checkpoint = async (complete = false) => {
    run.manifest = { toolMarker: TOOL_MARKER, schemaVersion: 1, rootId: marker.rootId, identity: { ...identity }, runId: run.id, createdAt, complete, mode, destinationName: run.destinationName, projects: plan.projects.map(({ id, name, path, complete }) => ({ id, name, path, complete: complete && !projectFailures.has(id) })), files: [...manifestFiles.values()], folders: [...manifestFolders.values()], errors: run.errors };
    await writeJson(destination, MANIFEST_NAME, run.manifest);
  };
  // Establish ownership before creating payloads. Pending write intents allow a
  // restart to safely retry a file committed just before a process interruption.
  await checkpoint();
  let completed = 0;
  for (const folder of plan.folders) {
    try {
      assertActive(signal);
      const item = typeof folder === "string" ? { path: folder } : folder;
      await ensureFolder(destination, item.path);
      manifestFolders.set(item.path, item);
    } catch (error) {
      if (signal?.aborted) break;
      projectFailures.add(folder.projectId);
      run.errors.push({ projectId: folder.projectId, message: `Could not create ${folder.path}: ${failure(error)}` });
    }
  }
  for (const file of plan.files) {
    if (signal?.aborted) break;
    let createdTarget;
    let priorEntry;
    let committed = false;
    try {
      assertActive(signal);
      const old = previousFiles.get(file.path);
      priorEntry = manifestFiles.get(file.path);
      const existing = mode === "sync" ? await fileAt(destination, file.path) : null;
      if (old && old.projectId !== file.projectId) throw new Error("This path is already tracked for another project. Choose a new destination or restore the original project directory names.");
      if (existing && !old) throw new Error("A local file exists here but is not tracked by this backup. Move it before retrying.");
      let kind;
      if (!forceFull && equivalent(old, file)) {
        const reusable = mode === "sync" ? existing : await fileAt(previousDirectory, file.path);
        if (reusable?.size === file.size) {
          if (mode === "sync") { run.unchanged++; kind = "unchanged"; }
          else {
            manifestFiles.set(file.path, { ...manifestFile(file), pending: true });
            await checkpoint();
            await copyFile(reusable, destination, file.path, file.size, signal);
            committed = true;
            run.copied++; kind = "copied";
          }
          run.bytesReused += file.size;
        }
      }
      if (!kind) {
        const signed = await api.getDownloadUrl(file.storageId, { signal });
        const url = validateSignedDownloadUrl(signed.url);
        if (signed.size != null && signed.size !== file.size) throw new Error("The remote file changed after scanning. Scan again before backing up.");
        const response = await fetchImpl(url, { signal, credentials: "omit", cache: "no-store", referrerPolicy: "no-referrer", redirect: "error" });
        if (!response.ok) throw new Error(`Download failed (HTTP ${response.status}).`);
        manifestFiles.set(file.path, { ...manifestFile(file), pending: true });
        await checkpoint();
        const { parent, name } = await parentDirectory(destination, file.path, true);
        const handle = await parent.getFileHandle(name, { create: true });
        if (!existing) createdTarget = { parent, name, handle };
        const writable = await handle.createWritable();
        const bytes = await downloadToWritable({ response, writable, expectedSize: file.size, signal, onBytes: (loaded) => onProgress({ phase: "backup", kind: "transferring", message: file.path, file, loaded, totalBytes: file.size, completed, total: plan.files.length }) });
        committed = true;
        run.downloaded++;
        run.bytesDownloaded += bytes;
        kind = "downloaded";
      }
      manifestFiles.set(file.path, manifestFile(file));
      if (kind !== "unchanged") await checkpoint();
      completed++;
      onProgress({ phase: "backup", kind, message: file.path, file, completed, total: plan.files.length });
    } catch (error) {
      if (!committed) {
        if (priorEntry) manifestFiles.set(file.path, priorEntry);
        else manifestFiles.delete(file.path);
      } else {
        // A committed payload without a completed checkpoint must be downloaded
        // again, never trusted solely because the local byte length matches.
        manifestFiles.set(file.path, { ...manifestFile(file), pending: true });
      }
      // getFileHandle(create:true) can leave a zero-byte entry after aborting a
      // first download. Only remove a file created by this attempt, still empty.
      if (createdTarget) {
        try { if ((await createdTarget.handle.getFile()).size === 0) await createdTarget.parent.removeEntry(createdTarget.name); }
        catch { /* Preserve any local content if its state cannot be verified. */ }
      }
      projectFailures.add(file.projectId);
      const message = `${file.path}: ${failure(error)}`;
      run.errors.push({ projectId: file.projectId, message });
      onProgress({ phase: "backup", kind: "error", message, file, completed, total: plan.files.length });
      if (signal?.aborted) break;
    }
  }
  if (signal?.aborted) { run.aborted = true; run.errors.push({ message: "Backup cancelled. Existing complete backup versions were retained." }); }
  if (mode === "sync" && removeObsolete && !signal?.aborted) {
    const selected = new Set(plan.projects.filter((project) => project.complete && !projectFailures.has(project.id)).map((project) => project.id));
    const currentPaths = new Set(plan.files.map((file) => file.path));
    for (const old of previous?.files || []) {
      if (!selected.has(old.projectId) || currentPaths.has(old.path)) continue;
      try {
        assertActive(signal);
        const { parent, name } = await parentDirectory(destination, old.path);
        // A directory replacing a previously tracked file is local content.
        await parent.getFileHandle(name);
        await parent.removeEntry(name);
        manifestFiles.delete(old.path);
        run.removed++;
        onProgress({ phase: "cleanup", kind: "removed", message: old.path, file: old });
      } catch (error) {
        if (error?.name === "NotFoundError") { manifestFiles.delete(old.path); continue; }
        run.errors.push({ projectId: old.projectId, message: `Could not remove ${old.path}: ${failure(error)}` });
      }
    }
  }
  run.complete = !signal?.aborted && run.errors.length === 0 && projectFailures.size === 0;
  await checkpoint(run.complete);
  if (mode === "versioned" && run.complete && retention != null) {
    const completeVersions = await listVersions(versions, marker);
    // Always retain this run even when two runs share a millisecond timestamp.
    const priorVersions = completeVersions.filter((version) => version.manifest.runId !== run.id);
    for (const old of priorVersions.slice(retention - 1)) {
      try {
        if (!await removeOwnedVersion(versions, old, signal)) run.warnings.push({ message: `Kept ${old.name}: it contains local content that is not tracked by its manifest.` });
      } catch (error) { run.warnings.push({ message: `Kept ${old.name}: ${failure(error)}` }); }
    }
  }
  onProgress({ phase: "complete", kind: run.complete ? "success" : "warning", message: run.complete ? "Backup complete." : "Backup incomplete. Review the errors before relying on this run.", completed, total: plan.files.length });
  return run;
}
