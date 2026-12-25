import { $, esc, t, state, patch, flow, same, findNamed, fmtNumber, fmtTime } from './ui.js';
import { icon, lineage } from './visuals.js';
import { awaitingRefresh, batchSummary, materializedViewState, inspectionKind, needsFull, primarySync, setupStep, taskCovers } from './model.js';
import { renderDetailTab } from './detail-tabs.js';
import { actionReason, wideReason, canEdit, pluginText, v2, connections, localized } from './plugins.js';

const tr = (id, ...args) => t('web.ui.' + id, ...args);
const filters = { overview: '', pipelines: '', wides: '' };
const queries = { pipelines: '', wides: '' };
const srcName = (r) => [r.sourceSchema, r.sourceTable].filter(Boolean).join('.');
const kindLabel = (w) => tr(w.kind === 'AsyncMv' ? 'async' : 'script');
const link = (page, name, tab) => `#${page}/${encodeURIComponent(name)}/${tab}`;
const badge = (style, text) =>
  `<span class="badge ${style}">${icon('status-' + style, 15)}${esc(text)}</span>`;

export function filterBySource(name) {
  filters.pipelines = name;
  queries.pipelines = '';
}

function setupGuide() {
  const items = state.connections?.items ?? [];
  const step = setupStep(items);
  const ready = step === 'pipeline';
  const source = connections('source');
  const target = connections('sink');
  const stages = [
    ['source', source, 'sourceHint', 'addSource'],
    ['sink', target, 'sinkHint', 'addSink'],
    ['pipeline', [], 'pipelineHint', 'add'],
  ];
  const panels = stages.map(([role, rows, hint, action], index) => {
    const done = rows.length > 0;
    const current = role === step;
    const command = role === 'pipeline' ? 'id="btn-add-table" data-action="add"' : `data-setup-role="${role}"`;
    return `<li class="setup-stage" ${current ? 'aria-current="step"' : ''}>
      <div class="step-title"><span class="mono">0${index + 1}</span>
        <strong>${esc(flow(role))}</strong>${done ? icon('status-ok', 17) : ''}</div>
      <p>${esc(done ? (rows.length === 1 ? rows[0].name : flow('ready', rows.length)) : flow(hint))}</p>
      ${current ? `<button class="btn primary" ${command}>${icon('plus', 15)}${esc(action === 'add' ? tr('add') : flow(action))}</button>` :
        done ? `<button class="text-link" data-panel="config">${esc(flow('manage'))}${icon('arrow-right', 14)}</button>` : ''}
    </li>`;
  }).join('');
  return `<section class="setup"><h1>${esc(flow('setup'))}</h1>
    <p>${esc(flow(ready ? 'allReady' : 'setupHint'))}</p><ol>${panels}</ol></section>`;
}

const sourceLabel = row => state.catalog?.entries?.find(e => e.descriptor.id === row.sourceKind)?.descriptor;
const kindName = row => {
  const item = sourceLabel(row);
  return item ? localized(item) : row.sourceKind || row.sourceName;
};

const strategyName = row => ({
  UpdateTime: flow('timeMode'), OracleMlog: t('web.editor.byMlog'),
  orderedSequence: flow('sequenceMode'), full: flow('manualOnly'),
})[row.strategy] || row.strategy;

export function running(row, wide = false) {
  return state.tasks.some(x => x.status === 'Running' && taskCovers(x, row.name, wide));
}

function canInspect(row) {
  return Boolean(row.partitionColumn && !actionReason(row, 'inspect-readonly'));
}

function canUseWide() {
  return !v2() || connections('sink').some(c => c.providerId === 'lethewake.doris');
}

function inspectionBadge(row) {
  if (!canInspect(row)) return badge('idle', flow('unsupportedCheck'));
  const kind = inspectionKind(state.byTable.get(row.name.toLowerCase()));
  const style = {
    unknown: 'idle',
    skipped: 'idle',
    verified: 'ok',
    failed: 'fail',
    issue: 'fail',
    ok: 'ok',
    review: 'review',
  }[kind];
  return badge(style, tr(kind === 'issue' ? 'diff' : kind === 'unknown' ? 'noInspection' : kind));
}

// Every summary surface reads the same evidence-classified batchSummary. Pending review
// batches include unknown (never add unknown again), verified rows stay null when unknown,
// archived is the local ledger stage and pending operations are shown by their own name.
function summaryBadges(summary) {
  const parts = [];
  const pending = summary.pendingReviewCount ?? 0;
  const verified = summary.verifiedCount ?? 0;
  const archived = Number.isFinite(summary.archivedCount) ? summary.archivedCount : 0;
  if (pending) {
    const text =
      verified && summary.verifiedRows !== null && summary.verifiedRows !== undefined
        ? t('web.recovery.summary.pendingVerifiedRowsBadge', fmtNumber(pending), fmtNumber(verified), fmtNumber(summary.verifiedRows))
        : verified
          ? t('web.recovery.summary.pendingVerifiedBadge', fmtNumber(pending), fmtNumber(verified))
          : t('web.recovery.summary.pendingOnlyBadge', fmtNumber(pending));
    parts.push(badge('review', text));
  }
  if (summary.pendingOperationCount) {
    parts.push(badge('review', t('web.recovery.summary.operationsBadge', fmtNumber(summary.pendingOperationCount))));
  }
  if (!pending && !summary.pendingOperationCount && verified) {
    const text =
      summary.verifiedRows !== null && summary.verifiedRows !== undefined
        ? t('web.recovery.summary.verifiedRowsBadge', fmtNumber(verified), fmtNumber(summary.verifiedRows))
        : summary.verifiedRowsUnknownCount > 0
          ? t('web.recovery.summary.verifiedRowsBadgeAtLeast', fmtNumber(verified), fmtNumber(summary.verifiedRowsKnown))
          : t('web.recovery.summary.verifiedRowsBadgeUnknown', fmtNumber(verified));
    parts.push(badge('ok', text));
  }
  if (verified > archived) {
    parts.push(badge('idle', t('web.recovery.summary.archivedBadge', fmtNumber(verified - archived))));
  }
  return parts;
}

function syncBadge(row) {
  if (running(row)) return badge('running', tr('running'));
  if (row.planValid === false) return badge('fail', t('web.host.invalid'));
  const summary = batchSummary(row.openBatches, row.pending, row.recoverySummary);
  const parts = summaryBadges(summary);
  if (summary.pendingOperationCount) {
    if (row.pending?.some((op) => op.state === 'Manual')) parts.push(badge('fail', t('web.host.manual')));
    if (awaitingRefresh(row) && row.latestSync?.succeeded !== false) parts.push(badge('review', flow('refreshPending')));
  }
  if (parts.length) return parts.join(' ');
  if (row.initialization === 'RequireFull' && !row.watermark)
    return badge('idle', t('web.host.uninitialized'));
  const report = row.latestSync;
  return report
    ? badge(report.succeeded ? 'ok' : 'fail', t(report.succeeded ? 'web.status.ok' : 'web.status.fail'))
    : badge('idle', tr('noRecord'));
}

function wideBadge(row) {
  if (running(row, true)) return badge('running', tr('running'));
  const live = state.dorisStatus?.items?.find(x => same(x.name, row.name));
  const status = materializedViewState(live);
  if (status === 'stale') return badge('review', t('web.details.stale'));
  if (status === 'running') return badge('running', tr('running'));
  if (status === 'verified') return badge('ok', t('web.details.aligned'));
  if (status === 'failed') return badge('fail', t('web.status.fail'));
  if (state.dorisStatus && row.kind === 'AsyncMv') return badge('idle', tr('untested'));
  const run = row.latestRun;
  if (!run) return badge('idle', row.kind === 'AsyncMv' ? flow('deployment') : tr('noRecord'));
  if (!run.succeeded) return badge('fail', t('web.status.fail'));
  if (row.kind === 'SqlScript') return badge('ok', t('web.status.ok'));
  if (run.action === 'Completed') return badge('idle', state.route.page === 'wide' ? tr('untested') : t('web.details.last_refresh') + ' · ' + t('web.status.ok'));
  return run.action === 'Refresh' ? badge('idle', tr('submitted')) : badge('ok', tr('deployed'));
}

function searchField(page) {
  const label = tr(page === 'wides' ? 'searchWide' : 'search');
  return `<label class="search-wrap">${icon('search', 16)}
    <input type="search" class="search" id="table-search" placeholder="${label}" aria-label="${label}" value="${esc(queries[page])}"></label>`;
}

function sourceSelect(source) {
  return `<select class="filter-source" id="source-filter" aria-label="${tr('filter')}"><option value="">${tr('allSources')}</option>
    ${(state.config?.sources || []).map((s) => `<option value="${esc(s.name)}" ${same(source, s.name) ? 'selected' : ''}>${esc(s.name)}</option>`).join('')}</select>`;
}

function sourceButtons(filter) {
  const names = [...new Set(state.tables.map((r) => r.sourceKind))];
  if (names.length <= 1) return '';
  return `<div class="quick" role="group" aria-label="${tr('filter')}">${['', ...names]
    .map(
      (name) =>
        `<button class="tab" data-source-kind="${esc(name)}" data-focus="filter-${esc(name)}" aria-pressed="${name === filter}">${esc(name ? kindName({ sourceKind: name }) : tr('all'))}</button>`
    )
    .join('')}</div>`;
}

function menuItem(action, glyph, text, danger = false) {
  return `<button type="button" class="menu-item ${danger ? 'danger-text' : ''}" data-action="${action}">${icon(glyph, 16)}${esc(text)}</button>`;
}

function menu(id, label, content, glyph = 'chevron-down') {
  return `<details class="dropdown"><summary class="btn" id="${id}">${label}${icon(glyph, 15)}</summary>
    <div class="menu">${content}</div></details>`;
}

function batchMenu() {
  return menu(
    'batch-menu',
    tr('batch'),
    menuItem('batch-inc', 'sync', t('web.btn.batch_inc')) +
      menuItem('batch-inspect', 'inspect', t('web.btn.batch_inspect'))
  );
}

function listHeader(page, filtered) {
  const home = page === 'overview';
  const wide = page === 'wides';
  const loaded = filtered.reduce((sum, r) => sum + (r.latestSync?.rowsLoaded ?? 0), 0);
  const meta =
    home && filtered.some((row) => row.latestSync)
      ? tr('writeSummary', filtered.length, fmtNumber(loaded))
      : tr(wide ? 'wideCount' : 'pipelineCount', filtered.length);
  const add = state.overview?.workspace?.demo || (wide && !canUseWide()) ? '' : `<button type="button" class="btn ${home ? 'ghost sm' : 'primary'}" id="${wide ? 'btn-add-wide' : 'btn-add-table'}" data-action="add">${icon('plus', 16)}${tr(wide ? 'addWide' : 'add')}</button>`;
  const title = `<div class="cap"><h2>${tr(wide ? 'wide' : 'table')}</h2><span class="small" id="list-count">${meta}</span></div>`;
  if (home)
    return (
      title +
      `<div class="actions">${sourceButtons(filters.overview)}
    ${state.tables.length ? `<a class="text-link" href="#pipelines">${tr('showAll')}${icon('arrow-right', 15)}</a>` : add}</div>`
    );
  return (
    title +
    `<div class="actions">${searchField(page)}${wide ? '' : sourceSelect(filters.pipelines)}
    ${!wide && state.tables.length ? batchMenu() : ''}${add}</div>`
  );
}

function pipelineRow(row, home) {
  const latest = row.latestSync;
  const route = `${srcName(row)} → ${row.targetTable}`;
  const error = latest?.succeeded === false;
  const inspection = inspectionKind(state.byTable.get(row.name.toLowerCase()));
  const summary = batchSummary(row.openBatches, row.pending, row.recoverySummary);
  const status =
    home && !['issue', 'failed'].includes(inspection) && (error || needsFull(row) || summary.totalCount || summary.pendingOperationCount || !canInspect(row) ||
      inspection === 'unknown' || (running(row) && !['failed', 'issue', 'review'].includes(inspection)))
      ? syncBadge(row)
      : inspectionBadge(row);
  return `<a class="list-row pipe-row" data-focus="pipe-${esc(row.name)}" href="${link('table', row.name, 'runs')}">
    <span class="entity"><span>${esc(row.name)}</span><small class="mono" title="${esc(route)}">${esc(home ? srcName(row) : route)}</small></span>
    <span class="origin">${esc(kindName(row))}${home ? '' : `<small class="mono">${esc(row.sourceName)}</small>`}</span>
    <span class="numeric" data-unit="${latest ? tr('rowUnit') : ''}" title="${tr('loaded')}">${fmtNumber(latest?.rowsLoaded)}</span>
    <span class="mono last-time" title="${esc(fmtTime(latest?.finishedAtUtc))}">${esc(fmtTime(latest?.finishedAtUtc, home))}</span>
    ${home ? '' : `<span>${syncBadge(row)}</span>`}
    <span class="last-state">${status}</span>${icon('chevron-right', 15)}
  </a>`;
}

function wideRow(row) {
  return `<a class="list-row wide-row" data-focus="wide-${esc(row.name)}" href="${link('wide', row.name, row.kind === 'AsyncMv' && !row.latestRun ? 'sql' : 'preview')}">
    <span class="entity"><span>${esc(row.name)}</span><small class="mono">${esc(kindLabel(row))}</small></span>
    <span class="wide-desc">${esc(row.description || row.upstreamTables?.join(' + ') || tr('manual'))}</span>
    <span class="mono last-time">${esc(fmtTime(row.latestRun?.finishedAtUtc))}</span>
    <span class="last-state">${wideBadge(row)}</span>${icon('chevron-right', 15)}
  </a>`;
}

export function renderList({ force = false } = {}) {
  const page = state.route.page;
  const home = page === 'overview',
    wide = page === 'wides';
  const source = filters[page];
  const all = wide ? state.wideTables : state.tables;
  const query = (queries[page] || '').trim().toLowerCase();
  if (!wide && !all.length && v2() && canEdit()) {
    $('list-tools').hidden = true;
    $('list').dataset.section = 'setup';
    return patch($('list-body'), setupGuide());
  }
  $('list-tools').hidden = false;
  const items = all.filter(
    (r) =>
      (!source || same(source, home ? r.sourceKind : r.sourceName)) &&
      (!query ||
        [
          r.name,
          r.sourceName,
          r.sourceTable,
          r.sourceSchema,
          r.targetTable,
          r.description,
          ...(r.upstreamTables || []),
        ].some((x) => x?.toLowerCase().includes(query)))
  );
  const tools = $('list-tools');
  const key = JSON.stringify([
    page,
    state.lang,
    state.config?.sources?.map((s) => s.name),
    all.length, state.overview?.configVersion, state.catalog?.catalogVersion,
    home ? source : null,
  ]);
  if (force || home || tools.dataset.key !== key) {
    tools.dataset.key = key;
    patch(tools, listHeader(page, items), force && !home);
  } else $('list-count').textContent = tr(wide ? 'wideCount' : 'pipelineCount', items.length);
  $('list').dataset.section = page;
  if (!items.length) {
    const msg = all.length ? tr('noneFound') : wide ? (canUseWide() ? tr('noneWide') : flow('needDoris')) :
      v2() && !canEdit() ? pluginText('readonly') : flow('createFirst');
    patch(
      $('list-body'),
      `<div class="empty">${msg}${all.length ? `<button class="btn sm" data-action="clear">${tr('clear')}</button>` : wide && !canUseWide() ? `<button class="btn sm" data-panel="config">${esc(flow('manage'))}</button>` : ''}</div>`
    );
    return;
  }
  const labels = wide
    ? ['wide', 'desc', 'latest', 'latestRun']
    : ['tableName', 'source', 'loaded', 'latest', ...(home ? ['runStatus'] : ['tableStatus', 'inspect'])];
  patch(
    $('list-body'),
    `<div class="list-labels ${wide ? 'wide-row' : 'pipe-row'}">${labels.map((k) => `<span>${tr(k)}</span>`).join('')}</div>
    ${items.map((row) => (wide ? wideRow(row) : pipelineRow(row, home))).join('')}`
  );
}

export function setFilter(source, query) {
  const page = state.route.page;
  if (source !== null) filters[page] = source;
  if (query !== null) queries[page] = query;
  renderList({ force: query === '' && source === '' });
}

function tableActions(row) {
  const first = needsFull(row);
  const primary = primarySync(row);
  const isFull = primary === 'sync-full';
  const busy = running(row);
  const inspect = canInspect(row);
  const canHeal = inspect && !actionReason(row, 'inspect-heal');
  const items = [
    canHeal ? menuItem('inspect-heal', 'repair', flow('checkAndRepair'), true) : '',
    inspect && !actionReason(row, 'heal-partition') ? menuItem('heal-day', 'partition', tr('repair')) : '',
    row.downstreamMaterializedViews?.length && !actionReason(row, 'refresh-mv')
      ? menuItem('refresh-mv', 'refresh', t('web.btn.refresh_mv')) : '',
    menuItem('edit', 'edit', tr('edit')),
    menuItem('overview', 'activity', tr('focus')),
    !isFull && !actionReason(row, 'sync-full') ? menuItem('sync-full', 'database', t('web.btn.sync_full'), true) : '',
  ].join('');
  const syncLabel = first ? flow('newPipeline') : t(isFull ? 'web.btn.sync_full' : 'web.btn.sync_inc');
  return `<button class="btn primary" id="${isFull ? 'btn-detail-full' : 'btn-detail-inc'}" data-action="${primary}" ${busy ? 'disabled' : ''}>
    ${icon(busy ? 'status-running' : isFull ? 'database' : 'sync')}${esc(busy ? tr('running') : syncLabel)}</button>
    ${inspect ? `<button class="btn" id="btn-detail-inspect" data-action="inspect-readonly">${icon('inspect')}${esc(flow('readOnly'))}</button>` : ''}
    <button class="btn" id="btn-detail-preflight" data-action="preflight">${icon('eye')}${esc(tr('preflight'))}</button>
    ${menu('btn-detail-more', tr('more'), items)}`;
}

function wideActions(row) {
  const mv = row.kind === 'AsyncMv';
  const deployed =
    row.latestRun && (row.latestRun.succeeded || !['Deploy', 'Recreate'].includes(row.latestRun.action));
  const action = mv && !deployed ? 'wide-deploy' : 'wide-run';
  const label = !mv ? 'scriptRun' : deployed ? 'wideRun' : 'newWide';
  const items = [
    !mv || deployed ? menuItem('wide-deploy', 'database', tr('wideDeploy')) : '',
    mv && !deployed ? menuItem('wide-run', 'refresh', tr('wideRun')) + menuItem('doris-status', 'activity', tr('realStatus')) : '',
    mv ? menuItem('wide-recreate', 'repair', tr('recreate'), true) : '',
  ].join('');
  return `<button class="btn primary" id="btn-wide-primary" data-action="${action}">${icon('play')}${tr(label)}</button>
    ${mv && deployed ? `<button class="btn" data-action="doris-status">${icon('activity')}${tr('realStatus')}</button>` : ''}
    <button class="btn" id="btn-wide-edit" data-action="edit">${icon('edit')}${tr('editWide')}</button>
    ${items ? menu('btn-wide-more', tr('more'), items) : ''}`;
}

function graph(row) {
  const inputs = row.upstreamTables || [];
  if (!inputs.length) return `<p class="empty">${tr('manual')}</p>`;
  const issues = [];
  const upstream = inputs
    .map((name) => {
      const table = findNamed(state.tables, name);
      const status = inspectionKind(state.byTable.get(name.toLowerCase()));
      const issue = table?.latestSync?.succeeded === false || ['issue', 'failed'].includes(status);
      issues.push(issue);
      return `<button class="${issue ? 'issue' : ''}" ${table ? `data-table="${esc(table.name)}"` : 'disabled'}>
      <span>${esc(name)} ${table ? icon('external', 14) : ''}</span>
      ${!table ? tr('unknownUpstream') : table.latestSync?.succeeded === false || status === 'unknown' ? syncBadge(table) : inspectionBadge(table)}
      <span class="mono">${esc(table?.targetTable || '')}</span></button>`;
    })
    .join('');
  return `<section class="wide-scene" aria-label="${tr('upstream')}"><div style="grid-template-rows:repeat(${inputs.length},1fr)">${upstream}</div>
    ${lineage(inputs.length, issues)}<div class="related"><b>${esc(row.name)}</b>
    <span class="mono">${esc([row.targetName || state.overview?.dorisDatabase, row.name].filter(Boolean).join('.'))}</span>${wideBadge(row)}</div></section>`;
}

export async function renderDetails({ force = false } = {}) {
  const route = state.route;
  const wide = route.page === 'wide';
  const row = findNamed(wide ? state.wideTables : state.tables, route.name);
  const back = `<a class="back" href="#${wide ? 'wides' : 'pipelines'}">${icon('arrow-left', 16)}${tr(wide ? 'wide' : 'table')}</a>`;
  if (!row) {
    patch($('detail-header'), back + `<div class="empty">${tr('notFound')}</div>`);
    $('detail-tabs').replaceChildren();
    $('detail-body').replaceChildren();
    return;
  }
  route.name = row.name;
  const desc = wide
    ? row.description || kindLabel(row)
    : `${srcName(row)} → ${row.targetName || state.overview?.dorisDatabase || 'Doris'}.${row.targetTable}`;
  const showInspection = !wide && (canInspect(row) || state.byTable.has(row.name.toLowerCase()) || route.tab === 'inspections');
  const replicaTab = !wide && route.tab === 'replica';
  const health = (key, badge) => `<span class="health-pair"><span class="small">${tr(key)}</span>${badge}</span>`;
  const title = `${back}<div class="head detail-head">
    <div class="title-stack">
      <div class="cap"><h1>${esc(row.name)}</h1>${replicaTab ? '' : wide ? wideBadge(row) : health('sync', syncBadge(row)) + (showInspection ? health('inspect', inspectionBadge(row)) : '')}</div>
      <p class="small mono">${esc(replicaTab ? kindName(row) + ' · ' + srcName(row) : desc)}</p>
      ${wide || replicaTab ? '' : `<p class="small">${esc(kindName(row))} · ${esc(strategyName(row))}</p>`}
    </div><div class="actions">${replicaTab ? '' : wide ? wideActions(row) : tableActions(row)}</div>
  </div>${wide ? graph(row) : ''}`;
  patch($('detail-header'), title);
  {
    const busy = running(row, wide);
    for (const button of $('detail-header').querySelectorAll('[data-action]')) {
      const key = button.dataset.action;
      const reason = key === 'edit' ? ((!canEdit() || row.readOnly) ? pluginText('readonly') :
        wide ? wideReason(row, 'wide-deploy') : null) : key === 'preflight' ? null : wide ? wideReason(row, key) :
        key === 'overview' ? null : actionReason(row, key === 'heal-day' ? 'heal-partition' : key);
      // Preflight is read-only, so a running transfer must not hide it; other writes stay blocked while busy.
      const blocking = busy && key !== 'overview' && key !== 'doris-status' && key !== 'preflight' ? flow('busy') : reason;
      button.disabled = Boolean(blocking);
      button.title = blocking || '';
    }
  }
  $('detail-tabs').setAttribute('aria-label', tr('detailTabs'));
  const replica = !wide && state.messages['web.ui.replica'] &&
    ['oracle', 'lethewake.oracle'].includes(row.sourceKind?.toLowerCase()) &&
    (!row.targetProviderId || row.targetProviderId === 'lethewake.doris');
  const tabs = wide
    ? { preview: 'widePreview', runs: 'history', sql: 'sql' }
    : { runs: 'history', ...(showInspection ? { inspections: 'inspect' } : {}), mapping: 'mapping', recovery: 'recovery',
        ...(replica ? { replica: 'replica' } : {}), ...(state.messages['web.ui.audit'] ? { audit: 'audit' } : {}), schema: 'schema', preview: 'preview' };
  patch(
    $('detail-tabs'),
    Object.entries(tabs)
      .map(
        ([tab, key]) =>
          `<a class="tab" id="${wide ? 'wtab' : 'dtab'}-${tab}" href="${link(route.page, row.name, tab)}" ${route.tab === tab ? 'aria-current="page"' : ''}>${tr(key)}</a>`
      )
      .join('')
  );
  return renderDetailTab(route.page, row, route.tab, { force });
}
