# Backup to Google Drive

![App icon](src/BackupToGoogleDrive/Assets/BackupToGoogleDrive.png)

**One-way mirror from local folders into Google Drive, from the system tray.**

Pick one or more local folders (say, your Syncthing folder) and everything in them is copied into
Google Drive as it changes, including renames and deletes. You don't need a local copy of Google
Drive. Your phone and tablet then see the files in the Google Drive app and download them when you
open them.

C# / .NET 10 and Avalonia, with the same look, themes and settings layout as Brain Pending.

## Setting up Google (once)

Google doesn't let an app sign in to Drive without an OAuth client of your own. It's free and takes
about five minutes:

1. Open [Google Cloud Console](https://console.cloud.google.com/) and create a project (any name).
2. **APIs & Services → Library**: find **Google Drive API** and turn it on.
3. **Google Auth Platform → Branding / Audience**: choose **External**, fill in the app name and your
   email, and add yourself as a test user. Don't upload a logo; that sends the app to Google for review.
4. **Audience → Publish app**, so its status is **In production**. **Skip this and Google signs you
   out every 7 days.** The app only asks for `drive.file`, which Google counts as non-sensitive, so
   publishing needs no review.
5. **Clients → Create client**, type **Desktop app**. Download the JSON file.
6. In the app: **Settings → Google Drive → Load client file…**, pick that JSON, then **Sign in…**.

With `drive.file` the app can see and change only the files and folders it created, not the rest of
your Drive.

## Run

Install the .NET 10 SDK. In VS Code, pick **Backup to Google Drive** in Run and Debug and press
**F5**, or:

```powershell
dotnet run --project src/BackupToGoogleDrive
dotnet test
publish.cmd   # self-contained build into C:\my.files\Tools\BackupToGoogleDrive
```

`--tray` starts it hidden in the tray; **Start when I sign in to Windows** in Settings uses that.

## How it behaves

- **Each folder goes where you say in Google Drive**, such as `Backups/Laptop/my.files`. Folders on
  the way are created if they're missing. Ones this app made before are reused; folders you made
  yourself are invisible to it, so it makes its own alongside them. Renaming or moving the folder in
  Drive afterwards is fine; the app tracks it by ID, not by path.
- **Changes go out as they happen.** A file watcher notices changes, waits for the folder to be quiet
  for a few seconds, then sends them. The whole folder is also compared every hour (configurable), and
  on every start, to catch anything the watcher missed or that changed while the app was closed.
- **Renames and moves are moves in Drive, not uploads**, including whole folders and files moved
  while the app was closed (matched by size, time and checksum).
- **Deletes go to Drive's trash**, never straight to deletion, so you have 30 days to change your mind.
- **Big deletes wait for you.** More than 100 files at once (configurable) shows **Allow deletes** on
  that folder instead. A folder that suddenly turns up empty always waits, because that's usually an
  unplugged drive, not a cleanup. If the folder itself goes missing, nothing changes in Drive.
- **Files still being written, or locked by another program, wait** and are tried again shortly.
  Renaming or deleting a file while it uploads is fine; the next pass catches up.
- **Files Drive refuses** are skipped and logged; the rest carry on, and they're tried again at the
  next full check.
- **Skipped by default:** Syncthing's own files (`.stfolder`, `.stignore`, `.stversions`), its
  half-downloaded temp files, its `*.sync-conflict-*` copies, and `desktop.ini`, `Thumbs.db` and
  Office `~$` lock files. Edit the list in **Settings → Sync**.
- Closing the window keeps it running in the tray. **Quit** is in the tray icon's menu.

## Things to know

- **It's one way.** If you edit a file in Drive on your phone, the next local change to that file
  overwrites it. Files deleted in Drive are uploaded again the next time they change locally. If the
  whole folder is deleted or trashed in Drive, it's uploaded again from scratch.
- **Drive allows duplicate names.** If you remove a folder from the app and add it back to the same
  place, everything is uploaded again next to the old copies. Delete the old one in Drive first, or
  pick a new place.
- **Run it on one computer only.** Syncthing gives every computer the same folder; two copies of this
  app would both upload the same changes.
- **The first upload takes a while.** Files go one at a time to stay inside Drive's rate limits.
  After that only changes are sent.
- Links and junctions inside a folder are skipped, not followed.

## Where things are kept

All in `%LocalAppData%\BackupToGoogleDrive`, never in the mirrored folders (so Syncthing doesn't
spread them around):

| File | What |
| --- | --- |
| `settings.json` | Folders, sync options, theme, window position |
| `themes.json` | Color themes, same format as Brain Pending's |
| `state.db` | What's already in Drive (SQLite). Delete it and the next pass uploads everything again |
| `auth\client.dat` | Your OAuth client file, encrypted for your Windows account |
| `auth\token-*.dat` | The sign-in token, encrypted the same way |
| `activity.log` | Everything uploaded, moved and deleted. Rolls over at 5 MB |
