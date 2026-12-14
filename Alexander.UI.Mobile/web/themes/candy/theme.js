'use strict';

// The Candy theme of the friend page: a bag of candy. Every worker that was shared with the friend is one candy (drawn from the worker's name
// by candy.js, so it is the same candy everywhere, also as the worker's icon in Alexander itself).
//   bag    a bag, with a few candies peeking out; tapping it ...
//   grid   ... lifts it to the top of the screen and a grid of candies appears below it; tapping a candy ...
//   worker ... opens the normal worker page (the page's own card, not redrawn here) with the candy at the top. "Back" returns to the grid.
// This file only decides what is drawn: what the friend may do, see or send is the page's and, above all, the relay's and the PC's.
// Everything comes from the page as text (textContent), never as markup. No inline script or style (the relay's policy forbids both): looks are
// in theme.css, the few dynamic values go through the style object.
(function () {
	const base = (document.currentScript && document.currentScript.src ? document.currentScript.src : '').replace(/[^/?#]*([?#].*)?$/, '');

	let stage = 'bag';          // 'bag' | 'grid' | 'worker'
	let picked = '';            // the worker shown in the 'worker' stage
	let app = null;
	const tiles = new Map();    // worker id -> its candy button (kept between redraws, so a poll never replays an animation)

	function openQuestions(worker) {
		return (worker.questions || []).filter(question => !question.answer).length;
	}

	// Puts the stage on the page, remembering the one it came from (the CSS holds the candies back only while they follow the bag).
	function show(next) {
		if (app && app.dataset.stage !== next) {
			app.dataset.from = app.dataset.stage || '';
			app.dataset.stage = next;
		}
	}

	function go(next, ctx) {
		if (stage !== next) {
			stage = next;
			show(next);
			ctx.rerender();
			window.scrollTo(0, 0);
		}
	}

	function build(ctx) {
		const h = ctx.h;
		const bag = h('button', { class: 'cn-bag', type: 'button', 'aria-label': 'Open the bag of candy' },
			h('span', { class: 'cn-sway' },
				h('span', { class: 'cn-peek' }),
				h('span', { class: 'cn-ruffle' }),
				h('span', { class: 'cn-body' }, h('span', { class: 'cn-label', text: 'Candy' }), h('span', { class: 'cn-shine' })),
				h('span', { class: 'cn-tie' })));

		bag.addEventListener('click', () => {
			if (stage === 'bag') {
				if (ctx.workers.length) {
					go('grid', ctx);
				} else {
					// An empty bag only wobbles (the hint below says why).
					bag.classList.remove('wobble');
					void bag.offsetWidth;
					bag.classList.add('wobble');
				}
			} else {
				go('bag', ctx);
			}
		});

		app = h('div', { class: 'candy-app', 'data-stage': stage },
			h('div', { class: 'cn-lead' }),
			h('div', { class: 'cn-top' }, bag),
			h('div', { class: 'cn-hintbox' }, h('div', { class: 'cn-hintin' }, h('p', { class: 'cn-hint' }))),
			h('div', { class: 'cn-grid', role: 'list' }),
			h('div', { class: 'cn-fresh sub' }),
			h('div', { class: 'cn-detail' }));
	}

	// The candies peeking out of the bag: the first three, redrawn only when they change.
	function peek(ctx) {
		const holder = app.querySelector('.cn-peek');
		const names = ctx.workers.slice(0, 3).map(worker => worker.name);
		const key = names.join('\n');

		if (holder.dataset.key !== key) {
			holder.dataset.key = key;
			holder.replaceChildren(...names.map((name, index) => {
				const slot = ctx.h('span', { class: `cn-slot s${index}` });
				slot.append(window.Candy.make(name, 76));
				return slot;
			}));
		}
	}

	function tile(ctx, worker, index) {
		let button = tiles.get(worker.id);

		if (!button) {
			button = ctx.h('button', { class: 'cn-candy', type: 'button', role: 'listitem' },
				ctx.h('span', { class: 'cn-art' }),
				ctx.h('span', { class: 'cn-name' }),
				ctx.h('span', { class: 'cn-badge', hidden: true }));
			button.dataset.name = '';
			button.addEventListener('click', () => {
				picked = button.dataset.id;
				go('worker', ctx);
			});
			tiles.set(worker.id, button);
		}

		button.dataset.id = worker.id;

		// The picture is drawn again only when the name changes (the seed), not on every poll.
		if (button.dataset.name !== worker.name) {
			button.dataset.name = worker.name;
			button.querySelector('.cn-art').replaceChildren(window.Candy.make(worker.name, 88));
			button.querySelector('.cn-name').textContent = worker.name;
		}

		const questions = openQuestions(worker);
		const badge = button.querySelector('.cn-badge');
		badge.hidden = questions === 0;
		badge.textContent = questions ? String(questions) : '';
		button.className = `cn-candy st-${String(worker.state || '').replace(/[^a-z-]/g, '')}${worker.state === 'running' ? ' running' : ''}`;
		button.setAttribute('aria-label', `${worker.name}: ${ctx.state[worker.state] || worker.state}${questions ? `, ${questions} question${questions === 1 ? '' : 's'} waiting` : ''}`);
		button.style.setProperty('--i', String(Math.min(index, 24)));
		return button;
	}

	function render(ctx) {
		if (!app || !ctx.root.contains(app)) {
			tiles.clear();
			build(ctx);
			ctx.root.replaceChildren(app);
		}

		const workers = ctx.workers;

		// The worker being looked at was un-shared: back to the grid.
		if (stage === 'worker' && !workers.some(worker => worker.id === picked)) {
			stage = workers.length ? 'grid' : 'bag';
		}

		if (stage === 'grid' && !workers.length) {
			stage = 'bag';
		}

		show(stage);
		app.querySelector('.cn-lead').replaceChildren(...ctx.lead);
		app.querySelector('.cn-bag').classList.toggle('empty', workers.length === 0);
		peek(ctx);

		app.querySelector('.cn-hint').textContent = workers.length
			? `${workers.length} ${workers.length === 1 ? 'candy' : 'candies'} in the bag. Tap it!`
			: 'Nothing is shared with you yet. When the owner shares a worker, a candy shows up in the bag.';

		const grid = app.querySelector('.cn-grid');
		const seen = new Set();
		const wanted = workers.map((worker, index) => { seen.add(worker.id); return tile(ctx, worker, index); });

		for (const [id, button] of tiles) {
			if (!seen.has(id)) {
				button.remove();
				tiles.delete(id);
			}
		}

		// Keep the order of the page's list, moving only what is out of place.
		wanted.forEach((button, index) => { if (grid.children[index] !== button) { grid.insertBefore(button, grid.children[index] || null); } });
		app.querySelector('.cn-fresh').textContent = stage === 'grid' ? ctx.fresh : '';

		const detail = app.querySelector('.cn-detail');

		if (stage === 'worker') {
			const worker = workers.find(item => item.id === picked);
			const back = ctx.h('button', { class: 'btn', type: 'button' }, '← Candies');
			back.addEventListener('click', () => go('grid', ctx));
			const art = ctx.h('div', { class: 'cn-icon' });
			art.append(window.Candy.make(worker.name, 112));
			detail.replaceChildren(ctx.h('div', { class: 'cn-head' }, back, art), ctx.card(worker));
		} else if (detail.firstChild) {
			detail.replaceChildren();
		}
	}

	// If the generator can't be had, the page still shows the shared workers (plain), never a blank screen.
	function plain(ctx) {
		ctx.root.replaceChildren(...ctx.lead, ...ctx.workers.map(worker => ctx.card(worker)));
	}

	function ready(impl) {
		window.FriendThemes.register('candy', impl);
	}

	if (window.Candy) {
		ready({ render });
	} else {
		const script = document.createElement('script');
		script.src = base + 'candy.js';
		script.addEventListener('load', () => ready(window.Candy ? { render } : { render: plain }));
		script.addEventListener('error', () => ready({ render: plain }));
		document.head.append(script);
	}
})();
