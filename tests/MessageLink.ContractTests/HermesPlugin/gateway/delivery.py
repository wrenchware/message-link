"""Stand-in for gateway.delivery as of Hermes v0.23.1: the delivery router's send (DeliveryRouter._deliver_to_platform)
with what the plugin depends on. A scheduled job's output over 4,000 characters is cut unless the adapter declares
splits_long_messages; a failed result raises, PartialDeliveryError when the result says it was partly delivered."""

MAX_PLATFORM_OUTPUT = 4000


class PartialDeliveryError(RuntimeError):
    def __init__(self, message, result):
        super().__init__(message)
        self.result = result


async def deliver_to_platform(adapter, chat_id, content, metadata):
    if len(content) > MAX_PLATFORM_OUTPUT and not getattr(adapter, "splits_long_messages", False):
        footer = "\n\n... [truncated, full output saved to cron-output.txt]"
        content = content[:MAX_PLATFORM_OUTPUT - len(footer)] + footer
    result = await adapter.send(chat_id, content, metadata=metadata)
    if result.success is False:
        error = str(result.error or "")
        if adapter._is_partial_delivery(result):
            raise PartialDeliveryError(error, result)
        raise RuntimeError(error or "delivery failed")
    return result


class DeliveryTransport:
    """DeliveryTransport.send as of v0.23.1: a non-relay transport hands the send to its adapter."""

    def __init__(self, adapter):
        self.adapter = adapter
        self.is_relay = False

    async def send(self, platform, chat_id, content, metadata=None):
        return await self.adapter.send(chat_id, content, metadata=metadata)
