"""Stand-in for gateway.platforms._shared. The profile's secrets are SECRETS, set by the driver; nothing here reads
the process environment, so a plugin that reads its settings anywhere else than through these helpers gets the
driver's decoy instead. READS records each name asked for."""

import contextlib

SECRETS = {}
READS = []


def get_scoped_secret(name, default=None, *, external_fallback=False):
    READS.append(name)
    value = SECRETS.get(name)
    return value if value is not None else default


def extra_or_secret(extra, key, env, default="", *, blank_is_unset=True):
    if env:
        value = get_scoped_secret(env, None)
        if value is not None and str(value).strip():
            return value
    value = (extra or {}).get(key)
    if value is None or (blank_is_unset and isinstance(value, str) and not value.strip()):
        return default
    return value


def seed_extra_from_env(spec, *, home_env=None, home_default=""):
    seed = {}
    for env, key, conv in spec:
        raw = str(get_scoped_secret(env, "") or "").strip()
        if not raw:
            continue
        with contextlib.suppress(ValueError):
            seed[key] = conv(raw) if conv else raw
    if home_env:
        home = str(get_scoped_secret(home_env, "") or "").strip() or home_default
        if home:
            seed["home_channel"] = {"chat_id": home, "name": get_scoped_secret(home_env + "_NAME", "Home")}
    return seed
