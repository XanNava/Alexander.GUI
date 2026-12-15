'use strict';

// Keeps the app's own files so it opens (and says the PC can't be reached) when the phone is offline. Never touches /v1/:
// nothing from the API (or from the friend pages) is ever stored here. Files are fetched first, so a change saved on the PC shows on the next load.
const CACHE = 'alexander-shell-3';
const SHELL = ['./', 'app.js', 'relay.js', 'relay-ui.js', 'share-ui.js', 'style.css', 'manifest.webmanifest', 'icon.svg', 'icon-192.png', 'icon-512.png'];

self.addEventListener('install', event => {
	event.waitUntil(caches.open(CACHE).then(cache => cache.addAll(SHELL)).then(() => self.skipWaiting()));
});

self.addEventListener('activate', event => {
	event.waitUntil(caches.keys().then(keys => Promise.all(keys.filter(key => key !== CACHE).map(key => caches.delete(key)))).then(() => self.clients.claim()));
});

self.addEventListener('fetch', event => {
	const url = new URL(event.request.url);

	// Never the friend pages either: a friend link has its key in the address (/f/<token>, or /friend?k=...), which must not end up as a key in a cache.
	if (event.request.method !== 'GET' || url.origin !== self.location.origin || url.pathname.startsWith('/v1/') || url.pathname === '/friend' || url.pathname === '/access' || url.pathname.startsWith('/f/')) {
		return;
	}

	event.respondWith(
		fetch(event.request)
			.then(response => {
				if (response.ok) {
					const copy = response.clone();
					caches.open(CACHE).then(cache => cache.put(event.request, copy));
					return response;
				}

				// A relay at its free-tier limit answers 429 to everything: the copy we have is better than that.
				return caches.match(event.request).then(found => found || response);
			})
			.catch(() => caches.match(event.request).then(found => found || Response.error())));
});
