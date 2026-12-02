"""Stand-in for gateway.platforms.base: the adapter base and SendResult, with the hooks the plugin calls."""

from dataclasses import dataclass
from typing import Any, Optional


@dataclass
class SendResult:
    success: bool
    message_id: Optional[str] = None
    error: Optional[str] = None
    raw_response: Any = None
    retryable: bool = False
    retry_after: Optional[float] = None


class BasePlatformAdapter:
    MAX_MESSAGE_LENGTH = 4096
    splits_long_messages = False

    def __init__(self, config, platform):
        self.config = config
        self.platform = platform
        self._running = False
        self.fatal = None

    @property
    def name(self):
        return self.platform.value

    def _mark_connected(self, *, listener_base=None):
        self._running = True

    def _mark_disconnected(self):
        self._running = False

    def _set_fatal_error(self, code, message, *, retryable):
        self.fatal = (code, message, retryable)

    def _send_retry_is_final(self, result):
        return False

    # The native file sends' defaults as of v0.23.1 (_send_media_fallback_notice), cut to their result: a failure. Hermes's
    # media senders check that an adapter overrides these before calling one.
    async def send_voice(self, chat_id, audio_path, caption=None, reply_to=None, metadata=None, **kwargs):
        return SendResult(success=False, error="native audio send unavailable")

    async def send_video(self, chat_id, video_path, caption=None, reply_to=None, metadata=None, **kwargs):
        return SendResult(success=False, error="native video send unavailable")

    async def send_document(self, chat_id, file_path, caption=None, file_name=None, reply_to=None, metadata=None,
                            **kwargs):
        return SendResult(success=False, error="native file send unavailable")

    async def send_image_file(self, chat_id, image_path, caption=None, reply_to=None, metadata=None, **kwargs):
        return SendResult(success=False, error="native image send unavailable")

    @staticmethod
    def _is_partial_delivery(result):
        raw = getattr(result, "raw_response", None)
        return isinstance(raw, dict) and bool(raw.get("partial_overflow"))
