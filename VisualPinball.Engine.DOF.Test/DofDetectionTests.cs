// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Linq;
using System.Runtime.InteropServices;
using NUnit.Framework;
using VisualPinball.Engine.DOF.Detection;

namespace VisualPinball.Engine.DOF.Test
{
	[TestFixture]
	public class DofDetectionTests
	{
		// A Pinscape release libdof takes: it skips releases up to 7.
		private const int PinscapeRelease = 8;

		private static DofDeviceInfo Hid(int vid, int pid, string product = "", string manufacturer = "", int usagePage = 1, int usage = 0, string serial = "", int iface = 0, string path = null, int release = 1)
			=> DofDeviceInfo.Parse($"hid|{vid}|{pid}|{usagePage}|{usage}|{iface}|{release}|{manufacturer}|{product}|{serial}|{path ?? $"path-{vid}-{pid}-{iface}"}");

		private static DofDeviceInfo Pinscape(int vid = 0x1209, int pid = 0xEAEA, string product = "Pinscape Controller", int usage = 0, string serial = "", int iface = 0, string path = null, int release = PinscapeRelease)
			=> Hid(vid, pid, product, usage: usage, serial: serial, iface: iface, path: path, release: release);

		private static DofDeviceInfo Usb(int vid, int pid, string port = "1.2") => DofDeviceInfo.Parse($"usb|{vid}|{pid}|1|5|{port}");

		[Test]
		public void ClassifiesControllersWithTheirDeviceNumbers()
		{
			var detected = DofDetection.Detect(new[] {
				Hid(0xFAFA, 0x00F0, "LED-Wiz"),
				Pinscape(0xFAFA, 0x00F3),
				Hid(0xD209, 0x1402),
				Hid(0xD209, 0x1500),
				Usb(0x0403, 0x6001, "1.1"),
				Usb(0x0403, 0x6001, "1.3"),
				Hid(0x046D, 0xC52B, "Mouse"),
			});
			Assert.That(detected.Select(d => (d.Type, d.Device)), Is.EqualTo(new[] {
				("LedWiz", 1), ("Pinscape", -1), ("PacLed64", 21), ("PacDrive", 19), ("FT245RBitbangController", 40), ("FT245RBitbangController", 41),
			}));
		}

		[Test]
		public void ListsAPhysicalDeviceOnce()
		{
			// hidapi lists one entry per interface, libusb the device again.
			var detected = DofDetection.Detect(new[] {
				Usb(0x1209, 0xEAEA),
				Pinscape(serial: "A1", iface: 0),
				Pinscape(serial: "A1", iface: 1),
			});
			Assert.That(detected, Has.Count.EqualTo(1));
			Assert.That(detected[0].Info.Kind, Is.EqualTo(DofDeviceKind.Hid), "the HID entry, which has the product name");
			Assert.That(detected[0].DeviceRange, Is.EqualTo("51-66"));

			// Ultimarc boards appear in both lists, the HID one with a serial number.
			Assert.That(DofDetection.Detect(new[] { Usb(0xD209, 0x1401), Hid(0xD209, 0x1401, serial: "P1") }), Has.Count.EqualTo(1));
		}

		[Test]
		public void PinscapeOnLedWizIdsHasAnUnknownUnit()
		{
			// The device reports its unit number when libdof asks; the LedWiz ID it emulates need not be it.
			var detected = DofDetection.Detect(new[] { Pinscape(0xFAFA, 0x00F3) });
			Assert.That((detected[0].Type, detected[0].Device, detected[0].DeviceRange), Is.EqualTo(("Pinscape", -1, "51-66")));
		}

		[Test]
		public void FindsPinscapePicoAsLibdofDoes()
		{
			// Its feedback interface (usage page 6, usage 0, or 0xFF06 / 1 with macCompatibleUsage) and the exact product string, whatever the IDs.
			var standard = Hid(0x1209, 0xEAEA, "PinscapePico", usagePage: 6, usage: 0, release: PinscapeRelease);
			var detected = DofDetection.Detect(new[] { standard });
			Assert.That(detected.Select(d => (d.Type, d.Device, d.DeviceRange)), Is.EqualTo(new[] { ("PinscapePico", -1, "120 and up") }));
			Assert.That(DofDetection.Detect(new[] { Hid(0x2E8A, 0x1234, "PinscapePico", usagePage: 6, usage: 0) }).Select(d => d.Type), Is.EqualTo(new[] { "PinscapePico" }));

			var macCompat = Hid(0x2E8A, 0x1234, "PinscapePico", usagePage: 0xFF06, usage: 1);
			Assert.That(DofDetection.Detect(new[] { macCompat }).Select(d => (d.Type, d.Device, d.DeviceRange)), Is.EqualTo(new[] { ("PinscapePico", -1, "120 and up") }));
			Assert.That(DofDetection.Explain(new[] { macCompat }), Is.EqualTo(new[] {
				"hid 2E8A:1234 named with \"pinscape\", usage FF06:0001, interface 0, release 0001: PinscapePico, devices 120 and up",
			}));
			Assert.That(DofDetection.Detect(new[] { Hid(0x2E8A, 0x1234, "PinscapePico", usagePage: 0xFF06, usage: 0) }), Is.Empty, "macCompatibleUsage uses usage 1");
			Assert.That(DofDetection.Detect(new[] { Hid(0x2E8A, 0x1234, "Pinscape Pico", usagePage: 6, usage: 0) }), Is.Empty, "libdof compares the whole name");
			Assert.That(DofDetection.Detect(new[] { Hid(0x2E8A, 0x1234, "Pinscape Pico", usagePage: 0xFF06, usage: 1) }), Is.Empty, "libdof compares the whole name");

			// On macOS, only the standard feedback interface needs elevation or macCompatibleUsage.
			var standardNotes = DofDetection.NotesFor("PinscapePico", standard, OSPlatform.OSX);
			Assert.That(standardNotes, Has.Count.EqualTo(1));
			Assert.That(standardNotes[0], Does.Contain("macCompatibleUsage"));
			Assert.That(DofDetection.NotesFor("PinscapePico", macCompat, OSPlatform.OSX), Is.Empty);
		}

		[Test]
		public void FindsPinscapeAsLibdofDoes()
		{
			// libdof's Pinscape scan wants a release above 7 and "pinscape" in the product string, on either ID.
			Assert.That(DofDetection.Detect(new[] { Pinscape(release: 7) }), Is.Empty);
			Assert.That(DofDetection.Detect(new[] { Pinscape(product: "KL25Z Controller") }), Is.Empty);
			Assert.That(DofDetection.Detect(new[] { Pinscape(usage: 6) }), Is.Empty, "not the joystick interface");
			// Older firmware on a LedWiz ID is a LedWiz to libdof.
			var detected = DofDetection.Detect(new[] { Pinscape(0xFAFA, 0x00F3, release: 7) });
			Assert.That(detected.Select(d => (d.Type, d.Device)), Is.EqualTo(new[] { ("LedWiz", 4) }));
		}

		[Test]
		public void FindsTheLegacySerialPinOne()
		{
			// libdof's PinOneAutoConfigurator looks for VID_0E8F&PID_9207 among the serial ports.
			var detected = DofDetection.Detect(new[] { DofDeviceInfo.Parse($"serial|COM7|USB Serial Device|usb|{0x0E8F}|{0x9207}|") });
			Assert.That(detected.Select(d => (d.Type, d.Device, d.DeviceRange)), Is.EqualTo(new[] { ("PinOne", -1, "11 and up") }));
		}

		[Test]
		public void TellsAnonymousBoardsApart()
		{
			// Two Pinscapes without serial numbers are two boards; a board's other interfaces are not.
			var detected = DofDetection.Detect(new[] {
				Pinscape(usage: 4, path: "a-joystick"),
				Pinscape(usage: 6, path: "a-keyboard"),
				Pinscape(usage: 4, path: "b-joystick"),
			});
			Assert.That(detected.Select(d => d.Info.Path), Is.EqualTo(new[] { "a-joystick", "b-joystick" }));

			// A Dude's Cab shows its outputs and its MX interface; libdof drives it through the first.
			detected = DofDetection.Detect(new[] {
				Hid(0x2E8A, 0x106F, "DudesCab Outputs", path: "outputs"),
				Hid(0x2E8A, 0x106F, "DudesCab Outputs MX", path: "mx"),
			});
			Assert.That(detected.Select(d => (d.Type, d.Info.Path)), Is.EqualTo(new[] { ("DudesCab", "outputs") }));
		}

		[Test]
		public void ExplainsWhatItMakesOfEachDevice()
		{
			// The same PinOne twice, with and without the IDs its port is found by, a built-in port, the board's game
			// controller, a Pinscape with its interfaces, an old one, two relay boards, and devices that only count.
			var devices = new[] {
				DofDeviceInfo.Parse($"serial|COM3|USB Serial Device (COM3)|usb|{0x0E8F}|{0x9207}|SERIAL1"),
				DofDeviceInfo.Parse("serial|COM5|USB Serial Device (COM5)|usb|-1|-1|"),
				DofDeviceInfo.Parse("serial|COM1|Communications Port (COM1)|native|-1|-1|"),
				DofDeviceInfo.Parse($"serial|COM9|USB-SERIAL CH340 (COM9)|usb|{0x1A86}|{0x7523}|"),
				Hid(0x0E8F, 0x9207, "PinOne", "Clev Soft", usagePage: 1, usage: 4, serial: "SERIAL1", iface: 2, path: "\\\\?\\hid#vid_0e8f&pid_9207&mi_02#a&2331e9c3"),
				Pinscape(usage: 4, serial: "A1", iface: 0),
				Pinscape(usage: 6, serial: "A1", iface: 1),
				Pinscape(usage: 4, serial: "B2", release: 7),
				Usb(0x1209, 0xEAEA),
				Usb(0x0403, 0x6001, "1.1"),
				Usb(0x0403, 0x6015, "1.3"),
				Hid(0x046D, 0xC52B, "Mouse"),
				Usb(0x046D, 0xC52B),
			};

			Assert.That(DofDetection.Count(devices), Is.EqualTo("4 serial ports, 5 HID interfaces, 4 USB devices"));
			Assert.That(DofDetection.Count(new DofDeviceInfo[0]), Is.EqualTo("0 serial ports, 0 HID interfaces, 0 USB devices"));
			Assert.That(DofDetection.Count(new[] { Usb(1, 2), Hid(1, 2), DofDeviceInfo.Parse("serial|COM1||native|-1|-1|") }), Is.EqualTo("1 serial port, 1 HID interface, 1 USB device"));

			var trail = DofDetection.Explain(devices);
			Assert.That(trail, Is.EqualTo(new[] {
				"hid 0E8F:9207 \"PinOne\" by \"Clev Soft\", usage 0001:0004, interface 2, release 0001: no board: a PinOne with these IDs is driven through its serial port",
				"hid 1209:EAEA \"Pinscape Controller\", usage 0001:0004, interface 0, release 0008: Pinscape, devices 51-66",
				"hid 1209:EAEA \"Pinscape Controller\", usage 0001:0006, interface 1, release 0008: no board: not the interface, model or firmware release DOF takes for a board",
				"hid 1209:EAEA \"Pinscape Controller\", usage 0001:0004, interface 0, release 0007: no board: not the interface, model or firmware release DOF takes for a board",
				"serial COM3, usb 0E8F:9207: PinOne, devices 11 and up",
				"serial COM5, usb, no USB IDs: no board: the system gives no USB IDs for this port, and a board on a serial port is found by them (a PinOne by 0E8F:9207)",
				"serial COM1, native, no USB IDs: no board: not a USB port",
				"serial COM9, usb 1A86:7523: no board: not the IDs of a board that is found by its serial port (a PinOne has 0E8F:9207)",
				"usb 1209:EAEA, bus 1 port 1.2: no board: not a model that is found by its USB IDs alone",
				"usb 0403:6001, bus 1 port 1.1: FT245RBitbangController, device 40",
				"usb 0403:6015, bus 1 port 1.3: no board: not a model that is found by its USB IDs alone",
			}));
			// what the list of boards has is what the trail says is one
			Assert.That(DofDetection.Detect(devices).Select(d => d.Type), Is.EqualTo(new[] { "Pinscape", "PinOne", "FT245RBitbangController" }));
			Assert.That(string.Join("\n", trail), Does.Not.Contain("SERIAL1").And.Not.Contain("2331e9c3").And.Not.Contain("A1"));
			Assert.That(DofDetection.Explain(new DofDeviceInfo[0]), Is.Empty);
			// a device that is no board maker's has no name to say
			Assert.That(DofDetection.Label(Hid(0x046D, 0xC52B, "Jane's mouse", usagePage: 1, usage: 2)), Is.EqualTo("hid 046D:C52B, usage 0001:0002, interface 0, release 0001"));
		}

		[Test]
		public void LeavesTheSerialNumberOutOfAPortsDescription()
		{
			// On Linux the port's description ends with the device's serial number.
			var board = DofDeviceInfo.Parse($"serial|/dev/ttyACM0|PinOne - CS0012345|usb|{0x0E8F}|{0x9207}|CS0012345");
			var adapter = DofDeviceInfo.Parse($"serial|/dev/ttyUSB0|FT232R USB UART - A50285BI|usb|{0x0403}|{0x6001}|A50285BI");
			var windows = DofDeviceInfo.Parse($"serial|COM3|USB Serial Device (COM3)|usb|{0x0E8F}|{0x9207}|CS0012345");
			var plain = DofDeviceInfo.Parse("serial|COM1|Communications Port (COM1)|native|-1|-1|");
			Assert.That(board.DescriptionWithoutSerial, Is.EqualTo("PinOne"));
			Assert.That(adapter.DescriptionWithoutSerial, Is.EqualTo("FT232R USB UART"));
			Assert.That(windows.DescriptionWithoutSerial, Is.EqualTo("USB Serial Device (COM3)"));
			Assert.That(plain.DescriptionWithoutSerial, Is.EqualTo("Communications Port (COM1)"));

			var said = string.Join("\n", DofDetection.Explain(new[] { board, adapter })) + "\n" + string.Join("\n", DofDetection.Detect(new[] { board, adapter }).Select(d => d.ToString()));
			Assert.That(said, Does.Contain("serial /dev/ttyACM0, usb 0E8F:9207: PinOne, devices 11 and up").And.Contain("PinOne devices 11 and up: serial /dev/ttyACM0 (PinOne)"));
			Assert.That(said, Does.Not.Contain("CS0012345").And.Not.Contain("A50285BI"));

			// a description that had no room for the whole serial number ends with its beginning
			var cut = DofDeviceInfo.Parse($"serial|/dev/ttyUSB1|A long product name - A502|usb|{0x0403}|{0x6001}|A50285BI");
			Assert.That(cut.DescriptionWithoutSerial, Is.EqualTo("A long product name"));
			Assert.That(DofDeviceInfo.Parse("serial|COM4|Standard Serial over Bluetooth link - (COM4)|bluetooth|-1|-1|").DescriptionWithoutSerial,
				Is.EqualTo("Standard Serial over Bluetooth link - (COM4)"), "nothing to leave out without a serial number");
		}

		[TestCase("COM3", "COM3")]
		[TestCase("com12", "COM12")]
		[TestCase("/dev/ttyACM0", "/dev/ttyACM0")]
		[TestCase("/dev/ttyUSB11", "/dev/ttyUSB11")]
		[TestCase("/dev/ttyS0", "/dev/ttyS0")]
		[TestCase("/dev/rfcomm0", "/dev/rfcomm0")]
		[TestCase("/dev/cu.usbserial-A50285BI", "/dev/cu.usbserial<id withheld>")]
		[TestCase("/dev/tty.usbmodemCS00123451", "/dev/tty.usbmodem<id withheld>")]
		[TestCase("/dev/cu.usbmodem", "/dev/cu.usbmodem")]
		[TestCase("/dev/cu.JanesHeadphones", "/dev/cu.<name withheld>")]
		[TestCase("/dev/serial/by-id/usb-FTDI_FT232R_USB_UART_A50285BI-if00-port0", "<port name withheld>")]
		[TestCase("/dev/ttyJane-1", "/dev/tty<name withheld>")]
		[TestCase("/dev/ttyJane1", "/dev/tty<name withheld>")]
		[TestCase("/dev/ttyAMA0", "/dev/ttyAMA0")]
		[TestCase("\\\\.\\COM15", "<port name withheld>")]
		[TestCase("", "")]
		[TestCase(null, "")]
		public void NamesAPortWithoutWhatTellsItsDeviceFromAnother(string port, string label)
		{
			Assert.That(DofDeviceInfo.PortLabel(port), Is.EqualTo(label));
		}

		[Test]
		public void SaysNoNameItsOwnerMayHaveGiven()
		{
			// a Bluetooth serial port is described by its device's name on macOS, and a Bluetooth controller's product
			// string is the name its owner gave it: one that is only here for a word in it is said with that word
			var link = DofDeviceInfo.Parse("serial|/dev/cu.JanesHeadphones|JanesHeadphones|bluetooth|-1|-1|");
			var pad = Hid(0x054C, 0x05C4, "Jane's PinOne pad", "Jane", usagePage: 1, usage: 5);
			var pico = Hid(0x2E8A, 0x1234, "PinscapePico", usagePage: 6, usage: 0);
			Assert.That(DofDetection.Explain(new[] { link, pad, pico }), Is.EqualTo(new[] {
				"hid 054C:05C4 named with \"pinone\", usage 0001:0005, interface 0, release 0001: no board: not the interface, model or firmware release DOF takes for a board",
				"hid 2E8A:1234 named with \"pinscape\", usage 0006:0000, interface 0, release 0001: PinscapePico, devices 120 and up",
				"serial /dev/cu.<name withheld>, bluetooth, no USB IDs: no board: not a USB port",
			}));
		}

		[Test]
		public void KeepsAPortsSerialNumberOutOfItsName()
		{
			var mac = DofDeviceInfo.Parse($"serial|/dev/cu.usbserial-A50285BI|FT232R USB UART|usb|{0x0403}|{0x6001}|A50285BI");
			var board = DofDeviceInfo.Parse($"serial|/dev/cu.usbmodemCS00123451|PinOne|usb|{0x0E8F}|{0x9207}|CS0012345");
			var said = string.Join("\n", DofDetection.Explain(new[] { mac, board })) + "\n" + string.Join("\n", DofDetection.Detect(new[] { mac, board }).Select(d => d.ToString()));
			Assert.That(said, Does.Contain("serial /dev/cu.usbmodem<id withheld>, usb 0E8F:9207: PinOne, devices 11 and up"));
			Assert.That(said, Does.Not.Contain("A50285BI").And.Not.Contain("CS0012345"));
		}

		[Test]
		public void ExplainsABoardOnceAndCutsALongList()
		{
			// hidapi lists a board's interface twice where the system does; the list of boards has it once
			var twice = DofDetection.Explain(new[] { Pinscape(usage: 4, serial: "A1", path: "a"), Pinscape(usage: 4, serial: "A1", path: "b") });
			Assert.That(twice.Select(l => l.Substring(l.LastIndexOf(": ") + 2)), Is.EqualTo(new[] { "Pinscape, devices 51-66", "the Pinscape above again" }));

			var ports = Enumerable.Range(1, DofDetection.MaxTrailLines + 5).Select(i => DofDeviceInfo.Parse($"serial|COM{i}|Port|native|-1|-1|"));
			var trail = DofDetection.Explain(ports);
			Assert.That(trail, Has.Count.EqualTo(DofDetection.MaxTrailLines + 1));
			Assert.That(trail.Last(), Is.EqualTo("and 5 more"));
		}

		[Test]
		public void IgnoresSerialPortsAndUnknownDevices()
		{
			var serial = DofDeviceInfo.Parse("serial|COM3|USB Serial|usb|1027|24577|X1");
			Assert.That(serial.Kind, Is.EqualTo(DofDeviceKind.Serial));
			Assert.That(DofDetection.Detect(new[] { serial, Hid(0x1234, 0x5678) }), Is.Empty);
			Assert.That(DofDeviceInfo.Parse("bogus|1"), Is.Null);
		}
	}
}
