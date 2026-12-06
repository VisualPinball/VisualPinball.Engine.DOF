// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace VisualPinball.Engine.DOF.Configuration
{
	/// <summary>
	/// The row of an ini file a game uses, column by column as libdof numbers the ports: what fires a toy in the game, and a
	/// change of it.
	/// </summary>
	/// <remarks>
	/// libdof starts each column at the port after the previous one's: three ports for a column with a colour, one for any
	/// other, a <c>0</c> included. So the Config Tool writes three <c>0</c>s for an RGB toy without effects, and one column
	/// with a colour for one with effects. A change replaces the columns of a toy's ports as a whole and keeps the ports of the
	/// columns after them. Immutable; a change returns a new row.
	/// </remarks>
	public sealed class DofIniRow
	{
		/// <summary>What is written for a toy nothing fires.</summary>
		public const string Nothing = "0";

		/// <summary>The colour <see cref="Fit"/> gives an RGB toy's setting without one.</summary>
		public const string White = "#FFFFFF";

		/// <summary>The ROM, as the row writes it.</summary>
		public string Rom { get; }
		/// <summary>The row as written, its variables kept.</summary>
		public string Line => string.Join(",", _columns);
		/// <summary>
		/// Whether its columns can be changed: false when its variables take up columns of their own, so the ports of the
		/// columns as written aren't known.
		/// </summary>
		public bool Editable { get; }
		/// <summary>The last port the row reaches, 0 for none.</summary>
		public int Extent => _starts.Count == 0 ? 0 : _starts[_starts.Count - 1] + _widths[_widths.Count - 1] - 1;

		// the columns as written (index 0 the ROM's), and as libdof reads them, their variables replaced
		private readonly IReadOnlyList<string> _columns;
		private readonly IReadOnlyList<string> _shown;
		private readonly IReadOnlyList<string> _resolved;
		// from column 1 up to the last with data: the first port of each, and how many it takes
		private readonly IReadOnlyList<int> _starts;
		private readonly IReadOnlyList<int> _widths;
		// the row's variables replaced, as libdof does before it reads the columns
		private readonly Func<string, string> _resolve;

		private DofIniRow(IReadOnlyList<string> columns, Func<string, string> resolve)
		{
			_columns = columns;
			_resolve = resolve;
			var resolved = DofIniFile.Split(resolve(string.Join(",", columns)), ',');
			Rom = columns.Count > 0 ? columns[0].Trim() : "";
			Editable = columns.Count == resolved.Count;
			_shown = Editable ? columns : resolved;
			_resolved = resolved;
			var last = resolved.Count - 1;
			while (last > 0 && string.IsNullOrWhiteSpace(resolved[last])) {
				last--;
			}
			var starts = new List<int>();
			var widths = new List<int>();
			var port = 1;
			for (var i = 1; i <= last; i++) {
				starts.Add(port);
				widths.Add(Width(resolved[i]));
				port += widths[widths.Count - 1];
			}
			_starts = starts;
			_widths = widths;
		}

		/// <summary>Reads the row of a ROM of an ini file, the first one as libdof keeps it; null when the file has none.</summary>
		/// <exception cref="IOException">The file can't be read.</exception>
		/// <exception cref="FormatException">The file is not a text file.</exception>
		public static DofIniRow Read(string path, string rom) => Parse(DofIniFile.ReadText(path), rom);

		/// <summary>The row of a ROM of an ini file's text, the first one as libdof keeps it; null when the text has none.</summary>
		public static DofIniRow Parse(string text, string rom)
		{
			var scan = Scan(text ?? "");
			var line = Find(text ?? "", scan.Rows, rom);
			if (line == null) {
				return null;
			}
			var variables = DofIniFile.Variables(scan.Variables);
			var tableVariables = DofIniFile.TableVariables(scan.TableVariables);
			return new DofIniRow(DofIniFile.Split(line.Trim(), ','), row => DofIniFile.Resolve(row, variables, tableVariables));
		}

		/// <summary>An ini file's text with the row of its ROM replaced by this one; the text as it was when it has none.</summary>
		public string ReplaceIn(string text)
		{
			text ??= "";
			foreach (var (start, length) in Scan(text).Rows) {
				if (string.Equals(RomOf(text.Substring(start, length)), Rom, StringComparison.OrdinalIgnoreCase)) {
					return text.Substring(0, start) + Line + text.Substring(start + length);
				}
			}
			return text;
		}

		/// <summary>
		/// What fires the toy on the ports from <paramref name="port"/> on: its column's settings as written; empty for nothing,
		/// past the row's end or for <c>0</c>s; null when the row's columns don't line up with the toy, such as a column with a
		/// colour across two toys.
		/// </summary>
		/// <param name="port">The toy's first port.</param>
		/// <param name="width">How many ports it takes: 3 for an RGB toy, else 1.</param>
		public string SettingOf(int port, int width) => SettingOf(port, width, _shown);

		/// <summary>
		/// As <see cref="SettingOf(int, int)"/>, with the configuration's variables replaced by what they stand for, as libdof
		/// reads it: what a user's own trigger can say.
		/// </summary>
		public string ResolvedSettingOf(int port, int width) => SettingOf(port, width, _resolved);

		/// <summary>The settings of all its columns, the variables replaced; one per column, empty for a column with none.</summary>
		public IEnumerable<string> ResolvedSettings => _resolved.Skip(1).Select(column => IsNothing(column) ? "" : column.Trim());

		private string SettingOf(int port, int width, IReadOnlyList<string> columns)
		{
			if (!TryCover(port, width, out var first, out var count)) {
				return null;
			}
			if (count == 0 || Enumerable.Range(first, count).All(i => IsNothing(columns[i]))) {
				return "";
			}
			return count == 1 ? columns[first].Trim() : null;
		}

		/// <summary>
		/// The row with a toy's columns replaced by one with the setting, or by <c>0</c>s for nothing; the columns after it keep
		/// their ports. A toy past the row's end gets <c>0</c>s up to it.
		/// </summary>
		/// <param name="port">The toy's first port.</param>
		/// <param name="width">How many ports it takes: 3 for an RGB toy, else 1.</param>
		/// <param name="setting">The setting as libdof takes it (see <see cref="Fit"/>), empty for nothing.</param>
		/// <param name="problem">Why the row can't be changed, or null.</param>
		/// <returns>The changed row, or null with a problem.</returns>
		public DofIniRow With(int port, int width, string setting, out string problem)
		{
			problem = null;
			if (!Editable) {
				problem = $"The row of {Rom} uses variables that take up columns of their own, so VPE can't change its columns.";
				return null;
			}
			if (port < 1 || port > DofOutputWiring.MaxOutput) {
				problem = $"There is no port {port}.";
				return null;
			}
			if (!TryCover(port, width, out var first, out var count)) {
				problem = $"In the row of {Rom}, a column with a colour takes in port {port} or the ports next to it, so it can't change on its own.";
				return null;
			}
			// a setting with a colour takes three ports: on another toy it would drive the ones next to it, or move the columns after it
			if (!string.IsNullOrEmpty(setting) && Width(setting) != width) {
				problem = width == 3
					? $"\"{setting}\" has no colour, but the toy on port {port} is an RGB toy."
					: $"\"{setting}\" has a colour, but the toy on port {port} takes one output.";
				return null;
			}
			var replacement = string.IsNullOrEmpty(setting) ? Enumerable.Repeat(Nothing, width).ToList() : new List<string> { setting };
			var columns = _columns.ToList();
			if (count == 0) {
				if (string.IsNullOrEmpty(setting)) {
					return this;
				}
				// up to the toy: the row's columns with data, then a 0 per port
				columns = columns.Take(_starts.Count + 1).ToList();
				for (var next = Extent + 1; next < port; next++) {
					columns.Add(Nothing);
				}
				columns.AddRange(replacement);
			} else {
				var before = Enumerable.Range(first, count).Sum(i => _widths[i - 1]);
				var after = replacement.Sum(Width);
				if (first + count - 1 < _starts.Count && before != after) {
					problem = $"The setting takes {after} ports where the row has {before}, so the toys after it would move.";
					return null;
				}
				columns.RemoveRange(first, count);
				columns.InsertRange(first, replacement);
			}
			// as libdof reads it, its variables replaced: the setting on the toy's ports alone, every other toy where it was
			var changed = new DofIniRow(columns, _resolve);
			if (!changed.Editable || !changed.Others(port, width).SequenceEqual(Others(port, width))
				|| !string.IsNullOrEmpty(setting) && !(changed.TryCover(port, width, out var at, out var taken) && taken == 1 && changed._widths[at - 1] == width)) {
				problem = $"\"{setting}\" would move the toys after it in the row of {Rom}: write a single trigger, without commas or the configuration's variables.";
				return null;
			}
			return changed;
		}

		// The columns libdof reads off the toy's ports, with something on them: their first port, width and setting.
		private IEnumerable<(int Start, int Width, string Setting)> Others(int port, int width)
			=> Enumerable.Range(0, _starts.Count)
				.Where(i => (_starts[i] + _widths[i] - 1 < port || _starts[i] > port + width - 1) && !IsNothing(_resolved[i + 1]))
				.Select(i => (_starts[i], _widths[i], _resolved[i + 1].Trim()));

		/// <summary>
		/// A setting as the user wrote it, made fit for a toy: on one line, an RGB toy's parts without a colour in white; empty
		/// for nothing.
		/// </summary>
		/// <param name="setting">Settings such as <c>S28 Blink</c>, several separated by <c>/</c>.</param>
		/// <param name="rgb">Whether the toy is an RGB toy, which takes a colour.</param>
		/// <param name="problem">Why libdof can't take it, or null.</param>
		/// <returns>The setting, or null with a problem.</returns>
		public static string Fit(string setting, bool rgb, out string problem)
		{
			problem = null;
			var text = new string((setting ?? "").Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
			if (text.Length == 0 || text == Nothing) {
				return "";
			}
			if (text.Any(c => c > '~')) {
				problem = "Use the letters, digits and signs of a DOF trigger only.";
				return null;
			}
			if (text.Contains(',')) {
				problem = "A trigger can't have a comma: separate several with a slash.";
				return null;
			}
			if (text.Contains('@')) {
				problem = "A trigger can't use the configuration's variables: write what they stand for.";
				return null;
			}
			// libdof reads an open bracket to its close, past the column's end
			var depth = 0;
			foreach (var c in text) {
				depth += c == '(' ? 1 : c == ')' ? -1 : 0;
				if (depth < 0) {
					break;
				}
			}
			if (depth != 0) {
				problem = "The brackets of the trigger don't match.";
				return null;
			}
			var parts = new List<string>();
			foreach (var part in DofIniFile.Split(text, '/').Select(p => p.Trim()).Where(p => p.Length > 0)) {
				var colour = DofIniFile.Colour(part);
				if (colour == null) {
					problem = $"DOF doesn't understand \"{part}\": write a trigger such as S28, L12 Blink or W25 500.";
					return null;
				}
				if (colour == true && !rgb) {
					problem = $"\"{part}\" has a colour, but the toy takes one output: leave out the colour.";
					return null;
				}
				// in a colour every configuration knows, whatever colours its file names
				parts.Add(colour == false && rgb ? part + " " + White : part);
			}
			return string.Join("/", parts);
		}

		// The columns that take the toy's ports: from one that starts at its first port to one that ends at its last, or at the
		// row's end; none past the row's end. False when a column takes ports inside and outside of it.
		private bool TryCover(int port, int width, out int first, out int count)
		{
			first = -1;
			count = 0;
			var end = port + width - 1;
			for (var i = 0; i < _starts.Count; i++) {
				var start = _starts[i];
				var last = start + _widths[i] - 1;
				if (last < port || start > end) {
					continue;
				}
				if (start < port || last > end) {
					return false;
				}
				if (first < 0) {
					first = i + 1;
				}
				count++;
			}
			// a toy's ports are in a row: a toy that ends past the row's end ends with it
			return count == 0 || _starts[first - 1] == port;
		}

		private static bool IsNothing(string column)
		{
			var text = column.Trim();
			return text.Length == 0 || text == Nothing;
		}

		private static int Width(string column)
			=> DofIniFile.Split(column, '/').Where(s => !string.IsNullOrWhiteSpace(s)).Any(s => DofIniFile.Colour(s) == true) ? 3 : 1;

		private static string RomOf(string line) => DofIniFile.Split(line.Trim(), ',').FirstOrDefault()?.Trim() ?? "";

		private static string Find(string text, IEnumerable<(int Start, int Length)> rows, string rom)
		{
			foreach (var (start, length) in rows) {
				var line = text.Substring(start, length);
				if (string.Equals(RomOf(line), rom?.Trim(), StringComparison.OrdinalIgnoreCase)) {
					return line;
				}
			}
			return null;
		}

		/// <summary>
		/// Where the rows libdof reads are in the text, those of the first <c>[Config DOF]</c> section or else of the first
		/// <c>[Config outs]</c> one, and the lines of the variable sections; as <see cref="DofIniFile"/> reads them.
		/// </summary>
		private static readonly char[] LineEnds = { '\r', '\n' };

		private static (List<(int Start, int Length)> Rows, List<string> Variables, List<string> TableVariables) Scan(string text)
		{
			List<(int, int)> dof = null, outs = null, rows = null;
			var variables = new List<string>();
			var tableVariables = new List<string>();
			string section = null;
			var position = 0;
			while (position < text.Length) {
				// a line ends as libdof's reader ends it: at \r\n, \n or \r alone
				var end = text.IndexOfAny(LineEnds, position);
				var next = end < 0 ? text.Length : end + (text[end] == '\r' && end + 1 < text.Length && text[end + 1] == '\n' ? 2 : 1);
				var length = (end < 0 ? text.Length : end) - position;
				var raw = text.Substring(position, length);
				var line = raw.Trim();
				var start = position;
				position = next;
				if (line.Length == 0) {
					continue;
				}
				if (line.Length > 2 && line[0] == '[' && line[line.Length - 1] == ']') {
					section = line;
					rows = null;
					// by the exact header, as libdof and DofIniFile
					if (string.Equals(line, "[Config DOF]", StringComparison.Ordinal) && dof == null) {
						rows = dof = new List<(int, int)>();
					} else if (string.Equals(line, "[Config outs]", StringComparison.Ordinal) && outs == null) {
						rows = outs = new List<(int, int)>();
					}
					continue;
				}
				if (section == null || line[0] == '#') {
					continue;
				}
				if (string.Equals(section, "[Variables DOF]", StringComparison.OrdinalIgnoreCase)) {
					variables.Add(line);
				} else if (string.Equals(section, "[TableVariables]", StringComparison.OrdinalIgnoreCase)) {
					tableVariables.Add(line);
				} else if (rows != null && !line.StartsWith("//", StringComparison.Ordinal)) {
					rows.Add((start, length));
				}
			}
			return (dof ?? outs ?? new List<(int, int)>(), variables, tableVariables);
		}
	}
}
