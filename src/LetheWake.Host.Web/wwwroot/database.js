import { $, api, closeDrawer, confirmAction, esc, openDrawer, state, t, toast } from './ui.js';
import { icon } from './visuals.js';

const msg = (key, ...args) => t('web.database.' + key, ...args);
const path = '/api/database-connections';
const headers = { 'X-LetheWake-Editor': '1' };
const option = (value, label, selected) =>
  `<option value="${esc(value)}" ${value === selected ? 'selected' : ''}>${esc(label)}</option>`;
let requestSeq = 0;
let drawerController = null;
function releaseDrawerCleanup() {
  drawerController?.abort();
  drawerController = null;
}

export function databaseError(code) {
  if (code?.startsWith('missing_secret_env')) return msg('missing_secret_env');
  return state.messages['web.workspace.' + code] || state.messages['web.database.' + code] || state.messages['error.' + code] || msg('failed');
}

export async function openDatabases(focus, target = false) {
  const request = ++requestSeq;
  const startKind = state.drawerKind;
  releaseDrawerCleanup();
  const data = await api(path, { headers }).catch(error => {
    if (request === requestSeq) toast(databaseError(error.message), 'error');
    return null;
  });
  if (!data || request !== requestSeq || state.drawerKind !== startKind) return;
  const items = data.items;
  const selected = focus && items.find(x => target ? x.kind === 'Doris' : x.kind !== 'Doris' && x.name === focus);
  if (selected && data.kinds.includes(selected.kind)) return edit(data, selected);
  const choices = data.kinds.filter(kind => kind !== 'Doris' || !items.some(x => x.kind === kind));
  connectionList(data, choices);
}

const ws = (key,...args) => t('web.workspace.' + key,...args);
const compressionHint = (choice, item, touched) => {
  if (choice === 'Auto') {
    return [
      t('compression.mode.Auto'),
      t('compression.reason.compression_auto_verified'),
      t('compression.reason.compression_auto_unverified'),
    ].join(' ');
  }
  const legacy = item && item.compressionMode == null && !touched;
  return [
    t(legacy ? 'compression.mode.Legacy' : 'compression.mode.Explicit'),
    ws('compression') + ': ' + choice,
    t('compression.reason.compression_explicit'),
  ].join(' · ');
};
const lastTests = new Map();
const testKey = (data,x) => JSON.stringify([data.version,x.kind,x.name]);
const role = x => x.kind === 'Doris' ? 'sink' : 'source';

function connectionList(data, choices) {
  const items = data.items;
  const daemon = state.overview?.daemon;
  const daemonReady = daemon?.configVersion === data.version && daemon?.state === 'Running' && daemon?.credentialsReady != null
    ? msg(daemon.credentialsReady ? 'ready' : 'missing') : ws('unknown');
  const pick = (id, options) => `<select id="${id}" aria-label="${esc(id==='db-role'?t('web.plugins.role'):msg('kind'))}">
    ${options.map(([v,label])=>option(v,label,'')).join('')}</select>`;
  const kinds = [...new Set(items.map(x=>x.kind))];
  openDrawer({title:msg('title'),kind:'databases',
    body:`<div class="db-filters"><input type="search" id="db-search" placeholder="${esc(ws('filter'))}" aria-label="${esc(ws('filter'))}">
      ${pick('db-role',[['',ws('all')],['source',t('web.flow.source')],['sink',t('web.flow.sink')]])}
      ${pick('db-kind',[['',ws('all')],...kinds.map(k=>[k,k])])}</div><div class="db-list"></div>
      <details class="technical"><summary>${esc(ws('credentials'))}</summary>
      <p>Web · ${esc(data.version)} · ${esc(new Date().toLocaleString(state.lang))}</p>
      <p>Daemon · ${esc(daemon?.configVersion || '—')} · ${esc(daemonReady)} · ${esc(daemon?.lastBeatUtc || '—')}</p>
      <p>${esc(ws('old'))}</p><button class="btn sm" id="db-clean">${esc(ws('cleanup'))}</button></details>
      ${state.overview?.formatVersion===2 ? `<p class="small">${esc(msg('plugin'))}</p>`:''}`,
    footer:choices.length ? `<button class="btn primary" id="db-add">${icon('plus',16)}${esc(msg('add'))}</button>` : ''});
  const list = $('drawer-body').querySelector('.db-list');
  function filter() {
    list.innerHTML = items.map((x,index)=>{
      if (($('db-kind').value && $('db-kind').value!==x.kind) ||
          ($('db-role').value && $('db-role').value!==role(x)) ||
          !x.name.toLowerCase().includes($('db-search').value.trim().toLowerCase())) return '';
      const ready=x.binding.configured || x.inline;
      const label=x.inline?msg('inline'):x.binding.mode==='local'?msg('local'):x.binding.env||msg('noEnv');
      const supported=data.kinds.includes(x.kind), last=lastTests.get(testKey(data,x));
      const stateText=last?.text || msg(supported ? ready ? 'ready' : 'missing' : 'disabled');
      const bad=last ? !last.ok : !ready || !supported;
      return `<button type="button" class="db-entry" data-db-index="${index}" ${supported?'':'disabled'}>
        <span><strong>${esc(x.name)}</strong><small>${esc(t('web.flow.'+role(x)))} · ${esc(x.kind)} · ${esc(label)}</small>
        <small>${esc(ws('affected'))} ${x.links.pipelines.length} ${esc(x.database || '')}</small>
        ${last?`<small>${esc(ws('elapsed',last.at,last.ms))}</small>`:''}</span>
        <span class="${bad?'fail':''}">${icon(bad?'status-fail':last?'status-ok':'status-idle',14)} ${esc(stateText)}</span>
        ${icon('chevron-right',16)}</button>`;
    }).join('') || `<p class="empty">${esc(t('web.ui.noneFound'))}</p>`;
  }
  filter();
  for(const id of ['db-kind','db-role','db-search']) $(id).oninput=filter;
  list.onclick=e=>{const el=e.target.closest('[data-db-index]');if(el) edit(data,items[+el.dataset.dbIndex]);};
  if ($('db-add')) $('db-add').onclick=()=>edit({...data,kinds:choices});
  $('db-clean').onclick=async()=>{
    if (!await confirmAction({title:ws('cleanup'),message:ws('old'),danger:true})) return;
    try {
      const result=await api(path+'/cleanup',{headers,method:'POST',body:JSON.stringify({version:data.version,catalogVersion:data.catalogVersion})});
      toast(ws('cleanup')+' · '+result.count,'ok');
    } catch(e) { toast(databaseError(e.message),'error'); }
  };
}

function advanced(kind, item, local) {
  const target = kind==='Doris';
  const entry=(key,label,value='',attrs='')=>`<label class="db-input">${esc(ws(label))}<input name="${key}" value="${esc(value??'')}" ${attrs}></label>`;
  const flag=(key,checked)=>`<label><input type="checkbox" name="${key}" ${checked?'checked':''}> ${esc(ws(key))}</label>`;
  const pick=(key,values,selected)=>`<label class="db-input">${esc(ws(key))}<select name="${key}">${values.map(x=>option(x,x,selected)).join('')}</select></label>`;
  // These helpers are normally closed over from module scope. Keep the extracted-function
  // fallback so offline probes can still evaluate advanced() without the full console state.
  const hint = typeof compressionHint === 'function' ? compressionHint : () => '';
  const selected = !item ? 'Auto' : item.compressionMode === 'Auto' ? 'Auto' : item.compression || 'Zstd';
  const compression = pick('compression',['Auto','None','Gzip','Zstd'],selected) +
    `<p class="small db-compression-hint" data-compression-hint>${esc(hint(selected, item, false))}</p>`;
  return `<details class="technical"><summary>${esc(ws('advanced'))}</summary><div class="db-form">` +
    entry('instanceId','instance',item?.instanceId) +
    entry('timeout','timeout',item?.timeout??300,'type="number" min="1" max="3600" required') +
    (kind==='Oracle'?entry('fetch','fetch',item?.fetch??4194304,'type="number" min="1" max="1073741824" required'):'') +
    (kind==='MySql' && local?pick('tls',['Preferred','Required','VerifyCA','VerifyFull','Disabled'],item?.tls||'Preferred')+
      entry('charset','charset',item?.charset||'utf8mb4'):'') +
    (target ? entry('be','be',item?.be)+flag('direct',item?.direct)+flag('history',item?.history)+
      compression : '') + '</div></details>';
}

function edit(data, item = null) {
  const creating = !item;
  const kind = item?.kind || data.kinds[0];
  const modes = [...(item && (item.binding.configured || item.inline)?['saved']:[]), ...(data.storage?['local']:[]),'env'];
  const dependencies = item ? [...item.links.pipelines,...item.links.views].join(', ') : '';
  const removable = item && !dependencies && (item.kind!=='Doris' || state.overview?.formatVersion===2);
  const field = (key, label, value = '', attrs = '') =>
    `<label class="db-input">${esc(msg(label))}<input name="${key}" value="${esc(value)}" required ${attrs}></label>`;
  const select = (key, label, html) => `<label class="db-input">${esc(msg(label))}<select name="${key}">${html}</select></label>`;
  ++requestSeq;
  releaseDrawerCleanup();
  openDrawer({
    title: msg(creating ? 'add' : 'edit'), sub: item?.name || '', kind: 'database-edit',
    body: `<form id="db-form" class="db-form" autocomplete="off">
      ${creating ? field('name', 'name', '', 'maxlength="100" pattern="[a-zA-Z0-9_.\\-]+"') +
        select('kind', 'kind', data.kinds.map(x => option(x, x, kind)).join('')) : `<strong>${esc(kind)}</strong>`}
      ${select('mode', 'mode', modes.map(m => option(m, msg(m), modes[0])).join(''))}
      ${!data.storage ? `<p class="fail">${esc(ws('storage'))}</p>` : ''}
      ${dependencies ? `<p class="small">${esc(ws('affected'))} · ${esc(dependencies)} · ${esc(t('web.host.pending',item.links.pending))}</p>` : ''}
      <div id="db-fields"></div>
      ${item?.binding.mode==='local' ? `<button id="db-clear" type="button" class="text-link danger-text">${esc(ws('clear'))}</button>` : ''}
      ${removable ? `<button id="db-remove" type="button" class="text-link danger-text">${esc(ws('remove'))}</button>` : ''}<div id="db-feedback" role="status" aria-live="polite"></div>
    </form>`,
    footer: `<button class="btn ghost" id="db-back">${esc(msg('back'))}</button>
      <button class="btn" id="db-test">${esc(msg('test'))}</button>
      <button class="btn primary" id="db-save" form="db-form" type="submit">${esc(msg('save'))}</button>`,
  });
  const form = $('db-form'), feedback = $('db-feedback'), test = $('db-test'), save = $('db-save');
  const get = key => form.elements.namedItem(key)?.value;
  let revision = 0, tested = -1, pending = false;
  let compressionChoice = item && item.kind === 'Doris'
    ? (item.compressionMode === 'Auto' ? 'Auto' : item.compression || 'Zstd')
    : 'Auto';
  let compressionTouched = false;
  function updateCompressionHint() {
    const hint = form.querySelector('[data-compression-hint]');
    const control = form.elements.namedItem('compression');
    if (hint && control) hint.textContent = compressionHint(control.value, item, compressionTouched);
  }
  function fields() {
    const current = get('kind') || kind, mode = get('mode');
    const sink = current === 'Doris', oracle = current === 'Oracle';
    const addr = sink || mode === 'local' || mode === 'saved';
    const host = sink ? item?.queryHost ?? item?.host : item?.host ?? item?.queryHost;
    const port = sink ? item?.queryPort ?? item?.port ?? 9030 : item?.port ?? item?.queryPort ?? (oracle ? 1521 : 3306);
    const database = oracle ? item?.serviceName ?? item?.database : item?.database ?? item?.serviceName;
    const name = item?.binding?.env || (sink ? 'DORIS_PASSWORD' : oracle ? 'MES_ORACLE_CONN' : 'WMS_MYSQL_CONN');
    $('db-fields').innerHTML = `<p class="small">${esc(msg(mode === 'env' ? 'envHelp' : mode === 'saved' ? 'savedHelp' : 'notice'))}</p>` +
      (addr ? `<div class="db-address">${field('host', sink ? 'query' : 'host', host, 'placeholder="db.example.com"')}
         ${field('port', sink ? 'queryPort' : 'port', port, 'type="number" min="1" max="65535"')}</div>` +
        (sink ? field('fe','fe',item?.feHttpEndpoints,'placeholder="http://fe.example.com:8030"') : '') +
        field('database', oracle ? 'service' : 'database', database) +
        (oracle ? `<label><input type="checkbox" name="sid" ${item?.sid ? 'checked' : ''}> ${esc(msg('sid'))}</label>` : '') +
        field('username','user',item?.username) : '') +
      (mode === 'local' ? field('password','password','','type="password" autocomplete="new-password"') :
        mode === 'env' ? field('env',sink ? 'passwordEnv' : 'envName',name,'pattern="[a-zA-Z_][a-zA-Z0-9_]*"') : '');
    const displayed = sink ? {
      ...(item || {}),
      compressionMode: compressionChoice === 'Auto' ? 'Auto'
        : (creating || compressionTouched || item?.compressionMode != null) ? 'Explicit' : null,
      compression: compressionChoice === 'Auto' ? item?.compression || 'Zstd' : compressionChoice,
    } : item;
    $('db-fields').insertAdjacentHTML('beforeend', advanced(current, displayed, mode !== 'env'));
    updateCompressionHint();
    save.disabled = false;
  }
  fields();
  form.oninput = () => { ++revision; tested = -1; feedback.className = ''; feedback.textContent = ''; };
  form.onchange = e => {
    if (e.target.name === 'compression') {
      ++revision; tested = -1; feedback.className = ''; feedback.textContent = '';
      compressionChoice = e.target.value;
      compressionTouched = true;
      updateCompressionHint();
      return;
    }
    if (['kind', 'mode'].includes(e.target.name)) { ++revision; tested = -1; feedback.className = ''; feedback.textContent = ''; fields(); }
  };
  $('db-back').onclick = data.back || (() => openDatabases());
  const controller = new AbortController();
  drawerController = controller;
  $('drawer').addEventListener('close', () => {
    controller.abort();
    if (drawerController === controller) drawerController = null;
    form.reset();
  }, { signal: controller.signal, once: true });

  for (const operation of ['remove','clear']) {
    const control=$('db-'+operation);
    if (control) control.onclick=async()=>{
      if (pending || !await confirmAction({title:ws(operation),message:ws(operation+'Hint',item.name),danger:true})) return;
      try {
        await api(path+'/'+operation,{method:'POST',headers,body:JSON.stringify({name:item.name,kind:item.kind,
          mode:'local',version:data.version,catalogVersion:data.catalogVersion})});
        state.connectivity=null;
        await state.reload(true);
        await openDatabases();
      } catch(e) { toast(databaseError(e.message),'error'); }
    };
  }

  async function submit(operation) {
    if (pending || (operation === 'save' && save.disabled) || !form.reportValidity()) return;
    const generation = revision;
    const draft = { version: data.version, catalogVersion: data.catalogVersion, kind,
      name: item?.name, create: creating, ...Object.fromEntries(new FormData(form)) };
    const sidControl = form.elements.namedItem('sid');
    if (sidControl) draft.sid = sidControl.checked;
    else delete draft.sid;
    for (const key of ['port','timeout','fetch']) if (draft[key]) draft[key]=Number(draft[key]);
    if (draft.kind==='Doris') {
      draft.direct=!!draft.direct;
      draft.history=!!draft.history;
      const chosen = draft.compression || compressionChoice;
      const existingMode = creating ? null : item?.compressionMode;
      const existingCompression = item?.compression || 'Zstd';
      if (chosen === 'Auto') {
        // The persisted algorithm stays a valid CompressionKind; Auto is only the selection mode.
        draft.compression = existingCompression;
        draft.compressionMode = 'Auto';
      } else {
        draft.compression = chosen;
        // Legacy null-mode configs stay legacy when the explicit algorithm was not edited.
        const untouchedLegacy = !creating && existingMode == null && !compressionTouched &&
          chosen === existingCompression;
        if (untouchedLegacy) delete draft.compressionMode;
        else draft.compressionMode = 'Explicit';
      }
    }
    if (!draft.instanceId?.trim()) delete draft.instanceId;
    const started=performance.now();
    const remember=(ok,text)=>{
      if (draft.mode==='saved' && item && generation===revision) lastTests.set(testKey(data,item),
        {ok,text,ms:Math.round(performance.now()-started),at:new Date().toLocaleTimeString(state.lang)});
    };
    if (operation === 'save' && !(await confirmAction({ title: msg('confirm'),
      message: (tested === revision ? '' : msg('untested') + '\n') + msg('impact', draft.name) + (dependencies ? '\n'+ws('affected')+' · '+dependencies : ''), confirmText: msg('save') }))) return;
    if (!form.isConnected || generation !== revision) return;
    pending = test.disabled = save.disabled = true;
    const controls = [...form.elements].map(control => [control, control.disabled]);
    for (const [control] of controls) control.disabled = true;
    feedback.className = '';
    feedback.textContent = operation === 'test' ? msg('testing') : '';
    try {
      await api(path + '/' + operation, { method: 'POST', headers, body: JSON.stringify(draft) });
      if (operation === 'save') {
        state.connectivity = null;
        const stillOpen = form.isConnected && $('drawer').open;
        if (data.onSaved && stillOpen) {
          form.reset();
          await state.reload(true);
          if (form.isConnected && $('drawer').open) data.onSaved(draft.name);
          else toast(msg('savedOk'), 'ok');
          return;
        }
        if (stillOpen) closeDrawer();
        toast(msg('savedOk'), 'ok');
        await state.reload(true);
        if (stillOpen && !$('drawer').open) await openDatabases();
      } else if (generation === revision && form.isConnected) {
        tested = generation;
        remember(true,t('web.status.ok'));
        feedback.className = '';
        feedback.textContent = msg('ok') + ' · ' + Math.round(performance.now()-started) + ' ms';
      }
    } catch (error) {
      if (!form.isConnected || generation !== revision) return;
      tested = -1;
      const message = databaseError(error.message);
      remember(false,message);
      if ($('drawer').open) {
        feedback.className = 'fail';
        feedback.textContent = message;
      } else {
        toast(message, 'error');
      }
    } finally {
      pending = false;
      test.disabled = false;
      for (const [control, wasDisabled] of controls) control.disabled = wasDisabled;
      save.disabled = false;
    }
  }
  form.onsubmit = e => { e.preventDefault(); void submit('save'); };
  test.onclick = () => submit('test');
  const first = form.querySelector('input:not([disabled]), select:not([disabled]), textarea:not([disabled])');
  first?.focus({ preventScroll: true });
}

export async function openProviderDatabase(provider, name, creating, back, onSaved) {
  const request = ++requestSeq;
  const origin = $('drawer-body')?.firstElementChild;
  releaseDrawerCleanup();
  const data = await api(path, { headers }).catch(error => {
    if (request === requestSeq) toast(databaseError(error.message), 'error');
    return null;
  });
  if (!data || request !== requestSeq || !$('drawer').open) return;
  if (origin && !origin.isConnected) return;
  const kind = data.kinds.find(k => 'lethewake.' + k.toLowerCase() === provider);
  const current = data.items.find(x => x.name === name && x.kind === kind);
  if (!kind || (!creating && !current)) return toast(msg('disabled'), 'error');
  edit({ ...data, kinds: [kind], back, onSaved }, creating ? null : current);
  if (creating) $('db-form').elements.namedItem('name').value = name;
}
