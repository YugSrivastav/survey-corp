const HOST_NAME = "com.surveycorp.bridge";
const PROTOCOL_VERSION = 2;
const REFRESH_INTERVAL_MS = 45000;
const BACKOFF_MS = [1000, 2000, 5000, 15000];
const MEDIA_SCRIPT_ID = "surveycorp-media-player";
const OPTIONAL_MEDIA_MATCHES = [
  "https://*.youtube.com/*",
  "http://localhost/*",
  "http://127.0.0.1/*"
];

let port = null;
let captureEpoch = 0;
let seq = 0;
let reconnectAttempt = 0;
let reconnectTimer = null;
let refreshTimer = null;
let lastActiveTabId = null;
let lastActiveWindowId = null;
let lastAck = { ok: false, accepted: false, reason: "never_acked", atMs: 0 };
const sessionId = makeOpaqueId();

function makeOpaqueId() {
  return Math.random().toString(36).slice(2, 10) + Date.now().toString(36).slice(-4);
}

function detectBrowser() {
  const ua = (typeof navigator !== "undefined" && navigator.userAgent) ? navigator.userAgent : "";
  if (ua.includes("Edg/")) return "edge";
  if (ua.includes("Chrome/")) return "chrome";
  return "unknown";
}

function ensurePort() {
  if (port) return port;
  try {
    port = chrome.runtime.connectNative(HOST_NAME);
    reconnectAttempt = 0;
    if (port.onMessage) {
      port.onMessage.addListener((ack) => {
        if (ack && typeof ack === "object") {
          lastAck = {
            ok: Boolean(ack.ok),
            accepted: Boolean(ack.accepted),
            reason: String(ack.reason || ack.error || "unknown"),
            atMs: Date.now()
          };
          if (chrome.storage && chrome.storage.local && chrome.storage.local.set) {
            try { chrome.storage.local.set({ bridgeLastAck: lastAck }); } catch { }
          }
        }
      });
    }
    port.onDisconnect.addListener(() => {
      port = null;
      scheduleReconnect();
    });
  } catch {
    port = null;
    scheduleReconnect();
  }
  return port;
}

function scheduleReconnect() {
  if (typeof setTimeout === "undefined" || reconnectTimer) return;
  const delay = BACKOFF_MS[Math.min(reconnectAttempt, BACKOFF_MS.length - 1)];
  reconnectAttempt++;
  reconnectTimer = setTimeout(() => {
    reconnectTimer = null;
    ensurePort();
  }, delay);
}

function normalizeHost(urlStr) {
  try {
    const u = new URL(urlStr);
    if (u.protocol !== "http:" && u.protocol !== "https:") return null;
    return u.hostname.toLowerCase().replace(/^www\./, "");
  } catch {
    return null;
  }
}

function isApproved(host, approvedSites) {
  if (!host || !Array.isArray(approvedSites)) return false;
  return approvedSites.some((site) => {
    const clean = String(site).trim().toLowerCase().replace(/^www\./, "");
    return clean.length > 0 && (host === clean || host.endsWith("." + clean));
  });
}

async function syncMediaContentScript() {
  if (!chrome.scripting || !chrome.scripting.registerContentScripts) return;
  try {
    const data = await chrome.storage.local.get(["enabled", "mediaEventsEnabled"]);
    const want = Boolean(data && data.enabled && data.mediaEventsEnabled);
    const existing = await chrome.scripting.getRegisteredContentScripts({ ids: [MEDIA_SCRIPT_ID] });
    if (!want) {
      if (existing && existing.length > 0) {
        await chrome.scripting.unregisterContentScripts({ ids: [MEDIA_SCRIPT_ID] });
      }
      return;
    }
    if (!existing || existing.length === 0) {
      await chrome.scripting.registerContentScripts([{
        id: MEDIA_SCRIPT_ID,
        matches: OPTIONAL_MEDIA_MATCHES,
        js: ["youtube-player.js"],
        runAt: "document_idle",
        persistAcrossSessions: false
      }]);
    }
  } catch {
    // Missing optional host permission or scripting unavailable — fail safe silently.
  }
}

function postClear(reason) {
  const p = ensurePort();
  if (!p) return;
  seq++;
  p.postMessage({
    protocolVersion: PROTOCOL_VERSION,
    type: "clear",
    browser: detectBrowser(),
    sessionId,
    eventId: makeOpaqueId(),
    seq,
    capturedAtMs: Date.now(),
    approved: false,
    reason: reason || "clear"
  });
}

function stopRefreshTimer() {
  if (refreshTimer && typeof clearInterval !== "undefined") {
    clearInterval(refreshTimer);
    refreshTimer = null;
  }
}

function startRefreshTimer() {
  if (refreshTimer || typeof setInterval === "undefined") return;
  refreshTimer = setInterval(async () => {
    if (lastActiveTabId === null || lastActiveWindowId === null) {
      stopRefreshTimer();
      return;
    }
    const myEpoch = captureEpoch;
    try {
      const win = await chrome.windows.get(lastActiveWindowId);
      if (!win || !win.focused || myEpoch !== captureEpoch) {
        stopRefreshTimer();
        return;
      }
      const tab = await chrome.tabs.get(lastActiveTabId);
      if (!tab || !tab.active || myEpoch !== captureEpoch) return;
      await sendActiveTabContext(tab, myEpoch, true);
    } catch {
      stopRefreshTimer();
    }
  }, REFRESH_INTERVAL_MS);
}

async function sendActiveTabContext(tab, myEpoch, isPeriodicRefresh = false) {
  const data = await chrome.storage.local.get(["enabled", "approvedSites", "mediaEventsEnabled"]);
  if (myEpoch !== captureEpoch) return;

  const enabled = Boolean(data && data.enabled);
  const approvedSites = Array.isArray(data && data.approvedSites) ? data.approvedSites : [];
  const mediaEnabled = Boolean(data && data.mediaEventsEnabled);

  if (!enabled || !tab || tab.incognito) {
    stopRefreshTimer();
    lastActiveTabId = null;
    lastActiveWindowId = null;
    postClear(!enabled ? "disabled" : (tab && tab.incognito ? "incognito" : "no_tab"));
    return;
  }

  const host = normalizeHost(tab.url || "");
  if (!isApproved(host, approvedSites)) {
    stopRefreshTimer();
    lastActiveTabId = null;
    lastActiveWindowId = null;
    postClear("site_not_approved");
    return;
  }

  const p = ensurePort();
  if (!p) return;

  lastActiveTabId = tab.id !== undefined ? tab.id : null;
  lastActiveWindowId = tab.windowId !== undefined ? tab.windowId : null;
  startRefreshTimer();

  seq++;
  p.postMessage({
    protocolVersion: PROTOCOL_VERSION,
    type: "context",
    browser: detectBrowser(),
    sessionId,
    eventId: makeOpaqueId(),
    windowId: tab.windowId !== undefined ? String(tab.windowId) : null,
    tabId: tab.id !== undefined ? String(tab.id) : null,
    seq,
    capturedAtMs: Date.now(),
    approved: true,
    host,
    title: tab.title || "",
    isPlaying: false,
    mediaState: mediaEnabled ? "unknown" : "disabled",
    isPrivate: false,
    isPeriodicRefresh
  });
}

async function reacquireActiveTab() {
  const myEpoch = ++captureEpoch;
  try {
    const wins = await chrome.windows.getAll({ populate: false });
    const focused = Array.isArray(wins) ? wins.find((w) => w.focused) : null;
    if (!focused || myEpoch !== captureEpoch) return;
    const [tab] = await chrome.tabs.query({ active: true, windowId: focused.id });
    if (myEpoch !== captureEpoch) return;
    await sendActiveTabContext(tab, myEpoch, false);
  } catch {
    // Ignore on startup before windows are ready.
  }
}

chrome.tabs.onActivated.addListener(async (activeInfo) => {
  const myEpoch = ++captureEpoch;
  try {
    const win = await chrome.windows.get(activeInfo.windowId);
    if (myEpoch !== captureEpoch) return;
    if (!win || !win.focused) {
      stopRefreshTimer();
      return;
    }
    const tab = await chrome.tabs.get(activeInfo.tabId);
    if (myEpoch !== captureEpoch) return;
    await sendActiveTabContext(tab, myEpoch, false);
  } catch { }
});

chrome.tabs.onUpdated.addListener(async (_tabId, changeInfo, tab) => {
  if (!tab || !tab.active) return;
  if (!changeInfo.title && changeInfo.status !== "complete" && !changeInfo.url) return;
  const myEpoch = ++captureEpoch;
  try {
    const win = await chrome.windows.get(tab.windowId);
    if (myEpoch !== captureEpoch) return;
    if (!win || !win.focused) {
      stopRefreshTimer();
      return;
    }
    await sendActiveTabContext(tab, myEpoch, false);
  } catch { }
});

if (chrome.tabs.onRemoved) {
  chrome.tabs.onRemoved.addListener((tabId) => {
    if (tabId === lastActiveTabId) {
      captureEpoch++;
      stopRefreshTimer();
      lastActiveTabId = null;
      postClear("tab_removed");
    }
  });
}

chrome.windows.onFocusChanged.addListener(async (windowId) => {
  const myEpoch = ++captureEpoch;
  if (windowId === chrome.windows.WINDOW_ID_NONE) {
    stopRefreshTimer();
    lastActiveTabId = null;
    lastActiveWindowId = null;
    postClear("focus_lost");
    return;
  }
  try {
    const [tab] = await chrome.tabs.query({ active: true, windowId });
    if (myEpoch !== captureEpoch) return;
    await sendActiveTabContext(tab, myEpoch, false);
  } catch { }
});

if (chrome.windows.onRemoved) {
  chrome.windows.onRemoved.addListener((windowId) => {
    if (windowId === lastActiveWindowId) {
      captureEpoch++;
      stopRefreshTimer();
      lastActiveTabId = null;
      lastActiveWindowId = null;
      postClear("window_removed");
    }
  });
}

if (chrome.runtime && chrome.runtime.onStartup) {
  chrome.runtime.onStartup.addListener(() => {
    syncMediaContentScript();
    reacquireActiveTab();
  });
}

if (chrome.runtime && chrome.runtime.onInstalled) {
  chrome.runtime.onInstalled.addListener(() => {
    syncMediaContentScript();
  });
}

if (chrome.storage && chrome.storage.onChanged) {
  chrome.storage.onChanged.addListener(async (changes, areaName) => {
    if (areaName !== "local") return;
    if (!changes.enabled && !changes.approvedSites && !changes.mediaEventsEnabled) return;
    const myEpoch = ++captureEpoch;
    stopRefreshTimer();
    await syncMediaContentScript();
    if (changes.enabled && !changes.enabled.newValue) {
      lastActiveTabId = null;
      lastActiveWindowId = null;
      postClear("storage_disabled");
      return;
    }
    if (lastActiveWindowId !== null) {
      try {
        const [tab] = await chrome.tabs.query({ active: true, windowId: lastActiveWindowId });
        if (myEpoch !== captureEpoch) return;
        await sendActiveTabContext(tab, myEpoch, false);
      } catch {
        postClear("storage_changed");
      }
    } else {
      postClear("storage_changed");
    }
  });
}

if (chrome.runtime && chrome.runtime.onMessage) {
  chrome.runtime.onMessage.addListener(async (msg, sender) => {
    if (!msg || msg.type !== "media" || !sender || !sender.tab || !sender.tab.active) return;
    const myEpoch = captureEpoch;
    const data = await chrome.storage.local.get(["enabled", "approvedSites", "mediaEventsEnabled"]);
    if (myEpoch !== captureEpoch) return;
    if (!data || !data.enabled || !data.mediaEventsEnabled || sender.tab.incognito) return;
    const host = normalizeHost(sender.tab.url || "");
    if (!isApproved(host, data.approvedSites)) return;
    const p = ensurePort();
    if (!p) return;

    // Never allow ended from ad, live stream, or Short
    let mState = String(msg.mediaState || "unknown");
    if (mState === "ended" && (msg.isLive || msg.isShort)) {
      mState = "unknown";
    }

    seq++;
    p.postMessage({
      protocolVersion: PROTOCOL_VERSION,
      type: "media",
      browser: detectBrowser(),
      sessionId,
      eventId: makeOpaqueId(),
      windowId: String(sender.tab.windowId),
      tabId: String(sender.tab.id),
      seq,
      capturedAtMs: Date.now(),
      approved: true,
      host,
      title: sender.tab.title || "",
      mediaState: mState,
      mediaGen: String(msg.mediaGen || ""),
      isPlaying: mState === "playing" || mState === "muted",
      isPrivate: false
    });
  });
}
