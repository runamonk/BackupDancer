package com.backupdancer.android;

import android.accounts.Account;
import android.content.Context;
import android.content.SharedPreferences;

import com.google.android.gms.auth.api.identity.AuthorizationRequest;
import com.google.android.gms.auth.api.identity.AuthorizationResult;
import com.google.android.gms.auth.api.identity.ClearTokenRequest;
import com.google.android.gms.auth.api.identity.Identity;
import com.google.android.gms.common.api.Scope;

import java.io.IOException;
import java.util.Collections;
import java.util.concurrent.TimeUnit;

import com.google.android.gms.tasks.Tasks;

final class DriveAccount {
    private DriveAccount() {}

    static AuthorizationRequest request() {
        return driveRequest().build();
    }

    static AuthorizationRequest folderPickerRequest(String email) {
        AuthorizationRequest.Builder request = driveRequest()
                .setOptOutIncludingGrantedScopes(true).setPrompt(AuthorizationRequest.Prompt.CONSENT)
                .addResourceParameter(AuthorizationRequest.ResourceParameter.PICKER_OAUTH_TRIGGER, "true")
                .addResourceParameter(AuthorizationRequest.ResourceParameter.PICKER_ALLOW_FOLDER_SELECTION, "true")
                .addResourceParameter(AuthorizationRequest.ResourceParameter.PICKER_MIMETYPES, DriveClient.FOLDER);
        if (!email.isEmpty()) request.setAccount(new Account(email, "com.google"));
        return request.build();
    }

    private static AuthorizationRequest.Builder driveRequest() {
        return AuthorizationRequest.builder()
                .setRequestedScopes(Collections.singletonList(new Scope("https://www.googleapis.com/auth/drive.file")));
    }

    static SharedPreferences preferences(Context context) {
        return context.getSharedPreferences("drive", Context.MODE_PRIVATE);
    }

    static String token(Context context) throws Exception {
        if (preferences(context).getString("account", "").isEmpty()) {
            throw new IOException("Connect Google Drive to start backups.");
        }
        AuthorizationResult result;
        try {
            result = Tasks.await(Identity.getAuthorizationClient(context).authorize(request()), 30, TimeUnit.SECONDS);
        } catch (java.util.concurrent.ExecutionException error) {
            if (error.getCause() instanceof com.google.android.gms.common.api.ApiException api
                    && api.getStatusCode() == com.google.android.gms.common.api.CommonStatusCodes.NETWORK_ERROR) {
                throw new DriveClient.RetryLater("Could not reach Google. Will retry.");
            }
            throw new IOException("Open Backup Dancer and reconnect Google Drive.", error);
        } catch (java.util.concurrent.TimeoutException error) {
            throw new DriveClient.RetryLater("Google authorization timed out. Will retry.");
        }
        if (result.hasResolution() || result.getAccessToken() == null) {
            throw new IOException("Open Backup Dancer and reconnect Google Drive.");
        }
        return result.getAccessToken();
    }

    static void clearToken(Context context, String token) {
        Identity.getAuthorizationClient(context).clearToken(
                ClearTokenRequest.builder().setToken(token).build());
    }
}
