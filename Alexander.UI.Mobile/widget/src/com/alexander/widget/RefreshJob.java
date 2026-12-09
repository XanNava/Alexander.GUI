package com.alexander.widget;

import android.app.job.JobParameters;
import android.app.job.JobService;
import android.content.Context;

public class RefreshJob extends JobService {
	@Override
	public boolean onStartJob(final JobParameters params) {
		final Context context = getApplicationContext();

		new Thread(new Runnable() {
			@Override
			public void run() {
				try {
					Refresher.run(context);
				}
				catch (RuntimeException exception) {
					// Nothing to show a user from here; the widget keeps its last answer. Only the type is noted, never a message (it could hold an address).
					android.util.Log.w("AlexanderWidget", "refresh failed: " + exception.getClass().getSimpleName());
				}
				finally {
					jobFinished(params, false);
				}
			}
		}, "alexander-widget-refresh").start();

		return true;
	}

	@Override
	public boolean onStopJob(JobParameters params) {
		return false;
	}
}
