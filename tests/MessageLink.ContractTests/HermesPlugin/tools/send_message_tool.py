"""Stand-in for tools/send_message_tool.py as of Hermes v0.23.1 (_send_to_platform's generic plugin path): text is
split at the platform entry's max_message_length when it is above 0, and each piece goes to the live adapter when one
is running, else to the plugin's standalone sender, stopping at the first error. SENT records each call's length.

With media files (``hermes send`` with MEDIA: tags), the live adapter gets them through its native file sends
(_send_live_adapter_media, with send_message_senders' caption and method rules), and the standalone sender gets them
as ``media_files`` on the last piece."""

import os

SENT = []

_IMAGE_EXTS = {".jpg", ".jpeg", ".png", ".webp", ".gif"}
_VIDEO_EXTS = {".mp4", ".mov", ".avi", ".mkv", ".webm", ".3gp"}
_AUDIO_EXTS = {".ogg", ".opus", ".mp3", ".m2a", ".wav", ".m4a", ".flac"}
_CAPTIONABLE_EXTS = _IMAGE_EXTS | _VIDEO_EXTS | {".pdf", ".doc", ".docx", ".txt", ".md", ".csv", ".xlsx", ".zip"}
_DEFAULT_CAPTION_LIMIT = 4096


def _media_caption_split(text, media_files, *, max_caption_len):
    stripped = (text or "").strip()
    media = media_files or []
    if (not stripped or len(media) != 1 or len(stripped) > max_caption_len or media[0][1]
            or os.path.splitext(media[0][0])[1].lower() not in _CAPTIONABLE_EXTS):
        return None, text
    return stripped, ""


def _adapter_media_method(ext, voice, force_document=False):
    if force_document:
        return "send_document", "document"
    if ext in _IMAGE_EXTS:
        return "send_image_file", "image"
    if ext in _VIDEO_EXTS:
        return "send_video", "video"
    return ("send_voice", "audio") if voice else ("send_document", "document")


async def _send_live_adapter_media(adapter, chat_id, message, media_files, *, thread_id=None, metadata=None,
                                   force_document=False):
    caption, separate_text = _media_caption_split(message, media_files, max_caption_len=_DEFAULT_CAPTION_LIMIT)
    last_result = None
    if separate_text and separate_text.strip():
        last_result = await adapter.send(chat_id=chat_id, content=separate_text, metadata=metadata)
        if not last_result.success:
            return {"error": "Adapter send failed: %s" % last_result.error}
    from gateway.platforms.base import BasePlatformAdapter
    total = len(media_files)
    unconfirmed = []
    for index, (media_path, is_voice) in enumerate(media_files):
        if not os.path.exists(media_path):
            return {"error": "Adapter media send failed: media file %d/%d was not found" % (index + 1, total)}
        ext = os.path.splitext(media_path)[1].lower()
        method_name, media_kind = _adapter_media_method(ext, is_voice or ext in _AUDIO_EXTS, force_document)
        if getattr(type(adapter), method_name) is getattr(BasePlatformAdapter, method_name):
            return {"error": "Live adapter does not implement native %s delivery" % media_kind}
        last_result = await getattr(adapter, method_name)(
            chat_id, media_path, caption=caption if index == 0 else None, reply_to=thread_id, metadata=metadata)
        if last_result.success:
            raw = last_result.raw_response
            if isinstance(raw, dict) and raw.get("ambiguous"):
                unconfirmed.append(index + 1)
            continue
        return {"error": "Adapter media send failed after %d/%d files: %s" % (index, total, last_result.error)}
    result = {"success": True, "message_id": last_result.message_id, "media_delivered": True}
    if unconfirmed:
        result["delivery_unconfirmed"] = "media file(s) %s of %d were sent but never confirmed" % (unconfirmed, total)
    return result


async def send_to_platform(entry, pconfig, chat_id, message, adapter=None, media_files=None):
    if adapter is not None and media_files:
        SENT.append(len(message))
        return await _send_live_adapter_media(adapter, chat_id, message, media_files)
    limit = getattr(entry, "max_message_length", 0)
    chunks = [message[i:i + limit] for i in range(0, len(message), limit)] if limit > 0 else [message]
    result = None
    for number, chunk in enumerate(chunks, 1):
        SENT.append(len(chunk))
        if adapter is not None:
            sent = await adapter.send(chat_id=chat_id, content=chunk, metadata=None)
            result = {"success": True, "message_id": sent.message_id} if sent.success else {"error": "Adapter send failed: %s" % sent.error}
        else:
            result = await entry.standalone_sender_fn(pconfig, chat_id, chunk, thread_id=None,
                                                      media_files=media_files if number == len(chunks) else None)
        if isinstance(result, dict) and result.get("error"):
            break
    return result
