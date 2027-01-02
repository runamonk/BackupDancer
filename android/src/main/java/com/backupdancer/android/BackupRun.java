package com.backupdancer.android;

import android.content.Context;
import android.net.ConnectivityManager;
import android.net.Uri;
import android.os.SystemClock;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.IOException;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.function.Consumer;

final class BackupRun {
    record Outcome(int uploaded, String issue) {}
    record Progress(int filesDone, int filesTotal, long bytesDone, long bytesTotal,
                    long bytesSent, long startedAt) {
        static final Progress SCANNING = new Progress(0, 0, 0, -1, 0, 0);
        private static final long MIN_SAMPLE_MS = 3_000;
        // Like Windows, count per-file overhead so batches of tiny files don't get a misleading ETA.
        private static final long FILE_COST = 1L << 20;

        long averageBytesPerSecond(long now) {
            long elapsed = now - startedAt;
            if (filesDone >= filesTotal || bytesSent == 0 || elapsed < MIN_SAMPLE_MS) return 0;
            return Math.round(bytesSent * 1_000.0 / elapsed);
        }

        long estimatedSeconds(long now) {
            long elapsed = now - startedAt;
            if (filesDone >= filesTotal || bytesTotal < 0 || elapsed < MIN_SAMPLE_MS) return 0;
            long done = bytesSent + filesDone * FILE_COST;
            if (done == 0) return 0;
            long remaining = Math.max(0, bytesTotal - bytesDone) + (filesTotal - filesDone) * FILE_COST;
            return (long) Math.ceil((elapsed / 1_000.0) * remaining / done);
        }
    }

    private static final class TransferMeter {
        final long startedAt = SystemClock.elapsedRealtime();
        long sent;

        Progress snapshot(int filesDone, int filesTotal, long bytesDone, long bytesTotal) {
            return new Progress(filesDone, filesTotal, bytesDone, bytesTotal, sent, startedAt);
        }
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
        Map<DocumentTree.Entry, BackupStore.Item> removals = new LinkedHashMap<>();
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
            } else if (job.settings().moveFiles() && before.pendingMove()) {
                removals.put(entry, before);
            }
        }

        int uploaded = 0;
        long bytes = 0;
        long total = transfers.stream().anyMatch(entry -> entry.size() < 0) ? -1
                : transfers.stream().mapToLong(DocumentTree.Entry::size).sum();
        TransferMeter meter = new TransferMeter();
        for (DocumentTree.Entry entry : transfers) {
            store.check(job);
            long previousBytes = bytes;
            int previousFiles = uploaded;
            progress.accept(meter.snapshot(uploaded, transfers.size(), bytes, total));
            status("Uploading " + entry.name());
            try {
                BackupStore.Item uploadedItem = syncFile(entry, known.get(entry.path()), parentId(entry, root, known),
                        (confirmed, justSent) -> {
                            meter.sent += justSent;
                            progress.accept(meter.snapshot(previousFiles, transfers.size(), previousBytes + confirmed, total));
                        });
                bytes += uploadedItem.size();
                if (uploadedItem.pendingMove()) removals.put(entry, uploadedItem);
                uploaded++;
                progress.accept(meter.snapshot(uploaded, transfers.size(), bytes, total));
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
        int moved = 0;
        if (!removals.isEmpty()) progress.accept(Progress.SCANNING);
        for (var removal : removals.entrySet()) {
            DocumentTree.Entry entry = removal.getKey();
            BackupStore.Item item = removal.getValue();
            status("Verifying " + entry.name() + " before removing it");
            if (removeAfterVerification(entry, item)) {
                store.forget(job, entry.path());
                moved++;
            } else {
                store.put(job, new BackupStore.Item(item.path(), item.remote(), false, item.size(), item.modified()));
                failures.add(entry.name() + " was kept on the phone; the move couldn’t be verified.");
            }
        }
        String pending = "";
        if (job.settings().mirror() && !job.settings().moveFiles() && failures.isEmpty()) pending = mirrorDeletes(local, known);
        if (!failures.isEmpty()) {
            String issue = failures.size() + " item(s) skipped · " + failures.get(failures.size() - 1);
            status(issue);
            return new Outcome(uploaded, issue);
        }
        String issue = pending.isEmpty() ? "" : "Review pending deletions.";
        String done = moved > 0 ? moved + " file(s) moved to Drive" : uploaded > 0 ? uploaded + " file(s) backed up" : "Up to date";
        store.finished(job, pending.isEmpty() ? done : "Review pending deletions", pending);
        return new Outcome(uploaded, issue);
    }

    private String parentId(DocumentTree.Entry entry, String root, Map<String, BackupStore.Item> known) {
        if (entry.parent().isEmpty()) return root;
        BackupStore.Item parent = known.get(entry.parent());
        return parent != null && parent.folder() && parent.modified() == 1 ? parent.remote() : null;
    }

    private String root(Map<String, BackupStore.Item> known) throws Exception {
        String requested = job.settings().destination();
        String selected = job.settings().driveParent();
        // Manually entered paths can never begin with "//" or end with a slash.
        String location = selected.isEmpty() ? requested : "//" + selected + "/" + requested;
        if (!selected.isEmpty() && requested.isEmpty()) {
            String root = drive.writableFolder(selected).getString("id");
            if (!location.equals(job.placed())) {
                BackupStore.Item oldRoot = known.get("");
                if (oldRoot != null && root.equals(oldRoot.remote())) {
                    store.update(job, "placed", location);
                } else {
                    // The selected folder belongs to the user. Leave the old backup and unrelated items alone.
                    store.resetItems(job, location);
                    known.clear();
                }
            }
            return root;
        }

        boolean previousWasSelectedFolder = job.placed().startsWith("//") && job.placed().endsWith("/");
        BackupStore.Item existing = previousWasSelectedFolder ? null : known.get("");
        JSONObject remote = existing == null ? null : drive.file(existing.remote());
        if (existing != null && remote == null && existing.modified() == 1) {
            store.resetItems(job);
            known.clear();
            existing = null;
        }
        if (remote != null && location.equals(job.placed())) return existing.remote();
        String[] path = requested.split("/");
        String parent = selected.isEmpty() ? "root" : drive.writableFolder(selected).getString("id");
        for (int index = 0; index < path.length - 1; index++) parent = drive.parent(parent, path[index]);
        if (previousWasSelectedFolder) {
            store.resetItems(job);
            known.clear();
        }
        if (existing != null && parent.equals(existing.remote())) {
            throw new IOException("Choose a Drive destination outside this job’s backup folder.");
        }
        String name = path[path.length - 1];
        if (existing == null) {
            String found = drive.folderNamed(parent, name);
            if (found != null) remote = drive.file(found);
            existing = new BackupStore.Item("", found != null ? found : drive.id(), true, -1, 0);
            store.put(job, existing);
        }
        if (remote == null) drive.folder(existing.remote(), parent, name);
        else drive.move(existing.remote(), remote, parent, name);
        BackupStore.Item placed = new BackupStore.Item("", existing.remote(), true, -1, 1);
        store.put(job, placed);
        known.put("", placed);
        store.update(job, "placed", location);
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
        String found = before == null ? drive.folderNamed(parentId, entry.name()) : null;
        if (before == null) {
            before = new BackupStore.Item(entry.path(), found != null ? found : drive.id(), true, -1, 0);
            store.put(job, before);
        }
        if (found == null) drive.folder(before.remote(), parentId, entry.name());
        BackupStore.Item confirmed = new BackupStore.Item(entry.path(), before.remote(), true, -1, 1);
        store.put(job, confirmed);
        known.put(entry.path(), confirmed);
    }

    private BackupStore.Item syncFile(DocumentTree.Entry entry, BackupStore.Item before, String parent, DriveClient.UploadProgress sent)
            throws Exception {
        long length = tree.size(entry);
        boolean exists = before != null && drive.file(before.remote()) != null;
        if (before == null || (!exists && before.modified() >= 0)) {
            String copy = existingCopy(entry, parent, length);
            if (copy != null) {
                BackupStore.Item item = new BackupStore.Item(entry.path(), copy, false, length, entry.modified(),
                        job.settings().moveFiles());
                store.put(job, item);
                store.session(job, entry.path(), null);
                return item;
            }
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
        BackupStore.Item item = new BackupStore.Item(entry.path(), id, false, length, entry.modified(),
                job.settings().moveFiles());
        store.put(job, item);
        store.session(job, entry.path(), null);
        return item;
    }

    // A file already in Drive with the same name and content doesn't need sending again.
    private String existingCopy(DocumentTree.Entry entry, String parent, long length) throws Exception {
        JSONArray matches = drive.named(parent, entry.name());
        String checksum = null;
        for (int index = 0; index < matches.length(); index++) {
            JSONObject match = matches.getJSONObject(index);
            if (match.optLong("size", -1) != length) continue;
            if (checksum == null) checksum = sha256(entry, length);
            if (checksum.equalsIgnoreCase(match.optString("sha256Checksum"))) return match.getString("id");
        }
        return null;
    }

    // Empty when the file is no longer the expected length.
    private String sha256(DocumentTree.Entry entry, long expected) throws Exception {
        MessageDigest digest = MessageDigest.getInstance("SHA-256");
        try (InputStream content = tree.open(entry)) {
            byte[] buffer = new byte[64 * 1024];
            long length = 0;
            int count;
            while ((count = content.read(buffer)) != -1) {
                store.check(job);
                length += count;
                if (length > expected) return "";
                digest.update(buffer, 0, count);
            }
            if (length != expected) return "";
        }
        StringBuilder result = new StringBuilder(64);
        for (byte value : digest.digest()) {
            result.append(Character.forDigit((value & 0xff) >>> 4, 16));
            result.append(Character.forDigit(value & 0xf, 16));
        }
        return result.toString();
    }

    private boolean removeAfterVerification(DocumentTree.Entry entry, BackupStore.Item item) throws Exception {
        store.check(job);
        if (entry.size() != item.size() || entry.modified() <= 0) return false;
        String actual = sha256(entry, item.size());
        if (actual.isEmpty()) return false;
        JSONObject remote = drive.checksum(item.remote());
        if (remote == null || remote.optLong("size", -1) != item.size()) return false;
        String checksum = remote.optString("sha256Checksum", "");
        store.check(job);
        return checksum.equalsIgnoreCase(actual) && tree.removeUnchanged(entry);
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
