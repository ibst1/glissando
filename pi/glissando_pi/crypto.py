"""AES-GCM framing, byte for byte as the Windows side does it (src/Glissando/Protocol.cs, Crypto).

Packet = counter(8, big-endian) || ciphertext || tag(16).
Nonce  = direction(1) || channel(1) || 0(2) || counter(8).
The PC is the BLE central (direction 1); this device is the peripheral (direction 2). Screen satellites
(the phone, this Linux device) use channel 2, so their nonces never meet the PC-to-PC link's under one key.
"""
from __future__ import annotations

import hashlib
import hmac
import os
import struct
import threading
import time

from cryptography.exceptions import InvalidTag
from cryptography.hazmat.primitives.ciphers.aead import AESGCM

SALT = b"Glissando-v1"
ITERATIONS = 200_000
OVERHEAD = 8 + 16
WINDOW = 64
_MASK64 = (1 << 64) - 1

ALPHABET = "0123456789ABCDEFGHJKMNPQRSTVWXYZ"  # Crockford: no I, L, O, U
CHARS, GROUP = 24, 4


def normalize_passphrase(typed: str) -> str:
    """As Passphrases.Normalize: a generated code comes back canonical whatever its case, spacing or dashes
    (O read as 0, I and L as 1); anything else is only trimmed."""
    typed = typed.strip()
    c = []
    for ch in typed.upper():
        if ch in "- \t":
            continue
        d = {"O": "0", "I": "1", "L": "1"}.get(ch, ch)
        if d not in ALPHABET:
            return typed
        c.append(d)
    if len(c) != CHARS:
        return typed
    return "-".join("".join(c[i:i + GROUP]) for i in range(0, CHARS, GROUP))


def derive_key(passphrase: str) -> bytes:
    return hashlib.pbkdf2_hmac("sha256", passphrase.encode("utf-8"), SALT, ITERATIONS, 32)


class Crypto:
    def __init__(self, passphrase: str | None = None, *, key: bytes | None = None,
                 is_central: bool = False, channel: int = 2):
        if key is None:
            key = derive_key(passphrase or "")
        self._aes = AESGCM(key)
        self._dir_send = 1 if is_central else 2
        self._dir_recv = 2 if is_central else 1
        self._channel = channel
        self._send_counter = int(time.time() * 1000) << 12
        self._highest = -1
        self._window = 0
        self._lock = threading.Lock()

    def _nonce(self, direction: int, counter: int) -> bytes:
        return bytes([direction, self._channel, 0, 0]) + struct.pack(">q", counter)

    def seal(self, plain: bytes) -> bytes:
        with self._lock:
            self._send_counter += 1
            counter = self._send_counter
        return struct.pack(">q", counter) + self._aes.encrypt(self._nonce(self._dir_send, counter), plain, None)

    def open(self, packet: bytes) -> bytes | None:
        if len(packet) < OVERHEAD:
            return None
        (counter,) = struct.unpack_from(">q", packet)
        with self._lock:
            behind = self._highest - counter
            if self._highest >= 0 and behind >= WINDOW:
                return None  # too old
            if self._highest >= 0 and behind >= 0 and (self._window >> behind) & 1:
                return None  # replay
            try:
                body = self._aes.decrypt(self._nonce(self._dir_recv, counter), bytes(packet[8:]), None)
            except InvalidTag:
                return None
            if self._highest < 0 or behind < 0:
                shift = WINDOW if self._highest < 0 else -behind
                self._window = 0 if shift >= WINDOW else (self._window << shift) & _MASK64
                self._window |= 1
                self._highest = counter
            else:
                self._window |= 1 << behind
        return body


def nonce16() -> bytes:
    return os.urandom(16)


HANDSHAKE = {2, 3, 12, 60}   # HelloAck, Ping, Pong, PhoneHello: always under the passphrase's key


def session_key(key: bytes, central_nonce: bytes, peripheral_nonce: bytes) -> bytes:
    return hmac.new(key, b"Glissando-link-v2" + central_nonce + peripheral_nonce, hashlib.sha256).digest()


class LinkCrypto:
    """As LinkCrypto in Protocol.cs: once both hellos are known (version 2), the link moves to a key of its own,
    so several satellites and PCs sharing one passphrase never reuse a GCM nonce under the same key. The
    handshake stays under the passphrase's key; nothing else is taken under it once the link key is in use."""

    def __init__(self, passphrase: str | None = None, *, key: bytes | None = None, is_central: bool = False):
        self.key = key if key is not None else derive_key(passphrase or "")
        self.is_central = is_central
        self.base = Crypto(key=self.key, is_central=is_central)
        self.session: Crypto | None = None

    def start_session(self, central_nonce: bytes, peripheral_nonce: bytes) -> None:
        self.session = Crypto(key=session_key(self.key, central_nonce, peripheral_nonce), is_central=self.is_central)

    def end_session(self) -> None:
        self.session = None

    def seal(self, plain: bytes) -> bytes:
        use = self.session if self.session is not None and plain and plain[0] not in HANDSHAKE else self.base
        return use.seal(plain)

    def open(self, packet: bytes) -> bytes | None:
        s = self.session
        if s is not None:
            plain = s.open(packet)
            if plain is not None:
                return plain
        plain = self.base.open(packet)
        if plain is None or (s is not None and (not plain or plain[0] not in HANDSHAKE)):
            return None
        return plain
