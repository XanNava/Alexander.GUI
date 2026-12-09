'use strict';

// Sharing workers with friends, from the owner's side of the app: the drop-down menu at the top, "share selected" (tick workers, then
// choose who sees them), and the list of friends. Loaded before app.js and only defines functions; they use app.js's helpers (h, api, view, ...)
// when they run.
//
// What happens where: a friend's token is made, revoked and switched to "may answer" in the Relay panel on the PC (never from here: a token
// made over the relay would pass through the relay). Here the owner only chooses which workers each friend can see. Everything a friend sees
// is decided by the PC (PhoneFriends): the worker's name and state, the end of its last output, a TL;DR if one already exists, and its questions.

const menuBtn = document.getElementById('menubtn');
const menuEl = document.getElementById('menu');
const selBar = document.getElementById('selbar');

// While picking workers, app.select is a Map: id -> name of what is ticked (null when not picking). It stays while you move between projects.

// --- the menu at the top ---------------------------------------------------------------------------------

function menuClose() {
	menuEl.hidden = true;
	menuBtn.setAttribute('aria-expanded', 'false');
}

function menuItem(label, work, tone) {
	return h('button', { class: 'item' + (tone ? ' ' + tone : ''), type: 'button', onclick: () => { menuClose(); work(); } }, label);
}

function menuOpen() {
	const items = [];

	if (can('edit')) {
		items.push(
			app.select
				? menuItem('Stop selecting', selectStop)
				: menuItem('Share workers…', selectStart),
			menuItem('Friends', () => { location.hash = '#/f'; }));
	}

	items.push(menuItem(Relay.active ? 'Relay' : 'Security and settings', () => { location.hash = Relay.active ? '#/r' : '#/s'; }));
	menuEl.replaceChildren(...items);
	menuEl.hidden = false;
	menuBtn.setAttribute('aria-expanded', 'true');
}

function menuInit() {
	menuBtn.addEventListener('click', event => {
		event.stopPropagation();

		if (menuEl.hidden) {
			menuOpen();
		} else {
			menuClose();
		}
	});

	document.addEventListener('click', event => { if (!menuEl.hidden && !menuEl.contains(event.target) && event.target !== menuBtn) { menuClose(); } });
	document.addEventListener('keydown', event => { if (event.key === 'Escape' && !menuEl.hidden) { menuClose(); menuBtn.focus(); } });
}

// --- picking workers -------------------------------------------------------------------------------------

function selectStart() {
	app.select = new Map();
	selectBar();

	// Workers are in a project: open the list of projects first when this isn't a list already.
	const here = location.hash.replace(/^#\/?/, '').split('/')[0];

	if (here !== '' && here !== 'p') {
		location.hash = '#/';
	} else {
		route();
	}
}

function selectStop() {
	app.select = null;
	selectBar();
	route();
}

function selectBar() {
	if (!app.select || !app.auth || !app.auth.signedIn) {
		selBar.hidden = true;
		return;
	}

	const count = app.select.size;

	selBar.replaceChildren(
		h('span', { class: 'grow', text: count ? `${count} selected` : 'Tick the workers to share (open a project first)' }),
		h('button', { class: 'btn', type: 'button', onclick: selectStop }, 'Cancel'),
		h('button', { class: 'btn primary', type: 'button', disabled: count === 0, onclick: () => shareSheet().catch(error => toast(error.message, true)) }, 'Share…'));

	selBar.hidden = false;
}

// A worker's row while picking: a tick box instead of a link.
function pickRow(worker, sub) {
	const box = h('input', { type: 'checkbox', checked: app.select.has(worker.id), 'aria-label': `Select ${worker.name}` });

	box.addEventListener('change', () => {
		if (box.checked) {
			app.select.set(worker.id, worker.name);
		} else {
			app.select.delete(worker.id);
		}

		selectBar();
	});

	return h('label', { class: 'row pick' + (worker.parent ? ' child' : '') },
		box,
		h('span', { class: `dot ${worker.state}` }),
		h('span', { class: 'grow' }, h('div', { class: 'name', text: worker.name }), h('div', { class: 'sub', text: sub.join(' · ') })));
}

// "Select all / none" for the workers of the project on screen.
function pickAllRow(workers, repaint) {
	const all = workers.length > 0 && workers.every(worker => app.select.has(worker.id));

	return h('div', { class: 'actions' }, h('button', { class: 'btn', type: 'button', onclick: () => {
		for (const worker of workers) {
			if (all) {
				app.select.delete(worker.id);
			} else {
				app.select.set(worker.id, worker.name);
			}
		}

		selectBar();
		repaint();
	} }, all ? 'Select none' : 'Select all here'));
}

// --- the friends ---------------------------------------------------------------------------------------------

function friendLines(friend) {
	const lines = [];

	if (friend.label && friend.label !== friend.name) {
		lines.push(`Token "${friend.label}" (${friend.id})`);
	} else {
		lines.push(`Token ${friend.id}`);
	}

	lines.push(friend.lastSeen ? `Last used ${ago(friend.lastSeen)} · ${friend.visits} visit${friend.visits === 1 ? '' : 's'}` : 'Never used yet');
	lines.push(`${friend.shares.length} worker${friend.shares.length === 1 ? '' : 's'} shared · ${friend.canPrompt ? 'may answer questions' : 'may only look'}`);
	lines.push(friend.active ? (friend.expires ? `Good until ${friend.expires.slice(0, 10)}` : 'No end date') : 'Run out');
	return lines;
}

async function friendsView(gen) {
	setBar('Friends', '#/', true);
	const holder = h('div', null, h('p', { class: 'empty', text: 'Loading…' }));
	view.replaceChildren(holder);

	const paint = async () => {
		const data = await api('GET', '/v1/friends');

		if (gen !== app.gen) {
			return;
		}

		const rows = [h('p', { class: 'note', text: 'Friends are people you gave a link to. They see only the workers you share with them (Menu → Share workers…). Links are made, switched to "may answer" and revoked in the Relay panel on the PC, not here.' })];

		if (!data.friends.length) {
			rows.push(h('p', { class: 'empty', text: 'No friends yet. In Alexander on the PC: Relay panel → Add a friend.' }));
		}

		for (const friend of data.friends) {
			rows.push(h('div', { class: 'card' },
				h('div', { class: 'name', text: friend.name }),
				friendLines(friend).map(line => h('div', { class: 'sub', text: line })),
				h('div', { class: 'chips' },
					h('span', { class: 'chip ' + (friend.active ? 'running' : 'failed'), text: friend.active ? 'Active' : 'Run out' }),
					friend.canPrompt ? h('span', { class: 'chip warn', text: 'May answer' }) : null)));
		}

		holder.replaceChildren(...rows);
	};

	await paint();
	every(15000, () => paint().catch(() => {}));
}

// The sheet after "Share…": who gets the ticked workers, or stops getting them.
async function shareSheet() {
	const workers = [...app.select.entries()].map(([id, name]) => ({ id, name }));
	const data = await api('GET', '/v1/friends');

	if (!data.friends.length) {
		await sheet(close => [
			h('h3', { text: 'No friends yet' }),
			h('p', { class: 'note', text: 'Make a link for someone first: in Alexander on the PC, Relay panel → Add a friend. Then come back and share these workers with them.' }),
			h('div', { class: 'actions' }, h('button', { class: 'btn primary', type: 'button', onclick: () => close(true) }, 'OK'))
		]);

		return;
	}

	const boxes = data.friends.map(friend => ({ friend, box: h('input', { type: 'checkbox', id: `friend-${friend.id}`, disabled: !friend.active }) }));

	const choice = await sheet(close => [
		h('h3', { text: `${workers.length} worker${workers.length === 1 ? '' : 's'} selected` }),
		h('p', { class: 'note', text: workers.slice(0, 4).map(worker => worker.name).join(', ') + (workers.length > 4 ? ` and ${workers.length - 4} more` : '') }),
		h('p', { class: 'note', text: 'Who sees them? A friend sees each worker\'s name, whether it is running, the end of its last output, a TL;DR if one was already made, and its questions. Look at the output of these workers first: it is shown as it is.' }),
		boxes.map(({ friend, box }) => h('div', { class: 'check' }, box, h('label', { for: box.id, text: `${friend.name}${friend.active ? '' : ' (run out)'}${friend.canPrompt ? ' · may answer' : ''}` }))),
		h('div', { class: 'actions' },
			h('button', { class: 'btn', type: 'button', onclick: () => close(null) }, 'Cancel'),
			h('button', { class: 'btn danger', type: 'button', onclick: () => close('off') }, 'Stop sharing'),
			h('button', { class: 'btn primary', type: 'button', onclick: () => close('on') }, 'Share'))
	]);

	if (choice === null) {
		return;
	}

	const chosen = boxes.filter(({ box }) => box.checked).map(({ friend }) => friend);

	if (!chosen.length) {
		toast('Tick at least one friend.', true);
		return;
	}

	if (choice === 'on') {
		const asked = chosen.filter(friend => friend.canPrompt);

		if (asked.length && await confirmSheet({
			title: 'Some of them may answer',
			lines: [`${asked.map(friend => friend.name).join(', ')} can answer these workers' questions and let them carry on, which runs the worker on your PC with your AI budget.`, 'Workers that may change files outside their folders never start from a friend.'],
			ok: 'Share anyway'
		}) === null) {
			return;
		}
	}

	try {
		const result = await api('POST', '/v1/shares', { friends: chosen.map(friend => friend.id), workers: workers.map(worker => worker.id), on: choice === 'on' });
		toast(choice === 'on' ? `Shared with ${chosen.length} friend${chosen.length === 1 ? '' : 's'}${result.changed === 0 ? ' (they already had these)' : ''}.` : 'Stopped sharing.');
		app.select = null;
		selectBar();
		route();
	} catch (error) {
		toast(error.message, true);
	}
}
