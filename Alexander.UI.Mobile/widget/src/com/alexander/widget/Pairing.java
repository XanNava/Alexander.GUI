package com.alexander.widget;

import java.net.URI;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Base64;
import java.util.List;
import java.util.Map;
import java.util.regex.Pattern;

/**
 * The widget code: "alxw1." + base64url of {"v":1,"targets":[{"name","url","key"}]}. It holds the relays' addresses and ONE read-only
 * access key per relay - nothing that can send a command. The phone app's own code ("alxp1.", with the signing secret) is refused on purpose.
 */
final class Pairing {
	static final class Target {
		final String name;
		final String url;
		final String key;

		Target(String name, String url, String key) {
			this.name = name;
			this.url = url;
			this.key = key;
		}
	}

	/** Why a code was not taken. The text is shown to the user, so it never repeats any part of the code. */
	static final class Rejected extends Exception {
		Rejected(String message) {
			super(message);
		}
	}

	static final String PREFIX = "alxw1.";
	private static final Pattern NAME = Pattern.compile("^[A-Za-z0-9][A-Za-z0-9._-]{0,39}$");
	private static final Pattern KEY = Pattern.compile("^alxr_[a-z0-9]{4,12}_[A-Za-z0-9_-]{20,100}$");
	private static final int MAX_TARGETS = 6;
	private static final int MAX_CODE = 6000;

	private Pairing() {
	}

	static List<Target> parse(String code) throws Rejected {
		String text = code == null ? "" : code.replaceAll("\\s+", "");

		if (text.length() >= 2 && text.charAt(0) == '"' && text.charAt(text.length() - 1) == '"') {
			text = text.substring(1, text.length() - 1);
		}

		if (text.isEmpty()) {
			throw new Rejected("Paste the widget code first.");
		}

		if (text.startsWith("alxp1.")) {
			throw new Rejected("That is the phone app's pairing code. It can send commands, so it does not belong in a widget. Use the widget code (Tools\\Relay.ps1 widget, or the Relay panel's \"Copy widget code\").");
		}

		if (!text.startsWith(PREFIX) || text.length() > MAX_CODE) {
			throw new Rejected("That is not a widget code (it starts with \"alxw1.\").");
		}

		Object root;

		try {
			byte[] bytes = Base64.getUrlDecoder().decode(text.substring(PREFIX.length()));
			root = Json.parse(new String(bytes, StandardCharsets.UTF_8));
		}
		catch (IllegalArgumentException exception) {
			throw new Rejected("The widget code is damaged. Copy it again.");
		}

		Map<String, Object> bundle = Json.obj(root);

		if (Json.num(bundle.get("v"), 0) != 1) {
			throw new Rejected("The widget code is from a newer Alexander than this widget. Update the widget.");
		}

		if (bundle.containsKey("sign")) {
			throw new Rejected("That code holds a signing secret. A widget code never does; make a new one.");
		}

		List<Object> list = Json.arr(bundle.get("targets"));

		if (list.isEmpty() || list.size() > MAX_TARGETS) {
			throw new Rejected("The widget code has no servers in it.");
		}

		List<Target> targets = new ArrayList<Target>();

		for (Object item : list) {
			Map<String, Object> entry = Json.obj(item);
			String name = Json.str(entry.get("name"), "");
			String url = normalizeUrl(Json.str(entry.get("url"), ""));
			String key = Json.str(entry.get("key"), "");

			if (!NAME.matcher(name).matches() || url == null || !KEY.matcher(key).matches()) {
				throw new Rejected("A server in the widget code is not usable (its name, https address or key is wrong).");
			}

			targets.add(new Target(name, url, key));
		}

		return targets;
	}

	/** "scheme://host[:port]" in lower case: https only (http to this PC only, so the tests can run); null when it is neither. */
	static String normalizeUrl(String text) {
		try {
			URI uri = new URI(text.trim());
			String scheme = uri.getScheme() == null ? "" : uri.getScheme().toLowerCase();
			String host = uri.getHost();

			if (host == null || uri.getUserInfo() != null || uri.getQuery() != null || uri.getFragment() != null) {
				return null;
			}

			String path = uri.getPath() == null ? "" : uri.getPath();

			if (!path.isEmpty() && !path.equals("/")) {
				return null;
			}

			boolean loopback = host.equals("localhost") || host.equals("127.0.0.1") || host.equals("[::1]");

			if (!scheme.equals("https") && !(scheme.equals("http") && loopback)) {
				return null;
			}

			return scheme + "://" + host.toLowerCase() + (uri.getPort() >= 0 ? ":" + uri.getPort() : "");
		}
		catch (java.net.URISyntaxException exception) {
			return null;
		}
	}
}
