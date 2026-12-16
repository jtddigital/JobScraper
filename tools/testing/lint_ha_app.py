"""Checks the Home Assistant app against the documented app configuration (contributors.home-assistant.io/apps/reference/
configuration and .../files): config.yaml keys, types and values, the options schema, translations, files, repository.yaml.

    python tools/testing/lint_ha_app.py [APP_DIR] [REPO_ROOT]      (needs PyYAML)
"""
import os
import re
import sys

import yaml

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
APP = sys.argv[1] if len(sys.argv) > 1 else os.path.join(ROOT, "homeassistant", "jobscraper")
REPO = sys.argv[2] if len(sys.argv) > 2 else ROOT
errors, warnings = [], []

KNOWN = {
    "name", "version", "slug", "description", "arch", "url", "machine", "homeassistant", "startup", "boot", "stage", "init",
    "timeout", "environment", "legacy", "stdin", "tmpfs", "breaking_versions", "image", "ports", "ports_description",
    "host_network", "webui", "watchdog", "ingress", "ingress_port", "ingress_entry", "ingress_stream", "panel_icon",
    "panel_title", "panel_admin", "homeassistant_api", "hassio_api", "hassio_role", "auth_api", "docker_api", "map",
    "options", "schema", "privileged", "devices", "udev", "usb", "uart", "gpio", "audio", "video", "kernel_modules",
    "apparmor", "full_access", "host_pid", "host_ipc", "host_dbus", "host_uts", "services", "discovery", "backup",
    "backup_pre", "backup_post", "backup_exclude", "realtime", "journald", "advanced", "codenotary", "ulimits",
}
ARCH = {"aarch64", "amd64"}
ARCH_DEPRECATED = {"armhf", "armv7", "i386"}
MAP_TYPES = {"homeassistant_config", "app_config", "all_app_configs", "local_apps", "ssl", "share", "media", "backup", "data"}
MAP_DEPRECATED = {"addons", "all_addon_configs", "addon_config", "config"}
SCHEMA_TYPE = re.compile(r"^(str(\(\d*,\d*\))?|password(\(\d*,\d*\))?|bool|int(\(-?\d*,-?\d*\))?|float(\(-?[\d.]*,-?[\d.]*\))?|email|url|port"
                         r"|match\(.+\)|list\([^|()]+(\|[^|()]+)*\)|device(\(.+\))?)\??$")


def need(cond, message):
    if not cond:
        errors.append(message)


config_path = next((os.path.join(APP, n) for n in ("config.yaml", "config.yml") if os.path.exists(os.path.join(APP, n))), None)
need(config_path, "no config.yaml")
c = yaml.safe_load(open(config_path, encoding="utf-8")) if config_path else {}
raw = open(config_path, encoding="utf-8").read() if config_path else ""

for key in ("name", "version", "slug", "description", "arch"):
    need(key in c, f"required key {key} is missing")
need(isinstance(c.get("version"), str), "version must be a string (quote it)")
need(re.fullmatch(r"[A-Za-z0-9_.-]+", str(c.get("slug", ""))), "slug may only have letters, digits, - _ .")
arch = c.get("arch") or []
need(isinstance(arch, list) and arch, "arch must be a non-empty list")
for a in arch:
    need(a in ARCH | ARCH_DEPRECATED, f"unknown arch {a}")
    if a in ARCH_DEPRECATED:
        warnings.append(f"arch {a} is deprecated")
for key in c:
    if key not in KNOWN:
        warnings.append(f"unknown key {key} (the Supervisor ignores it)")
need(c.get("startup", "application") in {"initialize", "system", "services", "application", "once"}, "bad startup")
need(c.get("boot", "auto") in {"auto", "manual", "manual_only"}, "bad boot")
for key in ("ingress", "homeassistant_api", "hassio_api", "init", "panel_admin", "host_network", "auth_api"):
    if key in c:
        need(isinstance(c[key], bool), f"{key} must be true or false")
if c.get("ingress"):
    port = c.get("ingress_port", 8099)
    need(isinstance(port, int) and (port == 0 or 1 <= port <= 65535), "ingress_port must be 0 or a port")
    need(str(c.get("panel_icon", "mdi:puzzle")).startswith("mdi:"), "panel_icon should be an mdi: icon")
for host_port in (c.get("ports") or {}).values():
    if c.get("ingress_port") == 0 and isinstance(host_port, int):
        need(not 62000 <= host_port <= 65500, "with ingress_port 0, no port may be in 62000-65500")
for entry in c.get("map") or []:
    t = entry.get("type") if isinstance(entry, dict) else entry
    need(t in MAP_TYPES | MAP_DEPRECATED, f"unknown map type {t}")
    if t in MAP_DEPRECATED:
        warnings.append(f"map type {t} is deprecated")
    if isinstance(entry, dict) and "read_only" in entry:
        need(isinstance(entry["read_only"], bool), f"read_only of {t} must be true or false")

options, schema = c.get("options", {}) or {}, c.get("schema", {})
need(isinstance(options, dict), "options must be a mapping")
if schema is not False:
    need(isinstance(schema, dict), "schema must be a mapping or false")
    for key, typ in (schema or {}).items():
        need(isinstance(typ, str) and SCHEMA_TYPE.match(typ), f"schema {key}: unknown type {typ!r}")
        if isinstance(typ, str) and not typ.endswith("?"):
            need(key in options, f"schema {key} is required (no ?) but has no default in options")
    for key in options:
        need(key in (schema or {}), f"option {key} has no schema entry")
    for key, value in options.items():
        typ = (schema or {}).get(key, "")
        if isinstance(typ, str) and typ.startswith("list("):
            need(str(value) in typ[5:-1].rstrip(")?").split("|"), f"option {key}: default {value!r} isn't in {typ}")

translations = os.path.join(APP, "translations", "en.yaml")
if os.path.exists(translations):
    t = yaml.safe_load(open(translations, encoding="utf-8")) or {}
    for key in (t.get("configuration") or {}):
        need(key in (schema or {}), f"translations/en.yaml names unknown option {key}")

for name in ("icon.png", "logo.png"):
    path = os.path.join(APP, name)
    need(os.path.exists(path) and open(path, "rb").read(8) == b"\x89PNG\r\n\x1a\n", f"{name} missing or not a PNG")
for name in ("DOCS.md", "README.md", "CHANGELOG.md"):
    if not os.path.exists(os.path.join(APP, name)):
        warnings.append(f"no {name}")
if "image" not in c:
    dockerfile = os.path.join(APP, "Dockerfile")
    need(os.path.exists(dockerfile), "no image and no Dockerfile")
    if os.path.exists(dockerfile):
        d = open(dockerfile, encoding="utf-8").read()
        for label in ("io.hass.version", "io.hass.type", "io.hass.arch"):
            need(label in d, f"Dockerfile has no {label} label")
        need("${BUILD_FROM}" not in d or "ARG BUILD_FROM=" in d, "FROM ${BUILD_FROM} needs a default (not passed since Supervisor 2026.04)")

repo = next((os.path.join(REPO, n) for n in ("repository.yaml", "repository.yml") if os.path.exists(os.path.join(REPO, n))), None)
need(repo, "no repository.yaml at the repository root")
if repo:
    r = yaml.safe_load(open(repo, encoding="utf-8")) or {}
    need(r.get("name"), "repository.yaml needs a name")

for w in warnings:
    print("warning:", w)
for e in errors:
    print("ERROR:", e)
print(f"{os.path.relpath(config_path or APP, REPO)}: {len(errors)} error(s), {len(warnings)} warning(s)")
sys.exit(1 if errors else 0)
