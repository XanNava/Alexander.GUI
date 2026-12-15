package com.alexander.widget;

import android.appwidget.AppWidgetManager;
import android.appwidget.AppWidgetProvider;
import android.content.Context;
import android.content.Intent;

/** What both widget sizes do the same: draw what is kept, ask for a new answer, keep the 15-minute job alive while one is on the screen. */
abstract class WidgetBase extends AppWidgetProvider {
	@Override
	public void onUpdate(Context context, AppWidgetManager manager, int[] ids) {
		Render.updateAll(context);
		Refresher.ensurePeriodic(context);
		Refresher.request(context);
	}

	@Override
	public void onEnabled(Context context) {
		Refresher.ensurePeriodic(context);
	}

	@Override
	public void onDisabled(Context context) {
		if (!Render.anyWidget(context)) {
			Refresher.cancelPeriodic(context);
		}
	}

	@Override
	public void onReceive(Context context, Intent intent) {
		if (Render.ACTION_REFRESH.equals(intent.getAction())) {
			Render.updateAll(context, true);
			Refresher.request(context);
			return;
		}

		super.onReceive(context, intent);
	}
}
