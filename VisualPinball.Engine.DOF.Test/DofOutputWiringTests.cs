// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using VisualPinball.Engine.DOF.Configuration;

namespace VisualPinball.Engine.DOF.Test
{
	public class DofOutputWiringTests
	{
		private string _root;

		[SetUp]
		public void SetUp() => _root = Path.Combine(Path.GetTempPath(), "vpe-dof-wiring-" + Guid.NewGuid().ToString("N"));

		[TearDown]
		public void TearDown()
		{
			if (Directory.Exists(_root)) {
				Directory.Delete(_root, true);
			}
		}

		[Test]
		public void SwapsSingleOutputsBothWays()
		{
			var wiring = DofOutputWiring.None.Swap(1, 16, 14, 1);
			Assert.That(wiring.OutputOf(1, 16), Is.EqualTo(14));
			Assert.That(wiring.OutputOf(1, 14), Is.EqualTo(16));
			Assert.That(wiring.PortOn(1, 14), Is.EqualTo(16));
			Assert.That(wiring.OutputOf(2, 16), Is.EqualTo(16), "other devices keep their own");
			Assert.That(wiring.MapOf(1).Count, Is.EqualTo(16), "up to the last moved port");

			// Swapping the same outputs back leaves no map at all.
			Assert.That(wiring.Swap(1, 14, 16, 1).IsEmpty, Is.True);
		}

		[Test]
		public void SwapsByOutputNotByPort()
		{
			// Port 16 drives output 14; moving output 14 to 3 moves port 16 along.
			var wiring = DofOutputWiring.None.Swap(1, 16, 14, 1).Swap(1, 14, 3, 1);
			Assert.That(wiring.OutputOf(1, 16), Is.EqualTo(3));
			Assert.That(wiring.OutputOf(1, 3), Is.EqualTo(14));
			Assert.That(wiring.OutputOf(1, 14), Is.EqualTo(16));
		}

		[Test]
		public void SwapsRunsInOrder()
		{
			var wiring = DofOutputWiring.None.Swap(2, 17, 4, 3);
			Assert.That(Enumerable.Range(17, 3).Select(p => wiring.OutputOf(2, p)), Is.EqualTo(new[] { 4, 5, 6 }));
			Assert.That(Enumerable.Range(4, 3).Select(p => wiring.OutputOf(2, p)), Is.EqualTo(new[] { 17, 18, 19 }));
			Assert.Throws<ArgumentOutOfRangeException>(() => wiring.Swap(2, 4, 5, 3), "overlapping runs");
			Assert.Throws<ArgumentOutOfRangeException>(() => wiring.Swap(2, DofOutputWiring.MaxOutput, 1, 2), "past the last output");
			Assert.Throws<ArgumentOutOfRangeException>(() => wiring.Swap(DofOutputWiring.MaxDevice + 1, 1, 2, 1), "a device DOF does not take");
		}

		[Test]
		public void SavesAndLoads()
		{
			var wiring = DofOutputWiring.None.Swap(1, 16, 14, 1).Swap(30, 1, 2, 1);
			wiring.Save(_root);
			var loaded = DofOutputWiring.Load(_root);
			Assert.That(loaded.Devices, Is.EqualTo(new[] { 1, 30 }));
			Assert.That(loaded.MapOf(1), Is.EqualTo(wiring.MapOf(1)));
			Assert.That(loaded.MapOf(30), Is.EqualTo(new[] { 2, 1 }));

			loaded.Without(1).Without(30).Save(_root);
			Assert.That(File.Exists(Path.Combine(_root, DofOutputWiring.FileName)), Is.False, "no file without a map");
			Assert.That(DofOutputWiring.Load(_root).IsEmpty, Is.True);
		}

		[Test]
		public void LeavesOutLinesThatAreNoPermutation()
		{
			Directory.CreateDirectory(_root);
			File.WriteAllText(Path.Combine(_root, DofOutputWiring.FileName), "1=2,1\n2=1,1\n3=3,1\nx=1\n0=1\n4=\n5=2,1,3\n6=2,,1\n7=0,1\n8=-1,1\n9=0,0\n");
			var loaded = DofOutputWiring.Load(_root);
			Assert.That(loaded.Devices, Is.EqualTo(new[] { 1, 5, 7, 9 }));
			Assert.That(loaded.MapOf(5), Is.EqualTo(new[] { 2, 1 }), "trailing ports that keep their own are left out");
			Assert.That(loaded.MapOf(7), Is.EqualTo(new[] { -1, 1 }), "0 is a port that drives nothing, which the native layer takes as -1");
			Assert.That(loaded.PortOn(9, 2), Is.EqualTo(DofOutputWiring.Nothing), "two ports may drive nothing");
		}

		[Test]
		public void AnOutputWhosePortMovedAwayDrivesNothing()
		{
			var wiring = DofOutputWiring.None.Remove(1, new[] { 3 });
			Assert.That(wiring.OutputOf(1, 3), Is.EqualTo(DofOutputWiring.Nothing));
			Assert.That(wiring.PortOn(1, 3), Is.EqualTo(DofOutputWiring.Nothing));
			Assert.That(wiring.PortOn(1, 4), Is.EqualTo(4), "past the map, every port drives its own");
			Assert.That(wiring.Extent(1), Is.EqualTo(3), "the output stays on the board, to be given a toy again");

			// swapping an output nothing drives leaves the other one driven by nothing
			wiring = wiring.Swap(1, 3, 7, 1);
			Assert.That(wiring.OutputOf(1, 7), Is.EqualTo(3));
			Assert.That(wiring.PortOn(1, 7), Is.EqualTo(DofOutputWiring.Nothing));
			Assert.That(wiring.Extent(1), Is.EqualTo(7));
		}

		[Test]
		public void AssigningSwapsWithWhereTheToyWas()
		{
			// a toy on port 16 goes to output 14; what 14 had goes to 16
			var wiring = DofOutputWiring.None.Assign(1, new[] { 16 }, 14);
			Assert.That(wiring.OutputOf(1, 16), Is.EqualTo(14));
			Assert.That(wiring.OutputOf(1, 14), Is.EqualTo(16));

			// an RGB toy one output further: the output it leaves takes what it moved onto
			wiring = DofOutputWiring.None.Assign(1, new[] { 3, 4, 5 }, 4);
			Assert.That(Enumerable.Range(3, 3).Select(p => wiring.OutputOf(1, p)), Is.EqualTo(new[] { 4, 5, 6 }));
			Assert.That(wiring.OutputOf(1, 6), Is.EqualTo(3));
		}

		[Test]
		public void AssigningAToyOnNoOutputLeavesWhatItDisplacesOnNone()
		{
			var wiring = DofOutputWiring.None.Remove(1, new[] { 5 }).Assign(1, new[] { 5 }, 2);
			Assert.That(wiring.OutputOf(1, 5), Is.EqualTo(2));
			Assert.That(wiring.OutputOf(1, 2), Is.EqualTo(DofOutputWiring.Nothing));
			Assert.That(wiring.PortOn(1, 5), Is.EqualTo(DofOutputWiring.Nothing), "output 5 lost its port");

			// a new toy on a port past the board: what output 2 had drives nothing, the board is no longer for it
			wiring = DofOutputWiring.None.Assign(1, new[] { 40 }, 2, true);
			Assert.That(wiring.OutputOf(1, 40), Is.EqualTo(2));
			Assert.That(wiring.OutputOf(1, 2), Is.EqualTo(DofOutputWiring.Nothing));
			Assert.That(wiring.Extent(1), Is.EqualTo(40), "the ports in between keep their own; the output the port left stays on the board");
			Assert.That(wiring.PortOn(1, 33), Is.EqualTo(33));
			Assert.Throws<ArgumentOutOfRangeException>(() => wiring.Assign(1, new[] { 2, 2 }, 1), "a port twice");
		}

		[Test]
		public void SavesAndLoadsPortsThatDriveNothing()
		{
			var wiring = DofOutputWiring.None.Assign(1, new[] { 40 }, 2, true).Remove(1, new[] { 7 });
			wiring.Save(_root);
			var loaded = DofOutputWiring.Load(_root);
			Assert.That(loaded.MapOf(1), Is.EqualTo(wiring.MapOf(1)));
			Assert.That(loaded.OutputOf(1, 2), Is.EqualTo(DofOutputWiring.Nothing));
			Assert.That(loaded.OutputOf(1, 40), Is.EqualTo(2));
		}

		[Test]
		public void KeepsWhatTheUserSaysThePortsDrive()
		{
			var names = DofPortNames.None.With(1, 5, "  Shaker\n ", false).With(1, 8, "Lamp", true).With(2, 3, "", true);
			Assert.That(names.Of(1, 5), Is.EqualTo(("Shaker", false)), "on one line, without the spaces around it");
			Assert.That(names.Of(2, 3), Is.EqualTo(("", false)), "no toy is no RGB toy");
			Assert.That(names.Of(1, 6), Is.Null);
			names.Save(_root);
			Assert.That(File.ReadAllText(Path.Combine(_root, DofPortNames.FileName)), Is.EqualTo("1:5=Shaker\n1:8:rgb=Lamp\n2:3=\n"));
			var loaded = DofPortNames.Load(_root);
			Assert.That(loaded.Of(1, 5), Is.EqualTo(("Shaker", false)));
			Assert.That(loaded.Of(1, 8), Is.EqualTo(("Lamp", true)));
			Assert.That(loaded.Of(2, 3), Is.EqualTo(("", false)));
			Assert.That(loaded.PortsOf(1), Is.EqualTo(new[] { 5, 8 }));
			// lines that name no port are left out, and a later line of a port replaces an earlier one
			File.AppendAllText(Path.Combine(_root, DofPortNames.FileName), "x:1=A\n1=B\n1:0=C\n1:2:red=D\n1:5=Gear\n");
			loaded = DofPortNames.Load(_root);
			Assert.That(loaded.PortsOf(1), Is.EqualTo(new[] { 5, 8 }));
			Assert.That(loaded.Of(1, 5), Is.EqualTo(("Gear", false)));
			loaded.Without(1, 5).Without(1, 8).Without(2, 3).Save(_root);
			Assert.That(File.Exists(Path.Combine(_root, DofPortNames.FileName)), Is.False, "no file without a name");
			Assert.That(DofPortNames.Load(_root).IsEmpty, Is.True);
		}

		[Test]
		public void KeepsTheToysTheUserNamed()
		{
			var names = DofToyNames.None.With(1, 40, "  Gear\nmotor ").With(2, 33, "Fan");
			Assert.That(names.NameOf(1, 40), Is.EqualTo("Gear motor"), "on one line, without the spaces around it");
			names.Save(_root);
			var loaded = DofToyNames.Load(_root);
			Assert.That(loaded.NameOf(1, 40), Is.EqualTo("Gear motor"));
			Assert.That(loaded.PortsOf(2), Is.EqualTo(new[] { 33 }));
			// an RGB toy, on its port and the next two
			Assert.Throws<ArgumentOutOfRangeException>(() => loaded.With(1, DofOutputWiring.MaxOutput, "Lamp", true), "an RGB toy Load would leave out");
			Assert.That(loaded.With(1, DofOutputWiring.MaxOutput, "Lamp").NameOf(1, DofOutputWiring.MaxOutput), Is.EqualTo("Lamp"));
			var rgb = loaded.With(1, 50, "Lamp", true);
			Assert.That((rgb.IsRgb(1, 50), rgb.StartOf(1, 52), rgb.StartOf(1, 53), rgb.StartOf(1, 40)), Is.EqualTo((true, 50, 0, 40)));
			rgb.Save(_root);
			Assert.That(File.ReadAllText(Path.Combine(_root, DofToyNames.FileName)), Does.Contain("1:50:rgb=Lamp"));
			loaded = DofToyNames.Load(_root);
			Assert.That((loaded.NameOf(1, 50), loaded.IsRgb(1, 50), loaded.IsRgb(1, 40)), Is.EqualTo(("Lamp", true, false)));
			Assert.That(loaded.RgbPortsOf(1), Is.EqualTo(new[] { 50 }));
			// a later line of the port replaces the toy, and an RGB one with a toy of one output
			File.AppendAllText(Path.Combine(_root, DofToyNames.FileName), "1:50=Motor");
			var replaced = DofToyNames.Load(_root);
			Assert.That((replaced.NameOf(1, 50), replaced.IsRgb(1, 50), replaced.StartOf(1, 51)), Is.EqualTo(("Motor", false, 0)));
			Assert.That(loaded.With(1, 50, "Lamp").IsRgb(1, 50), Is.False, "named again as a toy of one output");
			loaded = loaded.With(1, 50, "");
			Assert.That(loaded.IsRgb(1, 50), Is.False, "gone with its name");
			loaded.With(1, 40, " ").With(2, 33, "").Save(_root);
			Assert.That(File.Exists(Path.Combine(_root, DofToyNames.FileName)), Is.False, "no file without a name");
			Assert.That(DofToyNames.Clean(new string('x', 100)).Length, Is.EqualTo(DofToyNames.MaxLength));

			// cut before a character of two UTF-16 units, not inside it, so the name saved is the name shown
			var target = new string('x', DofToyNames.MaxLength - 1) + char.ConvertFromUtf32(0x1F3AF);
			Assert.That(DofToyNames.Clean(target), Is.EqualTo(new string('x', DofToyNames.MaxLength - 1)));
			DofToyNames.None.With(1, 40, target).Save(_root);
			Assert.That(DofToyNames.Load(_root).NameOf(1, 40), Is.EqualTo(DofToyNames.None.With(1, 40, target).NameOf(1, 40)));
		}

		[Test]
		public void KeepsAnOutputNothingDrivesOnTheBoard()
		{
			// swapped, then the output the port moved to cleared: that output stays on the board to be given a toy again
			var wiring = DofOutputWiring.None.Swap(17, 2, 60, 1).Remove(17, new[] { 2 });
			Assert.That(wiring.PortOn(17, 60), Is.EqualTo(DofOutputWiring.Nothing));
			Assert.That(wiring.Extent(17), Is.EqualTo(60));
			// a toy the user added is on a port far past the board's: only the output it is on counts
			var added = DofOutputWiring.None.Assign(17, new[] { DofToyNames.FirstPort }, 5, true);
			Assert.That(added.Extent(17), Is.EqualTo(5));
		}
	}
}
