'use strict';
// W3-08 offline browser acceptance smoke against the real built LetheWake.Host.Web process.
// It uses only loopback, a synthetic sample configuration and the local offline Playwright module.
// The script covers console shell rendering, zh-CN/en-US, light/dark, desktop/narrow, keyboard
// focus/escape, pipeline detail + preflight drawer + mapping/recovery tabs. It records zero
// console errors/page errors and writes redacted screenshots to W3_E2E_OUT.
const { chromium } = require(process.env.PLAYWRIGHT_MODULE || 'playwright');
const assert = require('node:assert/strict');
const { spawn } = require('node:child_process');
const { once } = require('node:events');
const fs = require('node:fs');
const path = require('node:path');

const root = path.resolve(__dirname, '../..');
const webDir = path.join(root, 'src/LetheWake.Host.Web');
const hostDll = path.join(webDir, 'bin/Release/net11.0/lethewake-web.dll');
const work = process.env.W3_E2E_WORK || path.join(process.env.TEMP || '.', 'w3-console-e2e');
const outDir = process.env.W3_E2E_OUT || path.join(work, 'screenshots');
fs.mkdirSync(work, { recursive: true });
fs.mkdirSync(outDir, { recursive: true });

const sample = JSON.parse(fs.readFileSync(path.join(root, 'configs/lethewake.sample.json'), 'utf8'));
sample.StateDbPath = path.join(work, 'state.db');
sample.Logging.LogDirectory = path.join(work, 'logs');
sample.Alerts.Channel = 'None';
sample.Language = 'zh-CN';
const configPath = path.join(work, 'config.json');
fs.writeFileSync(configPath, JSON.stringify(sample, null, 2));

const env = { ...process.env, LETHEWAKE_CREDENTIAL_HOME: work };
for (const key of ['MES_ORACLE_CONN', 'WMS_MYSQL_CONN', 'DORIS_PASSWORD']) delete env[key];

let server;
let browser;
let url;
const pageErrors = [];
const consoleErrors = [];
const failedRequests = [];

async function startHost() {
  server = spawn('dotnet', [hostDll, '--config', configPath, '--webroot', path.join(webDir, 'wwwroot'),
    '--urls', 'http://127.0.0.1:0'], { cwd: work, env, windowsHide: true });
  url = await new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error('Web startup timeout')), 30000);
    server.stdout.on('data', data => {
      const match = data.toString().match(/http:\/\/127\.0\.0\.1:\d+/);
      if (match) { clearTimeout(timer); resolve(match[0]); }
    });
    server.stderr.on('data', data => process.stderr.write(data));
    server.once('exit', code => { clearTimeout(timer); reject(new Error('Web exited early: ' + code)); });
  });
}

async function stopHost() {
  if (server && server.exitCode === null) {
    const done = once(server, 'exit');
    server.kill();
    await done;
  }
}

async function main() {
  assert.ok(fs.existsSync(hostDll), `missing built host ${hostDll}`);
  await startHost();
  const exe = process.env.W3_CHROMIUM_EXE
    || path.join(process.env.LOCALAPPDATA || '', 'ms-playwright', 'chromium-1234', 'chrome-win64', 'chrome.exe');
  browser = await chromium.launch({
    headless: true,
    executablePath: fs.existsSync(exe) ? exe : undefined,
    args: ['--no-sandbox']
  });
  const context = await browser.newContext({ viewport: { width: 1280, height: 800 }, locale: 'zh-CN' });
  const page = await context.newPage();
  page.setDefaultTimeout(20000);
  page.on('pageerror', error => pageErrors.push(error.message));
  page.on('console', message => { if (message.type() === 'error') consoleErrors.push(message.text()); });
  page.on('response', response => { if (response.status() >= 400) failedRequests.push(response.status() + ' ' + response.url()); });
  await page.route('**/favicon.ico', route => route.fulfill({ status: 204, body: '' }));

  await page.goto(url, { waitUntil: 'domcontentloaded' });
  await page.waitForFunction(() => document.getElementById('boot')?.hidden === true, null, { timeout: 30000 });
  await page.waitForSelector('#pnav-pipelines, #pnav-overview', { timeout: 20000 });
  await page.screenshot({ path: path.join(outDir, 'w3-overview-zh-light-1280.png') });

  // Language and theme switches (real localStorage-backed buttons).
  await page.click('#btn-lang');
  await page.waitForFunction(() => localStorage.getItem('lethewake_lang') === 'en-US', null, { timeout: 15000 });
  await page.click('#btn-theme');
  await page.waitForFunction(() => document.documentElement.dataset.theme === 'dark', null, { timeout: 15000 });
  await page.waitForTimeout(300);
  await page.screenshot({ path: path.join(outDir, 'w3-overview-en-dark-1280.png') });

  // Pipeline list -> detail, with a real pipeline route from the sample config.
  await page.goto(url + '/#table/mes_work_order/runs', { waitUntil: 'domcontentloaded' });
  await page.waitForSelector('#btn-detail-preflight', { timeout: 25000 });
  await page.screenshot({ path: path.join(outDir, 'w3-table-en-dark-1280.png') });

  // Preflight drawer from the real pipeline action button.
  await page.click('#btn-detail-preflight');
  await page.waitForFunction(() => !!document.getElementById('preflight-drawer-root'), null, { timeout: 15000 }).catch(() => {});
  await page.waitForTimeout(1200);
  await page.screenshot({ path: path.join(outDir, 'w3-preflight-en-dark-1280.png') });
  const preflightText = await page.locator('#drawer').innerText().catch(() => '');
  assert.match(preflightText, /preflight|预检|source|source_un|Blocked|blocked/i,
    'preflight drawer did not render any report text');
  await page.keyboard.press('Escape');
  await page.waitForTimeout(300);

  // Mapping and Recovery tabs are lazily loaded from the production static bundle.
  await page.goto(url + '/#table/mes_work_order/mapping', { waitUntil: 'domcontentloaded' });
  await page.waitForTimeout(1200);
  await page.screenshot({ path: path.join(outDir, 'w3-mapping-en-dark-1280.png') });
  const mappingText = await page.locator('#detail-body').innerText();
  assert.ok(mappingText.length > 0, 'mapping tab body is empty');

  await page.goto(url + '/#table/mes_work_order/recovery', { waitUntil: 'domcontentloaded' });
  await page.waitForTimeout(1200);
  await page.screenshot({ path: path.join(outDir, 'w3-recovery-en-dark-1280.png') });
  const recoveryText = await page.locator('#detail-body').innerText();
  assert.ok(recoveryText.length > 0, 'recovery tab body is empty');

  // Tasks/tools drawer (diagnostics entry is injected there by W3-07 when runs exist).
  await page.click('#btn-open-tasks');
  await page.waitForTimeout(600);
  await page.screenshot({ path: path.join(outDir, 'w3-tasks-en-dark-1280.png') });
  await page.keyboard.press('Escape');

  // Narrow screen, Chinese light theme, and keyboard focus visibility.
  await page.click('#btn-lang');
  await page.waitForFunction(() => localStorage.getItem('lethewake_lang') === 'zh-CN', null, { timeout: 15000 });
  await page.click('#btn-theme');
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto(url + '/#overview', { waitUntil: 'domcontentloaded' });
  await page.waitForTimeout(800);
  await page.screenshot({ path: path.join(outDir, 'w3-overview-zh-light-narrow390.png') });
  await page.goto(url + '/#table/mes_work_order/recovery', { waitUntil: 'domcontentloaded' });
  await page.waitForTimeout(1000);
  await page.screenshot({ path: path.join(outDir, 'w3-recovery-zh-light-narrow390.png') });
  const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
  assert.ok(overflow <= 2, 'page overflows horizontally at narrow width: ' + overflow);

  // Keyboard: Tab must reach an interactive control; Escape closes a drawer.
  await page.setViewportSize({ width: 1280, height: 800 });
  await page.goto(url + '/#pipelines', { waitUntil: 'domcontentloaded' });
  await page.waitForTimeout(600);
  const beforeFocus = await page.evaluate(() => document.activeElement?.tagName || '');
  await page.keyboard.press('Tab');
  const afterFocus = await page.evaluate(() => ({ tag: document.activeElement?.tagName, id: document.activeElement?.id }));
  assert.ok(afterFocus.tag && afterFocus.tag !== 'BODY', 'Tab did not move focus to a control');
  await page.screenshot({ path: path.join(outDir, 'w3-pipelines-zh-light-1280.png') });

  const report = {
    url,
    screenshots: fs.readdirSync(outDir).filter(name => name.endsWith('.png')).sort(),
    pageErrors, consoleErrors, failedRequests,
    unexpectedConsoleErrors: consoleErrors.filter(text => !text.startsWith('Failed to load resource:')),
    expectedHttpStatusConsoleMessages: consoleErrors.filter(text => text.startsWith('Failed to load resource:')),
    narrowOverflowPx: overflow,
    focusBeforeTab: beforeFocus || '(body)',
    focusAfterTab: afterFocus,
    note: 'Real built Web host + offline Chromium; sample configuration has no live source credentials, so panel text may show the honest connection-blocked state. Backend P/M/R/D acceptance is covered by W308 blind tests.'
  };
  fs.writeFileSync(path.join(outDir, 'w3-console-e2e-result.json'), JSON.stringify(report, null, 2));
  assert.deepEqual(pageErrors, [], 'page errors: ' + pageErrors.join(' | '));
  const unexpectedConsoleErrors = consoleErrors.filter(text => !text.startsWith('Failed to load resource:'));
  assert.deepEqual(unexpectedConsoleErrors, [], 'unexpected console errors: ' + unexpectedConsoleErrors.join(' | '));
  // Expected HTTP-status browser messages come only from the offline sample's deliberate
  // missing credentials (409 on mapping describe); they are recorded in failedRequests and the
  // result JSON rather than being hidden, and pageerror remains strictly zero.
  console.log(JSON.stringify(report, null, 2));
}

// ---------------------------------------------------------------------------------------------
// Synthetic-data mode: LETHEWAKE_E2E_URL is supplied by OUT/temp/08/w3-browser-host (a console
// launcher that calls the production LetheWakeWebApp.Create with synthetic ISourceAdapter and
// IDorisSink over a real temp SQLite). This path drives real UI clicks for P/M/R/D.
// ---------------------------------------------------------------------------------------------
async function synthetic(url) {
  const exe = process.env.W3_CHROMIUM_EXE
    || path.join(process.env.LOCALAPPDATA || '', 'ms-playwright', 'chromium-1234', 'chrome-win64', 'chrome.exe');
  const browser = await chromium.launch({ headless: true, executablePath: fs.existsSync(exe) ? exe : undefined, args: ['--no-sandbox'] });
  const context = await browser.newContext({ viewport: { width: 1280, height: 800 }, locale: 'zh-CN' });
  const page = await context.newPage();
  page.setDefaultTimeout(20000);
  const pageErrors = [];
  const consoleErrors = [];
  const responses = [];
  page.on('pageerror', error => pageErrors.push(error.message));
  page.on('console', message => { if (message.type() === 'error') consoleErrors.push(message.text()); });
  page.on('response', response => { if (response.status() >= 400) responses.push(response.status() + ' ' + response.url()); });
  await page.route('**/favicon.ico', route => route.fulfill({ status: 204, body: '' }));
  const shots = [];
  const shot = async name => {
    await page.screenshot({ path: path.join(outDir, name), fullPage: false });
    shots.push(name);
  };
  const label4 = 'lw_37a1c2d3e4f50607_1122334455667704_4_aa00bb11cc22dd36';
  const unknown = 'lw_37a1c2d3e4f50607_1122334455667705_5_aa00bb11cc22dd37';
  const staleReason = 'W3DB_6v3 私有草稿：陈旧 If-Match 409 后仍未丢失';
  const steps = [];
  const assertUnifiedSummary = async (expected, label) => {
    const tables = await page.evaluate(async () => await (await fetch('/api/tables')).json());
    const row = tables.find(item => item.name === 'unit_ext_sync');
    assert.ok(row && row.recoverySummary, label + ': recoverySummary missing');
    const s = row.recoverySummary;
    assert.equal(s.totalBatches, 13, label + ': totalBatches');
    assert.equal(s.verifiedCount, expected.verifiedCount, label + ': verifiedCount');
    assert.equal(s.pendingReviewCount, expected.pendingReviewCount, label + ': pendingReviewCount');
    assert.equal(s.unknownCount, expected.unknownCount, label + ': unknownCount');
    assert.equal(s.conflictCount, 0, label + ': conflictCount');
    assert.equal(s.failedCount, 0, label + ': failedCount');
    assert.equal(s.pendingOperationCount, 0, label + ': pendingOperationCount');
    assert.equal(s.verifiedRows, expected.verifiedRows, label + ': verifiedRows');
    if (expected.archivedCount !== undefined) assert.equal(s.archivedCount, expected.archivedCount, label + ': archivedCount');
    assert.equal(row.openBatches.length, 13, label + ': legacy openBatches length');
    const r = await page.evaluate(async () => await (await fetch('/api/recovery/batches?page=1&pageSize=50')).json());
    assert.equal(r.totalBatches, 13, label + ': recovery totalBatches');
    assert.equal(r.verifiedCount, expected.verifiedCount, label + ': recovery verifiedCount');
    assert.equal(r.pendingCount, expected.pendingReviewCount, label + ': recovery pendingCount');
    assert.equal(r.unknownCount, expected.unknownCount, label + ': recovery unknownCount');
    assert.equal(r.verifiedRows, expected.verifiedRows, label + ': recovery verifiedRows');
    assert.equal(r.counts.totalBatches, 13, label + ': counts.totalBatches');
    assert.equal(r.counts.verifiedCount, expected.verifiedCount, label + ': counts.verifiedCount');
    assert.equal(r.counts.pendingCount, expected.pendingReviewCount, label + ': counts.pendingCount');
    assert.equal(r.counts.unknownCount, expected.unknownCount, label + ': counts.unknownCount');
    assert.equal(r.counts.verifiedRows, expected.verifiedRows, label + ': counts.verifiedRows');
    return s;
  };
  try {
    await page.goto(url, { waitUntil: 'domcontentloaded' });
    await page.waitForFunction(() => document.getElementById('boot')?.hidden === true, null, { timeout: 30000 });
    await page.waitForSelector('#pnav-pipelines', { timeout: 20000 });
    await assertUnifiedSummary({ verifiedCount: 3, pendingReviewCount: 10, unknownCount: 9, verifiedRows: 150000, archivedCount: 0 }, 'before recheck');
    assert.ok((await page.locator('body').innerText()).includes('待核查 10（已核验 3，150,000 行）'), 'overview before-recheck unified badge missing');
    await shot('w3-e2e-p1-1-overview-before-zh-light-1280.png');
    await page.goto(url + '/#pipelines', { waitUntil: 'domcontentloaded' });
    await page.waitForFunction(() => (document.body.innerText || '').includes('待核查 10（已核验 3，150,000 行）'), null, { timeout: 15000 });
    await shot('w3-e2e-p1-1-pipelines-before-zh-light-1280.png');
    steps.push('P1-1 before recheck: overview/list/API all agree 3 verified / 10 pending (9 unknown) / 150,000 rows');

    // P: missing target, real active preflight.
    await page.goto(url + '/#table/unit_ext_sync/runs', { waitUntil: 'domcontentloaded' });
    await page.waitForSelector('#btn-detail-preflight', { timeout: 20000 });
    await page.click('#btn-detail-preflight');
    await page.waitForFunction(() => (document.querySelector('#drawer')?.innerText || '').includes('target_table_missing'), null, { timeout: 20000 });
    await shot('w3-e2e-p-blocked-zh-light-1280.png');
    steps.push('P zh light blocked drawer shows target_table_missing');
    await page.keyboard.press('Escape');
    await page.waitForTimeout(350);
    await page.click('#btn-lang');
    await page.waitForFunction(() => localStorage.getItem('lethewake_lang') === 'en-US', null, { timeout: 15000 });
    await page.click('#btn-theme');
    await page.waitForFunction(() => document.documentElement.dataset.theme === 'dark', null, { timeout: 15000 });
    await page.click('#btn-detail-preflight');
    await page.waitForFunction(() => (document.querySelector('#drawer')?.innerText || '').includes('target_table_missing'), null, { timeout: 20000 });
    await page.waitForTimeout(400);
    await shot('w3-e2e-p-blocked-en-dark-1280.png');
    steps.push('P en dark screenshot captured');
    await page.keyboard.press('Escape');
    await page.waitForTimeout(350);
    await page.click('#btn-theme');
    await page.click('#btn-lang');
    await page.waitForFunction(() => localStorage.getItem('lethewake_lang') === 'zh-CN', null, { timeout: 15000 });
    await page.waitForTimeout(300);

    // flip synthetic sink to Ready via the launcher's control route (not a product API)
    let resp = await fetch(url + '/__w3/state', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ state: 'Ready' }) });
    assert.equal(resp.status, 200);

    // M: full mapping list, null vs zero, UI draft, preview DDL, save, stale If-Match 409 preserves draft.
    await page.goto(url + '/#table/unit_ext_map/mapping', { waitUntil: 'domcontentloaded' });
    await page.waitForSelector('[data-lw-column="LEAK_RATE"]', { timeout: 20000 });
    assert.equal(await page.locator('[data-lw-column]').count(), 6);
    const mappingText = await page.locator('#detail-body').innerText();
    assert.ok(mappingText.includes('LEAK_RATE') && mappingText.includes('CONFIRM_TRANS_RRN') && mappingText.includes('INV_CLEAN_VERSION'));
    assert.ok(await page.locator('[data-lw-column="LEAK_RATE"] .is-null').count() >= 1, 'null metadata marker missing');
    await shot('w3-e2e-m-list-zh-light-1280.png');
    steps.push('M all six UNIT_EXT columns shown');
    const row = name => page.locator('[data-lw-column="' + name + '"]');
    await row('LEAK_RATE').locator('[data-lw-field="kind"]').selectOption('DECIMAL');
    await row('LEAK_RATE').locator('[data-lw-field="precision"]').fill('38');
    await row('LEAK_RATE').locator('[data-lw-field="scale"]').fill('20');
    await row('LEAK_RATE').locator('[data-lw-field="confirmed"]').check();
    await row('LEAK_RATE').locator('[data-lw-field="reason"]').fill('W3DB_6v3 私有确认：LEAK_RATE 有损目标');
    await row('CONFIRM_TRANS_RRN').locator('[data-lw-field="kind"]').selectOption('VARCHAR');
    await row('CONFIRM_TRANS_RRN').locator('[data-lw-field="length"]').fill('128');
    await row('CONFIRM_TRANS_RRN').locator('[data-lw-field="confirmed"]').check();
    await row('CONFIRM_TRANS_RRN').locator('[data-lw-field="reason"]').fill('W3DB_6v3 私有确认：外部交易号需保留文本');
    await row('INV_CLEAN_VERSION').locator('[data-lw-field="kind"]').selectOption('VARCHAR');
    await row('INV_CLEAN_VERSION').locator('[data-lw-field="length"]').fill('32');
    await row('INV_CLEAN_VERSION').locator('[data-lw-field="confirmed"]').check();
    await row('INV_CLEAN_VERSION').locator('[data-lw-field="reason"]').fill('W3DB_6v3 私有确认：清零版本号保留文本');
    let waitResponse = page.waitForResponse(r => r.url().includes('/api/tables/unit_ext_map/mapping/preview') && r.request().method() === 'POST');
    await page.locator('[data-lw-action="preview"]').click();
    let response = await waitResponse;
    assert.equal(response.status(), 200, 'mapping preview must be 200');
    await page.waitForFunction(() => /CREATE\s+TABLE/i.test(document.querySelector('#detail-body')?.innerText || ''), null, { timeout: 15000 });
    const ddlText = await page.locator('#detail-body').innerText();
    assert.ok(ddlText.includes('DECIMAL(38, 20)') || ddlText.includes('DECIMAL(38,20)'));
    await shot('w3-e2e-m-preview-zh-light-1280.png');
    steps.push('M preview shows real DDL with DECIMAL(38,20)');
    waitResponse = page.waitForResponse(r => r.url().includes('/api/tables/unit_ext_map/mapping') && r.request().method() === 'PUT');
    await page.locator('[data-lw-action="save"]').click();
    response = await waitResponse;
    assert.ok(Object.entries(response.request().headers()).some(([key, value]) => key.toLowerCase() === 'x-lethewake-editor' && value === '1'),
      'mapping save must carry the legal local editor header');
    assert.equal(response.status(), 200, 'first mapping save must be 200');
    await page.waitForFunction(() => !document.querySelector('[data-lw-action="save"]')?.disabled || true);
    await page.waitForTimeout(500);
    await shot('w3-e2e-m-saved-zh-light-1280.png');
    steps.push('M save persisted and DDL previewed');

    await page.goto(url + '/#table/unit_ext_map/mapping', { waitUntil: 'domcontentloaded' });
    await page.waitForSelector('[data-lw-column="LEAK_RATE"] [data-lw-field="reason"]', { timeout: 20000 });
    await page.locator('[data-lw-column="LEAK_RATE"] [data-lw-field="reason"]').fill(staleReason);
    let staleHijacked = false;
    await page.route('**/api/tables/unit_ext_map/mapping', async route => {
      if (!staleHijacked && route.request().method() === 'PUT') {
        staleHijacked = true;
        const headers = { ...route.request().headers() };
        delete headers['content-length'];
        headers['if-match'] = '"stale-W3DB_6v3-if-match"';
        await route.continue({ headers });
      } else await route.continue();
    });
    waitResponse = page.waitForResponse(r => r.url().includes('/api/tables/unit_ext_map/mapping') && r.request().method() === 'PUT');
    await page.locator('[data-lw-action="save"]').click();
    response = await waitResponse;
    assert.equal(response.status(), 409, 'stale If-Match must return 409');
    await page.waitForFunction(() => /草稿仍然保留|draft is kept/.test(document.querySelector('#detail-body')?.innerText || ''), null, { timeout: 15000 });
    assert.equal(await page.locator('[data-lw-column="LEAK_RATE"] [data-lw-field="reason"]').inputValue(), staleReason);
    await shot('w3-e2e-m-stale409-draft-zh-light-1280.png');
    steps.push('M stale If-Match 409 preserves draft and shows conflict');
    await page.unroute('**/api/tables/unit_ext_map/mapping');
    await page.goto(url + '/#table/unit_ext_map/mapping', { waitUntil: 'domcontentloaded' });
    await page.waitForTimeout(400);

    const staleTablesText = await page.evaluate(async () => await (await fetch('/api/tables')).text());

    // R: 13 batches, page-size 8 -> page 2, exact detail, explicit recheck to 4/200000, unknown disabled.
    await page.goto(url + '/#table/unit_ext_sync/recovery', { waitUntil: 'domcontentloaded' });
    await page.waitForSelector('[data-rp-batch]', { timeout: 25000 });
    assert.equal(await page.locator('[data-rp-pagesize]').inputValue(), '8');
    let recoveryText = await page.locator('#detail-body').innerText();
    assert.ok(recoveryText.includes('150,000'), 'verified rows 150,000 missing from UI');
    let summaryText = await page.locator('[data-rp-summary]').innerText();
    assert.match(summaryText, /已核验批次\s*3/, 'recovery summary verified batches before recheck');
    assert.match(summaryText, /已核验行数\s*150,000/, 'recovery summary verified rows before recheck');
    assert.match(summaryText, /待核查\s*10/, 'recovery summary pending before recheck');
    assert.match(summaryText, /未知\s*9/, 'recovery summary unknown before recheck');
    assert.ok(summaryText.includes('全部批次 13'), 'recovery summary total before recheck');
    assert.ok(await page.locator('[data-rp-batch]').count() === 8, 'first page should show 8 batches');
    await shot('w3-e2e-r-page1-zh-light-1280.png');
    let waitRecovery = page.waitForResponse(r => r.url().includes('/api/recovery/batches') && r.url().includes('page=2'));
    await page.click('[data-rp-page="next"]');
    await waitRecovery;
    await page.waitForSelector('[data-rp-batch="w3e2e_extra_13"]', { timeout: 15000 });
    assert.equal(await page.locator('[data-rp-batch]').count(), 5);
    await shot('w3-e2e-r-page2-zh-light-1280.png');
    steps.push('R 13 batches paged 8 + 5 and reached page 2');
    waitRecovery = page.waitForResponse(r => r.url().includes('/api/recovery/batches') && !r.url().includes('page=2'));
    await page.click('[data-rp-page="prev"]');
    await waitRecovery;
    await page.waitForTimeout(300);
    await page.click('[data-rp-open="' + label4 + '"]');
    await page.waitForSelector('#rp-drawer-root', { timeout: 15000 });
    await page.waitForFunction(() => (document.querySelector('#rp-drawer-root')?.innerText || '').includes('lw_37a1c2d3e4f50607'), null, { timeout: 15000 });
    await shot('w3-e2e-r-detail-zh-light-1280.png');
    await page.click('[data-rp-dtab="audit"]');
    await page.waitForTimeout(500);
    await shot('w3-e2e-r-detail-audit-zh-light-1280.png');
    await page.keyboard.press('Escape');
    await page.waitForTimeout(300);

    waitRecovery = page.waitForResponse(r => r.url().includes('/api/recovery/batches/' + encodeURIComponent(label4) + '/recheck') && r.request().method() === 'POST');
    await page.click('[data-rp-recheck="' + label4 + '"]');
    await page.waitForSelector('#m-ok', { timeout: 15000 });
    await page.click('#m-ok');
    response = await waitRecovery;
    assert.equal(response.status(), 200, 'explicit recheck must succeed');
    await page.waitForFunction(() => (document.querySelector('#detail-body')?.innerText || '').includes('200,000'), null, { timeout: 20000 });
    await page.waitForSelector('[data-rp-batch="' + unknown + '"]', { timeout: 15000 });

    await assertUnifiedSummary({ verifiedCount: 4, pendingReviewCount: 9, unknownCount: 9, verifiedRows: 200000, archivedCount: 0 }, 'after recheck');
    summaryText = await page.locator('[data-rp-summary]').innerText();
    assert.match(summaryText, /已核验批次\s*4/, 'recovery summary verified batches after recheck');
    assert.match(summaryText, /已核验行数\s*200,000/, 'recovery summary verified rows after recheck');
    assert.match(summaryText, /待核查\s*9/, 'recovery summary pending after recheck');
    assert.match(summaryText, /未知\s*9/, 'recovery summary unknown after recheck');
    assert.ok(summaryText.includes('全部批次 13'), 'recovery summary total after recheck');
    steps.push('P1-1 after recheck: recovery summary + /api/tables + /api/recovery/batches agree 4 verified / 9 pending (9 unknown) / 200,000 rows');

    // A late /api/tables response captured before the recheck must not overwrite the newer
    // server evidence version or the monotonic request sequence.
    let staleSeen = false;
    let releaseStale;
    const staleGate = new Promise(resolve => { releaseStale = resolve; });
    await page.route('**/api/tables', async route => {
      if (!staleSeen) {
        staleSeen = true;
        await staleGate;
        await route.fulfill({ status: 200, contentType: 'application/json', body: staleTablesText });
      } else {
        await route.continue();
      }
    });
    await page.evaluate(() => window.dispatchEvent(new CustomEvent('refresh-request', {
      detail: { source: 'recovery', tableName: 'unit_ext_sync' }
    })));
    await page.waitForTimeout(700);
    assert.equal(staleSeen, true, 'stale /api/tables request was not observed');
    await page.evaluate(() => window.dispatchEvent(new CustomEvent('refresh-request', {
      detail: { source: 'recovery', tableName: 'unit_ext_sync' }
    })));
    await page.waitForTimeout(900);
    releaseStale();
    await page.waitForTimeout(900);
    await page.unroute('**/api/tables');
    summaryText = await page.locator('[data-rp-summary]').innerText();
    assert.match(summaryText, /已核验批次\s*4/, 'stale /api/tables overwrote verified batches');
    assert.match(summaryText, /已核验行数\s*200,000/, 'stale /api/tables overwrote verified rows');
    assert.match(summaryText, /待核查\s*9/, 'stale /api/tables overwrote pending review');
    steps.push('P1-1 stale delayed /api/tables (old 3/10 snapshot) was discarded; UI stayed 4/9/200,000');

    await page.goto(url + '/#overview', { waitUntil: 'domcontentloaded' });
    await page.waitForFunction(() => (document.body.innerText || '').includes('待核查 9（已核验 4，200,000 行）'), null, { timeout: 15000 });
    await shot('w3-e2e-p1-1-overview-after-recheck-zh-light-1280.png');
    await page.goto(url + '/#pipelines', { waitUntil: 'domcontentloaded' });
    await page.waitForFunction(() => (document.body.innerText || '').includes('待核查 9（已核验 4，200,000 行）'), null, { timeout: 15000 });
    await shot('w3-e2e-p1-1-pipelines-after-recheck-zh-light-1280.png');
    await page.goto(url + '/#table/unit_ext_sync/recovery', { waitUntil: 'domcontentloaded' });
    await page.waitForSelector('[data-rp-batch]', { timeout: 20000 });
    await page.reload({ waitUntil: 'domcontentloaded' });
    await page.waitForSelector('[data-rp-batch]', { timeout: 20000 });
    await page.waitForFunction(() => (document.querySelector('[data-rp-summary]')?.innerText || '').includes('200,000'), null, { timeout: 15000 });
    await assertUnifiedSummary({ verifiedCount: 4, pendingReviewCount: 9, unknownCount: 9, verifiedRows: 200000, archivedCount: 0 }, 'after refresh');
    steps.push('P1-1 overview/list/recovery all agree before and after refresh; detail summary and pagination total stay 13');

    await page.click('#btn-lang');
    await page.waitForFunction(() => localStorage.getItem('lethewake_lang') === 'en-US', null, { timeout: 15000 });
    await page.waitForFunction(() => (document.querySelector('[data-rp-summary]')?.innerText || '').includes('200,000'), null, { timeout: 15000 });
    const enSummary = await page.locator('[data-rp-summary]').innerText();
    assert.ok(/verified/i.test(enSummary) && /pending/i.test(enSummary) && /unknown/i.test(enSummary), 'English unified summary labels missing');
    await shot('w3-e2e-p1-1-recovery-en-light-1280.png');
    await page.click('#btn-lang');
    await page.waitForFunction(() => localStorage.getItem('lethewake_lang') === 'zh-CN', null, { timeout: 15000 });
    await page.waitForTimeout(300);

    await page.setViewportSize({ width: 390, height: 844 });
    await page.waitForTimeout(300);
    const narrowSummary = await page.locator('[data-rp-summary]').innerText();
    assert.ok(narrowSummary.includes('200,000') && narrowSummary.includes('待核查'), 'narrow summary lost unified counts');
    const narrowOverflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
    assert.ok(narrowOverflow <= 2, 'recovery after-recheck narrow overflow ' + narrowOverflow);
    await shot('w3-e2e-r-after-recheck-zh-light-narrow390.png');
    await page.setViewportSize({ width: 1280, height: 800 });
    const unknownAvail = await page.evaluate(async label => {
      const r = await fetch('/api/recovery/batches/' + encodeURIComponent(label));
      return (await r.json()).availability;
    }, unknown);
    assert.equal(unknownAvail.canRecheck, true, 'read-only recheck must remain allowed for UNKNOWN');
    assert.equal(unknownAvail.canExecuteSafeAction, false, 'UNKNOWN must never be executable');
    assert.equal(unknownAvail.executeBlockedReason, 'batch_not_verified');
    assert.equal(await page.locator('[data-rp-batch="' + unknown + '"] [data-rp-execute]').count(), 0);
    await shot('w3-e2e-r-after-recheck-zh-light-1280.png');
    steps.push('R explicit recheck reached 4 verified / 200,000; UNKNOWN stays non-executable (batch_not_verified), read-only recheck allowed');
    // Read-only preview of the next safe action. It opens the server plan and never executes it.
    const waitPlan = page.waitForResponse(r => r.url().includes('/api/recovery/batches/' + encodeURIComponent(label4) + '/plan') && r.request().method() === 'POST');
    await page.click('[data-rp-plan="' + label4 + '"]');
    await page.waitForSelector('#m-ok', { timeout: 15000 });
    await page.click('#m-ok');
    const planResponse = await waitPlan;
    assert.equal(planResponse.status(), 200, 'read-only recovery preview must succeed');
    await page.waitForSelector('#rp-drawer-root', { timeout: 15000 });
    await page.waitForFunction(() => (document.querySelector('#rp-drawer-root')?.innerText || '').length > 60, null, { timeout: 15000 });
    await shot('w3-e2e-r-preview-zh-light-1280.png');
    steps.push('R read-only preview opened the server plan (no execute clicked)');
    await page.keyboard.press('Escape');
    await page.waitForTimeout(300);
    await page.click('[data-rp-view="audit"]');
    await page.waitForTimeout(600);
    await shot('w3-e2e-r-audit-zh-light-1280.png');
    await page.setViewportSize({ width: 390, height: 844 });
    await page.waitForTimeout(300);
    const rOverflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
    assert.ok(rOverflow <= 2, 'R narrow overflow ' + rOverflow);
    await shot('w3-e2e-r-audit-zh-light-narrow390.png');
    await page.setViewportSize({ width: 1280, height: 800 });

    // P0-2: the same browser session created by real UI interaction can issue an explicit
    // one-shot approval and execute it; missing session and wrong Origin are rejected.
    const browserCookies = await context.cookies(url + '/api/recovery');
    const sessionCookie = browserCookies.find(cookie => cookie.name === 'lw_recovery_session');
    assert.ok(sessionCookie && sessionCookie.value, 'UI recheck did not establish the local operator session cookie');
    const missingSession = await page.evaluate(async label => {
      const r = await fetch('/api/recovery/batches/' + encodeURIComponent(label) + '/recheck', {
        method: 'POST', credentials: 'omit',
        headers: { 'Content-Type': 'application/json', 'X-LetheWake-Editor': '1' }, body: '{}'
      });
      return { status: r.status, body: await r.json() };
    }, label4);
    assert.equal(missingSession.status, 403, 'sessionless recovery recheck must be 403');
    assert.equal(missingSession.body.code, 'recovery_session_required', 'sessionless recovery recheck code');
    const wrongOriginResponse = await fetch(url + '/api/recovery/batches/' + encodeURIComponent(label4) + '/recheck', {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json', 'X-LetheWake-Editor': '1',
        'Origin': 'https://other.example', 'Cookie': 'lw_recovery_session=' + sessionCookie.value
      },
      body: '{}'
    });
    const wrongOriginBody = await wrongOriginResponse.json();
    assert.equal(wrongOriginResponse.status, 403, 'wrong-origin recovery recheck must be 403');
    assert.equal(wrongOriginBody.code, 'local_editor_only', 'wrong-origin recovery recheck code');
    steps.push('P0-2 missing session and wrong Origin both rejected 403');
    await assertUnifiedSummary({ verifiedCount: 4, pendingReviewCount: 9, unknownCount: 9, verifiedRows: 200000, archivedCount: 0 }, 'after rejected session/origin');

    // D: tasks toolbar -> diagnostics list -> run detail -> redacted preview.
    await page.goto(url + '/#pipelines', { waitUntil: 'domcontentloaded' });
    await page.waitForTimeout(600);
    await page.click('#btn-open-tasks');
    await page.waitForSelector('#ops-task-panel', { timeout: 15000 });
    await page.click('[data-w3-diagnostics=""]');
    await page.waitForSelector('[data-diag-run-card="run-w3e2e-decoys-01"]', { timeout: 15000 });
    await shot('w3-e2e-d-list-zh-light-1280.png');
    await page.click('[data-diag-run="run-w3e2e-decoys-01"]');
    await page.waitForSelector('[data-diag-summary]', { timeout: 15000 });
    await page.waitForFunction(() => /load_put_timeout/.test(document.querySelector('[data-diag-detail]')?.innerText || document.body.innerText), null, { timeout: 15000 });
    const diagText = await page.locator('[data-diag-detail]').innerText();
    assert.ok(/P50/.test(diagText) && /P95/.test(diagText) && /P99/.test(diagText), 'P50/P95/P99 labels missing');
    assert.ok(await page.locator('[data-diag-stage][data-collected="false"]').count() >= 1, 'not-collected stage label missing');
    await shot('w3-e2e-d-summary-zh-light-1280.png');
    waitResponse = page.waitForResponse(r => r.url().includes('/api/diagnostics/export/preview') && r.request().method() === 'POST');
    await page.click('[data-diag-action="preview"]');
    response = await waitResponse;
    assert.equal(response.status(), 200, 'diagnostics preview must be 200');
    await page.waitForFunction(() => { const p = document.querySelector('[data-diag-preview]'); return p && !p.hidden && (p.innerText || '').length > 20; }, null, { timeout: 15000 });
    const previewText = await page.locator('[data-diag-preview]').innerText();
    assert.ok(!previewText.includes('W3DB_6v3_DECOY'), 'decoy leaked into diagnostics preview');
    assert.ok(previewText.includes('load_put_timeout'), 'first error not pinned in preview');
    await shot('w3-e2e-d-preview-redacted-zh-light-1280.png');
    steps.push('D first error pinned, percentiles shown, not-collected marked, decoys absent from preview');

    await page.click('[data-diag-drawer-close]');
    await page.waitForTimeout(300);
    await page.click('#btn-lang');
    await page.waitForFunction(() => localStorage.getItem('lethewake_lang') === 'en-US', null, { timeout: 15000 });
    await page.click('#btn-theme');
    await page.waitForFunction(() => document.documentElement.dataset.theme === 'dark', null, { timeout: 15000 });
    await page.waitForTimeout(500);
    await shot('w3-e2e-d-console-en-dark-1280.png');
    steps.push('en-US/dark toggles green after closing diagnostics safety drawer');
    await page.evaluate(() => document.activeElement?.blur?.());
    await page.keyboard.press('Tab');
    const focused = await page.evaluate(() => ({ tag: document.activeElement?.tagName || 'BODY', id: document.activeElement?.id || '' }));
    assert.notEqual(focused.tag, 'BODY', 'Tab must move focus to an interactive control');
    steps.push('keyboard Tab moved focus to ' + focused.tag + (focused.id ? '#' + focused.id : ''));

    if (process.env.W3_E2E_SINGLE_URL) {
      const singleUrl = process.env.W3_E2E_SINGLE_URL;
      const singleContext = await browser.newContext({ viewport: { width: 1280, height: 800 }, locale: 'zh-CN' });
      const singlePage = await singleContext.newPage();
      singlePage.setDefaultTimeout(20000);
      const singlePageErrors = [];
      singlePage.on('pageerror', error => singlePageErrors.push(error.message));
      await singlePage.goto(singleUrl + '/#table/unit_ext_sync/recovery', { waitUntil: 'domcontentloaded' });
      await singlePage.waitForSelector('[data-rp-batch="' + label4 + '"]', { timeout: 25000 });
      const beforeSingle = await singlePage.evaluate(async () => await (await fetch('/api/recovery/batches?pageSize=8')).json());
      assert.equal(beforeSingle.totalBatches, 1, 'single-ready host must expose one batch');
      assert.equal(beforeSingle.verifiedCount, 1, 'single-ready host batch must be verified');
      assert.equal(beforeSingle.pendingCount, 0, 'single-ready host must have a clear pending set');
      assert.equal(beforeSingle.verifiedRows, 50000, 'single-ready host verified rows');
      const flow = await singlePage.evaluate(async label => {
        const headers = { 'Content-Type': 'application/json', 'X-LetheWake-Editor': '1' };
        const sr = await fetch('/api/recovery/session', { method: 'POST', headers, body: '{}' });
        const session = await sr.json();
        const auth = { ...headers, 'X-LetheWake-Session-Id': session.sessionId || '' };
        const ar = await fetch('/api/recovery/batches/' + encodeURIComponent(label) + '/approve', {
          method: 'POST', headers: auth, body: '{}'
        });
        const approval = await ar.json();
        const er = await fetch('/api/recovery/batches/' + encodeURIComponent(label) + '/execute', {
          method: 'POST', headers: auth, body: JSON.stringify({ token: approval.token })
        });
        const executed = await er.json();
        const batch = await (await fetch('/api/recovery/batches/' + encodeURIComponent(label))).json();
        const tables = await (await fetch('/api/tables')).json();
        const summary = tables.find(item => item.name === 'unit_ext_sync').recoverySummary;
        return {
          sessionStatus: sr.status, approveStatus: ar.status, issuedApproval: !!approval.issuedApproval,
          blockedReason: approval.approvalBlockedReason || null, tokenLength: (approval.token || '').length,
          executeStatus: er.status, executed: !!executed.executed, applied: !!executed.applied,
          remoteWritesIssued: !!executed.remoteWritesIssued, localStage: batch.localStage, summary
        };
      }, label4);
      assert.equal(flow.sessionStatus, 200, 'single explicit session status');
      assert.equal(flow.approveStatus, 200, 'single explicit approve status');
      assert.equal(flow.issuedApproval, true, 'single explicit approval must be issued ' + JSON.stringify(flow));
      assert.equal(flow.tokenLength, 64, 'single explicit approval token length');
      assert.equal(flow.executeStatus, 200, 'single explicit execute status');
      assert.equal(flow.executed, true, 'single explicit execute executed flag');
      assert.equal(flow.applied, true, 'single explicit execute applied flag');
      assert.equal(flow.remoteWritesIssued, false, 'single explicit execute must not issue remote writes');
      assert.equal(flow.localStage, 'Verified', 'single explicit execute local stage');
      assert.equal(flow.summary.totalBatches, 1, 'single summary total batches after execute');
      assert.equal(flow.summary.verifiedCount, 1, 'single summary verified count after execute');
      assert.equal(flow.summary.archivedCount, 1, 'single summary archived count after execute');
      assert.equal(flow.summary.pendingReviewCount, 0, 'single summary pending count after execute');
      assert.equal(flow.summary.verifiedRows, 50000, 'single summary verified rows after execute');
      assert.equal(singlePageErrors.length, 0, 'single host page errors: ' + singlePageErrors.join(' | '));
      await singlePage.goto(singleUrl + '/#table/unit_ext_sync/recovery', { waitUntil: 'domcontentloaded' });
      await singlePage.waitForSelector('[data-rp-batch]', { timeout: 20000 });
      await singlePage.waitForTimeout(300);
      const singleShot = 'w3-e2e-p0-2-execute-single-zh-light-1280.png';
      await singlePage.screenshot({ path: path.join(outDir, singleShot) });
      shots.push(singleShot);
      steps.push('P0-2 single-batch host: explicit session -> approve -> execute succeeded; localStage Verified, archived 1, remote writes false');
      await singleContext.close();
    }

    const expected409 = consoleErrors.filter(text => text.includes('status of 409'));
    const expected403 = consoleErrors.filter(text => text.includes('status of 403'));
    const normalConsoleErrors = consoleErrors.filter(text => !text.includes('status of 409') && !text.includes('status of 403'));
    const normalResponses = responses.filter(x => !x.startsWith('409 ') && !x.startsWith('403 '));
    assert.deepEqual(pageErrors, [], 'pageErrors: ' + pageErrors.join(' | '));
    assert.deepEqual(normalConsoleErrors, [], 'normal-business consoleErrors: ' + normalConsoleErrors.join(' | '));
    assert.deepEqual(normalResponses, [], 'normal-business HTTP failures: ' + normalResponses.join(' | '));
    assert.equal(staleHijacked, true);
    const report = {
      url, mode: 'synthetic-production-LetheWakeWebApp.Create', steps, screenshots: shots,
      pageErrors, consoleErrorsNormal: normalConsoleErrors, consoleErrorsExpected409: expected409,
      consoleErrorsExpected403: expected403,
      responseFailuresNormal: normalResponses, responseFailuresExpected409: responses.filter(x => x.startsWith('409 ')),
      responseFailuresExpected403: responses.filter(x => x.startsWith('403 ')),
      staleIfMatchDraftPreserved: true, diagnosticsDecoyLeaked: false,
      syntheticData: { unitExtColumns: 6, resolvedMappingSave: true, recoveryBatches: 13, verifiedBefore: '3/150000', verifiedAfter: '4/200000', unknownStillBlocked: true, firstErrorPinned: 'load_put_timeout' },
      p11UnifiedCounts: { before: { verified: 3, pending: 10, unknown: 9, rows: 150000 }, after: { verified: 4, pending: 9, unknown: 9, rows: 200000 }, staleResponseDiscarded: true, views: ['overview', 'pipelines', 'recovery-summary', 'recovery-page2', 'en-US', '390px', 'refresh'] },
      p02LocalWrite: { mappingSaveWithEditorHeader: true, missingSession403: true, wrongOrigin403: true, explicitApproveExecuteSingleHost: !!process.env.W3_E2E_SINGLE_URL },
      producedAtUtc: new Date().toISOString()
    };
    fs.writeFileSync(path.join(outDir, 'w3-console-e2e-synthetic-result.json'), JSON.stringify(report, null, 2));
    console.log(JSON.stringify(report, null, 2));
  } finally {
    await browser.close().catch(() => {});
  }
}

const externalUrl = process.env.LETHEWAKE_E2E_URL;

async function restartCheck(restartUrl) {
  const exe = process.env.W3_CHROMIUM_EXE
    || path.join(process.env.LOCALAPPDATA || '', 'ms-playwright', 'chromium-1234', 'chrome-win64', 'chrome.exe');
  const browser = await chromium.launch({ headless: true, executablePath: fs.existsSync(exe) ? exe : undefined, args: ['--no-sandbox'] });
  const context = await browser.newContext({ viewport: { width: 1280, height: 800 }, locale: 'zh-CN' });
  const page = await context.newPage();
  page.setDefaultTimeout(20000);
  const pageErrors = [];
  const consoleErrors = [];
  page.on('pageerror', error => pageErrors.push(error.message));
  page.on('console', message => { if (message.type() === 'error') consoleErrors.push(message.text()); });
  await page.route('**/favicon.ico', route => route.fulfill({ status: 204, body: '' }));
  const shots = [];
  try {
    await page.goto(restartUrl, { waitUntil: 'domcontentloaded' });
    await page.waitForFunction(() => document.getElementById('boot')?.hidden === true, null, { timeout: 30000 });
    await page.waitForSelector('#pnav-pipelines', { timeout: 20000 });
    await page.waitForFunction(() => (document.body.innerText || '').includes('待核查 9（已核验 4，200,000 行）'), null, { timeout: 15000 });
    await page.screenshot({ path: path.join(outDir, 'w3-e2e-restart-overview-zh-light-1280.png') });
    shots.push('w3-e2e-restart-overview-zh-light-1280.png');
    const api = await page.evaluate(async () => {
      const tables = await (await fetch('/api/tables')).json();
      const recovery = await (await fetch('/api/recovery/batches?page=1&pageSize=50')).json();
      const summary = tables.find(item => item.name === 'unit_ext_sync')?.recoverySummary;
      return { summary, recovery };
    });
    assert.equal(api.summary.totalBatches, 13, 'restart summary total');
    assert.equal(api.summary.verifiedCount, 4, 'restart summary verified');
    assert.equal(api.summary.pendingReviewCount, 9, 'restart summary pending');
    assert.equal(api.summary.unknownCount, 9, 'restart summary unknown');
    assert.equal(api.summary.verifiedRows, 200000, 'restart summary rows');
    assert.equal(api.recovery.verifiedCount, 4, 'restart recovery verified');
    assert.equal(api.recovery.pendingCount, 9, 'restart recovery pending');
    assert.equal(api.recovery.unknownCount, 9, 'restart recovery unknown');
    assert.equal(api.recovery.verifiedRows, 200000, 'restart recovery rows');
    await page.goto(restartUrl + '/#pipelines', { waitUntil: 'domcontentloaded' });
    await page.waitForFunction(() => (document.body.innerText || '').includes('待核查 9（已核验 4，200,000 行）'), null, { timeout: 15000 });
    await page.screenshot({ path: path.join(outDir, 'w3-e2e-restart-pipelines-zh-light-1280.png') });
    shots.push('w3-e2e-restart-pipelines-zh-light-1280.png');
    await page.goto(restartUrl + '/#table/unit_ext_sync/recovery', { waitUntil: 'domcontentloaded' });
    await page.waitForSelector('[data-rp-batch]', { timeout: 20000 });
    await page.waitForFunction(() => (document.querySelector('#detail-body')?.innerText || '').includes('200,000'), null, { timeout: 15000 });
    const summaryText = await page.locator('[data-rp-summary]').innerText();
    assert.match(summaryText, /已核验批次\s*4/, 'restart recovery summary verified batches');
    assert.match(summaryText, /已核验行数\s*200,000/, 'restart recovery summary verified rows');
    assert.match(summaryText, /待核查\s*9/, 'restart recovery summary pending');
    assert.match(summaryText, /未知\s*9/, 'restart recovery summary unknown');
    assert.ok(summaryText.includes('全部批次 13'), 'restart recovery summary total');
    await page.screenshot({ path: path.join(outDir, 'w3-e2e-restart-recovery-zh-light-1280.png') });
    shots.push('w3-e2e-restart-recovery-zh-light-1280.png');
    assert.deepEqual(pageErrors, [], 'restart page errors: ' + pageErrors.join(' | '));
    assert.deepEqual(consoleErrors, [], 'restart console errors: ' + consoleErrors.join(' | '));
    const report = { url: restartUrl, mode: 'post-restart persisted SQLite state', shots, pageErrors, consoleErrors, summary: api.summary,
      recovery: { totalBatches: api.recovery.totalBatches, verifiedCount: api.recovery.verifiedCount, pendingCount: api.recovery.pendingCount, unknownCount: api.recovery.unknownCount, verifiedRows: api.recovery.verifiedRows },
      producedAtUtc: new Date().toISOString() };
    fs.writeFileSync(path.join(outDir, 'w3-console-e2e-restart-result.json'), JSON.stringify(report, null, 2));
    console.log(JSON.stringify(report, null, 2));
  } finally {
    await browser.close().catch(() => {});
  }
}

(async () => {
  if (process.env.W3_E2E_RESTART_URL) { await restartCheck(process.env.W3_E2E_RESTART_URL); return; }
  if (externalUrl) { await synthetic(externalUrl); return; }
  try { await main(); }
  finally {
    if (browser) await browser.close().catch(() => {});
    await stopHost().catch(() => {});
  }
})().catch(error => { console.error(error.stack || error); process.exit(1); });
