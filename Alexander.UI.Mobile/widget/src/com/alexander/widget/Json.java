package com.alexander.widget;

import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

/**
 * A small JSON reader. Objects become Map, arrays List, numbers Double, strings String, true and false Boolean, null stays null.
 * It is here (instead of Android's org.json) so everything that reads the relay's answers runs, and is tested, on a plain JVM.
 */
final class Json {
	private static final int MAX_CHARS = 200_000;
	private static final int MAX_DEPTH = 24;

	private final String s;
	private int i;

	private Json(String s) {
		this.s = s;
	}

	static Object parse(String text) {
		if (text == null || text.length() > MAX_CHARS) {
			throw new IllegalArgumentException("json: too big");
		}

		Json p = new Json(text);
		p.skip();
		Object value = p.value(0);
		p.skip();

		if (p.i != p.s.length()) {
			throw new IllegalArgumentException("json: text after the value");
		}

		return value;
	}

	// --- reading what was parsed, without casts at the call sites -------------------------------------------------------------

	@SuppressWarnings("unchecked")
	static Map<String, Object> obj(Object value) {
		return value instanceof Map ? (Map<String, Object>) value : new LinkedHashMap<String, Object>();
	}

	@SuppressWarnings("unchecked")
	static List<Object> arr(Object value) {
		return value instanceof List ? (List<Object>) value : new ArrayList<Object>();
	}

	static String str(Object value, String fallback) {
		return value instanceof String ? (String) value : fallback;
	}

	static double num(Object value, double fallback) {
		return value instanceof Double ? (Double) value : fallback;
	}

	static boolean bool(Object value, boolean fallback) {
		return value instanceof Boolean ? (Boolean) value : fallback;
	}

	/** A string as a JSON literal (quotes included), for writing the small cache. */
	static String quote(String text) {
		StringBuilder b = new StringBuilder(text.length() + 2).append('"');

		for (int k = 0; k < text.length(); k++) {
			char c = text.charAt(k);

			switch (c) {
				case '"': b.append("\\\""); break;
				case '\\': b.append("\\\\"); break;
				case '\n': b.append("\\n"); break;
				case '\r': b.append("\\r"); break;
				case '\t': b.append("\\t"); break;
				default:
					if (c < 0x20) {
						b.append(String.format("\\u%04x", (int) c));
					}
					else {
						b.append(c);
					}
			}
		}

		return b.append('"').toString();
	}

	// --- the parser -------------------------------------------------------------------------------------------------------------

	private Object value(int depth) {
		if (depth > MAX_DEPTH) {
			throw new IllegalArgumentException("json: nested too deep");
		}

		if (i >= s.length()) {
			throw new IllegalArgumentException("json: ended early");
		}

		switch (s.charAt(i)) {
			case '{': return object(depth);
			case '[': return array(depth);
			case '"': return string();
			case 't': literal("true"); return Boolean.TRUE;
			case 'f': literal("false"); return Boolean.FALSE;
			case 'n': literal("null"); return null;
			default: return number();
		}
	}

	private Map<String, Object> object(int depth) {
		Map<String, Object> map = new LinkedHashMap<String, Object>();
		i++;
		skip();

		if (peek() == '}') {
			i++;
			return map;
		}

		while (true) {
			skip();

			if (peek() != '"') {
				throw new IllegalArgumentException("json: a name was expected");
			}

			String name = string();
			skip();
			expect(':');
			skip();
			map.put(name, value(depth + 1));
			skip();

			if (peek() == ',') {
				i++;
				continue;
			}

			expect('}');
			return map;
		}
	}

	private List<Object> array(int depth) {
		List<Object> list = new ArrayList<Object>();
		i++;
		skip();

		if (peek() == ']') {
			i++;
			return list;
		}

		while (true) {
			skip();
			list.add(value(depth + 1));
			skip();

			if (peek() == ',') {
				i++;
				continue;
			}

			expect(']');
			return list;
		}
	}

	private String string() {
		StringBuilder b = new StringBuilder();
		i++;

		while (i < s.length()) {
			char c = s.charAt(i++);

			if (c == '"') {
				return b.toString();
			}

			if (c != '\\') {
				b.append(c);
				continue;
			}

			if (i >= s.length()) {
				break;
			}

			char e = s.charAt(i++);

			switch (e) {
				case '"': b.append('"'); break;
				case '\\': b.append('\\'); break;
				case '/': b.append('/'); break;
				case 'b': b.append('\b'); break;
				case 'f': b.append('\f'); break;
				case 'n': b.append('\n'); break;
				case 'r': b.append('\r'); break;
				case 't': b.append('\t'); break;
				case 'u':
					if (i + 4 > s.length()) {
						throw new IllegalArgumentException("json: bad \\u escape");
					}

					try {
						b.append((char) Integer.parseInt(s.substring(i, i + 4), 16));
					}
					catch (NumberFormatException exception) {
						throw new IllegalArgumentException("json: bad \\u escape");
					}

					i += 4;
					break;
				default:
					throw new IllegalArgumentException("json: bad escape");
			}
		}

		throw new IllegalArgumentException("json: a string was not closed");
	}

	private Double number() {
		int start = i;

		while (i < s.length() && "+-0123456789.eE".indexOf(s.charAt(i)) >= 0) {
			i++;
		}

		if (i == start) {
			throw new IllegalArgumentException("json: a value was expected");
		}

		try {
			return Double.valueOf(s.substring(start, i));
		}
		catch (NumberFormatException exception) {
			throw new IllegalArgumentException("json: bad number");
		}
	}

	private void literal(String word) {
		if (!s.startsWith(word, i)) {
			throw new IllegalArgumentException("json: a value was expected");
		}

		i += word.length();
	}

	private void expect(char c) {
		if (peek() != c) {
			throw new IllegalArgumentException("json: '" + c + "' was expected");
		}

		i++;
	}

	private char peek() {
		return i < s.length() ? s.charAt(i) : '\0';
	}

	private void skip() {
		while (i < s.length() && (s.charAt(i) == ' ' || s.charAt(i) == '\t' || s.charAt(i) == '\n' || s.charAt(i) == '\r')) {
			i++;
		}
	}
}
