const enabledEl = document.getElementById("enabled");
const mediaEnabledEl = document.getElementById("mediaEnabled");
const sitesEl = document.getElementById("sites");
const statusEl = document.getElementById("status");
const ackEl = document.getElementById("ack");

chrome.storage.local.get(["enabled", "mediaEventsEnabled", "approvedSites", "bridgeLastAck"], (data) => {
  enabledEl.checked = Boolean(data.enabled);
  mediaEnabledEl.checked = Boolean(data.mediaEventsEnabled);
  sitesEl.value = Array.isArray(data.approvedSites) ? data.approvedSites.join("\n") : "";
  if (data.bridgeLastAck) {
    const a = data.bridgeLastAck;
    ackEl.textContent = a.accepted
      ? `Desktop ack: accepted (${a.reason})`
      : `Desktop ack: ${a.reason || "rejected"}`;
  }
});

document.getElementById("save").addEventListener("click", async () => {
  const sites = sitesEl.value
    .split(/\r?\n/)
    .map((s) => s.trim().toLowerCase().replace(/^www\./, ""))
    .filter((s) => s.length > 0);

  let mediaChecked = mediaEnabledEl.checked;
  if (mediaChecked && chrome.permissions && chrome.permissions.request) {
    try {
      const origins = [];
      if (sites.some((s) => s === "youtube.com" || s.endsWith(".youtube.com"))) {
        origins.push("https://*.youtube.com/*");
      }
      if (sites.some((s) => s === "localhost")) origins.push("http://localhost/*");
      if (sites.some((s) => s === "127.0.0.1")) origins.push("http://127.0.0.1/*");
      if (origins.length > 0) {
        const granted = await chrome.permissions.request({ origins });
        if (!granted) {
          mediaChecked = false;
          mediaEnabledEl.checked = false;
        }
      }
    } catch {
      // Leave mediaChecked as requested if API unavailable.
    }
  }

  chrome.storage.local.set({
    enabled: enabledEl.checked,
    mediaEventsEnabled: mediaChecked,
    approvedSites: sites
  }, () => {
    statusEl.textContent = mediaEnabledEl.checked !== mediaChecked ? "Saved (media permission declined)." : "Saved.";
    setTimeout(() => (statusEl.textContent = ""), 2000);
  });
});
