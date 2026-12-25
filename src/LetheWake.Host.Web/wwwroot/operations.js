import { $, t, flow, esc, api, toast, openDrawer, closeDrawer, state, fmtTime, fmtDuration, taskSummary } from './ui.js';
import { refreshRequested } from './model.js';
import { icon } from './visuals.js';
import { pluginConfig, pluginText, v2 } from './plugins.js';

const requestRefresh = () => window.dispatchEvent(new Event('refresh-request'));
const cancelling = new Set();
const lastRender = new WeakMap();
const logFilter = { source: 'main', level: 'all', search: '' };
let drawerLanguage;
let refreshLogs;

const taskLabels = {
  compare: 'web.audit.compare',
  'replica-rebuild': 'web.replica.rebuild',
  'replica-refresh': 'web.replica.refresh',
  'replica-publish': 'web.replica.publish',
  'replica-rollback': 'web.replica.rollback',
  'sync-inc': 'web.btn.sync_inc',
  'sync-full': 'web.btn.sync_full',
  'inspect-readonly': 'web.btn.inspect_readonly',
  'inspect-heal': 'web.btn.inspect_heal',
  'heal-partition': 'web.btn.heal_day',
  'refresh-mv': 'web.btn.refresh_mv',
  'wide-run': 'web.ops.wideRun',
  'wide-deploy': 'web.ops.wideDeploy',
  'wide-recreate': 'web.ops.wideRecreate',
};

const daemonLabels = {
  Healthy: 'web.daemon.healthy',
  MissingHeartbeat: 'web.daemon.missing',
  DaemonCrashed: 'web.daemon.crashed',
  ProcessExited: 'web.daemon.exited',
  HeartbeatStale: 'web.daemon.stale',
  ConsecutiveFailures: 'web.daemon.failing',
  TaskStalled: 'web.daemon.stalled',
  ConfigurationRejected: 'web.daemon.rejected',
  RestartRequired: 'web.daemon.restart',
};

function daemonLabel(status) {
  return daemonLabels[status] ? t(daemonLabels[status]) : status || t('web.ops.unknown');
}

export const taskTitle = task => taskLabels[task.action] ? t(taskLabels[task.action]) : task.action;

// W3-07 owns the diagnostics drawer. Importing it lazily keeps the task drawer working
// against hosts that only ship the earlier console assets.
async function openW3Diagnostics(options = {}) {
  const module = await import('./diagnostics.js').catch(() => null);
  if (!module || typeof module.openDiagnosticsDrawer !== 'function') {
    toast(t('web.ui.diagnosticsUnavailable'), 'info');
    return null;
  }
  return module.openDiagnosticsDrawer({
    projectName: state.overview?.projectName || state.config?.projectName || '',
    ...options,
  });
}

function taskMarkup(task) {
  const running = task.status === 'Running';
  const pending = running && cancelling.has(task.taskId);
  const statuses = {
    Running: ['activity', 'warn', pending ? 'web.ops.cancelling' : 'web.status.running'],
    Succeeded: refreshRequested(task, state.wideTables) ? ['clock', '', 'web.ui.submitted'] : ['check', 'ok', 'web.ops.completed'],
    Failed: ['alert', 'fail', 'web.status.fail'],
    Cancelled: ['stop', '', 'web.status.cancelled'],
  };
  const [glyph, tone, key] = statuses[task.status] || ['clock', '', 'web.ops.unknown'];
  const name = taskTitle(task);
  const summary = taskSummary(task);
  return `
    <article class="ops-task" data-task-id="${esc(task.taskId)}">
      <div class="ops-bar">
        <div class="ops-action">${icon(glyph, 16)}<strong>${esc(name)}</strong></div>
        <span class="badge ${tone}">${esc(t(key))}</span>
      </div>
      <div class="ops-target">${esc(task.target)}</div>
      ${task.catalogVersion && v2() ? `<details class="technical" data-task-tech="${esc(task.taskId)}"><summary>${esc(flow('technical'))}</summary><code>${esc(task.configVersion)} · ${esc(task.catalogVersion)}</code></details>` : ''}
      <div class="ops-bar">
        <div class="ops-time">
          <time datetime="${esc(task.startedAtUtc)}">${esc(fmtTime(task.startedAtUtc))}</time>
          <span data-elapsed>${esc(fmtDuration(task.startedAtUtc, task.finishedAtUtc))}</span>
        </div>
        ${
          running
            ? `<button class="btn sm ghost" data-cancel-task="${esc(task.taskId)}" ${pending ? 'disabled' : ''}>
          ${icon('stop', 14)}${esc(t('web.btn.cancel_task'))}</button>`
            : ''
        }
        ${task.runId
          ? `<button class="btn sm ghost" data-w3-diagnostics="${esc(task.runId)}"
              title="${esc(t('web.ui.diagnostics'))}">${icon('activity', 14)}${esc(t('web.ui.diagnostics'))}</button>`
          : ''}
      </div>
      ${summary ? `<div class="ops-result ${task.errorMessage ? 'ops-error' : ''}">${esc(summary)}</div>` : ''}
    </article>`;
}

function updateTasks() {
  const list = $('ops-tasks');
  if (!list) return;
  const tasks = state.tasks || [];
  const running = tasks.filter((tk) => tk.status === 'Running');
  for (const id of cancelling) {
    if (!running.some((tk) => tk.taskId === id)) cancelling.delete(id);
  }
  $('drawer-sub').textContent = t('web.ops.taskCount', tasks.length, running.length);

  // Keep active controls and text selection intact when only elapsed time changed.
  const signature = JSON.stringify([tasks, [...cancelling]]);
  if (lastRender.get(list) === signature) {
    list.querySelectorAll('[data-elapsed]').forEach((node, index) => {
      if (tasks[index].status === 'Running') node.textContent = fmtDuration(tasks[index].startedAtUtc, null);
    });
    return;
  }
  const opened = new Set([...list.querySelectorAll('[data-task-tech][open]')].map(el => el.dataset.taskTech));
  const focusId = document.activeElement?.dataset.cancelTask;
  lastRender.set(list, signature);
  list.innerHTML = tasks.length
    ? tasks.map(taskMarkup).join('')
    : `<div class="empty">${esc(t('web.tasks.empty'))}</div>`;
  for (const detail of list.querySelectorAll('[data-task-tech]')) detail.open = opened.has(detail.dataset.taskTech);
  if (focusId) {
    [...list.querySelectorAll('[data-cancel-task]')]
      .find((btn) => btn.dataset.cancelTask === focusId)
      ?.focus({ preventScroll: true });
  }
}

export function openTasks() {
  drawerLanguage = state.lang;
  openDrawer({
    title: t('web.tasks.title'),
    kind: 'tasks',
    body: `<div id="ops-task-panel">
      <div class="ops-bar ops-task-toolbar">
        <button type="button" class="btn sm ghost" data-w3-diagnostics=""
          title="${esc(t('web.ui.diagnostics'))}">${icon('activity', 15)}${esc(t('web.ui.diagnostics'))}</button>
      </div>
      <div id="ops-tasks"></div>
    </div>`,
  });
  updateTasks();
  const onTaskClick = async (event) => {
    const diagnosticsButton = event.target.closest('[data-w3-diagnostics]');
    if (diagnosticsButton && !diagnosticsButton.disabled) {
      diagnosticsButton.disabled = true;
      const runId = diagnosticsButton.dataset.w3Diagnostics || null;
      closeDrawer();
      try {
        await openW3Diagnostics({ runId, tableName: runId ? null : undefined });
      } catch (error) {
        toast(error.message, 'error');
      } finally {
        diagnosticsButton.disabled = false;
      }
      return;
    }
    const button = event.target.closest('[data-cancel-task]');
    if (!button || button.disabled) return;
    const id = button.dataset.cancelTask;
    cancelling.add(id);
    updateTasks();
    try {
      await api(`/api/tasks/${encodeURIComponent(id)}/cancel`, { method: 'POST' });
      // Acknowledgement only indicates that cancellation was requested.
      toast(t('web.ops.cancelRequested'), 'info');
    } catch (error) {
      cancelling.delete(id);
      updateTasks();
      toast(error.message, 'error');
    } finally {
      requestRefresh();
    }
  };
  // The wrapper is recreated with each drawer, unlike #drawer-body which is shared. This keeps
  // one handler per open task drawer even after repeated opens.
  $('ops-task-panel').addEventListener('click', onTaskClick);
}

function daemonMarkup(d) {
  const healthy = d.status === 'Healthy';
  const cls = healthy ? '' : d.status === 'MissingHeartbeat' ? 'ops-muted' : 'ops-error';
  return `<div class="ops-action ${cls}">${icon(healthy ? 'activity' : 'alert', 17)}
    <strong>${esc(daemonLabel(d.status))}</strong></div>
    ${
      d.activeTable
        ? `<div class="ops-result">${esc(d.activeTable)} · ${esc(d.activeStage)} · ${esc(t('web.ui.rows', d.progressRows))}</div>
      <div class="ops-beat">${esc(t('web.host.lastProgress', fmtTime(d.lastProgressUtc)))}</div>`
        : ''
    }
    ${d.lastBeatUtc ? `<div class="ops-beat">${esc(t('web.ops.heartbeat', fmtTime(d.lastBeatUtc)))}</div>` : ''}
    ${d.lastError && !healthy ? `<div class="ops-result ops-error">${esc(d.lastError)}</div>` : ''}`;
}

function logTabs(attr, options) {
  return options
    .map(([value, key]) => `<button type="button" data-${attr}="${value}">${esc(t(key))}</button>`)
    .join('');
}

function logLines(lines) {
  if (!lines.length) {
    const filtered = logFilter.search.trim() || logFilter.level !== 'all';
    return `<div class="empty">${esc(t(filtered ? 'web.ops.noMatches' : 'web.empty.logs'))}</div>`;
  }
  return lines
    .map((line) => {
      const level = /\[ERROR\]|Exception/i.test(line)
        ? 'ops-error'
        : /\[WARN\]/i.test(line)
          ? 'ops-warning'
          : '';
      return `<div class="ops-log-line ${level}">${esc(line)}</div>`;
    })
    .join('');
}

export function openLogs() {
  drawerLanguage = state.lang;
  const body = `
    <section class="ops-watch">
      <div id="ops-watch-state"></div>
      <div class="ops-buttons">
        <button class="btn sm" id="btn-wd-check">${icon('activity', 15)}${esc(t('web.ops.check'))}</button>
        <button class="btn sm ghost" id="btn-wd-alert">${icon('bell', 15)}${esc(t('web.btn.test_alert'))}</button>
      </div>
    </section>
    <section id="ops-logs">
      <div class="ops-bar">
        <div class="ops-tabs" role="group" aria-label="${esc(t('web.ops.logSource'))}">
          ${logTabs('lsrc', [
            ['main', 'web.ops.main'],
            ['watchdog', 'web.ops.watchdog'],
            ['web', 'web.ops.web'],
          ])}
        </div>
        <div class="ops-tabs" role="group" aria-label="${esc(t('web.ops.logLevel'))}">
          ${logTabs('llvl', [
            ['all', 'web.ops.all'],
            ['error', 'web.ops.errors'],
          ])}
        </div>
      </div>
      <div class="ops-searchbar">
        <label class="ops-query">${icon('search', 16)}
          <input type="search" id="drawer-log-search" autocomplete="off" aria-label="${esc(t('web.ops.search'))}"
            value="${esc(logFilter.search)}" placeholder="${esc(t('web.ops.search'))}" />
        </label>
        <button class="btn sm ghost" id="ops-log-refresh" aria-label="${esc(t('web.btn.refresh'))}">${icon('refresh', 16)}</button>
      </div>
      <div id="ops-log-error" class="ops-result ops-error" role="alert" hidden></div>
      <div id="drawer-log-viewer" class="ops-viewer" tabindex="0" role="region" aria-label="${esc(t('web.ops.lines'))}"></div>
      <div class="ops-bar ops-log-bottom">
        <span id="ops-log-count" aria-live="polite"></span>
        <button class="btn sm ghost" id="ops-log-latest" hidden>${icon('chevron-down', 15)}${esc(t('web.ops.latest'))}</button>
      </div>
    </section>`;
  openDrawer({ title: t('web.nav.logs'), body, kind: 'logs' });

  // Scope each request to this particular drawer, even if another logs drawer opens before it returns.
  const logs = $('ops-logs');
  const viewer = $('drawer-log-viewer');
  const count = $('ops-log-count');
  const latest = $('ops-log-latest');
  const failure = $('ops-log-error');
  const search = $('drawer-log-search');
  const isActive = () => logs.isConnected && state.drawerKind === 'logs';
  let request;
  let timer;
  let lastOutput;
  let paused = false;
  let composing = false;

  function showWatchdog(d) {
    const watch = $('ops-watch-state');
    const html = daemonMarkup(d || {});
    if (lastRender.get(watch) !== html) {
      watch.innerHTML = html;
      lastRender.set(watch, html);
    }
  }

  function setPaused(value) {
    paused = value;
    latest.hidden = !value;
  }

  async function load(reset = false) {
    if (!isActive()) return;
    clearTimeout(timer);
    timer = null;
    request?.abort();
    const controller = new AbortController();
    request = controller;
    const current = () => isActive() && !controller.signal.aborted;
    if (reset) {
      setPaused(false);
      lastOutput = null;
      failure.hidden = true;
      viewer.replaceChildren();
      count.textContent = t('web.ops.loading');
      $('drawer-sub').textContent = '';
    }
    viewer.setAttribute('aria-busy', 'true');
    try {
      const query = new URLSearchParams({ ...logFilter, lines: '250' });
      const result = await api(`/api/logs?${query}`, { signal: controller.signal });
      if (!current()) return;
      failure.hidden = true;
      if (paused) return;
      $('drawer-sub').textContent = `${result.source}.log`;
      const lines = result.lines || [];
      const output = logLines(lines);
      if (lastOutput !== output) {
        viewer.innerHTML = output;
        viewer.scrollTop = viewer.scrollHeight;
        lastOutput = output;
      }
      count.textContent = t('web.ops.logCount', lines.length);
    } catch (error) {
      if (!current()) return;
      failure.textContent = t('web.ops.logError', error.message);
      failure.hidden = false;
      if (reset) count.textContent = '';
    } finally {
      if (request === controller) {
        request = null;
        viewer.setAttribute('aria-busy', 'false');
      }
    }
  }

  function selectTabs() {
    logs
      .querySelectorAll('[data-lsrc]')
      .forEach((b) => b.setAttribute('aria-pressed', b.dataset.lsrc === logFilter.source));
    logs
      .querySelectorAll('[data-llvl]')
      .forEach((b) => b.setAttribute('aria-pressed', b.dataset.llvl === logFilter.level));
  }

  function follow() {
    setPaused(false);
    viewer.scrollTop = viewer.scrollHeight;
    load();
  }

  logs.addEventListener('click', (event) => {
    const button = event.target.closest('[data-lsrc], [data-llvl]');
    if (!button) return;
    if (button.dataset.lsrc) logFilter.source = button.dataset.lsrc;
    if (button.dataset.llvl) logFilter.level = button.dataset.llvl;
    selectTabs();
    load(true);
  });
  function searchLogs() {
    logFilter.search = search.value;
    clearTimeout(timer);
    timer = null;
    request?.abort();
    if (!composing) timer = setTimeout(() => load(true), 220);
  }
  search.oninput = searchLogs;
  search.addEventListener('compositionstart', () => {
    composing = true;
  });
  search.addEventListener('compositionend', () => {
    composing = false;
    searchLogs();
  });
  // Do not overwrite text the operator is reading when the tail rolls over.
  viewer.onscroll = () => {
    const atEnd = viewer.scrollHeight - viewer.clientHeight - viewer.scrollTop < 4;
    if (atEnd && paused) follow();
    else if (!atEnd) setPaused(true);
  };
  latest.onclick = follow;
  $('ops-log-refresh').onclick = follow;
  $('btn-wd-check').onclick = async (event) => {
    const button = event.currentTarget;
    button.disabled = true;
    try {
      const r = await api('/api/watchdog/check', { method: 'POST' });
      if (isActive()) showWatchdog({ ...r.heartbeat, status: r.status });
      toast(daemonLabel(r.status), r.status === 'Healthy' ? 'ok' : 'error');
      requestRefresh();
    } catch (error) {
      toast(error.message, 'error');
    } finally {
      button.disabled = false;
    }
  };
  $('btn-wd-alert').onclick = async (event) => {
    const button = event.currentTarget;
    button.disabled = true;
    try {
      const r = await api('/api/alerts/test', { method: 'POST' });
      toast(t('web.ops.alertSent', r.channel), 'ok');
    } catch (error) {
      toast(error.message, 'error');
    } finally {
      button.disabled = false;
    }
  };
  selectTabs();
  refreshLogs = () => {
    if (!isActive()) return;
    showWatchdog(state.overview?.daemon);
    if (!paused && !request && !timer && !composing) load();
  };
  showWatchdog(state.overview?.daemon);
  load(true);
}

function modeLabel(mode) {
  if (mode?.startsWith('ENV:LETHEWAKE_LOCAL_')) return t('web.database.local');
  if (mode === 'Inline (masked)') return t('web.ops.masked');
  if (mode === 'Empty' || mode === 'Not configured' || !mode) return t('web.ops.notSet');
  return mode;
}

function configSection(glyph, label, entries) {
  const rows = entries
    .map(
      ([key, value]) => `
    <div><dt>${esc(key)}</dt><dd>${esc(value ?? '—')}</dd></div>`
    )
    .join('');
  return `<section class="ops-section"><h3 class="ops-action">${icon(glyph, 17)}${esc(label)}</h3><dl>${rows}</dl></section>`;
}

// Only render the explicit fields supplied by the sanitized config endpoint.
function configBody(c) {
  if (!c) return `<div class="empty">${esc(t('web.ops.unavailable'))}</div>`;
  const d = c.doris || {};
  const w = c.watchdog || {};
  const daemon = state.overview?.daemon;
  const versions = configSection('settings', t('web.host.config'), [
    [t('web.host.saved'), state.overview?.configVersion ?? c.configVersion],
    ...(state.overview?.unmappedLegacy?.length
      ? [[t('web.host.unmappedLegacy'), state.overview.unmappedLegacy.join(', ')]]
      : []),
    [t('web.host.active'), daemon?.configVersion],
    ...(state.catalog ? [[pluginText('catalog'), state.catalog.catalogVersion],
      [pluginText('activeCatalog'), daemon?.catalogVersion],
      ...(state.overview?.pluginRestartRequired ? [[pluginText('providers'), pluginText('restart')]] : []),
      ...(daemon?.catalogVersion && daemon.catalogVersion !== state.catalog.catalogVersion
        ? [[pluginText('providers'), pluginText('drift')]] : [])] : []),
    ...(daemon?.restartRequired ? [[t('web.host.requested'), daemon.requestedConfigVersion]] : []),
    [t('web.host.daemon'), daemonLabel(daemon?.status)],
  ]);
  const limits = c.limits
    ? configSection('activity', t('web.host.limits'), [
        [t('web.host.tables'), c.limits.maxConcurrentTables],
        [t('web.host.readers'), c.limits.maxReadersPerSource],
        [t('web.host.writers'), c.limits.maxWriters],
        [t('web.host.memory'), c.limits.bufferBudgetMiB],
      ])
    : '';
  const enabled = (value) => (value == null ? '—' : t(value ? 'web.ops.enabled' : 'web.ops.disabled'));
  const seconds = (value) => (value == null ? '—' : t('web.ops.seconds', value));
  const sources = (c.sources || [])
    .map((s) =>
      configSection('database', `${s.name} · ${s.kind}`, [
        [t('web.ops.auth'), modeLabel(s.authMode)],
        [t('web.ops.connection'), s.connectionSummary?.startsWith('$LETHEWAKE_LOCAL_') ? s.kind : s.connectionSummary],
        [t('web.ops.queryTimeout'), seconds(s.commandTimeoutSeconds)],
      ])
    )
    .join('');
  const doris = configSection('database', t('web.ops.doris'), [
    [t('web.ops.database'), d.database],
    [t('web.ops.fe'), d.feHttpEndpoints],
    ...(d.beHttpEndpoints ? [[t('web.ops.be'), d.beHttpEndpoints]] : []),
    [t('web.ops.direct'), enabled(d.directToBe)],
    [t('web.ops.query'), [d.queryHost, d.queryPort].filter(Boolean).join(':') || '—'],
    [t('web.ops.compression'), d.compression],
    [t('web.ops.timeout'), seconds(d.httpTimeoutSeconds)],
    [t('web.ops.password'), modeLabel(d.passwordMode)],
  ]);
  const inspection = configSection('activity', t('web.ops.inspection'), [
    [
      t('web.ops.window'),
      c.inspection?.hotWindowDays == null ? '—' : t('web.ops.days', c.inspection.hotWindowDays),
    ],
    [t('web.ops.autoHeal'), enabled(c.inspection?.autoHealOnMismatch)],
    [t('web.ops.refreshMv'), enabled(c.inspection?.refreshMvAfterHeal)],
  ]);
  const alerts = configSection('bell', t('web.ops.alerts'), [
    [t('web.ops.channel'), c.alerts?.channel === 'None' ? t('web.ops.disabled') : c.alerts?.channel],
    [t('web.ops.webhook'), modeLabel(c.alerts?.webhookMode)],
    [t('web.ops.stale'), seconds(w.staleThresholdSeconds)],
    [t('web.host.pump'), seconds(w.heartbeatIntervalSeconds)],
    [t('web.host.timeout'), seconds(w.progressTimeoutSeconds)],
    [t('web.ops.repeat'), seconds(w.repeatAlertIntervalSeconds)],
    [t('web.ops.recovery'), enabled(w.notifyOnRecovery)],
  ]);
  const databases = state.messages['web.database.title'] && !state.overview?.workspace?.demo
    ? `<button class="btn" data-panel="databases">${icon('database')}${esc(t('web.database.title'))}</button>` : '';
  return databases + versions + pluginConfig() + (v2() ? '' : sources + doris) + limits + inspection + alerts;
}

export function openConfig() {
  drawerLanguage = state.lang;
  const content = configBody(state.config);
  openDrawer({
    title: t('web.nav.config'),
    sub: state.config?.configFilePath || '',
    body: `<div id="ops-config">${content}</div>`,
    kind: 'config',
  });
  lastRender.set($('ops-config'), content);
}

export function refreshOperations() {
  const kind = state.drawerKind;
  if (drawerLanguage !== state.lang) {
    if (kind === 'tasks') openTasks();
    if (kind === 'logs') openLogs();
    if (kind === 'config') openConfig();
    return;
  }
  if (kind === 'tasks') updateTasks();
  if (kind === 'logs') refreshLogs?.();
  if (kind === 'config') {
    const body = $('ops-config');
    const content = configBody(state.config);
    if (body && lastRender.get(body) !== content) {
      body.innerHTML = content;
      lastRender.set(body, content);
    }
    $('drawer-sub').textContent = state.config?.configFilePath || '';
  }
}
