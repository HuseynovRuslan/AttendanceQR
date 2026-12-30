#!/usr/bin/env python3
"""Tests for ops/staging-compose-guard.py: the staging configuration it accepts, and every way out of the
staging boundary it must refuse. No Docker needed — the input is the JSON `docker compose config` prints;
ops/tests/staging-isolation.test.sh checks the same guard against real Compose output.

    python3 -I ops/tests/staging-compose-guard.test.py
"""
import copy
import importlib.util
import io
import json
import os
import sys
import unittest
from contextlib import redirect_stdout

HERE = os.path.dirname(os.path.abspath(__file__))
SPEC = importlib.util.spec_from_file_location("guard", os.path.join(HERE, "..", "staging-compose-guard.py"))
guard = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(guard)

CLONE = "/opt/qrlog-staging"
SECRET = "STAGING-SECRET-VALUE-0123456789"

# What `docker compose config --format json` gives for docker-compose.staging.yml +
# docker-compose.limits.staging.yml: the shape the guard must accept.
BASE = {
    "name": "qrlog-staging",
    "services": {
        "stg-db": {
            "image": "postgres:16-alpine",
            "restart": "unless-stopped",
            "environment": {"POSTGRES_USER": "qrlog_stg", "POSTGRES_PASSWORD": SECRET, "POSTGRES_DB": "qrlog_stg"},
            "volumes": [{"type": "volume", "source": "stgdata", "target": "/var/lib/postgresql/data", "volume": {}}],
            "healthcheck": {"test": ["CMD-SHELL", "pg_isready"], "interval": "5s", "timeout": "3s", "retries": 12},
            "networks": {"default": None},
            "command": None,
            "entrypoint": None,
            "mem_limit": "1073741824",
            "cpus": 1,
        },
        "stg-backend": {
            "build": {"context": CLONE, "dockerfile": "src/AttendanceQR.Api/Dockerfile"},
            "container_name": "qrlog-stg-backend",
            "restart": "unless-stopped",
            "environment": {"Jwt__SigningKey": SECRET},
            "depends_on": {"stg-db": {"condition": "service_healthy", "required": True}},
            "networks": {"default": {"aliases": ["backend"]}, "edge": None},
            "security_opt": ["no-new-privileges:true"],
            "command": None,
            "entrypoint": None,
            "mem_limit": "1073741824",
            "cpus": 2,
        },
        "stg-frontend": {
            "build": {"context": CLONE + "/frontend", "dockerfile": "Dockerfile",
                      "args": {"VITE_API_URL": "https://api-test.qrlog.az", "VITE_CARTO_KEY": ""}},
            "container_name": "qrlog-stg-frontend",
            "restart": "unless-stopped",
            "depends_on": {"stg-backend": {"condition": "service_started", "required": True}},
            "networks": {"default": None, "edge": None},
            "security_opt": ["no-new-privileges:true"],
            "command": None,
            "entrypoint": None,
            "mem_limit": "134217728",
            "cpus": 0.5,
        },
    },
    "networks": {
        "default": {"name": "qrlog-staging_default", "ipam": {}},
        "edge": {"name": "qrlog-staging_edge", "ipam": {}, "external": True},
    },
    "volumes": {"stgdata": {"name": "qrlog-staging_stgdata"}},
}


def problems(cfg):
    return guard.check(cfg, CLONE)


def with_change(change):
    cfg = copy.deepcopy(BASE)
    change(cfg)
    return cfg


def svc(cfg, name):
    return cfg["services"][name]


class Accepts(unittest.TestCase):
    def test_the_staging_configuration(self):
        self.assertEqual(problems(BASE), [])

    def test_privileged_false_and_extension_keys(self):
        cfg = with_change(lambda c: (svc(c, "stg-backend").update(privileged=False), c.update({"x-note": 1})))
        self.assertEqual(problems(cfg), [])

    def test_networks_as_a_list(self):
        cfg = with_change(lambda c: svc(c, "stg-frontend").update(networks=["default", "edge"]))
        self.assertEqual(problems(cfg), [])

    def test_a_tmpfs_mount_and_dropped_capabilities(self):
        cfg = with_change(lambda c: svc(c, "stg-backend").update(
            volumes=[{"type": "tmpfs", "target": "/tmp"}], cap_drop=["ALL"]))
        self.assertEqual(problems(cfg), [])

    def test_a_built_service_named_by_its_own_default_image(self):
        cfg = with_change(lambda c: svc(c, "stg-backend").update(image="qrlog-staging-stg-backend"))
        self.assertEqual(problems(cfg), [])

    def test_a_pinned_postgres_image(self):
        for image in ("postgres:16-alpine", "postgres:16.6-alpine", "postgres:16-alpine@sha256:" + "a" * 64):
            with self.subTest(image=image):
                self.assertEqual(problems(with_change(lambda c, i=image: svc(c, "stg-db").update(image=i))), [])

    def test_ceilings_given_under_deploy(self):
        def change(c):
            s = svc(c, "stg-backend")
            del s["mem_limit"], s["cpus"]
            s["deploy"] = {"resources": {"limits": {"memory": "1073741824", "cpus": "2"}}}
        self.assertEqual(problems(with_change(change)), [])


class RefusesHostAccess(unittest.TestCase):
    def refused(self, change, *fragments):
        found = problems(with_change(change))
        self.assertTrue(found, "expected a refusal")
        text = "\n".join(found)
        for fragment in fragments:
            self.assertIn(fragment, text)
        return text

    def test_privileged(self):
        self.refused(lambda c: svc(c, "stg-backend").update(privileged=True), "privileged")

    def test_added_capabilities(self):
        self.refused(lambda c: svc(c, "stg-backend").update(cap_add=["SYS_ADMIN"]), "cap_add")

    def test_host_namespaces(self):
        for key, value in (("network_mode", "host"), ("pid", "host"), ("ipc", "host"), ("uts", "host"),
                           ("userns_mode", "host"), ("cgroup", "host"), ("cgroup_parent", "x")):
            with self.subTest(key=key):
                self.refused(lambda c, k=key, v=value: svc(c, "stg-backend").update({k: v}), key)

    def test_a_bind_mount_of_the_host(self):
        self.refused(lambda c: svc(c, "stg-backend").update(
            volumes=[{"type": "bind", "source": "/", "target": "/host"}]), "'bind' mount")

    def test_the_docker_socket(self):
        self.refused(lambda c: svc(c, "stg-backend").update(
            volumes=[{"type": "bind", "source": "/var/run/docker.sock", "target": "/var/run/docker.sock"}]),
            "'bind' mount")
        self.refused(lambda c: svc(c, "stg-backend").update(use_api_socket=True), "use_api_socket")

    def test_devices_and_gpus(self):
        self.refused(lambda c: svc(c, "stg-backend").update(devices=[{"source": "/dev/sda"}]), "devices")
        self.refused(lambda c: svc(c, "stg-backend").update(gpus="all"), "gpus")
        self.refused(lambda c: svc(c, "stg-backend").update(deploy={"resources": {"reservations": {
            "devices": [{"capabilities": ["gpu"]}]}}}), "devices")

    def test_security_profiles_switched_off(self):
        for opt in ("seccomp=unconfined", "apparmor=unconfined", "label=disable", "systempaths=unconfined"):
            with self.subTest(opt=opt):
                self.refused(lambda c, o=opt: svc(c, "stg-backend").update(
                    security_opt=["no-new-privileges:true", o]), opt)

    def test_branch_code_without_no_new_privileges(self):
        self.refused(lambda c: svc(c, "stg-frontend").pop("security_opt"), "no-new-privileges")

    def test_sysctls_extra_hosts_dns_runtime(self):
        for key, value in (("sysctls", {"net.ipv4.ip_forward": "1"}), ("extra_hosts", ["h:host-gateway"]),
                           ("dns", ["10.0.0.1"]), ("runtime", "runsc"), ("group_add", ["999"])):
            with self.subTest(key=key):
                self.refused(lambda c, k=key, v=value: svc(c, "stg-backend").update({k: v}), key)

    def test_lifecycle_hooks_and_host_providers(self):
        self.refused(lambda c: svc(c, "stg-backend").update(post_start=[{"command": "id", "privileged": True}]),
                     "post_start")
        self.refused(lambda c: svc(c, "stg-backend").update(provider={"type": "x"}), "provider")

    def test_published_ports(self):
        self.refused(lambda c: svc(c, "stg-backend").update(ports=[{"target": 8080, "published": "8080"}]),
                     "ports")

    def test_a_remote_log_driver(self):
        self.refused(lambda c: svc(c, "stg-backend").update(logging={"driver": "syslog"}), "log driver")


class RefusesProductionData(unittest.TestCase):
    refused = RefusesHostAccess.refused

    def test_production_network_as_external(self):
        self.refused(lambda c: c["networks"]["edge"].update(name="attendanceqr_default"), "attendanceqr_default")

    def test_production_network_by_name(self):
        self.refused(lambda c: c["networks"].update(prod={"name": "attendanceqr_default"}), "attendanceqr_default")

    def test_a_network_driver_option(self):
        self.refused(lambda c: c["networks"]["default"].update(driver_opts={"x": "y"}), "driver_opts")

    def test_production_volume_by_name(self):
        self.refused(lambda c: c["volumes"]["stgdata"].update(name="attendanceqr_pgdata"), "attendanceqr_pgdata")

    def test_an_external_volume(self):
        self.refused(lambda c: c["volumes"]["stgdata"].update(external=True), "external")

    def test_a_volume_that_is_a_bind_in_disguise(self):
        self.refused(lambda c: c["volumes"]["stgdata"].update(
            driver_opts={"type": "none", "o": "bind", "device": "/"}), "driver_opts")

    def test_a_volume_mount_that_is_not_declared(self):
        self.refused(lambda c: svc(c, "stg-backend").update(
            volumes=[{"type": "volume", "source": "attendanceqr_pgdata", "target": "/data"}]), "not one of")

    def test_volumes_from(self):
        self.refused(lambda c: svc(c, "stg-backend").update(volumes_from=["attendanceqr-db-1"]), "volumes_from")

    def test_an_alias_on_the_shared_network(self):
        self.refused(lambda c: svc(c, "stg-backend").update(
            networks={"default": None, "edge": {"aliases": ["backend"]}}), "shared network")

    def test_a_service_named_like_production_on_the_shared_network(self):
        def change(c):
            c["services"]["backend"] = c["services"].pop("stg-backend")
            del c["services"]["backend"]["container_name"]
        self.refused(change, "stg-*")

    def test_a_container_named_like_production(self):
        self.refused(lambda c: svc(c, "stg-backend").update(container_name="attendanceqr-backend-1"), "qrlog-stg-*")

    def test_the_shared_network_is_known_by_its_name_not_by_external(self):
        # Without `external`, qrlog-staging_edge would pass for staging's own network, and aliases on it with it.
        def change(c):
            c["networks"]["edge"].pop("external")
            svc(c, "stg-backend")["networks"] = {"default": None, "edge": {"aliases": ["backend"]}}
        text = self.refused(change, "must be declared external")
        self.assertIn("shared network", text)
        self.refused(lambda c: c["networks"].update(mine={"name": "qrlog-staging_edge"}), "must be declared external")

    def test_a_hostname_that_answers_for_production(self):
        for key in ("hostname", "domainname"):
            with self.subTest(key=key):
                self.refused(lambda c, k=key: svc(c, "stg-backend").update({k: "backend"}), key)

    def test_a_static_address_on_the_shared_network(self):
        self.refused(lambda c: svc(c, "stg-backend").update(
            networks={"default": None, "edge": {"ipv4_address": "172.30.0.2"}}), "ipv4_address")

    def test_env_file_secrets_configs_include(self):
        self.refused(lambda c: svc(c, "stg-backend").update(env_file=["/opt/attendanceqr/.env"]), "env_file")
        self.refused(lambda c: svc(c, "stg-backend").update(secrets=["x"]), "secrets")
        self.refused(lambda c: c.update(secrets={"x": {"file": "/opt/attendanceqr/.env"}}), "secrets")
        self.refused(lambda c: c.update(configs={"x": {"file": "/etc/shadow"}}), "configs")
        self.refused(lambda c: c.update(include=["/opt/attendanceqr/docker-compose.prod.yml"]), "include")

    def test_external_links(self):
        self.refused(lambda c: svc(c, "stg-backend").update(external_links=["attendanceqr-db-1:db"]),
                     "external_links")

    def test_the_project_name(self):
        self.refused(lambda c: c.update(name="attendanceqr"), "qrlog-staging")


class RefusesBuildEscapes(unittest.TestCase):
    refused = RefusesHostAccess.refused

    def test_a_built_service_that_names_another_image(self):
        # The branch's build would be tagged caddy:2-alpine (or production's own image) on this daemon.
        for image in ("caddy:2-alpine", "attendanceqr-backend", "postgres:16-alpine", "mcr.microsoft.com/dotnet/sdk:10.0"):
            with self.subTest(image=image):
                self.refused(lambda c, i=image: svc(c, "stg-backend").update(image=i), "may not name the image")

    def test_an_image_staging_may_not_run(self):
        for image in ("caddy:2-alpine", "postgres:17-alpine", "evil/postgres:16-alpine", ""):
            with self.subTest(image=image):
                self.refused(lambda c, i=image: svc(c, "stg-db").update(image=i), "is not one staging may run")

    def test_build_options_that_reach_the_host(self):
        for key, value in (("network", "host"), ("privileged", True), ("entitlements", ["network.host"]),
                           ("additional_contexts", {"x": "/opt/attendanceqr"}), ("ssh", ["default"]),
                           ("secrets", ["x"]), ("cache_from", ["type=local,src=/"]),
                           ("cache_to", ["type=local,dest=/"]), ("extra_hosts", ["h:host-gateway"]),
                           ("dockerfile_inline", "FROM scratch")):
            with self.subTest(key=key):
                self.refused(lambda c, k=key, v=value: svc(c, "stg-backend")["build"].update({k: v}), key)

    def test_a_context_outside_the_clone(self):
        for ctx in ("/opt/attendanceqr", "/", "/opt/qrlog-staging-other", "frontend", "https://example.invalid/x.git"):
            with self.subTest(ctx=ctx):
                self.refused(lambda c, x=ctx: svc(c, "stg-backend")["build"].update(context=x), "outside")

    def test_a_dockerfile_outside_the_context(self):
        for df in ("../../etc/Dockerfile", "/etc/Dockerfile", "a/../../b"):
            with self.subTest(df=df):
                self.refused(lambda c, d=df: svc(c, "stg-backend")["build"].update(dockerfile=d), "Dockerfile")


class RefusesWithoutCeilings(unittest.TestCase):
    refused = RefusesHostAccess.refused

    def test_no_memory_or_cpu_ceiling(self):
        self.refused(lambda c: svc(c, "stg-backend").pop("mem_limit"), "ceiling")
        self.refused(lambda c: svc(c, "stg-db").pop("cpus"), "ceiling")

    def test_an_unknown_key_is_refused_not_ignored(self):
        self.refused(lambda c: svc(c, "stg-backend").update(some_future_option=True), "some_future_option")
        self.refused(lambda c: c.update(models={"m": {}}), "models")


class CommandLine(unittest.TestCase):
    def run_main(self, text):
        out = io.StringIO()
        old = sys.stdin
        sys.stdin = io.StringIO(text)
        try:
            with redirect_stdout(out):
                rc = guard.main(["--project-dir", CLONE])
        finally:
            sys.stdin = old
        return rc, out.getvalue()

    def test_ok(self):
        self.assertEqual(self.run_main(json.dumps(BASE)), (0, "ok\n"))

    def test_problems_exit_1_and_never_print_a_secret(self):
        cfg = with_change(lambda c: svc(c, "stg-backend").update(privileged=True, ports=[{"target": 1}]))
        rc, out = self.run_main(json.dumps(cfg))
        self.assertEqual(rc, 1)
        self.assertIn("privileged", out)
        self.assertNotIn(SECRET, out)

    def test_unreadable_input(self):
        self.assertEqual(self.run_main("not json")[0], 2)
        self.assertEqual(self.run_main("[]")[0], 1)


if __name__ == "__main__":
    unittest.main(verbosity=1)
