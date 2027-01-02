package com.backupdancer.android;

import android.app.Activity;
import android.app.Application;
import android.app.PendingIntent;
import android.content.Intent;
import android.net.ConnectivityManager;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;

import androidx.lifecycle.AndroidViewModel;
import androidx.lifecycle.LiveData;
import androidx.lifecycle.MutableLiveData;

import com.google.android.gms.auth.api.identity.AuthorizationResult;
import com.google.android.gms.auth.api.identity.Identity;
import com.google.android.gms.common.api.ApiException;
import com.google.android.gms.common.api.CommonStatusCodes;

import java.io.IOException;

public final class DriveFolderPicker extends AndroidViewModel {
    record Folder(String id, String name) {}
    record State(boolean busy, PendingIntent consent, Folder folder, String message) {}

    private static final State IDLE = new State(false, null, null, "");
    private final MutableLiveData<State> state = new MutableLiveData<>(IDLE);
    private int request;

    public DriveFolderPicker(Application application) {
        super(application);
    }

    LiveData<State> state() {
        return state;
    }

    void browse() {
        if (state.getValue().busy()) return;
        Application app = getApplication();
        var account = DriveAccount.preferences(app);
        if (account.getString("account", "").isEmpty()) {
            fail("Connect Google Drive from the main screen before browsing, or type a path.");
            return;
        }
        int current = ++request;
        busy("Opening Google Drive…");
        Identity.getAuthorizationClient(app).authorize(DriveAccount.folderPickerRequest(account.getString("email", "")))
                .addOnSuccessListener(result -> {
                    if (current != request) return;
                    if (result.hasResolution() && result.getPendingIntent() != null) {
                        state.setValue(new State(true, result.getPendingIntent(), null, ""));
                    } else {
                        accept(result);
                    }
                }).addOnFailureListener(error -> {
                    if (current == request) pickerFailed(error);
                });
    }

    void launched() {
        busy("Choose a destination folder in Google Drive.");
    }

    void result(int resultCode, Intent data) {
        if (data == null) {
            reset();
            return;
        }
        try {
            var authorization = Identity.getAuthorizationClient(getApplication()).getAuthorizationResultFromIntent(data);
            if (resultCode == Activity.RESULT_OK) accept(authorization);
            else reset();
        } catch (ApiException | IllegalArgumentException error) {
            pickerFailed(error);
        }
    }

    private void accept(AuthorizationResult result) {
        String id;
        try {
            id = folderId(result.getTokenResponseParams());
        } catch (IOException error) {
            fail(error.getMessage());
            return;
        }
        String token = result.getAccessToken();
        if (token == null || token.isEmpty()) {
            fail("Google didn’t grant access to the selected folder. Try browsing again.");
            return;
        }
        busy("Checking access to the selected folder…");
        int current = request;
        Handler main = new Handler(Looper.getMainLooper());
        new Thread(() -> {
            State completed;
            try {
                Application app = getApplication();
                DriveClient client = new DriveClient(app.getSystemService(ConnectivityManager.class),
                        false, token, () -> {});
                if (!client.account().getString("permissionId")
                        .equals(DriveAccount.preferences(app).getString("account", ""))) {
                    throw new IOException("Choose a folder from the Google account Backup Dancer is connected to.");
                }
                var folder = client.writableFolder(id);
                completed = new State(false, null, new Folder(folder.getString("id"), folder.getString("name")), "");
            } catch (Exception error) {
                String message = error.getMessage();
                completed = new State(false, null, null,
                        message == null ? "Could not open the selected Google Drive folder." : message);
            }
            State update = completed;
            main.post(() -> {
                if (current == request) state.setValue(update);
            });
        }, "drive-folder").start();
    }

    static String folderId(Bundle response) throws IOException {
        String id = response == null ? "" : response.getString("picked_file_ids", "").trim();
        if (id.isEmpty() || id.contains(",")) {
            throw new IOException("Google didn’t return one folder. Try browsing again or type a path.");
        }
        return id;
    }

    void reset() {
        request++;
        state.setValue(IDLE);
    }

    void fail(String message) {
        state.setValue(new State(false, null, null, message));
    }

    private void busy(String message) {
        state.setValue(new State(true, null, null, message));
    }

    private void pickerFailed(Exception error) {
        if (error instanceof ApiException api && api.getStatusCode() == CommonStatusCodes.CANCELED) reset();
        else fail("Could not browse Google Drive. " + (error.getMessage() == null ? "" : error.getMessage()));
    }
}
