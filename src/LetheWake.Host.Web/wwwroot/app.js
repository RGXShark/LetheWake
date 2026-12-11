let currentLang = 'zh-CN';
let dict = {};

const t = (key) => dict[key] || key;

async function loadI18n(lang) {
  const res = await fetch(`/api/i18n/${encodeURIComponent(lang)}`);
  const data = await res.json();
  currentLang = data.language;
  dict = data.messages || {};
  document.documentElement.lang = currentLang;
  document.getElementById('lang-select').value = currentLang;
  document.getElementById('title').textContent = t('web.title');
  document.getElementById('subtitle').textContent = t('web.subtitle');
  document.getElementById('btn-refresh').textContent = t('web.btn.refresh');
  document.querySelectorAll('[data-i18n]').forEach((el) => {
    el.textContent = t(el.getAttribute('data-i18n'));
  });
}

function showOutput(title, content) {
  document.getElementById('output-title').textContent = title;
  document.getElementById('output-pre').textContent = typeof content === 'string'
    ? content
    : JSON.stringify(content, null, 2);
  document.getElementById('output-panel').classList.remove('hidden');
}

async function callAction(method, url, title) {
  try {
    const res = await fetch(url, { method });
    const data = await res.json();
    showOutput(title, data.dorisDdl ? data.dorisDdl : data);
    await refreshAll();
  } catch (err) {
    showOutput(title, String(err));
  }
}

async function refreshAll() {
  const [overview, tables, syncs, inspects] = await Promise.all([
    fetch('/api/overview').then((r) => r.json()),
    fetch('/api/tables').then((r) => r.json()),
    fetch('/api/history/sync?limit=20').then((r) => r.json()),
    fetch('/api/history/inspect?limit=20').then((r) => r.json()),
  ]);

  document.getElementById('targets-badge').textContent =
    `${overview.projectName} · [${(overview.compiledSources || []).join(', ')}] → Doris.${overview.dorisDatabase || '-'}`;
  document.getElementById('kpi-tables').textContent = overview.tableCount;
  document.getElementById('kpi-rows').textContent = overview.recentLoadedRows.toLocaleString();
  document.getElementById('kpi-mismatches').textContent = overview.recentMismatches;
  document.getElementById('kpi-healed').textContent = overview.recentHealedPartitions;

  const tbody = document.getElementById('tables-body');
  tbody.innerHTML = '';
  for (const row of tables) {
    const tr = document.createElement('tr');
    const wm = row.watermark
      ? (row.watermark.lastSequence ? `seq=${row.watermark.lastSequence}` : (row.watermark.lastUpdateTime || '-'))
      : '-';
    tr.innerHTML = `
      <td><strong>${row.name}</strong></td>
      <td>${row.sourceKind}: ${row.sourceSchema ? row.sourceSchema + '.' : ''}${row.sourceTable} → ${row.targetTable}</td>
      <td>${row.strategy}</td>
      <td>${wm}</td>
      <td class="actions"></td>
    `;
    const act = tr.querySelector('.actions');
    const addBtn = (labelKey, onClick) => {
      const b = document.createElement('button');
      b.className = 'btn sm';
      b.textContent = t(labelKey);
      b.onclick = onClick;
      act.appendChild(b);
    };
    addBtn('web.btn.sync_inc', () => callAction('POST', `/api/tables/${encodeURIComponent(row.name)}/sync-inc`, `${row.name} sync-inc`));
    addBtn('web.btn.sync_full', () => callAction('POST', `/api/tables/${encodeURIComponent(row.name)}/sync-full`, `${row.name} sync-full`));
    addBtn('web.btn.inspect_heal', () => callAction('POST', `/api/tables/${encodeURIComponent(row.name)}/inspect?heal=true`, `${row.name} inspect`));
    addBtn('web.btn.heal_day', () => {
      const day = window.prompt(t('web.prompt.heal_day'), new Date().toISOString().slice(0, 10));
      if (day) callAction('POST', `/api/tables/${encodeURIComponent(row.name)}/heal-partition/${encodeURIComponent(day)}`, `${row.name} heal ${day}`);
    });
    addBtn('web.btn.ddl', () => callAction('GET', `/api/tables/${encodeURIComponent(row.name)}/describe`, `${row.name} Doris DDL`));
    addBtn('web.btn.preview', () => callAction('GET', `/api/tables/${encodeURIComponent(row.name)}/preview?limit=20`, `${row.name} Preview`));
    tbody.appendChild(tr);
  }

  const syncEl = document.getElementById('sync-history');
  syncEl.innerHTML = syncs.map((s) => `
    <div class="history-item">
      <span class="tag ${s.succeeded ? 'ok' : 'fail'}">${s.succeeded ? t('web.status.ok') : t('web.status.fail')}</span>
      <strong>${s.tableName}</strong> (${s.mode}) · rows=${s.rowsLoaded}/${s.rowsRead} · batches=${s.batchesSent}
      ${s.errorMessage ? `<div class="muted">${s.errorMessage}</div>` : ''}
    </div>
  `).join('');

  const inspEl = document.getElementById('inspect-history');
  inspEl.innerHTML = inspects.map((r) => `
    <div class="history-item">
      <span class="tag ${r.succeeded ? 'ok' : 'fail'}">${r.succeeded ? t('web.status.ok') : t('web.status.fail')}</span>
      <strong>${r.tableName}</strong> [${r.fromDay}..${r.toDay}] · mismatches=${(r.mismatches || []).length} · healed=${(r.healedPartitions || []).length}
      ${r.errorMessage ? `<div class="muted">${r.errorMessage}</div>` : ''}
    </div>
  `).join('');
}

document.getElementById('lang-select').addEventListener('change', async (e) => {
  await loadI18n(e.target.value);
  await refreshAll();
});
document.getElementById('btn-refresh').addEventListener('click', refreshAll);
document.getElementById('btn-close-output').addEventListener('click', () => {
  document.getElementById('output-panel').classList.add('hidden');
});

(async () => {
  const overview = await fetch('/api/overview').then((r) => r.json());
  await loadI18n(overview.defaultLanguage || 'zh-CN');
  await refreshAll();
})();
