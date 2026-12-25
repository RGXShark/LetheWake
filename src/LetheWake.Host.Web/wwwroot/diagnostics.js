import { api, esc, fmtNumber, fmtTime, toast, t } from './ui.js';
import { icon } from './visuals.js';

const STAGE_KEYS = {
  Read: 'read',
  Encode: 'encode',
  Compress: 'compress',
  Upload: 'upload',
  Confirm: 'confirm',
  QueryState: 'query_state',
  Persist: 'persist',
};

const EVENT_STAGE_KEYS = {
  Unspecified: 'unspecified',
  Read: 'read',
  ChannelWait: 'channel_wait',
  Encode: 'encode',
  Compress: 'compress',
  Request: 'request',
  Redirect: 'redirect',
  Response: 'response',
  Parse: 'parse',
  QueryState: 'query_state',
  QueryHistory: 'query_history',
  Validate: 'validate',
  Persist: 'persist',
};

const LIMIT_DEFAULTS = {
  maxRuns: '50',
  maxEvents: '200',
  maxBytes: '1048576',
  timeoutMs: '5000',
};

const activePanels = new WeakMap();
let activeDrawer = null;
let drawerSequence = 0;

const stageKey = (stage) => STAGE_KEYS[stage] || String(stage || '').toLowerCase();
const eventStageKey = (stage) => EVENT_STAGE_KEYS[stage] || String(stage || '').toLowerCase();
const asText = (value) => (value == null || value === '' ? '—' : String(value));
const finite = (value) => value != null && Number.isFinite(Number(value));
const fmtMs = (value) => (finite(value) ? `${fmtNumber(Number(value))} ms` : '—');
const stageLabel = (stage) => t(`w3.diagnostics.stage.${stageKey(stage)}`);
const eventStageLabel = (stage) => {
  const key = `w3.diagnostics.eventStage.${eventStageKey(stage)}`;
  const label = t(key);
  return label === key ? String(stage ?? '—') : label;
};
const isFailure = (event) =>
  (event.errorCategory && event.errorCategory !== 'None') || Boolean(event.errorCode);

function errorText(error) {
  return (error && (error.data?.code || error.data?.error || error.message)) || String(error || '');
}

function mapExportError(error) {
  const code = errorText(error);
  if (code.includes('diagnostics_export_busy')) return t('w3.diagnostics.export.busy');
  if (code.includes('diagnostics_export_timeout')) return t('w3.diagnostics.export.timeout');
  if (code.includes('max_bytes_too_small')) return t('w3.diagnostics.export.tooSmall');
  if (code.includes('diagnostics_invalid_limits') || code.includes('diagnostics_invalid_json')) {
    return t('w3.diagnostics.export.limitsInvalid');
  }
  return code || t('w3.diagnostics.none');
}

function compressionLabel(kind) {
  if (!kind) return '—';
  const key = `w3.diagnostics.compression.${String(kind).toLowerCase()}`;
  const label = t(key);
  return label === key ? String(kind) : label;
}

function statusOf(run) {
  if (run.running) return ['running', t('w3.diagnostics.status.running'), 'status-running'];
  if (run.succeeded) return ['succeeded', t('w3.diagnostics.status.succeeded'), 'status-ok'];
  return ['failed', t('w3.diagnostics.status.failed'), 'status-fail'];
}

function statusBadge(run) {
  const [kind, label, glyph] = statusOf(run);
  return `<span class="diag-badge diag-status-${esc(kind)}">${icon(glyph, 14)}${esc(label)}</span>`;
}

function firstErrorBadge(run, compact = false) {
  if (!run.firstErrorCode) return '';
  return `<span class="diag-badge diag-first-error-badge" data-diag-first-error>${icon('alert', 13)}${esc(
    compact ? run.firstErrorCode : t('w3.diagnostics.firstErrorBadge')
  )}${compact ? '' : ` · <code>${esc(run.firstErrorCode)}</code>`}</span>`;
}

function renderStageTable(stages) {
  const rows = (Array.isArray(stages) ? stages : [])
    .map((stage) => {
      const key = stageKey(stage.stage);
      const name = stageLabel(stage.stage);
      const collected = stage.collected === true && Number(stage.sampleCount) > 0;
      if (!collected) {
        return `<tr data-diag-stage="${esc(key)}" data-collected="false"><th scope="row">${esc(name)}</th>
          <td colspan="7" class="diag-not-collected">${esc(t('w3.diagnostics.notCollected'))}</td></tr>`;
      }
      const method = stage.methodology || 'nearest_rank';
      const methodLabel = method === 'nearest_rank' ? t('w3.diagnostics.methodologyNearestRank') : method;
      return `<tr data-diag-stage="${esc(key)}" data-collected="true">
        <th scope="row">${esc(name)}</th>
        <td class="diag-num">${esc(fmtNumber(stage.sampleCount))}</td>
        <td class="diag-num" data-diag-p50>${esc(fmtMs(stage.p50Ms))}</td>
        <td class="diag-num">${esc(fmtMs(stage.p95Ms))}</td>
        <td class="diag-num">${esc(fmtMs(stage.p99Ms))}</td>
        <td class="diag-num">${esc(fmtMs(stage.totalDurationMs))}</td>
        <td class="diag-stage-meta"><span class="diag-chip">${esc(methodLabel)}</span>
          <span>${esc(t('w3.diagnostics.window'))} ${esc(fmtTime(stage.windowStartUtc))} → ${esc(
            fmtTime(stage.windowEndUtc)
          )}</span></td>
      </tr>`;
    })
    .join('');

  return `<section class="diag-card" data-diag-stages>
    <div class="diag-card-head">
      <h3>${icon('activity', 16)}${esc(t('w3.diagnostics.stageBreakdown'))}</h3>
      <span class="diag-muted-inline">${esc(t('w3.diagnostics.methodologyNearestRank'))}</span>
    </div>
    <p class="diag-note">${esc(t('w3.diagnostics.stageNote'))} ${esc(t('w3.diagnostics.stageNoteShort'))}</p>
    <div class="diag-table-wrap">
      <table class="diag-table diag-stage-table">
        <thead><tr>
          <th scope="col">${esc(t('w3.diagnostics.eventStage'))}</th>
          <th scope="col" class="diag-num">${esc(t('w3.diagnostics.sampleCount'))}</th>
          <th scope="col" class="diag-num">${esc(t('w3.diagnostics.p50'))}</th>
          <th scope="col" class="diag-num">${esc(t('w3.diagnostics.p95'))}</th>
          <th scope="col" class="diag-num">${esc(t('w3.diagnostics.p99'))}</th>
          <th scope="col" class="diag-num">${esc(t('w3.diagnostics.totalDuration'))}</th>
          <th scope="col">${esc(t('w3.diagnostics.methodology'))} / ${esc(t('w3.diagnostics.window'))}</th>
        </tr></thead>
        <tbody>${rows}</tbody>
      </table>
    </div>
  </section>`;
}

function renderMetrics(metrics) {
  if (!metrics) return '';
  const buffers = metrics.buffers || {};
  const bufferCells = [
    ['w3.diagnostics.bufferStats', 'retainedRuns'],
    ['w3.diagnostics.droppedEvents', 'droppedEvents'],
  ];
  return `<section class="diag-card diag-metrics" data-diag-metrics>
    <div class="diag-card-head">
      <h3>${icon('sync', 16)}${esc(t('w3.diagnostics.metricsTitle'))}</h3>
      <span class="diag-chip">${esc(metrics.projectName || ctxProjectName(metrics))}</span>
    </div>
    <p class="diag-note">${esc(t('w3.diagnostics.metricsNote'))}</p>
    <div class="diag-fact-grid">
      ${metricFact(t('w3.diagnostics.totalRuns'), fmtNumber(metrics.totalRuns))}
      ${metricFact(t('w3.diagnostics.status.succeeded'), fmtNumber(metrics.succeededRuns))}
      ${metricFact(t('w3.diagnostics.status.failed'), fmtNumber(metrics.failedRuns))}
      ${metricFact(t('w3.diagnostics.batchesAttempted'), fmtNumber(metrics.batchesAttempted))}
      ${metricFact(t('w3.diagnostics.batchesVerified'), fmtNumber(metrics.batchesVerified))}
      ${metricFact(t('w3.diagnostics.retries'), fmtNumber(metrics.retries))}
      ${metricFact(t('w3.diagnostics.rawBytes'), fmtNumber(metrics.rawBytes))}
      ${metricFact(t('w3.diagnostics.compressedBytes'), fmtNumber(metrics.compressedBytes))}
      ${metricFact(t('w3.diagnostics.rowsRead'), fmtNumber(metrics.rowsRead))}
      ${metricFact(t('w3.diagnostics.rowsLoaded'), fmtNumber(metrics.rowsLoaded))}
    </div>
    <div class="diag-window-line">${esc(t('w3.diagnostics.window'))}: ${esc(fmtTime(metrics.windowStartUtc))} → ${esc(
      fmtTime(metrics.windowEndUtc)
    )} · ${esc(t('w3.diagnostics.methodologyNearestRank'))}</div>
    ${renderStageTable(metrics.stageSummaries)}
    <div class="diag-buffer-line">
      ${bufferCells.map(([labelKey, field]) => `<span>${esc(t(labelKey))}: ${esc(fmtNumber(buffers[field] ?? 0))}</span>`).join('')}
      <span>${esc(t('w3.diagnostics.retention'))}</span>
    </div>
  </section>`;
}

function ctxProjectName(metrics) {
  return metrics.projectName || '';
}

function metricFact(label, value) {
  return `<div class="diag-fact"><span>${esc(label)}</span><strong>${esc(value)}</strong></div>`;
}

function stagePills(run) {
  const parts = (Array.isArray(run.stageSummaries) ? run.stageSummaries : [])
    .filter((stage) => stage.collected === true && Number(stage.sampleCount) > 0 && finite(stage.p50Ms))
    .map((stage) => `<span class="diag-chip">${esc(stageLabel(stage.stage))} P50 ${esc(fmtMs(stage.p50Ms))}</span>`);
  return parts.length ? `<div class="diag-stage-pills">${parts.join('')}</div>` : '';
}

function renderRunList(data) {
  const runs = Array.isArray(data?.runs) ? data.runs : [];
  if (!runs.length) {
    return `<div class="diag-empty" data-diag-run-list>${icon('activity', 22)}<p>${esc(t('w3.diagnostics.empty'))}</p></div>`;
  }
  const cards = runs
    .map((run) => {
      const wall = fmtMs(run.wallClockMs);
      const first = run.firstErrorCode
        ? firstErrorBadge(run)
        : `<span class="diag-muted-inline">${esc(t('w3.diagnostics.noFirstError'))}</span>`;
      return `<article class="diag-run-card" data-diag-run-card="${esc(run.runId)}">
        <div class="diag-run-top">
          <div class="diag-run-identity">
            <strong class="diag-run-table">${esc(asText(run.tableName))}</strong>
            <code class="diag-run-id">${esc(run.runId)}</code>
          </div>
          <div class="diag-run-badges">${statusBadge(run)}${first}</div>
        </div>
        <div class="diag-run-facts">
          <span>${esc(t('w3.diagnostics.startedAt'))} ${esc(fmtTime(run.startedAtUtc))}</span>
          <span>${esc(t('w3.diagnostics.wallClock'))} ${esc(wall)}</span>
          <span>${esc(t('w3.diagnostics.effectiveCompression'))} ${esc(compressionLabel(run.effectiveCompression))}</span>
          <span>${esc(t('w3.diagnostics.batchesAttempted'))}/${esc(t('w3.diagnostics.batchesVerified'))} ${esc(
            fmtNumber(run.batchesAttempted)
          )}/${esc(fmtNumber(run.batchesVerified))}</span>
          <span>${esc(t('w3.diagnostics.retries'))} ${esc(fmtNumber(run.retries))}</span>
        </div>
        ${stagePills(run)}
        <div class="diag-run-bottom">
          <span class="diag-muted-inline">${esc(t('w3.diagnostics.droppedEvents'))}: ${esc(fmtNumber(run.droppedEvents))} · ${esc(
            t('w3.diagnostics.events')
          )}: ${esc(fmtNumber(run.eventCount))}</span>
          <button type="button" class="btn ghost diag-btn" data-diag-run="${esc(run.runId)}">${icon('arrow-right', 14)}${esc(
            t('w3.diagnostics.viewRun')
          )}</button>
        </div>
      </article>`;
    })
    .join('');
  return `<section class="diag-runs" data-diag-run-list>
    <div class="diag-card-head"><h3>${icon('tasks', 16)}${esc(t('w3.diagnostics.runsTitle'))}</h3>
      <span class="diag-muted-inline">${esc(t('w3.diagnostics.runsCount', runs.length))}</span></div>
    ${cards}
  </section>`;
}

function renderFirstError(run) {
  if (!run.firstErrorCode && !run.firstErrorCategory && !run.firstErrorSummary && !run.firstErrorAtUtc) {
    return `<section class="diag-card diag-first-clear" data-diag-first-error-card>
      <div class="diag-card-head"><h3>${icon('check', 16)}${esc(t('w3.diagnostics.firstError'))}</h3></div>
      <p class="diag-muted-inline">${esc(t('w3.diagnostics.noFirstError'))}</p></section>`;
  }
  const suggestions = (Array.isArray(run.suggestionCodes) ? run.suggestionCodes : [])
    .map((code) => `<li>${esc(t(`w3.diagnostics.suggestion.${code}`))}</li>`)
    .join('');
  return `<section class="diag-card diag-first-error-card" data-diag-first-error-card>
    <div class="diag-card-head">
      <h3>${icon('alert', 16)}${esc(t('w3.diagnostics.firstError'))}</h3>
      ${firstErrorBadge(run)}
    </div>
    <div class="diag-error-grid">
      ${firstFact(t('w3.diagnostics.errorCode'), run.firstErrorCode ? `<code>${esc(run.firstErrorCode)}</code>` : '—')}
      ${firstFact(t('w3.diagnostics.firstErrorCategory'), esc(asText(run.firstErrorCategory)))}
      ${firstFact(t('w3.diagnostics.firstErrorAt'), esc(fmtTime(run.firstErrorAtUtc)))}
      ${firstFact(t('w3.diagnostics.firstErrorSummary'), esc(asText(run.firstErrorSummary)))}
    </div>
    <div class="diag-suggestions">
      <h4>${esc(t('w3.diagnostics.suggestions'))}</h4>
      ${suggestions ? `<ul>${suggestions}</ul>` : `<p class="diag-muted-inline">${esc(t('w3.diagnostics.noSuggestions'))}</p>`}
    </div>
  </section>`;
}

function firstFact(label, htmlValue) {
  return `<div class="diag-fact diag-fact-wide"><span>${esc(label)}</span><strong>${htmlValue}</strong></div>`;
}

function renderSummaryFacts(run, tableName, capturedAt) {
  const seconds = finite(run.wallClockMs) && Number(run.wallClockMs) > 0 ? Number(run.wallClockMs) / 1000 : null;
  const rowBasis = Number(run.rowsLoaded) > 0 ? Number(run.rowsLoaded) : Number(run.rowsRead);
  const rowRate = seconds && finite(rowBasis) && rowBasis >= 0 ? rowBasis / seconds : null;
  const byteRate = seconds && finite(run.rawBytes) ? Number(run.rawBytes) / seconds : null;
  const trailing = (rowRate == null ? '—' : fmtNumber(Math.round(rowRate))) + ' ' + t('w3.diagnostics.rowsPerSecond') +
    ' · ' + (byteRate == null ? '—' : fmtNumber(Math.round(byteRate))) + ' ' + t('w3.diagnostics.bytesPerSecond');
  const degraded = run.compressionDegradedReason
    ? `<div class="diag-degraded"><span>${esc(t('w3.diagnostics.compressionDegraded'))}</span><code>${esc(
        run.compressionDegradedReason
      )}</code></div>`
    : '';
  return `<section class="diag-card diag-summary" data-diag-summary>
    <div class="diag-card-head"><h3>${icon('logs', 16)}${esc(asText(run.tableName))}</h3>${statusBadge(run)}</div>
    <div class="diag-run-identity"><code class="diag-run-id">${esc(run.runId)}</code></div>
    <div class="diag-fact-grid">
      ${metricFact(t('w3.diagnostics.project'), asText(run.projectName))}
      ${metricFact(t('w3.diagnostics.table'), asText(run.tableName))}
      ${metricFact(t('w3.diagnostics.mode'), asText(run.mode))}
      ${metricFact(t('w3.diagnostics.startedAt'), fmtTime(run.startedAtUtc))}
      ${metricFact(t('w3.diagnostics.finishedAt'), fmtTime(run.finishedAtUtc))}
      ${metricFact(t('w3.diagnostics.wallClock'), fmtMs(run.wallClockMs))}
      ${metricFact(t('w3.diagnostics.throughput'), trailing)}
      ${metricFact(t('w3.diagnostics.rawBytes'), fmtNumber(run.rawBytes))}
      ${metricFact(t('w3.diagnostics.compressedBytes'), fmtNumber(run.compressedBytes))}
      ${metricFact(t('w3.diagnostics.rowsRead'), fmtNumber(run.rowsRead))}
      ${metricFact(t('w3.diagnostics.rowsLoaded'), fmtNumber(run.rowsLoaded))}
      ${metricFact(t('w3.diagnostics.batchesAttempted'), fmtNumber(run.batchesAttempted))}
      ${metricFact(t('w3.diagnostics.batchesVerified'), fmtNumber(run.batchesVerified))}
      ${metricFact(t('w3.diagnostics.retries'), fmtNumber(run.retries))}
      ${metricFact(t('w3.diagnostics.effectiveCompression'), compressionLabel(run.effectiveCompression))}
      ${metricFact(t('w3.diagnostics.compressionIntent'), asText(run.compressionIntent))}
      ${metricFact(t('w3.diagnostics.droppedEvents'), fmtNumber(run.droppedEvents))}
    </div>
    <p class="diag-note">${esc(t('w3.diagnostics.throughputHint'))}</p>
    ${degraded}
    <div class="diag-window-line">${esc(t('w3.diagnostics.window'))}: ${esc(fmtTime(run.windowStartUtc))} → ${esc(
      fmtTime(run.windowEndUtc)
    )} · ${esc(t('w3.diagnostics.methodologyNearestRank'))} · ${esc(t('w3.diagnostics.retention'))}</div>
  </section>`;
}

function orderedTimeline(run) {
  const events = Array.isArray(run.events) ? run.events.slice() : [];
  let first = null;
  if (run.firstErrorEventId) {
    first = events.find((event) => event.eventId === run.firstErrorEventId) || null;
  }
  if (!first) first = events.find(isFailure) || null;
  if (!first) return { first: null, rest: events };
  return { first, rest: events.filter((event) => event.eventId !== first.eventId) };
}

function renderEvent(event, pinned) {
  const category = event.errorCategory && event.errorCategory !== 'None' ? event.errorCategory : '';
  const attempt = event.attempt == null ? '' : `<span>${esc(t('w3.diagnostics.eventAttempt'))} ${esc(event.attempt)}</span>`;
  const duration = event.durationMs == null ? '' : `<span>${esc(t('w3.diagnostics.eventDuration'))} ${esc(
    fmtMs(event.durationMs)
  )}</span>`;
  const remote = event.remoteState
    ? `<span>${esc(t('w3.diagnostics.eventRemoteState'))} <code>${esc(event.remoteState)}</code></span>`
    : '';
  const label = event.label ? `<span>${esc(t('w3.diagnostics.eventLabel'))} <code>${esc(event.label)}</code></span>` : '';
  const transaction = event.transactionId
    ? `<span>${esc(t('w3.diagnostics.eventTransaction'))} <code>${esc(event.transactionId)}</code></span>`
    : '';
  const summary = event.summary
    ? `<div class="diag-event-summary"><span>${esc(t('w3.diagnostics.eventDetails'))}</span><code>${esc(event.summary)}</code></div>`
    : '';
  const meta = event.exceptionType || event.nodeCode || event.retryReason || event.cancelReason
    ? `<div class="diag-event-meta">${[
        event.exceptionType ? `<span>${esc(event.exceptionType)}</span>` : '',
        event.nodeCode ? `<span>${esc(t('w3.diagnostics.eventNode'))} ${esc(event.nodeCode)}</span>` : '',
        event.retryReason ? `<span>${esc(t('w3.diagnostics.eventRetry'))} ${esc(event.retryReason)}</span>` : '',
        event.cancelReason ? `<span>${esc(t('w3.diagnostics.eventCancel'))} ${esc(event.cancelReason)}</span>` : '',
      ].join('')}</div>`
    : '';
  return `<article class="diag-event${pinned ? ' diag-event-first' : ''}" data-diag-event="${esc(event.eventId)}">
    <div class="diag-event-head">
      <span class="diag-event-time">${esc(fmtTime(event.occurredAtUtc))}</span>
      <span class="diag-badge diag-event-stage">${esc(eventStageLabel(event.stage))}</span>
      ${category ? `<span class="diag-badge diag-event-category">${esc(category)}</span>` : ''}
      ${event.errorCode ? `<code class="diag-event-code">${esc(event.errorCode)}</code>` : ''}
      ${pinned ? `<span class="diag-badge diag-first-error-badge">${icon('alert', 12)}${esc(
        t('w3.diagnostics.firstErrorBadge')
      )}</span>` : ''}
    </div>
    <div class="diag-event-facts">
      <span>${esc(fmtTime(event.occurredAtUtc, true))}</span>${attempt}${duration}${remote}${label}${transaction}
    </div>
    ${summary}${meta}
  </article>`;
}

function renderTimeline(run) {
  const timeline = orderedTimeline(run);
  const dropped = Number(run.droppedEvents) || 0;
  const count = Array.isArray(run.events) ? run.events.length : 0;
  const note = dropped > 0
    ? `<p class="diag-warn-note" data-diag-dropped-events>${icon('alert', 13)}${esc(
        t('w3.diagnostics.eventsTruncated', dropped)
      )}</p>`
    : '';
  const body = count === 0
    ? `<p class="diag-muted-inline">${esc(t('w3.diagnostics.noEvents'))}</p>`
    : `<div class="diag-timeline" data-diag-timeline>
        ${timeline.first ? renderEvent(timeline.first, true) : ''}
        ${timeline.rest.map((event) => renderEvent(event, false)).join('')}
      </div>`;
  return `<section class="diag-card" data-diag-timeline-card>
    <div class="diag-card-head"><h3>${icon('clock', 16)}${esc(t('w3.diagnostics.timeline'))}</h3>
      <span class="diag-muted-inline">${esc(t('w3.diagnostics.events'))} ${esc(fmtNumber(count))}</span></div>
    ${note}${body}
  </section>`;
}

function renderDetail(run, limitInputs) {
  return `<div class="diag-detail" data-diag-detail>
    <div class="diag-back-row">
      <button type="button" class="btn ghost diag-btn" data-diag-action="back">${icon('arrow-left', 14)}${esc(
        t('w3.diagnostics.back')
      )}</button>
      <span class="diag-muted-inline">${esc(t('w3.diagnostics.runId'))}: <code>${esc(run.runId)}</code></span>
    </div>
    ${renderSummaryFacts(run, run.tableName, null)}
    ${renderFirstError(run)}
    ${renderStageTable(run.stageSummaries)}
    ${renderTimeline(run)}
    ${exportMarkup(run.tableName || '', limitInputs)}
  </div>`;
}

function exportMarkup(tableName, limitInputs) {
  return `<section class="diag-card diag-export" data-diag-export data-diag-export-table="${esc(tableName || '')}">
    <div class="diag-card-head"><h3>${icon('download', 16)}${esc(t('w3.diagnostics.export.title'))}</h3>
      <span class="diag-chip">${esc(t('w3.diagnostics.export.schema'))} 1</span></div>
    <p class="diag-note">${esc(t('w3.diagnostics.export.note'))}</p>
    <div class="diag-export-grid">
      ${limitField('maxRuns', '1', '200', '1', limitInputs)}
      ${limitField('maxEvents', '0', '5000', '1', limitInputs)}
      ${limitField('maxBytes', '1024', '8388608', '1024', limitInputs)}
      ${limitField('timeoutMs', '50', '30000', '50', limitInputs)}
    </div>
    <div class="diag-export-actions">
      <button type="button" class="btn ghost diag-btn" data-diag-action="preview">${icon('eye', 14)}<span data-diag-export-label="preview">${esc(
        t('w3.diagnostics.export.preview')
      )}</span></button>
      <button type="button" class="btn primary diag-btn" data-diag-action="download">${icon('download', 14)}<span data-diag-export-label="download">${esc(
        t('w3.diagnostics.export.download')
      )}</span></button>
    </div>
    <div class="diag-export-error" data-diag-export-error role="alert" hidden></div>
    <div class="diag-export-status" data-diag-export-status aria-live="polite"></div>
    <div data-diag-preview hidden></div>
  </section>`;
}

function limitField(name, min, max, step, limitInputs) {
  const labels = {
    maxRuns: 'w3.diagnostics.export.maxRuns',
    maxEvents: 'w3.diagnostics.export.maxEvents',
    maxBytes: 'w3.diagnostics.export.maxBytes',
    timeoutMs: 'w3.diagnostics.export.timeoutMs',
  };
  return `<label class="diag-limit-field"><span>${esc(t(labels[name]))}</span>
    <input type="number" inputmode="numeric" min="${min}" max="${max}" step="${step}" data-diag-limit="${name}" value="${esc(
      limitInputs?.[name] ?? LIMIT_DEFAULTS[name]
    )}"></label>`;
}

function listMarkup(data, metrics, limitInputs) {
  return `<div class="diag-list-view" data-diag-list-view>
    ${renderMetrics(metrics)}
    ${renderRunList(data)}
    ${exportMarkup('', limitInputs)}
  </div>`;
}

export function renderDiagnosticsPanel(container, options = {}) {
  const host = typeof container === 'string' ? document.querySelector(container) : container;
  if (!host || !(host instanceof Element)) {
    throw new Error('diagnostics_panel_container_required');
  }

  const previous = activePanels.get(host);
  if (previous) previous.dispose();

  const ctx = {
    host,
    options: { ...options },
    root: document.createElement('section'),
    tableFilter: options.tableName || '',
    expectedProject: options.projectName || '',
    selectedRunId: options.runId || null,
    detail: null,
    runs: null,
    metrics: null,
    loadSeq: 0,
    exportSeq: 0,
    loadAbort: null,
    busy: new Set(),
    limitInputs: { ...LIMIT_DEFAULTS },
    preview: null,
    disposed: false,
  };

  ctx.root.className = 'diag-panel';
  ctx.root.dataset.diagRoot = '';
  ctx.root.setAttribute('aria-busy', 'true');
  ctx.root.innerHTML = `<header class="diag-panel-head">
      <div>
        <p class="diag-eyebrow">${icon('activity', 15)}<span>${esc(t('w3.common.module.diagnostics'))}</span></p>
        <h2>${esc(t('w3.diagnostics.title'))}</h2>
        <p class="diag-subtitle">${esc(t('w3.diagnostics.subtitle'))}</p>
      </div>
      <div class="diag-panel-actions">
        <span class="diag-chip diag-retention-chip" title="${esc(t('w3.diagnostics.retention'))}">process_memory_bounded</span>
        <button type="button" class="btn ghost diag-btn" data-diag-action="refresh">${icon('refresh', 14)}${esc(
          t('w3.diagnostics.refresh')
        )}</button>
      </div>
    </header>
    <p class="diag-retention">${icon('clock', 14)}${esc(t('w3.diagnostics.retention'))}</p>
    <div class="diag-error-box" data-diag-error role="alert" hidden></div>
    <div class="diag-panel-body" data-diag-body></div>`;
  host.append(ctx.root);

  const body = () => ctx.root.querySelector('[data-diag-body]');
  const errorNode = () => ctx.root.querySelector('[data-diag-error]');

  function isCurrent(sequence) {
    return !ctx.disposed && sequence === ctx.loadSeq;
  }

  function showLoadError(message) {
    const error = errorNode();
    if (!error) return;
    error.hidden = false;
    error.innerHTML = `${icon('alert', 16)}<span>${esc(message)}</span>`;
    ctx.root.setAttribute('aria-busy', 'false');
  }

  function clearLoadError() {
    const error = errorNode();
    if (!error) return;
    error.hidden = true;
    error.innerHTML = '';
  }

  function paintLoading() {
    const area = body();
    if (!area) return;
    if (!ctx.detail && !ctx.runs) {
      area.innerHTML = `<div class="diag-loading" aria-live="polite">${icon('activity', 20)}<span>${esc(
        t('w3.diagnostics.loading')
      )}</span></div>`;
    }
  }

  function projectMatches(payload) {
    return !ctx.expectedProject || !payload?.projectName || payload.projectName === ctx.expectedProject;
  }

  async function load() {
    if (ctx.disposed) return;
    const sequence = ++ctx.loadSeq;
    if (ctx.loadAbort) ctx.loadAbort.abort();
    const abort = new AbortController();
    ctx.loadAbort = abort;
    clearLoadError();
    ctx.root.setAttribute('aria-busy', 'true');
    ctx.preview = null;
    ctx.exportSeq++;
    paintLoading();
    try {
      if (ctx.selectedRunId) {
        const detail = await api(`/api/diagnostics/runs/${encodeURIComponent(ctx.selectedRunId)}`, {
          signal: abort.signal,
        });
        if (!isCurrent(sequence)) return;
        if (!projectMatches(detail)) {
          showLoadError(t('w3.diagnostics.projectMismatch'));
          return;
        }
        ctx.detail = detail;
        const area = body();
        if (area) area.innerHTML = renderDetail(detail, ctx.limitInputs);
      } else {
        const runQuery = new URLSearchParams({ limit: '50' });
        if (ctx.tableFilter) runQuery.set('table', ctx.tableFilter);
        const metricsQuery = new URLSearchParams();
        if (ctx.tableFilter) metricsQuery.set('table', ctx.tableFilter);
        const metricsUrl = '/api/diagnostics/metrics' + (metricsQuery.toString() ? `?${metricsQuery}` : '');
        const [runs, metrics] = await Promise.all([
          api(`/api/diagnostics/runs?${runQuery}`, { signal: abort.signal }),
          api(metricsUrl, { signal: abort.signal }),
        ]);
        if (!isCurrent(sequence)) return;
        if (!projectMatches(runs) || !projectMatches(metrics)) {
          showLoadError(t('w3.diagnostics.projectMismatch'));
          return;
        }
        ctx.runs = runs;
        ctx.metrics = metrics;
        ctx.detail = null;
        const area = body();
        if (area) area.innerHTML = listMarkup(runs, metrics, ctx.limitInputs);
      }
    } catch (error) {
      if (!isCurrent(sequence) || error?.name === 'AbortError') return;
      const message = errorText(error);
      if (message === 'diagnostic_run_not_found') {
        ctx.detail = null;
        const area = body();
        if (area) {
          area.innerHTML = `<div class="diag-empty diag-not-found">${icon('alert', 22)}<p>${esc(
            t('w3.diagnostics.notFound')
          )}</p><button type="button" class="btn ghost diag-btn" data-diag-action="back">${icon('arrow-left', 14)}${esc(
            t('w3.diagnostics.back')
          )}</button></div>`;
        }
      } else {
        showLoadError(t('w3.diagnostics.loadError', message));
      }
    } finally {
      if (isCurrent(sequence)) {
        ctx.root.setAttribute('aria-busy', 'false');
        syncExportControls();
      }
    }
  }

  function selectRun(runId) {
    ctx.selectedRunId = runId;
    ctx.detail = null;
    ctx.preview = null;
    ctx.exportSeq++;
    if (typeof ctx.options.onRunChange === 'function') {
      try {
        ctx.options.onRunChange(runId);
      } catch {
        // Optional host callback must not break diagnostics rendering.
      }
    }
    void load();
  }

  function exportTargetTable() {
    return ctx.detail?.tableName || ctx.tableFilter || '';
  }

  function readLimits() {
    const parsed = {};
    for (const name of Object.keys(LIMIT_DEFAULTS)) {
      const raw = String(ctx.limitInputs[name] ?? '').trim();
      const value = Number(raw);
      if (!Number.isInteger(value)) return null;
      parsed[name] = value;
    }
    if (parsed.maxRuns < 1 || parsed.maxRuns > 200) return null;
    if (parsed.maxEvents < 0 || parsed.maxEvents > 5000) return null;
    if (parsed.maxBytes < 1024 || parsed.maxBytes > 8388608) return null;
    if (parsed.timeoutMs < 50 || parsed.timeoutMs > 30000) return null;
    return parsed;
  }

  function setExportError(message) {
    const node = ctx.root.querySelector('[data-diag-export-error]');
    if (!node) return;
    if (!message) {
      node.hidden = true;
      node.textContent = '';
      return;
    }
    node.hidden = false;
    node.textContent = message;
  }

  function setExportStatus(message) {
    const node = ctx.root.querySelector('[data-diag-export-status]');
    if (node) node.textContent = message || '';
  }

  function syncExportControls() {
    const previewing = ctx.busy.has('preview');
    const downloading = ctx.busy.has('download');
    const disabled = previewing || downloading;
    for (const action of ['preview', 'download']) {
      const button = ctx.root.querySelector(`[data-diag-action="${action}"]`);
      if (!button) continue;
      button.disabled = disabled;
      const label = button.querySelector(`[data-diag-export-label="${action}"]`);
      if (label) {
        label.textContent = action === 'preview'
          ? t(previewing ? 'w3.diagnostics.export.previewing' : 'w3.diagnostics.export.preview')
          : t(downloading ? 'w3.diagnostics.export.downloading' : 'w3.diagnostics.export.download');
      }
    }
  }

  function exportPayload(limits) {
    const tableName = exportTargetTable();
    const payload = { ...limits };
    if (tableName) payload.tableName = tableName;
    return payload;
  }

  async function postExport(path, payload, signal) {
    const response = await fetch(path, {
      method: 'POST',
      cache: 'no-store',
      headers: { 'Content-Type': 'application/json', 'X-LetheWake-Format': '2' },
      body: JSON.stringify(payload),
      signal,
    });
    return response;
  }

  async function parseExportFailure(response) {
    let text = '';
    try {
      text = await response.text();
    } catch {
      // ignore body read errors; status still explains the failure
    }
    let error = null;
    try {
      const data = text ? JSON.parse(text) : null;
      if (data) {
        error = new Error(data.error || `HTTP ${response.status}`);
        error.data = data;
      }
    } catch {
      error = null;
    }
    if (error) error.status = response.status;
    return error || new Error(`HTTP ${response.status}`);
  }

  async function previewExport() {
    if (ctx.busy.has('preview') || ctx.busy.has('download')) return;
    const limits = readLimits();
    if (!limits) {
      setExportError(t('w3.diagnostics.export.limitsInvalid'));
      return;
    }
    const generation = ++ctx.exportSeq;
    ctx.busy.add('preview');
    setExportError('');
    setExportStatus('');
    syncExportControls();
    try {
      const response = await postExport('/api/diagnostics/export/preview', exportPayload(limits));
      if (!response.ok) {
        throw await parseExportFailure(response);
      }
      const text = await response.text();
      if (ctx.disposed || generation !== ctx.exportSeq) return;
      let parsed = null;
      try {
        parsed = JSON.parse(text);
      } catch {
        parsed = null;
      }
      const bytes = new TextEncoder().encode(text).length;
      ctx.preview = { text, parsed, bytes };
      paintPreview();
      setExportError('');
    } catch (error) {
      if (ctx.disposed || generation !== ctx.exportSeq) return;
      setExportError(t('w3.diagnostics.export.previewFailed', mapExportError(error)));
    } finally {
      ctx.busy.delete('preview');
      if (!ctx.disposed) syncExportControls();
    }
  }

  async function downloadExport() {
    if (ctx.busy.has('preview') || ctx.busy.has('download')) return;
    const limits = readLimits();
    if (!limits) {
      setExportError(t('w3.diagnostics.export.limitsInvalid'));
      return;
    }
    ctx.busy.add('download');
    setExportError('');
    syncExportControls();
    try {
      const response = await postExport('/api/diagnostics/export', exportPayload(limits));
      if (!response.ok) {
        throw await parseExportFailure(response);
      }
      const blob = await response.blob();
      if (ctx.disposed) return;
      const disposition = response.headers.get('Content-Disposition') || '';
      let fileName = 'lethewake-diagnostics.json';
      const match = /filename\*?=(?:UTF-8''|")?([^";]+)/i.exec(disposition);
      if (match) {
        try {
          fileName = decodeURIComponent(match[1].replace(/^"|"$/g, '').trim());
        } catch {
          fileName = match[1].replace(/^"|"$/g, '').trim();
        }
      }
      const url = URL.createObjectURL(blob);
      const anchor = document.createElement('a');
      anchor.href = url;
      anchor.download = fileName;
      anchor.style.display = 'none';
      document.body.append(anchor);
      anchor.click();
      anchor.remove();
      setTimeout(() => URL.revokeObjectURL(url), 2000);
      setExportStatus(t('w3.diagnostics.export.downloadStarted'));
      if (typeof toast === 'function') toast(t('w3.diagnostics.export.downloadStarted'), 'info');
    } catch (error) {
      if (ctx.disposed) return;
      setExportError(t('w3.diagnostics.export.downloadFailed', mapExportError(error)));
    } finally {
      ctx.busy.delete('download');
      if (!ctx.disposed) syncExportControls();
    }
  }

  function paintPreview() {
    const node = ctx.root.querySelector('[data-diag-preview]');
    if (!node) return;
    if (!ctx.preview) {
      node.hidden = true;
      node.innerHTML = '';
      return;
    }
    const preview = ctx.preview;
    const parsed = preview.parsed;
    const counts = parsed?.counts || {};
    const truncated = parsed?.truncated || {};
    const includedRuns = counts.includedRuns ?? 0;
    const includedEvents = counts.includedEvents ?? 0;
    const pretty = parsed ? JSON.stringify(parsed, null, 2) : preview.text;
    const summary = t('w3.diagnostics.export.previewReady', fmtNumber(preview.bytes), fmtNumber(includedRuns), fmtNumber(includedEvents));
    const truncation = truncated.any
      ? `<p class="diag-warn-note">${icon('alert', 13)}${esc(
          t('w3.diagnostics.export.truncated', truncated.runs ? '1' : '0', truncated.events ? '1' : '0', truncated.bytes ? '1' : '0')
        )}</p>`
      : '';
    node.hidden = false;
    node.innerHTML = `<div class="diag-preview-head"><h4>${esc(t('w3.diagnostics.export.previewTitle'))}</h4>
        ${parsed?.schemaVersion != null ? `<span class="diag-chip">schemaVersion ${esc(parsed.schemaVersion)}</span>` : ''}
        ${parsed?.generatedAtUtc ? `<span class="diag-muted-inline">${esc(t('w3.diagnostics.export.generatedAt'))} ${esc(
          fmtTime(parsed.generatedAtUtc)
        )}</span>` : ''}
      </div>
      <p class="diag-export-status" data-diag-preview-summary>${esc(summary)}</p>
      ${truncation}
      <pre class="diag-preview-json" tabindex="0" aria-label="${esc(t('w3.diagnostics.export.previewTitle'))}">${esc(pretty)}</pre>`;
  }

  function onClick(event) {
    const button = event.target.closest('button, [data-diag-run]');
    if (!button || !ctx.root.contains(button)) return;
    if (button.disabled) return;
    const action = button.dataset.diagAction;
    if (action === 'refresh') {
      void load();
      return;
    }
    if (action === 'back') {
      ctx.selectedRunId = null;
      ctx.detail = null;
      ctx.preview = null;
      ctx.exportSeq++;
      void load();
      return;
    }
    if (action === 'preview') {
      void previewExport();
      return;
    }
    if (action === 'download') {
      void downloadExport();
      return;
    }
    const runId = button.dataset.diagRun;
    if (runId) selectRun(runId);
  }

  function onInput(event) {
    const input = event.target.closest('[data-diag-limit]');
    if (!input) return;
    ctx.limitInputs[input.dataset.diagLimit] = input.value;
  }

  ctx.root.addEventListener('click', onClick);
  ctx.root.addEventListener('input', onInput);

  const handle = {
    element: ctx.root,
    refresh: () => load(),
    dispose: () => {
      if (ctx.disposed) return;
      ctx.disposed = true;
      ctx.loadSeq++;
      ctx.exportSeq++;
      if (ctx.loadAbort) ctx.loadAbort.abort();
      ctx.root.removeEventListener('click', onClick);
      ctx.root.removeEventListener('input', onInput);
      ctx.root.remove();
      if (activePanels.get(host) === handle) activePanels.delete(host);
    },
  };
  activePanels.set(host, handle);
  void load();
  return handle;
}

export function openDiagnosticsDrawer(options = {}) {
  if (activeDrawer) activeDrawer.close();
  const previousFocus = document.activeElement instanceof HTMLElement ? document.activeElement : null;
  const id = ++drawerSequence;
  const titleId = `diag-drawer-title-${id}`;
  const dialog = document.createElement('dialog');
  dialog.className = 'diag-drawer';
  dialog.setAttribute('aria-labelledby', titleId);
  dialog.innerHTML = `<div class="diag-drawer-shell">
      <div class="diag-drawer-bar">
        <strong id="${titleId}">${esc(t('w3.common.module.diagnostics'))}</strong>
        <button type="button" class="diag-icon-btn" data-diag-drawer-close aria-label="${esc(
          t('w3.diagnostics.close')
        )}">${icon('close', 18)}</button>
      </div>
      <div class="diag-drawer-body" data-diag-drawer-body></div>
    </div>`;
  document.body.append(dialog);
  const drawerBody = dialog.querySelector('[data-diag-drawer-body]');
  const panelHandle = renderDiagnosticsPanel(drawerBody, options);
  let closed = false;

  const close = () => {
    if (closed) return;
    closed = true;
    dialog.removeEventListener('cancel', onCancel);
    dialog.removeEventListener('click', onClickDialog);
    panelHandle.dispose();
    try {
      if (dialog.open) dialog.close('close');
    } catch {
      // dialog may already be detached
    }
    dialog.remove();
    if (activeDrawer && activeDrawer.dialog === dialog) activeDrawer = null;
    if (previousFocus && document.contains(previousFocus)) previousFocus.focus({ preventScroll: true });
    if (typeof options.onClose === 'function') {
      try {
        options.onClose();
      } catch {
        // Optional host callback must not break closing.
      }
    }
  };

  const onCancel = (event) => {
    event.preventDefault();
    close();
  };
  const onClickDialog = (event) => {
    if (event.target === dialog || event.target.closest('[data-diag-drawer-close]')) close();
  };
  dialog.addEventListener('cancel', onCancel);
  dialog.addEventListener('click', onClickDialog);
  dialog.showModal();
  activeDrawer = { dialog, close };
  const firstFocusable = dialog.querySelector('[data-diag-drawer-close]');
  if (firstFocusable) firstFocusable.focus({ preventScroll: true });

  return {
    element: dialog,
    refresh: () => panelHandle.refresh(),
    close,
    dispose: close,
  };
}

export function closeDiagnosticsDrawer() {
  if (activeDrawer) activeDrawer.close();
}

/** Optional compact facts helper for a task list row (WebTaskSnapshot's new optional fields). */
export function renderDiagnosticsSummaryBadge(task) {
  if (!task) return '';
  const code = task.firstErrorCode || task.FirstErrorCode || '';
  const stage = task.stageSummary || task.StageSummary || '';
  const runId = task.runId || task.RunId || '';
  if (!code && !stage && !runId) return '';
  const parts = [];
  if (code) parts.push(`<span class="diag-badge diag-first-error-badge">${icon('alert', 12)}<code>${esc(code)}</code></span>`);
  if (stage) parts.push(`<span class="diag-badge diag-stage-badge">${esc(stage)}</span>`);
  const button = runId
    ? `<button type="button" class="btn ghost diag-btn" data-diag-run="${esc(runId)}">${icon('activity', 13)}${esc(
        t('w3.diagnostics.viewRun')
      )}</button>`
    : '';
  return `<span class="diag-task-facts">${parts.join('')}${button}</span>`;
}
