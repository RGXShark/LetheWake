// LetheWake W3-05 — field mapping panel & drawer.
//
// Contract with the console shell (w3-06):
//   renderMappingPanel(container, { tableName, onSaved, onNavigate, onJump, ...context }) -> { dispose, refresh }
//   openMappingDrawer({ tableName, onSaved, onNavigate, onJump, ...context }) -> { close, dispose }
//
// The module owns only its own `.lw-map*` DOM/styles. It never imports detail-tabs.js, editors.js,
// app.js or any other feature module that could mount it (only the shared ui.js i18n helpers), so
// there is no import cycle. Styles are injected idempotently so a host does not have to edit
// index.html to use the panel.

import { t as appT, esc, toast } from './ui.js';

const STYLE_ID = 'lw-mapping-style';
const STYLE_HREF = '/mapping.css';
const KINDS = ['DECIMAL', 'BIGINT', 'INT', 'VARCHAR'];
const DRAFT_FIELDS = ['kind', 'precision', 'scale', 'length', 'confirmed', 'reason'];
const handleRegistry = typeof WeakMap === 'function' ? new WeakMap() : null;

function t(key, ...args) {
  try {
    const value = appT(key, ...args);
    return typeof value === 'string' ? value : key;
  } catch {
    return key;
  }
}

function ensureStyle() {
  if (typeof document === 'undefined' || !document.head) return;
  if (document.getElementById(STYLE_ID)) return;
  const existing = document.querySelector(`link[href="${STYLE_HREF}"]`);
  if (existing) {
    existing.id = STYLE_ID;
    return;
  }
  const link = document.createElement('link');
  link.id = STYLE_ID;
  link.rel = 'stylesheet';
  link.href = STYLE_HREF;
  document.head.appendChild(link);
}

function blankDraft() {
  return { kind: '', precision: '', scale: '', length: '', confirmed: false, reason: '' };
}

function copyDraft(value) {
  const source = value || blankDraft();
  return {
    kind: source.kind || '',
    precision: source.precision == null ? '' : String(source.precision),
    scale: source.scale == null ? '' : String(source.scale),
    length: source.length == null ? '' : String(source.length),
    confirmed: !!source.confirmed,
    reason: source.reason || ''
  };
}

function sameDraft(left, right) {
  const a = copyDraft(left);
  const b = copyDraft(right);
  return DRAFT_FIELDS.every((key) => a[key] === b[key]);
}

function parseTargetType(text) {
  const raw = String(text == null ? '' : text).trim();
  if (!raw) return null;
  const upper = raw.toUpperCase();
  let match = upper.match(/^DECIMAL\s*\(\s*(\d+)\s*(?:,\s*(\d+)\s*)?\)$/);
  if (match) {
    return { kind: 'DECIMAL', precision: String(Number(match[1])), scale: String(Number(match[2] || '0')) };
  }
  match = upper.match(/^VARCHAR\s*\(\s*(\d+)\s*\)$/);
  if (match) return { kind: 'VARCHAR', length: String(Number(match[1])) };
  if (upper === 'BIGINT' || upper === 'INT') return { kind: upper };
  return null;
}

function draftFromOverride(override) {
  const base = blankDraft();
  if (!override) return base;
  base.confirmed = !!override.confirmed;
  base.reason = override.reason || '';
  let parsed = parseTargetType(override.targetType);
  if (!parsed && override.precision != null && override.scale != null) {
    parsed = { kind: 'DECIMAL', precision: String(override.precision), scale: String(override.scale) };
  }
  if (!parsed) return base;
  base.kind = parsed.kind;
  if (parsed.kind === 'DECIMAL') {
    base.precision = override.precision != null ? String(override.precision) : parsed.precision;
    base.scale = override.scale != null ? String(override.scale) : parsed.scale;
  }
  if (parsed.kind === 'VARCHAR') base.length = parsed.length;
  return base;
}

function parseUnsigned(value) {
  const text = String(value == null ? '' : value).trim();
  if (!/^\d+$/.test(text)) return null;
  const parsed = Number(text);
  return Number.isSafeInteger(parsed) ? parsed : null;
}

function normalizeTypeKey(type) {
  return String(type == null ? '' : type).toUpperCase().replace(/\s+/g, '');
}

function buildOverride(columnName, draft) {
  if (!draft || !draft.kind) return { override: null, error: '' };
  const confirmed = !!draft.confirmed;
  const reason = String(draft.reason || '').trim() || null;
  if (draft.kind === 'DECIMAL') {
    const precision = parseUnsigned(draft.precision);
    const scale = parseUnsigned(draft.scale);
    if (
      precision === null ||
      scale === null ||
      precision < 1 ||
      precision > 38 ||
      scale < 0 ||
      scale > 38 ||
      scale > precision
    ) {
      return { override: null, error: t('w3.mapping.decimalRule') };
    }
    return {
      override: {
        sourceColumn: columnName,
        targetType: `DECIMAL(${precision}, ${scale})`,
        precision,
        scale,
        confirmed,
        reason,
        formatVersion: 1
      },
      error: ''
    };
  }
  if (draft.kind === 'VARCHAR') {
    const length = parseUnsigned(draft.length);
    if (length === null || length < 1 || length > 65533) {
      return { override: null, error: t('w3.mapping.varcharRule') };
    }
    return {
      override: {
        sourceColumn: columnName,
        targetType: `VARCHAR(${length})`,
        precision: null,
        scale: null,
        confirmed,
        reason,
        formatVersion: 1
      },
      error: ''
    };
  }
  if (draft.kind === 'BIGINT' || draft.kind === 'INT') {
    return {
      override: { sourceColumn: columnName, targetType: draft.kind, precision: null, scale: null, confirmed, reason, formatVersion: 1 },
      error: ''
    };
  }
  return { override: null, error: t('w3.mapping.freeSqlHint') };
}

function isLossyTarget(column, override) {
  if (!override) return false;
  if (column.defaultStatus !== 'Decided' || !column.defaultTargetType) return true;
  return normalizeTypeKey(override.targetType) !== normalizeTypeKey(column.defaultTargetType);
}

function statusSlug(status) {
  return status === 'Decided' ? 'decided' : status === 'NeedsConfirmation' ? 'needs' : 'blocked';
}

function statusLabel(status) {
  if (status === 'Decided') return t('w3.mapping.status.decided');
  if (status === 'NeedsConfirmation') return t('w3.mapping.status.needs_confirmation');
  return t('w3.mapping.status.blocked');
}

function statusBadge(status) {
  return `<span class="lw-map-badge lw-map-badge--${statusSlug(status)}">${esc(statusLabel(status))}</span>`;
}

function reasonText(code) {
  if (!code) return '';
  const key = `w3.mapping.reason.${code}`;
  const value = t(key);
  return value === key ? '' : value;
}

function ruleText(source) {
  if (!source) return '';
  const key = `w3.mapping.rule.${source}`;
  const value = t(key);
  return value === key ? String(source) : value;
}

function codeHtml(code) {
  return `<span class="lw-map-code">${esc(code)}</span>`;
}

function shortHash(value) {
  const text = String(value || '');
  return text.length > 14 ? `${text.slice(0, 12)}…` : text;
}

function safeText(value) {
  return value == null ? '' : String(value);
}

function draftsFromColumns(columns) {
  const map = new Map();
  for (const column of columns || []) {
    map.set(column.columnName, draftFromOverride(column.currentOverride));
  }
  return map;
}

function draftsFingerprint(columns, drafts) {
  return JSON.stringify(
    (columns || []).map((column) => {
      const draft = copyDraft(drafts.get(column.columnName));
      return [
        column.columnName,
        draft.kind,
        draft.precision,
        draft.scale,
        draft.length,
        draft.confirmed ? 1 : 0,
        draft.reason.trim()
      ];
    })
  );
}

async function parseResponse(response) {
  let body = null;
  const text = await response.text();
  if (text) {
    try {
      body = JSON.parse(text);
    } catch {
      body = { error: 'invalid_response', code: 'invalid_response' };
    }
  }
  return { ok: response.ok, status: response.status, body: body || {} };
}

/**
 * Mount (or remount) the mapping panel inside a caller-owned container.
 * The returned handle is synchronous: { dispose(), refresh() }.
 */
export function renderMappingPanel(container, options = {}) {
  if (!container || typeof container.querySelector !== 'function') {
    throw new TypeError('renderMappingPanel requires a container element');
  }
  const tableName = String(options.tableName || '').trim();
  if (!tableName) throw new TypeError('renderMappingPanel requires options.tableName');
  ensureStyle();

  const previous = handleRegistry ? handleRegistry.get(container) : null;
  if (previous && typeof previous.dispose === 'function') previous.dispose();

  const abort = new AbortController();
  const st = {
    disposed: false,
    loading: false,
    loadError: null,
    data: null,
    drafts: new Map(),
    baselineFp: '',
    preview: null,
    previewFp: null,
    previewErrors: null,
    saveErrors: null,
    conflict: null,
    notice: null,
    lastSaved: null,
    busyPreview: false,
    busySave: false,
    saving: false,
    loadingSeq: 0,
    previewSeq: 0,
    saveSeq: 0
  };
  let renderPending = false;
  let renderFailures = 0;

  const canEdit = () => !!(st.data && st.data.canEdit) && !st.saving;

  function currentFp() {
    return st.data ? draftsFingerprint(st.data.columns, st.drafts) : '';
  }

  function isDirty() {
    return !!st.data && currentFp() !== st.baselineFp;
  }

  function navigate(target) {
    const callback =
      typeof options.onNavigate === 'function'
        ? options.onNavigate
        : typeof options.onJump === 'function'
          ? options.onJump
          : null;
    if (!callback) return;
    try {
      callback(target, { tableName: st.data ? st.data.tableName : tableName });
    } catch {
      // Navigation is owned by the shell; a callback error must not break the mapping panel.
    }
  }

  // ---------------------------------------------------------------- load

  async function load(mergeDraft) {
    if (st.disposed) return;
    const seq = ++st.loadingSeq;
    st.loading = true;
    st.loadError = null;
    render();
    try {
      const response = await fetch(`/api/tables/${encodeURIComponent(tableName)}/mapping`, {
        method: 'GET',
        cache: 'no-store',
        headers: { Accept: 'application/json', 'X-LetheWake-Format': '2' },
        signal: abort.signal
      });
      const result = await parseResponse(response);
      if (st.disposed || seq !== st.loadingSeq) return;
      if (!result.ok) {
        st.loading = false;
        st.loadError = {
          status: result.status,
          code: result.body.code || result.body.error || 'mapping_read_failed',
          detail: result.body.detail || ''
        };
        if (st.data) {
          st.notice = { kind: 'error', text: `${t('w3.mapping.loadFailed')} (${st.loadError.code})` };
        }
        render();
        return;
      }
      const fresh = result.body;
      const nextDrafts = draftsFromColumns(fresh.columns);
      const notes = [];
      if (mergeDraft && st.data) {
        const known = new Set((fresh.columns || []).map((column) => column.columnName));
        const oldColumns = new Map((st.data.columns || []).map((column) => [column.columnName, column]));
        const dropped = [];
        for (const column of fresh.columns || []) {
          const existing = st.drafts.get(column.columnName);
          const oldColumn = oldColumns.get(column.columnName);
          // Keep only drafts the operator actually edited relative to the old saved baseline.
          // Untouched columns adopt the fresh server state so a concurrent edit is not clobbered.
          if (existing && oldColumn && !sameDraft(existing, draftFromOverride(oldColumn.currentOverride))) {
            nextDrafts.set(column.columnName, copyDraft(existing));
          }
        }
        for (const [name, draft] of st.drafts) {
          const oldColumn = oldColumns.get(name);
          if (!known.has(name) && oldColumn && !sameDraft(draft, draftFromOverride(oldColumn.currentOverride))) {
            dropped.push(name);
          }
        }
        if (dropped.length > 0) {
          notes.push(t('w3.mapping.info.droppedColumns', dropped.join(', ')));
        }
        notes.push(t('w3.mapping.info.merged'));
      }
      st.data = fresh;
      st.drafts = nextDrafts;
      st.baselineFp = currentFp();
      st.loading = false;
      st.preview = null;
      st.previewFp = null;
      st.previewErrors = null;
      st.saveErrors = null;
      st.conflict = null;
      st.lastSaved = null;
      st.notice = notes.length ? { kind: 'info', text: notes.join(' ') } : null;
      render();
    } catch (error) {
      if (st.disposed || seq !== st.loadingSeq) return;
      if (error && error.name === 'AbortError') return;
      st.loading = false;
      st.loadError = { status: 0, code: 'network_error', detail: '' };
      if (st.data) st.notice = { kind: 'error', text: t('w3.mapping.error.network') };
      render();
    }
  }

  // ---------------------------------------------------------------- draft collection

  function collectOverrides(forSave) {
    const errors = [];
    const overrides = [];
    if (!st.data) return { overrides, errors };
    for (const column of st.data.columns || []) {
      const draft = st.drafts.get(column.columnName);
      const built = buildOverride(column.columnName, draft);
      if (built.error) {
        errors.push({ columnName: column.columnName, code: 'client_validation', detail: built.error });
        continue;
      }
      if (!built.override) continue;
      const override = built.override;
      // A target identical to the proven default of a Decided column is a no-op; omit it so the
      // persisted override list stays clean and the default policy keeps owning the decision.
      if (
        column.defaultStatus === 'Decided' &&
        column.defaultTargetType &&
        normalizeTypeKey(override.targetType) === normalizeTypeKey(column.defaultTargetType)
      ) {
        continue;
      }
      if (forSave) {
        const lossy = isLossyTarget(column, override);
        if (lossy && (!override.confirmed || !override.reason)) {
          errors.push({
            columnName: column.columnName,
            code: 'mapping_confirmation_required',
            detail: t('w3.mapping.confirmRequired')
          });
          continue;
        }
        if (override.confirmed && !override.reason) {
          errors.push({
            columnName: column.columnName,
            code: 'mapping_confirmation_reason_required',
            detail: t('w3.mapping.reasonRequired')
          });
          continue;
        }
        if (!override.confirmed) {
          errors.push({
            columnName: column.columnName,
            code: 'mapping_override_not_confirmed',
            detail: t('w3.mapping.confirmRequired')
          });
          continue;
        }
      }
      overrides.push(override);
    }
    overrides.sort((left, right) =>
      left.sourceColumn < right.sourceColumn ? -1 : left.sourceColumn > right.sourceColumn ? 1 : 0
    );
    return { overrides, errors };
  }

  // ---------------------------------------------------------------- preview / save

  async function previewDraft() {
    if (st.disposed || !st.data || st.busyPreview || st.busySave || st.loading) return;
    const collected = collectOverrides(false);
    st.saveErrors = null;
    if (collected.errors.length > 0) {
      st.saveErrors = collected.errors;
      st.notice = { kind: 'warn', text: t('w3.mapping.preview.clientInvalid') };
      render();
      return;
    }
    const seq = ++st.previewSeq;
    const fingerprint = currentFp();
    st.busyPreview = true;
    st.notice = null;
    render();
    try {
      const response = await fetch(
        `/api/tables/${encodeURIComponent(tableName)}/mapping/preview`,
        {
          method: 'POST',
          cache: 'no-store',
          headers: { 'Content-Type': 'application/json', Accept: 'application/json', 'X-LetheWake-Format': '2' },
          body: JSON.stringify({ schemaFingerprint: st.data.schemaFingerprint, overrides: collected.overrides }),
          signal: abort.signal
        }
      );
      const result = await parseResponse(response);
      if (st.disposed || seq !== st.previewSeq) return;
      st.busyPreview = false;
      if (result.status === 409 && result.body.code === 'mapping_schema_mismatch') {
        st.conflict = { kind: 'schema', body: result.body };
        render();
        return;
      }
      if (result.ok) {
        if (fingerprint !== currentFp()) {
          // Draft changed while the read-only preview was in flight: never show an outdated result
          // as the preview of the current draft.
          st.preview = null;
          st.previewFp = null;
          st.previewErrors = null;
          render();
          return;
        }
        st.preview = result.body;
        st.previewFp = fingerprint;
        st.previewErrors = null;
        st.saveErrors = null;
        render();
        return;
      }
      if (result.status === 422) {
        st.previewErrors = Array.isArray(result.body.errors) && result.body.errors.length
          ? result.body.errors
          : [{ columnName: '', code: result.body.code || 'mapping_override_invalid', detail: result.body.detail || '' }];
        st.preview = null;
        st.previewFp = null;
        render();
        return;
      }
      st.previewErrors = [
        {
          columnName: '',
          code: result.body.code || 'mapping_preview_failed',
          detail: result.body.detail || t('w3.mapping.error.generic')
        }
      ];
      st.preview = null;
      st.previewFp = null;
      render();
    } catch (error) {
      if (st.disposed || seq !== st.previewSeq) return;
      if (error && error.name === 'AbortError') return;
      st.busyPreview = false;
      st.previewErrors = [{ columnName: '', code: 'network_error', detail: t('w3.mapping.error.network') }];
      render();
    }
  }

  async function saveDraft() {
    if (st.disposed || !st.data || st.busySave || st.busyPreview || st.loading) return;
    if (!st.data.canEdit) return;
    if (st.conflict && ['version', 'catalog', 'schema', 'editing'].includes(st.conflict.kind)) return;
    const collected = collectOverrides(true);
    st.saveErrors = null;
    if (collected.errors.length > 0) {
      st.saveErrors = collected.errors;
      st.notice = { kind: 'warn', text: t('w3.mapping.save.clientInvalid') };
      render();
      return;
    }
    const seq = ++st.saveSeq;
    const fingerprint = currentFp();
    const expectedVersion = st.data.configVersion;
    const expectedCatalog = st.data.catalogVersion;
    const schemaFingerprint = st.data.schemaFingerprint;
    st.busySave = true;
    st.saving = true;
    st.notice = null;
    render();
    try {
      const response = await fetch(`/api/tables/${encodeURIComponent(tableName)}/mapping`, {
        method: 'PUT',
        cache: 'no-store',
        headers: {
          'Content-Type': 'application/json',
          Accept: 'application/json',
          'X-LetheWake-Format': '2',
          'X-LetheWake-Editor': '1',
          'If-Match': `"${expectedVersion}"`,
          'X-Catalog-Version': expectedCatalog
        },
        body: JSON.stringify({ schemaFingerprint, overrides: collected.overrides }),
        signal: abort.signal
      });
      const result = await parseResponse(response);
      if (st.disposed || seq !== st.saveSeq) return;
      st.busySave = false;
      st.saving = false;
      if (result.ok && result.status >= 200 && result.status < 300) {
        const saved = result.body;
        // The PUT response carries the pre-save impact used for the confirmation hint. Once the
        // configuration is persisted the hash is no longer "about to change": rebase the banner on
        // the saved identity while keeping the watermark/open-work counts intact.
        if (saved && saved.impact) {
          saved.impact.mappingHashWillChange = false;
          saved.impact.currentMappingHash = saved.mappingHash;
          saved.impact.projectedMappingHash = saved.mappingHash;
          saved.impact.warningCode = null;
        }
        st.data = saved;
        st.drafts = draftsFromColumns(saved.columns);
        st.baselineFp = currentFp();
        st.preview = null;
        st.previewFp = null;
        st.previewErrors = null;
        st.saveErrors = null;
        st.conflict = null;
        st.lastSaved = saved;
        st.notice = {
          kind: 'info',
          text: `${t('w3.mapping.saved')} · ${t('w3.mapping.savedDetail', saved.configVersion, shortHash(saved.mappingHash))}`
        };
        render();
        try {
          toast(t('w3.mapping.saved'), 'success');
        } catch {
          // The shell may not have a toast host in embedded contexts; the inline status remains.
        }
        if (typeof options.onSaved === 'function') {
          try {
            options.onSaved(saved);
          } catch {
            // Caller callback failures never roll back an already persisted mapping.
          }
        }
        return;
      }
      const body = result.body || {};
      const code = body.code || body.error || 'mapping_save_failed';
      if (result.status === 409) {
        if (code === 'config_version_conflict') {
          st.conflict = { kind: 'version', body };
        } else if (code === 'catalog_version_conflict') {
          st.conflict = { kind: 'catalog', body };
        } else if (code === 'mapping_schema_mismatch') {
          st.conflict = { kind: 'schema', body };
        } else if (code === 'target_busy') {
          st.conflict = { kind: 'busy', body };
        } else if (code === 'mapping_has_unfinished_work') {
          st.conflict = { kind: 'unfinished', body };
        } else if (code === 'editing_disabled') {
          st.conflict = { kind: 'editing', body };
        } else {
          st.conflict = { kind: 'other', body };
        }
        render();
        return;
      }
      if (result.status === 422) {
        st.saveErrors = Array.isArray(body.errors) && body.errors.length
          ? body.errors
          : [{ columnName: '', code, detail: body.detail || t('w3.mapping.error.invalidDraft') }];
        st.notice = { kind: 'warn', text: t('w3.mapping.error.invalidDraft') };
        render();
        return;
      }
      if (result.status === 403) {
        // A wrong local origin / missing editor header is distinct from a disabled editor.
        // The draft stays in st.drafts, so the operator can retry after fixing the request source.
        st.conflict = code === 'local_editor_only'
          ? { kind: 'localEditor', body }
          : { kind: 'editing', body };
        render();
        return;
      }
      st.notice = { kind: 'error', text: `${t('w3.mapping.error.generic')} ${code}` };
      render();
    } catch (error) {
      if (st.disposed || seq !== st.saveSeq) return;
      if (error && error.name === 'AbortError') return;
      st.busySave = false;
      st.saving = false;
      st.notice = { kind: 'error', text: t('w3.mapping.error.network') };
      render();
    }
  }

  function resetColumn(columnName) {
    if (!st.data || !canEdit()) return;
    if (!st.drafts.has(columnName)) return;
    st.drafts.set(columnName, blankDraft());
    st.saveErrors = null;
    render();
  }

  function revertColumn(columnName) {
    if (!st.data || !canEdit()) return;
    const column = st.data.columns.find((item) => item.columnName === columnName);
    if (!column) return;
    st.drafts.set(columnName, draftFromOverride(column.currentOverride));
    st.saveErrors = null;
    render();
  }

  // ---------------------------------------------------------------- rendering

  function valueHtml(value, nullText) {
    if (value === null || value === undefined) {
      return `<span class="lw-map-fact__value is-null">${esc(nullText || t('w3.mapping.unstated'))}</span>`;
    }
    if (Number(value) === 0) return `<span class="lw-map-fact__value is-zero">0</span>`;
    return `<span class="lw-map-fact__value">${esc(String(value))}</span>`;
  }

  function renderImpact(impact) {
    if (!impact) return '';
    const yes = t('w3.mapping.impact.yes');
    const no = t('w3.mapping.impact.no');
    const items = [];
    const warn = (flag) => (flag ? ' lw-map-impact__item--warn' : '');
    items.push(
      `<span class="lw-map-impact__item${warn(impact.hasExistingWatermark)}">${esc(t('w3.mapping.impact.watermark'))}: <b>${esc(impact.hasExistingWatermark ? yes : no)}</b></span>`
    );
    items.push(
      `<span class="lw-map-impact__item${warn(impact.openBatchCount > 0)}">${esc(t('w3.mapping.impact.openBatches', impact.openBatchCount))}</span>`
    );
    items.push(
      `<span class="lw-map-impact__item${warn(impact.pendingOperationCount > 0)}">${esc(t('w3.mapping.impact.pending', impact.pendingOperationCount))}</span>`
    );
    const willChange = !!impact.mappingHashWillChange;
    items.push(
      `<span class="lw-map-impact__item${warn(willChange)}">${esc(t(willChange ? 'w3.mapping.impact.hashWillChange' : 'w3.mapping.impact.hashUnchanged'))}</span>`
    );
    const hasProgress =
      !!impact.hasExistingWatermark || impact.openBatchCount > 0 || impact.pendingOperationCount > 0;
    let note = '';
    if (hasProgress) {
      if (impact.openBatchCount > 0 || impact.pendingOperationCount > 0) note = t('w3.mapping.impact.protect');
      else if (impact.hasExistingWatermark) note = t('w3.mapping.impact.watermarkHint');
    } else if (willChange) {
      note = reasonText('mapping_hash_will_change');
    }
    const currentHash = safeText(impact.currentMappingHash);
    const projectedHash = safeText(impact.projectedMappingHash);
    let hashes = '';
    if (currentHash) {
      hashes = `<div class="lw-map-impact__hash"><span title="${esc(currentHash)}">${esc(t('w3.mapping.mappingHash'))} ${esc(shortHash(currentHash))}</span>`;
      if (projectedHash && projectedHash !== currentHash) {
        hashes += `<span title="${esc(projectedHash)}">→ ${esc(shortHash(projectedHash))}</span>`;
      }
      hashes += '</div>';
    }
    return `<div class="lw-map-impact" aria-label="${esc(t('w3.mapping.impact.title'))}">
      <div class="lw-map-impact__head"><span class="lw-map-impact__title">${esc(t('w3.mapping.impact.title'))}</span></div>
      <div class="lw-map-impact__list">${items.join('')}</div>${hashes}
      ${note ? `<div class="lw-map-impact__note">${esc(note)}</div>` : !hasProgress ? `<div class="lw-map-impact__note">${esc(t('w3.mapping.impact.none'))}</div>` : ''}
    </div>`;
  }

  function renderBanner(kind, title, text, actionsHtml) {
    return `<div class="lw-map__banner lw-map__banner--${kind}" ${kind === 'error' || kind === 'warn' ? 'role="alert"' : 'role="status"'}>
      <div class="lw-map__banner-text">${title ? `<strong>${esc(title)}</strong>` : ''}${text || ''}</div>
      ${actionsHtml ? `<div class="lw-map__banner-actions">${actionsHtml}</div>` : ''}
    </div>`;
  }

  function renderErrorList(errors, titleKey) {
    if (!errors || errors.length === 0) return '';
    const rows = errors
      .map((problem) => {
        const name = problem.columnName
          ? `<code class="lw-map-mono">${esc(problem.columnName)}</code> `
          : '';
        const code = problem.code ? codeHtml(problem.code) : '';
        const explanation =
          problem.code === 'client_validation' || problem.code === 'client'
            ? esc(problem.detail || '')
            : esc(reasonText(problem.code) || problem.detail || '');
        return `<li>${name}${code} ${explanation}</li>`;
      })
      .join('');
    return renderBanner('error', t(titleKey), `<ul class="lw-map-errlist">${rows}</ul>`);
  }

  function renderConflict() {
    const conflict = st.conflict;
    if (!conflict) return '';
    const map = {
      version: ['w3.mapping.conflict.version', 'error'],
      catalog: ['w3.mapping.conflict.catalog', 'error'],
      schema: ['w3.mapping.conflict.schema', 'error'],
      busy: ['w3.mapping.conflict.busy', 'warn'],
      unfinished: ['w3.mapping.conflict.unfinished', 'warn'],
      editing: ['w3.mapping.conflict.editing', 'warn'],
      localEditor: ['w3.fix01.security.localEditorOnly', 'warn'],
      other: ['w3.mapping.error.generic', 'error']
    };
    const entry = map[conflict.kind] || map.other;
    const body = conflict.body || {};
    let facts = '';
    if (body.configVersion || body.catalogVersion) {
      facts = `<span class="lw-map-chip lw-map-chip--mono">config ${esc(body.configVersion || st.data?.configVersion || '')} · catalog ${esc(body.catalogVersion || st.data?.catalogVersion || '')}</span>`;
    }
    const recoverable = ['version', 'catalog', 'schema', 'busy', 'unfinished'].includes(conflict.kind);
    const actions = [];
    if (recoverable) {
      actions.push(
        `<button type="button" class="lw-map-btn lw-map-btn--small" data-lw-action="refresh-merge">${esc(t('w3.mapping.conflict.refreshMerge'))}</button>`
      );
      actions.push(
        `<button type="button" class="lw-map-btn lw-map-btn--small lw-map-btn--ghost" data-lw-action="refresh-drop">${esc(t('w3.mapping.conflict.refreshDrop'))}</button>`
      );
    }
    return renderBanner(entry[1], t('w3.mapping.error.title'), `${esc(t(entry[0]))} ${facts}`, actions.join(''));
  }

  function renderNotice() {
    if (!st.notice) return '';
    const kind = st.notice.kind === 'error' ? 'error' : st.notice.kind === 'warn' ? 'warn' : 'info';
    const text = st.notice.textKey ? esc(t(st.notice.textKey, ...(st.notice.args || []))) : esc(st.notice.text || '');
    return renderBanner(kind, '', text, '');
  }

  function renderHeader(data) {
    const jumps = [];
    if (typeof options.onNavigate === 'function' || typeof options.onJump === 'function') {
      jumps.push(
        `<button type="button" class="lw-map-btn lw-map-btn--small lw-map-btn--ghost" data-lw-action="jump-preflight">${esc(t('w3.mapping.jump.preflight'))}</button>`
      );
      if (data.impact && (data.impact.hasExistingWatermark || data.impact.openBatchCount > 0 || data.impact.pendingOperationCount > 0)) {
        jumps.push(
          `<button type="button" class="lw-map-btn lw-map-btn--small lw-map-btn--ghost" data-lw-action="jump-recovery">${esc(t('w3.mapping.jump.recovery'))}</button>`
        );
      }
    }
    const chips = [
      `<span class="lw-map-chip">${esc(t('w3.mapping.tableLabel'))} <strong>${esc(data.tableName)}</strong></span>`,
      data.pipelineId ? `<span class="lw-map-chip">${esc(t('w3.mapping.pipelineLabel'))} <strong class="lw-map-mono">${esc(data.pipelineId)}</strong></span>` : '',
      `<span class="lw-map-chip">${esc(t('w3.mapping.versionInfo', data.configVersion, data.catalogVersion))}</span>`,
      `<span class="lw-map-chip lw-map-chip--muted">v${esc(String(data.formatVersion))}</span>`,
      `<span class="lw-map-chip lw-map-chip--mono" title="${esc(data.schemaFingerprint || '')}">schema ${esc(shortHash(data.schemaFingerprint))}</span>`,
      data.mappingHash ? `<span class="lw-map-chip lw-map-chip--mono" title="${esc(data.mappingHash)}">${esc(t('w3.mapping.mappingHash'))} ${esc(shortHash(data.mappingHash))}</span>` : '',
      `<span class="lw-map-chip lw-map-chip--muted">${esc(t('w3.mapping.columnsCount', (data.columns || []).length))}</span>`
    ].join('');
    return `<div class="lw-map__head">
        <div>
          <h3 class="lw-map__title">${esc(t('w3.mapping.title'))}</h3>
          <p class="lw-map__sub">${esc(t('w3.mapping.subtitle'))}</p>
        </div>
        <div class="lw-map__actions">
          ${jumps.join('')}
          <button type="button" class="lw-map-btn lw-map-btn--small" data-lw-action="refresh-merge" ${st.loading ? 'disabled' : ''}>${esc(t(st.loading ? 'w3.mapping.loading' : 'w3.mapping.refresh'))}</button>
        </div>
      </div>
      <div class="lw-map__context">${chips}</div>`;
  }

  function renderSummary(data) {
    const counts = { Decided: 0, NeedsConfirmation: 0, Blocked: 0 };
    for (const column of data.columns || []) {
      const key = column.status === 'Decided' ? 'Decided' : column.status === 'NeedsConfirmation' ? 'NeedsConfirmation' : 'Blocked';
      counts[key] += 1;
    }
    return `<div class="lw-map__summary">
      <span class="lw-map-stat lw-map-stat--decided"><span class="lw-map-stat__count">${counts.Decided}</span>${esc(t('w3.mapping.status.decided'))}</span>
      <span class="lw-map-stat lw-map-stat--needs"><span class="lw-map-stat__count">${counts.NeedsConfirmation}</span>${esc(t('w3.mapping.status.needs_confirmation'))}</span>
      <span class="lw-map-stat lw-map-stat--blocked"><span class="lw-map-stat__count">${counts.Blocked}</span>${esc(t('w3.mapping.status.blocked'))}</span>
      <span class="lw-map-stat ${data.isDdlReady ? 'lw-map-stat--ready' : 'lw-map-stat--notready'}">${esc(t(data.isDdlReady ? 'w3.mapping.ddlReady' : 'w3.mapping.ddlBlocked'))}</span>
    </div>`;
  }

  function renderColumn(index, column, changedSet) {
    const draft = st.drafts.get(column.columnName) || blankDraft();
    const currentSavedDraft = draftFromOverride(column.currentOverride);
    const rowDirty = !sameDraft(draft, currentSavedDraft);
    const slug = statusSlug(column.status);
    const changed = changedSet.has(column.columnName);
    const editable = canEdit() && !st.busySave;
    const disabled = editable ? '' : ' disabled';
    const tags = [];
    if (column.isPrimaryKey) tags.push(`<span class="lw-map-tag">${esc(t('w3.mapping.primaryKey'))}</span>`);
    tags.push(`<span class="lw-map-tag">${esc(column.nullable ? t('w3.mapping.nullable') : t('w3.mapping.notNull'))}</span>`);
    if (column.overridden) tags.push(`<span class="lw-map-tag lw-map-tag--override">${esc(t('w3.mapping.overrideBadge'))}</span>`);
    if (column.isLossy === true) tags.push(`<span class="lw-map-tag lw-map-tag--lossy">${esc(t('w3.mapping.lossyBadge'))}</span>`);

    const facts = [
      `<div class="lw-map-fact"><span class="lw-map-fact__label">${esc(t('w3.mapping.sourcePrecision'))}</span>${valueHtml(column.sourcePrecision)}</div>`,
      `<div class="lw-map-fact"><span class="lw-map-fact__label">${esc(t('w3.mapping.sourceScale'))}</span>${valueHtml(column.sourceScale)}</div>`,
      column.maxLength != null
        ? `<div class="lw-map-fact"><span class="lw-map-fact__label">${esc(t('w3.mapping.maxLength'))}</span>${valueHtml(column.maxLength)}</div>`
        : '',
      `<div class="lw-map-fact"><span class="lw-map-fact__label">${esc(t('w3.mapping.canonicalType'))}</span><span class="lw-map-fact__value">${esc(column.canonicalType)}</span></div>`
    ].join('');

    const resolve = [];
    if (column.decision) {
      resolve.push(
        `<div class="lw-map-kv__row"><span class="lw-map-kv__key">${esc(t('w3.mapping.decision'))}</span><span class="lw-map-kv__value lw-map-kv__value--mono">${esc(column.decision.targetType)}</span></div>`
      );
      resolve.push(
        `<div class="lw-map-kv__row"><span class="lw-map-kv__key">${esc(t('w3.mapping.ruleSource'))}</span><span class="lw-map-kv__value">${esc(ruleText(column.decision.ruleSource))}</span></div>`
      );
    } else if (column.candidate) {
      resolve.push(
        `<div class="lw-map-kv__row"><span class="lw-map-kv__key">${esc(t('w3.mapping.candidate'))}</span><span class="lw-map-kv__value lw-map-kv__value--mono">${esc(column.candidate.targetType)}</span></div>`
      );
      resolve.push(
        `<div class="lw-map-kv__row"><span class="lw-map-kv__key">${esc(t('w3.mapping.ruleSource'))}</span><span class="lw-map-kv__value">${esc(ruleText(column.candidate.ruleSource))}</span></div>`
      );
    }
    if (column.blockerCode) {
      resolve.push(
        `<div class="lw-map-reason">${codeHtml(column.blockerCode)} ${esc(reasonText(column.blockerCode))}</div>`
      );
    }
    if (column.reasonCode) {
      resolve.push(`<div class="lw-map-reason">${codeHtml(column.reasonCode)} ${esc(reasonText(column.reasonCode))}</div>`);
    }
    if (column.isLossy === true) {
      const confirmedReason = column.decision && column.decision.confirmationReason;
      resolve.push(
        `<div class="lw-map-reason lw-map-hint--warn">${esc(confirmedReason ? t('w3.mapping.risk.lossyConfirmed', confirmedReason) : t('w3.mapping.risk.lossy'))}</div>`
      );
    } else if (column.status !== 'Decided') {
      resolve.push(`<div class="lw-map-reason">${esc(t('w3.mapping.confirmRequired'))}</div>`);
    }
    if (column.suggestionCode) {
      resolve.push(
        `<div class="lw-map-hint">${esc(t('w3.mapping.suggestion'))}: ${codeHtml(column.suggestionCode)} ${esc(reasonText(column.suggestionCode))}</div>`
      );
    }
    if (column.defaultTargetType) {
      resolve.push(
        `<div class="lw-map-hint">${esc(t('w3.mapping.defaultTarget'))}: <span class="lw-map-mono">${esc(column.defaultTargetType)}</span> [${esc(statusLabel(column.defaultStatus))}]</div>`
      );
    }

    const selectOptions = [`<option value="">${esc(t('w3.mapping.kindDefault'))}</option>`]
      .concat(
        KINDS.map(
          (kind) =>
            `<option value="${kind}" ${draft.kind === kind ? 'selected' : ''}>${esc(kind)}</option>`
        )
      )
      .join('');
    const kindField = `
      <label class="lw-map-field lw-map-field--kind">
        <span>${esc(t('w3.mapping.kindLabel'))}</span>
        <select data-lw-field="kind" data-lw-focus="c${index}:kind" aria-label="${esc(t('w3.mapping.aria.targetType'))}"${disabled}>${selectOptions}</select>
      </label>`;
    let numericFields = '';
    if (draft.kind === 'DECIMAL') {
      numericFields = `
        <label class="lw-map-field lw-map-field--numeric">
          <span>${esc(t('w3.mapping.precisionLabel'))}</span>
          <input type="number" min="1" max="38" step="1" inputmode="numeric" data-lw-field="precision" data-lw-focus="c${index}:precision" value="${esc(draft.precision)}"${disabled}>
        </label>
        <label class="lw-map-field lw-map-field--numeric">
          <span>${esc(t('w3.mapping.scaleLabel'))}</span>
          <input type="number" min="0" max="38" step="1" inputmode="numeric" data-lw-field="scale" data-lw-focus="c${index}:scale" value="${esc(draft.scale)}"${disabled}>
        </label>`;
    } else if (draft.kind === 'VARCHAR') {
      numericFields = `
        <label class="lw-map-field lw-map-field--numeric">
          <span>${esc(t('w3.mapping.lengthLabel'))}</span>
          <input type="number" min="1" max="65533" step="1" inputmode="numeric" data-lw-field="length" data-lw-focus="c${index}:length" value="${esc(draft.length)}"${disabled}>
        </label>`;
    }
    const ruleHint =
      draft.kind === 'DECIMAL'
        ? t('w3.mapping.decimalRule')
        : draft.kind === 'VARCHAR'
          ? t('w3.mapping.varcharRule')
          : draft.kind
            ? ''
            : t('w3.mapping.freeSqlHint');
    const confirmBlock = draft.kind
      ? `<label class="lw-map-check">
            <input type="checkbox" data-lw-field="confirmed" data-lw-focus="c${index}:confirmed" aria-label="${esc(t('w3.mapping.aria.confirmLossy'))}" ${draft.confirmed ? 'checked' : ''}${disabled}>
            <span>${esc(t('w3.mapping.confirmLossy'))}</span>
          </label>
          <label class="lw-map-field lw-map-field--reason">
            <span>${esc(t('w3.mapping.reasonLabel'))}</span>
            <textarea rows="1" data-lw-field="reason" data-lw-focus="c${index}:reason" aria-label="${esc(t('w3.mapping.aria.reason'))}" placeholder="${esc(t('w3.mapping.reasonPlaceholder'))}"${disabled}>${esc(draft.reason)}</textarea>
          </label>`
      : '';
    let confirmHint = '';
    if (draft.kind) {
      const built = buildOverride(column.columnName, draft);
      if (built.override && isLossyTarget(column, built.override) && (!draft.confirmed || !String(draft.reason || '').trim())) {
        confirmHint = `<div class="lw-map-hint lw-map-hint--warn">${esc(t('w3.mapping.confirmRequired'))}</div>`;
      } else if (built.override && !isLossyTarget(column, built.override) && !draft.confirmed) {
        confirmHint = `<div class="lw-map-hint">${esc(t('w3.mapping.sameAsDefault'))}</div>`;
      }
    }
    const savedDesc = column.currentOverride
      ? (() => {
          const override = column.currentOverride;
          const target =
            override.targetType ||
            (override.precision != null || override.scale != null
              ? `DECIMAL(${override.precision != null ? override.precision : '?'}, ${override.scale != null ? override.scale : '?'})`
              : '?');
          const stateText = override.confirmed ? t('w3.mapping.rule.Confirmed') : t('w3.mapping.status.needs_confirmation');
          const reasonTextValue = override.reason ? ` · ${override.reason}` : '';
          return `${target} · ${stateText}${reasonTextValue}`;
        })()
      : t('w3.mapping.noOverride');

    return `<article class="lw-map-col lw-map-col--${slug}${changed ? ' lw-map-col--changed' : ''}" data-lw-column="${esc(column.columnName)}" role="listitem">
      <div class="lw-map-col__cell">
        <div class="lw-map-col__name"><code class="lw-map-mono">${esc(column.columnName)}</code><span class="lw-map-col__native">${esc(column.nativeType)}</span>${tags.join('')}</div>
        <div class="lw-map-facts">${facts}</div>
        <p class="lw-map-hint">${esc(t('w3.mapping.unstatedHint'))}</p>
      </div>
      <div class="lw-map-col__cell lw-map-col__cell--resolve">
        <div class="lw-map-col__name">${statusBadge(column.status)}${column.targetCanonicalType ? `<span class="lw-map-tag">${esc(t('w3.mapping.canonicalType'))} ${esc(column.targetCanonicalType)}</span>` : ''}</div>
        <div class="lw-map-kv">${resolve.join('')}</div>
      </div>
      <div class="lw-map-col__cell lw-map-col__cell--editor">
        <div class="lw-map-editor${draft.kind ? '' : ' is-empty'}" data-lw-col="${esc(column.columnName)}">
          <div class="lw-map-editor__row">${kindField}${numericFields}</div>
          ${confirmBlock}
          ${ruleHint ? `<div class="lw-map-hint">${esc(ruleHint)}</div>` : ''}
          ${confirmHint}
          <div class="lw-map-editor__actions">
            <span class="lw-map-editor__status">${esc(rowDirty ? `${t('w3.mapping.draft')} · ${savedDesc}` : `${t('w3.mapping.currentOverride')}: ${savedDesc}`)}</span>
            <span>
              <button type="button" class="lw-map-btn lw-map-btn--small lw-map-btn--ghost" data-lw-action="reset-column" data-lw-col="${esc(column.columnName)}" ${!(draft.kind || column.currentOverride) || !editable ? 'disabled' : ''}>${esc(t('w3.mapping.resetDefault'))}</button>
              <button type="button" class="lw-map-btn lw-map-btn--small lw-map-btn--ghost" data-lw-action="revert-column" data-lw-col="${esc(column.columnName)}" ${!rowDirty || !editable ? 'disabled' : ''}>${esc(t('w3.mapping.revertDraft'))}</button>
            </span>
          </div>
        </div>
      </div>
    </article>`;
  }

  function renderBlockers(blockers) {
    if (!blockers || blockers.length === 0) return '';
    const items = blockers
      .map((blocker) => {
        const codes = [];
        if (blocker.blockerCode) {
          codes.push(`${codeHtml(blocker.blockerCode)} ${esc(reasonText(blocker.blockerCode))}`);
        }
        if (blocker.reasonCode) {
          codes.push(`${codeHtml(blocker.reasonCode)} ${esc(reasonText(blocker.reasonCode))}`);
        }
        if (blocker.suggestionCode) {
          codes.push(`${esc(t('w3.mapping.suggestion'))}: ${codeHtml(blocker.suggestionCode)} ${esc(reasonText(blocker.suggestionCode))}`);
        }
        return `<li><code class="lw-map-mono">${esc(blocker.columnName)}</code>${statusBadge(blocker.status)}${codes.join(' ')}</li>`;
      })
      .join('');
    return `<ul class="lw-map-blockers">${items}</ul>`;
  }

  function renderPreviewCard() {
    const data = st.data;
    const freshPreview = st.preview;
    const stale = !!(freshPreview && st.previewFp !== currentFp());
    const head = `<div class="lw-map-card__head"><h4 class="lw-map-card__title">${esc(t('w3.mapping.preview.title'))}</h4><span class="lw-map-card__note">${esc(t('w3.mapping.preview.readonly'))}</span></div>`;
    if (st.previewErrors && st.previewErrors.length > 0) {
      return `<section class="lw-map-card" aria-label="${esc(t('w3.mapping.preview.title'))}">${head}<div class="lw-map-card__body">
        ${renderErrorList(st.previewErrors, 'w3.mapping.error.title')}
        <p class="lw-map-card__note">${esc(t('w3.mapping.preview.readonly'))}</p>
      </div></section>`;
    }
    if (!freshPreview) {
      return `<section class="lw-map-card" aria-label="${esc(t('w3.mapping.preview.title'))}">${head}<div class="lw-map-card__body">
        <p class="lw-map-card__note">${esc(t('w3.mapping.preview.notRun'))}</p>
        ${data && data.impact ? renderImpact(data.impact) : ''}
      </div></section>`;
    }
    const preview = freshPreview;
    const blockerCount = Array.isArray(preview.blockers) ? preview.blockers.length : 0;
    const changes = Array.isArray(preview.changes) ? preview.changes : [];
    let changesHtml = `<p class="lw-map-card__note">${esc(t('w3.mapping.changes.none'))}</p>`;
    if (changes.length > 0) {
      const rows = changes
        .map((change) => {
          const before = change.currentTargetType ? `<span class="lw-map-mono">${esc(change.currentTargetType)}</span>` : '—';
          const after = change.projectedTargetType ? `<span class="lw-map-mono">${esc(change.projectedTargetType)}</span>` : '—';
          const status = change.warningCode
            ? `${codeHtml(change.warningCode)} ${esc(reasonText(change.warningCode) || '')}`
            : esc(statusLabel('Decided'));
          return `<tr><td><code class="lw-map-mono">${esc(change.sourceColumn)}</code></td><td>${before}<div class="lw-map-card__note">${esc(ruleText(change.currentRuleSource || ''))}</div></td><td><span class="lw-map-changes__arrow">→</span> ${after}<div class="lw-map-card__note">${esc(ruleText(change.projectedRuleSource || ''))}</div></td><td>${status}${change.blockerCode ? `<div>${codeHtml(change.blockerCode)} ${esc(reasonText(change.blockerCode))}</div>` : ''}</td></tr>`;
        })
        .join('');
      changesHtml = `<table class="lw-map-changes">
        <thead><tr><th>${esc(t('w3.mapping.changes.column'))}</th><th>${esc(t('w3.mapping.changes.before'))}</th><th>${esc(t('w3.mapping.changes.after'))}</th><th>${esc(t('w3.mapping.changes.status'))}</th></tr></thead>
        <tbody>${rows}</tbody>
      </table>`;
    }
    const blockersHtml =
      blockerCount > 0
        ? `<div class="lw-map-card__head"><h4 class="lw-map-card__title">${esc(t('w3.mapping.blockers.title'))}</h4><span class="lw-map-card__note">${esc(t('w3.mapping.blockers.count', blockerCount))}</span></div><div class="lw-map-card__body">${renderBlockers(preview.blockers)}</div>`
        : '';
    const ddlHtml =
      preview.isDdlReady && preview.ddlPreview
        ? `<div class="lw-map-card__head"><h4 class="lw-map-card__title">${esc(t('w3.mapping.preview.ddlLabel'))}</h4><span class="lw-map-card__note">${esc(t('w3.mapping.preview.ddlReady'))}</span></div><div class="lw-map-card__body"><pre class="lw-map-ddl">${esc(preview.ddlPreview)}</pre></div>`
        : `<div class="lw-map-card__body"><p class="lw-map-card__note">${esc(t('w3.mapping.preview.ddlBlocked', blockerCount))}</p></div>`;
    return `<section class="lw-map-card" aria-label="${esc(t('w3.mapping.preview.title'))}">${head}<div class="lw-map-card__body">
      <p class="lw-map-hint lw-map-hint--warn" data-lw-live="preview-stale"${stale ? '' : ' hidden'}>${esc(t('w3.mapping.preview.stale'))}</p>
      <p class="lw-map-card__note">${preview.isDdlReady ? esc(t('w3.mapping.preview.ddlReady')) : esc(t('w3.mapping.preview.ddlBlocked', blockerCount))}</p>
      ${renderImpact(preview.impact)}
      <h4 class="lw-map-card__title" style="margin-top:12px">${esc(t('w3.mapping.changes.title'))}</h4>
      ${changesHtml}
    </div>${blockersHtml}${ddlHtml}</section>`;
  }

  function saveDisabled() {
    if (!st.data) return true;
    if (st.loading || st.busySave || st.busyPreview) return true;
    if (!st.data.canEdit) return true;
    if (st.conflict && ['version', 'catalog', 'schema', 'editing'].includes(st.conflict.kind)) return true;
    return false;
  }

  function renderFooter() {
    const dirty = isDirty();
    return `<footer class="lw-map__footer">
      <div class="lw-map__footmeta">
        <span class="lw-map__footstate" data-lw-live="dirty" data-state="${dirty ? 'dirty' : 'clean'}">${esc(t(dirty ? 'w3.mapping.unsaved' : 'w3.mapping.clean'))}</span>
        ${st.lastSaved ? `<span class="lw-map-chip lw-map-chip--mono">config ${esc(st.lastSaved.configVersion)} · ${esc(shortHash(st.lastSaved.mappingHash))}</span>` : ''}
        <span class="lw-map-hint">${esc(t('w3.mapping.preview.readonly'))}</span>
      </div>
      <div class="lw-map__footactions">
        <button type="button" class="lw-map-btn" data-lw-action="preview" ${st.loading || st.busyPreview || st.busySave ? 'disabled' : ''}>${esc(t(st.busyPreview ? 'w3.mapping.previewing' : 'w3.mapping.preview'))}</button>
        <button type="button" class="lw-map-btn lw-map-btn--primary" data-lw-action="save" ${saveDisabled() ? 'disabled' : ''}>${esc(t(st.busySave ? 'w3.mapping.saving' : 'w3.mapping.save'))}</button>
      </div>
    </footer>`;
  }

  function template() {
    if (!st.data) {
      if (st.loading) {
        return `<div class="lw-map" aria-busy="true"><p class="lw-map-loading">${esc(t('w3.mapping.loading'))}</p></div>`;
      }
      if (st.loadError) {
        const code = st.loadError.code ? ` ${codeHtml(st.loadError.code)}` : '';
        const detail = st.loadError.detail ? ` <span class="lw-map-hint">${esc(st.loadError.detail)}</span>` : '';
        return `<div class="lw-map" role="region" aria-label="${esc(t('w3.mapping.aria.panel'))}">
          ${renderBanner('error', t('w3.mapping.loadFailed'), `${code}${detail}`, `<button type="button" class="lw-map-btn lw-map-btn--small" data-lw-action="refresh-drop">${esc(t('w3.mapping.retry'))}</button>`)}
        </div>`;
      }
      return `<div class="lw-map"><p class="lw-map-loading">${esc(t('w3.mapping.loading'))}</p></div>`;
    }
    const data = st.data;
    if (!Array.isArray(data.columns) || data.columns.length === 0) {
      return `<div class="lw-map" role="region" aria-label="${esc(t('w3.mapping.aria.panel'))}">
        ${renderHeader(data)}
        ${renderBanner('info', t('w3.mapping.empty'), '', '')}
        ${renderNotice()}
      </div>`;
    }
    const changedSet = new Set();
    if (st.preview && st.previewFp === currentFp() && Array.isArray(st.preview.columns)) {
      for (const item of st.preview.columns) {
        if (item && item.changed) changedSet.add(item.columnName);
      }
    }
    const banners = [];
    if (!data.canEdit) banners.push(renderBanner('warn', t('w3.mapping.readonly'), '', ''));
    banners.push(renderConflict());
    banners.push(renderNotice());
    banners.push(renderErrorList(st.saveErrors, 'w3.mapping.error.title'));
    const columnsHtml = data.columns.map((column, index) => renderColumn(index, column, changedSet)).join('');
    return `<div class="lw-map" role="region" aria-label="${esc(t('w3.mapping.aria.panel'))}">
      ${renderHeader(data)}
      ${renderSummary(data)}
      ${banners.join('')}
      ${renderImpact(data.impact)}
      <div class="lw-map__cols" role="list">${columnsHtml}</div>
      ${renderPreviewCard()}
      ${renderFooter()}
    </div>`;
  }

  function render() {
    if (st.disposed) return;
    const active = document.activeElement;
    const focusKey = active && container.contains(active) ? active.getAttribute('data-lw-focus') : null;
    const html = template();
    try {
      container.innerHTML = html;
      renderFailures = 0;
    } catch (error) {
      // A blur/change chain can still hold the previous nodes while the browser fixes up focus.
      // Never surface a synchronous NotFoundError: retry in a fresh macrotask after that dispatch.
      if (++renderFailures > 3) throw error;
      scheduleRender();
      return;
    }
    if (focusKey) {
      const target = container.querySelector(`[data-lw-focus="${focusKey.replace(/"/g, '\\"')}"]`);
      if (target && typeof target.focus === 'function') {
        try {
          target.focus({ preventScroll: true });
        } catch {
          // ignore focus restoration edge cases
        }
      }
    }
  }

  // Structural edits (target type / confirmation checkbox) change the editor shape, so they need
  // a full re-render. Deferring it to a macrotask keeps us out of the browser's blur/change/focus
  // dispatch, where replacing innerHTML synchronously throws NotFoundError and can swallow the
  // user's next click (e.g. "Preview draft" or the next column's select).
  function scheduleRender() {
    if (st.disposed || renderPending) return;
    renderPending = true;
    window.setTimeout(() => {
      renderPending = false;
      if (!st.disposed) render();
    }, 0);
  }

  function updateLive() {
    if (st.disposed || !st.data) return;
    const root = container.querySelector('.lw-map');
    if (!root) return;
    const dirty = isDirty();
    const dirtyEl = root.querySelector('[data-lw-live="dirty"]');
    if (dirtyEl) {
      dirtyEl.textContent = dirty ? t('w3.mapping.unsaved') : t('w3.mapping.clean');
      dirtyEl.dataset.state = dirty ? 'dirty' : 'clean';
    }
    const staleEl = root.querySelector('[data-lw-live="preview-stale"]');
    if (staleEl) staleEl.hidden = !(st.preview && st.previewFp !== currentFp());
    const saveBtn = root.querySelector('[data-lw-action="save"]');
    if (saveBtn) saveBtn.disabled = saveDisabled();
    const previewBtn = root.querySelector('[data-lw-action="preview"]');
    if (previewBtn) previewBtn.disabled = st.loading || st.busyPreview || st.busySave;
  }

  // ---------------------------------------------------------------- events

  function updateDraftField(columnName, field, rawValue, isChange) {
    const column = st.data && st.data.columns.find((item) => item.columnName === columnName);
    if (!column) return;
    const current = copyDraft(st.drafts.get(columnName));
    if (!DRAFT_FIELDS.includes(field)) return;
    if (field === 'confirmed') {
      current.confirmed = !!rawValue;
    } else if (field === 'kind') {
      const nextKind = KINDS.includes(rawValue) ? rawValue : '';
      if (nextKind !== current.kind) {
        current.kind = nextKind;
        if (nextKind === 'DECIMAL') {
          const source =
            parseTargetType(column.defaultTargetType) ||
            (column.candidate ? parseTargetType(column.candidate.targetType) : null) ||
            parseTargetType(column.currentOverride && column.currentOverride.targetType);
          current.precision = source && source.kind === 'DECIMAL' ? source.precision : '';
          current.scale = source && source.kind === 'DECIMAL' ? source.scale : '';
        } else if (nextKind === 'VARCHAR') {
          const source =
            parseTargetType(column.defaultTargetType) ||
            (column.candidate ? parseTargetType(column.candidate.targetType) : null) ||
            parseTargetType(column.currentOverride && column.currentOverride.targetType);
          current.length = source && source.kind === 'VARCHAR' ? source.length : '';
        }
        if (!nextKind) {
          current.confirmed = false;
          current.reason = '';
        }
      }
    } else {
      current[field] = rawValue == null ? '' : String(rawValue);
    }
    st.drafts.set(columnName, current);
    const structural = field === 'kind' || field === 'confirmed';
    if (isChange) {
      st.saveErrors = null;
      // Text/number inputs and the reason textarea only need the live footer state updated.
      // Replacing container.innerHTML here would destroy the very input that is blurring and
      // swallow the next click/select. Only shape-changing fields schedule a full re-render.
      if (structural) scheduleRender();
      else updateLive();
    } else {
      updateLive();
    }
  }

  function onClick(event) {
    const button = event.target && event.target.closest ? event.target.closest('[data-lw-action]') : null;
    if (!button || !container.contains(button)) return;
    const action = button.getAttribute('data-lw-action');
    if (action === 'preview') previewDraft();
    else if (action === 'save') saveDraft();
    else if (action === 'refresh-merge') load(true);
    else if (action === 'refresh-drop') load(false);
    else if (action === 'reset-column') resetColumn(button.getAttribute('data-lw-col') || '');
    else if (action === 'revert-column') revertColumn(button.getAttribute('data-lw-col') || '');
    else if (action === 'jump-preflight') navigate('preflight');
    else if (action === 'jump-recovery') navigate('recovery');
  }

  function onChange(event) {
    const field = event.target && event.target.getAttribute ? event.target.getAttribute('data-lw-field') : null;
    if (!field) return;
    const holder = event.target.closest('[data-lw-col]');
    if (!holder) return;
    const columnName = holder.getAttribute('data-lw-col');
    const value = field === 'confirmed' ? !!event.target.checked : event.target.value;
    updateDraftField(columnName, field, value, true);
  }

  function onInput(event) {
    const field = event.target && event.target.getAttribute ? event.target.getAttribute('data-lw-field') : null;
    if (!field || field === 'kind' || field === 'confirmed') return;
    const holder = event.target.closest('[data-lw-col]');
    if (!holder) return;
    updateDraftField(holder.getAttribute('data-lw-col'), field, event.target.value, false);
  }

  container.addEventListener('click', onClick, { signal: abort.signal });
  container.addEventListener('change', onChange, { signal: abort.signal });
  container.addEventListener('input', onInput, { signal: abort.signal });

  function dispose() {
    if (st.disposed) return;
    st.disposed = true;
    st.loadingSeq++;
    st.previewSeq++;
    st.saveSeq++;
    try {
      abort.abort();
    } catch {
      // ignore
    }
    if (handleRegistry && handleRegistry.get(container) === handle) handleRegistry.delete(container);
    try {
      if (container.innerHTML) container.innerHTML = '';
    } catch {
      // ignore
    }
  }

  const handle = {
    dispose,
    refresh() {
      if (!st.disposed) load(false);
    }
  };
  if (handleRegistry) handleRegistry.set(container, handle);

  // Initial state: a loading row, then GET /api/tables/{name}/mapping.
  render();
  load(false);
  return handle;
}

/**
 * Open the same mapping panel in an owned, accessible drawer overlay appended to document.body.
 * Returns { close(), dispose() } (both idempotent).
 */
export function openMappingDrawer(options = {}) {
  const tableName = String(options.tableName || '').trim();
  if (!tableName) throw new TypeError('openMappingDrawer requires options.tableName');
  ensureStyle();
  const previousFocus = document.activeElement;
  const overlay = document.createElement('div');
  overlay.className = 'lw-map-drawer';
  overlay.setAttribute('role', 'dialog');
  overlay.setAttribute('aria-modal', 'true');
  overlay.setAttribute('aria-label', t('w3.mapping.aria.drawer'));
  overlay.innerHTML = `<div class="lw-map-drawer__panel" role="document">
      <div class="lw-map-drawer__head">
        <h2 class="lw-map-drawer__title">${esc(t('w3.mapping.drawer.title', tableName))}</h2>
        <button type="button" class="lw-map-drawer__close" data-lw-drawer-close aria-label="${esc(t('w3.mapping.aria.close'))}">${esc(t('w3.mapping.drawer.close'))}</button>
      </div>
      <div class="lw-map-drawer__body"></div>
    </div>`;
  const body = overlay.querySelector('.lw-map-drawer__body');
  const closeButton = overlay.querySelector('[data-lw-drawer-close]');
  document.body.appendChild(overlay);
  const panel = renderMappingPanel(body, { ...options, tableName });
  let closed = false;

  function onKeyDown(event) {
    if (event.key === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      close();
      return;
    }
    if (event.key !== 'Tab') return;
    const focusable = overlay.querySelectorAll(
      'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])'
    );
    if (focusable.length === 0) return;
    const first = focusable[0];
    const last = focusable[focusable.length - 1];
    if (event.shiftKey && document.activeElement === first) {
      event.preventDefault();
      last.focus();
    } else if (!event.shiftKey && document.activeElement === last) {
      event.preventDefault();
      first.focus();
    }
  }

  function onBackdropClick(event) {
    if (event.target === overlay) close();
  }

  function close() {
    if (closed) return;
    closed = true;
    try {
      document.removeEventListener('keydown', onKeyDown, true);
    } catch {
      // ignore
    }
    overlay.removeEventListener('click', onBackdropClick);
    closeButton.removeEventListener('click', close);
    panel.dispose();
    overlay.remove();
    if (previousFocus && typeof previousFocus.focus === 'function') {
      try {
        previousFocus.focus({ preventScroll: true });
      } catch {
        // ignore
      }
    }
  }

  closeButton.addEventListener('click', close);
  overlay.addEventListener('click', onBackdropClick);
  document.addEventListener('keydown', onKeyDown, true);
  window.setTimeout(() => {
    if (!closed) closeButton.focus();
  }, 0);

  return { close, dispose: close, element: overlay };
}
