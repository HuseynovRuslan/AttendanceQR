#!/usr/bin/env python3
"""Checks the staging stack's rendered Compose configuration before ops/staging-autodeploy.sh starts it.

Reads `docker compose config --format json` on stdin. Prints one line per problem and exits 1; prints
"ok" and exits 0 when the configuration keeps staging inside its boundary; exits 2 when the input cannot
be read.

    docker compose -p qrlog-staging -f docker-compose.staging.yml -f docker-compose.limits.staging.yml \
        --project-directory /opt/qrlog-staging --env-file /opt/attendanceqr/.env.staging config --format json \
      | python3 -I ops/staging-compose-guard.py --project-dir /opt/qrlog-staging

Why it exists: staging runs on the production host, started by root from cron, so its configuration alone
decides whether a staging container can reach production. The compose files are taken from the production
checkout, never from the branch (ops/staging-autodeploy.sh); this is the second line, for a mistake in
those files. The rule is an ALLOWLIST: a key this file does not know is refused, so a new Compose feature
cannot slip into staging unreviewed. What it holds staging to:

  - no host access: no bind mounts, no host network/pid/ipc/uts/userns/cgroup namespace, no devices, no
    added capabilities, no privileged mode, no Docker API socket, no security profile switched off, no
    sysctls;
  - no production data: only staging's own volumes and networks (names starting with qrlog-staging_); the
    one shared network is qrlog-staging_edge, which only Caddy joins, and nothing on it may answer to a
    name other than its own stg-* service name or qrlog-stg-* container name — Caddy reaches production
    by name (backend, frontend), and a second "backend" there could take production's traffic;
  - nothing published on the host: staging is reached through Caddy only;
  - the branch's code runs with no-new-privileges, and every service under the memory and CPU ceilings
    of docker-compose.limits.staging.yml.

It never prints environment values: staging's secrets are in the rendered configuration.
"""
import argparse
import json
import os
import re
import sys

PROJECT = "qrlog-staging"
PREFIX = PROJECT + "_"
# The only network staging shares with anything: production's Caddy is attached to it. Recognised by its NAME,
# not by `external: true` — a definition that dropped `external` would otherwise pass for a private network.
EXTERNAL_NETWORKS = {"qrlog-staging_edge"}
SERVICE_NAME = re.compile(r"^stg-[a-z0-9][a-z0-9-]*$")
CONTAINER_NAME = re.compile(r"^qrlog-stg-[a-z0-9][a-z0-9-]*$")
NO_NEW_PRIVILEGES = {"no-new-privileges", "no-new-privileges:true", "no-new-privileges=true"}
# Images a service that is NOT built may run. A service that IS built may name no image but its own default
# (<project>-<service>): `image:` on a built service makes Compose TAG the branch's build with that name, so
# `image: caddy:2-alpine` would leave the branch's code under production's image name on this daemon.
ALLOWED_IMAGES = re.compile(r"^postgres:16(\.\d+)*-alpine(@sha256:[0-9a-f]{64})?$")

TOP_KEYS = {"name", "services", "networks", "volumes"}
# Not here on purpose: hostname/domainname (a container's hostname becomes a DNS name on the networks it joins —
# `hostname: backend` would answer for production's backend on the shared network), ports, cap_add, devices, …
SERVICE_KEYS = {
    "build", "image", "container_name", "environment", "restart", "depends_on", "healthcheck",
    "networks", "volumes", "mem_limit", "mem_reservation", "memswap_limit", "cpus", "cpu_shares",
    "pids_limit", "security_opt", "cap_drop", "command", "entrypoint", "labels", "logging",
    "stop_grace_period", "stop_signal", "init", "read_only", "tmpfs", "user", "working_dir", "expose",
    "ulimits", "pull_policy", "platform", "shm_size", "deploy", "privileged",
}
BUILD_KEYS = {"context", "dockerfile", "args", "target", "labels", "no_cache", "pull"}
NETWORK_KEYS = {"name", "external", "ipam", "internal", "labels", "attachable", "enable_ipv6", "driver"}
VOLUME_KEYS = {"name", "labels", "driver"}
VOLUME_MOUNT_KEYS = {"type", "source", "target", "read_only", "volume", "consistency"}
TMPFS_MOUNT_KEYS = {"type", "target", "read_only", "tmpfs"}
INTERNAL_ATTACH_KEYS = {"aliases", "priority", "gw_priority"}
SHARED_ATTACH_KEYS = {"priority", "gw_priority"}
DEPLOY_KEYS = {"resources", "restart_policy"}
RESOURCES_KEYS = {"limits", "reservations"}
LIMIT_KEYS = {"cpus", "memory", "pids"}
RESERVATION_KEYS = {"cpus", "memory"}
LOG_DRIVERS = {None, "json-file", "local"}


def inside(path, base):
    """True when the absolute path `path` is `base` or below it."""
    if not isinstance(path, str) or not os.path.isabs(path):
        return False
    path = os.path.normpath(path)
    base = os.path.normpath(base)
    return path == base or path.startswith(base.rstrip("/") + "/")


def unknown(keys, allowed):
    return sorted(k for k in keys if k not in allowed)


def has_ceiling(svc):
    if svc.get("mem_limit") not in (None, "", 0) and svc.get("cpus") not in (None, "", 0):
        return True
    limits = ((svc.get("deploy") or {}).get("resources") or {}).get("limits") or {}
    return limits.get("memory") not in (None, "", 0) and limits.get("cpus") not in (None, "", 0)


def check(cfg, project_dir):
    """Every problem with the rendered configuration `cfg`, as readable lines; empty when it is fine."""
    problems = []

    def bad(where, what):
        problems.append(f"{where}: {what}")

    if not isinstance(cfg, dict):
        return ["config: not a JSON object"]

    for key in unknown([k for k in cfg if not str(k).startswith("x-")], TOP_KEYS):
        bad("top level", f"'{key}' is not allowed in staging")
    if cfg.get("name") != PROJECT:
        bad("top level", f"the project must be named {PROJECT}")

    networks = cfg.get("networks") or {}
    volumes = cfg.get("volumes") or {}
    if not isinstance(networks, dict) or not isinstance(volumes, dict):
        return problems + ["top level: networks/volumes it cannot read"]

    shared = set()
    for key, net in networks.items():
        net = net or {}
        where = f"network {key}"
        if not isinstance(net, dict):
            bad(where, "a definition it cannot read")
            continue
        for k in unknown(net, NETWORK_KEYS):
            bad(where, f"'{k}' is not allowed")
        name = net.get("name") or ""
        if net.get("external") or name in EXTERNAL_NETWORKS:
            shared.add(key)
            if name not in EXTERNAL_NETWORKS:
                bad(where, f"joins the external network '{name}' — staging shares only qrlog-staging_edge")
            elif not net.get("external"):
                bad(where, f"'{name}' is the network staging shares with Caddy: it must be declared external, never staging's own")
        elif not name.startswith(PREFIX):
            bad(where, f"'{name}' is not one of staging's own networks ({PREFIX}*)")
        if net.get("driver") not in (None, "bridge"):
            bad(where, "only the bridge driver is allowed")

    for key, vol in volumes.items():
        vol = vol or {}
        where = f"volume {key}"
        if not isinstance(vol, dict):
            bad(where, "a definition it cannot read")
            continue
        for k in unknown(vol, VOLUME_KEYS):
            bad(where, f"'{k}' is not allowed (no external volumes, no driver options)")
        name = vol.get("name") or ""
        if not name.startswith(PREFIX):
            bad(where, f"'{name}' is not one of staging's own volumes ({PREFIX}*)")
        if vol.get("driver") not in (None, "local"):
            bad(where, "only the local driver is allowed")

    services = cfg.get("services")
    if not isinstance(services, dict) or not services:
        bad("top level", "no services")
        return problems

    for svc_name, svc in services.items():
        where = f"service {svc_name}"
        svc = svc or {}
        if not isinstance(svc, dict):
            bad(where, "a definition it cannot read")
            continue
        for k in unknown(svc, SERVICE_KEYS):
            bad(where, f"'{k}' is not allowed in staging")
        if svc.get("privileged"):
            bad(where, "privileged mode")
        image = svc.get("image")
        if "build" in svc:
            if image is not None and image != f"{PROJECT}-{svc_name}":
                bad(where, f"a service built from the branch may not name the image '{image}' (its build would be tagged with it)")
        elif not ALLOWED_IMAGES.match(str(image or "")):
            bad(where, f"image '{image}' is not one staging may run")

        attach = svc.get("networks") or {}
        if isinstance(attach, list):
            attach = {n: None for n in attach}
        on_shared = False
        for net_key, spec in attach.items():
            if net_key not in networks:
                bad(where, f"network '{net_key}' is not declared")
                continue
            spec = spec or {}
            if not isinstance(spec, dict):
                bad(where, f"network '{net_key}' settings it cannot read")
                continue
            if net_key in shared:
                on_shared = True
                for k in unknown(spec, SHARED_ATTACH_KEYS):
                    bad(where, f"'{k}' on the shared network '{net_key}' — names there must stay staging's own")
            else:
                for k in unknown(spec, INTERNAL_ATTACH_KEYS):
                    bad(where, f"'{k}' on network '{net_key}' is not allowed")
        if on_shared and not SERVICE_NAME.match(str(svc_name)):
            bad(where, "a service on the shared network must be named stg-* (Caddy resolves names there)")
        cname = svc.get("container_name")
        if cname is not None and not CONTAINER_NAME.match(str(cname)):
            bad(where, f"container_name '{cname}' must be qrlog-stg-*")

        for mount in svc.get("volumes") or []:
            if not isinstance(mount, dict):
                bad(where, "a volume entry it cannot read")
                continue
            kind = mount.get("type")
            if kind == "volume":
                for k in unknown(mount, VOLUME_MOUNT_KEYS):
                    bad(where, f"volume mount option '{k}' is not allowed")
                if mount.get("source") not in volumes:
                    bad(where, f"mounts '{mount.get('source')}', which is not one of staging's own volumes")
            elif kind == "tmpfs":
                for k in unknown(mount, TMPFS_MOUNT_KEYS):
                    bad(where, f"tmpfs option '{k}' is not allowed")
            else:
                bad(where, f"a '{kind}' mount — staging may mount only its own volumes")

        opts = svc.get("security_opt") or []
        if not isinstance(opts, list):
            bad(where, "security_opt it cannot read")
            opts = []
        for opt in opts:
            if str(opt).strip() not in NO_NEW_PRIVILEGES:
                bad(where, f"security_opt '{opt}' is not allowed")
        if "build" in svc and not any(str(o).strip() in NO_NEW_PRIVILEGES for o in opts):
            bad(where, "code built from the branch must run with no-new-privileges")

        build = svc.get("build")
        if build is not None:
            if not isinstance(build, dict):
                bad(where, "a build section it cannot read")
            else:
                for k in unknown(build, BUILD_KEYS):
                    bad(where, f"build option '{k}' is not allowed")
                if not inside(build.get("context"), project_dir):
                    bad(where, "the build context is outside the staging clone")
                dockerfile = build.get("dockerfile")
                if dockerfile is not None:
                    parts = str(dockerfile).replace("\\", "/").split("/")
                    if str(dockerfile).startswith(("/", "\\")) or ".." in parts:
                        bad(where, "the Dockerfile is outside the build context")

        logging = svc.get("logging") or {}
        if not isinstance(logging, dict) or logging.get("driver") not in LOG_DRIVERS:
            bad(where, "only the json-file or local log driver is allowed")

        deploy = svc.get("deploy")
        if deploy is not None:
            if not isinstance(deploy, dict):
                bad(where, "a deploy section it cannot read")
            else:
                for k in unknown(deploy, DEPLOY_KEYS):
                    bad(where, f"deploy option '{k}' is not allowed")
                resources = deploy.get("resources") or {}
                for k in unknown(resources, RESOURCES_KEYS):
                    bad(where, f"deploy.resources '{k}' is not allowed")
                for k in unknown(resources.get("limits") or {}, LIMIT_KEYS):
                    bad(where, f"deploy.resources.limits '{k}' is not allowed")
                for k in unknown(resources.get("reservations") or {}, RESERVATION_KEYS):
                    bad(where, f"deploy.resources.reservations '{k}' is not allowed (no devices)")

        if not has_ceiling(svc):
            bad(where, "no memory and CPU ceiling (docker-compose.limits.staging.yml)")

    return problems


def main(argv=None):
    parser = argparse.ArgumentParser(description="Refuse a staging configuration that could reach the host or production.")
    parser.add_argument("--project-dir", required=True, help="the staging clone (compose --project-directory)")
    args = parser.parse_args(argv)
    try:
        cfg = json.load(sys.stdin)
    except (ValueError, OSError):
        print("config: not valid JSON")
        return 2
    problems = check(cfg, args.project_dir)
    if problems:
        print("\n".join(problems))
        return 1
    print("ok")
    return 0


if __name__ == "__main__":
    sys.exit(main())
