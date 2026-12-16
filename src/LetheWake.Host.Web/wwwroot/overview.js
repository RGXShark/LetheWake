import { $, esc, flow, t, state, fmtTime, fmtNumber, patch, findNamed, same, explainFailure } from './ui.js';
import { dayMark, drawFlow, icon } from './visuals.js';
import { v2, canEdit } from './plugins.js';
import { needsFull, selectTable, graphValues, partitionWindow, downstream } from './model.js';

const tr = (id, ...args) => t('web.ui.' + id, ...args);
let preference = null;
let selectedDate = null;
let lastTable;
const sizer = new ResizeObserver((entries) => {
  for (const entry of entries) drawFlow(entry.target);
});

export function selectFocus(name, day = null) {
  preference = name;
  selectedDate = day;
}

function timeline(win) {
  const step = (day, direction, label) =>
    day
      ? `<button class="tool" data-day="${day}" aria-label="${tr(label)}">${icon('arrow-' + direction)}</button>`
      : '';
  return `<div class="time-strip">
    ${step(win.previous, 'left', 'previous')}
    <div class="dates" role="group" aria-label="${tr('date')}" style="--days:${win.days.length}">
    ${win.days
      .map(
        ({ day, kind }) => `
      <button data-day="${day}" data-focus="part-${day}" data-kind="${kind}" aria-pressed="${win.selected.day === day}"
        aria-label="${day} · ${tr(kind)}" title="${day} · ${tr(kind)}">
        ${dayMark(kind === 'verified' ? 'ok' : kind)}
        <span class="day-label">${day.slice(5).replace('-', '/')}${kind === 'ok' ? '' : `<span class="day-state">${tr(kind)}</span>`}</span>
      </button>`
      )
      .join('')}
    </div>
    ${step(win.next, 'right', 'next')}
  </div>`;
}

function measure(label, value, asset, role, hint) {
  const number = fmtNumber(value);
  const compact = number.length > 7 || value == null;
  return `<div class="node ${role}">
    <div class="n-top"><span class="label" title="${esc(label)}">${esc(label)}</span>
    <span class="value ${compact ? 'text-value' : ''}" title="${esc(number)}">${esc(number)}</span></div>
    <span class="asset" title="${esc(hint || asset)}">${esc(asset)}</span>
  </div>`;
}

function result(value, report, sync) {
  const { kind, delta, ratio, reason } = value;
  const checksum = ['HashChecksumMismatch', 'ChecksumMismatch'].includes(reason);
  let text = '',
    note = '',
    unit = '';
  if (delta != null && !checksum) {
    text = (delta < 0 ? '−' : delta > 0 ? '+' : '') + fmtNumber(Math.abs(delta));
    unit = tr('rowUnit');
    note =
      kind === 'review'
        ? tr('preHealDiff')
        : ratio != null
          ? tr('rate', ratio.toLocaleString(state.lang, { style: 'percent', maximumFractionDigits: 2 }))
          : t('diff.' + reason);
  } else if (checksum) {
    text = t('diff.' + reason);
    note = kind === 'review' ? tr('preHealDiff') : tr('noRowCounts');
  } else if (kind === 'ok' || kind === 'verified') {
    text = tr('noDiff');
  } else if (kind === 'skipped') {
    text = tr('mainAction');
  } else if (kind === 'failed' || kind === 'syncFailed') {
    text = tr('mainAction');
    note = explainFailure((kind === 'failed' ? report : sync)?.errorMessage) || '';
  } else {
    text = kind === 'synced' ? t('sync.mode.' + sync.mode) : tr('noRecord');
  }
  const css = unit ? (text.length > 4 ? 'long' : '') : 'text-value';
  return `<button class="annotation" data-focus="summary-result" data-open-records="${value.sync ? 'runs' : 'inspections'}">
    <span class="state">${tr(kind)}</span>
    <span class="difference" title="${esc(text)}"><span class="num ${css}">${esc(text)}</span>
    ${unit ? `<span class="unit">${unit}</span>` : ''}</span>
    ${note ? `<span class="ratio" title="${esc(note)}">${esc(note)}</span>` : ''}
  </button>`;
}

function overviewGraph(row, report) {
  const win = partitionWindow(report, selectedDate);
  const v = graphValues(row, report, win?.selected);
  const first = needsFull(row) && !report && !row.latestSync;
  const title = first ? flow('firstShort') : v.sync ? tr('lastSync') : report?.isCold ? tr('cold') : tr('lastInspection');
  const time = v.sync ? row.latestSync.finishedAtUtc : report?.checkedAtUtc;
  const options = state.tables
    .map(
      (x) => `<option value="${esc(x.name)}" ${x.name === row.name ? 'selected' : ''}>${esc(x.name)}</option>`
    )
    .join('');
  const targets = downstream(row, state.wideTables);
  const wide = findNamed(state.wideTables, targets[0]);
  const lineLabel = targets.length ? tr('linkWide') : tr('viewDetails');
  const lineValue = targets.length > 1 ? tr('downstreamCount', targets.length) : targets[0] || row.name;
  const showWide = targets.length === 1 && wide;
  const targetLabel = row.targetName || 'DORIS';
  const target = v.sync
    ? targetLabel + ' · ' + tr('dstWrite')
    : v.kind === 'review'
      ? targetLabel + ' · ' + tr('preHeal')
      : targetLabel;
  const source =
    String(row.sourceName || row.sourceKind) + (v.sync ? ' · ' + tr('srcRead') : '');
  const srcName = [row.sourceSchema, row.sourceTable].filter(Boolean).join('.');
  const dstName = [row.targetName || state.overview?.dorisDatabase, row.targetTable].filter(Boolean).join('.');
  const issue = ['issue', 'failed', 'syncFailed'].includes(v.kind);
  return `<div class="map-area">
    <div class="head">
      <div class="focus-heading">
        <label class="table-select" title="${esc(row.name)}">
          <select id="focus-table" aria-label="${tr('pickTable')}">${options}</select>${icon('chevron-down', 15)}
        </label>
        ${win ? `<time class="mono small">${win.selected.day.replaceAll('-', '.')}</time>` : ''}
      </div>
      <span class="small">${title}　<time class="mono">${time ? esc(fmtTime(time)) : ''}</time></span>
    </div>
    <div class="plate" data-mode="${issue ? 'issue' : v.kind}" aria-live="polite">
      <svg class="wires" role="img" aria-label="${esc(tr('flow', srcName, dstName, tr(v.kind)))}"></svg>
      ${measure(source, v.source, srcName, 'source')}
      ${measure(target, v.target, row.targetTable, 'target', dstName)}
      ${first ? `<button class="annotation" data-open-records="runs"><span class="state">${esc(flow('firstShort'))}</span><span class="difference"><span class="num text-value">${esc(flow('startSetup'))}</span></span></button>` : result(v, report, row.latestSync)}
      <button class="n-link" data-focus="graph-target" ${showWide ? `data-wide="${esc(wide.name)}"` : targets.length > 1 ? 'data-outputs' : 'data-open-records="runs"'}>
        <span><span class="type">${lineLabel}</span><strong title="${esc(lineValue)}">${esc(lineValue)} ${icon('external', 14)}</strong></span>
      </button>
    </div>
    ${win ? timeline(win) : ''}
  </div>`;
}

function connectivity() {
  const cfg = state.config;
  const checks = state.connectivity;
  const status = state.overview?.daemon || {};
  const daemonKey = {
    Healthy: 'healthy',
    MissingHeartbeat: 'missing',
    DaemonCrashed: 'crashed',
    ProcessExited: 'exited',
    HeartbeatStale: 'stale',
    ConsecutiveFailures: 'failing',
    TaskStalled: 'stalled',
    ConfigurationRejected: 'rejected',
    RestartRequired: 'restart',
  }[status.status];
  const daemon = daemonKey === 'missing' ? flow('noHeart') : daemonKey ? t('web.daemon.' + daemonKey) : tr('untested');
  const connection = (name, kind, check, source = false) => {
    const missing = check?.message?.startsWith('missing_secret_env') && state.messages['web.database.title'];
    const detail = missing ? t('web.database.missing_secret_env') :
      check ? (check.ok ? `${check.elapsedMs} ms` : state.messages['web.workspace.'+check.message] || state.messages['web.database.'+check.message] || explainFailure(check.message)) : tr('unchecked');
    const className = !check ? 'idle' : check.ok ? 'ok' : 'fail';
    const tag = source || missing ? 'button' : 'div';
    const command = missing ? `data-db-name="${esc(name)}" data-db-role="${source ? 'source' : 'sink'}"`
      : source ? `data-source="${esc(name)}" title="${esc(tr('sourceHint', name))}"` : '';
    return `<${tag} class="connection ${className}" ${command}>
      <span>${icon('status-' + className, 15)} ${esc(name)} ${source ? icon('external', 13) : ''}</span>
      <span class="small">${esc(kind)} · ${esc(detail)}</span>
      ${missing ? `<span class="text-link">${esc(t('web.database.edit'))}${icon('arrow-right', 14)}</span>` : ''}</${tag}>`;
  };
  const db = cfg?.doris;
  const ov = state.overview;
  const expanded = state.showSources ?? !state.tables.length;
  const summary = ov
    ? [
        tr('rows', fmtNumber(ov.recentLoadedRows)),
        tr('failures', fmtNumber(ov.recentSyncFailures)),
        tr('healed', fmtNumber(ov.recentHealedPartitions)),
      ]
    : [];
  return `<div class="connectivity">
    <div class="head">
      <button class="text-link ${daemonKey && daemonKey !== 'healthy' && daemonKey !== 'missing' ? 'fail' : ''}" data-panel="logs" title="${esc(daemonKey === 'missing' ? flow('noHeartHelp') : status.detail)}">
        ${icon('activity')}${esc(daemon)}${status.pid ? `<span class="mono">PID ${esc(status.pid)}</span>` : ''}
      </button>
      <button class="summary-stats small" data-panel="logs" title="${tr('sample')}">
        ${summary.map((item, i) => `<span class="${i === 1 && ov.recentSyncFailures ? 'fail' : ''}">${esc(item)}</span>`).join('')}
      </button>
      <div class="inline">
        <button class="text-link" data-show-sources aria-expanded="${expanded}" aria-controls="sources" data-focus="sources">
          ${tr('connections')}${icon('chevron-down', 14)}
        </button>
        <button class="btn sm" id="btn-check-conn" data-connect ${state.checking ? 'disabled' : ''}>${icon('link', 16)}${tr(state.checking ? 'checking' : 'check')}</button>
      </div>
    </div>
    <div id="sources" ${expanded ? '' : 'hidden'}>
      ${checks ? `<span class="small">${esc(tr('lastCheck', fmtTime(checks.checkedAtUtc)))}</span>` : ''}
      <div class="sources">
      ${(cfg?.sources || [])
        .map((s) =>
          connection(
            s.name,
            s.kind,
            checks?.items.find((x) => x.role === 'Source' && same(x.name, s.name)),
            true
          )
        )
        .join('')}
      ${
        state.connections?.items ? state.connections.items.filter(c => c.role === 'sink')
          .map(c => connection(c.name, c.providerId, checks?.items.find(x => x.role === 'Sink' && same(x.name, c.name)))).join('') : db
          ? connection(
              db.database,
              `Doris · ${db.queryHost}:${db.queryPort} · ${db.compression}`,
              checks?.items.find((x) => x.role === 'Sink')
            )
          : ''
      }
      </div>
    </div>
  </div>`;
}

export function currentFocus() {
  return selectTable(state.tables, state.byTable, preference);
}

export function renderOverview() {
  const container = $('view-health');
  const row = currentFocus();
  if (row?.name !== lastTable) selectedDate = null;
  lastTable = row?.name;
  const report = row && state.byTable.get(row.name.toLowerCase());
  const guide = !row && v2() && canEdit() && !state.connections?.items.length;
  const html = guide ? '' : (row ? overviewGraph(row, report) : '') + connectivity();
  if (container.dataset.ready && html === previous) return;
  previous = html;
  sizer.disconnect();
  patch(container, html);
  container.dataset.ready = 'true';
  const plate = container.querySelector('.plate');
  if (plate) sizer.observe(plate);
}

let previous;
