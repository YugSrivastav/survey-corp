/**
 * Opt-in, narrowly scoped HTML5 <video> player state emitter for approved origins.
 * Emits ONLY opaque media state events — NO audio, NO transcript, NO query string, NO URL.
 * Silence, mute, pause, seek, ad, live stream, Shorts, tab hide, and source replacement NEVER emit 'ended'.
 */
(function () {
  if (window.__surveyCorpPlayerBound) return;
  window.__surveyCorpPlayerBound = true;

  let mediaGen = makeGen();
  let lastSrc = "";
  let endedSentForGen = false;

  function makeGen() {
    return "mg_" + Math.random().toString(36).slice(2, 10) + "_" + Date.now().toString(36).slice(-4);
  }

  function isShortPath() {
    try {
      return typeof location !== "undefined" && /^\/shorts(\/|$)/i.test(location.pathname || "");
    } catch {
      return false;
    }
  }

  function isAdPlaying() {
    try {
      const player = document.querySelector(".html5-video-player");
      return Boolean(player && (player.classList.contains("ad-showing") || player.classList.contains("ad-interrupting")));
    } catch {
      return false;
    }
  }

  function isLiveStream(video) {
    try {
      if (!video) return false;
      if (video.duration === Infinity) return true;
      const badge = document.querySelector(".ytp-live-badge");
      return Boolean(badge && badge.offsetParent !== null && !badge.disabled);
    } catch {
      return false;
    }
  }

  function emit(state, video) {
    try {
      if (isAdPlaying()) {
        state = "unknown";
      }
      const meta = {
        type: "media",
        mediaState: state,
        mediaGen,
        isShort: isShortPath(),
        isLive: isLiveStream(video),
        isHidden: Boolean(document.hidden),
        isPip: Boolean(document.pictureInPictureElement),
        isMuted: Boolean(video && video.muted)
      };
      chrome.runtime.sendMessage(meta);
    } catch {
      // Extension context may be invalidated on reload/disable.
    }
  }

  function resetForSourceChange(video) {
    mediaGen = makeGen();
    endedSentForGen = false;
    lastSrc = (video && (video.currentSrc || video.src)) || "";
    emit("replaced", video);
  }

  function bindVideo(video) {
    if (!video || video.dataset.scBound === "1") return;
    video.dataset.scBound = "1";
    lastSrc = video.currentSrc || video.src || "";

    video.addEventListener("play", () => {
      const cur = video.currentSrc || video.src || "";
      if (cur && cur !== lastSrc) {
        resetForSourceChange(video);
      }
      emit(video.muted ? "muted" : "playing", video);
    });
    video.addEventListener("volumechange", () => {
      if (!video.paused && !video.ended) {
        emit(video.muted ? "muted" : "playing", video);
      }
    });
    video.addEventListener("pause", () => {
      if (!video.ended) emit("paused", video);
    });
    video.addEventListener("seeking", () => emit("seeking", video));
    video.addEventListener("waiting", () => emit("buffering", video));
    video.addEventListener("ended", () => {
      // Natural end only: never on ads, live streams, Shorts, or duplicate ended events.
      if (endedSentForGen || isAdPlaying() || isLiveStream(video) || isShortPath()) return;
      endedSentForGen = true;
      emit("ended", video);
    });
    video.addEventListener("emptied", () => resetForSourceChange(video));
  }

  document.addEventListener("visibilitychange", () => {
    if (document.hidden) emit("hidden", null);
  });

  // Handle YouTube SPA navigation explicitly
  document.addEventListener("yt-navigate-finish", () => {
    const v = document.querySelector("video");
    resetForSourceChange(v);
  });

  function scan() {
    document.querySelectorAll("video").forEach(bindVideo);
  }

  scan();
  const obs = new MutationObserver(scan);
  if (document.documentElement || document.body) {
    obs.observe(document.documentElement || document.body, { childList: true, subtree: true });
  }
})();
