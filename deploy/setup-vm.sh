#!/usr/bin/env bash
# One-time setup of the bots' VM (a Debian e2-micro - see README.md). Run on
# the VM:   curl -fsSL https://raw.githubusercontent.com/yort5/churchdiscordbot/main/deploy/setup-vm.sh | sudo bash
# Safe to run again. Afterwards: put the settings in /etc/churchdiscordbot/bot.env
# and run  sudo systemctl restart churchdiscordbot
set -euo pipefail
IMAGE=ghcr.io/yort5/churchdiscordbot-worker:latest

# 1 GB of memory is enough for the bots, but apt and docker pulls like
# headroom: a 1 GB swap file.
if [ ! -f /swapfile ]; then
  fallocate -l 1G /swapfile && chmod 600 /swapfile && mkswap /swapfile && swapon /swapfile
  echo '/swapfile none swap sw 0 0' >> /etc/fstab
fi

apt-get update -q
apt-get install -y -q docker.io
systemctl enable --now docker

# Settings (tokens, keys) - readable by root only. Only created the first time.
mkdir -p /etc/churchdiscordbot
if [ ! -f /etc/churchdiscordbot/bot.env ]; then
  cat > /etc/churchdiscordbot/bot.env <<'ENV'
# The bots' settings - one NAME=value per line, no quotes. See deploy/README.md.
Storage__Bucket=
ANTHROPIC_API_KEY=
DiscordBots__church__Token=
DiscordBots__church__ClientSecret=
DiscordBots__church__PublicUrl=
DiscordBots__church__Members__VerifiedRoleId=
DiscordBots__church__Members__ManagerRoleIds__0=
DiscordBots__dicefight__Token=
DiscordBots__dicefight__DiceDex__ApiKey=
ENV
  chmod 600 /etc/churchdiscordbot/bot.env
fi

# The bots, restarted if they ever stop.
cat > /etc/systemd/system/churchdiscordbot.service <<UNIT
[Unit]
Description=Church Discord bots
After=docker.service network-online.target
Requires=docker.service
Wants=network-online.target

[Service]
Restart=always
RestartSec=15
ExecStartPre=-/usr/bin/docker rm -f churchdiscordbot
ExecStart=/usr/bin/docker run --rm --name churchdiscordbot --env-file /etc/churchdiscordbot/bot.env --memory=450m --log-driver=journald $IMAGE
ExecStop=/usr/bin/docker stop churchdiscordbot

[Install]
WantedBy=multi-user.target
UNIT

# Every 5 minutes: pull the image GitHub published, and restart the bots
# when it's a new one - so a push to main reaches the VM within minutes.
cat > /usr/local/bin/churchdiscordbot-update <<SCRIPT
#!/usr/bin/env bash
set -euo pipefail
before=\$(docker image inspect --format '{{.Id}}' $IMAGE 2>/dev/null || true)
docker pull -q $IMAGE >/dev/null
after=\$(docker image inspect --format '{{.Id}}' $IMAGE)
if [ "\$before" != "\$after" ]; then
  echo "New bot image \$after - restarting."
  systemctl restart churchdiscordbot
  docker image prune -f >/dev/null
fi
SCRIPT
chmod 755 /usr/local/bin/churchdiscordbot-update

cat > /etc/systemd/system/churchdiscordbot-update.service <<'UNIT'
[Unit]
Description=Update the church Discord bots' image
After=docker.service

[Service]
Type=oneshot
ExecStart=/usr/local/bin/churchdiscordbot-update
UNIT

cat > /etc/systemd/system/churchdiscordbot-update.timer <<'UNIT'
[Unit]
Description=Check for a new church Discord bots image every 5 minutes

[Timer]
OnBootSec=2min
OnUnitActiveSec=5min

[Install]
WantedBy=timers.target
UNIT

systemctl daemon-reload
docker pull -q $IMAGE
systemctl enable --now churchdiscordbot churchdiscordbot-update.timer
echo
echo "Done. Next: sudo nano /etc/churchdiscordbot/bot.env  then  sudo systemctl restart churchdiscordbot"
echo "Logs:      sudo journalctl -u churchdiscordbot -f"
