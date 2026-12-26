'use strict';
const root = new URL('./', self.location.href);
const cacheName = 'ln-wallet-0.3.0-payment-retry-' + root.pathname;
const offlineUrl = new URL('offline', root).href;
const publicAssets = [offlineUrl, ...['assets/wallet.css', 'assets/wallet.js', 'assets/icon-192.png', 'assets/icon-512.png'].map(p => new URL(p, root).href)];
self.addEventListener('install', event => {
    event.waitUntil(caches.open(cacheName).then(cache => cache.addAll(publicAssets.map(url => new Request(url, { credentials: 'omit' })))).then(() => self.skipWaiting()));
});
async function activateWallet() {
    try {
        // Cache storage is shared across stores. Older releases also used tags like "history-share".
        const walletCache = /^ln-wallet-\d+\.\d+\.\d+-(?:[a-z-]+-)?(\/.*)$/;
        const obsolete = (await caches.keys()).filter(name =>
            name !== cacheName && walletCache.exec(name)?.[1] === root.pathname);
        await Promise.all(obsolete.map(name => caches.delete(name)));
    } catch {
        // Fallbacks already target the active cache, so cleanup can safely fail.
        console.warn('Could not remove old Lightning wallet caches.');
    }
    await self.clients.claim();
}
self.addEventListener('activate', event => event.waitUntil(activateWallet()));
self.addEventListener('fetch', event => {
    const request = event.request;
    if (request.method !== 'GET') return;
    const url = new URL(request.url);
    if (url.origin !== root.origin || !url.pathname.startsWith(root.pathname)) return;
    if (publicAssets.includes(url.href)) {
        event.respondWith(fetch(new Request(request.url, { credentials: 'omit' })).catch(() => caches.match(request.url, { cacheName })));
    } else if (request.mode === 'navigate') {
        // Only a generic offline page is a fallback. Never store authenticated responses.
        event.respondWith(fetch(request).catch(() => caches.match(offlineUrl, { cacheName })));
    }
});
