'use strict';

// The friend page, part 2 of 3 (see the note at the top of friend.js): themes, the name, writing to the owner, answering, dialogs and the menu.

// --- themes --------------------------------------------------------------------------------------------------

// What a theme's script calls to hand over its drawing code. If it is the theme in use, the page is drawn again with it.
window.FriendThemes = {
	register(id, impl) {
		if (typeof id === 'string' && impl && typeof impl.render === 'function') {
			Themes.impl.set(id, impl);

			if (Themes.id === id) {
				Themes.loading = '';
				render();
			}
		}
	}
};

const validThemeId = id => typeof id === 'string' && /^[a-z][a-z0-9-]{0,23}$/.test(id);

// Wear a theme (an id from the relay's list). The files come from this page's own server; if they can't be had, the page goes back to the default.
function useTheme(id, { remember = true } = {}) {
	id = validThemeId(id) ? id : 'default';

	if (id === Themes.id && !Themes.loading) {
		return;
	}

	Themes.id = id;
	Themes.loading = '';
	document.documentElement.dataset.theme = id;

	if (remember) {
		try { localStorage.setItem(THEME_STORE, id); } catch { /* the page still works without it */ }
	}

	for (const asset of Themes.assets.splice(0)) {
		asset.remove();
	}

	if (id === 'default' || Themes.impl.has(id)) {
		if (Themes.impl.has(id)) {
			addThemeAsset(id, 'css');
		}

		render();
		return;
	}

	Themes.loading = id;
	addThemeAsset(id, 'css');
	addThemeAsset(id, 'js');
	render();
}

function addThemeAsset(id, kind) {
	const info = Themes.list.find(theme => theme.id === id);
	const file = info ? info[kind] : kind === 'css' ? 'theme.css' : 'theme.js';

	if (!file) {
		return;
	}

	const url = `/themes/${id}/${file}`;
	let element;

	if (kind === 'css') {
		element = h('link', { rel: 'stylesheet', href: url });
	} else {
		element = h('script', { src: url, defer: true });

		// A theme that can't be loaded (an older relay, a bad connection) is dropped: the page goes back to the default and forgets it.
		element.addEventListener('error', () => {
			if (Themes.id === id) {
				toast("That look couldn't be loaded, so the plain one is used.", true);
				useTheme('default');
			}
		});
	}

	document.head.append(element);
	Themes.assets.push(element);
}

// The friend picks a look. The relay keeps it (so it follows them to another device); this browser keeps it too, in case the relay can't be reached.
async function saveTheme(id) {
	const target = pick();
	useTheme(id);

	if (!target) {
		toast('Saved on this device only: the relay can’t be reached right now.', true);
		return;
	}

	const res = await request(target, 'PUT', '/v1/guest/me', { body: { theme: id } });

	if (res.status === 200 && res.json && typeof res.json.theme === 'string') {
		return;
	}

	if (res.status === 429) {
		toast('You changed the look a lot just now. It stays on this device for now.', true);
	} else if (res.status === 400) {
		toast("That look isn't there (any more), so the plain one is used.", true);
		useTheme('default');
	} else {
		toast('Saved on this device only: the relay can’t be reached right now.', true);
	}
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
		Themes.list = Array.isArray(res.json.themes) ? res.json.themes.filter(theme => theme && validThemeId(theme.id) && typeof theme.name === 'string') : Themes.list;

		// The relay's word is the one that counts (the owner's pick or the friend's own, whichever is newer); this browser's copy was only for the first paint.
		if (typeof res.json.theme === 'string') {
			useTheme(res.json.theme);
		}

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

// --- writing to the owner --------------------------------------------------------------------------------------

const REQUEST_TYPES = [['theme', 'A new look (theme)'], ['feature', 'Something I would like'], ['problem', 'Something is wrong'], ['other', 'Something else']];
const MAX_REQUEST = 2000;

const THEME_PROMPT = `I'd like a new look for my page.

Name of the look:
Colours (main, accent, background):
Mood (cosy, playful, calm, dark, ...):
How my workers should look (shapes, icons, a picture to tap):
What should move (and what must stay still):
Something it should remind you of (a game, a place, a film):`;

async function sendRequest(type, text) {
	const target = pick();

	if (!target) {
		throw new Error("Can't reach the relay right now. Try again in a moment.");
	}

	const res = await request(target, 'POST', '/v1/guest/requests', { body: { type, text } });

	if (res.status === 201) {
		return;
	}

	if (res.status === 429) {
		throw new Error('You sent a few just now, or some are still waiting for the owner. Try again later.');
	}

	if (res.status === 413) {
		throw new Error(`That is too long: ${MAX_REQUEST} characters at most.`);
	}

	throw new Error((res.json && res.json.error) || "It couldn't be sent.");
}

async function requestSheet() {
	await sheet(close => {
		const kind = h('select', { 'aria-label': 'What it is about' }, REQUEST_TYPES.map(([value, label]) => h('option', { value, text: label })));
		const box = h('textarea', { maxlength: MAX_REQUEST, rows: 7, 'aria-label': 'What you want to tell the owner', placeholder: 'Write here…', value: drafts.get('request') || '' });
		const count = h('div', { class: 'sub', text: '' });
		const status = h('p', { class: 'note error', role: 'alert', hidden: true });
		const helper = h('div', { class: 'promptbox', hidden: true },
			h('p', { class: 'note', text: 'A ready-made note for a new look: fill it in here, or copy it and write it anywhere.' }),
			h('div', { class: 'actions' },
				h('button', { class: 'btn', type: 'button', onclick: () => { box.value = THEME_PROMPT; box.dispatchEvent(new Event('input')); box.focus(); } }, 'Use it here'),
				h('button', { class: 'btn', type: 'button', onclick: async () => {
					try {
						await navigator.clipboard.writeText(THEME_PROMPT);
						toast('Copied.');
					} catch {
						toast("Couldn't copy: use “Use it here” instead.", true);
					}
				} }, 'Copy it')));

		const refresh = () => {
			count.textContent = `${box.value.length} / ${MAX_REQUEST}`;
			drafts.set('request', box.value);
			helper.hidden = kind.value !== 'theme';
		};

		box.addEventListener('input', refresh);
		kind.addEventListener('change', refresh);
		refresh();

		const send = h('button', { class: 'btn primary', type: 'button' }, 'Send');

		send.addEventListener('click', async () => {
			if (!box.value.trim()) {
				status.textContent = 'Write something first.';
				status.hidden = false;
				return;
			}

			send.disabled = true;
			status.hidden = true;

			try {
				await sendRequest(kind.value, box.value);
				drafts.delete('request');
				toast('Sent. The owner will see it.');
				close('sent');
			} catch (error) {
				status.textContent = error.message;
				status.hidden = false;
				send.disabled = false;
			}
		});

		return [
			h('h3', { text: 'Write to the owner' }),
			h('p', { class: 'note', text: "Ask for a new look, something you'd like, or tell them something is wrong. Only the owner reads it; nothing you write is run." }),
			h('label', { text: 'It is about' }), kind,
			helper,
			h('label', { text: 'What you want to say' }), box, count, status,
			h('div', { class: 'actions' }, h('button', { class: 'btn', type: 'button', onclick: () => close(null) }, 'Cancel'), send)
		];
	});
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
		throw new Error(sent.status === 429 ? 'Too many just now. Wait a moment.' : kind === 'blocked' ? 'The owner turned this device off.' : (sent.json && sent.json.error) || "It couldn't be sent.");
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
		lookChoices(),
		h('button', { class: 'item', type: 'button', onclick: () => { closeMenu(); requestSheet(); } }, 'Write to the owner…'),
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

// The looks this relay has (its list came with "who am I"); the one in use is ticked.
function lookChoices() {
	const list = Themes.list.length ? Themes.list : [{ id: 'default', name: 'Default' }];

	return h('div', { class: 'looks', role: 'group', 'aria-label': 'Look' },
		h('div', { class: 'sub', text: 'Look' }),
		list.map(theme => h('button', {
			class: 'item look', type: 'button', role: 'menuitemradio', 'aria-checked': theme.id === Themes.id ? 'true' : 'false',
			title: typeof theme.description === 'string' ? theme.description : '',
			onclick: () => { closeMenu(); saveTheme(theme.id).catch(() => {}); }
		}, theme.name)));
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
