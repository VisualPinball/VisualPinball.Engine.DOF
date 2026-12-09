// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VisualPinball.Engine.DOF.Configuration;
using VisualPinball.Plugins;

namespace VisualPinball.Engine.DOF.Player
{
	/// <summary>
	/// Who uses DOF in the process. libdof allows one instance at a time, so a game and a port test exclude each other;
	/// the owner keeps it until its instance is freed.
	/// </summary>
	internal static class DofOwnership
	{
		private static readonly SemaphoreSlim Owner = new SemaphoreSlim(1, 1);

		/// <summary>Waits until nobody uses DOF. The result releases it, from any thread, once.</summary>
		/// <returns>The ownership, or null if the wait timed out.</returns>
		public static async Task<IDisposable> AcquireAsync(TimeSpan timeout, CancellationToken cancellation)
			=> await Owner.WaitAsync(timeout, cancellation).ConfigureAwait(false) ? new Subscription(() => Owner.Release()) : null;

		/// <summary>Takes DOF if nobody uses it, without waiting.</summary>
		public static IDisposable TryAcquire() => Owner.Wait(0) ? new Subscription(() => Owner.Release()) : null;

		/// <summary>Whether a game or a test uses DOF now.</summary>
		public static bool InUse => Owner.CurrentCount == 0;
	}

	/// <summary>
	/// What a DOF instance uses (the configuration revision, the device leases, the ownership of DOF), released together
	/// once, from any thread, after the instance is freed.
	/// </summary>
	internal sealed class DofNativeHold : IDisposable
	{
		private readonly List<IDisposable> _items = new List<IDisposable>();
		private readonly Action<Exception> _fault;
		private int _released;

		public DofNativeHold(Action<Exception> fault) { _fault = fault; }

		public bool Released => Volatile.Read(ref _released) != 0;

		public T Add<T>(T item) where T : IDisposable
		{
			lock (_items) {
				if (_released != 0) {
					throw new ObjectDisposedException(nameof(DofNativeHold));
				}
				_items.Add(item);
			}
			return item;
		}

		/// <summary>Releases everything, last taken first.</summary>
		public void Dispose()
		{
			IDisposable[] items;
			lock (_items) {
				if (_released != 0) {
					return;
				}
				_released = 1;
				items = _items.ToArray();
				_items.Clear();
			}
			for (var i = items.Length - 1; i >= 0; i--) {
				try {
					items[i]?.Dispose();
				} catch (Exception e) {
					_fault?.Invoke(e);
				}
			}
		}
	}

	/// <summary>
	/// Drives the cabinet outside a game: turns one output on for a moment, to find which toy it drives, or turns every
	/// output off. Each opens DOF dark, on the active configuration, with the devices reserved like a game does.
	/// </summary>
	/// <remarks>
	/// The test opens the gate for the whole cabinet while the port is on. Units that test their device when they connect
	/// (TestOnConnect of Wemos D1 and UMX controllers) would light their whole strip if they connected then, still
	/// connecting from init or reconnecting after a failed write, so DOF runs with those connect tests turned off. It also
	/// stays dark until every controller unit confirmed the closed gate, so nothing DOF set on start shows.
	/// </remarks>
	internal static class DofPortTest
	{
		internal const string NoLeases = "The player has not shared its device reservations with DOF yet. Start a game once, then test the outputs.";

		/// <summary>How long the controller units have to confirm that their outputs are off, once DOF has started.</summary>
		internal static readonly TimeSpan DefaultConfirmTimeout = TimeSpan.FromSeconds(3);

		/// <summary>
		/// An output to test: the device (N of directoutputconfigN.ini) and its port, from 1; or the number of an output nothing
		/// drives, as a negative port.
		/// </summary>
		internal static bool TryParse(string id, out int device, out int port)
		{
			device = port = 0;
			var separator = id?.IndexOf(':') ?? -1;
			return separator > 0 && int.TryParse(id.Substring(0, separator), out device) && int.TryParse(id.Substring(separator + 1), out port)
				&& device > 0 && port != 0;
		}

		internal static string Id(int device, int port) => device + ":" + port;

		/// <summary>
		/// Opens DOF dark and waits until every unit confirmed it, sets the port (or lights the toy it names), opens the gate for
		/// <paramref name="duration"/> and closes it again before the port is turned off and DOF finishes. Runs on the
		/// calling thread and blocks; call it from a worker.
		/// </summary>
		/// <param name="store">The configurations.</param>
		/// <param name="leases">The player's device leases; without them nothing is opened.</param>
		/// <param name="pluginId">Who holds the leases.</param>
		/// <param name="wiring">How the cabling differs from the configuration; the messages name the output the port drives.</param>
		/// <param name="device">The ini device.</param>
		/// <param name="port">The port, from 1.</param>
		/// <param name="duration">How long the port stays on.</param>
		/// <param name="confirmTimeout">How long the units have to confirm the dark state; until all did, the gate stays closed.</param>
		/// <param name="nativeFactory">Creates the DOF instance; tests replace it.</param>
		/// <param name="cancellation">Before the port is on, nothing is turned on; afterwards it ends the pulse early.</param>
		/// <returns>What happened, for the user, and whether a controller sent the pulse for its whole time.</returns>
		internal static (bool Success, string Message) Pulse(DofConfigStore store, PluginOutputLeases leases, string pluginId, DofOutputWiring wiring, int device, int port,
			TimeSpan duration, TimeSpan confirmTimeout, Func<string, IDofTestNative> nativeFactory, CancellationToken cancellation)
		{
			var output = wiring.OutputOf(device, port);
			return Run(store, leases, pluginId, wiring, nativeFactory, confirmTimeout, cancellation, (native, dark) => {
				if (cancellation.IsCancellationRequested) {
					return (false, Cancelled);
				}
				if (!dark.Applied || dark.State.Pending > 0) {
					return (false, $"{Units(dark.Units, "DOF")} did not confirm within {Seconds(confirmTimeout, "0.#")} s that {Their(dark.Units)} outputs "
						+ "are off, so nothing was turned on: a controller that is still connecting could run its own test.");
				}
				var devices = Devices(native);
				if (dark.State.Written == 0) {
					// most likely the board of the device isn't there; DOF says so before the gate would open
					if (devices != null && !devices.Any(d => d.Number == device)) {
						return (false, NotSettable(devices, dark.CabinetFile, device, port, output));
					}
					return (false, dark.State.Failed > 0
						? $"No controller can send the pulse: {Units(dark.Units, "every controller")} failed, so nothing was turned on."
						: "No controller took part, so nothing was turned on.");
				}
				// A port that names a toy, such as an LED strip, lights the toy instead of a controller output.
				var isToy = devices != null && devices.Any(d => d.Number == device && d.KindOf(port) == DofPortKind.Toy);
				DofToy toy = default;
				var status = isToy ? native.TestToy(device, port, 255, out toy) : native.TestOutput(device, port, 255);
				if (status != DofStatus.Ok) {
					if (status == DofStatus.NotSupported) {
						return (false, $"On device {device}, {What(port, output)} names {ToyName(toy)}, which a test can't light.");
					}
					return (false, status == DofStatus.InvalidArgument
						? NotSettable(devices, dark.CabinetFile, device, port, output)
						: $"DOF could not {(isToy ? "light the toy on" : "set")} output {output} of device {device} ({status}).");
				}
				if (cancellation.IsCancellationRequested) {
					return (false, Cancelled);
				}
				var watch = Stopwatch.StartNew();
				var opening = native.SetOutputGate(true);
				var cancelled = cancellation.WaitHandle.WaitOne(duration);
				native.SetOutputGate(false);
				var open = watch.Elapsed;
				if (isToy) {
					native.TestToy(device, port, 0, out _);
				} else {
					native.TestOutput(device, port, 0);
				}
				// The units that wrote the opening. Which of them drives the tested port is not known, so this counts the
				// controllers that wrote the open gate, not that the port got the pulse; and a write can land after the count.
				var wrote = opening >= 0 ? native.GetGateState(opening).Written : 0;
				var failed = dark.State.Failed > 0 ? $" {Units(dark.Units, "A controller")} failed and took no part." : string.Empty;
				// The times are the gate's, as requested: a controller writes the opening a little later and, when the
				// gate closes early, maybe not at all.
				if (isToy) {
					var lit = $"{ToyName(toy)} on output {output} of device {device}";
					if (cancelled) {
						return (false, $"Cancelled after {Seconds(open)} s: {lit} was to be lit for {Seconds(duration)} s.{failed}");
					}
					// as for a port: which controller drives the toy is not known, so this counts every one that wrote the opening
					var requestedLight = $"Requested to light {lit} for {Seconds(duration)} s";
					return wrote > 0
						? (true, $"{requestedLight}: {Controllers(wrote)} acknowledged the gate opening. Delivery to the toy is unconfirmed.{failed}")
						: (false, $"{requestedLight}, but no controller confirmed writing it.{failed}");
				}
				if (cancelled) {
					return (false, $"Cancelled after {Seconds(open)} s: the pulse to output {output} of device {device} was requested for "
						+ $"{Seconds(duration)} s.{failed}");
				}
				var requested = $"Requested a pulse of {Seconds(duration)} s on output {output} of device {device}";
				return wrote > 0
					? (true, $"{requested}: {Controllers(wrote)} acknowledged the gate opening. Delivery to the selected port is unconfirmed.{failed}")
					: (false, $"{requested}, but no controller confirmed writing it.{failed}");
			});
		}

		/// <summary>
		/// Lights the ports of a device at levels for a moment, such as an RGB toy's red, green and blue in a colour, as
		/// <see cref="Pulse"/> turns one port on: with DOF dark and confirmed so first, the gate open only while they are set.
		/// </summary>
		/// <param name="values">Each port, from 1, and its level, 0 to 255.</param>
		internal static (bool Success, string Message) Light(DofConfigStore store, PluginOutputLeases leases, string pluginId, DofOutputWiring wiring, int device,
			IReadOnlyList<(int Port, int Value)> values, TimeSpan duration, TimeSpan confirmTimeout, Func<string, IDofTestNative> nativeFactory,
			CancellationToken cancellation)
		{
			var outputs = values.Select(v => wiring.OutputOf(device, v.Port)).ToList();
			var where = outputs.Count == 1 ? $"output {outputs[0]}" : "outputs " + string.Join(", ", outputs);
			return Run(store, leases, pluginId, wiring, nativeFactory, confirmTimeout, cancellation, (native, dark) => {
				if (cancellation.IsCancellationRequested) {
					return (false, Cancelled);
				}
				if (!dark.Applied || dark.State.Pending > 0) {
					return (false, $"{Units(dark.Units, "DOF")} did not confirm within {Seconds(confirmTimeout, "0.#")} s that {Their(dark.Units)} outputs "
						+ "are off, so nothing was turned on: a controller that is still connecting could run its own test.");
				}
				var devices = Devices(native);
				if (dark.State.Written == 0) {
					if (devices != null && !devices.Any(d => d.Number == device)) {
						return (false, NotSettable(devices, dark.CabinetFile, device, values[0].Port, outputs[0]));
					}
					return (false, dark.State.Failed > 0
						? $"No controller can send the test: {Units(dark.Units, "every controller")} failed, so nothing was turned on."
						: "No controller took part, so nothing was turned on.");
				}
				// A toy the cabinet names on the first port, such as an RGB toy of its own, has no levels of its own to set: it lights
				// as a test of the port lights it, in its own colour.
				if (devices != null && devices.Any(d => d.Number == device && d.KindOf(values[0].Port) == DofPortKind.Toy)) {
					var status = native.TestToy(device, values[0].Port, 255, out var toy);
					if (status != DofStatus.Ok) {
						return (false, status == DofStatus.NotSupported
							? $"On device {device}, {What(values[0].Port, outputs[0])} names {ToyName(toy)}, which a test can't light."
							: $"DOF could not light the toy on output {outputs[0]} of device {device} ({status}).");
					}
					// cancelled while the toy was set: not lit at all, not even for a moment
					if (cancellation.IsCancellationRequested) {
						native.TestToy(device, values[0].Port, 0, out _);
						return (false, $"Cancelled: {ToyName(toy)} on output {outputs[0]} of device {device} was to be lit for {Seconds(duration)} s.");
					}
					var opened = native.SetOutputGate(true);
					var stopped = cancellation.WaitHandle.WaitOne(duration);
					native.SetOutputGate(false);
					native.TestToy(device, values[0].Port, 0, out _);
					var lit = opened >= 0 ? native.GetGateState(opened).Written : 0;
					var lost = dark.State.Failed > 0 ? $" {Units(dark.Units, "A controller")} failed and took no part." : string.Empty;
					if (stopped) {
						return (false, $"Cancelled: {ToyName(toy)} on output {outputs[0]} of device {device} was to be lit for {Seconds(duration)} s.{lost}");
					}
					var asked = $"Requested to light {ToyName(toy)} on output {outputs[0]} of device {device} for {Seconds(duration)} s, in its own colour: "
						+ $"{dark.CabinetFile ?? "the configuration"} sets the toy up, so a test can't choose its colour";
					return lit > 0
						? (true, $"{asked}. {Controllers(lit)} acknowledged the gate opening.{lost}")
						: (false, $"{asked}, but no controller confirmed writing it.{lost}");
				}
				if (devices != null && values.Skip(1).Any(v => devices.Any(d => d.Number == device && d.KindOf(v.Port) == DofPortKind.Toy))) {
					return (false, $"On device {device}, {where} name a toy, which a test can't light in a colour.");
				}
				void Off()
				{
					foreach (var (port, _) in values) {
						native.TestOutput(device, port, 0);
					}
				}
				foreach (var (port, value) in values) {
					var status = native.TestOutput(device, port, value);
					if (status != DofStatus.Ok) {
						Off();
						var output = wiring.OutputOf(device, port);
						return (false, status == DofStatus.InvalidArgument
							? NotSettable(devices, dark.CabinetFile, device, port, output)
							: $"DOF could not set output {output} of device {device} ({status}).");
					}
				}
				if (cancellation.IsCancellationRequested) {
					Off();
					return (false, Cancelled);
				}
				var watch = Stopwatch.StartNew();
				var opening = native.SetOutputGate(true);
				var cancelled = cancellation.WaitHandle.WaitOne(duration);
				native.SetOutputGate(false);
				var open = watch.Elapsed;
				Off();
				var wrote = opening >= 0 ? native.GetGateState(opening).Written : 0;
				var failed = dark.State.Failed > 0 ? $" {Units(dark.Units, "A controller")} failed and took no part." : string.Empty;
				if (cancelled) {
					return (false, $"Cancelled after {Seconds(open)} s: {where} of device {device} were to be lit for {Seconds(duration)} s.{failed}");
				}
				var requested = $"Requested to light {where} of device {device} for {Seconds(duration)} s";
				return wrote > 0
					? (true, $"{requested}: {Controllers(wrote)} acknowledged the gate opening. Delivery to the toy is unconfirmed.{failed}")
					: (false, $"{requested}, but no controller confirmed writing it.{failed}");
			});
		}

		private const string Cancelled = "Cancelled; nothing was turned on.";

		// The messages are English: seconds with a decimal point, whatever the culture.
		private static string Seconds(TimeSpan time, string format = "0.##") => time.TotalSeconds.ToString(format, CultureInfo.InvariantCulture);

		/// <summary>A toy for a message, by its kind and name: "LED strip Matrix1".</summary>
		internal static string ToyName(DofToy toy)
		{
			string kind;
			switch (toy.Type) {
				case "LedStrip": kind = "LED strip"; break;
				case "RGBLed": kind = "RGB LED"; break;
				case "RGBAToy": kind = "RGB toy"; break;
				case "RGBAToyGroup": kind = "group of RGB toys"; break;
				case "Lamp": kind = "lamp"; break;
				case "Motor": kind = "motor"; break;
				case "GearMotor": kind = "gear motor"; break;
				case "Shaker": kind = "shaker"; break;
				case "AnalogAlphaToyGroup": kind = "group of toys"; break;
				case null:
				case "":
				case "AnalogAlphaToy": kind = "toy"; break;
				default: kind = toy.Type; break;
			}
			return string.IsNullOrEmpty(toy.Name) ? kind : $"{kind} {toy.Name}";
		}

		private static string What(int port, int output) => output == port ? $"output {output}" : $"port {port} (wired to output {output})";

		private static IReadOnlyList<DofDevicePorts> Devices(IDofTestNative native)
		{
			try {
				return native.Devices();
			} catch (Exception e) when (e is DofException || e is ObjectDisposedException || e is EntryPointNotFoundException) {
				return null;
			}
		}

		/// <summary>
		/// Why DOF can't set a port: it has no such device, the device has fewer ports, or the port drives nothing.
		/// </summary>
		/// <param name="devices">The devices DOF set up; null if unknown.</param>
		/// <param name="cabinetFile">The configuration's cabinet file, which sets up the boards it names; null without one.</param>
		/// <param name="output">The output the port drives, as the page shows it.</param>
		internal static string NotSettable(IReadOnlyList<DofDevicePorts> devices, string cabinetFile, int device, int port, int output)
		{
			var what = What(port, output);
			if (devices == null) {
				return $"Device {device} has no {what} DOF can set.";
			}
			DofDevicePorts? ports = null;
			foreach (var d in devices) {
				if (d.Number == device) {
					ports = d;
					break;
				}
			}
			if (ports == null) {
				// a cabinet file can let DOF set up the boards it finds as well
				var setup = cabinetFile != null
					? $"{cabinetFile} sets up no device {device}, and DOF set up none for a board it found{BoardHint(device)}"
					: $"it found no board that is device {device}{BoardHint(device)}";
				return $"DOF has no device {device}: {setup}. A game can't fire its outputs either.";
			}
			// beyond what DOF describes
			if (ports.Value.Truncated && port > ports.Value.Count) {
				return $"Device {device} has no {what} DOF can set.";
			}
			if (port > ports.Value.Count) {
				return $"Device {device} goes up to {(output == port ? "output" : "port")} {ports.Value.Count}, so there is no {what}. A game can't fire it either.";
			}
			return ports.Value.KindOf(port) == DofPortKind.Toy
				? $"On device {device}, {what} names a toy DOF can't find."
				: $"On device {device}, {what} is connected to no controller output. A game can't fire it either.";
		}

		// Which board a device number stands for, where DOF numbers a board it finds by a setting of the board.
		private static string BoardHint(int device) => device >= 51 && device <= 66
			? $" (a Pinscape is device 50 plus its unit number, so this is unit {device - 50})"
			: "";

		/// <summary>
		/// Opens DOF dark, waits until every unit confirmed it, and finishes DOF, which turns every output off, such as one
		/// a crashed game left on. It succeeds when controllers sent their outputs off and none failed, did not confirm or
		/// was not started: those are named, as their outputs may still be on. A controller confirms what it sent, not
		/// what its device did (an Art-Net one sent a UDP packet), and the message says so. Runs on the calling thread and
		/// blocks; call it from a worker.
		/// </summary>
		internal static (bool Success, string Message) AllOff(DofConfigStore store, PluginOutputLeases leases, string pluginId, DofOutputWiring wiring, TimeSpan confirmTimeout,
			Func<string, IDofTestNative> nativeFactory, CancellationToken cancellation)
			=> Run(store, leases, pluginId, wiring, nativeFactory, confirmTimeout, cancellation, (native, dark) => {
				var missing = dark.Missing.Count == 0 ? string.Empty
					: $" {dark.CabinetFile ?? "The configuration"} also sets up {Units(dark.Missing, null)}, which DOF did not start: {Their(dark.Missing)} outputs may still be on.";
				var confirmed = dark.Applied ? dark.State.Written : 0;
				if (dark.Applied && dark.State.Settled && dark.State.Failed == 0) {
					if (confirmed == 0) {
						return (false, "No controller took part, so DOF turned nothing off." + missing);
					}
					// The controllers DOF did not start took no part: the success covers only the others.
					return missing.Length == 0
						? (true, $"DOF sent \"off\" to every output: {Controllers(confirmed)} confirmed sending it.")
						: (false, $"DOF sent \"off\" to the outputs of the controllers it started: {Controllers(confirmed)} confirmed sending it.{missing}");
				}
				string what;
				if (!dark.Applied || dark.State.Failed == 0) {
					what = $"did not confirm within {Seconds(confirmTimeout, "0.#")} s that {Their(dark.Units)} outputs are off";
				} else if (dark.State.Pending == 0) {
					what = "failed";
				} else {
					what = "failed or did not confirm that their outputs are off";
				}
				var reached = confirmed == 0 ? "No controller confirmed sending \"off\"" : $"{Controllers(confirmed)} confirmed sending \"off\"";
				return (false, $"{reached}, but {Units(dark.Units, "a controller")} {what}: {Their(dark.Units)} outputs may still be on.{missing} "
					+ "Check the connection and try again.");
			});

		private static string Controllers(int count) => count == 1 ? "1 controller" : count + " controllers";

		/// <summary>
		/// The dark state after DOF started: whether the closing applied, its state, the units it misses, and the
		/// controllers the cabinet names that DOF did not start, so they never took part.
		/// </summary>
		internal readonly struct Dark
		{
			public readonly bool Applied;
			public readonly DofGateState State;
			public readonly IReadOnlyList<string> Units;
			public readonly IReadOnlyList<string> Missing;
			/// <summary>The configuration's cabinet file, which sets up the boards it names; null without one, when DOF sets up the boards it finds.</summary>
			public readonly string CabinetFile;

			public Dark(bool applied, DofGateState state, IReadOnlyList<string> units, IReadOnlyList<string> missing, string cabinetFile)
			{
				Applied = applied;
				State = state;
				Units = units ?? Array.Empty<string>();
				Missing = missing ?? Array.Empty<string>();
				CabinetFile = cabinetFile;
			}
		}

		/// <summary>
		/// Takes DOF, the active revision and the device leases, opens DOF with its gate closed (so nothing shows what DOF
		/// sets on start), closes it once more and waits until every unit confirmed that or failed, runs
		/// <paramref name="test"/>, and finishes DOF, which turns every output off. The ports are wired as a game wires them.
		/// </summary>
		private static (bool Success, string Message) Run(DofConfigStore store, PluginOutputLeases leases, string pluginId, DofOutputWiring wiring,
			Func<string, IDofTestNative> nativeFactory, TimeSpan confirmTimeout, CancellationToken cancellation, Func<IDofTestNative, Dark, (bool, string)> test)
		{
			if (leases == null) {
				return (false, NoLeases);
			}
			using (var hold = new DofNativeHold(null)) {
				if (hold.Add(DofOwnership.TryAcquire()) == null) {
					return (false, "DOF is in use by a game. Test the outputs when no game runs.");
				}
				var lease = store.Acquire();
				if (lease == null) {
					return (false, "Import a DOF configuration first.");
				}
				hold.Add(lease);
				var revision = lease.Revision;
				var catalog = DofCatalog.Load(revision);
				foreach (var key in DofGameSetup.LeaseKeys(revision, catalog)) {
					try {
						hold.Add(leases.Acquire(key, pluginId));
					} catch (InvalidOperationException) {
						return (false, $"{DofGameSetup.Describe(key)} is in use by {leases.Owner(key) ?? "another plugin"}.");
					}
				}
				var native = nativeFactory != null ? nativeFactory(revision.BasePath) : DofTestInstance.Create(revision.BasePath);
				try {
					// Before init the gate applies at once, so DOF starts dark. The connect tests stay off for the whole
					// instance, also for a unit that connects or reconnects while the gate is open.
					native.SetOutputGate(false);
					native.SetConnectTests(false);
					foreach (var device in wiring.Devices) {
						native.SetOutputMap(device, wiring.MapOf(device));
					}
					native.Init(null, null);
					var result = test(native, ConfirmDark(native, catalog, confirmTimeout, cancellation));
					native.Finish();
					return result;
				} finally {
					native.Dispose();
				}
			}
		}

		/// <summary>
		/// Closes the gate after init and waits until every unit wrote that or failed. The units connect during init, and
		/// the closing before init says nothing about them.
		/// </summary>
		private static Dark ConfirmDark(IDofTestNative native, DofCatalog catalog, TimeSpan timeout, CancellationToken cancellation)
		{
			var missing = NotStarted(native, catalog);
			var generation = native.SetOutputGate(false);
			if (generation < 0) {
				return new Dark(false, default, Array.Empty<string>(), missing, catalog.HasCabinet ? catalog.CabinetFile : null);
			}
			var watch = Stopwatch.StartNew();
			var state = native.GetGateState(generation);
			while (!state.Settled && watch.Elapsed < timeout && !cancellation.WaitHandle.WaitOne(5)) {
				state = native.GetGateState(generation);
			}
			var units = state.Settled && state.Failed == 0 ? Array.Empty<string>() : native.GetGatePending(generation);
			return new Dark(true, state, units, missing, catalog.HasCabinet ? catalog.CabinetFile : null);
		}

		/// <summary>
		/// The controllers the cabinet configures that DOF did not start, such as one of a type libdof skips: they
		/// register no unit, so the gate state cannot tell about them. A controller the cabinet names is found by the name
		/// libdof gives it (<see cref="DofXml.ControllerName"/>); one libdof names itself, by its type among the started
		/// controllers no name matched.
		/// </summary>
		private static IReadOnlyList<string> NotStarted(IDofTestNative native, DofCatalog catalog)
		{
			if (catalog.Controllers.Count == 0) {
				return Array.Empty<string>();
			}
			List<DofController> started;
			try {
				started = new List<DofController>(native.Controllers());
			} catch (DofException) {
				return Array.Empty<string>();
			}
			var missing = new List<string>();
			foreach (var named in new[] { true, false }) {
				foreach (var controller in catalog.Controllers) {
					if (controller.Named != named) {
						continue;
					}
					var index = started.FindIndex(c => named
						? string.Equals(c.Name, controller.Name, StringComparison.Ordinal)
						: string.Equals(c.Type, controller.Type, StringComparison.Ordinal));
					if (index >= 0) {
						started.RemoveAt(index);
					} else if (!missing.Contains(controller.Name)) {
						missing.Add(controller.Name);
					}
				}
			}
			return missing;
		}

		/// <summary>The units' names for a message, or <paramref name="none"/> without names.</summary>
		private static string Units(IReadOnlyList<string> units, string none)
		{
			if (units.Count == 0) {
				return none;
			}
			if (units.Count == 1) {
				return units[0];
			}
			var names = new string[units.Count - 1];
			for (var i = 0; i < names.Length; i++) {
				names[i] = units[i];
			}
			return string.Join(", ", names) + " and " + units[units.Count - 1];
		}

		private static string Their(IReadOnlyList<string> units) => units.Count > 1 ? "their" : "its";
	}

	/// <summary>The calls of a port test; <see cref="DofInstance"/> outside tests.</summary>
	internal interface IDofTestNative : IDisposable
	{
		void SetConnectTests(bool allowed);
		void SetOutputMap(int device, IReadOnlyList<int> targets);
		void Init(string tableFile, string romName);
		/// <summary>The controllers DOF started (<see cref="DofInstance.Describe"/>), after init.</summary>
		IReadOnlyList<DofController> Controllers();
		/// <summary>The ini devices DOF set up and what their ports drive (<see cref="DofInstance.Describe"/>), after init.</summary>
		IReadOnlyList<DofDevicePorts> Devices();
		long SetOutputGate(bool open);
		DofGateState GetGateState(long generation);
		IReadOnlyList<string> GetGatePending(long generation);
		DofStatus TestOutput(int device, int port, int value);
		/// <summary>Lights the toy a port names (<see cref="DofInstance.TestToy"/>), and clears it with 0.</summary>
		DofStatus TestToy(int device, int port, int value, out DofToy toy);
		void Finish();
	}

	internal sealed class DofTestInstance : IDofTestNative
	{
		private readonly DofInstance _instance;
		private DofTestInstance(DofInstance instance) { _instance = instance; }
		public static IDofTestNative Create(string basePath) => new DofTestInstance(DofInstance.Create(basePath));
		public void SetConnectTests(bool allowed) => _instance.SetConnectTests(allowed);
		public void SetOutputMap(int device, IReadOnlyList<int> targets) => _instance.SetOutputMap(device, targets);
		public void Init(string tableFile, string romName) => _instance.Init(tableFile, romName);
		public IReadOnlyList<DofController> Controllers() => _instance.Describe().Controllers;
		public IReadOnlyList<DofDevicePorts> Devices() => _instance.Describe().Devices;
		public long SetOutputGate(bool open) => _instance.SetOutputGate(open);
		public DofGateState GetGateState(long generation) => _instance.GetGateState(generation);
		public IReadOnlyList<string> GetGatePending(long generation) => _instance.GetGatePending(generation);
		public DofStatus TestOutput(int device, int port, int value) => _instance.TestOutput(device, port, value);
		public DofStatus TestToy(int device, int port, int value, out DofToy toy) => _instance.TestToy(device, port, value, out toy);
		public void Finish() => _instance.Finish();
		public void Dispose() => _instance.Dispose();
	}
}
