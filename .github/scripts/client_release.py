"""Check a client release tag and write its release notes.

Usage:
    client_release.py check <tag>
        Prints three lines if <tag> is client-v<ReleaseMetadata.ReleaseTag>-asken.<n>:
        the version (e.g. 1.0.6.0-beta.1-asken.1), the build suffix for /p:SrsBuildSuffix (asken.1),
        and "true" or "false": whether it is a beta (upstream's tag has a '-').
    client_release.py notes <tag> <zip> <updater> <out>
        Writes the release notes: the entries under "Unreleased" in CHANGELOG.md that are not
        the web server's, how to install and go back, and the SHA-256 of both files.
"""

import hashlib
import re
import sys
from pathlib import Path


REPO_ROOT = Path(__file__).resolve().parents[2]
RELEASE_METADATA = REPO_ROOT / "IL2-SR-Common" / "Network" / "ReleaseMetadata.cs"
CHANGELOG = REPO_ROOT / "CHANGELOG.md"
TAG_PATTERN = re.compile(r"^client-v(?P<base>\d+(?:\.\d+){3}(?:-[0-9A-Za-z.]+)?)-(?P<suffix>asken\.[1-9]\d*)$")
WEB_SERVER_PREFIX = "Web server: "
FORK = "Asken/IL2-SimpleRadioStandalone"
UPSTREAM = "riaanjutte/IL2-SimpleRadioStandalone"


def metadata_release_tag(source):
    """ReleaseTag from ReleaseMetadata.cs, or Version when ReleaseTag is empty."""
    tag = re.search(r'\bReleaseTag\s*=\s*"([^"]*)"', source)
    version = re.search(r'\bVersion\s*=\s*"([^"]+)"', source)
    if not version:
        raise ValueError("Could not read Version from ReleaseMetadata.cs")
    return tag.group(1) if tag and tag.group(1).strip() else version.group(1)


def release_parts(tag, release_tag):
    """Return (version, build suffix, is beta) for a tag, or raise ValueError if the tag doesn't fit."""
    match = TAG_PATTERN.match(tag)
    if not match:
        raise ValueError(f"Tag {tag!r} is not client-v<release tag>-asken.<n>, e.g. client-v{release_tag}-asken.1")
    if match.group("base") != release_tag:
        raise ValueError(
            f"Tag {tag!r} is for {match.group('base')}, but ReleaseMetadata.cs says {release_tag}"
        )
    return tag.removeprefix("client-v"), match.group("suffix"), "-" in release_tag


def client_entries(changelog):
    """Return {section: [entry, ...]} for the entries under "## Unreleased" that are not the web server's."""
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
            if not text.startswith(WEB_SERVER_PREFIX) and section:
                entry = [text]
                sections.setdefault(section, []).append(entry)
        elif line.startswith("  ") and line.strip() and entry is not None:
            entry.append(line.strip())
        elif not line.strip():
            entry = None
    return {name: [" ".join(parts) for parts in entries] for name, entries in sections.items()}


def release_notes(version, zip_name, zip_sha256, updater_name, updater_sha256, entries):
    lines = [
        f"A build of the IL2-SRS client from the Asken fork, version {version}: the client, the server, "
        "the AutoUpdater and the installer, built from this repository.",
        "",
        f"It updates from this fork ({FORK}), not from upstream. "
        "Settings › **Update source** shows and changes where updates come from.",
        "",
    ]
    if entries:
        lines += ["Changes not yet in an upstream release:", ""]
        for section, items in entries.items():
            lines += [f"### {section}", ""]
            lines += [f"- {item}" for item in items]
            lines.append("")
    else:
        lines += ["CHANGELOG.md lists no client changes under Unreleased.", ""]
    lines += [
        "### Install",
        "",
        f"Download `{zip_name}`, extract it to a folder, and run `Installer.exe` from there. "
        "It installs over the stock client and keeps your settings.",
        "",
        "### Go back to the stock client",
        "",
        f"Run the installer of an [upstream release](https://github.com/{UPSTREAM}/releases). "
        f"Or set Settings › **Update source** to `{UPSTREAM}` and let it update.",
        "",
        f"SHA-256 of `{zip_name}`: `{zip_sha256}`",
        "",
        f"SHA-256 of `{updater_name}`: `{updater_sha256}`",
    ]
    return "\n".join(lines) + "\n"


def sha256(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main(argv):
    if len(argv) >= 2 and argv[0] == "check":
        release_tag = metadata_release_tag(RELEASE_METADATA.read_text(encoding="utf-8"))
        version, suffix, beta = release_parts(argv[1], release_tag)
        print(version)
        print(suffix)
        print("true" if beta else "false")
        return
    if len(argv) == 5 and argv[0] == "notes":
        tag, zip_path, updater_path, out = argv[1], Path(argv[2]), Path(argv[3]), Path(argv[4])
        release_tag = metadata_release_tag(RELEASE_METADATA.read_text(encoding="utf-8"))
        version, _, _ = release_parts(tag, release_tag)
        entries = client_entries(CHANGELOG.read_text(encoding="utf-8"))
        notes = release_notes(version, zip_path.name, sha256(zip_path), updater_path.name, sha256(updater_path), entries)
        out.write_text(notes, encoding="utf-8")
        return
    raise SystemExit(__doc__)


if __name__ == "__main__":
    try:
        main(sys.argv[1:])
    except ValueError as exc:
        print(f"::error::{exc}", file=sys.stderr)
        sys.exit(1)
