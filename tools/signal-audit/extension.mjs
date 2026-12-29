import vm from 'node:vm'
import fs from 'node:fs'
import assert from 'node:assert/strict'
import {createHash} from 'node:crypto'
const code=fs.readFileSync('browser-extension/background.js','utf8')
const sent=[],listeners={},settings={enabled:true,approvedSites:['youtube.com']}
let focus=true,tab={windowId:1,id:4,active:true,title:'Workshop',url:'https://www.youtube.com/watch?v=synthetic',audible:true}
function event(k){return {addListener:f=>listeners[k]=f}}
const port={onDisconnect:event('disconnect'),postMessage:x=>sent.push(structuredClone(x))}
let delayed=false,resume
const chrome={runtime:{connectNative:()=>port},storage:{local:{get:async()=>{if(delayed)await new Promise(r=>resume=r);return {...settings}}}},
tabs:{get:async()=>tab,query:async()=>[tab],onActivated:event('activate'),onUpdated:event('update')},
windows:{WINDOW_ID_NONE:-1,get:async()=>({focused:focus}),onFocusChanged:event('focus')}}
vm.runInNewContext(code,{chrome,URL})
const results=[]
async function test(name,run,check){
 const i=sent.length;await run();const msgs=sent.slice(i)
 results.push({name,passed:check(msgs),messages:msgs.map(x=>x.type)})
}
const active=()=>listeners.activate({tabId:4,windowId:1})
const clear=a=>a.length===1&&a[0].type==='clear'&&!('title' in a[0])
const original=tab
await test('approved minimal message',active,a=>a.length===1&&a[0].isPlaying&&Object.keys(a[0]).sort().join()==='approved,host,isPlaying,isPrivate,title,type')
for(const [name,props] of [['incognito',{incognito:true}],['lookalike domain',{url:'https://youtube.com.example.org/'}],['file',{url:'file:///test'}]]){
 tab={...original,...props};await test(name,active,clear)
}
tab=original;settings.enabled=false;await test('opt out',active,clear);settings.enabled=true
focus=false;await test('unfocused',active,a=>!a.length);focus=true
await test('background update',()=>listeners.update(8,{audible:true},{...tab,active:false}),a=>!a.length)
await test('lost focus',()=>listeners.focus(-1),clear)
async function silent(){await active();await listeners.update(4,{audible:false},{...tab,audible:false})}
const start=sent.length
await silent();const pause=sent.slice(start)
await silent();const ended=sent.slice(start+2)
assert.deepEqual(pause,ended)
results.push({name:'pause and natural end distinguishable given identical audible transitions',passed:JSON.stringify(pause)!==JSON.stringify(ended)})
await test('reject stale activation after focus loss',async()=>{
 delayed=true;const pending=active();while(!resume)await Promise.resolve()
 await listeners.focus(-1);delayed=false;resume();await pending
},a=>a.at(-1).type==='clear')
await test('clear on disabling without tab change',async()=>{settings.enabled=false;await listeners.settings?.({enabled:{newValue:false}},'local')},clear)
const out={sha256:createHash('sha256').update(code).digest('hex'),scope:'MV3 background script in mock Chrome API, synthetic data only',results}
fs.writeFileSync('results/signal-audit/extension.json',JSON.stringify(out,null,2))
console.log(results.map(x=>[x.name,x.passed]))
