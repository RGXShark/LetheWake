import { api, confirmAction, esc, fmtNumber, fmtTime, state, t, toast } from './ui.js';
import { icon } from './visuals.js';
import { editorHeaders, withOperatorSession } from './recovery.js';

const msg = (key, ...args) => t('web.replica.' + key, ...args);
const text = (key, ...args) => esc(msg(key, ...args));
const short = id => id && id !== 'none' ? id.slice(0, 8) : msg('none');
const reason = code => state.messages['web.replica.' + code] || state.messages['error.' + code] || msg('failed');

export function renderReplicaPanel(root, options) {
  const path = '/api/recovery/replicas/' + encodeURIComponent(options.tableName);
  const controller = new AbortController();
  const { signal } = controller;
  let data, timer, sequence = 0, busy = false, single = false, notice = '', failure = '';
  const active = () => !signal.aborted && root.isConnected && state.route.tab === 'replica' &&
    state.route.name?.toLowerCase() === options.tableName.toLowerCase() && state.overview?.projectName === options.projectName;
  const button = (op, style = '', index = '') =>
    `<button type="button" class="btn sm ${style}" data-replica="${op}" data-index="${index}"
      ${busy || (op !== 'status' && !data?.canEdit) ? 'disabled' : ''}>
      ${op === 'status' ? icon('refresh', 14) : ''}${text(op)}</button>`;
  const version = r => `<button class="rep-toggle" type="button" data-replica="details" aria-expanded="false"
    aria-controls="rep-${esc(r.generation)}" aria-label="${text('open')} ${esc(short(r.generation))}">
    <code>${esc(short(r.generation))}</code>${icon('chevron-down', 13)}</button>`;
  const details = r => `<dl class="rep-info" id="rep-${esc(r.generation)}" hidden>
    <dt>${text('physical')}</dt><dd><code>${esc(data.catalog.current.view.replace(/current$/, r.generation))}</code></dd>
    <dt>${text('generation')}</dt><dd><code>${esc(r.generation)}</code></dd>
    <dt>${text('parent')}</dt><dd><code>${esc(r.parent === 'none' ? msg('none') : r.parent)}</code></dd>
    <dt>${text('digest')}</dt><dd><code>${esc(r.digest)}</code></dd>
  </dl>`;
  const value = (key, n) => `<div><dt>${text(key)}</dt><dd>${esc(fmtNumber(n))}</dd></div>`;
  const metrics = r => `<dl class="rep-metrics">${value('rows', r.rows)}${value('upserts', r.upserts)}
    ${value('deletes', r.deletes)}${value('batches', r.batches)}</dl>`;

  function row(r, op, i) {
    const isOld = op === 'rollback';
    return `<li class="rep-row" data-generation="${esc(r.generation)}">
      <div class="rep-id"><div><span class="rep-state ${isOld ? 'old' : ''}">${text(isOld ? 'previous' : 'waiting')}</span>
        ${version(r)} ${r.singleReplica ? `<span class="rep-warn">${text('one')}</span>` : ''}</div>
        <time datetime="${esc(r.createdUtc)}">${esc(fmtTime(r.createdUtc))}</time></div>
      ${metrics(r)}
      <div class="rep-act">${button(op, isOld ? 'danger-outline' : 'primary', i)}</div>
      ${details(r)}
      ${r.rows === 0 ? `<label class="rep-empty-confirm"><input type="checkbox" data-empty ${busy ? 'disabled' : ''}>${text('emptyCheck')}</label>` : ''}
    </li>`;
  }

  function paint() {
    if (!active()) return;
    const catalog = data?.catalog;
    const current = catalog?.current;
    const r = current?.receipt;
    const entries = catalog ? catalog.candidates.map((c, i) => row(c, 'publish', i)) : [];
    if (catalog?.rollback) entries.push(row(catalog.rollback, 'rollback', -1));
    root.innerHTML = `<section class="rep" aria-busy="${busy}">
      <header class="rep-head">
        <div><h3>${text('title')}${current ? `<span class="rep-state ${r ? '' : 'old'}">${text(r ? 'active' : 'inactive')}</span>` : ''}</h3>
        ${current ? `<div class="rep-name"><code>${esc(current.view)}</code>
          <button class="btn ghost sm" type="button" data-replica="copy">${text('copy')}</button></div>` : ''}</div>
        <div class="rep-buttons">${button('status')}${current && data.canEdit ?
          button('rebuild', r ? '' : 'primary') + (r ? button('refresh','primary') : '') : ''}</div>
      </header>
      ${notice ? `<div role="status" class="rep-notice">${esc(notice)}</div>` : ''}
      ${failure ? `<div role="alert" class="rep-error">${icon('alert', 16)}${esc(failure)}</div>` : ''}
      ${current ? `
        ${current.publicationUnconfirmed ? '<p role="alert" class="rep-warn">'+text('unconfirmedSwitch')+'</p>' : ''}
        ${current.confirmedBuildBatches != null ? '<p role="status" class="rep-warn">'+
          text(current.buildUnconfirmed ? 'isolatedBuild' : 'resumeBuild',current.confirmedBuildBatches)+'</p>' : ''}
        ${!data.canEdit ? `<p class="rep-warn">${text('readonly')}</p>` : ''}
        ${r ? `<div class="rep-live"><div class="rep-id"><div>${text('version')} ${version(r)}
          ${r.singleReplica ? `<span class="rep-warn">${text('one')}</span>` : ''}</div>
          <time>${esc(fmtTime(r.createdUtc))}</time></div>${metrics(r)}${details(r)}</div>` :
          entries.length ? '' : `<div class="rep-start"><h4>${text('empty')}</h4>
            <p>${text('start')}</p></div>`}
        <div class="rep-options"><span>${text('tip')}</span>
          ${data.canEdit ? `<details ${single ? 'open' : ''}><summary>${text('options')}</summary>
            <label><input type="checkbox" data-single ${single ? 'checked' : ''} ${busy ? 'disabled' : ''}>${text('single')}</label>
            <div class="rep-warn">${text('singleRisk')}</div></details>` : ''}</div>
        ${r || entries.length ? `<h4 class="rep-versions">${text('versions')}</h4>
          ${entries.length ? `<ul>${entries.join('')}</ul>` : `<p>${text('nothing')}</p>`}
          ${catalog.candidates.length === 20 ? `<p>${text('limit')}</p>` : ''}` : ''}
      ` : ''}
    </section>`;
  }

  function watch(job) {
    clearTimeout(timer);
    busy = true;
    notice = msg('running', msg(job.action.slice(8)));
    paint();
    timer = setTimeout(async () => {
      if (!active()) return;
      try {
        const tasks = await api('/api/tasks', { signal });
        if (!active()) return;
        const latest = tasks.find(item => item.taskId === job.taskId);
        if (latest?.status === 'Running') return watch(job);
        await reload();
        window.dispatchEvent(new Event('refresh-request'));
      } catch (e) {
        if (active()) { busy = false; notice = ''; failure = reason(e.data?.error); paint(); }
      }
    }, 1200);
  }

  async function reload() {
    clearTimeout(timer);
    const seq = ++sequence;
    busy = true;
    failure = '';
    notice = msg('loading');
    paint();
    try {
      const result = await api(path, { headers: editorHeaders(), signal });
      if (seq !== sequence || !active()) return;
      if (result.project !== options.projectName) throw new Error('config_version_conflict');
      data = result;
      const job = data.job;
      if (job?.status === 'Running') return watch(job);
      busy = false;
      notice = job?.status === 'Cancelled' ? msg('cancelled') :
        job?.summaryKey ? t(job.summaryKey, job.summaryArgs[0], fmtNumber(Number(job.summaryArgs[1]))) : '';
      if (job?.errorMessage) failure = reason(job.errorMessage);
    } catch (e) {
      if (seq !== sequence || !active()) return;
      data = null;
      busy = false;
      notice = '';
      failure = reason(e.data?.error || e.message);
    }
    paint();
  }

  async function act(btn) {
    const op = btn.dataset.replica;
    if (op === 'details') {
      const panel = document.getElementById(btn.getAttribute('aria-controls'));
      panel.hidden = !panel.hidden;
      btn.setAttribute('aria-expanded', String(!panel.hidden));
      return;
    }
    if (op === 'copy') {
      try { await navigator.clipboard.writeText(data.catalog.current.view); toast(msg('copied'), 'ok'); }
      catch { toast(msg('copyFailed'), 'error'); }
      return;
    }
    if (busy) return;
    if (op === 'status') return reload();
    if (!data?.canEdit) return;
    const { current, candidates, rollback } = data.catalog;
    const receipt = op === 'publish' ? candidates[Number(btn.dataset.index)] : op === 'rollback' ? rollback : null;
    const empty = receipt?.rows === 0;
    if (empty && !btn.closest('li').querySelector('[data-empty]').checked) {
      btn.closest('li').querySelector('[data-empty]').focus();
      toast(msg('snapshot_empty_confirmation'), 'error');
      return;
    }
    const request = {
      project: data.project, version: data.version, view: current.view, expected: current.active,
      action: op, generation: receipt?.generation || null, singleReplica: !receipt && single, allowEmpty: empty,
    };
    busy = true;
    failure = notice = '';
    paint();
    try {
      const send = (endpoint, body, session) => api(path + '/' + endpoint, {
        method: 'POST', headers: editorHeaders(session), body: JSON.stringify(body), signal,
      });
      const approval = await withOperatorSession(async session => ({
        token: (await send('prepare', request, session)).token, session,
      }));
      if (!active()) return;
      const message = receipt ? msg('confirmSwitch', short(current.active), short(receipt.generation),
        fmtNumber(receipt.rows), fmtNumber(receipt.deletes)) + (empty ? ' ' + msg('emptyWarning') : '') :
        msg(op === 'refresh' ? 'confirmDelta' : 'confirmBuild', options.tableName) +
        (single ? ' ' + msg('singleRisk') : '');
      if (!await confirmAction({ title: msg(op), message, confirmText: msg(op), danger: op === 'rollback' || empty })) {
        busy = false; paint(); return;
      }
      if (!active()) return;
      const job = await send('execute', { token: approval.token, confirmed: true }, approval.session);
      if (!active()) return;
      if (job.status === 'Running') watch(job);
      else await reload();
    } catch (e) {
      if (!active()) return;
      busy = false;
      failure = reason(e.data?.error || e.message);
      paint();
    }
  }

  root.addEventListener('change', e => {
    if (e.target.matches('[data-single]')) single = e.target.checked;
  }, { signal });
  root.addEventListener('click', e => {
    const btn = e.target.closest('button[data-replica]');
    if (btn) act(btn);
  }, { signal });
  reload();
  return { dispose() { clearTimeout(timer); controller.abort(); } };
}
