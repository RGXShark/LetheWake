// Reproduce the README screenshots after starting a local Web host.
// node tests/Compatibility/console-fixture.mjs http://127.0.0.1:5080/
// Only the two translation catalogs come from the local server. All data are synthetic.
import http from 'node:http';
import { readFile } from 'node:fs/promises';
import { randomUUID } from 'node:crypto';
import { fileURLToPath } from 'node:url';
import { extname, resolve } from 'node:path';

const origin = new URL(process.argv[2]);
if (origin.protocol !== 'http:' || !['127.0.0.1', 'localhost', '[::1]'].includes(origin.hostname)) {
  throw new Error('Use an HTTP loopback URL for the temporary localization host.');
}
const site = fileURLToPath(new URL('../../src/LetheWake.Host.Web/wwwroot/', import.meta.url));
const language = process.argv[3] ?? 'zh-CN';
if (!['zh-CN', 'en-US'].includes(language)) throw new Error('Expected zh-CN or en-US.');
const english = language === 'en-US';
const productNames = english
  ? ['Bearing housing A1', 'Stainless steel valve body', 'Mounting bracket']
  : ['轴承座 A1', '不锈钢阀体', '装配支架'];
const today = '2026-12-12';
const at = hhmmss => `${today}T${hhmmss}+08:00`;
const now = () => new Date().toISOString();
const equals = (a,b) => a?.toLowerCase() === b?.toLowerCase();
const f = 'd804b39ace8537e75f321ad435276002ba0fc712b7af192ba685647d32e9543a';
const db = 'ods_mfg';
const appName = 'mes-doris-sync';
const seed = [
  ['mes_work_order', 'WORK_ORDER', 'ORDER_ID', 3892],
  ['wms_inventory_log', 'INVENTORY_LOG', 'ID', 518],
  ['mes_product', 'PRODUCT', 'PRODUCT_ID', 2300],
  ['mes_operation_history', 'OPERATION_HISTORY', 'ID', 659],
  ['wms_shipment', 'SHIPMENT', 'ID', 26],
  ['mes_material', 'MATERIAL', 'ID', 0]
];
const columns = ['ORDER_ID', 'CREATE_TIME', 'UPDATE_TIME', 'PRODUCT_ID', 'LINE_ID', 'QTY', 'STATUS'];
const config = {
  projectName:appName, language, stateDbPath:'/demo/state/lethewake.db',
  configFilePath:'/demo/config/lethewake.json', canEditTables:false,
  sources:[
    {name:'mes_oracle',kind:'Oracle',authMode:'ENV:MES_ORACLE_CONN',connectionSummary:'$MES_ORACLE_CONN', fetchSizeBytes:4194304,commandTimeoutSeconds:300},
    {name:'wms_mysql',kind:'MySql',authMode:'ENV:WMS_MYSQL_CONN',connectionSummary:'$WMS_MYSQL_CONN',fetchSizeBytes:4194304,commandTimeoutSeconds:180}
  ],
  doris:{feHttpEndpoints:'http://fe.demo.invalid:8030',beHttpEndpoints:'http://be.demo.invalid:8040',directToBe:false,queryHost:'fe.demo.invalid',queryPort:9030,database:db,username:'demo',passwordMode:'ENV:DORIS_PASSWORD',compression:'Zstd',maxRetries:3,httpTimeoutSeconds:300},
  inspection:{hotWindowDays:7,autoHealOnMismatch:true,refreshMvAfterHeal:true},
  logging:{logDirectory:'/demo/logs',maxFileBytes:10485760,retainedFiles:10},
  alerts:{channel:'WeCom',webhookMode:'ENV:LETHEWAKE_ALERT_WEBHOOK',notifyOnSyncFailure:true,notifyOnInspectionMismatch:true},
  watchdog:{heartbeatFilePath:'/demo/state/daemon.heartbeat.json',watchdogStateFilePath:'/demo/state/watchdog.state.json',staleThresholdSeconds:300,repeatAlertIntervalSeconds:600,checkProcessAlive:true,notifyOnRecovery:true,deadMansSwitchMode:'Not configured'}
};
const wideName='dws_mes_order_wide';
const tables=seed.map(([name,sourceTable,pk],i)=>{
  const oracle = name.startsWith('mes_');
  return {
    name,sourceName:oracle?'mes_oracle':'wms_mysql',sourceKind:oracle?'Oracle':'MySql',
    sourceSchema:oracle?'MES':'wms',sourceTable,targetTable:'ods_'+name,
    columns:i===0?columns:[pk,'CREATE_TIME','UPDATE_TIME','QTY','STATUS'],primaryKeys:[pk],
    expectedSchemaFingerprint:i===0?f:null,partitionColumn:'CREATE_TIME',updateTimeColumn:'UPDATE_TIME',
    strategy:'UpdateTime',oracleMlogTable:oracle?'MLOG$_'+sourceTable:null,purgeOracleMlogAfterSync:false,mlogMaxBatchRows:200000,
    checksumNumericColumn:'QTY',checksumColumns:[pk,'STATUS'],parallelism:oracle?8:4,writeParallelism:oracle?4:2,
    batchRowCount:50000,maxBatchBytes:33554432,lookbackSeconds:120,downstreamMaterializedViews:i===0?[wideName]:[],
    watermark:{lastUpdateTime:at('10:2'+i+':00'),lastSequence:null,updatedAtUtc:at('10:2'+i+':09'),schemaFingerprint:f}
  };
});
const wides=[
  {name:wideName,kind:'AsyncMv',description:english?'Work order production details':'工单生产明细',upstreamTables:['mes_work_order','mes_product'],partitionColumn:'CREATE_DAY',distributedByColumn:'ORDER_ID',gracePeriodSeconds:60,
    querySql:"SELECT date_trunc(o.CREATE_TIME, 'day') AS CREATE_DAY,\n       o.ORDER_ID, p.PRODUCT_NAME, o.QTY, o.STATUS\nFROM ods_mfg.ods_mes_work_order o\nJOIN ods_mfg.ods_mes_product p ON o.PRODUCT_ID = p.PRODUCT_ID"},
  {name:'dws_wms_daily',kind:'SqlScript',description:english?'Daily warehouse shipments':'仓库每日发货汇总',upstreamTables:['wms_shipment'],partitionColumn:null,distributedByColumn:null,gracePeriodSeconds:60,
    querySql:'INSERT OVERWRITE TABLE ods_mfg.dws_wms_daily\nSELECT DATE(CREATE_TIME) AS SHIP_DAY, SUM(QTY) AS QTY\nFROM ods_mfg.ods_wms_shipment\nGROUP BY DATE(CREATE_TIME);'}
];
const mvStatus=()=>wides.filter(w=>w.kind==='AsyncMv').map(w=>({
  name:w.name,database:db,state:'NORMAL',syncWithBaseTable:false,refreshType:'AUTO',lastRefreshState:'SUCCESS',
  lastRefreshTime:'2026-12-12 10:20:25',lastRefreshDuration:'7.0 s',errorMessage:null
}));
function syncReport(row,rows,mode='Incremental',startedAtUtc=now(),finishedAtUtc=now(),errorMessage=null){
  return {tableName:row.name,mode,startedAtUtc,finishedAtUtc,rowsRead:rows,rowsLoaded:rows,batchesSent:rows?Math.ceil(rows/2500):0,bytesSent:rows*34,succeeded:!errorMessage,errorMessage};
}
const sync=tables.map((row,i)=>syncReport(row,seed[i][3],'Incremental',at('10:2'+i+':00'),at('10:2'+i+':09'))).reverse();
sync.push(syncReport(tables[0],0,'Incremental',at('10:18:00'),at('10:18:08'),'Doris HTTP timeout · retry limit reached'));
const wideHistory=wides.map((w,i)=>({wideTableName:w.name,action:i?'ExecuteSql':'Refresh',startedAtUtc:at(i?'10:24:11':'10:20:18'),finishedAtUtc:at(i?'10:24:14':'10:20:25'),succeeded:true,message:i?'SQL script completed.':'Refresh requested.',errorMessage:null}));
wideHistory.push({wideTableName:wideName,action:'Deploy',startedAtUtc:at('09:30:00'),finishedAtUtc:at('09:30:02'),succeeded:true,message:'Created '+wideName+'.',errorMessage:null});
const discrepancy=(partitionDay,sourceRowCount,targetRowCount)=>({partitionDay,sourceRowCount,targetRowCount,sourceChecksum:sourceRowCount*13,targetChecksum:targetRowCount*13,reason:'RowCountMismatch',sourceHashChecksum:null,targetHashChecksum:null});
const inspect=tables.map((row,i)=>({
  tableName:row.name,fromDay:'2026-12-06',toDay:today,checkedAtUtc:at('10:28:00'),succeeded:true,errorMessage:null,
  mismatches:i?[]:[discrepancy('2026-12-11',12840,12793),discrepancy('2026-12-10',9849,9848)],
  healedPartitions:i?[]:['2026-12-10']
}));
inspect.push({...inspect[0],checkedAtUtc:at('09:58:00'),mismatches:[],healedPartitions:[]});
const tasks=[
  {taskId:'demo-running',action:'sync-inc',target:'wms_inventory_log',status:'Running',startedAtUtc:new Date(Date.now()-29000).toISOString(),finishedAtUtc:null,summary:null,errorMessage:null},
  {taskId:'demo-inspect',action:'inspect-heal',target:'mes_work_order',status:'Succeeded',startedAtUtc:at('10:27:58'),finishedAtUtc:at('10:28:00'),summary:english?'2 mismatched partitions, 1 repaired.':'2 个差异分区，已修复 1 个。',errorMessage:null},
  {taskId:'demo-failed',action:'sync-inc',target:'mes_work_order',status:'Failed',startedAtUtc:at('10:18:00'),finishedAtUtc:at('10:18:08'),summary:null,errorMessage:'Doris HTTP timeout · retry limit reached'}
];
const heartbeat=()=>({status:'Healthy',code:'watchdog_healthy',detail:'PID=1716, cycles=386',pid:1716,machineName:'sync-demo',state:'Running',cycleCount:386,consecutiveFailures:0,lastBeatUtc:new Date(Date.now()-5000).toISOString(),lastError:null,watchdogAlertCount:0,watchdogActiveIncident:false,watchdogFirstDetectedUtc:null});
function overview(){
  return {projectName:appName,defaultLanguage:language,compiledSources:['Oracle','MySql'],dorisDatabase:db,dorisEndpoint:config.doris.feHttpEndpoints,
    tableCount:tables.length,wideTableCount:wides.length,sourceCount:2,watermarkCount:tables.filter(t=>t.watermark).length,
    recentLoadedRows:sync.slice(0,50).reduce((a,r)=>a+r.rowsLoaded,0),recentSyncFailures:sync.slice(0,50).filter(r=>!r.succeeded).length,
    recentMismatches:inspect.slice(0,50).reduce((a,r)=>a+r.mismatches.length,0),recentHealedPartitions:inspect.slice(0,50).reduce((a,r)=>a+r.healedPartitions.length,0),
    activeTaskCount:tasks.filter(t=>t.status==='Running').length,daemon:heartbeat()};
}
function describe(t){
  const columns=(t.columns.length?t.columns:['ID','CREATE_TIME','UPDATE_TIME','QTY','STATUS']).map(name=>{
    const [canonicalType,nativeType]=name.endsWith('TIME')?['DateTime','DATE']:name==='STATUS'?['String','VARCHAR2']:name==='QTY'?['Decimal','NUMBER']:['Int64','NUMBER'];
    return {name,canonicalType,nativeType,nullable:!t.primaryKeys.includes(name)&&t.partitionColumn!==name,precision:canonicalType==='Decimal'?18:null,scale:canonicalType==='Decimal'?4:null,maxLength:name==='STATUS'?32:null,isPrimaryKey:t.primaryKeys.includes(name)};
  });
  const keys=[...new Set([...t.primaryKeys,t.partitionColumn].filter(Boolean))];
  const defs=columns.map(c=>'    '+c.name+' '+({String:'VARCHAR(32)',Int64:'BIGINT',Decimal:'DECIMAL(18,4)',DateTime:'DATETIME(6)'})[c.canonicalType]+(c.nullable?' NULL':' NOT NULL'));
  return {schema:{schemaName:t.sourceSchema,tableName:t.sourceTable,columns,fingerprint:f},
    dorisDdl:'CREATE TABLE IF NOT EXISTS '+db+'.'+t.targetTable+' (\n'+defs.join(',\n')+'\n)\nUNIQUE KEY('+keys.join(', ')+')\n'+(t.partitionColumn?"AUTO PARTITION BY RANGE (date_trunc("+t.partitionColumn+", 'day')) ()\n":'')+'DISTRIBUTED BY HASH('+keys[0]+') BUCKETS AUTO;'
  };
}
function preview(r,wide,n){
  const names=wide?(r.kind==='AsyncMv'?['CREATE_DAY','ORDER_ID','PRODUCT_NAME','QTY','STATUS']:['SHIP_DAY','QTY']):describe(r).schema.columns.map(c=>c.name);
  const rows=Array.from({length:Math.min(20,n)},(_,i)=>{
    const vals=names.map(col=>col.endsWith('DAY')?'2026-12-11':col.endsWith('TIME')?'2026-12-11 10:20:'+String(i).padStart(2,'0'):
      col==='PRODUCT_NAME'?productNames[i%productNames.length]:col==='QTY'?100+i*3:col==='STATUS'?['DONE','RUNNING',null,'A&B'][i%4]:col==='LINE_ID'?i%6+1:col==='PRODUCT_ID'?1200+i:970053+i);
    return wide?vals:{rowNumber:i+1,rawValues:vals,encodedPayload:vals.join('\x01')+'\x010\x02'};
  });
  return {tableName:r.name,wideTableName:r.name,columns:names,rows,schemaFingerprint:f};
}
function list(wide,query){
  return (wide?wides:tables).map(r=>wide?
    {...r,latestRun:wideHistory.find(x=>equals(x.wideTableName,r.name))??null,dorisStatus:query.get('includeDorisStatus')==='true'?mvStatus().find(x=>x.name===r.name):null}:
    {...r,latestSync:sync.find(x=>equals(x.tableName,r.name))??null,latestInspection:inspect.find(x=>equals(x.tableName,r.name))??null});
}
function logs(q){
  const role=q.get('source')||'main',source=role==='main'?'lethewake':'lethewake-'+role;
  const lines=Array.from({length:80},(_,i)=>{
    const stage=role==='web'?'GET /api/tables · 200':role==='watchdog'?'PID=1716 healthy':'sync-inc '+seed[i%6][0]+' · loaded='+seed[i%6][3];
    return '2026-12-12 10:'+String(10+Math.floor(i/6)).padStart(2,'0')+':00 '+(i===49?'[ERROR] mes_work_order · Doris HTTP timeout':i===73?'[WARN] mes_work_order · 2 mismatches':'[INFO] '+stage);
  }).filter(l=>(q.get('level')!=='error'||l.includes('[ERROR]'))&&l.toLowerCase().includes((q.get('search')||'').toLowerCase())).slice(-Number(q.get('lines')||250));
  return {source,logDirectory:config.logging.logDirectory,totalLines:lines.length,lines};
}
const contentType={'.html':'text/html; charset=utf-8','.css':'text/css; charset=utf-8','.js':'text/javascript; charset=utf-8','.svg':'image/svg+xml','.json':'application/json','.png':'image/png','.woff2':'font/woff2'};
const server=http.createServer(async(req,res)=>{
  if (req.method !== 'GET') { res.writeHead(405).end(); return; }
  const url=new URL(req.url,'http://127.0.0.1');
  const path=url.pathname,q=url.searchParams,m=req.method;
  res.setHeader('Cache-Control','no-store');
  const reply=(data,code=200)=>{
    res.writeHead(code,{'Content-Type':'application/json; charset=utf-8'});
    res.end(JSON.stringify(data));
  };
  const missing=()=>reply({error:'Fixture endpoint not found'},404);
  try{
    if(!path.startsWith('/api/')){
      const file=resolve(site,path==='/'?'index.html':decodeURIComponent(path.slice(1)));
      const type=contentType[extname(file)];
      if(!file.startsWith(site)||!type)return missing();
      const buf=await readFile(file);
      res.writeHead(200,{'Content-Type':type});res.end(buf);return;
    }
    if(m==='GET'&&['/api/i18n/zh-CN','/api/i18n/en-US'].includes(path)){
      const langs=await fetch(new URL(path,origin),{redirect:'error',signal:AbortSignal.timeout(10000)});
      return reply(await langs.json(),langs.status);
    }
    if(m==='GET'){
      if(path==='/api/overview')return reply(overview());
      if(path==='/api/config/sanitized')return reply(config);
      if(path==='/api/tasks')return reply(tasks.slice(0,30));
      if(path==='/api/logs')return reply(logs(q));
      if(path==='/api/wide-tables/doris-status')return reply({database:db,items:mvStatus()});
      const histories={'/api/history/sync':sync,'/api/history/inspect':inspect,'/api/history/wide-tables':wideHistory};
      if(histories[path]){
        const target=q.get('table')||q.get('name');
        return reply(histories[path].filter(r=>(!target||equals(r.tableName??r.wideTableName,target))&&(q.get('onlyFailed')!=='true'||!r.succeeded)&&(q.get('onlyMismatch')!=='true'||!r.succeeded||r.mismatches?.length)).slice(0,Number(q.get('limit')||50)));
      }
    }
    const match=path.match(/^\/api\/(tables|wide-tables)(?:\/([^/]+)(?:\/([^/]+)(?:\/([^/]+))?)?)?$/);
    if(!match)return missing();
    const wide=match[1]==='wide-tables',name=decodeURIComponent(match[2]||''),op=match[3];
    const store=wide?wides:tables;
    const row=store.find(r=>equals(r.name,name));
    if(m==='GET'&&!name)return reply(list(wide,q));
    if(name&&!row)return missing();
    if(m==='GET'&&op==='preview')return reply(preview(row,wide,Number(q.get('limit')||20)));
    if(m==='GET'&&!wide&&op==='describe')return reply(describe(row));
    return missing();
  }catch(err){
    return reply({error:err.message},err.code==='ENOENT'?404:400);
  }
});
server.listen(0,'127.0.0.1',()=>{
  console.log('Web fixture http://127.0.0.1:'+server.address().port+'/ PID='+process.pid);
});
