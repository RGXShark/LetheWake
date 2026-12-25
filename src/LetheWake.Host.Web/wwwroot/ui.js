import { icon } from './visuals.js';

export const state = {
  lang: 'zh-CN',
  messages: {},
  drawerKind: null,
  overview: null,
  config: null,
  tables: [],
  wideTables: [],
  tasks: [],
  inspections: [],
  dorisStatus: null,
  connectivity: null,
  route: { page: 'overview' },
};

export const $ = (id) => document.getElementById(id);
export const esc = (value) =>
  String(value ?? '').replace(
    /[&<>"']/g,
    (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]
  );
export const t = (key, ...args) =>
  (state.messages[key] ?? key).replace(/\{(\d+)\}/g, (match, i) => args[i] ?? match);
export const fmtNumber = (v) => (v == null ? '—' : Number(v).toLocaleString(state.lang));
export const flow = (key, ...args) => t('web.flow.' + key, ...args);
export function taskSummary(task) {
  if (task.status === 'Cancelled') return '';
  if (task.errorMessage) return explainFailure(task.errorMessage);
  return task.summaryKey && state.messages[task.summaryKey]
    ? t(task.summaryKey, ...(task.summaryArgs || [])) : task.summary || '';
}
export function explainFailure(detail) {
  if (typeof detail !== 'string' || !detail) return detail;
  // A batch error can contain one "pipeline: code: context" entry per failed pipeline.
  return detail.split(' | ').map(part => {
    for (const token of part.split(':').slice(0, 2)) {
      const name = token.trim();
      const hint = state.messages['error.' + name] || state.messages['preflight.code.' + name];
      if (hint) return `${hint} ${part}`;
    }
    return part;
  }).join(' | ');
}
export const same = (a, b) => typeof a === 'string' && a.toLowerCase() === b?.toLowerCase();
export const findNamed = (items, name) => items.find((x) => same(x.name, name));

export function fmtTime(value, clockOnly = false) {
  if (!value) return '—';
  const date = new Date(value);
  if (!Number.isFinite(date.getTime())) return String(value);
  const opts = { hour: '2-digit', minute: '2-digit', second: '2-digit', hourCycle: 'h23' };
  if (clockOnly !== true) Object.assign(opts, { month: '2-digit', day: '2-digit' });
  return date.toLocaleString(state.lang, opts);
}

export function fmtDuration(start, end) {
  const ms = (end ? Date.parse(end) : Date.now()) - Date.parse(start);
  return Number.isFinite(ms) ? (Math.max(ms, 0) / 1000).toFixed(2) + 's' : '—';
}

export async function api(url, options = {}) {
  const headers = options.body ? { 'Content-Type': 'application/json' } : {};
  const response = await fetch(url, {
    cache: 'no-store',
    ...options,
    headers: { 'X-LetheWake-Format': '2', ...headers, ...options.headers },
  });
  const body = await response.text();
  let data;
  try {
    data = body ? JSON.parse(body) : null;
  } catch {
    throw new Error(`HTTP ${response.status} · ${url.split('?')[0]}`);
  }
  if (!response.ok) {
    const error = new Error(data?.error || data?.message || data?.title || `HTTP ${response.status}`);
    error.data = data;
    // Recovery callers need the HTTP status to tell a 409 conflict from a 503 store outage.
    error.status = response.status;
    throw error;
  }
  return data;
}

// The previous Web host serves a smaller catalog. Reuse its translated labels when
// operators update the static console before updating the service.
function legacyLabels(messages) {
  if (messages['web.flow.setup']) return;
  const aliases = {
    'editor.essentialHint': 'editor.initialHint', 'editor.syncMode': 'editor.incrementalStrategy',
    'editor.downstream': 'editor.checks', 'editor.upstreamAvailable': 'editor.upstreamTables',
    'editor.upstreamIncompatible': 'ui.unknownUpstream', 'editor.upstreamNone': 'editor.upstreamHint',
    'flow.technical': 'editor.advanced', 'flow.timeMode': 'editor.byTime', 'flow.started': 'ui.running',
    'flow.readOnly': 'btn.inspect_readonly', 'flow.checkFirst': 'btn.inspect_readonly',
    'flow.checkAndRepair': 'btn.inspect_heal', 'flow.refreshPending': 'ui.submitted',
    'flow.refreshHint': 'ui.linked', 'flow.viewTask': 'ui.tasks', 'flow.viewRuns': 'ui.history',
    'flow.viewChecks': 'ui.inspect', 'flow.fullTitle': 'confirm.full.title', 'flow.beforeFull': 'confirm.full.title',
    'flow.newPipeline': 'btn.sync_full', 'flow.firstHint': 'host.uninitialized', 'flow.firstShort': 'host.uninitialized',
    'flow.startSetup': 'ui.viewDetails', 'flow.hot': 'ops.days', 'flow.cold': 'ui.cold',
    'flow.deployment': 'ui.noRecord', 'flow.deployHint': 'ui.newWide', 'flow.definition': 'ui.sql',
    'flow.deployed': 'ui.deployed', 'flow.submitted': 'ui.submitted', 'flow.script': 'ui.scriptRun',
    'flow.blocked': 'host.invalid', 'flow.busy': 'ui.running', 'flow.noRepeat': 'details.historical',
    'flow.noHeart': 'daemon.missing', 'flow.noHeartHelp': 'daemon.missing', 'flow.createFirst': 'ui.add',
    'flow.inspectionBefore': 'details.inspection_count', 'flow.progressSaved': 'status.ok',
  };
  for (const [key, old] of Object.entries(aliases)) messages['web.' + key] = messages['web.' + old] ?? '';
  Object.assign(messages, {
    'web.editor.sourceInstance': '{0}', 'web.editor.targetInstance': '{0}', 'web.editor.lastSeen': '{0}',
    'web.editor.noInstance': '', 'web.flow.unsupportedCheck': '—', 'web.flow.checkTotals': '{0} → {1}',
    'web.flow.previousDiffs': '{0}', 'web.flow.diffCount': '{0}',
    'web.flow.fullCopy': '{0} → {1} · ' + t('web.ui.fullNote', '{1}'),
    'web.flow.repairScope': '{0} · {1} · ' + t('web.ui.repairNote', '{2}'),
    'web.flow.repairAll': t('web.ui.healNote', '{0}') + ' → {1}',
  });
}

export async function loadLanguage(lang) {
  const result = await api('/api/i18n/' + encodeURIComponent(lang));
  state.lang = result.language;
  state.messages = result.messages;
  legacyLabels(state.messages);
  document.documentElement.lang = state.lang;
  document.title = t('web.title');
}

export function setTheme(theme) {
  document.documentElement.dataset.theme = theme === 'dark' ? 'dark' : 'light';
  localStorage.setItem('lethewake_theme', document.documentElement.dataset.theme);
}

export function toast(message, kind = 'info') {
  const node = document.createElement('div');
  node.className = 'toast ' + kind;
  node.textContent = message;
  const parent = $('toast-container');
  const layer =
    document.querySelector('#modal[open]') || document.querySelector('#drawer[open]') || document.body;
  if (parent.parentElement !== layer) layer.append(parent);
  parent.append(node);
  if (parent.childElementCount > 4) parent.firstElementChild.remove();
  setTimeout(() => node.remove(), kind === 'error' ? 8500 : 4000);
}

// Do not replace an interactive subtree if the same markup was already painted.
const lastMarkup = new WeakMap();
export function patch(el, html, force = false) {
  if (!force && lastMarkup.get(el) === html && el.childNodes.length) return;
  lastMarkup.set(el, html);
  const active = el.contains(document.activeElement) ? document.activeElement : null;
  const menuId = el.querySelector('details.dropdown[open] > summary')?.id;
  const activeAction = menuId && active?.dataset.action;
  const key = active?.dataset.focus;
  const id = active?.id;
  el.innerHTML = html;
  if (menuId && el.contains($(menuId))) {
    $(menuId).parentElement.open = true;
    if (activeAction) el.querySelector(`[data-action="${CSS.escape(activeAction)}"]`)?.focus({ preventScroll: true });
  }
  if (key || id) {
    const next = key ? el.querySelector(`[data-focus="${CSS.escape(key)}"]`) : $(id);
    next?.focus({ preventScroll: true });
  }
}

let drawerBack = null;
export function setDrawerBack(handler) {
  drawerBack = handler || null;
}
function cancelDrawerBack() {
  if (!drawerBack) return false;
  const back = drawerBack;
  drawerBack = null;
  back();
  return true;
}

export function openDrawer({ title, sub = '', body, footer = '', kind }) {
  drawerBack = null;
  state.drawerKind = kind;
  $('drawer-title').textContent = title;
  $('drawer-sub').textContent = sub;
  $('drawer-body').innerHTML = body;
  $('drawer-footer').innerHTML = footer;
  $('drawer-footer').hidden = !footer;
  if (!$('drawer').open) {
    $('drawer-body').scrollTop = 0;
    $('drawer').showModal();
  }
}

export function closeDrawer() {
  drawerBack = null;
  state.drawerKind = null;
  $('drawer').close();
}

export function installDialogs() {
  for (const id of ['drawer', 'modal']) {
    const dialog = $(id);
    dialog.addEventListener('close', () => {
      if (dialog.contains($('toast-container'))) document.body.append($('toast-container'));
    });
    $('btn-close-' + id).onclick = () => {
      if (id === 'drawer' && cancelDrawerBack()) return;
      dialog.close('cancel');
    };
    dialog.addEventListener('click', (event) => {
      if (event.target !== dialog) return;
      const box = dialog.getBoundingClientRect();
      if (
        event.clientX < box.left ||
        event.clientX > box.right ||
        event.clientY < box.top ||
        event.clientY > box.bottom
      ) {
        if (id === 'drawer' && cancelDrawerBack()) return;
        dialog.close('cancel');
      }
    });
    if (id === 'drawer') {
      dialog.addEventListener('cancel', (event) => {
        if (!drawerBack) return;
        event.preventDefault();
        cancelDrawerBack();
      });
    }
  }
  $('drawer').addEventListener('close', () => {
    drawerBack = null;
    if (!$('drawer').open) state.drawerKind = null;
  });
}

// Native dialogs keep focus and Escape scoped to the current layer, including confirmations over editors.
export function confirmAction({ title, message, confirmText, danger = false, day = null }) {
  const modal = $('modal');
  if (modal.open) return Promise.resolve(false);
  $('modal-title').textContent = title;
  $('modal-body').innerHTML =
    `<p>${esc(message)}</p>` +
    (day === null
      ? ''
      : `<label class="date-field">${t('web.heal.date_label')}<input id="heal-day" type="date" required value="${esc(day)}"></label>`);
  $('modal-footer').innerHTML =
    `<button type="button" id="m-cancel" class="btn ghost" autofocus>${t('web.btn.cancel')}</button>
    <button class="btn ${danger ? 'danger' : 'primary'}" type="submit" value="ok" id="m-ok">${esc(confirmText || t('web.btn.confirm'))}</button>`;
  $('m-cancel').onclick = () => modal.close('cancel');
  modal.returnValue = 'cancel';
  modal.showModal();
  return new Promise((resolve) =>
    modal.addEventListener(
      'close',
      () => {
        resolve(modal.returnValue === 'ok' && (day === null || $('heal-day').value));
      },
      { once: true }
    )
  );
}

export function setCloseLabels() {
  for (const id of ['drawer', 'modal']) {
    const b = $('btn-close-' + id);
    b.setAttribute('aria-label', t('web.ui.close'));
    b.innerHTML = icon('close', 20);
  }
}
