package com.backupdancer.android;

import android.app.job.JobInfo;
import android.app.job.JobParameters;
import android.app.job.JobScheduler;
import android.app.job.JobService;
import android.content.ComponentName;
import android.content.Context;
import android.net.ConnectivityManager;
import android.net.NetworkCapabilities;
import android.net.NetworkRequest;
import android.net.Uri;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.os.PersistableBundle;
import android.provider.MediaStore;
import android.util.Log;
import android.util.SparseArray;

import java.io.InterruptedIOException;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.Future;
import java.util.concurrent.locks.ReentrantLock;

public final class BackupService extends JobService {
    private enum Trigger { PERIODIC, RUN_NOW, CHANGE }

    private static final ExecutorService WORKERS = Executors.newCachedThreadPool();
    private static final ConcurrentHashMap<Integer, ReentrantLock> LOCKS = new ConcurrentHashMap<>();
    private static final ConcurrentHashMap<Integer, ActiveProgress> PROGRESS = new ConcurrentHashMap<>();

    private record Active(JobParameters params, Future<?> task) {}
    private record ActiveProgress(int revision, BackupRun.Progress progress) {}
    private final SparseArray<Active> active = new SparseArray<>();
    private final Handler main = new Handler(Looper.getMainLooper());

    static BackupRun.Progress progress(BackupStore.Job job) {
        ActiveProgress active = PROGRESS.get(job.id());
        if (active == null || active.revision != job.revision() || job.settings().paused()) return null;
        return active.progress;
    }

    static void cancel(Context context, int id) {
        JobScheduler scheduler = context.getSystemService(JobScheduler.class);
        for (Trigger trigger : Trigger.values()) scheduler.cancel(scheduleId(id, trigger));
    }

    static void configure(Context context, BackupStore.Job job) {
        cancel(context, job.id());
        if (!job.settings().paused() && !job.settings().manualOnly()) {
            schedule(context, job, Trigger.PERIODIC);
            if (job.settings().onChange()) schedule(context, job, Trigger.CHANGE);
        }
    }

    static void runNow(Context context, BackupStore.Job job) {
        if (!job.settings().paused()) {
            schedule(context, job, Trigger.RUN_NOW);
            report(BackupStore.get(context), job, "Queued");
        }
    }

    static void restoreSchedule(Context context, BackupStore.Job job) {
        if (job.settings().paused() || job.settings().manualOnly()) return;
        JobScheduler scheduler = context.getSystemService(JobScheduler.class);
        JobInfo saved = scheduler.getPendingJob(scheduleId(job.id(), Trigger.PERIODIC));
        if (saved == null || saved.getExtras().getInt("revision") != job.revision()) {
            configure(context, job);
        } else if (job.settings().onChange()) {
            JobInfo watcher = scheduler.getPendingJob(scheduleId(job.id(), Trigger.CHANGE));
            if (watcher == null || watcher.getExtras().getInt("revision") != job.revision()) {
                schedule(context, job, Trigger.CHANGE);
                runNow(context, job);
            }
        }
    }

    static boolean tooSoon(long scheduled, long now, BackupStore.Settings settings) {
        long since = now - scheduled;
        return since >= 0 && since < settings.scanIntervalMinutes() * 30_000L;
    }

    private static int scheduleId(int id, Trigger trigger) {
        // Keep the existing periodic and manual IDs when upgrading an installed app.
        return switch (trigger) {
            case PERIODIC -> id * 2;
            case RUN_NOW -> id * 2 + 1;
            case CHANGE -> Integer.MAX_VALUE - id;
        };
    }

    private static void schedule(Context context, BackupStore.Job job, Trigger trigger) {
        PersistableBundle extras = new PersistableBundle();
        extras.putInt("id", job.id());
        extras.putInt("revision", job.revision());
        extras.putLong("scheduled", System.currentTimeMillis());
        JobInfo.Builder builder = new JobInfo.Builder(scheduleId(job.id(), trigger),
                new ComponentName(context, BackupService.class)).setExtras(extras)
                .setPersisted(trigger != Trigger.CHANGE)
                .setBackoffCriteria(30_000, JobInfo.BACKOFF_POLICY_EXPONENTIAL);
        if (job.settings().wifi() && Build.VERSION.SDK_INT >= 28) {
            builder.setRequiredNetwork(new NetworkRequest.Builder()
                    .addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
                    .addCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET).build());
        } else {
            builder.setRequiredNetworkType(JobInfo.NETWORK_TYPE_ANY);
        }
        if (trigger == Trigger.PERIODIC) {
            builder.setPeriodic(job.settings().scanIntervalMinutes() * 60_000L);
        } else if (trigger == Trigger.CHANGE) {
            String authority = Uri.parse(job.settings().source()).getAuthority();
            watch(builder, MediaStore.AUTHORITY);
            if (authority != null && !authority.equals(MediaStore.AUTHORITY)) watch(builder, authority);
            builder.setTriggerContentUpdateDelay(1_000).setTriggerContentMaxDelay(5_000);
        }
        JobScheduler scheduler = context.getSystemService(JobScheduler.class);
        if (scheduler.schedule(builder.build()) != JobScheduler.RESULT_SUCCESS) {
            throw new IllegalStateException("Android could not schedule this backup.");
        }
    }

    private static void watch(JobInfo.Builder builder, String authority) {
        // Providers can notify on plain document URIs even when access was granted via a tree URI.
        // A notification only queues a scan of the folder the user selected.
        builder.addTriggerContentUri(new JobInfo.TriggerContentUri(new Uri.Builder()
                .scheme("content").authority(authority).build(), JobInfo.TriggerContentUri.FLAG_NOTIFY_FOR_DESCENDANTS));
    }

    @Override public boolean onStartJob(JobParameters params) {
        BackupStore.Job job = current(params);
        if (job == null) return false;
        int scheduledId = params.getJobId();
        // Android runs a new periodic job right away. Saving a backup shouldn't start one, so skip that run.
        if (scheduledId == scheduleId(job.id(), Trigger.PERIODIC)
                && tooSoon(params.getExtras().getLong("scheduled"), System.currentTimeMillis(), job.settings())) return false;
        Future<?> task = WORKERS.submit(() -> {
            boolean retry = execute(job);
            main.post(() -> {
                Active running = active.get(scheduledId);
                if (running != null && running.params == params) {
                    complete(params, retry);
                }
            });
        });
        active.put(scheduledId, new Active(params, task));
        return true;
    }

    private void complete(JobParameters params, boolean retry) {
        BackupStore.Job job = current(params);
        if (!retry && job != null && job.settings().onChange()
                && params.getJobId() == scheduleId(job.id(), Trigger.CHANGE)) {
            try {
                // Replace the running watcher so Android transfers any notifications received during this run.
                schedule(this, job, Trigger.CHANGE);
                active.remove(params.getJobId());
                return;
            } catch (IllegalStateException | IllegalArgumentException | SecurityException error) {
                Log.w("BackupService", "Could not rearm file change notifications", error);
                retry = true;
            }
        }
        active.remove(params.getJobId());
        jobFinished(params, retry);
    }

    @Override public boolean onStopJob(JobParameters params) {
        Active running = active.get(params.getJobId());
        if (running == null || running.params != params) return false;
        active.remove(params.getJobId());
        running.task.cancel(true);
        BackupStore.Job job = current(params);
        if (job == null) return false;
        if (Build.VERSION.SDK_INT >= 31 && params.getStopReason() == JobParameters.STOP_REASON_CANCELLED_BY_APP) {
            return false;
        }
        report(BackupStore.get(this), job, "Waiting to retry");
        return true;
    }

    private BackupStore.Job current(JobParameters params) {
        BackupStore.Job job = BackupStore.get(this).job(params.getExtras().getInt("id"));
        return job != null && !job.settings().paused() && job.revision() == params.getExtras().getInt("revision")
                ? job : null;
    }

    private boolean execute(BackupStore.Job job) {
        ReentrantLock lock = LOCKS.computeIfAbsent(job.id(), id -> new ReentrantLock());
        BackupStore store = BackupStore.get(this);
        String token = null;
        try {
            lock.lockInterruptibly();
            store.check(job);
            ConnectivityManager network = getSystemService(ConnectivityManager.class);
            if (!DriveClient.connected(network, job.settings().wifi())) {
                throw new DriveClient.RetryLater(job.settings().wifi() ? "Waiting for Wi-Fi" : "Waiting for a connection");
            }
            if (DriveAccount.preferences(this).getString("account", "").isEmpty()) {
                report(store, job, "Connect Google Drive to start backups.");
                return false;
            }
            report(store, job, "Connecting to Google Drive…");
            PROGRESS.put(job.id(), new ActiveProgress(job.revision(), BackupRun.Progress.SCANNING));
            token = DriveAccount.token(this);
            BackupRun.Outcome outcome = new BackupRun(this, job, token,
                    progress -> PROGRESS.put(job.id(), new ActiveProgress(job.revision(), progress))).run();
            store.check(job);
            BackupAlerts.clear(this, job.id(), BackupAlerts.Kind.RETRY);
            if (!outcome.issue().isEmpty()) {
                BackupAlerts.post(this, job, BackupAlerts.Kind.ATTENTION, outcome.issue());
            } else {
                BackupAlerts.clear(this, job.id(), BackupAlerts.Kind.ATTENTION);
                if (outcome.uploaded() > 0) {
                    BackupAlerts.post(this, job, BackupAlerts.Kind.COMPLETE,
                            outcome.uploaded() + (outcome.uploaded() == 1 ? " file backed up." : " files backed up."));
                }
            }
            return false;
        } catch (InterruptedException | InterruptedIOException cancelled) {
            return false;
        } catch (DriveClient.RetryLater error) {
            alert(store, job, BackupAlerts.Kind.RETRY, error.getMessage());
            return true;
        } catch (DriveClient.Rejected error) {
            if (error.code == 401 && token != null) {
                DriveAccount.clearToken(this, token);
                alert(store, job, BackupAlerts.Kind.RETRY, "Refreshing Google Drive access. Will retry.");
                return true;
            }
            if (error.code == 409) {
                alert(store, job, BackupAlerts.Kind.RETRY, "Checking a previous Drive upload. Will retry.");
                return true;
            }
            alert(store, job, BackupAlerts.Kind.ATTENTION, error.getMessage());
            return false;
        } catch (Exception error) {
            String message = error.getMessage();
            alert(store, job, BackupAlerts.Kind.ATTENTION, message == null ? "Backup failed. Try again." : message);
            return false;
        } finally {
            if (lock.isHeldByCurrentThread()) {
                PROGRESS.remove(job.id());
                lock.unlock();
            }
        }
    }

    private void alert(BackupStore store, BackupStore.Job job, BackupAlerts.Kind kind, String message) {
        report(store, job, message);
        BackupAlerts.post(this, job, kind, message);
    }

    private static void report(BackupStore store, BackupStore.Job job, String status) {
        try {
            store.update(job, "status", status);
        } catch (InterruptedIOException ignored) {
            // The job was changed or removed while this run was active.
        }
    }
}
