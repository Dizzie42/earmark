// Injected into Earmark's hidden read-ahead copy of Audible's web player (it runs ahead of you so the lyrics are
// ready before you hear them). Keeps this player inaudible whatever the page does, reports where it is, and
// plays / seeks / pauses on Earmark's command.
(() => {
  if (window.top !== window || location.protocol === 'about:' || document.__earmarkReadAhead) return;
  document.__earmarkReadAhead = true;
  const wv = window.chrome && window.chrome.webview;
  if (!wv) return;

  const QUIET = __QUIET__;   // filled in by Earmark: this player's volume, far below hearing
  const post = m => { try { wv.postMessage(m); } catch (_) { } };
  const num = v => (typeof v === 'number' && isFinite(v)) ? v : 0;
  const audio = () => document.getElementById('audible-player') || document.querySelector('audio');

  // ── Inaudible, enforced before any of the page's own code runs ──
  // Every media element's volume reads back normally but can only ever be set to QUIET, and it can't be muted
  // (muting would also silence what Earmark transcribes).
  const proto = HTMLMediaElement.prototype;
  const vol = Object.getOwnPropertyDescriptor(proto, 'volume');
  const mut = Object.getOwnPropertyDescriptor(proto, 'muted');
  const quiet = el => {
    try {
      if (Math.abs(vol.get.call(el) - QUIET) > 1e-7) vol.set.call(el, QUIET);
      if (mut.get.call(el)) mut.set.call(el, false);
    } catch (_) { }
  };
  Object.defineProperty(proto, 'volume', {
    configurable: true, enumerable: vol.enumerable,
    get() { return vol.get.call(this); },
    set(_) { vol.set.call(this, QUIET); },
  });
  Object.defineProperty(proto, 'muted', {
    configurable: true, enumerable: mut.enumerable,
    get() { return mut.get.call(this); },
    set(_) { mut.set.call(this, false); },
  });
  const origPlay = proto.play;
  proto.play = function () { quiet(this); return origPlay.apply(this, arguments); };
  ['loadstart', 'play', 'playing', 'volumechange'].forEach(ev =>
    document.addEventListener(ev, e => { if (e.target instanceof HTMLMediaElement) quiet(e.target); }, true));

  // ── Speed: Earmark decides it; the page's own resets are undone ──
  let desiredRate = 3;

  // Watchdog: if any media element is ever above QUIET while playing, stop it and tell Earmark to shut this down.
  // Also keeps the speed where Earmark wants it (the page sets its own when it starts playing).
  setInterval(() => {
    document.querySelectorAll('audio, video').forEach(el => {
      if (vol.get.call(el) > QUIET * 1.5 && !el.paused) {
        try { el.pause(); } catch (_) { }
        post({ type: 'loud' });
      }
      quiet(el);
      if (Math.abs(el.playbackRate - desiredRate) > 0.001) el.playbackRate = desiredRate;
    });
  }, 100);

  // Put the speed back at most a few times a second: undoing every one of the page's own changes the instant it
  // happens can turn into a tug-of-war with the page while it loads (the watchdog above catches the rest).
  let lastRateFix = -1e9;
  document.addEventListener('ratechange', e => {
    const el = e.target, now = performance.now();
    if (el instanceof HTMLMediaElement && Math.abs(el.playbackRate - desiredRate) > 0.001 && now - lastRateFix > 300) {
      lastRateFix = now;
      el.playbackRate = desiredRate;
    }
  }, true);

  // ── Reporting ──
  function state() {
    const a = audio();
    post({
      type: 'state',
      hasAudio: !!a,
      paused: a ? a.paused : true,
      time: a ? num(a.currentTime) : 0,
      duration: a ? num(a.duration) : 0,
      rate: a ? num(a.playbackRate) : 0,
      ready: !!a && a.readyState >= 2 && num(a.duration) > 0,
    });
  }
  ['seeked', 'playing', 'pause', 'ended', 'waiting'].forEach(ev =>
    document.addEventListener(ev, e => {
      if (!(e.target instanceof HTMLMediaElement)) return;
      if (ev === 'seeked') post({ type: 'seeked', time: num(e.target.currentTime) });
      state();
    }, true));
  document.addEventListener('error', e => {
    const el = e.target;
    if (el instanceof HTMLMediaElement) post({ type: 'error', text: (el.error && el.error.message) || 'media error' });
  }, true);

  // ── Commands ──
  wv.addEventListener('message', e => {
    const c = e.data || {};
    const a = audio();
    if (!a) return;
    switch (c.action) {
      case 'seek':
        a.currentTime = Math.max(0, num(c.value));
        break;
      case 'play': {
        quiet(a);
        if (Math.abs(a.playbackRate - desiredRate) > 0.001) a.playbackRate = desiredRate;
        const p = a.play();
        if (p && p.catch) p.catch(err => post({ type: 'error', text: 'play: ' + err }));
        break;
      }
      case 'pause':
        a.pause();
        break;
      case 'rate':
        desiredRate = num(c.value) || 3;
        a.playbackRate = desiredRate;
        break;
    }
    setTimeout(state, 50);
  });

  setInterval(state, 250);
  post({ type: 'ready' });
})();
