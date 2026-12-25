import { api, confirmAction, esc, flow, explainFailure, fmtDuration, fmtNumber, fmtTime, same, state, t, toast } from './ui.js';
import { awaitingRefresh, batchSummary, coveredByNewer, downstream, inspectionKind, needsFull, taskCovers } from './model.js';
import { icon } from './visuals.js';
import { actionReason, wideReason, available, localized, pluginText, v2 } from './plugins.js';

const label = (key, ...args) => esc(t(`web.details.${key}`, ...args));
const value = (text) => esc(text === null || text === undefined || text === '' ? '—' : text);
const count = (number) => (number == null ? '—' : esc(fmtNumber(number)));
const empty = (key) => `<div class="empty">${label(key)}</div>`;
const actionLabels = {
  Deploy: 'deploy',
  Recreate: 'recreate',
  Refresh: 'refresh',
  ExecuteSql: 'execute_sql',
  Completed: 'verified',
};

function facts(items) {
  return `<dl class="dt-facts">${items
    .map(([key, html]) => `<div><dt>${label(key)}</dt><dd>${html}</dd></div>`)
    .join('')}</dl>`;
}

function status(succeeded, submitted = false) {
  const text =
    succeeded && submitted ? label('submitted') : esc(t(succeeded ? 'web.status.ok' : 'web.status.fail'));
  return `<span class="badge ${succeeded ? (submitted ? '' : 'ok') : 'fail'}">${text}</span>`;
}

function syncFacts(row) {
  const wm = row.watermark;
  const opaque = wm?.position != null && !wm.lastUpdateTime && wm.lastSequence == null;
  const mark = opaque ? esc(flow('progressSaved')) :
    row.strategy === 'OracleMlog' || row.strategy === 'orderedSequence' || row.strategy?.startsWith('strategy.')
      ? wm?.lastSequence != null
        ? label('sequence', row.lastSequenceText ?? wm.lastSequence)
        : wm?.position != null ? value(wm.position) : '—'
      : wm?.lastUpdateTime
        ? value(fmtTime(wm.lastUpdateTime))
        : '—';
  const mvs = downstream(row, state.wideTables);
  const details = facts([
    ['watermark', mark],
    [row.partitionColumn ? 'key_partition' : 'primary_key', value([row.primaryKeys?.join(', '), row.partitionColumn].filter(Boolean).join(' / '))],
    ['parallelism', label('read_write', row.parallelism, row.writeParallelism)],
    ...(mvs.length || row.partitionColumn ? [['downstream', value(mvs.join(', '))]] : []),
  ]);
  const transformNames = row.transforms?.map(x => {
    const provider = available('transform').find(d => d.id === x.providerId);
    return provider ? localized(provider) : x.providerId;
  });
  const pending = row.pending || [];
  const batches = row.openBatches || [];
  const summary = batchSummary(batches, pending, row.recoverySummary);
  const notices = [];
  if (row.planValid === false) notices.push(t('web.host.invalid'));
  const refreshing = awaitingRefresh(row) && row.latestSync?.succeeded !== false;
  // Verified batches are progress waiting for commit, not work waiting for a check.
  // Pending operations are a separately named count and never join pending-review batches.
  if (summary.pendingReviewCount) {
    notices.push(summary.unknownCount === null || summary.unknownCount === undefined
      ? t('web.recovery.legacy.pending', fmtNumber(summary.pendingReviewCount))
      : t('web.recovery.summary.pendingWithUnknown', fmtNumber(summary.pendingReviewCount), fmtNumber(summary.unknownCount)));
  }
  if (summary.pendingOperationCount)
    notices.push(t('web.recovery.summary.operationsBadge', fmtNumber(summary.pendingOperationCount)));
  if (pending.some((p) => p.state === 'Manual')) notices.push(t('web.host.manual'));
  if (row.recoveryAvailable === false) notices.push(pluginText('unavailable'));
  if (v2() && row.readOnly) notices.push(pluginText('readonly'));
  if (v2() && row.actions?.length && !row.actions.some(a => a.allowed))
    notices.push(explainFailure(row.actions[0].reasonCode));
  const identity = row.pipelineId || opaque
    ? `<details class="technical"><summary>${esc(flow('technical'))}</summary><div class="dt-fingerprint">
    <span>${esc(t('web.host.key'))}</span><code>${esc(row.pipelineId)}</code>
    <span>${esc(t('web.host.mapping'))}</span><code>${value(row.mappingHash)}</code>
    ${opaque ? `<span>${label('watermark')}</span><code>${value(wm.position)}</code>` : ''}</div></details>`
    : '';
  const scripts = pending
    .filter((p) => p.kind === 'Script' && p.state === 'Manual' && p.id && row.mappingHash)
    .map(
      (p) => `<div class="dt-title"><span class="mono">${esc(p.script)} · ${esc(p.id)}</span>
      <button type="button" class="btn sm" data-script-id="${esc(p.id)}">${esc(t('web.host.confirmScript'))}</button></div>`
    )
    .join('');
  return (
    (needsFull(row) && !notices.length ? `<div class="init-help"><span>${esc(flow('firstHint'))}</span>
     <a class="text-link" href="#table/${encodeURIComponent(row.name)}/preview">${esc(t('web.ui.preview'))}${icon('arrow-right', 15)}</a></div>` : '') +
    (refreshing ? `<div class="init-help"><span>${esc(flow('refreshHint'))}</span>
      <a class="text-link" href="#wides">${esc(t('web.ui.wide'))}${icon('arrow-right', 15)}</a></div>` : '') +
    details +
    identity +
    (row.transforms?.length ? '<p class="dt-note">' + esc(pluginText('transforms')) + ' · ' +
      esc(transformNames.join(' → ')) + '</p>' : '') +
    (notices.length ? `<p class="dt-error">${esc(notices.join(' · '))}</p>` : '') +
    batchSummaryMarkup(row.name, summary, batches) +
    scripts
  );
}

// The table payload's summary is the evidence classification from the server, never a
// local ledger-stage recount. The old server (no recoverySummary) keeps the legacy wording.
function batchSummaryMarkup(name, summary, batches) {
  if (!summary.totalCount && !summary.pendingOperationCount) return '';
  const evidence = typeof summary.evidenceStateVersion === 'string' && summary.evidenceStateVersion.length > 0;
  const link = `<p class="dt-note"><a class="text-link" href="#table/${encodeURIComponent(name)}/recovery">${esc(t('web.recovery.openPanel'))}${icon('arrow-right', 14)}</a></p>`;
  if (evidence) {
    const verifiedCount = summary.verifiedCount ?? 0;
    const pendingCount = summary.pendingReviewCount ?? 0;
    const knownRows = summary.verifiedRows === null || summary.verifiedRows === undefined
      ? t('web.recovery.verifiedRowsAtLeast', fmtNumber(summary.verifiedRowsKnown))
      : fmtNumber(summary.verifiedRows);
    let headline;
    if (pendingCount) {
      headline = verifiedCount
        ? summary.verifiedRows !== null && summary.verifiedRows !== undefined
          ? t('web.recovery.summary.pendingVerifiedRowsBadge', fmtNumber(pendingCount), fmtNumber(verifiedCount), fmtNumber(summary.verifiedRows))
          : t('web.recovery.summary.pendingVerifiedBadge', fmtNumber(pendingCount), fmtNumber(verifiedCount))
        : t('web.recovery.summary.pendingOnlyBadge', fmtNumber(pendingCount));
    } else if (verifiedCount) {
      headline = summary.verifiedRows !== null && summary.verifiedRows !== undefined
        ? t('web.recovery.summary.verifiedRowsBadge', fmtNumber(verifiedCount), fmtNumber(summary.verifiedRows))
        : summary.verifiedRowsUnknownCount > 0
          ? t('web.recovery.summary.verifiedRowsBadgeAtLeast', fmtNumber(verifiedCount), fmtNumber(summary.verifiedRowsKnown))
          : t('web.recovery.summary.verifiedRowsBadgeUnknown', fmtNumber(verifiedCount));
    } else {
      headline = t('web.recovery.summary.operationsBadge', fmtNumber(summary.pendingOperationCount));
    }
    const lines = [`<p class="dt-note rp-legacy-headline">${icon('status-ok', 15)}<span>${esc(headline)}</span></p>`];
    if (verifiedCount)
      lines.push(`<p class="dt-note rp-legacy-verified">${esc(t('web.recovery.legacy.verified', fmtNumber(verifiedCount), knownRows))}</p>`);
    if (summary.unknownCount !== null && summary.unknownCount !== undefined)
      lines.push(`<p class="dt-note">${esc(t('web.recovery.summary.unknownCount', fmtNumber(summary.unknownCount)))}</p>`);
    if (summary.conflictCount)
      lines.push(`<p class="dt-note">${esc(t('web.recovery.summary.conflictCount', fmtNumber(summary.conflictCount)))}</p>`);
    if (summary.failedCount)
      lines.push(`<p class="dt-note">${esc(t('web.recovery.summary.failedCount', fmtNumber(summary.failedCount)))}</p>`);
    // Archived is the local ledger stage. It is shown only when evidence and ledger differ.
    if (verifiedCount > (summary.archivedCount ?? 0))
      lines.push(`<p class="dt-note rp-legacy-archived">${esc(t('web.recovery.legacy.archived', fmtNumber(verifiedCount - (summary.archivedCount ?? 0))))}</p>`);
    if (summary.pendingOperationCount)
      lines.push(`<p class="dt-note rp-legacy-operations">${esc(t('web.recovery.legacy.operations', fmtNumber(summary.pendingOperationCount)))}</p>`);
    return `<div class="rp-legacy-summary">${lines.join('')}${link}</div>`;
  }
  // Legacy servers without recoverySummary expose only the local ledger stage.
  const verified = summary.verifiedCount
    ? `<p class="dt-note rp-legacy-verified">${icon('status-ok', 15)}<span>${esc(t('web.recovery.legacy.verified',
      fmtNumber(summary.verifiedCount),
      summary.verifiedRows === null
        ? t('web.recovery.verifiedRowsAtLeast', fmtNumber(summary.verifiedRowsKnown))
        : fmtNumber(summary.verifiedRows)))}</span></p>`
    : '';
  const unresolved = (Array.isArray(batches) ? batches : []).filter((b) => String(b?.stage ?? '').toLowerCase() !== 'verified');
  const pending = unresolved.length
    ? `<p class="dt-note rp-legacy-pending">${esc(t('web.recovery.legacy.pending', fmtNumber(summary.unresolvedCount)))}</p>` +
      unresolved
        .map((b) => `<p class="dt-note mono rp-legacy-batch">${esc(t('host.batch', b.label, b.stage, b.expectedRows, b.loadedRows ?? '?', b.state ?? '?'))}</p>`)
        .join('')
    : '';
  const extra = summary.pendingOperationCount
    ? `<p class="dt-note rp-legacy-operations">${esc(t('web.recovery.legacy.operations', fmtNumber(summary.pendingOperationCount)))}</p>`
    : '';
  return `<div class="rp-legacy-summary">${verified}${pending}${extra}
    <p class="dt-note"><a class="text-link" href="#table/${encodeURIComponent(name)}/recovery">${esc(t('web.recovery.openPanel'))}${icon('arrow-right', 14)}</a></p></div>`;
}
async function reviewScript(view, id) {
  const row = view.row;
  const item = row.pending?.find((p) => p.id === id && p.kind === 'Script' && p.state === 'Manual');
  if (!item || !row.mappingHash) return;
  const applied = await confirmAction({
    title: t('web.host.confirmScript'),
    message: t('web.host.scriptQuestion', item.script, item.id),
    confirmText: t('web.host.confirmApplied'),
    danger: true,
  });
  if (!applied || !isActive(view)) return;
  try {
    const path =
      '/api/tables/' +
      encodeURIComponent(row.name) +
      '/pending/' +
      encodeURIComponent(id) +
      '/confirm-script';
    await api(path, {
      method: 'POST',
      body: JSON.stringify({ mappingHash: row.mappingHash, confirmedApplied: true }),
    });
    toast(t('web.host.recorded'), 'ok');
    window.dispatchEvent(new Event('refresh-request'));
  } catch (error) {
    toast(error.message, 'error');
  }
}

function wideFacts(row) {
  const queried = row.kind === 'AsyncMv' && state.dorisStatus?.items;
  const live = queried && queried.find((m) => m.name.toLowerCase() === row.name.toLowerCase());
  if (live) {
    return (
      facts([
        ['live_state', value(live.state)],
        ['aligned', live.syncWithBaseTable ? label('yes') : label('stale')],
        ['last_refresh', `${value(live.lastRefreshState)} · ${value(live.lastRefreshDuration)}`],
        ['refresh_time', value(fmtTime(live.lastRefreshTime))],
      ]) + (live.errorMessage ? `<p class="dt-error">${esc(live.errorMessage)}</p>` : '')
    );
  }
  return (
    facts([
      ['kind', label(row.kind === 'AsyncMv' ? 'mv' : 'script')],
      ['partition', value(row.partitionColumn)],
      [
        'distribution',
        row.kind !== 'AsyncMv'
          ? '—'
          : row.distributedByColumn
            ? value(row.distributedByColumn)
            : label('random'),
      ],
      ['upstream', count(row.upstreamTables?.length ?? 0)],
    ]) + (queried ? `<p class="dt-note">${label('no_mv_status')}</p>` : '')
  );
}

function history(kind, row, runs) {
  const wide = kind === 'wide';
  const summary = wide ? wideFacts(row) : syncFacts(row);
  if (!runs.length) return summary + (!wide && needsFull(row) ? '' : empty('no_runs'));

  const headers = wide
    ? ['status', 'started', 'action', 'elapsed', 'result']
    : ['status', 'started', 'mode', 'read', 'loaded', 'elapsed', 'note'];
  return (
    summary +
    `<div class="table-wrap dt-scroll" data-scroll="history">
    <table class="data-table dt-history">
      <thead><tr>${headers.map((key) => `<th scope="col" class="dt-${key}">${label(key)}</th>`).join('')}</tr></thead>
      <tbody>${runs
        .map((run) => {
          const submitted = wide && run.action === 'Refresh';
          const action = wide
            ? Object.hasOwn(actionLabels, run.action)
              ? label(actionLabels[run.action])
              : value(run.action)
            : value(t(`sync.mode.${run.mode}`));
          const note = explainFailure(run.errorMessage) || (wide ?
            (run.succeeded && ['Refresh', 'Deploy', 'Recreate', 'ExecuteSql'].includes(run.action)
              ? flow(submitted ? 'submitted' : row.kind === 'SqlScript' ? 'script' : 'deployed', row.name) : run.message) :
            row.transforms?.length && run.rowsEmitted != null
              ? pluginText('counts', run.rowsSkippedByTransform, run.rowsEmitted, run.rowsVerified) : null);
          return `<tr>
          <td>${status(run.succeeded, submitted)}</td>
          <td class="dt-time">${value(fmtTime(run.startedAtUtc))}</td>
          <td>${action}</td>
          ${
            wide
              ? ''
              : `<td class="dt-read" data-label="${label('read')}">${count(run.rowsRead)}</td>
            <td class="dt-loaded" data-label="${label('loaded')}">${count(run.rowsLoaded)}</td>`
          }
          <td class="dt-time" data-label="${label('elapsed')}">${esc(fmtDuration(run.startedAtUtc, run.finishedAtUtc))}</td>
          <td class="dt-note${run.errorMessage ? ' dt-error' : ''}">${value(note)}${!wide && run.verification?.state ?
            '<div class="small">' + esc(t('web.audit.' + run.verification.state)) + '</div>' : ''}</td>
        </tr>`;
        })
        .join('')}</tbody>
    </table></div>`
  );
}

function differenceRow(diff, report, healed, later, blocked) {
  const day = diff.partitionDay;
  const delta = diff.targetRowCount - diff.sourceRowCount;
  const reason = t(`diff.${diff.reason}`);
  const checks =
    diff.reason === 'HashChecksumMismatch'
      ? [diff.sourceHashChecksum, diff.targetHashChecksum]
      : diff.reason === 'ChecksumMismatch'
        ? [diff.sourceChecksum, diff.targetChecksum]
        : null;
  const verified = report.verifiedPartitions?.includes(day);
  const action = verified
    ? label('verified')
    : later || !report.succeeded
      ? label('historical')
      : healed.has(day)
        ? label('verify')
        : `<button type="button" class="btn sm" data-diff-heal-day="${esc(day)}" ${blocked ? `disabled title="${esc(blocked)}"` : ''} aria-label="${label('rebuild_day', day)}">
          ${icon('repair', 15)}${label('rebuild')}</button>`;
  return `<tr>
    <td class="dt-time">${esc(day)}</td>
    <td>${esc(reason === `diff.${diff.reason}` ? diff.reason : reason)}
      ${checks ? `<div class="dt-checks">${esc(flow('checkTotals', checks[0] ?? '—', checks[1] ?? '—'))}</div>` : ''}</td>
    <td class="dt-num" data-label="${label('source_rows')}">${count(diff.sourceRowCount)}</td>
    <td class="dt-num" data-label="${label('target_rows')}">${count(diff.targetRowCount)}</td>
    <td class="dt-num${delta && !healed.has(day) ? ' dt-error' : ''}" data-label="${label('delta')}">${healed.has(day) ? esc(t('web.ui.preHeal')) + ' ' : ''}${delta > 0 ? '+' : ''}${count(delta)}</td>
    <td class="dt-repair">${action}</td>
  </tr>`;
}

function inspections(reports, row) {
  const unavailable = actionReason(row, 'inspect-readonly') || !row.partitionColumn;
  if (!reports.length) return unavailable ? empty('no_inspections') : `<div class="empty">${esc(flow('checkFirst'))}</div>`;
  const busy = state.tasks.some(x => x.status === 'Running' && taskCovers(x, row.name));
  const blocked = busy ? flow('busy') : actionReason(row, 'heal-partition');
  // Reports are newest first. An old mismatch must not offer a second rebuild after
  // a later inspection has covered the date, even if the later window changed.
  const successful = [];
  return reports
    .map((report, index) => {
      const key = esc(report.checkedAtUtc + (report.isCold ? '-cold' : '-hot'));
      const diffs = report.mismatches || [];
      const healed = new Set(report.healedPartitions || []);
      const mismatch = diffs.length > 0;
      const kind = inspectionKind(report);
      const unresolved = diffs.filter(d => !healed.has(d.partitionDay));
      const remaining = unresolved.filter(d => !coveredByNewer(successful, d.partitionDay));
      const historical = kind === 'issue' && !remaining.length;
      const totals = historical ? esc(flow('previousDiffs', diffs.length)) :
        !report.succeeded ? label('inspection_count', diffs.length, healed.size)
        : remaining.length ? esc(flow('diffCount', remaining.length))
        : esc(flow('inspectionBefore', diffs.length, report.verifiedPartitions?.length ?? 0));
      const badge = historical ? `<span class="badge">${label('historical')}</span>` :
        kind === 'skipped'
          ? `<span class="badge">${label('skipped')}</span>`
          : kind === 'verified'
            ? `<span class="badge ok">${label('verified')}</span>`
            : kind === 'failed'
              ? status(false)
              : `<span class="badge ${kind === 'issue' ? 'fail' : kind === 'review' ? 'warn' : 'ok'}">${label(kind === 'issue' ? 'mismatch' : kind === 'review' ? 'verify' : 'match')}</span>`;
      const title = `<span class="dt-time">${esc(fmtTime(report.checkedAtUtc))}</span>
      <span class="dt-range">${report.isCold ? label('cold') + ' · ' : ''}${esc(report.fromDay)} – ${esc(report.toDay)}</span>${badge}
      ${mismatch ? `<span class="dt-totals">${totals}</span>` : ''}`;
      const failure = report.errorMessage ? `<p class="dt-error">${esc(explainFailure(report.errorMessage))}</p>` : '';
      const table = mismatch
        ? `<div class="table-wrap dt-scroll" data-scroll="${key}"><table class="data-table dt-diffs">
      <thead><tr>
        <th scope="col">${label('partition_day')}</th><th scope="col">${label('reason')}</th>
        <th scope="col" class="dt-num">${label('source_rows')}</th><th scope="col" class="dt-num">${label('target_rows')}</th>
        <th scope="col" class="dt-num">${label('delta')}</th><th scope="col" class="dt-repair">${label('action')}</th>
      </tr></thead>
      <tbody>${diffs
        .map((diff) =>
          differenceRow(
            diff,
            report,
            healed,
            coveredByNewer(successful, diff.partitionDay),
            blocked
          )
        )
        .join('')}</tbody>
    </table></div>`
        : '';
      if (report.succeeded && !report.skipped) successful.push(report);
      if (!mismatch) {
        const rebuilt = healed.size
          ? `<p class="dt-note">${label('rebuilt_days', [...healed].join(', '))}</p>`
          : '';
        return `<article class="dt-inspection"><div class="dt-summary">${title}</div>${failure}${rebuilt}</article>`;
      }
      return `<details class="dt-inspection" data-report="${key}" ${index === 0 ? 'open' : ''}>
      <summary class="dt-summary">${title}${icon('chevron-down', 16)}</summary>
      ${failure}${table}
    </details>`;
    })
    .join('');
}

function preview(kind, report) {
  const cols = report.columns || [];
  const rows = report.rows || [];
  const wide = kind === 'wide';
  const tools = `<div class="dt-title"><h3>${label('preview', rows.length, cols.length)}</h3>${refreshButton()}</div>`;
  if (!rows.length) return tools + empty(wide ? 'no_wide_data' : 'no_data');
  return (
    tools +
    `<div class="table-wrap dt-scroll dt-preview" data-scroll="preview">
    <table class="data-table">
      <thead><tr><th scope="col">#</th>${cols.map((col) => `<th scope="col">${esc(col)}</th>`).join('')}</tr></thead>
      <tbody>${rows
        .map((r, i) => {
          const values = wide ? r : r.rawValues;
          const cells = values.map(
            (v) => `<td>${v == null ? '<span class="dt-null">NULL</span>' : esc(v)}</td>`
          );
          return `<tr><th scope="row">${count(wide ? i + 1 : r.rowNumber)}</th>${cells.join('')}</tr>`;
        })
        .join('')}</tbody>
    </table></div>`
  );
}

function refreshButton() {
  return `<button type="button" class="btn ghost sm" data-detail-refresh>${icon('refresh', 15)}${esc(t('web.btn.refresh'))}</button>`;
}

function sqlSection(title, sql, schema, token) {
  return `<div class="dt-title">
    <h3>${label(title)}</h3>
    <div class="dt-actions">
      ${refreshButton()}
      ${token ? `<button type="button" class="btn sm" data-create-destination="${esc(token)}">${esc(t('web.workspace.createTarget'))}</button>` : ''}
      ${schema ? `<button type="button" class="btn sm ghost" id="btn-dl-ddl">${icon('download', 15)}${esc(t('web.btn.download_sql'))}</button>` : ''}
      <button type="button" class="btn sm" id="${schema ? 'btn-cp-ddl' : 'btn-w-copy'}" data-detail-copy>${icon('copy', 15)}${label('copy')}</button>
    </div>
  </div>
  <pre class="code-block dt-sql" data-scroll="sql"><code>${esc(sql)}</code></pre>`;
}

function schema(report) {
  const cols = report.schema?.columns || [];
  return (
    (report.dorisDdl || report.ddl ? sqlSection('ddl', report.dorisDdl || report.ddl, true, report.creationToken) : refreshButton()) +
    (report.inputColumns?.length ? '<p class="dt-note">' + esc(pluginText('input')) + ' · ' +
      esc(report.inputColumns.join(', ')) + '</p><p class="dt-note">' + esc(pluginText('output')) + ' · ' +
      esc((report.outputColumns || cols.map(c => c.name)).join(', ')) + '</p>' : '') +
    `<div class="dt-fingerprint"><span>${label('fingerprint')}</span><code>${value(report.schema?.fingerprint)}</code></div>
    <div class="table-wrap dt-scroll" data-scroll="schema">
      <table class="data-table dt-schema">
        <thead><tr>${['column', 'native', 'canonical', 'nullable'].map((key) => `<th scope="col">${label(key)}</th>`).join('')}</tr></thead>
        <tbody>${cols
          .map(
            (col) => `<tr>
          <th scope="row">${esc(col.name)}${col.isPrimaryKey ? `<span class="dt-pk">${label('primary_key')}</span>` : ''}</th>
          <td>${esc(col.nativeType)}</td><td>${esc(col.canonicalType)}</td>
          <td>${label(col.nullable ? 'yes' : 'no')}</td>
        </tr>`
          )
          .join('')}</tbody>
      </table></div>`
  );
}

function endpoint(kind, row, tab) {
  const name = encodeURIComponent(row.name);
  if (tab === 'runs')
    return kind === 'wide'
      ? `/api/history/wide-tables?name=${name}&limit=100`
      : `/api/history/sync?table=${name}&limit=100`;
  if (tab === 'inspections') return `/api/history/inspect?table=${name}&limit=100`;
  const base = `/api/${kind === 'wide' ? 'wide-tables' : 'tables'}/${name}`;
  if (tab === 'preview') return `${base}/preview?limit=20`;
  return `${base}/${tab === 'schema' ? 'describe' : 'ddl'}`;
}

function renderContent(kind, row, tab, report) {
  switch (tab) {
    case 'runs':
      return history(kind, row, report);
    case 'inspections':
      return inspections(report, row);
    case 'preview':
      return preview(kind, report);
    case 'schema':
      return schema(report);
    case 'sql':
      return sqlSection(
        row.kind === 'AsyncMv' ? 'mv_ddl' : 'script',
        report.ddl || row.querySql || '',
        false
      );
  }
}

async function copySql(code) {
  try {
    await navigator.clipboard.writeText(code.textContent);
    toast(t('web.details.copied'), 'ok');
  } catch {
    // Clipboard API may be unavailable over intranet HTTP. Keep a manual path.
    window.getSelection()?.selectAllChildren(code);
    toast(t('web.details.manual_copy'), 'info');
  }
}

function downloadSql(name, code) {
  const link = document.createElement('a');
  link.href = URL.createObjectURL(new Blob([code.textContent], { type: 'text/sql;charset=utf-8' }));
  link.download = `${name}.doris.sql`;
  link.click();
  setTimeout(() => URL.revokeObjectURL(link.href), 1000);
}

function createView(body, kind, row, tab) {
  body.innerHTML = `<div class="dt-feedback" role="status" hidden></div>
    <div class="dt-content"><div class="empty">${label('loading')}</div></div>`;
  const view = {
    kind,
    name: row.name,
    tab,
    lang: state.lang,
    row,
    content: body.querySelector('.dt-content'),
    feedback: body.querySelector('.dt-feedback'),
    lastHtml: '',
    pending: null,
    // W3 feature tabs (mapping / recovery) are mounted once into their own container.
    // Ordinary polling refreshes must not recreate them and discard an operator's draft.
    module: null,
    moduleStage: 'idle',
  };
  body.onclick = (e) => {
    const button = e.target.closest('button');
    if (!button || !isActive(view)) return;
    const code = view.content.querySelector('.dt-sql code');
    if (button.dataset.createDestination) {
      const token=button.dataset.createDestination;
      const target=[view.row.targetName || state.overview.dorisDatabase,view.row.targetTable].join('.');
      confirmAction({title:t('web.workspace.createTarget'),message:t('web.workspace.createNote',target),danger:true}).then(async yes=>{
        if(!yes || !isActive(view) || !button.isConnected) return;
        button.disabled=true;
        try {
          await api('/api/tables/'+encodeURIComponent(view.name)+'/create-target',{method:'POST',
            headers:{'X-LetheWake-Editor':'1'},body:JSON.stringify({token,confirmed:true})});
          toast(t('web.workspace.created'),'ok');
        } catch (e) {
          const failure = e.data?.failure ?? e.data;
          const code = e.data?.code ?? e.message;
          const reason = (failure?.reasonKey && state.messages[failure.reasonKey]) ||
            state.messages['web.workspace.' + e.message] || state.messages['web.database.' + e.message] ||
            explainFailure(e.message);
          const next = failure?.nextStepKey && state.messages[failure.nextStepKey];
          toast([reason, next].filter(Boolean).join(' '), 'error');
          if (isActive(view) && [
            'creation_token_expired', 'creation_token_invalid', 'creation_token_replayed',
            'creation_target_mismatch', 'config_version_conflict',
          ].includes(code)) {
            // The approval is bound to the DDL/config snapshot and has a server-side lifetime.
            // Fetch a fresh description so the operator has to confirm with a new token.
            view.explicitRead = true;
            void renderDetailTab(kind, view.row, tab, { force: true });
          }
        }
        finally { button.disabled=false; }
      });
    } else if (button.dataset.scriptId) {
      void reviewScript(view, button.dataset.scriptId);
    } else if (button.hasAttribute('data-detail-refresh')) {
      view.explicitRead = true;
      renderDetailTab(kind, view.row, tab, { force: true });
    } else if (button.hasAttribute('data-detail-copy') && code) {
      copySql(code);
    } else if (button.id === 'btn-dl-ddl' && code) {
      downloadSql(view.name, code);
    } else if (button.dataset.diffHealDay) {
      window.dispatchEvent(
        new CustomEvent('heal-day', {
          detail: { name: view.name, day: button.dataset.diffHealDay },
        })
      );
    }
  };
  return view;
}

function replaceContent(view, html) {
  if (view.lastHtml === html) return;
  const { content } = view;
  const focus = content.contains(document.activeElement) ? document.activeElement : null;
  const report = focus?.closest('[data-report]')?.dataset.report;
  const scroll = new Map(
    [...content.querySelectorAll('[data-scroll]')].map((el) => [
      el.dataset.scroll,
      [el.scrollLeft, el.scrollTop],
    ])
  );
  const open = new Map(
    [...content.querySelectorAll('[data-report]')].map((el) => [el.dataset.report, el.open])
  );
  const first = content.querySelector('.dt-inspection')?.dataset.report;
  const technicalOpen = content.querySelector('.technical')?.open;
  content.innerHTML = html;
  if (technicalOpen && content.querySelector('.technical')) content.querySelector('.technical').open = true;
  if (first !== content.querySelector('.dt-inspection')?.dataset.report) open.clear();
  view.lastHtml = html;
  for (const item of content.querySelectorAll('[data-report]')) {
    const key = item.dataset.report;
    if (open.has(key)) item.open = open.get(key);
    if (report !== key) continue;
    const day = focus?.dataset.diffHealDay;
    const button =
      day && [...item.querySelectorAll('[data-diff-heal-day]')].find((b) => b.dataset.diffHealDay === day);
    (button || item.querySelector('summary')).focus({ preventScroll: true });
  }
  for (const el of content.querySelectorAll('[data-scroll]')) {
    const position = scroll.get(el.dataset.scroll);
    if (position) [el.scrollLeft, el.scrollTop] = position;
  }
  if (focus?.hasAttribute('data-detail-refresh')) {
    content.querySelector('[data-detail-refresh]')?.focus({ preventScroll: true });
  }
}

let current;
function isActive(view) {
  const { page, name, tab } = state.route;
  return (
    current === view &&
    view.content.isConnected &&
    view.lang === state.lang &&
    page === view.kind &&
    same(name, view.name) &&
    tab === view.tab
  );
}

function disposeView(view) {
  view.pending?.abort();
  try {
    view.module?.dispose?.();
  } catch {
    // Cleanup of an optional module must never break navigation.
  }
  view.module = null;
}

// Only these tabs are owned by optional W3 packages. They are imported lazily so an
// older host or a partial integration degrades to a message instead of a blank page.
const moduleTabs = {
  audit: {
    load: () => import('./audit.js'),
    render: 'renderAudit',
    missing: 'web.audit.failed',
    failed: 'web.audit.failed',
  },
  replica: {
    load: () => import('./replica.js').catch(() => null),
    render: 'renderReplicaPanel',
    missing: 'web.replica.unavailable',
    failed: 'web.replica.failed',
  },
  mapping: {
    load: () => import('./mapping.js').catch(() => null),
    render: 'renderMappingPanel',
    missing: 'web.ui.mappingUnavailable',
    failed: 'web.ui.mappingFailed',
  },
  recovery: {
    load: () => import('./recovery.js').catch(() => null),
    render: 'renderRecoveryPanel',
    missing: 'web.ui.recoveryUnavailable',
    failed: 'web.ui.recoveryFailed',
  },
};

function takeCarry(projectName, tableName) {
  const carry = state.w3Carry;
  if (!carry?.context) return null;
  const fresh = Date.now() - (carry.createdAt || 0) <= 10 * 60 * 1000;
  const project = projectName || state.overview?.projectName || state.config?.projectName || '';
  const sameProject = !project || !carry.context.projectName || same(project, carry.context.projectName);
  if (!fresh || !sameProject || !same(carry.context.tableName, tableName)) return null;
  state.w3Carry = null;
  return carry.context;
}

async function mountModuleTab(view, row, tab) {
  const spec = moduleTabs[tab];
  view.moduleStage = 'loading';
  view.requested = true;
  view.content.setAttribute('aria-busy', 'true');
  view.feedback.hidden = true;
  view.content.innerHTML = `<div class="empty">${label('loading')}</div>`;
  const mod = await spec.load();
  // A late import must never paint over a new project, table, tab or language.
  if (!isActive(view) || view.moduleStage !== 'loading') return;
  const render = mod && mod[spec.render];
  const unavailable = typeof render !== 'function';
  try {
    if (unavailable) throw new Error('module_unavailable');
    const projectName = state.overview?.projectName || state.config?.projectName || '';
    const carry = takeCarry(projectName, row.name);
    const context = {
      tableName: row.name,
      projectName,
      pipelineId: row.pipelineId ?? carry?.pipelineId ?? null,
      mappingHash: row.mappingHash ?? carry?.mappingHash ?? null,
      targetKey: carry?.targetKey ?? null,
      configVersion: state.overview?.configVersion ?? state.config?.configVersion ?? null,
      catalogVersion: state.catalog?.catalogVersion ?? null,
      checkedAtUtc: carry?.checkedAtUtc ?? null,
      traceId: carry?.traceId ?? null,
      operation: carry?.operation ?? null,
      origin: carry ? 'preflight' : null,
    };
    const options = { ...context, context: carry || null };
    if (tab === 'mapping') {
      // W3-05 mapping panel can ask for the recovery tab or the preflight drawer.
      // Keep one implementation of preflight (app.js owns its callbacks) by forwarding it.
      options.onJump = (section, info) => {
        const name = info?.tableName || row.name;
        if (!same(name, row.name)) return;
        if (section === 'recovery') {
          state.w3Carry = { context: { ...context, tableName: row.name, origin: 'mapping' }, createdAt: Date.now() };
          window.location.hash = '#table/' + encodeURIComponent(row.name) + '/recovery';
        } else if (section === 'preflight') {
          window.dispatchEvent(new CustomEvent('open-w3-preflight', { detail: { tableName: row.name } }));
        }
      };
      options.onNavigate = options.onJump;
      options.onSaved = () => window.dispatchEvent(new Event('refresh-request'));
    }
    view.module = render(view.content, options);
    view.moduleStage = 'mounted';
    view.lastHtml = '';
  } catch (error) {
    if (!isActive(view) || view.moduleStage !== 'loading') return;
    view.moduleStage = 'failed';
    const message = unavailable ? t(spec.missing) : t(spec.failed);
    view.content.innerHTML = `<div class="empty">${esc(message)}</div>`;
    view.feedback.innerHTML = `${icon('alert', 16)}<span>${esc(message)}${unavailable ? '' : ' · ' + esc(error?.message || '')}</span>
      <button type="button" class="btn sm" data-detail-refresh>${label('retry')}</button>`;
    view.feedback.hidden = false;
  } finally {
    if (isActive(view)) view.content.removeAttribute('aria-busy');
  }
}

export async function renderDetailTab(kind, row, tab, { force = false } = {}) {
  const body = document.getElementById('detail-body');
  if (!body) return;
  if (!current || !isActive(current) || !body.contains(current.content)) {
    if (current) disposeView(current);
    current = createView(body, kind, row, tab);
  }
  const view = current;
  view.row = row;
  if (kind === 'table' && Object.hasOwn(moduleTabs, tab)) {
    if (view.moduleStage === 'mounted' || view.moduleStage === 'loading') return;
    if (view.moduleStage === 'failed' && !force) return;
    await mountModuleTab(view, row, tab);
    return;
  }
  const historyTab = tab === 'runs' || tab === 'inspections';
  // History is cheap to poll. Only fetch live source rows, metadata and DDL on
  // entering their tab or on explicit refresh. A superseded response must not paint.
  if (!force && (view.pending || (!historyTab && view.requested))) return;
  view.pending?.abort();
  const controller = new AbortController();
  view.pending = controller;
  view.requested = true;
  view.content.setAttribute('aria-busy', 'true');
  try {
    const reason = !historyTab && (kind === 'table' ? actionReason(row, tab === 'schema' ? 'describe' : 'preview')
      : wideReason(row, tab === 'sql' ? 'wide-deploy' : 'wide-run'));
    if (reason) throw new Error(reason);
    if (kind === 'wide' && tab === 'preview' && row.kind === 'AsyncMv' && !row.latestRun && !view.explicitRead) {
      replaceContent(view, `<div class="init-help"><span>${esc(flow('deployHint'))}</span>
        <a class="text-link" href="#wide/${encodeURIComponent(row.name)}/sql">${esc(flow('definition'))}${icon('arrow-right', 14)}</a>
        ${refreshButton()}</div>`);
      view.feedback.hidden = true;
      return;
    }
    // The header and history must describe the same snapshot.
    const data = tab === 'inspections' && same(state.inspectedTable, row.name)
      ? state.tableInspections
      : await api(endpoint(kind, row, tab), { signal: controller.signal, headers: tab === 'schema' ? {'X-LetheWake-Editor':'1'} : {} });
    if (!isActive(view) || controller.signal.aborted) return;
    replaceContent(view, renderContent(kind, view.row, tab, data));
    view.feedback.hidden = true;
  } catch (err) {
    if (!isActive(view) || controller.signal.aborted) return;
    if (!view.lastHtml) view.content.replaceChildren();
    view.feedback.innerHTML = `${icon('alert', 16)}<span>${view.lastHtml ? label('refresh_failed') + ' · ' : ''}${esc(err.message)}</span>
      <button type="button" class="btn sm" data-detail-refresh>${label('retry')}</button>`;
    view.feedback.hidden = false;
  } finally {
    if (view.pending === controller) {
      view.pending = null;
      view.content.removeAttribute('aria-busy');
    }
  }
}
