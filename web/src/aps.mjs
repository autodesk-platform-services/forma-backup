const APS_ORIGIN = 'https://developer.api.autodesk.com';
const RETRYABLE = new Set([429, 503]);

function abortError() { return new DOMException('The operation was cancelled.', 'AbortError'); }
function id(value) {
  if (typeof value !== 'string' || !value || value === '.' || value === '..' || value.length > 4096 || /[\u0000-\u001f\u007f]/.test(value)) throw new Error('An Autodesk resource ID is missing or invalid.');
  return encodeURIComponent(value);
}
function name(resource) { return resource.attributes?.displayName || resource.attributes?.name || resource.id; }
function sleep(ms, signal) {
  if (signal?.aborted) return Promise.reject(abortError());
  return new Promise((resolve, reject) => {
    const onAbort = () => { clearTimeout(timer); reject(abortError()); };
    const timer = setTimeout(() => { signal?.removeEventListener('abort', onAbort); resolve(); }, ms);
    signal?.addEventListener('abort', onAbort, { once: true });
  });
}

export function validateSignedDownloadUrl(value) {
  let url;
  try { url = new URL(value); } catch { throw new Error('Autodesk did not return a valid signed download URL.'); }
  const allowed = ['amazonaws.com', 'cloudfront.net', 'akamaized.net', 'akamaiedge.net', 'autodesk.com'];
  if (url.protocol !== 'https:' || url.username || url.password || (url.port && url.port !== '443') || url.hash ||
      !allowed.some(suffix => url.hostname.endsWith(`.${suffix}`))) {
    throw new Error('Autodesk returned an unsupported download host. No file was downloaded.');
  }
  return url.href;
}

export class ApsClient {
  constructor({ getAccessToken, fetchImpl = globalThis.fetch, transport = 'direct', sleepImpl = sleep } = {}) {
    if (typeof getAccessToken !== 'function') throw new Error('An Autodesk access-token provider is required.');
    if (!['direct', 'relay'].includes(transport)) throw new Error('Unknown Autodesk API transport.');
    this.getAccessToken = getAccessToken;
    this.fetch = fetchImpl;
    this.transport = transport;
    this.sleep = sleepImpl;
    this.warnings = [];
  }

  async _json(path, { signal } = {}) {
    const url = new URL(path, APS_ORIGIN);
    if (url.origin !== APS_ORIGIN || !path.startsWith('/') || path.startsWith('//') || url.username || url.password || url.hash) throw new Error('Only approved Autodesk API requests are supported.');
    for (let attempt = 0; attempt < 4; attempt++) {
      if (signal?.aborted) throw abortError();
      const token = await this.getAccessToken({ signal });
      const target = this.transport === 'relay' ? `/api/aps?path=${encodeURIComponent(url.pathname + url.search)}` : url.href;
      let response;
      try {
        response = await this.fetch(target, { method: 'GET', headers: { Authorization: `Bearer ${token}`, Accept: 'application/json' },
          signal, credentials: 'omit', cache: 'no-store', referrerPolicy: 'no-referrer', redirect: 'error' });
      } catch (error) {
        if (error.name === 'AbortError' || signal?.aborted) throw abortError();
        throw new Error('Could not reach Autodesk. Check your network and the configured direct or relay transport.');
      }
      if (RETRYABLE.has(response.status) && attempt < 3) {
        const header = response.headers.get('Retry-After');
        const seconds = header && /^\d+(\.\d+)?$/.test(header) ? Number(header) : null;
        const date = header && seconds === null ? Date.parse(header) : NaN;
        const requested = seconds !== null ? seconds * 1000 : Number.isFinite(date) ? Math.max(0, date - Date.now()) : 500 * 2 ** attempt;
        if (requested > 15000) throw new Error('Autodesk asked this application to wait before retrying. Try again later.');
        await this.sleep(Math.max(0, requested), signal);
        continue;
      }
      if (!response.ok) {
        if (response.status === 401) throw new Error('Autodesk rejected this session. Please sign out and sign in again.');
        if (response.status === 403) throw new Error('Autodesk denied access. Check the hub integration and your project or folder download permissions.');
        if (response.status === 404) throw new Error('The Autodesk resource was not found or is no longer available to your account.');
        throw new Error(`Autodesk request failed (${response.status}). No synthetic data was substituted.`);
      }
      try { return await response.json(); } catch { throw new Error('Autodesk returned an unreadable API response.'); }
    }
  }

  _warnings(payload) {
    const entries = payload.meta?.errors;
    if (entries) {
      for (const entry of Array.isArray(entries) ? entries : [entries]) {
        const detail = typeof entry === 'string' ? entry : entry.detail || entry.title || entry.code || 'An Autodesk region could not be queried.';
        const warning = String(detail).slice(0, 500);
        if (!this.warnings.includes(warning)) this.warnings.push(warning);
      }
    }
  }

  async _pages(path, { signal } = {}) {
    const initial = new URL(path, APS_ORIGIN);
    const seen = new Set();
    const data = [];
    const included = [];
    let next = initial;
    while (next) {
      if (next.origin !== APS_ORIGIN || next.pathname !== initial.pathname || next.username || next.password || next.hash) throw new Error('Autodesk returned an unsafe pagination link.');
      if (seen.has(next.href) || seen.size >= 10000) throw new Error('Autodesk returned repeating or excessive pagination links.');
      seen.add(next.href);
      const payload = await this._json(next.pathname + next.search, { signal });
      this._warnings(payload);
      if (!Array.isArray(payload.data)) throw new Error('Autodesk returned an invalid resource list.');
      data.push(...payload.data);
      if (Array.isArray(payload.included)) included.push(...payload.included);
      const link = payload.links?.next;
      const href = typeof link === 'string' ? link : link?.href;
      if (href && typeof href !== 'string') throw new Error('Autodesk returned an invalid pagination link.');
      next = href ? new URL(href, next) : null;
    }
    return { data, included };
  }

  async getProfile({ signal } = {}) {
    const profile = await this._json('/userprofile/v1/users/@me', { signal });
    return { id: profile.userId || profile.sub || null,
      name: profile.name || [profile.firstName, profile.lastName].filter(Boolean).join(' ') || profile.userName || 'Autodesk user',
      email: profile.emailId || profile.email || '',
      avatarUrl: profile.profileImages?.sizeX80 || profile.thumbnails?.sizeX80 || null };
  }

  async listHubs({ signal } = {}) {
    const { data } = await this._pages('/project/v1/hubs', { signal });
    return data.map(hub => ({ id: hub.id, name: name(hub), region: hub.attributes?.region || hub.attributes?.extension?.data?.region || null }));
  }

  async listProjects(hubId, { signal } = {}) {
    const { data } = await this._pages(`/project/v1/hubs/${id(hubId)}/projects`, { signal });
    return data.map(project => ({ id: project.id, name: name(project), hubId }));
  }

  async listTopFolders(hubId, projectId, { signal } = {}) {
    const { data } = await this._pages(`/project/v1/hubs/${id(hubId)}/projects/${id(projectId)}/topFolders`, { signal });
    return data.map(folder => ({ id: folder.id, name: name(folder) }));
  }

  async getItemTip(projectId, itemId, { signal } = {}) {
    const payload = await this._json(`/data/v1/projects/${id(projectId)}/items/${id(itemId)}/tip`, { signal });
    if (!payload.data || payload.data.type !== 'versions') throw new Error('Autodesk did not return a current file version.');
    return payload.data;
  }

  async listFolderContents(projectId, folderId, { signal } = {}) {
    const { data, included } = await this._pages(`/data/v1/projects/${id(projectId)}/folders/${id(folderId)}/contents`, { signal });
    const versions = new Map(included.filter(value => value.type === 'versions').map(value => [value.id, value]));
    const folders = data.filter(value => value.type === 'folders').map(folder => ({ id: folder.id, name: name(folder) }));
    const items = [];
    for (const resource of data) {
      if (resource.type === 'folders') continue;
      if (resource.type !== 'items') throw new Error(`Autodesk returned an unsupported folder resource type: ${resource.type || 'unknown'}.`);
      const tipId = resource.relationships?.tip?.data?.id;
      const version = versions.get(tipId) || await this.getItemTip(projectId, resource.id, { signal });
      const attributes = version.attributes || {};
      const rawSize = attributes.storageSize;
      const size = typeof rawSize === 'number' && Number.isSafeInteger(rawSize) && rawSize >= 0 ? rawSize : null;
      const storageId = version.relationships?.storage?.data?.id || attributes.extension?.data?.storageUrn || null;
      items.push({ id: resource.id, name: attributes.name || attributes.displayName || name(resource),
        versionId: version.id, version: attributes.versionNumber ?? null,
        modifiedAt: attributes.lastModifiedTime || null, size, storageId,
        ...(storageId ? {} : { unsupportedReason: 'Autodesk did not expose a downloadable source file for this item.' }) });
    }
    return { folders, items };
  }

  async getDownloadUrl(storageId, { signal } = {}) {
    const match = typeof storageId === 'string' && /^urn:adsk\.objects:os\.object:([A-Za-z0-9_.-]{3,128})\/(.+)$/.exec(storageId);
    if (!match || /[\u0000-\u001f\u007f]/.test(storageId)) throw new Error('This file has no supported Autodesk object-storage address.');
    const payload = await this._json(`/oss/v2/buckets/${id(match[1])}/objects/${id(match[2])}/signeds3download?public-resource-fallback=true`, { signal });
    if (!['complete', 'fallback'].includes(payload.status)) throw new Error('Autodesk is still assembling this source file. Please retry after processing finishes.');
    const size = typeof payload.size === 'number' && Number.isSafeInteger(payload.size) && payload.size >= 0 ? payload.size : null;
    return { url: validateSignedDownloadUrl(payload.url), size,
      sha1: typeof payload.sha1 === 'string' && /^[a-fA-F0-9]{40}$/.test(payload.sha1) ? payload.sha1.toLowerCase() : null };
  }
}
