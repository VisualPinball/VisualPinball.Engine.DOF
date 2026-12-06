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
	/// What the user changed of what fires the toys in a game: per row of an ini device, the setting of the toy that starts at a
	/// port, such as <c>S28 Blink</c> for the shaker, or nothing. A game gets them in a copy of the configuration
	/// (<see cref="DofGameConfig"/>).
	/// </summary>
	/// <remarks>
	/// Kept next to the revisions and the output wiring (<c>&lt;root&gt;/game-triggers.txt</c>, one
	/// <c>row&#9;device&#9;port&#9;setting</c> line per toy, the setting empty for nothing), for every configuration: the
	/// rows go by the ROM they name, and the ports by the configuration's toys, so they survive a new import. Immutable;
	/// changes return new triggers.
	/// </remarks>
	public sealed class DofGameTriggers
	{
		public const string FileName = "game-triggers.txt";

		/// <summary>The longest setting kept.</summary>
		public const int MaxLength = 512;

		public static readonly DofGameTriggers None = new DofGameTriggers(new Dictionary<Key, string>());

		private readonly IReadOnlyDictionary<Key, string> _settings;

		private DofGameTriggers(IReadOnlyDictionary<Key, string> settings) { _settings = settings; }

		/// <summary>Whether the user changed nothing.</summary>
		public bool IsEmpty => _settings.Count == 0;

		/// <summary>The setting the user gave the toy at a port of a row of a device, empty for nothing; null when unchanged.</summary>
		public string SettingOf(string row, int device, int port) => _settings.TryGetValue(new Key(row, device, port), out var setting) ? setting : null;

		/// <summary>The toys the user changed of a row of a device, by their first port.</summary>
		public IReadOnlyList<(int Port, string Setting)> Of(string row, int device)
			=> _settings.Where(e => e.Key.Device == device && Key.Rows.Equals(e.Key.Row, (row ?? "").Trim()))
				.OrderBy(e => e.Key.Port).Select(e => (e.Key.Port, e.Value)).ToList();

		/// <summary>The triggers with a toy's setting changed, or given back to the configuration for null.</summary>
		public DofGameTriggers With(string row, int device, int port, string setting)
		{
			var settings = _settings.ToDictionary(e => e.Key, e => e.Value);
			var key = new Key(row, device, port);
			if (setting == null) {
				settings.Remove(key);
			} else {
				settings[key] = Clean(setting);
			}
			return new DofGameTriggers(settings);
		}

		/// <summary>These triggers with those of the rows given as another has them, such as one game's as they were before.</summary>
		public DofGameTriggers WithRowsOf(DofGameTriggers other, IEnumerable<string> rows)
		{
			var names = new HashSet<string>((rows ?? Enumerable.Empty<string>()).Select(row => (row ?? "").Trim()), Key.Rows);
			var settings = _settings.Where(e => !names.Contains(e.Key.Row)).ToDictionary(e => e.Key, e => e.Value);
			foreach (var entry in other._settings.Where(e => names.Contains(e.Key.Row))) {
				settings[entry.Key] = entry.Value;
			}
			return new DofGameTriggers(settings);
		}

		/// <summary>Reads the triggers of a store's folder; none when it has no file. A line that names no toy is left out.</summary>
		public static DofGameTriggers Load(string root)
		{
			var path = Path.Combine(root, FileName);
			if (Directory.Exists(path)) {
				throw new IOException(path + " is a folder, not the game triggers.");
			}
			return File.Exists(path) ? Parse(File.ReadAllText(path, Encoding.UTF8)) : None;
		}

		/// <summary>Reads the triggers as the file has them; none for null. A line that names no toy is left out.</summary>
		public static DofGameTriggers Parse(string text)
		{
			if (string.IsNullOrEmpty(text)) {
				return None;
			}
			var settings = new Dictionary<Key, string>();
			// as the file reads: without a byte order mark, and its lines however they end
			using var reader = new StringReader(text[0] == '﻿' ? text.Substring(1) : text);
			string line;
			while ((line = reader.ReadLine()) != null) {
				var parts = line.Split('\t');
				if (parts.Length != 4 || parts[0].Trim().Length == 0
					|| !int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var device)
					|| !int.TryParse(parts[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)
					|| device < 1 || device > DofOutputWiring.MaxDevice || port < 1 || port > DofOutputWiring.MaxOutput) {
					continue;
				}
				settings[new Key(parts[0], device, port)] = Clean(parts[3]);
			}
			return new DofGameTriggers(settings);
		}

		/// <summary>The triggers as the file has them, one toy a line, in order.</summary>
		public string Text
		{
			get
			{
				var text = new StringBuilder();
				foreach (var entry in _settings.OrderBy(e => e.Key.Row, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Key.Device).ThenBy(e => e.Key.Port)) {
					text.Append(entry.Key.Row).Append('\t').Append(entry.Key.Device.ToString(CultureInfo.InvariantCulture)).Append('\t')
						.Append(entry.Key.Port.ToString(CultureInfo.InvariantCulture)).Append('\t').Append(entry.Value).Append('\n');
				}
				return text.ToString();
			}
		}

		/// <summary>Replaces the triggers file of a store's folder in one step; deletes it when nothing is changed.</summary>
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
			var temp = path + ".tmp";
			File.WriteAllText(temp, Text, new UTF8Encoding(false));
			if (File.Exists(path)) {
				File.Replace(temp, path, null);
			} else {
				File.Move(temp, path);
			}
		}

		// on one line, without tabs, and not too long
		private static string Clean(string setting)
		{
			var text = new string((setting ?? "").Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
			return DofToyNames.Truncate(text, MaxLength);
		}

		private readonly struct Key : IEquatable<Key>
		{
			// ROM names as libdof compares them
			internal static readonly StringComparer Rows = StringComparer.OrdinalIgnoreCase;
			internal readonly string Row;
			internal readonly int Device;
			internal readonly int Port;
			internal Key(string row, int device, int port) { Row = (row ?? "").Trim(); Device = device; Port = port; }
			public bool Equals(Key other) => Rows.Equals(Row, other.Row) && Device == other.Device && Port == other.Port;
			public override bool Equals(object obj) => obj is Key other && Equals(other);
			public override int GetHashCode() => (Rows.GetHashCode(Row) * 397 ^ Device) * 397 ^ Port;
		}
	}
}
