# Backup Dancer for Android

The Android app backs up user-selected folders to Google Drive. It runs on Android 8 or later with Google Play services.

## Test build

Install JDK 17 or later, Gradle 9.3.1, and Android SDK Platform 36. Set `ANDROID_HOME` to the SDK directory, then run from `android/`:

```powershell
gradle assembleDebug lintDebug
gradle connectedDebugAndroidTest
```

The signed APK is `build/outputs/apk/debug/BackupDancerAndroid-debug.apk`. Keep building with the same signing key to install updates over this APK and retain its Google registration. The connected tests use an Android emulator or test phone and simulate the Drive server; they don't require a Google account.

## Enable Google Drive for a signed build

In the existing Backup Dancer Google Cloud project (or a dedicated test project), enable the Google Drive API and configure the `https://www.googleapis.com/auth/drive.file` scope. If the OAuth audience is in Testing, add the Google account you'll use to the test users.

In **Google Auth Platform → Clients**, create an **Android** OAuth client for package `com.backupdancer.android`. Use the signing certificate **SHA-1** of the APK you're installing:

```powershell
& "$env:ANDROID_HOME\build-tools\36.0.0\apksigner.bat" verify --print-certs `
    build\outputs\apk\debug\BackupDancerAndroid-debug.apk
```

Use the certificate digest, not the public-key digest or the APK hash. The Android authorization flow uses the package and certificate; the app doesn't need a downloaded client JSON or a rebuild after registration. After installing, tap **Connect Google Drive**. Wait for **Google Drive connected** and the verified account before testing an upload.

## What to test

- Add two jobs using different folders. **Pause**, **Resume**, and **Edit** apply to the selected job. Editing a path normally moves the job’s own backup folder on the next run. Removing the job leaves its Drive copies in place.
- Enter a destination path relative to My Drive, or tap **Browse Drive** and pick a writable folder. Leave the path blank to back up into that folder, or enter a relative subfolder path. Browsing requires the Google Picker API to be enabled in the Android OAuth client’s Cloud project. Moving a job into or out of a directly selected folder leaves its old copies in place, and unrelated contents in a selected folder are left alone.
- Before uploading a file it has no record of, the app looks in Drive for one with the same name, size, and SHA-256 checksum and uses that instead. Folders with the same name are reused. Only what Backup Dancer created is visible to it.
- Each job has its own schedule, Wi-Fi setting, and exclusions. **When files change** reacts to MediaStore and folder-provider notifications, with an hourly scan to catch unreported changes. **On a schedule** uses the interval you choose; **Manual only** waits for **Sync now**. Saving a backup or opening the app doesn't start one; use **Sync now** to run it sooner. Android can defer background work. Wi-Fi-only jobs require a direct Wi-Fi connection and won't use cellular or a VPN as a fallback.
- Stop an upload, reconnect, then sync again. The worker keeps the Drive file ID and, when the local file's metadata is available, resumes from the upload position confirmed by Drive.
- Drive files remain by default when local files are removed. **Mirror local deletions** sends tracked files to Drive trash; a scan with no included files or more than 100 pending deletions requires approval.
- **Move files to Drive** requires write access to the selected source and can’t be combined with mirroring. After a new upload, the app compares the source size and SHA-256 checksum to the Drive copy and rechecks the source before removing it. It leaves the source in place if it can’t verify the copy or the provider won’t allow the removal. It does not sweep files previously backed up in copy mode.
- Deleting a file in Drive does not re-upload an unchanged local copy that this job already backed up. A change to the local file, or rebuilding a missing destination folder, can upload it again.
- The job card shows a scanning indicator, then files and bytes transferred with average upload speed and an ETA (when known) on the same line, wrapping to a second line only when space is tight.
- **Settings → Appearance** offers the system setting and the Windows-inspired Light, Dark, Dracula, Nord, Solarized Dark, and Tokyo Night palettes.
- **Settings → Background backups** shows whether Android is restricting background work. No special install permission is needed for scheduled or file-change jobs.
- **Settings → Notifications** controls attention, retry, and upload-completion alerts separately. Android 13 and later ask for notification permission when you tap **Allow notifications**. Backups keep running if notifications are off.

This build is Google Drive only. Existing Drive folders are usable as parent folders only when visible to the app under `drive.file`. Local renames are treated as new paths, and mirror mode doesn't remove empty destination directories.
