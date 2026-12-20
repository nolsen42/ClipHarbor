# Snap

ClipHarbor's snap is for the Snap Store, which Ubuntu's App Center shows. Once it's published there, people install it with:

```sh
sudo snap install clipharbor
```

Snaps update themselves in the background. Each release also has the files `ClipHarbor-linux-x64.snap` and `ClipHarbor-linux-arm64.snap`. Installed from a file, a snap doesn't update and has to be installed with `--dangerous`, because the store didn't sign it.

## Files

The recipe has to live in `snap/` at the top of the repository, where snapcraft looks for it:

- `snap/snapcraft.yaml` is the build recipe. It builds ClipHarbor from source. It includes Ubuntu's ffmpeg, plus yt-dlp with the Python it runs on.
- `snap/gui/clipharbor.desktop` and `snap/gui/clipharbor.png` are the menu entry (with `clipharbor://` links) and the icon.

In a snap, ClipHarbor notices where it's running (`Platform.IsSnap`):

- Its own app updater is turned off, and Settings says the snap updates itself.
- yt-dlp comes with the snap. On the first start it's copied to `~/snap/clipharbor/common/tools`, and that copy updates itself daily as on other systems. The Deno helper installs there too, as usual.
- Start-at-login writes `~/snap/clipharbor/current/.config/autostart/clipharbor.desktop`, and snapd starts ClipHarbor from it at sign-in.
- A snap's `HOME` is `~/snap/clipharbor/<version>`. Downloads still default to the real Videos folder. yt-dlp is run with the real `HOME`, so it finds the browsers' sign-in.

## Permissions

| Permission | What it's for | Connected |
| --- | --- | --- |
| `network` | Downloading | Automatically |
| `home`, `removable-media` | Saving to your folders and to USB drives | `home` automatically. Drives need `sudo snap connect clipharbor:removable-media`. |
| `unity7`, plus the desktop ones from the GNOME extension | Window, tray icon, notices, file picker | Automatically |
| `browser-sign-in` (personal-files, read-only) | "Use sign-in from browser": the cookies of Firefox, Chrome, Chromium, Brave, Edge, Opera and Vivaldi (including Ubuntu's Firefox and Chromium snaps) | By hand: `sudo snap connect clipharbor:browser-sign-in` |
| `password-manager-service` | The keyring that Chrome-family browsers lock their cookies with | By hand: `sudo snap connect clipharbor:password-manager-service` |

The store reviews snaps that ask for `personal-files` and `password-manager-service` by hand. The first upload waits for that review. You can ask the reviewers on the [Snapcraft forum](https://forum.snapcraft.io/c/store-requests/19) to connect `browser-sign-in` automatically.

## How releases publish it

The release workflow (`.github/workflows/build.yml`) does this:

1. **`snap`** builds the snap on an x64 and an ARM runner. It sets the release's version in `snapcraft.yaml`, and each build takes the newest yt-dlp.
2. **`snap-publish`** attaches both `.snap` files to the release. If the `SNAPCRAFT_STORE_CREDENTIALS` secret is set, it also uploads them to the store's `stable` channel.

### One-time setup

1. Make an account on [snapcraft.io](https://snapcraft.io) (it's an Ubuntu One account).
2. On Linux (the VM works), install snapcraft and reserve the name:

   ```sh
   sudo snap install snapcraft --classic
   snapcraft login
   snapcraft register clipharbor
   ```

3. Make a store login for GitHub that can only upload ClipHarbor:

   ```sh
   snapcraft export-login --snaps=clipharbor --acls=package_access,package_push,package_update,package_release --expires=2027-12-31 clipharbor-store-login.txt
   ```

   On GitHub, go to **Settings → Secrets and variables → Actions → New repository secret**. Name it `SNAPCRAFT_STORE_CREDENTIALS` and paste the whole contents of `clipharbor-store-login.txt`. Then delete the file, and never commit it. Make a new login before it expires.

4. **Publish a release** with the Run workflow button. Until the store has reviewed the permissions, the upload is held and the snap shows up only after approval.

## Trying a build on Linux

Run these in the top folder of the repository:

```sh
sudo snap install snapcraft --classic
sudo snap install lxd && sudo lxd init --auto
snapcraft
sudo snap install --dangerous ./clipharbor_*.snap
clipharbor
```

`snapcraft` builds in an LXD container, so your system stays clean. The first build takes a while, because it downloads .NET and the Ubuntu packages.

What to check:

- Downloads work, including 1080p (needs ffmpeg) and MP3.
- They're saved in your real `~/Videos/ClipHarbor`.
- The tray icon appears, and the done notice shows.
- Start-at-login works (turn it on, sign out and back in).
- Settings shows no app updater.
- `clipharbor://` links from the browser extension open it.
- With `browser-sign-in` connected, "Use sign-in from browser" works with Firefox, including Ubuntu's Firefox snap, and with Ubuntu's Chromium snap.

Remove it with `sudo snap remove clipharbor`.
