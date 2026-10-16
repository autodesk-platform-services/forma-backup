import test from 'node:test';
import assert from 'node:assert/strict';
import { makeBinaryZip, createArchiveBackup } from '../src/archive.mjs';
const identity={hubId:'b.hub',userId:'user',clientId:'public-app-id'};
const file={id:'item',projectId:'p',path:'Project/Files/model.bin',size:4,storageId:'storage'};
const plan={hubId:identity.hubId,projects:[{id:'p',complete:true}],files:[file],errors:[]};
function localEntries(zip) {
  const view=new DataView(zip.buffer,zip.byteOffset,zip.byteLength), entries=[];
  let cursor=0;
  while(view.getUint32(cursor,true)===0x04034b50) {
    const length=view.getUint32(cursor+18,true), nameLength=view.getUint16(cursor+26,true), extraLength=view.getUint16(cursor+28,true);
    const start=cursor+30+nameLength+extraLength;
    entries.push({name:new TextDecoder().decode(zip.slice(cursor+30,cursor+30+nameLength)),bytes:zip.slice(start,start+length)});
    cursor=start+length;
  }
  return entries;
}
test('binary ZIP preserves bytes including NUL and non-UTF-8 values',()=>{
  const content=new Uint8Array([0,128,255,1]);
  const zip=makeBinaryZip([{name:'file.bin',bytes:content}]);
  const view=new DataView(zip.buffer);
  assert.equal(view.getUint32(0,true),0x04034b50);
  assert.equal(view.getUint32(18,true),4);
  assert.deepEqual(zip.slice(30+8,30+8+4),content);
  assert.equal(view.getUint32(zip.length-22,true),0x06054b50);
});
test('archive paths reject traversal and case-insensitive collisions',()=>{
  for(const name of ['../x','/x','C:/x','a\\b','a/../x'])assert.throws(()=>makeBinaryZip([{name,bytes:new Uint8Array()}]));
  assert.throws(()=>makeBinaryZip([{name:'A',bytes:new Uint8Array()},{name:'a',bytes:new Uint8Array()}]));
  assert.throws(()=>makeBinaryZip([{name:'A/',directory:true},{name:'a',bytes:new Uint8Array()}]));
  assert.throws(()=>makeBinaryZip([{name:'A',bytes:new Uint8Array()},{name:'a/child.bin',bytes:new Uint8Array()}]));
  assert.throws(()=>makeBinaryZip([{name:'A',bytes:new Uint8Array()},{name:'a/empty/',directory:true}]));
  assert.throws(()=>makeBinaryZip([{name:'empty/',directory:true,bytes:new Uint8Array([1])}]));
  assert.throws(()=>makeBinaryZip([{name:'folder/CON/file.bin',bytes:new Uint8Array()}]));
});
test('explicit directories are portable ZIP directory entries',()=>{
  const zip=makeBinaryZip([{name:'Project/Empty',directory:true}]);
  const entries=localEntries(zip);
  assert.deepEqual(entries.map(entry=>entry.name),['Project/Empty/']);
  assert.equal(entries[0].bytes.length,0);
  const view=new DataView(zip.buffer), centralOffset=view.getUint32(zip.length-6,true);
  assert.equal(view.getUint32(centralOffset+38,true)&0x10,0x10);
});
test('empty-folder-only projects produce a complete archive with folder metadata',async()=>{
  const folders=[{projectId:'p',id:null,path:'Project'},{projectId:'p',id:'root',path:'Project/Files'},{projectId:'p',id:'empty',path:'Project/Files/Empty'}];
  const emptyPlan={...plan,files:[],folders};
  let called=false;
  const result=await createArchiveBackup({identity,plan:emptyPlan,api:{getDownloadUrl:async()=>{called=true;}}});
  assert.equal(called,false);
  assert.equal(result.run.complete,true);
  assert.deepEqual(result.run.manifest.folders,folders);
  const entries=localEntries(result.bytes);
  assert.deepEqual(entries.map(entry=>entry.name),['files/Project/','files/Project/Files/','files/Project/Files/Empty/','FormaBackupWebArchive.json']);
  assert.deepEqual(JSON.parse(new TextDecoder().decode(entries.at(-1).bytes)).folders,folders);
});
test('unsafe directory paths, file-directory collisions, and ZIP entry limits fail before requests',async()=>{
  let called=false;
  const api={getDownloadUrl:async()=>{called=true;}};
  for(const folders of [[{path:'../outside'}],[{path:'Project/Files/model.bin'}],[{path:'Project/Files/model.bin/child'}]]) {
    await assert.rejects(createArchiveBackup({identity,plan:{...plan,folders},api}));
  }
  const folders=Array.from({length:65535},(_,index)=>({path:`Project/Empty-${index}`}));
  await assert.rejects(createArchiveBackup({identity,plan:{...plan,files:[],folders},api}),/entry limit/);
  assert.equal(called,false);
});
test('real bytes are requested without Autodesk authorization and included in ZIP',async()=>{
  const result=await createArchiveBackup({identity,plan,api:{getDownloadUrl:async()=>({url:'https://bucket.s3.amazonaws.com/file?signature=value',size:4})},fetchImpl:async(url,options)=>{assert.equal(options.headers,undefined);assert.equal(options.credentials,'omit');return new Response(new Uint8Array([0,128,255,1]));}});
  assert.equal(result.run.complete,true);assert.equal(result.run.downloaded,1);assert.equal(result.run.bytesDownloaded,4);
  assert.doesNotMatch(JSON.stringify(result.run.manifest),/signature=value|storageId/);
});
test('ZIP preflight cap prevents any request for an oversized selection',async()=>{
  let called=false;
  await assert.rejects(createArchiveBackup({identity,plan,api:{getDownloadUrl:async()=>{called=true;}},maxBytes:3}),/ZIP limit/);
  assert.equal(called,false);
});
test('truncated files produce an incomplete archive with no fabricated payload',async()=>{
  const result=await createArchiveBackup({identity,plan,api:{getDownloadUrl:async()=>({url:'https://bucket.s3.amazonaws.com/file',size:4})},fetchImpl:async()=>new Response(new Uint8Array([1,2]))});
  assert.equal(result.run.complete,false);assert.equal(result.run.downloaded,0);assert.equal(result.run.files.length,0);assert.match(result.filename,/INCOMPLETE/);
});
