'use strict';

// Relay mode: the phone talks to the PC through one or more relays (Alexander.ProxyServer, on a free cloud host) instead of
// straight to the PC over Tailscale. The PC dials out to a relay and puts what the app shows (projects, runs, usage) there;
// this phone reads it, and sends commands (run, stop, answer, edit) that the PC fetches.
//
// What is trusted:
//   - the relay is NOT trusted with commands. Each one is signed here with HMAC-SHA256 (WebCrypto) using the secret from the
//     pairing code, which never leaves this phone; the PC checks the signature, the clock, a one-time number and the route
//     before it lets the app's API see the command. A relay can read, delay and drop - it can't make one up.
//   - the relay's key (Bearer) only lets this phone read state and queue commands; the PC can turn it off.
//
// Limits: every relay says how close it is to its free-tier limits (X-Alexander-Limit: ok | near | over). Near or over, down,
// slow or not the one the PC is connected to: this moves on to the next relay in the pairing code by itself, and follows the
// "the PC went to ..." note the PC leaves behind.
//
// No DOM in here (the views are in relay-ui.js); app.js calls Relay.api() where it would call fetch.

const Relay = (() => {
	const STORE = 'alx.relay.v1';
	const enc = new TextEncoder();
	const dec = new TextDecoder();

	// The state channels the PC fills; every other read is a signed command.
	const CHANNELS = { '/v1/projects': 'projects', '/v1/runs': 'runs', '/v1/usage': 'usage' };
	const CACHE_MS = 6000;
	const FULL_MS = 60000;
	const PROBE_MS = 20000;

	const me = { active: false, paired: false };
	let targets = [];
	let current = null;
	let pinned = null;
	let signKey = null;
	let started = null;
	let notice = '';
	let noticeTimer = 0;
	let loop = 0;
	let cache = {};
	let inflight = {};
	const listeners = [];

	class RelayError extends Error {
		constructor(status, body, message) {
			super(message || (body && body.error) || (status === 0 ? "can't reach a relay" : `error ${status}`));
			this.status = status;
			this.body = body && typeof body === 'object' ? body : {};
		}
	}

	const now = () => Date.now();
	const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
	const emit = () => { for (const listener of listeners) { try { listener(); } catch { /* a view's problem */ } } };

	// --- encoding ---------------------------------------------------------------------------------------------

	const b64u = bytes => {
		let text = '';

		for (const byte of new Uint8Array(bytes)) {
			text += String.fromCharCode(byte);
		}

		return btoa(text).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
	};

	const unb64u = text => {
		const plain = text.replace(/-/g, '+').replace(/_/g, '/');
		return Uint8Array.from(atob(plain + '='.repeat((4 - plain.length % 4) % 4)), char => char.charCodeAt(0));
	};

	// https, or http to this same machine (for trying it out): the same rule the PC applies.
	function cleanUrl(text) {
		try {
			const url = new URL(text);
			const loopback = ['localhost', '127.0.0.1', '[::1]'].includes(url.hostname);
			return url.protocol === 'https:' || (url.protocol === 'http:' && loopback) ? url.origin : null;
		} catch {
			return null;
		}
	}

	// --- the signing key (kept as a key the page can use but not read back, where the browser allows it) -------------

	function idb() {
		return new Promise((resolve, reject) => {
			const open = indexedDB.open('alexander-relay', 1);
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

	const hmacKey = secret => crypto.subtle.importKey('raw', secret, { name: 'HMAC', hash: 'SHA-256' }, false, ['sign']);

	async function load() {
		targets = [];
		current = null;
		signKey = null;
		cache = {};
		let saved = null;

		try {
			saved = JSON.parse(localStorage.getItem(STORE) || 'null');
		} catch {
			saved = null;
		}

		if (!saved || saved.v !== 1 || !Array.isArray(saved.targets) || !crypto.subtle) {
			me.paired = false;
			return;
		}

		try {
			signKey = saved.weak ? await hmacKey(unb64u(saved.weak)) : await idbRun('readonly', store => store.get('sign'));
		} catch {
			signKey = null;
		}

		targets = saved.targets.map(item => ({
			name: item.name, url: item.url, key: item.key, host: new URL(item.url).host,
			level: 'unknown', meters: [], period: null, resetAt: 0, overUntil: 0, downUntil: 0, fails: 0, rejected: false,
			agent: null, agentAge: null, handoff: null, maxWaitS: 25, idlePollS: 120, error: '', lastOk: 0, statusAt: 0, preferred: false
		}));

		me.paired = !!signKey && targets.length > 0;
	}

	// --- pairing ----------------------------------------------------------------------------------------------

	function parseCode(text) {
		const found = /alxp1\.([A-Za-z0-9_-]+)/.exec(text || '');

		if (!found) {
			throw new Error("That isn't a pairing code. It starts with alxp1.");
		}

		let bundle;

		try {
			bundle = JSON.parse(dec.decode(unb64u(found[1])));
		} catch {
			throw new Error('That pairing code is damaged. Copy it again, all of it.');
		}

		if (!bundle || bundle.v !== 1 || !Array.isArray(bundle.targets) || bundle.targets.length < 1 || bundle.targets.length > 6 || !/^[A-Za-z0-9_-]{43}$/.test(bundle.sign || '')) {
			throw new Error('That pairing code is from a newer version, or damaged.');
		}

		const list = [];

		for (const item of bundle.targets) {
			const url = cleanUrl(item && item.url);

			if (!url || !/^[A-Za-z0-9._-]{1,40}$/.test(item.name || '') || !/^alxr_[A-Za-z0-9_-]{10,120}$/.test(item.key || '') || list.some(other => other.url === url)) {
				throw new Error('That pairing code has an address or key this app won\'t accept.');
			}

			list.push({ name: item.name, url, key: item.key });
		}

		return { targets: list, sign: bundle.sign };
	}

	async function pair(text) {
		if (!crypto.subtle) {
			throw new Error("This page isn't on a secure (https) address, so the phone can't sign commands. Open the relay's https address.");
		}

		const { targets: list, sign } = parseCode(text);
		const key = await hmacKey(unb64u(sign));
		let weak = null;

		try {
			await idbRun('readwrite', store => store.put(key, 'sign'));
		} catch {
			weak = sign; // a browser that can't keep the key unreadable: the secret goes in local storage instead
		}

		localStorage.setItem(STORE, JSON.stringify({ v: 1, targets: list, weak }));
		await load();
		started = null;
		me.active = true;
		startLoop();
		emit();
	}

	async function forget() {
		localStorage.removeItem(STORE);

		try {
			await idbRun('readwrite', store => store.delete('sign'));
		} catch { /* nothing kept */ }

		await load();
		started = null;
		pinned = null;
		clearInterval(loop);
		emit();
	}

	// Called once before the first screen: pairing from a link (#pair=alxp1...), or recognises a page that a relay serves.
	async function init() {
		if (location.hash.startsWith('#pair=')) {
			const code = decodeURIComponent(location.hash.slice(6));
			history.replaceState(null, '', location.pathname + location.search); // the code holds keys: not left in the address bar

			try {
				await pair(code);
			} catch (error) {
				me.pairError = error.message;
			}
		} else {
			await load();
		}

		if (me.paired) {
			me.active = true;
			startLoop();
			return;
		}

		try {
			const response = await fetch('relay.json', { cache: 'no-store' });
			const json = response.ok ? await response.json() : null;
			me.active = !!(json && json.relay === true);
			me.servedBy = me.active ? json.name || null : null;
		} catch {
			me.active = false;
		}
	}

	// --- one call to one relay ----------------------------------------------------------------------------

	async function request(target, method, path, { body, timeout = 15000 } = {}) {
		const control = new AbortController();
		const timer = setTimeout(() => control.abort(), timeout);
		const init = { method, headers: { Authorization: 'Bearer ' + target.key, Accept: 'application/json' }, cache: 'no-store', credentials: 'omit', redirect: 'error', signal: control.signal };

		if (body !== undefined) {
			init.headers['Content-Type'] = 'application/json';
			init.body = JSON.stringify(body);
		}

		try {
			const response = await fetch(target.url + path, init);
			const out = { status: response.status, level: response.headers.get('X-Alexander-Limit'), reset: response.headers.get('X-Alexander-Reset'), json: null };

			if (response.status !== 204) {
				try {
					out.json = await response.json();
				} catch {
					out.json = undefined; // not the relay's JSON: some host's own page
				}
			}

			return out;
		} catch {
			return { net: true, error: control.signal.aborted ? 'no answer in time' : "can't connect" };
		} finally {
			clearTimeout(timer);
		}
	}

	// ok | down | over | rejected. 4xx answers that are the relay's own JSON ("no such command", "too many") are ok: the relay is fine.
	function classify(res) {
		if (res.net) {
			return 'down';
		}

		if (res.status === 429 && (res.level === 'over' || (res.json && res.json.limit === 'over'))) {
			return 'over';
		}

		if (res.status === 401 && res.json && res.json.error) {
			return 'rejected';
		}

		if (res.json === undefined || res.status >= 500) {
			return 'down';
		}

		return 'ok';
	}

	function note(target, kind, res) {
		if (kind === 'ok') {
			target.fails = 0;
			target.downUntil = 0;
			target.error = '';
			target.lastOk = now();

			if (res.level === 'ok' || res.level === 'near' || res.level === 'over') {
				target.level = res.level;
			}

			if (res.level === 'over' && res.reset) {
				target.overUntil = Date.parse(res.reset) || now() + 600000;
			}
		} else if (kind === 'down') {
			target.fails++;
			target.downUntil = now() + Math.min(300000, 15000 * 2 ** Math.min(target.fails - 1, 5));
			target.error = res.net ? res.error : `the host answered ${res.status}`;
		} else if (kind === 'over') {
			target.level = 'over';
			target.overUntil = (res.reset && Date.parse(res.reset)) || now() + 600000;
			target.error = 'at its free-tier limit';
		} else if (kind === 'rejected') {
			target.rejected = true;
			target.error = "this phone's key was turned off at the PC: pair again";
		}

		emit();
	}

	const usable = target => !target.rejected && now() >= target.downUntil && !(target.level === 'over' && now() < target.overUntil);

	// The best relay for the next call: the one the PC is working through, then healthy over near, then where we were.
	function pick(skip) {
		const list = targets.filter(target => usable(target) && !skip.has(target));

		if (pinned && list.includes(pinned)) {
			return pinned;
		}

		const score = target => (target.agent === true ? 100 : target.agent === false ? -50 : 0)
			+ (target.level === 'ok' ? 20 : target.level === 'near' ? -10 : 0)
			+ (target.preferred ? 30 : 0)
			+ (target === current ? 5 : 0)
			- targets.indexOf(target) * 0.01;

		return list.sort((a, b) => score(b) - score(a))[0] || null;
	}

	function switchTo(target) {
		if (current === target) {
			return;
		}

		const before = current;
		current = target;
		cache = {};
		inflight = {};

		if (before) {
			const why = before.rejected ? 'its key was turned off' : before.level === 'over' ? 'it reached its limit' : before.level === 'near' ? 'it is near its limit' : now() < before.downUntil ? "it can't be reached" : before.agent === false ? 'the PC went elsewhere' : 'it is the better one';
			say(`Switched from ${before.name} to ${target.name}: ${why}.`);
		}

		emit();
	}

	function say(text) {
		notice = text;
		clearTimeout(noticeTimer);
		noticeTimer = setTimeout(() => { notice = ''; emit(); }, 10000);
		emit();
	}

	// Tries the relays in turn until one gives an answer that is the relay's own. Returns it with the relay it came from.
	async function send(method, path, options) {
		await ready();
		const tried = new Set();

		for (let i = 0; i < targets.length; i++) {
			const target = pick(tried);

			if (!target) {
				break;
			}

			tried.add(target);
			const res = await request(target, method, path, options);
			const kind = classify(res);
			note(target, kind, res);

			if (kind === 'ok') {
				switchTo(target);

				if (target.level === 'near') {
					probeAll(); // look around: maybe another relay is the better one now
				}

				return { ...res, target };
			}
		}

		throw new RelayError(0, null, targets.some(target => !target.rejected) ? "Can't reach a relay right now. Check this phone's connection; each relay is tried again in a moment." : "This phone's keys were turned off at the PC. Pair it again.");
	}

	// --- where things stand --------------------------------------------------------------------------------

	async function probe(target) {
		const res = await request(target, 'GET', '/v1/status', { timeout: 9000 });
		const kind = classify(res);
		note(target, kind, res);

		if (kind === 'ok' && res.status === 200 && res.json) {
			const json = res.json;
			target.agent = !!(json.agent && json.agent.online);
			target.agentAge = json.agent && json.agent.ageS != null ? json.agent.ageS : null;
			target.handoff = json.handoff || null;
			target.maxWaitS = typeof json.maxWaitS === 'number' ? json.maxWaitS : 25;
			target.idlePollS = typeof json.idlePollS === 'number' ? json.idlePollS : 120;
			target.statusAt = now();

			if (json.limit) {
				target.level = json.limit.level || target.level;
				target.meters = json.limit.meters || [];
				target.period = json.limit.period || null;
				target.resetAt = Date.parse(json.limit.resetAt) || 0;

				if (target.level === 'over') {
					target.overUntil = target.resetAt || now() + 600000;
				}
			}

			emit();
		}
	}

	async function probeAll() {
		await Promise.all(targets.filter(target => !target.rejected && (usable(target) || now() - target.statusAt > 60000)).map(probe));

		// "the PC went to ...": the target a relay points to is the one to try first.
		for (const target of targets) {
			target.preferred = false;
		}

		for (const target of targets) {
			for (const url of (target.handoff && target.handoff.to) || []) {
				const next = targets.find(other => other.url === url);

				if (next && next !== target && next.agent !== false) {
					next.preferred = true;
				}
			}
		}

		const best = pick(new Set());

		if (best && best !== current && (!current || !usable(current) || current.agent === false || best.agent === true)) {
			switchTo(best);
		}

		emit();
	}

	function ready() {
		if (!started) {
			started = probeAll().catch(() => {});
		}

		return started;
	}

	let watching = false;

	function startLoop() {
		clearInterval(loop);
		loop = setInterval(() => {
			if (document.hidden || !me.paired) {
				return;
			}

			// The one we use every 20 s; the others only when the PC isn't on this one or it is in trouble.
			const trouble = !current || !usable(current) || current.agent !== true || current.level !== 'ok';
			(trouble ? probeAll() : probe(current)).catch(() => {});
		}, PROBE_MS);

		if (!watching) {
			watching = true;
			document.addEventListener('visibilitychange', () => { if (!document.hidden && me.paired) { probeAll().catch(() => {}); } });
		}
	}

	// --- reads: state channels --------------------------------------------------------------------------------

	async function readChannel(name) {
		const held = cache[name];

		if (held && now() - held.fetched < CACHE_MS) {
			return held.data;
		}

		if (inflight[name]) {
			return inflight[name];
		}

		inflight[name] = (async () => {
			try {
				// With the version we have, the relay answers "nothing new" without sending the data again - but a full read now
				// and then, in case the relay was restarted and its versions started over.
				const since = held && now() - held.full < FULL_MS ? `?since=${held.version}` : '';
				const res = await send('GET', `/v1/state/${name}${since}`);

				if (res.status === 204 && held) {
					held.fetched = now();
					return held.data;
				}

				if (res.status !== 200 || !res.json || res.json.data === undefined) {
					throw new RelayError(res.status, res.json, res.status === 404 ? "The PC hasn't sent this to the relay yet. Is Alexander running, with the relay turned on?" : undefined);
				}

				cache[name] = { version: res.json.version, at: res.json.at, data: res.json.data, fetched: now(), full: now() };
				return res.json.data;
			} catch (error) {
				if (held && error.status === 0) {
					return held.data; // offline: the last thing the PC sent (the banner says how old it is)
				}

				throw error;
			} finally {
				delete inflight[name];
			}
		})();

		return inflight[name];
	}

	// --- commands -----------------------------------------------------------------------------------------

	async function sign(method, path, query, body) {
		const ts = Math.floor(now() / 1000);
		const nonce = b64u(crypto.getRandomValues(new Uint8Array(16)));
		const hash = b64u(await crypto.subtle.digest('SHA-256', enc.encode(body)));
		const sig = b64u(await crypto.subtle.sign('HMAC', signKey, enc.encode(`v1\n${ts}\n${nonce}\n${method}\n${path}\n${query}\n${hash}`)));
		return { method, path, query, body, nonce, ts, sig };
	}

	async function command(method, path, query, bodyObject) {
		if (!signKey) {
			throw new RelayError(403, null, 'This phone has no signing key. Pair it again.');
		}

		await ready();

		// A command to a PC that is nowhere on a relay would just wait to expire: say so now.
		if (!targets.some(target => usable(target) && target.agent === true)) {
			await probeAll();

			if (!targets.some(target => usable(target) && target.agent === true)) {
				throw new RelayError(503, null, targets.some(usable) ? "The PC isn't connected to a relay right now (is it on, awake and online, with the relay turned on?)." : "Can't reach a relay right now.");
			}
		}

		const body = method === 'GET' ? '' : JSON.stringify(bodyObject || {});
		const signed = await sign(method, path, query, body);
		const sent = await send('POST', '/v1/commands', { body: signed });

		if (sent.status !== 200 && sent.status !== 202) {
			throw new RelayError(sent.status, sent.json, sent.status === 429 ? 'Too many commands just now. Wait a moment.' : undefined);
		}

		const target = sent.target;
		const id = sent.json.id;
		let deadline = now() + 75000;
		let misses = 0;

		// While nobody uses the app the PC only looks for commands every so often (so a free host can sleep). Say so, and wait
		// that long, rather than leave a blank screen and then an error for a command that is about to run.
		const age = target.agentAge == null ? null : target.agentAge + (now() - target.statusAt) / 1000;

		if (age !== null && target.idlePollS > 0 && age > target.maxWaitS + 5) {
			const eta = Math.max(0, target.idlePollS - age);

			if (eta > 6) {
				deadline = now() + (eta + 45) * 1000;
				say(`The PC looks for commands about every ${target.idlePollS} s while the app isn't open: up to ${Math.ceil(eta)} s to wait.`);
			}
		}

		// The answer comes back by the same relay (it holds the command). Waiting there can fail without the command failing, so
		// a few short stumbles are ridden out; after that the honest answer is "unknown".
		while (now() < deadline) {
			const wait = target.maxWaitS > 0 ? Math.min(target.maxWaitS, 15) : 0;
			const res = await request(target, 'GET', `/v1/commands/${encodeURIComponent(id)}${wait ? `?wait=${wait}` : ''}`, { timeout: (wait + 10) * 1000 });
			const kind = classify(res);
			note(target, kind, res);

			if (kind !== 'ok') {
				if (kind !== 'down' || ++misses > 3) {
					throw new RelayError(504, null, `Lost touch with ${target.name} while waiting. The command may or may not have run: look at the worker before trying again.`);
				}

				await sleep(1500 * misses);
				continue;
			}

			misses = 0;

			if (res.status === 404) {
				throw new RelayError(504, null, 'The relay no longer knows that command (it may have restarted). Look at the worker before trying again.');
			}

			const json = res.json || {};

			if (json.state === 'done') {
				if (json.status >= 200 && json.status < 300) {
					return json.result;
				}

				throw new RelayError(json.status, json.result);
			}

			if (json.state === 'expired') {
				throw new RelayError(504, null, "The PC didn't pick that up in time. Is it on and connected? Nothing was run.");
			}

			if (!wait) {
				await sleep(1200);
			}
		}

		throw new RelayError(504, null, 'The PC is taking a long time to answer. The command may still run: look at the worker before trying again.');
	}

	// The same shape as app.js's api(): GET of the three lists comes from a state channel, the rest is a signed command.
	async function api(method, fullPath, body) {
		const [path, query = ''] = fullPath.split('?');

		if (/^\/v1\/(auth|admin|me)(\/|$)/.test(path)) {
			throw new RelayError(404, null, 'That is only available over Tailscale, not through a relay.');
		}

		if (method === 'GET' && CHANNELS[path]) {
			return readChannel(CHANNELS[path]);
		}

		return command(method, path, query, body);
	}

	// --- what the views show -------------------------------------------------------------------------------------

	function snapshot() {
		const t = now();

		return {
			notice,
			current: current ? current.name : null,
			pinned: pinned ? pinned.name : null,
			anyAgent: targets.some(target => usable(target) && target.agent === true),
			dataAt: cache.projects ? cache.projects.at : null,
			targets: targets.map(target => ({
				name: target.name, host: target.host, url: target.url,
				active: target === current,
				state: target.rejected ? 'rejected' : t < target.downUntil ? 'down' : target.level === 'over' && t < target.overUntil ? 'over' : target.level === 'near' ? 'near' : target.lastOk ? 'ok' : 'unknown',
				level: target.level, meters: target.meters, period: target.period, resetAt: target.resetAt,
				agent: target.agent, agentAge: target.agentAge, handoff: target.handoff, error: target.error,
				retryAt: Math.max(target.downUntil, target.level === 'over' ? target.overUntil : 0), lastOk: target.lastOk
			}))
		};
	}

	function banner() {
		if (!me.paired) {
			return '';
		}

		const snap = snapshot();

		if (targets.every(target => target.rejected)) {
			return ''; // the pairing screen says it
		}

		if (!targets.some(usable)) {
			return "Can't reach a relay right now. Trying again in a moment.";
		}

		if (started && !snap.anyAgent && targets.some(target => target.agent === false)) {
			return `The PC isn't connected to a relay right now (is it on and awake?).${snap.dataAt ? ' You are seeing what it last sent.' : ''}`;
		}

		return notice;
	}

	return {
		get active() { return me.active; },
		get paired() { return me.paired; },
		get servedBy() { return me.servedBy || null; },
		get allRejected() { return targets.length > 0 && targets.every(target => target.rejected); },
		get pairError() { return me.pairError || ''; },
		Error: RelayError,
		init, pair, forget, api, snapshot, banner,
		probeAll: () => probeAll().catch(() => {}),
		pin(name) { pinned = targets.find(target => target.name === name) || null; if (pinned) { switchTo(pinned); } emit(); },
		unpin() { pinned = null; emit(); },
		onChange(listener) { listeners.push(listener); }
	};
})();
