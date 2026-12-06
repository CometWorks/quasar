"""Resolve CI, preview and public package identities for the Quasar release workflow."""

import os
import re
import subprocess
import xml.etree.ElementTree as ET


def release_plan(base, event, run, pr=None, public_tags=()):
    if not re.fullmatch(r"(?:0|[1-9]\d*)(?:\.(?:0|[1-9]\d*)){2}", base):
        raise ValueError(f"Expected a three-part Version in Directory.Build.props, got {base!r}")

    if event == "push":
        # Old public releases have a fourth component. Compare it numerically so
        # switching the workflow at 1.8.0 cannot replace an installed 1.8.0.x.
        versions = [tuple(map(int, tag[1:].split("."))) for tag in public_tags
                    if re.fullmatch(r"v\d+\.\d+\.\d+(?:\.\d+)?", tag)]
        publish = tuple(map(int, base.split("."))) > max(versions, default=())
        version = base if publish else f"{base}-ci.{run}"
        return version, f"v{base}" if publish else "", False
    if event == "pull_request" and pr:
        version = f"{base}-pr.{pr}.{run}"
        return version, f"pr-{pr}/v{version}", True
    if event == "workflow_dispatch":
        version = f"{base}-manual.{run}"
        return version, f"v{version}", True
    raise ValueError(f"Unexpected release event {event!r} (PR {pr!r})")


def main():
    event = os.environ["GITHUB_EVENT_NAME"]
    base = ET.parse("Directory.Build.props").findtext("./PropertyGroup/Version", "").strip()
    tags = []
    if event == "push":
        # A failed lookup must fail the job, not turn an ordinary merge into a first release.
        tags = subprocess.check_output([
            "gh", "api", "--paginate", f"repos/{os.environ['GITHUB_REPOSITORY']}/releases?per_page=100",
            "--jq", ".[] | select(.draft == false and .prerelease == false) | .tag_name",
        ], text=True).splitlines()
    version, tag, draft = release_plan(base, event, os.environ["GITHUB_RUN_NUMBER"], os.getenv("PR_NUMBER"), tags)
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
        print(f"version={version}", f"tag={tag}", f"draft={str(draft).lower()}", sep="\n", file=output)
    print(f"Package {version}, " + (f"release tag {tag}" if tag else "CI only"))


if __name__ == "__main__":
    main()
