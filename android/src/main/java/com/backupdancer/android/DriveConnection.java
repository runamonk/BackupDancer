package com.backupdancer.android;

import android.app.Activity;
import android.app.Application;
import android.app.PendingIntent;
import android.content.Intent;
import android.net.ConnectivityManager;
import android.os.Handler;
import android.os.Looper;

import androidx.lifecycle.AndroidViewModel;
import androidx.lifecycle.LiveData;
import androidx.lifecycle.MutableLiveData;

import com.google.android.gms.auth.api.identity.AuthorizationResult;
import com.google.android.gms.auth.api.identity.Identity;
import com.google.android.gms.common.api.ApiException;
import com.google.android.gms.common.api.CommonStatusCodes;

import org.json.JSONObject;

import java.io.IOException;

public final class DriveConnection extends AndroidViewModel {
    enum Phase { IDLE, SIGN_IN, CONSENT, VERIFYING, CONNECTED, INCOMPLETE, FAILED }

    record Status(Phase phase, String message, PendingIntent consent) {
        boolean busy() {
            return phase == Phase.SIGN_IN || phase == Phase.CONSENT || phase == Phase.VERIFYING;
        }
    }

    interface AccountLookup {
        JSONObject lookup() throws Exception;
    }

    private final MutableLiveData<Status> status = new MutableLiveData<>(new Status(Phase.IDLE, "", null));

    public DriveConnection(Application application) {
        super(application);
    }

    LiveData<Status> status() {
        return status;
    }

    void connect() {
        if (status.getValue().busy()) return;
        set(Phase.SIGN_IN, "Choose an account and approve access in Google’s sign-in window.");
        Identity.getAuthorizationClient(getApplication()).authorize(DriveAccount.request())
                .addOnSuccessListener(result -> {
                    PendingIntent consent = result.getPendingIntent();
                    if (result.hasResolution() && consent != null) {
                        status.setValue(new Status(Phase.CONSENT, "", consent));
                    } else {
                        authorize(result);
                    }
                }).addOnFailureListener(this::authorizationFailed);
    }

    void consentLaunched() {
        set(Phase.SIGN_IN, "Approve Drive access in Google’s sign-in window.");
    }

    void consentResult(int result, Intent data) {
        if (data == null) {
            incomplete();
            return;
        }
        try {
            AuthorizationResult authorization = Identity.getAuthorizationClient(getApplication())
                    .getAuthorizationResultFromIntent(data);
            if (result == Activity.RESULT_OK) authorize(authorization);
            else incomplete();
        } catch (ApiException | IllegalArgumentException error) {
            authorizationFailed(error);
        }
    }

    void authorizationFailed(Exception error) {
        if (error instanceof ApiException api) {
            if (api.getStatusCode() == CommonStatusCodes.CANCELED) {
                incomplete();
                return;
            }
            if (api.getStatusCode() == CommonStatusCodes.DEVELOPER_ERROR) {
                set(Phase.FAILED, "Google rejected this build’s sign-in (error 10). Check the Android OAuth client and APK signing certificate.");
                return;
            }
            set(Phase.FAILED, "Google sign-in did not finish (error " + api.getStatusCode() + "). " + detail(api));
            return;
        }
        set(Phase.FAILED, "Could not open Google sign-in. " + detail(error));
    }

    private void authorize(AuthorizationResult authorization) {
        String token = authorization.getAccessToken();
        if (token == null || token.isEmpty()) {
            incomplete();
            return;
        }
        DriveClient client = new DriveClient(getApplication().getSystemService(ConnectivityManager.class),
                false, token, () -> {});
        verify(client::account, token);
    }

    void verify(AccountLookup accountLookup, String token) {
        set(Phase.VERIFYING, "Google sign-in finished. Checking that Drive responds…");
        new Thread(() -> {
            try {
                Application application = getApplication();
                var details = accountLookup.lookup();
                var preferences = DriveAccount.preferences(application);
                var store = BackupStore.get(application);
                String account = details.optString("permissionId", "").trim();
                if (account.isEmpty()) throw new IOException("Drive returned no account ID.");
                String previous = preferences.getString("account", "");
                if (!previous.isEmpty() && !previous.equals(account) && !store.jobs().isEmpty()) {
                    throw new IOException("Choose the original Google account for these jobs.");
                }
                if (!preferences.edit().putString("account", account)
                        .putString("email", details.optString("emailAddress", "").trim()).commit()) {
                    throw new IOException("Could not save the Google Drive connection.");
                }
                new Handler(Looper.getMainLooper()).post(() -> verificationSucceeded(application));
            } catch (Exception error) {
                if (error instanceof DriveClient.Rejected rejected && rejected.code == 401 && token != null) {
                    DriveAccount.clearToken(getApplication(), token);
                }
                status.postValue(new Status(Phase.FAILED, "Google sign-in finished, but Drive access could not be verified. "
                        + detail(error), null));
            }
        }, "drive-account").start();
    }

    private void verificationSucceeded(Application application) {
        String message = "";
        for (BackupStore.Job job : BackupStore.get(application).jobs()) {
            try {
                BackupService.configure(application, job);
            } catch (IllegalStateException | IllegalArgumentException | SecurityException error) {
                message = "Android couldn’t queue every job. Use Sync now to retry.";
            }
        }
        set(Phase.CONNECTED, message);
    }

    private void incomplete() {
        set(Phase.INCOMPLETE, "Google Drive connection wasn’t completed. Try again and approve Drive access.");
    }

    private void set(Phase phase, String message) {
        status.setValue(new Status(phase, message, null));
    }

    private static String detail(Exception error) {
        String message = error.getMessage();
        return message == null || message.isBlank() ? "" : message;
    }
}
