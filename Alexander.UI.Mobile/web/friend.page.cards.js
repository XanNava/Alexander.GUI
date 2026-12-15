'use strict';

// The friend page, part 3 of 3 (see the note at the top of friend.js): drawing, asking for access, the name card, projects, and start. The page starts at the last line.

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

// The page with no link saved: say plainly what to do. The link is the way in (open it again from the message it came in); there is nothing to type.
function openLinkCard(asking) {
	return h('div', { class: 'card' },
		h('h3', { text: asking ? 'Already have a link?' : 'Open your link' }),
		h('p', { class: 'note', text: 'This page shows what someone shared with you from their Alexander.' }),
		h('p', { class: 'note', text: asking
			? 'If the owner already sent you a link, open it again from their message: opening it is all it takes.'
			: 'Open the link the owner sent you, from their message: opening it is all it takes. If it was lost, ask them to send it again.' }));
}

// --- asking for access (no link saved) -----------------------------------------------------------------------------------

// What the no-link page shows above the paste box: the waiting card, what happened to the last request, the form, or - when the owner has the form
// switched off - one plain line.
function accessBlock() {
	if (!window.FriendAccess) {
		return null;
	}

	if (A.mine) {
		return waitingCard();
	}

	if (A.ended) {
		return endedCard();
	}

	if (A.open === true) {
		return accessCard();
	}

	return A.open === false && A.supported
		? h('div', { class: 'card' }, h('h3', { text: 'Ask for access' }), h('p', { class: 'note', text: "The owner isn't taking requests right now. Ask them for a link." }))
		: null;
}

function accessCard() {
	const name = h('input', {
		type: 'text', id: 'access-name', maxlength: 40, autocomplete: 'name', autocapitalize: 'words', autocorrect: 'off', spellcheck: 'false',
		enterkeyhint: 'next', placeholder: 'Your name', 'aria-label': 'Your name', value: drafts.get('access-name') || ''
	});

	const note = h('textarea', {
		id: 'access-note', maxlength: 300, rows: 3, placeholder: 'Who you are, or why you would like to join (optional)', 'aria-label': 'A note for the owner', value: drafts.get('access-note') || ''
	});

	const problem = h('p', { class: 'note error', role: 'alert', text: A.error, hidden: !A.error });
	const button = h('button', { class: 'btn primary', type: 'button', disabled: A.busy }, A.busy ? 'Asking…' : 'Ask for access');

	name.addEventListener('input', () => drafts.set('access-name', name.value));
	note.addEventListener('input', () => drafts.set('access-note', note.value));

	const go = async () => {
		if (A.busy) {
			return;
		}

		if (document.activeElement && document.activeElement !== document.body) {
			document.activeElement.blur(); // the page is redrawn when the answer comes, and not while somebody is typing
		}

		if (!name.value.trim()) {
			A.error = 'Write your name first, so the owner knows who is asking.';
			problem.textContent = A.error;
			problem.hidden = false;
			name.focus();
			return;
		}

		A.busy = true;
		A.error = '';
		button.disabled = true;
		button.textContent = 'Asking…';
		problem.hidden = true;

		try {
			A.mine = await FriendAccess.begin(name.value.trim(), note.value.trim());
			drafts.delete('access-name');
			drafts.delete('access-note');
			A.ended = '';
			A.busy = false;
			render();
			accessLoop(++A.gen);
		} catch (error) {
			A.busy = false;
			A.error = error.message; // our own words
			problem.textContent = A.error;
			problem.hidden = false;
			button.disabled = false;
			button.textContent = 'Ask for access';
		}
	};

	name.addEventListener('keydown', event => {
		if (event.key === 'Enter') {
			event.preventDefault();
			note.focus();
		}
	});

	button.addEventListener('click', go);

	return h('div', { class: 'card', id: 'access-card' },
		h('h3', { text: 'Ask for access' }),
		h('p', { class: 'note', text: 'Tell the owner who you are. They decide, on their computer; when they say yes this page opens by itself. Nothing secret is sent: your device makes a key and keeps it.' }),
		h('label', { for: 'access-name', text: 'Your name' }),
		name,
		h('label', { for: 'access-note', text: 'A note (optional)' }),
		note,
		problem,
		button);
}

function waitingCard() {
	const cancel = async () => {
		await FriendAccess.finish();
		A.mine = null;
		A.gen++;
		A.open = await FriendAccess.status();
		render();
	};

	return h('div', { class: 'card', id: 'access-waiting' },
		h('h3', { text: 'Waiting for the owner' }),
		h('p', { class: 'note', text: 'Your request was sent. This page checks by itself: keep it open, or come back to it on this device.' }),
		h('p', { class: 'note' }, 'Safety code: ', h('strong', { id: 'access-code', text: A.mine.code })),
		h('p', { class: 'note', text: 'The owner sees the same code next to your name. If they read you a different one, cancel and ask again.' }),
		h('div', { class: 'actions' }, h('button', { class: 'btn', type: 'button', onclick: cancel }, 'Cancel request')));
}

function endedCard() {
	const again = async () => {
		A.ended = '';
		A.error = '';
		A.open = await FriendAccess.status();
		render();
	};

	const words = {
		declined: ['The owner said no this time', 'They did not give you access. You can ask them another way.'],
		gone: ['That request ran out', 'It was not answered in time (or it was withdrawn). You can ask again.'],
		failed: ['That answer could not be used', A.error || 'Ask again.']
	}[A.ended] || ['That request is over', 'You can ask again.'];

	return h('div', { class: 'card', id: 'access-ended' },
		h('h3', { text: words[0] }),
		h('p', { class: 'note', text: words[1] }),
		h('div', { class: 'actions' }, h('button', { class: 'btn', type: 'button', onclick: again }, 'Ask again')));
}

const nap = ms => new Promise(resolve => { const timer = setTimeout(resolve, ms); A.wake = () => { clearTimeout(timer); resolve(); }; });

// Looks again and again (gently: quickly at first, then rarely) until the owner has answered, the request has run out, or a link got saved.
async function accessLoop(gen) {
	let round = 0;

	while (gen === A.gen && !F.id && A.mine) {
		const result = await FriendAccess.poll();

		if (gen !== A.gen || F.id) {
			return;
		}

		if (result.state === 'approved') {
			await takeAnswer(result);
			return;
		}

		if (result.state === 'declined' || result.state === 'gone') {
			A.ended = result.state;
			A.mine = null;
			await FriendAccess.finish();
			render();
			return;
		}

		round++;
		const wait = result.state === 'offline' ? Math.max(15000, (result.retry || 0) * 1000) : round < 15 ? 4000 : round < 40 ? 10000 : 30000;
		await nap(document.hidden ? Math.max(wait, 60000) : wait);
	}
}

// The owner said yes: the answer is the link, encrypted to this browser's key. Opened, saved like any other link, and the request is let go.
async function takeAnswer(result) {
	try {
		const code = await FriendAccess.open(result.bundle, result.id);
		await accept(parseLink(linkText(code)));
		await FriendAccess.finish();
		A.mine = null;
		A.ended = '';
		A.error = '';
		toast("You're in.");
		await resume();
	} catch (error) {
		A.error = error.message;
		A.ended = 'failed';
		A.mine = null;
		await FriendAccess.finish();
		render();
	}
}

// Nothing saved, nothing in the address: is the form open (or has this browser already asked)? The paste box is there meanwhile.
async function checkAccess() {
	if (F.id || !window.FriendAccess) {
		return;
	}

	const gen = ++A.gen;
	A.supported = FriendAccess.supported();

	try {
		A.mine = A.supported ? await FriendAccess.current() : null;
	} catch {
		A.mine = null;
	}

	if (gen !== A.gen || F.id) {
		return;
	}

	if (A.mine) {
		render();
		accessLoop(gen);
		return;
	}

	A.open = A.supported ? await FriendAccess.status() : false;

	if (gen === A.gen && !F.id) {
		render();
	}
}

function render() {
	// Not while somebody is typing: the page is redrawn when they leave the box (what they typed is kept either way).
	if (typing()) {
		F.pending = true;
		return;
	}

	F.pending = false;
	menuBtn.hidden = !F.id || F.revoked;

	if (foot) {
		foot.hidden = !F.id || F.revoked;
	}

	const linkProblem = F.linkError ? h('div', { class: 'card' }, h('h3', { text: "That link didn't work" }), h('p', { class: 'note error', role: 'alert', text: F.linkError })) : null;

	if (!F.id) {
		titleEl.textContent = 'Shared with you';
		view.replaceChildren(...[
			linkProblem,
			accessBlock(),
			openLinkCard(!!A.mine || A.open === true)].filter(Boolean));
		return;
	}

	if (F.revoked) {
		titleEl.textContent = 'Shared with you';

		view.replaceChildren(...[linkProblem, F.blocked
			? h('div', { class: 'card' },
				h('h3', { text: 'This device was turned off' }),
				h('p', { class: 'note', text: 'The owner turned this device, or the network it is on, off. If that is a mistake, ask them. On another network it may work.' }),
				h('div', { class: 'actions' }, h('button', { class: 'btn', type: 'button', onclick: () => resume() }, 'Try again')))
			: h('div', { class: 'card' },
				h('h3', { text: 'This link was turned off' }),
				h('p', { class: 'note', text: 'The owner took it away, made you a new one, or it ran out. If they sent you a new link, open it from their message: it replaces this one. Otherwise ask them for a new one.' }),
				h('div', { class: 'actions' }, h('button', { class: 'btn', type: 'button', onclick: forget }, 'Forget it here')))].filter(Boolean));
		return;
	}

	titleEl.textContent = F.name ? `Shared with ${F.name}` : 'Shared with you';
	const kids = [linkProblem];

	if (F.name === '') {
		kids.push(nameCard());
	}

	// Projects the owner shared with this person come first (a theme gets them in `lead`, like the welcome card): their tasks, and which workers are below.
	const projects = F.data ? sharedProjects(F.data) : [];
	kids.push(...projects.map(project => projectCard(project, F.data)));

	const impl = Themes.id !== 'default' ? Themes.impl.get(Themes.id) : null;

	if (Themes.id !== 'default' && !impl) {
		// The theme's script is on its way: nothing is drawn in the default look first, so the page doesn't flash.
		view.replaceChildren(h('p', { class: 'empty', text: 'Opening…' }));
		return;
	}

	if (impl && F.data) {
		try {
			impl.render({
				root: view, h, lead: kids.filter(Boolean), data: F.data, workers: F.data.workers, card: worker => workerCard(worker, F.data),
				ago, fresh: F.at ? `Updated ${ago(F.at)}` : '', reduced: reducedMotion.matches, rerender: render, state: STATE
			});
			return;
		} catch {
			// A theme that breaks is not allowed to take the page with it: back to the plain look (this browser keeps the choice only until the relay says otherwise).
			toast('That look had a problem, so the plain one is used.', true);
			useTheme('default', { remember: false });
			return;
		}
	}

	if (!F.data) {
		kids.push(h('p', { class: 'empty', text: 'Looking for what was shared with you…' }));
	} else if (!F.data.workers.length && !projects.length) {
		kids.push(h('p', { class: 'empty', text: 'Nothing is shared with you yet. When the owner shares a worker or a project it shows up here by itself.' }));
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

// --- projects --------------------------------------------------------------------------------------------------
// What the owner put in a project for this person: its tasks - title, status, due date, and whether the task is theirs; never notes, never who else is in it -
// and which of the project's workers are in the list below. Everything is shown as text (textContent), never as markup, whatever the PC sent.

const TASK_STATE = new Map([['doing', 'Doing'], ['blocked', 'Blocked'], ['todo', 'To do'], ['done', 'Done']]);
const MAX_PROJECTS = 8;
const MAX_TASKS = 60;

function sharedProjects(data) {
	return Array.isArray(data.projects) ? data.projects.filter(project => project && typeof project === 'object').slice(0, MAX_PROJECTS) : [];
}

const localDay = () => {
	const date = new Date();
	return `${date.getFullYear()}-${String(date.getMonth() + 1).padStart(2, '0')}-${String(date.getDate()).padStart(2, '0')}`;
};

function projectTask(task, today) {
	const status = TASK_STATE.has(task.status) ? task.status : 'todo';
	const due = typeof task.due === 'string' ? task.due : '';
	const late = status !== 'done' && /^\d{4}-\d{2}-\d{2}$/.test(due) && due < today;

	return h('li', { class: `ptask p-${status}${task.mine === true ? ' mine' : ''}` },
		h('span', { class: 'pst', text: TASK_STATE.get(status) }),
		h('span', { class: 'ptt', text: String(task.title == null ? '' : task.title) }),
		due ? h('span', { class: `pdue${late ? ' late' : ''}`, text: late ? `${due} · late` : due }) : null,
		task.mine === true ? h('span', { class: 'pyou', text: 'yours' }) : null);
}

function projectCard(project, data) {
	const tasks = (Array.isArray(project.tasks) ? project.tasks : []).filter(task => task && typeof task === 'object').slice(0, MAX_TASKS);
	const openTasks = tasks.filter(task => task.status !== 'done');
	const doneTasks = tasks.filter(task => task.status === 'done');
	const yours = openTasks.filter(task => task.mine === true).length;
	const today = localDay();
	const workers = Array.isArray(data.workers) ? data.workers : [];
	const names = (Array.isArray(project.workers) ? project.workers : []).map(id => workers.find(worker => worker.id === id)).filter(Boolean).map(worker => worker.name);

	const sub = [`${Number(project.open) || 0} open`, `${Number(project.done) || 0} done`];

	if (yours) {
		sub.push(`${yours} for you`);
	}

	const card = h('div', { class: 'card proj' },
		h('div', { class: 'pkind', text: 'PROJECT' }),
		h('div', { class: 'name', text: String(project.name == null ? 'Project' : project.name) }),
		h('div', { class: 'sub', text: sub.join(' · ') }));

	if (names.length) {
		card.append(h('div', { class: 'sub', text: `Workers: ${names.join(', ')}` }));
	}

	card.append(openTasks.length
		? h('ul', { class: 'ptasks' }, openTasks.map(task => projectTask(task, today)))
		: h('p', { class: 'sub', text: tasks.length ? 'Nothing left to do.' : 'No tasks yet.' }));

	if (doneTasks.length) {
		const key = `${project.id}:done`;
		const detail = h('details', { open: opened.has(key) }, h('summary', { text: `Done · ${doneTasks.length}` }), h('ul', { class: 'ptasks' }, doneTasks.map(task => projectTask(task, today))));
		detail.addEventListener('toggle', () => { if (detail.open) { opened.add(key); } else { opened.delete(key); } });
		card.append(detail);
	}

	return card;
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
	// The link: /f/<token> (what the owner's PC makes now), or /friend?k=alxg1.<code> or /friend#alxg1.<code> (links made before). The two older ones are
	// taken out of the address bar at once (they hold the token); /f/<token> stays, so reloading it, or a bookmark, opens the page again.
	const pathToken = (/^\/f\/([A-Za-z0-9._-]*)\/?$/.exec(location.pathname) || [])[1];
	const query = new URLSearchParams(location.search);
	const fromQuery = query.get('k') || '';
	const fragment = location.hash;

	if (fromQuery || fragment.length > 1) {
		query.delete('k');
		const rest = query.toString();
		history.replaceState(null, '', location.pathname + (rest ? '?' + rest : ''));
	}

	F.linkError = '';

	try {
		const text = fromQuery || (/alxg1\./.test(fragment) ? decodeURIComponent(fragment) : '');

		if (pathToken !== undefined) {
			if (await accept(parseToken(pathToken))) {
				toast('Link saved on this device.');
			}
		} else if (text) {
			await accept(parseLink(text));
			toast('Link saved on this device.');
		}
	} catch (error) {
		F.linkError = error.message;
	}

	await resume();
}

window.addEventListener('hashchange', () => { if (/alxg1\./.test(location.hash)) { start(); } });

document.addEventListener('visibilitychange', () => {
	if (!document.hidden && A.wake) {
		A.wake();
	}

	if (!document.hidden && F.id && !F.revoked) {
		probeAll(false).catch(() => {});
		wakeUp();
	}
});

// The look this browser remembers, so the first paint is already in it (the relay's word replaces it as soon as it answers).
try {
	const remembered = localStorage.getItem(THEME_STORE);

	if (validThemeId(remembered) && remembered !== 'default') {
		useTheme(remembered, { remember: false });
	}
} catch { /* no storage: the plain look */ }

start().catch(error => view.replaceChildren(h('p', { class: 'empty error', text: error.message })));
