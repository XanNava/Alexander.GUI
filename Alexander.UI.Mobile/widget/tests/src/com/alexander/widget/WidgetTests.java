package com.alexander.widget;

import com.sun.net.httpserver.HttpServer;

import java.io.IOException;
import java.io.OutputStream;
import java.net.InetSocketAddress;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Base64;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicReference;

/** The widget's logic on a plain JVM: the same source files the app is built from, no Android, no network (one loopback server for the transport). */
public class WidgetTests {
	private static int passed;
	private static int failed;

	private static void check(String name, boolean ok) {
		if (ok) {
			passed++;
		}
		else {
			failed++;
			System.out.println("  FAIL  " + name);
		}
	}

	private static final String KEY_A = "alxr_aaaa1111_abcdefghijklmnopqrstuvwxyz0123456789ABCDEF";
	private static final String KEY_B = "alxr_bbbb2222_zyxwvutsrqponmlkjihgfedcba9876543210FEDCBA";

	public static void main(String[] args) throws Exception {
		jsonTests();
		pairingTests();
		textTests();
		fetcherTests();
		summaryTests();
		transportTests();

		System.out.println(passed + " passed, " + failed + " failed");
		System.exit(failed == 0 ? 0 : 1);
	}

	// --- Json ----------------------------------------------------------------------------------------------------------------------

	private static void jsonTests() {
		Map<String, Object> m = Json.obj(Json.parse("{\"a\":1.5,\"b\":[true,false,null,\"x\\n\\u0041\\\"\"],\"c\":{\"d\":-2e1}}"));
		check("json: a number", Json.num(m.get("a"), 0) == 1.5);
		check("json: an array of mixed values", Json.arr(m.get("b")).size() == 4 && Json.bool(Json.arr(m.get("b")).get(0), false) && Json.arr(m.get("b")).get(2) == null);
		check("json: escapes in a string", "x\nA\"".equals(Json.arr(m.get("b")).get(3)));
		check("json: nesting and exponent", Json.num(Json.obj(m.get("c")).get("d"), 0) == -20);
		check("json: accessors fall back, never throw", Json.str(null, "z").equals("z") && Json.num("x", 7) == 7 && Json.arr(5).isEmpty() && Json.obj("x").isEmpty());

		for (String bad : new String[] { "{\"a\":1} x", "{\"a\":", "\"abc", "[1,]", "{a:1}", "tru", "", "{\"a\":\"\\q\"}" }) {
			boolean refused = false;

			try {
				Json.parse(bad);
			}
			catch (IllegalArgumentException exception) {
				refused = true;
			}

			check("json: refuses " + (bad.isEmpty() ? "(empty)" : bad), refused);
		}

		boolean deep = false;

		try {
			Json.parse(repeat("[", 30) + repeat("]", 30));
		}
		catch (IllegalArgumentException exception) {
			deep = true;
		}

		check("json: refuses nesting that is too deep", deep);
		check("json: quote round-trips", "a\"b\\c\n\u00e9\u0001".equals(Json.parse(Json.quote("a\"b\\c\n\u00e9\u0001"))));
	}

	// --- Pairing -------------------------------------------------------------------------------------------------------------------

	private static String code(String json) {
		return "alxw1." + Base64.getUrlEncoder().withoutPadding().encodeToString(json.getBytes(StandardCharsets.UTF_8));
	}

	private static String one(String name, String url, String key) {
		return "{\"name\":" + Json.quote(name) + ",\"url\":" + Json.quote(url) + ",\"key\":" + Json.quote(key) + "}";
	}

	private static String refusal(String code) {
		try {
			Pairing.parse(code);
			return null;
		}
		catch (Pairing.Rejected rejected) {
			return rejected.getMessage();
		}
	}

	private static void pairingTests() throws Exception {
		List<Pairing.Target> targets = Pairing.parse(code("{\"v\":1,\"targets\":[" + one("relay-aws", "https://abc.lambda-url.us-east-1.on.aws/", KEY_A) + "," + one("relay-b", "HTTPS://Relay.Example.com:8443", KEY_B) + "]}"));
		check("pairing: two relays", targets.size() == 2);
		check("pairing: the address is normalised (no slash, lower case, port kept)", targets.get(0).url.equals("https://abc.lambda-url.us-east-1.on.aws") && targets.get(1).url.equals("https://relay.example.com:8443"));
		check("pairing: name and key kept", targets.get(0).name.equals("relay-aws") && targets.get(0).key.equals(KEY_A));

		String good = code("{\"v\":1,\"targets\":[" + one("r", "https://a.example", KEY_A) + "]}");
		check("pairing: pasted with line breaks and quotes", Pairing.parse("\"" + good.substring(0, 20) + "\r\n  " + good.substring(20) + "\"").size() == 1);
		check("pairing: an http address to this PC is allowed (for tests)", Pairing.parse(code("{\"v\":1,\"targets\":[" + one("r", "http://127.0.0.1:5099", KEY_A) + "]}")).get(0).url.equals("http://127.0.0.1:5099"));

		String phone = refusal("alxp1." + Base64.getUrlEncoder().withoutPadding().encodeToString("{\"v\":1}".getBytes(StandardCharsets.UTF_8)));
		check("pairing: the phone app's code is refused, and says why", phone != null && phone.contains("phone app"));
		check("pairing: a code with a signing secret is refused", refusal(code("{\"v\":1,\"sign\":\"s\",\"targets\":[" + one("r", "https://a.example", KEY_A) + "]}")) != null);
		check("pairing: a newer version is refused", refusal(code("{\"v\":2,\"targets\":[" + one("r", "https://a.example", KEY_A) + "]}")) != null);
		check("pairing: no servers is refused", refusal(code("{\"v\":1,\"targets\":[]}")) != null);

		List<String> seven = new ArrayList<String>();

		for (int k = 0; k < 7; k++) {
			seven.add(one("r" + k, "https://a" + k + ".example", KEY_A));
		}

		check("pairing: more than six servers is refused", refusal(code("{\"v\":1,\"targets\":[" + String.join(",", seven) + "]}")) != null);
		check("pairing: plain http to another host is refused", refusal(code("{\"v\":1,\"targets\":[" + one("r", "http://relay.example.com", KEY_A) + "]}")) != null);
		check("pairing: an address with a path is refused", refusal(code("{\"v\":1,\"targets\":[" + one("r", "https://a.example/v1", KEY_A) + "]}")) != null);
		check("pairing: an address with a user is refused", refusal(code("{\"v\":1,\"targets\":[" + one("r", "https://u:p@a.example", KEY_A) + "]}")) != null);
		check("pairing: a name with a slash is refused", refusal(code("{\"v\":1,\"targets\":[" + one("../x", "https://a.example", KEY_A) + "]}")) != null);
		check("pairing: a key of the wrong shape is refused", refusal(code("{\"v\":1,\"targets\":[" + one("r", "https://a.example", "alxr_aaaa1111_short") + "]}")) != null);
		check("pairing: damaged base64 is refused", refusal("alxw1.%%%%") != null);
		check("pairing: not JSON is refused", refusal(code("not json")) != null);
		check("pairing: not a widget code is refused", refusal("hello") != null && refusal("   ") != null && refusal(null) != null);

		String leak = refusal(code("{\"v\":1,\"targets\":[" + one("r", "https://a.example", KEY_A + "!") + "]}"));
		check("pairing: a refusal never repeats the key", leak != null && !leak.contains("alxr_"));
	}

	// --- Text ----------------------------------------------------------------------------------------------------------------------

	private static Summary answer(boolean online, long ageS, String level, long fetchedAt) {
		Summary s = new Summary();
		s.ok = true;
		s.relay = "relay-aws";
		s.url = "https://a.example";
		s.pcOnline = online;
		s.pcAgeS = ageS;
		s.level = level;
		s.fetchedAt = fetchedAt;
		return s;
	}

	private static void textTests() {
		long now = 10_000_000L;
		check("text: age just now", Text.age(0).equals("just now") && Text.age(44).equals("just now"));
		check("text: age a minute", Text.age(60).equals("1 min ago"));
		check("text: age minutes", Text.age(14 * 60).equals("14 min ago") && Text.age(59 * 60 + 40).equals("60 min ago") == false);
		check("text: age hours and days", Text.age(3 * 3600).equals("3 h ago") && Text.age(5 * 86400).equals("5 d ago"));

		check("text: no answer yet", Text.headline(null, now).text.equals("Waiting for the first update") && Text.headline(null, now).color == Text.GREY);
		check("text: PC online is green", Text.headline(answer(true, 5, "ok", now), now).text.equals("PC online") && Text.headline(answer(true, 5, "ok", now), now).color == Text.GREEN);
		check("text: PC offline is red", Text.headline(answer(false, 900, "ok", now), now).text.equals("PC offline") && Text.headline(answer(false, 900, "ok", now), now).color == Text.RED);
		check("text: a relay near its limit is amber", Text.headline(answer(true, 5, "near", now), now).color == Text.AMBER);
		check("text: a relay over its limit is red", Text.headline(answer(true, 5, "over", now), now).text.equals("Relay is over its limit"));
		check("text: an old answer says so", Text.headline(answer(true, 5, "ok", now - Text.STALE_MS - 1), now).text.equals("PC online (old)"));

		Summary failedTry = answer(true, 5, "ok", now - 120_000);
		failedTry.error = "no connection";
		check("text: a failed try shows the reason and keeps the old answer", Text.headline(failedTry, now).text.equals("No connection") && Text.detail(failedTry, now).equals("Showing the answer from 2 min ago"));
		failedTry.error = "key rejected";
		check("text: a rejected key is red", Text.headline(failedTry, now).color == Text.RED);

		Summary none = new Summary();
		none.fetchedAt = now;
		none.error = "no connection";
		check("text: nothing ever answered", Text.detail(none, now).equals("No earlier answer to show"));

		check("text: detail while online", Text.detail(answer(true, 5, "ok", now), now).equals("Seen just now"));
		check("text: detail while offline counts the time since the fetch too", Text.detail(answer(false, 840, "ok", now - 120_000), now).equals("Last seen 16 min ago"));
		check("text: detail when never seen", Text.detail(answer(false, -1, "ok", now), now).equals("Never seen by this relay"));

		Summary counted = answer(true, 5, "ok", now);
		check("text: numbers are a dash without counts", Text.number(counted, 3).equals("-") && Text.counts(counted).isEmpty() && Text.names(counted).isEmpty());
		counted.haveCounts = true;
		counted.running = 2;
		counted.waiting = 1;
		counted.failed = 0;
		counted.runningNames = Arrays.asList("Daily report", "Backup");
		counted.waitingNames = Arrays.asList("Weekly digest");
		check("text: numbers", Text.number(counted, 2).equals("2"));
		check("text: counts line", Text.counts(counted).equals("2 running \u00b7 1 waiting"));
		check("text: who is waiting comes first", Text.names(counted).equals("Waiting: Weekly digest"));
		counted.waiting = 0;
		counted.waitingNames = new ArrayList<String>();
		check("text: then who is running", Text.names(counted).equals("Running: Daily report, Backup"));
		counted.running = 0;
		counted.runningNames = new ArrayList<String>();
		check("text: nothing running", Text.names(counted).equals("Nothing running") && Text.counts(counted).equals("0 running"));
		check("text: more names than room", Text.join(Arrays.asList("a", "b", "c", "d"), 6).equals("a, b, c +3") && Text.join(Arrays.asList("a"), 1).equals("a"));
		check("text: the footer says which relay and when", Text.footer(answer(true, 5, "near", now), "12:01").equals("via relay-aws \u00b7 as of 12:01 \u00b7 relay near its limit") && Text.footer(null, "x").isEmpty());
	}

	// --- Fetcher -------------------------------------------------------------------------------------------------------------------

	/** What a relay would answer, by "url path"; a missing entry is "can't connect". Every call is recorded. */
	private static final class Fake implements Transport {
		final Map<String, Object> answers = new HashMap<String, Object>();
		final List<String> calls = new ArrayList<String>();
		boolean keyWrong;

		Fake on(String url, String path, int status, String body) {
			answers.put(url + path, new Response(status, body));
			return this;
		}

		Fake down(String url) {
			answers.put(url + "/v1/status", new IOException("down"));
			return this;
		}

		@Override
		public Response get(String baseUrl, String path, String key) throws IOException {
			calls.add(baseUrl + path);

			// A key must only ever go to the relay it belongs to.
			if (baseUrl.contains("a.example") && !key.equals(KEY_A) || baseUrl.contains("b.example") && !key.equals(KEY_B)) {
				keyWrong = true;
			}

			Object answer = answers.get(baseUrl + path);

			if (answer instanceof IOException) {
				throw (IOException) answer;
			}

			if (answer == null) {
				throw new IOException("no route");
			}

			return (Response) answer;
		}
	}

	private static String status(boolean online, Object ageS, String level) {
		return "{\"name\":\"x\",\"agent\":{\"online\":" + online + ",\"lastSeen\":null,\"ageS\":" + ageS + "},\"limit\":{\"level\":\"" + level + "\"}}";
	}

	private static final String WIDGET = "{\"version\":3,\"at\":\"2026-12-09T12:00:00Z\",\"data\":{\"workers\":12,\"running\":2,\"waiting\":1,\"failed\":0,\"projects\":3,\"runningNames\":[\"Daily report\",\"Backup\"],\"waitingNames\":[\"Weekly digest\"]}}";

	private static List<Pairing.Target> two() {
		return Arrays.asList(new Pairing.Target("relay-a", "https://a.example", KEY_A), new Pairing.Target("relay-b", "https://b.example", KEY_B));
	}

	private static void fetcherTests() {
		long now = 1_000_000L;

		Fake fake = new Fake().on("https://a.example", "/v1/status", 200, status(true, 12, "ok")).on("https://a.example", "/v1/state/widget", 200, WIDGET);
		Summary s = new Fetcher(fake).fetch(two(), "", now);
		check("fetch: an online relay answers", s.ok && s.relay.equals("relay-a") && s.url.equals("https://a.example") && s.pcOnline && s.pcAgeS == 12 && s.level.equals("ok"));
		check("fetch: the counts and names", s.haveCounts && s.workers == 12 && s.running == 2 && s.waiting == 1 && s.failed == 0 && s.projects == 3 && s.runningNames.size() == 2 && s.waitingNames.get(0).equals("Weekly digest"));
		check("fetch: two reads and no more, the second relay never asked", fake.calls.equals(Arrays.asList("https://a.example/v1/status", "https://a.example/v1/state/widget")));
		check("fetch: stamped with the time", s.fetchedAt == now);

		fake = new Fake().on("https://a.example", "/v1/status", 200, status(true, 3, "ok")).on("https://a.example", "/v1/state/widget", 200, WIDGET).on("https://b.example", "/v1/status", 200, status(true, 3, "ok")).on("https://b.example", "/v1/state/widget", 200, WIDGET);
		s = new Fetcher(fake).fetch(two(), "relay-b", now);
		check("fetch: the relay that worked last is asked first", s.relay.equals("relay-b") && fake.calls.get(0).startsWith("https://b.example") && !fake.keyWrong);

		fake = new Fake().on("https://a.example", "/v1/status", 200, status(false, 900, "ok")).on("https://a.example", "/v1/state/widget", 200, WIDGET)
			.on("https://b.example", "/v1/status", 200, status(true, 4, "ok")).on("https://b.example", "/v1/state/widget", 200, WIDGET);
		s = new Fetcher(fake).fetch(two(), "", now);
		check("fetch: PC offline on the first relay, online on the second: the second", s.relay.equals("relay-b") && s.pcOnline && !fake.keyWrong);

		fake = new Fake().on("https://a.example", "/v1/status", 200, status(false, 900, "ok")).on("https://a.example", "/v1/state/widget", 200, WIDGET).on("https://b.example", "/v1/status", 200, status(false, 5000, "ok")).on("https://b.example", "/v1/state/widget", 200, WIDGET);
		s = new Fetcher(fake).fetch(two(), "", now);
		check("fetch: PC offline everywhere: the first relay's answer, shown as offline", s.ok && s.relay.equals("relay-a") && !s.pcOnline && s.pcAgeS == 900);

		fake = new Fake().on("https://a.example", "/v1/status", 200, status(true, 5, "near")).on("https://a.example", "/v1/state/widget", 200, WIDGET).on("https://b.example", "/v1/status", 200, status(false, 5, "ok")).on("https://b.example", "/v1/state/widget", 200, WIDGET);
		s = new Fetcher(fake).fetch(two(), "", now);
		check("fetch: an online relay near its limit beats an offline one with room", s.relay.equals("relay-a") && s.level.equals("near"));

		fake = new Fake().down("https://a.example").on("https://b.example", "/v1/status", 200, status(true, 5, "ok")).on("https://b.example", "/v1/state/widget", 200, WIDGET);
		s = new Fetcher(fake).fetch(two(), "", now);
		check("fetch: the first relay unreachable: the second answers", s.ok && s.relay.equals("relay-b"));

		fake = new Fake().down("https://a.example").down("https://b.example");
		s = new Fetcher(fake).fetch(two(), "", now);
		check("fetch: nothing reachable", !s.ok && s.error.equals("no connection") && s.fetchedAt == now);

		fake = new Fake().on("https://a.example", "/v1/status", 401, "{}").on("https://b.example", "/v1/status", 403, "{}");
		s = new Fetcher(fake).fetch(two(), "", now);
		check("fetch: every relay refuses the key", !s.ok && s.error.equals("key rejected"));

		fake = new Fake().on("https://a.example", "/v1/status", 429, "{}").on("https://b.example", "/v1/status", 200, status(true, 5, "ok")).on("https://b.example", "/v1/state/widget", 200, WIDGET);
		s = new Fetcher(fake).fetch(two(), "", now);
		check("fetch: a relay that answers 429 is over; no second call to it, the other one is used", s.relay.equals("relay-b") && !fake.calls.contains("https://a.example/v1/state/widget"));

		fake = new Fake().on("https://a.example", "/v1/status", 429, "{}");
		s = new Fetcher(fake).fetch(Arrays.asList(two().get(0)), "", now);
		check("fetch: the only relay is over: shown as over", s.ok && s.level.equals("over") && !s.haveCounts);

		fake = new Fake().on("https://a.example", "/v1/status", 200, status(true, 5, "ok")).on("https://a.example", "/v1/state/widget", 404, "{\"error\":\"the PC hasn't sent this yet\"}");
		s = new Fetcher(fake).fetch(two(), "", now);
		check("fetch: no widget channel yet (an older Alexander): online, no counts", s.ok && s.pcOnline && !s.haveCounts);

		fake = new Fake().on("https://a.example", "/v1/status", 200, status(true, 5, "ok")).on("https://a.example", "/v1/state/widget", 200, "<html>");
		s = new Fetcher(fake).fetch(two(), "", now);
		check("fetch: unreadable counts are no counts", s.ok && !s.haveCounts);

		fake = new Fake().on("https://a.example", "/v1/status", 200, "<html>").on("https://b.example", "/v1/status", 500, "oops");
		s = new Fetcher(fake).fetch(two(), "", now);
		check("fetch: unreadable status / HTTP 500", !s.ok && !s.error.isEmpty());

		fake = new Fake().on("https://a.example", "/v1/status", 200, "{\"agent\":{\"online\":true,\"ageS\":null},\"limit\":{\"level\":\"weird\"}}").on("https://a.example", "/v1/state/widget", 200, WIDGET);
		s = new Fetcher(fake).fetch(two(), "", now);
		check("fetch: a null age and an unknown level are tolerated", s.ok && s.pcAgeS == -1 && s.level.equals("ok"));

		fake = new Fake().on("https://a.example", "/v1/status", 200, status(true, 5, "ok")).on("https://a.example", "/v1/state/widget", 200, "{\"data\":{\"workers\":-5,\"running\":1e9,\"waiting\":\"x\",\"runningNames\":[\"" + repeat("n", 90) + "\",1,\"b\",\"c\",\"d\",\"e\",\"f\"]}}");
		s = new Fetcher(fake).fetch(two(), "", now);
		check("fetch: absurd numbers and long names are clamped", s.haveCounts && s.workers == 0 && s.running == 99_999 && s.waiting == 0 && s.runningNames.size() == 5 && s.runningNames.get(0).length() == 60);

		List<Pairing.Target> six = new ArrayList<Pairing.Target>();
		fake = new Fake();

		for (int k = 0; k < 6; k++) {
			six.add(new Pairing.Target("r" + k, "https://r" + k + ".example", KEY_A));
			fake.down("https://r" + k + ".example");
		}

		new Fetcher(fake).fetch(six, "", now);
		check("fetch: at most four relays are tried", fake.calls.size() == 4);

		fake = new Fake().on("https://a.example", "/v1/status", 200, status(true, 5, "ok")).on("https://a.example", "/v1/state/widget", 200, WIDGET).on("https://b.example", "/v1/status", 200, status(false, 5, "ok")).on("https://b.example", "/v1/state/widget", 200, WIDGET);
		new Fetcher(fake).fetch(two(), "relay-b", now);
		boolean onlyReads = true;

		for (String call : fake.calls) {
			onlyReads &= call.endsWith("/v1/status") || call.endsWith("/v1/state/widget");
		}

		check("fetch: it only ever reads /v1/status and /v1/state/widget", onlyReads && !fake.keyWrong);
	}

	// --- Summary -------------------------------------------------------------------------------------------------------------------

	private static void summaryTests() {
		Summary s = answer(true, 77, "near", 1_700_000_000_123L);
		s.haveCounts = true;
		s.workers = 9;
		s.running = 2;
		s.waiting = 1;
		s.failed = 3;
		s.projects = 4;
		s.runningNames = Arrays.asList("Say \"hi\"", "caf\u00e9 \u2615");
		s.waitingNames = Arrays.asList("w");
		s.error = "no connection";

		String json = s.toJson();
		Summary back = Summary.fromJson(json);
		check("summary: round trip", back != null && back.ok && back.relay.equals("relay-aws") && back.url.equals("https://a.example") && back.pcOnline && back.pcAgeS == 77 && back.level.equals("near")
			&& back.haveCounts && back.workers == 9 && back.running == 2 && back.waiting == 1 && back.failed == 3 && back.projects == 4 && back.fetchedAt == 1_700_000_000_123L && back.error.equals("no connection"));
		check("summary: names with quotes and non-ASCII survive", back != null && back.runningNames.equals(s.runningNames) && back.waitingNames.equals(s.waitingNames));
		check("summary: the kept copy holds no key", !json.contains("alxr_") && !json.contains("Bearer"));
		check("summary: garbage is no summary", Summary.fromJson("nope") == null && Summary.fromJson("") == null);
	}

	// --- the real transport, against a loopback server ----------------------------------------------------------------------------

	private static void transportTests() throws Exception {
		final AtomicReference<String> seenAuth = new AtomicReference<String>();
		final AtomicReference<String> seenAgent = new AtomicReference<String>();
		final AtomicInteger elsewhere = new AtomicInteger();

		// The server a redirect would point at: it must never be called, and so never see the key.
		HttpServer other = HttpServer.create(new InetSocketAddress("127.0.0.1", 0), 0);
		other.createContext("/", exchange -> {
			elsewhere.incrementAndGet();
			reply(exchange, 200, "{}");
		});
		other.start();

		HttpServer server = HttpServer.create(new InetSocketAddress("127.0.0.1", 0), 0);
		final String redirectTo = "http://127.0.0.1:" + other.getAddress().getPort() + "/stolen";
		server.createContext("/v1/status", exchange -> {
			seenAuth.set(exchange.getRequestHeaders().getFirst("Authorization"));
			seenAgent.set(exchange.getRequestHeaders().getFirst("User-Agent"));
			reply(exchange, 200, status(true, 1, "ok"));
		});
		server.createContext("/v1/moved", exchange -> {
			exchange.getResponseHeaders().add("Location", redirectTo);
			reply(exchange, 302, "");
		});
		server.createContext("/v1/denied", exchange -> reply(exchange, 401, "{\"error\":\"unauthorized\"}"));
		server.createContext("/v1/big", exchange -> reply(exchange, 200, repeat("x", 150_000)));
		server.start();

		try {
			String base = "http://127.0.0.1:" + server.getAddress().getPort();
			Transport.Http http = new Transport.Http();

			Transport.Response ok = http.get(base, "/v1/status", KEY_A);
			check("transport: a read with the key in the Authorization header", ok.status == 200 && ("Bearer " + KEY_A).equals(seenAuth.get()) && String.valueOf(seenAgent.get()).startsWith("AlexanderWidget/"));
			check("transport: 4xx answers are answers, not errors", http.get(base, "/v1/denied", KEY_A).status == 401);

			Transport.Response moved = http.get(base, "/v1/moved", KEY_A);
			check("transport: a redirect is not followed and the key goes nowhere else", moved.status == 302 && elsewhere.get() == 0);

			boolean tooBig = false;

			try {
				http.get(base, "/v1/big", KEY_A);
			}
			catch (IOException exception) {
				tooBig = true;
			}

			check("transport: an oversized answer is refused", tooBig);

			boolean refused = false;

			try {
				http.get("http://relay.example.com", "/v1/status", KEY_A);
			}
			catch (IOException exception) {
				refused = true;
			}

			check("transport: plain http to another host never leaves the phone", refused);

			// A whole fetch through the real transport.
			server.createContext("/v1/state/widget", exchange -> reply(exchange, 200, WIDGET));
			Summary s = new Fetcher(http).fetch(Arrays.asList(new Pairing.Target("local", base, KEY_A)), "", 5);
			check("transport: a full fetch over HTTP", s.ok && s.pcOnline && s.haveCounts && s.running == 2);
		}
		finally {
			server.stop(0);
			other.stop(0);
		}
	}

	private static void reply(com.sun.net.httpserver.HttpExchange exchange, int status, String body) throws IOException {
		byte[] bytes = body.getBytes(StandardCharsets.UTF_8);
		exchange.getResponseHeaders().add("Content-Type", "application/json");
		exchange.sendResponseHeaders(status, bytes.length == 0 ? -1 : bytes.length);

		if (bytes.length > 0) {
			try (OutputStream out = exchange.getResponseBody()) {
				out.write(bytes);
			}
		}

		exchange.close();
	}

	private static String repeat(String text, int times) {
		StringBuilder b = new StringBuilder();

		for (int k = 0; k < times; k++) {
			b.append(text);
		}

		return b.toString();
	}
}
