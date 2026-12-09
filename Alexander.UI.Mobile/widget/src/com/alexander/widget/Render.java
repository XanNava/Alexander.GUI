package com.alexander.widget;

import android.app.PendingIntent;
import android.appwidget.AppWidgetManager;
import android.content.ComponentName;
import android.content.Context;
import android.content.Intent;
import android.net.Uri;
import android.text.format.DateFormat;
import android.widget.RemoteViews;

import java.util.Date;

/** Puts a Summary on the two widgets. Everything it shows comes from Text (which is tested); this only places it. */
final class Render {
	static final String ACTION_REFRESH = "com.alexander.widget.REFRESH";

	private Render() {
	}

	static void updateAll(Context context) {
		updateAll(context, false);
	}

	/** `refreshing` swaps the second line for "Refreshing..." until the next update (a tap needs to feel like it did something). */
	static void updateAll(Context context, boolean refreshing) {
		AppWidgetManager manager = AppWidgetManager.getInstance(context);
		Store store = new Store(context);
		boolean paired = store.paired();
		Summary last = paired ? store.last() : null;
		long now = System.currentTimeMillis();
		String url = paired ? store.openUrl() : "";

		int[] small = manager.getAppWidgetIds(new ComponentName(context, SmallWidget.class));

		if (small.length > 0) {
			manager.updateAppWidget(small, small(context, last, paired, refreshing, now, url));
		}

		int[] medium = manager.getAppWidgetIds(new ComponentName(context, MediumWidget.class));

		if (medium.length > 0) {
			manager.updateAppWidget(medium, medium(context, last, paired, refreshing, now, url));
		}
	}

	static boolean anyWidget(Context context) {
		AppWidgetManager manager = AppWidgetManager.getInstance(context);
		return manager.getAppWidgetIds(new ComponentName(context, SmallWidget.class)).length > 0
			|| manager.getAppWidgetIds(new ComponentName(context, MediumWidget.class)).length > 0;
	}

	private static RemoteViews small(Context context, Summary s, boolean paired, boolean refreshing, long now, String url) {
		RemoteViews views = new RemoteViews(context.getPackageName(), R.layout.widget_small);
		headline(views, s, paired, now);
		String counts = paired ? Text.counts(s) : "";
		views.setTextViewText(R.id.detail, refreshing ? "Refreshing..." : paired ? (counts.isEmpty() ? Text.detail(s, now) : counts) : "Tap to paste the widget code");
		bind(context, views, SmallWidget.class, 1, url);
		return views;
	}

	private static RemoteViews medium(Context context, Summary s, boolean paired, boolean refreshing, long now, String url) {
		RemoteViews views = new RemoteViews(context.getPackageName(), R.layout.widget_medium);
		headline(views, s, paired, now);
		views.setTextViewText(R.id.detail, refreshing ? "Refreshing..." : paired ? Text.detail(s, now) : "Tap to paste the widget code");

		boolean counted = paired && s != null && s.haveCounts;
		views.setTextViewText(R.id.n_running, paired ? Text.number(s, s == null ? 0 : s.running) : "-");
		views.setTextViewText(R.id.n_waiting, paired ? Text.number(s, s == null ? 0 : s.waiting) : "-");
		views.setTextViewText(R.id.n_failed, paired ? Text.number(s, s == null ? 0 : s.failed) : "-");

		// What needs you is the one number worth colouring.
		views.setTextColor(R.id.n_waiting, counted && s.waiting > 0 ? Text.AMBER : 0xFFFFFFFF);
		views.setTextColor(R.id.n_failed, counted && s.failed > 0 ? Text.RED : 0xFFFFFFFF);

		views.setTextViewText(R.id.names, paired ? Text.names(s) : "");
		String clock = s == null || s.fetchedAt == 0 ? "" : DateFormat.getTimeFormat(context).format(new Date(s.fetchedAt));
		views.setTextViewText(R.id.footer, paired ? Text.footer(s, clock) : "");
		bind(context, views, MediumWidget.class, 2, url);
		return views;
	}

	private static void headline(RemoteViews views, Summary s, boolean paired, long now) {
		Text.Headline headline = paired ? Text.headline(s, now) : new Text.Headline("Set up the widget", Text.GREY);
		views.setTextViewText(R.id.status, headline.text);
		views.setTextColor(R.id.dot, headline.color);
	}

	// A tap on the card opens the phone app (the relay's address); a tap on the refresh button asks for a new answer.
	private static void bind(Context context, RemoteViews views, Class<?> provider, int code, String url) {
		Intent open = url.isEmpty()
			? new Intent(context, SetupActivity.class)
			: new Intent(Intent.ACTION_VIEW, Uri.parse(url));
		open.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
		views.setOnClickPendingIntent(R.id.root, PendingIntent.getActivity(context, code, open, PendingIntent.FLAG_IMMUTABLE | PendingIntent.FLAG_UPDATE_CURRENT));

		Intent refresh = new Intent(context, provider).setAction(ACTION_REFRESH);
		views.setOnClickPendingIntent(R.id.refresh, PendingIntent.getBroadcast(context, code + 10, refresh, PendingIntent.FLAG_IMMUTABLE | PendingIntent.FLAG_UPDATE_CURRENT));
	}
}
