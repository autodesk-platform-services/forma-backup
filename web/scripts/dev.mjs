import './build.mjs';
import { createServer } from 'node:http';
import { readFile } from 'node:fs/promises';
import { resolve, sep, extname } from 'node:path';
import { fileURLToPath } from 'node:url';
import relay from '../api/aps.mjs';
const root = resolve(fileURLToPath(new URL('../dist/',import.meta.url)));
const config = JSON.parse(await readFile(new URL('../vercel.json',import.meta.url),'utf8'));
const types = {'.html':'text/html;charset=utf-8','.mjs':'text/javascript;charset=utf-8','.css':'text/css;charset=utf-8'};
const port = Number(process.env.PORT || 4174);
createServer(async (req,res) => {
  try {
    const url = new URL(req.url,'http://localhost');
    if (url.pathname === '/api/aps') { req.query = Object.fromEntries(url.searchParams); return relay(req,res); }
    if (!['GET','HEAD'].includes(req.method)) return res.writeHead(405).end();
    const name = decodeURIComponent(url.pathname).replace(/^\//,'') || 'index.html';
    const path = resolve(root,name);
    if (!path.startsWith(root+sep) || !['.html','.mjs','.css'].includes(extname(path))) return res.writeHead(404).end('Not found');
    const headers = Object.fromEntries(config.headers[0].headers.map(({key,value})=>[key,value]));
    res.writeHead(200,{...headers,'Content-Type':types[extname(path)]});
    res.end(req.method === 'HEAD' ? undefined : await readFile(path));
  } catch { if (!res.headersSent) res.writeHead(404); res.end('Not found'); }
}).listen(port,'127.0.0.1',()=>console.log(`Forma Backup live: http://localhost:${port}/`));
