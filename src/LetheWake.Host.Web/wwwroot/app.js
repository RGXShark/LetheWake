let currentLang = 'zh-CN';
let dict = {};

let activePage = 'health'; // 'health' | 'pipelines' | 'wide'
let selectedTableName = null;
let selectedWideName = null;
let detailTab = 'runs';
let wideTab = 'preview';
let sourceFilter = null;

let logSource = 'main';
let logLevel = 'all';
let logSearchText = '';
let openDrawerKind = null;

let cachedOverview = null;
let cachedConfig = null;
let cachedTables = [];
let cachedWideTables = [];
let cachedSyncHistory = [];
let cachedInspectHistory = [];
let cachedWideHistory = [];
let cachedTasks = [];
let cachedConnResults = null;
let cachedSchemaByTable = {};
let cachedPreviewByTable = {};
let cachedWideDdlByName = {};
let cachedWidePreviewByName = {};
let cachedDorisMvStatus = null;

const t = (key) => dict[key] || key;
const zh = () => currentLang === 'zh-CN';

function esc(val) {
  return String(val ?? '')
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;');
}

function fmtTime(iso) {
  if (!iso) return '-';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return String(iso);
  return d.toLocaleString(zh() ? 'zh-CN' : 'en-US', {
    month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', second: '2-digit', hour12: false
  });
}

function fmtDuration(startIso, endIso) {
  const s = new Date(startIso).getTime();
  const e = new Date(endIso || Date.now()).getTime();
  if (Number.isNaN(s) || Number.isNaN(e)) return '-';
  return `${Math.max(0, (e - s) / 1000).toFixed(2)}s`;
}

function wideKindLabel(kind) {
  if (kind === 'SqlScript') return zh() ? '汇总脚本' : 'SQL Script';
  return zh() ? '自动宽表' : 'Auto MV';
}

function wideActionLabel(action) {
  if (!zh()) return action;
  const map = {
    Deploy: '首次建表',
    Recreate: '重建宽表',
    Refresh: '自动重算',
    ExecuteSql: '执行汇总'
  };
  return map[action] || action;
}

function toast(message, kind = 'info') {
  const el = document.createElement('div');
  el.className = `toast ${kind}`;
  el.textContent = message;
  document.getElementById('toast-container').appendChild(el);
  setTimeout(() => el.remove(), 4000);
}

async function apiJson(url, options = {}) {
  const res = await fetch(url, {
    headers: { 'Content-Type': 'application/json', ...(options.headers || {}) },
    ...options
  });
  const text = await res.text();
  let data = null;
  try { data = text ? JSON.parse(text) : null; } catch { data = { raw: text }; }
  if (!res.ok) throw new Error(data?.error || data?.message || `HTTP ${res.status}`);
  return data;
}

/* ==================== PAGE NAVIGATION (3 SEPARATE PAGES) ==================== */
function showView(viewId) {
  closeDetailMenu();
  closeWideMenu();
  document.querySelectorAll('.view').forEach((v) => v.classList.toggle('active', v.id === viewId));
  document.querySelectorAll('.pnav-item').forEach((b) => b.classList.toggle('active', b.dataset.page === activePage));
  window.scrollTo({ top: 0 });
}

function goPage(page) {
  activePage = page;
  selectedTableName = null;
  selectedWideName = null;
  if (page === 'health') showView('view-health');
  else if (page === 'pipelines') { showView('view-pipelines'); renderPipelineList(); }
  else if (page === 'wide') { showView('view-wide'); renderWideList(); }
}

function openPipelineDetail(tableName) {
  activePage = 'pipelines';
  selectedTableName = tableName;
  selectedWideName = null;
  detailTab = 'runs';
  showView('view-pipeline-detail');
  document.querySelectorAll('#view-pipeline-detail .dtab').forEach((b) => b.classList.toggle('active', b.dataset.dtab === detailTab));
  renderPipelineDetail();
}

function openWideDetail(wideName) {
  activePage = 'wide';
  selectedWideName = wideName;
  selectedTableName = null;
  wideTab = 'preview';
  showView('view-wide-detail');
  document.querySelectorAll('#view-wide-detail .dtab').forEach((b) => b.classList.toggle('active', b.dataset.wtab === wideTab));
  renderWideDetail();
}

/* ==================== I18N & THEME ==================== */
async function loadI18n(lang) {
  const data = await apiJson(`/api/i18n/${encodeURIComponent(lang)}`);
  currentLang = data.language;
  dict = data.messages || {};
  document.documentElement.lang = currentLang;
  document.title = 'LetheWake';

  document.getElementById('lbl-pnav-health').textContent = zh() ? '链路状态' : 'Topology';
  document.getElementById('lbl-pnav-pipelines').textContent = zh() ? '同步管道' : 'Pipelines';
  document.getElementById('lbl-pnav-wide').textContent = zh() ? '宽表视图' : 'Wide Tables';

  document.getElementById('lbl-nav-tasks').textContent = zh() ? '任务' : 'Tasks';
  document.getElementById('btn-open-logs').textContent = zh() ? '日志' : 'Logs';
  document.getElementById('btn-open-config').textContent = zh() ? '配置' : 'Config';
  document.getElementById('btn-lang').textContent = zh() ? 'EN' : '中文';

  document.getElementById('lbl-health').textContent = zh() ? '链路状态' : 'Topology';
  document.getElementById('btn-check-conn').textContent = zh() ? '测连通' : 'Ping';

  document.getElementById('lbl-pipelines').textContent = zh() ? '同步管道' : 'Pipelines';
  document.getElementById('table-search').placeholder = zh() ? '搜索…' : 'Filter…';
  document.getElementById('btn-add-table').textContent = zh() ? '+ 新增' : '+ New';
  document.getElementById('pipeline-empty').textContent = t('web.empty.tables');

  document.getElementById('back-pipelines-label').textContent = zh() ? '同步管道' : 'Pipelines';
  document.getElementById('btn-detail-inc').textContent = zh() ? '增量同步' : 'Inc Sync';
  document.getElementById('btn-detail-inspect-heal').textContent = zh() ? '巡检自愈' : 'Inspect';
  document.getElementById('btn-detail-more').textContent = zh() ? '更多 ▾' : 'More ▾';
  document.getElementById('dtab-runs').textContent = zh() ? '记录' : 'Runs';
  document.getElementById('dtab-inspections').textContent = zh() ? '巡检' : 'Inspect';
  document.getElementById('dtab-schema').textContent = zh() ? '结构' : 'Schema';
  document.getElementById('dtab-preview').textContent = zh() ? '预览' : 'Preview';

  document.getElementById('lbl-wide-tables').textContent = zh() ? '宽表视图' : 'Wide Tables';
  document.getElementById('lbl-wide-sub').textContent = zh()
    ? '将多张同步基表在 Doris 内关联或汇总，供 BI 直接查询'
    : 'Joins & aggregations run inside Apache Doris 4.x';
  document.getElementById('btn-add-wide').textContent = zh() ? '+ 新增宽表' : '+ New Wide Table';
  document.getElementById('wide-empty').textContent = zh()
    ? '暂无宽表视图。点击「+ 新增宽表」把多张基表在 Doris 里拼成业务宽表。'
    : 'No wide tables configured yet.';
  document.getElementById('back-wide-label').textContent = zh() ? '宽表视图' : 'Wide Tables';
  document.getElementById('btn-wide-edit').textContent = zh() ? '编辑规则' : 'Edit';
  document.getElementById('btn-wide-more').textContent = zh() ? '更多 ▾' : 'More ▾';
  document.getElementById('wtab-preview').textContent = zh() ? '结果预览' : 'Preview';
  document.getElementById('wtab-runs').textContent = zh() ? '执行记录' : 'Runs';
  document.getElementById('wtab-sql').textContent = zh() ? '聚合 SQL' : 'SQL';
}

function applyTheme(theme) {
  document.documentElement.setAttribute('data-theme', theme);
  localStorage.setItem('lethewake_theme', theme);
  document.getElementById('btn-theme').textContent = theme === 'dark' ? '☀' : '☾';
}

/* ==================== DATA REFRESH ==================== */
async function refreshAll(silent = false) {
  try {
    const [overview, cfg, tables, wideTables, syncs, inspects, wideHistory, tasks] = await Promise.all([
      apiJson('/api/overview'),
      apiJson('/api/config/sanitized'),
      apiJson('/api/tables'),
      apiJson('/api/wide-tables'),
      apiJson('/api/history/sync?limit=100'),
      apiJson('/api/history/inspect?limit=100'),
      apiJson('/api/history/wide-tables?limit=100'),
      apiJson('/api/tasks')
    ]);

    cachedOverview = overview;
    cachedConfig = cfg;
    cachedTables = tables;
    cachedWideTables = wideTables;
    cachedSyncHistory = syncs;
    cachedInspectHistory = inspects;
    cachedWideHistory = wideHistory;
    cachedTasks = tasks;

    document.getElementById('top-project').textContent = overview.projectName || '-';
    document.getElementById('pnav-count-pipes').textContent = tables.length;
    document.getElementById('pnav-count-wide').textContent = wideTables.length;

    renderTaskBadge(tasks);
    renderHealthPage(overview, cfg);
    renderPipelineList();
    renderWideList();

    if (selectedTableName) renderPipelineDetail();
    if (selectedWideName) renderWideDetail();
    if (openDrawerKind === 'tasks') renderTasksDrawer();
    if (openDrawerKind === 'logs') await renderLogsDrawer();
    if (openDrawerKind === 'config') renderConfigDrawer();
  } catch (err) {
    if (!silent) toast(err.message, 'error');
  }
}

function renderTaskBadge(tasks) {
  const running = tasks.filter((x) => x.status === 'Running').length;
  const countEl = document.getElementById('tasks-count');
  if (running > 0) {
    countEl.textContent = running;
    countEl.classList.remove('hidden');
  } else {
    countEl.classList.add('hidden');
  }
  document.getElementById('tasks-dot').className = `pulse-dot ${running > 0 ? 'running' : 'idle'}`;
}

/* ==================== PAGE 01: HEALTH TOPOLOGY ==================== */
function renderHealthPage(ov, cfg) {
  if (cachedConnResults) {
    document.getElementById('health-checked-at').textContent = fmtTime(cachedConnResults.checkedAtUtc);
  }

  const sourcesEl = document.getElementById('topo-sources');
  sourcesEl.innerHTML = (cfg.sources || []).map((s) => {
    const chk = cachedConnResults?.items.find((x) => x.name === s.name);
    const dotCls = chk ? (chk.ok ? 'ok' : 'fail') : 'idle';
    const count = cachedTables.filter((tb) => tb.sourceName === s.name).length;
    const sub = chk
      ? (chk.ok ? `${chk.elapsedMs}ms` : chk.message)
      : `${count} ${zh() ? '张同步表' : 'tables'}`;

    return `
      <button type="button" class="topo-node" data-jump-source="${esc(s.name)}">
        <div class="node-top">
          <span class="sq-dot ${dotCls}"></span>
          <span class="node-title">${esc(s.name)}</span>
          <span class="node-code">${esc(s.kind)}</span>
        </div>
        <div class="node-sub">${esc(sub)}</div>
      </button>
    `;
  }).join('');

  sourcesEl.querySelectorAll('[data-jump-source]').forEach((btn) => {
    btn.onclick = () => {
      sourceFilter = btn.dataset.jumpSource;
      goPage('pipelines');
    };
  });

  const d = ov.daemon || {};
  const dCls = d.status === 'Healthy' ? 'ok' : d.status === 'MissingHeartbeat' ? 'warn' : 'fail';
  const dLabel = d.status === 'Healthy'
    ? `PID ${d.pid}`
    : d.status === 'MissingHeartbeat'
      ? (zh() ? '待命' : 'IDLE')
      : (zh() ? '异常' : 'ERR');

  document.getElementById('topo-daemon-dot').className = `sq-dot ${dCls}`;
  const tag = document.getElementById('topo-daemon-tag');
  tag.className = `node-code ${dCls}`;
  tag.textContent = dLabel;
  document.getElementById('topo-engine-metrics').textContent = zh()
    ? `${ov.tableCount} 管道  /  ${ov.wideTableCount || 0} 宽表  /  ${ov.recentSyncFailures || 0} 失败`
    : `${ov.tableCount} pipes  /  ${ov.wideTableCount || 0} wide  /  ${ov.recentSyncFailures || 0} err`;

  const dorisChk = cachedConnResults?.items.find((x) => x.role === 'Sink');
  const dorisDot = dorisChk ? (dorisChk.ok ? 'ok' : 'fail') : 'idle';
  const dorisSub = dorisChk
    ? (dorisChk.ok ? `${dorisChk.elapsedMs}ms · ${cfg.doris?.compression}` : dorisChk.message)
    : `${cfg.doris?.queryHost}:${cfg.doris?.queryPort}`;

  document.getElementById('topo-doris').innerHTML = `
    <div class="topo-node">
      <div class="node-top">
        <span class="sq-dot ${dorisDot}"></span>
        <span class="node-title">${esc(cfg.doris?.database || 'Doris')}</span>
        <span class="node-code">DORIS</span>
      </div>
      <div class="node-sub">${esc(dorisSub)}</div>
    </div>
  `;

  // Clean 3-cell Swiss navigation summary below topology
  document.getElementById('health-summary-grid').innerHTML = `
    <div class="hsum-cell" id="hsum-pipes">
      <div class="hsum-k">02 · ${zh() ? '同步管道' : 'PIPELINES'}</div>
      <div class="hsum-v">${ov.tableCount}</div>
      <div class="hsum-sub">${zh() ? `近期写入 ${(ov.recentLoadedRows || 0).toLocaleString()} 行` : `${(ov.recentLoadedRows || 0).toLocaleString()} rows loaded`}</div>
    </div>
    <div class="hsum-cell" id="hsum-wide">
      <div class="hsum-k">03 · ${zh() ? '宽表视图' : 'WIDE TABLES'}</div>
      <div class="hsum-v">${ov.wideTableCount || 0}</div>
      <div class="hsum-sub">${zh() ? 'Doris 内关联聚合，基表更新后自动重算' : 'Auto-refreshed in Doris'}</div>
    </div>
    <div class="hsum-cell" id="hsum-health">
      <div class="hsum-k">${zh() ? '异常与巡检自愈' : 'ERRORS & HEALING'}</div>
      <div class="hsum-v" style="color:${(ov.recentSyncFailures || 0) > 0 ? 'var(--signal)' : 'var(--ok)'}">${ov.recentSyncFailures || 0} / ${ov.recentHealedPartitions || 0}</div>
      <div class="hsum-sub">${zh() ? '失败记录 / 自动修复分区' : 'Failures / Healed partitions'}</div>
    </div>
  `;

  document.getElementById('hsum-pipes').onclick = () => goPage('pipelines');
  document.getElementById('hsum-wide').onclick = () => goPage('wide');
  document.getElementById('hsum-health').onclick = renderLogsDrawer;
}

/* ==================== PAGE 02: PIPELINES LIST ==================== */
function renderPipelineList() {
  const search = (document.getElementById('table-search').value || '').trim().toLowerCase();
  const chip = document.getElementById('active-source-chip');
  if (sourceFilter) {
    document.getElementById('active-source-chip-text').textContent = sourceFilter;
    chip.classList.remove('hidden');
  } else {
    chip.classList.add('hidden');
  }

  const filtered = cachedTables.filter((row) => {
    if (sourceFilter && row.sourceName !== sourceFilter) return false;
    if (!search) return true;
    return [row.name, row.sourceName, row.sourceTable, row.targetTable]
      .some((x) => String(x || '').toLowerCase().includes(search));
  });

  document.getElementById('list-count').textContent = filtered.length;
  const listEl = document.getElementById('pipeline-list');
  const emptyEl = document.getElementById('pipeline-empty');

  if (filtered.length === 0) {
    listEl.innerHTML = '';
    listEl.classList.add('hidden');
    emptyEl.classList.remove('hidden');
    return;
  }

  listEl.classList.remove('hidden');
  emptyEl.classList.add('hidden');

  listEl.innerHTML = filtered.map((row) => {
    const srcFull = row.sourceSchema ? `${row.sourceSchema}.${row.sourceTable}` : row.sourceTable;
    let dotCls = 'idle';
    let stateCls = '';
    let stateText = zh() ? '未同步' : 'Idle';

    if (row.latestSync) {
      if (row.latestSync.succeeded) {
        dotCls = 'ok';
        stateCls = 'ok';
        stateText = `${(row.latestSync.rowsLoaded || 0).toLocaleString()} ${zh() ? '行' : 'rows'}`;
      } else {
        dotCls = 'fail';
        stateCls = 'fail';
        stateText = zh() ? '失败' : 'Failed';
      }
    }

    return `
      <div class="pipeline-row" data-open-table="${esc(row.name)}">
        <div class="pl-left">
          <span class="sq-dot ${dotCls}"></span>
          <span class="pl-name">${esc(row.name)}</span>
        </div>
        <div class="pl-mid">
          <span class="code-tag">${esc(row.sourceKind)}</span>
          <span class="pl-route">${esc(srcFull)} → ${esc(row.targetTable)}</span>
        </div>
        <div class="pl-right">
          <span class="pl-state ${stateCls}">${esc(stateText)}</span>
          <span class="pl-arrow" aria-hidden="true">→</span>
        </div>
      </div>
    `;
  }).join('');

  listEl.querySelectorAll('[data-open-table]').forEach((el) => {
    el.onclick = () => openPipelineDetail(el.dataset.openTable);
  });
}

/* ==================== PAGE 02B: PIPELINE DETAIL ==================== */
function renderPipelineDetail() {
  const row = cachedTables.find((x) => x.name === selectedTableName);
  if (!row) { goPage('pipelines'); return; }

  const dotCls = !row.latestSync ? 'idle' : row.latestSync.succeeded ? 'ok' : 'fail';
  const srcFull = row.sourceSchema ? `${row.sourceSchema}.${row.sourceTable}` : row.sourceTable;

  document.getElementById('detail-status-dot').className = `sq-dot ${dotCls}`;
  document.getElementById('detail-name').textContent = row.name;
  document.getElementById('detail-source-badge').textContent = `${row.sourceKind} · ${row.strategy}`;
  document.getElementById('detail-route').textContent = `${srcFull}  →  Doris.${cachedOverview?.dorisDatabase || ''}.${row.targetTable}`;

  if (detailTab === 'runs') renderDetailRunsTab(row);
  else if (detailTab === 'inspections') renderDetailInspectionsTab(row);
  else if (detailTab === 'schema') renderDetailSchemaTab(row);
  else if (detailTab === 'preview') renderDetailPreviewTab(row);
}

function openDetailMenu(anchorBtn) {
  const row = cachedTables.find((x) => x.name === selectedTableName);
  if (!row) return;
  const menu = document.getElementById('detail-menu');
  const hasMv = (row.downstreamMaterializedViews || []).length > 0;

  menu.innerHTML = `
    <button class="menu-item" data-dm="inspect-readonly">${zh() ? '只读巡检' : 'Read-Only Inspect'}</button>
    <button class="menu-item" data-dm="heal-day">${zh() ? '单分区补数' : 'Rebuild Partition'}</button>
    ${hasMv ? `<button class="menu-item" data-dm="refresh-mv">${zh() ? '刷新关联宽表' : 'Refresh MVs'}</button>` : ''}
    <div class="menu-sep"></div>
    <button class="menu-item" data-dm="edit">${zh() ? '编辑配置' : 'Edit Config'}</button>
    <button class="menu-item danger" data-dm="sync-full">${zh() ? '全量同步' : 'Full Sync'}</button>
  `;

  menu.classList.remove('hidden');
  const rect = anchorBtn.getBoundingClientRect();
  menu.style.left = `${Math.min(window.innerWidth - 190, Math.max(12, rect.right - 180))}px`;
  menu.style.top = `${rect.bottom + 6}px`;
}

function closeDetailMenu() {
  document.getElementById('detail-menu').classList.add('hidden');
}

function renderDetailRunsTab(row) {
  const wm = row.watermark
    ? (row.watermark.lastSequence ? `seq=${row.watermark.lastSequence}` : fmtTime(row.watermark.lastUpdateTime || row.watermark.updatedAtUtc))
    : '-';
  const mvs = (row.downstreamMaterializedViews || []).join(', ') || '-';
  const runs = cachedSyncHistory.filter((r) => r.tableName === row.name);

  const tableHtml = runs.length === 0
    ? `<div class="empty-box">${esc(t('web.empty.history'))}</div>`
    : `<div class="card flush"><div class="table-wrap"><table class="clean-table">
         <thead><tr>
           <th>${zh() ? '状态' : 'Status'}</th>
           <th>${zh() ? '时间' : 'Time'}</th>
           <th>${zh() ? '模式' : 'Mode'}</th>
           <th>${zh() ? '行数' : 'Rows'}</th>
           <th>${zh() ? '耗时' : 'Elapsed'}</th>
           <th>${zh() ? '备注' : 'Note'}</th>
         </tr></thead>
         <tbody>${runs.map((r) => `
           <tr>
             <td><span class="badge ${r.succeeded ? 'ok' : 'fail'}">${r.succeeded ? (zh() ? '正常' : 'OK') : (zh() ? '失败' : 'FAIL')}</span></td>
             <td>${esc(fmtTime(r.startedAtUtc))}</td>
             <td>${esc(r.mode)}</td>
             <td>${(r.rowsLoaded || 0).toLocaleString()}</td>
             <td>${esc(fmtDuration(r.startedAtUtc, r.finishedAtUtc))}</td>
             <td style="max-width:340px;color:${r.errorMessage ? 'var(--signal)' : 'var(--muted)'}">${esc(r.errorMessage || '-')}</td>
           </tr>
         `).join('')}</tbody>
       </table></div></div>`;

  document.getElementById('detail-body').innerHTML = `
    <div class="meta-strip">
      <div class="meta-box"><div class="meta-box-k">${zh() ? '最新水位' : 'WATERMARK'}</div><div class="meta-box-v">${esc(wm)}</div></div>
      <div class="meta-box"><div class="meta-box-k">${zh() ? '主键 / 分区' : 'PK / PARTITION'}</div><div class="meta-box-v">${esc((row.primaryKeys || []).join(',') || '-')} / ${esc(row.partitionColumn || '-')}</div></div>
      <div class="meta-box"><div class="meta-box-k">${zh() ? '读写并发' : 'PARALLELISM'}</div><div class="meta-box-v">${row.parallelism}R · ${row.writeParallelism}W</div></div>
      <div class="meta-box"><div class="meta-box-k">${zh() ? '下游宽表' : 'WIDE TABLES'}</div><div class="meta-box-v">${esc(mvs)}</div></div>
    </div>
    ${tableHtml}
  `;
}

function renderDetailInspectionsTab(row) {
  const inspects = cachedInspectHistory.filter((r) => r.tableName === row.name);
  if (inspects.length === 0) {
    document.getElementById('detail-body').innerHTML = `<div class="empty-box">${zh() ? '暂无巡检记录' : 'No inspection runs'}</div>`;
    return;
  }

  document.getElementById('detail-body').innerHTML = inspects.map((insp) => {
    const diffs = insp.mismatches || [];
    const diffHtml = diffs.length === 0
      ? `<div class="quiet-meta" style="color:var(--ok)">${zh() ? '所有热分区数据完全一致' : 'All partitions match'}</div>`
      : `<div class="table-wrap" style="margin-top:10px"><table class="clean-table">
           <thead><tr><th>${zh() ? '日期' : 'DAY'}</th><th>${zh() ? '差异原因' : 'REASON'}</th><th>${zh() ? '源端 / 目标行' : 'SRC / DST'}</th><th></th></tr></thead>
           <tbody>${diffs.map((d) => `
             <tr>
               <td><strong>${esc(d.partitionDay)}</strong></td>
               <td>${esc(d.reason)}</td>
               <td>${d.sourceRowCount} / ${d.targetRowCount}</td>
               <td><button class="btn sm" data-diff-heal-day="${esc(d.partitionDay)}">${zh() ? '补数' : 'Heal'}</button></td>
             </tr>
           `).join('')}</tbody>
         </table></div>`;

    return `
      <div class="card">
        <div class="card-title-row">
          <div>
            <span class="badge ${insp.succeeded ? (diffs.length > 0 ? 'warn' : 'ok') : 'fail'}">${insp.succeeded ? (zh() ? '正常' : 'OK') : (zh() ? '失败' : 'FAIL')}</span>
            <strong style="margin-left:8px;font-family:var(--mono)">${esc(insp.fromDay)} .. ${esc(insp.toDay)}</strong>
          </div>
          <span class="quiet-meta">${esc(fmtTime(insp.checkedAtUtc))}</span>
        </div>
        ${insp.errorMessage ? `<div class="callout danger">${esc(insp.errorMessage)}</div>` : diffHtml}
      </div>
    `;
  }).join('');

  document.querySelectorAll('[data-diff-heal-day]').forEach((b) => {
    b.onclick = () => startTask('heal-partition', row.name, b.dataset.diffHealDay);
  });
}

async function renderDetailSchemaTab(row, force = false) {
  const body = document.getElementById('detail-body');
  if (!force && cachedSchemaByTable[row.name]) { paintSchemaTab(row, cachedSchemaByTable[row.name]); return; }
  body.innerHTML = '<div class="empty-box">Loading…</div>';
  try {
    const data = await apiJson(`/api/tables/${encodeURIComponent(row.name)}/describe`);
    cachedSchemaByTable[row.name] = data;
    if (selectedTableName === row.name && detailTab === 'schema') paintSchemaTab(row, data);
  } catch (err) {
    body.innerHTML = `<div class="card"><div class="callout danger">${esc(err.message)}</div><button class="btn sm" id="btn-retry-schema">${zh() ? '重试' : 'Retry'}</button></div>`;
    document.getElementById('btn-retry-schema').onclick = () => renderDetailSchemaTab(row, true);
  }
}

function paintSchemaTab(row, data) {
  const cols = data.schema?.columns || [];
  document.getElementById('detail-body').innerHTML = `
    <div class="card">
      <div class="card-title-row">
        <div><h3>Doris DDL</h3><div class="quiet-meta">${esc(data.schema?.fingerprint || '-')}</div></div>
        <div style="display:flex;gap:8px">
          <button class="btn sm ghost" id="btn-dl-ddl">.sql</button>
          <button class="btn sm primary" id="btn-cp-ddl">${zh() ? '复制' : 'Copy'}</button>
        </div>
      </div>
      <div class="code-block">${esc(data.dorisDdl)}</div>
    </div>
    <div class="card flush">
      <div class="table-wrap"><table class="clean-table">
        <thead><tr><th>COLUMN</th><th>NATIVE</th><th>CANONICAL</th><th>NULL</th></tr></thead>
        <tbody>${cols.map((c) => `
          <tr>
            <td><strong>${esc(c.name)}</strong>${c.isPrimaryKey ? ' <span class="code-tag">PK</span>' : ''}</td>
            <td>${esc(c.nativeType)}</td>
            <td>${esc(c.canonicalType)}</td>
            <td>${c.nullable ? 'NULL' : 'NOT NULL'}</td>
          </tr>
        `).join('')}</tbody>
      </table></div>
    </div>
  `;
  document.getElementById('btn-cp-ddl').onclick = async () => {
    await navigator.clipboard.writeText(data.dorisDdl || '');
    toast(zh() ? '已复制 SQL' : 'Copied', 'ok');
  };
  document.getElementById('btn-dl-ddl').onclick = () => {
    const a = document.createElement('a');
    a.href = URL.createObjectURL(new Blob([data.dorisDdl || ''], { type: 'text/sql;charset=utf-8' }));
    a.download = `${row.name}.doris.sql`;
    a.click();
  };
}

async function renderDetailPreviewTab(row, limit = 20, force = false) {
  const body = document.getElementById('detail-body');
  const key = `${row.name}:${limit}`;
  if (!force && cachedPreviewByTable[key]) { paintPreviewTab(cachedPreviewByTable[key]); return; }
  body.innerHTML = '<div class="empty-box">Loading…</div>';
  try {
    const data = await apiJson(`/api/tables/${encodeURIComponent(row.name)}/preview?limit=${limit}`);
    cachedPreviewByTable[key] = data;
    if (selectedTableName === row.name && detailTab === 'preview') paintPreviewTab(data);
  } catch (err) {
    body.innerHTML = `<div class="card"><div class="callout danger">${esc(err.message)}</div><button class="btn sm" id="btn-retry-prev">${zh() ? '重试' : 'Retry'}</button></div>`;
    document.getElementById('btn-retry-prev').onclick = () => renderDetailPreviewTab(row, limit, true);
  }
}

function paintPreviewTab(data) {
  const cols = data.columns || [];
  const rows = data.rows || [];
  document.getElementById('detail-body').innerHTML = `
    <div class="card flush">
      ${rows.length === 0 ? '<div class="empty-box">0 rows</div>' : `
        <div class="table-wrap" style="max-height:60vh">
          <table class="preview-table">
            <thead><tr><th>#</th>${cols.map((c) => `<th>${esc(c)}</th>`).join('')}</tr></thead>
            <tbody>${rows.map((r) => `<tr><td>${r.rowNumber}</td>${(r.rawValues || []).map((v) => `<td>${v === null || v === undefined ? '<span class="quiet-meta">NULL</span>' : esc(v)}</td>`).join('')}</tr>`).join('')}</tbody>
          </table>
        </div>`}
    </div>
  `;
}

/* ==================== PAGE 03: WIDE TABLES LIST (PLAIN CHINESE) ==================== */
function renderWideList() {
  document.getElementById('wide-count').textContent = cachedWideTables.length;
  const listEl = document.getElementById('wide-list');
  const emptyEl = document.getElementById('wide-empty');

  if (cachedWideTables.length === 0) {
    listEl.innerHTML = '';
    listEl.classList.add('hidden');
    emptyEl.classList.remove('hidden');
    return;
  }

  listEl.classList.remove('hidden');
  emptyEl.classList.add('hidden');

  listEl.innerHTML = cachedWideTables.map((w) => {
    const kindText = wideKindLabel(w.kind);
    const descOrSource = w.description || `${(w.upstreamTables || []).join(' + ')} → ${w.name}`;
    let dotCls = 'idle';
    let stateCls = '';
    let stateText = zh() ? '未创建' : 'Not deployed';

    if (w.latestRun) {
      if (w.latestRun.succeeded) {
        dotCls = 'ok';
        stateCls = 'ok';
        stateText = `${wideActionLabel(w.latestRun.action)} · ${fmtDuration(w.latestRun.startedAtUtc, w.latestRun.finishedAtUtc)}`;
      } else {
        dotCls = 'fail';
        stateCls = 'fail';
        stateText = zh() ? '执行失败' : 'Failed';
      }
    }

    return `
      <div class="pipeline-row" data-open-wide="${esc(w.name)}">
        <div class="pl-left">
          <span class="sq-dot ${dotCls}"></span>
          <span class="pl-name">${esc(w.name)}</span>
        </div>
        <div class="pl-mid">
          <span class="code-tag">${esc(kindText)}</span>
          <span class="pl-route">${esc(descOrSource)}</span>
        </div>
        <div class="pl-right">
          <span class="pl-state ${stateCls}">${esc(stateText)}</span>
          <span class="pl-arrow" aria-hidden="true">→</span>
        </div>
      </div>
    `;
  }).join('');

  listEl.querySelectorAll('[data-open-wide]').forEach((el) => {
    el.onclick = () => openWideDetail(el.dataset.openWide);
  });
}

/* ==================== PAGE 03B: WIDE TABLE DETAIL (PLAIN CHINESE + PREVIEW) ==================== */
function renderWideDetail() {
  const w = cachedWideTables.find((x) => x.name === selectedWideName);
  if (!w) { goPage('wide'); return; }

  const hasRun = !!w.latestRun;
  const dotCls = !hasRun ? 'idle' : w.latestRun.succeeded ? 'ok' : 'fail';
  document.getElementById('wide-status-dot').className = `sq-dot ${dotCls}`;
  document.getElementById('wide-name').textContent = w.name;
  document.getElementById('wide-kind-badge').textContent = wideKindLabel(w.kind);
  document.getElementById('wide-desc').textContent = w.description
    || (w.kind === 'AsyncMv'
      ? (zh() ? '上游基表同步后，Doris 自动按天分区增量重算此宽表' : 'Auto-refreshed by Doris when upstream base tables change')
      : (zh() ? '上游基表同步后，在 Doris 内自动执行此汇总 SQL' : 'Executed in Doris when upstream base tables change'));

  // Smart single primary CTA: first time -> 首次建表, already deployed -> 立即重算
  const primaryBtn = document.getElementById('btn-wide-primary');
  primaryBtn.textContent = hasRun
    ? (zh() ? '立即重算' : 'Refresh Now')
    : (zh() ? '首次建表' : 'Create in Doris');
  primaryBtn.dataset.action = hasRun ? 'wide-run' : 'wide-deploy';

  // Visual lineage bar
  const ups = w.upstreamTables || [];
  const upHtml = ups.length > 0
    ? ups.map((name, idx) => {
        const tb = cachedTables.find((x) => x.name.toLowerCase() === name.toLowerCase());
        const dCls = !tb?.latestSync ? 'idle' : tb.latestSync.succeeded ? 'ok' : 'fail';
        const plus = idx > 0 ? '<span class="lineage-op">+</span>' : '';
        return `${plus}<button type="button" class="lineage-chip" data-jump-base="${esc(name)}"><span class="sq-dot ${dCls}"></span>${esc(name)}</button>`;
      }).join('')
    : `<span class="quiet-meta">${zh() ? '无绑定上游基表（仅手动触发）' : 'Manual only'}</span>`;

  document.getElementById('wide-lineage').innerHTML = `
    ${upHtml}
    <span class="lineage-op">── ${zh() ? 'Doris 聚合计算' : 'Doris Compute'} ──▶</span>
    <span class="lineage-chip target">${esc(cachedOverview?.dorisDatabase || 'ods')}.${esc(w.name)}</span>
  `;

  document.querySelectorAll('[data-jump-base]').forEach((b) => {
    b.onclick = () => {
      if (cachedTables.some((x) => x.name.toLowerCase() === b.dataset.jumpBase.toLowerCase())) {
        openPipelineDetail(b.dataset.jumpBase);
      }
    };
  });

  if (wideTab === 'preview') renderWidePreviewTab(w);
  else if (wideTab === 'runs') renderWideRunsTab(w);
  else if (wideTab === 'sql') renderWideSqlTab(w);
}

function openWideMenu(anchorBtn) {
  const w = cachedWideTables.find((x) => x.name === selectedWideName);
  if (!w) return;
  const menu = document.getElementById('wide-menu');
  menu.innerHTML = `
    <button class="menu-item" data-wm="doris-status">${zh() ? '查询 Doris 实时状态' : 'Check Doris Status'}</button>
    <button class="menu-item" data-wm="deploy">${zh() ? '首次建表 / 同步定义' : 'Deploy to Doris'}</button>
    ${w.kind === 'AsyncMv' ? `<button class="menu-item danger" data-wm="recreate">${zh() ? '删除并重建宽表' : 'Drop & Recreate'}</button>` : ''}
  `;
  menu.classList.remove('hidden');
  const rect = anchorBtn.getBoundingClientRect();
  menu.style.left = `${Math.min(window.innerWidth - 190, Math.max(12, rect.right - 180))}px`;
  menu.style.top = `${rect.bottom + 6}px`;
}

function closeWideMenu() {
  document.getElementById('wide-menu').classList.add('hidden');
}

async function renderWidePreviewTab(w, force = false) {
  const body = document.getElementById('wide-body');
  if (!force && cachedWidePreviewByName[w.name]) {
    paintWidePreview(w, cachedWidePreviewByName[w.name]);
    return;
  }
  body.innerHTML = '<div class="empty-box">Loading…</div>';
  try {
    const data = await apiJson(`/api/wide-tables/${encodeURIComponent(w.name)}/preview?limit=20`);
    cachedWidePreviewByName[w.name] = data;
    if (selectedWideName === w.name && wideTab === 'preview') paintWidePreview(w, data);
  } catch (err) {
    body.innerHTML = `
      <div class="card">
        <div class="callout danger">${esc(err.message)}</div>
        <button class="btn sm" id="btn-wprev-retry">${zh() ? '重试加载' : 'Retry'}</button>
      </div>`;
    document.getElementById('btn-wprev-retry').onclick = () => renderWidePreviewTab(w, true);
  }
}

function paintWidePreview(w, data) {
  const cols = data.columns || [];
  const rows = data.rows || [];
  document.getElementById('wide-body').innerHTML = `
    <div class="card flush">
      ${rows.length === 0
        ? `<div class="empty-box">${zh() ? '宽表暂无数据，请先确认上游基表已同步并点击「立即重算」。' : 'No rows yet.'}</div>`
        : `<div class="table-wrap" style="max-height:58vh">
             <table class="preview-table">
               <thead><tr><th>#</th>${cols.map((c) => `<th>${esc(c)}</th>`).join('')}</tr></thead>
               <tbody>${rows.map((vals, idx) => `<tr><td>${idx + 1}</td>${vals.map((v) => `<td>${v === null || v === undefined ? '<span class="quiet-meta">NULL</span>' : esc(v)}</td>`).join('')}</tr>`).join('')}</tbody>
             </table>
           </div>`}
    </div>
  `;
}

function renderWideRunsTab(w) {
  const runs = cachedWideHistory.filter((r) => r.wideTableName === w.name);
  const live = cachedDorisMvStatus?.items?.find((m) => m.name.toLowerCase() === w.name.toLowerCase());

  const strip = live
    ? `<div class="meta-strip">
         <div class="meta-box"><div class="meta-box-k">${zh() ? 'Doris 状态' : 'DORIS STATE'}</div><div class="meta-box-v">${esc(live.state)}</div></div>
         <div class="meta-box"><div class="meta-box-k">${zh() ? '与基表一致' : 'IN SYNC'}</div><div class="meta-box-v">${live.syncWithBaseTable ? (zh() ? '已同步' : 'YES') : (zh() ? '待重算' : 'STALE')}</div></div>
         <div class="meta-box"><div class="meta-box-k">${zh() ? '上次刷新' : 'LAST REFRESH'}</div><div class="meta-box-v">${esc(live.lastRefreshState || '-')} · ${esc(live.lastRefreshDuration || '-')}</div></div>
         <div class="meta-box"><div class="meta-box-k">${zh() ? '刷新时间' : 'UPDATED'}</div><div class="meta-box-v">${esc(live.lastRefreshTime || '-')}</div></div>
       </div>`
    : `<div class="meta-strip">
         <div class="meta-box"><div class="meta-box-k">${zh() ? '宽表类型' : 'TYPE'}</div><div class="meta-box-v">${esc(wideKindLabel(w.kind))}</div></div>
         <div class="meta-box"><div class="meta-box-k">${zh() ? '自动分区列' : 'PARTITION'}</div><div class="meta-box-v">${esc(w.partitionColumn || '-')}</div></div>
         <div class="meta-box"><div class="meta-box-k">${zh() ? '分桶方式' : 'BUCKETING'}</div><div class="meta-box-v">${esc(w.distributedByColumn || (zh() ? '随机自动' : 'RANDOM'))}</div></div>
         <div class="meta-box"><div class="meta-box-k">${zh() ? '联动基表' : 'UPSTREAM'}</div><div class="meta-box-v">${(w.upstreamTables || []).length} ${zh() ? '张' : 'tables'}</div></div>
       </div>`;

  const tableHtml = runs.length === 0
    ? `<div class="empty-box">${zh() ? '暂无执行记录' : 'No runs yet'}</div>`
    : `<div class="card flush"><div class="table-wrap"><table class="clean-table">
         <thead><tr><th>${zh() ? '状态' : 'Status'}</th><th>${zh() ? '时间' : 'Time'}</th><th>${zh() ? '操作' : 'Action'}</th><th>${zh() ? '耗时' : 'Elapsed'}</th><th>${zh() ? '结果说明' : 'Result'}</th></tr></thead>
         <tbody>${runs.map((r) => `
           <tr>
             <td><span class="badge ${r.succeeded ? 'ok' : 'fail'}">${r.succeeded ? (zh() ? '正常' : 'OK') : (zh() ? '失败' : 'FAIL')}</span></td>
             <td>${esc(fmtTime(r.startedAtUtc))}</td>
             <td>${esc(wideActionLabel(r.action))}</td>
             <td>${esc(fmtDuration(r.startedAtUtc, r.finishedAtUtc))}</td>
             <td style="max-width:380px;color:${r.errorMessage ? 'var(--signal)' : 'var(--muted)'}">${esc(r.errorMessage || r.message || '-')}</td>
           </tr>
         `).join('')}</tbody>
       </table></div></div>`;

  document.getElementById('wide-body').innerHTML = strip + tableHtml;
}

async function renderWideSqlTab(w) {
  const body = document.getElementById('wide-body');
  if (!cachedWideDdlByName[w.name]) {
    body.innerHTML = '<div class="empty-box">Loading…</div>';
    try {
      cachedWideDdlByName[w.name] = await apiJson(`/api/wide-tables/${encodeURIComponent(w.name)}/ddl`);
    } catch (err) {
      body.innerHTML = `<div class="callout danger">${esc(err.message)}</div>`;
      return;
    }
  }
  const ddl = cachedWideDdlByName[w.name]?.ddl || w.querySql || '';
  body.innerHTML = `
    <div class="card">
      <div class="card-title-row">
        <h3>${w.kind === 'AsyncMv' ? (zh() ? '自动生成的 Doris 建宽表 SQL' : 'Generated Doris Async MV DDL') : (zh() ? 'Doris 汇总加工 SQL' : 'Doris SQL Script')}</h3>
        <button class="btn sm primary" id="btn-w-copy">${zh() ? '复制 SQL' : 'Copy'}</button>
      </div>
      <div class="code-block">${esc(ddl)}</div>
    </div>
  `;
  document.getElementById('btn-w-copy').onclick = async () => {
    await navigator.clipboard.writeText(ddl);
    toast(zh() ? '已复制 SQL' : 'Copied', 'ok');
  };
}

/* ==================== DRAWERS & MODALS ==================== */
function openDrawer(title, sub, bodyHtml, footerHtml = '', kind = null) {
  openDrawerKind = kind;
  document.getElementById('drawer-title').textContent = title;
  document.getElementById('drawer-sub').textContent = sub || '';
  document.getElementById('drawer-body').innerHTML = bodyHtml;
  const footer = document.getElementById('drawer-footer');
  if (footerHtml) { footer.innerHTML = footerHtml; footer.classList.remove('hidden'); }
  else footer.classList.add('hidden');
  document.getElementById('drawer-backdrop').classList.remove('hidden');
  document.getElementById('drawer').classList.remove('hidden');
}

function closeDrawer() {
  openDrawerKind = null;
  document.getElementById('drawer-backdrop').classList.add('hidden');
  document.getElementById('drawer').classList.add('hidden');
}

function openModal(title, sub, bodyHtml, footerHtml) {
  document.getElementById('modal-title').textContent = title;
  document.getElementById('modal-sub').textContent = sub || '';
  document.getElementById('modal-body').innerHTML = bodyHtml;
  document.getElementById('modal-footer').innerHTML = footerHtml;
  document.getElementById('modal-backdrop').classList.remove('hidden');
  document.getElementById('modal').classList.remove('hidden');
}

function closeModal() {
  document.getElementById('modal-backdrop').classList.add('hidden');
  document.getElementById('modal').classList.add('hidden');
}

function renderTasksDrawer() {
  const html = cachedTasks.length === 0
    ? `<div class="empty-box">${esc(t('web.tasks.empty'))}</div>`
    : cachedTasks.map((tk) => {
        const cls = tk.status === 'Running' ? 'warn' : tk.status === 'Succeeded' ? 'ok' : 'fail';
        return `
          <div class="task-card">
            <div class="task-top">
              <div><span class="badge ${cls}">${esc(tk.status)}</span> <strong style="margin-left:6px">${esc(tk.action)}</strong> <span class="quiet-meta">${esc(tk.target)}</span></div>
              <div>
                <span class="quiet-meta" style="margin-right:8px">${esc(fmtDuration(tk.startedAtUtc, tk.finishedAtUtc))}</span>
                ${tk.status === 'Running' ? `<button class="btn sm danger" data-cancel-task="${esc(tk.taskId)}">${zh() ? '取消' : 'Cancel'}</button>` : ''}
              </div>
            </div>
            ${tk.summary ? `<div class="task-summary">${esc(tk.summary)}</div>` : ''}
            ${tk.errorMessage ? `<div class="task-summary" style="color:var(--signal)">${esc(tk.errorMessage)}</div>` : ''}
          </div>
        `;
      }).join('');
  openDrawer(zh() ? '后台任务' : 'Tasks', `${cachedTasks.length}`, html, '', 'tasks');
  document.querySelectorAll('[data-cancel-task]').forEach((b) => { b.onclick = () => cancelTask(b.dataset.cancelTask); });
}

async function renderLogsDrawer() {
  const d = cachedOverview?.daemon || {};
  const data = await apiJson(`/api/logs?source=${encodeURIComponent(logSource)}&level=${encodeURIComponent(logLevel)}&search=${encodeURIComponent(logSearchText)}&lines=250`);

  const body = `
    <div class="callout ${d.status === 'Healthy' ? '' : 'danger'}" style="display:flex;justify-content:space-between;align-items:center;gap:10px;flex-wrap:wrap">
      <div><strong>Watchdog · ${esc(d.status || '-')}</strong></div>
      <div style="display:flex;gap:6px">
        <button class="btn sm" id="btn-wd-check">Watchdog</button>
        <button class="btn sm ghost" id="btn-wd-alert">${zh() ? '测试告警' : 'Test Alert'}</button>
      </div>
    </div>
    <div style="display:flex;gap:8px;flex-wrap:wrap;margin-bottom:12px;align-items:center">
      <div class="segmented">
        <button class="seg-btn ${logSource === 'main' ? 'active' : ''}" data-lsrc="main">${zh() ? '主进程' : 'Main'}</button>
        <button class="seg-btn ${logSource === 'watchdog' ? 'active' : ''}" data-lsrc="watchdog">${zh() ? '看门狗' : 'Watchdog'}</button>
        <button class="seg-btn ${logSource === 'web' ? 'active' : ''}" data-lsrc="web">Web</button>
      </div>
      <div class="segmented">
        <button class="seg-btn ${logLevel === 'all' ? 'active' : ''}" data-llvl="all">${zh() ? '全部' : 'All'}</button>
        <button class="seg-btn ${logLevel === 'error' ? 'active' : ''}" data-llvl="error">ERROR</button>
      </div>
      <input type="search" id="drawer-log-search" class="search-line" style="flex:1" value="${esc(logSearchText)}" placeholder="${zh() ? '过滤…' : 'Filter…'}" />
    </div>
    <div class="log-viewer" id="drawer-log-viewer">
      ${(!data.lines || data.lines.length === 0)
        ? `<div class="quiet-meta">${esc(t('web.empty.logs'))}</div>`
        : data.lines.map((line) => `<div class="log-line ${line.includes('[ERROR]') || line.includes('Exception') ? 'error' : line.includes('WARN') ? 'warn' : ''}">${esc(line)}</div>`).join('')}
    </div>
  `;

  openDrawer(zh() ? '日志与看门狗' : 'Logs & Watchdog', `${data.source}.log`, body, '', 'logs');
  const viewer = document.getElementById('drawer-log-viewer');
  if (viewer) viewer.scrollTop = viewer.scrollHeight;

  document.querySelectorAll('[data-lsrc]').forEach((b) => { b.onclick = () => { logSource = b.dataset.lsrc; renderLogsDrawer(); }; });
  document.querySelectorAll('[data-llvl]').forEach((b) => { b.onclick = () => { logLevel = b.dataset.llvl; renderLogsDrawer(); }; });
  document.getElementById('drawer-log-search').oninput = (e) => { logSearchText = e.target.value; renderLogsDrawer(); };
  document.getElementById('btn-wd-check').onclick = async () => {
    const r = await apiJson('/api/watchdog/check', { method: 'POST' });
    toast(`Watchdog: ${r.status}`, r.status === 'Healthy' ? 'ok' : 'error');
  };
  document.getElementById('btn-wd-alert').onclick = async () => {
    try {
      const r = await apiJson('/api/alerts/test', { method: 'POST' });
      toast(`Sent (${r.channel})`, 'ok');
    } catch (err) { toast(err.message, 'error'); }
  };
}

function renderConfigDrawer() {
  if (!cachedConfig) return;
  const c = cachedConfig;
  const body = `
    <div class="card">
      <div class="card-title-row"><h3>SOURCES</h3></div>
      <div class="kv-list">
        ${(c.sources || []).map((s) => `
          <div class="kv-row"><span class="kv-k">${esc(s.name)} (${esc(s.kind)})</span><span class="kv-v">${esc(s.authMode)}</span></div>
          <div class="kv-row"><span class="kv-k">DSN</span><span class="kv-v">${esc(s.connectionSummary)}</span></div>
        `).join('')}
      </div>
    </div>
    <div class="card">
      <div class="card-title-row"><h3>DORIS 4.X</h3></div>
      <div class="kv-list">
        <div class="kv-row"><span class="kv-k">Database</span><span class="kv-v">${esc(c.doris?.database)}</span></div>
        <div class="kv-row"><span class="kv-k">HTTP</span><span class="kv-v">${esc(c.doris?.feHttpEndpoints)}</span></div>
        <div class="kv-row"><span class="kv-k">Query</span><span class="kv-v">${esc(c.doris?.queryHost)}:${esc(c.doris?.queryPort)}</span></div>
        <div class="kv-row"><span class="kv-k">Compression</span><span class="kv-v">${esc(c.doris?.compression)}</span></div>
      </div>
    </div>
    <div class="card">
      <div class="card-title-row"><h3>WATCHDOG / ALERTS</h3></div>
      <div class="kv-list">
        <div class="kv-row"><span class="kv-k">HotWindow</span><span class="kv-v">${c.inspection?.hotWindowDays}d</span></div>
        <div class="kv-row"><span class="kv-k">Alert</span><span class="kv-v">${esc(c.alerts?.channel)} · ${esc(c.alerts?.webhookMode)}</span></div>
        <div class="kv-row"><span class="kv-k">Stale / Repeat</span><span class="kv-v">${c.watchdog?.staleThresholdSeconds}s / ${c.watchdog?.repeatAlertIntervalSeconds}s</span></div>
      </div>
    </div>
  `;
  openDrawer(zh() ? '系统配置' : 'Configuration', c.configFilePath || '', body, '', 'config');
}

/* ==================== ACTIONS & EDITORS ==================== */
async function runConnectivityCheck() {
  const btn = document.getElementById('btn-check-conn');
  btn.disabled = true;
  try {
    cachedConnResults = await apiJson('/api/check', { method: 'POST' });
    renderHealthPage(cachedOverview, cachedConfig);
    const failed = cachedConnResults.items.filter((x) => !x.ok).length;
    toast(failed === 0 ? (zh() ? '全部连通' : 'All OK') : (zh() ? `${failed} 项连接失败` : `${failed} failed`), failed === 0 ? 'ok' : 'error');
  } catch (err) { toast(err.message, 'error'); }
  finally { btn.disabled = false; }
}

async function startTask(action, tableName = null, partitionDay = null) {
  try {
    const task = await apiJson('/api/tasks/run', { method: 'POST', body: JSON.stringify({ action, tableName, partitionDay }) });
    toast(`${task.action} · ${task.target}`, 'ok');
    if (action.startsWith('wide-') && tableName) {
      delete cachedWidePreviewByName[tableName];
    }
    await refreshAll(true);
  } catch (err) { toast(err.message, 'error'); }
}

async function cancelTask(taskId) {
  try {
    await apiJson(`/api/tasks/${encodeURIComponent(taskId)}/cancel`, { method: 'POST' });
    toast(zh() ? '已取消' : 'Cancelled', 'info');
    await refreshAll(true);
  } catch (err) { toast(err.message, 'error'); }
}

function openFullSyncConfirmModal(tableName) {
  const row = cachedTables.find((x) => x.name === tableName);
  if (!row) return;
  openModal(
    t('web.confirm.full.title'),
    `${row.sourceTable} → Doris.${row.targetTable}`,
    `<div class="callout danger">${esc(t('web.confirm.full.desc'))}</div>`,
    `<button class="btn ghost" id="m-cancel">${zh() ? '取消' : 'Cancel'}</button><button class="btn danger" id="m-ok">${zh() ? '确认' : 'Confirm'}</button>`
  );
  document.getElementById('m-cancel').onclick = closeModal;
  document.getElementById('m-ok').onclick = () => { closeModal(); startTask('sync-full', tableName); };
}

function openHealDateModal(tableName) {
  const today = new Date().toISOString().slice(0, 10);
  openModal(
    t('web.heal.title'),
    tableName,
    `<div class="form-field"><label for="heal-day">${esc(t('web.heal.date_label'))}</label><input type="date" id="heal-day" class="form-control" value="${today}" /></div>`,
    `<button class="btn ghost" id="m-cancel">${zh() ? '取消' : 'Cancel'}</button><button class="btn primary" id="m-ok">${zh() ? '执行' : 'Run'}</button>`
  );
  document.getElementById('m-cancel').onclick = closeModal;
  document.getElementById('m-ok').onclick = () => {
    const day = document.getElementById('heal-day').value;
    if (!day) return;
    closeModal();
    startTask('heal-partition', tableName, day);
  };
}

function openTableEditorDrawer(existing = null) {
  const sources = (cachedConfig?.sources || []).map((s) => s.name);
  const isEdit = !!existing;
  const v = existing || {
    name: '', sourceName: sources[0] || '', sourceSchema: '', sourceTable: '', targetTable: '',
    primaryKeys: [], partitionColumn: '', updateTimeColumn: '', strategy: 'UpdateTime',
    parallelism: 4, writeParallelism: 2, checksumNumericColumn: '', checksumColumns: [], downstreamMaterializedViews: []
  };

  const body = `
    <form id="table-form" class="form-grid">
      <div class="form-field"><label>管道名 *</label><input class="form-control" name="name" value="${esc(v.name)}" required /></div>
      <div class="form-field"><label>源库 *</label><select class="form-control" name="sourceName">${sources.map((s) => `<option value="${esc(s)}" ${s === v.sourceName ? 'selected' : ''}>${esc(s)}</option>`).join('')}</select></div>
      <div class="form-field"><label>Schema</label><input class="form-control" name="sourceSchema" value="${esc(v.sourceSchema || '')}" /></div>
      <div class="form-field"><label>源表 *</label><input class="form-control" name="sourceTable" value="${esc(v.sourceTable)}" required /></div>
      <div class="form-field"><label>Doris 目标表 *</label><input class="form-control" name="targetTable" value="${esc(v.targetTable)}" required /></div>
      <div class="form-field"><label>增量策略</label><select class="form-control" name="incrementalStrategy"><option value="UpdateTime" ${v.strategy === 'UpdateTime' ? 'selected' : ''}>UpdateTime</option><option value="OracleMlog" ${v.strategy === 'OracleMlog' ? 'selected' : ''}>OracleMlog</option></select></div>
      <div class="form-field"><label>主键列</label><input class="form-control" name="primaryKeys" value="${esc((v.primaryKeys || []).join(', '))}" /></div>
      <div class="form-field"><label>分区列</label><input class="form-control" name="partitionColumn" value="${esc(v.partitionColumn || '')}" /></div>
      <div class="form-field"><label>更新时间列</label><input class="form-control" name="updateTimeColumn" value="${esc(v.updateTimeColumn || '')}" /></div>
      <div class="form-field"><label>数值校验列</label><input class="form-control" name="checksumNumericColumn" value="${esc(v.checksumNumericColumn || '')}" /></div>
      <div class="form-field full"><label>哈希校验列</label><input class="form-control" name="checksumColumns" value="${esc((v.checksumColumns || []).join(', '))}" /></div>
      <div class="form-field full"><label>下游宽表</label><input class="form-control" name="downstreamMaterializedViews" value="${esc((v.downstreamMaterializedViews || []).join(', '))}" /></div>
      <div class="form-field"><label>读并发</label><input type="number" class="form-control" name="parallelism" min="1" max="32" value="${v.parallelism || 4}" /></div>
      <div class="form-field"><label>写并发</label><input type="number" class="form-control" name="writeParallelism" min="1" max="16" value="${v.writeParallelism || 2}" /></div>
    </form>
  `;

  const delBtn = isEdit ? `<button class="btn danger-outline" style="margin-right:auto" id="btn-ed-del">${zh() ? '删除' : 'Delete'}</button>` : '';
  const footer = `${delBtn}<button class="btn ghost" id="btn-ed-cancel">${zh() ? '取消' : 'Cancel'}</button><button class="btn primary" id="btn-ed-save">${zh() ? '保存' : 'Save'}</button>`;
  openDrawer(isEdit ? existing.name : (zh() ? '新增管道' : 'New Pipeline'), '', body, footer);

  document.getElementById('btn-ed-cancel').onclick = closeDrawer;
  if (isEdit) {
    document.getElementById('btn-ed-del').onclick = async () => {
      try {
        await apiJson(`/api/tables/${encodeURIComponent(existing.name)}`, { method: 'DELETE' });
        closeDrawer();
        goPage('pipelines');
        toast(`Removed '${existing.name}'`, 'ok');
        await refreshAll(true);
      } catch (err) { toast(err.message, 'error'); }
    };
  }
  document.getElementById('btn-ed-save').onclick = async () => {
    const fd = new FormData(document.getElementById('table-form'));
    const csv = (s) => String(s || '').split(',').map((x) => x.trim()).filter(Boolean);
    const payload = {
      ...(existing || {}),
      name: String(fd.get('name') || '').trim(),
      sourceName: String(fd.get('sourceName') || '').trim(),
      sourceSchema: String(fd.get('sourceSchema') || '').trim() || null,
      sourceTable: String(fd.get('sourceTable') || '').trim(),
      targetTable: String(fd.get('targetTable') || '').trim(),
      incrementalStrategy: String(fd.get('incrementalStrategy') || 'UpdateTime'),
      primaryKeys: csv(fd.get('primaryKeys')),
      partitionColumn: String(fd.get('partitionColumn') || '').trim() || null,
      updateTimeColumn: String(fd.get('updateTimeColumn') || '').trim() || null,
      checksumNumericColumn: String(fd.get('checksumNumericColumn') || '').trim() || null,
      checksumColumns: csv(fd.get('checksumColumns')),
      downstreamMaterializedViews: csv(fd.get('downstreamMaterializedViews')),
      parallelism: Math.max(1, Number(fd.get('parallelism') || 4)),
      writeParallelism: Math.max(1, Number(fd.get('writeParallelism') || 2)),
      columns: existing?.columns || []
    };
    try {
      const url = isEdit ? `/api/tables/${encodeURIComponent(existing.name)}` : '/api/tables';
      await apiJson(url, { method: isEdit ? 'PUT' : 'POST', body: JSON.stringify(payload) });
      closeDrawer();
      if (isEdit) selectedTableName = payload.name;
      toast(zh() ? '已保存' : 'Saved', 'ok');
      await refreshAll(true);
    } catch (err) { toast(err.message, 'error'); }
  };
}

function openWideEditorDrawer(existing = null) {
  const isEdit = !!existing;
  const v = existing || {
    name: '',
    kind: 'AsyncMv',
    description: '',
    upstreamTables: cachedTables.length > 0 ? [cachedTables[0].name] : [],
    partitionColumn: 'CREATE_DAY',
    distributedByColumn: '',
    gracePeriodSeconds: 60,
    querySql: 'SELECT\n    date_trunc(o.CREATE_TIME, \'day\') AS CREATE_DAY,\n    o.ORDER_ID,\n    o.QTY\nFROM ods_mfg.ods_mes_work_order o'
  };

  const body = `
    <form id="wide-form" class="form-grid">
      <div class="form-field"><label>宽表名 *</label><input class="form-control" name="name" value="${esc(v.name)}" required placeholder="dws_mes_order_wide" /></div>
      <div class="form-field"><label>聚合方式 *</label><select class="form-control" name="kind"><option value="AsyncMv" ${v.kind === 'AsyncMv' ? 'selected' : ''}>自动宽表（Doris 异步物化视图）</option><option value="SqlScript" ${v.kind === 'SqlScript' ? 'selected' : ''}>汇总脚本（Doris 加工 SQL）</option></select></div>
      <div class="form-field full"><label>用途说明</label><input class="form-control" name="description" value="${esc(v.description || '')}" placeholder="例如：把工单表和产品表关联，供看板直接查询" /></div>
      <div class="form-field full"><label>依赖的同步基表（逗号分隔，基表一更新就自动重算）</label><input class="form-control" name="upstreamTables" value="${esc((v.upstreamTables || []).join(', '))}" placeholder="mes_work_order, mes_product" /></div>
      <div class="form-field"><label>按天分区列（自动宽表用）</label><input class="form-control" name="partitionColumn" value="${esc(v.partitionColumn || '')}" placeholder="CREATE_DAY" /></div>
      <div class="form-field"><label>分桶列（留空自动分配）</label><input class="form-control" name="distributedByColumn" value="${esc(v.distributedByColumn || '')}" placeholder="ORDER_ID" /></div>
      <div class="form-field full"><label>聚合查询 SQL *</label><textarea class="form-control" name="querySql" required>${esc(v.querySql || '')}</textarea></div>
    </form>
  `;

  const delBtn = isEdit ? `<button class="btn danger-outline" style="margin-right:auto" id="btn-wed-del">${zh() ? '删除' : 'Delete'}</button>` : '';
  const footer = `${delBtn}<button class="btn ghost" id="btn-wed-cancel">${zh() ? '取消' : 'Cancel'}</button><button class="btn primary" id="btn-wed-save">${zh() ? '保存' : 'Save'}</button>`;
  openDrawer(isEdit ? existing.name : (zh() ? '新增宽表' : 'New Wide Table'), 'Apache Doris 4.x', body, footer);

  document.getElementById('btn-wed-cancel').onclick = closeDrawer;
  if (isEdit) {
    document.getElementById('btn-wed-del').onclick = async () => {
      try {
        await apiJson(`/api/wide-tables/${encodeURIComponent(existing.name)}`, { method: 'DELETE' });
        closeDrawer();
        goPage('wide');
        toast(zh() ? '已删除' : 'Removed', 'ok');
        await refreshAll(true);
      } catch (err) { toast(err.message, 'error'); }
    };
  }
  document.getElementById('btn-wed-save').onclick = async () => {
    const fd = new FormData(document.getElementById('wide-form'));
    const csv = (s) => String(s || '').split(',').map((x) => x.trim()).filter(Boolean);
    const payload = {
      name: String(fd.get('name') || '').trim(),
      kind: String(fd.get('kind') || 'AsyncMv'),
      description: String(fd.get('description') || '').trim() || null,
      upstreamTables: csv(fd.get('upstreamTables')),
      partitionColumn: String(fd.get('partitionColumn') || '').trim() || null,
      distributedByColumn: String(fd.get('distributedByColumn') || '').trim() || null,
      gracePeriodSeconds: existing?.gracePeriodSeconds ?? 60,
      querySql: String(fd.get('querySql') || '').trim()
    };
    try {
      const url = isEdit ? `/api/wide-tables/${encodeURIComponent(existing.name)}` : '/api/wide-tables';
      await apiJson(url, { method: isEdit ? 'PUT' : 'POST', body: JSON.stringify(payload) });
      delete cachedWideDdlByName[payload.name];
      delete cachedWidePreviewByName[payload.name];
      if (isEdit) delete cachedWideDdlByName[existing.name];
      closeDrawer();
      if (isEdit) selectedWideName = payload.name;
      toast(zh() ? '已保存' : 'Saved', 'ok');
      await refreshAll(true);
    } catch (err) { toast(err.message, 'error'); }
  };
}

/* ==================== EVENTS ==================== */
document.getElementById('btn-go-home').onclick = () => goPage('health');
document.querySelectorAll('.pnav-item').forEach((b) => {
  b.onclick = () => goPage(b.dataset.page);
});

document.getElementById('btn-back-pipelines').onclick = () => goPage('pipelines');
document.getElementById('btn-back-wide').onclick = () => goPage('wide');

document.getElementById('btn-open-tasks').onclick = renderTasksDrawer;
document.getElementById('btn-open-logs').onclick = renderLogsDrawer;
document.getElementById('btn-open-config').onclick = renderConfigDrawer;
document.getElementById('btn-check-conn').onclick = runConnectivityCheck;
document.getElementById('btn-theme').onclick = () => applyTheme(document.documentElement.getAttribute('data-theme') === 'dark' ? 'light' : 'dark');
document.getElementById('btn-lang').onclick = async () => {
  await loadI18n(zh() ? 'en-US' : 'zh-CN');
  await refreshAll(true);
};

document.getElementById('btn-clear-source-filter').onclick = () => {
  sourceFilter = null;
  renderPipelineList();
};
document.getElementById('table-search').oninput = renderPipelineList;
document.getElementById('btn-add-table').onclick = () => openTableEditorDrawer(null);
document.getElementById('btn-add-wide').onclick = () => openWideEditorDrawer(null);

document.getElementById('btn-detail-inc').onclick = () => selectedTableName && startTask('sync-inc', selectedTableName);
document.getElementById('btn-detail-inspect-heal').onclick = () => selectedTableName && startTask('inspect-heal', selectedTableName);
document.getElementById('btn-detail-more').onclick = (e) => { e.stopPropagation(); openDetailMenu(e.currentTarget); };

document.getElementById('btn-wide-primary').onclick = (e) => {
  if (!selectedWideName) return;
  const act = e.currentTarget.dataset.action || 'wide-run';
  startTask(act, selectedWideName);
};
document.getElementById('btn-wide-edit').onclick = () => {
  const w = cachedWideTables.find((x) => x.name === selectedWideName);
  if (w) openWideEditorDrawer(w);
};
document.getElementById('btn-wide-more').onclick = (e) => { e.stopPropagation(); openWideMenu(e.currentTarget); };

document.getElementById('detail-menu').onclick = (e) => {
  const btn = e.target.closest('[data-dm]');
  if (!btn || !selectedTableName) return;
  const act = btn.dataset.dm;
  closeDetailMenu();
  if (act === 'inspect-readonly') startTask('inspect-readonly', selectedTableName);
  else if (act === 'heal-day') openHealDateModal(selectedTableName);
  else if (act === 'refresh-mv') startTask('refresh-mv', selectedTableName);
  else if (act === 'sync-full') openFullSyncConfirmModal(selectedTableName);
  else if (act === 'edit') openTableEditorDrawer(cachedTables.find((x) => x.name === selectedTableName));
};

document.getElementById('wide-menu').onclick = async (e) => {
  const btn = e.target.closest('[data-wm]');
  if (!btn || !selectedWideName) return;
  const act = btn.dataset.wm;
  closeWideMenu();
  if (act === 'deploy') startTask('wide-deploy', selectedWideName);
  else if (act === 'recreate') startTask('wide-recreate', selectedWideName);
  else if (act === 'doris-status') {
    try {
      cachedDorisMvStatus = await apiJson('/api/wide-tables/doris-status');
      wideTab = 'runs';
      document.querySelectorAll('#view-wide-detail .dtab').forEach((b) => b.classList.toggle('active', b.dataset.wtab === 'runs'));
      renderWideDetail();
      toast(zh() ? `已获取 Doris 侧 ${cachedDorisMvStatus.items.length} 个宽表状态` : `Loaded ${cachedDorisMvStatus.items.length} MV(s)`, 'ok');
    } catch (err) { toast(err.message, 'error'); }
  }
};

document.addEventListener('click', (e) => {
  if (!e.target.closest('#detail-menu') && !e.target.closest('#btn-detail-more')) closeDetailMenu();
  if (!e.target.closest('#wide-menu') && !e.target.closest('#btn-wide-more')) closeWideMenu();
});

document.querySelectorAll('#view-pipeline-detail .dtab').forEach((btn) => {
  btn.onclick = () => {
    detailTab = btn.dataset.dtab;
    document.querySelectorAll('#view-pipeline-detail .dtab').forEach((x) => x.classList.toggle('active', x === btn));
    renderPipelineDetail();
  };
});

document.querySelectorAll('#view-wide-detail .dtab').forEach((btn) => {
  btn.onclick = () => {
    wideTab = btn.dataset.wtab;
    document.querySelectorAll('#view-wide-detail .dtab').forEach((x) => x.classList.toggle('active', x === btn));
    renderWideDetail();
  };
});

document.getElementById('btn-close-drawer').onclick = closeDrawer;
document.getElementById('drawer-backdrop').onclick = closeDrawer;
document.getElementById('btn-close-modal').onclick = closeModal;
document.getElementById('modal-backdrop').onclick = closeModal;

/* ==================== BOOT ==================== */
(async () => {
  applyTheme(localStorage.getItem('lethewake_theme') || 'light');
  const overview = await apiJson('/api/overview');
  await loadI18n(overview.defaultLanguage || 'zh-CN');
  await refreshAll(true);
  setInterval(() => refreshAll(true), 5000);
})();
