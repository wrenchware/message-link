"""Stand-in for cron/scheduler_delivery.py as of Hermes v0.23.1 (_deliver_via_live_adapter, then _deliver_standalone):
a scheduled job's output goes through the delivery router to the live adapter; PartialDeliveryError is recorded as
an error and the target counts as delivered; any other failure falls back to the out-of-process path
(tools.send_message_tool), and both lanes' errors are recorded when that fails too. Returns (errors, lanes): what was recorded and which lanes ran.

Its files (MEDIA: tags in the output) go after a live text send through the adapter's native file sends, without a
caption (_send_media_via_adapter): a failed one is recorded and never sent again, and one marked ambiguous makes the
target unverified (UNVERIFIED records those). With no live adapter they go to the standalone sender with the text."""

import os

from gateway.delivery import PartialDeliveryError, deliver_to_platform
from tools.send_message_tool import send_to_platform

_IMAGE_EXTS = {".jpg", ".jpeg", ".png", ".webp", ".gif"}
_VIDEO_EXTS = {".mp4", ".mov", ".avi", ".mkv", ".webm", ".3gp"}
_AUDIO_EXTS = {".ogg", ".opus", ".mp3", ".m2a", ".wav", ".m4a", ".flac"}
UNVERIFIED = []


async def _send_media_via_adapter(adapter, chat_id, media_files, metadata):
    errors = []
    for media_path, is_voice in media_files:
        ext = os.path.splitext(media_path)[1].lower()
        if is_voice or ext in _AUDIO_EXTS:
            method, path_kw = "send_voice", "audio_path"
        elif ext in _VIDEO_EXTS:
            method, path_kw = "send_video", "video_path"
        elif ext in _IMAGE_EXTS:
            method, path_kw = "send_image_file", "image_path"
        else:
            method, path_kw = "send_document", "file_path"
        extra = {"is_voice": is_voice} if method == "send_voice" else {}
        result = await getattr(adapter, method)(chat_id=chat_id, metadata=metadata, **{path_kw: media_path}, **extra)
        raw = getattr(result, "raw_response", None)
        if result.success and isinstance(raw, dict) and raw.get("ambiguous"):
            UNVERIFIED.append(os.path.basename(media_path))
        elif not result.success:
            errors.append("media send failed for %s: %s" % (os.path.basename(media_path), result.error))
    return errors


async def deliver_result(entry, adapter, pconfig, chat_id, content, job_id="job-1", media_files=None):
    errors, lanes, live_errors = [], [], []
    if adapter is not None:
        lanes.append("live")
        try:
            await deliver_to_platform(adapter, chat_id, content, {"job_id": job_id})
            if media_files:
                errors.extend(await _send_media_via_adapter(adapter, chat_id, media_files, {"job_id": job_id}))
            return errors, lanes
        except PartialDeliveryError as error:
            raw = getattr(error.result, "raw_response", None) or {}
            errors.append("live adapter send delivered %s of %s chunks, then failed: %s"
                          % (raw.get("delivered_chunks", "?"), raw.get("total_chunks", "?"), error))
            return errors, lanes
        except Exception as error:
            live_errors.append("live adapter send failed: %s" % error)
    lanes.append("standalone")
    result = await send_to_platform(entry, pconfig, chat_id, content, media_files=media_files)
    if isinstance(result, dict) and result.get("error"):
        errors.extend(live_errors + ["delivery error: %s" % result["error"]])
    return errors, lanes
