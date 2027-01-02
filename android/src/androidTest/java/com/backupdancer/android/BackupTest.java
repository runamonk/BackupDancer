package com.backupdancer.android;

import android.Manifest;
import android.app.NotificationManager;
import android.app.job.JobInfo;
import android.app.job.JobScheduler;
import android.content.Context;
import android.content.pm.ApplicationInfo;
import android.net.NetworkCapabilities;
import android.os.Build;
import android.os.SystemClock;

import androidx.test.platform.app.InstrumentationRegistry;

import org.json.JSONArray;
import org.json.JSONObject;
import org.junit.After;
import org.junit.Before;
import org.junit.Test;

import java.io.ByteArrayInputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.InterruptedIOException;
import java.net.HttpURLConnection;
import java.net.URL;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.UUID;
import java.util.function.LongConsumer;

import static org.junit.Assert.*;

public final class BackupTest {
    private final List<Integer> jobs = new ArrayList<>();
    private final String testPath = "instrumentation-" + UUID.randomUUID();
    private Context context;
    private BackupStore store;
    private String originalAccount;

    @Before public void setUp() {
        context = InstrumentationRegistry.getInstrumentation().getTargetContext();
        assertTrue((context.getApplicationInfo().flags & ApplicationInfo.FLAG_DEBUGGABLE) != 0);
        store = BackupStore.get(context);
        originalAccount = DriveAccount.preferences(context).getString("account", null);
        DriveAccount.preferences(context).edit().putString("account", "test-account").commit();
    }

    @After public void tearDown() {
        for (int id : jobs) {
            BackupService.cancel(context, id);
            store.remove(id);
        }
        var preferences = DriveAccount.preferences(context).edit();
        if (originalAccount == null) preferences.remove("account");
        else preferences.putString("account", originalAccount);
        preferences.commit();
    }

    @Test public void pauseEditResumeWhileAnotherJobRuns() throws Exception {
        BackupStore.Job camera = add("Camera", true, 60, false);
        BackupStore.Job docs = add("Receipts", false, 0, false);
        BackupService.configure(context, camera);
        JobScheduler scheduler = context.getSystemService(JobScheduler.class);
        JobInfo automatic = scheduler.getPendingJob(camera.id() * 2);
        assertTrue(automatic.isPeriodic());
        if (android.os.Build.VERSION.SDK_INT >= 31) {
            assertTrue(automatic.getRequiredNetwork().hasTransport(NetworkCapabilities.TRANSPORT_WIFI));
        }
        assertNull(scheduler.getPendingJob(docs.id() * 2));
        // Verify scheduling before bypassing authorization with an in-memory Drive.
        BackupService.cancel(context, camera.id());
        BackupService.restoreSchedule(context, camera);
        assertNotNull(scheduler.getPendingJob(camera.id() * 2));
        BackupService.cancel(context, camera.id());

        FakeDrive drive = new FakeDrive();
        Tree cameraFiles = new Tree("photo.jpg");
        drive.afterWrite = () -> store.pause(camera.id(), true);
        try {
            new BackupRun(context, camera, drive, cameraFiles).run();
            fail("The paused run should not commit a successful result.");
        } catch (InterruptedIOException expected) {
            assertTrue(store.job(camera.id()).settings().paused());
        }
        drive.afterWrite = null;
        new BackupRun(context, docs, drive, new Tree("receipt.pdf")).run();
        assertTrue(store.job(docs.id()).success() > 0);

        var edited = store.save(camera.id(), settings("Camera 2026", true, true, 60, false));
        assertTrue(edited.settings().paused());
        assertEquals("", edited.status());
        cameraRun(drive, cameraFiles, store.pause(camera.id(), false));
        assertEquals(1, drive.count("photo.jpg"));
        assertEquals(1, drive.count("receipt.pdf"));
        assertEquals(1, drive.count("Camera 2026"));
        assertEquals(0, drive.count("Camera"));
        assertTrue(store.job(camera.id()).success() > 0);
    }

    @Test public void interruptedUploadKeepsDriveIdAndMirrorRequiresApprovalForEmptySource() throws Exception {
        BackupStore.Job job = add("Files", true, 0, false);
        FakeDrive drive = new FakeDrive();
        Tree files = new Tree("notes.txt");
        drive.dropAfterWrite = true;
        try {
            cameraRun(drive, files, job);
            fail("Expected a lost upload acknowledgment.");
        } catch (DriveClient.RetryLater expected) {
            assertEquals(1, drive.count("notes.txt"));
        }
        String remote = store.items(job.id()).get("notes.txt").remote();
        assertNotNull(store.session(job, "notes.txt"));
        cameraRun(drive, files, store.job(job.id()));
        assertEquals(remote, store.items(job.id()).get("notes.txt").remote());
        assertEquals("fake-session-" + remote, drive.resumed);
        assertNull(store.session(job, "notes.txt"));
        assertEquals(1, drive.count("notes.txt"));

        files.entries.clear();
        cameraRun(drive, files, store.job(job.id()));
        assertEquals(1, drive.count("notes.txt"));
        var mirror = store.save(job.id(), settings("Files", false, true, 0, true));
        cameraRun(drive, files, mirror);
        assertFalse(store.job(job.id()).pending().isEmpty());
        assertEquals(1, drive.count("notes.txt"));
        store.approve(job.id());
        cameraRun(drive, files, store.job(job.id()));
        assertEquals(0, drive.count("notes.txt"));
    }

    @Test public void driveUpdateMethodIsSupported() throws Exception {
        HttpURLConnection connection = (HttpURLConnection) new URL("https://www.googleapis.com").openConnection();
        try {
            connection.setRequestMethod("PATCH");
            assertEquals("PATCH", connection.getRequestMethod());
        } finally {
            connection.disconnect();
        }
    }

    @Test public void progressCountsOnlyFilesThatNeedUploading() throws Exception {
        BackupStore.Job job = add("Progress", false, 0, false);
        FakeDrive drive = new FakeDrive();
        Tree tree = new Tree("unchanged.jpg");
        cameraRun(drive, tree, job);
        tree.add("new-one.jpg");
        tree.add("new-two.jpg");

        List<BackupRun.Progress> updates = new ArrayList<>();
        BackupRun.Outcome outcome = new BackupRun(context, store.job(job.id()), drive, tree, updates::add).run();
        assertEquals(2, outcome.uploaded());
        assertEquals(new BackupRun.Progress(0, 2, 0, 2), updates.get(0));
        assertEquals(new BackupRun.Progress(2, 2, 2, 2), updates.get(updates.size() - 1));
        assertEquals(1, drive.count("unchanged.jpg"));
    }

    @Test public void attentionNotificationsRespectSettingsAndDoNotRepeatAfterDismissal() throws Exception {
        if (Build.VERSION.SDK_INT >= 33 && !BackupAlerts.permissionGranted(context)) {
            InstrumentationRegistry.getInstrumentation().getUiAutomation()
                    .grantRuntimePermission(context.getPackageName(), Manifest.permission.POST_NOTIFICATIONS);
        }
        BackupStore.Job job = add("Alerts", false, 0, false);
        NotificationManager manager = context.getSystemService(NotificationManager.class);
        BackupAlerts.Kind kind = BackupAlerts.Kind.ATTENTION;
        boolean initial = BackupAlerts.enabled(context, kind);
        try {
            BackupAlerts.setEnabled(context, kind, false);
            BackupAlerts.post(context, job, kind, "Reconnect Drive.");
            assertFalse(hasAlert(manager, job, kind));

            BackupAlerts.setEnabled(context, kind, true);
            BackupAlerts.post(context, job, kind, "Reconnect Drive.");
            assertTrue(waitForAlert(manager, job, kind, true, 3000));
            manager.cancel(kind.channel, job.id());
            assertTrue(waitForAlert(manager, job, kind, false, 3000));
            BackupAlerts.post(context, job, kind, "Reconnect Drive.");
            assertFalse(waitForAlert(manager, job, kind, true, 600));

            BackupAlerts.clear(context, job.id(), kind);
            BackupAlerts.post(context, job, kind, "Reconnect Drive.");
            assertTrue(waitForAlert(manager, job, kind, true, 3000));
        } finally {
            BackupAlerts.clear(context, job.id(), kind);
            BackupAlerts.setEnabled(context, kind, initial);
        }
    }

    private boolean waitForAlert(NotificationManager manager, BackupStore.Job job, BackupAlerts.Kind kind,
                                 boolean expected, long timeout) {
        long deadline = SystemClock.elapsedRealtime() + timeout;
        do {
            if (hasAlert(manager, job, kind) == expected) return true;
            SystemClock.sleep(25);
        } while (SystemClock.elapsedRealtime() < deadline);
        return false;
    }

    private boolean hasAlert(NotificationManager manager, BackupStore.Job job, BackupAlerts.Kind kind) {
        for (var alert : manager.getActiveNotifications()) {
            if (alert.getId() == job.id() && kind.channel.equals(alert.getTag())) return true;
        }
        return false;
    }

    @Test public void changeModeWatchesTheFolderProviderAndMediaStoreUntilPaused() {
        BackupStore.Job job = store.save(0, new BackupStore.Settings("Changes",
                "content://com.android.externalstorage.documents/tree/primary%3ADCIM%2FCamera",
                testPath + "/Changes", false, true, 60, true, false, ""));
        jobs.add(job.id());
        JobScheduler scheduler = context.getSystemService(JobScheduler.class);
        BackupService.configure(context, job);
        int changeJobId = Integer.MAX_VALUE - job.id();
        JobInfo watch = scheduler.getPendingJob(changeJobId);
        assertNotNull(watch);
        assertFalse(watch.isPeriodic());
        assertEquals(2, watch.getTriggerContentUris().length);
        assertEquals("media", watch.getTriggerContentUris()[0].getUri().getAuthority());
        assertEquals("com.android.externalstorage.documents", watch.getTriggerContentUris()[1].getUri().getAuthority());
        assertEquals(3_600_000, scheduler.getPendingJob(job.id() * 2).getIntervalMillis());

        scheduler.cancel(changeJobId);
        BackupService.restoreSchedule(context, job);
        assertNotNull(scheduler.getPendingJob(changeJobId));
        BackupService.configure(context, store.pause(job.id(), true));
        assertNull(scheduler.getPendingJob(changeJobId));
        assertNull(scheduler.getPendingJob(job.id() * 2));
    }

    @Test public void resumedUploadStartsAtTheByteDriveConfirmed() throws Exception {
        int chunk = 1024 * 1024;
        String sessionUrl = "https://www.googleapis.com/upload/drive/v3/files?upload_id=test";
        byte[] contents = new byte[chunk + 1];
        contents[chunk] = 42;
        List<Long> progress = new ArrayList<>();
        DriveClient drive = new DriveClient(null, true, "token", () -> {}) {
            @Override Response send(String method, String address, String type, byte[] body, int length,
                                    String range, String uploadMime, long uploadLength) {
                assertEquals(sessionUrl, address);
                assertEquals("PUT", method);
                if (length == 0) {
                    assertEquals("bytes */1048577", range);
                    return new Response(308, "", null, "bytes=0-1048575");
                }
                assertEquals("bytes 1048576-1048576/1048577", range);
                assertEquals(1, length);
                assertEquals(42, body[0]);
                return new Response(200, "{}", null, null);
            }
        };
        drive.upload("test-file", false, "root", "photo.jpg", "image/jpeg", contents.length,
                new ByteArrayInputStream(contents), sessionUrl, url -> {
                    throw new IOException("Expected to reuse the original upload session.");
                }, progress::add);
        assertEquals(List.of((long) chunk, (long) contents.length), progress);
    }

    private void cameraRun(FakeDrive drive, Tree files, BackupStore.Job job) throws Exception {
        new BackupRun(context, job, drive, files).run();
    }

    private BackupStore.Job add(String name, boolean wifi, int minutes, boolean mirror) {
        BackupStore.Job job = store.save(0, settings(name, false, wifi, minutes, mirror));
        jobs.add(job.id());
        return job;
    }

    private BackupStore.Settings settings(String name, boolean paused, boolean wifi, int minutes, boolean mirror) {
        return new BackupStore.Settings(name, "test-uri", testPath + "/" + name, paused, wifi, minutes, false, mirror, "");
    }

    private static final class Tree extends DocumentTree {
        final Map<String, Entry> entries = new LinkedHashMap<>();

        Tree(String file) {
            super(null, null, "", () -> {});
            add(file);
        }

        void add(String file) {
            entries.put(file, new Entry(null, file, "", file, "application/octet-stream", 1, 10, false));
        }

        @Override Map<String, Entry> scan() { return entries; }
        @Override InputStream open(Entry entry) { return new ByteArrayInputStream(new byte[]{1}); }
    }

    private static final class FakeDrive extends DriveClient {
        final Map<String, JSONObject> files = new LinkedHashMap<>();
        int next;
        boolean dropAfterWrite;
        Runnable afterWrite;
        String resumed;

        FakeDrive() { super(null, false, "token", () -> {}); }

        @Override JSONObject account() throws Exception {
            return new JSONObject().put("permissionId", "test-account");
        }

        @Override String id() { return Integer.toString(++next); }
        @Override String parent(String parent, String name) { return parent + "/" + name; }
        @Override JSONObject file(String id) { return files.get(id); }

        @Override void folder(String id, String parent, String name) throws Exception {
            move(id, null, parent, name);
        }

        @Override void move(String id, JSONObject current, String parent, String name) throws Exception {
            files.put(id, new JSONObject().put("name", name).put("parents", new JSONArray().put(parent)));
        }

        @Override void upload(String id, boolean exists, String parent, String name, String mime,
                              long size, InputStream content, String resumeUrl, SaveSession saveSession,
                              LongConsumer progress) throws Exception {
            assertEquals(exists, files.containsKey(id));
            assertEquals(1, content.read());
            resumed = resumeUrl;
            if (resumeUrl == null) saveSession.save("fake-session-" + id);
            move(id, null, parent, name);
            if (afterWrite != null) afterWrite.run();
            if (dropAfterWrite) {
                dropAfterWrite = false;
                throw new RetryLater("Connection interrupted");
            }
            progress.accept(size);
        }

        @Override void trash(String id) { files.remove(id); }
        long count(String name) {
            return files.values().stream().filter(file -> name.equals(file.optString("name"))).count();
        }
    }
}
