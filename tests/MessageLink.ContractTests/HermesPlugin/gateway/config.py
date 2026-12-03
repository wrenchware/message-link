"""Stand-in: Platform accepts any name, as Hermes's Platform._missing_ does; PlatformConfig carries extra and, as
Hermes's does, the platform's gateway_restart_notification switch (on unless set)."""


class Platform:
    def __init__(self, value):
        self.value = value


class PlatformConfig:
    def __init__(self, extra=None):
        self.extra = dict(extra or {})
        self.gateway_restart_notification = True
