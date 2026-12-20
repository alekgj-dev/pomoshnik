// Pomoshnik YouTube helper: page script.
//
// The app (YouTubePlayer.cs) evaluates this whole file in a youtube.com tab over CDP and calls one function of the
// object it returns, e.g.  (<this file>).results(8).  Used by the in-app tools youtube_play and youtube_control, so
// playing a song is one tool call instead of several agent steps.
//
// REPAIRING AFTER A YOUTUBE CHANGE: edit the SELECTORS below (or the functions), raise VERSION, save. The app reads
// this file again on every call: no rebuild, no restart. Check with  Pomoshnik.exe --test-tool youtube_play "{\"query\":\"Тоше Проески\"}"
(() => {
  const VERSION = '2026-12-20.1';

  // ------------------------------------------------------------------ SELECTORS (edit here)
  const SELECTORS = {
    // One search result (video). Newer layouts use lockup view models.
    result: 'ytd-video-renderer, yt-lockup-view-model',
    // Inside a result.
    title: 'a#video-title, a.ytLockupMetadataViewModelTitle, a.yt-lockup-metadata-view-model__title, h3 a',
    channel: 'ytd-channel-name #text, #channel-name #text, yt-content-metadata-view-model a, .yt-content-metadata-view-model__metadata-row a',
    // Mixes and playlists among the results (skipped: he asked for a song, not a 50-song list).
    playlist: 'yt-collection-thumbnail-view-model, ytd-playlist-renderer, ytd-radio-renderer',
    duration: 'ytd-thumbnail-overlay-time-status-renderer #text, badge-shape .yt-badge-shape__text, .badge-shape-wiz__text, yt-thumbnail-badge-view-model',
    // Ads and Shorts shelves in the results (skipped).
    adContainer: 'ytd-ad-slot-renderer, ytd-promoted-video-renderer, ytd-in-feed-ad-layout-renderer, ytd-search-pyv-renderer',
    shortsContainer: 'ytd-reel-shelf-renderer, ytm-shorts-lockup-view-model, ytd-rich-shelf-renderer[is-shorts]',
    // The player.
    player: '#movie_player',
    video: 'video.html5-main-video, #movie_player video, video',
    skipAd: '.ytp-skip-ad-button, .ytp-ad-skip-button, .ytp-ad-skip-button-modern, button[id^="skip-button"], .ytp-ad-skip-button-container button',
    nextButton: '.ytp-next-button',
    consentButton: 'button[aria-label^="Accept all"], button[aria-label^="Прифати ги сите"], form[action*="consent"] button',
    // Ad guard (guard() below). A video ad is playing: the player has ad-showing/ad-interrupting, or the ad's own
    // player overlay (countdown, "Sponsored", the ad's link) is visible.
    adShowing: '.html5-video-player.ad-showing, .html5-video-player.ad-interrupting',
    adOverlay: '.ytp-ad-player-overlay, .ytp-ad-player-overlay-layout, .ytp-ad-player-overlay-instream-info',
    // Banner overlay ads over the video (silent): closed with their X.
    overlayAd: '.ytp-ad-overlay-slot, .ytp-ad-overlay-container, .ytp-ad-overlay-image',
    overlayAdClose: '.ytp-ad-overlay-close-button, .ytp-ad-overlay-close-container button',
    // YouTube's "Ad blockers are not allowed on YouTube" enforcement dialog (reported, never fought).
    enforcement: 'ytd-enforcement-message-view-model, tp-yt-paper-dialog #enforcement-message',
    enforcementDialogs: 'tp-yt-paper-dialog, yt-dialog-view-model, ytd-popup-container',
  };
  // The enforcement dialog's text (the element name has changed before; the text is the fallback).
  const ENFORCEMENT_TEXT = /ad ?blockers? (are not allowed|violate)|блокатор(и|ите) на реклами/i;

  const txt = el => ((el && (el.innerText || el.textContent)) || '').replace(/ /g, ' ').trim();
  const player = () => document.querySelector(SELECTORS.player);
  const video = () => document.querySelector(SELECTORS.video);
  const api = (name, ...args) => {
    const p = player();
    return p && typeof p[name] === 'function' ? p[name](...args) : undefined;
  };

  // ------------------------------------------------------------------ results: the first real videos of a search page
  function results(max) {
    const consent = document.querySelector(SELECTORS.consentButton);
    if (consent && /consent/.test(location.host + location.pathname)) { consent.click(); return { version: VERSION, status: 'consent', items: [] }; }
    const seen = new Set();
    const items = [];
    let candidates = 0, ads = 0, shorts = 0, playlists = 0;
    for (const r of document.querySelectorAll(SELECTORS.result)) {
      candidates++;
      if (r.closest(SELECTORS.adContainer)) { ads++; continue; }
      if (r.closest(SELECTORS.shortsContainer)) { shorts++; continue; }
      if (r.querySelector(SELECTORS.playlist)) { playlists++; continue; }
      const a = r.querySelector(SELECTORS.title) || r.querySelector('a[href*="/watch?v="]');
      if (!a) continue;
      const href = a.href || '';
      if (/\/shorts\//.test(href)) { shorts++; continue; }
      const m = href.match(/[?&]v=([\w-]{11})/);
      if (!m || seen.has(m[1])) continue;
      if (/sponsored|спонзорирано|^ad\b/i.test(txt(r.querySelector('[class*="badge"]')))) { ads++; continue; }
      seen.add(m[1]);
      const title = (a.getAttribute('title') || txt(a)).trim();
      const channel = (txt(r.querySelector(SELECTORS.channel)).split('\n')[0] || '').trim();
      const duration = (txt(r.querySelector(SELECTORS.duration)).match(/\d+(:\d{2}){1,2}/) || [''])[0];
      const live = /live|во живо|uživo/i.test(txt(r.querySelector('[class*="badge"]')));
      items.push({ id: m[1], url: 'https://www.youtube.com/watch?v=' + m[1], title, channel, duration, live });
      if (items.length >= max) break;
    }
    return { version: VERSION, status: 'ok', url: location.href, items, diagnostics: { candidates, ads, shorts, playlists, parsed: items.length } };
  }

  // ------------------------------------------------------------------ search: the fast path (no page rendering)
  // Fetches the search page's HTML from inside any youtube.com tab (his cookies, so consent and language are as in
  // his browser) and reads the result list from the embedded ytInitialData JSON. About 1-2 s instead of the 5-10 s
  // the results page needs to render. Returns the same shape as results(); the app falls back to results() if this
  // finds nothing (YouTube changed its data). Ads (adSlotRenderer etc.), Shorts and Mixes/playlists are skipped
  // because only plain videos are collected.
  async function search(query, max) {
    const html = await (await fetch('/results?search_query=' + encodeURIComponent(query), { credentials: 'include' })).text();
    const m = html.match(/var ytInitialData = (\{.*?\});<\/script>/s);
    if (!m) return { version: VERSION, status: 'no_data', items: [], diagnostics: { htmlLength: html.length } };
    const items = [];
    const seen = new Set();
    const skip = /^(adSlotRenderer|promotedVideoRenderer|searchPyvRenderer|reelShelfRenderer|shortsLockupViewModel|gridShelfViewModel)$/;
    const add = (id, title, channel, duration, live) => {
      if (!id || seen.has(id) || items.length >= max) return;
      seen.add(id);
      items.push({ id, url: 'https://www.youtube.com/watch?v=' + id, title: title || '', channel: channel || '', duration: duration || '', live: !!live });
    };
    const walk = node => {
      if (!node || typeof node !== 'object' || items.length >= max) return;
      if (Array.isArray(node)) { node.forEach(walk); return; }
      for (const [key, value] of Object.entries(node)) {
        if (skip.test(key)) continue;
        if (key === 'videoRenderer') {
          const v = value;
          const badges = JSON.stringify(v.badges || []);
          add(v.videoId, v.title?.runs?.[0]?.text, v.ownerText?.runs?.[0]?.text, v.lengthText?.simpleText, /LIVE/.test(badges));
        } else if (key === 'lockupViewModel' && value.contentType === 'LOCKUP_CONTENT_TYPE_VIDEO') {
          const md = value.metadata?.lockupMetadataViewModel;
          const channel = md?.metadata?.contentMetadataViewModel?.metadataRows?.[0]?.metadataParts?.[0]?.text?.content;
          const duration = (JSON.stringify(value.contentImage || {}).match(/"text":"(\d+(?::\d{2}){1,2})"/) || [])[1];
          add(value.contentId, md?.title?.content, channel, duration, false);
        } else {
          walk(value);
        }
      }
    };
    walk(JSON.parse(m[1]));
    return { version: VERSION, status: 'ok', url: location.href, items, diagnostics: { source: 'ytInitialData', parsed: items.length } };
  }

  // ------------------------------------------------------------------ state of the player
  function state() {
    ensureGuard();
    const v = video();
    const p = player();
    const g = guardInAd();
    const data = api('getVideoData') || {};
    return {
      version: VERSION,
      hasVideo: !!v,
      url: location.href,
      title: data.title || document.title.replace(/ - YouTube$/, ''),
      channel: data.author || '',
      time: v ? v.currentTime : 0,
      duration: v && isFinite(v.duration) ? v.duration : (api('getDuration') || 0),
      paused: v ? v.paused : true,
      // During an ad the guard keeps the video muted; report his own setting (restored when the ad ends).
      muted: g ? g.saved.muted : (v ? v.muted : false),
      volume: g ? Math.round(g.saved.volume * 100) : (v ? Math.round(v.volume * 100) : 0),
      ad: !!(g || (p && p.classList.contains('ad-showing'))),
    };
  }

  // ------------------------------------------------------------------ ensurePlaying: unmute, play, skip ads
  function ensurePlaying() {
    const v = video();
    if (!v) return state();
    ensureGuard();
    const skip = document.querySelector(SELECTORS.skipAd);
    if (skip) skip.click();
    const g = guardInAd();
    if (g) {
      // An ad: the guard keeps it muted; sound comes back (unmuted) when the ad ends.
      g.saved.muted = false;
      if (g.saved.volume === 0) g.saved.volume = 1;
    } else {
      if (v.muted) { v.muted = false; api('unMute'); }
      if (v.volume === 0) v.volume = 1;
    }
    if (v.paused) { const r = v.play(); if (r && r.catch) r.catch(() => {}); api('playVideo'); }
    return state();
  }

  // ------------------------------------------------------------------ guard: no YouTube ad is ever heard
  // Installed once per tab (window.__pomoshnikAdGuard), by any call of this script in a youtube.com page (state,
  // ensurePlaying, control, guard). It lives in the page, so it survives YouTube's in-page (SPA) navigations; after a
  // full page load the app installs it again (YouTubePlayer's guard loop calls guard() every second or two). A newer
  // VERSION of this file replaces an older guard and keeps its counters.
  //
  // Every 250 ms, and at once when the player's class changes (MutationObserver): while an ad shows, mute the video
  // (his mute state and volume are saved first), click Skip when it is there, otherwise jump to the ad's end
  // (when its duration is known). When the ad ends, his saved mute state and volume are put back exactly, and kept
  // for 2 s (YouTube re-applies its own stored volume when the video starts). The guard never touches the sound
  // outside an ad, so a mute by him (or by youtube_control) stands. A youtube_control mute/volume change during an ad
  // changes the saved state instead (applied when the ad ends).
  // Banner overlay ads are closed. The "ad blockers are not allowed" dialog is only reported (event 'enforcement').
  // guard() returns the counters and the events since the last call (the app writes them to its log).
  const GUARD_KEY = '__pomoshnikAdGuard';
  const shown = el => !!(el && el.getClientRects().length && getComputedStyle(el).visibility !== 'hidden');

  function guardInAd() {
    const g = window[GUARD_KEY];
    return g && g.inAd && g.saved ? g : null;
  }

  function ensureGuard() {
    const old = window[GUARD_KEY];
    if (old && old.version === VERSION) return old;
    if (old && typeof old.stop === 'function') old.stop();
    const g = {
      version: VERSION,
      counts: old && old.counts ? old.counts : { ads: 0, skipped: 0, jumped: 0, muted: 0, overlays: 0, enforcement: 0 },
      events: old && old.events ? old.events : [],
      inAd: old ? !!old.inAd : false,
      saved: old ? old.saved || null : null,
      enforcementShown: old ? !!old.enforcementShown : false,
      adStarted: old ? old.adStarted || 0 : 0,
      restoreUntil: 0, lastSkip: 0, lastJump: 0, ticks: 0,
      contentSrc: old ? old.contentSrc || '' : '', adSrc: '', adSrcSince: 0,
      adSkipped: false, adJumped: false, adMuted: false,
      timer: 0, observer: null, observed: null,
    };
    const log = (type, extra) => {
      g.events.push(Object.assign({ type, at: Date.now(), url: location.href }, extra || {}));
      if (g.events.length > 50) g.events.shift();
    };
    const applySaved = (v, s) => {
      if (v.volume !== s.volume) v.volume = s.volume;
      if (v.muted !== s.muted) v.muted = s.muted;
      api('setVolume', Math.round(s.volume * 100));
      api(s.muted ? 'mute' : 'unMute');
    };
    g.tick = () => {
      try {
        g.ticks++;
        const p = player();
        if (p && g.observed !== p) {
          if (g.observer) g.observer.disconnect();
          g.observer = new MutationObserver(() => g.tick());
          g.observer.observe(p, { attributes: true, attributeFilter: ['class'] });
          g.observed = p;
        }
        const v = video();
        const now = Date.now();
        const adSrcSettled = (el, t) => {
          const src = el.currentSrc || el.src || '';
          if (!src || src === g.contentSrc) return false;
          // Song not seen yet (a pre-roll on a new page): jump only when the ad's own overlay shows and the media is
          // ad-length; a server-inserted ad shares the song's media, and jumping there would skip the song.
          if (!g.contentSrc && !(shown(document.querySelector(SELECTORS.adOverlay)) && el.duration < 125)) return false;
          if (src !== g.adSrc) { g.adSrc = src; g.adSrcSince = t; }
          return t - g.adSrcSince >= 300;
        };
        const ad = !!(document.querySelector(SELECTORS.adShowing) || shown(document.querySelector(SELECTORS.adOverlay)));
        if (ad && v) {
          if (!g.inAd) {
            g.inAd = true;
            g.saved = { muted: v.muted, volume: v.volume };
            g.adStarted = now; g.adSkipped = g.adJumped = g.adMuted = false;
            g.counts.ads++;
            log('ad_start', { muted: v.muted, volume: Math.round(v.volume * 100) });
          }
          if (!v.muted) {
            v.muted = true;
            if (!g.adMuted) { g.adMuted = true; g.counts.muted++; }
          }
          const skip = [...document.querySelectorAll(SELECTORS.skipAd)].find(shown);
          if (skip) {
            if (now - g.lastSkip > 500) {
              g.lastSkip = now;
              skip.click();
              if (!g.adSkipped) { g.adSkipped = true; g.counts.skipped++; log('ad_skip_clicked'); }
            }
          } else if (adSrcSettled(v, now) && v.readyState >= 1 && isFinite(v.duration) && v.duration > 0 && v.currentTime < v.duration - 0.3 && now - g.lastJump > 1000) {
            // Only on the ad's own media: never on the song (its source was remembered outside the ad), and only after
            // the source has been stable for 300 ms (the class can change a moment before the source does).
            g.lastJump = now;
            v.currentTime = Math.max(0, v.duration - 0.1);
            if (!g.adJumped) { g.adJumped = true; g.counts.jumped++; log('ad_jumped_to_end', { duration: Math.round(v.duration) }); }
          }
        } else if (v && !g.inAd && !v.paused && v.currentTime > 0) {
          g.contentSrc = v.currentSrc || v.src || g.contentSrc;
        }
        if (!ad && g.inAd) {
          g.inAd = false;
          const s = g.saved;
          if (v && s) applySaved(v, s);
          g.restoreUntil = now + 2000;
          log('ad_end', { seconds: Math.round((now - g.adStarted) / 100) / 10, skipped: g.adSkipped, jumped: g.adJumped, mutedByGuard: g.adMuted,
                          restoredMuted: s ? s.muted : null, restoredVolume: s ? Math.round(s.volume * 100) : null });
        } else if (!ad && g.saved && now < g.restoreUntil && v) {
          // YouTube applies its stored volume as the video starts: keep his pre-ad state for 2 s.
          if (v.muted !== g.saved.muted || Math.abs(v.volume - g.saved.volume) > 0.01) applySaved(v, g.saved);
        } else if (!ad && g.saved && now >= g.restoreUntil) {
          g.saved = null;
        }

        const close = [...document.querySelectorAll(SELECTORS.overlayAdClose)].find(shown);
        if (close && [...document.querySelectorAll(SELECTORS.overlayAd)].some(shown)) {
          close.click(); g.counts.overlays++; log('overlay_closed');
        }

        if (g.ticks % 4 === 0) { // about once a second
          let found = [...document.querySelectorAll(SELECTORS.enforcement)].some(shown);
          if (!found) for (const d of document.querySelectorAll(SELECTORS.enforcementDialogs))
            if (shown(d) && ENFORCEMENT_TEXT.test(txt(d))) { found = true; break; }
          if (found && !g.enforcementShown) { g.counts.enforcement++; log('enforcement', { text: txt(document.querySelector(SELECTORS.enforcement)).slice(0, 200) }); }
          g.enforcementShown = found;
        }
      } catch (e) {
        if (g.events.length < 50) log('error', { message: String(e && e.message || e).slice(0, 200) });
      }
    };
    g.stop = () => {
      clearInterval(g.timer);
      if (g.observer) g.observer.disconnect();
    };
    g.timer = setInterval(g.tick, 250);
    window[GUARD_KEY] = g;
    log('installed', { replaced: old ? old.version || '?' : null });
    g.tick();
    return g;
  }

  function guard() {
    const g = ensureGuard();
    return { version: VERSION, inAd: g.inAd, enforcement: g.enforcementShown, counts: g.counts, events: g.events.splice(0) };
  }

  // ------------------------------------------------------------------ control: one action on the playing video
  function control(action) {
    const v = video();
    if (!v) return { status: 'no_video' };
    const guardState = ensureGuard();
    const g = guardInAd();
    if (!g && /^(mute|volume_up|volume_down)$/.test(action)) { guardState.saved = null; guardState.restoreUntil = 0; } // his change wins
    switch (action) {
      case 'pause': v.pause(); api('pauseVideo'); break;
      case 'play': ensurePlaying(); break;
      case 'next': {
        const b = document.querySelector(SELECTORS.nextButton);
        if (b) b.click(); else api('nextVideo');
        break;
      }
      case 'previous':
        if (v.currentTime > 5) v.currentTime = 0;
        else if (api('previousVideo') === undefined) history.back();
        break;
      case 'volume_up': case 'volume_down': {
        const step = action === 'volume_up' ? 0.15 : -0.15;
        if (g) { g.saved.muted = false; g.saved.volume = Math.min(1, Math.max(0.05, g.saved.volume + step)); break; } // applied after the ad
        v.muted = false; api('unMute');
        v.volume = Math.min(1, Math.max(0.05, v.volume + step));
        api('setVolume', Math.round(v.volume * 100));
        break;
      }
      case 'mute':
        if (g) { g.saved.muted = !g.saved.muted; break; } // his choice wins when the ad ends; the ad stays muted
        v.muted = !v.muted; api(v.muted ? 'mute' : 'unMute');
        break;
      case 'forward': v.currentTime = Math.min((v.duration || 1e9) - 1, v.currentTime + 10); break;
      case 'back': v.currentTime = Math.max(0, v.currentTime - 10); break;
      case 'status': break;
      default: return { status: 'unknown_action' };
    }
    return Object.assign({ status: 'ok' }, state());
  }

  return { version: VERSION, search, results, state, ensurePlaying, control, guard };
})()
