// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: GPL-3.0-or-later

namespace VisualPinball.Engine.DOF
{
	public enum DofDeviceKind
	{
		Hid,
		Usb,
		Serial,
	}

	/// <summary>
	/// A connected device as the operating system describes it, from <see cref="DofLibrary.EnumerateDevices"/>. Fields
	/// a kind does not have are -1 or empty.
	/// </summary>
	public sealed class DofDeviceInfo
	{
		public DofDeviceKind Kind { get; private set; }
		/// <summary>USB vendor ID, or -1 (a serial port that is not on USB).</summary>
		public int VendorId { get; private set; } = -1;
		/// <summary>USB product ID, or -1.</summary>
		public int ProductId { get; private set; } = -1;
		/// <summary>HID usage page.</summary>
		public int UsagePage { get; private set; } = -1;
		/// <summary>HID usage.</summary>
		public int Usage { get; private set; } = -1;
		/// <summary>HID interface number, -1 when the platform does not report it.</summary>
		public int Interface { get; private set; } = -1;
		/// <summary>HID device release number (bcdDevice).</summary>
		public int Release { get; private set; } = -1;
		/// <summary>USB bus and address.</summary>
		public int Bus { get; private set; } = -1;
		public int Address { get; private set; } = -1;
		/// <summary>USB port numbers from the root hub, such as "1.4".</summary>
		public string PortPath { get; private set; } = string.Empty;
		public string Manufacturer { get; private set; } = string.Empty;
		public string Product { get; private set; } = string.Empty;
		public string SerialNumber { get; private set; } = string.Empty;
		/// <summary>The HID device path, or the serial port name (COM3, /dev/ttyACM0).</summary>
		public string Path { get; private set; } = string.Empty;
		/// <summary>Serial port description. On Linux it ends with the device's serial number: <see cref="DescriptionWithoutSerial"/> for a log or a report.</summary>
		public string Description { get; private set; } = string.Empty;

		/// <summary>
		/// The serial port description without the device's serial number, which libserialport adds to it on Linux
		/// ("FT232R USB UART - A50285BI"): what a log or a report says, since it tells no device from another of its model.
		/// </summary>
		public string DescriptionWithoutSerial
		{
			get {
				var serial = SerialNumber.Trim();
				if (serial.Length == 0) {
					return Description;
				}
				var text = Description;
				for (var at = text.IndexOf(serial, System.StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(serial, System.StringComparison.OrdinalIgnoreCase)) {
					text = text.Remove(at, serial.Length);
				}
				// a description that had no room for all of it ends with its beginning
				var dash = text.LastIndexOf(" - ", System.StringComparison.Ordinal);
				if (dash >= 0 && serial.StartsWith(text.Substring(dash + 3).Trim(), System.StringComparison.OrdinalIgnoreCase)) {
					text = text.Substring(0, dash);
				}
				return text.TrimEnd(' ', '-');
			}
		}

		/// <summary>
		/// A serial port's name as a log or a report says it: "COM3" and "/dev/ttyACM0" as they are, and a name that is
		/// made of what tells one device from another without it. macOS names a USB port after the device's serial number
		/// ("/dev/cu.usbserial-A50285BI") and a Bluetooth port after the device's name, and a Linux user may give a
		/// "/dev/serial/by-id/..." path, which has the serial number too.
		/// </summary>
		public static string PortLabel(string port)
		{
			port = (port ?? string.Empty).Trim();
			if (port.Length == 0) {
				return string.Empty;
			}
			if (IsNamedAndNumbered(port, "COM", 0)) {
				return port.ToUpperInvariant();
			}
			const string dev = "/dev/";
			if (!port.StartsWith(dev, System.StringComparison.Ordinal) || port.IndexOf('/', dev.Length) >= 0) {
				return "<port name withheld>";
			}
			var name = port.Substring(dev.Length);
			if (name.StartsWith("rfcomm", System.StringComparison.Ordinal) && IsNamedAndNumbered(name, "rfcomm", 0)) {
				return port;
			}
			if (name.StartsWith("tty", System.StringComparison.Ordinal) && name.IndexOf('.') < 0) {
				// the kernel's names, ttyS0, ttyACM0, ttyUSB1: not one a udev rule of the owner's gives
				foreach (var kernel in KernelPorts) {
					if (IsNamedAndNumbered(name, kernel, 0)) {
						return port;
					}
				}
				return dev + "tty<name withheld>";
			}
			foreach (var prefix in new[] { "cu.", "tty." }) {
				if (name.StartsWith(prefix, System.StringComparison.Ordinal)) {
					var rest = name.Substring(prefix.Length);
					foreach (var kind in new[] { "usbserial", "usbmodem", "wchusbserial", "SLAB_USBtoUART" }) {
						if (rest.StartsWith(kind, System.StringComparison.OrdinalIgnoreCase)) {
							return dev + prefix + kind + (rest.Length > kind.Length ? "<id withheld>" : "");
						}
					}
					return dev + prefix + "<name withheld>";
				}
			}
			return "<port name withheld>";
		}

		private static readonly string[] KernelPorts = { "ttyS", "ttyUSB", "ttyACM", "ttyAMA", "ttyTHS", "ttyO", "ttymxc", "ttyGS", "ttyXRUSB" };

		private static bool IsNamedAndNumbered(string text, string name, int start)
		{
			if (text.Length <= start + name.Length || string.Compare(text, start, name, 0, name.Length, name == "COM" ? System.StringComparison.OrdinalIgnoreCase : System.StringComparison.Ordinal) != 0) {
				return false;
			}
			for (var i = start + name.Length; i < text.Length; i++) {
				if (!char.IsDigit(text[i])) {
					return false;
				}
			}
			return true;
		}
		/// <summary>Serial port transport: "usb", "bluetooth" or "native".</summary>
		public string Transport { get; private set; } = string.Empty;

		public override string ToString()
		{
			switch (Kind) {
				case DofDeviceKind.Serial: return $"serial {PortLabel(Path)} ({DescriptionWithoutSerial})";
				case DofDeviceKind.Usb: return $"usb {VendorId:X4}:{ProductId:X4} bus {Bus} port {PortPath}";
				default: return $"hid {VendorId:X4}:{ProductId:X4} {Product} (usage {UsagePage:X4}:{Usage:X4}, interface {Interface})";
			}
		}

		internal static DofDeviceInfo Parse(string line)
		{
			var f = line.Split('|');
			switch (f[0]) {
				case "hid" when f.Length >= 11:
					return new DofDeviceInfo {
						Kind = DofDeviceKind.Hid,
						VendorId = Int(f[1]),
						ProductId = Int(f[2]),
						UsagePage = Int(f[3]),
						Usage = Int(f[4]),
						Interface = Int(f[5]),
						Release = Int(f[6]),
						Manufacturer = f[7],
						Product = f[8],
						SerialNumber = f[9],
						Path = f[10],
					};
				case "usb" when f.Length >= 6:
					return new DofDeviceInfo {
						Kind = DofDeviceKind.Usb,
						VendorId = Int(f[1]),
						ProductId = Int(f[2]),
						Bus = Int(f[3]),
						Address = Int(f[4]),
						PortPath = f[5],
					};
				case "serial" when f.Length >= 7:
					return new DofDeviceInfo {
						Kind = DofDeviceKind.Serial,
						Path = f[1],
						Description = f[2],
						Transport = f[3],
						VendorId = Int(f[4]),
						ProductId = Int(f[5]),
						SerialNumber = f[6],
					};
				default:
					return null;
			}
		}

		private static int Int(string value) => int.TryParse(value, out var result) ? result : -1;
	}
}
