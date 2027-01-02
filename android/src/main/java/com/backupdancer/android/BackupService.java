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
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.os.PersistableBundle;
import android.util.SparseArray;

import java.io.InterruptedIOException;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.Future;
import java.util.concurrent.locks.ReentrantLock;

public final class BackupService extends JobService {
    private static final ExecutorService WORKERS = Executors.newCachedThreadPool();
    private static final ConcurrentHashMap<Integer, ReentrantLock> LOCKS = new ConcurrentHashMap<>();

    private record Active(JobParameters params, Future<?> task) {}
    private final SparseArray<Active> active = new SparseArray<>();
    private final Handler main = new Handler(Looper.getMainLooper());

    static void cancel(Context context, int id) {
        JobScheduler scheduler = context.getSystemService(JobScheduler.class);
        scheduler.cancel(id * 2);
        scheduler.cancel(id * 2 + 1);
    }

    static void configure(Context context, BackupStore.Job job) {
        cancel(context, job.id());
        if (!job.settings().paused() && job.settings().minutes() > 0) {
            schedule(context, job, true);
            runNow(context, job);
        }
    }

    static void runNow(Context context, BackupStore.Job job) {
        if (!job.settings().paused()) {
            schedule(context, job, false);
            report(BackupStore.get(context), job, "Queued");
        }
    }

    static void restoreSchedule(Context context, BackupStore.Job job) {
        if (job.settings().paused() || job.settings().minutes() == 0) return;
        JobScheduler scheduler = context.getSystemService(JobScheduler.class);
        JobInfo saved = scheduler.getPendingJob(job.id() * 2);
        if (saved == null || saved.getExtras().getInt("revision") != job.revision()) configure(context, job);
    }

    private static void schedule(Context context, BackupStore.Job job, boolean periodic) {
        PersistableBundle extras = new PersistableBundle();
        extras.putInt("id", job.id());
        extras.putInt("revision", job.revision());
        JobInfo.Builder builder = new JobInfo.Builder(job.id() * 2 + (periodic ? 0 : 1),
                new ComponentName(context, BackupService.class)).setExtras(extras).setPersisted(true)
                .setBackoffCriteria(30_000, JobInfo.BACKOFF_POLICY_EXPONENTIAL);
        if (job.settings().wifi() && Build.VERSION.SDK_INT >= 28) {
            builder.setRequiredNetwork(new NetworkRequest.Builder()
                    .addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
                    .addCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET).build());
        } else {
            builder.setRequiredNetworkType(JobInfo.NETWORK_TYPE_ANY);
        }
        if (periodic) builder.setPeriodic(job.settings().minutes() * 60_000L);
        JobScheduler scheduler = context.getSystemService(JobScheduler.class);
        if (scheduler.schedule(builder.build()) != JobScheduler.RESULT_SUCCESS) {
            throw new IllegalStateException("Android could not schedule this backup.");
        }
    }

    @Override public boolean onStartJob(JobParameters params) {
        BackupStore.Job job = current(params);
        if (job == null) return false;
        int scheduledId = params.getJobId();
        Future<?> task = WORKERS.submit(() -> {
            boolean retry = execute(job);
            main.post(() -> {
                Active running = active.get(scheduledId);
                if (running != null && running.params == params) {
                    active.remove(scheduledId);
                    jobFinished(params, retry);
                }
            });
        });
        active.put(scheduledId, new Active(params, task));
        return true;
    }

    @Override public boolean onStopJob(JobParameters params) {
        Active running = active.get(params.getJobId());
        if (running != null && running.params == params) {
            active.remove(params.getJobId());
            running.task.cancel(true);
        }
        BackupStore.Job job = current(params);
        if (job == null) return false;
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
            report(store, job, "Connecting to Google Drive…");
            token = DriveAccount.token(this);
            new BackupRun(this, job, token).run();
            return false;
        } catch (InterruptedException | InterruptedIOException cancelled) {
            return false;
        } catch (DriveClient.RetryLater error) {
            report(store, job, error.getMessage());
            return true;
        } catch (DriveClient.Rejected error) {
            if (error.code == 401 && token != null) {
                DriveAccount.clearToken(this, token);
                report(store, job, "Refreshing Google Drive access. Will retry.");
                return true;
            }
            if (error.code == 409) {
                report(store, job, "Checking a previous Drive upload. Will retry.");
                return true;
            }
            report(store, job, error.getMessage());
            return false;
        } catch (Exception error) {
            String message = error.getMessage();
            report(store, job, message == null ? "Backup failed. Try again." : message);
            return false;
        } finally {
            if (lock.isHeldByCurrentThread()) lock.unlock();
        }
    }

    private static void report(BackupStore store, BackupStore.Job job, String status) {
        try {
            store.update(job, "status", status);
        } catch (InterruptedIOException ignored) {
            // The job was changed or removed while this run was active.
        }
    }
}
