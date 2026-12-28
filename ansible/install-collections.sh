#!/usr/bin/env bash
# Installs the Ansible collections used by the playbooks directly from pinned
# GitHub tags. It does not call galaxy.ansible.com, so deployments do not depend
# on the Galaxy API being available.
set -euo pipefail

# Respect the first configured collection path when callers override it
# (ANSIBLE_COLLECTIONS_PATH may contain multiple colon-separated directories).
COLLECTIONS_ROOT="${HOME}/.ansible/collections"
if [[ -n "${ANSIBLE_COLLECTIONS_PATH:-}" ]]; then
  COLLECTIONS_ROOT="${ANSIBLE_COLLECTIONS_PATH%%:*}"
fi

install_collection() {
  local namespace="$1"
  local name="$2"
  local repo="$3"
  local version="$4"
  local url="https://github.com/ansible-collections/${repo}.git"
  local target="${COLLECTIONS_ROOT}/ansible_collections/${namespace}/${name}"
  local attempt
  local installed_version

  if [[ -f "${target}/galaxy.yml" ]]; then
    installed_version="$(awk '/^version:/ {print $2; exit}' "${target}/galaxy.yml" | tr -d "\"'")"
    if [[ "${installed_version}" == "${version}" ]]; then
      echo "${namespace}.${name} ${version} is already installed in ${target}"
      return 0
    fi
  fi

  mkdir -p "$(dirname "${target}")"
  for attempt in 1 2 3; do
    rm -rf "${target}"
    echo "Installing ${namespace}.${name} ${version} from ${url} (attempt ${attempt}/3)"
    if git clone --quiet --depth 1 --branch "${version}" "${url}" "${target}"; then
      installed_version="$(awk '/^version:/ {print $2; exit}' "${target}/galaxy.yml" 2>/dev/null | tr -d "\"'")"
      if [[ "${installed_version}" == "${version}" ]]; then
        return 0
      fi
      echo "Collection ${namespace}.${name} reported version '${installed_version}', expected '${version}'" >&2
    fi
    sleep $((attempt * 2))
  done

  echo "Failed to install ${namespace}.${name} ${version} from GitHub" >&2
  return 1
}

install_collection community general community.general "${COMMUNITY_GENERAL_VERSION:-14.1.0}"
install_collection community postgresql community.postgresql "${COMMUNITY_POSTGRESQL_VERSION:-5.1.5}"
install_collection ansible posix ansible.posix "${ANSIBLE_POSIX_VERSION:-2.2.2}"
install_collection community hashi_vault community.hashi_vault "${HASHI_VAULT_VERSION:-7.1.0}"

if command -v ansible-galaxy >/dev/null 2>&1; then
  ansible-galaxy collection list 2>/dev/null | grep -E 'community\.general|community\.postgresql|ansible\.posix|community\.hashi_vault' || true
fi
