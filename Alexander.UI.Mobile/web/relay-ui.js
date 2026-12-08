'use strict';

// The two screens of relay mode: pairing this phone, and where the relays stand. Loaded before app.js and only defines functions;
// they use app.js's helpers (h, setBar, view, ...) when they run.

function relayPairView() {
	setBar('Pair this phone', null, false);
	const code = h('textarea', { 'aria-label': 'Pairing code', placeholder: 'alxp1.…', rows: 5, autocapitalize: 'off', autocomplete: 'off', spellcheck: 'false' });
	const note = h('p', { class: 'note error', role: 'alert', text: Relay.pairError || (Relay.allRejected ? "This phone's pairing was turned off at the PC (or the PC's relay settings were reset). Pair it again." : '') });

	const form = h('form', { class: 'card' },
		h('p', { class: 'note', text: 'On the PC, open the Relay panel in Alexander and choose "Copy pairing code" (or run Tools\\Relay.ps1 pair). Paste it here.' }),
		h('p', { class: 'note', text: 'The code holds this phone\'s keys and its signing secret: keep it to yourself. If it ever leaks, "New signing secret" in the Relay panel turns every paired phone off.' }),
		h('label', { text: 'Pairing code' }), code,
		note,
		h('div', { class: 'actions' }, h('button', { class: 'btn primary', type: 'submit' }, 'Pair')));

	form.addEventListener('submit', async event => {
		event.preventDefault();
		note.textContent = '';

		try {
			await Relay.pair(code.value);
			code.value = '';
			location.hash = '#/';
			route();
		} catch (error) {
			note.textContent = error.message;
		}
	});

	view.replaceChildren(form, h('p', { class: 'note', text: Relay.servedBy ? `This page comes from the relay "${Relay.servedBy}".` : '' }));
}

const RELAY_METER = {
	requests: ['Requests', value => Math.round(value).toLocaleString()],
	bytesOut: ['Data sent', value => value >= 1e9 ? `${(value / 1e9).toFixed(2)} GB` : `${(value / 1e6).toFixed(1)} MB`],
	cpuSeconds: ['CPU time', value => value >= 3600 ? `${(value / 3600).toFixed(1)} h` : `${Math.round(value / 60)} min`],
	awakeSeconds: ['Awake time', value => value >= 3600 ? `${(value / 3600).toFixed(1)} h` : `${Math.round(value / 60)} min`]
};

const RELAY_STATE = {
	ok: ['OK', 'running'], near: ['Near its limit', 'waiting'], over: ['At its limit', 'failed'],
	down: ["Can't be reached", 'failed'], rejected: ['Key turned off', 'failed'], unknown: ['Not checked yet', '']
};

async function relayStatusView(gen) {
	setBar('Relay', '#/', false);
	const holder = h('div');
	view.replaceChildren(holder);

	const paint = () => {
		if (gen !== app.gen) {
			return;
		}

		const snap = Relay.snapshot();
		const cards = snap.targets.map(target => relayTargetCard(target, snap));
		const through = snap.targets.find(target => target.active);

		holder.replaceChildren(
			h('div', { class: 'card' },
				h('div', { class: 'name', text: !through ? 'Looking for the PC…' : snap.anyAgent ? `Through ${through.name}` : "The PC isn't connected" }),
				h('div', { class: 'sub', text: snap.anyAgent ? 'Commands go to the PC by the relay it is connected to.' : 'Alexander is off, asleep or offline, or its Relay switch is off. What you see is the last thing it sent.' }),
				snap.notice ? h('div', { class: 'sub', text: snap.notice }) : null),
			...cards,
			h('div', { class: 'card' },
				h('div', { class: 'name', text: 'This phone' }),
				h('p', { class: 'note', text: 'A relay can see what this app shows (project and worker names, their state). It can\'t make a command up: each one is signed here with a secret the relays never get, and the PC checks it.' }),
				h('div', { class: 'actions' },
					h('button', { class: 'btn', type: 'button', onclick: () => { Relay.probeAll().then(paint); toast('Checking…'); } }, 'Check now'),
					h('button', { class: 'btn danger', type: 'button', onclick: forget }, 'Forget pairing'))));
	};

	const forget = async () => {
		const answer = await confirmSheet({
			title: 'Forget this pairing?',
			lines: ['This phone stops working with the PC until it is paired again. The keys stay valid at the PC: turn them off in the Relay panel if the phone is lost.'],
			ok: 'Forget'
		});

		if (answer !== null) {
			await Relay.forget();
			location.hash = '#/';
			route();
		}
	};

	Relay.probeAll().then(paint);
	paint();
	every(3000, paint);
}

function relayTargetCard(target, snap) {
	const [label, tone] = RELAY_STATE[target.state] || RELAY_STATE.unknown;
	const lines = [];

	// Not said for a relay that can't be reached: what it last told us is old news.
	if (target.state === 'down' || target.state === 'rejected') {
		// (the error line below says what is wrong)
	} else if (target.agent === true) {
		lines.push('The PC is connected here' + (target.agentAge != null && target.agentAge > 5 ? ` (seen ${target.agentAge} s ago)` : '') + '.');
	} else if (target.agent === false) {
		lines.push("The PC isn't connected here.");
	}

	if (target.handoff && target.handoff.to && target.handoff.to.length) {
		lines.push(`The PC moved on: ${target.handoff.to.map(url => new URL(url).host).join(', ')}${target.handoff.reason ? ` (${target.handoff.reason})` : ''}.`);
	}

	if (target.error) {
		lines.push(`${target.error}${target.retryAt > Date.now() ? `; trying again ${new Date(target.retryAt).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}` : ''}.`);
	}

	if (target.resetAt && (target.state === 'over' || target.state === 'near')) {
		lines.push(`Limits start over ${new Date(target.resetAt).toLocaleDateString([], { month: 'short', day: 'numeric' })}.`);
	}

	const meters = target.meters.filter(meter => meter.limit > 0 && RELAY_METER[meter.name]).map(meter => {
		const [name, show] = RELAY_METER[meter.name];

		return h('div', null,
			h('div', { class: 'sub', text: `${name}: ${show(meter.used)} of ${show(meter.limit)}${target.period ? ` this ${target.period}` : ''}` }),
			h('progress', { max: 100, value: Math.min(100, meter.percent) }));
	});

	return h('div', { class: 'card' },
		h('div', { class: 'name', text: target.name }),
		h('div', { class: 'sub', text: target.host }),
		h('div', { class: 'chips' },
			h('span', { class: 'chip' + (tone ? ' ' + tone : ''), text: label }),
			target.active ? h('span', { class: 'chip running', text: 'In use' }) : null,
			snap.pinned === target.name ? h('span', { class: 'chip warn', text: 'Chosen by you' }) : null),
		lines.map(line => h('div', { class: 'sub', text: line })),
		meters,
		h('div', { class: 'actions' },
			snap.pinned === target.name
				? h('button', { class: 'btn', type: 'button', onclick: () => Relay.unpin() }, 'Choose automatically')
				: !target.active && target.state !== 'rejected' ? h('button', { class: 'btn', type: 'button', onclick: () => Relay.pin(target.name) }, 'Use this one') : null));
}
