#!/usr/bin/env bash
set -euo pipefail

# Pinned official bundle for the AppHost SDK. This script targets Linux x64 CI.
test "$(uname -s)-$(uname -m)" = "Linux-x86_64"
aspire_install_dir="${1:?Provide an absolute installation directory}"
case "$aspire_install_dir" in /*) ;; *) exit 2 ;; esac
aspire_archive="$(mktemp)"
trap 'rm -f "$aspire_archive"' EXIT
curl --fail --location --retry 3 --output "$aspire_archive" \
  https://github.com/microsoft/aspire/releases/download/v17.0.2/aspire-cli-linux-x64-17.0.2.tar.gz
printf '%s  %s\n' \
  3eaddca4050f026994a3957dd25385e6a0941813abd5228df6ee8698fca6b8c7e00087f0183744c73a18e6ec3de674aa7b47529bbbf82fa71c53c10ae9ba8551 \
  "$aspire_archive" | sha512sum --check
mkdir -p "$aspire_install_dir"
tar -xzf "$aspire_archive" -C "$aspire_install_dir"
if test -n "${GITHUB_PATH:-}"; then printf '%s\n' "$aspire_install_dir" >> "$GITHUB_PATH"; fi
"$aspire_install_dir/aspire" --version
