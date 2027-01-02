package com.backupdancer.android;

import android.Manifest;
import android.app.ActivityManager;
import android.app.AlertDialog;
import android.content.ActivityNotFoundException;
import android.content.Intent;
import android.content.res.ColorStateList;
import android.database.Cursor;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.graphics.drawable.RippleDrawable;
import android.graphics.drawable.StateListDrawable;
import android.net.ConnectivityManager;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.provider.DocumentsContract;
import android.provider.Settings;
import android.text.InputType;
import android.text.format.DateUtils;
import android.text.format.Formatter;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.view.WindowInsets;
import android.widget.AdapterView;
import android.widget.ArrayAdapter;
import android.widget.Button;
import android.widget.CheckBox;
import android.widget.EditText;
import android.widget.ImageButton;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.ProgressBar;
import android.widget.ScrollView;
import android.widget.Spinner;
import android.widget.TextView;
import android.widget.Toast;

import androidx.activity.ComponentActivity;
import androidx.activity.OnBackPressedCallback;
import androidx.activity.result.ActivityResultLauncher;
import androidx.activity.result.IntentSenderRequest;
import androidx.activity.result.contract.ActivityResultContracts;
import androidx.core.graphics.ColorUtils;
import androidx.core.view.ViewCompat;
import androidx.core.view.WindowCompat;
import androidx.lifecycle.ViewModelProvider;

import java.text.DateFormat;
import java.util.Date;
import java.util.HashMap;
import java.util.Map;

public final class MainActivity extends ComponentActivity {
    private static final int READ = Intent.FLAG_GRANT_READ_URI_PERMISSION;
    private static final int WRITE = Intent.FLAG_GRANT_WRITE_URI_PERMISSION;
    private static final int CHANGE = 0;
    private static final int INTERVAL = 1;
    private static final int MANUAL = 2;

    private record JobViews(TextView status, Button deletes, ProgressBar progress, TextView transferred) {}

    private final Handler handler = new Handler(Looper.getMainLooper());
    private final Map<Integer, JobViews> rows = new HashMap<>();
    private final Runnable refresh = new Runnable() {
        @Override public void run() {
            updateStatuses();
            handler.postDelayed(this, 650);
        }
    };

    private BackupStore store;
    private AppTheme theme;
    private LinearLayout content;
    private int editing = -1;
    private String source = "";
    private String pickedGrant = "";
    private boolean pickerWantsWrite;
    private DriveConnection drive;
    private DriveFolderPicker drivePicker;
    private DriveFolderPicker.Folder driveFolder;
    private Button driveButton;
    private TextView driveStatus;
    private TextView backgroundStatus;
    private TextView notificationStatus;
    private Button notificationAccess;
    private AlertDialog notificationDialog;
    private EditText name;
    private EditText destination;
    private TextView driveFolderLabel;
    private TextView pickerMessage;
    private Button browseDrive;
    private Button useDriveRoot;
    private Spinner schedule;
    private EditText interval;
    private EditText exclusions;
    private CheckBox wifi;
    private CheckBox mirror;
    private CheckBox moveFiles;
    private Button sourceButton;
    private final OnBackPressedCallback editingBack = new OnBackPressedCallback(false) {
        @Override public void handleOnBackPressed() { closeEditor(); }
    };
    private final ActivityResultLauncher<Intent> folderPicker =
            registerForActivityResult(new ActivityResultContracts.StartActivityForResult(),
                    result -> pickedFolder(result.getResultCode(), result.getData()));
    private final ActivityResultLauncher<String> notificationPermission =
            registerForActivityResult(new ActivityResultContracts.RequestPermission(), result -> updateNotificationStatus());
    private final ActivityResultLauncher<IntentSenderRequest> destinationPicker =
            registerForActivityResult(new ActivityResultContracts.StartIntentSenderForResult(), result -> {
                if (editing < 0) return;
                Intent data = result.getData();
                if (data != null && data.hasExtra(ActivityResultContracts.StartIntentSenderForResult.EXTRA_SEND_INTENT_EXCEPTION)) {
                    drivePicker.fail("Android could not open Google’s folder picker.");
                } else {
                    drivePicker.result(result.getResultCode(), data);
                }
            });
    private final ActivityResultLauncher<IntentSenderRequest> driveConsent =
            registerForActivityResult(new ActivityResultContracts.StartIntentSenderForResult(), result -> {
                Intent data = result.getData();
                if (data != null && data.hasExtra(ActivityResultContracts.StartIntentSenderForResult.EXTRA_SEND_INTENT_EXCEPTION)) {
                    drive.authorizationFailed(new IllegalStateException("Android could not open the consent screen."));
                } else {
                    drive.consentResult(result.getResultCode(), data);
                }
            });

    @Override public void onCreate(Bundle state) {
        int style = AppTheme.choice(this).style(this);
        setTheme(style);
        super.onCreate(state);
        theme = AppTheme.read(this, style);
        WindowCompat.setDecorFitsSystemWindows(getWindow(), false);
        var bars = WindowCompat.getInsetsController(getWindow(), getWindow().getDecorView());
        bars.setAppearanceLightStatusBars(!theme.dark());
        bars.setAppearanceLightNavigationBars(!theme.dark());
        getOnBackPressedDispatcher().addCallback(this, editingBack);
        store = BackupStore.get(this);
        drive = new ViewModelProvider(this).get(DriveConnection.class);
        drivePicker = new ViewModelProvider(this).get(DriveFolderPicker.class);
        for (BackupStore.Job job : store.jobs()) safelySchedule(() -> BackupService.restoreSchedule(this, job));
        if (state != null && state.containsKey("editing")) {
            pickedGrant = state.getString("pickedGrant", "");
            pickerWantsWrite = state.getBoolean("pickerWantsWrite");
            String folderId = state.getString("driveFolderId", "");
            if (!folderId.isEmpty()) driveFolder = new DriveFolderPicker.Folder(folderId, state.getString("driveFolderName", ""));
            openEditor(state.getInt("editing"), state.getString("source", ""), state.getString("name", ""),
                    state.getString("destination", ""), state.getString("interval", "60"),
                    state.getInt("schedule", INTERVAL), state.getString("exclusions", ""),
                    state.getBoolean("wifi"), state.getBoolean("mirror"), state.getBoolean("moveFiles"));
        } else {
            showJobs();
        }
        drive.status().observe(this, status -> {
            if (status.consent() != null) {
                drive.consentLaunched();
                driveConsent.launch(new IntentSenderRequest.Builder(status.consent()).build());
            } else {
                updateDriveConnection(status);
                updateStatuses();
            }
        });
        drivePicker.state().observe(this, this::updateFolderPicker);
    }

    @Override protected void onSaveInstanceState(Bundle state) {
        super.onSaveInstanceState(state);
        if (editing < 0) return;
        state.putInt("editing", editing);
        state.putString("pickedGrant", pickedGrant);
        state.putBoolean("pickerWantsWrite", pickerWantsWrite);
        state.putString("source", source);
        state.putString("name", name.getText().toString());
        state.putString("destination", destination.getText().toString());
        if (driveFolder != null) {
            state.putString("driveFolderId", driveFolder.id());
            state.putString("driveFolderName", driveFolder.name());
        }
        state.putString("interval", interval.getText().toString());
        state.putInt("schedule", schedule.getSelectedItemPosition());
        state.putString("exclusions", exclusions.getText().toString());
        state.putBoolean("wifi", wifi.isChecked());
        state.putBoolean("mirror", mirror.isChecked());
        state.putBoolean("moveFiles", moveFiles.isChecked());
    }

    @Override protected void onResume() {
        super.onResume();
        updateBackgroundStatus();
        updateNotificationStatus();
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
        scroll.setBackgroundColor(theme.background());
        content = column();
        int inset = dp(Math.max(16, (getResources().getConfiguration().screenWidthDp - 640) / 2));
        content.setPadding(inset, dp(18), inset, dp(24));
        content.setFocusableInTouchMode(true);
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
        addHeader(title, description);
    }

    private void addHeader(String title, String description) {
        LinearLayout header = new LinearLayout(this);
        header.setGravity(Gravity.CENTER_VERTICAL);
        content.addView(header);

        ImageView logo = new ImageView(this);
        logo.setImageResource(R.drawable.backup_dancer_logo);
        logo.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        LinearLayout.LayoutParams logoSize = new LinearLayout.LayoutParams(dp(44), dp(44));
        logoSize.setMarginEnd(dp(10));
        header.addView(logo, logoSize);

        LinearLayout titles = column();
        header.addView(titles, new LinearLayout.LayoutParams(0, -2, 1));
        titles.addView(caption(editing < 0 ? "FOLDER BACKUP" : "BACKUP DANCER"));
        TextView heading = heading(title, 24);
        ViewCompat.setAccessibilityHeading(heading, true);
        titles.addView(heading);
        if (editing < 0) {
            ImageButton settings = new ImageButton(this);
            settings.setImageResource(R.drawable.ic_settings);
            settings.setImageTintList(ColorStateList.valueOf(theme.text()));
            settings.setContentDescription("Settings");
            settings.setBackground(ripple(theme.inset(), theme.line(), 14));
            settings.setOnClickListener(view -> showSettings());
            header.addView(settings, new LinearLayout.LayoutParams(dp(48), dp(48)));
        }
        TextView subtitle = text(description, 14, theme.muted());
        subtitle.setPadding(0, dp(10), 0, dp(4));
        content.addView(subtitle);
    }

    private void showJobs() {
        editing = -1;
        driveFolder = null;
        drivePicker.reset();
        editingBack.setEnabled(false);
        page("Backup Dancer", "Your phone folders, backed up to Google Drive.");
        LinearLayout connection = panel();
        connection.addView(caption("GOOGLE DRIVE"));
        driveButton = button("", this::showDriveConnection);
        connection.addView(driveButton);
        driveStatus = text("", 13, theme.muted());
        driveStatus.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        connection.addView(driveStatus);
        updateDriveConnection(drive.status().getValue());

        LinearLayout section = new LinearLayout(this);
        section.setGravity(Gravity.CENTER_VERTICAL);
        section.setPadding(0, dp(14), 0, 0);
        content.addView(section);
        TextView jobsTitle = heading("Backup jobs", 20);
        ViewCompat.setAccessibilityHeading(jobsTitle, true);
        section.addView(jobsTitle, new LinearLayout.LayoutParams(0, -2, 1));
        section.addView(primaryButton("Add backup", () -> openEditor(0, "", "", "", "60", CHANGE, "", true, false, false)));

        var jobs = store.jobs();
        if (jobs.isEmpty()) {
            LinearLayout empty = panel();
            empty.addView(heading("No backups yet", 17));
            empty.addView(text("Choose a phone folder to start your first backup.", 14, theme.muted()));
        }
        for (BackupStore.Job job : jobs) addJob(job);
        LinearLayout background = panel();
        background.addView(button("Background backups", this::showBackgroundSettings));
        backgroundStatus = text("", 13, theme.muted());
        background.addView(backgroundStatus);
        updateBackgroundStatus();
        updateStatuses();
    }

    private void addJob(BackupStore.Job job) {
        BackupStore.Settings settings = job.settings();
        LinearLayout card = panel();
        card.addView(heading(settings.name(), 18));
        card.addView(text(label(settings.source()) + " → " + settings.destinationLabel(), 14, theme.muted()));
        String scheduleSummary = settings.onChange() ? "When files change"
                : settings.manualOnly() ? "Manual only" : "Every " + settings.minutes() + " min";
        TextView scheduleLabel = text(scheduleSummary + "  ·  " + (settings.wifi() ? "Wi-Fi only" : "Wi-Fi or cellular"),
                13, theme.accent());
        if (settings.moveFiles()) scheduleLabel.append("  ·  Move files");
        scheduleLabel.setPadding(0, dp(6), 0, dp(6));
        card.addView(scheduleLabel);
        TextView status = text("", 14, theme.text());
        status.setPadding(dp(10), dp(6), dp(10), dp(6));
        status.setBackground(shape(theme.inset(), theme.inset(), 9));
        card.addView(status);

        ProgressBar progress = new ProgressBar(this, null, android.R.attr.progressBarStyleHorizontal);
        progress.setMax(1000);
        progress.setProgressTintList(ColorStateList.valueOf(theme.accent()));
        progress.setIndeterminateTintList(ColorStateList.valueOf(theme.accent()));
        progress.setProgressBackgroundTintList(ColorStateList.valueOf(theme.line()));
        progress.setContentDescription("Backup progress");
        LinearLayout.LayoutParams progressSize = new LinearLayout.LayoutParams(-1, dp(8));
        progressSize.topMargin = dp(8);
        card.addView(progress, progressSize);
        TextView transferred = text("", 12, theme.muted());
        transferred.setPadding(0, dp(5), 0, 0);
        transferred.addOnLayoutChangeListener((v, left, top, right, bottom, oldLeft, oldTop, oldRight, oldBottom) -> {
            int width = right - left;
            if (width != oldRight - oldLeft) {
                v.post(this::updateStatuses);
            }
        });
        card.addView(transferred);

        LinearLayout actionBar = new LinearLayout(this);
        actionBar.setPadding(0, dp(6), 0, 0);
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
                BackupAlerts.clear(this, job.id(), BackupAlerts.Kind.values());
                BackupService.configure(this, updated);
                if (!updated.settings().paused() && updated.settings().manualOnly()) {
                    BackupService.runNow(this, updated);
                }
            });
            showJobs();
        }));
        addAction(actionBar, button("Edit", () -> {
            if (!settings.driveParent().isEmpty()) {
                driveFolder = new DriveFolderPicker.Folder(settings.driveParent(), settings.driveParentName());
            }
            openEditor(job.id(), settings.source(), settings.name(), settings.destination(),
                    Integer.toString(settings.manualOnly() ? 60 : settings.minutes()),
                    settings.onChange() ? CHANGE : settings.manualOnly() ? MANUAL : INTERVAL, settings.exclusions(),
                    settings.wifi(), settings.mirror(), settings.moveFiles());
        }));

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
        rows.put(job.id(), new JobViews(status, approve, progress, transferred));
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
            boolean scheduled = !settings.manualOnly() || job.status().equals("Queued");
            String message;
            if (settings.paused()) message = "Paused";
            else if (!linked) message = "Connect Google Drive to back up";
            else if (settings.wifi() && !onWifi && scheduled) message = "Waiting for Wi-Fi";
            else if (!connected && scheduled) message = "Waiting for a connection";
            else if (job.status().isEmpty()) message = settings.onChange() ? "Watching for changes"
                    : settings.manualOnly() ? "Ready for Sync now" : "Scheduled";
            else message = job.status();
            if (job.success() != 0) {
                message += "\nLast successful sync: " + DateFormat.getDateTimeInstance(DateFormat.SHORT, DateFormat.SHORT)
                        .format(new Date(job.success()));
            }
            if (!message.contentEquals(views.status.getText())) views.status.setText(message);
            views.deletes.setVisibility(job.pending().isEmpty() || settings.paused() ? View.GONE : View.VISIBLE);
            boolean networkAllowed = connected && (!settings.wifi() || onWifi);
            updateProgress(views, networkAllowed ? BackupService.progress(job) : null);
        }
    }

    private void updateProgress(JobViews views, BackupRun.Progress progress) {
        views.progress.setVisibility(progress == null ? View.GONE : View.VISIBLE);
        boolean transferring = progress != null && progress.filesTotal() > 0;
        views.transferred.setVisibility(transferring ? View.VISIBLE : View.GONE);
        if (progress == null) return;
        boolean indeterminate = !transferring;
        if (views.progress.isIndeterminate() != indeterminate) views.progress.setIndeterminate(indeterminate);
        if (!transferring) return;

        double fraction = progress.bytesTotal() > 0 ? (double) progress.bytesDone() / progress.bytesTotal()
                : (double) progress.filesDone() / progress.filesTotal();
        int value = (int) Math.min(1000, Math.round(fraction * 1000));
        if (views.progress.getProgress() != value) views.progress.setProgress(value, true);

        long now = SystemClock.elapsedRealtime();
        long rate = progress.averageBytesPerSecond(now);
        long seconds = progress.estimatedSeconds(now);
        String speed = rate == 0 ? "" : getString(R.string.transfer_speed, Formatter.formatShortFileSize(this, rate));
        String time = seconds == 0 ? "" : getString(R.string.transfer_remaining, DateUtils.formatElapsedTime(seconds));
        String estimates = speed.isEmpty() ? time : time.isEmpty() ? speed : getString(R.string.transfer_estimates, speed, time);
        String details = formatProgressDetails(progress, estimates, views.transferred.getPaint(),
                views.transferred.getWidth());
        if (!details.contentEquals(views.transferred.getText())) views.transferred.setText(details);
    }

    private String formatProgressDetails(BackupRun.Progress progress, String estimates,
                                         android.text.TextPaint paint, int availableWidth) {
        String volume = Formatter.formatShortFileSize(this, progress.bytesDone());
        if (progress.bytesTotal() >= 0) {
            volume += " / " + Formatter.formatShortFileSize(this, progress.bytesTotal());
        }
        String counts = getResources().getQuantityString(R.plurals.transfer_details, progress.filesTotal(),
                progress.filesDone(), progress.filesTotal(), volume);
        return formatDetails(counts, estimates, paint, availableWidth);
    }

    static String formatDetails(String counts, String estimates, android.text.TextPaint paint, int availableWidth) {
        if (estimates.isEmpty()) return counts;
        String combined = counts + " " + estimates;
        return availableWidth > 0 && paint.measureText(combined) <= (float) availableWidth
                ? combined : counts + "\n" + estimates;
    }

    private void openEditor(int id, String folder, String jobName, String drive, String minutes, int scheduleMode, String rules,
                            boolean wifiOnly, boolean mirrorDeletes, boolean moving) {
        editing = id;
        editingBack.setEnabled(true);
        source = folder;
        page(id == 0 ? "Add backup" : "Edit backup", "Choose what to back up and when it should run.");
        LinearLayout folders = panel();
        folders.addView(caption("FOLDERS"));
        name = field(folders, "Job name", jobName, InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_FLAG_CAP_SENTENCES);
        sourceButton = button(folder.isEmpty() ? "Choose a phone folder"
                : getString(R.string.source_label, label(folder)), () -> pick(moveFiles.isChecked()));
        folders.addView(sourceButton);
        destination = field(folders, "Drive destination path", drive, InputType.TYPE_CLASS_TEXT);
        driveFolderLabel = text("", 13, theme.muted());
        folders.addView(driveFolderLabel);
        browseDrive = button("Browse Drive", drivePicker::browse);
        folders.addView(browseDrive);
        pickerMessage = text("", 13, theme.muted());
        pickerMessage.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        pickerMessage.setVisibility(View.GONE);
        folders.addView(pickerMessage);
        useDriveRoot = button("Use a path from My Drive", () -> {
            driveFolder = null;
            drivePicker.reset();
            updateDestinationFolder();
        });
        folders.addView(useDriveRoot);
        updateDestinationFolder();

        LinearLayout automation = panel();
        automation.addView(caption("AUTOMATION"));
        schedulePicker(automation, scheduleMode, minutes);
        wifi = check(automation, "Wi-Fi only", wifiOnly);

        LinearLayout rulesPanel = panel();
        rulesPanel.addView(caption("FILE RULES"));
        moveFiles = check(rulesPanel, "Move files to Drive", moving);
        rulesPanel.addView(text("Removes newly backed-up source files only after verifying their Drive copies.", 13, theme.muted()));
        mirror = check(rulesPanel, "Mirror local deletions to Drive trash", mirrorDeletes);
        mirror.setEnabled(!moving);
        moveFiles.setOnCheckedChangeListener((view, enabled) -> {
            if (enabled) mirror.setChecked(false);
            mirror.setEnabled(!enabled);
        });
        rulesPanel.addView(text("Leave mirroring off to keep Drive copies after clearing space on your phone.",
                13, theme.muted()));
        exclusions = field(rulesPanel, "Exclusions (one name or path pattern per line)", rules,
                InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_FLAG_MULTI_LINE);
        exclusions.setSingleLine(false);
        rulesPanel.addView(text("Examples: *.tmp or Private/**", 13, theme.muted()));
        Button save = primaryButton("Save backup", this::save);
        LinearLayout.LayoutParams savePlacement = new LinearLayout.LayoutParams(-1, -2);
        savePlacement.topMargin = dp(14);
        content.addView(save, savePlacement);
        content.addView(button("Cancel", this::closeEditor));
        if (id != 0) content.addView(button("Remove backup", this::confirmRemove));
    }

    private void schedulePicker(LinearLayout panel, int selected, String minutes) {
        TextView title = text("Run backup", 14, theme.muted());
        title.setPadding(0, dp(10), 0, 0);
        panel.addView(title);
        schedule = new Spinner(this);
        schedule.setId(View.generateViewId());
        title.setLabelFor(schedule.getId());
        ArrayAdapter<String> choices = new ArrayAdapter<>(this, android.R.layout.simple_spinner_item,
                new String[]{"When files change", "On a schedule", "Manual only"});
        choices.setDropDownViewResource(android.R.layout.simple_spinner_dropdown_item);
        schedule.setAdapter(choices);
        schedule.setSelection(selected);
        schedule.setMinimumHeight(dp(48));
        panel.addView(schedule);
        TextView timing = text("Runs when Android reports a change, with an hourly catch-up scan.", 13, theme.muted());
        panel.addView(timing);
        LinearLayout intervalFields = column();
        panel.addView(intervalFields);
        interval = field(intervalFields, "Check every (minutes)", minutes, InputType.TYPE_CLASS_NUMBER);
        schedule.setOnItemSelectedListener(new AdapterView.OnItemSelectedListener() {
            @Override public void onItemSelected(AdapterView<?> parent, View view, int position, long id) {
                intervalFields.setVisibility(position == INTERVAL ? View.VISIBLE : View.GONE);
                timing.setVisibility(position == CHANGE ? View.VISIBLE : View.GONE);
            }

            @Override public void onNothingSelected(AdapterView<?> parent) {}
        });
    }

    private void pick(boolean write) {
        pickerWantsWrite = write;
        Intent intent = new Intent(Intent.ACTION_OPEN_DOCUMENT_TREE);
        intent.addFlags(READ | (write ? WRITE : 0)
                | Intent.FLAG_GRANT_PERSISTABLE_URI_PERMISSION | Intent.FLAG_GRANT_PREFIX_URI_PERMISSION);
        if (!source.isEmpty()) intent.putExtra(DocumentsContract.EXTRA_INITIAL_URI, Uri.parse(source));
        folderPicker.launch(intent);
    }

    private void save() {
        if (drivePicker.state().getValue().busy()) {
            toast("Finish choosing the Drive folder first.");
            return;
        }
        if (source.isEmpty()) {
            toast("Choose a phone folder first.");
            return;
        }
        String backupName = name.getText().toString().trim();
        if (backupName.isEmpty()) backupName = label(source);
        try {
            int mode = schedule.getSelectedItemPosition();
            int minutes = mode == INTERVAL ? Integer.parseInt(interval.getText().toString().trim()) : mode == CHANGE ? 60 : 0;
            if (mode == INTERVAL && (minutes < 15 || minutes > 10080)) {
                throw new IllegalArgumentException("Enter an interval from 15 to 10080 minutes.");
            }
            String entered = destination.getText().toString();
            String path = driveFolder != null && entered.isBlank() ? "" : normalizeDestination(entered);
            BackupStore.Job old = store.job(editing);
            boolean moving = moveFiles.isChecked();
            if (moving && !sourceAllowsRemoval()) {
                new AlertDialog.Builder(this).setTitle("Allow source file removal")
                        .setMessage("Select the source folder again and give Backup Dancer access to remove files after verifying their Drive copies.")
                        .setNegativeButton("Cancel", null)
                        .setPositiveButton("Choose folder", (dialog, which) -> pick(true)).show();
                return;
            }
            BackupStore.Settings settings = new BackupStore.Settings(backupName, source, path,
                    old != null && old.settings().paused(), wifi.isChecked(), minutes, mode == CHANGE, mirror.isChecked(),
                    exclusions.getText().toString(), driveFolder == null ? "" : driveFolder.id(),
                    driveFolder == null ? "" : driveFolder.name(), moving);
            if (moving && (old == null || !old.settings().moveFiles() || !old.settings().source().equals(source))) {
                new AlertDialog.Builder(this).setTitle("Move files to Drive?")
                        .setMessage("Newly backed-up files will be removed from the source after Backup Dancer verifies the Drive copies. Source providers may delete them permanently.")
                        .setNegativeButton("Cancel", null)
                        .setPositiveButton("Save move job", (dialog, which) -> saveJob(old, settings)).show();
            } else {
                saveJob(old, settings);
            }
        } catch (NumberFormatException error) {
            interval.setError("Enter a number of minutes.");
        } catch (IllegalArgumentException error) {
            toast(error.getMessage());
        }
    }

    private void saveJob(BackupStore.Job old, BackupStore.Settings settings) {
        try {
            BackupStore.Job job = store.save(editing, settings);
            if (old != null && (directDestination(old.settings()) || directDestination(settings))
                    && (!old.settings().destination().equals(settings.destination())
                    || !old.settings().driveParent().equals(settings.driveParent()))) {
                toast("Destination changed. Existing Drive copies stay where they are.");
            }
            if (old != null) BackupAlerts.clear(this, old.id(), BackupAlerts.Kind.values());
            if (old != null) releaseUnused(old.settings().source());
            releaseUnused(settings.source());
            pickedGrant = "";
            safelySchedule(() -> BackupService.configure(this, job));
            showJobs();
        } catch (IllegalArgumentException error) {
            toast(error.getMessage());
        }
    }

    private void updateFolderPicker(DriveFolderPicker.State state) {
        if (editing < 0) return;
        if (state.consent() != null) {
            drivePicker.launched();
            destinationPicker.launch(new IntentSenderRequest.Builder(state.consent()).build());
            return;
        }
        if (state.folder() != null) {
            driveFolder = state.folder();
            destination.setText("");
            updateDestinationFolder();
            drivePicker.reset();
            return;
        }
        browseDrive.setEnabled(!state.busy());
        useDriveRoot.setEnabled(!state.busy());
        pickerMessage.setText(state.message());
        pickerMessage.setVisibility(state.message().isEmpty() ? View.GONE : View.VISIBLE);
    }

    private void updateDestinationFolder() {
        driveFolderLabel.setText(driveFolder == null ? getString(R.string.drive_path_from_root)
                : getString(R.string.drive_path_from_folder, driveFolder.name()));
        destination.setHint(driveFolder == null ? R.string.drive_path_example : R.string.drive_optional_subfolder);
        useDriveRoot.setVisibility(driveFolder == null ? View.GONE : View.VISIBLE);
    }

    private static boolean directDestination(BackupStore.Settings settings) {
        return !settings.driveParent().isEmpty() && settings.destination().isEmpty();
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
                    BackupAlerts.clear(this, id, BackupAlerts.Kind.values());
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
        int needed = 0;
        for (BackupStore.Job job : store.jobs()) {
            if (!job.settings().source().equals(uri)) continue;
            needed |= READ;
            if (job.settings().moveFiles()) needed |= WRITE;
        }
        for (var grant : getContentResolver().getPersistedUriPermissions()) {
            if (!grant.getUri().toString().equals(uri)) continue;
            int granted = (grant.isReadPermission() ? READ : 0) | (grant.isWritePermission() ? WRITE : 0);
            int release = granted & ~needed;
            if (release == 0) return;
            try {
                getContentResolver().releasePersistableUriPermission(grant.getUri(), release);
            } catch (SecurityException ignored) {
                // The provider has already dropped the grant.
            }
            return;
        }
    }

    private boolean sourceAllowsRemoval() {
        for (var grant : getContentResolver().getPersistedUriPermissions()) {
            if (grant.isWritePermission() && grant.getUri().toString().equals(source)) return true;
        }
        return false;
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

    private void pickedFolder(int result, Intent data) {
        boolean requestWrite = pickerWantsWrite;
        pickerWantsWrite = false;
        if (result == RESULT_OK && data != null && editing >= 0) {
            Uri folder = data.getData();
            if (folder == null) return;
            try {
                int granted = requestWrite && (data.getFlags() & WRITE) != 0 ? READ | WRITE : READ;
                getContentResolver().takePersistableUriPermission(folder, granted);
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

    private void updateDriveConnection(DriveConnection.Status status) {
        if (editing >= 0) return;
        var preferences = DriveAccount.preferences(this);
        boolean linked = !preferences.getString("account", "").isEmpty();
        String email = preferences.getString("email", "");
        boolean retry = status.phase() == DriveConnection.Phase.FAILED
                || status.phase() == DriveConnection.Phase.INCOMPLETE;
        String label = switch (status.phase()) {
            case SIGN_IN, CONSENT -> "Waiting for Google sign-in…";
            case VERIFYING -> "Verifying Drive access…";
            case FAILED, INCOMPLETE -> "Try again";
            default -> linked ? "Google Drive connected" : "Connect Google Drive";
        };
        driveButton.setText(label);
        driveButton.setEnabled(!status.busy());

        String message = status.message();
        if (linked && !status.busy()) {
            String account = retry
                    ? email.isEmpty() ? "A previously verified account is still saved." : "Previously verified: " + email
                    : email.isEmpty() ? "Drive access verified." : "Drive access verified for " + email;
            message = message.isEmpty() ? account : message + "\n" + account;
        }
        driveStatus.setText(message);
        driveStatus.setVisibility(message.isEmpty() ? View.GONE : View.VISIBLE);
    }

    private void showDriveConnection() {
        var status = drive.status().getValue();
        var preferences = DriveAccount.preferences(this);
        boolean linked = !preferences.getString("account", "").isEmpty();
        if (!linked || status.phase() == DriveConnection.Phase.FAILED
                || status.phase() == DriveConnection.Phase.INCOMPLETE) {
            drive.connect();
            return;
        }
        new AlertDialog.Builder(this).setTitle("Google Drive connected")
                .setMessage(driveStatus.getText())
                .setNegativeButton("OK", null)
                .setPositiveButton("Reconnect", (dialog, which) -> drive.connect())
                .show();
    }

    private void showSettings() {
        String currentTheme = AppTheme.choice(this).label;
        new AlertDialog.Builder(this).setTitle("Settings")
                .setItems(new String[]{"Appearance · " + currentTheme, "Background backups", "Notifications"}, (dialog, selection) -> {
                    if (selection == 0) showThemePicker();
                    else if (selection == 1) showBackgroundSettings();
                    else showNotificationSettings();
                }).setNegativeButton("Done", null).show();
    }

    private void showNotificationSettings() {
        BackupAlerts.createChannels(this);
        ScrollView scroll = new ScrollView(this);
        LinearLayout options = column();
        options.setPadding(dp(20), dp(8), dp(20), dp(8));
        scroll.addView(options);
        notificationStatus = text("", 14, theme.muted());
        options.addView(notificationStatus);
        for (BackupAlerts.Kind kind : BackupAlerts.Kind.values()) {
            CheckBox option = check(options, kind.label, BackupAlerts.enabled(this, kind));
            option.setOnCheckedChangeListener((button, checked) -> BackupAlerts.setEnabled(this, kind, checked));
            TextView description = text(kind.description, 13, theme.muted());
            description.setPadding(dp(32), 0, 0, dp(10));
            options.addView(description);
        }
        notificationAccess = button("", this::openNotificationAccess);
        options.addView(notificationAccess);
        notificationDialog = new AlertDialog.Builder(this).setTitle("Notifications")
                .setView(scroll).setPositiveButton("Done", null).show();
        updateNotificationStatus();
    }

    private void updateNotificationStatus() {
        if (notificationDialog == null || !notificationDialog.isShowing()) return;
        boolean allowed = BackupAlerts.allowedByAndroid(this);
        notificationStatus.setText(getString(allowed ? R.string.notifications_allowed : R.string.notifications_blocked));
        notificationAccess.setText(getString(shouldRequestNotifications()
                ? R.string.notifications_allow : R.string.notifications_settings));
    }

    private boolean shouldRequestNotifications() {
        return Build.VERSION.SDK_INT >= 33 && !BackupAlerts.permissionGranted(this)
                && (!BackupAlerts.permissionRequested(this)
                || shouldShowRequestPermissionRationale(Manifest.permission.POST_NOTIFICATIONS));
    }

    private void openNotificationAccess() {
        if (Build.VERSION.SDK_INT >= 33 && shouldRequestNotifications()) {
            BackupAlerts.rememberPermissionRequest(this);
            notificationPermission.launch(Manifest.permission.POST_NOTIFICATIONS);
            return;
        }
        Intent intent = new Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS)
                .putExtra(Settings.EXTRA_APP_PACKAGE, getPackageName());
        try {
            startActivity(intent);
        } catch (ActivityNotFoundException error) {
            openAndroidSettings();
        }
    }

    private void showThemePicker() {
        AppTheme.Choice current = AppTheme.choice(this);
        new AlertDialog.Builder(this).setTitle("Appearance")
                .setSingleChoiceItems(AppTheme.Choice.labels(), current.ordinal(), (dialog, selection) -> {
                    AppTheme.Choice choice = AppTheme.Choice.values()[selection];
                    dialog.dismiss();
                    if (choice != current) {
                        AppTheme.setChoice(this, choice);
                        recreate();
                    }
                }).setNegativeButton("Cancel", null).show();
    }

    private boolean backgroundRestricted() {
        return Build.VERSION.SDK_INT >= 28 && getSystemService(ActivityManager.class).isBackgroundRestricted();
    }

    private void updateBackgroundStatus() {
        if (editing >= 0 || backgroundStatus == null) return;
        boolean restricted = backgroundRestricted();
        backgroundStatus.setText(getString(restricted ? R.string.background_restricted : R.string.background_allowed));
    }

    private void showBackgroundSettings() {
        String status = backgroundRestricted()
                ? "Android is restricting background work for Backup Dancer. Open app settings and check battery usage."
                : "Scheduled and file-change backups can run when you leave the app. Android decides when to start them.";
        new AlertDialog.Builder(this).setTitle("Background backups")
                .setMessage(status + "\n\nPaused and manual-only jobs don’t run automatically. "
                        + "If you force-stop the app, reopen it to resume automatic scheduling.")
                .setNeutralButton("Android app settings", (dialog, which) -> openAndroidSettings())
                .setPositiveButton("Done", null).show();
    }

    private void openAndroidSettings() {
        Intent intent = new Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS,
                Uri.fromParts("package", getPackageName(), null));
        try {
            startActivity(intent);
        } catch (ActivityNotFoundException error) {
            toast("Open Android Settings → Apps → Backup Dancer.");
        }
    }

    private boolean safelySchedule(Runnable action) {
        try {
            action.run();
            return true;
        } catch (IllegalStateException | IllegalArgumentException | SecurityException error) {
            toast(error.getMessage());
            return false;
        }
    }

    private LinearLayout column() {
        LinearLayout view = new LinearLayout(this);
        view.setOrientation(LinearLayout.VERTICAL);
        return view;
    }

    private LinearLayout panel() {
        LinearLayout panel = column();
        panel.setBackground(shape(theme.surface(), theme.line(), 16));
        panel.setPadding(dp(14), dp(12), dp(14), dp(12));
        LinearLayout.LayoutParams placement = new LinearLayout.LayoutParams(-1, -2);
        placement.topMargin = dp(12);
        content.addView(panel, placement);
        return panel;
    }

    private GradientDrawable shape(int fill, int line, int radius) {
        GradientDrawable shape = new GradientDrawable();
        shape.setColor(fill);
        shape.setCornerRadius(dp(radius));
        if (fill != line) shape.setStroke(dp(1), line);
        return shape;
    }

    private RippleDrawable ripple(int fill, int line, int radius) {
        return new RippleDrawable(ColorStateList.valueOf(ColorUtils.setAlphaComponent(theme.text(), 35)),
                shape(fill, line, radius), null);
    }

    private TextView heading(String value, int size) {
        TextView view = text(value, size, theme.text());
        view.setTypeface(Typeface.DEFAULT, Typeface.BOLD);
        return view;
    }

    private TextView caption(String value) {
        TextView view = text(value, 11, theme.accent());
        view.setTypeface(Typeface.DEFAULT, Typeface.BOLD);
        view.setLetterSpacing(0.13f);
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
        return button(value, action, false);
    }

    private Button primaryButton(String value, Runnable action) {
        return button(value, action, true);
    }

    private Button button(String value, Runnable action, boolean primary) {
        Button button = new Button(this);
        button.setText(value);
        button.setAllCaps(false);
        button.setTextSize(14);
        button.setMinimumWidth(0);
        button.setMinWidth(0);
        button.setMinimumHeight(dp(48));
        button.setMinHeight(dp(48));
        button.setPadding(dp(9), dp(4), dp(9), dp(4));
        button.setStateListAnimator(null);
        int[] disabled = {-android.R.attr.state_enabled};
        StateListDrawable backgrounds = new StateListDrawable();
        backgrounds.addState(disabled, shape(theme.inset(), theme.inset(), 11));
        int fill = primary ? theme.accent() : theme.inset();
        backgrounds.addState(new int[0], ripple(fill, primary ? fill : theme.line(), 11));
        button.setBackground(backgrounds);
        button.setTextColor(new ColorStateList(new int[][]{disabled, new int[0]},
                new int[]{theme.muted(), primary ? theme.accentText() : theme.text()}));
        button.setOnClickListener(view -> action.run());
        return button;
    }

    private void addAction(LinearLayout row, View action) {
        LinearLayout.LayoutParams placement = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1);
        if (row.getChildCount() > 0) placement.setMarginStart(dp(6));
        row.addView(action, placement);
    }

    private EditText field(LinearLayout parent, String label, String value, int input) {
        TextView title = text(label, 14, theme.muted());
        title.setPadding(0, dp(10), 0, 0);
        parent.addView(title);
        EditText field = new EditText(this);
        field.setInputType(input);
        field.setText(value);
        title.setLabelFor(field.getId() == View.NO_ID ? View.generateViewId() : field.getId());
        field.setId(title.getLabelFor());
        parent.addView(field);
        return field;
    }

    private CheckBox check(LinearLayout panel, String label, boolean checked) {
        CheckBox view = new CheckBox(this);
        view.setText(label);
        view.setChecked(checked);
        panel.addView(view);
        return view;
    }

    private int dp(int value) {
        return Math.round(value * getResources().getDisplayMetrics().density);
    }

    private void toast(String message) {
        Toast.makeText(this, message, Toast.LENGTH_LONG).show();
    }
}
