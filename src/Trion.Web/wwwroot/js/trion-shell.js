// trion-shell.js -- small UI-only helpers for the app shell.
// Storage can be blocked (private mode, policies): every access is guarded and the
// UI always works from the live DOM state instead.

window.trionStore = {
    get(key) {
        try { return window.localStorage.getItem(key); } catch { return null; }
    },
    set(key, value) {
        try { window.localStorage.setItem(key, value); } catch { /* storage blocked */ }
    },
};

window.trionShell = {
    /** Applies the theme variant the tokens key off (html[data-theme]). */
    setTheme(isDark) {
        document.documentElement.dataset.theme = isDark ? 'dark' : 'light';
        document.documentElement.style.colorScheme = isDark ? 'dark' : 'light';
    },

    /** Whether the system asks for less motion (Windows: Animation effects off). */
    prefersReducedMotion() {
        return window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    },

    /** The variant currently shown, read from the DOM. */
    isDark() {
        return document.documentElement.dataset.theme !== 'light';
    },

    /** Moves focus into the content after a skip link or a route change by keyboard. */
    focusMain() {
        document.getElementById('main')?.focus({ preventScroll: true });
    },

    /** After a restart was requested: wait until the server has gone down and come back, then reload. */
    reloadWhenBack() {
        const ping = () => fetch('favicon.ico', { cache: 'no-store' }).then(r => r.ok || r.status > 0, () => false);
        let wentDown = false;
        const started = Date.now();
        const tick = async () => {
            const up = await ping();
            if (!up) wentDown = true;
            // Some restarts are faster than a poll; reload anyway after a while
            if (up && (wentDown || Date.now() - started > 15000)) { location.reload(); return; }
            if (Date.now() - started < 180000) setTimeout(tick, 1500);
        };
        setTimeout(tick, 2000);
    },
};

// Rail nav: the item under the pointer (or keyboard focus) stretches the rail outward
// with its name inside. The rail's glass is one SVG path: a rounded panel plus, at
// the item, a pill-ended bulge joined to the edge by concave curves. The fill is
// clipped to that path and the shadow and rim are drawn from it, so rail and bulge
// are a single silhouette. The name is a link to the same page (aria-hidden: screen
// readers use the item itself), so clicking any part of the bulge works; for a
// button item (the account) the name presses the button. An item inside a
// .tg-account-card stretches the whole card, and an item can name a hidden action
// (data-bulge-action="<id>", e.g. Sign out) that only shows at the end of its bulge.
let stretchCount = 0;

// A length token from the CSS (css/trion/tokens.css, px), so the drawn outlines keep the CSS corners
const cssPx = (name, fallback) =>
    parseFloat(getComputedStyle(document.documentElement).getPropertyValue(name)) || fallback;

const createStretch = (root, opts) => {
    const SVG = 'http://www.w3.org/2000/svg';
    const PAD = 4;        // bulge reaches this far above and below the item
    const FILLET = 14;    // radius of the curves joining the bulge to the rail
    const ITEM_R = cssPx('--panel-item-radius', 16);  // the item's corner radius; the bulge end stays concentric with it
    const RAIL_R = cssPx('--panel-radius', 32);       // the rail's corner radius
    const ROOM = 360;     // widest bulge (matches --bulge-room)
    const OPEN_MS = 320;
    const CLOSE_MS = 260;

    const nav = root;
    const uid = ++stretchCount; // keeps the SVG ids of several instances apart
    let surface, fill, tab, shadeSvg, rimSvg, shadePath, maskPath, rimPath, sheenPath, hl, glow;
    let item = null;      // the item that is (or was last) stretched
    let action = null;    // its hidden action button, if any
    let itemR = ITEM_R;   // corner radius of what is stretched (item or card)
    let gap = PAD;        // space between it and the bulge's outline
    let hideTimer = 0;
    let frame = 0;
    // Geometry in nav coordinates: bulge top/bottom, how far it sticks out, and the
    // stretched item's (or card's) left/right/top/bottom
    let cur = { y0: 0, y1: 0, ext: 0, l: 0, r: 0, t: 0, b: 0 };
    let from = cur, to = cur, start = 0, duration = 0, opening = false;

    const reduced = () => window.matchMedia('(prefers-reduced-motion: reduce)').matches;

    const el = (tag, attrs, parent) => {
        const e = document.createElementNS(SVG, tag);
        for (const [k, v] of Object.entries(attrs)) e.setAttribute(k, v);
        parent?.appendChild(e);
        return e;
    };

    // The rail (W x H) with a bulge from y0 to y1 sticking out ext px. A bulge too close
    // to the rail's top or bottom for a join curve merges into that edge instead: the
    // rail's corner becomes the bulge's corner, tightening from the rail's radius as
    // the bulge grows, so the outline stays one smooth curve.
    const snaps = (W, H, y0, y1) => {
        const R = Math.min(RAIL_R, W / 2, H / 2);
        return { snapTop: y0 < R + FILLET, snapBottom: H - y1 < R + FILLET };
    };

    const shape = (W, H, g) => {
        const R = Math.min(RAIL_R, W / 2, H / 2);
        const left = ` H${R} A${R},${R} 0 0 1 0,${H - R} V${R} A${R},${R} 0 0 1 ${R},0 Z`;
        if (g.ext < 0.5) {
            return `M${R},0 H${W - R} A${R},${R} 0 0 1 ${W},${R} V${H - R} A${R},${R} 0 0 1 ${W - R},${H}` + left;
        }

        const X = W + g.ext;
        const rr = Math.min(itemR + gap, (g.y1 - g.y0) / 2, g.ext / 2);   // round end, concentric
        const merged = (room) => Math.max(rr, Math.min(R, room) - g.ext); // corner shared with the rail
        const { snapTop, snapBottom } = snaps(W, H, g.y0, g.y1);
        const fTop = Math.max(0, Math.min(FILLET, g.ext / 2, g.y0 - R));
        const fBot = Math.max(0, Math.min(FILLET, g.ext / 2, H - R - g.y1));

        let d;
        if (snapTop) {
            const c = merged(R);
            d = `M${R},0 H${X - c} A${c},${c} 0 0 1 ${X},${c}`;
        } else {
            d = `M${R},0 H${W - R} A${R},${R} 0 0 1 ${W},${R}` +
                ` V${g.y0 - fTop} A${fTop},${fTop} 0 0 0 ${W + fTop},${g.y0}` +
                ` H${X - rr} A${rr},${rr} 0 0 1 ${X},${g.y0 + rr}`;
        }
        if (snapBottom) {
            const c = merged(R);
            d += ` V${H - c} A${c},${c} 0 0 1 ${X - c},${H}`;
        } else {
            d += ` V${g.y1 - rr} A${rr},${rr} 0 0 1 ${X - rr},${g.y1}` +
                 ` H${W + fBot} A${fBot},${fBot} 0 0 0 ${W},${g.y1 + fBot}` +
                 ` V${H - R} A${R},${R} 0 0 1 ${W - R},${H}`;
        }
        return d + left;
    };

    const draw = () => {
        if (!nav) return;
        const W = nav.clientWidth, H = nav.clientHeight;
        const d = shape(W, H, cur);
        fill.style.clipPath = `path('${d}')`;
        for (const p of [shadePath, maskPath, rimPath, sheenPath]) p.setAttribute('d', d);
        for (const svg of [shadeSvg, rimSvg]) {
            svg.setAttribute('width', W + ROOM);
            svg.setAttribute('height', H);
        }

        // Highlight: the item's own rounded shape, stretched across icon and name
        const show = cur.ext >= 0.5 && item;
        hl.style.display = show ? '' : 'none';
        glow.classList.toggle('is-on', !!show);
        if (show) {
            const full = Math.max(1, to.ext || from.ext);
            // Ends `gap` short of the bulge's end, like on the other sides
            const right = cur.r + cur.ext + (W - cur.r - gap) * Math.min(1, cur.ext / full);
            const w = Math.max(0, right - cur.l), h = Math.max(0, cur.b - cur.t);
            hl.setAttribute('x', cur.l);
            hl.setAttribute('y', cur.t);
            hl.setAttribute('width', w);
            hl.setAttribute('height', h);
            Object.assign(glow.style, {
                left: `${cur.l}px`, top: `${cur.t}px`, width: `${w}px`, height: `${h}px`,
                borderRadius: `${itemR}px`,
            });
        }
    };

    const easeOut = (t) => { const c = 1.2; return 1 + (c + 1) * (t - 1) ** 3 + c * (t - 1) ** 2; }; // soft overshoot
    const easeInOut = (t) => (t < .5 ? 4 * t ** 3 : 1 - (-2 * t + 2) ** 3 / 2);

    const tick = (now) => {
        const t = duration ? Math.min(1, (now - start) / duration) : 1;
        const e = opening ? easeOut(t) : easeInOut(t);
        cur = {};
        for (const k of Object.keys(to)) cur[k] = from[k] + (to[k] - from[k]) * e;
        cur.ext = Math.max(0, cur.ext);
        draw();
        if (t < 1) { frame = requestAnimationFrame(tick); return; }
        frame = 0;
        if (to.ext === 0 && item) {
            item.classList.remove('is-bulged');
            item = null;
            action = null;
        }
    };

    const animate = (target, isOpening) => {
        cancelAnimationFrame(frame);
        from = { ...cur };
        to = target;
        opening = isOpening;
        duration = reduced() ? 0 : (isOpening ? OPEN_MS : CLOSE_MS);
        start = performance.now();
        frame = requestAnimationFrame(tick);
    };

    const open = (next) => {
        clearTimeout(hideTimer);
        const label = next.querySelector('.trion-nav-label')?.textContent?.trim();
        if (!nav || !label || nav.closest('[data-nav="hidden"]')) return;

        const n = nav.getBoundingClientRect();
        const box = next.closest('.tg-account-card') ?? next; // a card stretches as a whole
        const r = box.getBoundingClientRect();
        const wasOpen = to.ext > 0;

        if (item !== next) {
            item?.classList.remove('is-bulged');
            action?.classList.remove('is-open');
            item = next;
            action = next.dataset.bulgeAction ? document.getElementById(next.dataset.bulgeAction) : null;
            tab.classList.remove('is-open');
            tab.classList.toggle('has-action', !!action);
            if (next.href) tab.href = next.href; else tab.removeAttribute('href');
            if (next.target) tab.target = next.target; else tab.removeAttribute('target');
            if (next.rel) tab.rel = next.rel; else tab.removeAttribute('rel');
            tab.textContent = label;
            void tab.offsetWidth; // restart the fade for the new name
        }
        next.classList.add('is-bulged');
        const active = next.classList.contains('active');
        tab.classList.toggle('is-active', active);
        hl.classList.toggle('is-active', active);
        hl.classList.toggle('is-card', box !== next);
        itemR = parseFloat(getComputedStyle(box).borderTopLeftRadius) || ITEM_R;
        hl.setAttribute('rx', itemR);

        // Keep it centred in the bulge: one merged into the rail's edge gets the same
        // space on its open side as it has from that edge
        const t = r.top - n.top, b = r.bottom - n.top, H = nav.clientHeight;
        let y0 = t - PAD, y1 = b + PAD;
        const snap = snaps(nav.clientWidth, H, y0, y1);
        gap = snap.snapBottom ? H - b : snap.snapTop ? t : PAD;
        if (snap.snapBottom) y0 = t - gap;
        else if (snap.snapTop) y1 = b + gap;

        tab.style.left = `${r.right - n.left}px`;
        tab.style.top = `${t}px`;
        tab.style.height = `${b - t}px`;
        let end = r.right - n.left + tab.offsetWidth;
        if (action) {
            action.style.left = `${end}px`;
            action.style.top = `${t + (b - t - action.offsetHeight) / 2}px`;
            end += action.offsetWidth + gap + 6; // the highlight ends `gap` short: keep the action inside its ring
            action.classList.add('is-open');
        }
        const ext = Math.min(ROOM, Math.ceil(end - nav.clientWidth));

        const target = { y0, y1, ext, l: r.left - n.left, r: r.right - n.left, t, b };
        if (!wasOpen) cur = { ...target, ext: Math.min(cur.ext, ext) }; // grow out where the item is
        animate(target, true);
        tab.classList.add('is-open');
    };

    const close = () => {
        clearTimeout(hideTimer);
        tab?.classList.remove('is-open');
        action?.classList.remove('is-open');
        if (to.ext > 0) animate({ ...to, ext: 0 }, false);
    };

    // Short delay so crossing from the icon onto the name does not close it
    const closeSoon = () => {
        clearTimeout(hideTimer);
        hideTimer = setTimeout(close, 140);
    };

    const within = (t, sel) => {
        const e = t instanceof Element ? t.closest(sel) : null;
        return e && nav.contains(e) ? e : null;
    };
    const navItem = (t) => within(t, opts.item);
    const actionOf = (t) => within(t, '.tg-bulge-action');
    const ownerOf = (a) => nav.querySelector(`[data-bulge-action="${a.id}"]`);
    // Part of the open bulge: its item, its name or its action
    const inBulge = (t) => !!item && t instanceof Node && (item.contains(t) || tab.contains(t) || !!action?.contains(t));

    const init = () => {
        surface = nav.querySelector(':scope > .tg-nav-surface');
        tab = nav.querySelector(':scope > .tg-nav-tab');
        if (!surface || !tab || surface.classList.contains('is-shaped')) return;
        fill = surface.querySelector('.tg-nav-fill');

        // Shadow behind the fill, masked to outside the shape so the glass stays clear
        shadeSvg = el('svg', { class: 'tg-nav-svg', 'aria-hidden': 'true' });
        const defs = el('defs', {}, shadeSvg);
        const blur = el('filter', { id: `tgNavBlur${uid}`, x: '-20%', y: '-20%', width: '140%', height: '140%' }, defs);
        el('feGaussianBlur', { stdDeviation: '12' }, blur);
        const mask = el('mask', { id: `tgNavOutside${uid}`, maskUnits: 'userSpaceOnUse', x: '-200', y: '-200', width: '4000', height: '8000' }, defs);
        el('rect', { x: '-200', y: '-200', width: '4000', height: '8000', fill: 'white' }, mask);
        maskPath = el('path', { fill: 'black' }, mask);
        const g = el('g', { mask: `url(#tgNavOutside${uid})` }, shadeSvg);
        shadePath = el('path', { class: 'tg-nav-shade', transform: 'translate(0 8)', filter: `url(#tgNavBlur${uid})` }, g);
        surface.insertBefore(shadeSvg, fill);

        // Highlight, rim and edge sheen on top of the fill
        rimSvg = el('svg', { class: 'tg-nav-svg', 'aria-hidden': 'true' });
        const grad = el('linearGradient', { id: `tgNavSheen${uid}`, x1: '0', y1: '0', x2: '.35', y2: '1' }, el('defs', {}, rimSvg));
        for (const [o, c] of [['0', 'a'], ['.3', 'b'], ['.62', 'b'], ['.78', 'a'], ['1', 'b']])
            el('stop', { offset: o, class: `tg-nav-sheen-${c}` }, grad);
        hl = el('rect', { class: 'tg-nav-hl', rx: ITEM_R }, rimSvg);
        rimPath = el('path', { class: 'tg-nav-rim' }, rimSvg);
        sheenPath = el('path', { class: 'tg-nav-sheen', stroke: `url(#tgNavSheen${uid})` }, rimSvg);
        surface.appendChild(rimSvg);

        // Glow ring around the stretched item (CSS .tg-nav-glow)
        glow = document.createElement('div');
        glow.className = 'tg-nav-glow';
        glow.setAttribute('aria-hidden', 'true');
        surface.appendChild(glow);

        surface.classList.add('is-shaped');
        draw();
        new ResizeObserver(() => { close(); draw(); }).observe(nav);

        tab.addEventListener('mousedown', (e) => e.preventDefault()); // keep focus where it is
        tab.addEventListener('click', (e) => {
            // A button item (the account) has no page: clicking its name presses it
            const it = item;
            if (!tab.hasAttribute('href')) { e.preventDefault(); it?.click(); }
            close();
        });
        nav.querySelector('.tg-nav-scroll')?.addEventListener('scroll', close, { passive: true });

        nav.addEventListener('pointerover', (e) => {
            if (e.pointerType !== 'mouse') return;
            const it = navItem(e.target);
            if (it) open(it);
            else if (inBulge(e.target)) clearTimeout(hideTimer);
        });
        nav.addEventListener('pointerout', (e) => {
            if (e.pointerType !== 'mouse') return;
            if (inBulge(e.target) && !inBulge(e.relatedTarget)) closeSoon();
        });
        nav.addEventListener('focusin', (e) => {
            const it = navItem(e.target);
            const act = actionOf(e.target);
            if (it && it.matches(':focus-visible')) open(it);
            else if (act && ownerOf(act)) open(ownerOf(act)); // tabbing onto the action keeps its bulge open
            else close();
        });
        nav.addEventListener('focusout', (e) => {
            const leaving = navItem(e.target) || actionOf(e.target);
            if (leaving && !navItem(e.relatedTarget) && !actionOf(e.relatedTarget)) close();
        });
        window.addEventListener('blur', close);
    };

    init();
};

window.trionNav = {
    /** The side rail. */
    init() {
        const nav = document.querySelector('.tg-nav');
        if (nav) createStretch(nav, { item: '.trion-nav-item' });
    },
};

// Sub-pages (Settings, Modules; Shared/RailPages.razor): a slim rail of page icons whose
// open page is part of the rail's own glass.
// Rail, neck and page are one SVG outline (the neck joins both with concave curves).
// When the page loads, a bulge grows out of the open page's icon and widens into the
// page; another page moves the neck to its icon. Clicks start the motion at once;
// Blazor renders the content and calls rendered(el, key) when a page is in the DOM, and
// only then is the content revealed.
window.trionMorph = (() => {
    const SVG = 'http://www.w3.org/2000/svg';
    let R = 22;       // the rail's corner radius (--panel-radius, read in create)
    let RP = 26;      // the page's corner radius (--panel-radius)
    const F = 10;     // radius of the concave joins
    const PAD = 4;    // the neck reaches this far above and below the icon
    const reduced = () => window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    const phone = () => window.matchMedia('(max-width: 760px)').matches;
    const lerp = (a, b, t) => a + (b - a) * t;
    const easeOut = (t) => 1 - (1 - t) ** 3;
    const easeInOut = (t) => (t < .5 ? 4 * t ** 3 : 1 - (-2 * t + 2) ** 3 / 2);
    const easeSoft = (t) => { const c = .6; return 1 + (c + 1) * (t - 1) ** 3 + c * (t - 1) ** 2; }; // slight overshoot
    const instances = new WeakMap();
    let count = 0;

    // Rail (W x H at the origin) plus, when g is open, a neck from the rail's right edge
    // (n0..n1) to the page rectangle (l, t, r, b). Every radius shrinks with the room it
    // has, so a zero-sized page is the bare rail and a page as tall as the neck is a pill.
    const outline = (W, H, g) => {
        const r0 = Math.min(R, W / 2, H / 2);
        const rail = ` V${H - r0} A${r0},${r0} 0 0 1 ${W - r0},${H} H${r0} A${r0},${r0} 0 0 1 0,${H - r0}` +
                     ` V${r0} A${r0},${r0} 0 0 1 ${r0},0 Z`;
        const top = `M${r0},0 H${W - r0} A${r0},${r0} 0 0 1 ${W},${r0}`;
        if (g.r - W < 0.5) return top + rail;

        const { n0, n1, l, t, r, b } = g;
        const neck = Math.max(0, l - W), w = Math.max(0, r - l), h = Math.max(0, b - t);
        const dyT = Math.max(0, n0 - t), dyB = Math.max(0, b - n1);
        const fr = Math.max(0, Math.min(F, neck / 2, n0 - r0, H - n1 - r0));
        const fT = Math.min(F, neck / 2, dyT / 2), fB = Math.min(F, neck / 2, dyB / 2);
        const cR = Math.min(RP, w / 2, h / 2);
        const cT = Math.max(0, Math.min(RP, dyT - fT, w / 2, h / 2));
        const cB = Math.max(0, Math.min(RP, dyB - fB, w / 2, h / 2));
        return top +
            ` V${n0 - fr} A${fr},${fr} 0 0 0 ${W + fr},${n0}` +
            ` H${l - fT} A${fT},${fT} 0 0 0 ${l},${n0 - fT}` +
            ` V${t + cT} A${cT},${cT} 0 0 1 ${l + cT},${t}` +
            ` H${r - cR} A${cR},${cR} 0 0 1 ${r},${t + cR}` +
            ` V${b - cR} A${cR},${cR} 0 0 1 ${r - cR},${b}` +
            ` H${l + cB} A${cB},${cB} 0 0 1 ${l},${b - cB}` +
            ` V${n1 + fB} A${fB},${fB} 0 0 0 ${l - fB},${n1}` +
            ` H${W + fr} A${fr},${fr} 0 0 0 ${W},${n1 + fr}` + rail;
    };

    const el = (tag, attrs, parent) => {
        const e = document.createElementNS(SVG, tag);
        for (const [k, v] of Object.entries(attrs)) e.setAttribute(k, v);
        parent?.appendChild(e);
        return e;
    };

    const create = (root) => {
        R = RP = cssPx('--panel-radius', 22);
        const uid = ++count;
        const rail = root.querySelector('.tg-pages-rail');
        const page = root.querySelector('.tg-pages-page');
        const inner = page.querySelector('.tg-pages-inner');
        const surface = root.querySelector('.tg-morph-surface');
        const fill = surface.querySelector('.tg-morph-fill');

        const shadeSvg = el('svg', { class: 'tg-morph-svg', 'aria-hidden': 'true' });
        const defs = el('defs', {}, shadeSvg);
        const blur = el('filter', { id: `tgMorphBlur${uid}`, x: '-20%', y: '-20%', width: '140%', height: '140%' }, defs);
        el('feGaussianBlur', { stdDeviation: '12' }, blur);
        const mask = el('mask', { id: `tgMorphOut${uid}`, maskUnits: 'userSpaceOnUse', x: '-200', y: '-200', width: '6000', height: '20000' }, defs);
        el('rect', { x: '-200', y: '-200', width: '6000', height: '20000', fill: 'white' }, mask);
        const maskPath = el('path', { fill: 'black' }, mask);
        const shadePath = el('path', { class: 'tg-morph-shade', transform: 'translate(0 8)', filter: `url(#tgMorphBlur${uid})` },
            el('g', { mask: `url(#tgMorphOut${uid})` }, shadeSvg));
        surface.insertBefore(shadeSvg, fill);
        const rimSvg = el('svg', { class: 'tg-morph-svg', 'aria-hidden': 'true' });
        const rimPath = el('path', { class: 'tg-morph-rim' }, rimSvg);
        surface.appendChild(rimSvg);

        let g = null;           // current shape: { n0, n1, l, t, r, b }
        let key = null;         // the page Blazor has rendered
        let want = null;        // the page asked for (a click runs ahead of Blazor)
        let band = null;        // the neck's place: the wanted page's icon
        let queue = [], pending = null, done = null, frame = 0;

        const box = () => root.getBoundingClientRect();
        const railSize = () => ({ W: rail.offsetWidth, H: rail.offsetHeight });
        const bandOf = (item) => {
            const o = box(), r = item.getBoundingClientRect();
            return { n0: r.top - o.top - PAD, n1: r.bottom - o.top + PAD };
        };
        const itemFor = (k) => rail.querySelector(`.tg-pages-item[data-key="${CSS.escape(k)}"]`);
        const pageRect = () => {
            const o = box(), p = page.getBoundingClientRect();
            return { l: p.left - o.left, t: p.top - o.top, r: p.right - o.left, b: p.bottom - o.top };
        };
        const gap = () => pageRect().l - railSize().W;

        // The three shapes the motion runs between
        const closed = (bd) => { const { W } = railSize(); return { ...bd, l: W, r: W, t: bd.n0, b: bd.n1 }; };
        const bulge = (bd) => {
            const l = railSize().W + gap();
            return { ...bd, l, t: bd.n0, b: bd.n1, r: l + (bd.n1 - bd.n0) };
        };
        const full = (bd) => ({ ...bd, ...pageRect() });
        const isClosed = () => !g || g.r - railSize().W < 0.5;

        const draw = () => {
            if (!g) return;
            const { W, H } = railSize();
            const o = box();
            const d = outline(W, H, g);
            const w = Math.ceil(Math.max(o.width, g.r)) + 2, h = Math.ceil(Math.max(o.height, g.b, H)) + 2;
            fill.style.width = `${w}px`;
            fill.style.height = `${h}px`;
            fill.style.clipPath = `path('${d}')`;
            for (const p of [shadePath, maskPath, rimPath]) p.setAttribute('d', d);
            for (const s of [shadeSvg, rimSvg]) { s.setAttribute('width', w); s.setAttribute('height', h); }

            // Keep the content inside the shape while it moves
            const p = pageRect();
            if (frame && p.b - p.t > 1 && !isClosed()) {
                const cr = Math.min(RP, (g.r - g.l) / 2, (g.b - g.t) / 2);
                page.style.clipPath = `inset(${Math.max(0, g.t - p.t)}px ${Math.max(0, p.r - g.r)}px ` +
                    `${Math.max(0, p.b - g.b)}px ${Math.max(0, g.l - p.l)}px round ${Math.max(0, cr)}px)`;
            } else {
                page.style.clipPath = '';
            }
        };

        // Content: hidden at once, revealed in a short stagger once the shape is there
        const hide = () => inner.classList.remove('is-revealed');
        const reveal = () => {
            const parts = [...inner.children].flatMap(c => (c.classList.contains('tg-set-stack') ? [...c.children] : [c]));
            parts.forEach((p, i) => p.style.setProperty('--tg-i', Math.min(i, 8)));
            inner.classList.add('is-revealed');
        };

        // Runs steps one after another from wherever the shape is now; a step whose
        // target is not known yet (the page has not rendered) waits for rendered()
        const run = (steps, then) => {
            cancelAnimationFrame(frame);
            frame = 0;
            queue = steps;
            pending = null;
            done = then;
            next();
        };
        const next = () => {
            const step = queue.shift();
            if (!step) {
                frame = 0;
                draw();
                const cb = done;
                done = null;
                cb?.();
                return;
            }
            const target = step.to();
            if (!target) { pending = step; return; }
            const from = { ...g };
            const ms = reduced() ? 0 : step.ms;
            const start = performance.now();
            const tick = (now) => {
                const t = ms ? Math.min(1, (now - start) / ms) : 1;
                const e = step.ease(t);
                const to = step.live ? (step.to() ?? target) : target;   // live: follows the page while it loads
                g = {};
                for (const k of Object.keys(to)) g[k] = lerp(from[k], to[k], e);
                draw();
                if (t < 1) frame = requestAnimationFrame(tick);
                else next();
            };
            frame = requestAnimationFrame(tick);
        };

        const ready = () => key === want;
        const revealIfReady = () => { if (ready()) reveal(); };

        const open = (bd) => run([
            { to: () => bulge(bd), ms: 200, ease: easeOut },
            { to: () => (ready() ? full(bd) : null), ms: 460, ease: easeSoft, live: true },
        ], revealIfReady);

        const move = (bd) => run([
            { to: () => ({ ...g, n0: bd.n0, n1: bd.n1 }), ms: 380, ease: easeInOut },
            { to: () => (ready() ? full(bd) : null), ms: 260, ease: easeOut, live: true },
        ], revealIfReady);

        // Go to page k (from a click or from Blazor); its icon gives the neck's place
        const go = (k) => {
            if (!k || k === want) return;
            want = k;
            hide();
            if (phone()) return;
            const item = itemFor(k);
            if (!item) return;
            band = bandOf(item);
            if (isClosed()) { g = closed(band); open(band); }
            else move(band);
        };

        root.addEventListener('click', (e) => {
            if (phone() || e.button !== 0 || e.ctrlKey || e.metaKey || e.shiftKey || e.altKey) return;
            const item = e.target instanceof Element ? e.target.closest('.tg-pages-item') : null;
            if (item) go(item.dataset.key);   // Blazor navigates as usual
        });

        // Size changes (content loading, window resizing): settle the shape where it is. Rail and
        // page are watched too: while the rail is the taller one the whole block keeps its size
        // when the page's content grows, and the outline stayed behind (the page drawn broken).
        const resized = new ResizeObserver(() => {
            if (frame || pending) return;
            if (phone()) { page.style.clipPath = ''; return; }
            const item = want ? itemFor(want) : null;
            if (item) band = bandOf(item);
            g = item && !isClosed() ? full(band) : closed(band ?? bandOf(rail.querySelector('.tg-pages-item') ?? rail));
            draw();
        });
        for (const e of [root, rail, page]) resized.observe(e);

        root.classList.add('is-morph');
        g = closed(bandOf(rail.querySelector('.tg-pages-item') ?? rail));
        draw();

        return {
            rendered(k) {
                key = k;
                if (phone()) {
                    want = k;
                    if (k) reveal();
                    return;
                }
                if (k !== want) { go(k); return; }   // not from a click: back button, picker, first load
                if (pending) { queue.unshift(pending); pending = null; next(); }
                else if (!frame && ready()) {
                    run([{ to: () => full(band), ms: 220, ease: easeOut, live: true }], reveal);
                }
            },
        };
    };

    return {
        /** Called by RailPages.razor after every change of sub-page. */
        rendered(root, key) {
            if (!root) return;
            let m = instances.get(root);
            if (!m) { m = create(root); instances.set(root, m); }
            m.rendered(key);
        },
    };
})();

// Support heart (the Community module's .tg-heart): beats now and then, at a random interval (8 to 25 seconds). Looks the
// button up at each beat, so it survives Blazor re-rendering the header.
(() => {
    const reduced = () => window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    const next = () => setTimeout(beat, 8000 + Math.random() * 17000);
    const beat = () => {
        const heart = document.querySelector('.tg-heart');
        if (heart && !reduced() && !document.hidden) {
            heart.classList.remove('is-beating');
            void heart.offsetWidth; // restart the animation
            heart.classList.add('is-beating');
            heart.addEventListener('animationend', () => heart.classList.remove('is-beating'), { once: true });
        }
        next();
    };
    next();
})();

// Buttons of the reconnect box (Shared/ReconnectModal.razor). The circuit is down while it
// shows, so they call Blazor directly; when the server no longer has this session, reload.
document.addEventListener('click', async (e) => {
    const action = e.target.closest?.('[data-reconnect]')?.dataset.reconnect;
    if (!action) return;
    try {
        if (action === 'retry'  && await window.Blazor?.reconnect?.())     return;
        if (action === 'resume' && await window.Blazor?.resumeCircuit?.()) return;
    } catch { /* fall through to a reload */ }
    location.reload();
});

// Coming back after Trion was away (Blazor's own box does this; a custom one must). While the
// box is up, ask the server every 2 s (Blazor's own retries wait longer and longer) and, once
// it answers, reconnect, or reload when the session is gone (Trion restarted, "rejected").
(() => {
    let poll = null;
    const stop = () => { clearInterval(poll); poll = null; };
    const serverIsUp = async () => {
        try { await fetch('/', { method: 'HEAD', cache: 'no-store', redirect: 'manual' }); return true; }
        catch { return false; }
    };
    let busy = false;
    const comeBack = async () => {
        if (busy) return;
        busy = true;
        try {
            if (!await serverIsUp()) return;
            stop();
            try { if (await window.Blazor?.reconnect?.()) return; } catch { /* reload below */ }
            location.reload();
        } finally { busy = false; }
    };
    const watch = (modal) => modal.addEventListener('components-reconnect-state-changed', (e) => {
        const state = e.detail?.state;
        if (state === 'rejected') { stop(); location.reload(); }
        else if (['show', 'retrying', 'failed', 'resume-failed'].includes(state) && !poll) poll = setInterval(comeBack, 2000);
        else if (state === 'hide') stop();
    });
    const modal = document.getElementById('components-reconnect-modal');
    if (modal) watch(modal);
    else document.addEventListener('DOMContentLoaded', () => {
        const m = document.getElementById('components-reconnect-modal');
        if (m) watch(m);
    });
})();

// The login backdrop's textured layers (stone, mountains, smoke) are SVG filters: drawn live, the
// browser works them out again whenever anything on the page animates, which is far too slow
// without a graphics card. Each <svg data-bake> is therefore drawn once into the <canvas> after
// it, with the theme's colours written in, and the canvas is shown in its place. If anything
// fails the live drawing simply stays.
window.trionBakeBackdrop = async function () {
    const props = ['fill', 'fill-opacity', 'stroke', 'stroke-opacity', 'stroke-width', 'stroke-linecap', 'stroke-linejoin',
                   'opacity', 'stop-color', 'stop-opacity', 'flood-color', 'flood-opacity'];
    for (const svg of document.querySelectorAll('.lb-scene svg[data-bake]:not([data-bake="done"])')) {
        const canvas = svg.nextElementSibling;
        if (!(canvas instanceof HTMLCanvasElement)) continue;
        try {
            const box   = svg.viewBox.baseVal;
            const scale = 1.2;                               // 1600 units -> 1920 pixels
            const w = Math.round(box.width * scale), h = Math.round(box.height * scale);

            const copy   = svg.cloneNode(true);
            const live   = svg.querySelectorAll('*');
            const copied = copy.querySelectorAll('*');
            for (let i = 0; i < live.length; i++) {
                const style = getComputedStyle(live[i]);
                for (const p of props) copied[i].style.setProperty(p, style.getPropertyValue(p));
                copied[i].removeAttribute('class');
            }
            copy.removeAttribute('class');
            copy.removeAttribute('data-bake');
            copy.setAttribute('xmlns', 'http://www.w3.org/2000/svg');
            copy.setAttribute('width', w);
            copy.setAttribute('height', h);

            const image = new Image();
            image.src = 'data:image/svg+xml;charset=utf-8,' + encodeURIComponent(new XMLSerializer().serializeToString(copy));
            await image.decode();
            canvas.width = w;
            canvas.height = h;
            canvas.getContext('2d').drawImage(image, 0, 0, w, h);
            canvas.dataset.done = '';
            svg.dataset.bake = 'done';
        } catch (e) {
            console.warn('Login backdrop: a layer stays live', e);
        }
    }
};

// Apply the stored variant before Blazor starts so there is no flash
(() => {
    const stored = window.trionStore.get('trion_theme_dark');
    window.trionShell.setTheme(stored !== 'False' && stored !== 'false');
})();

// Right-click: Trion's own menu instead of the browser's (Print, Save as, View source say nothing
// here). Back, Forward and Reload, Copy for marked text, a link's address, every page of the side
// panel, Sign out. It is built here, with no call to the server, so it also works while the
// connection is away. Text fields keep the browser's menu (paste, spelling), and Shift + right-click
// always opens the browser's.
(() => {
    const ICONS = {
        back:    'M20 11H7.83l5.59-5.59L12 4l-8 8 8 8 1.41-1.41L7.83 13H20v-2z',
        forward: 'M12 4l-1.41 1.41L16.17 11H4v2h12.17l-5.58 5.59L12 20l8-8z',
        reload:  'M17.65 6.35A7.96 7.96 0 0 0 12 4a8 8 0 1 0 7.73 10h-2.08A6 6 0 1 1 12 6c1.66 0 3.14.69 4.22 1.78L13 11h7V4l-2.35 2.35z',
        copy:    'M16 1H4a2 2 0 0 0-2 2v14h2V3h12V1zm3 4H8a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h11a2 2 0 0 0 2-2V7a2 2 0 0 0-2-2zm0 16H8V7h11v14z',
        link:    'M3.9 12a3.1 3.1 0 0 1 3.1-3.1h4V7H7a5 5 0 0 0 0 10h4v-1.9H7A3.1 3.1 0 0 1 3.9 12zM8 13h8v-2H8v2zm9-6h-4v1.9h4a3.1 3.1 0 0 1 0 6.2h-4V17h4a5 5 0 0 0 0-10z',
        open:    'M19 19H5V5h7V3H5a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h14a2 2 0 0 0 2-2v-7h-2v7zM14 3v2h3.59l-9.83 9.83 1.41 1.41L19 6.41V10h2V3h-7z',
        signout: 'M17 7l-1.41 1.41L18.17 11H8v2h10.17l-2.58 2.58L17 17l5-5zM4 5h8V3H4a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h8v-2H4V5z',
    };
    const inWindow = !!window.chrome?.webview;   // Trion.exe: no tabs there
    let menu = null;

    const close = () => { menu?.remove(); menu = null; };

    const icon = (path) => {
        const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
        svg.setAttribute('viewBox', '0 0 24 24');
        svg.setAttribute('aria-hidden', 'true');
        const p = document.createElementNS('http://www.w3.org/2000/svg', 'path');
        p.setAttribute('d', path);
        svg.appendChild(p);
        return svg;
    };

    const item = (label, glyph, run, { disabled = false, current = false } = {}) => {
        const b = document.createElement('button');
        b.type = 'button';
        b.className = 'tg-ctx-item';
        b.setAttribute('role', 'menuitem');
        b.disabled = disabled;
        if (current) b.setAttribute('aria-current', 'page');
        const slot = document.createElement('span');
        slot.className = 'tg-ctx-icon';
        if (glyph) slot.appendChild(typeof glyph === 'string' ? icon(glyph) : glyph);
        const text = document.createElement('span');
        text.textContent = label;
        b.append(slot, text);
        b.addEventListener('click', () => { close(); run(); });
        return b;
    };

    const group = (title, items) => {
        if (items.length === 0) return null;
        const g = document.createElement('div');
        g.className = 'tg-ctx-group';
        g.setAttribute('role', 'group');
        if (title) {
            const t = document.createElement('div');
            t.className = 'tg-ctx-title';
            t.textContent = title;
            g.setAttribute('aria-label', title);
            g.appendChild(t);
        }
        g.append(...items);
        return g;
    };

    const copy = async (text) => {
        try { await navigator.clipboard.writeText(text); }
        catch { document.execCommand('copy'); }   // marked text, where the clipboard API is refused
    };

    document.addEventListener('contextmenu', (e) => {
        if (e.shiftKey || e.defaultPrevented) return;
        const target = e.target instanceof Element ? e.target : null;
        if (!target) return;
        if (target.closest('.tg-ctx')) { e.preventDefault(); return; }
        if (target.closest('input, textarea, select, [contenteditable=""], [contenteditable="true"]')) { close(); return; }

        e.preventDefault();
        close();

        const marked = String(window.getSelection?.() ?? '').trim();
        const anchor = target.closest('a[href]');
        const groups = [];

        const forThis = [];
        if (marked) forThis.push(item('Copy', ICONS.copy, () => copy(marked)));
        if (anchor && !anchor.getAttribute('href').startsWith('#')) {
            if (!inWindow) forThis.push(item('Open in a new tab', ICONS.open, () => window.open(anchor.href, '_blank', 'noopener')));
            forThis.push(item('Copy the link', ICONS.link, () => copy(anchor.href)));
        }
        groups.push(group(null, forThis));

        // navigation.canGoBack where the browser has it; elsewhere the buttons simply stay on
        const nav = window.navigation;
        groups.push(group(null, [
            item('Back',    ICONS.back,    () => history.back(),    { disabled: nav ? !nav.canGoBack : false }),
            item('Forward', ICONS.forward, () => history.forward(), { disabled: nav ? !nav.canGoForward : false }),
            item('Reload',  ICONS.reload,  () => location.reload()),
        ]));

        // The side panel's pages: clicking the real link keeps Blazor's own navigation
        const pages = [...document.querySelectorAll('.trion-nav a.trion-nav-item[href]')];
        groups.push(group('Go to', pages.map(a => item(
            a.getAttribute('aria-label') || a.textContent.trim(),
            a.querySelector('.trion-nav-icon svg')?.cloneNode(true) ?? null,
            () => a.click(),
            { current: a.classList.contains('active') }))));

        if (pages.length > 0)
            groups.push(group(null, [item('Sign out', ICONS.signout, () => { location.href = 'auth/signout'; })]));

        menu = document.createElement('div');
        menu.className = 'tg-ctx tg-glass';
        menu.setAttribute('role', 'menu');
        menu.setAttribute('aria-label', 'Trion');
        const list = document.createElement('div');
        list.className = 'tg-ctx-list';
        list.append(...groups.filter(Boolean));
        menu.appendChild(list);
        document.body.appendChild(menu);

        // Inside the window, whichever corner was clicked
        const pad = 8, r = menu.getBoundingClientRect();
        menu.style.left = Math.max(pad, Math.min(e.clientX, innerWidth  - r.width  - pad)) + 'px';
        menu.style.top  = Math.max(pad, Math.min(e.clientY, innerHeight - r.height - pad)) + 'px';
        if (e.button !== 2) menu.querySelector('.tg-ctx-item:not(:disabled)')?.focus();   // opened from the keyboard
    });

    document.addEventListener('pointerdown', (e) => {
        if (menu && !(e.target instanceof Element && e.target.closest('.tg-ctx'))) close();
    }, true);
    document.addEventListener('keydown', (e) => {
        if (!menu) return;
        if (e.key === 'Escape') { close(); return; }
        if (e.key !== 'ArrowDown' && e.key !== 'ArrowUp') return;
        e.preventDefault();
        const items = [...menu.querySelectorAll('.tg-ctx-item:not(:disabled)')];
        const at = items.indexOf(document.activeElement);
        const step = e.key === 'ArrowDown' ? 1 : -1;
        items[(at + step + items.length) % items.length]?.focus();
    });
    window.addEventListener('blur', close);
    window.addEventListener('resize', close);
    window.addEventListener('popstate', close);
    document.addEventListener('scroll', (e) => {
        if (menu && !(e.target instanceof Element && e.target.closest('.tg-ctx'))) close();
    }, true);
})();
