import { mkdir, readFile, writeFile, copyFile } from 'node:fs/promises';
const root = new URL('../', import.meta.url);
const clientId = process.env.APS_CLIENT_ID?.trim() ?? '';
const callbackUrl = process.env.APS_CALLBACK_URL?.trim() ?? '';
const workerUrl = process.env.BACKUP_WORKER_URL?.trim().replace(/\/+$/, '') ?? '';
if (clientId && !/^[A-Za-z0-9_-]{8,256}$/.test(clientId)) throw new Error('APS_CLIENT_ID is not a valid public application ID.');
if (callbackUrl) {
  const url = new URL(callbackUrl);
  if (url.username || url.password || url.search || url.hash || (url.protocol !== 'https:' && !(url.protocol === 'http:' && ['localhost', '127.0.0.1'].includes(url.hostname)))) throw new Error('APS_CALLBACK_URL must be HTTPS (or local HTTP), without query, fragment, or credentials.');
}
if (workerUrl) {const url=new URL(workerUrl);if(url.username||url.password||url.search||url.hash||(url.protocol!=='https:'&&!(url.protocol==='http:'&&['localhost','127.0.0.1'].includes(url.hostname))))throw new Error('BACKUP_WORKER_URL must be HTTPS (or localhost HTTP), without credentials, query, or fragment.');}
await mkdir(new URL('dist/', root), { recursive: true });
const allowedDownloads=['https://*.amazonaws.com','https://*.cloudfront.net','https://*.akamaized.net','https://*.akamaiedge.net','https://*.autodesk.com'];
const connects=["'self'",'https://developer.api.autodesk.com','https://api.userprofile.autodesk.com',...allowedDownloads,...(workerUrl?[new URL(workerUrl).origin]:[])];
const csp=`default-src 'self'; script-src 'self'; style-src 'self'; connect-src ${connects.join(' ')}; img-src 'self' data: blob:; font-src 'self'; object-src 'none'; base-uri 'none'; form-action 'none'`;
const html=(await readFile(new URL('index.html',root),'utf8')).replace('<!--APP_CSP-->',`<meta http-equiv="Content-Security-Policy" content="${csp}">`);
await writeFile(new URL('dist/index.html',root),html);
for (const name of ['styles.css', 'live.css']) await copyFile(new URL(name, root), new URL(`dist/${name}`, root));
for (const name of ['app.mjs','auth.mjs','aps.mjs','backup.mjs','archive.mjs','schedules.mjs']) await copyFile(new URL(`src/${name}`,root),new URL(`dist/${name}`,root));
await writeFile(new URL('dist/config.mjs',root), `// Public configuration only. No secrets or tokens belong here.\nexport default Object.freeze(${JSON.stringify({clientId,callbackUrl,workerUrl})});\n`);
if (!clientId) console.warn('APS_CLIENT_ID is unset: the sign-in page will show deployment setup instructions.');
console.log('Live browser application built in web/dist.');
