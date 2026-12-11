# Message Link privacy policy

_Updated 2026-12-11. Published at https://wrenchware.github.io/message-link/privacy/. Applies to Message Link for Windows and Android, and Message Link Server._

Message Link shows your Google Messages, Messenger, Google Voice and Instagram conversations, and your Hermes Agent
assistants, in one app. It is made by Wrenchware. This policy covers what the app stores, where it sends information,
and what Wrenchware receives.

## What Wrenchware receives

None of your data. Wrenchware runs no servers that receive your messages, contacts, sign-ins or usage, and the app has
no ads, analytics or tracking. The app connects from your device, or from a Message Link Server you run, directly to
Google and Meta, as their own apps and websites do.

## What the app stores, and where

The app keeps the following on your device, or on a Message Link Server you run yourself:

- your sign-ins to the services you connect, protected by your operating system so only your user account can read them;
- copies of your conversations, contacts and photos, so they load quickly and work offline;
- settings and diagnostic logs. The logs hold counts, timings and outcomes, and leave out message text, names and phone
  numbers.

On Android, if you turn on Save contacts from your PC, the app looks up and adds contacts in the Google account you
choose. It tells your server what it found.

None of this is sent to Wrenchware. Uninstalling the app removes it.

## Who the app sends information to

- **The messaging services you connect** (Google Messages, Messenger, Google Voice, Instagram). Your messages, sign-ins
  and contacts go to them, because that is how sending and receiving works. Their own privacy policies apply to what
  they do with it.
- **Hermes Agent**, if you add an assistant. Your server sends it only what you write in that assistant's conversation,
  at the address you gave it.
- **Websites in links you receive**, only to show a preview of the link. Links from people who aren't in your contacts
  are previewed only when you ask.
- **GIPHY**, only if you add your own GIPHY key and search for a GIF. Your search words go to GIPHY.
- **Your own Message Link Server**, if you set one up. Your phone and PC talk to it directly or over your own Tailscale
  network. Phone notifications from it go through Google's Firebase service, in a Firebase project you create. Each
  notification is encrypted so only your phone can read it. Firebase gives the app an installation ID and a token, and
  your server uses the token to reach your phone.
- **Tailscale**, if your devices reach your server through it. Message Link signs in to your own Tailscale account and
  sends Tailscale's servers each device's name, its network addresses and its public keys, so your devices can find each
  other. Your messages travel encrypted between your own devices, and Tailscale can't read them.
- **Microsoft Store or Google Play**, for installing and updating the app, under their own policies.

## Deleting your data

Everything the app keeps is on your devices and your own server, so Wrenchware has no copy to delete. Uninstalling the
app removes what it keeps on that device. To disconnect a phone or PC, remove it on your server's page. Uninstalling the
server and deleting its data folder removes the rest.

## Children

Message Link is not meant for children under 13 and does not knowingly collect anything from them.

## Changes

If this policy changes, the new version will be posted here with a new date.

## Contact

Questions: [wrenchwareapps@gmail.com](mailto:wrenchwareapps@gmail.com).
