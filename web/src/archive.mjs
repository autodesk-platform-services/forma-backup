import { validateSignedDownloadUrl } from './aps.mjs';
import { safePathSegment } from './backup.mjs';
const encoder = new TextEncoder();
const EMPTY_BYTES = new Uint8Array();
const MAX_ZIP_METADATA_BYTES = 16 * 1024 * 1024;
const crcTable = Uint32Array.from({length:256},(_,n)=>{for(let i=0;i<8;i++)n=(n>>>1)^(n&1?0xedb88320:0);return n>>>0;});
function crc32(data) {let n=0xffffffff;for(const b of data)n=(n>>>8)^crcTable[(n^b)&255];return (n^0xffffffff)>>>0;}

function zipEntries(entries) {
  if (!Array.isArray(entries) || entries.length > 65535) throw new Error('This ZIP snapshot exceeds the ZIP32 entry limit. Use a local folder.');
  const seen = new Map();
  let metadataBytes = 22;
  const files = entries.map(({name,bytes=EMPTY_BYTES,directory=false})=>{
    if (typeof name !== 'string' || !name || name.startsWith('/') || /^[A-Za-z]:/.test(name) || /[\\\u0000-\u001f\u007f]/.test(name) || !(bytes instanceof Uint8Array)) throw new Error('Unsafe ZIP entry.');
    directory = directory || name.endsWith('/');
    if (directory && !name.endsWith('/')) name += '/';
    const plain = directory ? name.slice(0,-1) : name;
    if (!plain || plain.split('/').some(part=>!part || safePathSegment(part)!==part) || (directory && bytes.length)) throw new Error('Unsafe ZIP entry.');
    const key = plain.normalize('NFC').toLowerCase();
    if (seen.has(key)) throw new Error('Two backup entries have the same portable ZIP path.');
    seen.set(key,{directory});
    const path = encoder.encode(name);
    if (path.length > 65535 || bytes.byteLength > 0xffffffff) throw new Error('This file exceeds ZIP32 limits. Use a local folder.');
    metadataBytes += 76 + 2*path.length;
    if (metadataBytes > MAX_ZIP_METADATA_BYTES) throw new Error('This ZIP snapshot exceeds the metadata memory limit. Use a local folder.');
    return {path,bytes,directory,crc:crc32(bytes),offset:0};
  });
  for (const key of seen.keys()) {
    const parts=key.split('/');
    while(parts.length>1) {parts.pop();const ancestor=seen.get(parts.join('/'));if(ancestor && !ancestor.directory)throw new Error('A ZIP file blocks a required destination directory.');}
  }
  return files;
}

/** ZIP32 stored entries preserve binary files and explicit empty directories. */
export function makeBinaryZip(entries) {
  const files = zipEntries(entries);
  const local = files.reduce((n,f)=>n+30+f.path.length+f.bytes.length,0);
  const central = files.reduce((n,f)=>n+46+f.path.length,0);
  if (local+central+22>0xffffffff) throw new Error('This archive exceeds ZIP32 limits.');
  const result = new Uint8Array(local+central+22), view = new DataView(result.buffer);
  let cursor=0;
  const u16=n=>{view.setUint16(cursor,n,true);cursor+=2;};
  const u32=n=>{view.setUint32(cursor,n,true);cursor+=4;};
  const append=data=>{result.set(data,cursor);cursor+=data.length;};
  const now = new Date(), year=Math.min(2107,Math.max(1980,now.getFullYear()));
  const date=((year-1980)<<9)|((now.getMonth()+1)<<5)|now.getDate();
  const time=(now.getHours()<<11)|(now.getMinutes()<<5)|Math.floor(now.getSeconds()/2);
  for (const f of files) {f.offset=cursor;u32(0x04034b50);u16(20);u16(0x0800);u16(0);u16(time);u16(date);u32(f.crc);u32(f.bytes.length);u32(f.bytes.length);u16(f.path.length);u16(0);append(f.path);append(f.bytes);}
  for (const f of files) {u32(0x02014b50);u16(20);u16(20);u16(0x0800);u16(0);u16(time);u16(date);u32(f.crc);u32(f.bytes.length);u32(f.bytes.length);u16(f.path.length);u16(0);u16(0);u16(0);u16(0);u32(f.directory?0x10:0);u32(f.offset);append(f.path);}
  u32(0x06054b50);u16(0);u16(0);u16(files.length);u16(files.length);u32(central);u32(local);u16(0);
  return result;
}

/** Bounded ZIP fallback; local-folder streaming is preferred for large backups. */
export async function createArchiveBackup({api,plan,identity,signal,onProgress=()=>{},maxBytes=64*1024*1024,fetchImpl=fetch}) {
  if (!identity?.hubId || !identity?.userId || !identity?.clientId || plan.hubId!==identity.hubId) throw new Error('A matching hub, user, and application are required.');
  const files = plan.files;
  if (files.some(f=>!Number.isSafeInteger(f.size)||f.size<0) || files.reduce((n,f)=>n+f.size,0)>maxBytes) throw new Error('This selection exceeds the 64 MiB ZIP limit or has an unknown size. Choose a local folder for streamed backup.');
  const folders=(plan.folders||[]).map(folder=>typeof folder==='string'?{path:folder}:{projectId:folder.projectId,id:folder.id,path:folder.path});
  if ([...files,...folders].some(entry=>typeof entry.path!=='string'||!entry.path||entry.path.endsWith('/'))) throw new Error('Unsafe ZIP entry.');
  const directoryEntries=folders.map(folder=>({name:`files/${folder.path}/`,directory:true}));
  // Validate portable paths, collisions, entry count, and path-metadata bounds
  // before requesting any signed URL or file bytes.
  zipEntries([...directoryEntries,...files.map(file=>({name:`files/${file.path}`,bytes:EMPTY_BYTES})),{name:'FormaBackupWebArchive.json',bytes:EMPTY_BYTES}]);
  if (encoder.encode(JSON.stringify({identity,files:files.map(({storageId,...metadata})=>metadata),folders,errors:plan.errors||[]})).length > MAX_ZIP_METADATA_BYTES-4096) throw new Error('This ZIP snapshot exceeds the manifest memory limit. Use a local folder.');
  const run={id:crypto.randomUUID(),complete:false,downloaded:0,unchanged:0,copied:0,removed:0,bytesDownloaded:0,bytesReused:0,errors:[...(plan.errors||[])],warnings:[],mode:'zip',destinationName:'ZIP snapshot',files:[],folders};
  const entries=[...directoryEntries];
  let retainedBytes=0;
  for (const file of files) {
    if (signal?.aborted) throw new DOMException('Backup cancelled.','AbortError');
    try {
      const signed=await api.getDownloadUrl(file.storageId,{signal});
      if (signed.size!=null && signed.size!==file.size) throw new Error('The remote file changed. Scan again.');
      const response=await fetchImpl(validateSignedDownloadUrl(signed.url),{signal,credentials:'omit',cache:'no-store',referrerPolicy:'no-referrer',redirect:'error'});
      if (!response.ok || !response.body) throw new Error(`File download failed (${response.status}).`);
      const reader=response.body.getReader();
      const chunks=[];
      let count=0;
      try {
        while(true) {
          if(signal?.aborted)throw new DOMException('Backup cancelled.','AbortError');
          const {done,value}=await reader.read();if(done)break;
          count+=value.length;
          if(count>file.size || retainedBytes+count>maxBytes) throw new Error('The file exceeds its metadata size or the ZIP memory limit.');
          chunks.push(value);
        }
      } catch(error) {await reader.cancel().catch(()=>{});throw error;}
      finally {reader.releaseLock();}
      if(count!==file.size)throw new Error('The file download was truncated.');
      const data=new Uint8Array(count);let cursor=0;for(const chunk of chunks){data.set(chunk,cursor);cursor+=chunk.length;}
      entries.push({name:`files/${file.path}`,bytes:data});retainedBytes+=count;
      const {storageId,...metadata}=file;
      run.files.push(metadata);run.downloaded++;run.bytesDownloaded+=count;
      onProgress({phase:'backup',kind:'downloaded',message:file.path,file,completed:run.downloaded,total:files.length});
    } catch(error) {
      if(signal?.aborted||error.name==='AbortError')throw error;
      run.errors.push({projectId:file.projectId,message:`${file.path}: ${error.message}`});
      onProgress({phase:'backup',kind:'error',message:`${file.path}: ${error.message}`,file});
    }
  }
  run.complete=run.errors.length===0 && plan.projects.every(p=>p.complete);
  run.manifest={toolMarker:'FormaBackupWebArchive',schemaVersion:1,identity,createdAt:new Date().toISOString(),complete:run.complete,files:run.files,folders:run.folders,errors:run.errors};
  const manifestBytes=encoder.encode(JSON.stringify(run.manifest,null,2));
  if (manifestBytes.length > MAX_ZIP_METADATA_BYTES) throw new Error('This ZIP snapshot exceeds the manifest memory limit. Use a local folder.');
  entries.push({name:'FormaBackupWebArchive.json',bytes:manifestBytes});
  return {bytes:makeBinaryZip(entries),filename:`FormaBackup-${new Date().toISOString().replace(/[:.]/g,'-')}${run.complete?'':'-INCOMPLETE'}.zip`,run};
}
