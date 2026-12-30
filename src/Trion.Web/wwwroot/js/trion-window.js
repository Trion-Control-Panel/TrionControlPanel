// Inside the Trion window on Windows (Trion.exe, WebView2) only: links the window to Trion
// Control Panel. The window says whether it has a key; when it has none and someone is signed
// in, this asks Trion for one (POST /api/window/link, signed-in and local only) and hands it
// over. The window then gets notifications and tray status with that key, also while nobody
// is signed in (Api/WindowEndpoints.cs). In a normal browser this does nothing.
(() => {
    const host = window.chrome && window.chrome.webview;
    if (!host) return;
    window.trionInWindow = true;

    let asking = false;
    async function link() {
        if (asking) return;
        asking = true;
        try {
            const r = await fetch('/api/window/link', {
                method: 'POST',
                credentials: 'same-origin',
                redirect: 'manual',                       // signed out: the sign-in redirect is not a key
                headers: { 'X-Trion-Window': '1' },
            });
            if (!r.ok || !(r.headers.get('content-type') || '').includes('json')) return;
            const { key } = await r.json();
            if (key) host.postMessage({ type: 'trion-window-key', key });
        } catch (_) { /* try again on the next page load */ }
        finally { asking = false; }
    }

    // The page's theme colours for the window's title bar and tray menu, again whenever they change
    // (light/dark or another accent): MudBlazor keeps them as --mud-palette-* on the root
    let lastTheme = '';
    function sendTheme() {
        const css  = getComputedStyle(document.documentElement);
        const v    = (name) => css.getPropertyValue(name).trim();
        const theme = {
            type:       'trion-window-theme',
            mode:       document.documentElement.getAttribute('data-theme') === 'light' ? 'light' : 'dark',
            background: v('--mud-palette-background'),
            surface:    v('--mud-palette-surface'),
            panel:      v('--mud-palette-appbar-background') || v('--mud-palette-drawer-background'),
            text:       v('--mud-palette-text-primary'),
            muted:      v('--mud-palette-text-secondary'),
            accent:     v('--mud-palette-primary'),
        };
        if (!theme.accent) return;   // MudBlazor's theme not there yet
        const json = JSON.stringify(theme);
        if (json === lastTheme) return;
        lastTheme = json;
        host.postMessage(theme);
    }
    // A theme switch changes html[data-theme] first and MudBlazor's <style> (in the body) a moment later:
    // read on the next frame and once more after that, so the window never gets the colours before the change
    let pending = 0;
    function soon() {
        if (pending) return;
        pending = requestAnimationFrame(() => {
            pending = 0;
            sendTheme();
            setTimeout(sendTheme, 150);
        });
    }
    new MutationObserver(soon).observe(document.documentElement, { attributes: true, attributeFilter: ['data-theme', 'style', 'class'] });
    new MutationObserver(soon).observe(document.documentElement, { childList: true, subtree: true, characterData: true });
    window.addEventListener('load', soon);
    setInterval(sendTheme, 1000);   // safety net; sends only when the colours changed

    host.addEventListener('message', (e) => {
        const m = e.data;
        if (m && m.type === 'trion-window' && m.linked === false) link();
    });
    host.postMessage({ type: 'trion-window-hello' });
})();
