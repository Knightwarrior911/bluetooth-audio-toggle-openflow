"""OpenFlow dictation client: hotkey -> microphone -> loopback shim -> paste.

Runs without Wispr Flow, so its updates and usage limits do not apply.

Hold Left Ctrl + Left Win   dictate, release to paste
  ... then tap Space        hands-free; press Ctrl + Win again to finish
Esc                         cancel
Shift + Alt + Z             paste the last transcript (or retry a failed one)
Shift + Alt + X             copy the last transcript
"""

from __future__ import annotations

import base64
import ctypes
import io
import json
import logging
import os
import queue
import threading
import time
import tkinter as tk
import urllib.error
import urllib.request
import wave
from ctypes import wintypes as wt
from logging.handlers import RotatingFileHandler

import sounddevice as sd
import win32clipboard as cb

from openflow import host

log = logging.getLogger("openflow.dictate")

URL = f"http://{host.HOST}:{host.PORT}/environments/production/run_remote"
# Covers both provider attempts at the timeout set in host._apply_env.
REQUEST_TIMEOUT_S = 200
RATE = 16000
MIN_SECONDS = 0.35
# The shim accepts 25 MB of JSON, which is about 9.7 minutes of base64 PCM.
MAX_SECONDS = 9 * 60
# A working microphone never stays this quiet; a muted one does.
MUTED_PEAK = 30
# If an active stream that was already delivering audio stops for this long
# (e.g. Bluetooth headset released or dropped mid-sentence), fail over to a
# healthy physical microphone such as the built-in Surface mic.
STALL_CALLBACK_TIMEOUT_S = 1.20
NO_AUDIO_FAILOVER_TIMEOUT_S = 3.80
# Let an idle HFP link negotiate once. When its native shared stream has no
# signal, try the matching MME input without tearing the link down mid-wake.
AIRPODS_RESCUE_S = 2.8
AIRPODS_WAKE_LIMIT_S = 6.0
MAX_FAILOVERS_PER_TAKE = 2
BG_DEFAULT_CHECK_INTERVAL_S = 0.75
# Keep-warm for verified Bluetooth headsets (AirPods / Ray-Ban):
# ONLY keeps a stream in silent standby AFTER real audio callbacks arrived
# (warm_ready=True), so consecutive dictations start right away without ever
# reusing a dead stream or wedging Bluetooth on connect.
WARM_HOLD_AFTER_DICTATE_S = 25.0

VIRTUAL_INPUT_HINTS = (
    "vb-audio",
    "cable output",
    "virtual",
    "voicemeeter",
    "stereo mix",
    "what u hear",
)
BUILTIN_MIC_HINTS = (
    "surface stereo",
    "microphone array",
    "internal",
    "realtek",
    "intel",
)
PREFERRED_HEADSET_HINTS = (
    "rb meta",
    "airpods",
)
MAPPER_HINTS = ("sound mapper", "primary sound capture")

user32 = ctypes.WinDLL("user32", use_last_error=True)
kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
winmm = ctypes.WinDLL("winmm", use_last_error=True)

VK_SPACE, VK_ESC, VK_V, VK_X, VK_Z = 0x20, 0x1B, 0x56, 0x58, 0x5A
VK_CTRL, VK_LCTRL, VK_LWIN = 0x11, 0xA2, 0x5B
VK_UNASSIGNED = 0xE8
MODIFIERS = {0x10, 0x11, 0x12, 0x5B, 0x5C, *range(0xA0, 0xA6)}
MOD_ALT, MOD_SHIFT, MOD_NOREPEAT = 0x1, 0x4, 0x4000
WM_HOTKEY = 0x0312
KEY_DOWN_MESSAGES = (0x0100, 0x0104)
LLKHF_INJECTED = 0x10
KEYEVENTF_KEYUP = 0x2


class KeyInput(ctypes.Structure):
    _fields_ = [
        ("vk", wt.WORD),
        ("scan", wt.WORD),
        ("flags", wt.DWORD),
        ("time", wt.DWORD),
        ("extra", ctypes.c_size_t),
    ]


class Input(ctypes.Structure):
    # The Win32 union is sized by MOUSEINPUT (32 bytes on x64).
    class _Union(ctypes.Union):
        _fields_ = [("ki", KeyInput), ("pad", ctypes.c_byte * 32)]

    _anonymous_ = ("u",)
    _fields_ = [("type", wt.DWORD), ("u", _Union)]


class HookKey(ctypes.Structure):
    _fields_ = [
        ("vk", wt.DWORD),
        ("scan", wt.DWORD),
        ("flags", wt.DWORD),
        ("time", wt.DWORD),
        ("extra", ctypes.c_size_t),
    ]


LRESULT = ctypes.c_ssize_t
HOOKPROC = ctypes.WINFUNCTYPE(LRESULT, ctypes.c_int, wt.WPARAM, wt.LPARAM)
user32.SetWindowsHookExW.argtypes = (ctypes.c_int, HOOKPROC, wt.HINSTANCE, wt.DWORD)
user32.SetWindowsHookExW.restype = wt.HHOOK
user32.UnhookWindowsHookEx.argtypes = (wt.HHOOK,)
user32.CallNextHookEx.argtypes = (wt.HHOOK, ctypes.c_int, wt.WPARAM, wt.LPARAM)
user32.CallNextHookEx.restype = LRESULT
user32.SendInput.argtypes = (wt.UINT, ctypes.POINTER(Input), ctypes.c_int)
user32.GetAsyncKeyState.restype = ctypes.c_short
user32.GetParent.argtypes = (wt.HWND,)
user32.GetParent.restype = wt.HWND
user32.GetWindowLongW.argtypes = (wt.HWND, ctypes.c_int)
user32.SetWindowLongW.argtypes = (wt.HWND, ctypes.c_int, wt.LONG)
kernel32.GetModuleHandleW.argtypes = (wt.LPCWSTR,)
kernel32.GetModuleHandleW.restype = wt.HMODULE
kernel32.CreateMutexW.restype = wt.HANDLE
winmm.waveInGetNumDevs.argtypes = ()
winmm.waveInGetNumDevs.restype = wt.UINT
winmm.waveInGetDevCapsW.argtypes = (ctypes.c_size_t, ctypes.c_void_p, wt.UINT)
winmm.waveInGetDevCapsW.restype = wt.UINT


def key_down(vk: int) -> bool:
    return user32.GetAsyncKeyState(vk) < 0


def send_keys(*events: tuple[int, int]) -> None:
    inputs = (Input * len(events))()
    for item, (vk, flags) in zip(inputs, events):
        item.type = 1
        item.ki = KeyInput(vk, 0, flags, 0, 0)
    user32.SendInput(len(inputs), inputs, ctypes.sizeof(Input))


class Hotkeys(threading.Thread):
    """Turns key state into events: start, lock, stop, cancel, paste, copy.

    The low-level hook exists only while Ctrl + Win is held. It is needed there
    to keep Windows from treating Ctrl + Win + Space as "switch layout", and
    leaving it out otherwise means ordinary typing never waits on Python.
    """

    def __init__(self, events: queue.SimpleQueue):
        super().__init__(name="hotkeys", daemon=True)
        self.events = events
        self.mode: str | None = None  # None, "hold" or "locked"
        self._proc = HOOKPROC(self._on_key)

    def _on_key(self, code: int, wparam: int, lparam: int) -> int:
        key = HookKey.from_address(lparam)
        if code == 0 and not key.flags & LLKHF_INJECTED:
            if key.vk in (VK_SPACE, VK_ESC):
                if wparam in KEY_DOWN_MESSAGES and self.mode == "hold":
                    self.mode = "locked" if key.vk == VK_SPACE else None
                    self.events.put("lock" if key.vk == VK_SPACE else "cancel")
                return 1
            if (
                self.mode == "hold"
                and wparam in KEY_DOWN_MESSAGES
                and key.vk not in MODIFIERS
            ):
                # Another shortcut, such as Ctrl + Win + Right.
                self.mode = None
                self.events.put("cancel")
        return user32.CallNextHookEx(None, code, wparam, lparam)

    def run(self) -> None:
        hotkeys = {1: ("paste", VK_Z), 2: ("copy", VK_X)}
        for ident, (name, vk) in hotkeys.items():
            if not user32.RegisterHotKey(
                None, ident, MOD_SHIFT | MOD_ALT | MOD_NOREPEAT, vk
            ):
                log.warning("hotkey for %s is taken by another app", name)

        msg = wt.MSG()
        hook = None
        esc_registered = False
        chord_was_down = False
        while True:
            user32.MsgWaitForMultipleObjects(0, None, False, 15, 0x04FF)
            while user32.PeekMessageW(ctypes.byref(msg), None, 0, 0, 1):
                if msg.message != WM_HOTKEY:
                    continue
                if msg.wParam in hotkeys:
                    self.events.put(hotkeys[msg.wParam][0])
                elif self.mode == "locked":
                    self.mode = None
                    self.events.put("cancel")

            chord = key_down(VK_LCTRL) and key_down(VK_LWIN)
            if chord and not chord_was_down:
                hook = user32.SetWindowsHookExW(
                    13, self._proc, kernel32.GetModuleHandleW(None), 0
                )
                # A key press between Win down and Win up keeps Start closed.
                send_keys((VK_UNASSIGNED, 0), (VK_UNASSIGNED, KEYEVENTF_KEYUP))
                if self.mode == "locked":
                    self.mode = None
                    self.events.put("stop")
                else:
                    self.mode = "hold"
                    self.events.put("start")
            elif chord_was_down and not chord:
                user32.UnhookWindowsHookEx(hook)
                if self.mode == "hold":
                    self.mode = None
                    self.events.put("stop")
            chord_was_down = chord

            if (self.mode == "locked") != esc_registered:
                esc_registered = not esc_registered
                if esc_registered:
                    user32.RegisterHotKey(None, 3, MOD_NOREPEAT, VK_ESC)
                else:
                    user32.UnregisterHotKey(None, 3)


def _is_virtual_input(name: str) -> bool:
    low = (name or "").lower()
    return any(h in low for h in VIRTUAL_INPUT_HINTS)


def _is_builtin_mic(name: str) -> bool:
    low = (name or "").lower()
    return any(h in low for h in BUILTIN_MIC_HINTS)


def _is_preferred_headset(name: str) -> bool:
    low = (name or "").lower()
    return any(h in low for h in PREFERRED_HEADSET_HINTS)


def _short_mic_label(name: str) -> str:
    low = (name or "").lower()
    if "rb meta" in low:
        return "Ray-Ban"
    if "airpods" in low:
        return "AirPods"
    if _is_builtin_mic(name):
        return "Surface mic"
    cleaned = (name or "Mic").strip()
    return cleaned[:18]


def _is_mapper_input(name: str) -> bool:
    low = (name or "").lower()
    return any(h in low for h in MAPPER_HINTS)


def _windows_default_capture_fingerprint() -> tuple[int, tuple[str, ...]]:
    """Read all active Windows MME capture device names in ~4 ms without re-initing PortAudio.

    Includes every MME input index so connecting or releasing AirPods/Ray-Ban
    triggers a PortAudio refresh even when Windows leaves default input on Surface.
    """
    try:
        num = int(winmm.waveInGetNumDevs())
        names: list[str] = []
        caps = (ctypes.c_byte * 84)()
        for idx in range(max(0, num)):
            if winmm.waveInGetDevCapsW(idx, ctypes.byref(caps), 80) == 0:
                raw = bytes(caps[8:72])
                names.append(raw.decode("utf-16-le", errors="ignore").split("\x00", 1)[0])
        return (num, tuple(names))
    except Exception:
        return (-1, ())


def _refresh_portaudio() -> float:
    """Re-initialize PortAudio so newly connected or released BT devices appear."""
    t0 = time.perf_counter()
    sd._terminate()
    sd._initialize()
    return (time.perf_counter() - t0) * 1000.0


def candidate_input_devices(
    exclude_names: set[str] | None = None,
) -> list[tuple[int, str]]:
    """Return prioritized MME input devices: default physical -> built-in -> other physical -> virtual/mapper.

    MME transparently resamples both Bluetooth HFP (16 kHz) and built-in Surface
    microphones (48 kHz) to 16 kHz mono int16. Virtual cables and the stale
    Sound Mapper are deprioritized so Bluetooth handoffs never silently route to
    an unused virtual device.
    """
    excluded = {n.lower() for n in (exclude_names or set())}
    mme_api = None
    for api in sd.query_hostapis():
        if api.get("name") == "MME":
            mme_api = api
            break
    if mme_api is None:
        raise RuntimeError("No MME audio host API found")

    default_idx = int(mme_api.get("default_input_device", -1))
    entries: list[tuple[int, str]] = []
    for idx in mme_api.get("devices", []):
        try:
            info = sd.query_devices(idx)
        except Exception:
            continue
        if info.get("max_input_channels", 0) > 0:
            entries.append((int(idx), str(info.get("name", ""))))

    if not entries:
        raise RuntimeError("No microphone found")

    def rank(item: tuple[int, str]) -> tuple[int, int]:
        idx, name = item
        low = name.lower()
        is_excluded = low in excluded
        is_mapper = _is_mapper_input(name)
        is_virtual = _is_virtual_input(name)
        is_builtin = _is_builtin_mic(name)
        is_headset = _is_preferred_headset(name)
        is_default = idx == default_idx

        if is_excluded:
            tier = 7 if not is_mapper else 8
        elif is_headset and is_default:
            tier = 0
        elif is_headset:
            # Prefer an active connected Ray-Ban or AirPods headset even if
            # Windows left the default input device on Surface Stereo Microphones.
            tier = 1
        elif is_default and not is_mapper and not is_virtual:
            tier = 2
        elif is_builtin and not is_virtual:
            tier = 3
        elif not is_mapper and not is_virtual:
            tier = 4
        elif is_default and is_virtual:
            tier = 5
        elif is_virtual:
            tier = 6
        else:
            tier = 8
        return (tier, idx)

    entries.sort(key=rank)
    return entries


def input_device() -> int:
    """Choose the best fresh MME input device."""
    return candidate_input_devices()[0][0]


def _airpods_wasapi(mme_name: str) -> tuple[int, str] | None:
    """Resolve the truncated physical MME name, never a mapper or loopback."""
    if "airpods pro" not in mme_name.lower():
        return None
    matches = []
    for api in sd.query_hostapis():
        if api["name"] != "Windows WASAPI":
            continue
        for idx in api["devices"]:
            d = sd.query_devices(idx)
            name = d["name"]
            if (name.casefold().startswith(mme_name.casefold())
                    and d.get("max_input_channels") == 1
                    and not d.get("max_output_channels")
                    and d.get("default_samplerate") == RATE):
                matches.append((idx, name))
    return matches[0] if len(matches) == 1 else None


def _airpods_playing() -> bool:
    """Release standby for stereo playback. Never touch mixer or route settings."""
    try:
        from pycaw.pycaw import AudioUtilities, IAudioSessionControl2
        for dev in AudioUtilities.GetAllDevices(data_flow=0, device_state=1):
            if "airpods" in dev.FriendlyName.lower():
                sessions = dev.AudioSessionManager.GetSessionEnumerator()
                for i in range(sessions.GetCount()):
                    ctl = sessions.GetSession(i).QueryInterface(IAudioSessionControl2)
                    if ctl.GetState() == 1 and ctl.GetProcessId() != os.getpid():
                        return True
        return False
    except Exception:
        return True  # If playback can't be checked, give up standby.


class Recorder:
    def __init__(self) -> None:
        self._stream: sd.RawInputStream | None = None
        self._chunks: list[bytes] = []
        self._lock = threading.Lock()
        self.level = 0
        self.peak = 0
        self.device_index: int | None = None
        self.device_name: str = ""
        self.fallback_used: bool = False
        self.failover_count: int = 0
        self.callback_count: int = 0
        self._stream_opened_at: float = 0.0
        self._last_callback_at: float = 0.0
        self._failed_devices: set[str] = set()
        self._pa_fingerprint: tuple[int, tuple[str, ...]] | None = None
        self._capturing: bool = False
        self._is_standby: bool = False
        self._standby_until: float = 0.0
        self._warm_ready: bool = False
        self._paths = {}  # unique token -> (stream, PortAudio index, name, host API)
        self._render = None
        self._winner = None
        self._mme = None
        self._rescue_due = False
        self._api = "MME"
        self._reset_metrics()

    def _reset_metrics(self) -> None:
        self.callback_count = 0
        self._winner = None
        self._stream_opened_at = time.monotonic()
        self._first_ms = self._signal_ms = None
        self._sum_sq = self._samples = self._path_peak = 0

    def _log_capture(self) -> None:
        rms = (self._sum_sq / max(1, self._samples)) ** 0.5
        log.info("mic capture device=%r api=%s idx=%s first_ms=%s signal_ms=%s "
                 "callbacks=%d peak=%d rms=%.1f fallback=%s frames=%d coverage=%.3f duplex=%s",
                 self.device_name, self._api, self.device_index, self._first_ms,
                 self._signal_ms, self.callback_count, self._path_peak, rms, self.fallback_used,
                 self._samples, self.coverage, self._render is not None)

    @property
    def coverage(self) -> float:
        if self._signal_ms is None:
            return 0.0
        duration = time.monotonic() - self._stream_opened_at - self._signal_ms / 1000
        return self._samples / max(1, RATE * duration)

    def _pair_render(self, input_name: str) -> None:
        """Keep this HFP link clocked in both directions using a shared, zero-only output."""
        if not input_name.startswith("Headset ("):
            return
        output_name = "Headphones " + input_name[len("Headset "):]
        render = None
        try:
            matches = []
            for api in sd.query_hostapis():
                if api["name"] == "Windows WASAPI":
                    for idx in api["devices"]:
                        info = sd.query_devices(idx)
                        if (info["name"] == output_name and info.get("max_output_channels") == 2
                                and not info.get("max_input_channels")
                                and info.get("default_samplerate") == 48000):
                            matches.append(idx)
            if len(matches) != 1:
                return

            def silence(out, frames, timing, status):
                out[:] = bytes(len(out))

            render = sd.RawOutputStream(device=matches[0], channels=2, samplerate=48000,
                                        dtype="int16", latency="high", callback=silence)
            render.start()
            self._render = render
            log.info("mic AirPods shared silent render idx=%s", matches[0])
        except Exception as exc:
            if render is not None:
                self._close_path(render, True)
            log.warning("mic AirPods silent render unavailable (%s)", exc)

    @property
    def is_warm_ready(self) -> bool:
        return self._warm_ready

    @property
    def has_signal(self) -> bool:
        """Current take has nonzero PCM. This does not imply recognized speech."""
        return self._signal_ms is not None

    def sync_devices_if_changed(self) -> bool:
        """Refresh PortAudio only when Windows' MME capture device list/default changed."""
        fp = _windows_default_capture_fingerprint()
        if self._pa_fingerprint is None or fp != self._pa_fingerprint or fp[0] < 0:
            if self._is_standby:
                self._close_stream_safely(abort=True)
            ms = _refresh_portaudio()
            self._pa_fingerprint = _windows_default_capture_fingerprint()
            log.info("portaudio refreshed in %.1fms fingerprint=%r", ms, self._pa_fingerprint)
            return True
        return False

    def tick_standby(self) -> None:
        """Maintain or release the Bluetooth standby stream while not actively recording."""
        if self._capturing or not self._is_standby:
            return
        now = time.monotonic()
        stream = self._stream
        active = False
        if stream is not None:
            try:
                active = bool(stream.active)
            except Exception:
                active = False
        if not active or now - self._last_callback_at >= STALL_CALLBACK_TIMEOUT_S:
            log.info("mic standby ended (disconnected or stalled)")
            self._close_stream_safely(abort=True)
            return
        if now >= self._standby_until:
            log.info("mic standby expired after idle; releasing Bluetooth SCO")
            self._close_stream_safely(abort=False)
        elif "airpods" in self.device_name.lower() and _airpods_playing():
            log.info("mic standby released for playback")
            self._close_stream_safely(abort=True)

    def _on_audio(self, data, _frames, _time, status, token=None) -> None:
        if not data:
            return
        now = time.monotonic()
        with self._lock:
            if token not in self._paths or self._winner not in (None, token):
                return
            self._last_callback_at = now
            if not self._capturing:
                return  # Standby. Do not copy or inspect samples.
            elapsed = round((now - self._stream_opened_at) * 1000, 1)
            if self.callback_count == 0:
                self._first_ms = elapsed
            self.callback_count += 1
            samples = memoryview(data).cast("h")
            level = max(max(samples), -min(samples))
            if not level and self._winner is None and self._mme is not None:
                # Some HFP drivers deliver digital zero while SCO is pending.
                return
            if level and self._winner is None:
                self._winner = token
                self._warm_ready = True
                self._signal_ms = elapsed
            self.level = level
            self.peak = max(self.peak, level)
            self._path_peak = max(self._path_peak, level)
            self._sum_sq += sum(s*s for s in samples)
            self._samples += len(samples)
            self._chunks.append(bytes(data))

    def start(self) -> None:
        with self._lock:
            self._chunks = []
            self.level = 0
            self.peak = 0
            self.callback_count = 0
        self.fallback_used = False
        self.failover_count = 0
        self._failed_devices = set()

        t_ref = time.perf_counter()
        refreshed = self.sync_devices_if_changed()
        refresh_ms = (time.perf_counter() - t_ref) * 1000.0

        # Fast path: reuse standby Bluetooth stream ONLY if it is verified warm_ready!
        if self._is_standby and self._warm_ready and self._stream is not None:
            try:
                now = time.monotonic()
                if (self._stream.active and now < self._standby_until
                        and now - self._last_callback_at < STALL_CALLBACK_TIMEOUT_S):
                    with self._lock:
                        self._reset_metrics()
                        self._rescue_due = self._api == "WASAPI"
                        self._capturing = True
                    self._is_standby = False
                    log.info(
                        "mic start (WARM HIT) device=%r idx=%s warm_ready=%s refresh=%.1fms open=0.0ms",
                        self.device_name,
                        self.device_index,
                        self._warm_ready,
                        refresh_ms,
                    )
                    return
            except Exception:
                pass
            self._close_stream_safely(abort=True)
        elif self._is_standby:
            self._close_stream_safely(abort=True)

        t0 = time.perf_counter()
        with self._lock:
            self._capturing = True
        try:
            self._open_best(retry_primary=True)
        except Exception:
            with self._lock:
                self._capturing = False
            self._close_stream_safely()
            raise
        open_ms = (time.perf_counter() - t0) * 1000.0
        log.info(
            "mic start (COLD) device=%r idx=%s fallback=%s refreshed=%s refresh=%.1fms open=%.1fms",
            self.device_name,
            self.device_index,
            self.fallback_used,
            refreshed,
            refresh_ms,
            open_ms,
        )

    def _open_device(self, idx: int, name: str) -> None:
        with self._lock:
            self._reset_metrics()
            self._last_callback_at = 0.0
            self._warm_ready = False
        self._mme = (idx, name) if "airpods" in name.lower() else None
        self._rescue_due = False
        if self._mme:
            try:
                native = _airpods_wasapi(name)
                if native:
                    self._open_path(*native, "WASAPI")
                    self._pair_render(native[1])
                    self._rescue_due = True
                    return
            except (sd.PortAudioError, RuntimeError, OSError, ValueError) as exc:
                log.warning("mic AirPods WASAPI unavailable (%s), trying matching MME", exc)
        self._open_path(idx, name, "MME")

    def _open_path(self, idx: int, name: str, api: str) -> None:
        token = object()
        stream = sd.RawInputStream(
            samplerate=RATE,
            channels=1,
            dtype="int16",
            device=idx,
            blocksize=0,
            latency="low",
            callback=lambda *args: self._on_audio(*args, token=token),
        )
        with self._lock:
            self._paths[token] = (stream, idx, name, api)
        try:
            stream.start()
        except Exception:
            with self._lock:
                del self._paths[token]
            try:
                stream.close()
            except Exception:
                pass
            raise
        if len(self._paths) == 1:
            self._stream, self.device_index, self.device_name, self._api = self._paths[token]

    def _settle_paths(self) -> None:
        """Only the first source with signal can append PCM. Close the other on Tk."""
        with self._lock:
            if self._winner is None or len(self._paths) < 2:
                return
            winner = self._paths.pop(self._winner)
            unused = self._paths
            self._paths = {self._winner: winner}
            self._stream, self.device_index, self.device_name, self._api = winner
        log.info("mic AirPods recovery selected api=%s idx=%s", self._api, self.device_index)
        for stream, *_ in unused.values():
            self._close_path(stream, True)

    def _open_best(self, retry_primary: bool = True, exclude_names: set[str] | None = None) -> None:
        candidates = candidate_input_devices(exclude_names=exclude_names)
        last_err: Exception | None = None

        # Try primary first; if it fails (e.g. Bluetooth HFP still settling), refresh once and retry.
        primary_idx, primary_name = candidates[0]
        try:
            self._open_device(primary_idx, primary_name)
            self.fallback_used = bool(exclude_names)
            return
        except (sd.PortAudioError, RuntimeError, OSError) as exc:
            last_err = exc
            log.warning("primary mic %r failed (%s); refreshing devices", primary_name, exc)

        if retry_primary:
            time.sleep(0.22)
            _refresh_portaudio()
            self._pa_fingerprint = _windows_default_capture_fingerprint()
            candidates = candidate_input_devices(exclude_names=exclude_names)
            for pos, (idx, name) in enumerate(candidates):
                try:
                    self._open_device(idx, name)
                    self.fallback_used = bool(exclude_names) or pos > 0
                    return
                except (sd.PortAudioError, RuntimeError, OSError) as exc:
                    last_err = exc
                    log.warning("mic candidate %r failed (%s)", name, exc)
        else:
            for idx, name in candidates[1:]:
                try:
                    self._open_device(idx, name)
                    self.fallback_used = True
                    return
                except (sd.PortAudioError, RuntimeError, OSError) as exc:
                    last_err = exc
                    log.warning("fallback mic %r failed (%s)", name, exc)

        raise RuntimeError(f"Unable to open microphone: {last_err}")

    def check_health(self) -> str | None:
        """Detect headset disconnect or silent callback stall mid-recording and fail over.

        Returns the new microphone name if failover occurred, otherwise None.
        """
        if self._stream is None or self.failover_count >= MAX_FAILOVERS_PER_TAKE:
            return None

        self._settle_paths()
        now = time.monotonic()
        elapsed = now - self._stream_opened_at
        with self._lock:
            cb_count = self.callback_count
            last_cb = self._last_callback_at
            waking = self._mme is not None and self._winner is None

        reason: str | None = None
        active = False
        for stream, *_ in self._paths.values():
            try:
                active = active or bool(stream.active)
            except Exception:
                pass

        if waking and self._rescue_due and (elapsed >= AIRPODS_RESCUE_S or not active):
            self._rescue_due = False
            current = _windows_default_capture_fingerprint()
            if self._mme[1] not in current[1]:
                reason = "AirPods released"
            elif current == self._pa_fingerprint and elapsed < AIRPODS_WAKE_LIMIT_S:
                log.info("mic AirPods awaiting signal at %.2fs, trying same headset via MME", elapsed)
                try:
                    self._open_path(*self._mme, "MME")
                    return None
                except (sd.PortAudioError, RuntimeError, OSError, ValueError) as exc:
                    log.warning("mic AirPods rescue unavailable (%s)", exc)
        if not active:
            reason = "stream inactive"
        elif waking:
            limit = AIRPODS_WAKE_LIMIT_S if len(self._paths) > 1 else NO_AUDIO_FAILOVER_TIMEOUT_S
            if elapsed >= limit:
                reason = "no AirPods signal" if cb_count else "no AirPods callbacks"
        elif cb_count == 0 and elapsed >= NO_AUDIO_FAILOVER_TIMEOUT_S:
            reason = "no audio callbacks"
        elif cb_count > 0 and (now - last_cb) >= STALL_CALLBACK_TIMEOUT_S:
            reason = "audio callbacks stalled"

        if reason is None:
            return None

        failed_name = self.device_name
        log.warning("mic health failure on %r (%s); failing over", failed_name, reason)
        self._log_capture()
        if failed_name:
            self._failed_devices.add(self._mme[1] if self._mme else failed_name)
        self._close_stream_safely(abort=True)
        self.failover_count += 1

        try:
            _refresh_portaudio()
            self._pa_fingerprint = _windows_default_capture_fingerprint()
            self._open_best(retry_primary=False, exclude_names=self._failed_devices)
            log.info(
                "mic failover succeeded: %r -> %r (preserved %d chunks)",
                failed_name,
                self.device_name,
                len(self._chunks),
            )
            return self.device_name
        except Exception as exc:
            log.error("mic failover failed: %s", exc)
            return None

    def _close_stream_safely(self, abort: bool = False) -> None:
        self._is_standby = False
        self._standby_until = 0.0
        with self._lock:
            self._warm_ready = False
            self._winner = None
            paths, self._paths = self._paths, {}
        self._stream = None
        for stream, *_ in paths.values():
            self._close_path(stream, abort)
        if self._render is not None:
            render, self._render = self._render, None
            self._close_path(render, True)

    @staticmethod
    def _close_path(stream, abort: bool) -> None:
        if stream is not None:
            try:
                if abort and hasattr(stream, "abort"):
                    stream.abort()
                else:
                    stream.stop()
            except Exception as exc:
                log.warning("stream.%s ignored error: %s", "abort" if abort else "stop", exc)
            try:
                stream.close()
            except Exception as exc:
                log.warning("stream.close ignored error: %s", exc)

    def stop(self, allow_keep_warm: bool = True) -> bytes:
        with self._lock:
            self._capturing = False
            pcm = b"".join(self._chunks)
            self._chunks = []
        self._settle_paths()
        self._log_capture()

        # Keep Bluetooth headset mic warm in silent standby briefly after dictation
        # ONLY if real audio callbacks actually arrived (self._warm_ready), so we
        # never trap a dead/unresponsive headset stream in standby.
        keep_warm = (
            allow_keep_warm
            and self._warm_ready
            and self._winner is not None
            and time.monotonic() - self._last_callback_at < STALL_CALLBACK_TIMEOUT_S
            and self._stream is not None
            and _is_preferred_headset(self.device_name)
        )
        if keep_warm:
            try:
                if self._stream.active:
                    self._is_standby = True
                    self._standby_until = time.monotonic() + WARM_HOLD_AFTER_DICTATE_S
                    return pcm
            except Exception:
                pass

        self._close_stream_safely()
        return pcm

    def close_all(self) -> None:
        with self._lock:
            self._capturing = False
        self._close_stream_safely(abort=True)


def to_wav(pcm: bytes) -> bytes:
    out = io.BytesIO()
    with wave.open(out, "wb") as wav:
        wav.setnchannels(1)
        wav.setsampwidth(2)
        wav.setframerate(RATE)
        wav.writeframes(pcm)
    return out.getvalue()


def transcribe(pcm: bytes) -> str:
    body = json.dumps(
        {"audio": base64.b64encode(to_wav(pcm)).decode("ascii"), "language": "en"}
    ).encode("ascii")
    request = urllib.request.Request(
        URL, body, {"Content-Type": "application/json"}
    )
    try:
        response = urllib.request.urlopen(request, timeout=REQUEST_TIMEOUT_S)
    except urllib.error.URLError as exc:
        if not isinstance(exc.reason, ConnectionRefusedError):
            raise
        log.warning("shim is down, starting it")
        host.start_module(host.find_python()[1], "openflow.server.app")
        host.wait_health(10)
        response = urllib.request.urlopen(request, timeout=REQUEST_TIMEOUT_S)
    with response:
        result = json.load(response)
    if result["status"] == "error":
        raise RuntimeError(result.get("error_message") or "Transcription failed")
    return (result.get("llm_text") or "").strip()


def open_clipboard() -> None:
    for _ in range(20):
        try:
            cb.OpenClipboard()
            return
        except cb.error:
            time.sleep(0.02)
    raise RuntimeError("Clipboard is in use by another app")


def restorable_formats() -> list[int]:
    return [
        cb.CF_UNICODETEXT,
        cb.CF_DIB,
        cb.CF_HDROP,
        cb.RegisterClipboardFormat("HTML Format"),
        cb.RegisterClipboardFormat("Rich Text Format"),
        cb.RegisterClipboardFormat("PNG"),
    ]


def set_clipboard(text: str) -> None:
    open_clipboard()
    try:
        cb.EmptyClipboard()
        cb.SetClipboardText(text, cb.CF_UNICODETEXT)
    finally:
        cb.CloseClipboard()


def paste(text: str) -> None:
    """Paste through the clipboard, then put back what the user had copied."""
    # A held Ctrl or Win would turn Ctrl + V into a different shortcut.
    deadline = time.monotonic() + 3
    while any(map(key_down, MODIFIERS)) and time.monotonic() < deadline:
        time.sleep(0.01)

    saved: dict[int, bytes] = {}
    open_clipboard()
    try:
        for fmt in restorable_formats():
            if cb.IsClipboardFormatAvailable(fmt):
                saved[fmt] = cb.GetGlobalMemory(cb.GetClipboardDataHandle(fmt))
        cb.EmptyClipboard()
        cb.SetClipboardText(text, cb.CF_UNICODETEXT)
        # Keeps the transcript out of Win + V history.
        cb.SetClipboardData(
            cb.RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing"),
            b"\0",
        )
    finally:
        cb.CloseClipboard()
    sequence = cb.GetClipboardSequenceNumber()

    send_keys(
        (VK_CTRL, 0),
        (VK_V, 0),
        (VK_V, KEYEVENTF_KEYUP),
        (VK_CTRL, KEYEVENTF_KEYUP),
    )
    time.sleep(0.6)  # the target app reads the clipboard asynchronously

    if cb.GetClipboardSequenceNumber() != sequence:
        return  # something newer was copied meanwhile
    open_clipboard()
    try:
        cb.EmptyClipboard()
        for fmt, data in saved.items():
            cb.SetClipboardData(fmt, data)
    finally:
        cb.CloseClipboard()


class Overlay:
    """Click-through status pill that never takes focus."""

    WIDTH, HEIGHT = 300, 44

    def __init__(self, root: tk.Tk):
        self.root = root
        self.scale = root.winfo_fpixels("1i") / 96
        width, height = self._px(self.WIDTH), self._px(self.HEIGHT)
        left = (root.winfo_screenwidth() - width) // 2
        top = root.winfo_screenheight() - height - self._px(80)
        root.overrideredirect(True)
        root.attributes("-topmost", True, "-alpha", 0.0)
        root.geometry(f"{width}x{height}+{left}+{top}")
        self.canvas = tk.Canvas(root, bg="#161616", highlightthickness=0)
        self.canvas.pack(fill="both", expand=True)
        self.text = self.canvas.create_text(
            width // 2, self._px(18), fill="#f2f2f2", font=("Segoe UI", 10)
        )
        self.bar = self.canvas.create_rectangle(
            0, 0, 0, 0, fill="#ff6b2c", width=0
        )
        root.update_idletasks()
        hwnd = user32.GetParent(root.winfo_id())
        # WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT
        style = user32.GetWindowLongW(hwnd, -20) | 0x08000000 | 0x80 | 0x20
        user32.SetWindowLongW(hwnd, -20, style)

    def _px(self, value: float) -> int:
        return round(value * self.scale)

    def show(self, text: str, level: float = 0.0) -> None:
        self.canvas.itemconfigure(self.text, text=text)
        middle = self._px(self.WIDTH) // 2
        half = self._px(130 * min(1.0, level))
        self.canvas.coords(
            self.bar, middle - half, self._px(34), middle + half, self._px(37)
        )
        self.root.attributes("-alpha", 0.95, "-topmost", True)

    def hide(self) -> None:
        self.root.attributes("-alpha", 0.0)


class App:
    def __init__(self) -> None:
        self.events: queue.SimpleQueue = queue.SimpleQueue()
        self.jobs: queue.SimpleQueue = queue.SimpleQueue()
        self.keys = Hotkeys(self.events)
        self.recorder = Recorder()
        self.recording = False
        self.started = 0.0
        self.pending = 0
        self.last_text = ""
        self.failed_pcm: bytes | None = None
        self.notice = ""
        self.notice_until = 0.0
        self.mic_banner = ""
        self.mic_banner_until = 0.0
        self._next_bg_sync = 0.0
        self.root = tk.Tk()
        self.overlay = Overlay(self.root)
        self.visible = False

    def run(self) -> None:
        # Pre-seed PortAudio fingerprint at startup without poking Bluetooth SCO.
        try:
            self.recorder.sync_devices_if_changed()
        except Exception:
            pass
        self._next_bg_sync = time.monotonic() + BG_DEFAULT_CHECK_INTERVAL_S
        self.keys.start()
        threading.Thread(target=self._work, name="worker", daemon=True).start()
        self._tick()
        log.info("ready")
        self.root.mainloop()

    def _notify(self, text: str, seconds: float = 5) -> None:
        self.notice_until = time.monotonic() + seconds
        self.notice = text

    def _tick(self) -> None:
        while not self.events.empty():
            getattr(self, "_on_" + self.events.get())()
        now = time.monotonic()
        if self.recording:
            switched = self.recorder.check_health()
            if switched:
                short_mic = _short_mic_label(switched)
                self.mic_banner = f"Switched to {short_mic}"
                self.mic_banner_until = now + 2.5
            if now - self.started > MAX_SECONDS:
                self.keys.mode = None
                self._on_stop()
        elif now >= self._next_bg_sync:
            self._next_bg_sync = now + BG_DEFAULT_CHECK_INTERVAL_S
            try:
                self.recorder.tick_standby()
                self.recorder.sync_devices_if_changed()
            except Exception:
                pass
        self._draw()
        self.root.after(15, self._tick)

    def _draw(self) -> None:
        if self.recording:
            mic_label = _short_mic_label(self.recorder.device_name)
            if time.monotonic() < self.mic_banner_until:
                hint = self.mic_banner
            elif self.recorder._stream is None:
                hint = "Microphone unavailable"
            elif not self.recorder.has_signal:
                suffix = "" if mic_label == "Surface mic" else " mic"
                hint = f"Waking {mic_label}{suffix}..."
            elif (mic_label == "AirPods" and self.recorder._samples >= RATE
                  and self.recorder.coverage < 0.75):
                hint = "AirPods audio breaking up"
            elif self.keys.mode == "locked":
                hint = f"{mic_label} • Ctrl+Win finish, Esc cancel"
            else:
                hint = f"Listening • {mic_label}"
            self.overlay.show(hint, self.recorder.level / 8000)
        elif time.monotonic() < self.notice_until:
            self.overlay.show(self.notice)
        elif self.pending:
            self.overlay.show("Transcribing")
        elif self.visible:
            self.overlay.hide()
            self.visible = False
            return
        else:
            return
        self.visible = True

    def _on_start(self) -> None:
        if self.recording:  # pressed again before the previous tail finished
            self._finish()
        try:
            self.recorder.start()
        except Exception as exc:
            log.exception("microphone failed")
            self.keys.mode = None
            self._notify(f"Microphone error: {exc}"[:60])
            return
        self.mic_banner = ""
        self.mic_banner_until = 0.0
        self.started = time.monotonic()
        self.recording = True

    def _on_lock(self) -> None:
        pass  # the overlay reads the mode from the hotkey thread

    def _on_stop(self) -> None:
        if self.recording:
            take = self.started
            # Keep the end of the last word.
            self.root.after(150, lambda: take == self.started and self._finish())

    def _finish(self) -> None:
        if not self.recording:
            return
        self.recording = False
        pcm = self.recorder.stop()
        if len(pcm) < MIN_SECONDS * RATE * 2:
            if not self.recorder.has_signal and (time.monotonic() - self.started) >= 0.7:
                self._notify("Microphone did not deliver audio; try again")
            return
        if self.recorder.peak < MUTED_PEAK:
            self._notify("No sound: check that the microphone is not muted")
            return
        self._submit(pcm)

    def _on_cancel(self) -> None:
        if self.recording:
            self.recording = False
            self.recorder.stop(allow_keep_warm=True)

    def _on_paste(self) -> None:
        if self.failed_pcm:
            pcm, self.failed_pcm = self.failed_pcm, None
            self._submit(pcm)
        elif self.last_text:
            self._submit(self.last_text)

    def _on_copy(self) -> None:
        if self.last_text:
            set_clipboard(self.last_text)
            self._notify("Copied last transcript", 1.5)

    def _submit(self, job: bytes | str) -> None:
        self.pending += 1
        self.jobs.put(job)

    def _work(self) -> None:
        while True:
            job = self.jobs.get()
            try:
                self._process(job)
            except Exception as exc:
                log.exception("dictation failed")
                if isinstance(job, bytes):
                    self.failed_pcm = job
                    self._notify(f"{exc}"[:44] + "\nShift+Alt+Z to retry", 8)
                else:
                    self._notify(f"{exc}"[:60])
            finally:
                self.pending -= 1

    def _process(self, job: bytes | str) -> None:
        if isinstance(job, str):
            paste(job)
            return
        began = time.monotonic()
        text = transcribe(job)
        log.info(
            "audio=%.1fs chars=%d took=%.2fs",
            len(job) / (RATE * 2),
            len(text),
            time.monotonic() - began,
        )
        if not text:
            self._notify("No speech heard", 2)
            return
        self.last_text = text
        paste(text + " ")


def main() -> None:
    host.LOG_DIR.mkdir(parents=True, exist_ok=True)
    logging.basicConfig(
        level=logging.INFO,
        format="%(asctime)s %(levelname)s %(message)s",
        handlers=[
            RotatingFileHandler(
                host.LOG_DIR / "dictate.log",
                maxBytes=500_000,
                backupCount=1,
                encoding="utf-8",
            )
        ],
    )
    # The handle must live as long as the process.
    mutex = kernel32.CreateMutexW(None, False, "OpenFlowDictation")
    if ctypes.get_last_error() == 183:  # ERROR_ALREADY_EXISTS
        log.info("already running")
        return
    user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
    try:
        app = App()
        try:
            app.run()
        finally:
            app.recorder.close_all()
    except Exception:
        log.exception("client crashed")
        raise
    finally:
        kernel32.CloseHandle(wt.HANDLE(mutex))


if __name__ == "__main__":
    main()
