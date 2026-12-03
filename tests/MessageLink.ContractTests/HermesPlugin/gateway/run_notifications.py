"""Stand-in for gateway/run_notifications.py as of Hermes v0.23.1, for one platform's home channel: the planned-restart
"gateway online" notice (_replay_pending_planned_restart_notification over _send_home_channel_startup_notifications
and _send_home_channel_message). It runs at boot and again from every adapter reconnect. A home channel is owed the
notice while its platform's gateway_restart_notification is on; it is sent through the delivery transport, counts as
reached only when the result isn't success=False (run_shutdown._send_failed), and the marker stays until every owed
channel was reached, so a failed one is sent again on the next replay."""

from gateway.delivery import DeliveryTransport


class Notices:
    def __init__(self, platform_config, adapter, home="home"):
        self.config = platform_config
        self.transport = DeliveryTransport(adapter)
        self.home = home
        self.pending = True  # .restart_pending.json
        self.delivered = set()

    async def replay(self):
        if not self.pending:
            return
        owed = {self.home} if self.config.gateway_restart_notification else set()
        self.delivered |= await self._send_home_channel_startup_notifications(skip=self.delivered)
        if owed <= self.delivered:
            self.pending = False

    async def _send_home_channel_startup_notifications(self, skip):
        delivered = set()
        if not self.config.gateway_restart_notification or self.home in skip:
            return delivered
        if await self._send_home_channel_message("Gateway online"):
            delivered.add(self.home)
        return delivered

    async def _send_home_channel_message(self, message):
        try:
            result = await self.transport.send(None, self.home, message, metadata={"non_conversational": True})
        except Exception:
            return False
        return not (result is not None and getattr(result, "success", True) is False)
