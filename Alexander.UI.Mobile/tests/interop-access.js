// What the PC (System.Security.Cryptography) sealed, opened by the page (WebCrypto): ECDH P-256, HKDF-SHA256 (salt = request id), AES-256-GCM (extra data = request id).
// The vector (a made-up key pair, a made-up link, the PC's bundle and safety code) comes from the agent harness. Result: "RESULT: n passed, m failed".
window.addEventListener('load', async () => {
	const out = document.getElementById('out');
	const lines = [];
	let pass = 0;
	let fail = 0;

	const check = (name, ok, detail) => {
		if (ok) { pass++; lines.push('  ok   ' + name); } else { fail++; lines.push('  FAIL ' + name + (detail ? '  ' + detail : '')); }
		out.textContent = lines.join('\n') + '\n(running...)';
	};

	const idb = (mode, work) => new Promise((resolve, reject) => {
		const open = indexedDB.open('alexander-friend', 1);
		open.onupgradeneeded = () => open.result.createObjectStore('k');
		open.onerror = () => reject(open.error);
		open.onsuccess = () => {
			const tx = open.result.transaction('k', mode);
			const request = work(tx.objectStore('k'));
			tx.oncomplete = () => { open.result.close(); resolve(request && request.result); };
			tx.onerror = () => reject(tx.error);
		};
	});

	try {
		const res = await fetch('/tests/access-vector.json', { cache: 'no-store' });

		if (!res.ok) {
			throw new Error('no vector from the harness (run the agent harness with ALEXANDER_ACCESS_VECTOR set, then Run-Tests.ps1 -Vector <file>)');
		}

		const v = await res.json();
		const asKey = (id) => localStorage.setItem('alx.access.v1', JSON.stringify({ id, poll: 'P'.repeat(43), pub: v.pub, at: Date.now() }));
		const priv = await crypto.subtle.importKey('jwk', { kty: 'EC', crv: 'P-256', x: v.x, y: v.y, d: v.d }, { name: 'ECDH', namedCurve: 'P-256' }, false, ['deriveBits']);

		check('the PC sealed it to a 65-byte public key and the bundle has epk, n, ct only', FriendAccess.unb64u(v.pub).length === 65 && Object.keys(v.bundle).sort().join() === 'ct,epk,n' && FriendAccess.unb64u(v.bundle.n).length === 12);
		check('the safety code the PC computes is the one the page computes', await FriendAccess.safetyCode(v.pub) === v.code, v.code + ' vs ' + await FriendAccess.safetyCode(v.pub));

		await idb('readwrite', store => store.put(priv, 'access'));
		asKey(v.id);
		check("the page opens what the PC sealed (the PC's ECDH secret, HKDF and AES-GCM agree with WebCrypto)", await FriendAccess.open(v.bundle, v.id).then(text => text === v.plaintext, error => false));
		check('the opened text is the link code, nothing added', v.plaintext.startsWith('alxg1.'));

		const tampered = { ...v.bundle, ct: v.bundle.ct.slice(0, -2) + (v.bundle.ct.endsWith('AA') ? 'BB' : 'AA') };
		check('a changed ciphertext is refused', await FriendAccess.open(tampered, v.id).then(() => false, () => true));

		asKey('ffffffffffffffff');
		check('the same answer under another request id is refused (the id is bound into it)', await FriendAccess.open(v.bundle, 'ffffffffffffffff').then(() => false, () => true));

		const stranger = await crypto.subtle.generateKey({ name: 'ECDH', namedCurve: 'P-256' }, false, ['deriveBits']);
		await idb('readwrite', store => store.put(stranger.privateKey, 'access'));
		asKey(v.id);
		check("another browser's key does not open it", await FriendAccess.open(v.bundle, v.id).then(() => false, () => true));
	} catch (error) {
		fail++;
		lines.push('  FAIL ' + error.message);
	}

	out.textContent = lines.join('\n') + `\nRESULT: ${pass} passed, ${fail} failed`;
});
