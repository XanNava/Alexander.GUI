// Tests of the friend page's link handling (parseLink, linkText, and the paste box). Made-up identities: none of this is a real key.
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

	const b64u = text => btoa(String.fromCharCode(...new TextEncoder().encode(text))).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
	const sign = 'S'.repeat(43);

	const code = (extra = {}) => b64u(JSON.stringify({
		v: 1, id: 'abcd1234', key: 'alxr_abcd1234_' + 'k'.repeat(43), sign, targets: [{ name: 'test', url: 'http://127.0.0.1:47999' }], ...extra
	}));

	const rejects = fn => { try { fn(); return ''; } catch (error) { return error.message; } };

	// --- parseLink / linkText -----------------------------------------------------------------------------------
	const whole = 'https://relay.example.com/friend#alxg1.' + code();
	check('the whole link is accepted', parseLink(linkText(whole)).id === 'abcd1234');
	check('just the code after alxg1. is accepted', parseLink(linkText(code())).id === 'abcd1234');
	check('the code with alxg1. in front is accepted', parseLink(linkText('alxg1.' + code())).id === 'abcd1234');
	check('words around the link are fine', parseLink(linkText('Hi! Here you go: ' + whole + ' (it works for a month)')).targets.length === 1);
	check('words before a bare alxg1. code are fine', parseLink(linkText('code: alxg1.' + code() + '.')).id === 'abcd1234');
	check('a bare code with spaces or line breaks in it (a chat app wrapped it) is put back together', parseLink(linkText(code().replace(/(.{60})/g, '$1\n  '))).id === 'abcd1234');
	check('blank space around it is ignored', parseLink(linkText('\n\t ' + code() + ' \n')).key.startsWith('alxr_abcd1234_'));
	check('the identity comes through whole', (() => { const l = parseLink(linkText(whole)); return l.sign === sign && l.key === 'alxr_abcd1234_' + 'k'.repeat(43) && l.targets[0].url === 'http://127.0.0.1:47999'; })());

	const junk = ['', '   ', 'hello', 'https://relay.example.com/friend', 'alxg1.', 'alxg1.!!!', 'x'.repeat(30), 'a b c d e f'];
	check('junk is rejected with the page\'s own message', junk.every(text => /isn't the link|damaged|newer version/.test(rejects(() => parseLink(linkText(text))))), junk.map(text => rejects(() => parseLink(linkText(text)))).join(' | '));
	check('what is rejected says nothing of what was pasted', !rejects(() => parseLink(linkText('SECRET-WORDS-123'))).includes('SECRET'));
	check('a code that is not JSON is called damaged', /damaged/.test(rejects(() => parseLink(linkText('alxg1.' + b64u('not json at all'))))));
	check('a link from a newer version is refused', rejects(() => parseLink(linkText('alxg1.' + code({ v: 2 })))) !== '');
	check('an identity that does not match its key is refused', rejects(() => parseLink(linkText('alxg1.' + code({ id: 'zzzz9999' })))) !== '');
	check('a short signing secret is refused', rejects(() => parseLink(linkText('alxg1.' + code({ sign: 'short' })))) !== '');
	check('a target that is not an address is refused', rejects(() => parseLink(linkText('alxg1.' + code({ targets: [{ name: 'x', url: 'javascript:alert(1)' }] })))) !== '');

	// --- the page with no link: nothing to type, only what to do ---------------------------------------------------------
	await new Promise(resolve => setTimeout(resolve, 300));
	localStorage.removeItem('alx.friend.v1');
	await forget();

	const view = document.getElementById('view');
	const foot = document.getElementById('foot');
	const problem = () => document.querySelector('#view .note.error');
	const settle = () => new Promise(resolve => setTimeout(resolve, 400));
	const here = location.pathname;
	const open = async search => { history.replaceState(null, '', here + search); await start(); await settle(); };
	const openPath = async path => { history.replaceState(null, '', path); await start(); await settle(); };
	const toastText = () => document.getElementById('toast').textContent;
	const buttonNamed = pattern => [...view.querySelectorAll('button')].find(item => pattern.test(item.textContent));

	check('with no link saved the card says to open the link', /Open your link/.test(view.textContent) && /opening it is all it takes/.test(view.textContent));
	check('there is no box to paste into and no button for it', !view.querySelector('input[type=text]') && !document.getElementById('friend-paste') && !buttonNamed(/Use this link/));
	check('the page never speaks of a code', !/\bcode\b/i.test(view.textContent), view.textContent);
	check('and no red error for that', !problem());
	check('the line about the owner seeing the address is not shown while no link is in use', !foot || foot.hidden);

	// --- a link the owner turned off (or replaced by a new one): opening the new one replaces it ----------------------------
	await accept(parseLink(linkText('alxg1.' + code())));
	await resume();
	check('with a link in use the page says the owner can see the address it is used from', !foot || (!foot.hidden && /from which address/.test(foot.textContent)));
	F.revoked = true;
	render();
	check('a turned-off link says so and says a new one may be why', /This link was turned off/.test(view.textContent) && /made you a new one/.test(view.textContent));
	check('it says to open the new link from their message, and has no box', /open it from their message/.test(view.textContent) && !view.querySelector('input'));
	check('and the way to forget it', !!buttonNamed(/Forget it here/));
	check('the line about the address is hidden there', !foot || foot.hidden);

	await open('?k=alxg1.' + code({ id: 'wxyz5678', key: 'alxr_wxyz5678_' + 'n'.repeat(43) }));
	check('opening the new link replaces the old one and the card is gone', F.id === 'wxyz5678' && F.revoked === false && JSON.parse(localStorage.getItem('alx.friend.v1')).id === 'wxyz5678');
	check('the page is not left saying it was turned off', !/This link was turned off/.test(view.textContent));
	await forget();
	localStorage.removeItem('alx.friend.v1');

	// --- an address the owner turned away ------------------------------------------------------------------------------
	check('the relay\'s "blocked" answer is its own kind of answer', classify({ status: 403, json: { error: 'blocked' } }) === 'blocked');
	check('another 403 is what it always was', classify({ status: 403, json: { error: "this key can't do that" } }) === 'ok');
	check('a turned-off link is still its own kind', classify({ status: 401, json: { error: 'unauthorized' } }) === 'rejected');

	await accept(parseLink(linkText('alxg1.' + code())));
	await resume();
	note(F.targets[0], 'blocked', { status: 403 });
	check('a blocked answer puts the relay out of use, like a turned-off link', F.targets[0].rejected === true && F.targets[0].blocked === true);
	turnedOff();
	check('and the page says the device was turned off, not the link', F.blocked === true && /This device was turned off/.test(view.textContent) && !/This link was turned off/.test(view.textContent), view.textContent);
	check('it says it may work on another network, and offers Try again', /another network/.test(view.textContent) && !!buttonNamed(/Try again/));
	check('and has no way to forget the link or paste a new one', !buttonNamed(/Forget it here/) && !view.querySelector('input'));
	buttonNamed(/Try again/).click();
	await settle();
	check('Try again starts afresh: not blocked until the relay says so again', F.blocked === false && F.revoked === false && F.id === 'abcd1234');
	await forget();
	localStorage.removeItem('alx.friend.v1');

	// --- opening with a #fragment still works (links made before the code moved into the address) ---------------------
	location.hash = '#alxg1.' + code();
	await new Promise(resolve => setTimeout(resolve, 800));
	check('opening a #fragment link still saves it and takes the fragment out of the address bar', F.id === 'abcd1234' && location.hash === '');
	await forget();
	localStorage.removeItem('alx.friend.v1');

	// --- the code in the address: /friend?k=alxg1.<code> (what the owner's PC makes now) -------------------------------

	await open('?k=alxg1.' + code());
	check('opening a ?k= link saves it', F.id === 'abcd1234' && JSON.parse(localStorage.getItem('alx.friend.v1')).key === 'alxr_abcd1234_' + 'k'.repeat(43));
	check('and takes the code out of the address bar at once', location.search === '' && !location.href.includes('alxg1'));
	check('the toast says it was saved, and there is no error card', /Link saved on this device/.test(toastText()) && !F.linkError);
	check('the signing secret came along', JSON.parse(localStorage.getItem('alx.friend.v1')).weak === sign || F.canSign === false || F.signKey !== null);
	await forget();
	localStorage.removeItem('alx.friend.v1');

	await open('?x=1&k=alxg1.' + code() + '&y=2');
	check('other parameters in the address are left alone, only the key goes', F.id === 'abcd1234' && location.search === '?x=1&y=2');
	await forget();
	localStorage.removeItem('alx.friend.v1');

	await open('?k=alxg1.' + code({ id: 'qrst9012', key: 'alxr_qrst9012_' + 'm'.repeat(43) }) + '#alxg1.' + code());
	check('a link with both takes the one in the address', F.id === 'qrst9012');
	await forget();
	localStorage.removeItem('alx.friend.v1');

	await open('?k=alxg1.' + code().slice(0, 40));
	check('a ?k= link that was cut short says so in the page\'s own words, saves nothing', F.id === '' && /damaged|newer version/.test(document.getElementById('view').textContent) && !localStorage.getItem('alx.friend.v1') && location.search === '');

	await open('?k=hello');
	check('a ?k= that is not a link is refused the same way, without repeating it', F.id === '' && /isn't the link/.test(document.getElementById('view').textContent) && !document.getElementById('view').textContent.includes('hello'));

	await open('?k=');
	check('an empty ?k= is just the plain page', F.id === '' && !F.linkError);

	// With a link saved, opening the page with a broken ?k= keeps the saved one and says the new one didn't work.
	await open('?k=alxg1.' + code());
	await open('?k=alxg1.' + code().slice(0, 40));
	check('a broken ?k= does not throw away the link already saved', F.id === 'abcd1234' && /didn't work/.test(document.getElementById('view').textContent));
	await forget();
	localStorage.removeItem('alx.friend.v1');
	history.replaceState(null, '', here);

	// --- /f/<token>: the link the owner's PC makes now ----------------------------------------------------------------------
	const secret = 'k'.repeat(43);
	const token = `abcd1234.${secret}.${sign}`;
	const stored = () => JSON.parse(localStorage.getItem('alx.friend.v1'));

	check('a token is 96 characters, as the page says', token.length === 96 && TOKEN_LENGTH === 96, String(token.length));
	check('a token gives the identity, the key and the signing secret, and the relay it was opened from', (() => { const l = parseToken(token); return l.id === 'abcd1234' && l.key === 'alxr_abcd1234_' + secret && l.sign === sign && l.targets.length === 1 && l.targets[0].url === location.origin; })());

	await openPath('/f/' + token);
	check('opening a /f/ link saves it', F.id === 'abcd1234' && stored().key === 'alxr_abcd1234_' + secret && stored().targets[0].url === location.origin);
	check('the link stays in the address, so a reload or a bookmark opens it again', location.pathname === '/f/' + token);
	check('the toast says it was saved, and there is no error card', /Link saved on this device/.test(toastText()) && !F.linkError);
	check('the signing secret came along', stored().weak === sign || F.canSign === false || F.signKey !== null);
	check('the page itself shows nothing of the token', !view.textContent.includes(secret) && !view.textContent.includes('abcd1234.'));

	document.getElementById('toast').textContent = '';
	await start();
	await settle();
	check('opening the same link again says nothing: it was saved already', toastText() === '' && F.id === 'abcd1234');

	await forget();
	localStorage.removeItem('alx.friend.v1');
	check('(the browser wiped what it keeps)', F.id === '' && !localStorage.getItem('alx.friend.v1'));
	await start();
	await settle();
	check('reloading the same address brings the link back: nothing to find or paste', F.id === 'abcd1234' && stored().id === 'abcd1234');
	await forget();
	localStorage.removeItem('alx.friend.v1');

	await openPath('/f/' + token.slice(0, 30));
	const cut = view.textContent;
	check('a link cut short says how much of it arrived, in the page\'s own words, and saves nothing', F.id === '' && /cut short: 30 of its 96 characters arrived/.test(cut) && !localStorage.getItem('alx.friend.v1'), cut);
	check('and does not repeat what arrived', !cut.includes(token.slice(0, 12)));

	await openPath('/f/' + 'x'.repeat(96));
	check('a token of the right length that is not one is called damaged', F.id === '' && /damaged/.test(view.textContent) && !view.textContent.includes('xxxxxxxx'));

	await openPath('/f/' + `ab.${secret}.${sign}`);
	check('a token with a bad id is refused', F.id === '' && /damaged|cut short/.test(view.textContent));
	await openPath('/f/' + `abcd1234.${secret}.${sign}.extra`);
	check('a token with a part too many is refused', F.id === '' && /damaged|cut short/.test(view.textContent));
	await openPath('/f/' + `abcd1234.${secret}.${'S'.repeat(42)}`);
	check('a token with a short signing secret is refused', F.id === '' && /damaged|cut short/.test(view.textContent));

	await openPath('/f/' + `qrst9012.${'m'.repeat(43)}.${sign}` + '?k=alxg1.' + code());
	check('when both are there the one in the path wins, and the ?k= is taken out of the address', F.id === 'qrst9012' && location.search === '');
	await forget();
	localStorage.removeItem('alx.friend.v1');

	await openPath('/f/' + token);
	await openPath('/f/' + token.slice(0, 30));
	check('a broken /f/ link does not throw away the link already saved', F.id === 'abcd1234' && /didn't work/.test(view.textContent) && stored().id === 'abcd1234');
	await forget();
	localStorage.removeItem('alx.friend.v1');

	await openPath('/f/ab%20cd');
	check('an address under /f/ with odd characters is just the plain page', F.id === '' && !F.linkError);
	await openPath('/friend');
	check('the plain /friend address with nothing saved is the plain page too', F.id === '' && !F.linkError && /Open your link/.test(view.textContent));
	history.replaceState(null, '', here);

	lines.push(`RESULT: ${pass} passed, ${fail} failed`);
	out.textContent = lines.join('\n');
})().catch(error => { document.getElementById('out').textContent = 'RESULT: 0 passed, 1 failed\n  FAIL the test page itself broke: ' + error.message; });
