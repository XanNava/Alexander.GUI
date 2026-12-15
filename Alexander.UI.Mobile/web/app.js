'use strict';

// Alexander on the phone: projects (the folders you work in), their workers, run / stop, answer what the AI asked.
// Everything is drawn with textContent (never innerHTML), nothing is inline (the page's CSP allows no inline script or
// style), and /v1/ is never cached. The PC does the work; this only shows it and sends it commands.

const view = document.getElementById('view');
const titleEl = document.getElementById('title');
const backBtn = document.getElementById('back');
const gearBtn = document.getElementById('gear');
const banner = document.getElementById('banner');
const toastEl = document.getElementById('toast');

const app = { auth: null, me: null, timers: [], gen: 0, toastTimer: 0, select: null };

// --- small helpers --------------------------------------------------------------------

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

function ago(iso) {
	if (!iso) {
		return 'never';
	}

	const seconds = Math.round((Date.now() - new Date(iso).getTime()) / 1000);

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

function clip(text, max) {
	return text.length <= max ? text : text.slice(0, max) + '…';
}

function toast(text, bad) {
	toastEl.textContent = text;
	toastEl.className = 'show' + (bad ? ' bad' : '');
	clearTimeout(app.toastTimer);
	app.toastTimer = setTimeout(() => { toastEl.className = ''; }, bad ? 5000 : 2600);
}

function setBar(title, back, gear) {
	titleEl.textContent = title;
	backBtn.hidden = !back;
	backBtn.onclick = back ? () => { location.hash = back; } : null;
	gearBtn.hidden = !gear;
	menuBtn.hidden = !gear;
	menuClose();
}

// Through a relay every refresh is several requests of a free-tier allowance, so things are looked at a good deal less often.
function every(ms, work) {
	app.timers.push(setInterval(() => { if (!document.hidden) { work(); } }, Relay.active ? Math.max(Math.round(ms * 2.5), 4000) : ms));
}

function stopTimers() {
	for (const timer of app.timers) {
		clearInterval(timer);
	}

	app.timers = [];
}

const STATE = {
	running: 'Running', paused: 'Paused - waiting for you', waiting: 'Waiting for your answers', failed: 'Failed',
	ok: 'OK', idle: 'Never run', off: 'Turned off', done: 'Finished', stopped: 'Stopped',
	'needs-reply': 'Waiting for you', 'needs-answers': 'Waiting for your answers', 'usage-stopped': 'Stopped at the usage cap'
};

const can = scope => !!app.me && app.me.scopes.includes(scope);

// --- the API --------------------------------------------------------------------------

class ApiError extends Error {
	constructor(status, body) {
		super((body && body.error) || (status === 0 ? "can't reach the PC" : `error ${status}`));
		this.status = status;
		this.body = body || {};
	}
}

async function api(method, path, body) {
	if (Relay.active) {
		return Relay.api(method, path, body);
	}

	const init = { method, credentials: 'same-origin', headers: { Accept: 'application/json' }, cache: 'no-store' };

	if (method !== 'GET') {
		init.headers['X-Alexander-Phone'] = '1';
		init.headers['Content-Type'] = 'application/json';
		init.body = JSON.stringify(body || {});
	}

	let response;

	try {
		response = await fetch(path, init);
	} catch {
		banner.textContent = "Can't reach the PC. Is it on, and is Tailscale connected on this phone?";
		banner.hidden = false;
		throw new ApiError(0, null);
	}

	banner.hidden = true;
	let json = null;

	try {
		json = await response.json();
	} catch {
		json = null;
	}

	if (response.status === 401 && !path.startsWith('/v1/auth/')) {
		app.auth = null;
		route();
		throw new ApiError(401, json);
	}

	if (!response.ok) {
		throw new ApiError(response.status, json);
	}

	return json;
}

// --- sheets (dialogs) -----------------------------------------------------------------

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

// null: cancelled. Otherwise the name that was typed ('' when no name was asked for).
function confirmSheet({ title, lines = [], reasons = [], needName = null, ok = 'Go' }) {
	return sheet(close => {
		const input = needName ? h('input', { type: 'text', autocomplete: 'off', autocapitalize: 'off', spellcheck: 'false', placeholder: needName, 'aria-label': 'Type the worker name' }) : null;
		const go = h('button', { class: 'btn primary', type: 'button', disabled: !!needName, onclick: () => close(input ? input.value.trim() : '') }, ok);

		if (input) {
			input.addEventListener('input', () => { go.disabled = input.value.trim().toLowerCase() !== needName.toLowerCase(); });
		}

		return [
			h('h3', { text: title }),
			lines.map(line => h('p', { class: 'note', text: line })),
			reasons.length ? h('ul', null, reasons.map(reason => h('li', { text: reason }))) : null,
			needName ? h('label', { text: `Type "${needName}" to go on` }) : null,
			input,
			h('div', { class: 'actions' }, h('button', { class: 'btn', type: 'button', onclick: () => close(null) }, 'Cancel'), go)
		];
	});
}

function passwordSheet(title) {
	return sheet(close => {
		const input = h('input', { type: 'password', autocomplete: 'current-password', 'aria-label': 'Password' });
		const go = () => close(input.value);
		input.addEventListener('keydown', event => { if (event.key === 'Enter') { go(); } });

		return [
			h('h3', { text: title }),
			input,
			h('div', { class: 'actions' }, h('button', { class: 'btn', type: 'button', onclick: () => close(null) }, 'Cancel'), h('button', { class: 'btn primary', type: 'button', onclick: go }, 'Continue'))
		];
	});
}

// An action that wants the password again (making keys, signing out everywhere): asks, then tries once more.
async function withStepUp(work) {
	try {
		return await work();
	} catch (error) {
		if (error.status === 403 && error.body.stepUp) {
			const password = await passwordSheet('Enter your password to go on');

			if (password === null) {
				return undefined;
			}

			await api('POST', '/v1/auth/stepup', { password });
			return await work();
		}

		throw error;
	}
}

// --- routing --------------------------------------------------------------------------

async function route() {
	const gen = ++app.gen;
	stopTimers();
	selectBar();
	view.replaceChildren(h('p', { class: 'empty', text: 'Loading…' }));

	try {
		// Through a relay there is no sign-in on this page: the pairing is the sign-in (and every command is signed).
		if (Relay.active) {
			if (!Relay.paired || Relay.allRejected) {
				return relayPairView();
			}

			app.auth = { configured: true, signedIn: true };
			app.me = { scopes: ['read', 'run', 'edit'] };
		}

		if (!app.auth) {
			app.auth = await api('GET', '/v1/auth/state');
			app.me = null;
		}

		if (gen !== app.gen) {
			return;
		}

		if (!app.auth.configured) {
			return pairView();
		}

		if (!app.auth.signedIn) {
			return loginView();
		}

		app.me = app.me || await api('GET', '/v1/me');
		gearBtn.onclick = () => { location.hash = Relay.active ? '#/r' : '#/s'; };
		const parts = location.hash.replace(/^#\/?/, '').split('/').filter(Boolean);

		switch (parts[0]) {
			case 'p': return await workersView(gen, parts[1] || '');
			case 'w': return await workerView(gen, parts[1] || '');
			case 's': return Relay.active ? await relayStatusView(gen) : await securityView(gen);
			case 'r': return await relayStatusView(gen);
			case 'f': return await friendsView(gen);
			default: return await projectsView(gen);
		}
	} catch (error) {
		if (gen === app.gen && Relay.active && Relay.allRejected) {
			relayPairView();
		} else if (gen === app.gen && error.status !== 401) {
			setBar('Alexander', null, false);
			view.replaceChildren(h('p', { class: 'empty error', text: error.status === 0 && !Relay.active ? "Can't reach the PC." : error.message }), h('div', { class: 'actions' }, h('button', { class: 'btn', type: 'button', onclick: route }, 'Try again')));
		}
	}
}

// --- sign in --------------------------------------------------------------------------

function loginView() {
	setBar('Alexander', null, false);
	const user = h('input', { type: 'text', autocomplete: 'username', autocapitalize: 'off', spellcheck: 'false', required: true });
	const pass = h('input', { type: 'password', autocomplete: 'current-password', required: true });
	const note = h('p', { class: 'note error', role: 'alert' });

	const form = h('form', { class: 'card' },
		h('h3', { text: 'Sign in' }),
		h('label', { text: 'User name' }), user,
		h('label', { text: 'Password' }), pass,
		note,
		h('div', { class: 'actions' }, h('button', { class: 'btn primary', type: 'submit' }, 'Sign in')));

	form.addEventListener('submit', async event => {
		event.preventDefault();
		note.textContent = '';

		try {
			await api('POST', '/v1/auth/login', { username: user.value.trim(), password: pass.value });
			pass.value = '';
			app.auth = null;
			location.hash = '#/';
			route();
		} catch (error) {
			note.textContent = error.status === 423 ? `Too many wrong passwords. Try again in ${Math.ceil((error.body.retryAfter || 60) / 60)} min.` : error.message;
		}
	});

	view.replaceChildren(form, h('p', { class: 'note', text: 'Each device signs in once; the PC keeps a list of them (gear, top right).' }));
}

function pairView() {
	setBar('Set up this phone', null, false);
	const code = h('input', { type: 'text', inputmode: 'numeric', autocomplete: 'one-time-code', pattern: '[0-9 ]*', required: true });
	const user = h('input', { type: 'text', autocomplete: 'username', autocapitalize: 'off', spellcheck: 'false', required: true });
	const pass = h('input', { type: 'password', autocomplete: 'new-password', minlength: 12, required: true });
	const again = h('input', { type: 'password', autocomplete: 'new-password', minlength: 12, required: true });
	const note = h('p', { class: 'note error', role: 'alert' });

	const form = h('form', { class: 'card' },
		h('p', { class: 'note', text: 'On the PC, run Tools\\Phone.ps1 pair. It shows an 8-digit code for five minutes. Then choose your user name and a password (12 characters or more) here.' }),
		h('label', { text: 'Code from the PC' }), code,
		h('label', { text: 'User name' }), user,
		h('label', { text: 'Password' }), pass,
		h('label', { text: 'Password again' }), again,
		note,
		h('div', { class: 'actions' }, h('button', { class: 'btn primary', type: 'submit' }, 'Set up')));

	form.addEventListener('submit', async event => {
		event.preventDefault();
		note.textContent = '';

		if (pass.value !== again.value) {
			note.textContent = "The two passwords aren't the same.";
			return;
		}

		try {
			await api('POST', '/v1/auth/pair', { code: code.value.replace(/\s+/g, ''), username: user.value.trim(), password: pass.value });
			pass.value = again.value = '';
			app.auth = null;
			location.hash = '#/';
			route();
		} catch (error) {
			note.textContent = error.message;
		}
	});

	view.replaceChildren(form);
}

// --- projects -------------------------------------------------------------------------

async function projectsView(gen) {
	setBar('Projects', null, true);
	const holder = h('div');
	const usage = h('div');
	view.replaceChildren(usage, holder);

	const paint = async () => {
		const [projects, used] = await Promise.all([api('GET', '/v1/projects'), api('GET', '/v1/usage').catch(() => null)]);

		if (gen !== app.gen) {
			return;
		}

		usage.replaceChildren(...usageBlock(used));

		if (!projects.projects.length) {
			holder.replaceChildren(h('p', { class: 'empty', text: 'No projects yet. A project is a folder in the Folders panel’s filters.' }));
			return;
		}

		holder.replaceChildren(...projects.projects.map(project => h('a', { class: 'card', href: `#/p/${project.id}` },
			h('div', { class: 'name', text: project.name }),
			h('div', { class: 'chips' },
				h('span', { class: 'chip', text: `${project.workers} worker${project.workers === 1 ? '' : 's'}` }),
				project.running ? h('span', { class: 'chip running', text: `${project.running} running` }) : null,
				project.waiting ? h('span', { class: 'chip waiting', text: `${project.waiting} waiting for you` }) : null,
				project.failed ? h('span', { class: 'chip failed', text: `${project.failed} failed` }) : null))));
	};

	await paint();
	every(10000, () => paint().catch(() => {}));
}

function usageBlock(used) {
	if (!used) {
		return [];
	}

	const parts = [];
	const budget = used.budget;

	if (budget && budget.max > 0) {
		parts.push(h('div', null, h('div', { class: 'sub', text: `AI budget: ${budget.spent} of ${budget.max} spent` }), h('progress', { max: budget.max, value: Math.min(budget.spent, budget.max) })));
	}

	if (used.app && used.app.text) {
		parts.push(h('div', { class: 'sub', text: `Claude app: ${used.app.text} (read ${used.app.ageMinutes} min ago)` }));
	}

	parts.push(h('div', { class: 'sub', text: `Runs from this phone stop at ${used.capPercent}% usage.` }));

	if (used.gameRunning) {
		parts.push(h('div', { class: 'sub', text: 'A game is running on the PC.' }));
	}

	if (used.note) {
		parts.push(h('div', { class: 'sub', text: used.note }));
	}

	return [h('div', { class: 'card' }, ...parts)];
}

// --- the workers of a project ---------------------------------------------------------

async function workersView(gen, projectId) {
	setBar('Workers', '#/', true);
	const holder = h('div', null, h('p', { class: 'empty', text: 'Loading…' }));
	view.replaceChildren(holder);

	const paint = async () => {
		const data = await api('GET', `/v1/projects/${encodeURIComponent(projectId)}/workers`);

		if (gen !== app.gen) {
			return;
		}

		titleEl.textContent = data.project.name;

		if (!data.workers.length) {
			holder.replaceChildren(h('p', { class: 'empty', text: 'No workers in this project.' }));
			return;
		}

		const rows = [];
		let folder = null;

		for (const worker of data.workers) {
			if (worker.folder !== folder) {
				folder = worker.folder;

				if (folder) {
					rows.push(h('h2', { text: folder }));
				}
			}

			const sub = [STATE[worker.state] || worker.state];

			if (worker.questions) {
				sub.push(`${worker.questions} question${worker.questions === 1 ? '' : 's'}`);
			}

			if (worker.state !== 'running' && worker.lastRun) {
				sub.push(ago(worker.lastRun));
			}

			rows.push(app.select
				? pickRow(worker, sub)
				: h('a', { class: 'row' + (worker.parent ? ' child' : ''), href: `#/w/${worker.id}` },
					h('span', { class: `dot ${worker.state}` }),
					h('span', { class: 'grow' }, h('div', { class: 'name', text: worker.name }), h('div', { class: 'sub', text: sub.join(' · ') })),
					worker.risky ? h('span', { class: 'chip warn', title: 'Asks you to type its name before it runs', text: '⚠' }) : null));
		}

		if (app.select) {
			rows.unshift(pickAllRow(data.workers, () => paint().catch(() => {})));
		}

		holder.replaceChildren(...rows);
	};

	await paint();
	every(6000, () => paint().catch(() => {}));
}

// --- one worker -----------------------------------------------------------------------

async function workerView(gen, id) {
	const w = await api('GET', `/v1/workers/${encodeURIComponent(id)}`);

	if (gen !== app.gen) {
		return;
	}

	setBar(w.name, `#/p/${w.project.id}`, true);
	const root = h('div');
	const running = w.state === 'running';

	root.append(h('div', { class: 'row' },
		h('span', { class: `dot ${w.state}` }),
		h('span', { class: 'grow' }, h('div', { class: 'name', text: STATE[w.state] || w.state }), h('div', { class: 'sub', text: w.lastRun ? `last run ${ago(w.lastRun)}` : 'never run' }))));

	if (w.risks.length) {
		root.append(h('div', { class: 'card' }, h('div', { class: 'chip warn', text: '⚠ Needs its name typed to run' }), h('ul', null, w.risks.map(risk => h('li', { class: 'note', text: risk })))));
	}

	root.append(h('p', { class: 'note', text: `AI steps may: ${w.permissions}` }));

	const live = h('div');
	const actions = h('div', { class: 'actions' });

	if (running) {
		if (can('run')) {
			actions.append(h('button', { class: 'btn danger', type: 'button', onclick: () => stopRun(w) }, 'Stop'));
		}
	} else if (w.disabled) {
		if (can('edit')) {
			actions.append(h('button', { class: 'btn primary', type: 'button', onclick: () => setEye(w, false) }, 'Turn on'));
		}
	} else {
		if (can('run')) {
			const resumable = w.paused;
			actions.append(h('button', { class: 'btn primary', type: 'button', onclick: () => launch(w, '/v1/runs', { worker: w.id, mode: resumable ? 'resume' : 'run' }, resumable ? 'Resume' : 'Run') }, resumable ? 'Resume' : 'Run'));
		}

		if (can('edit')) {
			actions.append(h('button', { class: 'btn', type: 'button', onclick: () => setEye(w, true) }, 'Turn off'));
		}
	}

	root.append(actions, live);

	if (w.truncated) {
		root.append(h('p', { class: 'note', text: 'Only the first steps are shown.' }));
	}

	for (const command of w.commands) {
		root.append(stepView(w, command, running));
	}

	view.replaceChildren(root);

	if (running) {
		watch(gen, w, live);
	}
}

function stepView(w, c, running) {
	const open = c.questions.filter(question => !question.answer);
	const needs = c.kind === 'ai' && (open.length > 0 || (w.paused && w.resumeAt === c.index));
	const box = h('div', { class: 'step' + (needs ? ' needs' : '') });

	box.append(h('div', { class: 'head' },
		h('span', { class: 'kind' + (c.kind === 'ai' ? ' ai' : ''), text: { ai: 'AI', worker: 'WORKER', call: 'CALL', folder: 'FOLDER', variable: 'VAR', command: 'CMD' }[c.kind] || c.kind.toUpperCase() }),
		h('span', { class: 'sub', text: c.ran ? `${c.exit === 0 || c.exit == null ? 'ran' : `exit ${c.exit},`} ${ago(c.ran)}` : 'not run yet' })));
	box.append(h('p', { class: 'text', text: clip(c.text, 400) }));

	if (c.output) {
		box.append(h('details', { open: c.kind === 'ai' && !needs }, h('summary', { text: 'Last output' }), h('pre', { text: c.output })));
	}

	if (c.todos.length) {
		box.append(h('div', { class: 'sub', text: 'Still to do' }), ...c.todos.map(todo => h('div', { class: 'todo' + (todo.done ? ' done' : '') }, h('span', { text: todo.done ? '☑' : '☐' }), h('span', { text: todo.text }))));
	}

	if (c.kind !== 'ai' || running || !can('run')) {
		return box;
	}

	const fields = c.questions.map(question => ({ question, area: h('textarea', { 'aria-label': question.text, value: question.answer || '', placeholder: 'Your answer' }) }));
	const reply = h('textarea', { 'aria-label': 'Reply to the AI', value: c.pendingReply || '', placeholder: 'Reply, then Send & continue' });

	for (const { question, area } of fields) {
		box.append(h('label', { text: question.text }), area);
	}

	const save = async () => {
		await api('POST', `/v1/workers/${w.id}/answers`, {
			command: c.index,
			answers: fields.filter(({ area }) => area.value.trim()).map(({ question, area }) => ({ i: question.i, answer: area.value })),
			reply: reply.value
		});
	};

	const form = h('div', null,
		h('div', { class: 'actions' },
			h('button', { class: 'btn', type: 'button', onclick: async () => { try { await save(); toast('Saved'); } catch (error) { toast(error.message, true); } } }, 'Save'),
			h('button', { class: 'btn primary', type: 'button', onclick: async () => {
				try {
					await save();
				} catch (error) {
					toast(error.message, true);
					return;
				}

				await launch(w, `/v1/workers/${w.id}/continue`, { command: c.index }, 'Send & continue');
			} }, 'Send & continue')));

	box.append(h('details', { open: needs || !!c.pendingReply }, h('summary', { text: needs ? 'Answer / reply' : 'Reply to the AI' }), reply, form));
	return box;
}

// Run, resume or continue: asks first (names the worker, and says why when it is risky), then sends.
async function launch(w, path, body, label) {
	const asksName = w.risks.length > 0;
	let reasons = w.risks;
	let typed = await confirmSheet({
		title: `${label}: ${w.name}?`,
		lines: [w.commands.some(c => c.kind === 'ai') ? 'Its AI steps use your AI budget or Claude plan.' : 'It runs its commands on the PC.', 'You can stop it from here.'],
		reasons,
		needName: asksName ? w.name : null,
		ok: label.split(' ')[0]
	});

	for (let attempt = 0; typed !== null && attempt < 2; attempt++) {
		try {
			await api('POST', path, { ...body, confirm: typed });
			toast('Started');
			route();
			return true;
		} catch (error) {
			if (error.status === 428 && attempt === 0) {
				reasons = error.body.reasons || reasons;
				typed = await confirmSheet({ title: `${label}: ${w.name}?`, reasons, needName: error.body.confirm || w.name, ok: label.split(' ')[0] });
				continue;
			}

			toast(error.message, true);
			return false;
		}
	}

	return false;
}

async function stopRun(w) {
	try {
		await api('POST', `/v1/runs/${w.id}/stop`, {});
		toast('Stopping…');
	} catch (error) {
		toast(error.message, true);
	}
}

async function setEye(w, disabled) {
	try {
		await api('PATCH', `/v1/workers/${w.id}`, { disabled });
		toast(disabled ? 'Turned off' : 'Turned on');
		route();
	} catch (error) {
		toast(error.message, true);
	}
}

// The output of a run that is going, until it is over.
function watch(gen, w, holder) {
	const tail = h('pre', { text: 'Starting…' });
	const head = h('div', { class: 'head' }, h('h3', { text: 'Running' }));
	holder.replaceChildren(h('div', { class: 'live' }, head, tail));
	let missing = 0;

	const poll = async () => {
		try {
			const state = await api('GET', `/v1/runs/${w.id}`);
			missing = 0;

			if (gen !== app.gen) {
				return;
			}

			tail.textContent = state.tail || '(nothing printed yet)';
			tail.scrollTop = tail.scrollHeight;

			if (state.state !== 'running') {
				stopTimers();
				toast(`${w.name}: ${STATE[state.state] || state.state}`, state.state === 'failed');
				route();
			}
		} catch (error) {
			if (error.status === 404 && ++missing > 3) {
				stopTimers();
				route();
			}
		}
	};

	every(1500, poll);
	poll();
}

// --- security and settings ------------------------------------------------------------

async function securityView(gen) {
	setBar('Security', '#/', false);
	const root = h('div');
	view.replaceChildren(root);

	const [sessions, keys, audit, push] = await Promise.all([
		api('GET', '/v1/admin/sessions'),
		api('GET', '/v1/admin/keys'),
		api('GET', '/v1/admin/audit?tail=40'),
		api('GET', '/v1/admin/push').catch(() => null)
	]);

	if (gen !== app.gen) {
		return;
	}

	root.append(h('h2', { text: 'This account' }), h('dl', { class: 'card kv' },
		h('dt', { text: 'User' }), h('dd', { text: app.me.user }),
		h('dt', { text: 'Can' }), h('dd', { text: app.me.scopes.join(', ') }),
		h('dt', { text: 'Link' }), h('dd', { text: app.me.tailnet ? 'secure (Tailscale)' : 'not through Tailscale' })));

	// Push
	root.append(h('h2', { text: 'Notifications' }));

	if (push && push.configured) {
		root.append(h('div', { class: 'card' },
			h('div', { text: `Sent through ${push.server}.` }),
			h('div', { class: 'sub', text: push.lastSent ? `Last one ${ago(push.lastSent)}.` : 'None sent yet.' }),
			push.lastError ? h('div', { class: 'sub error', text: push.lastError }) : null,
			h('div', { class: 'actions' }, h('button', { class: 'btn', type: 'button', onclick: async () => { try { await api('POST', '/v1/admin/push/test', {}); toast('Test sent'); } catch (error) { toast(error.message, true); } } }, 'Send a test'))));
	} else {
		root.append(h('p', { class: 'note', text: (push && push.note) || 'Not set up. On the PC: Tools\\Phone.ps1 push-init, then subscribe to the topic in the ntfy app.' }));
	}

	// Sessions
	root.append(h('h2', { text: 'Signed-in devices' }));

	for (const session of sessions.sessions) {
		root.append(h('div', { class: 'row' },
			h('span', { class: 'grow' }, h('div', { class: 'name', text: session.device || 'a device' }), h('div', { class: 'sub', text: `${session.current ? 'This device · ' : ''}last used ${ago(session.lastSeen)}` })),
			h('button', { class: 'btn', type: 'button', onclick: async () => {
				try {
					await api('DELETE', `/v1/admin/sessions/${encodeURIComponent(session.id)}`);
					route();
				} catch (error) {
					toast(error.message, true);
				}
			} }, session.current ? 'Sign out' : 'Remove')));
	}

	root.append(h('div', { class: 'actions' }, h('button', { class: 'btn danger', type: 'button', onclick: async () => {
		if (await confirmSheet({ title: 'Sign out everywhere?', lines: ['Every phone and tab is signed out, this one too. API keys stay.'], ok: 'Sign out everywhere' }) === null) {
			return;
		}

		try {
			if (await withStepUp(() => api('POST', '/v1/admin/signout-all', {})) !== undefined) {
				app.auth = null;
				route();
			}
		} catch (error) {
			toast(error.message, true);
		}
	} }, 'Sign out everywhere')));

	// Keys
	root.append(h('h2', { text: 'API keys' }), h('p', { class: 'note', text: 'A key lets a script or another app call this API. Each has its own powers and an end date; the PC never shows it again after you copy it.' }));

	for (const key of keys.keys) {
		root.append(h('div', { class: 'row' },
			h('span', { class: 'grow' }, h('div', { class: 'name', text: key.label }), h('div', { class: 'sub', text: `${key.scopes.join(', ')} · until ${key.expires ? key.expires.slice(0, 10) : 'never'} · ${key.lastUsed ? 'used ' + ago(key.lastUsed) : 'not used'}` })),
			h('button', { class: 'btn danger', type: 'button', onclick: async () => {
				if (await confirmSheet({ title: `Revoke ${key.label}?`, lines: ['Anything using it stops working at once.'], ok: 'Revoke' }) === null) {
					return;
				}

				try {
					await api('DELETE', `/v1/admin/keys/${encodeURIComponent(key.id)}`);
					route();
				} catch (error) {
					toast(error.message, true);
				}
			} }, 'Revoke')));
	}

	root.append(newKeyForm());

	// Audit
	root.append(h('h2', { text: 'What this API did lately' }));

	if (!audit.lines.length) {
		root.append(h('p', { class: 'note', text: 'Nothing yet.' }));
	}

	for (const line of audit.lines.slice().reverse()) {
		root.append(h('div', { class: 'audit' }, h('b', { text: line.action }), ` · ${line.who} · ${line.result} · ${ago(line.t)}`));
	}

	root.append(h('div', { class: 'actions' }, h('button', { class: 'btn', type: 'button', onclick: async () => {
		try {
			await api('POST', '/v1/auth/logout', {});
		} catch {
			// Signed out anyway when it can't be told.
		}

		app.auth = null;
		location.hash = '#/';
		route();
	} }, 'Sign out of this phone')));
}

function newKeyForm() {
	const label = h('input', { type: 'text', autocomplete: 'off', placeholder: 'e.g. home-script', maxlength: 40 });
	const days = h('input', { type: 'number', min: 1, max: 365, value: '90', inputmode: 'numeric' });
	const scopes = ['read', 'run', 'edit'].map(name => ({ name, box: h('input', { type: 'checkbox', id: `scope-${name}`, checked: name === 'read' }) }));

	const form = h('form', { class: 'card' },
		h('h3', { text: 'New key' }),
		h('label', { text: 'Name' }), label,
		h('label', { text: 'Days it lasts' }), days,
		...scopes.map(({ name, box }) => h('div', { class: 'check' }, box, h('label', { for: `scope-${name}`, text: { read: 'read - look at projects, workers, output', run: 'run - start, stop, answer', edit: 'edit - turn workers on or off' }[name] }))),
		h('div', { class: 'actions' }, h('button', { class: 'btn primary', type: 'submit' }, 'Make the key')));

	form.addEventListener('submit', async event => {
		event.preventDefault();

		try {
			const made = await withStepUp(() => api('POST', '/v1/admin/keys', { label: label.value.trim(), scopes: scopes.filter(({ box }) => box.checked).map(({ name }) => name), days: Number(days.value) || 90 }));

			if (made) {
				await sheet(close => [
					h('h3', { text: `Key "${made.label}"` }),
					h('p', { class: 'note', text: 'Copy it now. It is not kept anywhere and can not be shown again.' }),
					h('div', { class: 'secret', text: made.key }),
					h('div', { class: 'actions' },
						h('button', { class: 'btn', type: 'button', onclick: async () => { try { await navigator.clipboard.writeText(made.key); toast('Copied'); } catch { toast("Couldn't copy: select it and copy by hand", true); } } }, 'Copy'),
						h('button', { class: 'btn primary', type: 'button', onclick: () => close(true) }, 'Done'))
				]);

				route();
			}
		} catch (error) {
			toast(error.message, true);
		}
	});

	return form;
}

// --- start ----------------------------------------------------------------------------

window.addEventListener('hashchange', route);
document.addEventListener('visibilitychange', () => { if (!document.hidden && app.auth && app.auth.signedIn) { route(); } });

if ('serviceWorker' in navigator) {
	navigator.serviceWorker.register('sw.js').catch(() => {});
}

// The relay's state decides the banner (which relay, whether the PC is connected); app.js only shows it.
Relay.onChange(() => {
	if (Relay.paired) {
		const text = Relay.banner();
		banner.textContent = text;
		banner.hidden = !text;
	}
});

menuInit();
Relay.init().catch(() => {}).then(route);
