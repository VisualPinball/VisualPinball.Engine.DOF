// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.IO;
using NUnit.Framework;
using VisualPinball.Engine.DOF.Configuration;

namespace VisualPinball.Engine.DOF.Test
{
	public class DofGameTriggersTests
	{
		// Combo1 and Combo2 are RGB toys on 1-3 and 4-6, the knocker is on 7, as the Config Tool writes them.
		private const string Ini = "[version]\r\nversion=5302\r\n\r\n[Colors DOF]\r\nRed=#FF0000FF\r\n\r\n[Variables DOF]\r\n@flash@=W30 500\r\n@wide@=shape Red\r\n\r\n"
			+ "[Config DOF]\r\n# \"Rom\",\"Combo1\",\"\",\"\",\"Combo2\",\"\",\"\",\"Knocker\"\r\n"
			+ "afm,E101 Red,0,0,0,S5\r\n"
			+ "t2,0,0,0,L12 Blue/S3 Red,@flash@\r\n"
			+ "afm,S9\r\n"
			+ "fh,S1\r\n";

		private string _root;

		[SetUp]
		public void SetUp() => _root = Path.Combine(Path.GetTempPath(), "vpe-dof-triggers-" + Guid.NewGuid().ToString("N"));

		[TearDown]
		public void TearDown()
		{
			if (Directory.Exists(_root)) {
				Directory.Delete(_root, true);
			}
		}

		[Test]
		public void ReadsWhatFiresEachToyOfARow()
		{
			var afm = DofIniRow.Parse(Ini, "AFM");
			Assert.That(afm.Rom, Is.EqualTo("afm"), "the first row of a ROM, as libdof keeps it");
			Assert.That(afm.SettingOf(1, 3), Is.EqualTo("E101 Red"));
			Assert.That(afm.SettingOf(4, 3), Is.EqualTo(""), "three 0s for an RGB toy without effects");
			Assert.That(afm.SettingOf(7, 1), Is.EqualTo("S5"));
			Assert.That(afm.SettingOf(8, 1), Is.EqualTo(""), "past the row");
			Assert.That(afm.SettingOf(2, 1), Is.Null, "inside the colour column of another toy");

			var t2 = DofIniRow.Parse(Ini, "t2");
			Assert.That(t2.SettingOf(4, 3), Is.EqualTo("L12 Blue/S3 Red"));
			Assert.That(t2.SettingOf(7, 1), Is.EqualTo("@flash@"), "as written, its variable kept");
			Assert.That(t2.Extent, Is.EqualTo(7));
			Assert.That(DofIniRow.Parse(Ini, "gnr"), Is.Null);
		}

		[Test]
		public void ChangesAToyAndKeepsTheOthersOnTheirPorts()
		{
			var afm = DofIniRow.Parse(Ini, "afm");
			var combo2 = afm.With(4, 3, "S28 Red", out var problem);
			Assert.That(problem, Is.Null);
			Assert.That(combo2.Line, Is.EqualTo("afm,E101 Red,S28 Red,S5"), "one colour column for the three 0s");
			Assert.That(combo2.SettingOf(7, 1), Is.EqualTo("S5"), "the knocker stays on its port");

			var cleared = combo2.With(1, 3, "", out problem);
			Assert.That(cleared.Line, Is.EqualTo("afm,0,0,0,S28 Red,S5"), "nothing takes the RGB toy's three ports");
			Assert.That(cleared.SettingOf(4, 3), Is.EqualTo("S28 Red"));

			var knocker = afm.With(7, 1, "W25 500", out problem);
			Assert.That(knocker.Line, Is.EqualTo("afm,E101 Red,0,0,0,W25 500"));

			var added = afm.With(10, 1, "S40", out problem);
			Assert.That(added.Line, Is.EqualTo("afm,E101 Red,0,0,0,S5,0,0,S40"), "0s up to a toy past the row");
			Assert.That(added.SettingOf(10, 1), Is.EqualTo("S40"));
			Assert.That(afm.With(10, 1, "", out problem), Is.SameAs(afm), "nothing past the row is nothing to write");

			Assert.That(afm.With(2, 1, "S1", out problem), Is.Null);
			Assert.That(problem, Does.Contain("colour"));
			Assert.That(afm.With(10, 1, "S40 Red", out problem), Is.Null, "past the row too, a colour would drive the ports after the toy");
			Assert.That(problem, Does.Contain("takes one output"));
			Assert.That(afm.With(10, 3, "S40", out problem), Is.Null);
			Assert.That(problem, Does.Contain("RGB toy"));
			Assert.That(afm.With(4, 1, "S7 SHPshape,", out problem), Is.Null, "a comma would move the knocker to port 8");
			Assert.That(problem, Does.Contain("move the toys after it"));
			Assert.That(afm.With(4, 1, "S7 SHP@wide@", out problem), Is.Null, "a variable with a colour takes three ports as libdof reads it");
			Assert.That(problem, Does.Contain("move the toys after it"));
			Assert.That(DofIniRow.Parse(Ini, "t2").With(1, 3, "S1 Red", out problem).Line, Is.EqualTo("t2,S1 Red,L12 Blue/S3 Red,@flash@"),
				"a row with a variable in a column of its own stays editable");
		}

		[Test]
		public void FitsWhatTheUserWrites()
		{
			Assert.That(DofIniRow.Fit("  S28 Blink ", false, out var problem), Is.EqualTo("S28 Blink"));
			Assert.That(DofIniRow.Fit("S28", true, out problem), Is.EqualTo("S28 #FFFFFF"), "an RGB toy takes a colour, in one every configuration knows");
			Assert.That(DofIniRow.Fit("S28/L5 Red", true, out problem), Is.EqualTo("S28 #FFFFFF/L5 Red"));
			Assert.That(DofIniRow.Fit("0", false, out problem), Is.EqualTo(""));
			Assert.That(DofIniRow.Fit("", true, out problem), Is.EqualTo(""));
			Assert.That(DofIniRow.Fit("S28 Red", false, out problem), Is.Null);
			Assert.That(problem, Does.Contain("leave out the colour"));
			Assert.That(DofIniRow.Fit("S28,S29", false, out problem), Is.Null);
			Assert.That(problem, Does.Contain("comma"));
			Assert.That(DofIniRow.Fit("Q12", false, out problem), Is.Null);
			Assert.That(problem, Does.Contain("Q12"));
			Assert.That(DofIniRow.Fit("S28 Rougeé", true, out problem), Is.Null);
			Assert.That(DofIniRow.Fit("S7 SHP(", false, out problem), Is.Null, "libdof would read the rest of the row as the column");
			Assert.That(problem, Does.Contain("brackets"));
			Assert.That(DofIniRow.Fit("(S7 or S8) Red", true, out problem), Is.EqualTo("(S7 or S8) Red"));
			Assert.That(DofIniRow.Fit("S7 SHPshape,", false, out problem), Is.Null, "a comma at the end is a column too");
			Assert.That(problem, Does.Contain("comma"));
			Assert.That(DofIniRow.Fit("S7 SHP@wide@", false, out problem), Is.Null, "a variable may stand for columns of its own");
			Assert.That(problem, Does.Contain("variables"));
		}

		[Test]
		public void ReplacesTheRowInTheText()
		{
			var row = DofIniRow.Parse(Ini, "afm").With(7, 1, "S6", out _);
			var text = row.ReplaceIn(Ini);
			Assert.That(text, Does.Contain("\r\nafm,E101 Red,0,0,0,S6\r\nt2,"), "the row in place, its line ending kept");
			Assert.That(text, Does.Contain("\r\nafm,S9\r\n"), "the second row of the ROM, which libdof skips, as it was");
			Assert.That(DofIniRow.Parse(text, "afm").SettingOf(7, 1), Is.EqualTo("S6"));

			const string old = "[Config DOF]\rafm,S1\rt2,S2\r";
			var mac = DofIniRow.Parse(old, "afm");
			Assert.That(mac.SettingOf(1, 1), Is.EqualTo("S1"), "lines that end with \\r alone, as libdof reads them");
			Assert.That(mac.With(1, 1, "S7", out _).ReplaceIn(old), Is.EqualTo("[Config DOF]\rafm,S7\rt2,S2\r"));
		}

		[Test]
		public void KeepsTriggersPerRowDeviceAndPort()
		{
			var triggers = DofGameTriggers.None.With("afm", 30, 7, "S6\t").With("AFM", 30, 1, "").With("t2", 30, 7, "S8");
			Assert.That(triggers.SettingOf("afm", 30, 7), Is.EqualTo("S6"));
			Assert.That(triggers.SettingOf("afm", 30, 1), Is.EqualTo(""), "nothing fires it");
			Assert.That(triggers.SettingOf("afm", 30, 4), Is.Null, "unchanged");
			Assert.That(triggers.SettingOf("afm", 31, 7), Is.Null);
			Assert.That(triggers.Of("Afm", 30), Is.EqualTo(new[] { (1, ""), (7, "S6") }), "ROMs as libdof compares them");

			triggers.Save(_root);
			var loaded = DofGameTriggers.Load(_root);
			Assert.That(loaded.Of("afm", 30), Is.EqualTo(new[] { (1, ""), (7, "S6") }));
			Assert.That(loaded.SettingOf("t2", 30, 7), Is.EqualTo("S8"));

			var reset = loaded.With("afm", 30, 7, null).With("afm", 30, 1, null).With("t2", 30, 7, null);
			Assert.That(reset.IsEmpty, Is.True);
			reset.Save(_root);
			Assert.That(File.Exists(Path.Combine(_root, DofGameTriggers.FileName)), Is.False, "no file for nothing changed");
		}

		[Test]
		public void PutsOneGamesTriggersBackAndKeepsTheOthers()
		{
			var before = DofGameTriggers.None.With("afm", 30, 7, "S6").With("t2", 30, 1, "S1");
			var now = before.With("afm", 30, 7, "S9").With("afm", 30, 2, "L3").With("t2", 30, 1, "S2").With("mm", 30, 4, "S4");
			var back = now.WithRowsOf(before, new[] { "AFM " });
			Assert.That(back.Of("afm", 30), Is.EqualTo(new[] { (7, "S6") }), "the game's as they were, the one it added gone");
			Assert.That((back.SettingOf("t2", 30, 1), back.SettingOf("mm", 30, 4)), Is.EqualTo(("S2", "S4")), "the other games' as they are");
			Assert.That(DofGameTriggers.Parse(back.Text).Text, Is.EqualTo(back.Text), "read as written");
			Assert.That(DofGameTriggers.Parse("afm\t30\t7\tS6\r\n").SettingOf("afm", 30, 7), Is.EqualTo("S6"));
			var cr = DofGameTriggers.Parse("﻿afm\t30\t7\tS6\rt2\t30\t1\tS1\r");
			Assert.That((cr.SettingOf("afm", 30, 7), cr.SettingOf("t2", 30, 1)), Is.EqualTo(("S6", "S1")), "a byte order mark and lines that end in CR alone");
			Assert.That(DofGameTriggers.Parse(null).IsEmpty, Is.True);
		}
	}
}
