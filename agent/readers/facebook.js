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
// Selectors prefer accessibility attributes (role, aria-*) over class names, which Facebook changes all the time.
// Return values must be plain JSON (they come back with returnByValue).
(() => {
  const VERSION = '2026-12-19.1';

  // ------------------------------------------------------------------ SELECTORS (edit here)
  const SELECTORS = {
    // The news feed container.
    feed: '[role="feed"]',
    // A post inside a feed child (when the child itself is only a wrapper).
    postInUnit: '[aria-posinset], [role="article"]:not([aria-label^="Comment"]):not([aria-label^="Коментар"])',
    // Posts when the feed has no usable children.
    postFallback: '[aria-posinset]',
    // The author heading of a post (used when aria-labelledby gives nothing).
    authorHeading: 'h2, h3, h4',
    // The post text, when Facebook marks it.
    message: '[data-ad-preview="message"], [data-ad-comet-preview="message"], [data-ad-rendering-role="story_message"]',
    // Fallback text blocks, and what is not post text.
    textBlock: 'div[dir="auto"], span[dir="auto"]',
    notText: 'h2,h3,h4,[role="button"],[role="toolbar"],form,a,ul',
    // Logged out / login page.
    loginForm: 'input[name="pass"], form[action*="/login"], #login_form, [data-testid="royal_login_form"]',
    // A comment box and the comment articles.
    commentBox: '[contenteditable="true"][role="textbox"]',
    dialog: '[role="dialog"]',
    closeDialog: '[aria-label="Close"], [aria-label="Затвори"]',
    adLink: 'a[href*="/ads/about"], a[href^="/ads/"], a[href*="facebook.com/ads/"]',
  };

  // ------------------------------------------------------------------ PATTERNS (English and Macedonian UI)
  const MONTHS = 'january|february|march|april|may|june|july|august|september|october|november|december|jan|feb|mar|apr|jun|jul|aug|sep|sept|oct|nov|dec|' +
                 'јануари|февруари|март|април|мај|јуни|јули|август|септември|октомври|ноември|декември';
  const PATTERNS = {
    // «2h», «2 ч», «Just now», «Yesterday at 6:30 PM», «Вчера во 18:30», «3 декември во 10:00», «December 3»
    time: new RegExp('^(\\d+\\s*(s|sec|m|min|mins|h|hr|hrs|d|w|y|сек|мин|ч|д|н|нед|г)\\.?|just now|сега|штотуку|yesterday( at .*)?|вчера( во .*)?|' +
                     '\\d{1,2}\\.?\\s+(' + MONTHS + ')\\b.*|(' + MONTHS + ')\\s+\\d{1,2}\\b.*)$', 'iu'),
    seeMore: /^(see more|види повеќе|прикажи повеќе|повеќе|…\s*see more|… види повеќе)$/i,
    sponsored: /^(sponsored|спонзорирано|спонзорирана|спонзориран|реклама|paid partnership|платено партнерство)$/i,
    callToAction: /^(learn more|shop now|sign up|install now|book now|download|get offer|order now|contact us|apply now|send message|watch more|дознај повеќе|купи сега|регистрирај се|инсталирај|резервирај|преземи|нарачај|испрати порака)$/i,
    carousel: /^(reels|people you may know|suggested groups|луѓе што можеби ги познавате|предложени групи|рилс)/i,
    suggested: /suggested for you|предложено за вас|препорачано за вас/i,
    comments: /(^|\n)\s*([\d.,]+\s*[KkКкMМ]?)\s+(comments?|коментари|коментар)\s*(\n|$)/i,
    shares: /(^|\n)\s*([\d.,]+\s*[KkКкMМ]?)\s+(shares?|споделувања|споделување)\s*(\n|$)/i,
    allReactions: /^(all reactions|сите реакции)[:\s]+([\d.,]+\s*[KkКкMМ]?)/i,
    reactionType: /^[^:]{2,20}:\s*([\d.,]+)\s+(people|person|лица|лице|луѓе|човек)/i,
    commentLabel: /^(comment|reply|коментар|одговор)/i,
    openComments: /^(\d[\d.,]*\s*[KkКк]?\s+(comments?|коментари|коментар)|view more comments|view all comments|прикажи повеќе коментари|види повеќе коментари|прикажи ги сите коментари)$/i,
    like: /^(like|ми се допаѓа|допаѓа ми се|допаѓање)$/i,
    unlike: /^(remove like|unlike|отстрани го допаѓањето|не ми се допаѓа)/i,
    commentButton: /^(comment|leave a comment|write a comment|коментирај|остави коментар|напиши коментар)/i,
    replyBox: /^(write a reply|напиши одговор)/i,
  };

  // ------------------------------------------------------------------ helpers
  const sleep = ms => new Promise(r => setTimeout(r, ms));
  const txt = el => ((el && (el.innerText || el.textContent)) || '').replace(/ /g, ' ').trim();
  const findPost = key => document.querySelector('[data-pomoshnik-key=' + JSON.stringify(key) + ']');
  const inNestedArticle = (el, root) => {
    const a = el.parentElement && el.parentElement.closest('[role="article"]');
    return !!a && a !== root && root.contains(a);
  };
  const isMedia = img => {
    const r = img.getBoundingClientRect();
    const w = Math.max(r.width, img.width || 0);
    return w >= 120 && !/emoji|rsrc\.php/.test(img.src || '') && !img.closest(SELECTORS.authorHeading);
  };
  const outsideLink = a => {
    try {
      if (/l\.facebook\.com\/l\.php/.test(a.href)) return true;
      const host = new URL(a.href).hostname;
      return /^https?:/.test(a.href) && !/(^|\.)facebook\.com$|(^|\.)fb\.(com|me)$/.test(host);
    } catch (e) { return false; }
  };
  const loggedOut = () => !!document.querySelector(SELECTORS.loginForm) || /\/login|\/checkpoint|\/recover/.test(location.pathname);

  function feedRoots(feed) {
    let roots = [...feed.children].map(c =>
      c.matches('[aria-posinset], [role="article"]') ? c : c.querySelector(SELECTORS.postInUnit) || c);
    if (roots.length < 2) roots = [...feed.querySelectorAll(SELECTORS.postFallback)];
    return roots.filter((r, i) => roots.indexOf(r) === i);
  }

  function hashKey(s) {
    let h = 0;
    for (let i = 0; i < s.length; i++) h = (h * 31 + s.charCodeAt(i)) | 0;
    return 'p' + (h >>> 0).toString(36);
  }

  // ------------------------------------------------------------------ extract: the next new posts
  async function extract(known, maxNew) {
    const diagnostics = { version: VERSION, url: location.href, candidates: 0, parsed: 0, ads: 0, carousels: 0, placeholders: 0, empty: 0, known: 0 };
    if (loggedOut()) return { version: VERSION, status: 'logged_out', posts: [], diagnostics };
    const feed = document.querySelector(SELECTORS.feed);
    if (!feed) return { version: VERSION, status: 'no_feed', posts: [], diagnostics };

    const roots = feedRoots(feed);
    diagnostics.candidates = roots.length;
    const posts = [];
    let fresh = 0;
    for (const root of roots) {
      if (fresh >= maxNew) break;
      if (txt(root).length < 15) { diagnostics.placeholders++; continue; } // still loading
      let key = root.getAttribute('data-pomoshnik-key');
      if (key && known.includes(key)) { diagnostics.known++; continue; }

      // Author
      let author = '';
      const labelledBy = root.getAttribute('aria-labelledby');
      if (labelledBy) author = labelledBy.split(/\s+/).map(id => txt(document.getElementById(id))).join(' ').trim();
      const header = root.querySelector(SELECTORS.authorHeading);
      if (!author && header) author = txt(header);
      author = (author.split('\n')[0] || '').trim().slice(0, 150);
      if (PATTERNS.carousel.test(txt(header))) {
        if (!key) { key = 'u' + Math.random().toString(36).slice(2); root.setAttribute('data-pomoshnik-key', key); }
        diagnostics.carousels++;
        continue;
      }

      // Time
      let time = '';
      const links = [...root.querySelectorAll('a')].slice(0, 60);
      for (const a of links) {
        if (inNestedArticle(a, root)) continue;
        for (const t of [txt(a), (a.getAttribute('aria-label') || '').trim()]) {
          if (t && t.length <= 40 && PATTERNS.time.test(t)) { time = t; break; }
        }
        if (time) break;
      }
      if (!time) {
        let n = 0;
        for (const s of root.querySelectorAll('span')) {
          if (++n > 400) break;
          if (s.children.length > 3 || inNestedArticle(s, root)) continue;
          const t = txt(s);
          if (t.length <= 30 && PATTERNS.time.test(t)) { time = t; break; }
        }
      }

      // Ads
      const labels = [...root.querySelectorAll('[aria-label]')].slice(0, 80).map(e => e.getAttribute('aria-label').trim());
      let ad = labels.some(l => PATTERNS.sponsored.test(l)) || !!root.querySelector(SELECTORS.adLink);
      if (!ad) ad = links.slice(0, 15).some(a => PATTERNS.sponsored.test(txt(a).replace(/[\s​-‍]+/g, '')) || PATTERNS.sponsored.test(txt(a)));
      const outLinks = links.filter(outsideLink);
      if (!ad && !time && outLinks.length > 0 && [...root.querySelectorAll('[role="button"], a')].slice(0, 80).some(b => PATTERNS.callToAction.test(txt(b)))) ad = true;

      // Text
      let message = root.querySelector(SELECTORS.message);
      const textBlocks = () => {
        const blocks = [...root.querySelectorAll(SELECTORS.textBlock)].filter(el =>
          !el.closest(SELECTORS.notText) && !inNestedArticle(el, root) && txt(el).length > 1);
        const outer = blocks.filter(el => !blocks.some(o => o !== el && o.contains(el)));
        const parts = [];
        for (const el of outer) {
          const t = txt(el);
          if (t === author || PATTERNS.time.test(t) || PATTERNS.sponsored.test(t) || PATTERNS.seeMore.test(t) || parts.includes(t)) continue;
          parts.push(t);
        }
        return parts.join('\n');
      };
      const readText = () => message ? txt(message) : textBlocks();
      let text = readText();

      if (!key) {
        key = hashKey(author + '|' + text.slice(0, 80));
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
      text = text.replace(/(…|\.\.\.)?\s*(see more|види повеќе)$/i, '').replace(/\n?(see translation|види превод|прикажи превод)$/i, '').trim();

      // Photos, video, shared link
      const cardLinks = outLinks.filter(a => !(message && message.contains(a)));
      const images = [...root.querySelectorAll('img')].filter(i => isMedia(i) && !inNestedArticle(i, root) && !cardLinks.some(a => a.contains(i)));
      const videoEl = root.querySelector('video');
      const video = !!videoEl && !inNestedArticle(videoEl, root);
      const alts = images.map(i => (i.alt || '').trim()).filter(a => a.length > 3).slice(0, 4);
      let linkTitle = '', linkDomain = '';
      const card = cardLinks.find(a => txt(a).length > 8);
      if (card) {
        const lines = txt(card).split('\n').map(l => l.trim()).filter(Boolean);
        linkDomain = lines.find(l => /^[a-z0-9.-]+\.[a-z]{2,}$/i.test(l)) || '';
        const rest = lines.filter(l => l !== linkDomain && !PATTERNS.callToAction.test(l) && !/^https?:/.test(l));
        linkTitle = rest.sort((a, b) => b.length - a.length)[0] || '';
        if (!linkDomain) {
          try {
            const u = new URL(card.href);
            linkDomain = (u.hostname === 'l.facebook.com' ? new URL(u.searchParams.get('u')).hostname : u.hostname).replace(/^www\./, '');
          } catch (e) { }
        }
      }

      // Counts (cheap: from the post's own text and labels)
      const all = txt(root);
      const count = re => { const m = all.match(re); return m ? m[2].trim() : ''; };
      let reactions = '';
      const total = labels.map(l => l.match(PATTERNS.allReactions)).find(Boolean);
      if (total) reactions = total[2];
      else {
        let sum = 0;
        for (const l of labels) { const m = l.match(PATTERNS.reactionType); if (m) sum += parseInt(m[1].replace(/[.,]/g, ''), 10) || 0; }
        if (sum > 0) reactions = String(sum);
      }

      posts.push({
        key, ad: false, author, time, text: text.slice(0, 4000), images: images.length, video, alts,
        linkTitle: linkTitle.slice(0, 200), linkDomain, comments: count(PATTERNS.comments), shares: count(PATTERNS.shares),
        reactions, suggested: PATTERNS.suggested.test(all.slice(0, 300)),
      });
      diagnostics.parsed++;
      fresh++;
    }
    return { version: VERSION, status: 'ok', posts, diagnostics };
  }

  // ------------------------------------------------------------------ hasMore: are there loaded posts below the last known one?
  function hasMore() {
    const feed = document.querySelector(SELECTORS.feed);
    if (!feed) return false;
    const marked = feed.querySelectorAll('[data-pomoshnik-key]');
    const last = marked[marked.length - 1];
    if (!last) return true;
    let unit = last;
    while (unit.parentElement && unit.parentElement !== feed) unit = unit.parentElement;
    for (let n = unit.nextElementSibling; n; n = n.nextElementSibling) if (txt(n).length > 20) return true;
    return false;
  }

  function scrollTo(key) {
    const el = findPost(key);
    if (el) el.scrollIntoView({ block: 'start' });
    return !!el;
  }

  function loadMore() {
    window.scrollTo(0, document.documentElement.scrollHeight);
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
    const alts = media.map(m => (m.alt || '').trim()).filter(a => a.length > 3);
    return { status: 'ok', x: left + window.scrollX, y: top + window.scrollY, width: Math.max(1, right - left), height: Math.max(1, bottom - top), alts };
  }

  // ------------------------------------------------------------------ comments: open them, read up to 15, close the dialog
  async function comments(key) {
    const root = findPost(key);
    if (!root) return null;
    root.scrollIntoView({ block: 'start' });
    const dialogsBefore = document.querySelectorAll(SELECTORS.dialog).length;
    const opener = [...root.querySelectorAll('[role="button"], span')].find(b => PATTERNS.openComments.test(txt(b)));
    if (opener) { opener.click(); await sleep(1800); }
    const dialogs = [...document.querySelectorAll(SELECTORS.dialog)];
    const dialog = dialogs.length > dialogsBefore ? dialogs[dialogs.length - 1] : null;
    const scope = dialog || root;
    const articles = [...scope.querySelectorAll('[role="article"]')].filter(a => PATTERNS.commentLabel.test(a.getAttribute('aria-label') || ''));
    const list = articles.slice(0, 15).map(a => {
      const label = a.getAttribute('aria-label') || '';
      const author = (txt(a.querySelector('a[role="link"] span, a span, strong')) ||
                      label.replace(PATTERNS.commentLabel, '').replace(/^\s*(by|од)\s+/i, '')).split('\n')[0];
      const blocks = [...a.querySelectorAll('div[dir="auto"]')].filter(d => d.parentElement.closest('[role="article"]') === a && !d.closest('a'));
      const text = [...new Set(blocks.map(txt).filter(Boolean))].join(' ');
      const time = [...a.querySelectorAll('a')].map(txt).find(t => t.length <= 20 && PATTERNS.time.test(t)) || '';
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
    if (buttons.some(b => PATTERNS.unlike.test(b.getAttribute('aria-label')))) return { status: 'already' };
    const button = buttons.find(b => PATTERNS.like.test(b.getAttribute('aria-label').trim()));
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
      const button = [...root.querySelectorAll('[role="button"]')].find(b => PATTERNS.commentButton.test((b.getAttribute('aria-label') || txt(b)).trim()));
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
  // When extract() parses nothing on a loaded, logged-in feed, the app gives Claude ONE text snapshot of just the
  // post elements (not the whole page) to read from.
  function snapshot(maxChars) {
    const feed = document.querySelector(SELECTORS.feed);
    let elements = feed ? feedRoots(feed) : [...document.querySelectorAll('[role="article"], [aria-posinset]')];
    if (elements.length === 0) {
      const main = document.querySelector('[role="main"]');
      elements = main ? [main] : [];
    }
    const parts = [];
    let total = 0;
    for (const el of elements) {
      const t = txt(el).replace(/\n{2,}/g, '\n');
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
