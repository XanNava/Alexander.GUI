'use strict';

// The page a friend opens (friend.html): what the owner of this Alexander shared with them - and, only when the owner switched it on for
// them, a way to answer the questions of those workers and let them carry on.
//
// What this page is, and isn't:
//   - It holds ONE token (the link the owner gave: /friend#alxg1.<code>). The token can read one channel on the relay (the one the PC fills for
//     this friend), say who they are (their name) and send the PC two kinds of signed request: "answers" and "carry on". The relay and the PC
//     refuse everything else, whatever this page asks for. Nothing in this file is what keeps the owner's PC safe: it only asks nicely.
//   - The code in the link never reaches a server (it is in the fragment) and is taken out of the address bar at once. The token is kept in
//     this browser's local storage; the signing secret as a key the page can use but not read back (IndexedDB), where the browser allows it.
//   - Everything that comes from the PC (worker names, output, questions) and everything that comes from a person (names) is shown with
//     textContent, never as markup. Nothing here is inline (the CSP allows no inline script or style).
//   - The name you type is only a label for the owner's list. It lets nobody in and keeps nobody out: the token does that.

const view = document.getElementById('view');
const titleEl = document.getElementById('title');
const menuBtn = document.getElementById('menubtn');
const menuEl = document.getElementById('menu');
const banner = document.getElementById('banner');
const toastEl = document.getElementById('toast');

const STORE = 'alx.friend.v1';
const enc = new TextEncoder();
const dec = new TextDecoder();

const F = {
	id: '', key: '', targets: [], signKey: null, canSign: false,
	current: null, version: 0, at: null, data: null, name: null,
	revoked: false, gen: 0, kick: null, wake: null, lastChange: 0, lastProbe: 0, probing: false,
	notice: '', noticeTimer: 0, toastTimer: 0, pending: false, busy: new Set(), linkError: ''
};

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

function parseLink(text) {
	const found = /alxg1\.([A-Za-z0-9_-]+)/.exec(text || '');

	if (!found) {
		throw new Error("That isn't the link the owner gave you. It ends in #alxg1.…");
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
	Object.assign(F, { id: '', key: '', targets: [], signKey: null, current: null, version: 0, at: null, data: null, name: null, revoked: false });
	drafts.clear();
	opened.clear();
	render();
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

	if (kind === 'rejected') {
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

// --- who I am ------------------------------------------------------------------------------------------------

async function me() {
	const target = pick();

	if (!target) {
		return;
	}

	const res = await request(target, 'GET', '/v1/guest/me');

	if (res.status === 200 && res.json && typeof res.json.name === 'string') {
		F.name = res.json.name;
		render();
	}
}

async function saveName(name) {
	const target = pick();

	if (!target) {
		throw new Error("Can't reach the relay right now.");
	}

	const res = await request(target, 'PUT', '/v1/guest/me', { body: { name } });

	if (res.status === 200 && res.json && typeof res.json.name === 'string') {
		F.name = res.json.name;
		render();
		return res.json.name;
	}

	if (res.status === 429) {
		throw new Error('You changed your name a lot just now. Try again in a while.');
	}

	throw new Error((res.json && res.json.error) || "The name couldn't be saved.");
}

// --- answering (only when the owner allowed it) ------------------------------------------------------------

async function sign(method, path, body) {
	const ts = Math.floor(now() / 1000);
	const nonce = b64u(crypto.getRandomValues(new Uint8Array(16)));
	const hash = b64u(await crypto.subtle.digest('SHA-256', enc.encode(body)));
	const sig = b64u(await crypto.subtle.sign('HMAC', F.signKey, enc.encode(`v1\n${ts}\n${nonce}\n${method}\n${path}\n\n${hash}`)));
	return { method, path, query: '', body, nonce, ts, sig };
}

// A signed request for the PC, carried by the relay: only /v1/guest/... (the relay refuses anything else for this token).
async function command(path, bodyObject) {
	if (!F.signKey) {
		throw new Error(F.canSign ? "This page has lost its signing key. Open the owner's link again." : "This page isn't on a secure (https) address, so it can't answer.");
	}

	await probeAll(true);
	const target = F.targets.find(item => item.agent === true && !item.rejected && now() >= item.downUntil);

	if (!target) {
		throw new Error("The owner's PC isn't connected right now. Nothing was sent.");
	}

	const body = JSON.stringify(bodyObject);
	const sent = await request(target, 'POST', '/v1/commands', { body: await sign('POST', path, body) });
	const kind = classify(sent);
	note(target, kind, sent);

	if (sent.status !== 200 && sent.status !== 202) {
		throw new Error(sent.status === 429 ? 'Too many just now. Wait a moment.' : (sent.json && sent.json.error) || "It couldn't be sent.");
	}

	const id = sent.json.id;
	let deadline = now() + 75000;
	let misses = 0;

	// While nobody is looking the PC only checks for requests every so often: say so, and wait that long.
	const age = target.agentAge == null ? null : target.agentAge + (now() - target.statusAt) / 1000;

	if (age !== null && target.idlePollS > 0 && age > target.maxWaitS + 5) {
		const eta = Math.max(0, target.idlePollS - age);

		if (eta > 6) {
			deadline = now() + (eta + 45) * 1000;
			notify(`The owner's PC looks for requests about every ${target.idlePollS} s while nobody is here: up to ${Math.ceil(eta)} s.`);
		}
	}

	while (now() < deadline) {
		const wait = target.maxWaitS > 0 ? Math.min(target.maxWaitS, 15) : 0;
		const res = await request(target, 'GET', `/v1/commands/${encodeURIComponent(id)}${wait ? `?wait=${wait}` : ''}`, { timeout: (wait + 10) * 1000 });
		const outcome = classify(res);
		note(target, outcome, res);

		if (outcome !== 'ok') {
			if (outcome !== 'down' || ++misses > 3) {
				throw new Error('Lost touch while waiting for the answer. It may or may not have gone through: look again before sending it twice.');
			}

			await sleep(1500 * misses);
			continue;
		}

		misses = 0;

		if (res.status === 404) {
			throw new Error('The relay no longer knows that request. Look again before sending it twice.');
		}

		const json = res.json || {};

		if (json.state === 'done') {
			if (json.status >= 200 && json.status < 300) {
				return json.result || {};
			}

			throw new Error((json.result && json.result.error) || `The owner's PC said no (${json.status}).`);
		}

		if (json.state === 'expired') {
			throw new Error("The owner's PC didn't pick that up in time. Nothing was sent.");
		}

		if (!wait) {
			await sleep(1200);
		}
	}

	throw new Error("The owner's PC is taking a long time. It may still go through: look again before sending it twice.");
}

async function send(w, carryOn) {
	const key = `${w.id}`;

	if (F.busy.has(key)) {
		return;
	}

	const answers = w.questions.filter(q => !q.answer && (drafts.get(`${w.id}:${q.c}:${q.i}`) || '').trim()).map(q => ({ i: q.i, answer: drafts.get(`${w.id}:${q.c}:${q.i}`).trim() }));
	const reply = (drafts.get(`${w.id}:reply`) || '').trim();

	if (!answers.length && !reply && !carryOn) {
		toast('Type an answer first.', true);
		return;
	}

	if (carryOn && await confirmSheet({
		title: `Carry on: ${w.name}?`,
		lines: ["This runs the worker's next AI step on the owner's PC, with what you wrote, and uses the owner's AI budget or Claude plan.", 'Only do it if the owner expects it. You can send this a few times an hour, not more.'],
		ok: 'Carry on'
	}) === null) {
		return;
	}

	F.busy.add(key);
	render();

	try {
		if (answers.length || reply) {
			await command('/v1/guest/answers', { worker: w.id, command: w.step, answers, reply });
		}

		if (carryOn) {
			await command('/v1/guest/continue', { worker: w.id, command: w.step });
		}

		for (const draft of [...drafts.keys()].filter(name => name.startsWith(`${w.id}:`))) {
			drafts.delete(draft);
		}

		toast(carryOn ? 'Sent. The worker is carrying on.' : 'Sent.');
		F.lastChange = now();
	} catch (error) {
		toast(error.message, true);
	} finally {
		F.busy.delete(key);
		render();
		F.lastChange = now();
		setTimeout(wakeUp, 2500);
	}
}

// --- dialogs ---------------------------------------------------------------------------------------------------

function sheet(build) {
	return new Promise(resolve => {
		const dialog = h('dialog');
		let done = false;

		const close = value => {
			if (!done) {
				done = true;
				dialog.close();
				dialog.remove();
				resolve(value);
			}
		};

		dialog.addEventListener('cancel', event => { event.preventDefault(); close(null); });
		dialog.append(...build(close).flat().filter(Boolean));
		document.body.append(dialog);
		dialog.showModal();
	});
}

// null: cancelled; '' otherwise.
function confirmSheet({ title, lines = [], ok = 'Go' }) {
	return sheet(close => [
		h('h3', { text: title }),
		lines.map(line => h('p', { class: 'note', text: line })),
		h('div', { class: 'actions' }, h('button', { class: 'btn', type: 'button', onclick: () => close(null) }, 'Cancel'), h('button', { class: 'btn primary', type: 'button', onclick: () => close('') }, ok))
	]);
}

// --- the menu at the top ---------------------------------------------------------------------------------------

function closeMenu() {
	menuEl.hidden = true;
	menuBtn.setAttribute('aria-expanded', 'false');
}

function openMenu() {
	const input = h('input', { type: 'text', maxlength: 24, autocomplete: 'nickname', autocapitalize: 'words', spellcheck: 'false', placeholder: 'Your name', 'aria-label': 'Your name', value: F.name || '' });

	const save = async () => {
		try {
			const name = await saveName(input.value);
			toast(name ? `Hello, ${name}.` : 'Name cleared.');
			closeMenu();
		} catch (error) {
			toast(error.message, true);
		}
	};

	input.addEventListener('keydown', event => { if (event.key === 'Enter') { event.preventDefault(); save(); } });

	const through = F.current ? `Reading from ${F.current.name} (${F.current.host}).` : '';

	menuEl.replaceChildren(
		h('div', { class: 'field' },
			h('label', { for: 'friend-name', text: 'Your name' }),
			h('div', { class: 'inline' }, input, h('button', { class: 'btn primary', type: 'button', onclick: save }, 'Save')),
			h('p', { class: 'note', text: "Only so the owner knows who you are. It isn't a password: your link is what lets you in." })),
		h('hr'),
		h('button', { class: 'item', type: 'button', onclick: () => { closeMenu(); wakeUp(); probeAll(true).catch(() => {}); toast('Looking…'); } }, 'Refresh now'),
		h('button', { class: 'item danger', type: 'button', onclick: async () => {
			closeMenu();

			if (await confirmSheet({ title: 'Forget this link?', lines: ['This browser stops showing what was shared with you. To come back, open the owner\'s link again.'], ok: 'Forget' }) !== null) {
				await forget();
			}
		} }, 'Forget this link here'),
		through ? h('p', { class: 'note', text: through }) : null);

	input.id = 'friend-name';
	menuEl.hidden = false;
	menuBtn.setAttribute('aria-expanded', 'true');
	input.focus();
}

menuBtn.addEventListener('click', event => {
	event.stopPropagation();

	if (menuEl.hidden) {
		openMenu();
	} else {
		closeMenu();
	}
});

document.addEventListener('click', event => { if (!menuEl.hidden && !menuEl.contains(event.target) && event.target !== menuBtn) { closeMenu(); } });
document.addEventListener('keydown', event => { if (event.key === 'Escape' && !menuEl.hidden) { closeMenu(); menuBtn.focus(); } });

// --- drawing ------------------------------------------------------------------------------------------------

function show(data) {
	F.data = data;
	render();
	paintBanner();
}

function typing() {
	const active = document.activeElement;
	return !!active && view.contains(active) && (active.tagName === 'TEXTAREA' || active.tagName === 'INPUT');
}

function render() {
	// Not while somebody is typing: the page is redrawn when they leave the box (what they typed is kept either way).
	if (typing()) {
		F.pending = true;
		return;
	}

	F.pending = false;
	menuBtn.hidden = !F.id || F.revoked;

	const linkProblem = F.linkError ? h('div', { class: 'card' }, h('h3', { text: "That link didn't work" }), h('p', { class: 'note error', role: 'alert', text: F.linkError })) : null;

	if (!F.id) {
		titleEl.textContent = 'Shared with you';
		view.replaceChildren(...[
			linkProblem,
			h('div', { class: 'card' },
				h('h3', { text: 'Open your link' }),
				h('p', { class: 'note', text: "This page shows what someone shared with you from their Alexander. Open the link they sent you (it ends in #alxg1.…) and it will show here." }),
				h('p', { class: 'note', text: 'If you opened that link and see this, the link may be damaged or cut short: ask for it again.' }))].filter(Boolean));
		return;
	}

	if (F.revoked) {
		titleEl.textContent = 'Shared with you';
		view.replaceChildren(
			h('div', { class: 'card' },
				h('h3', { text: 'This link was turned off' }),
				h('p', { class: 'note', text: 'The owner took it away, or it ran out. Ask them for a new one if you still need it.' }),
				h('div', { class: 'actions' }, h('button', { class: 'btn', type: 'button', onclick: forget }, 'Forget it here'))));
		return;
	}

	titleEl.textContent = F.name ? `Shared with ${F.name}` : 'Shared with you';
	const kids = [linkProblem];

	if (F.name === '') {
		kids.push(nameCard());
	}

	if (!F.data) {
		kids.push(h('p', { class: 'empty', text: 'Looking for what was shared with you…' }));
	} else if (!F.data.workers.length) {
		kids.push(h('p', { class: 'empty', text: 'Nothing is shared with you yet. When the owner shares a worker it shows up here by itself.' }));
	} else {
		kids.push(h('div', { class: 'sub fresh', text: F.at ? `Updated ${ago(F.at)}` : '' }), ...F.data.workers.map(worker => workerCard(worker, F.data)));
	}

	view.replaceChildren(...kids.filter(Boolean));
}

document.addEventListener('focusout', () => { setTimeout(() => { if (F.pending && !typing()) { render(); } }, 120); });
setInterval(() => { if (F.data && !document.hidden) { const fresh = view.querySelector('.fresh'); if (fresh && F.at) { fresh.textContent = `Updated ${ago(F.at)}`; } } }, 30000);

function nameCard() {
	const input = h('input', { type: 'text', maxlength: 24, autocomplete: 'nickname', autocapitalize: 'words', spellcheck: 'false', placeholder: 'Your name', 'aria-label': 'Your name' });

	const go = async () => {
		try {
			if (!input.value.trim()) {
				return;
			}

			const name = await saveName(input.value);
			toast(`Hello, ${name}.`);
		} catch (error) {
			toast(error.message, true);
		}
	};

	input.addEventListener('keydown', event => { if (event.key === 'Enter') { event.preventDefault(); go(); } });

	return h('div', { class: 'card' },
		h('h3', { text: 'Welcome' }),
		h('p', { class: 'note', text: 'Tell the owner who you are. It is only a label for their list; you can change it later in the menu (top right).' }),
		input,
		h('div', { class: 'actions' },
			h('button', { class: 'btn primary', type: 'button', onclick: go }, 'Save my name'),
			h('button', { class: 'btn', type: 'button', onclick: () => { F.name = null; render(); } }, 'Not now')));
}

function workerCard(w, data) {
	const sub = [STATE[w.state] || w.state];

	if (w.state !== 'running' && w.lastRun) {
		sub.push(`last run ${ago(w.lastRun)}`);
	}

	if (w.errors) {
		sub.push(`${w.errors} error${w.errors === 1 ? '' : 's'}`);
	}

	const card = h('div', { class: 'card' },
		h('div', { class: 'row plain' },
			h('span', { class: `dot ${w.state}` }),
			h('span', { class: 'grow' }, h('div', { class: 'name', text: w.name }), h('div', { class: 'sub', text: sub.join(' · ') }))));

	if (w.tldr && w.tldr.line) {
		card.append(h('div', { class: 'tldr' },
			h('div', { class: 'kind', text: 'TL;DR' }),
			h('div', { class: 'name', text: w.tldr.line }),
			w.tldr.points && w.tldr.points.length ? h('ul', null, w.tldr.points.map(point => h('li', { text: point }))) : null));
	}

	if (w.output) {
		const key = `${w.id}:out`;
		const detail = h('details', { open: opened.has(key) }, h('summary', { text: `Last output${w.ran ? ` · ${ago(w.ran)}` : ''}${w.exit != null && w.exit !== 0 ? ` · exit ${w.exit}` : ''}` }), h('pre', { text: w.output }));
		detail.addEventListener('toggle', () => { if (detail.open) { opened.add(key); } else { opened.delete(key); } });
		card.append(detail);
	}

	if (w.questions && w.questions.length) {
		card.append(h('div', { class: 'qs' }, w.questions.map(q => h('div', { class: 'q' },
			h('div', { class: 'qtext', text: q.text }),
			q.answer ? h('div', { class: 'ans', text: q.answer }) : h('div', { class: 'sub', text: 'Waiting for an answer' })))));
	}

	if (data.canPrompt && w.canPrompt && w.step != null) {
		card.append(answerForm(w));
	} else if (data.canPrompt && w.locked) {
		card.append(h('p', { class: 'note', text: 'This one needs its owner to start it.' }));
	}

	return card;
}

function answerForm(w) {
	const busy = F.busy.has(w.id);
	const open = w.questions.filter(q => !q.answer);
	const fields = [];

	const area = (key, label, placeholder) => {
		const box = h('textarea', { 'aria-label': label, placeholder, value: drafts.get(key) || '', disabled: busy, maxlength: 1000 });
		box.addEventListener('input', () => drafts.set(key, box.value));
		return box;
	};

	for (const q of open) {
		fields.push(h('label', { text: q.text }), area(`${w.id}:${q.c}:${q.i}`, q.text, 'Your answer'));
	}

	fields.push(h('label', { text: open.length ? 'Anything else for the AI (optional)' : 'A reply for the AI' }), area(`${w.id}:reply`, 'Reply to the AI', 'Reply'));

	const key = `${w.id}:ask`;
	const detail = h('details', { open: opened.has(key) || open.length > 0 },
		h('summary', { text: open.length ? 'Answer' : 'Reply to the AI' }),
		fields,
		h('div', { class: 'actions' },
			h('button', { class: 'btn', type: 'button', disabled: busy, onclick: () => send(w, false) }, busy ? 'Sending…' : 'Send'),
			h('button', { class: 'btn primary', type: 'button', disabled: busy, onclick: () => send(w, true) }, 'Send & carry on')));

	detail.addEventListener('toggle', () => { if (detail.open) { opened.add(key); } else { opened.delete(key); } });
	return detail;
}

// --- start -----------------------------------------------------------------------------------------------------

async function start() {
	const fragment = location.hash;

	// The link: taken out of the address bar at once (it holds the token), then kept here.
	if (fragment.length > 1) {
		history.replaceState(null, '', location.pathname + location.search);
	}

	F.linkError = '';

	if (/alxg1\./.test(fragment)) {
		try {
			await accept(parseLink(decodeURIComponent(fragment)));
			toast('Link saved on this device.');
		} catch (error) {
			F.linkError = error.message;
		}
	}

	if (await load()) {
		F.revoked = false;
		F.name = null;
		render();
		loop();
	} else {
		render();
	}
}

window.addEventListener('hashchange', () => { if (/alxg1\./.test(location.hash)) { start(); } });

document.addEventListener('visibilitychange', () => {
	if (!document.hidden && F.id && !F.revoked) {
		probeAll(false).catch(() => {});
		wakeUp();
	}
});

start().catch(error => view.replaceChildren(h('p', { class: 'empty error', text: error.message })));
