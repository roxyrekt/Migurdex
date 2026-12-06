#!/usr/bin/env python3

from __future__ import annotations

import base64
import hashlib
import json
import pathlib
import re
import subprocess
import sys
import tempfile

ROOT = pathlib.Path(__file__).resolve().parent.parent
OUT_FILE = ROOT / "nix" / "nuget-deps.json"

SDK_PACKAGE_PREFIXES = (
    "microsoft.netcore.app.",
    "microsoft.aspnetcore.app.",
    "microsoft.windowsdesktop.app.",
)

RIDS = ("linux-x64", "linux-arm64")


def collect_projects() -> list[pathlib.Path]:
    projects = [
        ROOT / "Migurdex.Cli" / "Migurdex.Cli.csproj",
        ROOT / "Migurdex.Api" / "Migurdex.Api.csproj",
    ]
    plugins_dir = ROOT / "Plugins"
    for p in sorted(plugins_dir.glob("Migurdex.Plugins.*/*.csproj")):
        projects.append(p)
    return projects


def main() -> None:
    projects = collect_projects()
    with tempfile.TemporaryDirectory(prefix="migurdex-nuget-") as tmp:
        pkgs_dir = pathlib.Path(tmp)
        for rid in RIDS:
            for proj in projects:
                subprocess.run(
                    [
                        "dotnet",
                        "restore",
                        str(proj),
                        "-r",
                        rid,
                        "--packages",
                        str(pkgs_dir),
                        "--nologo",
                        "-v",
                        "q",
                    ],
                    check=True,
                )

        entries: list[dict[str, str]] = []
        seen: set[tuple[str, str]] = set()

        for pkg_dir in sorted(pkgs_dir.iterdir()):
            if not pkg_dir.is_dir():
                continue
            if pkg_dir.name.lower().startswith(SDK_PACKAGE_PREFIXES):
                continue
            for ver_dir in sorted(pkg_dir.iterdir()):
                if not ver_dir.is_dir():
                    continue
                nupkg = ver_dir / f"{pkg_dir.name}.{ver_dir.name}.nupkg"
                if not nupkg.exists():
                    continue
                nuspecs = list(ver_dir.glob("*.nuspec"))
                pname = pkg_dir.name
                version = ver_dir.name
                if nuspecs:
                    txt = nuspecs[0].read_text(encoding="utf-8", errors="ignore")
                    m_id = re.search(r"<id>([^<]+)</id>", txt)
                    if m_id:
                        pname = m_id.group(1)
                    m_ver = re.search(r"<version>([^<]+)</version>", txt)
                    if m_ver:
                        version = m_ver.group(1)

                key = (pname.lower(), version.lower())
                if key in seen:
                    continue
                seen.add(key)

                digest = hashlib.sha256(nupkg.read_bytes()).digest()
                sri_hash = "sha256-" + base64.b64encode(digest).decode("ascii")
                entries.append(
                    {
                        "pname": pname,
                        "version": version,
                        "hash": sri_hash,
                    }
                )

        entries.sort(key=lambda e: (e["pname"].lower(), e["version"]))
        OUT_FILE.parent.mkdir(parents=True, exist_ok=True)
        OUT_FILE.write_text(json.dumps(entries, indent=2) + "\n", encoding="utf-8")
        print(f"Wrote {len(entries)} NuGet dependencies to {OUT_FILE.relative_to(ROOT)}")


if __name__ == "__main__":
    main()
