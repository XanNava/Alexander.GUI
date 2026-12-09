// The popup. Everything the extension does happens here, on a click:
//   Allow this site  - asks Chrome for access to that one site (its own "site access" prompt; removable here or in chrome://extensions)
//   Preview          - runs reader.js in the open tab ONCE, cuts the result down with filter.js and shows exactly that
//   Send             - posts exactly the previewed data to Alexander on this PC (http://127.0.0.1, fixed port, bearer token you pasted)
// No background page, no content script, no timers, no other network address.

const PORT = 47631; // must match "pagePort" in Alexander's connections settings (default) and host_permissions in manifest.json
const BASE = "http://127.0.0.1:" + PORT;
const MAX_BODY = 60 * 1024; // Alexander refuses more than 64 KB

const $ = (id) => document.getElementById(id);
let tab = null;
let origin = null;
let preview = null; // { profile, host, data } - what Send posts

function say(id, text, tone) {
	const element = $(id);
	element.textContent = text;
	element.className = "small" + (tone ? " " + tone : "");
}

async function getToken() {
	return (await chrome.storage.local.get("token")).token ?? "";
}

async function call(method, path, body) {
	const token = await getToken();
	if (!token) throw new Error("No token yet - paste the one from Alexander under \"Alexander connection\".");
	let response;
	try {
		response = await fetch(BASE + path, {
			method,
			headers: { Authorization: "Bearer " + token, ...(body ? { "Content-Type": "application/json" } : {}) },
			body,
			cache: "no-store",
			credentials: "omit",
			redirect: "error",
			referrerPolicy: "no-referrer"
		});
	} catch {
		throw new Error("Alexander did not answer on this PC (is it running, and is the page reader switched on in Services?).");
	}
	let json = null;
	try { json = await response.json(); } catch { /* not JSON */ }
	if (response.status === 401 || response.status === 403) throw new Error("Alexander refused the token. Make a new one in Alexander and paste it again.");
	if (response.status === 429) throw new Error("Alexander says too many requests - wait a minute.");
	if (!response.ok || !json?.ok) throw new Error(json?.error ?? "Alexander answered " + response.status + ".");
	return json;
}

// ---- the page and its permission ----
function originOf(url) {
	try {
		const parsed = new URL(url);
		return parsed.protocol === "https:" ? parsed.origin : null;
	} catch {
		return null;
	}
}

async function allowed() {
	return origin !== null && (await chrome.permissions.contains({ origins: [origin + "/*"] }));
}

async function refreshSite() {
	const [active] = await chrome.tabs.query({ active: true, currentWindow: true });
	tab = active ?? null;
	origin = tab?.url ? originOf(tab.url) : null;
	$("siteName").textContent = origin ? new URL(origin).host : tab?.url ? "(not an https page)" : "-";
	const isAllowed = await allowed();
	$("allow").hidden = !origin || isAllowed;
	$("forget").hidden = !origin || !isAllowed;
	$("reader").hidden = !isAllowed;
	if (!origin) say("siteState", "Only https pages can be read.", "bad");
	else if (!isAllowed) say("siteState", "Not allowed yet. Allowing lets this extension read this site's pages - only when you press Preview here.");
	else say("siteState", "Allowed.", "ok");
	preview = null;
	$("send").disabled = true;
	$("result").hidden = true;

	if (isAllowed && tab?.url) {
		const remembered = (await chrome.storage.local.get("profileByHost")).profileByHost ?? {};
		const host = new URL(origin).host;
		if (remembered[host] && PROFILES[remembered[host]]) $("profile").value = remembered[host];
	}
}

async function listSites() {
	const all = await chrome.permissions.getAll();
	const sites = (all.origins ?? []).filter((item) => !item.startsWith("http://127.0.0.1"));
	const list = $("sites");
	list.replaceChildren();
	if (sites.length === 0) {
		const none = document.createElement("li");
		none.textContent = "None.";
		list.append(none);
		return;
	}
	for (const site of sites) {
		const item = document.createElement("li");
		item.append(site.replace(/\/\*$/, ""));
		const button = document.createElement("button");
		button.textContent = "Forget";
		button.addEventListener("click", async () => {
			await chrome.permissions.remove({ origins: [site] });
			await listSites();
			await refreshSite();
		});
		item.append(button);
		list.append(item);
	}
}

$("allow").addEventListener("click", async () => {
	if (!origin) return;
	// Chrome shows its own prompt; the popup may close while it is up - reopen it after answering.
	const granted = await chrome.permissions.request({ origins: [origin + "/*"] });
	await refreshSite();
	await listSites();
	if (!granted) say("siteState", "Not allowed.", "bad");
});

$("forget").addEventListener("click", async () => {
	if (!origin) return;
	await chrome.permissions.remove({ origins: [origin + "/*"] });
	await refreshSite();
	await listSites();
});

// ---- preview and send ----
$("preview").addEventListener("click", async () => {
	preview = null;
	$("send").disabled = true;
	$("result").hidden = true;
	say("message", "");
	if (!tab?.id || !(await allowed())) { say("message", "Allow this site first.", "bad"); return; }
	const profile = $("profile").value;

	let found;
	try {
		const [injection] = await chrome.scripting.executeScript({ target: { tabId: tab.id }, func: alexanderRead, args: [profile] });
		found = injection?.result;
	} catch (error) {
		say("message", "This page could not be read (" + (error?.message ?? "blocked") + ").", "bad");
		return;
	}
	if (!found || found.refused) { say("message", found?.refused ?? "The page gave nothing back.", "bad"); return; }

	let data;
	try {
		data = sanitize(profile, found.data);
	} catch (error) {
		say("message", error.message + " Open the page that shows it (the accounts list, the bill, the schedule) and try again.", "bad");
		return;
	}
	const host = String(found.host ?? "").toLowerCase().replace(/[^a-z0-9.\-]/g, "").slice(0, 100);
	const envelope = { profile, host, data };
	if (new TextEncoder().encode(JSON.stringify(envelope)).length > MAX_BODY) { say("message", "That is more than Alexander accepts.", "bad"); return; }

	preview = envelope;
	$("result").textContent = JSON.stringify({ profile, host, data }, null, 2);
	$("result").hidden = false;
	$("send").disabled = false;
	say("message", "This is exactly what Send would post. Nothing has left the page yet.");

	const remembered = (await chrome.storage.local.get("profileByHost")).profileByHost ?? {};
	remembered[new URL(origin).host] = profile;
	await chrome.storage.local.set({ profileByHost: remembered });
});

$("send").addEventListener("click", async () => {
	if (!preview) return;
	$("send").disabled = true;
	try {
		const answer = await call("POST", "/v1/page", JSON.stringify(preview));
		const kept = Object.entries(answer.kept ?? {}).map(([key, count]) => count + " " + key).join(", ");
		say("message", "Sent. Alexander kept: " + (kept || "nothing") + ".", "ok");
		preview = null;
	} catch (error) {
		$("send").disabled = false;
		say("message", error.message, "bad");
	}
});

// ---- the connection ----
$("saveToken").addEventListener("click", async () => {
	const token = $("token").value.trim();
	if (!/^alx_[A-Za-z0-9_\-]{20,100}$/.test(token)) { say("connection", "That does not look like an Alexander token (it starts with alx_).", "bad"); return; }
	await chrome.storage.local.set({ token });
	$("token").value = "";
	say("connection", "Token saved in this browser profile.", "ok");
});

$("testToken").addEventListener("click", async () => {
	try {
		await call("GET", "/v1/ping");
		say("connection", "Connected to Alexander.", "ok");
	} catch (error) {
		say("connection", error.message, "bad");
	}
});

$("forgetToken").addEventListener("click", async () => {
	await chrome.storage.local.remove("token");
	$("token").value = "";
	say("connection", "Token removed from this browser. (To switch Alexander's side off too, use “Turn page reader off” in Alexander.)");
});

(async () => {
	await refreshSite();
	await listSites();
	if (!(await getToken())) $("settings").open = true;
})();
