"""Check a web server release tag and write its release notes.

Usage:
    web_server_release.py check <tag>
        Prints the version (e.g. 1.0.6.0-asken.1) if <tag> is web-v<ReleaseMetadata.Version>-asken.<n>.
    web_server_release.py notes <tag> <zip> <out>
        Writes the release notes: the web server entries under "Unreleased" in CHANGELOG.md,
        how to install, and the zip's SHA-256.
"""

import hashlib
import re
import sys
from pathlib import Path


REPO_ROOT = Path(__file__).resolve().parents[2]
RELEASE_METADATA = REPO_ROOT / "IL2-SR-Common" / "Network" / "ReleaseMetadata.cs"
CHANGELOG = REPO_ROOT / "CHANGELOG.md"
TAG_PATTERN = re.compile(r"^web-v(?P<base>\d+(?:\.\d+){3})-asken\.(?P<build>[1-9]\d*)$")
WEB_SERVER_PREFIX = "Web server: "


def metadata_version(source):
    match = re.search(r'\bVersion\s*=\s*"([^"]+)"', source)
    if not match:
        raise ValueError("Could not read Version from ReleaseMetadata.cs")
    return match.group(1)


def release_version(tag, base_version):
    """Return the release version for a tag, or raise ValueError if the tag doesn't fit."""
    match = TAG_PATTERN.match(tag)
    if not match:
        raise ValueError(f"Tag {tag!r} is not web-v<version>-asken.<n>, e.g. web-v{base_version}-asken.1")
    if match.group("base") != base_version:
        raise ValueError(
            f"Tag {tag!r} is for {match.group('base')}, but ReleaseMetadata.cs says {base_version}"
        )
    return tag.removeprefix("web-v")


def web_server_entries(changelog):
    """Return {section: [entry, ...]} for the web server entries under "## Unreleased"."""
    sections = {}
    in_unreleased = False
    section = None
    entry = None
    for line in changelog.splitlines():
        if line.startswith("## "):
            if in_unreleased:
                break
            in_unreleased = line[3:].strip() == "Unreleased"
            continue
        if not in_unreleased:
            continue
        if line.startswith("### "):
            section = line[4:].strip()
            entry = None
        elif line.startswith("- "):
            entry = None
            text = line[2:].strip()
            if text.startswith(WEB_SERVER_PREFIX) and section:
                text = text[len(WEB_SERVER_PREFIX):]
                entry = [text[:1].upper() + text[1:]]
                sections.setdefault(section, []).append(entry)
        elif line.startswith("  ") and line.strip() and entry is not None:
            entry.append(line.strip())
        elif not line.strip():
            entry = None
    return {name: [" ".join(parts) for parts in entries] for name, entries in sections.items()}


def release_notes(version, zip_name, sha256, entries):
    lines = [
        f"A build of the IL2-SRS web server from the Asken fork, version {version}.",
        "",
    ]
    if entries:
        lines += ["Changes not yet in an upstream release:", ""]
        for section, items in entries.items():
            lines += [f"### {section}", ""]
            lines += [f"- {item}" for item in items]
            lines.append("")
    else:
        lines += ["CHANGELOG.md lists no web server changes under Unreleased.", ""]
    lines += [
        "### Install",
        "",
        f"Download `{zip_name}`, extract it, and from an elevated PowerShell prompt in that folder run:",
        "",
        "```powershell",
        "Get-ChildItem . -Recurse | Unblock-File",
        ".\\Install-WindowsService.ps1",
        "```",
        "",
        "To update, run the new release's script the same way. See "
        "[QUICKSTART.md](https://github.com/Asken/IL2-SimpleRadioStandalone/blob/master/IL2-SRS-Server-Web/QUICKSTART.md).",
        "",
        "For Docker, use [`asken/il2-srs-server`](https://hub.docker.com/r/asken/il2-srs-server).",
        "",
        f"SHA-256 of `{zip_name}`: `{sha256}`",
    ]
    return "\n".join(lines) + "\n"


def main(argv):
    if len(argv) >= 2 and argv[0] == "check":
        base = metadata_version(RELEASE_METADATA.read_text(encoding="utf-8"))
        print(release_version(argv[1], base))
        return
    if len(argv) == 4 and argv[0] == "notes":
        tag, zip_path, out = argv[1], Path(argv[2]), Path(argv[3])
        base = metadata_version(RELEASE_METADATA.read_text(encoding="utf-8"))
        version = release_version(tag, base)
        sha256 = hashlib.sha256(zip_path.read_bytes()).hexdigest()
        entries = web_server_entries(CHANGELOG.read_text(encoding="utf-8"))
        out.write_text(release_notes(version, zip_path.name, sha256, entries), encoding="utf-8")
        return
    raise SystemExit(__doc__)


if __name__ == "__main__":
    try:
        main(sys.argv[1:])
    except ValueError as exc:
        print(f"::error::{exc}", file=sys.stderr)
        sys.exit(1)
