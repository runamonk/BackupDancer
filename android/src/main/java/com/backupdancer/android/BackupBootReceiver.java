package com.backupdancer.android;

import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.util.Log;

public final class BackupBootReceiver extends BroadcastReceiver {
    @Override public void onReceive(Context context, Intent intent) {
        if (!Intent.ACTION_BOOT_COMPLETED.equals(intent.getAction())) return;
        PendingResult pending = goAsync();
        new Thread(() -> {
            try {
                for (BackupStore.Job job : BackupStore.get(context).jobs()) {
                    if (!job.settings().onChange()) continue;
                    try {
                        BackupService.restoreSchedule(context, job);
                    } catch (IllegalStateException | IllegalArgumentException | SecurityException error) {
                        Log.w("BackupBootReceiver", "Could not restore file monitoring", error);
                    }
                }
            } finally {
                pending.finish();
            }
        }, "backup-boot").start();
    }
}
