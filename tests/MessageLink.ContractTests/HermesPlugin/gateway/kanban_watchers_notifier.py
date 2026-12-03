"""Stand-in for gateway/kanban_watchers_notifier.py as of Hermes v0.23.1: a kanban task's subscription to a home channel.
Each tick claims the unseen events; _send_event raises on success=False, and a failed send rewinds the claim so the
next tick sends the event again."""


class Subscription:
    def __init__(self, adapter, chat_id="home"):
        self.adapter = adapter
        self.chat_id = chat_id
        self.unseen = []
        self.sent = 0

    async def tick(self):
        events, self.unseen = self.unseen, []
        for index, event in enumerate(events):
            try:
                await self._send_event(event)
            except Exception:
                self.unseen = events[index:]  # rewind
                return False
        return True

    async def _send_event(self, msg):
        result = None

        async def send_ping():
            nonlocal result
            result = await self.adapter.send(self.chat_id, msg, metadata={})

        await send_ping()
        self.sent += 1
        if getattr(result, "success", True) is False:
            raise RuntimeError("adapter send() reported failure: %s" % (getattr(result, "error", None) or "unknown error"))
