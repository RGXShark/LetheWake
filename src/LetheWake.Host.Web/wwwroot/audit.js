import { api, confirmAction, esc, fmtNumber, fmtTime, state, t } from './ui.js';
import { editorHeaders, withOperatorSession } from './recovery.js';

export function renderAudit(root, options) {
  const url = '/api/recovery/comparison/' + encodeURIComponent(options.tableName);
  const controller = new AbortController();
  const { signal } = controller;
  const label = (k, ...args) => esc(t('web.audit.' + k, ...args));
  let snapshot, timer, kind = '', page = 1, seq = 0;
  const button = (k, disabled = false) =>
    `<button class="btn sm" data-audit="${k}" ${disabled ? 'disabled' : ''}>${label(k)}</button>`;
  const error = () => {
    if (!signal.aborted) root.innerHTML = `<div role="alert" class="rep-error">${label('failed')}</div>`;
  };
  async function load() {
    const token = ++seq;
    const result = await api(url + '?page=' + page + (kind ? '&kind=' + kind : ''), { signal, headers: editorHeaders() });
    if (signal.aborted || token !== seq) return;
    if (result.project !== options.projectName) return error();
    snapshot = result;
    const { audit, items } = result.result;
    const { policy, job } = result;
    const waiting = job?.status === 'Running';
    const count = audit?.counts;
    const total = count ? count.missing + count.extra + count.changed : 0;
    const filtered = kind ? count?.[kind.toLowerCase()] : total;
    const metric = (k, n) => `<div><dt>${label(k)}</dt><dd>${esc(fmtNumber(n))}</dd></div>`;
    const choices = (field, values) => '<select name="'+field+'">' + values.map(k =>
      '<option value="'+k+'" '+(policy[field]===k?'selected':'')+'>'+label(k)+'</option>').join('') + '</select>';
    const fields = ['intervalHours','memoryMiB','tempMiB','maxRowsPerSecond','maxDelayPercent'];
    const flags = ['strictHistory','allowDegraded'];
    root.innerHTML = `<section class="rep audit-view">
      <header class="rep-head"><h3>${label(audit?.state || 'Unchecked')} · ${esc(fmtTime(audit?.finished))}</h3>
        ${result.canRun ? button('compare', waiting) : ''}</header>
      ${waiting ? '<p role="status">' + label('running') + '</p>' : ''}
      ${job?.status === 'Failed' ? '<div class="rep-error">' + label('failed') + '</div>' : ''}
      <p>${label('mode', policy.intervalHours, policy.memoryMiB, policy.tempMiB)}</p>
      <p>${label('risk')}</p>
      ${result.canEdit ? `<details><summary>${label('policy')}</summary>
        <form class="rep-options">${choices('mode',['Auto','Required','ReceiptOnly'])}${choices('ownership',['Shared','Exclusive'])}
        ${fields.map(k=>`<label>${label(k)}<input name="${k}" type="number" required min="0" value="${esc(policy[k])}"></label>`).join('')}
        ${['windowStartHourUtc','windowEndHourUtc'].map(k=>`<label>${label(k)}<input name="${k}" type="number" min="0" max="23" value="${esc(policy[k] ?? '')}"></label>`).join('')}
        ${flags.map(k=>`<label><input name="${k}" type="checkbox" ${policy[k]?'checked':''}>${label(k)}</label>`).join('')}
        <button class="btn primary" type="submit">${label('save')}</button></form></details>` : ''}
      ${count ? `<dl class="rep-metrics">${metric('source', count.sourceRows)}${metric('target', count.targetRows)}
        ${metric('Missing', count.missing)}${metric('Extra', count.extra)}${metric('Changed', count.changed)}</dl>
        <p class="rep-warn">${label('warning')}</p>` : ''}
      ${total && result.result.repair ? '<p class="rep-warn">'+label(result.result.repair.reason)+'</p>' : ''}
      ${total && document.getElementById('dtab-replica') ? button('isolate',waiting) : ''}
      ${total ? `<div class="rep-buttons">${['All','Missing','Extra','Changed'].map(k =>
          `<button class="btn sm" data-filter="${k}" aria-pressed="${(kind || 'All') === k}">${label(k)}</button>`).join('')}</div><table><thead><tr><th>${label('keys')}</th><th>${label('columns')}</th></tr></thead><tbody>
        ${items.map(i => `<tr><td><code>${esc(i.keyReference.slice(0,16))}</code></td>
        <td>${label(i.kind)} ${esc(i.columns.join(', '))}</td></tr>`).join('')}
      </tbody></table><div class="rep-buttons">${button('prev', page===1)} ${label('page',page)} ${button('next',page*50>=filtered)}</div>` : ''}
    </section>`;
    if (waiting) timer = setTimeout(() => load().catch(error), 2000);
  }
  async function act(op) {
    if (!snapshot) return;
    clearTimeout(timer);
    if (op === 'isolate') {
      document.getElementById('dtab-replica')?.click();
      return;
    }
    if (op === 'compare') {
      if (!await confirmAction({ title:t('web.audit.compare'), message:t('web.audit.explain') }) || signal.aborted) return;
      await withOperatorSession(session => api(url, { signal, method:'POST', headers:editorHeaders(session),
        body:JSON.stringify({project:snapshot.project,version:snapshot.version,confirmed:true}) }));
      page = 1;
    } else page += op === 'next' ? 1 : -1;
    await load();
  }
  root.addEventListener('submit', async e => {
    e.preventDefault();
    const draft = {...snapshot.policy};
    for (const field of e.target.elements) {
      if (field.name) draft[field.name] = field.type === 'checkbox' ? field.checked :
        field.type === 'number' ? (field.value === '' ? null : field.valueAsNumber) : field.value;
    }
    try {
      await withOperatorSession(session=>api(url,{method:'PUT',headers:editorHeaders(session),signal,
        body:JSON.stringify({project:snapshot.project,version:snapshot.version,policy:draft})}));
      await load();
      window.dispatchEvent(new Event('refresh-request'));
    } catch { error(); }
  }, {signal});
  root.addEventListener('click', e => {
    const filter = e.target.closest('[data-filter]');
    if (filter) {
      clearTimeout(timer);
      kind = filter.dataset.filter === 'All' ? '' : filter.dataset.filter;
      page = 1;
      load().catch(error);
      return;
    }
    const btn=e.target.closest('[data-audit]');
    if (btn) act(btn.dataset.audit).catch(error);
  }, { signal });
  load().catch(error);
  return { dispose() { clearTimeout(timer); controller.abort(); } };
}
