// W3-06 recovery review panel and controlled-recovery drawer.
//
// The ledger is read with GET only. Nothing here polls or schedules a POST: recheck, plan
// and execute happen exclusively from an operator click, after a confirmation modal.
// Every allowed action and every confirmation token is taken from the server response as
// returned. The browser never synthesises, widens or remembers an approval across labels
// or projects; a token lives in this one drawer's in-memory state and is discarded after
// one execute attempt or whenever the evidence can have changed.
import { $, api, closeDrawer, confirmAction, esc, fmtNumber, fmtTime, openDrawer, state, t, toast } from './ui.js';
import { icon } from './visuals.js';

const PAGE_SIZES = [8, 20, 50];
const AUDIT_LIMIT = 100;
const STATUSES = ['all', 'verified', 'pending', 'unknown', 'conflict', 'failed'];
const STATUS_TONES = { verified: 'ok', pending: 'warn', unknown: 'idle', conflict: 'fail', failed: 'fail', all: 'idle' };
const panels = new WeakMap();
let activeDrawer = null;
let operatorSession = null;

const rt = (key, ...args) => t('web.recovery.' + key, ...args);

function camel(name) {
  return name ? name[0].toLowerCase() + name.slice(1) : name;
}

// Accept both the camelCase web wire form and a PascalCase payload. Values stay untouched.
function normalize(value) {
  if (Array.isArray(value)) return value.map(normalize);
  if (value && typeof value === 'object') {
    const out = {};
    for (const name of Object.keys(value)) out[camel(name)] = normalize(value[name]);
    return out;
  }
  return value;
}

function presentProject() {
  return state.overview?.projectName || state.config?.projectName || '';
}

function sameProjectName(a, b) {
  return !a || !b || String(a).toLowerCase() === String(b).toLowerCase();
}

function sameText(a, b) {
  return typeof a === 'string' && typeof b === 'string' && a.toLowerCase() === b.toLowerCase();
}

function isNumber(value) {
  return typeof value === 'number' && Number.isFinite(value);
}

function numeric(value) {
  if (value === null || value === undefined || value === '') return null;
  const number = typeof value === 'number' ? value : Number(value);
  return Number.isFinite(number) ? number : null;
}

// Plain-text counterpart of num(), used inside translated sentences and titles.
function numberText(value) {
  if (value === null) return rt('notObserved');
  if (value === undefined) return rt('missing');
  const number = numeric(value);
  return number === null ? rt('missing') : fmtNumber(number);
}

// null / undefined / zero are three distinct pieces of information. Only a real number
// is formatted; a missing count never falls back to zero.
function num(value) {
  if (value === null) {
    return `<span class="rp-absent" title="${esc(rt('notObservedWhy'))}">${esc(rt('notObserved'))}</span>`;
  }
  if (value === undefined) {
    return `<span class="rp-absent" title="${esc(rt('missingWhy'))}">${esc(rt('missing'))}</span>`;
  }
  const number = numeric(value);
  if (number === null) {
    return `<span class="rp-absent" title="${esc(rt('missingWhy'))}">${esc(rt('missing'))}</span>`;
  }
  return `<span class="rp-num" title="${esc(fmtNumber(number))}">${esc(fmtNumber(number))}</span>`;
}

function machineBool(value) {
  if (value === true) return 'true';
  if (value === false) return 'false';
  return rt('missing');
}

function yesNo(value) {
  if (value === true) return rt('yes');
  if (value === false) return rt('no');
  return rt('missing');
}

function machineFlags(obj, keys) {
  return `<p class="rp-flags mono small">${keys
    .map((key) => `<span><span class="rp-flag-key">${esc(key)}</span>: ${esc(machineBool(obj?.[key]))}</span>`)
    .join('')}</p>`;
}

function statusLabel(status) {
  const value = String(status ?? '').toLowerCase();
  const key = `web.recovery.status.${value}`;
  return state.messages[key] ? t(key) : value || rt('unknown');
}

function statusBadge(status) {
  const value = String(status ?? 'unknown').toLowerCase();
  const tone = STATUS_TONES[value] || 'idle';
  return `<span class="rp-badge is-${tone}" data-rp-status-badge="${esc(value)}">${esc(statusLabel(value))}</span>`;
}

function enumLabel(group, value) {
  if (value === null || value === undefined || value === '') return rt('missing');
  const key = `web.recovery.${group}.${value}`;
  return state.messages[key] ? t(key) : String(value);
}

// Localized explanation for a machine code, or null when the console has no entry.
function reasonFor(code) {
  if (!code) return null;
  const key = `web.recovery.reason.${code}`;
  if (state.messages[key]) return t(key);
  const codeKey = `web.recovery.code.${code}`;
  return state.messages[codeKey] ? t(codeKey) : null;
}

function codeText(code) {
  if (!code) return rt('noReasonCode');
  return reasonFor(code) || String(code);
}

function nextStepFor(code, status) {
  const textual = String(code || '');
  if (state.messages[`web.recovery.next.${textual}`]) return t(`web.recovery.next.${textual}`);
  if (textual === 'local_editor_only') return rt('sessionLocalEditorOnly');
  if (textual.startsWith('recovery_session_')) return rt('sessionReestablish');
  if (/token/i.test(textual) || textual === 'recovery_evidence_or_config_version_conflict' || textual.startsWith('locked_'))
    return rt('nextNewPreview');
  if (status === 409) return rt('nextRefresh');
  if (status === 403) return rt('nextPermissions');
  if (status === 404) return rt('nextReload');
  if (status === 503) return rt('nextStorage');
  if (status === 400) return rt('nextRequest');
  return rt('nextGeneric');
}

function failure(error, source) {
  const data = error?.data && typeof error.data === 'object' ? normalize(error.data) : {};
  const code = data.code || data.error || error?.code || null;
  const status = typeof error?.status === 'number' ? error.status : null;
  return {
    source,
    code: code || 'unknown_error',
    status,
    message: typeof error?.message === 'string' ? error.message : '',
    auditId: data.auditId || null,
    reason: reasonFor(code),
    next: nextStepFor(code, status),
  };
}

function failureMarkup(item, headingKey = 'actionFailed') {
  if (!item) return '';
  const detail = item.reason || rt('unknownReason', item.code);
  return `<div class="rp-alert-head">${icon('alert', 16)}<strong>${esc(rt(headingKey))}</strong></div>
    <dl class="rp-kv">
      <div><dt>${esc(rt('machineCode'))}</dt><dd><code>${esc(item.code)}</code>${item.status ? ` · HTTP ${esc(String(item.status))}` : ''}</dd></div>
      ${item.auditId ? `<div><dt>${esc(rt('auditId'))}</dt><dd><code>${esc(item.auditId)}</code></dd></div>` : ''}
      <div><dt>${esc(rt('reason'))}</dt><dd>${esc(detail)}</dd></div>
      <div><dt>${esc(rt('nextStep'))}</dt><dd>${esc(item.next)}</dd></div>
    </dl>
    ${item.message && item.message !== item.code ? `<p class="rp-note small">${esc(item.message)}</p>` : ''}`;
}

async function copyText(text) {
  try {
    if (navigator.clipboard?.writeText) {
      await navigator.clipboard.writeText(text);
      toast(rt('copied'), 'ok');
      return;
    }
  } catch {
    // The clipboard API is unavailable over intranet HTTP; fall through to a manual selection.
  }
  try {
    const area = document.createElement('textarea');
    area.value = text;
    area.setAttribute('readonly', '');
    area.style.position = 'fixed';
    area.style.opacity = '0';
    document.body.append(area);
    area.select();
    const ok = document.execCommand('copy');
    area.remove();
    if (ok) {
      toast(rt('copied'), 'ok');
      return;
    }
  } catch {
    // Report the manual fallback below.
  }
  toast(rt('copyFailed'), 'error');
}

/** The complete batch label, keyed by the order of the server timeline. */
function timelineOf(batch) {
  const list = Array.isArray(batch?.timeline) ? batch.timeline : [];
  return list
    .map((evidence, position) => ({
      evidence,
      order: Number.isFinite(Number(evidence?.index)) ? Number(evidence.index) : position,
      position,
    }))
    .sort((a, b) => a.order - b.order || a.position - b.position)
    .map((item) => item.evidence);
}

function lastObservedRows(batch) {
  const timeline = timelineOf(batch);
  for (let i = timeline.length - 1; i >= 0; i -= 1) {
    if (timeline[i]?.rows) return timeline[i].rows;
  }
  return null;
}

function lastObservedTransaction(batch) {
  const timeline = timelineOf(batch);
  for (let i = timeline.length - 1; i >= 0; i -= 1) {
    const tx = timeline[i]?.transactionId;
    if (typeof tx === 'string' && tx !== '') return tx;
  }
  return null;
}

function availability(batch) {
  const a = batch?.availability;
  const stateOf = (value) => (value === true ? 'yes' : value === false ? 'no' : 'unknown');
  if (!a || typeof a !== 'object') {
    return { recheck: 'unknown', preview: 'unknown', execute: 'unknown', recheckReason: null, previewReason: null, executeReason: null };
  }
  return {
    recheck: stateOf(a.canRecheck),
    preview: stateOf(a.canPreviewReplacement),
    execute: stateOf(a.canExecuteSafeAction),
    recheckReason: a.recheckBlockedReason || null,
    previewReason: a.previewBlockedReason || null,
    executeReason: a.executeBlockedReason || null,
  };
}

function blockedTitle(reason) {
  return reason ? rt('actionDisabled', reason) : rt('unknownAvailability');
}

function expectationFor(batch) {
  const identity = batch?.anchor?.identity || batch?.identity || {};
  const expectation = {};
  const put = (name, value) => {
    if (typeof value === 'string' && value !== '') expectation[name] = value;
  };
  put('projectName', identity.projectName ?? batch?.projectName ?? presentProject());
  put('pipelineId', identity.pipelineId);
  put('mappingHash', identity.mappingHash);
  put('targetKey', identity.targetKey);
  put('configVersion', batch?.configVersion);
  put('evidenceVersion', batch?.evidenceVersion);
  return expectation;
}

// The ONLY way an execute button may appear. Everything is derived from the freshly
// returned plan: the server must have issued an approval, allowed the safe action, not
// executed it, not switched anything and returned a non-empty one-shot token.
function executableToken(plan) {
  if (!plan || plan.issuedApproval !== true) return null;
  if (plan.executedAnySwitch === true) return null;
  const safe = plan.safeAction;
  if (!safe || typeof safe !== 'object' || safe.allowed !== true || safe.executed === true) return null;
  const token = typeof plan.token === 'string' ? plan.token.trim() : '';
  return token ? plan.token : null;
}

function serverAllowsExecute(plan) {
  return executableToken(plan) !== null;
}

// The local-editor request header is required on every mutating recovery call. The session
// cookie itself is HttpOnly and is sent by the browser; only the non-sensitive session id is
// echoed in the optional header so the server can bind approvals to one verified session.
export function editorHeaders(sessionId) {
  const headers = { 'X-LetheWake-Editor': '1' };
  if (typeof sessionId === 'string' && sessionId) headers['X-LetheWake-Session-Id'] = sessionId;
  return headers;
}

function isSessionFailure(error) {
  const code = error?.data?.code || error?.data?.error || error?.code || '';
  return typeof code === 'string' && code.startsWith('recovery_session_');
}

async function ensureOperatorSession() {
  if (operatorSession?.sessionId) return operatorSession.sessionId;
  const result = await api('/api/recovery/session', {
    method: 'POST',
    headers: editorHeaders(null),
  });
  if (!result || typeof result.sessionId !== 'string' || !result.sessionId) {
    throw new Error('recovery_session_required');
  }
  operatorSession = { sessionId: result.sessionId, expiresAtUtc: result.expiresAtUtc || null };
  return operatorSession.sessionId;
}

export async function withOperatorSession(operation) {
  const sessionId = await ensureOperatorSession();
  try {
    return await operation(sessionId);
  } catch (error) {
    if (!isSessionFailure(error)) throw error;
    // The server is authoritative about expiry or invalidity. Drop the cached id, ask for a
    // fresh local session once, and retry; a second failure goes straight back to the caller.
    operatorSession = null;
    const fresh = await ensureOperatorSession();
    return await operation(fresh);
  }
}

async function postRecheck(label, expectation) {
  const result = await withOperatorSession((sessionId) =>
    api(`/api/recovery/batches/${encodeURIComponent(label)}/recheck`, {
      method: 'POST',
      headers: editorHeaders(sessionId),
      body: JSON.stringify({ expectation }),
    })
  );
  return normalize(result);
}

// Read-only preview: deliberately no session call and no editor/session header.
async function postPlan(label, expectation) {
  const result = await api(`/api/recovery/batches/${encodeURIComponent(label)}/plan`, {
    method: 'POST',
    body: JSON.stringify(expectation),
  });
  return normalize(result);
}

// Explicit approval issuance for the current server-verified local operator session.
async function postApprove(label, expectation) {
  const result = await withOperatorSession((sessionId) =>
    api(`/api/recovery/batches/${encodeURIComponent(label)}/approve`, {
      method: 'POST',
      headers: editorHeaders(sessionId),
      body: JSON.stringify(expectation),
    })
  );
  return normalize(result);
}

async function postExecute(label, token, expectation, sessionId) {
  const result = await api(`/api/recovery/batches/${encodeURIComponent(label)}/execute`, {
    method: 'POST',
    headers: editorHeaders(sessionId),
    body: JSON.stringify({ token, expectation }),
  });
  return normalize(result);
}

function notifyRecoveryRefresh(result, panel, batch) {
  window.dispatchEvent(new CustomEvent('refresh-request', {
    detail: {
      source: 'recovery',
      tableName: result?.batch?.tableName || panel?.tableName || panel?.baseTable || batch?.tableName || null,
      evidenceVersion: result?.batch?.evidenceVersion || null
    }
  }));
}

/* ------------------------------------------------------------------------------------ */
/* Summary, pager, ledger rows                                                          */
/* ------------------------------------------------------------------------------------ */

function summaryMarkup(panel) {
  const counts = panel.scopeCounts;
  // Without a server summary every number would be missing; say so instead of painting
  // six zero-looking cards or substituting a table total for a batch result.
  if (!counts) {
    return `<div class="empty">${esc(panel.scopeLoading ? rt('loading') : rt('summaryUnavailable'))}</div>`;
  }
  const cards = [
    ['verified', counts.verifiedCount, ''],
    ['verifiedRows', counts.verifiedRows, esc(rt('summary.expected', numberText(counts.expectedRows)))],
    ['pending', counts.pendingCount, `<span class="rp-card-note">${esc(rt('summary.pendingIncludesUnknown'))}</span>`],
    ['unknown', counts.unknownCount, ''],
    ['conflict', counts.conflictCount, ''],
    ['failed', counts.failedCount, ''],
  ];
  const cardsHtml = cards
    .map(
      ([key, value, note]) => `<div class="rp-card">
        <span class="rp-card-label">${esc(rt('summary.' + key))}</span>
        <span class="rp-card-value">${num(value)}</span>
        ${note ? `<span class="rp-card-foot">${note}</span>` : ''}
      </div>`
    )
    .join('');
  const note = `<p class="rp-summary-note small">${esc(rt('summary.scopeTotal', numberText(counts.totalBatches)))} · ${esc(rt('summary.expectedTotal', numberText(counts.expectedRows)))}</p>`;
  return cardsHtml + note;
}

function pagerMarkup(panel) {
  const data = panel.data;
  if (!data) return '';
  const total = numeric(data.total);
  const size = numeric(data.pageSize) ?? panel.pageSize;
  const pages = numeric(data.totalPages);
  const page = numeric(data.page);
  if (total === null || pages === null || page === null) {
    return `<span class="rp-pager-info">${esc(rt('pager.unknown'))}</span>`;
  }
  const from = total === 0 ? 0 : (page - 1) * size + 1;
  const to = Math.min(total, page * size);
  const totalBatches = numeric(panel.scopeCounts?.totalBatches) ?? numeric(data.totalBatches) ?? 0;
  const busy = panel.loading ? 'disabled' : '';
  return `<span class="rp-pager-info" role="status" aria-live="polite">${esc(
    rt('pager.info', fmtNumber(from), fmtNumber(to), fmtNumber(total), fmtNumber(totalBatches))
  )}</span>
    <div class="rp-pager-actions">
      <button type="button" class="btn sm ghost" data-rp-page="prev" data-rp-focus="pager-prev" ${busy}
        ${page <= 1 || pages === 0 ? 'disabled' : ''} title="${esc(rt('pager.prev'))}">${icon('arrow-left', 14)}${esc(rt('pager.prev'))}</button>
      <span class="rp-pager-page mono" aria-live="polite">${esc(rt('pager.page', fmtNumber(page), fmtNumber(Math.max(pages, 1))))}</span>
      <button type="button" class="btn sm ghost" data-rp-page="next" data-rp-focus="pager-next" ${busy}
        ${page >= pages || pages === 0 ? 'disabled' : ''} title="${esc(rt('pager.next'))}">${esc(rt('pager.next'))}${icon('arrow-right', 14)}</button>
    </div>`;
}

function batchRow(panel, batch, index) {
  const label = typeof batch?.label === 'string' ? batch.label : '';
  const status = String(batch?.status ?? 'unknown').toLowerCase();
  const rows = lastObservedRows(batch);
  const expected = batch?.expectedRows === undefined ? batch?.anchor?.range?.expectedRows : batch.expectedRows;
  const loaded = rows ? rows.loadedRows : null;
  const filtered = rows ? rows.filteredRows : null;
  const tx = lastObservedTransaction(batch);
  const av = availability(batch);
  const busy = Boolean(panel.busy);
  const canRecheck = av.recheck === 'yes' && !busy;
  const canPreview = av.preview === 'yes' && !busy;
  const identity = batch?.anchor?.identity || {};
  const trusted = batch?.trustedBinding === true;
  return `<tr data-rp-batch="${esc(label)}">
    <td class="rp-cell-label" data-label="${esc(rt('col.label'))}">
      <div class="rp-label-line${panel.expandedLabels.has(label) ? ' is-expanded' : ''}">
        <button type="button" class="rp-label-toggle" data-rp-label-toggle="${esc(label)}"
          aria-expanded="${panel.expandedLabels.has(label)}" title="${esc(label)}" aria-label="${esc(rt('labelToggle'))} · ${esc(label)}">
          <code class="rp-label-text">${esc(label)}</code>
        </button>
        <button type="button" class="rp-mini" data-rp-copy="${esc(label)}" title="${esc(rt('copyLabel'))}"
          aria-label="${esc(rt('copyLabel'))}">${icon('copy', 14)}</button>
      </div>
      <span class="rp-label-meta mono">${esc(batch?.tableName || identity.tableName || '—')} · ${esc(identity.pipelineId || '—')}</span>
    </td>
    <td class="rp-col-status" data-label="${esc(rt('col.status'))}">
      ${statusBadge(status)}
      ${trusted ? '' : `<span class="rp-badge is-warn" title="${esc(rt('untrustedHint'))}">${icon('alert', 12)}${esc(rt('untrusted'))}</span>`}
    </td>
    <td class="rp-col-rows" data-label="${esc(rt('col.rows'))}">
      <dl class="rp-rows">
        <div><dt>${esc(rt('rows.expected'))}</dt><dd>${num(expected)}</dd></div>
        <div><dt>${esc(rt('rows.loaded'))}</dt><dd>${num(loaded)}</dd></div>
        <div><dt>${esc(rt('rows.filtered'))}</dt><dd>${num(filtered)}</dd></div>
      </dl>
    </td>
    <td class="rp-col-tx" data-label="${esc(rt('col.transaction'))}">
      ${tx ? `<code class="rp-tx" title="${esc(tx)}">${esc(tx)}</code>` : `<span class="rp-absent">${esc(rt('notObserved'))}</span>`}
    </td>
    <td class="rp-col-actions" data-label="${esc(rt('col.actions'))}">
      <button type="button" class="btn sm ghost" data-rp-open="${esc(label)}" data-rp-focus="row-open-${index}"
        ${busy ? 'disabled' : ''}>${icon('eye', 14)}${esc(rt('detail'))}</button>
      <button type="button" class="btn sm ghost" data-rp-recheck="${esc(label)}" data-rp-focus="row-recheck-${index}"
        ${canRecheck ? '' : 'disabled'} title="${esc(canRecheck ? rt('recheckNoteShort') : blockedTitle(av.recheckReason))}">${icon('refresh', 14)}${esc(rt('recheckShort'))}</button>
      <button type="button" class="btn sm ghost" data-rp-plan="${esc(label)}" data-rp-focus="row-plan-${index}"
        ${canPreview ? '' : 'disabled'} title="${esc(canPreview ? rt('planNote') : blockedTitle(av.previewReason))}">${icon('repair', 14)}${esc(rt('plan'))}</button>
    </td>
  </tr>`;
}

function ledgerMarkup(panel) {
  const data = panel.data;
  if (!data) {
    return `<div class="empty">${esc(panel.loading ? rt('loading') : rt('unavailable'))}</div>`;
  }
  const items = Array.isArray(data.items) ? data.items : [];
  if (!items.length) return `<div class="empty">${esc(rt('empty'))}</div>`;
  return `<div class="table-wrap rp-table-wrap">
    <table class="data-table rp-table">
      <caption class="rp-caption">${esc(rt('caption'))}</caption>
      <thead><tr>
        <th scope="col">${esc(rt('col.label'))}</th>
        <th scope="col">${esc(rt('col.status'))}</th>
        <th scope="col">${esc(rt('col.rows'))}</th>
        <th scope="col">${esc(rt('col.transaction'))}</th>
        <th scope="col">${esc(rt('col.actions'))}</th>
      </tr></thead>
      <tbody>${items.map((batch, index) => batchRow(panel, batch, index)).join('')}</tbody>
    </table>
  </div>`;
}

function metaText(panel) {
  const data = panel.data;
  const project = data?.projectName || panel.projectName || rt('missing');
  const scope = panel.scope === 'table' && panel.baseTable ? rt('scope.table', panel.baseTable) : rt('scope.all');
  const evaluated = data?.evaluatedAtUtc ? fmtTime(data.evaluatedAtUtc) : rt('notObserved');
  const config = data?.configVersion || rt('missing');
  return rt('meta', project, scope, evaluated, config);
}

/* ------------------------------------------------------------------------------------ */
/* Audit list                                                                           */
/* ------------------------------------------------------------------------------------ */

function outcomeBadge(outcome) {
  const value = String(outcome ?? '').toLowerCase();
  const tone = value === 'applied' ? 'ok' : value === 'denied' ? 'fail' : value === 'duplicate' ? 'warn' : 'idle';
  const key = `web.recovery.audit.outcome.${value}`;
  const text = state.messages[key] ? t(key) : value || rt('unknown');
  return `<span class="rp-badge is-${tone}">${esc(text)}</span>`;
}

function auditItemsMarkup(items) {
  if (!items.length) return `<div class="empty">${esc(rt('auditEmpty'))}</div>`;
  return `<div class="rp-audits">${items
    .map((item) => {
      const label = typeof item?.label === 'string' && item.label ? item.label : '';
      return `<article class="rp-audit-item">
        <header class="rp-audit-head">
          <time class="mono small">${esc(fmtTime(item?.occurredAtUtc))}</time>
          ${outcomeBadge(item?.outcome)}
          <code class="rp-audit-action">${esc(item?.action || rt('missing'))}</code>
        </header>
        <dl class="rp-kv">
          ${label ? `<div><dt>${esc(rt('col.label'))}</dt><dd><code class="rp-wrap">${esc(label)}</code></dd></div>` : ''}
          <div><dt>${esc(rt('operator'))}</dt><dd>${esc(item?.operatorId || rt('missing'))}</dd></div>
          <div><dt>${esc(rt('identity.reasonCode'))}</dt><dd><code>${esc(item?.reasonCode || '—')}</code></dd></div>
          <div><dt>${esc(rt('auditId'))}</dt><dd><code>${esc(item?.auditId || '—')}</code></dd></div>
          ${item?.detail ? `<div><dt>${esc(rt('detail'))}</dt><dd class="rp-wrap">${esc(item.detail)}</dd></div>` : ''}
          ${item?.configVersion ? `<div><dt>${esc(rt('identity.configVersion'))}</dt><dd><code>${esc(item.configVersion)}</code></dd></div>` : ''}
          ${item?.evidenceVersion ? `<div><dt>${esc(rt('identity.evidenceVersion'))}</dt><dd><code class="rp-wrap">${esc(item.evidenceVersion)}</code></dd></div>` : ''}
        </dl>
      </article>`;
    })
    .join('')}</div>`;
}

function auditPayloadMarkup(data, loading, error) {
  const alert = error ? `<div class="rp-alert" role="alert">${failureMarkup(error, 'auditFailed')}</div>` : '';
  if (data && data.available === false) {
    return `${alert}<div class="empty">${esc(rt('auditUnavailable', data.error || data.code || rt('unknown')))}</div>`;
  }
  if (!data && loading) return `${alert}<div class="empty">${esc(rt('loading'))}</div>`;
  if (!data) return alert || `<div class="empty">${esc(rt('auditEmpty'))}</div>`;
  const items = Array.isArray(data.items) ? data.items : [];
  return `${alert}<p class="rp-audit-count small">${esc(rt('auditCount', fmtNumber(numeric(data.count) ?? items.length)))}</p>${auditItemsMarkup(items)}`;
}

/* ------------------------------------------------------------------------------------ */
/* Panel paint                                                                          */
/* ------------------------------------------------------------------------------------ */

function panelFocusKey(panel) {
  const active = document.activeElement;
  if (!panel.node.contains(active)) return null;
  const el = active.closest('[data-rp-focus]');
  return el?.getAttribute('data-rp-focus') || null;
}

function restorePanelFocus(panel, key) {
  if (!key) return;
  const el = panel.node.querySelector(`[data-rp-focus="${key}"]`);
  if (el && !el.disabled) el.focus({ preventScroll: true });
}

function paintSummary(panel) {
  const key = panelFocusKey(panel);
  if (panel.el.summary) panel.el.summary.innerHTML = summaryMarkup(panel);
  restorePanelFocus(panel, key);
}

function paintMeta(panel) {
  if (panel.el.meta) panel.el.meta.textContent = metaText(panel);
}

function paintAlert(panel) {
  const el = panel.el.error;
  if (!el) return;
  const item = panel.alert || panel.error;
  if (!item) {
    el.hidden = true;
    el.innerHTML = '';
    return;
  }
  el.hidden = false;
  el.innerHTML = failureMarkup(item, item.source === 'list' ? 'loadFailed' : 'actionFailed');
}

function paintLedger(panel) {
  const key = panelFocusKey(panel);
  if (panel.el.list) panel.el.list.innerHTML = ledgerMarkup(panel);
  if (panel.el.pager) {
    panel.el.pager.innerHTML = pagerMarkup(panel);
    panel.el.pager.hidden = !panel.data;
  }
  restorePanelFocus(panel, key);
}

function paintFilters(panel) {
  if (!panel.el.root) return;
  for (const button of panel.el.root.querySelectorAll('[data-rp-status]')) {
    button.setAttribute('aria-pressed', String(button.dataset.rpStatus === panel.status));
  }
  const search = panel.el.root.querySelector('[data-rp-search]');
  if (search && search.value !== panel.q) search.value = panel.q;
  const scope = panel.el.root.querySelector('[data-rp-scope]');
  if (scope) scope.value = panel.scope === 'table' && panel.baseTable ? 'table' : 'all';
  const size = panel.el.root.querySelector('[data-rp-pagesize]');
  if (size) size.value = String(panel.pageSize);
}

function paintView(panel) {
  if (!panel.el.root) return;
  for (const button of panel.el.root.querySelectorAll('[data-rp-view]')) {
    button.setAttribute('aria-selected', String(button.dataset.rpView === panel.view));
  }
  for (const pane of panel.el.root.querySelectorAll('[data-rp-pane]')) {
    pane.hidden = pane.dataset.rpPane !== panel.view;
  }
}

function paintAudit(panel) {
  if (!panel.el.auditList) return;
  const key = panelFocusKey(panel);
  panel.el.auditList.innerHTML = auditPayloadMarkup(panel.auditData, panel.auditLoading, panel.auditError);
  restorePanelFocus(panel, key);
}

function paintPanel(panel) {
  paintMeta(panel);
  paintSummary(panel);
  paintAlert(panel);
  paintFilters(panel);
  paintView(panel);
  paintLedger(panel);
  paintAudit(panel);
  if (panel.el.root) panel.el.root.setAttribute('aria-busy', String(Boolean(panel.loading || panel.scopeLoading || panel.auditLoading)));
}

/* ------------------------------------------------------------------------------------ */
/* Panel loading                                                                        */
/* ------------------------------------------------------------------------------------ */

function listParams(panel, summary = false) {
  const params = new URLSearchParams();
  if (panel.scope === 'table' && panel.baseTable) {
    params.set('table', panel.baseTable);
    if (panel.pipelineId) params.set('pipelineId', panel.pipelineId);
  }
  if (summary) {
    params.set('status', 'all');
    params.set('page', '1');
    params.set('pageSize', '1');
  } else {
    params.set('status', panel.status);
    params.set('page', String(panel.page));
    params.set('pageSize', String(panel.pageSize));
    if (panel.q) params.set('q', panel.q);
  }
  return params;
}

function panelCurrent(panel, token, projectAtStart, field) {
  if (panel.disposed || !panel.node.isConnected) return false;
  if (panel[field] !== token) return false;
  return sameProjectName(projectAtStart, presentProject());
}

async function loadList(panel) {
  if (panel.disposed) return;
  const token = ++panel.generation;
  panel.listController?.abort();
  const controller = new AbortController();
  panel.listController = controller;
  const projectAtStart = presentProject();
  panel.loading = true;
  // A click that started a fresh read acknowledges the earlier alert for this list.
  panel.alert = null;
  panel.error = null;
  paintAlert(panel);
  paintLedger(panel);
  try {
    const data = normalize(await api(`/api/recovery/batches?${listParams(panel)}`, { signal: controller.signal }));
    if (!panelCurrent(panel, token, projectAtStart, 'generation')) return;
    panel.loading = false;
    panel.error = null;
    panel.data = data;
    // A shrinking ledger must not strand the operator on an empty trailing page.
    const pages = numeric(data.totalPages) ?? 0;
    if (pages > 0 && panel.page > pages) {
      panel.page = pages;
      return loadList(panel);
    }
    if (pages === 0 && panel.page > 1) {
      panel.page = 1;
      return loadList(panel);
    }
    if (panel.status === 'all' && panel.q === '') panel.scopeCounts = data.filteredCounts || data.counts || panel.scopeCounts;
    paintPanel(panel);
  } catch (error) {
    if (controller.signal.aborted || !panelCurrent(panel, token, projectAtStart, 'generation')) return;
    panel.loading = false;
    panel.error = failure(error, 'list');
    paintPanel(panel);
  } finally {
    if (panel.listController === controller) panel.listController = null;
  }
}

async function loadScope(panel) {
  if (panel.disposed) return;
  const token = ++panel.scopeGeneration;
  panel.scopeController?.abort();
  const controller = new AbortController();
  panel.scopeController = controller;
  const projectAtStart = presentProject();
  panel.scopeLoading = true;
  paintSummary(panel);
  try {
    const data = normalize(await api(`/api/recovery/batches?${listParams(panel, true)}`, { signal: controller.signal }));
    if (!panelCurrent(panel, token, projectAtStart, 'scopeGeneration')) return;
    panel.scopeLoading = false;
    panel.scopeCounts = data.filteredCounts || data.counts || null;
    paintSummary(panel);
  } catch (error) {
    if (controller.signal.aborted || !panelCurrent(panel, token, projectAtStart, 'scopeGeneration')) return;
    panel.scopeLoading = false;
    panel.scopeCounts = null;
    paintSummary(panel);
  } finally {
    if (panel.scopeController === controller) panel.scopeController = null;
  }
}

async function loadAudit(panel) {
  if (panel.disposed) return;
  const token = ++panel.auditGeneration;
  panel.auditController?.abort();
  const controller = new AbortController();
  panel.auditController = controller;
  const projectAtStart = presentProject();
  panel.auditLoading = true;
  panel.auditError = null;
  paintAudit(panel);
  const params = new URLSearchParams({ limit: String(AUDIT_LIMIT) });
  const label = panel.auditLabel.trim();
  if (label) params.set('label', label);
  if (panel.scope === 'table' && panel.pipelineId) params.set('pipelineId', panel.pipelineId);
  try {
    const data = normalize(await api(`/api/recovery/audit?${params}`, { signal: controller.signal }));
    if (panel.disposed || panel.auditGeneration !== token || !sameProjectName(projectAtStart, presentProject())) return;
    panel.auditLoading = false;
    panel.auditData = data;
    paintAudit(panel);
  } catch (error) {
    if (controller.signal.aborted || panel.auditGeneration !== token || panel.disposed) return;
    if (!sameProjectName(projectAtStart, presentProject())) return;
    panel.auditLoading = false;
    panel.auditError = failure(error, 'audit');
    paintAudit(panel);
  } finally {
    if (panel.auditController === controller) panel.auditController = null;
  }
}

function reloadPanel(panel) {
  if (panel.disposed) return Promise.resolve();
  const jobs = [loadScope(panel), loadList(panel)];
  if (panel.view === 'audit') jobs.push(loadAudit(panel));
  return Promise.allSettled(jobs);
}

/* ------------------------------------------------------------------------------------ */
/* Panel events                                                                         */
/* ------------------------------------------------------------------------------------ */

function batchByLabel(panel, label) {
  const items = Array.isArray(panel.data?.items) ? panel.data.items : [];
  return items.find((batch) => batch?.label === label) || null;
}

function switchView(panel, view) {
  if (view !== 'batches' && view !== 'audit') return;
  panel.view = view;
  paintView(panel);
  if (view === 'audit' && !panel.auditData && !panel.auditLoading) loadAudit(panel);
  paintLedger(panel);
}

function changeScope(panel, value) {
  const next = value === 'table' && panel.baseTable ? 'table' : 'all';
  if (panel.scope === next) return;
  panel.scope = next;
  panel.page = 1;
  panel.status = 'all';
  panel.q = '';
  panel.scopeCounts = null;
  panel.data = null;
  panel.error = null;
  panel.auditData = null;
  panel.auditError = null;
  panel.auditLabel = '';
  paintFilters(panel);
  void reloadPanel(panel);
}

async function rowAction(panel, kind, batch) {
  if (!batch || panel.busy || panel.disposed) return;
  const av = availability(batch);
  if (kind === 'recheck' && av.recheck !== 'yes') return;
  if (kind === 'plan' && av.preview !== 'yes') return;
  const label = batch.label;
  const question = rt(kind === 'recheck' ? 'recheckQuestion' : 'planQuestion', label);
  const ok = await confirmAction({
    title: rt(kind === 'recheck' ? 'recheckTitle' : 'previewTitle'),
    message: question,
    confirmText: rt(kind === 'recheck' ? 'recheck' : 'plan'),
  });
  if (!ok || panel.disposed) return;
  panel.busy = `${kind}:${label}`;
  panel.alert = null;
  paintLedger(panel);
  paintAlert(panel);
  try {
    if (kind === 'recheck') {
      const result = await postRecheck(label, expectationFor(batch));
      if (panel.disposed) return;
      panel.busy = null;
      panel.auditData = null;
      toast(rt('recheckDone', codeText(result.reasonCode)), result.recheckSucceeded ? 'ok' : 'info');
      await reloadPanel(panel);
      notifyRecoveryRefresh(result, panel, batch);
    } else {
      const result = await postPlan(label, expectationFor(batch));
      if (panel.disposed) return;
      panel.busy = null;
      await openDetail(panel, label, { plan: result, batch: result.batch || batch });
    }
  } catch (error) {
    if (panel.disposed) return;
    panel.busy = null;
    panel.alert = failure(error, kind);
    paintLedger(panel);
    paintAlert(panel);
  } finally {
    if (!panel.disposed) {
      panel.busy = null;
      paintLedger(panel);
      paintAlert(panel);
    }
  }
}

function onPanelClick(panel, event) {
  const button = event.target.closest('button');
  if (!button || !panel.node.contains(button) || button.disabled) return;
  const d = button.dataset;
  if ('rpRefresh' in d) {
    if (panel.view === 'audit') void loadAudit(panel);
    else void reloadPanel(panel);
    return;
  }
  if (d.rpView) return switchView(panel, d.rpView);
  if (d.rpStatus) {
    if (panel.status !== d.rpStatus) {
      panel.status = d.rpStatus;
      panel.page = 1;
      panel.alert = null;
      paintFilters(panel);
      void loadList(panel);
    }
    return;
  }
  if (d.rpPage) {
    const pages = numeric(panel.data?.totalPages) ?? 0;
    const current = numeric(panel.data?.page) ?? panel.page;
    const next = d.rpPage === 'prev' ? Math.max(1, current - 1) : Math.min(Math.max(pages, 1), current + 1);
    if (next !== current && pages > 0) {
      panel.page = next;
      void loadList(panel);
    }
    return;
  }
  if ('rpLabelToggle' in d) {
    const label = d.rpLabelToggle;
    const line = button.closest('.rp-label-line');
    const expanded = !panel.expandedLabels.has(label);
    if (expanded) panel.expandedLabels.add(label);
    else panel.expandedLabels.delete(label);
    if (line) line.classList.toggle('is-expanded', expanded);
    button.setAttribute('aria-expanded', String(expanded));
    return;
  }
  if ('rpCopy' in d) {
    void copyText(d.rpCopy);
    return;
  }
  if ('rpOpen' in d) {
    void openDetail(panel, d.rpOpen, { batch: batchByLabel(panel, d.rpOpen) });
    return;
  }
  if ('rpRecheck' in d) {
    void rowAction(panel, 'recheck', batchByLabel(panel, d.rpRecheck));
    return;
  }
  if ('rpPlan' in d) {
    void rowAction(panel, 'plan', batchByLabel(panel, d.rpPlan));
    return;
  }
  if ('rpAuditApply' in d) {
    const input = panel.el?.root?.querySelector('[data-rp-audit-label]');
    panel.auditLabel = input ? input.value.trim() : panel.auditLabel;
    void loadAudit(panel);
    return;
  }
  if ('rpAuditClear' in d) {
    panel.auditLabel = '';
    const input = panel.el?.root?.querySelector('[data-rp-audit-label]');
    if (input) input.value = '';
    void loadAudit(panel);
    return;
  }
  if ('rpAuditRefresh' in d) void loadAudit(panel);
}

function onPanelChange(panel, event) {
  const target = event.target;
  if (!(target instanceof HTMLElement)) return;
  if (target.matches('[data-rp-scope]')) return changeScope(panel, target.value);
  if (target.matches('[data-rp-pagesize]')) {
    const size = Number(target.value);
    if (PAGE_SIZES.includes(size) && panel.pageSize !== size) {
      panel.pageSize = size;
      panel.page = 1;
      void loadList(panel);
    }
  }
}

function onPanelInput(panel, event) {
  const target = event.target;
  if (!(target instanceof HTMLElement) || !target.matches('[data-rp-search]')) return;
  clearTimeout(panel.searchTimer);
  const value = target.value.trim();
  panel.searchTimer = setTimeout(() => {
    if (panel.disposed) return;
    if (value === panel.q) return;
    panel.q = value;
    panel.page = 1;
    panel.alert = null;
    void loadList(panel);
  }, 280);
  return value;
}

function onPanelKeydown(panel, event) {
  const target = event.target;
  if (!(target instanceof HTMLElement) || event.key !== 'Enter') return;
  if (target.matches('[data-rp-search]')) {
    event.preventDefault();
    clearTimeout(panel.searchTimer);
    panel.q = target.value.trim();
    panel.page = 1;
    panel.alert = null;
    void loadList(panel);
  } else if (target.matches('[data-rp-audit-label]')) {
    event.preventDefault();
    panel.auditLabel = target.value.trim();
    void loadAudit(panel);
  }
}

function skeleton(panel) {
  const statusButtons = STATUSES.map(
    (status) => `<button type="button" class="rp-chip" data-rp-status="${status}"
      data-rp-focus="status-${status}" aria-pressed="${panel.status === status}">${esc(statusLabel(status))}</button>`
  ).join('');
  const sizes = PAGE_SIZES.map(
    (size) => `<option value="${size}" ${panel.pageSize === size ? 'selected' : ''}>${size}</option>`
  ).join('');
  const scope = panel.baseTable
    ? `<label class="rp-field">${esc(rt('scope'))}
        <select data-rp-scope data-rp-focus="scope">
          <option value="table" ${panel.scope === 'table' ? 'selected' : ''}>${esc(rt('scope.table', panel.baseTable))}</option>
          <option value="all" ${panel.scope === 'all' ? 'selected' : ''}>${esc(rt('scope.all'))}</option>
        </select></label>`
    : '';
  return `<div class="rp">
    <header class="rp-head">
      <div class="rp-heading">
        <h3>${icon('inspect', 18)}${esc(rt('title'))}</h3>
        <p class="rp-sub" data-rp-meta>${esc(rt('loading'))}</p>
      </div>
      <div class="rp-head-actions">
        <button type="button" class="btn sm ghost" data-rp-refresh data-rp-focus="refresh">${icon('refresh', 15)}${esc(rt('refresh'))}</button>
      </div>
    </header>
    <div class="rp-alert" data-rp-error role="alert" hidden></div>
    <section class="rp-summary" data-rp-summary aria-label="${esc(rt('summaryLabel'))}">${esc(rt('loading'))}</section>
    <div class="rp-tabs" role="tablist" aria-label="${esc(rt('views'))}">
      <button type="button" role="tab" class="rp-tab" data-rp-view="batches" aria-selected="true"
        data-rp-focus="view-batches">${esc(rt('tab.batches'))}</button>
      <button type="button" role="tab" class="rp-tab" data-rp-view="audit" aria-selected="false"
        data-rp-focus="view-audit">${esc(rt('tab.audit'))}</button>
    </div>
    <div data-rp-pane="batches">
      <div class="rp-filters">
        <div class="rp-statuses" role="group" aria-label="${esc(rt('status.label'))}">${statusButtons}</div>
        <div class="rp-filter-row">
          <label class="rp-field rp-grow">${esc(rt('searchLabel'))}
            <input type="search" data-rp-search data-rp-focus="search" value="${esc(panel.q)}" autocomplete="off"
              placeholder="${esc(rt('searchPlaceholder'))}" />
          </label>
          ${scope}
          <label class="rp-field">${esc(rt('pageSize'))}
            <select data-rp-pagesize data-rp-focus="pagesize">${sizes}</select>
          </label>
        </div>
      </div>
      <div data-rp-list aria-live="polite"></div>
      <nav class="rp-pager" data-rp-pager aria-label="${esc(rt('pager.label'))}"></nav>
    </div>
    <div data-rp-pane="audit" hidden>
      <div class="rp-filters rp-audit-filters">
        <label class="rp-field rp-grow">${esc(rt('audit.labelFilter'))}
          <input type="search" data-rp-audit-label data-rp-focus="audit-label" value="${esc(panel.auditLabel)}"
            autocomplete="off" placeholder="${esc(rt('searchPlaceholder'))}" />
        </label>
        <div class="rp-filter-row">
          <button type="button" class="btn sm" data-rp-audit-apply data-rp-focus="audit-apply">${icon('search', 14)}${esc(rt('audit.filter'))}</button>
          <button type="button" class="btn sm ghost" data-rp-audit-clear data-rp-focus="audit-clear">${esc(rt('audit.clear'))}</button>
          <button type="button" class="btn sm ghost" data-rp-audit-refresh data-rp-focus="audit-refresh">${icon('refresh', 14)}${esc(rt('refresh'))}</button>
        </div>
      </div>
      <div data-rp-audit-list aria-live="polite"></div>
    </div>
  </div>`;
}

function mountPanel(panel) {
  panel.node.innerHTML = skeleton(panel);
  panel.el = {
    root: panel.node.querySelector('.rp'),
    meta: panel.node.querySelector('[data-rp-meta]'),
    error: panel.node.querySelector('[data-rp-error]'),
    summary: panel.node.querySelector('[data-rp-summary]'),
    list: panel.node.querySelector('[data-rp-list]'),
    pager: panel.node.querySelector('[data-rp-pager]'),
    auditList: panel.node.querySelector('[data-rp-audit-list]'),
  };
  paintFilters(panel);
  paintPanel(panel);
}

function disposePanel(panel) {
  if (panel.disposed) return;
  panel.disposed = true;
  clearTimeout(panel.searchTimer);
  panel.listController?.abort();
  panel.scopeController?.abort();
  panel.auditController?.abort();
  panel.generation += 1;
  panel.scopeGeneration += 1;
  panel.auditGeneration += 1;
  panel.node.removeEventListener('click', panel.handlers.click);
  panel.node.removeEventListener('change', panel.handlers.change);
  panel.node.removeEventListener('input', panel.handlers.input);
  panel.node.removeEventListener('keydown', panel.handlers.keydown);
  if (panels.get(panel.node) === panel) panels.delete(panel.node);
  if (activeDrawer?.panel === panel) {
    activeDrawer.generation += 1;
    activeDrawer.controller?.abort();
    activeDrawer.auditController?.abort();
    activeDrawer = null;
    if (state.drawerKind === 'recovery') closeDrawer();
  }
  panel.node.replaceChildren();
}

/**
 * Mount the W3 recovery review panel into a caller-owned container.
 * The panel balances reads with the current project and container: a response started
 * for another project, table or a disposed panel never paints over the current view.
 */
export function renderRecoveryPanel(container, options = {}) {
  const node = typeof container === 'string' ? document.querySelector(container) : container;
  if (!node || typeof node.addEventListener !== 'function') return null;
  const previous = panels.get(node);
  if (previous) disposePanel(previous);
  const projectName = options.projectName || presentProject();
  const panel = {
    node,
    options: options || {},
    projectName,
    baseTable: options.tableName || null,
    pipelineId: options.pipelineId || null,
    scope: options.tableName ? 'table' : 'all',
    status: 'all',
    q: '',
    page: 1,
    pageSize: PAGE_SIZES.includes(Number(options.pageSize)) ? Number(options.pageSize) : PAGE_SIZES[0],
    data: null,
    scopeCounts: null,
    loading: true,
    scopeLoading: true,
    error: null,
    alert: null,
    busy: null,
    generation: 0,
    scopeGeneration: 0,
    auditGeneration: 0,
    listController: null,
    scopeController: null,
    auditController: null,
    auditData: null,
    auditError: null,
    auditLoading: false,
    auditLabel: '',
    view: 'batches',
    expandedLabels: new Set(),
    disposed: false,
    searchTimer: null,
    closing: false,
  };
  panel.handlers = {
    click: (event) => onPanelClick(panel, event),
    change: (event) => onPanelChange(panel, event),
    input: (event) => onPanelInput(panel, event),
    keydown: (event) => onPanelKeydown(panel, event),
  };
  panels.set(node, panel);
  node.addEventListener('click', panel.handlers.click);
  node.addEventListener('change', panel.handlers.change);
  node.addEventListener('input', panel.handlers.input);
  node.addEventListener('keydown', panel.handlers.keydown);
  mountPanel(panel);
  void reloadPanel(panel);
  return {
    refresh: () => reloadPanel(panel),
    dispose: () => disposePanel(panel),
    openBatch: (label) => openDetail(panel, label, {}),
  };
}

/* ------------------------------------------------------------------------------------ */
/* Drawer                                                                               */
/* ------------------------------------------------------------------------------------ */

function isDrawerCurrent(d) {
  return (
    activeDrawer === d &&
    !d.panel.disposed &&
    state.drawerKind === 'recovery' &&
    $('drawer').open &&
    Boolean($('rp-drawer-root')?.isConnected)
  );
}

function drawerFocusKey(root) {
  const active = document.activeElement;
  if (!root?.contains(active)) return null;
  const el = active.closest('[data-rp-dfocus]');
  return el?.getAttribute('data-rp-dfocus') || null;
}

function paintDrawer(d, { force = false } = {}) {
  const root = $('rp-drawer-root');
  if (!root) return;
  const body = $('drawer-body');
  const scroll = body ? body.scrollTop : 0;
  const focusKey = drawerFocusKey(root);
  const html = drawerMarkup(d);
  if (!force && root.dataset.markup === html) return;
  root.dataset.markup = html;
  root.innerHTML = html;
  if (body) body.scrollTop = scroll;
  if (focusKey) {
    const el = root.querySelector(`[data-rp-dfocus="${focusKey}"]`);
    if (el && !el.disabled) el.focus({ preventScroll: true });
  }
}

function kv(labelKey, valueHtml) {
  return `<div><dt>${esc(rt(labelKey))}</dt><dd>${valueHtml}</dd></div>`;
}

function codeOrAbsent(value) {
  if (value === null || value === undefined || value === '') return `<span class="rp-absent">${esc(rt('notObserved'))}</span>`;
  return `<code class="rp-wrap">${esc(value)}</code>`;
}

function chipList(items) {
  if (!items || !items.length) return `<span class="rp-absent">${esc(rt('none'))}</span>`;
  return `<div class="rp-chips">${items.map((item) => `<code class="rp-chip-code">${esc(item)}</code>`).join('')}</div>`;
}

function localizedChip(group, item) {
  const key = `web.recovery.${group}.${item}`;
  const text = state.messages[key] ? t(key) : String(item);
  return `<span class="rp-prohib" title="${esc(String(item))}">${esc(text)}</span>`;
}

function resultMarkup(result) {
  if (!result?.data) return '';
  const data = result.data;
  if (result.kind === 'recheck') {
    const rows = data.observedRows;
    return `<section class="rp-result${data.recheckSucceeded ? ' is-ok' : ' is-warn'}" role="status">
      <h4>${icon('refresh', 16)}${esc(rt('recheckResult'))}</h4>
      <dl class="rp-kv">
        ${kv('reasonCode', `${esc(codeText(data.reasonCode))} <code>${esc(data.reasonCode || '—')}</code>`)}
        ${kv('localEffect', codeOrAbsent(data.localEffect))}
        ${kv('evidenceAppended', esc(yesNo(data.evidenceAppended)))}
        ${kv('duplicateSuppressed', esc(yesNo(data.duplicateSuppressed)))}
        ${kv('remoteState', codeOrAbsent(data.observedRemoteState))}
        ${kv('observedRows', rows ? `loaded ${num(rows.loadedRows ?? null)} · filtered ${num(rows.filteredRows ?? null)}` : `<span class="rp-absent">${esc(rt('notObserved'))}</span>`)}
        ${kv('auditId', codeOrAbsent(data.auditId))}
        ${kv('evidenceVersion', codeOrAbsent(data.evidenceVersion))}
        ${kv('operator', esc(data.operatorId || rt('missing')))}
      </dl>
      ${machineFlags(data, ['executedAnySwitch', 'remoteWritesIssued', 'resendIssued', 'watermarkAdvanced', 'sourceLogAcknowledged', 'downstreamRefreshed', 'targetPartitionReplaced'])}
    </section>`;
  }
  if (result.kind === 'execute') {
    return `<section class="rp-result${data.executed ? ' is-ok' : ' is-warn'}" role="status">
      <h4>${icon('play', 16)}${esc(rt('executionResult'))}</h4>
      <dl class="rp-kv">
        ${kv('field.executed', esc(yesNo(data.executed)))}
        ${kv('field.applied', esc(yesNo(data.applied)))}
        ${kv('action', codeOrAbsent(data.action))}
        ${kv('reasonCode', `${esc(codeText(data.reasonCode))} <code>${esc(data.reasonCode || '—')}</code>`)}
        ${kv('localEffect', codeOrAbsent(data.localEffect))}
        ${kv('auditId', codeOrAbsent(data.auditId))}
        ${kv('operator', esc(data.operatorId || rt('missing')))}
        ${kv('tokenConsumed', esc(yesNo(data.tokenConsumed)))}
        ${kv('evidenceVersion', codeOrAbsent(data.evidenceVersion))}
      </dl>
      ${machineFlags(data, ['executedAnySwitch', 'remoteWritesIssued', 'resendIssued', 'watermarkAdvanced', 'sourceLogAcknowledged', 'downstreamRefreshed', 'targetPartitionReplaced'])}
    </section>`;
  }
  return '';
}

function prerequisiteText(name) {
  const key = `web.recovery.prereq.${name}`;
  return state.messages[key] ? t(key) : String(name);
}

function stopReasonText(name) {
  if (typeof name !== 'string') return String(name);
  if (name.startsWith('unresolved_batch:')) return name;
  const key = `web.recovery.stop.${name}`;
  return state.messages[key] ? t(key) : name;
}

function planMarkup(d) {
  const plan = d.plan;
  if (!plan) return '';
  const safe = plan.safeAction && typeof plan.safeAction === 'object' ? plan.safeAction : {};
  const preview = plan.replacementPreview && typeof plan.replacementPreview === 'object' ? plan.replacementPreview : {};
  const allowed = safe.allowed === true;
  const prereqs = Array.isArray(safe.prerequisites) ? safe.prerequisites : [];
  const missing = Array.isArray(safe.missingPrerequisites) ? safe.missingPrerequisites : [];
  const missingSet = new Set(missing);
  const stopReasons = Array.isArray(preview.stopReasons) ? preview.stopReasons : [];
  const affectedLabels = Array.isArray(preview.affectedLabels) ? preview.affectedLabels : [];
  const previewSteps = Array.isArray(preview.previewSteps) ? preview.previewSteps : [];
  const prohibitions = Array.isArray(plan.prohibitions) ? plan.prohibitions : [];
  const stopPoint = preview.stopPoint === undefined || preview.stopPoint === null ? rt('missing') : String(preview.stopPoint);
  const switchValue = plan.executedAnySwitch !== undefined ? plan.executedAnySwitch : preview.executedAnySwitch;
  const token = d.token;
  const canExecute = Boolean(token) && serverAllowsExecute(plan);
  const blockedReason = plan.approvalBlockedReason ? codeText(plan.approvalBlockedReason) + ' · ' + plan.approvalBlockedReason : null;
  const hadApproval = plan.issuedApproval === true;
  const busyExecute = d.busy === 'execute';
  const busyApprove = d.busy === 'approve';
  const missingHtml = missing.length
    ? `<ul class="rp-missing-list">${missing.map((name) => `<li><code>${esc(name)}</code> ${esc(prerequisiteText(name))}</li>`).join('')}</ul>`
    : `<span class="rp-ok">${esc(rt('prerequisitesMet'))}</span>`;
  const prereqHtml = prereqs.length
    ? `<details class="rp-details"><summary>${esc(rt('prerequisites', prereqs.length))}</summary>
        <ul class="rp-prereqs">${prereqs
          .map((name) => {
            const absent = missingSet.has(name);
            return `<li class="${absent ? 'is-missing' : 'is-met'}">${icon(absent ? 'status-fail' : 'check', 13)}<code>${esc(name)}</code> ${esc(prerequisiteText(name))}</li>`;
          })
          .join('')}</ul></details>`
    : '';
  return `<section class="rp-plan">
    <div class="rp-section-head">
      <h4>${icon('repair', 16)}${esc(rt('planTitle'))}</h4>
      <span class="small">${esc(rt('planNote'))}</span>
    </div>
    <dl class="rp-kv">
      ${kv('safeAction', `${codeOrAbsent(safe.action)} ${allowed
        ? `<span class="rp-badge is-ok">${esc(rt('allowed'))}</span>`
        : `<span class="rp-badge is-fail">${esc(rt('blocked'))}</span>`}`)}
      ${kv('reasonCode', `${esc(codeText(safe.reasonCode))} <code>${esc(safe.reasonCode || '—')}</code>`)}
      ${kv('stopPoint', `<code class="rp-wrap">${esc(stopPoint)}</code>`)}
      ${kv('executedAnySwitch', `<code class="rp-wrap">executedAnySwitch: ${esc(machineBool(switchValue))}</code>`)}
      ${kv('missingPrerequisites', missingHtml)}
      ${kv('previewReady', esc(yesNo(preview.previewReady)))}
      ${kv('previewReason', `${esc(codeText(preview.reasonCode))} <code>${esc(preview.reasonCode || '—')}</code>`)}
      ${kv('stopReasons', stopReasons.length
        ? `<ul class="rp-stop-list">${stopReasons.map((name) => `<li><code>${esc(name)}</code> ${esc(stopReasonText(name))}</li>`).join('')}</ul>`
        : `<span class="rp-absent">${esc(rt('none'))}</span>`)}
      ${kv('affectedLabels', chipList(affectedLabels))}
      ${kv('previewSteps', chipList(previewSteps))}
      ${kv('prohibitions', prohibitions.length
        ? `<div class="rp-chips">${prohibitions.map((name) => localizedChip('prohibition', name)).join('')}</div>`
        : `<span class="rp-absent">${esc(rt('none'))}</span>`)}
    </dl>
    ${prereqHtml}
    <p class="rp-note small">${esc(rt('prohibitionsNote'))}</p>
    <div class="rp-approval">
      <h5>${icon('check', 15)}${esc(rt('approval'))}</h5>
      ${
        canExecute
          ? `<p class="rp-note">${esc(rt('approvalIssued'))}</p>
            <dl class="rp-kv">
              ${kv('approvalAction', codeOrAbsent(safe.action || plan.action))}
              ${kv('operator', esc(plan.operatorId || rt('missing')))}
              ${kv('approvalExpires', plan.expiresAtUtc ? esc(fmtTime(plan.expiresAtUtc)) : esc(rt('missing')))}
            </dl>
            <p class="rp-note small">${esc(rt('approvalHint'))}</p>
            <button type="button" class="btn primary" data-rp-execute data-rp-dfocus="execute" ${busyExecute || d.busy ? 'disabled' : ''}>
              ${icon(busyExecute ? 'status-running' : 'play', 15)}${esc(rt(busyExecute ? 'executing' : 'execute'))}
            </button>`
          : `<p class="rp-blocked"><strong>${esc(rt('approvalNotIssued'))}</strong>${
              hadApproval
                ? ` · ${esc(rt('newPreviewRequired'))}`
                : blockedReason
                  ? ` · <code>${esc(plan.approvalBlockedReason)}</code> ${esc(blockedReason)}`
                  : ''
            }</p>
            ${!allowed && safe.reasonCode ? `<p class="rp-note small"><code>${esc(safe.reasonCode)}</code> ${esc(codeText(safe.reasonCode))}</p>` : ''}`
      }
      ${!canExecute && allowed && plan.issuedApproval !== true
        ? `<p class="rp-note small">${esc(rt('issueApprovalHint'))}</p>
          <button type="button" class="btn sm" data-rp-approve data-rp-dfocus="approve" ${busyApprove || d.busy ? 'disabled' : ''}>
            ${icon(busyApprove ? 'status-running' : 'check', 15)}${esc(rt(busyApprove ? 'issueApprovalRunning' : 'issueApproval'))}
          </button>`
        : ''}
    </div>
  </section>`;
}

/* ------------- drawer content ------------- */

function firstErrorEvidence(batch, evidence) {
  if (evidence?.isFirstError === true) return true;
  const ref = batch?.firstErrorRef;
  return Boolean(ref && evidence?.firstErrorRef && evidence.firstErrorRef === ref);
}

function evidenceMarkup(batch, evidence, position) {
  const first = firstErrorEvidence(batch, evidence);
  const conflict = evidence?.isConflict === true;
  const legacy = evidence?.versioned === false || evidence?.legacy === true;
  const rows = evidence?.rows || null;
  const indexText = evidence?.index ?? position;
  const range = evidence?.range || null;
  return `<li class="rp-evidence${first ? ' is-first-error' : ''}${conflict ? ' is-conflict' : ''}"
      data-rp-evidence-index="${esc(String(indexText))}">
    <div class="rp-evidence-head">
      <time class="rp-evidence-time mono">${esc(fmtTime(evidence?.observedAtUtc))}</time>
      <span class="rp-badge is-idle">${esc(enumLabel('evidence.stage', evidence?.stage))}</span>
      ${first ? `<span class="rp-first-badge" title="${esc(rt('firstErrorHint'))}">${icon('alert', 13)}${esc(rt('badge.firstError'))}</span>` : ''}
      ${conflict ? `<span class="rp-badge is-fail">${esc(rt('badge.conflict'))}</span>` : ''}
      ${legacy ? `<span class="rp-badge is-warn">${esc(rt('badge.legacy'))}</span>` : ''}
      <span class="rp-evidence-index mono">#${esc(String(indexText))}</span>
    </div>
    <dl class="rp-evidence-grid">
      <div><dt>${esc(rt('evidence.attempt'))}</dt><dd>${num(evidence?.attempt)}</dd></div>
      <div><dt>${esc(rt('evidence.source'))}</dt><dd>${esc(enumLabel('evidence.source', evidence?.source))}</dd></div>
      <div><dt>${esc(rt('evidence.remoteState'))}</dt><dd>${codeOrAbsent(evidence?.remoteState)}</dd></div>
      <div><dt>${esc(rt('evidence.transaction'))}</dt><dd>${evidence?.transactionId
        ? `<code class="rp-tx" title="${esc(evidence.transactionId)}">${esc(evidence.transactionId)}</code>`
        : `<span class="rp-absent">${esc(rt('notObserved'))}</span>`}</dd></div>
      <div class="rp-evidence-rows"><dt>${esc(rt('evidence.rows'))}</dt><dd>
        loaded ${num(rows ? rows.loadedRows : null)} · filtered ${num(rows ? rows.filteredRows : null)} ·
        total ${num(rows ? rows.totalRows : null)} · unselected ${num(rows ? rows.unselectedRows : null)}
      </dd></div>
      <div><dt>${esc(rt('evidence.firstErrorRef'))}</dt><dd>${codeOrAbsent(evidence?.firstErrorRef)}</dd></div>
      <div><dt>${esc(rt('evidence.digest'))}</dt><dd><code class="rp-tx" title="${esc(evidence?.digest || '')}">${esc(evidence?.digest || rt('missing'))}</code></dd></div>
      ${range ? `<div><dt>${esc(rt('identity.range'))}</dt><dd><code>${esc(range.split || '—')} / ${esc(String(range.ordinal ?? '—'))}</code> · ${num(range.expectedRows)} ${esc(rt('rows.expectedShort'))}</dd></div>` : ''}
    </dl>
  </li>`;
}

function identityMarkup(batch) {
  const identity = batch?.anchor?.identity || batch?.identity || {};
  const target = batch?.anchor?.target || {};
  const range = batch?.anchor?.range || {};
  const targetText = [target.targetInstance, target.targetDatabase, target.targetTable].filter(Boolean).join(' · ');
  return `<dl class="rp-kv rp-identity">
    ${kv('identity.project', codeOrAbsent(identity.projectName || batch?.projectName))}
    ${kv('identity.pipeline', codeOrAbsent(identity.pipelineId))}
    ${kv('identity.table', codeOrAbsent(batch?.tableName || identity.tableName))}
    ${kv('identity.mappingHash', codeOrAbsent(identity.mappingHash))}
    ${kv('identity.targetKey', codeOrAbsent(identity.targetKey))}
    ${kv('identity.target', targetText ? esc(targetText) : `<span class="rp-absent">${esc(rt('notObserved'))}</span>`)}
    ${kv('identity.label', codeOrAbsent(batch?.label))}
    ${kv('identity.digest', codeOrAbsent(batch?.anchor?.digest))}
    ${kv('identity.range', `${codeOrAbsent(range.split)} / ${esc(String(range.ordinal ?? '—'))}${
      range.through ? ` → ${esc(range.through)}` : ''
    }${range.temporaryPartition ? ` · ${esc(range.temporaryPartition)}` : ''}`)}
    ${kv('identity.expectedRows', num(batch?.expectedRows ?? range.expectedRows ?? undefined))}
    ${kv('identity.confirmedRows', num(batch?.confirmedRows ?? undefined))}
    ${kv('identity.localStage', esc(enumLabel('stage', batch?.localStage)))}
    ${kv('identity.outcome', esc(enumLabel('outcome', batch?.outcome)))}
    ${kv('identity.trusted', batch?.trustedBinding === true
      ? esc(rt('identity.trusted.yes'))
      : batch?.trustedBinding === false
        ? `<span class="rp-fail">${esc(rt('identity.trusted.no'))}</span>`
        : esc(rt('missing')))}
    ${kv('identity.configVersion', codeOrAbsent(batch?.configVersion))}
    ${kv('identity.evidenceVersion', codeOrAbsent(batch?.evidenceVersion))}
    ${kv('identity.evidenceStateVersion', num(batch?.evidenceStateVersion))}
    ${kv('identity.attempt', `${num(batch?.attempt ?? undefined)} / ${num(batch?.nextAttempt ?? undefined)}`)}
    ${kv('identity.evidenceCount', `${num(batch?.evidenceCount ?? undefined)} · ${esc(rt('badge.legacy'))} ${num(batch?.legacyCount ?? undefined)}`)}
  </dl>`;
}

function availabilityMarkup(batch) {
  const av = availability(batch);
  const row = (labelKey, state, reason) =>
    `<li><span class="rp-avail-label">${esc(rt(labelKey))}</span><span class="rp-avail-state is-${state}">${
      state === 'yes' ? esc(rt('yes')) : state === 'no' ? esc(rt('no')) : esc(rt('unknown'))
    }</span>${reason ? `<code class="rp-avail-reason">${esc(reason)}</code>` : ''}</li>`;
  return `<ul class="rp-avail">
    ${row('availability.recheck', av.recheck, av.recheckReason)}
    ${row('availability.preview', av.preview, av.previewReason)}
    ${row('availability.execute', av.execute, av.executeReason)}
  </ul>`;
}

function prohibitionsMarkup(batch) {
  const names = Array.isArray(batch?.prohibitions?.names) ? batch.prohibitions.names : [];
  const mask = batch?.prohibitions?.mask;
  return `<section class="rp-block">
    <h4>${icon('stop', 15)}${esc(rt('prohibitions'))}</h4>
    <p class="rp-note small">${esc(rt('prohibitionsNote'))}</p>
    ${names.length
      ? `<div class="rp-prohibs">${names.map((name) => localizedChip('prohibition', name)).join('')}</div>`
      : `<p class="rp-absent">${esc(rt('noProhibitions'))}</p>`}
    ${mask !== undefined && mask !== null ? `<p class="rp-note small mono">mask: ${esc(String(mask))}</p>` : ''}
  </section>`;
}

function timelineMarkup(batch) {
  const timeline = timelineOf(batch);
  if (!timeline.length) {
    return `<section class="rp-block"><h4>${icon('activity', 15)}${esc(rt('evidenceTitle'))}</h4>
      <div class="empty">${esc(rt('evidenceEmpty'))}</div></section>`;
  }
  return `<section class="rp-block">
    <h4>${icon('activity', 15)}${esc(rt('evidenceTitle'))}
      <span class="rp-count small">${esc(rt('evidenceCount', fmtNumber(timeline.length)))}</span></h4>
    <ol class="rp-timeline">${timeline.map((evidence, position) => evidenceMarkup(batch, evidence, position)).join('')}</ol>
  </section>`;
}

function drawerDetailMarkup(d) {
  const batch = d.batch;
  const av = availability(batch);
  const identity = batch.anchor?.identity || batch?.identity || {};
  const busy = Boolean(d.busy);
  const canRecheck = av.recheck === 'yes' && !busy;
  const canPreview = av.preview === 'yes' && !busy;
  const firstErrorRef = batch.firstErrorRef;
  return `<div class="rp-detail-top">
      <div class="rp-detail-label">
        <code class="rp-wrap">${esc(batch.label || d.label)}</code>
        <button type="button" class="rp-mini" data-rp-copy="${esc(batch.label || d.label)}"
          aria-label="${esc(rt('copyLabel'))}" title="${esc(rt('copyLabel'))}">${icon('copy', 14)}</button>
      </div>
      <div class="rp-detail-badges">
        ${statusBadge(batch.status)}
        ${batch.trustedBinding === false
          ? `<span class="rp-badge is-fail">${icon('alert', 12)}${esc(rt('untrusted'))}</span>`
          : ''}
        ${batch.hasConflict === true ? `<span class="rp-badge is-fail">${esc(rt('badge.conflict'))}</span>` : ''}
      </div>
      <p class="rp-note"><code>${esc(batch.reasonCode || '—')}</code> ${esc(codeText(batch.reasonCode))}</p>
      ${batch.detail ? `<p class="rp-note">${esc(batch.detail)}</p>` : ''}
      ${batch.bindingWarning
        ? `<p class="rp-alert-line">${icon('alert', 15)}<strong>${esc(rt('identity.bindingWarning'))}</strong> <code>${esc(batch.bindingWarning)}</code></p>`
        : ''}
    </div>
    ${firstErrorRef
      ? `<section class="rp-first-error" aria-label="${esc(rt('badge.firstError'))}">
          <div>${icon('alert', 16)}<strong>${esc(rt('firstErrorTitle'))}</strong></div>
          <code class="rp-wrap">${esc(firstErrorRef)}</code>
          <p class="rp-note small">${esc(rt('firstErrorHint'))}</p>
        </section>`
      : ''}
    <section class="rp-block">
      <h4>${icon('activity', 15)}${esc(rt('identity'))}</h4>
      ${identityMarkup(batch)}
      <h5>${esc(rt('availability'))}</h5>
      ${availabilityMarkup(batch)}
    </section>
    ${d.result ? resultMarkup(d.result) : ''}
    <section class="rp-block rp-action-block">
      <h4>${icon('refresh', 15)}${esc(rt('recheckTitle'))}</h4>
      <p class="rp-note">${esc(rt('recheckNote'))}</p>
      <button type="button" class="btn sm" data-rp-recheck="${esc(batch.label || d.label)}" data-rp-dfocus="recheck"
        ${canRecheck ? '' : 'disabled'} title="${esc(canRecheck ? rt('recheckNoteShort') : blockedTitle(av.recheckReason))}">
        ${icon(d.busy === 'recheck' ? 'status-running' : 'refresh', 14)}${esc(rt(d.busy === 'recheck' ? 'recheckRunning' : 'recheck'))}
      </button>
      ${!canRecheck && !busy ? `<p class="rp-blocked">${esc(blockedTitle(av.recheckReason))}</p>` : ''}
    </section>
    <section class="rp-block rp-action-block">
      <h4>${icon('repair', 15)}${esc(rt('planTitle'))}</h4>
      <p class="rp-note">${esc(rt('planNote'))}</p>
      <button type="button" class="btn sm" data-rp-plan="${esc(batch.label || d.label)}" data-rp-dfocus="plan"
        ${canPreview ? '' : 'disabled'} title="${esc(canPreview ? rt('planNote') : blockedTitle(av.previewReason))}">
        ${icon(d.busy === 'plan' ? 'status-running' : 'eye', 14)}${esc(rt(d.busy === 'plan' ? 'previewRunning' : 'plan'))}
      </button>
      ${!canPreview && !busy ? `<p class="rp-blocked">${esc(blockedTitle(av.previewReason))}</p>` : ''}
      ${d.plan ? planMarkup(d) : ''}
    </section>
    ${timelineMarkup(batch)}
    ${prohibitionsMarkup(batch)}
    <p class="rp-note small mono">${esc(identity.projectName || '')} · ${esc(batch.evidenceVersion || '')}</p>`;
}

function drawerAuditMarkup(d) {
  const alert = d.auditError ? `<div class="rp-alert" role="alert">${failureMarkup(d.auditError, 'auditFailed')}</div>` : '';
  const refresh = `<div class="rp-audit-tools">
      <button type="button" class="btn sm ghost" data-rp-daudit-refresh data-rp-dfocus="daudit-refresh">
        ${icon('refresh', 14)}${esc(rt('refresh'))}</button>
    </div>`;
  if (d.audit && d.audit.available === false) {
    return `${refresh}${alert}<div class="empty">${esc(rt('auditUnavailable', d.audit.error || d.audit.code || rt('unknown')))}</div>`;
  }
  if (!d.audit && d.auditLoading) return `${refresh}${alert}<div class="empty">${esc(rt('loading'))}</div>`;
  if (!d.audit) return `${refresh}${alert}<div class="empty">${esc(rt('auditEmpty'))}</div>`;
  const items = Array.isArray(d.audit.items) ? d.audit.items : [];
  return `${refresh}${alert}<p class="rp-audit-count small">${esc(rt('auditCount', fmtNumber(numeric(d.audit.count) ?? items.length)))}</p>${auditItemsMarkup(items)}`;
}

function drawerMarkup(d) {
  const label = d.batch?.label || d.label;
  const head = `<div class="rp-drawer-head">
      <p class="rp-note small">${esc(rt('detailHint'))}</p>
      <div class="rp-tabs" role="tablist" aria-label="${esc(rt('detailViews'))}">
        <button type="button" role="tab" class="rp-tab" data-rp-dtab="detail" aria-selected="${d.tab === 'detail'}"
          data-rp-dfocus="dtab-detail">${esc(rt('tab.detail'))}</button>
        <button type="button" role="tab" class="rp-tab" data-rp-dtab="audit" aria-selected="${d.tab === 'audit'}"
          data-rp-dfocus="dtab-audit">${esc(rt('tab.audit'))}</button>
      </div>
    </div>`;
  let body;
  if (d.loading) {
    body = `<div class="empty">${esc(rt('detailLoading'))}</div>`;
  } else if (!d.batch) {
    body = d.loadError
      ? `<div class="rp-alert" role="alert">${failureMarkup(d.loadError, 'detailFailed')}</div>
        <div class="rp-drawer-actions"><button type="button" class="btn sm" data-rp-detail-retry data-rp-dfocus="detail-retry">
          ${icon('refresh', 14)}${esc(rt('retry'))}</button></div>`
      : `<div class="empty">${esc(rt('detailNotFound'))}</div>`;
  } else if (d.tab === 'audit') {
    body = drawerAuditMarkup(d);
  } else {
    // A quiet refresh that failed keeps the last valid detail visible and names the error.
    const alert = d.error
      ? `<div class="rp-alert" role="alert">${failureMarkup(d.error, 'actionFailed')}</div>`
      : d.loadError
        ? `<div class="rp-alert" role="alert">${failureMarkup(d.loadError, 'detailFailed')}</div>`
        : '';
    body = alert + drawerDetailMarkup(d);
  }
  return `${head}${body}<p class="rp-drawer-foot mono small">${esc(label)}</p>`;
}

async function loadBatchDetail(d, { quiet = false } = {}) {
  const token = ++d.generation;
  d.controller?.abort();
  const controller = new AbortController();
  d.controller = controller;
  const projectAtStart = presentProject();
  if (!quiet) {
    d.loading = true;
    d.loadError = null;
    paintDrawer(d);
  }
  try {
    const batch = normalize(await api(`/api/recovery/batches/${encodeURIComponent(d.label)}`, { signal: controller.signal }));
    if (!isDrawerCurrent(d) || d.generation !== token) return;
    if (!sameProjectName(projectAtStart, presentProject())) return;
    if (batch?.label && batch.label !== d.label) return;
    if (!batch || typeof batch !== 'object') throw new Error('empty_response');
    d.batch = batch;
    d.loading = false;
    d.loadError = null;
    paintDrawer(d);
  } catch (error) {
    if (controller.signal.aborted || d.generation !== token || !isDrawerCurrent(d)) return;
    d.loading = false;
    d.loadError = failure(error, 'detail');
    paintDrawer(d);
  } finally {
    if (d.controller === controller) d.controller = null;
  }
}

async function loadDrawerAudit(d) {
  if (!isDrawerCurrent(d)) return;
  const token = ++d.auditGeneration;
  d.auditController?.abort();
  const controller = new AbortController();
  d.auditController = controller;
  const projectAtStart = presentProject();
  d.auditLoading = true;
  d.auditError = null;
  paintDrawer(d);
  const params = new URLSearchParams({ limit: String(AUDIT_LIMIT), label: d.label });
  const pipelineId = d.batch?.anchor?.identity?.pipelineId;
  if (pipelineId) params.set('pipelineId', pipelineId);
  try {
    const data = normalize(await api(`/api/recovery/audit?${params}`, { signal: controller.signal }));
    if (!isDrawerCurrent(d) || d.auditGeneration !== token) return;
    if (!sameProjectName(projectAtStart, presentProject())) return;
    d.auditLoading = false;
    d.audit = data;
    paintDrawer(d);
  } catch (error) {
    if (controller.signal.aborted || d.auditGeneration !== token || !isDrawerCurrent(d)) return;
    d.auditLoading = false;
    d.auditError = failure(error, 'audit');
    paintDrawer(d);
  } finally {
    if (d.auditController === controller) d.auditController = null;
  }
}

function switchDrawerTab(d, tab) {
  if (tab !== 'detail' && tab !== 'audit') return;
  d.tab = tab;
  paintDrawer(d);
  if (tab === 'audit' && !d.audit && !d.auditLoading) void loadDrawerAudit(d);
}

function forgetApproval(d) {
  d.token = null;
  d.approvalSessionId = null;
}

async function drawerRecheck(d) {
  const batch = d.batch;
  if (!batch || d.busy || !isDrawerCurrent(d)) return;
  if (availability(batch).recheck !== 'yes') return;
  const ok = await confirmAction({
    title: rt('recheckTitle'),
    message: rt('recheckQuestion', batch.label || d.label),
    confirmText: rt('recheck'),
  });
  if (!ok || !isDrawerCurrent(d) || d.busy) return;
  d.busy = 'recheck';
  d.error = null;
  forgetApproval(d);
  d.plan = null;
  paintDrawer(d);
  const label = d.label;
  try {
    const data = await postRecheck(label, expectationFor(batch));
    if (!isDrawerCurrent(d)) return;
    d.busy = null;
    d.result = { kind: 'recheck', data };
    if (data.batch) d.batch = data.batch;
    d.plan = null;
    forgetApproval(d);
    paintDrawer(d);
    toast(rt('recheckDone', codeText(data.reasonCode)), data.recheckSucceeded ? 'ok' : 'info');
    await refreshDrawerAfterMutation(d, data);
  } catch (error) {
    if (!isDrawerCurrent(d)) return;
    d.busy = null;
    d.plan = null;
    forgetApproval(d);
    d.error = failure(error, 'recheck');
    paintDrawer(d);
  }
}

async function drawerPlan(d) {
  const batch = d.batch;
  if (!batch || d.busy || !isDrawerCurrent(d)) return;
  if (availability(batch).preview !== 'yes') return;
  const ok = await confirmAction({
    title: rt('previewTitle'),
    message: rt('planQuestion', batch.label || d.label),
    confirmText: rt('plan'),
  });
  if (!ok || !isDrawerCurrent(d) || d.busy) return;
  d.busy = 'plan';
  d.error = null;
  forgetApproval(d);
  d.plan = null;
  paintDrawer(d);
  try {
    const data = await postPlan(d.label, expectationFor(batch));
    if (!isDrawerCurrent(d)) return;
    d.busy = null;
    d.plan = data;
    d.token = executableToken(data);
    d.approvalSessionId = null;
    if (data.batch) d.batch = data.batch;
    d.error = null;
    paintDrawer(d);
  } catch (error) {
    if (!isDrawerCurrent(d)) return;
    d.busy = null;
    d.plan = null;
    forgetApproval(d);
    d.error = failure(error, 'plan');
    paintDrawer(d);
  }
}

async function drawerApprove(d) {
  if (!isDrawerCurrent(d) || d.busy) return;
  const plan = d.plan;
  if (!plan) return;
  const safe = plan.safeAction && typeof plan.safeAction === 'object' ? plan.safeAction : {};
  if (safe.allowed !== true || plan.executedAnySwitch === true || d.token) return;
  const ok = await confirmAction({
    title: rt('issueApprovalTitle'),
    message: rt('issueApprovalQuestion', safe.action || plan.action || '—', d.label),
    confirmText: rt('issueApprovalConfirm'),
  });
  if (!ok || !isDrawerCurrent(d) || d.busy) return;
  if (!d.plan || d.plan !== plan || d.plan.safeAction?.allowed !== true) return;
  d.busy = 'approve';
  d.error = null;
  paintDrawer(d);
  try {
    const data = await postApprove(d.label, expectationFor(d.batch));
    if (!isDrawerCurrent(d)) return;
    d.busy = null;
    d.plan = data;
    d.token = executableToken(data);
    // The approval is bound to the session that issued it; execute must present the same id.
    d.approvalSessionId = d.token ? (operatorSession?.sessionId || null) : null;
    if (data.batch) d.batch = data.batch;
    d.error = null;
    paintDrawer(d);
  } catch (error) {
    if (!isDrawerCurrent(d)) return;
    d.busy = null;
    forgetApproval(d);
    d.error = failure(error, 'approve');
    paintDrawer(d);
  }
}

async function drawerExecute(d) {
  if (!isDrawerCurrent(d) || d.busy) return;
  const plan = d.plan;
  const token = d.token;
  const sessionId = d.approvalSessionId;
  if (!plan || !token || !serverAllowsExecute(plan)) return;
  const ok = await confirmAction({
    title: rt('executeTitle'),
    message: rt('executeQuestion', plan.safeAction?.action || plan.action || '—', d.label),
    danger: true,
    confirmText: rt('executeConfirm'),
  });
  if (!ok || !isDrawerCurrent(d) || d.busy) return;
  if (!d.plan || d.token !== token || !serverAllowsExecute(d.plan)) return;
  d.busy = 'execute';
  d.error = null;
  paintDrawer(d);
  try {
    const data = await postExecute(d.label, token, expectationFor(d.batch), sessionId);
    // A one-shot token is never used twice, whether the server accepted it or not.
    forgetApproval(d);
    if (!isDrawerCurrent(d)) return;
    d.busy = null;
    d.result = { kind: 'execute', data };
    d.plan = null;
    if (data.batch) d.batch = data.batch;
    paintDrawer(d);
    toast(rt('executed', codeText(data.reasonCode)), data.executed ? 'ok' : 'error');
    await refreshDrawerAfterMutation(d, data);
  } catch (error) {
    forgetApproval(d);
    if (!isDrawerCurrent(d)) return;
    d.busy = null;
    d.plan = null;
    d.error = failure(error, 'execute');
    paintDrawer(d);
  }
}

async function refreshDrawerAfterMutation(d, result) {
  const panel = d.panel;
  d.audit = null;
  d.auditError = null;
  if (panel && !panel.disposed) {
    // Evidence changed, so a previously fetched audit list must not be shown as current.
    panel.auditData = null;
    void reloadPanel(panel);
  }
  if (isDrawerCurrent(d)) await loadBatchDetail(d, { quiet: Boolean(d.batch) });
  notifyRecoveryRefresh(result, d.panel, d.batch);
}

function onDrawerClick(d, event) {
  const button = event.target.closest('button');
  if (!button || button.disabled || !isDrawerCurrent(d)) return;
  const data = button.dataset;
  if (data.rpDtab) return switchDrawerTab(d, data.rpDtab);
  if ('rpDauditRefresh' in data) return void loadDrawerAudit(d);
  if ('rpDetailRetry' in data) return void loadBatchDetail(d);
  if ('rpRecheck' in data) return void drawerRecheck(d);
  if ('rpPlan' in data) return void drawerPlan(d);
  if ('rpApprove' in data) return void drawerApprove(d);
  if ('rpExecute' in data) return void drawerExecute(d);
  if ('rpCopy' in data) return void copyText(data.rpCopy);
  if ('rpLabelToggle' in data) return;
}

function onDrawerKeydown(d, event) {
  if (event.key !== 'Enter' || !isDrawerCurrent(d)) return;
  const target = event.target;
  if (!(target instanceof HTMLElement) || !target.matches('[data-rp-audit-label]')) return;
  event.preventDefault();
  d.audit = null;
  d.tab = 'audit';
  paintDrawer(d);
  void loadDrawerAudit(d);
}

async function openDetail(panel, label, preload = {}) {
  if (panel.disposed || typeof label !== 'string' || !label) return;
  const batch = preload.batch || preload.plan?.batch || preload.result?.data?.batch || null;
  const d = {
    panel,
    label,
    batch,
    plan: preload.plan || null,
    token: null,
    approvalSessionId: null,
    result: preload.result || null,
    error: null,
    loadError: null,
    loading: !batch,
    busy: null,
    tab: 'detail',
    generation: 0,
    controller: null,
    auditGeneration: 0,
    auditController: null,
    audit: null,
    auditLoading: false,
    auditError: null,
  };
  if (d.plan) {
    d.token = executableToken(d.plan);
    d.approvalSessionId = d.token ? (operatorSession?.sessionId || null) : null;
  }
  d.loading = !d.batch;
  activeDrawer = d;
  openDrawer({ title: rt('detailTitle'), sub: label, body: '<div id="rp-drawer-root" class="rp rp-drawer"></div>', kind: 'recovery' });
  const root = $('rp-drawer-root');
  if (!root) return;
  root.addEventListener('click', (event) => onDrawerClick(d, event));
  root.addEventListener('keydown', (event) => onDrawerKeydown(d, event));
  paintDrawer(d, { force: true });
  if (d.loading) await loadBatchDetail(d);
  else if (!preload.plan && !preload.result) await loadBatchDetail(d, { quiet: true });
}
