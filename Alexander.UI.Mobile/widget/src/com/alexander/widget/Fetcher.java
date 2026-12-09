package com.alexander.widget;

import java.io.IOException;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;

/**
 * Asks the relays what the widget shows. Two small GETs per relay with its read-only key: /v1/status (is the PC there, how is the relay's
 * allowance) and /v1/state/widget (the counts the PC pushed). It starts with the relay that worked last and stops at the first one whose PC is
 * online and that has room; otherwise it asks the others and takes the best, ranked like the phone app does (PC online +100 / not -50,
 * ok +20, near -10, over -40). Nothing here sends anything but those two reads.
 */
final class Fetcher {
	private static final int MAX_RELAYS = 4;

	private final Transport transport;

	Fetcher(Transport transport) {
		this.transport = transport;
	}

	/** Never null. When nothing answered, ok is false and error says why in a few words. */
	Summary fetch(List<Pairing.Target> targets, String preferred, long nowMs) {
		List<Pairing.Target> order = new ArrayList<Pairing.Target>();

		for (Pairing.Target target : targets) {
			if (target.name.equals(preferred)) {
				order.add(target);
			}
		}

		for (Pairing.Target target : targets) {
			if (!order.contains(target)) {
				order.add(target);
			}
		}

		Summary best = null;
		int bestScore = Integer.MIN_VALUE;
		String firstError = "";
		boolean anyUnreachable = false;
		boolean anyRejected = false;

		for (int k = 0; k < order.size() && k < MAX_RELAYS; k++) {
			Pairing.Target target = order.get(k);
			Summary answer = new Summary();
			answer.relay = target.name;
			answer.url = target.url;
			answer.fetchedAt = nowMs;

			String problem = probe(target, answer);

			if (problem != null) {
				anyUnreachable |= problem.equals("no connection");
				anyRejected |= problem.equals("key rejected");
				firstError = firstError.isEmpty() ? problem : firstError;
				continue;
			}

			int score = score(answer);

			if (score > bestScore) {
				best = answer;
				bestScore = score;
			}

			if (answer.pcOnline && answer.level.equals("ok")) {
				break;
			}
		}

		if (best != null) {
			best.ok = true;
			return best;
		}

		Summary none = new Summary();
		none.fetchedAt = nowMs;
		none.error = anyRejected && !anyUnreachable ? "key rejected" : firstError.isEmpty() ? "no connection" : firstError;
		return none;
	}

	/** Fills `into` from one relay; returns null when it answered, or a short reason when it did not. */
	private String probe(Pairing.Target target, Summary into) {
		Transport.Response status;

		try {
			status = transport.get(target.url, "/v1/status", target.key);
		}
		catch (IOException exception) {
			return "no connection";
		}

		if (status.status == 401 || status.status == 403) {
			return "key rejected";
		}

		if (status.status == 429) {
			into.level = "over";
			return null;
		}

		if (status.status != 200) {
			return "HTTP " + status.status;
		}

		try {
			Map<String, Object> root = Json.obj(Json.parse(status.body));
			Map<String, Object> agent = Json.obj(root.get("agent"));
			into.pcOnline = Json.bool(agent.get("online"), false);
			into.pcAgeS = agent.get("ageS") instanceof Double ? (long) Json.num(agent.get("ageS"), -1) : -1;
			into.level = Json.str(Json.obj(root.get("limit")).get("level"), "ok");
		}
		catch (IllegalArgumentException exception) {
			return "unreadable answer";
		}

		if (!into.level.equals("ok") && !into.level.equals("near") && !into.level.equals("over")) {
			into.level = "ok";
		}

		// An over relay answers 429 to everything but the way on: don't spend a second call on it.
		if (into.level.equals("over")) {
			return null;
		}

		try {
			Transport.Response widget = transport.get(target.url, "/v1/state/widget", target.key);

			if (widget.status == 200) {
				readCounts(widget.body, into);
			}
		}
		catch (IOException exception) {
			// The relay answered a moment ago; the counts just aren't there this time.
		}
		catch (IllegalArgumentException exception) {
			// Unreadable counts: show none rather than wrong ones.
		}

		return null;
	}

	private static void readCounts(String body, Summary into) {
		Map<String, Object> data = Json.obj(Json.obj(Json.parse(body)).get("data"));

		if (data.isEmpty()) {
			return;
		}

		into.haveCounts = true;
		into.workers = clamp(Json.num(data.get("workers"), 0));
		into.running = clamp(Json.num(data.get("running"), 0));
		into.waiting = clamp(Json.num(data.get("waiting"), 0));
		into.failed = clamp(Json.num(data.get("failed"), 0));
		into.projects = clamp(Json.num(data.get("projects"), 0));
		into.runningNames = Summary.strings(data.get("runningNames"));
		into.waitingNames = Summary.strings(data.get("waitingNames"));
	}

	private static int clamp(double value) {
		return (int) Math.max(0, Math.min(99_999, value));
	}

	static int score(Summary s) {
		int score = s.pcOnline ? 100 : -50;
		score += s.level.equals("ok") ? 20 : s.level.equals("near") ? -10 : -40;
		return score + (s.haveCounts ? 5 : 0);
	}
}
