// Run from scanner root with Node. The calculator is read-only. No browser or persistent database.
import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import { createRequire } from 'node:module'
import { createHash } from 'node:crypto'
import { runInNewContext } from 'node:vm'

const root = path.resolve(process.argv[2] || '../zzz_calculator')
const web = path.join(root, 'webapp')
const { buildSync } = createRequire(path.join(web, 'package.json'))('esbuild')
const bundle = buildSync({
  absWorkingDir: web, platform: 'browser', format: 'cjs', bundle: true, write: false, metafile: true,
  define: {
    __ZZZ_SCANNER_LAUNCHER_MIN_VERSION__: JSON.stringify(JSON.parse(fs.readFileSync(path.join(root,'config/scanner-manifest.json'))).launcherMinVersion),
    __ZZZ_SCANNER_VERSION__: JSON.stringify(JSON.parse(fs.readFileSync(path.join(root,'config/scanner-manifest.json'))).scannerVersion),
    'process.env.NODE_ENV': '"production"',
    'import.meta.env': '{}',
  },
  alias: { '@': './src', '@config': '../config', '@runtime': './src/runtime', '@core': '../core' },
  stdin: { resolveDir: web, contents: `
    export { useAccountStore } from './src/stores/account.ts'
    export { useInventoryStore } from './src/stores/inventory.ts'
    export { buildScannerImportPlan, createEmptyInventoryStore } from '../core/inventory-model.js'
    export { createPinia, setActivePinia } from 'pinia'
  ` },
})
for (const f of ['src/runtime/scanner-bridge.js','src/stores/inventory.ts','../core/inventory-model.js']) {
  assert.ok(bundle.metafile.inputs[f])
  console.log(f, createHash('sha256').update(fs.readFileSync(path.resolve(web,f))).digest('hex'))
}

const item = (名称, 序号 = 1) => ({ 序号, 名称, 槽位:1, 品质:'S', 等级:15, 最大等级:15,
  主属性:{生命值:2200}, 副属性:[{攻击力:'6%'},{暴击率:'4.8%'},{暴击伤害:'14.4%'},{异常精通:9}] })
const old = item('呼啸沙龙'), fresh = item('流光咏叹'), sentinel = item('混沌爵士')
const complete = { taskComplete:true, traversalComplete:true, partial:false, failed:0, status:'completed',
  completed:1, queued:1, itemCount:1, inventoryComplete:true, eligibleForRemoveMissing:true,
  terminationCode:null, resultDelivery:'stream-items-v1' }

function isolated(existing = sentinel, ready = {}) {
  const module = { exports:{} }, timers = new Map()
  class Socket {
    static OPEN = 1
    readyState = 1
    requests = []
    send(text) {
      const {cmd} = JSON.parse(text)
      this.requests.push(cmd)
      if (cmd === 'ensure_scanner' || cmd === 'scan_req') queueMicrotask(()=>this.emit('scanner_ready',ready))
    }
    close() { this.readyState = 3 }
    emit(cmd,data) { this.onmessage({data:JSON.stringify({cmd,data})}) }
  }
  const schedule = (fn, ms) => { timers.set(fn,ms); return fn }
  const cancel = fn => timers.delete(fn)
  const env = { module, console, WebSocket:Socket, setInterval:schedule, setTimeout:schedule,
    clearInterval:cancel, clearTimeout:cancel, location:{origin:'https://offline.invalid'},
    URL, URLSearchParams, TextEncoder, TextDecoder, structuredClone, crypto:globalThis.crypto }
  env.window = env
  runInNewContext(bundle.outputFiles[0].text, env, { filename:'isolated-calculator.js' })
  const { createPinia, setActivePinia, useAccountStore, useInventoryStore, createEmptyInventoryStore, buildScannerImportPlan } = module.exports
  setActivePinia(createPinia())
  const accountStore = useAccountStore()
  const store = useInventoryStore()
  const bridge = store.ensureScannerBridge()
  store.bindScannerEvents()
  let pending, planError
  for (const key of ['onError','onComplete']) {
    const handler = bridge[key]
    bridge[key] = payload => { pending = handler(payload) }
  }
  const db = createEmptyInventoryStore()
  db.owners.push({id:'second',label:'second'})
  const seed = buildScannerImportPlan(db,[existing],{ownerId:'second'}).nextStore
  assert.equal(seed.driveDiscs.length,1)
  const sentinelId = seed.driveDiscs[0].id
  const plans = []
  const drafts = []
  // Replace the DB read and persistence boundary. Retain request confirmation,
  // callback routing, stream assembly, terminal handling, draft creation and reconciliation.
  store.captureScanRequest = async () => Object.freeze({ ...store.scanPreferences(),
    ownerId:seed.currentOwnerId, removeMissing:store.scanRemoveMissing })

  store.createFrozenImportPlan = async draft => {
    try {
      const plan = buildScannerImportPlan(seed,draft.payload,{...draft.options,resolutions:draft.resolutions})
      assert.equal(plan.normalized.driveDiscs.length, draft.payload.length)
      drafts.push(JSON.stringify(draft.payload))
      plans.push({ owner:plan.ownerId, names:Array.from(draft.payload,x=>x.名称),
        cleanup:plan.preview.removeMissing, removed:plan.deletedDriveDiscIds.includes(sentinelId) })
      return plan
    } catch (e) { planError = e; throw e }
  }
  let failNextCommit = false
  store.commitFrozenImport = async plan => {
    if (failNextCommit) {
      failNextCommit = false
      throw new Error('transient commit failure')
    }
    return plan.summary
  }
  return {
    plans, drafts, store, accountStore, seed,
    failCommitOnce() { failNextCommit = true },
    async connect(helper = { protocolVersion: 5, version: '1.4.0', capabilities: ['ocr-scan', 'packet-capture'] }) {
      const ready = bridge._openWebSocket('ws://offline.invalid','helper')
      const socket = bridge._ws
      socket.emit('hello', helper)
      await ready
      store.scanConnected = true
      store.scanHelperVersion = bridge.helperVersion
      store.scanHelperProtocolVersion = bridge.protocolVersion
      return socket
    },
    async start(owner,cleanup) {
      seed.currentOwnerId = owner
      accountStore.loadState = 'ready'
      accountStore.summary = { currentOwnerId: owner, owners: seed.owners }
      store.scanStopAtNonLevel15 = false
      store.scanRemoveMissing = cleanup
      const before = bridge._ws.requests.length
      await store.beginScanRequest()
      if (cleanup) {
        assert.ok(store.scanDeleteConfirmation)
        await store.confirmScanStart()
      }
      assert.match(bridge._ws.requests.slice(before).join(','),/^(ensure_scanner,)+scan_req$/)
      assert.equal(store.scanActiveRequest.ownerId,owner)
    },
    async timeout(type,retained = false) {
      if (type === 'stop') {
        store.stopScan()
        bridge._ws.emit('scan_stop_ack',{accepted:true})
      }
      else bridge._lastHeartbeatAt -= 31000
      const fn = Array.from(timers).find(([,ms])=>ms===(type==='stop'?15000:1000))?.[0]
      assert.ok(fn)
      fn()
      await pending
      if (planError) throw planError
      assert.equal(bridge.scanning,false)
      assert.equal(store.scanActiveRequest,null)
      if (!retained) assert.equal(plans.length,0)
    },
    async drain() { await pending; if (planError) throw planError },
  }
}

let differences = 0
function record(id,expected,actual) {
  const matches = JSON.stringify(expected) === JSON.stringify(actual)
  if (!matches) differences++
  console.log(JSON.stringify({id,expected,actual,matches}))
}
for (const timer of ['stop','heartbeat']) {
  for (const mode of ['late','late-no-cleanup','old-item','busy-first','busy-last','reconnect','before','normal','short','switch','retry','legacy','modern-missing','missing-one']) {
    const h = isolated()
    const a = await h.connect()
    await h.start('default',false)
    if (mode === 'switch') {
      h.seed.currentOwnerId = 'second'
      h.accountStore.summary = { currentOwnerId: 'second', owners: h.seed.owners }
      a.emit('scan_item',old)
      a.emit('scan_complete',complete)
      await h.drain()
      record(timer+'-switch',[{owner:'default',names:[old.名称],cleanup:false,removed:false}],h.plans)
      continue
    }
    await h.timeout(timer)
    const oldTerminal = () => timer==='stop' ? a.emit('scan_error',{code:'scan_cancelled',phase:'scan'})
      : a.emit('scan_complete',complete)
    if (mode==='before') {
      a.emit('scan_item',old)
      oldTerminal()
      await h.drain()
    }
    // On fixed receivers the watchdog retires A. Keep emitting A events
    // through its original handler even after the close, like queued frames.
    const b = mode==='reconnect' || a.readyState !== 1 ? await h.connect() : a
    const cleanup = mode!=='late-no-cleanup'
    await h.start('second',cleanup)
    const busy = () => b.emit('scan_error',{code:'scan_busy',phase:'scan'})
    if (mode==='busy-first') { busy(); await h.drain() }
    const stale = !['before','normal','short','retry','legacy','modern-missing','missing-one'].includes(mode)
    if (stale) {
      a.emit('scan_progress',{visited:1,queued:1,completed:1,failed:0})
      a.emit('scan_item',old)
    }
    if (mode!=='old-item' && stale) oldTerminal()
    await h.drain()
    if (mode==='busy-last') busy()
    else if (mode!=='busy-first') {
      if (mode!=='old-item') b.emit('scan_item',fresh)
      const terminal = {...complete}
      if (mode==='modern-missing') terminal.scanner = {appVersion:'1.0.54'}
      if (mode==='legacy') terminal.scanner = {appVersion:'1.0.53'}
      if (mode==='missing-one') delete terminal.inventoryComplete
      if (mode==='legacy' || mode==='modern-missing') {
        delete terminal.inventoryComplete
        delete terminal.eligibleForRemoveMissing
      }
      if (mode==='short' || mode==='retry') Object.assign(terminal,{queued:2,completed:2,itemCount:2})
      if (mode==='retry') h.failCommitOnce()
      b.emit('scan_complete',terminal)
    }
    await h.drain()
    // B's own stream has no valid items for busy or old-item, otherwise only fresh.
    if (mode==='retry') {
      assert.equal(h.store.scanSession.imported, false)
      await h.store.importRetainedScan()
      assert.equal(h.store.scanSession.imported, true)
      await h.store.importRetainedScan() // already imported: must remain a no-op
    }
    const authorized = cleanup && !['short','retry','modern-missing','missing-one'].includes(mode)
    const expected = mode.startsWith('busy') || mode==='old-item' ? [] :
      [{owner:'second',names:[fresh.名称],cleanup:authorized,removed:authorized}]
    if (mode==='retry') expected.push(expected[0])
    record(timer+'-'+mode,expected,h.plans)
  }
}
for (const [version, reported, expected] of [
  ['1.0.54',{},false], ['1.0.54',{version:'1.0.53'},false],
  ['1.0.53',{version:'1.0.54'},false], ['1.0.53',{},true],
  ['2.0.1',{},false], ['2.0.1',{version:'1.0.53'},false],
  ['1.0.53',{version:'2.0.1'},false],
]) {
  const h = isolated(sentinel,{version})
  const socket = await h.connect()
  await h.start('second',true)
  socket.emit('scan_item',fresh)
  const terminal = {...complete,scanner:reported}
  delete terminal.inventoryComplete
  delete terminal.eligibleForRemoveMissing
  h.failCommitOnce()
  socket.emit('scan_complete',terminal)
  await h.drain()
  assert.equal(h.store.scanSession.imported, false)
  await h.store.importRetainedScan()
  assert.equal(h.store.scanSession.imported, true)
  await h.store.importRetainedScan()
  record('ready-'+version+'-'+(reported.version??'none'),[expected,expected],h.plans.map(p=>p.removed))
}
for (const delivery of ['stream','missing','mixed']) for (const indexes of [[2,1],[1,3],[1,2,2]]) {
  const h = isolated()
  const socket = await h.connect()
  await h.start('second',true)
  for (const i of indexes) socket.emit('scan_item',item(i===1?old.名称:fresh.名称,i))
  const committed = {...complete,queued:2,completed:2,itemCount:2}
  if (delivery==='missing') delete committed.resultDelivery
  if (delivery==='mixed') committed.items = [old,item('震星迪斯科',2)]
  socket.emit('scan_complete',committed)
  await h.drain()
  record(delivery+'-'+indexes.join('-'),[indexes[0]===2 && delivery!=='mixed'],h.plans.map(p=>p.removed))
}
// Helper has ended silently. Scanner heartbeats end with the scanner task.
// Trigger the browser watchdog both with and without a retained item.
for (const retained of [false,true]) {
  const h = isolated()
  const socket = await h.connect()
  await h.start('second',true)
  if (retained) socket.emit('scan_item',fresh)
  await h.timeout('heartbeat',retained)
  record('END-03-watchdog-'+retained,retained?[{owner:'second',names:[fresh.名称],cleanup:false,removed:false}]:[],h.plans)
}
if (process.argv[3] === '--navigation-202') {
  // A trial can finish visiting every cell without authorizing removal.
  // A verified positive control must still remove the in-scope sentinel.
  for (const cleanup of [false,true]) for (const mode of ['trial','limit','verified','lost','replayed']) {
    const h = isolated(sentinel, {version:'2.0.2'})
    const socket = await h.connect()
    await h.start('second',cleanup)
    const verified = mode !== 'trial' && mode !== 'limit'
    const terminal = {
      ...complete, scanner:{appVersion:'2.0.2'}, queued:2, completed:2, itemCount:2,
      partial:!verified, traversalComplete:mode !== 'limit', inventoryComplete:verified,
      eligibleForRemoveMissing:verified, terminationCode:mode === 'limit' ? 'item_limit_reached' : null,
    }
    socket.emit('scan_item',fresh)
    if (mode !== 'lost') socket.emit('scan_item',item(old.名称,2))
    if (mode === 'replayed') socket.emit('scan_item',fresh)
    socket.emit('scan_complete',terminal)
    await h.drain()
    const authorized = cleanup && mode === 'verified'
    record('nav202-'+mode+'-'+cleanup,
      [{owner:'second',cleanup:authorized,removed:authorized}],
      h.plans.map(({owner,cleanup,removed})=>({owner,cleanup,removed})))
  }
} else if (process.argv[3]) {
  const files = fs.readdirSync(process.argv[3]).filter(f=>/^(nav|cap)-.*\.json$/.test(f))
  const cases = { 'cap-AllS':4,'cap-AllA':3,'cap-Zero':4,'cap-SingleA':4,'cap-Tie':4,'cap-FalseA':4,
    'cap-PairLost':4,'cap-Lost':4,'cap-BlackLost':4,'cap-ShiftOnly':4,'cap-ShiftedEpoch':4,
    'nav-NAV-03-nine':45,'nav-NAV-03-seven':43,'nav-NAV-03-rebound':45,
    'nav-NAV-05-end':36,'nav-NAV-05-far':45,'nav-NAV-05-near':45 }
  assert.deepEqual(files.sort(),Object.keys(cases).map(k=>k+'.json').sort())
  const read = f => JSON.parse(fs.readFileSync(path.join(process.argv[3],f),'utf8').replace(/^\uFEFF/,''))
  for (const f of files.sort()) {
    const {items,terminal,expectedCount} = read(f)
    assert.equal(cases[f.slice(0,-5)],expectedCount)
    assert.ok(Number.isInteger(expectedCount) && terminal.completed===items.length, f)
    if (!items.length) {
      assert.equal(f,'cap-PairLost.json')
      assert.equal(terminal.status,'failed')
      assert.equal(terminal.eligibleForRemoveMissing,false)
    }
    const expectedSlots = f==='cap-AllA.json' ? [1,2,4] : [1,2,3,4]
    const missing = f.startsWith('cap-') ? expectedSlots.find(slot=>!items.some(d=>d.槽位===slot)) : undefined
    for (const cleanup of [false,true]) {
      let omitted = sentinel
      if (missing || expectedCount > items.length) {
        if (f.startsWith('cap-')) {
          omitted = read('cap-AllS.json').items.find(d=>d.槽位===missing)
        } else {
          const index = f.startsWith('nav-NAV-03') ? 44 : 37
          omitted = read('nav-NAV-03-nine.json').items[index-1]
          assert.equal(omitted.名称,index===44?'啄木鸟电音':'流光咏叹')
          assert.ok(!items.some(x=>x.名称===omitted.名称))
        }
      }
      assert.ok(omitted)
      const h = isolated(omitted)
      const socket = await h.connect()
      await h.start('second',cleanup)
      for (const disc of items) {
        socket.emit('scan_progress',{visited:disc.序号,completed:disc.序号})
        socket.emit('scan_item',disc)
      }
      if (terminal.status==='failed') socket.emit('scan_error',{code:terminal.terminationCode,phase:'scan'})
      else socket.emit('scan_complete',terminal)
      await h.drain()
      if (!items.length) {
        record(f+'-'+cleanup,[],h.plans)
        continue
      }
      assert.equal(h.plans.length,1,f)
      const actual = h.plans[0]
      assert.equal(actual.owner,'second')
      assert.equal(h.drafts[0],JSON.stringify(items))
      const authorized = cleanup && items.length===expectedCount && !missing
      record(f+'-'+cleanup, {cleanup:authorized,removed:authorized},{cleanup:actual.cleanup,removed:actual.removed})
    }
  }
}
console.log('import differences='+differences)
if (differences) process.exitCode=1
