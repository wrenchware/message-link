# Google sign-in renewal on Linux

Google refuses a sign-in this app makes about two hours after it was made, and only the browser that made it renews it
(`docs/PROVIDERS.md`, `GOOGLE_MESSAGES_SESSION_AND_AVATARS.md`). On Windows that browser is WebView2. This note records
what the Linux server does instead, and why.

## Tried and failed: a profile seeded from the client's sign-in

The server first seeded a Chromium profile of its own from the cookies of the client's WebView2 sign-in and reloaded it
before the two hours (`ProfileKeepingGoogleAccount`, `ChromiumGoogleBrowser`). Google never renewed it: the page loaded
signed in, `__Secure-1PSIDTS` never changed (`rotated=no`) and the sign-in was refused at two hours, headless or headed
under Xvfb, with or without accounts.google.com's own cookies, while WebView2 renewed the same sign-in each time. The
sign-in is bound to the browser that made it. Signing in through the server's browser with DevTools on a loopback port
was refused as an insecure browser (Chrome 154 sets `navigator.webdriver` for `--remote-debugging-port` alone).

## What works: the server's own Chrome

Official Chrome on the server, signed in by hand through the remote window. Google issued it no `__Secure-1PSIDTS`
(`sidts=none`), and accepted its sign-in past two hours (`sign_in check age_min=120 outcome=accepted`) and at seven days
(`connect starting sign_in_age_min=10264`, then `connect ok`).

## Startup with the server's own Chrome

A server log measured about 45 s between `browser recovery=starting cause=age` and `connect ok`, with
`recovery=unused reason=same`. This was the copied Windows session's 100-minute presumption applied to the server's own
Chrome, whose sign-in Google still accepted after 3.5 days. For Chrome alone the server skips that presumption; the
actual-refusal recovery, age clock, early renewal and Chrome's periodic cookie hand-over are unchanged. No wire change
was needed, and older clients work.

With the contract harness's Chrome fakes, an unchanged jar with a scaled 120 ms poll budget cost 123 ms on the old
blocking browser path; the age gate costs 0 ms and starts no browser. Production's poll budget is 50 s. These measure
the gate, not real phone connection latency. A four-day session and an actual refusal are covered separately.

## The sandbox

The hardened container (every capability dropped, no-new-privileges) cannot give Chromium its sandbox, so there the
browser starts only if the container is run with `MESSAGES_CHROMIUM_NO_SANDBOX=1`; the image does not set it. What
remains without the sandbox: code in Google's own pages (or anything from the allowed Google hosts) that broke out of
the renderer would run as the server's account and could read the keys volume. The browser's host policy also allows
Facebook's, Messenger's and Instagram's sign-in pages, so "only Google-served content" does not hold; the Community
Applications template keeps the sandbox with `seccomp=unconfined` (`docs/release.md`). Alternatives: a seccomp profile
allowing user namespaces for this container, or the browser in a sidecar container reached over a Unix socket on a
shared volume. That seccomp profile is `chrome-seccomp.json`; `install-unraid.sh` keeps Chrome's sandbox on by default
(`--no-chrome-sandbox` runs it without), and Chrome's sandbox on the server was verified live. See
`docker/messages-server/README.md`, "Chrome's sandbox", for what it allows, the pre-flight and how to test it. A
separate user for Chrome was not built: it needs CAP_SETUID/SETGID in the server's account (which holds every secret),
a worse trade than the seccomp rule.

To repeat the browser checks: build the solution, then from `tests/MessageLink.ContractTests`,
`dotnet bin/Debug/net10.0/MessageLink.ContractTests.dll --chromium-smoke "<chrome.exe>" --bridge node ChromiumSmoke/pipe-bridge.js`
on Windows, or `--chromium-smoke /usr/bin/chromium [--no-sandbox]` on Linux.
