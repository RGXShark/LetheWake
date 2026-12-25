// W3-04 read-only preflight panel. All operator-facing copy comes from t('w3.preflight.*');
// machine identifiers and report reasons returned by the service stay data, never UI prose.
import { api, esc, openDrawer, state, t } from './ui.js';
import { icon } from './visuals.js';

export const PREFLIGHT_OPERATIONS = Object.freeze([
  ['sync-full', 'w3.preflight.op.syncFull'],
  ['sync-inc', 'w3.preflight.op.syncInc'],
  ['scheduled-sync', 'w3.preflight.op.scheduledSync'],
  ['inspect-readonly', 'w3.preflight.op.inspectReadonly'],
  ['inspect-heal', 'w3.preflight.op.inspectHeal'],
  ['rebuild-partition', 'w3.preflight.op.rebuildPartition'],
  ['create-target', 'w3.preflight.op.createTarget'],
]);

const GROUP_ORDER = ['blockers', 'warnings', 'ready', 'unknown'];
const GROUP_LABELS = {
  blockers: 'w3.preflight.group.blockers',
  warnings: 'w3.preflight.group.warnings',
  ready: 'w3.preflight.group.ready',
  unknown: 'w3.preflight.group.unknown',
};
const GROUP_ICONS = { blockers: 'alert', warnings: 'status-warn', ready: 'check', unknown: 'status-review' };
const JUMP_LABELS = {
  connection: 'w3.preflight.jump.connection',
  mapping: 'w3.preflight.jump.mapping',
  recovery: 'w3.preflight.jump.recovery',
  'create-target': 'w3.preflight.jump.createTarget',
  'table-editor': 'w3.preflight.jump.tableEditor',
};
const JUMP_ORDER = ['connection', 'mapping', 'recovery', 'create-target', 'table-editor'];
const VERDICT_KEYS = {
  Ready: 'w3.preflight.verdict.Ready',
  Blocked: 'w3.preflight.verdict.Blocked',
  Warning: 'w3.preflight.verdict.Warning',
  Unknown: 'w3.preflight.verdict.Unknown',
};
const STATUS_KEYS = {
  Satisfied: 'w3.preflight.status.Satisfied',
  Unsatisfied: 'w3.preflight.status.Unsatisfied',
  Unknown: 'w3.preflight.status.Unknown',
  NotChecked: 'w3.preflight.status.NotChecked',
};
const VERDICT_TONES = { Ready: 'ready', Blocked: 'blocked', Warning: 'warning', Unknown: 'unknown' };
const STATUS_TONES = { Satisfied: 'ready', Unsatisfied: 'blocked', Unknown: 'unknown', NotChecked: 'unknown' };
const CATEGORY_KEYS = [
  'binding', 'recovery', 'source', 'mapping', 'target', 'compression', 'strategy', 'unknown',
];

const panels = new WeakMap();
let drawerEpoch = 0;

function sameText(a, b) {
  return typeof a === 'string' && typeof b === 'string' && a.toLowerCase() === b.toLowerCase();
}

function currentProjectName() {
  return state.overview?.projectName || state.config?.projectName || '';
}

function formatTime(value) {
  if (!value) return '—';
  const date = new Date(value);
  if (!Number.isFinite(date.getTime())) return String(value);
  const options = {
    year: 'numeric', month: '2-digit', day: '2-digit',
    hour: '2-digit', minute: '2-digit', second: '2-digit', hourCycle: 'h23',
  };
  try {
    return new Intl.DateTimeFormat(state.lang, options).format(date);
  } catch {
    return date.toISOString();
  }
}

function present(value) {
  return value === null || value === undefined || value === '';
}

function valueOrDash(value) {
  return present(value) ? '—' : String(value);
}

function valueOrNull(value) {
  return present(value) ? null : value;
}

// Accept both the Web wire names and the short CLI aliases. Returns null for unknown input.
export function normalizePreflightOperation(value) {
  if (present(value)) return null;
  const key = String(value).trim().toLowerCase().replace(/[_\s]+/g, '-');
  const compact = key.replace(/-/g, '');
  if (compact === 'full' || compact === 'syncfull' || compact === 'sync') return 'sync-full';
  if (compact === 'inc' || compact === 'incremental' || compact === 'syncinc'
    || compact === 'syncincremental') return 'sync-inc';
  if (compact === 'scheduled' || compact === 'scheduled-sync' || compact === 'scheduledsync') {
    return 'scheduled-sync';
  }
  if (compact === 'inspect' || compact === 'inspectreadonly' || compact === 'readonly') {
    return 'inspect-readonly';
  }
  if (compact === 'heal' || compact === 'inspectheal' || compact === 'inspectautoheal'
    || compact === 'autoheal') return 'inspect-heal';
  if (compact === 'rebuild' || compact === 'rebuildpartition') return 'rebuild-partition';
  if (compact === 'createtarget' || compact === 'create' || compact === 'createtable') {
    return 'create-target';
  }
  return null;
}

function tableRow(tableName) {
  return (state.tables || []).find((row) => sameText(row?.name, tableName));
}

function defaultOperation(tableName) {
  const row = tableRow(tableName);
  if (row && (row.strategy === 'full'
    || (row.initialization === 'RequireFull' && !row.watermark)
    || (row.strategy == null && row.initialization == null))) return 'sync-full';
  if (row && row.strategy) return 'sync-inc';
  return 'sync-full';
}

function operationKey(value) {
  const canonical = normalizePreflightOperation(value);
  return PREFLIGHT_OPERATIONS.find(([wire]) => wire === canonical)?.[1] ?? 'w3.preflight.op.syncFull';
}

function operationLabel(value) {
  return t(operationKey(value));
}

function verdictKey(value) {
  return VERDICT_KEYS[value] ?? 'w3.preflight.verdict.Unknown';
}

function statusKey(value) {
  return STATUS_KEYS[value] ?? 'w3.preflight.status.Unknown';
}

function categoryLabel(category) {
  const known = CATEGORY_KEYS.includes(String(category).toLowerCase());
  return t(known ? `w3.preflight.category.${String(category).toLowerCase()}` : 'w3.preflight.category.other');
}

function groupName(check) {
  if (!check) return 'unknown';
  const declared = { blocker: 'blockers', blockers: 'blockers', warning: 'warnings', warnings: 'warnings',
    ready: 'ready', unknown: 'unknown' }[check.group];
  if (declared) return declared;
  if (check.blocksOperation) return 'blockers';
  if (check.status === 'Unknown' || check.status === 'NotChecked') return 'unknown';
  if (check.status === 'Unsatisfied') return 'warnings';
  return 'ready';
}

function grouped(report) {
  const result = { blockers: [], warnings: [], ready: [], unknown: [] };
  const checks = Array.isArray(report?.checks) ? report.checks : [];
  for (const group of GROUP_ORDER) {
    if (Array.isArray(report?.grouped?.[group])) result[group] = report.grouped[group];
  }
  // A partial/old payload still shows every original check under its accurate group.
  if (GROUP_ORDER.every((group) => !result[group].length) && checks.length) {
    for (const check of checks) result[groupName(check)].push(check);
  }
  return result;
}

function effectiveJump(check) {
  const target = check?.jumpTarget;
  return typeof target === 'string' && JUMP_LABELS[target] ? target : null;
}

function jumpTargets(report) {
  const checks = Array.isArray(report?.checks) ? report.checks : [];
  const found = new Set(checks.map(effectiveJump).filter(Boolean));
  return JUMP_ORDER.filter((target) => found.has(target));
}

function contextOf(runtime, report = runtime.report) {
  return {
    projectName: valueOrNull(report?.projectName) ?? valueOrNull(currentProjectName()),
    tableName: valueOrNull(report?.tableName) ?? runtime.tableName,
    pipelineId: valueOrNull(report?.pipelineId),
    mappingHash: valueOrNull(report?.mappingHash),
    targetKey: valueOrNull(report?.targetKey),
    targetTable: valueOrNull(report?.targetTable),
    configVersion: valueOrNull(report?.configVersion) ?? valueOrNull(runtime.options.configVersion),
    catalogVersion: valueOrNull(report?.catalogVersion) ?? valueOrNull(runtime.options.catalogVersion),
    operation: runtime.operation,
    checkedAtUtc: valueOrNull(report?.checkedAtUtc),
    traceId: valueOrNull(report?.traceId),
    verdict: valueOrNull(report?.verdict),
    origin: 'preflight',
  };
}

function emitJump(runtime, target, check = null) {
  if (typeof runtime.options.onJump !== 'function') return;
  runtime.options.onJump({
    target,
    context: contextOf(runtime),
    report: runtime.report,
    check,
  });
}

function emitRun(runtime) {
  if (typeof runtime.options.onRunConfirmed !== 'function' || !runtime.report?.canProceed) return;
  runtime.options.onRunConfirmed({
    target: runtime.report?.operation ?? runtime.operation,
    context: contextOf(runtime),
    report: runtime.report,
    check: null,
  });
}

function emitCreate(runtime) {
  if (typeof runtime.options.onCreateTarget === 'function') {
    runtime.options.onCreateTarget({
      target: 'create-target',
      context: contextOf(runtime),
      report: runtime.report,
      check: null,
    });
    return;
  }
  emitJump(runtime, 'create-target');
}

function checkMatchesTarget(check, target) {
  return effectiveJump(check) === target;
}

function toolbarMarkup(runtime) {
  const options = PREFLIGHT_OPERATIONS.map(([wire, key]) =>
    `<option value="${esc(wire)}"${wire === runtime.operation ? ' selected' : ''}>${esc(t(key))}</option>`
  ).join('');
  return `<header class="preflight-toolbar">
    <label class="preflight-op">
      <span>${esc(t('w3.preflight.operationLabel'))}</span>
      <select data-preflight-op aria-label="${esc(t('w3.preflight.operationLabel'))}"${runtime.loading ? ' disabled' : ''}>
        ${options}
      </select>
    </label>
    <button type="button" class="btn sm preflight-recheck" data-preflight-action="refresh"
      aria-label="${esc(t('w3.preflight.recheck'))}"${runtime.loading ? ' disabled' : ''}>
      ${icon('refresh', 15)}<span>${esc(t('w3.preflight.recheck'))}</span>
    </button>
  </header>`;
}

function paint(runtime) {
  if (runtime.disposed) return;
  if (runtime.epoch !== null && runtime.epoch !== drawerEpoch) return;
  const focusMark = runtime.node.querySelector('[data-preflight-focus]');
  const focusKey = focusMark?.getAttribute('data-preflight-focus') ?? null;
  if (runtime.loading) {
    runtime.node.innerHTML = `<div class="preflight-panel" data-preflight-loading="true">
      ${toolbarMarkup(runtime)}
      <div class="preflight-state preflight-loading" role="status" aria-live="polite">
        ${icon('activity', 18)}<span>${esc(t('w3.preflight.loading'))}</span>
      </div>
    </div>`;
  } else if (runtime.error) {
    runtime.node.innerHTML = `<div class="preflight-panel" data-preflight-error="${esc(runtime.error.code || 'request_failed')}">
      ${toolbarMarkup(runtime)}
      <div class="preflight-state preflight-error" role="alert">
        <div class="preflight-error-title">${icon('alert', 17)}<strong>${esc(t('w3.preflight.errorTitle'))}</strong></div>
        <p>${esc(runtime.error.message)}</p>
        <button type="button" class="btn sm" data-preflight-action="retry">${esc(t('w3.preflight.retry'))}</button>
      </div>
    </div>`;
  } else if (!runtime.report) {
    runtime.node.innerHTML = `<div class="preflight-panel">${toolbarMarkup(runtime)}
      <div class="preflight-state" role="status">${esc(t('w3.preflight.empty'))}</div>
    </div>`;
  } else {
    runtime.node.innerHTML = reportMarkup(runtime, runtime.report);
  }
  if (focusKey) {
    runtime.node.querySelector(`[data-preflight-focus="${CSS.escape(focusKey)}"]`)?.focus({ preventScroll: true });
  }
}

function reportMarkup(runtime, report) {
  const verdict = verdictKey(report.verdict);
  const tone = VERDICT_TONES[report.verdict] ?? 'unknown';
  const groups = grouped(report);
  const jumps = jumpTargets(report);
  const createTarget = report.createTarget || {};
  const compression = report.compression || {};
  const sourceProbe = report.sourceProbe || {};
  const canProceed = report.canProceed === true;
  const operation = report.operation ?? runtime.operation;
  const targetMissing = createTarget.targetMissing === true;
  const createHint = createTarget.hint || t('w3.preflight.createTarget.defaultHint');
  const primaryReason = report.primaryReason || t('w3.preflight.noPrimaryReason');
  const primaryNext = report.primaryNextStep || t('w3.preflight.noNextStep');
  const callbackJump = typeof runtime.options.onJump === 'function';
  const callbackCreate = typeof runtime.options.onCreateTarget === 'function';
  const callbackRun = typeof runtime.options.onRunConfirmed === 'function';
  return `<div class="preflight-panel" data-preflight-verdict="${esc(report.verdict || 'Unknown')}"
      data-preflight-can-proceed="${canProceed ? 'true' : 'false'}">
    ${toolbarMarkup(runtime)}
    <section class="preflight-hero preflight-tone-${tone}" aria-label="${esc(t('w3.preflight.summary'))}">
      <div class="preflight-hero-top">
        <div class="preflight-verdict-wrap">
          <span class="preflight-eyebrow">${esc(t('w3.preflight.verdictLabel'))}</span>
          <strong class="preflight-verdict">${esc(t(verdict))}</strong>
        </div>
        <div class="preflight-hero-badges">
          <span class="preflight-pill ${canProceed ? 'is-ready' : 'is-blocked'}">
            ${icon(canProceed ? 'check' : 'stop', 14)}
            ${esc(t(canProceed ? 'w3.preflight.canProceedYes' : 'w3.preflight.canProceedNo'))}
          </span>
          <span class="preflight-operation-pill">${esc(operationLabel(operation))}</span>
        </div>
      </div>
      <div class="preflight-primary">
        ${report.primaryCode ? `<code class="preflight-primary-code">${esc(report.primaryCode)}</code>` : ''}
        <p class="preflight-reason">${esc(primaryReason)}</p>
        <p class="preflight-next"><span>${esc(t('w3.preflight.nextStep'))}</span>${esc(primaryNext)}</p>
      </div>
      <div class="preflight-hero-meta">
        <span>${icon('clock', 14)}${esc(t('w3.preflight.checkedAt'))} ${esc(formatTime(report.checkedAtUtc))}</span>
        ${report.traceId ? `<span>${esc(t('w3.preflight.traceId'))} <code>${esc(report.traceId)}</code></span>` : ''}
      </div>
      ${canProceed && callbackRun && operation !== 'create-target' ? `<div class="preflight-hero-actions">
        <button type="button" class="btn sm primary" data-preflight-action="run" data-preflight-focus="run">
          ${icon('play', 14)}${esc(t('w3.preflight.runConfirmed'))}
        </button>
      </div>` : ''}
    </section>

    <section class="preflight-block" aria-label="${esc(t('w3.preflight.objects'))}">
      <h3 class="preflight-h">${esc(t('w3.preflight.objects'))}</h3>
      <dl class="preflight-objects">
        ${objectRow('w3.preflight.field.project', report.projectName)}
        ${objectRow('w3.preflight.field.table', report.tableName)}
        ${objectRow('w3.preflight.field.targetTable', report.targetTable)}
        ${objectRow('w3.preflight.field.pipeline', report.pipelineId, true)}
        ${objectRow('w3.preflight.field.mapping', report.mappingHash, true)}
        ${objectRow('w3.preflight.field.targetKey', report.targetKey, true)}
        ${objectRow('w3.preflight.field.configVersion', report.configVersion, true)}
        ${objectRow('w3.preflight.field.catalogVersion', report.catalogVersion, true)}
      </dl>
    </section>

    <section class="preflight-block preflight-compression" aria-label="${esc(t('w3.preflight.compression.title'))}">
      <h3 class="preflight-h">${icon('activity', 16)}${esc(t('w3.preflight.compression.title'))}</h3>
      <div class="preflight-compare">
        <div class="preflight-compare-side">
          <span class="preflight-eyebrow">${esc(t('w3.preflight.compression.intentLabel'))}</span>
          <strong>${esc(compressionModeText(compression.intent, compression.intentMode))}</strong>
          <small>${esc(t('w3.preflight.compression.configured'))} ${esc(valueOrDash(compression.configured))}</small>
        </div>
        <span class="preflight-compare-arrow" aria-hidden="true">${icon('arrow-right', 17)}</span>
        <div class="preflight-compare-side">
          <span class="preflight-eyebrow">${esc(t('w3.preflight.compression.effectiveLabel'))}</span>
          <strong>${esc(valueOrDash(compression.effective))}</strong>
          <small>${esc(compressionActualModeText(compression.mode))}</small>
        </div>
      </div>
      <div class="preflight-compression-meta">
        <span class="preflight-pill ${compression.verified ? 'is-ready' : 'is-unknown'}">
          ${icon(compression.verified ? 'check' : 'status-review', 14)}
          ${esc(t(compression.verified ? 'w3.preflight.compression.verified' : 'w3.preflight.compression.unverified'))}
        </span>
        <span class="preflight-pill ${compression.degraded ? 'is-warning' : 'is-ready'}">
          ${esc(t(compression.degraded ? 'w3.preflight.compression.degraded' : 'w3.preflight.compression.notDegraded'))}
        </span>
        <span class="preflight-pill ${compression.probeSupported === false ? 'is-unknown' : 'is-neutral'}">
          ${esc(t(compression.probeSupported === false
            ? 'w3.preflight.compression.probeMissing' : 'w3.preflight.compression.probeAvailable'))}
        </span>
        ${compression.intent === 'Auto' || compression.intentMode === 'Auto' ? `<span
          class="preflight-pill ${compression.autoVerified ? 'is-ready' : 'is-warning'}">
          ${esc(t(compression.autoVerified
            ? 'w3.preflight.compression.autoVerified' : 'w3.preflight.compression.autoUnverified'))}
        </span>` : ''}
      </div>
      ${compression.degraded ? `<p class="preflight-degraded">
        ${icon('alert', 15)}<span>${esc(t('w3.preflight.compression.degradedReason'))}</span>
        <span>${esc(compression.degradedReasonText || compression.degradedReason || t('w3.preflight.compression.reasonUnknown'))}</span>
        ${compression.degradedReason && compression.degradedReasonText
          ? `<code>${esc(compression.degradedReason)}</code>` : ''}
      </p>` : ''}
      ${compression.evidenceSummary ? `<details class="preflight-detail">
        <summary>${esc(t('w3.preflight.technical'))}</summary>
        <code>${esc(compression.evidenceSummary)}</code>
      </details>` : ''}
    </section>

    <section class="preflight-block preflight-create-target" aria-label="${esc(t('w3.preflight.createTarget.title'))}">
      <h3 class="preflight-h">${icon('plus', 16)}${esc(t('w3.preflight.createTarget.title'))}</h3>
      <div class="preflight-target-state">
        <span class="preflight-pill ${targetMissing ? 'is-warning' : 'is-neutral'}">
          ${esc(t(targetMissing ? 'w3.preflight.createTarget.missing' : 'w3.preflight.createTarget.notMissing'))}
        </span>
        <span class="preflight-pill is-neutral">
          ${esc(t(createTarget.separateConfirmationRequired === false
            ? 'w3.preflight.createTarget.sameStep' : 'w3.preflight.createTarget.separate'))}
        </span>
      </div>
      <p class="preflight-hint">${esc(createHint)}</p>
      <p class="preflight-ddl-note">${esc(t('w3.preflight.createTarget.ddlZero'))}</p>
      ${targetMissing && callbackCreate ? `<div class="preflight-actions">
        <button type="button" class="btn sm" data-preflight-action="create-target" data-preflight-focus="create-target">
          ${icon('arrow-right', 15)}${esc(t('w3.preflight.createTarget.action'))}
        </button>
      </div>` : ''}
    </section>

    <section class="preflight-block preflight-source-probe" aria-label="${esc(t('w3.preflight.sourceProbe.title'))}">
      <h3 class="preflight-h">${icon('inspect', 16)}${esc(t('w3.preflight.sourceProbe.title'))}</h3>
      <div class="preflight-probe-grid">
        <div>
          <span class="preflight-eyebrow">${esc(t('w3.preflight.sourceProbe.hasProbe'))}</span>
          <strong>${esc(t(sourceProbe.hasCapabilityProbe === true
            ? 'w3.preflight.sourceProbe.probeYes' : 'w3.preflight.sourceProbe.probeNo'))}</strong>
        </div>
        <div>
          <span class="preflight-eyebrow">${esc(t('w3.preflight.sourceProbe.mlogState'))}</span>
          <strong>${esc(t(mlogStateKey(sourceProbe.mlogSequenceState)))}</strong>
        </div>
      </div>
      <p class="preflight-hint">${esc(t(sourceProbe.hasCapabilityProbe === true
        ? 'w3.preflight.sourceProbe.hint' : 'w3.preflight.sourceProbe.legacyHint'))}</p>
    </section>

    ${jumps.length || (canProceed && callbackRun && operation !== 'create-target') ? `<section class="preflight-block preflight-actions-block" aria-label="${esc(t('w3.preflight.actions'))}">
      <h3 class="preflight-h">${esc(t('w3.preflight.nextActions'))}</h3>
      <div class="preflight-actions">
        ${jumps.filter((target) => callbackJump).map((target) => `<button type="button"
          class="btn sm preflight-jump-${esc(target)}" data-preflight-action="jump"
          data-preflight-jump="${esc(target)}" data-preflight-focus="jump-${esc(target)}"
          >${icon(target === 'create-target' ? 'plus' : 'link', 15)}${esc(t(JUMP_LABELS[target]))}</button>`).join('')}
        ${jumps.includes('create-target') && callbackCreate ? `<button type="button" class="btn sm"
          data-preflight-action="create-target" data-preflight-focus="create-target-2"
          >${icon('plus', 15)}${esc(t('w3.preflight.createTarget.action'))}</button>` : ''}
        ${canProceed && callbackRun && operation !== 'create-target' ? `<button type="button" class="btn sm primary"
          data-preflight-action="run" data-preflight-focus="run-2">${icon('play', 15)}${esc(t('w3.preflight.runConfirmed'))}</button>` : ''}
      </div>
      ${callbackJump ? `<p class="preflight-hint">${esc(t('w3.preflight.jumpHint'))}</p>` : ''}
    </section>` : ''}

    <section class="preflight-block preflight-repair" aria-label="${esc(t('w3.preflight.minimalFix'))}">
      <h3 class="preflight-h">${icon('arrow-right', 16)}${esc(t('w3.preflight.minimalFix'))}</h3>
      <p>${esc(primaryNext)}</p>
    </section>

    <section class="preflight-block preflight-groups" aria-label="${esc(t('w3.preflight.groups'))}">
      <div class="preflight-head">
        <h3 class="preflight-h">${esc(t('w3.preflight.groups'))}</h3>
        <span class="quiet-meta">${esc(t('w3.preflight.checkCount', Array.isArray(report.checks) ? report.checks.length : 0))}</span>
      </div>
      ${GROUP_ORDER.map((group) => groupMarkup(runtime, group, groups[group], callbackJump)).join('')}
    </section>
  </div>`;
}

function objectRow(labelKey, value, mono = false) {
  return `<div class="preflight-object-row">
    <dt>${esc(t(labelKey))}</dt>
    <dd${mono ? ' class="mono"' : ''}>${esc(valueOrDash(value))}</dd>
  </div>`;
}

function compressionModeText(intent, intentMode) {
  const raw = present(intent) ? intentMode : intent;
  if (raw === 'Auto' || raw === 'Explicit' || raw === 'Legacy') {
    return t(`w3.preflight.compression.mode.${raw}`);
  }
  if (present(raw)) return t('w3.preflight.compression.mode.Legacy');
  return String(raw);
}

function compressionActualModeText(mode) {
  if (mode === 'Auto' || mode === 'Explicit') return t(`w3.preflight.compression.actual.${mode}`);
  return t('w3.preflight.compression.actual.unknown');
}

function mlogStateKey(stateValue) {
  if (stateValue === 'not_applicable') return 'w3.preflight.mlog.notApplicable';
  if (stateValue === 'probe_not_supported') return 'w3.preflight.mlog.probeNotSupported';
  if (stateValue === 'probe_returned_unknown') return 'w3.preflight.mlog.probeUnknown';
  if (stateValue === 'observed') return 'w3.preflight.mlog.observed';
  if (stateValue === 'blocked' || String(stateValue || '').startsWith('blocked:')) return 'w3.preflight.mlog.blocked';
  return 'w3.preflight.mlog.unknown';
}

function groupMarkup(runtime, group, items, callbackJump) {
  const list = Array.isArray(items) ? items : [];
  const label = t(GROUP_LABELS[group]);
  return `<section class="preflight-group preflight-group-${group}" data-preflight-group="${group}"
      aria-label="${esc(label)} ${list.length}">
    <header class="preflight-group-head">
      <span class="preflight-group-mark">${icon(GROUP_ICONS[group], 15)}</span>
      <h4>${esc(label)}</h4>
      <span class="preflight-group-count">${esc(String(list.length))}</span>
    </header>
    ${list.length ? list.map((check, index) => checkMarkup(runtime, group, check, index, callbackJump)).join('')
      : `<p class="preflight-none">${esc(t(`w3.preflight.group.none.${group}`))}</p>`}
  </section>`;
}

function checkMarkup(runtime, group, check, index, callbackJump) {
  const status = STATUS_KEYS[check.status] ? check.status : 'Unknown';
  const tone = STATUS_TONES[status];
  const jump = effectiveJump(check);
  const columns = Array.isArray(check.affectedColumns) ? check.affectedColumns.filter((x) => !present(x)) : [];
  const reason = check.reason || t('w3.preflight.checkFallback');
  const nextStep = check.nextStep || t('w3.preflight.noNextStep');
  const focusKey = `check-${group}-${index}`;
  const jumpButton = callbackJump && jump
    ? `<button type="button" class="btn sm ghost preflight-check-jump" data-preflight-action="jump"
        data-preflight-jump="${esc(jump)}" data-preflight-check-code="${esc(check.code)}"
        data-preflight-focus="${esc(focusKey)}" aria-label="${esc(t('w3.preflight.jumpTo', t(JUMP_LABELS[jump])))}">
        ${icon('arrow-right', 14)}${esc(t(JUMP_LABELS[jump]))}</button>` : '';
  return `<article class="preflight-check" data-preflight-check="${esc(check.code)}" data-check-status="${esc(status)}">
    <div class="preflight-check-head">
      <code class="preflight-check-code">${esc(check.code)}</code>
      <span class="preflight-pill preflight-pill-${tone}">${icon(STATUS_TONES[status] === 'ready' ? 'check' : status === 'Unsatisfied' ? 'alert' : 'status-review', 13)}${esc(t(statusKey(status)))}</span>
    </div>
    <p class="preflight-reason">${esc(reason)}</p>
    <p class="preflight-next"><span>${esc(t('w3.preflight.nextStep'))}</span>${esc(nextStep)}</p>
    ${columns.length ? `<div class="preflight-columns"><span>${esc(t('w3.preflight.affectedColumns'))}</span>${columns.map((col) => `<code>${esc(col)}</code>`).join('')}</div>` : ''}
    <footer class="preflight-check-foot">
      <span class="preflight-category">${esc(categoryLabel(check.category))}</span>
      ${jumpButton}
    </footer>
    <details class="preflight-detail">
      <summary>${esc(t('w3.preflight.technical'))}</summary>
      <dl class="preflight-detail-grid">
        ${objectRow('w3.preflight.field.evidence', check.evidenceSource, true)}
        ${objectRow('w3.preflight.field.nextStepCode', check.nextStepCode, true)}
        ${check.detail ? objectRow('w3.preflight.field.detail', check.detail) : ''}
      </dl>
    </details>
  </article>`;
}

function requestBody(runtime) {
  const body = { operation: runtime.operation };
  if (!present(runtime.options.configVersion)) body.configVersion = runtime.options.configVersion;
  if (!present(runtime.options.catalogVersion)) body.catalogVersion = runtime.options.catalogVersion;
  return body;
}

function errorCode(error) {
  return error?.data?.error || error?.data?.code || '';
}

function errorMessage(error) {
  const code = errorCode(error);
  if (code === 'config_version_conflict') return t('w3.preflight.conflict.config');
  if (code === 'catalog_version_conflict') return t('w3.preflight.conflict.catalog');
  if (code === 'table_not_found') return t('w3.preflight.error.tableNotFound');
  if (code === 'invalid_preflight_operation' || code === 'invalid_operation') {
    return t('w3.preflight.error.invalidOperation');
  }
  if (error?.message && !code) return String(error.message);
  return t('w3.preflight.error.requestFailed', code || error?.message || 'unknown');
}

function current(runtime, requestToken, projectAtStart, report = null) {
  if (runtime.disposed || runtime.requestToken !== requestToken) return false;
  if (runtime.epoch !== null && runtime.epoch !== drawerEpoch) return false;
  const project = currentProjectName();
  if (projectAtStart && project && !sameText(projectAtStart, project)) return false;
  const reported = report?.projectName;
  if (reported && project && !sameText(reported, project)) return false;
  if (report?.tableName && !sameText(report.tableName, runtime.tableName)) return false;
  return true;
}

function load(runtime) {
  if (runtime.disposed) return Promise.resolve();
  const requestToken = ++runtime.requestToken;
  runtime.controller?.abort();
  const controller = new AbortController();
  runtime.controller = controller;
  runtime.loading = true;
  runtime.error = null;
  runtime.report = null;
  const projectAtStart = currentProjectName();
  paint(runtime);
  const languageQuery = state.lang ? `?lang=${encodeURIComponent(state.lang)}` : '';
  const url = `/api/tables/${encodeURIComponent(runtime.tableName)}/preflight${languageQuery}`;
  return api(url, {
    method: 'POST',
    body: JSON.stringify(requestBody(runtime)),
    signal: controller.signal,
  }).then((report) => {
    if (!current(runtime, requestToken, projectAtStart, report)) return;
    if (!report || typeof report !== 'object') throw new Error('empty_response');
    runtime.report = report;
    runtime.loading = false;
    runtime.error = null;
    paint(runtime);
  }).catch((error) => {
    if (error?.name === 'AbortError' || runtime.disposed || runtime.requestToken !== requestToken) return;
    if (!current(runtime, requestToken, projectAtStart)) return;
    runtime.loading = false;
    runtime.report = null;
    runtime.error = { code: errorCode(error), message: errorMessage(error) };
    paint(runtime);
  });
}

function attach(runtime) {
  const click = (event) => {
    const trigger = event.target?.closest?.('[data-preflight-action]');
    if (!trigger || !runtime.node.contains(trigger) || trigger.disabled) return;
    const action = trigger.getAttribute('data-preflight-action');
    if (action === 'refresh' || action === 'retry') {
      load(runtime);
      return;
    }
    if (action === 'jump') {
      const target = trigger.getAttribute('data-preflight-jump');
      const code = trigger.getAttribute('data-preflight-check-code');
      const check = code && Array.isArray(runtime.report?.checks)
        ? runtime.report.checks.find((item) => item.code === code) ?? null : null;
      emitJump(runtime, target, check);
      return;
    }
    if (action === 'create-target') {
      emitCreate(runtime);
      return;
    }
    if (action === 'run') emitRun(runtime);
  };
  const change = (event) => {
    const select = event.target?.closest?.('select[data-preflight-op]');
    if (!select || !runtime.node.contains(select)) return;
    runtime.operation = normalizePreflightOperation(select.value) ?? defaultOperation(runtime.tableName);
    load(runtime);
  };
  runtime.node.addEventListener('click', click);
  runtime.node.addEventListener('change', change);
  runtime.listeners = { click, change };
}

function detach(runtime) {
  if (!runtime.listeners) return;
  runtime.node.removeEventListener('click', runtime.listeners.click);
  runtime.node.removeEventListener('change', runtime.listeners.change);
  runtime.listeners = null;
}

function dispose(runtime) {
  runtime.disposed = true;
  runtime.controller?.abort();
  detach(runtime);
}

function mount(container, options, epoch = null) {
  const node = typeof container === 'string' ? document.querySelector(container) : container;
  if (!node || typeof node.addEventListener !== 'function') return null;
  const previous = panels.get(node);
  if (previous) dispose(previous);
  panels.delete(node);
  const requested = normalizePreflightOperation(options?.operation);
  const tableName = options?.tableName || state.route?.name || '';
  const runtime = {
    node,
    tableName,
    operation: requested ?? defaultOperation(tableName),
    options: options || {},
    epoch,
    requestToken: 0,
    controller: null,
    report: null,
    loading: false,
    error: null,
    disposed: false,
    listeners: null,
  };
  panels.set(node, runtime);
  attach(runtime);
  paint(runtime);
  load(runtime);
  return {
    refresh: () => load(runtime),
    dispose: () => {
      dispose(runtime);
      if (panels.get(node) === runtime) panels.delete(node);
    },
  };
}

/**
 * Mount the read-only preflight panel into a caller-owned container.
 * Every new call bumps that container's request token and aborts its prior request.
 */
export function renderPreflightPanel(container, options = {}) {
  return mount(container, options, null);
}

/**
 * Open the native LetheWave drawer around renderPreflightPanel. The drawer epoch and the
 * projectName captured with each request reject an older response even when the drawer is reused.
 */
export function openPreflightDrawer(options = {}) {
  const epoch = ++drawerEpoch;
  const tableName = options.tableName || state.route?.name || '';
  openDrawer({
    title: t('w3.preflight.title'),
    sub: tableName,
    kind: 'preflight',
    body: '<div id="preflight-drawer-root"></div>',
  });
  const root = typeof document !== 'undefined' ? document.getElementById('preflight-drawer-root') : null;
  if (!root) return null;
  return mount(root, { ...options, tableName }, epoch);
}

// Keep the shared dialog close/back handler predictable when a preflight drawer is replaced.
export function invalidatePreflight() {
  drawerEpoch++;
}
