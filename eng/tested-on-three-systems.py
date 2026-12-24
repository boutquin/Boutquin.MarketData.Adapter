#!/usr/bin/env python3
"""Stops a publication unless PR Verify passed on Linux, macOS and Windows for the commit. Standard library only.

  tested-on-three-systems.py COMMIT

It reads the check runs of the commit in this repository, so nothing is tested again. For each system the newest run must be
green. A run that is missing, red, skipped or not finished stops the publication, and so does every error.
"""
import json
import os
import re
import sys
import urllib.request

SYSTEMS = ("ubuntu-latest", "macos-latest", "windows-latest")
# "PR Verify (macos-latest)" for a run of its own, "Tests / PR Verify (macos-latest)" when another workflow called it.
NAME = re.compile(r"(?:.+ / )?PR Verify \(([a-z]+-latest)\)")


def check_runs(commit):
    """Every check run of GitHub Actions on a commit."""
    found, page = [], 1
    while True:
        url = (f"https://api.github.com/repos/{os.environ['GITHUB_REPOSITORY']}/commits/{commit}/check-runs"
               f"?filter=all&per_page=100&page={page}")
        request = urllib.request.Request(url, headers={
            "Accept": "application/vnd.github+json", "Authorization": "Bearer " + os.environ["GITHUB_TOKEN"], "User-Agent": "tested-on-three-systems"})
        with urllib.request.urlopen(request, timeout=30) as answer:
            batch = json.load(answer)["check_runs"]
        found += batch
        if len(batch) < 100:
            return [run for run in found if run["app"]["slug"] == "github-actions"]
        page += 1


def problems(commit, found):
    """Why the commit may not be published. Empty when all three systems are green."""
    errors = []
    for system in SYSTEMS:
        runs = [run for run in found if run["head_sha"] == commit and (match := NAME.fullmatch(run["name"])) and match[1] == system]
        if not runs:
            errors.append(f"PR Verify never ran on {system}")
            continue
        newest = max(runs, key=lambda run: run["id"])
        if newest["status"] != "completed" or newest["conclusion"] != "success":
            errors.append(f"the newest PR Verify on {system} is not green: {newest['html_url']}")
    return errors


def main(commit):
    if not re.fullmatch("[0-9a-f]{40}", commit):
        return ["give the full 40-character commit hash"]
    return problems(commit, check_runs(commit))


if __name__ == "__main__":
    errors = main(sys.argv[1])
    for error in errors:
        print(f"::error::{error}")
    if errors:
        sys.exit(1)
    print("PR Verify is green on Linux, macOS and Windows for this commit")
