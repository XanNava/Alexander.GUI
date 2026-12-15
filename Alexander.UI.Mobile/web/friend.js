'use strict';

// The page a friend opens (friend.html): what the owner of this Alexander shared with them - and, only when the owner switched it on for
// them, a way to answer the questions of those workers and let them carry on.
//
// What this page is, and isn't:
//   - It holds ONE token (the link the owner gave: <relay>/f/<id>.<key>.<signing secret>, like a shared document's: whoever opens it is in. Links made
//     before still open: /friend?k=alxg1.<code> and /friend#alxg1.<code>). The token can read one channel on the relay (the one the PC fills for
//     this friend), say who they are (their name) and send the PC two kinds of signed request: "answers" and "carry on". The relay and the PC
//     refuse everything else, whatever this page asks for. Nothing in this file is what keeps the owner's PC safe: it only asks nicely.
//   - A /f/ link stays in the address bar, so reloading it, a bookmark or the history opens the page again even if the browser wiped what it keeps
//     (iPhone Safari does that to a site left alone for a week). The token reaches the relay in the request line, like ?k= does (the relay never
//     logs or caches a path or a query: Logging\RequestLog.cs, Cache-Control no-store); a #fragment link never left the browser. The token is also kept in
//     this browser's local storage; the signing secret as a key the page can use but not read back (IndexedDB), where the browser allows it.
//   - The owner sees the address each link is used from, and can turn one away (relay: GuestRules, "blocked"). The page then says so, plainly.
//   - Everything that comes from the PC (worker names, output, questions) and everything that comes from a person (names) is shown with
//     textContent, never as markup. Nothing here is inline (the CSP allows no inline script or style).
//   - The name you type is only a label for the owner's list. It lets nobody in and keeps nobody out: the token does that.
//   - The look of the page is a THEME: a folder of static files the relay ships (themes/<id>/theme.json + theme.css + theme.js), never anything a
//     friend supplies. The owner picks one for each friend; a friend can pick their own in the menu (the newer pick wins, on the relay). A theme's
//     script registers itself with FriendThemes.register(id, { render(ctx) }) and draws what the page shows; the worker cards themselves
//     (ctx.card) stay this file's. "default" has no files at all: it is this page as it is.
//   - A person with NO link can ask for one (access.js, "Request access"): their browser makes a key pair, the owner approves on the PC, and the
//     link comes back encrypted to that browser's public key. Nothing secret is sent or shown; the words typed are plain text for the owner.
//   - A friend can also write to the owner (menu: "Write to the owner"): a short text, kept on the relay until the PC fetches it. Nothing that
//     is written is ever run, or given to an AI or a worker.
//   - The page is three scripts that share one scope and run in this order (friend.html): friend.js (this file: the page's state, the link, the relay, what the PC put out), friend.menu.actions.js (themes, the name, writing to the owner, answering, the menu), friend.page.cards.js (drawing, asking for access, projects, start).

const view = document.getElementById('view');
const titleEl = document.getElementById('title');
const menuBtn = document.getElementById('menubtn');
const menuEl = document.getElementById('menu');
const banner = document.getElementById('banner');
const toastEl = document.getElementById('toast');
const foot = document.getElementById('foot');

const STORE = 'alx.friend.v1';
const enc = new TextEncoder();
const dec = new TextDecoder();

const F = {
	id: '', key: '', targets: [], signKey: null, canSign: false,
	current: null, version: 0, at: null, data: null, name: null,
	revoked: false, blocked: false, gen: 0, kick: null, wake: null, lastChange: 0, lastProbe: 0, probing: false,
	notice: '', noticeTimer: 0, toastTimer: 0, pending: false, busy: new Set(), linkError: ''
};

// Asking for access (no link saved): is the form open, what this browser already asked, what became of it.
const A = { open: null, supported: false, mine: null, ended: '', error: '', busy: false, gen: 0, wake: null };

const THEME_STORE = 'alx.friend.theme.v1';
const Themes = { id: 'default', impl: new Map(), list: [], loading: '', assets: [] };
const reducedMotion = window.matchMedia ? window.matchMedia('(prefers-reduced-motion: reduce)') : { matches: false };

const drafts = new Map();      // what was typed and not sent yet (kept across redraws)
const opened = new Set();      // which <details> are open (kept across redraws)

// --- small helpers -----------------------------------------------------------------------------------

function h(tag, attrs, ...kids) {
	const el = document.createElement(tag);

	for (const [key, value] of Object.entries(attrs || {})) {
		if (value == null || value === false) {
			continue;
		}

		if (key === 'class') {
			el.className = value;
		} else if (key === 'text') {
			el.textContent = value;
		} else if (key.startsWith('on')) {
			el.addEventListener(key.slice(2), value);
		} else if (key === 'value' || key === 'disabled' || key === 'checked' || key === 'hidden' || key === 'open') {
			el[key] = value;
		} else {
			el.setAttribute(key, value === true ? '' : String(value));
		}
	}

	for (const kid of kids.flat(2)) {
		if (kid != null && kid !== false) {
			el.append(kid);
		}
	}

	return el;
}

const now = () => Date.now();
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));

function ago(iso) {
	if (!iso) {
		return 'never';
	}

	const seconds = Math.round((now() - new Date(iso).getTime()) / 1000);

	if (!Number.isFinite(seconds)) {
		return '';
	}

	if (seconds < 45) {
		return 'just now';
	}

	if (seconds < 3600) {
		return `${Math.round(seconds / 60)} min ago`;
	}

	if (seconds < 86400) {
		return `${Math.round(seconds / 3600)} h ago`;
	}

	return `${Math.round(seconds / 86400)} d ago`;
}

function toast(text, bad) {
	toastEl.textContent = text;
	toastEl.className = 'show' + (bad ? ' bad' : '');
	clearTimeout(F.toastTimer);
	F.toastTimer = setTimeout(() => { toastEl.className = ''; }, bad ? 5000 : 2600);
}

const STATE = {
	running: 'Running', paused: 'Paused - waiting', waiting: 'Waiting for answers', failed: 'Failed',
	ok: 'OK', idle: 'Never run', off: 'Turned off', done: 'Finished', stopped: 'Stopped',
	'needs-reply': 'Waiting for a reply', 'needs-answers': 'Waiting for answers', 'usage-stopped': 'Stopped (usage cap)'
};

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

// --- the signing secret ----------------------------------------------------------------------------------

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

const hmacKey = secret => crypto.subtle.importKey('raw', secret, { name: 'HMAC', hash: 'SHA-256' }, false, ['sign']);

// --- the link ---------------------------------------------------------------------------------------------

function validTargets(list) {
	if (!Array.isArray(list) || list.length < 1 || list.length > 6) {
		return null;
	}

	const out = [];

	for (const item of list) {
		const url = cleanUrl(item && item.url);

		if (!url || !/^[A-Za-z0-9._-]{1,40}$/.test(item.name || '') || out.some(other => other.url === url)) {
			return null;
		}

		out.push({ name: item.name, url });
	}

	return out;
}

function validIdentity(id, key) {
	return /^[a-z0-9]{4,12}$/.test(id || '') && typeof key === 'string' && key.startsWith(`alxr_${id}_`) && /^alxr_[A-Za-z0-9_-]{10,120}$/.test(key);
}

// The token of a /f/ link: <id>.<key secret>.<signing secret> (what the PC puts together from the same parts as the older code). The relay it is opened
// from is the one it is for. Throws our own words, never the token: a link that was cut short says how much of it arrived.
const TOKEN_LENGTH = 96;

function parseToken(token) {
	const parts = String(token || '').split('.');
	const [id, secret, sign] = parts;

	if (parts.length !== 3 || !/^[a-z0-9]{4,12}$/.test(id) || !/^[A-Za-z0-9_-]{10,100}$/.test(secret) || !/^[A-Za-z0-9_-]{43}$/.test(sign)) {
		const length = String(token || '').length;

		throw new Error(length > 0 && length < TOKEN_LENGTH - 8
			? `That link is cut short: ${length} of its ${TOKEN_LENGTH} characters arrived. Open the whole link, or ask the owner to send it again.`
			: 'That link is damaged. Ask the owner to send it again, and open the whole thing.');
	}

	const url = cleanUrl(location.origin);

	if (!url) {
		throw new Error("This address can't be used for a link.");
	}

	return { id, key: `alxr_${id}_${secret}`, sign, targets: [{ name: 'this', url }] };
}

// The code inside what the sealed answer to an access request holds (alxg1.…). People never see or type it any more; the page and the PC still use it
// between them. A bare code that was broken over lines is put back together.
function linkText(text) {
	const raw = String(text || '').trim();

	if (/alxg1\./.test(raw)) {
		return raw;
	}

	const bare = raw.replace(/\s+/g, '');
	return /^[A-Za-z0-9_-]{60,}$/.test(bare) ? 'alxg1.' + bare : raw;
}

function parseLink(text) {
	const found = /alxg1\.([A-Za-z0-9_-]+)/.exec(text || '');

	if (!found) {
		throw new Error("That isn't the link the owner gave you. Open the whole link from their message.");
	}

	let bundle;

	try {
		bundle = JSON.parse(dec.decode(unb64u(found[1])));
	} catch {
		throw new Error('That link is damaged. Ask the owner for it again, and open the whole thing.');
	}

	const targets = bundle && bundle.v === 1 ? validTargets(bundle.targets) : null;

	if (!targets || !validIdentity(bundle.id, bundle.key) || !/^[A-Za-z0-9_-]{43}$/.test(bundle.sign || '')) {
		throw new Error('That link is from a newer version, or damaged.');
	}

	return { id: bundle.id, key: bundle.key, sign: bundle.sign, targets };
}

async function accept(link) {
	let weak = null;
	let before = null;

	try {
		before = JSON.parse(localStorage.getItem(STORE) || 'null');
	} catch {
		before = null;
	}

	F.canSign = !!(window.crypto && crypto.subtle);

	if (F.canSign) {
		const key = await hmacKey(unb64u(link.sign));

		try {
			await idbRun('readwrite', store => store.put(key, 'sign'));
		} catch {
			weak = link.sign; // a browser that can't keep the key unreadable: the secret goes in local storage instead
		}
	}

	localStorage.setItem(STORE, JSON.stringify({ v: 1, id: link.id, key: link.key, targets: link.targets, weak }));
	return !(before && before.id === link.id && before.key === link.key); // false: the same link was already saved here
}

async function resume() {
	if (document.activeElement && document.activeElement !== document.body) {
		document.activeElement.blur(); // render() waits while somebody is typing
	}

	if (await load()) {
		A.gen++;
		A.mine = null;

		if (window.FriendAccess) {
			FriendAccess.finish().catch(() => {}); // a link is here now: a request this browser still had waiting is let go
		}

		F.revoked = false;
		F.blocked = false;
		F.name = null;
		render();
		loop();
	} else {
		render();
		checkAccess().catch(() => {});
	}
}

async function load() {
	let saved = null;

	try {
		saved = JSON.parse(localStorage.getItem(STORE) || 'null');
	} catch {
		saved = null;
	}

	const targets = saved && saved.v === 1 ? validTargets(saved.targets) : null;

	if (!targets || !validIdentity(saved.id, saved.key)) {
		return false;
	}

	F.canSign = !!(window.crypto && crypto.subtle);
	F.signKey = null;

	if (F.canSign) {
		try {
			F.signKey = saved.weak ? await hmacKey(unb64u(saved.weak)) : await idbRun('readonly', store => store.get('sign'));
		} catch {
			F.signKey = null;
		}
	}

	F.id = saved.id;
	F.key = saved.key;

	F.targets = targets.map(item => ({
		name: item.name, url: item.url, host: new URL(item.url).host,
		agent: null, agentAge: null, maxWaitS: 25, idlePollS: 120, statusAt: 0,
		fails: 0, downUntil: 0, rejected: false, over: false, overUntil: 0, error: ''
	}));

	F.current = null;
	F.version = 0;
	return true;
}

async function forget() {
	localStorage.removeItem(STORE);

	try {
		await idbRun('readwrite', store => store.delete('sign'));
	} catch { /* nothing kept */ }

	F.gen++;
	Object.assign(F, { id: '', key: '', targets: [], signKey: null, current: null, version: 0, at: null, data: null, name: null, revoked: false, blocked: false });
	drafts.clear();
	opened.clear();
	render();
	checkAccess().catch(() => {});
}

// --- one call to one relay ----------------------------------------------------------------------------------

async function request(target, method, path, { body, timeout = 15000, kick } = {}) {
	const control = new AbortController();
	const timer = setTimeout(() => control.abort(), timeout);
	const onKick = () => control.abort();

	if (kick) {
		kick.addEventListener('abort', onKick);
	}

	const init = { method, headers: { Authorization: 'Bearer ' + F.key, Accept: 'application/json' }, cache: 'no-store', credentials: 'omit', redirect: 'error', referrerPolicy: 'no-referrer', signal: control.signal };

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
		return kick && kick.aborted ? { kicked: true } : { net: true, error: control.signal.aborted ? 'no answer in time' : "can't connect" };
	} finally {
		clearTimeout(timer);

		if (kick) {
			kick.removeEventListener('abort', onKick);
		}
	}
}

// ok | down | over | rejected - the relay's own JSON answers ("no such command", "too many") count as ok: the relay is fine.
function classify(res) {
	if (res.net) {
		return 'down';
	}

	if (res.status === 429 && (res.level === 'over' || (res.json && res.json.limit === 'over'))) {
		return 'over';
	}

	if (res.status === 403 && res.json && res.json.error === 'blocked') {
		return 'blocked';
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
		target.over = false;
		target.error = '';
	} else if (kind === 'down') {
		target.fails++;
		target.downUntil = now() + Math.min(300000, 10000 * 2 ** Math.min(target.fails - 1, 5));
		target.error = res.net ? res.error : `the host answered ${res.status}`;
	} else if (kind === 'over') {
		target.over = true;
		target.overUntil = (res.reset && Date.parse(res.reset)) || now() + 600000;
		target.error = 'at its free-tier limit';
	} else if (kind === 'rejected') {
		target.rejected = true;
		target.error = 'this link was turned off';
	} else if (kind === 'blocked') {
		target.rejected = true;
		target.blocked = true;
		target.error = 'this device was turned off';
	}
}

// The relay to use next: the one the PC is connected to, else the one we were on, then the others in the order of the link.
function pick() {
	const t = now();
	const list = F.targets.filter(target => !target.rejected && t >= target.downUntil && !(target.over && t < target.overUntil));
	const score = target => (target.agent === true ? 100 : target.agent === false ? -50 : 0) + (target === F.current ? 5 : 0) - F.targets.indexOf(target) * 0.01;
	return list.sort((a, b) => score(b) - score(a))[0] || null;
}

async function probe(target) {
	const res = await request(target, 'GET', '/v1/status', { timeout: 9000 });
	const kind = classify(res);
	note(target, kind, res);

	if (kind === 'ok' && res.status === 200 && res.json) {
		const json = res.json;
		target.agent = !!(json.agent && json.agent.online);
		target.agentAge = json.agent && json.agent.ageS != null ? json.agent.ageS : null;
		target.maxWaitS = typeof json.maxWaitS === 'number' ? json.maxWaitS : 25;
		target.idlePollS = typeof json.idlePollS === 'number' ? json.idlePollS : 120;
		target.statusAt = now();
	}
}

async function probeAll(force) {
	if (F.probing || (!force && now() - F.lastProbe < 20000)) {
		return;
	}

	F.probing = true;

	try {
		await Promise.all(F.targets.filter(target => !target.rejected && now() >= target.downUntil).map(probe));
		F.lastProbe = now();
	} finally {
		F.probing = false;
	}

	paintBanner();
}

// --- what the PC put out for this friend -----------------------------------------------------------------------

function wakeUp() {
	if (F.kick) {
		F.kick.abort();
	}

	if (F.wake) {
		F.wake();
	}
}

function pause(ms) {
	return new Promise(resolve => {
		const done = () => { clearTimeout(timer); F.wake = null; resolve(); };
		const timer = setTimeout(done, ms);
		F.wake = done;
	});
}

function visible() {
	return new Promise(resolve => {
		const check = () => { if (!document.hidden) { document.removeEventListener('visibilitychange', check); resolve(); } };
		document.addEventListener('visibilitychange', check);
	});
}

// The wait before looking again when the relay can't hold the request open: quick while something is going on, slow when it is quiet.
function idleMs() {
	const quiet = now() - F.lastChange;
	return quiet < 60000 ? 8000 : quiet < 600000 ? 20000 : 45000;
}

async function pollOnce() {
	const target = pick();

	if (!target) {
		paintBanner();
		probeAll(true).catch(() => {});
		return 12000;
	}

	if (target !== F.current) {
		const before = F.current;
		F.current = target;
		F.version = 0;

		if (before) {
			notify(`Now reading from ${target.name}.`);
		}
	}

	const wait = F.version && target.maxWaitS > 0 ? Math.min(target.maxWaitS, 20) : 0;
	const query = F.version ? `?since=${F.version}${wait ? `&wait=${wait}` : ''}` : '';
	F.kick = new AbortController();
	const res = await request(target, 'GET', `/v1/state/share-${F.id}${query}`, { timeout: (wait + 10) * 1000, kick: F.kick.signal });

	if (res.kicked) {
		return 0;
	}

	const kind = classify(res);
	note(target, kind, res);

	if (kind === 'rejected' || kind === 'blocked') {
		turnedOff();
		return -1;
	}

	if (kind !== 'ok') {
		paintBanner();
		probeAll(true).catch(() => {});
		return 1500;
	}

	if (res.status === 200 && res.json && res.json.data !== undefined) {
		const data = res.json.data;

		if (data && data.revoked === true) {
			turnedOff();
			return -1;
		}

		if (data && data.v === 1 && Array.isArray(data.workers)) {
			F.version = res.json.version || 0;
			F.at = res.json.at || null;
			F.lastChange = now();
			show(data);
		}

		return wait ? 0 : idleMs();
	}

	if (res.status === 204) {
		return wait ? 0 : idleMs();
	}

	if (res.status === 404) {
		// The PC hasn't put anything out here yet: maybe it is on another relay.
		F.version = 0;
		probeAll(true).catch(() => {});
		paintBanner();
		return 8000;
	}

	if (res.status === 403) {
		notify("This link can't read that. Ask the owner for a new one.");
		return 60000;
	}

	return 10000;
}

async function loop() {
	const gen = ++F.gen;
	F.lastChange = now();

	probeAll(true).catch(() => {});
	me().catch(() => {});

	while (gen === F.gen && F.id) {
		if (document.hidden) {
			await visible();
			F.lastChange = now();
			continue;
		}

		const delay = await pollOnce().catch(() => 10000);

		if (gen !== F.gen || delay < 0) {
			break;
		}

		if (delay > 0) {
			await pause(delay);
		}
	}
}

function turnedOff() {
	F.revoked = true;
	F.blocked = F.targets.some(target => target.blocked);
	F.data = null;
	banner.hidden = true;
	render();
}

function notify(text) {
	F.notice = text;
	clearTimeout(F.noticeTimer);
	F.noticeTimer = setTimeout(() => { F.notice = ''; paintBanner(); }, 10000);
	paintBanner();
}

function paintBanner() {
	let text = '';

	if (!F.id || F.revoked) {
		text = '';
	} else if (!F.targets.some(target => !target.rejected && now() >= target.downUntil)) {
		text = "Can't reach the relay right now. Trying again in a moment.";
	} else if (F.current && F.current.agent === false && !F.targets.some(target => target.agent === true)) {
		text = `The owner's PC isn't connected right now.${F.data ? ' You are seeing what it last put out.' : ''}`;
	} else {
		text = F.notice;
	}

	banner.textContent = text;
	banner.hidden = !text;
}
