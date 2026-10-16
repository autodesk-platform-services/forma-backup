/** The browser controls durable worker jobs; it never stores the worker's APS secrets. */
export function initSchedules({getContext,workerUrl,notice,esc,size}) {
  const $=id=>document.getElementById(id);
  let worker,jobs=[],refreshing=false,pending=false;
  const initialZone=Intl.DateTimeFormat().resolvedOptions().timeZone;
  $('job-timezone').value=initialZone||'UTC';
  function unavailable(message) {$('worker-status').textContent=message;$('job-create').disabled=true;}
  function scope() {const context=getContext();$('schedule-scope').textContent=context.hub?`${context.hub.name} · ${context.selected.length} selected project IDs from Backup workspace.`:'Choose a hub and projects in Backup workspace first.';}
  async function request(path,{method='GET',body}={}) {
    const context=getContext();if(!workerUrl)throw new Error('Configure BACKUP_WORKER_URL to use unattended schedules.');
    if(!context.auth?.authenticated)throw new Error('Sign in with Autodesk to administer worker schedules.');
    const token=await context.auth.getAccessToken();
    let response;
    try {response=await fetch(`${workerUrl}${path}`,{method,headers:{Authorization:`Bearer ${token}`,Accept:'application/json',...(body!==undefined?{'Content-Type':'application/json'}:{})},body:body!==undefined?JSON.stringify(body):undefined,credentials:'omit',cache:'no-store',referrerPolicy:'no-referrer',redirect:'error',signal:AbortSignal.timeout(30000)});}
    catch {throw new Error('The worker could not be reached. Check its HTTPS address, TLS certificate, allowed origins, and network accessibility.');}
    let result;try{result=await response.json();}catch{throw new Error('The worker returned an unreadable response.');}
    if(!response.ok)throw new Error(typeof result.error==='string'?result.error:result.error?.message||result.message||`Worker request failed (${response.status}).`);
    return result;
  }
  function renderJobs() {
    $('worker-jobs').innerHTML=jobs.length?jobs.map(job=>{
      const schedule=job.schedule||{};
      return `<article class="panel job-card"><div class="panel-heading"><div><h2>${esc(job.name)}</h2><p>${esc(schedule.cadence)} at ${esc(schedule.time)} · ${esc(schedule.timeZone)}</p></div><span class="run-badge ${job.enabled?'':'error'}">${job.enabled?'ENABLED':'PAUSED'}</span></div><div class="history-note"><span>${esc(job.mode)} · ${job.allProjects?'All worker-permitted projects':`${job.projectIds?.length||0} project IDs`} · ${job.retention?`${job.retention} retained versions`:'keep all versions'}</span><div class="job-actions"><button class="button" data-job-action="run" data-job="${esc(job.id)}" ${pending?'disabled':''}>Run now</button><button class="button" data-job-action="toggle" data-job="${esc(job.id)}" ${pending?'disabled':''}>${job.enabled?'Pause':'Enable'}</button></div></div></article>`;
    }).join(''):'<section class="panel worker-status">No scheduled jobs. Create a job using the current workspace selection.</section>';
  }
  async function refresh() {
    if(refreshing)return;scope();
    if(!workerUrl){unavailable('Unattended backups are available with the Docker worker. Set BACKUP_WORKER_URL in Vercel to its HTTPS address, then redeploy. Worker credentials belong on the worker, not in this web app.');return;}
    if(!getContext().auth?.authenticated){unavailable('Sign in with an authorized Autodesk operator account to connect to the worker.');return;}
    refreshing=true;$('worker-refresh').disabled=true;
    try {
      const [status,jobResponse,runResponse]=await Promise.all([request('/api/worker/status'),request('/api/worker/jobs'),request('/api/worker/runs')]);
      worker=status;jobs=Array.isArray(jobResponse.jobs)?jobResponse.jobs:[];
      $('worker-status').textContent=`Connected · hub ${status.hubId} · ${status.authMode} authentication · ${status.storageLabel||'Configured backup volume'}${status.running?' · a backup is running':''}`;
      $('job-create').disabled=false;
      renderJobs();
      const runs=Array.isArray(runResponse.runs)?runResponse.runs:[];
      $('worker-runs').innerHTML=runs.length?runs.slice(0,40).map(run=>`<article class="worker-run"><strong>${esc(run.jobName||run.jobId||run.id)}</strong><span>${esc(run.status||'unknown')} · ${esc(run.endedAt||run.startedAt||run.queuedAt||'')}</span>${run.stats?`<small>${run.stats.downloaded||0} downloaded · ${(run.stats.unchanged||0)+(run.stats.copied||0)} reused · ${size(run.stats.bytesDownloaded||0)} transferred</small>`:''}${run.message?`<p>${esc(run.message)}</p>`:''}${run.errors?.length?`<details><summary>${run.errors.length} errors</summary><ul>${run.errors.map(error=>`<li>${esc(error.message||error)}</li>`).join('')}</ul></details>`:''}</article>`).join(''):'No worker runs recorded yet.';
    } catch(error){worker=undefined;unavailable(error.message);notice(error.message,true);}
    finally{refreshing=false;$('worker-refresh').disabled=false;}
  }
  $('job-cadence').addEventListener('change',()=>$('job-weekday-wrap').hidden=$('job-cadence').value!=='weekly');
  $('job-mode').addEventListener('change',()=>$('job-retention').disabled=$('job-mode').value!=='versioned');
  $('job-retention').disabled=true;
  $('worker-refresh').addEventListener('click',refresh);
  $('schedule-form').addEventListener('submit',async event=>{
    event.preventDefault();if(pending)return;
    const context=getContext();
    if(!context.hub||!worker)return notice('Connect to the worker and choose its hub in Backup workspace.',true);
    if(worker.hubId!==context.hub.id)return notice('The workspace hub must match the hub configured on the worker.',true);
    const allProjects=$('job-all').checked;
    if(!allProjects&&!context.selected.length)return notice('Select at least one project in Backup workspace.',true);
    const cadence=$('job-cadence').value;
    const mode=$('job-mode').value;
    const body={name:$('job-name').value.trim(),hubId:context.hub.id,projectIds:allProjects?[]:context.selected,allProjects,mode,retention:mode==='versioned'&&$('job-retention').value!=='all'?Number($('job-retention').value):null,forceFull:false,removeObsolete:mode==='sync'&&$('job-cleanup').checked,schedule:{cadence,time:$('job-time').value,timeZone:$('job-timezone').value.trim(),...(cadence==='weekly'?{weekday:Number($('job-weekday').value)}:{})}};
    pending=true;$('job-create').disabled=true;
    try{await request('/api/worker/jobs',{method:'POST',body});notice('Scheduled backup saved on the persistent worker. It will run without this browser tab.');await refresh();}
    catch(error){notice(error.message,true);}finally{pending=false;$('job-create').disabled=!worker;}
  });
  $('worker-jobs').addEventListener('click',async event=>{
    const button=event.target.closest('[data-job-action]');if(!button||pending)return;
    const job=jobs.find(j=>j.id===button.dataset.job);if(!job)return;
    pending=true;renderJobs();
    try{if(button.dataset.jobAction==='run')await request(`/api/worker/jobs/${encodeURIComponent(job.id)}/run`,{method:'POST',body:{}});else await request(`/api/worker/jobs/${encodeURIComponent(job.id)}`,{method:'PATCH',body:{enabled:!job.enabled}});await refresh();}
    catch(error){notice(error.message,true);}finally{pending=false;renderJobs();}
  });
  window.addEventListener('hashchange',()=>{if(location.hash==='#schedules')refresh();});
  window.addEventListener('forma-session-change',()=>{worker=undefined;jobs=[];$('worker-jobs').replaceChildren();$('worker-runs').textContent='No worker history loaded.';unavailable('Connect with an authorized Autodesk operator account.');if(location.hash==='#schedules'&&getContext().auth?.authenticated)refresh();});
  setInterval(()=>{if(location.hash==='#schedules'&&getContext().auth?.authenticated&&!document.hidden)refresh();},30000);
  scope();if(location.hash==='#schedules')refresh();
}
