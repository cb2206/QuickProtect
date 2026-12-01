# Website (quickprotect.app)

Landing, support and privacy site, served by GitHub Pages at <https://quickprotect.app> from the repo
`cb2206/quickprotect-support`, checked out next to this repo's main checkout (`~/dev/quickprotect-support`). That repo
holds only what the site serves (GitHub Pages serves every tracked file, `.nojekyll`): no README, scripts or notes
there. The pages are hand-written HTML; edit them in the site checkout and commit there (repo-local `user.email` is the
GitHub no-reply address).

| Path in the site repo | Purpose |
|---|---|
| `index.html` | Landing page (App Store "Marketing URL"): overview, screenshots, changelog, compatibility |
| `support/index.html` | Support page (App Store "Support URL"): contact + FAQ |
| `support/privacy.html` | Privacy policy (App Store "Privacy Policy URL") |
| `privacy.html` | Redirect to `support/privacy.html` |
| `assets/icon.png`, `assets/shots/` | App icon (1024², from `QuickProtect.icns`), App Store screenshots |
| `CNAME`, `.nojekyll`, `.gitignore` | Custom domain `quickprotect.app`; serve files as-is; keeps `.DS_Store` and any stray `.porkbun.env` out (keep these rules) |

App Store Connect URLs: Support `https://quickprotect.app/support/`, Privacy `https://quickprotect.app/support/privacy.html`,
Marketing `https://quickprotect.app/`.

## Before every commit or push to the site repo

    python3 website/check_site.py

It fails unless the checkout uses the no-reply author, is current with origin/main (and not an old-history clone),
has no branch but main, holds only served file types and mentions no personal or company details.

## DNS (Porkbun)

    python3 website/scripts/porkbun_dns.py            # dry run: apex ALIAS + www CNAME -> cb2206.github.io
    python3 website/scripts/porkbun_dns.py --apply

The Porkbun API key (account-wide) is in `~/.config/porkbun/env` (mode 600, outside every repo; `PORKBUN_ENV`
overrides the path). This repo is **public**: never copy the key into it.

### Other Macs (one-time, after 2026-12-01)

A Mac set up before the move may still hold the key in old site clones (`~/dev/*-support/scripts/.porkbun.env`), and
its site clones have the old, rewritten history. First move the key out of the repos (works in zsh and bash; a copy
that differs from the one already moved is kept and reported):

```bash
mkdir -p ~/.config/porkbun && chmod 700 ~/.config/porkbun
find ~/dev -maxdepth 3 -path '*-support/scripts/.porkbun.env' -type f | while read -r f; do [ -f ~/.config/porkbun/env ] || cp "$f" ~/.config/porkbun/env; if cmp -s "$f" ~/.config/porkbun/env; then rm "$f"; else echo "differs, kept: $f"; fi; done
[ -f ~/.config/porkbun/env ] && chmod 600 ~/.config/porkbun/env
```

Then replace the old site clone. Its old commits must never be pushed again (a plain `git push` of an old branch
would republish them) and nothing may be restored from them. If `git -C ~/dev/quickprotect-support status` shows uncommitted work, save
those files elsewhere first; then clone fresh:

```bash
mv ~/dev/quickprotect-support ~/dev/quickprotect-support.old-history && git clone https://github.com/cb2206/quickprotect-support.git ~/dev/quickprotect-support
git -C ~/dev/quickprotect-support config user.email 951159+cb2206@users.noreply.github.com
python3 website/check_site.py
```

Delete `~/dev/quickprotect-support.old-history` once nothing in it is needed.
