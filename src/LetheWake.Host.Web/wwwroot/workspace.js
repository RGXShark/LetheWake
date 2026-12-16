import { $, api, state, t, esc, patch, openDrawer, closeDrawer, confirmAction, toast } from './ui.js';
import { icon } from './visuals.js';

const msg = (key, ...args) => t('web.workspace.' + key, ...args);
let busy = false;
let switching = false;
const btn = (op, key, primary = false) =>
  `<button type="button" class="btn ${primary ? 'primary' : 'sm'}" data-workspace="${op}" data-focus="workspace-${op}">${esc(msg(key))}</button>`;
const actionBtn = (op, key, primary = false) =>
  `<button type="button" class="btn ${primary ? 'primary' : 'sm'}" data-workspace="${op}" data-focus="workspace-${op}"${busy ? ' disabled aria-busy="true"' : ''}>${esc(msg(key))}</button>`;
const headers = { 'X-LetheWake-Editor': '1' };
const url = '/api/workspace';
const status = () => state.overview?.workspace;
function workspaceError(err) {
  const code = err?.message || '';
  return state.messages['web.workspace.' + code] || state.messages['web.database.' + code] || state.messages['error.' + code] ||
    (code === 'local_editor_only' ? t('web.database.local_editor_only') : msg('workspace_failed'));
}

export function renderWorkspace() {
  const panel = $('workspace');
  if (switching) {
    for (const id of ['view-health','list','details']) {
      const node = $(id);
      if (node) node.hidden = true;
    }
    panel.hidden = false;
    patch(panel, `<p class="section" role="status">${esc(msg('working'))}</p>`);
    return true;
  }
  const w = status();
  panel.hidden = !w || w.readOnly || (!w.managed && state.route.page !== 'table' && state.overview?.formatVersion !== 1);
  if (panel.hidden) return false;
  const row = state.route.page === 'table' && state.tables.find(x => x.name === state.route.name);
  if (w.welcome) {
    for (const id of ['view-health','list','details']) {
      const node = $(id);
      if (node) node.hidden = true;
    }
    patch(panel, `<div class="setup section"><h1>${esc(msg('welcome'))}</h1><ol>
      <li class="setup-stage" aria-current="step"><strong>${esc(msg('demo'))}</strong><p>${esc(msg('demoHelp'))}</p>${actionBtn('demo','demo',true)}</li>
      <li class="setup-stage"><strong>${esc(msg('create'))}</strong><p>${esc(t('web.flow.setupHint'))}</p>${actionBtn('create','create')}</li>
      <li class="setup-stage"><strong>${esc(msg('existing'))}</strong><p>${esc(msg('projects'))}</p>${actionBtn('projects','open')}</li>
    </ol></div>`);
    return true;
  }
  const actions = [];
  if (w.managed) actions.push(actionBtn('projects','projects'));
  if (state.overview.formatVersion === 1) actions.push(actionBtn('preview','migrate'));
  if (w.running) actions.push(`<span>${esc(msg('running', w.scheduled, w.interval))}</span>`, actionBtn('stop','stop'));
  else if (row && w.canSchedule && !w.externalDaemonRunning && row.strategy !== 'full' && (row.watermark || row.initialization !== 'RequireFull'))
    actions.push(actionBtn('schedule','schedule'));
  if (w.externalDaemonRunning) actions.push(`<span class="fail" role="status">${esc(msg('external_daemon_running'))}</span>`);
  if (w.error) actions.push(`<span class="fail">${esc(msg('daemon_failed'))}</span>`);
  if (w.demo) {
    const step = !w.orders ? 'full' : !w.appended ? 'append' : w.orders === 5 ? 'inc' : 'again';
    actions.unshift(`<strong>${esc(msg('offline'))}</strong><span>${esc(msg('count',w.orders))}</span>
      ${step === 'append' ? actionBtn('append','append',true) : `<span>${esc(msg(step))}</span>`}
      <a class="text-link" href="#table/orders/preview">${esc(msg('preview'))}${icon('arrow-right',14)}</a>
      ${actionBtn('reset','reset')}`);
  }
  panel.hidden = !actions.length;
  patch(panel,`<div class="workspace-bar">${actions.join('')}</div>`);
  return false;
}

async function submit(op, params = {}) {
  const r = await api(url + '/' + op, {method:'POST', headers,
    body:JSON.stringify({ version:state.overview.configVersion, ...params })});
  if (!r.switching) return r;
  switching = true;
  closeDrawer();
  patch($('workspace'), `<p class="section" role="status">${esc(msg('working'))}</p>`, true);
  try {
    for (let count = 0; count < 60; count++) {
      await new Promise(resolve => setTimeout(resolve, 250));
      try {
        const next = await api('/api/overview', {signal:AbortSignal.timeout(2500)});
        if (next.configVersion === r.version && !next.workspace?.welcome) {
          location.replace(location.pathname + '#overview');
          location.reload();
          return;
        }
      } catch (error) {
        if (count === 59) throw error;
      }
    }
    throw new Error('workspace_failed');
  } catch (error) {
    switching = false;
    throw error;
  }
}

async function projects(create) {
  const {items} = await api(url, {headers});
  openDrawer({kind:'projects', title:msg('projects'), body:`<div class="db-form">
    <label class="db-input">${esc(msg('projectName'))}<input id="project-name" maxlength="64" autocomplete="off" required></label>
    ${btn('new','create',true)}
    ${items.length ? `<label class="db-input">${esc(msg('existing'))}<select id="project-existing">${items.map(x=>`<option>${esc(x)}</option>`).join('')}</select></label>${btn('open','open')}` : ''}
    ${btn('demo','demo')}</div>`});
  $('project-name').addEventListener('input', event => event.target.setCustomValidity(''));
  if (create) $('project-name').focus();
}

async function migration() {
  const r = await submit('preview');
  const s = r.work;
  openDrawer({kind:'migration',title:msg('migrate'), body:`<p>${esc(msg('migrateHelp'))}</p>
    <p class="mono">${esc(r.state)}</p><p>${esc(msg('progress',s.positions.length,s.openBatches,s.pending))}</p>
    ${r.unknownFields?.length ? `<p>${esc(msg('unknownFields'))}</p><ul class="mono">${r.unknownFields.map(x=>`<li>${esc(x)}</li>`).join('')}</ul>` : ''}
    ${r.checks.map(x=>`<details class="technical"><summary>${esc(x.name)} · ${esc(t(x.compatible?'web.status.ok':'web.status.fail'))}</summary>
      <code>${esc(JSON.stringify({ ...x, positions:s.positions.filter(p=>p.tableName===x.name) }))}</code></details>`).join('')}
    <p class="mono">${esc(r.output)}</p>${r.valid?'':`<p class="fail">${esc(msg('migration_blocked'))}</p>`}`,
    footer:r.valid ? btn('migrate','write',true):''});
}

function schedule() {
  const name = state.route.name;
  openDrawer({kind:'schedule',title:msg('schedule'),sub:name,body:`<div class="db-form">
    <p>${esc(msg('scheduleNote'))}</p>
    <label class="db-input">${esc(msg('interval'))}<input type="number" required min="5" max="86400" value="60" id="ws-interval"></label>
    <label class="db-input">${esc(msg('inspect'))}<input type="number" required min="1" max="525600" value="30" id="ws-inspect"></label></div>`,
    footer:btn('start','start',true)});
  $('ws-interval').dataset.pipeline = name;
}

export async function workspaceAction(op) {
  if (busy) return;
  busy = true;
  renderWorkspace();
  try {
    if (op==='create' || op==='projects') return await projects(op==='create');
    if (op==='preview') return await migration();
    if (op==='schedule') {
      if (status()?.externalDaemonRunning) return toast(msg('external_daemon_running'), 'error');
      return schedule();
    }
    if (op==='reset' && !await confirmAction({title:msg('reset'),message:msg('resetHelp')})) return;
    if (op==='open' || op==='new' || op==='reset' || op==='demo') {
      if (op==='new') {
        const input = $('project-name');
        if (!input) return;
        input.setCustomValidity('');
        if (!input.reportValidity()) return;
        const name = input.value.trim();
        if (!name) {
          input.setCustomValidity(msg('invalid_project'));
          input.reportValidity();
          input.focus();
          return;
        }
        return await submit('new', { name });
      }
      const name = op==='open' ? $('project-existing').value : '';
      return await submit(op==='reset'?'demo':op,{name});
    }
    if (op==='migrate') {
      const r=await submit(op);
      closeDrawer();
      toast(msg('copied') + ' ' + r.output,'ok');
      return;
    }
    if (op==='start') {
      if (status()?.externalDaemonRunning) return toast(msg('external_daemon_running'), 'error');
      const inc=$('ws-interval'), check=$('ws-inspect');
      if (!inc.reportValidity() || !check.reportValidity()) return;
      await submit(op,{name:inc.dataset.pipeline,interval:+inc.value,inspect:+check.value});
      closeDrawer();
    } else await submit(op);
    await state.reload(true);
    if (op==='append') location.hash = '#table/orders/runs';
  } catch (err) {
    toast(workspaceError(err), 'error');
  } finally {
    busy = false;
    if (!switching) renderWorkspace();
  }
}
