(() => {
  const key = '__SEARCH_PLAYER_KEY__';
  const post = globalThis.chrome?.webview?.postMessage?.bind(globalThis.chrome.webview);
  if (!post || globalThis[key]) return;

  const documentId = Array.from(crypto.getRandomValues(new Uint32Array(2)), n => n.toString(16)).join('-');
  const media = HTMLMediaElement.prototype;
  const play = media.play, pause = media.pause;
  const listen = EventTarget.prototype.addEventListener;
  const sessionPrototype = globalThis.MediaSession?.prototype;
  const session = () => navigator.mediaSession;
  const actions = new Map(), playing = new Set(), watched = new WeakSet();
  const silencedHere = new WeakSet();
  let held = [], heldSession = false, previous, queued = false;

  const available = el => !el.paused && !el.ended && !el.error;
  const active = () => [...playing].filter(available);
  const sessionPlaying = () => session()?.playbackState === 'playing';
  const sessionReady = () => actions.has('pause') && session()?.playbackState !== 'paused';
  const clean = value => String(value ?? '').trim().slice(0, 256);
  const spotify = window === window.top && location.origin === 'https://open.spotify.com';
  let artwork = '';

  // Keep the image request in the page's profile and security context. Never
  // pass a page-supplied URL to a native downloader or an image decoder.
  function sendCover(request) {
    const src = artwork;
    if (!src) return;
    const image = new Image();
    image.crossOrigin = 'anonymous';
    image.referrerPolicy = 'no-referrer';
    image.onload = () => {
      if (src !== artwork) return;
      try {
        const canvas = document.createElement('canvas');
        canvas.width = canvas.height = 36;
        const ctx = canvas.getContext('2d');
        ctx.drawImage(image, 0, 0, 36, 36);
        const pixels = ctx.getImageData(0, 0, 36, 36).data;
        post(key + ':cover:' + request + ':' + btoa(String.fromCharCode(...pixels)));
      } catch {} // No readable artwork. Keep the tab icon.
    };
    image.src = src;
  }

  function changed() {
    if (queued) return;
    queued = true;
    queueMicrotask(() => {
      queued = false;
      // Check audibility and video pacing together, including muted videos
      // without claiming audio controls for them.
      let audible, silenced, video = false;
      for (const el of playing) {
        if (!available(el)) continue;
        if (!audible && !el.muted && el.volume > 0) audible = el;
        if (!audible && !silenced && silencedHere.has(el)) silenced = el;
        if (el instanceof HTMLVideoElement && el.videoWidth > 0) video = true;
        if (audible && video) break;
      }
      const current = audible || silenced;
      const transport = session(), state = transport?.playbackState;
      const running = Boolean(current || state === 'playing');
      const ready = actions.has('pause') && state !== 'paused';
      const details = running || ready || held.length || heldSession;
      if (!details && !video && previous === undefined) return;
      const metadata = details && transport?.metadata;
      const snapshot = details ? {
        documentId,
        playing: running,
        ready,
        title: clean(metadata?.title) || clean((current || held[0]?.el)?.title),
        artist: clean(metadata?.artist),
        previous: actions.has('previoustrack'),
        next: actions.has('nexttrack')
      } : { documentId, playing: false };
      if (spotify && snapshot.title !== undefined) {
        const images = metadata?.artwork || [];
        const candidate = images.find(item => parseInt(item.sizes, 10) >= 72) || images[0];
        const src = candidate?.src || document.querySelector('[data-testid="now-playing-widget"] img')?.src || '';
        artwork = /^https:\/\/(?:i\.scdn\.co|image-cdn-[a-z0-9-]+\.spotifycdn\.com)\//i.test(src) &&
          src.length <= 1024 ? src : '';
        snapshot.artwork = artwork;
      }
      if (video) snapshot.video = true;
      const value = JSON.stringify(snapshot);
      if (value === previous) return;
      if (previous !== undefined || snapshot.playing || snapshot.ready || snapshot.video) post(key + ':' + value);
      previous = value;
    });
  }

  // play() also installs an element listener for detached and shadow media.
  // The same native event can reach both listeners across a microtask checkpoint.
  const observed = new WeakSet();
  function observe(event) {
    const el = event.target;
    if (!event.isTrusted || !(el instanceof HTMLMediaElement) || observed.has(event)) return;
    observed.add(event);
    if (event.type === 'playing') playing.add(el);
    else if (event.type === 'volumechange') {
      if (!playing.has(el)) return;
    } else if (!playing.delete(el)) return;
    changed();
  }

  const events = ['playing', 'pause', 'ended', 'error', 'emptied', 'loadstart', 'volumechange'];
  for (const name of events) document.addEventListener(name, observe, true);
  // An Audio object or a player in a shadow tree can play outside the document's event path.
  media.play = function (...args) {
    const result = play.apply(this, args);
    if (!watched.has(this)) {
      watched.add(this);
      for (const name of events) listen.call(this, name, observe);
    }
    return result;
  };

  function observeSetter(prototype, name, onChange = changed) {
    const descriptor = Object.getOwnPropertyDescriptor(prototype, name);
    if (!descriptor?.set) return;
    Object.defineProperty(prototype, name, {
      ...descriptor, set(value) { descriptor.set.call(this, value); onChange(this); }
    });
  }

  if (sessionPrototype) {
    const setActionHandler = sessionPrototype.setActionHandler;
    sessionPrototype.setActionHandler = function (action, handler) {
      const result = setActionHandler.call(this, action, handler);
      if (this === session() && ['play', 'pause', 'previoustrack', 'nexttrack'].includes(action)) {
        if (typeof handler === 'function') actions.set(action, handler);
        else actions.delete(action);
        changed();
      }
      return result;
    };
    observeSetter(sessionPrototype, 'metadata');
    observeSetter(sessionPrototype, 'playbackState');
    if (globalThis.MediaMetadata) {
      for (const name of spotify ? ['title', 'artist', 'artwork'] : ['title', 'artist']) {
        observeSetter(MediaMetadata.prototype, name, metadata => {
          if (session()?.metadata === metadata) changed();
        });
      }
    }
  }

  function send(action) {
    const handler = actions.get(action);
    if (!handler) return false;
    try {
      Promise.resolve(handler({ action })).catch(() => {});
      return true;
    } catch { return false; }
  }

  Object.defineProperty(globalThis, key, { value(action, expected, primary, value) {
    if (expected && expected !== documentId) return 0;
    if (action === 'cover' && spotify) {
      sendCover(value);
      return 1;
    }
    if (action === 'position' || action === 'seek' || action === 'volume') {
      const elements = active();
      const el = elements.find(item => !item.muted && item.volume > 0) ||
        elements.find(item => silencedHere.has(item)) || held[0]?.el || elements[0];
      if (!el || el.ended || el.error) return null;
      const duration = Number.isFinite(el.duration) && el.seekable.length ? el.duration : 0;
      if (action === 'position')
        return [duration ? el.currentTime : 0, duration, el.muted ? 0 : el.volume];
      if (!Number.isFinite(value)) return 0;
      if (action === 'seek' && duration)
        el.currentTime = Math.max(0, Math.min(duration, value));
      if (action === 'volume') {
        el.volume = Math.max(0, Math.min(1, value));
        if (value > 0) {
          silencedHere.delete(el);
          el.muted = false;
        } else silencedHere.add(el);
        changed();
      }
      return 1;
    }
    if (action === 'discard') {
      for (const { el } of held) silencedHere.delete(el);
      held = [];
      heldSession = false;
    } else if (action === 'pause' || action === 'hush') {
      const elements = [...new Set([...active(), ...document.querySelectorAll('audio,video')])].filter(available);
      if (action === 'hush') {
        const handled = primary && (elements.length > 0 || sessionPlaying() || sessionReady()) && send('pause');
        for (const el of elements) pause.call(el);
        changed();
        return elements.length || Number(handled);
      }
      held = elements.map(el => ({ el, src: el.currentSrc, stream: el.srcObject, connected: el.isConnected }));
      heldSession = primary && (elements.length > 0 || sessionPlaying() || sessionReady()) && send('pause');
      if (!heldSession) for (const el of elements) pause.call(el);
      changed();
      return elements.length || Number(heldSession);
    } else if (action === 'play') {
      const elements = held.filter(({ el, src, stream, connected }) =>
        !el.ended && !el.error && el.currentSrc === src && el.srcObject === stream && (!connected || el.isConnected));
      const handled = heldSession && (held.length === 0 || elements.length > 0) && send('play');
      heldSession = false;
      held = [];
      if (!handled) for (const { el } of elements) if (el.paused) play.call(el).catch(() => {});
      changed();
      return elements.length || Number(handled);
    } else {
      return Number(send(action));
    }
    changed();
    return 0;
  } });
})();
