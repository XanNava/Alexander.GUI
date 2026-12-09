package com.alexander.widget;

import android.content.Context;
import android.content.SharedPreferences;
import android.util.Base64;

import java.nio.charset.StandardCharsets;
import java.security.GeneralSecurityException;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;

/**
 * What the widget keeps, in the app's private storage (no other app can read it, and backups are switched off in the manifest):
 *   targets  the relays and their read-only keys, sealed with the Keystore (SecretBox) - never stored or logged in clear;
 *   last     the last good answer (counts and names, no keys), so the widget has something to show at once;
 *   lastGood which relay answered last (asked first next time).
 */
final class Store {
	private static final String FILE = "alexander_widget";

	private final SharedPreferences prefs;

	Store(Context context) {
		prefs = context.getApplicationContext().getSharedPreferences(FILE, Context.MODE_PRIVATE);
	}

	boolean paired() {
		return prefs.contains("targets");
	}

	/** The relays, or an empty list when none is paired or the sealed copy can't be opened (the Keystore key was lost: pair again). */
	List<Pairing.Target> targets() {
		List<Pairing.Target> out = new ArrayList<Pairing.Target>();
		String sealed = prefs.getString("targets", null);

		if (sealed == null) {
			return out;
		}

		try {
			String json = new String(SecretBox.open(Base64.decode(sealed, Base64.NO_WRAP)), StandardCharsets.UTF_8);

			for (Object item : Json.arr(Json.parse(json))) {
				Map<String, Object> entry = Json.obj(item);
				out.add(new Pairing.Target(Json.str(entry.get("name"), ""), Json.str(entry.get("url"), ""), Json.str(entry.get("key"), "")));
			}
		}
		catch (GeneralSecurityException | IllegalArgumentException exception) {
			out.clear();
		}

		return out;
	}

	/** Keeps the relays from a parsed widget code. False when the Keystore would not seal them (then nothing was saved). */
	boolean save(List<Pairing.Target> targets) {
		StringBuilder json = new StringBuilder("[");

		for (int k = 0; k < targets.size(); k++) {
			Pairing.Target t = targets.get(k);
			json.append(k == 0 ? "" : ",").append("{\"name\":").append(Json.quote(t.name)).append(",\"url\":").append(Json.quote(t.url)).append(",\"key\":").append(Json.quote(t.key)).append('}');
		}

		json.append(']');

		try {
			String sealed = Base64.encodeToString(SecretBox.seal(json.toString().getBytes(StandardCharsets.UTF_8)), Base64.NO_WRAP);
			prefs.edit().putString("targets", sealed).remove("last").remove("lastGood").apply();
			return true;
		}
		catch (GeneralSecurityException exception) {
			return false;
		}
	}

	void forget() {
		prefs.edit().clear().apply();
	}

	Summary last() {
		String json = prefs.getString("last", null);
		return json == null ? null : Summary.fromJson(json);
	}

	void saveLast(Summary summary) {
		prefs.edit().putString("last", summary.toJson()).apply();

		if (summary.ok && !summary.relay.isEmpty()) {
			prefs.edit().putString("lastGood", summary.relay).apply();
		}
	}

	String lastGood() {
		return prefs.getString("lastGood", "");
	}

	/** The address a tap opens: the relay that answered last, else the first one. Empty when not paired. */
	String openUrl() {
		Summary last = last();

		if (last != null && last.ok && !last.url.isEmpty()) {
			return last.url;
		}

		List<Pairing.Target> targets = targets();
		return targets.isEmpty() ? "" : targets.get(0).url;
	}

	long lastRequestAt() {
		return prefs.getLong("requestedAt", 0);
	}

	void noteRequest(long now) {
		prefs.edit().putLong("requestedAt", now).apply();
	}
}
