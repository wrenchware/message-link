# Security policy

## Report a security problem

Report it privately through GitHub: on this repository's **Security** tab, choose **Report a vulnerability**. If you
can't use GitHub, email **wrenchwareapps@gmail.com**. Include what you found and how to reproduce it, and please don't
open a public issue or post it anywhere until a fix is out. You'll get a reply, and credit in the fix's notes if you'd
like it.

Reports about every part are welcome: the Windows app, the Windows and Linux servers, the Android app, `mlink`, the
helpers and the Hermes integration.

## How Message Link is secured

- [Security](https://wrenchware.github.io/message-link/security/): what each part protects, in plain terms.
- [Security details](https://wrenchware.github.io/message-link/security/details/): the threat model, the cryptography,
  the isolation and the supply chain, with the numbers.

## Checking a Linux package

Every Linux package on the releases has an SSH signature beside it (`.sig`). The nightly update and
`install-proxmox.sh` check it themselves. To check one by hand:

```sh
printf 'message-link-release ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAICfG0/0uNDU1x5BHlik1LrWyFLf7QfSvHtsigUM9dXdu\n' > allowed_signers
ssh-keygen -Y verify -f allowed_signers -I message-link-release -n message-link-package \
    -s messages-server-linux-x64.tar.gz.sig < messages-server-linux-x64.tar.gz
```
