package com.alexander.widget;

import java.util.List;

/** The words on the widget. Pure functions of a Summary and "now", so they can be tested. */
final class Text {
	static final int GREY = 0xFF9CA3AF;
	static final int GREEN = 0xFF4ADE80;
	static final int AMBER = 0xFFFBBF24;
	static final int RED = 0xFFF87171;

	/** An answer older than this is shown as old, whatever it says. */
	static final long STALE_MS = 45L * 60 * 1000;

	private Text() {
	}

	/** What the first line says and the colour of the dot beside it. */
	static final class Headline {
		final String text;
		final int color;

		Headline(String text, int color) {
			this.text = text;
			this.color = color;
		}
	}

	static Headline headline(Summary s, long nowMs) {
		if (s == null) {
			return new Headline("Waiting for the first update", GREY);
		}

		if (!s.ok && s.fetchedAt == 0) {
			return new Headline(s.error.isEmpty() ? "No answer yet" : capital(s.error), GREY);
		}

		// The relay can't be reached (or the key is refused): what is shown is the last good answer, say so.
		if (!s.error.isEmpty()) {
			return new Headline(capital(s.error), s.error.equals("key rejected") ? RED : AMBER);
		}

		if (s.level.equals("over")) {
			return new Headline("Relay is over its limit", RED);
		}

		if (!s.pcOnline) {
			return new Headline("PC offline", RED);
		}

		boolean old = nowMs - s.fetchedAt > STALE_MS;
		return new Headline(old ? "PC online (old)" : "PC online", old || s.level.equals("near") ? AMBER : GREEN);
	}

	/** The second line: how long ago the PC was seen, or what is wrong. */
	static String detail(Summary s, long nowMs) {
		if (s == null) {
			return "Tap the refresh button";
		}

		if (!s.error.isEmpty()) {
			return s.ok ? "Showing the answer from " + age((nowMs - s.fetchedAt) / 1000) : "No earlier answer to show";
		}

		if (!s.ok) {
			return "";
		}

		if (s.level.equals("over")) {
			return "Another relay will take over";
		}

		long seen = s.pcAgeS < 0 ? -1 : s.pcAgeS + Math.max(0, (nowMs - s.fetchedAt) / 1000);

		if (s.pcOnline) {
			return seen < 0 ? "" : "Seen " + age(seen);
		}

		return seen < 0 ? "Never seen by this relay" : "Last seen " + age(seen);
	}

	static String age(long seconds) {
		if (seconds < 45) {
			return "just now";
		}

		if (seconds < 90) {
			return "1 min ago";
		}

		long minutes = Math.round(seconds / 60.0);

		if (minutes < 60) {
			return minutes + " min ago";
		}

		long hours = Math.round(minutes / 60.0);

		if (hours < 48) {
			return hours + " h ago";
		}

		return Math.round(hours / 24.0) + " d ago";
	}

	static String number(Summary s, int value) {
		return s != null && s.haveCounts ? String.valueOf(value) : "-";
	}

	/** "2 running - 1 waiting", for the small widget. */
	static String counts(Summary s) {
		if (s == null || !s.haveCounts) {
			return "";
		}

		String text = s.running + " running";

		if (s.waiting > 0) {
			text += " · " + s.waiting + " waiting";
		}

		if (s.failed > 0) {
			text += " · " + s.failed + " failed";
		}

		return text;
	}

	/** The line of names under the numbers: who is waiting for you first, then who is running. */
	static String names(Summary s) {
		if (s == null || !s.haveCounts) {
			return "";
		}

		if (s.waiting > 0 && !s.waitingNames.isEmpty()) {
			return "Waiting: " + join(s.waitingNames, s.waiting);
		}

		if (s.running > 0 && !s.runningNames.isEmpty()) {
			return "Running: " + join(s.runningNames, s.running);
		}

		return s.running == 0 ? "Nothing running" : "";
	}

	/** "A, B +2": the names there are room for, and how many more there are. */
	static String join(List<String> names, int total) {
		StringBuilder b = new StringBuilder();
		int shown = Math.min(names.size(), 3);

		for (int k = 0; k < shown; k++) {
			b.append(k == 0 ? "" : ", ").append(names.get(k));
		}

		return total > shown ? b.append(" +").append(total - shown).toString() : b.toString();
	}

	/** The line at the bottom: which relay answered, and when (the time is passed in so this stays pure). */
	static String footer(Summary s, String clock) {
		if (s == null || s.relay.isEmpty()) {
			return "";
		}

		return "via " + s.relay + " · as of " + clock + (s.level.equals("near") ? " · relay near its limit" : "");
	}

	private static String capital(String text) {
		return text.isEmpty() ? text : Character.toUpperCase(text.charAt(0)) + text.substring(1);
	}
}
