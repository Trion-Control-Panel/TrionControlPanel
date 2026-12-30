// push-sw.js -- service worker for Trion push notifications.
// Lives at the site root so its scope covers every page.

self.addEventListener('install', () => self.skipWaiting());
self.addEventListener('activate', event => event.waitUntil(self.clients.claim()));

self.addEventListener('push', event => {
    let data = {};
    try { data = event.data ? event.data.json() : {}; } catch { data = { body: event.data?.text() }; }

    event.waitUntil(self.registration.showNotification(data.title || 'Trion', {
        body:  data.body || '',
        icon:  '/trion-logo.png',
        badge: '/trion-logo.png',
        tag:   data.tag,
        data:  { url: data.url || '/' },
    }));
});

self.addEventListener('notificationclick', event => {
    event.notification.close();
    const url = new URL(event.notification.data?.url || '/', self.location.origin).href;

    event.waitUntil((async () => {
        const windows = await self.clients.matchAll({ type: 'window', includeUncontrolled: true });
        for (const client of windows) {
            if (new URL(client.url).origin === self.location.origin) {
                await client.focus();
                if ('navigate' in client) await client.navigate(url);
                return;
            }
        }
        await self.clients.openWindow(url);
    })());
});
