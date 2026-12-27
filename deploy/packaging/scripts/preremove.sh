#!/bin/sh
set -eu

if command -v systemctl >/dev/null 2>&1; then
  systemctl stop scheduler-agent.service >/dev/null 2>&1 || true
  systemctl stop scheduler-manager.service >/dev/null 2>&1 || true
  systemctl disable scheduler-agent.service >/dev/null 2>&1 || true
  systemctl disable scheduler-manager.service >/dev/null 2>&1 || true
fi
