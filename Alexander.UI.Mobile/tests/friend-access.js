// Tests of the friend page asking for access. A pretend relay answers the page's fetches (R below keeps what it was told); a pretend owner seals a
// made-up link to the public key the page sent. Made-up identities only. Result: <pre id="out"> ends in "RESULT: n passed, m failed".
const R = { open: false, requests: new Map(), posts: [], deletes: [], last: null, failNext: '', statusNext: 0 };

// --- the pretend relay: installed before friend.js runs ---------------------------------------------------------
const realFetch = window.fetch.bind(window);

window.fetch = async (url, init = {}) => {
	const path = new URL(url, location.href).pathname;
	const method = (init.method || 'GET').toUpperCase();
	const reply = (status, body, headers) => new Response(body === undefined ? null : JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json', ...(headers || {}) } });

	if (!path.startsWith('/v1/access/')) {
		if (path.startsWith('/tests/') || path.startsWith('/web/')) {
			return realFetch(url, init);
		}

		throw new TypeError('no network in this test');
	}

	if (R.failNext === 'network') {
		R.failNext = '';
		throw new TypeError('network down');
	}

	if (R.statusNext) {
		const status = R.statusNext;
		R.statusNext = 0;
		return reply(status, { error: status === 409 ? 'you already asked: wait for the owner' : 'too many requests lately: try again in a while' }, status === 429 ? { 'Retry-After': '600' } : {});
	}

	if (path === '/v1/access/status') {
		return reply(200, { open: R.open });
	}

	if (path === '/v1/access/request' && method === 'POST') {
		const body = JSON.parse(init.body);
		R.posts.push({ body, raw: init.body });

		if (!R.open) {
			return reply(403, { error: 'closed' });
		}

		const id = [...crypto.getRandomValues(new Uint8Array(8))].map(byte => byte.toString(16).padStart(2, '0')).join('');
		R.last = { id, key: body.key, poll: body.poll, state: 'pending' };
		R.requests.set(id, R.last);
		return reply(201, { ok: true, id });
	}

	const id = path.slice('/v1/access/'.length);
	const request = R.requests.get(id);
	const poll = (init.headers || {})['X-Access-Poll'];

	if (method === 'DELETE') {
		R.deletes.push(id);
		R.requests.delete(id);
		return request ? reply(200, { ok: true }) : reply(404, { error: 'unknown' });
	}

	if (!request || request.poll !== poll) {
		return reply(404, { error: 'unknown or run out: ask again' });
	}

	return request.state === 'approved' ? reply(200, { state: 'approved', bundle: request.bundle }) : reply(200, { state: request.state });
};

window.addEventListener('load', async () => {
	const out = document.getElementById('out');
	const lines = [];
	let pass = 0;
	let fail = 0;
	const te = new TextEncoder();

	const check = (name, ok, detail) => {
		if (ok) { pass++; lines.push('  ok   ' + name); } else { fail++; lines.push('  FAIL ' + name + (detail ? '  ' + detail : '')); }
		out.textContent = lines.join('\n') + '\n(running...)';
	};

	const until = async (test, ms = 4000) => {
		for (let waited = 0; waited < ms; waited += 25) {
			if (await test()) { return true; }
			await new Promise(resolve => setTimeout(resolve, 25));
		}

		return false;
	};

	const q = selector => document.querySelector(selector);
	const text = () => document.getElementById('view').textContent;
	const b64u = text => btoa(String.fromCharCode(...new TextEncoder().encode(text))).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
	const link = 'alxg1.' + b64u(JSON.stringify({ v: 1, id: 'abcd1234', key: 'alxr_abcd1234_' + 'k'.repeat(43), sign: 'S'.repeat(43), targets: [{ name: 'test', url: 'http://127.0.0.1:47999' }] }));

	// The pretend owner: the same maths the PC does (ECDH, HKDF-SHA256 with the request id, AES-GCM with the id as extra data).
	async function seal(publicKey, id, plain, info = 'alexander-access-v1') {
		const eph = await crypto.subtle.generateKey({ name: 'ECDH', namedCurve: 'P-256' }, true, ['deriveBits']);
		const them = await crypto.subtle.importKey('raw', FriendAccess.unb64u(publicKey), { name: 'ECDH', namedCurve: 'P-256' }, false, []);
		const shared = await crypto.subtle.deriveBits({ name: 'ECDH', public: them }, eph.privateKey, 256);
		const ikm = await crypto.subtle.importKey('raw', shared, 'HKDF', false, ['deriveKey']);
		const aes = await crypto.subtle.deriveKey({ name: 'HKDF', hash: 'SHA-256', salt: te.encode(id), info: te.encode(info) }, ikm, { name: 'AES-GCM', length: 256 }, false, ['encrypt']);
		const nonce = crypto.getRandomValues(new Uint8Array(12));
		const sealed = await crypto.subtle.encrypt({ name: 'AES-GCM', iv: nonce, additionalData: te.encode(id), tagLength: 128 }, aes, te.encode(plain));
		return { epk: FriendAccess.b64u(await crypto.subtle.exportKey('raw', eph.publicKey)), n: FriendAccess.b64u(nonce), ct: FriendAccess.b64u(sealed) };
	}

	async function fresh(open) {
		await FriendAccess.finish();
		R.requests.clear();
		R.posts.length = 0;
		R.deletes.length = 0;
		R.last = null;
		R.open = open;
		localStorage.clear();
		drafts.clear();
		A.mine = null;
		A.ended = '';
		A.error = '';
		A.busy = false;
		await forget();
		await until(() => A.open === open);
		await new Promise(resolve => setTimeout(resolve, 150)); // forget() looks for access in the background: let that finish before the next step changes the pretend relay
	}

	async function fill(name, note) {
		const box = q('#access-name');
		box.value = name;
		box.dispatchEvent(new Event('input'));
		q('#access-note').value = note || '';
		q('#access-note').dispatchEvent(new Event('input'));
	}

	const click = selector => q(selector).dispatchEvent(new MouseEvent('click', { bubbles: true }));
	const ask = async (name, note) => { await fill(name, note); click('#access-card button.primary'); };

	try {
	// --- the page, no link, form closed ----------------------------------------------------------------------------
	await until(() => typeof start === 'function' && A.open !== null);
	await fresh(false);
	check('form closed: no request form, one plain line, and the page says to open the link (no box to paste into)', !q('#access-card') && /isn't taking requests right now/.test(text()) && /Open your link/.test(text()) && !q('#friend-paste'));
	check('form closed: the card says opening the link is all it takes', /opening it is all it takes/.test(text()));
	check('nothing was sent while the form is closed (only the status was asked)', R.posts.length === 0);

	// --- open -------------------------------------------------------------------------------------------------------
	await fresh(true);
	check('form open: the request form is shown above the link card', !!q('#access-card') && /Already have a link\?/.test([...document.querySelectorAll('#view .card')].pop().textContent) && !q('#friend-paste'));
	check('form open: the link card says to open the link again from their message', /Already have a link\?/.test(text()) && /open it again from their message/.test(text()));

	await ask('   ', 'x');
	check('no name: asked to write one, nothing sent', /Write your name first/.test(text()) && R.posts.length === 0);

	const typed = '<b>Dave</b> & "co"';
	await ask(typed, 'let me in <script>alert(1)</script>');
	check('asking sends the name, the note, the public key, a device id and a poll secret - and nothing else', await until(() => R.posts.length === 1) && Object.keys(R.posts[0].body).sort().join() === 'device,key,name,note,poll');
	const body = R.posts[0].body;
	check('what was typed is sent as plain text, untouched', body.name === typed && body.note === 'let me in <script>alert(1)</script>');
	check('the public key is a 65-byte uncompressed P-256 point (base64url, 87 characters, starts 0x04)', /^[A-Za-z0-9_-]{87}$/.test(body.key) && FriendAccess.unb64u(body.key)[0] === 4 && FriendAccess.unb64u(body.key).length === 65);
	check('the poll secret is 32 random bytes and the device id is hex', /^[A-Za-z0-9_-]{43}$/.test(body.poll) && /^[a-f0-9]{20}$/.test(body.device));
	check('the page shows "waiting", not the typed words', await until(() => !!q('#access-waiting')) && !text().includes('Dave') && !/<b>/.test(text()));

	const digest = new Uint8Array(await crypto.subtle.digest('SHA-256', FriendAccess.unb64u(body.key)));
	const expectedCode = String(((digest[0] << 24 | digest[1] << 16 | digest[2] << 8 | digest[3]) >>> 0) % 1000000).padStart(6, '0');
	check('the safety code is six digits taken from the key', q('#access-code').textContent.replace(' ', '') === expectedCode && /^\d{3} \d{3}$/.test(q('#access-code').textContent), q('#access-code').textContent + ' vs ' + expectedCode);

	const kept = localStorage.getItem('alx.access.v1');
	check('this browser keeps the request id, the poll secret and the PUBLIC key - no private key anywhere in local storage', !!kept && kept.includes(body.poll) && kept.includes(body.key) && !/"d"|PRIVATE|pkcs8/i.test(kept));

	const privateKey = await new Promise((resolve, reject) => {
		const open = indexedDB.open('alexander-friend', 1);
		open.onsuccess = () => { const get = open.result.transaction('k').objectStore('k').get('access'); get.onsuccess = () => resolve(get.result); get.onerror = () => reject(get.error); };
		open.onerror = () => reject(open.error);
	});

	check('the private key is in IndexedDB and cannot be exported', !!privateKey && privateKey.extractable === false && privateKey.type === 'private');
	check('the private key really cannot be read out', await crypto.subtle.exportKey('pkcs8', privateKey).then(() => false, () => true));

	// --- one at a time -----------------------------------------------------------------------------------------------
	check('a page that is waiting does not offer the form again', !q('#access-card'));
	await until(() => FriendAccess.poll().then(result => result.state === 'pending'));
	check('while the owner has not answered, polling says pending (with the poll secret)', (await FriendAccess.poll()).state === 'pending');

	// --- approval --------------------------------------------------------------------------------------------------
	const request = R.last;
	request.bundle = await seal(body.key, request.id, link);
	request.state = 'approved';
	A.wake && A.wake();
	check('the owner approves: the page opens the answer and saves the link', await until(() => F.id === 'abcd1234', 6000));
	check('the saved link is the ordinary one (what a pasted link would have made)', (() => { const saved = JSON.parse(localStorage.getItem('alx.friend.v1') || '{}'); return saved.id === 'abcd1234' && saved.v === 1 && saved.targets && saved.targets[0].url === 'http://127.0.0.1:47999'; })());
	check("the toast says \"You're in.\"", /You're in/.test(document.getElementById('toast').textContent));
	check('the request is let go: relay told, this browser forgets it', R.deletes.includes(request.id) && !localStorage.getItem('alx.access.v1'));
	check('the saved key left in IndexedDB is gone too', await new Promise(resolve => {
		const open = indexedDB.open('alexander-friend', 1);
		open.onsuccess = () => { const get = open.result.transaction('k').objectStore('k').get('access'); get.onsuccess = () => resolve(get.result === undefined); };
	}));

	// --- an answer sealed to somebody else's key -------------------------------------------------------------------
	await fresh(true);
	await ask('Eve', '');
	await until(() => !!q('#access-waiting'));
	const mine = R.last;
	const stranger = await crypto.subtle.generateKey({ name: 'ECDH', namedCurve: 'P-256' }, true, ['deriveBits']);
	mine.bundle = await seal(FriendAccess.b64u(await crypto.subtle.exportKey('raw', stranger.publicKey)), mine.id, link);
	mine.state = 'approved';
	A.wake && A.wake();
	check('an answer sealed to a different key is not opened: the page says so and saves nothing', await until(() => !!q('#access-ended') && /couldn't be opened/.test(text())) && !F.id && !localStorage.getItem('alx.friend.v1'));
	check('and the request is let go, so asking again is possible', !localStorage.getItem('alx.access.v1'));

	// --- an answer with the wrong request id (a swapped answer) / wrong info ------------------------------------------
	await fresh(true);
	await ask('Mallory', '');
	await until(() => !!q('#access-waiting'));
	const swapped = R.last;
	swapped.bundle = await seal(R.posts[0].body.key, 'ffffffffffffffff', link);
	swapped.state = 'approved';
	A.wake && A.wake();
	check('an answer made for another request id does not open (the id is bound into it)', await until(() => !!q('#access-ended')) && !F.id);

	await fresh(true);
	await ask('Trent', '');
	await until(() => !!q('#access-waiting'));
	const other = R.last;
	other.bundle = await seal(R.posts[0].body.key, other.id, link, 'some-other-purpose');
	other.state = 'approved';
	A.wake && A.wake();
	check('an answer made for another purpose does not open', await until(() => !!q('#access-ended')) && !F.id);

	// --- an answer that opens but is not a link ------------------------------------------------------------------------
	await fresh(true);
	await ask('Olive', '');
	await until(() => !!q('#access-waiting'));
	const notLink = R.last;
	notLink.bundle = await seal(R.posts[0].body.key, notLink.id, 'hello there');
	notLink.state = 'approved';
	A.wake && A.wake();
	check('an answer that is not a link is refused and nothing is saved', await until(() => !!q('#access-ended')) && !F.id && !localStorage.getItem('alx.friend.v1'));

	// --- declined / ran out -------------------------------------------------------------------------------------------
	await fresh(true);
	await ask('Sam', '');
	await until(() => !!q('#access-waiting'));
	R.last.state = 'declined';
	A.wake && A.wake();
	check('declined: "no this time", the request is gone from this browser', await until(() => !!q('#access-ended') && /said no this time/.test(text())) && !localStorage.getItem('alx.access.v1'));
	click('#access-ended button');
	check('"Ask again" brings the form back', await until(() => !!q('#access-card')));

	await fresh(true);
	await ask('Pat', '');
	await until(() => !!q('#access-waiting'));
	R.requests.clear();
	A.wake && A.wake();
	check('a request the relay no longer knows (ran out): "ran out", ask again', await until(() => !!q('#access-ended') && /ran out/.test(text())));

	// --- cancel -------------------------------------------------------------------------------------------------------
	await fresh(true);
	await ask('Quinn', '');
	await until(() => !!q('#access-waiting'));
	const cancelled = R.last.id;
	click('#access-waiting button');
	check('cancel: the relay is told, this browser forgets, the form is back', await until(() => !!q('#access-card') && R.deletes.includes(cancelled)) && !localStorage.getItem('alx.access.v1'));

	// --- what the relay can answer -----------------------------------------------------------------------------------
	await fresh(true);
	R.open = false; // the owner switched it off after the page loaded
	await ask('Late', '');
	check('403 from the relay: told plainly it is closed', await until(() => /not taking requests right now/.test(text())) && !localStorage.getItem('alx.access.v1'));

	await fresh(true);
	R.statusNext = 429;
	await ask('Busy', '');
	check('429: the relay\'s own short words, with a full stop; nothing kept', await until(() => /Too many requests lately/.test(text())) && !localStorage.getItem('alx.access.v1'));

	await fresh(true);
	R.statusNext = 409;
	await ask('Twice', '');
	check('409: "you already asked"', await until(() => /already asked/.test(text())));

	await fresh(true);
	R.failNext = 'network';
	await ask('Offline', '');
	check('no network: says so, keeps what was typed', await until(() => /reach the relay/.test(text())) && q('#access-name').value === 'Offline');

	// --- a stray request left behind by an earlier try ---------------------------------------------------------------
	await fresh(true);
	await ask('First', '');
	await until(() => !!q('#access-waiting'));
	const first = R.last.id;
	await FriendAccess.begin('Second', ''); // as if the page were started over while one is kept
	check('asking again first lets go of the earlier request (so the device is not stuck waiting)', R.deletes.includes(first) && R.posts.length === 2);

	// --- a link opened while a request waits ----------------------------------------------------------------------
	await fresh(true);
	await ask('Link', '');
	await until(() => !!q('#access-waiting'));
	const pending = R.last.id;
	await accept(parseLink(linkText(link))); // opening the link: the page saves it and starts from it
	await resume();
	check('opening a real link while a request waits: the link wins and the request is let go', F.id === 'abcd1234' && await until(() => R.deletes.includes(pending) && !localStorage.getItem('alx.access.v1')));
	await forget();

	} catch (error) {
		fail++;
		lines.push('  CRASH ' + (error && error.stack || error));
	}

	out.textContent = lines.join('\n') + `\nRESULT: ${pass} passed, ${fail} failed`;
});
