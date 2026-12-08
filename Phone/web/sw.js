'use strict';

// Keeps the app's own files so it opens (and says the PC can't be reached) when the phone is offline. Never touches /v1/:
// nothing from the API is ever stored here. Files are fetched first, so a change saved on the PC shows on the next load.
const CACHE = 'alexander-shell-1';
const SHELL = ['./', 'app.js', 'style.css', 'manifest.webmanifest', 'icon.svg', 'icon-192.png', 'icon-512.png'];

self.addEventListener('install', event => {
	event.waitUntil(caches.open(CACHE).then(cache => cache.addAll(SHELL)).then(() => self.skipWaiting()));
});

self.addEventListener('activate', event => {
	event.waitUntil(caches.keys().then(keys => Promise.all(keys.filter(key => key !== CACHE).map(key => caches.delete(key)))).then(() => self.clients.claim()));
});

self.addEventListener('fetch', event => {
	const url = new URL(event.request.url);

	if (event.request.method !== 'GET' || url.origin !== self.location.origin || url.pathname.startsWith('/v1/')) {
		return;
	}

	event.respondWith(
		fetch(event.request)
			.then(response => {
				if (response.ok) {
					const copy = response.clone();
					caches.open(CACHE).then(cache => cache.put(event.request, copy));
				}

				return response;
			})
			.catch(() => caches.match(event.request).then(found => found || Response.error())));
});
