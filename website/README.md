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

## DNS (Porkbun)

    python3 website/scripts/porkbun_dns.py            # dry run: apex ALIAS + www CNAME -> cb2206.github.io
    python3 website/scripts/porkbun_dns.py --apply

The Porkbun API key (account-wide) is in `~/.config/porkbun/env` (mode 600, outside every repo; `PORKBUN_ENV`
overrides the path). This repo is **public**: never copy the key into it.
