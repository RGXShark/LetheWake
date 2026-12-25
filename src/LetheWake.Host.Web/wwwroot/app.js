import {
  $,
  api,
  closeDrawer,
  confirmAction,
  esc,
  findNamed,
  fmtTime,
  flow,
  taskSummary,
  installDialogs,
  loadLanguage,
  patch,
  same,
  setCloseLabels,
  setTheme,
  state,
  t,
  toast,
} from './ui.js';
import { icon } from './visuals.js';
import { openDatabases } from './database.js';
import { renderWorkspace, workspaceAction } from './workspace.js';
import { createTableLoader, downstream, eligibleForBatch, inspectionIndex, needsFull, primarySync, refreshRequested, routeFromHash, setupStep } from './model.js';
import { renderOverview, currentFocus, selectFocus } from './overview.js';
import { renderList, renderDetails, running, filterBySource, setFilter } from './views.js';
import { openTableEditor, openWideEditor } from './editors.js';
import { openTasks, openLogs, openConfig, refreshOperations, taskTitle } from './operations.js';
import { openConnection, v2, wideReason, canEdit, connections, pluginText, handlePluginButton } from './plugins.js';

const tr = (key, ...args) => t('web.ui.' + key, ...args);
const panels = { tasks: openTasks, logs: openLogs, config: openConfig };
const failedLoads = new Set();
const submitting = new Set();
const tracked = new Map();

function showRuns() {
  const bar = $('run-feedback');
  const items = [...tracked].filter(([, item]) => {
    const { page, name } = state.route;
    return !name || !item.name || (same(item.name, name) && item.wide === (page === 'wide'));
  });
  bar.hidden = !items.length;
  patch(bar, items.map(([id, { task, name, wide }]) => {
    const active = task.status === 'Running';
    const success = task.status === 'Succeeded';
    const cancelled = task.status === 'Cancelled';
    const asyncRequest = refreshRequested(task, state.wideTables);
    const label = active ? flow('started') : cancelled ? t('web.status.cancelled') :
      asyncRequest ? tr('submitted') : success ? t('web.ops.completed') : t('web.status.fail');
    const check = task.action.startsWith('inspect-') || task.action === 'heal-partition';
    const tab = check ? 'inspections' : 'runs';
    const href = '#' + (wide ? 'wide' : 'table') + '/' + encodeURIComponent(name) + '/' + tab;
    const link = !active && name && location.hash !== href
      ? '<a class="text-link" href="' + esc(href) + '">' + esc(flow(check ? 'viewChecks' : 'viewRuns')) + '</a>'
      : '<button class="text-link" data-panel="tasks">' + esc(flow('viewTask')) + '</button>';
    const status = active ? 'running' : cancelled || asyncRequest ? 'idle' : success ? 'ok' : 'fail';
    const message = taskSummary(task) || taskTitle(task);
    return `<div class="result-strip ${status}"><strong>${icon('status-' + status, 16)}${esc(label)}</strong>
      <span>${esc(name || task.target)}${message ? ' · ' + esc(message) : ''}</span>${link}
      <button class="tool" data-dismiss="${esc(id)}" aria-label="${esc(tr('close'))}">${icon('close', 15)}</button></div>`;
  }).join(''));
}

function watching() {
  return [...tracked.values()].some(item => item.task.status === 'Running');
}

function updateTrackedTasks() {
  for (const [id, item] of tracked) {
    const task = state.tasks.find(x => x.taskId === id);
    if (item.task.status !== 'Running') {
      if (!task && !failedLoads.has('tasks')) tracked.delete(id);
      continue;
    }
    if (task) item.task = task;
    else if (!failedLoads.has('tasks')) tracked.delete(id);
  }
}
let lastRefresh;
let inFlight;
let poll;
let configTime = 0;
let initialOverview = true;
const loadTables = createTableLoader(state, failedLoads,
  () => api('/api/tables', { signal: AbortSignal.timeout(20000) }));

function toolButton(id, action, symbol, label, body) {
  return `<button id="${id}" class="tool" data-panel="${action}" title="${label}" aria-label="${label}">${icon(symbol, 18)}${body}</button>`;
}

function paintShell() {
  const page = state.route.page;
  const pages = [
    ['overview', 'overview', 'pnav-health'],
    ['pipelines', 'table', 'pnav-pipelines', state.tables.length],
    ['wides', 'wide', 'pnav-wide', state.wideTables.length],
  ];
  patch(
    $('nav'),
    pages
      .map(
        ([path, label, id, count]) =>
          `<a id="${id}" href="#${path}" class="nav-item" ${page === path || page === label ? 'aria-current="page"' : ''}>
      ${tr(label)}${count == null ? '' : `<span class="nav-count">${count}</span>`}</a>`
      )
      .join('')
  );
  $('nav').setAttribute('aria-label', tr('main'));
  $('btn-go-home').setAttribute('aria-label', tr('brand'));
  const running = state.tasks.filter((task) => task.status === 'Running').length;
  const dark = document.documentElement.dataset.theme === 'dark';
  const dbLabel = t('web.database.title');
  const panelButtons = Object.keys(panels).map((key) =>
    toolButton(
      'btn-open-' + key,
      key,
      key === 'config' ? 'settings' : key,
      tr(key),
      `<span class="tool-name">${tr(key)}</span>` +
        (key === 'tasks' && running ? `<span class="count">${running}</span>` : '')
    )
  );
  patch(
    $('tools'),
    (state.messages['web.database.title'] && !state.overview?.workspace?.demo ? toolButton('btn-open-databases', 'databases', 'database', dbLabel,
      '<span class="tool-name">' + esc(dbLabel) + '</span>') : '') + panelButtons.join('') +
      `<button class="tool language" id="btn-lang" lang="${state.lang === 'zh-CN' ? 'en' : 'zh'}"
    aria-label="${tr('lang')}">${tr('langShort')}</button>` +
      toolButton('btn-theme', 'theme', dark ? 'sun' : 'moon', tr(dark ? 'light' : 'dark'), '')
  );
  showRuns();
  const ov = state.overview;
  patch(
    $('footer'),
    `<span id="top-project">${esc(ov?.projectName || 'LetheWake')}</span>
    <span>${tr('updated')} ${esc(fmtTime(lastRefresh, true))}</span>
    <a href="/visuals.html?lang=${state.lang}">${tr('library')} ${icon('external', 14)}</a>`
  );
  const status = $('availability');
  status.hidden = !failedLoads.size;
  if (!status.hidden) {
    patch(
      status,
      `<span class="inline">${icon('alert')}${tr('stale')} · ${[...failedLoads].map((trKey) => tr(trKey)).join(' / ')}</span>
      <button class="btn sm" data-action="retry">${tr('retry')}</button>`
    );
  }
}

function render(force = false) {
  const page = state.route.page;
  const detail = page === 'table' || page === 'wide';
  $('boot').hidden = true;
  $('view-health').hidden = page !== 'overview';
  $('list').hidden = detail;
  $('details').hidden = !detail;
  paintShell();
  if (renderWorkspace()) return;
  if (page === 'overview') renderOverview();
  if (detail) {
    renderDetails({ force }).catch(showError);
    if (page === 'wide') checkViewStatus();
  } else renderList({ force });
  refreshOperations();
}

async function getSection(key, field, url) {
  try {
    const result = await api(url, { signal: AbortSignal.timeout(20000) });
    if (result == null) throw new Error('empty_response');
    state[field] = result;
    failedLoads.delete(key);
    if (field === 'config') configTime = Date.now();
  } catch {
    // Keep the last valid section visible; the global stale notice names every missing section.
    failedLoads.add(key);
  }
}

let lastFullPoll = 0;

async function refreshTablesFromRecovery() {
  const applied = await loadTables();
  if (!applied) return;
  // Apply the newer evidence summary to the current route immediately, then let the normal
  // refresh bring the independent sections in sync. Older in-flight polls were invalidated.
  render(true);
  refresh(true).catch(showError);
}

async function fetchSections(force) {
  // Read the terminal task snapshot before its dependent history, never in the opposite order.
  const previous = state.tasks;
  await getSection('tasks', 'tasks', '/api/tasks');
  updateTrackedTasks();
  // While waiting, only poll the lightweight task list at the faster rate.
  const finished = previous.some(old => old.status === 'Running' &&
    !state.tasks.some(next => next.taskId === old.taskId && next.status === 'Running'));
  if (!force && watching() && !finished && Date.now() - lastFullPoll < 4500) return 'tasks';
  lastFullPoll = Date.now();
  const reads = [
    loadTables(),
    getSection('wide', 'wideTables', '/api/wide-tables'),
  ];
  if (!state.overview || !initialOverview) {
    reads.push(getSection('overview', 'overview', '/api/overview'));
  }
  initialOverview = false;
  if (force || Date.now() - configTime > 60000 || failedLoads.has('config')) {
    reads.push(getSection('config', 'config', '/api/config/sanitized'));
  }
  if (state.route.page === 'table') {
    const name = state.route.name;
    reads.push(getSection('inspect', 'tableInspections', '/api/history/inspect?limit=100&table=' + encodeURIComponent(name))
      .then(() => {
        if (failedLoads.has('inspect')) return;
        state.inspections = [...state.tableInspections, ...state.inspections.filter(x => !same(x.tableName, name))];
        state.inspectedTable = name;
      }));
  } else if (force || state.route.page !== 'wide') {
    state.inspectedTable = null;
    reads.push(getSection('inspect', 'inspections', '/api/history/inspect?limit=200'));
  }
  await Promise.all(reads);
  // Old servers have no catalog marker. They keep using the original editor and routes.
  const version = state.overview?.configVersion;
  if (state.overview?.catalogVersion) {
    const stale = version !== state.catalog?.configVersion ||
      state.overview.catalogVersion !== state.catalog?.catalogVersion;
    if (state.config?.configVersion !== version) await getSection('config', 'config', '/api/config/sanitized');
    if (force || stale || failedLoads.has('config') || (v2() && state.connections?.configVersion !== version)) {
      await getSection('config', 'catalog', '/api/plugins');
      if (v2()) await getSection('config', 'connections', '/api/v2/connections');
    }
    if (state.drawerKind === 'config' || force) {
      try { state.openWork = await api('/api/recovery/open', { signal: AbortSignal.timeout(10000) }); }
      catch { state.openWork = { available: false }; }
    }
  }
  state.byTable = inspectionIndex(state.inspections);
  if (!failedLoads.size) lastRefresh = new Date().toISOString();
}

// Serialize polling with manual refreshes to keep old responses from overwriting newer state.
async function refresh(force = false) {
  clearTimeout(poll);
  if (inFlight) {
    await inFlight;
    if (!force) return;
    return refresh(true);
  }
  inFlight = fetchSections(force);
  try {
    if (await inFlight === 'tasks') {
      paintShell();
      refreshOperations();
    } else render(force);
  } finally {
    inFlight = null;
    if (!document.hidden || watching()) poll = setTimeout(() => refresh().catch(showError),
      watching() && !failedLoads.size ? 850 : 5000);
  }
}

function showError(error) {
  toast(error.message, 'error');
}

function navigate(page, name, tab) {
  const route = name ? `${page}/${encodeURIComponent(name)}/${tab}` : page;
  if (location.hash === '#' + route) render(true);
  else location.hash = route;
}

function onRoute() {
  const previous = state.route;
  state.route = routeFromHash(location.hash);
  // A preflight carry is valid for exactly the table it was captured for, never across views.
  if (state.w3Carry && (state.route.page !== 'table' || !same(state.route.name, state.w3Carry.context?.tableName)))
    state.w3Carry = null;
  if (previous.name !== state.route.name || previous.page !== state.route.page) {
    window.scrollTo({ top: 0 });
    resetViewStatus();
  }
  render(true);
  if (state.route.page !== 'wide') refresh(state.route.page === 'table' && !same(state.route.name, state.inspectedTable)).catch(showError);
}

async function checkConnections() {
  if (state.checking) return;
  state.checking = true;
  state.showSources = true;
  renderOverview();
  try {
    const checks = await api('/api/check', { method: 'POST' });
    state.connectivity = checks;
    const failed = checks.items.filter((x) => !x.ok).length;
    toast(
      failed ? tr('checkResult', checks.items.length - failed, failed) : tr('allConnected'),
      failed ? 'error' : 'ok'
    );
  } finally {
    state.checking = false;
    renderOverview();
  }
}

async function run(action, tableName, partitionDay = null) {
  const wide = action.startsWith('wide-');
  const row = findNamed(wide ? state.wideTables : state.tables, tableName);
  if (row && running(row, wide)) return toast(flow('busy'), 'info');
  const key = JSON.stringify([wide, tableName, action]);
  if (submitting.has(key)) return;
  submitting.add(key);
  try {
    const task = await api('/api/tasks/run', {
      method: 'POST',
      body: JSON.stringify({ action, tableName, partitionDay, language: state.lang }),
    });
    for (const [id, item] of tracked) {
      if (item.task.status !== 'Running' && item.wide === wide && item.name === tableName) tracked.delete(id);
    }
    tracked.set(task.taskId, { task, wide, name: tableName });
    if (wide) resetViewStatus();
    state.tasks = [task, ...state.tasks.filter(x => x.taskId !== task.taskId)];
    render();
    if (tableName && state.route.page === 'table' && same(state.route.name, tableName)) {
      const tab = action.startsWith('inspect-') || action === 'heal-partition' ? 'inspections' : 'runs';
      if (state.route.tab !== tab) navigate('table', tableName, tab);
    }
    await refresh(true);
  } finally {
    submitting.delete(key);
  }
}

const sourceName = row => [row.sourceName, row.sourceSchema, row.sourceTable].filter(Boolean).join('.');
const destination = row => [row.targetName || state.overview?.dorisDatabase, row.targetTable].filter(Boolean).join('.');

function actionable(name, day) {
  const latest = state.inspections.find(x => same(x.tableName, name) && x.succeeded && !x.skipped &&
    x.fromDay <= day && day <= x.toDay);
  return latest?.mismatches?.some(d => d.partitionDay === day) && !latest.healedPartitions?.includes(day);
}

async function healDay(name, day) {
  const row = findNamed(state.tables, name);
  if (!row) return;
  const now = new Date();
  const today = new Date(now.getTime() - now.getTimezoneOffset() * 60000).toISOString().slice(0, 10);
  const targets = downstream(row, state.wideTables);
  const database = row.targetName || state.overview?.dorisDatabase || state.config?.doris?.database;
  if (!database) return toast(tr('stale'), 'error');
  const message =
    (day ? flow('repairScope', sourceName(row), day, destination(row)) : tr('repairNote', destination(row))) +
    (targets.length ? `\n${tr('linked')} · ${targets.join(', ')}` : '');
  const selected = await confirmAction({
    title: tr('repair'),
    message,
    day: day ? null : today,
    danger: true,
    confirmText: tr('repairConfirm'),
  });
  if (!selected) return;
  if (day && !actionable(name, day)) return toast(flow('noRepeat'), 'info');
  await run('heal-partition', name, day || selected);
}

let statusRequest;
let statusVersion;

function resetViewStatus() {
  statusRequest?.abort();
  statusRequest = null;
  statusVersion = null;
  state.dorisStatus = null;
}

// Check a deployed view once on entry and after a new run. Routine local polling must
// not trigger repeated remote queries or label an earlier success as current alignment.
function checkViewStatus() {
  const row = findNamed(state.wideTables, state.route.name);
  if (!row?.latestRun || row.kind !== 'AsyncMv' || running(row, true) || wideReason(row, 'doris-status')) return;
  const version = JSON.stringify([row.name, row.latestRun.finishedAtUtc, state.overview?.configVersion]);
  if (statusVersion === version) return;
  resetViewStatus();
  statusVersion = version;
  queryDoris(row, false).catch(showError);
}

async function queryDoris(row, explicit = true) {
  statusRequest?.abort();
  const controller = new AbortController();
  statusRequest = controller;
  try {
    const result = await api('/api/wide-tables/doris-status', {
      signal: AbortSignal.any([controller.signal, AbortSignal.timeout(15000)]),
    });
    if (controller.signal.aborted || state.route.page !== 'wide' || !same(state.route.name, row.name)) return;
    state.dorisStatus = result;
    if (explicit) {
      navigate('wide', row.name, 'runs');
      toast(tr('statusCount', result.items.length), 'ok');
    } else renderDetails().catch(showError);
  } catch (error) {
    if (controller.signal.aborted) return;
    state.dorisStatus = { items: [] };
    renderDetails().catch(showError);
    if (explicit) throw error;
  }
}

function showOutputs(row) {
  const outputs = downstream(row, state.wideTables);
  const list = $('view-health').querySelector('.output-links');
  if (list) {
    list.remove();
    return;
  }
  const items = outputs.map((name) => {
    const target = findNamed(state.wideTables, name);
    return target
      ? `<a class="text-link" href="#wide/${encodeURIComponent(target.name)}/preview">${esc(name)}${icon('external', 14)}</a>`
      : `<span>${esc(name)}</span>`;
  });
  $('view-health')
    .querySelector('.plate')
    .insertAdjacentHTML('afterend', `<div class="output-links inline">${items.join('')}</div>`);
}

const preflightRunActions = new Set(['sync-full', 'sync-inc', 'inspect-readonly', 'inspect-heal']);

function sameProject(context) {
  const project = state.overview?.projectName || state.config?.projectName || '';
  return !context?.projectName || !project || same(project, context.projectName);
}

function preflightStillCurrent(context, tableName) {
  return sameProject(context) && state.route.page === 'table' && same(state.route.name, tableName);
}

function preflightJumpTarget(name) {
  return state.route.page === 'table' && same(state.route.name, name) ? state.route.tab : null;
}

// The W3 preflight drawer is optional. Its callback keeps the frozen preflight context
// (project, table, pipeline, config/catalog versions) so a jump never silently applies
// it to another project or table, and never discards a draft already open in the tab.
async function openPreflight(row) {
  const module = await import('./preflight.js').catch(() => null);
  if (!module || typeof module.openPreflightDrawer !== 'function')
    return toast(tr('preflightUnavailable'), 'info');
  const tableName = row.name;
  const jump = (target, context) => {
    if (!preflightStillCurrent(context, tableName)) return;
    closeDrawer();
    if (target === 'connection') {
      // Keep the already mounted detail tab underneath: only the drawer is replaced.
      if (v2()) openConfig();
      else openDatabases();
      return;
    }
    if (target === 'table-editor') {
      const table = findNamed(state.tables, tableName);
      if (table) openTableEditor(table);
      return;
    }
    if (target === 'mapping' || target === 'recovery') {
      // Never remount a live feature tab (that would discard its draft). A jump from
      // another tab carries the frozen context into the newly mounted panel only.
      if (preflightJumpTarget(tableName) === target) return;
      state.w3Carry = { context, createdAt: Date.now() };
      navigate('table', tableName, target);
      return;
    }
    if (target === 'create-target') {
      state.w3Carry = null;
      toast(tr('preflightCreateHint'), 'info');
      navigate('table', tableName, 'schema');
    }
  };
  return module.openPreflightDrawer({
    tableName,
    operation: primarySync(row),
    configVersion: state.overview?.configVersion,
    catalogVersion: state.catalog?.catalogVersion,
    onJump: (event) => jump(event?.target, event?.context),
    onCreateTarget: (event) => jump('create-target', event?.context),
    onRunConfirmed: (event) => {
      const target = event?.target;
      const context = event?.context;
      if (!preflightStillCurrent(context, tableName)) return;
      closeDrawer();
      if (!preflightRunActions.has(target)) return toast(tr('preflightNoDirectRun'), 'info');
      // Reuse the ordinary action path, including its confirmations, guards and disabled states.
      return action(target).catch(showError);
    },
  });
}

async function action(id) {
  const { name, page } = state.route;
  const wide = page === 'wide';
  const row = findNamed(wide ? state.wideTables : state.tables, name);
  if (id === 'retry') return refresh(true);
  if (id === 'clear') return setFilter('', '');
  if (v2() && (id === 'add' || id === 'edit')) {
    if (!canEdit() || row?.readOnly) return toast(pluginText('readonly'), 'error');
    if (wide || page === 'wides') {
      if (!connections('sink').some(c => c.providerId === 'lethewake.doris')) return toast(pluginText('noDoris'), 'error');
    } else if (!connections('source').length || !connections('sink').length) {
      return openConnection(null, setupStep(state.connections.items));
    }
  }
  if (id === 'add') return page === 'wides' ? openWideEditor() : openTableEditor();
  if (id === 'batch-inc' || id === 'batch-inspect') {
    const inc = id === 'batch-inc';
    const blocked = state.tables.filter(row => !eligibleForBatch(row, inc ? 'sync-inc' : 'inspect-readonly', running(row)));
    if (blocked.length) return toast(flow('blocked') + ' ' + blocked.map(row => row.name).join(', '), 'info');
    if (
      await confirmAction({
        title: t(inc ? 'web.btn.batch_inc' : 'web.btn.batch_inspect'),
        message: tr('allCount', state.tables.length),
      })
    ) {
      return run(inc ? 'sync-inc' : 'inspect-readonly', null);
    }
    return;
  }
  if (!row) return;
  if (id === 'preflight') return openPreflight(row);
  if (id === 'edit') return wide ? openWideEditor(row) : openTableEditor(row);
  if (id === 'overview') {
    selectFocus(name);
    return navigate('overview');
  }
  if (id === 'heal-day') return healDay(name);
  if (id === 'doris-status') return queryDoris(row);
  if (id === 'sync-inc' && needsFull(row)) return toast(flow('firstHint'), 'info');
  const check = state.config?.inspection;
  const scope = [name, check?.hotWindowDays && flow('hot', check.hotWindowDays), check?.coldStartDay && flow('cold')].filter(Boolean).join(' · ');
  const prompts = {
    'sync-full': [flow(needsFull(row) ? 'beforeFull' : 'fullTitle'), flow('fullCopy', sourceName(row), destination(row))],
    'inspect-heal': [flow('checkAndRepair'), flow('repairAll', scope, destination(row))],
    'wide-recreate': [tr('recreate'), tr('recreateNote', name)],
  };
  if (row.kind === 'SqlScript' && ['wide-deploy', 'wide-run'].includes(id))
    prompts[id] = [tr('scriptRun'), tr('runNote', name)];
  if (prompts[id] && !(await confirmAction({ title: prompts[id][0], message: prompts[id][1], danger: true })))
    return;
  return run(id, name);
}

function closeMenus(except) {
  document.querySelectorAll('details.dropdown[open]').forEach((x) => {
    if (!x.contains(except)) x.open = false;
  });
}

// On narrow screens actions wrap, so the menu cannot assume the trigger sits at the right edge.
function alignMenu(event) {
  const dropdown = event.target;
  if (!dropdown.matches('details.dropdown[open]')) return;
  const menu = dropdown.querySelector('.menu');
  menu.style.translate = '';
  const bounds = menu.getBoundingClientRect();
  const shift = Math.max(
    10 - bounds.left,
    Math.min(0, document.documentElement.clientWidth - 10 - bounds.right)
  );
  if (shift) menu.style.translate = shift + 'px';
}

async function onClick(event) {
  const el = event.target.closest('button');
  closeMenus(event.target);
  if (!el || el.disabled) return;
  const d = el.dataset;
  if (d.workspace) return workspaceAction(d.workspace);
  if (d.panel === 'databases' || d.dbName) return openDatabases(d.dbName, d.dbRole === 'sink');
  if (d.setupRole) return openConnection(null, d.setupRole);
  if (d.dismiss) {
    tracked.delete(d.dismiss);
    return showRuns();
  }
  if ('addConnection' in d || 'editConnection' in d || 'testConnection' in d) return handlePluginButton(el);
  if (d.action) {
    closeMenus(null);
    return action(d.action);
  }
  if (el.id === 'btn-lang') {
    const lang = state.lang === 'zh-CN' ? 'en-US' : 'zh-CN';
    await loadLanguage(lang);
    localStorage.setItem('lethewake_lang', state.lang);
    setCloseLabels();
    return render(true);
  }
  if (d.panel === 'theme') {
    setTheme(document.documentElement.dataset.theme === 'dark' ? 'light' : 'dark');
    return paintShell();
  }
  if (d.panel) return panels[d.panel]();
  if ('showSources' in d) {
    state.showSources = el.getAttribute('aria-expanded') !== 'true';
    return renderOverview();
  }
  if ('connect' in d) return checkConnections();
  if ('source' in d) {
    filterBySource(d.source);
    return navigate('pipelines');
  }
  if ('sourceKind' in d) return setFilter(d.sourceKind, null);
  if (d.table) return navigate('table', d.table, 'runs');
  if (d.wide) {
    const view = findNamed(state.wideTables, d.wide);
    return navigate('wide', d.wide, view?.kind === 'AsyncMv' && !view.latestRun ? 'sql' : 'preview');
  }
  if ('outputs' in d) return showOutputs(currentFocus());
  if (d.openRecords) return navigate('table', currentFocus().name, d.openRecords);
  if (d.day) {
    selectFocus(currentFocus().name, d.day);
    renderOverview();
  }
}

async function saved({ detail: { kind, oldName, name, deleted } }) {
  const detail = state.route.page === kind && same(oldName, state.route.name);
  await refresh(true);
  if (!oldName && !deleted && kind === 'wide') return navigate('wide', name, 'sql');
  if (!detail) return;
  if (deleted) navigate(kind === 'wide' ? 'wides' : 'pipelines');
  else navigate(kind, name, state.route.tab);
}

async function boot() {
  state.reload = refresh;
  setTheme(localStorage.getItem('lethewake_theme'));
  await getSection('overview', 'overview', '/api/overview');
  await loadLanguage(
    localStorage.getItem('lethewake_lang') || state.overview?.defaultLanguage || navigator.language
  );
  state.route = routeFromHash(location.hash);
  installDialogs();
  setCloseLabels();
  await refresh(true);
  document.addEventListener('click', (event) => onClick(event).catch(showError));
  document.addEventListener('toggle', alignMenu, true);
  document.addEventListener('input', (event) => {
    if (event.target.id === 'table-search') setFilter(null, event.target.value);
  });
  document.addEventListener('change', (event) => {
    if (event.target.id === 'source-filter') setFilter(event.target.value, null);
    if (event.target.id === 'focus-table') {
      selectFocus(event.target.value);
      renderOverview();
    }
  });
  document.addEventListener('keydown', (event) => {
    if (event.key === 'Escape') closeMenus(null);
  });
  document.addEventListener('visibilitychange', () => {
    if (document.hidden && !watching()) clearTimeout(poll);
    else refresh().catch(showError);
  });
  window.addEventListener('hashchange', onRoute);
  window.addEventListener('refresh-request', (event) => {
    // recovery.js tags its post-recheck/execute events. Refresh /api/tables immediately with
    // a new sequence so a late poll snapshot cannot overwrite the new evidence counts.
    if (event.detail?.source === 'recovery') refreshTablesFromRecovery().catch(showError);
    else refresh(true).catch(showError);
  });
  // W3-05's mapping panel asks for preflight by event so app.js remains the single owner
  // of the drawer callbacks (onJump / onCreateTarget / onRunConfirmed).
  window.addEventListener('open-w3-preflight', (event) => {
    const table = findNamed(state.tables, event.detail?.tableName);
    if (!table || state.route.page !== 'table' || !same(state.route.name, table.name)) return;
    openPreflight(table).catch(showError);
  });
  window.addEventListener('create-pipeline', event => openTableEditor(null, event.detail));
  window.addEventListener('pipeline-created', ({ detail: { name } }) => {
    refresh(true).then(() => {
      selectFocus(name);
      navigate('table', name, 'runs');
    }).catch(showError);
  });
  window.addEventListener('config-saved', (event) => saved(event).catch(showError));
  window.addEventListener('heal-day', (event) =>
    healDay(event.detail.name, event.detail.day).catch(showError)
  );
}

boot().catch((error) => {
  const el = $('boot');
  el.hidden = false;
  el.innerHTML = `<button class="btn">${icon('refresh')}${esc(error.message)}</button>`;
  el.querySelector('button').onclick = () => location.reload();
});
