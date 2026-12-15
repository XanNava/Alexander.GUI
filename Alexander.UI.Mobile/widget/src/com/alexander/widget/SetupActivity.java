package com.alexander.widget;

import android.app.Activity;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Context;
import android.os.Build;
import android.os.Bundle;
import android.text.InputType;
import android.view.View;
import android.view.WindowManager;
import android.widget.Button;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import android.widget.Toast;

import java.util.List;

/**
 * The one screen: paste the widget code (once), see whether it took, refresh, or forget it. The window can't be screenshotted
 * (the code holds an access key) and the field hides what is pasted.
 */
public class SetupActivity extends Activity {
	private TextView state;
	private EditText code;
	private Store store;

	@Override
	protected void onCreate(Bundle saved) {
		super.onCreate(saved);
		getWindow().setFlags(WindowManager.LayoutParams.FLAG_SECURE, WindowManager.LayoutParams.FLAG_SECURE);
		setTitle("Alexander widget");
		store = new Store(this);

		LinearLayout root = new LinearLayout(this);
		root.setOrientation(LinearLayout.VERTICAL);
		root.setPadding(dp(20), dp(20), dp(20), dp(20));

		TextView title = text("Alexander widget", 22, true);
		state = text("", 15, false);
		TextView help = text("1. On the PC, run  Tools\\Relay.ps1 widget  (or press \"Copy widget code\" in Alexander's Relay panel).\n"
			+ "2. Paste it here and press Save.\n"
			+ "3. On the home screen: touch and hold, Widgets, Alexander. There is a small and a medium one.\n\n"
			+ "The code holds a read-only key: this widget can look, never send a command. It is kept in this app's private storage, sealed with the phone's keystore.", 14, false);

		code = new EditText(this);
		code.setHint("Widget code (alxw1...)");
		code.setSingleLine(true);
		code.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_PASSWORD);

		LinearLayout row = new LinearLayout(this);
		row.setOrientation(LinearLayout.HORIZONTAL);
		row.addView(button("Paste", new View.OnClickListener() {
			@Override
			public void onClick(View v) {
				paste();
			}
		}), weight());
		row.addView(button("Save", new View.OnClickListener() {
			@Override
			public void onClick(View v) {
				save();
			}
		}), weight());

		LinearLayout row2 = new LinearLayout(this);
		row2.setOrientation(LinearLayout.HORIZONTAL);
		row2.addView(button("Refresh now", new View.OnClickListener() {
			@Override
			public void onClick(View v) {
				if (store.paired()) {
					Refresher.request(SetupActivity.this);
					Render.updateAll(SetupActivity.this, true);
					Toast.makeText(SetupActivity.this, "Asking the relay...", Toast.LENGTH_SHORT).show();
				}
			}
		}), weight());
		row2.addView(button("Forget the key", new View.OnClickListener() {
			@Override
			public void onClick(View v) {
				store.forget();
				Refresher.cancelPeriodic(SetupActivity.this);
				Render.updateAll(SetupActivity.this);
				show();
			}
		}), weight());

		root.addView(title);
		root.addView(state);
		root.addView(help);
		root.addView(code);
		root.addView(row);
		root.addView(row2);

		ScrollView scroll = new ScrollView(this);
		scroll.addView(root);
		setContentView(scroll);
	}

	@Override
	protected void onResume() {
		super.onResume();
		show();
	}

	private void show() {
		if (!store.paired()) {
			state.setText("Not set up yet.\n");
			return;
		}

		List<Pairing.Target> targets = store.targets();

		if (targets.isEmpty()) {
			state.setText("The saved key can't be opened any more (this phone's keystore changed). Paste a new widget code.\n");
			return;
		}

		StringBuilder names = new StringBuilder();

		for (Pairing.Target target : targets) {
			names.append(names.length() == 0 ? "" : ", ").append(target.name);
		}

		Summary last = store.last();
		long now = System.currentTimeMillis();
		String line = last == null ? "No answer yet." : Text.headline(last, now).text + (Text.detail(last, now).isEmpty() ? "" : " - " + Text.detail(last, now)) + ".";
		state.setText("Set up with " + names + ".\n" + line + "\n");
	}

	private void paste() {
		ClipboardManager clipboard = (ClipboardManager) getSystemService(Context.CLIPBOARD_SERVICE);
		ClipData clip = clipboard.getPrimaryClip();

		if (clip == null || clip.getItemCount() == 0) {
			Toast.makeText(this, "The clipboard is empty.", Toast.LENGTH_SHORT).show();
			return;
		}

		CharSequence pasted = clip.getItemAt(0).coerceToText(this);
		code.setText(pasted == null ? "" : pasted.toString());
	}

	private void save() {
		List<Pairing.Target> targets;

		try {
			targets = Pairing.parse(code.getText().toString());
		}
		catch (Pairing.Rejected rejected) {
			state.setText(rejected.getMessage() + "\n");
			return;
		}

		if (!store.save(targets)) {
			state.setText("This phone would not store the key securely, so nothing was saved.\n");
			return;
		}

		code.setText("");

		// The code is only worth having on the clipboard until now.
		if (Build.VERSION.SDK_INT >= 28) {
			try {
				((ClipboardManager) getSystemService(Context.CLIPBOARD_SERVICE)).clearPrimaryClip();
			}
			catch (RuntimeException ignored) {
				// Not allowed here: the PC's side says to clear it by hand.
			}
		}

		Render.updateAll(this);
		Refresher.ensurePeriodic(this);
		Refresher.request(this);
		show();
		Toast.makeText(this, "Saved. Add the widget from the home screen.", Toast.LENGTH_LONG).show();
	}

	private TextView text(String value, int sp, boolean bold) {
		TextView view = new TextView(this);
		view.setText(value);
		view.setTextSize(sp);
		view.setPadding(0, dp(6), 0, dp(10));

		if (bold) {
			view.setTypeface(view.getTypeface(), android.graphics.Typeface.BOLD);
		}

		return view;
	}

	private Button button(String label, View.OnClickListener listener) {
		Button button = new Button(this);
		button.setText(label);
		button.setAllCaps(false);
		button.setOnClickListener(listener);
		return button;
	}

	private static LinearLayout.LayoutParams weight() {
		return new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f);
	}

	private int dp(int value) {
		return Math.round(value * getResources().getDisplayMetrics().density);
	}
}
