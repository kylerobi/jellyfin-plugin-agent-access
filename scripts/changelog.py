#!/usr/bin/env python3
"""Write the "what changed" text that Jellyfin shows for a version in its plugin catalog.

Used by the build workflow:
  changelog.py --since v1.0.1 --path Jellyfin.Plugin.Example

It lists the commits after --since (up to --until, default HEAD) that change the plugin itself (the --path folders),
one "- " line each, oldest first. Commits that only touch docs, workflows or manifests are left out.

A commit can say what users should read instead of its subject with one or more trailer lines in its message:
  Changelog: Invite links now open on phones
"Changelog: none" leaves the commit out.
"""
import argparse
import re
import subprocess


def git(*args: str) -> str:
    return subprocess.run(["git", *args], check=True, capture_output=True, text=True).stdout


def main() -> None:
    p = argparse.ArgumentParser()
    p.add_argument("--since", default="", help="exclusive start (tag or commit); blank = whole history")
    p.add_argument("--until", default="HEAD")
    p.add_argument("--path", action="append", default=[], help="plugin source folder; repeat for several")
    p.add_argument("--fallback", default="Maintenance release.")
    p.add_argument("--max", type=int, default=15, help="most lines to list")
    a = p.parse_args()

    rng = f"{a.since}..{a.until}" if a.since else a.until
    log = git("log", "--reverse", "--no-merges", "--format=%H%x00%B%x1e", rng, "--", *(a.path or ["."]))
    lines: list[str] = []
    for record in log.split("\x1e"):
        if "\x00" not in record:
            continue
        _, message = record.split("\x00", 1)
        message = message.strip()
        if not message:
            continue
        notes = [m.strip() for m in re.findall(r"(?im)^changelog:[ \t]*(.+)$", message)]
        if not notes:
            subject = message.splitlines()[0]
            notes = [re.sub(r"\s*\(#\d+\)$", "", subject).strip()]
        for note in notes:
            if note.lower() in ("none", "-", "skip"):
                continue
            if note and note not in lines:
                lines.append(note)

    if len(lines) > a.max:
        more = len(lines) - a.max + 1
        lines = lines[: a.max - 1] + [f"...and {more} smaller changes."]
    print("\n".join(f"- {line}" for line in lines) if lines else a.fallback)


if __name__ == "__main__":
    main()
