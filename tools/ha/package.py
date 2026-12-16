"""Puts the Home Assistant app together: dist/ha-app/jobscraper/ = homeassistant/jobscraper/ plus a copy of src/JobScraper
(without build output, your data, or your resume and context). Copy that folder into Home Assistant's local apps folder:
its config.yaml has no `image`, so Home Assistant builds it on the device instead of pulling the published image.
(The publish workflow builds the images from this folder too.)

    python tools/ha/package.py [--zip]
"""
import os
import shutil
import sys

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
APP = os.path.join(ROOT, "homeassistant", "jobscraper")
SRC = os.path.join(ROOT, "src", "JobScraper")
OUT = os.path.join(ROOT, "dist", "ha-app", "jobscraper")

SKIP_DIRS = {"bin", "obj", "output", ".vs"}


def skip(dir_path, names):
    rel = os.path.relpath(dir_path, SRC).replace("\\", "/")
    ignored = {n for n in names if n in SKIP_DIRS or n.endswith(".user")}
    if rel == ".":
        ignored |= {n for n in names if n.lower().startswith("output")}
    # Your resume, context and their history stay home: only the example outline is shipped.
    if rel.lower() == "ai":
        ignored |= {n for n in names if not n.endswith(".example.md")}
    return ignored


if os.path.exists(OUT):
    shutil.rmtree(OUT)
shutil.copytree(APP, OUT)
shutil.copytree(SRC, os.path.join(OUT, "src", "JobScraper"), ignore=skip)
# A local app is built from this folder: drop the published image (and its comment) from config.yaml.
config = os.path.join(OUT, "config.yaml")
lines = open(config, encoding="utf-8").read().splitlines()
keep = [l for l in lines if not l.startswith(("image:", "# Installed from the repository", "# .github/workflows/ha-publish.yml"))]
open(config, "w", encoding="utf-8", newline="\n").write("\n".join(keep) + "\n")

with open(os.path.join(OUT, ".dockerignore"), "w", newline="\n") as f:
    f.write("**/bin\n**/obj\n**/output\n")

# A last check that nothing personal came along.
for dirpath, _, files in os.walk(OUT):
    for name in files:
        low = name.lower()
        if low.startswith(("resume.", "context.")) and not low.endswith(".example.md") or low.endswith((".db", ".jsonl")) or low == "settings.json":
            sys.exit(f"refusing to package {os.path.join(dirpath, name)}")

if "--zip" in sys.argv:
    print(shutil.make_archive(os.path.join(ROOT, "dist", "jobscraper-ha-app"), "zip", os.path.dirname(OUT), "jobscraper"))
print(OUT)
