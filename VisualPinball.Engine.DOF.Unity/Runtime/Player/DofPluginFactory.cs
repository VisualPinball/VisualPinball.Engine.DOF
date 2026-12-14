// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NLog;
using UnityEngine;
using VisualPinball.Engine.DOF.Configuration;
using VisualPinball.Engine.DOF.Detection;
using LampSource = VisualPinball.Engine.Game.Engines.LampSource;
using VisualPinball.Plugins;
using VisualPinball.Unity;
using Logger = NLog.Logger;

namespace VisualPinball.Engine.DOF.Player
{
	/// <summary>
	/// The DOF plugin: imports DOF configurations, runs DOF for each game and publishes the cabinet triggers, and
	/// describes the settings the Player renders.
	/// </summary>
	internal sealed class DofPluginFactory : IPlayerPluginFactory, IPluginSettingsProvider, IPluginSettingsInfoProvider, IPluginOutputMapProvider, IPluginOutputAssigner, IPluginOutputDescriber, IPluginOutputTriggerEditor, IPluginOutputSnapshots, IPluginOutputColorTester, IPluginOutputTriggerSyntax, IPluginSystemDefaults, IDiagnosticsSource
	{
		internal const string Id = "org.visualpinball.dof";
		private const string PinMameId = "org.visualpinball.pinmame";
		private const string PinUpId = "org.visualpinball.pinup";
		private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
		private static readonly Logger LibdofLogger = LogManager.GetLogger("DOF.libdof");
		private static int _libdofLog;
		private static int _libdofLogCalls;
		private static volatile bool _libdofLogClosed;

		public PluginDescriptor Descriptor { get; } = new PluginDescriptor(Id, "DOF",
			"Drives your cabinet's toys, such as flashers, contactors, shakers and LED strips, with a configuration from the DOF Config Tool.") {
			EnabledByDefault = true, Category = "Outputs", Order = 20,
			// PinMAME decides which ROM plays. PinUP's packs trigger DOF events from their first screens, so the triggers
			// are there before PinUP prepares.
			After = new[] { PinMameId }, Before = new[] { PinUpId },
			Provides = new[] { CabinetTriggerCapability.Id },
			// VpeDof is built for Windows x64, Linux x64 and macOS (arm64 and x86_64).
			Platforms = new[] { "windows", "linux", "macos" },
		};

		internal static readonly PluginSettingsSchema SettingsSchema = BuildSchema();
		public PluginSettingsSchema Schema => SettingsSchema;
		public IPluginSettingsProvider SettingsProvider => this;

		private readonly object _catalogLock = new object();
		private DofCatalog _catalog;
		private readonly object _detectionLock = new object();
		private (IReadOnlyList<DofDetectedDevice> Devices, DateTime When)? _detection;
		private volatile DofConfigStore _store;

		// held while the store moves (Create) and while an import checks what it goes into and runs: an import ends in the
		// folder the user was asked about
		private readonly object _storeMove = new object();
		private volatile PluginOutputLeases _leases;
		private readonly object _wiringLock = new object();
		private DofOutputWiring _wiring;
		private string _wiringRoot;
		private DateTime _wiringStamp;
		// one change of a wiring file at a time in the process, whichever factory makes it
		private static readonly object WiringFileLock = new object();

		/// <param name="root">The folder of the imported configurations; the Player's plugin folder when null.</param>
		internal DofPluginFactory(string root)
		{
			_store = new DofConfigStore(root);
		}

		/// <summary>The imported configurations. Shared by the settings and the games, so a game's revision lease holds.</summary>
		internal DofConfigStore Store => _store;

		/// <summary>Creates the DOF instance of games; tests replace it.</summary>
		internal Func<string, Session.IDofNative> NativeFactory { get; set; }

		/// <summary>Sends the requests to the DOF Config Tool; the system's when null. Tests answer them.</summary>
		internal Func<HttpMessageHandler> ConfigToolHandler { get; set; }

		/// <summary>Creates the DOF instance of port tests; tests replace it.</summary>
		internal Func<string, IDofTestNative> TestNativeFactory { get; set; }

		/// <summary>The serial ports of this computer, with what they are; tests replace it.</summary>
		internal Func<IReadOnlyList<(string Port, string Description)>> SerialPortsFactory { get; set; } = LocalSerialPorts;

		/// <summary>How long a port test keeps the output on.</summary>
		internal TimeSpan PulseDuration { get; set; } = TimeSpan.FromSeconds(1);

		/// <summary>How long a port test waits for every controller to confirm that its outputs are off.</summary>
		internal TimeSpan ConfirmTimeout { get; set; } = DofPortTest.DefaultConfirmTimeout;

		public IPlayerPlugin Create(PluginApplicationContext context)
		{
			// The settings can be used before the host creates the plugin, so the store starts where the Player keeps
			// plugin folders; the host's own folder wins once it is known.
			var root = ConfigurationRoot(context.Configuration.DirectoryFor(context.Plugin));
			lock (_storeMove) {
				if (!string.Equals(Path.GetFullPath(root), _store.Root, StringComparison.OrdinalIgnoreCase)) {
					_store = new DofConfigStore(root);
				}
			}
			_leases = context.Capabilities.Find<PluginOutputLeases>(UnityPluginCapability.Outputs);
			ForwardLibdofLog();
			return new DofPlugin(context, this);
		}

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
		private static void Register()
		{
			var factory = new DofPluginFactory(DefaultRoot());
			PlayerPluginRegistry.Register(factory);
			// what the settings pages find out goes into error reports, with or without a game; one factory at a time
			// where the editor keeps the last play session's
			if (_reported != null) {
				DiagnosticsContext.Unregister(_reported);
			}
			_reported = factory;
			DiagnosticsContext.Register(factory);
		}

		private static DofPluginFactory _reported;

		internal static string ConfigurationRoot(string pluginDirectory) => Path.Combine(pluginDirectory, "config");

		// Where the Player keeps the plugin's folder (PlayerUserConfigStore.ConfigDirectory/plugins/<id>).
		private static string DefaultRoot()
		{
			var profile = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
			if (string.IsNullOrWhiteSpace(profile)) {
				profile = Application.persistentDataPath;
			}
			return ConfigurationRoot(Path.Combine(profile, Application.productName, "plugins", Id));
		}

		/// <summary>
		/// Sends libdof's log lines to the log, until the application quits or, in the editor, the scripts reload: the
		/// native library outlives the scripting domain, so it must not call into one that is unloading.
		/// </summary>
		private static void ForwardLibdofLog()
		{
			if (Interlocked.Exchange(ref _libdofLog, 1) != 0) {
				return;
			}
			try {
				_libdofLogClosed = false;
				DofLibrary.SetLog(OnLibdofLog, DofLogLevel.Info);
				Application.quitting += StopLibdofLog;
#if UNITY_EDITOR
				UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += StopLibdofLog;
#endif
			} catch (Exception e) {
				Logger.Warn(e, "[DOF] The native DOF library could not be loaded.");
			}
		}

		// libdof's threads.
		private static void OnLibdofLog(DofLogLevel level, string message)
		{
			Interlocked.Increment(ref _libdofLogCalls);
			try {
				if (!_libdofLogClosed) {
					LibdofLogger.Log(LogLevelOf(level), message);
				}
			} finally {
				Interlocked.Decrement(ref _libdofLogCalls);
			}
		}

		/// <summary>
		/// Main thread: takes the log sink back from libdof and waits, briefly, for lines it is still delivering. Before
		/// the scripts reload and when the application quits.
		/// </summary>
		internal static void StopLibdofLog()
		{
			if (Interlocked.Exchange(ref _libdofLog, 0) == 0) {
				return;
			}
			_libdofLogClosed = true;
			Application.quitting -= StopLibdofLog;
#if UNITY_EDITOR
			UnityEditor.AssemblyReloadEvents.beforeAssemblyReload -= StopLibdofLog;
#endif
			try {
				DofLibrary.SetLog(null);
			} catch (Exception e) {
				Logger.Warn(e, "[DOF] Removing the native DOF library's log sink failed.");
			}
			var waited = Stopwatch.StartNew();
			while (Volatile.Read(ref _libdofLogCalls) > 0 && waited.ElapsedMilliseconds < LogDrainTimeoutMs) {
				Thread.Sleep(1);
			}
		}

		private const int LogDrainTimeoutMs = 500;

		internal static NLog.LogLevel LogLevelOf(DofLogLevel level)
		{
			switch (level) {
				case DofLogLevel.Error: return NLog.LogLevel.Error;
				case DofLogLevel.Warning: return NLog.LogLevel.Warn;
				case DofLogLevel.Debug: return NLog.LogLevel.Debug;
				default: return NLog.LogLevel.Info;
			}
		}

		#region Schema

		// a property: the schema is built by a static field before the static fields after it
		private static PluginWizard ImportWizard => new PluginWizard("Import a DOF configuration", "Where does your configuration come from?",
			new PluginWizardChoice("By zip file", "Import the directoutputconfig.zip you downloaded from the DOF Config Tool at VPUniverse. It replaces the ini files and the other files it has; the rest stays, such as how your boards are set up.",
				"ImportZip", "import-zip"),
			new PluginWizardChoice("By existing folder", "Import the configuration of a DOF installation on this computer. It replaces the whole configuration; the folder is copied, never changed.",
				"ImportFolder", "import-folder"),
			new PluginWizardChoice("By API key", "Download your configuration from the DOF Config Tool at VPUniverse directly, with your cabinet's API key. VPE contacts the Config Tool only for this.",
				"ConfigToolKey", "import-config-tool", "Download and import"));

		private static PluginSettingsSchema BuildSchema() => new PluginSettingsSchema(2,
			new PluginSettingsGroup("Configuration", "What DOF drives your toys with: the files of the DOF Config Tool, and how your boards are set up where DOF doesn't set them up itself. A new configuration applies from the next game.",
				new PluginField("ActiveConfig", "Imported configuration", SettingKind.Info) { Provider = "configuration" },
				new PluginField("Import", "Import", SettingKind.Action) { AttachTo = "ActiveConfig", Wizard = ImportWizard },
				new PluginField("ShowImport", "Show details", SettingKind.Action) { Provider = "show-import", AttachTo = "ActiveConfig" },
				new PluginField("LeaveBoardsToDof", "Let DOF set up the boards", SettingKind.Action) { Provider = "leave-boards-to-dof", AttachTo = "ActiveConfig" },
				new PluginField("ClearConfig", "Clear configuration", SettingKind.Action) { Provider = "clear-config", AttachTo = "ActiveConfig" },
				// what the import wizard asks for; the page doesn't show them
				// a single file, such as Cabinet.xml, imports too: all files come second
				new PluginField("ImportZip", "Zip file", SettingKind.File) { Default = "",
					FileFilters = new[] { new PluginFileFilter("Zip files", "zip"), new PluginFileFilter("All files", "*") },
					Description = "A directoutputconfig.zip, or a single file such as Cabinet.xml." },
				new PluginField("ImportFolder", "Configuration folder", SettingKind.Folder) { Default = "",
					Description = "The folder with the directoutputconfig ini files, such as C:\\DirectOutput\\Config." },
				new PluginField("ConfigToolKey", "API key", SettingKind.Text) { Default = "", Secret = true,
					Description = "Your cabinet's API key, from the Cabinets page of the DOF Config Tool. It is kept in your settings on this computer and sent to the Config Tool when you download." }),
			new PluginSettingsGroup("Hardware", "The connected boards DOF knows, found without opening them, and what the configuration wires to their outputs. Testing an output turns it on for a moment, outside a game; All off turns every output off, such as one a game that crashed left on. Where your cabling differs from the configuration, rewire an output: the toy it had moves to where the chosen one was, with what fires it. Where the configuration has the wrong toy on an output, only name what it drives. Games and tests use it at once, with every configuration you import.",
				new PluginField("Devices", "Connected boards", SettingKind.Info) { Provider = "devices" },
				new PluginField("Detect", "Detect again", SettingKind.Action) { Provider = "detect", AttachTo = "Devices" },
				new PluginField("AllOff", "All off", SettingKind.Action) { Provider = "all-off", AttachTo = "Devices" },
				new PluginField("ResetWiring", "Reset outputs", SettingKind.Action) { Provider = "reset-wiring", AttachTo = "Devices" },
				new PluginField("Outputs", "Outputs", SettingKind.Outputs) { Provider = "outputs", FullWidth = true }),
			new PluginSettingsGroup("Serial ports", "Changes the serial port of a board, such as an LED strip controller, for when it got another port on this computer.",
				new PluginField("SerialControllers", "Serial controllers", SettingKind.Info) { Provider = "serial-ports" },
				new PluginField("SerialOverrides", "Ports", SettingKind.Collection) { Default = new JArray(), FullWidth = true, AddLabel = "Add a controller",
					Description = "A board on a serial port, and the port to use. Applied to the active configuration and to every import.",
					Children = new[] {
						new PluginField("Controller", "Controller", SettingKind.Choice) { Default = "", Provider = "serial-controllers", Row = "port" },
						new PluginField("Port", "Port", SettingKind.Choice) { Default = "", Provider = "serial-port-names", Row = "port" },
					} },
				new PluginField("ApplySerialOverrides", "Apply ports", SettingKind.Action) { Provider = "apply-serial-overrides", AttachTo = "SerialOverrides" }),
			new PluginSettingsGroup("This game", "Which configuration rows the game uses, and what of the game fires each toy.",
				new PluginField("Rom", "Game name", SettingKind.Text) { Default = "", Scope = ConfigurationScope.GameOnly, Provider = "rom",
					Description = "The name the configuration's rows for this game go by, from the ROM the game plays or the name the table sets for DOF. DOF takes the rows of exactly this name, else the rows named like its start, such as t2 for t2_l8. Empty it to go back to the game's own." },
				new PluginField("GameOutputs", "What fires the toys", SettingKind.Outputs) { Scope = ConfigurationScope.GameOnly, Provider = GameOutputsProvider, FullWidth = true,
					Description = "What the configuration's rows fire each toy with in this game. Choose a toy to fire it with something else: it applies to this game only, and stays when you import a configuration again." })) {
			// 2: the game name is typed, and an empty one is the game's own, which "auto" said before
			Migrations = new Dictionary<int, Func<JObject, JObject>> {
				[1] = values => {
					if (values.Value<string>("Rom") == DofGameSetup.Auto) {
						values.Remove("Rom");
					}
					return values;
				},
			},
		};

		#endregion

		#region Catalogs

		/// <summary>The catalog of a revision, read once per revision.</summary>
		internal DofCatalog CatalogOf(DofRevision revision)
		{
			lock (_catalogLock) {
				if (_catalog == null || _catalog.Revision.Id != revision.Id) {
					_catalog = DofCatalog.Load(revision);
				}
				return _catalog;
			}
		}

		public Task<PluginChoiceCatalog> DiscoverAsync(string provider, PluginChoiceRequest request, CancellationToken cancellation)
			=> Task.Run(() => Discover(provider, request, cancellation), cancellation);

		private PluginChoiceCatalog Discover(string provider, PluginChoiceRequest request, CancellationToken cancellation)
		{
			cancellation.ThrowIfCancellationRequested();
			// leased while it is read: an import may activate another one meanwhile, and a prune would delete this one
			using var lease = Store.AcquireForReading();
			var revision = lease?.Revision;
			var catalog = revision != null ? CatalogOf(revision) : null;
			var id = revision?.Id ?? "none";
			var choices = new List<PluginChoice>();
			switch (provider) {
				case "rom": {
					// what the game name box shows while it has no name of the user's, and what the name gives
					var game = request.Game;
					if (catalog == null || game == null) {
						return new PluginChoiceCatalog(id, choices) {
							EmptyMessage = catalog == null ? "Import a DOF configuration first: its rows go by game names." : "Choose a game in the library first.",
						};
					}
					var setting = request.Settings?.String("Rom", "") ?? "";
					var own = setting.Trim().Length == 0 || string.Equals(setting, DofGameSetup.Auto, StringComparison.Ordinal);
					var (rom, problem) = DofGameSetup.ResolveRom(setting, game.Value, null, null, catalog);
					var mapping = DofGameSetup.TableMapping(catalog, DofGameSetup.TableNames(request.Package?.Path, request.Package?.Title));
					// the configuration may know the table by its title: said, never used on its own, as another table can share it
					var mapped = mapping != null && (rom == null || catalog.Match(rom).Count == 0)
						? $" The configuration maps the table \"{mapping.Value.Key}\" to {mapping.Value.Value}: type that to use it." : "";
					if (rom == null) {
						return new PluginChoiceCatalog(id, choices) { EmptyMessage = (problem ?? "") + mapped };
					}
					var rows = catalog.Match(rom);
					// the game's own name shown as the rows go by it, such as t2 for t2_l8, where they all have that name
					var names = rows.Select(r => r.Rom).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
					var shown = own && names.Count == 1 ? names[0] : rom;
					// what to check the name against: the game's ROM, the rows it takes, and the rows of games named alike that it
					// doesn't, such as another game's of the same name, or a version the name is not specific enough for
					var said = new StringBuilder();
					var key = game.Value.Key?.Trim() ?? "";
					said.Append(key.Length > 0 ? $"This game's ROM: {key}." : "This game has no ROM.");
					// the table may name the game for DOF itself, which only shows as it runs
					said.Append('\n').Append(rows.Count == 0
						? (own ? $"Matches no rows, unless the table names the game for DOF itself.{mapped}" : $"Matches no rows: nothing in the cabinet responds to this game.{mapped}")
						: "Matches " + string.Join("; ", rows.GroupBy(r => r.Rom, StringComparer.OrdinalIgnoreCase)
							.Select(g => $"{g.Key} on {Devices(catalog, g.Select(r => r.Device))}")) + ".");
					// games named alike: rows that start like the name, the game's own ROM rather than one with the gamelogic in front
					var stem = (own && key.Length > 0 ? key : rom).Split('_')[0];
					var alike = catalog.Rows.Select(r => r.Rom)
						.Where(n => stem.Length > 0 && n.StartsWith(stem, StringComparison.OrdinalIgnoreCase) && !names.Contains(n, StringComparer.OrdinalIgnoreCase))
						.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
					if (alike.Count > 0) {
						const int most = 12;
						var listed = string.Join(", ", alike.Take(most)) + (alike.Count > most ? $" and {alike.Count - most} more" : "");
						said.Append('\n').Append($"Doesn't match {listed}: type one to use its rows.");
					}
					choices.Add(new PluginChoice(shown, shown, said.ToString()));
					return new PluginChoiceCatalog(id, choices);
				}
				case "serial-controllers": {
					foreach (var controller in catalog?.Controllers.Where(c => c.UsesSerialPort) ?? Enumerable.Empty<DofCatalogController>()) {
						if (choices.All(c => c.Id != controller.Name)) {
							choices.Add(new PluginChoice(controller.Name, $"{controller.Name} ({controller.Type})",
								controller.SerialPort != null ? $"On {controller.SerialPort} in the active configuration." : "No port is set for it yet."));
						}
					}
					// a port saved for a board the configuration no longer has stays, so removing it is the user's call
					foreach (var name in SerialOverrides(request.Settings).Keys.Where(n => choices.All(c => c.Id != n))) {
						choices.Add(new PluginChoice(name, name + " (not in the configuration)", "The active configuration sets up no board of this name on a serial port."));
					}
					return new PluginChoiceCatalog(id, choices) { EmptyMessage = "None of your boards is set up on a serial port." };
				}
				case "serial-port-names": {
					foreach (var (port, description) in SerialPortsOrNone()) {
						choices.Add(new PluginChoice(port, description.Length > 0 && description != port ? $"{port} · {description}" : port, "A serial port of this computer."));
					}
					// a board that is unplugged now keeps its port
					foreach (var port in SerialOverrides(request.Settings).Values.Distinct().Where(p => choices.All(c => c.Id != p))) {
						choices.Add(new PluginChoice(port, port + " (not connected)", "This computer has no such serial port now."));
					}
					return new PluginChoiceCatalog("ports", choices) { EmptyMessage = "This computer has no serial ports." };
				}
				default:
					return new PluginChoiceCatalog("empty", Array.Empty<PluginChoice>());
			}
		}

		/// <summary>The serial ports DOF finds on this computer, by name.</summary>
		private static IReadOnlyList<(string Port, string Description)> LocalSerialPorts()
			=> DofLibrary.EnumerateDevices().Where(d => d.Kind == DofDeviceKind.Serial && d.Path.Length > 0)
				.Select(d => (d.Path, d.Description)).OrderBy(p => p.Path, StringComparer.OrdinalIgnoreCase).ToList();

		private IReadOnlyList<(string Port, string Description)> SerialPortsOrNone()
		{
			try {
				return SerialPortsFactory();
			} catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException || e is DofException) {
				Logger.Warn(e, "[DOF] Listing the serial ports failed.");
				return Array.Empty<(string, string)>();
			}
		}

		private static string DescribeRows(DofCatalog catalog, string rom, string prefix)
		{
			var rows = catalog.Match(rom);
			return rows.Count == 0
				? $"{prefix}. The configuration has no rows for {rom}."
				: $"{prefix}: {rom} has rows on {Devices(catalog, rows.Select(r => r.Device))}.";
		}

		private static string Devices(DofCatalog catalog, IEnumerable<int> numbers)
			=> string.Join(", ", numbers.Distinct().OrderBy(n => n).Select(n => {
				var device = catalog.Devices.FirstOrDefault(d => d.Number == n);
				return device != null ? $"{n} ({device.FileName})" : n.ToString();
			}));

		#endregion

		#region Information

		public Task<PluginInfo> DescribeAsync(string provider, PluginChoiceRequest request, CancellationToken cancellation)
			=> Task.Run(() => Describe(provider, request, cancellation), cancellation);

		private PluginInfo Describe(string provider, PluginChoiceRequest request, CancellationToken cancellation)
		{
			cancellation.ThrowIfCancellationRequested();
			switch (provider) {
				case "configuration":
				case "devices":
					PluginInfo info;
					Exception failed = null;
					try {
						info = provider == "configuration" ? DescribeConfiguration() : DescribeDevices();
					} catch (Exception e) {
						failed = e;
						throw;
					} finally {
						// what the page shows is what a report sent from it says, also where it could not show it
						NoteConfiguration(provider, failed);
					}
					return provider == "devices" ? NoteBoards(info) : info;
				case "serial-ports": return DescribeSerialPorts(request.Settings);
				default: return new PluginInfo("");
			}
		}

		/// <summary>
		/// The cabinet's controllers on serial ports, and whether this computer has their ports. Without any, and without saved
		/// ports, there is nothing to change, and the ports are hidden.
		/// </summary>
		private PluginInfo DescribeSerialPorts(PluginSettingsSnapshot settings)
		{
			using var lease = Store.AcquireForReading();
			var revision = lease?.Revision;
			var serial = revision != null ? CatalogOf(revision).Controllers.Where(c => c.UsesSerialPort).ToList() : new List<DofCatalogController>();
			// any record, also one still without its port, stays to be finished or removed
			var records = (settings.Value("SerialOverrides") as JArray)?.Count ?? 0;
			var hidden = serial.Count == 0 && records == 0 ? new[] { "SerialOverrides" } : Array.Empty<string>();
			if (revision == null) {
				return new PluginInfo("Import a DOF configuration first: it says which boards are on serial ports.", PluginInfoTone.Neutral) { HiddenFields = hidden };
			}
			if (serial.Count == 0) {
				return new PluginInfo("None of your boards is set up on a serial port, so there is nothing to change here.", PluginInfoTone.Neutral) { HiddenFields = hidden };
			}
			var local = new HashSet<string>(SerialPortsOrNone().Select(p => p.Port), StringComparer.OrdinalIgnoreCase);
			var lines = serial.Select(c => Line(c.Name, c.SerialPort == null ? $"No port yet ({c.Type})"
				: local.Contains(c.SerialPort) ? $"{c.SerialPort} ({c.Type})" : $"{c.SerialPort} ({c.Type}), which this computer does not have")).ToList();
			var missing = serial.Count(c => c.SerialPort == null || !local.Contains(c.SerialPort));
			return missing == 0
				? new PluginInfo(serial.Count == 1 ? "1 controller on a serial port" : $"{serial.Count} controllers on serial ports", PluginInfoTone.Good, lines) { HiddenFields = hidden }
				: new PluginInfo(missing == 1 ? "1 controller has no port this computer has. Choose its port below." : $"{missing} controllers have no port this computer has. Choose their ports below.",
					PluginInfoTone.Warning, lines) { HiddenFields = hidden };
		}

		private PluginInfo DescribeConfiguration()
		{
			// leased while it is read: an import may activate another one meanwhile, and a prune would delete this one
			using var lease = Store.AcquireForReading();
			var revision = lease?.Revision;
			if (revision == null) {
				// Import alone: there is nothing to show, hand over or clear
				return new PluginInfo("No configuration imported yet.", PluginInfoTone.Neutral) { HiddenFields = new[] { "ShowImport", "LeaveBoardsToDof", "ClearConfig" } };
			}
			var catalog = CatalogOf(revision);
			var warnings = revision.CountWarnings();
			var origin = revision.ReadOrigin();
			var games = catalog.Rows.Select(r => r.Rom).Distinct(StringComparer.OrdinalIgnoreCase).Count();
			var lines = new List<KeyValuePair<string, string>> {
				Line("Imported", When(revision) + (origin != null ? ", from " + origin : "")),
				Line("Games", games == 1 ? "1 game" : $"{games} games"),
				Line("Devices", catalog.Devices.Count == 0 ? "No ini files" : string.Join(", ", catalog.Devices.Select(d => $"{d.Number} ({d.FileName})"))),
				Line("Boards", DescribeBoards(revision, catalog)),
			};
			if (catalog.TableConfigs.Count > 0) {
				lines.Add(Line("Table configs", $"{catalog.TableConfigs.Count}, kept but not loaded"));
			}
			// offered only where it changes something: boards DOF sets up itself, or a board VPE connects to its ini file
			var plan = HandoverOf(revision, catalog);
			var hidden = plan?.Changes == true || ConnectsABoard(catalog, plan) ? Array.Empty<string>() : new[] { "LeaveBoardsToDof" };
			return warnings == 0
				? new PluginInfo("Imported, without warnings", PluginInfoTone.Good, lines) { HiddenFields = hidden }
				: new PluginInfo(warnings == 1 ? "Imported, with 1 warning. Show details lists it." : $"Imported, with {warnings} warnings. Show details lists them.", PluginInfoTone.Warning, lines) { HiddenFields = hidden };
		}

		private PluginInfo DescribeDevices()
		{
			// All off drives the outputs of the active configuration, so there is nothing to turn off without one
			var unavailable = new List<string>();
			if (Store.Active == null) {
				unavailable.Add("AllOff");
			}
			// nothing to reset while no output is moved or named
			var hidden = Wiring.IsEmpty && (ReadPortNames(Store.Root)?.IsEmpty ?? false) ? new[] { "ResetWiring" } : Array.Empty<string>();
			IReadOnlyList<DofDetectedDevice> devices;
			DateTime when;
			try {
				(devices, when) = Detection(false);
			} catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException || e is DofException) {
				return new PluginInfo("The native DOF library could not be loaded: " + e.Message, PluginInfoTone.Problem, null, unavailable) { HiddenFields = hidden };
			}
			var lines = new List<KeyValuePair<string, string>> {
				Line("Checked", when.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture))
			};
			var use = BoardsInUse();
			var cards = devices.Select(device => Card(device, use)).ToList();
			return devices.Count == 0
				? new PluginInfo("No board DOF knows is connected", PluginInfoTone.Neutral, lines, unavailable) { HiddenFields = hidden }
				: new PluginInfo(devices.Count == 1 ? "1 board connected" : $"{devices.Count} boards connected", PluginInfoTone.Good, lines, unavailable) { Cards = cards, HiddenFields = hidden };
		}

		/// <summary>What a game makes of the connected boards with the active configuration; null without one.</summary>
		private BoardUse BoardsInUse()
		{
			// leased while it is read: an import may activate another one meanwhile, and a prune would delete this one
			using var lease = Store.AcquireForReading();
			var revision = lease?.Revision;
			if (revision == null) {
				return null;
			}
			var catalog = CatalogOf(revision);
			// the boards the action connects, also those leaving the others to DOF lets it connect
			var plan = HandoverOf(revision, catalog);
			var byAction = catalog.Controllers.Where(c => c.LeftToDof || c.Connectable || ConnectedBy(plan, c) && FiresALoadedIni(catalog, c)).Select(c => (c.Type, c.Number));
			return new BoardUse(catalog.HasCabinet, !catalog.HasCabinet || DofGameSetup.AutoConfigEnabled(revision),
				catalog.Controllers.Select(c => (c.Type, c.Number)), catalog.Devices.Where(d => d.Loaded).Select(d => d.Number),
				catalog.Devices.GroupBy(d => d.Number).ToDictionary(g => g.Key, g => g.First().FileName), catalog.Devices.Where(d => !d.Loaded).Select(d => d.Number),
				catalog.EquivalentDevices, catalog.CabinetFile, byAction, plan?.TurnsOnAutoConfig == true);
		}

		/// <summary>
		/// What libdof does with the boards it finds when a game starts: without a cabinet file, or with one that leaves its
		/// automatic setup on, it sets up every board the cabinet file doesn't name itself, as the ini device of its number.
		/// </summary>
		internal sealed class BoardUse
		{
			public readonly bool HasCabinet;
			public readonly bool AutoConfig;
			/// <summary>The controllers the cabinet file names: their type, such as <c>LedWiz</c>, and number (0 for none).</summary>
			public readonly HashSet<(string Type, int Number)> CabinetBoards;
			/// <summary>The N of the configuration's directoutputconfigN.ini files that libdof loads.</summary>
			public readonly HashSet<int> IniDevices;
			/// <summary>The N of the ones it skips, such as one without colours.</summary>
			public readonly HashSet<int> SkippedDevices;
			/// <summary>The devices the cabinet file's LedWiz equivalents stand for, through which DOF fires their ini files; null if unknown.</summary>
			public readonly HashSet<int> CabinetDevices;
			/// <summary>The name of the cabinet file, such as <c>Cabinet.xml</c>.</summary>
			public readonly string CabinetFile;
			/// <summary>
			/// The boards of the cabinet file that letting DOF set up the boards connects: those DOF then sets up itself
			/// (<see cref="DofCatalogController.LeftToDof"/>), and those VPE connects (<see cref="DofCatalogController.Connectable"/>).
			/// </summary>
			private readonly HashSet<(string Type, int Number)> _connectedByAction;
			/// <summary>Whether letting DOF set up the boards turns its own setup on, which the cabinet file turns off.</summary>
			public readonly bool ActionTurnsOnAutoConfig;
			private readonly IReadOnlyDictionary<int, string> _files;

			public BoardUse(bool hasCabinet, bool autoConfig, IEnumerable<(string Type, int Number)> cabinetBoards, IEnumerable<int> iniDevices,
				IReadOnlyDictionary<int, string> files = null, IEnumerable<int> skipped = null, IEnumerable<int> cabinetDevices = null, string cabinetFile = null,
				IEnumerable<(string Type, int Number)> connectedByAction = null, bool actionTurnsOnAutoConfig = true)
			{
				HasCabinet = hasCabinet;
				ActionTurnsOnAutoConfig = actionTurnsOnAutoConfig;
				AutoConfig = autoConfig;
				CabinetBoards = new HashSet<(string, int)>(cabinetBoards);
				IniDevices = new HashSet<int>(iniDevices);
				SkippedDevices = new HashSet<int>(skipped ?? Enumerable.Empty<int>());
				CabinetDevices = cabinetDevices == null ? null : new HashSet<int>(cabinetDevices);
				CabinetFile = cabinetFile ?? "Cabinet.xml";
				_connectedByAction = new HashSet<(string, int)>(connectedByAction ?? Enumerable.Empty<(string, int)>());
				_files = files ?? new Dictionary<int, string>();
			}

			/// <summary>The name of the ini file of a device as the configuration has it, such as directoutputconfig.ini for device 1.</summary>
			public string FileOf(int device) => _files.TryGetValue(device, out var name) && !string.IsNullOrEmpty(name) ? name : $"directoutputconfig{device}.ini";

			/// <summary>
			/// Whether the cabinet file names the board: by its number where libdof tells the boards of its type apart by one the
			/// ini device gives away, by its type alone otherwise. Null where only the board knows its number, such as a Pinscape's
			/// unit, and the cabinet file names one of its type.
			/// </summary>
			public bool? Names(string type, int device)
			{
				if (!CabinetBoards.Any(board => board.Type == type)) {
					return false;
				}
				var number = NumberOf(type, device);
				// a PacUIO's units start at 0, which is one of them, not its type alone
				return number < 0 ? (bool?)null : (number == 0 && type != "PacUIO") || CabinetBoards.Contains((type, number));
			}

			/// <summary>
			/// Whether letting DOF set up the boards connects the board to its ini file: every board of the cabinet file it can
			/// be is one DOF then sets up itself, or VPE connects.
			/// </summary>
			public bool ConnectedByAction(string type, int device)
			{
				var number = NumberOf(type, device);
				var named = CabinetBoards.Where(board => board.Type == type && (number < 0 || (number == 0 && type != "PacUIO") || board.Number == number)).ToList();
				return named.Count > 0 && named.All(_connectedByAction.Contains);
			}

			// the numbers libdof's automatic setup gives the boards, the other way round; 0 for a type it tells apart by none
			private static int NumberOf(string type, int device) => device <= 0 ? -1 : type switch {
				"LedWiz" => device,
				"PacLed64" => device - 19,
				"PacUIO" => device - 27,
				_ => 0,
			};
		}

		/// <summary>
		/// Whether a game sets the board up and what drives it, as its card says: as the cabinet file that names its type says,
		/// or by DOF itself, and driven by the ini file of its number.
		/// </summary>
		internal static (string Text, PluginInfoTone Tone) Status(string type, int device, BoardUse use)
		{
			if (use == null) {
				return ("Not in use: no configuration is imported", PluginInfoTone.Neutral);
			}
			var named = use.HasCabinet ? use.Names(type, device) : false;
			var file = use.CabinetFile;
			if (named == true) {
				// DOF fires an ini file through the LedWiz equivalent of its number, which a board the cabinet file names gets
				// from the cabinet file alone
				if (device > 0 && use.CabinetDevices != null && use.IniDevices.Contains(device) && !use.CabinetDevices.Contains(device)) {
					// DOF connects it once the cabinet file no longer names it, or VPE does as DOF would; one its toys use stays
					return ($"Named by {file}, but nothing connects it to {use.FileOf(device)}, so games don't drive it. "
						+ (use.ConnectedByAction(type, device)
							? "Let DOF set up the boards, under Configuration, to connect it."
							: $"Only {file} can: it needs a LedWiz equivalent for device {device}."),
						PluginInfoTone.Warning);
				}
				return ($"Set up as {file} says", PluginInfoTone.Good);
			}
			if (named == null && !use.AutoConfig) {
				return ($"Set up as {file} says, if it names this board's unit; DOF's own setup is off", PluginInfoTone.Neutral);
			}
			if (!use.AutoConfig) {
				return ($"Not set up: {file} doesn't name it and turns DOF's own setup off."
					+ (use.ActionTurnsOnAutoConfig ? " Let DOF set up the boards, under Configuration, to turn it on." : ""), PluginInfoTone.Warning);
			}
			var (from, to) = IniRange(type, device);
			var files = use.IniDevices.Where(n => n >= from && n <= to).OrderBy(n => n).Select(use.FileOf).ToList();
			var skipped = use.SkippedDevices.Where(n => n >= from && n <= to).OrderBy(n => n).Select(use.FileOf).ToList();
			if (files.Count == 0 && skipped.Count > 0) {
				return ($"Set up by DOF, but nothing drives it: DOF skips {string.Join(" and ", skipped)}, which {(skipped.Count == 1 ? "has" : "have")} no colours or no rows",
					PluginInfoTone.Warning);
			}
			if (files.Count == 0) {
				return (device > 0
					? $"Set up by DOF, but nothing drives it: the configuration has no directoutputconfig{device}.ini"
					: $"Set up by DOF, but nothing drives it: the configuration has no ini file for devices {from}–{to}", PluginInfoTone.Warning);
			}
			if (device > 0) {
				return ($"Set up by DOF, and games drive it with {files[0]}", PluginInfoTone.Good);
			}
			// only the board knows its unit number, which picks the file
			return (files.Count == 1
				? $"Set up by DOF, and games drive it with {files[0]} if that is its unit"
				: $"Set up by DOF, and games drive it with the one of {string.Join(", ", files)} of its unit", PluginInfoTone.Good);
		}

		// The ini devices a board can be: its own number, or the ones of its type where only the board knows its unit number.
		private static (int From, int To) IniRange(string type, int device)
		{
			if (device > 0) {
				return (device, device);
			}
			switch (type) {
				case "Pinscape": return (51, 66);
				case "PinscapePico": return (120, 135);
				case "DudesCab": return (90, 94);
				case "PinOne": return (11, 18);
				default: return (0, -1);
			}
		}

		/// <summary>
		/// A detected board as the Player shows it: its name, the ini device it gets, whether a game sets it up and drives it, and
		/// how it is connected.
		/// </summary>
		private static PluginInfoCard Card(DofDetectedDevice device, BoardUse use)
		{
			var info = device.Info;
			var title = BoardName(device.Type);
			// the name the board gives itself, where it says more than the type: "Virtual Pinscape KL25Z", not "PacLED64"
			var product = Letters(info.Product);
			var subtitle = product.Length > 0 && !product.StartsWith(Letters(device.Type), StringComparison.Ordinal) && !product.StartsWith(Letters(title), StringComparison.Ordinal)
				? info.Product.Trim() : null;
			var badge = device.Device > 0 ? $"Device {device.Device}" : $"Devices {device.DeviceRange.Replace('-', '–')}";
			var lines = new List<KeyValuePair<string, string>>();
			switch (info.Kind) {
				case DofDeviceKind.Serial:
					lines.Add(Line("Port", info.Description.Length > 0 ? $"{info.Path} · {info.Description}" : info.Path));
					break;
				case DofDeviceKind.Usb:
					lines.Add(Line("USB", $"{info.VendorId:X4}:{info.ProductId:X4} · bus {info.Bus}, port {info.PortPath}"));
					break;
				default:
					lines.Add(Line("USB", $"{info.VendorId:X4}:{info.ProductId:X4} · HID, interface {info.Interface}"));
					break;
			}
			if (!string.IsNullOrWhiteSpace(info.SerialNumber)) {
				lines.Add(Line("Serial number", info.SerialNumber.Trim()));
			}
			var (status, tone) = Status(device.Type, device.Device, use);
			return new PluginInfoCard(title, subtitle, badge, lines, device.Notes.Count > 0 ? string.Join(" ", device.Notes) : null) { Status = status, StatusTone = tone };
		}

		private static string BoardName(string type)
		{
			switch (type) {
				case "PinscapePico": return "Pinscape Pico";
				case "LedWiz": return "LED-Wiz";
				case "PacLed64": return "PacLED64";
				case "DudesCab": return "Dude's Cab";
				case "FT245RBitbangController": return "FT245R relay board";
				default: return type;
			}
		}

		private static string Letters(string text) => new string((text ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

		/// <summary>The boards last detected; detects them the first time, and again when asked to.</summary>
		private (IReadOnlyList<DofDetectedDevice> Devices, DateTime When) Detection(bool again)
		{
			lock (_detectionLock) {
				if (again || _detection == null) {
					IReadOnlyList<DofDeviceInfo> devices;
					try {
						devices = DofLibrary.EnumerateDevices();
					} catch (Exception e) {
						// a report says that the devices could not be asked for, not that nobody asked
						_detectionNote = new[] { Line("detection", DetectionFailed(e, DateTime.UtcNow)) };
						_boardsNote = null;
						throw;
					}
					_detection = (DofDetection.Detect(devices), DateTime.UtcNow);
					NoteDetection(devices, _detection.Value.Devices, _detection.Value.When);
				}
				return _detection.Value;
			}
		}

		private static string DescribeBoards(DofRevision revision, DofCatalog catalog)
		{
			if (!catalog.HasCabinet) {
				return "DOF sets up the boards it finds itself. Hardware shows which.";
			}
			// as a game reads it: the cabinet file the global config names, its root and AutoConfigEnabled as libdof finds them
			var autoConfig = DofGameSetup.AutoConfigEnabled(revision);
			var file = catalog.CabinetFile;
			var boards = string.Join(", ", catalog.Controllers.Select(c => c.SerialPort != null ? $"{c.Name} on {c.SerialPort}" : c.Name));
			if (catalog.Controllers.Count == 0) {
				return autoConfig
					? "DOF sets up the boards it finds itself. Hardware shows which."
					: $"None: {file} sets up no board, and turns DOF's own setup off";
			}
			return autoConfig
				? $"{boards} as {file} sets them up, and the other boards DOF finds itself"
				: $"{boards} as {file} sets them up. {file} turns DOF's own setup off, so DOF sets up no other board";
		}

		/// <summary>
		/// Whether letting DOF set up the boards connects a board of the cabinet file to its ini file, which nothing connects
		/// it to: a configuration imported before VPE did so on the import.
		/// </summary>
		private static bool ConnectsABoard(DofCatalog catalog, DofBoardHandover plan = null)
			=> catalog.Controllers.Any(c => (c.Connectable || ConnectedBy(plan, c)) && FiresALoadedIni(catalog, c) && !catalog.EquivalentDevices.Contains(c.Device));

		// Whether leaving the boards to DOF lets VPE connect a board of the cabinet file.
		private static bool ConnectedBy(DofBoardHandover plan, DofCatalogController controller)
			=> plan != null && plan.ConnectedUnits.Contains((controller.Type, controller.Number));

		// Whether a board stands for a device whose ini file libdof loads: connected to one it skips, it stays dark.
		private static bool FiresALoadedIni(DofCatalog catalog, DofCatalogController controller)
			=> controller.Device > 0 && catalog.Devices.Any(d => d.Number == controller.Device && d.Loaded);

		/// <summary>What leaving the boards to DOF would change in a revision, read once per revision; null without a cabinet file.</summary>
		private DofBoardHandover HandoverOf(DofRevision revision, DofCatalog catalog)
		{
			if (catalog.CabinetFile == null) {
				return null;
			}
			lock (_catalogLock) {
				if (_handover.Revision == revision.Id) {
					return _handover.Plan;
				}
			}
			DofBoardHandover plan;
			try {
				// the whole revision, as the action reads it: the global config decides whether the cabinet file goes
				plan = DofImporter.PlanLeavingBoardsToDof(revision);
			} catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is FormatException || e is System.Xml.XmlException || e is DofException) {
				Logger.Warn(e, "[DOF] Reading the board setup failed.");
				plan = null;
			}
			lock (_catalogLock) {
				_handover = (revision.Id, plan);
			}
			return plan;
		}

		// What leaving the boards to DOF would change in the revision of that id.
		private (string Revision, DofBoardHandover Plan) _handover;

		private static string When(DofRevision revision)
			=> revision.CreatedUtc?.ToLocalTime().ToString("d MMM yyyy, HH:mm", CultureInfo.InvariantCulture) ?? revision.Id;

		private static KeyValuePair<string, string> Line(string label, string value) => new KeyValuePair<string, string>(label, value);

		#endregion

		#region Outputs

		/// <summary>The outputs of a LedWiz, which ini devices 1 to 16 stand for; the Config Tool's header ends at the last one in use.</summary>
		private const int LedWizOutputs = 32;

		/// <summary>
		/// Why the outputs can't be tested: a host that shares its device reservations neither with the settings page nor before a
		/// game (<see cref="DofPortTest.NoLeases"/>).
		/// </summary>
		internal const string NoTestsYet = "Start a game once to test the outputs.";

		/// <summary>
		/// The host's device reservations for a settings request, so the outputs can be tested before a game created the
		/// plugin: the ones a game gets, so a test and another plugin never open a board at once. A request with the host's
		/// capabilities brings its own, none when the host publishes none; one without has those of the game that created the
		/// plugin.
		/// </summary>
		private PluginOutputLeases LeasesFor(PluginChoiceRequest request)
			=> request?.Capabilities != null ? request.Capabilities.Find<PluginOutputLeases>(UnityPluginCapability.Outputs) : _leases;

		public Task<PluginOutputMap> DescribeOutputsAsync(string provider, PluginChoiceRequest request, CancellationToken cancellation)
		{
			var leases = LeasesFor(request);
			return provider == GameOutputsProvider
				? DescribeGameOutputsAsync(request, leases, cancellation)
				: Task.Run(() => DescribeOutputs(provider, leases, cancellation), cancellation);
		}

		/// <summary>The field that shows what fires the toys in a game.</summary>
		internal const string GameOutputsProvider = "game-outputs";

		/// <summary>
		/// The boards a game has rows on, each toy with what fires it in the game; and the game's solenoids, lamps and switches
		/// by the names the table gives them, to pick from, with those the configuration uses in the game that it doesn't name.
		/// </summary>
		private async Task<PluginOutputMap> DescribeGameOutputsAsync(PluginChoiceRequest request, PluginOutputLeases leases, CancellationToken cancellation)
		{
			var (map, configured) = await Task.Run(() => DescribeGameOutputs(request, leases, cancellation), cancellation).ConfigureAwait(false);
			if (!map.TriggersEditable) {
				return map;
			}
			var named = await ReadGameOutputsAsync(request?.Package?.Path, PackagedGameInformation.ReadMappingsAsync,
				PackagedGameInformation.ReadMappingNumbersAsync, (e, message) => Logger.Warn(e, message), cancellation).ConfigureAwait(false);
			map.GameOutputs = WithConfigured(named, configured);
			return map;
		}

		/// <summary>
		/// The game's outputs a table package names, read with <paramref name="readMappings"/> and <paramref name="readNumbers"/>.
		/// A table's mappings name what a gamelogic engine numbers as the configuration does: by their numbers, or by names the
		/// engine drives by a number. When those numbers can't be read the numbered mappings still count, and when the mappings
		/// can't be read there are none; both are told to <paramref name="warn"/>. Cancelling is not caught.
		/// </summary>
		internal static async Task<IReadOnlyList<PluginGameOutput>> ReadGameOutputsAsync(string path,
			Func<string, CancellationToken, Task<MappingConfig>> readMappings, Func<string, CancellationToken, Task<MappingNumberLookup>> readNumbers,
			Action<Exception, string> warn, CancellationToken cancellation)
		{
			if (string.IsNullOrEmpty(path)) {
				return Array.Empty<PluginGameOutput>();
			}
			MappingConfig mappings;
			try {
				mappings = await readMappings(path, cancellation).ConfigureAwait(false);
			} catch (Exception e) when (!(e is OperationCanceledException)) {
				warn(e, "[DOF] The switches, coils and lamps of " + path + " could not be read.");
				return Array.Empty<PluginGameOutput>();
			}
			MappingNumberLookup numbers = null;
			try {
				numbers = await readNumbers(path, cancellation).ConfigureAwait(false);
			} catch (Exception e) when (!(e is OperationCanceledException)) {
				warn(e, "[DOF] The numbers the engine of " + path + " drives its named mappings by could not be read.");
			}
			return GameOutputsOf(mappings, numbers);
		}

		/// <summary>
		/// The game's outputs, those the configuration fires a toy with marked, and those it uses that the game doesn't list
		/// added: missing where the game lists others of their kind, else not known to be, such as the events a table fires itself.
		/// </summary>
		internal static IReadOnlyList<PluginGameOutput> WithConfigured(IReadOnlyList<PluginGameOutput> named, IEnumerable<string> configured)
		{
			var used = new HashSet<string>(configured ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
			var result = new List<PluginGameOutput>();
			var listed = new HashSet<char>(named.Where(o => o.Trigger.Length > 0).Select(o => char.ToUpperInvariant(o.Trigger[0])));
			foreach (var output in named) {
				output.Configured = used.Remove(output.Trigger);
				result.Add(output);
			}
			foreach (var trigger in used.Where(t => t.Length > 1 && t[0] != '$').OrderBy(t => "SLGWE".IndexOf(char.ToUpperInvariant(t[0])))
				.ThenBy(t => t.Length).ThenBy(t => t, StringComparer.Ordinal)) {
				result.Add(new PluginGameOutput(trigger.ToUpperInvariant(), "") {
					Kind = KindOf(trigger), Configured = true, Present = !listed.Contains(char.ToUpperInvariant(trigger[0])), Listed = false,
				});
			}
			return result;
		}

		private static PluginGameOutputKind KindOf(string trigger) => char.ToUpperInvariant(trigger[0]) switch {
			'S' => PluginGameOutputKind.Coil,
			'L' => PluginGameOutputKind.Lamp,
			'G' => PluginGameOutputKind.Gi,
			'W' => PluginGameOutputKind.Switch,
			_ => PluginGameOutputKind.Other
		};

		public PluginTriggerParse Parse(string trigger) => DofTriggerSyntax.Parse(trigger);

		public string Format(IReadOnlyList<PluginTriggerRule> rules) => DofTriggerSyntax.Format(rules);

		// the map, and what of the game the configuration fires toys with in it
		private (PluginOutputMap, IReadOnlyCollection<string>) DescribeGameOutputs(PluginChoiceRequest request, PluginOutputLeases leases,
			CancellationToken cancellation)
		{
			cancellation.ThrowIfCancellationRequested();
			var store = Store;
			using var lease = store.AcquireForReading();
			var revision = lease?.Revision;
			var none = Array.Empty<string>();
			if (revision == null) {
				return (new PluginOutputMap(Array.Empty<PluginOutputBoard>(), "Import a DOF configuration to see what fires the toys in this game."), none);
			}
			var catalog = CatalogOf(revision);
			var (_, rows, problem) = GameRows(request, catalog);
			if (rows.Count == 0) {
				return (new PluginOutputMap(Array.Empty<PluginOutputBoard>(), problem), none);
			}
			var configured = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var colors = new List<PluginNamedColor>();
			var detected = DetectedBoards(catalog);
			var wiring = ReadWiring(store.Root) ?? DofOutputWiring.None;
			var names = ReadNames(store.Root) ?? DofToyNames.None;
			var described = ReadPortNames(store.Root) ?? DofPortNames.None;
			var triggers = ReadTriggers(store.Root) ?? DofGameTriggers.None;
			var boards = new List<PluginOutputBoard>();
			foreach (var row in rows) {
				var device = catalog.Devices.FirstOrDefault(d => d.Number == row.Device);
				if (device == null) {
					continue;
				}
				DofIniRow ini;
				try {
					ini = DofIniRow.Read(Path.Combine(revision.ConfigDir, device.FileName), row.Rom);
				} catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) {
					Logger.Warn(e, "[DOF] The row of " + row.Rom + " could not be read from " + device.FileName + ".");
					ini = null;
				}
				// the names the user gave the outputs, not the RGB toys: the rows still have a column for each port of one
				var board = Board(device, detected, Reach(catalog, detected, device.Number), wiring, names, described, false);
				var rgb = DofGameConfig.RgbStarts(device, names);
				foreach (var setting in ini?.ResolvedSettings ?? Enumerable.Empty<string>()) {
					configured.UnionWith(DofTriggerSyntax.Parse(setting).Rules.SelectMany(r => r.Sources));
				}
				foreach (var color in device.Colors.Where(c => colors.All(known => !string.Equals(known.Name, c.Name, StringComparison.OrdinalIgnoreCase)))) {
					colors.Add(new PluginNamedColor(color.Name, color.Red, color.Green, color.Blue));
				}
				foreach (var output in board.Outputs) {
					// what drives the output is chosen and shown on the global page; here only what fires it, a note saying when
					// the user's trigger doesn't
					output.Toy = "";
					output.Note = "";
					if (!DofPortTest.TryParse(output.Id, out _, out var port) || port < 1
						|| output.Channel != PluginOutputChannel.None && output.Channel != PluginOutputChannel.Red) {
						continue;
					}
					// What fires it as the game runs: the user's trigger, unless a configuration imported since makes it not fit; kept
					// for one that fits it again, and changed like one that fits.
					var width = rgb.Contains(port) ? 3 : 1;
					var saved = triggers.SettingOf(row.Rom, device.Number, port);
					var applies = saved != null && ini != null && DofGameConfig.Change(ini, rgb, port, saved, out _) != null;
					// one saved on the green or blue of an RGB toy, from before an import made one of it, is reset with the toy
					var inside = width == 3 && (triggers.SettingOf(row.Rom, device.Number, port + 1) != null || triggers.SettingOf(row.Rom, device.Number, port + 2) != null);
					// as libdof reads it, the configuration's variables replaced: what the user's own can say too
					output.ConfiguredTrigger = (ini == null ? null : SettingOfToy(ini, port, width, true)) ?? "";
					output.Trigger = applies ? DofIniRow.Fit(saved, width == 3, out _) : output.ConfiguredTrigger;
					output.TriggerChanged = saved != null || inside;
					if (catalog.CabinetStrips.TryGetValue((device.Number, port), out var strip)) {
						output.ToyKind = PluginOutputToyKind.Area;
						output.ToyColumns = strip.Width;
						output.ToyRows = strip.Height;
					} else {
						output.ToyKind = width == 3 ? PluginOutputToyKind.Rgb : PluginOutputToyKind.Single;
					}
					if (saved != null && !applies || inside) {
						output.Note = "Yours doesn't fit";
					}
				}
				board.Toys = Array.Empty<PluginOutputToy>();
				board.AcceptsNewToys = false;
				boards.Add(board);
			}
			return (new PluginOutputMap(boards, problem, leases == null ? NoTestsYet : "") { TriggersEditable = boards.Count > 0, Colors = colors }, configured);
		}

		/// <summary>
		/// The ROM a game uses as its settings choose it, and the configuration's rows for it, one per device; with why it has
		/// none.
		/// </summary>
		private static (string Rom, IReadOnlyList<DofRomRow> Rows, string Problem) GameRows(PluginChoiceRequest request, DofCatalog catalog)
		{
			var game = request?.Game;
			if (game == null) {
				return (null, Array.Empty<DofRomRow>(), "Choose a game to see what fires the toys in it.");
			}
			var setting = request.Settings?.String("Rom", "") ?? "";
			var (rom, problem) = DofGameSetup.ResolveRom(setting, game.Value, null, null, catalog);
			if (rom == null) {
				return (null, Array.Empty<DofRomRow>(), problem ?? "The game has no name DOF knows: type the one the configuration uses under Game name.");
			}
			var rows = catalog.Match(rom);
			return (rom, rows, rows.Count == 0 ? $"The configuration has no rows for {rom}, so nothing fires the toys in this game." : "");
		}


		/// <summary>
		/// What of a game can fire a toy, from the table's mappings of a game numbered as the configuration does: its solenoids, flashers on solenoids,
		/// lamps, GI strings and switches, by number, each with the first name the table gives it. A mapping the table names
		/// instead of numbering it counts by the number the game's engine drives it by (<paramref name="numbers"/>), such as
		/// the flipper coils older PinMAME tables name <c>c_flipper_lower_right</c>.
		/// </summary>
		internal static IReadOnlyList<PluginGameOutput> GameOutputsOf(MappingConfig mappings, MappingNumberLookup numbers = null)
		{
			var outputs = new List<(char Letter, int Number, string Label)>();
			void Add(char letter, string id, string description)
			{
				// signed, as the trigger syntax reads them: PinMAME numbers some cabinet switches below zero
				if (int.TryParse(id?.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
					|| id != null && numbers != null && numbers(KindOf(letter.ToString()), id, out number)) {
					outputs.Add((letter, number, description?.Trim() ?? ""));
				}
			}
			foreach (var coil in mappings?.Coils ?? new List<CoilMapping>()) {
				Add('S', coil.Id, coil.Description);
			}
			foreach (var lamp in mappings?.Lamps ?? new List<LampMapping>()) {
				Add(lamp.IsCoil ? 'S' : lamp.Source == LampSource.GI ? 'G' : 'L', lamp.Id, lamp.Description);
			}
			foreach (var sw in mappings?.Switches ?? new List<SwitchMapping>()) {
				Add('W', sw.Id, sw.Description);
			}
			const string order = "SLGW";
			return outputs
				.GroupBy(o => (o.Letter, o.Number))
				.Select(g => (g.Key.Letter, g.Key.Number, Label: g.Select(o => o.Label).FirstOrDefault(l => l.Length > 0) ?? ""))
				.OrderBy(o => order.IndexOf(o.Letter)).ThenBy(o => o.Number)
				.Select(o => new PluginGameOutput(o.Letter + o.Number.ToString(CultureInfo.InvariantCulture), o.Label) { Kind = KindOf(o.Letter.ToString()) })
				.ToList();
		}

		/// <summary>What the user changed of the games' rows, of a folder; null when its file can't be read, after a few tries.</summary>
		private static DofGameTriggers ReadTriggers(string root)
		{
			for (var attempt = 1; ; attempt++) {
				try {
					return DofGameTriggers.Load(root);
				} catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) {
					if (attempt == 3) {
						Logger.Warn(e, "[DOF] What you changed of the games' triggers could not be read.");
						return null;
					}
					Thread.Sleep(20);
				}
			}
		}

		public Task<PluginActionResult> SetTriggerAsync(string provider, string output, string trigger, PluginChoiceRequest request, CancellationToken cancellation)
			=> Task.Run(() => provider != GameOutputsProvider ? new PluginActionResult(false, "Unknown DOF outputs.") : SetTrigger(output, trigger, request, cancellation), cancellation);

		/// <summary>
		/// Changes what fires the toy on a port in the game's row of its device: a trigger as libdof takes it, empty for nothing,
		/// null for the configuration's. Kept beside the configuration, for every configuration imported later.
		/// </summary>
		private PluginActionResult SetTrigger(string id, string trigger, PluginChoiceRequest request, CancellationToken cancellation)
		{
			cancellation.ThrowIfCancellationRequested();
			if (!DofPortTest.TryParse(id, out var device, out var port)) {
				return new PluginActionResult(false, "Unknown output.");
			}
			// an output nothing drives has its number as a negative port
			if (port < 1) {
				return new PluginActionResult(false, "Nothing is on that output, so nothing can fire it.");
			}
			var store = Store;
			using var lease = store.AcquireForReading();
			var revision = lease?.Revision;
			if (revision == null) {
				return new PluginActionResult(false, "Import a DOF configuration first.");
			}
			var catalog = CatalogOf(revision);
			var (rom, rows, problem) = GameRows(request, catalog);
			var matching = rows.Where(r => r.Device == device).ToList();
			var entry = catalog.Devices.FirstOrDefault(d => d.Number == device);
			if (matching.Count == 0 || entry == null) {
				return new PluginActionResult(false, rows.Count == 0 ? problem : $"The configuration has no row for {rom} on device {device}.");
			}
			var row = matching[0];
			DofIniRow ini;
			try {
				ini = DofIniRow.Read(Path.Combine(revision.ConfigDir, entry.FileName), row.Rom);
			} catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) {
				return new PluginActionResult(false, $"The row of {row.Rom} could not be read: {e.Message}");
			}
			if (ini == null) {
				return new PluginActionResult(false, $"{entry.FileName} has no row for {row.Rom} any more.");
			}
			var names = ReadNames(store.Root) ?? DofToyNames.None;
			var rgb = DofGameConfig.RgbStarts(entry, names);
			var width = rgb.Contains(port) ? 3 : 1;
			string setting = null;
			if (trigger != null) {
				setting = DofIniRow.Fit(trigger, width == 3, out var invalid);
				if (setting == null) {
					return new PluginActionResult(false, invalid);
				}
				if (setting.Length > DofGameTriggers.MaxLength) {
					return new PluginActionResult(false, $"A trigger can have {DofGameTriggers.MaxLength} characters at most.");
				}
				if (DofGameConfig.Change(ini, rgb, port, setting, out var unfit) == null) {
					return new PluginActionResult(false, unfit);
				}
				// what the configuration says is no change, also with its variables replaced
				if (SameAsConfigured(setting, ini, port, width)) {
					setting = null;
				} else if (setting.Length > 0) {
					// kept as the user wrote it, fitted where it is used (DofGameConfig.Change): a colour that only fitting it to an RGB
					// toy added doesn't keep it from firing the toy once it takes one output again
					setting = new string(trigger.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
				}
			}
			var header = port <= entry.Ports.Count ? entry.Ports[port - 1]?.Trim() ?? "" : "";
			// what the user says is on the port, where the configuration says otherwise
			header = (ReadPortNames(store.Root) ?? DofPortNames.None).Of(device, port)?.Name ?? header;
			var name = header.Length > 0 ? header : names.NameOf(device, port) ?? "";
			var toy = name.Length > 0 ? name : $"port {port} of device {device}";
			lock (WiringFileLock) {
				// a page left meanwhile changes nothing
				cancellation.ThrowIfCancellationRequested();
				var triggers = ReadTriggers(store.Root);
				if (triggers == null) {
					return new PluginActionResult(false, "What you changed of the games' triggers could not be read, so nothing was changed. Try again.");
				}
				try {
					cancellation.ThrowIfCancellationRequested();
					var next = triggers.With(row.Rom, device, port, setting);
					// what was saved on the green and blue goes with the toy (see DescribeGameOutputs)
					if (width == 3) {
						next = next.With(row.Rom, device, port + 1, null).With(row.Rom, device, port + 2, null);
					}
					next.Save(store.Root);
				} catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) {
					Logger.Warn(e, "[DOF] Saving the game triggers failed.");
					return new PluginActionResult(false, "Not changed: " + e.Message);
				}
			}
			Logger.Info($"[DOF] {toy} of {row.Rom} fires on {(setting == null ? "what the configuration says" : setting.Length == 0 ? "nothing" : setting)}.");
			var fires = setting == null ? $"{Capital(toy)} fires as the configuration says in {row.Rom}."
				: setting.Length == 0 ? $"Nothing fires {toy} in {row.Rom} now."
				: $"{setting} fires {toy} in {row.Rom} now.";
			return new PluginActionResult(true, DofOwnership.InUse ? fires + " A running game keeps what it started with: it applies from the next game." : fires);
		}

		private static string Capital(string text) => text.Length > 0 ? char.ToUpperInvariant(text[0]) + text.Substring(1) : text;

		private PluginOutputMap DescribeOutputs(string provider, PluginOutputLeases leases, CancellationToken cancellation)
		{
			cancellation.ThrowIfCancellationRequested();
			if (provider != "outputs") {
				return new PluginOutputMap(Array.Empty<PluginOutputBoard>());
			}
			// leased while it is read: an import may activate another one meanwhile, and a prune would delete this one; the wiring
			// of the same store
			var store = Store;
			using var lease = store.AcquireForReading();
			var revision = lease?.Revision;
			if (revision == null) {
				return new PluginOutputMap(Array.Empty<PluginOutputBoard>(), "Import a DOF configuration to see what it assigns to the outputs.");
			}
			var catalog = CatalogOf(revision);
			var detected = DetectedBoards(catalog);
			var wiring = ReadWiring(store.Root) ?? DofOutputWiring.None;
			var names = ReadNames(store.Root) ?? DofToyNames.None;
			var described = ReadPortNames(store.Root) ?? DofPortNames.None;
			var boards = catalog.Devices.Select(device => Board(device, detected, Reach(catalog, detected, device.Number), wiring, names, described)).ToList();
			return new PluginOutputMap(boards, "The configuration has no ini files, so it assigns nothing to the outputs.", leases == null ? NoTestsYet : "");
		}

		/// <summary>
		/// The connected boards that are ini devices: only without a cabinet file, when DOF sets up the boards it finds. A
		/// cabinet's controllers or toys, such as Art-Net or a LedWiz equivalent, can take a board's number instead.
		/// </summary>
		private IReadOnlyList<DofDetectedDevice> DetectedBoards(DofCatalog catalog)
		{
			if (catalog.HasCabinet) {
				return Array.Empty<DofDetectedDevice>();
			}
			try {
				return Detection(false).Devices;
			} catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException || e is DofException) {
				return Array.Empty<DofDetectedDevice>();
			}
		}

		/// <summary>
		/// The highest output DOF drives on an ini device with or without a row: what the cabinet file maps, or the outputs DOF
		/// sets up on a connected board of a fixed size.
		/// </summary>
		private static int Reach(DofCatalog catalog, IReadOnlyList<DofDetectedDevice> detected, int device)
		{
			var mapped = catalog.CabinetOutputs.TryGetValue(device, out var outputs) ? outputs : 0;
			var board = detected.FirstOrDefault(d => d.Device == device);
			return System.Math.Max(mapped, board == null ? 0 : FixedOutputs(board.Type));
		}

		// The outputs libdof's auto-configuration gives a board of a fixed size; 0 for one that reports its own, such as Pinscape.
		private static int FixedOutputs(string type)
		{
			switch (type) {
				case "LedWiz": return LedWizOutputs;
				case "PacDrive": return 16;
				case "PacLed64": return 64;
				case "PacUIO": return 96;
				case "FT245RBitbangController": return 8;
				default: return 0;
			}
		}

		/// <summary>
		/// The outputs of an ini device: what its header names on each port, and the three ports of each RGB toy as its red,
		/// green and blue, all named after the toy. Named after a board of its number when one is detected. Lists the toys its
		/// outputs can be given: the header's and the user's.
		/// </summary>
		/// <param name="mapped">The highest output DOF drives on the device with or without a row (<see cref="Reach"/>).</param>
		/// <param name="wiring">
		/// How the cabling differs from the configuration: each output shows the port that drives it, with a note where that is
		/// another one. The ids stay the ports', so a test of an output pulses the port that drives it; an output nothing drives
		/// has its number as a negative port.
		/// </param>
		/// <param name="names">The toys the user added, on ports past the configuration's.</param>
		/// <param name="described">What the user says the ports drive, where the configuration says otherwise.</param>
		/// <param name="shapes">Whether an RGB toy the user says is on a port takes the next two as well (see <see cref="DevicePorts"/>).</param>
		internal static PluginOutputBoard Board(DofCatalogDevice device, IReadOnlyList<DofDetectedDevice> detected, int mapped = 0, DofOutputWiring wiring = null,
			DofToyNames names = null, DofPortNames described = null, bool shapes = true)
		{
			wiring ??= DofOutputWiring.None;
			var ports = new DevicePorts(device, mapped, wiring, names, described, shapes);
			var outputs = new List<PluginOutput>(ports.Outputs);
			for (var number = 1; number <= ports.Outputs; number++) {
				var port = wiring.PortOn(device.Number, number);
				if (port == DofOutputWiring.Nothing) {
					outputs.Add(new PluginOutput(DofPortTest.Id(device.Number, -number), number, ""));
					continue;
				}
				var (name, channel) = ports.At(port);
				var toy = ports.ToyOf(port);
				// a toy the user added is on no output of the configuration's
				var moved = port == number || ports.Added(port) ? "" : $"Moved from {port}";
				var was = ports.Was(port);
				outputs.Add(new PluginOutput(DofPortTest.Id(device.Number, port), number, name, channel) {
					Note = was == null ? moved : moved.Length > 0 ? $"{moved} · {was}" : was,
					// none for a device the board lists no toys for
					Toy = toy > 0 && device.Number <= DofOutputWiring.MaxDevice ? ToyId(toy) : "",
				});
			}
			var board = detected.FirstOrDefault(d => d.Device == device.Number);
			var result = board != null
				? new PluginOutputBoard($"{board.Type} {device.Number}", $"Device {device.Number} · {device.FileName}", outputs)
				: new PluginOutputBoard($"Device {device.Number}", device.FileName, outputs);
			if (device.Number <= DofOutputWiring.MaxDevice) {
				// the user's own toys are RGB or not as the user says; the configuration's as it has them
				// an RGB toy the header doesn't name goes by the outputs the configuration has it on
				result.Toys = ports.Toys.Where(t => t.Name.Length > 0 || t.Rgb)
					.Select(t => new PluginOutputToy(ToyId(t.Port), t.Name.Length > 0 ? t.Name : UnnamedRgbToy(t.Port), t.Rgb) { RgbChangeable = ports.Added(t.Port) }).ToList();
				result.AcceptsNewToys = true;
			}
			return result;
		}

		internal static string UnnamedRgbToy(int port) => $"RGB toy of outputs {port}–{port + 2}";

		// A toy by its first port: the red one of an RGB toy.
		private static string ToyId(int port) => "p" + port.ToString(CultureInfo.InvariantCulture);

		private static bool TryParseToy(string id, out int port)
		{
			port = 0;
			return id != null && id.Length > 1 && id[0] == 'p' && int.TryParse(id.Substring(1), NumberStyles.None, CultureInfo.InvariantCulture, out port) && port > 0;
		}

		/// <summary>
		/// What is on the ports of an ini device: the configuration's header names, the colours of its RGB toys and the names of
		/// the toys the user added. Shows as many outputs as the board or the configuration has.
		/// </summary>
		private sealed class DevicePorts
		{
			private readonly int _device;
			private readonly int _portCount;
			private readonly DofToyNames _names;
			private readonly IReadOnlyList<string> _headers;
			// where the configuration's rows start an RGB toy
			private readonly HashSet<int> _rgb;
			// what is on each port, from port 1: the header's name, or the user's, and the colour of an RGB toy's port
			private readonly List<(string Name, PluginOutputChannel Channel)> _ports;
			// the first ports of the toys the user named otherwise than the configuration does
			private readonly HashSet<int> _described = new HashSet<int>();

			/// <param name="described">What the user says the ports drive, where the configuration says otherwise.</param>
			/// <param name="shapes">
			/// Whether an RGB toy the user says is on a port and the next two takes them, as the outputs show it; not as the game's
			/// rows have them, which still have a column for each.
			/// </param>
			internal DevicePorts(DofCatalogDevice device, int mapped, DofOutputWiring wiring, DofToyNames names, DofPortNames described = null, bool shapes = true)
			{
				_device = device.Number;
				_portCount = device.PortCount;
				_names = names ?? DofToyNames.None;
				_headers = device.Ports;
				described ??= DofPortNames.None;
				var count = System.Math.Max(device.Number >= 1 && device.Number <= 16 ? System.Math.Max(device.PortCount, LedWizOutputs) : device.PortCount, mapped);
				count = System.Math.Max(count, wiring.Extent(device.Number));
				_rgb = new HashSet<int>(device.RgbPorts);
				_ports = new List<(string, PluginOutputChannel)>(count);
				for (var port = 1; port <= count; port++) {
					var said = described.Of(device.Number, port);
					var name = said?.Name ?? HeaderOf(port);
					// an RGB toy the user says is here doesn't take a port the configuration starts one on
					var rgb = _rgb.Contains(port) || shapes && said?.Rgb == true && !_rgb.Contains(port + 1) && !_rgb.Contains(port + 2);
					if (said != null) {
						_described.Add(port);
					}
					if (rgb && port + 2 <= count) {
						_ports.Add((name, PluginOutputChannel.Red));
						_ports.Add((name, PluginOutputChannel.Green));
						_ports.Add((name, PluginOutputChannel.Blue));
						port += 2;
					} else {
						_ports.Add((name, PluginOutputChannel.None));
					}
				}
			}

			/// <summary>What the configuration's header names on a port; empty for none.</summary>
			internal string HeaderOf(int port) => port >= 1 && port <= _headers.Count ? _headers[port - 1]?.Trim() ?? "" : "";

			/// <summary>Whether the configuration's rows start an RGB toy on a port.</summary>
			internal bool ConfiguredRgb(int port) => _rgb.Contains(port);

			/// <summary>
			/// What the configuration has on the first port of a toy the user named otherwise, said for its output; null for one
			/// the user didn't name.
			/// </summary>
			internal string Was(int port)
			{
				if (!_described.Contains(port) || port < 1 || port > _ports.Count) {
					return null;
				}
				var header = HeaderOf(port);
				var (name, channel) = _ports[port - 1];
				if (!string.Equals(name, header, StringComparison.Ordinal)) {
					return header.Length > 0 ? $"Was {header}" : _rgb.Contains(port) ? "Was an RGB toy" : "Was nothing";
				}
				return channel == PluginOutputChannel.Red && !_rgb.Contains(port) ? "Was one output" : null;
			}

			/// <summary>How many outputs the board shows.</summary>
			internal int Outputs => _ports.Count;

			/// <summary>How many ports the configuration's rows have, named or not.</summary>
			internal int PortCount => _portCount;

			/// <summary>
			/// What is on a port: the header's name, or the user's past every port the configuration uses (a configuration that
			/// came to use the port takes it), and the colour of an RGB toy's port.
			/// </summary>
			internal (string Name, PluginOutputChannel Channel) At(int port)
			{
				var (name, channel) = port >= 1 && port <= _ports.Count ? _ports[port - 1] : ("", PluginOutputChannel.None);
				if (name.Length > 0 || channel != PluginOutputChannel.None || port <= _portCount) {
					return (name, channel);
				}
				var start = AddedStart(port);
				return start == 0 ? ("", channel)
					: _names.IsRgb(_device, start) ? (_names.NameOf(_device, start), PluginOutputChannel.Red + (port - start))
					: (_names.NameOf(_device, start), PluginOutputChannel.None);
			}

			// The first port of the toy the user added that a port is on, all of it past every port the configuration uses; 0 for none.
			private int AddedStart(int port)
			{
				var start = _names.StartOf(_device, port);
				return start > _portCount ? start : 0;
			}

			/// <summary>Whether the toy on these ports is on the board as a whole: each port on an output it shows, an RGB toy's in a row.</summary>
			internal bool Placed(DofOutputWiring wiring, IReadOnlyList<int> toy)
			{
				var first = wiring.OutputOf(_device, toy[0]);
				return toy.Select((p, i) => wiring.OutputOf(_device, p) == first + i).All(on => on) && first >= 1 && first + toy.Count - 1 <= Outputs;
			}

			/// <summary>Whether a port carries a toy the user added, past every port the configuration uses.</summary>
			internal bool Added(int port) => port > _portCount && AddedStart(port) != 0;

			/// <summary>The first port of the toy on a port: the red of an RGB toy, itself for a named one, 0 for none.</summary>
			internal int ToyOf(int port)
			{
				var (name, channel) = At(port);
				return channel == PluginOutputChannel.None ? (name.Length > 0 ? port : 0) : port - (channel - PluginOutputChannel.Red);
			}

			/// <summary>The ports of the toy on a port, all three of an RGB toy; empty for none.</summary>
			internal IReadOnlyList<int> PortsOf(int port)
			{
				var toy = ToyOf(port);
				return toy == 0 ? Array.Empty<int>() : At(toy).Channel == PluginOutputChannel.Red ? new[] { toy, toy + 1, toy + 2 } : new[] { toy };
			}

			/// <summary>The toys, by their first port: the configuration's in port order, then the user's.</summary>
			internal IEnumerable<(int Port, string Name, bool Rgb)> Toys
			{
				get {
					for (var port = 1; port <= _ports.Count; port++) {
						var (name, channel) = At(port);
						if (ToyOf(port) == port) {
							yield return (port, name, channel == PluginOutputChannel.Red);
						}
					}
					foreach (var port in _names.PortsOf(_device).Where(p => p > _ports.Count && p > _portCount)) {
						yield return (port, _names.NameOf(_device, port), _names.IsRgb(_device, port));
					}
				}
			}

			/// <summary>
			/// The first of <paramref name="count"/> ports in a row for a new toy: far past every port a configuration uses and
			/// every output the board shows (<see cref="DofToyNames.FirstPort"/>), so no game drives them, a later configuration
			/// won't use them, and they drive no output yet; and that no toy has, nor keeps free to become an RGB toy (the two
			/// after a toy of one output). 0 for none.
			/// </summary>
			internal int FreePorts(DofOutputWiring wiring, int count)
			{
				bool Free(int port)
				{
					var output = wiring.OutputOf(_device, port);
					return _names.StartOf(_device, port) == 0 && _names.NameOf(_device, port - 1) == null && _names.NameOf(_device, port - 2) == null
						&& (output == port || output == DofOutputWiring.Nothing);
				}
				for (var port = System.Math.Max(DofToyNames.FirstPort, System.Math.Max(_portCount, _ports.Count) + 1); port + count - 1 <= DofOutputWiring.MaxOutput; port++) {
					if (Enumerable.Range(port, count).All(Free)) {
						return port;
					}
				}
				return 0;
			}
		}

		public Task<PluginActionResult> TestOutputAsync(string provider, string output, PluginChoiceRequest request, CancellationToken cancellation)
		{
			var leases = LeasesFor(request);
			return Task.Run(() => {
				if (provider != "outputs" && provider != GameOutputsProvider) {
					return new PluginActionResult(false, "Unknown DOF outputs.");
				}
				try {
					NoteConfiguration();
					var result = PulsePort(output, leases, cancellation);
					// what the test said, for a report; device:port, as the page names the output
					Logger.Info($"[DOF] Test of {output}: {result.Message}");
					NoteTest(output, result.Success, result.Message);
					return result;
				} catch (DofException e) {
					Logger.Warn(e, $"[DOF] Test of {output} failed: {e.Message}");
					NoteTest(output, false, e.Message);
					return new PluginActionResult(false, e.Message);
				}
			}, cancellation);
		}

		/// <summary>
		/// The output wiring of the store's folder, read again when its file changed, such as by another settings page. Games
		/// and tests use it as they start; when it can't be read, every port drives its own output, and the log says so.
		/// </summary>
		internal DofOutputWiring Wiring => ReadWiring(Store.Root) ?? DofOutputWiring.None;

		// The next read reads the file, whatever its write time says: a file system may keep it too coarse to tell two saves apart.
		private void ForgetWiring()
		{
			lock (_wiringLock) {
				_wiring = null;
			}
		}

		/// <summary>The wiring of a folder, or null when its file can't be read, after a few tries.</summary>
		private DofOutputWiring ReadWiring(string root)
		{
			lock (_wiringLock) {
				var path = Path.Combine(root, DofOutputWiring.FileName);
				for (var attempt = 1; ; attempt++) {
					try {
						var stamp = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
						if (_wiring == null || _wiringRoot != root || _wiringStamp != stamp) {
							_wiring = DofOutputWiring.Load(root);
							_wiringRoot = root;
							_wiringStamp = stamp;
						}
						return _wiring;
					} catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) {
						_wiring = null;
						if (attempt == 3) {
							Logger.Warn(e, "[DOF] The output wiring could not be read; until it can, every output gets what the configuration puts on it.");
							return null;
						}
						Thread.Sleep(20);
					}
				}
			}
		}

		// A game keeps the wiring it started with.
		private static string WhenItApplies() => DofOwnership.InUse
			? "The running game keeps the wiring it started with: it applies from the next game."
			: "Games and tests use it from now on.";

		private static string Toy(string name) => name.Length > 0 ? name : "an RGB toy";

		// The output a port drives, or the number of an output nothing drives, given as a negative port.
		private static int OutputAt(DofOutputWiring wiring, int device, int port) => port < 0 ? -port : wiring.OutputOf(device, port);

		/// <summary>
		/// The name of an RGB toy on three outputs in a row that a run of outputs would take one or two of, so it would come
		/// apart; null for none. The toy that starts at <paramref name="moving"/> is left out, as it moves itself. One a new
		/// configuration put on outputs apart is free to move an output at a time, so it can be put back together.
		/// </summary>
		private static string Split(DevicePorts ports, DofOutputWiring wiring, int device, int? moving, IEnumerable<(int Start, int Count)> runs)
		{
			foreach (var toy in ports.Toys.Where(t => t.Rgb && t.Port != moving)) {
				var start = wiring.OutputOf(device, toy.Port);
				if (start == DofOutputWiring.Nothing || wiring.OutputOf(device, toy.Port + 1) != start + 1 || wiring.OutputOf(device, toy.Port + 2) != start + 2) {
					continue;
				}
				foreach (var (run, count) in runs) {
					var inside = Enumerable.Range(start, 3).Count(o => o >= run && o < run + count);
					if (inside != 0 && inside != 3) {
						return toy.Name;
					}
				}
			}
			return null;
		}

		public Task<PluginActionResult> AssignOutputAsync(string provider, string output, string toy, PluginChoiceRequest request, CancellationToken cancellation)
			=> Task.Run(() => provider != "outputs" ? new PluginActionResult(false, "Unknown DOF outputs.") : ChangeOutput(output, cancellation, (ports, wiring, names, device, number) => {
				if (toy == null) {
					return Empty(ports, wiring, names, device, number);
				}
				return TryParseToy(toy, out var port) && ports.ToyOf(port) == port
					? Give(ports, wiring, names, device, number, port)
					: (false, "That toy is not on this board any more.", null, null);
			}), cancellation);

		public Task<PluginActionResult> AddToyAsync(string provider, string output, string name, bool rgb, PluginChoiceRequest request, CancellationToken cancellation)
			=> Task.Run(() => provider != "outputs" ? new PluginActionResult(false, "Unknown DOF outputs.")
				: ChangeOutput(output, cancellation, (ports, wiring, names, device, number) => Add(ports, wiring, names, device, number, name, rgb)), cancellation);

		public Task<PluginActionResult> SetToyRgbAsync(string provider, string output, bool rgb, PluginChoiceRequest request, CancellationToken cancellation)
			=> Task.Run(() => provider != "outputs" ? new PluginActionResult(false, "Unknown DOF outputs.")
				: ChangeOutput(output, cancellation, (ports, wiring, names, device, number) => Shape(ports, wiring, names, device, number, rgb)), cancellation);

		public Task<PluginActionResult> DescribeOutputAsync(string provider, string output, string name, bool rgb, PluginChoiceRequest request, CancellationToken cancellation)
			=> Task.Run(() => provider != "outputs" ? new PluginActionResult(false, "Unknown DOF outputs.")
				: ChangeOutput(output, cancellation, (ports, wiring, names, described, device, number) => Describe(ports, wiring, names, described, device, number, name, rgb)), cancellation);

		/// <summary>
		/// Changes what an output of a device drives, by where it shows, as <paramref name="change"/> works it out from the
		/// ports, the wiring and the user's toys; and saves the wiring and toys it returns, the toys first, so a toy is never
		/// on an output without its name. Null for one that stays as it is.
		/// </summary>
		private PluginActionResult ChangeOutput(string id, CancellationToken cancellation,
			Func<DevicePorts, DofOutputWiring, DofToyNames, int, int, (bool Success, string Message, DofOutputWiring Wiring, DofToyNames Names)> change)
			=> ChangeOutput(id, cancellation, (ports, wiring, names, described, device, number) => {
				var (success, message, next, nextNames) = change(ports, wiring, names, device, number);
				return (success, message, next, nextNames, null);
			});

		/// <summary>
		/// Changes what an output of a device drives or what the user says it drives, as <paramref name="change"/> works it out;
		/// saves what it returns, the toys and the names first, so a toy is never on an output without its name.
		/// </summary>
		private PluginActionResult ChangeOutput(string id, CancellationToken cancellation,
			Func<DevicePorts, DofOutputWiring, DofToyNames, DofPortNames, int, int, (bool Success, string Message, DofOutputWiring Wiring, DofToyNames Names, DofPortNames Described)> change)
		{
			cancellation.ThrowIfCancellationRequested();
			if (!DofPortTest.TryParse(id, out var device, out var port)) {
				return new PluginActionResult(false, "Unknown output.");
			}
			if (device > DofOutputWiring.MaxDevice) {
				return new PluginActionResult(false, $"Device {device} can't be changed: DOF takes devices 1 to {DofOutputWiring.MaxDevice}.");
			}
			// one folder for the whole change, should the host move the store meanwhile
			var store = Store;
			using var lease = store.AcquireForReading();
			var revision = lease?.Revision;
			var catalog = revision != null ? CatalogOf(revision) : null;
			var entry = catalog?.Devices.FirstOrDefault(d => d.Number == device);
			if (entry == null) {
				return new PluginActionResult(false, "The configuration has no device " + device + ".");
			}
			lock (WiringFileLock) {
				var wiring = ReadWiring(store.Root);
				var names = ReadNames(store.Root);
				var described = ReadPortNames(store.Root);
				if (wiring == null || names == null || described == null) {
					return new PluginActionResult(false, "The output wiring could not be read, so nothing was changed. Try again.");
				}
				var ports = new DevicePorts(entry, Reach(catalog, DetectedBoards(catalog), device), wiring, names, described);
				var number = OutputAt(wiring, device, port);
				if (number < 1 || number > ports.Outputs) {
					return new PluginActionResult(false, "That output is not on the board any more.");
				}
				var (success, message, next, nextNames, nextDescribed) = change(ports, wiring, names, described, device, number);
				if (!success || next == null && nextNames == null && nextDescribed == null) {
					return new PluginActionResult(success, message);
				}
				var namesSaved = false;
				var describedSaved = false;
				try {
					if (nextNames != null) {
						nextNames.Save(store.Root);
						namesSaved = true;
					}
					if (nextDescribed != null) {
						nextDescribed.Save(store.Root);
						describedSaved = true;
					}
					next?.Save(store.Root);
				} catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentOutOfRangeException) {
					Logger.Warn(e, "[DOF] Saving the output wiring failed.");
					// a toy on no output would be left behind, and its name taken; names of a change that didn't happen
					try {
						if (namesSaved) {
							names.Save(store.Root);
						}
						if (describedSaved) {
							described.Save(store.Root);
						}
					} catch (Exception again) when (again is IOException || again is UnauthorizedAccessException) {
						Logger.Warn(again, "[DOF] Putting the toys back failed.");
					}
					return new PluginActionResult(false, "Not changed: " + e.Message);
				} finally {
					ForgetWiring();
				}
				Logger.Info($"[DOF] Output {number} of device {device}: {message}");
				// names alone change nothing a game drives
				return new PluginActionResult(true, next == null && nextNames == null ? message : $"{message} {WhenItApplies()}");
			}
		}

		/// <summary>
		/// Output <paramref name="number"/> drives a toy of the name the user typed, an RGB toy on it and the next two, or no toy
		/// for an empty name; for when the configuration has the wrong toy on it. Only names it: the port that drives the output
		/// and what fires it stay. A toy the user added is renamed, and made an RGB toy or not.
		/// </summary>
		private static (bool, string, DofOutputWiring, DofToyNames, DofPortNames) Describe(DevicePorts ports, DofOutputWiring wiring, DofToyNames names,
			DofPortNames described, int device, int number, string name, bool rgb)
		{
			var port = wiring.PortOn(device, number);
			if (port == DofOutputWiring.Nothing) {
				return (false, $"Nothing drives output {number}, so it has no toy to name. Turn on Rewire to give it one.", null, null, null);
			}
			var clean = DofToyNames.Clean(name);
			rgb &= clean.Length > 0;
			var (current, channel) = ports.At(port);
			var start = ports.ToyOf(port);
			if (channel == PluginOutputChannel.Green || channel == PluginOutputChannel.Blue) {
				var red = wiring.OutputOf(device, start);
				var on = red == DofOutputWiring.Nothing ? "its red output" : $"output {red}, its red";
				return (false, $"Output {number} is the {(channel == PluginOutputChannel.Green ? "green" : "blue")} of {Toy(current)}: name the toy on {on}.", null, null, null);
			}
			var isRgb = channel == PluginOutputChannel.Red;
			if (ports.Added(port)) {
				if (clean.Length == 0) {
					return (false, $"{Capital(current)} is a toy you added: turn on Rewire and choose Nothing to take it off the output.", null, null, null);
				}
				var same = ports.Toys.FirstOrDefault(t => t.Port != port && string.Equals(t.Name, clean, StringComparison.OrdinalIgnoreCase));
				if (same.Port > 0) {
					return (false, $"This board has {same.Name} already.", null, null, null);
				}
				if (clean == current && isRgb == rgb) {
					return (true, $"Output {number} is {clean} already.", null, null, null);
				}
				DofOutputWiring shapedWiring = null;
				var shapedNames = names;
				var shapedText = "";
				if (isRgb != rgb) {
					var (shaped, text, nextWiring, nextNames) = Shape(ports, wiring, names, device, number, rgb);
					if (!shaped) {
						return (false, text, null, null, null);
					}
					shapedWiring = nextWiring;
					shapedNames = nextNames ?? names;
					shapedText = " " + text;
				}
				var renamed = clean == current ? "" : $"{Capital(current)} is called {clean} now.";
				return (true, (renamed + shapedText).Trim(), shapedWiring, shapedNames.With(device, port, clean, rgb), null);
			}
			if (port > ports.PortCount) {
				return (false, $"No configuration fires what output {number} drives, so there is nothing to name. Turn on Rewire to give it a toy.", null, null, null);
			}
			var configured = ports.ConfiguredRgb(port);
			var header = ports.HeaderOf(port);
			// the configuration's RGB toy its header doesn't name, as the toys list it, or no name for it: as the configuration has it
			if (configured && header.Length == 0 && (clean.Length == 0 || clean == UnnamedRgbToy(port))) {
				clean = "";
				rgb = true;
			}
			if (configured && !rgb) {
				return (false, clean.Length == 0 ? "The configuration's rows have an RGB toy here, so it stays one: give it a name."
					: "The configuration's rows have an RGB toy here, so it stays one: name it with RGB on.", null, null, null);
			}
			// the toys of one output the configuration has on the next two, which the RGB toy takes
			var taken = new List<string>();
			if (rgb && !configured) {
				if (number + 2 > ports.Outputs) {
					return (false, $"An RGB toy takes three outputs in a row, and the board ends at {ports.Outputs}.", null, null, null);
				}
				for (var i = 1; i <= 2; i++) {
					var other = wiring.PortOn(device, number + i);
					if (other != port + i) {
						var has = other == DofOutputWiring.Nothing ? "drives nothing" : $"has what the configuration puts on output {other}";
						return (false, $"An RGB toy here takes the outputs after it as they are, and output {number + i} {has}. Turn on Rewire to move the toy here.", null, null, null);
					}
					var toy = ports.ToyOf(port + i);
					if (ports.At(port + i).Channel != PluginOutputChannel.None && toy != port) {
						return (false, $"That would split {Toy(ports.At(toy).Name)}: its red, green and blue stay together.", null, null, null);
					}
					if (toy == port + i && ports.At(toy).Name.Length > 0) {
						taken.Add(ports.At(toy).Name);
					}
				}
			}
			if (clean == current && isRgb == rgb) {
				return (true, clean.Length == 0 ? $"Output {number} has no toy already." : $"Output {number} is {clean} already.", null, null, null);
			}
			// what the configuration says is nothing to keep
			var next = clean == header && rgb == configured ? described.Without(device, port) : described.With(device, port, clean, rgb);
			if (rgb) {
				next = next.Without(device, port + 1).Without(device, port + 2);
			}
			var message = clean.Length == 0 && rgb ? $"Outputs {number} to {number + 2} are the configuration's RGB toy again."
				: clean.Length == 0 ? $"Output {number} has no toy now."
				: rgb ? $"Outputs {number} to {number + 2} are {clean} now, an RGB toy{(taken.Count == 0 ? "" : $", in place of {string.Join(" and ", taken)}")}."
				: $"Output {number} is {clean} now.";
			return (true, $"{message} What drives and fires {(rgb ? "them" : "it")} stays as it is.", null, null, next);
		}

		// Output `number` drives nothing: the toy on it is on no output then, all three outputs of an RGB toy.
		private static (bool, string, DofOutputWiring, DofToyNames) Empty(DevicePorts ports, DofOutputWiring wiring, DofToyNames names, int device, int number)
		{
			var port = wiring.PortOn(device, number);
			if (port == DofOutputWiring.Nothing) {
				// what was asked for: nothing to change
				return (true, $"Output {number} drives nothing already.", null, null);
			}
			var toy = ports.PortsOf(port);
			var name = ports.At(port).Name;
			if (toy.Count == 0) {
				return (true, $"Output {number} drives nothing now.", wiring.Remove(device, new[] { port }), null);
			}
			var outputs = toy.Select(p => wiring.OutputOf(device, p)).Where(o => o != DofOutputWiring.Nothing).OrderBy(o => o).ToList();
			var on = outputs.Count == 1 ? $"Output {outputs[0]} drives" : $"Outputs {string.Join(", ", outputs)} drive";
			return (true, $"{on} nothing now: {Toy(name)} is on no output.", wiring.Remove(device, toy), null);
		}

		// Output `number` drives the toy that starts on `toy`, an RGB toy the next two as well; what they drove goes where it was.
		private static (bool, string, DofOutputWiring, DofToyNames) Give(DevicePorts ports, DofOutputWiring wiring, DofToyNames names, int device, int number, int toy)
		{
			var moving = ports.PortsOf(toy);
			var name = ports.At(toy).Name;
			if (number + moving.Count - 1 > ports.Outputs) {
				return (false, $"{Toy(name)} takes three outputs in a row, and the board ends at {ports.Outputs}.", null, null);
			}
			if (moving.Select((p, i) => wiring.OutputOf(device, p) == number + i).All(on => on)) {
				return (false, moving.Count == 1 ? $"Output {number} drives {name} already." : $"Outputs {number} to {number + 2} drive {Toy(name)} already.", null, null);
			}
			var split = Split(ports, wiring, device, toy, new[] { (number, moving.Count) });
			if (split != null) {
				return (false, $"That would split {Toy(split)}: its red, green and blue move together. Give it other outputs first, or Nothing.", null, null);
			}
			// a toy on no output, off the board or apart has no place to give back: what it displaces is on no output then,
			// rather than off the board or apart in its turn
			var next = wiring.Assign(device, moving, number, !ports.Placed(wiring, moving));
			var where = moving.Count == 1 ? $"Output {number} drives {name} now." : $"Outputs {number} to {number + 2} drive {Toy(name)} now.";
			return (true, where + Displaced(ports, wiring, next, device, number, moving), next, null);
		}

		// Output `number` drives a new toy of the name the user typed, and the next two an RGB one's green and blue; what they drove
		// then drives nothing.
		private static (bool, string, DofOutputWiring, DofToyNames) Add(DevicePorts ports, DofOutputWiring wiring, DofToyNames names, int device, int number, string name,
			bool rgb)
		{
			var clean = DofToyNames.Clean(name);
			if (clean.Length == 0) {
				return (false, "Type the toy's name.", null, null);
			}
			var same = ports.Toys.FirstOrDefault(t => string.Equals(t.Name, clean, StringComparison.OrdinalIgnoreCase));
			if (same.Port > 0) {
				return (false, $"This board has {same.Name} already: choose it from the list.", null, null);
			}
			var count = rgb ? 3 : 1;
			if (number + count - 1 > ports.Outputs) {
				return (false, $"An RGB toy takes three outputs in a row: output {number} is too close to the end of the board.", null, null);
			}
			var split = Split(ports, wiring, device, null, new[] { (number, count) });
			if (split != null) {
				return (false, $"That would split {Toy(split)}: its red, green and blue move together. Choose Nothing for it first.", null, null);
			}
			// three ports for any toy, so one of one output can become an RGB toy where it is
			var port = ports.FreePorts(wiring, 3);
			if (port == 0) {
				return (false, "This board has no port left for a new toy.", null, null);
			}
			var moving = Enumerable.Range(port, count).ToArray();
			var next = wiring.Assign(device, moving, number, true);
			var withName = names.With(device, port, clean, rgb);
			var message = rgb ? $"Outputs {number} to {number + 2} drive {clean} now, an RGB toy; no configuration drives it yet."
				: $"Output {number} drives {clean} now; no configuration drives it yet.";
			return (true, message + Displaced(ports, wiring, next, device, number, moving), next, withName);
		}

		// The toy the user added on output `number` made an RGB toy on its output and the next two, or a toy of its output alone;
		// the outputs it no longer takes drive nothing.
		private static (bool, string, DofOutputWiring, DofToyNames) Shape(DevicePorts ports, DofOutputWiring wiring, DofToyNames names, int device, int number,
			bool rgb)
		{
			var port = wiring.PortOn(device, number);
			var start = port == DofOutputWiring.Nothing ? 0 : ports.ToyOf(port);
			if (start == 0) {
				return (false, $"Output {number} drives no toy.", null, null);
			}
			var name = ports.At(start).Name;
			var isRgb = ports.At(start).Channel == PluginOutputChannel.Red;
			if (!ports.Added(start)) {
				return (false, $"The configuration makes {Toy(name)} {(isRgb ? "an RGB toy" : "a toy of one output")}.", null, null);
			}
			if (isRgb == rgb) {
				return (true, $"{Toy(name)} is {(rgb ? "an RGB toy" : "a toy of one output")} already.", null, null);
			}
			var first = wiring.OutputOf(device, start);
			if (!rgb) {
				// its green and blue drive nothing then
				var single = wiring.Remove(device, new[] { start + 1, start + 2 });
				return (true, $"{Toy(name)} is a toy of output {first} alone now; outputs {first + 1} and {first + 2} drive nothing.", single,
					names.With(device, start, name, false));
			}
			if (first < 1 || first + 2 > ports.Outputs) {
				return (false, $"An RGB toy takes three outputs in a row, and the board ends at output {ports.Outputs}.", null, null);
			}
			for (var output = first + 1; output <= first + 2; output++) {
				var other = wiring.PortOn(device, output);
				var toy = other == DofOutputWiring.Nothing ? 0 : ports.ToyOf(other);
				if (toy != 0) {
					return (false, $"Output {output} drives {Toy(ports.At(toy).Name)}: choose Nothing for it first.", null, null);
				}
			}
			// its green and blue are the two ports after its own, which toys added since keep free (see FreePorts)
			if (start + 2 > DofOutputWiring.MaxOutput || names.StartOf(device, start + 1) != 0 || names.StartOf(device, start + 2) != 0) {
				return (false, $"{Toy(name)} can't become an RGB toy where it is: add it again as an RGB toy.", null, null);
			}
			// outputs that drove a port no toy is named on, which a game may use, drive the toy then: said, as when it is added
			var taken = Enumerable.Range(first + 1, 2).Where(o => wiring.PortOn(device, o) is var p && p != DofOutputWiring.Nothing && p <= ports.PortCount).ToList();
			var next = wiring.Assign(device, new[] { start, start + 1, start + 2 }, first, true);
			var said = taken.Count == 0 ? ""
				: taken.Count == 1 ? $" Port {wiring.PortOn(device, taken[0])}, which output {taken[0]} drove, drives nothing now."
				: $" Ports {wiring.PortOn(device, taken[0])} and {wiring.PortOn(device, taken[1])}, which outputs {taken[0]} and {taken[1]} drove, drive nothing now.";
			return (true, $"Outputs {first} to {first + 2} drive {Toy(name)} now, an RGB toy.{said}", next, names.With(device, start, name, true));
		}

		// Where the toys the outputs from `number` on had went: to the outputs the moved ones left, or to none.
		private static string Displaced(DevicePorts ports, DofOutputWiring before, DofOutputWiring after, int device, int number, IReadOnlyList<int> moving)
		{
			var text = new StringBuilder();
			var told = new HashSet<int>();
			for (var output = number; output < number + moving.Count; output++) {
				var port = before.PortOn(device, output);
				var toy = port == DofOutputWiring.Nothing || moving.Contains(port) ? 0 : ports.ToyOf(port);
				if (toy == 0 || !told.Add(toy)) {
					continue;
				}
				// all of the toy's ports: one of an RGB toy may be driven where the others aren't
				var now = ports.PortsOf(toy).Select(p => after.OutputOf(device, p)).ToList();
				var driven = now.Where(o => o != DofOutputWiring.Nothing).ToList();
				var name = ports.At(toy).Name;
				text.Append(driven.Count == 0 ? $" {Toy(name)} is on no output now."
					: driven.Count == now.Count && now.Select((o, i) => o - i).Distinct().Count() == 1 ? $" {Toy(name)} moved to output {now[0]}."
					: $" {Toy(name)} is on output{(driven.Count > 1 ? "s" : "")} {string.Join(", ", driven)} now.");
			}
			return text.ToString();
		}

		/// <summary>The toys the user added, of a folder, or null when their file can't be read, after a few tries.</summary>
		internal static DofToyNames ReadNames(string root)
		{
			for (var attempt = 1; ; attempt++) {
				try {
					return DofToyNames.Load(root);
				} catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) {
					if (attempt == 3) {
						Logger.Warn(e, "[DOF] The toys you added could not be read.");
						return null;
					}
					Thread.Sleep(20);
				}
			}
		}

		/// <summary>What the user says the ports drive, of a folder, or null when its file can't be read, after a few tries.</summary>
		internal static DofPortNames ReadPortNames(string root)
		{
			for (var attempt = 1; ; attempt++) {
				try {
					return DofPortNames.Load(root);
				} catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) {
					if (attempt == 3) {
						Logger.Warn(e, "[DOF] The names you gave the outputs could not be read.");
						return null;
					}
					Thread.Sleep(20);
				}
			}
		}

		#endregion

		#region Actions

		public Task<PluginActionResult> RunActionAsync(string action, PluginChoiceRequest request, CancellationToken cancellation)
		{
			var leases = LeasesFor(request);
			return Task.Run(() => RunAction(action, request, leases, cancellation), cancellation);
		}

		private PluginActionResult RunAction(string action, PluginChoiceRequest request, PluginOutputLeases leases, CancellationToken cancellation)
		{
			var result = RunActionUnlogged(action, request, leases, cancellation);
			// what the page said, for a report: an action that changes nothing writes nothing else
			Logger.Info($"[DOF] {action}: {(result.Success ? "" : "refused: ")}{result.Message}");
			// an import, a cleared configuration: what a report says about it is as of now
			NoteConfiguration();
			return result;
		}

		private PluginActionResult RunActionUnlogged(string action, PluginChoiceRequest request, PluginOutputLeases leases, CancellationToken cancellation)
		{
			try {
				switch (action) {
					case "import-zip": return Import(request.Settings.String("ImportZip").Trim(), DofImportMode.Merge, request, "Choose the zip or file to import.");
					case "import-folder": return Import(request.Settings.String("ImportFolder").Trim(), DofImportMode.Replace, request, "Choose the folder to import.");
					case "import-config-tool": return ImportFromConfigTool(request, cancellation);
					case "show-import": return ShowImport();
					case "leave-boards-to-dof": return LeaveBoardsToDof(request);
					case "clear-config": return ClearConfiguration(request);
					case "apply-serial-overrides": return ApplySerialOverrides(request.Settings);
					case "detect": return Detect();
					case "all-off": return AllOff(leases, cancellation);
					case "reset-wiring": return ResetWiring(request);
					default: return new PluginActionResult(false, "Unknown DOF action.");
				}
			} catch (DofException e) {
				Logger.Warn(e, "[DOF] " + action + " failed.");
				return new PluginActionResult(false, e.Message);
			}
		}

		private PluginActionResult Import(string source, DofImportMode mode, PluginChoiceRequest request, string missing)
		{
			if (source.Length == 0) {
				return new PluginActionResult(false, missing);
			}
			// not asked about what isn't there
			if (!File.Exists(source) && !Directory.Exists(source)) {
				return new PluginActionResult(false, "Not found: " + source);
			}
			// one file other than a zip is that file alone, which may well be the cabinet file
			var single = File.Exists(source) && !source.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
			// a format of its own, braces and all
			var file = Path.GetFileName(source).Replace("{", "{{").Replace("}", "}}");
			// one folder from the question to the end of the import
			lock (_storeMove) {
				var store = Store;
				var replacing = AskBeforeReplacing(store, request, "import-" + mode + "\n" + source, mode == DofImportMode.Replace
					? "Importing the folder replaces the whole configuration imported {0}, how your boards and LED strips are set up included."
					: single && source.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)
						? $"Importing {file} replaces all the ini files of the configuration imported {{0}}: a device it isn't the file of loses its own. Files it doesn't have stay, such as how your boards and LED strips are set up."
					: single
						? $"Importing replaces {file} of the configuration imported {{0}}. Its other files stay."
						: "Importing replaces the ini files of the configuration imported {0}, and the other files the import has. Files it doesn't have stay, such as how your boards and LED strips are set up.",
					out var agreed);
				if (replacing != null) {
					return replacing.Value;
				}
				// the ports go into the import itself
				var overrides = SerialOverrides(request.Settings);
				var report = new DofImporter(store).Import(source, mode, overrides);
				Logger.Info("[DOF] Import of " + source + ":\n" + report);
				Replaced(report, agreed);
				return Imported(report, overrides, "Imported.");
			}
		}

		/// <summary>Downloads the cabinet's configuration from the DOF Config Tool with its API key, and imports it as a zip of it.</summary>
		private PluginActionResult ImportFromConfigTool(PluginChoiceRequest request, CancellationToken cancellation)
		{
			var settings = request.Settings;
			var key = settings.String("ConfigToolKey").Trim();
			var problem = DofConfigToolClient.CheckKey(key);
			if (problem != null) {
				return new PluginActionResult(false, problem);
			}
			// asked before the download: nothing is fetched for an import the user doesn't want
			var store = Store;
			var replacing = AskBeforeReplacing(store, request, ConfigToolImport,
				"The download replaces the ini files of the configuration imported {0}. Files it doesn't have stay, such as how your boards and LED strips are set up.",
				out var agreed);
			if (replacing != null) {
				return replacing.Value;
			}
			byte[] zip;
			using (var client = new DofConfigToolClient("VisualPinballEngine-DOF/" + Descriptor.Version, ConfigToolHandler?.Invoke())) {
				// on a worker already (RunActionAsync)
				zip = client.DownloadAsync(key, cancellation).GetAwaiter().GetResult();
			}
			lock (_storeMove) {
				// into what the user agreed to while the download ran: not another folder, nor a configuration imported meanwhile
				if (!ReferenceEquals(Store, store) || Identity(store, store.Active, ConfigToolImport) != agreed) {
					return ChangedMeanwhile;
				}
				// the ports go into the import itself, as for a zip
				var overrides = SerialOverrides(settings);
				var report = new DofImporter(store).ImportDownload(zip, DofConfigToolClient.Origin, overrides, cancellation);
				Logger.Info($"[DOF] Import of {zip.Length} bytes from {DofConfigToolClient.Origin}:\n{report}");
				Replaced(report, agreed);
				return Imported(report, overrides, "Downloaded and imported.");
			}
		}

		/// <summary>
		/// The question an import asks when there is a configuration it replaces, and the user hasn't agreed yet; null when it
		/// can go ahead. There is no going back: the configuration it replaces is deleted.
		/// </summary>
		/// <param name="store">The store the import goes into.</param>
		/// <param name="request">The action's request, confirmed or not.</param>
		/// <param name="import">The import: its action and source.</param>
		/// <param name="what">What the import replaces, with {0} for when the configuration was imported.</param>
		/// <param name="agreed">What the import goes into, as the question is about it.</param>
		private PluginActionResult? AskBeforeReplacing(DofConfigStore store, PluginChoiceRequest request, string import, string what, out string agreed)
		{
			var active = store.Active;
			agreed = Identity(store, active, import);
			if (active == null) {
				return null;
			}
			if (request.Confirmed) {
				// What the last question was about: this import, into this folder, over this configuration. It stays agreed
				// until that import is done, so a download that failed can be tried again, and nothing else is.
				return Volatile.Read(ref _replaceAsked) == agreed ? (PluginActionResult?)null : ChangedMeanwhile;
			}
			Volatile.Write(ref _replaceAsked, agreed);
			return PluginActionResult.Ask(new PluginConfirmation("Replace your DOF configuration?",
				string.Format(CultureInfo.InvariantCulture, what, When(active)) + " This can't be undone.", "Replace"));
		}

		// What the last Replace question was about: the user agreed to that import replacing that configuration, not to another
		// import, one in another folder (Create can move the store), or replacing one imported meanwhile.
		private string _replaceAsked;

		private const string ConfigToolImport = "import-config-tool";

		// an import and what it goes into: the store's folder and its configuration then, none for an empty folder
		private static string Identity(DofConfigStore store, DofRevision active, string import) => import + "\n" + store.Root + "\n" + active?.Id;

		// the question is answered once the import it was about is in
		private void Replaced(DofImportReport report, string agreed)
		{
			var asked = Volatile.Read(ref _replaceAsked);
			if (report.Accepted && asked == agreed) {
				Interlocked.CompareExchange(ref _replaceAsked, null, asked);
			}
		}

		private static readonly PluginActionResult ChangedMeanwhile =
			new PluginActionResult(false, "The configuration changed meanwhile, so nothing was imported. Look at it again, then import.");

		// The folder and configuration the last Clear question was about: the user agreed to clear that one, not one imported
		// meanwhile, such as by another player using the same folder.
		private string _clearAsked;

		private PluginActionResult ClearConfiguration(PluginChoiceRequest request)
		{
			var store = Store;
			var active = store.Active;
			if (active == null) {
				return new PluginActionResult(false, "No DOF configuration is imported.");
			}
			var agreed = store.Root + "\n" + active.Id;
			if (!request.Confirmed) {
				Volatile.Write(ref _clearAsked, agreed);
				return PluginActionResult.Ask(new PluginConfirmation("Clear your DOF configuration?",
					$"This removes the configuration imported {When(active)}, how your boards and LED strips are set up included. DOF drives no toys from the next game until you import a configuration again. This can't be undone.",
					"Clear"));
			}
			var asked = Interlocked.Exchange(ref _clearAsked, null);
			// only after the question, about this folder and the configuration in it now: not one an import activated since
			if (asked != agreed || !store.Clear(active.Id)) {
				return new PluginActionResult(false, "The configuration changed meanwhile. Look at it again, then clear it.");
			}
			Logger.Info("[DOF] Configuration " + active.Id + " cleared.");
			return new PluginActionResult(true, "Cleared. From the next game DOF drives no toys until you import a configuration.");
		}

		// The folder and configuration the last question about leaving the boards to DOF was about.
		private string _leaveAsked;

		/// <summary>
		/// Leaves the boards DOF sets up itself to DOF in the active configuration (<see cref="DofImporter.LeaveBoardsToDof"/>),
		/// once the user agreed to what changes.
		/// </summary>
		private PluginActionResult LeaveBoardsToDof(PluginChoiceRequest request)
		{
			var store = Store;
			string id, file;
			DofBoardHandover plan;
			HashSet<(string, int)> lit;
			var ftdi = false;
			using (var lease = store.AcquireForReading()) {
				var revision = lease?.Revision;
				if (revision == null) {
					return new PluginActionResult(false, "No DOF configuration is imported.");
				}
				var catalog = CatalogOf(revision);
				file = catalog.CabinetFile;
				if (file == null) {
					return new PluginActionResult(false, "DOF already sets up all your boards itself.");
				}
				id = revision.Id;
				plan = HandoverOf(revision, catalog);
				// the boards whose ini file libdof loads: connected to one it skips, a board stays dark
				lit = new HashSet<(string, int)>(catalog.Controllers.Where(c => FiresALoadedIni(catalog, c)).Select(c => (c.Type, c.Number)));
				// where the file names one, the game reserves the FTDI chip already
				ftdi = catalog.Controllers.Any(c => c.Type == "FT245RBitbangController");
			}
			var agreed = store.Root + "\n" + id;
			if (!request.Confirmed) {
				Volatile.Write(ref _leaveAsked, agreed);
				return PluginActionResult.Ask(new PluginConfirmation("Let DOF set up your boards?", Handover(plan, file, lit, ftdi), "Let DOF set them up"));
			}
			lock (_storeMove) {
				// only what the question was about: not a configuration imported since
				if (Interlocked.Exchange(ref _leaveAsked, null) != agreed || !ReferenceEquals(Store, store) || store.Active?.Id != id) {
					return new PluginActionResult(false, "The configuration changed meanwhile. Look at it again, then try again.");
				}
				// the revision the user agreed to: not one a serial port edit made active since
				var report = new DofImporter(store).LeaveBoardsToDof(id);
				Logger.Info("[DOF] Boards left to DOF:\n" + report);
				if (!report.Accepted) {
					return new PluginActionResult(false, "Nothing changed: " + (report.RejectionReason ?? "the configuration could not be published."));
				}
				var message = new StringBuilder(plan?.RemovesCabinet == true
					? "Done. From the next game DOF sets up all your boards itself."
					: "Done. It applies from the next game.");
				AppendWarnings(message, report);
				return new PluginActionResult(true, message.ToString());
			}
		}

		/// <summary>What leaving the boards to DOF changes, as the question says it.</summary>
		internal static string Handover(DofBoardHandover plan, string file, ISet<(string, int)> lit = null, bool namesAnFtdiBoard = false)
		{
			// the boards it connects whose ini file libdof loads, which the action lights
			var connected = plan == null ? new List<string>()
				: plan.ConnectedBoards.Where((_, i) => lit == null || lit.Contains(plan.ConnectedUnits[i])).ToList();
			var connects = connected.Count > 0
				? $"VPE connects {List(connected)} to {(connected.Count == 1 ? "its ini file" : "their ini files")}, as DOF does for the boards it sets up itself. "
				: "";
			if (plan == null || !plan.Changes) {
				return connects.Length > 0
					? connects + "It applies from the next game."
					: $"VPE connects the boards {file} names to their ini files where nothing does, as DOF does for the boards it sets up itself. It applies from the next game.";
			}
			var text = new StringBuilder();
			if (plan.Boards.Count > 0) {
				var them = plan.Boards.Count == 1 ? "it" : "them";
				text.Append($"DOF sets up {List(plan.Boards)} itself when it finds {them}, so {file} no longer names {them}. ");
			}
			if (plan.TurnsOnAutoConfig) {
				text.Append($"DOF also sets up the other boards it finds, which {file} turns off. ");
				if (!namesAnFtdiBoard) {
					text.Append("Those include FT245R relay boards, whose FTDI chip a PinDMD 1 uses too: while PinDMD 1 is on in the DMD plugin, connected or not, DOF then doesn't start. ");
				}
			}
			text.Append(connects);
			text.Append(plan.RemovesCabinet
				? $"Nothing is left that only {file} sets up, so the configuration keeps no {file}."
				: plan.KeptBoards.Count > 0
					? $"{file} keeps setting up {List(plan.KeptBoards)}, and what else only it sets up, such as LED strips."
					: $"{file} keeps what only it sets up, such as LED strips.");
			return text.Append(" It applies from the next game.").ToString();
		}

		private static string List(IReadOnlyList<string> items)
			=> items.Count <= 1 ? string.Join("", items) : string.Join(", ", items.Take(items.Count - 1)) + " and " + items[items.Count - 1];

		private static PluginActionResult Imported(DofImportReport report, IReadOnlyDictionary<string, string> overrides, string done)
		{
			if (!report.Accepted) {
				return new PluginActionResult(false, "Not imported: " + (report.RejectionReason ?? "the configuration could not be published."));
			}
			var message = new StringBuilder(done + " It applies from the next game.");
			// where they weren't, a warning says why
			if (overrides.Count > 0 && report.SerialPortsApplied) {
				message.Append(" Your serial ports were applied to the boards that have them.");
			}
			AppendWarnings(message, report);
			return new PluginActionResult(true, message.ToString());
		}

		private static void AppendWarnings(StringBuilder message, DofImportReport report)
		{
			var warnings = report.Entries.Where(e => e.Severity == DofReportSeverity.Warning).ToList();
			if (warnings.Count == 0) {
				return;
			}
			message.Append(warnings.Count == 1 ? " 1 warning: " : $" {warnings.Count} warnings, the first: ").Append(warnings[0].Message);
			if (warnings.Count > 1) {
				message.Append(" Show details lists them all.");
			}
		}

		private PluginActionResult ShowImport()
		{
			using var lease = Store.AcquireForReading();
			var revision = lease?.Revision;
			if (revision == null) {
				return new PluginActionResult(false, "No DOF configuration is imported.");
			}
			// The Active configuration block already sums it up: the details are the controllers' types and the import report.
			var catalog = CatalogOf(revision);
			var text = new StringBuilder();
			if (catalog.Controllers.Count > 0) {
				text.Append("Controllers: ").Append(string.Join(", ", catalog.Controllers.Select(c => c.SerialPort != null ? $"{c.Name} ({c.Type}, {c.SerialPort})" : $"{c.Name} ({c.Type})"))).Append(".\n");
			}
			var report = revision.ReadReport();
			text.Append(string.IsNullOrWhiteSpace(report) ? $"Revision {revision.Id} has no import report." : report.Trim());
			return PluginActionResult.WithDetails(true, "", new PluginDetails("The imported configuration", text.ToString()));
		}

		private PluginActionResult ApplySerialOverrides(PluginSettingsSnapshot settings)
		{
			var overrides = SerialOverrides(settings);
			if (overrides.Count == 0) {
				return new PluginActionResult(false, "Add a controller and its port first.");
			}
			DofImportReport report;
			// one change of the configuration at a time, as an import or letting DOF set up the boards
			lock (_storeMove) {
				if (Store.Active == null) {
					return new PluginActionResult(false, "Import a DOF configuration first. The ports are applied to it.");
				}
				report = new DofImporter(Store).ApplySerialOverrides(overrides);
			}
			Logger.Info("[DOF] Serial ports:\n" + report);
			if (!report.Accepted) {
				return new PluginActionResult(false, "Not applied: " + report.RejectionReason);
			}
			var message = new StringBuilder("Applied. Save the settings to keep them for future imports. They apply from the next game.");
			AppendWarnings(message, report);
			return new PluginActionResult(true, message.ToString());
		}

		/// <summary>The serial overrides of the settings, by controller name.</summary>
		internal static IReadOnlyDictionary<string, string> SerialOverrides(PluginSettingsSnapshot settings)
		{
			var overrides = new Dictionary<string, string>(StringComparer.Ordinal);
			if (settings.Value("SerialOverrides") is JArray records) {
				foreach (var record in records.OfType<JObject>()) {
					var controller = record.Value<string>("Controller")?.Trim();
					var port = record.Value<string>("Port")?.Trim();
					if (!string.IsNullOrEmpty(controller) && !string.IsNullOrEmpty(port)) {
						overrides[controller] = port;
					}
				}
			}
			return overrides;
		}

		// The list itself is the Connected boards information, which the page shows again after the action.
		private PluginActionResult Detect()
		{
			var (detected, _) = Detection(true);
			Logger.Info("[DOF] Detected " + (detected.Count == 0 ? "no boards." : Boards(detected)));
			return new PluginActionResult(true, detected.Count == 0 ? "No board DOF knows is connected." : detected.Count == 1 ? "Found 1 board." : $"Found {detected.Count} boards.");
		}

		#region Diagnostics

		/// <summary>
		/// The section of error reports with what DOF's settings found out: the configuration in effect, what the last
		/// detection made of each device, and the boards as the Hardware page showed them. Unlike the game's "DOF"
		/// section it is there without a game, which is where a board that isn't found is reported from.
		/// </summary>
		public string DiagnosticsSection => "DOF setup";

		// What Describe writes. Kept by what the pages do, off the main thread: Describe reads no file and asks no device.
		private volatile IReadOnlyList<KeyValuePair<string, string>> _configurationNote;
		private volatile IReadOnlyList<KeyValuePair<string, string>> _detectionNote;
		private volatile IReadOnlyList<KeyValuePair<string, string>> _boardsNote;
		private volatile IReadOnlyList<KeyValuePair<string, string>> _testNote;
		// the names the owner gave in the configuration, as the last note of the configuration found them
		private volatile NoteNames _names = NoteNames.None;

		// The most characters of one line of the section, the most boards, and the most bytes of all of it as JSON: an
		// error report shows 8 KiB of a section.
		private const int MaxNoteChars = 600;
		private const int MaxNoteBoards = 12;
		private const int MaxSectionBytes = 7000;

		private static string Short(string text)
		{
			text = (text ?? "").Replace('\r', ' ').Replace('\n', ' ');
			return text.Length <= MaxNoteChars ? text : text.Substring(0, MaxNoteChars - 1) + "\u2026";
		}

		public void Describe(DiagnosticsWriter writer)
		{
			var detection = _detectionNote ?? new[] { Line("detection", "not run in this session: DOF's Hardware page runs it") };
			// in the order of what a reader needs first, should there be more than fits: the detection's lines come last
			var lines = new List<KeyValuePair<string, string>> { Line("plugin", Id) };
			lines.AddRange(_configurationNote ?? new[] { Line("configuration", "not read in this session: DOF's settings were not opened, and a game that runs has it in its DOF section") });
			lines.Add(detection[0]);
			lines.AddRange(_testNote ?? Array.Empty<KeyValuePair<string, string>>());
			lines.AddRange(_boardsNote ?? Array.Empty<KeyValuePair<string, string>>());
			lines.AddRange(detection.Skip(1));
			var bytes = 0;
			for (var i = 0; i < lines.Count; i++) {
				// as JSON: the text, its quotes and separators, and an escape for each quote and backslash
				bytes += Encoding.UTF8.GetByteCount(lines[i].Key) + Encoding.UTF8.GetByteCount(lines[i].Value) + lines[i].Value.Count(c => c == '"' || c == '\\') + 8;
				if (bytes > MaxSectionBytes) {
					writer.Add("more", $"{lines.Count - i} lines left out: the section is cut at {MaxSectionBytes} bytes");
					break;
				}
				writer.Add(lines[i].Key, lines[i].Value);
			}
		}

		/// <summary>
		/// Keeps what a report says about the configuration: the revision in effect, whether it has a cabinet file, and
		/// the ini files with the device numbers the outputs and their tests go by. Called by what the pages do, off the
		/// main thread, since it reads the configuration.
		/// </summary>
		/// <param name="page">The page that could not be shown, with <paramref name="failed"/>.</param>
		/// <param name="failed">Why the page could not be shown, or null.</param>
		private void NoteConfiguration(string page = null, Exception failed = null)
		{
			var lines = new List<KeyValuePair<string, string>>();
			try {
				// leased while it is read: an import may activate another one meanwhile, and a prune would delete this one
				using var lease = Store.AcquireForReading();
				var revision = lease?.Revision;
				if (revision == null) {
					lines.Add(Line("configuration", "none imported"));
				} else {
					var catalog = CatalogOf(revision);
					_names = NoteNames.Of(catalog);
					var origin = revision.ReadOrigin();
					lines.Add(Line("configuration", $"revision {revision.Id}{OriginKind(origin)}"));
					lines.Add(Line("configuration.cabinet", !catalog.HasCabinet ? "no cabinet file: DOF sets up the boards it finds itself"
						: DofGameSetup.AutoConfigEnabled(revision) ? "a cabinet file; DOF sets up the other boards it finds itself"
						: "a cabinet file, which turns DOF's own setup of boards off"));
					lines.Add(Line("configuration.devices", catalog.Devices.Count == 0 ? "no ini files"
						: Short(string.Join(", ", catalog.Devices.Select(d => $"{d.Number} ({d.FileName}{(d.Loaded ? "" : ", not loaded")})")))));
					if (catalog.Controllers.Count > 0) {
						// by type and number, and a port by its label: a controller's name is its owner's to give, and a port's
						// path may have a serial number in it
						lines.Add(Line("configuration.controllers", Short(string.Join(", ", catalog.Controllers.Select(c
							=> $"{c.Type}{(c.Number > 0 ? " " + c.Number : "")}{(c.SerialPort != null ? " on " + DofDeviceInfo.PortLabel(c.SerialPort) : c.UsesSerialPort ? " on no port yet" : "")}")))));
					}
				}
			} catch (Exception e) {
				// whatever it is: a note for a report never fails the page, the action or the test it is taken with
				lines.Clear();
				// by its type and code, which tell a locked file from a missing one: the message may have a path with the
				// user's name in it, where a redaction that knows only the home folder doesn't find it
				lines.Add(Line("configuration", $"could not be read: {Failure(e)}"));
			}
			if (failed != null) {
				lines.Add(Line("configuration.page", $"the {page} page could not be shown: {Failure(failed)}"));
			}
			_configurationNote = lines;
		}

		/// <summary>
		/// Where a configuration was imported from, by kind: the name of a folder or a file is its owner's to give, and a
		/// report doesn't need it.
		/// </summary>
		internal static string OriginKind(string origin)
		{
			if (string.IsNullOrWhiteSpace(origin)) {
				return "";
			}
			switch (origin) {
				case DofConfigToolClient.Origin:
				case "the download":
				case "new serial ports":
				case "boards left to DOF":
					return ", from " + origin;
			}
			return origin.StartsWith("the folder ", StringComparison.Ordinal) ? ", from a folder" : ", from a file";
		}

		/// <summary>
		/// Keeps and logs what a detection made of each device it had to go by: a board that is connected and not in the
		/// list is in the log and in the next report with what kept it out.
		/// </summary>
		private void NoteDetection(IReadOnlyList<DofDeviceInfo> devices, IReadOnlyList<DofDetectedDevice> detected, DateTime when)
		{
			var trail = DofDetection.Explain(devices);
			var count = DofDetection.Count(devices);
			var boards = detected.Count == 0 ? "no board" : Boards(detected);
			var lines = new List<KeyValuePair<string, string>> {
				Line("detection", Short($"at {when.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}Z, among {count}: {boards}")),
			};
			for (var i = 0; i < trail.Count; i++) {
				lines.Add(Line("detection." + (i + 1).ToString("00", CultureInfo.InvariantCulture), trail[i]));
			}
			_detectionNote = lines;
			// the boards of an earlier detection are not this one's
			_boardsNote = null;
			Logger.Info($"[DOF] Detection had {count} to go by{(trail.Count == 0 ? ", none of them a serial port or of a board's maker." : ":\n  " + string.Join("\n  ", trail))}");
		}

		/// <summary>The detected boards for the log and a report, each with its device as <see cref="DofDetection.Label"/> says it.</summary>
		private static string Boards(IReadOnlyList<DofDetectedDevice> detected)
			=> string.Join("; ", detected.Select(d => $"{d.Type} {(d.Device > 0 ? $"device {d.Device}" : $"devices {d.DeviceRange}")} ({DofDetection.Label(d.Info)})"));

		/// <summary>Keeps the boards as the Hardware page shows them, with what a game makes of each; not what tells one board from another of its model.</summary>
		private PluginInfo NoteBoards(PluginInfo info)
		{
			var cards = info.Cards ?? Array.Empty<PluginInfoCard>();
			var lines = cards.Take(MaxNoteBoards).Select((card, i) => Line("board." + (i + 1).ToString("00", CultureInfo.InvariantCulture),
				// the title and the status each, which may name what the owner named; the badge is the device number this page gives
				Short($"{Scrub(card.Title, _names)}{(string.IsNullOrEmpty(card.Badge) ? "" : " (" + card.Badge + ")")}: {(string.IsNullOrEmpty(card.Status) ? "no status" : Scrub(card.Status, _names))}"))).ToList();
			if (cards.Count > MaxNoteBoards) {
				lines.Add(Line("board.more", $"and {cards.Count - MaxNoteBoards} more"));
			}
			_boardsNote = lines;
			return info;
		}

		/// <summary>Keeps what the last test of an output said: the output as the page names it, device:port, and the answer.</summary>
		/// <summary>
		/// Why the devices could not be listed, by the exception's type and code: its message, a native loader's, may have
		/// the plugin's path in it, with the owner's folders.
		/// </summary>
		internal static string DetectionFailed(Exception e, DateTime at) => $"failed at {at.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}Z: {Failure(e)}";

		/// <summary>An exception by its type and code, which tell a locked file from a missing one, not by its message, which may have a path in it.</summary>
		private static string Failure(Exception e) => $"{e.GetType().Name} (0x{e.HResult.ToString("X8", CultureInfo.InvariantCulture)})";

		/// <param name="answer">What the page said. Only a failure's is kept: a toy's name, which a test that worked
		/// says, is its owner's to give.</param>
		private void NoteTest(string output, bool worked, string answer)
		{
			_testNote = new[] { Line("test", Short($"of {output} at {DateTime.UtcNow.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}Z: {TestAnswer(worked, answer, _names)}")) };
		}

		/// <summary>A test's answer as a report says it: "done", or the failure without the names its owner gave.</summary>
		internal static string TestAnswer(bool worked, string answer, NoteNames names)
		{
			return worked ? "done" : "failed: " + Scrub(answer, names, toys: true);
		}

		// where a test's answer names a toy (DofPortTest.ToyName): "light LED strip Matrix1 on output 6", "names LED strip
		// Matrix1, which a test can't light", "Cancelled: LED strip Matrix1 on output 6", "Cancelled after 1 s: ..."
		private static readonly Regex ToyNamed = new Regex(@"(?<=\blight |\bnames |\bCancelled: |\bCancelled after [0-9.]+ s: )(?!the pulse )[^\r\n\u0001]+?(?= on output |, which a test can't light)",
			RegexOptions.CultureInvariant);

		/// <summary>A test's answer with "a toy" for the toy it names, by the name its owner gave it in the configuration.</summary>
		internal static string WithoutToyNames(string answer) => ToyNamed.Replace(answer ?? "", "a toy");
		private static readonly Regex DevicePath = new Regex(@"/dev/[^\s,;()""'\u0001]*[^\s,;:()""'.\u0001]", RegexOptions.CultureInvariant);

		/// <summary>
		/// What the pages say, as a report says it: without the names the configuration gives (<see cref="NoteNames"/>),
		/// and then with any other device path by <see cref="DofDeviceInfo.PortLabel"/>, since it may have a serial number.
		/// The names known go first, whole, and the patterns, which only find what they don't know, don't see into them.
		/// </summary>
		/// <param name="toys">Whether to say "a toy" also for a toy a test's answer names that the configuration doesn't.</param>
		internal static string Scrub(string text, NoteNames names, bool toys = false)
		{
			names ??= NoteNames.None;
			text = names.Mask(text);
			if (toys) {
				text = WithoutToyNames(text);
			}
			text = DevicePath.Replace(text, match => DofDeviceInfo.PortLabel(match.Value));
			return names.Unmask(text);
		}

		/// <summary>
		/// The names a configuration's owner gave, and what a report says for them: the cabinet file, unless it is
		/// Cabinet.xml, as "the cabinet file"; a toy, as the messages name it (<see cref="DofPortTest.ToyName"/>), as "a
		/// toy"; a controller the owner named, as "a controller", unless its name is only a kind of board, which a board's
		/// title says too; and a serial port as <see cref="DofDeviceInfo.PortLabel"/> takes it, whole. Each is replaced as
		/// written, the longest first, so one that has another in it goes whole.
		/// </summary>
		internal sealed class NoteNames
		{
			// what stands for a name while the patterns run: a private use character between two marks
			private const char Mark = '\u0001';
			private const char FirstToken = '\uE000';
			private const int MaxNames = 0x1900;

			// the kinds of board detection names (DofDetection), and that a controller's name may only repeat
			private static readonly string[] BoardKinds = { "DudesCab", "FT245RBitbangController", "LedWiz", "PacDrive", "PacLed64", "PacUIO", "PinOne", "Pinscape", "PinscapePico" };

			private readonly List<KeyValuePair<string, string>> _replacements;

			/// <param name="controllerTypes">The types of the configuration's controllers, which a name that only repeats one says nothing of its owner.</param>
			internal NoteNames(string cabinetFile, IEnumerable<DofToy> toys, IEnumerable<string> controllers, IEnumerable<string> ports, IEnumerable<string> controllerTypes = null)
			{
				var replacements = new Dictionary<string, string>(StringComparer.Ordinal);
				void Add(string name, string replacement)
				{
					if (!string.IsNullOrEmpty(name) && name != replacement && name.IndexOf(Mark) < 0 && !replacements.ContainsKey(name)) {
						replacements[name] = replacement;
					}
				}
				// by their letters and digits, as written and as a board's title says them ("LedWiz", "LED-Wiz"), and the words
				// the answers and the pages use for what they number
				var kinds = new HashSet<string>(BoardKinds.Concat(controllerTypes ?? Enumerable.Empty<string>()).Where(k => !string.IsNullOrEmpty(k))
					.SelectMany(k => new[] { Letters(k), Letters(BoardName(k)) }).Concat(Numbered), StringComparer.Ordinal);
				if (!string.Equals(cabinetFile, "Cabinet.xml", StringComparison.OrdinalIgnoreCase)) {
					Add(cabinetFile, "the cabinet file");
				}
				foreach (var toy in toys ?? Enumerable.Empty<DofToy>()) {
					Add(DofPortTest.ToyName(toy), "a toy");
					// as libdof gives it back to a test, which writes '|' as '/' and a line break as a space
					Add(DofPortTest.ToyName(new DofToy(Native(toy.Type), Native(toy.Name))), "a toy");
				}
				foreach (var controller in controllers ?? Enumerable.Empty<string>()) {
					// a name that says only what a report says anyway is left: a kind of board, "PinOne", "LED-Wiz 2" or
					// "PacLED64", as the boards' titles say it, "Device 11", or a board's number; a longer number may be a serial
					if (controller != null && !kinds.Contains(Letters(controller)) && !kinds.Contains(Letters(BoardNumber.Replace(controller, "")))) {
						Add(controller, "a controller");
						// as libdof gives it back to a test, as for a toy
						Add(Native(controller), "a controller");
					}
				}
				foreach (var port in ports ?? Enumerable.Empty<string>()) {
					Add(port, DofDeviceInfo.PortLabel(port));
				}
				_replacements = replacements.OrderByDescending(r => r.Key.Length).ThenBy(r => r.Key, StringComparer.Ordinal).Take(MaxNames).ToList();
			}

			internal static NoteNames Of(DofCatalog catalog) => new NoteNames(catalog.HasCabinet ? catalog.CabinetFile : null, catalog.CabinetToys,
				catalog.Controllers.Where(c => c.Named).Select(c => c.Name), catalog.Controllers.Select(c => c.SerialPort), catalog.Controllers.Select(c => c.Type));

			// a board's number after its kind, " 2" or " #12": a longer one may be a serial number
			private static readonly Regex BoardNumber = new Regex(@"[\s#-]*[0-9]{1,3}\s*$", RegexOptions.CultureInvariant);

			// the words for what the answers and the pages number; "" for a name that is only a number
			private static readonly string[] Numbered = { "", "device", "devices", "output", "port", "controller", "board", "unit", "toy", "number", "no" };

			private static string Native(string text) => (text ?? "").Replace('|', '/').Replace('\n', ' ').Replace('\r', ' ');

			private static string Token(int index) => new string(new[] { Mark, (char)(FirstToken + index), Mark });

			/// <summary>The text with a token for each name known, which no pattern reads into.</summary>
			internal string Mask(string text)
			{
				text = (text ?? "").Replace(Mark, ' ');
				for (var i = 0; i < _replacements.Count; i++) {
					text = ReplaceWord(text, _replacements[i].Key, Token(i));
				}
				return text;
			}

			/// <summary>Replaces a name where it is one, not where it is part of a longer word or number.</summary>
			private static string ReplaceWord(string text, string name, string replacement)
			{
				var result = new StringBuilder();
				var from = 0;
				for (var at = text.IndexOf(name, StringComparison.Ordinal); at >= 0; at = text.IndexOf(name, at + 1, StringComparison.Ordinal)) {
					var end = at + name.Length;
					if (at < from || at > 0 && char.IsLetterOrDigit(text[at - 1]) && char.IsLetterOrDigit(name[0])
						|| end < text.Length && char.IsLetterOrDigit(text[end]) && char.IsLetterOrDigit(name[name.Length - 1])) {
						continue;
					}
					result.Append(text, from, at - from).Append(replacement);
					from = end;
				}
				return from == 0 ? text : result.Append(text, from, text.Length - from).ToString();
			}

			/// <summary>The masked text with what a report says for each name.</summary>
			internal string Unmask(string text)
			{
				for (var i = 0; i < _replacements.Count; i++) {
					text = text.Replace(Token(i), _replacements[i].Value);
				}
				return text;
			}

			/// <summary>The text with what a report says for each name known, and nothing else changed.</summary>
			internal string Replace(string text) => Unmask(Mask(text));

			// last: static fields are set in the order they are written, and it is made with those above
			internal static readonly NoteNames None = new NoteNames(null, null, null, null);
		}

		#endregion

		public Task<PluginActionResult> TestOutputColorAsync(string provider, string output, byte red, byte green, byte blue, PluginChoiceRequest request,
			CancellationToken cancellation)
		{
			var leases = LeasesFor(request);
			return Task.Run(() => {
				if (provider != "outputs" && provider != GameOutputsProvider) {
					return new PluginActionResult(false, "Unknown DOF outputs.");
				}
				try {
					NoteConfiguration();
					var result = LightToy(output, red, green, blue, leases, cancellation);
					Logger.Info($"[DOF] Test of {output} in #{red:X2}{green:X2}{blue:X2}: {result.Message}");
					NoteTest(output, result.Success, result.Message);
					return result;
				} catch (DofException e) {
					Logger.Warn(e, $"[DOF] Test of {output} failed: {e.Message}");
					NoteTest(output, false, e.Message);
					return new PluginActionResult(false, e.Message);
				}
			}, cancellation);
		}

		// Lights the RGB toy on a port, by any of its three, in a colour.
		private PluginActionResult LightToy(string id, byte red, byte green, byte blue, PluginOutputLeases leases, CancellationToken cancellation)
		{
			if (!DofPortTest.TryParse(id, out var device, out var port)) {
				return new PluginActionResult(false, "Unknown output " + id + ".");
			}
			if (port < 0) {
				return new PluginActionResult(false, $"Nothing drives output {-port} now: give it a toy to test it.");
			}
			var store = Store;
			DofOutputWiring wiring;
			IReadOnlyList<int> toy;
			using (var lease = store.AcquireForReading()) {
				var catalog = lease?.Revision != null ? CatalogOf(lease.Revision) : null;
				var entry = catalog?.Devices.FirstOrDefault(d => d.Number == device);
				if (entry == null) {
					return new PluginActionResult(false, "The configuration has no device " + device + ".");
				}
				wiring = ReadWiring(store.Root) ?? DofOutputWiring.None;
				var ports = new DevicePorts(entry, Reach(catalog, DetectedBoards(catalog), device), wiring, ReadNames(store.Root) ?? DofToyNames.None,
					ReadPortNames(store.Root) ?? DofPortNames.None);
				toy = ports.PortsOf(port);
			}
			if (toy.Count != 3) {
				return new PluginActionResult(false, "The output drives no RGB toy, so it has no colour to test.");
			}
			var values = new[] { (toy[0], (int)red), (toy[1], (int)green), (toy[2], (int)blue) };
			var (success, message) = DofPortTest.Light(store, leases, Id, wiring, device, values, PulseDuration, ConfirmTimeout, TestNativeFactory, cancellation);
			return new PluginActionResult(success, message);
		}

		private PluginActionResult PulsePort(string id, PluginOutputLeases leases, CancellationToken cancellation)
		{
			if (!DofPortTest.TryParse(id, out var device, out var port)) {
				return new PluginActionResult(false, "Unknown output " + id + ".");
			}
			if (port < 0) {
				return new PluginActionResult(false, $"Nothing drives output {-port} now: give it a toy to test it.");
			}
			var store = Store;
			var (success, message) = DofPortTest.Pulse(store, leases, Id, ReadWiring(store.Root) ?? DofOutputWiring.None, device, port, PulseDuration, ConfirmTimeout, TestNativeFactory, cancellation);
			return new PluginActionResult(success, message);
		}

		private PluginActionResult AllOff(PluginOutputLeases leases, CancellationToken cancellation)
		{
			var store = Store;
			var (success, message) = DofPortTest.AllOff(store, leases, Id, ReadWiring(store.Root) ?? DofOutputWiring.None, ConfirmTimeout, TestNativeFactory, cancellation);
			return new PluginActionResult(success, message);
		}

		/// <summary>
		/// What a row of the configuration sets on a toy, as written or with its variables replaced; null where its columns say more
		/// than one setting. A strip the catalog made a toy of three outputs keeps a setting on its first column, with nothing on the
		/// other two, as the configuration may have it for a toy of one output there.
		/// </summary>
		/// <summary>
		/// Whether a trigger, fitted to the toy, is what the configuration sets on it, as written or with its variables replaced, and
		/// fitted the same way: a setting on an RGB toy's first column alone is shown without the colour fitting adds.
		/// </summary>
		internal static bool SameAsConfigured(string fitted, DofIniRow row, int port, int width)
		{
			bool Same(string configured) => configured != null && (string.Equals(fitted, configured, StringComparison.Ordinal)
				|| width == 3 && string.Equals(fitted, DofIniRow.Fit(configured, true, out _), StringComparison.Ordinal));
			return Same(SettingOfToy(row, port, width, false)) || Same(SettingOfToy(row, port, width, true));
		}

		internal static string SettingOfToy(DofIniRow row, int port, int width, bool resolved)
		{
			string Of(int p, int w) => resolved ? row.ResolvedSettingOf(p, w) : row.SettingOf(p, w);
			var setting = Of(port, width);
			if (setting != null || width != 3) {
				return setting;
			}
			return Of(port + 1, 1) == "" && Of(port + 2, 1) == "" ? Of(port, 1) : null;
		}

		private PluginActionResult ResetWiring(PluginChoiceRequest request)
		{
			var root = Store.Root;
			lock (WiringFileLock) {
				// asked about what is reset, as read under the lock the reset holds
				var wiring = ReadWiring(root);
				var described = ReadPortNames(root);
				if (wiring == null || described == null) {
					return new PluginActionResult(false, "The output wiring could not be read, so nothing was changed. Try again.");
				}
				if (wiring.IsEmpty && described.IsEmpty) {
					return new PluginActionResult(false, "No output is moved or named.");
				}
				if (!request.Confirmed) {
					return PluginActionResult.Ask(new PluginConfirmation("Reset the outputs?",
						"Every output gets what the configuration puts on it again: the toys you moved go back, and the names you gave outputs go, on every board. This can't be undone.", "Reset"));
				}
				var wiringReset = false;
				try {
					DofOutputWiring.None.Save(root);
					wiringReset = true;
					DofPortNames.None.Save(root);
				} catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) {
					Logger.Warn(e, "[DOF] Removing the output wiring failed.");
					// all or nothing: the wiring back, should the names stay
					if (wiringReset) {
						try {
							wiring.Save(root);
						} catch (Exception again) when (again is IOException || again is UnauthorizedAccessException) {
							Logger.Warn(again, "[DOF] Putting the output wiring back failed.");
						}
					}
					return new PluginActionResult(false, "Not reset: " + e.Message);
				} finally {
					ForgetWiring();
				}
			}
			Logger.Info("[DOF] The output wiring and names were reset.");
			return new PluginActionResult(true, "Every output has what the configuration puts on it again. " + WhenItApplies());
		}

		#endregion

		#region Snapshots

		// the files are those of the folder it names: the store takes the host's folder once the plugin is created
		private const string SnapshotHeader = "dof-outputs 2";

		private static string SnapshotRoot(string root) => Convert.ToBase64String(Encoding.UTF8.GetBytes(root));

		/// <summary>
		/// The files a field's panel changes: the wiring, the toys the user added and the names given for the outputs, what fires them for the
		/// game's; wiring before toys, so a toy put back on an output never goes without its name for long.
		/// </summary>
		private static string[] SnapshotFiles(string provider) => provider == "outputs" ? new[] { DofOutputWiring.FileName, DofToyNames.FileName, DofPortNames.FileName }
			: provider == GameOutputsProvider ? new[] { DofGameTriggers.FileName }
			: null;

		public Task<string> SnapshotOutputsAsync(string provider, PluginChoiceRequest request, CancellationToken cancellation)
			=> Task.Run(() => SnapshotOutputs(provider, cancellation), cancellation);

		public Task<PluginActionResult> RestoreOutputsAsync(string provider, string snapshot, PluginChoiceRequest request, CancellationToken cancellation)
			=> Task.Run(() => RestoreOutputs(provider, snapshot, request, cancellation), cancellation);

		/// <summary>The field's files as they are, each as its bytes or as missing, under the provider's name.</summary>
		private string SnapshotOutputs(string provider, CancellationToken cancellation)
		{
			cancellation.ThrowIfCancellationRequested();
			var files = SnapshotFiles(provider) ?? throw new ArgumentException("Unknown DOF outputs.", nameof(provider));
			var root = Store.Root;
			var text = new StringBuilder(SnapshotHeader).Append('\n').Append(provider).Append('\n').Append(SnapshotRoot(root)).Append('\n');
			lock (WiringFileLock) {
				foreach (var file in files) {
					var bytes = ReadSnapshotFile(Path.Combine(root, file));
					text.Append(file).Append('\t').Append(bytes == null ? "-" : Convert.ToBase64String(bytes)).Append('\n');
				}
			}
			return text.ToString();
		}

		/// <summary>Puts the field's files back as the snapshot has them: the ones that changed, all of them or none.</summary>
		private PluginActionResult RestoreOutputs(string provider, string snapshot, PluginChoiceRequest request, CancellationToken cancellation)
		{
			cancellation.ThrowIfCancellationRequested();
			var files = SnapshotFiles(provider);
			if (files == null) {
				return new PluginActionResult(false, "Unknown DOF outputs.");
			}
			var root = Store.Root;
			var kept = ParseSnapshot(provider, snapshot, files, root, out var elsewhere);
			if (elsewhere) {
				return new PluginActionResult(false, "The outputs were in another folder then, so nothing was put back.");
			}
			if (kept == null) {
				return new PluginActionResult(false, "What the outputs were is not known, so nothing was put back.");
			}
			// A game's triggers share their file with the other games': only the game's rows go back, and what was saved for
			// another game meanwhile stays.
			IReadOnlyList<string> rows = null;
			if (provider == GameOutputsProvider) {
				using var lease = Store.AcquireForReading();
				rows = lease?.Revision == null ? Array.Empty<string>()
					: GameRows(request, CatalogOf(lease.Revision)).Rows.Select(row => row.Rom).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			}
			lock (WiringFileLock) {
				cancellation.ThrowIfCancellationRequested();
				// what changed, each file written next to its place first: a folder that can't take them changes nothing
				var changed = new List<(string Path, byte[] Now, byte[] Before)>();
				try {
					if (rows != null) {
						var then = DofGameTriggers.Parse(kept[DofGameTriggers.FileName] == null ? null : Encoding.UTF8.GetString(kept[DofGameTriggers.FileName]));
						var merged = DofGameTriggers.Load(root).WithRowsOf(then, rows);
						kept[DofGameTriggers.FileName] = merged.IsEmpty ? null : new UTF8Encoding(false).GetBytes(merged.Text);
					}
					foreach (var file in files) {
						var path = Path.Combine(root, file);
						var now = ReadSnapshotFile(path);
						var before = kept[file];
						if (now == null ? before == null : before != null && now.SequenceEqual(before)) {
							continue;
						}
						changed.Add((path, now, before));
						if (before != null) {
							Directory.CreateDirectory(root);
							File.WriteAllBytes(path + ".tmp", before);
						}
					}
				} catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) {
					Logger.Warn(e, "[DOF] Putting the outputs back failed.");
					foreach (var (path, _, _) in changed) {
						TryDelete(path + ".tmp");
					}
					return new PluginActionResult(false, "Not put back: " + e.Message);
				}
				if (changed.Count == 0) {
					return new PluginActionResult(true, "Nothing was changed.");
				}
				// a page left meanwhile changes nothing
				if (cancellation.IsCancellationRequested) {
					foreach (var (path, _, _) in changed) {
						TryDelete(path + ".tmp");
					}
					cancellation.ThrowIfCancellationRequested();
				}
				var done = new List<(string Path, byte[] Now)>();
				try {
					foreach (var (path, now, before) in changed) {
						PutSnapshotFile(path, before);
						done.Add((path, now));
					}
				} catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) {
					Logger.Warn(e, "[DOF] Putting the outputs back failed.");
					// what was put back already goes back to what it was, so nothing is half undone
					foreach (var (path, now) in done.AsEnumerable().Reverse()) {
						try {
							if (now != null) {
								File.WriteAllBytes(path + ".tmp", now);
							}
							PutSnapshotFile(path, now);
						} catch (Exception again) when (again is IOException || again is UnauthorizedAccessException) {
							Logger.Warn(again, $"[DOF] Undoing the putting back of {Path.GetFileName(path)} failed.");
						}
					}
					foreach (var (path, _, _) in changed) {
						TryDelete(path + ".tmp");
					}
					return new PluginActionResult(false, "Not put back: " + e.Message);
				} finally {
					ForgetWiring();
				}
			}
			Logger.Info($"[DOF] The {(provider == "outputs" ? "outputs" : "game triggers")} are as they were again.");
			return new PluginActionResult(true, provider == "outputs"
				? "The outputs drive what they did before. " + WhenItApplies()
				: "The toys fire as they did before." + (DofOwnership.InUse ? " A running game keeps what it started with: it applies from the next game." : ""));
		}

		/// <summary>
		/// The files of a snapshot of the provider, by name, null for a missing one; or null when it isn't one, or is one of another folder
		/// than the root, which <paramref name="elsewhere"/> says.
		/// </summary>
		private static Dictionary<string, byte[]> ParseSnapshot(string provider, string snapshot, string[] files, string root, out bool elsewhere)
		{
			elsewhere = false;
			var lines = (snapshot ?? "").Split('\n');
			if (lines.Length != files.Length + 4 || lines[0] != SnapshotHeader || lines[1] != provider || lines[lines.Length - 1].Length != 0) {
				return null;
			}
			if (lines[2] != SnapshotRoot(root)) {
				elsewhere = true;
				return null;
			}
			var kept = new Dictionary<string, byte[]>();
			for (var i = 0; i < files.Length; i++) {
				var parts = lines[i + 3].Split('\t');
				if (parts.Length != 2 || parts[0] != files[i]) {
					return null;
				}
				if (parts[1] == "-") {
					kept[files[i]] = null;
					continue;
				}
				try {
					kept[files[i]] = Convert.FromBase64String(parts[1]);
				} catch (FormatException) {
					return null;
				}
			}
			return kept;
		}

		// A file's bytes, or null when there is none; a few tries, as for the wiring.
		private static byte[] ReadSnapshotFile(string path)
		{
			for (var attempt = 1; ; attempt++) {
				try {
					return File.Exists(path) ? File.ReadAllBytes(path) : null;
				} catch (IOException) when (attempt < 3) {
					Thread.Sleep(20);
				}
			}
		}

		// Puts a file written next to its place in it in one step, as the files save themselves, or deletes it for null.
		private static void PutSnapshotFile(string path, byte[] bytes)
		{
			if (bytes == null) {
				if (File.Exists(path)) {
					File.Delete(path);
				}
				return;
			}
			var temp = path + ".tmp";
			if (File.Exists(path)) {
				File.Replace(temp, path, null);
			} else {
				File.Move(temp, path);
			}
		}

		private static void TryDelete(string path)
		{
			try {
				if (File.Exists(path)) {
					File.Delete(path);
				}
			} catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) {
				Logger.Warn(e, $"[DOF] {Path.GetFileName(path)} could not be removed.");
			}
		}

		#endregion

		#region Validation and defaults

		public IReadOnlyList<PluginValidationIssue> Validate(PluginChoiceRequest request)
		{
			var issues = new List<PluginValidationIssue>();
			if (request.Settings.Value("SerialOverrides") is JArray records) {
				var names = new HashSet<string>(StringComparer.Ordinal);
				foreach (var record in records.OfType<JObject>()) {
					var controller = record.Value<string>("Controller")?.Trim() ?? "";
					var port = record.Value<string>("Port")?.Trim() ?? "";
					if (controller.Length == 0 && port.Length == 0) {
						continue;
					}
					if (controller.Length == 0 || port.Length == 0) {
						issues.Add(new PluginValidationIssue("SerialOverrides", "Each port needs a controller name and a port."));
					} else if (!names.Add(controller)) {
						issues.Add(new PluginValidationIssue("SerialOverrides", $"{controller} has more than one port."));
					}
				}
			}
			return issues;
		}

		public IReadOnlyList<PluginSystemDefault> FindSystemDefaults(PluginSettingsSnapshot settings, CancellationToken cancellation)
		{
			var folder = ExistingDofFolder();
			return new[] {
				new PluginSystemDefault("DOF configuration", "DirectOutput") {
					Path = folder ?? "",
					FieldId = "ImportFolder",
					UsedWhenEmpty = false,
					Description = folder == null
						? "No DirectOutput installation found. Import your Config Tool zip."
						: "An existing DirectOutput configuration. Import it to use it in VPE; it is copied, never changed.",
				},
			};
		}

		private static string ExistingDofFolder()
		{
			var candidates = new List<string> { @"C:\DirectOutput\Config" };
			foreach (var root in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles }) {
				var path = Environment.GetFolderPath(root);
				if (!string.IsNullOrEmpty(path)) {
					candidates.Add(Path.Combine(path, "DirectOutput", "Config"));
				}
			}
			foreach (var candidate in candidates) {
				try {
					if (Directory.Exists(candidate) && Directory.EnumerateFiles(candidate, "directoutputconfig*.ini").Any()) {
						return candidate;
					}
				} catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) {
					// Not readable: not a candidate.
				}
			}
			return null;
		}

		#endregion

		/// <summary>The player's device leases, once the host created the plugin.</summary>
		internal PluginOutputLeases Leases => _leases;
	}
}
