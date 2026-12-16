import { $, api, closeDrawer, confirmAction, esc, explainFailure, openDrawer, setDrawerBack, state, t, toast } from './ui.js';
import { icon } from './visuals.js';
import { openProviderDatabase } from './database.js';

export const pluginText = (key, ...args) => t('web.plugins.' + key, ...args);
const msg = pluginText;
const ux = (key, ...args) => t('web.connections.' + key, ...args);
export const v2 = () => state.overview?.formatVersion === 2 || state.config?.formatVersion === 2;
export const canEdit = () => !v2() || (!state.overview?.workspace?.demo && !state.overview?.pluginRestartRequired && !state.catalog?.restartRequired &&
  state.catalog?.canEdit && state.connections?.canEdit &&
  (!state.catalog.configVersion || state.catalog.configVersion === state.connections.configVersion) &&
  (!state.catalog.catalogVersion || state.catalog.catalogVersion === state.connections.catalogVersion) &&
  state.overview.configVersion === state.connections.configVersion &&
  state.overview.catalogVersion === state.connections.catalogVersion);
export const headersFor = (snapshot) => ({
  'If-Match': '"' + snapshot.configVersion + '"',
  'X-Catalog-Version': snapshot.catalogVersion,
});
export const localized = (item) => (state.lang === 'zh-CN' ? item.labelZh : item.labelEn) || item.name || item.id;
export const available = (role) => (state.catalog?.entries || []).map(e => e.descriptor).filter(d => d.role === role);
export const connections = (role) => (state.connections?.items || []).filter(c => c.role === role && !c.readOnly);
export const actionReason = (row, action) => {
  if (!v2()) return null;
  const status = row.actions?.find(x => x.action === action);
  return status?.allowed ? null : explainFailure(status?.reasonCode || 'plugin_capability_unsupported');
};

// Match the host's WideDenied checks, including availability of every upstream pipeline.
export function wideReason(row, action) {
  if (!v2()) return null;
  if (!available('sink').some(x => x.id === 'lethewake.doris') ||
      !connections('sink').some(c => c.providerId === 'lethewake.doris')) return msg('noDoris');
  if (action === 'doris-status') return null;
  for (const name of row.upstreamTables || []) {
    const upstream = state.tables.find(table => table.name.toLowerCase() === name.toLowerCase());
    if (!upstream || upstream.targetProviderId !== 'lethewake.doris') return msg('noDoris');
    const reason = actionReason(upstream, action);
    if (reason) return name + ' · ' + reason;
  }
  return null;
}

export function strategies(descriptor) {
  const names = (descriptor?.capabilities || []).map(x => x.toLowerCase());
  const extra = names.filter(s => /^strategy\.[a-z][a-z0-9.-]*$/.test(s));
  return ['UpdateTime', 'OracleMlog', 'orderedSequence', ...extra, 'full'].filter(s => names.includes(s.toLowerCase()));
}

export function isVisible(field, options) {
  if (!field.dependsOn) return true;
  const value = options[field.dependsOn];
  return value != null && String(value).toLowerCase() === String(field.equalsValue).toLowerCase();
}

export function optionValue(field, raw) {
  if (field.type === 'bool') return Boolean(raw);
  if (raw === '' || (field.required && typeof raw === 'string' && !raw.trim())) {
    if (field.required) throw new Error(msg('required', localized(field)));
    return null;
  }
  const invalid = () => { throw new Error(msg('invalid', localized(field))); };
  if (field.type === 'int') {
    const n = Number(raw);
    if (!Number.isSafeInteger(n) || (field.minimum != null && n < field.minimum) ||
      (field.maximum != null && n > field.maximum)) invalid();
    return n;
  }
  if (field.type === 'json') {
    let value;
    try { value = JSON.parse(raw); } catch { invalid(); }
    if (!value || typeof value !== 'object' || Array.isArray(value) ||
        Object.values(value).some(v => v !== null && typeof v === 'object')) invalid();
    return value;
  }
  if (field.type === 'env' && !/^[A-Za-z_][A-Za-z0-9_]*$/.test(raw)) invalid();
  if (field.choices && !field.choices.includes(raw)) invalid();
  return raw;
}

const choice = (value, label, selected) =>
  '<option value="' + esc(value) + '"' + (selected ? ' selected' : '') + '>' + esc(label) + '</option>';
const providers = (role, selected) => available(role).map(d =>
  choice(d.id, role === 'transform' ? localized(d) + ' · ' + d.id : localized(d), d.id === selected)).join('');
const input = (label, markup, full = false) =>
  '<label class="editor-field' + (full ? ' editor-full' : '') + '"><span>' + esc(label) + '</span>' + markup + '</label>';

// Metadata is plain text. Each allowlisted type selects a host-owned control.
// Neither provider names nor arbitrary expressions are used as DOM selectors.
export function optionMarkup(field, value, connection = false) {
  const label = localized(field) + (field.required ? ' *' : '');
  const attrs = 'data-option aria-label="' + esc(label) + '"' +
    (field.required && field.type !== 'bool' ? ' aria-required="true"' : '');
  let content;
  if (field.type === 'bool') content = '<input type="checkbox" ' + attrs + (value ? ' checked' : '') + '>';
  else if (field.type === 'enum' || field.choices) {
    content = '<select ' + attrs + '>' + choice('', '—', value == null) +
      (field.choices || []).map(x => choice(x, x, x === value)).join('') + '</select>';
  } else if (field.type === 'json') {
    content = '<textarea rows="3" ' + attrs + '>' + esc(value == null ? '' : JSON.stringify(value, null, 2)) + '</textarea>';
  } else {
    const range = field.type === 'int' ? ' type="number" step="1" min="' + esc(field.minimum) + '" max="' + esc(field.maximum) + '"' : '';
    content = '<input ' + attrs + range + ' value="' + esc(value) + '" autocomplete="off">';
  }
  const path = field.type === 'path' || field.type === 'directory';
  const base = state.config?.configFilePath?.replace(/[^/\\]+$/, '');
  const hints = [
    field.type === 'env' && ux('env'),
    path && (base ? ux('relativeTo', base) : ux('relative')),
    !connection && field.affectsMapping && ux('progress'),
  ].filter(Boolean);
  return input(label, content + hints.map(h => '<small>' + esc(h) + '</small>').join(''), path || field.type === 'json');
}

function bindOptions(host, descriptor, values = {}) {
  const fields = descriptor?.fields || [];
  host.innerHTML = fields.map(f => optionMarkup(f, Object.hasOwn(values, f.name) ? values[f.name] : null, host.id === 'conn-options')).join('');
  const controls = [...host.querySelectorAll('[data-option]')];
  const raw = (control) => control.type === 'checkbox' ? control.checked : control.value;
  function sync() {
    const current = Object.fromEntries(fields.map((f, i) => [f.name, raw(controls[i])]));
    fields.forEach((f, i) => { controls[i].closest('label').hidden = !isVisible(f, current); });
  }
  host.oninput = sync;
  sync();
  return () => {
    const result = Object.create(null);
    fields.forEach((f, i) => {
      const control = controls[i];
      if (control.closest('label').hidden) {
        const parent = controls[fields.findIndex(x => x.name === f.dependsOn)];
        if (parent && Object.hasOwn(values, f.name) && raw(parent) !== values[f.dependsOn])
          result[f.name] = null;
        return;
      }
      try {
        const value = optionValue(f, raw(control));
        if (value !== null || Object.hasOwn(values, f.name)) result[f.name] = value;
      } catch (error) { control.setAttribute('aria-invalid', 'true'); control.focus(); throw error; }
    });
    return result;
  };
}

export function transformSection() {
  return '<section class="editor-section"><h4>' + icon('settings', 16) + esc(msg('transforms')) +
    '</h4><div id="transform-list"></div><div class="plugin-controls"><select id="transform-provider" aria-label="' +
    esc(msg('transforms')) + '">' + providers('transform') + '</select><button type="button" class="btn sm" id="add-transform">' +
    icon('plus', 14) + esc(msg('addStep')) + '</button></div></section>';
}

export function bindTransforms(form, existing) {
  const list = form.querySelector('#transform-list');
  const rows = new WeakMap();
  const missing = [];
  function add(id, saved, index) {
    const d = available('transform').find(x => x.id === id);
    if (!d) {
      missing.push(id);
      const row = document.createElement('section');
      row.className = 'transform-step transform-missing';
      row.setAttribute('role', 'alert');
      row.innerHTML = '<div class="plugin-controls"><strong>' + esc(id) + '</strong></div>' +
        '<p class="conn-warning">' + esc(msg('restore', id)) + '</p>';
      list.append(row);
      return;
    }
    const row = document.createElement('section');
    row.className = 'transform-step';
    row.innerHTML = '<div class="plugin-controls"><strong>' + esc(localized(d)) + '</strong>' +
      ['up', 'down', 'remove'].map((key, i) => '<button type="button" class="btn sm ghost" aria-label="' +
        esc(msg(key)) + '">' + (i === 0 ? '↑' : i === 1 ? '↓' : icon('trash', 14)) + '</button>').join('') +
      '</div><div class="editor-grid"></div>';
    const options = bindOptions(row.querySelector('.editor-grid'), d, saved?.options);
    const [up, down, remove] = row.querySelectorAll('button');
    up.onclick = () => { if (row.previousElementSibling) list.insertBefore(row, row.previousElementSibling); };
    down.onclick = () => { if (row.nextElementSibling) list.insertBefore(row.nextElementSibling, row); };
    remove.onclick = () => row.remove();
    rows.set(row, () => ({ providerId: id, optionsVersion: d.optionsVersion, originalIndex: index, options: options() }));
    list.append(row);
  }
  existing?.transforms?.forEach((x, i) => add(x.providerId, x, i));
  const picker = form.querySelector('#transform-provider');
  const addButton = form.querySelector('#add-transform');
  if (addButton) {
    addButton.disabled = !picker?.value;
    addButton.onclick = () => { if (picker?.value) add(picker.value); };
  }
  const collect = () => [...list.children].map(node => rows.get(node)?.()).filter(Boolean);
  collect.missing = missing;
  return collect;
}

function connectionError(code) {
  return {
    connection_duplicate: ux('duplicate'),
    connection_identity_invalid: ux('identityInvalid'),
    provider_instance_required: ux('identityInvalid'),
    multiple_doris_targets: ux('oneDoris'),
    pipeline_connection_invalid: ux('referenced'),
    config_io_error: ux('ioError'),
    config_invalid: ux('invalid'),
    config_version_conflict: ux('conflict'),
    catalog_version_conflict: ux('conflict'),
  }[code] || explainFailure(code) || ux('failed');
}

async function checkConnection(name, button, output) {
  button.disabled = true;
  output.hidden = false;
  output.classList.remove('fail');
  output.textContent = ux('checking');
  try {
    const response = await api('/api/v2/connections/' + encodeURIComponent(name) + '/check', { method: 'POST' });
    const result = response?.items?.[0];
    if (!result?.ok) throw new Error(result?.message || ux('failed'));
    output.textContent = msg('connected', result.elapsedMs);
  } catch (error) {
    output.classList.add('fail');
    output.textContent = ux('checkFailed', connectionError(error.message));
  } finally { button.disabled = false; }
}

// Reuse the one dialog. A guided add continues with the missing role, while
// Settings keeps its original save-and-close behavior and returns on cancel.
export function openConnection(item = null, preferredRole = null) {
  const guided = preferredRole === 'source' || preferredRole === 'sink';
  const config = state.drawerKind === 'config' ? $('ops-config') : null;
  const version = state.connections?.configVersion;
  const origin = document.activeElement;
  const scroll = $('drawer-body').scrollTop;
  const back = !config ? closeDrawer : async () => {
    if (version === state.connections?.configVersion) {
      openDrawer({ kind: 'config', title: t('web.nav.config'), sub: state.config?.configFilePath || '', body: '' });
      $('drawer-body').append(config);
    } else {
      // Another operator may have reordered the list while this editor was open.
      const { openConfig } = await import('./operations.js');
      openConfig();
    }
    $('drawer-body').scrollTop = scroll;
    (origin?.isConnected ? origin : $('btn-close-drawer')).focus({ preventScroll: true });
  };
  editConnection(item, preferredRole, guided ? {} : null, back);
}

function editConnection(item, preferredRole, flow, back, draft = null) {
  const snapshot = state.connections;
  if (!v2() || !canEdit() || item?.readOnly) return toast(msg('readonly'), 'error');
  const locked = item ? ' disabled' : '';
  const role = draft?.role || item?.role || (preferredRole === 'sink' ? 'sink' : 'source');
  const required = (key) => esc(msg(key)) + ' <span class="conn-star" aria-hidden="true">*</span>';
  openDrawer({
    kind: 'editor', title: msg(item ? 'editConnection' : 'newConnection'),
    sub: item?.name || '',
    body: `<form id="plugin-form" class="editor" autocomplete="off" novalidate>
      <section class="editor-section">
        <div class="editor-grid conn-identity">
          <label class="editor-field">
            <span>${required('role')}</span>
            <select required id="conn-role"${locked}>${['source', 'sink'].map(v => choice(v, msg(v), role === v)).join('')}</select>
            <small id="conn-role-hint"></small>
          </label>
          <label class="editor-field">
            <span>${required('provider')}</span>
            <select required id="conn-provider"${locked}>${providers(role, draft?.providerId ?? item?.providerId)}</select>
            <small id="conn-provider-hint"></small>
          </label>
          <label class="editor-field">
            <span>${required('alias')}</span>
            <input required id="conn-name"${locked} value="${esc(draft?.alias ?? item?.name)}" spellcheck="false">
            <small>${esc(ux('nameHint'))}</small>
          </label>
          <label class="editor-field">
            <span id="conn-instance-label"></span>
            <input id="conn-instance" value="${esc(draft?.instance ?? item?.instanceId)}" spellcheck="false">
            <small id="conn-instance-hint"></small>
          </label>
        </div>
      </section>
      <section class="editor-section" id="conn-parameters">
        <h4>${esc(ux('parameters'))}</h4>
        <button class="btn sm" type="button" id="conn-built-in" hidden>${icon('database', 16)}${esc(t('web.database.edit'))}</button>
        <div id="conn-options" class="editor-grid"></div>
      </section>
      ${item ? `<p class="conn-warning">${esc(ux('progress'))}</p>` : ''}
    </form>`,
    footer: `<p class="editor-save-error" id="conn-error" role="alert" hidden></p>
      ${item ? `<button class="btn ghost editor-remove" id="conn-remove">${esc(msg('remove'))}</button>` : ''}
      <button class="btn ghost" id="conn-cancel">${esc(t('web.btn.cancel'))}</button>
      <button class="btn primary" id="conn-submit" form="plugin-form" type="submit">${esc(ux('save'))}</button>`
  });
  if (back && back !== closeDrawer) setDrawerBack(back);
  $('drawer-body').scrollTop = 0;
  const form = $('plugin-form');
  const roleNode = $('conn-role');
  const provider = $('conn-provider');
  const alias = $('conn-name');
  const instance = $('conn-instance');
  const error = $('conn-error');
  const save = $('conn-submit');
  const cancel = $('conn-cancel');
  const removeButton = $('conn-remove');
  let collect;
  function refreshProvider() {
    const d = available(roleNode.value).find(x => x.id === provider.value);
    const external = d && !d.id.startsWith('lethewake.');
    const database = $('conn-built-in');
    database.hidden = !state.messages['web.database.title'] ||
      !['lethewake.mysql','lethewake.oracle','lethewake.doris'].includes(d?.id);
    database.onclick = () => {
      const draft = { role: roleNode.value, providerId: provider.value, alias: alias.value, instance: instance.value };
      const reopen = () => editConnection(item, draft.role, flow, back, draft);
      openProviderDatabase(d.id, alias.value.trim(), !item, reopen, name => {
        const saved = state.connections?.items?.find(c => c.name === name);
        if (flow && saved && !saved.readOnly) return savedConnection(saved, flow);
        closeDrawer();
        toast(msg('saved'), 'ok');
      });
    };
    $('conn-role-hint').textContent = ux(roleNode.value === 'source' ? 'sourceHint' : 'sinkHint');
    $('conn-provider-hint').textContent = d ? d.id : ux('missing');
    $('conn-provider-hint').classList.toggle('editor-error', !d);
    $('conn-parameters').hidden = !d?.fields?.length;
    collect = bindOptions($('conn-options'), d, item?.options);
    save.disabled = !d;
    instance.disabled = !d;
    instance.required = Boolean(external);
    $('conn-instance-label').innerHTML = external ? required('instance') : esc(ux('optionalInstance'));
    $('conn-instance-hint').textContent = d ? ux(external ? 'instanceHint' : roleNode.value === 'source' ? 'autoSource' : 'autoSink') : '';
  }
  roleNode.onchange = () => { provider.innerHTML = providers(roleNode.value); refreshProvider(); };
  provider.onchange = refreshProvider;
  refreshProvider();
  (item ? instance : alias).focus({ preventScroll: true });
  cancel.onclick = () => {
    setDrawerBack(null);
    (back || closeDrawer)();
  };
  form.oninput = () => {
    error.hidden = true;
    for (const field of form.querySelectorAll('[aria-invalid]')) field.removeAttribute('aria-invalid');
  };

  function reject(control, message) {
    control.setAttribute('aria-invalid', 'true');
    control.focus();
    throw new Error(message);
  }
  function changes() {
    const name = alias.value.trim();
    const known = state.connections?.items || snapshot.items || [];
    if (!name) reject(alias, msg('required', msg('alias')));
    if (!item && known.some(c => c.name.toLowerCase() === name.toLowerCase())) reject(alias, ux('duplicate'));
    if (!provider.value) reject(provider, ux('missing'));
    if (!item && provider.value === 'lethewake.doris' && known.some(c => c.providerId === provider.value))
      reject(provider, ux('oneDoris'));
    const id = instance.value.trim();
    if (!id && instance.required) reject(instance, msg('required', msg('instance')));
    return { name, role: roleNode.value, providerId: provider.value, instanceId: id || (item?.instanceId ? '' : undefined), options: collect() };
  }
  async function persist(remove) {
    if (form.inert || !form.isConnected) return;
    error.hidden = true;
    let saved;
    try {
      const draft = remove ? null : changes();
      form.inert = cancel.disabled = save.disabled = true;
      if (removeButton) removeButton.disabled = true;
      save.textContent = ux('saving');
      saved = await api('/api/v2/connections' + (item ? '/' + encodeURIComponent(item.name) : ''), {
        method: remove ? 'DELETE' : item ? 'PUT' : 'POST', headers: headersFor(state.connections || snapshot),
        body: draft && JSON.stringify(draft)
      });
    } catch (e) {
      error.textContent = connectionError(e.message);
      error.hidden = false;
      form.inert = cancel.disabled = false;
      save.disabled = !provider.value;
      if (removeButton) removeButton.disabled = false;
      save.textContent = ux('save');
      return;
    }

    // The write has committed. A failed reload must never turn into a second POST.
    if (state.connectivity?.items) {
      state.connectivity.items = state.connectivity.items.filter(c => c.name !== saved.key);
    }
    await reloadSaved(saved, flow, form, snapshot.configVersion);
  }
  form.onsubmit = event => { event.preventDefault(); persist(false); };
  if (item) removeButton.onclick = async () => {
    if (await confirmAction({ title: msg('remove'), message: ux('confirmRemove', item.name), danger: true })) await persist(true);
  };
}

async function reloadSaved(saved, flow, view, before) {
  let loaded = false;
  try {
    await state.reload(true);
    loaded = canEdit() && v2() && state.connections?.catalogVersion === saved.catalogVersion &&
      (state.connections.configVersion === saved.configVersion || state.connections.configVersion !== before);
  } catch { /* The saved result remains authoritative. Offer a read-only retry below. */ }
  if (!view.isConnected || !$('drawer').open) return;
  if (!loaded) {
    openDrawer({
      kind: 'editor', title: msg('saved'), sub: saved.key,
      body: `<p id="conn-stale" class="conn-warning" role="alert">${esc(ux('reloadNeeded'))}</p>`,
      footer: `<button class="btn ghost" id="conn-close">${esc(t('web.ui.close'))}</button>
        <button class="btn primary" id="conn-reload">${esc(ux('retry'))}</button>`
    });
    $('conn-close').onclick = closeDrawer;
    $('conn-reload').onclick = () => {
      $('conn-reload').disabled = true;
      reloadSaved(saved, flow, $('conn-stale'), before);
    };
    return;
  }
  if (state.connections.configVersion !== saved.configVersion) {
    closeDrawer();
    return toast(ux('updatedAgain'), 'info');
  }
  const current = state.connections.items.find(c => c.name === saved.key);
  if (flow && current && !current.readOnly) return savedConnection(current, flow);
  closeDrawer();
  toast(msg('saved'), 'ok');
}

function savedConnection(current, flow) {
  flow[current.role === 'source' ? 'source' : 'target'] = current.name;
  const next = !connections('source').length ? 'source' : !connections('sink').length ? 'sink' : null;
  const action = ux(next === 'source' ? 'addSource' : next === 'sink' ? 'addSink' : 'create');
  openDrawer({
    kind: 'editor', title: ux(current.role === 'source' ? 'sourceSaved' : 'sinkSaved'),
    body: `<div class="conn-receipt">
      <div class="conn-entry">
        <div><strong>${esc(current.name)}</strong><small>${esc(current.providerId)}</small></div>
        <button class="btn sm" id="conn-check">${esc(ux('check'))}</button>
        <button class="btn sm ghost" id="conn-edit">${esc(ux('edit'))}</button>
        <small class="conn-status" id="conn-result" role="status" hidden></small>
      </div>
      <p>${esc(ux(next === 'source' ? 'needSource' : next === 'sink' ? 'needSink' : 'ready'))}</p>
    </div>`,
    footer: `<button class="btn ghost" id="conn-close">${esc(t('web.ui.close'))}</button>
      <button class="btn primary" id="conn-next">${esc(action)}${icon('arrow-right', 15)}</button>`
  });
  $('drawer-body').scrollTop = 0;
  const resume = () => savedConnection(current, flow);
  $('conn-close').onclick = closeDrawer;
  $('conn-check').onclick = () => checkConnection(current.name, $('conn-check'), $('conn-result'));
  $('conn-edit').onclick = () => {
    const latest = connections(current.role).find(c => c.name === current.name);
    if (!latest) return toast(msg('readonly'), 'error');
    editConnection(latest, null, flow, resume);
  };
  $('conn-next').onclick = () => {
    if (!canEdit()) return toast(msg('readonly'), 'error');
    if (next) return editConnection(null, next, flow, resume);
    const selected = {};
    for (const role of ['source', 'sink']) {
      const key = role === 'source' ? 'source' : 'target';
      const list = connections(role);
      if (!list.length) return editConnection(null, role, flow, resume);
      if (list.some(c => c.name === flow[key])) selected[key] = flow[key];
      else if (list.length === 1) selected[key] = list[0].name;
    }
    closeDrawer();
    window.dispatchEvent(new CustomEvent('create-pipeline', { detail: selected }));
  };
  $('conn-next').focus({ preventScroll: true });
}

function connectionList() {
  const items = state.connections?.items || [];
  const editable = canEdit();
  const list = items.map((c, i) => {
    const d = available(c.role).find(p => p.id === c.providerId);
    const detail = [d ? localized(d) : c.providerId, c.instanceId].filter(Boolean).join(' · ');
    const reason = c.readOnly ? [msg('restore', c.optionsVersion ?? '—'), explainFailure(c.reasonCode)].filter(Boolean).join(' ') : '';
    return `<div class="conn-entry">
      <span class="conn-role">${icon(c.role === 'source' ? 'node-source' : 'node-target', 17)}${esc(msg(c.role))}</span>
      <div><strong>${esc(c.name)}</strong><small>${esc(detail)}</small></div>
      ${c.readOnly ? `<small class="conn-status fail">${esc(reason)}</small>` : `
        <button type="button" class="btn sm" data-test-connection="${i}">${esc(msg('check'))}</button>
        ${editable ? `<button type="button" class="btn sm ghost" data-edit-connection="${i}">${esc(ux('edit'))}</button>` : ''}
        <small class="conn-status" role="status" hidden></small>`}
    </div>`;
  }).join('');
  return `<section class="ops-section conn-list">
    <div class="plugin-controls">
      <h3>${esc(msg('connections'))}</h3>
      ${editable ? `<button type="button" class="btn sm" data-add-connection>${icon('plus', 14)}${esc(msg('newConnection'))}</button>` : ''}
    </div>
    ${!editable ? `<p>${esc(msg('readonly'))}</p>` : ''}
    ${list || `<p>${esc(ux('empty'))}</p>`}
  </section>`;
}

export function pluginConfig() {
  const catalog = state.catalog;
  if (!catalog) return '';
  const row = (name, detail, extra = '') => '<div class="plugin-row"><div><strong>' + esc(name) +
    '</strong><small>' + esc(detail) + '</small></div>' + extra + '</div>';
  const declarations = catalog.entries.map(({ packageVersion, descriptor: d }) =>
    row(localized(d), [d.id, packageVersion, d.capabilities.join(' · ')].join(' · '))).join('');
  const issues = catalog.diagnostics.map(d => row(d.packageId, explainFailure(d.code))).join('');
  const pending = state.openWork;
  const list = pending?.available ? pending.items.map(w =>
    row(w.pipelineId || w.kind, [w.kind, w.stage, w.label, w.mappingHash].filter(Boolean).join(' · '))).join('') ||
      '<span class="small">' + esc(msg('none')) + '</span>' : '<span class="small">' + esc(msg('unavailable')) + '</span>';
  return (v2() ? connectionList() : '') +
    '<section class="ops-section"><h3>' + esc(msg('pending')) + '</h3>' + list + '</section>' +
    '<details class="ops-section"><summary>' + esc(msg('providers')) + ' · ' + catalog.entries.length +
    '</summary>' + issues + declarations + '</details>';
}

export async function handlePluginButton(button) {
  const data = button?.dataset;
  if (!data) return;
  const items = state.connections?.items;
  if ('addConnection' in data) return openConnection(null, data.addConnection);
  if ('editConnection' in data) return openConnection(items[data.editConnection]);
  if ('testConnection' in data) {
    const c = items[data.testConnection];
    await checkConnection(c.name, button, button.closest('.conn-entry').querySelector('.conn-status'));
  }
}
