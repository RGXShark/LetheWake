// Invoked only by the isolated W5 harness against disposable Oracle and Doris.
const { chromium } = require(process.env.PLAYWRIGHT_MODULE || 'playwright');
const assert = require('node:assert/strict');
const { spawn } = require('node:child_process');
const fs = require('node:fs');
const path = require('node:path');
const phase = process.argv[2];
const dir = process.cwd();
const id = process.env.LW_QA_RUN;
assert.ok(/^[0-9a-f]{12}$/.test(id) && dir.split(path.sep).includes(id));
const web = path.resolve(__dirname, '../../src/LetheWake.Host.Web');
const cfg = JSON.parse(fs.readFileSync('w5.json','utf8').replace(/^\uFEFF/, ''));
assert.equal(cfg.Doris.Database, 'lw_perf_' + id);
cfg.ProjectName = 'w5-browser';
cfg.StateDbPath = path.join(dir, 'browser.db');
const file = path.join(dir, 'browser.json');
fs.writeFileSync(file, JSON.stringify(cfg));
const env = { ...process.env, LETHEWAKE_CREDENTIAL_HOME: dir };
const server = spawn('dotnet', [path.join(web,'bin/Release/net11.0/lethewake-web.dll'),
  '--config', file, '--webroot', path.join(web, 'wwwroot'), '--urls', 'http://127.0.0.1:0'],
  { cwd: dir, env, windowsHide: true });
let browser, page;
const errors = [];
const apiPath = '/api/recovery/replicas/unit';
const request = (op) => page.locator('[data-replica="' + op + '"]').first();
async function read() {
  const r = await page.request.get(apiPath, { headers: { 'X-LetheWake-Format': '2', 'X-LetheWake-Editor': '1' } });
  assert.equal(r.status(), 200);
  return (await r.json()).catalog;
}
async function shot(name) {
  await page.screenshot({ path: phase + '-' + name + '.png', fullPage: true });
  assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1));
}
async function doAction(op) {
  const prepared = page.waitForResponse(r=>r.url().endsWith(apiPath+'/prepare'));
  await request(op).click();
  assert.equal((await prepared).status(), 200);
  const executed = page.waitForResponse(r=>r.url().endsWith(apiPath+'/execute'));
  await page.click('#m-ok');
  const response = await executed;
  assert.equal(response.status(),200);
  const job = await response.json();
  assert.equal(job.action, 'replica-'+op);
  const req = response.request();
  const replay = await page.request.post(apiPath+'/execute',{
    headers:{'X-LetheWake-Format':'2','X-LetheWake-Editor':'1',
      'X-LetheWake-Session-Id':req.headers()['x-lethewake-session-id']},
    data:req.postDataJSON() });
  assert.equal(replay.status(),409);
  assert.equal((await replay.json()).error,'snapshot_approval_expired');
  await page.waitForFunction(() => {
    const el = document.querySelector('.rep');
    return el && el.getAttribute('aria-busy') === 'false' && !document.querySelector('#modal[open]');
  }, null, {timeout:65000});
  const problem = await page.locator('.rep-error').allTextContents();
  assert.deepEqual(problem, []);
  const catalog = await read();
  console.log(phase,op, catalog.current.active, catalog.candidates.length);
  return catalog;
}

(async()=>{
  const url = await new Promise((resolve,reject)=>{
    const timer = setTimeout(()=>reject(new Error('host_timeout')),30000);
    server.stdout.on('data',data=>{
      const match = data.toString().match(/http:\/\/127\.0\.0\.1:\d+/);
      if (match) { clearTimeout(timer); resolve(match[0]); }
    });
    server.once('exit',code=>{clearTimeout(timer);reject(new Error('host_exit_'+code));});
    server.stderr.on('data',()=>{});
  });
  browser = await chromium.launch({headless:true});
  const context = await browser.newContext({baseURL:url,viewport:{width:1366,height:850},locale:'zh-CN'});
  page = await context.newPage();
  page.on('pageerror',e=>errors.push(e.message));
  page.setDefaultTimeout(15000);
  await page.goto('/#table/unit/runs');
  await page.click('#dtab-replica');
  await page.waitForSelector('.rep[aria-busy=false]');
  assert.equal(await page.locator('#detail-header [data-action]').count(),0);
  assert.deepEqual(await page.locator('.rep-error').allTextContents(), []);
  const original = await read();
  const before = original.current.active;
  if (phase==='first') {
    assert.equal(before, 'none');
    await shot('start');
    const deny = await page.request.post(apiPath+'/prepare',{
      headers:{'X-LetheWake-Format':'2','X-LetheWake-Editor':'1'},data:{action:'rebuild'}});
    assert.equal(deny.status(),403);
    await request('rebuild').click();
    await page.click('#m-cancel');
    assert.equal((await read()).candidates.length,0);
  } else assert.notEqual(before,'none');
  await page.locator('.rep-options summary').click();
  await page.locator('[data-single]').check();
  let catalog = await doAction(phase==='first'?'rebuild':'refresh');
  const next = catalog.candidates[0];
  await page.locator('.rep-row .rep-toggle').first().click();
  assert.ok((await page.locator('.rep-row .rep-info').first().innerText()).includes(next.digest));
  assert.ok((await page.locator('.rep-row .rep-info').first().innerText()).includes(next.generation));
  await page.locator('.rep-row .rep-toggle').first().click();
  assert.equal(next.rows, phase==='empty'?0:100000);
  assert.equal(next.upserts, phase==='first'?100000:phase==='delta'?2:0);
  assert.equal(next.deletes, phase==='first'?0:phase==='delta'?1:100000);
  assert.equal(catalog.current.active,before);
  await shot('candidate');
  await page.reload();
  await page.waitForSelector('.rep-row');
  assert.equal(await page.locator('.rep-row').first().getAttribute('data-generation'),next.generation);
  if (phase==='empty') {
    await request('publish').click();
    assert.equal(await page.locator('#modal[open]').count(),0);
    assert.equal((await read()).current.active,before);
    await page.locator('[data-empty]').first().check();
    await shot('confirmed-empty');
  }
  catalog=await doAction('publish');
  assert.equal(catalog.current.active,next.generation);
  await shot('live');
  if (phase==='delta') {
    // A full page reload resets the opt-in. Never lower redundancy implicitly.
    assert.equal(await page.locator('[data-single]').isChecked(),false);
    await page.locator('.rep-options summary').click();
    await page.locator('[data-single]').check();
    const same=await doAction('refresh');
    assert.equal(same.candidates[0].batches,0);
    await page.setViewportSize({width:390,height:844});
    await shot('narrow');
    await page.click('#btn-lang');
    await page.waitForSelector('.rep[aria-busy=false] :text("Reader view")');
    await page.click('#btn-theme');
    await page.waitForFunction(()=>document.documentElement.dataset.theme==='dark');
    await shot('en-dark');
    await page.setViewportSize({width:1366,height:850});
  }
  if (phase!=='first') assert.equal((await doAction('rollback')).current.active,before);
  if (phase==='empty') {
    await page.click('#dtab-audit');
    const run=page.locator('[data-audit="compare"]');
    await run.waitFor();
    await page.click('#detail-body summary');
    await page.fill('input[name=memoryMiB]','64');
    const saved=page.waitForResponse(r=>r.request().method()==='PUT' && r.url().includes('/comparison/'));
    await page.click('.rep form button[type=submit]');
    assert.equal((await saved).status(),200);
    await page.waitForFunction(()=>document.querySelector('.rep p')?.innerText.includes('64 MiB'));
    await run.click();
    await page.click('#m-ok');
    await page.waitForSelector('.rep tbody tr',{timeout:30000});
    assert.equal(await page.locator('.rep tbody tr').count(),1);
    assert.ok((await page.locator('.rep tbody').innerText()).includes('多余'));
    assert.ok(!(await page.locator('#detail-body').innerText()).includes('private-row'));
    await page.click('[data-filter="Missing"]');
    await page.waitForSelector('[data-filter="Missing"][aria-pressed="true"]');
    assert.equal(await page.locator('#detail-body tbody tr').count(), 0);
    await page.click('[data-filter="Extra"]');
    await page.waitForSelector('[data-filter="Extra"][aria-pressed="true"]');
    assert.equal(await page.locator('#detail-body tbody tr').count(), 1);
    await shot('comparison');
    await page.reload();
    await page.waitForSelector('.rep tbody tr');
    assert.equal(await page.locator('input[name=memoryMiB]').inputValue(),'64');
    console.log('PASS read-only comparison, masked extra key, policy reload');
  }
  assert.deepEqual(errors,[]);
  console.log('PASS browser replica '+phase);
})().catch(async e=>{
  console.error(e.message);
  if(page) {
    console.error((await page.locator('#detail-body').innerText({timeout:1000}).catch(()=>'' )).slice(0,500));
    await page.screenshot({path:phase+'-failure.png',fullPage:true}).catch(()=>{});
  }
  process.exitCode=1;
}).finally(async()=>{await browser?.close();server.kill();});
