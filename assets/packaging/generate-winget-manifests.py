#!/usr/bin/env python3

from __future__ import annotations

import argparse
import datetime
import json
import re
from pathlib import Path

PACKAGE_ID = "roxyrekt.Migurdex"
REPO = "roxyrekt/Migurdex"
MANIFEST_VERSION = "1.28.0"


def parse_sha256sums(path: Path, asset_name: str) -> str:
    pattern = re.compile(r"^([A-Fa-f0-9]{64})\s+\*?(.+)$")
    for line in path.read_text(encoding="utf-8").splitlines():
        m = pattern.match(line.strip())
        if m and Path(m.group(2).strip()).name == asset_name:
            return m.group(1)
    raise SystemExit(f"Hata: '{asset_name}' için SHA-256 '{path}' içinde bulunamadı.")


def write_winget_manifests(
    out_dir: Path,
    version: str,
    sha256_hex: str,
    release_date: str,
) -> None:
    out_dir.mkdir(parents=True, exist_ok=True)
    tag = f"v{version}"
    installer_url = f"https://github.com/{REPO}/releases/download/{tag}/migurdex-win-x64.zip"
    sha_upper = sha256_hex.upper()

    version_yaml = f"""# yaml-language-server: $schema=https://aka.ms/winget-manifest.version.{MANIFEST_VERSION}.schema.json

PackageIdentifier: {PACKAGE_ID}
PackageVersion: {version}
DefaultLocale: en-US
ManifestType: version
ManifestVersion: {MANIFEST_VERSION}
"""

    installer_yaml = f"""# yaml-language-server: $schema=https://aka.ms/winget-manifest.installer.{MANIFEST_VERSION}.schema.json

PackageIdentifier: {PACKAGE_ID}
PackageVersion: {version}
Platform:
- Windows.Desktop
MinimumOSVersion: 10.0.17763.0
InstallerType: zip
NestedInstallerType: portable
NestedInstallerFiles:
- RelativeFilePath: migurdex.exe
  PortableCommandAlias: migurdex
ArchiveBinariesDependOnPath: true
ReleaseDate: {release_date}
Installers:
- Architecture: x64
  InstallerUrl: {installer_url}
  InstallerSha256: {sha_upper}
ManifestType: installer
ManifestVersion: {MANIFEST_VERSION}
"""

    en_locale_yaml = f"""# yaml-language-server: $schema=https://aka.ms/winget-manifest.defaultLocale.{MANIFEST_VERSION}.schema.json

PackageIdentifier: {PACKAGE_ID}
PackageVersion: {version}
PackageLocale: en-US
Publisher: roxyrekt
PublisherUrl: https://github.com/roxyrekt
PublisherSupportUrl: https://github.com/{REPO}/issues
Author: roxyrekt
PackageName: Migurdex
PackageUrl: https://github.com/{REPO}
License: GPL-3.0-only
LicenseUrl: https://github.com/{REPO}/blob/main/LICENSE
ShortDescription: Terminal-based Turkish anime search, streaming, and download tool
Description: >-
  Migurdex searches Turkish anime providers and streams or downloads episodes
  directly from your terminal using MPV, yt-dlp, and ffmpeg, with AniList and
  MyAnimeList tracking support.
Moniker: migurdex
Tags:
- anime
- cli
- mpv
- streaming
- terminal
- tui
- turkish
ReleaseNotesUrl: https://github.com/{REPO}/releases/tag/{tag}
ManifestType: defaultLocale
ManifestVersion: {MANIFEST_VERSION}
"""

    tr_locale_yaml = f"""# yaml-language-server: $schema=https://aka.ms/winget-manifest.locale.{MANIFEST_VERSION}.schema.json

PackageIdentifier: {PACKAGE_ID}
PackageVersion: {version}
PackageLocale: tr-TR
Publisher: roxyrekt
PublisherUrl: https://github.com/roxyrekt
PublisherSupportUrl: https://github.com/{REPO}/issues
Author: roxyrekt
PackageName: Migurdex
PackageUrl: https://github.com/{REPO}
License: GPL-3.0-only
LicenseUrl: https://github.com/{REPO}/blob/main/LICENSE
ShortDescription: Türkçe anime sağlayıcılarında arama yapıp terminalden izleme ve indirme aracı
Description: >-
  Türkçe anime sağlayıcılarında arama yapıp bölümleri terminalden MPV ile
  izlemeye veya yt-dlp/ffmpeg ile indirmeye yarayan, AniList ve MAL destekli
  TUI/CLI aracı.
ReleaseNotesUrl: https://github.com/{REPO}/releases/tag/{tag}
ManifestType: locale
ManifestVersion: {MANIFEST_VERSION}
"""

    (out_dir / f"{PACKAGE_ID}.yaml").write_text(version_yaml, encoding="utf-8")
    (out_dir / f"{PACKAGE_ID}.installer.yaml").write_text(installer_yaml, encoding="utf-8")
    (out_dir / f"{PACKAGE_ID}.locale.en-US.yaml").write_text(en_locale_yaml, encoding="utf-8")
    (out_dir / f"{PACKAGE_ID}.locale.tr-TR.yaml").write_text(tr_locale_yaml, encoding="utf-8")


def update_scoop_manifest(scoop_path: Path, version: str, sha256_hex: str) -> None:
    data = json.loads(scoop_path.read_text(encoding="utf-8"))
    data["version"] = version
    data["architecture"]["64bit"]["url"] = (
        f"https://github.com/{REPO}/releases/download/v{version}/migurdex-win-x64.zip"
    )
    data["architecture"]["64bit"]["hash"] = sha256_hex.lower()
    scoop_path.write_text(json.dumps(data, indent=4, ensure_ascii=False) + "\n", encoding="utf-8")


def update_nix_bin_sources(nix_path: Path, version: str, checksums_path: Path) -> None:
    x64_sha = parse_sha256sums(checksums_path, "migurdex-linux-x64.tar.gz").lower()
    arm64_sha = parse_sha256sums(checksums_path, "migurdex-linux-arm64.tar.gz").lower()
    base = f"https://github.com/{REPO}/releases/download/v{version}"
    data = {
        "version": version,
        "systems": {
            "x86_64-linux": {
                "url": f"{base}/migurdex-linux-x64.tar.gz",
                "sha256": x64_sha,
            },
            "aarch64-linux": {
                "url": f"{base}/migurdex-linux-arm64.tar.gz",
                "sha256": arm64_sha,
            },
        },
    }
    nix_path.write_text(json.dumps(data, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--version", required=True, help="Release version without leading 'v' (e.g. 1.19.8)")
    parser.add_argument("--sha256", help="SHA-256 hex digest of migurdex-win-x64.zip")
    parser.add_argument("--checksums", type=Path, help="Path to sha256sums.txt containing migurdex-win-x64.zip")
    parser.add_argument("--release-date", default=datetime.date.today().isoformat(), help="Release date (YYYY-MM-DD)")
    parser.add_argument("--winget-out", type=Path, required=True, help="Output directory for WinGet manifests")
    parser.add_argument("--scoop-manifest", type=Path, help="Optional path to bucket/migurdex.json to update")
    parser.add_argument("--nix-bin-sources", type=Path, help="Optional path to nix/bin-sources.json to update")
    args = parser.parse_args()

    version = args.version.lstrip("vV")
    if args.sha256:
        sha256_hex = args.sha256.strip()
    elif args.checksums:
        sha256_hex = parse_sha256sums(args.checksums, "migurdex-win-x64.zip")
    else:
        raise SystemExit("Hata: --sha256 veya --checksums verilmelidir.")

    if not re.fullmatch(r"[A-Fa-f0-9]{64}", sha256_hex):
        raise SystemExit(f"Hata: Geçersiz SHA-256: {sha256_hex}")

    write_winget_manifests(args.winget_out, version, sha256_hex, args.release_date)
    print(f"WinGet manifestleri üretildi: {args.winget_out}")

    if args.scoop_manifest:
        update_scoop_manifest(args.scoop_manifest, version, sha256_hex)
        print(f"Scoop manifesti güncellendi: {args.scoop_manifest}")

    if args.nix_bin_sources:
        if not args.checksums:
            raise SystemExit("Hata: --nix-bin-sources için --checksums verilmelidir.")
        update_nix_bin_sources(args.nix_bin_sources, version, args.checksums)
        print(f"Nix binary kaynakları güncellendi: {args.nix_bin_sources}")


if __name__ == "__main__":
    main()
