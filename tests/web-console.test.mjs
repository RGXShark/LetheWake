import test from 'node:test';
import assert from 'node:assert/strict';
import { explainFailure, state, taskSummary } from '../src/LetheWake.Host.Web/wwwroot/ui.js';
import {
  actionReason, canEdit, wideReason, headersFor, isVisible, optionMarkup, optionValue, strategies,
} from '../src/LetheWake.Host.Web/wwwroot/plugins.js';
import {
  awaitingRefresh,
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
