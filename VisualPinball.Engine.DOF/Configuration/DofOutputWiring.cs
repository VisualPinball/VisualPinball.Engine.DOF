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
	/// How the cabinet's cabling differs from what the configuration says: for each ini device, the output each of its ports
	/// drives. Port <c>p</c> of device <c>N</c> (directoutputconfigN.ini) drives what port <c>OutputOf(N, p)</c> drives in the
	/// cabinet file, or nothing (<see cref="Nothing"/>). No two ports drive the same output; an output no port is moved to is
	/// driven by its own port, unless that one is moved away, when nothing drives it.
	/// </summary>
	/// <remarks>
	/// Kept next to the revisions (<c>&lt;root&gt;/output-wiring.txt</c>, one <c>device=output,output,...</c> line per device,
	/// 0 for a port that drives nothing), for every configuration: it describes the cabinet, not one import. Immutable;
	/// changes return a new wiring.
	/// </remarks>
	public sealed class DofOutputWiring
	{
		public const string FileName = "output-wiring.txt";

		/// <summary>The highest output a map can name; the native layer takes no longer maps.</summary>
		public const int MaxOutput = DofCatalog.MaxCabinetOutput;

		/// <summary>The highest device a map can be for, as the native layer takes them.</summary>
		public const int MaxDevice = 999;

		/// <summary>What <see cref="OutputOf"/> gives for a port that drives nothing, and <see cref="PortOn"/> for an output nothing drives.</summary>
		public const int Nothing = 0;

		// what the native layer takes for a port that drives nothing
		private const int NativeNothing = -1;

		public static readonly DofOutputWiring None = new DofOutputWiring(new Dictionary<int, int[]>());

		// By device: the output of port i + 1 at index i, or Nothing; trailing ports that drive their own output are left out.
		// No output is named twice, nor beyond the map, where the ports drive their own.
		private readonly IReadOnlyDictionary<int, int[]> _maps;

		private DofOutputWiring(IReadOnlyDictionary<int, int[]> maps) { _maps = maps; }

		/// <summary>Whether every port drives its own output.</summary>
		public bool IsEmpty => _maps.Count == 0;

		/// <summary>The devices with a map, in order.</summary>
		public IEnumerable<int> Devices => _maps.Keys.OrderBy(d => d);

		/// <summary>The output port <paramref name="port"/> of the device drives, or <see cref="Nothing"/>.</summary>
		public int OutputOf(int device, int port)
			=> _maps.TryGetValue(device, out var map) && port >= 1 && port <= map.Length ? map[port - 1] : port;

		/// <summary>The port that drives output <paramref name="output"/> of the device, or <see cref="Nothing"/>.</summary>
		public int PortOn(int device, int output)
		{
			if (!_maps.TryGetValue(device, out var map) || output > map.Length) {
				return output;
			}
			var index = Array.IndexOf(map, output);
			return index >= 0 ? index + 1 : Nothing;
		}

		/// <summary>
		/// The highest output a port of the device is moved to or from; 0 without a map. A port moved off its output came from
		/// an output the board shows, which stays shown when nothing drives it any more; not a port of a toy the user added
		/// (<see cref="DofToyNames.FirstPort"/>), past every board's.
		/// </summary>
		public int Extent(int device)
		{
			if (!_maps.TryGetValue(device, out var map)) {
				return 0;
			}
			var extent = 0;
			for (var i = 0; i < map.Length; i++) {
				if (map[i] != i + 1) {
					extent = Math.Max(extent, map[i]);
					if (i + 1 < DofToyNames.FirstPort) {
						extent = Math.Max(extent, i + 1);
					}
				}
			}
			return extent;
		}

		/// <summary>
		/// The device's map for the native layer: the output of port i + 1 at index i, -1 for one that drives nothing; empty
		/// without a map.
		/// </summary>
		public IReadOnlyList<int> MapOf(int device)
			=> _maps.TryGetValue(device, out var map) ? map.Select(o => o == Nothing ? NativeNothing : o).ToArray() : Array.Empty<int>();

		/// <summary>Every device's map, as <see cref="MapOf"/> gives it.</summary>
		public IReadOnlyDictionary<int, IReadOnlyList<int>> Maps => Devices.ToDictionary(d => d, MapOf);

		/// <summary>
		/// Swaps what drives two runs of outputs of a device: <paramref name="count"/> outputs from <paramref name="first"/> on
		/// with as many from <paramref name="second"/> on, so the ports that drove the first run drive the second, in order, and
		/// the other way around. An output nothing drove leaves the other one driven by nothing.
		/// </summary>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The runs overlap or leave 1 to <see cref="MaxOutput"/>, or the device is outside 1 to <see cref="MaxDevice"/>.
		/// </exception>
		public DofOutputWiring Swap(int device, int first, int second, int count)
		{
			CheckDevice(device);
			if (count < 1 || first < 1 || second < 1 || first + count - 1 > MaxOutput || second + count - 1 > MaxOutput) {
				throw new ArgumentOutOfRangeException(nameof(count), "The outputs are outside the board.");
			}
			if (first < second + count && second < first + count) {
				throw new ArgumentOutOfRangeException(nameof(count), "The outputs overlap.");
			}
			var map = Expanded(device, Math.Max(first, second) + count - 1);
			for (var k = 0; k < count; k++) {
				var a = PortOn(device, first + k);
				var b = PortOn(device, second + k);
				if (a != Nothing) {
					map[a - 1] = second + k;
				}
				if (b != Nothing) {
					map[b - 1] = first + k;
				}
			}
			return With(device, map);
		}

		/// <summary>
		/// Moves ports of a device onto the outputs from <paramref name="output"/> on, in order, such as a toy's or the three of
		/// an RGB toy. The ports those outputs had go where the moved ports were, in order; with
		/// <paramref name="displacedToNothing"/>, or where there is no such place, they drive nothing.
		/// </summary>
		/// <exception cref="ArgumentOutOfRangeException">
		/// A port or output is outside 1 to <see cref="MaxOutput"/>, a port is named twice, or the device is outside 1 to
		/// <see cref="MaxDevice"/>.
		/// </exception>
		public DofOutputWiring Assign(int device, IReadOnlyList<int> ports, int output, bool displacedToNothing = false)
		{
			CheckDevice(device);
			if (ports == null || ports.Count == 0 || ports.Any(p => p < 1 || p > MaxOutput) || ports.Distinct().Count() != ports.Count) {
				throw new ArgumentOutOfRangeException(nameof(ports), "The ports are outside the board.");
			}
			if (output < 1 || output + ports.Count - 1 > MaxOutput) {
				throw new ArgumentOutOfRangeException(nameof(output), "The outputs are outside the board.");
			}
			var targets = Enumerable.Range(output, ports.Count).ToList();
			var freed = ports.Select(p => OutputOf(device, p)).Where(o => o != Nothing && !targets.Contains(o)).ToList();
			var displaced = targets.Select(o => PortOn(device, o)).Where(p => p != Nothing && !ports.Contains(p)).ToList();
			var map = Expanded(device, Math.Max(ports.Max(), targets.Max()));
			for (var i = 0; i < ports.Count; i++) {
				map[ports[i] - 1] = targets[i];
			}
			for (var i = 0; i < displaced.Count; i++) {
				map[displaced[i] - 1] = !displacedToNothing && i < freed.Count ? freed[i] : Nothing;
			}
			// a freed output no port took is driven by nothing: the map reaches it, so its own port has an entry
			return With(device, map);
		}

		/// <summary>The wiring with the ports of a device driving nothing.</summary>
		/// <exception cref="ArgumentOutOfRangeException">A port is outside 1 to <see cref="MaxOutput"/>, or the device outside 1 to <see cref="MaxDevice"/>.</exception>
		public DofOutputWiring Remove(int device, IReadOnlyList<int> ports)
		{
			CheckDevice(device);
			if (ports == null || ports.Any(p => p < 1 || p > MaxOutput)) {
				throw new ArgumentOutOfRangeException(nameof(ports), "The ports are outside the board.");
			}
			var map = Expanded(device, ports.DefaultIfEmpty(0).Max());
			foreach (var port in ports) {
				map[port - 1] = Nothing;
			}
			return With(device, map);
		}

		/// <summary>The wiring without the device's map, so its ports drive their own outputs again.</summary>
		public DofOutputWiring Without(int device) => With(device, Array.Empty<int>());

		private static void CheckDevice(int device)
		{
			if (device < 1 || device > MaxDevice) {
				throw new ArgumentOutOfRangeException(nameof(device), $"Device {device} can't be rearranged: DOF takes devices 1 to {MaxDevice}.");
			}
		}

		// The device's map as long as the given port at least, every port with its output: an output the map reaches but no
		// port names is driven by nothing.
		private int[] Expanded(int device, int length)
		{
			var size = Math.Max(_maps.TryGetValue(device, out var current) ? current.Length : 0, length);
			var map = new int[size];
			for (var port = 1; port <= size; port++) {
				map[port - 1] = OutputOf(device, port);
			}
			return map;
		}

		private DofOutputWiring With(int device, int[] map)
		{
			var maps = _maps.ToDictionary(e => e.Key, e => e.Value);
			// the highest output the ports before each one name
			var before = new int[map.Length + 1];
			for (var i = 0; i < map.Length; i++) {
				before[i + 1] = Math.Max(before[i], map[i]);
			}
			// a trailing port that drives its own output is left out, while no earlier one is moved past it
			var length = map.Length;
			while (length > 0 && map[length - 1] == length && before[length - 1] < length) {
				length--;
			}
			if (length == 0) {
				maps.Remove(device);
			} else {
				maps[device] = map.Take(length).ToArray();
			}
			return new DofOutputWiring(maps);
		}

		/// <summary>
		/// Reads the wiring of a store's folder; none when it has no file. A line that does not give each port its own output
		/// or none is left out, so its device drives its own outputs.
		/// </summary>
		public static DofOutputWiring Load(string root)
		{
			var path = Path.Combine(root, FileName);
			if (Directory.Exists(path)) {
				throw new IOException(path + " is a folder, not the output wiring.");
			}
			if (!File.Exists(path)) {
				return None;
			}
			var maps = new Dictionary<int, int[]>();
			foreach (var line in File.ReadAllLines(path)) {
				var separator = line.IndexOf('=');
				if (separator <= 0 || !int.TryParse(line.Substring(0, separator).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var device)
					|| device < 1 || device > MaxDevice) {
					continue;
				}
				var map = Parse(line.Substring(separator + 1));
				if (map != null) {
					maps[device] = map;
				}
			}
			var wiring = None;
			foreach (var entry in maps) {
				wiring = wiring.With(entry.Key, entry.Value);
			}
			return wiring;
		}

		// Outputs from 1 to its length, or 0 for none, no output twice; or null.
		private static int[] Parse(string text)
		{
			// an empty entry is no output, and leaves the line out
			var parts = text.Split(',');
			if (parts.Length > MaxOutput) {
				return null;
			}
			var map = new int[parts.Length];
			var seen = new bool[parts.Length + 1];
			for (var i = 0; i < parts.Length; i++) {
				if (!int.TryParse(parts[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var output)
					|| output < 0 || output > parts.Length || output != Nothing && seen[output]) {
					return null;
				}
				seen[output] = true;
				map[i] = output;
			}
			return map;
		}

		/// <summary>Replaces the wiring file of a store's folder in one step; deletes it when every port drives its own output.</summary>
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
			foreach (var device in Devices) {
				text.Append(device.ToString(CultureInfo.InvariantCulture)).Append('=')
					.Append(string.Join(",", _maps[device].Select(o => o.ToString(CultureInfo.InvariantCulture)))).Append('\n');
			}
			var temp = path + ".tmp";
			File.WriteAllText(temp, text.ToString());
			if (File.Exists(path)) {
				File.Replace(temp, path, null);
			} else {
				File.Move(temp, path);
			}
		}
	}
}
