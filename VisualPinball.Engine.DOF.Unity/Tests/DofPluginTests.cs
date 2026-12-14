// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine.TestTools;
using VisualPinball.Engine.DOF.Configuration;
using VisualPinball.Engine.DOF.Player;
using VisualPinball.Engine.DOF.Session;
using VisualPinball.Plugins;

namespace VisualPinball.Engine.DOF.Unity.Tests
{
	/// <summary>The plugin's game lifecycle, against libdof sending Art-Net to 127.0.0.1 or a fake DOF instance.</summary>
	/// <remarks>
	/// DOF is one per process, so every test frees what it started in <see cref="FreeDof"/>, whether it passed or not:
	/// a test that fails half-way never leaves DOF held for the next one.
	/// </remarks>
	public class DofPluginTests
	{
		private static ArtNetCapture _capture;

		private DofTestHost _host;
		private readonly List<BlockingNative> _natives = new List<BlockingNative>();

		[OneTimeSetUp]
		public void SetUpCapture()
		{
			DofLibrary.EnsureCompatible();
			_capture = new ArtNetCapture();
		}

		[OneTimeTearDown]
		public void TearDownCapture() => _capture?.Dispose();

		[TearDown]
		public void FreeDof()
		{
			lock (_natives) {
				foreach (var native in _natives) {
					native.FinishAllowed.Set();
				}
				_natives.Clear();
			}
			var host = _host;
			_host = null;
			// Stops the plugin and waits until DOF is freed and what it used is released.
			host?.Dispose();
			using (var ownership = DofOwnership.AcquireAsync(TimeSpan.FromSeconds(5), CancellationToken.None).Result) {
				Assert.That(ownership, Is.Not.Null, "DOF is still held after the test");
			}
		}

		private DofTestHost Host(Func<string, IDofNative> nativeFactory = null) => _host = new DofTestHost(nativeFactory);

		private BlockingNative Blocking()
		{
			var native = new BlockingNative();
			lock (_natives) {
				_natives.Add(native);
			}
			return native;
		}

		private static void Expect(int universe, Func<byte[], bool> match, string what, int after = 0)
		{
			if (_capture.WaitFor(universe, match, after) == null) {
				var latest = _capture.Latest(universe);
				Assert.Fail($"{what}: no matching frame on universe {universe}; last: {(latest == null ? "none" : string.Join(",", latest.Take(8)))}");
			}
		}

		private static void AssertDofIsFree(string why)
		{
			var ownership = DofOwnership.TryAcquire();
			ownership?.Dispose();
			Assert.That(ownership, Is.Not.Null, why);
		}

		private static void AssertDofIsHeld(string why)
		{
			var ownership = DofOwnership.TryAcquire();
			ownership?.Dispose();
			Assert.That(ownership, Is.Null, why);
		}

		[UnityTest]
		public IEnumerator RunsAGameOverArtNetFromSnapshotToStop()
		{
			const int universe = 320;
			var host = Host();
			host.Import(universe, "vpetest,S1,L2 I#80,W3,E101,$knocker");
			var feed = host.PublishFeed();
			var game = host.Game();

			yield return host.Await(host.Plugin.PrepareGameAsync(game, CancellationToken.None), "prepare");
			Assert.That(host.Triggers, Is.Not.Null, "the cabinet triggers are published while the game prepares");
			Assert.That(feed.HasReceivers, Is.True, "the feed is bound before the game starts, so its snapshot is not missed");

			yield return host.Await(host.Plugin.StartGameAsync(CancellationToken.None), "start");
			Expect(universe, f => true, "a frame");
			Assert.That(_capture.Latest(universe).Take(8), Is.All.EqualTo((byte)0), "dark until the game's state is in");

			// The simulation thread's snapshot, then changes.
			Assert.That(feed.BeginSnapshot(), Is.True);
			feed.PublishSnapshot(RealtimeOutputKind.Solenoid, 1, 255);
			feed.PublishSnapshot(RealtimeOutputKind.Lamp, 2, 0);
			feed.EndSnapshot();
			Expect(universe, f => f[0] == 255, "the snapshot shows");
			feed.Publish(RealtimeOutputKind.Lamp, 2, 1);
			feed.Publish(RealtimeOutputKind.Switch, 3, 1);
			Expect(universe, f => f[0] == 255 && f[1] == 128 && f[2] == 255, "changes show");

			// Table and PUP triggers.
			host.Triggers.SetEvent(101, 1);
			host.Triggers.SetNamed("$knocker", 1);
			Expect(universe, f => f[3] == 255 && f[4] == 255, "events and named elements show");

			host.Plugin.PauseChanged(true);
			var mark = _capture.Count(universe);
			Expect(universe, f => f.Take(8).All(v => v == 0), "pause darkens", mark);
			feed.Publish(RealtimeOutputKind.Solenoid, 1, 0);
			host.Plugin.PauseChanged(false);
			mark = _capture.Count(universe);
			Expect(universe, f => f[0] == 0 && f[1] == 128 && f[2] == 255, "resume shows the current state", mark);

			yield return host.Await(host.Plugin.StopGameAsync(CancellationToken.None), "stop");
			Assert.That(host.Triggers, Is.Null, "the triggers are withdrawn on stop");
			yield return host.Await(host.Plugin.Quiescence, "quiescence");
			Assert.That(_capture.Latest(universe).Take(8), Is.All.EqualTo((byte)0), "stop turns everything off");
			AssertDofIsFree("DOF is free for the next game");
		}

		[UnityTest]
		public IEnumerator TurnsTheCabinetOffWhenTheFeedLostValues()
		{
			const int universe = 321;
			var host = Host();
			host.Import(universe, "vpetest,S1");
			var feed = host.PublishFeed();
			yield return host.Await(host.Plugin.PrepareGameAsync(host.Game(), CancellationToken.None), "prepare");
			yield return host.Await(host.Plugin.StartGameAsync(CancellationToken.None), "start");
			Assert.That(feed.BeginSnapshot(), Is.True);
			feed.PublishSnapshot(RealtimeOutputKind.Solenoid, 1, 255);
			feed.EndSnapshot();
			Expect(universe, f => f[0] == 255, "the snapshot shows");

			var mark = _capture.Count(universe);
			feed.Publish(RealtimeOutputKind.Overflow, RealtimeOutputOverflow.Outputs, 5);
			Expect(universe, f => f[0] == 0, "an overflow darkens the cabinet", mark);
			var status = new PluginStatusWriter();
			host.Plugin.DescribeStatus(status);
			Assert.That(status.Lines[0].Value, Does.StartWith("off:"));
			Assert.That(host.Plugin.Quiescence.IsCompleted, Is.False, "DOF stays, dark, until the game ends");

			mark = _capture.Count(universe);
			feed.Publish(RealtimeOutputKind.Solenoid, 1, 0);
			feed.Publish(RealtimeOutputKind.Solenoid, 1, 255);
			Assert.That(_capture.WaitFor(universe, f => f[0] != 0, mark, 500), Is.Null, "and it stays dark");

			yield return host.Await(host.Plugin.StopGameAsync(CancellationToken.None), "stop");
			yield return host.Await(host.Plugin.Quiescence, "quiescence");
			Assert.That(_capture.Latest(universe)[0], Is.EqualTo((byte)0));
			AssertDofIsFree("the stop frees DOF");
		}

		[UnityTest]
		public IEnumerator KeepsTheDevicesUntilDofIsFreed()
		{
			var native = Blocking();
			var host = Host(_ => native);
			host.Import(330, "vpetest,S1", "COM7");
			host.PublishFeed();
			yield return host.Await(host.Plugin.PrepareGameAsync(host.Game(), CancellationToken.None), "prepare");
			Assert.That(host.Plugin.LeaseKeys, Is.EqualTo(new[] { "serial:COM7" }));
			Assert.That(host.Leases.Owner("serial:COM7"), Is.EqualTo(DofPluginFactory.Id), "the serial port is reserved before DOF opens it");
			yield return host.Await(host.Plugin.StartGameAsync(CancellationToken.None), "start");

			native.FinishAllowed.Reset();
			var stop = host.Plugin.StopGameAsync(CancellationToken.None);
			Assert.That(native.FinishStarted.Wait(TimeSpan.FromSeconds(5)), Is.True, "DOF finishes");
			for (var i = 0; i < 10; i++) {
				host.Scheduler.Pump();
				yield return null;
			}
			Assert.That(stop.IsCompleted, Is.False, "the stop waits for DOF to finish");
			Assert.That(host.Plugin.Quiescence.IsCompleted, Is.False);
			Assert.That(host.Leases.Owner("serial:COM7"), Is.EqualTo(DofPluginFactory.Id), "the port stays reserved while DOF may still use it");
			AssertDofIsHeld("no other DOF instance can start");

			native.FinishAllowed.Set();
			yield return host.Await(stop, "stop");
			yield return host.Await(host.Plugin.Quiescence, "quiescence");
			Assert.That(native.Disposed, Is.True);
			var calls = native.Calls;
			Assert.That(calls.Skip(calls.Count - 3), Is.EqualTo(new[] { "gate:latched", "finish", "dispose" }), "the stop latches the outputs off before DOF finishes");
			Assert.That(host.Leases.Owner("serial:COM7"), Is.Null, "released once DOF is freed");
			AssertDofIsFree("DOF is free once it finished");
		}

		[UnityTest]
		public IEnumerator EmergencyStopDarkensAndReleasesOnQuiescence()
		{
			var native = Blocking();
			var host = Host(_ => native);
			host.Import(331, "vpetest,S1", "COM8");
			host.PublishFeed();
			yield return host.Await(host.Plugin.PrepareGameAsync(host.Game(), CancellationToken.None), "prepare");
			yield return host.Await(host.Plugin.StartGameAsync(CancellationToken.None), "start");

			native.FinishAllowed.Reset();
			host.Plugin.EmergencyStop();
			Assert.That(host.Triggers, Is.Null, "the triggers are withdrawn at once");
			Assert.That(native.FinishStarted.Wait(TimeSpan.FromSeconds(5)), Is.True);
			Assert.That(native.Calls.Last(c => c.StartsWith("gate:")), Is.EqualTo("gate:latched"), "the outputs are latched off before DOF finishes");
			Assert.That(host.Leases.Owner("serial:COM8"), Is.EqualTo(DofPluginFactory.Id), "kept until DOF is freed");
			host.Plugin.EmergencyStop();

			native.FinishAllowed.Set();
			yield return host.Await(host.Plugin.Quiescence, "quiescence");
			var calls = native.Calls;
			Assert.That(calls.Last(), Is.EqualTo("dispose"));
			Assert.That(calls.IndexOf("gate:latched"), Is.InRange(0, calls.IndexOf("finish")), "latched before DOF finishes");
			Assert.That(calls.Skip(calls.IndexOf("finish")).Where(c => c.StartsWith("gate:")), Is.All.EqualTo("gate:latched"), "and nothing opens it again");
			Assert.That(host.Leases.Owner("serial:COM8"), Is.Null);
			AssertDofIsFree("DOF is free once it finished");
		}

		[UnityTest]
		public IEnumerator RunsWithoutDofWhenAPortIsTaken()
		{
			var host = Host(_ => Blocking());
			host.Import(332, "vpetest,S1", "COM9");
			using (host.Leases.Acquire("serial:COM9", "org.visualpinball.dmd")) {
				yield return host.Await(host.Plugin.PrepareGameAsync(host.Game(), CancellationToken.None), "prepare");
				Assert.That(host.Plugin.Session, Is.Null, "no DOF for this game");
				Assert.That(host.Triggers, Is.Null);
				AssertDofIsFree("nothing is held");
				var status = new PluginStatusWriter();
				host.Plugin.DescribeStatus(status);
				Assert.That(status.Lines[0].Value, Does.Contain("COM9").And.Contain("org.visualpinball.dmd"));
			}
			yield return host.Await(host.Plugin.StopGameAsync(CancellationToken.None), "stop");
		}

		[Test]
		public void TestsAPortOutsideAGame()
		{
			var native = new RecordingTestNative();
			var host = Host();
			host.Factory.TestNativeFactory = _ => native;
			host.Factory.PulseDuration = TimeSpan.FromMilliseconds(20);
			host.Import(333, "vpetest,S1", "COM10", "\"Rom\",\"Flasher\"");
			var map = host.Factory.DescribeOutputsAsync("outputs", new PluginChoiceRequest(null, new PluginSettingsSnapshot(1), "windows"), CancellationToken.None).Result;
			var board = map.Boards.Single();
			Assert.That(board.Detail, Does.EndWith("directoutputconfig.ini"));
			Assert.That(board.Outputs.Count, Is.EqualTo(32), "device 1 stands for a LedWiz");
			Assert.That((board.Outputs[0].Id, board.Outputs[0].Number, board.Outputs[0].Label), Is.EqualTo(("1:1", 1, "Flasher")));
			Assert.That(board.Outputs.Skip(1).All(output => output.Label.Length == 0), Is.True, "the header names nothing else");
			Assert.That(map.TestUnavailableReason, Is.Empty);

			var result = Pulse(host);
			Assert.That(result.Success, Is.True, result.Message);
			Assert.That(native.Calls, Is.EqualTo(new[] { "gate:closed", "connect-tests:off", "init", "gate:closed", "confirmed", "1:1=255", "gate:open", "gate:closed", "1:1=0", "finish", "dispose" }),
				"DOF starts dark without connect tests, every unit confirms it, and only the tested port is let through");
			Assert.That(result.Message, Does.StartWith("Requested a pulse of 0").And.EndWith("02 s on output 1 of device 1: 1 controller acknowledged the gate opening. Delivery to the selected port is unconfirmed."));
			Assert.That(host.Leases.Owner("serial:COM10"), Is.Null, "released after the test");
			AssertDofIsFree("released after the test");

			using (host.Leases.Acquire("serial:COM10", "org.visualpinball.dmd")) {
				result = Pulse(host);
				Assert.That(result.Success, Is.False);
				Assert.That(result.Message, Does.Contain("org.visualpinball.dmd"));
			}
		}

		[Test]
		public void LogsTheToysAGameCantFire()
		{
			// a Pinscape with 16 outputs and no cabinet file, a row with toys up to port 22, as a tester had it
			var row = DofIniRow.Parse("[Config DOF]\nt2,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,S4/S5/S9,S6/S8,S46,S48,0,S2 600 I25\n", "t2");
			var columns = DofPlugin.Columns(row);
			Assert.That(columns, Is.EqualTo(new[] { (17, 1), (18, 1), (19, 1), (20, 1), (22, 1) }));
			var rows = new[] {
				new DofPlugin.DofRowPorts(51, "t2", "directoutputconfig51.ini", columns),
				new DofPlugin.DofRowPorts(30, "t2", "directoutputconfig30.ini", new[] { (1, 3) }),
			};
			var devices = new[] { new DofDevicePorts(51, new string('o', 16)) };
			Assert.That(DofPlugin.Unreachable(rows, devices, null), Is.EqualTo(new[] {
				"DOF row t2 of directoutputconfig51.ini puts toys on ports 17-20, 22 of device 51, which drive nothing (device 51 goes up to port 16), so those toys "
					+ "don't fire. DOF set up the board of device 51 with the outputs the board has.",
				"DOF row t2 of directoutputconfig30.ini puts toys on device 30, which DOF did not set up, so none of them fire: DOF found no board that is device 30.",
			}));
			// what a cabinet file maps fires; a toy a column's first port names takes the whole column
			devices = new[] { new DofDevicePorts(51, new string('o', 20) + "tt"), new DofDevicePorts(30, "t") };
			Assert.That(DofPlugin.Unreachable(rows, devices, "Cabinet.xml"), Is.Empty);
			Assert.That(DofPlugin.Unreachable(rows, new[] { new DofDevicePorts(51, new string('o', 16) + "-o-ooo") }, "Cabinet.xml"), Is.EqualTo(new[] {
				"DOF row t2 of directoutputconfig51.ini puts toys on ports 17, 19 of device 51, which drive nothing (device 51 goes up to port 22), so those toys don't fire.",
				"DOF row t2 of directoutputconfig30.ini puts toys on device 30, which DOF did not set up, so none of them fire: neither Cabinet.xml nor a board "
					+ "DOF found sets up a device 30.",
			}));
			// a colour on outputs needs all three; past a truncated description nothing is said
			var colour = new[] { new DofPlugin.DofRowPorts(1, "t2", "directoutputconfig.ini", new[] { (1, 3), (4, 3) }) };
			Assert.That(DofPlugin.Unreachable(colour, new[] { new DofDevicePorts(1, "ooooo") }, "Cabinet.xml"), Is.EqualTo(new[] {
				"DOF row t2 of directoutputconfig.ini puts toys on port 6 of device 1, which drive nothing (device 1 goes up to port 5), so those toys don't fire.",
			}));
			Assert.That(DofPlugin.Unreachable(colour, new[] { new DofDevicePorts(1, "ooooo+") }, "Cabinet.xml"), Is.Empty);
			Assert.That(DofPlugin.Unreachable(colour, new[] { new DofDevicePorts(1, "o-oooo+") }, "Cabinet.xml"), Is.EqualTo(new[] {
				"DOF row t2 of directoutputconfig.ini puts toys on port 2 of device 1, which drive nothing (the description of device 1 ends at port 6), so those toys don't fire.",
			}));
			// a colour across the end of a truncated description: its described ports still count
			Assert.That(DofPlugin.Unreachable(colour, new[] { new DofDevicePorts(1, "oooo-+") }, "Cabinet.xml"), Is.EqualTo(new[] {
				"DOF row t2 of directoutputconfig.ini puts toys on port 5 of device 1, which drive nothing (the description of device 1 ends at port 5), so those toys don't fire.",
			}));
			Assert.That(DofPlugin.Unreachable(colour, new[] { new DofDevicePorts(1, "ooot-+") }, "Cabinet.xml"), Is.Empty);

			// 0, OFF and only those fire nothing, whatever follows them; a colour takes three ports
			row = DofIniRow.Parse("[Config DOF]\nr,OFF 100,0/0,S1 Red,0 50,S2\n", "r");
			Assert.That(DofPlugin.Columns(row), Is.EqualTo(new[] { (3, 3), (7, 1) }));
			Assert.That(DofPlugin.Ports(new[] { 17, 18, 19, 20, 22 }), Is.EqualTo("ports 17-20, 22"));
			Assert.That(DofPlugin.Ports(new[] { 6 }), Is.EqualTo("port 6"));
			Assert.That(DofPlugin.Ports(new int[0]), Is.EqualTo("no ports"));
		}

		[Test]
		public void SaysWhyATestCantSetAPort()
		{
			var native = new RecordingTestNative { Ports = new[] { new DofDevicePorts(1, "ooooot-") } };
			var host = Host();
			host.Factory.TestNativeFactory = _ => native;
			host.Factory.PulseDuration = TimeSpan.FromMilliseconds(20);
			host.Import(371, "vpetest,S1", null, "\"Rom\",\"Flasher\"");
			Assert.That(Pulse(host, "1:1").Success, Is.True);
			native.Toy = new DofToy("LedWizEquivalent", "LedWizEquivalent 1");
			native.ToyStatus = DofStatus.NotSupported;
			Assert.That(Pulse(host, "1:6").Message, Is.EqualTo("On device 1, output 6 names LedWizEquivalent LedWizEquivalent 1, which a test can't light."));
			Assert.That(Pulse(host, "1:7").Message, Is.EqualTo("On device 1, output 7 is connected to no controller output. A game can't fire it either."));
			Assert.That(Pulse(host, "1:9").Message, Is.EqualTo("Device 1 goes up to output 7, so there is no output 9. A game can't fire it either."));
			native.Ports = new DofDevicePorts[0];
			Assert.That(Pulse(host, "1:1").Message, Is.EqualTo("DOF has no device 1: Cabinet.xml sets up no device 1, and DOF set up none for a board it found. A game can't fire its outputs either."));
			// a board that isn't there takes no part: that is what is said, not that no controller did
			native.Units = new string[0];
			native.Started = new DofController[0];
			Assert.That(Pulse(host, "1:1").Message, Is.EqualTo("DOF has no device 1: Cabinet.xml sets up no device 1, and DOF set up none for a board it found. A game can't fire its outputs either."));
			native.Ports = new[] { new DofDevicePorts(1, "o") };
			Assert.That(Pulse(host, "1:1").Message, Is.EqualTo("No controller took part, so nothing was turned on."));

			// without a cabinet file, DOF sets up the boards it finds
			Assert.That(DofPortTest.NotSettable(new DofDevicePorts[0], null, 51, 22, 22), Is.EqualTo("DOF has no device 51: it found no board that is device 51 "
				+ "(a Pinscape is device 50 plus its unit number, so this is unit 1). A game can't fire its outputs either."));
			Assert.That(DofPortTest.NotSettable(new DofDevicePorts[0], null, 30, 1, 1), Is.EqualTo("DOF has no device 30: it found no board that is device 30. "
				+ "A game can't fire its outputs either."));
			Assert.That(DofPortTest.NotSettable(new[] { new DofDevicePorts(51, new string('o', 16)) }, null, 51, 22, 5),
				Is.EqualTo("Device 51 goes up to port 16, so there is no port 22 (wired to output 5). A game can't fire it either."));
			Assert.That(DofPortTest.NotSettable(null, null, 51, 22, 22), Is.EqualTo("Device 51 has no output 22 DOF can set."), "DOF couldn't say");
			Assert.That(DofPortTest.NotSettable(new[] { new DofDevicePorts(51, "ooooooo+") }, null, 51, 8, 8), Is.EqualTo("Device 51 has no output 8 DOF can set."), "nor past what it describes");
		}

		[Test]
		public void LightsTheToyAPortNames()
		{
			var native = new RecordingTestNative { Ports = new[] { new DofDevicePorts(1, "ooooot-") } };
			var host = Host();
			host.Factory.TestNativeFactory = _ => native;
			host.Factory.PulseDuration = TimeSpan.FromMilliseconds(20);
			host.Import(372, "vpetest,S1", null, "\"Rom\",\"Flasher\"");
			var result = Pulse(host, "1:6");
			Assert.That(result.Success, Is.True, result.Message);
			Assert.That(native.Calls, Is.EqualTo(new[] { "gate:closed", "connect-tests:off", "init", "gate:closed", "confirmed", "toy 1:6=255", "gate:open", "gate:closed", "toy 1:6=0", "finish", "dispose" }),
				"the toy is lit and cleared where an output would be set, with the same gate");
			Assert.That(result.Message, Is.EqualTo("Requested to light LED strip Matrix1 on output 6 of device 1 for 0.02 s: 1 controller acknowledged the gate opening. "
				+ "Delivery to the toy is unconfirmed."));

			// another controller's acknowledgement doesn't say the toy's controller took part
			native.Units = new[] { "ArtNet 1" };
			native.FailedUnits = new[] { "Teensy" };
			result = Pulse(host, "1:6");
			Assert.That(result.Message, Is.EqualTo("Requested to light LED strip Matrix1 on output 6 of device 1 for 0.02 s: 1 controller acknowledged the gate opening. "
				+ "Delivery to the toy is unconfirmed. Teensy failed and took no part."));
			native.FailedUnits = new string[0];

			native.Calls.Clear();
			Assert.That(Pulse(host, "1:1").Success, Is.True);
			Assert.That(native.Calls, Does.Contain("1:1=255").And.Not.Contain("toy 1:1=255"), "a port that drives an output still sets it");

			native.SendsOpening = false;
			result = Pulse(host, "1:6");
			Assert.That(result.Success, Is.False);
			Assert.That(result.Message, Is.EqualTo("Requested to light LED strip Matrix1 on output 6 of device 1 for 0.02 s, but no controller confirmed writing it."));
			native.SendsOpening = true;
			var report = new DiagnosticsWriter();
			host.Factory.Describe(report);
			Assert.That(report.Entries.Single(e => e.Key == "test").Value, Does.StartWith("of 1:6 at ").And.EndWith(
				"Z: failed: Requested to light a toy on output 6 of device 1 for 0.02 s, but no controller confirmed writing it."), "the toy is the owner's to name");

			Assert.That(DofPortTest.ToyName(new DofToy("RGBLed", "Flasher")), Is.EqualTo("RGB LED Flasher"));
			Assert.That(DofPortTest.ToyName(new DofToy("Shaker", "")), Is.EqualTo("shaker"));
			Assert.That(DofPortTest.ToyName(new DofToy("SomeToy", "Topper")), Is.EqualTo("SomeToy Topper"), "a type without a name of its own");
			Assert.That(DofPortTest.ToyName(default), Is.EqualTo("toy"));
			AssertDofIsFree("released after the test");
		}

		[Test]
		public void TheOutputMapShowsRgbToysAsTheirChannels()
		{
			var host = Host();
			host.Import(349, "vpetest,S1,0,E2 White", null, "\"Rom\",\"Knocker\",\"\",\"Flasher\"");
			var map = host.Factory.DescribeOutputsAsync("outputs", new PluginChoiceRequest(null, new PluginSettingsSnapshot(1), "windows"), CancellationToken.None).Result;
			var outputs = map.Boards.Single().Outputs;
			Assert.That(outputs.Take(5).Select(o => (o.Number, o.Label, o.Channel)), Is.EqualTo(new[] {
				(1, "Knocker", PluginOutputChannel.None), (2, "", PluginOutputChannel.None),
				(3, "Flasher", PluginOutputChannel.Red), (4, "Flasher", PluginOutputChannel.Green), (5, "Flasher", PluginOutputChannel.Blue),
			}));
			Assert.That(outputs.Select(o => o.Number), Is.EqualTo(Enumerable.Range(1, 32)));
		}

		[Test]
		public void TurnsEveryOutputOffOutsideAGame()
		{
			var native = new RecordingTestNative();
			var host = Host();
			host.Factory.TestNativeFactory = _ => native;
			host.Import(335, "vpetest,S1");
			var result = host.Factory.RunActionAsync("all-off", new PluginChoiceRequest(null, new PluginSettingsSnapshot(1), "windows"), CancellationToken.None).Result;
			Assert.That(result.Success, Is.True, result.Message);
			Assert.That(result.Message, Is.EqualTo("DOF sent \"off\" to every output: 1 controller confirmed sending it."),
				"a controller confirms what it sent, such as an Art-Net packet, not what the device did");
			Assert.That(native.Calls, Is.EqualTo(new[] { "gate:closed", "connect-tests:off", "init", "gate:closed", "confirmed", "finish", "dispose" }), "DOF finishing turns every output off");
			AssertDofIsFree("released after the action");

			// DOF's auto-configuration may open the FT245R board the DMD plugin drives as PinDMD 1.
			native.Calls.Clear();
			host.Import(335, "vpetest,S1", autoConfig: true);
			using (host.Leases.Acquire(DofGameSetup.FtdiFamily, "org.visualpinball.dmd")) {
				result = host.Factory.RunActionAsync("all-off", new PluginChoiceRequest(null, new PluginSettingsSnapshot(1), "windows"), CancellationToken.None).Result;
				Assert.That(result.Success, Is.False);
				Assert.That(result.Message, Does.Contain("FTDI").And.Contain("org.visualpinball.dmd"));
				Assert.That(native.Calls, Is.Empty, "nothing is opened");
			}
		}

		private static PluginChoiceRequest Request(JObject settings = null, bool confirmed = false)
			=> new PluginChoiceRequest(null, new PluginSettingsSnapshot(1, settings ?? new JObject()), "windows") { Confirmed = confirmed };

		private static PluginActionResult ResetWiring(DofTestHost host, bool confirmed = true)
			=> host.Factory.RunActionAsync("reset-wiring", Request(confirmed: confirmed), CancellationToken.None).Result;

		private static IReadOnlyCollection<string> HiddenDeviceFields(DofTestHost host)
			=> host.Factory.DescribeAsync("devices", Request(), CancellationToken.None).Result.HiddenFields;

		private static IReadOnlyList<PluginOutput> Outputs(DofTestHost host)
			=> host.Factory.DescribeOutputsAsync("outputs", Request(), CancellationToken.None).Result.Boards.Single().Outputs;

		[Test]
		public void MovesToysForTheMapAndTheTests()
		{
			var native = new RecordingTestNative();
			var host = Host();
			host.Factory.TestNativeFactory = _ => native;
			host.Factory.PulseDuration = TimeSpan.FromMilliseconds(20);
			host.Import(361, "vpetest,S1,0,E2 White", null, "\"Rom\",\"Knocker\",\"\",\"Flasher\"");
			Assert.That(HiddenDeviceFields(host), Does.Contain("ResetWiring"), "nothing to reset yet");

			// the output a toy moves to gives what it drove to the output the toy leaves
			var moved = Assign(host, "1:2", "p1");
			Assert.That(moved.Success, Is.True, moved.Message);
			var outputs = Outputs(host);
			Assert.That(outputs.Take(2).Select(o => (o.Number, o.Id, o.Label, o.Note)), Is.EqualTo(new[] { (1, "1:2", "", "Moved from 2"), (2, "1:1", "Knocker", "Moved from 1") }));
			Assert.That(File.Exists(Path.Combine(host.Factory.Store.Root, DofOutputWiring.FileName)), Is.True, "kept with the configurations");
			Assert.That(HiddenDeviceFields(host), Does.Not.Contain("ResetWiring"));

			// A test pulses the port, which DOF routes to the output it is cabled to.
			var pulse = Pulse(host, "1:1");
			Assert.That(pulse.Success, Is.True, pulse.Message);
			Assert.That(native.Calls.IndexOf("map:1:2,1"), Is.InRange(0, native.Calls.IndexOf("init")), "the wiring is set before DOF starts");
			Assert.That(pulse.Message, Does.Contain("on output 2 of device 1"), "named after the output it drives");

			// An RGB toy moves as a whole.
			Assert.That(Assign(host, "1:4", "p1").Message, Does.Contain("would split Flasher"));
			moved = Assign(host, "1:6", "p3");
			Assert.That(moved.Success, Is.True, moved.Message);
			outputs = Outputs(host);
			Assert.That(outputs.Skip(5).Take(3).Select(o => (o.Number, o.Label, o.Channel)), Is.EqualTo(new[] {
				(6, "Flasher", PluginOutputChannel.Red), (7, "Flasher", PluginOutputChannel.Green), (8, "Flasher", PluginOutputChannel.Blue),
			}));
			Assert.That(outputs.Skip(2).Take(3).Select(o => o.Id), Is.EqualTo(new[] { "1:6", "1:7", "1:8" }));

			// it asks first, as it can't be undone
			var reset = ResetWiring(host, false);
			Assert.That(reset.Confirmation, Is.Not.Null);
			Assert.That(File.Exists(Path.Combine(host.Factory.Store.Root, DofOutputWiring.FileName)), Is.True, "nothing reset before the user agrees");
			reset = ResetWiring(host);
			Assert.That(reset.Success, Is.True, reset.Message);
			Assert.That(Outputs(host).Select(o => o.Id), Is.EqualTo(Enumerable.Range(1, 32).Select(p => "1:" + p)));
			Assert.That(Outputs(host).All(o => o.Note.Length == 0), Is.True);
			Assert.That(File.Exists(Path.Combine(host.Factory.Store.Root, DofOutputWiring.FileName)), Is.False);
			Assert.That(HiddenDeviceFields(host), Does.Contain("ResetWiring"));
			reset = ResetWiring(host, false);
			Assert.That((reset.Success, reset.Confirmation), Is.EqualTo((false, (PluginConfirmation)null)), "nothing left to reset, nor to ask about");
		}

		[Test]
		public void AnRgbToyTheHeaderDoesNotNameIsChosenByItsOutputs()
		{
			var host = Host();
			host.Import(373, "vpetest,S1,0,E2 White", null, "\"Rom\",\"Knocker\"");
			var board = Board(host);
			Assert.That(board.Toys.Select(t => (t.Id, t.Label, t.Rgb)), Is.EqualTo(new[] { ("p1", "Knocker", false), ("p3", "RGB toy of outputs 3–5", true) }));
			Assert.That(board.Outputs.Take(5).Select(o => o.Toy), Is.EqualTo(new[] { "p1", "", "p3", "p3", "p3" }));
			var moved = Assign(host, "1:10", "p3");
			Assert.That(moved.Success, Is.True, moved.Message);
			Assert.That(Board(host).Outputs.Skip(9).Take(3).Select(o => (o.Id, o.Channel)), Is.EqualTo(new[] {
				("1:3", PluginOutputChannel.Red), ("1:4", PluginOutputChannel.Green), ("1:5", PluginOutputChannel.Blue) }));

			// named without rewiring, and back to the configuration's by its name in the list, or no name
			var named = host.Factory.DescribeOutputAsync("outputs", "1:3", "Undercab", true, Request(), CancellationToken.None).Result;
			Assert.That(named.Success, Is.True, named.Message);
			Assert.That(Board(host).Outputs[9].Note, Is.EqualTo("Moved from 3 · Was an RGB toy"));
			named = host.Factory.DescribeOutputAsync("outputs", "1:3", "", false, Request(), CancellationToken.None).Result;
			Assert.That((named.Success, named.Message), Is.EqualTo((true, "Outputs 10 to 12 are the configuration's RGB toy again. What drives and fires them stays as it is.")));
			Assert.That(File.Exists(Path.Combine(host.Factory.Store.Root, DofPortNames.FileName)), Is.False);
			Assert.That(host.Factory.DescribeOutputAsync("outputs", "1:3", "Undercab", true, Request(), CancellationToken.None).Result.Success, Is.True);
			named = host.Factory.DescribeOutputAsync("outputs", "1:3", "RGB toy of outputs 3–5", true, Request(), CancellationToken.None).Result;
			Assert.That(named.Success, Is.True, named.Message);
			Assert.That(File.Exists(Path.Combine(host.Factory.Store.Root, DofPortNames.FileName)), Is.False);
		}

		[Test]
		public void AnRgbToyANewConfigurationPutsApartIsPutBackTogether()
		{
			var host = Host();
			host.Import(364, "vpetest,S1,S2", null, "\"Rom\",\"Knocker\",\"Shaker\"");
			Assert.That(Assign(host, "1:5", "p2").Success, Is.True);
			host.Import(364, "vpetest,E2 White", null, "\"Rom\",\"Flasher\"");
			var outputs = Outputs(host);
			Assert.That(outputs.Take(5).Select(o => o.Channel), Is.EqualTo(new[] {
				PluginOutputChannel.Red, PluginOutputChannel.None, PluginOutputChannel.Blue, PluginOutputChannel.None, PluginOutputChannel.Green,
			}), "the green drives output 5");
			Assert.That(outputs[1].Id, Is.EqualTo("1:5"), "port 5 drives output 2");
			var moved = Assign(host, "1:1", "p1");
			Assert.That(moved.Success, Is.True, "the green goes back between its red and blue: " + moved.Message);
			Assert.That(Outputs(host).Take(3).Select(o => o.Channel), Is.EqualTo(new[] { PluginOutputChannel.Red, PluginOutputChannel.Green, PluginOutputChannel.Blue }));
		}

		private static PluginActionResult Assign(DofTestHost host, string output, string toy)
			=> host.Factory.AssignOutputAsync("outputs", output, toy, Request(), CancellationToken.None).Result;

		private static PluginActionResult AddToy(DofTestHost host, string output, string name, bool rgb = false)
			=> host.Factory.AddToyAsync("outputs", output, name, rgb, Request(), CancellationToken.None).Result;

		private static PluginOutputBoard Board(DofTestHost host)
			=> host.Factory.DescribeOutputsAsync("outputs", Request(), CancellationToken.None).Result.Boards.Single();

		private static PluginActionResult SetRgb(DofTestHost host, string output, bool rgb)
			=> host.Factory.SetToyRgbAsync("outputs", output, rgb, Request(), CancellationToken.None).Result;

		private static PluginActionResult Light(DofTestHost host, string output, byte red, byte green, byte blue)
			=> host.Factory.TestOutputColorAsync("outputs", output, red, green, blue, Request(), CancellationToken.None).Result;

		private static PluginActionResult Describe(DofTestHost host, string output, string name, bool rgb = false)
			=> host.Factory.DescribeOutputAsync("outputs", output, name, rgb, Request(), CancellationToken.None).Result;

		[Test]
		public void AnOutputIsNamedWithoutRewiring()
		{
			var host = Host();
			host.Import(374, "vpetest,S1,0,E2 White,S2,S3", null, "\"Rom\",\"Knocker\",\"\",\"Flasher\",\"\",\"\",\"Bumper\",\"Sling\"");
			string Shown(int skip, int take) => string.Join(";", Board(host).Outputs.Skip(skip).Take(take).Select(o => $"{o.Id}={o.Label}/{o.Channel}/{o.Note}"));

			// the configuration has the wrong toy on output 6: it is named, and the port still drives it
			var named = Describe(host, "1:6", " Shaker ");
			Assert.That(named.Success, Is.True, named.Message);
			Assert.That(named.Message, Is.EqualTo("Output 6 is Shaker now. What drives and fires it stays as it is."));
			Assert.That(Shown(5, 1), Is.EqualTo("1:6=Shaker/None/Was Bumper"));
			Assert.That(File.Exists(Path.Combine(host.Factory.Store.Root, DofOutputWiring.FileName)), Is.False, "nothing rewired");
			Assert.That(Board(host).Toys.Select(t => t.Label), Does.Contain("Shaker").And.Not.Contain("Bumper"));
			Assert.That(HiddenDeviceFields(host), Does.Not.Contain("ResetWiring"), "a name to reset");
			// the game's page names it too
			Assert.That(GameOutputs(host).Boards.Single().Outputs.Single(o => o.Id == "1:6").Label, Is.EqualTo("Shaker"));

			// an RGB toy takes the next two outputs, and gives them back as a toy of one output
			named = Describe(host, "1:6", "Shaker", true);
			Assert.That(named.Success, Is.True, named.Message);
			Assert.That(named.Message, Does.StartWith("Outputs 6 to 8 are Shaker now, an RGB toy, in place of Sling."));
			Assert.That(Shown(5, 3), Is.EqualTo("1:6=Shaker/Red/Was Bumper;1:7=Shaker/Green/;1:8=Shaker/Blue/"));
			Assert.That(GameOutputs(host).Boards.Single().Outputs.Skip(5).Take(3).Select(o => (o.Label, o.Channel)), Is.EqualTo(new[] {
				("Shaker", PluginOutputChannel.None), ("Sling", PluginOutputChannel.None), ("", PluginOutputChannel.None) }), "the game's rows have a column for each");
			Assert.That(Describe(host, "1:7", "Fan").Message, Is.EqualTo("Output 7 is the green of Shaker: name the toy on output 6, its red."));
			Assert.That(Describe(host, "1:6", "Shaker").Success, Is.True);
			Assert.That(Shown(5, 2), Is.EqualTo("1:6=Shaker/None/Was Bumper;1:7=Sling/None/"));

			// the configuration's RGB toy stays one, and isn't split by one the user says is next to it
			Assert.That(Describe(host, "1:3", "Flasher").Message, Does.Contain("stays one"));
			Assert.That(Describe(host, "1:2", "Lamp", true).Message, Does.Contain("would split Flasher"));
			named = Describe(host, "1:3", "Undercab", true);
			Assert.That(named.Success, Is.True, named.Message);
			Assert.That(Shown(2, 1), Is.EqualTo("1:3=Undercab/Red/Was Flasher"));
			Assert.That(Describe(host, "1:31", "Lamp").Message, Does.StartWith("No configuration fires what output 31 drives"));

			// one that isn't cabled in a row with the next two is rewired, not named
			Assert.That(Assign(host, "1:9", "p1").Success, Is.True);
			Assert.That(Describe(host, "1:7", "Lamp", true).Message, Does.Contain("output 9 has what the configuration puts on output 1. Turn on Rewire"));
			// the name stays with the port where it moves
			Assert.That(Assign(host, "1:10", "p6").Success, Is.True);
			Assert.That(Board(host).Outputs.Single(o => o.Number == 10).Note, Is.EqualTo("Moved from 6 · Was Bumper"));
			var nothing = Assign(host, "1:12", null);
			Assert.That(nothing.Success, Is.True, nothing.Message);
			Assert.That(Describe(host, "1:-12", "Fan").Message, Does.StartWith("Nothing drives output 12"));

			// no toy; and what the configuration says is no name to keep
			Assert.That(Describe(host, "1:7", "").Message, Is.EqualTo("Output 7 has no toy now. What drives and fires it stays as it is."));
			Assert.That(Shown(6, 1), Is.EqualTo("1:7=/None/Was Sling"));
			Assert.That(Describe(host, "1:7", "Sling").Success, Is.True);
			Assert.That(Describe(host, "1:3", "Flasher", true).Success, Is.True);
			Assert.That(DofPortNames.Load(host.Factory.Store.Root).PortsOf(1), Is.EqualTo(new[] { 6 }));

			// a toy the user added is renamed
			Assert.That(AddToy(host, "1:20", "Gear").Success, Is.True);
			named = Describe(host, "1:" + DofToyNames.FirstPort, "Gear motor");
			Assert.That(named.Success, Is.True, named.Message);
			Assert.That(Board(host).Outputs.Single(o => o.Number == 20).Label, Is.EqualTo("Gear motor"));
			Assert.That(Describe(host, "1:" + DofToyNames.FirstPort, "").Success, Is.False, "taken off with Rewire");

			// the reset puts the names back too
			var reset = ResetWiring(host);
			Assert.That(reset.Success, Is.True, reset.Message);
			Assert.That(File.Exists(Path.Combine(host.Factory.Store.Root, DofPortNames.FileName)), Is.False);
			Assert.That(Shown(5, 1), Is.EqualTo("1:6=Bumper/None/"));
		}

		[Test]
		public void PutsTheNamesBackAsThePanelFoundThem()
		{
			var host = Host();
			host.Import(375, "vpetest,S1", null, "\"Rom\",\"Knocker\",\"Shaker\"");
			var snapshot = host.Factory.SnapshotOutputsAsync("outputs", Request(), CancellationToken.None).Result;
			Assert.That(Describe(host, "1:2", "Fan").Success, Is.True);
			var restored = host.Factory.RestoreOutputsAsync("outputs", snapshot, Request(), CancellationToken.None).Result;
			Assert.That(restored.Success, Is.True, restored.Message);
			Assert.That(Board(host).Outputs[1].Label, Is.EqualTo("Shaker"));
			Assert.That(File.Exists(Path.Combine(host.Factory.Store.Root, DofPortNames.FileName)), Is.False);
		}

		[Test]
		public void AnOutputIsGivenAToyOrNothing()
		{
			var native = new RecordingTestNative();
			var host = Host();
			host.Factory.TestNativeFactory = _ => native;
			host.Factory.PulseDuration = TimeSpan.FromMilliseconds(20);
			host.Import(365, "vpetest,S1,0,E2 White,S2", null, "\"Rom\",\"Knocker\",\"\",\"Flasher\",\"\",\"\",\"Shaker\"");
			var board = Board(host);
			Assert.That(board.Toys.Select(t => (t.Id, t.Label, t.Rgb)), Is.EqualTo(new[] { ("p1", "Knocker", false), ("p3", "Flasher", true), ("p6", "Shaker", false) }));
			Assert.That(board.AcceptsNewToys, Is.True);
			Assert.That(board.Outputs.Take(6).Select(o => o.Toy), Is.EqualTo(new[] { "p1", "", "p3", "p3", "p3", "p6" }));

			// the knocker is cabled to output 14: what 14 had goes where the knocker was
			var result = Assign(host, "1:14", "p1");
			Assert.That(result.Success, Is.True, result.Message);
			Assert.That(result.Message, Does.StartWith("Output 14 drives Knocker now."));
			var outputs = Board(host).Outputs;
			Assert.That((outputs[13].Label, outputs[13].Toy, outputs[13].Note), Is.EqualTo(("Knocker", "p1", "Moved from 1")));
			Assert.That(outputs[0].Id, Is.EqualTo("1:14"));
			// the ids stay the ports': port 1 drives output 14
			Assert.That(Assign(host, "1:1", "p1").Success, Is.False, "it is there already");

			// nothing: the shaker is on no output, still listed, and its output can't be tested
			result = Assign(host, "1:6", null);
			Assert.That(result.Success, Is.True, result.Message);
			Assert.That(result.Message, Does.StartWith("Output 6 drives nothing now: Shaker is on no output."));
			board = Board(host);
			Assert.That((board.Outputs[5].Id, board.Outputs[5].Label, board.Outputs[5].Toy), Is.EqualTo(("1:-6", "", "")));
			Assert.That(board.Toys.Select(t => t.Label), Does.Contain("Shaker"), "a toy on no output can be given one again");
			Assert.That(Pulse(host, "1:-6").Message, Does.Contain("Nothing drives output 6"));
			Assert.That(native.Calls, Is.Empty, "nothing is opened for it");
			Assert.That(Assign(host, "1:-6", null).Message, Does.StartWith("Output 6 drives nothing already."), "nothing to change");

			// a toy on no output: what its new output had drives nothing
			result = Assign(host, "1:2", "p6");
			Assert.That(result.Success, Is.True, result.Message);
			outputs = Board(host).Outputs;
			Assert.That((outputs[1].Label, outputs[1].Id), Is.EqualTo(("Shaker", "1:6")));
			Assert.That(outputs[5].Id, Is.EqualTo("1:-6"));

			// an RGB toy takes three outputs, and splits none
			Assert.That(Assign(host, "1:31", "p3").Message, Does.Contain("three outputs in a row"));
			Assert.That(Assign(host, "1:4", "p6").Message, Does.Contain("would split Flasher"));
			result = Assign(host, "1:20", "p3");
			Assert.That(result.Success, Is.True, result.Message);
			outputs = Board(host).Outputs;
			Assert.That(outputs.Skip(19).Take(3).Select(o => (o.Label, o.Channel)), Is.EqualTo(new[] {
				("Flasher", PluginOutputChannel.Red), ("Flasher", PluginOutputChannel.Green), ("Flasher", PluginOutputChannel.Blue) }));
			Assert.That(Assign(host, "1:4", null).Message, Does.StartWith("Outputs 20, 21, 22 drive nothing now: Flasher is on no output."));
			Assert.That(Assign(host, "1:1", "p9").Success, Is.False, "no such toy");

			// games get the outputs that drive nothing as -1
			Assert.That(Pulse(host, "1:6").Success, Is.True);
			Assert.That(native.Calls.Single(c => c.StartsWith("map:1:")), Does.Contain("-1"));

			var reset = ResetWiring(host);
			Assert.That(reset.Success, Is.True, reset.Message);
			Assert.That(Board(host).Outputs.Take(6).Select(o => o.Label), Is.EqualTo(new[] { "Knocker", "", "Flasher", "Flasher", "Flasher", "Shaker" }));
		}

		[Test]
		public void AnOutputIsGivenANewToy()
		{
			var host = Host();
			host.Import(366, "vpetest,S1", null, "\"Rom\",\"Knocker\",\"Shaker\"");
			var result = AddToy(host, "1:2", " Gear motor ");
			Assert.That(result.Success, Is.True, result.Message);
			Assert.That(result.Message, Does.StartWith("Output 2 drives Gear motor now; no configuration drives it yet. Shaker is on no output now."));
			var board = Board(host);
			Assert.That(board.Outputs.Count, Is.EqualTo(32), "the new toy's port stretches no board");
			Assert.That((board.Outputs[1].Label, board.Outputs[1].Note, board.Outputs[1].Id), Is.EqualTo(("Gear motor", "", "1:" + DofToyNames.FirstPort)));
			Assert.That(board.Toys.Select(t => (t.Id, t.Label)), Is.EqualTo(new[] { ("p1", "Knocker"), ("p2", "Shaker"), ("p" + DofToyNames.FirstPort, "Gear motor") }));
			Assert.That(File.Exists(Path.Combine(host.Factory.Store.Root, DofToyNames.FileName)), Is.True, "kept with the configurations");

			Assert.That(AddToy(host, "1:5", "gear MOTOR").Message, Does.Contain("has Gear motor already"));
			Assert.That(AddToy(host, "1:5", "  ").Success, Is.False);

			// kept across imports, and on no output after the wiring is undone, where it drives nothing
			host.Import(366, "vpetest,S1", null, "\"Rom\",\"Knocker\",\"Shaker\"");
			Assert.That(Board(host).Outputs[1].Label, Is.EqualTo("Gear motor"));
			Assert.That(ResetWiring(host).Success, Is.True);
			board = Board(host);
			Assert.That(board.Outputs[1].Label, Is.EqualTo("Shaker"));
			Assert.That(board.Toys.Select(t => t.Label), Does.Contain("Gear motor"));
			// back on an output; what it displaces goes on no output, not off the board where the toy was
			var back = Assign(host, "1:5", "p" + DofToyNames.FirstPort);
			Assert.That(back.Success, Is.True, back.Message);
			Assert.That(Board(host).Outputs.Count, Is.EqualTo(32));
			Assert.That(Board(host).Toys.Select(t => t.Label), Does.Contain("Shaker"));

			// a configuration that came to use the toy's port takes it: its name is no longer the port's
			var header = "\"Rom\",\"Knocker\",\"Shaker\"" + string.Concat(Enumerable.Repeat(",\"\"", DofToyNames.FirstPort - 3)) + ",\"Bell\"";
			host.Import(366, "vpetest,S1", null, header);
			Assert.That(Board(host).Toys.Select(t => t.Label), Does.Not.Contain("Gear motor"));
		}

		[Test]
		public void PutsTheOutputsBackAsThePanelFoundThem()
		{
			var host = Host();
			host.Import(369, "vpetest,S1,0,E2 White,S2", null, "\"Rom\",\"Knocker\",\"\",\"Flasher\",\"\",\"\",\"Shaker\"");
			Assert.That(Assign(host, "1:14", "p1").Success, Is.True);
			string Shown() => string.Join(";", Board(host).Outputs.Select(o => $"{o.Id}={o.Toy}/{o.Note}")) + "|" + string.Join(";", Board(host).Toys.Select(t => t.Label));
			var before = Shown();
			var wiring = File.ReadAllBytes(Path.Combine(host.Factory.Store.Root, DofOutputWiring.FileName));
			var snapshot = host.Factory.SnapshotOutputsAsync("outputs", Request(), CancellationToken.None).Result;

			// what the panel changes: a toy moved, a new one added
			Assert.That(Assign(host, "1:2", "p6").Success, Is.True);
			Assert.That(AddToy(host, "1:6", "Gear motor").Success, Is.True);
			Assert.That(Shown(), Is.Not.EqualTo(before));

			var restored = host.Factory.RestoreOutputsAsync("outputs", snapshot, Request(), CancellationToken.None).Result;
			Assert.That(restored.Success, Is.True, restored.Message);
			Assert.That(restored.Message, Does.StartWith("The outputs drive what they did before."));
			Assert.That(Shown(), Is.EqualTo(before), "the new toy is gone too");
			Assert.That(File.ReadAllBytes(Path.Combine(host.Factory.Store.Root, DofOutputWiring.FileName)), Is.EqualTo(wiring));
			Assert.That(File.Exists(Path.Combine(host.Factory.Store.Root, DofToyNames.FileName)), Is.False, "no toys were added before");
			Assert.That(host.Factory.RestoreOutputsAsync("outputs", snapshot, Request(), CancellationToken.None).Result.Message, Is.EqualTo("Nothing was changed."));
			// the store took another folder meanwhile: these files aren't its own
			var elsewhere = new DofPluginFactory(Path.Combine(host.Factory.Store.Root, "elsewhere"));
			var refused = elsewhere.RestoreOutputsAsync("outputs", snapshot, Request(), CancellationToken.None).Result;
			Assert.That((refused.Success, refused.Message), Is.EqualTo((false, "The outputs were in another folder then, so nothing was put back.")));
			Assert.That(File.Exists(Path.Combine(elsewhere.Store.Root, DofOutputWiring.FileName)), Is.False);

			// a game's triggers, apart from the outputs
			var triggers = host.Factory.SnapshotOutputsAsync(DofPluginFactory.GameOutputsProvider, GameRequest(), CancellationToken.None).Result;
			Assert.That(SetTrigger(host, "1:1", "S28").Success, Is.True);
			Assert.That(host.Factory.RestoreOutputsAsync("outputs", triggers, Request(), CancellationToken.None).Result.Success, Is.False, "another field's");
			Assert.That(host.Factory.RestoreOutputsAsync(DofPluginFactory.GameOutputsProvider, "garbage", GameRequest(), CancellationToken.None).Result.Success, Is.False);
			Assert.That(GameOutputs(host).Boards.Single().Outputs.Single(o => o.Id == "1:1").Trigger, Is.EqualTo("S28"), "nothing put back from what isn't a snapshot");
			restored = host.Factory.RestoreOutputsAsync(DofPluginFactory.GameOutputsProvider, triggers, GameRequest(), CancellationToken.None).Result;
			Assert.That(restored.Success, Is.True, restored.Message);
			Assert.That(GameOutputs(host).Boards.Single().Outputs.Single(o => o.Id == "1:1").Trigger, Is.EqualTo("S1"));
			Assert.That(File.Exists(Path.Combine(host.Factory.Store.Root, DofGameTriggers.FileName)), Is.False);
			Assert.That(Shown(), Is.EqualTo(before), "the outputs stay as they are");

			// another game's trigger saved meanwhile stays: the file is the games', the snapshot this one's
			triggers = host.Factory.SnapshotOutputsAsync(DofPluginFactory.GameOutputsProvider, GameRequest(), CancellationToken.None).Result;
			Assert.That(SetTrigger(host, "1:1", "S28").Success, Is.True);
			DofGameTriggers.Load(host.Factory.Store.Root).With("othergame", 369, 2, "S5").Save(host.Factory.Store.Root);
			restored = host.Factory.RestoreOutputsAsync(DofPluginFactory.GameOutputsProvider, triggers, GameRequest(), CancellationToken.None).Result;
			Assert.That(restored.Success, Is.True, restored.Message);
			Assert.That(GameOutputs(host).Boards.Single().Outputs.Single(o => o.Id == "1:1").Trigger, Is.EqualTo("S1"));
			var kept = DofGameTriggers.Load(host.Factory.Store.Root);
			Assert.That((kept.SettingOf("othergame", 369, 2), kept.Of("vpetest", 369).Count), Is.EqualTo(("S5", 0)));
		}

		[Test]
		public void AnOutputIsGivenANewRgbToy()
		{
			var host = Host();
			host.Import(370, "vpetest,S1", null, "\"Rom\",\"Knocker\",\"Shaker\"");
			var lamp = DofToyNames.FirstPort;
			var result = AddToy(host, "1:4", " Lamp ", true);
			Assert.That(result.Success, Is.True, result.Message);
			Assert.That(result.Message, Does.StartWith("Outputs 4 to 6 drive Lamp now, an RGB toy; no configuration drives it yet."));
			var board = Board(host);
			Assert.That(board.Outputs.Skip(3).Take(3).Select(o => (o.Id, o.Label, o.Channel)), Is.EqualTo(new[] {
				("1:" + lamp, "Lamp", PluginOutputChannel.Red), ("1:" + (lamp + 1), "Lamp", PluginOutputChannel.Green), ("1:" + (lamp + 2), "Lamp", PluginOutputChannel.Blue) }));
			Assert.That(board.Toys.Single(t => t.Label == "Lamp").Rgb, Is.True);
			Assert.That(File.ReadAllText(Path.Combine(host.Factory.Store.Root, DofToyNames.FileName)), Does.Contain($"1:{lamp}:rgb=Lamp"));

			// a toy of one output takes a port past the RGB toy's three
			Assert.That(AddToy(host, "1:8", "Gear motor").Success, Is.True);
			Assert.That(Board(host).Outputs[7].Id, Is.EqualTo("1:" + (lamp + 3)));
			Assert.That(AddToy(host, "1:31", "Beacon", true).Message, Does.Contain("too close to the end"));
			Assert.That(AddToy(host, "1:" + (lamp + 1), "Beacon").Message, Does.Contain("would split Lamp"));

			// it moves as a whole
			result = Assign(host, "1:20", "p" + lamp);
			Assert.That(result.Success, Is.True, result.Message);
			Assert.That(Board(host).Outputs.Skip(19).Take(3).Select(o => o.Channel), Is.EqualTo(new[] {
				PluginOutputChannel.Red, PluginOutputChannel.Green, PluginOutputChannel.Blue }));
			Assert.That(Assign(host, Board(host).Outputs[20].Id, "p1").Message, Does.Contain("would split Lamp"));
			Assert.That(Assign(host, Board(host).Outputs[0].Id, "p" + lamp).Success, Is.True, "all of it moves");
			Assert.That(Board(host).Outputs.Take(3).Select(o => (o.Label, o.Channel)), Is.EqualTo(new[] {
				("Lamp", PluginOutputChannel.Red), ("Lamp", PluginOutputChannel.Green), ("Lamp", PluginOutputChannel.Blue) }));

			// a game fires it with a colour, and the toy of one output without
			result = SetTrigger(host, "1:" + lamp, "S5 Red");
			Assert.That(result.Success, Is.True, result.Message);
			Assert.That(SetTrigger(host, "1:" + (lamp + 3), "S28 Blink").Success, Is.True);
			Assert.That(SetTrigger(host, "1:" + (lamp + 3), "S28 Red").Success, Is.False, "a colour fires an RGB toy only");
			var outputs = GameOutputs(host).Boards.Single().Outputs;
			Assert.That(outputs.Where(o => o.Label == "Lamp" && o.Channel == PluginOutputChannel.Red).Select(o => (o.Trigger, o.TriggerChanged)).Single(),
				Is.EqualTo(("S5 Red", true)));
			Assert.That(outputs.Single(o => o.Label == "Gear motor").Trigger, Is.EqualTo("S28 Blink"));
		}

		[Test]
		public void AnAddedToyBecomesAnRgbToyAndBack()
		{
			var host = Host();
			host.Import(370, "vpetest,S1", null, "\"Rom\",\"Knocker\",\"Shaker\"");
			var first = DofToyNames.FirstPort;
			Assert.That(AddToy(host, "1:4", "Beacon").Success, Is.True);
			Assert.That(AddToy(host, "1:8", "Gear motor").Success, Is.True);
			Assert.That(Board(host).Outputs[7].Id, Is.EqualTo("1:" + (first + 3)), "a toy of one output keeps the two ports after it free");
			var toys = Board(host).Toys;
			Assert.That(toys.Where(t => t.Label == "Beacon").Select(t => (t.Rgb, t.RgbChangeable)).Single(), Is.EqualTo((false, true)));
			Assert.That(toys.Single(t => t.Label == "Knocker").RgbChangeable, Is.False, "the configuration's toys are as it has them");

			var result = SetRgb(host, "1:" + first, true);
			Assert.That(result.Success, Is.True, result.Message);
			Assert.That(result.Message, Does.StartWith("Outputs 4 to 6 drive Beacon now, an RGB toy."));
			Assert.That(Board(host).Outputs.Skip(3).Take(3).Select(o => (o.Label, o.Channel)), Is.EqualTo(new[] {
				("Beacon", PluginOutputChannel.Red), ("Beacon", PluginOutputChannel.Green), ("Beacon", PluginOutputChannel.Blue) }));
			Assert.That(File.ReadAllText(Path.Combine(host.Factory.Store.Root, DofToyNames.FileName)), Does.Contain($"1:{first}:rgb=Beacon"));
			Assert.That(SetRgb(host, "1:" + first, true).Message, Does.Contain("an RGB toy already"));
			// a game's trigger without a colour fires it as an RGB toy and as one of one output
			Assert.That(SetTrigger(host, "1:" + first, "S28").Success, Is.True);
			Assert.That(GameOutputs(host).Boards.Single().Outputs.Single(o => o.Id == "1:" + first).Trigger, Is.EqualTo("S28 #FFFFFF"));

			// back by its green, which drives nothing then, nor does its blue
			result = SetRgb(host, "1:" + (first + 1), false);
			Assert.That(result.Success, Is.True, result.Message);
			var outputs = Board(host).Outputs;
			Assert.That((outputs[3].Label, outputs[3].Channel, outputs[4].Toy, outputs[5].Toy, outputs[4].Id), Is.EqualTo(("Beacon", PluginOutputChannel.None, "", "", "1:-5")));
			Assert.That(File.ReadAllText(Path.Combine(host.Factory.Store.Root, DofToyNames.FileName)), Does.Contain($"1:{first}=Beacon"));
			var game = GameOutputs(host).Boards.Single().Outputs.Single(o => o.Id == "1:" + first);
			Assert.That((game.Trigger, game.Note), Is.EqualTo(("S28", "")), "the trigger still fires it");

			// not over another toy, nor past the board, nor a toy of the configuration
			Assert.That(Assign(host, "1:-6", "p1").Success, Is.True);
			Assert.That(SetRgb(host, "1:" + first, true).Message, Does.Contain("Output 6 drives Knocker"));
			Assert.That(Assign(host, "1:31", "p" + first).Success, Is.True);
			Assert.That(SetRgb(host, "1:" + first, true).Message, Does.Contain("the board ends at output 32"));
			Assert.That(SetRgb(host, "1:2", true).Message, Does.Contain("The configuration makes Shaker a toy of one output"));
			Assert.That(SetRgb(host, "1:-5", true).Success, Is.False, "an output that drives nothing");
		}

		[Test]
		public void AnRgbToyIsTestedInAColour()
		{
			var native = new RecordingTestNative();
			var host = Host();
			host.Factory.TestNativeFactory = _ => native;
			host.Factory.PulseDuration = TimeSpan.FromMilliseconds(20);
			host.Import(333, "vpetest,S1", "COM10", "\"Rom\",\"Flasher\"");
			var lamp = DofToyNames.FirstPort;
			Assert.That(AddToy(host, "1:4", "Lamp", true).Success, Is.True);
			native.Calls.Clear();

			// by any of its three outputs
			var result = Light(host, "1:" + (lamp + 1), 255, 128, 0);
			Assert.That(result.Success, Is.True, result.Message);
			Assert.That(native.Calls.SkipWhile(c => c != "confirmed").Skip(1).TakeWhile(c => c != "finish"), Is.EqualTo(new[] {
				$"1:{lamp}=255", $"1:{lamp + 1}=128", $"1:{lamp + 2}=0", "gate:open", "gate:closed", $"1:{lamp}=0", $"1:{lamp + 1}=0", $"1:{lamp + 2}=0" }));
			Assert.That(result.Message, Does.StartWith("Requested to light outputs 4, 5, 6 of device 1 for 0"));
			Assert.That(host.Leases.Owner("serial:COM10"), Is.Null, "released after the test");

			Assert.That(Light(host, "1:1", 255, 0, 0).Message, Does.Contain("drives no RGB toy"));
		}

		[Test]
		public void TheSerialPortsFollowTheCabinet()
		{
			var host = Host();
			host.Factory.SerialPortsFactory = () => new[] { ("COM3", "USB Serial Device") };
			host.Import(362, "vpetest,S1");
			var info = host.Factory.DescribeAsync("serial-ports", Request(), CancellationToken.None).Result;
			Assert.That(info.HiddenFields, Is.EqualTo(new[] { "SerialOverrides" }), "nothing to change without serial controllers");
			Assert.That(info.Summary, Is.EqualTo("None of your boards is set up on a serial port, so there is nothing to change here."));
			var saved = new JObject { ["SerialOverrides"] = new JArray(new JObject { ["Controller"] = "Teensy", ["Port"] = "COM9" }) };
			Assert.That(host.Factory.DescribeAsync("serial-ports", Request(saved), CancellationToken.None).Result.HiddenFields, Is.Empty, "saved ports stay to be removed");
			var unfinished = new JObject { ["SerialOverrides"] = new JArray(new JObject { ["Controller"] = "Teensy", ["Port"] = "" }) };
			Assert.That(host.Factory.DescribeAsync("serial-ports", Request(unfinished), CancellationToken.None).Result.HiddenFields, Is.Empty, "one without its port too");

			host.Import(362, "vpetest,S1", "COM10");
			info = host.Factory.DescribeAsync("serial-ports", Request(), CancellationToken.None).Result;
			Assert.That(info.HiddenFields, Is.Empty);
			Assert.That(info.Tone, Is.EqualTo(PluginInfoTone.Warning));
			Assert.That(info.Lines.Single(), Is.EqualTo(new KeyValuePair<string, string>("Teensy", "COM10 (TeensyStripController), which this computer does not have")));

			var controllers = host.Factory.DiscoverAsync("serial-controllers", Request(), CancellationToken.None).Result.Choices;
			Assert.That(controllers.Select(c => (c.Id, c.Label)), Is.EqualTo(new[] { ("Teensy", "Teensy (TeensyStripController)") }));
			var ports = host.Factory.DiscoverAsync("serial-port-names", Request(saved), CancellationToken.None).Result.Choices;
			Assert.That(ports.Select(c => (c.Id, c.Label)), Is.EqualTo(new[] { ("COM3", "COM3 · USB Serial Device"), ("COM9", "COM9 (not connected)") }));
		}

		[UnityTest]
		public IEnumerator GamesUseTheMovedToys()
		{
			const int universe = 363;
			var host = Host();
			host.Import(universe, "vpetest,S1,S2", null, "\"Rom\",\"Knocker\",\"Shaker\"");
			Assert.That(Assign(host, "1:2", "p1").Success, Is.True);
			var feed = host.PublishFeed();
			var game = host.Game();
			yield return host.Await(host.Plugin.PrepareGameAsync(game, CancellationToken.None), "prepare");
			yield return host.Await(host.Plugin.StartGameAsync(CancellationToken.None), "start");
			Assert.That(feed.BeginSnapshot(), Is.True);
			feed.PublishSnapshot(RealtimeOutputKind.Solenoid, 1, 255);
			feed.EndSnapshot();
			Expect(universe, f => f[1] == 255 && f[0] == 0, "solenoid 1 drives the output the port is cabled to");
			yield return host.Await(host.Plugin.StopGameAsync(CancellationToken.None), "stop");
			yield return host.Await(host.Plugin.Quiescence, "quiescence");
			AssertDofIsFree("DOF is free for the next test");
		}

		private static PluginActionResult RunAction(DofTestHost host, string action, CancellationToken cancellation = default)
			=> host.Factory.RunActionAsync(action, new PluginChoiceRequest(null, new PluginSettingsSnapshot(1), "windows"), cancellation).Result;

		private static PluginActionResult Pulse(DofTestHost host, string output = "1:1", CancellationToken cancellation = default)
			=> host.Factory.TestOutputAsync("outputs", output, new PluginChoiceRequest(null, new PluginSettingsSnapshot(1), "windows"), cancellation).Result;

		[Test]
		public void OpensTheGateOnlyOnceEveryControllerConfirmedItIsDark()
		{
			// A unit that confirms late, as a controller that is still connecting when DOF started.
			var native = new RecordingTestNative { ConfirmAfter = 5, Units = new[] { "Wemos 1" } };
			var host = Host();
			host.Factory.TestNativeFactory = _ => native;
			host.Factory.PulseDuration = TimeSpan.FromMilliseconds(20);
			host.Import(338, "vpetest,S1");
			var result = Pulse(host);
			Assert.That(result.Success, Is.True, result.Message);
			var calls = native.Calls;
			Assert.That(calls.IndexOf("confirmed"), Is.InRange(calls.IndexOf("init"), calls.IndexOf("1:1=255")));
			Assert.That(calls.IndexOf("gate:open"), Is.GreaterThan(calls.IndexOf("confirmed")), "a unit that confirmed the dark state has finished connecting");
		}

		[Test]
		public void RefusesTheTestWhileAControllerHasNotConfirmedItIsDark()
		{
			var native = new RecordingTestNative { ConfirmAfter = -1, Units = new[] { "Wemos 1", "UMX 1" } };
			var host = Host();
			host.Factory.TestNativeFactory = _ => native;
			host.Factory.ConfirmTimeout = TimeSpan.FromMilliseconds(100);
			host.Import(339, "vpetest,S1");
			var result = Pulse(host);
			Assert.That(result.Success, Is.False);
			Assert.That(result.Message, Does.Contain("Wemos 1 and UMX 1").And.Contain("nothing was turned on"));
			Assert.That(native.Calls, Has.No.Member("gate:open").And.No.Member("1:1=255"), "the gate never opens");
			Assert.That(native.Calls.Skip(native.Calls.Count - 2), Is.EqualTo(new[] { "finish", "dispose" }));
			AssertDofIsFree("released after the test");
		}

		[Test]
		public void AllOffNamesTheControllersItCouldNotReach()
		{
			// A Teensy that did not connect: its unit failed, so DOF finishing says nothing about its outputs.
			var native = new RecordingTestNative { ConfirmAfter = 0, FailedUnits = new[] { "Teensy" } };
			var host = Host();
			host.Factory.TestNativeFactory = _ => native;
			host.Import(344, "vpetest,S1", "COM12");
			var result = RunAction(host, "all-off");
			Assert.That(result.Success, Is.False);
			Assert.That(result.Message, Does.Contain("Teensy failed").And.Contain("may still be on"));
			Assert.That(native.Calls, Does.Contain("finish"), "what DOF reaches is still turned off");

			var pending = new RecordingTestNative { ConfirmAfter = -1, Units = new[] { "Pinscape 1" } };
			host.Factory.TestNativeFactory = _ => pending;
			host.Factory.ConfirmTimeout = TimeSpan.FromMilliseconds(100);
			result = RunAction(host, "all-off");
			Assert.That(result.Success, Is.False);
			Assert.That(result.Message, Does.Contain("Pinscape 1 did not confirm"));
		}

		[Test]
		public void AllOffSucceedsOnlyWhenControllersTookPart()
		{
			// No unit registered, so nothing confirmed that its outputs are off.
			var native = new RecordingTestNative { Units = new string[0] };
			var host = Host();
			host.Factory.TestNativeFactory = _ => native;
			host.Import(346, "vpetest,S1");
			var result = RunAction(host, "all-off");
			Assert.That(result.Success, Is.False);
			Assert.That(result.Message, Is.EqualTo("No controller took part, so DOF turned nothing off."));

			// A controller of the cabinet DOF skipped registers no unit: only the comparison with the cabinet tells.
			host.Import(347, "vpetest,S1", "COM13");
			var skipped = new RecordingTestNative { Started = new[] { new DofController("ArtNet", "ArtNet 1", 512) } };
			host.Factory.TestNativeFactory = _ => skipped;
			result = RunAction(host, "all-off");
			Assert.That(result.Success, Is.False);
			Assert.That(result.Message, Is.EqualTo("DOF sent \"off\" to the outputs of the controllers it started: 1 controller confirmed sending it. "
				+ "Cabinet.xml also sets up Teensy, which DOF did not start: its outputs may still be on."));

			var none = new RecordingTestNative { Units = new string[0], Started = new DofController[0] };
			host.Factory.TestNativeFactory = _ => none;
			result = RunAction(host, "all-off");
			Assert.That(result.Success, Is.False);
			Assert.That(result.Message, Is.EqualTo("No controller took part, so DOF turned nothing off. "
				+ "Cabinet.xml also sets up ArtNet 1 and Teensy, which DOF did not start: their outputs may still be on."));
		}

		[Test]
		public void APulseNoControllerSentFails()
		{
			// The tested port's board is mapped but unplugged: its unit failed, and no other unit takes part.
			var unplugged = new RecordingTestNative { Units = new string[0], FailedUnits = new[] { "PacUIO" } };
			var host = Host();
			host.Factory.TestNativeFactory = _ => unplugged;
			host.Factory.PulseDuration = TimeSpan.FromMilliseconds(20);
			host.Import(348, "vpetest,S1");
			var result = Pulse(host);
			Assert.That(result.Success, Is.False);
			Assert.That(result.Message, Is.EqualTo("No controller can send the pulse: PacUIO failed, so nothing was turned on."));
			Assert.That(unplugged.Calls, Has.No.Member("gate:open"));

			// The units confirmed the dark state but failed to write the opening.
			var failing = new RecordingTestNative { SendsOpening = false };
			host.Factory.TestNativeFactory = _ => failing;
			result = Pulse(host);
			Assert.That(result.Success, Is.False);
			Assert.That(result.Message, Does.StartWith("Requested a pulse of ").And.EndWith(" on output 1 of device 1, but no controller confirmed writing it."));

			// One board wrote the opening while another, maybe the tested port's, failed: the result counts only what
			// was written and names the failed board, without claiming the port got the pulse.
			var mixed = new RecordingTestNative { Units = new[] { "ArtNet 1" }, FailedUnits = new[] { "PacUIO" } };
			host.Factory.TestNativeFactory = _ => mixed;
			result = Pulse(host);
			Assert.That(result.Success, Is.True, result.Message);
			Assert.That(result.Message, Does.StartWith("Requested a pulse of ")
				.And.EndWith(" on output 1 of device 1: 1 controller acknowledged the gate opening. Delivery to the selected port is unconfirmed. PacUIO failed and took no part."));
			Assert.That(result.Message, Does.Not.Contain("Sent").And.Not.Contain("turned on"));
		}

		[Test]
		public void ACancelledTestSaysHowLongTheOutputWasOn()
		{
			var native = new RecordingTestNative();
			var host = Host();
			host.Factory.TestNativeFactory = _ => native;
			host.Factory.PulseDuration = TimeSpan.FromSeconds(10);
			host.Import(345, "vpetest,S1");
			using (var cancellation = new CancellationTokenSource()) {
				var watch = System.Diagnostics.Stopwatch.StartNew();
				var action = Task.Run(() => Pulse(host, "1:1", cancellation.Token));
				while (!native.Calls.Contains("gate:open") && watch.Elapsed < TimeSpan.FromSeconds(5)) {
					Thread.Sleep(5);
				}
				cancellation.Cancel();
				Assert.That(action.Wait(TimeSpan.FromSeconds(5)), Is.True);
				Assert.That(action.Result.Success, Is.False);
				// The gate's time: the controller may not have delivered the opening before the gate closed again.
				Assert.That(action.Result.Message, Does.StartWith("Cancelled after ").And.Contain("the pulse to output 1 of device 1 was requested for 10 s."));
				Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)), "the pulse ended early");
			}
			Assert.That(native.Calls.Skip(native.Calls.Count - 4), Is.EqualTo(new[] { "gate:closed", "1:1=0", "finish", "dispose" }));
		}

		[Test]
		public void RefusesToTestOutputsBeforeThePlayerSharesItsReservations()
		{
			var native = new RecordingTestNative();
			var host = Host();
			host.Import(336, "vpetest,S1", "COM11");
			// The settings of a player that has not created the plugin yet: no game ran, so it has no device leases.
			var settingsOnly = new DofPluginFactory(host.Factory.Store.Root) { TestNativeFactory = _ => native, PulseDuration = TimeSpan.FromMilliseconds(20) };
			var request = new PluginChoiceRequest(null, new PluginSettingsSnapshot(1), "windows");
			var pulse = settingsOnly.TestOutputAsync("outputs", "1:1", request, CancellationToken.None).Result;
			var allOff = settingsOnly.RunActionAsync("all-off", request, CancellationToken.None).Result;
			Assert.That(settingsOnly.DescribeOutputsAsync("outputs", request, CancellationToken.None).Result.TestUnavailableReason, Is.EqualTo(DofPluginFactory.NoTestsYet));
			Assert.That((pulse.Success, pulse.Message), Is.EqualTo((false, DofPortTest.NoLeases)));
			Assert.That((allOff.Success, allOff.Message), Is.EqualTo((false, DofPortTest.NoLeases)));
			Assert.That(native.Calls, Is.Empty, "no device is opened without a reservation");
			AssertDofIsFree("nothing is held");
		}

		[Test]
		public void TestsOutputsBeforeAGameWithTheReservationsTheSettingsPageShares()
		{
			var native = new RecordingTestNative();
			var host = Host();
			host.Import(340, "vpetest,S1", "COM11");
			// The settings of a player that has not created the plugin yet, but passes its capabilities to the page.
			var settingsOnly = new DofPluginFactory(host.Factory.Store.Root) { TestNativeFactory = _ => native, PulseDuration = TimeSpan.FromMilliseconds(20) };
			var request = new PluginChoiceRequest(null, new PluginSettingsSnapshot(1), "windows") { Capabilities = host.Capabilities };
			Assert.That(settingsOnly.DescribeOutputsAsync("outputs", request, CancellationToken.None).Result.TestUnavailableReason, Is.Empty);
			// a host that shares its capabilities but no reservations: nothing to test with, whatever an earlier request brought
			var without = new PluginChoiceRequest(null, new PluginSettingsSnapshot(1), "windows") { Capabilities = new PluginCapabilities() };
			Assert.That(settingsOnly.DescribeOutputsAsync("outputs", without, CancellationToken.None).Result.TestUnavailableReason, Is.EqualTo(DofPluginFactory.NoTestsYet));
			Assert.That(settingsOnly.TestOutputAsync("outputs", "1:1", without, CancellationToken.None).Result.Message, Is.EqualTo(DofPortTest.NoLeases));
			using (host.Leases.Acquire("serial:COM11", "org.visualpinball.other")) {
				var held = settingsOnly.TestOutputAsync("outputs", "1:1", request, CancellationToken.None).Result;
				Assert.That(held.Success, Is.False, "the page's test respects what a game holds");
				Assert.That(native.Calls, Is.Empty);
			}
			var pulse = settingsOnly.TestOutputAsync("outputs", "1:1", request, CancellationToken.None).Result;
			Assert.That(pulse.Success, Is.True, pulse.Message);
			Assert.That(native.Calls, Does.Contain("1:1=255"));
			AssertDofIsFree("released after the test");
		}

		[UnityTest]
		public IEnumerator TurnsTheCabinetOffWhenTheFeedIsWithdrawn()
		{
			const int universe = 322;
			var host = Host();
			host.Import(universe, "vpetest,S1");
			var feed = host.PublishFeed();
			yield return host.Await(host.Plugin.PrepareGameAsync(host.Game(), CancellationToken.None), "prepare");
			yield return host.Await(host.Plugin.StartGameAsync(CancellationToken.None), "start");
			Assert.That(host.Plugin.FollowsFeed, Is.True);
			Assert.That(feed.BeginSnapshot(), Is.True);
			feed.PublishSnapshot(RealtimeOutputKind.Solenoid, 1, 255);
			feed.EndSnapshot();
			Expect(universe, f => f[0] == 255, "the snapshot shows");

			// The producer goes away with the solenoid on: DOF would show it on for the rest of the game.
			var mark = _capture.Count(universe);
			host.WithdrawFeed();
			Expect(universe, f => f[0] == 0, "withdrawing the feed darkens the cabinet", mark);
			var status = new PluginStatusWriter();
			host.Plugin.DescribeStatus(status);
			Assert.That(status.Lines[0].Value, Does.StartWith("off:"));
			Assert.That(host.Plugin.Quiescence.IsCompleted, Is.False, "DOF stays, dark, until the game ends");

			yield return host.Await(host.Plugin.StopGameAsync(CancellationToken.None), "stop");
			yield return host.Await(host.Plugin.Quiescence, "quiescence");
			Assert.That(_capture.Latest(universe)[0], Is.EqualTo((byte)0));
			AssertDofIsFree("the stop frees DOF");
		}

		[UnityTest]
		public IEnumerator IgnoresAnAbandonedSnapshotAttempt()
		{
			const int universe = 323;
			var host = Host();
			// S1 starts a two-second effect: shown from an abandoned attempt, it would outlive the attempt.
			host.Import(universe, "vpetest,S1 2000,S2");
			var feed = host.PublishFeed();
			yield return host.Await(host.Plugin.PrepareGameAsync(host.Game(), CancellationToken.None), "prepare");
			yield return host.Await(host.Plugin.StartGameAsync(CancellationToken.None), "start");
			Expect(universe, f => true, "a frame");
			var mark = _capture.Count(universe);

			Assert.That(feed.BeginSnapshot(), Is.True);
			feed.PublishSnapshot(RealtimeOutputKind.Solenoid, 1, 1);
			feed.AbortSnapshot();
			Assert.That(feed.BeginSnapshot(), Is.True, "the next attempt");
			feed.PublishSnapshot(RealtimeOutputKind.Solenoid, 1, 0);
			feed.PublishSnapshot(RealtimeOutputKind.Solenoid, 2, 0);
			feed.EndSnapshot();
			feed.Publish(RealtimeOutputKind.Solenoid, 2, 1);
			Expect(universe, f => f[1] == 255, "changes after the snapshot show", mark);
			Assert.That(_capture.WaitFor(universe, f => f[0] != 0, mark, 1000), Is.Null, "the abandoned attempt never reached DOF");

			yield return host.Await(host.Plugin.StopGameAsync(CancellationToken.None), "stop");
			yield return host.Await(host.Plugin.Quiescence, "quiescence");
		}

		[UnityTest]
		public IEnumerator FollowsAFeedInServiceManualNumbers()
		{
			const int universe = 350;
			var host = Host();
			host.Import(universe, "vpetest,S12,L160");
			var feed = host.PublishFeed(RealtimeOutputNumbering.ServiceManual);
			yield return host.Await(host.Plugin.PrepareGameAsync(host.Game(), CancellationToken.None), "prepare");
			Assert.That(host.Plugin.FollowsFeed, Is.True);
			Assert.That(feed.HasReceivers, Is.True);
			yield return host.Await(host.Plugin.StartGameAsync(CancellationToken.None), "start");

			Assert.That(feed.BeginSnapshot(), Is.True);
			feed.PublishSnapshot(RealtimeOutputKind.Solenoid, 12, 0);
			feed.PublishSnapshot(RealtimeOutputKind.Lamp, 160, 0);
			feed.EndSnapshot();
			feed.Publish(RealtimeOutputKind.Solenoid, 12, 255);
			feed.Publish(RealtimeOutputKind.Lamp, 160, 255);
			Expect(universe, f => f[0] == 255 && f[1] == 255, "the manual's numbers reach the configuration's rows");

			yield return host.Await(host.Plugin.StopGameAsync(CancellationToken.None), "stop");
			yield return host.Await(host.Plugin.Quiescence, "quiescence");
		}

		[UnityTest]
		public IEnumerator FollowsOnlyTheTriggersOfAFeedItCannotRead()
		{
			var native = Blocking();
			var host = Host(_ => native);
			host.Import(337, "vpetest,S1,E101");
			var feed = host.PublishFeed("other");
			yield return host.Await(host.Plugin.PrepareGameAsync(host.Game(), CancellationToken.None), "prepare");
			Assert.That(host.Plugin.FollowsFeed, Is.False);
			Assert.That(feed.HasReceivers, Is.False, "not subscribed to numbers DOF would misread");
			yield return host.Await(host.Plugin.StartGameAsync(CancellationToken.None), "start");

			// No snapshot ever comes, so DOF must not wait for one.
			host.Triggers.SetEvent(101, 1);
			var watch = System.Diagnostics.Stopwatch.StartNew();
			while (!(native.Calls.Contains("gate:open") && native.Calls.Contains("E101=1")) && watch.Elapsed < TimeSpan.FromSeconds(5)) {
				host.Scheduler.Pump();
				yield return null;
			}
			Assert.That(native.Calls, Does.Contain("gate:open").And.Contain("E101=1"), "the outputs open for the table's triggers");

			yield return host.Await(host.Plugin.StopGameAsync(CancellationToken.None), "stop");
			yield return host.Await(host.Plugin.Quiescence, "quiescence");
		}

		private static PluginChoiceRequest GameRequest(string rom = "vpetest_l1")
			=> new PluginChoiceRequest(new GameIdentity("pinmame", rom), new PluginSettingsSnapshot(1), "windows");

		private static PluginOutputMap GameOutputs(DofTestHost host, string rom = "vpetest_l1")
			=> host.Factory.DescribeOutputsAsync(DofPluginFactory.GameOutputsProvider, GameRequest(rom), CancellationToken.None).Result;

		private static PluginActionResult SetTrigger(DofTestHost host, string output, string trigger, string rom = "vpetest_l1")
			=> host.Factory.SetTriggerAsync(DofPluginFactory.GameOutputsProvider, output, trigger, GameRequest(rom), CancellationToken.None).Result;

		[Test]
		public void ShowsWhatFiresTheToysInAGame()
		{
			var host = Host();
			host.Import(367, "vpetest,S1,0,E2 White", null, "\"Rom\",\"Knocker\",\"\",\"Flasher\"");
			var map = GameOutputs(host);
			Assert.That(map.TriggersEditable, Is.True);
			var board = map.Boards.Single();
			Assert.That((board.Toys.Count, board.AcceptsNewToys), Is.EqualTo((0, false)), "what drives an output is chosen for every game");
			Assert.That(board.Outputs.All(o => o.Toy.Length == 0), Is.True);
			Assert.That(board.Outputs.Take(5).Select(o => o.Trigger), Is.EqualTo(new[] { "S1", "", "E2 White", "", "" }), "an RGB toy's on its red");
			Assert.That(board.Outputs.Any(o => o.TriggerChanged), Is.False);

			var none = GameOutputs(host, "other_l1");
			Assert.That(none.Boards, Is.Empty);
			Assert.That(none.EmptyMessage, Does.Contain("no rows for other_l1"));
			Assert.That(none.TriggersEditable, Is.False);
		}

		[Test]
		public void ChangesWhatFiresAToyInAGame()
		{
			var host = Host();
			host.Import(368, "vpetest,S1,0,E2 White", null, "\"Rom\",\"Knocker\",\"\",\"Flasher\"");
			var result = SetTrigger(host, "1:1", " S28 Blink ");
			Assert.That(result.Success, Is.True, result.Message);
			Assert.That(result.Message, Does.StartWith("S28 Blink fires Knocker in vpetest now."));
			Assert.That(SetTrigger(host, "1:3", "L5").Success, Is.True, "an RGB toy fires in white without a colour");
			var outputs = GameOutputs(host).Boards.Single().Outputs;
			Assert.That(outputs.Take(3).Select(o => (o.Trigger, o.TriggerChanged)), Is.EqualTo(new[] { ("S28 Blink", true), ("", false), ("L5 #FFFFFF", true) }));
			Assert.That(GameOutputs(host, "vpetest_l2").Boards.Single().Outputs[0].Trigger, Is.EqualTo("S28 Blink"), "kept for the row, which other versions of the game share");

			Assert.That(SetTrigger(host, "1:1", "S1,S2").Message, Does.Contain("comma"));
			Assert.That(SetTrigger(host, "1:1", "S1 Red").Success, Is.False, "a colour fires an RGB toy only");
			Assert.That(SetTrigger(host, "1:-2", "S3").Success, Is.False, "nothing is on an output nothing drives");
			Assert.That(SetTrigger(host, "1:1", "S3", "other_l1").Message, Does.Contain("no rows for other_l1"));

			result = SetTrigger(host, "1:1", "");
			Assert.That(result.Message, Does.StartWith("Nothing fires Knocker in vpetest now."));
			Assert.That(GameOutputs(host).Boards.Single().Outputs[0].Trigger, Is.Empty);
			result = SetTrigger(host, "1:1", null);
			Assert.That(result.Message, Does.StartWith("Knocker fires as the configuration says in vpetest."));
			Assert.That(SetTrigger(host, "1:3", "E2 White").Success, Is.True);
			outputs = GameOutputs(host).Boards.Single().Outputs;
			Assert.That(outputs.Take(3).Select(o => (o.Trigger, o.TriggerChanged)), Is.EqualTo(new[] { ("S1", false), ("", false), ("E2 White", false) }),
				"what the configuration says is no change");
			Assert.That(File.Exists(Path.Combine(host.Factory.Store.Root, DofGameTriggers.FileName)), Is.False, "nothing is left changed");

			host.Import(368, "vpetest,S1,0,E2 White,S4", null, "\"Rom\",\"Knocker\",\"\",\"Flasher\",\"\",\"\",\"Shaker\"");
			Assert.That(SetTrigger(host, "1:6", "S9").Success, Is.True);
			host.Import(368, "vpetest,S1,0,E2 White,S5", null, "\"Rom\",\"Knocker\",\"\",\"Flasher\",\"\",\"\",\"Shaker\"");
			Assert.That(GameOutputs(host).Boards.Single().Outputs[5].Trigger, Is.EqualTo("S9"), "kept across imports");

			// a colour on a toy an import made a single one: the configuration's fires it, and the user's stays to reset
			Assert.That(SetTrigger(host, "1:3", "L5 Red").Success, Is.True);
			host.Import(368, "vpetest,S1,0,S7", null, "\"Rom\",\"Knocker\",\"\",\"Flasher\"");
			var flasher = GameOutputs(host).Boards.Single().Outputs[2];
			Assert.That((flasher.Trigger, flasher.TriggerChanged, flasher.Note), Is.EqualTo(("S7", true, "Yours doesn't fit")));
			Assert.That(SetTrigger(host, "1:3", null).Success, Is.True);
			flasher = GameOutputs(host).Boards.Single().Outputs[2];
			Assert.That((flasher.Trigger, flasher.TriggerChanged, flasher.Note), Is.EqualTo(("S7", false, "")));

			// one on a port that became the green of an RGB toy goes with the toy's reset
			Assert.That(SetTrigger(host, "1:4", "S8").Success, Is.True);
			host.Import(368, "vpetest,S1,0,E2 White", null, "\"Rom\",\"Knocker\",\"\",\"Flasher\"");
			flasher = GameOutputs(host).Boards.Single().Outputs[2];
			Assert.That((flasher.Trigger, flasher.TriggerChanged, flasher.Note), Is.EqualTo(("E2 White", true, "Yours doesn't fit")));
			Assert.That(SetTrigger(host, "1:3", null).Success, Is.True);
			Assert.That(SetTrigger(host, "1:6", null).Success, Is.True);
			Assert.That(File.Exists(Path.Combine(host.Factory.Store.Root, DofGameTriggers.FileName)), Is.False, "nothing is left of it");
		}

		[Test]
		public void OffersTheSolenoidsLampsAndSwitchesOfAPinMameGame()
		{
			var mappings = new VisualPinball.Unity.MappingConfig {
				Coils = new List<VisualPinball.Unity.CoilMapping> {
					new VisualPinball.Unity.CoilMapping { Id = "28", Description = "" },
					new VisualPinball.Unity.CoilMapping { Id = "28", Description = "Shaker" },
					new VisualPinball.Unity.CoilMapping { Id = "c_name", Description = "Not PinMAME's" },
				},
				Lamps = new List<VisualPinball.Unity.LampMapping> {
					new VisualPinball.Unity.LampMapping { Id = "12", Description = "Shoot again" },
					new VisualPinball.Unity.LampMapping { Id = "3", Source = VisualPinball.Engine.Game.Engines.LampSource.GI, Description = "Playfield" },
					new VisualPinball.Unity.LampMapping { Id = "5", IsCoil = true, Description = "Flasher" },
				},
				Switches = new List<VisualPinball.Unity.SwitchMapping> {
					new VisualPinball.Unity.SwitchMapping { Id = "25", Description = "Left outlane" },
				},
			};
			var outputs = DofPluginFactory.GameOutputsOf(mappings);
			Assert.That(outputs.Select(o => (o.Trigger, o.Label)), Is.EqualTo(new[] {
				("S5", "Flasher"), ("S28", "Shaker"), ("L12", "Shoot again"), ("G3", "Playfield"), ("W25", "Left outlane"),
			}));
			Assert.That(DofPluginFactory.GameOutputsOf(new VisualPinball.Unity.MappingConfig()), Is.Empty);
		}

		[Test]
		public void CountsAMappingTheTableNamesByTheNumberTheEngineDrivesItBy()
		{
			var mappings = new VisualPinball.Unity.MappingConfig {
				Coils = new List<VisualPinball.Unity.CoilMapping> {
					new VisualPinball.Unity.CoilMapping { Id = "7", Description = "Knocker" },
					new VisualPinball.Unity.CoilMapping { Id = "c_flipper_lower_right", Description = "Lower Right Flipper" },
					new VisualPinball.Unity.CoilMapping { Id = "c_unknown", Description = "Not driven by a number" },
				},
				Switches = new List<VisualPinball.Unity.SwitchMapping> {
					new VisualPinball.Unity.SwitchMapping { Id = "46", Description = "Top Right Standup Target" },
					new VisualPinball.Unity.SwitchMapping { Id = "s_self_test", Description = "Self test" },
				},
			};
			MappingNumberLookup numbers = (PluginGameOutputKind kind, string id, out int number) => {
				number = kind == PluginGameOutputKind.Coil && id == "c_flipper_lower_right" ? 46
					: kind == PluginGameOutputKind.Switch && id == "s_self_test" ? -7 : 0;
				return number != 0;
			};
			var outputs = DofPluginFactory.GameOutputsOf(mappings, numbers);
			Assert.That(outputs.Select(o => (o.Trigger, o.Label)), Is.EqualTo(new[] {
				("S7", "Knocker"), ("S46", "Lower Right Flipper"), ("W-7", "Self test"), ("W46", "Top Right Standup Target"),
			}));
			// the configuration's flipper trigger is then the table's, not one it doesn't have
			Assert.That(DofPluginFactory.WithConfigured(outputs, new[] { "S46" }).Single(o => o.Trigger == "S46").Present, Is.True);
			Assert.That(DofPluginFactory.WithConfigured(DofPluginFactory.GameOutputsOf(mappings), new[] { "S46" })
				.Single(o => o.Trigger == "S46").Present, Is.False, "without the engine's numbers it is missing");
		}

		[Test]
		public void KeepsTheNumberedMappingsWhenTheEngineNumbersCannotBeRead()
		{
			var mappings = new VisualPinball.Unity.MappingConfig {
				Coils = new List<VisualPinball.Unity.CoilMapping> {
					new VisualPinball.Unity.CoilMapping { Id = "7", Description = "Knocker" },
					new VisualPinball.Unity.CoilMapping { Id = "c_flipper_lower_right", Description = "Lower Right Flipper" },
				},
				Switches = new List<VisualPinball.Unity.SwitchMapping> {
					new VisualPinball.Unity.SwitchMapping { Id = "46", Description = "Top Right Standup Target" },
				},
			};
			var warnings = new List<(Exception, string)>();
			var outputs = DofPluginFactory.ReadGameOutputsAsync("table.vpe", (path, _) => Task.FromResult(mappings),
				(path, _) => Task.FromException<MappingNumberLookup>(new InvalidDataException("broken engine data")),
				(e, message) => warnings.Add((e, message)), CancellationToken.None).GetAwaiter().GetResult();

			Assert.That(outputs.Select(o => (o.Trigger, o.Label)), Is.EqualTo(new[] { ("S7", "Knocker"), ("W46", "Top Right Standup Target") }));
			Assert.That(warnings.Select(w => (w.Item1.Message, w.Item2)), Is.EqualTo(new[] {
				("broken engine data", "[DOF] The numbers the engine of table.vpe drives its named mappings by could not be read."),
			}));
		}

		[Test]
		public void ListsNothingFromAPackageWhoseMappingsCannotBeRead()
		{
			var warnings = new List<(Exception, string)>();
			var numbersRead = false;
			var outputs = DofPluginFactory.ReadGameOutputsAsync("table.vpe",
				(path, _) => Task.FromException<VisualPinball.Unity.MappingConfig>(new IOException("unreadable")),
				(path, _) => { numbersRead = true; return Task.FromResult<MappingNumberLookup>(null); },
				(e, message) => warnings.Add((e, message)), CancellationToken.None).GetAwaiter().GetResult();

			Assert.That(outputs, Is.Empty);
			Assert.That(numbersRead, Is.False);
			Assert.That(warnings.Select(w => (w.Item1.Message, w.Item2)), Is.EqualTo(new[] {
				("unreadable", "[DOF] The switches, coils and lamps of table.vpe could not be read."),
			}));
		}

		[Test]
		public void PassesOnCancellingWhileReadingTheEngineNumbers()
		{
			var warnings = new List<(Exception, string)>();
			// a cancelled read ends as a cancelled task, whose exception derives from OperationCanceledException
			Assert.Catch<OperationCanceledException>(() => DofPluginFactory.ReadGameOutputsAsync("table.vpe",
				(path, _) => Task.FromResult(new VisualPinball.Unity.MappingConfig()),
				(path, _) => Task.FromException<MappingNumberLookup>(new OperationCanceledException()),
				(e, message) => warnings.Add((e, message)), CancellationToken.None).GetAwaiter().GetResult());
			Assert.That(warnings, Is.Empty);
		}

		[UnityTest]
		public IEnumerator FiresAToyWithWhatTheUserChoseForTheGame()
		{
			const int universe = 369;
			var host = Host();
			host.Import(universe, "vpetest,S1,S2", null, "\"Rom\",\"Knocker\",\"Shaker\"");
			Assert.That(SetTrigger(host, "1:1", "S7").Success, Is.True);
			var feed = host.PublishFeed();
			yield return host.Await(host.Plugin.PrepareGameAsync(host.Game(), CancellationToken.None), "prepare");
			Assert.That(Directory.Exists(Path.Combine(host.Factory.Store.Root, DofGameConfig.FolderName)), Is.True, "the game runs a copy");
			yield return host.Await(host.Plugin.StartGameAsync(CancellationToken.None), "start");
			Assert.That(feed.BeginSnapshot(), Is.True);
			feed.PublishSnapshot(RealtimeOutputKind.Solenoid, 1, 255);
			feed.PublishSnapshot(RealtimeOutputKind.Solenoid, 2, 255);
			feed.EndSnapshot();
			Expect(universe, f => f[0] == 0 && f[1] == 255, "S1 fires the knocker no more; S2 still fires the shaker");
			var mark = _capture.Count(universe);
			feed.Publish(RealtimeOutputKind.Solenoid, 7, 255);
			Expect(universe, f => f[0] == 255, "S7 fires the knocker", mark);
			yield return host.Await(host.Plugin.StopGameAsync(CancellationToken.None), "stop");
			yield return host.Await(host.Plugin.Quiescence, "quiescence");
			Assert.That(File.ReadAllText(Path.Combine(host.Factory.Store.Active.ConfigDir, "directoutputconfig.ini")), Does.Contain("vpetest,S1,S2"),
				"the configuration itself is as imported");
		}

		[Test]
		public void SuggestsTheNameTheRowsGoBy()
		{
			var host = Host();
			host.Import(334, "vpetest,S1\r\nvpetest_pro,S2\r\nother,S3");
			PluginChoiceCatalog Suggest(string setting) => host.Factory.DiscoverAsync("rom", new PluginChoiceRequest(new GameIdentity("pinmame", "vpetest_l1"),
				new PluginSettingsSnapshot(1, setting == null ? new JObject() : new JObject { ["Rom"] = setting }), "windows"), CancellationToken.None).Result;
			// the ROM finds the rows by its start: shown as they go by it
			var catalog = Suggest(null);
			Assert.That(catalog.Choices.Select(c => c.Id), Is.EqualTo(new[] { "vpetest" }));
			Assert.That(catalog.Choices[0].Description, Is.EqualTo("This game's ROM: vpetest_l1.\nMatches vpetest on 1 (directoutputconfig.ini).\n"
				+ "Doesn't match vpetest_pro: type one to use its rows."));
			// the user's own name, as typed, and what it gives
			catalog = Suggest("vpetest_x");
			Assert.That(catalog.Choices.Select(c => c.Id), Is.EqualTo(new[] { "vpetest_x" }));
			catalog = Suggest("missing");
			Assert.That(catalog.Choices[0].Description, Does.Contain("Matches no rows"));
			Assert.That(Suggest("vpetest_pro").Choices[0].Description, Does.Contain("Matches vpetest_pro on 1").And.Contain("Doesn't match vpetest:"));
			Assert.That(Suggest("auto").Choices.Select(c => c.Id), Is.EqualTo(new[] { "vpetest" }), "saved by an earlier version: the game's own");
		}

		[Test]
		public void ForgetsTheAutomaticGameNameOfEarlierVersions()
		{
			var schema = Host().Factory.Schema;
			Assert.That(schema.Upgrade(new PluginSettingsSnapshot(1, new JObject { ["Rom"] = "auto" })).Values.ContainsKey("Rom"), Is.False, "empty is the game's own");
			Assert.That(schema.Upgrade(new PluginSettingsSnapshot(1, new JObject { ["Rom"] = "t2" })).Values.Value<string>("Rom"), Is.EqualTo("t2"));
		}

		[UnityTest]
		public IEnumerator RunsWithoutDofWithoutAConfiguration()
		{
			var host = Host(_ => Blocking());
			yield return host.Await(host.Plugin.PrepareGameAsync(host.Game(), CancellationToken.None), "prepare");
			Assert.That(host.Plugin.Session, Is.Null);
			yield return host.Await(host.Plugin.StartGameAsync(CancellationToken.None), "start");
			yield return host.Await(host.Plugin.StopGameAsync(CancellationToken.None), "stop");
			AssertDofIsFree("nothing is held");
		}

		#region Config Tool

		/// <summary>Answers the requests to the Config Tool as a test says, and keeps them; nothing leaves the machine.</summary>
		private sealed class ConfigTool : System.Net.Http.HttpMessageHandler
		{
			public readonly List<string> Asked = new List<string>();
			public Func<System.Net.Http.HttpResponseMessage> Answer;

			protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellation)
			{
				lock (Asked) {
					Asked.Add(request.RequestUri.ToString());
				}
				return Task.FromResult(Answer());
			}
		}

		private static byte[] ConfigZip(string row)
		{
			using var memory = new MemoryStream();
			using (var zip = new System.IO.Compression.ZipArchive(memory, System.IO.Compression.ZipArchiveMode.Create, true)) {
				using var writer = new StreamWriter(zip.CreateEntry("directoutputconfig.ini").Open());
				writer.Write("[version]\r\nversion=1\r\n\r\n[Colors DOF]\r\nWhite=#FFFFFFFF\r\n\r\n[Variables DOF]\r\n\r\n[Config DOF]\r\n" + row + "\r\n");
			}
			return memory.ToArray();
		}

		[Test]
		public void DownloadsTheCabinetsConfigurationWithItsKey()
		{
			var host = Host();
			host.Import(381, "vpetest,S1");
			var before = host.Factory.Store.Active.Id;
			var tool = new ConfigTool();
			host.Factory.ConfigToolHandler = () => tool;
			var field = DofPluginFactory.SettingsSchema.Groups.SelectMany(g => g.Fields).Single(f => f.Id == "ConfigToolKey");
			Assert.That(field.Secret, Is.True, "the key shows as dots");

			// no key: nothing is sent
			var refused = host.Factory.RunActionAsync("import-config-tool", Request(), CancellationToken.None).Result;
			Assert.That((refused.Success, refused.Message), Is.EqualTo((false, DofConfigToolClient.CheckKey(""))));
			Assert.That(tool.Asked, Is.Empty);

			// a configuration to replace: asked first, before anything is downloaded
			var settings = new JObject { ["ConfigToolKey"] = " Key0123456789 " };
			var asked = host.Factory.RunActionAsync("import-config-tool", Request(settings), CancellationToken.None).Result;
			Assert.That(asked.Confirmation, Is.Not.Null);
			Assert.That(asked.Confirmation.Message, Does.Contain("replaces the ini files").And.Contain("can't be undone"));
			Assert.That(tool.Asked, Is.Empty);
			Assert.That(host.Factory.Store.Active.Id, Is.EqualTo(before));

			// a key the Config Tool doesn't know: the configuration stays
			tool.Answer = () => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized) {
				Content = new System.Net.Http.StringContent("API Error: Invalid API key passed") };
			var unknown = host.Factory.RunActionAsync("import-config-tool", Request(settings, true), CancellationToken.None).Result;
			Assert.That(unknown.Success, Is.False);
			Assert.That(unknown.Message, Does.Contain("doesn't know this API key").And.Not.Contain("Key0123456789"));
			Assert.That(host.Factory.Store.Active.Id, Is.EqualTo(before));

			// the cabinet's zip, merged as a zip the user imports: the cabinet file stays
			tool.Answer = () => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.ByteArrayContent(ConfigZip("vpetest,S2")) };
			var result = host.Factory.RunActionAsync("import-config-tool", Request(settings, true), CancellationToken.None).Result;
			Assert.That(result.Success, Is.True, result.Message);
			Assert.That(result.Message, Does.StartWith("Downloaded and imported."));
			Assert.That(Directory.Exists(Path.Combine(host.Factory.Store.Root, "revisions", before)), Is.False, "the configuration it replaced is gone");
			Assert.That(tool.Asked.Last(), Is.EqualTo("https://configtool.vpuniverse.com/api.php?query=getconfig&apikey=Key0123456789"));
			var revision = host.Factory.Store.Active;
			Assert.That(revision.Id, Is.Not.EqualTo(before));
			Assert.That(revision.ReadOrigin(), Is.EqualTo(DofConfigToolClient.Origin));
			Assert.That(File.ReadAllText(Path.Combine(revision.ConfigDir, "directoutputconfig.ini")), Does.Contain("vpetest,S2"));
			Assert.That(DofCatalog.Load(revision).HasCabinet, Is.True);
		}

		[Test]
		public void ImportsOnlyIntoTheConfigurationTheUserAgreedToReplace()
		{
			var host = Host();
			host.Import(381, "vpetest,S1");
			var tool = new ConfigTool { Answer = () => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.ByteArrayContent(ConfigZip("vpetest,S2")) } };
			host.Factory.ConfigToolHandler = () => tool;
			var settings = new JObject { ["ConfigToolKey"] = "Key0123456789" };
			var first = host.Factory.Store.Active.Id;

			// confirmed without the question, or after one about another import: nothing is replaced
			var unasked = host.Factory.RunActionAsync("import-config-tool", Request(settings, true), CancellationToken.None).Result;
			Assert.That(unasked.Success, Is.False);
			Assert.That(tool.Asked, Is.Empty);
			var zip = Path.Combine(host.Root, "other.zip");
			File.WriteAllBytes(zip, ConfigZip("vpetest,S5"));
			Assert.That(host.Factory.RunActionAsync("import-config-tool", Request(settings), CancellationToken.None).Result.Confirmation, Is.Not.Null);
			var another = host.Factory.RunActionAsync("import-zip", Request(new JObject { ["ImportZip"] = zip }, true), CancellationToken.None).Result;
			Assert.That(another.Success, Is.False);
			Assert.That(host.Factory.Store.Active.Id, Is.EqualTo(first));

			// asked about one, another imported before the user agreed: nothing is downloaded
			Assert.That(host.Factory.RunActionAsync("import-config-tool", Request(settings), CancellationToken.None).Result.Confirmation, Is.Not.Null);
			host.Import(381, "vpetest,S3");
			var meanwhile = host.Factory.Store.Active.Id;
			var refused = host.Factory.RunActionAsync("import-config-tool", Request(settings, true), CancellationToken.None).Result;
			Assert.That((refused.Success, refused.Message), Is.EqualTo((false, "The configuration changed meanwhile, so nothing was imported. Look at it again, then import.")));
			Assert.That(tool.Asked, Is.Empty);
			Assert.That(host.Factory.Store.Active.Id, Is.EqualTo(meanwhile));

			// another imported while it downloads: the download isn't imported over it
			Assert.That(host.Factory.RunActionAsync("import-config-tool", Request(settings), CancellationToken.None).Result.Confirmation, Is.Not.Null);
			string during = null;
			tool.Answer = () => {
				host.Import(381, "vpetest,S4");
				during = host.Factory.Store.Active.Id;
				return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.ByteArrayContent(ConfigZip("vpetest,S2")) };
			};
			var overtaken = host.Factory.RunActionAsync("import-config-tool", Request(settings, true), CancellationToken.None).Result;
			Assert.That(overtaken.Success, Is.False);
			Assert.That(tool.Asked, Has.Count.EqualTo(1));
			Assert.That(host.Factory.Store.Active.Id, Is.EqualTo(during));
			Assert.That(File.ReadAllText(Path.Combine(host.Factory.Store.Active.ConfigDir, "directoutputconfig.ini")), Does.Contain("vpetest,S4"));
		}

		[Test]
		public void AStripOfThreeOutputsKeepsASettingOnItsFirstColumn()
		{
			var row = DofIniRow.Parse("[Config DOF]\r\ngame,S1,0,0,S4 Red\r\n", "game");
			Assert.That(DofPluginFactory.SettingOfToy(row, 1, 3, true), Is.EqualTo("S1"), "the first column's, the other two empty");
			Assert.That(DofPluginFactory.SettingOfToy(row, 1, 1, true), Is.EqualTo("S1"));
			Assert.That(DofPluginFactory.SettingOfToy(row, 2, 3, true), Is.Null, "more than one setting");
			// saved unchanged, it is fitted to the RGB toy, and still the configuration's
			var fitted = DofIniRow.Fit("S1", true, out _);
			Assert.That(fitted, Is.Not.EqualTo("S1"), "fitting adds the colour");
			Assert.That(DofPluginFactory.SameAsConfigured(fitted, row, 1, 3), Is.True);
			Assert.That(DofPluginFactory.SameAsConfigured(DofIniRow.Fit("S2", true, out _), row, 1, 3), Is.False);
			Assert.That(DofPluginFactory.SameAsConfigured("S1", row, 1, 1), Is.True, "one output as before");
		}

		[Test]
		public void BoardCardsSayWhetherAGameSetsThemUp()
		{
			DofPluginFactory.BoardUse Use(bool cabinet, bool auto, (string, int)[] boards, params int[] inis) => new DofPluginFactory.BoardUse(cabinet, auto, boards, inis);
			var none = new (string, int)[0];
			Assert.That(DofPluginFactory.Status("LedWiz", 1, null), Is.EqualTo(("Not in use: no configuration is imported", PluginInfoTone.Neutral)));

			// without a cabinet file, DOF sets up every board it finds, and its ini file drives it
			Assert.That(DofPluginFactory.Status("PacLed64", 20, Use(false, true, none, 1, 20)),
				Is.EqualTo(("Set up by DOF, and games drive it with directoutputconfig20.ini", PluginInfoTone.Good)));
			Assert.That(DofPluginFactory.Status("PacLed64", 21, Use(false, true, none, 1, 20)),
				Is.EqualTo(("Set up by DOF, but nothing drives it: the configuration has no directoutputconfig21.ini", PluginInfoTone.Warning)));
			// a Pinscape knows its unit itself: the files of its range
			Assert.That(DofPluginFactory.Status("Pinscape", -1, Use(false, true, none, 51)),
				Is.EqualTo(("Set up by DOF, and games drive it with directoutputconfig51.ini if that is its unit", PluginInfoTone.Good)));
			Assert.That(DofPluginFactory.Status("Pinscape", -1, Use(false, true, none, 51, 52, 30)).Text,
				Is.EqualTo("Set up by DOF, and games drive it with the one of directoutputconfig51.ini, directoutputconfig52.ini of its unit"));
			Assert.That(DofPluginFactory.Status("Pinscape", -1, Use(false, true, none, 30)).Text,
				Is.EqualTo("Set up by DOF, but nothing drives it: the configuration has no ini file for devices 51–66"));

			// a cabinet file sets up the boards it names; the others only while DOF's own setup is on
			var ledWiz1 = new[] { ("LedWiz", 1) };
			Assert.That(DofPluginFactory.Status("LedWiz", 1, Use(true, false, ledWiz1)), Is.EqualTo(("Set up as Cabinet.xml says", PluginInfoTone.Good)));
			Assert.That(DofPluginFactory.Status("PacDrive", 19, Use(true, true, ledWiz1, 19)).Tone, Is.EqualTo(PluginInfoTone.Good));
			Assert.That(DofPluginFactory.Status("PacDrive", 19, Use(true, false, ledWiz1, 19)),
				Is.EqualTo(("Not set up: Cabinet.xml doesn't name it and turns DOF's own setup off. Let DOF set up the boards, under Configuration, to turn it on.", PluginInfoTone.Warning)));
			// no action to point to where it would leave the cabinet file as it is
			Assert.That(DofPluginFactory.Status("PacDrive", 19, new DofPluginFactory.BoardUse(true, false, ledWiz1, new[] { 19 }, actionTurnsOnAutoConfig: false)).Text,
				Is.EqualTo("Not set up: Cabinet.xml doesn't name it and turns DOF's own setup off."));
			// by its number where libdof goes by one: LedWiz 2 isn't the cabinet file's LedWiz 1, PacLed64 Id 2 is device 21
			Assert.That(DofPluginFactory.Status("LedWiz", 2, Use(true, false, ledWiz1, 2)).Tone, Is.EqualTo(PluginInfoTone.Warning));
			Assert.That(DofPluginFactory.Status("PacLed64", 21, Use(true, false, new[] { ("PacLed64", 2) })).Tone, Is.EqualTo(PluginInfoTone.Good));
			Assert.That(DofPluginFactory.Status("PacUIO", 28, Use(true, false, new[] { ("PacUIO", 0) })).Tone, Is.EqualTo(PluginInfoTone.Warning));
			// a PacUIO's first unit is Id 0, one of them, not its type alone
			Assert.That(DofPluginFactory.Status("PacUIO", 27, Use(true, false, new[] { ("PacUIO", 0) })).Tone, Is.EqualTo(PluginInfoTone.Good));
			Assert.That(DofPluginFactory.Status("PacUIO", 27, Use(true, false, new[] { ("PacUIO", 1) })).Tone, Is.EqualTo(PluginInfoTone.Warning));
			// the file as the configuration names it, and one DOF skips drives nothing
			Assert.That(DofPluginFactory.Status("LedWiz", 1, new DofPluginFactory.BoardUse(false, true, none, new[] { 1 }, new Dictionary<int, string> { [1] = "directoutputconfig.ini" })).Text,
				Is.EqualTo("Set up by DOF, and games drive it with directoutputconfig.ini"));
			Assert.That(DofPluginFactory.Status("Pinscape", -1, new DofPluginFactory.BoardUse(false, true, none, new int[0], null, new[] { 51 })),
				Is.EqualTo(("Set up by DOF, but nothing drives it: DOF skips directoutputconfig51.ini, which has no colours or no rows", PluginInfoTone.Warning)));
			// only a Pinscape knows its unit
			Assert.That(DofPluginFactory.Status("Pinscape", -1, Use(true, false, new[] { ("Pinscape", 1) }, 51)),
				Is.EqualTo(("Set up as Cabinet.xml says, if it names this board's unit; DOF's own setup is off", PluginInfoTone.Neutral)));

			// named, but no LedWiz equivalent connects it to its ini file: games don't drive it
			var files = new Dictionary<int, string> { [1] = "directoutputconfig.ini" };
			// DOF connects it once the cabinet file no longer names it, unless the cabinet file uses it, or gives it a setting of its own
			Assert.That(DofPluginFactory.Status("LedWiz", 1, new DofPluginFactory.BoardUse(true, true, ledWiz1, new[] { 1 }, files, null, new int[0], "cabinet.xml", ledWiz1)),
				Is.EqualTo(("Named by cabinet.xml, but nothing connects it to directoutputconfig.ini, so games don't drive it. Let DOF set up the boards, under Configuration, to connect it.",
					PluginInfoTone.Warning)));
			Assert.That(DofPluginFactory.Status("LedWiz", 1, new DofPluginFactory.BoardUse(true, true, ledWiz1, new[] { 1 }, files, null, new int[0])),
				Is.EqualTo(("Named by Cabinet.xml, but nothing connects it to directoutputconfig.ini, so games don't drive it. Only Cabinet.xml can: it needs a LedWiz equivalent for device 1.",
					PluginInfoTone.Warning)));
			// a type DOF tells apart by none: all the cabinet file names of it must be left to DOF
			var pinscapes = new[] { ("Pinscape", 1), ("Pinscape", 2) };
			Assert.That(DofPluginFactory.Status("Pinscape", 51, new DofPluginFactory.BoardUse(true, true, pinscapes, new[] { 51 }, null, null, new int[0], null, new[] { ("Pinscape", 1) })).Text,
				Does.EndWith("Only Cabinet.xml can: it needs a LedWiz equivalent for device 51."));
			Assert.That(DofPluginFactory.Status("Pinscape", 51, new DofPluginFactory.BoardUse(true, true, pinscapes, new[] { 51 }, null, null, new int[0], null, pinscapes)).Text,
				Does.EndWith("Let DOF set up the boards, under Configuration, to connect it."));
			Assert.That(DofPluginFactory.Status("LedWiz", 1, new DofPluginFactory.BoardUse(true, true, ledWiz1, new[] { 1 }, files, null, new[] { 1 })),
				Is.EqualTo(("Set up as Cabinet.xml says", PluginInfoTone.Good)));
			Assert.That(DofPluginFactory.Status("LedWiz", 1, new DofPluginFactory.BoardUse(true, true, ledWiz1, new int[0], files, null, new int[0])).Tone,
				Is.EqualTo(PluginInfoTone.Good), "without an ini file, nothing would drive it either way");
		}

		[Test]
		public void ImportsThroughOneButtonWithAWizard()
		{
			var groups = DofPluginFactory.SettingsSchema.Groups;
			var configuration = groups.Single(g => g.Title == "Configuration");
			var import = configuration.Fields.Single(f => f.Id == "Import");
			Assert.That((import.Kind, import.AttachTo), Is.EqualTo((SettingKind.Action, "ActiveConfig")));
			Assert.That(import.Wizard, Is.Not.Null, "the button opens the wizard");
			Assert.That(import.Wizard.Choices.Select(c => (c.Label, c.FieldId, c.Action)), Is.EqualTo(new[] {
				("By zip file", "ImportZip", "import-zip"),
				("By existing folder", "ImportFolder", "import-folder"),
				("By API key", "ConfigToolKey", "import-config-tool"),
			}));
			// Browse offers zip files first
			var zip = DofPluginFactory.SettingsSchema.Fields.Single(f => f.Id == "ImportZip");
			Assert.That(zip.FileFilters.Select(f => f.Name), Is.EqualTo(new[] { "Zip files", "All files" }));
			Assert.That(zip.FileFilters[0].Matches(@"C:\Downloads\directoutputconfig.ZIP"), Is.True);
			Assert.That(zip.FileFilters[0].Matches("Cabinet.xml"), Is.False);
			Assert.That(zip.FileFilters[1].Matches("Cabinet.xml"), Is.True);

			// the old way of showing every import on the page is gone
			Assert.That(groups.Select(g => g.Title), Has.None.StartsWith("Import"));
			Assert.That(groups.SelectMany(g => g.Fields).Select(f => f.Id), Has.None.EqualTo("ImportZipAction").And.None.EqualTo("ImportFolderAction").And.None.EqualTo("ConfigToolDownload"));

			// each way runs: without its value, it says what is missing
			var host = Host();
			foreach (var choice in import.Wizard.Choices) {
				var result = host.Factory.RunActionAsync(choice.Action, Request(), CancellationToken.None).Result;
				Assert.That((result.Success, result.Confirmation), Is.EqualTo((false, (PluginConfirmation)null)), choice.Label);
				Assert.That(result.Message, Is.Not.Empty, choice.Label);
			}
		}

		[Test]
		public void SaysInReportsWhatTheSettingsFoundOut()
		{
			var host = Host();
			string Section()
			{
				var writer = new DiagnosticsWriter();
				host.Factory.Describe(writer);
				return string.Join(" | ", writer.Entries.Select(e => e.Key + ": " + e.Value));
			}
			Assert.That(host.Factory.DiagnosticsSection, Is.EqualTo("DOF setup"));
			// a report reads no file and asks no device: it says what the pages found out, or that they have not yet
			Assert.That(Section(), Does.Contain("configuration: not read in this session").And.Contain("detection: not run in this session"));

			// the Hardware page detects the boards and reads which configuration is in effect
			host.Factory.DescribeAsync("devices", Request(), CancellationToken.None).Wait();
			Assert.That(Section(), Does.Contain("configuration: none imported").And.Contain("detection: at ").And.Contain(", among ").And.Not.Contain("not run in this session"));

			host.Import(383, "vpetest,S1");
			var revision = host.Factory.Store.Active.Id;
			host.Factory.DescribeAsync("configuration", Request(), CancellationToken.None).Wait();
			var section = Section();
			// where it is from by kind, the controllers by type: their names are the owner's to give
			Assert.That(section, Does.Contain("configuration: revision " + revision + ", from a folder | "));
			Assert.That(section, Does.Contain("configuration.cabinet: a cabinet file, which turns DOF's own setup of boards off"));
			Assert.That(section, Does.Contain("configuration.devices: 1 (directoutputconfig.ini)"));
			Assert.That(section, Does.Contain("configuration.controllers: ArtNet | "));
			Assert.That(DofPluginFactory.OriginKind("the folder Jane's cabinet"), Is.EqualTo(", from a folder"));
			Assert.That(DofPluginFactory.OriginKind("Jane Smith.zip"), Is.EqualTo(", from a file"));
			Assert.That(DofPluginFactory.OriginKind(DofConfigToolClient.Origin), Is.EqualTo(", from the DOF Config Tool"));
			Assert.That(DofPluginFactory.OriginKind(null), Is.Empty);
			// what the pages say: a cabinet file by its usual name only, a device path without its serial number
			Assert.That(DofPluginFactory.Scrub("Set up as Jane Smith.xml says. /dev/cu.usbserial-A50285BI is in use.", new DofPluginFactory.NoteNames("Jane Smith.xml", null, null, null)),
				Is.EqualTo("Set up as the cabinet file says. /dev/cu.usbserial<id withheld> is in use."));
			Assert.That(DofPluginFactory.Scrub("Set up as Cabinet.xml says, on /dev/ttyACM0.", new DofPluginFactory.NoteNames("Cabinet.xml", null, null, new[] { "/dev/ttyACM0" })),
				Is.EqualTo("Set up as Cabinet.xml says, on /dev/ttyACM0."));
			Assert.That(DofPluginFactory.Scrub("/dev/serial/by-path/pci-0000:00:14.0-usb-0:2:1.0-port0: in use", null), Is.EqualTo("<port name withheld>: in use"));
			// a detection that failed by its exception's type and code, not its message, which may have a path
			Assert.That(DofPluginFactory.DetectionFailed(new DllNotFoundException("/Users/jane/Projects/vpe/Plugins/libVpeDof.dylib: libusb missing"), new DateTime(2026, 12, 10, 12, 41, 2, DateTimeKind.Utc)),
				Is.EqualTo("failed at 12:41:02Z: DllNotFoundException (0x80131524)"));
			// the names the configuration gives go whole, before any pattern: a toy's name with " on output " in it, a cabinet
			// file's name that reads like a toy being lit, a port alias with brackets
			var names = new DofPluginFactory.NoteNames("Jane Smith - light map on output 6.xml", new[] { new DofToy("Lamp", "Topper on output 6 (Jane Smith)") },
				new[] { "Jane's PinOne" }, new[] { "/dev/serial/PinOne(Jane-Smith)" });
			Assert.That(DofPluginFactory.TestAnswer(false, "Requested to light lamp Topper on output 6 (Jane Smith) on output 6 of device 1 for 0.02 s, but no controller confirmed writing it.", names),
				Is.EqualTo("failed: Requested to light a toy on output 6 of device 1 for 0.02 s, but no controller confirmed writing it."));
			Assert.That(DofPluginFactory.TestAnswer(false, "On device 1, output 6 is set up in Jane Smith - light map on output 6.xml only.", names),
				Is.EqualTo("failed: On device 1, output 6 is set up in the cabinet file only."));
			Assert.That(DofPluginFactory.TestAnswer(false, "/dev/serial/PinOne(Jane-Smith) is in use by Jane's PinOne.", names),
				Is.EqualTo("failed: <port name withheld> is in use by a controller."));
			Assert.That(DofPluginFactory.Scrub("Set up as Jane Smith - light map on output 6.xml says, on /dev/serial/PinOne(Jane-Smith).", names),
				Is.EqualTo("Set up as the cabinet file says, on <port name withheld>."));
			Assert.That(DofPluginFactory.TestAnswer(true, "Requested to light lamp Topper on output 6 (Jane Smith) on output 6 of device 1 for 0.02 s: 1 controller acknowledged the gate opening.", names),
				Is.EqualTo("done"));
			// as libdof gives a toy's name back, with '/' for '|'; a controller named only by its kind of board stays, as the
			// boards' titles say it; a port already said by its label is not read again
			var native = new DofPluginFactory.NoteNames("Cabinet.xml", new[] { new DofToy("Lamp", "Topper on output 6 | Jane Smith") },
				new[] { "PinOne", "LedWiz 2", "LED-Wiz", "PacLED64", "Jane's Teensy", "Jane Smith | backbox", "ArtNet #123456789", "11", "Bob", "123456789", "Device 7" }, new[] { "/dev/cu.usbserial-A50285BI" }, new[] { "TeensyStripController" });
			Assert.That(DofPluginFactory.TestAnswer(false, "Requested to light lamp Topper on output 6 / Jane Smith on output 6 of device 1 for 0.02 s, but no controller confirmed writing it.", native),
				Is.EqualTo("failed: Requested to light a toy on output 6 of device 1 for 0.02 s, but no controller confirmed writing it."));
			Assert.That(DofPluginFactory.Scrub("PinOne (connected): set up as LedWiz 2 and Jane's Teensy on /dev/cu.usbserial-A50285BI says.", native),
				Is.EqualTo("PinOne (connected): set up as LedWiz 2 and a controller on /dev/cu.usbserial<id withheld> says."));
			Assert.That(DofPluginFactory.Scrub("LED-Wiz (1): ready. PacLED64: ready.", native), Is.EqualTo("LED-Wiz (1): ready. PacLED64: ready."));
			Assert.That(DofPluginFactory.TestAnswer(false, "Jane Smith / backbox did not confirm within 2 s that its outputs are off.", native),
				Is.EqualTo("failed: a controller did not confirm within 2 s that its outputs are off."));
			// a number after a kind of board that is longer than a board's is not one; a name that is a number, or part of a
			// word, is left where the answer says it
			Assert.That(DofPluginFactory.TestAnswer(false, "ArtNet #123456789 failed. DOF has no device 11. Bobby and Bob.", native),
				Is.EqualTo("failed: a controller failed. DOF has no device 11. Bobby and a controller."));
			// a number that may be a serial is a name; a device's number with its word says nothing of the owner
			Assert.That(DofPluginFactory.TestAnswer(false, "ArtNet 123456789 failed. Device 7 has no output 6 DOF can set.", native),
				Is.EqualTo("failed: ArtNet a controller failed. Device 7 has no output 6 DOF can set."));
			// a failed test's answer without the toy's name, which is its owner's to give, where the configuration doesn't name it
			Assert.That(DofPluginFactory.WithoutToyNames("On device 1, output 6 names LED strip Matrix1, which a test can't light."),
				Is.EqualTo("On device 1, output 6 names a toy, which a test can't light."));
			Assert.That(DofPluginFactory.WithoutToyNames("Cancelled: RGB LED Jane's topper on output 6 of device 1 was to be lit for 0.5 s."),
				Is.EqualTo("Cancelled: a toy on output 6 of device 1 was to be lit for 0.5 s."));
			Assert.That(DofPluginFactory.WithoutToyNames("Cancelled after 0.2 s: lamp Start on output 6 of device 1 was to be lit for 0.5 s."),
				Is.EqualTo("Cancelled after 0.2 s: a toy on output 6 of device 1 was to be lit for 0.5 s."));
			Assert.That(DofPluginFactory.WithoutToyNames("Cancelled after 0.2 s: the pulse to output 6 of device 1 was requested for 0.5 s."),
				Is.EqualTo("Cancelled after 0.2 s: the pulse to output 6 of device 1 was requested for 0.5 s."));
			Assert.That(DofPluginFactory.WithoutToyNames("Requested a pulse of 0.5 s on output 6 of device 1, but no controller confirmed writing it."),
				Is.EqualTo("Requested a pulse of 0.5 s on output 6 of device 1, but no controller confirmed writing it."));

			// an action leaves what it changed for the next report
			host.Import(383, "vpetest,S2", autoConfig: true);
			host.Factory.RunActionAsync("detect", Request(), CancellationToken.None).Wait();
			section = Section();
			Assert.That(section, Does.Contain("configuration: revision " + host.Factory.Store.Active.Id).And.Not.Contain(revision));
			Assert.That(section, Does.Contain("configuration.cabinet: a cabinet file; DOF sets up the other boards it finds itself"));
		}

		[Test]
		public void ClearsTheConfigurationOnceTheUserAgreed()
		{
			var host = Host();
			var fields = DofPluginFactory.SettingsSchema.Groups.SelectMany(g => g.Fields).Select(f => f.Id).ToArray();
			Assert.That(fields, Does.Contain("ClearConfig").And.Not.Contain("Rollback"));
			var none = host.Factory.RunActionAsync("clear-config", Request(), CancellationToken.None).Result;
			Assert.That((none.Success, none.Confirmation), Is.EqualTo((false, (PluginConfirmation)null)), "nothing to clear, nothing to ask");
			var info = host.Factory.DescribeAsync("configuration", Request(), CancellationToken.None).Result;
			// Import alone: nothing to show, hand over or clear
			Assert.That(info.HiddenFields, Does.Contain("ClearConfig").And.Contain("ShowImport").And.Contain("LeaveBoardsToDof"));

			host.Import(382, "vpetest,S1");
			var active = host.Factory.Store.Active;
			info = host.Factory.DescribeAsync("configuration", Request(), CancellationToken.None).Result;
			Assert.That(info.UnavailableActions, Is.Empty);
			Assert.That(info.HiddenFields, Is.Empty);
			Assert.That(info.Summary, Does.StartWith("Imported"));

			var asked = host.Factory.RunActionAsync("clear-config", Request(), CancellationToken.None).Result;
			Assert.That(asked.Confirmation, Is.Not.Null);
			Assert.That(asked.Confirmation.ConfirmLabel, Is.EqualTo("Clear"));
			Assert.That(host.Factory.Store.Active.Id, Is.EqualTo(active.Id), "asking changes nothing");

			var cleared = host.Factory.RunActionAsync("clear-config", Request(confirmed: true), CancellationToken.None).Result;
			Assert.That(cleared.Success, Is.True, cleared.Message);
			Assert.That(host.Factory.Store.Active, Is.Null);
			Assert.That(Directory.Exists(active.BasePath), Is.False);

			// the question was about the configuration cleared: confirming again clears nothing imported since
			host.Import(382, "vpetest,S2");
			var since = host.Factory.Store.Active.Id;
			var again = host.Factory.RunActionAsync("clear-config", Request(confirmed: true), CancellationToken.None).Result;
			Assert.That(again.Success, Is.False);
			Assert.That(host.Factory.Store.Active.Id, Is.EqualTo(since));
		}

		[Test]
		public void LetsDofSetUpTheBoardsOnceTheUserAgreed()
		{
			var host = Host();
			Assert.That(host.Factory.RunActionAsync("leave-boards-to-dof", Request(), CancellationToken.None).Result.Success, Is.False, "nothing imported");
			// the host's cabinet file turns DOF's own setup off, and sets up an Art-Net controller only a cabinet file can
			host.Import(384, "vpetest,S1");
			var active = host.Factory.Store.Active;
			var info = host.Factory.DescribeAsync("configuration", Request(), CancellationToken.None).Result;
			Assert.That(info.HiddenFields, Is.Empty);
			Assert.That(info.Lines.Single(l => l.Key == "Boards").Value, Is.EqualTo("ArtNet 1 as Cabinet.xml sets them up. Cabinet.xml turns DOF's own setup off, so DOF sets up no other board"));

			var asked = host.Factory.RunActionAsync("leave-boards-to-dof", Request(), CancellationToken.None).Result;
			Assert.That(asked.Confirmation, Is.Not.Null);
			Assert.That(asked.Confirmation.ConfirmLabel, Is.EqualTo("Let DOF set them up"));
			Assert.That(asked.Confirmation.Message, Is.EqualTo("DOF also sets up the other boards it finds, which Cabinet.xml turns off. "
				+ "Those include FT245R relay boards, whose FTDI chip a PinDMD 1 uses too: while PinDMD 1 is on in the DMD plugin, connected or not, DOF then doesn't start. "
				+ "Cabinet.xml keeps setting up ArtNet 1, and what else only it sets up, such as LED strips. It applies from the next game."));
			Assert.That(host.Factory.Store.Active.Id, Is.EqualTo(active.Id), "asking changes nothing");

			var done = host.Factory.RunActionAsync("leave-boards-to-dof", Request(confirmed: true), CancellationToken.None).Result;
			Assert.That(done.Success, Is.True, done.Message);
			Assert.That(host.Factory.Store.Active.Id, Is.Not.EqualTo(active.Id));
			info = host.Factory.DescribeAsync("configuration", Request(), CancellationToken.None).Result;
			Assert.That(info.HiddenFields, Does.Contain("LeaveBoardsToDof"), "nothing more to leave to DOF");
			Assert.That(info.Lines.Single(l => l.Key == "Boards").Value, Is.EqualTo("ArtNet 1 as Cabinet.xml sets them up, and the other boards DOF finds itself"));

			// the question was about the configuration it changed: confirming again changes nothing imported since
			host.Import(384, "vpetest,S2");
			var since = host.Factory.Store.Active.Id;
			var again = host.Factory.RunActionAsync("leave-boards-to-dof", Request(confirmed: true), CancellationToken.None).Result;
			Assert.That(again.Success, Is.False);
			Assert.That(host.Factory.Store.Active.Id, Is.EqualTo(since));
		}

		[Test]
		public void SaysWhatLeavingTheBoardsToDofChanges()
		{
			Assert.That(DofPluginFactory.Handover(null, "Cabinet.xml"), Does.StartWith("VPE connects the boards Cabinet.xml names to their ini files"));
			// and the boards it connects, which leaving the others to DOF lets it
			var plan = new DofBoardHandover(new[] { "LedWiz 01" }, true, false, Array.Empty<string>(), null).Connecting(new[] { "Left" }, new[] { ("LedWiz", 2) });
			Assert.That(DofPluginFactory.Handover(plan, "Cabinet.xml"), Does.Contain("VPE connects Left to its ini file"));
			// but not to one libdof skips, where it stays dark
			Assert.That(DofPluginFactory.Handover(plan, "Cabinet.xml", new HashSet<(string, int)>()), Does.Not.Contain("VPE connects"));
			// turning DOF's own setup on, it says the FTDI chip a PinDMD 1 shares is then DOF's too, unless the file names one already
			Assert.That(DofPluginFactory.Handover(plan, "Cabinet.xml"), Does.Contain("DOF then doesn't start"));
			Assert.That(DofPluginFactory.Handover(plan, "Cabinet.xml", null, true), Does.Not.Contain("PinDMD 1"));
		}

		[Test]
		public void ShowsTheImportInADialog()
		{
			var host = Host();
			host.Import(383, "vpetest,S1");
			var result = host.Factory.RunActionAsync("show-import", Request(), CancellationToken.None).Result;
			Assert.That(result.Success, Is.True);
			Assert.That(result.Message, Is.Empty, "nothing under the row: the dialog says it");
			Assert.That(result.Details, Is.Not.Null);
			Assert.That(result.Details.Title, Is.Not.Empty);
			Assert.That(result.Details.Text, Is.Not.Empty);
		}

		#endregion
	}

	/// <summary>A port test's DOF instance that records its calls, with controller units that confirm the gate as told.</summary>
	internal sealed class RecordingTestNative : IDofTestNative
	{
		public readonly List<string> Calls = new List<string>();
		private long _generation;
		private int _polls;

		/// <summary>How many times the state of a closing after init is asked before its units have written it; -1 for never.</summary>
		public int ConfirmAfter;
		/// <summary>The units, by name, that fail instead of confirming.</summary>
		public string[] FailedUnits = new string[0];
		/// <summary>The units, by name, that confirm (or not, see <see cref="ConfirmAfter"/>).</summary>
		public string[] Units = { "ArtNet 1" };
		/// <summary>The controllers DOF started: those of the test cabinet unless set.</summary>
		public DofController[] Started = { new DofController("ArtNet", "ArtNet 1", 512), new DofController("TeensyStripController", "Teensy", 8) };
		/// <summary>Whether the units write an opening of the gate; if not, they fail it.</summary>
		public bool SendsOpening = true;
		private readonly HashSet<long> _openings = new HashSet<long>();

		public void SetConnectTests(bool allowed) => Calls.Add(allowed ? "connect-tests:on" : "connect-tests:off");
		public void SetOutputMap(int device, IReadOnlyList<int> targets) => Calls.Add($"map:{device}:{string.Join(",", targets)}");
		public void Init(string tableFile, string romName) => Calls.Add("init");
		public IReadOnlyList<DofController> Controllers() => Started;
		/// <summary>The devices DOF set up; a test of a port that none of them can set is refused.</summary>
		public DofDevicePorts[] Ports;
		public IReadOnlyList<DofDevicePorts> Devices() => Ports;
		public long SetOutputGate(bool open)
		{
			Calls.Add(open ? "gate:open" : "gate:closed");
			_polls = 0;
			if (open) {
				_openings.Add(_generation + 1);
			}
			return ++_generation;
		}
		public DofGateState GetGateState(long generation)
		{
			if (_openings.Contains(generation)) {
				return SendsOpening
					? new DofGateState(true, Units.Length, 0, FailedUnits.Length, true)
					: new DofGateState(true, 0, 0, Units.Length + FailedUnits.Length, true);
			}
			var confirmed = ConfirmAfter >= 0 && _polls++ >= ConfirmAfter;
			if (confirmed && _polls == ConfirmAfter + 1) {
				Calls.Add("confirmed");
			}
			return new DofGateState(true, confirmed ? Units.Length : 0, confirmed ? 0 : Units.Length, FailedUnits.Length);
		}
		public IReadOnlyList<string> GetGatePending(long generation)
			=> (ConfirmAfter >= 0 && _polls > ConfirmAfter ? new string[0] : Units).Concat(FailedUnits).ToList();
		/// <summary>The toy a port that names one names, and what lighting it returns.</summary>
		public DofToy Toy = new DofToy("LedStrip", "Matrix1");
		public DofStatus ToyStatus = DofStatus.Ok;
		public DofStatus TestToy(int device, int port, int value, out DofToy toy)
		{
			Calls.Add($"toy {device}:{port}={value}");
			toy = default;
			foreach (var d in Ports ?? new DofDevicePorts[0]) {
				if (d.Number == device && d.KindOf(port) == DofPortKind.Toy) {
					toy = Toy;
					return ToyStatus;
				}
			}
			return DofStatus.InvalidArgument;
		}
		public DofStatus TestOutput(int device, int port, int value)
		{
			Calls.Add($"{device}:{port}={value}");
			if (Ports == null) {
				return DofStatus.Ok;
			}
			foreach (var d in Ports) {
				if (d.Number == device && d.KindOf(port) == DofPortKind.Output) {
					return DofStatus.Ok;
				}
			}
			return DofStatus.InvalidArgument;
		}
		public void Finish() => Calls.Add("finish");
		public void Dispose() => Calls.Add("dispose");
	}
}
