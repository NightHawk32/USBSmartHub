"""Power cycle and identify, against an in-memory hub.

Run from python/:  python -m unittest discover -s tests
"""

from __future__ import annotations

import unittest
from types import SimpleNamespace
from unittest import mock

from usbsmarthub import hub as hub_module
from usbsmarthub.cli import build_parser
from usbsmarthub.hid_transport import HidError
from usbsmarthub.hub import SmartHub


class FakeHub(SmartHub):
    """A SmartHub with no device behind it: switching is instant and logged."""

    def __init__(self, on: int = 0):  # noqa: D107 - deliberately skips the HID open
        self.mask = on
        self.switches: list[tuple[int, bool]] = []
        self.stuck_on: set[int] = set()

    def set_channel(self, channel: int, on: bool) -> None:
        self.switches.append((channel, on))
        if not on and channel in self.stuck_on:
            return
        if on:
            self.mask |= 1 << channel
        else:
            self.mask &= ~(1 << channel)

    def read_status(self, timeout_ms: int = 1000):
        mask = self.mask
        return SimpleNamespace(is_enabled=lambda ch: bool((mask >> ch) & 1))


class SequenceTest(unittest.TestCase):
    def setUp(self) -> None:
        self.sleeps: list[float] = []
        patcher = mock.patch.object(hub_module.time, "sleep", self.sleeps.append)
        patcher.start()
        self.addCleanup(patcher.stop)


class PowerCycleTest(SequenceTest):
    def test_default_off_time_is_two_seconds(self):
        self.assertEqual(hub_module.DEFAULT_CYCLE_OFF_TIME, 2.0)

    def test_off_hold_on(self):
        hub = FakeHub(on=0b0100)
        status = hub.power_cycle(2)
        self.assertEqual(hub.switches, [(2, False), (2, True)])
        self.assertEqual(self.sleeps, [2.0])
        self.assertTrue(status.is_enabled(2))

    def test_custom_off_time(self):
        hub = FakeHub()
        hub.power_cycle(0, off_time=0.5)
        self.assertEqual(self.sleeps, [0.5])

    def test_ends_on_even_from_off(self):
        hub = FakeHub()
        hub.power_cycle(1)
        self.assertTrue(hub.mask & 0b10)

    def test_rejects_off_time_out_of_range(self):
        hub = FakeHub()
        for bad in (0.0, 0.05, 10.5):
            with self.assertRaises(ValueError):
                hub.power_cycle(0, off_time=bad)
        self.assertEqual(hub.switches, [])

    def test_rejects_channel_out_of_range(self):
        with self.assertRaises(ValueError):
            FakeHub().power_cycle(8)

    def test_stuck_port_is_not_switched_back_on(self):
        hub = FakeHub(on=0b1)
        hub.stuck_on.add(0)
        with self.assertRaises(HidError):
            hub.power_cycle(0, settle_timeout=0.05)
        self.assertEqual(hub.switches, [(0, False)])
        self.assertEqual(self.sleeps, [])


class IdentifyTest(SequenceTest):
    def test_blinks_channel_1_from_off_and_leaves_it_off(self):
        hub = FakeHub()
        hub.identify()
        self.assertEqual(hub.switches,
                         [(0, True), (0, False)] * hub_module.DEFAULT_IDENTIFY_BLINKS)
        self.assertFalse(hub.mask & 1)

    def test_drops_channel_1_out_when_on_and_leaves_it_on(self):
        hub = FakeHub(on=0b1)
        hub.identify(2)
        self.assertEqual(hub.switches, [(0, False), (0, True)] * 2)
        self.assertTrue(hub.mask & 1)

    def test_other_channels_untouched(self):
        hub = FakeHub(on=0b1110)
        hub.identify(1)
        self.assertTrue(all(ch == 0 for ch, _ in hub.switches))
        self.assertEqual(hub.mask, 0b1110)

    def test_rejects_blink_count_out_of_range(self):
        for bad in (0, 11):
            with self.assertRaises(ValueError):
                FakeHub().identify(bad)

    def test_restores_channel_1_when_interrupted(self):
        hub = FakeHub()

        def interrupt(_seconds):
            raise KeyboardInterrupt

        with mock.patch.object(hub_module.time, "sleep", interrupt):
            with self.assertRaises(KeyboardInterrupt):
                hub.identify()
        self.assertEqual(hub.switches[-1], (0, False))
        self.assertFalse(hub.mask & 1)


class CliTest(unittest.TestCase):
    def test_cycle_defaults_to_two_seconds(self):
        args = build_parser().parse_args(["cycle", "3"])
        self.assertEqual((args.channel, args.off), (3, 2.0))

    def test_cycle_off_time_option(self):
        args = build_parser().parse_args(["cycle", "3", "--off", "0.5"])
        self.assertEqual(args.off, 0.5)

    def test_identify_blinks_option(self):
        self.assertEqual(build_parser().parse_args(["identify"]).blinks, 3)
        self.assertEqual(build_parser().parse_args(["identify", "--blinks", "5"]).blinks, 5)


if __name__ == "__main__":
    unittest.main()
