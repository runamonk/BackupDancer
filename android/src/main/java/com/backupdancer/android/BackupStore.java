package com.backupdancer.android;

import android.content.ContentValues;
import android.content.Context;
import android.database.Cursor;
import android.database.sqlite.SQLiteDatabase;
import android.database.sqlite.SQLiteOpenHelper;

import java.io.InterruptedIOException;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

final class BackupStore extends SQLiteOpenHelper {
    record Settings(String name, String source, String destination, boolean paused, boolean wifi,
                    int minutes, boolean onChange, boolean mirror, String exclusions, String driveParent,
                    String driveParentName, boolean moveFiles) {
        boolean manualOnly() { return !onChange && minutes == 0; }
        int scanIntervalMinutes() { return onChange ? 60 : minutes; }
        String destinationLabel() {
            if (driveParent.isEmpty()) return destination;
            return destination.isEmpty() ? driveParentName : driveParentName + " / " + destination;
        }
    }
    record Job(int id, int revision, Settings settings, String placed, String status, long success,
               String pending, String approved) {}
    record Item(String path, String remote, boolean folder, long size, long modified, boolean pendingMove) {
        Item(String path, String remote, boolean folder, long size, long modified) {
            this(path, remote, folder, size, modified, false);
        }
    }
    record Session(String remote, long size, long modified, String url) {}

    private static BackupStore instance;

    static synchronized BackupStore get(Context context) {
        if (instance == null) instance = new BackupStore(context.getApplicationContext());
        return instance;
    }

    private BackupStore(Context context) {
        super(context, "backups.db", null, 5);
        setWriteAheadLoggingEnabled(true);
    }

    @Override public void onConfigure(SQLiteDatabase db) {
        db.setForeignKeyConstraintsEnabled(true);
    }

    @Override public void onCreate(SQLiteDatabase db) {
        db.execSQL("""
                CREATE TABLE jobs(id INTEGER PRIMARY KEY AUTOINCREMENT, revision INTEGER NOT NULL DEFAULT 1,
                name TEXT NOT NULL, source TEXT NOT NULL, destination TEXT NOT NULL, paused INTEGER NOT NULL,
                wifi INTEGER NOT NULL, minutes INTEGER NOT NULL, on_change INTEGER NOT NULL DEFAULT 0,
                mirror INTEGER NOT NULL, exclusions TEXT NOT NULL, move_files INTEGER NOT NULL DEFAULT 0,
                drive_parent TEXT NOT NULL DEFAULT '', drive_parent_name TEXT NOT NULL DEFAULT '',
                placed TEXT NOT NULL DEFAULT '', status TEXT NOT NULL DEFAULT '', success INTEGER NOT NULL DEFAULT 0,
                pending TEXT NOT NULL DEFAULT '', approved TEXT NOT NULL DEFAULT '')
                """);
        db.execSQL("""
                CREATE TABLE items(job INTEGER NOT NULL REFERENCES jobs(id) ON DELETE CASCADE,
                path TEXT NOT NULL, remote TEXT NOT NULL, folder INTEGER NOT NULL, size INTEGER NOT NULL,
                modified INTEGER NOT NULL, pending_move INTEGER NOT NULL DEFAULT 0, PRIMARY KEY(job, path))
                """);
        createSessions(db);
    }

    @Override public void onUpgrade(SQLiteDatabase db, int from, int to) {
        if (from < 1 || to != 5) throw new IllegalStateException("Unsupported backup database version: " + from);
        if (from == 1) createSessions(db);
        if (from < 3) db.execSQL("ALTER TABLE jobs ADD COLUMN on_change INTEGER NOT NULL DEFAULT 0");
        if (from < 4) {
            db.execSQL("ALTER TABLE jobs ADD COLUMN drive_parent TEXT NOT NULL DEFAULT ''");
            db.execSQL("ALTER TABLE jobs ADD COLUMN drive_parent_name TEXT NOT NULL DEFAULT ''");
        }
        db.execSQL("ALTER TABLE jobs ADD COLUMN move_files INTEGER NOT NULL DEFAULT 0");
        db.execSQL("ALTER TABLE items ADD COLUMN pending_move INTEGER NOT NULL DEFAULT 0");
    }

    private void createSessions(SQLiteDatabase db) {
        db.execSQL("""
                CREATE TABLE sessions(job INTEGER NOT NULL, path TEXT NOT NULL,
                remote TEXT NOT NULL, size INTEGER NOT NULL, modified INTEGER NOT NULL, url TEXT NOT NULL,
                PRIMARY KEY(job, path), FOREIGN KEY(job, path) REFERENCES items(job, path) ON DELETE CASCADE)
                """);
    }

    synchronized Job save(int id, Settings settings) {
        if (settings.moveFiles && settings.mirror) {
            throw new IllegalArgumentException("Move files and mirror local deletions can’t be used together.");
        }
        for (Job other : jobs()) {
            String path = other.settings.destination;
            if (other.id != id && other.settings.driveParent.equals(settings.driveParent)
                    && (path.isEmpty() || settings.destination.isEmpty() || path.equals(settings.destination)
                    || path.startsWith(settings.destination + "/") || settings.destination.startsWith(path + "/"))) {
                throw new IllegalArgumentException("Each backup needs a separate Drive destination.");
            }
        }
        ContentValues values = new ContentValues();
        values.put("name", settings.name);
        values.put("source", settings.source);
        values.put("destination", settings.destination);
        values.put("paused", settings.paused);
        values.put("wifi", settings.wifi);
        values.put("minutes", settings.minutes);
        values.put("on_change", settings.onChange);
        values.put("mirror", settings.mirror);
        values.put("exclusions", settings.exclusions);
        values.put("drive_parent", settings.driveParent);
        values.put("drive_parent_name", settings.driveParentName);
        values.put("move_files", settings.moveFiles);
        values.put("status", "");
        values.put("pending", "");
        values.put("approved", "");
        SQLiteDatabase db = getWritableDatabase();
        if (id == 0) {
            id = (int) db.insertOrThrow("jobs", null, values);
        } else {
            Job previous = job(id);
            if (previous == null) throw new IllegalArgumentException("This backup no longer exists.");
            values.put("revision", previous.revision + 1);
            db.beginTransaction();
            try {
                db.update("jobs", values, "id=?", args(id));
                if (!previous.settings.source.equals(settings.source)) {
                    db.execSQL("UPDATE items SET size=-1, pending_move=0 WHERE job=? AND folder=0", new Object[]{id});
                    db.delete("sessions", "job=?", args(id));
                } else if (!settings.moveFiles && previous.settings.moveFiles) {
                    db.execSQL("UPDATE items SET pending_move=0 WHERE job=?", new Object[]{id});
                }
                db.setTransactionSuccessful();
            } finally {
                db.endTransaction();
            }
        }
        return job(id);
    }

    synchronized Job pause(int id, boolean paused) {
        Job previous = job(id);
        if (previous == null) return null;
        ContentValues values = new ContentValues();
        values.put("paused", paused);
        values.put("revision", previous.revision + 1);
        values.put("status", "");
        getWritableDatabase().update("jobs", values, "id=?", args(id));
        return job(id);
    }

    synchronized void remove(int id) {
        getWritableDatabase().delete("jobs", "id=?", args(id));
    }

    List<Job> jobs() {
        List<Job> jobs = new ArrayList<>();
        try (Cursor cursor = getReadableDatabase().query("jobs", null, null, null, null, null, "id")) {
            while (cursor.moveToNext()) jobs.add(readJob(cursor));
        }
        return jobs;
    }

    Job job(int id) {
        try (Cursor cursor = getReadableDatabase().query("jobs", null, "id=?", args(id), null, null, null)) {
            return cursor.moveToNext() ? readJob(cursor) : null;
        }
    }

    private Job readJob(Cursor cursor) {
        return new Job((int) number(cursor, "id"), (int) number(cursor, "revision"),
                new Settings(text(cursor, "name"), text(cursor, "source"), text(cursor, "destination"),
                        flag(cursor, "paused"), flag(cursor, "wifi"), (int) number(cursor, "minutes"), flag(cursor, "on_change"),
                        flag(cursor, "mirror"), text(cursor, "exclusions"),
                        text(cursor, "drive_parent"), text(cursor, "drive_parent_name"), flag(cursor, "move_files")),
                text(cursor, "placed"), text(cursor, "status"), number(cursor, "success"),
                text(cursor, "pending"), text(cursor, "approved"));
    }

    Map<String, Item> items(int id) {
        Map<String, Item> result = new LinkedHashMap<>();
        try (Cursor cursor = getReadableDatabase().query("items", null, "job=?", args(id), null, null, "path")) {
            while (cursor.moveToNext()) {
                Item item = new Item(text(cursor, "path"), text(cursor, "remote"), flag(cursor, "folder"),
                        number(cursor, "size"), number(cursor, "modified"), flag(cursor, "pending_move"));
                result.put(item.path, item);
            }
        }
        return result;
    }

    synchronized void put(Job job, Item item) throws InterruptedIOException {
        check(job);
        ContentValues values = new ContentValues();
        values.put("job", job.id);
        values.put("path", item.path);
        values.put("remote", item.remote);
        values.put("folder", item.folder);
        values.put("size", item.size);
        values.put("modified", item.modified);
        values.put("pending_move", item.pendingMove);
        SQLiteDatabase db = getWritableDatabase();
        String[] key = {Integer.toString(job.id), item.path};
        if (db.update("items", values, "job=? AND path=?", key) == 0) db.insertOrThrow("items", null, values);
    }

    Session session(Job job, String path) {
        String[] key = {Integer.toString(job.id), path};
        try (Cursor cursor = getReadableDatabase().query("sessions", null, "job=? AND path=?", key, null, null, null)) {
            return cursor.moveToNext()
                    ? new Session(text(cursor, "remote"), number(cursor, "size"), number(cursor, "modified"), text(cursor, "url"))
                    : null;
        }
    }

    synchronized void session(Job job, String path, Session session) throws InterruptedIOException {
        check(job);
        SQLiteDatabase db = getWritableDatabase();
        if (session == null) {
            db.delete("sessions", "job=? AND path=?", new String[]{Integer.toString(job.id), path});
        } else {
            ContentValues values = new ContentValues();
            values.put("job", job.id);
            values.put("path", path);
            values.put("remote", session.remote);
            values.put("size", session.size);
            values.put("modified", session.modified);
            values.put("url", session.url);
            db.insertWithOnConflict("sessions", null, values, SQLiteDatabase.CONFLICT_REPLACE);
        }
    }

    synchronized void forget(Job job, String path) throws InterruptedIOException {
        check(job);
        getWritableDatabase().delete("items", "job=? AND path=?", new String[]{Integer.toString(job.id), path});
    }

    synchronized void resetItems(Job job) throws InterruptedIOException {
        resetItems(job, "");
    }

    synchronized void resetItems(Job job, String newLocation) throws InterruptedIOException {
        check(job);
        SQLiteDatabase db = getWritableDatabase();
        db.beginTransaction();
        try {
            db.delete("items", "job=?", args(job.id));
            ContentValues values = new ContentValues();
            values.put("placed", newLocation);
            db.update("jobs", values, "id=?", args(job.id));
            db.setTransactionSuccessful();
        } finally {
            db.endTransaction();
        }
    }

    synchronized void update(Job job, String column, String value) throws InterruptedIOException {
        check(job);
        ContentValues values = new ContentValues();
        values.put(column, value);
        getWritableDatabase().update("jobs", values, "id=?", args(job.id));
    }

    synchronized void finished(Job job, String status, String pending) throws InterruptedIOException {
        check(job);
        ContentValues values = new ContentValues();
        values.put("success", System.currentTimeMillis());
        values.put("status", status);
        values.put("pending", pending);
        values.put("approved", "");
        getWritableDatabase().update("jobs", values, "id=?", args(job.id));
    }

    synchronized void approve(int id) {
        Job job = job(id);
        if (job == null || job.pending.isEmpty()) return;
        ContentValues values = new ContentValues();
        values.put("approved", job.pending);
        getWritableDatabase().update("jobs", values, "id=?", args(id));
    }

    void check(Job expected) throws InterruptedIOException {
        if (Thread.currentThread().isInterrupted()) throw new InterruptedIOException("Backup stopped.");
        Job current = job(expected.id);
        if (current == null || current.revision != expected.revision || current.settings.paused) {
            throw new InterruptedIOException("Backup changed.");
        }
    }

    private static String[] args(int id) {
        return new String[]{Integer.toString(id)};
    }

    private static String text(Cursor cursor, String column) {
        return cursor.getString(cursor.getColumnIndexOrThrow(column));
    }

    private static long number(Cursor cursor, String column) {
        return cursor.getLong(cursor.getColumnIndexOrThrow(column));
    }

    private static boolean flag(Cursor cursor, String column) {
        return number(cursor, column) != 0;
    }
}
