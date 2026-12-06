// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using VisualPinball.Plugins;

namespace VisualPinball.Engine.DOF.Player
{
	/// <summary>
	/// Reads a DOF setting, such as <c>S12 Red M50 MAX50 AH80 ADU AS300 L1/W57 Red AT70 AH30 ADD</c>, into
	/// <see cref="PluginTriggerRule"/>s and writes them back, as libdof reads it (TableConfigSetting::ParseSettingData): its
	/// parts are separated by <c>/</c>, each a trigger and what follows it. What a rule has no field for is kept as written.
	/// </summary>
	internal static class DofTriggerSyntax
	{
		/// <summary>Reads a setting into its rules; a part libdof can't read is left out and said.</summary>
		internal static PluginTriggerParse Parse(string setting)
		{
			var rules = new List<PluginTriggerRule>();
			var problems = new List<string>();
			foreach (var part in Split(Clean(setting), '/').Select(p => p.Trim()).Where(p => p.Length > 0)) {
				var rule = ParsePart(part, out var problem);
				if (rule != null) {
					rules.Add(rule);
				} else if (problem != null) {
					problems.Add(problem);
				}
			}
			return new PluginTriggerParse(rules, problems.Count == 0 ? null : string.Join(" ", problems));
		}

		/// <summary>Writes rules as a setting: those that say what they said when read, as they were written.</summary>
		internal static string Format(IReadOnlyList<PluginTriggerRule> rules)
			=> string.Join("/", (rules ?? Array.Empty<PluginTriggerRule>()).Select(Format).Where(part => part.Length > 0));

		/// <summary>One rule as a part of a setting.</summary>
		internal static string Format(PluginTriggerRule rule)
		{
			if (rule == null) {
				return "";
			}
			if (rule.Original.Length > 0 && ParsePart(rule.Original, out _) is { } read && read.SameAs(rule)) {
				return rule.Original;
			}
			var trigger = rule.Condition.Length > 0 ? rule.Condition
				: rule.Always ? "ON"
				: string.Join("|", rule.Sources.Select(s => s.Trim()).Where(s => s.Length > 0));
			if (trigger.Length == 0) {
				return "";
			}
			var parts = new List<string> { trigger };
			if (rule.Color.Length > 0) {
				parts.Add(rule.Color);
			}
			switch (rule.Blink) {
				case PluginTriggerBlink.None:
					if (rule.Duration > 0) {
						parts.Add(Number(rule.Duration));
					}
					break;
				case PluginTriggerBlink.WhileOn:
					// a duration before Blink keeps its blink at a second
					if (rule.Duration > 0) {
						parts.Add(Number(rule.Duration));
						parts.Add("Blink");
					} else {
						parts.Add("Blink");
						if (rule.BlinkInterval != 1000) {
							parts.Add(Number(System.Math.Max(1, rule.BlinkInterval)));
						}
					}
					break;
				case PluginTriggerBlink.Count:
					parts.Add(Number(System.Math.Max(1, rule.Duration)));
					parts.Add(Number(System.Math.Max(1, rule.BlinkCount)));
					break;
			}
			if (rule.Blink != PluginTriggerBlink.None && rule.BlinkOn != 50) {
				parts.Add("BPW" + Number(System.Math.Min(99, System.Math.Max(1, rule.BlinkOn))));
			}
			if (rule.FadeIn > 0 && rule.FadeIn == rule.FadeOut) {
				parts.Add("F" + Number(rule.FadeIn));
			} else {
				if (rule.FadeIn > 0) {
					parts.Add("FU" + Number(rule.FadeIn));
				}
				if (rule.FadeOut > 0) {
					parts.Add("FD" + Number(rule.FadeOut));
				}
			}
			if (rule.Delay > 0) {
				parts.Add("W" + Number(rule.Delay));
			}
			if (rule.MinDuration > 0) {
				parts.Add("M" + Number(rule.MinDuration));
			}
			if (rule.MaxDuration > 0) {
				parts.Add("MAX" + Number(rule.MaxDuration));
			}
			if (rule.Extend > 0) {
				parts.Add("E" + Number(rule.Extend));
			}
			if (rule.Strength != 255) {
				parts.Add(Strength(rule.Strength));
			}
			if (rule.Invert) {
				parts.Add("INVERT");
			}
			if (rule.AreaLeft != 0) {
				parts.Add("AL" + Number(rule.AreaLeft));
			}
			if (rule.AreaTop != 0) {
				parts.Add("AT" + Number(rule.AreaTop));
			}
			if (rule.AreaWidth != 100) {
				parts.Add("AW" + Number(rule.AreaWidth));
			}
			if (rule.AreaHeight != 100) {
				parts.Add("AH" + Number(rule.AreaHeight));
			}
			if (rule.Move != PluginTriggerMove.None) {
				parts.Add("AD" + rule.Move.ToString().Substring(0, 1));
				if (rule.MoveSpeed > 10000) {
					// faster than AS takes: as the milliseconds it crosses the area in
					parts.Add("ASS" + Number(System.Math.Max(1, 100000 / rule.MoveSpeed)) + "MS");
				} else if (rule.MoveSpeed != 100) {
					parts.Add("AS" + Number(System.Math.Max(1, rule.MoveSpeed)));
				}
			}
			// all of a strip or matrix still names an area, or libdof doesn't take it for one
			if (rule.Area && !parts.Any(IsAreaToken) && !rule.Kept.Split(' ').Any(IsAreaToken)) {
				parts.Add("AW100");
			}
			if (rule.Layer is { } layer) {
				parts.Add("L" + Number(layer));
			}
			if (rule.Kept.Trim().Length > 0) {
				parts.Add(rule.Kept.Trim());
			}
			return string.Join(" ", parts);
		}

		// I takes 0 to 48, a 48th of full each; I# takes 0 to 255.
		private static string Strength(int value)
		{
			value = System.Math.Min(255, System.Math.Max(0, value));
			for (var step = 0; step <= 48; step++) {
				if (StepValue(step) == value) {
					return "I" + Number(step);
				}
			}
			return "I#" + value.ToString("X2", CultureInfo.InvariantCulture);
		}

		private static int StepValue(int step) => (int)(System.Math.Min(48, System.Math.Max(0, step)) * 5.3125);

		private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

		/// <summary>
		/// A part of a setting as a rule, or null with why: libdof drops a part it can't read, and one fixed off (no problem then).
		/// </summary>
		internal static PluginTriggerRule ParsePart(string part, out string problem)
		{
			problem = null;
			var text = (part ?? "").Trim();
			var rule = new PluginTriggerRule { Original = text };
			string rest;
			if (text.StartsWith("(", StringComparison.Ordinal)) {
				var close = Close(text);
				if (close < 0) {
					problem = $"The brackets of \"{text}\" don't match.";
					return null;
				}
				rule.Condition = text.Substring(0, close + 1);
				rest = text.Substring(close + 1);
			} else {
				// the trigger ends at the first space not after a |
				var end = -1;
				var last = '\0';
				for (var i = 0; i < text.Length; i++) {
					if (text[i] == ' ' && last != '|' && last != '\0') {
						end = i;
						break;
					}
					if (text[i] != ' ') {
						last = text[i];
					}
				}
				var trigger = (end < 0 ? text : text.Substring(0, end)).Trim();
				rest = end < 0 ? "" : text.Substring(end);
				var upper = trigger.ToUpperInvariant();
				if (upper == "OFF" || upper == "0") {
					return null;
				}
				if (upper == "ON" || upper == "1") {
					rule.Always = true;
				} else if (upper == "B" || upper == "BLINK") {
					rule.Always = true;
					rule.Blink = PluginTriggerBlink.WhileOn;
				} else {
					foreach (var element in trigger.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries).Select(e => e.Trim().ToUpperInvariant())) {
						if (!IsElement(element)) {
							problem = $"DOF doesn't know \"{trigger}\" as what fires a toy.";
							return null;
						}
						rule.Sources.Add(element);
					}
					if (rule.Sources.Count == 0) {
						problem = $"\"{text}\" names nothing that fires it.";
						return null;
					}
				}
			}

			var kept = new List<string>();
			var numbers = 0;
			foreach (var token in rest.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)) {
				var t = token.ToUpperInvariant();
				if (token.IndexOf('@') >= 0) {
					// a variable of the configuration, which stands for what libdof reads in its place
					kept.Add(token);
				} else if (t == "BLINK") {
					// after a count of blinks, which libdof has already turned into blinks of a time, it blinks while on
					if (rule.Blink == PluginTriggerBlink.Count) {
						rule.Duration = 0;
						rule.BlinkCount = 0;
					}
					rule.Blink = PluginTriggerBlink.WhileOn;
					rule.BlinkInterval = 1000;
				} else if (t == "INVERT") {
					rule.Invert = true;
				} else if (t == "NOBOOL" || Int(t, "APS") || Int(t, "APD") || t.Length > 3 && (t.StartsWith("APC", StringComparison.Ordinal) || t.StartsWith("SHP", StringComparison.Ordinal))
					|| Int(t, "ABT") || Int(t, "ABL") || Int(t, "ABW") || Int(t, "ABH") || Int(t, "ABF") || Int(t, "AAS") || Int(t, "AAC") || Int(t, "AAF")
					|| Sized(t, "AAD", 4) || Sized(t, "AAB", 4) || Int(t, "AFDEN") || Int(t, "AFMIN") || Int(t, "AFMAX") || Int(t, "AFFADE")) {
					kept.Add(token);
				} else if (Int(t, "AT", out var v)) {
					rule.AreaTop = Clamp(v, 0, 100);
					rule.Area = true;
				} else if (Int(t, "AL", out v)) {
					rule.AreaLeft = Clamp(v, 0, 100);
					rule.Area = true;
				} else if (Int(t, "AW", out v)) {
					rule.AreaWidth = Clamp(v, 0, 100);
					rule.Area = true;
				} else if (Int(t, "AH", out v)) {
					rule.AreaHeight = Clamp(v, 0, 100);
					rule.Area = true;
				} else if (Int(t, "AA") || Int(t, "ASA")) {
					kept.Add(token);
				} else if (Int(t, "AS", out v) || Int(t, "ASS", out v)) {
					rule.MoveSpeed = Clamp(v, 1, 10000);
					rule.Area = true;
				} else if (t.Length > 5 && t.StartsWith("ASS", StringComparison.Ordinal) && t.EndsWith("MS", StringComparison.Ordinal)
					&& IsInteger(t.Substring(3, t.Length - 5))) {
					// in how many milliseconds it crosses the area, as libdof turns it into a speed
					var ms = ParseInt(t.Substring(3, t.Length - 5));
					// a negative time as libdof takes it too: a speed below the least, so the least
					rule.MoveSpeed = Clamp(ms != 0 ? 100000 / ms : 100000, 10, 100000);
					rule.Area = true;
				} else if (Sized(t, "AD", 3) || Sized(t, "ASD", 4)) {
					var move = Move(t[t.Length - 1]);
					if (move == PluginTriggerMove.None) {
						kept.Add(token);
					} else {
						rule.Move = move;
					}
					rule.Area = true;
				} else if (Int(t, "MAX", out v)) {
					rule.MaxDuration = System.Math.Max(0, v);
				} else if (Int(t, "BNP") || Int(t, "BNPW")) {
					kept.Add(token);
				} else if (Int(t, "BPW", out v)) {
					rule.BlinkOn = Clamp(v, 1, 99);
				} else if (t.Length > 3 && t.StartsWith("BL#", StringComparison.Ordinal) && IsHex(t.Substring(3)) || Int(t, "BL")) {
					kept.Add(token);
				} else if (Int(t, "E", out v)) {
					rule.Extend = System.Math.Max(0, v);
				} else if (t.Length > 2 && t.StartsWith("I#", StringComparison.Ordinal) && IsHex(t.Substring(2))) {
					rule.Strength = Clamp(int.Parse(t.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture), 0, 255);
				} else if (Int(t, "I", out v)) {
					rule.Strength = StepValue(v);
				} else if (Int(t, "L", out v)) {
					rule.Layer = v;
				} else if (Int(t, "W", out v)) {
					rule.Delay = System.Math.Max(0, v);
				} else if (Int(t, "M", out v)) {
					rule.MinDuration = System.Math.Max(0, v);
				} else if (Int(t, "F", out v)) {
					rule.FadeIn = rule.FadeOut = System.Math.Max(0, v);
				} else if (Int(t, "FU", out v)) {
					rule.FadeIn = System.Math.Max(0, v);
				} else if (Int(t, "FD", out v)) {
					rule.FadeOut = System.Math.Max(0, v);
				} else if (IsInteger(t)) {
					// after Blink, the time of a blink; else the time it is on, then how often it blinks in it
					v = ParseInt(t);
					if (++numbers > 2) {
						problem = $"\"{text}\" has more than two numbers of its own.";
						return null;
					}
					if (rule.Blink == PluginTriggerBlink.WhileOn) {
						if (numbers == 1) {
							rule.BlinkInterval = System.Math.Max(1, v);
							rule.Duration = 0;
						}
					} else if (numbers == 1) {
						rule.Duration = System.Math.Max(1, v);
					} else {
						rule.Blink = PluginTriggerBlink.Count;
						rule.BlinkCount = System.Math.Max(1, v);
					}
				} else if (IsHexColour(t) || t.Length > 2 && t.All(c => c >= 'A' && c <= 'Z' || c == '_')) {
					rule.Color = token;
				} else {
					problem = $"DOF doesn't understand \"{token}\" in \"{text}\".";
					return null;
				}
			}
			// a count of blinks without a time to blink in is none
			if (rule.Blink == PluginTriggerBlink.Count && rule.Duration <= 0) {
				rule.Blink = PluginTriggerBlink.None;
				rule.BlinkCount = 0;
			}
			// effects of an area it keeps as written make it one too
			rule.Area |= kept.Any(IsAreaToken);
			rule.Kept = string.Join(" ", kept);
			return rule;
		}

		// a token by which libdof takes a part for one that lights an area
		private static bool IsAreaToken(string token)
		{
			var t = token.ToUpperInvariant();
			return Int(t, "AT") || Int(t, "AL") || Int(t, "AW") || Int(t, "AH") || Int(t, "AA") || Int(t, "ASA") || Int(t, "AS") || Int(t, "ASS")
				|| t.Length > 5 && t.StartsWith("ASS", StringComparison.Ordinal) && t.EndsWith("MS", StringComparison.Ordinal)
				|| Sized(t, "AD", 3) || Sized(t, "ASD", 4) || Int(t, "APS") || Int(t, "APD") || t.Length > 3 && (t.StartsWith("APC", StringComparison.Ordinal)
				|| t.StartsWith("SHP", StringComparison.Ordinal)) || Int(t, "ABT") || Int(t, "ABL") || Int(t, "ABW") || Int(t, "ABH") || Int(t, "ABF")
				|| Int(t, "AAS") || Int(t, "AAC") || Int(t, "AAF") || Sized(t, "AAD", 4) || Sized(t, "AAB", 4) || Int(t, "AFDEN") || Int(t, "AFMIN")
				|| Int(t, "AFMAX") || Int(t, "AFFADE");
		}

		private static PluginTriggerMove Move(char direction) => direction switch {
			'L' => PluginTriggerMove.Left,
			'R' => PluginTriggerMove.Right,
			'U' => PluginTriggerMove.Up,
			'D' => PluginTriggerMove.Down,
			_ => PluginTriggerMove.None
		};

		/// <summary>libdof's trigger elements: <c>S12</c> and the like, or a named one such as <c>$beacon</c>.</summary>
		internal static bool IsElement(string element)
		{
			if (element.Length <= 1) {
				return false;
			}
			if (element[0] == '$') {
				return element.Skip(1).All(c => c < 128 && char.IsLetterOrDigit(c) || c == '_');
			}
			return "LWSGMNEDCB".IndexOf(char.ToUpperInvariant(element[0])) >= 0 && IsInteger(element.Substring(1));
		}

		private static bool Int(string token, string prefix) => Int(token, prefix, out _);

		private static bool Int(string token, string prefix, out int value)
		{
			value = 0;
			if (token.Length <= prefix.Length || !token.StartsWith(prefix, StringComparison.Ordinal) || !IsInteger(token.Substring(prefix.Length))) {
				return false;
			}
			value = ParseInt(token.Substring(prefix.Length));
			return true;
		}

		private static bool Sized(string token, string prefix, int length) => token.Length == length && token.StartsWith(prefix, StringComparison.Ordinal);

		private static bool IsInteger(string s) => s.Length > 0 && s.Skip(s[0] == '-' ? 1 : 0).Any() && s.Skip(s[0] == '-' ? 1 : 0).All(c => c >= '0' && c <= '9');

		// what doesn't fit an int is as large as one gets, as for libdof
		private static int ParseInt(string s) => int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v) ? v
			: s.StartsWith("-", StringComparison.Ordinal) ? int.MinValue : int.MaxValue;

		private static bool IsHex(string s) => s.Length > 0 && s.Length <= 8 && s.All(Uri.IsHexDigit);

		private static bool IsHexColour(string s) => (s.Length == 7 || s.Length == 9) && s[0] == '#' && s.Skip(1).All(Uri.IsHexDigit);

		private static int Clamp(int value, int min, int max) => System.Math.Min(max, System.Math.Max(min, value));

		// where the bracket a text starts with closes, or -1
		private static int Close(string text)
		{
			var depth = 0;
			for (var i = 0; i < text.Length; i++) {
				depth += text[i] == '(' ? 1 : text[i] == ')' ? -1 : 0;
				if (depth == 0) {
					return i;
				}
			}
			return -1;
		}

		private static string Clean(string setting) => new string((setting ?? "").Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();

		/// <summary>Splits at a separator outside of brackets, as libdof splits a column into settings.</summary>
		private static List<string> Split(string data, char separator)
		{
			var parts = new List<string>();
			int brackets = 0, start = 0;
			for (var p = 0; p < data.Length; p++) {
				if (data[p] == '(') {
					brackets++;
				} else if (data[p] == ')') {
					brackets--;
				}
				if (data[p] == separator && brackets <= 0) {
					parts.Add(data.Substring(start, p - start));
					start = p + 1;
					brackets = 0;
				}
			}
			if (start < data.Length) {
				parts.Add(data.Substring(start));
			}
			return parts;
		}
	}
}
