// Opt-in live mouse input. Run via Probe-RcProcesses.ps1 with -ReleaseDir (old),
// -LiveUpgradeDir (new), -ExpectedExportPath (same inventory) and -Calculator.
// All deletion checks target synthetic owners in a disposable Chromium context.
import assert from 'node:assert/strict'
import {createHash} from 'node:crypto'
import fs from 'node:fs'
import path from 'node:path'
import {isDeepStrictEqual} from 'node:util'
import {openIsolated} from './probe-rc-browser.mjs'

const [base, calculator, dir, upgradeManifest, expectedPath] = process.argv.slice(2)
const candidate = path.dirname(upgradeManifest)
const read = file => JSON.parse(fs.readFileSync(file,'utf8').replace(/^\uFEFF/,''))
const hash = file => createHash('sha256').update(fs.readFileSync(file)).digest('hex')
assert.match(base, /^http:\/\/127\.0\.0\.1:\d+$/)
assert.equal(fs.readFileSync(path.join(dir,'address.txt'),'utf8'), base)
const manifestPath = path.join(dir,'manifest.json')
const old = read(manifestPath)
const next = read(upgradeManifest)
assert.equal(path.basename(upgradeManifest), 'scanner-manifest-'+next.scannerVersion+'.json')
assert.equal(next.scannerVersion, {'1.0.54':'2.0.1','2.0.1':'2.0.2'}[old.scannerVersion])
assert.ok(next.scannerVersion)
assert.equal(next.schemaVersion,3)
assert.deepEqual(next.packages.map(p=>p.id).sort(),['win-x64-fdd','win-x64-self-contained'])
const expected = read(expectedPath)
assert.ok(Array.isArray(expected) && expected.length > 30 && expected.every((d,i)=>d.序号===i+1))
const upgrade = path.join(dir,'upgrade')
fs.mkdirSync(upgrade)
for (const pkg of next.packages) {
  const name = 'ZZZ-Scanner.Next-'+pkg.id+'.zip'
  const dest = path.join(upgrade,name)
  fs.copyFileSync(path.join(candidate,name),dest,fs.constants.COPYFILE_EXCL)
  assert.equal(fs.statSync(dest).size,pkg.size)
  assert.equal(hash(dest),pkg.sha256.toLowerCase())
  pkg.packageUrls = ['./upgrade/'+name]
}
const {browser,page,sources,reloadInventory} = await openIsolated(calculator,'http://127.0.0.1:8787')
const report = {sources,reference:hash(expectedPath),versions:[],runs:[],passed:false}
const save = () => fs.writeFileSync(path.join(dir,'upgrade-live.json'),JSON.stringify(report,null,2))
const owned = (db, owner='default') => db.discs.filter(d=>d.owner===owner)
// The stream counts positions. The calculator merges scanner records with
// identical stats regardless of substat order. Derive the expected groups
// directly from the reference, independently of the calculator's import code.
function contentKey({序号,副属性,...disc}) {
  return JSON.stringify({...disc,副属性:副属性.map(stat=>JSON.stringify(stat)).sort()})
}
function verifySaved(discs, reference, label) {
  const keys = new Set(reference.map(contentKey))
  assert.equal(discs.length,keys.size,label+' unique count')
  assert.equal(new Set(discs.map(d=>d.id)).size,discs.length,label+' unique ids')
  for (const {raw} of discs) {
    assert.ok(isDeepStrictEqual(raw,reference[raw.序号-1]),label+' unrecognized item '+raw.序号)
    assert.ok(keys.delete(contentKey(raw)),label+' unexpected repeat '+raw.序号)
  }
  assert.equal(keys.size,0,label+' missing content')
}
function compare(actual, reference, label) {
  assert.equal(actual.length,reference.length,label+' count')
  const mismatch = actual.findIndex((v,i)=>!isDeepStrictEqual(v,reference[i]))
  assert.equal(mismatch,-1,label+' first mismatch at item '+(mismatch+1))
}

async function connect(manifest) {
  fs.writeFileSync(manifestPath,JSON.stringify(manifest))
  const info = await page.evaluate(async base=>{
    const res = await fetch(base+'/token',{method:'POST',headers:{'Content-Type':'application/json'},
      body:JSON.stringify({origin:location.origin})})
    const {token} = await res.json()
    if (!res.ok || !token) throw Error('Local handshake failed')
    await bridge._openWebSocket(base.replace('http','ws')+'/ws/'+encodeURIComponent(token),'helper')
    store.scanConnected = true
    store.scanHelperVersion = bridge.helperVersion
    store.scanHelperProtocolVersion = bridge.protocolVersion
    await bridge.ensureScanner()
    const receive = bridge._handleMessage.bind(bridge)
    bridge._handleMessage = msg=>{
      const cmd = bridge._envelopeCmd(msg)
      receive(msg)
      if (!window.trace) return
      if (cmd==='scan_item') {
        trace.items.push(bridge._envelopeData(msg))
        if (trace.cancel && trace.items.length===5) store.stopScan()
        if (trace.items.length%100===0) console.log('received '+trace.items.length)
      }
      if (cmd==='scan_stop_ack') trace.acks.push(bridge._envelopeData(msg)?.accepted)
      if (cmd==='scan_complete'||cmd==='scan_error') trace.terminals.push(cmd)
    }
    return {helper:bridge.helperVersion,protocol:bridge.protocolVersion,version:bridge.scannerVersion}
  },base)
  assert.equal(info.helper,'1.4.0')
  assert.equal(info.protocol,5)
  assert.equal(info.version,manifest.scannerVersion)
  const [version,id] = fs.readFileSync(path.join(dir,'profile/active-runtime.txt'),'utf8').trim().split('\t')
  assert.equal(version, info.version)
  const pkg = manifest.packages.find(p=>p.id===id)
  assert.ok(pkg)
  const dll = hash(path.join(dir,'profile/runtime',version,id,'ZZZ-Scanner.Next.dll'))
  assert.equal(dll,pkg.files.find(f=>f.path==='ZZZ-Scanner.Next.dll').sha256.toLowerCase())
  if (report.versions.length===1) assert.notEqual(dll,report.versions[0].dll)
  if (report.versions.length===2) assert.equal(dll,report.versions[0].dll)
  report.versions.push({...info,id,dll})
  console.log('ready',version,id)
  save()
}

async function scan(mode) {
  const limited = mode==='rollback'
  const cancel = mode==='cancel'
  const full = mode==='full'
  const before = await page.evaluate(()=>snapshot())
  const started = Date.now()
  await page.evaluate(async ({cancel,limited})=>{
    window.trace = {items:[],terminals:[],acks:[],cancel}
    store.scanMaxItems = limited ? 30 : 0
    store.scanStopAtNonLevel15 = false
    store.scanRemoveMissing = true
    await store.beginScanRequest()
    if (!store.scanDeleteConfirmation || store.scanActiveRequest) throw Error('Missing cleanup confirmation')
    await store.confirmScanStart()
    if (store.scanActiveRequest?.ownerId!=='default') throw Error('Scan did not start on the test owner')
  },{cancel,limited})
  await page.waitForFunction(()=>!store.scanActiveRequest&&!store.scanFinalizing&&!store.scanStartPending,
    null,{timeout:full?900000:120000})
  const {db,trace,raw,payload,requested,version,childVersion,merged,removed} = await page.evaluate(async()=>{
    const session = store.scanSession
    const raw = session?.raw ?? {}
    return {db:await snapshot(),trace:window.trace,payload:session?.payload ?? [],
      childVersion:raw.scanner?.appVersion,merged:session?.summary?.duplicateInImport,removed:session?.summary?.removed,
      requested:session?.requestedRemoveMissing,version:bridge.scannerVersion,
      raw:Object.fromEntries(['failed','taskComplete','traversalComplete','inventoryComplete',
        'eligibleForRemoveMissing','streamIncomplete','itemCount','resultDelivery'].map(k=>[k,raw[k]]))}
  })
  const result = {mode,version,childVersion,merged,removed,elapsedMs:Date.now()-started,count:payload.length,code:db.code,status:db.status,
    imported:db.imported,partial:db.partial,requested,acks:trace.acks,terminals:trace.terminals,raw,
    ownerCount:owned(db).length,otherCount:owned(db,'second').length}
  report.runs.push(result)
  console.log(JSON.stringify(result))
  save()
  assert.equal(version,limited?old.scannerVersion:next.scannerVersion)
  assert.equal(childVersion,version)
  assert.equal(requested,true)
  assert.equal(db.owner,'default')
  assert.equal(db.imported,true)
  assert.equal(db.partial,!full)
  assert.equal(trace.terminals.length,1)
  assert.deepEqual(trace.acks,cancel?[true]:[])
  assert.equal(raw.streamIncomplete,false)
  if (cancel) {
    assert.deepEqual(trace.terminals,['scan_error'])
    assert.equal(db.code,'scan_cancelled')
    assert.ok(payload.length>=5 && payload.length<expected.length)
  } else {
    assert.deepEqual(trace.terminals,['scan_complete'])
    assert.equal(raw.taskComplete,true)
    assert.equal(raw.failed,0)
    assert.equal(raw.itemCount,payload.length)
    assert.equal(raw.traversalComplete,full)
    assert.equal(raw.inventoryComplete,full)
    assert.equal(raw.eligibleForRemoveMissing,full)
    assert.equal(payload.length,limited?30:expected.length)
    if (limited) assert.equal(db.code,'item_limit_reached')
  }
  compare(trace.items,payload,mode+' wire order')
  compare(payload,expected.slice(0,payload.length),mode+' reference')
  assert.equal(merged,payload.length-new Set(payload.map(contentKey)).size)
  assert.equal(removed,full?1:0)
  compare(owned(db,'second'),owned(before,'second'),mode+' other owner')
  assert.equal(owned(db).length+owned(db,'second').length,db.discs.length)
  if (cancel) {
    const [seed] = owned(before)
    assert.deepEqual(owned(db).find(d=>d.id===seed.id),seed)
    verifySaved(owned(db).filter(d=>d.id!==seed.id),payload,'cancel retained')
  } else {
    assert.ok(!owned(db).some(d=>d.id===seedId),'stale test disc still present')
    verifySaved(owned(db),expected,mode+' persisted inventory')
    if (limited) compare(owned(db),owned(before),'rollback retained')
  }
  result.verified = true
  save()
  return db
}

async function reload(before) {
  await page.evaluate(()=>bridge.disconnect())
  await reloadInventory()
  const {db,loaded,account,current,state} = await page.evaluate(async()=>({db:await snapshot(),
    account:accountStore.currentOwnerId,current:store.store.currentOwnerId,state:accountStore.loadState,
    loaded:store.store.driveDiscs.map(d=>({owner:d.ownerId,id:d.id,name:d.setName,raw:d.raw}))}))
  assert.equal(db.owner,before.owner)
  assert.equal(account,db.owner)
  assert.equal(current,db.owner)
  assert.equal(state,'ready')
  compare(db.discs,before.discs,'reload IndexedDB')
  compare(loaded,owned(db,db.owner),'reload current owner view')
}

let seedId
try {
  await page.route(base+'/token',route=>route.continue())
  page.on('console',m=>{if (/^received \d+$/.test(m.text())) console.log(m.text())})
  const seed = await page.evaluate(()=>snapshot())
  assert.equal(owned(seed).length,1)
  assert.equal(owned(seed,'second').length,1)
  seedId = owned(seed)[0].id
  assert.ok(!expected.some(row=>contentKey(row)===contentKey(owned(seed)[0].raw)),'Test seed present in reference')
  await connect(old)
  await reload(seed)
  await connect(next)
  await scan('cancel')
  const full = await scan('full')
  await reload(full)
  report.fullReload = true
  await connect(old)
  const rollback = await scan('rollback')
  await reload(rollback)
  report.rollbackReload = true
  report.passed = true
} finally {
  save()
  await browser.close()
}
