// push.js -- browser side of Settings → Notifications (imported as an ES module).

const SW_URL = '/push-sw.js';

function supported() {
    return 'serviceWorker' in navigator && 'PushManager' in window && 'Notification' in window;
}

async function currentSubscription() {
    const reg = await navigator.serviceWorker.getRegistration('/');
    return reg ? await reg.pushManager.getSubscription() : null;
}

function keyToBytes(base64url) {
    const pad = '='.repeat((4 - base64url.length % 4) % 4);
    const raw = atob((base64url + pad).replace(/-/g, '+').replace(/_/g, '/'));
    return Uint8Array.from(raw, c => c.charCodeAt(0));
}

function browserLabel() {
    const ua = navigator.userAgent;
    const browser = /Edg\//.test(ua) ? 'Edge' : /OPR\//.test(ua) ? 'Opera' : /Firefox\//.test(ua) ? 'Firefox'
                  : /Chrome\//.test(ua) ? 'Chrome' : /Safari\//.test(ua) ? 'Safari' : 'Browser';
    const os = /Android/.test(ua) ? 'Android' : /iPhone|iPad/.test(ua) ? 'iOS' : /Windows/.test(ua) ? 'Windows'
             : /Mac OS/.test(ua) ? 'macOS' : /Linux/.test(ua) ? 'Linux' : '';
    return os ? `${browser} on ${os}` : browser;
}

/** { supported, secure, permission, endpoint, embedded } */
export async function state() {
    // The Trion window on Windows (WebView2) has no Web Push
    if (window.chrome?.webview) return { supported: false, secure: true, permission: 'default', endpoint: null, embedded: true };
    if (!window.isSecureContext) return { supported: supported(), secure: false, permission: 'default', endpoint: null };
    if (!supported())            return { supported: false, secure: true, permission: 'default', endpoint: null };
    const sub = await currentSubscription();
    return { supported: true, secure: true, permission: Notification.permission, endpoint: sub?.endpoint ?? null };
}

/** Asks for permission and subscribes. Returns { endpoint, p256dh, auth, label } or { error }. */
export async function subscribe(publicKey) {
    if (!window.isSecureContext) return { error: 'Push notifications need HTTPS (or localhost).' };
    if (!supported())            return { error: 'This browser does not support push notifications.' };

    const permission = await Notification.requestPermission();
    if (permission !== 'granted') return { error: 'Notifications are blocked for this site in the browser settings.' };

    const reg = await navigator.serviceWorker.register(SW_URL, { scope: '/' });
    await navigator.serviceWorker.ready;

    let sub = await reg.pushManager.getSubscription();
    // A subscription made with a different server key cannot be reused
    if (sub && sub.options?.applicationServerKey) {
        const current = new Uint8Array(sub.options.applicationServerKey);
        const wanted  = keyToBytes(publicKey);
        if (current.length !== wanted.length || current.some((b, i) => b !== wanted[i])) {
            await sub.unsubscribe();
            sub = null;
        }
    }
    sub ??= await reg.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: keyToBytes(publicKey) });

    const json = sub.toJSON();
    return { endpoint: json.endpoint, p256dh: json.keys.p256dh, auth: json.keys.auth, label: browserLabel() };
}

/** Unsubscribes this browser. Returns the endpoint it had, or null. */
export async function unsubscribe() {
    const sub = supported() ? await currentSubscription() : null;
    if (!sub) return null;
    const endpoint = sub.endpoint;
    await sub.unsubscribe();
    return endpoint;
}
