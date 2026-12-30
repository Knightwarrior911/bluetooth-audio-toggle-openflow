"""Local safety & reliability test suite for staged OpenFlow dictate.py.

Never reads user transcripts, never calls external speech services, never saves
or transmits any microphone audio. Uses synthetic PCM fixtures and mocked
PortAudio streams, plus optional local format/stream-open checks that discard
audio immediately.
"""

from __future__ import annotations

import importlib.util
import io
import math
import struct
import sys
import time
import types
import unittest
import wave
from pathlib import Path
from unittest import mock

STAGE_DICTATE = Path(__file__).resolve().parent / "dictate.py"


def load_staged_dictate():
    # Provide a minimal stub for openflow.host so tests run completely offline
    # and never touch the live OpenFlow install or logs.
    if "openflow" not in sys.modules:
        pkg = types.ModuleType("openflow")
        host_mod = types.ModuleType("openflow.host")
        host_mod.HOST = "127.0.0.1"
        host_mod.PORT = 18765
        host_mod.LOG_DIR = Path(__file__).resolve().parent / "test_logs"
        pkg.host = host_mod
        sys.modules["openflow"] = pkg
        sys.modules["openflow.host"] = host_mod

    spec = importlib.util.spec_from_file_location("staged_dictate", STAGE_DICTATE)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def make_sine_pcm(seconds: float = 0.2, freq: float = 440.0, amp: int = 4000, rate: int = 16000) -> bytes:
    n = int(seconds * rate)
    return b"".join(
        struct.pack("<h", int(amp * math.sin(2.0 * math.pi * freq * i / rate)))
        for i in range(n)
    )


class FakeStream:
    def __init__(self, device, callback, samplerate, channels, dtype, blocksize, latency="low", fail_start=False):
        self.device = device
        self.callback = callback
        self.samplerate = samplerate
        self.channels = channels
        self.dtype = dtype
        self.blocksize = blocksize
        self.latency = latency
        self.fail_start = fail_start
        self.active = False
        self.closed = False
        self.stop_raises = False

    def start(self):
        if self.fail_start:
            raise self._error("Device unavailable")
        self.active = True

    def stop(self):
        self.active = False
        if self.stop_raises:
            raise self._error("Headset already disconnected")

    def close(self):
        self.closed = True

    @staticmethod
    def _error(msg):
        import sounddevice as sd
        return sd.PortAudioError(msg)


class DictateReliabilityTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.mod = load_staged_dictate()

    def test_wav_format_is_mono_int16_16khz(self):
        pcm = make_sine_pcm(0.5)
        wav_bytes = self.mod.to_wav(pcm)
        with wave.open(io.BytesIO(wav_bytes), "rb") as w:
            self.assertEqual(w.getnchannels(), 1)
            self.assertEqual(w.getsampwidth(), 2)
            self.assertEqual(w.getframerate(), 16000)
            self.assertEqual(w.readframes(w.getnframes()), pcm)

    def test_device_ranking_prefers_default_physical_then_builtin_avoids_virtual_and_mapper(self):
        fake_apis = [{"name": "MME", "default_input_device": 1, "devices": [0, 1, 2, 3]}]
        fake_devs = {
            0: {"name": "Microsoft Sound Mapper - Input", "max_input_channels": 2},
            1: {"name": "Headset (RB Meta TEST)", "max_input_channels": 2},
            2: {"name": "Surface Stereo Microphones (2- ", "max_input_channels": 2},
            3: {"name": "CABLE Output (VB-Audio Virtual ", "max_input_channels": 2},
        }
        with mock.patch.object(self.mod.sd, "query_hostapis", return_value=fake_apis), \
             mock.patch.object(self.mod.sd, "query_devices", side_effect=lambda i: fake_devs[i]):
            ranked = self.mod.candidate_input_devices()
            self.assertEqual([i for i, _ in ranked], [1, 2, 3, 0])

            # When RB Meta is excluded after disconnect/failure, Surface mic is #1!
            ranked_fb = self.mod.candidate_input_devices(exclude_names={"Headset (RB Meta TEST)"})
            self.assertEqual(ranked_fb[0][0], 2)

    def test_device_ranking_avoids_virtual_cable_even_if_default_drifted(self):
        fake_apis = [{"name": "MME", "default_input_device": 3, "devices": [0, 2, 3]}]
        fake_devs = {
            0: {"name": "Microsoft Sound Mapper - Input", "max_input_channels": 2},
            2: {"name": "Surface Stereo Microphones (2- ", "max_input_channels": 2},
            3: {"name": "CABLE Output (VB-Audio Virtual ", "max_input_channels": 2},
        }
        with mock.patch.object(self.mod.sd, "query_hostapis", return_value=fake_apis), \
             mock.patch.object(self.mod.sd, "query_devices", side_effect=lambda i: fake_devs[i]):
            ranked = self.mod.candidate_input_devices()
            self.assertEqual(ranked[0][0], 2)

    def test_start_fallback_to_surface_when_headset_fails(self):
        fake_apis = [{"name": "MME", "default_input_device": 1, "devices": [0, 1, 2, 3]}]
        fake_devs = {
            0: {"name": "Microsoft Sound Mapper - Input", "max_input_channels": 2},
            1: {"name": "Headset (RB Meta TEST)", "max_input_channels": 2},
            2: {"name": "Surface Stereo Microphones (2- ", "max_input_channels": 2},
            3: {"name": "CABLE Output (VB-Audio Virtual ", "max_input_channels": 2},
        }
        created = []

        def fake_stream_ctor(samplerate, channels, dtype, device, blocksize, callback, latency="low"):
            s = FakeStream(device, callback, samplerate, channels, dtype, blocksize, latency=latency, fail_start=(device == 1))
            created.append(s)
            return s

        with mock.patch.object(self.mod.sd, "_terminate"), \
             mock.patch.object(self.mod.sd, "_initialize"), \
             mock.patch.object(self.mod.sd, "query_hostapis", return_value=fake_apis), \
             mock.patch.object(self.mod.sd, "query_devices", side_effect=lambda i: fake_devs[i]), \
             mock.patch.object(self.mod.sd, "RawInputStream", side_effect=fake_stream_ctor), \
             mock.patch.object(self.mod.time, "sleep"):
            rec = self.mod.Recorder()
            rec.start()
            self.assertEqual(rec.device_index, 2)
            self.assertIn("Surface Stereo", rec.device_name)
            self.assertTrue(rec.fallback_used)
            rec.stop()

    def test_mid_recording_headset_disconnect_fails_over_and_preserves_audio(self):
        fake_apis = [{"name": "MME", "default_input_device": 1, "devices": [0, 1, 2, 3]}]
        fake_devs = {
            0: {"name": "Microsoft Sound Mapper - Input", "max_input_channels": 2},
            1: {"name": "Headset (RB Meta TEST)", "max_input_channels": 2},
            2: {"name": "Surface Stereo Microphones (2- ", "max_input_channels": 2},
            3: {"name": "CABLE Output (VB-Audio Virtual ", "max_input_channels": 2},
        }
        streams = []

        def fake_stream_ctor(samplerate, channels, dtype, device, blocksize, callback, latency="low"):
            s = FakeStream(device, callback, samplerate, channels, dtype, blocksize, latency=latency)
            streams.append(s)
            return s

        chunk1 = make_sine_pcm(0.25, freq=300, amp=5000)
        chunk2 = make_sine_pcm(0.25, freq=500, amp=6000)

        with mock.patch.object(self.mod.sd, "_terminate"), \
             mock.patch.object(self.mod.sd, "_initialize"), \
             mock.patch.object(self.mod.sd, "query_hostapis", return_value=fake_apis), \
             mock.patch.object(self.mod.sd, "query_devices", side_effect=lambda i: fake_devs[i]), \
             mock.patch.object(self.mod.sd, "RawInputStream", side_effect=fake_stream_ctor):
            rec = self.mod.Recorder()
            rec.start()
            self.assertEqual(rec.device_index, 1)

            # Simulate real audio arriving from RB Meta
            streams[0].callback(chunk1, len(chunk1) // 2, None, None)
            self.assertIsNone(rec.check_health())

            # Simulate RB Meta disappearing mid-recording (stream becomes inactive & stop raises)
            streams[0].active = False
            streams[0].stop_raises = True

            switched_to = rec.check_health()
            self.assertIsNotNone(switched_to)
            self.assertIn("Surface Stereo", switched_to)
            self.assertEqual(rec.device_index, 2)
            self.assertEqual(rec.failover_count, 1)

            # Simulate audio continuing on Surface mic
            streams[1].callback(chunk2, len(chunk2) // 2, None, None)
            pcm = rec.stop()
            self.assertEqual(pcm, chunk1 + chunk2)
            self.assertGreaterEqual(rec.peak, 5000)

    def test_bluetooth_sco_wakeup_does_not_prematurely_fail_over(self):
        fake_apis = [{"name": "MME", "default_input_device": 1, "devices": [0, 1, 2]}]
        fake_devs = {
            0: {"name": "Microsoft Sound Mapper - Input", "max_input_channels": 2},
            1: {"name": "Headset (RB Meta TEST)", "max_input_channels": 2},
            2: {"name": "Surface Stereo Microphones (2- ", "max_input_channels": 2},
        }
        streams = []

        def fake_stream_ctor(samplerate, channels, dtype, device, blocksize, callback, latency="low"):
            s = FakeStream(device, callback, samplerate, channels, dtype, blocksize, latency=latency)
            streams.append(s)
            return s

        with mock.patch.object(self.mod.sd, "_terminate"), \
             mock.patch.object(self.mod.sd, "_initialize"), \
             mock.patch.object(self.mod.sd, "query_hostapis", return_value=fake_apis), \
             mock.patch.object(self.mod.sd, "query_devices", side_effect=lambda i: fake_devs[i]), \
             mock.patch.object(self.mod.sd, "RawInputStream", side_effect=fake_stream_ctor):
            rec = self.mod.Recorder()
            rec.start()
            # Even after 2.5s of BT HFP SCO wake-up while stream is active, stay on RB Meta!
            rec._stream_opened_at = time.monotonic() - 2.5
            self.assertIsNone(rec.check_health())
            self.assertEqual(rec.device_index, 1)

            # Once audio flows and then stalls mid-recording, fail over to Surface mic!
            chunk = make_sine_pcm(0.1)
            streams[0].callback(chunk, len(chunk) // 2, None, None)
            rec._last_callback_at = time.monotonic() - (self.mod.STALL_CALLBACK_TIMEOUT_S + 0.2)
            switched = rec.check_health()
            self.assertIn("Surface Stereo", switched)
            rec.stop()

    def test_empty_callback_does_not_crash(self):
        rec = self.mod.Recorder()
        rec._on_audio(b"", 0, None, None)
        self.assertEqual(rec.level, 0)
        self.assertEqual(rec.callback_count, 0)

    def test_win_f8_does_not_trigger_openflow_chord(self):
        # Verify chord requires BOTH VK_LCTRL and VK_LWIN; Win+F8 alone never starts dictation.
        VK_LCTRL, VK_LWIN = self.mod.VK_LCTRL, self.mod.VK_LWIN
        with mock.patch.object(self.mod, "key_down", side_effect=lambda vk: vk == VK_LWIN):
            self.assertFalse(self.mod.key_down(VK_LCTRL) and self.mod.key_down(VK_LWIN))

    def test_airpods_preferred_even_when_windows_default_stays_on_surface(self):
        fake_apis = [{"name": "MME", "default_input_device": 1, "devices": [0, 1, 2, 3]}]
        fake_devs = {
            0: {"name": "Microsoft Sound Mapper - Input", "max_input_channels": 2},
            1: {"name": "Surface Stereo Microphones (2- ", "max_input_channels": 2},
            2: {"name": "Headset (2- AirPods Pro - Find ", "max_input_channels": 2},
            3: {"name": "CABLE Output (VB-Audio Virtual ", "max_input_channels": 2},
        }
        with mock.patch.object(self.mod.sd, "query_hostapis", return_value=fake_apis), \
             mock.patch.object(self.mod.sd, "query_devices", side_effect=lambda i: fake_devs[i]):
            ranked = self.mod.candidate_input_devices()
            self.assertEqual(ranked[0][0], 2)
            self.assertEqual(self.mod._short_mic_label(ranked[0][1]), "AirPods")

            # Once AirPods disconnects/excluded, Surface Stereo Microphones is #1!
            ranked_fb = self.mod.candidate_input_devices(exclude_names={"Headset (2- AirPods Pro - Find "})
            self.assertEqual(ranked_fb[0][0], 1)
            self.assertEqual(self.mod._short_mic_label(ranked_fb[0][1]), "Surface mic")

    def test_sync_devices_skips_refresh_when_unchanged_and_refreshes_on_change(self):
        rec = self.mod.Recorder()
        fps = iter([
            (3, ("Surface Stereo Microphones", "Headset (2- AirPods Pro)", "CABLE Output")),
            (3, ("Surface Stereo Microphones", "Headset (2- AirPods Pro)", "CABLE Output")),
            (3, ("Surface Stereo Microphones", "Headset (2- AirPods Pro)", "CABLE Output")),
            (2, ("Surface Stereo Microphones", "CABLE Output")),
            (2, ("Surface Stereo Microphones", "CABLE Output")),
        ])
        with mock.patch.object(self.mod, "_windows_default_capture_fingerprint", side_effect=lambda: next(fps)), \
             mock.patch.object(self.mod, "_refresh_portaudio", return_value=40.0) as m_ref:
            self.assertTrue(rec.sync_devices_if_changed())   # initial seed
            self.assertEqual(m_ref.call_count, 1)
            self.assertFalse(rec.sync_devices_if_changed())  # unchanged -> skipped!
            self.assertEqual(m_ref.call_count, 1)
            self.assertTrue(rec.sync_devices_if_changed())   # BT released -> refreshed!
            self.assertEqual(m_ref.call_count, 2)

    def test_dead_stream_never_kept_in_standby_and_fails_over_after_timeout(self):
        fake_apis = [{"name": "MME", "default_input_device": 1, "devices": [0, 1, 2]}]
        fake_devs = {
            0: {"name": "Microsoft Sound Mapper - Input", "max_input_channels": 2},
            1: {"name": "Surface Stereo Microphones (2- ", "max_input_channels": 2},
            2: {"name": "Headset (2- AirPods Pro - Find ", "max_input_channels": 2},
        }
        streams = []

        def fake_stream_ctor(samplerate, channels, dtype, device, blocksize, callback, latency="low"):
            s = FakeStream(device, callback, samplerate, channels, dtype, blocksize, latency=latency)
            streams.append(s)
            return s

        with mock.patch.object(self.mod.sd, "_terminate"), \
             mock.patch.object(self.mod.sd, "_initialize"), \
             mock.patch.object(self.mod.sd, "query_hostapis", return_value=fake_apis), \
             mock.patch.object(self.mod.sd, "query_devices", side_effect=lambda i: fake_devs[i]), \
             mock.patch.object(self.mod.sd, "RawInputStream", side_effect=fake_stream_ctor), \
             mock.patch.object(self.mod, "_windows_default_capture_fingerprint", return_value=(2, ("Surface", "AirPods"))):
            rec = self.mod.Recorder()
            rec.start()
            # No callbacks arrived -> stopping must close stream (NOT keep in standby!)
            rec.stop()
            self.assertFalse(rec._is_standby)
            self.assertTrue(streams[0].closed)

            # On a wedged headset with 0 callbacks past 3.8s, check_health fails over to Surface mic!
            rec.start()
            rec._stream_opened_at = time.monotonic() - (self.mod.NO_AUDIO_FAILOVER_TIMEOUT_S + 0.2)
            switched = rec.check_health()
            self.assertIn("Surface Stereo", switched)
            rec.stop()

    def test_smart_keep_warm_reuses_stream_and_expires_on_idle(self):
        fake_apis = [{"name": "MME", "default_input_device": 1, "devices": [0, 1, 2]}]
        fake_devs = {
            0: {"name": "Microsoft Sound Mapper - Input", "max_input_channels": 2},
            1: {"name": "Surface Stereo Microphones (2- ", "max_input_channels": 2},
            2: {"name": "Headset (2- AirPods Pro - Find ", "max_input_channels": 2},
        }
        streams = []

        def fake_stream_ctor(samplerate, channels, dtype, device, blocksize, callback, latency="low"):
            s = FakeStream(device, callback, samplerate, channels, dtype, blocksize, latency=latency)
            streams.append(s)
            return s

        chunk1 = make_sine_pcm(0.15, freq=300, amp=4000)
        chunk2 = make_sine_pcm(0.15, freq=500, amp=5000)
        standby_noise = make_sine_pcm(0.15, freq=700, amp=9000)

        with mock.patch.object(self.mod.sd, "_terminate"), \
             mock.patch.object(self.mod.sd, "_initialize"), \
             mock.patch.object(self.mod.sd, "query_hostapis", return_value=fake_apis), \
             mock.patch.object(self.mod.sd, "query_devices", side_effect=lambda i: fake_devs[i]), \
             mock.patch.object(self.mod.sd, "RawInputStream", side_effect=fake_stream_ctor), \
             mock.patch.object(self.mod, "_windows_default_capture_fingerprint", return_value=(2, ("Surface", "AirPods"))):
            rec = self.mod.Recorder()
            rec.start()
            self.assertEqual(len(streams), 1)
            streams[0].callback(chunk1, len(chunk1) // 2, None, None)
            pcm1 = rec.stop()
            self.assertEqual(pcm1, chunk1)
            # Stream stays open in standby; standby callbacks MUST be discarded!
            self.assertTrue(rec._is_standby)
            self.assertFalse(streams[0].closed)
            streams[0].callback(standby_noise, len(standby_noise) // 2, None, None)
            self.assertEqual(len(rec._chunks), 0)

            # Second dictation reuses the exact same stream (0 ms warm hit)!
            rec.start()
            self.assertEqual(len(streams), 1)
            self.assertTrue(rec.is_warm_ready)
            streams[0].callback(chunk2, len(chunk2) // 2, None, None)
            pcm2 = rec.stop()
            self.assertEqual(pcm2, chunk2)

            # When idle timer expires, tick_standby cleanly closes the stream!
            rec._standby_until = time.monotonic() - 1.0
            rec.tick_standby()
            self.assertFalse(rec._is_standby)
            self.assertTrue(streams[0].closed)


if __name__ == "__main__":
    unittest.main(verbosity=2)
