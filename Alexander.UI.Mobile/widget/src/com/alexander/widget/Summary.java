package com.alexander.widget;

import java.util.ArrayList;
import java.util.List;
import java.util.Map;

/** What the widget shows: one relay's answer, boiled down. Also what is kept between updates (no keys in it). */
final class Summary {
	/** A relay answered (false = none could be reached or accepted our key; the rest then says why). */
	boolean ok;
	String relay = "";
	String url = "";
	boolean pcOnline;
	/** Seconds since the PC was last seen by that relay when it answered; -1 = never / unknown. */
	long pcAgeS = -1;
	/** ok | near | over - the relay's own view of its free allowance. */
	String level = "ok";
	/** The PC's counts are there (older Alexander versions don't send the widget channel). */
	boolean haveCounts;
	int workers;
	int running;
	int waiting;
	int failed;
	int projects;
	List<String> runningNames = new ArrayList<String>();
	List<String> waitingNames = new ArrayList<String>();
	/** Device clock, ms, when this was fetched. */
	long fetchedAt;
	/** A short reason when the last try failed (and this is the older good answer): no connection | key rejected | HTTP 500. */
	String error = "";

	String toJson() {
		StringBuilder b = new StringBuilder(256);
		b.append('{');
		b.append("\"ok\":").append(ok).append(',');
		b.append("\"relay\":").append(Json.quote(relay)).append(',');
		b.append("\"url\":").append(Json.quote(url)).append(',');
		b.append("\"pcOnline\":").append(pcOnline).append(',');
		b.append("\"pcAgeS\":").append(pcAgeS).append(',');
		b.append("\"level\":").append(Json.quote(level)).append(',');
		b.append("\"haveCounts\":").append(haveCounts).append(',');
		b.append("\"workers\":").append(workers).append(',');
		b.append("\"running\":").append(running).append(',');
		b.append("\"waiting\":").append(waiting).append(',');
		b.append("\"failed\":").append(failed).append(',');
		b.append("\"projects\":").append(projects).append(',');
		b.append("\"runningNames\":").append(names(runningNames)).append(',');
		b.append("\"waitingNames\":").append(names(waitingNames)).append(',');
		b.append("\"fetchedAt\":").append(fetchedAt).append(',');
		b.append("\"error\":").append(Json.quote(error));
		return b.append('}').toString();
	}

	static Summary fromJson(String text) {
		Summary s = new Summary();

		try {
			Map<String, Object> m = Json.obj(Json.parse(text));
			s.ok = Json.bool(m.get("ok"), false);
			s.relay = Json.str(m.get("relay"), "");
			s.url = Json.str(m.get("url"), "");
			s.pcOnline = Json.bool(m.get("pcOnline"), false);
			s.pcAgeS = (long) Json.num(m.get("pcAgeS"), -1);
			s.level = Json.str(m.get("level"), "ok");
			s.haveCounts = Json.bool(m.get("haveCounts"), false);
			s.workers = (int) Json.num(m.get("workers"), 0);
			s.running = (int) Json.num(m.get("running"), 0);
			s.waiting = (int) Json.num(m.get("waiting"), 0);
			s.failed = (int) Json.num(m.get("failed"), 0);
			s.projects = (int) Json.num(m.get("projects"), 0);
			s.runningNames = strings(m.get("runningNames"));
			s.waitingNames = strings(m.get("waitingNames"));
			s.fetchedAt = (long) Json.num(m.get("fetchedAt"), 0);
			s.error = Json.str(m.get("error"), "");
		}
		catch (IllegalArgumentException exception) {
			return null;
		}

		return s;
	}

	static List<String> strings(Object value) {
		List<String> out = new ArrayList<String>();

		for (Object item : Json.arr(value)) {
			if (item instanceof String && out.size() < 5) {
				String text = (String) item;
				out.add(text.length() > 60 ? text.substring(0, 60) : text);
			}
		}

		return out;
	}

	private static String names(List<String> list) {
		StringBuilder b = new StringBuilder("[");

		for (int k = 0; k < list.size(); k++) {
			b.append(k == 0 ? "" : ",").append(Json.quote(list.get(k)));
		}

		return b.append(']').toString();
	}
}
