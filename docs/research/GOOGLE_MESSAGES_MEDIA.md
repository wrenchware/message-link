# Google Messages media

What libgm and Google do with photos, sending and receiving. The summary is in `docs/PROVIDERS.md`.

## Library behavior

From the pinned `mautrix-gmessages` (`pkg/libgm/media.go`, `pkg/connector/handlematrix.go` `ConvertMatrixMessage`,
`pkg/connector/handlegmessages.go` `convertGoogleMedia`): `DownloadMedia` authenticates and decrypts by media id and key;
`UploadMedia` encrypts and returns a `MediaContent`, which `SendMessage` embeds with optional text in one `MessageInfo`
array. libgm buffers whole HTTP bodies, so the helper can check sizes before and after a download but cannot cap one
mid-stream. Older history follows the response cursor; the oldest-message fallback converts microseconds to
milliseconds, as upstream does.

## Captions are sent separately

A photo and caption in one `SendMessageRequest` (media then text, as upstream `ConvertMatrixMessage` sends them) left
the phone with the text pending and no photo, in both of two tries. Google Messages therefore reports no caption
support: the photo goes alone and the words follow as their own tracked message.

## Photo sets and arriving photos

Read frame by frame from a screen recording, against `app.log`.

Sending four photos: Google takes them one `ui.sendMedia` at a time, about 2 s each (upload, then send). Each receipt is
a transaction id; the photo's copy arrives 250-450 ms later under its own message id, carrying that id as `TmpId`. Its
media has no width or height (libgm `UploadMedia` fills no `Dimensions`) and is a preview (`FullSize` false) until
Google finishes, when its media id, and so the helper's hashed attachment id, changes. About a second after landing,
each copy also gains a thumbnail, which is another new hashed id while it is still a preview. Copies are recognized by
`ChatMessage.PendingId` (the receipt's `google-direct:pending:<txn>`), never by time.

Google draws each photo as its own message on the phone and the web, so photos are never stacked for Google, and words
written with them are sent after them (the other person sees messages in the order they are sent).

Receiving one photo: the message first arrives while the phone is still downloading it (`downloading`, no
dimensions), then about a second later with its real dimensions and a thumbnail of a few dozen pixels, then in full
under new ids about 2.5 s after it arrived. One tile takes all three stages (`media resized in place`, `media preview
softened`, `media upgraded in place`). Messenger's photos show at once by comparison, because its attachments come with
dimensions and a CDN preview the helper fetches directly.

The helper names media by a hash that includes the full-size media id, so a preview comes back under a new id when the
phone finishes downloading it. `AttachmentIdentity.SameMediaOrUpgrade` keeps the tile and swaps the picture in place
rather than rebuilding it, which blinked.
