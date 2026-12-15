// Tests of the friend page's project cards (sharedProjects, projectCard, and render with projects). Made-up data: nothing here is real.
// Result: the text of <pre id="out"> ends in "RESULT: n passed, m failed" - Run-Tests.ps1 reads it.
(async () => {
	const out = document.getElementById('out');
	const lines = [];
	let pass = 0;
	let fail = 0;

	const check = (name, ok, detail) => {
		if (ok) { pass++; lines.push('  ok   ' + name); } else { fail++; lines.push('  FAIL ' + name + (detail ? '  ' + detail : '')); }
		out.textContent = lines.join('\n') + '\n(running...)';
	};

	// Let friend.js finish starting (it finds no saved link here and draws its own page).
	await new Promise(resolve => setTimeout(resolve, 600));

	const worker = (id, name) => ({ id, name, state: 'idle', questions: [] });
	const task = (title, status, extra = {}) => ({ title, status, due: null, mine: false, ...extra });
	const data = { v: 1, workers: [worker('w1', 'Nightly build'), worker('w2', 'Cleaner')], canPrompt: false };

	// --- sharedProjects -----------------------------------------------------------------------------------------
	check('no projects member is no projects', sharedProjects({ workers: [] }).length === 0);
	check('a projects member that is not a list is no projects', sharedProjects({ projects: 'nope' }).length === 0 && sharedProjects({ projects: { a: 1 } }).length === 0);
	check('empty and odd entries are skipped', sharedProjects({ projects: [null, 5, 'x', { name: 'ok' }] }).length === 1);
	check('no more than the cap are shown', sharedProjects({ projects: Array.from({ length: 30 }, (_, i) => ({ name: 'p' + i })) }).length === MAX_PROJECTS);

	// --- one card --------------------------------------------------------------------------------------------------
	const project = {
		id: 'p1', name: 'Website', open: 2, done: 1, workers: ['w2', 'nobody-has-this', 'w1'],
		tasks: [task('Doing it', 'doing', { mine: true }), task('Waiting', 'blocked', { due: '2000-01-01' }), task('Old one', 'done', { due: '2000-01-01' })]
	};

	const card = projectCard(project, data);
	check('the card says it is a project and names it', card.querySelector('.pkind').textContent === 'PROJECT' && card.querySelector('.name').textContent === 'Website');
	check('the counts and the tasks that are yours show', card.querySelector('.sub').textContent === '2 open · 1 done · 1 for you', card.querySelector('.sub').textContent);
	check('its workers show by name, in the order given, and an id nobody has is left out', [...card.querySelectorAll('.sub')].some(el => el.textContent === 'Workers: Cleaner, Nightly build'));
	check('open tasks are listed, done ones are folded away', card.querySelectorAll(':scope > ul.ptasks > li').length === 2 && card.querySelectorAll('details li').length === 1 && card.querySelector('details summary').textContent === 'Done · 1');
	check('a task that is yours says so, one that is not does not', card.querySelectorAll('.pyou').length === 1 && card.querySelector('li.mine .ptt').textContent === 'Doing it');
	check('an open task past its date is late, a done one never is', card.querySelectorAll('.pdue.late').length === 1 && card.querySelector('details .pdue').textContent === '2000-01-01');
	check('statuses are named', [...card.querySelectorAll('.pst')].map(el => el.textContent).join(',') === 'Doing,Blocked,Done');

	// --- what the PC sends is only ever text -------------------------------------------------------------------------
	const hostile = projectCard({
		id: 'p2', name: '<img src=x onerror="window.pwned=1">', open: 1, done: 0, workers: [],
		tasks: [task('<script>window.pwned=2</script>', 'todo" onclick="window.pwned=3', { due: '<b>soon</b>', mine: 'true' })]
	}, data);

	check('markup in a name or title is shown as it is, not built', !hostile.querySelector('img, script, b') && hostile.querySelector('.name').textContent.startsWith('<img') && hostile.querySelector('.ptt').textContent.startsWith('<script>'));
	check('a status that is not one of ours becomes "To do" and brings no class or attribute along', hostile.querySelector('li').className === 'ptask p-todo' && !hostile.querySelector('li').hasAttribute('onclick') && hostile.querySelector('.pst').textContent === 'To do');
	check('"mine" counts only when it is exactly true', hostile.querySelectorAll('.pyou').length === 0 && !hostile.querySelector('.sub').textContent.includes('for you'));
	check('a due date that is not a date is shown but never late', hostile.querySelector('.pdue').textContent === '<b>soon</b>' && !hostile.querySelector('.pdue').classList.contains('late'));
	check('nothing was run', window.pwned === undefined);

	// --- odd payloads do not break it -----------------------------------------------------------------------------------
	check('a project with no tasks says so', projectCard({ id: 'p3', name: 'Empty' }, data).textContent.includes('No tasks yet.'));
	check('a project with only done tasks says nothing is left', projectCard({ id: 'p4', name: 'Done', tasks: [task('x', 'done')] }, data).textContent.includes('Nothing left to do.'));
	check('a project with no name still has a card', projectCard({ id: 'p5' }, data).querySelector('.name').textContent === 'Project');
	check('tasks past the cap are not drawn', projectCard({ id: 'p6', name: 'Big', tasks: Array.from({ length: 200 }, (_, i) => task('t' + i, 'todo')) }, data).querySelectorAll('li').length === MAX_TASKS);
	check('tasks that are not objects are skipped', projectCard({ id: 'p7', name: 'Odd', tasks: [null, 3, 'a', task('real', 'todo')] }, data).querySelectorAll('li').length === 1);

	// --- the page: render() -----------------------------------------------------------------------------------------------
	const view = document.getElementById('view');
	F.id = 'abcd1234';
	F.revoked = false;
	F.name = 'Zed';
	F.linkError = '';

	F.data = { v: 1, workers: [], projects: [project] };
	render();
	check('a project alone is shown, and the "nothing shared" line is not', view.querySelectorAll('.proj').length === 1 && !view.textContent.includes('Nothing is shared'));

	F.data = { v: 1, workers: [worker('w1', 'Nightly build')], projects: [project] };
	render();
	check('projects come before the workers', (() => { const all = [...view.querySelectorAll('.card')]; return all.length === 2 && all[0].classList.contains('proj') && !all[1].classList.contains('proj'); })());

	F.data = { v: 1, workers: [worker('w1', 'Nightly build')] };
	render();
	check('workers alone look as they always did', view.querySelectorAll('.proj').length === 0 && view.querySelectorAll('.card').length === 1);

	F.data = { v: 1, workers: [] };
	render();
	check('nothing at all still says nothing is shared', view.textContent.includes('Nothing is shared with you yet'));

	lines.push(`RESULT: ${pass} passed, ${fail} failed`);
	out.textContent = lines.join('\n');
})().catch(error => { document.getElementById('out').textContent = 'RESULT: 0 passed, 1 failed\n  FAIL the test page itself broke: ' + error.message; });
