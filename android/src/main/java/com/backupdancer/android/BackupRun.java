package com.backupdancer.android;

import android.content.Context;
import android.net.ConnectivityManager;
import android.net.Uri;

import org.json.JSONObject;

import java.io.IOException;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;
import java.util.function.Consumer;
import java.util.function.LongConsumer;

final class BackupRun {
    record Outcome(int uploaded, String issue) {}
    record Progress(int filesDone, int filesTotal, long bytesDone, long bytesTotal) {
        static final Progress SCANNING = new Progress(0, 0, 0, -1);
    }

    private static final int DELETE_LIMIT = 100;
    private final Context context;
    private final BackupStore store;
    private final BackupStore.Job job;
    private final DriveClient drive;
    private final DocumentTree tree;
    private final Consumer<Progress> progress;

    BackupRun(Context context, BackupStore.Job job, String token, Consumer<Progress> progress) {
        this(context, job,
                new DriveClient(context.getSystemService(ConnectivityManager.class), job.settings().wifi(),
                        token, () -> BackupStore.get(context).check(job)),
                new DocumentTree(context.getContentResolver(), Uri.parse(job.settings().source()),
                        job.settings().exclusions(), () -> BackupStore.get(context).check(job)), progress);
    }

    BackupRun(Context context, BackupStore.Job job, DriveClient drive, DocumentTree tree) {
        this(context, job, drive, tree, ignored -> {});
    }

    BackupRun(Context context, BackupStore.Job job, DriveClient drive, DocumentTree tree, Consumer<Progress> progress) {
        this.context = context;
        this.store = BackupStore.get(context);
        this.job = job;
        this.drive = drive;
        this.tree = tree;
        this.progress = progress;
    }

    Outcome run() throws Exception {
        String expectedAccount = DriveAccount.preferences(context).getString("account", "");
        if (!drive.account().getString("permissionId").equals(expectedAccount)) {
            throw new IOException("Google Drive account changed. Reconnect the original account.");
        }
        status("Checking files…");
        Map<String, DocumentTree.Entry> local = tree.scan();
        Map<String, BackupStore.Item> known = store.items(job.id());
        String root = root(known);

        List<String> failures = new ArrayList<>();
        for (DocumentTree.Entry entry : local.values()) {
            if (!entry.folder()) continue;
            store.check(job);
            BackupStore.Item before = known.get(entry.path());
            String parent = parentId(entry, root, known);
            if (before != null && !before.folder()) {
                failures.add(entry.path() + " changed between a file and a folder");
            } else if (parent == null) {
                failures.add("Could not open the Drive folder for " + entry.path());
            } else {
                syncFolder(known, entry, before, parent);
            }
        }

        List<DocumentTree.Entry> transfers = new ArrayList<>();
        for (DocumentTree.Entry entry : local.values()) {
            if (entry.folder()) continue;
            store.check(job);
            BackupStore.Item before = known.get(entry.path());
            if (before != null && before.folder()) {
                failures.add(entry.path() + " changed between a file and a folder");
            } else if (parentId(entry, root, known) == null) {
                failures.add("Could not open the Drive folder for " + entry.path());
            } else if (before == null || before.size() < 0 || entry.modified() <= 0
                    || before.modified() != entry.modified() || before.size() != entry.size()) {
                transfers.add(entry);
            }
        }

        int uploaded = 0;
        long bytes = 0;
        long total = transfers.stream().anyMatch(entry -> entry.size() < 0) ? -1
                : transfers.stream().mapToLong(DocumentTree.Entry::size).sum();
        for (DocumentTree.Entry entry : transfers) {
            store.check(job);
            long previousBytes = bytes;
            int previousFiles = uploaded;
            progress.accept(new Progress(uploaded, transfers.size(), bytes, total));
            status("Uploading " + entry.name());
            try {
                bytes += syncFile(entry, known.get(entry.path()), parentId(entry, root, known),
                        sent -> progress.accept(new Progress(previousFiles, transfers.size(), previousBytes + sent, total)));
                uploaded++;
                progress.accept(new Progress(uploaded, transfers.size(), bytes, total));
            } catch (DriveClient.Rejected error) {
                if (error.code == 401 || error.code == 404 || error.code == 409) throw error;
                failures.add(entry.name() + ": " + error.getMessage());
            } catch (java.io.FileNotFoundException error) {
                failures.add(entry.name() + " is no longer readable");
            } catch (IOException error) {
                if (!entry.virtual()) throw error;
                failures.add(entry.name() + " cannot be exported from its file provider");
            }
        }
        String pending = "";
        if (job.settings().mirror() && failures.isEmpty()) pending = mirrorDeletes(local, known);
        if (!failures.isEmpty()) {
            String issue = failures.size() + " item(s) skipped · " + failures.get(failures.size() - 1);
            status(issue);
            return new Outcome(uploaded, issue);
        }
        String issue = pending.isEmpty() ? "" : "Review pending deletions.";
        store.finished(job, pending.isEmpty() ? uploaded == 0 ? "Up to date" : uploaded + " file(s) backed up"
                : "Review pending deletions", pending);
        return new Outcome(uploaded, issue);
    }

    private String parentId(DocumentTree.Entry entry, String root, Map<String, BackupStore.Item> known) {
        if (entry.parent().isEmpty()) return root;
        BackupStore.Item parent = known.get(entry.parent());
        return parent != null && parent.folder() && parent.modified() == 1 ? parent.remote() : null;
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

    private long syncFile(DocumentTree.Entry entry, BackupStore.Item before, String parent, LongConsumer sent)
            throws Exception {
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
        try (InputStream content = tree.open(entry)) {
            drive.upload(id, exists, parent, entry.name(), entry.mime(), length, content, resume,
                    url -> store.session(job, entry.path(), url == null ? null
                            : new BackupStore.Session(id, length, entry.modified(), url)), sent);
        }
        store.put(job, new BackupStore.Item(entry.path(), id, false, length, entry.modified()));
        store.session(job, entry.path(), null);
        return length;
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
