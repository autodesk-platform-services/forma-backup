import { constants } from "node:fs";
import { lstat, mkdir, open, readdir, rename, rmdir, unlink } from "node:fs/promises";
import path from "node:path";
import { randomUUID } from "node:crypto";
import { Readable } from "node:stream";

const NOFOLLOW = constants.O_NOFOLLOW || 0;
const sameEntry = (a, b) => a.dev === b.dev && a.ino === b.ino;

function namedError(name, message) { return new DOMException(message, name); }
function translate(error) {
  if (error?.code === "ENOENT") return namedError("NotFoundError", "The requested backup entry does not exist.");
  if (["ELOOP", "EACCES", "EPERM"].includes(error?.code)) return namedError("NotAllowedError", "The backup entry cannot be safely accessed.");
  if (["ENOTDIR", "EISDIR"].includes(error?.code)) return namedError("TypeMismatchError", "The backup entry has the wrong type.");
  if (["ENOTEMPTY", "EEXIST"].includes(error?.code)) return namedError("InvalidModificationError", "The backup directory is not empty or an entry already exists.");
  return error;
}
function validateName(name) {
  if (typeof name !== "string" || !name || name === "." || name === ".." || /[/\\\u0000-\u001f\u007f]/u.test(name) || path.isAbsolute(name)) {
    throw namedError("TypeError", "Backup entry names must be a single safe path component.");
  }
  return name;
}
async function statEntry(location) {
  const stat = await lstat(location);
  if (stat.isSymbolicLink()) throw namedError("NotAllowedError", "Symbolic links are not allowed in backup paths.");
  if (!stat.isFile() && !stat.isDirectory()) throw namedError("NotAllowedError", "Only regular files and directories are allowed in backup paths.");
  return stat;
}

// Inspect every ancestor, including ancestors above the selected backup root.
async function checkedAncestors(location, create = false) {
  const root = path.parse(location).root;
  let current = root;
  const identities = [];
  for (const component of path.relative(root, location).split(path.sep).filter(Boolean)) {
    current = path.join(current, component);
    let stat;
    try { stat = await statEntry(current); }
    catch (error) {
      if (error?.code !== "ENOENT" || !create) throw error;
      try { await mkdir(current, { mode: 0o700 }); }
      catch (mkdirError) { if (mkdirError?.code !== "EEXIST") throw mkdirError; }
      stat = await statEntry(current);
    }
    if (!stat.isDirectory()) throw namedError("TypeMismatchError", "A backup path component is not a directory.");
    identities.push({ location: current, stat });
  }
  return identities;
}

class DirectoryHandle {
  kind = "directory";
  constructor(location, identities) {
    this.name = path.basename(location);
    this._location = location;
    this._identities = identities;
  }
  async _check() {
    try {
      const actual = await checkedAncestors(this._location);
      if (actual.length !== this._identities.length || actual.some((entry, index) => !sameEntry(entry.stat, this._identities[index].stat))) {
        throw namedError("NotAllowedError", "A backup directory was replaced while it was in use.");
      }
    } catch (error) { throw translate(error); }
  }
  async getDirectoryHandle(name, { create = false } = {}) {
    validateName(name);
    await this._check();
    const location = path.join(this._location, name);
    try {
      if (create) {
        try { await mkdir(location, { mode: 0o700 }); }
        catch (error) { if (error?.code !== "EEXIST") throw error; }
      }
      const stat = await statEntry(location);
      if (!stat.isDirectory()) throw namedError("TypeMismatchError", "The requested entry is a file.");
      await this._check();
      return new DirectoryHandle(location, [...this._identities, { location, stat }]);
    } catch (error) { throw translate(error); }
  }
  async getFileHandle(name, { create = false } = {}) {
    validateName(name);
    await this._check();
    const location = path.join(this._location, name);
    try {
      if (create) {
        let created;
        try { created = await open(location, constants.O_WRONLY | constants.O_CREAT | constants.O_EXCL | NOFOLLOW, 0o600); }
        catch (error) { if (error?.code !== "EEXIST") throw error; }
        finally { await created?.close(); }
      }
      const stat = await statEntry(location);
      if (!stat.isFile()) throw namedError("TypeMismatchError", "The requested entry is a directory.");
      await this._check();
      return new FileHandle(this, name);
    } catch (error) { throw translate(error); }
  }
  async *entries() {
    await this._check();
    let names;
    try { names = await readdir(this._location); }
    catch (error) { throw translate(error); }
    for (const name of names.sort()) {
      validateName(name);
      await this._check();
      let stat;
      try { stat = await statEntry(path.join(this._location, name)); }
      catch (error) { throw translate(error); }
      yield [name, stat.isDirectory() ? await this.getDirectoryHandle(name) : await this.getFileHandle(name)];
    }
  }
  async removeEntry(name, { recursive = false } = {}) {
    validateName(name);
    if (recursive) throw namedError("NotAllowedError", "Recursive deletion is not supported; remove tracked files and empty directories individually.");
    await this._check();
    const location = path.join(this._location, name);
    try {
      const stat = await statEntry(location);
      await this._check();
      if (stat.isDirectory()) await rmdir(location);
      else await unlink(location);
    } catch (error) { throw translate(error); }
  }
  async isSameEntry(other) { return other instanceof DirectoryHandle && this._location === other._location && sameEntry(this._identities.at(-1).stat, other._identities.at(-1).stat); }
}

class FileHandle {
  kind = "file";
  constructor(parent, name) { this.name = name; this._parent = parent; this._location = path.join(parent._location, name); }
  async _open(flags = constants.O_RDONLY) {
    await this._parent._check();
    let handle;
    try {
      const before = await statEntry(this._location);
      if (!before.isFile()) throw namedError("TypeMismatchError", "The requested backup entry is not a regular file.");
      handle = await open(this._location, flags | NOFOLLOW);
      const actual = await handle.stat();
      const after = await statEntry(this._location);
      if (!actual.isFile() || !sameEntry(before, actual) || !sameEntry(actual, after)) throw namedError("NotAllowedError", "A backup file was replaced while it was being opened.");
      await this._parent._check();
      return { handle, stat: actual };
    } catch (error) { await handle?.close(); throw translate(error); }
  }
  async getFile() {
    const { handle, stat } = await this._open();
    await handle.close();
    const openSnapshot = async () => {
      const result = await this._open();
      if (!sameEntry(result.stat, stat) || result.stat.size !== stat.size || result.stat.mtimeMs !== stat.mtimeMs) {
        await result.handle.close();
        throw namedError("InvalidStateError", "The backup file changed after it was inspected.");
      }
      return result.handle;
    };
    return {
      name: this.name,
      size: stat.size,
      lastModified: stat.mtimeMs,
      async text() {
        const source = await openSnapshot();
        try { return await source.readFile("utf8"); } finally { await source.close(); }
      },
      stream() {
        let reader;
        return new ReadableStream({
          async start() {
            const source = await openSnapshot();
            reader = Readable.toWeb(source.createReadStream({ autoClose: true })).getReader();
          },
          async pull(controller) {
            const result = await reader.read();
            if (result.done) controller.close(); else controller.enqueue(result.value);
          },
          async cancel(reason) { await reader?.cancel(reason); },
        });
      },
    };
  }
  async createWritable() {
    // Validate the destination without truncating it; all writes target a new file.
    const original = await this._open();
    await original.handle.close();
    await this._parent._check();
    const temporary = path.join(this._parent._location, `.forma-backup-write-${randomUUID()}.tmp`);
    let file;
    try { file = await open(temporary, constants.O_WRONLY | constants.O_CREAT | constants.O_EXCL | NOFOLLOW, 0o600); }
    catch (error) { throw translate(error); }
    const stagedIdentity = await file.stat();
    let state = "open";
    let queue = Promise.resolve();
    const checkOpen = () => { if (state !== "open") throw namedError("InvalidStateError", "The backup writable is closed."); };
    const cleanup = async () => {
      await file.close().catch(() => {});
      try {
        await this._parent._check();
        if (!sameEntry(await statEntry(temporary), stagedIdentity)) throw namedError("NotAllowedError", "The staged backup file changed before cleanup.");
        await unlink(temporary);
      }
      catch (error) { if (error?.code !== "ENOENT") throw translate(error); }
    };
    return {
      write: (value) => {
        checkOpen();
        const operation = queue.then(async () => {
          await this._parent._check();
          const bytes = typeof value === "string" ? Buffer.from(value) : value instanceof ArrayBuffer ? Buffer.from(value) : ArrayBuffer.isView(value) ? Buffer.from(value.buffer, value.byteOffset, value.byteLength) : null;
          if (!bytes) throw new TypeError("Backup writes require a string, ArrayBuffer, or typed array.");
          let offset = 0;
          while (offset < bytes.byteLength) {
            const { bytesWritten } = await file.write(bytes, offset, bytes.byteLength - offset);
            if (!bytesWritten) throw new Error("The filesystem could not write the backup data.");
            offset += bytesWritten;
          }
        });
        queue = operation;
        return operation;
      },
      close: async () => {
        checkOpen();
        state = "closing";
        try {
          await queue;
          await file.sync();
          await file.close();
          await this._parent._check();
          const current = await statEntry(this._location);
          if (!current.isFile() || !sameEntry(current, original.stat) || current.size !== original.stat.size || current.mtimeMs !== original.stat.mtimeMs) throw namedError("NotAllowedError", "The backup destination changed during the write.");
          const staged = await statEntry(temporary);
          if (!staged.isFile() || !sameEntry(staged, stagedIdentity)) throw namedError("NotAllowedError", "The staged backup file was replaced.");
          await rename(temporary, this._location);
          // Persist the rename as well as the file bytes where supported.
          await this._parent._check();
          const directory = await open(this._parent._location, constants.O_RDONLY | NOFOLLOW);
          try {
            if (!sameEntry(await directory.stat(), this._parent._identities.at(-1).stat)) throw namedError("NotAllowedError", "The backup directory changed during the write.");
            try { await directory.sync(); }
            catch (error) { if (!["EINVAL", "ENOTSUP", "ENOSYS"].includes(error?.code)) throw error; }
          } finally { await directory.close(); }
          state = "closed";
        } catch (error) { state = "aborted"; await cleanup().catch(() => {}); throw translate(error); }
      },
      abort: async () => {
        if (state === "closed" || state === "aborted") return;
        state = "aborted";
        await queue.catch(() => {});
        await cleanup();
      },
    };
  }
  async isSameEntry(other) {
    if (!(other instanceof FileHandle) || this._location !== other._location) return false;
    const [a, b] = await Promise.all([this._open(), other._open()]);
    try { return sameEntry(a.stat, b.stat); } finally { await Promise.all([a.handle.close(), b.handle.close()]); }
  }
}

/** Node-backed subset of the File System Access API used by the shared backup engine. */
export async function createDirectoryHandle(rootPath, { create = true } = {}) {
  if (typeof rootPath !== "string" || !rootPath || rootPath.includes("\0") || !path.isAbsolute(rootPath)) throw new TypeError("An absolute backup directory is required.");
  if (rootPath.split(path.sep).includes("..")) throw new TypeError("Backup roots cannot contain parent traversal components.");
  const location = path.resolve(rootPath);
  if (location === path.parse(location).root) throw namedError("NotAllowedError", "A filesystem root cannot be used as a backup destination.");
  try { return new DirectoryHandle(location, await checkedAncestors(location, create)); }
  catch (error) { throw translate(error); }
}
