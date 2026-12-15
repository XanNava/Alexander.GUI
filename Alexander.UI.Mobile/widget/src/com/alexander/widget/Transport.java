package com.alexander.widget;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.net.HttpURLConnection;
import java.net.URI;
import java.nio.charset.StandardCharsets;

/** One GET to a relay with its key. An interface so the failover logic can be tested without a network. */
interface Transport {
	final class Response {
		final int status;
		final String body;

		Response(int status, String body) {
			this.status = status;
			this.body = body;
		}
	}

	Response get(String baseUrl, String path, String key) throws IOException;

	/** The real thing: java.net, https only (http to this PC only, for the tests), no redirects (a key must never follow one), small answers only. */
	final class Http implements Transport {
		private static final int MAX_BYTES = 100_000;

		@Override
		public Response get(String baseUrl, String path, String key) throws IOException {
			if (Pairing.normalizeUrl(baseUrl) == null) {
				throw new IOException("address not allowed");
			}

			HttpURLConnection connection = (HttpURLConnection) URI.create(baseUrl + path).toURL().openConnection();

			try {
				connection.setInstanceFollowRedirects(false);
				connection.setConnectTimeout(7000);
				connection.setReadTimeout(8000);
				connection.setRequestMethod("GET");
				connection.setRequestProperty("Authorization", "Bearer " + key);
				connection.setRequestProperty("Accept", "application/json");
				connection.setRequestProperty("User-Agent", "AlexanderWidget/1");

				int status = connection.getResponseCode();
				InputStream in = status >= 400 ? connection.getErrorStream() : connection.getInputStream();
				return new Response(status, in == null ? "" : read(in));
			}
			finally {
				connection.disconnect();
			}
		}

		private static String read(InputStream in) throws IOException {
			try {
				ByteArrayOutputStream out = new ByteArrayOutputStream();
				byte[] buffer = new byte[4096];
				int n;

				while ((n = in.read(buffer)) > 0) {
					out.write(buffer, 0, n);

					if (out.size() > MAX_BYTES) {
						throw new IOException("answer too big");
					}
				}

				return new String(out.toByteArray(), StandardCharsets.UTF_8);
			}
			finally {
				in.close();
			}
		}
	}
}
