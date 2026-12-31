# Running the bots

Two pieces, each where it fits:

| Piece | Where | Why |
|---|---|---|
| **Worker** (`src/ChurchDiscordBot.Worker`): every bot and its commands | A free **e2-micro VM** on Google Cloud | A bot must stay connected to Discord all day, or it misses commands ("The application did not respond"). Cloud Run pauses idle containers, so it can't host them cheaply. |
| **Verify** (`src/ChurchDiscordBot.Verify`): the "Verify with Discord" page | Its own small **Cloud Run** service | Discord sends people back to a web page after they share their email. It only wakes when someone clicks, and stays within Cloud Run's free tier. |

Both keep their data in one Cloud Storage bucket: game libraries, and each server's member directory. Both of them change the member directory, so writes only succeed if nobody else changed the file since it was read, and a write that loses the race is redone.

Secrets go in settings on the VM and in Cloud Run, never in this repo.

## 1. A bucket

Cloud Storage → **Create bucket**, e.g. `barnabasbot-data`: a single region
in the US (us-central1), Standard storage, the rest as it comes.

## 2. The verify service (Cloud Run)

**Connect the repo and build settings**

1. Cloud Run → **Deploy container** → **Service**.
2. Choose **Continuously deploy from a repository (source or function)** →
   **Set up with Cloud Build**.
3. Repository provider **GitHub**. If `yort5/churchdiscordbot` isn't in the
   Repository list: **Manage connected repositories** (1st gen, like
   DiceFight2026) → it opens GitHub's *Google Cloud Build* app → under
   Repository access add `churchdiscordbot` → Save → back in Google Cloud,
   pick it. Tick the box under it → **Next**.
4. Build configuration: Branch `^main$`, Build type **Dockerfile**, Source
   location `/Dockerfile` (the default) → **Save**.

**The service's settings** (same page, below)

5. Service name `barnabasbot-verify`, region **us-central1**.
6. Authentication: **Allow public access** (unauthenticated) - it's a page
   people open from Discord.
7. Billing **Request-based**; scaling: minimum instances **0**, maximum **1**.
8. Open **Containers, Volumes, Networking, Security**:
   - **Variables & Secrets** tab → Add variable for each:
     - `Storage__Bucket` = `barnabasbot-data`
     - `DiscordBots__church__Token` = Barnabas's bot token
     - `DiscordBots__church__ClientSecret` = Barnabas's client secret
       (Developer Portal → OAuth2 → Client Secret)
     - `DiscordBots__church__Members__VerifiedRoleId` = the Verified role's id
   - **Security** tab → Service account → **Create service account**, name
     it `barnabasbot` (no roles needed here) → Create, and make sure it's
     selected.
9. **Create.** The first build takes a few minutes; Cloud Build → History
   shows it if anything fails.

**Afterwards**

10. Copy the service's URL from the top of its page
    (`https://barnabasbot-verify-….run.app`). **Edit & deploy new revision**
    → Variables & Secrets → add `DiscordBots__church__PublicUrl` = that URL →
    **Deploy**.
11. Let it use the bucket: Cloud Storage → `barnabasbot-data` →
    **Permissions** → **Grant access** → New principals: the `barnabasbot@…`
    service account's email → Role **Storage Object User** → Save.
12. Check: opening the URL shows "Church Discord bot - verify service."

## 3. Discord Developer Portal (Barnabas's app → OAuth2)

- **Redirects → Add**: `<verify service URL>/discord/church/verify`, exactly.
- **Client Secret**: this is the value for `ClientSecret` in steps 2 and 4.

## 4. The VM (the bots)

1. Compute Engine → **Create instance**:
   - Region **us-central1**, us-west1 or us-east1. Only those get the free e2-micro.
   - Machine type: **e2-micro**.
   - Boot disk: **Debian 12**, **Standard persistent disk**, 30 GB. Free up to 30 GB, but only on the *standard* disk type.
   - Identity and API access: the same **service account** as the verify service (`barnabasbot`), and access scopes **Allow full access to all Cloud APIs**. The default scopes only allow *reading* storage, and the bots need to write.
   - No firewall changes: the bots only connect out, so nothing needs to reach the VM.
2. Once it's running, click **SSH** and run:
   ```
   curl -fsSL https://raw.githubusercontent.com/yort5/churchdiscordbot/main/deploy/setup-vm.sh | sudo bash
   ```
   This installs Docker and the bots' service, plus a timer that installs each new version within about five minutes of GitHub publishing it.
3. Fill in the settings: `sudo nano /etc/churchdiscordbot/bot.env`. Use one `NAME=value` per line, with no quotes:
   - `Storage__Bucket`: `barnabasbot-data`
   - `ANTHROPIC_API_KEY`: for photo scans
   - `DiscordBots__church__Token`, `DiscordBots__church__ClientSecret`, and `DiscordBots__church__PublicUrl` (the verify service's URL)
   - `DiscordBots__church__Members__VerifiedRoleId` and `DiscordBots__church__Members__ManagerRoleIds__0` (`__1`, … for more roles)
   - `DiscordBots__dicefight__Token`: the Dice Masters bot (`/card`, `/team`)
   - optional: `DiscordBots__dicefight__DiceDex__ApiKey`: the key DiceDex gave for sending its members' trade and friend notifications as direct messages (the `dicedex` feature). Without it the bot sends none.
   - optional: `DiscordBots__boardgames__Token`, `DiscordBots__church__GameLibrary__ManagerRoleIds__0`
   - later, for emailed codes: `DiscordBots__church__Members__Smtp__Host=smtp.gmail.com`, `…__Smtp__UserName=`, `…__Smtp__From=`, `…__Smtp__Password=`

   Then run `sudo systemctl restart churchdiscordbot`.
4. Check it: `sudo journalctl -u churchdiscordbot -f` should show `Bot church: registered /games, /introduce, …`. Press Ctrl+C to stop watching.

The image is `ghcr.io/yort5/churchdiscordbot-worker`, published by `.github/workflows/worker.yml` on every push to `main`. **The first time it's published, make the package public**: GitHub → your profile → Packages → churchdiscordbot-worker → Package settings → Change visibility → Public. That lets the VM pull it without a password. The image holds the code only, never settings.

### Day to day

- Logs: `sudo journalctl -u churchdiscordbot -f`
- Change a setting: edit `/etc/churchdiscordbot/bot.env`, then `sudo systemctl restart churchdiscordbot`
- Update now instead of waiting: `sudo churchdiscordbot-update`
- Stop the bots: `sudo systemctl stop churchdiscordbot`. They start again on reboot, or with `start`.

### The free tier, roughly

One e2-micro in those regions, a 30 GB standard disk and 1 GB a month of outbound traffic are free. Discord traffic is tiny. Photo scans upload the photo to Anthropic, a few MB each: dozens a month fit, hundreds would cost a little.
