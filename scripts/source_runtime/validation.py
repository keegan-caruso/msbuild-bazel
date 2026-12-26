"""Validate runtime setup options and saved policies."""
import ipaddress
from pathlib import Path
import re
import shutil
from urllib.parse import urlsplit


def require_disk_space(path, reserve_gib, message):
    existing = Path(path).parent
    while not existing.exists():
        existing = existing.parent
    if shutil.disk_usage(existing).free < reserve_gib * 1024**3:
        raise ValueError(message)


def validate_image_ref(image, message='Use an immutable image reference'):
    if not re.fullmatch(r'[^\s]+@sha256:[a-f0-9]{64}', image):
        raise ValueError(message)


def validate_cache_url(url, allow_http=True):
    parsed = urlsplit(url)
    schemes = ('http', 'https') if allow_http else ('https',)
    if parsed.scheme not in schemes or not parsed.hostname or parsed.username or parsed.password or parsed.query or parsed.fragment:
        raise ValueError('Cache URL requires an HTTP(S) endpoint without embedded credentials, query or fragment')
    return parsed


def relay_endpoint(url, allow_http=False):
    parsed = urlsplit(url)
    if parsed.scheme not in (('http', 'https') if allow_http else ('https',)) or not parsed.hostname or parsed.username or parsed.password:
        raise ValueError('Relay requires HTTPS with a DNS hostname and no credentials; --allow-http permits private HTTP transport.')
    if parsed.query or parsed.fragment:
        raise ValueError('Shared cache relay URL cannot contain a query or fragment')
    try:
        ipaddress.ip_address(parsed.hostname)
    except ValueError:
        pass
    else:
        raise ValueError('Relay requires a DNS hostname for guest mapping and HTTPS identity.')
    hostname = parsed.hostname
    if not all(c.isascii() and (c.isalnum() or c in '.-') for c in hostname):
        raise ValueError('Invalid relay hostname.')
    return hostname, parsed.port or (443 if parsed.scheme == 'https' else 80)


def bazel_cache_read_only(state=None, supplied=None):
    recorded = state.get('bazelCacheReadOnly', False) if state is not None else False
    if type(recorded) is not bool:
        raise ValueError('Invalid saved Bazel cache policy')
    if state is not None and supplied is not None and supplied != recorded:
        raise ValueError('Bazel cache policy changed; use a fresh directory')
    return recorded if state is not None else bool(supplied)
