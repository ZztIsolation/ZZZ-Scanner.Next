// Live inventory only. Use Probe-RcProcesses.ps1 -BrowserScript Tests/probe-rc-live.mjs
// Starts two mouse-driven scans, first cancelled, second limited to 30 items.
import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import {openIsolated} from './probe-rc-browser.mjs'

const [base,calculator,dir] = process.argv.slice(2)
assert.match(base,/^http:\/\/127\.0\.0\.1:\d+$/)
assert.equal(fs.readFileSync(path.join(dir,'address.txt'),'utf8'),base)
const origin = 'http://127.0.0.1:8787'
const {page,browser,sources} = await openIsolated(calculator,origin)
const report = {sources,runs:[]}
try {
  await page.route(base+'/token',route=>route.continue())
  page.on('console',m=>{if(m.type()==='error') console.error(m.text().replace(/\/ws\/[^\s']+/g,'/ws/…').slice(0,170))})
  report.helper = await page.evaluate(async base=>{
    const response = await fetch(base+'/token',{method:'POST',headers:{'Content-Type':'application/json'},
      body:JSON.stringify({origin:location.origin})})
    const {token} = await response.json()
    if (!response.ok || !token) throw Error('No local handshake')
    await bridge._openWebSocket(base.replace('http','ws')+'/ws/'+encodeURIComponent(token),'helper')
    store.scanConnected=true
    store.scanHelperVersion=bridge.helperVersion
    store.scanHelperProtocolVersion=bridge.protocolVersion
    window.events=[]
    const receive=bridge._handleMessage.bind(bridge)
    bridge._handleMessage = msg=>{
      const cmd=bridge._envelopeCmd(msg)
      if(cmd.startsWith('scan_')) window.events.push(cmd)
      receive(msg)
      if(cmd==='scan_item' && window.cancelOnFive && bridge._scanItems.size===5) {
        window.cancelOnFive=false
        store.stopScan()
      }
    }
    return [bridge.helperVersion,bridge.protocolVersion]
  },base)
  const before=await page.evaluate(()=>snapshot())
  for(const cancel of [true,false]) {
    await page.evaluate(async cancel=>{
      window.cancelOnFive=cancel
      window.events=[]
      store.scanMaxItems=30
      store.scanRemoveMissing=false
      store.scanStopAtNonLevel15=false
      await store.beginScanRequest()
    },cancel)
    await page.waitForFunction(()=>!store.scanActiveRequest&&!store.scanFinalizing&&!store.scanStartPending,null,{timeout:90000})
    const result=await page.evaluate(async()=>({db:await snapshot(),events:window.events,
      payload:store.scanSession?.payload,err:store.scanFailure?.code,version:bridge.scannerVersion}))
    report.runs.push(result)
    const {db,events,payload}=result
    console.log(report.helper,result.version,db.status,db.code,result.err,db.retained)
    assert.equal(events.filter(s=>['scan_complete','scan_error'].includes(s)).length,1)
    assert.equal(db.code,cancel?'scan_cancelled':'item_limit_reached')
    assert.equal(db.partial,true)
    assert.equal(db.imported,true)
    assert.equal(events.includes('scan_stop_ack'),cancel)
    assert.ok(cancel?db.retained>=5&&db.retained<30:db.retained===30)
    assert.equal(events.filter(s=>s==='scan_item').length,db.retained)
    for(const d of before.discs) assert.deepEqual(db.discs.find(x=>x.id===d.id),d)
    const added=db.discs.filter(x=>!before.discs.some(d=>x.id===d.id))
    assert.ok(added.every(x=>x.owner==='default'))
    assert.deepEqual(added.map(x=>x.raw).sort((a,b)=>a.序号-b.序号),payload)
    if(!cancel) assert.deepEqual(payload.slice(0,report.runs[0].payload.length),report.runs[0].payload)
  }
  report.passed=true
} finally {
  fs.writeFileSync(path.join(dir,'live.json'),JSON.stringify(report,null,2))
  await browser.close()
}
