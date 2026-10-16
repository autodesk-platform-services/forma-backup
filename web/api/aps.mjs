const APS_ORIGIN = 'https://developer.api.autodesk.com';
const MAX_RESPONSE_BYTES = 8 * 1024 * 1024;
const TIMEOUT_MS = 25_000;
const SECRET_KEYS = /^(?:access[_-]?token|refresh[_-]?token|id[_-]?token|client[_-]?secret|authorization)$/i;

class RelayError extends Error {
  constructor(status, code, message) {
    super(message);
    this.status = status;
    this.code = code;
  }
}

function fail(status, code, message) {
  throw new RelayError(status, code, message);
}

function header(req, name) {
  const value = req.headers?.[name];
  return typeof value === 'string' ? value : '';
}

function validateOrigin(req) {
  const origin = header(req, 'origin');
  if (!origin) return;
  const host = header(req, 'host');
  if (!host || !/^[a-z0-9.[\]:-]+$/i.test(host)) {
    fail(403, 'ORIGIN_REJECTED', 'The request origin could not be verified.');
  }
  let parsed;
  try { parsed = new URL(origin); } catch { /* handled below */ }
  const local = /^(?:localhost|127\.0\.0\.1|\[::1\])(?::\d+)?$/i.test(host);
  if (!parsed || parsed.origin !== origin || parsed.host.toLowerCase() !== host.toLowerCase()
      || (parsed.protocol !== 'https:' && !(local && parsed.protocol === 'http:'))) {
    fail(403, 'ORIGIN_REJECTED', 'Use the application on its own origin.');
  }
}

function validateSegment(segment, allowSlash = false) {
  if (!segment || segment.length > 1600 || !/^[A-Za-z0-9._~!$&'()*+,;=:@%+-]+$/.test(segment)) return false;
  let decoded = segment;
  // Reject nested encoded traversal and delimiters before constructing a URL.
  for (let depth = 0; depth < 4; depth += 1) {
    try { decoded = decodeURIComponent(decoded); } catch { return false; }
    if (/[\\\u0000-\u001f\u007f]/.test(decoded)) return false;
    if (!allowSlash && decoded.includes('/')) return false;
    if (decoded.split('/').some(part => part === '.' || part === '..')) return false;
    if (!/%[0-9a-f]{2}/i.test(decoded)) return true;
  }
  return false;
}

function upstreamPath(req) {
  if (typeof req.url !== 'string' || req.url.length > 8192) {
    fail(400, 'INVALID_PATH', 'Provide one supported APS metadata path.');
  }
  const requestUrl = new URL(req.url, 'http://relay.invalid');
  const outerKeys = [...requestUrl.searchParams.keys()];
  if (outerKeys.length !== 1 || outerKeys[0] !== 'path') {
    fail(400, 'INVALID_PATH', 'Provide exactly one path query parameter.');
  }
  const path = requestUrl.searchParams.get('path');
  if (!path || path.length > 4096 || !path.startsWith('/') || path.startsWith('//')
      || /[\\#\u0000-\u0020\u007f]/.test(path)) {
    fail(400, 'INVALID_PATH', 'Only relative APS metadata paths are supported.');
  }
  const pathname = path.split('?')[0];
  const segments = pathname.slice(1).split('/');
  const is = (...parts) => parts.length === segments.length && parts.every((part, index) => part === null || part === segments[index]);
  const signed = is('oss', 'v2', 'buckets', null, 'objects', null, 'signeds3download');
  const allowed = is('userinfo') || is('userprofile', 'v1', 'users', '@me')
    || is('project', 'v1', 'hubs') || is('project', 'v1', 'hubs', null, 'projects')
    || is('project', 'v1', 'hubs', null, 'projects', null, 'topFolders')
    || is('data', 'v1', 'projects', null, 'folders', null, 'contents')
    || is('data', 'v1', 'projects', null, 'items', null, 'tip')
    || is('data', 'v1', 'projects', null, 'versions', null) || signed;
  if (!allowed || !segments.every((segment, index) => validateSegment(segment, signed && index === 5))) {
    fail(400, 'PATH_NOT_ALLOWED', 'This APS endpoint is not supported by the metadata relay.');
  }
  const upstream = new URL(path, APS_ORIGIN);
  if (upstream.origin !== APS_ORIGIN || upstream.pathname !== pathname || upstream.hash) {
    fail(400, 'INVALID_PATH', 'The APS path must not contain traversal or a URL fragment.');
  }
  const query = [...upstream.searchParams.entries()];
  const seen = new Set();
  if (query.length > 5 || upstream.search.length > 3072) {
    fail(400, 'INVALID_QUERY', 'Too many or oversized APS query parameters.');
  }
  for (const [key, value] of query) {
    if (seen.has(key) || value.length > 2048 || /[\u0000-\u001f\u007f]/.test(value)) {
      fail(400, 'INVALID_QUERY', 'APS query parameters must be bounded and unique.');
    }
    seen.add(key);
    if (/^(?:page|filter)\[[A-Za-z0-9_.:-]{1,64}\]$/.test(key) && !signed) continue;
    if (signed && key === 'minutesExpiration' && /^(?:[1-9]|[1-5]\d|60)$/.test(value)) continue;
    if (signed && key === 'useCdn' && /^(?:true|false)$/.test(value)) continue;
    if (signed && key === 'public-resource-fallback' && value === 'true') continue;
    fail(400, 'INVALID_QUERY', 'This APS query parameter is not supported.');
  }
  return upstream.href;
}

async function readBoundedJson(response) {
  const length = response.headers.get('content-length');
  if (length && (!/^\d+$/.test(length) || Number(length) > MAX_RESPONSE_BYTES)) {
    fail(502, 'APS_RESPONSE_TOO_LARGE', 'The APS metadata response exceeded the supported size.');
  }
  const contentType = response.headers.get('content-type') || '';
  if (!/\bapplication\/(?:[a-z0-9.+-]+\+)?json\b/i.test(contentType)) {
    fail(502, 'APS_INVALID_RESPONSE', 'APS returned an unexpected metadata response.');
  }
  if (!response.body?.getReader) {
    fail(502, 'APS_INVALID_RESPONSE', 'APS returned an empty metadata response.');
  }
  const reader = response.body.getReader();
  const decoder = new TextDecoder();
  let bytes = 0;
  let text = '';
  try {
    while (true) {
      const chunk = await reader.read();
      if (chunk.done) break;
      bytes += chunk.value.byteLength;
      if (bytes > MAX_RESPONSE_BYTES) {
        await reader.cancel().catch(() => {});
        fail(502, 'APS_RESPONSE_TOO_LARGE', 'The APS metadata response exceeded the supported size.');
      }
      text += decoder.decode(chunk.value, { stream: true });
    }
    text += decoder.decode();
    try { return JSON.parse(text); } catch {
      fail(502, 'APS_INVALID_RESPONSE', 'APS returned invalid metadata JSON.');
    }
  } finally {
    reader.releaseLock();
  }
}

function sanitizeRetryAfter(value) {
  if (!value || value.length > 64) return null;
  if (/^\d{1,5}$/.test(value) && Number(value) <= 86400) return value;
  if (/^(?:Mon|Tue|Wed|Thu|Fri|Sat|Sun), \d{2} [A-Z][a-z]{2} \d{4} \d{2}:\d{2}:\d{2} GMT$/.test(value)
      && Number.isFinite(Date.parse(value))) return value;
  return null;
}

function send(res, status, body, token = '') {
  if (res.writableEnded) return;
  // Never expose request credentials, even if upstream unexpectedly echoes one.
  let json = JSON.stringify(body, (key, value) => SECRET_KEYS.test(key) ? undefined : value);
  if (token) json = json.split(token).join('[redacted]');
  res.statusCode = status;
  res.setHeader('Content-Type', 'application/json; charset=utf-8');
  res.end(json);
}

export function createRelayHandler({ fetchImpl = fetch } = {}) {
  return async function relay(req, res) {
    res.setHeader('Cache-Control', 'no-store');
    res.setHeader('Vary', 'Authorization');
    res.setHeader('X-Content-Type-Options', 'nosniff');
    let token = '';
    try {
      if (req.method !== 'GET') {
        res.setHeader('Allow', 'GET');
        fail(405, 'METHOD_NOT_ALLOWED', 'Only metadata GET requests are supported.');
      }
      validateOrigin(req);
      const authorization = header(req, 'authorization');
      const match = /^Bearer ([A-Za-z0-9._~+/-]+=*)$/i.exec(authorization);
      if (!match || match[1].length < 16 || match[1].length > 8192) {
        fail(401, 'AUTH_REQUIRED', 'Sign in with Autodesk to read project metadata.');
      }
      token = match[1];
      const url = upstreamPath(req);
      const controller = new AbortController();
      let timeout;
      const timedOut = new Promise((_, reject) => {
        timeout = setTimeout(() => {
          controller.abort();
          reject(new RelayError(504, 'APS_TIMEOUT', 'APS did not respond in time. Try again.'));
        }, TIMEOUT_MS);
        timeout.unref?.();
      });
      try {
        await Promise.race([timedOut, (async () => {
          const response = await fetchImpl(url, {
            method: 'GET',
            headers: { Authorization: `Bearer ${token}`, Accept: 'application/json' },
            redirect: 'error',
            signal: controller.signal,
          });
          if (!response.ok) {
            const retryAfter = sanitizeRetryAfter(response.headers.get('retry-after'));
            if (retryAfter) res.setHeader('Retry-After', retryAfter);
            await response.body?.cancel().catch(() => {});
            const codes = {
              401: ['APS_AUTH_EXPIRED', 'Your Autodesk session expired. Sign in again.'],
              403: ['APS_FORBIDDEN', 'Your Autodesk account cannot access this resource.'],
              404: ['APS_NOT_FOUND', 'The requested Autodesk resource was not found.'],
              429: ['APS_RATE_LIMITED', 'Autodesk is limiting requests. Try again after the indicated delay.'],
            };
            const [code, message] = codes[response.status] || ['APS_REQUEST_FAILED', 'APS could not complete this metadata request.'];
            fail(response.status >= 400 && response.status <= 599 ? response.status : 502, code, message);
          }
          const metadata = await readBoundedJson(response);
          send(res, response.status, metadata, token);
        })()]);
      } finally {
        clearTimeout(timeout);
        controller.abort();
      }
    } catch (error) {
      if (res.writableEnded) return;
      const safe = error instanceof RelayError ? error
        : new RelayError(502, 'APS_UNAVAILABLE', 'APS metadata could not be reached. Try again.');
      send(res, safe.status, { error: safe.code, message: safe.message }, token);
    }
  };
}

export default createRelayHandler();
