"""Runs the Message Link plugin (integrations/hermes-messagelink) the way Hermes loads it, against the stand-in gateway
package beside this file, for HermesPluginChecks.

    python -B driver.py <plugin folder> <register|standalone|connect|files|tool|cron|notices|kanban> <input.json>

The input holds the profile's secrets (the stand-in's scoped-secret store), and for a scenario its text, chat id,
metadata, whether to act as an older Hermes core, and for tool and cron whether a live adapter is running and its
media files ([path, is_voice] pairs). files calls the adapter's native file sends, one per item (its method and
keyword arguments). tool is Hermes's send_message path (hermes send); cron a scheduled job's delivery, live adapter
first, then the out-of-process sender. notices is Hermes's planned-restart "gateway online" notice to the home channel, at boot and again after a
reconnect (notices_on turns the platform's switch back on after the adapter was made, as an owner or an older core
might); kanban a kanban subscription to the home channel, ticked twice. One JSON object is printed on standard output. The process
environment's MESSAGELINK_* values are a decoy the checks set: reading them is recorded here and fails the check.
"""

import asyncio
import dataclasses
import importlib.util
import inspect
import json
import os
import sys
import types

# The embeddable CPython the harness uses ignores PYTHONPATH and the script's folder (its ._pth file), so the
# stand-in gateway package beside this file is put first by hand.
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

from gateway.config import PlatformConfig  # noqa: E402
from gateway.platforms import _shared
import gateway.platform_registry as registry
from cron import scheduler_delivery  # noqa: E402
from cron.scheduler_delivery import deliver_result  # noqa: E402
from gateway.kanban_watchers_notifier import Subscription  # noqa: E402
from gateway.run_notifications import Notices  # noqa: E402
from tools import send_message_tool  # noqa: E402


class _WatchedEnviron(dict):
    """The process environment, recording each MESSAGELINK_* name read."""

    reads = []

    def _note(self, key):
        if isinstance(key, str) and key.startswith("MESSAGELINK"):
            _WatchedEnviron.reads.append(key)

    def __getitem__(self, key):
        self._note(key)
        return super().__getitem__(key)

    def get(self, key, default=None):
        self._note(key)
        return super().get(key, default)

    def __contains__(self, key):
        self._note(key)
        return super().__contains__(key)


def load(folder):
    """Import the folder as Hermes does (hermes_cli/plugins_loader.py, _load_directory_module): a package named
    hermes_plugins.<slug> from its __init__.py, with the folder as its only search path and not on sys.path."""
    if "hermes_plugins" not in sys.modules:
        parent = types.ModuleType("hermes_plugins")
        parent.__path__ = []
        sys.modules["hermes_plugins"] = parent
    name = "hermes_plugins.messagelink"
    spec = importlib.util.spec_from_file_location(name, os.path.join(folder, "__init__.py"),
                                                  submodule_search_locations=[folder])
    module = importlib.util.module_from_spec(spec)
    module.__package__ = name
    module.__path__ = [folder]
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


class Context:
    """Records register_platform's arguments and builds the entry as Hermes does: unknown fields raise TypeError."""

    def __init__(self):
        self.kwargs = None
        self.entry = None

    def register_platform(self, name, label, adapter_factory, check_fn, validate_config=None, required_env=None,
                          install_hint="", **entry_kwargs):
        self.kwargs = dict(name=name, label=label, adapter_factory=adapter_factory, check_fn=check_fn,
                           validate_config=validate_config, required_env=required_env, install_hint=install_hint,
                           **entry_kwargs)
        self.entry = registry.PlatformEntry(name=name, label=label, adapter_factory=adapter_factory, check_fn=check_fn,
                                            validate_config=validate_config, required_env=required_env or [],
                                            install_hint=install_hint, **entry_kwargs)


@dataclasses.dataclass
class OldPlatformEntry:
    """A core from before env enablement, cron home channels and out-of-process senders."""
    name: str
    label: str
    adapter_factory: object
    check_fn: object
    validate_config: object = None
    required_env: list = dataclasses.field(default_factory=list)
    install_hint: str = ""
    max_message_length: int = 0


def describe(value):
    if dataclasses.is_dataclass(value) and not isinstance(value, type):
        return dataclasses.asdict(value)
    if inspect.iscoroutinefunction(value):
        return "async"
    if callable(value):
        return "callable"
    return value


def main():
    folder, scenario, input_path = sys.argv[1], sys.argv[2], sys.argv[3]
    with open(input_path, encoding="utf-8") as file:
        given = json.load(file)
    _shared.SECRETS.update(given.get("secrets") or {})
    if given.get("old_core"):
        registry.PlatformEntry = OldPlatformEntry
    os.environ = _WatchedEnviron(os.environ)

    plugin = load(folder)
    context = Context()
    plugin.register(context)
    entry = context.entry
    out = {
        # The shared module came from the plugin's own folder, as a submodule, not from anything on sys.path.
        "client_module": sorted(name for name in sys.modules if name.endswith("mlreport_client")),
    }

    if scenario == "register":
        out["kwargs"] = {key: describe(value) for key, value in context.kwargs.items()}
    elif scenario == "standalone":
        extra = entry.env_enablement_fn() if getattr(entry, "env_enablement_fn", None) else None
        pconfig = PlatformConfig(extra or {})
        out["extra_keys"] = sorted((extra or {}).keys())
        out["home_channel"] = (extra or {}).get("home_channel")
        out["result"] = asyncio.run(entry.standalone_sender_fn(pconfig, given.get("chat_id", "home"), given["text"]))
    elif scenario == "connect":
        extra = entry.env_enablement_fn() or {}
        extra.update(given.get("extra") or {})
        adapter = entry.adapter_factory(PlatformConfig(extra))

        async def run():
            connected = await adapter.connect()
            out["connected"] = connected
            out["running"] = adapter._running
            out["fatal"] = [adapter.fatal[0], adapter.fatal[2]] if adapter.fatal else None
            if connected and "text" in given:
                result = await adapter.send(given.get("chat_id", "home"), given["text"], metadata=given.get("metadata"))
                out["send"] = {"success": result.success, "message_id": result.message_id, "error": result.error,
                               "retryable": result.retryable, "final": adapter._send_retry_is_final(result),
                               "raw": result.raw_response}
            await adapter.disconnect()
            out["running_after"] = adapter._running

        asyncio.run(run())
    elif scenario == "files":
        adapter = entry.adapter_factory(PlatformConfig(entry.env_enablement_fn() or {}))

        async def run():
            out["connected"] = await adapter.connect()
            out["sends"] = []
            for item in given["files"]:
                kwargs = {name: value for name, value in item.items() if name != "method"}
                result = await getattr(adapter, item["method"])(given.get("chat_id", "home"), **kwargs)
                out["sends"].append({"success": result.success, "message_id": result.message_id, "error": result.error,
                                     "raw": result.raw_response})

        asyncio.run(run())
    elif scenario in ("tool", "cron"):
        extra = entry.env_enablement_fn() or {}
        pconfig = PlatformConfig(extra)
        chat_id = given.get("chat_id", "home")
        media = [(path, bool(voice)) for path, voice in given.get("media") or []] or None

        async def run():
            adapter = None
            if given.get("live"):
                adapter = entry.adapter_factory(PlatformConfig(extra))
                out["connected"] = await adapter.connect()
            if scenario == "tool":
                out["result"] = await send_message_tool.send_to_platform(entry, pconfig, chat_id, given["text"], adapter,
                                                                         media)
            else:
                out["errors"], out["lanes"] = await deliver_result(entry, adapter, pconfig, chat_id, given["text"],
                                                                   media_files=media)
                out["unverified"] = list(scheduler_delivery.UNVERIFIED)
            out["calls"] = list(send_message_tool.SENT)

        asyncio.run(run())
    elif scenario in ("notices", "kanban"):
        pconfig = PlatformConfig(entry.env_enablement_fn() or {})
        adapter = entry.adapter_factory(pconfig)
        out["restart_notification"] = pconfig.gateway_restart_notification
        if given.get("notices_on"):
            pconfig.gateway_restart_notification = True

        async def run():
            out["connected"] = await adapter.connect()
            if scenario == "notices":
                notices = Notices(pconfig, adapter)
                await notices.replay()
                out["pending_after_boot"] = notices.pending
                await notices.replay()  # the adapter reconnected
                out["pending_after_reconnect"] = notices.pending
            else:
                subscription = Subscription(adapter)
                subscription.unseen.append(given["text"])
                out["ticks"] = [await subscription.tick(), await subscription.tick()]
                out["sent"] = subscription.sent

        asyncio.run(run())
    else:
        raise SystemExit("unknown scenario " + scenario)

    out["scoped_reads"] = sorted(set(_shared.READS))
    out["environ_reads"] = sorted(set(_WatchedEnviron.reads))
    print(json.dumps(out))


if __name__ == "__main__":
    main()
