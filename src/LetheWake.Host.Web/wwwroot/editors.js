import { t, esc, api, toast, openDrawer, closeDrawer, confirmAction, state, explainFailure, fmtTime } from './ui.js';
import { icon } from './visuals.js';
import { databaseError } from './database.js';
import { available, bindTransforms, connections, headersFor, localized, pluginText, strategies, transformSection, v2 } from './plugins.js';
// W3-05 field-mapping entry. mapping.js only imports ui.js, so there is no editor↔mapping cycle and
// editors.js owns none of the mapping state: the dedicated module renders and persists everything.
import { openMappingDrawer, renderMappingPanel } from './mapping.js';

const text = (key, ...args) => t('web.editor.' + key, ...args);
const list = (value) =>
  String(value || '')
    .split(/[,，]/)
    .map((x) => x.trim())
    .filter(Boolean);
const same = (a, b) => String(a).toLowerCase() === String(b).toLowerCase();
const identifier = /^[A-Za-z_][A-Za-z0-9_$#]{0,127}$/;

function section(title, glyph, content, { collapsible = false, when = '', feature = '' } = {}) {
  const tag = collapsible ? 'details' : 'section';
  const heading = collapsible ? 'summary' : 'h4';
  return `<${tag} class="editor-section" ${when ? `data-when="${when}"` : ''} ${feature ? `data-feature="${feature}"` : ''}>
        <${heading}>${icon(glyph, 16)}${esc(text(title))}${collapsible ? icon('chevron-down', 15) : ''}</${heading}>
        <div class="editor-grid">${content}</div>
    </${tag}>`;
}

function field(name, value, options = {}) {
  const {
    required,
    full,
    hint,
    when,
    feature,
    choices,
    label = name,
    type = 'text',
    min = 1,
    max = 2147483647,
  } = options;
  const id = 'editor-' + name;
  const attrs = `name="${name}" id="${id}" ${required ? 'required' : ''} aria-describedby="${hint ? id + '-hint ' : ''}${id}-error"`;
  const content = esc(Array.isArray(value) ? value.join(', ') : (value ?? ''));
  let control;
  if (choices) {
    const items = choices.map(
      ([key, title]) =>
        `<option value="${esc(key)}" ${same(key, value) ? 'selected' : ''}>${esc(title)}</option>`
    );
    control = `<select ${attrs}>${items.join('')}</select>`;
  } else if (type === 'sql') {
    control = `<textarea ${attrs} rows="8" spellcheck="false">${content}</textarea>`;
  } else {
    const range = type === 'number' ? `min="${min}" max="${max}" step="1"` : '';
    control = `<input ${attrs} type="${type}" ${range} value="${content}" spellcheck="false">`;
  }
  return `<div class="editor-field${full ? ' editor-full' : ''}" ${when ? `data-when="${when}"` : ''} ${feature ? `data-feature="${feature}"` : ''}>
        <label for="${id}">${esc(text(label))}${required ? ' <span aria-hidden="true">*</span>' : ''}</label>
        ${control}
        ${hint ? `<small id="${id}-hint">${esc(text(hint))}</small>` : ''}
        <small id="${id}-error" class="editor-error" role="alert" hidden></small>
    </div>`;
}

function editorFrame(kind, existing, fields) {
  const wide = kind === 'wide';
  const formId = wide ? 'wide-form' : 'table-form';
  const prefix = wide ? 'btn-wed-' : 'btn-ed-';
  const title = text(existing ? (wide ? 'editWide' : 'editTable') : wide ? 'newWide' : 'newTable');
  const note =
    state.config?.canEditTables === false
      ? `<p class="editor-note">${icon('alert', 15)}${esc(text('inMemory'))}</p>`
      : '';
  const footer = `${existing ? `<button class="btn ghost editor-remove" id="${prefix}del" type="button">${icon('trash', 15)}${esc(text('delete'))}</button>` : ''}
        <button class="btn ghost" id="${prefix}cancel" type="button">${esc(t('web.btn.cancel'))}</button>
        <button class="btn primary" id="${prefix}save" type="submit" form="${formId}">${icon('save', 15)}${esc(t('web.btn.save'))}</button>`;
  openDrawer({
    kind: 'editor',
    title,
    sub: existing?.name || state.config?.doris?.database || '',
    body: `<form class="editor" id="${formId}" autocomplete="off" novalidate>
            ${note}${fields}<p id="editor-save-error" class="editor-save-error" role="alert" hidden></p>
        </form>`,
    footer,
  });

  const form = document.getElementById(formId);
  const cancel = document.getElementById(prefix + 'cancel');
  const save = document.getElementById(prefix + 'save');
  const remove = document.getElementById(prefix + 'del');
  const errorBox = document.getElementById('editor-save-error');
  const versioned = v2();
  const base = versioned ? (wide ? '/api/v2/wide-tables' : '/api/v2/pipelines') : wide ? '/api/wide-tables' : '/api/tables';
  const url = existing ? base + '/' + encodeURIComponent(versioned && !wide ? existing.pipelineId : existing.name) : base;
  const requestHeaders = () => (versioned ? headersFor(state.connections) : {});
  let transforms = null;
  let readOnly = false;
  let busy = false;

  function applyReadOnly(message) {
    readOnly = true;
    const note = document.createElement('p');
    note.className = 'editor-note fail';
    note.setAttribute('role', 'alert');
    note.innerHTML = icon('alert', 15) + '<span>' + esc(message) + '</span>';
    form.prepend(note);
    form.inert = true;
    for (const control of form.querySelectorAll('input, select, textarea, button')) control.disabled = true;
    save.disabled = true;
    save.title = message;
  }

  cancel.onclick = closeDrawer;
  form.oninput = (event) => clearError(event.target);
  form.onchange = (event) => clearError(event.target);

  async function persist(payload, deleted) {
    if (busy || (readOnly && !deleted)) return;
    busy = true;
    errorBox.hidden = true;
    save.disabled = cancel.disabled = true;
    if (remove) remove.disabled = true;
    form.inert = true;
    try {
      if (versioned && !deleted) {
        if (wide) {
          payload.target = existing?.target || connections('sink').find(c => c.providerId === 'lethewake.doris')?.name;
        } else {
          if (transforms?.missing?.length) throw new Error(pluginText('restore', transforms.missing[0]));
          payload.source = payload.sourceName;
          payload.target = payload.targetName;
          payload.strategy = payload.incrementalStrategy;
          payload.transforms = transforms?.() || [];
          delete payload.sourceName;
          delete payload.targetName;
          delete payload.incrementalStrategy;
          delete payload.legacyMappingHash;
          const validation = await api('/api/plans/validate', {
            method: 'POST', headers: requestHeaders(),
            body: JSON.stringify({ pipelineId: existing?.pipelineId, changes: payload })
          });
          if (validation.mappingChanged && !await confirmAction({
            title: text('editTable'), message: pluginText('changed'), danger: true
          })) return;
        }
      }
      await api(
        url,
        deleted
          ? { method: 'DELETE', headers: requestHeaders() }
          : {
              method: existing ? 'PUT' : 'POST',
              headers: requestHeaders(),
              body: JSON.stringify(payload),
            }
      );
      // A request may complete after the operator opened another drawer.
      if (form.isConnected) closeDrawer();
      toast(text(deleted ? 'removed' : 'saved'), 'ok');
      if (kind === 'table' && !existing && !deleted) {
        window.dispatchEvent(new CustomEvent('pipeline-created', { detail: { name: payload.name } }));
      } else {
        window.dispatchEvent(
          new CustomEvent('config-saved', {
            detail: { kind, oldName: existing?.name, name: payload.name, deleted },
          })
        );
      }
    } catch (error) {
      // A page-level toast can sit behind the native modal drawer.
      if (form.isConnected && state.drawerKind === 'editor') {
        errorBox.textContent = explainFailure(error.message);
        errorBox.hidden = false;
        errorBox.scrollIntoView({ block: 'nearest' });
      } else {
        toast(error.message, 'error');
      }
    } finally {
      busy = false;
      form.inert = readOnly;
      save.disabled = readOnly;
      cancel.disabled = false;
      if (remove) remove.disabled = false;
    }
  }

  if (existing) {
    remove.onclick = async () => {
      const approved = await confirmAction({
        title: text(wide ? 'deleteWide' : 'deleteTable', existing.name),
        message: text('deleteHint'),
        confirmText: text('delete'),
        danger: true,
      });
      if (approved && form.isConnected) await persist(existing, true);
    };
  }
  form.onsubmit = (event) => {
    event.preventDefault();
    if (busy || readOnly) return;
    const payload = readConfig(form, wide, existing);
    if (payload) void persist(payload, false);
  };

  if (versioned && !wide) {
    let warning = null;
    try {
      transforms = bindTransforms(form, existing);
      if (transforms.missing?.length) warning = transforms.missing.map(id => pluginText('restore', id)).join(' · ');
    } catch (error) {
      transforms = Object.assign(() => [], { missing: ['?'] });
      warning = error.message || pluginText('restore', '?');
    }
    if (warning) applyReadOnly(warning);
  }
  return form;
}

function clearError(control) {
  if (!control.hasAttribute('aria-invalid')) return;
  control.removeAttribute('aria-invalid');
  document.getElementById(control.id + '-error').hidden = true;
}

function fail(control, message) {
  const fieldError = document.getElementById(control.id + '-error');
  fieldError.textContent = message;
  fieldError.hidden = false;
  control.setAttribute('aria-invalid', 'true');
  const advanced = control.closest('details');
  if (advanced) advanced.open = true;
  control.focus();
  return null;
}

const listFields = new Set([
  'columns',
  'primaryKeys',
  'checksumColumns',
  'downstreamMaterializedViews',
  'upstreamTables',
]);
const freeText = new Set(['name', 'description', 'expectedSchemaFingerprint', 'querySql']);

// The read models contain runtime data (latestSync, watermark, …) and use "strategy"
// instead of "incrementalStrategy". Only send configuration fields back to the host.
function readConfig(form, wide, existing) {
  const payload = {};
  if (!wide && existing) {
    // These values bind the pipeline to an existing checkpoint. They are never derived from its editable name.
    payload.pipelineId = existing.pipelineId;
    payload.legacyMappingHash = existing.legacyMappingHash;
  }
  for (const control of form.querySelectorAll('[name]')) {
    const key = control.name;
    clearError(control);
    if (control.closest('[hidden]')) {
      // Switching strategies must not reset settings that are currently out of view.
      if (existing && Object.hasOwn(existing, key)) payload[key] = existing[key];
      continue;
    }
    const value = control.value.trim();
    if (control.required && !value) return fail(control, text('required'));
    if (key === 'initialTime') {
      if (!/(?:Z|[+-]\d{2}:\d{2})$/i.test(value) || !Number.isFinite(Date.parse(value))) {
        return fail(control, text('initialInvalid'));
      }
      payload[key] = value;
    } else if (key === 'initialSequence') {
      // Avoid losing least-significant digits on Oracle's 64-bit sequences.
      if (!/^\d{1,19}$/.test(value) || BigInt(value) > 9223372036854775807n) {
        return fail(control, text('initialSequenceInvalid'));
      }
      payload[key] = value;
    } else if (control.type === 'checkbox') {
      payload[key] = control.checked;
    } else if (control.type === 'number') {
      if (control.validity.badInput || !control.validity.valid) {
        return fail(control, text('range', control.min, control.max));
      }
      payload[key] = value === '' ? null : control.valueAsNumber;
    } else if (control.tagName === 'SELECT') {
      payload[key] = value;
    } else if (listFields.has(key)) {
      const items = key === 'upstreamTables'
        ? list(value).filter((item, index, all) => all.findIndex(other => same(other, item)) === index)
        : list(value);
      if (key === 'upstreamTables' && wide && v2() &&
          items.some(item => !form._allowedUpstreams?.has(item.toLowerCase()) &&
            !(existing?.upstreamTables || []).some(old => same(old, item)))) {
        return fail(control, text('upstreamIncompatible'));
      }
      if (key !== 'upstreamTables' && items.some((item) => !identifier.test(item))) {
        return fail(control, text('invalidName'));
      }
      payload[key] = items;
    } else {
      if (value && (!freeText.has(key) || (key === 'name' && wide)) && !identifier.test(value)) {
        return fail(control, text('invalidName'));
      }
      payload[key] = value || null;
    }
  }

  if (!wide && form.dataset.capabilityChanged === 'true') {
    // A source or target switch is an explicit choice. Ordinary edits retain hidden settings.
    const features = new Set((form.dataset.features || '').split(','));
    if (!features.has('source-schema')) payload.sourceSchema = null;
    if (!features.has('inspect')) {
      payload.partitionColumn = null;
      payload.checksumNumericColumn = null;
      payload.checksumColumns = [];
    }
    if (!features.has('views')) payload.downstreamMaterializedViews = [];
    if (payload.incrementalStrategy !== 'OracleMlog') {
      payload.oracleMlogTable = null;
      payload.mlogMaxBatchRows = null;
      payload.dedicatedOracleMlog = false;
      payload.purgeOracleMlogAfterSync = false;
      payload.initialSequence = null;
    }
    if (payload.incrementalStrategy !== 'UpdateTime') {
      payload.updateTimeColumn = null;
      payload.initialTime = null;
    }
  }

  if (
    !wide &&
    payload.incrementalStrategy === 'OracleMlog' &&
    payload.purgeOracleMlogAfterSync &&
    !payload.dedicatedOracleMlog
  ) {
    return fail(form.elements.namedItem('dedicatedOracleMlog'), text('dedicatedRequired'));
  }

  const rows = wide ? state.wideTables : state.tables;
  if (rows.some((row) => same(row.name, payload.name) && (!existing || !same(existing.name, row.name)))) {
    return fail(form.elements.namedItem('name'), text('duplicate'));
  }
  return payload;
}

function showConditionalFields(form, selected) {
  for (const node of form.querySelectorAll('[data-when]')) {
    node.hidden = node.dataset.when !== selected;
  }
}

export function openTableEditor(existing = null, defaults = {}) {
  const versioned = v2();
  const sources = versioned ? connections('source').map(c => ({ name: c.name, kind: c.providerId })) : state.config?.sources || [];
  const sinks = versioned ? connections('sink') : [];
  const targets = sinks.map(c => {
    const descriptor = available('sink').find(d => d.id === c.providerId);
    return [c.name, c.name + ' · ' + (descriptor ? localized(descriptor) : c.providerId)];
  });
  const v = existing || {};
  const initialSource = existing?.sourceName ||
    (sources.some(s => s.name === defaults.source) ? defaults.source : sources[0]?.name);
  const initialTarget = existing?.targetName ||
    (sinks.some(s => s.name === defaults.target) ? defaults.target : sinks[0]?.name);
  const options = sources.map((s) => {
    const descriptor = versioned ? available('source').find(d => d.id === s.kind) : null;
    return [s.name, s.name + ' · ' + (descriptor ? localized(descriptor) : s.kind)];
  });
  if (!options.length) options.push(['', text('noSource')]);
  else if (existing && !sources.some((s) => same(s.name, v.sourceName)))
    options.unshift(['', text('missingSource')]);

  const strategy = v.strategy || v.incrementalStrategy ||
    (versioned ? strategies(available('source').find(d => d.id === sources.find(s => s.name === initialSource)?.kind))[0] : null)
    || 'UpdateTime';
  const requiredNumber = { type: 'number', required: true };
  const body =
    `<p class="editor-guide">${esc(text('essentialHint'))}</p>` +
    section(
      'identity',
      'database',
      field('name', v.name, { label: 'tableName', required: true }) +
        field('sourceName', initialSource, { choices: options, required: true, label: versioned ? 'sourceConnection' : 'sourceName' }) +
        (versioned ? field('targetName', initialTarget, { choices: targets, required: true, label: 'targetConnection' }) : '') +
        field('sourceSchema', v.sourceSchema, { feature: 'source-schema' }) +
        field('sourceTable', v.sourceTable, { label: versioned ? 'sourceObject' : 'sourceTable', required: true }) +
        field('targetTable', v.targetTable, { label: versioned ? 'targetObject' : 'targetTable', required: true, full: !versioned }) +
        `<p class="editor-context editor-full" id="editor-context"></p>`
    ) +
    section(
      'syncMode',
      'table',
      field('incrementalStrategy', strategy, {
        required: true,
        choices: [
          ['UpdateTime', text('byTime')],
          ['OracleMlog', text('byMlog')],
          ...(versioned ? [['orderedSequence', text('bySequence')], ['full', text('fullOnly')]] : []),
          ...(versioned ? [...new Set(available('source').flatMap(strategies))]
            .filter(id => id.startsWith('strategy.')).map(id => [id, id]) : []),
        ],
      }) +
        field('primaryKeys', v.primaryKeys, { hint: 'multi' }) +
        field('partitionColumn', v.partitionColumn, { hint: 'immutable', feature: 'inspect' }) +
        field('updateTimeColumn', v.updateTimeColumn, { when: 'UpdateTime', hint: 'updateHint' }) +
        field('lookbackSeconds', v.lookbackSeconds ?? 120, {
          ...requiredNumber,
          min: 0,
          when: 'UpdateTime',
        }) +
        field('oracleMlogTable', v.oracleMlogTable, { when: 'OracleMlog', required: true }) +
        field('mlogMaxBatchRows', existing ? v.mlogMaxBatchRows : 200000, {
          when: 'OracleMlog',
          type: 'number',
        }) +
        `<div class="editor-field editor-full" data-when="OracleMlog">
            <label class="editor-switch"><input type="checkbox" name="dedicatedOracleMlog" id="editor-dedicatedOracleMlog" ${v.dedicatedOracleMlog ? 'checked' : ''}>${esc(text('dedicated'))}</label>
            <small id="editor-dedicatedOracleMlog-error" class="editor-error" role="alert" hidden></small>
            <label class="editor-switch"><input type="checkbox" name="purgeOracleMlogAfterSync" ${v.purgeOracleMlogAfterSync ? 'checked' : ''}>${esc(text('purgeOracleMlogAfterSync'))}</label>
            <small>${esc(text('purgeHint'))}</small>
        </div>`
    ) +
    section(
      'initial',
      'clock',
      field('initialization', v.initialization ?? 'RequireFull', {
        required: true,
        hint: 'initialHint',
        choices: [
          ['RequireFull', text('requireFull')],
          ['FromTime', text('fromTime')],
          ['FromNow', text('fromNow')],
          ['FromSequence', text('fromSequence')],
        ],
      }) +
        field('initialTime', v.initialTime, { when: 'FromTime', hint: 'initialTimeHint', required: true }) +
        field('initialSequence', v.initialSequence, { when: 'FromSequence', required: true })
    ) +
    (versioned ? `<details class="editor-section editor-transform-wrap"><summary>${icon('settings', 16)}${esc(text('transformAdvanced'))}${icon('chevron-down', 15)}</summary>${transformSection()}</details>` : '') +
    section(
      'checks',
      'check',
      field('checksumNumericColumn', v.checksumNumericColumn) +
        field('checksumColumns', v.checksumColumns, { hint: 'multi' }),
      { collapsible: true, feature: 'inspect' }
    ) +
    section(
      'downstream',
      'link',
      field('downstreamMaterializedViews', v.downstreamMaterializedViews, { full: true, hint: 'multi' }),
      { collapsible: true, feature: 'views' }
    ) +
    section(
      'advanced',
      'settings',
      field('columns', v.columns, { full: true, hint: 'discover' }) +
        field('expectedSchemaFingerprint', v.expectedSchemaFingerprint, { full: true }) +
        field('parallelism', v.parallelism ?? 4, {
          ...requiredNumber,
          max: Math.max(32, v.parallelism || 0),
        }) +
        field('writeParallelism', v.writeParallelism ?? 2, {
          ...requiredNumber,
          max: Math.max(16, v.writeParallelism || 0),
        }) +
        field('batchRowCount', v.batchRowCount ?? 50000, requiredNumber) +
        field('maxBatchBytes', v.maxBatchBytes ?? 33554432, requiredNumber),
      { collapsible: true }
    );

  const form = editorFrame('table', existing, body);
  const probeLabel = state.messages['web.workspace.probe'];
  const manualLabel = state.messages['web.workspace.manual'] || probeLabel;
  const sourceTablesLabel = state.messages['web.workspace.sourceTables'];
  const targetTablesLabel = state.messages['web.workspace.targetTables'];
  const probeAvailable = Boolean(probeLabel || state.messages['web.database.title'] ||
    sourceTablesLabel || targetTablesLabel || versioned);
  if (probeAvailable && !form.inert) {
    for (const role of ['source', 'target']) {
      const input = form.elements.namedItem(role + 'Table');
      const field = form.elements.namedItem(role + 'Name');
      const list = document.createElement('datalist');
      list.id = 'choices-' + role;
      input.setAttribute('list', list.id);
      const load = document.createElement('button');
      load.type = 'button';
      load.className = 'text-link';
      load.textContent = probeLabel || (role === 'source' ? sourceTablesLabel : targetTablesLabel) ||
        state.messages['web.database.title'] || text(role === 'source' ? 'sourceTable' : 'targetTable');
      load.title = manualLabel || load.textContent;
      input.after(list, load);
      const schema = form.elements.namedItem('sourceSchema');
      const refresh = () => {
        const id = versioned && state.connections?.items?.find(c => c.name === field?.value)?.providerId;
        load.hidden = versioned && !['lethewake.oracle','lethewake.mysql','lethewake.doris'].includes(id);
        list.replaceChildren();
      };
      field?.addEventListener('change', refresh);
      if (role === 'source') schema?.addEventListener('input', refresh);
      refresh();
      load.onclick = async () => {
        const name = field?.value || 'Doris', owner = schema?.value || '';
        const params = new URLSearchParams({name, role: role === 'source' ? 'source' : 'sink', schema: owner});
        load.disabled = true;
        try {
          const names = await api('/api/database-connections/tables?' + params, {headers:{'X-LetheWake-Editor':'1'}});
          if (!input.isConnected || name !== (field?.value || 'Doris') || owner !== (schema?.value || '')) return;
          list.replaceChildren(...names.map(value => new Option(value,value)));
          input.focus();
          if (names.length) input.showPicker?.();
          else toast(manualLabel || load.textContent, 'info');
        } catch (e) {
          if (e.name !== 'NotAllowedError') toast(databaseError(e.message), 'error');
        } finally { load.disabled = false; }
      };
    }
  }
  const source = form.elements.namedItem('sourceName');
  const target = form.elements.namedItem('targetName');
  const method = form.elements.namedItem('incrementalStrategy');
  const initial = form.elements.namedItem('initialization');
  const syncStrategy = () => {
    const kind = sources.find((s) => s.name === source.value)?.kind;
    const sourceDescriptor = versioned ? available('source').find(d => d.id === kind) : null;
    const selectedTarget = versioned ? sinks.find(s => s.name === target?.value) : null;
    const targetDescriptor = versioned ? available('sink').find(d => d.id === selectedTarget?.providerId) : null;
    const sourceCaps = sourceDescriptor?.capabilities || [];
    const targetCaps = targetDescriptor?.capabilities || [];
    const features = new Set();
    if (!versioned || ['Oracle', 'MySql'].includes(kind) || kind?.startsWith('lethewake.')) features.add('source-schema');
    if (!versioned || (sourceCaps.includes('partition') && targetCaps.includes('inspect'))) features.add('inspect');
    if (!versioned || targetCaps.includes('refresh')) features.add('views');
    form.dataset.features = [...features].join(',');
    for (const field of form.querySelectorAll('[data-feature]')) field.hidden = !features.has(field.dataset.feature);

    const sourceInstance = versioned ? state.connections?.items?.find(c => c.name === source.value)?.instanceId
      : state.config?.sources?.find(c => c.name === source.value)?.instanceId;
    const targetInstance = versioned ? selectedTarget?.instanceId : state.config?.doris?.clusterId;
    form.querySelector('#editor-context').textContent =
      [sourceInstance && text('sourceInstance', sourceInstance),
        targetInstance && text('targetInstance', targetInstance),
        existing && text('lastSeen', fmtTime(v.latestSync?.finishedAtUtc || v.watermark?.updatedAtUtc))]
        .filter(Boolean).join(' · ') || text('noInstance');
    form.querySelector('label[for="editor-sourceTable"]').firstChild.textContent =
      text(versioned && !kind?.startsWith('lethewake.') ? 'sourceObject' : 'sourceTable') + ' ';
    form.querySelector('label[for="editor-targetTable"]').firstChild.textContent =
      text(!versioned || selectedTarget?.providerId === 'lethewake.doris' ? 'targetTable' : 'targetObject') + ' ';

    const validMethods = versioned ? strategies(sourceDescriptor) :
      (kind === 'Oracle' ? ['UpdateTime', 'OracleMlog'] : ['UpdateTime']);
    for (const option of method.options) option.hidden = option.disabled = !validMethods.includes(option.value);
    if (!validMethods.includes(method.value)) method.value = validMethods[0] || '';
    const usingLog = method.value === 'OracleMlog';
    for (const item of initial.options) {
      const valid =
        item.value === 'RequireFull' ||
        (method.value !== 'full' && (usingLog ? item.value === 'FromSequence'
          : method.value === 'orderedSequence' || method.value.startsWith('strategy.')
            ? item.value === 'FromNow' : item.value !== 'FromSequence'));
      item.hidden = item.disabled = !valid;
    }
    if (initial.selectedOptions[0]?.disabled) initial.value = 'RequireFull';
    for (const field of form.querySelectorAll('[data-when]')) {
      field.hidden = field.dataset.when !== method.value && field.dataset.when !== initial.value;
    }
    if (existing && versioned)
      form.dataset.capabilityChanged = String(
        !same(source.value, existing.sourceName) || !same(target.value, existing.targetName)
      );
  };
  source.addEventListener('change', syncStrategy);
  target?.addEventListener('change', syncStrategy);
  method.addEventListener('change', syncStrategy);
  initial.addEventListener('change', syncStrategy);
  syncStrategy();
}

export function openWideEditor(existing = null) {
  const v = existing || { kind: 'AsyncMv', gracePeriodSeconds: 60, upstreamTables: [] };
  const targetName = existing?.target ||
    connections('sink').find(c => c.providerId === 'lethewake.doris')?.name;
  const upstreams = state.tables.filter(row =>
    !v2() || (same(row.targetName, targetName) && row.targetProviderId === 'lethewake.doris'));
  const body =
    section(
      'definition',
      'table',
      field('name', v.name, { label: 'wideName', required: true }) +
        field('kind', v.kind, {
          required: true,
          choices: [
            ['AsyncMv', text('asyncMv')],
            ['SqlScript', text('sqlScript')],
          ],
        }) +
        field('description', v.description, { full: true }) +
        field('upstreamTables', v.upstreamTables, { full: true, hint: 'upstreamHint' }) +
        `<div class="editor-upstreams editor-full" id="editor-upstreams">
          <small>${esc(text('upstreamAvailable'))}</small>
          <div class="editor-upstream-list">
            ${upstreams.map(row => `<button class="editor-upstream" type="button" data-upstream-name="${esc(row.name)}" aria-pressed="false">
              <span>${esc(row.name)}</span><small>${esc(row.targetTable || '')}</small>
            </button>`).join('') || `<small>${esc(text('upstreamNone'))}</small>`}
          </div>
        </div>`
    ) +
    section(
      'placement',
      'settings',
      field('partitionColumn', v.partitionColumn) +
        field('distributedByColumn', v.distributedByColumn, { hint: 'auto' }) +
        field('gracePeriodSeconds', v.gracePeriodSeconds ?? 60, {
          type: 'number',
          required: true,
          min: 0,
          max: Math.max(86400, v.gracePeriodSeconds || 0),
        }),
      { when: 'AsyncMv' }
    ) +
    `<div class="editor-sql">
        ${field('querySql', v.querySql, { type: 'sql', label: 'query', required: true, hint: v.kind === 'AsyncMv' ? 'queryHint' : 'scriptHint' })}
    </div>`;

  const form = editorFrame('wide', existing, body);
  form._allowedUpstreams = new Set(upstreams.map(row => row.name.toLowerCase()));
  const upstreamInput = form.elements.namedItem('upstreamTables');
  const upstreamButtons = [...form.querySelectorAll('[data-upstream-name]')];
  const syncUpstreams = () => {
    const selected = list(upstreamInput.value);
    upstreamButtons.forEach(button => {
      const checked = selected.some(name => same(name, button.dataset.upstreamName));
      button.setAttribute('aria-pressed', String(checked));
    });
  };
  for (const button of upstreamButtons) {
    button.onclick = () => {
      const names = list(upstreamInput.value);
      const matched = names.findIndex(name => same(name, button.dataset.upstreamName));
      if (matched >= 0) names.splice(matched, 1);
      else names.push(button.dataset.upstreamName);
      upstreamInput.value = names.join(', ');
      syncUpstreams();
      upstreamInput.focus();
    };
  }
  upstreamInput.addEventListener('input', syncUpstreams);
  syncUpstreams();
  const kind = form.elements.namedItem('kind');
  const syncKind = () => {
    const mv = kind.value === 'AsyncMv';
    showConditionalFields(form, kind.value);
    form.querySelector('label[for="editor-querySql"]').firstChild.textContent =
      text(mv ? 'query' : 'sqlScript') + ' ';
    form.querySelector('#editor-querySql-hint').textContent = text(mv ? 'queryHint' : 'scriptHint');
  };
  kind.addEventListener('change', syncKind);
  syncKind();
}

// Open the field-mapping drawer for a saved table. Returns the drawer handle { close(), dispose() }.
export function openMappingEditor(tableName, options = {}) {
  return openMappingDrawer({ ...options, tableName });
}

// Mount the field-mapping panel in a caller-owned element. Returns { dispose(), refresh() }.
export function renderMappingEntry(container, options = {}) {
  return renderMappingPanel(container, options);
}
