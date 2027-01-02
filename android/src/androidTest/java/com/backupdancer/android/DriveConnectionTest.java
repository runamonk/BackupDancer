package com.backupdancer.android;

import android.app.Activity;
import android.content.Context;
import android.view.View;
import android.view.ViewGroup;
import android.widget.TextView;

import androidx.lifecycle.ViewModelProvider;
import androidx.test.core.app.ActivityScenario;
import androidx.test.platform.app.InstrumentationRegistry;

import org.json.JSONObject;
import org.junit.Test;

import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;

import static org.junit.Assert.assertTrue;
import static org.junit.Assume.assumeTrue;

public final class DriveConnectionTest {
    @Test public void cancelFailureAndVerifiedDriveHaveDifferentVisibleStates() throws Exception {
        Context context = InstrumentationRegistry.getInstrumentation().getTargetContext();
        var preferences = DriveAccount.preferences(context);
        assumeTrue(preferences.getString("account", "").isEmpty() && BackupStore.get(context).jobs().isEmpty());
        try (var scenario = ActivityScenario.launch(MainActivity.class)) {
            scenario.onActivity(activity -> {
                assertVisible(activity, "Connect Google Drive");
                connection(activity).consentResult(Activity.RESULT_CANCELED, null);
                assertVisible(activity, "Try again");
                assertVisible(activity, "Google Drive connection wasn’t completed.");
            });

            CountDownLatch failed = new CountDownLatch(1);
            scenario.onActivity(activity -> {
                DriveConnection connection = connection(activity);
                connection.status().observe(activity, status -> {
                    if (status.phase() == DriveConnection.Phase.FAILED) failed.countDown();
                });
                connection.verify(() -> {
                    throw new DriveClient.Rejected(403, "Drive rejected the request (HTTP 403).");
                }, null);
                assertVisible(activity, "Verifying Drive access…");
            });
            assertTrue(failed.await(10, TimeUnit.SECONDS));
            scenario.onActivity(activity -> {
                assertVisible(activity, "Try again");
                assertVisible(activity, "Drive access could not be verified");
            });

            CountDownLatch connected = new CountDownLatch(1);
            scenario.onActivity(activity -> {
                DriveConnection connection = connection(activity);
                connection.status().observe(activity, status -> {
                    if (status.phase() == DriveConnection.Phase.CONNECTED) connected.countDown();
                });
                connection.verify(() -> new JSONObject().put("permissionId", "test-drive")
                        .put("emailAddress", "drive-test@example.invalid"), null);
            });
            assertTrue(connected.await(10, TimeUnit.SECONDS));
            scenario.onActivity(DriveConnectionTest::assertConnected);
            scenario.recreate();
            scenario.onActivity(DriveConnectionTest::assertConnected);
        } finally {
            preferences.edit().remove("account").remove("email").commit();
        }
    }

    private static DriveConnection connection(MainActivity activity) {
        return new ViewModelProvider(activity).get(DriveConnection.class);
    }

    private static void assertConnected(MainActivity activity) {
        assertVisible(activity, "Google Drive connected");
        assertVisible(activity, "Drive access verified for drive-test@example.invalid");
    }

    private static void assertVisible(MainActivity activity, String text) {
        assertTrue("Missing visible text: " + text, containsText(activity.getWindow().getDecorView(), text));
    }

    private static boolean containsText(View view, String text) {
        if (view.getVisibility() != View.VISIBLE) return false;
        if (view instanceof TextView label && label.getText().toString().contains(text)) return true;
        if (view instanceof ViewGroup children) {
            for (int index = 0; index < children.getChildCount(); index++) {
                if (containsText(children.getChildAt(index), text)) return true;
            }
        }
        return false;
    }
}
