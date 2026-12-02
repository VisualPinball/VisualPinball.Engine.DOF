// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Globalization;
using System.Linq;

namespace VisualPinball.Engine.DOF.Configuration
{
	/// <summary>A colour an ini file defines, which its settings name.</summary>
	public readonly struct DofColor
	{
		public string Name { get; }
		public byte Red { get; }
		public byte Green { get; }
		public byte Blue { get; }

		public DofColor(string name, byte red, byte green, byte blue)
		{
			Name = name;
			Red = red;
			Green = green;
			Blue = blue;
		}

		/// <summary>
		/// Reads a line of a colour section as libdof does (ColorConfig): <c>Name=#RRGGBB</c> or <c>#RRGGBBAA</c>, or
		/// <c>Name=r,g,b</c> or <c>r,g,b,a</c>, each from 0 to 48.
		/// </summary>
		public static bool TryParse(string line, out DofColor color)
		{
			color = default;
			var eq = line?.IndexOf('=') ?? -1;
			if (eq <= 0) {
				return false;
			}
			var name = line.Substring(0, eq).Trim();
			var value = line.Substring(eq + 1).Trim();
			if (name.Length == 0) {
				return false;
			}
			if (value.StartsWith("#", StringComparison.Ordinal)) {
				if ((value.Length != 7 && value.Length != 9) || !value.Skip(1).All(Uri.IsHexDigit)) {
					return false;
				}
				color = new DofColor(name, Hex(value, 1), Hex(value, 3), Hex(value, 5));
				return true;
			}
			var parts = value.Split(',');
			if (parts.Length != 3 && parts.Length != 4) {
				return false;
			}
			var levels = new byte[3];
			for (var i = 0; i < 3; i++) {
				if (!int.TryParse(parts[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var level)) {
					return false;
				}
				levels[i] = (byte)(Math.Min(48, Math.Max(0, level)) * 5.3125);
			}
			color = new DofColor(name, levels[0], levels[1], levels[2]);
			return true;
		}

		private static byte Hex(string value, int at) => byte.Parse(value.Substring(at, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
	}
}
