// Injected into Audible's web player (www.audible.*/webplayer). Reports playback state to Earmark
// and carries out commands from Earmark's native controls. It drives Audible's own player:
// it presses Audible's buttons where it can and falls back to the <audio> element.
(() => {
  // Not on the popup's first blank page: Chromium keeps that page's window object when it moves on to the
  // player, so a guard on window would stop the bridge from ever running on the player itself.
  if (window.top !== window || location.protocol === 'about:' || document.__earmarkBridge) return;
  document.__earmarkBridge = true;
  const wv = window.chrome && window.chrome.webview;
  if (!wv) return;

  const post = m => { try { wv.postMessage(m); } catch (_) { } };
  const num = v => (typeof v === 'number' && isFinite(v)) ? v : 0;
  const audio = () => document.getElementById('audible-player') || document.querySelector('audio');
  const audibleButton = id => document.querySelector(`adbl-icon-button[data-testid="${id}"]`);
  const bigCover = src => src ? src.replace(/\._[A-Za-z0-9_,]+_\./, '._SL500_.') : src;
  const genericTitle = /^(audible( cloud player)?|cloud player|web ?player|audible\.com)$/i;
  const playSafe = a => { const p = a.play(); if (p && p.catch) p.catch(() => { }); };

  const log = text => post({ type: 'log', text });

  // Watch Audible's own "last position heard" traffic (what it loads and what it saves) so Earmark can
  // show the position Audible actually stored. Read-only: requests go out unchanged.
  const isLph = u => /lastposition|\/lph/i.test(String(u || ''));
  const text = b => typeof b === 'string' ? b : (b instanceof URLSearchParams ? b.toString() : null);
  const cut = t => t == null ? null : String(t).slice(0, 4000);
  const reportLph = (method, url, body, response, ok, via) => post({
    type: 'lph', method, url: String(url).slice(0, 300), body: cut(body), response: cut(response), ok, via,
    time: audio() ? num(audio().currentTime) : -1,
  });

  // ── Your saved spot ("last position heard"), straight from Audible's servers ──
  // If the player opens somewhere else (it has started books from 0:00 in Earmark), it's moved there.
  const loadedAt = performance.now();
  const asin = new URLSearchParams(location.search).get('asin');
  let savedSpot = null;     // seconds
  let resumeDone = false;   // checked once, right after the book loads
  let licenseSent = false;
  function noteLicense(body) {
    noteSavedSpot(body, 'license');
    if (licenseSent || !body || body.indexOf('start_offset_ms') < 0) return;
    licenseSent = true;
    post({ type: 'license', text: String(body).slice(0, 4000000) });
  }

  function noteSavedSpot(body, via) {
    if (savedSpot != null || !body) return;
    const m = /"last_position_heard"\s*:\s*\{[^}]*?"position_ms"\s*:\s*"?(\d+)/.exec(body) || /"position_ms"\s*:\s*"?(\d+)/.exec(body);
    if (!m) return;
    savedSpot = Number(m[1]) / 1000;
    log(`saved spot from ${via}: ${savedSpot.toFixed(1)}s`);
  }

  const origFetch = window.fetch;
  if (asin && origFetch) {
    origFetch.call(window, `/audible-api/1.0/annotations/lastpositions?asins=${encodeURIComponent(asin)}`, { credentials: 'include' })
      .then(r => r.text().then(t => {
        log(`lastpositions GET ${r.status}: ${t.slice(0, 300)}`);
        if (r.ok) noteSavedSpot(t, 'lastpositions');
      }))
      .catch(err => log(`lastpositions GET failed: ${err}`));
  }

  function checkResume(a) {
    if (resumeDone || !a || !(num(a.duration) > 0)) return;
    const t = num(a.currentTime);
    if (savedSpot == null) {
      if (performance.now() - loadedAt > 20000) {
        resumeDone = true;
        log(`resume: no saved spot from Audible after 20s; Audible is at ${t.toFixed(1)}`);
      }
      return;
    }
    resumeDone = true;
    if (Math.abs(t - savedSpot) > 30 && savedSpot < num(a.duration) - 5) {
      log(`resume: Audible is at ${t.toFixed(1)} but your saved spot is ${savedSpot.toFixed(1)}; moving there`);
      a.currentTime = savedSpot;
      post({ type: 'resumed', time: savedSpot });
    } else {
      log(`resume: Audible is at ${t.toFixed(1)}, saved spot ${savedSpot.toFixed(1)}: ok`);
    }
  }

  // Audible starts its player at 0:00 and plays; jumping a playing stream 10 hours ahead stalls the page for
  // seconds. So when it's about to play and your saved spot is already known, it's moved there first.
  const nativePlay = HTMLMediaElement.prototype.play;
  HTMLMediaElement.prototype.play = function () {
    try {
      const dur = num(this.duration);
      if (!resumeDone && savedSpot != null && this === audio()
          && Math.abs(num(this.currentTime) - savedSpot) > 30 && (dur === 0 || savedSpot < dur - 5)) {
        resumeDone = true;
        log(`resume: moving to your saved spot ${savedSpot.toFixed(1)} before playing (Audible was at ${num(this.currentTime).toFixed(1)})`);
        this.currentTime = savedSpot;
        post({ type: 'resumed', time: savedSpot });
      }
    } catch (_) { }
    return nativePlay.apply(this, arguments);
  };

  const isLicense = u => /licenserequest/i.test(String(u || ''));
  if (origFetch) window.fetch = function (input, init) {
    const result = origFetch.apply(this, arguments);
    try {
      const url = typeof input === 'string' ? input : (input && input.url) || String(input);
      if (isLicense(url)) result.then(r => r.clone().text().then(t => noteLicense(t)), () => { });
      if (isLph(url)) {
        const method = String((init && init.method) || (input && input.method) || 'GET').toUpperCase();
        const body = text(init && init.body);
        result.then(r => r.clone().text().then(
            t => reportLph(method, url, body, t, r.ok, 'fetch'),
            () => reportLph(method, url, body, null, r.ok, 'fetch')),
          () => reportLph(method, url, body, null, false, 'fetch'));
      }
    } catch (_) { }
    return result;
  };

  const xhrOpen = XMLHttpRequest.prototype.open, xhrSend = XMLHttpRequest.prototype.send;
  XMLHttpRequest.prototype.open = function (method, url) {
    this.__earmark = { method: String(method || 'GET').toUpperCase(), url };
    return xhrOpen.apply(this, arguments);
  };
  XMLHttpRequest.prototype.send = function (body) {
    const info = this.__earmark;
    if (info && isLicense(info.url)) {
      this.addEventListener('loadend', () => {
        try { noteLicense(this.responseType === 'json' ? JSON.stringify(this.response) : this.responseText); } catch (_) { }
      });
    }
    if (info && isLph(info.url)) {
      const sent = text(body);
      this.addEventListener('loadend', () => {
        let response = null;
        try { response = this.responseType === 'json' ? JSON.stringify(this.response) : (!this.responseType || this.responseType === 'text') ? this.responseText : null; } catch (_) { }
        reportLph(info.method, info.url, sent, response, this.status >= 200 && this.status < 300, 'xhr');
      });
    }
    return xhrSend.apply(this, arguments);
  };

  if (navigator.sendBeacon) {
    const beacon = navigator.sendBeacon.bind(navigator);
    navigator.sendBeacon = (url, data) => {
      const queued = beacon(url, data);
      if (isLph(url)) reportLph('POST', url, text(data), null, queued, 'beacon');
      return queued;
    };
  }

  let inited = false;      // Earmark has sent the saved speed/volume
  let desiredRate = 1;     // the user's chosen speed; re-applied if the player resets it
  let desiredVolume = 1;
  let lockVolume = false;  // synced mode: Earmark owns the volume (Audible plays near-silent)
  let lastLoad = 0;        // when the media element last (re)loaded

  // Click Audible's own control so its state (position sync, chapters) stays consistent.
  function press(id) {
    const host = audibleButton(id);
    if (!host) return false;
    const inner = host.shadowRoot && host.shadowRoot.querySelector('button');
    (inner || host).click();
    return true;
  }

  // ── Earmark's transport buttons ──
  // Play/pause press Audible's own play button, so Audible's state (and the position it saves when you pause)
  // stays right. The bridge keeps what you asked for (quick presses build on each other, like the button you see)
  // and checks shortly after: if the page isn't in that state by then, it plays/pauses the media element itself.
  // If Audible's button turns out to do nothing, later presses use the media element straight away.
  // Skips and chapter jumps set the position directly: exact, and never doubled by a slow page.
  const report = (action, how) => log(`cmd ${action}: ${how}`);
  let mediaEvents = 0;     // play/pause events so far
  let wanted = null;       // playing (true) or paused (false), as asked; null when nothing is being carried out
  let wantSeq = 0;         // newest play/pause command
  let pressEvents = -1;    // mediaEvents when Audible's button was last pressed; -1: no press under way
  let buttonDead = false;  // Audible's play button didn't react last time

  function setPlaying(play, action) {
    const a = audio();
    if (!a) { report(action, 'no audio element yet'); return; }
    const seq = ++wantSeq;
    const pressUnderway = pressEvents >= 0 && mediaEvents === pressEvents; // pressed, page hasn't reacted yet
    wanted = play;
    let how;
    if (a.paused !== play) how = play ? 'already playing' : 'already paused';
    else if (pressUnderway) how = 'waiting for the previous press';
    // (Audible's button is "play" while paused; while playing it may be "pause".)
    else if (!buttonDead && (press(play ? 'play' : 'pause') || (!play && press('play')))) { pressEvents = mediaEvents; how = 'Audible button'; }
    else { if (play) playSafe(a); else a.pause(); how = buttonDead ? 'media element (Audible button unresponsive)' : 'media element (no Audible button)'; }
    setTimeout(() => {
      if (seq !== wantSeq) return; // a newer press is in charge
      const b = audio();
      const pressed = pressEvents >= 0, reacted = mediaEvents !== pressEvents;
      wanted = null;
      pressEvents = -1;
      if (!b) return;
      if (b.paused !== play) { report(action, how); return; }
      if (play) playSafe(b); else b.pause();
      if (pressed && !reacted) buttonDead = true;
      report(action, `${how}, then media element (page hadn't ${play ? 'played' : 'paused'})`);
    }, 900);
  }

  function moveTo(target, action) {
    const a = audio();
    if (!a) { report(action, 'no audio element yet'); return; }
    const dur = num(a.duration);
    const t = Math.max(0, dur > 0 ? Math.min(num(target), dur - 0.5) : num(target));
    a.currentTime = t;
    report(action, `${num(a.currentTime).toFixed(1)}`);
  }

  function apply(a) {
    if (!a || !inited) return;
    if (Math.abs(a.playbackRate - desiredRate) > 0.001) a.playbackRate = desiredRate;
    if (Math.abs(a.volume - desiredVolume) > 0.001) a.volume = desiredVolume;
  }

  function hook(a) {
    if (a.__earmarkHooked) return;
    a.__earmarkHooked = true;
    log(`audio found t=${num(a.currentTime).toFixed(1)} dur=${num(a.duration).toFixed(0)} paused=${a.paused}`);
    const markLoad = () => { lastLoad = performance.now(); };
    a.addEventListener('loadstart', markLoad);
    a.addEventListener('emptied', markLoad);
    ['loadedmetadata', 'canplay', 'playing'].forEach(ev => a.addEventListener(ev, () => apply(a)));
    a.addEventListener('play', () => apply(a));
    ['play', 'pause'].forEach(ev => a.addEventListener(ev, () => { mediaEvents++; }));
    // Diagnostics for %LOCALAPPDATA%\Earmark\playback.log: where Audible starts, jumps and stops.
    ['loadstart', 'loadedmetadata', 'play', 'pause', 'seeking', 'ended'].forEach(ev =>
      a.addEventListener(ev, () => log(`audio ${ev} t=${num(a.currentTime).toFixed(1)} dur=${num(a.duration).toFixed(0)}`)));
    // While it loads a spot far into a book, Audible changes the playback rate thousands of times a second.
    // Each change used to send Earmark a report, which buried Earmark's window for the whole load (the freeze).
    // So: put the rate back at most twice a second, and let tick() send at most one report per 200 ms.
    a.addEventListener('ratechange', () => {
      if (++rateBurst === 100) log('Audible is changing the playback rate very rapidly (reports are throttled)');
      if (!inited) return;
      const now = performance.now();
      if (now - lastLoad < 3000) {                          // player reset it while loading
        if (now - lastRateFix > 500) { lastRateFix = now; apply(a); }
      }
      else if (num(a.playbackRate) > 0) desiredRate = a.playbackRate;  // changed in Audible's own speed menu
      tick();
    });
    a.addEventListener('volumechange', () => {
      if (!inited) return;
      if (lockVolume) { if (Math.abs(a.volume - desiredVolume) > 0.0001) a.volume = desiredVolume; }
      else if (performance.now() - lastLoad >= 3000) desiredVolume = a.volume;
    });
    a.addEventListener('seeked', () => post({ type: 'seeked', time: num(a.currentTime), paused: a.paused }));
    ['pause', 'seeked', 'ended'].forEach(ev => a.addEventListener(ev, tick));
  }

  function meta() {
    const ms = navigator.mediaSession && navigator.mediaSession.metadata;
    let title = (ms && ms.title) || null;
    let author = (ms && ms.artist) || null;
    let cover = (ms && ms.artwork && ms.artwork.length) ? ms.artwork[ms.artwork.length - 1].src : null;

    const img = [...document.images]
      .filter(i => /media-amazon|images-amazon|ssl-images-amazon/.test(i.src))
      .sort((x, y) => (y.naturalWidth * y.naturalHeight) - (x.naturalWidth * x.naturalHeight))[0];
    if (!cover && img) cover = img.src;
    if (!title && img && img.alt && !genericTitle.test(img.alt.trim())) {
      const [t, by] = img.alt.trim().split(/\s+By\s+/);
      title = t;
      if (!author && by) author = by;
    }
    if (!title) {
      const t = (document.title || '').replace(/\s*[|\u2013-]\s*Audible.*$/i, '').trim();
      if (t && !genericTitle.test(t)) title = t;
    }
    return { title, author, cover: bigCover(cover) };
  }

  // At most one report every 200 ms, and always the latest state.
  let lastTick = -1e9, tickTimer = 0, rateBurst = 0, lastRateFix = -1e9;
  setInterval(() => { rateBurst = 0; }, 1000);
  function tick() {
    const now = performance.now();
    if (now - lastTick < 200) {
      if (!tickTimer) tickTimer = setTimeout(() => { tickTimer = 0; tick(); }, 200 - (now - lastTick));
      return;
    }
    lastTick = now;
    const a = audio();
    if (a) { hook(a); checkResume(a); }
    const m = meta();
    post({
      type: 'state',
      at: Date.now(),
      inited,
      hasAudio: !!a,
      paused: a ? a.paused : true,
      time: a ? num(a.currentTime) : 0,
      duration: a ? num(a.duration) : 0,
      rate: inited ? desiredRate : (a ? (num(a.playbackRate) || 1) : 1),
      volume: inited ? desiredVolume : (a ? num(a.volume) : 1),
      title: m.title,
      author: m.author,
      cover: m.cover,
    });
  }

  wv.addEventListener('message', e => {
    const c = e.data || {};
    const a = audio();
    // You (or synced mode) moved the playhead yourself before the saved-spot check ran: leave it alone.
    if (['seek', 'back30', 'fwd30', 'prev', 'next'].includes(c.action)) resumeDone = true;
    switch (c.action) {
      case 'init':
        inited = true;
        desiredRate = num(c.rate) || 1;
        desiredVolume = Math.min(1, Math.max(0, typeof c.volume === 'number' ? c.volume : 1));
        lockVolume = !!c.lockVolume;
        apply(a);
        break;
      case 'toggle':
        if (a) setPlaying(wanted != null ? !wanted : a.paused, 'toggle'); else report('toggle', 'no audio element yet');
        break;
      case 'play':
        setPlaying(true, 'play');
        break;
      case 'pause':
        setPlaying(false, 'pause');
        break;
      case 'back30':
        if (a) moveTo(num(a.currentTime) - 30, 'back30'); else report('back30', 'no audio element yet');
        break;
      case 'fwd30':
        if (a) moveTo(num(a.currentTime) + 30, 'fwd30'); else report('fwd30', 'no audio element yet');
        break;
      case 'prev':   // Earmark sends a seek when it has the chapter list; this is only the fallback
        report('prev', press('previous-section') ? 'Audible button' : 'no chapter list or button');
        break;
      case 'next':
        report('next', press('next-section') ? 'Audible button' : 'no chapter list or button');
        break;
      case 'seek':
        moveTo(c.value, 'seek');
        break;
      case 'rate':
        desiredRate = num(c.value) || 1;
        if (a) a.playbackRate = desiredRate;
        break;
      case 'volume':
        desiredVolume = Math.min(1, Math.max(0, num(c.value)));
        if (a) a.volume = desiredVolume;
        break;
    }
    setTimeout(tick, 60);
  });

  post({ type: 'ready' });
  log(`player page ${location.pathname}${location.search}`);
  setInterval(tick, 500);
})();
