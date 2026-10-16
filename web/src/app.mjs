import config from './config.mjs';
import { AuthClient } from './auth.mjs';
import { ApsClient } from './aps.mjs';
import { scanProjects, backupToDirectory } from './backup.mjs';
import { createArchiveBackup } from './archive.mjs';
import { initSchedules } from './schedules.mjs';

const $ = id => document.getElementById(id);
const esc = value => String(value ?? '').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
const size = value => {if(!Number.isFinite(value))return 'Unknown';if(value<1024)return `${value} B`;const units=['KiB','MiB','GiB','TiB'];let n=value/1024,i=0;while(n>=1024&&i<units.length-1){n/=1024;i++;}return `${n.toFixed(1)} ${units[i]}`;};
const sum = files => files.reduce((n,f)=>n+(f.size||0),0);
const plural = (n,noun) => `${n} ${noun}${n===1?'':'s'}`;
let auth,api,profile,hub,plan,directory,lastRun,controller;
let hubs=[],projects=[],selected=new Set(),runs=[],logs=[],progressFiles=[];
let busy=false,toastTimer,operationLabel='';
const callbackUrl = config.callbackUrl || new URL('/',location.href).href;
const canChooseDirectory = typeof window.showDirectoryPicker==='function' && window.isSecureContext;

function notice(message,error=false) { $('notice').textContent=message;$('notice').hidden=!message;$('notice').classList.toggle('error',error); }
function toast(message) {$('toast').textContent=message;$('toast').hidden=false;clearTimeout(toastTimer);toastTimer=setTimeout(()=>$('toast').hidden=true,5000);}
function log(message,kind='') {
  const line=`${new Date().toISOString()}  ${kind ? '['+kind.toUpperCase()+'] ' : ''}${message}`;
  logs.push(line);if(logs.length>2000)logs.shift();
  const row=document.createElement('div');row.className='log-line'+(kind==='error'?' error':'');row.textContent=line;$('console').append(row);
  while($('console').childElementCount>180)$('console').firstElementChild.remove();
  $('console').scrollTop=$('console').scrollHeight;
}
function download(name,data,type) {const url=URL.createObjectURL(new Blob([data],{type}));const a=document.createElement('a');a.href=url;a.download=name;a.click();setTimeout(()=>URL.revokeObjectURL(url),10000);}
function signedIn() {return Boolean(auth?.authenticated);}
function makeApi() {api=new ApsClient({getAccessToken:options=>auth.getAccessToken(options),transport:$('transport').value});}
function busyState(value,label='') {
  busy=value;operationLabel=label;
  for(const id of ['hub-select','transport','refresh','select-all','project-search','choose-directory','destination-type','mode','retention','force-full','cleanup','scan','sign-out']) $(id).disabled=value;
  document.querySelectorAll('[data-project]').forEach(input=>input.disabled=value);
  $('cancel').hidden=!value;
  $('backup').disabled=value||!plan?.projects.length||(!$('destination-type').value.includes('zip')&&!directory);
  if(value){$('summary-status').textContent=label;$('summary-note').textContent='Keep this tab open';}
  else renderSummary();
}
function clearPlan() {plan=null;lastRun=null;progressFiles=[];$('run-progress').value=0;renderSummary();renderTrees();renderMetrics();busyState(false);}
function renderSummary() {
  $('summary-projects').textContent=`${selected.size} / ${projects.length}`;
  $('summary-files').textContent=plan?plan.files.length:'—';
  $('summary-size').textContent=plan?size(sum(plan.files)):'—';
  $('summary-status').textContent=busy?operationLabel:lastRun?(lastRun.complete?'Complete':'Incomplete'):plan?(plan.errors.length?'Scan partial':'Ready to back up'):'Ready to scan';
  $('summary-note').textContent=lastRun?`${lastRun.id.slice(0,8)} · ${plural(lastRun.errors.length,'error')}`:plan?`${plural(plan.projects.filter(p=>p.complete).length,'project')} scanned completely`:'Choose projects, then scan';
  $('selected-summary').textContent=`${selected.size} of ${projects.length} projects included`;
  $('source-name').textContent=hub?.name||'Autodesk hub';
  $('hub-context').textContent=hub?`${hub.name} · LIVE APS DATA`:'AUTHORIZED AUTODESK WORKSPACE';
  $('source-count').textContent=plan?`${plural(plan.files.length,'file')} · ${size(sum(plan.files))}`:'Not scanned';
}
function renderProjects() {
  const term=$('project-search').value.trim().toLowerCase();
  const visible=projects.filter(p=>`${p.name} ${p.id}`.toLowerCase().includes(term));
  $('project-list').innerHTML=visible.length?visible.map(p=>`<label class="project-row"><input type="checkbox" data-project="${esc(p.id)}" aria-label="Include ${esc(p.name)}" ${selected.has(p.id)?'checked':''} ${busy?'disabled':''}><span class="project-initials">${esc(p.name.slice(0,2).toUpperCase())}</span><span class="project-text"><span class="project-name">${esc(p.name)}</span><span class="project-type">${esc(p.id)}</span></span><span class="project-size">${plan?.projects.find(x=>x.id===p.id)?.complete?'Scanned':'Accessible'}</span></label>`).join(''):'<div class="small-empty">No matching accessible projects.</div>';
  $('select-all').textContent=selected.size===projects.length?'Clear selection':'Select all';
  renderSummary();
}
function displayFiles() {return (lastRun?.manifest?.files || lastRun?.files || progressFiles).filter(file=>!file.pending);}
function fileTree(files,side) {
  if(!files.length)return `<div class="empty-state"><h3>${side==='source'?'No files loaded yet':'No backed-up files this session'}</h3><p>${side==='source'?'Scan selected projects to load real APS data.':'Choose a destination and start a backup.'}</p></div>`;
  const groups=new Map();files.forEach((file,index)=>{if(!groups.has(file.projectId))groups.set(file.projectId,[]);groups.get(file.projectId).push({file,index});});
  return [...groups].map(([id,list],groupIndex)=>{
    const project=projects.find(p=>p.id===id)||plan?.projects.find(p=>p.id===id);
    const rows=list.slice(0,150);
    return `<details class="tree-project" ${groupIndex===0?'open':''}><summary><span class="folder-symbol" aria-hidden="true">▰</span>${esc(project?.name||id)}<small>${plural(list.length,'file')}</small></summary><div class="tree-files">${rows.map(({file,index})=>`<button class="file-row" data-file-index="${index}" data-side="${side}" aria-label="Inspect ${esc(file.name||file.path.split('/').at(-1))}"><span class="file-extension">${esc(file.path.split('.').at(-1).slice(0,5).toUpperCase())}</span><span class="file-name">${esc(file.path.split('/').slice(1).join('/'))}</span><span class="file-size">${size(file.size)}</span><span class="file-version">v${esc(file.version??'?')}</span></button>`).join('')}${list.length>150?`<p class="tree-limit">Showing 150 of ${list.length} files. All discovered files are included in the backup.</p>`:''}</div></details>`;
  }).join('');
}
function renderTrees() {$('source-tree').innerHTML=fileTree(plan?.files||[],'source');const output=displayFiles();$('backup-tree').innerHTML=fileTree(output,'backup');$('destination-count').textContent=output.length?plural(output.length,'file'):'No backup this session';}
function renderMetrics() {
  const r=lastRun;
  $('metric-downloaded').textContent=r?r.downloaded:'—';$('metric-reused').textContent=r?r.unchanged+r.copied:'—';$('metric-deleted').textContent=r?r.removed:'—';$('metric-result').textContent=r?(r.complete?'Complete':'Partial'):'—';
  $('metric-download-bytes').textContent=r?size(r.bytesDownloaded):'Transferred bytes';$('metric-reused-bytes').textContent=r?size(r.bytesReused):'Unchanged or copied files';$('metric-result-note').textContent=r?`${plural(r.errors.length,'error')} · ${plural(r.warnings?.length||0,'warning')}`:'No run yet';
}
function renderHistory() {
  $('history-count').textContent=runs.length;
  $('history-list').innerHTML=runs.length?[...runs].reverse().map(r=>`<article class="panel history-card"><div class="panel-heading"><div class="history-id"><h2>${esc(r.id.slice(0,8))}</h2><span class="run-badge ${r.complete?'':'error'}">${r.complete?'COMPLETE':'INCOMPLETE'}</span></div><p>${esc(r.mode)} · ${esc(r.finishedAt)} · ${esc(r.destinationName)}</p></div><div class="history-note">${r.downloaded} downloaded · ${r.unchanged+r.copied} reused · ${r.removed} removed · ${size(r.bytesDownloaded)} transferred${r.errors.length?`<details><summary>${plural(r.errors.length,'error')} to review</summary><ul>${r.errors.map(e=>`<li>${esc(e.message||e)}</li>`).join('')}</ul></details>`:''}</div></article>`).join(''):'<div class="history-empty"><h2>No backup runs yet</h2><p>Completed and incomplete browser runs will appear here.</p></div>';
}
function renderDestination() {
  const zip=$('destination-type').value==='zip';
  $('choose-directory').hidden=zip;$('directory-name').hidden=zip;$('mode').disabled=zip||busy;
  $('retention-wrap').hidden=zip||$('mode').value!=='versioned';$('cleanup-wrap').hidden=zip||$('mode').value!=='sync';
  $('destination-help').textContent=zip?'ZIP creates a fresh snapshot, limited to 64 MiB of source files to bound browser memory. No local sync or automated retention is applied.':canChooseDirectory?'Choose an empty dedicated folder for the first run. Existing browser backups must match this user, hub, and application.':'Local-folder access is unavailable in this browser. Choose ZIP, or use a browser supporting directory access over HTTPS.';
  $('destination-path').textContent=zip?'Download a ZIP snapshot':directory?`${directory.name}/${$('mode').value==='sync'?'sync':'versions'}`:'Choose a dedicated folder';
  $('topology-mode').textContent=zip?'ZIP SNAPSHOT':$('mode').value==='sync'?'IN-PLACE SYNC':'VERSIONED FILES';
  $('backup').textContent=zip?'Download ZIP backup':'Start backup';
  busyState(busy,operationLabel);
  if(zip)$('mode').disabled=true;
}
function navigate() {
  const requested=location.hash.slice(1),view=['workspace','history','setup','schedules'].includes(requested)?requested:'workspace';
  for(const name of ['workspace','history','setup','schedules']) {const element=$(name+'-view');if(element)element.hidden=name!==view||(name!=='setup'&&!signedIn());}
  $('auth-view').hidden=signedIn()||view==='setup';
  document.querySelectorAll('[data-nav]').forEach(a=>{const active=a.dataset.nav===view;a.classList.toggle('active',active);if(active)a.setAttribute('aria-current','page');else a.removeAttribute('aria-current');});
  $('page-name').textContent={workspace:'Backup workspace',history:'Run history',setup:'Setup & scope',schedules:'Unattended schedules'}[view];
  $('sign-out').hidden=!signedIn();
}
function progress(event) {
  if(event.kind!=='transferring')log(event.message,event.kind);
  if(event.phase==='scan') {if(event.kind==='file')$('summary-files').textContent=event.total;}
  else if(event.total)$('run-progress').value=Math.min(99,Math.round((event.completed||0)/event.total*100));
  $('run-status').textContent=event.kind==='transferring'?`${event.message} · ${size(event.loaded)} / ${size(event.totalBytes)}`:event.message;
  if(['downloaded','copied','unchanged'].includes(event.kind)&&event.file)progressFiles.push(event.file);
}
async function refreshHubs() {
  if(busy)return;
  busyState(true,'Connecting');controller=new AbortController();notice('');
  try {
    makeApi();
    profile=await api.getProfile({signal:controller.signal});
    if(!profile.id)throw new Error('Autodesk did not return a user identity. A verified user ID is required for backup ownership.');
    window.dispatchEvent(new Event('forma-session-change'));
    $('account-label').textContent=profile.name;$('identity-label').textContent=profile.name;$('connection-label').textContent='Authorized Autodesk account';
    hubs=await api.listHubs({signal:controller.signal});
    $('hub-select').innerHTML=hubs.length?hubs.map(h=>`<option value="${esc(h.id)}">${esc(h.name)}${h.region?' · '+esc(h.region):''}</option>`).join(''):'<option>No accessible hubs</option>';
    const next=hubs.find(h=>h.id===hub?.id)||hubs[0];hub=next;
    projects=next?await api.listProjects(next.id,{signal:controller.signal}):[];selected=new Set(projects.map(p=>p.id));
    if(next)$('hub-select').value=next.id;
    clearPlan();renderProjects();
    log(`Connected to Autodesk. ${plural(hubs.length,'hub')} and ${plural(projects.length,'project')} available in the selected hub.`);
    if(!hubs.length)notice('No hubs were returned. Check application provisioning, project membership, and Data Management permissions.');
    else if(api.warnings.length)notice(api.warnings.join(' '));
  } catch(error) {if(error.name!=='AbortError'){notice(error.message,true);log(error.message,'error');}}
  finally {busyState(false);navigate();renderDestination();}
}
async function changeHub() {
  const next=hubs.find(h=>h.id===$('hub-select').value);if(!next||busy)return;
  hub=next;directory=null;$('directory-name').textContent='No folder selected';clearPlan();
  busyState(true,'Loading projects');controller=new AbortController();
  try {projects=await api.listProjects(hub.id,{signal:controller.signal});selected=new Set(projects.map(p=>p.id));renderProjects();notice('');}
  catch(error){notice(error.message,true);projects=[];selected.clear();renderProjects();}
  finally{busyState(false);renderDestination();}
}
async function scan() {
  if(busy||!selected.size||!hub)return;
  busyState(true,'Scanning');controller=new AbortController();lastRun=null;progressFiles=[];notice('');$('run-progress').value=0;
  try {
    plan=await scanProjects(api,hub,projects.filter(p=>selected.has(p.id)),{signal:controller.signal,onProgress:progress});
    $('scan-status').textContent=`${plural(plan.files.length,'file')} discovered across ${plural(plan.projects.length,'project')}${plan.errors.length?' · partial scan':''}.`;
    $('run-status').textContent=plan.errors.length?'Scan incomplete. Backups will be marked incomplete; review the reported items.':'Scan complete. Choose a destination and start your backup.';
    if(plan.errors.length)notice(`${plural(plan.errors.length,'scan error')}. Undownloadable or inaccessible items are reported, never replaced by placeholders.`,true);
  } catch(error){plan=null;notice(error.name==='AbortError'?'Scan cancelled.':error.message,true);}
  finally{busyState(false);renderProjects();renderSummary();renderTrees();renderMetrics();renderDestination();}
}
function identity(){return{hubId:hub.id,userId:profile.id,clientId:config.clientId};}
async function runBackup() {
  if(busy||!plan?.projects.length)return;
  const zip=$('destination-type').value==='zip';if(!zip&&!directory)return;
  busyState(true,'Backing up');controller=new AbortController();progressFiles=[];notice('');$('run-progress').value=0;
  const execute=async()=>{
    if(zip){const result=await createArchiveBackup({api,plan,identity:identity(),signal:controller.signal,onProgress:progress});download(result.filename,result.bytes,'application/zip');return result.run;}
    return backupToDirectory({api,plan,directory,identity:identity(),mode:$('mode').value,retention:$('retention').value==='all'?undefined:Number($('retention').value),forceFull:$('force-full').checked,removeObsolete:$('cleanup').checked,signal:controller.signal,onProgress:progress});
  };
  try {
    log(`Starting ${zip?'ZIP snapshot':$('mode').value+' backup'} for ${plural(plan.projects.length,'project')}.`);
    const lockName=`forma-backup-web:${hub.id}:${directory?.name||'zip'}`;
    lastRun=navigator.locks?await navigator.locks.request(lockName,{ifAvailable:true},lock=>{if(!lock)throw new Error('Another tab is using this backup destination.');return execute();}):await execute();
    lastRun.finishedAt=new Date().toISOString();runs.push(lastRun);
    $('run-progress').value=100;$('run-status').textContent=lastRun.complete?'Backup complete.':'Backup incomplete. Review the error list before relying on this run.';
    log(`${lastRun.complete?'COMPLETE':'INCOMPLETE'} · ${lastRun.downloaded} downloaded · ${lastRun.unchanged+lastRun.copied} reused · ${lastRun.removed} removed.`);
    if(!lastRun.complete)notice(lastRun.errors.map(e=>e.message||e).join('\n'),true);
    if(lastRun.warnings?.length)notice([lastRun.complete?'Backup complete with warnings.':'Backup incomplete. Review the activity log and errors.',...lastRun.warnings.map(e=>e.message||e)].join('\n'),!lastRun.complete);
    toast(lastRun.complete?'Backup complete.':'Backup incomplete. Review errors in run history.');
  } catch(error) {notice(error.name==='AbortError'?'Backup cancelled. Review the destination and run status before relying on this backup.':error.message,true);log(error.message,'error');}
  finally {busyState(false);renderSummary();renderTrees();renderMetrics();renderHistory();renderDestination();}
}
function requestBackup() {
  const destructive=$('destination-type').value==='directory'&&(($('mode').value==='sync'&&$('cleanup').checked)||($('mode').value==='versioned'&&$('retention').value!=='all'));
  if(!destructive)return runBackup();
  $('cleanup-description').textContent=$('mode').value==='sync'?'Remove obsolete manifest-tracked local files after each selected project is successfully enumerated and backed up? Untracked files and failed or unselected projects are preserved.':`Retain ${$('retention').value} completed local versions and remove older validated versions? Folders containing untracked local content are preserved.`;
  $('cleanup-dialog').showModal();
}
function inspectFile(index,side) {
  const file=(side==='source'?plan?.files:displayFiles())?.[index];if(!file)return;
  $('file-name').textContent=file.name||file.path.split('/').at(-1);
  const fields={Path:file.path,'Project ID':file.projectId,'Item ID':file.id,'Version ID':file.versionId||'Unavailable',Version:file.version??'Unavailable',Modified:file.modifiedAt||'Unavailable',Size:size(file.size)};
  $('file-details').replaceChildren(...Object.entries(fields).flatMap(([key,value])=>{const dt=document.createElement('dt'),dd=document.createElement('dd');dt.textContent=key;dd.textContent=value;return[dt,dd];}));$('file-dialog').showModal();
}
function signOut() {
  controller?.abort();auth?.logout();profile=undefined;hubs=[];hub=undefined;projects=[];selected.clear();plan=null;directory=null;lastRun=null;runs=[];progressFiles=[];logs=[];$('console').replaceChildren();$('account-label').textContent='Signed out';$('identity-label').textContent='Read-only access to authorized Autodesk project files.';$('connection-label').textContent='Autodesk sign-in required';renderHistory();notice('Local session cleared. Your downloaded files remain on your device.');window.dispatchEvent(new Event('forma-session-change'));navigate();
}

$('sign-in').addEventListener('click',()=>auth?.login().catch(error=>notice(error.message,true)));
$('sign-out').addEventListener('click',signOut);$('refresh').addEventListener('click',refreshHubs);$('hub-select').addEventListener('change',changeHub);
$('transport').addEventListener('change',()=>{clearPlan();refreshHubs();});
$('project-search').addEventListener('input',renderProjects);
$('project-list').addEventListener('change',event=>{const id=event.target.dataset.project;if(!id||busy)return;event.target.checked?selected.add(id):selected.delete(id);clearPlan();renderProjects();});
$('select-all').addEventListener('click',()=>{selected=selected.size===projects.length?new Set():new Set(projects.map(p=>p.id));clearPlan();renderProjects();});
$('choose-directory').addEventListener('click',async()=>{if(!canChooseDirectory)return notice('Choose ZIP, or use a browser supporting directory access over HTTPS.',true);try{directory=await window.showDirectoryPicker({id:'forma-backup-live',mode:'readwrite'});$('directory-name').textContent=directory.name;renderDestination();}catch(error){if(error.name!=='AbortError')notice(error.message,true);}});
for(const id of ['destination-type','mode','retention'])$(id).addEventListener('change',renderDestination);
$('scan').addEventListener('click',scan);$('backup').addEventListener('click',requestBackup);$('cancel').addEventListener('click',()=>controller?.abort());
$('cleanup-cancel').addEventListener('click',()=>$('cleanup-dialog').close());$('cleanup-confirm').addEventListener('click',()=>{$('cleanup-dialog').close();runBackup();});
document.querySelectorAll('.tree').forEach(tree=>tree.addEventListener('click',event=>{const row=event.target.closest('[data-file-index]');if(row)inspectFile(Number(row.dataset.fileIndex),row.dataset.side);}));
$('close-file').addEventListener('click',()=>$('file-dialog').close());
$('download-log').addEventListener('click',()=>download('FormaBackupWeb-session.log',logs.join('\n'),'text/plain;charset=utf-8'));
$('download-report').addEventListener('click',()=>download('FormaBackupWeb-runs.json',JSON.stringify(runs.map(({manifest,files,...run})=>run),null,2),'application/json'));
window.addEventListener('hashchange',navigate);
window.addEventListener('beforeunload',event=>{if(busy){event.preventDefault();event.returnValue='';}});
$('callback-url').textContent=callbackUrl;$('setup-callback').textContent=`Callback: ${callbackUrl}`;
if(!canChooseDirectory)$('destination-type').value='zip';
renderHistory();renderDestination();navigate();
try {
  if(!config.clientId) {$('configuration').hidden=false;$('sign-in').disabled=true;}
  else {
    auth=new AuthClient({clientId:config.clientId,redirectUri:callbackUrl});
    $('sign-in').textContent='Sign in with Autodesk ↗';
    if(await auth.initialize()){navigate();await refreshHubs();}
  }
} catch(error){notice(error.message,true);$('sign-in').disabled=!auth;}
// Schedules share the authenticated public-client session but run on the configured worker.
export function sessionContext(){return{auth,profile,hub,projects,selected:[...selected],plan,busy};}
export {notice,log,download,esc,size,navigate};
initSchedules({getContext:sessionContext,workerUrl:config.workerUrl,notice,esc,size});
