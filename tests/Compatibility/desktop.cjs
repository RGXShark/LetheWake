const path=require('node:path'), fs=require('node:fs'), {spawn}=require('node:child_process'), {once}=require('node:events');
const {chromium}=require(process.env.PLAYWRIGHT_MODULE||'playwright');
const assert=require('node:assert/strict');
const home=path.resolve(process.argv[2]), work=fs.mkdtempSync(path.join(path.dirname(home),'desktop-test-'));
const exe=path.join(home,'web',process.platform==='win32'?'lethewake-web.exe':'lethewake-web');
const start=async(args=[])=>{
  const proc=spawn(exe,['--workspace',work,'--webroot',path.join(home,'web/wwwroot'),...args],
   {cwd:work,env:{...process.env, DOTNET_ROOT:path.join(work,'no-dotnet'),DOTNET_MULTILEVEL_LOOKUP:'0'},windowsHide:true});
  proc.stderr.on('data',d=>fs.appendFileSync(path.join(work,'web.log'),d));
  const address=await new Promise((resolve,reject)=>{
    const timer=setTimeout(()=>{proc.kill();reject(Error('startup timeout'))},45000);
    proc.stdout.on('data',d=>{
      fs.appendFileSync(path.join(work,'web.log'),d);
      const m=d.toString().match(/http:\/\/127.0.0.1:\d+/);
      if(m){clearTimeout(timer);resolve(m[0]);}
    });
    proc.once('exit',code=>{clearTimeout(timer);reject(Error('startup exit '+code))});
  });
  return {proc,address};
};
(async()=>{
  console.log(work);
  const browser=await chromium.launch({headless:true});
  const page=await browser.newPage({locale:'en-US',viewport:{width:1280,height:850}});
  const errors=[];
  page.on('pageerror',err=>errors.push(err.message));
  page.setDefaultTimeout(25000);
  const click=key=>page.click('[data-workspace="'+key+'"]');
  const wait=selector=>page.waitForSelector(selector);
  let server;
  try {
    server=await start();
    await page.goto(server.address);
    await wait('[data-workspace="demo"]');
    if (await page.locator('html').getAttribute('lang') === 'zh-CN') await page.click('#btn-lang');
    await click('demo');
    await wait('[data-workspace="reset"]');
    await page.click('#workspace a');
    await wait('.dt-preview');
    assert.equal(await page.locator('.dt-preview tbody tr').count(),5);
    await page.click('#btn-detail-full');
    await page.click('#m-ok');
    await wait('[data-workspace="append"]');
    const ledger=()=>{
      const dir=fs.readdirSync(work).find(d=>d.startsWith('.demo-'));
      return JSON.parse(fs.readFileSync(path.join(work,dir,'output/orders_checked/ledger.json'),'utf8'));
    };
    assert.equal(Object.keys(ledger().Rows).length,5);
    await click('append');
    for (const rows of [2,0]) {
      await page.click('#btn-detail-inc');
      await page.locator('#run-feedback').getByText('Rows written '+rows).waitFor();
      assert.equal(Object.keys(ledger().Rows).length,7);
    }
    assert.equal(Object.keys(ledger().Batches).length,2);
    console.log('Preview 5 -> full 5 -> incremental 7 -> replay 7 PASS');
    await click('schedule');
    await page.fill('#ws-interval','6');
    await click('start');
    await wait('[data-workspace="stop"]');
    await page.waitForFunction(async()=> (await (await fetch('/api/overview')).json()).daemon.cycleCount>0);
    await click('stop');
    await page.waitForSelector('[data-workspace="stop"]',{state:'hidden'});
    await page.waitForFunction(async()=> (await (await fetch('/api/overview')).json()).daemon.state==='Stopped');
    console.log('Daemon heartbeat, cycle and graceful stop PASS');
    await click('reset');await page.click('#m-ok');
    await wait('#workspace a');
    await page.waitForSelector('.workspace-bar:has-text("0 orders")');
    await click('projects');await page.fill('#project-name','Workshop');await click('new');
    await wait('[data-setup-role=source]');
    await click('projects');assert.equal(await page.inputValue('#project-existing'),'Workshop');
    await click('open');await wait('[data-setup-role=source]');
    console.log('Isolated reset, new project and reopen PASS');
    assert.deepEqual(errors,[]);
    server.proc.kill();await once(server.proc,'exit');
    const old=path.join(work,'legacy.json');
    fs.copyFileSync(path.join(home,'configs/lethewake.sample.json'),old);
    const original=fs.readFileSync(old,'utf8');
    server=await start(['--config',old]);
    await page.goto(server.address);
    await click('preview');
    await wait('[data-workspace="migrate"]');
    assert.equal(fs.existsSync(path.join(work,'legacy.v2.json')),false);
    await click('migrate');
    await page.waitForSelector('#drawer',{state:'hidden'});
    assert.equal(fs.readFileSync(old,'utf8'),original);
    const v2=JSON.parse(fs.readFileSync(path.join(work,'legacy.v2.json'),'utf8').replace(/^\uFEFF/,''));
    assert.equal(v2.FormatVersion,2);
    assert.equal(v2.Pipelines.length,2);
    console.log('V1 migration preview, create copy and preserve original PASS');
  }catch(e){
    console.error((await page.locator('body').innerText()).slice(0,1100),errors);
    await page.screenshot({path:path.join(work,'failure.jpg')});
    throw e;
  } finally { server?.proc.kill(); await browser.close(); }
})().catch(e=>{console.error(e);process.exitCode=1});
