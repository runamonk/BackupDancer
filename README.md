# Backup to OneDrive

![App icon](src/BackupToGoogleDrive/Assets/BackupToGoogleDrive.png)

**One-way mirror from local folders into OneDrive, from the system tray.**

Pick one or more local folders (say, your Syncthing folder) and everything in them is copied into
OneDrive as it changes, including renames and deletes. You don't need OneDrive's own sync on this
computer. Your phone and tablet see the files in the OneDrive app and download them when you open
them.

C# / .NET 10 and Avalonia, with the same look, themes and settings layout as Brain Pending.

## Setting up Microsoft (once)

Microsoft requires an app registration before anything can use the OneDrive API. It's free, takes
about five minutes, and there's no secret, no review and no expiry to worry about:

1. Go to [entra.microsoft.com](https://entra.microsoft.com) and sign in with your Microsoft account.
   If it says you don't have access to a directory, sign up for a free Azure account first; that
   creates one.
2. **App registrations → New registration.**
   - Name: anything, such as *Backup to OneDrive*.
   - Supported account types: **Personal Microsoft accounts only**.
   - Redirect URI: platform **Public client/native (mobile & desktop)**, value `http://localhost`.
3. Click **Register**, then copy the **Application (client) ID** from the overview page.
4. In the app: **Settings → OneDrive**, paste the ID, then **Sign in…**. The browser asks you to
   allow access to your files once.

The app asks for `Files.ReadWrite`, so a folder can go inside folders you already have in OneDrive.
It only ever deletes things it uploaded itself.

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

- **Each folder goes where you say in OneDrive**, such as `Backups/Laptop/my.files`. Folders on the
  way are created if they're missing and used as they are if they exist. Renaming or moving the
  folder in OneDrive afterwards is fine; the app tracks it by ID, not by path.
- **Changes go out as they happen.** A file watcher notices changes, waits for the folder to be quiet
  for a few seconds, then sends them. The whole folder is also compared every hour (configurable), and
  on every start, to catch anything the watcher missed or that changed while the app was closed.
- **Renames and moves are moves in OneDrive, not uploads**, including whole folders and files moved
  while the app was closed (matched by size, time and checksum).
- **Deletes go to OneDrive's recycle bin**, never straight to deletion, so you have 30 days to change
  your mind.
- **Big deletes wait for you.** More than 100 files at once (configurable) shows **Allow deletes** on
  that folder instead. A folder that suddenly turns up empty always waits, because that's usually an
  unplugged drive, not a cleanup. If the folder itself goes missing, nothing changes in OneDrive.
- **Files still being written, or locked by another program, wait** and are tried again shortly.
- **Files OneDrive refuses** (a name it doesn't allow, say) are skipped and logged; the rest carry on,
  and they're tried again at the next full check.
- **Skipped by default:** Syncthing's own files (`.stfolder`, `.stignore`, `.stversions`), its
  half-downloaded temp files, its `*.sync-conflict-*` copies, and `desktop.ini`, `Thumbs.db` and
  Office `~$` lock files. Edit the list in **Settings → Sync**.
- Closing the window keeps it running in the tray. **Quit** is in the tray icon's menu.

## Things to know

- **It's one way.** If you edit a file in OneDrive on your phone, the next local change to that file
  overwrites it. Files deleted in OneDrive are uploaded again the next time they change locally. If
  the whole folder is deleted in OneDrive, it's uploaded again from scratch.
- **Same-named files in the destination are replaced.** The local copy wins, so point a folder at an
  empty or new place in OneDrive, not at one holding different files with the same names.
- **Run it on one computer only.** Syncthing gives every computer the same folder; two copies of this
  app would both upload the same changes.
- **The first upload takes a while.** Files go one at a time to stay inside OneDrive's rate limits.
  After that only changes are sent.
- Links and junctions inside a folder are skipped, not followed.

## Where things are kept

All in `%LocalAppData%\BackupToGoogleDrive`, never in the mirrored folders (so Syncthing doesn't
spread them around):

| File | What |
| --- | --- |
| `settings.json` | Folders, client ID, sync options, theme, window position |
| `themes.json` | Color themes, same format as Brain Pending's |
| `state.db` | What's already in OneDrive (SQLite). Delete it and the next pass uploads everything again |
| `auth\msal.cache` | The sign-in token, encrypted for your Windows account |
| `activity.log` | Everything uploaded, moved and deleted. Rolls over at 5 MB |
