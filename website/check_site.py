#!/usr/bin/env python3
"""Check the public website checkout before committing or pushing to it. Run from anywhere:

    python3 website/check_site.py [--site PATH]

The site repo is public and GitHub Pages serves every tracked file in it (`.nojekyll`). This fails (exit 1) unless:
  - the checkout is the right one (CNAME) and its repo-local user.email is the GitHub no-reply address,
  - it is on main, has no other local branches, and contains origin/main (fetched now); a clone from before the
    2026-12-01 history rewrite fails here and must be reset (see website/README.md, "Other Macs"),
  - every tracked or addable file is a served file type (no README, scripts, sources, notes, env files),
  - no file mentions cbgroup.global, thebartels, a *.theB.lan host or the global (personal) git address.
The same file is used in the Plopfile, Pod2Swim and QuickProtect app repos; only the constants below differ.
"""
import os
import re
import subprocess
import sys

SITE_NAME, SITE_DOMAIN, SITE_ENV = "quickprotect-support", "quickprotect.app", "QUICKPROTECT_SITE"
NOREPLY = "951159+cb2206@users.noreply.github.com"
SERVED = re.compile(r"(^|/)(CNAME|\.nojekyll|\.gitignore)$|\.(html|css|js|png|jpe?g|webp|gif|svg|ico|mp4|webm|xml|txt|webmanifest|woff2?)$", re.I)
NOT_SERVED_DIRS = re.compile(r"(^|/)(_[^/]*|scripts|node_modules|\.[^/]+)/")
FORBIDDEN = [r"cbgroup\.global", r"thebartels", r"\.theB\.lan"]

APP_REPO = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


def git(repo, *args):
    return subprocess.run(["git", "-C", repo, *args], capture_output=True, text=True)


def site_dir(argv=None):
    argv = sys.argv if argv is None else argv
    given = argv[argv.index("--site") + 1] if "--site" in argv else os.environ.get(SITE_ENV)
    if given:
        site = os.path.abspath(os.path.expanduser(given))
    else:
        common = git(APP_REPO, "rev-parse", "--path-format=absolute", "--git-common-dir").stdout.strip()
        if not common:
            sys.exit(f"{APP_REPO} is not a git checkout: pass --site PATH to the {SITE_NAME} checkout")
        site = os.path.join(os.path.dirname(os.path.dirname(common)), SITE_NAME)
    cname = os.path.join(site, "CNAME")
    if not os.path.isfile(cname) or open(cname).read().strip() != SITE_DOMAIN:
        sys.exit(f"{site} is not the {SITE_NAME} checkout (no CNAME {SITE_DOMAIN}): clone it there or pass --site PATH")
    return site


def problems(site):
    out = []
    email = git(site, "config", "--local", "user.email").stdout.strip()
    if email != NOREPLY:
        out.append(f"repo-local user.email is {email or 'not set'}: git -C {site} config user.email {NOREPLY}")
    branch = git(site, "rev-parse", "--abbrev-ref", "HEAD").stdout.strip()
    if branch != "main":
        out.append(f"checked out {branch or 'nothing'}, not main")
    others = [b for b in git(site, "for-each-ref", "--format=%(refname:short)", "refs/heads").stdout.split() if b != "main"]
    if others:
        out.append(f"local branches besides main ({', '.join(others)}): they may hold the old history; delete them")
    if git(site, "fetch", "-q", "origin").returncode != 0:
        out.append("git fetch failed: can't confirm the checkout is current")
    elif git(site, "merge-base", "--is-ancestor", "origin/main", "HEAD").returncode != 0:
        out.append("HEAD does not contain origin/main: behind, or a clone from before the 2026-12-01 history rewrite "
                   "(see website/README.md, \"Other Macs\"); never merge or push old history")
    files = git(site, "ls-files", "--cached", "--others", "--exclude-standard").stdout.splitlines()
    bad = [f for f in files if not SERVED.search(f) or NOT_SERVED_DIRS.search(f)]
    if bad:
        out.append("not a served file (tooling and notes belong in the app repo's website/): " + ", ".join(bad[:10]))
    personal = git(APP_REPO, "config", "--global", "user.email").stdout.strip()
    patterns = FORBIDDEN + ([re.escape(personal)] if personal and personal != NOREPLY else [])
    hits = git(site, "grep", "-nIiE", "--untracked", "|".join(patterns)).stdout.splitlines()
    if hits:
        out.append("personal or company details in served files:\n    " + "\n    ".join(hits[:10]))
    return out


def check(site=None):
    site = site or site_dir()
    found = problems(site)
    if found:
        sys.exit(f"{site}: not safe to commit/push:\n  - " + "\n  - ".join(found))
    return site


if __name__ == "__main__":
    print(f"{check()}: OK")
