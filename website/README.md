# Message Link website

The website for Message Link. It explains what Message Link is and how to choose a setup, and has a guide for each
place Message Link Server runs (Windows, Unraid, Proxmox, Docker, Linux). It also holds the Tailscale and Firebase
guides the server's page links to, the page a server's "Add a phone" code opens, and the privacy policy.

The site is plain HTML with one stylesheet (`assets/site.css`) in the look of the server's own page, and the same
typeface, Inter (`assets/inter.woff2`, under the SIL Open Font License in `assets/inter-OFL.txt`). There is no build
step, no framework, nothing loaded from another site, no analytics and no cookies.

There are two scripts. `assets/viewer.js` opens the pictures on the Overview, Windows, Android and Notifications pages
full size in a viewer; without it, a gallery picture's link opens the file. The join page's inline script reads the
code from the address's `#` fragment on the visitor's own device and sends it nowhere.

The Unraid, Proxmox, Docker, Linux and Tailscale logos in `assets/logos` are Simple Icons' drawings (CC0,
simple-icons 16.38.0), colored with each brand's color, or white where that color is near black. The marks belong to
their owners and only name the platform a guide is for. The Microsoft Store and Google Play badges in `assets/badges`
are the official store badges, hosted locally so the site loads nothing from other domains.

## Published

`.github/workflows/website.yml` publishes this folder with GitHub Pages at https://wrenchware.github.io/message-link/ on
each push to `main` that changes it, after the checks below.

Every page is a folder with an `index.html`, so `/message-link/unraid` works: Pages redirects it to
`/message-link/unraid/` and keeps any `#` fragment. Links between pages are relative, except in `404.html`. Pages
serves that file at any missing address, so its links start from `/message-link/`.

The apps link here by these addresses, so keep them:

- `/message-link/setup`, and `/message-link/windows`, `unraid`, `proxmox`, `docker` and `linux`.
- `/message-link/join#v=1&n=…&a=…&f=…&c=…&u=…`, the code a server shows under "Add a phone". A code for a server on a
  custom Tailscale port uses `v=2` with `p=<port>`. A code for the default port stays at version 1, so older phones
  can still read it.
- `/message-link/tailscale`, `/message-link/firebase` and `/message-link/privacy`.

## Working on it

```sh
node tools/serve.mjs        # http://localhost:8000/message-link/, served the way Pages serves it
node tools/check-links.mjs  # every internal link and #anchor leads somewhere
node tools/check-join.mjs   # versioned join fragments stay local and require an explicit app open
node tools/check-security.mjs  # each Security section's Learn more leads to its part of Security details, in order
```

## Still to fill in

- The Microsoft Store link (https://apps.microsoft.com/detail/9MZ2X0ZWHD9H), once the listing is live. Until then,
  `index.html`, `downloads/index.html` and `windows/index.html` say "coming soon".
- The Android download, once the app leaves invite-only testing, in `index.html`, `downloads/index.html`,
  `android/index.html` and `join/index.html`.
- The server image, the Linux package and the Proxmox script's address, once they're public, in the notes at the top
  of `unraid/`, `proxmox/`, `docker/` and `linux/`.
