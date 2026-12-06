// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace VisualPinball.Engine.DOF.Configuration
{
	/// <summary>
	/// The toys the user added to the cabinet that no configuration names, such as a gear motor: a name for a port of an ini
	/// device far past every port a configuration uses (from <see cref="FirstPort"/> on), so no game drives it unless told
	/// to, nor will one of a later configuration.
	/// </summary>
	/// <remarks>
	/// Kept next to the revisions and the output wiring (<c>&lt;root&gt;/toy-names.txt</c>, one <c>device:port=name</c> line
	/// per toy, <c>device:port:rgb=name</c> for an RGB toy on the port and the next two), for every configuration. Immutable;
	/// changes return new names.
	/// </remarks>
	public sealed class DofToyNames
	{
		public const string FileName = "toy-names.txt";

		/// <summary>The longest name kept.</summary>
		public const int MaxLength = 64;

		/// <summary>The first port a toy is added on: half of what the native layer takes, far past any board's.</summary>
		public const int FirstPort = DofOutputWiring.MaxOutput / 2 + 1;

		public static readonly DofToyNames None = new DofToyNames(new Dictionary<(int, int), string>(), new HashSet<(int, int)>());

		private readonly IReadOnlyDictionary<(int Device, int Port), string> _names;
		// the named ports whose toy is an RGB toy, which takes the port and the next two
		private readonly HashSet<(int Device, int Port)> _rgb;

		private DofToyNames(IReadOnlyDictionary<(int, int), string> names, HashSet<(int, int)> rgb) { _names = names; _rgb = rgb; }

		/// <summary>Whether the user named no toy.</summary>
		public bool IsEmpty => _names.Count == 0;

		/// <summary>The name the user gave a port, or null.</summary>
		public string NameOf(int device, int port) => _names.TryGetValue((device, port), out var name) ? name : null;

		/// <summary>Whether the toy the user named on a port is an RGB toy, on the port (its red) and the next two.</summary>
		public bool IsRgb(int device, int port) => _rgb.Contains((device, port));

		/// <summary>The port the user named for the toy a port is on: itself, or the red of an RGB toy; 0 for none.</summary>
		public int StartOf(int device, int port)
		{
			if (_names.ContainsKey((device, port))) {
				return port;
			}
			for (var start = port - 1; start >= port - 2; start--) {
				if (_rgb.Contains((device, start))) {
					return start;
				}
			}
			return 0;
		}

		/// <summary>The ports of a device where an RGB toy the user named starts, in order.</summary>
		public IReadOnlyList<int> RgbPortsOf(int device) => _rgb.Where(k => k.Device == device).Select(k => k.Port).OrderBy(p => p).ToList();

		/// <summary>The ports of a device the user named, in order.</summary>
		public IReadOnlyList<int> PortsOf(int device) => _names.Keys.Where(k => k.Device == device).Select(k => k.Port).OrderBy(p => p).ToList();

		/// <summary>A name made fit to keep: on one line, without the spaces around it, and not too long; empty for none.</summary>
		public static string Clean(string name)
		{
			var text = new string((name ?? "").Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
			return Truncate(text, MaxLength);
		}

		/// <summary>The text cut to a length, never inside a surrogate pair, without the spaces it then ends with.</summary>
		internal static string Truncate(string text, int length)
		{
			if (text.Length <= length) {
				return text;
			}
			if (length > 0 && char.IsHighSurrogate(text[length - 1])) {
				length--;
			}
			return text.Substring(0, length).TrimEnd();
		}

		/// <summary>
		/// The names with a port of a device named, for an RGB toy on it and the next two; or its name removed for an empty one.
		/// </summary>
		public DofToyNames With(int device, int port, string name, bool rgb = false)
		{
			var clean = Clean(name);
			// what Load would leave out again
			if (rgb && clean.Length > 0 && port > DofOutputWiring.MaxOutput - 2) {
				throw new ArgumentOutOfRangeException(nameof(port), $"An RGB toy takes three outputs in a row: port {port} is too close to the last, {DofOutputWiring.MaxOutput}.");
			}
			var names = _names.ToDictionary(e => e.Key, e => e.Value);
			var colours = new HashSet<(int, int)>(_rgb);
			if (clean.Length == 0) {
				names.Remove((device, port));
				colours.Remove((device, port));
			} else {
				names[(device, port)] = clean;
				if (rgb) {
					colours.Add((device, port));
				} else {
					colours.Remove((device, port));
				}
			}
			return new DofToyNames(names, colours);
		}

		/// <summary>Reads the names of a store's folder; none when it has no file. A line that names no port is left out.</summary>
		public static DofToyNames Load(string root)
		{
			var path = Path.Combine(root, FileName);
			if (Directory.Exists(path)) {
				throw new IOException(path + " is a folder, not the toy names.");
			}
			if (!File.Exists(path)) {
				return None;
			}
			var names = new Dictionary<(int, int), string>();
			var rgb = new HashSet<(int, int)>();
			foreach (var line in File.ReadAllLines(path, Encoding.UTF8)) {
				var colon = line.IndexOf(':');
				var equals = line.IndexOf('=');
				// device:port=name, or device:port:rgb=name for an RGB toy
				var place = colon > 0 && equals > colon + 1 ? line.Substring(colon + 1, equals - colon - 1).Split(':') : Array.Empty<string>();
				var colour = place.Length == 2 && place[1].Trim() == "rgb";
				if (place.Length == 0 || place.Length > 2 || place.Length == 2 && !colour
					|| !int.TryParse(line.Substring(0, colon).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var device)
					|| !int.TryParse(place[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)
					|| device < 1 || device > DofOutputWiring.MaxDevice || port < 1 || port > DofOutputWiring.MaxOutput - (colour ? 2 : 0)) {
					continue;
				}
				var name = Clean(line.Substring(equals + 1));
				if (name.Length > 0) {
					// a later line of the port replaces the toy, RGB or not
					names[(device, port)] = name;
					if (colour) {
						rgb.Add((device, port));
					} else {
						rgb.Remove((device, port));
					}
				}
			}
			return new DofToyNames(names, rgb);
		}

		/// <summary>Replaces the names file of a store's folder in one step; deletes it when no toy is named.</summary>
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
					.Append(entry.Key.Port.ToString(CultureInfo.InvariantCulture)).Append(_rgb.Contains(entry.Key) ? ":rgb" : "").Append('=').Append(entry.Value).Append('\n');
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
