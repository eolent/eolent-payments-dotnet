#!/usr/bin/env python3
"""Checks the packages in a folder before they are published (plan item P0): every .nupkg has the metadata nuget.org and the ID prefix reservation expect, and a symbol package.

Usage: check-packages.py <folder> [expected-version]
The template package (Eolent.Templates) is compared with the template folders of THIS checkout (templates/), or with the folder named by the environment variable EOLENT_TEMPLATES_DIR: a package that
was built from another checkout needs that variable, or the comparison is against the wrong files.
Exit code 1 when a package is missing something; the problems are printed one per line.
"""
import glob
import hashlib
import os
import re
import struct
import sys
import xml.etree.ElementTree as ET
import zipfile

folder = sys.argv[1] if len(sys.argv) > 1 else "artifacts"
expected_version = sys.argv[2] if len(sys.argv) > 2 else None
problems = []
# The sha256 of the approved icon (see the comment in Directory.Build.props); empty when the file is absent.
_pin = os.path.join(os.path.dirname(os.path.abspath(__file__)), "package-icon.sha256")
icon_sha256 = open(_pin).read().split()[0] if os.path.exists(_pin) else ""
packages = sorted(glob.glob(os.path.join(folder, "*.nupkg")))
if not packages:
    problems.append(f"no .nupkg in {folder}")

for path in packages:
    name = os.path.basename(path)
    with zipfile.ZipFile(path) as z:
        nuspec_name = next((n for n in z.namelist() if n.endswith(".nuspec")), None)
        if nuspec_name is None:
            problems.append(f"{name}: no nuspec")
            continue
        root = ET.fromstring(z.read(nuspec_name))
        ns = {"n": root.tag.split("}")[0].strip("{")}
        meta = root.find("n:metadata", ns)

        def text(tag):
            e = meta.find(f"n:{tag}", ns)
            return e.text.strip() if e is not None and e.text else ""

        for tag in ("id", "version", "authors", "description", "tags", "projectUrl", "readme", "icon"):
            if not text(tag):
                problems.append(f"{name}: {tag} is empty")
        license_element = meta.find("n:license", ns)
        if license_element is None or license_element.get("type") != "expression" or license_element.text != "Apache-2.0":
            problems.append(f"{name}: the licence is not the expression Apache-2.0")
        repository = meta.find("n:repository", ns)
        if repository is None or not repository.get("url") or not re.fullmatch(r"[0-9a-f]{40}", repository.get("commit") or ""):
            problems.append(f"{name}: the repository url and commit are missing or malformed (PublishRepositoryUrl and Source Link set them from git, so pack from a clone)")
        if not text("id").startswith("Eolent."):
            problems.append(f"{name}: the id does not start with Eolent. (the reserved prefix)")
        if expected_version and text("version") != expected_version:
            problems.append(f"{name}: version {text('version')} is not {expected_version}")
        for tag in ("readme", "icon"):
            target = text(tag)
            if target and target not in z.namelist():
                problems.append(f"{name}: {tag} {target} is not in the package")
        icon = text("icon")
        if icon and icon in z.namelist():
            data = z.read(icon)
            if len(data) < 100 or not data.startswith(b"\x89PNG\r\n\x1a\n"):
                problems.append(f"{name}: the icon {icon} is not a valid PNG")
            else:
                # The brand sheet's package icon is 128 x 128 (IHDR: width and height are the 4-byte integers at offset 16).
                width, height = struct.unpack(">II", data[16:24])
                if (width, height) != (128, 128):
                    problems.append(f"{name}: the icon {icon} is {width}x{height}, not 128x128")
                # The icon is stored in every published version, so its bytes are pinned: changing the mark means changing build/package-icon.sha256 in the same pull request.
                if icon_sha256 and hashlib.sha256(data).hexdigest() != icon_sha256:
                    problems.append(f"{name}: the icon {icon} is not the pinned one (build/package-icon.sha256)")
        # The template pack holds exactly the files of the template folders, each at the path it has there (the first alpha packed Dockerfile and Caddyfile, which have no extension, as folders:
        # content/<template>/content/Dockerfile/content/Dockerfile, so dotnet new wrote directories and no image could be built from a generated application).
        if text("id") == "Eolent.Templates":
            repo = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
            templates_dir = os.environ.get("EOLENT_TEMPLATES_DIR") or os.path.join(repo, "templates")
            skip = ("bin", "obj", "node_modules")
            for tpl in sorted(d for d in os.listdir(templates_dir) if os.path.isdir(os.path.join(templates_dir, d)) and d.startswith("eolent-")):
                base = os.path.join(templates_dir, tpl)
                disk = set()
                for dirpath, dirnames, filenames in os.walk(base):
                    dirnames[:] = [d for d in dirnames if d not in skip]
                    for f in filenames:
                        disk.add(f"content/{tpl}/" + os.path.relpath(os.path.join(dirpath, f), base).replace(os.sep, "/"))
                packed = {n for n in z.namelist() if n.startswith(f"content/{tpl}/")}
                for missing in sorted(disk - packed):
                    problems.append(f"{name}: {missing} is in the template folder but not in the package at that path")
                for extra in sorted(packed - disk):
                    problems.append(f"{name}: {extra} is in the package but is not a file of the template folder at that path")
        # The CLI ships the API reference of the kernel packages (search_docs and read_doc answer from it; docs/plans/agent-api-reference.md).
        if text("id") == "Eolent.Cli":
            for api in ("Eolent.Kernel", "Eolent.Kernel.AspNetCore", "Eolent.Kernel.Data", "Eolent.Kernel.Data.PostgreSql", "Eolent.Kernel.Data.SqlServer", "Eolent.Kernel.Validation", "Eolent.Kernel.Testing", "Eolent.Architecture"):
                if not any(n.endswith(f"/docs/api/{api}.xml") for n in z.namelist()):
                    problems.append(f"{name}: the API reference docs/api/{api}.xml is not in the tool")
    symbols = path[: -len(".nupkg")] + ".snupkg"
    # A package that has no assembly (the template pack) has no symbols.
    if not os.path.exists(symbols) and not name.startswith("Eolent.Templates."):
        problems.append(f"{name}: no symbol package {os.path.basename(symbols)}")

problems = [p for p in problems if p]
for p in problems:
    print(p)
print(f"{len(packages)} packages checked, {len(problems)} problems")
sys.exit(1 if problems else 0)
