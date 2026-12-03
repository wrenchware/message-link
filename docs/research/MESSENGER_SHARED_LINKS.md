# Messenger shared reels, posts and link previews

Protocol evidence from the pinned `go.mau.fi/mautrix-meta v0.2608.1` and whatsmeow `fb386f152837` sources. The summary
is in `docs/PROVIDERS.md`.

## Lightspeed shares

An item belongs to a message through `ThreadKey` and `MessageId`. An `LSInsertAttachmentItem` has its own conversation
and message identity and already contains the picture and destination fields. Rendering it does not require an XMA
container or a match between item and container FBIDs.

| Relationship or content | Pinned source evidence |
| --- | --- |
| Item belongs to a message | `LSInsertAttachmentItem`: `ThreadKey` at argument index 2, `MessageId` at 4 in [attachments.go](https://github.com/mautrix/meta/blob/v0.2608.1/pkg/messagix/table/attachments.go#L402) |
| Item identity within a message | The same schema supplies `AttachmentFbid` at 0 and `AttachmentIndex` at 1; retain both so multiple items cannot overwrite each other |
| Item picture | `PreviewUrl` at 18, fallback at 19, MIME at 21, width/height at 22/23, `ImageUrl` at 24, `PreviewUrlLarge` at 52 |
| Item destination | `DefaultActionUrl` at 30; explicit CTA IDs at 25, 35, 40 and 45 |
| XMA belongs to a message | `WrapMessages` looks up `messageMap[xma.MessageId]` in [wrappedmessage.go](https://github.com/mautrix/meta/blob/v0.2608.1/pkg/messagix/table/wrappedmessage.go#L122) |
| CTA belongs to XMA | Upstream creates `ctaMap[cta.AttachmentFbid]` and looks up `ctaMap[xma.AttachmentFbid]` in the same function, lines 119 to 126 |
| Browser destination from CTA | Upstream's link preview converter uses `att.CTA.ActionUrl` in [from-meta.go](https://github.com/mautrix/meta/blob/v0.2608.1/pkg/msgconv/from-meta.go#L481) |

The pinned upstream does not consume `LSInsertAttachmentItem` in its wrapper or converter, so it does not establish a
join from item to container FBID. Synthesized media IDs are application identities, never protocol foreign keys. Rows
can arrive container first or item first, or with no container at all.

Live diagnostics (0.1.21) showed `fbid=true` with matching one-way attachment tags on observed containers, items and
CTAs, while picture and destination presence stayed false in those rows. An absent container FBID was therefore not the
cause of the blank shares seen then; the one left blank had come through the encrypted connection.

## Encrypted shares

`FBMessage.Message` carries either a `ConsumerApplication` or an independent `Armadillo` application; the pinned
[FBMessage getters](https://github.com/tulir/whatsmeow/blob/fb386f152837/types/events/events.go#L344) return nil for one
when the other is present, so a handler reading only the Consumer application sees nothing for Armadillo shares.

| Question | Source evidence |
| --- | --- |
| Where do encrypted reel/post shares belong? | The pinned [Armadillo application schema](https://github.com/tulir/whatsmeow/blob/fb386f152837/proto/waArmadilloApplication/WAArmadilloApplication.proto#L265) defines `Content.extendedContentMessage` as `WAArmadilloXMA.ExtendedContentMessage`. The pinned [XMA schema](https://github.com/tulir/whatsmeow/blob/fb386f152837/proto/waArmadilloXMA/WAArmadilloXMA.proto#L40) includes `FB_FEED_SHARE=1000`, `FB_FEED_VIDEO_SHARE=1004`, `FB_SHORT=1009`, and `MSG_EXTERNAL_LINK_SHARE=2000`. |
| What identifies the browser destination? | XMA has repeated `ctas`, whose fields include `actionURL` and `nativeURL`; upstream [waExtendedContentMessageToMatrix](https://github.com/mautrix/meta/blob/v0.2608.1/pkg/msgconv/from-whatsapp.go#L527) reads `MessageText` and `CTA.NativeURL`, including HTTPS destinations. No Lightspeed attachment join is involved. |
| What exactly is inside `previews`? | Meta's own [subprotocols.json](https://github.com/facebook/messaging_schemas/blob/main/subprotocols.json#L29) maps `ExtendedContentMessage.previews` to `ImageTransport`. It maps `favicon` and `header_image` to the same type. Meta's [README](https://github.com/facebook/messaging_schemas/blob/main/README.md#L11) explains that these entries specify the concrete types contained in SubProtocol fields. |
| Which version is supported? | Pinned [waConsumerApplication/extra.go](https://github.com/tulir/whatsmeow/blob/fb386f152837/proto/waConsumerApplication/extra.go#L12) declares `ImageTransportVersion=1`; [armadilloutil.Unmarshal](https://github.com/tulir/whatsmeow/blob/fb386f152837/proto/armadilloutil/decode.go#L15) rejects other versions before decoding. Meta's type map does not itself specify transport versions; accepting image version 1 follows the pinned implementation. |
| How does an image provide bytes? | Pinned [WAMediaTransport.proto](https://github.com/tulir/whatsmeow/blob/fb386f152837/proto/waMediaTransport/WAMediaTransport.proto#L7) defines the downloadable integral (`directPath`, hashes, media key) and the separate `Ancillary.Thumbnail.JPEGThumbnail` inline bytes. Image width/height are in `ImageTransport.Ancillary`; embedded-thumbnail dimensions are in the thumbnail. |
| Is an inline thumbnail fetched through DownloadFB? | No. Pinned [DownloadFB](https://github.com/tulir/whatsmeow/blob/fb386f152837/download.go#L225) consumes the integral download metadata. An already supplied JPEG thumbnail can be returned directly; requiring a direct path discards that source of picture bytes. |

Upstream's [Armadillo dispatch](https://github.com/mautrix/meta/blob/v0.2608.1/pkg/msgconv/from-whatsapp.go#L661) reads
the link but does not render preview images; it is evidence of where to read the link, not of thumbnail display.

**Consumer link-preview discrepancy.** Meta's [type
map](https://github.com/facebook/messaging_schemas/blob/main/subprotocols.json#L74) identifies
`ConsumerApplication.ExtendedTextMessage.thumbnail` as `WAMediaTransport`, while pinned whatsmeow's
[DecodeThumbnail](https://github.com/tulir/whatsmeow/blob/fb386f152837/proto/waConsumerApplication/extra.go#L39) decodes
it as `ImageTransport` version 1. These are different nesting levels, and a successful protobuf unmarshal cannot tell
them apart, because fields can be accepted at the wrong level. A candidate must provide meaningful image metadata and an
actual byte source; other protobuf types are not attempted.

`ExtendedContentMessageWithSear` is a different Armadillo content variant, with opaque `payload` bytes and an explicit
`nativeURL`. Its payload is not documented as ImageTransport or XMA and must not be guessed.

In one observed case, a share sent with Facebook's Share button on the desktop website, into a one-to-one encrypted
chat, arrived as an Armadillo `ExtendedContentMessage` with zero previews and one linked CTA. It carried the link and no
thumbnail. An older unencrypted group reel arrived over Lightspeed with a thumbnail. These differ in several variables,
so neither direction nor sharing method is isolated. The pinned XMA schema also defines `XmaDataclassType` (sender copy,
server, signed client), receiver-fetch target types and optional `headerImage`, `associatedMessage` and `xmaDataclass`;
zero entries in `previews` does not prove every optional image field empty, and a header or avatar image is not
necessarily the shared content's cover. Old blank projections cannot be repaired from the archive, which did not keep
their payload.

## Page previews

To show a working preview for a shared link, the helpers fetch the page itself. The parser follows [Open Graph basic
metadata](https://ogp.me/#metadata), [structured image properties](https://ogp.me/#structured) and [array
ordering](https://ogp.me/#array): the first usable Open Graph image wins, then Twitter image metadata. No favicon,
header avatar or guessed reel URL is substituted. The fetcher carries no Messenger credentials, cookies, referrer or
proxy, and dials a checked public IP so DNS rebinding cannot reach a private address. Sites without an anonymously
reachable preview image stay links.

Google Messages carries no link preview either; the Google and Messenger helpers build the card with the same fetcher
(`linkpreview_fetch.go`, one copy in each).

- A link preview whose picture cannot be fetched draws as title, description and site, not as `media_unavailable`, which
  marks a photo Google has dropped. The failure is remembered for the session, so the card is built without a picture
  area. A card built with one collapsed after each failed load and moved the conversation about 158 px every time its
  row was rebuilt.
- The fetcher decodes WebP with `golang.org/x/image` v0.45.0, chosen because it needs no upgrade of either helper's
  `x/sys` or `x/text`, and hands the app JPEG, or PNG when the picture has transparency, under a 16-megapixel cap. The
  request prefers JPEG and accepts WebP last. Animated WebP and AVIF still leave the card without a picture.
- A service's own note is read as text: Google's "Link previews are off" note arrives as HTML.
