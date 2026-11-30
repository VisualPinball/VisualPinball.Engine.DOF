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
	/// per toy), for every configuration. Immutable; changes return new names.
	/// </remarks>
	public sealed class DofToyNames
	{
		public const string FileName = "toy-names.txt";

		/// <summary>The longest name kept.</summary>
		public const int MaxLength = 64;

		/// <summary>The first port a toy is added on: half of what the native layer takes, far past any board's.</summary>
		public const int FirstPort = DofOutputWiring.MaxOutput / 2 + 1;

		public static readonly DofToyNames None = new DofToyNames(new Dictionary<(int, int), string>());

		private readonly IReadOnlyDictionary<(int Device, int Port), string> _names;

		private DofToyNames(IReadOnlyDictionary<(int, int), string> names) { _names = names; }

		/// <summary>Whether the user named no toy.</summary>
		public bool IsEmpty => _names.Count == 0;

		/// <summary>The name the user gave a port, or null.</summary>
		public string NameOf(int device, int port) => _names.TryGetValue((device, port), out var name) ? name : null;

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

		/// <summary>The names with a port of a device named, or its name removed for an empty one.</summary>
		public DofToyNames With(int device, int port, string name)
		{
			var names = _names.ToDictionary(e => e.Key, e => e.Value);
			var clean = Clean(name);
			if (clean.Length == 0) {
				names.Remove((device, port));
			} else {
				names[(device, port)] = clean;
			}
			return new DofToyNames(names);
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
			foreach (var line in File.ReadAllLines(path, Encoding.UTF8)) {
				var colon = line.IndexOf(':');
				var equals = line.IndexOf('=');
				if (colon <= 0 || equals <= colon + 1
					|| !int.TryParse(line.Substring(0, colon).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var device)
					|| !int.TryParse(line.Substring(colon + 1, equals - colon - 1).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)
					|| device < 1 || device > DofOutputWiring.MaxDevice || port < 1 || port > DofOutputWiring.MaxOutput) {
					continue;
				}
				var name = Clean(line.Substring(equals + 1));
				if (name.Length > 0) {
					names[(device, port)] = name;
				}
			}
			return new DofToyNames(names);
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
					.Append(entry.Key.Port.ToString(CultureInfo.InvariantCulture)).Append('=').Append(entry.Value).Append('\n');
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
