// The reader: runs INSIDE the page you have open, once, when you press "Preview" in the popup (the popup injects this one function;
// there is no content script and nothing runs on its own). It only READS what is drawn on the screen - it never clicks, types,
// submits or navigates, never looks at what is typed into an input box, and it stops at once on a page with a password box.
//
// What it looks for is a short fixed list per profile (see filter.js); everything else on the page is ignored. The result is plain
// data that is cut down once more by filter.js, shown to you in the popup, and only then (if you press "Send") posted to Alexander.
//
// It has to be ONE self-contained function (chrome.scripting serialises it into the page), so the helpers are nested inside.
// The heuristics are generic - label text, money, dates, table rows - because no site is baked in; they are a starting point and
// will need tuning against the real pages (the preview shows what they found).
function alexanderRead(profile) {
	if (document.querySelector('input[type="password"]')) {
		return { refused: "This page has a password box (a sign-in page). The reader does not run on pages like that." };
	}

	// ---- the visible text of the page as lines; table cells on a row are joined with " | " ----
	const SKIP = new Set(["SCRIPT", "STYLE", "NOSCRIPT", "TEXTAREA", "INPUT", "SELECT", "OPTION", "IFRAME", "SVG", "CANVAS", "TEMPLATE", "HEAD", "OBJECT", "EMBED"]);
	const lines = [];
	let current = "";

	function flush() {
		const text = current.replace(/\s+/g, " ").replace(/^[\s|]+|[\s|]+$/g, "").trim();
		if (text.length > 0 && text.length <= 400) lines.push(text);
		current = "";
	}

	function walk(node, depth) {
		if (lines.length > 3000 || depth > 60) return;
		if (node.nodeType === 3) { current += node.nodeValue; return; }
		if (node.nodeType !== 1) return;
		const tag = node.tagName.toUpperCase();
		if (SKIP.has(tag) || node.getAttribute("aria-hidden") === "true" || node.hasAttribute("hidden")) return;
		if (tag === "BR") { flush(); return; }
		const style = getComputedStyle(node);
		if (style.display === "none" || style.visibility === "hidden") return;
		const inline = style.display.startsWith("inline") || style.display === "contents";
		const cell = style.display === "table-cell";
		if (cell) current += " | ";
		else if (!inline) flush();
		for (const child of node.childNodes) walk(child, depth + 1);
		if (!cell && !inline) flush();
	}

	walk(document.body, 0);
	flush();

	// ---- small parsers ----
	const MONEY = /(?:[-−]\s*)?\(?\s*(?:[-−]\s*)?\$\s*\d[\d,]*(?:\.\d{1,2})?\s*\)?|(?:[-−]\s*)?\(?\s*\d[\d,]*\.\d{2}\s*\)?/;
	const MONEY_ALL = new RegExp(MONEY.source, "g");
	const DATE = /\b(\d{1,2}\/\d{1,2}\/\d{4}|\d{1,2}\/\d{1,2}\/\d{2}|\d{4}-\d{2}-\d{2}|\d{1,2}\/\d{1,2}|(?:Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)[a-z]*\.? \d{1,2}(?:,? \d{4})?)\b/i;
	const WEEKDAY = /\b(Monday|Tuesday|Wednesday|Thursday|Friday|Saturday|Sunday)\b/i;

	const near = (index, span) => lines.slice(index, index + span + 1);
	const firstMatch = (texts, pattern) => { for (const text of texts) { const match = text.match(pattern); if (match) return match[0]; } return undefined; };
	const money = (text) => { const match = text.match(MONEY); return match ? match[0].trim() : undefined; };
	const date = (text) => { const match = text.match(DATE); return match ? match[1].replace(/\./g, "") : undefined; };
	const after = (text, label) => { const at = text.search(label); return at < 0 ? text : text.slice(at); };

	// The first line matching `label`; the value is looked for on that line (after the label) and then on the next `span` lines.
	function labelled(label, parse, span) {
		for (let i = 0; i < lines.length; i++) {
			if (!label.test(lines[i])) continue;
			const value = parse(after(lines[i], label)) ?? (span > 0 ? firstParsed(near(i + 1, span - 1), parse) : undefined);
			if (value !== undefined) return value;
		}
		return undefined;
	}
	function firstParsed(texts, parse) { for (const text of texts) { const value = parse(text); if (value !== undefined) return value; } return undefined; }

	// ---- the profiles ----
	function bill() {
		const out = {};
		out.amountDue = labelled(/(total amount due|amount due|balance due|total due|due now|current charges|amount to pay|payment amount|current balance|total balance)/i, money, 2);
		out.dueDate = labelled(/(payment due|due date|due by|due on|pay by|autopay (?:on|date))/i, date, 2);
		out.lastBill = labelled(/(last bill|previous bill|last statement|previous statement|last payment|previous payment)/i, money, 2);
		out.statementDate = labelled(/(statement date|bill date|billing date|date of bill|invoice date|bill issued|bill period ending)/i, date, 2);

		const UNIT = /(\d[\d,]*(?:\.\d+)?)\s*(kwh|ccf|hcf|gallons|gallon|gal|therms|therm|cf|cubic feet|m³|m3|units)\b/i;
		const usageLine = lines.find((text) => /(usage|used|consumption)/i.test(text) && UNIT.test(text)) ?? lines.find((text) => UNIT.test(text));
		const usage = usageLine ? usageLine.match(UNIT) : null;
		if (usage) {
			const unit = usage[2].toLowerCase();
			const nice = { kwh: "kWh", ccf: "CCF", hcf: "HCF", gallons: "gallons", gallon: "gallons", gal: "gallons", therms: "therms", therm: "therms", cf: "CF", "cubic feet": "CF", "m3": "m3", units: "units" }[unit] ?? unit;
			out.usage = { value: usage[1].replace(/,/g, ""), unit: nice };
		}
		return out;
	}

	function garbage() {
		const out = {};
		const pickup = /(next (?:garbage |trash |waste |recycling )?(?:pick-?up|collection|service)|(?:pick-?up|collection) date|next scheduled|will be collected)/i;
		out.nextPickup = labelled(pickup, date, 2);
		const dayLabel = /((?:pick-?up|collection|service) day|your (?:trash|garbage|recycling|collection) day|collected (?:on|every)|every (?:monday|tuesday|wednesday|thursday|friday|saturday|sunday))/i;
		const dayLine = lines.findIndex((text) => dayLabel.test(text));
		if (dayLine >= 0) { const day = firstMatch(near(dayLine, 2), WEEKDAY); if (day) out.serviceDay = day[0].toUpperCase() + day.slice(1).toLowerCase(); }
		else if (!out.serviceDay) { const dayLabelled = labelled(/(pick-?up|collection)/i, (text) => { const match = text.match(WEEKDAY); return match ? match[0] : undefined; }, 1); if (dayLabelled) out.serviceDay = dayLabelled; }

		const KINDS = [[/(garbage|trash|landfill|refuse)/i, "Garbage"], [/recycl/i, "Recycling"], [/(compost|organics|food scraps|green waste)/i, "Compost"], [/yard (?:waste|debris)/i, "Yard waste"], [/bulk/i, "Bulk"]];
		const items = [];
		for (const text of lines) {
			if (!/(pick-?up|collection|collected|service)/i.test(text) || text.length > 160) continue;
			for (const [pattern, name] of KINDS) if (pattern.test(text) && !items.includes(name)) items.push(name);
		}
		if (items.length) out.items = items.slice(0, 6);

		const note = lines.find((text) => text.length <= 120 && /(holiday|delayed|delay|schedule change|missed|will be collected)/i.test(text));
		if (note) out.note = note;
		return out;
	}

	function outage() {
		const out = {};
		const statusPattern = /(no (?:known |current )?(?:service )?(?:outages?|issues?|problems?)|there (?:is|are) (?:currently )?an? (?:service )?outage|outage (?:in|near|affecting|reported)|services? (?:is |are )?(?:available|restored|down|interrupted)|we(?:'|’)?re working|issue with your|everything looks good|good news)/i;
		const status = lines.find((text) => text.length <= 160 && statusPattern.test(text));
		if (status) out.status = status;
		const messages = lines.filter((text) => text !== status && text.length <= 220 && /(outage|restor|estimated|expected|working to|technician|repair)/i.test(text));
		if (messages.length) out.messages = messages.slice(0, 3);
		return out;
	}

	function bank() {
		const out = { accounts: [], transactions: [] };

		// Accounts: a line that names an account type and shows a masked number, or an account type followed closely by a balance.
		const TYPE = /(checking|savings|money market|share draft|share account|certificate|\bira\b|credit card|visa|mastercard|loan|mortgage|line of credit|\bcd\b)/i;
		const MASK = /(?:x{1,4}|\*{2,}|•{2,}|…|\.{2,}|ending in|account #|acct #|#)\s*\d{4}\b/i;
		const accountAt = [];
		for (let i = 0; i < lines.length; i++) {
			const text = lines[i];
			if (text.length > 130 || !TYPE.test(text)) continue;
			if (MASK.test(text) || near(i + 1, 3).some((next, offset) => /balance|available/i.test(next) && (MONEY.test(next) || MONEY.test(lines[i + 2 + offset] ?? "")))) accountAt.push(i);
		}
		// A labelled amount inside one account's lines: "Available balance $1,100.00" on one line, or the label and then the amount on the next.
		function valueIn(block, pattern, exclude) {
			for (let j = 0; j < block.length; j++) {
				if (!pattern.test(block[j]) || (exclude && exclude.test(block[j]))) continue;
				const next = block[j + 1];
				const onNext = next !== undefined && next.replace(MONEY_ALL, "").replace(/[^A-Za-z]/g, "").length <= 3 ? money(next) : undefined;
				const value = money(after(block[j], pattern)) ?? onNext;
				if (value !== undefined) return value;
			}
			return undefined;
		}
		for (let k = 0; k < accountAt.length && out.accounts.length < 12; k++) {
			const i = accountAt[k];
			const stop = accountAt[k + 1] ?? lines.length;
			const block = lines.slice(i, Math.min(stop, i + 5));
			const name = lines[i].replace(MONEY_ALL, "").replace(/\s*\|\s*/g, " ").replace(/\s+/g, " ").trim();
			const available = valueIn(block, /available/i);
			let balance = valueIn(block, /balance/i, /available/i);
			if (balance === undefined && available === undefined) balance = money(block.slice(0, 2).join(" "));
			const entry = { name: name.slice(0, 60) };
			if (balance !== undefined) entry.balance = balance;
			if (available !== undefined) entry.available = available;
			if (!out.accounts.some((known) => known.name === entry.name)) out.accounts.push(entry);
		}

		// Transactions: a row (or line) with a date and a money amount; the description is what is left of the row.
		for (const text of lines) {
			if (out.transactions.length >= 60) break;
			if (text.length > 220) continue;
			const when = date(text);
			if (!when) continue;
			const amounts = text.match(MONEY_ALL);
			if (!amounts || amounts.length === 0) continue;
			let description = text.replace(DATE, " ").replace(MONEY_ALL, " ").replace(/\s*\|\s*/g, " ").replace(/\b(pending|posted|debit|credit)\b/gi, " ").replace(/\s+/g, " ").trim();
			if (description.length < 2) continue;
			out.transactions.push({ date: when, description: description.slice(0, 80), amount: amounts[0].trim() });
		}
		return out;
	}

	let data;
	switch (profile) {
		case "umpqua": data = bank(); break;
		case "electricity":
		case "water": data = bill(); break;
		case "garbage": data = garbage(); break;
		case "comcast": data = outage(); break;
		default: return { refused: "Unknown profile." };
	}

	return { host: location.hostname.toLowerCase(), data };
}
