// Node from scanner root. Loads Playwright and the calculator from the selected worktree.
// Never opens the user's browser profile. HTTP is fulfilled locally or blocked.
import {createServer} from 'node:http'
import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import { createRequire } from 'node:module'
import { fileURLToPath } from 'node:url'
import { createHash } from 'node:crypto'
import { spawnSync } from 'node:child_process'

const item = (名称, 序号 = 1) => ({序号,名称,槽位:1,品质:'S',等级:15,最大等级:15,
  主属性:{生命值:2200}, 副属性:[{攻击力:'6%'},{暴击率:'4.8%'},{暴击伤害:'14.4%'},{异常精通:9}]})
const seed = item('混沌爵士'), other = item('啄木鸟电音'), fresh = item('流光咏叹')
const digest = data => createHash('sha256').update(data).digest('hex')

function build(calculatorRoot) {
  const web = path.resolve(calculatorRoot,'webapp')
  const load = createRequire(path.join(web,'package.json'))
  const { chromium } = load('playwright')
  const manifest = JSON.parse(fs.readFileSync(path.resolve(web,'../config/scanner-manifest.json')))
  const bundle = load('esbuild').buildSync({
    absWorkingDir:web, platform:'browser', format:'iife', bundle:true, write:false, metafile:true,
    define:{__ZZZ_SCANNER_LAUNCHER_MIN_VERSION__:JSON.stringify(manifest.launcherMinVersion),
      __ZZZ_SCANNER_VERSION__:JSON.stringify(manifest.scannerVersion),
      'process.env.NODE_ENV':'"production"', 'import.meta.env':'{}'},
    alias:{'@':'./src','@config':'../config','@runtime':'./src/runtime','@core':'../core'},
    stdin:{resolveDir:web,contents:`
      import {useAccountStore} from './src/stores/account.ts'
      import {useInventoryStore} from './src/stores/inventory.ts'
      import {saveUserDriveDiscStore, switchAccount} from './src/runtime/local-store.js'
      import {buildScannerImportPlan, createEmptyInventoryStore} from '../core/inventory-model.js'
      import {createPinia,setActivePinia} from 'pinia'
      setActivePinia(createPinia())
      const accountStore = useAccountStore()
      const store = useInventoryStore()
      const bridge = store.ensureScannerBridge()
      store.bindScannerEvents()
      async function seedInventory({seed,other}) {
        const db = createEmptyInventoryStore()
        db.owners.push({id:'second',label:'second'})
        const first = buildScannerImportPlan(db,[seed],{ownerId:'default'}).nextStore
        const second = buildScannerImportPlan(first,[other],{ownerId:'second'}).nextStore
        second.currentOwnerId = 'default'
        await saveUserDriveDiscStore(second)
        await accountStore.load()
        await store.load()
      }
      async function snapshot() {
        // Read directly through a new IDB connection, bypassing the reactive store and its cache.
        const read = req => new Promise((resolve,reject)=>{
          req.onsuccess=()=>resolve(req.result)
          req.onerror=()=>reject(req.error)
        })
        const db = await read(indexedDB.open('zzz-calculator-user-store'))
        try {
          const data = await read(db.transaction('state').objectStore('state').get('userDriveDiscStore'))
          const discs = data.driveDiscs.map(d=>({owner:d.ownerId,id:d.id,name:d.setName,raw:d.raw}))
          return {owner:data.currentOwnerId,discs,status:store.scanStatus,partial:store.scanSession?.partial,
            imported:store.scanSession?.imported,code:store.scanSession?.terminalCode,
            retained:store.scanSession?.payload?.length}
        } finally { db.close() }
      }
      Object.assign(window,{accountStore,store,bridge,snapshot,seedInventory,switchAccount})
    `},
  })
  const sources = {}
  for (const f of ['src/runtime/scanner-bridge.js','src/stores/inventory.ts','../core/inventory-model.js',
    'src/runtime/local-store.js','src/runtime/drive-disc-import-transaction.ts']) {
    assert.ok(bundle.metafile.inputs[f],f)
    sources[f]=digest(fs.readFileSync(path.resolve(web,f)))
  }
  return {chromium,code:bundle.outputFiles[0].text,sources}
}

// Chromium needs a real loopback origin for local network permission checks,
// including when reconnecting to the Helper after a page reload.
const liveOrigin = 'http://127.0.0.1:8787'
async function withLoopback(navigate) {
  const server = createServer((req,res)=>res.end('<!doctype html><meta charset=utf-8>'))
  await new Promise((ok,fail)=>server.once('error',fail).listen(8787,'127.0.0.1',ok))
  try { await navigate() } finally { server.close() }
}

async function createPage(browser,code,origin,initial) {
  const page = await browser.newPage({serviceWorkers:'block'})
  if (origin === liveOrigin) {
    await page.route('**/*',route=>route.request().url()===origin+'/'?route.continue():route.abort())
    await withLoopback(()=>page.goto(origin+'/'))
  } else {
    await page.route('**/*', route=>route.request().url()===origin+'/'
      ? route.fulfill({contentType:'text/html',body:'<!doctype html><meta charset=utf-8>'}) : route.abort())
    await page.goto(origin+'/')
  }
  await page.addScriptTag({content:code})
  await page.evaluate(data=>seedInventory(data),{seed:initial,other})
  return page
}

export async function openIsolated(calculatorRoot,origin='http://127.0.0.1:4173') {
  const {chromium,code,sources} = build(calculatorRoot)
  const browser = await chromium.launch({headless:true})
  try {
    const page = await createPage(browser,code,origin,seed)
    // Reload the same origin and storage without reseeding the test inventory.
    async function reloadInventory() {
      if (origin === liveOrigin) await withLoopback(()=>page.reload())
      else await page.reload()
      await page.addScriptTag({content:code})
      await page.evaluate(async()=>{ await accountStore.load(); await store.load() })
    }
    return {browser,page,sources,reloadInventory}
  } catch(e) {
    await browser.close()
    throw e
  }
}

async function playCase(page, scenario) {
  return page.evaluate(async ({mode,items,terminal,cleanup,old})=>{
    // Mimic only the transport, not the bridge, owner selection, import policy or persistence.
    class Socket {
      static OPEN = 1
      readyState = 1
      requests = []
      send(text) {
        const {cmd} = JSON.parse(text)
        this.requests.push(cmd)
        if (cmd==='ensure_scanner' || cmd==='scan_req')
          queueMicrotask(()=>this.emit('scanner_ready',{version:mode==='legacy'?'1.0.53':mode==='modern-201'?'2.0.1':'1.0.54'}))
      }
      close() { this.readyState = 3 }
      emit(cmd,data) { this.onmessage({data:JSON.stringify({cmd,data})}) }
    }
    window.WebSocket = Socket
    const before = await snapshot()
    const dispatch = []
    const watchdogs = new Map()
    for (const key of ['setInterval','setTimeout']) {
      const timer = window[key].bind(window)
      window[key] = (fn,ms,...args)=>{
        const handle = timer(fn,ms,...args)
        if (ms===15000 || ms===1000) watchdogs.set(handle,fn)
        return handle
      }
    }
    let pending
    for (const key of ['onError','onComplete','onDisconnect']) {
      const handler = bridge[key]
      bridge[key] = payload=>{
        dispatch.push(key)
        pending = handler(payload)
        return pending
      }
    }
    async function start(remove) {
      const ready = bridge._openWebSocket('ws://127.0.0.1:1','helper')
      const ws = bridge._ws
      ws.emit('hello',{protocolVersion:5,version:'1.4.0',capabilities:['ocr-scan','packet-capture']})
      await ready
      store.scanConnected = true
      store.scanHelperVersion = bridge.helperVersion
      store.scanHelperProtocolVersion = bridge.protocolVersion
      store.scanStopAtNonLevel15 = false
      store.scanRemoveMissing = remove
      await store.beginScanRequest()
      if (remove) {
        if (!store.scanDeleteConfirmation) throw new Error('Missing confirmation')
        await store.confirmScanStart()
      }
      if (store.scanActiveRequest?.ownerId!=='default'||ws.requests.at(-1)!=='scan_req')
        throw new Error('Missing request')
      return ws
    }
    const stop = (ws,accepted)=>{
      store.stopScan()
      if (ws.requests.at(-1)!=='scan_stop') throw new Error('Missing stop')
      ws.emit('scan_stop_ack',{accepted})
    }
    let ws = await start(cleanup)
    if (mode==='late-stop'||mode==='late-heartbeat') {
      if (mode==='late-stop') {
        stop(ws,true)
        watchdogs.get(bridge._stopTimer)()
      } else {
        bridge._lastHeartbeatAt -= 31000
        watchdogs.get(bridge._heartbeatTimer)()
      }
      await pending
      if (ws.readyState!==3 || store.scanActiveRequest || store.scanFinalizing)
        throw new Error('Expired socket or request still active')
      const stale = ws
      ws = await start(cleanup)
      stale.emit('scan_item',old)
      stale.emit('scan_complete',terminal)
    }
    if (mode==='switch') {
      await switchAccount('second')
      await accountStore.load()
    }
    if (mode!=='array-only') for (const disc of items) ws.emit('scan_item',disc)
    if (mode==='disconnect') ws.onclose()
    else if (mode==='heartbeat') {
      bridge._lastHeartbeatAt -= 31000
      watchdogs.get(bridge._heartbeatTimer)()
    } else if (mode==='cancel') {
      stop(ws,true)
      ws.emit('scan_error',{phase:'scan',code:'scan_cancelled'})
      ws.emit('scan_complete',terminal)
    } else {
      if (mode==='reject-stop') stop(ws,false)
      if (terminal.status==='failed') ws.emit('scan_error',{phase:'scan',code:terminal.terminationCode})
      else ws.emit('scan_complete',terminal)
      if (mode==='duplicate') ws.emit('scan_complete',terminal)
    }
    await pending
    if (store.scanActiveRequest || store.scanFinalizing) throw new Error('Terminal not settled')
    const after = await snapshot()
    if (mode==='retry' || mode==='duplicate' || mode==='switch') await store.importRetainedScan()
    return {before,after,retried:await snapshot(),dispatch}
  },{...scenario,old:item('呼啸沙龙')})
}

function envelope(count) {
  return {status:'completed',completed:count,queued:count,itemCount:count,failed:0,
    partial:false,taskComplete:true,traversalComplete:true,inventoryComplete:true,
    eligibleForRemoveMissing:count>0,resultDelivery:'stream-items-v1'}
}

function scenarios(results) {
  const cases = []
  function add(id,mode,items=[fresh],terminal=envelope(items.length),complete=true,expectedItems=items) {
    cases.push({id,mode,items,terminal,complete,expectedItems})
  }
  add('S14-short','short',[fresh],envelope(2),false)
  add('S14-gap','gap',[fresh,item('震星迪斯科',3)],envelope(2),false)
  for (const [label,invalid] of [['index',{序号:1}],['rarity',{...fresh,品质:'A'}]]) {
    add('S14-'+label,'bad-row',[invalid],envelope(1),false,[])
    add('S14-mixed-'+label,'bad-row',[fresh,{...invalid,序号:2}],envelope(2),false,[fresh])
  }
  add('S18-contradiction','array-only',[fresh],{...envelope(1),items:[fresh]},false)
  const zero = {...fresh,等级:0,主属性:{生命值:550},副属性:[{攻击力:19},{穿透值:9},{异常精通:9}]}
  add('S14-three-substats','normal',[zero])
  for (let n=0;n<3;n++) {
    add('S14-substats-'+n,'bad-row',[{...zero,副属性:zero.副属性.slice(0,n)}],envelope(1),false,[])
  }
  add('S14-unknown-main','bad-row',[{...zero,主属性:{未知:550}}],envelope(1),false,[])
  for(const [label,fields] of [
    ['wrong-slot',{主属性:{攻击力:316}}],
    ['wrong-unit',{主属性:{生命值:'2200%'}}],
    ['wrong-level',{等级:0}],
    ['wrong-rolls',{副属性:[...zero.副属性,{暴击率:'2400%'}]}],
    ['wrong-sub',{副属性:[...zero.副属性,{穿透率:'3%'}]}],
  ]) add('S14-'+label,'bad-row',[{...fresh,...fields}],envelope(1),false,[])
  add('S14-short-visit','normal',[fresh],{...envelope(1),visited:0},false)
  add('S18-invalid-array','normal',[fresh],{...envelope(1),items:'invalid'},false)
  add('S14-unknown-sub','bad-row',[{...zero,副属性:[...zero.副属性,{未知:9}]}],envelope(1),false,[])
  add('S14-repeat','bad-row',[{...zero,副属性:[...zero.副属性,{攻击力:38}]}],envelope(1),false,[])
  add('S14-repeat-normalized','bad-row',[{...zero,副属性:[...zero.副属性,{' 攻击力 ':38}]}],envelope(1),false,[])
  add('S14-flat-percent','normal',[{...zero,副属性:[...zero.副属性,{攻击力:'3%'}]}])
  const legacy = {...envelope(1),resultDelivery:'legacy-items',items:[fresh]}
  add('S18-legacy-array','array-only',[fresh],legacy)
  add('S18-malformed-then-array','bad-row',[[]],legacy,false,[fresh])
  add('S18-unknown-delivery','normal',[fresh],{...envelope(1),resultDelivery:'unsupported'},false)
  add('S18-stream-empty-array','normal',[fresh],{...envelope(1),items:[]},false)
  add('S18-stream-legacy','normal',[fresh],{...legacy,items:[item('呼啸沙龙')]},false)
  add('S15','disconnect',[fresh],null,false)
  add('S16','retry',[fresh],envelope(2),false)
  add('S17','switch')
  for (const mode of ['legacy','modern','modern-201']) {
    const terminal = envelope(1)
    delete terminal.inventoryComplete
    delete terminal.eligibleForRemoveMissing
    add('S18-'+mode,mode,[fresh],terminal,mode==='legacy')
  }
  add('S19','empty',[])
  add('S20','duplicate')
  add('END-02-cancel','cancel',[fresh],envelope(1),false)
  add('END-02-reject','reject-stop')
  add('END-03','heartbeat',[fresh],null,false)
  add('END-04-stop','late-stop')
  add('END-04-heartbeat','late-heartbeat')
  const counts = {'cap-AllS':4,'cap-AllA':3,'cap-Zero':4,'cap-SingleA':4,'cap-Tie':4,'cap-FalseA':4,
    'cap-PairLost':4,'cap-Lost':4,'cap-BlackLost':4,'cap-ShiftOnly':4,'cap-ShiftedEpoch':4,
    'nav-NAV-03-nine':45,'nav-NAV-03-seven':43,'nav-NAV-03-rebound':45,
    'nav-NAV-05-end':36,'nav-NAV-05-far':45,'nav-NAV-05-near':45}
  for (const [id,count] of Object.entries(counts)) {
    const file = fs.readFileSync(path.join(results,id+'.json'))
    const {items,terminal,expectedCount} = JSON.parse(file.toString().replace(/^\uFEFF/,''))
    assert.equal(count,expectedCount)
    add(id,'fixture',items,terminal,items.length===count)
    cases.at(-1).source = digest(file)
  }
  return cases
}

// Exercise the candidate recovery command. An unfinished trailing fragment
// may be ignored, but a complete malformed line invalidates the journal.
function recover(scanner,dir) {
  const row = JSON.stringify(fresh)
  const snapshot = JSON.stringify([fresh])
  const cases = [
    ['unfinished', row+'\n{', '[', 'verified-items.jsonl'],
    ['fallback', row+'\n{\n', snapshot, 'checkpoint.partial.json'],
    ['conflict', JSON.stringify(seed)+'\n{\n', snapshot, null],
    ['both-invalid', '{\n', '[', null],
  ]
  const results = []
  for (const [id,journal,data,source] of cases) {
    const folder = path.join(dir,'X13-'+id)
    fs.mkdirSync(folder)
    const logFile = path.join(folder,'verified-items.jsonl')
    const snapFile = path.join(folder,'checkpoint.partial.json')
    fs.writeFileSync(logFile,journal)
    fs.writeFileSync(snapFile,data)
    const proc = spawnSync('dotnet',[scanner,'--recover-scan',folder],
      {encoding:'utf8',windowsHide:true,timeout:15000})
    assert.equal(proc.status,source?0:1,id+' '+proc.stderr)
    const output = path.join(folder,'export.recovered.partial.json')
    assert.equal(fs.existsSync(output),Boolean(source))
    assert.equal(fs.readFileSync(logFile,'utf8'),journal)
    assert.equal(fs.readFileSync(snapFile,'utf8'),data)
    if (source) {
      assert.ok(proc.stdout.includes('recovery_source='+source))
      assert.deepEqual(JSON.parse(fs.readFileSync(output,'utf8').replace(/^\uFEFF/,'')),[fresh])
    }
    results.push({id,exitCode:proc.status,source,hash:source?digest(fs.readFileSync(output)):null})
  }
  return results
}

function verify(scenario,observation) {
  const {before,after,retried,dispatch} = observation
  const {expectedItems:items,mode,complete,cleanup} = scenario
  const authorized = cleanup && complete && items.length>0
  const expected = authorized ? items : [...items,seed]
  const ordered = rows=>[...rows].sort((a,b)=>a.序号-b.序号 || a.名称.localeCompare(b.名称))
  assert.equal(dispatch.length,mode.startsWith('late-')?2:1)
  assert.equal(before.discs.length,2)
  assert.equal(after.owner,mode==='switch'?'second':'default')
  assert.equal(after.partial,!complete)
  assert.equal(after.imported,items.length>0)
  assert.equal(after.retained,items.length)
  assert.deepEqual(after.discs.filter(d=>d.owner==='second'),before.discs.filter(d=>d.owner==='second'))
  assert.deepEqual(ordered(after.discs.filter(d=>d.owner==='default').map(d=>d.raw)),ordered(expected))
  assert.equal(after.discs.some(d=>d.id===before.discs.find(d=>d.owner==='default').id),!authorized)
  assert.equal(after.discs.length,expected.length+1)
  assert.deepEqual(retried.discs,after.discs)
  assert.equal(retried.owner,after.owner)
}

async function run() {
  const [calculator,results,dir,scanner] = process.argv.slice(2)
  if (!scanner) throw new Error('Expected calculator root, fixture results, new output directory, candidate DLL')
  const {chromium,code,sources} = build(calculator)
  const cases = scenarios(results)
  fs.mkdirSync(dir)
  const recovery = recover(scanner,dir)
  const text = fs.readFileSync(path.join(dir,'X13-fallback/export.recovered.partial.json'),'utf8').replace(/^\uFEFF/,'')
  cases.push({id:'X13-partial',mode:'retry',complete:false,items:JSON.parse(text),expectedItems:[fresh],
    terminal:{...envelope(1),partial:true,inventoryComplete:false,eligibleForRemoveMissing:false}})
  const browser = await chromium.launch({headless:true})
  try {
    const report = {browser:browser.version(),sources,scanner:digest(fs.readFileSync(scanner)),recovery,rows:[]}
    const origin = 'http://127.0.0.1:4173'
    // Pasting plain JSON loses filename and coverage metadata. Check the default
    // non-destructive manual import separately from simulated online delivery.
    const manual = await createPage(browser,code,origin,seed)
    report.manual = await manual.evaluate(async text=>{
      const before = await snapshot()
      await store.previewImportText(text)
      await store.confirmImportPreview()
      return {before,after:await snapshot()}
    },text)
    await manual.close()
    const {before,after} = report.manual
    assert.equal(after.discs.length,3)
    for (const disc of before.discs) assert.deepEqual(after.discs.find(d=>d.id===disc.id),disc)
    const added = after.discs.find(d=>d.name===fresh.名称)
    assert.equal(added.owner,'default')
    assert.deepEqual(added.raw,fresh)
    for (const scenario of cases) for (const cleanup of [true,false]) {
      const page = await createPage(browser,code,origin,seed)
      const row = {id:scenario.id,source:scenario.source,cleanup}
      try {
        const input = {...scenario,cleanup}
        row.observation = await playCase(page,input)
        verify(input,row.observation)
        row.pass = true
      } catch(e) {
        row.pass = false
        row.reason = String(e)
        console.error(row.id,cleanup,row.reason.slice(0,160))
      } finally {
        report.rows.push(row)
        await page.close()
      }
    }
    fs.writeFileSync(path.join(dir,'report.json'),JSON.stringify(report,null,2))
    const failed = report.rows.filter(r=>!r.pass)
    console.log(report.rows.length,'cases,',failed.length,'failures')
    if (failed.length) process.exitCode=1
  } finally { await browser.close() }
}

if (path.resolve(process.argv[1]??'')===fileURLToPath(import.meta.url)) await run()
