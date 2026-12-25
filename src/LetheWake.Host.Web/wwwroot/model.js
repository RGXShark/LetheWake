// Evidence hashes can repeat when the ledger empties. Order requests within this
// workspace instead, sharing one loader between polling and recovery refreshes.
export function createTableLoader(state, failedLoads, readTables) {
  let latest = 0;
  return async () => {
    const request = ++latest;
    const project = state.overview?.projectName;
    const current = () => request === latest && project === state.overview?.projectName;
    try {
      const rows = await readTables();
      if (!current()) return false;
      if (!Array.isArray(rows)) throw new Error('invalid_tables_response');
      state.tables = rows;
      failedLoads.delete('table');
      return true;
    } catch {
      if (current()) failedLoads.add('table');
      return false;
    }
  };
}

// Inspection reports contain counts only for mismatches. Never substitute
// the throughput of a sync job for a partition's source/target totals.
export function inspectionKind(report) {
  if (!report) return 'unknown';
  if (!report.succeeded) return 'failed';
  if (report.skipped) return 'skipped';
  const repaired = new Set(report.healedPartitions || []);
  const verified = new Set(report.verifiedPartitions || []);
  const diffs = report.mismatches || [];
  if (diffs.some((d) => !repaired.has(d.partitionDay))) return 'issue';
  if ([...repaired].some((day) => !verified.has(day))) return 'review';
  return repaired.size ? 'verified' : 'ok';
}

export function inspectionIndex(reports) {
  // Reports are ordered newest first. A successful cold slice must not clear
  // a failed hot inspection (or vice versa). Older reports remain in history.
  const seen = new Set();
  const priority = { failed: 4, issue: 3, review: 2, verified: 1, ok: 1, skipped: 0 };
  const byTable = new Map();
  for (const report of reports) {
    const key = report.tableName.toLowerCase();
    const scope = (report.isCold ? 'cold:' : 'hot:') + key;
    if (seen.has(scope)) continue;
    seen.add(scope);
    const previous = byTable.get(key);
    if (!previous || priority[inspectionKind(report)] > priority[inspectionKind(previous)]) {
      byTable.set(key, report);
    }
  }
  return byTable;
}

export function selectTable(tables, byTable, preferred) {
  const chosen = tables.find((row) => row.name === preferred);
  if (chosen) return chosen;
  const rank = (row) => {
    const kind = inspectionKind(byTable.get(row.name.toLowerCase()));
    if (kind === 'issue') return 0;
    if (kind === 'failed' || row.latestSync?.succeeded === false) return 1;
    return { review: 2, ok: 3, verified: 3, skipped: 4, unknown: 4 }[kind];
  };
  return tables.reduce((best, row) => (!best || rank(row) < rank(best) ? row : best), null);
}

export function partitionWindow(report, preferred) {
  if (!report?.succeeded || report.skipped) return null;
  // DateOnly values must stay calendar dates across browser time zones and DST.
  const start = Date.parse(report.fromDay),
    end = Date.parse(report.toDay);
  if (!(start <= end)) return null;
  const step = 86400000;
  const diffs = new Map(report.mismatches.map((d) => [d.partitionDay, d]));
  const repaired = new Set(report.healedPartitions);
  const verified = new Set(report.verifiedPartitions);
  const focus =
    report.mismatches.find((d) => !repaired.has(d.partitionDay))?.partitionDay ??
    report.mismatches.find((d) => !verified.has(d.partitionDay))?.partitionDay ??
    report.mismatches[0]?.partitionDay ??
    report.toDay;
  const selected = preferred >= report.fromDay && preferred <= report.toDay ? preferred : focus;
  const selectedTime = Date.parse(selected);
  const first = Math.max(start, Math.min(end - 6 * step, selectedTime - 3 * step));
  const last = Math.min(end, first + 6 * step);
  const dateAt = (time) => new Date(time).toISOString().slice(0, 10);
  const days = [];
  for (let cursor = first; cursor <= last; cursor += step) {
    const day = dateAt(cursor);
    const diff = diffs.get(day);
    const kind = repaired.has(day) ? (verified.has(day) ? 'verified' : 'review') : diff ? 'issue' : 'ok';
    days.push({ day, diff, kind });
  }
  return {
    days,
    selected: days.find((d) => d.day === selected) || days.at(-1),
    previous: first > start ? dateAt(Math.max(start, first - 4 * step)) : null,
    next: last < end ? dateAt(Math.min(end, last + 4 * step)) : null,
  };
}

export function downstream(row, wideTables) {
  const outputs = new Map();
  for (const name of row.downstreamMaterializedViews || []) outputs.set(name.toLowerCase(), name);
  for (const wide of wideTables) {
    if (wide.upstreamTables?.some((n) => n.toLowerCase() === row.name.toLowerCase()))
      outputs.set(wide.name.toLowerCase(), wide.name);
  }
  return [...outputs.values()];
}

export function graphValues(table, report, selection) {
  if (report?.succeeded && report.skipped) return { kind: 'skipped' };
  // A verified repair has no post-repair counts in its original mismatch snapshot.
  if (selection?.kind === 'verified') return { kind: 'verified' };
  const sync = table.latestSync;
  const diff = selection?.diff;
  if (diff) {
    const delta = diff.targetRowCount - diff.sourceRowCount;
    return {
      kind: selection.kind,
      source: diff.sourceRowCount,
      target: diff.targetRowCount,
      delta,
      ratio: diff.sourceRowCount > 0 ? Math.abs(delta) / diff.sourceRowCount : null,
      reason: diff.reason,
    };
  }
  if (selection) return { kind: selection.kind };
  if (report && !report.succeeded) return { kind: 'failed' };
  if (sync)
    return {
      kind: sync.succeeded ? 'synced' : 'syncFailed',
      source: sync.rowsRead,
      target: sync.rowsLoaded,
      sync: true,
    };
  return { kind: 'unknown' };
}

export function routeFromHash(hash) {
  const [page, encoded, tab] = hash.replace(/^#\/?/, '').split('/');
  if (page === 'pipelines' || page === 'wides') return { page };
  const tabs =
    page === 'table'
      ? ['runs', 'inspections', 'mapping', 'recovery', 'replica', 'audit', 'schema', 'preview']
      : page === 'wide'
        ? ['preview', 'runs', 'sql']
        : [];
  if (encoded && tabs.length) {
    try {
      return { page, name: decodeURIComponent(encoded), tab: tabs.includes(tab) ? tab : tabs[0] };
    } catch {
      return { page: 'overview' };
    }
  }
  return { page: 'overview' };
}

// A named task can refer to a view, a single partition, or the entire set of pipelines.
export function taskCovers(task, name, wide = false) {
  if (!task || typeof task.target !== 'string' || !name) return false;
  if (Boolean(task.action?.startsWith('wide-')) !== wide) return false;
  const target = task.target.toLowerCase();
  const key = name.toLowerCase();
  return target === key || (task.action === 'heal-partition' && target.startsWith(key + ' ['))
    || (!wide && /^ALL \(\d+\)$/.test(task.target));
}

export function needsFull(row) {
  return !row.watermark && row.initialization === 'RequireFull';
}

export function primarySync(row) {
  const full = needsFull(row) || row.strategy === 'full';
  return full ? 'sync-full' : 'sync-inc';
}

export function setupStep(items) {
  const usable = (role) => items.some(item => item.role === role && !item.readOnly);
  return !usable('source') ? 'source' : !usable('sink') ? 'sink' : 'pipeline';
}

export function eligibleForBatch(row, action, busy) {
  if (busy || row.planValid === false) return false;
  if (action === 'sync-inc' && (needsFull(row) || row.strategy === 'full')) return false;
  if (action === 'inspect-readonly' && !row.partitionColumn) return false;
  return !row.actions || row.actions.some(item => item.action === action && item.allowed);
}

// The last refresh can have succeeded before a newer base-table write.
export function materializedViewState(live) {
  if (!live) return 'unknown';
  const last = live.lastRefreshState?.toUpperCase();
  if (['FAILED', 'FAIL', 'CANCELED', 'CANCELLED'].includes(last)) return 'failed';
  if (['RUNNING', 'PENDING', 'QUEUED'].includes(last)) return 'running';
  if (live.syncWithBaseTable === false) return 'stale';
  if (live.syncWithBaseTable && ['SUCCESS', 'FINISHED'].includes(last)) return 'verified';
  return 'unknown';
}

export function coveredByNewer(reports, day) {
  return reports.some(next => next.succeeded && !next.skipped && next.fromDay <= day && day <= next.toDay);
}

export function awaitingRefresh(row) {
  return !row.openBatches?.length && row.pending?.length > 0 &&
    row.pending.every(item => item.kind === 'Refresh' && item.state === 'Submitted');
}

// Recovery evidence summary is the single source of truth for every count on every
// console surface. The server classifies each batch from evidence, so this function must
// not re-adjudicate by local ledger stage. Unknown is a subset of pending review, verified
// rows stay null when unknown, and archived/operations are separate named counts. Only an
// old server without recoverySummary falls back to the legacy openBatches reading.
export function batchSummary(openBatches = [], pending = [], recoverySummary = null) {
  const batches = Array.isArray(openBatches) ? openBatches : [];
  const operations = Array.isArray(pending) ? pending : [];
  const count = (value, fallback = 0) => {
    const parsed = value === null || value === undefined || value === '' ? NaN : Number(value);
    return Number.isFinite(parsed) ? parsed : fallback;
  };
  if (recoverySummary && typeof recoverySummary === 'object') {
    const pendingReviewCount = count(recoverySummary.pendingReviewCount);
    // UnknownCount is a strict subset of PendingReviewCount. Conflict and failed counts
    // are independent; pending operations are not batches and never join any of them.
    const unknownCount = count(recoverySummary.unknownCount);
    const conflictCount = count(recoverySummary.conflictCount);
    const failedCount = count(recoverySummary.failedCount);
    const pendingOperationCount = count(recoverySummary.pendingOperationCount);
    const unresolvedCount = count(
      recoverySummary.unresolvedBatchCount,
      pendingReviewCount + conflictCount + failedCount,
    );
    const verifiedRowsUnknownCount = count(recoverySummary.verifiedRowsUnknownCount);
    // A missing verified row count stays null; it is never replaced by zero. The known
    // lower bound remains separate.
    const rows = recoverySummary.verifiedRows;
    const verifiedRows =
      verifiedRowsUnknownCount > 0 || rows === null || rows === undefined || rows === '' ? null : Number(rows);
    return {
      totalCount: count(recoverySummary.totalBatches),
      verifiedCount: count(recoverySummary.verifiedCount),
      archivedCount: count(recoverySummary.archivedCount),
      verifiedRows: Number.isFinite(verifiedRows) ? verifiedRows : null,
      verifiedRowsKnown: count(recoverySummary.verifiedRowsKnown),
      verifiedRowsUnknownCount,
      expectedRows: count(recoverySummary.expectedRows),
      evidenceStateVersion: recoverySummary.evidenceStateVersion ?? null,
      pendingReviewCount,
      unknownCount,
      conflictCount,
      failedCount,
      unresolvedCount,
      pendingOperationCount,
      // Aggregate only; surfaces show pending review batches and pending operations separately.
      pendingTotal: unresolvedCount + pendingOperationCount,
    };
  }
  const isVerified = (batch) => String(batch?.stage ?? '').toLowerCase() === 'verified';
  const verified = batches.filter(isVerified);
  const unresolved = batches.filter((batch) => !isVerified(batch));
  let known = 0;
  let unknown = 0;
  for (const batch of verified) {
    const rows = batch?.loadedRows;
    const value = rows === null || rows === undefined || rows === '' ? NaN : Number(rows);
    if (Number.isFinite(value)) known += value;
    else unknown += 1;
  }
  return {
    totalCount: batches.length,
    verifiedCount: verified.length,
    archivedCount: verified.length,
    verifiedRows: unknown === 0 ? known : null,
    verifiedRowsKnown: known,
    verifiedRowsUnknownCount: unknown,
    expectedRows: batches.reduce((sum, batch) => sum + count(batch?.expectedRows), 0),
    evidenceStateVersion: null,
    pendingReviewCount: unresolved.length,
    unknownCount: null,
    conflictCount: null,
    failedCount: null,
    unresolvedCount: unresolved.length,
    pendingOperationCount: operations.length,
    pendingTotal: unresolved.length + operations.length,
  };
}

export function refreshRequested(task, views) {
  return task.status === 'Succeeded' && (task.action === 'refresh-mv' ||
    (task.action === 'wide-run' && views.some(view =>
      view.kind === 'AsyncMv' && view.name.toLowerCase() === task.target.toLowerCase())));
}
