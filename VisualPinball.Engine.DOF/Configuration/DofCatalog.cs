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
		/// <summary>The ports (from 1) where an RGB toy starts, which takes it and the next two; see <see cref="DofIniFile.RgbPorts"/>, and
		/// those of the cabinet's strips.</summary>
		public IReadOnlyList<int> RgbPorts { get; }
		/// <summary>How many ports the file uses: the header's, or as far as a row reaches when that is further.</summary>
		public int PortCount { get; }
		/// <summary>The colours the file defines, which its settings name.</summary>
		public IReadOnlyList<DofColor> Colors { get; }
		/// <summary>Whether libdof loads the file: it skips one without colours or without rows.</summary>
		public bool Loaded { get; }

		internal DofCatalogDevice(int number, string fileName, IReadOnlyList<string> ports, IReadOnlyList<string> roms,
			IReadOnlyList<int> rgbPorts = null, int portExtent = 0, IReadOnlyList<DofColor> colors = null, bool loaded = true)
		{
			Loaded = loaded;
			Colors = colors ?? Array.Empty<DofColor>();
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
		/// <summary>
		/// The number libdof tells the boards of its type apart by (the <c>Number</c> element, or the <c>Id</c> attribute of a Pac
		/// board), as the file gives it; 0 when it doesn't.
		/// </summary>
		public int Number { get; }
		/// <summary>Whether a toy of the cabinet file uses one of its outputs.</summary>
		public bool UsedByToys { get; }
		/// <summary>
		/// Whether DOF sets it up, and connects it to the ini file of its number, once VPE leaves the boards to DOF (see
		/// <see cref="DofImporter.LeaveBoardsToDof"/>): a board DOF sets up itself that no toy of the cabinet file uses, other
		/// than the LedWiz equivalent DOF would add itself.
		/// </summary>
		public bool LeftToDof { get; }
		/// <summary>
		/// Whether VPE connects it to the ini file of its device where nothing does, as DOF's own setup would (see
		/// <see cref="DofImporter.Connectable"/>): on an import, and when the user lets DOF set up the boards.
		/// </summary>
		public bool Connectable { get; }
		/// <summary>The ini device DOF fires it through when it is connected (<see cref="Connectable"/>); 0 for none.</summary>
		public int Device { get; }

		internal DofCatalogController(string type, string name, string serialPort, bool usesSerialPort = false, int number = 0, bool usedByToys = false, bool leftToDof = false,
			bool connectable = false, int device = 0)
		{
			Type = type;
			Number = number;
			UsedByToys = usedByToys;
			LeftToDof = leftToDof;
			Connectable = connectable;
			Device = device;
			Named = name != null;
			Name = name ?? type;
			SerialPort = serialPort;
			UsesSerialPort = usesSerialPort || serialPort != null;
		}
	}

	/// <summary>An LED strip or matrix of the cabinet file, which an output of a LedWiz equivalent names.</summary>
	public sealed class DofCatalogStrip
	{
		/// <summary>Its name, which the LedWiz equivalent's output names.</summary>
		public string Name { get; }
		/// <summary>How many LEDs it has across; 0 when the file doesn't say.</summary>
		public int Width { get; }
		/// <summary>How many LEDs it has down; 0 when the file doesn't say.</summary>
		public int Height { get; }
		/// <summary>How its LEDs run, such as <c>TopDownLeftRight</c>, as written; empty when the file doesn't say.</summary>
		public string Arrangement { get; }

		internal DofCatalogStrip(string name, int width, int height, string arrangement)
		{
			Name = name;
			Width = width;
			Height = height;
			Arrangement = arrangement ?? "";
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

		/// <summary>The name of the cabinet file, such as <c>Cabinet.xml</c>, or null without one.</summary>
		public string CabinetFile { get; private set; }

		/// <summary>
		/// The highest output the cabinet file's LedWiz equivalents map, by the ini device they stand for: DOF can drive those
		/// outputs even where no ini row puts anything on them.
		/// </summary>
		public IReadOnlyDictionary<int, int> CabinetOutputs { get; private set; } = new Dictionary<int, int>();

		/// <summary>
		/// The LED strips and matrices the cabinet file's LedWiz equivalents put on their outputs, by ini device and output: a
		/// setting on that port lights an area of it.
		/// </summary>
		public IReadOnlyDictionary<(int Device, int Port), DofCatalogStrip> CabinetStrips { get; private set; } = new Dictionary<(int, int), DofCatalogStrip>();

		/// <summary>The toys the cabinet file names, by their type and their name as libdof reads them, in the file's order.</summary>
		public IReadOnlyList<DofToy> CabinetToys { get; private set; } = Array.Empty<DofToy>();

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
			string cabinetFile = null;
			var cabinetOutputs = new Dictionary<int, int>();
			var cabinetStrips = new Dictionary<(int, int), DofCatalogStrip>();
			var cabinetToys = new List<DofToy>();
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
						if (DofXml.LiteralName(xml.Root) == "Cabinet") {
							hasCabinet = true;
							cabinetFile ??= name;
						}
						// The elements as libdof finds them, by the names as written: a default namespace changes nothing.
						var toyOutputs = xml.Root == null ? new List<string>() : DofXml.ToyOutputs(xml.Root).Select(o => o.Output).ToList();
						var boardNames = CabinetControllers(xml).Select(DofXml.BoardName).ToList();
						// each output by the board libdof finds it on
						var usedBoards = new HashSet<string>(toyOutputs.Select(o => DofXml.OutputBoard(o, boardNames)).Where(b => b != null), StringComparer.Ordinal);
						foreach (var controller in CabinetControllers(xml)) {
							var type = DofXml.LiteralName(controller);
							var portElement = DofXml.SerialPortElement(type);
							var serial = portElement != null && !(type == "PinOne" && DofXml.Value(controller, portElement) == "HID");
							var number = DofXml.BoardNumber(controller);
							var board = DofXml.BoardName(controller);
							var used = usedBoards.Contains(board);
							cabinetControllers.Add(new DofCatalogController(type, DofXml.ControllerName(controller), DofXml.SerialPortOf(controller), serial, Math.Max(number, 0),
								used, DofImporter.LeftToDof(controller, xml.Root, out _), DofImporter.Connectable(controller, xml.Root), DofImporter.DeviceOf(controller)));
						}
						foreach (var (device, output) in LedWizEquivalentOutputs(xml)) {
							cabinetOutputs[device] = Math.Max(output, cabinetOutputs.TryGetValue(device, out var known) ? known : 0);
						}
						cabinetDevices.UnionWith(CabinetDevices(xml));
						foreach (var pair in Strips(xml)) {
							cabinetStrips[pair.Key] = pair.Value;
						}
						cabinetToys.AddRange(Toys(xml));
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
				// a strip of the cabinet takes three outputs like an RGB toy, also where the configuration lights nothing on it yet, and
				// is named as the cabinet names it where the configuration doesn't: where the configuration leaves its green and blue
				// free, as libdof takes an RGB toy (see DofIniFile.RgbPorts), and no RGB toy of it overlaps
				var rgbPorts = new SortedSet<int>(ini.RgbPorts);
				var names = ini.PortNames.ToList();
				var extent = ini.PortExtent;
				foreach (var pair in cabinetStrips.Where(s => s.Key.Item1 == ini.Device).OrderBy(s => s.Key.Item2)) {
					var port = pair.Key.Item2;
					if (!rgbPorts.Contains(port) && (ini.PortInUse(port + 1) || ini.PortInUse(port + 2) || rgbPorts.Any(p => System.Math.Abs(p - port) <= 2))) {
						continue;
					}
					rgbPorts.Add(port);
					while (names.Count < port) names.Add("");
					if (string.IsNullOrWhiteSpace(names[port - 1])) names[port - 1] = pair.Value.Name;
					extent = Math.Max(extent, port + 2);
				}
				devices.Add(new DofCatalogDevice(ini.Device, ini.Name, names, ini.Roms, rgbPorts.ToList(), extent, ini.Colors, ini.HasColorSection && ini.HasConfigRows));
				rows.AddRange(ini.Roms.Select(r => new DofRomRow(ini.Device, r)));
			}
			// libdof lists the ini files in directory order, which differs between file systems; a stable sort by device
			// keeps the order within each device, which is the one libdof matches in.
			var effective = revision.ReadLibdofRows()?.OrderBy(r => r.Device).ToList();
			return new DofCatalog(revision, devices, effective ?? rows, effective != null, mappings, revision.TableConfigs, cabinetControllers) {
				HasCabinet = hasCabinet,
				CabinetFile = cabinetFile,
				CabinetOutputs = cabinetOutputs,
				CabinetStrips = cabinetStrips,
				CabinetToys = cabinetToys,
				EquivalentDevices = cabinetDevices.ToList(),
				CabinetDevicesWithoutIni = cabinetDevices.Where(d => devices.All(i => i.Number != d)).ToList(),
				LegacyInis = current.Count == 0 && legacy.Count > 0,
			};
		}

		/// <summary>The devices the cabinet file's LedWiz equivalents stand for, which DOF fires the ini files of those numbers through.</summary>
		public IReadOnlyList<int> EquivalentDevices { get; private set; } = Array.Empty<int>();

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
		public static string CabinetDeviceWithoutIni(int device, bool legacy, string cabinetFile)
			=> $"{cabinetFile ?? "Cabinet.xml"} sets up device {device}, but no ini file is device {device} ({(legacy ? "ledcontrol" : "directoutputconfig")}{device}.ini), so no toy of device {device} fires.";

		/// <summary>The ini devices a cabinet file's LedWiz equivalents stand for, with outputs or without.</summary>
		internal static IReadOnlyList<int> CabinetDevices(System.Xml.Linq.XDocument xml)
		{
			if (xml.Root == null || DofXml.LiteralName(xml.Root) != "Cabinet") {
				return Array.Empty<int>();
			}
			return (DofXml.FirstChild(xml.Root, "Toys")?.Elements() ?? Enumerable.Empty<System.Xml.Linq.XElement>())
				.Where(t => DofXml.LiteralName(t) == "LedWizEquivalent" && DofXml.LoadsEquivalent(t))
				// as libdof reads it: the first text, by std::stoi
				.Select(DofXml.EquivalentDevice)
				.Where(d => d >= 0)
				.Distinct()
				.OrderBy(d => d)
				.ToList();
		}

		/// <summary>The LED strips of a cabinet file, by the LedWiz equivalent outputs that name them.</summary>
		/// <summary>The named toys of a cabinet file, as libdof reads their names: up to a comment.</summary>
		internal static IEnumerable<DofToy> Toys(System.Xml.Linq.XDocument xml)
		{
			if (xml.Root == null || DofXml.LiteralName(xml.Root) != "Cabinet") {
				yield break;
			}
			foreach (var toy in DofXml.FirstChild(xml.Root, "Toys")?.Elements() ?? Enumerable.Empty<System.Xml.Linq.XElement>()) {
				var name = DofXml.Text(DofXml.FirstChild(toy, "Name"));
				if (!string.IsNullOrEmpty(name)) {
					yield return new DofToy(DofXml.LiteralName(toy), name);
				}
			}
		}

		internal static IReadOnlyDictionary<(int Device, int Port), DofCatalogStrip> Strips(System.Xml.Linq.XDocument xml)
		{
			var result = new Dictionary<(int, int), DofCatalogStrip>();
			if (xml.Root == null || DofXml.LiteralName(xml.Root) != "Cabinet") {
				return result;
			}
			var toys = DofXml.FirstChild(xml.Root, "Toys")?.Elements().ToList() ?? new List<System.Xml.Linq.XElement>();
			// by the name as written, as libdof tells its toys apart
			var strips = new Dictionary<string, DofCatalogStrip>(StringComparer.Ordinal);
			foreach (var toy in toys.Where(t => DofXml.LiteralName(t) == "LedStrip")) {
				// read as the outputs naming it are, up to a comment, and compared as written
				var name = DofXml.Text(DofXml.FirstChild(toy, "Name"));
				if (string.IsNullOrEmpty(name) || strips.ContainsKey(name)) {
					continue;
				}
				int.TryParse(DofXml.Value(toy, "Width"), out var width);
				int.TryParse(DofXml.Value(toy, "Height"), out var height);
				strips[name] = new DofCatalogStrip(name, Math.Max(0, width), Math.Max(0, height), DofXml.Value(toy, "LedStripArrangement")?.Trim());
			}
			foreach (var (device, number, output) in EquivalentOutputs(toys)) {
				// the name as libdof reads it, up to a comment
				if (strips.TryGetValue(DofXml.Text(DofXml.FirstChild(output, "OutputName")) ?? "", out var strip)) {
					result[(device, number)] = strip;
				}
			}
			return result;
		}

		/// <summary>The outputs a cabinet file's LedWiz equivalents map, each with the ini device it stands for.</summary>
		private static IEnumerable<(int Device, int Output)> LedWizEquivalentOutputs(System.Xml.Linq.XDocument xml)
		{
			if (xml.Root == null || DofXml.LiteralName(xml.Root) != "Cabinet") {
				yield break;
			}
			foreach (var (device, number, _) in EquivalentOutputs(DofXml.FirstChild(xml.Root, "Toys")?.Elements() ?? Enumerable.Empty<System.Xml.Linq.XElement>())) {
				yield return (device, number);
			}
		}

		/// <summary>
		/// The outputs of the LedWiz equivalents libdof loads (<see cref="CabinetDevices"/>), with their device and output
		/// numbers read as it reads them (<c>std::stoi</c>): of a device, only those of its first equivalent, which is the one
		/// a port is found on, even one without outputs; and of a number, only its first output, which is the one driven.
		/// </summary>
		private static IEnumerable<(int Device, int Number, System.Xml.Linq.XElement Output)> EquivalentOutputs(IEnumerable<System.Xml.Linq.XElement> toys)
		{
			var devices = new HashSet<int>();
			foreach (var toy in toys.Where(t => DofXml.LiteralName(t) == "LedWizEquivalent" && DofXml.LoadsEquivalent(t))) {
				var device = DofXml.EquivalentDevice(toy);
				if (device < 0 || !devices.Add(device)) {
					continue;
				}
				var numbers = new HashSet<int>();
				foreach (var output in DofXml.Children(DofXml.FirstChild(toy, "Outputs"), "LedWizEquivalentOutput")) {
					if (DofXml.Stoi(DofXml.Text(DofXml.FirstChild(output, "LedWizEquivalentOutputNumber")), out var number) && number > 0 && number <= MaxCabinetOutput
						&& numbers.Add(number)) {
						yield return (device, number, output);
					}
				}
			}
		}

		/// <summary>
		/// The controller elements of a cabinet file, as libdof reads them: the children of the root's
		/// <c>OutputControllers</c>, when the root is <c>Cabinet</c> as written (a prefixed root is no cabinet to libdof).
		/// </summary>
		internal static IEnumerable<System.Xml.Linq.XElement> CabinetControllers(System.Xml.Linq.XDocument xml)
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
