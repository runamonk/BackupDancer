package com.backupdancer.android;

import android.Manifest;
import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.PackageManager;
import android.os.Build;

import java.io.InterruptedIOException;

final class BackupAlerts {
    enum Kind {
        ATTENTION("backup_attention", "Needs attention", "Drive access, unreadable files, or deletions to review",
                NotificationManager.IMPORTANCE_DEFAULT, true),
        RETRY("backup_retry", "Retries", "A backup hit a temporary problem and will try again",
                NotificationManager.IMPORTANCE_LOW, false),
        COMPLETE("backup_complete", "Completed backups", "A backup finished uploading new or changed files",
                NotificationManager.IMPORTANCE_LOW, false);

        final String channel;
        final String label;
        final String description;
        final int importance;
        final boolean initial;

        Kind(String channel, String label, String description, int importance, boolean initial) {
            this.channel = channel;
            this.label = label;
            this.description = description;
            this.importance = importance;
            this.initial = initial;
        }

        String reminder(int id) {
            return channel + ":" + id;
        }
    }

    private BackupAlerts() {}

    private static SharedPreferences preferences(Context context) {
        return context.getSharedPreferences("notifications", Context.MODE_PRIVATE);
    }

    static void createChannels(Context context) {
        NotificationManager manager = context.getSystemService(NotificationManager.class);
        for (Kind kind : Kind.values()) {
            NotificationChannel channel = new NotificationChannel(kind.channel, kind.label, kind.importance);
            channel.setDescription(kind.description);
            manager.createNotificationChannel(channel);
        }
    }

    static boolean enabled(Context context, Kind kind) {
        return preferences(context).getBoolean(kind.channel, kind.initial);
    }

    static synchronized void setEnabled(Context context, Kind kind, boolean enabled) {
        var preferences = preferences(context);
        var changes = preferences.edit().putBoolean(kind.channel, enabled);
        if (!enabled) {
            NotificationManager manager = context.getSystemService(NotificationManager.class);
            for (var active : manager.getActiveNotifications()) {
                if (kind.channel.equals(active.getTag())) manager.cancel(active.getTag(), active.getId());
            }
            String prefix = kind.channel + ":";
            for (String key : preferences.getAll().keySet()) {
                if (key.startsWith(prefix)) changes.remove(key);
            }
        }
        changes.apply();
    }

    static boolean permissionGranted(Context context) {
        return Build.VERSION.SDK_INT < 33
                || context.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED;
    }

    static boolean allowedByAndroid(Context context) {
        return permissionGranted(context) && context.getSystemService(NotificationManager.class).areNotificationsEnabled();
    }

    static boolean permissionRequested(Context context) {
        return preferences(context).getBoolean("permission_requested", false);
    }

    static void rememberPermissionRequest(Context context) {
        preferences(context).edit().putBoolean("permission_requested", true).apply();
    }

    static synchronized void post(Context context, BackupStore.Job job, Kind kind, String message) {
        if (!allowedByAndroid(context) || !enabled(context, kind)) return;
        var preferences = preferences(context);
        if (kind != Kind.COMPLETE && message.equals(preferences.getString(kind.reminder(job.id()), null))) return;
        try {
            BackupStore.get(context).check(job);
        } catch (InterruptedIOException stale) {
            return;
        }

        createChannels(context);
        NotificationManager manager = context.getSystemService(NotificationManager.class);
        if (manager.getNotificationChannel(kind.channel).getImportance() == NotificationManager.IMPORTANCE_NONE) return;
        Intent openApp = new Intent(context, MainActivity.class)
                .addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP | Intent.FLAG_ACTIVITY_SINGLE_TOP);
        PendingIntent tap = PendingIntent.getActivity(context, 0, openApp, PendingIntent.FLAG_IMMUTABLE);
        Notification notification = new Notification.Builder(context, kind.channel)
                .setSmallIcon(R.drawable.ic_notification)
                .setContentTitle(job.settings().name() + " · " + kind.label)
                .setContentText(message)
                .setStyle(new Notification.BigTextStyle().bigText(message))
                .setContentIntent(tap)
                .setVisibility(Notification.VISIBILITY_PRIVATE)
                .setOnlyAlertOnce(true)
                .setAutoCancel(true)
                .build();
        try {
            manager.notify(kind.channel, job.id(), notification);
            if (kind != Kind.COMPLETE) preferences.edit().putString(kind.reminder(job.id()), message).apply();
        } catch (SecurityException ignored) {
            // Notification permission may have been removed while the backup was running.
        }
    }

    static synchronized void clear(Context context, int id, Kind... kinds) {
        var preferences = preferences(context).edit();
        NotificationManager manager = context.getSystemService(NotificationManager.class);
        for (Kind kind : kinds) {
            manager.cancel(kind.channel, id);
            preferences.remove(kind.reminder(id));
        }
        preferences.apply();
    }
}
