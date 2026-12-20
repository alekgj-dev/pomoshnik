// Pomoshnik YouTube helper: page script.
//
// The app (YouTubePlayer.cs) evaluates this whole file in a youtube.com tab over CDP and calls one function of the
// object it returns, e.g.  (<this file>).results(8).  Used by the in-app tools youtube_play and youtube_control, so
// playing a song is one tool call instead of several agent steps.
//
// REPAIRING AFTER A YOUTUBE CHANGE: edit the SELECTORS below (or the functions), raise VERSION, save. The app reads
// this file again on every call: no rebuild, no restart. Check with  Pomoshnik.exe --test-tool youtube_play "{\"query\":\"Тоше Проески\"}"
(() => {
  const VERSION = '2026-12-19.2';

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
  };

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
    const v = video();
    const p = player();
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
      muted: v ? v.muted : false,
      volume: v ? Math.round(v.volume * 100) : 0,
      ad: !!(p && p.classList.contains('ad-showing')),
    };
  }

  // ------------------------------------------------------------------ ensurePlaying: unmute, play, skip ads
  function ensurePlaying() {
    const v = video();
    if (!v) return state();
    const skip = document.querySelector(SELECTORS.skipAd);
    if (skip) skip.click();
    if (v.muted) { v.muted = false; api('unMute'); }
    if (v.volume === 0) v.volume = 1;
    if (v.paused) { const r = v.play(); if (r && r.catch) r.catch(() => {}); api('playVideo'); }
    return state();
  }

  // ------------------------------------------------------------------ control: one action on the playing video
  function control(action) {
    const v = video();
    if (!v) return { status: 'no_video' };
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
        v.muted = false; api('unMute');
        v.volume = Math.min(1, Math.max(0.05, v.volume + step));
        api('setVolume', Math.round(v.volume * 100));
        break;
      }
      case 'mute': v.muted = !v.muted; api(v.muted ? 'mute' : 'unMute'); break;
      case 'forward': v.currentTime = Math.min((v.duration || 1e9) - 1, v.currentTime + 10); break;
      case 'back': v.currentTime = Math.max(0, v.currentTime - 10); break;
      case 'status': break;
      default: return { status: 'unknown_action' };
    }
    return Object.assign({ status: 'ok' }, state());
  }

  return { version: VERSION, search, results, state, ensurePlaying, control };
})()
