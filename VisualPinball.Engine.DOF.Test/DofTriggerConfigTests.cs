// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using NUnit.Framework;
using VisualPinball.Engine.DOF.Configuration;

namespace VisualPinball.Engine.DOF.Test
{
	/// <summary>What the trigger editor reads of a configuration: its colours, its strips, and its triggers as libdof reads them.</summary>
	public class DofTriggerConfigTests
	{
		private const string Ini = "[version]\r\nversion=5302\r\n\r\n[Colors DOF]\r\nRed=#FF0000FF\r\nDark_orange=#FF8C00\r\nDim=24,0,48\r\nBroken=#12\r\n\r\n"
			+ "[Variables DOF]\r\n@flash@=W30 500\r\n\r\n"
			+ "[Config DOF]\r\nt2,0,0,0,L12 Blue/S3 Red,@flash@,0\r\n";

		[Test]
		public void ReadsColoursAsLibdofDoes()
		{
			Assert.That(DofColor.TryParse("Red=#FF0000FF", out var red), Is.True);
			Assert.That((red.Name, red.Red, red.Green, red.Blue), Is.EqualTo(("Red", (byte)255, (byte)0, (byte)0)));
			Assert.That(DofColor.TryParse("Dim = 24,0,48", out var dim), Is.True, "the 0 to 48 scale of the old files");
			Assert.That((dim.Name, dim.Red, dim.Green, dim.Blue), Is.EqualTo(("Dim", (byte)127, (byte)0, (byte)255)));
			Assert.That(DofColor.TryParse("Broken=#12", out _), Is.False);
			Assert.That(DofColor.TryParse("=#FF0000", out _), Is.False);
			Assert.That(DofColor.TryParse("Gold", out _), Is.False);
		}

		[Test]
		public void TheIniFileListsItsColours()
		{
			var root = Path.Combine(Path.GetTempPath(), "vpe-dof-colors-" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(root);
			try {
				var path = Path.Combine(root, "directoutputconfig30.ini");
				File.WriteAllText(path, Ini);
				var ini = DofIniFile.Load(path);
				Assert.That(ini.Colors.Select(c => c.Name), Is.EqualTo(new[] { "Red", "Dark_orange", "Dim" }), "a line it can't read left out");
			} finally {
				Directory.Delete(root, true);
			}
		}

		[Test]
		public void TheColoursAreTheFirstDofSectionsAsLibdofReadsThem()
		{
			var root = Path.Combine(Path.GetTempPath(), "vpe-dof-colors-" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(root);
			try {
				var path = Path.Combine(root, "directoutputconfig30.ini");
				File.WriteAllText(path, "[Colors LedWiz]\r\nRed=#00FF00FF\r\nGreen=#00FF00FF\r\n[Colors DOF]\r\nRed=#FF0000FF\r\n[Config DOF]\r\nafm,S1\r\n");
				var ini = DofIniFile.Load(path);
				Assert.That(ini.Colors.Select(c => (c.Name, c.Red, c.Green)), Is.EqualTo(new[] { ("Red", (byte)255, (byte)0) }), "[Colors DOF] alone");
				Assert.That(ini.HasColorSection, Is.True);
				File.WriteAllText(path, "[Colors DOF]\r\n# none\r\n[Colors LedWiz]\r\nRed=#00FF00FF\r\n[Config DOF]\r\nafm,S1\r\n");
				ini = DofIniFile.Load(path);
				Assert.That((ini.HasColorSection, ini.Colors.Count), Is.EqualTo((false, 0)), "an empty [Colors DOF] is the one libdof reads, and it skips the file");
				File.WriteAllText(path, "[Colors LedWiz]\r\nRed=#00FF00FF\r\n[colors dof]\r\n[Config DOF]\r\nafm,S1\r\n");
				ini = DofIniFile.Load(path);
				Assert.That((ini.HasColorSection, ini.Colors.Count), Is.EqualTo((true, 1)), "libdof finds sections by their exact header");
				Assert.That(ini.HasConfigRows, Is.True);
				File.WriteAllText(path, "[Colors DOF]\r\nRed=#FF0000FF\r\n[Config DOF]\r\n# none\r\n[Config outs]\r\nafm,S1\r\n");
				ini = DofIniFile.Load(path);
				Assert.That((ini.HasConfigRows, ini.Roms.Count), Is.EqualTo((false, 1)), "an empty [Config DOF] is the one libdof reads, and it skips the file");
				File.WriteAllText(path, "[Colors DOF]\r\nRed=#FF0000FF\r\n[config dof]\r\nafm,S1\r\n");
				ini = DofIniFile.Load(path);
				Assert.That(ini.HasConfigRows, Is.False, "nor a section in other case");
			} finally {
				Directory.Delete(root, true);
			}
		}

		[Test]
		public void ReadsTriggersWithTheirVariablesReplaced()
		{
			var t2 = DofIniRow.Parse(Ini, "t2");
			Assert.That(t2.SettingOf(7, 1), Is.EqualTo("@flash@"), "as written");
			Assert.That(t2.ResolvedSettingOf(7, 1), Is.EqualTo("W30 500"), "as libdof reads it");
			Assert.That(t2.ResolvedSettingOf(4, 3), Is.EqualTo("L12 Blue/S3 Red"));
			Assert.That(t2.ResolvedSettings, Is.EqualTo(new[] { "", "", "", "L12 Blue/S3 Red", "W30 500", "" }), "one per column, nothing for a 0");
		}

		[Test]
		public void FindsTheStripsACabinetWiresToItsOutputs()
		{
			var xml = XDocument.Parse("<Cabinet><Toys>"
				+ "<LedStrip><Name>Left strip</Name><Width>1</Width><Height>60</Height><LedStripArrangement>TopDownLeftRight</LedStripArrangement></LedStrip>"
				+ "<LedStrip><Name>Matrix</Name><Width>32</Width><Height>8</Height></LedStrip>"
				+ "<LedWizEquivalent><LedWizNumber>30</LedWizNumber><Outputs>"
				+ "<LedWizEquivalentOutput><OutputName>Left strip</OutputName><LedWizEquivalentOutputNumber>1</LedWizEquivalentOutputNumber></LedWizEquivalentOutput>"
				+ "<LedWizEquivalentOutput><OutputName>Matrix</OutputName><LedWizEquivalentOutputNumber>4</LedWizEquivalentOutputNumber></LedWizEquivalentOutput>"
				+ "<LedWizEquivalentOutput><OutputName>Shaker</OutputName><LedWizEquivalentOutputNumber>7</LedWizEquivalentOutputNumber></LedWizEquivalentOutput>"
				+ "</Outputs></LedWizEquivalent></Toys></Cabinet>");
			var strips = DofCatalog.Strips(xml);
			Assert.That(strips.Keys, Is.EquivalentTo(new[] { (30, 1), (30, 4) }), "the shaker is no strip");
			Assert.That((strips[(30, 1)].Width, strips[(30, 1)].Height), Is.EqualTo((1, 60)));
			Assert.That((strips[(30, 4)].Width, strips[(30, 4)].Height), Is.EqualTo((32, 8)));
		}
	}
}
