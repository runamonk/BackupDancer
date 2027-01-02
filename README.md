# Backup Dancer

![Backup Dancer: copies your folders to Google Drive or Koofr](docs/banner.png)

**One-way mirror from local folders into Google Drive or Koofr, from the system tray.**

Pick one or more local folders (say, your Syncthing folder) and everything in them is copied into
Google Drive as it changes, including renames and deletes. You don't need a local copy of Google
Drive. Your phone and tablet then see the files in the Google Drive app and download them when you
open them. Each folder can go to Google Drive or to [Koofr](https://koofr.eu) instead.

It was called *Backup to Google Drive* until 1.1.0; settings and sign-ins carry over by themselves.

![The main window: two folders uploading with time left, one up to date](docs/screenshot.png)

C# / .NET 10 and Avalonia, with the same look, themes and settings layout as Brain Pending.

An [Android test build](android/README.md) is available for backing up phone folders to Google Drive.

## Install

Download the latest `BackupDancer-x.y.z-win-x64.zip` from [Releases](../../releases), unzip it
anywhere, and run `BackupDancer.exe`. Nothing else is needed. It updates itself from then on
(**Settings → General → Updates to this app**), never in the middle of an upload.

## Signing in to Google Drive

In an official release, choose **Sign in with Google** on the main window or in **Settings → Google Drive**.
Choose your account in the browser and approve access. No Google Cloud project or client file is needed.
Backup Dancer uses the `drive.file` scope for files it creates or that you explicitly share with it.

### Advanced: using your own OAuth client

Local builds need a custom client. Official releases keep using any client you already loaded, along
with its saved sign-in. To change clients, sign out first. Switching Google Cloud projects can prevent
the app from accessing earlier uploads. Keep a copy of your client JSON before removing a custom client.

1. Open [Google Cloud Console](https://console.cloud.google.com/) and create a project (any name).
2. **APIs & Services → Library**: find **Google Drive API** and turn it on.
3. Configure **Google Auth Platform → Branding / Audience** and add `drive.file` in **Data access**.
4. For an external client, publish to **In production** for long-lived sign-ins. In testing,
   refresh tokens for this scope expire after seven days.
5. **Clients → Create client**, type **Desktop app**. Download the JSON file.
6. Open **Settings → Google Drive → Advanced → Load client file…**, choose the JSON, then **Sign in with Google**.

## Setting up Koofr (instead of, or as well as, Google)

1. On Koofr's website: **Preferences → Password → App passwords**, and generate one (any name). Your
   own password won't work here.
2. In the app: **Settings → Koofr**, enter your Koofr email and that app password, then **Sign in**.

The app checks it with Koofr and saves it encrypted for your Windows account. Then pick **Koofr** under
**Back up to** when adding a folder.

## Run

Install the .NET 10 SDK. In VS Code, pick **Backup Dancer** in Run and Debug and press
**F5**, or:

```powershell
dotnet run --project src/BackupDancer
dotnet test
publish.cmd   # self-contained build into C:\my.files\Tools\BackupDancer
```

`--tray` starts it hidden in the tray; **Start when I sign in to Windows** in Settings uses that.

Local builds (including `publish.cmd`) are version `0.0.0-dev` and never update themselves.

## Release

Set the GitHub Actions repository secret `GOOGLE_OAUTH_CLIENT_JSON` to the release **Desktop app**
client JSON. Only tagged releases embed the client ID and client secret. Desktop clients are public:
anyone with the binary can extract those values. Never supply web server credentials or user tokens.
Sign-in uses PKCE, and Windows encrypts each user's tokens locally.

Push a tag such as `v1.2.3`. The Build workflow tests, publishes, zips and creates the GitHub release,
and installed copies pick it up within 24 hours (Settings → General sets how often they look). A tag
with a dash, such as `v1.2.3-test`, makes a pre-release, which the app never installs.

## How it behaves

- **Each folder goes where you say in Google Drive**, such as `Backups/Laptop/my.files`, or straight
  into My Drive if you leave the place empty. Folders on the way are created if they're missing. Ones
  this app made before are reused; folders you made yourself are invisible to it, so it makes its own
  alongside them. Renaming or moving the folder in Drive afterwards is fine; the app tracks it by ID,
  not by path.
- **Koofr works the same way**, with two differences. Koofr finds things by path, so move or rename
  the destination with **Edit…** in the app, not on Koofr's website: there it looks deleted and is
  uploaded again. And what's already there is used as it is, whoever put it there: folders, and files
  with the same name, size and checksum (from an earlier rclone backup, say) aren't uploaded again.
  Files in Koofr that aren't on this computer are left alone.
  Switching a folder between Google Drive and Koofr in **Edit…** uploads it all to the new one and
  leaves the old copy alone.
- **Pick which subfolders go**, in a tree of checkboxes when adding or editing a folder. Unchecking a
  folder leaves out everything in it; checking one folder inside an unchecked one brings back just that
  branch. New subfolders are included until you uncheck them. Unchecking something already uploaded
  deletes it from the service (to the trash; big deletes wait for you), and checking it again uploads it.
- **Edit… changes a folder later** (in the folder's **⋯** menu). A new place in the service moves
  what's already there instead of uploading it again. A different folder on this computer makes the
  service match the new one, so anything not in it is deleted there (big deletes still wait for you).
- **Progress shows as it goes:** a bar per folder with folders to create, then files and bytes to
  send, and roughly how long is left; the same in the status bar and the tray icon's tooltip. The
  estimate counts each file or folder as about a megabyte's worth of time on top of its size, so it's
  sensible for big files and for piles of small ones.
- **Changes go out as they happen.** A file watcher notices changes, waits for the folder to be quiet
  for a few seconds, then sends them. The whole folder is also compared every hour, and on start
  (any number of minutes, hours or days in **Settings → Backup defaults**, or at a set time such as Saturdays at
  2:00), to catch anything the watcher missed or that changed while the app was closed. A set time
  that's missed because the computer was off or asleep runs as soon as it's back; otherwise starting the app
  or saving changes waits for it. Turn off **Send changes as they happen** there and only
  those checks (and **Sync now**) find changes, which suits a machine that's only a backup.
- **Renames and moves are moves in the service, not uploads**, including whole folders and files moved
  while the app was closed (matched by size, time and checksum).
- **Deletes go to the service's trash**, never straight to deletion, so you can change your mind (Google keeps them 30 days).
- **Big deletes wait for you.** More than 100 files at once (configurable, or turned off in
  **Settings → Backup defaults**) shows **Allow deletes** on that folder instead. A folder that suddenly turns up empty always waits, because that's usually an
  unplugged drive, not a cleanup. If the folder itself goes missing, nothing changes in the service.
- **Files still being written, or locked by another program, wait** and are tried again shortly.
  Renaming or deleting a file while it uploads is fine; the next pass catches up.
- **Files the service refuses** are skipped and logged; the rest carry on, and they're tried again at the
  next full check.
- **Skipped by default:** Syncthing's own files (`.stfolder`, `.stignore`, `.stversions`), its
  half-downloaded temp files, its `*.sync-conflict-*` copies, and `desktop.ini`, `Thumbs.db` and
  Office `~$` lock files. Edit the standard and developer lists in **Settings → Exclusions**.
  Changes to a list apply to all backups using it. The two checkboxes here set the starting choices
  for new backups only (standard on, developer off by default).
- **Exclusions** in Add/Edit folder lets you select either shared list, both or neither.
  Additional rules apply only to this backup, regardless of the checkboxes.
  Names match anywhere. Paths start at the backup root. `*` and `?` match within a name, and `**`
  matches zero or more folders. For example, `**/bin/Debug/**` skips Debug output while keeping
  other files in `bin`. Excluding previously backed-up files can move the remote copies to the trash.
  Hover over **ignored** for separate totals for filters and unchecked folders. Each byte counts once.
  Sizes exclude links and junctions; partial totals mean some entries couldn't be read.
  **Developer exclusions** skip `.git`, `node_modules`, .NET Debug and Release output, `artifacts`,
  local NuGet packages, Rust build output, test results and common development caches.
  Remove `.git` from the exclusion lists if you want local history, unpushed commits and stashes backed up.
- **Schedule** lets each folder inherit or override the full check interval, day and time, and live
  monitoring. Jobs checked every so often also check on startup. Jobs with a set day and time wait for it,
  even when new or just edited, unless a check was missed, cut short or failed. **Manual only** waits for **Sync now** and turns
  off monitoring. The tray's **Sync now** includes manual jobs.
- **Something went wrong?** The folder says what, and when it'll try again by itself (a minute
  later). **Retry** on the folder, or **Retry now** in the tray menu, tries straight away.
- **The tray icon shows what's going on:** a spinning blue badge while syncing, a green tick for a few
  seconds when it's done, amber when deletes are waiting for you, red when something's wrong, grey
  when paused, and the plain icon when everything's up to date.
- **It lives in the tray.** Starting it opens the window only while there's setup to do; after that it
starts hidden. Click the tray icon, or start it again, to open the window. Closing the window keeps
it running; **Quit** is in the tray icon's menu.
- **Start when I sign in to Windows** (Settings → General) starts it hidden in the tray. Turn it on
  from the published copy (`publish.cmd`), not from a debug run, so Windows starts the right exe.

## Things to know

- **It's one way.** If you edit a file in Google Drive or Koofr on your phone, the next local change to that file
  overwrites it. Files deleted there are uploaded again the next time they change locally. If the
  whole folder is deleted or trashed there, it's uploaded again from scratch.
- **Google Drive allows duplicate names.** If you remove a folder from the app and add it back to the same
  place, unchanged files are recognised and not uploaded again, but changed ones are uploaded next to the
  old ones. **⋯ → Remove duplicates…** sends extra copies of identical files to the trash and merges
  folders with the same name. Run it on the computer that backs up that folder.
- **Send each folder to each place from one computer only.** Syncthing gives every computer the same
  folder; two copies of this app sending it to the same place would both upload the same changes. One
  computer to Google Drive and another to Koofr is fine.
- **The first upload takes a while.** Files go one at a time to stay inside the service's rate limits.
  After that only changes are sent.
- Links and junctions inside a folder are skipped, not followed.

## Where things are kept

All in `%LocalAppData%\BackupDancer`, never in the mirrored folders (so Syncthing doesn't
spread them around):

| File | What |
| --- | --- |
| `settings.json` | Folders, sync options, theme, window position |
| `themes.json` | Color themes, same format as Brain Pending's |
| `state.db` | What's already uploaded (SQLite). Delete it and the next pass uploads everything again |
| `auth\client.dat` | Your OAuth client file, encrypted for your Windows account |
| `auth\token-*.dat` | The sign-in token, encrypted the same way |
| `auth\koofr.dat` | Your Koofr email and app password, encrypted the same way |
| `activity.log` | Everything uploaded, moved and deleted. Rolls over at 5 MB |
