/**
 * Phase 5A Extension v2 verification script.
 * Tests protocol v2 fields, delayed-storage epoch invalidation, chrome.storage.onChanged
 * immediate site removal & opt-out, lookalike rejection, incognito block, and that
 * audible-to-silent NEVER implies completion.
 */
import vm from 'node:vm';
import fs from 'node:fs';
import assert from 'node:assert/strict';

const code = fs.readFileSync('browser-extension/background.js', 'utf8');
const sent = [];
const listeners = {};
const settings = { enabled: true, mediaEventsEnabled: false, approvedSites: ['youtube.com'] };
let focus = true;
let tab = { windowId: 1, id: 4, active: true, title: 'Workshop', url: 'https://www.youtube.com/watch?v=synthetic', audible: true };

function event(k) { return { addListener: (f) => (listeners[k] = f) }; }
const port = {
  onDisconnect: event('disconnect'),
  onMessage: event('portMsg'),
  postMessage: (x) => sent.push(structuredClone(x))
};
let delayed = false;
let resume;
const chrome = {
  runtime: { connectNative: () => port, onMessage: event('runtimeMsg') },
  storage: {
    local: {
      get: async () => {
        if (delayed) await new Promise((r) => (resume = r));
        return { ...settings };
      },
      set: async () => {}
    },
    onChanged: event('storageChanged')
  },
  tabs: { get: async () => tab, query: async () => [tab], onActivated: event('activate'), onUpdated: event('update') },
  windows: { WINDOW_ID_NONE: -1, get: async () => ({ focused: focus }), onFocusChanged: event('focus') }
};

vm.runInNewContext(code, {
  chrome,
  URL,
  navigator: { userAgent: 'Mozilla/5.0 Chrome/130.0' },
  setInterval: () => 1,
  clearInterval: () => {},
  setTimeout: () => 1,
  Date,
  Math
});

const results = [];
async function test(name, run, check) {
  const i = sent.length;
  await run();
  const msgs = sent.slice(i);
  const ok = Boolean(check(msgs));
  results.push({ name, passed: ok, messages: msgs.map((x) => `${x.type}:${x.reason || x.mediaState || ''}`) });
  if (!ok) console.error('FAIL:', name, msgs);
}

const active = () => listeners.activate({ tabId: 4, windowId: 1 });
const clear = (a) => a.length >= 1 && a.at(-1).type === 'clear' && !('title' in a.at(-1));
const original = { ...tab };

await test('v2 approved minimal message', active, (a) =>
  a.length === 1 &&
  a[0].protocolVersion === 2 &&
  a[0].browser === 'chrome' &&
  a[0].approved === true &&
  a[0].host === 'youtube.com' &&
  a[0].isPlaying === false &&
  Boolean(a[0].eventId) &&
  !('url' in a[0])
);

for (const [name, props] of [
  ['incognito blocked', { incognito: true }],
  ['lookalike domain blocked', { url: 'https://youtube.com.example.org/' }],
  ['file scheme blocked', { url: 'file:///test' }]
]) {
  tab = { ...original, ...props };
  await test(name, active, clear);
}
tab = { ...original };

await test('opt out sends clear', async () => {
  settings.enabled = false;
  await active();
  settings.enabled = true;
}, clear);

await test('storage.onChanged disable immediately clears', async () => {
  await active();
  settings.enabled = false;
  await listeners.storageChanged({ enabled: { oldValue: true, newValue: false } }, 'local');
  settings.enabled = true;
}, clear);

await test('storage.onChanged site removal immediately clears', async () => {
  await active();
  settings.approvedSites = [];
  await listeners.storageChanged({ approvedSites: { oldValue: ['youtube.com'], newValue: [] } }, 'local');
  settings.approvedSites = ['youtube.com'];
}, clear);

focus = false;
await test('unfocused window ignored', active, (a) => a.length === 0);
focus = true;

await test('background tab update ignored', () => listeners.update(8, { title: 'bg' }, { ...tab, active: false }), (a) => a.length === 0);

await test('lost focus clears', () => listeners.focus(-1), clear);

await test('reject stale activation after focus loss (epoch guard)', async () => {
  delayed = true;
  const pending = active();
  while (!resume) await Promise.resolve();
  await listeners.focus(-1);
  delayed = false;
  resume();
  await pending;
}, (a) => a.length === 1 && a[0].type === 'clear');

await test('audible transition never emits ended or isPlaying=true', async () => {
  await active();
  await listeners.update(4, { audible: false }, { ...tab, audible: false });
}, (a) => a.every((m) => m.isPlaying === false && m.mediaState !== 'ended'));

await test('media event blocked when mediaEventsEnabled=false', async () => {
  settings.mediaEventsEnabled = false;
  await listeners.runtimeMsg({ type: 'media', mediaState: 'ended', mediaGen: 'mg_1' }, { tab });
}, (a) => a.length === 0);

await test('media ended forwarded when mediaEventsEnabled=true', async () => {
  settings.mediaEventsEnabled = true;
  await listeners.runtimeMsg({ type: 'media', mediaState: 'ended', mediaGen: 'mg_1' }, { tab });
  settings.mediaEventsEnabled = false;
}, (a) => a.length === 1 && a[0].type === 'media' && a[0].mediaState === 'ended' && a[0].mediaGen === 'mg_1');

fs.mkdirSync('results/phase5ab/run01', { recursive: true });
fs.writeFileSync('results/phase5ab/run01/extension_v2_audit.json', JSON.stringify(results, null, 2) + '\n');
const failed = results.filter((r) => !r.passed).length;
console.log(`Extension v2 audit: ${results.length - failed}/${results.length} passed`);
process.exit(failed > 0 ? 1 : 0);
