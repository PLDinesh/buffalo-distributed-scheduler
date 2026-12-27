#!/bin/sh
set -eu

for svc_user in scheduler-manager scheduler-agent; do
  if ! getent group "$svc_user" >/dev/null 2>&1; then
    groupadd --system "$svc_user" >/dev/null 2>&1 || addgroup --system "$svc_user" >/dev/null 2>&1 || true
  fi
  if ! id "$svc_user" >/dev/null 2>&1; then
    useradd --system --gid "$svc_user" --home-dir "/var/lib/$svc_user" --shell /usr/sbin/nologin "$svc_user" >/dev/null 2>&1 || \
      adduser --system --ingroup "$svc_user" --home "/var/lib/$svc_user" --no-create-home "$svc_user" >/dev/null 2>&1 || true
  fi
  mkdir -p "/var/lib/$svc_user"
  chown -R "$svc_user:$svc_user" "/var/lib/$svc_user" || true
done

mkdir -p /etc/scheduler
chmod 755 /usr/local/bin/scheduler-cli || true
chmod 755 /opt/scheduler-manager/Scheduler.Manager || true
chmod 755 /opt/scheduler-agent/Scheduler.Agent || true

if command -v systemctl >/dev/null 2>&1; then
  systemctl daemon-reload || true
fi
