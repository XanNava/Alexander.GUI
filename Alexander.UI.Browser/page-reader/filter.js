// The second filter: whatever the page reader found is cut down to a whitelist HERE, in the extension, before it is shown in the
// preview and before anything is sent. (reader.js already keeps only what it looks for; this makes sure that holds whatever the
// reader returned.) Alexander's receiver cuts the post down once more on its side - the same whitelist - so a mistake in one place
// is caught in the other. Nothing in this file reads the page or the network.
//
// The whitelist, per profile (anything else is dropped):
//   umpqua       accounts[]      name, mask (last 4 digits only), balance, available
//                transactions[]  date, description, amount           (at most 12 accounts, 60 transactions)
//   electricity  amountDue, dueDate, lastBill, statementDate, usage {value, unit}
//   water        the same
//   garbage      nextPickup, serviceDay, items[] (at most 6), note
//   comcast      status, messages[] (at most 3)
// Text is cleaned: control characters and line breaks gone, e-mail addresses and phone numbers replaced, any run of 8 or more digits
// (an account, routing or card number) masked to its last 4, clipped to a short length.

const PROFILES = {
	umpqua: { label: "Umpqua Bank" },
	electricity: { label: "Electricity" },
	water: { label: "Water" },
	garbage: { label: "Garbage" },
	comcast: { label: "Comcast outage page" }
};

function scrub(text, max) {
	let flat = String(text ?? "").replace(/[\u0000-\u001f\u007f]/g, " ").replace(/\s+/g, " ").trim();
	flat = flat.replace(/[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}/g, "(email)");
	flat = flat.replace(/\(?\b\d{3}\)?[-. ]\d{3}[-. ]\d{4}\b/g, "(phone)");
	flat = flat.replace(/\d(?:[ -]?\d){11,}/g, (run) => maskDigits(run));
	flat = flat.replace(/\d{8,}/g, (run) => maskDigits(run));
	return flat.length <= max ? flat : flat.slice(0, max - 1) + "…";
}

function maskDigits(run) {
	const digits = run.replace(/\D/g, "");
	return "••••" + (digits.length >= 4 ? digits.slice(-4) : digits);
}

function cleanText(value, max) {
	if (typeof value !== "string" && typeof value !== "number") return undefined;
	const text = scrub(value, max);
	return text.length > 0 ? text : undefined;
}

function cleanNumber(value) {
	if (typeof value === "number") return Number.isFinite(value) && Math.abs(value) < 1e9 ? Math.round(value * 100) / 100 : undefined;
	if (typeof value !== "string" || value.length > 40) return undefined;
	const negative = value.includes("(") || value.trim().startsWith("-") || value.includes("−");
	const digits = value.replace(/[^0-9.]/g, "");
	if (digits.length === 0 || Number.isNaN(Number(digits))) return undefined;
	const number = Number(digits) * (negative ? -1 : 1);
	return Math.abs(number) < 1e9 ? Math.round(number * 100) / 100 : undefined;
}

function cleanDate(value) {
	const text = cleanText(value, 24);
	if (!text) return undefined;
	return /^(\d{4}-\d{2}-\d{2}|[A-Za-z0-9 ,\/\-]{1,24})$/.test(text) ? text : undefined;
}

function cleanMask(value) {
	if (typeof value !== "string") return undefined;
	const digits = value.replace(/\D/g, "");
	return digits.length >= 4 ? "••" + digits.slice(-4) : undefined;
}

function put(target, key, value) {
	if (value !== undefined) target[key] = value;
}

// Returns the whitelisted copy of `raw` for the profile, or throws an Error with the reason (nothing usable).
function sanitize(profile, raw) {
	if (!PROFILES[profile]) throw new Error("Unknown profile: " + profile);
	const data = raw && typeof raw === "object" ? raw : {};
	const out = {};

	if (profile === "umpqua") {
		const accounts = [];
		for (const item of (Array.isArray(data.accounts) ? data.accounts : []).slice(0, 12)) {
			const account = {};
			put(account, "name", cleanText(item?.name, 60));
			put(account, "mask", cleanMask(item?.mask) ?? cleanMask(item?.name));
			put(account, "balance", cleanNumber(item?.balance));
			put(account, "available", cleanNumber(item?.available));
			if (Object.keys(account).length > 0) accounts.push(account);
		}
		const transactions = [];
		for (const item of (Array.isArray(data.transactions) ? data.transactions : []).slice(0, 60)) {
			const transaction = {};
			put(transaction, "date", cleanDate(item?.date));
			put(transaction, "description", cleanText(item?.description, 80));
			put(transaction, "amount", cleanNumber(item?.amount));
			if (transaction.amount !== undefined) transactions.push(transaction);
		}
		if (accounts.length) out.accounts = accounts;
		if (transactions.length) out.transactions = transactions;
	} else if (profile === "electricity" || profile === "water") {
		put(out, "amountDue", cleanNumber(data.amountDue));
		put(out, "dueDate", cleanDate(data.dueDate));
		put(out, "lastBill", cleanNumber(data.lastBill));
		put(out, "statementDate", cleanDate(data.statementDate));
		const value = cleanNumber(data.usage?.value);
		if (value !== undefined) out.usage = { value, unit: String(cleanText(data.usage?.unit, 12) ?? "").replace(/[^A-Za-z³ ]/g, "") };
	} else if (profile === "garbage") {
		put(out, "nextPickup", cleanDate(data.nextPickup));
		put(out, "serviceDay", cleanText(data.serviceDay, 12));
		put(out, "note", cleanText(data.note, 120));
		const items = (Array.isArray(data.items) ? data.items : []).slice(0, 6).map((item) => cleanText(item, 30)).filter(Boolean);
		if (items.length) out.items = items;
	} else if (profile === "comcast") {
		put(out, "status", cleanText(data.status, 120));
		const messages = (Array.isArray(data.messages) ? data.messages : []).slice(0, 3).map((item) => cleanText(item, 200)).filter(Boolean);
		if (messages.length) out.messages = messages;
	}

	if (Object.keys(out).length === 0) throw new Error("Nothing this profile keeps was found on the page.");
	return out;
}
