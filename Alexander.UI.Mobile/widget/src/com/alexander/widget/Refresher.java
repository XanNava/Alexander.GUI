package com.alexander.widget;

import android.app.job.JobInfo;
import android.app.job.JobScheduler;
import android.content.ComponentName;
import android.content.Context;

import java.util.List;

/**
 * Getting a new answer. The network work always runs in a JobService (a broadcast receiver would have only seconds): a one-off job when
 * asked (a tap, a new widget, the system's own update) and a 15-minute periodic one while any widget is on the screen.
 */
final class Refresher {
	private static final int JOB_NOW = 41;
	private static final int JOB_PERIODIC = 42;
	private static final long PERIOD_MS = 15L * 60 * 1000;
	private static final long MIN_GAP_MS = 10_000;

	private Refresher() {
	}

	/** Asks for one refresh. Two asks within 10 seconds are one (a nervous finger, or another app poking the exported receiver, can't flood the relay). */
	static void request(Context context) {
		Store store = new Store(context);
		long now = System.currentTimeMillis();

		if (now - store.lastRequestAt() < MIN_GAP_MS) {
			return;
		}

		store.noteRequest(now);
		JobScheduler scheduler = (JobScheduler) context.getSystemService(Context.JOB_SCHEDULER_SERVICE);
		scheduler.schedule(new JobInfo.Builder(JOB_NOW, new ComponentName(context, RefreshJob.class))
			.setOverrideDeadline(0)
			.setRequiredNetworkType(JobInfo.NETWORK_TYPE_ANY)
			.build());
	}

	static void ensurePeriodic(Context context) {
		JobScheduler scheduler = (JobScheduler) context.getSystemService(Context.JOB_SCHEDULER_SERVICE);

		if (scheduler.getPendingJob(JOB_PERIODIC) == null) {
			scheduler.schedule(new JobInfo.Builder(JOB_PERIODIC, new ComponentName(context, RefreshJob.class))
				.setPeriodic(PERIOD_MS)
				.setRequiredNetworkType(JobInfo.NETWORK_TYPE_ANY)
				.build());
		}
	}

	static void cancelPeriodic(Context context) {
		((JobScheduler) context.getSystemService(Context.JOB_SCHEDULER_SERVICE)).cancel(JOB_PERIODIC);
	}

	/** The work itself: ask the relays, keep the answer, redraw. Call from a worker thread. */
	static void run(Context context) {
		Store store = new Store(context);
		List<Pairing.Target> targets = store.targets();

		if (targets.isEmpty()) {
			Render.updateAll(context);
			return;
		}

		Summary fresh = new Fetcher(new Transport.Http()).fetch(targets, store.lastGood(), System.currentTimeMillis());

		if (fresh.ok) {
			store.saveLast(fresh);
		}
		else {
			// Nothing answered: keep showing the last good answer, marked with why this try failed.
			Summary old = store.last();

			if (old != null && old.ok) {
				old.error = fresh.error;
				store.saveLast(old);
			}
			else {
				store.saveLast(fresh);
			}
		}

		Render.updateAll(context);
	}
}
