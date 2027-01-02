package com.backupdancer.android;

import android.app.AlertDialog;
import android.content.Intent;
import android.database.Cursor;
import android.graphics.Color;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.net.ConnectivityManager;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.provider.DocumentsContract;
import android.text.InputType;
import android.view.View;
import android.view.ViewGroup;
import android.view.WindowInsets;
import android.widget.Button;
import android.widget.CheckBox;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import android.widget.Toast;

import androidx.activity.ComponentActivity;
import androidx.activity.OnBackPressedCallback;
import androidx.activity.result.ActivityResultLauncher;
import androidx.activity.result.IntentSenderRequest;
import androidx.activity.result.contract.ActivityResultContracts;

import com.google.android.gms.auth.api.identity.AuthorizationResult;
import com.google.android.gms.auth.api.identity.Identity;

import java.text.DateFormat;
import java.util.Date;
import java.util.HashMap;
import java.util.Map;

public final class MainActivity extends ComponentActivity {
    private static final int BRAND = Color.rgb(37, 48, 92);
    private static final int SUBTEXT = Color.rgb(79, 87, 106);
    private static final int READ = Intent.FLAG_GRANT_READ_URI_PERMISSION;

    private record JobViews(TextView status, Button deletes) {}

    private final Handler handler = new Handler(Looper.getMainLooper());
    private final Map<Integer, JobViews> rows = new HashMap<>();
    private final Runnable refresh = new Runnable() {
        @Override public void run() {
            updateStatuses();
            handler.postDelayed(this, 1250);
        }
    };

    private BackupStore store;
    private LinearLayout content;
    private int editing = -1;
    private String source = "";
    private String pickedGrant = "";
    private boolean authorizing;
    private EditText name;
    private EditText destination;
    private EditText interval;
    private EditText exclusions;
    private CheckBox wifi;
    private CheckBox mirror;
    private Button sourceButton;
    private final OnBackPressedCallback editingBack = new OnBackPressedCallback(false) {
        @Override public void handleOnBackPressed() { closeEditor(); }
    };
    private final ActivityResultLauncher<Intent> folderPicker =
            registerForActivityResult(new ActivityResultContracts.StartActivityForResult(),
                    result -> pickedFolder(result.getResultCode(), result.getData()));
    private final ActivityResultLauncher<IntentSenderRequest> driveConsent =
            registerForActivityResult(new ActivityResultContracts.StartIntentSenderForResult(),
                    result -> consentResult(result.getResultCode(), result.getData()));

    @Override public void onCreate(Bundle state) {
        super.onCreate(state);
        getOnBackPressedDispatcher().addCallback(this, editingBack);
        store = BackupStore.get(this);
        for (BackupStore.Job job : store.jobs()) safelySchedule(() -> BackupService.restoreSchedule(this, job));
        if (state != null && state.containsKey("editing")) {
            pickedGrant = state.getString("pickedGrant", "");
            openEditor(state.getInt("editing"), state.getString("source", ""), state.getString("name", ""),
                    state.getString("destination", ""), state.getString("interval", "60"),
                    state.getString("exclusions", ""), state.getBoolean("wifi"), state.getBoolean("mirror"));
        } else {
            showJobs();
        }
    }

    @Override protected void onSaveInstanceState(Bundle state) {
        super.onSaveInstanceState(state);
        if (editing < 0) return;
        state.putInt("editing", editing);
        state.putString("pickedGrant", pickedGrant);
        state.putString("source", source);
        state.putString("name", name.getText().toString());
        state.putString("destination", destination.getText().toString());
        state.putString("interval", interval.getText().toString());
        state.putString("exclusions", exclusions.getText().toString());
        state.putBoolean("wifi", wifi.isChecked());
        state.putBoolean("mirror", mirror.isChecked());
    }

    @Override protected void onResume() {
        super.onResume();
        handler.post(refresh);
    }

    @Override protected void onPause() {
        handler.removeCallbacks(refresh);
        super.onPause();
    }

    private void page(String title, String description) {
        rows.clear();
        ScrollView scroll = new ScrollView(this);
        scroll.setFillViewport(true);
        scroll.setBackgroundColor(Color.rgb(244, 247, 252));
        content = column();
        content.setPadding(dp(18), dp(16), dp(18), dp(20));
        scroll.addView(content);
        scroll.setOnApplyWindowInsetsListener((view, insets) -> {
            if (Build.VERSION.SDK_INT >= 30) {
                var bars = insets.getInsets(WindowInsets.Type.systemBars() | WindowInsets.Type.displayCutout());
                var keyboard = insets.getInsets(WindowInsets.Type.ime());
                view.setPadding(bars.left, bars.top, bars.right, Math.max(bars.bottom, keyboard.bottom));
            } else {
                view.setPadding(insets.getSystemWindowInsetLeft(), insets.getSystemWindowInsetTop(),
                        insets.getSystemWindowInsetRight(), insets.getSystemWindowInsetBottom());
            }
            return insets;
        });
        setContentView(scroll);
        TextView heading = text(title, 30, BRAND);
        heading.setTypeface(Typeface.DEFAULT, Typeface.BOLD);
        content.addView(heading);
        content.addView(text(description, 15, SUBTEXT));
    }

    private void showJobs() {
        editing = -1;
        editingBack.setEnabled(false);
        page("Backup Dancer", "One-way backups from your phone to Google Drive.");
        String account = DriveAccount.preferences(this).getString("email", "");
        Button connect = button(authorizing ? "Connecting…"
                : account.isEmpty() ? "Connect Google Drive" : "Reconnect Google Drive", this::connect);
        connect.setEnabled(!authorizing);
        content.addView(connect);
        if (!account.isEmpty()) content.addView(text(account, 14, SUBTEXT));
        content.addView(button("Add backup", () -> openEditor(0, "", "", "", "60", "", true, false)));
        var jobs = store.jobs();
        if (jobs.isEmpty()) content.addView(text("No backups yet. Pick a folder to get started.", 16, SUBTEXT));
        for (BackupStore.Job job : jobs) addJob(job);
        updateStatuses();
    }

    private void addJob(BackupStore.Job job) {
        BackupStore.Settings settings = job.settings();
        LinearLayout card = column();
        GradientDrawable surface = new GradientDrawable();
        surface.setCornerRadius(dp(14));
        surface.setColor(Color.WHITE);
        card.setBackground(surface);
        card.setPadding(dp(14), dp(12), dp(14), dp(12));
        LinearLayout.LayoutParams placement = new LinearLayout.LayoutParams(-1, -2);
        placement.topMargin = dp(12);
        content.addView(card, placement);

        TextView title = text(settings.name(), 20, BRAND);
        title.setTypeface(Typeface.DEFAULT, Typeface.BOLD);
        card.addView(title);
        card.addView(text(label(settings.source()) + " → " + settings.destination(), 15, SUBTEXT));
        String schedule = settings.minutes() == 0 ? "Manual only" : "Every " + settings.minutes() + " min";
        card.addView(text(schedule + "  ·  " + (settings.wifi() ? "Wi-Fi only" : "Wi-Fi or cellular"), 13, SUBTEXT));
        TextView status = text("", 14, BRAND);
        status.setPadding(0, dp(6), 0, 0);
        card.addView(status);

        LinearLayout actionBar = new LinearLayout(this);
        card.addView(actionBar);
        Button sync = button("Sync now", () -> {
            BackupStore.Job selected = store.job(job.id());
            if (selected == null) return;
            if (safelySchedule(() -> BackupService.runNow(this, selected))) toast("Backup queued");
        });
        sync.setEnabled(!settings.paused());
        addAction(actionBar, sync);
        addAction(actionBar, button(settings.paused() ? "Resume" : "Pause", () -> {
            BackupStore.Job updated = store.pause(job.id(), !settings.paused());
            if (updated != null) safelySchedule(() -> {
                BackupService.configure(this, updated);
                if (!updated.settings().paused() && updated.settings().minutes() == 0) {
                    BackupService.runNow(this, updated);
                }
            });
            showJobs();
        }));
        addAction(actionBar, button("Edit", () -> openEditor(job.id(), settings.source(), settings.name(),
                settings.destination(), Integer.toString(settings.minutes()), settings.exclusions(),
                settings.wifi(), settings.mirror())));

        Button approve = button("Review deletions", () -> new AlertDialog.Builder(this)
                .setTitle("Allow pending deletions?")
                .setMessage("Backup Dancer will send the missing files it uploaded for this job to Google Drive’s trash.")
                .setNegativeButton("Cancel", null)
                .setPositiveButton("Allow deletes", (dialog, which) -> {
                    store.approve(job.id());
                    BackupStore.Job selected = store.job(job.id());
                    if (selected != null) safelySchedule(() -> BackupService.runNow(this, selected));
                }).show());
        card.addView(approve);
        rows.put(job.id(), new JobViews(status, approve));
    }

    private void updateStatuses() {
        if (editing >= 0 || rows.isEmpty()) return;
        ConnectivityManager network = getSystemService(ConnectivityManager.class);
        boolean connected = DriveClient.connected(network, false);
        boolean onWifi = connected && DriveClient.connected(network, true);
        boolean linked = !DriveAccount.preferences(this).getString("account", "").isEmpty();
        for (BackupStore.Job job : store.jobs()) {
            JobViews views = rows.get(job.id());
            if (views == null) continue;
            var settings = job.settings();
            boolean scheduled = settings.minutes() > 0 || job.status().equals("Queued");
            String message;
            if (settings.paused()) message = "Paused";
            else if (!linked) message = "Connect Google Drive to back up";
            else if (settings.wifi() && !onWifi && scheduled) message = "Waiting for Wi-Fi";
            else if (!connected && scheduled) message = "Waiting for a connection";
            else if (job.status().isEmpty()) message = settings.minutes() == 0 ? "Ready for Sync now" : "Scheduled";
            else message = job.status();
            if (job.success() != 0) {
                message += "\nLast successful sync: " + DateFormat.getDateTimeInstance(DateFormat.SHORT, DateFormat.SHORT)
                        .format(new Date(job.success()));
            }
            if (!message.contentEquals(views.status.getText())) views.status.setText(message);
            views.deletes.setVisibility(job.pending().isEmpty() || settings.paused() ? View.GONE : View.VISIBLE);
        }
    }

    private void openEditor(int id, String folder, String jobName, String drive, String minutes, String rules,
                            boolean wifiOnly, boolean mirrorDeletes) {
        editing = id;
        editingBack.setEnabled(true);
        source = folder;
        page(id == 0 ? "Add backup" : "Edit backup", "Set the source, destination, and schedule for this job.");
        name = field("Job name", jobName, InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_FLAG_CAP_SENTENCES);
        sourceButton = button(folder.isEmpty() ? "Choose a phone folder"
                : getString(R.string.source_label, label(folder)), this::pick);
        content.addView(sourceButton);
        destination = field("Destination in My Drive", drive, InputType.TYPE_CLASS_TEXT);
        interval = field("Schedule (minutes, 0 for manual)", minutes, InputType.TYPE_CLASS_NUMBER);
        wifi = check("Wi-Fi only", wifiOnly);
        mirror = check("Mirror local deletions to Drive trash", mirrorDeletes);
        content.addView(text("Leave mirroring off to keep Drive copies when you clear space on your phone.", 13, SUBTEXT));
        exclusions = field("Exclusions (one name or path pattern per line)", rules,
                InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_FLAG_MULTI_LINE);
        exclusions.setSingleLine(false);
        content.addView(text("Examples: *.tmp or Private/**", 13, SUBTEXT));
        content.addView(button("Save backup", this::save));
        content.addView(button("Cancel", this::closeEditor));
        if (id != 0) content.addView(button("Remove backup", this::confirmRemove));
    }

    private void pick() {
        Intent intent = new Intent(Intent.ACTION_OPEN_DOCUMENT_TREE);
        intent.addFlags(READ | Intent.FLAG_GRANT_PERSISTABLE_URI_PERMISSION | Intent.FLAG_GRANT_PREFIX_URI_PERMISSION);
        folderPicker.launch(intent);
    }

    private void save() {
        if (source.isEmpty()) {
            toast("Choose a phone folder first.");
            return;
        }
        String backupName = name.getText().toString().trim();
        if (backupName.isEmpty()) backupName = label(source);
        try {
            int minutes = Integer.parseInt(interval.getText().toString().trim());
            if (minutes != 0 && (minutes < 15 || minutes > 10080)) {
                throw new IllegalArgumentException("Enter 0 for manual, or an interval from 15 to 10080 minutes.");
            }
            String path = normalizeDestination(destination.getText().toString());
            BackupStore.Job old = store.job(editing);
            BackupStore.Settings settings = new BackupStore.Settings(backupName, source, path,
                    old != null && old.settings().paused(), wifi.isChecked(), minutes, mirror.isChecked(),
                    exclusions.getText().toString());
            BackupStore.Job job = store.save(editing, settings);
            if (old != null && !old.settings().source().equals(source)) releaseUnused(old.settings().source());
            pickedGrant = "";
            safelySchedule(() -> BackupService.configure(this, job));
            showJobs();
        } catch (NumberFormatException error) {
            interval.setError("Enter a number of minutes or 0 for manual.");
        } catch (IllegalArgumentException error) {
            toast(error.getMessage());
        }
    }

    static String normalizeDestination(String value) {
        StringBuilder path = new StringBuilder();
        for (String part : value.split("/")) {
            String name = part.trim();
            if (name.isEmpty()) continue;
            if (name.equals(".") || name.equals("..")) {
                throw new IllegalArgumentException("Choose a Drive folder name without . or .. segments.");
            }
            if (path.length() != 0) path.append('/');
            path.append(name);
        }
        if (path.length() == 0) throw new IllegalArgumentException("Enter a destination folder in Google Drive.");
        return path.toString();
    }

    private void confirmRemove() {
        int id = editing;
        new AlertDialog.Builder(this).setTitle("Remove this backup?")
                .setMessage("The job and its history will be removed from this phone. Its Drive files will stay there.")
                .setNegativeButton("Cancel", null)
                .setPositiveButton("Remove backup", (dialog, which) -> {
                    BackupStore.Job previous = store.job(id);
                    store.remove(id);
                    BackupService.cancel(this, id);
                    if (previous != null) releaseUnused(previous.settings().source());
                    closeEditor();
                }).show();
    }

    private void closeEditor() {
        releaseUnused(pickedGrant);
        pickedGrant = "";
        showJobs();
    }

    private void releaseUnused(String uri) {
        if (uri.isEmpty()) return;
        for (BackupStore.Job job : store.jobs()) {
            if (job.settings().source().equals(uri)) return;
        }
        try {
            getContentResolver().releasePersistableUriPermission(Uri.parse(uri), READ);
        } catch (SecurityException ignored) {
            // The provider has already dropped the grant.
        }
    }

    private String label(String value) {
        Uri tree = Uri.parse(value);
        try {
            String id = DocumentsContract.getTreeDocumentId(tree);
            Uri document = DocumentsContract.buildDocumentUriUsingTree(tree, id);
            try (Cursor result = getContentResolver().query(document,
                    new String[]{DocumentsContract.Document.COLUMN_DISPLAY_NAME}, null, null, null)) {
                if (result != null && result.moveToFirst() && !result.isNull(0)) return result.getString(0);
            }
            return id;
        } catch (RuntimeException error) {
            return tree.getLastPathSegment() == null ? "Selected folder" : tree.getLastPathSegment();
        }
    }

    private void consentResult(int result, Intent data) {
        if (result == RESULT_OK && data != null) {
            try {
                connected(Identity.getAuthorizationClient(this).getAuthorizationResultFromIntent(data));
            } catch (Exception error) {
                connectionFailed(error);
            }
        } else {
            authorizing = false;
            if (editing < 0) showJobs();
        }
    }

    private void pickedFolder(int result, Intent data) {
        if (result == RESULT_OK && data != null && editing >= 0) {
            Uri folder = data.getData();
            if (folder == null) return;
            try {
                getContentResolver().takePersistableUriPermission(folder, READ);
                if (!pickedGrant.equals(folder.toString())) releaseUnused(pickedGrant);
                pickedGrant = folder.toString();
                source = pickedGrant;
                String folderName = label(source);
                sourceButton.setText(getString(R.string.source_label, folderName));
                if (name.length() == 0) name.setText(folderName);
                if (destination.length() == 0) destination.setText(
                        getString(R.string.default_destination, folderName.replace('/', '_')));
            } catch (SecurityException error) {
                toast("Android did not grant lasting access to this folder. Choose another folder.");
            }
        }
    }

    private void connect() {
        if (authorizing) return;
        authorizing = true;
        showJobs();
        Identity.getAuthorizationClient(this).authorize(DriveAccount.request()).addOnSuccessListener(this, result -> {
            if (result.hasResolution() && result.getPendingIntent() != null) {
                driveConsent.launch(new IntentSenderRequest.Builder(result.getPendingIntent()).build());
            } else {
                connected(result);
            }
        }).addOnFailureListener(this, this::connectionFailed);
    }

    private void connected(AuthorizationResult result) {
        if (result.getAccessToken() == null) {
            connectionFailed(new IllegalStateException("Google did not grant Drive access."));
            return;
        }
        new Thread(() -> {
            try {
                DriveClient client = new DriveClient(getSystemService(ConnectivityManager.class), false,
                        result.getAccessToken(), () -> {});
                var details = client.account();
                var preferences = DriveAccount.preferences(this);
                String account = details.getString("permissionId");
                String previous = preferences.getString("account", "");
                if (!previous.isEmpty() && !previous.equals(account) && !store.jobs().isEmpty()) {
                    throw new IllegalStateException("Choose the original Google account for these jobs.");
                }
                if (!preferences.edit().putString("account", account)
                        .putString("email", details.optString("emailAddress", "Google Drive connected")).commit()) {
                    throw new IllegalStateException("Could not save the Google Drive connection.");
                }
                runOnUiThread(() -> {
                    authorizing = false;
                    for (BackupStore.Job job : store.jobs()) safelySchedule(() -> BackupService.configure(this, job));
                    if (editing < 0) showJobs();
                });
            } catch (Exception error) {
                runOnUiThread(() -> connectionFailed(error));
            }
        }, "drive-account").start();
    }

    private void connectionFailed(Exception error) {
        authorizing = false;
        if (isFinishing() || isDestroyed()) return;
        if (editing < 0) showJobs();
        new AlertDialog.Builder(this).setTitle("Could not connect Google Drive")
                .setMessage(error.getMessage() + "\n\nIf Google reports a developer error, check the Android OAuth client and signing certificate.")
                .setPositiveButton("OK", null).show();
    }

    private boolean safelySchedule(Runnable action) {
        try {
            action.run();
            return true;
        } catch (IllegalStateException | IllegalArgumentException error) {
            toast(error.getMessage());
            return false;
        }
    }

    private LinearLayout column() {
        LinearLayout view = new LinearLayout(this);
        view.setOrientation(LinearLayout.VERTICAL);
        return view;
    }

    private TextView text(String value, int size, int color) {
        TextView view = new TextView(this);
        view.setText(value);
        view.setTextSize(size);
        view.setTextColor(color);
        return view;
    }

    private Button button(String value, Runnable action) {
        Button button = new Button(this);
        button.setText(value);
        button.setAllCaps(false);
        button.setOnClickListener(view -> action.run());
        return button;
    }

    private void addAction(LinearLayout row, View action) {
        row.addView(action, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1));
    }

    private EditText field(String label, String value, int input) {
        TextView title = text(label, 14, SUBTEXT);
        title.setPadding(0, dp(10), 0, 0);
        content.addView(title);
        EditText field = new EditText(this);
        field.setInputType(input);
        field.setText(value);
        title.setLabelFor(field.getId() == View.NO_ID ? View.generateViewId() : field.getId());
        field.setId(title.getLabelFor());
        content.addView(field);
        return field;
    }

    private CheckBox check(String label, boolean checked) {
        CheckBox view = new CheckBox(this);
        view.setText(label);
        view.setChecked(checked);
        content.addView(view);
        return view;
    }

    private int dp(int value) {
        return Math.round(value * getResources().getDisplayMetrics().density);
    }

    private void toast(String message) {
        Toast.makeText(this, message, Toast.LENGTH_LONG).show();
    }
}
