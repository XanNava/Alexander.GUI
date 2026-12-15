'use strict';

// Asking the owner for access (the page's half of "Request access"; the relay's half is Storage\Access.cs, the PC's is Relay\RelayAccess.cs).
//
//   begin()   makes an ECDH P-256 key pair HERE (the private key is not extractable and lives in IndexedDB; it never leaves this browser),
//             posts {name, note, public key, device, poll secret} to the relay and keeps {request id, poll secret, public key} in local storage.
//   poll()    asks the relay, with the poll secret, what became of it: pending, declined, or approved - then the answer is a ciphertext that
//             only this browser's private key opens: the owner's PC encrypted the link to the public key above (ECDH + HKDF + AES-GCM).
//   open()    decrypts it. The result is the link code (alxg1.…), which friend.js takes in like any other link.
//
// What the relay sees: the name and note (it must, to show them), the PUBLIC key, a hash of the poll secret, and the ciphertext. It never sees
// the private key, and never sees a friend key or signing secret in the clear. Nothing here is logged, and nothing secret is shown back.
//
// The same maths on the PC (System.Security.Cryptography), so the two must agree:
//   shared    = ECDH(private, other's public), the 32-byte x coordinate
//   key       = HKDF-SHA256(shared, salt = request id (UTF-8), info = "alexander-access-v1") -> 32 bytes
//   plaintext = AES-256-GCM(key, nonce 12 bytes, AAD = request id (UTF-8)); the ciphertext carries its 16-byte tag at the end
// The bundle is {"epk": the PC's one-time public key, "n": nonce, "ct": ciphertext + tag}, each base64url.

(() => {
	const STORE = 'alx.access.v1';
	const DEVICE = 'alx.access.device.v1';
	const KEY_NAME = 'access';
	const INFO = 'alexander-access-v1';
	const te = new TextEncoder();
	const td = new TextDecoder();

	const b64u = bytes => {
		let text = '';

		for (const byte of new Uint8Array(bytes)) {
			text += String.fromCharCode(byte);
		}

		return btoa(text).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
	};

	const unb64u = text => {
		const plain = String(text).replace(/-/g, '+').replace(/_/g, '/');
		return Uint8Array.from(atob(plain + '='.repeat((4 - plain.length % 4) % 4)), char => char.charCodeAt(0));
	};

	function idb() {
		return new Promise((resolve, reject) => {
			const open = indexedDB.open('alexander-friend', 1);
			open.onupgradeneeded = () => open.result.createObjectStore('k');
			open.onsuccess = () => resolve(open.result);
			open.onerror = () => reject(open.error);
		});
	}

	async function idbRun(mode, work) {
		const db = await idb();

		try {
			return await new Promise((resolve, reject) => {
				const tx = db.transaction('k', mode);
				const request = work(tx.objectStore('k'));
				tx.oncomplete = () => resolve(request && request.result);
				tx.onerror = () => reject(tx.error);
				tx.onabort = () => reject(tx.error);
			});
		} finally {
			db.close();
		}
	}

	const supported = () => !!(window.crypto && crypto.subtle && window.indexedDB && window.isSecureContext !== false);

	// What is kept between visits: the request's id, its poll secret, the public key (so the safety code can be shown again), when it was made.
	function saved() {
		try {
			const value = JSON.parse(localStorage.getItem(STORE) || 'null');
			return value && /^[a-f0-9]{16}$/.test(value.id || '') && /^[A-Za-z0-9_-]{43}$/.test(value.poll || '') && /^[A-Za-z0-9_-]{87}$/.test(value.pub || '') ? value : null;
		} catch {
			return null;
		}
	}

	function device() {
		try {
			const kept = localStorage.getItem(DEVICE);

			if (/^[a-z0-9]{16,40}$/.test(kept || '')) {
				return kept;
			}
		} catch { /* no storage: a new one each time (the relay's other limits still hold) */ }

		const made = [...crypto.getRandomValues(new Uint8Array(10))].map(byte => byte.toString(16).padStart(2, '0')).join('');

		try {
			localStorage.setItem(DEVICE, made);
		} catch { /* ignore */ }

		return made;
	}

	// Six digits, in two groups, from the public key: the page shows the one for the key it made, the PC shows the one for the key it was given. If
	// they differ, somebody changed the key on the way.
	async function safetyCode(publicKey) {
		const digest = new Uint8Array(await crypto.subtle.digest('SHA-256', unb64u(publicKey)));
		const number = ((digest[0] << 24 | digest[1] << 16 | digest[2] << 8 | digest[3]) >>> 0) % 1000000;
		const text = String(number).padStart(6, '0');
		return text.slice(0, 3) + ' ' + text.slice(3);
	}

	async function call(method, path, { body, poll, timeout = 15000 } = {}) {
		const controller = new AbortController();
		const timer = setTimeout(() => controller.abort(), timeout);

		try {
			const headers = {};

			if (body !== undefined) {
				headers['Content-Type'] = 'application/json';
			}

			if (poll) {
				headers['X-Access-Poll'] = poll;
			}

			const res = await fetch(path, { method, headers, body: body === undefined ? undefined : JSON.stringify(body), cache: 'no-store', credentials: 'omit', referrerPolicy: 'no-referrer', signal: controller.signal });
			let data = null;

			try {
				data = await res.json();
			} catch { /* no body */ }

			return { status: res.status, data, retry: Number(res.headers.get('Retry-After')) || 0 };
		} finally {
			clearTimeout(timer);
		}
	}

	// Is the owner taking requests? true / false; null when the relay can't say (an older one, or no network).
	async function status() {
		try {
			const res = await call('GET', '/v1/access/status', { timeout: 8000 });
			return res.status === 200 && res.data && typeof res.data.open === 'boolean' ? res.data.open : null;
		} catch {
			return null;
		}
	}

	async function forgetLocal() {
		try {
			localStorage.removeItem(STORE);
		} catch { /* ignore */ }

		try {
			await idbRun('readwrite', store => store.delete(KEY_NAME));
		} catch { /* nothing kept */ }
	}

	// Ask. Throws an Error with words for the person (never the relay's raw text beyond its own short message).
	async function begin(name, note) {
		if (!supported()) {
			throw new Error("This browser can't make the key a request needs. Ask the owner for a link instead.");
		}

		// An earlier request that lost its key (or that the person started over): let go of it first, so the relay doesn't think this device is still waiting.
		const old = saved();

		if (old) {
			try {
				await call('DELETE', '/v1/access/' + old.id, { poll: old.poll, timeout: 8000 });
			} catch { /* it runs out by itself */ }

			await forgetLocal();
		}

		const pair = await crypto.subtle.generateKey({ name: 'ECDH', namedCurve: 'P-256' }, false, ['deriveBits']);
		const pub = b64u(await crypto.subtle.exportKey('raw', pair.publicKey));
		const poll = b64u(crypto.getRandomValues(new Uint8Array(32)));
		let res;

		try {
			res = await call('POST', '/v1/access/request', { body: { name, note, key: pub, device: device(), poll } });
		} catch {
			throw new Error("Couldn't reach the relay. Check your connection and try again.");
		}

		if (res.status === 403) {
			throw new Error('The owner is not taking requests right now. Ask them for a link instead.');
		}

		if (res.status !== 201 || !res.data || !/^[a-f0-9]{16}$/.test(res.data.id || '')) {
			throw new Error(res.data && typeof res.data.error === 'string' && res.data.error.length < 120 ? res.data.error[0].toUpperCase() + res.data.error.slice(1) + '.' : "That didn't go through. Try again in a while.");
		}

		try {
			await idbRun('readwrite', store => store.put(pair.privateKey, KEY_NAME));
		} catch {
			// A browser that can't keep the key: the request is cancelled rather than left waiting for an answer nobody could open.
			try {
				await call('DELETE', '/v1/access/' + res.data.id, { poll, timeout: 8000 });
			} catch { /* it runs out */ }

			throw new Error("This browser can't keep the key a request needs (private browsing?). Ask the owner for a link instead.");
		}

		const kept = { id: res.data.id, poll, pub, at: Date.now() };
		localStorage.setItem(STORE, JSON.stringify(kept));
		return { id: kept.id, pub, at: kept.at, code: await safetyCode(pub) };
	}

	// What became of it: {state: 'none'} (nothing asked), 'pending', 'declined', 'gone' (ran out or unknown: ask again), 'approved' + bundle, 'offline'.
	async function poll() {
		const mine = saved();

		if (!mine) {
			return { state: 'none' };
		}

		let res;

		try {
			res = await call('GET', '/v1/access/' + mine.id, { poll: mine.poll, timeout: 20000 });
		} catch {
			return { state: 'offline' };
		}

		if (res.status === 404) {
			return { state: 'gone' };
		}

		if (res.status === 429) {
			return { state: 'offline', retry: res.retry };
		}

		if (res.status !== 200 || !res.data) {
			return { state: 'offline' };
		}

		if (res.data.state === 'approved' && res.data.bundle) {
			return { state: 'approved', bundle: res.data.bundle, id: mine.id };
		}

		return { state: res.data.state === 'declined' ? 'declined' : 'pending' };
	}

	// The link code inside an approved answer, or an Error when this browser's key doesn't open it.
	async function open(bundle, id) {
		const mine = saved();

		if (!mine || mine.id !== id) {
			throw new Error('This answer is not for this device.');
		}

		let priv;

		try {
			priv = await idbRun('readonly', store => store.get(KEY_NAME));
		} catch {
			priv = null;
		}

		if (!priv) {
			throw new Error('This device lost the key it asked with. Ask again.');
		}

		try {
			const epk = await crypto.subtle.importKey('raw', unb64u(bundle.epk), { name: 'ECDH', namedCurve: 'P-256' }, false, []);
			const shared = await crypto.subtle.deriveBits({ name: 'ECDH', public: epk }, priv, 256);
			const ikm = await crypto.subtle.importKey('raw', shared, 'HKDF', false, ['deriveKey']);
			const aes = await crypto.subtle.deriveKey({ name: 'HKDF', hash: 'SHA-256', salt: te.encode(id), info: te.encode(INFO) }, ikm, { name: 'AES-GCM', length: 256 }, false, ['decrypt']);
			const plain = await crypto.subtle.decrypt({ name: 'AES-GCM', iv: unb64u(bundle.n), additionalData: te.encode(id), tagLength: 128 }, aes, unb64u(bundle.ct));
			return td.decode(plain);
		} catch {
			throw new Error("This answer couldn't be opened with this device's key. Ask again.");
		}
	}

	// The visitor has what they came for (or gave up): the relay lets go and so does this browser.
	async function finish() {
		const mine = saved();

		if (mine) {
			try {
				await call('DELETE', '/v1/access/' + mine.id, { poll: mine.poll, timeout: 8000 });
			} catch { /* it runs out by itself */ }
		}

		await forgetLocal();
	}

	async function current() {
		const mine = saved();
		return mine ? { id: mine.id, pub: mine.pub, at: mine.at, code: await safetyCode(mine.pub) } : null;
	}

	window.FriendAccess = { supported, status, begin, poll, open, finish, current, safetyCode, b64u, unb64u };
})();
