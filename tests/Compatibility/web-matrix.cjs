// Run after building Web in Release. Supply PLAYWRIGHT_MODULE if Playwright is not
// installed next to this script. No driver or database connections are used.
const { chromium } = require(process.env.PLAYWRIGHT_MODULE || 'playwright');
const assert = require('node:assert/strict');
const { spawn, execFileSync } = require('node:child_process');
const { once } = require('node:events');
const fs = require('node:fs');
const path = require('node:path');

const root = path.resolve(__dirname, '../..');
const frozen = path.resolve(process.argv[2] || path.join(root, 'artifacts/plugin-migration/baseline'));
const output = path.resolve(process.argv[3] || path.join(root, 'artifacts/plugin-migration/compat'));
const current = path.join(root, 'src/LetheWake.Host.Web');
const sample = process.argv[4] && path.resolve(process.argv[4]);
fs.mkdirSync(output, { recursive: true });
const work = fs.mkdtempSync(path.join(output, 'web-'));

async function run(browser, ui, api, mode = '') {
  const name = mode || ui + '-ui-' + api + '-api';
  const dir = path.join(work, name);
  const host = api === 'old' ? path.join(frozen, 'Web') : path.join(current, 'bin/Release/net11.0');
  const assets = ui === 'old' ? path.join(frozen, 'Web/wwwroot') : path.join(current, 'wwwroot');
  fs.mkdirSync(dir);
  const sampleHome = path.join(work, 'plugins');
  const plugins = path.join(mode === 'legacy-v2' ? dir : sampleHome, 'packages');
  const file = path.join(mode ? sampleHome : dir, 'settings.json');
  const initial = '9223372036854775807';
  if (mode === 'plugins') {
    fs.cpSync(sample, plugins, { recursive: true });
    fs.cpSync(path.join(root, 'samples/plugins/input'), path.join(sampleHome, 'input'), { recursive: true });
    fs.writeFileSync(file, JSON.stringify({ FormatVersion: 2, ProjectName: 'plugins', Language: 'zh-CN',
      Logging: { LogDirectory: './logs' }, StateDbPath: './state.db', Connections: {}, Pipelines: [] }));
  }
  if (mode === 'case-alias') {
    fs.cpSync(sample, plugins, { recursive: true });
    fs.cpSync(path.join(root, 'samples/plugins/input'), path.join(sampleHome, 'input'), { recursive: true });
    const config = JSON.parse(fs.readFileSync(path.join(root, 'samples/plugins/lethewake.v2.json'), 'utf8'));
    const pipeline = config.Pipelines[0];
    pipeline.Source = 'ORDERS';
    pipeline.Target = 'AUDIT';
    pipeline.SourceSchema = 'LEGACY';
    pipeline.PartitionColumn = 'CREATED';
    pipeline.ChecksumColumns = ['status'];
    pipeline.OracleMlogTable = 'MLOG$_OLD';
    pipeline.InitialSequence = '7';
    fs.writeFileSync(file, JSON.stringify(config));
  }
  if (mode === 'legacy-v2') fs.cpSync(sample, plugins, { recursive: true });
  if (!mode) fs.writeFileSync(file, JSON.stringify({
    ProjectName: name, Language: 'zh-CN', StateDbPath: path.join(dir, 'state.db'),
    Logging: { LogDirectory: path.join(dir, 'logs') },
    Sources: { local: { Kind: 'Oracle', InstanceId: 'unconnected' } },
    Doris: { Database: 'offline', ClusterId: 'offline' },
    Tables: [{
      Name: 'orders', PipelineId: 'stable-id', SourceName: 'local', SourceTable: 'orders',
      TargetTable: 'audit', PrimaryKeys: ['id'], IncrementalStrategy: 'OracleMlog',
      DedicatedOracleMlog: true, OracleMlogTable: 'MLOG$_ORDERS', Initialization: 'FromSequence',
      InitialSequence: Number.MAX_SAFE_INTEGER, LegacyMappingHash: 'old-proof'
    }]
  }).replace(String(Number.MAX_SAFE_INTEGER), initial));
  const proc = spawn('dotnet', [path.join(host, 'lethewake-web.dll'), '--config', file,
    ...(['plugins', 'legacy-v2', 'case-alias'].includes(mode) ? ['--plugins', plugins] : []),
    '--webroot', assets, '--urls', 'http://127.0.0.1:0', '--Logging:EventLog:LogLevel:Default', 'None'],
    { cwd: dir, windowsHide: true, stdio: ['ignore', 'pipe', 'pipe'] });
  let page;
  try {
    const url = await new Promise((resolve, reject) => {
      const timeout = setTimeout(() => reject(Error(name + ' startup timed out')), 18000);
      proc.stdout.on('data', chunk => {
        fs.appendFileSync(path.join(dir, 'log.txt'), chunk);
        const m = chunk.toString().match(/http:\/\/127\.0\.0\.1:\d+/);
        if (m) { clearTimeout(timeout); resolve(m[0]); }
      });
      proc.stderr.on('data', chunk => fs.appendFileSync(path.join(dir, 'log.txt'), chunk));
      proc.on('exit', code => { clearTimeout(timeout); reject(Error(name + ' startup ' + code)); });
    });
    page = await browser.newPage({ viewport: { width: 1280, height: 855 } });
    page.setDefaultTimeout(9000);
    const failures = [], requests = [];
    page.on('pageerror', e => failures.push(e.message));
    page.on('response', r => {
      const location = new URL(r.url());
      if (r.status() >= 400 && !(mode === 'legacy-v2' && r.status() === 409 && location.pathname === '/api/tables'))
        failures.push(r.status() + ' ' + location.pathname);
      requests.push(location.pathname);
    });
    const rejection = mode === 'legacy-v2'
      ? page.waitForResponse(response => response.url() === url + '/api/tables') : null;
    await page.goto(url + '/#pipelines');
    if (mode) {
      if (mode === 'plugins') await runSample(page, url, plugins, file, dir);
      else if (mode === 'case-alias') await inspectAliasEdit(page, file, dir);
      else if (mode === 'legacy-v2') {
        const response = await rejection;
        assert.equal(response.status(), 409);
        assert.match(await response.text(), /config_v2_required/);
        await page.waitForSelector('#availability');
        assert.equal(await page.locator('.pipe-row[href]').count(), 0);
        assert.equal(await page.locator('[data-action="sync-inc"]').count(), 0);
        const list = await fetch(url + '/api/tables', { headers: { 'X-LetheWake-Format': '2' } });
        const records = await list.json();
        assert.equal(records[0].targetProviderId, 'example.audit.ledger');
        assert.equal(records[0].planValid, true);
        await page.screenshot({ path: path.join(dir, 'upgrade-required.png') });
      }
      else {
        await page.click('.pipe-row[href]');
        await page.click('#btn-detail-more');
        const edit = page.locator('[data-action="edit"]');
        if (await edit.count()) assert.equal(await edit.isDisabled(), true);
        const sync = page.locator('#btn-detail-inc, #btn-detail-full');
        if (await sync.count()) assert.equal(await sync.isDisabled(), true);
        assert.match(await page.innerText('#detail-header'), /audit\.orders_checked/);
        await page.screenshot({ path: path.join(dir, 'missing.png') });
      }
      assert.deepEqual(failures, []);
      console.log(mode + ' PASS');
      return { mode, status: 'PASS', failures };
    }
    if (ui === 'new' && api === 'new') await inspectControls(page, url, dir);
    await page.click('.pipe-row[href]');
    if (ui === 'new') assert.doesNotMatch(await page.innerText('main'), /web\.(flow|editor)\./);
    await page.click('#btn-detail-more');
    await page.click('[data-action="edit"]');
    if (ui === 'new') assert.doesNotMatch(await page.innerText('#drawer'), /web\.(flow|editor)\./);
    assert.equal(await page.inputValue('#editor-initialSequence'), initial);
    await page.fill('#editor-name', 'orders_renamed');
    await page.click('#btn-ed-save');
    await page.waitForSelector('#drawer', { state: 'hidden' });
    // The frozen JS calls .catch() on the empty detail branch during rename.
    // Reproduce with old+old first, then require identical behavior for old+new.
    // New assets must navigate automatically with either API.
    let legacyRenameNotice = null;
    if (ui === 'old') {
      await page.waitForSelector('#detail-header .empty');
      legacyRenameNotice = await page.innerText('#detail-header .empty');
      await page.click('#pnav-pipelines');
      await page.click('.pipe-row[href]');
    }
    await page.waitForSelector('#detail-header h1:text("orders_renamed")');
    const disk = fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, '');
    const row = JSON.parse(disk).Tables[0];
    assert.equal(row.PipelineId, 'stable-id');
    assert.equal(row.LegacyMappingHash, 'old-proof');
    assert.equal(row.IncrementalStrategy, 'OracleMlog');
    assert.equal(row.DedicatedOracleMlog, true);
    assert.ok(disk.includes(initial));
    assert.equal(requests.includes('/api/plugins'), ui === 'new' && api === 'new');
    assert.equal(requests.some(url => url.startsWith('/api/v2/')), false);
    assert.equal(requests.some(url => url.endsWith('/check') || url.endsWith('/preview')), false);
    assert.equal(requests.includes('/plugins.js'), ui === 'new');
    assert.deepEqual(failures, []);
    await page.screenshot({ path: path.join(dir, 'renamed.png') });
    if (ui === 'new' && api === 'new') await inspectWideUpstreams(page, file);
    console.log(name + ' PASS');
    return { ui, api, status: 'PASS', name: row.Name, id: row.PipelineId, sequence: initial, legacyRenameNotice, failures };
  } catch (e) {
    if (page && !page.isClosed()) await page.screenshot({ path: path.join(dir, 'failure.png') });
    throw e;
  } finally {
    await page?.close();
    if (proc.exitCode === null && proc.signalCode === null) { proc.kill(); await once(proc, 'close'); }
  }
}

async function inspectAliasEdit(page, file, dir) {
  await page.click('.pipe-row[href]');
  await page.click('#btn-detail-more');
  await page.click('[data-action="edit"]');
  assert.equal(await page.inputValue('#editor-sourceName'), 'orders');
  assert.equal(await page.inputValue('#editor-targetName'), 'audit');
  assert.equal(await page.locator('#table-form').getAttribute('data-capability-changed'), 'false');
  assert.equal(await page.locator('#editor-sourceSchema').isVisible(), false);
  assert.equal(await page.locator('#editor-partitionColumn').isVisible(), false);
  assert.match(await page.locator('#editor-sourceName option:checked').innerText(), /订单文件/);
  assert.match(await page.locator('#editor-targetName option:checked').innerText(), /文件账本/);
  await page.fill('#editor-name', 'orders_renamed');
  await page.click('#btn-ed-save');
  await page.waitForURL(/#table\/orders_renamed\/runs$/);
  const pipeline = JSON.parse(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, '')).Pipelines[0];
  assert.equal(pipeline.SourceSchema, 'LEGACY');
  assert.equal(pipeline.PartitionColumn, 'CREATED');
  assert.deepEqual(pipeline.ChecksumColumns, ['status']);
  assert.equal(pipeline.OracleMlogTable, 'MLOG$_OLD');
  assert.equal(pipeline.InitialSequence, '7');
  await page.screenshot({ path: path.join(dir, 'case-alias.png') });
}

// Controlled browser fixtures isolate the confirmation dialogs from real database operations.
// The backend guards are exercised independently by WebCapabilityApiTests and the recovery probe.
async function inspectControls(page, url, dir) {
  await page.fill('#table-search', 'does-not-exist');
  await page.waitForSelector('.pipe-row[href]', { state: 'hidden' });
  await page.fill('#table-search', 'orders');
  await page.selectOption('#source-filter', 'local');
  await page.waitForSelector('.pipe-row[href]');
  const task = { taskId: 'preview-task', action: 'sync-inc', target: 'orders', status: 'Running',
    startedAtUtc: new Date().toISOString() };
  let reviewed = false, cancelCalls = 0;
  await page.route('**/api/tasks', route => route.fulfill({ json: [task] }));
  await page.route('**/api/tasks/preview-task/cancel', route => {
    assert.equal(route.request().method(), 'POST');
    cancelCalls++;
    task.status = 'Cancelled';
    return route.fulfill({ json: { cancelled: true, taskId: task.taskId } });
  });
  await page.route('**/api/tables', async route => {
    const response = await route.fetch();
    const rows = await response.json();
    if (!reviewed) rows[0].pending = [{ kind: 'Script', state: 'Manual', id: 'review-preview', script: 'audit' }];
    await route.fulfill({ json: rows });
  });
  await page.route('**/pending/review-preview/confirm-script', route => {
    const body = route.request().postDataJSON();
    assert.equal(body.confirmedApplied, true);
    assert.match(body.mappingHash, /^[0-9a-f]{64}$/);
    reviewed = true;
    return route.fulfill({ json: { confirmed: true, id: 'review-preview' } });
  });
  await page.reload();
  await page.click('#btn-open-tasks');
  await page.click('[data-cancel-task="preview-task"]');
  await page.waitForSelector('[data-cancel-task]', { state: 'hidden' });
  assert.equal(cancelCalls, 1);
  await page.click('#btn-close-drawer');
  await page.click('.pipe-row[href]');
  await page.click('[data-script-id="review-preview"]');
  assert.equal(reviewed, false);
  await page.click('#m-ok');
  await page.waitForSelector('[data-script-id]', { state: 'hidden' });
  assert.ok(reviewed);
  await page.unrouteAll({ behavior: 'wait' });
  await page.goto(url + '/visuals.html?lang=zh-CN');
  await page.waitForSelector('[data-symbol="wordmark"]');
  const count = await page.locator('[data-symbol]').count();
  await page.fill('#catalog-search', 'wordmark');
  await page.waitForSelector('[data-symbol="wordmark"]');
  assert.ok(count > 10 && (await page.locator('[data-symbol]').count()) < count);
  fs.writeFileSync(path.join(dir, 'controls.json'), JSON.stringify({ cancelCalls, reviewed, count, source: 'local' }));
  await page.goto(url + '/#pipelines');
}

async function inspectWideUpstreams(page, file) {
  await page.click('#pnav-wide');
  await page.click('#btn-add-wide');
  const chip = page.locator('[data-upstream-name="orders_renamed"]');
  assert.equal(await chip.count(), 1);
  assert.match(await chip.innerText(), /audit/);
  await chip.click();
  assert.equal(await page.inputValue('#editor-upstreamTables'), 'orders_renamed');
  assert.equal(await chip.getAttribute('aria-pressed'), 'true');
  await chip.click();
  assert.equal(await page.inputValue('#editor-upstreamTables'), '');
  await chip.click();
  await page.fill('#editor-name', 'wide_orders');
  await page.fill('#editor-querySql', 'SELECT id FROM audit');
  await page.click('#btn-wed-save');
  await page.waitForURL(/#wide\/wide_orders\/sql$/);
  const data = JSON.parse(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, ''));
  assert.deepEqual(data.WideTables[0].UpstreamTables, ['orders_renamed']);
}

async function runSample(page, url, plugins, file, dir) {
  const get = async route => {
    const response = await fetch(url + route);
    assert.equal(response.ok, true);
    return response.json();
  };
  const catalog = await get('/api/plugins');
  assert.equal(catalog.entries.filter(e => e.packageId.startsWith('example.')).length, 3);
  const create = async (role, name, provider, field) => {
    assert.equal(await page.inputValue('#conn-role'), role);
    await page.fill('#conn-name', name);
    await page.selectOption('#conn-provider', provider);
    await page.fill('#conn-instance', name + '-01');
    await page.fill('#conn-options [data-option]', field);
    await page.click('#conn-submit');
    await page.waitForSelector('#conn-next');
  };
  await page.waitForSelector('[data-setup-role="source"]');
  await page.click('[data-setup-role="source"]');
  await create('source', 'orders', 'example.orders.ndjson', './input/orders.ndjson');
  await page.click('#conn-next');
  await create('sink', 'audit', 'example.audit.ledger', './output');
  await page.click('#conn-next');
  await page.waitForSelector('#table-form');
  assert.equal(await page.inputValue('#editor-sourceName'), 'orders');
  assert.equal(await page.inputValue('#editor-targetName'), 'audit');
  await page.fill('#editor-name', 'orders');
  await page.fill('#editor-sourceTable', 'orders');
  await page.fill('#editor-targetTable', 'orders_checked');
  await page.fill('#editor-primaryKeys', 'order_id');
  assert.equal(await page.inputValue('#editor-incrementalStrategy'), 'orderedSequence');
  assert.match(await page.locator('label[for="editor-targetTable"]').innerText(), /目标数据集/);
  assert.equal(await page.locator('#editor-partitionColumn').isVisible(), false);
  assert.equal(await page.locator('.editor-section[data-feature="inspect"]').isVisible(), false);
  assert.equal(await page.locator('.editor-section[data-feature="views"]').isVisible(), false);
  assert.equal(await page.locator('.editor-transform-wrap').getAttribute('open'), null);
  assert.equal(await page.locator('.editor-section').last().getAttribute('open'), null);
  await page.click('.editor-transform-wrap > summary');
  await page.selectOption('#transform-provider', 'example.status.map');
  await page.click('#add-transform');
  await page.fill('#transform-list [data-option]', 'status');
  await page.screenshot({ path: path.join(dir, 'mapping.png') });
  await page.click('#btn-ed-save');
  await page.waitForSelector('#drawer', { state: 'hidden' });
  await page.waitForURL(/#table\/orders\/runs$/);
  await page.waitForSelector('#detail-header h1:text("orders")');
  assert.equal(await page.locator('#btn-detail-full').count(), 1);
  assert.equal(await page.locator('#btn-detail-inc').count(), 0);
  assert.equal(await page.locator('#btn-detail-inspect-heal').count(), 0);
  assert.equal(await page.locator('#btn-detail-inspect').count(), 0);
  const negotiated = { method: 'POST', headers: { 'X-LetheWake-Format': '2' } };
  const premature = await fetch(url + '/api/tables/orders/sync-inc', negotiated);
  const beforeFull = await premature.json();
  assert.equal(beforeFull.succeeded, false);
  assert.match(beforeFull.errorMessage, /initialization_required/);
  assert.equal(fs.existsSync(path.join(dir, 'output/orders_checked/ledger.json')), false);
  await page.click('#dtab-preview');
  await page.waitForSelector('.dt-preview');
  assert.match(await page.innerText('.dt-preview'), /shipped/);
  await page.screenshot({ path: path.join(dir, 'preview.png') });
  await page.click('#dtab-schema');
  await page.waitForSelector('.dt-schema');
  assert.equal(await page.locator('#btn-dl-ddl').count(), 0);
  assert.equal(await page.locator('#btn-detail-inspect-heal').count(), 0);
  await page.click('#btn-detail-more');
  await page.click('[data-action="edit"]');
  await page.click('.editor-transform-wrap > summary');
  assert.equal(await page.inputValue('#transform-list [data-option]'), 'status');
  await page.click('#btn-ed-cancel');
  await page.click('#btn-detail-full');
  await page.click('#m-ok');
  let task;
  for (let i = 0; i < 120; i++) {
    task = (await get('/api/tasks'))[0];
    if (task && task.status !== 'Running') break;
    await new Promise(resolve => setTimeout(resolve, 100));
  }
  assert.equal(task.status, 'Succeeded');
  assert.equal(task.catalogVersion, catalog.catalogVersion);
  assert.equal(task.configVersion, (await get('/api/overview')).configVersion);
  assert.equal(task.summaryKey, 'web.flow.syncSummary');
  assert.deepEqual(task.summaryArgs, ['1', '5']);
  // The primary operation and task result must change without a manual reload.
  await page.waitForSelector('#btn-detail-inc');
  const lang = await page.locator('html').getAttribute('lang');
  const written = locale => locale === 'zh-CN' ? '写入 5 行' : 'Rows written 5';
  await page.locator('#run-feedback').getByText(written(lang)).waitFor();
  await page.click('#btn-lang');
  const translated = written(lang === 'zh-CN' ? 'en-US' : 'zh-CN');
  await page.locator('#run-feedback').getByText(translated).waitFor();
  await page.click('#btn-open-tasks');
  await page.locator('#ops-tasks').getByText(translated).waitFor();
  await page.click('#btn-close-drawer');
  await page.click('#btn-lang');
  await page.locator('#run-feedback').getByText(written(lang)).waitFor();
  assert.equal((await get('/api/tasks')).length, 1);
  await page.reload();
  await page.waitForSelector('#btn-detail-inc');
  assert.equal(await page.locator('#btn-detail-full').count(), 0);
  const ledger = () => JSON.parse(fs.readFileSync(path.join(dir, 'output/orders_checked/ledger.json')));
  assert.equal(Object.keys(ledger().Rows).length, 5);
  fs.appendFileSync(path.join(dir, 'input/orders.ndjson'), fs.readFileSync(path.join(dir, 'input/append.ndjson')));
  const cli = path.join(root, 'src/LetheWake.Host.Cli/bin/Release/net11.0/lethewake.dll');
  const command = (...args) => execFileSync('dotnet', [cli, ...args, '--config', file, '--plugins', plugins],
    { cwd: dir, windowsHide: true, encoding: 'utf8' });
  command('sync-inc', '--table', 'orders');
  assert.deepEqual(Object.values(ledger().Rows).map(row => row.status),
    ['new', 'paid', 'shipped', 'paid', 'new', 'paid', 'shipped']);
  assert.deepEqual(JSON.parse(command('pending', '--all-mappings', '--json')), []);
  const legacy = await fetch(url + '/api/tables/orders/sync-inc', { method: 'POST' });
  assert.equal(legacy.status, 409);
  assert.match(await legacy.text(), /config_v2_required/);
  const idle = await fetch(url + '/api/tables/orders/sync-inc', negotiated);
  const report = await idle.json();
  assert.equal(report.succeeded, true);
  assert.equal(report.rowsLoaded, 0);
  assert.equal(Object.keys(ledger().Batches).length, 2);
  await page.click('#btn-lang');
  await page.click('#btn-theme');
  await page.setViewportSize({ width: 385, height: 820 });
  await page.click('#btn-open-config');
  await page.locator('#ops-config details.ops-section > summary').filter({ hasText: 'Installed providers' }).click();
  await page.waitForSelector('.plugin-row');
  await page.screenshot({ path: path.join(dir, 'config-narrow.png') });
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth), true);
  assert.equal(await page.locator('#drawer-body').evaluate(node => node.scrollWidth <= node.clientWidth + 1), true);
  // Change the selection in our disposable copy only, never the SDK user's catalog.
  fs.writeFileSync(path.join(plugins, 'enabled.json'), JSON.stringify({ packages: [] }));
  assert.equal((await get('/api/overview')).pluginRestartRequired, true);
  const blocked = await fetch(url + '/api/tables/orders/sync-inc', negotiated);
  assert.equal(blocked.status, 409);
  assert.match(await blocked.text(), /plugin_restart_required/);
  assert.equal(Object.keys(ledger().Batches).length, 2);
}

(async () => {
  console.log(work);
  const browser = await chromium.launch({ headless: true });
  try {
    const checks = [];
    for (const [ui, api] of [['old', 'old'], ['old', 'new'], ['new', 'old'], ['new', 'new']])
      checks.push(await run(browser, ui, api));
    assert.equal(checks[0].legacyRenameNotice, checks[1].legacyRenameNotice);
    if (sample) {
      checks.push(await run(browser, 'new', 'new', 'plugins'));
      checks.push(await run(browser, 'new', 'new', 'case-alias'));
      checks.push(await run(browser, 'old', 'new', 'legacy-v2'));
      checks.push(await run(browser, 'new', 'new', 'missing'));
    }
    const data = JSON.stringify({ work, checks }, null, 2);
    fs.writeFileSync(path.join(work, 'result.json'), data);
    fs.writeFileSync(path.join(output, 'web-latest.json'), data);
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
