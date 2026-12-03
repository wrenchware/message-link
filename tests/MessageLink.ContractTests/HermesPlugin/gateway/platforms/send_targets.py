"""Stand-in for gateway.platforms.send_targets: StandaloneSendPolicy as of Hermes v0.23.1."""

from dataclasses import dataclass


@dataclass(frozen=True)
class StandaloneSendPolicy:
    label: str = ""
    media: bool = False
    all_sends: bool = False
    captionable: bool = False
    empty_list_between_chunks: bool = False
    forward_force_document: bool = False
    mentions: bool = False
    text_direct: bool = False
