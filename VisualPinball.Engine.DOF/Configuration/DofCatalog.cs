// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace VisualPinball.Engine.DOF.Configuration
{
	/// <summary>One ini device of a configuration.</summary>
	public sealed class DofCatalogDevice
	{
		/// <summary>The N of directoutputconfigN.ini.</summary>
		public int Number { get; }
		public string FileName { get; }
		/// <summary>Port names from the ini header (index 0 is port 1); empty if the file has none.</summary>
		public IReadOnlyList<string> Ports { get; }
		/// <summary>The ROM names of its rows, in file order.</summary>
		public IReadOnlyList<string> Roms { get; }
		/// <summary>The ports (from 1) where an RGB toy starts, which takes it and the next two; see <see cref="DofIniFile.RgbPorts"/>.</summary>
		public IReadOnlyList<int> RgbPorts { get; }
		/// <summary>How many ports the file uses: the header's, or as far as a row reaches when that is further.</summary>
		public int PortCount { get; }

		internal DofCatalogDevice(int number, string fileName, IReadOnlyList<string> ports, IReadOnlyList<string> roms,
			IReadOnlyList<int> rgbPorts = null, int portExtent = 0)
		{
			Number = number;
			FileName = fileName;
			Ports = ports;
			Roms = roms;
			RgbPorts = rgbPorts ?? Array.Empty<int>();
			PortCount = Math.Max(ports.Count, portExtent);
		}
	}

	/// <summary>An output controller of the cabinet file.</summary>
	public sealed class DofCatalogController
	{
		/// <summary>The XML element name, such as <c>LedWiz</c> or <c>TeensyStripController</c>.</summary>
		public string Type { get; }
		/// <summary>The name libdof gives it (<see cref="DofXml.ControllerName"/>), or the type when it names it itself.</summary>
		public string Name { get; }
		/// <summary>Whether the cabinet names it; otherwise libdof names it after its number or type.</summary>
		public bool Named { get; }
		/// <summary>
		/// The serial port the controller names (<c>ComPort</c> for PinControl and PinOne, <c>ComPortName</c> for the
		/// Teensy and Wemos strip controllers), or null.
		/// </summary>
		public string SerialPort { get; }
		/// <summary>
		/// Whether it connects over a serial port, with or without one named yet: a type that has one, unless it says it uses
		/// another transport (a PinOne on <c>HID</c>).
		/// </summary>
		public bool UsesSerialPort { get; }

		internal DofCatalogController(string type, string name, string serialPort, bool usesSerialPort = false)
		{
			Type = type;
			Named = name != null;
			Name = name ?? type;
			SerialPort = serialPort;
			UsesSerialPort = usesSerialPort || serialPort != null;
		}
	}

	/// <summary>What a revision contains, for the settings UI and the per-game bindings.</summary>
	public sealed class DofCatalog
	{
		public DofRevision Revision { get; }
		public IReadOnlyList<DofCatalogDevice> Devices { get; }
		/// <summary>
		/// The table rows libdof uses, with their device, in file order per device: what libdof read when the revision
		/// was imported (it skips a device file without colours, for one), or VPE's reading of the ini files when the
		/// import was not checked by libdof (<see cref="RowsFromLibdof"/>).
		/// </summary>
		public IReadOnlyList<DofRomRow> Rows { get; }
		/// <summary>Whether <see cref="Rows"/> are libdof's reading of the ini files.</summary>
		public bool RowsFromLibdof { get; }
		/// <summary><c>tablemappings.xml</c>: table name to ROM name.</summary>
		public IReadOnlyList<KeyValuePair<string, string>> TableMappings { get; }
		/// <summary>
		/// The table XML configs the configuration contains, by name. An inventory only: the player loads none of them
		/// (see <see cref="DofGlobalConfig"/>).
		/// </summary>
		public IReadOnlyList<string> TableConfigs { get; }
		public IReadOnlyList<DofCatalogController> Controllers { get; }

		/// <summary>
		/// Whether the configuration has a cabinet file, which may list no controllers: a root named <c>Cabinet</c> as written,
		/// since libdof finds no cabinet under a prefixed root.
		/// </summary>
		public bool HasCabinet { get; private set; }

		/// <summary>
		/// The highest output the cabinet file's LedWiz equivalents map, by the ini device they stand for: DOF can drive those
		/// outputs even where no ini row puts anything on them.
		/// </summary>
		public IReadOnlyDictionary<int, int> CabinetOutputs { get; private set; } = new Dictionary<int, int>();

		/// <summary>
		/// The highest output a cabinet file's LedWiz equivalent counts for: larger numbers are no controller's, and would
		/// size a board beyond anything shown. The native output map has the same limit.
		/// </summary>
		public const int MaxCabinetOutput = 4096;

		/// <summary>
		/// Serial ports the cabinet file names: a game leases them before DOF opens them. libdof's auto-configurators
		/// can still probe other ports (PinOne's falls back to probing every port); the native layer has no allowlist.
		/// </summary>
		public IReadOnlyList<string> SerialPorts => Controllers.Where(c => c.SerialPort != null).Select(c => c.SerialPort)
			.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

		private DofCatalog(DofRevision revision, IReadOnlyList<DofCatalogDevice> devices, IReadOnlyList<DofRomRow> rows, bool rowsFromLibdof,
			IReadOnlyList<KeyValuePair<string, string>> mappings, IReadOnlyList<string> tableConfigs, IReadOnlyList<DofCatalogController> controllers)
		{
			Revision = revision;
			Devices = devices;
			Rows = rows;
			RowsFromLibdof = rowsFromLibdof;
			TableMappings = mappings;
			TableConfigs = tableConfigs;
			Controllers = controllers;
		}

		/// <summary>
		/// Reads the catalog of a revision. Uses no native code: the rows are those libdof read at the import, or VPE's
		/// reading of the ini files.
		/// </summary>
		public static DofCatalog Load(DofRevision revision)
		{
			var devices = new List<DofCatalogDevice>();
			var cabinetControllers = new List<DofCatalogController>();
			var hasCabinet = false;
			var cabinetOutputs = new Dictionary<int, int>();
			var cabinetDevices = new SortedSet<int>();
			var mappings = new List<KeyValuePair<string, string>>();
			var legacy = new List<DofIniFile>();
			var current = new List<DofIniFile>();
			foreach (var path in Directory.GetFiles(revision.ConfigDir).OrderBy(p => p, StringComparer.OrdinalIgnoreCase)) {
				var name = Path.GetFileName(path);
				if (DofIniFile.IsIniName(name)) {
					if (DofIniFile.DeviceOf(name, out var isLegacy) >= 0) {
						(isLegacy ? legacy : current).Add(DofIniFile.Load(path));
					}
					continue;
				}
				if (!name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || name.Equals(DofGlobalConfig.FileName, StringComparison.OrdinalIgnoreCase)) {
					continue;
				}
				var xml = DofXml.Load(path);
				switch (DofXml.KindOf(xml)) {
					case DofXmlKind.Cabinet:
						hasCabinet |= DofXml.LiteralName(xml.Root) == "Cabinet";
						// The elements as libdof finds them, by the names as written: a default namespace changes nothing.
						foreach (var controller in CabinetControllers(xml)) {
							var type = DofXml.LiteralName(controller);
							var portElement = DofXml.SerialPortElement(type);
							var serial = portElement != null && !(type == "PinOne" && DofXml.Value(controller, portElement) == "HID");
							cabinetControllers.Add(new DofCatalogController(type, DofXml.ControllerName(controller), DofXml.SerialPortOf(controller), serial));
						}
						foreach (var (device, output) in LedWizEquivalentOutputs(xml)) {
							cabinetOutputs[device] = Math.Max(output, cabinetOutputs.TryGetValue(device, out var known) ? known : 0);
						}
						cabinetDevices.UnionWith(CabinetDevices(xml));
						break;
					case DofXmlKind.TableMappings:
						foreach (var mapping in DofXml.Children(xml.Root, "Mapping")) {
							var table = DofXml.Value(mapping, "TableName");
							var rom = DofXml.Value(mapping, "RomName");
							if (!string.IsNullOrEmpty(table) && !string.IsNullOrEmpty(rom)) {
								mappings.Add(new KeyValuePair<string, string>(table, rom));
							}
						}
						break;
				}
			}
			// libdof reads ledcontrol files only without directoutputconfig files.
			var inis = current.Count > 0 ? current : legacy;
			var rows = new List<DofRomRow>();
			foreach (var ini in inis.OrderBy(i => i.Device)) {
				devices.Add(new DofCatalogDevice(ini.Device, ini.Name, ini.PortNames, ini.Roms, ini.RgbPorts, ini.PortExtent));
				rows.AddRange(ini.Roms.Select(r => new DofRomRow(ini.Device, r)));
			}
			// libdof lists the ini files in directory order, which differs between file systems; a stable sort by device
			// keeps the order within each device, which is the one libdof matches in.
			var effective = revision.ReadLibdofRows()?.OrderBy(r => r.Device).ToList();
			return new DofCatalog(revision, devices, effective ?? rows, effective != null, mappings, revision.TableConfigs, cabinetControllers) {
				HasCabinet = hasCabinet,
				CabinetOutputs = cabinetOutputs,
				CabinetDevicesWithoutIni = cabinetDevices.Where(d => devices.All(i => i.Number != d)).ToList(),
				LegacyInis = current.Count == 0 && legacy.Count > 0,
			};
		}

		/// <summary>
		/// The devices the cabinet file's LedWiz equivalents stand for that no ini file of the configuration is: no row puts
		/// anything on them, so their toys never fire.
		/// </summary>
		public IReadOnlyList<int> CabinetDevicesWithoutIni { get; private set; } = Array.Empty<int>();

		/// <summary>Whether the configuration's ini files are ledcontrol files, which libdof reads only without directoutputconfig ones.</summary>
		public bool LegacyInis { get; private set; }

		/// <summary>
		/// Why a device the cabinet file sets up drives nothing. Names the file of the configuration's kind: next to ledcontrol
		/// files a directoutputconfig file would make libdof ignore them all.
		/// </summary>
		public static string CabinetDeviceWithoutIni(int device, bool legacy)
			=> $"The cabinet file sets up device {device}, but no ini file is device {device} ({(legacy ? "ledcontrol" : "directoutputconfig")}{device}.ini), so no toy of device {device} fires.";

		/// <summary>The ini devices a cabinet file's LedWiz equivalents stand for, with outputs or without.</summary>
		internal static IReadOnlyList<int> CabinetDevices(System.Xml.Linq.XDocument xml)
		{
			if (xml.Root == null || DofXml.LiteralName(xml.Root) != "Cabinet") {
				return Array.Empty<int>();
			}
			return (DofXml.FirstChild(xml.Root, "Toys")?.Elements() ?? Enumerable.Empty<System.Xml.Linq.XElement>())
				.Where(t => DofXml.LiteralName(t) == "LedWizEquivalent")
				.Select(t => int.TryParse(DofXml.Value(t, "LedWizNumber"), out var device) ? device : -1)
				.Where(d => d >= 0)
				.Distinct()
				.OrderBy(d => d)
				.ToList();
		}

		/// <summary>The outputs a cabinet file's LedWiz equivalents map, each with the ini device it stands for.</summary>
		private static IEnumerable<(int Device, int Output)> LedWizEquivalentOutputs(System.Xml.Linq.XDocument xml)
		{
			if (xml.Root == null || DofXml.LiteralName(xml.Root) != "Cabinet") {
				yield break;
			}
			foreach (var toy in DofXml.FirstChild(xml.Root, "Toys")?.Elements() ?? Enumerable.Empty<System.Xml.Linq.XElement>()) {
				if (DofXml.LiteralName(toy) != "LedWizEquivalent" || !int.TryParse(DofXml.Value(toy, "LedWizNumber"), out var device)) {
					continue;
				}
				foreach (var output in DofXml.Children(DofXml.FirstChild(toy, "Outputs"), "LedWizEquivalentOutput")) {
					if (int.TryParse(DofXml.Value(output, "LedWizEquivalentOutputNumber"), out var number) && number > 0 && number <= MaxCabinetOutput) {
						yield return (device, number);
					}
				}
			}
		}

		/// <summary>
		/// The controller elements of a cabinet file, as libdof reads them: the children of the root's
		/// <c>OutputControllers</c>, when the root is <c>Cabinet</c> as written (a prefixed root is no cabinet to libdof).
		/// </summary>
		private static IEnumerable<System.Xml.Linq.XElement> CabinetControllers(System.Xml.Linq.XDocument xml)
			=> xml.Root == null || DofXml.LiteralName(xml.Root) != "Cabinet"
				? Enumerable.Empty<System.Xml.Linq.XElement>()
				: DofXml.FirstChild(xml.Root, "OutputControllers")?.Elements() ?? Enumerable.Empty<System.Xml.Linq.XElement>();

		/// <summary>The serial ports the cabinet file of a <c>directoutputconfig</c> folder names.</summary>
		internal static IReadOnlyList<string> SerialPortsOf(string configDir)
		{
			var ports = new List<string>();
			if (!Directory.Exists(configDir)) {
				return ports;
			}
			// Every extension's case, as in Load: outside Windows "*.xml" would not find Cabinet.XML, whose ports DOF opens.
			foreach (var path in Directory.GetFiles(configDir).OrderBy(p => p, StringComparer.OrdinalIgnoreCase)) {
				var name = Path.GetFileName(path);
				if (!name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || name.Equals(DofGlobalConfig.FileName, StringComparison.OrdinalIgnoreCase)) {
					continue;
				}
				var xml = DofXml.Load(path);
				if (DofXml.KindOf(xml) != DofXmlKind.Cabinet) {
					continue;
				}
				foreach (var controller in CabinetControllers(xml)) {
					var port = DofXml.SerialPortOf(controller);
					if (port != null && !ports.Contains(port, StringComparer.OrdinalIgnoreCase)) {
						ports.Add(port);
					}
				}
			}
			return ports;
		}

		/// <summary>The rows libdof uses for a ROM, one per device at most.</summary>
		public IReadOnlyList<DofRomRow> Match(string rom) => DofRomMatcher.Match(Rows, rom);

		/// <summary>
		/// Rows that match the ROM but that libdof does not use, because another device matched it more closely.
		/// </summary>
		public IReadOnlyList<DofRomRow> Shadowed(string rom)
		{
			var matched = Match(rom);
			return DofRomMatcher.Candidates(Rows, rom).Where(r => matched.All(m => m.Device != r.Device)).ToList();
		}
	}
}
