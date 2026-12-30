"""AirPods capture regressions. Only synthetic PCM and an in-memory PortAudio stub."""

import sys
import unittest
from types import ModuleType, SimpleNamespace
from unittest import mock

from test_dictate_mic import FakeStream, load_staged_dictate, make_sine_pcm


AIR_MME = "Headset (2- AirPods Pro - Find "
AIR_WASAPI = "Headset (2- AirPods Pro - Find My)"
SURFACE = "Surface Stereo Microphones (2- "


def device(index, name, api, inputs=1, rate=16000):
    return dict(index=index, name=name, hostapi=api, max_input_channels=inputs,
                max_output_channels=0 if inputs else 2, default_samplerate=float(rate))


class AirPodsTests(unittest.TestCase):
    def setUp(self):
        self.now = 100.0
        self.streams = []
        self.fail_start = set()
        self.apis = [
            dict(name="MME", default_input_device=1, devices=[0, 1, 3]),
            dict(name="Windows WASAPI", default_input_device=21, devices=[21, 22, 23]),
        ]
        self.devices = {
            0: device(0, "Microsoft Sound Mapper - Input", 0, 2, 44100),
            1: device(1, SURFACE, 0, 2, 48000),
            3: device(3, AIR_MME, 0, 2, 44100),
            21: device(21, "Surface Stereo Microphones", 1, 2, 48000),
            22: device(22, "Headphones (2- AirPods Pro - Find My)", 1, 0, 48000),
            23: device(23, AIR_WASAPI, 1),
        }
        # Replace the entire module before import so even PortAudio initialization
        # and FakeStream's lazy PortAudioError import never hit Windows devices.
        sd = ModuleType("sounddevice")
        sd.PortAudioError = type("PortAudioError", (Exception,), {})
        sd.query_hostapis = lambda index=None: self.apis if index is None else self.apis[index]
        sd.query_devices = lambda device=None, kind=None: (
            list(self.devices.values()) if device is None else self.devices[device])
        sd.RawInputStream = self.open_stream
        sd.RawOutputStream = mock.Mock()
        sd.WasapiSettings = lambda **kwargs: SimpleNamespace(**kwargs)
        sd.check_input_settings = mock.Mock(return_value=None)
        sd._initialize = sd._terminate = mock.Mock()
        modules = mock.patch.dict(sys.modules, {"sounddevice": sd})
        modules.start()
        self.addCleanup(modules.stop)
        self.mod = mod = load_staged_dictate()
        mod._windows_default_capture_fingerprint = mock.Mock(
            return_value=(2, (SURFACE, AIR_MME)))
        mod._refresh_portaudio = mock.Mock(return_value=0.0)
        mod._airpods_playing = self.playing = mock.Mock(return_value=False)
        mod.time = SimpleNamespace(monotonic=lambda: self.now, perf_counter=lambda: self.now,
                                   sleep=self.advance)
        self.rec = mod.Recorder()
        self.addCleanup(self.rec.close_all)
        self.signal = make_sine_pcm(0.10)
        self.zeros = bytes(len(self.signal))

    def advance(self, seconds):
        self.now += seconds

    def open_stream(self, device, callback, samplerate, channels, dtype, blocksize=0,
                    latency="low", extra_settings=None, **kwargs):
        stream = FakeStream(device, callback, samplerate, channels, dtype, blocksize,
                            latency=latency, fail_start=device in self.fail_start)
        stream.extra_settings = extra_settings
        stream.abort = stream.stop
        self.streams.append(stream)
        return stream

    @staticmethod
    def emit(stream, pcm):
        stream.callback(pcm, len(pcm) // 2, None, None)

    def test_unique_airpods_capture_uses_native_shared_wasapi(self):
        self.rec.start()
        self.assertEqual([s.device for s in self.streams], [23])
        stream = self.streams[0]
        self.assertEqual((stream.samplerate, stream.channels, stream.dtype), (16000, 1, "int16"))
        self.assertFalse(getattr(stream.extra_settings, "exclusive", False))
        self.emit(stream, self.signal)
        self.assertEqual(self.rec.stop(allow_keep_warm=False), self.signal)

    def test_wasapi_start_error_tries_same_headset_on_mme(self):
        self.fail_start.add(23)
        self.rec.start()
        self.assertEqual([s.device for s in self.streams], [23, 3])
        self.assertTrue(self.streams[0].closed)
        self.assertTrue(self.streams[1].active)
        self.emit(self.streams[1], self.signal)
        self.assertEqual(self.rec.stop(allow_keep_warm=False), self.signal)

    def test_only_paired_render_gets_silence_then_releases(self):
        self.devices[22]["default_samplerate"] = 48000
        self.devices[20] = device(20, "Surface Omnisonic Speakers", 1, 0, 48000)
        self.apis[1]["devices"].insert(0, 20)
        render = mock.Mock()
        constructor = self.mod.sd.RawOutputStream = mock.Mock(return_value=render)
        self.enter_standby()
        kw = constructor.call_args.kwargs
        self.assertEqual((kw["device"], kw["samplerate"], kw["channels"]), (22, 48000, 2))
        data = bytearray([9] * 1920)
        kw["callback"](data, 480, None, None)
        self.assertEqual(data, bytes(1920))
        self.rec.start()
        self.assertEqual(constructor.call_count, 1)
        self.emit(self.streams[0],self.signal)
        self.rec.stop()
        self.playing.return_value = True
        self.rec.tick_standby()
        render.abort.assert_called_once()
        render.close.assert_called_once()

    def test_no_route_guess_or_render_failure_losing_capture(self):
        constructor = self.mod.sd.RawOutputStream = mock.Mock(side_effect=OSError("unavailable"))
        self.devices[22].update(default_samplerate=48000, name="Headphones (Other AirPods)")
        self.rec.start()
        constructor.assert_not_called()
        self.rec.stop()
        self.devices[22]["name"] = "Headphones (2- AirPods Pro - Find My)"
        self.rec.start()
        constructor.assert_called_once()
        self.assertEqual(self.rec.device_index,23)
        self.emit(self.streams[-1],self.signal)
        self.assertEqual(self.rec.stop(allow_keep_warm=False),self.signal)

    def test_sparse_callbacks_do_not_look_like_continuous_audio(self):
        self.rec.start()
        for _ in range(20):
            self.emit(self.streams[0],self.signal)
            self.advance(.1)
        self.assertAlmostEqual(self.rec.coverage,1)
        for _ in range(5):
            self.emit(self.streams[0],self.signal)
            self.advance(.6)
        self.assertAlmostEqual(self.rec.coverage,.5)

    def test_overlay_waits_for_this_take_and_warns_on_sparse_pcm(self):
        app = self.mod.App.__new__(self.mod.App)
        app.recorder = self.rec
        app.overlay = mock.Mock()
        app.recording = True
        app.keys = SimpleNamespace(mode="hold")
        app.mic_banner_until = 0
        self.rec.start()
        app._draw()
        self.assertIn("Waking AirPods", app.overlay.show.call_args.args[0])
        self.emit(self.streams[0], self.zeros)
        app._draw()
        self.assertIn("Waking AirPods", app.overlay.show.call_args.args[0])
        for _ in range(12):
            self.emit(self.streams[0], self.signal)
            self.advance(.1)
        app._draw()
        self.assertIn("Listening", app.overlay.show.call_args.args[0])
        self.advance(.8)
        app._draw()
        self.assertIn("breaking up", app.overlay.show.call_args.args[0])
        self.emit(self.streams[0], self.signal)
        self.rec.stop()
        self.rec.start()
        app._draw()
        self.assertIn("Waking AirPods", app.overlay.show.call_args.args[0])

    def test_rayban_retains_mme_even_with_active_airpods(self):
        self.apis[0]["devices"].append(4)
        self.devices[4] = device(4, "Headset (RB Meta TEST)", 0)
        self.apis[0]["default_input_device"] = 4
        self.rec.start()
        self.assertEqual(self.rec.device_index, 4)
        self.mod.sd.RawOutputStream.assert_not_called()
        self.emit(self.streams[0], self.signal)
        self.assertEqual(self.rec.stop(), self.signal)
        self.advance(.2)
        self.rec.tick_standby()
        self.playing.assert_not_called()
        self.assertTrue(self.rec._is_standby)

    def test_airpods_switched_to_surface_mid_take_keeps_pcm_and_closes_render(self):
        self.rec.start()
        render = self.mod.sd.RawOutputStream.return_value
        self.emit(self.streams[0], self.signal)
        self.streams[0].active = False
        self.mod._windows_default_capture_fingerprint.return_value = (1, (SURFACE,))
        self.apis[0]["devices"].remove(3)
        self.apis[1]["devices"].remove(23)
        self.assertEqual(self.rec.check_health(), SURFACE)
        render.close.assert_called_once()
        self.emit(self.streams[0], self.signal)
        tail = make_sine_pcm(.12, 320)
        self.emit(self.streams[1], tail)
        self.assertEqual(self.rec.stop(), self.signal + tail)

    def test_ambiguous_prefix_never_picks_arbitrary_wasapi_endpoint(self):
        self.devices[24] = device(24, AIR_MME + "My — second device)", 1)
        self.apis[1]["devices"].append(24)
        self.rec.start()
        self.assertEqual([s.device for s in self.streams], [3])

    def test_release_before_rescue_skips_stale_mme_index(self):
        self.rec.start()
        self.mod._windows_default_capture_fingerprint.return_value = (1, (SURFACE,))
        self.apis[0]["devices"].remove(3)
        self.apis[1]["devices"].remove(23)
        self.advance(3.1)
        self.rec.check_health()
        self.assertEqual([s.device for s in self.streams], [23, 1])
        self.assertTrue(self.streams[0].closed)
        self.assertEqual(self.rec.device_name, SURFACE)

    def begin_race(self):
        self.rec.start()
        self.advance(3.1)
        self.rec._stream_opened_at = self.now - 3.1
        self.rec.check_health()
        self.assertEqual([s.device for s in self.streams], [23, 3])
        self.assertTrue(all(s.active and not s.closed for s in self.streams))

    def test_first_signal_wins_without_duplicate_or_late_audio(self):
        self.begin_race()
        wasapi, mme = self.streams
        self.emit(wasapi, self.zeros)
        self.assertFalse(self.rec.is_warm_ready)
        self.emit(mme, self.signal)
        self.emit(wasapi, self.signal)
        self.rec.check_health()
        self.assertTrue(wasapi.closed)
        self.assertTrue(mme.active)
        self.emit(wasapi, make_sine_pcm(0.1, freq=860))
        tail = make_sine_pcm(0.1, freq=220)
        self.emit(mme, tail)
        self.assertEqual(self.rec.stop(allow_keep_warm=False), self.signal + tail)

    def test_original_wasapi_can_still_win_during_mme_retry(self):
        self.begin_race()
        wasapi, mme = self.streams
        self.emit(wasapi, self.signal)
        self.emit(mme, self.signal)
        self.rec.check_health()
        self.assertTrue(mme.closed)
        self.assertTrue(wasapi.active)
        self.assertEqual(self.rec.stop(allow_keep_warm=False), self.signal)

    def test_both_dead_uses_surface_and_ignores_late_headset_callback(self):
        self.begin_race()
        self.advance(4.0)
        self.rec._stream_opened_at = self.now - 7.1
        self.rec.check_health()
        self.assertEqual([s.device for s in self.streams], [23, 3, 1])
        wasapi, mme, surface = self.streams
        self.assertTrue(wasapi.closed and mme.closed)
        self.assertEqual(self.rec.device_name, SURFACE)
        self.assertTrue(self.rec.fallback_used)
        self.emit(wasapi, self.signal)
        self.emit(mme, self.signal)
        self.emit(surface, self.signal)
        self.assertEqual(self.rec.stop(), self.signal)

    def test_zero_frames_do_not_verify_cold_stream(self):
        self.rec.start()
        for _ in range(4):
            self.emit(self.streams[0], self.zeros)
            self.advance(0.1)
        self.assertFalse(self.rec.is_warm_ready)
        self.rec.stop()
        self.assertTrue(self.streams[0].closed)

    def enter_standby(self):
        self.rec.start()
        stream = self.streams[0]
        self.emit(stream, self.signal)
        self.assertEqual(self.rec.stop(), self.signal)
        self.assertTrue(self.rec._is_standby)
        return stream

    def test_stale_standby_is_not_reused(self):
        old = self.enter_standby()
        self.advance(4.5)
        self.rec.start()
        self.assertTrue(old.closed)
        self.assertEqual([s.device for s in self.streams], [23, 23])
        self.emit(old, self.signal)
        self.emit(self.streams[1], self.signal)
        self.assertEqual(self.rec.stop(allow_keep_warm=False), self.signal)

    def test_fresh_standby_uses_new_take_deadline(self):
        stream = self.enter_standby()
        self.advance(10)
        self.emit(stream, make_sine_pcm(0.10, freq=700))
        self.rec.start()
        self.advance(0.015)
        self.assertIsNone(self.rec.check_health())
        self.assertEqual(self.streams, [stream])
        self.assertTrue(stream.active)
        self.emit(stream, self.signal)
        self.assertEqual(self.rec.stop(allow_keep_warm=False), self.signal)

    def test_media_playback_releases_warm_standby(self):
        stream = self.enter_standby()
        self.playing.return_value = True
        self.advance(0.8)
        self.rec.tick_standby()
        self.assertTrue(stream.closed)
        self.assertFalse(self.rec._is_standby)


if __name__ == "__main__":
    unittest.main(verbosity=2)
