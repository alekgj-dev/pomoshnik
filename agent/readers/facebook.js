// Pomoshnik Facebook reader: page script.
//
// The app (FacebookReader.cs) evaluates this whole file in the facebook.com tab over CDP and calls one of the
// functions in the object it returns, e.g.  (<this file>).extract(["p1"], 3).  Nothing is left on the page except
// a data-pomoshnik-key attribute on each post element.
//
// REPAIRING THE READER AFTER A FACEBOOK CHANGE: edit the SELECTORS and PATTERNS below (or the functions), raise
// VERSION, save. The app reads this file again on every call: no rebuild, no restart. Check the result with
//   Pomoshnik.exe --test-reader
// which prints the diagnostics and what would be spoken for the first posts.
//
// Selectors prefer accessibility attributes (role, aria-*, data-ad-rendering-role) over class names, which Facebook
// changes constantly. Return values must be plain JSON (they come back with returnByValue).
(() => {
  const VERSION = '2026-12-20.1';

  // ------------------------------------------------------------------ SELECTORS (edit here)
  const SELECTORS = {
    // Classic news feed container (older / groups / pages layout).
    feed: '[role="feed"]',
    // Main column containing the 2026 Home feed (when [role="feed"] is absent).
    main: '[role="main"]',
    // A post inside a feed child (when the child itself is only a wrapper).
    postInUnit: '[aria-posinset], [role="article"]:not([aria-label^="Comment"]):not([aria-label^="Коментар"])',
    // Posts when [role="feed"] is absent or has no usable direct children.
    postFallback: '[aria-posinset]',
    // The author element / heading of a post.
    profileName: '[data-ad-rendering-role="profile_name"]',
    authorHeading: 'h2, h3, h4',
    // The post text, when Facebook marks it.
    message: '[data-ad-preview="message"], [data-ad-comet-preview="message"], [data-ad-rendering-role="story_message"]',
    // Fallback text blocks, and what is not post text.
    textBlock: 'div[dir="auto"], span[dir="auto"]',
    notText: 'h2,h3,h4,[role="button"],[role="toolbar"],[aria-hidden="true"],form,a,ul',
    // Logged out / login page.
    loginForm: 'input[name="pass"], form[action*="/login"], #login_form, [data-testid="royal_login_form"]',
    // Action buttons (2026 data-ad-rendering-role markers).
    likeRole: '[data-ad-rendering-role="like_button"]',
    commentRole: '[data-ad-rendering-role="comment_button"]',
    // A comment box and the comment articles.
    commentBox: '[contenteditable="true"][role="textbox"]',
    dialog: '[role="dialog"]',
    closeDialog: '[aria-label="Close"], [aria-label="Затвори"]',
    adLink: 'a[href*="/ads/about"], a[href^="/ads/"], a[href*="facebook.com/ads/"]',
    adCarouselRole: '[data-ad-rendering-role="cta-0"]',
  };

  // ------------------------------------------------------------------ PATTERNS (English and Macedonian UI)
  const MONTHS = 'january|february|march|april|may|june|july|august|september|october|november|december|jan|feb|mar|apr|jun|jul|aug|sep|sept|oct|nov|dec|' +
                 'јануари|февруари|март|април|мај|јуни|јули|август|септември|октомври|ноември|декември';
  const PATTERNS = {
    // «2h», «2 ч», «10 hours ago», «Just now», «Yesterday at 6:30 PM», «Вчера во 18:30», «3 декември во 10:00», «December 9 at 4:46 PM»
    time: new RegExp(
      '^(\\d+\\s*(s|sec|secs|seconds?|m|min|mins|minutes?|h|hr|hrs|hours?|d|days?|w|wk|wks|weeks?|y|yr|yrs|years?|сек|секунд[аи]|мин|минут[аи]|ч|час[аови]*|д|ден[аови]*|н|нед|недел[аи]|г|год|годин[аи])(\\.|\\s+ago)?|' +
      'пред\\s+\\d+\\s+(сек|секунд[аи]|мин|минут[аи]|ч|час[аови]*|д|ден[аови]*|н|нед|недел[аи]|г|год|годин[аи])\\.?|' +
      'just now|сега|штотуку|yesterday( at .*)?|вчера( во .*)?|' +
      '\\d{1,2}\\.?\\s+(' + MONTHS + ')\\b.*|(' + MONTHS + ')\\s+\\d{1,2}\\b.*)$',
      'iu'
    ),
    seeMore: /^(see more|види повеќе|прикажи повеќе|повеќе|…\s*see more|… види повеќе)$/i,
    sponsored: /^(ad|оглас|sponsored|спонзорирано|спонзорирана|спонзориран|реклама|paid partnership|платено партнерство)$/i,
    callToAction: /^(learn more|shop now|sign up|install now|book now|download|get offer|order now|contact us|apply now|send message|watch more|дознај повеќе|купи сега|регистрирај се|инсталирај|резервирај|преземи|нарачај|испрати порака)$/i,
    carousel: /^(reels|people you may know|suggested groups|groups you might like|луѓе што можеби ги познавате|предложени групи|рилс)/i,
    carouselButton: /^(add friend |reel by |remove recommendation for |додај пријател)/i,
    suggested: /suggested for you|предложено за вас|препорачано за вас/i,
    comments: /(^|\n|,)\s*([\d.,]+\s*[KkКкMМ]?)\s+(comments?|коментари|коментар)\s*(\n|$)/i,
    shares: /(^|\n|,)\s*([\d.,]+\s*[KkКкMМ]?)\s+(shares?|споделувања|споделување)\s*(\n|$)/i,
    allReactions: /^(all reactions|сите реакции)[:\s]+([\d.,]+\s*[KkКкMМ]?)/i,
    reactionType: /^[^:]{2,20}:\s*([\d.,]+\s*[KkКкMМ]?)\s+(people|person|лица|лице|луѓе|човек)/i,
    commentLabel: /^(comment|reply|коментар|одговор)/i,
    openComments: /^(\d[\d.,]*\s*[KkКк]?\s+(comments?|коментари|коментар)|view more comments|view all comments|comment on .+|прикажи повеќе коментари|види повеќе коментари|прикажи ги сите коментари|коментирај на .+)$/i,
    like: /^(like|react with like\b|ми се допаѓа|допаѓа ми се|допаѓање|реагирај со ми се допаѓа)/i,
    unlike: /^(remove like|unlike|remove reaction|отстрани го допаѓањето|не ми се допаѓа)/i,
    commentButton: /^(comment|leave a comment|write a comment|коментирај|остави коментар|напиши коментар)/i,
    replyBox: /^(write a reply|напиши одговор)/i,
    feedHeading: /^(feed posts|news feed|објави во лентата|објави)$/i,
    translationNoise: /\n?(see original|rate this translation|see translation|прикажи оригинал|оцени го преводот|види превод|прикажи превод)(\s*\n?)*$/gi,
  };

  // ------------------------------------------------------------------ helpers
  const sleep = ms => new Promise(r => setTimeout(r, ms));
  const cleanSpaces = s => (s || '').replace(/[\u00a0\u202f]/g, ' ').replace(/[\u034f\u200b-\u200d\u2060\ufeff]/g, '');
  const txt = el => cleanSpaces((el && (el.innerText || el.textContent)) || '').trim();
  const findPost = key => document.querySelector('[data-pomoshnik-key=' + JSON.stringify(key) + ']');
  const inNestedArticle = (el, root) => {
    const a = el.parentElement && el.parentElement.closest('[role="article"]');
    return !!a && a !== root && root.contains(a);
  };

  // Visible text of an element with aria-hidden="true" decoy nodes (e.g. 44x "Facebook") stripped out.
  function visibleText(el) {
    if (!el) return '';
    try {
      const clone = el.cloneNode(true);
      clone.querySelectorAll('[aria-hidden="true"], script, style').forEach(n => n.remove());
      return cleanSpaces(clone.innerText || clone.textContent || '').replace(/[ \t]+\n/g, '\n').replace(/\n{3,}/g, '\n\n').trim();
    } catch (e) {
      return txt(el);
    }
  }

  // Resolve aria-labelledby IDs into clean human-readable labels (Facebook puts clean timestamps and "Ad" here for screen readers).
  function labelledByText(el) {
    const raw = el && el.getAttribute('aria-labelledby');
    if (!raw) return '';
    return cleanSpaces(raw.split(/\s+/).map(id => {
      const target = document.getElementById(id);
      return target ? (target.textContent || '') : '';
    }).join(' ')).trim();
  }

  // Collect all resolved aria-labelledby strings inside a post (timestamps, "Ad", CTAs).
  function postLabelledByStrings(root) {
    const seen = new Set();
    const out = [];
    for (const el of root.querySelectorAll('a[aria-labelledby], span[aria-labelledby]')) {
      if (inNestedArticle(el, root)) continue;
      const t = labelledByText(el);
      if (t && !seen.has(t)) { seen.add(t); out.push(t); }
      if (out.length >= 25) break;
    }
    return out;
  }

  // Reconstruct flex-ordered visible characters when Facebook hides decoy letters via position:absolute.
  function deobfuscate(el) {
    if (!el) return '';
    const leaves = [...el.querySelectorAll('span')].filter(s => s.children.length === 0 && (s.textContent || '').length > 0);
    if (leaves.length < 4) return txt(el);
    const visible = [];
    for (const s of leaves) {
      const cs = getComputedStyle(s);
      if (cs.position === 'absolute' || cs.display === 'none' || cs.visibility === 'hidden' || cs.opacity === '0') continue;
      const r = s.getBoundingClientRect();
      if (r.width === 0 || r.height === 0) continue;
      const t = cleanSpaces(s.textContent);
      if (!t) continue;
      visible.push({ order: parseInt(cs.order, 10) || 0, x: r.left, t });
    }
    if (visible.length === 0) return txt(el);
    visible.sort((a, b) => (a.order - b.order) || (a.x - b.x));
    return visible.map(v => v.t).join('').trim();
  }

  function parseCompactCount(s) {
    const m = cleanSpaces(s).trim().match(/^([\d.,]+)\s*([KkКкMМ])?$/);
    if (!m) return 0;
    const raw = m[1];
    const suffix = (m[2] || '').toUpperCase();
    let num;
    if (suffix) num = parseFloat(raw.replace(',', '.')) || 0;
    else num = parseInt(raw.replace(/[.,]/g, ''), 10) || 0;
    if (suffix === 'K' || suffix === 'К') return Math.round(num * 1000);
    if (suffix === 'M' || suffix === 'М') return Math.round(num * 1000000);
    return Math.round(num);
  }

  function formatCompactCount(n) {
    if (n >= 1000000) return (n / 1000000).toFixed(1).replace(/\.0$/, '') + 'M';
    if (n >= 1000) return (n / 1000).toFixed(1).replace(/\.0$/, '') + 'K';
    return String(n);
  }

  const isVisible = el => {
    if (!el) return false;
    const cs = getComputedStyle(el);
    if (cs.display === 'none' || cs.visibility === 'hidden' || cs.opacity === '0') return false;
    const r = el.getBoundingClientRect();
    return r.width > 1 && r.height > 1;
  };
  const isMedia = img => {
    const r = img.getBoundingClientRect();
    const w = Math.max(r.width, img.width || 0);
    return w >= 120 && !/emoji|rsrc\.php/.test(img.src || '') && !img.closest(SELECTORS.authorHeading) && !img.closest(SELECTORS.profileName);
  };
  const outsideLink = a => {
    try {
      if (/l\.facebook\.com\/l\.php/.test(a.href)) return true;
      const host = new URL(a.href).hostname;
      return /^https?:/.test(a.href) && !/(^|\.)facebook\.com$|(^|\.)fb\.(com|me)$/.test(host);
    } catch (e) { return false; }
  };
  const loggedOut = () => !!document.querySelector(SELECTORS.loginForm) || /\/login|\/checkpoint|\/recover/.test(location.pathname);

  // Locate the feed container across both classic ([role="feed"]) and 2026 Home ([role="main"] + [aria-posinset]) layouts.
  function findFeed() {
    const classic = document.querySelector(SELECTORS.feed);
    if (classic) return classic;
    const main = document.querySelector(SELECTORS.main) || document.body;
    const posEls = [...main.querySelectorAll(SELECTORS.postFallback)];
    if (posEls.length >= 2) {
      let p = posEls[0].parentElement;
      while (p && p !== main && !posEls.every(e => p.contains(e))) p = p.parentElement;
      return p || main;
    }
    if (posEls.length === 1) return posEls[0].parentElement || main;
    const feedH3 = [...main.querySelectorAll('h3')].find(h => PATTERNS.feedHeading.test(txt(h)));
    if (feedH3 && feedH3.parentElement) return feedH3.parentElement;
    if (main.querySelector(SELECTORS.profileName)) return main;
    return null;
  }

  function feedRoots(feed) {
    // Prefer explicit [aria-posinset] items when present (2026 Home feed puts every unit in aria-posinset).
    const posEls = [...feed.querySelectorAll(SELECTORS.postFallback)].filter(el => !inNestedArticle(el, feed));
    if (posEls.length > 0) return posEls;
    let roots = [...feed.children].map(c =>
      c.matches('[aria-posinset], [role="article"]') ? c : c.querySelector(SELECTORS.postInUnit) || c);
    return roots.filter((r, i) => roots.indexOf(r) === i);
  }

  function hashKey(s) {
    let h = 0;
    for (let i = 0; i < s.length; i++) h = (h * 31 + s.charCodeAt(i)) | 0;
    return 'p' + (h >>> 0).toString(36);
  }

  function extractAuthor(root) {
    const pn = root.querySelector(SELECTORS.profileName);
    if (pn && !inNestedArticle(pn, root)) {
      const link = pn.querySelector('a');
      const raw = link ? visibleText(link) : visibleText(pn);
      const firstLine = (raw.split('\n')[0] || '').split('·')[0].replace(/\s*Verified account.*$/i, '').trim();
      if (firstLine) return firstLine.slice(0, 150);
    }
    let author = labelledByText(root);
    const header = root.querySelector(SELECTORS.authorHeading);
    if (!author && header && !inNestedArticle(header, root)) author = visibleText(header);
    author = (author.split('\n')[0] || '').split('·')[0].replace(/\s*Verified account.*$/i, '').trim().slice(0, 150);
    return author;
  }

  // ------------------------------------------------------------------ extract: the next new posts
  async function extract(known, maxNew) {
    const diagnostics = { version: VERSION, url: location.href, candidates: 0, parsed: 0, ads: 0, carousels: 0, placeholders: 0, empty: 0, known: 0 };
    if (loggedOut()) return { version: VERSION, status: 'logged_out', posts: [], diagnostics };
    const feed = findFeed();
    if (!feed) return { version: VERSION, status: 'no_feed', posts: [], diagnostics };

    const roots = feedRoots(feed);
    diagnostics.candidates = roots.length;
    const posts = [];
    let fresh = 0;
    for (const root of roots) {
      if (fresh >= maxNew) break;
      const cleanAll = visibleText(root);
      if (cleanAll.length < 15) { diagnostics.placeholders++; continue; } // still loading / virtualized spacer
      let key = root.getAttribute('data-pomoshnik-key');
      if (key && known.includes(key)) { diagnostics.known++; continue; }

      // Author & carousel skip (Reels, People You May Know, Suggested Groups)
      const header = root.querySelector(SELECTORS.authorHeading);
      const headerText = header ? visibleText(header) : '';
      const author = extractAuthor(root);
      const labels = [...root.querySelectorAll('[aria-label]')].slice(0, 80).map(e => cleanSpaces(e.getAttribute('aria-label')).trim());
      const hasProfileOrMsg = !!(root.querySelector(SELECTORS.profileName) || root.querySelector(SELECTORS.message));
      if (PATTERNS.carousel.test(headerText) || PATTERNS.carousel.test(author) ||
          (!hasProfileOrMsg && labels.some(l => PATTERNS.carouselButton.test(l)))) {
        if (!key) { key = 'u' + Math.random().toString(36).slice(2); root.setAttribute('data-pomoshnik-key', key); }
        diagnostics.carousels++;
        continue;
      }

      // Resolved aria-labelledby strings (Facebook puts clean timestamps like "10 hours ago" / "December 9 at 4:46 PM" and "Ad" here)
      const lbStrings = postLabelledByStrings(root);

      // Time
      let time = '';
      for (const t of lbStrings) {
        if (t.length <= 45 && PATTERNS.time.test(t)) { time = t; break; }
      }
      const links = [...root.querySelectorAll('a')].slice(0, 60);
      if (!time) {
        for (const a of links) {
          if (inNestedArticle(a, root)) continue;
          const candidates = [cleanSpaces(a.getAttribute('aria-label') || '').trim(), txt(a)];
          if ((a.innerText || '').includes('\u034f') || a.querySelectorAll('span').length >= 10) {
            candidates.push(deobfuscate(a));
          }
          for (const t of candidates) {
            if (t && t.length <= 45 && PATTERNS.time.test(t)) { time = t; break; }
          }
          if (time) break;
        }
      }
      if (!time) {
        let n = 0;
        for (const s of root.querySelectorAll('span')) {
          if (++n > 300) break;
          if (s.children.length > 3 || s.closest('[aria-hidden="true"]') || inNestedArticle(s, root)) continue;
          const t = txt(s);
          if (t.length <= 35 && PATTERNS.time.test(t)) { time = t; break; }
        }
      }

      // Ads
      let ad = lbStrings.some(l => PATTERNS.sponsored.test(l)) ||
               labels.some(l => PATTERNS.sponsored.test(l)) ||
               !!root.querySelector(SELECTORS.adLink) ||
               !!root.querySelector(SELECTORS.adCarouselRole);
      if (!ad) ad = links.slice(0, 15).some(a => {
        const t = txt(a);
        return PATTERNS.sponsored.test(t.replace(/\s+/g, '')) || PATTERNS.sponsored.test(t);
      });
      const outLinks = links.filter(outsideLink);
      if (!ad && !time && (outLinks.length > 0 || lbStrings.some(l => PATTERNS.callToAction.test(l))) &&
          (lbStrings.some(l => PATTERNS.callToAction.test(l)) ||
           [...root.querySelectorAll('[role="button"], a')].slice(0, 80).some(b => PATTERNS.callToAction.test(txt(b))))) {
        ad = true;
      }

      // Text
      let message = root.querySelector(SELECTORS.message);
      const textBlocks = () => {
        const blocks = [...root.querySelectorAll(SELECTORS.textBlock)].filter(el =>
          !el.closest(SELECTORS.notText) && !inNestedArticle(el, root) && visibleText(el).length > 1);
        const outer = blocks.filter(el => !blocks.some(o => o !== el && o.contains(el)));
        const parts = [];
        for (const el of outer) {
          const t = visibleText(el);
          if (!t || t === author || t === 'Facebook' || PATTERNS.time.test(t) || PATTERNS.sponsored.test(t) ||
              PATTERNS.seeMore.test(t) || parts.includes(t)) continue;
          parts.push(t);
        }
        return parts.join('\n');
      };
      const readText = () => message ? visibleText(message) : textBlocks();
      let text = readText();

      if (!key) {
        key = hashKey(author + '|' + text.slice(0, 80) + '|' + (root.getAttribute('aria-posinset') || ''));
        if (known.includes(key) || document.querySelector('[data-pomoshnik-key="' + key + '"]')) key += '-' + Math.random().toString(36).slice(2, 6);
        root.setAttribute('data-pomoshnik-key', key);
      }
      if (ad) { diagnostics.ads++; posts.push({ key, ad: true }); continue; }
      if (!author && !text) { diagnostics.empty++; continue; }

      const more = [...(message || root).querySelectorAll('[role="button"]')].find(b => PATTERNS.seeMore.test(txt(b)) && !inNestedArticle(b, root));
      if (more) {
        more.click();
        await sleep(450);
        message = root.querySelector(SELECTORS.message);
        text = readText();
      }
      text = text
        .replace(/(…|\.\.\.)?\s*(see more|see less|види повеќе|прикажи помалку)$/i, '')
        .replace(PATTERNS.translationNoise, '')
        .trim();

      // Photos, video, shared link (require visible bounding rect — Facebook injects 0x0 decoy meta/title nodes into photo/video posts)
      const cardLinks = outLinks.filter(a => !(message && message.contains(a)) && isVisible(a));
      const images = [...root.querySelectorAll('img')].filter(i => isMedia(i) && !inNestedArticle(i, root) && !cardLinks.some(a => a.contains(i)));
      const videoEl = root.querySelector('video');
      const video = !!videoEl && !inNestedArticle(videoEl, root);
      const alts = images.map(i => cleanSpaces(i.alt || '').trim()).filter(a => a.length > 3).slice(0, 4);
      let linkTitle = '', linkDomain = '';
      const titleEl = root.querySelector('[data-ad-rendering-role="title"]');
      const metaEl = root.querySelector('[data-ad-rendering-role="meta"]');
      if (titleEl && !inNestedArticle(titleEl, root) && isVisible(titleEl)) linkTitle = visibleText(titleEl);
      if (metaEl && !inNestedArticle(metaEl, root) && isVisible(metaEl)) {
        const mText = visibleText(metaEl).toLowerCase();
        if (/^[a-z0-9.-]+\.[a-z]{2,}$/.test(mText)) linkDomain = mText;
      }
      if (!linkTitle) {
        const card = cardLinks.find(a => visibleText(a).length > 8);
        if (card) {
          const lines = visibleText(card).split('\n').map(l => l.trim()).filter(Boolean);
          if (!linkDomain) linkDomain = lines.find(l => /^[a-z0-9.-]+\.[a-z]{2,}$/i.test(l)) || '';
          const rest = lines.filter(l => l !== linkDomain && !PATTERNS.callToAction.test(l) && !/^https?:/.test(l));
          linkTitle = rest.sort((a, b) => b.length - a.length)[0] || '';
          if (!linkDomain) {
            try {
              const u = new URL(card.href);
              linkDomain = (u.hostname === 'l.facebook.com' ? new URL(u.searchParams.get('u')).hostname : u.hostname).replace(/^www\./, '');
            } catch (e) { }
          }
        }
      }
      // Drop link metadata if there is no title and the domain is Facebook's own messaging/placeholder domain.
      if (!linkTitle && /^(m\.me|fb\.me|facebook\.com)$/i.test(linkDomain)) linkDomain = '';

      // Counts (check button aria-labels first — Facebook 2026 puts "Comment on ..., 165 comments" and "Share ..., 1 share" there)
      const countFromText = (str, re) => { const m = str.match(re); return m ? m[2].trim() : ''; };
      let commentsCount = '';
      let sharesCount = '';
      for (const l of labels) {
        if (!commentsCount) commentsCount = countFromText(l, PATTERNS.comments);
        if (!sharesCount) sharesCount = countFromText(l, PATTERNS.shares);
      }
      if (!commentsCount) commentsCount = countFromText(cleanAll, PATTERNS.comments);
      if (!sharesCount) sharesCount = countFromText(cleanAll, PATTERNS.shares);

      let reactions = '';
      const total = labels.map(l => l.match(PATTERNS.allReactions)).find(Boolean);
      if (total) reactions = total[2];
      else {
        let sum = 0;
        for (const l of labels) {
          const m = l.match(PATTERNS.reactionType);
          if (m) sum += parseCompactCount(m[1]);
        }
        if (sum > 0) reactions = formatCompactCount(sum);
      }

      posts.push({
        key, ad: false, author, time, text: text.slice(0, 4000), images: images.length, video, alts,
        linkTitle: linkTitle.slice(0, 200), linkDomain, comments: commentsCount, shares: sharesCount,
        reactions, suggested: PATTERNS.suggested.test(cleanAll.slice(0, 300)),
      });
      diagnostics.parsed++;
      fresh++;
    }
    return { version: VERSION, status: 'ok', posts, diagnostics };
  }

  // ------------------------------------------------------------------ hasMore: are there loaded posts below the last known one?
  function hasMore() {
    const feed = findFeed();
    if (!feed) return false;
    const roots = feedRoots(feed);
    let lastMarkedIdx = -1;
    for (let i = 0; i < roots.length; i++) {
      if (roots[i].hasAttribute('data-pomoshnik-key')) lastMarkedIdx = i;
    }
    if (lastMarkedIdx < 0) return roots.length > 0;
    for (let i = lastMarkedIdx + 1; i < roots.length; i++) {
      if (visibleText(roots[i]).length > 20) return true;
    }
    return false;
  }

  function scrollTo(key) {
    const el = findPost(key);
    if (el) el.scrollIntoView({ block: 'start' });
    return !!el;
  }

  function loadMore() {
    window.scrollBy(0, Math.max(window.innerHeight * 1.2, 900));
    return true;
  }

  // ------------------------------------------------------------------ imageArea: the post's photos in page coordinates
  function imageArea(key) {
    const root = findPost(key);
    if (!root) return null;
    let media = [...root.querySelectorAll('img')].filter(i => isMedia(i) && !inNestedArticle(i, root));
    const video = root.querySelector('video');
    if (video) media = [video, ...media];
    if (media.length === 0) return { status: 'no_media' };
    media = media.slice(0, 4);
    media[0].scrollIntoView({ block: 'center' });
    const rects = media.map(m => m.getBoundingClientRect()).filter(r => r.width > 0 && r.height > 0);
    if (rects.length === 0) return { status: 'no_media' };
    const left = Math.max(0, Math.min(...rects.map(r => r.left)));
    const top = Math.max(0, Math.min(...rects.map(r => r.top)));
    const right = Math.min(window.innerWidth, Math.max(...rects.map(r => r.right)));
    const bottom = Math.min(window.innerHeight, Math.max(...rects.map(r => r.bottom)));
    const alts = media.map(m => cleanSpaces(m.alt || '').trim()).filter(a => a.length > 3);
    return { status: 'ok', x: left + window.scrollX, y: top + window.scrollY, width: Math.max(1, right - left), height: Math.max(1, bottom - top), alts };
  }

  // ------------------------------------------------------------------ comments: open them, read up to 15, close the dialog
  async function comments(key) {
    const root = findPost(key);
    if (!root) return null;
    root.scrollIntoView({ block: 'start' });
    const dialogsBefore = document.querySelectorAll(SELECTORS.dialog).length;
    const roleOpener = root.querySelector(SELECTORS.commentRole);
    const opener = (roleOpener && (roleOpener.closest('[role="button"]') || roleOpener)) ||
      [...root.querySelectorAll('[role="button"], span')].find(b =>
        PATTERNS.openComments.test(cleanSpaces(b.getAttribute('aria-label') || txt(b)).trim()));
    if (opener) { opener.click(); await sleep(1800); }
    const dialogs = [...document.querySelectorAll(SELECTORS.dialog)];
    const dialog = dialogs.length > dialogsBefore ? dialogs[dialogs.length - 1] : null;
    const scope = dialog || root;
    const articles = [...scope.querySelectorAll('[role="article"]')].filter(a => PATTERNS.commentLabel.test(a.getAttribute('aria-label') || ''));
    const list = articles.slice(0, 15).map(a => {
      const label = cleanSpaces(a.getAttribute('aria-label') || '');
      const author = (visibleText(a.querySelector('a[role="link"] span, a span, strong')) ||
                      label.replace(PATTERNS.commentLabel, '').replace(/^\s*(by|од)\s+/i, '')).split('\n')[0];
      const blocks = [...a.querySelectorAll('div[dir="auto"]')].filter(d => d.parentElement.closest('[role="article"]') === a && !d.closest('a'));
      const text = [...new Set(blocks.map(visibleText).filter(Boolean))].join(' ');
      const time = [...a.querySelectorAll('a')].map(txt).find(t => t.length <= 25 && PATTERNS.time.test(t)) || '';
      return { author, time, text: text.slice(0, 600) };
    }).filter(c => c.text);
    if (dialog) {
      const close = dialog.querySelector(SELECTORS.closeDialog);
      if (close) close.click();
    }
    return { comments: list };
  }

  // ------------------------------------------------------------------ like
  function like(key) {
    const root = findPost(key);
    if (!root) return null;
    const buttons = [...root.querySelectorAll('[role="button"][aria-label]')].filter(b => !inNestedArticle(b, root));
    if (buttons.some(b => PATTERNS.unlike.test(cleanSpaces(b.getAttribute('aria-label')).trim()))) return { status: 'already' };
    const roleBtn = root.querySelector(SELECTORS.likeRole);
    const button = (roleBtn && !inNestedArticle(roleBtn, root) && (roleBtn.closest('[role="button"]') || roleBtn)) ||
      buttons.find(b => PATTERNS.like.test(cleanSpaces(b.getAttribute('aria-label')).trim()));
    if (!button) return { status: 'no_button' };
    if (button.getAttribute('aria-pressed') === 'true') return { status: 'already' };
    button.scrollIntoView({ block: 'center' });
    button.click();
    return { status: 'liked' };
  }

  // ------------------------------------------------------------------ focusCommentBox: before Input.insertText
  async function focusCommentBox(key) {
    const root = findPost(key);
    if (!root) return { status: 'gone' };
    const boxIn = scope => [...scope.querySelectorAll(SELECTORS.commentBox)].find(b => !PATTERNS.replyBox.test(b.getAttribute('aria-label') || ''));
    let box = boxIn(root);
    if (!box) {
      const roleBtn = root.querySelector(SELECTORS.commentRole);
      const button = (roleBtn && !inNestedArticle(roleBtn, root) && (roleBtn.closest('[role="button"]') || roleBtn)) ||
        [...root.querySelectorAll('[role="button"]')].find(b => PATTERNS.commentButton.test(cleanSpaces(b.getAttribute('aria-label') || txt(b)).trim()));
      if (button) { button.click(); await sleep(1500); }
      const dialogs = [...document.querySelectorAll(SELECTORS.dialog)];
      box = boxIn(root) || (dialogs.length ? boxIn(dialogs[dialogs.length - 1]) : null);
    }
    if (!box) return { status: 'no_box' };
    box.scrollIntoView({ block: 'center' });
    box.focus();
    box.click();
    await sleep(200);
    return { status: document.activeElement === box || box.contains(document.activeElement) ? 'focused' : 'not_focused' };
  }

  function activeBoxText() {
    const b = document.activeElement;
    return b && b.isContentEditable ? txt(b) : '';
  }

  // ------------------------------------------------------------------ snapshot: the AI fallback
  // When extract() parses nothing on a loaded, logged-in feed, the app gives Claude ONE clean text snapshot of just
  // the post elements (with aria-hidden="true" decoy spam stripped out) to read from.
  function snapshot(maxChars) {
    const feed = findFeed();
    let elements = feed ? feedRoots(feed) : [...document.querySelectorAll('[aria-posinset], [role="article"]')];
    if (elements.length === 0) {
      const main = document.querySelector(SELECTORS.main);
      elements = main ? [main] : [];
    }
    const parts = [];
    let total = 0;
    for (const el of elements) {
      const t = visibleText(el).replace(/\n{2,}/g, '\n');
      if (t.length < 15) continue;
      const piece = t.slice(0, 1500);
      if (total + piece.length > maxChars) break;
      parts.push(piece);
      total += piece.length;
    }
    return { version: VERSION, count: parts.length, text: parts.join('\n---\n') };
  }

  return { version: VERSION, extract, hasMore, scrollTo, loadMore, imageArea, comments, like, focusCommentBox, activeBoxText, snapshot };
})()
