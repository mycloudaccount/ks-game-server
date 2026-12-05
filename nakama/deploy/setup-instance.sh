#!/bin/bash
# Lightsail launch script (runs once as root on first boot): Docker, the Compose plugin, a deploy folder.
set -euo pipefail
export DEBIAN_FRONTEND=noninteractive
apt-get update
apt-get install -y docker.io docker-compose-v2
systemctl enable --now docker
usermod -aG docker ubuntu
mkdir -p /opt/ks-nakama/modules
chown -R ubuntu:ubuntu /opt/ks-nakama
# 1 GB swap so Postgres, Nakama and Caddy have headroom on the 2 GB plan.
if [ ! -f /swapfile ]; then
  fallocate -l 1G /swapfile
  chmod 600 /swapfile
  mkswap /swapfile
  swapon /swapfile
  echo '/swapfile none swap sw 0 0' >> /etc/fstab
fi
touch /opt/ks-nakama/.setup-complete
