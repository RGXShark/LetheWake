import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { explainFailure, state, taskSummary } from '../src/LetheWake.Host.Web/wwwroot/ui.js';
import {
  actionReason, canEdit, wideReason, headersFor, isVisible, optionMarkup, optionValue, strategies,
} from '../src/LetheWake.Host.Web/wwwroot/plugins.js';
import {
  awaitingRefresh,
  batchSummary,
  createTableLoader,
  coveredByNewer,
  downstream,
  materializedViewState,
  refreshRequested,
  eligibleForBatch,
  needsFull,
  primarySync,
  setupStep,
  taskCovers,
  graphValues,
  inspectionIndex,
  inspectionKind,
  partitionWindow,
  routeFromHash,
  selectTable,
} from '../src/LetheWake.Host.Web/wwwroot/model.js';

const table = { name: 'orders', latestSync: { succeeded: true, rowsRead: 9000, rowsLoaded: 9000 } };
test('A legacy API needs no catalog. V2 editing requires matching saved config and loaded catalog', () => {
  const { overview, catalog, connections } = state;
  try {
    state.overview = { configVersion: 'a' };
    assert.equal(canEdit(), true);
    assert.equal(actionReason({}, 'preview'), null);
    state.overview = { formatVersion: 2, configVersion: 'a', catalogVersion: 'c' };
    state.catalog = { canEdit: true };
    state.connections = { configVersion: 'b', catalogVersion: 'c', canEdit: true };
    assert.equal(canEdit(), false);
    state.connections = { configVersion: 'a', catalogVersion: 'b', canEdit: true };
    assert.equal(canEdit(), false);
    state.connections = { configVersion: 'a', catalogVersion: 'c', canEdit: true };
    assert.equal(canEdit(), true);
    assert.deepEqual(headersFor(state.connections), { 'If-Match': '"a"', 'X-Catalog-Version': 'c' });
    assert.equal(actionReason({ actions: [{ action: 'preview', allowed: true }] }, 'preview'), null);
    assert.equal(actionReason({ actions: [] }, 'sync-inc'), 'plugin_capability_unsupported');
  } finally { Object.assign(state, { overview, catalog, connections }); }
});

test('Metadata controls escape provider text, never evaluate dependency expressions or arbitrary tags', () => {
  const malicious = '<img src=x onerror="test()">';
  const html = optionMarkup({ labelZh: malicious, type: 'enum', choices: [malicious] }, malicious);
  assert.ok(!html.includes('<img'));
  assert.match(html, /&lt;img/);
  const condition = { dependsOn: 'type', equalsValue: 'Decimal' };
  assert.equal(isVisible(condition, { type: 'decimal' }), true);
  assert.equal(isVisible(condition, { type: 'String' }), false);
  assert.equal(isVisible({ dependsOn: 'throw new Error()', equalsValue: 'ok' }, {}), false);
});

test('Plugin option types preserve explicit clears and reject inline secrets, invalid enums and range errors', () => {
  assert.equal(optionValue({ type: 'string' }, ''), null);
  assert.equal(optionValue({ type: 'bool' }, false), false);
  assert.equal(optionValue({ type: 'env' }, 'SAMPLE_ENV'), 'SAMPLE_ENV');
  assert.throws(() => optionValue({ type: 'env' }, 'pwd=example'));
  assert.throws(() => optionValue({ type: 'int', minimum: 1, maximum: 10 }, '15'));
  assert.throws(() => optionValue({ type: 'enum', choices: ['x'] }, 'other'));
  assert.throws(() => optionValue({ type: 'json' }, '{"nested": {}}'));
  assert.deepEqual(optionValue({ type: 'json' }, '{"1":"已核实"}'), { 1: '已核实' });
  assert.deepEqual(strategies({ capabilities: ['describe', 'full', 'orderedSequence'] }), ['orderedSequence', 'full']);
  assert.deepEqual(strategies({ capabilities: ['UpdateTime', 'OracleMlog'] }), ['UpdateTime', 'OracleMlog']);
  assert.deepEqual(strategies({ capabilities: ['strategy.changes', 'describe', 'full'] }), ['strategy.changes', 'full']);
});

test('Operator hints preserve the batch label and raw diagnostics', () => {
  state.messages['error.load_pending'] = '写入尚未确认。';
  try {
    assert.equal(explainFailure('load_pending: lw_3'), '写入尚未确认。 load_pending: lw_3');
    assert.equal(explainFailure('connection closed'), 'connection closed');
    assert.equal(explainFailure(null), null);
  } finally {
    delete state.messages['error.load_pending'];
  }
});

const report = {
  tableName: 'ORDERS',
  fromDay: '2026-12-06',
  toDay: '2026-12-12',
  succeeded: true,
  mismatches: [
    { partitionDay: '2026-12-10', sourceRowCount: 9849, targetRowCount: 9848, reason: 'RowCountMismatch' },
    { partitionDay: '2026-12-11', sourceRowCount: 12840, targetRowCount: 12793, reason: 'RowCountMismatch' },
  ],
  healedPartitions: ['2026-12-10'],
};

test('Focus the outstanding day, not the first repair or the first table', () => {
  const byTable = inspectionIndex([report, { ...report, succeeded: false }]);
  const rows = [{ name: 'quiet' }, table];
  assert.equal(selectTable(rows, byTable), table);
  assert.equal(selectTable(rows, byTable, 'quiet'), rows[0]);
  assert.equal(inspectionKind(byTable.get('orders')), 'issue');
  const win = partitionWindow(report);
  assert.equal(win.selected.day, '2026-12-11');
  const values = graphValues(table, report, win.selected);
  assert.equal(values.delta, -47);
  assert.equal((values.ratio * 100).toFixed(2), '0.37');
});

test('A repair has a pre-repair snapshot, not verified counts', () => {
  const win = partitionWindow(report, '2026-12-10');
  assert.equal(win.selected.kind, 'review');
  assert.equal(graphValues(table, report, win.selected).delta, -1);
  assert.equal(
    inspectionKind({ ...report, healedPartitions: report.mismatches.map((x) => x.partitionDay) }),
    'review'
  );
});

test('Skipped dimensions and verified repairs cannot masquerade as a current mismatch', () => {
  const skip = { ...report, skipped: true, mismatches: [], healedPartitions: [] };
  assert.equal(inspectionKind(skip), 'skipped');
  assert.equal(partitionWindow(skip), null);
  assert.deepEqual(graphValues(table, skip), { kind: 'skipped' });
  const done = {
    ...report,
    healedPartitions: ['2026-12-10', '2026-12-11'],
    verifiedPartitions: ['2026-12-10', '2026-12-11'],
  };
  assert.equal(inspectionKind(done), 'verified');
  const selected = partitionWindow(done).selected;
  assert.equal(selected.kind, 'verified');
  assert.deepEqual(graphValues(table, done, selected), { kind: 'verified' });
  const partial = { ...done, verifiedPartitions: ['2026-12-10'] };
  assert.equal(inspectionKind(partial), 'review');
  assert.equal(partitionWindow(partial).selected.day, '2026-12-11');
});

test('Hot and cold inspections have independent current states', () => {
  const hot = { ...report, healedPartitions: [], mismatches: [] };
  const cold = { ...hot, isCold: true, fromDay: '2026-11-01', toDay: '2026-11-03' };
  const hotFail = { ...hot, succeeded: false };
  const coldFail = { ...cold, succeeded: false };
  assert.equal(inspectionIndex([cold, hotFail]).get('orders'), hotFail);
  assert.equal(inspectionIndex([hot, coldFail]).get('orders'), coldFail);
  assert.equal(inspectionIndex([hot, cold, hotFail, coldFail]).get('orders'), hot);
  assert.equal(inspectionIndex([cold, report]).get('orders'), report);
});

test('A match does not inherit sync counts, and a failed inspection is never a match', () => {
  const match = partitionWindow(report, '2026-12-12').selected;
  assert.deepEqual(graphValues(table, report, match), { kind: 'ok' });
  const failed = { ...report, succeeded: false, mismatches: [] };
  assert.equal(partitionWindow(failed), null);
  assert.equal(inspectionKind(failed), 'failed');
  assert.equal(graphValues(table, failed).kind, 'failed');
  assert.equal(graphValues(table).sync, true);
  assert.equal(graphValues({}).kind, 'unknown');
});

test('Changed values with equal row counts and zero source counts are not matches', () => {
  const diff = { sourceRowCount: 11, targetRowCount: 11, reason: 'HashChecksumMismatch' };
  const checksum = graphValues(table, report, { kind: 'issue', diff });
  assert.equal(checksum.reason, 'HashChecksumMismatch');
  assert.equal(checksum.kind, 'issue');
  const extra = graphValues(table, report, { kind: 'issue', diff: { ...diff, sourceRowCount: 0 } });
  assert.equal(extra.delta, 11);
  assert.equal(extra.ratio, null);
});

test('Window navigation covers ranges longer than seven days, including leap day', () => {
  const period = {
    ...report,
    fromDay: '2024-02-21',
    toDay: '2024-03-12',
    mismatches: [],
    healedPartitions: [],
  };
  let w = partitionWindow(period, period.fromDay);
  const dates = new Set();
  for (let i = 0; i < 4; ++i) {
    w.days.forEach((d) => dates.add(d.day));
    if (!w.next) break;
    w = partitionWindow(period, w.next);
  }
  assert.equal(dates.size, 21);
  assert.ok(dates.has('2024-02-29'));
  assert.equal(w.next, null);
  assert.ok(w.previous);
  assert.equal(partitionWindow(period, '2026-12-12').selected.day, period.toDay);
});

test('The same view declared both ways has one link and preserves its configured spelling', () => {
  const row = { ...table, downstreamMaterializedViews: ['ORDER_VIEW', 'other'] };
  const views = [{ name: 'order_view', upstreamTables: ['Orders'] }];
  assert.deepEqual(downstream(row, views), ['order_view', 'other']);
});

test('Deep links retain names and only accept tabs available on the current page', () => {
  const name = '工单#A / B';
  assert.deepEqual(routeFromHash('#table/' + encodeURIComponent(name) + '/inspections'), {
    page: 'table',
    name,
    tab: 'inspections',
  });
  assert.equal(routeFromHash('#wide/order_view/schema').tab, 'preview');
  assert.deepEqual(routeFromHash('#table/' + encodeURIComponent(name) + '/replica'), {
    page: 'table', name, tab: 'replica',
  });
  assert.equal(routeFromHash('#wide/order_view/replica').tab, 'preview');
  assert.equal(routeFromHash('#table/%ZZ/runs').page, 'overview');
});

test('Setup skips roles that have already been configured, and ignores read-only connections', () => {
  const source = { role: 'source' };
  const target = { role: 'sink' };
  assert.equal(setupStep([]), 'source');
  assert.equal(setupStep([source, { ...target, readOnly: true }]), 'sink');
  assert.equal(setupStep([target]), 'source');
  assert.equal(setupStep([target, source]), 'pipeline');
});

test('Initial full is the primary action until a durable checkpoint exists', () => {
  const row = { initialization: 'RequireFull', strategy: 'orderedSequence' };
  assert.equal(needsFull(row), true);
  assert.equal(primarySync(row), 'sync-full');
  assert.equal(primarySync({ ...row, latestSync: { succeeded: false } }), 'sync-full');
  assert.equal(primarySync({ ...row, watermark: { lastSequence: 0 } }), 'sync-inc');
  assert.equal(primarySync({ ...row, initialization: 'ExplicitStart' }), 'sync-inc');
  assert.equal(primarySync({ ...row, strategy: 'full', watermark: {} }), 'sync-full');
});

test('Task targets distinguish batches, single-day repairs and same-name wide tables', () => {
  assert.ok(taskCovers({ action: 'sync-full', target: 'Orders' }, 'orders'));
  assert.ok(taskCovers({ action: 'inspect-readonly', target: 'ALL (17)' }, 'orders'));
  assert.ok(!taskCovers({ action: 'sync-inc', target: 'ALL (2)' }, 'orders', true));
  assert.ok(taskCovers({ action: 'heal-partition', target: 'orders [2026-12-13]' }, 'orders'));
  assert.ok(!taskCovers({ action: 'heal-partition', target: 'orders [2026-12-13]' }, 'order'));
  assert.ok(!taskCovers({ action: 'wide-run', target: 'orders' }, 'orders'));
  assert.ok(taskCovers({ action: 'wide-run', target: 'orders' }, 'orders', true));
});

test('Batch preflight detects unsupported, uninitialized and already-running pipelines', () => {
  const inc = 'sync-inc', check = 'inspect-readonly';
  const row = { initialization: 'RequireFull', partitionColumn: 'dt', actions: [{ action: inc, allowed: true }] };
  assert.equal(eligibleForBatch(row, inc, false), false);
  assert.equal(eligibleForBatch({ ...row, watermark: {} }, inc, false), true);
  assert.equal(eligibleForBatch({ ...row, watermark: {} }, inc, true), false);
  assert.equal(eligibleForBatch(row, check, false), false);
  assert.equal(eligibleForBatch({ ...row, actions: [{ action: check, allowed: true }] }, check, false), true);
});

test('Task errors preserve names and detail while explaining each failure in the active locale', () => {
  const previous = state.messages;
  try {
    state.messages = { 'error.initialization_required': 'Run full first.', 'error.target_busy': 'Busy.' };
    assert.equal(explainFailure('a: initialization_required | b: target_busy: table'),
      'Run full first. a: initialization_required | Busy. b: target_busy: table');
    assert.equal(explainFailure('a: unknown_code'), 'a: unknown_code');
  } finally {
    state.messages = previous;
  }
});

test('Only a later successful inspection covering this day supersedes a mismatch', () => {
  const check = { succeeded: true, fromDay: '2026-12-12', toDay: '2026-12-14' };
  assert.ok(coveredByNewer([check], check.fromDay));
  assert.ok(coveredByNewer([check], check.toDay));
  assert.ok(!coveredByNewer([check], '2026-12-11'));
  assert.ok(!coveredByNewer([{ ...check, succeeded: false }, { ...check, skipped: true }], check.fromDay));
});

test('An earlier successful refresh cannot override a live stale view', () => {
  assert.equal(materializedViewState(null), 'unknown');
  assert.equal(materializedViewState({ lastRefreshState: 'SUCCESS', syncWithBaseTable: false }), 'stale');
  assert.equal(materializedViewState({ lastRefreshState: 'FAILED', syncWithBaseTable: false }), 'failed');
  assert.equal(materializedViewState({ lastRefreshState: 'running', syncWithBaseTable: false }), 'running');
  assert.equal(materializedViewState({ lastRefreshState: 'FINISHED', syncWithBaseTable: true }), 'verified');
  assert.equal(materializedViewState({ lastRefreshState: 'SUCCESS' }), 'unknown');
});

test('Manual scripts and open batches are not labelled as ordinary pending view refreshes', () => {
  const row = { pending: [{ kind: 'Refresh', state: 'Submitted' }] };
  assert.ok(awaitingRefresh(row));
  assert.ok(!awaitingRefresh({ ...row, openBatches: [{}] }));
  assert.ok(!awaitingRefresh({ pending: [...row.pending, { kind: 'Script', state: 'Manual' }] }));
  assert.ok(!awaitingRefresh({ pending: [] }));
  const task = { action: 'wide-run', status: 'Succeeded', target: 'report' };
  assert.ok(refreshRequested(task, [{ kind: 'AsyncMv', name: 'REPORT' }]));
  assert.ok(!refreshRequested(task, [{ kind: 'SqlScript', name: 'report' }]));
  assert.ok(!refreshRequested({ ...task, status: 'Failed' }, [{ kind: 'AsyncMv', name: 'report' }]));
});

test('V2 wide actions require deployed Doris and usable upstream capabilities', () => {
  const { overview, connections, catalog, tables } = state;
  const view = { upstreamTables: ['Orders'] };
  try {
    state.overview = { formatVersion: 2 };
    state.catalog = { entries: [] };
    state.connections = { items: [{ role: 'sink', providerId: 'lethewake.doris' }] };
    state.tables = [{ name: 'orders', targetProviderId: 'lethewake.doris',
      actions: [{ action: 'wide-run', allowed: true }, { action: 'wide-deploy', allowed: false }] }];
    assert.ok(wideReason(view, 'wide-run'));
    state.catalog.entries.push({ descriptor: { role: 'sink', id: 'lethewake.doris' } });
    assert.equal(wideReason(view, 'wide-run'), null);
    assert.ok(wideReason(view, 'wide-deploy'));
    assert.ok(wideReason({ upstreamTables: ['missing'] }, 'wide-run'));
    state.connections.items[0].readOnly = true;
    assert.ok(wideReason(view, 'wide-run'));
  } finally {
    Object.assign(state, { overview, connections, catalog, tables });
  }
});

test('A saved summary follows language changes without resubmitting or hiding legacy results', () => {
  const original = state.messages;
  const task = { summary: 'legacy', summaryKey: 'web.flow.syncSummary', summaryArgs: ['1', '7'] };
  try {
    state.messages = {};
    assert.equal(taskSummary(task), 'legacy');
    state.messages = { [task.summaryKey]: 'Rows written {1}' };
    assert.equal(taskSummary(task), 'Rows written 7');
    state.messages = { [task.summaryKey]: '写入 {1} 行' };
    assert.equal(taskSummary(task), '写入 7 行');
    assert.equal(taskSummary({ ...task, status: 'Cancelled', errorMessage: 'Cancelled by operator.' }), '');
  } finally {
    state.messages = original;
  }
});
// The server's evidence classification is the single source for every console count.
// Local ledger stage/operations passed alongside it must not change the outcome.
const summary13 = {
  totalBatches: 13,
  verifiedCount: 3,
  archivedCount: 0,
  verifiedRows: 150000,
  verifiedRowsKnown: 150000,
  verifiedRowsUnknownCount: 0,
  expectedRows: 650000,
  pendingReviewCount: 10,
  unknownCount: 9,
  conflictCount: 0,
  failedCount: 0,
  unresolvedBatchCount: 10,
  pendingOperationCount: 0,
  evidenceStateVersion: 'a'.repeat(64),
};
// Deliberately disagree with the old stage-based view to prove recoverySummary wins.
const legacyBatches = Array.from({ length: 13 }, (_, i) => ({
  label: 'w3e2e__' + String(i + 1).padStart(2, '0'),
  stage: i < 4 ? 'Verified' : 'Dispatched',
  expectedRows: 50000,
  loadedRows: i < 4 ? 50000 : null,
}));
const legacyPending = [{ kind: 'Refresh', state: 'Waiting' }];

test('Server evidence summary drives the 13-batch 3/10 -> 4/9 reading and never counts unknown twice', () => {
  const before = batchSummary(legacyBatches, legacyPending, summary13);
  assert.equal(before.totalCount, 13);
  assert.equal(before.verifiedCount, 3);
  assert.equal(before.archivedCount, 0);
  assert.equal(before.verifiedRows, 150000);
  assert.equal(before.verifiedRowsKnown, 150000);
  assert.equal(before.verifiedRowsUnknownCount, 0);
  assert.equal(before.pendingReviewCount, 10);
  assert.equal(before.unknownCount, 9);
  assert.equal(before.unresolvedCount, 10);
  assert.equal(before.pendingOperationCount, 0);
  assert.equal(before.pendingTotal, 10);
  assert.equal(before.evidenceStateVersion, 'a'.repeat(64));
  // unknown (9) is a subset of pending review (10), never an additional count.
  assert.ok(before.unknownCount <= before.pendingReviewCount);
  assert.equal(before.verifiedCount + before.unresolvedCount, before.totalCount);

  const after = batchSummary(legacyBatches, legacyPending, {
    ...summary13,
    verifiedCount: 4,
    verifiedRows: 200000,
    verifiedRowsKnown: 200000,
    pendingReviewCount: 9,
    unresolvedBatchCount: 9,
    evidenceStateVersion: 'b'.repeat(64),
  });
  assert.equal(after.verifiedCount, 4);
  assert.equal(after.verifiedRows, 200000);
  assert.equal(after.pendingReviewCount, 9);
  assert.equal(after.unknownCount, 9);
  assert.equal(after.unresolvedCount, 9);
  assert.equal(after.pendingOperationCount, 0);
  assert.equal(after.pendingTotal, 9);
  assert.equal(after.verifiedCount + after.unresolvedCount, after.totalCount);
  assert.notEqual(after.evidenceStateVersion, before.evidenceStateVersion);
});

test('Conflict, failed and independent pending operations stay separate; missing verified rows stay null', () => {
  const summary = batchSummary([], [], {
    ...summary13,
    archivedCount: 1,
    verifiedRows: null,
    verifiedRowsKnown: 50000,
    verifiedRowsUnknownCount: 1,
    pendingReviewCount: 6,
    unknownCount: 4,
    conflictCount: 2,
    failedCount: 2,
    unresolvedBatchCount: 10,
    pendingOperationCount: 2,
    evidenceStateVersion: 'c'.repeat(64),
  });
  assert.equal(summary.totalCount, 13);
  assert.equal(summary.verifiedCount, 3);
  assert.equal(summary.archivedCount, 1);
  assert.equal(summary.pendingReviewCount, 6);
  assert.equal(summary.unknownCount, 4);
  assert.equal(summary.conflictCount, 2);
  assert.equal(summary.failedCount, 2);
  assert.equal(summary.unresolvedCount, 10);
  assert.equal(summary.pendingOperationCount, 2);
  // Aggregate only: 10 unresolved batches plus 2 independent operations, never one counter.
  assert.equal(summary.pendingTotal, 12);
  assert.equal(summary.verifiedCount + summary.unresolvedCount, summary.totalCount);
  // A verified batch with no established row count is never summed as zero rows.
  assert.equal(summary.verifiedRows, null);
  assert.equal(summary.verifiedRowsKnown, 50000);
  assert.equal(summary.verifiedRowsUnknownCount, 1);
});

test('An old server without recoverySummary keeps the openBatches fallback', () => {
  const legacy = batchSummary(
    [
      { stage: 'Verified', loadedRows: 50000, expectedRows: 50000 },
      { stage: 'Dispatched', expectedRows: 50000 },
    ],
    [{ kind: 'Refresh', state: 'Submitted' }],
  );
  assert.equal(legacy.totalCount, 2);
  assert.equal(legacy.verifiedCount, 1);
  assert.equal(legacy.archivedCount, 1);
  assert.equal(legacy.verifiedRows, 50000);
  assert.equal(legacy.pendingReviewCount, 1);
  assert.equal(legacy.unknownCount, null);
  assert.equal(legacy.conflictCount, null);
  assert.equal(legacy.failedCount, null);
  assert.equal(legacy.pendingOperationCount, 1);
  assert.equal(legacy.pendingTotal, 2);
  assert.equal(legacy.evidenceStateVersion, null);
  const missing = batchSummary([{ stage: 'Verified', loadedRows: null }], []);
  assert.equal(missing.verifiedRows, null);
  assert.equal(missing.verifiedRowsKnown, 0);
  assert.equal(missing.verifiedRowsUnknownCount, 1);
});

test('table refresh accepts recurring empty and nonempty snapshots including fresh run fields', async () => {
  const view = { tables: [] };
  let rows;
  const load = createTableLoader(view, new Set(), async () => rows);
  for (const [runId, count] of [0, 10, 0, 0, 3, 9, 3].entries()) {
    rows = [{ name: 'orders', latestRun: { runId },
      recoverySummary: { evidenceStateVersion: String(count), pendingReviewCount: count } }];
    assert.equal(await load(), true);
    assert.deepEqual(view.tables, rows);
  }
});

test('late table results cannot overwrite a newer success or hide a newer failure', async () => {
  const view = { tables: [] };
  const errors = new Set();
  const requests = [];
  const load = createTableLoader(view, errors,
    () => new Promise((resolve, reject) => requests.push({ resolve, reject })));
  const old = load(), lateError = load(), fresh = load();
  requests[2].resolve([{ name: 'current' }]);
  assert.equal(await fresh, true);
  requests[0].resolve([{ name: 'stale' }]);
  requests[1].reject(new Error('late'));
  assert.deepEqual(await Promise.all([old, lateError]), [false, false]);
  assert.equal(errors.has('table'), false);
  const stale = load(), failed = load();
  requests[4].reject(new Error('offline'));
  assert.equal(await failed, false);
  requests[3].resolve([]);
  assert.equal(await stale, false);
  assert.equal(errors.has('table'), true);
  assert.deepEqual(view.tables, [{ name: 'current' }]);
});

test('a project change discards the previous project response even for identical table names', async () => {
  const view = { overview: { projectName: 'one' }, tables: [] };
  const load = createTableLoader(view, new Set(), async () =>
    [{ name: 'orders', project: view.overview.projectName }]);
  const old = load();
  view.overview.projectName = 'two';
  assert.equal(await old, false);
  assert.deepEqual(view.tables, []);
  assert.equal(await load(), true);
  assert.deepEqual(view.tables, [{ name: 'orders', project: 'two' }]);
});

test('app.js shares one table loader between recovery and polling', () => {
  const app = readFileSync(new URL('../src/LetheWake.Host.Web/wwwroot/app.js', import.meta.url), 'utf8');
  assert.equal(app.match(/createTableLoader\(/g)?.length, 1);
  assert.equal(app.match(/loadTables\(\)/g)?.length, 2);
  assert.ok(app.includes("event.detail?.source === 'recovery'"));
  assert.ok(app.includes('refreshTablesFromRecovery()'));
  assert.ok(app.includes('render(true);'));
  // The badge/summary surfaces use recoverySummary, never the stage-only legacy count.
  const views = readFileSync(new URL('../src/LetheWake.Host.Web/wwwroot/views.js', import.meta.url), 'utf8');
  const detail = readFileSync(new URL('../src/LetheWake.Host.Web/wwwroot/detail-tabs.js', import.meta.url), 'utf8');
  assert.ok(views.includes('batchSummary(row.openBatches, row.pending, row.recoverySummary)'));
  assert.ok(detail.includes('batchSummary(batches, pending, row.recoverySummary)'));
  assert.ok(!views.includes('t(\'web.host.pending\''));
  assert.ok(!detail.includes('t(\'web.host.pending\''));
  assert.ok(!detail.includes('summary.pendingTotal'));
});
