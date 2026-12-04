#!/usr/bin/env bash
set -euo pipefail

GHCR_OWNER="skufiks"
IMAGE_NAME="ghcr.io/${GHCR_OWNER}/undermine-api"
BOT_IMAGE_NAME="ghcr.io/${GHCR_OWNER}/undermine-tg-bot"

GIT_SHA=$(git rev-parse HEAD)
API_IMAGE="${IMAGE_NAME}:sha-${GIT_SHA}"
BOT_IMAGE="${BOT_IMAGE_NAME}:sha-${GIT_SHA}"

echo "==> 1. Create images: ${API_IMAGE}, ${BOT_IMAGE}"
docker build -t "${API_IMAGE}" .
docker build -t "${BOT_IMAGE}" ./telegram-bot

echo "==> 2. Push images in GHCR"
docker push "${API_IMAGE}"
docker push "${BOT_IMAGE}"

echo "==> 3. Start Ansible in images ${API_IMAGE}, ${BOT_IMAGE}"
cd ansible
ansible-playbook -i inventory.ini playbook.yml \
  -e "api_image=${API_IMAGE}" \
  -e "tg_bot_image=${BOT_IMAGE}" \
  "$@"