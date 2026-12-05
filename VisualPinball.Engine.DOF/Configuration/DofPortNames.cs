// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace VisualPinball.Engine.DOF.Configuration
{
	/// <summary>
	/// What the user says the configuration's ports drive, where its header says otherwise, such as a shaker on a port the DOF
	/// Config Tool calls a bumper: a name for a port, an RGB toy on it and the next two, or no toy. Only names: the outputs
	/// the ports drive and what fires them stay as they are.
	/// </summary>
	/// <remarks>
	/// Kept next to the revisions, the output wiring and the toy names (<c>&lt;root&gt;/port-names.txt</c>, one
	/// <c>device:port=name</c> line per port, <c>device:port:rgb=name</c> for an RGB toy on the port and the next two, an empty
	/// name for no toy), for every configuration. Immutable; changes return new names.
	/// </remarks>
	public sealed class DofPortNames
	{
		public const string FileName = "port-names.txt";

		public static readonly DofPortNames None = new DofPortNames(new Dictionary<(int, int), (string, bool)>());

		private readonly IReadOnlyDictionary<(int Device, int Port), (string Name, bool Rgb)> _names;

		private DofPortNames(IReadOnlyDictionary<(int, int), (string, bool)> names) { _names = names; }

		/// <summary>Whether the user named no port.</summary>
		public bool IsEmpty => _names.Count == 0;

		/// <summary>What the user says a port drives: a name, empty for no toy, and whether it's an RGB toy from the port on; null for nothing said.</summary>
		public (string Name, bool Rgb)? Of(int device, int port) => _names.TryGetValue((device, port), out var named) ? named : ((string, bool)?)null;

		/// <summary>The ports of a device the user named, in order.</summary>
		public IReadOnlyList<int> PortsOf(int device) => _names.Keys.Where(k => k.Device == device).Select(k => k.Port).OrderBy(p => p).ToList();

		/// <summary>The names with a port of a device named, an RGB toy on it and the next two, or no toy for an empty name.</summary>
		public DofPortNames With(int device, int port, string name, bool rgb)
		{
			var names = _names.ToDictionary(e => e.Key, e => e.Value);
			var clean = DofToyNames.Clean(name);
			names[(device, port)] = (clean, rgb && clean.Length > 0);
			return new DofPortNames(names);
		}

		/// <summary>The names without what the user said of a port of a device: it drives what the configuration says again.</summary>
		public DofPortNames Without(int device, int port)
		{
			if (!_names.ContainsKey((device, port))) {
				return this;
			}
			var names = _names.ToDictionary(e => e.Key, e => e.Value);
			names.Remove((device, port));
			return new DofPortNames(names);
		}

		/// <summary>Reads the names of a store's folder; none when it has no file. A line that names no port is left out.</summary>
		public static DofPortNames Load(string root)
		{
			var path = Path.Combine(root, FileName);
			if (Directory.Exists(path)) {
				throw new IOException(path + " is a folder, not the port names.");
			}
			if (!File.Exists(path)) {
				return None;
			}
			var names = new Dictionary<(int, int), (string, bool)>();
			foreach (var line in File.ReadAllLines(path, Encoding.UTF8)) {
				var colon = line.IndexOf(':');
				var equals = line.IndexOf('=');
				// device:port=name, or device:port:rgb=name for an RGB toy
				var place = colon > 0 && equals > colon + 1 ? line.Substring(colon + 1, equals - colon - 1).Split(':') : new string[0];
				var colour = place.Length == 2 && place[1].Trim() == "rgb";
				if (place.Length == 0 || place.Length > 2 || place.Length == 2 && !colour
					|| !int.TryParse(line.Substring(0, colon).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var device)
					|| !int.TryParse(place[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)
					|| device < 1 || device > DofOutputWiring.MaxDevice || port < 1 || port > DofOutputWiring.MaxOutput - (colour ? 2 : 0)) {
					continue;
				}
				var name = DofToyNames.Clean(line.Substring(equals + 1));
				// a later line of the port replaces what an earlier one said
				names[(device, port)] = (name, colour && name.Length > 0);
			}
			return new DofPortNames(names);
		}

		/// <summary>Replaces the names file of a store's folder in one step; deletes it when no port is named.</summary>
		public void Save(string root)
		{
			var path = Path.Combine(root, FileName);
			if (IsEmpty) {
				if (File.Exists(path)) {
					File.Delete(path);
				}
				return;
			}
			Directory.CreateDirectory(root);
			var text = new StringBuilder();
			foreach (var entry in _names.OrderBy(e => e.Key.Device).ThenBy(e => e.Key.Port)) {
				text.Append(entry.Key.Device.ToString(CultureInfo.InvariantCulture)).Append(':')
					.Append(entry.Key.Port.ToString(CultureInfo.InvariantCulture)).Append(entry.Value.Rgb ? ":rgb" : "").Append('=').Append(entry.Value.Name).Append('\n');
			}
			var temp = path + ".tmp";
			File.WriteAllText(temp, text.ToString(), new UTF8Encoding(false));
			if (File.Exists(path)) {
				File.Replace(temp, path, null);
			} else {
				File.Move(temp, path);
			}
		}
	}
}
