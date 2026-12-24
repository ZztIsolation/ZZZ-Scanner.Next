// Invoke via Probe-RcProcesses.ps1. No browser, game, or persistent user profile.
import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import {createRequire} from 'node:module'
import {pathToFileURL} from 'node:url'
import {setTimeout as delay} from 'node:timers/promises'
import {randomUUID} from 'node:crypto'

const [base,calculator,dir] = process.argv.slice(2)
assert.match(base,/^http:\/\/127\.0\.0\.1:\d+$/)
const origin = 'http://127.0.0.1:8787'
const web = path.join(calculator,'webapp')
const load = createRequire(path.join(web,'package.json'))
const Socket = load('ws')
const file = name => path.join(dir,name)
const {delayedFixture} = JSON.parse(fs.readFileSync(file('builds.json'),'utf8').replace(/^\uFEFF/,''))
const manifest = JSON.parse(fs.readFileSync(file('manifest.json'),'utf8'))
globalThis.window = {location:{origin}}
globalThis.WebSocket = class extends Socket {
  constructor(url) {
    assert.ok(url.startsWith(base.replace('http','ws')+'/ws/'))
    super(url,{origin})
  }
  send(data) {
    const request = JSON.parse(data)
    assert.ok(['ensure_scanner','scan_req','scan_stop'].includes(request.cmd))
    if(request.cmd==='scan_req') assert.ok(allowedNames.has(request.data.processName))
    super.send(data)
  }
}
const {ScannerBridge} = await import(pathToFileURL(path.join(web,'src/runtime/scanner-bridge.js')))
const missing = 'RcProbe'+randomUUID().replaceAll('-','')
const allowedNames = new Set(delayedFixture ? ['DelayedFixture','ExitFixture'] : [missing])
const bridge = new ScannerBridge()
const events = []
const report = {delayedFixture,events}
const record = (kind,detail) => events.push({kind,detail,at:Date.now()})
const wait = async (condition,label) => {
  const until = Date.now()+18000
  while(!condition()) {
    if(Date.now()>until) throw Error('Timeout: '+label)
    await delay(25)
  }
}
bridge.onError = data => record('error',data.code)
bridge.onComplete = () => record('complete')
bridge.onStopAck = data => record('ack',data.accepted)
bridge.onDisconnect = data => record('disconnect',data.code)
bridge.onItem = () => record('item')
const handle = bridge._handleMessage.bind(bridge)
bridge._handleMessage = envelope => {
  const cmd = bridge._envelopeCmd(envelope)
  if(cmd==='scan_heartbeat'||cmd==='scan_error'||cmd==='scan_complete') record(cmd,bridge._envelopeData(envelope)?.code)
  handle(envelope)
}
async function connect(client=bridge) {
  const response = await fetch(base+'/token',{method:'POST',headers:{origin,'content-type':'application/json'},body:JSON.stringify({origin})})
  assert.equal(response.status,200)
  const {token} = await response.json()
  assert.ok(token)
  await client._openWebSocket(base.replace('http','ws')+'/ws/'+encodeURIComponent(token),'helper')
  assert.ok([4,5].includes(client.protocolVersion))
  record('hello',client.helperVersion)
  await client.ensureScanner()
  assert.equal(client.scannerVersion,manifest.scannerVersion)
  record('ready',client.scannerVersion)
}
async function overlap() {
  const second = new ScannerBridge()
  const observed = []
  const terminal = []
  const receive = second._handleMessage.bind(second)
  second._handleMessage = message => {
    const cmd = second._envelopeCmd(message)
    if (cmd==='scan_error'||cmd==='scan_complete') terminal.push(cmd)
    receive(message)
  }
  second.onError = data => observed.push(data.code)
  second.onComplete = () => observed.push('completed')
  second.onHeartbeat = () => observed.push('concurrent')
  try {
    await connect(second)
    second.startScan({maxItems:1,processName:'DelayedFixture'})
    await wait(()=>observed.length,'second client')
    record('overlap',observed[0])
    assert.deepEqual(observed,['scan_busy'])
    assert.deepEqual(terminal,['scan_error'])
    assert.equal(second.scanning,false)
    assert.ok(bridge.scanning)
  } finally { second.disconnect() }
}
async function exercise(mode) {
  const offset=events.length
  const seen = kind => events.slice(offset).filter(e=>e.kind===kind)
  const processName = !delayedFixture ? missing : mode==='exit' ? 'ExitFixture' : 'DelayedFixture'
  record('start',mode)
  bridge.startScan({maxItems:1,processName})
  if(mode==='stop'||mode==='disconnect'){
    await wait(()=>seen('scan_heartbeat').length,'heartbeat')
    if(mode==='stop') {
      await overlap()
      bridge.stopScan()
      await wait(()=>seen('ack').length,'ack')
      assert.deepEqual(seen('ack').map(e=>e.detail),[true])
    } else {
      bridge._ws.close()
    }
  }
  await wait(()=>!bridge.scanning,'terminal')
  await delay(350)
  assert.deepEqual(seen('complete'),[])
  assert.deepEqual(seen('item'),[])
  // An abrupt exit races the OS process handle with socket EOF. Both
  // observations are valid, but only one may reach the client.
  const expected = {missing:'game_not_found',exit:seen('scan_error')[0]?.detail,stop:'scan_cancelled',disconnect:'helper_disconnected'}[mode]
  if(mode==='exit') assert.ok(['scanner_process_exited','scanner_transport_failed'].includes(expected))
  assert.deepEqual(seen('scan_error').map(e=>e.detail),mode==='disconnect'?[]:[expected])
  assert.deepEqual(seen('error').concat(seen('disconnect')).map(e=>e.detail),[expected])
}
const timeout = setTimeout(()=>{console.error('Integration timeout');process.exit(1)},100000)
try {
  await connect()
  await exercise(delayedFixture?'stop':'missing')
  if (delayedFixture) await exercise('disconnect')
  else bridge.disconnect()
  await delay(800)
  await connect()
  await exercise(delayedFixture?'exit':'missing')
  report.pass=true
  console.log('Passed',events.map(e=>e.detail||e.kind).join(' '))
} catch(error) {
  report.pass=false
  console.error('Failed',error.code||error.name,error.message.slice(0,160))
  process.exitCode=1
} finally {
  fs.writeFileSync(file('report.json'),JSON.stringify(report,null,2))
  bridge.disconnect()
  clearTimeout(timeout)
}
