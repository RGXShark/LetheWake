// Run with Node after building the solution in Release. Uses loopback only and synthetic credentials.
const { chromium } = require(process.env.PLAYWRIGHT_MODULE || 'playwright');
const assert = require('node:assert/strict');
const { spawn, execFileSync } = require('node:child_process');
const { once } = require('node:events');
const fs = require('node:fs');
const path = require('node:path');
const root = path.resolve(__dirname, '../..');
const web = path.join(root, 'src/LetheWake.Host.Web');
const host = path.join(web, 'bin/Release/net11.0/lethewake-web.dll');
const sample = JSON.parse(fs.readFileSync(path.join(root, 'configs/lethewake.sample.json'), 'utf8'));
const base = path.join(root, 'artifacts');
fs.mkdirSync(base, { recursive: true });
const work = fs.mkdtempSync(path.join(base, 'connection-test-'));
const file = path.join(work, 'config.json');
const marker = 'sample;only="not-a-real-password"';
const env = { ...process.env, LETHEWAKE_CREDENTIAL_HOME: work };
for (const key of ['MES_ORACLE_CONN', 'WMS_MYSQL_CONN', 'DORIS_PASSWORD']) delete env[key];
let server, url, browser;
const headers = { 'X-LetheWake-Editor': '1', 'Content-Type': 'application/json' };
async function start(extra = []) {
  server = spawn('dotnet', [host, '--config', file, '--webroot', path.join(web, 'wwwroot'),
    '--urls', 'http://127.0.0.1:0', ...extra], { cwd: work, env, windowsHide: true });
  url = await new Promise((resolve, reject) => {
    const timeout = setTimeout(() => reject(Error('Web startup timeout')), 30000);
    server.stdout.on('data', data => {
      const match = data.toString().match(/http:\/\/127\.0\.0\.1:\d+/);
      if (match) { clearTimeout(timeout); resolve(match[0]); }
    });
    server.stderr.on('data', data => process.stderr.write(data));
    server.once('exit', () => { clearTimeout(timeout); reject(Error('Web exited')); });
  });
}
async function stop() {
  if (!server || server.exitCode !== null) return;
  const stopped = once(server, 'exit');
  server.kill();
  await stopped;
}
async function send(op = '', body, expected = 200, extra = {}) {
  const response = await fetch(url + '/api/database-connections' + op, {
    method: body ? 'POST' : 'GET', headers: { ...headers, ...extra }, body: JSON.stringify(body)
  });
  const result = await response.text();
  assert.ok(!result.includes(marker) && !result.includes('sample;only'));
  assert.equal(response.status, expected, result.slice(0, 160));
  return JSON.parse(result);
}
async function draft(kind, name, create) {
  const { version, catalogVersion } = await send();
  return { version, catalogVersion, name, kind, create, mode:'local', host:'127.0.0.1',
    port: 1, database: 'demo', username:'fixture', password:marker, fe:'http://127.0.0.1:1' };
}
async function check() {
  fs.writeFileSync(file, JSON.stringify(sample));
  await start();
  const before = fs.readFileSync(file, 'utf8');
  assert.equal((await send()).items.length, 3);
  const mysql = await draft('MySql', 'wms_mysql', false);
  await send('/save', mysql, 403, { Origin:'http://example.invalid' });
  await send('/test', { ...mysql, mode:'env', env:'WMS_MYSQL_CONN' }, 409);
  await send('/save', { ...mysql, version:'old' }, 409);
  assert.equal(fs.readFileSync(file, 'utf8'), before);
  const page = await browser.newPage({ viewport: {width: 1280, height: 720} });
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  page.setDefaultTimeout(15000);
  await page.goto(url);
  await page.click('#btn-check-conn');
  await page.waitForSelector('[data-db-name="wms_mysql"]');
  assert.equal(await page.locator('[data-db-name]').count(), 3);
  await page.click('[data-db-name="wms_mysql"]');
  const form = page.locator('#db-form');
  await page.click('#db-back');
  await page.fill('#db-search','wms');
  assert.equal(await page.locator('.db-entry').count(),1);
  await page.fill('#db-search','');
  await page.selectOption('#db-role','sink');
  assert.equal(await page.locator('.db-entry').count(),1);
  await page.selectOption('#db-role','');
  await page.selectOption('#db-kind','Oracle');
  assert.equal(await page.locator('.db-entry').count(),1);
  await page.selectOption('#db-kind','');
  await page.click('#btn-close-drawer');
  for (const language of ['zh-CN','en-US']) {
    if (await page.locator('html').getAttribute('lang')!==language) await page.click('#btn-lang');
    await page.locator('html[lang="'+language+'"]').waitFor();
    for (const [alias,fileName,host,database,username] of [
      ['mes_oracle','connections','oracle.example.com','ORCLPDB1','mes_ro'],
      ['wms_mysql','mysql','mysql.example.com','wms','wms_ro']]) {
      await page.click('#btn-open-databases');
      await page.locator('.db-entry').filter({hasText:alias}).click();
      for(const [key,value] of Object.entries({host,database,username})) await form.locator('[name='+key+']').fill(value);
      assert.equal(await form.locator('[name=password]').inputValue(),'');
      await page.locator('#drawer-title').click();
      if(process.argv.includes('--screenshots')) {
        const prefix=language==='en-US'?'en/':'';
        await page.screenshot({path:path.join(root,'docs/screenshots',prefix+fileName+'.jpg'),quality:90});
      }
      await page.click('#btn-close-drawer');
    }
  }
  await page.click('#btn-lang');
  await page.click('#btn-open-databases');
  await page.locator('.db-entry').filter({hasText:'wms_mysql'}).click();
  for (const key of ['host','port','database','username','password'])
    await form.locator('[name="' + key + '"]').fill(String(mysql[key]));
  await page.click('#db-save');
  await page.click('#m-ok');
  await page.waitForSelector('.db-list, #db-feedback.fail');
  if (await page.locator('#db-feedback.fail').count()) throw Error(await page.innerText('#db-feedback'));
  assert.equal((await send()).items.find(x=>x.name==='wms_mysql').binding.configured, true);
  await page.locator('[data-db-index]').filter({hasText:'wms_mysql'}).click();
  assert.equal(await form.locator('[name=mode]').inputValue(), 'saved');
  assert.equal(await form.locator('[name=password]').count(), 0);
  await page.click('#db-back');
  await page.locator('[data-db-index]').filter({hasText:'mes_oracle'}).click();
  await form.locator('[name=mode]').selectOption('env');
  await form.locator('[name=env]').fill('MY_DEMO_ORACLE');
  await page.click('#db-save');
  await page.click('#m-ok');
  await page.waitForSelector('.db-list');
  assert.equal((await send()).items.find(x=>x.name==='mes_oracle').binding.env,'MY_DEMO_ORACLE');
  await page.click('#btn-close-drawer');
  await page.click('#btn-lang');
  await page.click('#btn-open-databases');
  await page.waitForSelector('.db-list');
  await page.setViewportSize({width:390,height:844});
  assert.ok(await page.evaluate(()=> document.documentElement.scrollWidth <= innerWidth));
  assert.deepEqual(errors, []);
  await page.close();
  await send('/save', await draft('Oracle', 'mes_oracle', false));
  await send('/save', await draft('Doris', 'Doris', false));
  await send('/save', mysql, 409);
  const data = fs.readFileSync(file,'utf8');
  assert.ok(!data.includes('sample;only'));
  assert.equal((data.match(/LETHEWAKE_LOCAL_/g)||[]).length,3);
  const sanitized = await (await fetch(url+'/api/config/sanitized')).text();
  assert.ok(!sanitized.includes('sample;only'));
  const parseConfig = text => JSON.parse(text.replace(/^\uFEFF/, ''));
  const external = JSON.stringify({ ...parseConfig(data), CustomTop: 'external-only' });
  fs.writeFileSync(file, external);
  const saveTimeout = async expected => send('/save', {
    ...(await draft('MySql', 'wms_mysql', false)), mode:'saved', password:'', timeout:89
  }, expected);
  assert.equal((await saveTimeout(409)).error, 'config_disk_changed');
  for (const [lang, hint] of [['zh-CN', '请重启 Web 服务'], ['en-US', 'Restart the Web service']]) {
    const catalog = await (await fetch(url + '/api/i18n/' + lang)).json();
    assert.ok(catalog.messages['error.config_disk_changed'].includes(hint));
  }
  assert.equal(fs.readFileSync(file, 'utf8'), external);
  await stop();
  await start();
  await saveTimeout(200);
  const recovered = parseConfig(fs.readFileSync(file, 'utf8'));
  assert.equal(recovered.CustomTop, 'external-only');
  assert.equal(recovered.Sources.wms_mysql.CommandTimeoutSeconds, 89);
  assert.ok((await send()).items.every(x=>x.binding.configured && x.binding.mode==='local'));
  const mapping = await (await fetch(url + '/api/tables')).json();
  const cli = path.join(root, 'src/LetheWake.Host.Cli/bin/Release/net11.0/lethewake.dll');
  const report = execFileSync('dotnet', [cli, 'config', 'migrate', '--dry-run', '--config', file, '--json'],
    { cwd:work, env, encoding:'utf8', windowsHide:true });
  assert.ok(!report.includes('sample;only'));
  assert.equal(mapping.length, 2);
  for (const row of mapping) assert.ok(row.mappingHash && report.includes(row.mappingHash));
  await stop();
  console.log('V1 browser, conflict, draft, redaction, restart PASS');
  fs.writeFileSync(file, JSON.stringify({ FormatVersion:2, ProjectName:'test', StateDbPath:'v2.db', Connections:{}, Pipelines:[] }));
  await start();
  const guided = await browser.newPage();
  guided.setDefaultTimeout(12000);
  await guided.goto(url);
  await guided.click('[data-setup-role="source"]');
  await guided.selectOption('#conn-provider','lethewake.oracle');
  await guided.fill('#conn-name','oracle');
  await guided.click('#conn-built-in');
  await guided.waitForSelector('#db-form');
  assert.equal(await guided.inputValue('#db-form [name=name]'),'oracle');
  const oracle = await draft('Oracle','oracle',true);
  for (const field of ['host','port','database','username','password'])
    await guided.fill('#db-form [name='+field+']',String(oracle[field]));
  await guided.click('#db-save');
  await guided.click('#m-ok');
  await guided.waitForSelector('#conn-next');
  await guided.click('#conn-next');
  assert.equal(await guided.inputValue('#conn-role'),'sink');
  await guided.close();
  for (const [kind,name] of [['MySql','mysql'],['Doris','doris']])
    await send('/save', await draft(kind,name,true));
  assert.equal((await send()).items.length,3);
  assert.ok((await send()).items.every(x=>x.binding.configured));
  const oldVersion = await draft('MySql','mysql',false);
  await send('/clear',oldVersion);
  assert.equal((await send()).items.find(x=>x.name==='mysql').binding.configured,false);
  await send('/save',oldVersion,409);
  await send('/remove',await draft('MySql','mysql',false));
  assert.equal((await send()).items.length,2);
  const retire = await draft('Oracle','oracle',false);
  assert.equal((await send('/cleanup',retire)).count,0);
  assert.ok(!fs.readFileSync(file,'utf8').includes('sample;only'));
  await stop();
  await start(['--disable-v2-edit']);
  await send('',undefined,403);
  console.log('V2 create, redaction, disabled editor PASS');
}
(async () => {
  console.log(work);
  try { browser = await chromium.launch({headless:true}); await check(); }
  finally { await stop(); await browser?.close(); }
})().catch(e => { console.error(e); process.exitCode = 1; });
