// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace VisualPinball.Engine.DOF.Configuration
{
	/// <summary>
	/// The configuration a game runs with when the user changed what fires its toys (<see cref="DofGameTriggers"/>): a copy of
	/// the revision's configuration folder whose rows of the game have the user's settings, in <c>&lt;root&gt;/game-config</c>.
	/// libdof reads nothing outside the folder it gets, so the copy has all of it; the revision stays as it was imported.
	/// </summary>
	public static class DofGameConfig
	{
		public const string FolderName = "game-config";

		// byte for byte: a configuration may have bytes that aren't UTF-8, in names of other rows
		private static readonly Encoding Bytes = Encoding.GetEncoding(28591);

		/// <summary>
		/// Builds the copy for the rows a game uses, when the user changed any of them; replaces the copy of a previous game.
		/// </summary>
		/// <param name="revision">The configuration.</param>
		/// <param name="catalog">The revision's catalog: its devices tell the RGB toys.</param>
		/// <param name="root">The store's folder, next to the revisions.</param>
		/// <param name="rows">The rows the game uses, one per device (<see cref="DofCatalog.Match"/>).</param>
		/// <param name="triggers">What the user changed.</param>
		/// <param name="problems">Gets a line per change that could not be made, such as a row that changed since.</param>
		/// <param name="names">The toys the user added, which tell their RGB toys.</param>
		/// <returns>The base path for libdof, or null when the user changed none of the rows, so the game uses the revision.</returns>
		/// <exception cref="IOException">The copy can't be written, such as when another game still uses it.</exception>
		public static string Build(DofRevision revision, DofCatalog catalog, string root, IEnumerable<DofRomRow> rows, DofGameTriggers triggers, List<string> problems,
			DofToyNames names = null)
		{
			var changes = (rows ?? Enumerable.Empty<DofRomRow>())
				.Select(r => (Row: r, Settings: (triggers ?? DofGameTriggers.None).Of(r.Rom, r.Device)))
				.Where(c => c.Settings.Count > 0)
				.ToList();
			if (changes.Count == 0) {
				return null;
			}
			var basePath = Path.Combine(root, FolderName);
			var configDir = Path.Combine(basePath, DofRevision.ConfigFolder);
			if (Directory.Exists(basePath)) {
				Directory.Delete(basePath, true);
			}
			Copy(revision.ConfigDir, configDir);

			foreach (var (row, settings) in changes) {
				var device = catalog.Devices.FirstOrDefault(d => d.Number == row.Device);
				if (device == null) {
					continue;
				}
				var path = Path.Combine(configDir, device.FileName);
				var text = Bytes.GetString(File.ReadAllBytes(path));
				var changed = DofIniRow.Parse(text, row.Rom);
				if (changed == null) {
					continue;
				}
				var rgb = RgbStarts(device, names);
				foreach (var (port, setting) in settings) {
					var next = Change(changed, rgb, port, setting, out var problem);
					if (next == null) {
						problems?.Add($"Device {row.Device}, port {port}: {problem}");
					} else {
						changed = next;
					}
				}
				File.WriteAllBytes(path, Bytes.GetBytes(changed.ReplaceIn(text)));
			}

			// the global config names the folder it is in
			var global = Path.Combine(configDir, DofGlobalConfig.FileName);
			if (File.Exists(global)) {
				var document = XDocument.Load(global);
				var native = DofPaths.ToNative(configDir);
				foreach (var element in document.Root?.Elements() ?? Enumerable.Empty<XElement>()) {
					switch (element.Name.LocalName) {
						case "IniFilesPath":
							element.Value = native;
							break;
						case "CabinetConfigFilePattern":
						case "ShapeDefinitionFilePattern":
							if (!string.IsNullOrWhiteSpace(element.Value)) {
								element.Value = Path.Combine(native, Path.GetFileName(element.Value.Trim()));
							}
							break;
					}
				}
				DofXml.Save(document, global);
			}
			return basePath;
		}

		/// <summary>
		/// The first ports of a device's RGB toys, as the settings show its outputs: from port 1 up, a port a colour column
		/// starts on and the two after it, unless an earlier toy takes it.
		/// </summary>
		public static ISet<int> RgbStarts(DofCatalogDevice device)
		{
			var starts = new HashSet<int>();
			var next = 1;
			foreach (var port in device.RgbPorts.OrderBy(p => p)) {
				if (port >= next) {
					starts.Add(port);
					next = port + 3;
				}
			}
			return starts;
		}

		/// <summary>
		/// The ports where an RGB toy starts, as <see cref="RgbStarts(DofCatalogDevice)"/>, with the RGB toys the user added past
		/// every port the configuration uses (a configuration that came to use their ports takes them).
		/// </summary>
		public static ISet<int> RgbStarts(DofCatalogDevice device, DofToyNames names)
		{
			var starts = RgbStarts(device);
			foreach (var port in (names ?? DofToyNames.None).RgbPortsOf(device.Number)) {
				if (port > device.PortCount) {
					starts.Add(port);
				}
			}
			return starts;
		}

		/// <summary>
		/// A row with the toy on a port fired by the user's setting, made fit for the toy as the configuration has it now: an
		/// import may have made an RGB toy of a single one, or put the green or blue of one on the port. Null with why not.
		/// </summary>
		/// <param name="row">The game's row.</param>
		/// <param name="rgb">The first ports of the device's RGB toys (<see cref="RgbStarts"/>).</param>
		/// <param name="port">The toy's first port.</param>
		/// <param name="setting">The user's setting, empty for nothing.</param>
		/// <param name="problem">Why it can't be, or null.</param>
		public static DofIniRow Change(DofIniRow row, ISet<int> rgb, int port, string setting, out string problem)
		{
			if (rgb.Any(start => port > start && port <= start + 2)) {
				problem = "The port is part of an RGB toy now, which is changed on its first port.";
				return null;
			}
			var width = rgb.Contains(port) ? 3 : 1;
			var fit = DofIniRow.Fit(setting, width == 3, out problem);
			return fit == null ? null : row.With(port, width, fit, out problem);
		}

		/// <summary>Deletes the copy of a previous game, if any.</summary>
		public static void Delete(string root)
		{
			var basePath = Path.Combine(root, FolderName);
			if (Directory.Exists(basePath)) {
				Directory.Delete(basePath, true);
			}
		}

		private static void Copy(string from, string to)
		{
			Directory.CreateDirectory(to);
			foreach (var file in Directory.GetFiles(from)) {
				File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
			}
			foreach (var folder in Directory.GetDirectories(from)) {
				Copy(folder, Path.Combine(to, Path.GetFileName(folder)));
			}
		}
	}
}
