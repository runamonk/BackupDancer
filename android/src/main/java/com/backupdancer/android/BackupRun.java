package com.backupdancer.android;

import android.content.Context;
import android.net.ConnectivityManager;
import android.net.Uri;
import android.text.format.Formatter;

import org.json.JSONObject;

import java.io.IOException;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;

final class BackupRun {
    private static final int DELETE_LIMIT = 100;
    private final Context context;
    private final BackupStore store;
    private final BackupStore.Job job;
    private final DriveClient drive;
    private final DocumentTree tree;

    BackupRun(Context context, BackupStore.Job job, String token) {
        this(context, job,
                new DriveClient(context.getSystemService(ConnectivityManager.class), job.settings().wifi(),
                        token, () -> BackupStore.get(context).check(job)),
                new DocumentTree(context.getContentResolver(), Uri.parse(job.settings().source()),
                        job.settings().exclusions(), () -> BackupStore.get(context).check(job)));
    }

    BackupRun(Context context, BackupStore.Job job, DriveClient drive, DocumentTree tree) {
        this.context = context;
        this.store = BackupStore.get(context);
        this.job = job;
        this.drive = drive;
        this.tree = tree;
    }

    void run() throws Exception {
        String expectedAccount = DriveAccount.preferences(context).getString("account", "");
        if (!drive.account().getString("permissionId").equals(expectedAccount)) {
            throw new IOException("Google Drive account changed. Reconnect the original account.");
        }
        status("Checking files…");
        Map<String, DocumentTree.Entry> local = tree.scan();
        Map<String, BackupStore.Item> known = store.items(job.id());
        String root = root(known);

        int uploaded = 0;
        int failed = 0;
        int index = 0;
        String failure = "";
        for (DocumentTree.Entry entry : local.values()) {
            store.check(job);
            index++;
            BackupStore.Item before = known.get(entry.path());
            if (before != null && before.folder() != entry.folder()) {
                failed++;
                failure = entry.path() + " changed between a file and a folder";
                continue;
            }
            BackupStore.Item parent = known.get(entry.parent());
            String parentId = entry.parent().isEmpty() ? root : parent == null ? null : parent.remote();
            if (parentId == null || (!entry.parent().isEmpty() && parent.modified() != 1)) {
                failed++;
                failure = "Could not open the Drive folder for " + entry.path();
                continue;
            }
            if (entry.folder()) {
                syncFolder(known, entry, before, parentId);
                continue;
            }
            if (before != null && before.size() >= 0 && entry.modified() > 0
                    && before.modified() == entry.modified() && before.size() == entry.size()) continue;
            String label = index + "/" + local.size() + " · " + entry.name();
            try {
                syncFile(tree, entry, before, parentId, label);
                uploaded++;
            } catch (DriveClient.Rejected error) {
                if (error.code == 401 || error.code == 404 || error.code == 409) throw error;
                failed++;
                failure = entry.name() + ": " + error.getMessage();
            } catch (java.io.FileNotFoundException error) {
                failed++;
                failure = entry.name() + " is no longer readable";
            } catch (IOException error) {
                if (!entry.virtual()) throw error;
                failed++;
                failure = entry.name() + " cannot be exported from its file provider";
            }
        }
        String pending = "";
        if (job.settings().mirror() && failed == 0) pending = mirrorDeletes(local, known);
        if (failed != 0) {
            status(failed + " item(s) skipped · " + failure);
        } else {
            store.finished(job, pending.isEmpty() ? uploaded == 0 ? "Up to date" : uploaded + " file(s) backed up"
                    : "Review pending deletions", pending);
        }
    }

    private String root(Map<String, BackupStore.Item> known) throws Exception {
        BackupStore.Item existing = known.get("");
        JSONObject remote = existing == null ? null : drive.file(existing.remote());
        if (existing != null && remote == null && existing.modified() == 1) {
            store.resetItems(job);
            known.clear();
            existing = null;
        }
        String requested = job.settings().destination();
        if (remote != null && requested.equals(job.placed())) return existing.remote();
        String[] path = requested.split("/");
        String parent = "root";
        for (int index = 0; index < path.length - 1; index++) parent = drive.parent(parent, path[index]);
        String name = path[path.length - 1];
        if (existing == null) {
            existing = new BackupStore.Item("", drive.id(), true, -1, 0);
            store.put(job, existing);
        }
        if (remote == null) drive.folder(existing.remote(), parent, name);
        else drive.move(existing.remote(), remote, parent, name);
        BackupStore.Item placed = new BackupStore.Item("", existing.remote(), true, -1, 1);
        store.put(job, placed);
        known.put("", placed);
        store.update(job, "placed", requested);
        return placed.remote();
    }

    private void syncFolder(Map<String, BackupStore.Item> known, DocumentTree.Entry entry,
                            BackupStore.Item before, String parentId) throws Exception {
        if (before != null && before.modified() == 1) {
            if (drive.file(before.remote()) != null) return;
            for (String path : new ArrayList<>(known.keySet())) {
                if (!path.equals(entry.path()) && !path.startsWith(entry.path() + "/")) continue;
                store.forget(job, path);
                known.remove(path);
            }
            before = null;
        }
        if (before == null) {
            before = new BackupStore.Item(entry.path(), drive.id(), true, -1, 0);
            store.put(job, before);
        }
        drive.folder(before.remote(), parentId, entry.name());
        BackupStore.Item confirmed = new BackupStore.Item(entry.path(), before.remote(), true, -1, 1);
        store.put(job, confirmed);
        known.put(entry.path(), confirmed);
    }

    private void syncFile(DocumentTree tree, DocumentTree.Entry entry, BackupStore.Item before,
                          String parent, String label) throws Exception {
        long length = tree.size(entry);
        boolean exists = before != null && drive.file(before.remote()) != null;
        if (before == null || (!exists && before.modified() >= 0)) {
            before = new BackupStore.Item(entry.path(), drive.id(), false, -1, -1);
            store.put(job, before);
        }
        String id = before.remote();
        BackupStore.Session session = store.session(job, entry.path());
        String resume = session != null && id.equals(session.remote()) && session.size() == length
                && entry.modified() > 0 && session.modified() == entry.modified() ? session.url() : null;
        status("Uploading " + label);
        try (InputStream content = tree.open(entry)) {
            drive.upload(id, exists, parent, entry.name(), entry.mime(), length, content, resume,
                    url -> store.session(job, entry.path(), url == null ? null
                            : new BackupStore.Session(id, length, entry.modified(), url)), bytes -> {
                try {
                    status("Uploading " + label + " · " + Formatter.formatShortFileSize(context, bytes)
                            + " / " + Formatter.formatShortFileSize(context, length));
                } catch (java.io.InterruptedIOException stopped) {
                    // The next upload check stops the superseded run.
                }
            });
        }
        store.put(job, new BackupStore.Item(entry.path(), id, false, length, entry.modified()));
        store.session(job, entry.path(), null);
    }

    private String mirrorDeletes(Map<String, DocumentTree.Entry> local, Map<String, BackupStore.Item> known)
            throws Exception {
        List<BackupStore.Item> missing = new ArrayList<>();
        MessageDigest digest = MessageDigest.getInstance("SHA-256");
        for (BackupStore.Item item : known.values()) {
            if (item.folder() || local.containsKey(item.path())) continue;
            missing.add(item);
            digest.update(item.remote().getBytes(StandardCharsets.UTF_8));
            digest.update((byte) 0);
        }
        if (missing.isEmpty()) return "";
        String key = android.util.Base64.encodeToString(digest.digest(), android.util.Base64.NO_WRAP);
        boolean hasFiles = local.values().stream().anyMatch(entry -> !entry.folder());
        if ((!hasFiles || missing.size() > DELETE_LIMIT) && !key.equals(job.approved())) {
            return key;
        }
        for (BackupStore.Item item : missing) {
            status("Trashing " + item.path());
            drive.trash(item.remote());
            store.forget(job, item.path());
        }
        return "";
    }

    private void status(String value) throws java.io.InterruptedIOException {
        store.update(job, "status", value);
    }
}
